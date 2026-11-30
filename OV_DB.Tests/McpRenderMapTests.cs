#nullable disable
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using OV_DB.Mcp;
using OV_DB.Mcp.Rendering;
using OV_DB.Mcp.Tools;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Models;
using static OV_DB.Tests.McpTestData;

namespace OV_DB.Tests;

/// <summary>
/// What goes into a diagram, before any pixel is drawn: the right lines, only the stations the
/// picture may show, and the facts (times, visit levels) attached to the right places.
/// </summary>
public class McpDiagramDataTests
{
    private static async Task<(DiagramDataService Data, OVDBDatabaseContext Context)> SetUpAsync()
    {
        var context = await SeedAsync();
        var matcher = await MatcherAsync(context);
        return (new DiagramDataService(context, new TripQueryService(context, matcher, new MatcherWarmupQueue()), matcher, new MatcherWarmupQueue(),
            new OsmLineReader(OsmTestData.Service(OsmTestData.Overpass()), matcher)), context);
    }

    [Fact]
    public async Task TripsDrawEachRouteOnce_InItsTypesColour()
    {
        var (data, _) = await SetUpAsync();

        var subject = await data.ForTripsAsync(Me, null, dutch: false, default);

        // Eight trips on five routes: five lines, not eight.
        Assert.Equal(5, subject.Request.Lines.Count);
        Assert.Equal(5, subject.Routes);
        Assert.Equal(8, subject.Trips);
        Assert.Equal(4, subject.Request.Lines.Count(l => l.Colour == "#FFCC00"));
        Assert.Single(subject.Request.Lines, l => l.Colour == "#CC0000");
        Assert.Contains(subject.Request.Legend, entry => entry.Label == "Train" && entry.LineColour == "#FFCC00");
        Assert.Contains(subject.Request.Legend, entry => entry.Label == "Tram");
    }

    [Fact]
    public async Task OnlyTheUsersOwnVisitedStationsAreDrawn_AndOnlyThoseOnTheLines()
    {
        var (data, _) = await SetUpAsync();

        var everything = await data.ForTripsAsync(Me, null, dutch: false, default);
        var tramOnly = await data.ForTripsAsync(Me, new TripFilter { RouteTypes = [Tram] }, dutch: false, default);

        // Lichtenvoorde lies on a drawn line, but only someone else visited it; Hengelo is nowhere near.
        Assert.Equal(["Arnhem Centraal", "Dieren", "Utrecht Centraal", "Winterswijk", "Zutphen"],
            everything.Request.Stations.Where(s => s.Style != DiagramStationStyle.Plain).Select(s => s.Name).Order());
        // The tram runs from Utrecht Centraal: the other visited stations are not on it. Its far end is
        // no railway station, so it is named after the route's own end — a tram is not a train.
        Assert.Equal(["Utrecht Centraal", "P+R Science Park"], tramOnly.Request.Stations.Select(s => s.Name));
        Assert.Equal(DiagramStationStyle.Plain, tramOnly.Request.Stations[1].Style);
        // Its Utrecht end is not named twice: the visited station is already there.
        Assert.DoesNotContain(everything.Request.Stations, s => s.Style == DiagramStationStyle.Plain && s.Name == "Utrecht Centraal");
    }

    [Fact]
    public async Task StationsWhereTheUserGotOnOrOffAreLabelledFirst()
    {
        var (data, _) = await SetUpAsync();

        var subject = await data.ForTripsAsync(Me, null, dutch: false, default);

        var arnhem = subject.Request.Stations.Single(s => s.Name == "Arnhem Centraal");
        var dieren = subject.Request.Stations.Single(s => s.Name == "Dieren");
        Assert.Equal(DiagramStationStyle.GotOnOff, arnhem.Style);
        Assert.Equal(DiagramStationStyle.Stopped, dieren.Style);
        Assert.True(arnhem.Priority < dieren.Priority);
        // Among the got-on/off stations, the one more routes meet at comes first.
        Assert.True(arnhem.Priority < subject.Request.Stations.Single(s => s.Name == "Winterswijk").Priority);
    }

    [Fact]
    public async Task NothingMatchingIsSaid_NotDrawnAsABlank()
    {
        var (data, _) = await SetUpAsync();

        var error = await Assert.ThrowsAsync<McpException>(() => data.ForTripsAsync(Me, new TripFilter { From = "1999-01-01", To = "1999-12-31" }, false, default));

        Assert.Contains("nothing to draw", error.Message);
        await Assert.ThrowsAsync<McpException>(() => data.ForTripsAsync(Someone, new TripFilter { Routes = [UtrechtArnhem] }, false, default));
    }

    [Fact]
    public async Task AJourneyNumbersItsLegsAndPutsTheTimesAtTheStations()
    {
        var (data, _) = await SetUpAsync();

        var subject = await data.ForJourneyAsync(Me, "2025-05-03", null, dutch: false, default);

        Assert.Equal(["1", "2", "3"], subject.Request.Lines.Select(l => l.Badge));
        string TimesAt(string name) => subject.Request.Stations.Single(s => s.Name == name).Detail;
        // Left Utrecht 09:02; in Arnhem 09:38 to 09:51; in Zutphen 10:20 to 10:31; Winterswijk 11:15.
        // As stays: arrived and left again; the day's first departure and last arrival say which they are.
        Assert.Equal("dep 09:02", TimesAt("Utrecht Centraal"));
        Assert.Equal("09:38–09:51", TimesAt("Arnhem Centraal"));
        Assert.Equal("10:20–10:31", TimesAt("Zutphen"));
        Assert.Equal("arr 11:15", TimesAt("Winterswijk"));
        Assert.All(subject.Request.Stations, station => Assert.True(station.MustLabel));
        Assert.Equal(4, subject.Request.Stations.Count);
    }

    [Fact]
    public async Task ASingleLegHasNoKnownDirection_SoItsEndsCarryNoTimes()
    {
        var (data, _) = await SetUpAsync();

        var subject = await data.ForJourneyAsync(Me, null, [6], dutch: false, default);

        Assert.Equal(["Arnhem Centraal", "Oberhausen Hbf"], subject.Request.Stations.Select(s => s.Name).Order());
        Assert.All(subject.Request.Stations, station => Assert.Null(station.Detail));
    }

    [Fact]
    public async Task AnEndWithoutAStationFallsBackToTheRoutesOwnName()
    {
        var (data, _) = await SetUpAsync();

        // The tram's far end has no railway station; the route calls it "P+R Science Park".
        var subject = await data.ForJourneyAsync(Me, null, [7], dutch: false, default);

        Assert.Contains(subject.Request.Stations, s => s.Name == "P+R Science Park");
        Assert.Contains(subject.Request.Stations, s => s.Name == "Utrecht Centraal");
    }

    [Fact]
    public async Task StationsAreColouredByTheUsersOwnRecord_AndTheirLinesAreCutToTheArea()
    {
        var (data, _) = await SetUpAsync();

        var subject = await data.ForStationsAsync(Me, [Arnhem, Dieren, Lichtenvoorde, 424242], default);

        DiagramStationStyle StyleOf(string name) => subject.Request.Stations.Single(s => s.Name == name).Style;
        Assert.Equal(DiagramStationStyle.GotOnOff, StyleOf("Arnhem Centraal"));
        Assert.Equal(DiagramStationStyle.Stopped, StyleOf("Dieren"));
        // A line passes it, and someone else has been: for this user it is still not visited.
        Assert.Equal(DiagramStationStyle.NotVisited, StyleOf("Lichtenvoorde-Groenlo"));
        Assert.Contains(subject.Notes, note => note.Contains("424242"));

        // Arnhem–Oberhausen runs 90 km south-east; none of that may stretch the picture.
        Assert.NotEmpty(subject.Request.Lines);
        Assert.All(subject.Request.Lines.SelectMany(l => l.Points), point =>
        {
            Assert.InRange(point.Lon, 5.4, 7.1);
            Assert.InRange(point.Lat, 51.8, 52.2);
        });
    }

    [Fact]
    public async Task AStationsDiagramNeedsStations()
    {
        var (data, _) = await SetUpAsync();

        await Assert.ThrowsAsync<McpException>(() => data.ForStationsAsync(Me, [], default));
        await Assert.ThrowsAsync<McpException>(() => data.ForStationsAsync(Me, [424242], default));
        await Assert.ThrowsAsync<McpException>(() => data.ForStationsAsync(Me, Enumerable.Range(1, DiagramDataService.MaxStations + 1).ToArray(), default));
    }
}

public class McpRenderMapToolTests
{
    /// <summary>Stands in for the drawing: remembers what it was asked and how often.</summary>
    private sealed class RecordingRenderer : IDiagramRenderer
    {
        public List<DiagramRequest> Requests { get; } = [];

        public DiagramResult Render(DiagramRequest request)
        {
            Requests.Add(request);
            return new DiagramResult([0x89, 0x50, 0x4E, 0x47], 800, 600,
                request.Stations.Take(2).Select(s => new DiagramLabel(s.Name, 0, 0, 10, 10)).ToList(), request.Stations.Count);
        }
    }

    private static async Task<(MapTools Tools, RecordingRenderer Renderer, OVDBDatabaseContext Context)> SetUpAsync()
    {
        var context = await SeedAsync();
        var matcher = await MatcherAsync(context);
        var data = new DiagramDataService(context, new TripQueryService(context, matcher, new MatcherWarmupQueue()), matcher, new MatcherWarmupQueue(),
            new OsmLineReader(OsmTestData.Service(OsmTestData.Overpass()), matcher));
        var renderer = new RecordingRenderer();
        return (new MapTools(context, data, renderer, new DiagramCache(TimeProvider.System), Lookups(context)), renderer, context);
    }

    [Fact]
    public async Task TheResultIsAnImageAndWhatItShows()
    {
        var (tools, _, _) = await SetUpAsync();

        var result = await tools.RenderMap(As(Me), "trips");

        var image = Assert.IsType<ImageContentBlock>(result.Content[0]);
        Assert.Equal("image/png", image.MimeType);
        var text = Assert.IsType<TextContentBlock>(result.Content[1]).Text;
        Assert.Contains("\"subject\":\"trips\"", text);
        Assert.Contains("\"routes\":5", text);
        Assert.Contains("\"stations_drawn\":6", text);
        Assert.Contains("\"stations_labelled\":2", text);
        Assert.Contains("Train", text);
    }

    [Fact]
    public async Task SizeAndThemeReachTheRenderer()
    {
        var (tools, renderer, _) = await SetUpAsync();

        await tools.RenderMap(As(Me), "journey", date: "2025-05-03", size: "large", theme: "dark");
        await tools.RenderMap(As(Me), "stations", station_ids: [Arnhem]);

        Assert.Equal(DiagramRequest.MaxPixelBudget, renderer.Requests[0].PixelBudget);
        Assert.True(renderer.Requests[0].Dark);
        Assert.Equal(DiagramRequest.DefaultPixelBudget, renderer.Requests[1].PixelBudget);
        Assert.False(renderer.Requests[1].Dark);
    }

    [Fact]
    public async Task AskingAgainIsFree_UntilTheDataChanges()
    {
        var (tools, renderer, context) = await SetUpAsync();
        var filter = new TripFilter { RouteTypes = [Train] };

        var first = await tools.RenderMap(As(Me), "trips", filter);
        var again = await tools.RenderMap(As(Me), "trips", new TripFilter { RouteTypes = [Train] });
        Assert.Single(renderer.Requests);
        Assert.Same(first, again);

        // A different question, and someone else asking the same one, are not served from it.
        await tools.RenderMap(As(Me), "trips", filter, theme: "dark");
        await Assert.ThrowsAsync<McpException>(() => tools.RenderMap(As(Someone), "trips", filter));
        Assert.Equal(2, renderer.Requests.Count);

        context.RouteInstances.Add(new RouteInstance { RouteInstanceId = 500, RouteId = UtrechtArnhem, Date = new DateTime(2026, 1, 1) });
        await context.SaveChangesAsync();
        await tools.RenderMap(As(Me), "trips", filter);
        Assert.Equal(3, renderer.Requests.Count);
    }

    [Theory]
    [InlineData("map", null, null)]
    [InlineData("trips", "huge", null)]
    [InlineData("trips", null, "sepia")]
    public async Task UnknownChoicesNameTheChoices(string subject, string size, string theme)
    {
        var (tools, renderer, _) = await SetUpAsync();

        await Assert.ThrowsAsync<McpException>(() => tools.RenderMap(As(Me), subject, size: size, theme: theme));

        Assert.Empty(renderer.Requests);
    }
}
