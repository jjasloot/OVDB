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
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Changes;

public sealed class EditTripsRequest
{
    public List<int> TripIds { get; set; } = [];
    /// <summary>Properties to set: added, or their value replaced.</summary>
    public List<TripPropertyInput> Set { get; set; } = [];
    /// <summary>Property keys to remove.</summary>
    public List<string> Remove { get; set; } = [];
}

public sealed class EditTripsResult
{
    public List<EditedTrip> Trips { get; set; } = [];
}

public sealed class EditedTrip
{
    public int TripId { get; set; }
    public List<TripPropertyInput> PropertiesBefore { get; set; } = [];
    /// <summary>The trip as the change left it: an undo refuses once it no longer looks like this.</summary>
    public string SnapshotAfter { get; set; } = "";
}

/// <summary>
/// Setting or removing properties (tags) on trips the user already has — one trip or a batch, such
/// as six rides that all lack their train type. Saved through the app's own trip service, which
/// leaves everything but the properties as it was.
/// </summary>
public class EditTripsChange(OVDBDatabaseContext dbContext, IRouteInstanceService routeInstances, AddTripChange addTrip, McpLookups lookups) : IChangeKind
{
    public const string KindName = "edit_trips";
    public const int MaxTrips = 100;
    public string Kind => KindName;

    public async Task<(EditTripsRequest Request, ChangePreview Preview)> PrepareAsync(
        int userId, IReadOnlyList<int>? tripIds, IReadOnlyList<TripPropertyInput>? set, IReadOnlyList<string>? remove, CancellationToken cancellationToken)
    {
        var ids = (tripIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
        {
            throw new McpException("Give the trip_ids to edit (from query_trips).");
        }
        if (ids.Count > MaxTrips)
        {
            throw new McpException($"At most {MaxTrips} trips in one change; got {ids.Count}.");
        }
        var toSet = AddTripChange.CleanProperties(set);
        var toRemove = (remove ?? []).Select(k => k.Trim()).Where(k => k.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (toSet.Count == 0 && toRemove.Count == 0)
        {
            throw new McpException("Nothing to change: give set_properties and/or remove_properties.");
        }
        var both = toSet.Select(p => p.Key).Intersect(toRemove, StringComparer.Ordinal).ToList();
        if (both.Count > 0)
        {
            throw new McpException($"Both set and removed: {string.Join(", ", both)}.");
        }
        if (toSet.GroupBy(p => p.Key, StringComparer.Ordinal).Any(g => g.Count() > 1))
        {
            throw new McpException("Each key at most once in set_properties.");
        }

        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var trips = await dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ids.Contains(ri.RouteInstanceId) && ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Select(ri => new { ri.RouteInstanceId, ri.Date, ri.Route.Name, ri.Route.NameNL })
            .ToListAsync(cancellationToken);
        var unknown = ids.Except(trips.Select(t => t.RouteInstanceId)).ToList();
        if (unknown.Count > 0)
        {
            throw new McpException($"Not trips of this user: {string.Join(", ", unknown)}.");
        }
        var current = await dbContext.RouteInstanceProperties.AsNoTracking()
            .Where(p => ids.Contains(p.RouteInstanceId))
            .Select(p => new { p.RouteInstanceId, p.Key, p.Value, p.Bool })
            .ToListAsync(cancellationToken);
        var byTrip = current.ToLookup(p => p.RouteInstanceId);

        // Per trip, what would actually change: a value already as asked is no change.
        var changed = 0;
        var lines = new List<string>();
        foreach (var trip in trips.OrderBy(t => t.Date))
        {
            var mine = byTrip[trip.RouteInstanceId].ToList();
            var parts = new List<string>();
            foreach (var property in toSet)
            {
                var existing = mine.FirstOrDefault(p => p.Key == property.Key);
                if (existing == null)
                {
                    parts.Add($"+{property.Key}: {Show(property.Value, property.Bool)}");
                }
                else if (existing.Value != property.Value || existing.Bool != property.Bool)
                {
                    parts.Add($"{property.Key}: {Show(existing.Value, existing.Bool)} → {Show(property.Value, property.Bool)}");
                }
            }
            parts.AddRange(toRemove.Where(k => mine.Any(p => p.Key == k)).Select(k => $"−{k}"));
            if (parts.Count > 0)
            {
                changed++;
            }
            lines.Add($"trip {trip.RouteInstanceId} ({McpLookups.Day(trip.Date)}, {McpLookups.Pick(dutch, trip.Name, trip.NameNL)}): {(parts.Count == 0 ? "already so" : string.Join("; ", parts))}");
        }
        if (changed == 0)
        {
            throw new McpException("Nothing would change: every trip already has these properties as asked.");
        }

        var knownKeys = await dbContext.RouteInstanceProperties.AsNoTracking()
            .Where(p => p.RouteInstance.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Select(p => p.Key).Distinct().ToListAsync(cancellationToken);
        var warnings = toSet.Select(p => p.Key)
            .Where(k => !knownKeys.Contains(k))
            .Select(k => $"'{k}' is a new property key for this user" +
                (knownKeys.FirstOrDefault(known => string.Equals(known, k, StringComparison.OrdinalIgnoreCase)) is { } close ? $"; they already use '{close}'" : "") + ".")
            .ToList();

        var request = new EditTripsRequest { TripIds = ids, Set = toSet, Remove = toRemove };
        var preview = new ChangePreview
        {
            Summary = $"Change the properties of {changed} trip{(changed == 1 ? "" : "s")}" +
                (toSet.Count > 0 ? $": set {string.Join(", ", toSet.Select(p => $"{p.Key} = {Show(p.Value, p.Bool)}"))}" : "") +
                (toRemove.Count > 0 ? $"{(toSet.Count > 0 ? ";" : ":")} remove {string.Join(", ", toRemove)}" : "") + ".",
            Diff = lines.Select((line, i) => (Key: $"{i + 1}", Line: line)).ToDictionary(x => x.Key, x => x.Line),
            Warnings = warnings.Count > 0 ? warnings : null,
            Undo = "Can be undone for 7 days: each trip's properties are put back as they were. Undo refuses once one of the trips has been edited in the app since."
        };
        return (request, preview);
    }

    private static string Show(string? value, bool? flag) => value ?? (flag == true ? "yes" : flag == false ? "no" : "");

    public IReadOnlyList<int> ProposedStations(string requestJson) => [];

    public async Task<(string ResultJson, AppliedChange Output)> ApplyAsync(int userId, string requestJson, IReadOnlyCollection<int> markStations, CancellationToken cancellationToken)
    {
        var request = AddTripChange.Read<EditTripsRequest>(requestJson);
        var result = new EditTripsResult();
        foreach (var tripId in request.TripIds)
        {
            var (before, update) = await UpdateForAsync(userId, tripId, cancellationToken);
            var properties = update.RouteInstanceProperties.Where(p => !request.Remove.Contains(p.Key ?? "")).ToList();
            foreach (var set in request.Set)
            {
                var existing = properties.FirstOrDefault(p => p.Key == set.Key);
                if (existing != null)
                {
                    existing.Value = set.Value;
                    existing.Bool = set.Bool;
                }
                else
                {
                    properties.Add(new RouteInstancePropertyUpdate { Key = set.Key, Value = set.Value, Bool = set.Bool });
                }
            }
            update.RouteInstanceProperties = properties;
            await SaveAsync(userId, update, tripId, cancellationToken);
            result.Trips.Add(new EditedTrip { TripId = tripId, PropertiesBefore = before, SnapshotAfter = await addTrip.SnapshotAsync(tripId, cancellationToken) ?? "" });
        }
        return (JsonSerializer.Serialize(result), new AppliedChange { TripIds = request.TripIds });
    }

    public async Task<string?> UndoRefusalAsync(int userId, string resultJson, CancellationToken cancellationToken)
    {
        var result = AddTripChange.Read<EditTripsResult>(resultJson);
        foreach (var trip in result.Trips)
        {
            var snapshot = await addTrip.SnapshotAsync(trip.TripId, cancellationToken);
            if (snapshot == null)
            {
                return $"Trip {trip.TripId} was deleted since.";
            }
            if (snapshot != trip.SnapshotAfter)
            {
                return $"Trip {trip.TripId} was edited after this change. Undo would throw that edit away.";
            }
        }
        return null;
    }

    public async Task<string> UndoAsync(int userId, string resultJson, CancellationToken cancellationToken)
    {
        var result = AddTripChange.Read<EditTripsResult>(resultJson);
        foreach (var trip in result.Trips)
        {
            var (_, update) = await UpdateForAsync(userId, trip.TripId, cancellationToken);
            update.RouteInstanceProperties = trip.PropertiesBefore
                .Select(p => new RouteInstancePropertyUpdate { Key = p.Key, Value = p.Value, Bool = p.Bool })
                .ToList();
            await SaveAsync(userId, update, trip.TripId, cancellationToken);
        }
        return $"The properties of {result.Trips.Count} trip{(result.Trips.Count == 1 ? " are" : "s are")} back as they were.";
    }

    /// <summary>
    /// The trip as an update that changes nothing: its own date, times and maps, and its properties
    /// with their ids. The trip service replaces properties and maps with what an update lists, so
    /// everything has to be there.
    /// </summary>
    private async Task<(List<TripPropertyInput> Properties, RouteInstanceUpdate Update)> UpdateForAsync(int userId, int tripId, CancellationToken cancellationToken)
    {
        var trip = await dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ri.RouteInstanceId == tripId && ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Select(ri => new { ri.RouteId, ri.Date, ri.StartTime, ri.EndTime, ri.ScheduledStartTime, ri.ScheduledEndTime })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new McpException($"Trip {tripId} is no longer one of the user's trips. Nothing was changed.");
        var properties = await dbContext.RouteInstanceProperties.AsNoTracking()
            .Where(p => p.RouteInstanceId == tripId)
            .Select(p => new { p.RouteInstancePropertyId, p.Key, p.Value, p.Bool })
            .ToListAsync(cancellationToken);
        var maps = await dbContext.Set<RouteInstanceMap>().AsNoTracking()
            .Where(m => m.RouteInstanceId == tripId)
            .Select(m => m.MapId)
            .ToListAsync(cancellationToken);
        var update = new RouteInstanceUpdate
        {
            RouteInstanceId = tripId,
            RouteId = trip.RouteId,
            Date = trip.Date,
            StartTime = trip.StartTime,
            EndTime = trip.EndTime,
            ScheduledStartTime = trip.ScheduledStartTime,
            ScheduledEndTime = trip.ScheduledEndTime,
            RouteInstanceProperties = properties
                .Select(p => new RouteInstancePropertyUpdate { RouteInstancePropertyId = p.RouteInstancePropertyId, Key = p.Key, Value = p.Value, Bool = p.Bool })
                .ToList(),
            RouteInstanceMaps = maps.Select(id => new RouteInstanceMap { MapId = id }).ToList()
        };
        return (properties.Select(p => new TripPropertyInput { Key = p.Key, Value = p.Value, Bool = p.Bool }).ToList(), update);
    }

    private async Task SaveAsync(int userId, RouteInstanceUpdate update, int tripId, CancellationToken cancellationToken)
    {
        var saved = await routeInstances.SaveAsync(userId, update, cancellationToken);
        if (saved.Status != RouteInstanceSaveStatus.Saved || saved.Instance == null)
        {
            throw new McpException($"Trip {tripId} could not be saved. Nothing was changed.");
        }
    }
}
