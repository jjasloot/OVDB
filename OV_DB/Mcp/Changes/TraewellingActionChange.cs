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

public sealed class TraewellingActionRequest
{
    /// <summary><c>ignore</c>, <c>apply_times</c>, <c>reimport</c> or <c>dismiss</c>.</summary>
    public string Action { get; set; } = "";
    public int? StatusNumber { get; set; }
    public string? StatusUuid { get; set; }
    /// <summary>The trip imported from the check-in, for the conflict actions.</summary>
    public int? TripId { get; set; }
    /// <summary>When the stored row last changed as the preview saw it: a later delivery means the preview is stale.</summary>
    public DateTime RowLastEventAt { get; set; }

    public TraewellingStatusKey Key => new(StatusNumber, StatusUuid);
}

public sealed class TraewellingActionResult
{
    public string Action { get; set; } = "";
    public int? StatusNumber { get; set; }
    public string? StatusUuid { get; set; }
    /// <summary>The inbox row as it was before, to put back on undo.</summary>
    public InboxRowSnapshot Row { get; set; } = new();
    public int? TripId { get; set; }
    /// <summary>apply_times: the trip's times before, to restore on undo.</summary>
    public TripTimes? TimesBefore { get; set; }
    /// <summary>apply_times: the trip as the change left it: an undo refuses once it no longer looks like this.</summary>
    public string? TripSnapshotAfter { get; set; }

    public TraewellingStatusKey Key => new(StatusNumber, StatusUuid);
}

public sealed class TripTimes
{
    public DateTime Date { get; set; }
    public DateTime? StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public DateTime? ScheduledStartTime { get; set; }
    public DateTime? ScheduledEndTime { get; set; }
    public double? DurationHours { get; set; }
}

/// <summary>
/// What the app's Träwelling page does with a check-in, other than importing it (that is
/// <see cref="AddTripChange"/> with a status id): ignore one that is waiting, and resolve a trip
/// whose check-in was edited or deleted on Träwelling — take its new times, hand it back for a
/// fresh import, or keep the trip as it is. Through the app's own <see cref="ITrawellingService"/>,
/// on what OVDB has stored: nothing here contacts Träwelling.
/// </summary>
public class TraewellingActionChange(OVDBDatabaseContext dbContext, ITrawellingService traewelling, AddTripChange addTrip, McpLookups lookups) : IChangeKind
{
    public const string KindName = "traewelling_action";
    public string Kind => KindName;

    public const string Ignore = "ignore";
    public const string ApplyTimes = "apply_times";
    public const string Reimport = "reimport";
    public const string Dismiss = "dismiss";

    public async Task<(TraewellingActionRequest Request, ChangePreview Preview)> PrepareAsync(int userId, string? statusId, string? action, CancellationToken cancellationToken)
    {
        var normalised = action?.Trim().ToLowerInvariant().Replace('-', '_');
        if (normalised == "import")
        {
            throw new McpException("To import a check-in, use prepare_add_trip with its traewelling_status_id and the route_id it was ridden on.");
        }
        if (normalised is not (Ignore or ApplyTimes or Reimport or Dismiss))
        {
            throw new McpException("action must be 'ignore' (a waiting check-in), or 'apply_times', 'reimport' or 'dismiss' (a conflict).");
        }
        var key = TraewellingStatusKey.Parse(statusId?.Trim() ?? "");
        if (key.IsEmpty)
        {
            throw new McpException($"'{statusId}' is not a Träwelling status id. Use a status_id from traewelling_inbox.");
        }
        return normalised == Ignore
            ? await PrepareIgnoreAsync(userId, key, cancellationToken)
            : await PrepareConflictAsync(userId, key, normalised, cancellationToken);
    }

    private async Task<(TraewellingActionRequest, ChangePreview)> PrepareIgnoreAsync(int userId, TraewellingStatusKey key, CancellationToken cancellationToken)
    {
        var stored = await traewelling.GetStoredCheckInAsync(userId, key, cancellationToken);
        if (stored == null)
        {
            var conflict = await traewelling.GetStoredConflictAsync(userId, key, cancellationToken);
            throw new McpException(conflict != null
                ? $"Check-in {key} was imported already (trip {conflict.Value.Conflict.RouteInstanceId}) and is a conflict now: use 'apply_times', 'reimport' or 'dismiss'."
                : $"Check-in {key} is not waiting in the Träwelling inbox: it may be imported or ignored already, or not be readable. traewelling_inbox lists what is waiting.");
        }
        var (trip, row) = stored.Value;
        var shownKey = TraewellingStatusKey.Of(row).ToString();
        var request = new TraewellingActionRequest
        {
            Action = Ignore,
            StatusNumber = row.TrawellingStatusId,
            StatusUuid = row.TrawellingStatusUuid,
            RowLastEventAt = row.LastEventAt
        };
        var preview = new ChangePreview
        {
            Summary = $"Ignore Träwelling check-in {shownKey}: {Describe(trip)}.",
            Diff = new Dictionary<string, string>
            {
                ["check_in"] = $"{shownKey}: {Describe(trip)}",
                ["effect"] = "leaves the inbox and is not offered for import again, also not after a sync"
            },
            Undo = "Can be undone for 7 days: the check-in is no longer ignored and is back in the inbox."
        };
        return (request, preview);
    }

    private async Task<(TraewellingActionRequest, ChangePreview)> PrepareConflictAsync(int userId, TraewellingStatusKey key, string action, CancellationToken cancellationToken)
    {
        var stored = await traewelling.GetStoredConflictAsync(userId, key, cancellationToken);
        if (stored == null)
        {
            var waiting = await traewelling.GetStoredCheckInAsync(userId, key, cancellationToken);
            throw new McpException(waiting != null
                ? $"Check-in {key} is waiting in the inbox, not a conflict: import it with prepare_add_trip, or use action 'ignore'."
                : $"There is no open conflict for check-in {key}: it may be resolved already, or its trip deleted. traewelling_inbox with kind 'conflicts' lists them.");
        }
        var (conflict, row) = stored.Value;
        var deleted = row.State == TrawellingInboxState.DeletedUpstream;
        if (deleted && action != Dismiss)
        {
            throw new McpException(
                $"Check-in {conflict.StatusId} was deleted on Träwelling, so there is nothing to take from it. 'dismiss' keeps trip {conflict.RouteInstanceId} as it is; " +
                $"deleting the trip is done in the app ({lookups.TraewellingLink()}).");
        }

        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var routeName = await dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ri.RouteInstanceId == conflict.RouteInstanceId)
            .Select(ri => new { ri.Route.Name, ri.Route.NameNL })
            .SingleAsync(cancellationToken);
        var tripText = $"trip {conflict.RouteInstanceId}: {McpLookups.Day(conflict.InstanceDate)} {McpLookups.Pick(dutch, routeName.Name, routeName.NameNL)}" +
            (conflict.InstanceStartTime != null || conflict.InstanceEndTime != null ? $", {Clock(conflict.InstanceStartTime) ?? "?"}–{Clock(conflict.InstanceEndTime) ?? "?"}" : "");
        var diff = new Dictionary<string, string> { ["trip"] = tripText };
        var warnings = new List<string>();
        string summary;
        string undo;

        switch (action)
        {
            case ApplyTimes:
            {
                var transport = conflict.NewTrip?.Transport
                    ?? throw new McpException($"The stored check-in {conflict.StatusId} cannot be read, so its times are unknown. The app's Träwelling page can resolve it ({lookups.TraewellingLink()}).");
                var trip = await dbContext.RouteInstances.AsNoTracking()
                    .Where(ri => ri.RouteInstanceId == conflict.RouteInstanceId)
                    .Select(ri => new { ri.ScheduledStartTime, ri.ScheduledEndTime })
                    .SingleAsync(cancellationToken);
                // What the app's "apply times" writes: real times, else the timetable's.
                var start = transport.Origin?.DepartureReal ?? transport.Origin?.DepartureScheduled;
                var end = transport.Destination?.ArrivalReal ?? transport.Destination?.ArrivalScheduled;
                var changed = 0;
                changed += Compare(diff, "departure", conflict.InstanceStartTime, start);
                changed += Compare(diff, "arrival", conflict.InstanceEndTime, end);
                changed += Compare(diff, "scheduled_departure", trip.ScheduledStartTime, transport.Origin?.DepartureScheduled);
                changed += Compare(diff, "scheduled_arrival", trip.ScheduledEndTime, transport.Destination?.ArrivalScheduled);
                if (start is { } newStart && newStart.Date != conflict.InstanceDate.Date)
                {
                    diff["date"] = $"{McpLookups.Day(conflict.InstanceDate)} → {McpLookups.Day(newStart)}";
                    changed++;
                }
                if (changed == 0)
                {
                    throw new McpException($"Nothing to apply: trip {conflict.RouteInstanceId} already has the check-in's times. Use 'dismiss' to clear the notice.");
                }
                if (Differs(conflict.RouteFrom, transport.Origin?.Name) || Differs(conflict.RouteTo, transport.Destination?.Name))
                {
                    warnings.Add(
                        $"On Träwelling the check-in now runs {transport.Origin?.Name} → {transport.Destination?.Name}, while the trip's route is {conflict.RouteFrom} – {conflict.RouteTo}. " +
                        "Applying times leaves the route as it is. If the user rode a different stretch, 'reimport' is the way to change it.");
                }
                summary = $"Apply the new Träwelling times of check-in {conflict.StatusId} to trip {conflict.RouteInstanceId}.";
                undo = "Can be undone for 7 days: the trip gets its old times back and the conflict is listed again. Undo refuses once the trip has been edited in the app.";
                break;
            }
            case Reimport:
                diff["effect"] = "the trip stays, no longer linked to the check-in; the check-in goes back to the inbox";
                warnings.Add(
                    $"Trip {conflict.RouteInstanceId} is not deleted. After this, import the check-in again (prepare_add_trip with traewelling_status_id {conflict.StatusId} " +
                    "and the route it was ridden on), and have the user delete the old trip in the app — otherwise the ride counts twice.");
                summary = $"Unlink trip {conflict.RouteInstanceId} from Träwelling check-in {conflict.StatusId} and put the check-in back in the inbox for a new import.";
                undo = "Can be undone for 7 days, as long as the check-in has not been imported again: the trip is linked again and the conflict is listed again.";
                break;
            default:
                diff["effect"] = deleted
                    ? "the trip stays as it is; the notice that the check-in was deleted on Träwelling goes"
                    : "the trip stays as it is; this edit on Träwelling is not flagged again (a later, different edit would be)";
                summary = deleted
                    ? $"Keep trip {conflict.RouteInstanceId} although its check-in {conflict.StatusId} was deleted on Träwelling, and clear the notice."
                    : $"Dismiss the Träwelling edit of check-in {conflict.StatusId} and keep trip {conflict.RouteInstanceId} as it is.";
                undo = "Can be undone for 7 days: the conflict is listed again.";
                break;
        }

        var request = new TraewellingActionRequest
        {
            Action = action,
            StatusNumber = row.TrawellingStatusId,
            StatusUuid = row.TrawellingStatusUuid,
            TripId = conflict.RouteInstanceId,
            RowLastEventAt = row.LastEventAt
        };
        var preview = new ChangePreview
        {
            Summary = summary,
            Diff = diff,
            Warnings = warnings.Count > 0 ? warnings : null,
            Undo = undo
        };
        return (request, preview);
    }

    public IReadOnlyList<int> ProposedStations(string requestJson) => [];

    public async Task<(string ResultJson, AppliedChange Output)> ApplyAsync(int userId, string requestJson, IReadOnlyCollection<int> markStations, CancellationToken cancellationToken)
    {
        var request = AddTripChange.Read<TraewellingActionRequest>(requestJson);
        var key = request.Key;
        TrawellingInboxState[] expected = request.Action switch
        {
            Ignore => [TrawellingInboxState.Pending],
            Dismiss => [TrawellingInboxState.ChangedAfterImport, TrawellingInboxState.DeletedUpstream],
            _ => [TrawellingInboxState.ChangedAfterImport]
        };
        var row = await dbContext.TrawellingInboxStatuses.AsNoTracking()
            .Where(s => s.UserId == userId)
            .WhereStatus(key)
            .FirstOrDefaultAsync(cancellationToken);
        if (row == null || !expected.Contains(row.State))
        {
            throw new McpException($"Check-in {key} is no longer where the preview found it (resolved in the app since?). Nothing was changed.");
        }
        if (row.LastEventAt != request.RowLastEventAt)
        {
            throw new McpException($"Check-in {key} changed on Träwelling after the preview. Nothing was changed; prepare it again to see what it is now.");
        }
        var user = await dbContext.Users.SingleAsync(u => u.Id == userId, cancellationToken);

        var result = new TraewellingActionResult
        {
            Action = request.Action,
            StatusNumber = row.TrawellingStatusId,
            StatusUuid = row.TrawellingStatusUuid,
            Row = InboxRowSnapshot.Of(row),
            TripId = request.TripId
        };
        bool done;
        switch (request.Action)
        {
            case Ignore:
                done = await traewelling.IgnoreStatusAsync(user, key);
                break;
            case ApplyTimes:
                result.TimesBefore = await TimesAsync(request.TripId!.Value, cancellationToken);
                done = await traewelling.ApplyConflictTimesAsync(user, key);
                result.TripSnapshotAfter = done ? await addTrip.SnapshotAsync(request.TripId.Value, cancellationToken) : null;
                break;
            case Reimport:
                done = await traewelling.ReimportConflictAsync(user, key);
                break;
            default:
                done = await traewelling.DismissConflictAsync(user, key);
                break;
        }
        if (!done)
        {
            throw new McpException($"The app could not {request.Action.Replace('_', ' ')} check-in {key} (already done, or its trip gone). Nothing was changed.");
        }
        return (JsonSerializer.Serialize(result), new AppliedChange { TripId = request.TripId, Link = lookups.TraewellingLink() });
    }

    public async Task<string?> UndoRefusalAsync(int userId, string resultJson, CancellationToken cancellationToken)
    {
        var result = AddTripChange.Read<TraewellingActionResult>(resultJson);
        var key = result.Key;
        var row = await dbContext.TrawellingInboxStatuses.AsNoTracking().Where(s => s.UserId == userId).WhereStatus(key).FirstOrDefaultAsync(cancellationToken);
        var linked = await dbContext.RouteInstances.AsNoTracking()
            .WhereStatus(key)
            .Where(ri => ri.RouteInstanceMaps.Any(m => m.Map.UserId == userId) || ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Select(ri => (int?)ri.RouteInstanceId)
            .FirstOrDefaultAsync(cancellationToken);

        switch (result.Action)
        {
            case Ignore:
                if (!await dbContext.TrawellingIgnoredStatuses.AsNoTracking().Where(s => s.UserId == userId).WhereStatus(key).AnyAsync(cancellationToken))
                {
                    return $"Check-in {key} is no longer ignored (changed in the app since): there is nothing to undo.";
                }
                return linked != null ? $"Check-in {key} has been imported as trip {linked} since." : null;
            case ApplyTimes:
            {
                var snapshot = await addTrip.SnapshotAsync(result.TripId!.Value, cancellationToken);
                if (snapshot == null)
                {
                    return $"Trip {result.TripId} was deleted since: there is nothing to undo.";
                }
                return snapshot != result.TripSnapshotAfter
                    ? $"Trip {result.TripId} was changed after the times were applied. Undo would overwrite that change."
                    : null;
            }
            case Reimport:
                if (linked != null)
                {
                    return $"Check-in {key} has been imported again since (trip {linked}). The user can delete whichever trip is not wanted in the app.";
                }
                if (row is not { State: TrawellingInboxState.Pending })
                {
                    return $"Check-in {key} is no longer waiting in the inbox (ignored since?).";
                }
                return await dbContext.RouteInstances.AsNoTracking().AnyAsync(ri => ri.RouteInstanceId == result.TripId, cancellationToken)
                    ? null
                    : $"Trip {result.TripId} was deleted since: there is nothing to link the check-in to again.";
            default:
                if (result.Row.State == TrawellingInboxState.DeletedUpstream)
                {
                    if (row != null)
                    {
                        return $"Check-in {key} has a notice in the inbox again already.";
                    }
                    return linked == result.TripId ? null : $"Trip {result.TripId} was deleted or unlinked since: there is nothing left to flag.";
                }
                return row is { State: TrawellingInboxState.ConflictDismissed } && row.PayloadJson == result.Row.PayloadJson && linked == result.TripId
                    ? null
                    : $"Check-in {key} or its trip changed since it was dismissed; the app's Träwelling page shows where it stands.";
        }
    }

    public async Task<string> UndoAsync(int userId, string resultJson, CancellationToken cancellationToken)
    {
        var result = AddTripChange.Read<TraewellingActionResult>(resultJson);
        var key = result.Key;
        var row = await dbContext.TrawellingInboxStatuses.Where(s => s.UserId == userId).WhereStatus(key).FirstOrDefaultAsync(cancellationToken);
        switch (result.Action)
        {
            case Ignore:
                dbContext.TrawellingIgnoredStatuses.RemoveRange(
                    await dbContext.TrawellingIgnoredStatuses.Where(s => s.UserId == userId).WhereStatus(key).ToListAsync(cancellationToken));
                if (row == null)
                {
                    dbContext.TrawellingInboxStatuses.Add(result.Row.ToRow(userId));
                }
                await dbContext.SaveChangesAsync(cancellationToken);
                return $"Check-in {key} is no longer ignored and is back in the inbox.";
            case ApplyTimes:
            {
                var trip = await dbContext.RouteInstances.SingleAsync(ri => ri.RouteInstanceId == result.TripId, cancellationToken);
                var before = result.TimesBefore!;
                trip.Date = before.Date;
                trip.StartTime = before.StartTime;
                trip.EndTime = before.EndTime;
                trip.ScheduledStartTime = before.ScheduledStartTime;
                trip.ScheduledEndTime = before.ScheduledEndTime;
                trip.DurationHours = before.DurationHours;
                if (row == null)
                {
                    dbContext.TrawellingInboxStatuses.Add(result.Row.ToRow(userId));
                }
                await dbContext.SaveChangesAsync(cancellationToken);
                return $"Trip {result.TripId} has its old times back, and the conflict is listed again.";
            }
            case Reimport:
            {
                var trip = await dbContext.RouteInstances.SingleAsync(ri => ri.RouteInstanceId == result.TripId, cancellationToken);
                trip.TrawellingStatusId = result.StatusNumber;
                trip.TrawellingStatusUuid = result.StatusUuid;
                if (row != null)
                {
                    row.State = result.Row.State;
                    row.LastEventAt = result.Row.LastEventAt;
                }
                await dbContext.SaveChangesAsync(cancellationToken);
                return $"Trip {result.TripId} is linked to check-in {key} again, and the conflict is listed again.";
            }
            default:
                if (row == null)
                {
                    dbContext.TrawellingInboxStatuses.Add(result.Row.ToRow(userId));
                }
                else
                {
                    row.State = result.Row.State;
                    row.LastEventAt = result.Row.LastEventAt;
                }
                await dbContext.SaveChangesAsync(cancellationToken);
                return $"The conflict for check-in {key} is listed again.";
        }
    }

    private async Task<TripTimes> TimesAsync(int tripId, CancellationToken cancellationToken) =>
        await dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ri.RouteInstanceId == tripId)
            .Select(ri => new TripTimes
            {
                Date = ri.Date,
                StartTime = ri.StartTime,
                EndTime = ri.EndTime,
                ScheduledStartTime = ri.ScheduledStartTime,
                ScheduledEndTime = ri.ScheduledEndTime,
                DurationHours = ri.DurationHours
            })
            .SingleOrDefaultAsync(cancellationToken)
        ?? throw new McpException($"Trip {tripId} no longer exists. Nothing was changed.");

    /// <summary>A check-in in one line: day, line, and where from and to at what time.</summary>
    public static string Describe(TrawellingTripDto trip)
    {
        var transport = trip.Transport;
        var departure = transport?.Origin?.DepartureReal ?? transport?.Origin?.DepartureScheduled;
        var arrival = transport?.Destination?.ArrivalReal ?? transport?.Destination?.ArrivalScheduled;
        var line = string.IsNullOrWhiteSpace(transport?.LineName) ? "" : transport!.LineName + " ";
        return $"{McpLookups.Day(departure)} {line}{transport?.Origin?.Name} {Clock(departure)} → {transport?.Destination?.Name} {Clock(arrival)}".Replace("  ", " ").Trim();
    }

    private static string? Clock(DateTime? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Adds "old → new" for a time that moves (by a minute or more); returns 1 when it does.</summary>
    private static int Compare(Dictionary<string, string> diff, string field, DateTime? current, DateTime? upstream)
    {
        var differs = current.HasValue != upstream.HasValue
            || (current.HasValue && current.Value.Ticks / TimeSpan.TicksPerMinute != upstream!.Value.Ticks / TimeSpan.TicksPerMinute);
        if (!differs)
        {
            return 0;
        }
        diff[field] = $"{Clock(current) ?? "none"} → {Clock(upstream) ?? "none"}" +
            (current.HasValue && upstream.HasValue && current.Value.Date != upstream.Value.Date ? $" ({McpLookups.Day(upstream)})" : "");
        return 1;
    }

    /// <summary>
    /// Two known station names that clearly differ. Route ends are the user's own text, so a blank
    /// one says nothing, and spelling is loose: spaces and punctuation do not count, and a name that
    /// is a shortened form of the other ("Weilheim(Oberbay)" / "Weilheim (Oberbayern)") is the same.
    /// </summary>
    public static bool Differs(string? current, string? upstream)
    {
        static string Letters(string? value) => new((value ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var a = Letters(current);
        var b = Letters(upstream);
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return !(shorter.Length >= 4 && longer.StartsWith(shorter, StringComparison.Ordinal));
    }
}
