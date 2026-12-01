#nullable disable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using NetTopologySuite.Geometries;
using OV_DB.Mcp;
using OV_DB.Mcp.Rendering;
using OV_DB.Mcp.Tools;
using OV_DB.Services;
using OVDB_database.Database;
using static OV_DB.Tests.McpTestData;

namespace OV_DB.Tests;

/// <summary>
/// What the first test with real travel data asked for: sorting both ways, paging, ranking single
/// trips, tags as groups, several dates, trips through a point or between two stations, and the
/// small things that misled.
/// </summary>
public class McpQueryFeedbackTests
{
    private static async Task<TripQueryResult> QueryAsync(TripFilter filter = null, string groupBy = null, string[] metrics = null,
        string sort = null, string order = null, int? limit = null, int? offset = null, string[] showProperties = null, OVDBDatabaseContext context = null)
    {
        context ??= await SeedAsync();
        var tools = await TripToolsAsync(context);
        return await tools.QueryTrips(As(Me), filter, groupBy, metrics, sort, order, limit, offset, showProperties);
    }

    [Fact]
    public async Task GroupsSortBothWays_AndGroupsWithoutTheValueComeLast()
    {
        var fastest = await QueryAsync(groupBy: "route", metrics: ["avg_speed_kmh"], sort: "avg_speed_kmh");
        var slowest = await QueryAsync(groupBy: "route", metrics: ["avg_speed_kmh"], sort: "avg_speed_kmh", order: "asc");
        // Only the untimed 2024 trip: its route has no speed that year.
        var mixed = await QueryAsync(new TripFilter { From = "2024-01-01" }, "route", ["avg_speed_kmh"], "avg_speed_kmh", "asc");

        var speeds = slowest.Groups.Select(g => g.AvgSpeedKmh).ToList();
        Assert.Equal(speeds.Order(), speeds);
        Assert.Equal(fastest.Groups.Select(g => g.AvgSpeedKmh), speeds.AsEnumerable().Reverse());
        Assert.Equal(UtrechtTram, slowest.Groups[0].Id);
        Assert.NotNull(mixed.Groups[0].AvgSpeedKmh);
    }

    [Fact]
    public async Task SingleTripsRankBySpeedAndDelay_WithTheirSpeedShown()
    {
        var slowest = await QueryAsync(sort: "speed_kmh", order: "asc");
        var mostDelayed = await QueryAsync(sort: "arrival_delay_min");

        var speeds = slowest.Trips.Where(t => t.SpeedKmh != null).Select(t => t.SpeedKmh!.Value).ToList();
        Assert.Equal(speeds.Order(), speeds);
        // Utrecht tram: 8 km in 0.3 h is the slowest timed trip.
        Assert.Equal(7, slowest.Trips[0].TripId);
        Assert.Equal(26.7, slowest.Trips[0].SpeedKmh);
        Assert.Contains(slowest.Notes, n => n.Contains("have no speed_kmh"));
        // Trip 6 arrived 10 minutes late.
        Assert.Equal(6, mostDelayed.Trips[0].TripId);
        Assert.Equal(10, mostDelayed.Trips[0].ArrivalDelayMin);
    }

    [Fact]
    public async Task LongListsComeInPages()
    {
        var first = await QueryAsync(sort: "oldest", limit: 3);
        var second = await QueryAsync(sort: "oldest", limit: 3, offset: 3);
        var groups = await QueryAsync(groupBy: "route", limit: 2, offset: 2);

        Assert.Contains("Pass offset 3", first.Truncated);
        Assert.Equal(3, second.Offset);
        Assert.Empty(first.Trips.Select(t => t.TripId).Intersect(second.Trips.Select(t => t.TripId)));
        Assert.True(first.Trips[^1].Date.CompareTo(second.Trips[0].Date) <= 0);
        Assert.Equal(2, groups.Returned);
        Assert.Contains("Showing 3–4 of 5 groups", groups.Truncated);
    }

    [Fact]
    public async Task ASortThatCannotWorkSaysWhy()
    {
        var notAsked = await Assert.ThrowsAsync<McpException>(() => QueryAsync(groupBy: "route", sort: "avg_speed_kmh"));
        // The tram trips have times but no timetable times: there is no delay to sort by.
        var noData = await Assert.ThrowsAsync<McpException>(() =>
            QueryAsync(new TripFilter { RouteTypes = [Tram] }, "route", ["avg_arrival_delay_min"], "avg_arrival_delay_min"));

        Assert.Contains("include it in metrics", notAsked.Message);
        Assert.Contains("timetable", noData.Message);
        Assert.DoesNotContain("include it in metrics", noData.Message);
    }

    [Fact]
    public async Task ShortHopsAndNonTrainsCanBeLeftOut()
    {
        var long_ = await QueryAsync(new TripFilter { MinKm = 40 });
        var trains = await QueryAsync(new TripFilter { TrainOnly = true });

        Assert.All(long_.Trips, t => Assert.True(t.Km >= 40));
        // Utrecht–Arnhem twice, Zutphen–Winterswijk twice, Arnhem–Oberhausen once.
        Assert.Equal(5, long_.Trips.Count);
        Assert.DoesNotContain(trains.Trips, t => t.Type == "Tram");
        Assert.Equal(6, trains.Trips.Count);
    }

    [Fact]
    public async Task SeveralDaysInOneFilter()
    {
        var result = await QueryAsync(new TripFilter { Dates = ["2025-05-04", "2023-08-12"] }, sort: "oldest");

        Assert.Equal([5, 7, 8], result.Trips.Select(t => t.TripId));
        Assert.Equal(new[] { "2023-08-12", "2025-05-04" }, (IEnumerable<string>)result.Filter["dates"]);
    }

    [Fact]
    public async Task TripsBetweenTwoStations_AndThroughTwoCountries()
    {
        var either = await QueryAsync(new TripFilter { Stations = [Arnhem, Zutphen] });
        var both = await QueryAsync(new TripFilter { Stations = [Arnhem, Zutphen], StationsMatch = "all" });
        var crossBorder = await QueryAsync(new TripFilter { Regions = [Netherlands, Germany], RegionsMatch = "all" });

        Assert.Equal(6, either.Trips.Count);
        Assert.Equal(3, Assert.Single(both.Trips).TripId);
        Assert.Equal(6, Assert.Single(crossBorder.Trips).TripId);
        Assert.Equal(["Germany", "Netherlands"], crossBorder.Trips[0].Countries);
    }

    [Fact]
    public async Task TripsThroughAPointWithNoStation()
    {
        // Halfway between Zutphen and Lichtenvoorde on the Winterswijk line, a few kilometres from any station.
        var onTheLine = await QueryAsync(new TripFilter { Near = new TripPointFilter { Lat = 52.0675, Lng = 6.382 } });
        var offTheLine = await QueryAsync(new TripFilter { Near = new TripPointFilter { Lat = 52.2, Lng = 6.5, RadiusM = 1000 } });
        var tooWide = await Assert.ThrowsAsync<McpException>(() => QueryAsync(new TripFilter { Near = new TripPointFilter { Lat = 52, Lng = 6, RadiusM = 50_000 } }));

        Assert.Equal([4, 5], onTheLine.Trips.Select(t => t.TripId).Order());
        Assert.Empty(offTheLine.Trips);
        Assert.Contains("radius_m", tooWide.Message);
    }

    [Fact]
    public async Task TagsCanBeGroupedAndShown()
    {
        var byValue = await QueryAsync(groupBy: "property:Materieel");
        var shown = await QueryAsync(new TripFilter { Routes = [UtrechtArnhem, ArnhemZutphen] }, showProperties: ["*"], sort: "oldest");

        Assert.Equal(1, byValue.Groups.Single(g => g.Key == "VIRM").Count);
        Assert.Equal(1, byValue.Groups.Single(g => g.Key == "SNG").Count);
        Assert.Equal(6, byValue.Groups.Single(g => g.Key == "(not set)").Count);
        var trip1 = shown.Trips.Single(t => t.TripId == 1);
        Assert.Equal("VIRM", trip1.Properties["Materieel"]);
        Assert.Equal("yes", trip1.Properties["Raamplaats"]);
        Assert.Empty(shown.Trips.Single(t => t.TripId == 2).Properties);
    }

    [Fact]
    public async Task GroupsByMapDayAndEndStation()
    {
        var maps = await QueryAsync(groupBy: "map");
        var days = await QueryAsync(groupBy: "day", limit: 100);
        var ends = await QueryAsync(groupBy: "station");

        Assert.Equal(8, maps.Groups.Single(g => g.Key == "Kaart").Count);
        Assert.Equal(2, maps.Groups.Single(g => g.Key == "Trams").Count);
        Assert.True(maps.GroupsOverlap);
        Assert.Equal(3, days.Groups.Single(g => g.Key == "2025-05-03").Count);
        Assert.Equal("Saturday", days.Groups.Single(g => g.Key == "2025-05-03").Detail);
        // Zutphen is an end of Arnhem–Zutphen and of Zutphen–Winterswijk: trips 3, 4 and 5.
        Assert.Equal(3, ends.Groups.Single(g => g.Key == "Zutphen").Count);
        Assert.True(ends.GroupsOverlap);
    }

    [Fact]
    public async Task AGroupOfOneTripSaysWhichTrip_AndLateMinutesAddUp()
    {
        var result = await QueryAsync(groupBy: "route", metrics: ["count", "max_arrival_delay_min", "late_arrival_min_total"], sort: "max_arrival_delay_min");

        var oberhausen = result.Groups.Single(g => g.Id == ArnhemOberhausen);
        Assert.Equal(6, oberhausen.TripId);
        Assert.Equal("2025-06-14", oberhausen.Date);
        Assert.Equal(10, oberhausen.MaxArrivalDelayMin);
        Assert.Equal(10, oberhausen.LateArrivalMinTotal);
        Assert.Equal(oberhausen, result.Groups[0]);
        // Two trips on the route: not one trip, so no trip id.
        Assert.Null(result.Groups.Single(g => g.Id == UtrechtArnhem).TripId);
    }

    [Fact]
    public async Task GroupsCanBeCutToTheOnesThatHappenedMoreThanOnce()
    {
        var context = await SeedAsync();
        var tools = await TripToolsAsync(context);

        var result = await tools.QueryTrips(As(Me), null, "route", null, null, null, null, null, null, min_count: 2);

        Assert.Equal(5, result.TotalGroups);
        Assert.All(result.Groups, g => Assert.True(g.Count >= 2));
        Assert.Equal(3, result.Groups.Count);
    }

    [Fact]
    public async Task TripsWithoutATagAndWithoutAnOperatorCanBeFound()
    {
        var untagged = await QueryAsync(new TripFilter { Properties = [new TripPropertyFilter { Key = "Materieel", Missing = true }] });
        var notDb = await QueryAsync(new TripFilter { ExcludeOperators = [3] });

        Assert.Equal(6, untagged.Trips.Count);
        Assert.DoesNotContain(untagged.Trips, t => t.TripId is 1 or 3);
        Assert.DoesNotContain(notDb.Trips, t => t.TripId == 6);
        Assert.Equal(7, notDb.Trips.Count);
    }

    [Fact]
    public async Task ACountryIsFoundByItsOwnName()
    {
        var context = await SeedAsync();
        (await context.Regions.SingleAsync(r => r.Id == Germany)).OriginalName = "Deutschland";
        await context.SaveChangesAsync();
        var tools = await OverviewToolsAsync(context);

        var result = await tools.Resolve(As(Me), "region", "Deutschland");

        Assert.Equal(Germany, Assert.Single(result.Matches).Id);
    }

    [Fact]
    public async Task ARouteSaysWhoRunsIt_AndALineNumberWithAColonFindsThatLineOnly()
    {
        var context = await SeedAsync();
        // An older route of line 22, named the old way and without its ends set.
        context.Routes.Add(new OVDB_database.Models.Route
        {
            RouteId = 50, Name = "22 Utrecht Centraal - Science Park", NameNL = "22 Utrecht Centraal - Science Park",
            CalculatedDistance = 8, Share = Guid.NewGuid(),
            LineString = new NetTopologySuite.Geometries.LineString([new(5.110, 52.089), new(5.17, 52.085)])
        });
        context.RoutesMaps.Add(new OVDB_database.Models.RouteMap { RouteMapId = 50, RouteId = 50, MapId = MainMap });
        await context.SaveChangesAsync();
        var tools = await OverviewToolsAsync(context);

        var both = await tools.Resolve(As(Me), "route", "Oberhausen");
        var line = await tools.Resolve(As(Me), "route", "22:");
        var substring = await tools.Resolve(As(Me), "route", "2:");
        var tram = await tools.Resolve(As(Me), "route", "Utrecht tram");

        var operators = Assert.Single(both.Matches).Operator;
        Assert.Contains("NS", operators);
        Assert.Contains("DB", operators);
        Assert.Equal([UtrechtTram, 50], line.Matches.Select(m => m.Id!.Value).Order());
        Assert.Empty(substring.Matches);
        // Nothing linked and nothing typed: no operator, rather than a guess.
        Assert.Null(Assert.Single(tram.Matches).Operator);
    }

    [Fact]
    public async Task AStationIsFoundByItsShortOrLongName_AndATownsMainStationComesFirst()
    {
        var context = await SeedAsync();
        context.Stations.AddRange(
            new OVDB_database.Models.Station { Id = 101, OsmId = 9101, Name = "Freiburg-Herdern", Lattitude = 48.01, Longitude = 7.85 },
            new OVDB_database.Models.Station { Id = 102, OsmId = 9102, Name = "Freiburg Messe/Universität", Lattitude = 48.01, Longitude = 7.83 },
            new OVDB_database.Models.Station { Id = 103, OsmId = 9103, Name = "Freiburg (Breisgau) Hauptbahnhof", Lattitude = 47.997, Longitude = 7.841 },
            new OVDB_database.Models.Station { Id = 104, OsmId = 9104, Name = "Freiburg-St. Georgen", Lattitude = 47.98, Longitude = 7.82 });
        await context.SaveChangesAsync();
        var tools = await OverviewToolsAsync(context);

        var longName = await tools.Resolve(As(Me), "station", "Oberhausen Hauptbahnhof");
        var town = await tools.Resolve(As(Me), "station", "Freiburg");

        Assert.Equal("Oberhausen Hbf", Assert.Single(longName.Matches).Name);
        Assert.Equal(103, town.Matches[0].Id);
    }

    [Fact]
    public async Task HyphensAndCommasDoNotStopAMatch_AndAWholeWordComesFirst()
    {
        var context = await SeedAsync();
        context.Stations.AddRange(
            new OVDB_database.Models.Station { Id = 111, OsmId = 9111, Name = "Lyon-Perrache", Lattitude = 45.749, Longitude = 4.826 },
            new OVDB_database.Models.Station { Id = 112, OsmId = 9112, Name = "Lyon Part-Dieu", Lattitude = 45.760, Longitude = 4.859 },
            new OVDB_database.Models.Station { Id = 113, OsmId = 9113, Name = "Genthin", Lattitude = 52.40, Longitude = 12.16 },
            new OVDB_database.Models.Station { Id = 114, OsmId = 9114, Name = "Gent-Sint-Pieters", Lattitude = 51.036, Longitude = 3.710 });
        await context.SaveChangesAsync();
        var tools = await OverviewToolsAsync(context);

        var perrache = await tools.Resolve(As(Me), "station", "Lyon Perrache");
        var partDieu = await tools.Resolve(As(Me), "station", "Lyon-Part-Dieu");
        var gent = await tools.Resolve(As(Me), "station", "Gent");

        Assert.Equal(111, Assert.Single(perrache.Matches).Id);
        Assert.Equal(112, Assert.Single(partDieu.Matches).Id);
        Assert.Equal([114, 113], gent.Matches.Select(m => m.Id!.Value));
        Assert.True(NameMatch.Contains("52: Amsterdam, Zuid => Amsterdam, Centraal Station", "Amsterdam Zuid => Amsterdam, Centraal Station"));
    }

    [Fact]
    public async Task LettersTheCollationKeepsAreWrittenOut_AndALaterWholeWordBeatsOneInsideAWord()
    {
        var context = await SeedAsync();
        context.Stations.AddRange(
            new OVDB_database.Models.Station { Id = 121, OsmId = 9121, Name = "Københavns Hovedbanegård", Lattitude = 55.672, Longitude = 12.564 },
            new OVDB_database.Models.Station { Id = 122, OsmId = 9122, Name = "Berlin Greifswalder Straße", Lattitude = 52.540, Longitude = 13.438 },
            new OVDB_database.Models.Station { Id = 123, OsmId = 9123, Name = "Abercynon", Lattitude = 51.645, Longitude = -3.327 },
            new OVDB_database.Models.Station { Id = 124, OsmId = 9124, Name = "Paris-Bercy", Lattitude = 48.839, Longitude = 2.382 });
        await context.SaveChangesAsync();
        var tools = await OverviewToolsAsync(context);

        var copenhagen = await tools.Resolve(As(Me), "station", "Kobenhavn");
        var strasse = await tools.Resolve(As(Me), "station", "Greifswalder Strasse");
        var bercy = await tools.Resolve(As(Me), "station", "Bercy");

        Assert.Equal(121, Assert.Single(copenhagen.Matches).Id);
        Assert.Equal(122, Assert.Single(strasse.Matches).Id);
        Assert.Equal([124, 123], bercy.Matches.Select(m => m.Id!.Value));
        Assert.Contains("zürich hauptbahnhof", NameMatch.StationSpellings("Zürich HB"));
    }

    [Fact]
    public async Task StationsNearAPlaceCanBeKeptWithinARadius()
    {
        var tools = await OverviewToolsAsync(await SeedAsync());

        // Around Zutphen: Dieren is about 12 km away, Winterswijk about 40.
        var close = await tools.Resolve(As(Me), "station", null, 52.145, 6.194, limit: 100, radius_km: 15);
        var noPlace = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Resolve(As(Me), "station", "Zutphen", radius_km: 15));

        Assert.Equal([Zutphen, Dieren], close.Matches.Select(m => m.Id!.Value));
        Assert.Contains("near_lat", noPlace.Message);
    }

    [Theory]
    [InlineData("Köln Hbf", new[] { "köln hbf", "köln hauptbahnhof" })]
    [InlineData("Utrecht CS", new[] { "utrecht cs", "utrecht centraal" })]
    [InlineData("Amsterdam Centraal", new[] { "amsterdam centraal", "amsterdam cs" })]
    [InlineData("Zwolle", new[] { "zwolle" })]
    public void AStationNameIsSearchedInItsShortAndLongSpelling(string query, string[] spellings) =>
        Assert.Equal(spellings, NameMatch.StationSpellings(query));

    [Theory]
    [InlineData("52:", "52")]
    [InlineData(" RE 5 : ", "RE 5")]
    [InlineData("52: Amsterdam", null)]
    [InlineData("Hengelo => Utrecht:", null)]
    [InlineData(":", null)]
    public void ALineQueryIsANumberAndAColonAlone(string query, string line) =>
        Assert.Equal(line, OverviewTools.LineQuery(query));

    [Fact]
    public async Task TwoKeysGiveOneGroupPerPair()
    {
        var result = await QueryAsync(groupBy: "route_type+year", limit: 20);

        Assert.Equal(4, result.Groups.Single(g => g.Key == "Train · 2025").Count);
        Assert.Equal(2, result.Groups.Single(g => g.Key == "Tram · 2025").Count);
        Assert.Equal(1, result.Groups.Single(g => g.Key == "Train · 2023").Count);
        var three = await Assert.ThrowsAsync<McpException>(() => QueryAsync(groupBy: "year+month+day"));
        Assert.Contains("at most two keys", three.Message);
    }

    [Fact]
    public async Task TripsThatCrossedACountrysBorder()
    {
        var intoGermany = await QueryAsync(new TripFilter { CrossesBorderOf = Germany });
        var viaItsState = await QueryAsync(new TripFilter { CrossesBorderOf = NorthRhineWestphalia });
        var outOfTheNetherlands = await QueryAsync(new TripFilter { CrossesBorderOf = Netherlands });

        Assert.Equal(6, Assert.Single(intoGermany.Trips).TripId);
        Assert.Equal(6, Assert.Single(viaItsState.Trips).TripId);
        Assert.Equal(6, Assert.Single(outOfTheNetherlands.Trips).TripId);
    }

    [Fact]
    public async Task SeveralPlacesAtOnce_AndAMissSaysHowCloseTheRoutesCame()
    {
        var context = await SeedAsync();
        var tools = await TripToolsAsync(context);

        var result = await tools.PlacesPassed(As(Me),
        [
            new PlacePoint { Name = "On the Winterswijk line", Lat = 52.0675, Lng = 6.382 },
            new PlacePoint { Name = "600 m beside it", Lat = 52.072, Lng = 6.3869 },
            new PlacePoint { Name = "Nowhere near", Lat = 48.0, Lng = 2.0 }
        ]);

        var on = result.Places[0];
        Assert.Equal(2, on.Trips);
        Assert.Contains("2023-08-12", on.First);
        Assert.Contains("2025-05-03", on.Last);
        var beside = result.Places[1];
        Assert.Equal(0, beside.Trips);
        Assert.InRange(beside.NearestRouteKm.Value, 0.4, 0.8);
        Assert.NotNull(beside.NearestStation);
        Assert.Null(result.Places[2].NearestRouteKm);
        Assert.Equal(1, result.Passed);
    }

    [Fact]
    public async Task HoursInGroupsAreNotRoundedAway()
    {
        var result = await QueryAsync(new TripFilter { Routes = [ZutphenWinterswijk] }, "year");

        Assert.Equal(0.73, result.Groups.Single(g => g.Key == "2025").Hours);
    }

    [Fact]
    public async Task ADateThatDisagreesWithItsTimesIsPointedOut()
    {
        var context = await SeedAsync();
        var trip = await context.RouteInstances.SingleAsync(ri => ri.RouteInstanceId == 7);
        trip.StartTime = trip.StartTime!.Value.AddDays(1);
        trip.EndTime = trip.EndTime!.Value.AddDays(1);
        await context.SaveChangesAsync();

        var result = await QueryAsync(new TripFilter { Routes = [UtrechtTram] }, context: context);

        Assert.Contains("different days", result.Trips.Single(t => t.TripId == 7).Note);
        Assert.Null(result.Trips.Single(t => t.TripId == 8).Note);
    }

    [Theory]
    [InlineData("Frankfurt (Main) Hauptbahnhof", "Frankfurt(Main), Hauptbahnhof (tief)", true)]
    [InlineData("Zutphen", "zutphen", true)]
    [InlineData("Hengelo", "Hengelo Oost", false)]
    [InlineData("Utrecht Centraal", "Amsterdam Centraal", false)]
    public void TwoSpellingsOfOneStationConnect(string a, string b, bool same) =>
        Assert.Equal(same, TripTools.SameStationName(a, b));
}

public class McpOverviewFeedbackTests
{
    [Fact]
    public async Task ResolveComesInPages_AndCanKeepToVisitedStations()
    {
        var context = await SeedAsync();
        var tools = await OverviewToolsAsync(context);

        var first = await tools.Resolve(As(Me), "station", "e", limit: 3);
        var next = await tools.Resolve(As(Me), "station", "e", limit: 3, offset: 3);
        var visited = await tools.Resolve(As(Me), "station", "e", limit: 50, only_visited: true);

        Assert.Empty(first.Matches.Select(m => m.Id).Intersect(next.Matches.Select(m => m.Id)));
        Assert.Contains("Pass offset 3", first.Hint);
        Assert.All(visited.Matches, m => Assert.NotEqual("no", m.Visited));
        Assert.Equal(5, visited.Total);
    }

    [Fact]
    public async Task AnUnvisitedStationSaysWhenTheUsersTripsPassIt()
    {
        var context = await SeedAsync();
        var tools = await OverviewToolsAsync(context);

        var result = await tools.Resolve(As(Me), "station", "Lichtenvoorde");

        var station = Assert.Single(result.Matches);
        Assert.Equal("no", station.Visited);
        // Not visited, but two trips on Zutphen–Winterswijk pass it.
        Assert.Equal(2, station.Trips);
    }

    [Fact]
    public async Task APropertyShowsItsYesAndNoCounts()
    {
        var context = await SeedAsync();
        var tools = await OverviewToolsAsync(context);

        var result = await tools.Resolve(As(Me), "property", "Raamplaats");

        var property = Assert.Single(result.Matches);
        Assert.Equal(2, property.Yes);
        Assert.Equal(0, property.No);
    }

    [Fact]
    public async Task TheProfileSummarisesEachMap()
    {
        var context = await SeedAsync();
        var tools = await OverviewToolsAsync(context);

        var profile = await tools.GetProfile(As(Me));

        var main = profile.Maps.Single(m => m.Name == "Kaart");
        Assert.Equal(8, main.Trips);
        Assert.Equal("2023-08-12", main.First);
        Assert.Equal("2025-06-14", main.Last);
        var trams = profile.Maps.Single(m => m.Name == "Trams");
        Assert.Equal(2, trams.Trips);
        Assert.Equal(16, trams.Km);
    }

    [Fact]
    public async Task ACountrySummarisesItsProvinces()
    {
        var context = await SeedAsync();
        var tools = await StationToolsAsync(context);

        var result = await tools.StationHistory(As(Me), region_id: Netherlands);

        var gelderland = Assert.Single(result.Subregions);
        Assert.Equal("Gelderland", gelderland.Name);
        Assert.Equal(5, gelderland.Stations);
        Assert.Equal(4, gelderland.Visited);
        Assert.Equal(80, gelderland.Percent);
    }
}

public class McpDiagramFeedbackTests
{
    private static async Task<(DiagramDataService Data, OVDBDatabaseContext Context)> SetUpAsync()
    {
        var context = await SeedAsync();
        var matcher = await MatcherAsync(context);
        return (new DiagramDataService(context, new TripQueryService(context, matcher, new MatcherWarmupQueue()), matcher, new MatcherWarmupQueue(),
            new OsmLineReader(OsmTestData.Service(OsmTestData.Overpass()), matcher)), context);
    }

    [Fact]
    public async Task LinesAreColouredByType_EvenWhenARouteHasItsOwnColour()
    {
        var (data, context) = await SetUpAsync();
        (await context.Routes.SingleAsync(r => r.RouteId == ArnhemOberhausen)).OverrideColour = "#123456";
        await context.SaveChangesAsync();

        var subject = await data.ForTripsAsync(Me, null, dutch: false, default);

        Assert.DoesNotContain(subject.Request.Lines, l => l.Colour == "#123456");
        Assert.Single(subject.Request.Legend, e => e.Label == "Train");
    }

    [Fact]
    public async Task ARegionFilterCutsThePictureToTheRegion()
    {
        var (data, context) = await SetUpAsync();
        // Germany, roughly: east of 6.0 and south of 51.9 — enough for the seeded line.
        var germany = await context.Regions.SingleAsync(r => r.Id == Germany);
        germany.Geometry = new MultiPolygon([new Polygon(new LinearRing([new(6.0, 50.0), new(9.0, 50.0), new(9.0, 51.9), new(6.0, 51.9), new(6.0, 50.0)]))]);
        await context.SaveChangesAsync();

        var subject = await data.ForTripsAsync(Me, new TripFilter { Regions = [Germany] }, dutch: false, default);

        var line = Assert.Single(subject.Request.Lines);
        Assert.All(line.Points, p => Assert.True(p.Lat <= 51.9 + 1e-6 && p.Lon >= 6.0 - 1e-6));
        Assert.Contains(subject.Notes, n => n.StartsWith("Cut to the region"));
    }

    [Fact]
    public async Task ALegOverTheSameTrackIsDrawnBesideTheOther()
    {
        var (data, _) = await SetUpAsync();

        // Two rides on the Utrecht tram that day: out and back on one track.
        var subject = await data.ForJourneyAsync(Me, "2025-05-04", null, dutch: false, default);

        Assert.Equal(0f, subject.Request.Lines[0].Offset);
        Assert.NotEqual(0f, subject.Request.Lines[1].Offset);
        // One label for the stretch ridden twice, on the first leg; none floating on its own.
        Assert.Equal("1·2", subject.Request.Lines[0].Badge);
        Assert.Null(subject.Request.Lines[1].Badge);
    }

    [Fact]
    public async Task ARegionsStationsCanBeDrawnWithoutListingThem()
    {
        var (data, _) = await SetUpAsync();

        var subject = await data.ForStationsAsync(Me, null, default, regionId: Gelderland);
        var both = await Assert.ThrowsAsync<McpException>(() => data.ForStationsAsync(Me, [Arnhem], default, regionId: Gelderland));

        Assert.Equal(5, subject.Request.Stations.Count);
        Assert.Equal(DiagramStationStyle.NotVisited, subject.Request.Stations.Single(s => s.Name == "Lichtenvoorde-Groenlo").Style);
        Assert.Contains(subject.Notes, n => n.StartsWith("5 stations: 4 with a visit record"));
        Assert.Contains("not both", both.Message);
    }
}
