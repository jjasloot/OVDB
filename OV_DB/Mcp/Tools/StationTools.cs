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
public class StationTools(OVDBDatabaseContext dbContext, IStationTripMatcher matcher, IMatcherWarmupQueue warmupQueue, McpLookups lookups)
{
    public const int MaxStations = 50;

    [McpServerTool(Name = "station_history", Title = "Station history", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Has the user been to these stations, and how is that known? Give station_ids (up to 50, from resolve) or one region_id. " +
        "Per station: 'visit' is the user's own record (level got_on_off or stopped, with first dates) — that is the answer to " +
        "\"have I been here\". 'trips_by_evidence' counts the user's trips that reach the station, by how that is known: " +
        "route_endpoint means a trip started or ended there; passed_nearby only means the line runs within 300 m, and OVDB " +
        "cannot tell whether that train stopped — never report passed_nearby as a visit. With one station id the trips are " +
        "listed too. With region_id: the region's stations split into visited (by level) and not visited.")]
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
        var regions = await lookups.RegionsAsync(cancellationToken);

        var stations = await dbContext.Stations.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Name })
            .ToDictionaryAsync(s => s.Id, cancellationToken);
        var regionRows = await dbContext.Stations.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .SelectMany(s => s.Regions, (s, region) => new { s.Id, RegionId = region.Id })
            .ToListAsync(cancellationToken);
        var stationRegions = regionRows.ToLookup(r => r.Id, r => r.RegionId);
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && ids.Contains(v.StationId))
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        // The trips the visits name as "first", to say which trip that was rather than just an id.
        var firstTripIds = visits.Values
            .SelectMany(v => new[] { v.FirstStoppedRouteInstanceId, v.FirstEntryExitRouteInstanceId })
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
        var firstTrips = firstTripIds.Count == 0
            ? []
            : await dbContext.RouteInstances.AsNoTracking()
                .Where(ri => firstTripIds.Contains(ri.RouteInstanceId))
                .Where(ri => ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
                .Select(ri => new { ri.RouteInstanceId, ri.Date, ri.Route.Name, ri.Route.NameNL })
                .ToDictionaryAsync(ri => ri.RouteInstanceId, cancellationToken);
        string? FirstTrip(int? tripId) => tripId is { } id && firstTrips.TryGetValue(id, out var trip)
            ? $"{McpLookups.Day(trip.Date)} {McpLookups.Pick(dutch, trip.Name, trip.NameNL)} (trip {id})"
            : null;

        var known = ids.Where(stations.ContainsKey).ToList();
        if (known.Count > 0)
        {
            await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
        }

        var single = known.Count == 1 && ids.Count == 1;
        var items = new List<StationHistoryItem>();
        foreach (var id in known)
        {
            var visit = visits.GetValueOrDefault(id);
            var found = await matcher.FindStationTripsAsync(userId, id, cancellationToken);
            var reached = found.Offered
                .Select(candidate => (Candidate: candidate, Evidence: StationEvidence.For(candidate, visit)))
                .ToList();
            var newestFirst = reached
                .OrderByDescending(r => r.Candidate.Date)
                .ThenByDescending(r => r.Candidate.StartTime ?? DateTime.MinValue)
                .ToList();

            var deepest = regions.Deepest(stationRegions[id]);
            items.Add(new StationHistoryItem
            {
                Id = id,
                Name = stations[id].Name,
                Region = deepest is { } region ? regions.Path(region, dutch) : null,
                Visit = visit == null ? null : new StationVisitInfo
                {
                    FirstStopped = McpLookups.Day(visit.FirstStoppedDate),
                    FirstStoppedTrip = FirstTrip(visit.FirstStoppedRouteInstanceId),
                    FirstGotOnOff = McpLookups.Day(visit.FirstEntryExitDate),
                    FirstGotOnOffTrip = FirstTrip(visit.FirstEntryExitRouteInstanceId)
                },
                Visited = visit == null ? "no" : McpLookups.VisitLevel(visit),
                Trips = reached.Count,
                TripsByEvidence = reached.Count == 0 ? null : StationEvidence.All
                    .Select(evidence => (evidence, Count: reached.Count(r => r.Evidence == evidence)))
                    .Where(pair => pair.Count > 0)
                    .ToDictionary(pair => pair.evidence, pair => pair.Count),
                LatestTrip = newestFirst.Count > 0 && !single ? Trip(newestFirst[0].Candidate, newestFirst[0].Evidence, dutch) : null,
                TripList = single ? newestFirst.Take(tripLimit).Select(r => Trip(r.Candidate, r.Evidence, dutch)).ToList() : null,
                TripListTruncated = single && newestFirst.Count > tripLimit
                    ? $"Showing the {tripLimit} most recent of {newestFirst.Count} trips; query_trips with this station and a date range lists the rest."
                    : null,
                OtherModesNearby = found.Withheld.Count > 0 ? found.Withheld.Count : null
            });
        }

        var unknown = ids.Where(id => !stations.ContainsKey(id)).ToList();
        return new StationHistoryResult
        {
            Stations = items,
            UnknownStationIds = unknown.Count > 0 ? unknown : null,
            Evidence = StationEvidence.Explanation,
            Notes = items.Any(i => i.OtherModesNearby != null)
                ? ["other_modes_nearby: trips by bus, tram or metro that pass within 300 m and are not counted, because a train reaches this station."]
                : null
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

        return new StationHistoryResult
        {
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

    private StationTripItem Trip(TripCandidate candidate, string evidence, bool dutch) => new()
    {
        TripId = candidate.RouteInstanceId,
        Date = McpLookups.Day(candidate.Date),
        Start = McpLookups.LocalTime(candidate.StartTime),
        Route = candidate.RouteName,
        RouteId = candidate.RouteId,
        Ends = string.IsNullOrWhiteSpace(candidate.From) && string.IsNullOrWhiteSpace(candidate.To) ? null : $"{candidate.From} – {candidate.To}",
        Type = McpLookups.Pick(dutch, candidate.RouteTypeName, candidate.RouteTypeNameNL),
        Evidence = evidence,
        Link = lookups.RouteTripsLink(candidate.RouteId)
    };
}

public sealed class StationHistoryResult
{
    public List<StationHistoryItem>? Stations { get; set; }
    /// <summary>Ids that are not stations — reported, never silently dropped.</summary>
    public List<int>? UnknownStationIds { get; set; }
    /// <summary>What the evidence levels mean.</summary>
    public string? Evidence { get; set; }
    public RegionSummary? Region { get; set; }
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

public sealed class RegionStationItem
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Level { get; set; }
    public string? First { get; set; }
}
