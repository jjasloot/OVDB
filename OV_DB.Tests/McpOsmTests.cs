#nullable disable
using GeoJSON.Net.Geometry;
using Microsoft.AspNetCore.Mvc;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Moq;
using OV_DB.Controllers;
using OV_DB.Enum;
using OV_DB.Mcp;
using OV_DB.Mcp.Rendering;
using OV_DB.Mcp.Tools;
using OV_DB.Models;
using OV_DB.Services;
using OVDB_database.Database;
using static OV_DB.Tests.McpTestData;
using static OV_DB.Tests.OsmTestData;

namespace OV_DB.Tests;

/// <summary>
/// Finding and reading lines in OpenStreetMap: the queries sent, what a relation is parsed into,
/// what is remembered, and the budget a limited caller gets.
/// </summary>
public class OsmLineServiceTests
{
    [Fact]
    public void ASearchAsksForRoutesWithExactlyWhatWasGiven()
    {
        var query = OsmLineService.BuildSearchQuery(new OsmLineSearch
        {
            Reference = " RE19 ",
            Network = "VRR",
            Operator = "Abellio",
            RouteType = OSMRouteType.train
        });

        Assert.Equal(
            """[out:json][timeout:60];relation["route"~"^(train|light_rail)$"]["ref"="RE19"]["network"~"VRR",i]["operator"~"Abellio",i];out body center;node(r);out tags;""",
            query);
    }

    [Fact]
    public void ASearchAtAStationLooksForStopsAndPlatformsAroundIt()
    {
        var query = OsmLineService.BuildSearchQuery(new OsmLineSearch { Near = (52.145, 6.194) });

        Assert.Contains("""node(around:500,52.145,6.194)["public_transport"~"^(stop_position|platform)$"]""", query);
        Assert.Contains("""way(around:500,52.145,6.194)["public_transport"~"^(stop_position|platform)$"]""", query);
        // Any route, as long as one of those is a member of it.
        Assert.Contains("""(relation(bn.near)["route"];relation(bw.near)["route"];);out body center;""", query);
    }

    [Theory]
    [InlineData(OSMRouteType.bus, "^(bus|trolleybus)$")]
    [InlineData(OSMRouteType.tram, "^(tram|light_rail)$")]
    public void ABusSearchAlsoFindsTrolleybuses_AndATramSearchLightRail(OSMRouteType type, string routes)
    {
        var query = OsmLineService.BuildSearchQuery(new OsmLineSearch { Reference = "7", RouteType = type });

        Assert.Contains($"[\"route\"~\"{routes}\"]", query);
    }

    [Fact]
    public void ALinesStopCountIsItsStopsOrItsPlatforms_WhicheverItHasMore()
    {
        var next = 0L;
        Member M(string role) => new() { Type = TypeEnum.Node, Ref = ++next, Role = role };
        // A bus line with a platform at every stop and a stop position at only a few.
        var bus = Enumerable.Range(0, 6).Select(_ => M("stop")).Concat(Enumerable.Range(0, 42).Select(_ => M("platform"))).Concat([M("")]).ToList();
        var train = Enumerable.Range(0, 11).Select(_ => M("stop")).Concat(Enumerable.Range(0, 11).Select(_ => M("platform"))).ToList();

        Assert.Equal(42, OsmLineService.StopCount(bus));
        Assert.Equal(11, OsmLineService.StopCount(train));
    }

    [Fact]
    public void AStationsStopPositionsCountOnce()
    {
        // TER 11 lists a stop position per track at the big stations: 43 members, 16 stations.
        var members = new List<Member>();
        var names = new Dictionary<long, string>();
        for (var i = 1; i <= 6; i++)
        {
            members.Add(new() { Type = TypeEnum.Node, Ref = i, Role = "stop" });
            names[i] = "Lyon Part-Dieu";
        }
        members.Add(new() { Type = TypeEnum.Node, Ref = 7, Role = "stop" });
        names[7] = "Lozanne";
        members.Add(new() { Type = TypeEnum.Node, Ref = 8, Role = "stop" }); // no name: counts by itself
        members.Add(new() { Type = TypeEnum.Way, Ref = 9, Role = "platform" });

        Assert.Equal(3, OsmLineService.StopCount(members, names));
        Assert.Equal(8, OsmLineService.StopCount(members));
    }

    [Fact]
    public void ATrainSearchAlsoFindsLightRail_WhereSBahnsAreMappedSo()
    {
        var query = OsmLineService.BuildSearchQuery(new OsmLineSearch { Near = (52.549, 13.388), RouteType = OSMRouteType.train });

        Assert.Contains("[\"route\"~\"^(train|light_rail)$\"]", query);
        Assert.EndsWith("out body center;node(r);out tags;", query);
    }

    [Fact]
    public void AStopListedAgainIsLeftOut_ButACircleKeepsItsEnd()
    {
        static OsmStop Stop(long id, string name) => new() { Id = id, Name = name, FriendlyName = name };
        static StationCandidate Station(int id, string name) => new(id, name, VisitEvidence.Stopover, 10);
        // TER 11: its stops, then the same node again, then the platforms of the big stations.
        var stops = new[] { Stop(1, "Lyon Perrache"), Stop(2, "Chamelet"), Stop(2, "Chamelet"), Stop(3, "Nevers"),
            Stop(4, "Lyon Perrache"), Stop(5, "Lyon Perrache"), Stop(6, "Nevers"), Stop(7, "Lozanne") };
        StationCandidate?[] stations = [Station(10, "Lyon-Perrache"), Station(20, "Chamelet"), null, Station(30, "Nevers"),
            null, null, Station(30, "Nevers"), Station(40, "Lozanne")];
        var circle = new[] { Stop(1, "A"), Stop(2, "B"), Stop(3, "A") };
        StationCandidate?[] circleStations = [Station(10, "A"), Station(20, "B"), Station(10, "A")];
        var bus = new[] { Stop(1, "Kerkplein"), Stop(2, "Markt"), Stop(3, "Kerkplein") };

        var (kept, _) = OsmLineReader.Distinct(stops, stations);

        Assert.Equal([1L, 2, 3, 7], kept.Select(s => s.Id));
        Assert.Equal([1L, 2, 3], OsmLineReader.Distinct(circle, circleStations).Stops.Select(s => s.Id));
        // Bus stops are no stations: a loop back to the first stop stays.
        Assert.Equal([1L, 2, 3], OsmLineReader.Distinct(bus, new StationCandidate?[3]).Stops.Select(s => s.Id));
    }

    [Fact]
    public void ACircleClosedOnItsFirstNodeKeepsItsEnd_AndAStopsOtherPlatformIsLeftOut()
    {
        static OsmStop Stop(long id, string name) => new() { Id = id, Name = name, FriendlyName = name };
        static StationCandidate Station(int id, string name) => new(id, name, VisitEvidence.Stopover, 10);
        // Berlin's S41 ends on the very node it starts from.
        var ring = new[] { Stop(1, "Gesundbrunnen"), Stop(2, "Schönhauser Allee"), Stop(1, "Gesundbrunnen") };
        StationCandidate?[] ringStations = [Station(10, "Berlin Gesundbrunnen"), Station(20, "Schönhauser Allee"), Station(10, "Berlin Gesundbrunnen")];
        // A tram stop mapped once per direction, one after the other.
        var tram = new[] { Stop(1, "Karlovo náměstí"), Stop(2, "Palackého náměstí"), Stop(3, "Palackého náměstí"), Stop(4, "Výtoň") };

        Assert.Equal([1L, 2, 1], OsmLineReader.Distinct(ring, ringStations).Stops.Select(s => s.Id));
        Assert.Equal([1L, 2, 4], OsmLineReader.Distinct(tram, new StationCandidate?[4]).Stops.Select(s => s.Id));
    }

    [Fact]
    public void WhatWasTypedCannotChangeTheQuery()
    {
        var query = OsmLineService.BuildSearchQuery(new OsmLineSearch { Reference = "1\"];node[\"x", Network = "U.OV (west)" });

        // The quote is escaped, so it stays inside the value; the dot and brackets match themselves.
        Assert.Contains("""["ref"="1\"];node[\"x"]""", query);
        Assert.Contains("""["network"~"U\\.OV \\(west\\)",i]""", query);
    }

    [Fact]
    public void ASearchInThePastAsksForTheMapAsItWas()
    {
        var query = OsmLineService.BuildSearchQuery(new OsmLineSearch { Reference = "RE19", Date = new DateTime(2020, 5, 1, 12, 0, 0, DateTimeKind.Utc) });

        // The form OverpassService recognises as needing an endpoint with history.
        Assert.StartsWith("""[out:json][timeout:60][date:"2020-05-01T12:00:00.0000000Z"];""", query);
    }

    [Fact]
    public async Task ARelationsStopsComeInOrder_OnePerStation_WithTheTownWhereTheNameLacksIt()
    {
        var service = Service(Overpass());

        var relation = (await service.GetRelationAsync(Relation, null)).Value;

        // Zutphen has a stop position and a platform in the relation: one stop to a traveller.
        Assert.Equal(
            [DierenStop, ZutphenStop, VordenStop, LichtenvoordeStop, WinterswijkStop, HengeloStop],
            relation.Stops.Select(s => s.Id));
        Assert.Equal("Vorden, Station", relation.Stops[2].FriendlyName);
        Assert.Equal("Station", relation.Stops[2].Name);
        Assert.Equal("Zutphen", relation.Stops[1].FriendlyName);
        Assert.Equal("RE 99", relation.Tags["ref"]);
        Assert.Equal(["Dieren", "Zutphen", "Vorden, Station", "Lichtenvoorde-Groenlo", "Winterswijk", "Hengelo"],
            service.ListStops(relation).Select(s => s.Name));
    }

    [Fact]
    public async Task TheTrackIsStitchedInRidingOrder_WhicheverWayItsPiecesWereDrawn()
    {
        var relation = (await Service(Overpass()).GetRelationAsync(Relation, null)).Value;

        // Every other way in the fixture is drawn backwards; the line still runs west to east.
        Assert.Equal(TrackPoints, relation.Line.Count);
        Assert.Equal(6.103, relation.Line[0].Longitude, 6);
        Assert.Equal(6.794, relation.Line[^1].Longitude, 6);
        Assert.Equal(relation.Line.Select(p => p.Longitude).Order(), relation.Line.Select(p => p.Longitude));
    }

    [Fact]
    public async Task ASectionIsCutBetweenItsTwoStops_AndNamedAfterThem()
    {
        var service = Service(Overpass());
        var relation = (await service.GetRelationAsync(Relation, null)).Value;

        var section = service.ReadSection(relation, ZutphenStop, WinterswijkStop);

        Assert.Equal("RE 99: Zutphen => Winterswijk", section.Name);
        Assert.Equal("Zutphen", section.From);
        Assert.Equal("Winterswijk", section.To);
        // The stops on the section only: the line runs on to Hengelo, this ride did not.
        Assert.Equal(["Zutphen", "Station", "Lichtenvoorde-Groenlo", "Winterswijk"], section.Stops.Select(s => s.Name));
        var track = ((LineString)section.GeoJson.Features.Single().Geometry).Coordinates;
        Assert.Equal(6.194, track[0].Longitude, 6);
        Assert.Equal(6.716, track[^1].Longitude, 6);
    }

    [Fact]
    public async Task ASectionAskedForBackwardsIsTheSameSection()
    {
        var service = Service(Overpass());
        var relation = (await service.GetRelationAsync(Relation, null)).Value;

        var section = service.ReadSection(relation, WinterswijkStop, ZutphenStop);

        Assert.Equal("RE 99: Zutphen => Winterswijk", section.Name);
        Assert.Equal(4, section.Stops.Count);
        var track = ((LineString)section.GeoJson.Features.Single().Geometry).Coordinates;
        Assert.Equal(6.194, track[0].Longitude, 6);
        Assert.Equal(6.716, track[^1].Longitude, 6);
    }

    [Fact]
    public async Task WithoutKnownStopsTheWholeLineIsRead()
    {
        var service = Service(Overpass());
        var relation = (await service.GetRelationAsync(Relation, null)).Value;

        var whole = service.ReadSection(relation, 0, 0);

        Assert.Equal("RE 99: Dieren => Hengelo", whole.Name);
        Assert.Equal(6, whole.Stops.Count);
        Assert.Equal(TrackPoints, ((LineString)whole.GeoJson.Features.Single().Geometry).Coordinates.Count);
        Assert.Equal("#00a0e0", whole.Colour);
        Assert.Equal("Arriva", whole.Operator);
    }

    [Fact]
    public async Task ARelationIsFetchedOnce_AndAMissingOneIsRememberedAsMissing()
    {
        var overpass = Overpass();
        var service = Service(overpass);

        await service.GetRelationAsync(Relation, null);
        await service.GetRelationAsync(Relation, null);
        var missing = await service.GetRelationAsync(7, null);
        var missingAgain = await service.GetRelationAsync(7, null);

        Assert.Equal(2, overpass.Queries.Count);
        Assert.Equal(OsmLookupStatus.NotFound, missing.Status);
        Assert.Equal(OsmLookupStatus.NotFound, missingAgain.Status);
    }

    [Fact]
    public async Task WhenOpenStreetMapCannotBeReached_ThatIsNotRemembered()
    {
        var overpass = new FakeOverpass();
        var service = Service(overpass);

        var first = await service.GetRelationAsync(Relation, null);
        overpass.Answer = _ => RelationJson();
        var second = await service.GetRelationAsync(Relation, null);

        Assert.Equal(OsmLookupStatus.Unreachable, first.Status);
        Assert.True(second.IsFound);
        Assert.Null(await Service(new FakeOverpass()).FindLinesAsync("RE19", null, null, null));
    }

    [Fact]
    public async Task TheSeventhUncachedLookupInAMinuteIsRefused_WithHowLongToWait()
    {
        var clock = new ManualClock();
        var overpass = Overpass();
        var service = Service(overpass, clock);

        for (var i = 0; i < OsmLineService.LookupsPerMinute; i++)
        {
            await service.SearchLinesAsync(new OsmLineSearch { Reference = "line " + i }, Me);
            clock.Now += TimeSpan.FromSeconds(5);
        }
        var refused = await Assert.ThrowsAsync<OsmLookupLimitException>(
            () => service.SearchLinesAsync(new OsmLineSearch { Reference = "one more" }, Me));

        // The first lookup was 30 s ago: its place frees up in another 30.
        Assert.Equal(30, refused.RetryAfter.TotalSeconds);
        Assert.Contains("6 per minute", refused.Message);
        Assert.Contains("30 s", refused.Message);
        Assert.Equal(OsmLineService.LookupsPerMinute, overpass.Queries.Count);
    }

    [Fact]
    public async Task ApplyingAnApprovedImportIsNotHeldBackByTheLimit()
    {
        var service = Service(Overpass());
        var reader = new OsmLineReader(service, Mock.Of<IStationTripMatcher>());
        for (var i = 0; i < OsmLineService.LookupsPerMinute; i++)
        {
            await service.SearchLinesAsync(new OsmLineSearch { Reference = "line " + i }, Me);
        }

        var asked = await Assert.ThrowsAsync<McpException>(() => reader.RelationAsync(Relation, null, Me, CancellationToken.None));
        var applied = await reader.RelationAsync(Relation, null, Me, CancellationToken.None, counted: false);

        Assert.Contains("limited to 6 per minute", asked.Message);
        Assert.NotEmpty(applied.Stops);
    }

    [Fact]
    public async Task WhatIsRememberedCostsNothing_AndTheBudgetComesBack()
    {
        var clock = new ManualClock();
        var overpass = Overpass();
        var service = Service(overpass, clock);
        for (var i = 0; i < OsmLineService.LookupsPerMinute; i++)
        {
            await service.SearchLinesAsync(new OsmLineSearch { Reference = "line " + i }, Me);
        }

        // Asked before: answered from memory, however often.
        for (var i = 0; i < 20; i++)
        {
            await service.SearchLinesAsync(new OsmLineSearch { Reference = "line 0" }, Me);
        }
        // Another user has a budget of their own; the web importer (no user) has no limit at all.
        await service.SearchLinesAsync(new OsmLineSearch { Reference = "theirs" }, Someone);
        await service.SearchLinesAsync(new OsmLineSearch { Reference = "the importer's" });
        await Assert.ThrowsAsync<OsmLookupLimitException>(() => service.GetRelationAsync(Relation, null, Me));

        clock.Now += TimeSpan.FromSeconds(61);
        Assert.True((await service.GetRelationAsync(Relation, null, Me)).IsFound);
    }
}

/// <summary>The web importer's endpoints answer as they did before their logic moved into the service.</summary>
public class ImporterControllerTests
{
    private static ImporterController Controller(FakeOverpass overpass) =>
        new(Service(overpass));

    [Fact]
    public async Task FindNeedsAReference_AndSaysSoWhenOpenStreetMapIsDown()
    {
        var down = Controller(new FakeOverpass());

        Assert.IsType<BadRequestResult>(await down.GetLinesAsync(" ", null, null, null));
        Assert.IsType<BadRequestResult>(await down.GetNetworkLinesAsync(null, null));
        Assert.Equal(502, Assert.IsType<ObjectResult>(await down.GetLinesAsync("RE19", null, null, null)).StatusCode);
        Assert.Equal(502, Assert.IsType<ObjectResult>(await down.GetNetworkLinesAsync("VRR", null)).StatusCode);
        Assert.Equal(502, Assert.IsType<ObjectResult>((await down.GetStops(1, null)).Result).StatusCode);
        Assert.Equal(502, Assert.IsType<ObjectResult>(await down.Read(1, 0, 0, null)).StatusCode);
    }

    [Fact]
    public async Task FindSendsTheQueryItAlwaysSent_AndListsTheNearestLineFirst()
    {
        var overpass = Overpass((10, "RE19", "train", "Far", "Away"), (20, "RE19", "train", "Arnhem", "Düsseldorf"));
        var controller = Controller(overpass);

        var result = Assert.IsType<OkObjectResult>(await controller.GetLinesAsync("RE19", OSMRouteType.train, "VRR", null));

        Assert.Equal(
            "<osm-script output=\"json\" timeout=\"60\"><query type=\"relation\"><has-kv k=\"ref\" v=\"RE19\"/><has-kv k=\"route\" v=\"train\"/>" +
            "<has-kv k=\"network\" modv=\"\" regv=\"VRR\"/></query><print mode=\"tags\" geometry=\"center\" order=\"quadtile\"/></osm-script>",
            Assert.Single(overpass.Queries));
        var lines = Assert.IsType<List<OSMLineDTO>>(result.Value);
        // Nearest the middle of the Netherlands first.
        Assert.Equal([20L, 10L], lines.Select(l => l.Id));
        Assert.Equal("Arnhem", lines[0].From);
        Assert.Equal("Arriva", lines[0].Operator);
    }

    [Fact]
    public async Task ANetworksLinesAreListedByName()
    {
        var overpass = Overpass((1, "9", "bus", "Zutphen", "Vorden"), (2, "1", "bus", "Arnhem", "Velp"));
        var controller = Controller(overpass);

        var result = Assert.IsType<OkObjectResult>(await controller.GetNetworkLinesAsync("Achterhoek", null));

        Assert.Contains("<has-kv k=\"network\" modv=\"\" regv=\"Achterhoek\"/><has-kv k=\"route\"/>", Assert.Single(overpass.Queries));
        Assert.Equal(["1: Arnhem => Velp", "9: Zutphen => Vorden"], Assert.IsType<List<OSMLineDTO>>(result.Value).Select(l => l.Name));
    }

    [Fact]
    public async Task StopsAndSectionOfARelation_And404ForOneThatDoesNotExist()
    {
        var controller = Controller(Overpass());

        var stops = Assert.IsType<List<OSMLineStop>>(Assert.IsType<OkObjectResult>((await controller.GetStops((int)Relation, null)).Result).Value);
        var section = Assert.IsType<OSMLineDTO>(Assert.IsType<OkObjectResult>(await controller.Read((int)Relation, ZutphenStop, WinterswijkStop, null)).Value);

        Assert.Equal(6, stops.Count);
        Assert.Equal(ZutphenStop, stops[1].Id);
        Assert.Equal("RE 99: Zutphen => Winterswijk", section.Name);
        Assert.IsType<NotFoundResult>((await controller.GetStops(7, null)).Result);
        Assert.IsType<NotFoundResult>(await controller.Read(7, 0, 0, null));
    }
}

/// <summary>
/// The OSM tools: a line the user has not ridden, held against what OVDB knows of them — per
/// station, as separate facts, and never as "you have ridden this stretch".
/// </summary>
public class McpOsmToolsTests
{
    private static Task<(OsmTools Tools, FakeOverpass Overpass, ManualClock Clock)> SetUpAsync(params (long Id, string Ref, string Route, string From, string To)[] found) =>
        SetUpAsync(Overpass(found));

    private static async Task<(OsmTools Tools, FakeOverpass Overpass, ManualClock Clock)> SetUpAsync(FakeOverpass overpass)
    {
        var context = await SeedAsync();
        var matcher = await MatcherAsync(context);
        var clock = new ManualClock();
        var service = Service(overpass, clock);
        var lookups = Lookups(context);
        var tools = new OsmTools(context, service, new OsmLineReader(service, matcher),
            new StationFacts(context, matcher, new MatcherWarmupQueue(), lookups), lookups, matcher);
        return (tools, overpass, clock);
    }

    [Fact]
    public async Task MatchingKeepsEachStopsOwnAnswer()
    {
        var context = await SeedAsync();
        var matcher = await MatcherAsync(context);

        var stations = await matcher.MatchEachStopAsync(
        [
            new StopPoint("Zutphen", 52.145, 6.194),
            new StopPoint("Nowhere", 40.0, 3.0),
            new StopPoint("Winterswijk", 51.968, 6.716),
            new StopPoint("Zutphen again", 52.1451, 6.194)
        ]);

        // One answer per stop, in order, with the gaps kept: the combined list has neither.
        Assert.Equal([Zutphen, null, Winterswijk, Zutphen], stations.Select(s => s?.StationId));
        Assert.Equal([Zutphen, Winterswijk], (await matcher.MatchStopsAsync(
        [
            new StopPoint("Zutphen", 52.145, 6.194), new StopPoint("Nowhere", 40.0, 3.0),
            new StopPoint("Winterswijk", 51.968, 6.716), new StopPoint("Zutphen again", 52.1451, 6.194)
        ])).Select(s => s.StationId));
    }

    [Fact]
    public async Task FindingLinesNeedsSomethingToLookFor()
    {
        var (tools, overpass, _) = await SetUpAsync();

        var nothing = await Assert.ThrowsAsync<McpException>(() => tools.FindLines(As(Me), @operator: "Arriva", route_type: "train"));
        var type = await Assert.ThrowsAsync<McpException>(() => tools.FindLines(As(Me), @ref: "1", route_type: "zeppelin"));
        var station = await Assert.ThrowsAsync<McpException>(() => tools.FindLines(As(Me), station_id: 424242));
        var future = await Assert.ThrowsAsync<McpException>(() => tools.FindLines(As(Me), @ref: "1", date: "2999-01-01"));

        Assert.Contains("ref, network or station_id", nothing.Message);
        Assert.Contains("train, light_rail", type.Message);
        Assert.Contains("resolve", station.Message);
        Assert.Contains("future", future.Message);
        // None of these was worth a lookup.
        Assert.Empty(overpass.Queries);
    }

    [Fact]
    public async Task LinesBetweenTheSameEndsAreSaidToBe()
    {
        var (tools, _, _) = await SetUpAsync(OverpassWithStops(
            (1, "8100", "train", "Zutphen", "Winterswijk", 5), (2, "8200", "train", "Zutphen", "Winterswijk", 5),
            (3, "8300", "train", "Winterswijk", "Zutphen", 5), (4, "RS 31", "train", "Zutphen", "Lichtenvoorde", 5),
            // The stopping service on the same ends as the express: not the same stops.
            (5, "L-28", "train", "Zutphen", "Winterswijk", 13)));

        var result = await tools.FindLines(As(Me), station_id: Zutphen);

        Assert.Equal(["8200"], result.Lines.Single(l => l.Ref == "8100").SameEndsAs);
        Assert.Equal(["8100"], result.Lines.Single(l => l.Ref == "8200").SameEndsAs);
        // The other way round is another calling order; a different end is another line.
        Assert.Null(result.Lines.Single(l => l.Ref == "8300").SameEndsAs);
        Assert.Null(result.Lines.Single(l => l.Ref == "RS 31").SameEndsAs);
        Assert.Null(result.Lines.Single(l => l.Ref == "L-28").SameEndsAs);
        Assert.Equal((5, 13), (result.Lines.Single(l => l.Ref == "8100").Stops, result.Lines.Single(l => l.Ref == "L-28").Stops));
    }

    [Fact]
    public async Task AnOperatorIsSearchedByEveryNameOvdbHasForIt()
    {
        var (tools, overpass, _) = await SetUpAsync((2, "RS 31", "train", "Zutphen", "Winterswijk"));

        var known = await tools.FindLines(As(Me), station_id: Zutphen, @operator: "ns");
        var unknown = await tools.FindLines(As(Me), station_id: Zutphen, @operator: "Keolis");

        // OVDB's NS is also "Nederlandse Spoorwegen", which is how OpenStreetMap writes it.
        Assert.Contains("Nederlandse Spoorwegen", overpass.Queries[0]);
        Assert.Equal("ns or Nederlandse Spoorwegen", known.Searched["operator"]);
        Assert.Equal("Keolis", unknown.Searched["operator"]);
    }

    [Fact]
    public async Task StopsInARowAtOneStationAreOneCall_AndAStreetStopNeedsToBeRightThere()
    {
        var context = await SeedAsync();
        var matcher = await MatcherAsync(context);

        // Two platforms of Zutphen in a row; later the line comes back (a loop): that call stays.
        var stations = await matcher.MatchEachStopAsync(
        [
            new StopPoint("Zutphen, perron 1", 52.1452, 6.1941),
            new StopPoint("Zutphen", 52.145, 6.194),
            new StopPoint("Winterswijk", 51.968, 6.716),
            new StopPoint("Zutphen, perron 3", 52.1452, 6.1939)
        ]);
        // A stop 200 m from Zutphen under another name: a station for a train, not for a tram.
        StopPoint[] nearby = [new StopPoint("Zutphen, Stationsplein", 52.1468, 6.194)];
        var asTrain = await matcher.MatchEachStopAsync(nearby);
        var asTram = await matcher.MatchEachStopAsync(nearby, default, OsmLineReader.StreetStopMetres);

        Assert.Equal([null, Zutphen, Winterswijk, Zutphen], stations.Select(s => s?.StationId));
        Assert.Equal(Zutphen, asTrain[0]?.StationId);
        Assert.Null(asTram[0]);
    }

    [Fact]
    public async Task LinesAtAStationAreSearchedAroundIt_TrainsFirst()
    {
        var (tools, overpass, _) = await SetUpAsync((3, "82", "bus", "Zutphen", "Vorden"), (2, "RS 31", "train", "Zutphen", "Winterswijk"), (1, "RE 99", "train", "Dieren", "Hengelo"));

        var result = await tools.FindLines(As(Me), station_id: Zutphen, limit: 2);

        Assert.Contains("(around:500,52.145,6.194)", Assert.Single(overpass.Queries));
        Assert.Equal(["RE 99", "RS 31"], result.Lines.Select(l => l.Ref));
        Assert.Equal(1, result.Lines[0].OsmRelationId);
        Assert.Equal("train", result.Lines[0].RouteType);
        Assert.Equal(3, result.Total);
        Assert.Equal("Zutphen (within 500 m)", result.Searched["station"]);
        Assert.Contains(result.Notes, note => note.Contains("Showing 2 of 3"));
        Assert.Contains("OpenStreetMap", result.Source);
    }

    [Fact]
    public async Task ALineNotFoundSaysWhatToTryNext()
    {
        var (tools, _, _) = await SetUpAsync();

        var result = await tools.FindLines(As(Me), @ref: "RE 19", network: "VRR");

        Assert.Empty(result.Lines);
        Assert.Equal(0, result.Total);
        Assert.Equal("RE 19", result.Searched["ref"]);
        Assert.Contains(result.Notes, note => note.Contains("exact"));
    }

    [Fact]
    public async Task ALoopingModelIsToldToWait_AndAnOutageIsNotAnEmptyAnswer()
    {
        var (tools, overpass, _) = await SetUpAsync();
        for (var i = 0; i < OsmLineService.LookupsPerMinute; i++)
        {
            await tools.FindLines(As(Me), @ref: "line " + i);
        }

        var limited = await Assert.ThrowsAsync<McpException>(() => tools.FindLines(As(Me), @ref: "one more"));
        // The other user is not held back by this one's loop.
        overpass.Answer = _ => null;
        var down = await Assert.ThrowsAsync<McpException>(() => tools.FindLines(As(Someone), @ref: "RE19"));

        Assert.Contains("limited to 6 per minute", limited.Message);
        Assert.Contains("try again in", limited.Message);
        Assert.Contains("could not be reached", down.Message);
    }

    [Fact]
    public async Task ALinesStopsCarryTheirStationAndTheUsersOwnRecord()
    {
        var (tools, _, _) = await SetUpAsync();

        var result = await tools.LineStops(As(Me), Relation);

        Assert.Equal("RE 99", result.Line.Ref);
        Assert.Equal("https://www.openstreetmap.org/relation/4242", result.Line.Link);
        Assert.Equal([1, 2, 3, 4, 5, 6], result.Stops.Select(s => s.Order));
        Assert.Equal([Dieren, Zutphen, null, Lichtenvoorde, Winterswijk, Hengelo], result.Stops.Select(s => s.StationId));
        Assert.Equal(["stopped", "got_on_off", null, "no", "got_on_off", "no"], result.Stops.Select(s => s.Visited));
        Assert.Equal("Vorden, Station", result.Stops[2].Name);
        Assert.Equal(ZutphenStop, result.Stops[1].OsmStopId);
        // OpenStreetMap's name is only added where it differs from the station's.
        Assert.All(result.Stops, stop => Assert.Null(stop.OsmName));
        Assert.Equal(5, result.OvdbStations);
        Assert.Contains(result.Notes, note => note.Contains("only has railway stations"));
    }

    [Fact]
    public async Task HistoryAlongALineIsFactsPerStation()
    {
        var (tools, _, _) = await SetUpAsync();

        var result = await tools.LineHistory(As(Me), Relation);

        LineHistoryStop At(long stop) => result.Stops.Single(s => s.OsmStopId == stop);
        // A train the user was on stopped at Dieren, and the visit names the trip.
        Assert.Equal("stopped", At(DierenStop).Visited);
        Assert.Equal("2025-05-03", At(DierenStop).FirstStopped);
        Assert.Equal(1, At(DierenStop).TripsByEvidence[StationEvidence.ConfirmedStopped]);
        // Zutphen: got on or off, three trips reach it.
        Assert.Equal("got_on_off", At(ZutphenStop).Visited);
        Assert.Equal(3, At(ZutphenStop).Trips);
        Assert.Equal(2, At(ZutphenStop).TripsByEvidence[StationEvidence.RouteEndpoint]);
        // Lichtenvoorde: two trips pass, nothing says a train stopped. Someone else's visit is not this user's.
        Assert.Equal("no", At(LichtenvoordeStop).Visited);
        Assert.Equal(2, At(LichtenvoordeStop).TripsByEvidence[StationEvidence.PassedNearby]);
        Assert.Equal("2025-05-03", At(LichtenvoordeStop).LatestTrip.Date);
        Assert.Equal(StationEvidence.PassedNearby, At(LichtenvoordeStop).LatestTrip.Evidence);
        // Hengelo: a station, and nothing known. Vorden: not a station OVDB has.
        Assert.Equal("no", At(HengeloStop).Visited);
        Assert.Equal(0, At(HengeloStop).Trips);
        Assert.Null(At(HengeloStop).TripsByEvidence);
        Assert.Null(At(VordenStop).StationId);
        Assert.Null(At(VordenStop).Visited);

        Assert.Equal(6, result.Summary.Stops);
        Assert.Equal(5, result.Summary.OvdbStations);
        Assert.Equal(2, result.Summary.GotOnOff);
        Assert.Equal(1, result.Summary.Stopped);
        Assert.Equal(1, result.Summary.NotVisitedButATripReaches);
        Assert.Equal(1, result.Summary.NoRecord);
        Assert.Null(result.Section);
        Assert.Contains(result.Notes, note => note.Contains("do not infer"));
        Assert.Contains("passed_nearby", result.Evidence);
    }

    [Fact]
    public async Task HistoryIsTheAskingUsersOwn()
    {
        var (tools, _, _) = await SetUpAsync();

        var result = await tools.LineHistory(As(Someone), Relation);

        LineHistoryStop At(long stop) => result.Stops.Single(s => s.OsmStopId == stop);
        Assert.Equal("got_on_off", At(LichtenvoordeStop).Visited);
        // This user's own stations: where the first user got on and off, they have no record.
        Assert.Equal("no", At(ZutphenStop).Visited);
        Assert.Null(At(ZutphenStop).FirstGotOnOff);
        Assert.Equal("no", At(DierenStop).Visited);
        Assert.Equal("no", At(WinterswijkStop).Visited);
        Assert.Equal(0, At(WinterswijkStop).Trips);
    }

    [Fact]
    public async Task ASectionIsGivenByTwoOfTheLinesOwnStops()
    {
        var (tools, _, _) = await SetUpAsync();

        var section = await tools.LineHistory(As(Me), Relation, from_stop: WinterswijkStop, to_stop: ZutphenStop);
        var half = await Assert.ThrowsAsync<McpException>(() => tools.LineHistory(As(Me), Relation, from_stop: ZutphenStop));
        var foreign = await Assert.ThrowsAsync<McpException>(() => tools.LineHistory(As(Me), Relation, from_stop: ZutphenStop, to_stop: 999));
        var missing = await Assert.ThrowsAsync<McpException>(() => tools.LineHistory(As(Me), 7));

        // In the line's own order, whichever way round it was asked.
        Assert.Equal([ZutphenStop, VordenStop, LichtenvoordeStop, WinterswijkStop], section.Stops.Select(s => s.OsmStopId));
        Assert.Equal("Zutphen – Winterswijk", section.Section);
        Assert.Equal(4, section.Summary.Stops);
        Assert.Equal(0, section.Summary.NoRecord);
        Assert.Contains("both from_stop and to_stop", half.Message);
        Assert.Contains("999 is not a stop of this line", foreign.Message);
        Assert.Contains("no relation 7", missing.Message);
    }
}

/// <summary>The diagram of a planned line: dashed over the user's own routes, each stop drawn by what is known there.</summary>
public class McpLineDiagramTests
{
    private sealed class OnePixel : IDiagramRenderer
    {
        public DiagramRequest Last { get; private set; }

        public DiagramResult Render(DiagramRequest request)
        {
            Last = request;
            return new DiagramResult([0x89, 0x50, 0x4E, 0x47], 800, 400, [], request.Stations.Count);
        }
    }

    private static async Task<(DiagramDataService Data, OVDBDatabaseContext Context, FakeOverpass Overpass)> SetUpAsync()
    {
        var context = await SeedAsync();
        var matcher = await MatcherAsync(context);
        var overpass = Overpass();
        var data = new DiagramDataService(context, new TripQueryService(context, matcher, new MatcherWarmupQueue()), matcher, new MatcherWarmupQueue(),
            new OsmLineReader(Service(overpass), matcher));
        return (data, context, overpass);
    }

    [Fact]
    public async Task ThePlannedLineIsDashed_UnderTheUsersOwnRoutes()
    {
        var (data, _, _) = await SetUpAsync();

        var subject = await data.ForLineAsync(Me, Relation, null, null, null, default);

        var planned = subject.Request.Lines[0];
        Assert.True(planned.Dashed);
        Assert.Equal("#00A0E0", planned.Colour);
        Assert.Equal(TrackPoints, planned.Points.Count);
        // The user's own routes that reach these stations, solid and muted, drawn over it: where
        // they already have a route the line shows solid, what would be new stays dashed.
        Assert.NotEmpty(subject.Request.Lines.Skip(1));
        Assert.All(subject.Request.Lines.Skip(1), line => Assert.False(line.Dashed));
        Assert.Equal(2, subject.Routes);
        Assert.Equal("line RE 99 (OpenStreetMap)", subject.Request.Legend[0].Label);
        Assert.True(subject.Request.Legend[0].Dashed);
        Assert.Contains(subject.Notes, note => note.Contains("OpenStreetMap contributors"));
    }

    [Fact]
    public async Task EachStopIsDrawnByWhatIsKnownThere()
    {
        var (data, _, _) = await SetUpAsync();

        var subject = await data.ForLineAsync(Me, Relation, null, null, null, default);

        DiagramStation Named(string name) => subject.Request.Stations.Single(s => s.Name == name);
        Assert.Equal(DiagramStationStyle.Stopped, Named("Dieren").Style);
        Assert.Equal(DiagramStationStyle.GotOnOff, Named("Zutphen").Style);
        Assert.Equal(DiagramStationStyle.Plain, Named("Vorden, Station").Style);
        // A route passes: drawn as reached, which is not visited.
        Assert.Equal(DiagramStationStyle.Passed, Named("Lichtenvoorde-Groenlo").Style);
        Assert.Equal(DiagramStationStyle.GotOnOff, Named("Winterswijk").Style);
        Assert.Equal(DiagramStationStyle.NotVisited, Named("Hengelo").Style);
        // A short line names every stop; what the ride would add comes before what is already known.
        Assert.All(subject.Request.Stations, s => Assert.True(s.MustLabel));
        Assert.True(Named("Lichtenvoorde-Groenlo").Priority < Named("Zutphen").Priority);
        Assert.Contains(subject.Request.Legend, entry => entry.Station == DiagramStationStyle.Passed);
        Assert.Contains(subject.Request.Legend, entry => entry.Station == DiagramStationStyle.Plain);
    }

    [Fact]
    public async Task ASectionDrawsOnlyThatSection()
    {
        var (data, _, _) = await SetUpAsync();

        var subject = await data.ForLineAsync(Me, Relation, ZutphenStop, WinterswijkStop, null, default);

        Assert.Equal(["Zutphen", "Vorden, Station", "Lichtenvoorde-Groenlo", "Winterswijk"], subject.Request.Stations.Select(s => s.Name));
        var planned = subject.Request.Lines[^1];
        Assert.Equal(6.194, planned.Points[0].Lon, 6);
        Assert.Equal(6.716, planned.Points[^1].Lon, 6);
    }

    [Fact]
    public async Task TheToolDrawsALine_AndNeedsToBeToldWhichOne()
    {
        var (data, context, _) = await SetUpAsync();
        var renderer = new OnePixel();
        var tools = new MapTools(context, data, renderer, new DiagramCache(TimeProvider.System), Lookups(context));

        var result = await tools.RenderMap(As(Me), "line", osm_relation_id: Relation, from_stop: ZutphenStop, to_stop: WinterswijkStop);
        var unnamed = await Assert.ThrowsAsync<McpException>(() => tools.RenderMap(As(Me), "line"));

        Assert.IsType<ImageContentBlock>(result.Content[0]);
        var text = Assert.IsType<TextContentBlock>(result.Content[1]).Text;
        Assert.Contains("\"subject\":\"line\"", text);
        Assert.Contains("\"stations_drawn\":4", text);
        Assert.Contains("line RE 99 (OpenStreetMap)", text);
        Assert.Equal(4, renderer.Last.Stations.Count);
        Assert.Contains("osm_relation_id", unnamed.Message);
    }
}
