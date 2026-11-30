#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using OV_DB.Mcp.Tools;
using OV_DB.Models;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Enums;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Changes;

public sealed class MarkVisitRequest
{
    public int StationId { get; set; }
    /// <summary><c>got_on_off</c> or <c>stopped</c>.</summary>
    public string Level { get; set; } = VisitLevels.Stopped;
    /// <summary>The trip that dates the visit, when one does.</summary>
    public int? TripId { get; set; }
    /// <summary>A date without a trip, when the user gave one.</summary>
    public DateTime? Date { get; set; }
}

public sealed class MarkVisitResult
{
    public VisitTouched Visit { get; set; } = new();
}

/// <summary>
/// Marking a station visited on its own, without adding a trip: the user's word that they were
/// there, dated from a trip of theirs, from a date, or not at all. Only ever adds to the record, as
/// marking in the app does: it never lowers a level or moves a date later.
/// </summary>
public class MarkVisitChange(
    OVDBDatabaseContext dbContext,
    IStationVisitService stationVisits,
    IStationTripMatcher matcher,
    IMatcherWarmupQueue warmupQueue,
    AddTripChange addTrip,
    McpLookups lookups) : IChangeKind
{
    public const string KindName = "mark_visit";
    public string Kind => KindName;

    public async Task<(MarkVisitRequest Request, ChangePreview Preview)> PrepareAsync(
        int userId, int stationId, string? level, int? tripId, string? date, DateTime today, CancellationToken cancellationToken)
    {
        var station = await dbContext.Stations.AsNoTracking()
            .Where(s => s.Id == stationId)
            .Select(s => new { s.Id, s.Name })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new McpException($"Unknown station id {stationId}. Use resolve with kind 'station' to find it.");

        var normalised = (level?.Trim().ToLowerInvariant()) switch
        {
            "got_on_off" or "entry_exit" => VisitLevels.GotOnOff,
            "stopped" => VisitLevels.Stopped,
            _ => throw new McpException("level must be 'got_on_off' (the user got on or off there) or 'stopped' (a train they were on stopped there).")
        };
        if (tripId != null && !string.IsNullOrWhiteSpace(date))
        {
            throw new McpException("Give trip_id or date, not both: a trip dates the visit by itself.");
        }

        var warnings = new List<string>();
        DateTime? day = null;
        string? tripText = null;
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        if (tripId is { } id)
        {
            var trip = await dbContext.RouteInstances.AsNoTracking()
                .Where(ri => ri.RouteInstanceId == id && ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
                .Select(ri => new { ri.Date, ri.Route.Name, ri.Route.NameNL })
                .SingleOrDefaultAsync(cancellationToken)
                ?? throw new McpException($"Trip {id} is not one of the user's trips.");
            day = trip.Date.Date;
            tripText = $"{McpLookups.Day(trip.Date)} {McpLookups.Pick(dutch, trip.Name, trip.NameNL)} (trip {id})";
            await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
            var reaches = (await matcher.FindStationTripsAsync(userId, stationId, cancellationToken)).Offered.Any(c => c.RouteInstanceId == id);
            if (!reaches)
            {
                warnings.Add($"Trip {id}'s route does not start, end or pass within 300 m of {station.Name}. Check it is the right trip.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(date))
        {
            day = TripQueryService.ParseDay(date, "date");
            if (day > today.AddDays(1))
            {
                throw new McpException($"{McpLookups.Day(day)} is in the future.");
            }
        }

        // What it would change. Marking only adds: a lower level or a later date changes nothing.
        var visit = await dbContext.StationVisits.AsNoTracking().SingleOrDefaultAsync(v => v.UserId == userId && v.StationId == stationId, cancellationToken);
        var gotOnOff = normalised == VisitLevels.GotOnOff;
        string effect;
        if (visit == null)
        {
            effect = "new visit";
        }
        else
        {
            var known = gotOnOff ? visit.FirstEntryExitDate : visit.FirstStoppedDate;
            // Raising to got on/off needs a date to stand on: the one given, or the stopped date it
            // already has. An undated visit stays undated — the record has no level without a date.
            var raises = gotOnOff && visit.FirstEntryExitDate == null && (day != null || visit.FirstStoppedDate != null);
            var earlier = day != null && (known == null || day < known);
            if (!raises && !earlier)
            {
                throw new McpException(
                    $"Nothing would change: {station.Name} is already marked {McpLookups.VisitLevel(visit)}" +
                    (known != null ? $" since {McpLookups.Day(known)}" : "") + ". Marking never lowers a level or moves a date later; in the app the visit can be corrected.");
            }
            effect = raises ? $"raises the visit from {McpLookups.VisitLevel(visit)} to got_on_off" : $"makes {McpLookups.Day(day)} the first date (was {McpLookups.Day(known) ?? "undated"})";
        }

        // A trip that could date it, when none was given: the model can offer it.
        if (tripId == null && day == null)
        {
            await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
            var candidate = (await matcher.FindStationTripsAsync(userId, stationId, cancellationToken)).Offered
                .Where(c => c.Evidence == VisitEvidence.RouteEndpoint)
                .OrderBy(c => c.Date)
                .FirstOrDefault();
            if (candidate != null)
            {
                warnings.Add($"No date given, so the visit stays undated. The user's earliest trip starting or ending here is trip {candidate.RouteInstanceId} on {McpLookups.Day(candidate.Date)} ({candidate.RouteName}): with trip_id it would date the visit.");
            }
        }

        var request = new MarkVisitRequest { StationId = stationId, Level = normalised, TripId = tripId, Date = tripId == null ? day : null };
        var diff = new Dictionary<string, string>
        {
            ["station"] = $"{station.Name} (station {stationId})",
            ["level"] = normalised,
            ["effect"] = effect
        };
        if (tripText != null)
        {
            diff["dated_from"] = tripText;
        }
        else if (day != null)
        {
            diff["date"] = McpLookups.Day(day.Value);
        }
        var preview = new ChangePreview
        {
            Summary = $"Mark {station.Name} as {(gotOnOff ? "got on or off" : "stopped at")}" + (day != null ? $", first on {McpLookups.Day(day.Value)}" : ", undated") + ".",
            Diff = diff,
            Warnings = warnings.Count > 0 ? warnings : null,
            Undo = "Can be undone for 7 days: the visit is put back as it was (removed if it is new). Undo refuses once the visit has been changed in the app."
        };
        return (request, preview);
    }

    public IReadOnlyList<int> ProposedStations(string requestJson) => [];

    public async Task<(string ResultJson, AppliedChange Output)> ApplyAsync(int userId, string requestJson, IReadOnlyCollection<int> markStations, CancellationToken cancellationToken)
    {
        var request = AddTripChange.Read<MarkVisitRequest>(requestJson);
        var level = request.Level == VisitLevels.GotOnOff ? StationVisitLevel.EntryExit : StationVisitLevel.Stopped;
        var name = await dbContext.Stations.AsNoTracking().Where(s => s.Id == request.StationId).Select(s => s.Name).SingleOrDefaultAsync(cancellationToken) ?? "";
        var existing = await stationVisits.GetAsync(userId, request.StationId, cancellationToken);
        var before = existing == null ? null : VisitState.Of(existing);

        OVDB_database.Models.StationVisit marked;
        try
        {
            marked = request.TripId is { } tripId
                ? await stationVisits.MarkFromTripAsync(userId, request.StationId, level, tripId, StationVisitSource.Assistant, cancellationToken)
                : await stationVisits.MarkAsync(userId, request.StationId, level, request.Date, StationVisitSource.Assistant, cancellationToken);
        }
        catch (ArgumentException)
        {
            throw new McpException($"Trip {request.TripId} is no longer one of the user's trips. Nothing was marked.");
        }

        var result = new MarkVisitResult
        {
            Visit = new VisitTouched { StationId = request.StationId, StationName = name, WasNew = before == null, Before = before, After = VisitState.Of(marked) }
        };
        return (JsonSerializer.Serialize(result), new AppliedChange { StationsMarked = [name], Link = null });
    }

    public async Task<string?> UndoRefusalAsync(int userId, string resultJson, CancellationToken cancellationToken)
    {
        var result = AddTripChange.Read<MarkVisitResult>(resultJson);
        var current = await stationVisits.GetAsync(userId, result.Visit.StationId, cancellationToken);
        if (current == null)
        {
            return $"The visit for {result.Visit.StationName} was removed in the app since: there is nothing left to undo.";
        }
        return VisitState.Of(current).SameAs(result.Visit.After)
            ? null
            : $"The visit for {result.Visit.StationName} was changed after it was marked. Undo would overwrite that change.";
    }

    public async Task<string> UndoAsync(int userId, string resultJson, CancellationToken cancellationToken)
    {
        var result = AddTripChange.Read<MarkVisitResult>(resultJson);
        await addTrip.RestoreVisitAsync(userId, result.Visit, cancellationToken);
        return result.Visit.WasNew
            ? $"The visit for {result.Visit.StationName} was removed again."
            : $"The visit for {result.Visit.StationName} is back as it was.";
    }
}
