using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using OV_DB.Services;
using OVDB_database.Models;
using static OV_DB.Tests.McpTestData;

namespace OV_DB.Tests;

/// <summary>How much of a route lies in each of its regions, measured when the regions are assigned.</summary>
public class RouteRegionSharesTests
{
    private static Polygon Square(double west, double south, double east, double north) =>
        new(new LinearRing([new(west, south), new(east, south), new(east, north), new(west, north), new(west, south)]));

    [Fact]
    public async Task ARouteAcrossABorderIsSplitByLength_AndOneInsideIsWhollyThere()
    {
        using var context = NewContext();
        // Two countries side by side, the border at longitude 6; a province in the western one.
        context.Regions.AddRange(
            new Region { Id = 1, Name = "West", OriginalName = "West", Geometry = new MultiPolygon([Square(4, 50, 6, 53)]) },
            new Region { Id = 2, Name = "East", OriginalName = "East", Geometry = new MultiPolygon([Square(6, 50, 8, 53)]) },
            new Region { Id = 3, Name = "Province", OriginalName = "Province", ParentRegionId = 1, Geometry = new MultiPolygon([Square(4, 50, 6, 53)]) });
        var across = new Route { RouteId = 10, Name = "Across", Share = Guid.NewGuid(), LineString = new LineString([new(5.0, 51.5), new(7.0, 51.5), new(7.5, 51.5)]), Regions = [] };
        var inside = new Route { RouteId = 11, Name = "Inside", Share = Guid.NewGuid(), LineString = new LineString([new(4.5, 51.0), new(5.5, 52.0)]), Regions = [] };
        context.Routes.AddRange(across, inside);
        await context.SaveChangesAsync();
        var service = new RouteRegionsService(context, NullLogger<RouteRegionsService>.Instance);

        await service.AssignRegionsToRouteAsync(across);
        await service.AssignRegionsToRouteAsync(inside);
        await context.SaveChangesAsync();
        // Measuring again replaces, it does not add.
        await service.MeasureSharesAsync(across);
        await context.SaveChangesAsync();

        var shares = await context.RouteRegionShares.AsNoTracking().ToListAsync();
        double Of(int route, int region) => shares.Single(s => s.RouteId == route && s.RegionId == region).Fraction;
        Assert.Equal(1.0 / 2.5, Of(10, 1), 3);
        Assert.Equal(1.5 / 2.5, Of(10, 2), 3);
        Assert.Equal(1.0 / 2.5, Of(10, 3), 3);
        Assert.Equal(1.0, Of(11, 1));
        Assert.Equal(1.0, Of(11, 3));
        Assert.Equal(5, shares.Count);
    }

    [Fact]
    public async Task ALineFromAnotherGeometryFactoryIsMeasuredToo()
    {
        // Imported files are read by a library that sets up its own; mixing the two throws.
        var other = new NetTopologySuite.NtsGeometryServices(GeometryOverlay.NG).CreateGeometryFactory(4326);
        var legacy = new NetTopologySuite.NtsGeometryServices(GeometryOverlay.Legacy).CreateGeometryFactory(4326);
        using var context = NewContext();
        context.Regions.Add(new Region { Id = 1, Name = "West", OriginalName = "West", Geometry = (MultiPolygon)other.CreateGeometry(new MultiPolygon([Square(4, 50, 6, 53)])) });
        var across = new Route { RouteId = 10, Name = "Across", Share = Guid.NewGuid(), LineString = legacy.CreateLineString([new(5.0, 51.5), new(7.0, 51.5)]), Regions = [] };
        context.Routes.Add(across);
        await context.SaveChangesAsync();

        await new RouteRegionsService(context, NullLogger<RouteRegionsService>.Instance).AssignRegionsToRouteAsync(across);
        await context.SaveChangesAsync();

        Assert.Equal(0.5, (await context.RouteRegionShares.SingleAsync()).Fraction, 3);
    }
}
