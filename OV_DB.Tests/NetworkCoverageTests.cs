using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;
using OV_DB.Services.Network;
using OVDB_database.Models;
using Xunit;

namespace OV_DB.Tests;

/// <summary>
/// From OpenStreetMap track to covered track in one go: what a ride covers and, as important, what
/// it must not. Tracks are drawn in metres around 52°N 5°E, x to the east and y to the north.
/// </summary>
public class NetworkCoverageTests
{
    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);

    private static Coordinate At(double x, double y) =>
        new(5.0 + x / (111_320.0 * Math.Cos(52.0 * Math.PI / 180)), 52.0 + y / 111_320.0);

    private static LineString Ride(params (double X, double Y)[] points) =>
        Factory.CreateLineString(points.Select(p => At(p.X, p.Y)).ToArray());

    private sealed class World
    {
        private readonly OsmRailData _data = new();
        private readonly Dictionary<(double, double), long> _nodes = [];
        public Dictionary<long, NetworkOverrideKind> Overrides { get; } = [];
        public List<NetworkSubRegion> SubRegions { get; } = [];
        private NetworkAssemblyResult _built;

        public World Track(long id, (double X, double Y)[] points, string railway = "rail", string name = null, string lineRef = null, string usage = null)
        {
            // The same place is the same node: that is how OpenStreetMap expresses a junction.
            var ids = points.Select(p =>
            {
                if (!_nodes.TryGetValue(p, out var node))
                {
                    _nodes[p] = node = _nodes.Count + 1;
                    var c = At(p.X, p.Y);
                    _data.Nodes[node] = (c.X, c.Y);
                }
                return node;
            }).ToArray();
            _data.Ways.Add(new RailWay(id, ids, railway, usage, null, name, lineRef));
            return this;
        }

        public NetworkAssemblyResult Build() => _built ??= NetworkTopologyBuilder.Build(
            new NetworkAssemblyInput { Track = _data, Overrides = Overrides, SubRegions = SubRegions });

        public List<NetworkEdgeDraft> Edges => Build().Edges.Values.SelectMany(e => e).ToList();

        /// <summary>Km covered by the rides together, of the edges the filter picks.</summary>
        public double CoveredKm(Func<NetworkEdgeDraft, bool> which, params LineString[] rides) => Edges
            .Select((edge, i) => (edge, i))
            .Where(e => which(e.edge))
            .Sum(e =>
            {
                var union = new bool[SampleCount(e.edge)];
                foreach (var ride in rides)
                    if (Index.Match(ride).TryGetValue(e.i, out var bits))
                        union = union.Zip(bits, (a, b) => a || b).ToArray();
                return e.edge.LengthKm * NetworkLattice.PopCount(union) / union.Length;
            });

        private int SampleCount(NetworkEdgeDraft e) => NetworkLattice.SampleCount(NetworkLattice.PolylineLength(Build().Projection.Project(e.Geometry.Coordinates)));

        private NetworkMatchIndex _index;
        private NetworkMatchIndex Index => _index ??= new NetworkMatchIndex(Edges
            .Select((e, i) => new MatchableEdge(i, e.Geometry, SampleCount(e), Factory.CreateMultiLineString(e.Tracks.Select(t => Factory.CreateLineString(t)).ToArray())))
            .ToList(), Build().Projection);
    }

    /// <summary>A straight west-east track, drawn with a node every 500 m.</summary>
    private static (double, double)[] Straight(double y, double fromX = 0, double toX = 5000) =>
        Enumerable.Range(0, (int)((toX - fromX) / 500) + 1).Select(i => (fromX + i * 500, y)).ToArray();

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(12)]
    [InlineData(18)]
    public void FourEquivalentTracks_AreOneLine_WhicheverIsRidden(double riddenY)
    {
        // Utrecht–Amsterdam: four tracks of one line.
        var world = new World();
        for (var t = 0; t < 4; t++)
            world.Track(t + 1, Straight(t * 6), name: "Amsterdam - Utrecht");

        Assert.InRange(world.Edges.Sum(e => e.LengthKm), 4.95, 5.05);
        Assert.InRange(world.CoveredKm(_ => true, Ride((0, riddenY), (5000, riddenY))), 4.95, 5.05);
    }

    [Fact]
    public void FourUnlabelledTracks_AreOneLine()
    {
        var world = new World();
        for (var t = 0; t < 4; t++)
            world.Track(t + 1, Straight(t * 6));

        Assert.InRange(world.Edges.Sum(e => e.LengthKm), 4.95, 5.05);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(12)]
    [InlineData(18)]
    public void SeparatelyNumberedLineAlongside_HasToBeRidden(double apart)
    {
        // Both double track, which is what shows that these are line numbers and not track numbers.
        var world = new World()
            .Track(1, Straight(-4), lineRef: "2650").Track(2, Straight(0), lineRef: "2650")
            .Track(3, Straight(apart), lineRef: "2670").Track(4, Straight(apart + 4), lineRef: "2670");

        Assert.InRange(world.Edges.Sum(e => e.LengthKm), 9.9, 10.1);
        Assert.InRange(world.CoveredKm(e => e.Ref == "2650", Ride((0, 0), (5000, 0))), 4.95, 5.05);
        Assert.Equal(0, world.CoveredKm(e => e.Ref == "2670", Ride((0, 0), (5000, 0))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Metrolijn 51")]
    public void MetroBesideTram_IsNotCoveredByTheTram(string metroName)
    {
        var world = new World().Track(1, Straight(0), "tram", "Tramlijn 5").Track(2, Straight(8), "subway", metroName);

        Assert.InRange(world.CoveredKm(e => e.Kind == TrackKind.Tram, Ride((0, 0), (5000, 0))), 4.95, 5.05);
        Assert.Equal(0, world.CoveredKm(e => e.Kind == TrackKind.Subway, Ride((0, 0), (5000, 0))));
    }

    [Fact]
    public void TramBesideRailway_IsNotCoveredByTheTrain()
    {
        // Rail and urban are assembled apart but matched together.
        var world = new World().Track(1, Straight(0)).Track(2, Straight(9), "tram");

        Assert.Equal(0, world.CoveredKm(e => e.Mode == NetworkMode.UrbanRail, Ride((0, 0), (5000, 0))));
    }

    [Theory]
    [InlineData(300)]
    [InlineData(800)]
    [InlineData(2000)]
    public void RidingPastABranch_DoesNotCoverItsBeginning(double radius)
    {
        var branch = Enumerable.Range(0, 40).Select(i => i * 25 / radius)
            .Select(a => (2500 + radius * Math.Sin(a), radius * (1 - Math.Cos(a)))).ToArray();
        branch[0] = (2500, 0);
        var world = new World().Track(1, Straight(0), name: "Main").Track(2, branch, name: "Branch");

        // Whatever is nearer to the branch than to the main line is not ridden; the first metres are both.
        Assert.InRange(world.CoveredKm(e => e.Name == "Branch", Ride((0, 0), (5000, 0))), 0, 0.03);
        Assert.InRange(world.CoveredKm(e => e.Name == "Main", Ride((0, 0), (5000, 0))), 4.95, 5.05);
    }

    [Fact]
    public void TracksOfOneLineSpreadingOut_StayOneLine()
    {
        // Around a flyover or a station, 40 m apart for a kilometre.
        (double, double)[] south = [(0, 5), (1500, 5), (1800, 40), (2800, 40), (3100, 5), (5000, 5)];
        var world = new World().Track(1, Straight(0), lineRef: "1").Track(2, south, lineRef: "1");

        Assert.InRange(world.Edges.Sum(e => e.LengthKm), 4.95, 5.05);
        Assert.InRange(world.CoveredKm(_ => true, Ride(south)), 4.95, 5.05);
    }

    [Fact]
    public void TrackNumbersInRef_DoNotSplitALine()
    {
        var world = new World();
        for (var t = 0; t < 4; t++)
            world.Track(t + 1, Straight(t * 6), lineRef: $"{t + 1}");

        Assert.InRange(world.Edges.Sum(e => e.LengthKm), 4.95, 5.05);
    }

    [Theory]
    [InlineData(3, 0.97)]
    [InlineData(8, 0.95)]
    [InlineData(12, 0.85)]
    public void NoisyGpsRecording_CoversItsLine(double sigmaM, double atLeast)
    {
        var random = new Random(1);
        double Noise() => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()) * sigmaM;
        var world = new World().Track(1, Straight(0));

        var ride = Ride(Enumerable.Range(0, 51).Select(i => (i * 100.0, Noise())).ToArray());

        Assert.InRange(world.CoveredKm(_ => true, ride) / 5, atLeast, 1.01);
    }

    [Theory]
    [InlineData(3, 100)]
    [InlineData(5, 100)]
    [InlineData(5, 15)]
    public void NoisyGpsRecording_StaysOnItsLine_WithAnotherBesideIt(double sigmaM, double spacingM)
    {
        // Judged point by point, such a recording is divided between the two lines.
        var random = new Random(1);
        double drift = 0, keep = Math.Exp(-spacingM / 200);
        double Noise()
        {
            var gauss = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            return drift = keep * drift + Math.Sqrt(1 - keep * keep) * sigmaM * gauss;
        }
        var world = new World().Track(1, Straight(0)).Track(2, Straight(12), "subway");
        var ride = Ride(Enumerable.Range(0, (int)(5000 / spacingM) + 1).Select(i => (i * spacingM, Noise())).ToArray());

        Assert.InRange(world.CoveredKm(e => e.Kind == TrackKind.Rail, ride), 4.8, 5.05);
        Assert.InRange(world.CoveredKm(e => e.Kind == TrackKind.Subway, ride), 0, 0.1);
    }

    [Fact]
    public void ChangingLinesBetweenJunctions_IsFollowed()
    {
        // One recording: 2.5 km on the railway, then over to the metro beside it.
        var world = new World().Track(1, Straight(0)).Track(2, Straight(20), "subway");
        var ride = Ride((0, 0), (2500, 0), (2560, 20), (5000, 20));

        Assert.InRange(world.CoveredKm(e => e.Kind == TrackKind.Rail, ride), 2.4, 2.65);
        Assert.InRange(world.CoveredKm(e => e.Kind == TrackKind.Subway, ride), 2.35, 2.6);
    }

    [Fact]
    public void TrackSwingingOutBriefly_CanStillBeRidden()
    {
        // A loop through a stop 150 m off the direct track: hiding it would leave the ride unrecorded.
        (double, double)[] loop = [(0, 5), (2000, 5), (2150, 150), (2500, 150), (2650, 5), (5000, 5)];
        var world = new World().Track(1, Straight(0)).Track(2, loop);
        var direct = world.CoveredKm(_ => true, Ride((0, 0), (5000, 0)));

        Assert.InRange(direct, 4.9, 5.05);
        Assert.InRange(world.CoveredKm(_ => true, Ride((0, 0), (5000, 0)), Ride(loop)) - direct, 0.35, 0.9);
    }

    [Fact]
    public void Junctions_DoNotEatIntoTheLine()
    {
        var world = new World();
        for (var i = 0; i < 10; i++)
            world.Track(i + 1, Straight(0, i * 500, (i + 1) * 500), name: "Main");
        for (var i = 1; i < 10; i++)
            world.Track(100 + i, [(i * 500, 0), (i * 500, 300)], name: "Side");

        Assert.InRange(world.Edges.Where(e => e.Name == "Main").Sum(e => e.LengthKm), 4.99, 5.01);
    }

    [Fact]
    public void RemovedRide_LeavesItsTrackUncovered()
    {
        var world = new World().Track(1, Straight(0)).Track(2, Straight(0, 5000, 10000));
        LineString west = Ride((0, 0), (5000, 0)), east = Ride((5000, 0), (10000, 0));

        Assert.InRange(world.CoveredKm(_ => true, west, east), 9.9, 10.1);
        Assert.InRange(world.CoveredKm(_ => true, west), 4.9, 5.1);
    }

    [Fact]
    public void Provinces_AddUpToTheCountry()
    {
        static Geometry Box(double x0, double x1) => Factory.CreatePolygon([At(x0, -1000), At(x1, -1000), At(x1, 1000), At(x0, 1000), At(x0, -1000)]);
        var world = new World().Track(1, Straight(0)).Track(2, Straight(6));
        world.SubRegions.Add(new NetworkSubRegion(10, Box(-100, 2030)));
        world.SubRegions.Add(new NetworkSubRegion(20, Box(2030, 6000)));

        double Km(int region) => world.Edges.Where(e => e.RegionIds.Contains(region)).Sum(e => e.LengthKm);
        Assert.InRange(Km(10), 2.0, 2.06);
        Assert.Equal(world.Edges.Sum(e => e.LengthKm), Km(10) + Km(20), 3);
        Assert.All(world.Edges, e => Assert.Single(e.RegionIds));
        Assert.InRange(world.CoveredKm(e => e.RegionIds.Contains(10), Ride((0, 6), (5000, 6))), 1.98, 2.06);
    }

    [Fact]
    public void LineAlongAProvincialBorder_IsNotShredded()
    {
        // A border zigzagging 5 m either side of the track every 40 m.
        var zigzag = Enumerable.Range(0, 126).Select(i => At(i * 40, i % 2 == 0 ? 5 : -5)).ToList();
        var north = Factory.CreatePolygon([.. zigzag, At(5000, 1000), At(0, 1000), zigzag[0]]);
        var world = new World().Track(1, Straight(0));
        world.SubRegions.Add(new NetworkSubRegion(10, north));

        Assert.InRange(world.Edges.Count, 1, 3);
        Assert.InRange(world.Edges.Sum(e => e.LengthKm), 4.95, 5.05);
    }

    [Fact]
    public void FreightTrackBetweenPassengerLines_IsReportedAsAGap_AndCanBeCounted()
    {
        World Make() => new World()
            .Track(1, Straight(0)).Track(2, Straight(0, 5000, 7000), usage: "freight").Track(3, Straight(0, 7000, 12000))
            .Track(4, [(12000, 0), (12000, 9000)], usage: "freight");   // leads nowhere: not a gap
        List<NetworkGap> Gaps(World w)
        {
            var projection = w.Build().Projection;
            return NetworkGaps.Find(w.Edges.Select((e, i) => new GapEdge(i, e.IsPassenger, e.LengthKm,
                projection.Project(e.Geometry.StartPoint.Coordinate), projection.Project(e.Geometry.EndPoint.Coordinate))).ToList(), maxKm: 5);
        }

        var gap = Assert.Single(Gaps(Make()));
        Assert.InRange(gap.LengthKm, 1.98, 2.02);

        var corrected = Make();
        corrected.Overrides[2] = NetworkOverrideKind.CountAsPassenger;
        Assert.Empty(Gaps(corrected));
        Assert.InRange(corrected.Edges.Where(e => e.IsPassenger).Sum(e => e.LengthKm), 11.9, 12.1);
    }

    [Fact]
    public void RegionTree_CountsAssembledParts()
    {
        var tree = new RegionTree([
            new(1, "Germany", null, null), new(2, "Hessen", null, 1), new(3, "Bavaria", null, 1),
            new(4, "Upper Bavaria", null, 3), new(5, "Swabia", null, 3)]);

        Assert.Equal((1, 2), tree.Parts(1, new HashSet<int> { 2, 4 }));
        Assert.Equal((2, 2), tree.Parts(1, new HashSet<int> { 2, 4, 5 }));
        Assert.Equal((1, 1), tree.Parts(4, new HashSet<int> { 3 }));
        Assert.Equal([3, 1], tree.Ancestors(4));
        Assert.Equal([2, 3, 4, 5], tree.Descendants(1).Order());
    }
}
