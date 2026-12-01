using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Simplify;
using OVDB_database.Database;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Services;

/// <summary>
/// Why a station and a trip are thought to belong together, weakest first. The order is deliberately
/// not the obvious one: a route endpoint beats a calling pattern, because starting or ending a
/// journey somewhere means you stood on the platform, while the train merely calling somewhere does
/// not.
/// </summary>
public enum VisitEvidence
{
    /// <summary>The line passes within the threshold. Cannot tell stopping from passing through.</summary>
    Proximity = 0,
    /// <summary>
    /// The train called here, according to the operator's own calling pattern. Supplied by the
    /// importer from Träwelling stopovers or OSM stop members — it cannot be derived from geometry,
    /// which is exactly why it is worth fetching.
    /// </summary>
    Stopover = 1,
    /// <summary>The journey started or ended here, so you were on the platform.</summary>
    RouteEndpoint = 2
}

/// <summary>A trip that might explain being at a station.</summary>
public sealed record TripCandidate(
    int RouteInstanceId,
    int RouteId,
    string RouteName,
    string From,
    string To,
    DateTime Date,
    VisitEvidence Evidence,
    double DistanceMetres,
    /// <summary>Departure and arrival, where known. Two trips on one date are told apart by these.</summary>
    DateTime? StartTime,
    DateTime? EndTime,
    string RouteTypeName,
    string RouteTypeNameNL,
    string RouteTypeColour,
    /// <summary>
    /// Whether the route's type counts as a train. Stations exist only for railway stations, so
    /// trains are the answer wherever one reaches the station — and everything else is offered only
    /// where none does, rather than never.
    /// </summary>
    bool IsTrain);

/// <summary>
/// One station's candidate trips, split by the rule that a train at a railway station outranks
/// everything else: what is offered, and what that rule held back.
/// </summary>
public sealed record StationTrips(
    IReadOnlyList<TripCandidate> Offered,
    /// <summary>
    /// Non-train trips kept out of <see cref="Offered"/> because a train reaches this station.
    /// Empty where the rule did not fire — with no train in range the non-trains <em>are</em> the
    /// offer, so there is nothing being held back from the user.
    /// </summary>
    IReadOnlyList<TripCandidate> Withheld);

/// <summary>A station a trip might explain having visited.</summary>
public sealed record StationCandidate(
    int StationId,
    string StationName,
    VisitEvidence Evidence,
    double DistanceMetres);

/// <summary>A station an operator says a train calls at, as named by the source it came from.</summary>
public readonly record struct StopPoint(string Name, double Lattitude, double Longitude);

/// <summary>How far the route index has got, for a caller that warmed it deliberately.</summary>
public readonly record struct MatcherWarmupProgress(int Processed, int Total);

public interface IStationTripMatcher
{
    Task<IReadOnlyList<TripCandidate>> FindTripsForStationAsync(int userId, int stationId, CancellationToken cancellationToken = default);
    /// <summary>
    /// The same search, with what the train rule held back kept rather than dropped — for the one
    /// caller that offers it as a second opinion instead of hiding it outright.
    /// </summary>
    Task<StationTrips> FindStationTripsAsync(int userId, int stationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StationCandidate>> FindStationsForTripAsync(int userId, int routeInstanceId, CancellationToken cancellationToken = default);
    /// <summary>
    /// The same for a route with no trip on it yet: which stations would a trip on it explain. For a
    /// caller proposing station visits before the trip exists.
    /// </summary>
    Task<IReadOnlyList<StationCandidate>> FindStationsForRouteAsync(int userId, int routeId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StationCandidate>> MatchStopsAsync(IEnumerable<StopPoint> stops, CancellationToken cancellationToken = default);
    /// <summary>
    /// Routes (any user's: scope them by their trips) passing within <paramref name="radiusMetres"/>
    /// of a point, with the nearest approach of each. For places that are no station — a viaduct, a
    /// tunnel, a border.
    /// </summary>
    Task<IReadOnlyDictionary<int, double>> FindRoutesNearAsync(double lattitude, double longitude, double radiusMetres, CancellationToken cancellationToken = default);
    /// <summary>The station at each end of these routes, where one lies within 300 m of the end; null where none does.</summary>
    Task<IReadOnlyDictionary<int, (int? Start, int? End)>> RouteEndStationsAsync(IReadOnlyCollection<int> routeIds, CancellationToken cancellationToken = default);
    /// <summary>
    /// The same match kept per stop: for each stop, in the order given, the station it is — or null
    /// where it is none. For a caller that shows the calling pattern itself rather than the
    /// stations it adds up to.
    /// </summary>
    /// <param name="withoutNameMetres">How close a stop must be to count as a station whose name it does not share; default 250 m.</param>
    Task<IReadOnlyList<StationCandidate>> MatchEachStopAsync(IReadOnlyList<StopPoint> stops, CancellationToken cancellationToken = default, double? withoutNameMetres = null);

    /// <summary>
    /// Whether the route index is already built for the data as it stands, answered without
    /// building it. Lets a caller offer to wait knowingly rather than stall mid-request.
    /// </summary>
    Task<bool> IsRouteIndexWarmAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Builds the route index unless it is already in hand. Same build the first match would
    /// have triggered, only deliberate and watchable — see <see cref="IMatcherWarmupQueue"/>.
    /// </summary>
    Task WarmRouteIndexAsync(IProgress<MatcherWarmupProgress> progress = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// The one primitive behind backfill, import suggestions and dating, called in either direction:
/// which trips explain being at this station, and which stations does this trip explain?
/// </summary>
/// <remarks>
/// This service <b>only ever proposes</b>. It holds no reference to <see cref="IStationVisitService"/>
/// and writes nothing: marking a station stays an explicit user action, and inference may not
/// shortcut that. Both directions are computed on demand and never stored — a candidate is an
/// opinion about current data, and stale opinions are worse than none.
/// </remarks>
public class StationTripMatcher(OVDBDatabaseContext dbContext, IMatcherIndexCache indexCache) : IStationTripMatcher
{
    /// <summary>
    /// Measured: in a 400-station sample, 93.5% of stations have no other active station within
    /// 300 m, so a hit is usually unambiguous. Revisit if tram or metro stops are ever imported —
    /// that assumption is doing the work here, not the geometry.
    /// </summary>
    private const double ProximityMetres = 300.0;

    /// <summary>Coarse enough to halve the index, fine enough to be noise against 300 m.</summary>
    private const double SimplifyMetres = 50.0;

    /// <summary>
    /// How far an upstream stop may sit from the OVDB station it means. Tighter than the proximity
    /// threshold because this is identity matching, not "did we pass nearby".
    /// </summary>
    private const double StopMatchMetres = 250.0;

    /// <summary>
    /// The wider radius allowed when the names also agree. Large interchanges are a kilometre end
    /// to end and the two sources rarely pick the same point on them.
    /// </summary>
    private const double StopNameMatchMetres = 1000.0;

    private const double MetresPerDegreeLatitude = 111_320.0;

    public async Task<IReadOnlyList<TripCandidate>> FindTripsForStationAsync(int userId, int stationId, CancellationToken cancellationToken = default) =>
        (await FindStationTripsAsync(userId, stationId, cancellationToken)).Offered;

    public async Task<IReadOnlyDictionary<int, double>> FindRoutesNearAsync(double lattitude, double longitude, double radiusMetres, CancellationToken cancellationToken = default)
    {
        var index = await GetRouteIndexAsync(cancellationToken);
        var nearest = new Dictionary<int, double>();
        foreach (var segment in index.Segments.Query(BoxAround(lattitude, longitude, radiusMetres)))
        {
            var distance = DistanceToSegmentMetres(lattitude, longitude, segment);
            if (distance <= radiusMetres && (!nearest.TryGetValue(segment.RouteId, out var best) || distance < best))
            {
                nearest[segment.RouteId] = distance;
            }
        }
        return nearest;
    }

    public async Task<IReadOnlyDictionary<int, (int? Start, int? End)>> RouteEndStationsAsync(IReadOnlyCollection<int> routeIds, CancellationToken cancellationToken = default)
    {
        var routes = await GetRouteIndexAsync(cancellationToken);
        var stations = await GetStationIndexAsync(cancellationToken);

        int? Nearest(double lattitude, double longitude)
        {
            int? best = null;
            var bestDistance = ProximityMetres;
            foreach (var station in stations.Stations.Query(BoxAround(lattitude, longitude, ProximityMetres)))
            {
                var distance = DistanceMetres(lattitude, longitude, station.Lattitude, station.Longitude);
                if (distance <= bestDistance)
                {
                    best = station.StationId;
                    bestDistance = distance;
                }
            }
            return best;
        }

        var ends = new Dictionary<int, (int? Start, int? End)>();
        foreach (var routeId in routeIds.Distinct())
        {
            if (routes.Endpoints.TryGetValue(routeId, out var line))
            {
                ends[routeId] = (Nearest(line.Y1, line.X1), Nearest(line.Y2, line.X2));
            }
        }
        return ends;
    }

    public async Task<StationTrips> FindStationTripsAsync(int userId, int stationId, CancellationToken cancellationToken = default)
    {
        var station = await dbContext.Stations.AsNoTracking()
            .Where(s => s.Id == stationId)
            .Select(s => new { s.Id, s.Name, s.Lattitude, s.Longitude })
            .SingleOrDefaultAsync(cancellationToken);
        if (station == null)
        {
            return NoTrips;
        }

        var index = await GetRouteIndexAsync(cancellationToken);

        // Nearest approach per route, not per segment: a line that runs alongside a station for a
        // while would otherwise be reported many times over.
        var nearest = new Dictionary<int, double>();
        foreach (var segment in index.Segments.Query(BoxAround(station.Lattitude, station.Longitude, ProximityMetres)))
        {
            var distance = DistanceToSegmentMetres(station.Lattitude, station.Longitude, segment);
            if (distance > ProximityMetres)
            {
                continue;
            }
            if (!nearest.TryGetValue(segment.RouteId, out var best) || distance < best)
            {
                nearest[segment.RouteId] = distance;
            }
        }

        if (nearest.Count == 0)
        {
            return NoTrips;
        }

        var routeIds = nearest.Keys.ToList();
        var trips = await dbContext.RouteInstances.AsNoTracking()
            .Where(ri => routeIds.Contains(ri.RouteId))
            // Scoping happens here rather than in the index: a route the user does not own simply
            // produces no trips.
            .Where(ri => ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            // Not filtered to trains here: that choice is made below, once it is known whether any
            // train reaches this station at all.
            .Where(ri => ri.Route.RouteType != null)
            .Select(ri => new
            {
                ri.RouteInstanceId,
                ri.RouteId,
                ri.Date,
                ri.StartTime,
                ri.EndTime,
                ri.Route.Name,
                ri.Route.From,
                ri.Route.To,
                RouteTypeName = ri.Route.RouteType.Name,
                RouteTypeNameNL = ri.Route.RouteType.NameNL,
                RouteTypeColour = ri.Route.RouteType.Colour,
                IsTrain = ri.Route.RouteType.IsTrain
            })
            .ToListAsync(cancellationToken);

        var candidates = trips.Select(t => new TripCandidate(
            t.RouteInstanceId,
            t.RouteId,
            t.Name,
            t.From,
            t.To,
            t.Date,
            EvidenceFor(index, t.RouteId, station.Name, t.From, t.To, station.Lattitude, station.Longitude),
            nearest[t.RouteId],
            t.StartTime,
            t.EndTime,
            t.RouteTypeName,
            t.RouteTypeNameNL,
            t.RouteTypeColour,
            t.IsTrain));

        // Trains where any train reaches this station, everything else only where none does. The
        // filter exists because a station is a railway station and a bus passing it explains
        // nothing — but with no train in range at all, a tram sharing the alignment is the only
        // thing on offer, and offering nothing is worse than offering it labelled for what it is.
        // The rest are returned rather than dropped: the rule is right nearly always and wrong
        // occasionally — a replacement bus, a station only ever reached by metro — and the caller
        // that can ask for a second opinion needs something to show.
        var all = candidates.ToList();
        var trains = all.Where(c => c.IsTrain).ToList();

        return trains.Count > 0
            ? new StationTrips(Ordered(trains), Ordered(all.Where(c => !c.IsTrain)))
            : new StationTrips(Ordered(all), []);
    }

    /// <summary>
    /// Oldest first: the question this answers is "which trip first brought me here", and the
    /// backfill reads down this order to find what to pre-select. Strictly chronological — date,
    /// then time within the day; grade is the caller's business, not the order's. A
    /// trip with no time sorts first among that day's trips: it could have been any hour, so nothing
    /// shows it to be later than one that names a time. Evidence decides emphasis, never order.
    /// </summary>
    private static List<TripCandidate> Ordered(IEnumerable<TripCandidate> candidates) =>
        candidates
            .OrderBy(c => c.Date)
            .ThenBy(c => c.StartTime ?? DateTime.MinValue)
            .ThenByDescending(c => c.Evidence)
            .ToList();

    private static readonly StationTrips NoTrips = new([], []);

    public async Task<IReadOnlyList<StationCandidate>> FindStationsForTripAsync(int userId, int routeInstanceId, CancellationToken cancellationToken = default)
    {
        var routeId = await dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ri.RouteInstanceId == routeInstanceId)
            .Where(ri => ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Select(ri => (int?)ri.RouteId)
            .SingleOrDefaultAsync(cancellationToken);
        return routeId is { } id ? await FindStationsForRouteAsync(userId, id, cancellationToken) : [];
    }

    public async Task<IReadOnlyList<StationCandidate>> FindStationsForRouteAsync(int userId, int routeId, CancellationToken cancellationToken = default)
    {
        var trip = await dbContext.Routes.AsNoTracking()
            .Where(r => r.RouteId == routeId)
            .Where(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Select(r => new { r.RouteId, r.From, r.To, r.LineString })
            .SingleOrDefaultAsync(cancellationToken);
        if (trip?.LineString == null)
        {
            return [];
        }

        var index = await GetStationIndexAsync(cancellationToken);
        var line = Simplify(trip.LineString);
        var coordinates = line.Coordinates;

        var nearest = new Dictionary<int, double>();
        for (var i = 0; i + 1 < coordinates.Length; i++)
        {
            var segment = new RouteSegment(trip.RouteId, coordinates[i].X, coordinates[i].Y, coordinates[i + 1].X, coordinates[i + 1].Y);
            foreach (var candidate in index.Stations.Query(BoxAroundSegment(segment, ProximityMetres)))
            {
                var distance = DistanceToSegmentMetres(candidate.Lattitude, candidate.Longitude, segment);
                if (distance > ProximityMetres)
                {
                    continue;
                }
                if (!nearest.TryGetValue(candidate.StationId, out var best) || distance < best)
                {
                    nearest[candidate.StationId] = distance;
                }
            }
        }

        if (nearest.Count == 0)
        {
            return [];
        }

        var stationIds = nearest.Keys.ToList();
        var stations = await dbContext.Stations.AsNoTracking()
            .Where(s => stationIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name, s.Lattitude, s.Longitude })
            .ToListAsync(cancellationToken);

        // Taken from the geometry in hand rather than from the route index: this is the same
        // simplified line that index would have recorded the ends of, so asking for it would mean
        // building every other route's geometry to learn what is already on this stack.
        var endpoints = coordinates.Length < 2
            ? default((double X1, double Y1, double X2, double Y2))
            : (coordinates[0].X, coordinates[0].Y, coordinates[^1].X, coordinates[^1].Y);
        var results = stations.Select(s => new StationCandidate(
            s.Id,
            s.Name,
            EvidenceFrom(endpoints, s.Name, trip.From, trip.To, s.Lattitude, s.Longitude),
            nearest[s.Id]));

        // Strongest first here: the import list is read top-down and the weak tier is the long one.
        return results.OrderByDescending(r => r.Evidence).ThenBy(r => r.DistanceMetres).ToList();
    }

    /// <summary>
    /// Turns an operator's calling pattern into OVDB stations. Unlike the two geometric directions,
    /// this says the train <em>stopped</em>, which is the difference between a suggestion worth
    /// making and one that is merely nearby.
    /// </summary>
    /// <remarks>
    /// Matching is by position rather than name: Träwelling, OSM and OVDB disagree about names
    /// constantly ("Utrecht Centraal" / "Utrecht CS" / "Utrecht Centraal Station"), while the
    /// coordinates agree to within a platform's length. A name match widens the radius rather than
    /// replacing it, for the big stations where the two sources pick different reference points.
    /// </remarks>
    public async Task<IReadOnlyList<StationCandidate>> MatchStopsAsync(IEnumerable<StopPoint> stops, CancellationToken cancellationToken = default)
    {
        var matched = new Dictionary<int, StationCandidate>();
        // Stops arrive in the order the relation lists them, which is the order they are ridden in.
        // Keeping it means the suggestion list reads like the journey instead of like an index.
        var order = new List<int>();

        foreach (var station in await MatchEachStopAsync(stops.ToList(), cancellationToken))
        {
            if (station == null)
            {
                continue;
            }
            if (!matched.TryGetValue(station.StationId, out var existing))
            {
                matched[station.StationId] = station;
                order.Add(station.StationId);
            }
            else if (station.DistanceMetres < existing.DistanceMetres)
            {
                matched[station.StationId] = station;
            }
        }

        return order.Select(id => matched[id]).ToList();
    }

    public async Task<IReadOnlyList<StationCandidate>> MatchEachStopAsync(IReadOnlyList<StopPoint> stops, CancellationToken cancellationToken = default, double? withoutNameMetres = null)
    {
        var tight = withoutNameMetres ?? StopMatchMetres;
        // Only the station index: a calling pattern says nothing about route geometry, so building
        // it here would be hundreds of megabytes read to answer a question about points.
        var index = await GetStationIndexAsync(cancellationToken);

        // Geometry first, names afterwards. The name rule needs the database and a calling pattern
        // runs to dozens of stops, so this is one query where it used to be one per stop.
        var picks = new (int StationId, double Distance)?[stops.Count];
        for (var i = 0; i < stops.Count; i++)
        {
            var stop = stops[i];
            StationPoint? best = null;
            var bestDistance = double.MaxValue;

            foreach (var station in index.Stations.Query(BoxAround(stop.Lattitude, stop.Longitude, StopNameMatchMetres)))
            {
                var distance = DistanceMetres(stop.Lattitude, stop.Longitude, station.Lattitude, station.Longitude);
                if (distance > StopNameMatchMetres || distance >= bestDistance)
                {
                    continue;
                }
                best = station;
                bestDistance = distance;
            }

            if (best != null)
            {
                picks[i] = (best.Value.StationId, bestDistance);
            }
        }

        var results = new StationCandidate[stops.Count];
        var pickedIds = picks.Where(p => p.HasValue).Select(p => p.Value.StationId).Distinct().ToList();
        if (pickedIds.Count == 0)
        {
            return results;
        }

        var names = await dbContext.Stations.AsNoTracking()
            .Where(s => pickedIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name })
            .ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);

        for (var i = 0; i < stops.Count; i++)
        {
            if (picks[i] is not { } pick || !names.TryGetValue(pick.StationId, out var name))
            {
                continue;
            }

            // Beyond the tight radius, only take it if the names agree.
            if (pick.Distance > tight && !NameMatches(name, stops[i].Name))
            {
                continue;
            }
            results[i] = new StationCandidate(pick.StationId, name, VisitEvidence.Stopover, pick.Distance);
        }

        // Stops one after another that come out as the same station are one call there: the stop
        // next door (a tram stop by the station, a platform listed twice) is not that station too.
        // The one with its name, else the nearest, keeps it. A loop that comes back later keeps both.
        for (var start = 0; start < results.Length;)
        {
            var end = start;
            while (results[start] != null && end + 1 < results.Length && results[end + 1]?.StationId == results[start].StationId)
            {
                end++;
            }
            if (end > start)
            {
                var keep = Enumerable.Range(start, end - start + 1)
                    .OrderBy(i => NameMatches(results[i].StationName, stops[i].Name) ? 0 : 1)
                    .ThenBy(i => results[i].DistanceMetres)
                    .First();
                for (var i = start; i <= end; i++)
                {
                    if (i != keep)
                    {
                        results[i] = null!;
                    }
                }
            }
            start = end + 1;
        }
        return results;
    }

    /// <summary>
    /// Count first, then the index: a cheap query is worth paying so a route imported a minute ago
    /// is never invisible because a cached index predates it.
    /// </summary>
    private async Task<RouteIndex> GetRouteIndexAsync(CancellationToken cancellationToken)
    {
        // Counted without a predicate on the geometry. "WHERE LineString IS NOT NULL" measured at
        // 1.16 s against 10 ms for a plain count — MariaDB reads the geometry blobs to evaluate it —
        // and it ran on every station in the backfill. The fingerprint only has to notice change, so
        // rows are as good a signal as rows-with-geometry.
        var fingerprint = await RouteFingerprintAsync(cancellationToken);
        return await indexCache.GetRoutesAsync(
            fingerprint, token => BuildRouteIndexAsync(fingerprint.Count, null, token), cancellationToken);
    }

    private async Task<IndexFingerprint> RouteFingerprintAsync(CancellationToken cancellationToken) =>
        new(await dbContext.Routes.CountAsync(cancellationToken),
            await dbContext.Routes.MaxAsync(r => (int?)r.RouteId, cancellationToken) ?? 0);

    public async Task<bool> IsRouteIndexWarmAsync(CancellationToken cancellationToken = default)
    {
        return indexCache.HasRoutes(await RouteFingerprintAsync(cancellationToken));
    }

    public async Task WarmRouteIndexAsync(IProgress<MatcherWarmupProgress> progress = null, CancellationToken cancellationToken = default)
    {
        var fingerprint = await RouteFingerprintAsync(cancellationToken);
        await indexCache.GetRoutesAsync(
            fingerprint, token => BuildRouteIndexAsync(fingerprint.Count, progress, token), cancellationToken);
    }

    /// <summary>The same, for stations — counted and cached apart from the routes.</summary>
    private async Task<StationIndex> GetStationIndexAsync(CancellationToken cancellationToken)
    {
        var active = dbContext.Stations.Where(s => !s.Hidden && !s.Special);
        var fingerprint = new IndexFingerprint(
            await active.CountAsync(cancellationToken),
            await active.MaxAsync(s => (int?)s.Id, cancellationToken) ?? 0);
        return await indexCache.GetStationsAsync(fingerprint, BuildStationIndexAsync, cancellationToken);
    }

    /// <param name="total">
    /// Rows expected, from the count the fingerprint was taken with. Only for reporting — the
    /// fingerprint itself is the rows actually seen, counted below.
    /// </param>
    private async Task<RouteIndex> BuildRouteIndexAsync(int total, IProgress<MatcherWarmupProgress> progress, CancellationToken cancellationToken)
    {
        var segments = new STRtree<RouteSegment>();
        var endpoints = new Dictionary<int, (double, double, double, double)>();

        // Streamed rather than loaded: whole geometry is 382 MB and simplified geometry is 65 MB, so
        // materialising the list first would spike peak memory by six times the steady state for no
        // reason. Each route is simplified and its original discarded as we go.
        // Unfiltered, so the row count here matches the one the cache checks against; routes with no
        // geometry are skipped in the loop instead, which costs nothing extra since the geometry is
        // being read either way.
        var routes = dbContext.Routes.AsNoTracking()
            .Select(r => new { r.RouteId, r.LineString })
            .AsAsyncEnumerable();

        // Counted as rows seen, not as usable routes: this has to match the count the cache checks
        // against, or a single degenerate geometry would make every read think the index is stale.
        var routeRowCount = 0;
        var maxRouteId = 0;

        await foreach (var route in routes.WithCancellation(cancellationToken))
        {
            routeRowCount++;
            maxRouteId = Math.Max(maxRouteId, route.RouteId);
            // Reported before the skip below, so a run of routes without geometry still moves the
            // bar rather than looking like a stall.
            progress?.Report(new MatcherWarmupProgress(routeRowCount, total));
            if (route.LineString == null)
            {
                continue;
            }
            var coordinates = Simplify(route.LineString).Coordinates;
            if (coordinates.Length < 2)
            {
                continue;
            }

            for (var i = 0; i + 1 < coordinates.Length; i++)
            {
                var a = coordinates[i];
                var b = coordinates[i + 1];
                var segment = new RouteSegment(route.RouteId, a.X, a.Y, b.X, b.Y);
                segments.Insert(EnvelopeOf(segment), segment);
            }

            var first = coordinates[0];
            var last = coordinates[^1];
            endpoints[route.RouteId] = (first.X, first.Y, last.X, last.Y);
        }
        segments.Build();
        progress?.Report(new MatcherWarmupProgress(routeRowCount, Math.Max(total, routeRowCount)));

        return new RouteIndex
        {
            Segments = segments,
            Endpoints = endpoints,
            Fingerprint = new IndexFingerprint(routeRowCount, maxRouteId)
        };
    }

    private async Task<StationIndex> BuildStationIndexAsync(CancellationToken cancellationToken)
    {
        var stations = new STRtree<StationPoint>();
        var stationRows = dbContext.Stations.AsNoTracking()
            .Where(s => !s.Hidden && !s.Special)
            .Select(s => new { s.Id, s.Lattitude, s.Longitude })
            .AsAsyncEnumerable();

        var stationRowCount = 0;
        var maxStationId = 0;
        await foreach (var station in stationRows.WithCancellation(cancellationToken))
        {
            stationRowCount++;
            maxStationId = Math.Max(maxStationId, station.Id);
            stations.Insert(
                new Envelope(station.Longitude, station.Longitude, station.Lattitude, station.Lattitude),
                new StationPoint(station.Id, station.Longitude, station.Lattitude));
        }
        stations.Build();

        return new StationIndex
        {
            Stations = stations,
            Fingerprint = new IndexFingerprint(stationRowCount, maxStationId)
        };
    }

    private static Geometry Simplify(Geometry line) =>
        DouglasPeuckerSimplifier.Simplify(line, SimplifyMetres / MetresPerDegreeLatitude);

    private VisitEvidence EvidenceFor(RouteIndex index, int routeId, string stationName, string from, string to, double lattitude, double longitude)
    {
        var endpoints = index.Endpoints.TryGetValue(routeId, out var ends) ? ends : default;
        return EvidenceFrom(endpoints, stationName, from, to, lattitude, longitude);
    }

    /// <summary>
    /// Endpoint by geometry or by name. Both are offered because they disagree usefully: measured on
    /// this data, names match 21% of the time and geometric endpoints 27%, and the union catches
    /// renamed stations as well as routes that were clipped short of the platform.
    /// </summary>
    private static VisitEvidence EvidenceFrom((double X1, double Y1, double X2, double Y2) endpoints, string stationName, string from, string to, double lattitude, double longitude)
    {
        if (NameMatches(stationName, from) || NameMatches(stationName, to))
        {
            return VisitEvidence.RouteEndpoint;
        }

        if (endpoints != default)
        {
            var start = DistanceMetres(lattitude, longitude, endpoints.Y1, endpoints.X1);
            var end = DistanceMetres(lattitude, longitude, endpoints.Y2, endpoints.X2);
            if (Math.Min(start, end) <= ProximityMetres)
            {
                return VisitEvidence.RouteEndpoint;
            }
        }

        return VisitEvidence.Proximity;
    }

    private static bool NameMatches(string stationName, string endpointName) =>
        !string.IsNullOrWhiteSpace(stationName)
        && !string.IsNullOrWhiteSpace(endpointName)
        && string.Equals(stationName.Trim(), endpointName.Trim(), StringComparison.OrdinalIgnoreCase);

    private static Envelope EnvelopeOf(RouteSegment segment) =>
        new(Math.Min(segment.X1, segment.X2), Math.Max(segment.X1, segment.X2),
            Math.Min(segment.Y1, segment.Y2), Math.Max(segment.Y1, segment.Y2));

    private static Envelope BoxAroundSegment(RouteSegment segment, double metres)
    {
        var envelope = EnvelopeOf(segment);
        var dLat = metres / MetresPerDegreeLatitude;
        var dLon = dLat / Math.Max(Math.Cos(envelope.Centre.Y * Math.PI / 180.0), 0.01);
        envelope.ExpandBy(dLon, dLat);
        return envelope;
    }

    private static Envelope BoxAround(double lattitude, double longitude, double metres)
    {
        var dLat = metres / MetresPerDegreeLatitude;
        var dLon = dLat / Math.Max(Math.Cos(lattitude * Math.PI / 180.0), 0.01);
        return new Envelope(longitude - dLon, longitude + dLon, lattitude - dLat, lattitude + dLat);
    }

    /// <summary>
    /// Equirectangular around the point of interest. Good to well under a metre at these distances
    /// and far cheaper than a geodesic, which matters when it runs once per candidate segment.
    /// </summary>
    private static double DistanceToSegmentMetres(double lattitude, double longitude, RouteSegment segment)
    {
        var scale = Math.Cos(lattitude * Math.PI / 180.0) * MetresPerDegreeLatitude;
        var ax = (segment.X1 - longitude) * scale;
        var ay = (segment.Y1 - lattitude) * MetresPerDegreeLatitude;
        var bx = (segment.X2 - longitude) * scale;
        var by = (segment.Y2 - lattitude) * MetresPerDegreeLatitude;

        var dx = bx - ax;
        var dy = by - ay;
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared <= double.Epsilon)
        {
            return Math.Sqrt(ax * ax + ay * ay);
        }

        // Projection of the origin onto the segment, clamped to its ends.
        var t = Math.Clamp(-(ax * dx + ay * dy) / lengthSquared, 0.0, 1.0);
        var cx = ax + t * dx;
        var cy = ay + t * dy;
        return Math.Sqrt(cx * cx + cy * cy);
    }

    private static double DistanceMetres(double lattitude, double longitude, double otherLattitude, double otherLongitude)
    {
        var scale = Math.Cos(lattitude * Math.PI / 180.0) * MetresPerDegreeLatitude;
        var dx = (otherLongitude - longitude) * scale;
        var dy = (otherLattitude - lattitude) * MetresPerDegreeLatitude;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
