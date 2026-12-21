using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace OVDB_database.Models;

public enum NetworkOverrideKind { Excluded = 0, ForceRail = 1, ForceUrbanRail = 2, CountAsPassenger = 3 }

/// <summary>
/// Manual curation of the network, keyed by OSM way id so it survives reassembly (edges are
/// recreated, way ids are stable). Applied during assembly before mode grouping: ForceRail and
/// ForceUrbanRail pin a way's network over the relation-based classification, Excluded drops it, and
/// CountAsPassenger adds track that no route relation runs over, for gaps in the mapping.
/// An override boundary is a break node, so overriding one way mid-edge splits the edge there.
/// </summary>
[Index(nameof(OsmWayId), IsUnique = true)]
public class NetworkWayOverride
{
    [Key]
    public long Id { get; set; }
    /// <summary>The assembled region it was made in, which is reassembled when it is undone. It applies to the way wherever it is.</summary>
    public int RegionId { get; set; }
    public Region Region { get; set; } = null!;
    public long OsmWayId { get; set; }
    public NetworkOverrideKind Kind { get; set; }
    public DateTime CreatedAt { get; set; }
}
