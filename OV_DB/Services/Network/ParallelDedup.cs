using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace OV_DB.Services.Network;

/// <summary>
/// Collapses parallel tracks of one line into a single drawn and counted line, per sample, with
/// no centerline synthesis (design doc 4.5). Which tracks are one line is <see cref="LineIdentity"/>'s call.
///
/// A sample of an edge is a SHADOW when a higher-priority (longer; total order) edge of the same
/// passenger flag and line runs bearing-aligned within reach of it. Shadow runs leave the map and
/// the km arithmetic. Visible samples are pulled to the mean of themselves and their aligned
/// partners within AverageDistM, so a track pair renders as one line down the corridor middle.
/// Where the rails really are is kept separately (<see cref="AttachTracks"/>), for matching.
/// </summary>
public static class ParallelDedup
{
    public const double RailHideDistM = 25;
    public const double UrbanHideDistM = 35;
    /// <summary>Tracks tagged as the same line stay one line where they spread out, around a station or a flyover.</summary>
    private const double SameLineHideDistM = 60;
    private const double AverageDistM = 15;
    private const double BearingTolDeg = 20;
    private const double AttachAngleDeg = 35;
    private const double SampleSpacingM = 25;
    /// <summary>Runs shorter than this flip to their surroundings: crossover gaps must not shred edges.</summary>
    private const int SmoothRunSamples = 6; // ~150 m
    /// <summary>
    /// A visible run with shadow on BOTH sides is corridor flicker — the partner track weaving
    /// across the hide distance as a wide shared right-of-way narrows and widens. Only while the
    /// partner stays within FlickerReachM: a track that swings out further is a line of its own there,
    /// and hiding it would leave nothing for a ride over it to cover.
    /// </summary>
    private const int VisibleFlickerSamples = 40; // ~1 km
    /// <summary>Within <see cref="NetworkMatchIndex.TrackReachM"/>, so that hidden track is still attached to its partner.</summary>
    private const double FlickerReachM = 70;
    private const double MinPieceKm = 0.05;

    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);

    private sealed class Sampled
    {
        public Coordinate[] Geo;
        public Coordinate[] Proj;
        public double[] BearingDeg;
        private SegmentGrid _grid;
        public SegmentGrid Grid
        {
            get
            {
                if (_grid == null)
                {
                    _grid = new SegmentGrid();
                    _grid.Add(Proj, 0);
                }
                return _grid;
            }
        }
    }

    public static double HideDistFor(OVDB_database.Models.NetworkMode mode) =>
        mode == OVDB_database.Models.NetworkMode.UrbanRail ? UrbanHideDistM : RailHideDistM;

    public static List<NetworkEdgeDraft> Apply(List<NetworkEdgeDraft> edges, NetworkGeo.LocalProjection projection, double hideDistM, bool useRefs)
    {
        if (edges.Count < 2)
            return edges;

        var sampled = new Sampled[edges.Count];
        var tree = new STRtree<int>();
        for (var i = 0; i < edges.Count; i++)
        {
            sampled[i] = SampleAlongSegments(edges[i].Geometry.Coordinates, projection);
            tree.Insert(EnvelopeOf(sampled[i].Proj), i);
        }
        tree.Build();

        var rank = new int[edges.Count];
        var byLength = Enumerable.Range(0, edges.Count).OrderBy(i => edges[i].LengthKm).ThenBy(i => i).ToArray();
        for (var r = 0; r < byLength.Length; r++)
            rank[byLength[r]] = r;

        var result = new List<NetworkEdgeDraft>(edges.Count);
        for (var i = 0; i < edges.Count; i++)
        {
            var mine = sampled[i];
            var queryEnvelope = EnvelopeOf(mine.Proj);
            queryEnvelope.ExpandBy(SameLineHideDistM);
            var candidates = tree.Query(queryEnvelope)
                .Where(j => j != i && edges[j].IsPassenger == edges[i].IsPassenger)
                .Select(j => (Index: j, Match: LineIdentity.Compare(edges[i], edges[j], useRefs)))
                .Where(c => c.Match != LineMatch.Different)
                .Select(c => (c.Index, Reach: c.Match == LineMatch.Same ? SameLineHideDistM : hideDistM))
                .OrderByDescending(c => rank[c.Index])
                .ToList();
            if (candidates.Count == 0)
            {
                result.Add(edges[i]);
                continue;
            }

            var shadow = new bool[mine.Geo.Length];
            var adjustedGeo = (Coordinate[])mine.Geo.Clone();
            for (var s = 0; s < mine.Geo.Length; s++)
            {
                var sumX = mine.Proj[s].X;
                var sumY = mine.Proj[s].Y;
                var count = 1;
                foreach (var (j, reach) in candidates)
                {
                    var partner = NearestAligned(mine.Proj[s], mine.BearingDeg[s], sampled[j], reach);
                    if (partner == null)
                        continue;
                    if (rank[j] > rank[i])
                    {
                        shadow[s] = true;
                        break;
                    }
                    if (partner.Value.Dist <= AverageDistM)
                    {
                        sumX += partner.Value.Point.X;
                        sumY += partner.Value.Point.Y;
                        count++;
                    }
                }
                if (!shadow[s] && count > 1)
                    adjustedGeo[s] = projection.Unproject(new Coordinate(sumX / count, sumY / count));
            }

            SmoothRuns(shadow);
            FlipInteriorVisibleRuns(shadow, s => candidates.Any(c => rank[c.Index] > rank[i]
                && sampled[c.Index].Grid.Nearest(mine.Proj[s], FlickerReachM, mine.BearingDeg[s], AttachAngleDeg) != null));
            if (!shadow.Any(x => x))
            {
                result.Add(MakeEdge(edges[i], adjustedGeo, 0, adjustedGeo.Length) ?? edges[i]);
                continue;
            }

            var start = -1;
            for (var s = 0; s <= shadow.Length; s++)
            {
                var visible = s < shadow.Length && !shadow[s];
                if (visible && start < 0)
                    start = s;
                if (!visible && start >= 0)
                {
                    var piece = MakeEdge(edges[i], adjustedGeo, start, s);
                    if (piece != null)
                        result.Add(piece);
                    start = -1;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Whether <c>ref</c> holds line numbers in this data. In some places it numbers the individual
    /// tracks instead, and using it would then split every double-track line. Line numbers are
    /// mostly equal between neighbouring tracks; track numbers never are.
    /// </summary>
    public static bool RefsIdentifyLines(List<NetworkEdgeDraft> edges, NetworkGeo.LocalProjection projection)
    {
        var grid = new SegmentGrid();
        var lines = edges.Select(e => e.Ref == null ? null : projection.Project(e.Geometry.Coordinates)).ToList();
        for (var i = 0; i < edges.Count; i++)
            if (lines[i] != null)
                grid.Add(lines[i], i);

        int same = 0, different = 0;
        for (var i = 0; i < edges.Count; i++)
        {
            if (lines[i] == null)
                continue;
            for (var k = 1; k < lines[i].Length; k++)
            {
                var middle = new Coordinate((lines[i][k - 1].X + lines[i][k].X) / 2, (lines[i][k - 1].Y + lines[i][k].Y) / 2);
                var neighbour = grid.Nearest(middle, RailHideDistM, SegmentGrid.Bearing(lines[i][k - 1], lines[i][k]), BearingTolDeg, owner => owner != i);
                if (neighbour == null)
                    continue;
                if (LineIdentity.SharesRef(edges[i].Ref, edges[neighbour.Value.Owner].Ref)) same++; else different++;
            }
        }
        return same >= different;
    }

    /// <summary>
    /// Give every final edge the physical tracks of its line that run along it, cut to fit: a track
    /// passing several stations belongs in part to each of the edges between them. Must run on the
    /// final edge list, after all cuts.
    /// </summary>
    public static void AttachTracks(List<NetworkEdgeDraft> edges, List<NetworkEdgeDraft> tracks, NetworkGeo.LocalProjection projection, bool useRefs)
    {
        var grid = new SegmentGrid();
        for (var i = 0; i < edges.Count; i++)
            grid.Add(projection.Project(edges[i].Geometry.Coordinates), i);

        foreach (var track in tracks)
        {
            var sampled = SampleAlongSegments(track.Geometry.Coordinates, projection);
            var owner = new int[sampled.Proj.Length];
            for (var s = 0; s < owner.Length; s++)
                owner[s] = grid.Nearest(sampled.Proj[s], NetworkMatchIndex.TrackReachM, sampled.BearingDeg[s], AttachAngleDeg,
                    e => edges[e].IsPassenger == track.IsPassenger && LineIdentity.Compare(edges[e], track, useRefs) != LineMatch.Different)?.Owner ?? -1;

            for (var from = 0; from < owner.Length;)
            {
                var to = from;
                while (to < owner.Length && owner[to] == owner[from])
                    to++;
                if (owner[from] >= 0)
                {
                    // One sample of overlap on each side, so that consecutive edges leave no gap.
                    var piece = sampled.Geo[Math.Max(from - 1, 0)..Math.Min(to + 1, owner.Length)];
                    if (piece.Length >= 2)
                        (edges[owner[from]].Tracks ??= []).Add(piece);
                }
                from = to;
            }
        }
    }

    private static NetworkEdgeDraft MakeEdge(NetworkEdgeDraft source, Coordinate[] geo, int start, int endExclusive)
    {
        if (endExclusive - start < 2)
            return null;
        var coords = geo[start..endExclusive];
        var lengthKm = NetworkGeo.LengthKm(coords);
        if (lengthKm < MinPieceKm)
            return null;
        return source.CopyMetadataTo(new NetworkEdgeDraft
        {
            Geometry = Factory.CreateLineString(coords),
            LengthKm = lengthKm,
        });
    }

    private static void SmoothRuns(bool[] state)
    {
        var i = 0;
        while (i < state.Length)
        {
            var j = i;
            while (j < state.Length && state[j] == state[i])
                j++;
            var interior = i > 0 && j < state.Length;
            if (interior && j - i < SmoothRunSamples && state[i - 1] == state[j])
            {
                for (var k = i; k < j; k++)
                    state[k] = state[i - 1];
            }
            i = j;
        }
    }

    private static void FlipInteriorVisibleRuns(bool[] shadow, Func<int, bool> partnerNearby)
    {
        var i = 0;
        while (i < shadow.Length)
        {
            var j = i;
            while (j < shadow.Length && shadow[j] == shadow[i])
                j++;
            if (!shadow[i] && i > 0 && j < shadow.Length && j - i < VisibleFlickerSamples && Enumerable.Range(i, j - i).All(partnerNearby))
            {
                for (var k = i; k < j; k++)
                    shadow[k] = true;
            }
            i = j;
        }
    }

    private static (double Dist, Coordinate Point)? NearestAligned(Coordinate point, double bearing, Sampled other, double maxDist)
    {
        if (other.Grid.Nearest(point, maxDist, bearing, BearingTolDeg) is not { } hit)
            return null;
        // At and beyond its end the other track is this one's continuation, not its neighbour.
        // Without this, every junction would cost the last 25 to 75 m before it, and a short edge
        // between two junctions would disappear.
        var radians = hit.Bearing * Math.PI / 180;
        var beyond = (point.X - hit.Point.X) * Math.Cos(radians) + (point.Y - hit.Point.Y) * Math.Sin(radians);
        if ((Math.Abs(beyond) > 1 || hit.Distance < 1) && (hit.Point.Equals2D(other.Proj[0], 0.01) || hit.Point.Equals2D(other.Proj[^1], 0.01)))
            return null;
        return (hit.Distance, hit.Point);
    }

    internal static Envelope EnvelopeOf(Coordinate[] coords)
    {
        var envelope = new Envelope(coords[0]);
        foreach (var c in coords)
            envelope.ExpandToInclude(c);
        return envelope;
    }

    /// <summary>
    /// Geographic and projected samples in lockstep plus the local bearing per sample. This is the
    /// dedup-internal per-segment sampler; it is NOT the coverage lattice (<see cref="NetworkLattice"/>).
    /// </summary>
    private static Sampled SampleAlongSegments(Coordinate[] geo, NetworkGeo.LocalProjection projection)
    {
        var proj = projection.Project(geo);
        var geoOut = new List<Coordinate>(geo.Length * 2) { geo[0] };
        var projOut = new List<Coordinate>(geo.Length * 2) { proj[0] };
        var bearings = new List<double>(geo.Length * 2) { SegmentGrid.Bearing(proj[0], proj[Math.Min(1, proj.Length - 1)]) };
        for (var i = 1; i < geo.Length; i++)
        {
            var dist = proj[i - 1].Distance(proj[i]);
            var steps = Math.Max(1, (int)Math.Ceiling(dist / SampleSpacingM));
            var bearing = SegmentGrid.Bearing(proj[i - 1], proj[i]);
            for (var s = 1; s <= steps; s++)
            {
                var t = (double)s / steps;
                geoOut.Add(new Coordinate(
                    geo[i - 1].X + (geo[i].X - geo[i - 1].X) * t,
                    geo[i - 1].Y + (geo[i].Y - geo[i - 1].Y) * t));
                projOut.Add(new Coordinate(
                    proj[i - 1].X + (proj[i].X - proj[i - 1].X) * t,
                    proj[i - 1].Y + (proj[i].Y - proj[i - 1].Y) * t));
                bearings.Add(bearing);
            }
        }
        return new Sampled { Geo = geoOut.ToArray(), Proj = projOut.ToArray(), BearingDeg = bearings.ToArray() };
    }
}
