#nullable disable
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using OV_DB.Mcp;
using OV_DB.Mcp.Tools;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Models;
using Route = OVDB_database.Models.Route;

namespace OV_DB.Tests;

/// <summary>
/// A small, real-shaped travel history for the MCP tests: two users, a cross-border route with an
/// override distance, a tram trip that sits on two maps, and stations with every kind of evidence.
/// </summary>
internal static class McpTestData
{
    public const int Me = 1;
    public const int Someone = 2;

    public const int MainMap = 1;
    public const int TramMap = 2;
    public const int TheirMap = 3;

    public const int Train = 1;
    public const int Tram = 2;

    public const int Netherlands = 1;
    public const int Gelderland = 2;
    public const int Germany = 3;
    public const int NorthRhineWestphalia = 4;

    public const int Arnhem = 1;
    public const int Zutphen = 2;
    public const int Winterswijk = 3;
    public const int Dieren = 6;
    public const int Lichtenvoorde = 10;
    public const int Hengelo = 8;

    public const int UtrechtArnhem = 1;
    public const int ArnhemZutphen = 2;
    public const int ZutphenWinterswijk = 3;
    public const int ArnhemOberhausen = 4;
    public const int UtrechtTram = 5;
    public const int TheirRoute = 9;

    public static ClaimsPrincipal As(int userId) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"));

    public static OVDBDatabaseContext NewContext(string name = null) =>
        new(new DbContextOptionsBuilder<OVDBDatabaseContext>()
            .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString())
            .Options);

    public static async Task<OVDBDatabaseContext> SeedAsync(string name = null)
    {
        var context = NewContext(name);
        await SeedAsync(context);
        return context;
    }

    public static async Task SeedAsync(OVDBDatabaseContext context)
    {
        context.Users.Add(new User { Id = Me, Email = "me@example.test", Password = "x", Guid = Guid.NewGuid(), IsAdmin = true });
        context.Users.Add(new User { Id = Someone, Email = "someone@example.test", Password = "x", Guid = Guid.NewGuid() });

        context.Maps.Add(new Map { MapId = MainMap, UserId = Me, Name = "Kaart", MapGuid = Guid.NewGuid(), Default = true });
        context.Maps.Add(new Map { MapId = TramMap, UserId = Me, Name = "Trams", MapGuid = Guid.NewGuid(), OrderNr = 1 });
        context.Maps.Add(new Map { MapId = TheirMap, UserId = Someone, Name = "Theirs", MapGuid = Guid.NewGuid() });

        context.RouteTypes.Add(new RouteType { TypeId = Train, Name = "Train", NameNL = "Trein", Colour = "#FFCC00", UserId = Me, IsTrain = true });
        context.RouteTypes.Add(new RouteType { TypeId = Tram, Name = "Tram", NameNL = "Tram", Colour = "#CC0000", UserId = Me, OrderNr = 1 });

        var netherlands = Region(Netherlands, "Netherlands", "Nederland", null, "🇳🇱");
        var gelderland = Region(Gelderland, "Gelderland", "Gelderland", Netherlands, null);
        var germany = Region(Germany, "Germany", "Duitsland", null, "🇩🇪");
        var nrw = Region(NorthRhineWestphalia, "North Rhine-Westphalia", "Noordrijn-Westfalen", Germany, null);
        context.Regions.AddRange(netherlands, gelderland, germany, nrw);

        var ns = new Operator { Id = 1, Names = ["NS", "Nederlandse Spoorwegen"] };
        var arriva = new Operator { Id = 2, Names = ["Arriva"] };
        var db = new Operator { Id = 3, Names = ["DB", "Deutsche Bahn"] };
        context.Operators.AddRange(ns, arriva, db);

        context.Stations.AddRange(
            Station(Arnhem, "Arnhem Centraal", 51.985, 5.899, netherlands, gelderland),
            Station(Zutphen, "Zutphen", 52.145, 6.194, netherlands, gelderland),
            Station(Winterswijk, "Winterswijk", 51.968, 6.716, netherlands, gelderland),
            Station(Dieren, "Dieren", 52.045, 6.103, netherlands, gelderland),
            Station(Lichtenvoorde, "Lichtenvoorde-Groenlo", 51.99, 6.57, netherlands, gelderland),
            Station(Hengelo, "Hengelo", 52.262, 6.794, netherlands),
            Station(9, "Hengelo Oost", 52.268, 6.816, netherlands),
            Station(7, "Oberhausen Hbf", 51.474, 6.852, germany, nrw),
            Station(5, "Utrecht Centraal", 52.089, 5.110, netherlands));

        context.Routes.AddRange(
            Line(UtrechtArnhem, "Utrecht – Arnhem", "Utrecht Centraal", "Arnhem Centraal", "IC 3100", Train, 57.2, null,
                [ns], [netherlands, gelderland], (5.110, 52.089), (5.899, 51.985)),
            Line(ArnhemZutphen, "Arnhem – Zutphen", "Arnhem Centraal", "Zutphen", "RE 7500", Train, 30.1, null,
                [ns], [netherlands, gelderland], (5.899, 51.985), (6.103, 52.045), (6.194, 52.145)),
            Line(ZutphenWinterswijk, "Zutphen – Winterswijk", "Zutphen", "Winterswijk", "RS 31", Train, 43.7, null,
                [arriva], [netherlands, gelderland], (6.194, 52.145), (6.57, 51.99), (6.716, 51.968)),
            // Crosses the border, has two operators, and its measured length was corrected by hand.
            Line(ArnhemOberhausen, "Arnhem – Oberhausen", "Arnhem Centraal", "Oberhausen Hbf", "ICE 121", Train, 92.0, 95.5,
                [ns, db], [netherlands, gelderland, germany, nrw], (5.899, 51.985), (6.247, 51.835), (6.852, 51.474)),
            Line(UtrechtTram, "Utrecht tram 22", "Utrecht Centraal", "P+R Science Park", "22", Tram, 8.0, null,
                [], [netherlands], (5.110, 52.089), (5.17, 52.085)),
            Line(TheirRoute, "Someone else's line", "Arnhem Centraal", "Zutphen", "RE 7500", null, 30.1, null,
                [ns], [netherlands], (5.899, 51.985), (6.194, 52.145)));

        long routeMapId = 1;
        foreach (var routeId in new[] { UtrechtArnhem, ArnhemZutphen, ZutphenWinterswijk, ArnhemOberhausen, UtrechtTram })
        {
            context.RoutesMaps.Add(new RouteMap { RouteMapId = routeMapId++, RouteId = routeId, MapId = MainMap });
        }
        context.RoutesMaps.Add(new RouteMap { RouteMapId = routeMapId++, RouteId = UtrechtTram, MapId = TramMap });
        context.RoutesMaps.Add(new RouteMap { RouteMapId = routeMapId, RouteId = TheirRoute, MapId = TheirMap });

        context.RouteInstances.AddRange(
            Trip(1, UtrechtArnhem, "2025-05-03", "09:02", "09:38", "09:00", "09:35", 0.6),
            Trip(2, UtrechtArnhem, "2024-03-10"),
            Trip(3, ArnhemZutphen, "2025-05-03", "09:51", "10:20", "09:51", "10:19", 0.4833, traewellingStatus: 111),
            Trip(4, ZutphenWinterswijk, "2025-05-03", "10:31", "11:15", duration: 0.7333),
            Trip(5, ZutphenWinterswijk, "2023-08-12"),
            Trip(6, ArnhemOberhausen, "2025-06-14", "08:00", "09:10", "08:00", "09:00", 1.1667, traewellingStatus: 222),
            Trip(7, UtrechtTram, "2025-05-04", "14:02", "14:20", duration: 0.3),
            Trip(8, UtrechtTram, "2025-05-04", "17:40", "17:58", duration: 0.3),
            Trip(90, TheirRoute, "2025-05-03", "12:00", "12:30", duration: 0.5));
        // The second tram trip is also put on the tram map directly, on top of its route being there.
        context.Set<RouteInstanceMap>().Add(new RouteInstanceMap { RouteMapId = 1, RouteInstanceId = 8, MapId = TramMap });

        context.RouteInstanceProperties.AddRange(
            new RouteInstanceProperty { RouteInstancePropertyId = 1, RouteInstanceId = 1, Key = "Materieel", Value = "VIRM" },
            new RouteInstanceProperty { RouteInstancePropertyId = 2, RouteInstanceId = 3, Key = "Materieel", Value = "SNG" },
            new RouteInstanceProperty { RouteInstancePropertyId = 3, RouteInstanceId = 1, Key = "Raamplaats", Bool = true },
            new RouteInstanceProperty { RouteInstancePropertyId = 4, RouteInstanceId = 6, Key = "Raamplaats", Bool = true });

        // Written straight to the table: these tests read visits, and the service that normally
        // creates them (StationVisitService) is not what is under test.
        context.StationVisits.AddRange(
            Visit(1, Arnhem, Me, stopped: "2024-03-10", gotOnOff: "2024-03-10", stoppedTrip: 2, gotOnOffTrip: 2),
            Visit(2, Zutphen, Me, stopped: "2025-05-03", gotOnOff: "2025-05-03", stoppedTrip: 3, gotOnOffTrip: 3),
            Visit(3, Dieren, Me, stopped: "2025-05-03", stoppedTrip: 3),
            Visit(4, Winterswijk, Me, stopped: "2023-08-12", gotOnOff: "2023-08-12", stoppedTrip: 5, gotOnOffTrip: 5),
            Visit(5, 5, Me),
            Visit(6, Lichtenvoorde, Someone, stopped: "2025-05-03", gotOnOff: "2025-05-03"));

        await context.SaveChangesAsync();
    }

    public static McpLookups Lookups(OVDBDatabaseContext context) =>
        new(context, Options.Create(new McpOptions { PublicUrl = "https://ovdb.example" }));

    /// <summary>The real matcher over the in-memory data, with its route index already built.</summary>
    public static async Task<StationTripMatcher> MatcherAsync(OVDBDatabaseContext context)
    {
        var matcher = new StationTripMatcher(context, new MatcherIndexCache());
        await matcher.WarmRouteIndexAsync();
        return matcher;
    }

    public static async Task<TripQueryService> TripsAsync(OVDBDatabaseContext context) =>
        new(context, await MatcherAsync(context), new MatcherWarmupQueue());

    public static async Task<TripTools> TripToolsAsync(OVDBDatabaseContext context) =>
        new(await TripsAsync(context), Lookups(context));

    public static async Task<StationFacts> StationFactsAsync(OVDBDatabaseContext context) =>
        new(context, await MatcherAsync(context), new MatcherWarmupQueue(), Lookups(context));

    public static async Task<StationTools> StationToolsAsync(OVDBDatabaseContext context) =>
        new(context, await StationFactsAsync(context), Lookups(context));

    public static async Task<OverviewTools> OverviewToolsAsync(OVDBDatabaseContext context) =>
        new(context, await TripsAsync(context), await MatcherAsync(context), Lookups(context));

    private static Region Region(int id, string name, string nameNL, int? parent, string flag) => new()
    {
        Id = id,
        Name = name,
        NameNL = nameNL,
        OriginalName = name,
        ParentRegionId = parent,
        FlagEmoji = flag,
        // Never read by the MCP tools; present only because the column is required.
        Geometry = new MultiPolygon([])
    };

    private static Station Station(int id, string name, double lat, double lon, params Region[] regions) => new()
    {
        Id = id,
        OsmId = 1000 + id,
        Name = name,
        Lattitude = lat,
        Longitude = lon,
        Regions = regions.ToList()
    };

    private static Route Line(int id, string name, string from, string to, string lineNumber, int? type, double km, double? overrideKm,
        Operator[] operators, Region[] regions, params (double Lon, double Lat)[] points) => new()
    {
        RouteId = id,
        Name = name,
        NameNL = name,
        From = from,
        To = to,
        LineNumber = lineNumber,
        OperatingCompany = operators.FirstOrDefault()?.Names[0],
        RouteTypeId = type,
        CalculatedDistance = km,
        OverrideDistance = overrideKm,
        LineString = new LineString(points.Select(p => new Coordinate(p.Lon, p.Lat)).ToArray()),
        Share = Guid.NewGuid(),
        Operators = operators.ToList(),
        Regions = regions.ToList()
    };

    private static RouteInstance Trip(int id, int routeId, string date, string start = null, string end = null,
        string scheduledStart = null, string scheduledEnd = null, double? duration = null, int? traewellingStatus = null)
    {
        var day = Day(date);
        DateTime? At(string time) => time == null ? null : day + TimeSpan.Parse(time, System.Globalization.CultureInfo.InvariantCulture);
        return new RouteInstance
        {
            RouteInstanceId = id,
            RouteId = routeId,
            Date = day,
            StartTime = At(start),
            EndTime = At(end),
            ScheduledStartTime = At(scheduledStart),
            ScheduledEndTime = At(scheduledEnd),
            DurationHours = duration,
            TrawellingStatusId = traewellingStatus
        };
    }

    private static StationVisit Visit(long id, int stationId, int userId, string stopped = null, string gotOnOff = null,
        int? stoppedTrip = null, int? gotOnOffTrip = null)
    {
        return new StationVisit
        {
            Id = id,
            StationId = stationId,
            UserId = userId,
            FirstStoppedDate = stopped == null ? null : Day(stopped),
            FirstEntryExitDate = gotOnOff == null ? null : Day(gotOnOff),
            FirstStoppedRouteInstanceId = stoppedTrip,
            FirstEntryExitRouteInstanceId = gotOnOffTrip
        };
    }

    private static DateTime Day(string date) => DateTime.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
