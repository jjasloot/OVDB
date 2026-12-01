using OV_DB.Mcp.Rendering;
using OV_DB.Services;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static OV_DB.Mcp.Rendering.DiagramStationStyle;

namespace OV_DB.Tests;

/// <summary>
/// render_map's picture is read by a model, and a model does not squint: two labels printed over
/// each other, or a station that quietly lost its name, are simply read wrong. So the layout
/// promises are pinned here - canvas size, which stations are named, that names never collide -
/// rather than how the picture looks. For that, set OVDB_DIAGRAM_PREVIEW_DIR and look.
/// </summary>
public class McpDiagramRendererTests
{
    private sealed class TestFontLoader : IFontLoader
    {
        public FontCollection FontCollection { get; } = Load();

        private static FontCollection Load()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                var candidate = Path.Combine(directory.FullName, "OV_DB", "Assets", "Fonts", "Ubuntu-Regular.ttf");
                if (File.Exists(candidate))
                {
                    var collection = new FontCollection();
                    collection.Add(candidate);
                    return collection;
                }
                directory = directory.Parent;
            }
            throw new FileNotFoundException("Could not locate Ubuntu-Regular.ttf from the test output directory.");
        }
    }

    private static readonly DiagramRenderer Renderer = new(new TestFontLoader());

    private const string Red = "#d6262d", Blue = "#1f6fd1";

    private static DiagramStation Station(string name, double lon, double lat, DiagramStationStyle style = Stopped,
        int priority = 5, bool must = false, string? detail = null) =>
        new(name, lat, lon, style, priority, must, detail);

    private static DiagramLine Line(string colour, params (double Lon, double Lat)[] points) =>
        new(points.Select(p => new DiagramPoint(p.Lon, p.Lat)).ToList(), colour);

    private static DiagramResult Render(IReadOnlyList<DiagramLine> lines, IReadOnlyList<DiagramStation> stations,
        IReadOnlyList<DiagramLegendEntry>? legend = null, int budget = DiagramRequest.DefaultPixelBudget, bool dark = false,
        string? preview = null)
    {
        var result = Renderer.Render(new DiagramRequest(lines, stations, legend ?? [], budget, dark));
        var directory = Environment.GetEnvironmentVariable("OVDB_DIAGRAM_PREVIEW_DIR");
        if (preview != null && !string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, $"diagram-{preview}.png"), result.Png);
        }
        return result;
    }

    /// <summary>Two stations on opposite corners of a box centred on the Netherlands, sized in kilometres.</summary>
    private static List<DiagramStation> Corners(double widthKm, double heightKm)
    {
        const double lat = 52.0, lon = 5.5;
        var halfLon = widthKm / 2 / (111.32 * Math.Cos(lat * Math.PI / 180));
        var halfLat = heightKm / 2 / 110.57;
        return [Station("Zuidwest", lon - halfLon, lat - halfLat, GotOnOff, 0), Station("Noordoost", lon + halfLon, lat + halfLat, GotOnOff, 0)];
    }

    /// <summary>
    /// Forty stations packed into a small patch, with a line running through to two towns further
    /// out: a city centre on a regional view, which is where labels really do fight for room.
    /// </summary>
    private static (List<DiagramLine> Lines, List<DiagramStation> Stations) Crowd(double patchDegrees, bool everyoneMustLabel = false)
    {
        var random = new Random(20261129);
        var stations = new List<DiagramStation>();
        for (var i = 0; i < 40; i++)
        {
            var must = everyoneMustLabel || i % 5 == 0;
            stations.Add(Station($"Halte {i + 1}", 5.11 + random.NextDouble() * patchDegrees, 52.09 + random.NextDouble() * patchDegrees * 0.6,
                must ? GotOnOff : Stopped, priority: i, must: must));
        }
        stations.Add(Station("Woerden", 4.892, 52.085, GotOnOff, 0));
        stations.Add(Station("Amersfoort Centraal", 5.374, 52.153, GotOnOff, 0));
        var through = new[] { (4.892, 52.085) }.Concat(stations.Take(10).Select(s => (s.Lon, s.Lat))).Append((5.374, 52.153)).ToArray();
        var legend = new List<DiagramLine> { Line(Red, through), Line(Blue, stations.Skip(10).Take(8).Select(s => (s.Lon, s.Lat)).ToArray()) };
        return (legend, stations);
    }

    private static bool Overlap(DiagramLabel a, DiagramLabel b) =>
        a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    private static void AssertNoOverlapAndOnCanvas(DiagramResult result)
    {
        for (var i = 0; i < result.Labels.Count; i++)
        {
            var label = result.Labels[i];
            Assert.True(label.Width > 0 && label.Height > 0, $"'{label.Station}' has an empty box");
            Assert.True(label.X >= 0 && label.Y >= 0 && label.X + label.Width <= result.Width && label.Y + label.Height <= result.Height,
                $"'{label.Station}' leaves the canvas");
            for (var j = i + 1; j < result.Labels.Count; j++)
            {
                Assert.False(Overlap(label, result.Labels[j]), $"'{label.Station}' overlaps '{result.Labels[j].Station}'");
            }
        }
    }

    // An image costs the model tokens by its area, so the budget is a promise to whoever pays for
    // them: never more than asked, never more than the cap, and not a postage stamp either.
    [Theory]
    [InlineData(1, DiagramRenderer.MinPixelBudget)]
    [InlineData(120_000, 120_000)]
    [InlineData(DiagramRequest.DefaultPixelBudget, DiagramRequest.DefaultPixelBudget)]
    [InlineData(1_000_000, 1_000_000)]
    [InlineData(DiagramRequest.MaxPixelBudget, DiagramRequest.MaxPixelBudget)]
    [InlineData(int.MaxValue, DiagramRequest.MaxPixelBudget)]
    public void TheCanvasUsesTheBudget_AndNeverMoreThanTheCap(int asked, int expected)
    {
        var result = Render([], Corners(120, 90), budget: asked);

        var area = result.Width * result.Height;
        Assert.True(area <= expected, $"{result.Width}×{result.Height} is over {expected}");
        Assert.True(area >= expected * 0.98, $"{result.Width}×{result.Height} wastes the budget of {expected}");
    }

    // "Size follows the subject": the canvas is the subject's shape plus the same padding all
    // round, so it is a little squarer than the subject itself but leans the same way.
    [Theory]
    [InlineData(100, 100, 0.95, 1.05)]
    [InlineData(200, 100, 1.6, 2.0)]
    [InlineData(100, 200, 0.5, 0.63)]
    [InlineData(150, 100, 1.3, 1.5)]
    public void TheCanvasTakesTheSubjectsAspectRatio(double widthKm, double heightKm, double atLeast, double atMost)
    {
        var result = Render([], Corners(widthKm, heightKm));

        Assert.InRange((double)result.Width / result.Height, atLeast, atMost);
    }

    // The case from the design: a long east-west journey must not come out as a mostly empty 800×600.
    [Fact]
    public void ALongEastWestJourneyGetsAWideCanvas()
    {
        var stations = new List<DiagramStation>
        {
            Station("Amsterdam Centraal", 4.9003, 52.3789, GotOnOff, 0, must: true, detail: "07:00"),
            Station("Hannover Hbf", 9.7419, 52.3766, Plain, 1),
            Station("Berlin Hbf", 13.3695, 52.5251, GotOnOff, 0, must: true, detail: "13:22"),
        };
        var result = Render([Line(Red, (4.9003, 52.3789), (9.7419, 52.3766), (13.3695, 52.5251))], stations, preview: "east-west");

        Assert.True(result.Width > 950, $"{result.Width}×{result.Height} is not wide");
        Assert.True(result.Height < 500, $"{result.Width}×{result.Height} is not flat");
        Assert.True(result.Width * result.Height <= DiagramRequest.DefaultPixelBudget);
    }

    // A dead straight line has no height at all. Without the clamp its canvas would be a ribbon.
    [Theory]
    [InlineData(4.0, 52.0, 9.0, 52.0, DiagramRenderer.MaxAspectRatio)]
    [InlineData(5.0, 50.0, 5.0, 54.0, 1 / DiagramRenderer.MaxAspectRatio)]
    public void AnExtremeSubjectIsClampedToTheMaximumAspectRatio(double lon1, double lat1, double lon2, double lat2, double expected)
    {
        var result = Render([Line(Blue, (lon1, lat1), (lon2, lat2))], []);

        Assert.Equal(expected, (double)result.Width / result.Height, 0.02);
    }

    // The hard guarantee, on input built to break it: the patch is a handful of pixels across at
    // its tightest, and every label box the result reports must be clear of every other.
    [Theory]
    [InlineData(0.003)]
    [InlineData(0.02)]
    [InlineData(0.08)]
    public void NoTwoLabelsOverlap_EvenInACrowd(double patchDegrees)
    {
        var (lines, stations) = Crowd(patchDegrees);

        var result = Render(lines, stations, [new DiagramLegendEntry("Trein", Red), new DiagramLegendEntry("Tram", Blue)],
            preview: $"crowd-{patchDegrees}");

        AssertNoOverlapAndOnCanvas(result);
        // Otherwise this was not a crowd and the test proves nothing.
        Assert.True(result.Labels.Count < stations.Count, "every station got a label: the input is not crowded");
    }

    // MustLabel is how a journey's own stations (where you got on, changed, got off) stay named
    // however busy the picture is. Dropping one silently would make the picture lie by omission.
    [Theory]
    [InlineData(0.003)]
    [InlineData(0.02)]
    public void AMustLabelStationIsAlwaysLabelled_EvenInThatCrowd(double patchDegrees)
    {
        var (lines, stations) = Crowd(patchDegrees);

        var result = Render(lines, stations);

        var labelled = result.Labels.Select(l => l.Station).ToHashSet();
        Assert.All(stations.Where(s => s.MustLabel), s => Assert.Contains(s.Name, labelled));
    }

    // Both promises at once, at their worst: forty stations on top of each other that all insist
    // on a name, on the smallest canvas there is. The labels have to move out; none may overlap.
    [Fact]
    public void WhenEveryStationMustBeLabelled_AllAreAndStillNoneOverlap()
    {
        var (lines, stations) = Crowd(0.003, everyoneMustLabel: true);

        var result = Render(lines, stations, budget: DiagramRenderer.MinPixelBudget, preview: "crowd-all-must");

        AssertNoOverlapAndOnCanvas(result);
        var labelled = result.Labels.Select(l => l.Station).ToHashSet();
        Assert.All(stations.Where(s => s.MustLabel), s => Assert.Contains(s.Name, labelled));
    }

    // A section to import on track the user already has must still show: dashed on top, with the
    // user's route visible between the dashes.
    [Fact]
    public void ADashedLineIsDrawnOverTheUsersRoutes()
    {
        const string Orange = "#ff7f00", Grey = "#7a8a99";
        var points = new[] { (5.0, 52.0), (6.0, 52.0) };
        var result = Render([new DiagramLine([.. points.Select(p => new DiagramPoint(p.Item1, p.Item2))], Orange, Dashed: true), Line(Grey, points)],
            [Station("A", 5.0, 52.0, must: true), Station("B", 6.0, 52.0, must: true)], preview: "dash-over-route");

        using var image = Image.Load<Rgb24>(result.Png);
        int orange = 0, grey = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var p = image[x, y];
                orange += p.R > 220 && p.G is > 100 and < 160 && p.B < 60 ? 1 : 0;
                grey += Math.Abs(p.R - 0x7a) < 12 && Math.Abs(p.G - 0x8a) < 12 && Math.Abs(p.B - 0x99) < 12 ? 1 : 0;
            }
        }
        Assert.True(orange > 100, $"{orange} orange pixels");
        Assert.True(grey > 30, $"{grey} grey pixels");
    }

    // A label's halo hides the lines under it. A long name in the middle of a dense mesh would wipe
    // out a whole stretch (it hid Prague, once): a station that may go unnamed then does.
    [Fact]
    public void ALabelThatWouldHideALotOfLinesIsLeftOff_UnlessTheStationMustBeNamed()
    {
        var mesh = Enumerable.Range(0, 100).Select(i => Line(Blue, (5.0, 51.5 + i * 0.01), (7.0, 51.5 + i * 0.01))).ToList();
        var name = "Frankfurt (Main) Hauptbahnhof";

        var optional = Render(mesh, [Station(name, 6.0, 52.0)], preview: "label-over-mesh");
        var must = Render(mesh, [Station(name, 6.0, 52.0, must: true)]);
        var open = Render([Line(Blue, (5.0, 51.5), (7.0, 51.5)), Line(Blue, (5.0, 52.5), (7.0, 52.5))], [Station(name, 6.0, 52.0)]);

        Assert.DoesNotContain(optional.Labels, l => l.Station == name);
        Assert.Contains(must.Labels, l => l.Station == name);
        Assert.Contains(open.Labels, l => l.Station == name);
    }

    // The same over a city's cluster of stations with hardly a line drawn: a long name would sit on
    // places the user has been.
    [Fact]
    public void ALabelThatWouldCoverSeveralStationsIsLeftOff_UnlessTheStationMustBeNamed()
    {
        var name = "Frankfurt (Main) Hauptbahnhof";
        var cluster = (from column in Enumerable.Range(0, 21)
                       from row in Enumerable.Range(0, 21)
                       where !(column == 10 && row == 10)
                       select Station($"S{column}-{row}", 5.8 + column * 0.02, 51.98 + row * 0.002, priority: 9)).ToList();

        var optional = Render([], [Station(name, 6.0, 52.0, priority: 0), .. cluster], preview: "label-over-cluster");
        var must = Render([], [Station(name, 6.0, 52.0, priority: 0, must: true), .. cluster]);

        Assert.DoesNotContain(optional.Labels, l => l.Station == name);
        Assert.Contains(must.Labels, l => l.Station == name);
    }

    // An empty picture would be handed to the model as if it were an answer; the tool must be
    // able to tell "nothing to draw" from "drew it".
    [Fact]
    public void NothingToDrawIsAnError()
    {
        Assert.Throws<ArgumentException>(() => Renderer.Render(new DiagramRequest([], [], [])));
        // A line needs two points to be a line.
        Assert.Throws<ArgumentException>(() => Renderer.Render(new DiagramRequest([Line(Red, (5.0, 52.0))], [], [])));
    }

    // One point has no extent to fit a projection to; it used to be the classic divide-by-zero.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASingleStationStillDraws(bool mustLabel)
    {
        var result = Render([], [Station("Zürich HB", 8.5402, 47.3782, GotOnOff, 0, mustLabel, "12:02")], preview: "single");

        Assert.Equal(1, result.StationsDrawn);
        Assert.Equal("Zürich HB", Assert.Single(result.Labels).Station);
        Assert.InRange((double)result.Width / result.Height, 0.95, 1.05);
        using var image = Image.Load<Rgba32>(result.Png);
        var canvas = image[1, 1];
        var drawn = 0;
        image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y++)
            {
                foreach (var pixel in rows.GetRowSpan(y))
                {
                    if (pixel != canvas)
                    {
                        drawn++;
                    }
                }
            }
        });
        Assert.True(drawn > 200, "the canvas is blank");
    }

    // Stations that coincide (the same stop imported twice) are the other way to have no extent.
    [Fact]
    public void StationsOnTheSameSpotStillDraw()
    {
        var result = Render([Line(Red, (5.11, 52.09), (5.11, 52.09))],
            [Station("Utrecht Centraal", 5.11, 52.09, GotOnOff, 0, must: true), Station("Utrecht CS", 5.11, 52.09, Stopped, 1, must: true)]);

        Assert.Equal(2, result.StationsDrawn);
        Assert.Equal(2, result.Labels.Count);
        AssertNoOverlapAndOnCanvas(result);
    }

    // The tool caches by request, and a cache is only honest if rendering is a pure function. The
    // renderer is also a singleton, so the same must hold when requests overlap in time.
    [Fact]
    public void TheSameRequestGivesTheSameBytes_AlsoWhenRenderedConcurrently()
    {
        var (lines, stations) = Crowd(0.02);
        var legend = new List<DiagramLegendEntry> { new("Trein", Red), new("Gepland", Blue, Dashed: true), new("Gestopt", Station: Stopped) };
        var request = new DiagramRequest(lines, stations, legend);

        var first = Renderer.Render(request);
        var again = Renderer.Render(request);
        var concurrent = new byte[8][];
        Parallel.For(0, concurrent.Length, i => concurrent[i] = Renderer.Render(request).Png);

        Assert.Equal(first.Png, again.Png);
        Assert.Equal(first.Labels, again.Labels);
        Assert.All(concurrent, png => Assert.Equal(first.Png, png));
    }

    // The bytes go out as MCP image content with the size next to them: both have to be true.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOutputIsAPngOfTheReportedSize(bool dark)
    {
        var (lines, stations) = Crowd(0.08);

        var result = Render(lines, stations, dark: dark, preview: dark ? "dark" : "light");

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, result.Png.Take(8).ToArray());
        using var image = Image.Load<Rgba32>(result.Png);
        Assert.Equal(result.Width, image.Width);
        Assert.Equal(result.Height, image.Height);
        // A plain canvas and nothing else behind the drawing: off-white, or near-black.
        var canvas = image[1, 1];
        Assert.Equal(255, canvas.A);
        Assert.True(dark ? canvas.R < 40 && canvas.G < 40 && canvas.B < 40 : canvas.R > 240 && canvas.G > 240 && canvas.B > 240,
            $"canvas is {canvas}");
    }

    // "At country scale only the labelled ones get a dot": 150 stops along 300 km would be a
    // string of beads hiding the line. Closer in, the same stops are the picture.
    [Theory]
    [InlineData(300, false)]
    [InlineData(60, true)]
    public void AWideViewOnlyDotsTheStationsItLabels(double lengthKm, bool everyStationGetsADot)
    {
        var degrees = lengthKm / (111.32 * Math.Cos(52 * Math.PI / 180));
        var stations = Enumerable.Range(0, 150)
            .Select(i => Station($"Halte {i + 1}", 4.0 + degrees * i / 149, 52.0 + 0.3 * Math.Sin(i / 20.0), Stopped, priority: i % 10))
            .ToList();
        stations[0] = stations[0] with { MustLabel = true };
        stations[149] = stations[149] with { MustLabel = true };
        var line = Line(Red, stations.Select(s => (s.Lon, s.Lat)).ToArray());

        var result = Render([line], stations, preview: $"dots-{lengthKm}km");

        AssertNoOverlapAndOnCanvas(result);
        Assert.True(result.Labels.Count < stations.Count, "the stops are too far apart to compete for room");
        Assert.Equal(everyStationGetsADot ? stations.Count : result.Labels.Count, result.StationsDrawn);
        Assert.Equal(lengthKm < DiagramRenderer.AllDotsBelowKm, everyStationGetsADot);
    }

    // Orientation comes from station names alone, and half of those have an umlaut in them. The
    // one font that ships has to carry them: a missing glyph would be a box in the name.
    [Fact]
    public void NonAsciiStationNamesRender()
    {
        string[] names = ["München Hbf", "Köln Messe/Deutz", "Zürich HB", "Győr", "Besançon-Viotte", "Malmö C"];
        var stations = names.Select((name, i) => Station(name, 5.0 + i * 0.5, 50.0 + (i % 2) * 0.4, GotOnOff, i, must: true)).ToList();

        var result = Render([Line(Red, stations.Select(s => (s.Lon, s.Lat)).ToArray())], stations, preview: "non-ascii");

        Assert.Equal(names, result.Labels.Select(l => l.Station));
        var font = new TestFontLoader().FontCollection.Families.First().CreateFont(12);
        Assert.All(string.Concat(names).Distinct(), character =>
            Assert.True(font.TryGetGlyphs(new SixLabors.Fonts.Unicode.CodePoint(character), out var glyphs) && glyphs.Count > 0
                && glyphs[0].GlyphMetrics.GlyphType != GlyphType.Fallback, $"no glyph for '{character}'"));
        // And the umlaut reaches the picture: ü and u are not drawn alike.
        var plain = Render([], [Station("Zurich HB", 8.54, 47.38, GotOnOff, 0, must: true)]);
        var umlaut = Render([], [Station("Zürich HB", 8.54, 47.38, GotOnOff, 0, must: true)]);
        Assert.NotEqual(plain.Png, umlaut.Png);
    }

    // A journey's stations carry their times on a second line; that line belongs to the label, so
    // nothing else may be put on it.
    [Fact]
    public void TheDetailLineIsPartOfTheLabelsBox()
    {
        var without = Assert.Single(Render([], [Station("Arnhem Centraal", 5.9, 51.985, GotOnOff, 0, must: true)]).Labels);
        var with = Assert.Single(Render([], [Station("Arnhem Centraal", 5.9, 51.985, GotOnOff, 0, must: true, detail: "09:51 / 10:01")]).Labels);
        var wideDetail = Assert.Single(Render([], [Station("Ede", 5.67, 52.04, GotOnOff, 0, must: true, detail: "aankomst 09:39, vertrek 09:41")]).Labels);
        var ede = Assert.Single(Render([], [Station("Ede", 5.67, 52.04, GotOnOff, 0, must: true)]).Labels);

        Assert.True(with.Height > without.Height + 8, "the detail line adds no height");
        Assert.Equal(without.Width, with.Width);
        Assert.True(wideDetail.Width > ede.Width, "a detail wider than the name does not widen the box");
    }

    // The legend and a full set of styles, lines and badges in one picture: mostly here so there
    // is something representative to look at in the preview directory, in both themes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AJourneyWithBadgesLegendAndEveryStationStyleRenders(bool dark)
    {
        var stations = new List<DiagramStation>
        {
            Station("Utrecht Centraal", 5.1100, 52.0890, GotOnOff, 0, must: true, detail: "09:14"),
            Station("Driebergen-Zeist", 5.2790, 52.0600, Passed, 4),
            Station("Veenendaal-De Klomp", 5.5740, 52.0460, Passed, 4),
            Station("Ede-Wageningen", 5.6720, 52.0280, Stopped, 3),
            Station("Arnhem Centraal", 5.9010, 51.9850, GotOnOff, 0, must: true, detail: "09:51 / 10:01"),
            Station("Zevenaar", 6.0720, 51.9230, Plain, 3),
            Station("Doetinchem", 6.2960, 51.9580, Plain, 3),
            Station("Winterswijk", 6.7180, 51.9690, GotOnOff, 0, must: true, detail: "10:58"),
            Station("Enschede", 6.8900, 52.2220, NotVisited, 5),
        };
        var lines = new List<DiagramLine>
        {
            new(stations.Take(5).Select(s => new DiagramPoint(s.Lon, s.Lat)).ToList(), Red, Badge: "1"),
            new(stations.Skip(4).Take(4).Select(s => new DiagramPoint(s.Lon, s.Lat)).ToList(), "#e08a00", Badge: "2"),
            new(stations.Skip(7).Take(2).Select(s => new DiagramPoint(s.Lon, s.Lat)).ToList(), Blue, Dashed: true),
        };
        var legend = new List<DiagramLegendEntry>
        {
            new("1 · IC Utrecht – Arnhem", Red), new("2 · Arriva Arnhem – Winterswijk", "#e08a00"), new("Gepland", Blue, Dashed: true),
            new("In- of uitgestapt", Station: GotOnOff), new("Gestopt", Station: Stopped), new("Gepasseerd", Station: Passed),
            new("Nooit geweest", Station: NotVisited),
        };

        var result = Render(lines, stations, legend, dark: dark, preview: dark ? "journey-dark" : "journey-light");

        AssertNoOverlapAndOnCanvas(result);
        Assert.Equal(stations.Count, result.StationsDrawn);
        Assert.Equal(stations.Count, result.Labels.Count);
    }
}
