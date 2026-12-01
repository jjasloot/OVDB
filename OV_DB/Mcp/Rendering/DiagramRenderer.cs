#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using OV_DB.Services;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace OV_DB.Mcp.Rendering;

/// <summary>
/// The drawing half of <c>render_map</c> (docs/mcp-server.md, "Images"): lines, stations, labels, a
/// scale bar and a legend on a plain canvas. Everything is laid out in pixels first - canvas size,
/// legend corner, which stations get a label and where - and only then drawn, so the result can
/// say exactly what is on the picture.
/// <para>
/// Two promises about labels. No two label boxes in a result overlap, ever. And a MustLabel station
/// gets a label for as long as there is room for one anywhere on the canvas: next to its dot if
/// possible, otherwise further out with a leader line back to it. Only when the canvas is full of
/// labels - or the station has no name - does the first promise win and the station go unlabelled.
/// </para>
/// <para>
/// Stateless apart from the font, which is read once: safe as a singleton, and the same request
/// always gives the same bytes.
/// </para>
/// </summary>
public sealed class DiagramRenderer(IFontLoader fontLoader) : IDiagramRenderer
{
    /// <summary>A smaller budget is raised to this: below it not even a handful of labels fit.</summary>
    public const int MinPixelBudget = 120_000;

    /// <summary>The canvas is never more elongated than this, either way (2.2:1 or 1:2.2).</summary>
    public const double MaxAspectRatio = 2.2;

    /// <summary>
    /// A subject whose bounding box is smaller than this, along its longer side, gets a dot for
    /// every station; a wider one only for the stations that got a label. Measured on the subject
    /// and not on the canvas, so the answer does not change with the pixel budget.
    /// </summary>
    public const double AllDotsBelowKm = 150;

    /// <summary>One station, or points that coincide, still get a view about this wide.</summary>
    public const double MinExtentMetres = 2_000;

    /// <summary>
    /// A subject that does have some spread is never magnified beyond this: two tram stops across
    /// a square fill the canvas, two entrances of one station do not.
    /// </summary>
    public const double MinSpreadMetres = 300;

    private const double CoincidentMetres = 5;

    // Room between the subject and the canvas edge. Labels hang off the outermost stations, so
    // this is more than a line alone would need; the bottom also holds the scale bar.
    private const float PadSide = 44, PadTop = 40, PadBottom = 46;

    private const float LineWidth = 3f, DashedLineWidth = 2.6f, CasingExtra = 3f;
    // A dash and a gap, in line widths, and the outline around each dash in pixels.
    private const float DashOn = 2.6f, DashOff = 1.7f, DashedOutline = 1.6f;
    private const float SimplifyTolerance = 0.7f;

    private const float NameSize = 11.5f, EmphasisSize = 13f, DetailSize = 10f;
    private const float BoldOffset = 0.5f;
    // How far from a label a line's centre can be and still touch its halo: half the line plus half the halo.
    private const float HaloReach = 3.2f;
    private const float LabelMargin = 2f, CanvasEdge = 3f, LabelGap = 3f;
    private const float MaxLabelWidth = 240f;
    /// <summary>
    /// A label that is not a must may lie over lines in at most this share of its box: its halo
    /// hides what is under it, and a long name over a dense spot (Prague, under "Frankfurt (Main)
    /// Hauptbahnhof") would wipe out a whole stretch of the picture. Better then no label.
    /// </summary>
    private const float MaxCoveredShare = 0.2f;
    /// <summary>
    /// …nor over more than this many other stations: a long box that is mostly empty can still lie
    /// on a city's whole cluster, and those are places the user has been.
    /// </summary>
    private const int MaxCoveredStations = 2;
    /// <summary>How far a label may move from its dot to get clear of the lines, with a leader drawn to it.</summary>
    private const float MaxLeaderReach = 60f;

    private const float LegendSize = 11f, LegendRowHeight = 17f, LegendPadding = 9f, LegendSample = 24f;
    private const float LegendMargin = 10f;
    private const int MaxLegendRows = 10;

    private const float BadgeRadius = 8.5f, BadgeSize = 11f;

    private const double EarthRadius = 6_378_137;

    private static readonly DrawingOptions Strokes = new()
    {
        // A line that crosses itself must not punch a hole in its own stroke.
        ShapeOptions = new ShapeOptions { IntersectionRule = IntersectionRule.NonZero }
    };

    private static readonly PngEncoder Encoder = new()
    {
        ColorType = PngColorType.Rgb,
        BitDepth = PngBitDepth.Bit8,
        CompressionLevel = PngCompressionLevel.DefaultCompression
    };

    private readonly Lazy<FontFamily> _family = new(() => fontLoader.FontCollection.Families.First());

    public DiagramResult Render(DiagramRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var lines = new List<LineShape>();
        foreach (var line in request.Lines ?? [])
        {
            if (line?.Points is null)
            {
                continue;
            }
            var points = line.Points.Where(p => IsUsable(p.Lon, p.Lat)).Select(p => Project(p.Lon, p.Lat)).ToArray();
            if (points.Length >= 2)
            {
                lines.Add(new LineShape(line, points));
            }
        }
        var stations = (request.Stations ?? []).Where(s => s is not null && IsUsable(s.Lon, s.Lat)).ToList();
        if (lines.Count == 0 && stations.Count == 0)
        {
            throw new ArgumentException("Nothing to draw: the request has no lines and no stations.", nameof(request));
        }

        var palette = request.Dark ? Palette.Dark : Palette.Light;
        var fonts = new FontSet(_family.Value);
        var budget = Math.Clamp(request.PixelBudget, MinPixelBudget, DiagramRequest.MaxPixelBudget);
        var bounds = Bounds.Of(lines, stations);
        var legend = MeasureLegend(request.Legend, fonts, budget);

        // Fit, then look for a legend corner that covers nothing. If every corner has content in
        // it, fit again with a band reserved along the top and put the legend there.
        var layout = Fit(bounds, budget, PadTop);
        var scene = Scene.Build(layout, lines, stations);
        var scaleBar = MeasureScaleBar(layout, fonts);
        Box? legendBox = null;
        if (legend is not null)
        {
            var (corner, covered) = PickLegendCorner(legend, layout, scene, scaleBar.Box);
            if (covered > 0)
            {
                var reserved = Fit(bounds, budget, PadTop + legend.Height + LegendMargin);
                var reservedScene = Scene.Build(reserved, lines, stations);
                var reservedBar = MeasureScaleBar(reserved, fonts);
                var (reservedCorner, reservedCovered) = PickLegendCorner(legend, reserved, reservedScene, reservedBar.Box);
                if (reservedCovered < covered)
                {
                    (layout, scene, scaleBar, corner) = (reserved, reservedScene, reservedBar, reservedCorner);
                }
            }
            legendBox = corner;
        }

        var allDots = layout.SubjectMetres < AllDotsBelowKm * 1000;
        var badges = PlaceBadges(scene, fonts);
        PlaceLabels(scene, layout, fonts, allDots, legendBox, scaleBar.Box, badges);

        using var image = new Image<Rgb24>(layout.Width, layout.Height, palette.Canvas.ToPixel<Rgb24>());
        image.Mutate(ctx =>
        {
            DrawLines(ctx, scene, palette);
            DrawLeaders(ctx, scene, palette);
            DrawDots(ctx, scene, palette);
            DrawBadges(ctx, badges, fonts, palette);
            DrawLabels(ctx, scene, fonts, palette);
            if (legend is not null && legendBox is { } box)
            {
                DrawLegend(ctx, legend, box, fonts, palette);
            }
            DrawScaleBar(ctx, scaleBar, fonts, palette);
        });

        using var stream = new MemoryStream();
        image.Save(stream, Encoder);

        var labels = scene.Nodes
            .Where(n => n.Label is not null)
            .Select(n => new DiagramLabel(n.Station.Name, n.Label!.Box.X, n.Label.Box.Y, n.Label.Box.W, n.Label.Box.H))
            .ToList();
        return new DiagramResult(stream.ToArray(), layout.Width, layout.Height, labels, scene.Nodes.Count(n => n.Dot));
    }

    // ---------------------------------------------------------------- projection and canvas

    private static bool IsUsable(double lon, double lat) =>
        double.IsFinite(lon) && double.IsFinite(lat) && Math.Abs(lon) <= 360 && Math.Abs(lat) <= 90;

    /// <summary>Web Mercator, in metres at the equator.</summary>
    private static Vec Project(double lon, double lat)
    {
        var clamped = Math.Clamp(lat, -85.05, 85.05) * Math.PI / 180d;
        return new Vec(EarthRadius * lon * Math.PI / 180d, EarthRadius * Math.Log(Math.Tan(Math.PI / 4 + clamped / 2)));
    }

    /// <summary>
    /// The canvas that the subject plus its padding fills exactly, with width × height equal to the
    /// budget; then the aspect ratio is clamped, which is the only case that leaves slack.
    /// </summary>
    private static Layout Fit(Bounds bounds, int budget, float padTop)
    {
        var centreX = (bounds.MinX + bounds.MaxX) / 2;
        var centreY = (bounds.MinY + bounds.MaxY) / 2;
        var centreLatitude = 2 * Math.Atan(Math.Exp(centreY / EarthRadius)) - Math.PI / 2;
        var groundPerMercator = Math.Cos(centreLatitude);

        var extentX = bounds.MaxX - bounds.MinX;
        var extentY = bounds.MaxY - bounds.MinY;
        var spread = Math.Max(extentX, extentY) * groundPerMercator;
        var minSpread = spread < CoincidentMetres ? MinExtentMetres : MinSpreadMetres;
        if (spread < minSpread)
        {
            extentX = extentY = minSpread / groundPerMercator;
        }

        double padX = PadSide * 2, padY = padTop + PadBottom;
        // (extentX·s + padX)(extentY·s + padY) = budget
        var a = extentX * extentY;
        var b = extentX * padY + extentY * padX;
        var c = padX * padY - budget;
        // The root written so that it also holds for a subject with no height or no width (a = 0).
        var scale = -2 * c / (b + Math.Sqrt(b * b - 4 * a * c));

        var width = extentX * scale + padX;
        var height = extentY * scale + padY;
        if (width / height > MaxAspectRatio)
        {
            width = Math.Sqrt(budget * MaxAspectRatio);
            height = budget / width;
            scale = (width - padX) / extentX;
        }
        else if (height / width > MaxAspectRatio)
        {
            height = Math.Sqrt(budget * MaxAspectRatio);
            width = budget / height;
            scale = (height - padY) / extentY;
        }

        var pixelWidth = (int)Math.Floor(width);
        var pixelHeight = (int)Math.Floor(height);
        return new Layout(
            pixelWidth, pixelHeight, scale, centreX, centreY,
            PadSide + (pixelWidth - padX) / 2,
            padTop + (pixelHeight - padY) / 2,
            groundPerMercator / scale,
            spread);
    }

    // ---------------------------------------------------------------- legend, scale bar, badges

    private static LegendLayout? MeasureLegend(IReadOnlyList<DiagramLegendEntry>? entries, FontSet fonts, int budget)
    {
        var usable = (entries ?? []).Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Label)).ToList();
        if (usable.Count == 0)
        {
            return null;
        }

        // The narrowest canvas this budget can give: the legend has to fit that.
        var narrowest = (float)Math.Sqrt(budget / MaxAspectRatio);
        var maxText = Math.Min(MaxLabelWidth, narrowest - 2 * LegendMargin - 2 * LegendPadding - LegendSample - 6);

        var rows = new List<LegendRow>();
        var shown = usable.Count > MaxLegendRows ? MaxLegendRows - 1 : usable.Count;
        foreach (var entry in usable.Take(shown))
        {
            var text = FitText(entry.Label, fonts.Legend, maxText, out var width);
            rows.Add(new LegendRow(entry, text, width));
        }
        if (shown < usable.Count)
        {
            var text = "+" + (usable.Count - shown).ToString(CultureInfo.InvariantCulture);
            rows.Add(new LegendRow(null, text, Measure(text, fonts.Legend)));
        }

        var boxWidth = (float)Math.Ceiling(LegendPadding * 2 + LegendSample + 6 + rows.Max(r => r.Width));
        var boxHeight = (float)Math.Ceiling(LegendPadding * 2 - 3 + rows.Count * LegendRowHeight);
        return new LegendLayout(rows, boxWidth, boxHeight);
    }

    /// <summary>The corner where the legend covers the least: line pixels and stations both count.</summary>
    private static (Box Corner, int Covered) PickLegendCorner(LegendLayout legend, Layout layout, Scene scene, Box scaleBar)
    {
        var right = layout.Width - LegendMargin - legend.Width;
        var bottom = layout.Height - LegendMargin - legend.Height;
        Box[] corners =
        [
            new(LegendMargin, LegendMargin, legend.Width, legend.Height),
            new(right, LegendMargin, legend.Width, legend.Height),
            new(right, bottom, legend.Width, legend.Height),
            new(LegendMargin, scaleBar.Y - 4 - legend.Height, legend.Width, legend.Height),
        ];

        var best = corners[0];
        var bestCovered = int.MaxValue;
        foreach (var corner in corners)
        {
            if (corner.Y < LegendMargin)
            {
                // A tall legend on a low canvas: above the scale bar there is no room for it.
                continue;
            }
            var area = corner.Grow(6);
            var covered = scene.Occupancy.Count(area) + 6 * scene.Nodes.Count(n => area.Contains(n.X, n.Y));
            if (covered < bestCovered)
            {
                (best, bestCovered) = (corner, covered);
            }
        }
        return (best, bestCovered);
    }

    private static ScaleBar MeasureScaleBar(Layout layout, FontSet fonts)
    {
        double[] rounds = [10, 20, 50, 100, 200, 500, 1_000, 2_000, 5_000, 10_000, 20_000, 50_000, 100_000, 200_000, 500_000, 1_000_000, 2_000_000, 5_000_000];
        var longest = Math.Clamp(layout.Width * 0.2, 70, 130);
        var metres = rounds[0];
        foreach (var round in rounds)
        {
            if (round / layout.MetresPerPixel <= longest)
            {
                metres = round;
            }
        }
        var length = (float)(metres / layout.MetresPerPixel);
        var text = metres >= 1000
            ? (metres / 1000).ToString("0", CultureInfo.InvariantCulture) + " km"
            : metres.ToString("0", CultureInfo.InvariantCulture) + " m";
        var textWidth = Measure(text, fonts.Scale);
        const float left = 14f;
        var baseline = layout.Height - 14f;
        var box = new Box(left - 4, baseline - 13, length + 6 + textWidth + 10, 20);
        return new ScaleBar(left, baseline, length, text, box);
    }

    /// <summary>
    /// A badge sits halfway along its line. If that is on top of a station or another badge it
    /// slides along the line, a little further each try, until it is clear.
    /// </summary>
    private static List<Badge> PlaceBadges(Scene scene, FontSet fonts)
    {
        var badges = new List<Badge>();
        // From the middle outwards: legs that share track (a there-and-back day) need room for every number.
        float[] fractions = [0.5f, 0.44f, 0.56f, 0.38f, 0.62f, 0.32f, 0.68f, 0.26f, 0.74f, 0.2f, 0.8f, 0.14f, 0.86f, 0.08f, 0.92f];
        foreach (var line in scene.Lines)
        {
            var text = line.Source.Badge?.Trim();
            if (string.IsNullOrEmpty(text) || line.Pixels.Length < 2)
            {
                continue;
            }
            if (text.Length > 14)
            {
                text = text[..14];
            }
            var textWidth = Measure(text, fonts.Badge);
            var halfWidth = Math.Max(BadgeRadius, textWidth / 2 + 4.5f);

            bool Free(Badge candidate)
            {
                var area = candidate.Box.Grow(2);
                return !scene.Nodes.Any(n => area.Intersects(n.DotBox)) && !badges.Any(b => area.Intersects(b.Box));
            }

            Badge? chosen = null;
            foreach (var fraction in fractions)
            {
                var at = PointAlong(line.Pixels, fraction);
                var candidate = new Badge(text, at.X, at.Y, halfWidth, textWidth);
                if (Free(candidate))
                {
                    chosen = candidate;
                    break;
                }
            }
            // No free spot on a short leg: the least crowded spot on the line itself. A number off its
            // line could belong to anything, so it is never moved away from it.
            chosen ??= fractions
                .Select(fraction => PointAlong(line.Pixels, fraction))
                .Select(at => new Badge(text, at.X, at.Y, halfWidth, textWidth))
                .OrderBy(candidate => badges.Count(b => candidate.Box.Grow(2).Intersects(b.Box)))
                .ThenBy(candidate => scene.Nodes.Count(n => candidate.Box.Grow(2).Intersects(n.DotBox)))
                .First();
            badges.Add(chosen);
        }
        return badges;
    }

    private static PointF PointAlong(PointF[] points, float fraction)
    {
        var total = 0f;
        for (var i = 1; i < points.Length; i++)
        {
            total += Vector2.Distance(points[i - 1], points[i]);
        }
        var target = total * fraction;
        for (var i = 1; i < points.Length; i++)
        {
            var segment = Vector2.Distance(points[i - 1], points[i]);
            if (target <= segment && segment > 0)
            {
                return Vector2.Lerp(points[i - 1], points[i], target / segment);
            }
            target -= segment;
        }
        return points[^1];
    }

    // ---------------------------------------------------------------- labels

    /// <summary>
    /// Greedy: MustLabel stations first, then by priority. Each station tries the positions around
    /// its dot and takes the one that crosses the fewest lines; a box is only ever accepted when
    /// it is clear of every box already placed, so no two labels can overlap.
    /// </summary>
    private static void PlaceLabels(Scene scene, Layout layout, FontSet fonts, bool allDots, Box? legend, Box scaleBar, List<Badge> badges)
    {
        var fixedObstacles = new List<Box> { scaleBar };
        if (legend is { } legendBox)
        {
            fixedObstacles.Add(legendBox);
        }
        var badgeBoxes = badges.Select(b => b.Box).ToList();
        var placed = new List<Box>();
        var dots = new List<Node>();
        // Leader lines drawn so far: no label may lie across one, or the name reads as its stop's.
        var leaders = new List<(Vector2 From, Vector2 To)>();
        foreach (var node in scene.Nodes)
        {
            // Wide views only draw the dots that end up labelled; MustLabel ones are known now.
            node.Dot = allDots || node.Station.MustLabel;
            if (node.Dot)
            {
                dots.Add(node);
            }
        }

        var maxWidth = Math.Min(MaxLabelWidth, layout.Width - 2 * (CanvasEdge + LabelMargin) - 8);
        var order = scene.Nodes
            .OrderBy(n => n.Station.MustLabel ? 0 : 1)
            .ThenBy(n => n.Station.Priority)
            .ThenBy(n => n.Order);

        foreach (var node in order)
        {
            if (string.IsNullOrWhiteSpace(node.Station.Name))
            {
                continue;
            }
            var must = node.Station.MustLabel;
            if (!node.Dot)
            {
                // Its dot is not on the picture yet. If the spot is taken, it stays off.
                var spot = node.DotBox.Grow(1);
                if (placed.Any(spot.Intersects) || fixedObstacles.Any(spot.Intersects) || badgeBoxes.Any(spot.Intersects)
                    || dots.Any(d => Vector2.Distance(new Vector2(d.X, d.Y), new Vector2(node.X, node.Y)) < d.Radius + node.Radius + 1)
                    || leaders.Any(l => SegmentHits(l.From, l.To, spot))
                    || StealsALabel(node))
                {
                    continue;
                }
            }

            var text = LabelText.Measure(node.Station, fonts, maxWidth);
            PlacedLabel? label = null;
            var bestCost = float.MaxValue;
            var bestCrossings = 0;
            foreach (var (box, align, penalty) in Candidates(node, text))
            {
                if (!IsFree(box, node, strictness: 0))
                {
                    continue;
                }
                var crossings = scene.Occupancy.Count(box.Grow(1));
                if (!must && (crossings > MaxCoveredShare * Occupancy.Cells(box.Grow(1))
                    || scene.Nodes.Count(other => !ReferenceEquals(other, node) && box.Contains(other.X, other.Y)) > MaxCoveredStations))
                {
                    continue;
                }
                // A name nearer another stop's square than its own is read as that stop's: on a
                // section of close stops it put the end's name on the stop before it. Never beside the
                // dot, then: a name that must be there goes further out, with a leader to its own dot.
                if (ReadsAsAnother(node, box, align, text))
                {
                    continue;
                }
                var cost = crossings + penalty;
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestCrossings = crossings;
                    label = new PlacedLabel(box, align, text, Leader: false);
                }
            }

            // Every spot beside the dot runs over a line: a clear one a little further out, with a
            // leader, reads better than text struck through.
            if (label is not null && bestCrossings > 0 && must && NearestClearBox(node, text, MaxLeaderReach) is { } clear)
            {
                var align = clear.X >= node.X ? TextAlign.Left : clear.Right <= node.X ? TextAlign.Right : TextAlign.Centre;
                label = new PlacedLabel(clear, align, text, Leader: true);
            }

            if (label is null && must)
            {
                // Nothing next to the dot: take the nearest free spot anywhere, first keeping clear
                // of everything, then of labels, legend and scale bar, at last of labels alone. Only
                // a canvas with no room left between its labels leaves a MustLabel station bare.
                for (var strictness = 0; strictness <= 2 && label is null; strictness++)
                {
                    if (NearestFreeBox(node, text, strictness) is { } box)
                    {
                        var align = box.X >= node.X ? TextAlign.Left : box.Right <= node.X ? TextAlign.Right : TextAlign.Centre;
                        label = new PlacedLabel(box, align, text, Leader: true);
                    }
                }
            }

            if (label is null)
            {
                continue;
            }
            if (label.Leader)
            {
                // Whoever is placed after this stays off the leader, as off any line and more so.
                var from = new Vector2(node.X, node.Y);
                var to = (Vector2)label.Box.NearestPoint(node.X, node.Y);
                scene.Occupancy.Mark(from, to);
                leaders.Add((from, to));
            }
            node.Label = label;
            placed.Add(label.Box);
            if (!node.Dot)
            {
                node.Dot = true;
                dots.Add(node);
            }
        }

        bool IsFree(Box box, Node self, int strictness)
        {
            if (box.X < CanvasEdge || box.Y < CanvasEdge || box.Right > layout.Width - CanvasEdge || box.Bottom > layout.Height - CanvasEdge)
            {
                return false;
            }
            var area = box.Grow(LabelMargin);
            foreach (var other in placed)
            {
                if (area.Intersects(other))
                {
                    return false;
                }
            }
            if (strictness <= 1)
            {
                foreach (var (from, to) in leaders)
                {
                    if (SegmentHits(from, to, area))
                    {
                        return false;
                    }
                }
                foreach (var obstacle in fixedObstacles)
                {
                    if (area.Intersects(obstacle))
                    {
                        return false;
                    }
                }
            }
            if (strictness == 0)
            {
                foreach (var dot in dots)
                {
                    if (!ReferenceEquals(dot, self) && area.Intersects(dot.DotBox))
                    {
                        return false;
                    }
                }
                foreach (var badge in badgeBoxes)
                {
                    if (area.Intersects(badge))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        // A free spot that crosses no line at all, within reach of the dot.
        Box? NearestClearBox(Node node, LabelText text, float reach)
        {
            const int step = 3;
            Box? best = null;
            var bestDistance = float.MaxValue;
            var clearance = node.Radius + LabelGap;
            for (var y = (int)Math.Max(CanvasEdge, node.Y - reach - text.Height); y <= node.Y + reach; y += step)
            {
                for (var x = (int)Math.Max(CanvasEdge, node.X - reach - text.Width); x <= node.X + reach; x += step)
                {
                    var box = new Box(x, y, text.Width, text.Height);
                    var distance = box.DistanceTo(node.X, node.Y);
                    if (distance < clearance || distance > reach || distance >= bestDistance
                        || !IsFree(box, node, strictness: 0) || scene.Occupancy.Count(box.Grow(1)) > 0
                        || !LeaderIsClear(node, box, strictness: 0)
                        || (!HasLeader(node, box) && ReadsAsAnother(node, box, AlignFor(box, node), text)))
                    {
                        continue;
                    }
                    best = box;
                    bestDistance = distance;
                }
            }
            return best;
        }

        // A leader runs through no other label and, while there is room, past no other stop. On a
        // canvas with no room left (the last try), a name with a crossed leader beats no name.
        bool LeaderIsClear(Node node, Box box, int strictness)
        {
            var from = new Vector2(node.X, node.Y);
            var to = (Vector2)box.NearestPoint(node.X, node.Y);
            if (strictness <= 1 && placed.Any(other => SegmentHits(from, to, other.Grow(LabelMargin))))
            {
                return false;
            }
            return strictness > 0 || !dots.Any(other => !ReferenceEquals(other, node) && SegmentHits(from, to, other.DotBox));
        }

        // Measured from where the name is read from — the middle of the side facing the dot — and from
        // its nearest corner: a name nearer another stop's square either way is read as that stop's.
        bool ReadsAsAnother(Node node, Box box, TextAlign align, LabelText text)
        {
            var anchor = Anchor(box, align, node, text.NameHeight);
            var own = Vector2.Distance(anchor, new Vector2(node.X, node.Y));
            var ownCorner = box.DistanceTo(node.X, node.Y);
            return dots.Any(other => !ReferenceEquals(other, node)
                && (box.DistanceTo(other.X, other.Y) < ownCorner || Vector2.Distance(anchor, new Vector2(other.X, other.Y)) < own));
        }

        // A name far enough out gets a leader to its dot (DrawLeaders): that says whose it is.
        static bool HasLeader(Node node, Box box) => box.DistanceTo(node.X, node.Y) > node.Radius + LabelGap + 1;

        // A dot drawn now beside a name placed earlier, nearer that name than its own stop is, takes it.
        bool StealsALabel(Node node) => scene.Nodes.Any(other => other.Label is { } label && !ReferenceEquals(other, node)
            && label.Box.DistanceTo(node.X, node.Y) < (label.Leader ? node.Radius + LabelGap : label.Box.DistanceTo(other.X, other.Y)));

        Box? NearestFreeBox(Node node, LabelText text, int strictness)
        {
            const int step = 4;
            Box? best = null;
            var bestDistance = float.MaxValue;
            var clearance = node.Radius + LabelGap;
            for (var y = CanvasEdge; y + text.Height <= layout.Height - CanvasEdge; y += step)
            {
                for (var x = CanvasEdge; x + text.Width <= layout.Width - CanvasEdge; x += step)
                {
                    var box = new Box(x, y, text.Width, text.Height);
                    var distance = box.DistanceTo(node.X, node.Y);
                    if (distance < clearance || distance >= bestDistance || !IsFree(box, node, strictness) || !LeaderIsClear(node, box, strictness)
                        || (strictness == 0 && !HasLeader(node, box) && ReadsAsAnother(node, box, AlignFor(box, node), text)))
                    {
                        continue;
                    }
                    best = box;
                    bestDistance = distance;
                }
            }
            return best;
        }
    }

    private static TextAlign AlignFor(Box box, Node node) =>
        box.X >= node.X ? TextAlign.Left : box.Right <= node.X ? TextAlign.Right : TextAlign.Centre;

    /// <summary>The point a name is read from: the middle of its side towards the dot (left, right, top or bottom), level with the name's own line.</summary>
    private static Vector2 Anchor(Box box, TextAlign align, Node node, float nameHeight) => align switch
    {
        TextAlign.Left => new Vector2(box.X, box.Y + nameHeight / 2),
        TextAlign.Right => new Vector2(box.Right, box.Y + nameHeight / 2),
        _ => new Vector2(box.X + box.W / 2, node.Y < box.Y ? box.Y : box.Bottom)
    };

    /// <summary>Whether a straight segment runs through a box, sampled every pixel.</summary>
    private static bool SegmentHits(Vector2 from, Vector2 to, Box box)
    {
        var steps = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(from, to)));
        for (var i = 0; i <= steps; i++)
        {
            var point = Vector2.Lerp(from, to, i / (float)steps);
            if (box.Contains(point.X, point.Y))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Right, left, above, below, then the four diagonals. The penalty breaks ties in that order
    /// and is small next to the cost of lying across a line.
    /// </summary>
    private static IEnumerable<(Box Box, TextAlign Align, float Penalty)> Candidates(Node node, LabelText text)
    {
        var reach = node.Radius + LabelGap;
        var diagonal = node.Radius * 0.6f;
        var besideY = node.Y - text.NameHeight / 2f;
        var centredX = node.X - text.Width / 2f;

        yield return (Snap(node.X + reach, besideY, text), TextAlign.Left, 0f);
        yield return (Snap(node.X - reach - text.Width, besideY, text), TextAlign.Right, 0.4f);
        yield return (Snap(centredX, node.Y - reach + 1 - text.Height, text), TextAlign.Centre, 0.8f);
        yield return (Snap(centredX, node.Y + reach - 1, text), TextAlign.Centre, 1.0f);
        yield return (Snap(node.X + diagonal + LabelGap, node.Y - diagonal - text.Height, text), TextAlign.Left, 1.3f);
        yield return (Snap(node.X + diagonal + LabelGap, node.Y + diagonal, text), TextAlign.Left, 1.5f);
        yield return (Snap(node.X - diagonal - LabelGap - text.Width, node.Y - diagonal - text.Height, text), TextAlign.Right, 1.7f);
        yield return (Snap(node.X - diagonal - LabelGap - text.Width, node.Y + diagonal, text), TextAlign.Right, 1.9f);
    }

    private static Box Snap(float x, float y, LabelText text) => new(MathF.Round(x), MathF.Round(y), text.Width, text.Height);

    // ---------------------------------------------------------------- drawing

    private static void DrawLines(IImageProcessingContext ctx, Scene scene, Palette palette)
    {
        // Dashed lines last: a planned section on track the user already has must stay visible on
        // top of their route, not vanish under it.
        foreach (var line in scene.Lines.OrderBy(l => l.Source.Dashed))
        {
            if (line.Pixels.Length < 2)
            {
                continue;
            }
            var path = new SixLabors.ImageSharp.Drawing.Path(new LinearLineSegment(line.Pixels));
            var colour = palette.Visible(line.Source.Colour);
            if (line.Source.Dashed)
            {
                // Each dash gets a thin outline of its own, and the gaps stay open: a route of the
                // user's underneath shows between the dashes, which is how the overlap reads.
                const float outline = DashedOutline;
                var scale = DashedLineWidth / (DashedLineWidth + outline);
                ctx.Draw(Strokes, new PatternPen(new PenOptions(palette.Canvas, DashedLineWidth + outline, [DashOn * scale, DashOff * scale])
                    { JointStyle = JointStyle.Round, EndCapStyle = EndCapStyle.Butt }), path);
                ctx.Draw(Strokes, new PatternPen(new PenOptions(colour, DashedLineWidth, [DashOn, DashOff])
                    { JointStyle = JointStyle.Round, EndCapStyle = EndCapStyle.Butt }), path);
                continue;
            }

            // The casing is what makes a crossing read as one line passing over another. Its ends
            // are cut square so it does not bite into the line this one connects to.
            ctx.Draw(Strokes, Stroke(palette.Canvas, LineWidth + CasingExtra, EndCapStyle.Butt), path);
            ctx.Draw(Strokes, Stroke(colour, LineWidth, EndCapStyle.Round), path);
        }
    }

    private static void DrawLeaders(IImageProcessingContext ctx, Scene scene, Palette palette)
    {
        foreach (var node in scene.Nodes)
        {
            if (node.Label is not { Leader: true } label)
            {
                continue;
            }
            var end = label.Box.NearestPoint(node.X, node.Y);
            var start = new PointF(node.X, node.Y);
            if (Vector2.Distance(start, end) <= node.Radius + LabelGap + 1)
            {
                continue;
            }
            ctx.DrawLine(Stroke(palette.Canvas, 3f, EndCapStyle.Butt), start, end);
            ctx.DrawLine(Stroke(palette.Muted, 1f, EndCapStyle.Butt), start, end);
        }
    }

    private static void DrawDots(IImageProcessingContext ctx, Scene scene, Palette palette)
    {
        // Least important first, so a station the user got off at is never under a passed one.
        foreach (var node in scene.Nodes.Where(n => n.Dot).OrderBy(n => DotRank(n.Station.Style)).ThenBy(n => n.Order))
        {
            DrawDot(ctx, node.Station.Style, node.X, node.Y, palette, palette.Canvas);
        }
    }

    private static int DotRank(DiagramStationStyle style) => style switch
    {
        DiagramStationStyle.Passed => 0,
        DiagramStationStyle.NotVisited => 1,
        DiagramStationStyle.GotOnOff => 3,
        _ => 2
    };

    private static float DotRadius(DiagramStationStyle style) => style switch
    {
        DiagramStationStyle.GotOnOff => 4.6f,
        DiagramStationStyle.Passed => 2.2f,
        _ => 3.2f
    };

    private static void DrawDot(IImageProcessingContext ctx, DiagramStationStyle style, float x, float y, Palette palette, Color background)
    {
        var radius = DotRadius(style);
        ctx.Fill(background, new EllipsePolygon(x, y, radius + 1.2f));
        switch (style)
        {
            case DiagramStationStyle.GotOnOff:
                ctx.Fill(palette.Ink, new EllipsePolygon(x, y, radius));
                ctx.Fill(background, new EllipsePolygon(x, y, radius - 1.7f));
                break;
            case DiagramStationStyle.NotVisited:
                ctx.Fill(palette.Muted, new EllipsePolygon(x, y, radius));
                ctx.Fill(background, new EllipsePolygon(x, y, radius - 1.3f));
                break;
            case DiagramStationStyle.Passed:
                ctx.Fill(palette.Muted, new EllipsePolygon(x, y, radius));
                break;
            case DiagramStationStyle.Plain:
                // A square: no statement about a visit, and never to be mistaken for "stopped here".
                var half = radius * 0.85f;
                ctx.Fill(background, new RectangularPolygon(x - half - 1.2f, y - half - 1.2f, 2 * half + 2.4f, 2 * half + 2.4f));
                ctx.Fill(palette.Text, new RectangularPolygon(x - half, y - half, 2 * half, 2 * half));
                break;
            default:
                ctx.Fill(palette.Text, new EllipsePolygon(x, y, radius));
                break;
        }
    }

    private static void DrawBadges(IImageProcessingContext ctx, List<Badge> badges, FontSet fonts, Palette palette)
    {
        foreach (var badge in badges)
        {
            ctx.Fill(palette.Canvas, Pill(badge.X, badge.Y, badge.HalfWidth + 1.5f, BadgeRadius + 1.5f));
            ctx.Fill(palette.Ink, Pill(badge.X, badge.Y, badge.HalfWidth, BadgeRadius));
            FillText(ctx, badge.Text, fonts.Badge, badge.X - badge.TextWidth / 2f - BoldOffset / 2f, badge.Y - LineHeight(BadgeSize) / 2f, palette.Canvas, bold: true);
        }
    }

    private static void DrawLabels(IImageProcessingContext ctx, Scene scene, FontSet fonts, Palette palette)
    {
        var lines = new List<(string Text, Font Font, float X, float Y, Color Colour, bool Bold, bool Halo)>();
        foreach (var node in scene.Nodes)
        {
            if (node.Label is not { } label)
            {
                continue;
            }
            var text = label.Text;
            // Stroking glyph outlines is the dearest thing in the whole picture, and most labels
            // have nothing under them to be kept apart from.
            var halo = scene.Occupancy.Count(label.Box.Grow(HaloReach)) > 0;
            var nameColour = node.Station.Style switch
            {
                DiagramStationStyle.GotOnOff => palette.Ink,
                DiagramStationStyle.Passed or DiagramStationStyle.NotVisited => palette.Muted,
                _ => palette.Text
            };
            lines.Add((text.Name, text.NameFont, Aligned(label, text.NameWidth), label.Box.Y, nameColour, text.Emphasised, halo));
            if (text.Detail is not null)
            {
                lines.Add((text.Detail, fonts.Detail, Aligned(label, text.DetailWidth), label.Box.Y + text.NameHeight, palette.Muted, false, halo));
            }
        }

        // Every halo before any text: a halo is canvas-coloured and would eat a neighbour's glyphs.
        var pen = Stroke(palette.Canvas, 3.2f, EndCapStyle.Round);
        foreach (var line in lines.Where(l => l.Halo))
        {
            ctx.Draw(pen, Glyphs(line.Text, line.Font, line.X, line.Y));
        }
        foreach (var line in lines)
        {
            FillText(ctx, line.Text, line.Font, line.X, line.Y, line.Colour, line.Bold);
        }
    }

    /// <summary>
    /// Only the regular weight ships, so bold is the old typewriter trick: the same text struck
    /// twice, a fraction of a pixel apart.
    /// </summary>
    private static void FillText(IImageProcessingContext ctx, string text, Font font, float x, float y, Color colour, bool bold = false)
    {
        ctx.Fill(colour, Glyphs(text, font, x, y));
        if (bold)
        {
            ctx.Fill(colour, Glyphs(text, font, x + BoldOffset, y));
        }
    }

    private static float Aligned(PlacedLabel label, float width) => label.Align switch
    {
        TextAlign.Left => label.Box.X,
        TextAlign.Right => label.Box.Right - width,
        _ => label.Box.X + (label.Box.W - width) / 2f
    };

    private static void DrawLegend(IImageProcessingContext ctx, LegendLayout legend, Box box, FontSet fonts, Palette palette)
    {
        ctx.Fill(palette.PanelBorder, RoundedRectangle(box.X, box.Y, box.W, box.H, 5));
        ctx.Fill(palette.Panel, RoundedRectangle(box.X + 1, box.Y + 1, box.W - 2, box.H - 2, 4));

        for (var i = 0; i < legend.Rows.Count; i++)
        {
            var row = legend.Rows[i];
            var centre = box.Y + LegendPadding - 1.5f + i * LegendRowHeight + LegendRowHeight / 2f;
            var left = box.X + LegendPadding;
            if (row.Entry is { } entry)
            {
                if (entry.LineColour is not null)
                {
                    var colour = palette.Visible(entry.LineColour);
                    PointF from = new(left + 1, centre), to = new(left + LegendSample - 1, centre);
                    if (entry.Dashed)
                    {
                        ctx.DrawLine(new PatternPen(new PenOptions(colour, DashedLineWidth, [2.6f, 1.7f]) { EndCapStyle = EndCapStyle.Butt }), from, to);
                    }
                    else
                    {
                        ctx.DrawLine(Stroke(colour, LineWidth, EndCapStyle.Round), from, to);
                    }
                }
                if (entry.Station is { } style)
                {
                    DrawDot(ctx, style, left + LegendSample / 2f, centre, palette, palette.Panel);
                }
            }
            FillText(ctx, row.Text, fonts.Legend, left + LegendSample + 6, centre - LineHeight(LegendSize) / 2f, palette.Text);
        }
    }

    private static void DrawScaleBar(IImageProcessingContext ctx, ScaleBar bar, FontSet fonts, Palette palette)
    {
        var pen = Stroke(palette.Muted, 1.3f, EndCapStyle.Butt);
        ctx.DrawLine(pen,
            new PointF(bar.Left, bar.Baseline - 4.5f), new PointF(bar.Left, bar.Baseline),
            new PointF(bar.Left + bar.Length, bar.Baseline), new PointF(bar.Left + bar.Length, bar.Baseline - 4.5f));
        FillText(ctx, bar.Text, fonts.Scale, bar.Left + bar.Length + 6, bar.Baseline - LineHeight(DetailSize) + 3, palette.Muted);
    }

    // ---------------------------------------------------------------- small helpers

    private static SolidPen Stroke(Color colour, float width, EndCapStyle caps) =>
        new(new PenOptions(colour, width) { JointStyle = JointStyle.Round, EndCapStyle = caps });

    private static IPathCollection Glyphs(string text, Font font, float x, float y) =>
        TextBuilder.GenerateGlyphs(text, new TextOptions(font) { Origin = new Vector2(x, y) });

    private static float Measure(string text, Font font) =>
        text.Length == 0 ? 0f : TextMeasurer.MeasureAdvance(text, new TextOptions(font)).Width;

    private static float LineHeight(float fontSize) => MathF.Ceiling(fontSize * 1.17f);

    /// <summary>Single-line text no wider than <paramref name="maxWidth"/>, cut with an ellipsis if it must be.</summary>
    private static string FitText(string text, Font font, float maxWidth, out float width)
    {
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        width = Measure(text, font);
        if (width <= maxWidth)
        {
            return text;
        }
        for (var length = text.Length - 1; length >= 1; length--)
        {
            if (char.IsHighSurrogate(text[length - 1]))
            {
                continue;
            }
            var cut = text[..length].TrimEnd() + "…";
            width = Measure(cut, font);
            if (width <= maxWidth)
            {
                return cut;
            }
        }
        width = Measure("…", font);
        return "…";
    }

    private static IPath Pill(float x, float y, float halfWidth, float halfHeight) =>
        halfWidth <= halfHeight + 0.01f
            ? new EllipsePolygon(x, y, halfHeight)
            : RoundedRectangle(x - halfWidth, y - halfHeight, halfWidth * 2, halfHeight * 2, halfHeight);

    private static IPath RoundedRectangle(float x, float y, float width, float height, float radius)
    {
        radius = Math.Min(radius, Math.Min(width, height) / 2f);
        var points = new List<PointF>();
        void Corner(float cx, float cy, float startDegrees)
        {
            for (var i = 0; i <= 6; i++)
            {
                var angle = (startDegrees + i * 15f) * MathF.PI / 180f;
                points.Add(new PointF(cx + radius * MathF.Cos(angle), cy + radius * MathF.Sin(angle)));
            }
        }
        Corner(x + width - radius, y + radius, -90);
        Corner(x + width - radius, y + height - radius, 0);
        Corner(x + radius, y + height - radius, 90);
        Corner(x + radius, y + radius, 180);
        return new Polygon(new LinearLineSegment(points.ToArray()));
    }

    /// <summary>Douglas-Peucker in pixels: what is left differs from the input by less than can be seen.</summary>
    private static PointF[] Simplify(List<PointF> points, float tolerance)
    {
        if (points.Count < 3)
        {
            return points.ToArray();
        }
        var keep = new bool[points.Count];
        keep[0] = keep[^1] = true;
        var pending = new Stack<(int From, int To)>();
        pending.Push((0, points.Count - 1));
        var limit = tolerance * tolerance;
        while (pending.Count > 0)
        {
            var (from, to) = pending.Pop();
            var furthest = -1;
            var furthestDistance = limit;
            for (var i = from + 1; i < to; i++)
            {
                var distance = DistanceSquaredToSegment(points[i], points[from], points[to]);
                if (distance > furthestDistance)
                {
                    (furthest, furthestDistance) = (i, distance);
                }
            }
            if (furthest > 0)
            {
                keep[furthest] = true;
                pending.Push((from, furthest));
                pending.Push((furthest, to));
            }
        }
        var result = new List<PointF>();
        for (var i = 0; i < points.Count; i++)
        {
            if (keep[i])
            {
                result.Add(points[i]);
            }
        }
        return result.ToArray();
    }

    private static float DistanceSquaredToSegment(Vector2 point, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        var lengthSquared = ab.LengthSquared();
        if (lengthSquared <= 1e-9f)
        {
            return Vector2.DistanceSquared(point, a);
        }
        var t = Math.Clamp(Vector2.Dot(point - a, ab) / lengthSquared, 0f, 1f);
        return Vector2.DistanceSquared(point, a + ab * t);
    }

    // ---------------------------------------------------------------- types

    private readonly record struct Vec(double X, double Y);

    private sealed record LineShape(DiagramLine Source, Vec[] Points);

    private readonly record struct Bounds(double MinX, double MinY, double MaxX, double MaxY)
    {
        public static Bounds Of(List<LineShape> lines, List<DiagramStation> stations)
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            void Include(Vec p)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
            foreach (var line in lines)
            {
                foreach (var point in line.Points)
                {
                    Include(point);
                }
            }
            foreach (var station in stations)
            {
                Include(Project(station.Lon, station.Lat));
            }
            return new Bounds(minX, minY, maxX, maxY);
        }
    }

    private readonly record struct Layout(
        int Width, int Height, double Scale, double CentreX, double CentreY, double OriginX, double OriginY,
        double MetresPerPixel, double SubjectMetres)
    {
        public PointF ToPixel(Vec p) => new((float)(OriginX + (p.X - CentreX) * Scale), (float)(OriginY - (p.Y - CentreY) * Scale));
    }

    private readonly record struct Box(float X, float Y, float W, float H)
    {
        public float Right => X + W;
        public float Bottom => Y + H;
        public Box Grow(float by) => new(X - by, Y - by, W + 2 * by, H + 2 * by);
        public bool Intersects(Box other) => X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;
        public bool Contains(float x, float y) => x >= X && x <= Right && y >= Y && y <= Bottom;
        public PointF NearestPoint(float x, float y) => new(Math.Clamp(x, X, Right), Math.Clamp(y, Y, Bottom));
        public float DistanceTo(float x, float y) => Vector2.Distance(NearestPoint(x, y), new Vector2(x, y));
    }

    private enum TextAlign { Left, Centre, Right }

    private sealed record PlacedLabel(Box Box, TextAlign Align, LabelText Text, bool Leader);

    private sealed record LabelText(
        string Name, Font NameFont, float NameWidth, float NameHeight, bool Emphasised,
        string? Detail, float DetailWidth, float Width, float Height)
    {
        public static LabelText Measure(DiagramStation station, FontSet fonts, float maxWidth)
        {
            var emphasised = station.Style == DiagramStationStyle.GotOnOff;
            var font = emphasised ? fonts.Emphasis : fonts.Name;
            var name = FitText(station.Name, font, maxWidth - BoldOffset, out var nameWidth);
            if (emphasised)
            {
                nameWidth += BoldOffset;
            }
            var nameHeight = LineHeight(emphasised ? EmphasisSize : NameSize);

            string? detail = null;
            float detailWidth = 0, detailHeight = 0;
            if (!string.IsNullOrWhiteSpace(station.Detail))
            {
                detail = FitText(station.Detail, fonts.Detail, maxWidth, out detailWidth);
                detailHeight = LineHeight(DetailSize);
            }
            return new LabelText(name, font, nameWidth, nameHeight, emphasised, detail, detailWidth,
                MathF.Ceiling(Math.Max(nameWidth, detailWidth)), nameHeight + detailHeight);
        }
    }

    private sealed class Node(DiagramStation station, int order, PointF at)
    {
        public DiagramStation Station { get; } = station;
        public int Order { get; } = order;
        public float X { get; } = at.X;
        public float Y { get; } = at.Y;
        public float Radius { get; } = DotRadius(station.Style);
        public Box DotBox { get; } = new Box(at.X, at.Y, 0, 0).Grow(DotRadius(station.Style) + 1);
        public bool Dot { get; set; }
        public PlacedLabel? Label { get; set; }
    }

    private sealed record PixelLine(DiagramLine Source, PointF[] Pixels);

    /// <summary>
    /// The line moved sideways by a few pixels: each vertex along the average of its two segments'
    /// normals. Crude at sharp corners, which is fine for the few pixels it is used for.
    /// </summary>
    private static PointF[] OffsetSideways(PointF[] points, float offset)
    {
        static Vector2 Normal(Vector2 a, Vector2 b)
        {
            var direction = b - a;
            var length = direction.Length();
            return length < 1e-3f ? Vector2.Zero : new Vector2(-direction.Y, direction.X) / length;
        }
        var shifted = new PointF[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var before = i > 0 ? Normal(points[i - 1], points[i]) : Vector2.Zero;
            var after = i + 1 < points.Length ? Normal(points[i], points[i + 1]) : Vector2.Zero;
            var normal = before + after;
            normal = normal.LengthSquared() < 1e-6f ? (before == Vector2.Zero ? after : before) : Vector2.Normalize(normal);
            shifted[i] = (Vector2)points[i] + normal * offset;
        }
        return shifted;
    }

    /// <summary>The request in pixels: simplified lines, stations, and which cells a line runs through.</summary>
    private sealed record Scene(List<PixelLine> Lines, List<Node> Nodes, Occupancy Occupancy)
    {
        public static Scene Build(Layout layout, List<LineShape> lines, List<DiagramStation> stations)
        {
            var occupancy = new Occupancy(layout.Width, layout.Height);
            var pixelLines = new List<PixelLine>(lines.Count);
            foreach (var line in lines)
            {
                var points = new List<PointF>(line.Points.Length);
                foreach (var point in line.Points)
                {
                    var pixel = layout.ToPixel(point);
                    if (points.Count == 0 || Vector2.DistanceSquared(points[^1], pixel) > 0.04f)
                    {
                        points.Add(pixel);
                    }
                }
                var simplified = Simplify(points, SimplifyTolerance);
                if (line.Source.Offset != 0f && simplified.Length >= 2)
                {
                    simplified = OffsetSideways(simplified, line.Source.Offset);
                }
                pixelLines.Add(new PixelLine(line.Source, simplified));
                for (var i = 1; i < simplified.Length; i++)
                {
                    occupancy.Mark(simplified[i - 1], simplified[i]);
                }
            }
            var nodes = stations.Select((s, i) => new Node(s, i, layout.ToPixel(Project(s.Lon, s.Lat)))).ToList();
            return new Scene(pixelLines, nodes, occupancy);
        }
    }

    /// <summary>A coarse grid of where lines run, to steer labels and the legend away from them.</summary>
    private sealed class Occupancy(int width, int height)
    {
        private const int Cell = 4;
        private readonly int _columns = width / Cell + 1;
        private readonly int _rows = height / Cell + 1;
        private readonly bool[] _cells = new bool[(width / Cell + 1) * (height / Cell + 1)];

        public void Mark(Vector2 from, Vector2 to)
        {
            var steps = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(from, to) / 2f));
            for (var i = 0; i <= steps; i++)
            {
                var point = Vector2.Lerp(from, to, i / (float)steps);
                int column = (int)MathF.Floor(point.X / Cell), row = (int)MathF.Floor(point.Y / Cell);
                if (column >= 0 && column < _columns && row >= 0 && row < _rows)
                {
                    _cells[row * _columns + column] = true;
                }
            }
        }

        /// <summary>How many cells a box spans: what <see cref="Count"/> can at most return for it.</summary>
        public static int Cells(Box box) =>
            ((int)MathF.Floor(box.Right / Cell) - (int)MathF.Floor(box.X / Cell) + 1) *
            ((int)MathF.Floor(box.Bottom / Cell) - (int)MathF.Floor(box.Y / Cell) + 1);

        public int Count(Box box)
        {
            var firstColumn = Math.Max(0, (int)MathF.Floor(box.X / Cell));
            var lastColumn = Math.Min(_columns - 1, (int)MathF.Floor(box.Right / Cell));
            var firstRow = Math.Max(0, (int)MathF.Floor(box.Y / Cell));
            var lastRow = Math.Min(_rows - 1, (int)MathF.Floor(box.Bottom / Cell));
            var count = 0;
            for (var row = firstRow; row <= lastRow; row++)
            {
                for (var column = firstColumn; column <= lastColumn; column++)
                {
                    if (_cells[row * _columns + column])
                    {
                        count++;
                    }
                }
            }
            return count;
        }
    }

    private sealed record LegendRow(DiagramLegendEntry? Entry, string Text, float Width);

    private sealed record LegendLayout(List<LegendRow> Rows, float Width, float Height);

    private sealed record ScaleBar(float Left, float Baseline, float Length, string Text, Box Box);

    private sealed record Badge(string Text, float X, float Y, float HalfWidth, float TextWidth)
    {
        public Box Box => new Box(X, Y, 0, 0).Grow(BadgeRadius + 1.5f) with { X = X - HalfWidth - 1.5f, W = 2 * HalfWidth + 3f };
    }

    private sealed class FontSet(FontFamily family)
    {
        public Font Name { get; } = family.CreateFont(NameSize);
        public Font Emphasis { get; } = family.CreateFont(EmphasisSize);
        public Font Detail { get; } = family.CreateFont(DetailSize);
        public Font Legend { get; } = family.CreateFont(LegendSize);
        public Font Scale { get; } = family.CreateFont(DetailSize);
        public Font Badge { get; } = family.CreateFont(BadgeSize);
    }

    private sealed record Palette(Color Canvas, Color Ink, Color Text, Color Muted, Color Panel, Color PanelBorder)
    {
        public static readonly Palette Light = new(
            Color.ParseHex("FBFAF7"), Color.ParseHex("161616"), Color.ParseHex("333333"),
            Color.ParseHex("7C7C7C"), Color.ParseHex("FFFFFF"), Color.ParseHex("DDDAD2"));

        public static readonly Palette Dark = new(
            Color.ParseHex("15171B"), Color.ParseHex("F5F5F5"), Color.ParseHex("D2D5D9"),
            Color.ParseHex("8D939B"), Color.ParseHex("1F2227"), Color.ParseHex("3A3F47"));

        /// <summary>
        /// The colour as given, unless it would vanish into this canvas (a black line on the dark
        /// theme, a white one on the light): then it is pulled towards the ink until it shows.
        /// </summary>
        public Color Visible(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex) || !Color.TryParseHex(hex.Trim(), out var colour))
            {
                return Muted;
            }
            var pixel = colour.ToPixel<Rgb24>();
            var ink = Ink.ToPixel<Rgb24>();
            var canvas = Luminance(Canvas.ToPixel<Rgb24>());
            for (var i = 0; i < 4 && Contrast(Luminance(pixel), canvas) < 1.6; i++)
            {
                pixel = new Rgb24(
                    (byte)(pixel.R + (ink.R - pixel.R) / 4),
                    (byte)(pixel.G + (ink.G - pixel.G) / 4),
                    (byte)(pixel.B + (ink.B - pixel.B) / 4));
            }
            return Color.FromPixel(pixel);
        }

        private static double Contrast(double a, double b) => (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);

        private static double Luminance(Rgb24 pixel)
        {
            static double Channel(byte value)
            {
                var c = value / 255d;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(pixel.R) + 0.7152 * Channel(pixel.G) + 0.0722 * Channel(pixel.B);
        }
    }
}
