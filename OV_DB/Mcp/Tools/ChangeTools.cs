using OV_DB.Services.Network;
#nullable enable
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OV_DB.Mcp.Changes;
using OV_DB.Mcp.Rendering;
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
public class ChangeTools(
    McpChangeService changes, AddTripChange addTrip, ImportRouteChange importRoute, MarkVisitChange markVisit, EditTripsChange editTrips,
    TraewellingActionChange traewellingAction, DiagramDataService diagrams, IDiagramRenderer renderer, McpLookups lookups)
{
    private readonly IChangeKind[] _kinds = [addTrip, importRoute, markVisit, editTrips, traewellingAction];

    private const string AfterPrepare =
        "Nothing has been saved. Show the user the summary, the details and every warning, and ask whether to go ahead. " +
        "If station_visits lists stations, ask separately which of them to mark visited — never mark one unasked. " +
        "Only after a clear yes: apply_change with this change_id.";

    /// <summary>The same, for a preview that proposes no station visits.</summary>
    private const string AfterPrepareNoVisits =
        "Nothing has been saved. Show the user the summary, the details and every warning, and ask whether to go ahead. " +
        "Only after a clear yes: apply_change with this change_id.";

    [McpServerTool(Name = "prepare_add_trip", Title = "Prepare adding a trip", ReadOnly = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "First step of adding a trip (one ride) to a route the user already has. Saves NOTHING: it checks the request and " +
        "returns a change_id with a summary, the details, warnings (the ride may already be recorded, or waiting in the " +
        "Träwelling inbox) and station_visits — the stations at the route's two ends that could be marked visited. " +
        "Show all of that to the user and ask; only when they agree call apply_change. Times are clock times as the station " +
        "clock showed them (HH:mm, on the trip's date), no time zone. The route must exist: find it with resolve (kind " +
        "'route'); a line the user has never ridden goes through prepare_import_route instead. To import a Träwelling " +
        "check-in from the inbox, give its traewelling_status_id (from traewelling_inbox) and the route it was ridden on: " +
        "the date and times then come from the check-in, and it leaves the inbox as when imported in the app.")]
    public async Task<PreparedChange> PrepareAddTrip(
        ClaimsPrincipal? user,
        [Description("The route ridden: an id from resolve (kind 'route') or query_trips.")] int route_id,
        [Description("The day of the ride, YYYY-MM-DD. May be left out with traewelling_status_id.")] string? date = null,
        [Description("Actual departure, HH:mm as the station clock showed it (or YYYY-MM-DDTHH:mm).")] string? start_time = null,
        [Description("Actual arrival, HH:mm. An arrival before the departure is taken as the next day.")] string? end_time = null,
        [Description("Departure according to the timetable, HH:mm — only when known; delays are measured against it.")] string? scheduled_start_time = null,
        [Description("Arrival according to the timetable, HH:mm.")] string? scheduled_end_time = null,
        [Description("Properties (tags) for this trip: a key with a text value or a bool. Use keys the user already has (resolve, kind 'property').")] TripPropertyInput[]? properties = null,
        [Description("Maps of the user's to put this trip on in addition to the maps its route is on (ids from get_profile). Rarely needed.")] int[]? extra_maps = null,
        [Description("Import this Träwelling check-in (a status_id from traewelling_inbox) as the trip: its date and times are used unless given here.")] string? traewelling_status_id = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        if (string.IsNullOrWhiteSpace(date) && string.IsNullOrWhiteSpace(traewelling_status_id))
        {
            throw new McpException("A trip needs a date (YYYY-MM-DD), or a traewelling_status_id to take it from.");
        }
        var (request, preview) = await addTrip.PrepareAsync(
            userId, route_id, date, start_time, end_time, scheduled_start_time, scheduled_end_time, properties, extra_maps, changes.Now.Date, cancellationToken,
            traewelling_status_id);
        var change = await changes.StoreAsync(userId, TokenId(user), AddTripChange.KindName, request, preview, cancellationToken);
        return Prepared(change, preview);
    }

    private static PreparedChange Prepared(McpChange change, ChangePreview preview) =>
        new()
        {
            ChangeId = change.Id.ToString(),
            Kind = change.Kind,
            Summary = preview.Summary,
            Details = preview.Diff,
            Warnings = preview.Warnings,
            StationVisits = preview.StationVisits,
            StationVisitsNote = preview.StationVisitsNote,
            Undo = preview.Undo,
            ExpiresAtUtc = McpChangeService.Utc(change.ExpiresAt),
            Next = preview.StationVisits is { Count: > 0 } ? AfterPrepare : AfterPrepareNoVisits
        };

    [McpServerTool(Name = "prepare_mark_visit", Title = "Prepare marking a station visited", ReadOnly = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "First step of marking a station visited without adding a trip — for a station the user says they were at, e.g. one " +
        "their trips start or end at that has no visit record. Saves NOTHING. level: 'got_on_off' (they got on or off there) " +
        "or 'stopped' (a train they were on stopped there). Date it with trip_id (one of their trips: the visit takes that " +
        "trip's date and is linked to it) or a date; with neither it stays undated, and the preview names a trip that could " +
        "date it. Marking only adds: it never lowers a level or moves a date later, and says so when nothing would change. " +
        "Only mark what the user said; show the preview and ask, then apply_change.")]
    public async Task<PreparedChange> PrepareMarkVisit(
        ClaimsPrincipal? user,
        [Description("The station, from resolve (kind 'station') or station_history.")] int station_id,
        [Description("'got_on_off' or 'stopped'.")] string level,
        [Description("A trip of the user's that dates the visit (from station_history or query_trips).")] int? trip_id = null,
        [Description("Instead of trip_id: the date of the visit, YYYY-MM-DD.")] string? date = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var (request, preview) = await markVisit.PrepareAsync(userId, station_id, level, trip_id, date, changes.Now.Date, cancellationToken);
        var change = await changes.StoreAsync(userId, TokenId(user), MarkVisitChange.KindName, request, preview, cancellationToken);
        return Prepared(change, preview);
    }

    [McpServerTool(Name = "prepare_edit_trips", Title = "Prepare changing trips' properties", ReadOnly = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "First step of setting or removing properties (tags) on trips the user already has — one trip or up to 100 at once, " +
        "e.g. the train type on six rides that lack it. Saves NOTHING: the preview lists per trip what would change. Use the " +
        "user's existing keys (get_profile, resolve kind 'property'); a new key is warned about. Everything else about the " +
        "trips stays as it is. Show the preview and ask, then apply_change.")]
    public async Task<PreparedChange> PrepareEditTrips(
        ClaimsPrincipal? user,
        [Description("The trips to change, from query_trips (at most 100).")] int[] trip_ids,
        [Description("Properties to set: added where a trip lacks them, replaced where it has them. A key with a text value or a bool.")] TripPropertyInput[]? set_properties = null,
        [Description("Property keys to remove from these trips.")] string[]? remove_properties = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var (request, preview) = await editTrips.PrepareAsync(userId, trip_ids, set_properties, remove_properties, cancellationToken);
        var change = await changes.StoreAsync(userId, TokenId(user), EditTripsChange.KindName, request, preview, cancellationToken);
        return Prepared(change, preview);
    }

    [McpServerTool(Name = "prepare_traewelling_action", Title = "Prepare resolving a Träwelling check-in", ReadOnly = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "First step of what the app's Träwelling page does with a check-in, other than importing it (that is prepare_add_trip " +
        "with traewelling_status_id). Saves NOTHING. For a check-in waiting in the inbox: 'ignore' — it leaves the inbox and is " +
        "not offered again. For a conflict (traewelling_inbox kind 'conflicts': a trip whose check-in was edited or deleted on " +
        "Träwelling after it was imported): 'apply_times' — the trip takes the check-in's new times; 'reimport' — the trip is " +
        "unlinked and the check-in goes back to the inbox to be imported again (the old trip is not deleted); 'dismiss' — the " +
        "trip stays as it is and the notice goes. Works on what OVDB has stored and does not contact Träwelling. Show the " +
        "preview and ask, then apply_change.")]
    public async Task<PreparedChange> PrepareTraewellingAction(
        ClaimsPrincipal? user,
        [Description("The check-in: a status_id from traewelling_inbox.")] string status_id,
        [Description("'ignore', 'apply_times', 'reimport' or 'dismiss'.")] string action,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var (request, preview) = await traewellingAction.PrepareAsync(userId, status_id, action, cancellationToken);
        var change = await changes.StoreAsync(userId, TokenId(user), TraewellingActionChange.KindName, request, preview, cancellationToken);
        return Prepared(change, preview);
    }

    [McpServerTool(Name = "prepare_import_route", Title = "Prepare importing a route", ReadOnly = true, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "First step of adding a line the user has not got yet: a new route from an OpenStreetMap relation (from " +
        "osm_find_lines), usually the section between two of its stops (osm_stop_id from osm_line_stops) — the part the user " +
        "rode. Saves NOTHING: it returns a change_id with a summary, details, warnings (the user may already have this " +
        "route: then add the trip there with prepare_add_trip instead) and a picture of the section over the user's own " +
        "routes. Look at the picture: a wrong relation, the other branch or the wrong end shows there. With then_add_trip " +
        "the first ride is added in the same change, and station_visits proposes the stops of the section: its two ends as " +
        "got on/off, the ones between as stopped. Show all of it to the user and ask; only when they agree call apply_change. " +
        "The track comes from OpenStreetMap only: where it has none, there is nothing to import.")]
    public async Task<CallToolResult> PrepareImportRoute(
        ClaimsPrincipal? user,
        [Description("The relation's id, from osm_find_lines.")] long osm_relation_id,
        [Description("The type of the new route: an id of one of the user's route types, from get_profile.")] int route_type_id,
        [Description("Where the user got on: an osm_stop_id from osm_line_stops. Leave out (with to_stop) for the whole line.")] long? from_stop = null,
        [Description("Where the user got off: an osm_stop_id from osm_line_stops.")] long? to_stop = null,
        [Description("Maps of the user's to put the route on (ids from get_profile). Default: their default map.")] int[]? maps = null,
        [Description("Import the line as OpenStreetMap had it on this day, YYYY-MM-DD — for a line that has changed or closed since. Slower.")] string? osm_date = null,
        [Description("The ride itself, added to the new route in the same change: date (YYYY-MM-DD) and optionally start_time, end_time, scheduled_start_time, scheduled_end_time (HH:mm, station clock) and properties. For a Träwelling check-in, traewelling_status_id (from traewelling_inbox) instead of the date and times: they come from the check-in, and it leaves the inbox.")] TripInput? then_add_trip = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var (request, preview) = await importRoute.PrepareAsync(
            userId, osm_relation_id, from_stop, to_stop, route_type_id, maps, osm_date, then_add_trip, changes.Now.Date, cancellationToken);
        var change = await changes.StoreAsync(userId, TokenId(user), ImportRouteChange.KindName, request, preview, cancellationToken);
        var prepared = Prepared(change, preview);

        // The picture is the check a list of names cannot give. Without it the change still stands.
        var content = new List<ContentBlock>();
        try
        {
            // Not worth waiting for an index: the section itself is what has to be looked at.
            var drawn = await diagrams.ForLineAsync(userId, osm_relation_id, from_stop, to_stop, osm_date, cancellationToken, waitForIndex: false);
            content.Add(ImageContentBlock.FromBytes(renderer.Render(drawn.Request).Png, "image/png"));
            prepared.Picture = "Dashed: the section to import, as mapped in OpenStreetMap. " +
                (drawn.Notes.FirstOrDefault(note => note.Contains("rebuilding", StringComparison.Ordinal)) ?? "Solid grey: routes the user already has.");
        }
        catch (Exception exception) when (exception is McpException or ArgumentException)
        {
            prepared.Picture = "No picture could be drawn" + (exception is McpException ? $" ({exception.Message})" : "") + ". render_map with subject 'line' draws the same section.";
        }
        content.Add(new TextContentBlock { Text = JsonSerializer.Serialize(prepared, McpSetup.JsonOptions) });
        return new CallToolResult { Content = content };
    }

    [McpServerTool(Name = "apply_change", Title = "Apply a prepared change", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "Saves a change that a prepare_ tool returned. Call it ONLY after the user has seen that change's summary and " +
        "warnings and said yes in the chat — never straight after preparing. If the user chose so for this token, the user's " +
        "app also asks them to confirm before anything is saved; the result says whether that happened. For station visits " +
        "the default is to mark none: pass station_visits 'all', or station_ids with exactly the stations the user agreed to " +
        "(from the preview's station_visits). A change can be applied once, within 30 minutes of preparing it. It can be " +
        "undone with undo_change.")]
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
        var kind = KindOf(change);
        var mark = WhichStations(kind.ProposedStations(change.Request), station_visits, station_ids);
        var preview = McpChangeService.PreviewOf(change);

        // The model was told to ask first, but a tool call proves nothing about what the user saw.
        // Where the client can put a question to the user itself, the answer comes from them.
        // Only for a token whose user asked for it: some apps announce that they can put a question
        // to the user and then decline every one unseen, which would make saving impossible.
        var askInClient = user?.HasClaim(McpTokenAuthenticationHandler.ConfirmInClientClaim, "true") == true;
        var confirmation = ChangeConfirmation.Decide(
            askInClient && server is { IsMrtrSupported: true, ClientCapabilities.Elicitation: not null },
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
                Message = "Not confirmed: the user declined the confirmation question in their app, or the app could not show it " +
                    "(some apps decline such questions unseen). Nothing was saved; the change stays prepared until it expires. " +
                    "If the user did not see a question, their app cannot show one: they can make a token without 'confirm in my app' " +
                    "on their profile page."
            };
        }

        AppliedChange output;
        try
        {
            output = await changes.InTransactionAsync(async () =>
            {
                // Read again inside the transaction: the first read was only to ask the question.
                var current = await changes.FindAsync(userId, change_id, cancellationToken);
                RefuseUnlessPrepared(current);
                var (resultJson, applied) = await kind.ApplyAsync(userId, current.Request, mark, cancellationToken);
                current.Status = McpChangeStatus.Applied;
                current.AppliedAt = changes.Now;
                current.Result = resultJson;
                await changes.SaveAsync(cancellationToken);
                change = current;
                return applied;
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new McpException("This change was being applied by another call at the same moment. It was saved once; list_changes shows it.");
        }

        // Only now is the route committed, and visible to the queue.
        if (kind is ImportRouteChange && output.RouteId is { } routeId)
        {
            NetworkMatchQueueService.Queue.Enqueue(new RouteChanged(routeId));
        }

        output.ChangeId = change.Id.ToString();
        output.Status = "applied";
        output.Message = Done(preview.Summary);
        output.Confirmation = confirmation == Confirmation.Confirmed ? "confirmed by the user in their app"
            : askInClient ? "not asked by the server: this app cannot show questions" : "on the user's yes in the chat (this token does not ask in the app)";
        output.UndoUntilUtc = McpChangeService.Utc(changes.UndoUntil(change));
        return output;
    }

    /// <summary>The preview's summary in the past tense: what was asked is what was done.</summary>
    private static string Done(string summary) =>
        summary.StartsWith("Add ", StringComparison.Ordinal) ? "Added " + summary[4..]
        : summary.StartsWith("Import ", StringComparison.Ordinal) ? "Imported " + summary[7..].Replace(", and add a trip", ", and added a trip", StringComparison.Ordinal)
        : summary.StartsWith("Mark ", StringComparison.Ordinal) ? "Marked " + summary[5..]
        : summary.StartsWith("Change ", StringComparison.Ordinal) ? "Changed " + summary[7..]
        : summary.StartsWith("Ignore ", StringComparison.Ordinal) ? "Ignored " + summary[7..]
        : summary.StartsWith("Apply ", StringComparison.Ordinal) ? "Applied " + summary[6..]
        : summary.StartsWith("Unlink ", StringComparison.Ordinal) ? "Unlinked " + summary[7..]
        : summary.StartsWith("Dismiss ", StringComparison.Ordinal) ? "Dismissed " + summary[8..].Replace(" and keep trip", " and kept trip", StringComparison.Ordinal)
        : summary.StartsWith("Keep ", StringComparison.Ordinal) ? "Kept " + summary[5..].Replace(", and clear the notice", ", and cleared the notice", StringComparison.Ordinal)
        : "Done: " + summary;

    [McpServerTool(Name = "undo_change", Title = "Undo an applied change", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpTokenAuthenticationHandler.WritePolicy)]
    [Description(
        "Takes back a change that apply_change saved, within 7 days: an added trip is deleted, an imported route too, edited " +
        "properties get their old values, every station visit the change marked is put back as it was, and a Träwelling " +
        "check-in or conflict is back where it was. It refuses, and says why, when what it would remove " +
        "was edited in the app since, or when an imported route has other trips by now — then the user has to sort it out " +
        "in the app. Only on the user's request.")]
    public async Task<UndoneChange> UndoChange(
        ClaimsPrincipal? user,
        [Description("The change_id of an applied change (from apply_change or list_changes).")] string change_id,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var change = await changes.FindAsync(userId, change_id, cancellationToken);
        RefuseUnlessUndoable(change);
        var kind = KindOf(change);

        if (await kind.UndoRefusalAsync(userId, change.Result ?? "", cancellationToken) is { } refusal)
        {
            throw new McpException("Not undone. " + refusal);
        }

        string message;
        try
        {
            message = await changes.InTransactionAsync(async () =>
            {
                var current = await changes.FindAsync(userId, change_id, cancellationToken);
                RefuseUnlessUndoable(current);
                var undone = await kind.UndoAsync(userId, current.Result ?? "", cancellationToken);
                current.Status = McpChangeStatus.Undone;
                current.UndoneAt = changes.Now;
                await changes.SaveAsync(cancellationToken);
                return undone;
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new McpException("This change was being undone by another call at the same moment; list_changes shows where it stands.");
        }

        return new UndoneChange { ChangeId = change.Id.ToString(), Status = "undone", Message = message };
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
                throw new McpException("This change was prepared more than 30 minutes ago and has expired: the data may have moved on. Prepare it again and show the user the new preview.");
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
    }

    private IChangeKind KindOf(McpChange change) =>
        _kinds.FirstOrDefault(kind => kind.Kind == change.Kind)
        ?? throw new McpException($"This server does not know changes of kind '{change.Kind}'.");

    /// <summary>The stations to mark: none unless asked, and never one the preview did not propose.</summary>
    private static List<int> WhichStations(IReadOnlyList<int> proposed, string? stationVisits, int[]? stationIds)
    {
        if (stationIds is { Length: > 0 })
        {
            var notProposed = stationIds.Except(proposed).ToList();
            if (notProposed.Count > 0)
            {
                throw new McpException(
                    $"Not among the stations this change proposed: {string.Join(", ", notProposed)}. " +
                    (proposed.Count == 0 ? "It proposed none." : $"It proposed: {string.Join(", ", proposed)}."));
            }
            return stationIds.Distinct().ToList();
        }
        return (stationVisits?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "none" => [],
            "all" => proposed.ToList(),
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
    /// <summary>Why no station is proposed, when none is.</summary>
    public string? StationVisitsNote { get; set; }
    public string Undo { get; set; } = "";
    public string ExpiresAtUtc { get; set; } = "";
    /// <summary>What the image that came with this result shows, or why there is none.</summary>
    public string? Picture { get; set; }
    /// <summary>What to do with this result.</summary>
    public string Next { get; set; } = "";
}

public sealed class AppliedChange
{
    public string ChangeId { get; set; } = "";
    /// <summary><c>applied</c>, or <c>not_applied</c> when the user said no.</summary>
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
    /// <summary>The route that was created, for an import.</summary>
    public int? RouteId { get; set; }
    public int? TripId { get; set; }
    /// <summary>The trips a batch change touched.</summary>
    public List<int>? TripIds { get; set; }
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
