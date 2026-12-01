#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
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

    /// <summary>A dot is the user's record of a station over all their travel, not a statement about the trips drawn.</summary>
    public const string StationRecordNote =
        "A station's dot shows the user's own record of it over all their travel (got on/off there, or only stopped), not what happened on the trips drawn.";

    private sealed record RouteLine(int RouteId, LineString Line, string Colour, int? TypeId, string? TypeName, string? TypeNameNL,
        bool IsTrain = true, string? From = null, string? To = null);

    /// <summary>Most stations a region's diagram draws: beyond this the dots are a grey smear.</summary>
    public const int MaxRegionStations = 3000;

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
        var drawnRoutes = lines.Count;

        var notes = new List<string>();
        // Asked for a region: draw that region, not every trip that touched it in full.
        if (filter?.Regions is { Length: > 0 } regionIds && await RegionShapeAsync(regionIds, cancellationToken) is { } area)
        {
            var whole = lines.Count;
            lines = ClipTo(lines, area);
            notes.Add($"Cut to the region(s) asked for: routes running on beyond it are drawn only inside ({whole} routes, {lines.Select(l => l.RouteId).Distinct().Count()} with a part inside).");
            if (lines.Count == 0)
            {
                throw new McpException("None of these routes has a part inside the region, so there is nothing to draw.");
            }
        }

        var stations = await VisitedStationsNearAsync(userId, lines, cancellationToken);
        stations.AddRange(RouteEndsOffRail(lines, stations));
        var legend = lines
            .GroupBy(l => (l.TypeId, l.Colour))
            .OrderByDescending(g => g.Count())
            // Every type drawn gets its row, a short ferry included; past ten the legend is a list.
            .Take(10)
            .Select(g => new DiagramLegendEntry(g.First().TypeId == null ? "no type" : McpLookups.Pick(dutch, g.First().TypeName, g.First().TypeNameNL), g.Key.Colour))
            .ToList();
        AddStationLegend(legend, stations);

        if (routeIds.Count > drawnRoutes)
        {
            notes.Add($"{routeIds.Count - drawnRoutes} route(s) have no geometry and are not drawn.");
        }
        notes.Add("Only stations the user has visited are drawn, and the ends of walks, rides and other non-rail routes; their names are the picture's landmarks.");
        notes.Add(StationRecordNote);

        return new DiagramSubject(
            new DiagramRequest(lines.Select(l => new DiagramLine(Points(l.Line), l.Colour)).ToList(), stations, legend),
            lines.Select(l => l.RouteId).Distinct().Count(), set.Trips.Count, notes);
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
        var drawnLegs = new List<LineString>();
        var stretches = new Dictionary<(int, int), int>();
        var labelledLegs = new List<(LineString Line, int Index)>();
        JourneyNode? arrivedAt = null;
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            var line = lines[leg.RouteId];
            var (first, last) = (NodeAt(line.Line.Coordinates[0]), NodeAt(line.Line.Coordinates[^1]));
            // A leg over track an earlier leg already used (there and back, say) is drawn beside it,
            // alternately left and right, so neither hides the other or its number.
            var repeats = drawnLegs.Count(earlier => SameTrack(line.Line, earlier));
            var offset = repeats == 0 ? 0f : (repeats % 2 == 1 ? 1 : -1) * 5f * ((repeats + 1) / 2);
            drawnLegs.Add(line.Line);
            // Legs between the same two places share one number label: "3·8·9" on the stretch
            // ridden three times says it, where three numbers on a short stretch have no room.
            // The same stretch: the same two places, or each leg running along the other for most of
            // its length (ends a few hundred metres apart still make one stretch).
            var stretch = (Math.Min(nodes.IndexOf(first), nodes.IndexOf(last)), Math.Max(nodes.IndexOf(first), nodes.IndexOf(last)));
            string? number = (ordered.IndexOf(leg) + 1).ToString(CultureInfo.InvariantCulture);
            var labelled = stretches.TryGetValue(stretch, out var byEnds) ? byEnds
                : labelledLegs.FindIndex(earlier => SameTrack(line.Line, earlier.Line) && SameTrack(earlier.Line, line.Line)) is >= 0 and var byTrack ? labelledLegs[byTrack].Index
                : -1;
            if (labelled >= 0)
            {
                diagramLines[labelled] = diagramLines[labelled] with { Badge = diagramLines[labelled].Badge + "·" + number };
                number = null;
            }
            else
            {
                stretches[stretch] = diagramLines.Count;
                labelledLegs.Add((line.Line, diagramLines.Count));
            }
            diagramLines.Add(new DiagramLine(Points(line.Line), line.Colour, Badge: number, Offset: offset));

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

        var notes = new List<string>
        {
            "Numbers on the lines are the legs in the order ridden; legs over the same stretch share one label (\"3·8·9\"). " +
            "Times at a station are stays, arrival–departure, local; 'dep' and 'arr' mark the start and end of the day."
        };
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
        /// <summary>
        /// The times at this station as stays: "11:51–12:51" is arrived and left again; a lone
        /// departure (the start of the day) or arrival (the end) says which it is.
        /// </summary>
        public string? Times()
        {
            var events = Arrivals.Where(t => t.HasValue).Select(t => (At: t!.Value, Arrival: true))
                .Concat(Departures.Where(t => t.HasValue).Select(t => (At: t!.Value, Arrival: false)))
                .OrderBy(e => e.At)
                .ThenBy(e => e.Arrival ? 0 : 1)
                .ToList();
            static string Clock(DateTime t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);
            var parts = new List<string>();
            for (var i = 0; i < events.Count; i++)
            {
                if (events[i].Arrival && i + 1 < events.Count && !events[i + 1].Arrival)
                {
                    parts.Add($"{Clock(events[i].At)}–{Clock(events[i + 1].At)}");
                    i++;
                }
                else
                {
                    parts.Add((events[i].Arrival ? "arr " : "dep ") + Clock(events[i].At));
                }
            }
            return parts.Count == 0 ? null : string.Join(" · ", parts);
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

    public async Task<DiagramSubject> ForStationsAsync(int userId, int[]? stationIds, CancellationToken cancellationToken, int? regionId = null)
    {
        var ids = (stationIds ?? []).Distinct().ToList();
        if (regionId is { } region)
        {
            if (ids.Count > 0)
            {
                throw new McpException("Give station_ids or region_id for a stations diagram, not both.");
            }
            return await ForRegionStationsAsync(userId, region, cancellationToken);
        }
        if (ids.Count == 0)
        {
            throw new McpException("A stations diagram needs station_ids (from resolve, kind 'station'), or a region_id for all of a region's stations.");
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
        notes.Add("The grey lines are the user's own routes through these stations, cut to the area; other railway lines are not drawn.");
        return new DiagramSubject(new DiagramRequest(lines, stations, legend), drawnRoutes, 0, notes);
    }

    /// <summary>All of a region's stations, by the user's record, over their own routes in that region.</summary>
    private async Task<DiagramSubject> ForRegionStationsAsync(int userId, int regionId, CancellationToken cancellationToken)
    {
        var found = await dbContext.Stations.AsNoTracking()
            .Where(st => st.Regions.Any(r => r.Id == regionId) && !st.Hidden && !st.Special)
            .Select(st => new { st.Id, st.Name, st.Lattitude, st.Longitude })
            .ToListAsync(cancellationToken);
        if (found.Count == 0)
        {
            throw new McpException($"Region {regionId} has no stations (or is not a region). Use resolve with kind 'region' to find the id.");
        }
        if (found.Count > MaxRegionStations)
        {
            throw new McpException($"Region {regionId} has {found.Count} stations, more than a diagram can show ({MaxRegionStations}). Draw one of its provinces or states instead (resolve, kind 'region').");
        }
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && v.Station.Regions.Any(r => r.Id == regionId))
            .Select(v => new { v.StationId, v.FirstEntryExitDate })
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        // Too many to name them all: where the user got on or off first, the rest as room allows.
        var stations = found.Select(st =>
        {
            var style = !visits.TryGetValue(st.Id, out var visit) ? DiagramStationStyle.NotVisited
                : visit.FirstEntryExitDate.HasValue ? DiagramStationStyle.GotOnOff
                : DiagramStationStyle.Stopped;
            var rank = style switch { DiagramStationStyle.GotOnOff => 0, DiagramStationStyle.Stopped => 1, _ => 2 };
            return new DiagramStation(st.Name, st.Lattitude, st.Longitude, style, rank * 10000, MustLabel: found.Count <= 40);
        }).ToList();

        // The user's routes in this region, cut to it.
        var routeIds = await dbContext.Routes.AsNoTracking()
            .Where(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId) && r.Regions.Any(g => g.Id == regionId))
            .Select(r => r.RouteId)
            .Take(MaxRoutes)
            .ToListAsync(cancellationToken);
        var routes = await LoadLinesAsync(routeIds, cancellationToken);
        if (await RegionShapeAsync([regionId], cancellationToken) is { } area)
        {
            routes = ClipTo(routes, area);
        }
        var lines = routes.Select(r => new DiagramLine(Points(r.Line), FallbackColour)).ToList();

        var legend = new List<DiagramLegendEntry>();
        AddStationLegend(legend, stations);
        if (lines.Count > 0)
        {
            legend.Add(new DiagramLegendEntry("the user's routes", FallbackColour));
        }
        var notes = new List<string>
        {
            $"{found.Count} stations: {visits.Count} with a visit record ({visits.Values.Count(v => v.FirstEntryExitDate.HasValue)} got on or off), {found.Count - visits.Count} without.",
            "Not every station can be named at this scale: where the user got on or off comes first. station_history with this region_id lists them all.",
            "The grey lines are the user's own routes in the region; other railway lines are not drawn."
        };
        return new DiagramSubject(new DiagramRequest(lines, stations, legend), routes.Select(r => r.RouteId).Distinct().Count(), 0, notes);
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
        var (section, matched) = await osmLines.MatchDistinctAsync(OsmLineReader.Section(relation, fromStop, toStop), cancellationToken, relation);

        var stationIds = matched.Where(m => m != null).Select(m => m!.StationId).Distinct().ToList();
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && stationIds.Contains(v.StationId))
            .Select(v => new { v.StationId, v.FirstEntryExitDate })
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        // Which of the user's routes reach each station: for the dot (reached or not) and to draw
        // those routes underneath, so the plan is seen against what is already theirs.
        var reached = new Dictionary<int, int>();
        var routeIds = new HashSet<int>();
        // Per stop that is no station, the routes passing it, and which of them are the user's.
        var stopRoutes = new Dictionary<int, List<int>>();
        var usersRoutes = new HashSet<int>();
        var indexReady = true;
        if (!waitForIndex && !await matcher.IsRouteIndexWarmAsync(cancellationToken))
        {
            // Ask for it to be built, so the next picture has it, and draw this one without.
            warmupQueue.TryEnqueue(userId);
            indexReady = false;
        }
        if (indexReady)
        {
            await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
            foreach (var stationId in stationIds)
            {
                var found = await matcher.FindStationTripsAsync(userId, stationId, cancellationToken);
                reached[stationId] = found.Offered.Count;
                routeIds.UnionWith(found.Offered.Select(c => c.RouteId));
            }
            // A tram, metro or bus stop is no OVDB station: the user's routes passing it are found by
            // where it is, or the picture of a city line would show nothing of theirs underneath.
            var nearStops = new HashSet<int>();
            for (var i = 0; i < section.Count; i++)
            {
                if (matched[i] == null)
                {
                    stopRoutes[i] = (await matcher.FindRoutesNearAsync(section[i].Lat, section[i].Lon, StopRouteMetres, cancellationToken)).Keys.ToList();
                    nearStops.UnionWith(stopRoutes[i]);
                }
            }
            if (nearStops.Count > 0)
            {
                var candidates = nearStops.ToList();
                usersRoutes.UnionWith(await dbContext.Routes.AsNoTracking()
                    .Where(r => candidates.Contains(r.RouteId) && r.RouteMaps.Any(rm => rm.Map.UserId == userId))
                    .Select(r => r.RouteId)
                    .ToListAsync(cancellationToken));
                routeIds.UnionWith(usersRoutes);
            }
        }

        var stations = new List<DiagramStation>();
        var drawn = new HashSet<int>();
        // Where the user got on or off is what they know the line by: on a dense city line it is
        // named even in a crowded centre, as long as there are only a few such stations.
        var gotOnOffHere = stationIds.Count(id => visits.TryGetValue(id, out var v) && v.FirstEntryExitDate.HasValue);
        for (var i = 0; i < section.Count; i++)
        {
            var stop = section[i];
            var end = i == 0 || i == section.Count - 1;
            if (matched[i] is not { } station)
            {
                // A stop where more of the user's own routes pass is more likely one they know (the
                // city's main station, a transfer), so it is named before the stops in between.
                var theirs = stopRoutes.TryGetValue(i, out var passing) ? passing.Count(usersRoutes.Contains) : 0;
                var plainRank = theirs > 0 ? 3500 - Math.Min(theirs, 499) : 4000 + i;
                stations.Add(new DiagramStation(OsmLineReader.StopName(stop), stop.Lat, stop.Lon, DiagramStationStyle.Plain, end ? 0 : plainRank, MustLabel: end || section.Count <= NameEveryStopUpTo));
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
            var known = style == DiagramStationStyle.GotOnOff && gotOnOffHere <= MustNameGotOnOffUpTo;
            stations.Add(new DiagramStation(station.StationName, stop.Lat, stop.Lon, style, end ? 0 : rank + i, MustLabel: end || known || section.Count <= NameEveryStopUpTo));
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
        // The planned line is drawn over the user's own routes (the renderer puts dashed lines last):
        // where they have a route along it, grey shows between the dashes.
        var colour = Colour(relation.Tags.GetValueOrDefault("colour")) is { } own && Visible(own) ? own : PlannedColour;
        var lines = new List<DiagramLine> { new(track, colour, Dashed: true) };
        var drawnRoutes = 0;
        foreach (var route in await LoadLinesAsync(routeIds.Take(MaxRoutes).ToList(), cancellationToken))
        {
            var before = lines.Count;
            lines.AddRange(Clip(route.Line, view).Select(piece => new DiagramLine(Points(piece), FallbackColour)));
            drawnRoutes += lines.Count > before ? 1 : 0;
        }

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
        notes.Add("Where grey shows between the dashes, the user has a route along the line; dashes on bare canvas would be new track for them.");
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
                TypeNameNL = r.RouteType.NameNL,
                IsTrain = (bool?)r.RouteType.IsTrain,
                r.From,
                r.To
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
            // By type, as the legend says: a route's own colour (an operator's livery, say) only where it has no type.
            lines.Add(new RouteLine(row.RouteId, line, Colour(row.TypeColour) ?? Colour(row.OverrideColour) ?? FallbackColour,
                row.RouteTypeId, row.TypeName, row.TypeNameNL, row.IsTrain ?? true, row.From, row.To));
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
            legend.Add(new DiagramLegendEntry("got on or off here (ever)", Station: DiagramStationStyle.GotOnOff));
        }
        if (stations.Any(s => s.Style == DiagramStationStyle.Stopped))
        {
            legend.Add(new DiagramLegendEntry("stopped here, never got on or off", Station: DiagramStationStyle.Stopped));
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
            legend.Add(new DiagramLegendEntry("stop or route end, not a railway station", Station: DiagramStationStyle.Plain));
        }
    }

    /// <summary>Up to this many stops, a line's diagram names every one.</summary>
    private const int NameEveryStopUpTo = 30;

    /// <summary>Up to how many stations where the user got on or off a line picture always names.</summary>
    private const int MustNameGotOnOffUpTo = 6;
    /// <summary>How close a route must pass a stop that is no OVDB station to be drawn under the line.</summary>
    private const double StopRouteMetres = 100.0;

    /// <summary>
    /// The named ends of walks, rides and other routes that are no train: their start and finish are
    /// rarely railway stations, so without this a walking map has no names at all.
    /// </summary>
    private static IEnumerable<DiagramStation> RouteEndsOffRail(List<RouteLine> lines, List<DiagramStation> stations)
    {
        var placed = stations.Select(st => new Coordinate(st.Lon, st.Lat)).ToList();
        var added = new List<(string Name, Coordinate At)>();
        foreach (var route in lines.Where(l => !l.IsTrain))
        {
            foreach (var (name, at) in new[] { (route.From, route.Line.Coordinates[0]), (route.To, route.Line.Coordinates[^1]) })
            {
                if (string.IsNullOrWhiteSpace(name)
                    || placed.Any(c => Metres(c, at) <= NearLineMetres)
                    || added.Any(a => Metres(a.At, at) <= SameNodeMetres && string.Equals(a.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                added.Add((name.Trim(), at));
                yield return new DiagramStation(name.Trim(), at.Y, at.X, DiagramStationStyle.Plain, 5000 + added.Count);
            }
        }
    }

    /// <summary>Whether two legs run on the same track for most of the first one's length.</summary>
    private static bool SameTrack(LineString line, LineString earlier)
    {
        if (!line.EnvelopeInternal.Intersects(earlier.EnvelopeInternal))
        {
            return false;
        }
        var coordinates = line.Coordinates;
        var step = Math.Max(1, coordinates.Length / 20);
        int near = 0, sampled = 0;
        for (var i = 0; i < coordinates.Length; i += step)
        {
            sampled++;
            near += MetresToLine(coordinates[i], earlier) <= 150 ? 1 : 0;
        }
        return sampled > 0 && near * 2 > sampled;
    }

    /// <summary>The regions' outlines as one shape, simplified to about 200 m: plenty to cut lines with, and quick.</summary>
    private async Task<IPreparedGeometry?> RegionShapeAsync(IReadOnlyCollection<int> regionIds, CancellationToken cancellationToken)
    {
        var ids = regionIds.Distinct().ToList();
        var shapes = await dbContext.Regions.AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .Select(r => r.Geometry)
            .ToListAsync(cancellationToken);
        var simplified = shapes
            .Where(g => g != null && !g.IsEmpty)
            .Select(g => TopologyPreservingSimplifier.Simplify(g, 200.0 / MetresPerDegree))
            .ToList();
        if (simplified.Count == 0)
        {
            return null;
        }
        var union = simplified.Count == 1 ? simplified[0] : NetTopologySuite.Operation.Union.UnaryUnionOp.Union(simplified);
        return PreparedGeometryFactory.Prepare(union);
    }

    /// <summary>Each route cut to the area: whole when inside, in pieces when it crosses the edge, gone when outside.</summary>
    private static List<RouteLine> ClipTo(List<RouteLine> lines, IPreparedGeometry area)
    {
        var clipped = new List<RouteLine>();
        foreach (var route in lines)
        {
            if (!area.Intersects(route.Line))
            {
                continue;
            }
            if (area.ContainsProperly(route.Line))
            {
                clipped.Add(route);
                continue;
            }
            var inside = area.Geometry.Intersection(route.Line);
            for (var i = 0; i < inside.NumGeometries; i++)
            {
                if (inside.GetGeometryN(i) is LineString { NumPoints: >= 2 } piece)
                {
                    clipped.Add(route with { Line = piece });
                }
            }
        }
        return clipped;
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

    /// <summary>
    /// Whether a line's own colour shows as a dashed line on the light canvas: Amsterdam's metro 54
    /// is a yellow that vanishes there. At least 2:1 contrast with white, by relative luminance.
    /// </summary>
    public static bool Visible(string hex)
    {
        static double Channel(string hex, int at)
        {
            var value = Convert.ToInt32(hex.Substring(at, 2), 16) / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        var luminance = 0.2126 * Channel(hex, 1) + 0.7152 * Channel(hex, 3) + 0.0722 * Channel(hex, 5);
        return 1.05 / (luminance + 0.05) >= 2.0;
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
