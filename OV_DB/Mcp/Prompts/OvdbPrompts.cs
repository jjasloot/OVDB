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
        return Prompt($"My {which} in review", $"""
            Give me a review of my travel in {which}{soFar}, from OVDB.

            How to go about it:
            1. query_trips with filter from {which - 1}-01-01 to {which}-12-31 and group_by 'year': the totals of {which} and
               {which - 1} in one call. Compare trips and km. Compare hours only when both years have a similar
               trips_without_duration; otherwise leave hours out of the comparison and say why.
            2. query_trips for {which} grouped by 'month' (limit 12), by 'route_type', by 'country' (limit 50) and by
               'operator' (limit 10). If a result says it is truncated, say so rather than leaving groups out silently.
               With overlapping groups (countries, operators), quote 'total' for the overall figure, never a sum.
            3. Records for {which}: query_trips listing trips with sort 'longest' (limit 3), sort 'speed_kmh' (limit 3) and
               sort 'arrival_delay_min' (limit 3, the worst delays). Leave out a record the data does not have.
            4. query_trips for {which} grouped by 'line_number' (limit 10): the lines ridden most often. Leave out
               '(no line number)', or say what it is.
            5. get_achievements: mention what is dated {which}. It dates only the latest tier of each achievement, on the
               default map, so say that the list may be incomplete.
            6. render_map with subject 'trips' and the same date filter, to show the year at a glance.

            Write it as a short, friendly review with a few headings: the year in numbers (with the change from
            {which - 1}), where I went and how, the records, the lines I rode most, and one or two things that stand out.
            Only use figures the tools returned.
            """);
    }

    [McpServerPrompt(Name = "new_stations_near", Title = "New stations near …")]
    [Description("Lines around a station or town ranked by how many of their stations are new to you. No timetables: where, not when.")]
    public static GetPromptResult NewStationsNear(
        [Description("A station or town, e.g. 'Zwolle' or 'Basel SBB'.")] string place,
        [Description("train (default), tram, subway, light_rail, bus or ferry.")] string? mode = null)
    {
        if (string.IsNullOrWhiteSpace(place))
        {
            throw new McpException("Name a station or town to look around.");
        }
        var kind = string.IsNullOrWhiteSpace(mode) ? "train" : mode.Trim().ToLowerInvariant();
        return Prompt($"New stations near {place}", $"""
            Which {kind} lines around {place.Trim()} would get me to stations I have not been to yet?

            How to go about it:
            1. resolve with kind 'station' and query '{place.Trim()}' (for a town: its main station). If several fit, ask me which.
            2. osm_find_lines with that station_id, route_type '{kind}' and limit 100. A line comes once per direction and
               variant: keep one relation per line (ref).
            3. Prefer stopping services (S-Bahn, RS, RB, Sprinter, TER, Regio, stoptrein): they call at more stations than
               intercities. For at most five lines, osm_line_stops: the stops where I have no visit at all, and which of
               them are OVDB stations. That is five lookups in all: OpenStreetMap lookups are limited to
               {OsmLineService.LookupsPerMinute} a minute, the line search used one, and repeats are free. If you hit the
               limit, wait the seconds the error names and say so.
            4. Count each station once. Lines share stops: rank the lines by new stations, and for each line below the
               first, say how many it adds beyond the lines above it. A stop that maps to another name of a station I have
               used (a border station's two national names, say) is not new.
            5. For the best line, line_history shows what I know along it, and render_map with subject 'line' (its
               osm_relation_id) draws it with my visits.
            If no line has a new station, say so plainly, and instead list the stations on these lines where I only
            stopped and never got on or off: those are the next places to get off. Skip step 5 then.

            Answer with a short ranked list — line, where it runs, how many new stations and which — and the picture.
            OVDB has no timetables: give no times, frequencies, connections or travel durations, and do not guess them.
            For when to go, point me to the operator's journey planner.
            """);
    }

    [McpServerPrompt(Name = "triage_traewelling_inbox", Title = "Triage my Träwelling inbox")]
    [Description("Go through the check-ins waiting in OVDB and the trips whose check-in changed, and sort them out one by one.")]
    public static GetPromptResult TriageTraewellingInbox(
        [Description("Only the check-ins of this day, YYYY-MM-DD. Default: the whole inbox.")] string? date = null)
    {
        var day = string.IsNullOrWhiteSpace(date) ? "" : $" and date {date.Trim()}";
        var conflictsNote = string.IsNullOrWhiteSpace(date) ? "" : " Conflicts are not filtered by date: say so if any are from other days.";
        return Prompt("Triage my Träwelling inbox", $"""
            Help me sort out my Träwelling inbox in OVDB.

            How to go about it:
            1. traewelling_inbox with kind 'unimported', limit 100{day}, and with kind 'conflicts'. If 'total' is more than
               'returned', say how many are left out.{conflictsNote}
            2. For each waiting check-in, find the route I rode: resolve with kind 'route' and query '<from> => <to>' (the
               check-in's station or stop names). Keep only routes whose two ends are those stations, in that order, and
               whose km is close to the check-in's: a route that runs further is the wrong one, as its km would be counted.
               With several, prefer the one with the check-in's line number, else the one with the latest last_trip, and
               list the others. With none, try a shorter query (each stop's own name); with still none, the line can be
               imported from OpenStreetMap (osm_find_lines with its ref and route_type, then osm_line_stops).
            3. Check for rides already recorded: query_trips with filter dates [the check-ins' dates]. A check-in at the
               same time as a trip I already have is probably a duplicate.
            4. Show me one table first, without changing anything: per check-in its date, line, from → to, and what you
               propose — import onto route X, import a new route, or ignore (a duplicate, or a test check-in). Flag a
               check-in whose line differs from the route's line number. Per conflict: apply_times when only the times
               moved, reimport when it now starts or ends elsewhere, dismiss when my trip is right as it is. A check-in
               deleted on Träwelling can only be dismissed here.
            5. Ask me which to do. Then one at a time: prepare it, show me the preview and its warnings, and apply_change
               only after my yes.
               - Onto an existing route: prepare_add_trip with traewelling_status_id and the route_id.
               - A new route: prepare_import_route without then_add_trip, apply it after my yes, then prepare_add_trip with
                 the new route_id and traewelling_status_id (then_add_trip would leave the check-in in the inbox).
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
            2. query_trips with group_by 'route_type', 'operator+route_type' and 'country' (one call each): the groups
               '(no type)', '(no operator) · <type>' and '(no country)' count the trips with that gap. Walking, cycling and
               other types that are not public transport have no operator by nature: report them apart, not as gaps.
            3. Times: query_trips with group_by 'hour+year', sort 'key' and order 'desc'. The '(no start time) · <year>'
               groups show whether trips without times are old history or recent gaps. Do not list their routes.
            4. To name the routes, only for a gap that exists: query_trips with filter route_types [the public-transport
               types with the gap], group_by 'operator+route', sort 'key' and order 'desc' — the '(no …)' groups come
               first; stop once they end. These groups carry no link: for a few examples, resolve with kind 'route' gives it.
            5. For the one or two properties I use most: query_trips with filter properties [{key, missing: true}] and the
               public-transport route types, first with group_by 'route_type' for the counts, then listed with
               show_properties ["*"] (limit 20) for examples. A trip with a related property instead (a locomotive number
               where others have a vehicle type) is not a gap.
            6. Property keys that look like typos or near-duplicates of another key (from get_profile).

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
