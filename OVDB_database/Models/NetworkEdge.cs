using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using NetTopologySuite.Geometries;

namespace OVDB_database.Models;

public enum TrackKind { Rail = 0, LightRail = 1, Subway = 2, Tram = 3 }

/// <summary>
/// One stretch of deduplicated centerline between two break points (junction, passenger-flag
/// change, override boundary, station, region border), capped at 10 km. A container for geometry, a name and a
/// station span — coverage itself lives on the 25 m sample lattice, never on the edge as a whole.
/// </summary>
public class NetworkEdge
{
    [Key]
    public long Id { get; set; }
    public int RegionNetworkId { get; set; }
    public RegionNetwork Network { get; set; } = null!;
    /// <summary>The line, down the middle of its tracks: what the sample lattice runs along.</summary>
    public LineString Geometry { get; set; } = null!;
    /// <summary>
    /// Douglas-Peucker ~10 m, for display. Keeps a subset of Geometry's own vertices, which is
    /// what lets completion intervals be mapped onto it exactly.
    /// </summary>
    public LineString SimplifiedGeometry { get; set; } = null!;
    /// <summary>
    /// Where the rails of this line physically are: every parallel track merged into it, its own
    /// included. Routes are matched to these, so riding any of them covers the line. Never displayed.
    /// </summary>
    public MultiLineString? Tracks { get; set; }
    /// <summary>Geodesic length, no calibration factor.</summary>
    public double LengthKm { get; set; }
    /// <summary>
    /// Number of samples on the uniform 25 m chainage lattice over Geometry — computed once at
    /// assembly by the same function the matcher samples with, and never recomputed: the stored
    /// bitmaps and the completion intervals index into this lattice bit for bit.
    /// </summary>
    public int SampleCount { get; set; }
    /// <summary>Passenger-service track (a route relation runs over it, or the tag heuristic says so).</summary>
    public bool IsPassenger { get; set; }
    /// <summary>Dominant OSM name along the edge.</summary>
    public string? Name { get; set; }
    /// <summary>Infrastructure line number (OSM <c>ref</c>), if mapped.</summary>
    public string? Ref { get; set; }
    /// <summary>What most of the edge is tagged as. Keeps a metro apart from the tram above it.</summary>
    public TrackKind Kind { get; set; }
    /// <summary>Station at which the edge starts, when it was split there.</summary>
    public string? FromStation { get; set; }
    /// <summary>Station at which the edge ends, when it was split there.</summary>
    public string? ToStation { get; set; }
    /// <summary>JSON array of the OSM way ids the edge was built from: the curation key.</summary>
    public string OsmWayIds { get; set; } = "[]";
    /// <summary>Every region the edge lies in, the assembled one and those around and inside it: what a region's network is selected by.</summary>
    public List<NetworkEdgeRegion> Regions { get; set; } = new();
    public List<RouteNetworkEdge> Matches { get; set; } = new();
}
