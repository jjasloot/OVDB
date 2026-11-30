#nullable disable
using System.Text.Json;
using ModelContextProtocol;
using OV_DB.Mcp;
using OV_DB.Mcp.Tools;
using static OV_DB.Tests.McpTestData;

namespace OV_DB.Tests;

/// <summary>
/// query_trips is where a wrong total would be believed: the tests pin down what is counted (each
/// trip once, the user's own, the route's distance rule) and that a grouping which cannot add up
/// says so.
/// </summary>
public class McpTripQueryTests
{
    private static async Task<TripQueryResult> QueryAsync(TripFilter filter = null, string groupBy = null,
        string[] metrics = null, string sort = null, int? limit = null, int userId = Me, string order = null, int? offset = null, string[] showProperties = null)
    {
        var context = await SeedAsync();
        var tools = await TripToolsAsync(context);
        return await tools.QueryTrips(As(userId), filter, groupBy, metrics, sort, order, limit, offset, showProperties);
    }

    private static TripTotals Group(TripQueryResult result, string key) => Assert.Single(result.Groups, g => g.Key == key);

    [Fact]
    public async Task EveryTripOfTheUserIsCountedOnce_AndNobodyElses()
    {
        var result = await QueryAsync();

        // Eight trips; the tram trip that is on two maps is one of them, not two. Trip 90 is on
        // someone else's map and is not there at all.
        Assert.Equal(8, result.Total.Count);
        Assert.DoesNotContain(result.Trips, t => t.TripId == 90);
        Assert.Equal(8, result.Trips.Select(t => t.TripId).Distinct().Count());
    }

    [Fact]
    public async Task LacksFindsTheTripsWithAGap_AsTheGroupingsCountThem()
    {
        // The tram line has no operator linked and none typed; trips 2 and 5 have no times.
        var noOperator = await QueryAsync(new TripFilter { Lacks = ["operator"] });
        var noTimes = await QueryAsync(new TripFilter { Lacks = ["Times "] });
        var both = await QueryAsync(new TripFilter { Lacks = ["operator", "times"] });
        var noCountry = await QueryAsync(new TripFilter { Lacks = ["country", "line_number", "route_type"] });
        var grouped = await QueryAsync(groupBy: "operator");

        Assert.Equal([7, 8], noOperator.Trips.Select(t => t.TripId).Order());
        Assert.Equal(Group(grouped, "(no operator)").Count, noOperator.Total.Count);
        Assert.Equal([2, 5], noTimes.Trips.Select(t => t.TripId).Order());
        Assert.Equal(new[] { "times" }, Assert.IsType<List<string>>(noTimes.Filter["lacks"]));
        Assert.Equal(0, both.Total.Count);
        Assert.Equal(0, noCountry.Total.Count);
        var unknown = await Assert.ThrowsAsync<McpException>(() => QueryAsync(new TripFilter { Lacks = ["colour"] }));
        Assert.Contains("'colour'", unknown.Message);

        // Grouped by route, each route says where to open it.
        var routes = await QueryAsync(new TripFilter { Lacks = ["operator"] }, groupBy: "route");
        Assert.Equal($"https://ovdb.example/admin/routes/{UtrechtTram}", Assert.Single(routes.Groups).Link);
        Assert.Null(grouped.Groups[0].Link);
    }

    [Fact]
    public async Task AnOperatorOnlyTypedOnTheRouteIsAGapOfItsOwn()
    {
        var context = await SeedAsync();
        context.Routes.Single(r => r.RouteId == UtrechtTram).OperatingCompany = "U-OV";
        await context.SaveChangesAsync();
        var tools = await TripToolsAsync(context);

        var unlinked = await tools.QueryTrips(As(Me), new TripFilter { Lacks = ["operator_link"] }, null, null, null, null, null, null, null);
        var none = await tools.QueryTrips(As(Me), new TripFilter { Lacks = ["operator"] }, null, null, null, null, null, null, null);

        Assert.Equal([7, 8], unlinked.Trips.Select(t => t.TripId).Order());
        Assert.Equal(0, none.Total.Count);
    }

    [Fact]
    public async Task FilteringOnBothMapsStillCountsTheSharedTripOnce()
    {
        var result = await QueryAsync(new TripFilter { Maps = [MainMap, TramMap] });

        Assert.Equal(8, result.Total.Count);
    }

    [Fact]
    public async Task AMapFilterNarrowsToWhatIsOnThatMap()
    {
        var result = await QueryAsync(new TripFilter { Maps = [TramMap] });

        Assert.Equal([7, 8], result.Trips.Select(t => t.TripId).Order());
        Assert.Equal(new[] { "Trams" }, Assert.IsType<List<string>>(result.Filter["maps"]));
    }

    [Fact]
    public async Task SomeoneElsesMapIsRefused_NotSilentlyEmpty()
    {
        var error = await Assert.ThrowsAsync<McpException>(() => QueryAsync(new TripFilter { Maps = [TheirMap] }));

        Assert.Contains("get_profile", error.Message);
    }

    [Fact]
    public async Task DistanceIsTheOverrideWhenSet_ElseTheCalculatedLength()
    {
        var result = await QueryAsync(groupBy: "route", metrics: ["km"]);

        Assert.Equal(95.5, Group(result, "Arnhem – Oberhausen").Km);   // override, not the calculated 92.0
        Assert.Equal(114.4, Group(result, "Utrecht – Arnhem").Km);      // two trips of 57.2
        Assert.Equal(343.4, result.Total.Km);
    }

    [Fact]
    public async Task TimesComeOutExactlyAsStored_WithoutAnOffset()
    {
        var result = await QueryAsync(new TripFilter { Routes = [UtrechtArnhem], From = "2025-05-03", To = "2025-05-03" });

        var trip = Assert.Single(result.Trips);
        Assert.Equal("2025-05-03", trip.Date);
        Assert.Equal("2025-05-03T09:02", trip.Start);
        Assert.Equal("2025-05-03T09:38", trip.End);
        Assert.Equal(2, trip.DepartureDelayMin);
        Assert.Equal(3, trip.ArrivalDelayMin);
    }

    [Fact]
    public async Task ACrossBorderTripCountsInBothCountries_AndTheResultSaysTheGroupsOverlap()
    {
        var result = await QueryAsync(groupBy: "country", metrics: ["count", "km"]);

        Assert.True(result.GroupsOverlap);
        Assert.NotNull(result.OverlapNote);
        Assert.Equal(8, Group(result, "Netherlands").Count);
        Assert.Equal(1, Group(result, "Germany").Count);
        Assert.Equal(95.5, Group(result, "Germany").Km);
        // The distinct total sits beside the groups, and is smaller than their sum.
        Assert.Equal(8, result.Total.Count);
        Assert.True(result.Groups.Sum(g => g.Count) > result.Total.Count);
    }

    [Fact]
    public async Task KmPerCountryIsThePartInsideIt_WhereTheRouteHasBeenMeasured()
    {
        var context = await SeedAsync();
        // Arnhem – Oberhausen: 40 % in the Netherlands (all of it in Gelderland), 60 % in Germany.
        context.RouteRegionShares.AddRange(
            new OVDB_database.Models.RouteRegionShare { RouteId = ArnhemOberhausen, RegionId = Netherlands, Fraction = 0.4 },
            new OVDB_database.Models.RouteRegionShare { RouteId = ArnhemOberhausen, RegionId = Gelderland, Fraction = 0.4 },
            new OVDB_database.Models.RouteRegionShare { RouteId = ArnhemOberhausen, RegionId = Germany, Fraction = 0.6 },
            new OVDB_database.Models.RouteRegionShare { RouteId = ArnhemOberhausen, RegionId = NorthRhineWestphalia, Fraction = 0.6 });
        await context.SaveChangesAsync();
        var tools = await TripToolsAsync(context);

        var countries = await tools.QueryTrips(As(Me), new TripFilter { Routes = [ArnhemOberhausen, UtrechtArnhem] }, "country", ["count", "km", "hours"], null, null, null, null, null);
        var byYear = await tools.QueryTrips(As(Me), new TripFilter { Routes = [ArnhemOberhausen] }, "country+year", ["count", "km"], null, null, null, null, null);

        // 95.5 km: 57.3 of it in Germany, 38.2 in the Netherlands, next to the 2 × 57.2 of Utrecht – Arnhem (not measured: whole).
        Assert.Equal(57.3, Group(countries, "Germany").Km);
        Assert.Equal(1, Group(countries, "Germany").Count);
        // Hours the same way: 1.1667 h, 60 % of the way in Germany.
        Assert.Equal(Math.Round(1.1667 * 0.6, 2), Group(countries, "Germany").Hours);
        Assert.Equal(Math.Round(38.2 + 2 * 57.2, 1), Group(countries, "Netherlands").Km);
        Assert.Contains(countries.Notes, n => n.Contains("km and hours per country or region are the part of each route inside it") && n.Contains("2 trip(s) are on routes not measured"));
        Assert.Equal(57.3, Group(byYear, "Germany · 2025").Km);
    }

    [Fact]
    public async Task ARouteWithTwoOperatorsCountsUnderEach()
    {
        var result = await QueryAsync(groupBy: "operator", metrics: ["count"]);

        Assert.True(result.GroupsOverlap);
        Assert.Equal(4, Group(result, "NS").Count);
        Assert.Equal(1, Group(result, "DB").Count);
        Assert.Equal(2, Group(result, "(no operator)").Count);   // the tram, linked to none
    }

    [Theory]
    [InlineData("year")]
    [InlineData("month")]
    [InlineData("weekday")]
    [InlineData("hour")]
    [InlineData("route_type")]
    [InlineData("route")]
    [InlineData("line_number")]
    public async Task GroupingsThatCannotOverlapAddUpToTheTotal(string groupBy)
    {
        var result = await QueryAsync(groupBy: groupBy, metrics: ["count", "km"]);

        Assert.False(result.GroupsOverlap);
        Assert.Null(result.OverlapNote);
        Assert.Equal(result.Total.Count, result.Groups.Sum(g => g.Count));
        Assert.Equal(result.Total.Km!.Value, result.Groups.Sum(g => g.Km!.Value), 1);
    }

    [Fact]
    public async Task TimeGroupsComeInCalendarOrder_AndTripsWithoutATimeAreNotGivenOne()
    {
        var months = await QueryAsync(groupBy: "month", metrics: ["count"]);
        var weekdays = await QueryAsync(groupBy: "weekday", metrics: ["count"]);
        var hours = await QueryAsync(groupBy: "hour", metrics: ["count"]);

        Assert.Equal(["2023-08", "2024-03", "2025-05", "2025-06"], months.Groups.Select(g => g.Key));
        Assert.Equal(["Saturday", "Sunday"], weekdays.Groups.Select(g => g.Key));
        Assert.Equal(2, Group(hours, TripQueryService.NoStartTime).Count);
        Assert.Equal(TripQueryService.NoStartTime, hours.Groups[^1].Key);
    }

    [Fact]
    public async Task DelayAndSpeedAveragesAreOverTheTripsThatHaveTheData()
    {
        var result = await QueryAsync(groupBy: "year", metrics: ["avg_arrival_delay_min", "avg_speed_kmh", "hours"]);

        var year = Group(result, "2025");
        // Three of 2025's six trips have a scheduled arrival: 3, 1 and 10 minutes late.
        Assert.Equal(3, year.ArrivalDelayTrips);
        Assert.Equal(4.7, year.AvgArrivalDelayMin);
        // 2024's only trip has no times: no speed, no hours, and it says a trip is missing from them.
        var untimed = Group(result, "2024");
        Assert.Null(untimed.AvgSpeedKmh);
        Assert.Equal(1, untimed.TripsWithoutDuration);
    }

    [Fact]
    public async Task FiltersNarrowTogether()
    {
        Assert.Equal(6, (await QueryAsync(new TripFilter { RouteTypes = [Train] })).Total.Count);
        Assert.Equal(1, (await QueryAsync(new TripFilter { Regions = [Germany] })).Total.Count);
        Assert.Equal(2, (await QueryAsync(new TripFilter { Operators = [2] })).Total.Count);
        Assert.Equal(2, (await QueryAsync(new TripFilter { Source = "traewelling" })).Total.Count);
        Assert.Equal(6, (await QueryAsync(new TripFilter { Source = "manual" })).Total.Count);
        Assert.Equal(1, (await QueryAsync(new TripFilter { LineNumber = "ice 121" })).Total.Count);
        Assert.Equal(2, (await QueryAsync(new TripFilter { Properties = [new TripPropertyFilter { Key = "Raamplaats", Value = "true" }] })).Total.Count);
        Assert.Equal(1, (await QueryAsync(new TripFilter { Properties = [new TripPropertyFilter { Key = "Materieel", Value = "virm" }] })).Total.Count);
        Assert.Equal(2, (await QueryAsync(new TripFilter { Properties = [new TripPropertyFilter { Key = "Materieel" }] })).Total.Count);
        Assert.Equal(1, (await QueryAsync(new TripFilter
        {
            From = "2025-01-01",
            To = "2025-12-31",
            RouteTypes = [Train],
            Operators = [1],
            Properties = [new TripPropertyFilter { Key = "Raamplaats" }],
            Source = "manual"
        })).Total.Count);
    }

    [Theory]
    [InlineData("3 May 2025")]
    [InlineData("2025-13-01")]
    [InlineData("2025")]
    public async Task ADateThatIsNotADateIsAnErrorThatSaysWhatToSend(string date)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => QueryAsync(new TripFilter { From = date }));

        Assert.Contains("YYYY-MM-DD", error.Message);
    }

    [Fact]
    public async Task UnknownGroupingsMetricsAndSourcesNameTheChoices()
    {
        Assert.Contains("country", (await Assert.ThrowsAsync<McpException>(() => QueryAsync(groupBy: "planet"))).Message);
        Assert.Contains("distinct_routes", (await Assert.ThrowsAsync<McpException>(() => QueryAsync(groupBy: "year", metrics: ["speed"]))).Message);
        Assert.Contains("manual", (await Assert.ThrowsAsync<McpException>(() => QueryAsync(new TripFilter { Source = "import" }))).Message);
    }

    [Fact]
    public async Task ATruncatedListSaysSoAndKeepsTheFullTotal()
    {
        var result = await QueryAsync(limit: 3);

        Assert.Equal(3, result.Returned);
        Assert.Equal(8, result.Total.Count);
        Assert.Contains("3 of 8", result.Truncated);
        // Newest first by default.
        Assert.Equal(6, result.Trips[0].TripId);
    }

    [Fact]
    public async Task TheLimitIsClamped()
    {
        Assert.Equal(1, (await QueryAsync(limit: -5)).Returned);
        Assert.Equal(McpLookups.MaxRows, McpLookups.Limit(100_000, 50));
    }

    // ---- the stations filter: evidence, never a claim ------------------------------------------

    [Fact]
    public async Task AStationOnlyPassedIsNeverReportedAsStopped()
    {
        var result = await QueryAsync(new TripFilter { Stations = [Lichtenvoorde] });

        // Both Zutphen–Winterswijk trips run past it. Someone else has a visit there; this user has none.
        Assert.Equal([4, 5], result.Trips.Select(t => t.TripId).Order());
        Assert.All(result.Trips, trip =>
            Assert.Equal(StationEvidence.PassedNearby, Assert.Single(trip.Stations).Evidence));
        Assert.Contains(result.Notes, note => note.Contains("unknown whether the train stopped"));
    }

    [Fact]
    public async Task AStationVisitThatNamesTheTripUpgradesItsEvidence()
    {
        var result = await QueryAsync(new TripFilter { Stations = [Dieren, Arnhem] });

        string EvidenceAt(int tripId, int stationId) =>
            result.Trips.Single(t => t.TripId == tripId).Stations.Single(s => s.StationId == stationId).Evidence;

        // Dieren is mid-route on Arnhem–Zutphen, but the user's visit names trip 3 as where a train stopped.
        Assert.Equal(StationEvidence.ConfirmedStopped, EvidenceAt(3, Dieren));
        // Arnhem: the visit names trip 2; the other trips merely start or end there.
        Assert.Equal(StationEvidence.ConfirmedGotOnOff, EvidenceAt(2, Arnhem));
        Assert.Equal(StationEvidence.RouteEndpoint, EvidenceAt(1, Arnhem));
        Assert.Equal(StationEvidence.RouteEndpoint, EvidenceAt(6, Arnhem));
    }

    [Fact]
    public async Task AnUnknownStationIsAnError()
    {
        var error = await Assert.ThrowsAsync<McpException>(() => QueryAsync(new TripFilter { Stations = [424242] }));

        Assert.Contains("resolve", error.Message);
    }

    // ---- what goes over the wire ----------------------------------------------------------------

    [Fact]
    public async Task ResultsAreSnakeCaseAndLeaveOutWhatIsEmpty()
    {
        var result = await QueryAsync(new TripFilter { Routes = [UtrechtArnhem] }, groupBy: "year", metrics: ["count"]);

        var json = JsonSerializer.Serialize(result, McpSetup.JsonOptions);

        Assert.Contains("\"group_by\":\"year\"", json);
        Assert.Contains("\"groups_overlap\":false", json);
        Assert.DoesNotContain("null", json);
        Assert.DoesNotContain("sort_count", json);
        Assert.DoesNotContain("\"trips\":", json);
    }

    [Fact]
    public void NoMcpCodeTouchesGeometry()
    {
        // A route's line or a region's polygon in a query result would be megabytes per row. The
        // read tools must never select one; only the matcher's own index reads route geometry.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "OV_DB", "Mcp")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);

        var offenders = Directory.GetFiles(Path.Combine(root.FullName, "OV_DB", "Mcp"), "*.cs", SearchOption.AllDirectories)
            // The diagram code is the one place that may: it draws the lines.
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Rendering{Path.DirectorySeparatorChar}"))
            .Where(path => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(path), @"\.LineString\b|\.Geometry\b"))
            .Select(Path.GetFileName)
            .ToList();

        Assert.True(offenders.Count == 0, "Geometry referenced in: " + string.Join(", ", offenders));
    }
}
