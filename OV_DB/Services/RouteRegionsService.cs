using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using OVDB_database.Database;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace OV_DB.Services;

public interface IRouteRegionsService
{
    /// <summary>Sets the route's regions from its line, and measures how much of it lies in each (<see cref="RouteRegionShare"/>). The caller saves.</summary>
    Task<bool> AssignRegionsToRouteAsync(Route route);

    /// <summary>Measures how much of the route lies in each of the regions it already has, replacing what was stored. The caller saves.</summary>
    Task MeasureSharesAsync(Route route);
}

public class RouteRegionsService(OVDBDatabaseContext dbContext, ILogger<RouteRegionsService> logger) : IRouteRegionsService
{
    // Loaded once per service instance (i.e. once per batch refresh / per import request) so a
    // batch of N routes no longer issues 3N region queries that each materialize full polygons.
    private List<Region> _topLevelRegions;
    private ILookup<int, Region> _childrenByParent;
    private Dictionary<int, IPreparedGeometry> _prepared;
    private Dictionary<int, Geometry> _geometry;

    private async Task EnsureHierarchyLoadedAsync()
    {
        if (_prepared != null)
            return;

        var allRegions = await dbContext.Regions.Where(r => r.Geometry != null).ToListAsync();
        _prepared = new Dictionary<int, IPreparedGeometry>(allRegions.Count);
        _geometry = new Dictionary<int, Geometry>(allRegions.Count);
        foreach (var region in allRegions)
        {
            _prepared[region.Id] = PreparedGeometryFactory.Prepare(region.Geometry);
            _geometry[region.Id] = region.Geometry;
        }
        _topLevelRegions = allRegions.Where(r => !r.ParentRegionId.HasValue).ToList();
        _childrenByParent = allRegions.Where(r => r.ParentRegionId.HasValue).ToLookup(r => r.ParentRegionId.Value);
    }

    public async Task<bool> AssignRegionsToRouteAsync(Route route)
    {
        route.Regions ??= [];
        var existingRegions = route.Regions.Select(r => r.Id).ToHashSet();
        route.Regions.Clear();

        await EnsureHierarchyLoadedAsync();

        // Top-level regions (countries) that the route passes through.
        var matchedTopLevel = _topLevelRegions.Where(r => Intersects(r, route)).ToList();
        foreach (var region in matchedTopLevel)
        {
            route.Regions.Add(region);
        }

        // Intermediate regions: children of the matched top-level regions.
        var matchedIntermediate = new List<Region>();
        foreach (var parent in matchedTopLevel)
        {
            foreach (var child in _childrenByParent[parent.Id])
            {
                if (Intersects(child, route))
                {
                    route.Regions.Add(child);
                    matchedIntermediate.Add(child);
                }
            }
        }

        // Sub-regions: children of the matched intermediate regions.
        foreach (var parent in matchedIntermediate)
        {
            foreach (var child in _childrenByParent[parent.Id])
            {
                if (Intersects(child, route))
                {
                    route.Regions.Add(child);
                }
            }
        }

        await MeasureSharesAsync(route);

        var newRegions = route.Regions.Select(r => r.Id).ToHashSet();
        var updated = !existingRegions.SetEquals(newRegions);
        if (updated)
        {
            logger.LogDebug("Route {RouteName} (ID: {RouteId}) regions updated: {OldRegions} => {NewRegions}",
                route.Name, route.RouteId, string.Join(", ", existingRegions), string.Join(", ", newRegions));
        }
        return updated;
    }

    public async Task MeasureSharesAsync(Route route)
    {
        await EnsureHierarchyLoadedAsync();
        if (route.RouteId > 0)
        {
            dbContext.RouteRegionShares.RemoveRange(await dbContext.RouteRegionShares.Where(s => s.RouteId == route.RouteId).ToListAsync());
        }
        var line = route.LineString;
        if (line == null || line.IsEmpty || line.Length <= 0)
        {
            return;
        }
        foreach (var region in route.Regions ?? [])
        {
            if (Share(region.Id, route) is { } fraction)
            {
                dbContext.RouteRegionShares.Add(new RouteRegionShare { Route = route, RouteId = route.RouteId, RegionId = region.Id, Fraction = fraction });
            }
        }
    }

    /// <summary>
    /// The part of the route's line inside the region, as a share of its length. In degrees, as the
    /// app's own export measures it: the error is the change of scale along one route, small.
    /// </summary>
    private double? Share(int regionId, Route route)
    {
        if (!_prepared.TryGetValue(regionId, out var prepared))
            return null;
        try
        {
            // Most routes lie wholly in a region: the cheap test first, the intersection only at a border.
            if (prepared.Contains(route.LineString))
                return 1.0;
            // An imported line can come from a differently configured factory, which Intersection refuses.
            var region = _geometry[regionId];
            var inside = region.Intersection(region.Factory.CreateGeometry(route.LineString)).Length / route.LineString.Length;
            return Math.Clamp(inside, 0.0, 1.0);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to measure route {RouteId} in region {RegionId}", route.RouteId, regionId);
            return null;
        }
    }

    private bool Intersects(Region region, Route route)
    {
        if (!_prepared.TryGetValue(region.Id, out var prepared))
            return false;
        try
        {
            return prepared.Intersects(route.LineString);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to check region {RegionName} (ID: {RegionId}) for route {RouteId}", region.Name, region.Id, route.RouteId);
            return false;
        }
    }
}
