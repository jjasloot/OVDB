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
public class OverviewTools(OVDBDatabaseContext dbContext, TripQueryService trips, IStationTripMatcher matcher, McpLookups lookups)
{
    private static readonly string[] Kinds = ["station", "operator", "route", "region", "map", "property"];

    [McpServerTool(Name = "get_profile", Title = "Travel profile", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Start here. The user's vocabulary in one call: their maps (each with its trips, km and first and last date — a map is " +
        "often one trip away or one theme) and route types (with the ids the query_trips filter takes), " +
        "how many trips they have and over which dates, the trip properties (tags) they use, how many stations they have " +
        "visited, and whether Träwelling is connected. Trips are counted once each, even when they are on several maps.")]
    public async Task<ProfileResult> GetProfile(ClaimsPrincipal? user, CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);

        var account = await dbContext.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.TrawellingAccessToken, u.TrawellingUsername, u.TrawellingLastSweepAt, u.TraewellingLastReceivedAt })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new McpException("This token's user no longer exists.");

        var maps = await dbContext.Maps.AsNoTracking()
            .Where(m => m.UserId == userId)
            .OrderBy(m => m.OrderNr)
            .Select(m => new { m.MapId, m.MapGuid, m.Name, m.NameNL, m.Default, m.Completed })
            .ToListAsync(cancellationToken);
        var types = await dbContext.RouteTypes.AsNoTracking()
            .Where(t => t.UserId == userId)
            .OrderBy(t => t.OrderNr)
            .Select(t => new { t.TypeId, t.Name, t.NameNL, t.Colour, t.IsTrain })
            .ToListAsync(cancellationToken);

        var owned = dbContext.RouteInstances.AsNoTracking()
            .Where(ri => ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId));
        var tripCount = await owned.CountAsync(cancellationToken);
        var first = await owned.MinAsync(ri => (DateTime?)ri.Date, cancellationToken);
        var last = await owned.MaxAsync(ri => (DateTime?)ri.Date, cancellationToken);
        var km = await owned.SumAsync(ri => ri.Route.OverrideDistance != null && ri.Route.OverrideDistance > 0
            ? ri.Route.OverrideDistance.Value
            : ri.Route.CalculatedDistance, cancellationToken);
        var routeCount = await dbContext.Routes.AsNoTracking()
            .CountAsync(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId), cancellationToken);

        var keys = await dbContext.RouteInstanceProperties.AsNoTracking()
            .Where(p => p.RouteInstance.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .GroupBy(p => p.Key)
            .Select(g => new { Key = g.Key, Trips = g.Count(), YesNo = g.Count(p => p.Bool != null) })
            .OrderByDescending(g => g.Trips)
            .Take(50)
            .ToListAsync(cancellationToken);

        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId)
            .GroupBy(v => 1)
            .Select(g => new
            {
                All = g.Count(),
                GotOnOff = g.Count(v => v.FirstEntryExitDate != null),
                Stopped = g.Count(v => v.FirstEntryExitDate == null && v.FirstStoppedDate != null)
            })
            .SingleOrDefaultAsync(cancellationToken);

        // Per map: its trips (through its routes, or put on it directly), each once per map.
        var all = await trips.LoadAsync(userId, null, cancellationToken);
        var (routeMaps, tripMaps, _) = await trips.MapsOfTripsAsync(userId, dutch, cancellationToken);
        var perMap = all.Trips
            .SelectMany(t => routeMaps[t.RouteId].Concat(tripMaps[t.TripId]).Distinct().Select(mapId => (MapId: mapId, Trip: t)))
            .ToLookup(pair => pair.MapId, pair => pair.Trip);

        var connected = !string.IsNullOrWhiteSpace(account.TrawellingAccessToken);
        return new ProfileResult
        {
            Language = dutch ? "nl" : "en",
            Maps = maps.Select(m => new ProfileMap
            {
                Id = m.MapId,
                Name = McpLookups.Pick(dutch, m.Name, m.NameNL),
                Default = m.Default ? true : null,
                Completed = m.Completed ? true : null,
                Trips = perMap[m.MapId].Count(),
                Km = McpLookups.Km(perMap[m.MapId].Sum(t => t.DistanceKm)),
                First = McpLookups.Day(perMap[m.MapId].Select(t => (DateTime?)t.Date).Min()),
                Last = McpLookups.Day(perMap[m.MapId].Select(t => (DateTime?)t.Date).Max()),
                Link = lookups.MapLink(m.MapGuid)
            }).ToList(),
            RouteTypes = types.Select(t => new ProfileRouteType
            {
                Id = t.TypeId,
                Name = McpLookups.Pick(dutch, t.Name, t.NameNL),
                Colour = t.Colour,
                IsTrain = t.IsTrain
            }).ToList(),
            Trips = new ProfileTrips
            {
                Count = tripCount,
                Km = McpLookups.Km(km),
                Routes = routeCount,
                First = McpLookups.Day(first),
                Last = McpLookups.Day(last)
            },
            PropertyKeys = keys.Count == 0 ? null : keys.Select(k => new ProfilePropertyKey
            {
                Key = k.Key,
                Trips = k.Trips,
                Kind = k.YesNo == k.Trips ? "yes/no" : k.YesNo == 0 ? "text" : "mixed"
            }).ToList(),
            Stations = new ProfileStations
            {
                Visited = visits?.All ?? 0,
                GotOnOff = visits?.GotOnOff ?? 0,
                StoppedOnly = visits?.Stopped ?? 0,
                Undated = (visits?.All ?? 0) - (visits?.GotOnOff ?? 0) - (visits?.Stopped ?? 0)
            },
            Traewelling = new ProfileTraewelling
            {
                Connected = connected,
                Username = connected ? account.TrawellingUsername : null,
                LastSyncUtc = connected ? Utc(account.TrawellingLastSweepAt) : null,
                LastReceivedUtc = connected ? Utc(account.TraewellingLastReceivedAt) : null
            },
            Counted = TripQueryService.CountingRule
        };
    }

    [McpServerTool(Name = "resolve", Title = "Find by name", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Turn a name into ids, before using them in query_trips or station_history. Returns candidates with what tells them " +
        "apart: for a station its region, 'visited' (the user's own record: got_on_off, stopped, visited_undated = marked " +
        "but not dated, or no) and 'trips' (how many of the user's trips start, end or pass within 300 m — so 'no' with trips " +
        "means a route of theirs runs there, not that they never came by; station_history says how); for a region its path " +
        "(country › province); for an operator all its spellings; for a route its line number, ends, operator, type and trip count (a query like '52:' — a line number " +
        "and a colon — finds that line's routes, not every name containing it); for a " +
        "property its yes/no counts and most used values. Matching is case-insensitive on part of the name. Several matches is " +
        "normal — pick by the details, or ask the user. Long lists come in pages: pass offset for the next one.")]
    public async Task<ResolveResult> Resolve(
        ClaimsPrincipal? user,
        [Description("What to look for: station, operator, route (one of the user's own routes), region, map, or property (a trip property/tag key).")] string kind,
        [Description("Name, or part of it. May be left out for every kind but station, to list what there is (most used first).")] string? query = null,
        [Description("Stations only: latitude to search around. With near_lng, results are ordered by distance, and query may be left out to get the nearest stations.")] double? near_lat = null,
        [Description("Stations only: longitude to search around.")] double? near_lng = null,
        [Description("Most candidates to return. Default 10, at most 100.")] int? limit = null,
        [Description("Skip this many candidates: for the next page of a long list (total says how many there are).")] int? offset = null,
        [Description("Stations only: just the ones the user has a visit record for.")] bool? only_visited = null,
        [Description("Stations only, with near_lat/near_lng: just the ones within this many km (at most 200). Without it a list reaches as far as its limit takes it.")] double? radius_km = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var max = Math.Clamp(limit ?? 10, 1, MaxResolve);
        var skip = Math.Max(0, offset ?? 0);
        var text = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var normalisedKind = kind?.Trim().ToLowerInvariant() switch
        {
            "tag" => "property",
            var other => other
        };

        var result = new ResolveResult { Kind = normalisedKind ?? "", Query = text };
        switch (normalisedKind)
        {
            case "station":
                await StationsAsync(result, userId, text, near_lat, near_lng, skip, max, only_visited == true, dutch, cancellationToken, radius_km);
                break;
            case "operator":
                await OperatorsAsync(result, userId, text, skip, max, cancellationToken);
                break;
            case "route":
                await RoutesAsync(result, userId, text, skip, max, dutch, cancellationToken);
                break;
            case "region":
                await RegionsAsync(result, text, skip, max, dutch, cancellationToken);
                break;
            case "map":
                await MapsAsync(result, userId, text, skip, max, dutch, cancellationToken);
                break;
            case "property":
                await PropertiesAsync(result, userId, text, skip, max, cancellationToken);
                break;
            default:
                throw new McpException($"kind must be one of: {string.Join(", ", Kinds)}.");
        }

        result.Returned = result.Matches.Count;
        result.Offset = skip > 0 ? skip : null;
        if (result.Total == 0)
        {
            result.Hint = text == null
                ? "Nothing to list."
                : $"No {normalisedKind} matches '{text}'. Try a shorter part of the name, or its local spelling.";
        }
        else if (result.Total > skip + result.Returned)
        {
            result.Hint = $"Showing {skip + 1}–{skip + result.Returned} of {result.Total}. Pass offset {skip + result.Returned} for the next page" +
                (text == null ? "." : $", or a longer query (limit goes up to {MaxResolve}).");
        }
        return result;
    }

    public const int MaxResolve = 100;

    private async Task StationsAsync(ResolveResult result, int userId, string? text, double? nearLat, double? nearLng, int skip, int max, bool onlyVisited, bool dutch, CancellationToken cancellationToken, double? radiusKm = null)
    {
        var near = nearLat.HasValue && nearLng.HasValue;
        if (nearLat.HasValue != nearLng.HasValue)
        {
            throw new McpException("Give both near_lat and near_lng, or neither.");
        }
        if (text == null && !near)
        {
            throw new McpException("A station search needs a query, or near_lat and near_lng for the nearest stations.");
        }

        var stations = dbContext.Stations.AsNoTracking().Where(s => !s.Hidden);
        var spellings = text == null ? [] : NameMatch.StationSpellings(text);
        if (text != null)
        {
            stations = stations.Where(NameMatch.ContainsAny<Station>(s => s.Name, spellings));
        }
        if (onlyVisited)
        {
            stations = stations.Where(s => s.StationVisits.Any(v => v.UserId == userId));
        }
        if (radiusKm is { } radius)
        {
            if (!near)
            {
                throw new McpException("radius_km goes with near_lat and near_lng.");
            }
            if (radius <= 0 || radius > 200)
            {
                throw new McpException("radius_km must be more than 0 and at most 200.");
            }
            // A box first (an index can use it), the circle after.
            var dLat = radius / 110.574;
            var dLng = radius / (111.320 * Math.Max(0.1, Math.Cos(nearLat!.Value * Math.PI / 180.0)));
            double south = nearLat.Value - dLat, north = nearLat.Value + dLat, west = nearLng!.Value - dLng, east = nearLng.Value + dLng;
            var inBox = await stations
                .Where(s => s.Lattitude >= south && s.Lattitude <= north && s.Longitude >= west && s.Longitude <= east)
                .Select(s => new { s.Id, s.Lattitude, s.Longitude })
                .ToListAsync(cancellationToken);
            var within = inBox.Where(s => Haversine(nearLat.Value, nearLng.Value, s.Lattitude, s.Longitude) <= radius).Select(s => s.Id).ToList();
            stations = stations.Where(s => within.Contains(s.Id));
        }
        result.Total = await stations.CountAsync(cancellationToken);

        if (near)
        {
            // Plain arithmetic rather than a spatial function: good enough to rank neighbours, and
            // the same on every database.
            double lat = nearLat!.Value, lng = nearLng!.Value;
            var shrink = Math.Cos(lat * Math.PI / 180.0);
            stations = stations.OrderBy(s => (s.Lattitude - lat) * (s.Lattitude - lat)
                + (s.Longitude - lng) * shrink * ((s.Longitude - lng) * shrink));
        }
        else
        {
            // The name itself first; then, for a town, its main station ahead of the suburban halts
            // that share its name ("Freiburg (Breisgau) Hauptbahnhof" before "Freiburg-Herdern").
            // A whole word ("Gent-Sint-Pieters" for "Gent") before a longer word ("Genthin"), and a
            // later word ("Paris-Bercy" for "Bercy") before one inside a word ("Abercynon").
            var lowered = text!.Trim().ToLowerInvariant();
            string word = lowered + " ", hyphen = lowered + "-";
            stations = stations
                .OrderBy(s => spellings.Contains(s.Name.ToLower()) ? 0
                    : (s.Name.ToLower().StartsWith(word) || s.Name.ToLower().StartsWith(hyphen))
                        && (s.Name.ToLower().Contains("hauptbahnhof") || s.Name.ToLower().Contains("centraal")
                        || s.Name.ToLower().EndsWith(" hbf") || s.Name.ToLower().Contains("central") || s.Name.ToLower().Contains("hlavní nádraží")
                        || s.Name.ToLower().Contains("hovedbanegård") || s.Name.ToLower().EndsWith(" hb")) ? 1
                    : s.Name.ToLower().StartsWith(word) || s.Name.ToLower().StartsWith(hyphen) ? 2
                    : s.Name.ToLower().StartsWith(lowered) ? 3
                    : s.Name.ToLower().Contains(" " + lowered) || s.Name.ToLower().Contains("-" + lowered) ? 4
                    : 5)
                .ThenBy(s => s.Name.Length)
                .ThenBy(s => s.Name);
        }

        var page = await stations.Skip(skip).Take(max)
            .Select(s => new { s.Id, s.Name, s.Lattitude, s.Longitude, s.Special })
            .ToListAsync(cancellationToken);
        var ids = page.Select(s => s.Id).ToList();
        var regionRows = await dbContext.Stations.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .SelectMany(s => s.Regions, (s, region) => new { s.Id, RegionId = region.Id })
            .ToListAsync(cancellationToken);
        var stationRegions = regionRows.ToLookup(r => r.Id, r => r.RegionId);
        var visits = await dbContext.StationVisits.AsNoTracking()
            .Where(v => v.UserId == userId && ids.Contains(v.StationId))
            .ToDictionaryAsync(v => v.StationId, cancellationToken);
        var regions = await lookups.RegionsAsync(cancellationToken);

        // How many of the user's trips reach each station: what keeps "visited: no" from reading as
        // "never been near". Only from an index already built — waiting for one is station_history's job.
        Dictionary<int, int>? reaching = null;
        if (page.Count > 0 && await matcher.IsRouteIndexWarmAsync(cancellationToken))
        {
            reaching = [];
            foreach (var station in page)
            {
                reaching[station.Id] = (await matcher.FindStationTripsAsync(userId, station.Id, cancellationToken)).Offered.Count;
            }
        }
        else if (page.Count > 0)
        {
            result.Hint = "'trips' is missing: OVDB is rebuilding its station index. station_history says how the user's trips reach a station.";
        }

        result.Matches = page.Select(s =>
        {
            var deepest = regions.Deepest(stationRegions[s.Id]);
            var visit = visits.GetValueOrDefault(s.Id);
            return new ResolveItem
            {
                Id = s.Id,
                Name = s.Name,
                Detail = deepest is { } region ? regions.Path(region, dutch) : null,
                Flag = deepest is { } inRegion ? regions.Country(inRegion)?.Flag : null,
                Lat = Math.Round(s.Lattitude, 5),
                Lng = Math.Round(s.Longitude, 5),
                DistanceKm = near ? Math.Round(Haversine(nearLat!.Value, nearLng!.Value, s.Lattitude, s.Longitude), 1) : null,
                Visited = visit == null ? "no" : McpLookups.VisitLevel(visit),
                Trips = reaching?.GetValueOrDefault(s.Id),
                Note = s.Special ? "special station (not counted in region totals)" : null
            };
        }).ToList();
    }

    private async Task OperatorsAsync(ResolveResult result, int userId, string? text, int skip, int max, CancellationToken cancellationToken)
    {
        // The names are one converted column, so they are matched in memory: there are hundreds of
        // operators, not thousands.
        var operators = await dbContext.Operators.AsNoTracking()
            .Select(o => new { o.Id, o.Names })
            .ToListAsync(cancellationToken);
        var routesPer = (await trips.RouteOperatorsAsync(userId, cancellationToken))
            .SelectMany(g => g.Select(operatorId => operatorId))
            .GroupBy(id => id)
            .ToDictionary(g => g.Key, g => g.Count());

        var matching = operators
            .Where(o => o.Names.Count > 0)
            .Where(o => text == null ? routesPer.ContainsKey(o.Id) : o.Names.Any(n => NameMatch.Contains(n, text)))
            // An exact name first ("NS" before "TraNSdev"), then the most used.
            .OrderBy(o => text != null && o.Names.Any(n => string.Equals(n.Trim(), text, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
            .ThenByDescending(o => routesPer.GetValueOrDefault(o.Id))
            .ThenBy(o => o.Names[0], StringComparer.OrdinalIgnoreCase)
            .ToList();
        result.Total = matching.Count;
        result.Matches = matching.Skip(skip).Take(max).Select(o => new ResolveItem
        {
            Id = o.Id,
            Name = o.Names[0],
            OtherNames = o.Names.Count > 1 ? o.Names.Skip(1).ToList() : null,
            Routes = routesPer.GetValueOrDefault(o.Id)
        }).ToList();
    }

    private async Task RoutesAsync(ResolveResult result, int userId, string? text, int skip, int max, bool dutch, CancellationToken cancellationToken)
    {
        var routes = dbContext.Routes.AsNoTracking()
            .Where(r => r.RouteMaps.Any(rm => rm.Map.UserId == userId));
        if (text != null && LineQuery(text) is { } line)
        {
            // "52:" asks for line 52 itself, not every name with "52:" in it ("152: ", "RB52: "): its line
            // number, or a name that starts with it — older routes are named "52 Amsterdam Centraal - Zuid".
            var lowered = line.ToLowerInvariant();
            routes = routes.Where(r => (r.LineNumber != null && r.LineNumber.Trim().ToLower() == lowered)
                || r.Name.ToLower().StartsWith(lowered + ":") || r.Name.ToLower().StartsWith(lowered + " "));
        }
        else if (text != null)
        {
            routes = routes.Where(NameMatch.AnyContains<Route>(text, r => r.Name, r => r.NameNL, r => r.From, r => r.To, r => r.LineNumber));
        }
        result.Total = await routes.CountAsync(cancellationToken);

        var page = await routes
            .OrderByDescending(r => r.RouteInstances.Count())
            .ThenBy(r => r.Name)
            .ThenBy(r => r.RouteId)
            .Skip(skip)
            .Take(max)
            .Select(r => new
            {
                r.RouteId,
                r.Name,
                r.NameNL,
                r.From,
                r.To,
                r.LineNumber,
                TypeName = r.RouteType!.Name,
                TypeNameNL = r.RouteType.NameNL,
                Km = r.OverrideDistance != null && r.OverrideDistance > 0 ? r.OverrideDistance.Value : r.CalculatedDistance,
                Trips = r.RouteInstances.Count(),
                Last = r.RouteInstances.Max(ri => (DateTime?)ri.Date),
                r.OperatingCompany
            })
            .ToListAsync(cancellationToken);

        // Who runs it: the linked operators, else what the route itself says — as group_by 'operator' decides.
        var pageIds = page.Select(r => r.RouteId).ToList();
        var linked = (await dbContext.Routes.AsNoTracking()
                .Where(r => pageIds.Contains(r.RouteId))
                .SelectMany(r => r.Operators, (r, o) => new { r.RouteId, o.Id })
                .ToListAsync(cancellationToken))
            .ToLookup(x => x.RouteId, x => x.Id);
        var operatorNames = await trips.OperatorNamesAsync(cancellationToken);
        string? OperatorOf(int routeId, string? typed)
        {
            var names = linked[routeId].Where(operatorNames.ContainsKey).Select(id => operatorNames[id]).ToList();
            return names.Count > 0 ? string.Join(", ", names) : string.IsNullOrWhiteSpace(typed) ? null : typed.Trim();
        }

        result.Matches = page.Select(r => new ResolveItem
        {
            Id = r.RouteId,
            Name = McpLookups.Pick(dutch, r.Name, r.NameNL),
            Detail = TripQueryService.Ends(r.From, r.To),
            Operator = OperatorOf(r.RouteId, r.OperatingCompany),
            LineNumber = string.IsNullOrWhiteSpace(r.LineNumber) ? null : r.LineNumber,
            Type = r.TypeName == null ? null : McpLookups.Pick(dutch, r.TypeName, r.TypeNameNL),
            Km = McpLookups.Km(r.Km),
            Trips = r.Trips,
            LastTrip = McpLookups.Day(r.Last),
            Link = lookups.RouteLink(r.RouteId)
        }).ToList();
    }

    /// <summary>"52:" or "RE 5 :" — a line number and a colon, nothing after: the line itself is asked for.</summary>
    public static string? LineQuery(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length > 1 && trimmed.EndsWith(':') && trimmed.IndexOf(':') == trimmed.Length - 1 && !trimmed.Contains("=>")
            ? trimmed[..^1].Trim() is { Length: > 0 } line ? line : null
            : null;
    }

    private async Task RegionsAsync(ResolveResult result, string? text, int skip, int max, bool dutch, CancellationToken cancellationToken)
    {
        var regions = await lookups.RegionsAsync(cancellationToken);
        var matching = regions.All
            // Its English and Dutch names, and its own ("Danmark", "Schweiz"), as OpenStreetMap has it.
            .Where(r => text == null ? r.ParentId == null
                : NameMatch.Contains(r.Name, text) || NameMatch.Contains(r.NameNL, text) || NameMatch.Contains(r.OriginalName, text))
            .OrderBy(r => r.ParentId == null ? 0 : 1)
            .ThenBy(r => McpLookups.Pick(dutch, r.Name, r.NameNL).Length)
            .ThenBy(r => McpLookups.Pick(dutch, r.Name, r.NameNL), StringComparer.OrdinalIgnoreCase)
            .ToList();
        result.Total = matching.Count;
        result.Matches = matching.Skip(skip).Take(max).Select(r => new ResolveItem
        {
            Id = r.Id,
            Name = McpLookups.Pick(dutch, r.Name, r.NameNL),
            Detail = r.ParentId == null ? null : regions.Path(r.Id, dutch),
            Flag = regions.Country(r.Id)?.Flag,
            Type = r.ParentId == null ? "country" : "region"
        }).ToList();
    }

    private async Task MapsAsync(ResolveResult result, int userId, string? text, int skip, int max, bool dutch, CancellationToken cancellationToken)
    {
        var maps = dbContext.Maps.AsNoTracking().Where(m => m.UserId == userId);
        if (text != null)
        {
            maps = maps.Where(NameMatch.AnyContains<Map>(text, m => m.Name, m => m.NameNL));
        }
        result.Total = await maps.CountAsync(cancellationToken);
        var page = await maps.OrderBy(m => m.OrderNr).ThenBy(m => m.MapId).Skip(skip).Take(max)
            .Select(m => new { m.MapId, m.MapGuid, m.Name, m.NameNL, m.Default, Routes = m.RouteMaps.Count() })
            .ToListAsync(cancellationToken);
        result.Matches = page.Select(m => new ResolveItem
        {
            Id = m.MapId,
            Name = McpLookups.Pick(dutch, m.Name, m.NameNL),
            Note = m.Default ? "default map" : null,
            Routes = m.Routes,
            Link = lookups.MapLink(m.MapGuid)
        }).ToList();
    }

    private async Task PropertiesAsync(ResolveResult result, int userId, string? text, int skip, int max, CancellationToken cancellationToken)
    {
        var properties = dbContext.RouteInstanceProperties.AsNoTracking()
            .Where(p => p.RouteInstance.Route.RouteMaps.Any(rm => rm.Map.UserId == userId));
        if (text != null)
        {
            properties = properties.Where(NameMatch.Contains<RouteInstanceProperty>(p => p.Key, text));
        }
        var keys = await properties
            .GroupBy(p => p.Key)
            .Select(g => new { Key = g.Key, Trips = g.Count(), YesNo = g.Count(p => p.Bool != null), Yes = g.Count(p => p.Bool == true), No = g.Count(p => p.Bool == false) })
            .OrderByDescending(g => g.Trips)
            .ToListAsync(cancellationToken);
        result.Total = keys.Count;

        var page = keys.Skip(skip).Take(max).ToList();
        var pageKeys = page.Select(k => k.Key).ToList();
        var values = await dbContext.RouteInstanceProperties.AsNoTracking()
            .Where(p => p.RouteInstance.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
            .Where(p => pageKeys.Contains(p.Key) && p.Value != null && p.Value != "")
            .GroupBy(p => new { p.Key, p.Value })
            .Select(g => new { g.Key.Key, g.Key.Value, Trips = g.Count() })
            .ToListAsync(cancellationToken);
        var commonValues = values.ToLookup(v => v.Key);

        result.Matches = page.Select(k => new ResolveItem
        {
            Name = k.Key,
            Type = k.YesNo == k.Trips ? "yes/no" : k.YesNo == 0 ? "text" : "mixed",
            Trips = k.Trips,
            Yes = k.YesNo > 0 ? k.Yes : null,
            No = k.YesNo > 0 ? k.No : null,
            CommonValues = commonValues[k.Key].OrderByDescending(v => v.Trips).Take(10).Select(v => $"{v.Value} ({v.Trips})").ToList() is { Count: > 0 } list ? list : null,
            DistinctValues = commonValues[k.Key].Count() is > 0 and var distinct ? distinct : null,
            Note = commonValues[k.Key].Count() > 10 ? "More values than shown: query_trips with group_by 'property:" + k.Key + "' lists them all with counts." : null
        }).ToList();
    }

    private static string? Utc(DateTime? value) =>
        value?.ToString("yyyy-MM-dd'T'HH:mm'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static double Haversine(double lat1, double lng1, double lat2, double lng2)
    {
        const double earthKm = 6371.0;
        double Radians(double degrees) => degrees * Math.PI / 180.0;
        var a = Math.Pow(Math.Sin(Radians(lat2 - lat1) / 2), 2)
            + Math.Cos(Radians(lat1)) * Math.Cos(Radians(lat2)) * Math.Pow(Math.Sin(Radians(lng2 - lng1) / 2), 2);
        return 2 * earthKm * Math.Asin(Math.Sqrt(a));
    }
}

public sealed class ProfileResult
{
    /// <summary>The language names are given in (the user's preference).</summary>
    public string Language { get; set; } = "en";
    public List<ProfileMap> Maps { get; set; } = [];
    public List<ProfileRouteType> RouteTypes { get; set; } = [];
    public ProfileTrips Trips { get; set; } = new();
    /// <summary>The trip properties (tags) in use, most used first.</summary>
    public List<ProfilePropertyKey>? PropertyKeys { get; set; }
    public ProfileStations Stations { get; set; } = new();
    public ProfileTraewelling Traewelling { get; set; } = new();
    public string Counted { get; set; } = "";
}

public sealed class ProfileMap
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool? Default { get; set; }
    public bool? Completed { get; set; }
    public int Trips { get; set; }
    public double Km { get; set; }
    public string? First { get; set; }
    public string? Last { get; set; }
    public string? Link { get; set; }
}

public sealed class ProfileRouteType
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Colour { get; set; }
    public bool IsTrain { get; set; }
}

public sealed class ProfileTrips
{
    public int Count { get; set; }
    public double Km { get; set; }
    public int Routes { get; set; }
    public string? First { get; set; }
    public string? Last { get; set; }
}

public sealed class ProfilePropertyKey
{
    public string Key { get; set; } = "";
    public int Trips { get; set; }
    public string Kind { get; set; } = "";
}

public sealed class ProfileStations
{
    public int Visited { get; set; }
    public int GotOnOff { get; set; }
    public int StoppedOnly { get; set; }
    public int Undated { get; set; }
}

public sealed class ProfileTraewelling
{
    public bool Connected { get; set; }
    public string? Username { get; set; }
    public string? LastSyncUtc { get; set; }
    public string? LastReceivedUtc { get; set; }
}

public sealed class ResolveResult
{
    public string Kind { get; set; } = "";
    public string? Query { get; set; }
    public int Total { get; set; }
    public int Returned { get; set; }
    /// <summary>Where this page starts, when it is not the first.</summary>
    public int? Offset { get; set; }
    public List<ResolveItem> Matches { get; set; } = [];
    public string? Hint { get; set; }
}

/// <summary>One candidate. Which fields are set depends on the kind; empty ones are left out.</summary>
public sealed class ResolveItem
{
    public int? Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>What tells it apart: a region path, or a route's ends.</summary>
    public string? Detail { get; set; }
    public string? Flag { get; set; }
    public string? Type { get; set; }
    public string? LineNumber { get; set; }
    /// <summary>Routes: who runs it.</summary>
    public string? Operator { get; set; }
    public List<string>? OtherNames { get; set; }
    public double? Lat { get; set; }
    public double? Lng { get; set; }
    public double? DistanceKm { get; set; }
    /// <summary>Stations: "no", or the level of the user's visit.</summary>
    public string? Visited { get; set; }
    public double? Km { get; set; }
    /// <summary>Routes: trips on it. Stations: the user's trips that start, end or pass within 300 m.</summary>
    public int? Trips { get; set; }
    public string? LastTrip { get; set; }
    public int? Routes { get; set; }
    /// <summary>Properties: how many trips have it as yes, and as no.</summary>
    public int? Yes { get; set; }
    public int? No { get; set; }
    public List<string>? CommonValues { get; set; }
    public int? DistinctValues { get; set; }
    public string? Note { get; set; }
    public string? Link { get; set; }
}
