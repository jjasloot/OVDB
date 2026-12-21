using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using OVDB_database.Database;

namespace OV_DB.Services.Network;

public sealed record RegionNode(int Id, string Name, string NameNL, int? ParentId);

/// <summary>Which regions lie inside which. A country is assembled whole, or part by part and then summed.</summary>
public sealed class RegionTree(IReadOnlyCollection<RegionNode> regions)
{
    private readonly Dictionary<int, RegionNode> _byId = regions.ToDictionary(r => r.Id);
    private readonly ILookup<int?, int> _children = regions.ToLookup(r => r.ParentId, r => r.Id);

    public static async Task<RegionTree> LoadAsync(OVDBDatabaseContext db, CancellationToken cancellationToken = default) =>
        new(await db.Regions.Select(r => new RegionNode(r.Id, r.Name, r.NameNL, r.ParentRegionId)).ToListAsync(cancellationToken));

    public RegionNode Find(int id) => _byId.GetValueOrDefault(id);

    public List<int> Ancestors(int id)
    {
        var result = new List<int>();
        for (var parent = Find(id)?.ParentId; parent is { } p && !result.Contains(p); parent = Find(p)?.ParentId)
            result.Add(p);
        return result;
    }

    public List<int> Descendants(int id)
    {
        var result = new List<int>();
        var queue = new Queue<int>(_children[id]);
        while (queue.TryDequeue(out var child))
        {
            result.Add(child);
            foreach (var grandchild in _children[child])
                queue.Enqueue(grandchild);
        }
        return result;
    }

    /// <summary>The name of the assembled region that this one is part of, or null.</summary>
    public async Task<string> AssembledAroundAsync(OVDBDatabaseContext db, int id, CancellationToken cancellationToken = default)
    {
        var around = Ancestors(id);
        return await db.RegionNetworks.Where(n => n.Version > 0 && around.Contains(n.RegionId)).Select(n => n.Region.Name).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// How much of a region has been assembled, as parts done out of parts in total: 1 of 1 when it
    /// lies in an assembled region, otherwise counted over the regions directly inside it.
    /// </summary>
    public (int Done, int Total) Parts(int id, IReadOnlySet<int> assembled)
    {
        if (assembled.Contains(id) || Ancestors(id).Any(assembled.Contains))
            return (1, 1);
        var children = _children[id].ToList();
        return children.Count == 0 ? (0, 1) : (children.Count(c => IsWhole(c, assembled)), children.Count);
    }

    private bool IsWhole(int id, IReadOnlySet<int> assembled) =>
        assembled.Contains(id) || (_children[id].Any() && _children[id].All(c => IsWhole(c, assembled)));
}
