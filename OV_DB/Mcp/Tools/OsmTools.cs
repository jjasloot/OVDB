#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OV_DB.Enum;
using OV_DB.Helpers;
using OV_DB.Services;
using OVDB_database.Database;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Tools;

#pragma warning disable IDE1006, CA1707 // snake_case tool parameters: see TripTools

/// <summary>
/// Lines that are not the user's yet: looked up in OpenStreetMap, and held against what OVDB knows
/// of the user's stations. The only tools that reach outside OVDB, hence <c>OpenWorld</c>.
/// </summary>
[McpServerToolType]
public class OsmTools(OVDBDatabaseContext dbContext, IOsmLineService osm, OsmLineReader reader, StationFacts facts, McpLookups lookups, IStationTripMatcher matcher)
{
    public const string Source = "OpenStreetMap (© OpenStreetMap contributors, ODbL)";
    /// <summary>A line longer than this is asked for in sections.</summary>
    public const int MaxHistoryStops = 150;

    private static readonly string[] RouteTypes = System.Enum.GetNames<OSMRouteType>().Where(n => n != nameof(OSMRouteType.not_specified)).ToArray();
    /// <summary>The order a station's lines are listed in: OVDB's stations are railway stations.</summary>
    private static readonly string[] RailFirst = ["train", "light_rail", "subway", "tram"];

    [McpServerTool(Name = "osm_find_lines", Title = "Find lines in OpenStreetMap", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(
        "Finds public-transport lines (route relations) in OpenStreetMap — lines the user may not have ridden, for planning. " +
        "Give at least one of: ref (the line number, exact: \"RE19\", \"17\"), network (part of the name), station_id (lines " +
        "calling at that OVDB station). operator and route_type narrow further. A line usually has one relation per direction " +
        "and per variant: compare from, to and name, then pass the osm_relation_id to osm_line_stops or line_history. " +
        "Lookups go to a public OpenStreetMap server and are limited to 6 uncached per minute: ask precisely rather than often.")]
    public async Task<OsmFindLinesResult> FindLines(
        ClaimsPrincipal? user,
        [Description("The line's number or code as signed, exact: \"RE19\", \"IC 3000\", \"17\".")] string? @ref = null,
        [Description("Part of the network's name, any case: \"VRR\", \"U-OV\".")] string? network = null,
        [Description("Part of the operator's name, any case: \"Arriva\". Only together with ref, network or station_id.")] string? @operator = null,
        [Description("An OVDB station id (from resolve, kind 'station'): only lines with a stop within 500 m of it.")] int? station_id = null,
        [Description("train, light_rail, subway, tram, bus, trolleybus, minibus, share_taxi, ferry or funicular. 'bus' also finds trolleybuses, 'tram' light_rail and 'train' light_rail too (Berlin's and Copenhagen's S-Bahn are mapped so), as mappers tag them either way; each line's route_type says which.")] string? route_type = null,
        [Description("The lines as OpenStreetMap had them on this day, YYYY-MM-DD — for a line that has since changed or closed. Slower.")] string? date = null,
        [Description("Most lines to return. Default 25, at most 100.")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        if (string.IsNullOrWhiteSpace(@ref) && string.IsNullOrWhiteSpace(network) && station_id == null)
        {
            throw new McpException("Give at least one of ref, network or station_id: an operator or a type alone is every line they run.");
        }
        var type = ParseRouteType(route_type);
        var day = OsmLineReader.OsmDate(date);

        (double Lat, double Lon)? near = null;
        string? stationName = null;
        if (station_id is { } stationId)
        {
            var station = await dbContext.Stations.AsNoTracking()
                .Where(s => s.Id == stationId)
                .Select(s => new { s.Name, s.Lattitude, s.Longitude })
                .SingleOrDefaultAsync(cancellationToken)
                ?? throw new McpException($"Unknown station id {stationId}. Use resolve with kind 'station' to find it.");
            near = (station.Lattitude, station.Longitude);
            stationName = station.Name;
        }

        // The operator as OVDB knows it goes by all its names: OpenStreetMap may spell out what the
        // user calls "NS" ("Nederlandse Spoorwegen").
        var operatorNames = await OperatorNamesAsync(@operator, cancellationToken);
        var found = await OsmLineReader.Guarded(() => osm.SearchLinesAsync(new OsmLineSearch
        {
            Reference = @ref,
            Network = network,
            Operator = @operator,
            OperatorNames = operatorNames,
            RouteType = type,
            Near = near,
            Date = day
        }, userId, cancellationToken));

        // At a station the type says most (the trains first); otherwise nearest first, as the app's
        // own importer lists them.
        var ordered = near != null
            ? found.OrderBy(l => RailRank(l.Route)).ThenBy(l => l.Ref ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Name ?? "", StringComparer.OrdinalIgnoreCase)
            : found.OrderBy(l => l.Lat is { } lat && l.Lon is { } lon
                ? GeometryHelper.distance(lat, lon, OsmLineService.HomeLat, OsmLineService.HomeLon, 'k')
                : double.MaxValue / 10);
        var max = Math.Clamp(limit ?? 25, 1, 100);
        var lines = ordered.Take(max).Select(l => new OsmLineItem
        {
            OsmRelationId = l.Id,
            Name = l.Name,
            Ref = l.Ref,
            From = l.From,
            To = l.To,
            Operator = l.Operator,
            Network = l.Network,
            RouteType = l.Route,
            Colour = l.Colour,
            Service = string.IsNullOrWhiteSpace(l.Service) ? null : l.Service,
            Stops = l.StopCount,
            MapperNote = l.Fixme
        }).ToList();
        // Lines with other numbers between the same two ends and as many stops (NS's 8100–8400, all
        // Amsterdam Centraal – Hoofddorp) call at the same stops: say so, so one stop lookup does for
        // all. Same ends alone is not enough: an express and the stopping service share them.
        foreach (var sameEnds in lines
            .Where(l => !string.IsNullOrWhiteSpace(l.From) && !string.IsNullOrWhiteSpace(l.To) && !string.IsNullOrWhiteSpace(l.Ref) && l.Stops is > 0)
            .GroupBy(l => (From: l.From!.Trim().ToLowerInvariant(), To: l.To!.Trim().ToLowerInvariant(), l.RouteType, l.Stops)))
        {
            var refs = sameEnds.Select(l => l.Ref!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (refs.Count < 2)
            {
                continue;
            }
            foreach (var line in sameEnds)
            {
                line.SameEndsAs = refs.Where(r => !string.Equals(r, line.Ref!.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            }
        }

        var searched = new Dictionary<string, string>();
        void Echo(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                searched[key] = value.Trim();
            }
        }
        Echo("ref", @ref);
        Echo("network", network);
        Echo("operator", operatorNames.Count > 1 ? string.Join(" or ", operatorNames) : @operator);
        Echo("station", stationName == null ? null : $"{stationName} (within {OsmLineService.NearStopMetres} m)");
        Echo("route_type", type?.ToString());
        Echo("date", date);

        var notes = new List<string>();
        if (found.Count > max)
        {
            notes.Add($"Showing {max} of {found.Count}. Narrow with network, operator, route_type or station_id.");
        }
        if (found.Count == 0)
        {
            notes.Add("Nothing matched. ref is exact (\"RE 19\" is not \"RE19\"): try the other spelling, or search by station_id instead.");
        }
        return new OsmFindLinesResult
        {
            Lines = lines,
            Total = found.Count,
            Searched = searched,
            Source = Source,
            Notes = notes.Count > 0 ? notes : null
        };
    }

    [McpServerTool(Name = "osm_line_stops", Title = "Stops of an OpenStreetMap line", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(
        "The stops of one OpenStreetMap line (an osm_relation_id from osm_find_lines), in the order the line calls at them. " +
        "Each stop carries the OVDB station it is (station_id — OVDB only has railway stations, so bus and tram stops have " +
        "none) and whether the user has a visit record there: got_on_off, stopped, visited_undated or no. " +
        "For what the user's trips say about these stations, use line_history.")]
    public async Task<OsmLineStopsResult> LineStops(
        ClaimsPrincipal? user,
        [Description("The relation's id, from osm_find_lines.")] long osm_relation_id,
        [Description("The line as OpenStreetMap had it on this day, YYYY-MM-DD. Slower.")] string? date = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var relation = await reader.RelationAsync(osm_relation_id, date, userId, cancellationToken);
        var (listed, stations) = await reader.MatchDistinctAsync(relation.Stops, cancellationToken, relation);

        var stationIds = stations.Where(s => s != null).Select(s => s!.StationId).Distinct().ToList();
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && stationIds.Contains(v.StationId))
            .ToDictionaryAsync(v => v.StationId, cancellationToken);

        // A station with no visit record where a trip of the user's starts or ends is not new to
        // them, only unmarked. From an index already built only, as resolve does.
        var endsHere = new Dictionary<int, int>();
        var indexWarm = await matcher.IsRouteIndexWarmAsync(cancellationToken);
        if (indexWarm)
        {
            foreach (var stationId in stationIds.Where(id => !visits.ContainsKey(id)))
            {
                var trips = (await matcher.FindStationTripsAsync(userId, stationId, cancellationToken)).Offered;
                var ending = trips.Count(t => t.Evidence == VisitEvidence.RouteEndpoint);
                if (ending > 0)
                {
                    endsHere[stationId] = ending;
                }
            }
        }

        var stops = listed.Select((stop, index) => new OsmStopItem
        {
            Order = index + 1,
            OsmStopId = stop.Id,
            // The OVDB station's own name where the stop is one: OpenStreetMap's name can lead with a
            // city quarter ("Rotes Quartier, Bern" for Bern).
            Name = stations[index]?.StationName ?? OsmLineReader.StopName(stop),
            OsmName = stations[index] is { } station && !SameName(station.StationName, stop) ? OsmLineReader.StopName(stop) : null,
            StationId = stations[index]?.StationId,
            Visited = stations[index] is { } matched
                ? visits.TryGetValue(matched.StationId, out var visit) ? McpLookups.VisitLevel(visit) : "no"
                : null,
            TripsStartingOrEndingHere = stations[index] is { } unmarked ? endsHere.GetValueOrDefault(unmarked.StationId) is > 0 and var n ? n : null : null
        }).ToList();
        var notes = Notes(relation, stops.Count, stationIds.Count) ?? [];
        if (endsHere.Count > 0)
        {
            notes.Add("trips_starting_or_ending_here: no visit record, but a trip of the user's starts or ends at that station. It is not new to them, only unmarked: name it apart.");
        }
        if (!indexWarm && stops.Any(s => s.Visited == "no"))
        {
            notes.Add("OVDB is rebuilding its station index, so trips that start or end at a station without a visit record are not shown; line_history has them.");
        }

        var line = Line(relation);
        // The ends by OVDB's names too, as the stops below are ("Rotterdam, Rotterdam Centraal" is Rotterdam
        // Centraal) — only where both name the same town: a relation's from and to can run the other way
        // round from its list of stops.
        if (stations.Count > 0 && stations[0] is { } first && SameTown(first.StationName, line.From))
        {
            (line.OsmFrom, line.From) = (line.From, first.StationName);
        }
        if (stations.Count > 1 && stations[^1] is { } last && SameTown(last.StationName, line.To))
        {
            (line.OsmTo, line.To) = (line.To, last.StationName);
        }
        return new OsmLineStopsResult
        {
            Line = line,
            Stops = stops,
            OvdbStations = stationIds.Count,
            Source = Source,
            Notes = notes.Count > 0 ? notes : null
        };
    }

    [McpServerTool(Name = "line_history", Title = "The user's history along a line", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(
        "For a line the user is considering (an osm_relation_id from osm_find_lines), or the section between two of its stops: " +
        "each stop in order, with what OVDB knows about the user there. 'visited' is their own record (got_on_off, stopped, " +
        "visited_undated or no). 'trips_by_evidence' counts their trips that reach the station: route_endpoint means a trip " +
        "started or ended there; passed_nearby only means one of their routes runs within 300 m — OVDB cannot tell whether that " +
        "train stopped. This lists facts per stop and does NOT say which stretch of the line the user has ridden: two " +
        "neighbouring stations both reached does not mean the track between them was. Say what is known per station, and " +
        "what is not known. station_history has more on any one station; render_map with subject 'line' draws this.")]
    public async Task<LineHistoryResult> LineHistory(
        ClaimsPrincipal? user,
        [Description("The relation's id, from osm_find_lines.")] long osm_relation_id,
        [Description("First stop of the section: an osm_stop_id from osm_line_stops. Leave out for the whole line.")] long? from_stop = null,
        [Description("Last stop of the section: an osm_stop_id from osm_line_stops.")] long? to_stop = null,
        [Description("The line as OpenStreetMap had it on this day, YYYY-MM-DD. Slower.")] string? date = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var relation = await reader.RelationAsync(osm_relation_id, date, userId, cancellationToken);
        var section = OsmLineReader.Section(relation, from_stop, to_stop);
        if (section.Count > MaxHistoryStops)
        {
            throw new McpException(
                $"This line has {section.Count} stops; at most {MaxHistoryStops} at a time. Give from_stop and to_stop (osm_stop_id from osm_line_stops) for a section.");
        }

        (section, var stations) = await reader.MatchDistinctAsync(section, cancellationToken, relation);
        var stationIds = stations.Where(s => s != null).Select(s => s!.StationId).Distinct().ToList();
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var known = (await facts.ForStationsAsync(userId, stationIds, dutch, null, cancellationToken)).ToDictionary(i => i.Id);

        var stops = section.Select((stop, index) =>
        {
            var item = new LineHistoryStop { Order = index + 1, OsmStopId = stop.Id, Name = OsmLineReader.StopName(stop) };
            if (stations[index] is not { } station || !known.TryGetValue(station.StationId, out var fact))
            {
                return item;
            }
            item.StationId = fact.Id;
            item.OsmName = SameName(fact.Name, stop) ? null : item.Name;
            item.Name = fact.Name;
            item.Visited = fact.Visited;
            item.FirstGotOnOff = fact.Visit?.FirstGotOnOff;
            item.FirstStopped = fact.Visit?.FirstStopped;
            item.Trips = fact.Trips;
            item.TripsByEvidence = fact.TripsByEvidence;
            // Short on purpose: a line has dozens of stops, and station_history has the rest.
            item.LatestTrip = fact.LatestTrip is { } trip
                ? new LineHistoryTrip { TripId = trip.TripId, Date = trip.Date, Route = trip.Route, Evidence = trip.Evidence }
                : null;
            item.OtherModesNearby = fact.OtherModesNearby;
            return item;
        }).ToList();

        // Counted per station, not per stop: a line that calls twice at one station has one station there.
        var perStation = stops.Where(s => s.StationId != null).GroupBy(s => s.StationId).Select(g => g.First()).ToList();
        var notes = Notes(relation, stops.Count, stationIds.Count) ?? [];
        notes.Add("Facts per station only. Whether the track between two stations was ridden is not recorded: do not infer it.");
        if (stops.Any(s => s.OtherModesNearby != null))
        {
            notes.Add(StationFacts.OtherModesNote);
        }

        return new LineHistoryResult
        {
            Line = Line(relation),
            Section = from_stop == null && to_stop == null ? null : $"{OsmLineReader.StopName(section[0])} – {OsmLineReader.StopName(section[^1])}",
            Stops = stops,
            Summary = new LineHistorySummary
            {
                Stops = stops.Count,
                OvdbStations = perStation.Count,
                GotOnOff = perStation.Count(s => s.Visited == VisitLevels.GotOnOff),
                Stopped = perStation.Count(s => s.Visited == VisitLevels.Stopped),
                VisitedUndated = Positive(perStation.Count(s => s.Visited == VisitLevels.Undated)),
                NotVisitedButATripReaches = perStation.Count(s => s.Visited == "no" && s.Trips > 0),
                NoRecord = perStation.Count(s => s.Visited == "no" && s.Trips == 0)
            },
            Evidence = StationEvidence.Explanation,
            Source = Source,
            Notes = notes
        };
    }

    // ---- shared ----------------------------------------------------------------------------------

    /// <summary>Two different spellings that start with the same word: "Langnau i.E." and "Langnau im Emmental".</summary>
    internal static bool SameTown(string station, string? osm)
    {
        static string FirstWord(string name) => NameMatch.Fold(name).Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (string.IsNullOrWhiteSpace(osm) || string.Equals(station, osm.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var word = FirstWord(station);
        return word.Length >= 3 && word == FirstWord(osm);
    }

    public static OsmLineInfo Line(OsmRelationData relation)
    {
        string? Tag(string key) => relation.Tags.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;
        return new OsmLineInfo
        {
            OsmRelationId = relation.Id,
            Name = Tag("name"),
            Ref = Tag("ref"),
            From = Tag("from"),
            To = Tag("to"),
            Operator = Tag("operator"),
            Network = Tag("network"),
            RouteType = Tag("route"),
            Link = $"https://www.openstreetmap.org/relation/{relation.Id}"
        };
    }

    private static bool SameName(string stationName, OsmStop stop) =>
        string.Equals(stationName, stop.Name, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(stationName, stop.FriendlyName, StringComparison.OrdinalIgnoreCase);

    private static List<string>? Notes(OsmRelationData relation, int stops, int stations)
    {
        var notes = new List<string>();
        if (stations == 0)
        {
            notes.Add("None of these stops is an OVDB station: OVDB only has railway stations, so there is no visit history for a bus, tram or metro line's stops.");
        }
        else if (stations < stops)
        {
            notes.Add("Stops without station_id are not in OVDB's station list (it only has railway stations): nothing is known about the user there.");
        }
        if (relation.Tags.TryGetValue("fixme", out var fixme) && !string.IsNullOrWhiteSpace(fixme))
        {
            notes.Add($"OpenStreetMap mappers flagged this line as incomplete: \"{fixme}\".");
        }
        return notes.Count > 0 ? notes : null;
    }

    private static OSMRouteType? ParseRouteType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var name = value.Trim().ToLowerInvariant().Replace(' ', '_');
        return RouteTypes.Contains(name)
            ? System.Enum.Parse<OSMRouteType>(name)
            : throw new McpException($"route_type must be one of: {string.Join(", ", RouteTypes)}.");
    }

    /// <summary>
    /// The operator asked for, and the other names OVDB has for it when it is one of OVDB's
    /// operators by one of its names: "NS" gives NS and Nederlandse Spoorwegen. Just the name
    /// asked for otherwise; empty without one.
    /// </summary>
    private async Task<List<string>> OperatorNamesAsync(string? name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return [];
        }
        var asked = name.Trim();
        var all = await dbContext.Operators.AsNoTracking().Select(o => o.Names).ToListAsync(cancellationToken);
        var names = new List<string> { asked };
        foreach (var operatorNames in all.Where(n => n != null && n.Any(x => string.Equals(x?.Trim(), asked, StringComparison.OrdinalIgnoreCase))))
        {
            names.AddRange(operatorNames.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()));
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int RailRank(string? route)
    {
        var rank = Array.IndexOf(RailFirst, route ?? "");
        return rank < 0 ? RailFirst.Length : rank;
    }

    private static int? Positive(int value) => value > 0 ? value : null;
}

public sealed class OsmFindLinesResult
{
    public List<OsmLineItem> Lines { get; set; } = [];
    /// <summary>How many matched, before the limit.</summary>
    public int Total { get; set; }
    /// <summary>The search as run.</summary>
    public Dictionary<string, string> Searched { get; set; } = [];
    public string Source { get; set; } = "";
    public List<string>? Notes { get; set; }
}

public sealed class OsmLineItem
{
    public long OsmRelationId { get; set; }
    public string? Name { get; set; }
    public string? Ref { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Operator { get; set; }
    public string? Network { get; set; }
    public string? RouteType { get; set; }
    public string? Colour { get; set; }
    /// <summary>OpenStreetMap's <c>service</c> tag: commuter, regional, long_distance, high_speed, night… — which trains stop most.</summary>
    public string? Service { get; set; }
    /// <summary>How many stops the line lists in OpenStreetMap: an express and the stopping service on the same ends differ here.</summary>
    public int? Stops { get; set; }
    /// <summary>Other lines in this result between the same two ends, the same way, with as many stops: one stop lookup does for them all.</summary>
    public List<string>? SameEndsAs { get; set; }
    /// <summary>The relation's <c>fixme</c> tag: what its mappers say is wrong or missing.</summary>
    public string? MapperNote { get; set; }
}

public sealed class OsmLineInfo
{
    public long OsmRelationId { get; set; }
    public string? Name { get; set; }
    public string? Ref { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    /// <summary>OpenStreetMap's from, where From is the OVDB station's name instead.</summary>
    public string? OsmFrom { get; set; }
    /// <summary>OpenStreetMap's to, where To is the OVDB station's name instead.</summary>
    public string? OsmTo { get; set; }
    public string? Operator { get; set; }
    public string? Network { get; set; }
    public string? RouteType { get; set; }
    public string? Link { get; set; }
}

public sealed class OsmLineStopsResult
{
    public OsmLineInfo Line { get; set; } = new();
    public List<OsmStopItem> Stops { get; set; } = [];
    /// <summary>How many of the stops are stations OVDB has.</summary>
    public int OvdbStations { get; set; }
    public string Source { get; set; } = "";
    public List<string>? Notes { get; set; }
}

public sealed class OsmStopItem
{
    public int Order { get; set; }
    public long OsmStopId { get; set; }
    /// <summary>The OVDB station's name where the stop is one, else OpenStreetMap's.</summary>
    public string Name { get; set; } = "";
    /// <summary>OpenStreetMap's name for the stop, where it differs from the OVDB station's.</summary>
    public string? OsmName { get; set; }
    /// <summary>The OVDB station this stop is; absent when it is none.</summary>
    public int? StationId { get; set; }
    /// <summary>The user's own visit record; absent when the stop is not an OVDB station.</summary>
    public string? Visited { get; set; }
    /// <summary>With no visit record: the user's trips that start or end at this station. Not new to them, only unmarked.</summary>
    public int? TripsStartingOrEndingHere { get; set; }
}

public sealed class LineHistoryResult
{
    public OsmLineInfo Line { get; set; } = new();
    public string? Section { get; set; }
    public List<LineHistoryStop> Stops { get; set; } = [];
    public LineHistorySummary Summary { get; set; } = new();
    /// <summary>What the evidence levels mean.</summary>
    public string Evidence { get; set; } = "";
    public string Source { get; set; } = "";
    public List<string>? Notes { get; set; }
}

public sealed class LineHistoryStop
{
    public int Order { get; set; }
    public long OsmStopId { get; set; }
    /// <summary>The OVDB station's name where the stop is one, else OpenStreetMap's.</summary>
    public string Name { get; set; } = "";
    /// <summary>OpenStreetMap's name for the stop, where it differs from the OVDB station's.</summary>
    public string? OsmName { get; set; }
    public int? StationId { get; set; }
    public string? Visited { get; set; }
    public string? FirstGotOnOff { get; set; }
    public string? FirstStopped { get; set; }
    /// <summary>The user's trips whose route reaches the station, whatever the evidence.</summary>
    public int? Trips { get; set; }
    public Dictionary<string, int>? TripsByEvidence { get; set; }
    public LineHistoryTrip? LatestTrip { get; set; }
    public int? OtherModesNearby { get; set; }
}

public sealed class LineHistoryTrip
{
    public int TripId { get; set; }
    public string Date { get; set; } = "";
    public string Route { get; set; } = "";
    public string Evidence { get; set; } = "";
}

/// <summary>Stations counted once each, by what is known. The last two are the stations without a visit record.</summary>
public sealed class LineHistorySummary
{
    public int Stops { get; set; }
    public int OvdbStations { get; set; }
    public int GotOnOff { get; set; }
    public int Stopped { get; set; }
    public int? VisitedUndated { get; set; }
    /// <summary>No visit record, but a trip of the user's starts, ends or passes there.</summary>
    public int NotVisitedButATripReaches { get; set; }
    /// <summary>No visit record and no trip anywhere near.</summary>
    public int NoRecord { get; set; }
}
