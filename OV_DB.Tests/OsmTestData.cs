#nullable disable
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using OV_DB.Services;

namespace OV_DB.Tests;

/// <summary>Overpass, answered from memory: records what was asked and never touches the network.</summary>
internal sealed class FakeOverpass : IOverpassService
{
    public List<string> Queries { get; } = [];
    /// <summary>The body to answer a query with; null is "no endpoint answered".</summary>
    public Func<string, string> Answer { get; set; } = _ => null;

    public Task<string> QueryAsync(string query, CancellationToken cancellationToken = default)
    {
        Queries.Add(query);
        return Task.FromResult(Answer(query));
    }
}

internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// An OpenStreetMap line laid over the MCP test data: "RE 99" from Dieren to Hengelo, calling at
/// stations the test user knows in every way there is — and at one stop OVDB has no station for.
/// </summary>
internal static class OsmTestData
{
    public const long Relation = 4242;
    /// <summary>The same line as mapped without its track: stops only.</summary>
    public const long TracklessRelation = 4243;

    public const long DierenStop = 101;        // visited: a train stopped there
    public const long ZutphenStop = 102;       // got on or off
    public const long VordenStop = 103;        // not an OVDB station
    public const long LichtenvoordeStop = 104; // no visit, but one of the user's routes passes
    public const long WinterswijkStop = 105;   // got on or off
    public const long HengeloStop = 106;       // nothing known at all

    private static readonly (long Id, string Name, double Lat, double Lon, string Town)[] Stops =
    [
        (DierenStop, "Dieren", 52.045, 6.103, null),
        (ZutphenStop, "Zutphen", 52.145, 6.194, "Zutphen"),
        (VordenStop, "Station", 52.105, 6.31, "Vorden"),
        (LichtenvoordeStop, "Lichtenvoorde-Groenlo", 51.99, 6.57, null),
        (WinterswijkStop, "Winterswijk", 51.968, 6.716, null),
        (HengeloStop, "Hengelo", 52.262, 6.794, null)
    ];

    /// <summary>Track nodes per leg; five legs, each with both its end nodes, make <see cref="TrackPoints"/>.</summary>
    private const int StepsPerLeg = 30;
    public const int TrackPoints = 5 * (StepsPerLeg + 1);

    public static OsmLineService Service(FakeOverpass overpass, TimeProvider clock = null) =>
        new(new MemoryCache(new MemoryCacheOptions { SizeLimit = 100_000 }), overpass, NullLogger<OsmLineService>.Instance, clock ?? TimeProvider.System);

    /// <summary>An Overpass that knows the test relation and one search result per id given.</summary>
    public static FakeOverpass Overpass(params (long Id, string Ref, string Route, string From, string To)[] found) =>
        OverpassWithStops(found.Select(l => (l.Id, l.Ref, l.Route, l.From, l.To, 3)).ToArray());

    /// <summary>The same, with each line's number of stops given (its stop members).</summary>
    public static FakeOverpass OverpassWithStops(params (long Id, string Ref, string Route, string From, string To, int Stops)[] found) => new()
    {
        Answer = query => query.Contains($"relation({Relation})") ? RelationJson()
            : query.Contains($"relation({TracklessRelation})") ? RelationJson(track: false)
            : query.Contains("relation(") && !query.Contains("relation(b") ? """{"elements":[]}"""
            : SearchJson(found)
    };

    public static string SearchJson(params (long Id, string Ref, string Route, string From, string To)[] found) =>
        SearchJson(found.Select(l => (l.Id, l.Ref, l.Route, l.From, l.To, 3)).ToArray());

    public static string SearchJson(params (long Id, string Ref, string Route, string From, string To, int Stops)[] found) =>
        JsonConvert.SerializeObject(new
        {
            elements = found.Select(line => new
            {
                // A stop position and a platform per stop, and a way of track: what "out body" lists.
                members = Enumerable.Range(0, line.Stops)
                    .SelectMany(i => new object[]
                    {
                        new { type = "node", @ref = line.Id * 100 + i, role = "stop" },
                        new { type = "node", @ref = line.Id * 100 + 50 + i, role = "platform" }
                    })
                    .Append(new { type = "way", @ref = line.Id * 100 + 99, role = "" })
                    .ToArray(),
                type = "relation",
                id = line.Id,
                tags = new Dictionary<string, string>
                {
                    ["type"] = "route",
                    ["route"] = line.Route,
                    ["ref"] = line.Ref,
                    ["from"] = line.From,
                    ["to"] = line.To,
                    ["name"] = $"{line.Ref}: {line.From} => {line.To}",
                    ["operator"] = "Arriva",
                    ["network"] = "Achterhoek"
                },
                center = new { lat = 52.0 + line.Id / 1000.0, lon = 6.4 }
            })
        });

    /// <summary>
    /// The relation as Overpass returns it for the importer's query: stop nodes, a platform beside
    /// one of them, the track as one way per leg (every other one drawn backwards, as mappers do),
    /// and the towns the stops lie in.
    /// </summary>
    public static string RelationJson(bool track = true)
    {
        var elements = new List<object>();
        var members = new List<object>();
        long trackNode = 1000;
        long wayId = 500;

        foreach (var stop in Stops)
        {
            elements.Add(new { type = "node", id = stop.Id, lat = stop.Lat, lon = stop.Lon, tags = new Dictionary<string, string> { ["name"] = stop.Name, ["public_transport"] = "stop_position" } });
            members.Add(new { type = "node", @ref = stop.Id, role = "stop" });
            if (stop.Id == ZutphenStop)
            {
                // The platform of the same station: one stop to a traveller, two members to OpenStreetMap.
                elements.Add(new { type = "node", id = 900L, lat = stop.Lat + 0.0002, lon = stop.Lon, tags = new Dictionary<string, string> { ["name"] = stop.Name, ["public_transport"] = "platform" } });
                members.Add(new { type = "node", @ref = 900L, role = "platform" });
            }
        }

        for (var leg = 0; track && leg + 1 < Stops.Length; leg++)
        {
            var (from, to) = (Stops[leg], Stops[leg + 1]);
            var nodes = new List<long>();
            for (var step = 0; step <= StepsPerLeg; step++)
            {
                // Legs share their end nodes, as connected ways do.
                var id = step == 0 && leg > 0 ? trackNode : ++trackNode;
                if (step > 0 || leg == 0)
                {
                    elements.Add(new { type = "node", id, lat = from.Lat + (to.Lat - from.Lat) * step / (double)StepsPerLeg, lon = from.Lon + (to.Lon - from.Lon) * step / (double)StepsPerLeg });
                }
                nodes.Add(id);
            }
            if (leg % 2 == 1)
            {
                nodes.Reverse();
            }
            elements.Add(new { type = "way", id = ++wayId, nodes });
            members.Add(new { type = "way", @ref = wayId, role = "" });
        }

        elements.Add(new
        {
            type = "relation",
            id = track ? Relation : TracklessRelation,
            members,
            tags = new Dictionary<string, string>
            {
                ["type"] = "route",
                ["route"] = "train",
                ["ref"] = "RE 99",
                ["from"] = "Dieren",
                ["to"] = "Hengelo",
                ["name"] = "RE 99 Dieren - Hengelo",
                ["operator"] = "Arriva",
                ["network"] = "Achterhoek",
                ["colour"] = "#00a0e0"
            }
        });

        // What the query's is_in part adds: the town of each stop, as an element with the stop's id.
        foreach (var stop in Stops.Where(s => s.Town != null))
        {
            elements.Add(new { type = "node", id = stop.Id, tags = new Dictionary<string, string> { ["is_in"] = stop.Town } });
        }
        return JsonConvert.SerializeObject(new { elements });
    }
}
