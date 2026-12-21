using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;

namespace OV_DB.Services.Network;

/// <summary>An edge as the gap finder needs it; its ends are in metres.</summary>
public sealed record GapEdge(long Id, bool IsPassenger, double LengthKm, Coordinate Start, Coordinate End);

/// <summary>A stretch that is not passenger track, from where a passenger line stops to the next one.</summary>
public sealed record NetworkGap(double LengthKm, long[] EdgeIds);

/// <summary>
/// Passenger track is what route relations run over, so a hole in a relation drops a stretch from
/// the total without anyone noticing: the percentage only gets better. This lists the places where
/// a passenger line stops dead and goes on a little further along track that does not count.
/// </summary>
public static class NetworkGaps
{
    /// <summary>Merging parallel tracks moves line ends a little apart.</summary>
    private const double SameNodeM = 35;

    public static List<NetworkGap> Find(IReadOnlyList<GapEdge> edges, double maxKm)
    {
        var nodeOf = Nodes(edges);
        var passengerEnds = new Dictionary<int, int>();
        var other = new Dictionary<int, List<(int To, GapEdge Edge)>>();
        for (var i = 0; i < edges.Count; i++)
        {
            var (a, b) = nodeOf[i];
            if (edges[i].IsPassenger)
            {
                passengerEnds[a] = passengerEnds.GetValueOrDefault(a) + 1;
                passengerEnds[b] = passengerEnds.GetValueOrDefault(b) + 1;
                continue;
            }
            (other.TryGetValue(a, out var fromA) ? fromA : other[a] = []).Add((b, edges[i]));
            (other.TryGetValue(b, out var fromB) ? fromB : other[b] = []).Add((a, edges[i]));
        }

        var found = new Dictionary<(int, int), NetworkGap>();
        foreach (var (deadEnd, _) in passengerEnds.Where(n => n.Value == 1 && other.ContainsKey(n.Key)))
        {
            if (ShortestToPassenger(deadEnd, passengerEnds, other, maxKm) is not { } path)
                continue;
            var key = (Math.Min(deadEnd, path.End), Math.Max(deadEnd, path.End));
            found.TryAdd(key, new NetworkGap(Math.Round(path.Km, 2), path.EdgeIds));
        }
        return found.Values.OrderBy(g => g.LengthKm).ToList();
    }

    private static (int End, double Km, long[] EdgeIds)? ShortestToPassenger(int start, Dictionary<int, int> passengerEnds,
        Dictionary<int, List<(int To, GapEdge Edge)>> other, double maxKm)
    {
        var cameFrom = new Dictionary<int, (int From, GapEdge Edge)>();
        var done = new HashSet<int>();
        var queue = new PriorityQueue<(int Node, int From, GapEdge Edge), double>();
        queue.Enqueue((start, -1, null), 0);
        while (queue.TryDequeue(out var step, out var km))
        {
            if (!done.Add(step.Node))
                continue;
            if (step.Edge != null)
                cameFrom[step.Node] = (step.From, step.Edge);
            if (step.Node != start && passengerEnds.ContainsKey(step.Node))
            {
                var ids = new List<long>();
                for (var node = step.Node; node != start; node = cameFrom[node].From)
                    ids.Add(cameFrom[node].Edge.Id);
                return (step.Node, km, ids.ToArray());
            }
            foreach (var (to, edge) in other.GetValueOrDefault(step.Node) ?? [])
                if (km + edge.LengthKm <= maxKm)
                    queue.Enqueue((to, step.Node, edge), km + edge.LengthKm);
        }
        return null;
    }

    /// <summary>Numbers the places where edges end, treating ends close together as one.</summary>
    private static (int Start, int End)[] Nodes(IReadOnlyList<GapEdge> edges)
    {
        var points = edges.SelectMany(e => new[] { e.Start, e.End }).ToList();
        var parent = Enumerable.Range(0, points.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);

        var cells = new Dictionary<(int, int), List<int>>();
        for (var i = 0; i < points.Count; i++)
        {
            var (cx, cy) = ((int)Math.Floor(points[i].X / SameNodeM), (int)Math.Floor(points[i].Y / SameNodeM));
            for (var x = cx - 1; x <= cx + 1; x++)
                for (var y = cy - 1; y <= cy + 1; y++)
                    foreach (var j in cells.GetValueOrDefault((x, y)) ?? [])
                        // Never both ends of one edge: a short edge is still a stretch of track.
                        if (j / 2 != i / 2 && points[i].Distance(points[j]) <= SameNodeM)
                            parent[Find(i)] = Find(j);
            (cells.TryGetValue((cx, cy), out var cell) ? cell : cells[(cx, cy)] = []).Add(i);
        }
        return Enumerable.Range(0, edges.Count).Select(i => (Find(2 * i), Find(2 * i + 1))).ToArray();
    }
}
