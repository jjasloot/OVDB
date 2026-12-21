using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;

namespace OV_DB.Services.Network;

/// <summary>
/// Decides, all along a route, which edge it is running on. Judging each point by itself would make
/// a noisy recording hop between a metro and the railway beside it. So the route is followed as a
/// whole (Viterbi): every point costs more the further it is from the chosen edge's track, and so
/// does changing to an edge that this one doesn't lead to. A distance weighs by how
/// inaccurate the route itself is: one drawn on the tracks simply gets the nearest at every point.
/// </summary>
public sealed class LineFollower(SegmentGrid tracks, IReadOnlyList<(Coordinate Start, Coordinate End)> edgeEnds)
{
    private const double SpacingM = 25;
    /// <summary>Changing lines away from their ends takes this much evidence. Chosen on real track: 10 and 25 hop more, and find no more.</summary>
    private const double SwitchCost = 50;
    private const double MaxPointCost = 50;
    private const double MinSigmaM = 0.5;
    private const double MaxSigmaM = 8;
    /// <summary>Around a station or junction, an edge gives way to the next at no cost.</summary>
    private const double AtEndM = 50;
    /// <summary>The direction at a point is taken this many points (~50 m) either way: a recording jitters.</summary>
    private const int DirectionReach = 2;

    private sealed class Step
    {
        public int Point;
        public int[] Edges;
        public double[] Distances;
        public double[] Costs;
        public int[] Previous;
    }

    /// <summary>Per edge, the parts of the route that run on it.</summary>
    public Dictionary<int, SegmentGrid> Follow(Coordinate[] route, double maxDistance, double maxAngle)
    {
        var length = NetworkLattice.PolylineLength(route);
        var points = NetworkLattice.Sample(route, Math.Max(2, (int)Math.Ceiling(length / SpacingM) + 1));

        var steps = new List<Step>(points.Length);
        var nearby = new Dictionary<int, double>();
        for (var i = 0; i < points.Length; i++)
        {
            var (from, to) = (points[Math.Max(0, i - DirectionReach)], points[Math.Min(points.Length - 1, i + DirectionReach)]);
            tracks.NearestPerOwner(points[i], maxDistance, SegmentGrid.Bearing(from, to), maxAngle, nearby);
            if (nearby.Count > 0)
                steps.Add(new Step { Point = i, Edges = nearby.Keys.ToArray(), Distances = nearby.Values.ToArray() });
        }
        if (steps.Count == 0)
            return [];

        var typical = steps.Select(s => s.Distances.Min()).Order().ElementAt(steps.Count / 2);
        var sigma = Math.Clamp(1.5 * typical, MinSigmaM, MaxSigmaM);
        for (var i = 0; i < steps.Count; i++)
            Extend(i == 0 ? null : steps[i - 1], steps[i], points[steps[i].Point], sigma);

        var chosen = new int[points.Length];
        Array.Fill(chosen, -1);
        var at = Array.IndexOf(steps[^1].Costs, steps[^1].Costs.Min());
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            chosen[steps[i].Point] = steps[i].Edges[at];
            at = steps[i].Previous[at];
        }

        var parts = new Dictionary<int, SegmentGrid>();
        for (var i = 1; i < points.Length; i++)
            foreach (var edge in chosen[i] == chosen[i - 1] ? [chosen[i]] : new[] { chosen[i - 1], chosen[i] })
                if (edge >= 0)
                    (parts.TryGetValue(edge, out var part) ? part : parts[edge] = new SegmentGrid()).Add([points[i - 1], points[i]], 0);
        return parts;
    }

    private void Extend(Step before, Step step, Coordinate point, double sigma)
    {
        step.Costs = new double[step.Edges.Length];
        step.Previous = new int[step.Edges.Length];
        for (var k = 0; k < step.Edges.Length; k++)
        {
            var best = 0d;
            if (before != null)
            {
                best = double.MaxValue;
                for (var j = 0; j < before.Edges.Length; j++)
                {
                    var cost = before.Costs[j];
                    if (before.Edges[j] != step.Edges[k] && !(EndsAt(before.Edges[j], point) && EndsAt(step.Edges[k], point)))
                        cost += SwitchCost;
                    if (cost < best)
                        (best, step.Previous[k]) = (cost, j);
                }
            }
            var off = step.Distances[k] / sigma;
            step.Costs[k] = best + Math.Min(off * off / 2, MaxPointCost);
        }
    }

    private bool EndsAt(int edge, Coordinate point) =>
        edgeEnds[edge].Start.Distance(point) <= AtEndM || edgeEnds[edge].End.Distance(point) <= AtEndM;
}
