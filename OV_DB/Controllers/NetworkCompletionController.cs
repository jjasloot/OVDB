using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using NetTopologySuite.Geometries;
using OV_DB.Extensions;
using OV_DB.Hubs;
using OV_DB.Services.Network;
using OVDB_database.Database;
using OVDB_database.Models;

namespace OV_DB.Controllers;

/// <summary>
/// Region rail network completion (docs/region-network-completion.md): assembly, status and the
/// read path. A network is readable once published (Version &gt; 0), whatever its latest run is doing.
/// </summary>
[Route("api/networks")]
[ApiController]
[Authorize]
public class NetworkCompletionController(OVDBDatabaseContext dbContext, IHubContext<MapGenerationHub> hubContext) : ControllerBase
{
    /// <summary>Upper bound on ways in one override request: an edge has tens, a whole line a few hundred.</summary>
    public const int MaxOverrideWays = 2000;
    /// <summary>A reader retries this often when a publish lands between its queries.</summary>
    private const int ConsistentReadAttempts = 3;

    public sealed record NetworkStatusDto(int Id, NetworkMode Mode, NetworkStatus Status, DateTime? AssembledAt,
        string OsmDataTimestamp, int EdgeCount, int Version, double TotalKm, double BonusKm, bool ClassifiedByRelations, string Error);

    /// <summary>
    /// <see cref="AssembledIn"/>: the region or regions whose assembly this one's network comes from,
    /// itself included. When only some of a country's parts have been assembled, <see cref="PartsDone"/>
    /// is less than <see cref="PartsTotal"/> and the totals cover just those.
    /// </summary>
    public sealed record RegionNetworksDto(int RegionId, string Name, string NameNL, int? ParentRegionId, int[] AssembledIn,
        int PartsDone, int PartsTotal, List<RegionNetworkSummaryDto> Networks);
    public sealed record RegionNetworkSummaryDto(NetworkMode Mode, string Version, double TotalKm, double BonusKm, int EdgeCount, DateTime? AssembledAt, bool ClassifiedByRelations);

    /// <summary><see cref="Geometry"/> is GeoJSON written by <see cref="NetworkGeo.ToGeoJson"/> and embedded as-is.</summary>
    public sealed record GeometryEdgeDto(long Id, string Name, string FromStation, string ToStation, double LengthKm, bool IsPassenger, Newtonsoft.Json.Linq.JRaw Geometry);
    public sealed record GeometryDto(string Version, double TotalKm, double BonusKm, List<GeometryEdgeDto> Edges);

    public sealed record CoveredEdgeDto(long Id, List<double[]> Intervals);
    public sealed record CompletionDto(string Version, double Percent, double CoveredKm, double TotalKm, double BonusKm, List<CoveredEdgeDto> Edges);

    public sealed record MissingDto(string Name, string FromStation, string ToStation, double MissingKm, long[] EdgeIds);
    public sealed record GapDto(double LengthKm, long[] EdgeIds);

    // ---- assembly (admin) --------------------------------------------------------------------

    /// <summary>Queue assembly of both networks of a region, unless it is part of an assembled one (409 with its name); <paramref name="refresh"/> refetches OSM instead of using the cache.</summary>
    [HttpPost("region/{regionId:int}/assemble")]
    public async Task<IActionResult> AssembleAsync(int regionId, [FromQuery] bool refresh = false)
    {
        if (!User.IsAdmin())
            return Forbid();
        if (!await dbContext.Regions.AnyAsync(r => r.Id == regionId))
            return NotFound();
        var tree = await RegionTree.LoadAsync(dbContext);
        if (await tree.AssembledAroundAsync(dbContext, regionId) is { } around)
            return Conflict(around);

        await QueueAssemblyAsync(regionId, refresh);
        return Ok();
    }

    /// <summary>Rematch every route of a region against its networks without reassembling (after a constant change, say).</summary>
    [HttpPost("region/{regionId:int}/rematch")]
    public async Task<IActionResult> RematchAsync(int regionId)
    {
        if (!User.IsAdmin())
            return Forbid();
        if (!await dbContext.RegionNetworks.AnyAsync(n => n.RegionId == regionId && n.Version > 0))
            return NotFound();
        NetworkMatchQueueService.Queue.Enqueue(new NetworkChanged(regionId));
        return Ok();
    }

    /// <summary>
    /// Record the run as queued (the published data stays readable) and enqueue it. A region
    /// without network rows yet gets them when the run starts.
    /// </summary>
    private async Task QueueAssemblyAsync(int regionId, bool refresh)
    {
        await dbContext.RegionNetworks
            .Where(n => n.RegionId == regionId && n.Status != NetworkStatus.Assembling)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.Status, NetworkStatus.Queued));
        RegionNetworkAssemblyService.Enqueue(regionId, refresh);
        await hubContext.Clients.All.SendAsync(MapGenerationHub.NetworkUpdateMethod, regionId, 0);
    }

    // ---- curation (admin) --------------------------------------------------------------------

    public sealed record OverrideDto(long Id, int RegionId, long OsmWayId, NetworkOverrideKind Kind, DateTime CreatedAt);
    public sealed record OverrideRequest(long[] OsmWayIds, NetworkOverrideKind Kind);

    public sealed record EdgeWaysDto(int RegionId, long[] OsmWayIds);

    /// <summary>The OSM ways an edge was built from — what an override is keyed by — and the region to reassemble after one.</summary>
    [HttpGet("edges/{edgeId:long}/ways")]
    public async Task<ActionResult<EdgeWaysDto>> EdgeWaysAsync(long edgeId)
    {
        if (!User.IsAdmin())
            return Forbid();
        var edge = await dbContext.NetworkEdges.Where(e => e.Id == edgeId).Select(e => new { e.Network.RegionId, e.OsmWayIds }).FirstOrDefaultAsync();
        if (edge == null)
            return NotFound();
        return new EdgeWaysDto(edge.RegionId, Newtonsoft.Json.JsonConvert.DeserializeObject<long[]>(edge.OsmWayIds) ?? []);
    }

    [HttpGet("region/{regionId:int}/overrides")]
    public async Task<ActionResult<List<OverrideDto>>> OverridesAsync(int regionId)
    {
        if (!User.IsAdmin())
            return Forbid();
        var assembledIn = (await FindScopeAsync(regionId)).Select(n => n.RegionId).ToList();
        return await dbContext.NetworkWayOverrides
            .Where(o => assembledIn.Contains(o.RegionId))
            .OrderByDescending(o => o.CreatedAt)
            // Stored as UTC; say so, or the client renders it as local time.
            .Select(o => new OverrideDto(o.Id, o.RegionId, o.OsmWayId, o.Kind, DateTime.SpecifyKind(o.CreatedAt, DateTimeKind.Utc)))
            .ToListAsync();
    }

    /// <summary>
    /// Force ways out of the network or into a mode, then reassemble the region from the cached
    /// fetch so the change shows up. Upserts: a way already overridden gets the new kind.
    /// </summary>
    [HttpPost("region/{regionId:int}/overrides")]
    public async Task<ActionResult<List<OverrideDto>>> AddOverridesAsync(int regionId, [FromBody] OverrideRequest request)
    {
        if (!User.IsAdmin())
            return Forbid();
        if (request?.OsmWayIds == null || request.OsmWayIds.Length == 0)
            return BadRequest("No ways given.");
        if (request.OsmWayIds.Length > MaxOverrideWays)
            return BadRequest($"At most {MaxOverrideWays} ways per request.");
        if (request.OsmWayIds.Any(id => id <= 0))
            return BadRequest("OSM way ids are positive.");
        if (!System.Enum.IsDefined(request.Kind))
            return BadRequest("Unknown override kind.");
        if (!await dbContext.RegionNetworks.AnyAsync(n => n.RegionId == regionId))
            return NotFound();

        // One timestamp per request: the ways of one curated stretch share it, which is how the
        // UI groups them into a single entry with a single undo.
        var now = DateTime.UtcNow;
        var wayIds = request.OsmWayIds.Distinct().ToList();
        var existing = await dbContext.NetworkWayOverrides
            .Where(o => wayIds.Contains(o.OsmWayId))
            .ToDictionaryAsync(o => o.OsmWayId);
        foreach (var wayId in wayIds)
        {
            if (existing.TryGetValue(wayId, out var row))
            {
                row.RegionId = regionId;
                row.Kind = request.Kind;
                row.CreatedAt = now;
            }
            else
            {
                dbContext.NetworkWayOverrides.Add(new NetworkWayOverride { RegionId = regionId, OsmWayId = wayId, Kind = request.Kind, CreatedAt = now });
            }
        }
        await dbContext.SaveChangesAsync();

        await QueueAssemblyAsync(regionId, refresh: false);
        return await OverridesAsync(regionId);
    }

    public sealed record RemoveOverridesRequest(long[] OsmWayIds);

    /// <summary>Remove the overrides of several ways at once (one curated stretch) with a single reassembly.</summary>
    [HttpPost("region/{regionId:int}/overrides/remove")]
    public async Task<IActionResult> RemoveOverridesAsync(int regionId, [FromBody] RemoveOverridesRequest request)
    {
        if (!User.IsAdmin())
            return Forbid();
        if (request?.OsmWayIds == null || request.OsmWayIds.Length == 0)
            return BadRequest("No ways given.");
        if (request.OsmWayIds.Length > MaxOverrideWays)
            return BadRequest($"At most {MaxOverrideWays} ways per request.");

        var wayIds = request.OsmWayIds.Distinct().ToList();
        var removed = await dbContext.NetworkWayOverrides
            .Where(o => o.RegionId == regionId && wayIds.Contains(o.OsmWayId))
            .ExecuteDeleteAsync();
        if (removed == 0)
            return NotFound();

        await QueueAssemblyAsync(regionId, refresh: false);
        return NoContent();
    }

    [HttpDelete("region/{regionId:int}/overrides/{osmWayId:long}")]
    public async Task<IActionResult> RemoveOverrideAsync(int regionId, long osmWayId)
    {
        if (!User.IsAdmin())
            return Forbid();
        var removed = await dbContext.NetworkWayOverrides
            .Where(o => o.RegionId == regionId && o.OsmWayId == osmWayId)
            .ExecuteDeleteAsync();
        if (removed == 0)
            return NotFound();

        await QueueAssemblyAsync(regionId, refresh: false);
        return NoContent();
    }

    /// <summary>Per-mode state of a region's networks. The failure text is for admins only: it can carry internals.</summary>
    [HttpGet("region/{regionId:int}/status")]
    public async Task<ActionResult<NetworkStatusDto[]>> StatusAsync(int regionId)
    {
        var isAdmin = User.IsAdmin();
        var rows = await dbContext.RegionNetworks
            .Where(n => n.RegionId == regionId)
            .OrderBy(n => n.Mode)
            .Select(n => new NetworkStatusDto(n.Id, n.Mode, n.Status, n.AssembledAt, n.OsmDataTimestamp, n.EdgeCount,
                n.Version, n.TotalKm, n.BonusKm, n.ClassifiedByRelations, isAdmin ? n.Error : null))
            .ToListAsync();
        return rows.ToArray();
    }

    // ---- read path -------------------------------------------------------------------------

    /// <summary>An assembled region that (part of) a network comes from.</summary>
    private sealed record ScopeNetwork(int Id, int RegionId, NetworkMode Mode, int Version, bool ClassifiedByRelations);

    /// <summary>The published networks a region's own is selected from: the assembled region it lies in, or those inside it.</summary>
    private async Task<List<ScopeNetwork>> FindScopeAsync(int regionId, NetworkMode? mode = null)
    {
        var tree = await RegionTree.LoadAsync(dbContext);
        List<int> related = [regionId, .. tree.Ancestors(regionId), .. tree.Descendants(regionId)];
        return await dbContext.RegionNetworks
            .Where(n => n.Version > 0 && related.Contains(n.RegionId) && (mode == null || n.Mode == mode))
            .OrderBy(n => n.Id)
            .Select(n => new ScopeNetwork(n.Id, n.RegionId, n.Mode, n.Version, n.ClassifiedByRelations))
            .ToListAsync();
    }

    /// <summary>Changes whenever any of the networks does.</summary>
    private static string VersionOf(IEnumerable<ScopeNetwork> scope) => string.Join("-", scope.Select(n => $"{n.Id}.{n.Version}"));

    private IQueryable<NetworkEdge> EdgesOf(int regionId, NetworkMode mode) =>
        dbContext.NetworkEdges.Where(e => e.Network.Mode == mode && e.Regions.Any(r => r.RegionId == regionId));

    /// <summary>
    /// Regions with a network, assembled themselves or part of (or made up of) assembled ones, and
    /// their per-mode totals. Drives the picker. Deliberately user-independent: the caller's covered
    /// km come from the completion call, not from scanning every match row the user has.
    /// </summary>
    [HttpGet("regions")]
    public async Task<ActionResult<List<RegionNetworksDto>>> RegionsAsync()
    {
        var networks = await dbContext.RegionNetworks
            .Where(n => n.Version > 0)
            .OrderBy(n => n.Id)
            .Select(n => new { Scope = new ScopeNetwork(n.Id, n.RegionId, n.Mode, n.Version, n.ClassifiedByRelations), n.AssembledAt })
            .ToListAsync();
        if (networks.Count == 0)
            return new List<RegionNetworksDto>();
        var totals = await dbContext.NetworkEdgeRegions
            .GroupBy(r => new { r.RegionId, r.Edge.Network.Mode, r.Edge.IsPassenger })
            .Select(g => new { g.Key.RegionId, g.Key.Mode, g.Key.IsPassenger, Km = g.Sum(r => r.Edge.LengthKm), Count = g.Count() })
            .ToListAsync();
        var tree = await RegionTree.LoadAsync(dbContext);
        var assembled = networks.Select(n => n.Scope.RegionId).ToHashSet();

        var result = new List<RegionNetworksDto>();
        foreach (var region in totals.GroupBy(t => t.RegionId))
        {
            var node = tree.Find(region.Key);
            HashSet<int> related = [region.Key, .. tree.Ancestors(region.Key), .. tree.Descendants(region.Key)];
            var scope = networks.Where(n => related.Contains(n.Scope.RegionId)).ToList();
            var (done, total) = tree.Parts(region.Key, assembled);
            result.Add(new RegionNetworksDto(region.Key, node.Name, node.NameNL, node.ParentId, scope.Select(n => n.Scope.RegionId).Distinct().ToArray(), done, total,
                region.GroupBy(t => t.Mode).OrderBy(g => g.Key).Select(g =>
                {
                    var ofMode = scope.Where(n => n.Scope.Mode == g.Key).ToList();
                    return new RegionNetworkSummaryDto(g.Key, VersionOf(ofMode.Select(n => n.Scope)),
                        Math.Round(g.Where(t => t.IsPassenger).Sum(t => t.Km), 1), Math.Round(g.Where(t => !t.IsPassenger).Sum(t => t.Km), 1),
                        g.Sum(t => t.Count), ofMode.Min(n => n.AssembledAt), ofMode.All(n => n.Scope.ClassifiedByRelations));
                }).ToList()));
        }
        return result.OrderBy(r => r.Name).ToList();
    }

    /// <summary>The static network: simplified geometry per edge. User-independent; cacheable by version.</summary>
    [HttpGet("region/{regionId:int}/{mode}/geometry")]
    public async Task<ActionResult<GeometryDto>> GeometryAsync(int regionId, NetworkMode mode)
    {
        for (var attempt = 1; ; attempt++)
        {
            var version = VersionOf(await FindScopeAsync(regionId, mode));
            if (version == "")
                return NotFound();

            // A 304 must repeat the validators of the 200 it stands for.
            var etag = new EntityTagHeaderValue($"\"{version}\"");
            Response.Headers.ETag = etag.ToString();
            Response.Headers.CacheControl = "private, no-cache";
            if (IfNoneMatchHits(etag))
                return StatusCode(StatusCodes.Status304NotModified);

            var rows = await EdgesOf(regionId, mode)
                .Select(e => new { e.Id, e.Name, e.FromStation, e.ToStation, e.LengthKm, e.IsPassenger, e.SimplifiedGeometry })
                .ToListAsync();
            var edges = rows
                .Select(e => new GeometryEdgeDto(e.Id, e.Name, e.FromStation, e.ToStation, e.LengthKm, e.IsPassenger,
                    new Newtonsoft.Json.Linq.JRaw(NetworkGeo.ToGeoJson(e.SimplifiedGeometry))))
                .ToList();
            if (attempt < ConsistentReadAttempts && version != VersionOf(await FindScopeAsync(regionId, mode)))
                continue;
            return new GeometryDto(version, Math.Round(rows.Where(e => e.IsPassenger).Sum(e => e.LengthKm), 1),
                Math.Round(rows.Where(e => !e.IsPassenger).Sum(e => e.LengthKm), 1), edges);
        }
    }

    /// <summary>
    /// The caller's coverage of one network, exact to the sample: per covered edge the covered
    /// runs as [start, end] fractions of the SIMPLIFIED geometry's length, ready to cut.
    /// <paramref name="from"/> and <paramref name="to"/> are calendar days, both inclusive.
    /// </summary>
    [HttpGet("region/{regionId:int}/{mode}/completion")]
    public async Task<ActionResult<CompletionDto>> CompletionAsync(int regionId, NetworkMode mode, [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null)
    {
        var userId = User.GetUserId();
        for (var attempt = 1; ; attempt++)
        {
            var version = VersionOf(await FindScopeAsync(regionId, mode));
            if (version == "")
                return NotFound();

            var rows = await OwnedMatchRows(userId, from, to)
                .Where(m => m.Edge.Network.Mode == mode && m.Edge.Regions.Any(r => r.RegionId == regionId))
                .Select(m => new { m.NetworkEdgeId, m.CoveredSamples })
                .ToListAsync();
            var edgeIds = rows.Select(r => r.NetworkEdgeId).Distinct().ToList();
            var edges = await dbContext.NetworkEdges
                .Where(e => edgeIds.Contains(e.Id))
                .Select(e => new { e.Id, e.SampleCount, e.LengthKm, e.IsPassenger, e.Geometry, e.SimplifiedGeometry })
                .ToDictionaryAsync(e => e.Id);
            var totalKm = await EdgesOf(regionId, mode).Where(e => e.IsPassenger).SumAsync(e => e.LengthKm);

            // A publish between the two queries replaces every edge: read again rather than mix versions.
            if (attempt < ConsistentReadAttempts && version != VersionOf(await FindScopeAsync(regionId, mode)))
                continue;

            double coveredKm = 0, bonusKm = 0;
            var covered = new List<CoveredEdgeDto>(edgeIds.Count);
            foreach (var group in rows.GroupBy(r => r.NetworkEdgeId))
            {
                if (!edges.TryGetValue(group.Key, out var edge))
                    continue;
                var union = new bool[edge.SampleCount];
                foreach (var row in group)
                    NetworkLattice.OrInto(union, row.CoveredSamples);
                var km = edge.LengthKm * NetworkLattice.PopCount(union) / union.Length;
                if (edge.IsPassenger) coveredKm += km; else bonusKm += km;

                var remap = new SimplifiedChainage(edge.Geometry.Coordinates, edge.SimplifiedGeometry.Coordinates);
                var intervals = NetworkLattice.RunsToIntervals(union)
                    .Select(iv => new[] { Math.Round(remap.ToSimplifiedFraction(iv[0]), 3), Math.Round(remap.ToSimplifiedFraction(iv[1]), 3) })
                    .ToList();
                covered.Add(new CoveredEdgeDto(edge.Id, intervals));
            }

            var percent = totalKm <= 0 ? 0 : Math.Min(100, coveredKm / totalKm * 100);
            return new CompletionDto(version, Math.Round(percent, 1), Math.Round(coveredKm, 1), Math.Round(totalKm, 1), Math.Round(bonusKm, 1), covered);
        }
    }

    /// <summary>Uncovered passenger track as connected stretches per line name and station span: what to ride next.</summary>
    [HttpGet("region/{regionId:int}/{mode}/missing")]
    public async Task<ActionResult<List<MissingDto>>> MissingAsync(int regionId, NetworkMode mode, [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null, [FromQuery] double minKm = 0.5)
    {
        var userId = User.GetUserId();
        for (var attempt = 1; ; attempt++)
        {
            var version = VersionOf(await FindScopeAsync(regionId, mode));
            if (version == "")
                return NotFound();

            var edges = await EdgesOf(regionId, mode)
                .Where(e => e.IsPassenger)
                .Select(e => new { e.Id, e.Name, e.FromStation, e.ToStation, e.SampleCount, e.LengthKm, e.SimplifiedGeometry })
                .ToListAsync();
            var rows = await OwnedMatchRows(userId, from, to)
                .Where(m => m.Edge.IsPassenger && m.Edge.Network.Mode == mode && m.Edge.Regions.Any(r => r.RegionId == regionId))
                .Select(m => new { m.NetworkEdgeId, m.CoveredSamples })
                .ToListAsync();
            if (attempt < ConsistentReadAttempts && version != VersionOf(await FindScopeAsync(regionId, mode)))
                continue;

            var sampleCounts = edges.ToDictionary(e => e.Id, e => e.SampleCount);
            var coveredFraction = new Dictionary<long, double>();
            foreach (var group in rows.GroupBy(r => r.NetworkEdgeId))
            {
                if (!sampleCounts.TryGetValue(group.Key, out var count))
                    continue;
                var union = new bool[count];
                foreach (var row in group)
                    NetworkLattice.OrInto(union, row.CoveredSamples);
                coveredFraction[group.Key] = (double)NetworkLattice.PopCount(union) / count;
            }

            var uncovered = edges
                .Select(e => new MissingEdge(e.Id, e.Name, e.FromStation, e.ToStation,
                    e.LengthKm * (1 - coveredFraction.GetValueOrDefault(e.Id)),
                    e.SimplifiedGeometry.StartPoint.Coordinate, e.SimplifiedGeometry.EndPoint.Coordinate))
                .Where(e => e.MissingKm >= 0.05)
                .ToList();
            return MissingRuns.Group(uncovered, minKm)
                .Select(g => new MissingDto(g.Name, g.FromStation, g.ToStation, g.MissingKm, g.EdgeIds))
                .ToList();
        }
    }

    /// <summary>
    /// Places where a passenger line stops and continues shortly after, over track that does not
    /// count: usually a hole in a route relation, to be fixed in OpenStreetMap or with an override.
    /// </summary>
    [HttpGet("region/{regionId:int}/{mode}/gaps")]
    public async Task<ActionResult<List<GapDto>>> GapsAsync(int regionId, NetworkMode mode, [FromQuery] double maxKm = 5)
    {
        if (!User.IsAdmin())
            return Forbid();
        var edges = await EdgesOf(regionId, mode)
            .Select(e => new { e.Id, e.IsPassenger, e.LengthKm, e.SimplifiedGeometry })
            .ToListAsync();
        if (edges.Count == 0)
            return new List<GapDto>();
        var projection = new NetworkGeo.LocalProjection(edges[0].SimplifiedGeometry.StartPoint.Y);
        return NetworkGaps.Find(edges.Select(e => new GapEdge(e.Id, e.IsPassenger, e.LengthKm,
                projection.Project(e.SimplifiedGeometry.StartPoint.Coordinate), projection.Project(e.SimplifiedGeometry.EndPoint.Coordinate))).ToList(), maxKm)
            .Select(g => new GapDto(g.LengthKm, g.EdgeIds))
            .ToList();
    }

    /// <summary>RFC 9110 If-None-Match: a list, weak comparison, and "*".</summary>
    private bool IfNoneMatchHits(EntityTagHeaderValue etag)
    {
        var header = Request.Headers.IfNoneMatch;
        if (header.Count == 0 || !EntityTagHeaderValue.TryParseList(header, out var tags))
            return false;
        return tags.Any(t => t.Equals(EntityTagHeaderValue.Any) || t.Compare(etag, useStrongComparison: false));
    }

    /// <summary>
    /// Match rows of routes the caller owns and has actually travelled (an instance in the
    /// optional day range). Instance dates are calendar days, so the range is compared as days:
    /// <paramref name="to"/> includes the whole of that day.
    /// </summary>
    private IQueryable<RouteNetworkEdge> OwnedMatchRows(int userId, DateOnly? from, DateOnly? to)
    {
        var fromTime = from?.ToDateTime(TimeOnly.MinValue);
        var toExclusive = to?.AddDays(1).ToDateTime(TimeOnly.MinValue);
        return dbContext.RouteNetworkEdges
            .Where(m => m.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Where(m => m.Route.RouteInstances.Any(ri =>
                (fromTime == null || ri.Date >= fromTime) && (toExclusive == null || ri.Date < toExclusive)));
    }
}
