using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace OV_DB.Services.Network;

/// <summary>What the matcher needs of an edge; a projection of <see cref="OVDB_database.Models.NetworkEdge"/>.</summary>
public sealed record MatchableEdge(long Id, LineString Geometry, int SampleCount, MultiLineString Tracks);

/// <summary>
/// One assembled region's edges (rail and urban together) prepared for matching. An edge is a line;
/// its tracks are where the rails physically are. A route covers a sample of an edge when it runs
/// along one of the edge's tracks there and no other line's track is nearer to it: being close is
/// not enough, or a ride would also cover the line beside it. Pure geometry, no database.
/// </summary>
public sealed class NetworkMatchIndex
{
    /// <summary>A route this near its track covers it outright.</summary>
    public const double ToleranceM = 15;
    /// <summary>A GPS trace may stray this far, between stretches that are within <see cref="ToleranceM"/>.</summary>
    public const double StrayToleranceM = 40;
    /// <summary>How long (~500 m) such a stray stretch may be.</summary>
    private const int MaxStraySamples = 20;
    /// <summary>A row exists from this many covered samples (~100 m).</summary>
    public const int MinStoredSamples = 4;
    /// <summary>Another line has to be this much nearer to win; also the slack for rounding in route coordinates.</summary>
    private const double NearerM = 0.5;
    /// <summary>A route runs along a track, not across it. Wide enough for coarsely drawn routes in curves.</summary>
    private const double MaxAngleDeg = 35;
    /// <summary>Tracks lie at most this far from the line they were merged into.</summary>
    public const double TrackReachM = 80;
    private const double RouteWindowM = 5_000;

    private readonly record struct Probe(Coordinate Point, double Bearing);
    private enum Sample : byte { None, Stray, Covered }

    private readonly long[] _edgeIds;
    private readonly Probe[][][] _probes;      // per edge, per sample: its position on each track
    private readonly STRtree<int> _tree = new();
    private readonly SegmentGrid _tracks = new();

    public NetworkGeo.LocalProjection Projection { get; }
    public int EdgeCount => _edgeIds.Length;

    public NetworkMatchIndex(IReadOnlyList<MatchableEdge> edges, NetworkGeo.LocalProjection projection)
    {
        Projection = projection;
        _edgeIds = new long[edges.Count];
        _probes = new Probe[edges.Count][][];
        for (var i = 0; i < edges.Count; i++)
        {
            var edge = edges[i];
            _edgeIds[i] = edge.Id;
            var line = projection.Project(edge.Geometry.Coordinates);
            var tracks = edge.Tracks == null || edge.Tracks.IsEmpty
                ? [line]
                : edge.Tracks.Geometries.Select(g => projection.Project(g.Coordinates)).ToList();
            foreach (var track in tracks)
                _tracks.Add(track, i);

            _probes[i] = BuildProbes(line, edge.SampleCount, tracks);
            var envelope = ParallelDedup.EnvelopeOf(line);
            foreach (var probe in _probes[i].SelectMany(p => p))
                envelope.ExpandToInclude(probe.Point);
            _tree.Insert(envelope, i);
        }
        _tree.Build();
    }

    /// <summary>
    /// Match one route: per edge it runs along, the samples it covers. Only edges with at least
    /// <see cref="MinStoredSamples"/> covered samples (or, on a shorter edge, all of them) are returned.
    /// </summary>
    public Dictionary<long, bool[]> Match(LineString routeGeometry)
    {
        var result = new Dictionary<long, bool[]>();
        if (routeGeometry == null || routeGeometry.Coordinates.Length < 2)
            return result;

        var routeCoords = Projection.Project(routeGeometry.Coordinates);
        var route = new SegmentGrid();
        route.Add(routeCoords, 0);

        foreach (var edge in Candidates(routeCoords))
        {
            var samples = new Sample[_probes[edge].Length];
            for (var s = 0; s < samples.Length; s++)
                samples[s] = Judge(edge, _probes[edge][s], route);
            var bits = Bridge(samples);
            if (IsStored(NetworkLattice.PopCount(bits), bits.Length))
                result[_edgeIds[edge]] = bits;
        }
        return result;
    }

    /// <summary>Edges near the route, by windows along it and never by its whole envelope: a cross-country route's box covers half the network.</summary>
    private HashSet<int> Candidates(Coordinate[] route)
    {
        var candidates = new HashSet<int>();
        var window = new Envelope(route[0]);
        var windowM = 0d;
        for (var i = 1; i < route.Length; i++)
        {
            window.ExpandToInclude(route[i]);
            windowM += route[i - 1].Distance(route[i]);
            if (windowM >= RouteWindowM || i == route.Length - 1)
            {
                window.ExpandBy(StrayToleranceM);
                candidates.UnionWith(_tree.Query(window));
                window = new Envelope(route[i]);
                windowM = 0;
            }
        }
        return candidates;
    }

    private Sample Judge(int edge, Probe[] probes, SegmentGrid route)
    {
        SegmentGrid.Hit? nearest = null;
        foreach (var probe in probes)
        {
            var hit = route.Nearest(probe.Point, nearest?.Distance ?? StrayToleranceM, probe.Bearing, MaxAngleDeg);
            if (hit != null && (nearest == null || hit.Value.Distance < nearest.Value.Distance))
                nearest = hit;
        }
        if (nearest is not { } mine)
            return Sample.None;
        // Seen from the route: is it running along another line instead? Never for a route that
        // lies on this track, which is nearly all of them.
        if (mine.Distance > NearerM
            && _tracks.Nearest(mine.Point, mine.Distance - NearerM, mine.Bearing, MaxAngleDeg, owner => owner != edge) != null)
            return Sample.None;
        return mine.Distance <= ToleranceM ? Sample.Covered : Sample.Stray;
    }

    /// <summary>Counts short stray stretches as covered where the route is on the track before or after them.</summary>
    private static bool[] Bridge(Sample[] samples)
    {
        var bits = samples.Select(s => s == Sample.Covered).ToArray();
        for (var i = 0; i < samples.Length;)
        {
            if (samples[i] != Sample.Stray)
            {
                i++;
                continue;
            }
            var j = i;
            while (j < samples.Length && samples[j] == Sample.Stray)
                j++;
            var before = i == 0 || samples[i - 1] == Sample.Covered;
            var after = j == samples.Length || samples[j] == Sample.Covered;
            if (before && after && j - i <= MaxStraySamples && j - i < samples.Length)
                Array.Fill(bits, true, i, j - i);
            i = j;
        }
        return bits;
    }

    /// <summary>
    /// Enough evidence to store a row: <see cref="MinStoredSamples"/> covered samples, or, on an
    /// edge too short to have that many (a sub-50 m junction connector), every sample. Without
    /// the second clause such slivers could never be covered and completion could never reach 100%.
    /// </summary>
    internal static bool IsStored(int covered, int sampleCount) =>
        covered >= MinStoredSamples || (sampleCount < MinStoredSamples && covered == sampleCount && covered > 0);

    private static Probe[][] BuildProbes(Coordinate[] line, int sampleCount, List<Coordinate[]> tracks)
    {
        var grid = new SegmentGrid();
        for (var t = 0; t < tracks.Count; t++)
            grid.Add(tracks[t], t);
        var own = new SegmentGrid();
        own.Add(line, 0);

        return NetworkLattice.Sample(line, sampleCount).Select(sample =>
        {
            // On the line itself, so this only asks for its direction here.
            var bearing = own.Nearest(sample, 1, 0, 90)?.Bearing ?? 0;
            var probes = new List<Probe>(tracks.Count);
            for (var t = 0; t < tracks.Count; t++)
            {
                var track = t;
                if (grid.Nearest(sample, TrackReachM, bearing, MaxAngleDeg, owner => owner == track) is { } hit)
                    probes.Add(new Probe(hit.Point, hit.Bearing));
            }
            // A bend or a gap in the tracks: fall back to the line, so that no sample is unreachable.
            return probes.Count > 0 ? probes.ToArray() : [new Probe(sample, bearing)];
        }).ToArray();
    }
}
