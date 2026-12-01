#nullable enable
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OV_DB.Services;
using System;
using System.ComponentModel;
using System.Globalization;

namespace OV_DB.Mcp.Prompts;

#pragma warning disable IDE1006, CA1707 // snake_case arguments, as the tools have

/// <summary>
/// Ready-made requests the user picks from the client's prompt menu (in Claude Code a slash
/// command). Each is only text: it asks what the user would ask and names the tools that answer it
/// best, so the common questions take the short way through the tools. Nothing here reads or
/// writes data. Design: docs/mcp-server.md, "MCP prompts".
/// </summary>
[McpServerPromptType]
public class OvdbPrompts(TimeProvider timeProvider)
{
    [McpServerPrompt(Name = "year_in_review", Title = "Year in review")]
    [Description("A review of one year of travel: totals against the year before, where and how, records, most-ridden lines, achievements and a picture.")]
    public GetPromptResult YearInReview(
        [Description("The year, e.g. 2025. Default: this year so far.")] string? year = null)
    {
        var today = timeProvider.GetUtcNow().UtcDateTime.Date;
        var which = today.Year;
        if (!string.IsNullOrWhiteSpace(year)
            && !(int.TryParse(year.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out which) && which >= 1900 && which <= today.Year))
        {
            throw new McpException($"'{year}' is not a year up to {today.Year}.");
        }
        var soFar = which == today.Year ? $" (so far: up to {today:yyyy-MM-dd})" : "";
        var compare = which == today.Year
            ? $"""
              1. {which} is not over, so compare it with the same part of {which - 1}: query_trips with filter
                 from {which - 1}-01-01 to {SameDayLastYear(today):yyyy-MM-dd}, and with filter from {which}-01-01 to {today:yyyy-MM-dd}
                 (two calls, each with group_by 'year': one row with the totals). Never set the months so far against a whole year; the
                 {which - 1} full-year total (from {which - 1}-01-01 to {which - 1}-12-31) is context at most.
              """
            : $"""
              1. query_trips with filter from {which - 1}-01-01 to {which}-12-31 and group_by 'year': the totals of {which} and
                 {which - 1} in one call.
              """;
        return Prompt($"My {which} in review", $"""
            Give me a review of my travel in {which}{soFar}, from OVDB.

            How to go about it:
            {compare}
               Compare trips and km. Compare hours only when most trips have times and trips_without_duration is
               about the same share of the trips in both (within five percentage points); otherwise leave hours out of
               the comparison and give the two shares.
            2. query_trips for {which} grouped by 'month' (limit 12), by 'route_type', by 'country' (limit 50) and by
               'operator' (limit 10). If a result says it is truncated, say so rather than leaving groups out silently.
               With overlapping groups (countries, operators), quote 'total' for the overall figure, never a sum. Km and
               hours per country are the part inside it; if a note says some routes are not measured yet, say they are
               rough. Leave
               '(no operator)' out of the operators (walks, rides and the like), or say what it is.
            3. Records for {which}: query_trips listing trips with sort 'longest' (limit 3), sort 'speed_kmh' (limit 3) and
               sort 'arrival_delay_min' (limit 3, the worst delays). Leave out a record the data does not have.
            4. query_trips for {which} grouped by 'line_number+operator' (limit 15): the lines ridden most often. A short
               number like '2' or '9' is another line in every town, hence the operator. Count a joint service once
               (IC 77 run by NS and DB shows twice), and leave out '(no line number)' and kinds of train that are no
               line ('RE', 'IC', 'Intercity'), or say what they are.
            5. get_achievements: mention what is dated {which}. It dates only the latest tier of each achievement, on the
               default map, so say that the list may be incomplete.
            6. render_map with subject 'trips' and the same date filter, to show the year at a glance.

            If my question is about one kind of transport ("by train", "on the rails", "by bus"), add that to the filter of
            every call above, render_map included: train_only true for trains, otherwise route_types (from get_profile).
            Say that the review covers only that.

            If I ask something specific ("how many hours by train in each country?"), answer that first, in a line or a
            small table, and keep the rest of the review short. Rank by the measure I ask about (sort 'hours' for time,
            'km' for distance). Comparing years per operator or country, take the hours rule per group: group_by
            'operator+year' (or 'country+year') gives each group's own trips_without_duration. Where its share differs
            by more than five points between the years, compare that group's km instead and give both shares: more
            hours may only be more trips with times.

            Write it as a short, friendly review with a few headings: the year in numbers (with the change from
            {which - 1}), where I went and how, the records, the lines I rode most, and one or two things that stand out.
            Only use figures the tools returned.
            """);
    }

    /// <summary>The same date a year earlier; 28 February for the 29th.</summary>
    private static DateTime SameDayLastYear(DateTime day) =>
        new(day.Year - 1, day.Month, Math.Min(day.Day, DateTime.DaysInMonth(day.Year - 1, day.Month)));

    [McpServerPrompt(Name = "new_stations_near", Title = "New stations near …")]
    [Description("Lines around a station or town: by train, ranked by how many of their stations are new to you; by tram, bus and the like, the ones you have not ridden. No timetables: where, not when.")]
    public static GetPromptResult NewStationsNear(
        [Description("A station or town, e.g. 'Zwolle' or 'Basel SBB'.")] string place,
        [Description("train (default), tram, subway, light_rail, bus or ferry.")] string? mode = null)
    {
        if (string.IsNullOrWhiteSpace(place))
        {
            throw new McpException("Name a station or town to look around.");
        }
        var kind = string.IsNullOrWhiteSpace(mode) ? "train" : mode.Trim().ToLowerInvariant();
        var where = place.Trim();
        var findStation = $"""
            1. resolve with kind 'station' and query '{where}'. For a town, take its main station (Hauptbahnhof, Hbf,
               Centraal, or the station named just like the town) even when it is not listed first, and name the other
               matches. Ask me only when two different towns fit (Freiburg im Breisgau and Fribourg/Freiburg in
               Switzerland, say) or you cannot tell which station is the main one. If nothing matches, try the town
               name alone; if the main station is not on the first page, ask for the next (offset) rather than guess.
            """;
        string Lookups(int searches, int lines) => $"""
            OpenStreetMap lookups are limited to {OsmLineService.LookupsPerMinute} a minute (the line search used
            {(searches == 1 ? "one" : "two")}; repeats are free): check at most {(lines == 5 ? "five" : "four")} lines. If you hit the limit, wait the
            seconds the error names and say so.
            """;
        var noTimetables = """
            OVDB has no timetables: give no times, frequencies, connections or travel durations, and do not guess them.
            For when to go, point me to the operator's journey planner.
            """;
        if (kind == "train")
        {
            return Prompt($"New stations near {where}", $"""
                Which train lines around {where} would get me to stations I have not been to yet?

                How to go about it:
                {findStation}
                2. osm_find_lines with that station_id, route_type 'train' and limit 100. A line comes once per direction
                   and variant: keep one relation per line (ref). This also finds light_rail lines: Berlin's and
                   Copenhagen's S-Bahn are mapped so, but so is a city's light rail. Count only the stops of such a line
                   that osm_line_stops matches to an OVDB station.
                3. First, for free: resolve with kind 'station', the station's lat and lng as near_lat and near_lng,
                   radius_km 30 and limit 100 — the stations around it with my record. If none of them is 'no' (leave out those noted as a
                   special station: museum, island and event halts), no line here has a new station: say so at once, skip
                   to the 'only stopped' list below, and spend lookups only to say which lines call there.
                   Otherwise prefer stopping services: osm_find_lines gives a line's service ('commuter', 'regional') where
                   OpenStreetMap has it and its number of stops (a stopping service has more than an express on the same
                   ends; lines marked same_ends_as have the same ends and as many stops, so one lookup does for them; a
                   line with the same ends as one already looked up and fewer stops is its express: skip it), and S-Bahn,
                   RS, RB, Sprinter, TER, Regio and stoptrein are such services (NS names its lines by series only: the
                   4000s to 9000s are Sprinters). Relations with no ref, or named by a range of train numbers, often
                   repeat a numbered line on the same ends: skip them unless nothing else covers those ends. Before
                   spending a lookup on a line, resolve its far end (free; if OpenStreetMap's spelling does not resolve,
                   try its most distinctive word: 'Bercy' for 'Paris Bercy', 'Langnau' for 'Langnau i.E.'): a line ending
                   where I have got off before is less likely to have new stations. For at most five lines,
                   osm_line_stops: the stops where I have no visit at all, and which of them are OVDB stations. A stop
                   that is 'no' but has trips_starting_or_ending_here is not new: a trip of mine starts or ends there and
                   it is only unmarked. Name it apart.
                4. Count each station once. Lines share stops: rank the lines by new stations, and for each line below the
                   first, say how many it adds beyond the lines above it. A stop that maps to another name of a station I
                   have used (a border station's two national names, say) is not new.
                5. For the best line, line_history shows what I know along it, and render_map with subject 'line' (its
                   osm_relation_id) draws it with my visits.
                If no line has a new station, say so plainly, and instead list the stations on these lines where I only
                stopped and never got on or off: those are the next places to get off. Skip step 5 then.

                {Lookups(1, 5)}

                Answer with a short ranked list — line, where it runs, how many new stations and which — and the picture.
                {noTimetables}
                """);
        }
        return Prompt($"New {kind} lines near {where}", $"""
            Which {kind} lines around {where} have I not ridden yet, and where do they go?

            OVDB keeps visits only at railway stations: a {kind} stop has no visit record, so never count its stops as
            "new stations" — say "stops" and do not claim I have or have not been at one. A light_rail line whose stops
            osm_line_stops matches to OVDB stations (an S-Bahn) is a railway: say so, and point me to this prompt with
            mode 'train' for it.

            How to go about it:
            {findStation}
            2. osm_find_lines with that station_id, route_type '{kind}' and limit 100 ('bus' also finds trolleybuses and
               'tram' light_rail: each line's route_type says which). In a city not every line calls at the main
               station: take the network these lines belong to and search again with that network and route_type
               '{kind}' (limit 100). Keep every line from the first search. A network can cover a whole region ('Twente'
               is far more than Enschede): from it add only lines that start, end or are named in the town — by their
               from, to and name, not their number: the same number can be another town's line in that network
               (Nijmegen's 1 to 3 in Arnhem-Nijmegen). If the result says it was cut short, say so. A line comes once per
               direction and variant: keep one relation per line (ref). Leave out night lines (a separate number range, or
               'night' in the name) unless I ask for them, and say you did.
            3. Which of these lines I have ridden, by place: query_trips with filter near (the station's lat and lng,
               radius_m 5000) and group_by 'route_type+line_number' — my type for these may have its own name ('Rail' for
               trams, say) and hold metros and the like too: say so. With route_types set to those types, grouped by
               'line_number+year', it also shows when I rode each line last (without them, bus 1 and tram 1 share a row). Not by operator: a regional operator (Arriva, Keolis, Qbuzz, Transdev) runs the same numbers
               in other towns, and a line I rode under an earlier operator still counts as ridden. A key like '2/12'
               counts for both lines, but only for the stretch they share: say so. 'M52' is line 52, and a route with no
               line number may carry it in its name ('6 Enschede CS - Boekelo'). A line I have no trips on is new as a
               whole. If I have no {kind} trips there at all, say so: then every line is new. When a number I rode there
               is missing from OpenStreetMap's list, say it may have been renumbered or dropped.
            4. For at most four lines I have not ridden, osm_line_stops: where each runs and its stops. With more new
               lines than that, pick the ones whose ends lie farthest apart, and name the others with their ends. Count a stop once
               even when it is listed twice (one per platform). Rank the lines by stops, and for each line below the
               first, say how many stops it adds beyond the lines above it.
            5. render_map with subject 'line' (its osm_relation_id) for the first line. Skip line_history: it knows
               nothing about {kind} stops.
            If I have ridden every line, say so, and name the one I last rode longest ago: it may run elsewhere by now.

            {Lookups(2, 4)}

            Answer with a short ranked list — line, where it runs, how many stops — and the picture.
            {noTimetables}
            """);
    }

    [McpServerPrompt(Name = "triage_traewelling_inbox", Title = "Triage my Träwelling inbox")]
    [Description("Go through the check-ins waiting in OVDB and the trips whose check-in changed, and sort them out one by one.")]
    public static GetPromptResult TriageTraewellingInbox(
        [Description("Only the check-ins of this day, YYYY-MM-DD. Default: the whole inbox.")] string? date = null,
        [Description("Instead of date: the first day of a range, YYYY-MM-DD ('last week').")] string? from = null,
        [Description("The last day of the range, YYYY-MM-DD.")] string? to = null)
    {
        var range = !string.IsNullOrWhiteSpace(date) ? $" and date {date.Trim()}"
            : !string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to)
                ? (string.IsNullOrWhiteSpace(from) ? "" : $" and from {from.Trim()}") + (string.IsNullOrWhiteSpace(to) ? "" : $" and to {to.Trim()}")
                : "";
        var day = range;
        var conflictsNote = range.Length == 0 ? "" : " Conflicts are not filtered by date: say so if any are from other days.";
        return Prompt("Triage my Träwelling inbox", $"""
            Help me sort out my Träwelling inbox in OVDB.

            How to go about it:
            1. traewelling_inbox with kind 'unimported', limit 100{day}, and with kind 'conflicts'. If 'total' is more than
               'returned', say how many are left out.{conflictsNote}
            2. For each waiting check-in, find the route I rode: resolve with kind 'route' and query '<from> => <to>' (the
               check-in's station or stop names). Keep only routes whose two ends are those stations, in that order, and
               whose km is close to the check-in's: a route that runs further is the wrong one, as its km would be counted.
               A route that runs the other way is not the one. With several, prefer the one with the check-in's line
               number, then one whose operator is the check-in's, then the one with the latest last_trip, and list the
               others. Träwelling often gives only the kind of train as the line ('Intercity', 'Sprinter'): that matches
               no line number, but it is still a hint — among fitting routes, prefer one of that kind where its name or
               number shows it (NS: the 4000s to 9000s are Sprinters, the lower series Intercities). With none, try a shorter query (the more distinctive stop name alone), then '<line>:' (the
               line number and a colon, e.g. '52:': all my routes of that line). An older route may have no ends set and
               a name like '52 Amsterdam Centraal Station - Zuid': judge it by its name. With still none, it is a new
               route: look it up in OpenStreetMap only in step 5, when its turn comes.
            3. Check for rides already recorded: query_trips with filter dates [the check-ins' dates]. A check-in at the
               same time as a trip I already have is probably a duplicate.
            4. Show me one table first, without changing anything: per check-in its date, line, from → to, and what you
               propose — import onto route X, import a new route, or ignore (a duplicate, or a test check-in). Flag a
               check-in whose line number (not a kind of train like 'Intercity') differs from the route's. Per conflict: apply_times when only the times
               moved, reimport when it now starts or ends elsewhere, dismiss when my trip is right as it is. A check-in
               deleted on Träwelling can only be dismissed here.
            5. Ask me which to do. Then one at a time: prepare it, show me the preview and its warnings, and apply_change
               only after my yes.
               - Onto an existing route: prepare_add_trip with traewelling_status_id and the route_id.
               - A new route: osm_find_lines with ref (the check-in's line), operator and route_type — check the network
                 is the right city's, as a line number recurs elsewhere. If the check-in's line is only a kind of train
                 ('Sprinter'), search by station_id (where I got on) and route_type instead, keep the relations that call
                 at both stops in that order, and say the line number is a guess when more than one fits. Lines listed
                 with same_ends_as have the same ends and as many stops: look up one of them, not each. Lines with the
                 same ends but more stops are the stopping service: a Sprinter is more likely that one. Then
                 osm_line_stops for the two stops, then
                 prepare_import_route with then_add_trip holding just its traewelling_status_id: the route and the trip in
                 one change, and the check-in leaves the inbox.
               - Ignore, apply_times, reimport or dismiss: prepare_traewelling_action.
               Ask about station visits separately; mark none unasked.

            If you have no prepare_ tools, my token is read-only: give me the table, and I will do it in the app.
            """);
    }

    [McpServerPrompt(Name = "find_incomplete_data", Title = "Find incomplete data")]
    [Description("Trips and routes that miss a type, operator, country, times or properties — and what can be fixed from here.")]
    public static GetPromptResult FindIncompleteData() =>
        Prompt("Find incomplete data", """
            Find the gaps in my OVDB data.

            How to go about it:
            1. get_profile, for my route types and the trip properties I use.
            2. query_trips with filter lacks ['operator'], then lacks ['route_type'], then lacks ['country'], each with
               group_by 'route_type': the total is the number of trips with that gap, the groups say of which kind, and an
               empty result means no gap. Walking, cycling and other types that are not public transport have no operator
               by nature: report them apart, not as gaps. Then lacks ['operator_link'], group_by 'operator': operators
               typed on a route but not linked to one of OVDB's ('Keolis Lyon', 'NS/Keolis'). Their trips are missing from
               per-operator totals. For the largest few, say whether OVDB has that operator (resolve with kind 'operator'
               and the name's most distinctive word: 'Keolis', 'Plzeň'): those can be linked in the app (Operators ›
               connect routes); the others must be added as operators first.
            3. Times: query_trips with filter lacks ['times'] and group_by 'year'. That shows whether trips without times
               are old history or recent gaps. Do not list their routes.
            4. Line numbers: lacks ['line_number'] with the public-transport route types, group_by 'route_type', then by
               'year'. Some services have no number at all (UK trains, funiculars, rail-replacement buses, specials): a
               note, not a must-fix.
               Point out routes whose name starts with a number ('ICE 25: …') but have none set: that one is known.
            5. To name the routes, only for a gap that exists: the same lacks filter with route_types [the public-transport
               types], group_by 'route' — only the routes with the gap, each with its link.
            6. For the one or two properties I use most: query_trips with filter properties [{key, missing: true}] and the
               public-transport route types, first with group_by 'route_type' for the counts, then listed with
               show_properties ["*"] (limit 20) for examples. Count it by 'year' too: a property I only started recording
               at some point is a habit, not a gap — say from when I record it. A trip with a related property instead is
               not a gap: add that key as a second {key, missing: true} filter (a locomotive next to a vehicle type) so
               those drop out.
            7. Property keys that look like typos or near-duplicates of another key (from get_profile), and, among the
               examples, a value that clearly belongs under another key (a vehicle type under a remark key).

            If I ask about one kind of transport ("mainly the trains"), add it to every call: train_only true for trains,
            otherwise route_types. train_only includes the cable and rack railways I count as trains, and "buses" may or
            may not include rail-replacement and on-demand types, and a tram type may hold metros and people movers
            too: say which types you counted and what is in them. If I ask about one
            operator, add operators [its id, from resolve kind 'operator'] to every call and skip the operator gaps; say
            that routes where its name is only typed ('NS International / DB') are not in. If I ask about a period
            ("the last two years", "since the summer"), add from and to to every call and say which dates you took. If I
            ask about a place ("abroad", "in Germany"), query_trips with group_by 'country' (limit 50) once: its rows
            carry each country's id. Add regions [those ids] to every call; for "abroad" every country but my home one,
            and say how many of those trips also run partly at home.
            Skip the counts by year only for a period of a year or less: over longer ones they show when I started
            recording something.

            Report per kind of gap how many trips it affects, with a few examples and their links.
            A missing trip property can be fixed from here, but propose a value only when every comparable trip (same
            route or line and operator, same period) has that value, and show me the split. Vehicle types and numbers
            differ per ride: otherwise ask me. With my yes, prepare_edit_trips (a batch at a time), show the preview and
            apply_change. Route types, operators, countries and times are fixed in the app: give me the links.
            If you have no prepare_ tools, my token is read-only: just report.
            """);

    private static GetPromptResult Prompt(string description, string text) => new()
    {
        Description = description,
        Messages = [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = text } }]
    };
}
