#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using OV_DB.Mcp.Tools;
using OV_DB.Models;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Enums;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Changes;

/// <summary>What was asked for, as stored with the change. Times are clock-face times at the station.</summary>
public sealed class AddTripRequest
{
    public int RouteId { get; set; }
    public DateTime Date { get; set; }
    public DateTime? Start { get; set; }
    public DateTime? End { get; set; }
    public DateTime? ScheduledStart { get; set; }
    public DateTime? ScheduledEnd { get; set; }
    public List<TripPropertyInput> Properties { get; set; } = [];
    public List<int> ExtraMaps { get; set; } = [];
    /// <summary>The stations the preview proposed: applying may mark these and no others.</summary>
    public List<int> ProposedStations { get; set; } = [];
    /// <summary>The Träwelling check-in this trip imports (its key), as the app's own import does.</summary>
    public string? TraewellingStatusId { get; set; }
}

/// <summary>A stored inbox row, kept so undoing an import can put the check-in back in the inbox.</summary>
public sealed class InboxRowSnapshot
{
    public int? TrawellingStatusId { get; set; }
    public string? TrawellingStatusUuid { get; set; }
    public string PayloadJson { get; set; } = "";
    public TrawellingInboxSource Source { get; set; }
    public DateTime? DepartureAt { get; set; }
    public DateTime ReceivedAt { get; set; }
    public DateTime LastEventAt { get; set; }
    /// <summary>Waiting, or a conflict. Results stored before this was kept read as waiting, which is what they were.</summary>
    public TrawellingInboxState State { get; set; }

    public static InboxRowSnapshot Of(TrawellingInboxStatus row) => new()
    {
        TrawellingStatusId = row.TrawellingStatusId,
        TrawellingStatusUuid = row.TrawellingStatusUuid,
        PayloadJson = row.PayloadJson,
        Source = row.Source,
        DepartureAt = row.DepartureAt,
        ReceivedAt = row.ReceivedAt,
        LastEventAt = row.LastEventAt,
        State = row.State
    };

    /// <summary>The row again, as it was.</summary>
    public TrawellingInboxStatus ToRow(int userId) => new()
    {
        UserId = userId,
        TrawellingStatusId = TrawellingStatusId,
        TrawellingStatusUuid = TrawellingStatusUuid,
        PayloadJson = PayloadJson,
        State = State,
        Source = Source,
        DepartureAt = DepartureAt,
        ReceivedAt = ReceivedAt,
        LastEventAt = LastEventAt
    };
}

/// <summary>A property (tag) on a trip: a key with a text value, or a yes/no.</summary>
public sealed class TripPropertyInput
{
    public string Key { get; set; } = "";
    public string? Value { get; set; }
    public bool? Bool { get; set; }
}

/// <summary>What applying it wrote, kept so the undo knows what to take back and can tell if any of it changed since.</summary>
public sealed class AddTripResult
{
    public int TripId { get; set; }
    /// <summary>The trip as saved: an undo refuses once it no longer looks like this.</summary>
    public string TripSnapshot { get; set; } = "";
    public List<VisitTouched> Visits { get; set; } = [];
    /// <summary>The inbox row the import removed, to restore on undo.</summary>
    public InboxRowSnapshot? CheckIn { get; set; }
}

/// <summary>One station visit the change marked: how it was before, and how the change left it.</summary>
public sealed class VisitTouched
{
    public int StationId { get; set; }
    public string StationName { get; set; } = "";
    /// <summary>There was no visit before: the undo removes it again.</summary>
    public bool WasNew { get; set; }
    public VisitState? Before { get; set; }
    public VisitState After { get; set; } = new();
}

public sealed class VisitState
{
    public DateTime? FirstStoppedDate { get; set; }
    public int? FirstStoppedTripId { get; set; }
    public DateTime? FirstEntryExitDate { get; set; }
    public int? FirstEntryExitTripId { get; set; }
    public bool DatingSkipped { get; set; }

    public static VisitState Of(StationVisit visit) => new()
    {
        FirstStoppedDate = visit.FirstStoppedDate,
        FirstStoppedTripId = visit.FirstStoppedRouteInstanceId,
        FirstEntryExitDate = visit.FirstEntryExitDate,
        FirstEntryExitTripId = visit.FirstEntryExitRouteInstanceId,
        DatingSkipped = visit.DatingSkipped
    };

    public bool SameAs(VisitState other) =>
        FirstStoppedDate == other.FirstStoppedDate && FirstStoppedTripId == other.FirstStoppedTripId &&
        FirstEntryExitDate == other.FirstEntryExitDate && FirstEntryExitTripId == other.FirstEntryExitTripId;
}

/// <summary>A station the preview proposes to mark, and what marking it would change.</summary>
public sealed class StationProposal
{
    public int StationId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Always <c>got_on_off</c> for now: the route's ends are the only stations a plain trip says anything about.</summary>
    public string Level { get; set; } = VisitLevels.GotOnOff;
    /// <summary><c>new</c>, or <c>earlier_first_date</c> when the station is already marked and this trip predates it.</summary>
    public string Effect { get; set; } = "new";
    public string Why { get; set; } = "";
}

/// <summary>What the user is shown before anything is written.</summary>
public sealed class ChangePreview
{
    public string Summary { get; set; } = "";
    public Dictionary<string, string> Diff { get; set; } = [];
    public List<string>? Warnings { get; set; }
    public List<StationProposal>? StationVisits { get; set; }
    /// <summary>Why no station is proposed, when none is: so an empty list is not read as a missing field.</summary>
    public string? StationVisitsNote { get; set; }
    /// <summary>What undoing it will do, and when it will refuse.</summary>
    public string Undo { get; set; } = "";
}

/// <summary>
/// Adding a trip to a route the user already has: the checks and warnings before, the save through
/// the app's own trip service, and taking it back.
/// </summary>
/// <remarks>
/// Nothing here writes a trip or a station visit itself. Trips go through
/// <see cref="IRouteInstanceService"/> — the path <c>PUT api/routes/instances</c> takes — and visits
/// through <see cref="IStationVisitService"/>, so the app's rules cannot be bypassed from here.
/// </remarks>
public class AddTripChange(
    OVDBDatabaseContext dbContext,
    IRouteInstanceService routeInstances,
    IStationVisitService stationVisits,
    IStationTripMatcher matcher,
    ITrawellingService traewelling,
    McpLookups lookups) : IChangeKind
{
    public const string KindName = "add_trip";
    public string Kind => KindName;

    public const string UndoNote =
        "Can be undone for 7 days: the trip is deleted and any station visit it marked is put back as it was. " +
        "Undo refuses once the trip or one of those visits has been edited in the app.";

    // ---- prepare ---------------------------------------------------------------------------------

    public async Task<(AddTripRequest Request, ChangePreview Preview)> PrepareAsync(
        int userId, int routeId, string? date, string? startTime, string? endTime, string? scheduledStartTime, string? scheduledEndTime,
        IReadOnlyList<TripPropertyInput>? properties, IReadOnlyList<int>? extraMaps, DateTime today, CancellationToken cancellationToken,
        string? traewellingStatusId = null)
    {
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);

        // Importing a check-in: its times unless others were given, as the app's import fills them.
        TrawellingTripDto? checkIn = null;
        TraewellingStatusKey statusKey = default;
        if (!string.IsNullOrWhiteSpace(traewellingStatusId))
        {
            (checkIn, statusKey) = await WaitingCheckInAsync(userId, traewellingStatusId, cancellationToken);
            var given = CheckInTimes.Of(checkIn);
            date ??= given.Date;
            startTime ??= given.Start;
            endTime ??= given.End;
            scheduledStartTime ??= given.ScheduledStart;
            scheduledEndTime ??= given.ScheduledEnd;
        }
        var route = await dbContext.Routes.AsNoTracking()
            .Where(r => r.RouteId == routeId && r.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Select(r => new
            {
                r.Name, r.NameNL, r.From, r.To, r.LineNumber, Type = r.RouteType!.Name, TypeNL = r.RouteType.NameNL,
                Km = r.OverrideDistance != null && r.OverrideDistance > 0 ? r.OverrideDistance.Value : r.CalculatedDistance
            })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new McpException($"Route {routeId} is not one of the user's routes. Use resolve with kind 'route' to find it; a line they have never ridden has to be imported in the app first.");

        var warnings = new List<string>();
        var (day, start, end, scheduledStart, scheduledEnd) = ParseWhen(date, startTime, endTime, scheduledStartTime, scheduledEndTime, today, warnings);

        var cleanProperties = CleanProperties(properties);

        var requestedMaps = (extraMaps ?? []).Distinct().ToList();
        var ownMaps = await dbContext.Maps.AsNoTracking()
            .Where(m => m.UserId == userId && requestedMaps.Contains(m.MapId))
            .Select(m => new { m.MapId, m.Name })
            .ToListAsync(cancellationToken);
        var foreign = requestedMaps.Except(ownMaps.Select(m => m.MapId)).ToList();
        if (foreign.Count > 0)
        {
            throw new McpException($"Not maps of this user: {string.Join(", ", foreign)}. get_profile lists their maps.");
        }

        var request = new AddTripRequest
        {
            RouteId = routeId,
            Date = day,
            Start = start,
            End = end,
            ScheduledStart = scheduledStart,
            ScheduledEnd = scheduledEnd,
            Properties = cleanProperties,
            ExtraMaps = requestedMaps,
            TraewellingStatusId = statusKey.IsEmpty ? null : statusKey.ToString()
        };
        switch (await routeInstances.ValidateAsync(userId, ToUpdate(request), cancellationToken))
        {
            case RouteInstanceSaveStatus.AlreadyImported:
                throw new McpException($"Check-in {request.TraewellingStatusId} has already been imported as a trip.");
            case RouteInstanceSaveStatus.RouteNotFound:
                throw new McpException($"Route {routeId} cannot take a trip from this user.");
        }

        warnings.AddRange(await DuplicateWarningsAsync(userId, request, dutch, cancellationToken));
        if (checkIn != null)
        {
            if (string.IsNullOrWhiteSpace(route.From) || string.IsNullOrWhiteSpace(route.To))
            {
                warnings.Add($"The check-in runs {checkIn.Transport?.Origin?.Name} → {checkIn.Transport?.Destination?.Name}, and the route has no start and end set, so they cannot be compared: check its name.");
            }
            else if (!EndsMatch(route.From, route.To, checkIn))
            {
                warnings.Add($"The check-in runs {checkIn.Transport?.Origin?.Name} → {checkIn.Transport?.Destination?.Name}, and the route's ends are {route.From} – {route.To}. Check it is the right route (the names can differ for the same station).");
            }
            else if (RunsTheOtherWay(route.From, route.To, checkIn))
            {
                warnings.Add($"The route runs {route.From} → {route.To}, and the check-in the other way. Fine if the user keeps one route for both directions; if they keep one per direction, the other one is the right route.");
            }
            warnings.AddRange(CheckInWarnings(checkIn, route.LineNumber, route.Km));
        }
        var proposals = await ProposeStationsAsync(userId, request, cancellationToken);
        request.ProposedStations = proposals.Select(p => p.StationId).ToList();

        var routeName = McpLookups.Pick(dutch, route.Name, route.NameNL);
        var diff = new Dictionary<string, string>
        {
            ["route"] = $"{routeName} (route {routeId})",
            ["date"] = McpLookups.Day(day)
        };
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                diff[key] = value;
            }
        }
        Add("ends", string.IsNullOrWhiteSpace(route.From) && string.IsNullOrWhiteSpace(route.To) ? null : $"{route.From} – {route.To}");
        Add("line_number", route.LineNumber);
        Add("type", McpLookups.Pick(dutch, route.Type, route.TypeNL));
        Add("start", McpLookups.LocalTime(start));
        Add("end", McpLookups.LocalTime(end));
        Add("scheduled_start", McpLookups.LocalTime(scheduledStart));
        Add("scheduled_end", McpLookups.LocalTime(scheduledEnd));
        Add("properties", cleanProperties.Count == 0 ? null : string.Join("; ", cleanProperties.Select(p => p.Value != null ? $"{p.Key}: {p.Value}" : $"{p.Key}: {(p.Bool == true ? "yes" : "no")}")));
        Add("also_on_maps", ownMaps.Count == 0 ? null : string.Join(", ", ownMaps.Select(m => m.Name)));
        Add("imports_check_in", checkIn == null ? null
            : $"{request.TraewellingStatusId}: {checkIn.Transport?.LineName} {checkIn.Transport?.Origin?.Name} → {checkIn.Transport?.Destination?.Name} (it leaves the Träwelling inbox)");
        Add("check_in_note", NoteLine(checkIn));

        var times = start.HasValue ? $", {start:HH:mm}" + (end.HasValue ? $"–{end:HH:mm}" : "") : "";
        var preview = new ChangePreview
        {
            Summary = (checkIn == null ? "Add a trip" : "Import Träwelling check-in " + request.TraewellingStatusId + " as a trip") +
                $" on {routeName} on {McpLookups.Day(day)}{times}.",
            Diff = diff,
            Warnings = warnings.Count > 0 ? warnings : null,
            StationVisits = proposals.Count > 0 ? proposals : null,
            StationVisitsNote = proposals.Count > 0 ? null
                : "Nothing to propose: the stations at the route's ends are already marked got on/off from this date or earlier, or are no railway stations.",
            Undo = checkIn == null ? UndoNote : UndoNote + " Undoing an import puts the check-in back in the Träwelling inbox."
        };
        return (request, preview);
    }

    /// <summary>The text written with a check-in, and that it is not kept: neither does the app's own import.</summary>
    public static string? NoteLine(TrawellingTripDto? checkIn) => string.IsNullOrWhiteSpace(checkIn?.Body) ? null
        : $"\"{checkIn.Body.Trim()}\" — not saved with the trip; put it in a property if it should be kept.";

    /// <summary>A check-in still waiting in the inbox, by the id traewelling_inbox gave; refused when it is not waiting.</summary>
    public async Task<(TrawellingTripDto CheckIn, TraewellingStatusKey Key)> WaitingCheckInAsync(int userId, string statusId, CancellationToken cancellationToken)
    {
        var stored = await traewelling.GetStoredCheckInAsync(userId, TraewellingStatusKey.Parse(statusId.Trim()), cancellationToken)
            ?? throw new McpException(
                $"Check-in {statusId} is not waiting in the Träwelling inbox: it may be imported or ignored already, or never have arrived. traewelling_inbox lists what is waiting.");
        return (stored.Trip, TraewellingStatusKey.Of(stored.Row));
    }

    /// <summary>
    /// What says a check-in was ridden on another line than the route: its line name against the
    /// route's line number, and its distance against the route's — the route's km is what will count.
    /// </summary>
    public static List<string> CheckInWarnings(TrawellingTripDto checkIn, string? routeLine, double routeKm)
    {
        var warnings = new List<string>();
        var line = checkIn.Transport?.LineName;
        // Träwelling often gives only the kind of train ("Intercity", "Sprinter"): that names no line.
        if (!string.IsNullOrWhiteSpace(line) && line.Any(char.IsDigit) && !string.IsNullOrWhiteSpace(routeLine) && !SameLine(line, routeLine))
        {
            warnings.Add($"The check-in is on {line.Trim()}, and the route's line number is {routeLine.Trim()}. Check it is the right route: another line between the same stations may be the one ridden.");
        }
        if (checkIn.Transport is { Distance: > 0 } transport && routeKm > 0)
        {
            var checkInKm = transport.Distance / 1000.0;
            // Lines curve differently and Träwelling measures its own way: only a clear difference counts.
            if (Math.Abs(routeKm - checkInKm) > Math.Max(3, 0.2 * checkInKm))
            {
                warnings.Add(
                    $"The check-in covers {McpLookups.Km(checkInKm).ToString(CultureInfo.InvariantCulture)} km and the route is {McpLookups.Km(routeKm).ToString(CultureInfo.InvariantCulture)} km, which is what this trip will count. " +
                    (routeKm > checkInKm
                        ? "The route runs further than the ride: a route between the check-in's own stations (or a section of the line, prepare_import_route) fits better."
                        : "The route is shorter than the ride: check the check-in's stations."));
            }
        }
        return warnings;
    }

    /// <summary>
    /// Whether two line names are the same line: "RE 5" and "RE5", or "12" and "Bus 12" (one side has
    /// only the number). "ICE 240" and "IC 77" are not.
    /// </summary>
    public static bool SameLine(string a, string b)
    {
        static string Compact(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());
        var (x, y) = (Compact(a), Compact(b));
        if (x == y)
        {
            return true;
        }
        var (dx, dy) = (Digits(x), Digits(y));
        if (dx.Length == 0 || dy.Length == 0)
        {
            // A kind of train without its number: "IC" and "IC 3500" (but not "IC" and "ICE 240").
            static string Letters(string s) => new(s.Where(char.IsLetter).ToArray());
            return (dx.Length == 0 && x == Letters(y)) || (dy.Length == 0 && y == Letters(x));
        }
        return dx == dy && (dx == x || dy == y);
    }

    /// <summary>Whether a check-in runs from a route's end to its start, and not also the route's own way (a loop).</summary>
    public static bool RunsTheOtherWay(string? from, string? to, TrawellingTripDto checkIn)
    {
        var origin = checkIn.Transport?.Origin?.Name;
        var destination = checkIn.Transport?.Destination?.Name;
        bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && TripTools.SameStationName(a, b);
        return Same(from, destination) && Same(to, origin) && !(Same(from, origin) && Same(to, destination));
    }

    /// <summary>Whether a check-in's two stations match a route's two ends by name, either way round.</summary>
    public static bool EndsMatch(string? from, string? to, TrawellingTripDto checkIn)
    {
        var origin = checkIn.Transport?.Origin?.Name;
        var destination = checkIn.Transport?.Destination?.Name;
        bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && TripTools.SameStationName(a, b);
        return (Same(from, origin) && Same(to, destination)) || (Same(from, destination) && Same(to, origin));
    }

    /// <summary>The day and the clock times of a ride, as typed: checked, and with what is odd about them added to the warnings.</summary>
    public static (DateTime Day, DateTime? Start, DateTime? End, DateTime? ScheduledStart, DateTime? ScheduledEnd) ParseWhen(
        string? date, string? startTime, string? endTime, string? scheduledStartTime, string? scheduledEndTime, DateTime today, List<string> warnings)
    {
        var day = TripQueryService.ParseDay(date, "date")
            ?? throw new McpException("A trip needs a date (YYYY-MM-DD): the day it was ridden.");
        var start = ParseTime(startTime, day, "start_time");
        var end = ParseTime(endTime, day, "end_time");
        var scheduledStart = ParseTime(scheduledStartTime, day, "scheduled_start_time");
        var scheduledEnd = ParseTime(scheduledEndTime, day, "scheduled_end_time");

        // A bare clock time is on the trip's own day; an arrival "before" the departure is the next morning.
        if (start.HasValue && end.HasValue && end < start && IsClockOnly(endTime))
        {
            end = end.Value.AddDays(1);
            warnings.Add($"The arrival ({end:HH:mm}) is before the departure, so it is taken as the next day ({McpLookups.Day(end.Value)}).");
        }
        if (scheduledStart.HasValue && scheduledEnd.HasValue && scheduledEnd < scheduledStart && IsClockOnly(scheduledEndTime))
        {
            scheduledEnd = scheduledEnd.Value.AddDays(1);
        }
        if (start.HasValue && end.HasValue && end < start)
        {
            throw new McpException($"end_time ({McpLookups.LocalTime(end)}) is before start_time ({McpLookups.LocalTime(start)}).");
        }
        if (start.HasValue && end.HasValue && end - start > TimeSpan.FromHours(48))
        {
            throw new McpException("The trip would last more than two days: check the times.");
        }
        if (start.HasValue && Math.Abs((start.Value.Date - day).TotalDays) > 1)
        {
            warnings.Add($"start_time is on {McpLookups.Day(start.Value)}, the trip's date is {McpLookups.Day(day)}.");
        }
        if (day > today.AddDays(1))
        {
            warnings.Add($"{McpLookups.Day(day)} is in the future. OVDB records rides that happened.");
        }
        if (day.Year < 1900)
        {
            throw new McpException($"{McpLookups.Day(day)} is not a plausible date for a trip.");
        }
        return (day, start, end, scheduledStart, scheduledEnd);
    }

    public static List<TripPropertyInput> CleanProperties(IReadOnlyList<TripPropertyInput>? properties)
    {
        var cleanProperties = (properties ?? [])
            .Select(p => new TripPropertyInput { Key = (p.Key ?? "").Trim(), Value = string.IsNullOrWhiteSpace(p.Value) ? null : p.Value.Trim(), Bool = p.Bool })
            .ToList();
        if (cleanProperties.Any(p => p.Key.Length == 0))
        {
            throw new McpException("Every property needs a key. resolve with kind 'property' lists the keys the user already uses.");
        }
        if (cleanProperties.Any(p => p.Value == null && p.Bool == null))
        {
            throw new McpException("Every property needs a value (text) or a bool (yes/no).");
        }
        return cleanProperties;
    }

    /// <summary>The things that usually mean this ride is already in OVDB, or about to be.</summary>
    public async Task<List<string>> DuplicateWarningsAsync(int userId, AddTripRequest request, bool dutch, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var nextDay = request.Date.AddDays(1);
        var sameDay = await dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Where(ri => ri.Date >= request.Date && ri.Date < nextDay)
            .Select(ri => new { ri.RouteInstanceId, ri.RouteId, ri.StartTime, ri.EndTime, ri.Route.Name, ri.Route.NameNL, ri.TrawellingStatusId, ri.TrawellingStatusUuid })
            .ToListAsync(cancellationToken);

        var sameRoute = sameDay.Where(t => t.RouteId == request.RouteId).ToList();
        if (sameRoute.Count > 0)
        {
            var listed = string.Join(", ", sameRoute.Select(t => $"trip {t.RouteInstanceId}" + (t.StartTime.HasValue ? $" at {t.StartTime:HH:mm}" : "")));
            warnings.Add($"This route already has {(sameRoute.Count == 1 ? "a trip" : sameRoute.Count + " trips")} on {McpLookups.Day(request.Date)} ({listed}). Adding another is right only for a second ride that day.");
        }

        if (request.Start.HasValue && request.End.HasValue)
        {
            var overlapping = sameDay
                .Where(t => t.RouteId != request.RouteId && t.StartTime.HasValue && t.EndTime.HasValue)
                .Where(t => t.StartTime < request.End && request.Start < t.EndTime)
                .ToList();
            foreach (var other in overlapping)
            {
                var imported = other.TrawellingStatusId != null || other.TrawellingStatusUuid != null ? ", imported from Träwelling" : "";
                warnings.Add(
                    $"Trip {other.RouteInstanceId} on {McpLookups.Pick(dutch, other.Name, other.NameNL)} ({other.StartTime:HH:mm}–{other.EndTime:HH:mm}{imported}) is at the same time: " +
                    "the same ride may already be recorded, on another route or in legs.");
            }
        }

        // Stored departures are UTC and the trip's date is a local day, so look a little either side.
        var (waiting, _, _) = await traewelling.GetStoredCheckInsAsync(userId, request.Date.AddHours(-14), nextDay.AddHours(14), McpLookups.MaxRows, cancellationToken);
        var thatDay = waiting
            .Where(t => t.Id != request.TraewellingStatusId)
            .Where(t => (t.Transport?.Origin?.DepartureReal ?? t.Transport?.Origin?.DepartureScheduled)?.Date == request.Date)
            .ToList();
        if (thatDay.Count > 0)
        {
            DateTime? Departs(TrawellingTripDto t) => t.Transport?.Origin?.DepartureReal ?? t.Transport?.Origin?.DepartureScheduled;
            DateTime? Arrives(TrawellingTripDto t) => t.Transport?.Destination?.ArrivalReal ?? t.Transport?.Destination?.ArrivalScheduled;
            // A ride typed by hand: a check-in leaving within half an hour of it is very likely the
            // same one. Importing a check-in: the others are separate check-ins, so only one at the
            // same time (a ride checked into twice) is — the leg before a change of trains is not.
            var close = request.Start is not { } start ? []
                : request.TraewellingStatusId == null
                    ? thatDay.Where(t => Departs(t) is { } at && Math.Abs((at - start).TotalMinutes) <= 30).ToList()
                    : thatDay.Where(t => Departs(t) is { } at && Arrives(t) is { } until
                        && at < (request.End ?? start.AddMinutes(1)) && start < until).ToList();
            string Describe(TrawellingTripDto t) =>
                $"{t.Id}: {t.Transport?.LineName} {t.Transport?.Origin?.Name} → {t.Transport?.Destination?.Name} at {Departs(t):HH:mm}";
            if (close.Count > 0)
            {
                warnings.Add(
                    $"A Träwelling check-in at nearly the same time is waiting in the inbox — {string.Join("; ", close.Select(Describe))}. " +
                    "If it is this ride, import it instead: prepare_add_trip with traewelling_status_id, which brings its exact times and takes it out of the inbox.");
            }
            else if (request.TraewellingStatusId == null)
            {
                // Other legs of the day, most likely: worth a line, not a list. Left out when importing
                // one of them, where the rest are simply the day's other check-ins.
                warnings.Add(
                    $"{thatDay.Count} other Träwelling check-in(s) from this day are waiting in the inbox, none at this time. " +
                    $"traewelling_inbox with date {McpLookups.Day(request.Date)} lists them.");
            }
        }
        return warnings;
    }

    /// <summary>
    /// The route's two ends, where the user must have been on the platform. Stations the line only
    /// passes are never proposed: nothing says the train stopped there.
    /// </summary>
    private async Task<List<StationProposal>> ProposeStationsAsync(int userId, AddTripRequest request, CancellationToken cancellationToken)
    {
        var ends = (await matcher.FindStationsForRouteAsync(userId, request.RouteId, cancellationToken))
            .Where(candidate => candidate.Evidence == VisitEvidence.RouteEndpoint)
            .ToList();
        if (ends.Count == 0)
        {
            return [];
        }
        var ids = ends.Select(e => e.StationId).ToList();
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && ids.Contains(v.StationId))
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        var proposals = new List<StationProposal>();
        foreach (var end in ends)
        {
            if (!visits.TryGetValue(end.StationId, out var visit))
            {
                proposals.Add(new StationProposal
                {
                    StationId = end.StationId,
                    Name = end.StationName,
                    Effect = "new",
                    Why = "The route starts or ends here and the station is not marked visited."
                });
            }
            else if (!visit.FirstEntryExitDate.HasValue || request.Date < visit.FirstEntryExitDate)
            {
                proposals.Add(new StationProposal
                {
                    StationId = end.StationId,
                    Name = end.StationName,
                    Effect = "earlier_first_date",
                    Why = visit.FirstEntryExitDate.HasValue
                        ? $"Already marked got on/off since {McpLookups.Day(visit.FirstEntryExitDate)}; this trip is earlier and would become the first."
                        : "Already marked, but not as got on/off; this trip would set that, dated from the trip."
                });
            }
        }
        return proposals;
    }

    // ---- apply -----------------------------------------------------------------------------------

    /// <summary>Saves the trip and marks the chosen stations. The caller owns the transaction.</summary>
    /// <exception cref="McpException">The data moved on since the change was prepared.</exception>
    public async Task<AddTripResult> ApplyAsync(int userId, AddTripRequest request, IReadOnlyDictionary<int, StationVisitLevel> markStations, CancellationToken cancellationToken)
    {
        var update = ToUpdate(request);
        // Checked again: the route or a map may have gone since the preview was made.
        var ownMaps = await routeInstances.OwnMapIdsAsync(userId, request.ExtraMaps, cancellationToken);
        if (ownMaps.Count != request.ExtraMaps.Count)
        {
            throw new McpException("One of the maps this trip was to go on no longer exists. Prepare the change again.");
        }

        // The inbox row goes when the trip is saved; kept here so an undo can put it back.
        InboxRowSnapshot? checkIn = null;
        if (TraewellingStatusKey.Parse(request.TraewellingStatusId) is { IsEmpty: false } key)
        {
            var stored = await traewelling.GetStoredCheckInAsync(userId, key, cancellationToken)
                ?? throw new McpException($"Check-in {request.TraewellingStatusId} is no longer waiting in the Träwelling inbox (imported or ignored since?). Nothing was added.");
            checkIn = InboxRowSnapshot.Of(stored.Row);
        }

        var saved = await routeInstances.SaveAsync(userId, update, cancellationToken);
        if (saved.Status == RouteInstanceSaveStatus.AlreadyImported)
        {
            throw new McpException($"Check-in {request.TraewellingStatusId} has been imported as a trip since. Nothing was added.");
        }
        if (saved.Status != RouteInstanceSaveStatus.Saved || saved.Instance == null)
        {
            throw new McpException($"Route {request.RouteId} is no longer one of the user's routes. Nothing was added.");
        }
        var tripId = saved.Instance.RouteInstanceId;

        var result = new AddTripResult { TripId = tripId, TripSnapshot = await SnapshotAsync(tripId, cancellationToken) ?? "", CheckIn = checkIn };
        if (markStations.Count > 0)
        {
            var stationIds = markStations.Keys.ToList();
            var names = await dbContext.Stations.AsNoTracking()
                .Where(s => stationIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);
            foreach (var (stationId, level) in markStations)
            {
                var existing = await stationVisits.GetAsync(userId, stationId, cancellationToken);
                var before = existing == null ? null : VisitState.Of(existing);
                var marked = await stationVisits.MarkFromTripAsync(userId, stationId, level, tripId, StationVisitSource.Assistant, cancellationToken);
                result.Visits.Add(new VisitTouched
                {
                    StationId = stationId,
                    StationName = names.GetValueOrDefault(stationId, ""),
                    WasNew = before == null,
                    Before = before,
                    After = VisitState.Of(marked)
                });
            }
        }
        return result;
    }

    public IReadOnlyList<int> ProposedStations(string requestJson) => Read<AddTripRequest>(requestJson).ProposedStations;

    async Task<(string ResultJson, AppliedChange Output)> IChangeKind.ApplyAsync(int userId, string requestJson, IReadOnlyCollection<int> markStations, CancellationToken cancellationToken)
    {
        var request = Read<AddTripRequest>(requestJson);
        // A plain trip only ever proposes its route's ends: got on or off.
        var result = await ApplyAsync(userId, request, markStations.ToDictionary(id => id, _ => StationVisitLevel.EntryExit), cancellationToken);
        return (JsonSerializer.Serialize(result), new AppliedChange
        {
            TripId = result.TripId,
            Link = lookups.RouteTripsLink(request.RouteId),
            StationsMarked = result.Visits.Count > 0 ? result.Visits.Select(v => v.StationName).ToList() : null
        });
    }

    Task<string?> IChangeKind.UndoRefusalAsync(int userId, string resultJson, CancellationToken cancellationToken) =>
        UndoRefusalAsync(userId, Read<AddTripResult>(resultJson), cancellationToken);

    async Task<string> IChangeKind.UndoAsync(int userId, string resultJson, CancellationToken cancellationToken)
    {
        var result = Read<AddTripResult>(resultJson);
        await UndoAsync(userId, result, cancellationToken);
        return $"Trip {result.TripId} was deleted.{VisitsPutBack(result)}" + (result.CheckIn != null ? " The check-in is back in the Träwelling inbox." : "");
    }

    public static string VisitsPutBack(AddTripResult result) =>
        result.Visits.Count == 0 ? "" : $" {result.Visits.Count} station visit{(result.Visits.Count == 1 ? "" : "s")} put back as before.";

    internal static T Read<T>(string? json) where T : class =>
        (string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<T>(json))
        ?? throw new McpException("This change has no usable record of what it was; it cannot be applied or undone.");

    // ---- undo ------------------------------------------------------------------------------------

    /// <summary>Why this change can no longer be undone, or null when it can.</summary>
    public async Task<string?> UndoRefusalAsync(int userId, AddTripResult result, CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(result.TripId, cancellationToken);
        if (snapshot == null)
        {
            return $"Trip {result.TripId} no longer exists: it was deleted in the app, so there is nothing left to undo.";
        }
        if (snapshot != result.TripSnapshot)
        {
            return $"Trip {result.TripId} was edited after it was added (its date, times, properties or maps differ). Undo would throw that edit away; delete the trip in the app if it should go.";
        }

        var touched = result.Visits.Select(v => v.StationId).ToList();
        foreach (var visit in result.Visits)
        {
            var current = await stationVisits.GetAsync(userId, visit.StationId, cancellationToken);
            if (current == null)
            {
                // Removed in the app since: nothing of ours left to take back there.
                continue;
            }
            if (!VisitState.Of(current).SameAs(visit.After))
            {
                return $"The station visit for {visit.StationName} was changed after this trip marked it. Undo would overwrite that change.";
            }
        }

        var datedSince = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && !touched.Contains(v.StationId))
            .Where(v => v.FirstStoppedRouteInstanceId == result.TripId || v.FirstEntryExitRouteInstanceId == result.TripId)
            .Select(v => v.Station.Name)
            .ToListAsync(cancellationToken);
        if (datedSince.Count > 0)
        {
            return $"A station visit was dated from this trip in the app since ({string.Join(", ", datedSince)}). Deleting the trip would silently take that date's source away.";
        }
        return null;
    }

    /// <summary>Puts the visits back and deletes the trip. Call only after <see cref="UndoRefusalAsync"/> said it may; the caller owns the transaction.</summary>
    public async Task UndoAsync(int userId, AddTripResult result, CancellationToken cancellationToken)
    {
        foreach (var visit in result.Visits)
        {
            await RestoreVisitAsync(userId, visit, cancellationToken);
        }
        await routeInstances.DeleteAsync(userId, result.TripId, cancellationToken);

        // An undone import goes back to waiting in the inbox, as it was before.
        if (result.CheckIn is { } row)
        {
            var key = new TraewellingStatusKey(row.TrawellingStatusId, row.TrawellingStatusUuid);
            if (!await dbContext.TrawellingInboxStatuses.Where(s => s.UserId == userId).WhereStatus(key).AnyAsync(cancellationToken))
            {
                dbContext.TrawellingInboxStatuses.Add(row.ToRow(userId));
                await dbContext.SaveChangesAsync(cancellationToken);
            }
        }
    }

    /// <summary>
    /// Puts a station visit back as it was before a change touched it: removed if the change made
    /// it, its dates and trips restored otherwise. Through the visit service, like every visit write.
    /// </summary>
    public async Task RestoreVisitAsync(int userId, VisitTouched visit, CancellationToken cancellationToken)
    {
        var current = await stationVisits.GetAsync(userId, visit.StationId, cancellationToken);
        if (current == null)
        {
            return;
        }
        if (visit.WasNew || visit.Before == null)
        {
            await stationVisits.UnmarkAsync(userId, visit.StationId, cancellationToken);
            return;
        }
        var before = visit.Before;
        await stationVisits.SetDatesAsync(userId, visit.StationId, new StationVisitDates
        {
            FirstStoppedDate = before.FirstStoppedDate,
            FirstStoppedRouteInstanceId = await StillThereAsync(userId, before.FirstStoppedTripId, cancellationToken),
            FirstEntryExitDate = before.FirstEntryExitDate,
            FirstEntryExitRouteInstanceId = await StillThereAsync(userId, before.FirstEntryExitTripId, cancellationToken)
        }, cancellationToken);
        // Setting dates takes a visit out of "cannot remember"; it was there before, so back it goes.
        if (before.DatingSkipped)
        {
            await stationVisits.SkipDatingAsync(userId, visit.StationId, cancellationToken);
        }
    }

    /// <summary>A trip id only if that trip is still the user's: a visit's date survives its trip, the link does not.</summary>
    private async Task<int?> StillThereAsync(int userId, int? tripId, CancellationToken cancellationToken) =>
        tripId is { } id && await dbContext.RouteInstances.AsNoTracking()
            .AnyAsync(ri => ri.RouteInstanceId == id && ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId), cancellationToken)
            ? id
            : null;

    // ---- shared ----------------------------------------------------------------------------------

    public static RouteInstanceUpdate ToUpdate(AddTripRequest request) => new()
    {
        TraewellingStatusId = request.TraewellingStatusId,
        RouteId = request.RouteId,
        Date = request.Date,
        StartTime = request.Start,
        EndTime = request.End,
        ScheduledStartTime = request.ScheduledStart,
        ScheduledEndTime = request.ScheduledEnd,
        RouteInstanceProperties = request.Properties
            .Select(p => new RouteInstancePropertyUpdate { Key = p.Key, Value = p.Value, Bool = p.Bool })
            .ToList(),
        RouteInstanceMaps = request.ExtraMaps.Select(id => new RouteInstanceMap { MapId = id }).ToList()
    };

    /// <summary>Everything about a trip the user can edit, as one comparable string; null when the trip is gone.</summary>
    public async Task<string?> SnapshotAsync(int tripId, CancellationToken cancellationToken)
    {
        var trip = await dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ri.RouteInstanceId == tripId)
            .Select(ri => new { ri.RouteId, ri.Date, ri.StartTime, ri.EndTime, ri.ScheduledStartTime, ri.ScheduledEndTime })
            .SingleOrDefaultAsync(cancellationToken);
        if (trip == null)
        {
            return null;
        }
        var properties = await dbContext.RouteInstanceProperties.AsNoTracking()
            .Where(p => p.RouteInstanceId == tripId)
            .Select(p => new { p.Key, p.Value, p.Bool })
            .ToListAsync(cancellationToken);
        var maps = await dbContext.Set<RouteInstanceMap>().AsNoTracking()
            .Where(m => m.RouteInstanceId == tripId)
            .Select(m => m.MapId)
            .ToListAsync(cancellationToken);
        return JsonSerializer.Serialize(new
        {
            trip.RouteId,
            trip.Date,
            trip.StartTime,
            trip.EndTime,
            trip.ScheduledStartTime,
            trip.ScheduledEndTime,
            Properties = properties.OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal).ToList(),
            Maps = maps.Order().ToList()
        });
    }

    private static bool IsClockOnly(string? value) => value != null && !value.Contains('T') && !value.Contains(' ');

    private static readonly string[] ClockFormats = ["H:mm", "HH:mm"];
    private static readonly string[] FullFormats = ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm"];

    /// <summary>A clock time on the trip's day ("14:02") or a full local time ("2025-05-03T14:02"). No time zones: clock-face time at the station.</summary>
    private static DateTime? ParseTime(string? value, DateTime day, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var text = value.Trim();
        if (TimeOnly.TryParseExact(text, ClockFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
        {
            return day.Date + clock.ToTimeSpan();
        }
        if (DateTime.TryParseExact(text, FullFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var full))
        {
            return full;
        }
        throw new McpException($"'{field}' must be a clock time (HH:mm, on the trip's date) or YYYY-MM-DDTHH:mm, as the station clock showed it — no time zone; got '{value}'.");
    }
}

/// <summary>A check-in's day and times as prepare_add_trip takes them, the real ones first: what the app's import fills in.</summary>
public sealed record CheckInTimes(string? Date, string? Start, string? End, string? ScheduledStart, string? ScheduledEnd)
{
    public static CheckInTimes Of(TrawellingTripDto checkIn)
    {
        var origin = checkIn.Transport?.Origin;
        var destination = checkIn.Transport?.Destination;
        static string? Stamp(DateTime? at) => at?.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
        return new CheckInTimes(
            McpLookups.Day(origin?.DepartureReal ?? origin?.DepartureScheduled),
            Stamp(origin?.DepartureReal ?? origin?.DepartureScheduled),
            Stamp(destination?.ArrivalReal ?? destination?.ArrivalScheduled),
            Stamp(origin?.DepartureScheduled),
            Stamp(destination?.ArrivalScheduled));
    }
}
