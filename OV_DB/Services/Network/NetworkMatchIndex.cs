using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;

namespace OV_DB.Services.Network;

/// <summary>What the matcher needs of an edge; a projection of <see cref="OVDB_database.Models.NetworkEdge"/>.</summary>
public sealed record MatchableEdge(long Id, LineString Geometry, int SampleCount, MultiLineString Tracks);

/// <summary>
/// One assembled region's edges (rail and urban together) prepared for matching. An edge is a line;
/// its tracks are where the rails physically are. A route covers a sample of an edge when it runs
/// along one of the edge's tracks there and is not on another line at that point, which
/// <see cref="LineFollower"/> decides: being close is not enough, or a ride would also cover the
/// line beside it. Pure geometry, no database.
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
    /// <summary>A route runs along a track, not across it. Wide enough for coarsely drawn routes in curves.</summary>
    private const double MaxAngleDeg = 35;
    /// <summary>Tracks lie at most this far from the line they were merged into.</summary>
    public const double TrackReachM = 80;

    private enum Sample : byte { None, Stray, Covered }

    private readonly long[] _edgeIds;
    private readonly Coordinate[][][] _probes;      // per edge, per sample: its position on each track
    private readonly LineFollower _follower;

    public NetworkGeo.LocalProjection Projection { get; }
    public int EdgeCount => _edgeIds.Length;

    public NetworkMatchIndex(IReadOnlyList<MatchableEdge> edges, NetworkGeo.LocalProjection projection)
    {
        Projection = projection;
        _edgeIds = new long[edges.Count];
        _probes = new Coordinate[edges.Count][][];
        var allTracks = new SegmentGrid();
        var ends = new (Coordinate, Coordinate)[edges.Count];
        for (var i = 0; i < edges.Count; i++)
        {
            var edge = edges[i];
            _edgeIds[i] = edge.Id;
            var line = projection.Project(edge.Geometry.Coordinates);
            var tracks = edge.Tracks == null || edge.Tracks.IsEmpty
                ? [line]
                : edge.Tracks.Geometries.Select(g => projection.Project(g.Coordinates)).ToList();
            foreach (var track in tracks)
                allTracks.Add(track, i);

            _probes[i] = BuildProbes(line, edge.SampleCount, tracks);
            ends[i] = (line[0], line[^1]);
        }
        _follower = new LineFollower(allTracks, ends);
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

        foreach (var (edge, part) in _follower.Follow(Projection.Project(routeGeometry.Coordinates), StrayToleranceM, MaxAngleDeg))
        {
            var samples = new Sample[_probes[edge].Length];
            for (var s = 0; s < samples.Length; s++)
                samples[s] = Judge(_probes[edge][s], part);
            var bits = Bridge(samples);
            if (IsStored(NetworkLattice.PopCount(bits), bits.Length))
                result[_edgeIds[edge]] = bits;
        }
        return result;
    }

    /// <summary>How near the route comes to the edge's tracks at one sample. Which way it runs has been settled by then.</summary>
    private static Sample Judge(Coordinate[] probes, SegmentGrid route)
    {
        var result = Sample.None;
        foreach (var probe in probes)
        {
            if (route.Nearest(probe, StrayToleranceM, 0, 180) is not { } hit)
                continue;
            if (hit.Distance <= ToleranceM)
                return Sample.Covered;
            result = Sample.Stray;
        }
        return result;
    }

    /// <summary>
    /// Counts short stretches where the route strays as covered when it is on the track before or
    /// after them, and a single sample it misses at a kink or at the very end of the edge.
    /// </summary>
    private static bool[] Bridge(Sample[] samples)
    {
        var bits = samples.Select(s => s == Sample.Covered).ToArray();
        for (var i = 0; i < samples.Length;)
        {
            if (samples[i] == Sample.Covered)
            {
                i++;
                continue;
            }
            var j = i;
            var strays = true;
            for (; j < samples.Length && samples[j] != Sample.Covered; j++)
                strays &= samples[j] == Sample.Stray;
            var length = j - i;
            if (length < samples.Length && length <= (strays ? MaxStraySamples : 1))
                Array.Fill(bits, true, i, length);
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

    private static Coordinate[][] BuildProbes(Coordinate[] line, int sampleCount, List<Coordinate[]> tracks)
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
            var probes = new List<Coordinate>(tracks.Count);
            for (var t = 0; t < tracks.Count; t++)
            {
                var track = t;
                if (grid.Nearest(sample, TrackReachM, bearing, MaxAngleDeg, owner => owner == track) is { } hit)
                    probes.Add(hit.Point);
            }
            // A bend or a gap in the tracks: fall back to the line, so that no sample is unreachable.
            return probes.Count > 0 ? probes.ToArray() : [sample];
        }).ToArray();
    }
}
