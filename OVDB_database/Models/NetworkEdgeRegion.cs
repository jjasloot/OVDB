using Microsoft.EntityFrameworkCore;

namespace OVDB_database.Models;

/// <summary>
/// An edge lies in this region. Edges are cut at region borders, so they are wholly in or out, and
/// a province's network, or that of a country assembled state by state, is a plain selection.
/// </summary>
[PrimaryKey(nameof(NetworkEdgeId), nameof(RegionId))]
[Index(nameof(RegionId))]
public class NetworkEdgeRegion
{
    public long NetworkEdgeId { get; set; }
    public NetworkEdge Edge { get; set; } = null!;
    public int RegionId { get; set; }
    public Region Region { get; set; } = null!;
}
