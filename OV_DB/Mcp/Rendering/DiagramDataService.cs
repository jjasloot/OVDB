#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Simplify;
using OV_DB.Services;
using OVDB_database.Database;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Rendering;

/// <summary>What a diagram was made of, for the text that goes with the image.</summary>
public sealed record DiagramSubject(DiagramRequest Request, int Routes, int Trips, List<string> Notes);

/// <summary>
/// Turns a subject — a set of trips, one journey, a handful of stations, a planned line — into what the renderer
/// draws. The one part of the MCP server that reads route geometry, which is why it lives here and
/// not with the read tools (those must never select a line: McpTripQueryTests guards that).
/// </summary>
public class DiagramDataService(OVDBDatabaseContext dbContext, TripQueryService trips, IStationTripMatcher matcher, IMatcherWarmupQueue warmupQueue, OsmLineReader osmLines)
{
    /// <summary>Above this a picture is a scribble and the geometry is hundreds of megabytes.</summary>
    public const int MaxRoutes = 2500;
    public const int MaxStations = 50;

    /// <summary>Reading geometry takes longer than a row query may; still bounded.</summary>
    private const int GeometryTimeoutSeconds = 60;

    /// <summary>Coarse first pass (about 50 m) so the full-resolution lines are never all in memory; the renderer simplifies to the pixel.</summary>
    private const double LoadTolerance = 50.0 / MetresPerDegree;
    private const double MetresPerDegree = 111_320.0;
    /// <summary>How close a station must be to a drawn line to belong to the picture. The matcher's own threshold.</summary>
    private const double NearLineMetres = 300.0;
    /// <summary>Two legs whose ends are this close meet there.</summary>
    private const double SameNodeMetres = 1000.0;

    private const string FallbackColour = "#607D8B";

    private sealed record RouteLine(int RouteId, LineString Line, string Colour, int? TypeId, string? TypeName, string? TypeNameNL);

    // ---- trips -----------------------------------------------------------------------------------

    public async Task<DiagramSubject> ForTripsAsync(int userId, TripFilter? filter, bool dutch, CancellationToken cancellationToken)
    {
        var set = await trips.LoadAsync(userId, filter, cancellationToken);
        var routeIds = set.Trips.Select(t => t.RouteId).Distinct().ToList();
        if (routeIds.Count == 0)
        {
            throw new McpException("No trips match this filter, so there is nothing to draw. query_trips with the same filter shows what it finds.");
        }
        if (routeIds.Count > MaxRoutes)
        {
            throw new McpException($"These trips use {routeIds.Count} different routes; a diagram draws at most {MaxRoutes}. Narrow the filter (a year, a region, a route type).");
        }

        var lines = await LoadLinesAsync(routeIds, cancellationToken);
        if (lines.Count == 0)
        {
            throw new McpException("The matching routes have no geometry, so there is nothing to draw.");
        }

        var stations = await VisitedStationsNearAsync(userId, lines, cancellationToken);
        var legend = lines
            .GroupBy(l => (l.TypeId, l.Colour))
            .OrderByDescending(g => g.Count())
            .Take(6)
            .Select(g => new DiagramLegendEntry(g.First().TypeId == null ? "no type" : McpLookups.Pick(dutch, g.First().TypeName, g.First().TypeNameNL), g.Key.Colour))
            .ToList();
        AddStationLegend(legend, stations);

        var notes = new List<string>();
        if (routeIds.Count > lines.Count)
        {
            notes.Add($"{routeIds.Count - lines.Count} route(s) have no geometry and are not drawn.");
        }
        notes.Add("Only stations the user has visited are drawn; their names are the picture's landmarks.");

        return new DiagramSubject(
            new DiagramRequest(lines.Select(l => new DiagramLine(Points(l.Line), l.Colour)).ToList(), stations, legend),
            lines.Count, set.Trips.Count, notes);
    }

    // ---- journey ---------------------------------------------------------------------------------

    public async Task<DiagramSubject> ForJourneyAsync(int userId, string? date, int[]? tripIds, bool dutch, CancellationToken cancellationToken)
    {
        var hasIds = tripIds is { Length: > 0 };
        if (hasIds == !string.IsNullOrWhiteSpace(date))
        {
            throw new McpException("A journey diagram takes either a date (YYYY-MM-DD) or trip_ids (one of them).");
        }
        var set = hasIds
            ? await trips.LoadAsync(userId, null, cancellationToken, tripIds!.Distinct().ToList())
            : await trips.LoadAsync(userId, new TripFilter { From = date, To = date }, cancellationToken);
        if (set.Trips.Count == 0)
        {
            throw new McpException(hasIds ? "None of these trips belong to this user." : "No trips on this day, so there is nothing to draw.");
        }
        if (set.Trips.Count > MaxStations)
        {
            throw new McpException($"{set.Trips.Count} trips is more than a journey diagram draws ({MaxStations}). Use subject 'trips' with a date filter instead.");
        }

        // The same order get_journey uses: by departure, untimed trips last.
        var ordered = set.Trips.OrderBy(t => t.Start == null).ThenBy(t => t.Start ?? t.Date).ThenBy(t => t.TripId).ToList();
        var lines = (await LoadLinesAsync(ordered.Select(t => t.RouteId).Distinct().ToList(), cancellationToken)).ToDictionary(l => l.RouteId);

        var legs = ordered.Where(t => lines.ContainsKey(t.RouteId)).ToList();
        if (legs.Count == 0)
        {
            throw new McpException("These trips' routes have no geometry, so there is nothing to draw.");
        }

        // Each leg has two ends; consecutive legs that end close together meet there. Which end a
        // leg was boarded at is not stored, but in a chain it follows: you leave from where you arrived.
        var nodes = new List<JourneyNode>();
        JourneyNode NodeAt(Coordinate at)
        {
            var node = nodes.FirstOrDefault(n => Metres(n.At, at) <= SameNodeMetres);
            if (node == null)
            {
                nodes.Add(node = new JourneyNode(at));
            }
            return node;
        }

        var diagramLines = new List<DiagramLine>();
        JourneyNode? arrivedAt = null;
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            var line = lines[leg.RouteId];
            var (first, last) = (NodeAt(line.Line.Coordinates[0]), NodeAt(line.Line.Coordinates[^1]));
            diagramLines.Add(new DiagramLine(Points(line.Line), line.Colour, Badge: (ordered.IndexOf(leg) + 1).ToString(CultureInfo.InvariantCulture)));

            // Boarded where the previous leg arrived, if this leg touches that place; otherwise
            // where the next leg does not start. With neither to go on, the direction stays unknown.
            JourneyNode? boarded = arrivedAt != null && (first == arrivedAt || last == arrivedAt) ? arrivedAt : null;
            if (boarded == null && i + 1 < legs.Count)
            {
                var next = lines[legs[i + 1].RouteId].Line;
                var (nextFirst, nextLast) = (NodeAt(next.Coordinates[0]), NodeAt(next.Coordinates[^1]));
                var alighted = last == nextFirst || last == nextLast ? last : first == nextFirst || first == nextLast ? first : null;
                boarded = alighted == null ? null : alighted == last ? first : last;
            }

            if (boarded != null && first != last)
            {
                var alighted = boarded == first ? last : first;
                boarded.Departures.Add(leg.Start);
                alighted.Arrivals.Add(leg.End);
                arrivedAt = alighted;
            }
            else
            {
                arrivedAt = null;
            }
            first.FallbackName ??= leg.From;
            last.FallbackName ??= leg.To;
        }

        await NameNodesAsync(nodes, cancellationToken);
        var stations = nodes.Select((node, index) => new DiagramStation(
            node.Name ?? node.FallbackName ?? "?", node.At.Y, node.At.X, DiagramStationStyle.Plain, index, MustLabel: true, Detail: node.Times())).ToList();

        var legend = lines.Values
            .GroupBy(l => (l.TypeId, l.Colour))
            .Select(g => new DiagramLegendEntry(g.First().TypeId == null ? "no type" : McpLookups.Pick(dutch, g.First().TypeName, g.First().TypeNameNL), g.Key.Colour))
            .ToList();

        var notes = new List<string> { "Numbers on the lines are the legs in the order ridden; times at a station are arrival and departure, local." };
        if (legs.Count < ordered.Count)
        {
            notes.Add($"{ordered.Count - legs.Count} trip(s) on routes without geometry are not drawn.");
        }
        return new DiagramSubject(new DiagramRequest(diagramLines, stations, legend), lines.Count, ordered.Count, notes);
    }

    private sealed class JourneyNode(Coordinate at)
    {
        public Coordinate At { get; } = at;
        public string? Name { get; set; }
        public string? FallbackName { get; set; }
        public List<DateTime?> Arrivals { get; } = [];
        public List<DateTime?> Departures { get; } = [];

        /// <summary>"09:38 / 09:51": arrivals and departures here in clock order; null when no time is known.</summary>
        public string? Times()
        {
            var times = Arrivals.Concat(Departures).Where(t => t.HasValue).Select(t => t!.Value).OrderBy(t => t)
                .Select(t => t.ToString("HH:mm", CultureInfo.InvariantCulture)).Distinct().ToList();
            return times.Count == 0 ? null : string.Join(" / ", times);
        }
    }

    /// <summary>Gives each node the name of the station it sits on, where there is one within reach.</summary>
    private async Task NameNodesAsync(List<JourneyNode> nodes, CancellationToken cancellationToken)
    {
        var pad = SameNodeMetres / MetresPerDegree * 2;
        double south = nodes.Min(n => n.At.Y) - pad, north = nodes.Max(n => n.At.Y) + pad;
        double west = nodes.Min(n => n.At.X) - pad, east = nodes.Max(n => n.At.X) + pad;
        var stations = await dbContext.Stations.AsNoTracking()
            .Where(s => !s.Hidden && s.Lattitude >= south && s.Lattitude <= north && s.Longitude >= west && s.Longitude <= east)
            .Select(s => new { s.Name, s.Lattitude, s.Longitude })
            .ToListAsync(cancellationToken);

        foreach (var node in nodes)
        {
            var nearest = stations
                .Select(s => (s.Name, Distance: Metres(node.At, new Coordinate(s.Longitude, s.Lattitude))))
                .Where(s => s.Distance <= SameNodeMetres)
                .OrderBy(s => s.Distance)
                .FirstOrDefault();
            node.Name = nearest.Name;
        }
    }

    // ---- stations --------------------------------------------------------------------------------

    public async Task<DiagramSubject> ForStationsAsync(int userId, int[]? stationIds, CancellationToken cancellationToken)
    {
        var ids = (stationIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
        {
            throw new McpException("A stations diagram needs station_ids (from resolve, kind 'station').");
        }
        if (ids.Count > MaxStations)
        {
            throw new McpException($"At most {MaxStations} stations in one diagram; got {ids.Count}.");
        }

        var found = await dbContext.Stations.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Name, s.Lattitude, s.Longitude })
            .ToListAsync(cancellationToken);
        if (found.Count == 0)
        {
            throw new McpException("None of these ids are stations. Use resolve with kind 'station' to find the ids.");
        }
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && ids.Contains(v.StationId))
            .Select(v => new { v.StationId, v.FirstStoppedDate, v.FirstEntryExitDate })
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        var stations = found.Select((s, index) => new DiagramStation(
            s.Name, s.Lattitude, s.Longitude,
            !visits.TryGetValue(s.Id, out var visit) ? DiagramStationStyle.NotVisited
                : visit.FirstEntryExitDate.HasValue ? DiagramStationStyle.GotOnOff
                : DiagramStationStyle.Stopped,
            index, MustLabel: true)).ToList();

        // The user's own lines through these stations, for orientation — cut to the area the
        // stations span, or one long-distance route would shrink the stations to a dot.
        await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
        var routeIds = new HashSet<int>();
        foreach (var station in found)
        {
            var reached = await matcher.FindStationTripsAsync(userId, station.Id, cancellationToken);
            routeIds.UnionWith(reached.Offered.Select(c => c.RouteId));
        }
        var view = ViewAround(found.Select(s => new Coordinate(s.Longitude, s.Lattitude)));
        var lines = new List<DiagramLine>();
        var drawnRoutes = 0;
        foreach (var route in await LoadLinesAsync(routeIds.Take(MaxRoutes).ToList(), cancellationToken))
        {
            var before = lines.Count;
            // All in one muted colour: here the stations are the subject and the lines only say where they are.
            lines.AddRange(Clip(route.Line, view).Select(piece => new DiagramLine(Points(piece), FallbackColour)));
            drawnRoutes += lines.Count > before ? 1 : 0;
        }

        var legend = new List<DiagramLegendEntry>();
        AddStationLegend(legend, stations);
        if (lines.Count > 0)
        {
            legend.Add(new DiagramLegendEntry("the user's routes", FallbackColour));
        }

        var notes = new List<string>();
        var unknown = ids.Except(found.Select(s => s.Id)).ToList();
        if (unknown.Count > 0)
        {
            notes.Add($"Not stations, and not drawn: {string.Join(", ", unknown)}.");
        }
        notes.Add("A filled or ringed dot is the user's own visit record; a line passing a station is not a visit.");
        return new DiagramSubject(new DiagramRequest(lines, stations, legend), drawnRoutes, 0, notes);
    }

    // ---- a planned line ---------------------------------------------------------------------------

    /// <summary>The planned line's colour when OpenStreetMap gives none: unlike any route type's usual one.</summary>
    private const string PlannedColour = "#8E24AA";

    /// <param name="waitForIndex">
    /// Whether to wait for the station-to-route index when it is being rebuilt (after a restart or a
    /// new route). Without it the picture comes at once, lacking what only that index knows: the
    /// user's own routes, and which unmarked stations one of them reaches.
    /// </param>
    public async Task<DiagramSubject> ForLineAsync(int userId, long? relationId, long? fromStop, long? toStop, string? date, CancellationToken cancellationToken, bool waitForIndex = true)
    {
        if (relationId == null)
        {
            throw new McpException("A line diagram needs osm_relation_id (from osm_find_lines).");
        }
        var relation = await osmLines.RelationAsync(relationId.Value, date, userId, cancellationToken);
        var section = OsmLineReader.Section(relation, fromStop, toStop);
        var matched = await osmLines.MatchAsync(section, cancellationToken);

        var stationIds = matched.Where(m => m != null).Select(m => m!.StationId).Distinct().ToList();
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && stationIds.Contains(v.StationId))
            .Select(v => new { v.StationId, v.FirstEntryExitDate })
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        // Which of the user's routes reach each station: for the dot (reached or not) and to draw
        // those routes underneath, so the plan is seen against what is already theirs.
        var reached = new Dictionary<int, int>();
        var routeIds = new HashSet<int>();
        var indexReady = true;
        if (stationIds.Count > 0 && !waitForIndex && !await matcher.IsRouteIndexWarmAsync(cancellationToken))
        {
            // Ask for it to be built, so the next picture has it, and draw this one without.
            warmupQueue.TryEnqueue(userId);
            indexReady = false;
        }
        if (stationIds.Count > 0 && indexReady)
        {
            await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
            foreach (var stationId in stationIds)
            {
                var found = await matcher.FindStationTripsAsync(userId, stationId, cancellationToken);
                reached[stationId] = found.Offered.Count;
                routeIds.UnionWith(found.Offered.Select(c => c.RouteId));
            }
        }

        var stations = new List<DiagramStation>();
        var drawn = new HashSet<int>();
        for (var i = 0; i < section.Count; i++)
        {
            var stop = section[i];
            var end = i == 0 || i == section.Count - 1;
            if (matched[i] is not { } station)
            {
                stations.Add(new DiagramStation(OsmLineReader.StopName(stop), stop.Lat, stop.Lon, DiagramStationStyle.Plain, end ? 0 : 4000 + i, MustLabel: end));
                continue;
            }
            if (!drawn.Add(station.StationId))
            {
                continue;
            }
            var style = visits.TryGetValue(station.StationId, out var visit)
                ? visit.FirstEntryExitDate.HasValue ? DiagramStationStyle.GotOnOff : DiagramStationStyle.Stopped
                : reached.GetValueOrDefault(station.StationId) > 0 ? DiagramStationStyle.Passed : DiagramStationStyle.NotVisited;
            // The ends first, then what the plan would add (the stations without a record), then the
            // known ones for orientation. The stop's own position, so the dot sits on the line.
            var rank = style switch
            {
                DiagramStationStyle.NotVisited or DiagramStationStyle.Passed => 1000,
                DiagramStationStyle.GotOnOff => 2000,
                _ => 3000
            };
            stations.Add(new DiagramStation(station.StationName, stop.Lat, stop.Lon, style, end ? 0 : rank + i, MustLabel: end));
        }

        var notes = new List<string>();
        IReadOnlyList<DiagramPoint> track =
            osmLines.ReadSection(relation, fromStop, toStop).GeoJson?.Features.FirstOrDefault()?.Geometry is GeoJSON.Net.Geometry.LineString mapped
                ? mapped.Coordinates.Select(position => new DiagramPoint(position.Longitude, position.Latitude)).ToList()
                : [];
        if (track.Count < 2)
        {
            track = section.Select(s => new DiagramPoint(s.Lon, s.Lat)).ToList();
            notes.Add("OpenStreetMap has no track for this section: the stops are joined by straight lines.");
        }
        if (track.Count < 2)
        {
            throw new McpException("This line has a single stop and no track in OpenStreetMap: there is nothing to draw.");
        }

        var view = ViewAround(track.Select(p => new Coordinate(p.Lon, p.Lat)));
        var lines = new List<DiagramLine>();
        var drawnRoutes = 0;
        foreach (var route in await LoadLinesAsync(routeIds.Take(MaxRoutes).ToList(), cancellationToken))
        {
            var before = lines.Count;
            lines.AddRange(Clip(route.Line, view).Select(piece => new DiagramLine(Points(piece), FallbackColour)));
            drawnRoutes += lines.Count > before ? 1 : 0;
        }
        // Last, so it lies on top of the user's own routes.
        var colour = Colour(relation.Tags.GetValueOrDefault("colour")) ?? PlannedColour;
        lines.Add(new DiagramLine(track, colour, Dashed: true));

        var name = relation.Tags.GetValueOrDefault("ref") ?? relation.Tags.GetValueOrDefault("name");
        var legend = new List<DiagramLegendEntry>
        {
            new(string.IsNullOrWhiteSpace(name) ? "the line (OpenStreetMap)" : $"line {name} (OpenStreetMap)", colour, Dashed: true)
        };
        if (drawnRoutes > 0)
        {
            legend.Add(new DiagramLegendEntry("the user's routes", FallbackColour));
        }
        AddStationLegend(legend, stations);

        if (!indexReady)
        {
            notes.Add("The user's own routes are missing from this picture: OVDB is rebuilding its station index (it does after a restart or a new route). render_map with subject 'line' draws them in a minute.");
        }
        notes.Add("Dashed is the line as mapped in OpenStreetMap, not a ride. A station drawn as 'a route of theirs reaches it' has no visit record: whether a train stopped there is not known.");
        notes.Add("Line and stops: OpenStreetMap (© OpenStreetMap contributors, ODbL).");
        return new DiagramSubject(new DiagramRequest(lines, stations, legend), drawnRoutes, 0, notes);
    }

    // ---- shared ----------------------------------------------------------------------------------

    private async Task<List<RouteLine>> LoadLinesAsync(List<int> routeIds, CancellationToken cancellationToken)
    {
        if (routeIds.Count == 0)
        {
            return [];
        }
        if (dbContext.Database.IsRelational())
        {
            dbContext.Database.SetCommandTimeout(GeometryTimeoutSeconds);
        }

        // Streamed and simplified one at a time: a long line is megabytes, and the picture needs
        // a fraction of it.
        var rows = dbContext.Routes.AsNoTracking()
            .Where(r => routeIds.Contains(r.RouteId))
            .Select(r => new
            {
                r.RouteId,
                r.LineString,
                r.OverrideColour,
                r.RouteTypeId,
                TypeColour = r.RouteType!.Colour,
                TypeName = r.RouteType.Name,
                TypeNameNL = r.RouteType.NameNL
            })
            .AsAsyncEnumerable();

        var lines = new List<RouteLine>(routeIds.Count);
        await foreach (var row in rows.WithCancellation(cancellationToken))
        {
            if (row.LineString == null || row.LineString.NumPoints < 2)
            {
                continue;
            }
            var simplified = DouglasPeuckerSimplifier.Simplify(row.LineString, LoadTolerance) as LineString;
            var line = simplified is { NumPoints: >= 2 } ? simplified : row.LineString;
            lines.Add(new RouteLine(row.RouteId, line, Colour(row.OverrideColour) ?? Colour(row.TypeColour) ?? FallbackColour,
                row.RouteTypeId, row.TypeName, row.TypeNameNL));
        }
        return lines;
    }

    /// <summary>
    /// The user's visited stations on or near the drawn lines, ranked for labelling: where they got
    /// on or off first, then stations several drawn routes meet at, then the rest.
    /// </summary>
    private async Task<List<DiagramStation>> VisitedStationsNearAsync(int userId, List<RouteLine> lines, CancellationToken cancellationToken)
    {
        var index = new STRtree<RouteLine>();
        var bounds = new Envelope();
        foreach (var line in lines)
        {
            index.Insert(line.Line.EnvelopeInternal, line);
            bounds.ExpandToInclude(line.Line.EnvelopeInternal);
        }
        index.Build();

        var reach = NearLineMetres / MetresPerDegree * 2;
        var visited = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && !v.Station.Hidden
                && v.Station.Lattitude >= bounds.MinY - reach && v.Station.Lattitude <= bounds.MaxY + reach
                && v.Station.Longitude >= bounds.MinX - reach && v.Station.Longitude <= bounds.MaxX + reach)
            .Select(v => new { v.Station.Name, v.Station.Lattitude, v.Station.Longitude, v.FirstEntryExitDate })
            .ToListAsync(cancellationToken);

        var stations = new List<DiagramStation>(visited.Count);
        foreach (var visit in visited)
        {
            var at = new Coordinate(visit.Longitude, visit.Lattitude);
            var box = new Envelope(at);
            box.ExpandBy(reach);
            var routesHere = index.Query(box).Count(line => MetresToLine(at, line.Line) <= NearLineMetres);
            if (routesHere == 0)
            {
                continue;
            }
            var gotOnOff = visit.FirstEntryExitDate.HasValue;
            // Rank first, then busier before quieter within a rank.
            var rank = gotOnOff ? 0 : routesHere >= 3 ? 1 : 2;
            stations.Add(new DiagramStation(visit.Name, visit.Lattitude, visit.Longitude,
                gotOnOff ? DiagramStationStyle.GotOnOff : DiagramStationStyle.Stopped,
                rank * 1000 + (999 - Math.Min(routesHere, 999))));
        }

        // At country scale the picture is orientation, not an inventory: only where the user got
        // on or off, and the junctions. Closer in, every visited station is worth its dot.
        var spanKm = Math.Max(
            Metres(new Coordinate(bounds.MinX, bounds.Centre.Y), new Coordinate(bounds.MaxX, bounds.Centre.Y)),
            Metres(new Coordinate(bounds.Centre.X, bounds.MinY), new Coordinate(bounds.Centre.X, bounds.MaxY))) / 1000.0;
        if (spanKm >= DiagramRenderer.AllDotsBelowKm)
        {
            stations.RemoveAll(s => s.Priority >= 2000);
        }
        return stations;
    }

    private static void AddStationLegend(List<DiagramLegendEntry> legend, IReadOnlyCollection<DiagramStation> stations)
    {
        if (stations.Any(s => s.Style == DiagramStationStyle.GotOnOff))
        {
            legend.Add(new DiagramLegendEntry("got on or off", Station: DiagramStationStyle.GotOnOff));
        }
        if (stations.Any(s => s.Style == DiagramStationStyle.Stopped))
        {
            legend.Add(new DiagramLegendEntry("visited, did not get on or off", Station: DiagramStationStyle.Stopped));
        }
        if (stations.Any(s => s.Style == DiagramStationStyle.Passed))
        {
            legend.Add(new DiagramLegendEntry("a route of theirs reaches it, no visit", Station: DiagramStationStyle.Passed));
        }
        if (stations.Any(s => s.Style == DiagramStationStyle.NotVisited))
        {
            legend.Add(new DiagramLegendEntry("not visited", Station: DiagramStationStyle.NotVisited));
        }
        if (stations.Any(s => s.Style == DiagramStationStyle.Plain))
        {
            legend.Add(new DiagramLegendEntry("stop, not an OVDB station", Station: DiagramStationStyle.Plain));
        }
    }

    private static List<DiagramPoint> Points(LineString line) =>
        line.Coordinates.Select(c => new DiagramPoint(c.X, c.Y)).ToList();

    /// <summary>The area a set of points spans, padded, and never smaller than a few kilometres.</summary>
    private static Envelope ViewAround(IEnumerable<Coordinate> points)
    {
        var view = new Envelope();
        foreach (var point in points)
        {
            view.ExpandToInclude(point);
        }
        var latitude = view.Centre.Y;
        var minHalfLat = 3000.0 / MetresPerDegree;
        var minHalfLon = minHalfLat / Math.Max(0.1, Math.Cos(latitude * Math.PI / 180.0));
        var halfLat = Math.Max(view.Height * 0.65, minHalfLat);
        var halfLon = Math.Max(view.Width * 0.65, minHalfLon);
        return new Envelope(view.Centre.X - halfLon, view.Centre.X + halfLon, view.Centre.Y - halfLat, view.Centre.Y + halfLat);
    }

    private static IEnumerable<LineString> Clip(LineString line, Envelope view)
    {
        if (!line.EnvelopeInternal.Intersects(view))
        {
            yield break;
        }
        var clipped = line.Intersection(line.Factory.ToGeometry(view));
        for (var i = 0; i < clipped.NumGeometries; i++)
        {
            if (clipped.GetGeometryN(i) is LineString { NumPoints: >= 2 } piece)
            {
                yield return piece;
            }
        }
    }

    private static string? Colour(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var hex = value.Trim();
        hex = hex.StartsWith('#') ? hex : "#" + hex;
        return hex.Length == 7 && hex.Skip(1).All(Uri.IsHexDigit) ? hex.ToUpperInvariant() : null;
    }

    private static double Metres(Coordinate a, Coordinate b)
    {
        var scale = Math.Cos((a.Y + b.Y) / 2 * Math.PI / 180.0);
        var dx = (a.X - b.X) * scale * MetresPerDegree;
        var dy = (a.Y - b.Y) * MetresPerDegree;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double MetresToLine(Coordinate at, LineString line)
    {
        // Degrees are not metres, and a degree of longitude shrinks with latitude: measure in a
        // plane scaled for this latitude.
        var scale = Math.Cos(at.Y * Math.PI / 180.0);
        var best = double.MaxValue;
        var coordinates = line.Coordinates;
        for (var i = 0; i + 1 < coordinates.Length; i++)
        {
            double ax = (coordinates[i].X - at.X) * scale, ay = coordinates[i].Y - at.Y;
            double bx = (coordinates[i + 1].X - at.X) * scale, by = coordinates[i + 1].Y - at.Y;
            double dx = bx - ax, dy = by - ay;
            var lengthSquared = dx * dx + dy * dy;
            var t = lengthSquared <= double.Epsilon ? 0 : Math.Clamp(-(ax * dx + ay * dy) / lengthSquared, 0, 1);
            double px = ax + t * dx, py = ay + t * dy;
            best = Math.Min(best, Math.Sqrt(px * px + py * py));
        }
        return best * MetresPerDegree;
    }
}
