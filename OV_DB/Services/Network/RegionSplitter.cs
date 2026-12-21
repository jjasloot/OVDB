using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;

namespace OV_DB.Services.Network;

public sealed record NetworkSubRegion(int Id, Geometry Geometry);

/// <summary>
/// Cuts edges at the borders of the regions inside the assembled one and records which regions each
/// piece lies in. A province's network is then a selection of the country's edges, so its figures
/// add up to the country's and a correction made for one holds for the other.
/// </summary>
public static class RegionSplitter
{
    /// <summary>Shorter stretches (~100 m) stay with their surroundings: a line weaving along a border is not shredded.</summary>
    private const int MinRunSamples = 4;

    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);

    public static List<NetworkEdgeDraft> Apply(List<NetworkEdgeDraft> edges, IReadOnlyList<NetworkSubRegion> regions, NetworkGeo.LocalProjection projection)
    {
        if (regions.Count == 0)
            return edges;
        var prepared = regions
            .Select(r => (r.Id, Envelope: r.Geometry.EnvelopeInternal, Shape: PreparedGeometryFactory.Prepare(Factory.CreateGeometry(r.Geometry))))
            .ToList();

        var result = new List<NetworkEdgeDraft>(edges.Count);
        foreach (var edge in edges)
        {
            var inside = new List<int>();
            var crossed = new List<(int Id, IPreparedGeometry Shape)>();
            foreach (var region in prepared.Where(r => r.Envelope.Intersects(edge.Geometry.EnvelopeInternal)))
            {
                if (region.Shape.Contains(edge.Geometry))
                    inside.Add(region.Id);
                else if (region.Shape.Intersects(edge.Geometry))
                    crossed.Add((region.Id, region.Shape));
            }
            edge.RegionIds = inside;
            if (crossed.Count == 0)
            {
                result.Add(edge);
                continue;
            }

            var projected = projection.Project(edge.Geometry.Coordinates);
            var lengthM = NetworkLattice.PolylineLength(projected);
            var samples = NetworkLattice.Sample(projected);
            var keys = samples
                .Select(s => Factory.CreatePoint(projection.Unproject(s)))
                .Select(p => string.Join(",", crossed.Where(r => r.Shape.Intersects(p)).Select(r => r.Id)))
                .ToArray();
            var runs = Runs(keys);
            var cuts = runs.Skip(1).Select(r => ((r.Start - 0.5) * lengthM / (samples.Length - 1), (string)null)).ToList();
            var pieces = new List<NetworkEdgeDraft>();
            StationSplitter.Cut(edge, projected, cuts, pieces);
            for (var i = 0; i < pieces.Count; i++)
            {
                // Still the same stretch between the same two stations, on either side of the border.
                pieces[i].FromStation = edge.FromStation;
                pieces[i].ToStation = edge.ToStation;
                pieces[i].RegionIds = [.. inside, .. runs[i].Key.Split(',', System.StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];
            }
            result.AddRange(pieces);
        }
        return result;
    }

    /// <summary>Consecutive samples in the same regions, with runs that are too short joined to a neighbour.</summary>
    private static List<(int Start, string Key)> Runs(string[] keys)
    {
        var runs = new List<(int Start, int Length, string Key)>();
        for (var i = 0; i < keys.Length;)
        {
            var j = i;
            while (j < keys.Length && keys[j] == keys[i])
                j++;
            runs.Add((i, j - i, keys[i]));
            i = j;
        }
        var kept = runs.Where(r => r.Length >= MinRunSamples).ToList();
        if (kept.Count == 0)
            kept.Add(runs.MaxBy(r => r.Length));
        var result = new List<(int Start, string Key)>();
        foreach (var run in kept)
            if (result.Count == 0)
                result.Add((0, run.Key));
            else if (result[^1].Key != run.Key)
                result.Add((run.Start, run.Key));
        return result;
    }
}
