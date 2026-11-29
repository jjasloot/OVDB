#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using OV_DB.Services;
using OVDB_database.Database;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp;

/// <summary>Which trips to look at. Every field is optional; together they narrow (AND).</summary>
public sealed class TripFilter
{
    [Description("First day to include, YYYY-MM-DD.")]
    public string? From { get; set; }
    [Description("Last day to include, YYYY-MM-DD.")]
    public string? To { get; set; }
    [Description("Map ids (get_profile lists them). A filter, never a sum: a trip on two of these maps is still one trip.")]
    public int[]? Maps { get; set; }
    [Description("Route type ids (get_profile lists them), e.g. the user's 'Train' or 'Tram'.")]
    public int[]? RouteTypes { get; set; }
    [Description("Operator ids (from resolve, kind 'operator').")]
    public int[]? Operators { get; set; }
    [Description("Region ids (from resolve, kind 'region'): trips whose route lies at least partly in one of them. A country includes its provinces.")]
    public int[]? Regions { get; set; }
    [Description("Station ids (from resolve, kind 'station'), at most 20: trips whose route starts, ends or passes within 300 m of one of them. Each trip then says how it is tied to the station.")]
    public int[]? Stations { get; set; }
    [Description("Route ids (from resolve, kind 'route').")]
    public int[]? Routes { get; set; }
    [Description("Exact line number, e.g. 'RE 19' or '22'.")]
    public string? LineNumber { get; set; }
    [Description("Trip properties (the user's own tags; get_profile lists the keys in use). All must match.")]
    public TripPropertyFilter[]? Properties { get; set; }
    [Description("'traewelling' for trips imported from Träwelling, 'manual' for the rest.")]
    public string? Source { get; set; }
}

public sealed class TripPropertyFilter
{
    [Description("Property key, exactly as get_profile lists it.")]
    public string Key { get; set; } = "";
    [Description("Value to match (case-insensitive); 'true'/'false' for a yes/no property. Leave out to match any trip that has the key.")]
    public string? Value { get; set; }
}

/// <summary>One trip, as narrow as the questions need. No geometry: a route's line can be megabytes.</summary>
public sealed class TripRow
{
    public int TripId { get; init; }
    public int RouteId { get; init; }
    public DateTime Date { get; init; }
    public DateTime? Start { get; init; }
    public DateTime? End { get; init; }
    public DateTime? ScheduledStart { get; init; }
    public DateTime? ScheduledEnd { get; init; }
    public double? DurationHours { get; init; }
    public bool FromTraewelling { get; init; }
    public string RouteName { get; init; } = "";
    public string? RouteNameNL { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public string? LineNumber { get; init; }
    public string? OperatingCompany { get; init; }
    public int? RouteTypeId { get; init; }
    public string? RouteTypeName { get; init; }
    public string? RouteTypeNameNL { get; init; }
    /// <summary>The route's override distance when set and positive, else its calculated distance — the rule the stats pages use.</summary>
    public double DistanceKm { get; init; }

    public double? DepartureDelayMinutes => Start.HasValue && ScheduledStart.HasValue ? (Start.Value - ScheduledStart.Value).TotalMinutes : null;
    public double? ArrivalDelayMinutes => End.HasValue && ScheduledEnd.HasValue ? (End.Value - ScheduledEnd.Value).TotalMinutes : null;
}

/// <summary>How one trip is tied to one of the stations that were filtered on.</summary>
public sealed record TripStationMatch(int StationId, string StationName, string Evidence);

public sealed class TripSet
{
    public required List<TripRow> Trips { get; init; }
    /// <summary>The filter as it was applied, for the result to echo.</summary>
    public required Dictionary<string, object> Applied { get; init; }
    /// <summary>Per trip, the filtered stations it reaches. Only set when stations were filtered on.</summary>
    public Dictionary<int, List<TripStationMatch>>? StationMatches { get; init; }
    public List<string> Notes { get; } = [];
}

public sealed record TripGroupRow(string Key, int? Id, string? Detail, List<TripRow> Trips);

public sealed record TripGrouping(List<TripGroupRow> Groups, bool Overlap, string? OverlapNote);

/// <summary>
/// The filter and grouping behind <c>query_trips</c>: one narrow SQL query for the filtered trips,
/// grouped in memory. A user has thousands of trips, not millions, and it keeps the grouping the
/// same on every database.
/// </summary>
/// <remarks>
/// Whose trips: route instances whose route is on one of the user's maps, each counted once. That
/// is the one ownership rule; a trip put on a further map directly (RouteInstanceMap) is the same
/// trip, so <c>maps</c> filters and never sums.
/// </remarks>
public class TripQueryService(OVDBDatabaseContext dbContext, IStationTripMatcher matcher, IMatcherWarmupQueue warmupQueue)
{
    public const int MaxStationsInFilter = 20;

    public static readonly string[] GroupKeys =
        ["year", "month", "weekday", "hour", "route_type", "operator", "country", "region", "route", "line_number"];

    public const string CountingRule =
        "Each trip once, also when it is on several maps. km per route (its override distance, else its calculated length). " +
        "Times are local clock times at the station.";

    /// <param name="onlyTripIds">Restrict to these trips (still only the user's own). Not part of the filter a model sends.</param>
    public async Task<TripSet> LoadAsync(int userId, TripFilter? filter, CancellationToken cancellationToken, IReadOnlyCollection<int>? onlyTripIds = null)
    {
        filter ??= new TripFilter();
        var applied = new Dictionary<string, object>();

        var query = dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId));
        if (onlyTripIds != null)
        {
            query = query.Where(ri => onlyTripIds.Contains(ri.RouteInstanceId));
        }

        if (ParseDay(filter.From, "from") is { } from)
        {
            query = query.Where(ri => ri.Date >= from);
            applied["from"] = McpLookups.Day(from);
        }
        if (ParseDay(filter.To, "to") is { } to)
        {
            var end = to.AddDays(1);
            query = query.Where(ri => ri.Date < end);
            applied["to"] = McpLookups.Day(to);
        }

        if (filter.Maps is { Length: > 0 } maps)
        {
            var mine = await dbContext.Maps.AsNoTracking()
                .Where(m => m.UserId == userId && maps.Contains(m.MapId))
                .Select(m => new { m.MapId, m.Name })
                .ToListAsync(cancellationToken);
            var unknown = maps.Except(mine.Select(m => m.MapId)).ToList();
            if (unknown.Count > 0)
            {
                throw new McpException($"Not one of this user's maps: {string.Join(", ", unknown)}. get_profile lists the maps with their ids.");
            }
            query = query.Where(ri => ri.Route.RouteMaps.Any(rm => maps.Contains(rm.MapId))
                || ri.RouteInstanceMaps.Any(im => maps.Contains(im.MapId)));
            applied["maps"] = mine.Select(m => m.Name).ToList();
        }
        if (filter.RouteTypes is { Length: > 0 } types)
        {
            query = query.Where(ri => ri.Route.RouteTypeId != null && types.Contains(ri.Route.RouteTypeId.Value));
            applied["route_types"] = types;
        }
        if (filter.Operators is { Length: > 0 } operators)
        {
            query = query.Where(ri => ri.Route.Operators.Any(o => operators.Contains(o.Id)));
            applied["operators"] = operators;
        }
        if (filter.Regions is { Length: > 0 } regions)
        {
            // A route carries every level it crosses (country, province, sub-region), so a country's
            // id already covers its provinces.
            query = query.Where(ri => ri.Route.Regions.Any(r => regions.Contains(r.Id)));
            applied["regions"] = regions;
        }
        if (filter.Routes is { Length: > 0 } routes)
        {
            query = query.Where(ri => routes.Contains(ri.RouteId));
            applied["routes"] = routes;
        }
        if (!string.IsNullOrWhiteSpace(filter.LineNumber))
        {
            query = query.Where(NameMatch.Is<OVDB_database.Models.RouteInstance>(ri => ri.Route.LineNumber, filter.LineNumber));
            applied["line_number"] = filter.LineNumber.Trim();
        }
        foreach (var property in filter.Properties ?? [])
        {
            if (string.IsNullOrWhiteSpace(property.Key))
            {
                throw new McpException("A property filter needs a key. get_profile lists the property keys in use.");
            }
            var key = property.Key;
            if (property.Value == null)
            {
                query = query.Where(ri => ri.RouteInstanceProperties.Any(p => p.Key == key));
            }
            else if (bool.TryParse(property.Value, out var flag))
            {
                var text = property.Value.Trim().ToLowerInvariant();
                query = query.Where(ri => ri.RouteInstanceProperties.Any(p => p.Key == key
                    && (p.Bool == flag || (p.Value != null && p.Value.ToLower() == text))));
            }
            else
            {
                var text = property.Value.Trim().ToLowerInvariant();
                query = query.Where(ri => ri.RouteInstanceProperties.Any(p => p.Key == key && p.Value != null && p.Value.ToLower() == text));
            }
        }
        if (filter.Properties is { Length: > 0 })
        {
            applied["properties"] = filter.Properties.Select(p => p.Value == null ? p.Key : $"{p.Key}={p.Value}").ToList();
        }
        switch (filter.Source?.Trim().ToLowerInvariant())
        {
            case null or "":
                break;
            case "traewelling":
                query = query.Where(ri => ri.TrawellingStatusId != null || ri.TrawellingStatusUuid != null);
                applied["source"] = "traewelling";
                break;
            case "manual":
                query = query.Where(ri => ri.TrawellingStatusId == null && ri.TrawellingStatusUuid == null);
                applied["source"] = "manual";
                break;
            default:
                throw new McpException("source must be 'traewelling' or 'manual'.");
        }

        var trips = await query
            .Select(ri => new TripRow
            {
                TripId = ri.RouteInstanceId,
                RouteId = ri.RouteId,
                Date = ri.Date,
                Start = ri.StartTime,
                End = ri.EndTime,
                ScheduledStart = ri.ScheduledStartTime,
                ScheduledEnd = ri.ScheduledEndTime,
                DurationHours = ri.DurationHours,
                FromTraewelling = ri.TrawellingStatusId != null || ri.TrawellingStatusUuid != null,
                RouteName = ri.Route.Name,
                RouteNameNL = ri.Route.NameNL,
                From = ri.Route.From,
                To = ri.Route.To,
                LineNumber = ri.Route.LineNumber,
                OperatingCompany = ri.Route.OperatingCompany,
                RouteTypeId = ri.Route.RouteTypeId,
                RouteTypeName = ri.Route.RouteType!.Name,
                RouteTypeNameNL = ri.Route.RouteType.NameNL,
                DistanceKm = ri.Route.OverrideDistance != null && ri.Route.OverrideDistance > 0
                    ? ri.Route.OverrideDistance.Value
                    : ri.Route.CalculatedDistance
            })
            .ToListAsync(cancellationToken);

        Dictionary<int, List<TripStationMatch>>? stationMatches = null;
        var notes = new List<string>();
        if (filter.Stations is { Length: > 0 } stations)
        {
            (stationMatches, var withheld) = await MatchStationsAsync(userId, stations, cancellationToken);
            trips = trips.Where(t => stationMatches.ContainsKey(t.TripId)).ToList();
            applied["stations"] = stations;
            notes.Add("stations filter: " + StationEvidence.Explanation);
            if (withheld > 0)
            {
                notes.Add($"{withheld} non-train trips also pass within 300 m of these stations and are left out: a station is a railway station, and a train reaches it.");
            }
        }

        var set = new TripSet { Trips = trips, Applied = applied, StationMatches = stationMatches };
        set.Notes.AddRange(notes);
        return set;
    }

    /// <summary>
    /// Which of the user's trips reach which of the given stations, and how. Through the matcher's
    /// in-memory index, not SQL — the same answer the app's own station pages give.
    /// </summary>
    public async Task<(Dictionary<int, List<TripStationMatch>> Matches, int WithheldNonTrain)> MatchStationsAsync(
        int userId, IReadOnlyCollection<int> stationIds, CancellationToken cancellationToken)
    {
        if (stationIds.Count > MaxStationsInFilter)
        {
            throw new McpException($"At most {MaxStationsInFilter} stations in one filter; got {stationIds.Count}.");
        }
        var ids = stationIds.Distinct().ToList();
        var names = await dbContext.Stations.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Name })
            .ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);
        var unknown = ids.Where(id => !names.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
        {
            throw new McpException($"Unknown station id(s): {string.Join(", ", unknown)}. Use resolve with kind 'station' to find the id.");
        }
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && ids.Contains(v.StationId))
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);

        var matches = new Dictionary<int, List<TripStationMatch>>();
        var withheld = new HashSet<int>();
        foreach (var stationId in ids)
        {
            var found = await matcher.FindStationTripsAsync(userId, stationId, cancellationToken);
            foreach (var candidate in found.Offered)
            {
                if (!matches.TryGetValue(candidate.RouteInstanceId, out var list))
                {
                    matches[candidate.RouteInstanceId] = list = [];
                }
                list.Add(new TripStationMatch(stationId, names[stationId], StationEvidence.For(candidate, visits.GetValueOrDefault(stationId))));
            }
            withheld.UnionWith(found.Withheld.Select(c => c.RouteInstanceId));
        }
        withheld.ExceptWith(matches.Keys);
        return (matches, withheld.Count);
    }

    /// <summary>
    /// Splits trips into groups. A trip can land in several groups where the grouping allows it — a
    /// route lies in every country it crosses, and can have two operators — and then the groups do
    /// not add up to the total; the result says so rather than quietly splitting the distance.
    /// </summary>
    public async Task<TripGrouping> GroupAsync(int userId, IReadOnlyList<TripRow> trips, string groupBy, bool dutch, RegionIndex regions, CancellationToken cancellationToken)
    {
        Func<TripRow, IEnumerable<(string Key, int? Id, string? Detail)>> keysOf;
        string? overlapNote = null;

        switch (groupBy)
        {
            case "year":
                keysOf = t => [(t.Date.Year.ToString(CultureInfo.InvariantCulture), null, null)];
                break;
            case "month":
                keysOf = t => [(t.Date.ToString("yyyy-MM", CultureInfo.InvariantCulture), null, null)];
                break;
            case "weekday":
                keysOf = t => [(t.Date.DayOfWeek.ToString(), null, null)];
                break;
            case "hour":
                keysOf = t => [(t.Start is { } start ? start.Hour.ToString("00", CultureInfo.InvariantCulture) : NoStartTime, null, null)];
                break;
            case "route_type":
                keysOf = t => [(t.RouteTypeId == null ? "(no type)" : McpLookups.Pick(dutch, t.RouteTypeName, t.RouteTypeNameNL), t.RouteTypeId, null)];
                break;
            case "route":
                keysOf = t => [(McpLookups.Pick(dutch, t.RouteName, t.RouteNameNL), t.RouteId, RouteDetail(t))];
                break;
            case "line_number":
                keysOf = t => [(string.IsNullOrWhiteSpace(t.LineNumber) ? "(no line number)" : t.LineNumber.Trim(), null, null)];
                break;
            case "operator":
            {
                var byRoute = await RouteOperatorsAsync(userId, cancellationToken);
                var names = await OperatorNamesAsync(cancellationToken);
                keysOf = t =>
                {
                    var linked = byRoute[t.RouteId].Where(names.ContainsKey).ToList();
                    if (linked.Count > 0)
                    {
                        return linked.Select(id => (names[id], (int?)id, (string?)null));
                    }
                    // Not linked to a known operator: fall back to what the route itself says.
                    return [(string.IsNullOrWhiteSpace(t.OperatingCompany) ? "(no operator)" : t.OperatingCompany.Trim(), null, null)];
                };
                overlapNote = "A route run by two operators counts in full under each.";
                break;
            }
            case "country":
            case "region":
            {
                var byRoute = await RouteRegionsAsync(userId, cancellationToken);
                var countries = groupBy == "country";
                keysOf = t =>
                {
                    var own = byRoute[t.RouteId].Where(id => regions.Find(id) != null && regions.IsCountry(id) == countries).ToList();
                    if (own.Count == 0)
                    {
                        return [(countries ? "(no country)" : "(no region below country level)", null, null)];
                    }
                    return own.Select(id => countries
                        ? (McpLookups.Pick(dutch, regions.Find(id)!.Name, regions.Find(id)!.NameNL), (int?)id, regions.Find(id)!.Flag)
                        : (regions.Path(id, dutch), (int?)id, (string?)null));
                };
                overlapNote = countries
                    ? "A cross-border trip counts in full, with its whole distance, in every country its route crosses."
                    : "A trip counts in full, with its whole distance, in every region its route crosses — and regions nest (province and sub-region are both listed).";
                break;
            }
            default:
                throw new McpException($"group_by must be one of: {string.Join(", ", GroupKeys)}.");
        }

        var groups = new Dictionary<(string, int?), TripGroupRow>();
        var overlap = false;
        foreach (var trip in trips)
        {
            var count = 0;
            foreach (var (key, id, detail) in keysOf(trip))
            {
                count++;
                if (!groups.TryGetValue((key, id), out var group))
                {
                    groups[(key, id)] = group = new TripGroupRow(key, id, detail, []);
                }
                group.Trips.Add(trip);
            }
            overlap |= count > 1;
        }

        return new TripGrouping(groups.Values.ToList(), overlap, overlap ? overlapNote : null);
    }

    public const string NoStartTime = "(no start time)";

    private static readonly string[] Weekdays =
        [nameof(DayOfWeek.Monday), nameof(DayOfWeek.Tuesday), nameof(DayOfWeek.Wednesday), nameof(DayOfWeek.Thursday),
         nameof(DayOfWeek.Friday), nameof(DayOfWeek.Saturday), nameof(DayOfWeek.Sunday)];

    /// <summary>The natural order of a grouping's keys: chronological for time, Monday first for weekdays.</summary>
    public static IEnumerable<TripGroupRow> InKeyOrder(IEnumerable<TripGroupRow> groups, string groupBy) => groupBy == "weekday"
        ? groups.OrderBy(g => Array.IndexOf(Weekdays, g.Key))
        : groups.OrderBy(g => g.Key.StartsWith('(')).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

    public static bool HasNaturalOrder(string groupBy) => groupBy is "year" or "month" or "weekday" or "hour";

    private static string? RouteDetail(TripRow trip)
    {
        var ends = string.IsNullOrWhiteSpace(trip.From) && string.IsNullOrWhiteSpace(trip.To) ? null : $"{trip.From} – {trip.To}";
        return string.IsNullOrWhiteSpace(trip.LineNumber) ? ends : ends == null ? trip.LineNumber : $"{trip.LineNumber}: {ends}";
    }

    /// <summary>Route → linked operators, for the user's routes.</summary>
    public async Task<ILookup<int, int>> RouteOperatorsAsync(int userId, CancellationToken cancellationToken)
    {
        var rows = await dbContext.Routes.AsNoTracking()
            .Where(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .SelectMany(r => r.Operators, (r, o) => new { r.RouteId, OperatorId = o.Id })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(r => r.RouteId, r => r.OperatorId);
    }

    /// <summary>Route → regions (every level the route crosses), for the user's routes.</summary>
    public async Task<ILookup<int, int>> RouteRegionsAsync(int userId, CancellationToken cancellationToken)
    {
        var rows = await dbContext.Routes.AsNoTracking()
            .Where(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .SelectMany(r => r.Regions, (r, region) => new { r.RouteId, RegionId = region.Id })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(r => r.RouteId, r => r.RegionId);
    }

    /// <summary>Operator id → its first name (an operator can carry several spellings).</summary>
    public async Task<Dictionary<int, string>> OperatorNamesAsync(CancellationToken cancellationToken)
    {
        var rows = await dbContext.Operators.AsNoTracking()
            .Select(o => new { o.Id, o.Names })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(o => o.Id, o => o.Names.FirstOrDefault() ?? $"operator {o.Id}");
    }

    public static DateTime? ParseDay(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return day.ToDateTime(TimeOnly.MinValue);
        }
        throw new McpException($"'{field}' must be a date as YYYY-MM-DD; got '{value}'.");
    }
}
