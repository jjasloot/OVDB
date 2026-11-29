#nullable enable
using Microsoft.EntityFrameworkCore;
using OV_DB.Mcp.Tools;
using OV_DB.Services;
using OVDB_database.Database;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp;

/// <summary>
/// What OVDB knows about the user and a station, as separate facts: their own visit record, and
/// their trips that reach it with how that is known. Behind <c>station_history</c> and
/// <c>line_history</c>, so both say the same thing about the same station.
/// </summary>
public class StationFacts(OVDBDatabaseContext dbContext, IStationTripMatcher matcher, IMatcherWarmupQueue warmupQueue, McpLookups lookups)
{
    public const string OtherModesNote =
        "other_modes_nearby: trips by bus, tram or metro that pass within 300 m and are not counted, because a train reaches this station.";

    /// <summary>
    /// One item per id that is a station, in the order given; ids that are not stations are left out.
    /// </summary>
    /// <param name="tripLimit">List this many of each station's trips, newest first; null for only the latest one.</param>
    public async Task<List<StationHistoryItem>> ForStationsAsync(int userId, IReadOnlyList<int> ids, bool dutch, int? tripLimit, CancellationToken cancellationToken)
    {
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

        var known = ids.Where(stations.ContainsKey).Distinct().ToList();
        if (known.Count > 0)
        {
            await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
        }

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
                LatestTrip = newestFirst.Count > 0 && tripLimit == null ? Trip(newestFirst[0].Candidate, newestFirst[0].Evidence, dutch) : null,
                TripList = tripLimit is { } limit ? newestFirst.Take(limit).Select(r => Trip(r.Candidate, r.Evidence, dutch)).ToList() : null,
                TripListTruncated = tripLimit is { } cut && newestFirst.Count > cut
                    ? $"Showing the {cut} most recent of {newestFirst.Count} trips; query_trips with this station and a date range lists the rest."
                    : null,
                OtherModesNearby = found.Withheld.Count > 0 ? found.Withheld.Count : null
            });
        }
        return items;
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
