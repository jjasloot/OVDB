#nullable disable
using ModelContextProtocol;
using OV_DB.Mcp;
using OV_DB.Mcp.Tools;
using static OV_DB.Tests.McpTestData;

namespace OV_DB.Tests;

public class McpOverviewTests
{
    private static async Task<ResolveResult> ResolveAsync(string kind, string query = null, double? nearLat = null, double? nearLng = null, int? limit = null, int userId = Me)
    {
        var context = await SeedAsync();
        var tools = await OverviewToolsAsync(context);
        return await tools.Resolve(As(userId), kind, query, nearLat, nearLng, limit);
    }

    [Fact]
    public async Task TheProfileIsTheUsersOwnVocabulary()
    {
        var context = await SeedAsync();
        var tools = await OverviewToolsAsync(context);

        var profile = await tools.GetProfile(As(Me));

        Assert.Equal(["Kaart", "Trams"], profile.Maps.Select(m => m.Name));
        Assert.True(profile.Maps[0].Default);
        Assert.StartsWith("https://ovdb.example/map/", profile.Maps[0].Link);
        Assert.Equal(["Train", "Tram"], profile.RouteTypes.Select(t => t.Name));
        Assert.True(profile.RouteTypes[0].IsTrain);
        Assert.Equal(8, profile.Trips.Count);
        Assert.Equal(343.4, profile.Trips.Km);
        Assert.Equal(5, profile.Trips.Routes);
        Assert.Equal("2023-08-12", profile.Trips.First);
        Assert.Equal("2025-06-14", profile.Trips.Last);
        Assert.Equal("text", profile.PropertyKeys.Single(k => k.Key == "Materieel").Kind);
        Assert.Equal("yes/no", profile.PropertyKeys.Single(k => k.Key == "Raamplaats").Kind);
        Assert.Equal(5, profile.Stations.Visited);
        Assert.Equal(3, profile.Stations.GotOnOff);
        Assert.Equal(1, profile.Stations.StoppedOnly);
        Assert.Equal(1, profile.Stations.Undated);
        Assert.False(profile.Traewelling.Connected);
    }

    [Fact]
    public async Task AUserWithNothingGetsAnEmptyProfile_NotAnError()
    {
        var context = await SeedAsync();
        context.Users.Add(new OVDB_database.Models.User { Id = 77, Email = "new@example.test", Password = "x", Guid = Guid.NewGuid() });
        await context.SaveChangesAsync();
        var tools = await OverviewToolsAsync(context);

        var profile = await tools.GetProfile(As(77));

        Assert.Empty(profile.Maps);
        Assert.Equal(0, profile.Trips.Count);
        Assert.Null(profile.Trips.First);
        Assert.Equal(0, profile.Stations.Visited);
    }

    [Fact]
    public async Task NamesFollowTheUsersLanguage()
    {
        var context = await SeedAsync();
        (await context.Users.FindAsync(Me)).PreferredLanguage = OVDB_database.Enums.PreferredLanguage.Dutch;
        await context.SaveChangesAsync();
        var tools = await OverviewToolsAsync(context);

        var profile = await tools.GetProfile(As(Me));
        var regions = await tools.Resolve(As(Me), "region", "duits");

        Assert.Equal("nl", profile.Language);
        Assert.Equal("Trein", profile.RouteTypes[0].Name);
        Assert.Equal("Duitsland", Assert.Single(regions.Matches).Name);
    }

    [Fact]
    public async Task AStationSearchPutsTheExactNameFirst_AndSaysWhatTellsThemApart()
    {
        var result = await ResolveAsync("station", "HENGELO");

        Assert.Equal(["Hengelo", "Hengelo Oost"], result.Matches.Select(m => m.Name));
        Assert.Equal(2, result.Total);
        Assert.All(result.Matches, m => Assert.Equal("no", m.Visited));
        Assert.Equal("🇳🇱", result.Matches[0].Flag);
    }

    [Fact]
    public async Task AStationCarriesItsRegionAndTheUsersVisitLevel()
    {
        var result = await ResolveAsync("station", "dieren");

        var station = Assert.Single(result.Matches);
        Assert.Equal("Netherlands › Gelderland", station.Detail);
        Assert.Equal(VisitLevels.Stopped, station.Visited);
    }

    [Fact]
    public async Task StationsCanBeFoundByPlaceAlone()
    {
        // Just outside Zutphen station.
        var result = await ResolveAsync("station", nearLat: 52.146, nearLng: 6.196, limit: 2);

        Assert.Equal(["Zutphen", "Dieren"], result.Matches.Select(m => m.Name));
        Assert.True(result.Matches[0].DistanceKm < 0.5);
        Assert.Contains("Showing 1–2 of", result.Hint);
        Assert.Contains("Pass offset 2 for the next page.", result.Hint);
    }

    [Fact]
    public async Task AStationSearchNeedsSomethingToGoOn()
    {
        await Assert.ThrowsAsync<McpException>(() => ResolveAsync("station"));
        await Assert.ThrowsAsync<McpException>(() => ResolveAsync("station", "x", nearLat: 52));
    }

    [Fact]
    public async Task AnOperatorIsFoundByAnyOfItsNames()
    {
        var result = await ResolveAsync("operator", "spoorwegen");

        var ns = Assert.Single(result.Matches);
        Assert.Equal("NS", ns.Name);
        Assert.Equal(["Nederlandse Spoorwegen"], ns.OtherNames);
        Assert.Equal(3, ns.Routes);   // the user's three NS routes, not the other user's
    }

    [Fact]
    public async Task RoutesAreTheUsersOwn_FoundByNameEndOrLineNumber()
    {
        var byEnd = await ResolveAsync("route", "winterswijk");
        var byLine = await ResolveAsync("route", "re 7500");

        var route = Assert.Single(byEnd.Matches);
        Assert.Equal(ZutphenWinterswijk, route.Id);
        Assert.Equal(2, route.Trips);
        Assert.Equal("2025-05-03", route.LastTrip);
        Assert.Equal("Train", route.Type);
        // The other user has a route with the same line number; it is not offered.
        Assert.Equal(ArnhemZutphen, Assert.Single(byLine.Matches).Id);
    }

    [Fact]
    public async Task ARegionComesWithItsPath()
    {
        var result = await ResolveAsync("region", "gelder");

        var region = Assert.Single(result.Matches);
        Assert.Equal("Netherlands › Gelderland", region.Detail);
        Assert.Equal("region", region.Type);
        Assert.Equal("🇳🇱", region.Flag);
    }

    [Fact]
    public async Task APropertyKeyShowsItsCommonValues()
    {
        var result = await ResolveAsync("tag", "materi");

        var key = Assert.Single(result.Matches);
        Assert.Equal("property", result.Kind);
        Assert.Equal("Materieel", key.Name);
        Assert.Equal(2, key.Trips);
        Assert.Equal(2, key.DistinctValues);
        Assert.Contains("VIRM (1)", key.CommonValues);
    }

    [Fact]
    public async Task NothingFoundSaysWhatToTry()
    {
        var result = await ResolveAsync("station", "Atlantis");

        Assert.Empty(result.Matches);
        Assert.Contains("shorter", result.Hint);
    }

    [Fact]
    public async Task AnUnknownKindNamesTheKinds()
    {
        var error = await Assert.ThrowsAsync<McpException>(() => ResolveAsync("city", "Arnhem"));

        Assert.Contains("station", error.Message);
    }

    [Fact]
    public async Task ACallWithoutAUserIsRefused()
    {
        var context = await SeedAsync();
        var tools = await OverviewToolsAsync(context);

        await Assert.ThrowsAsync<McpException>(() => tools.GetProfile(null));
        await Assert.ThrowsAsync<McpException>(() => tools.GetProfile(new System.Security.Claims.ClaimsPrincipal()));
    }
}
