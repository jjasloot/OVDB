using System.Collections.Generic;
using NetTopologySuite.Geometries;
using OVDB_database.Models;

namespace OV_DB.Services.Network;

/// <summary>An edge while the assembly pipeline is still cutting and merging; becomes a <see cref="NetworkEdge"/> at persistence.</summary>
public sealed class NetworkEdgeDraft
{
    public NetworkMode Mode { get; set; }
    public LineString Geometry { get; set; }
    public double LengthKm { get; set; }
    public bool IsPassenger { get; set; }
    public string Name { get; set; }
    /// <summary>The infrastructure line number (OSM <c>ref</c>), several separated by semicolons.</summary>
    public string Ref { get; set; }
    public TrackKind Kind { get; set; }
    /// <summary>Regions inside the assembled one that this edge lies in.</summary>
    public List<int> RegionIds { get; set; } = new();
    public string FromStation { get; set; }
    public string ToStation { get; set; }
    public List<long> OsmWayIds { get; set; } = new();
    /// <summary>Where the rails of this line physically are, its own track included: what routes are matched to.</summary>
    public List<Coordinate[]> Tracks { get; set; }

    public NetworkEdgeDraft CopyMetadataTo(NetworkEdgeDraft target)
    {
        target.Mode = Mode;
        target.IsPassenger = IsPassenger;
        target.Name = Name;
        target.Ref = Ref;
        target.Kind = Kind;
        target.RegionIds = RegionIds;
        target.OsmWayIds = OsmWayIds;
        return target;
    }
}
