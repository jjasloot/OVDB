#nullable enable
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OV_DB.Mcp.Changes;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Tools;

#pragma warning disable IDE1006, CA1707 // snake_case tool parameters: see TripTools

/// <summary>
/// The only tools that change the user's data, and only through a change: prepared (validated and
/// previewed, nothing written), then applied, and possibly undone. A token without write access
/// does not see the first three at all.
/// </summary>
[McpServerToolType]
public class ChangeTools(McpChangeService changes, AddTripChange addTrip, McpLookups lookups)
{
    private const string AfterPrepare =
        "Nothing has been saved. Show the user the summary, the details and every warning, and ask whether to go ahead. " +
        "If station_visits lists stations, ask separately which of them to mark visited — never mark one unasked. " +
        "Only after a clear yes: apply_change with this change_id.";

    [McpServerTool(Name = "prepare_add_trip", Title = "Prepare adding a trip", ReadOnly = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "First step of adding a trip (one ride) to a route the user already has. Saves NOTHING: it checks the request and " +
        "returns a change_id with a summary, the details, warnings (the ride may already be recorded, or waiting in the " +
        "Träwelling inbox) and station_visits — the stations at the route's two ends that could be marked visited. " +
        "Show all of that to the user and ask; only when they agree call apply_change. Times are clock times as the station " +
        "clock showed them (HH:mm, on the trip's date), no time zone. The route must exist: find it with resolve (kind " +
        "'route'). A line the user has never ridden cannot be added here yet — it has to be imported in the app first.")]
    public async Task<PreparedChange> PrepareAddTrip(
        ClaimsPrincipal? user,
        [Description("The route ridden: an id from resolve (kind 'route') or query_trips.")] int route_id,
        [Description("The day of the ride, YYYY-MM-DD.")] string date,
        [Description("Actual departure, HH:mm as the station clock showed it (or YYYY-MM-DDTHH:mm).")] string? start_time = null,
        [Description("Actual arrival, HH:mm. An arrival before the departure is taken as the next day.")] string? end_time = null,
        [Description("Departure according to the timetable, HH:mm — only when known; delays are measured against it.")] string? scheduled_start_time = null,
        [Description("Arrival according to the timetable, HH:mm.")] string? scheduled_end_time = null,
        [Description("Properties (tags) for this trip: a key with a text value or a bool. Use keys the user already has (resolve, kind 'property').")] TripPropertyInput[]? properties = null,
        [Description("Maps of the user's to put this trip on in addition to the maps its route is on (ids from get_profile). Rarely needed.")] int[]? extra_maps = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var (request, preview) = await addTrip.PrepareAsync(
            userId, route_id, date, start_time, end_time, scheduled_start_time, scheduled_end_time, properties, extra_maps, changes.Now.Date, cancellationToken);
        var change = await changes.StoreAsync(userId, TokenId(user), AddTripChange.Kind, request, preview, cancellationToken);
        return new PreparedChange
        {
            ChangeId = change.Id.ToString(),
            Kind = change.Kind,
            Summary = preview.Summary,
            Details = preview.Diff,
            Warnings = preview.Warnings,
            StationVisits = preview.StationVisits,
            Undo = preview.Undo,
            ExpiresAtUtc = McpChangeService.Utc(change.ExpiresAt),
            Next = AfterPrepare
        };
    }

    [McpServerTool(Name = "apply_change", Title = "Apply a prepared change", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "Saves a change that a prepare_ tool returned. Call it ONLY after the user has seen that change's summary and " +
        "warnings and said yes — never straight after preparing. For station visits the default is to mark none: pass " +
        "station_visits 'all', or station_ids with exactly the stations the user agreed to (from the preview's " +
        "station_visits). A change can be applied once, within 15 minutes of preparing it. It can be undone with undo_change.")]
    public async Task<AppliedChange> ApplyChange(
        ClaimsPrincipal? user,
        McpServer? server,
        RequestContext<CallToolRequestParams>? context,
        [Description("The change_id a prepare_ tool returned.")] string change_id,
        [Description("'none' (default) or 'all': which of the previewed stations to mark visited (got on/off, dated from the trip).")] string? station_visits = null,
        [Description("Instead of station_visits: exactly these station ids, each one from the preview's station_visits.")] int[]? station_ids = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var change = await changes.FindAsync(userId, change_id, cancellationToken);
        RefuseUnlessPrepared(change);
        var request = Request(change);
        var mark = WhichStations(request, station_visits, station_ids);
        var preview = McpChangeService.PreviewOf(change);

        // The model was told to ask first, but a tool call proves nothing about what the user saw.
        // Where the client can put a question to the user itself, the answer comes from them.
        var confirmation = ChangeConfirmation.Decide(
            server is { IsMrtrSupported: true, ClientCapabilities.Elicitation: not null },
            context?.Params?.InputResponses);
        if (confirmation == Confirmation.Ask)
        {
            throw new InputRequiredException(
                new Dictionary<string, InputRequest> { [ChangeConfirmation.Key] = InputRequest.ForElicitation(ChangeConfirmation.Question(preview, mark.Count)) },
                change.Id.ToString());
        }
        if (confirmation == Confirmation.Declined)
        {
            return new AppliedChange
            {
                ChangeId = change.Id.ToString(),
                Status = "not_applied",
                Message = "The user declined. Nothing was saved; the change stays prepared until it expires."
            };
        }

        AddTripResult result;
        try
        {
            result = await changes.InTransactionAsync(async () =>
            {
                // Read again inside the transaction: the first read was only to ask the question.
                var current = await changes.FindAsync(userId, change_id, cancellationToken);
                RefuseUnlessPrepared(current);
                var applied = await addTrip.ApplyAsync(userId, request, mark, cancellationToken);
                current.Status = McpChangeStatus.Applied;
                current.AppliedAt = changes.Now;
                current.Result = JsonSerializer.Serialize(applied);
                await changes.SaveAsync(cancellationToken);
                change = current;
                return applied;
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new McpException("This change was being applied by another call at the same moment. It was saved once; list_changes shows it.");
        }

        return new AppliedChange
        {
            ChangeId = change.Id.ToString(),
            Status = "applied",
            Message = preview.Summary.Replace("Add a trip", "Added a trip", StringComparison.Ordinal),
            TripId = result.TripId,
            Link = lookups.RouteTripsLink(request.RouteId),
            StationsMarked = result.Visits.Count > 0 ? result.Visits.Select(v => v.StationName).ToList() : null,
            Confirmation = confirmation == Confirmation.Confirmed ? "confirmed by the user in the client" : "not asked by the server: this client cannot be asked",
            UndoUntilUtc = McpChangeService.Utc(changes.UndoUntil(change))
        };
    }

    [McpServerTool(Name = "undo_change", Title = "Undo an applied change", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "Takes back a change that apply_change saved, within 7 days: for an added trip, the trip is deleted and every " +
        "station visit it marked is put back as it was. It refuses, and says why, when the trip or one of those visits was " +
        "edited in the app since — then the user has to sort it out in the app. Only on the user's request.")]
    public async Task<UndoneChange> UndoChange(
        ClaimsPrincipal? user,
        [Description("The change_id of an applied change (from apply_change or list_changes).")] string change_id,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var change = await changes.FindAsync(userId, change_id, cancellationToken);
        RefuseUnlessUndoable(change);
        var result = JsonSerializer.Deserialize<AddTripResult>(change.Result ?? "") ?? throw new McpException("This change has no record of what it did; it cannot be undone.");

        if (await addTrip.UndoRefusalAsync(userId, result, cancellationToken) is { } refusal)
        {
            throw new McpException("Not undone. " + refusal);
        }

        try
        {
            await changes.InTransactionAsync(async () =>
            {
                var current = await changes.FindAsync(userId, change_id, cancellationToken);
                RefuseUnlessUndoable(current);
                await addTrip.UndoAsync(userId, result, cancellationToken);
                current.Status = McpChangeStatus.Undone;
                current.UndoneAt = changes.Now;
                await changes.SaveAsync(cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new McpException("This change was being undone by another call at the same moment; list_changes shows where it stands.");
        }

        var restored = result.Visits.Count == 0 ? "" : $" {result.Visits.Count} station visit{(result.Visits.Count == 1 ? "" : "s")} put back as before.";
        return new UndoneChange
        {
            ChangeId = change.Id.ToString(),
            Status = "undone",
            Message = $"Trip {result.TripId} was deleted.{restored}"
        };
    }

    [McpServerTool(Name = "list_changes", Title = "Changes made through this server", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "What assistants have prepared, saved and undone for this user through this server, newest first: the audit log. " +
        "Use it to find a change_id (to undo something) or to answer \"what did you change?\". Changes made in the app " +
        "itself are not in it.")]
    public async Task<ChangeListResult> ListChanges(
        ClaimsPrincipal? user,
        [Description("Most changes to return. Default 20, at most 100.")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var rows = await changes.ListAsync(userId, Math.Clamp(limit ?? 20, 1, 100), cancellationToken);
        return new ChangeListResult
        {
            Changes = rows.Select(change => new ChangeListItem
            {
                ChangeId = change.Id.ToString(),
                Kind = change.Kind,
                Status = changes.StatusOf(change),
                Summary = McpChangeService.PreviewOf(change).Summary,
                PreparedUtc = McpChangeService.Utc(change.CreatedAt),
                AppliedUtc = McpChangeService.Utc(change.AppliedAt),
                UndoneUtc = McpChangeService.Utc(change.UndoneAt),
                CanUndoUntilUtc = McpChangeService.Utc(changes.UndoUntil(change))
            }).ToList(),
            Notes = rows.Count == 0 ? ["Nothing has been prepared or changed through this server."] : null
        };
    }

    // ---- shared ----------------------------------------------------------------------------------

    private void RefuseUnlessPrepared(McpChange change)
    {
        switch (changes.StatusOf(change))
        {
            case "prepared":
                return;
            case "expired":
                throw new McpException("This change was prepared more than 15 minutes ago and has expired: the data may have moved on. Prepare it again and show the user the new preview.");
            case "applied":
                throw new McpException($"This change was already applied ({McpChangeService.Utc(change.AppliedAt)}). Applying it again would add the same thing twice.");
            case "undone":
                throw new McpException("This change was applied and then undone. To do it again, prepare it again.");
            default:
                throw new McpException("This change failed when it was applied. Prepare it again.");
        }
    }

    private void RefuseUnlessUndoable(McpChange change)
    {
        var status = changes.StatusOf(change);
        if (status != "applied")
        {
            throw new McpException(status == "undone"
                ? $"This change was already undone ({McpChangeService.Utc(change.UndoneAt)})."
                : $"This change was never applied (it is {status}), so there is nothing to undo.");
        }
        if (changes.UndoUntil(change) == null)
        {
            throw new McpException($"This change was applied more than {McpChangeService.UndoWindow.Days} days ago; undo is no longer offered. The user can still remove the trip in the app.");
        }
        if (change.Kind != AddTripChange.Kind)
        {
            throw new McpException($"A change of kind '{change.Kind}' cannot be undone.");
        }
    }

    private static AddTripRequest Request(McpChange change) =>
        change.Kind == AddTripChange.Kind && JsonSerializer.Deserialize<AddTripRequest>(change.Request) is { } request
            ? request
            : throw new McpException($"A change of kind '{change.Kind}' cannot be applied by this server.");

    /// <summary>The stations to mark: none unless asked, and never one the preview did not propose.</summary>
    private static List<int> WhichStations(AddTripRequest request, string? stationVisits, int[]? stationIds)
    {
        if (stationIds is { Length: > 0 })
        {
            var notProposed = stationIds.Except(request.ProposedStations).ToList();
            if (notProposed.Count > 0)
            {
                throw new McpException(
                    $"Not among the stations this change proposed: {string.Join(", ", notProposed)}. " +
                    (request.ProposedStations.Count == 0 ? "It proposed none." : $"It proposed: {string.Join(", ", request.ProposedStations)}."));
            }
            return stationIds.Distinct().ToList();
        }
        return (stationVisits?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "none" => [],
            "all" => request.ProposedStations.ToList(),
            _ => throw new McpException("station_visits must be 'none' or 'all'; for a selection pass station_ids.")
        };
    }

    private static int? TokenId(ClaimsPrincipal? user) =>
        int.TryParse(user?.FindFirst(McpTokenAuthenticationHandler.TokenIdClaim)?.Value, out var id) ? id : null;
}

/// <summary>
/// Whether the user themself has agreed to a change. Asked by the server through the client where
/// the client supports that (an elicitation); otherwise the model's word is all there is.
/// </summary>
public enum Confirmation
{
    /// <summary>The client cannot be asked: the call proceeds on the model's say-so.</summary>
    NotAsked,
    /// <summary>The client can be asked and has not been yet.</summary>
    Ask,
    Confirmed,
    Declined
}

public static class ChangeConfirmation
{
    public const string Key = "confirm";

    public static Confirmation Decide(bool clientCanBeAsked, IDictionary<string, InputResponse>? responses)
    {
        if (responses != null && responses.TryGetValue(Key, out var response))
        {
            // Anything but an explicit accept is a no: declined, cancelled, or unreadable.
            ElicitResult? answer = null;
            try
            {
                answer = JsonSerializer.Deserialize<ElicitResult>(response.RawValue, McpJsonUtilities.DefaultOptions);
            }
            catch (JsonException)
            {
            }
            return answer?.IsAccepted == true ? Confirmation.Confirmed : Confirmation.Declined;
        }
        return clientCanBeAsked ? Confirmation.Ask : Confirmation.NotAsked;
    }

    public static ElicitRequestParams Question(ChangePreview preview, int stationsToMark)
    {
        var lines = new List<string> { preview.Summary };
        lines.AddRange(preview.Diff.Select(pair => $"{pair.Key}: {pair.Value}"));
        if (stationsToMark > 0)
        {
            lines.Add($"Also marks {stationsToMark} station{(stationsToMark == 1 ? "" : "s")} as visited (got on/off).");
        }
        foreach (var warning in preview.Warnings ?? [])
        {
            lines.Add("Warning: " + warning);
        }
        lines.Add("Save this to OVDB?");
        return new ElicitRequestParams
        {
            Message = string.Join("\n", lines),
            RequestedSchema = new ElicitRequestParams.RequestSchema { Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>() }
        };
    }
}

public sealed class PreparedChange
{
    public string ChangeId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Summary { get; set; } = "";
    public Dictionary<string, string> Details { get; set; } = [];
    public List<string>? Warnings { get; set; }
    /// <summary>Stations that could be marked visited with this trip. None is marked unless apply_change is told to.</summary>
    public List<StationProposal>? StationVisits { get; set; }
    public string Undo { get; set; } = "";
    public string ExpiresAtUtc { get; set; } = "";
    /// <summary>What to do with this result.</summary>
    public string Next { get; set; } = "";
}

public sealed class AppliedChange
{
    public string ChangeId { get; set; } = "";
    /// <summary><c>applied</c>, or <c>not_applied</c> when the user said no.</summary>
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
    public int? TripId { get; set; }
    public string? Link { get; set; }
    public List<string>? StationsMarked { get; set; }
    /// <summary>Whether the server itself got the user's yes, or had to take the model's word.</summary>
    public string? Confirmation { get; set; }
    public string? UndoUntilUtc { get; set; }
}

public sealed class UndoneChange
{
    public string ChangeId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class ChangeListResult
{
    public List<ChangeListItem> Changes { get; set; } = [];
    public List<string>? Notes { get; set; }
}

public sealed class ChangeListItem
{
    public string ChangeId { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>prepared, expired, applied, undone or failed.</summary>
    public string Status { get; set; } = "";
    public string Summary { get; set; } = "";
    public string PreparedUtc { get; set; } = "";
    public string? AppliedUtc { get; set; }
    public string? UndoneUtc { get; set; }
    public string? CanUndoUntilUtc { get; set; }
}
