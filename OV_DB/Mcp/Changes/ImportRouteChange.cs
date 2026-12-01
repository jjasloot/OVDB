#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using OV_DB.Mcp.Tools;
using OV_DB.Models;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Changes;

/// <summary>What was asked for, as stored with the change. The line itself is read from OpenStreetMap again when applying.</summary>
public sealed class ImportRouteRequest
{
    public long OsmRelationId { get; set; }
    public long? FromStop { get; set; }
    public long? ToStop { get; set; }
    /// <summary>The line as OpenStreetMap had it on this day (YYYY-MM-DD); null for now.</summary>
    public string? OsmDate { get; set; }
    public int RouteTypeId { get; set; }
    /// <summary>The maps to put the route on; empty for the user's default map.</summary>
    public List<int> Maps { get; set; } = [];
    /// <summary>The first trip on the new route, added in the same change. Its route id is filled in when applying.</summary>
    public AddTripRequest? Trip { get; set; }
    public List<ProposedVisit> ProposedStations { get; set; } = [];
}

public sealed class ProposedVisit
{
    public int StationId { get; set; }
    /// <summary><c>got_on_off</c> or <c>stopped</c>.</summary>
    public string Level { get; set; } = VisitLevels.Stopped;
}

public sealed class ImportRouteResult
{
    public int RouteId { get; set; }
    /// <summary>The route as created: an undo refuses once it no longer looks like this.</summary>
    public string RouteSnapshot { get; set; } = "";
    public AddTripResult? Trip { get; set; }
}

/// <summary>
/// A new route from a line (or a section of one) in OpenStreetMap, optionally with its first trip:
/// what the web importer does in three screens, as one change.
/// </summary>
/// <remarks>
/// The route is created by <see cref="IRouteImportService"/> — the path <c>POST api/importer/addRoute</c>
/// takes — and the trip by <see cref="AddTripChange"/>. OpenStreetMap is the only source of the
/// track: where it has none for the section, there is nothing to import.
/// </remarks>
public class ImportRouteChange(
    OVDBDatabaseContext dbContext,
    OsmLineReader osmLines,
    IRouteImportService routeImport,
    AddTripChange addTrip,
    McpLookups lookups) : IChangeKind
{
    public const string KindName = "import_route";
    public string Kind => KindName;

    // ---- prepare ---------------------------------------------------------------------------------

    public async Task<(ImportRouteRequest Request, ChangePreview Preview)> PrepareAsync(
        int userId, long osmRelationId, long? fromStop, long? toStop, int routeTypeId, IReadOnlyList<int>? maps, string? osmDate,
        TripInput? trip, DateTime today, CancellationToken cancellationToken)
    {
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);

        // The user's own data first: none of this is worth an OpenStreetMap lookup if it is wrong.
        var type = await dbContext.RouteTypes.AsNoTracking()
            .Where(t => t.TypeId == routeTypeId && t.UserId == userId)
            .Select(t => new { t.Name, t.NameNL })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new McpException($"Route type {routeTypeId} is not one of the user's. get_profile lists their route types with ids.");

        var requestedMaps = (maps ?? []).Distinct().ToList();
        var userMaps = await dbContext.Maps.AsNoTracking()
            .Where(m => m.UserId == userId)
            .Select(m => new { m.MapId, m.Name, m.Default })
            .ToListAsync(cancellationToken);
        var foreign = requestedMaps.Except(userMaps.Select(m => m.MapId)).ToList();
        if (foreign.Count > 0)
        {
            throw new McpException($"Not maps of this user: {string.Join(", ", foreign)}. get_profile lists their maps.");
        }
        if (userMaps.Count == 0)
        {
            throw new McpException("The user has no map to put a route on; they need to create one in the app first.");
        }
        // Without a choice: the default map, as the app's own importer does.
        var onMaps = requestedMaps.Count > 0
            ? userMaps.Where(m => requestedMaps.Contains(m.MapId)).ToList()
            : [userMaps.FirstOrDefault(m => m.Default == true) ?? userMaps[0]];

        var warnings = new List<string>();
        AddTripRequest? tripRequest = null;
        TrawellingTripDto? checkIn = null;
        if (trip != null)
        {
            // A check-in as the ride: its date and times unless others were given, as prepare_add_trip does.
            string? date = trip.Date, startTime = trip.StartTime, endTime = trip.EndTime,
                scheduledStartTime = trip.ScheduledStartTime, scheduledEndTime = trip.ScheduledEndTime;
            TraewellingStatusKey statusKey = default;
            if (!string.IsNullOrWhiteSpace(trip.TraewellingStatusId))
            {
                (checkIn, statusKey) = await addTrip.WaitingCheckInAsync(userId, trip.TraewellingStatusId, cancellationToken);
                var times = CheckInTimes.Of(checkIn);
                date ??= times.Date;
                startTime ??= times.Start;
                endTime ??= times.End;
                scheduledStartTime ??= times.ScheduledStart;
                scheduledEndTime ??= times.ScheduledEnd;
            }
            var (day, start, end, scheduledStart, scheduledEnd) = AddTripChange.ParseWhen(
                date, startTime, endTime, scheduledStartTime, scheduledEndTime, today, warnings);
            tripRequest = new AddTripRequest
            {
                Date = day,
                Start = start,
                End = end,
                ScheduledStart = scheduledStart,
                ScheduledEnd = scheduledEnd,
                Properties = AddTripChange.CleanProperties(trip.Properties),
                TraewellingStatusId = statusKey.IsEmpty ? null : statusKey.ToString()
            };
        }

        var relation = await osmLines.RelationAsync(osmRelationId, osmDate, userId, cancellationToken);
        var stops = OsmLineReader.Section(relation, fromStop, toStop);
        var line = osmLines.ReadSection(relation, fromStop, toStop);
        var km = routeImport.MeasureKm(line);
        if (km == null)
        {
            throw new McpException(
                "OpenStreetMap has no track for this " + (fromStop == null ? "line" : "section") +
                ", so there is nothing to import: OVDB only takes a route's geometry from OpenStreetMap. Another relation of the same line (the other direction, a variant) may have it.");
        }

        var existing = await SimilarRoutesAsync(userId, line, routeTypeId, dutch, cancellationToken);
        // A train line's ends by their OVDB names; the duplicate check then runs on both spellings.
        var (osmFrom, osmTo) = (line.From, line.To);
        UseStationNames(line, relation, await osmLines.MatchAsync(stops, cancellationToken, relation));
        if (line.From != osmFrom || line.To != osmTo)
        {
            existing = existing.Union(await SimilarRoutesAsync(userId, line, routeTypeId, dutch, cancellationToken)).ToList();
        }
        warnings.AddRange(existing);
        if (relation.Tags.TryGetValue("fixme", out var fixme) && !string.IsNullOrWhiteSpace(fixme))
        {
            warnings.Add($"OpenStreetMap mappers flagged this line as incomplete: \"{fixme}\". Check the picture.");
        }
        if (stops.Count < 2)
        {
            warnings.Add("This section has fewer than two stops in OpenStreetMap.");
        }

        var request = new ImportRouteRequest
        {
            OsmRelationId = osmRelationId,
            FromStop = fromStop,
            ToStop = toStop,
            OsmDate = string.IsNullOrWhiteSpace(osmDate) ? null : osmDate.Trim(),
            RouteTypeId = routeTypeId,
            Maps = requestedMaps,
            Trip = tripRequest
        };

        var proposals = tripRequest == null ? [] : await ProposeStationsAsync(userId, relation, stops, tripRequest.Date, cancellationToken);
        request.ProposedStations = proposals.Select(p => new ProposedVisit { StationId = p.StationId, Level = p.Level }).ToList();
        if (tripRequest != null)
        {
            // The ride itself against the day: another trip at that time, a check-in waiting.
            warnings.AddRange(await addTrip.DuplicateWarningsAsync(userId, tripRequest, dutch, cancellationToken));
        }
        // OVDB's own station names where a stop is one: "Lichtenvoorde-Groenlo", not "Lievelde, Lichtenvoorde-Groenlo".
        var stopStations = await osmLines.MatchAsync(stops, cancellationToken, relation);
        if (checkIn != null && stops.Count >= 2)
        {
            string StopName(int i) => stopStations[i]?.StationName ?? OsmLineReader.StopName(stops[i]);
            var (first, last) = (StopName(0), StopName(stops.Count - 1));
            if (!AddTripChange.EndsMatch(first, last, checkIn))
            {
                warnings.Add($"The check-in runs {checkIn.Transport?.Origin?.Name} → {checkIn.Transport?.Destination?.Name}, and this section runs {first} – {last}. Check from_stop and to_stop (the names can differ for the same station).");
            }
            warnings.AddRange(AddTripChange.CheckInWarnings(checkIn, line.Ref, km.Value));
            // "Sprinter" names a kind of train, not a line: the number the route gets is OpenStreetMap's guess.
            if (checkIn.Transport?.LineName is { } kind && !string.IsNullOrWhiteSpace(kind) && !kind.Any(char.IsDigit)
                && line.Ref is { } number && number.Any(char.IsDigit))
            {
                warnings.Add($"The check-in names only '{kind.Trim()}', so {number.Trim()} is the number of the line chosen in OpenStreetMap, not one the check-in gives. Check it: other lines may call at the same stops.");
            }
        }

        var diff = new Dictionary<string, string>();
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                diff[key] = value;
            }
        }
        Add("name", line.Name);
        Add("from", line.From);
        Add("to", line.To);
        Add("line_number", line.Ref);
        var operators = await OperatorsNamedAsync(line.Operator, cancellationToken);
        Add("operator", string.IsNullOrWhiteSpace(line.Operator) ? null
            : operators.Count == 0 ? $"{line.Operator.Trim()} (no OVDB operator by that name: the route keeps the name only)"
            : $"{line.Operator.Trim()}, linked to OVDB's {string.Join(" / ", operators.Select(o => o.Names.FirstOrDefault() ?? "?"))}" +
              (operators.Any(o => o.RestrictToRegions.Count > 0) ? " where it runs" : ""));
        Add("length_km", McpLookups.Km(km.Value).ToString(CultureInfo.InvariantCulture));
        Add("stops", string.Join(" – ", stops.Select((stop, i) => stopStations[i]?.StationName ?? OsmLineReader.StopName(stop))));
        Add("type", McpLookups.Pick(dutch, type.Name, type.NameNL));
        Add("on_maps", string.Join(", ", onMaps.Select(m => m.Name)));
        Add("source", $"https://www.openstreetmap.org/relation/{osmRelationId}" + (request.OsmDate == null ? "" : $" as of {request.OsmDate}"));
        if (tripRequest != null)
        {
            Add("trip_date", McpLookups.Day(tripRequest.Date));
            Add("trip_start", McpLookups.LocalTime(tripRequest.Start));
            Add("trip_end", McpLookups.LocalTime(tripRequest.End));
            Add("trip_scheduled_start", McpLookups.LocalTime(tripRequest.ScheduledStart));
            Add("trip_scheduled_end", McpLookups.LocalTime(tripRequest.ScheduledEnd));
            Add("trip_properties", tripRequest.Properties.Count == 0 ? null : string.Join("; ", tripRequest.Properties.Select(p => p.Value != null ? $"{p.Key}: {p.Value}" : $"{p.Key}: {(p.Bool == true ? "yes" : "no")}")));
            Add("imports_check_in", checkIn == null ? null
                : $"{tripRequest.TraewellingStatusId}: {checkIn.Transport?.LineName} {checkIn.Transport?.Origin?.Name} → {checkIn.Transport?.Destination?.Name} (it leaves the Träwelling inbox)");
            Add("check_in_note", AddTripChange.NoteLine(checkIn));
        }

        var withTrip = tripRequest == null ? "" : $", and add a trip on it on {McpLookups.Day(tripRequest.Date)}";
        var preview = new ChangePreview
        {
            Summary = $"Import the route \"{line.Name}\" ({McpLookups.Km(km.Value).ToString(CultureInfo.InvariantCulture)} km, {stops.Count} stops) from OpenStreetMap{withTrip}.",
            Diff = diff,
            Warnings = warnings.Count > 0 ? warnings : null,
            StationVisits = proposals.Count > 0 ? proposals : null,
            StationVisitsNote = proposals.Count > 0 ? null
                : tripRequest == null ? "No station visits without a ride: a visit is dated from a trip. Add then_add_trip to have them proposed."
                : "Nothing to propose: the section's stations are already marked at that level from this date or earlier, or are no railway stations.",
            Undo = "Can be undone for 7 days: the trip (if one was added) and the route are deleted and any station visit that was marked is put back" +
                   (checkIn == null ? ". " : ", and the check-in goes back to the Träwelling inbox. ") +
                   "Undo refuses once the route has been edited or has another trip on it."
        };
        return (request, preview);
    }

    /// <summary>
    /// A train line's ends named as OVDB names the stations, where they are ones: OpenStreetMap's
    /// stop names can lead with a city quarter ("Rotes Quartier, Bern"), and the route's from, to and
    /// name are what the user and every later name match see. Tram, bus and metro lines keep the
    /// importer's own naming ("Amsterdam, Weesperplein"), which the user's older routes share.
    /// </summary>
    public static void UseStationNames(OSMLineDTO line, OsmRelationData relation, IReadOnlyList<StationCandidate?> matched)
    {
        if (matched.Count < 2 || relation.Tags.GetValueOrDefault("route") is not ("train" or "railway" or "light_rail"))
        {
            return;
        }
        var from = matched[0]?.StationName ?? line.From;
        var to = matched[^1]?.StationName ?? line.To;
        if (from == line.From && to == line.To)
        {
            return;
        }
        if (!string.IsNullOrWhiteSpace(line.Ref) && line.Name != null && line.Name.StartsWith(line.Ref + ": ", StringComparison.Ordinal))
        {
            line.Name = $"{line.Ref}: {from} => {to}";
        }
        (line.From, line.To) = (from, to);
    }

    /// <summary>OVDB's operators with this name among their names (any case), with their region restrictions.</summary>
    private async Task<List<Operator>> OperatorsNamedAsync(string? name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return [];
        }
        var wanted = name.Trim();
        var all = await dbContext.Operators.AsNoTracking().Include(o => o.RestrictToRegions).ToListAsync(cancellationToken);
        return all.Where(o => (o.Names ?? []).Any(n => string.Equals(n?.Trim(), wanted, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    private async Task LinkOperatorsAsync(Route route, string? name, CancellationToken cancellationToken)
    {
        var named = await OperatorsNamedAsync(name, cancellationToken);
        if (named.Count == 0)
        {
            return;
        }
        var regionIds = (route.Regions ?? []).Select(r => r.Id).ToHashSet();
        var ids = named
            .Where(o => o.RestrictToRegions.Count == 0 || o.RestrictToRegions.Any(r => regionIds.Contains(r.Id)))
            .Select(o => o.Id)
            .ToList();
        if (ids.Count == 0)
        {
            return;
        }
        var tracked = await dbContext.Operators.Where(o => ids.Contains(o.Id)).ToListAsync(cancellationToken);
        route.Operators ??= [];
        foreach (var op in tracked.Where(op => route.Operators.All(existing => existing.Id != op.Id)))
        {
            route.Operators.Add(op);
        }
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Routes the user already has that look like this one: importing it again is rarely what is wanted.</summary>
    private async Task<List<string>> SimilarRoutesAsync(int userId, OSMLineDTO line, int routeTypeId, bool dutch, CancellationToken cancellationToken)
    {
        var owned = dbContext.Routes.AsNoTracking().Where(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId));
        var warnings = new List<string>();
        var seen = new HashSet<int>();
        string Describe(int routeId, string name, string? nameNL, string? lineNumber, int trips) =>
            $"\"{McpLookups.Pick(dutch, name, nameNL)}\" (route {routeId}" +
            (string.IsNullOrWhiteSpace(lineNumber) ? "" : $", line {lineNumber}") +
            $", {trips} trip{(trips == 1 ? "" : "s")})";

        if (!string.IsNullOrWhiteSpace(line.From) && !string.IsNullOrWhiteSpace(line.To))
        {
            var forwards = await owned.Where(NameMatch.Is<Route>(r => r.From, line.From.Trim())).Where(NameMatch.Is<Route>(r => r.To, line.To.Trim()))
                .Select(r => new { r.RouteId, r.Name, r.NameNL, r.LineNumber, Trips = r.RouteInstances.Count }).Take(5).ToListAsync(cancellationToken);
            var backwards = await owned.Where(NameMatch.Is<Route>(r => r.From, line.To.Trim())).Where(NameMatch.Is<Route>(r => r.To, line.From.Trim()))
                .Select(r => new { r.RouteId, r.Name, r.NameNL, r.LineNumber, Trips = r.RouteInstances.Count }).Take(5).ToListAsync(cancellationToken);
            foreach (var r in forwards.Where(r => seen.Add(r.RouteId)))
            {
                warnings.Add($"The user already has a route between these ends, the same way: {Describe(r.RouteId, r.Name, r.NameNL, r.LineNumber, r.Trips)}. " +
                    "If it is the same line, add the trip there with prepare_add_trip instead of importing it again.");
            }
            foreach (var r in backwards.Where(r => seen.Add(r.RouteId)))
            {
                warnings.Add($"The user has a route between these ends that runs the other way: {Describe(r.RouteId, r.Name, r.NameNL, r.LineNumber, r.Trips)}. " +
                    "If they keep one route per direction, importing this direction is right; if they keep one for both, add the trip there.");
            }
        }

        // A route of the same line with no ends set says nothing either way by its ends: name it, to be
        // checked by its name. Line numbers recur in every town, so only one of the same operator (when
        // OpenStreetMap names it), else of the same type: GVB metro 54 is not Arriva's bus 54 in Geleen.
        if (!string.IsNullOrWhiteSpace(line.Ref))
        {
            var reference = line.Ref.Trim().ToLowerInvariant();
            var candidates = await owned
                .Where(r => r.From == null || r.From == "" || r.To == null || r.To == "")
                .Where(r => (r.LineNumber != null && r.LineNumber.Trim().ToLower() == reference)
                    || r.Name.ToLower().StartsWith(reference + ":") || r.Name.ToLower().StartsWith(reference + " "))
                .Select(r => new
                {
                    r.RouteId, r.Name, r.NameNL, r.LineNumber, r.RouteTypeId, r.OperatingCompany,
                    OperatorIds = r.Operators.Select(o => o.Id).ToList(),
                    Trips = r.RouteInstances.Count
                })
                .Take(50)
                .ToListAsync(cancellationToken);
            var lineOperator = string.IsNullOrWhiteSpace(line.Operator) ? null : line.Operator.Trim();
            var operatorIds = candidates.SelectMany(c => c.OperatorIds).Distinct().ToList();
            var operatorNames = lineOperator == null || operatorIds.Count == 0 ? []
                : (await dbContext.Operators.AsNoTracking().Where(o => operatorIds.Contains(o.Id)).ToListAsync(cancellationToken))
                    .ToDictionary(o => o.Id, o => o.Names ?? []);
            bool SameOperator(string? name) => name != null && lineOperator != null
                && (NameMatch.Contains(name, lineOperator) || NameMatch.Contains(lineOperator, name));
            var unset = candidates
                .Where(c => lineOperator == null
                    ? c.RouteTypeId == routeTypeId
                    : SameOperator(c.OperatingCompany) || c.OperatorIds.Any(id => operatorNames.GetValueOrDefault(id, []).Any(SameOperator)))
                .Take(5);
            foreach (var r in unset.Where(r => seen.Add(r.RouteId)))
            {
                warnings.Add($"The user has a route of line {line.Ref.Trim()} with no start and end set: {Describe(r.RouteId, r.Name, r.NameNL, r.LineNumber, r.Trips)}. " +
                    "Its name may show it is this section; if so, add the trip there with prepare_add_trip instead.");
            }
        }
        return warnings;
    }

    /// <summary>
    /// What OpenStreetMap's calling pattern suggests for a ride over the whole section: got on or off
    /// at its two ends, stopped at the stations between. Only where that adds to the user's record.
    /// </summary>
    private async Task<List<StationProposal>> ProposeStationsAsync(int userId, OsmRelationData relation, IReadOnlyList<OsmStop> stops, DateTime date, CancellationToken cancellationToken)
    {
        var matched = await osmLines.MatchAsync(stops, cancellationToken, relation);
        var ids = matched.Where(m => m != null).Select(m => m!.StationId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && ids.Contains(v.StationId))
            .ToDictionaryAsync(v => v.StationId, cancellationToken);
        // "Not this one" in the app's own suggestions is respected here too.
        var dismissed = (await dbContext.StationSuggestionDismissals.AsNoTracking()
            .Where(d => d.UserId == userId && ids.Contains(d.StationId))
            .Select(d => d.StationId)
            .ToListAsync(cancellationToken)).ToHashSet();

        var ends = new HashSet<int>();
        if (matched[0] is { } first)
        {
            ends.Add(first.StationId);
        }
        if (matched[^1] is { } last)
        {
            ends.Add(last.StationId);
        }

        var proposals = new List<StationProposal>();
        var seen = new HashSet<int>();
        foreach (var station in matched)
        {
            if (station == null || dismissed.Contains(station.StationId) || !seen.Add(station.StationId))
            {
                continue;
            }
            var gotOnOff = ends.Contains(station.StationId);
            visits.TryGetValue(station.StationId, out var visit);
            var known = gotOnOff ? visit?.FirstEntryExitDate : visit?.FirstStoppedDate;
            if (known.HasValue && known <= date)
            {
                continue;
            }
            proposals.Add(new StationProposal
            {
                StationId = station.StationId,
                Name = station.StationName,
                Level = gotOnOff ? VisitLevels.GotOnOff : VisitLevels.Stopped,
                Effect = visit == null ? "new" : "earlier_first_date",
                Why = gotOnOff
                    ? "The section starts or ends here."
                    : "OpenStreetMap lists it as a stop of this line between the two ends. Whether this train called there is for the user to say."
            });
        }
        return proposals;
    }

    // ---- apply -----------------------------------------------------------------------------------

    public IReadOnlyList<int> ProposedStations(string requestJson) =>
        AddTripChange.Read<ImportRouteRequest>(requestJson).ProposedStations.Select(p => p.StationId).ToList();

    public async Task<(string ResultJson, AppliedChange Output)> ApplyAsync(int userId, string requestJson, IReadOnlyCollection<int> markStations, CancellationToken cancellationToken)
    {
        var request = AddTripChange.Read<ImportRouteRequest>(requestJson);
        // Read again rather than stored: a track is large, and the lookup is remembered for longer
        // than a change lives, so this is the preview's own copy. Not counted against the lookup
        // limit: the user has already said yes to it.
        var relation = await osmLines.RelationAsync(request.OsmRelationId, request.OsmDate, userId, cancellationToken, counted: false);
        var sectionStops = OsmLineReader.Section(relation, request.FromStop, request.ToStop);
        var line = osmLines.ReadSection(relation, request.FromStop, request.ToStop);
        UseStationNames(line, relation, await osmLines.MatchAsync(sectionStops, cancellationToken, relation));

        Route route;
        try
        {
            route = await routeImport.ImportAsync(userId, line, new RouteImportOptions { RouteTypeId = request.RouteTypeId, MapIds = request.Maps }, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            throw new McpException($"The route could not be imported: {exception.Message} Nothing was saved.");
        }

        // Linked to the operator as the app's "connect routes" does: by one of its names, and only
        // in the regions it is restricted to. Before the snapshot, so an undo sees it as imported.
        await LinkOperatorsAsync(route, line.Operator, cancellationToken);

        var result = new ImportRouteResult { RouteId = route.RouteId, RouteSnapshot = await SnapshotAsync(route.RouteId, cancellationToken) ?? "" };
        if (request.Trip != null)
        {
            request.Trip.RouteId = route.RouteId;
            var levels = request.ProposedStations
                .Where(p => markStations.Contains(p.StationId))
                .ToDictionary(p => p.StationId, p => p.Level == VisitLevels.GotOnOff ? StationVisitLevel.EntryExit : StationVisitLevel.Stopped);
            result.Trip = await addTrip.ApplyAsync(userId, request.Trip, levels, cancellationToken);
        }

        return (JsonSerializer.Serialize(result), new AppliedChange
        {
            RouteId = route.RouteId,
            TripId = result.Trip?.TripId,
            Link = lookups.RouteLink(route.RouteId),
            StationsMarked = result.Trip is { Visits.Count: > 0 } trip ? trip.Visits.Select(v => v.StationName).ToList() : null
        });
    }

    // ---- undo ------------------------------------------------------------------------------------

    public async Task<string?> UndoRefusalAsync(int userId, string resultJson, CancellationToken cancellationToken)
    {
        var result = AddTripChange.Read<ImportRouteResult>(resultJson);
        var snapshot = await SnapshotAsync(result.RouteId, cancellationToken);
        if (snapshot == null)
        {
            return $"Route {result.RouteId} no longer exists: it was deleted in the app, so there is nothing left to undo.";
        }
        if (snapshot != result.RouteSnapshot)
        {
            return $"Route {result.RouteId} was edited after it was imported (its name, ends, type, maps or other details differ). Undo would throw that edit away; delete the route in the app if it should go.";
        }
        var otherTrips = await dbContext.RouteInstances.AsNoTracking()
            .CountAsync(ri => ri.RouteId == result.RouteId && (result.Trip == null || ri.RouteInstanceId != result.Trip.TripId), cancellationToken);
        if (otherTrips > 0)
        {
            return $"Route {result.RouteId} has {otherTrips} other trip{(otherTrips == 1 ? "" : "s")} on it by now. Deleting the route would delete {(otherTrips == 1 ? "it" : "them")} too.";
        }
        return result.Trip == null ? null : await addTrip.UndoRefusalAsync(userId, result.Trip, cancellationToken);
    }

    public async Task<string> UndoAsync(int userId, string resultJson, CancellationToken cancellationToken)
    {
        var result = AddTripChange.Read<ImportRouteResult>(resultJson);
        var message = $"Route {result.RouteId} was deleted.";
        if (result.Trip != null)
        {
            await addTrip.UndoAsync(userId, result.Trip, cancellationToken);
            message = $"Trip {result.Trip.TripId} and route {result.RouteId} were deleted.{AddTripChange.VisitsPutBack(result.Trip)}";
        }
        await routeImport.DeleteAsync(userId, result.RouteId, cancellationToken);
        return message;
    }

    /// <summary>What the user can edit about a route, as one comparable string; null when the route is gone. Not its track: megabytes, and not editable.</summary>
    private async Task<string?> SnapshotAsync(int routeId, CancellationToken cancellationToken)
    {
        var route = await dbContext.Routes.AsNoTracking()
            .Where(r => r.RouteId == routeId)
            .Select(r => new
            {
                r.Name, r.NameNL, r.Description, r.DescriptionNL, r.From, r.To, r.LineNumber, r.OperatingCompany,
                r.RouteTypeId, r.OverrideColour, r.OverrideDistance
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (route == null)
        {
            return null;
        }
        var maps = await dbContext.RoutesMaps.AsNoTracking().Where(rm => rm.RouteId == routeId).Select(rm => rm.MapId).ToListAsync(cancellationToken);
        var operators = await dbContext.Routes.AsNoTracking().Where(r => r.RouteId == routeId).SelectMany(r => r.Operators.Select(o => o.Id)).ToListAsync(cancellationToken);
        return JsonSerializer.Serialize(new { route, Maps = maps.Order().ToList(), Operators = operators.Order().ToList() });
    }
}

/// <summary>The first trip on a route that is being imported: the same fields as prepare_add_trip, without the route.</summary>
public sealed class TripInput
{
    public string? Date { get; set; }
    public string? StartTime { get; set; }
    public string? EndTime { get; set; }
    public string? ScheduledStartTime { get; set; }
    public string? ScheduledEndTime { get; set; }
    public TripPropertyInput[]? Properties { get; set; }
    /// <summary>A Träwelling check-in waiting in the inbox that this ride imports: date and times come from it unless given.</summary>
    public string? TraewellingStatusId { get; set; }
}
