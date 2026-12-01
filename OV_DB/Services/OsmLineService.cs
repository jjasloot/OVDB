using GeoJSON.Net.Feature;
using GeoJSON.Net.Geometry;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OV_DB.Enum;
using OV_DB.Helpers;
using OV_DB.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Services
{
    public enum OsmLookupStatus
    {
        Found,
        /// <summary>OpenStreetMap answered, and has no such relation.</summary>
        NotFound,
        /// <summary>No Overpass endpoint answered. Never cached.</summary>
        Unreachable
    }

    public readonly record struct OsmLookup<T>(OsmLookupStatus Status, T Value)
    {
        public bool IsFound => Status == OsmLookupStatus.Found;
    }

    /// <summary>
    /// A user spent their uncached OpenStreetMap lookups for this minute. Thrown only for callers
    /// that ask to be limited (the MCP tools); the web importer is not.
    /// </summary>
    public sealed class OsmLookupLimitException(TimeSpan retryAfter)
        : Exception($"OSM lookups are limited to {OsmLineService.LookupsPerMinute} per minute; try again in {Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))} s.")
    {
        public TimeSpan RetryAfter { get; } = retryAfter;
    }

    /// <summary>A stop of a route relation, in the order the relation lists it.</summary>
    public sealed class OsmStop
    {
        public long Id { get; init; }
        /// <summary>The stop's own <c>name</c> tag.</summary>
        public string Name { get; init; }
        /// <summary>The name with its town in front where the name does not already say it.</summary>
        public string FriendlyName { get; init; }
        public string Ref { get; init; }
        public double Lat { get; init; }
        public double Lon { get; init; }
    }

    /// <summary>A route relation as the importer needs it: its tags, its stops and its line, stitched into one.</summary>
    public sealed class OsmRelationData
    {
        public long Id { get; init; }
        public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();
        public IReadOnlyList<OsmStop> Stops { get; init; } = [];
        /// <summary>The member ways in riding order as one list of positions. Never mutate: it is cached.</summary>
        public IReadOnlyList<IPosition> Line { get; init; } = [];
        /// <summary>Set on the cached answer "OpenStreetMap has no such relation".</summary>
        public bool Missing { get; init; }
    }

    /// <summary>What to look for with <see cref="IOsmLineService.SearchLinesAsync"/>. At least one of reference, network or near.</summary>
    public sealed record OsmLineSearch
    {
        /// <summary>The line's <c>ref</c>, exactly.</summary>
        public string Reference { get; init; }
        /// <summary>Part of the <c>network</c> tag, any case.</summary>
        public string Network { get; init; }
        /// <summary>Part of the <c>operator</c> tag, any case.</summary>
        public string Operator { get; init; }
        /// <summary>Instead of <see cref="Operator"/>: any of these names, each a part of the tag ("NS" or "Nederlandse Spoorwegen").</summary>
        public IReadOnlyList<string> OperatorNames { get; init; }
        public OSMRouteType? RouteType { get; init; }
        /// <summary>Only lines with a stop or platform within <see cref="OsmLineService.NearStopMetres"/> of this point.</summary>
        public (double Lat, double Lon)? Near { get; init; }
        /// <summary>The map as it was at this moment (Overpass attic data).</summary>
        public DateTime? Date { get; init; }
    }

    /// <summary>A route relation found by a search: tags only.</summary>
    public sealed record OsmLineSummary(
        long Id, string Name, string Ref, string From, string To, string Operator, string Network,
        string Colour, string Route, string Fixme, double? Lat, double? Lon, string Service = null, int? StopCount = null);

    public interface IOsmLineService
    {
        /// <summary>Route relations with this <c>ref</c>, nearest the Netherlands first. Null when OpenStreetMap could not be reached.</summary>
        Task<List<OSMLineDTO>> FindLinesAsync(string reference, OSMRouteType? routeType, string network, DateTime? dateTime, CancellationToken cancellationToken = default);
        /// <summary>Route relations of a network, by name. Null when OpenStreetMap could not be reached.</summary>
        Task<List<OSMLineDTO>> FindNetworkLinesAsync(string network, DateTime? dateTime, CancellationToken cancellationToken = default);
        /// <summary>
        /// Route relations by any mix of ref, network, operator, type and a place they call at.
        /// Null when OpenStreetMap could not be reached.
        /// </summary>
        /// <param name="limitedUserId">Count an uncached lookup against this user's budget; null for no limit.</param>
        /// <exception cref="OsmLookupLimitException">The user's budget for this minute is spent.</exception>
        Task<List<OsmLineSummary>> SearchLinesAsync(OsmLineSearch search, int? limitedUserId = null, CancellationToken cancellationToken = default);
        /// <summary>One route relation with its stops and line.</summary>
        /// <inheritdoc cref="SearchLinesAsync" path="/param"/>
        /// <exception cref="OsmLookupLimitException">The user's budget for this minute is spent.</exception>
        Task<OsmLookup<OsmRelationData>> GetRelationAsync(long id, DateTime? dateTime, int? limitedUserId = null, CancellationToken cancellationToken = default);
        /// <summary>The relation's stops as the importer's stop pickers list them.</summary>
        List<OSMLineStop> ListStops(OsmRelationData relation);
        /// <summary>
        /// The relation cut to the section between two of its stops (by OSM id), with the line as
        /// GeoJSON. With unknown stops: the whole relation.
        /// </summary>
        OSMLineDTO ReadSection(OsmRelationData relation, long from, long to);
    }

    /// <summary>
    /// Finding public transport lines in OpenStreetMap and reading one: the Overpass queries, the
    /// parsing of a route relation into stops and one stitched line, and cutting that to a section.
    /// Shared by the web importer (<see cref="Controllers.ImporterController"/>) and the MCP tools.
    /// </summary>
    public class OsmLineService(
        [FromKeyedServices("OsmCache")] IMemoryCache cache,
        IOverpassService overpassService,
        ILogger<OsmLineService> logger,
        TimeProvider timeProvider) : IOsmLineService
    {
        /// <summary>
        /// Uncached lookups a limited caller gets per minute. Not against abuse but against an
        /// agent that asks for every line of a network one by one; cache hits are free.
        /// </summary>
        public const int LookupsPerMinute = 6;
        private static readonly TimeSpan LimitWindow = TimeSpan.FromMinutes(1);
        public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(35);

        /// <summary>
        /// How far a line's stop or platform may be from a station to count as calling there. A
        /// large station is half a kilometre end to end, and its node sits somewhere in the middle.
        /// </summary>
        public const int NearStopMetres = 500;

        /// <summary>Where "nearest first" is measured from when the search names no place: the middle of the Netherlands.</summary>
        public const double HomeLat = 52.228936, HomeLon = 5.321492;

        private readonly ConcurrentDictionary<int, Queue<DateTimeOffset>> _lookups = new();

        public async Task<List<OSMLineDTO>> FindLinesAsync(string reference, OSMRouteType? routeType, string network, DateTime? dateTime, CancellationToken cancellationToken = default)
        {
            var key = reference + "|" + routeType.ToString() + "|" + network + "|" + (dateTime.HasValue ? dateTime.Value.ToString("o") : "");
            return await CachedAsync(key, null, async entry =>
            {
                var lines = await CreateRoutesListAsync(reference, routeType, network, dateTime, cancellationToken);
                entry.SetSize(lines?.Count ?? 1);
                return lines;
            });
        }

        public async Task<List<OSMLineDTO>> FindNetworkLinesAsync(string network, DateTime? dateTime, CancellationToken cancellationToken = default)
        {
            var key = "network" + "|" + network + "|" + (dateTime.HasValue ? dateTime.Value.ToString("o") : "");
            return await CachedAsync(key, null, async entry =>
            {
                var lines = await CreateNetworkRoutesListAsync(network, dateTime, cancellationToken);
                entry.SetSize(lines?.Count ?? 1);
                return lines;
            });
        }

        public async Task<List<OsmLineSummary>> SearchLinesAsync(OsmLineSearch search, int? limitedUserId = null, CancellationToken cancellationToken = default)
        {
            var query = BuildSearchQuery(search);
            return await CachedAsync("search|" + query, limitedUserId, async entry =>
            {
                var text = await overpassService.QueryAsync(query, cancellationToken);
                if (text == null)
                {
                    return null;
                }
                var found = JsonConvert.DeserializeObject<OsmLinesList>(text)?.Elements ?? [];
                // The member nodes come after the relations, with their tags: the names of the stops.
                var names = found.Where(e => e.Type == "node" && e.Tags != null && e.Tags.ContainsKey("name"))
                    .GroupBy(e => e.Id)
                    .ToDictionary(g => g.Key, g => g.First().Tags["name"]);
                var lines = found
                    .Where(l => l.Type is null or "relation" && l.Tags != null)
                    .Select(l => new OsmLineSummary(
                        l.Id,
                        l.Tags.GetValueOrDefault("name"),
                        l.Tags.GetValueOrDefault("ref"),
                        l.Tags.GetValueOrDefault("from"),
                        l.Tags.GetValueOrDefault("to"),
                        l.Tags.GetValueOrDefault("operator"),
                        l.Tags.GetValueOrDefault("network"),
                        l.Tags.GetValueOrDefault("colour"),
                        l.Tags.GetValueOrDefault("route"),
                        l.Tags.GetValueOrDefault("fixme"),
                        l.Center?.Lat,
                        l.Center?.Lon,
                        l.Tags.GetValueOrDefault("service"),
                        StopCount(l.Members, names)))
                    .ToList();
                entry.SetSize(Math.Max(1, lines.Count));
                return lines;
            });
        }

        public async Task<OsmLookup<OsmRelationData>> GetRelationAsync(long id, DateTime? dateTime, int? limitedUserId = null, CancellationToken cancellationToken = default)
        {
            var key = id + "|" + (dateTime.HasValue ? dateTime.Value.ToString("o") : "");
            var relation = await CachedAsync(key, limitedUserId, async entry =>
            {
                var text = await overpassService.QueryAsync(RelationQuery(id, dateTime), cancellationToken);
                if (text == null)
                {
                    return null;
                }
                var osm = JsonConvert.DeserializeObject<OSM>(text);
                // Size by element count so a few huge international routes can't pin
                // hundreds of megabytes; the cache evicts older entries past its limit.
                entry.SetSize(Math.Max(1, osm?.Elements?.Count ?? 1));
                return Parse(osm);
            });
            if (relation == null)
            {
                return new OsmLookup<OsmRelationData>(OsmLookupStatus.Unreachable, null);
            }
            return relation.Missing
                ? new OsmLookup<OsmRelationData>(OsmLookupStatus.NotFound, null)
                : new OsmLookup<OsmRelationData>(OsmLookupStatus.Found, relation);
        }

        public List<OSMLineStop> ListStops(OsmRelationData relation) =>
            relation.Stops.Select(s => new OSMLineStop { Id = s.Id, Name = s.FriendlyName, Ref = s.Ref }).ToList();

        public OSMLineDTO ReadSection(OsmRelationData relation, long from, long to)
        {
            var tags = relation.Tags;
            var stops = relation.Stops;
            var oneList = relation.Line;

            var element = new OSMLineDTO();
            if (tags.ContainsKey("name"))
                element.Name = tags["name"];
            if (tags.ContainsKey("description"))
                element.Description = tags["description"];
            if (tags.ContainsKey("from"))
                element.From = tags["from"];
            element.Id = relation.Id;
            if (tags.ContainsKey("network"))
                element.Network = tags["network"];
            if (tags.ContainsKey("operator"))
                element.Operator = tags["operator"];
            if (tags.ContainsKey("to"))
                element.To = tags["to"];
            if (tags.ContainsKey("ref"))
                element.Ref = tags["ref"];
            if (tags.ContainsKey("fixme"))
                element.PotentialErrors = tags["fixme"];
            if (tags.ContainsKey("colour"))
                element.Colour = tags["colour"];
            if (tags.ContainsKey("ref") && tags.ContainsKey("from") && tags.ContainsKey("to"))
            {
                element.Name = tags["ref"] + ": " + tags["from"] + " => " + tags["to"];
            }

            var fromStop = stops.FirstOrDefault(s => s.Id == from);
            var toStop = stops.LastOrDefault(s => s.Id == to);
            if (fromStop == null || toStop == null)
            {
                element.GeoJson = CoordsToGeoJson(oneList);
                // Nothing was clipped, so the whole calling pattern applies.
                element.Stops = ToStopDtos(stops);
                return element;
            }
            if (tags.ContainsKey("ref"))
            {
                element.Name = tags["ref"] + ": " + fromStop.FriendlyName + " => " + toStop.FriendlyName;
            }

            // Only the stops on the section actually being imported: the relation may run far past
            // both ends of the journey, and stations beyond it were not called at by this trip.
            element.Stops = ToStopDtos(SectionStops(relation, from, to));

            var min = double.MaxValue;
            IPosition minPosition = null;
            foreach (var s in oneList.Take(oneList.Count - 20))
            {
                var distance = GeometryHelper.distance(s.Latitude, s.Longitude, fromStop.Lat, fromStop.Lon, 'k');
                if (distance < min)
                {
                    min = distance;
                    minPosition = s;
                }
            }
            var toMin = double.MaxValue;
            IPosition toMinPosition = null;
            foreach (var s in oneList.Reverse())
            {
                var distance = GeometryHelper.distance(s.Latitude, s.Longitude, toStop.Lat, toStop.Lon, 'k');
                if (distance < toMin)
                {
                    toMin = distance;
                    toMinPosition = s;
                }
            }

            var positions = oneList.ToList();
            var startIndex = positions.IndexOf(minPosition);
            var toIndex = positions.LastIndexOf(toMinPosition);

            if (fromStop.Id == stops[0].Id && startIndex < 20)
                startIndex = 0;

            if (toStop.Id == stops[^1].Id && toIndex > positions.Count - 20)
                toIndex = positions.Count - 1;

            if (toIndex == startIndex)
            {
                return element;
            }
            var reverseFromToOrder = false;
            if (startIndex > toIndex)
            {
                (startIndex, toIndex) = (toIndex, startIndex);
                reverseFromToOrder = true;

                if (tags.ContainsKey("ref"))
                {
                    element.Name = tags["ref"] + ": " + toStop.FriendlyName + " => " + fromStop.FriendlyName;
                }
            }

            element.GeoJson = CoordsToGeoJson(positions.Take(toIndex + 1).Skip(startIndex).ToList());
            if (reverseFromToOrder)
            {
                element.From = toStop.FriendlyName;
                element.To = fromStop.FriendlyName;
            }
            else
            {
                element.From = fromStop.FriendlyName;
                element.To = toStop.FriendlyName;
            }
            return element;
        }

        /// <summary>
        /// The stops between two of the relation's stops, both included, in the relation's order.
        /// All of them when either stop is not on the relation.
        /// </summary>
        public static IReadOnlyList<OsmStop> SectionStops(OsmRelationData relation, long from, long to)
        {
            var stops = relation.Stops.ToList();
            var fromStopIndex = stops.FindIndex(s => s.Id == from);
            var toStopIndex = stops.FindLastIndex(s => s.Id == to);
            if (fromStopIndex < 0 || toStopIndex < 0)
            {
                return stops;
            }
            var first = Math.Min(fromStopIndex, toStopIndex);
            var last = Math.Max(fromStopIndex, toStopIndex);
            return stops.GetRange(first, last - first + 1);
        }

        // ---- cache and limit -------------------------------------------------------------------------

        /// <summary>
        /// Thirty-five minutes, sliding: longer than a prepared MCP change lives (thirty), so applying an
        /// imported route reads the same line its preview showed. A null answer means OpenStreetMap could not be reached and is
        /// not kept: the Overpass service already tried every mirror, the next call may fare better.
        /// </summary>
        private async Task<T> CachedAsync<T>(string key, int? limitedUserId, Func<ICacheEntry, Task<T>> create) where T : class
        {
            if (cache.TryGetValue(key, out var hit) && hit is T cached)
            {
                return cached;
            }
            if (limitedUserId is { } userId)
            {
                Spend(userId);
            }
            var value = await cache.GetOrCreateAsync(key, async entry =>
            {
                entry.SetSlidingExpiration(CacheFor);
                entry.SetSize(1);
                return await create(entry);
            });
            if (value == null)
            {
                cache.Remove(key);
            }
            return value;
        }

        private void Spend(int userId)
        {
            var now = timeProvider.GetUtcNow();
            var spent = _lookups.GetOrAdd(userId, _ => new Queue<DateTimeOffset>());
            lock (spent)
            {
                while (spent.Count > 0 && now - spent.Peek() >= LimitWindow)
                {
                    spent.Dequeue();
                }
                if (spent.Count >= LookupsPerMinute)
                {
                    throw new OsmLookupLimitException(spent.Peek() + LimitWindow - now);
                }
                spent.Enqueue(now);
            }
        }

        // ---- queries ---------------------------------------------------------------------------------

        private static string RelationQuery(long id, DateTime? dateTime)
        {
            var query = $"[out:json][timeout:120]";
            if (dateTime != null)
                query += $"[date:\"{dateTime.Value.ToUniversalTime():o}\"]";
            query += $";relation({id.ToString(CultureInfo.InvariantCulture)});";
            query += "(._;>;);out;node(r)->.nodes;.nodes is_in;area._[boundary=administrative][admin_level=10]->.areas;foreach.areas -> .a {  node.nodes(area.a);  convert node ::id = id(), is_in= a.set(t[\"name\"]);  out; }";
            return query;
        }

        /// <summary>The search as Overpass QL. Public for the tests: the query is the contract with Overpass.</summary>
        public static string BuildSearchQuery(OsmLineSearch search)
        {
            var filters = new StringBuilder();
            filters.Append(search.RouteType switch
            {
                null or OSMRouteType.not_specified => "[\"route\"]",
                // Mappers tag a town's trolleybuses (Arnhem's whole city network) apart from its buses,
                // and a tram as light_rail or the other way round: a rider calls them by one name.
                OSMRouteType.bus => "[\"route\"~\"^(bus|trolleybus)$\"]",
                OSMRouteType.tram => "[\"route\"~\"^(tram|light_rail)$\"]",
                // Berlin's and Copenhagen's S-Bahn are mapped as light_rail: a train search misses them otherwise.
                OSMRouteType.train => "[\"route\"~\"^(train|light_rail)$\"]",
                var type => $"[\"route\"=\"{type}\"]"
            });
            if (!string.IsNullOrWhiteSpace(search.Reference))
            {
                filters.Append($"[\"ref\"=\"{QlString(search.Reference.Trim())}\"]");
            }
            if (!string.IsNullOrWhiteSpace(search.Network))
            {
                filters.Append($"[\"network\"~\"{QlString(RegexLiteral(search.Network.Trim()))}\",i]");
            }
            var operatorNames = (search.OperatorNames ?? [])
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (operatorNames.Count > 0)
            {
                filters.Append($"[\"operator\"~\"{QlString(string.Join("|", operatorNames.Select(RegexLiteral)))}\",i]");
            }
            else if (!string.IsNullOrWhiteSpace(search.Operator))
            {
                filters.Append($"[\"operator\"~\"{QlString(RegexLiteral(search.Operator.Trim()))}\",i]");
            }

            var query = new StringBuilder("[out:json][timeout:60]");
            if (search.Date is { } date)
            {
                query.Append($"[date:\"{date.ToUniversalTime():o}\"]");
            }
            query.Append(';');
            if (search.Near is { } near)
            {
                var around = string.Create(CultureInfo.InvariantCulture, $"(around:{NearStopMetres},{near.Lat:0.######},{near.Lon:0.######})");
                const string stops = "[\"public_transport\"~\"^(stop_position|platform)$\"]";
                query.Append($"(node{around}{stops};way{around}{stops};)->.near;");
                query.Append($"(relation(bn.near){filters};relation(bw.near){filters};);");
            }
            else
            {
                query.Append($"relation{filters};");
            }
            // The body too: the member list (ids, no geometry) says how many stops a line has, and
            // the member nodes' tags their names (a station's stop positions share one).
            query.Append("out body center;node(r);out tags;");
            return query.ToString();
        }

        /// <summary>
        /// How many stops a relation lists: its stop positions or its platforms, whichever it has more
        /// of. A stop usually has one of each, but many bus lines map a platform at every stop and a
        /// stop position at only a few. Members with the same name count once: older relations list a
        /// stop position per track at the big stations ("Lyon Part-Dieu" six times). Null without members.
        /// </summary>
        public static int? StopCount(IReadOnlyCollection<Member> members, IReadOnlyDictionary<long, string> names = null)
        {
            if (members == null || members.Count == 0)
            {
                return null;
            }
            int Count(string role) => members
                .Where(m => m.Role != null && m.Role.StartsWith(role, StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Type == TypeEnum.Node && names != null && names.TryGetValue(m.Ref, out var name)
                    ? "name:" + name.Trim().ToLowerInvariant()
                    : "id:" + m.Type + m.Ref)
                .Distinct()
                .Count();
            return Math.Max(Count("stop"), Count("platform"));
        }

        private static string QlString(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

        /// <summary>The text as a regular expression that matches exactly that text.</summary>
        private static string RegexLiteral(string value)
        {
            var escaped = new StringBuilder(value.Length + 8);
            foreach (var character in value)
            {
                if (@"\.[]{}()*+?|^$".Contains(character))
                {
                    escaped.Append('\\');
                }
                escaped.Append(character);
            }
            return escaped.ToString();
        }

        private async Task<List<OSMLineDTO>> CreateNetworkRoutesListAsync(string network, DateTime? dateTime, CancellationToken cancellationToken)
        {
            var query = $"<osm-script output=\"json\" timeout=\"60\"><query type=\"relation\">";
            if (dateTime.HasValue)
                query = $"<osm-script output=\"json\" timeout=\"60\" date=\"{dateTime.Value.ToUniversalTime():o}\"><query type=\"relation\">";
            query += $"<has-kv k=\"network\" modv=\"\" regv=\"" + SecurityElement.Escape(network) + "\"/>";
            query += $"<has-kv k=\"route\"/>";
            query += $"</query><print mode=\"tags\" order=\"quadtile\"/></osm-script>";
            var text = await overpassService.QueryAsync(query, cancellationToken);
            if (text == null)
            {
                return null;
            }

            var lines = JsonConvert.DeserializeObject<OsmLinesList>(text);
            lines.Elements = lines.Elements.OrderBy(e => { if (e.Tags.ContainsKey("name")) return e.Tags["name"]; return ""; }).ToList();
            return lines.Elements.Select(ToLineDto).ToList();
        }

        private async Task<List<OSMLineDTO>> CreateRoutesListAsync(string reference, OSMRouteType? routeType, string network, DateTime? dateTime, CancellationToken cancellationToken)
        {
            var query = $"<osm-script output=\"json\" timeout=\"60\"><query type=\"relation\">";
            if (dateTime.HasValue)
            {
                query = $"<osm-script output=\"json\" timeout=\"60\" date=\"{dateTime.Value.ToUniversalTime():o}\"><query type=\"relation\">";
            }
            query += $"<has-kv k=\"ref\" v=\"" + SecurityElement.Escape(reference) + "\"/>";
            if (routeType != null && routeType != OSMRouteType.not_specified)
            {
                query += $"<has-kv k=\"route\" v=\"" + SecurityElement.Escape(routeType.ToString()) + "\"/>";
            }
            if (!string.IsNullOrWhiteSpace(network))
            {
                query += $"<has-kv k=\"network\" modv=\"\" regv=\"" + SecurityElement.Escape(network) + "\"/>";
            }
            query += $"</query><print mode=\"tags\" geometry=\"center\" order=\"quadtile\"/></osm-script>";
            var text = await overpassService.QueryAsync(query, cancellationToken);
            if (text == null)
            {
                return null;
            }

            var lines = JsonConvert.DeserializeObject<OsmLinesList>(text);
            lines.Elements = lines.Elements.OrderBy(e =>
            {
                if (e.Center == null)
                {
                    return double.MaxValue / 10;
                }
                return GeometryHelper.distance(e.Center.Lat, e.Center.Lon, HomeLat, HomeLon, 'k');
            }).ToList();
            return lines.Elements.Select(ToLineDto).ToList();
        }

        private static OSMLineDTO ToLineDto(LinesElement l)
        {
            var element = new OSMLineDTO();
            if (l.Tags.ContainsKey("name"))
                element.Name = l.Tags["name"];
            if (l.Tags.ContainsKey("description"))
                element.Description = l.Tags["description"];
            if (l.Tags.ContainsKey("from"))
                element.From = l.Tags["from"];
            element.Id = l.Id;
            if (l.Tags.ContainsKey("network"))
                element.Network = l.Tags["network"];
            if (l.Tags.ContainsKey("operator"))
                element.Operator = l.Tags["operator"];
            if (l.Tags.ContainsKey("to"))
                element.To = l.Tags["to"];
            if (l.Tags.ContainsKey("fixme"))
                element.PotentialErrors = l.Tags["fixme"];
            if (l.Tags.ContainsKey("colour"))
                element.Colour = l.Tags["colour"];
            return element;
        }

        // ---- reading a relation ----------------------------------------------------------------------

        private OsmRelationData Parse(OSM osm)
        {
            var relation = osm?.Elements?.SingleOrDefault(e => e.Type == TypeEnum.Relation);
            if (relation == null)
            {
                return new OsmRelationData { Missing = true };
            }
            var elementsById = osm.Elements.ToLookup(e => e.Id);
            var stops = new List<Element>();
            var friendlyNames = new Dictionary<Element, string>();
            var lists = new List<List<IPosition>>();
            foreach (var member in relation.Members ?? [])
            {
                if (member.Role.Contains("Platform", StringComparison.OrdinalIgnoreCase) || member.Role.Contains("Stop", StringComparison.OrdinalIgnoreCase))
                {
                    HandleNewStop(member, elementsById, stops, friendlyNames);
                }
                else
                {
                    var nodes = elementsById[member.Ref].FirstOrDefault()?.Nodes;
                    var subList = new List<IPosition>();
                    if (nodes != null)
                    {
                        nodes.ForEach(n =>
                        {
                            var node = elementsById[n].FirstOrDefault();
                            subList.Add(new Position(node.Lat.GetValueOrDefault(), node.Lon.GetValueOrDefault()));
                        });
                        if (nodes.Any())
                            lists.Add(subList);
                    }
                }
            }
            lists = SortListOfList(lists);

            return new OsmRelationData
            {
                Id = relation.Id,
                Tags = relation.Tags ?? new Dictionary<string, string>(),
                Stops = stops.Select(s => new OsmStop
                {
                    Id = s.Id,
                    Name = s.Tags.GetValueOrDefault("name"),
                    FriendlyName = friendlyNames[s],
                    Ref = s.Tags.GetValueOrDefault("ref"),
                    Lat = s.Lat.Value,
                    Lon = s.Lon.Value
                }).ToList(),
                Line = lists.SelectMany(i => i).ToList()
            };
        }

        private static void HandleNewStop(Member way, ILookup<long, Element> elementsById, List<Element> stops, Dictionary<Element, string> friendlyNames)
        {
            var bothStops = elementsById[way.Ref].ToList();
            var stop = bothStops.FirstOrDefault(s => s.Lat.HasValue);
            if (stop == null)
            {
                return;
            }
            bothStops.Remove(stop);
            var currentName = "";
            if (stop.Tags == null)
            {
                stop.Tags = new Dictionary<string, string>();
            }
            if (stop.Tags.ContainsKey("name"))
            {
                currentName = stop.Tags["name"];
            }
            var cityElement = bothStops.Where(s => s.Tags.ContainsKey("is_in")).FirstOrDefault();
            if (cityElement != null)
            {
                var city = cityElement.Tags["is_in"];
                if (!currentName.Contains(city))
                {
                    currentName = city + ", " + currentName;
                }
            }
            friendlyNames[stop] = currentName;
            if (stop.Lon != null && stop.Lat != null)
            {
                AddRelevantStops(stops, stop);
            }
        }

        private static void AddRelevantStops(List<Element> stops, Element stop)
        {
            var currentName = stop.Tags.GetValueOrDefault("name");
            var previousStop = stops.LastOrDefault();

            if (!string.IsNullOrWhiteSpace(currentName) && !(
                previousStop != null &&
               (previousStop.Tags.GetValueOrDefault("name").Contains(currentName, StringComparison.OrdinalIgnoreCase) ||
               currentName.Contains(previousStop.Tags.GetValueOrDefault("name"), StringComparison.OrdinalIgnoreCase))
               && previousStop.Tags.GetValueOrDefault("public_transport", "") != stop.Tags.GetValueOrDefault("public_transport", "")))
                stops.Add(stop);
        }

        /// <summary>
        /// Stops reduced to what a station match needs. Names are kept only as a tie-breaker —
        /// OSM, Träwelling and OVDB disagree about them constantly, while the coordinates agree.
        /// </summary>
        private static List<OSMStopDTO> ToStopDtos(IEnumerable<OsmStop> stops) =>
            stops
                .Select(s => new OSMStopDTO
                {
                    Name = s.Name,
                    Lattitude = s.Lat,
                    Longitude = s.Lon
                })
                .ToList();

        private static FeatureCollection CoordsToGeoJson(IReadOnlyList<IPosition> coordinates)
        {
            if (!coordinates.Any())
            {
                return null;
            }
            var coords = coordinates.Select(r => new Position(r.Latitude, r.Longitude)).ToList();
            var geo = new LineString(coords);

            var feature = new Feature(geo);
            var featureCollection = new FeatureCollection(new List<Feature> { feature });

            return featureCollection;
        }

        private List<List<IPosition>> SortListOfList(List<List<IPosition>> test)
        {
            if (test.Count < 2)
            {
                return test;
            }
            test = test.Where(t => t.Count > 0).ToList();


            if (test[1].Select(l => l.Latitude).Contains(test[0].First().Latitude) && test[1].Select(l => l.Longitude).Contains(test[0].First().Longitude))
            {
                test[0].Reverse();
            }

            for (int index = 1; index < test.Count; index++)
            {
                try
                {
                    if (index < test.Count - 1 && test[index].First().Latitude == test[index].Last().Latitude && test[index].First().Longitude == test[index].Last().Longitude)
                    {
                        //Roundabout

                        var entryLocation = test[index - 1].Last();
                        var startIndex = test[index].FindIndex(t => t.Longitude == entryLocation.Longitude && t.Latitude == entryLocation.Latitude);


                        var exitLocation = test[index + 1].First();
                        var endIndex = test[index].FindIndex(t => t.Longitude == exitLocation.Longitude && t.Latitude == exitLocation.Latitude);

                        if (endIndex < 0)
                        {
                            exitLocation = test[index + 1].Last();
                            endIndex = test[index].FindIndex(t => t.Longitude == exitLocation.Longitude && t.Latitude == exitLocation.Latitude);
                        }

                        if (startIndex >= 0 && endIndex >= 0)
                        {
                            var points = new List<IPosition>();
                            if (startIndex >= endIndex)
                            {
                                points.AddRange(test[index].Skip(startIndex));
                                points.AddRange(test[index].Take(endIndex + 1));
                            }
                            else
                            {
                                points.AddRange(test[index].Take(endIndex + 1).Skip(startIndex));
                            }
                            test[index] = points;
                            if (!points.Any())
                            {
                                test.RemoveAt(index);
                                index--;
                            }
                        }

                    }
                    if (test[index - 1].Last().Latitude == test[index].Last().Latitude && test[index - 1].Last().Longitude == test[index].Last().Longitude)
                    {
                        test[index].Reverse();
                    }
                    else
                    {
                        if (test[index - 1].Last().Latitude == test[index].First().Latitude && test[index - 1].Last().Longitude == test[index].First().Longitude)
                        {
                            //correct direction
                        }
                        else
                        {
                            //We have to guess
                            var distanceStart = GeometryHelper.distance(test[index - 1].Last().Latitude, test[index - 1].Last().Longitude, test[index].First().Latitude, test[index].First().Longitude, 'k');
                            var distanceEnd = GeometryHelper.distance(test[index - 1].Last().Latitude, test[index - 1].Last().Longitude, test[index].Last().Latitude, test[index].Last().Longitude, 'k');

                            if (distanceEnd < distanceStart)
                            {
                                test[index].Reverse();
                            }

                        }
                    }
                }
                catch (Exception ex)
                {
                    // Was silently swallowed ("Hier") — surface it so mis-ordered geometry is at least traceable.
                    logger.LogWarning(ex, "Failed to stitch way segment at index {Index} while ordering route geometry", index);
                }
            }
            return test;
        }
    }
}
