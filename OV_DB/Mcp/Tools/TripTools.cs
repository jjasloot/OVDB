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
        ["count", "km", "hours", "avg_speed_kmh", "avg_departure_delay_min", "avg_arrival_delay_min", "distinct_routes"];

    private static readonly string[] DefaultMetrics = ["count", "km", "hours"];

    [McpServerTool(Name = "query_trips", Title = "Query trips", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "The user's trips, filtered, and either listed or totalled per group. Use group_by for any question about totals " +
        "(how many, how far, how long, how late, per year/operator/country...) instead of listing trips and adding them up. " +
        "Trips are counted once each, even when they are on several maps; km is per route. " +
        "With group_by 'country', 'region' or 'operator' a trip can fall in several groups (a cross-border trip counts in " +
        "every country it crosses, with its whole distance): the result then has groups_overlap=true and the groups do not " +
        "add up to 'total' — quote 'total' for the overall figure. " +
        "Times are local clock times at the station. Ids for the filter come from get_profile (maps, route types) and resolve.")]
    public async Task<TripQueryResult> QueryTrips(
        ClaimsPrincipal? user,
        [Description("Which trips. Leave out for all of the user's trips.")] TripFilter? filter = null,
        [Description("Total per group instead of listing trips: year, month, weekday, hour (of departure), route_type, operator, country, region, route, line_number.")] string? group_by = null,
        [Description("With group_by, what to total: count, km, hours, avg_speed_kmh, avg_departure_delay_min, avg_arrival_delay_min, distinct_routes. Default: count, km, hours. Delays are minutes late against the timetable (negative = early), over the trips that have both times.")] string[]? metrics = null,
        [Description("Listing trips: 'newest' (default), 'oldest', 'longest' (km). With group_by: 'key' (default for year/month/weekday/hour) or a metric name, largest first (default: count).")] string? sort = null,
        [Description("Most rows to return (trips or groups). Default 50, at most 500.")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var set = await trips.LoadAsync(userId, filter, cancellationToken);
        var max = McpLookups.Limit(limit, 50);

        var result = new TripQueryResult
        {
            Filter = set.Applied.Count > 0 ? set.Applied : null,
            Counted = TripQueryService.CountingRule,
            Total = Totals(set.Trips, DefaultMetrics),
            Notes = set.Notes.Count > 0 ? set.Notes : null
        };

        if (string.IsNullOrWhiteSpace(group_by))
        {
            await ListAsync(result, set, sort, max, userId, dutch, cancellationToken);
        }
        else
        {
            await GroupAsync(result, set, group_by.Trim().ToLowerInvariant(), metrics, sort, max, userId, dutch, cancellationToken);
        }
        return result;
    }

    private async Task ListAsync(TripQueryResult result, TripSet set, string? sort, int max, int userId, bool dutch, CancellationToken cancellationToken)
    {
        IEnumerable<TripRow> ordered = (sort?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "newest" => set.Trips.OrderByDescending(t => t.Date).ThenByDescending(t => t.Start ?? DateTime.MinValue),
            "oldest" => set.Trips.OrderBy(t => t.Date).ThenBy(t => t.Start ?? DateTime.MinValue),
            "longest" => set.Trips.OrderByDescending(t => t.DistanceKm),
            _ => throw new McpException("When listing trips, sort must be 'newest', 'oldest' or 'longest'.")
        };
        var page = ordered.Take(max).ToList();

        var operators = page.Count == 0 ? null : await trips.RouteOperatorsAsync(userId, cancellationToken);
        var operatorNames = page.Count == 0 ? null : await trips.OperatorNamesAsync(cancellationToken);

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
            DepartureDelayMin = Round(t.DepartureDelayMinutes),
            ArrivalDelayMin = Round(t.ArrivalDelayMinutes),
            Source = t.FromTraewelling ? "traewelling" : "manual",
            Stations = set.StationMatches?.GetValueOrDefault(t.TripId)?
                .OrderBy(m => StationEvidence.Rank(m.Evidence))
                .Select(m => new TripStationItem { StationId = m.StationId, Station = m.StationName, Evidence = m.Evidence })
                .ToList()
        }).ToList();
        result.Returned = page.Count;
        if (set.Trips.Count > page.Count)
        {
            result.Truncated = $"Showing {page.Count} of {set.Trips.Count} trips. Narrow the filter (dates, route_types, regions, ...) or use group_by for totals.";
        }
    }

    private async Task GroupAsync(TripQueryResult result, TripSet set, string groupBy, string[]? metrics, string? sort, int max, int userId, bool dutch, CancellationToken cancellationToken)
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
            // Always known, and what "largest first" sorts on when the metric asked for is absent.
            row.SortCount = g.Trips.Count;
            row.SortKm = g.Trips.Sum(t => t.DistanceKm);
            return (Group: g, Row: row);
        }).ToList();

        var order = sort?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(order))
        {
            order = TripQueryService.HasNaturalOrder(groupBy) ? "key" : "count";
        }
        IEnumerable<TripTotals> ordered = order switch
        {
            "key" => TripQueryService.InKeyOrder(rows.Select(r => r.Group), groupBy).Select(g => rows.First(r => r.Group == g).Row),
            "count" => rows.Select(r => r.Row).OrderByDescending(r => r.SortCount),
            "km" => rows.Select(r => r.Row).OrderByDescending(r => r.SortKm),
            "hours" => Require(rows.Select(r => r.Row), r => r.Hours, order),
            "avg_speed_kmh" => Require(rows.Select(r => r.Row), r => r.AvgSpeedKmh, order),
            "avg_departure_delay_min" => Require(rows.Select(r => r.Row), r => r.AvgDepartureDelayMin, order),
            "avg_arrival_delay_min" => Require(rows.Select(r => r.Row), r => r.AvgArrivalDelayMin, order),
            "distinct_routes" => Require(rows.Select(r => r.Row), r => r.DistinctRoutes, order),
            _ => throw new McpException("With group_by, sort must be 'key' or one of the metrics.")
        };

        var page = ordered.Take(max).ToList();
        result.GroupBy = groupBy;
        result.Groups = page;
        result.Returned = page.Count;
        result.GroupsOverlap = grouping.Overlap;
        if (grouping.Overlap)
        {
            result.OverlapNote = grouping.OverlapNote + " The groups therefore add up to more than 'total', which counts each trip once.";
        }
        if (rows.Count > page.Count)
        {
            result.Truncated = $"Showing {page.Count} of {rows.Count} groups; raise limit (max {McpLookups.MaxRows}) or narrow the filter.";
        }
    }

    private static IEnumerable<TripTotals> Require(IEnumerable<TripTotals> rows, Func<TripTotals, double?> metric, string name)
    {
        var list = rows.ToList();
        if (list.Count > 0 && list.All(r => metric(r) == null))
        {
            throw new McpException($"To sort by {name}, include it in metrics.");
        }
        return list.OrderByDescending(r => metric(r) ?? double.MinValue);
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
                    totals.Hours = Math.Round(trips.Sum(t => t.DurationHours ?? 0), 1);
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
    public int? DistinctRoutes { get; set; }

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
    public double? DepartureDelayMin { get; set; }
    public double? ArrivalDelayMin { get; set; }
    public string Source { get; set; } = "";
    /// <summary>When stations were filtered on: which of them this trip reaches, and how that is known.</summary>
    public List<TripStationItem>? Stations { get; set; }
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
