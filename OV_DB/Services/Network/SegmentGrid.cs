using System;
using System.Collections.Generic;
using NetTopologySuite.Geometries;

namespace OV_DB.Services.Network;

/// <summary>
/// Finds the nearest line segment to a point that runs in about the same direction. All
/// coordinates are metres (<see cref="NetworkGeo.LocalProjection"/>). Built once, then read-only.
/// </summary>
public sealed class SegmentGrid
{
    private const double CellM = 100;

    private readonly record struct Segment(double Ax, double Ay, double Bx, double By, double Bearing, int Owner);

    /// <summary>The nearest point found, its distance, and the direction and owner of its segment.</summary>
    public readonly record struct Hit(double Distance, Coordinate Point, double Bearing, int Owner);

    private readonly List<Segment> _segments = [];
    private readonly Dictionary<(int, int), List<int>> _cells = [];

    public void Add(IReadOnlyList<Coordinate> line, int owner)
    {
        for (var i = 1; i < line.Count; i++)
        {
            var (a, b) = (line[i - 1], line[i]);
            var length = a.Distance(b);
            if (length <= 0)
                continue;
            var index = _segments.Count;
            _segments.Add(new Segment(a.X, a.Y, b.X, b.Y, Bearing(a, b), owner));
            // Long segments go in per cell-sized part, or a diagonal one would fill a whole square.
            var parts = (int)Math.Ceiling(length / CellM);
            for (var p = 0; p < parts; p++)
            {
                double x0 = a.X + (b.X - a.X) * p / parts, x1 = a.X + (b.X - a.X) * (p + 1) / parts;
                double y0 = a.Y + (b.Y - a.Y) * p / parts, y1 = a.Y + (b.Y - a.Y) * (p + 1) / parts;
                for (var cx = Cell(Math.Min(x0, x1)); cx <= Cell(Math.Max(x0, x1)); cx++)
                    for (var cy = Cell(Math.Min(y0, y1)); cy <= Cell(Math.Max(y0, y1)); cy++)
                    {
                        if (!_cells.TryGetValue((cx, cy), out var list))
                            _cells[(cx, cy)] = list = [];
                        if (list.Count == 0 || list[^1] != index)
                            list.Add(index);
                    }
            }
        }
    }

    /// <summary>The nearest segment within <paramref name="maxDistance"/> whose direction is within <paramref name="maxAngle"/> degrees, or null.</summary>
    public Hit? Nearest(Coordinate p, double maxDistance, double bearing, double maxAngle, Func<int, bool> ownerFilter = null)
    {
        var best = maxDistance;
        Hit? hit = null;
        for (var cx = Cell(p.X - maxDistance); cx <= Cell(p.X + maxDistance); cx++)
            for (var cy = Cell(p.Y - maxDistance); cy <= Cell(p.Y + maxDistance); cy++)
            {
                if (!_cells.TryGetValue((cx, cy), out var list))
                    continue;
                foreach (var index in list)
                {
                    var s = _segments[index];
                    var distance = DistanceTo(s, p, out var x, out var y);
                    if (distance > best || (hit != null && distance >= best))
                        continue;
                    if (AngleBetween(bearing, s.Bearing) > maxAngle || (ownerFilter != null && !ownerFilter(s.Owner)))
                        continue;
                    best = distance;
                    hit = new Hit(distance, new Coordinate(x, y), s.Bearing, s.Owner);
                }
            }
        return hit;
    }

    /// <summary>Per owner, the distance to its nearest segment that runs in about the same direction.</summary>
    public void NearestPerOwner(Coordinate p, double maxDistance, double bearing, double maxAngle, Dictionary<int, double> distances)
    {
        distances.Clear();
        for (var cx = Cell(p.X - maxDistance); cx <= Cell(p.X + maxDistance); cx++)
            for (var cy = Cell(p.Y - maxDistance); cy <= Cell(p.Y + maxDistance); cy++)
            {
                if (!_cells.TryGetValue((cx, cy), out var list))
                    continue;
                foreach (var index in list)
                {
                    var s = _segments[index];
                    var distance = DistanceTo(s, p, out _, out _);
                    if (distance > maxDistance || AngleBetween(bearing, s.Bearing) > maxAngle)
                        continue;
                    if (!distances.TryGetValue(s.Owner, out var known) || distance < known)
                        distances[s.Owner] = distance;
                }
            }
    }

    private static double DistanceTo(Segment s, Coordinate p, out double x, out double y)
    {
        double dx = s.Bx - s.Ax, dy = s.By - s.Ay;
        var t = Math.Clamp(((p.X - s.Ax) * dx + (p.Y - s.Ay) * dy) / (dx * dx + dy * dy), 0, 1);
        x = s.Ax + t * dx;
        y = s.Ay + t * dy;
        return Math.Sqrt((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y));
    }

    /// <summary>Direction of a segment in degrees, ignoring which way it is drawn (0–180).</summary>
    public static double Bearing(Coordinate a, Coordinate b) =>
        (Math.Atan2(b.Y - a.Y, b.X - a.X) * 180.0 / Math.PI + 360.0) % 180.0;

    public static double AngleBetween(double a, double b)
    {
        var d = Math.Abs(a - b) % 180.0;
        return Math.Min(d, 180.0 - d);
    }

    private static int Cell(double metres) => (int)Math.Floor(metres / CellM);
}
