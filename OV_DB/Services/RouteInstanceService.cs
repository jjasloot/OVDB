using Microsoft.EntityFrameworkCore;
using OV_DB.Models;
using OVDB_database.Database;
using OVDB_database.Models;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Services;

public enum RouteInstanceSaveStatus
{
    Saved,
    /// <summary>The route does not exist or is on none of the user's maps.</summary>
    RouteNotFound,
    /// <summary>The Träwelling status this trip would import already has a trip.</summary>
    AlreadyImported
}

/// <param name="Instance">The trip as saved. Null when an update named a trip the route does not have: nothing was written.</param>
/// <param name="StatusKey">The Träwelling status the trip imports, with both its ids; empty for a manual trip.</param>
/// <param name="StatusPayload">That status's stored check-in, for whoever wants its calling pattern. Its inbox row is gone by now.</param>
public sealed record RouteInstanceSaveResult(RouteInstanceSaveStatus Status, RouteInstance Instance, TraewellingStatusKey StatusKey, string StatusPayload);

public interface IRouteInstanceService
{
    /// <summary>Creates a trip, or updates the one named in <paramref name="update"/>.</summary>
    Task<RouteInstanceSaveResult> SaveAsync(int userId, RouteInstanceUpdate update, CancellationToken cancellationToken = default);
    /// <summary>What <see cref="SaveAsync"/> would refuse, without writing anything.</summary>
    Task<RouteInstanceSaveStatus> ValidateAsync(int userId, RouteInstanceUpdate update, CancellationToken cancellationToken = default);
    /// <summary>The maps among these that are the user's own: the only ones a trip is ever put on.</summary>
    Task<List<int>> OwnMapIdsAsync(int userId, IEnumerable<int> requestedMapIds, CancellationToken cancellationToken = default);
    /// <summary>Deletes a trip of the user's. False when there is no such trip.</summary>
    Task<bool> DeleteAsync(int userId, int routeInstanceId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Saving and deleting a trip (a <see cref="RouteInstance"/>): ownership, the maps it may be put on,
/// its properties, its duration, and the Träwelling status it imports. The one place this happens,
/// for the web app (<c>PUT api/routes/instances</c>) and the MCP server alike.
/// </summary>
public class RouteInstanceService(OVDBDatabaseContext dbContext, ITimezoneService timezoneService) : IRouteInstanceService
{
    public async Task<RouteInstanceSaveResult> SaveAsync(int userId, RouteInstanceUpdate update, CancellationToken cancellationToken = default)
    {
        // Ownership only. Pulling the route in with every trip it has ever had attached — each
        // row carrying a copy of the route's geometry, which is megabytes on a long line — was
        // most of what made saving one trip feel slow.
        var routeExists = await dbContext.Routes
            .AnyAsync(r => r.RouteId == update.RouteId && r.RouteMaps.Any(rm => rm.Map.UserId == userId), cancellationToken);

        if (!routeExists)
        {
            return new RouteInstanceSaveResult(RouteInstanceSaveStatus.RouteNotFound, null, default, null);
        }

        // Only the caller's own maps: the ids come from the request, and an unchecked id would
        // put this trip on someone else's (possibly public) map.
        var requestedMapIds = (update.RouteInstanceMaps ?? new List<RouteInstanceMap>()).Select(m => m.MapId).Distinct().ToList();
        var mapIds = await dbContext.Maps
            .Where(m => m.UserId == userId && requestedMapIds.Contains(m.MapId))
            .Select(m => m.MapId)
            .ToListAsync();

        // Read at most once, and only if a duration is actually computed: the timezone lookup
        // wants the first and last coordinate, and the geometry is expensive to fetch for
        // nothing.
        NetTopologySuite.Geometries.LineString geometry = null;
        var geometryRead = false;
        async Task<NetTopologySuite.Geometries.LineString> RouteGeometryAsync()
        {
            if (!geometryRead)
            {
                geometry = await dbContext.Routes
                    .Where(r => r.RouteId == update.RouteId)
                    .Select(r => r.LineString)
                    .SingleOrDefaultAsync();
                geometryRead = true;
            }
            return geometry;
        }

        // A newly created instance only gets its id once saved, and the caller needs it to date
        // any station suggestions against the trip it just imported.
        RouteInstance savedInstance = null;

        // The Träwelling status this trip imports, if any. Both ids, and the payload, come from its
        // inbox row, which is deleted once the trip is saved.
        var statusKey = TraewellingStatusKey.Parse(update.TraewellingStatusId);
        string statusPayload = null;
        if (!statusKey.IsEmpty)
        {
            var inboxRow = await dbContext.TrawellingInboxStatuses
                .Where(s => s.UserId == userId)
                .WhereStatus(statusKey)
                .Select(s => new { s.TrawellingStatusId, s.TrawellingStatusUuid, s.PayloadJson })
                .FirstOrDefaultAsync();
            if (inboxRow != null)
            {
                statusKey = new TraewellingStatusKey(inboxRow.TrawellingStatusId, inboxRow.TrawellingStatusUuid);
                statusPayload = inboxRow.PayloadJson;
            }
        }

        if (update.RouteInstanceId.HasValue)
        {
            var current = await dbContext.RouteInstances
                .Where(ri => ri.RouteInstanceId == update.RouteInstanceId.Value && ri.RouteId == update.RouteId)
                .Include(ri => ri.RouteInstanceProperties)
                .Include(ri => ri.RouteInstanceMaps)
                .AsSplitQuery()
                .SingleOrDefaultAsync();
            savedInstance = current;
            if (current != null)
            {
                current.Date = update.Date;
                current.StartTime = update.StartTime;
                current.EndTime = update.EndTime;
                current.ScheduledStartTime = update.ScheduledStartTime;
                current.ScheduledEndTime = update.ScheduledEndTime;

                // Calculate and store duration if both start and end times are provided
                if (current.StartTime.HasValue && current.EndTime.HasValue)
                {
                    current.DurationHours = timezoneService.CalculateDurationInHours(
                        current.StartTime.Value,
                        current.EndTime.Value,
                        await RouteGeometryAsync());
                }
                else
                {
                    current.DurationHours = null;
                }

                var toDelete = current.RouteInstanceProperties.Where(ri => !update.RouteInstanceProperties.Any(uri => uri.RouteInstancePropertyId == ri.RouteInstancePropertyId)).ToList();
                current.RouteInstanceProperties = current.RouteInstanceProperties.Where(ri => !toDelete.Any(dri => dri.RouteInstancePropertyId == ri.RouteInstancePropertyId)).ToList();

                update.RouteInstanceProperties.ForEach(rip =>
                {
                    if (rip.RouteInstancePropertyId.HasValue)
                    {
                        var currentProp = current.RouteInstanceProperties.Single(rp => rp.RouteInstancePropertyId == rip.RouteInstancePropertyId);
                        currentProp.Key = rip.Key;
                        currentProp.Bool = rip.Bool;
                        currentProp.Value = rip.Value;
                    }
                    else
                    {
                        current.RouteInstanceProperties.Add(new RouteInstanceProperty
                        {
                            Key = rip.Key,
                            Bool = rip.Bool,
                            Value = rip.Value
                        });
                    }
                });

                current.RouteInstanceMaps = current.RouteInstanceMaps.Where(ri => mapIds.Contains(ri.MapId)).ToList();
                mapIds.Where(id => !current.RouteInstanceMaps.Any(ri => ri.MapId == id)).ToList()
                    .ForEach(id => current.RouteInstanceMaps.Add(new RouteInstanceMap { MapId = id }));

                if (!statusKey.IsEmpty)
                {
                    current.TrawellingStatusId = statusKey.Id;
                    current.TrawellingStatusUuid = statusKey.Uuid;
                }

            }
        }
        else
        {
            // A double-click or a second tab must not import the same check-in twice: later
            // updates and deletes from Träwelling would only ever reach one of the copies.
            if (!statusKey.IsEmpty && await dbContext.RouteInstances.WhereStatus(statusKey).AnyAsync(ri =>
                    (ri.RouteInstanceMaps.Any(rim => rim.Map.UserId == userId) || ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))))
            {
                return new RouteInstanceSaveResult(RouteInstanceSaveStatus.AlreadyImported, null, statusKey, null);
            }

            var newInstance = new RouteInstance
            {
                RouteId = update.RouteId,
                Date = update.Date,
                StartTime = update.StartTime,
                EndTime = update.EndTime,
                ScheduledStartTime = update.ScheduledStartTime,
                ScheduledEndTime = update.ScheduledEndTime,
                TrawellingStatusId = statusKey.Id,
                TrawellingStatusUuid = statusKey.Uuid,
            };

            // Calculate and store duration if both start and end times are provided
            if (newInstance.StartTime.HasValue && newInstance.EndTime.HasValue)
            {
                newInstance.DurationHours = timezoneService.CalculateDurationInHours(
                    newInstance.StartTime.Value,
                    newInstance.EndTime.Value,
                    await RouteGeometryAsync());
            }

            newInstance.RouteInstanceProperties = new List<RouteInstanceProperty>();
            update.RouteInstanceProperties.ForEach(rip =>
            {
                newInstance.RouteInstanceProperties.Add(
                    new RouteInstanceProperty
                    {
                        Key = rip.Key,
                        Bool = rip.Bool,
                        Value = rip.Value
                    });
            });
            newInstance.RouteInstanceMaps = mapIds.Select(id => new RouteInstanceMap { MapId = id }).ToList();
            dbContext.RouteInstances.Add(newInstance);
            savedInstance = newInstance;
        }
        await dbContext.SaveChangesAsync(cancellationToken);

        if (!statusKey.IsEmpty)
        {
            // The status is imported now; its Träwelling inbox row is no longer pending. Here
            // rather than with whatever the caller does next (fetching station suggestions,
            // which can be abandoned): skipping this would leave an imported trip sitting in
            // the inbox pretending it still needs importing.
            // Loaded and removed rather than deleted in bulk: one row, and it works on every provider.
            var rows = await dbContext.TrawellingInboxStatuses
                .Where(s => s.UserId == userId)
                .WhereStatus(statusKey)
                .ToListAsync(cancellationToken);
            if (rows.Count > 0)
            {
                dbContext.TrawellingInboxStatuses.RemoveRange(rows);
                await dbContext.SaveChangesAsync(cancellationToken);
            }
        }

        return new RouteInstanceSaveResult(RouteInstanceSaveStatus.Saved, savedInstance, statusKey, statusPayload);
    }

    public async Task<RouteInstanceSaveStatus> ValidateAsync(int userId, RouteInstanceUpdate update, CancellationToken cancellationToken = default)
    {
        var routeExists = await dbContext.Routes
            .AnyAsync(r => r.RouteId == update.RouteId && r.RouteMaps.Any(rm => rm.Map.UserId == userId), cancellationToken);
        if (!routeExists)
        {
            return RouteInstanceSaveStatus.RouteNotFound;
        }
        var statusKey = TraewellingStatusKey.Parse(update.TraewellingStatusId);
        if (!update.RouteInstanceId.HasValue && !statusKey.IsEmpty && await dbContext.RouteInstances.WhereStatus(statusKey).AnyAsync(ri =>
                ri.RouteInstanceMaps.Any(rim => rim.Map.UserId == userId) || ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId), cancellationToken))
        {
            return RouteInstanceSaveStatus.AlreadyImported;
        }
        return RouteInstanceSaveStatus.Saved;
    }

    public Task<List<int>> OwnMapIdsAsync(int userId, IEnumerable<int> requestedMapIds, CancellationToken cancellationToken = default)
    {
        var requested = requestedMapIds.Distinct().ToList();
        return dbContext.Maps
            .Where(m => m.UserId == userId && requested.Contains(m.MapId))
            .Select(m => m.MapId)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(int userId, int routeInstanceId, CancellationToken cancellationToken = default)
    {
        var routeInstance = await dbContext.RouteInstances
            .Where(r => r.RouteInstanceId == routeInstanceId && r.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .SingleOrDefaultAsync(cancellationToken);
        if (routeInstance == null)
        {
            return false;
        }

        dbContext.RouteInstances.Remove(routeInstance);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }
}
