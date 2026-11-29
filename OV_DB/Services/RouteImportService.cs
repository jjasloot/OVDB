using GeoJSON.Net.Geometry;
using Microsoft.EntityFrameworkCore;
using OV_DB.Helpers;
using OV_DB.Models;
using OVDB_database.Database;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Services;

/// <summary>What an import may set at once, where the web importer leaves it to the route editor afterwards.</summary>
public sealed class RouteImportOptions
{
    /// <summary>One of the user's own route types; anyone else's is ignored.</summary>
    public int? RouteTypeId { get; init; }
    /// <summary>The user's maps to put the route on. Empty or null: their default map.</summary>
    public IReadOnlyCollection<int> MapIds { get; init; }
}

public interface IRouteImportService
{
    /// <summary>
    /// Creates a route from a line read from OpenStreetMap (<see cref="IOsmLineService.ReadSection"/>):
    /// its track, name, ends, line number, operator and colour, with its length measured and its
    /// regions assigned.
    /// </summary>
    /// <exception cref="InvalidOperationException">The line has no track, or the user has no map to put it on.</exception>
    Task<Route> ImportAsync(int userId, OSMLineDTO line, RouteImportOptions options = null, CancellationToken cancellationToken = default);
    /// <summary>Deletes a route of the user's, with the trips on it. Null when there is no such route.</summary>
    Task<Route> DeleteAsync(int userId, int routeId, CancellationToken cancellationToken = default);
    /// <summary>How long the route would be, in km, as an import would measure it. Null when the line has no track.</summary>
    double? MeasureKm(OSMLineDTO line);
}

/// <summary>
/// Turning an OpenStreetMap line into a route, and removing a route again: what the web importer
/// (<c>POST api/importer/addRoute</c>, <c>DELETE api/routes/{id}</c>) and the MCP server both do.
/// </summary>
public class RouteImportService(OVDBDatabaseContext dbContext, IRouteRegionsService routeRegionsService) : IRouteImportService
{
    public async Task<Route> ImportAsync(int userId, OSMLineDTO line, RouteImportOptions options = null, CancellationToken cancellationToken = default)
    {
        if (line?.GeoJson?.Features.SingleOrDefault()?.Geometry is not LineString track)
        {
            throw new InvalidOperationException("The line has no track to import.");
        }
        var lineString = new NetTopologySuite.Geometries.LineString(
            track.Coordinates.Select(c => new NetTopologySuite.Geometries.Coordinate(c.Longitude, c.Latitude)).ToArray());

        var route = new Route
        {
            LineString = lineString,
            Name = line.Name,
            Share = Guid.NewGuid(),
            RouteMaps = [],
            Regions = []
        };
        if (string.IsNullOrWhiteSpace(route.Name))
            route.Name = "Name";

        if (!string.IsNullOrWhiteSpace(line.Description))
        {
            route.Description = line.Description;
        }
        if (!string.IsNullOrWhiteSpace(line.Colour))
        {
            route.OverrideColour = line.Colour;
        }
        if (!string.IsNullOrWhiteSpace(line.Operator))
        {
            route.OperatingCompany = line.Operator;
        }
        if (!string.IsNullOrWhiteSpace(line.Ref))
        {
            route.LineNumber = line.Ref;
        }
        if (!string.IsNullOrWhiteSpace(line.From))
        {
            route.From = line.From;
        }
        if (!string.IsNullOrWhiteSpace(line.To))
        {
            route.To = line.To;
        }

        var maps = await dbContext.Maps.Where(m => m.UserId == userId).ToListAsync(cancellationToken);
        var chosen = options?.MapIds is { Count: > 0 } wanted
            ? maps.Where(m => wanted.Contains(m.MapId)).ToList()
            : [maps.FirstOrDefault(m => m.Default == true) ?? maps.FirstOrDefault()];
        if (chosen.Count == 0 || chosen[0] == null)
        {
            throw new InvalidOperationException("There is no map of this user to put the route on.");
        }
        foreach (var map in chosen)
        {
            route.RouteMaps.Add(new RouteMap { MapId = map.MapId });
        }

        // Route types belong to a user; someone else's type id is ignored, as when editing a route.
        if (options?.RouteTypeId is { } typeId && await dbContext.RouteTypes.AnyAsync(t => t.TypeId == typeId && t.UserId == userId, cancellationToken))
        {
            route.RouteTypeId = typeId;
        }

        DistanceCalculationHelper.ComputeDistance(route);
        await routeRegionsService.AssignRegionsToRouteAsync(route);

        dbContext.Routes.Add(route);
        await dbContext.SaveChangesAsync(cancellationToken);
        return route;
    }

    public double? MeasureKm(OSMLineDTO line)
    {
        if (line?.GeoJson?.Features.FirstOrDefault()?.Geometry is not LineString track || track.Coordinates.Count < 2)
        {
            return null;
        }
        var measured = new Route
        {
            LineString = new NetTopologySuite.Geometries.LineString(
                track.Coordinates.Select(c => new NetTopologySuite.Geometries.Coordinate(c.Longitude, c.Latitude)).ToArray())
        };
        DistanceCalculationHelper.ComputeDistance(measured);
        return measured.CalculatedDistance;
    }

    public async Task<Route> DeleteAsync(int userId, int routeId, CancellationToken cancellationToken = default)
    {
        var route = await dbContext.Routes
            .Where(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .SingleOrDefaultAsync(r => r.RouteId == routeId, cancellationToken);
        if (route == null)
        {
            return null;
        }
        var routeMaps = await dbContext.RoutesMaps.Where(rm => rm.RouteId == routeId).ToListAsync(cancellationToken);
        dbContext.RoutesMaps.RemoveRange(routeMaps);

        dbContext.Routes.Remove(route);
        await dbContext.SaveChangesAsync(cancellationToken);
        return route;
    }
}
