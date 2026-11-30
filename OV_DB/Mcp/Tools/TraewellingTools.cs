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
        "day. To import an unimported check-in, prepare_add_trip with its status_id and the route it was ridden on; to ignore " +
        "one, or resolve a conflict, prepare_traewelling_action.")]
    public async Task<TraewellingInboxResult> TraewellingInbox(
        ClaimsPrincipal? user,
        [Description("'unimported' or 'conflicts'.")] string kind,
        [Description("Most items to return. Default 20, at most 100.")] int? limit = null,
        [Description("kind 'unimported' only: just the check-ins departing on this day (local date at the station), YYYY-MM-DD.")] string? date = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var normalised = kind?.Trim().ToLowerInvariant();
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
            if (TripQueryService.ParseDay(date, "date") is { } day)
            {
                // Stored departures are UTC and the day is local: a generous window, then the local date.
                (stored, _, unreadable) = await traewelling.GetStoredCheckInsAsync(userId, day.AddHours(-14), day.AddDays(1).AddHours(14), McpLookups.MaxRows, cancellationToken);
                stored = stored.Where(t => (t.Transport?.Origin?.DepartureReal ?? t.Transport?.Origin?.DepartureScheduled)?.Date == day).ToList();
                total = stored.Count;
                stored = stored.Take(max).ToList();
            }
            else
            {
                (stored, total, unreadable) = await traewelling.GetStoredInboxAsync(userId, max, cancellationToken);
            }
            result.Total = total;
            result.Unimported = stored.Select(CheckIn).ToList();
            result.Returned = result.Unimported.Count;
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
    public string? Departure { get; set; }
    public string? DepartureScheduled { get; set; }
    public string? To { get; set; }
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
