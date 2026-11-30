#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using OV_DB.Services;
using OVDB_database.Database;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp;

/// <summary>Which trips to look at. Every field is optional; together they narrow (AND).</summary>
public sealed class TripFilter
{
    [Description("First day to include, YYYY-MM-DD.")]
    public string? From { get; set; }
    [Description("Last day to include, YYYY-MM-DD.")]
    public string? To { get; set; }
    [Description("Only these days, YYYY-MM-DD each (at most 366): e.g. the days of a multi-day walk or trip. Combines with from/to.")]
    public string[]? Dates { get; set; }
    [Description("Map ids (get_profile lists them). A filter, never a sum: a trip on two of these maps is still one trip.")]
    public int[]? Maps { get; set; }
    [Description("Route type ids (get_profile lists them), e.g. the user's 'Train' or 'Tram'.")]
    public int[]? RouteTypes { get; set; }
    [Description("Only trips whose route type counts as a train (is_train in get_profile): trains, rack and cable railways and the like, as the user set them.")]
    public bool? TrainOnly { get; set; }
    [Description("Operator ids (from resolve, kind 'operator').")]
    public int[]? Operators { get; set; }
    [Description("Leave out trips run by any of these operators (ids from resolve): e.g. joint services, or heritage lines that swamp a ranking.")]
    public int[]? ExcludeOperators { get; set; }
    [Description("Region ids (from resolve, kind 'region'): trips whose route lies at least partly in one of them. A country includes its provinces.")]
    public int[]? Regions { get; set; }
    [Description("'any' (default): in at least one of the regions. 'all': in every one of them — e.g. trips that crossed from Germany into Czechia.")]
    public string? RegionsMatch { get; set; }
    [Description("A region id (a country, or a region in one): trips whose route lies partly in it and partly in another country — the trips that crossed its country's border, from anywhere.")]
    public int? CrossesBorderOf { get; set; }
    [Description("Station ids (from resolve, kind 'station'), at most 20: trips whose route starts, ends or passes within 300 m of one of them. Each trip then says how it is tied to the station.")]
    public int[]? Stations { get; set; }
    [Description("'any' (default): reaching at least one of the stations. 'all': reaching every one — two stations give the trips between them (or through both).")]
    public string? StationsMatch { get; set; }
    [Description("Trips whose route passes within radius_m of a point: a viaduct, tunnel, bridge or border with no station nearby.")]
    public TripPointFilter? Near { get; set; }
    [Description("Leave out trips shorter than this many km (very short hops swamp 'slowest' rankings).")]
    public double? MinKm { get; set; }
    [Description("Route ids (from resolve, kind 'route').")]
    public int[]? Routes { get; set; }
    [Description("Exact line number, e.g. 'RE 19' or '22'.")]
    public string? LineNumber { get; set; }
    [Description("Trip properties (the user's own tags; get_profile lists the keys in use). All must match.")]
    public TripPropertyFilter[]? Properties { get; set; }
    [Description("'traewelling' for trips imported from Träwelling, 'manual' for the rest.")]
    public string? Source { get; set; }
    [Description(
        "Only trips missing all of these: 'operator' (no operator linked and none typed on the route — the '(no operator)' " +
        "group), 'times' (no duration: a departure or arrival time is missing — what trips_without_duration counts), " +
        "'route_type', 'line_number', 'country' (the route lies in no country), 'operator_link' (an operator is typed on the " +
        "route but not linked to one of OVDB's: such trips are missing from per-operator totals and operator filters). For " +
        "finding gaps to fill.")]
    public string[]? Lacks { get; set; }
}

public sealed class TripPointFilter
{
    [Description("Latitude, WGS 84.")]
    public double Lat { get; set; }
    [Description("Longitude, WGS 84.")]
    public double Lng { get; set; }
    [Description("How close the route must pass, in metres. Default 300, at most 5000.")]
    public double? RadiusM { get; set; }
}

public sealed class PlacePoint
{
    [Description("What the place is, to recognise it in the answer: \"Landwasser Viaduct\".")]
    public string? Name { get; set; }
    [Description("Latitude, WGS 84.")]
    public double Lat { get; set; }
    [Description("Longitude, WGS 84.")]
    public double Lng { get; set; }
    [Description("How close a route must pass, in metres. Default 300, at most 5000.")]
    public double? RadiusM { get; set; }
}

public sealed class PlacePassed
{
    public string Name { get; set; } = "";
    public double RadiusM { get; set; }
    /// <summary>The user's trips whose route passes within the radius.</summary>
    public int Trips { get; set; }
    public int? Routes { get; set; }
    public string? First { get; set; }
    public string? Last { get; set; }
    /// <summary>When no trip passes: how far the nearest of the user's routes is, in km (within 25 km).</summary>
    public double? NearestRouteKm { get; set; }
    /// <summary>When no trip passes: the nearest station, to check the coordinates against.</summary>
    public string? NearestStation { get; set; }
}

public sealed class TripPropertyFilter
{
    [Description("Property key, exactly as get_profile lists it.")]
    public string Key { get; set; } = "";
    [Description("Value to match (case-insensitive); 'true'/'false' for a yes/no property. Leave out to match any trip that has the key.")]
    public string? Value { get; set; }
    [Description("true: trips that do NOT have this property at all (e.g. the ones still missing a train type). Value is then ignored.")]
    public bool? Missing { get; set; }
}

/// <summary>One trip, as narrow as the questions need. No geometry: a route's line can be megabytes.</summary>
public sealed class TripRow
{
    public int TripId { get; init; }
    public int RouteId { get; init; }
    public DateTime Date { get; init; }
    public DateTime? Start { get; init; }
    public DateTime? End { get; init; }
    public DateTime? ScheduledStart { get; init; }
    public DateTime? ScheduledEnd { get; init; }
    public double? DurationHours { get; init; }
    public bool FromTraewelling { get; init; }
    public string RouteName { get; init; } = "";
    public string? RouteNameNL { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public string? LineNumber { get; init; }
    public string? OperatingCompany { get; init; }
    public int? RouteTypeId { get; init; }
    public string? RouteTypeName { get; init; }
    public string? RouteTypeNameNL { get; init; }
    /// <summary>The route's override distance when set and positive, else its calculated distance — the rule the stats pages use.</summary>
    public double DistanceKm { get; init; }

    public double? DepartureDelayMinutes => Start.HasValue && ScheduledStart.HasValue ? (Start.Value - ScheduledStart.Value).TotalMinutes : null;
    public double? ArrivalDelayMinutes => End.HasValue && ScheduledEnd.HasValue ? (End.Value - ScheduledEnd.Value).TotalMinutes : null;
}

/// <summary>How one trip is tied to one of the stations that were filtered on.</summary>
public sealed record TripStationMatch(int StationId, string StationName, string Evidence);

public sealed class TripSet
{
    public required List<TripRow> Trips { get; init; }
    /// <summary>The filter as it was applied, for the result to echo.</summary>
    public required Dictionary<string, object> Applied { get; init; }
    /// <summary>Per trip, the filtered stations it reaches. Only set when stations were filtered on.</summary>
    public Dictionary<int, List<TripStationMatch>>? StationMatches { get; init; }
    public List<string> Notes { get; } = [];
}

public sealed record TripGroupRow(string Key, int? Id, string? Detail, List<TripRow> Trips)
{
    /// <summary>For a country or region: the km of these trips inside it, rather than their whole length.</summary>
    public double? KmInside { get; set; }
    /// <summary>The same for hours: each trip's duration in the share its route has inside.</summary>
    public double? HoursInside { get; set; }
}

public sealed record TripGrouping(List<TripGroupRow> Groups, bool Overlap, string? OverlapNote)
{
    /// <summary>How km was counted, when it is the part inside each country or region.</summary>
    public string? KmNote { get; set; }
}

/// <summary>
/// The filter and grouping behind <c>query_trips</c>: one narrow SQL query for the filtered trips,
/// grouped in memory. A user has thousands of trips, not millions, and it keeps the grouping the
/// same on every database.
/// </summary>
/// <remarks>
/// Whose trips: route instances whose route is on one of the user's maps, each counted once. That
/// is the one ownership rule; a trip put on a further map directly (RouteInstanceMap) is the same
/// trip, so <c>maps</c> filters and never sums.
/// </remarks>
public class TripQueryService(OVDBDatabaseContext dbContext, IStationTripMatcher matcher, IMatcherWarmupQueue warmupQueue)
{
    public const int MaxStationsInFilter = 20;

    public static readonly string[] GroupKeys =
        ["year", "month", "day", "weekday", "hour", "route_type", "operator", "country", "region", "route", "line_number", "map", "station", "property:<key>"];

    public const int MaxDates = 366;
    public const double MaxNearMetres = 5000;

    public const string CountingRule =
        "Each trip once, also when it is on several maps. km per route (its override distance, else its calculated length). " +
        "Times are local clock times at the station.";

    /// <param name="onlyTripIds">Restrict to these trips (still only the user's own). Not part of the filter a model sends.</param>
    public async Task<TripSet> LoadAsync(int userId, TripFilter? filter, CancellationToken cancellationToken, IReadOnlyCollection<int>? onlyTripIds = null)
    {
        filter ??= new TripFilter();
        var applied = new Dictionary<string, object>();

        var query = dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId));
        if (onlyTripIds != null)
        {
            query = query.Where(ri => onlyTripIds.Contains(ri.RouteInstanceId));
        }

        if (ParseDay(filter.From, "from") is { } from)
        {
            query = query.Where(ri => ri.Date >= from);
            applied["from"] = McpLookups.Day(from);
        }
        if (ParseDay(filter.To, "to") is { } to)
        {
            var end = to.AddDays(1);
            query = query.Where(ri => ri.Date < end);
            applied["to"] = McpLookups.Day(to);
        }

        HashSet<DateTime>? days = null;
        if (filter.Dates is { Length: > 0 } dates)
        {
            if (dates.Length > MaxDates)
            {
                throw new McpException($"At most {MaxDates} dates in one filter; got {dates.Length}.");
            }
            days = dates.Select(d => ParseDay(d, "dates")!.Value).ToHashSet();
            var firstDay = days.Min();
            var afterLast = days.Max().AddDays(1);
            query = query.Where(ri => ri.Date >= firstDay && ri.Date < afterLast);
            applied["dates"] = days.Order().Select(McpLookups.Day).ToList();
        }

        if (filter.Maps is { Length: > 0 } maps)
        {
            var mine = await dbContext.Maps.AsNoTracking()
                .Where(m => m.UserId == userId && maps.Contains(m.MapId))
                .Select(m => new { m.MapId, m.Name })
                .ToListAsync(cancellationToken);
            var unknown = maps.Except(mine.Select(m => m.MapId)).ToList();
            if (unknown.Count > 0)
            {
                throw new McpException($"Not one of this user's maps: {string.Join(", ", unknown)}. get_profile lists the maps with their ids.");
            }
            query = query.Where(ri => ri.Route.RouteMaps.Any(rm => maps.Contains(rm.MapId))
                || ri.RouteInstanceMaps.Any(im => maps.Contains(im.MapId)));
            applied["maps"] = mine.Select(m => m.Name).ToList();
        }
        if (filter.RouteTypes is { Length: > 0 } types)
        {
            query = query.Where(ri => ri.Route.RouteTypeId != null && types.Contains(ri.Route.RouteTypeId.Value));
            applied["route_types"] = types;
        }
        if (filter.TrainOnly == true)
        {
            query = query.Where(ri => ri.Route.RouteType != null && ri.Route.RouteType.IsTrain);
            applied["train_only"] = true;
        }
        if (filter.Operators is { Length: > 0 } operators)
        {
            query = query.Where(ri => ri.Route.Operators.Any(o => operators.Contains(o.Id)));
            applied["operators"] = operators;
        }
        if (filter.ExcludeOperators is { Length: > 0 } excluded)
        {
            query = query.Where(ri => !ri.Route.Operators.Any(o => excluded.Contains(o.Id)));
            applied["exclude_operators"] = excluded;
        }
        if (filter.Regions is { Length: > 0 } regions)
        {
            // A route carries every level it crosses (country, province, sub-region), so a country's
            // id already covers its provinces.
            query = query.Where(ri => ri.Route.Regions.Any(r => regions.Contains(r.Id)));
            applied["regions"] = regions;
            if (Match(filter.RegionsMatch, "regions_match") == "all" && regions.Distinct().Count() > 1)
            {
                // A route carries every level it crosses, so "in all of them" is a subset test on its regions.
                // One EXISTS per region: a local list in All() does not translate on every database.
                foreach (var id in regions.Distinct())
                {
                    query = query.Where(ri => ri.Route.Regions.Any(r => r.Id == id));
                }
                applied["regions_match"] = "all";
            }
        }
        if (filter.Routes is { Length: > 0 } routes)
        {
            query = query.Where(ri => routes.Contains(ri.RouteId));
            applied["routes"] = routes;
        }
        if (!string.IsNullOrWhiteSpace(filter.LineNumber))
        {
            query = query.Where(NameMatch.Is<OVDB_database.Models.RouteInstance>(ri => ri.Route.LineNumber, filter.LineNumber));
            applied["line_number"] = filter.LineNumber.Trim();
        }
        foreach (var property in filter.Properties ?? [])
        {
            if (string.IsNullOrWhiteSpace(property.Key))
            {
                throw new McpException("A property filter needs a key. get_profile lists the property keys in use.");
            }
            var key = property.Key;
            if (property.Missing == true)
            {
                query = query.Where(ri => !ri.RouteInstanceProperties.Any(p => p.Key == key));
            }
            else if (property.Value == null)
            {
                query = query.Where(ri => ri.RouteInstanceProperties.Any(p => p.Key == key));
            }
            else if (bool.TryParse(property.Value, out var flag))
            {
                var text = property.Value.Trim().ToLowerInvariant();
                query = query.Where(ri => ri.RouteInstanceProperties.Any(p => p.Key == key
                    && (p.Bool == flag || (p.Value != null && p.Value.ToLower() == text))));
            }
            else
            {
                var text = property.Value.Trim().ToLowerInvariant();
                query = query.Where(ri => ri.RouteInstanceProperties.Any(p => p.Key == key && p.Value != null && p.Value.ToLower() == text));
            }
        }
        if (filter.Properties is { Length: > 0 })
        {
            applied["properties"] = filter.Properties.Select(p => p.Missing == true ? $"{p.Key} not set" : p.Value == null ? p.Key : $"{p.Key}={p.Value}").ToList();
        }
        switch (filter.Source?.Trim().ToLowerInvariant())
        {
            case null or "":
                break;
            case "traewelling":
                query = query.Where(ri => ri.TrawellingStatusId != null || ri.TrawellingStatusUuid != null);
                applied["source"] = "traewelling";
                break;
            case "manual":
                query = query.Where(ri => ri.TrawellingStatusId == null && ri.TrawellingStatusUuid == null);
                applied["source"] = "manual";
                break;
            default:
                throw new McpException("source must be 'traewelling' or 'manual'.");
        }
        if (filter.Lacks is { Length: > 0 } lacks)
        {
            var missing = lacks.Select(l => (l ?? "").Trim().ToLowerInvariant()).Where(l => l.Length > 0).Distinct().ToList();
            foreach (var what in missing)
            {
                query = what switch
                {
                    // As the operator grouping decides it: no operator linked, and no name typed on the route.
                    "operator" => query.Where(ri => !ri.Route.Operators.Any() && (ri.Route.OperatingCompany == null || ri.Route.OperatingCompany.Trim() == "")),
                    "times" => query.Where(ri => ri.DurationHours == null || ri.DurationHours <= 0),
                    "route_type" => query.Where(ri => ri.Route.RouteTypeId == null),
                    "line_number" => query.Where(ri => ri.Route.LineNumber == null || ri.Route.LineNumber.Trim() == ""),
                    "country" => query.Where(ri => !ri.Route.Regions.Any(r => r.ParentRegionId == null)),
                    "operator_link" => query.Where(ri => !ri.Route.Operators.Any() && ri.Route.OperatingCompany != null && ri.Route.OperatingCompany.Trim() != ""),
                    _ => throw new McpException($"lacks takes 'operator', 'operator_link', 'times', 'route_type', 'line_number' or 'country'; got '{what}'.")
                };
            }
            applied["lacks"] = missing;
        }

        var trips = await query
            .Select(ri => new TripRow
            {
                TripId = ri.RouteInstanceId,
                RouteId = ri.RouteId,
                Date = ri.Date,
                Start = ri.StartTime,
                End = ri.EndTime,
                ScheduledStart = ri.ScheduledStartTime,
                ScheduledEnd = ri.ScheduledEndTime,
                DurationHours = ri.DurationHours,
                FromTraewelling = ri.TrawellingStatusId != null || ri.TrawellingStatusUuid != null,
                RouteName = ri.Route.Name,
                RouteNameNL = ri.Route.NameNL,
                From = ri.Route.From,
                To = ri.Route.To,
                LineNumber = ri.Route.LineNumber,
                OperatingCompany = ri.Route.OperatingCompany,
                RouteTypeId = ri.Route.RouteTypeId,
                RouteTypeName = ri.Route.RouteType!.Name,
                RouteTypeNameNL = ri.Route.RouteType.NameNL,
                DistanceKm = ri.Route.OverrideDistance != null && ri.Route.OverrideDistance > 0
                    ? ri.Route.OverrideDistance.Value
                    : ri.Route.CalculatedDistance
            })
            .ToListAsync(cancellationToken);

        Dictionary<int, List<TripStationMatch>>? stationMatches = null;
        var notes = new List<string>();
        if (days != null)
        {
            trips = trips.Where(t => days.Contains(t.Date.Date)).ToList();
        }
        if (filter.CrossesBorderOf is { } borderOf)
        {
            var hierarchy = await dbContext.Regions.AsNoTracking().Select(r => new { r.Id, r.ParentRegionId }).ToDictionaryAsync(r => r.Id, r => r.ParentRegionId, cancellationToken);
            if (!hierarchy.ContainsKey(borderOf))
            {
                throw new McpException($"Unknown region id {borderOf}. Use resolve with kind 'region' to find it.");
            }
            int CountryOf(int id)
            {
                for (var guard = 0; hierarchy.TryGetValue(id, out var parent) && parent is { } up && guard < 10; guard++)
                {
                    id = up;
                }
                return id;
            }
            var country = CountryOf(borderOf);
            var byRoute = await RouteRegionsAsync(userId, cancellationToken);
            trips = trips.Where(t =>
            {
                var routeRegions = byRoute[t.RouteId].ToList();
                return routeRegions.Contains(borderOf)
                    && routeRegions.Any(id => hierarchy.TryGetValue(id, out var parent) && parent == null && id != country);
            }).ToList();
            applied["crosses_border_of"] = borderOf;
        }
        if (filter.MinKm is { } minKm)
        {
            trips = trips.Where(t => t.DistanceKm >= minKm).ToList();
            applied["min_km"] = minKm;
        }
        if (filter.Near is { } near)
        {
            var radius = near.RadiusM ?? 300;
            if (radius <= 0 || radius > MaxNearMetres)
            {
                throw new McpException($"near.radius_m must be between 1 and {MaxNearMetres:0}.");
            }
            if (near.Lat is < -90 or > 90 || near.Lng is < -180 or > 180)
            {
                throw new McpException("near needs lat between -90 and 90 and lng between -180 and 180.");
            }
            await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
            var passing = await matcher.FindRoutesNearAsync(near.Lat, near.Lng, radius, cancellationToken);
            trips = trips.Where(t => passing.ContainsKey(t.RouteId)).ToList();
            applied["near"] = $"{near.Lat.ToString("0.#####", CultureInfo.InvariantCulture)}, {near.Lng.ToString("0.#####", CultureInfo.InvariantCulture)} within {radius:0} m";
            notes.Add("near: the route's line passes within the radius (from geometry simplified to about 50 m); that the user rode that part of the route is assumed, not recorded.");
        }
        if (filter.Stations is { Length: > 0 } stations)
        {
            (stationMatches, var withheld) = await MatchStationsAsync(userId, stations, cancellationToken);
            var allOf = Match(filter.StationsMatch, "stations_match") == "all";
            var needed = stations.Distinct().Count();
            trips = trips.Where(t => stationMatches.TryGetValue(t.TripId, out var reached)
                && (!allOf || reached.Select(r => r.StationId).Distinct().Count() == needed)).ToList();
            applied["stations"] = stations;
            if (allOf)
            {
                applied["stations_match"] = "all";
            }
            notes.Add("stations filter: " + StationEvidence.Explanation);
            if (withheld > 0)
            {
                notes.Add($"{withheld} non-train trips also pass within 300 m of these stations and are left out: a station is a railway station, and a train reaches it.");
            }
        }

        var set = new TripSet { Trips = trips, Applied = applied, StationMatches = stationMatches };
        set.Notes.AddRange(notes);
        return set;
    }

    public const int MaxPlaces = 50;

    /// <summary>
    /// For each place, the user's trips whose route passes within its radius. Where none does, how
    /// far the nearest of the user's routes is, so a place given a little off the line is told apart
    /// from one the user never came near.
    /// </summary>
    public async Task<List<PlacePassed>> PlacesPassedAsync(int userId, IReadOnlyList<PlacePoint> places, CancellationToken cancellationToken)
    {
        if (places.Count == 0 || places.Count > MaxPlaces)
        {
            throw new McpException($"Give between 1 and {MaxPlaces} places.");
        }
        foreach (var place in places)
        {
            if (place.Lat is < -90 or > 90 || place.Lng is < -180 or > 180)
            {
                throw new McpException($"'{place.Name}' needs lat between -90 and 90 and lng between -180 and 180.");
            }
            if (place.RadiusM is <= 0 or > MaxNearMetres)
            {
                throw new McpException($"radius_m must be between 1 and {MaxNearMetres:0}.");
            }
        }
        await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
        var all = (await LoadAsync(userId, null, cancellationToken)).Trips;
        var byRoute = all.ToLookup(t => t.RouteId);

        var result = new List<PlacePassed>();
        foreach (var place in places)
        {
            var radius = place.RadiusM ?? 300;
            var passing = await matcher.FindRoutesNearAsync(place.Lat, place.Lng, radius, cancellationToken);
            var trips = passing.Keys.SelectMany(id => byRoute[id]).OrderBy(t => t.Date).ThenBy(t => t.Start ?? t.Date).ToList();
            var item = new PlacePassed
            {
                Name = string.IsNullOrWhiteSpace(place.Name) ? $"{place.Lat:0.#####}, {place.Lng:0.#####}" : place.Name.Trim(),
                RadiusM = radius,
                Trips = trips.Count,
                First = trips.Count > 0 ? Describe(trips[0]) : null,
                Last = trips.Count > 1 ? Describe(trips[^1]) : null,
                Routes = trips.Count > 0 ? trips.Select(t => t.RouteId).Distinct().Count() : null
            };
            if (trips.Count == 0)
            {
                // How close the user's own routes come: within a few hundred metres usually means
                // the point is slightly off the line rather than never visited.
                var wide = await matcher.FindRoutesNearAsync(place.Lat, place.Lng, 25_000, cancellationToken);
                var nearest = wide.Where(pair => byRoute[pair.Key].Any()).OrderBy(pair => pair.Value).FirstOrDefault();
                item.NearestRouteKm = nearest.Key == 0 ? null : Math.Round(nearest.Value / 1000.0, 2);
                var box = 0.25;
                var stations = await dbContext.Stations.AsNoTracking()
                    .Where(st => !st.Hidden && st.Lattitude > place.Lat - box && st.Lattitude < place.Lat + box && st.Longitude > place.Lng - box * 1.6 && st.Longitude < place.Lng + box * 1.6)
                    .Select(st => new { st.Name, st.Lattitude, st.Longitude })
                    .ToListAsync(cancellationToken);
                var station = stations
                    .Select(st => (st.Name, Km: Kilometres(place.Lat, place.Lng, st.Lattitude, st.Longitude)))
                    .OrderBy(st => st.Km)
                    .FirstOrDefault();
                item.NearestStation = station.Name == null ? null : $"{station.Name} ({station.Km:0.0} km)";
            }
            result.Add(item);
        }
        return result;
    }

    private static string Describe(TripRow trip) =>
        $"{McpLookups.Day(trip.Date)}: {trip.RouteName} (trip {trip.TripId})";

    internal static double Kilometres(double lat1, double lng1, double lat2, double lng2)
    {
        double Radians(double degrees) => degrees * Math.PI / 180.0;
        var a = Math.Pow(Math.Sin(Radians(lat2 - lat1) / 2), 2)
            + Math.Cos(Radians(lat1)) * Math.Cos(Radians(lat2)) * Math.Pow(Math.Sin(Radians(lng2 - lng1) / 2), 2);
        return 2 * 6371.0 * Math.Asin(Math.Sqrt(a));
    }

    private static string Match(string? value, string field) => (value?.Trim().ToLowerInvariant()) switch
    {
        null or "" or "any" => "any",
        "all" => "all",
        _ => throw new McpException($"{field} must be 'any' or 'all'.")
    };

    /// <summary>
    /// Which of the user's trips reach which of the given stations, and how. Through the matcher's
    /// in-memory index, not SQL — the same answer the app's own station pages give.
    /// </summary>
    public async Task<(Dictionary<int, List<TripStationMatch>> Matches, int WithheldNonTrain)> MatchStationsAsync(
        int userId, IReadOnlyCollection<int> stationIds, CancellationToken cancellationToken)
    {
        if (stationIds.Count > MaxStationsInFilter)
        {
            throw new McpException($"At most {MaxStationsInFilter} stations in one filter; got {stationIds.Count}.");
        }
        var ids = stationIds.Distinct().ToList();
        var names = await dbContext.Stations.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Name })
            .ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);
        var unknown = ids.Where(id => !names.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
        {
            throw new McpException($"Unknown station id(s): {string.Join(", ", unknown)}. Use resolve with kind 'station' to find the id.");
        }
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && ids.Contains(v.StationId))
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);

        var matches = new Dictionary<int, List<TripStationMatch>>();
        var withheld = new HashSet<int>();
        foreach (var stationId in ids)
        {
            var found = await matcher.FindStationTripsAsync(userId, stationId, cancellationToken);
            foreach (var candidate in found.Offered)
            {
                if (!matches.TryGetValue(candidate.RouteInstanceId, out var list))
                {
                    matches[candidate.RouteInstanceId] = list = [];
                }
                list.Add(new TripStationMatch(stationId, names[stationId], StationEvidence.For(candidate, visits.GetValueOrDefault(stationId))));
            }
            withheld.UnionWith(found.Withheld.Select(c => c.RouteInstanceId));
        }
        withheld.ExceptWith(matches.Keys);
        return (matches, withheld.Count);
    }

    /// <summary>
    /// Splits trips into groups. A trip can land in several groups where the grouping allows it — a
    /// route lies in every country it crosses, and can have two operators — and then the groups do
    /// not add up to the total; the result says so rather than quietly splitting the distance.
    /// </summary>
    public async Task<TripGrouping> GroupAsync(int userId, IReadOnlyList<TripRow> trips, string groupBy, bool dutch, RegionIndex regions, CancellationToken cancellationToken)
    {
        // Two keys at once, "property:Voertuig nummer+property:Voertuig type": one group per pair.
        var parts = groupBy.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 2)
        {
            throw new McpException("group_by takes at most two keys joined by '+', e.g. 'operator+year'.");
        }
        if (parts.Length == 2)
        {
            var (firstPart, secondPart) = (Normalise(parts[0]), Normalise(parts[1]));
            var (first, firstNote) = await KeysForAsync(userId, trips, firstPart, dutch, regions, cancellationToken);
            var (second, secondNote) = await KeysForAsync(userId, trips, secondPart, dutch, regions, cancellationToken);
            // A pair with a country or region in it keeps which one, for the km inside it.
            var areaOfKey = new Dictionary<string, int>();
            var paired = Collect(trips,
                t => first(t).SelectMany(a => second(t).Select(b =>
                {
                    var key = $"{a.Key} · {b.Key}";
                    if ((IsArea(firstPart) ? a.Id : IsArea(secondPart) ? b.Id : null) is { } area)
                    {
                        areaOfKey[key] = area;
                    }
                    return (key, (int?)null, (string?)null);
                })),
                string.Join(" ", new[] { firstNote, secondNote }.Where(n => n != null)) is { Length: > 0 } note ? note : null);
            if (IsArea(firstPart) || IsArea(secondPart))
            {
                await CountKmInsideAsync(paired, g => areaOfKey.TryGetValue(g.Key, out var area) ? area : null, cancellationToken);
            }
            return paired;
        }
        var (keysOf, overlapNote) = await KeysForAsync(userId, trips, groupBy, dutch, regions, cancellationToken);
        var grouping = Collect(trips, keysOf, overlapNote);
        if (IsArea(groupBy))
        {
            await CountKmInsideAsync(grouping, g => g.Id, cancellationToken);
        }
        return grouping;
    }

    private static bool IsArea(string groupBy) => groupBy is "country" or "region";

    /// <summary>
    /// Km per country or region as the part of each route inside it (<c>RouteRegionShares</c>,
    /// measured when the route's regions were assigned), so a cross-border trip's km is split
    /// rather than counted whole in every country. A route not measured yet counts whole, and the
    /// note says how many.
    /// </summary>
    private async Task CountKmInsideAsync(TripGrouping grouping, Func<TripGroupRow, int?> areaOf, CancellationToken cancellationToken)
    {
        var routeIds = grouping.Groups.SelectMany(g => g.Trips).Select(t => t.RouteId).Distinct().ToList();
        var shares = (await dbContext.RouteRegionShares.AsNoTracking()
                .Where(s => routeIds.Contains(s.RouteId))
                .Select(s => new { s.RouteId, s.RegionId, s.Fraction })
                .ToListAsync(cancellationToken))
            .ToDictionary(s => (s.RouteId, s.RegionId), s => s.Fraction);
        var measured = shares.Keys.Select(k => k.RouteId).ToHashSet();
        var unmeasured = new HashSet<int>();
        foreach (var group in grouping.Groups)
        {
            if (areaOf(group) is not { } area)
            {
                continue;
            }
            double km = 0, hours = 0;
            foreach (var trip in group.Trips)
            {
                var fraction = 1.0;
                if (shares.TryGetValue((trip.RouteId, area), out var share))
                {
                    fraction = share;
                }
                else if (!measured.Contains(trip.RouteId))
                {
                    unmeasured.Add(trip.TripId);
                }
                km += trip.DistanceKm * fraction;
                // Time in proportion to distance: the train's speed is taken as even along the route.
                hours += (trip.DurationHours ?? 0) * fraction;
            }
            group.KmInside = km;
            group.HoursInside = hours;
        }
        grouping.KmNote = "km and hours per country or region are the part of each route inside it (hours in proportion to the km); a trip still counts once under every one it crosses." +
            (unmeasured.Count > 0 ? $" {unmeasured.Count} trip(s) are on routes not measured per region yet (OVDB is catching up in the background): their whole km and hours count in each." : "");
    }

    /// <summary>A grouping's name as the tools take it: a property key keeps its case, the rest is lower case.</summary>
    public static string Normalise(string groupBy) =>
        groupBy.StartsWith(PropertyGroupPrefix, StringComparison.OrdinalIgnoreCase)
            ? PropertyGroupPrefix + groupBy[PropertyGroupPrefix.Length..].Trim()
            : groupBy.Trim().ToLowerInvariant();

    private async Task<(Func<TripRow, IEnumerable<(string Key, int? Id, string? Detail)>> KeysOf, string? OverlapNote)> KeysForAsync(
        int userId, IReadOnlyList<TripRow> trips, string groupBy, bool dutch, RegionIndex regions, CancellationToken cancellationToken)
    {
        Func<TripRow, IEnumerable<(string Key, int? Id, string? Detail)>> keysOf;
        string? overlapNote = null;

        if (groupBy.StartsWith(PropertyGroupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var key = groupBy[PropertyGroupPrefix.Length..].Trim();
            if (key.Length == 0)
            {
                throw new McpException("group_by 'property:' needs a key, e.g. 'property:Materieel' (get_profile lists the keys).");
            }
            var values = await PropertyValuesAsync(userId, [key], cancellationToken);
            keysOf = t => values.TryGetValue(t.TripId, out var set) && set.TryGetValue(key, out var list) && list.Count > 0
                ? list.Distinct(StringComparer.OrdinalIgnoreCase).Select(v => (v, (int?)null, (string?)null))
                : [("(not set)", null, null)];
            overlapNote = "A trip with this property set more than once counts under each value.";
            return (keysOf, overlapNote);
        }

        switch (groupBy)
        {
            case "day":
                keysOf = t => [(McpLookups.Day(t.Date), null, t.Date.DayOfWeek.ToString())];
                break;
            case "map":
            {
                var (routeMaps, tripMaps, mapNames) = await MapsOfTripsAsync(userId, dutch, cancellationToken);
                keysOf = t => routeMaps[t.RouteId].Concat(tripMaps[t.TripId]).Distinct()
                    .Where(mapNames.ContainsKey)
                    .Select(id => (mapNames[id], (int?)id, (string?)null));
                overlapNote = "A trip on several maps counts in full under each of them.";
                break;
            }
            case "station":
            {
                await StationEvidence.EnsureIndexAsync(matcher, warmupQueue, userId, cancellationToken);
                var ends = await matcher.RouteEndStationsAsync(trips.Select(t => t.RouteId).Distinct().ToList(), cancellationToken);
                var ids = ends.Values.SelectMany(e => new[] { e.Start, e.End }).Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
                var names = await dbContext.Stations.AsNoTracking()
                    .Where(st => ids.Contains(st.Id))
                    .Select(st => new { st.Id, st.Name })
                    .ToDictionaryAsync(st => st.Id, st => st.Name, cancellationToken);
                keysOf = t =>
                {
                    var at = ends.TryGetValue(t.RouteId, out var e)
                        ? new[] { e.Start, e.End }.Where(id => id.HasValue && names.ContainsKey(id.Value)).Select(id => id!.Value).Distinct().ToList()
                        : [];
                    return at.Count == 0
                        ? [("(no station at either end)", null, null)]
                        : at.Select(id => (names[id], (int?)id, (string?)null));
                };
                overlapNote = "A trip counts at both ends of its route (a station within 300 m of where the route starts or ends), so each trip is in two groups.";
                break;
            }
            case "year":
                keysOf = t => [(t.Date.Year.ToString(CultureInfo.InvariantCulture), null, null)];
                break;
            case "month":
                keysOf = t => [(t.Date.ToString("yyyy-MM", CultureInfo.InvariantCulture), null, null)];
                break;
            case "weekday":
                keysOf = t => [(t.Date.DayOfWeek.ToString(), null, null)];
                break;
            case "hour":
                keysOf = t => [(t.Start is { } start ? start.Hour.ToString("00", CultureInfo.InvariantCulture) : NoStartTime, null, null)];
                break;
            case "route_type":
                keysOf = t => [(t.RouteTypeId == null ? "(no type)" : McpLookups.Pick(dutch, t.RouteTypeName, t.RouteTypeNameNL), t.RouteTypeId, null)];
                break;
            case "route":
                keysOf = t => [(McpLookups.Pick(dutch, t.RouteName, t.RouteNameNL), t.RouteId, RouteDetail(t))];
                break;
            case "line_number":
                keysOf = t => [(string.IsNullOrWhiteSpace(t.LineNumber) ? "(no line number)" : t.LineNumber.Trim(), null, null)];
                break;
            case "operator":
            {
                var byRoute = await RouteOperatorsAsync(userId, cancellationToken);
                var names = await OperatorNamesAsync(cancellationToken);
                keysOf = t =>
                {
                    var linked = byRoute[t.RouteId].Where(names.ContainsKey).ToList();
                    if (linked.Count > 0)
                    {
                        return linked.Select(id => (names[id], (int?)id, (string?)null));
                    }
                    // Not linked to a known operator: fall back to what the route itself says.
                    return [(string.IsNullOrWhiteSpace(t.OperatingCompany) ? "(no operator)" : t.OperatingCompany.Trim(), null, null)];
                };
                overlapNote = "A route run by two operators counts in full under each.";
                break;
            }
            case "country":
            case "region":
            {
                var byRoute = await RouteRegionsAsync(userId, cancellationToken);
                var countries = groupBy == "country";
                keysOf = t =>
                {
                    var own = byRoute[t.RouteId].Where(id => regions.Find(id) != null && regions.IsCountry(id) == countries).ToList();
                    if (own.Count == 0)
                    {
                        return [(countries ? "(no country)" : "(no region below country level)", null, null)];
                    }
                    return own.Select(id => countries
                        ? (McpLookups.Pick(dutch, regions.Find(id)!.Name, regions.Find(id)!.NameNL), (int?)id, regions.Find(id)!.Flag)
                        : (regions.Path(id, dutch), (int?)id, (string?)null));
                };
                overlapNote = countries
                    ? "A cross-border trip counts once in every country its route crosses (its km only for the part inside each)."
                    : "A trip counts once in every region its route crosses (its km only for the part inside each) — and regions nest (province and sub-region are both listed).";
                break;
            }
            default:
                throw new McpException($"group_by must be one of: {string.Join(", ", GroupKeys)}, or two of them joined by '+'.");
        }

        return (keysOf, overlapNote);
    }

    public const string PropertyGroupPrefix = "property:";

    private static TripGrouping Collect(IReadOnlyList<TripRow> trips, Func<TripRow, IEnumerable<(string Key, int? Id, string? Detail)>> keysOf, string? overlapNote)
    {
        var groups = new Dictionary<(string, int?), TripGroupRow>();
        var overlap = false;
        foreach (var trip in trips)
        {
            var count = 0;
            foreach (var (key, id, detail) in keysOf(trip))
            {
                count++;
                if (!groups.TryGetValue((key, id), out var group))
                {
                    groups[(key, id)] = group = new TripGroupRow(key, id, detail, []);
                }
                group.Trips.Add(trip);
            }
            overlap |= count > 1;
        }

        return new TripGrouping(groups.Values.ToList(), overlap, overlap ? overlapNote : null);
    }

    public const string NoStartTime = "(no start time)";

    private static readonly string[] Weekdays =
        [nameof(DayOfWeek.Monday), nameof(DayOfWeek.Tuesday), nameof(DayOfWeek.Wednesday), nameof(DayOfWeek.Thursday),
         nameof(DayOfWeek.Friday), nameof(DayOfWeek.Saturday), nameof(DayOfWeek.Sunday)];

    /// <summary>The natural order of a grouping's keys: chronological for time, Monday first for weekdays.</summary>
    public static IEnumerable<TripGroupRow> InKeyOrder(IEnumerable<TripGroupRow> groups, string groupBy) => groupBy == "weekday"
        ? groups.OrderBy(g => Array.IndexOf(Weekdays, g.Key))
        : groups.OrderBy(g => g.Key.StartsWith('(')).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

    public static bool HasNaturalOrder(string groupBy) => groupBy is "year" or "month" or "day" or "weekday" or "hour";

    private static string? RouteDetail(TripRow trip)
    {
        var ends = Ends(trip.From, trip.To);
        return string.IsNullOrWhiteSpace(trip.LineNumber) ? ends : ends == null ? trip.LineNumber : $"{trip.LineNumber}: {ends}";
    }

    /// <summary>A route's two ends as "from – to"; one alone when the other is not recorded, never a dangling dash.</summary>
    public static string? Ends(string? from, string? to)
    {
        var start = string.IsNullOrWhiteSpace(from) ? null : from.Trim();
        var end = string.IsNullOrWhiteSpace(to) ? null : to.Trim();
        return start != null && end != null ? $"{start} – {end}" : start ?? end;
    }

    /// <summary>The values of these property keys per trip, for the user's trips: trip → key → values (yes/no as "yes"/"no").</summary>
    public async Task<Dictionary<int, Dictionary<string, List<string>>>> PropertyValuesAsync(int userId, IReadOnlyCollection<string>? keys, CancellationToken cancellationToken)
    {
        var rows = dbContext.RouteInstanceProperties.AsNoTracking()
            .Where(p => p.RouteInstance.Route.RouteMaps.Any(rm => rm.Map.UserId == userId));
        if (keys != null)
        {
            var wanted = keys.ToList();
            rows = rows.Where(p => wanted.Contains(p.Key));
        }
        var list = await rows.Select(p => new { p.RouteInstanceId, p.Key, p.Value, p.Bool }).ToListAsync(cancellationToken);
        var result = new Dictionary<int, Dictionary<string, List<string>>>();
        foreach (var row in list)
        {
            var value = !string.IsNullOrWhiteSpace(row.Value) ? row.Value.Trim() : row.Bool is { } flag ? (flag ? "yes" : "no") : null;
            if (value == null)
            {
                continue;
            }
            if (!result.TryGetValue(row.RouteInstanceId, out var byKey))
            {
                result[row.RouteInstanceId] = byKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            }
            if (!byKey.TryGetValue(row.Key, out var values))
            {
                byKey[row.Key] = values = [];
            }
            values.Add(value);
        }
        return result;
    }

    /// <summary>Which of the user's maps each trip is on: through its route, and directly.</summary>
    public async Task<(ILookup<int, int> RouteMaps, ILookup<int, int> TripMaps, Dictionary<int, string> Names)> MapsOfTripsAsync(int userId, bool dutch, CancellationToken cancellationToken)
    {
        var maps = await dbContext.Maps.AsNoTracking()
            .Where(m => m.UserId == userId)
            .Select(m => new { m.MapId, m.Name, m.NameNL })
            .ToListAsync(cancellationToken);
        var mapIds = maps.Select(m => m.MapId).ToList();
        var routeMaps = await dbContext.RoutesMaps.AsNoTracking()
            .Where(rm => mapIds.Contains(rm.MapId))
            .Select(rm => new { rm.RouteId, rm.MapId })
            .ToListAsync(cancellationToken);
        var tripMaps = await dbContext.Set<OVDB_database.Models.RouteInstanceMap>().AsNoTracking()
            .Where(im => mapIds.Contains(im.MapId))
            .Select(im => new { im.RouteInstanceId, im.MapId })
            .ToListAsync(cancellationToken);
        return (routeMaps.ToLookup(r => r.RouteId, r => r.MapId),
            tripMaps.ToLookup(r => r.RouteInstanceId, r => r.MapId),
            maps.ToDictionary(m => m.MapId, m => McpLookups.Pick(dutch, m.Name, m.NameNL)));
    }

    /// <summary>Route → linked operators, for the user's routes.</summary>
    public async Task<ILookup<int, int>> RouteOperatorsAsync(int userId, CancellationToken cancellationToken)
    {
        var rows = await dbContext.Routes.AsNoTracking()
            .Where(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .SelectMany(r => r.Operators, (r, o) => new { r.RouteId, OperatorId = o.Id })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(r => r.RouteId, r => r.OperatorId);
    }

    /// <summary>Route → regions (every level the route crosses), for the user's routes.</summary>
    public async Task<ILookup<int, int>> RouteRegionsAsync(int userId, CancellationToken cancellationToken)
    {
        var rows = await dbContext.Routes.AsNoTracking()
            .Where(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .SelectMany(r => r.Regions, (r, region) => new { r.RouteId, RegionId = region.Id })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(r => r.RouteId, r => r.RegionId);
    }

    /// <summary>Operator id → its first name (an operator can carry several spellings).</summary>
    public async Task<Dictionary<int, string>> OperatorNamesAsync(CancellationToken cancellationToken)
    {
        var rows = await dbContext.Operators.AsNoTracking()
            .Select(o => new { o.Id, o.Names })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(o => o.Id, o => o.Names.FirstOrDefault() ?? $"operator {o.Id}");
    }

    public static DateTime? ParseDay(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return day.ToDateTime(TimeOnly.MinValue);
        }
        throw new McpException($"'{field}' must be a date as YYYY-MM-DD; got '{value}'.");
    }
}
