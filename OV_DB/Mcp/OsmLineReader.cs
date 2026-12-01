#nullable enable
using ModelContextProtocol;
using OV_DB.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp;

/// <summary>
/// Reading an OpenStreetMap line for a tool: the lookup with its failures turned into messages a
/// model can act on, the section between two stops, and which OVDB station each stop is. Shared by
/// the OSM tools and the diagram of a line.
/// </summary>
public class OsmLineReader(IOsmLineService osm, IStationTripMatcher matcher)
{
    /// <summary>The stops of a section, by the ids of its two end stops; both or neither.</summary>
    public static IReadOnlyList<OsmStop> Section(OsmRelationData relation, long? fromStop, long? toStop)
    {
        if (fromStop == null && toStop == null)
        {
            return relation.Stops;
        }
        if (fromStop == null || toStop == null)
        {
            throw new McpException("Give both from_stop and to_stop for a section, or neither for the whole line.");
        }
        foreach (var id in new[] { fromStop.Value, toStop.Value })
        {
            if (relation.Stops.All(s => s.Id != id))
            {
                throw new McpException($"{id} is not a stop of this line. osm_line_stops lists its stops with their osm_stop_id.");
            }
        }
        return OsmLineService.SectionStops(relation, fromStop.Value, toStop.Value);
    }

    /// <param name="counted">
    /// False when applying a change the user already approved: the line was looked up for its
    /// preview, and running into the lookup limit then would make the approval fail.
    /// </param>
    public async Task<OsmRelationData> RelationAsync(long relationId, string? date, int userId, CancellationToken cancellationToken, bool counted = true)
    {
        if (relationId <= 0)
        {
            throw new McpException("osm_relation_id must be a relation id from osm_find_lines.");
        }
        var day = OsmDate(date);
        var lookup = await Guarded<OsmLookup<OsmRelationData>?>(async () =>
        {
            var answer = await osm.GetRelationAsync(relationId, day, counted ? userId : null, cancellationToken);
            return answer.Status == OsmLookupStatus.Unreachable ? null : answer;
        });
        if (!lookup!.Value.IsFound)
        {
            throw new McpException(
                $"OpenStreetMap has no relation {relationId}" + (day == null ? "." : " on that date.") + " Use osm_find_lines to find the line.");
        }
        var relation = lookup.Value.Value;
        if (relation.Stops.Count == 0)
        {
            throw new McpException(
                $"Relation {relationId} has no stops in OpenStreetMap, so there is nothing to compare with the user's stations. " +
                "It may be a route without mapped stops, or not a public-transport route.");
        }
        return relation;
    }

    /// <summary>The section (or the whole line) as the importer reads it, track included.</summary>
    public Models.OSMLineDTO ReadSection(OsmRelationData relation, long? fromStop, long? toStop) =>
        // An id no stop has means "the whole line" to the importer's own section reader.
        osm.ReadSection(relation, fromStop ?? -1, toStop ?? -1);

    /// <summary>
    /// The OVDB station each stop is, or null: same length and order as the stops. OVDB has railway
    /// stations only, so on a tram, bus or ferry line a stop is a station only right next to it
    /// (120 m) or by the same name: "Hammer Dorfstraße" is not Düsseldorf-Hamm.
    /// </summary>
    public async Task<IReadOnlyList<StationCandidate?>> MatchAsync(IReadOnlyList<OsmStop> stops, CancellationToken cancellationToken, OsmRelationData? relation = null) =>
        await matcher.MatchEachStopAsync(stops.Select(s => new StopPoint(s.Name ?? "", s.Lat, s.Lon)).ToList(), cancellationToken,
            IsStreetMode(relation?.Tags.GetValueOrDefault("route")) ? StreetStopMetres : null);

    /// <summary>
    /// The stops with their stations, each stop listed once. Some relations list a stop again: the
    /// same node twice, or after their stops all the platforms of the big stations ("Lyon Part-Dieu"
    /// a dozen times, matched once and the rest left without a station). Left out: a node already
    /// listed; a stop without a station named like a stop that has one, or like the stop just before
    /// it; a station already listed. A circle line keeps its last stop where it began.
    /// </summary>
    public async Task<(IReadOnlyList<OsmStop> Stops, IReadOnlyList<StationCandidate?> Stations)> MatchDistinctAsync(
        IReadOnlyList<OsmStop> stops, CancellationToken cancellationToken, OsmRelationData? relation = null) =>
        Distinct(stops, await MatchAsync(stops, cancellationToken, relation));

    public static (IReadOnlyList<OsmStop> Stops, IReadOnlyList<StationCandidate?> Stations) Distinct(
        IReadOnlyList<OsmStop> stops, IReadOnlyList<StationCandidate?> stations)
    {
        static string Key(string? name) => NameMatch.Fold(name ?? "").Trim().ToLowerInvariant();
        var stationNames = new HashSet<string>();
        for (var i = 0; i < stops.Count; i++)
        {
            if (stations[i] is { } station)
            {
                stationNames.Add(Key(station.StationName));
                stationNames.Add(Key(stops[i].Name));
                stationNames.Add(Key(StopName(stops[i])));
            }
        }
        stationNames.Remove("");
        var firstStation = stations.FirstOrDefault(s => s != null)?.StationId;
        var nodes = new HashSet<long>();
        var listed = new HashSet<int>();
        var keptStops = new List<OsmStop>();
        var keptStations = new List<StationCandidate?>();
        for (var i = 0; i < stops.Count; i++)
        {
            var last = i == stops.Count - 1;
            if (!nodes.Add(stops[i].Id) && !(last && stops[i].Id == stops[0].Id))
            {
                continue;
            }
            if (stations[i] is { } station)
            {
                var circleEnd = last && station.StationId == firstStation;
                if (!listed.Add(station.StationId) && !circleEnd)
                {
                    continue;
                }
            }
            else if (stationNames.Contains(Key(stops[i].Name)) || stationNames.Contains(Key(StopName(stops[i])))
                || keptStops.Count > 0 && keptStations[^1] == null && Key(StopName(keptStops[^1])) == Key(StopName(stops[i])))
            {
                // Named like a station, or like the stop just before it (its platform for the other direction).
                continue;
            }
            keptStops.Add(stops[i]);
            keptStations.Add(stations[i]);
        }
        return (keptStops, keptStations);
    }

    /// <summary>How close a tram, bus or ferry stop must be to a railway station whose name it does not share.</summary>
    public const double StreetStopMetres = 120.0;

    private static bool IsStreetMode(string? route) =>
        route is "tram" or "bus" or "trolleybus" or "minibus" or "share_taxi" or "ferry" or "coach";

    /// <summary>Runs an OpenStreetMap lookup; its two expected failures become messages the model can act on.</summary>
    public static async Task<T> Guarded<T>(Func<Task<T>> lookup)
    {
        T result;
        try
        {
            result = await lookup();
        }
        catch (OsmLookupLimitException limit)
        {
            throw new McpException(limit.Message + " Lookups already made are remembered for 35 minutes and cost nothing to repeat.");
        }
        return result ?? throw new McpException("OpenStreetMap could not be reached just now. Try again in a minute.");
    }

    public static string StopName(OsmStop stop) => string.IsNullOrWhiteSpace(stop.FriendlyName) ? stop.Name ?? "" : stop.FriendlyName;

    /// <summary>Noon UTC of the day: "as it was that day" wherever the line is.</summary>
    public static DateTime? OsmDate(string? date)
    {
        if (TripQueryService.ParseDay(date, "date") is not { } day)
        {
            return null;
        }
        if (day > DateTime.UtcNow.Date)
        {
            throw new McpException("date is in the future: OpenStreetMap only knows the past. Leave it out for the line as it is now.");
        }
        if (day.Year < 2012)
        {
            throw new McpException("OpenStreetMap's history for this kind of lookup starts in September 2012.");
        }
        return DateTime.SpecifyKind(day.AddHours(12), DateTimeKind.Utc);
    }
}
