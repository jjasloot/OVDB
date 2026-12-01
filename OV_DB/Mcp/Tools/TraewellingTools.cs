#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OV_DB.Models;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Tools;

#pragma warning disable IDE1006, CA1707 // snake_case tool parameters: see TripTools

[McpServerToolType]
public class TraewellingTools(OVDBDatabaseContext dbContext, ITrawellingService traewelling, McpLookups lookups)
{
    private const string Unimported = "unimported";
    private const string Conflicts = "conflicts";

    [McpServerTool(Name = "traewelling_inbox", Title = "Träwelling inbox", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "What is waiting in the user's Träwelling inbox in OVDB. kind 'unimported': check-ins OVDB knows about that are not " +
        "trips yet (newest first) — a journey the user asks about may be here rather than in query_trips. kind 'conflicts': " +
        "imported trips whose check-in was edited or deleted on Träwelling afterwards. This reads what OVDB has stored; it " +
        "does not contact Träwelling, so it is as fresh as 'last_sync_utc'. With 'date', only the check-ins departing that " +
        "day, or with 'from' and 'to' a range of days ('last week'). from_station_id and to_station_id are the OVDB stations at the check-in's stops, where OVDB has one (query_trips " +
        "with filter stations [both] and stations_match 'all' finds the user's routes between them). To import an unimported check-in, prepare_add_trip with its status_id and the route it was ridden on; to ignore " +
        "one, or resolve a conflict, prepare_traewelling_action.")]
    public async Task<TraewellingInboxResult> TraewellingInbox(
        ClaimsPrincipal? user,
        [Description("'unimported' (default) or 'conflicts'.")] string? kind = null,
        [Description("Most items to return. Default 20, at most 100.")] int? limit = null,
        [Description("kind 'unimported' only: just the check-ins departing on this day (local date at the station), YYYY-MM-DD.")] string? date = null,
        [Description("kind 'unimported' only, instead of date: the first day of a range, YYYY-MM-DD (with to, or alone for 'since').")] string? from = null,
        [Description("kind 'unimported' only: the last day of the range, YYYY-MM-DD.")] string? to = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        // Left out, it is the inbox itself; the SDK's own error for a missing argument says nothing useful.
        var normalised = string.IsNullOrWhiteSpace(kind) ? Unimported : kind.Trim().ToLowerInvariant();
        if (normalised is not (Unimported or Conflicts))
        {
            throw new McpException($"kind must be '{Unimported}' or '{Conflicts}'.");
        }
        var max = Math.Clamp(limit ?? 20, 1, 100);

        var account = await dbContext.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw new McpException("This token's user no longer exists.");
        var result = new TraewellingInboxResult
        {
            Kind = normalised,
            Connected = !string.IsNullOrWhiteSpace(account.TrawellingAccessToken),
            Link = lookups.TraewellingLink()
        };
        result.Username = account.TrawellingUsername;
        if (!result.Connected)
        {
            // What was stored while the account was connected is still worth showing; only new
            // check-ins stop arriving.
            result.Link = lookups.ProfileLink();
            var anyStored = await dbContext.TrawellingInboxStatuses.AsNoTracking().AnyAsync(s => s.UserId == userId, cancellationToken);
            if (!anyStored)
            {
                result.Note = "Träwelling is not connected for this user, and OVDB holds no check-ins from it. The user can connect it on their profile page: see link.";
                return result;
            }
            result.Note = "Träwelling is not connected for this user right now, so nothing new arrives; it can be connected on the profile page (see link). Below is what OVDB stored while it was.";
        }
        result.LastSyncUtc = account.TrawellingLastSweepAt?.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);

        if (normalised == Unimported)
        {
            List<Models.TrawellingTripDto> stored;
            int total, unreadable;
            var day = TripQueryService.ParseDay(date, "date");
            var first = TripQueryService.ParseDay(from, "from");
            var last = TripQueryService.ParseDay(to, "to");
            if (day != null && (first != null || last != null))
            {
                throw new McpException("Give date for one day, or from and to for several; not both.");
            }
            if (day is { } one)
            {
                (first, last) = (one, one);
            }
            if (first != null || last != null)
            {
                if (first > last)
                {
                    throw new McpException("from is after to.");
                }
                // Stored departures are UTC and the days are local: a generous window, then the local date.
                var since = first ?? DateTime.MinValue.AddDays(1);
                var until = last ?? DateTime.MaxValue.AddDays(-2);
                (stored, _, unreadable) = await traewelling.GetStoredCheckInsAsync(userId,
                    first?.AddHours(-14), last?.AddDays(1).AddHours(14), McpLookups.MaxRows, cancellationToken);
                stored = stored.Where(t => (t.Transport?.Origin?.DepartureReal ?? t.Transport?.Origin?.DepartureScheduled)?.Date is { } local
                    && local >= since && local <= until).ToList();
                total = stored.Count;
                stored = stored.Take(max).ToList();
            }
            else
            {
                (stored, total, unreadable) = await traewelling.GetStoredInboxAsync(userId, max, cancellationToken);
            }
            result.Total = total;
            result.Unimported = stored.Select(CheckIn).ToList();
            await AddStationsAsync(stored, result.Unimported, cancellationToken);
            result.Returned = result.Unimported.Count;
            if (result.Total > result.Returned)
            {
                result.Note = (result.Note == null ? "" : result.Note + " ") +
                    $"Showing the newest {result.Returned} of {result.Total}: raise limit (up to 100) for the rest.";
            }
            if (unreadable > 0)
            {
                result.Note = (result.Note == null ? "" : result.Note + " ") +
                    $"{unreadable} stored check-in(s) could not be read and are left out; opening the inbox in the app repairs them.";
            }
        }
        else
        {
            // The app's own listing. It also drops flags that have nothing left to resolve (the trip
            // was deleted, or the upstream edit changed nothing shown) — housekeeping, as when the
            // user opens the page.
            var conflicts = await traewelling.GetConflictsAsync(account);
            result.Total = conflicts.Count;
            result.Conflicts = conflicts.Take(max).Select(Conflict).ToList();
            result.Returned = result.Conflicts.Count;
        }
        return result;
    }

    /// <summary>A Träwelling stop and an OVDB station are the same when they are this close…</summary>
    public const double SameStationKm = 0.25;
    /// <summary>…or, when the names agree too, this close (a big station's two ends, a bus stop by the station).</summary>
    public const double SameNamedStationKm = 0.6;

    /// <summary>
    /// The OVDB station at each check-in's two stops, found by where Träwelling places them: so the
    /// next call can use station ids (query_trips stations, station_history) without a resolve per name.
    /// </summary>
    private async Task AddStationsAsync(IReadOnlyList<TrawellingTripDto> trips, IReadOnlyList<InboxCheckIn> rows, CancellationToken cancellationToken)
    {
        var stops = trips.SelectMany(t => new[] { t.Transport?.Origin, t.Transport?.Destination })
            .Where(s => s is { Latitude: not null, Longitude: not null })
            .Select(s => s!)
            .ToList();
        if (stops.Count == 0)
        {
            return;
        }
        // One query per degree square the stops fall in: check-ins cluster, so that is a handful.
        var nearby = new List<(int Id, string Name, double Lat, double Lng)>();
        foreach (var cell in stops.Select(s => (Lat: Math.Floor(s.Latitude!.Value), Lng: Math.Floor(s.Longitude!.Value))).Distinct())
        {
            // A little over the edge, for a stop near a cell's border.
            double south = cell.Lat - 0.01, north = cell.Lat + 1.01, west = cell.Lng - 0.02, east = cell.Lng + 1.02;
            var found = await dbContext.Stations.AsNoTracking()
                .Where(st => !st.Hidden && st.Lattitude >= south && st.Lattitude <= north && st.Longitude >= west && st.Longitude <= east)
                .Select(st => new { st.Id, st.Name, st.Lattitude, st.Longitude })
                .ToListAsync(cancellationToken);
            nearby.AddRange(found.Select(st => (st.Id, st.Name ?? "", st.Lattitude, st.Longitude)));
        }
        nearby = nearby.DistinctBy(st => st.Id).ToList();

        int? Match(TrawellingStopoverDto? stop)
        {
            if (stop is not { Latitude: { } lat, Longitude: { } lng })
            {
                return null;
            }
            var close = nearby
                .Select(st => (st.Id, st.Name, Km: TripQueryService.Kilometres(lat, lng, st.Lat, st.Lng)))
                .Where(st => st.Km <= SameNamedStationKm)
                .OrderBy(st => st.Km)
                .ToList();
            var named = close.FirstOrDefault(st => !string.IsNullOrWhiteSpace(stop.Name) && TripTools.SameStationName(st.Name, stop.Name));
            if (named.Name != null)
            {
                return named.Id;
            }
            return close.Count > 0 && close[0].Km <= SameStationKm ? close[0].Id : null;
        }
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i].FromStationId = Match(trips[i].Transport?.Origin);
            rows[i].ToStationId = Match(trips[i].Transport?.Destination);
        }
    }

    public static InboxCheckIn CheckIn(TrawellingTripDto trip)
    {
        var transport = trip.Transport;
        var departure = transport?.Origin?.DepartureReal ?? transport?.Origin?.DepartureScheduled;
        return new InboxCheckIn
        {
            StatusId = trip.Id,
            Date = McpLookups.Day(departure),
            Line = string.IsNullOrWhiteSpace(transport?.LineName) ? null : transport!.LineName,
            Category = transport?.Category.ToString(),
            From = transport?.Origin?.Name,
            Departure = McpLookups.LocalTime(departure),
            DepartureScheduled = Scheduled(transport?.Origin?.DepartureScheduled, departure),
            To = transport?.Destination?.Name,
            Arrival = McpLookups.LocalTime(transport?.Destination?.ArrivalReal ?? transport?.Destination?.ArrivalScheduled),
            ArrivalScheduled = Scheduled(transport?.Destination?.ArrivalScheduled, transport?.Destination?.ArrivalReal),
            Operator = string.IsNullOrWhiteSpace(transport?.Operator?.Name) ? null : transport!.Operator.Name,
            // Träwelling reports metres and minutes.
            Km = transport is { Distance: > 0 } ? McpLookups.Km(transport.Distance / 1000.0) : null,
            Minutes = transport is { Duration: > 0 } ? transport.Duration : null,
            Note = string.IsNullOrWhiteSpace(trip.Body) ? null : trip.Body.Trim()
        };
    }

    /// <summary>The check-in as Träwelling has it now. Its id is the conflict's own, so it is not repeated.</summary>
    private static InboxCheckIn UpstreamCheckIn(TrawellingTripDto trip)
    {
        var checkIn = CheckIn(trip);
        checkIn.StatusId = null;
        return checkIn;
    }

    /// <summary>The timetable time, only where it differs from what actually happened.</summary>
    private static string? Scheduled(DateTime? scheduled, DateTime? actual) =>
        scheduled.HasValue && actual.HasValue && scheduled != actual ? McpLookups.LocalTime(scheduled) : null;

    private InboxConflict Conflict(TrawellingConflictDto conflict)
    {
        var deleted = conflict.State == nameof(TrawellingInboxState.DeletedUpstream);
        return new InboxConflict
        {
            StatusId = conflict.StatusId,
            What = deleted ? "deleted_on_traewelling" : "changed_on_traewelling",
            TripId = conflict.RouteInstanceId,
            Route = conflict.RouteName,
            RouteEnds = string.IsNullOrWhiteSpace(conflict.RouteFrom) && string.IsNullOrWhiteSpace(conflict.RouteTo) ? null : $"{conflict.RouteFrom} – {conflict.RouteTo}",
            Date = McpLookups.Day(conflict.InstanceDate),
            Start = McpLookups.LocalTime(conflict.InstanceStartTime),
            End = McpLookups.LocalTime(conflict.InstanceEndTime),
            Upstream = deleted || conflict.NewTrip == null ? null : UpstreamCheckIn(conflict.NewTrip),
            OnlyTripOnRoute = conflict.IsLastInstanceOnRoute ? true : null,
            NoticedUtc = conflict.LastEventAt.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture)
        };
    }
}

public sealed class TraewellingInboxResult
{
    public string Kind { get; set; } = "";
    public bool Connected { get; set; }
    public string? Username { get; set; }
    /// <summary>When OVDB last reconciled the inbox with Träwelling.</summary>
    public string? LastSyncUtc { get; set; }
    public int Total { get; set; }
    public int Returned { get; set; }
    public List<InboxCheckIn>? Unimported { get; set; }
    public List<InboxConflict>? Conflicts { get; set; }
    public string? Note { get; set; }
    /// <summary>Where the user imports and resolves these.</summary>
    public string? Link { get; set; }
}

public sealed class InboxCheckIn
{
    public string? StatusId { get; set; }
    public string? Date { get; set; }
    public string? Line { get; set; }
    public string? Category { get; set; }
    public string? From { get; set; }
    /// <summary>The OVDB station at the stop the check-in starts from, where there is one.</summary>
    public int? FromStationId { get; set; }
    public string? Departure { get; set; }
    public string? DepartureScheduled { get; set; }
    public string? To { get; set; }
    public int? ToStationId { get; set; }
    public string? Arrival { get; set; }
    public string? ArrivalScheduled { get; set; }
    public string? Operator { get; set; }
    public double? Km { get; set; }
    public int? Minutes { get; set; }
    /// <summary>The text the user wrote with the check-in.</summary>
    public string? Note { get; set; }
}

public sealed class InboxConflict
{
    public string? StatusId { get; set; }
    public string What { get; set; } = "";
    /// <summary>The OVDB trip that was imported from this check-in.</summary>
    public int TripId { get; set; }
    public string? Route { get; set; }
    public string? RouteEnds { get; set; }
    public string? Date { get; set; }
    public string? Start { get; set; }
    public string? End { get; set; }
    /// <summary>The check-in as it is on Träwelling now.</summary>
    public InboxCheckIn? Upstream { get; set; }
    public bool? OnlyTripOnRoute { get; set; }
    public string? NoticedUtc { get; set; }
}
