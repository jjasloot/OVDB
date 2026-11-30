#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Tools;

#pragma warning disable IDE1006, CA1707 // snake_case tool parameters: see TripTools

[McpServerToolType]
public class StationTools(OVDBDatabaseContext dbContext, StationFacts facts, McpLookups lookups)
{
    public const int MaxStations = 50;

    [McpServerTool(Name = "station_history", Title = "Station history", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Has the user been to these stations, and how is that known? Give station_ids (up to 50, from resolve) or one region_id. " +
        "Per station: 'visit' is the user's own record (level got_on_off or stopped, with first dates) — that is the answer to " +
        "\"have I been here\". 'trips_by_evidence' counts the user's trips that reach the station, by how that is known: " +
        "confirmed_got_on_off / confirmed_stopped mean the user's own visit record names that trip as the first one; " +
        "route_endpoint means a trip started or ended there; passed_nearby only means the line runs within 300 m, and OVDB " +
        "cannot tell whether that train stopped — never report passed_nearby as a visit. A visit level 'visited_undated' means " +
        "the user marked the station but no date or level is known yet. With one station id the trips are listed too. With " +
        "region_id: the region's stations split into visited (by level) and not visited, plus the same counts for each of its " +
        "sub-regions (a country's provinces, cantons or states) — one call for \"how far am I in every canton\".")]
    public async Task<StationHistoryResult> StationHistory(
        ClaimsPrincipal? user,
        [Description("Station ids from resolve (kind 'station'), at most 50. One call for a handful of stations beats one call each.")] int[]? station_ids = null,
        [Description("Instead of station_ids: a region id from resolve (kind 'region'), for all its stations.")] int? region_id = null,
        [Description("Most trips (one station) or stations per list (a region) to return. Default 50 trips / 100 stations, at most 500.")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var hasStations = station_ids is { Length: > 0 };
        if (hasStations == region_id.HasValue)
        {
            throw new McpException("Give either station_ids or region_id (one of them).");
        }
        return hasStations
            ? await ForStationsAsync(userId, station_ids!.Distinct().ToList(), McpLookups.Limit(limit, 50), cancellationToken)
            : await ForRegionAsync(userId, region_id!.Value, McpLookups.Limit(limit, 100), cancellationToken);
    }

    private async Task<StationHistoryResult> ForStationsAsync(int userId, List<int> ids, int tripLimit, CancellationToken cancellationToken)
    {
        if (ids.Count > MaxStations)
        {
            throw new McpException($"At most {MaxStations} stations in one call; got {ids.Count}.");
        }
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var items = await facts.ForStationsAsync(userId, ids, dutch, ids.Count == 1 ? tripLimit : null, cancellationToken);

        var unknown = ids.Except(items.Select(i => i.Id)).ToList();
        return new StationHistoryResult
        {
            Stations = items,
            UnknownStationIds = unknown.Count > 0 ? unknown : null,
            Evidence = StationEvidence.Explanation,
            Notes = items.Any(i => i.OtherModesNearby != null) ? [StationFacts.OtherModesNote] : null
        };
    }

    private async Task<StationHistoryResult> ForRegionAsync(int userId, int regionId, int limit, CancellationToken cancellationToken)
    {
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var regions = await lookups.RegionsAsync(cancellationToken);
        if (regions.Find(regionId) == null)
        {
            throw new McpException($"Unknown region id {regionId}. Use resolve with kind 'region' to find it.");
        }

        // The stations the app counts for a region: not the hidden ones, not the special ones.
        var stations = await dbContext.Stations.AsNoTracking()
            .Where(s => s.Regions.Any(r => r.Id == regionId))
            .Where(s => !s.Hidden && !s.Special)
            .OrderBy(s => s.Name)
            .Select(s => new { s.Id, s.Name })
            .ToListAsync(cancellationToken);
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && v.Station.Regions.Any(r => r.Id == regionId))
            .Select(v => new { v.StationId, v.FirstStoppedDate, v.FirstEntryExitDate })
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        var visited = new List<RegionStationItem>();
        var unvisited = new List<RegionStationItem>();
        int gotOnOff = 0, stopped = 0, undated = 0;
        foreach (var station in stations)
        {
            if (!visits.TryGetValue(station.Id, out var visit))
            {
                unvisited.Add(new RegionStationItem { Id = station.Id, Name = station.Name });
                continue;
            }
            var level = visit.FirstEntryExitDate.HasValue ? VisitLevels.GotOnOff
                : visit.FirstStoppedDate.HasValue ? VisitLevels.Stopped
                : VisitLevels.Undated;
            _ = level switch
            {
                VisitLevels.GotOnOff => gotOnOff++,
                VisitLevels.Stopped => stopped++,
                _ => undated++
            };
            visited.Add(new RegionStationItem
            {
                Id = station.Id,
                Name = station.Name,
                Level = level,
                First = McpLookups.Day(visit.FirstStoppedDate ?? visit.FirstEntryExitDate)
            });
        }

        var notes = new List<string>
        {
            "Visited means the user marked the station; 'stopped' is a train they were on calling there, 'got_on_off' is boarding or alighting.",
            "This lists the user's own records only. For trips that merely pass a station, ask station_history with station_ids."
        };
        if (visited.Count > limit || unvisited.Count > limit)
        {
            notes.Add($"Lists are cut at {limit} stations each (alphabetical); the counts are complete. Raise limit (max {McpLookups.MaxRows}) or ask about a smaller region.");
        }

        // The same counts one level down, so "every canton" is one call rather than one per canton.
        var children = regions.All.Where(r => r.ParentId == regionId).Select(r => r.Id).ToList();
        List<SubregionSummary>? subregions = null;
        if (children.Count > 0)
        {
            var membership = await dbContext.Stations.AsNoTracking()
                .Where(st => st.Regions.Any(r => r.Id == regionId) && !st.Hidden && !st.Special)
                .SelectMany(st => st.Regions.Where(r => children.Contains(r.Id)), (st, r) => new { StationId = st.Id, RegionId = r.Id })
                .ToListAsync(cancellationToken);
            subregions = membership
                .GroupBy(m => m.RegionId)
                .Select(g =>
                {
                    var ids = g.Select(m => m.StationId).Distinct().ToList();
                    var visitedHere = ids.Where(visits.ContainsKey).ToList();
                    return new SubregionSummary
                    {
                        Id = g.Key,
                        Name = McpLookups.Pick(dutch, regions.Find(g.Key)!.Name, regions.Find(g.Key)!.NameNL),
                        Stations = ids.Count,
                        Visited = visitedHere.Count,
                        GotOnOff = visitedHere.Count(id => visits[id].FirstEntryExitDate.HasValue),
                        Percent = ids.Count == 0 ? 0 : Math.Round(100.0 * visitedHere.Count / ids.Count, 1)
                    };
                })
                .OrderByDescending(r => r.Percent)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return new StationHistoryResult
        {
            Subregions = subregions,
            Region = new RegionSummary
            {
                Id = regionId,
                Name = regions.Path(regionId, dutch),
                Stations = stations.Count,
                Visited = visited.Count,
                GotOnOff = gotOnOff,
                StoppedOnly = stopped,
                Undated = undated > 0 ? undated : null,
                NotVisited = unvisited.Count
            },
            Visited = visited.Take(limit).ToList(),
            NotVisited = unvisited.Take(limit).ToList(),
            Notes = notes
        };
    }
}

public sealed class StationHistoryResult
{
    public List<StationHistoryItem>? Stations { get; set; }
    /// <summary>Ids that are not stations — reported, never silently dropped.</summary>
    public List<int>? UnknownStationIds { get; set; }
    /// <summary>What the evidence levels mean.</summary>
    public string? Evidence { get; set; }
    public RegionSummary? Region { get; set; }
    /// <summary>For a region with sub-regions: the same counts for each, best covered first.</summary>
    public List<SubregionSummary>? Subregions { get; set; }
    public List<RegionStationItem>? Visited { get; set; }
    public List<RegionStationItem>? NotVisited { get; set; }
    public List<string>? Notes { get; set; }
}

public sealed class StationHistoryItem
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Region { get; set; }
    /// <summary>"no", or the level of the user's own visit record.</summary>
    public string Visited { get; set; } = "no";
    /// <summary>The dates behind that level, and the trips they were taken from.</summary>
    public StationVisitInfo? Visit { get; set; }
    /// <summary>The user's trips whose route reaches the station, whatever the evidence.</summary>
    public int Trips { get; set; }
    public Dictionary<string, int>? TripsByEvidence { get; set; }
    public StationTripItem? LatestTrip { get; set; }
    public List<StationTripItem>? TripList { get; set; }
    public string? TripListTruncated { get; set; }
    public int? OtherModesNearby { get; set; }
}

public sealed class StationVisitInfo
{
    public string? FirstStopped { get; set; }
    public string? FirstStoppedTrip { get; set; }
    public string? FirstGotOnOff { get; set; }
    public string? FirstGotOnOffTrip { get; set; }
}

public sealed class StationTripItem
{
    public int TripId { get; set; }
    public string Date { get; set; } = "";
    public string? Start { get; set; }
    public string Route { get; set; } = "";
    public int RouteId { get; set; }
    public string? Ends { get; set; }
    public string? Type { get; set; }
    public string Evidence { get; set; } = "";
    public string? Link { get; set; }
}

public sealed class RegionSummary
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Stations { get; set; }
    public int Visited { get; set; }
    public int GotOnOff { get; set; }
    public int StoppedOnly { get; set; }
    public int? Undated { get; set; }
    public int NotVisited { get; set; }
}

public sealed class SubregionSummary
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Stations { get; set; }
    public int Visited { get; set; }
    public int GotOnOff { get; set; }
    /// <summary>Visited as a share of the stations, in percent.</summary>
    public double Percent { get; set; }
}

public sealed class RegionStationItem
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Level { get; set; }
    public string? First { get; set; }
}
