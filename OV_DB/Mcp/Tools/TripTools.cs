#nullable enable
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Tools;

// Tool parameters are snake_case on purpose: the SDK publishes a parameter under its C# name, and
// snake_case is what MCP clients and the result fields use.
#pragma warning disable IDE1006, CA1707

[McpServerToolType]
public class TripTools(TripQueryService trips, McpLookups lookups)
{
    public static readonly string[] Metrics =
        ["count", "km", "hours", "avg_speed_kmh", "avg_departure_delay_min", "avg_arrival_delay_min", "max_arrival_delay_min", "late_arrival_min_total", "distinct_routes"];

    /// <summary>How single trips can be ordered, and which way each goes when 'order' is left out.</summary>
    private static readonly Dictionary<string, bool> TripSorts = new()
    {
        ["newest"] = true, ["oldest"] = false, ["longest"] = true, ["shortest"] = false,
        ["km"] = true, ["hours"] = true, ["speed_kmh"] = true, ["arrival_delay_min"] = true, ["departure_delay_min"] = true
    };

    private static readonly string[] DefaultMetrics = ["count", "km", "hours"];

    [McpServerTool(Name = "query_trips", Title = "Query trips", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "The user's trips, filtered, and either listed or totalled per group. Use group_by for any question about totals " +
        "(how many, how far, how long, how late, per year/operator/country...) instead of listing trips and adding them up. " +
        "Trips are counted once each, even when they are on several maps; km is per route. " +
        "With group_by 'country' or 'region' a cross-border trip counts once in every country it crosses, and its km and hours " +
        "only for the part inside each: the trip counts do not add up to 'total', the km and hours about do. With 'operator' a " +
        "route run by two operators counts in full under each. Either way the result has groups_overlap=true — quote 'total' " +
        "for the overall figure. " +
        "group_by 'station' counts a trip at the stations at both ends of its route (any mode, within 300 m of where it starts or " +
        "ends); station_history counts the trips that reach a station in any way, trains only where a train does — so the two " +
        "numbers differ by design. " +
        "Times: start/end are the actual departure and arrival as the station clock showed them (local, no time zone); delays " +
        "compare them with the timetable times where both are known. Hours are the stored duration, which accounts for a trip " +
        "crossing time zones. A trip's 'link' opens the list of all trips on its route in the app. " +
        "Ids for the filter come from get_profile (maps, route types) and resolve.")]
    public async Task<TripQueryResult> QueryTrips(
        ClaimsPrincipal? user,
        [Description("Which trips. Leave out for all of the user's trips.")] TripFilter? filter = null,
        [Description("Total per group instead of listing trips: year, month, day, weekday, hour (of departure), route_type, operator, country, region, route, line_number, map, station (the stations at the ends of each trip's route — a trip counts at both), or 'property:<key>' for the values of one of the user's trip properties (e.g. 'property:Materieel'). Two at once joined by '+', one group per pair: 'operator+year', 'property:Voertuig nummer+property:Voertuig type'.")] string? group_by = null,
        [Description("With group_by, what to total: count, km, hours, avg_speed_kmh, avg_departure_delay_min, avg_arrival_delay_min, max_arrival_delay_min, late_arrival_min_total (minutes late added up, early arrivals not subtracted), distinct_routes. Default: count, km, hours. Delays are minutes late against the timetable (negative = early), over the trips that have both times.")] string[]? metrics = null,
        [Description("Listing trips: 'newest' (default), 'oldest', 'longest', 'shortest', or km, hours, speed_kmh, arrival_delay_min, departure_delay_min (largest first unless order is 'asc'; trips without the value come last). With group_by: 'key' (default for time groupings) or a metric name (default: count).")] string? sort = null,
        [Description("'desc' (largest first, the default for a metric) or 'asc' (smallest first: the slowest, the least delayed, the earliest).")] string? order = null,
        [Description("Most rows to return (trips or groups). Default 50, at most 500.")] int? limit = null,
        [Description("Skip this many rows: the next page of a long list ('truncated' says how many there are).")] int? offset = null,
        [Description("Listing trips: also show these trip properties (keys from get_profile) for each trip, or [\"*\"] for all of them.")] string[]? show_properties = null,
        [Description("With group_by: only groups with at least this many trips (e.g. 2 for \"ridden more than once\"). 'total_groups' still counts them all.")] int? min_count = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var set = await trips.LoadAsync(userId, filter, cancellationToken);
        var max = McpLookups.Limit(limit, 50);
        var skip = Math.Max(0, offset ?? 0);
        var direction = (order?.Trim().ToLowerInvariant()) switch
        {
            null or "" => (bool?)null,
            "desc" => true,
            "asc" => false,
            _ => throw new McpException("order must be 'asc' or 'desc'.")
        };

        var result = new TripQueryResult
        {
            Filter = set.Applied.Count > 0 ? set.Applied : null,
            Counted = TripQueryService.CountingRule,
            Total = Totals(set.Trips, DefaultMetrics),
            Notes = set.Notes.Count > 0 ? set.Notes : null
        };

        if (string.IsNullOrWhiteSpace(group_by))
        {
            await ListAsync(result, set, sort, direction, skip, max, show_properties, userId, dutch, cancellationToken);
        }
        else
        {
            // A property key keeps its case: it is matched exactly, as the user wrote it. Per key, for two.
            var grouping = string.Join("+", group_by.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(TripQueryService.Normalise));
            await GroupAsync(result, set, grouping, metrics, sort, direction, skip, max, userId, dutch, cancellationToken, min_count);
        }
        return result;
    }

    [McpServerTool(Name = "places_passed", Title = "Places the user's trips passed", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "For up to 50 places at once — viaducts, tunnels, bridges, borders, summits, anything with coordinates — whether the " +
        "user's trips passed them: per place the number of trips whose route runs within radius_m (default 300), with the first " +
        "and last. That a route passes a point is from its geometry; that the user rode that part of the route is assumed. " +
        "Where no trip passes, 'nearest_route_km' says how close the user's routes come and 'nearest_station' names the closest " +
        "station: a route 0.5 km away usually means the coordinates are slightly off, not that the user was never there — check " +
        "them before answering \"never\". For one place with its trips listed, use query_trips with filter.near.")]
    public async Task<PlacesPassedResult> PlacesPassed(
        ClaimsPrincipal? user,
        [Description("The places: name, lat, lng and optionally radius_m.")] PlacePoint[] places,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var found = await trips.PlacesPassedAsync(userId, places ?? [], cancellationToken);
        return new PlacesPassedResult
        {
            Places = found,
            Passed = found.Count(p => p.Trips > 0),
            Note = "Passing is from route geometry simplified to about 50 m; within the radius counts, whether or not the train stopped."
        };
    }

    public const int MaxJourneyTrips = 50;

    [McpServerTool(Name = "get_journey", Title = "One day's journey", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "The trips of one day (or the given trips) in the order they were ridden, with the time between them and where they " +
        "connect — how people remember travel (\"my trip to Berlin last May\"). Give a date (YYYY-MM-DD) or trip_ids from " +
        "query_trips. Times are local clock times at the station. A leg's 'from' and 'to' are the ends of its route: OVDB does " +
        "not record which way a route was ridden, so 'connects_at' names the end two consecutive legs share. " +
        "Trips without times are listed last, since their place in the day is not known.")]
    public async Task<JourneyResult> GetJourney(
        ClaimsPrincipal? user,
        [Description("The day, YYYY-MM-DD. To find the day first, use query_trips with a date range (group_by 'month', or a list).")] string? date = null,
        [Description("Instead of a date: specific trip ids (at most 50), e.g. a journey that runs past midnight.")] int[]? trip_ids = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var hasIds = trip_ids is { Length: > 0 };
        if (hasIds == !string.IsNullOrWhiteSpace(date))
        {
            throw new McpException("Give either a date (YYYY-MM-DD) or trip_ids (one of them).");
        }
        if (hasIds && trip_ids!.Length > MaxJourneyTrips)
        {
            throw new McpException($"At most {MaxJourneyTrips} trips in one journey; got {trip_ids.Length}.");
        }

        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var set = hasIds
            ? await trips.LoadAsync(userId, null, cancellationToken, trip_ids!.Distinct().ToList())
            : await trips.LoadAsync(userId, new TripFilter { From = date, To = date }, cancellationToken);

        var result = new JourneyResult
        {
            Date = hasIds ? null : McpLookups.Day(TripQueryService.ParseDay(date, "date")),
            UnknownTripIds = hasIds && trip_ids!.Distinct().Except(set.Trips.Select(t => t.TripId)).ToList() is { Count: > 0 } missing ? missing : null
        };
        if (set.Trips.Count == 0)
        {
            result.Note = hasIds
                ? "None of these trips belong to this user."
                : "No trips on this day. query_trips with a date range around it shows which days have trips.";
            return result;
        }
        if (set.Trips.Count > MaxJourneyTrips)
        {
            throw new McpException($"{set.Trips.Count} trips on this day — more than a journey lists ({MaxJourneyTrips}). Use query_trips for this day instead.");
        }

        // In the order ridden. A trip without a start time has no known place in the day, so those
        // go last rather than being slotted in somewhere that looks deliberate.
        var ordered = set.Trips
            .OrderBy(t => t.Start == null)
            .ThenBy(t => t.Start ?? t.Date)
            .ThenBy(t => t.TripId)
            .ToList();
        var operators = await trips.RouteOperatorsAsync(userId, cancellationToken);
        var operatorNames = await trips.OperatorNamesAsync(cancellationToken);

        TripRow? previous = null;
        var number = 0;
        foreach (var trip in ordered)
        {
            var leg = new JourneyLeg
            {
                Leg = ++number,
                TripId = trip.TripId,
                Date = result.Date == null ? McpLookups.Day(trip.Date) : null,
                Start = McpLookups.LocalTime(trip.Start),
                End = McpLookups.LocalTime(trip.End),
                Route = new RouteRef
                {
                    Id = trip.RouteId,
                    Name = McpLookups.Pick(dutch, trip.RouteName, trip.RouteNameNL),
                    From = NullIfEmpty(trip.From),
                    To = NullIfEmpty(trip.To),
                    LineNumber = NullIfEmpty(trip.LineNumber),
                    Link = lookups.RouteTripsLink(trip.RouteId)
                },
                Type = trip.RouteTypeId == null ? null : McpLookups.Pick(dutch, trip.RouteTypeName, trip.RouteTypeNameNL),
                Operators = OperatorsOf(trip, operators, operatorNames),
                Km = McpLookups.Km(trip.DistanceKm),
                Hours = trip.DurationHours is { } hours ? Math.Round(hours, 2) : null,
                DepartureDelayMin = Round(trip.DepartureDelayMinutes),
                ArrivalDelayMin = Round(trip.ArrivalDelayMinutes),
                Note = DateNote(trip)
            };

            if (previous != null)
            {
                leg.ConnectsAt = SharedEnd(previous, trip);
                // Only between two timed legs, and only when the gap is one a traveller could have
                // waited out: a negative or day-long one says the order is not really known.
                if (previous.End is { } arrived && trip.Start is { } departs
                    && departs >= arrived && departs - arrived < TimeSpan.FromHours(24))
                {
                    leg.TransferMin = (int)Math.Round((departs - arrived).TotalMinutes);
                }
            }
            result.Legs.Add(leg);
            previous = trip;
        }

        var timed = ordered.Where(t => t.Start != null && t.End != null).ToList();
        result.Summary = new JourneySummary
        {
            Legs = ordered.Count,
            Km = McpLookups.Km(ordered.Sum(t => t.DistanceKm)),
            HoursTravelling = Math.Round(ordered.Sum(t => t.DurationHours ?? 0), 2),
            FirstDeparture = McpLookups.LocalTime(timed.Count > 0 ? timed.Min(t => t.Start) : null),
            LastArrival = McpLookups.LocalTime(timed.Count > 0 ? timed.Max(t => t.End) : null),
            TransferMin = result.Legs.Any(l => l.TransferMin != null) ? result.Legs.Sum(l => l.TransferMin ?? 0) : null,
            LegsWithoutTimes = ordered.Count(t => t.Start == null) is > 0 and var untimed ? untimed : null
        };
        return result;
    }

    /// <summary>The route end two consecutive legs have in common, by name; null when they share none.</summary>
    private static string? SharedEnd(TripRow first, TripRow second)
    {
        foreach (var end in new[] { first.To, first.From })
        {
            foreach (var other in new[] { second.From, second.To })
            {
                if (!string.IsNullOrWhiteSpace(end) && !string.IsNullOrWhiteSpace(other) && SameStationName(end, other))
                {
                    return end.Trim();
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Whether two spellings name the same station: the words of one are all in the other, ignoring
    /// case and punctuation. "Frankfurt (Main) Hauptbahnhof" and "Frankfurt(Main), Hauptbahnhof (tief)"
    /// are one station to a traveller; "Hengelo" and "Hengelo Oost" are not (one word is not enough).
    /// </summary>
    public static bool SameStationName(string a, string b)
    {
        static HashSet<string> Words(string name) => System.Text.RegularExpressions.Regex
            .Split(name.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
            .Where(w => w.Length > 0)
            .ToHashSet();
        var x = Words(a);
        var y = Words(b);
        if (x.SetEquals(y))
        {
            return x.Count > 0;
        }
        var (smaller, larger) = x.Count <= y.Count ? (x, y) : (y, x);
        return smaller.Count >= 2 && smaller.IsSubsetOf(larger);
    }

    /// <summary>A trip whose start time is on another day than its date: usually a typo in one of them.</summary>
    private static string? DateNote(TripRow trip) =>
        trip.Start is { } start && start.Date != trip.Date.Date
            ? $"The trip's date ({McpLookups.Day(trip.Date)}) and its start time ({McpLookups.LocalTime(start)}) are on different days; one of them is probably wrong."
            : null;

    private async Task ListAsync(TripQueryResult result, TripSet set, string? sort, bool? direction, int skip, int max, string[]? showProperties,
        int userId, bool dutch, CancellationToken cancellationToken)
    {
        var by = string.IsNullOrWhiteSpace(sort) ? "newest" : sort.Trim().ToLowerInvariant();
        if (!TripSorts.TryGetValue(by, out var defaultDescending))
        {
            throw new McpException($"When listing trips, sort must be one of: {string.Join(", ", TripSorts.Keys)}.");
        }
        var descending = direction ?? defaultDescending;
        Func<TripRow, double?> value = by switch
        {
            "newest" or "oldest" => t => (t.Start ?? t.Date).Ticks,
            "longest" or "shortest" or "km" => t => t.DistanceKm,
            "hours" => t => t.DurationHours is > 0 ? t.DurationHours : null,
            "speed_kmh" => SpeedOf,
            "arrival_delay_min" => t => t.ArrivalDelayMinutes,
            _ => t => t.DepartureDelayMinutes
        };
        // Trips without the value go last, whichever way the rest is ordered.
        var known = set.Trips.Where(t => value(t) != null);
        var ordered = (descending ? known.OrderByDescending(t => value(t)) : known.OrderBy(t => value(t)))
            .ThenBy(t => t.TripId)
            .Concat(set.Trips.Where(t => value(t) == null))
            .ToList();
        var missing = set.Trips.Count - known.Count();
        if (missing > 0 && by is not ("newest" or "oldest" or "longest" or "shortest" or "km"))
        {
            var why = by is "hours" or "speed_kmh" ? "no start and end time" : "no actual and timetable time both";
            result.Notes = [.. result.Notes ?? [], $"{missing} of the {set.Trips.Count} trips have no {by} ({why}) and come last: the ranking covers only the others."];
        }
        var page = ordered.Skip(skip).Take(max).ToList();

        var operators = page.Count == 0 ? null : await trips.RouteOperatorsAsync(userId, cancellationToken);
        var operatorNames = page.Count == 0 ? null : await trips.OperatorNamesAsync(cancellationToken);
        var regions = await lookups.RegionsAsync(cancellationToken);
        var routeRegions = page.Count == 0 ? null : await trips.RouteRegionsAsync(userId, cancellationToken);
        var allProperties = showProperties is { Length: > 0 } && showProperties.Any(k => k.Trim() == "*");
        var properties = showProperties is { Length: > 0 } && page.Count > 0
            ? await trips.PropertyValuesAsync(userId, allProperties ? null : showProperties.Select(k => k.Trim()).ToList(), cancellationToken)
            : null;

        result.Trips = page.Select(t => new TripItem
        {
            TripId = t.TripId,
            Date = McpLookups.Day(t.Date),
            Start = McpLookups.LocalTime(t.Start),
            End = McpLookups.LocalTime(t.End),
            Route = new RouteRef
            {
                Id = t.RouteId,
                Name = McpLookups.Pick(dutch, t.RouteName, t.RouteNameNL),
                From = NullIfEmpty(t.From),
                To = NullIfEmpty(t.To),
                LineNumber = NullIfEmpty(t.LineNumber),
                Link = lookups.RouteTripsLink(t.RouteId)
            },
            Type = t.RouteTypeId == null ? null : McpLookups.Pick(dutch, t.RouteTypeName, t.RouteTypeNameNL),
            Operators = OperatorsOf(t, operators!, operatorNames!),
            Km = McpLookups.Km(t.DistanceKm),
            Hours = t.DurationHours is { } hours ? Math.Round(hours, 2) : null,
            SpeedKmh = SpeedOf(t) is { } speed ? Math.Round(speed, 1) : null,
            DepartureDelayMin = Round(t.DepartureDelayMinutes),
            ArrivalDelayMin = Round(t.ArrivalDelayMinutes),
            Countries = routeRegions![t.RouteId].Where(regions.IsCountry).Select(id => McpLookups.Pick(dutch, regions.Find(id)!.Name, regions.Find(id)!.NameNL)).Order().ToList() is { Count: > 0 } countries ? countries : null,
            Properties = properties == null ? null
                : properties.TryGetValue(t.TripId, out var byKey) ? byKey.ToDictionary(pair => pair.Key, pair => string.Join(", ", pair.Value)) : [],
            Source = t.FromTraewelling ? "traewelling" : "manual",
            Note = DateNote(t),
            Stations = set.StationMatches?.GetValueOrDefault(t.TripId)?
                .OrderBy(m => StationEvidence.Rank(m.Evidence))
                .Select(m => new TripStationItem { StationId = m.StationId, Station = m.StationName, Evidence = m.Evidence })
                .ToList()
        }).ToList();
        result.Returned = page.Count;
        result.Offset = skip > 0 ? skip : null;
        if (set.Trips.Count > skip + page.Count)
        {
            result.Truncated = $"Showing {skip + 1}–{skip + page.Count} of {set.Trips.Count} trips. Pass offset {skip + page.Count} for the next page, narrow the filter, or use group_by for totals.";
        }
    }

    /// <summary>Average speed of one trip; only where its duration is known.</summary>
    private static double? SpeedOf(TripRow trip) => trip.DurationHours is > 0 ? trip.DistanceKm / trip.DurationHours : null;

    private async Task GroupAsync(TripQueryResult result, TripSet set, string groupBy, string[]? metrics, string? sort, bool? direction, int skip, int max, int userId, bool dutch, CancellationToken cancellationToken, int? minCount = null)
    {
        var wanted = (metrics is { Length: > 0 } ? metrics : DefaultMetrics).Select(m => m.Trim().ToLowerInvariant()).Distinct().ToArray();
        var unknown = wanted.Except(Metrics).ToList();
        if (unknown.Count > 0)
        {
            throw new McpException($"Unknown metric(s): {string.Join(", ", unknown)}. Choose from: {string.Join(", ", Metrics)}.");
        }

        // The overall figure for the same metrics, each trip once — what the groups are read against.
        result.Total = Totals(set.Trips, DefaultMetrics.Union(wanted).ToArray());

        var regions = await lookups.RegionsAsync(cancellationToken);
        var grouping = await trips.GroupAsync(userId, set.Trips, groupBy, dutch, regions, cancellationToken);
        var rows = grouping.Groups.Select(g =>
        {
            var row = Totals(g.Trips, wanted);
            row.Key = g.Key;
            row.Id = g.Id;
            row.Detail = g.Detail;
            // A route group links to the route, so an example needs no resolve to be opened.
            if (groupBy == "route" && g.Id is { } routeId)
            {
                row.Link = lookups.RouteLink(routeId);
            }
            // A group of one trip is that trip: say which, so it needs no second call.
            if (g.Trips.Count == 1)
            {
                row.TripId = g.Trips[0].TripId;
                row.Date = McpLookups.Day(g.Trips[0].Date);
            }
            // Always known, and what "largest first" sorts on when the metric asked for is absent.
            row.SortCount = g.Trips.Count;
            row.SortKm = g.KmInside ?? g.Trips.Sum(t => t.DistanceKm);
            if (g.KmInside is { } inside && row.Km != null)
            {
                row.Km = McpLookups.Km(inside);
            }
            if (g.HoursInside is { } hoursInside && row.Hours != null)
            {
                row.Hours = Math.Round(hoursInside, 2);
            }
            return (Group: g, Row: row);
        }).ToList();
        result.TotalGroups = rows.Count;
        if (minCount is > 1)
        {
            rows = rows.Where(r => r.Group.Trips.Count >= minCount).ToList();
            result.GroupsShownMinCount = minCount;
        }

        var order = sort?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(order))
        {
            order = TripQueryService.HasNaturalOrder(groupBy) ? "key" : "count";
        }
        IEnumerable<TripTotals> ordered;
        if (order == "key")
        {
            var inKeyOrder = TripQueryService.InKeyOrder(rows.Select(r => r.Group), groupBy).Select(g => rows.First(r => r.Group == g).Row);
            ordered = direction == true ? inKeyOrder.Reverse() : inKeyOrder;
        }
        else
        {
            Func<TripTotals, double?> metric = order switch
            {
                "count" => r => r.SortCount,
                "km" => r => r.SortKm,
                "hours" => r => r.Hours,
                "avg_speed_kmh" => r => r.AvgSpeedKmh,
                "avg_departure_delay_min" => r => r.AvgDepartureDelayMin,
                "avg_arrival_delay_min" => r => r.AvgArrivalDelayMin,
                "max_arrival_delay_min" => r => r.MaxArrivalDelayMin,
                "late_arrival_min_total" => r => r.LateArrivalMinTotal,
                "distinct_routes" => r => r.DistinctRoutes,
                _ => throw new McpException("With group_by, sort must be 'key' or one of the metrics: " + string.Join(", ", Metrics) + ".")
            };
            ordered = Require(rows.Select(r => r.Row).ToList(), metric, order, wanted.Union(["count", "km"]).ToArray(), direction ?? true);
        }

        var page = ordered.Skip(skip).Take(max).ToList();
        result.GroupBy = groupBy;
        result.Offset = skip > 0 ? skip : null;
        result.Groups = page;
        result.Returned = page.Count;
        result.GroupsOverlap = grouping.Overlap;
        if (grouping.Overlap)
        {
            result.OverlapNote = grouping.OverlapNote + (grouping.KmNote != null
                ? " Their trip counts therefore add up to more than 'total', which counts each trip once; their km and hours add up to about it."
                : " The groups therefore add up to more than 'total', which counts each trip once.");
        }
        if (grouping.KmNote != null)
        {
            (result.Notes ??= []).Add(grouping.KmNote);
        }
        if (rows.Count > skip + page.Count)
        {
            result.Truncated = $"Showing {skip + 1}–{skip + page.Count} of {rows.Count} groups. Pass offset {skip + page.Count} for the next page, raise limit (max {McpLookups.MaxRows}) or narrow the filter.";
        }
    }

    private static IEnumerable<TripTotals> Require(List<TripTotals> list, Func<TripTotals, double?> metric, string name, string[] wanted, bool descending)
    {
        if (!wanted.Contains(name))
        {
            throw new McpException($"To sort by {name}, include it in metrics.");
        }
        if (list.Count > 0 && list.All(r => metric(r) == null))
        {
            throw new McpException(name switch
            {
                "avg_speed_kmh" or "hours" => $"None of the matching trips has a known duration, so there is no {name} to sort by. Only trips with start and end times have one.",
                "avg_departure_delay_min" or "avg_arrival_delay_min" or "max_arrival_delay_min" or "late_arrival_min_total"
                    => $"None of the matching trips has both an actual and a timetable time, so there is no {name} to sort by.",
                _ => $"No group has a value for {name}."
            });
        }
        // Groups without the value go last either way.
        var known = list.Where(r => metric(r) != null);
        return (descending ? known.OrderByDescending(metric) : known.OrderBy(metric))
            .Concat(list.Where(r => metric(r) == null));
    }

    private static TripTotals Totals(IReadOnlyCollection<TripRow> trips, string[] metrics)
    {
        var totals = new TripTotals();
        foreach (var metric in metrics)
        {
            switch (metric)
            {
                case "count":
                    totals.Count = trips.Count;
                    break;
                case "km":
                    totals.Km = McpLookups.Km(trips.Sum(t => t.DistanceKm));
                    break;
                case "hours":
                    // Two decimals, as for a single trip: a 6-minute ride must not read as 0.1 h.
                    totals.Hours = Math.Round(trips.Sum(t => t.DurationHours ?? 0), 2);
                    var untimed = trips.Count(t => t.DurationHours is null or <= 0);
                    totals.TripsWithoutDuration = untimed > 0 ? untimed : null;
                    break;
                case "avg_speed_kmh":
                    // Only over trips whose duration is known, or the untimed ones would count as infinitely fast.
                    var timed = trips.Where(t => t.DurationHours is > 0).ToList();
                    totals.AvgSpeedKmh = timed.Count > 0 ? Math.Round(timed.Sum(t => t.DistanceKm) / timed.Sum(t => t.DurationHours!.Value), 1) : null;
                    break;
                case "avg_departure_delay_min":
                    var departures = trips.Where(t => t.DepartureDelayMinutes.HasValue).Select(t => t.DepartureDelayMinutes!.Value).ToList();
                    totals.AvgDepartureDelayMin = departures.Count > 0 ? Math.Round(departures.Average(), 1) : null;
                    totals.DepartureDelayTrips = departures.Count;
                    break;
                case "avg_arrival_delay_min":
                    var arrivals = trips.Where(t => t.ArrivalDelayMinutes.HasValue).Select(t => t.ArrivalDelayMinutes!.Value).ToList();
                    totals.AvgArrivalDelayMin = arrivals.Count > 0 ? Math.Round(arrivals.Average(), 1) : null;
                    totals.ArrivalDelayTrips = arrivals.Count;
                    break;
                case "max_arrival_delay_min":
                    var delays = trips.Where(t => t.ArrivalDelayMinutes.HasValue).Select(t => t.ArrivalDelayMinutes!.Value).ToList();
                    totals.MaxArrivalDelayMin = delays.Count > 0 ? Math.Round(delays.Max(), 1) : null;
                    totals.ArrivalDelayTrips = delays.Count;
                    break;
                case "late_arrival_min_total":
                    var late = trips.Where(t => t.ArrivalDelayMinutes.HasValue).Select(t => Math.Max(0, t.ArrivalDelayMinutes!.Value)).ToList();
                    totals.LateArrivalMinTotal = late.Count > 0 ? Math.Round(late.Sum(), 0) : null;
                    totals.ArrivalDelayTrips = late.Count;
                    break;
                case "distinct_routes":
                    totals.DistinctRoutes = trips.Select(t => t.RouteId).Distinct().Count();
                    break;
            }
        }
        return totals;
    }

    private static List<string>? OperatorsOf(TripRow trip, ILookup<int, int> byRoute, Dictionary<int, string> names)
    {
        var linked = byRoute[trip.RouteId].Where(names.ContainsKey).Select(id => names[id]).ToList();
        if (linked.Count > 0)
        {
            return linked;
        }
        return string.IsNullOrWhiteSpace(trip.OperatingCompany) ? null : [trip.OperatingCompany.Trim()];
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static double? Round(double? minutes) => minutes is { } value ? Math.Round(value, 1) : null;
}

public sealed class PlacesPassedResult
{
    public List<PlacePassed> Places { get; set; } = [];
    /// <summary>How many of the places at least one trip passed.</summary>
    public int Passed { get; set; }
    public string? Note { get; set; }
}

public sealed class TripQueryResult
{
    /// <summary>The filter as applied.</summary>
    public Dictionary<string, object>? Filter { get; set; }
    /// <summary>What was counted and in which units.</summary>
    public string Counted { get; set; } = "";
    /// <summary>Over all matching trips, each once.</summary>
    public TripTotals Total { get; set; } = new();
    public string? GroupBy { get; set; }
    public bool? GroupsOverlap { get; set; }
    public string? OverlapNote { get; set; }
    public List<TripTotals>? Groups { get; set; }
    public List<TripItem>? Trips { get; set; }
    public int Returned { get; set; }
    /// <summary>Where this page starts, when it is not the first.</summary>
    public int? Offset { get; set; }
    /// <summary>With group_by: how many groups there are in all, before min_count and paging.</summary>
    public int? TotalGroups { get; set; }
    /// <summary>The min_count applied, when one was.</summary>
    public int? GroupsShownMinCount { get; set; }
    public string? Truncated { get; set; }
    public List<string>? Notes { get; set; }
}

public sealed class TripTotals
{
    public string? Key { get; set; }
    public int? Id { get; set; }
    public string? Detail { get; set; }
    public int? Count { get; set; }
    public double? Km { get; set; }
    public double? Hours { get; set; }
    /// <summary>Trips with no known duration, which add nothing to hours.</summary>
    public int? TripsWithoutDuration { get; set; }
    public double? AvgSpeedKmh { get; set; }
    public double? AvgDepartureDelayMin { get; set; }
    /// <summary>How many trips the departure average is over.</summary>
    public int? DepartureDelayTrips { get; set; }
    public double? AvgArrivalDelayMin { get; set; }
    public int? ArrivalDelayTrips { get; set; }
    /// <summary>With group_by 'route': the route's page in the app.</summary>
    public string? Link { get; set; }
    public double? MaxArrivalDelayMin { get; set; }
    public double? LateArrivalMinTotal { get; set; }
    public int? DistinctRoutes { get; set; }
    /// <summary>For a group of exactly one trip: that trip.</summary>
    public int? TripId { get; set; }
    public string? Date { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int SortCount { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public double SortKm { get; set; }
}

public sealed class TripItem
{
    public int TripId { get; set; }
    public string Date { get; set; } = "";
    public string? Start { get; set; }
    public string? End { get; set; }
    public RouteRef Route { get; set; } = new();
    public string? Type { get; set; }
    public List<string>? Operators { get; set; }
    public double Km { get; set; }
    public double? Hours { get; set; }
    public double? SpeedKmh { get; set; }
    public double? DepartureDelayMin { get; set; }
    public double? ArrivalDelayMin { get; set; }
    /// <summary>The countries the trip's route lies in.</summary>
    public List<string>? Countries { get; set; }
    /// <summary>Asked-for trip properties: key → value(s). Empty when the trip has none of them.</summary>
    public Dictionary<string, string>? Properties { get; set; }
    public string Source { get; set; } = "";
    /// <summary>Something odd about this trip's data, worth telling the user.</summary>
    public string? Note { get; set; }
    /// <summary>When stations were filtered on: which of them this trip reaches, and how that is known.</summary>
    public List<TripStationItem>? Stations { get; set; }
}

public sealed class JourneyResult
{
    /// <summary>The day asked for; absent when trips were given by id (each leg then carries its date).</summary>
    public string? Date { get; set; }
    public JourneySummary? Summary { get; set; }
    public List<JourneyLeg> Legs { get; set; } = [];
    public List<int>? UnknownTripIds { get; set; }
    public string? Note { get; set; }
}

public sealed class JourneySummary
{
    public int Legs { get; set; }
    public double Km { get; set; }
    public double HoursTravelling { get; set; }
    public string? FirstDeparture { get; set; }
    public string? LastArrival { get; set; }
    /// <summary>Total time between legs, where both times are known.</summary>
    public int? TransferMin { get; set; }
    public int? LegsWithoutTimes { get; set; }
}

public sealed class JourneyLeg
{
    public int Leg { get; set; }
    public int TripId { get; set; }
    public string? Date { get; set; }
    /// <summary>The end this leg's route shares with the previous leg's, when they share one.</summary>
    public string? ConnectsAt { get; set; }
    /// <summary>Minutes between the previous leg's arrival and this leg's departure.</summary>
    public int? TransferMin { get; set; }
    public string? Start { get; set; }
    public string? End { get; set; }
    public RouteRef Route { get; set; } = new();
    public string? Type { get; set; }
    public List<string>? Operators { get; set; }
    public double Km { get; set; }
    public double? Hours { get; set; }
    public double? DepartureDelayMin { get; set; }
    public double? ArrivalDelayMin { get; set; }
    public string? Note { get; set; }
}

public sealed class TripStationItem
{
    public int StationId { get; set; }
    public string Station { get; set; } = "";
    public string Evidence { get; set; } = "";
}

public sealed class RouteRef
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? From { get; set; }
    public string? To { get; set; }
    public string? LineNumber { get; set; }
    public string? Link { get; set; }
}
