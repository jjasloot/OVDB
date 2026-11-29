#nullable disable
using ModelContextProtocol;
using OV_DB.Mcp;
using OV_DB.Mcp.Tools;
using static OV_DB.Tests.McpTestData;

namespace OV_DB.Tests;

/// <summary>
/// "Have I been here?" has several honest answers, and the one the tool must never give is the
/// dishonest one: a line that passes a station reported as a visit.
/// </summary>
public class McpStationHistoryTests
{
    private static async Task<StationHistoryResult> HistoryAsync(int[] stationIds = null, int? regionId = null, int? limit = null, int userId = Me)
    {
        var context = await SeedAsync();
        var tools = await StationToolsAsync(context);
        return await tools.StationHistory(As(userId), stationIds, regionId, limit);
    }

    [Fact]
    public async Task SeveralIdsGiveOneRowEach_AndUnknownIdsAreReportedNotDropped()
    {
        var result = await HistoryAsync([Arnhem, Hengelo, 424242, Dieren, Arnhem]);

        Assert.Equal([Arnhem, Hengelo, Dieren], result.Stations.Select(s => s.Id));
        Assert.Equal([424242], result.UnknownStationIds);
    }

    [Fact]
    public async Task AStationOnlyPassedIsNotAVisit()
    {
        var result = await HistoryAsync([Lichtenvoorde]);

        var station = Assert.Single(result.Stations);
        Assert.Equal("no", station.Visited);
        Assert.Null(station.Visit);
        Assert.Equal(2, station.Trips);
        Assert.Equal(new Dictionary<string, int> { [StationEvidence.PassedNearby] = 2 }, station.TripsByEvidence);
        Assert.All(station.TripList, trip => Assert.Equal(StationEvidence.PassedNearby, trip.Evidence));
    }

    [Fact]
    public async Task TheUsersOwnRecordIsTheAnswer_WithTheTripsItWasTakenFrom()
    {
        var result = await HistoryAsync([Arnhem, Dieren]);

        var arnhem = result.Stations.Single(s => s.Id == Arnhem);
        Assert.Equal(VisitLevels.GotOnOff, arnhem.Visited);
        Assert.Equal("2024-03-10", arnhem.Visit.FirstGotOnOff);
        Assert.Contains("trip 2", arnhem.Visit.FirstGotOnOffTrip);
        Assert.Equal(4, arnhem.Trips);
        Assert.Equal(1, arnhem.TripsByEvidence[StationEvidence.ConfirmedGotOnOff]);
        Assert.Equal(3, arnhem.TripsByEvidence[StationEvidence.RouteEndpoint]);
        Assert.Equal(6, arnhem.LatestTrip.TripId);

        var dieren = result.Stations.Single(s => s.Id == Dieren);
        Assert.Equal(VisitLevels.Stopped, dieren.Visited);
        Assert.Null(dieren.Visit.FirstGotOnOff);
        Assert.Equal(1, dieren.TripsByEvidence[StationEvidence.ConfirmedStopped]);
    }

    [Fact]
    public async Task AVisitWithoutDatesIsAVisitOfUnknownLevel()
    {
        var result = await HistoryAsync([5]);

        Assert.Equal(VisitLevels.Undated, Assert.Single(result.Stations).Visited);
    }

    [Fact]
    public async Task OneStationListsItsTripsNewestFirst_SeveralOnlySummarise()
    {
        var one = await HistoryAsync([Arnhem], limit: 2);
        var several = await HistoryAsync([Arnhem, Zutphen]);

        var station = Assert.Single(one.Stations);
        Assert.Equal([6, 3], station.TripList.Select(t => t.TripId));
        Assert.Contains("2 most recent of 4", station.TripListTruncated);
        Assert.All(several.Stations, s => Assert.Null(s.TripList));
    }

    [Fact]
    public async Task SomeoneElsesTripsAndVisitsAreInvisible()
    {
        // The other user has a got-on/off visit at Lichtenvoorde and a trip Arnhem–Zutphen.
        var mine = await HistoryAsync([Lichtenvoorde, Zutphen]);
        var theirs = await HistoryAsync([Lichtenvoorde, Zutphen], userId: Someone);

        Assert.Equal("no", mine.Stations.Single(s => s.Id == Lichtenvoorde).Visited);
        Assert.Equal(VisitLevels.GotOnOff, theirs.Stations.Single(s => s.Id == Lichtenvoorde).Visited);
        Assert.Equal(0, theirs.Stations.Single(s => s.Id == Lichtenvoorde).Trips);
        Assert.DoesNotContain(mine.Stations.SelectMany(s => s.TripList ?? []), t => t.TripId == 90);
    }

    [Fact]
    public async Task ARegionSplitsItsStationsIntoVisitedByLevelAndNotVisited()
    {
        var result = await HistoryAsync(regionId: Gelderland);

        Assert.Equal("Netherlands › Gelderland", result.Region.Name);
        Assert.Equal(5, result.Region.Stations);
        Assert.Equal(4, result.Region.Visited);
        Assert.Equal(3, result.Region.GotOnOff);
        Assert.Equal(1, result.Region.StoppedOnly);
        Assert.Equal(1, result.Region.NotVisited);
        Assert.Equal("Lichtenvoorde-Groenlo", Assert.Single(result.NotVisited).Name);
        Assert.Equal(VisitLevels.Stopped, result.Visited.Single(s => s.Id == Dieren).Level);
    }

    [Fact]
    public async Task ARegionListIsCutAtTheLimitButItsCountsAreComplete()
    {
        var result = await HistoryAsync(regionId: Gelderland, limit: 2);

        Assert.Equal(2, result.Visited.Count);
        Assert.Equal(4, result.Region.Visited);
        Assert.Contains(result.Notes, note => note.Contains("cut at 2"));
    }

    [Fact]
    public async Task ItTakesStationsOrARegion_NotBothAndNotNeither()
    {
        await Assert.ThrowsAsync<McpException>(() => HistoryAsync());
        await Assert.ThrowsAsync<McpException>(() => HistoryAsync([Arnhem], regionId: Gelderland));
        await Assert.ThrowsAsync<McpException>(() => HistoryAsync(regionId: 424242));
        await Assert.ThrowsAsync<McpException>(() => HistoryAsync(Enumerable.Range(1, StationTools.MaxStations + 1).ToArray()));
    }
}
