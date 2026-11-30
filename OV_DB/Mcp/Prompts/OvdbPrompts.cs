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
    [Description("A review of one year of travel: totals, highlights, records, new stations and a picture.")]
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
            1. query_trips with filter from {which}-01-01 to {which}-12-31 and group_by 'year' for the totals (trips, km, hours).
               Do the same for {which - 1} to compare. Quote 'total' for overall figures, never a sum of groups that overlap.
            2. query_trips for {which} grouped by 'month', by 'route_type', by 'country' and by 'operator' (limit 10 each).
            3. Records for {which}: query_trips listing trips with sort 'longest' (limit 3), sort 'speed_kmh' (limit 3) and
               sort 'arrival_delay_min' (limit 3, the worst delays). Leave out a record the data does not have (e.g. no times).
            4. query_trips grouped by 'route' with min_count 3: the routes ridden most often.
            5. get_achievements: mention what was reached in {which}, if anything is dated that year.
            6. render_map with subject 'trips' and the same date filter, to show the year at a glance.

            Write it as a short, friendly review with a few headings: the year in numbers (with the change from {which - 1}),
            where I went, the records, and one or two things that stand out. Only use figures the tools returned.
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
            2. osm_find_lines with that station_id and route_type '{kind}'.
            3. For the most promising lines, osm_line_stops: count per line the stops where I have no visit at all, and say
               how many of those are OVDB stations. Check at most five lines: OpenStreetMap lookups are limited to
               {OsmLineService.LookupsPerMinute} a minute (repeats are free), and if you hit the limit, wait and say so.
            4. Rank the lines by new stations. For the best one, line_history shows what I know along it, and render_map with
               subject 'line' (its osm_relation_id) draws it with my visits.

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
        var day = string.IsNullOrWhiteSpace(date) ? "" : $" with date {date.Trim()}";
        return Prompt("Triage my Träwelling inbox", $"""
            Help me sort out my Träwelling inbox in OVDB.

            How to go about it:
            1. traewelling_inbox with kind 'unimported'{day}, and with kind 'conflicts'.
            2. For each waiting check-in, find the route I rode: one of my own routes between the same two stations
               (query_trips with filter stations [both station ids] and stations_match 'all', or resolve with kind 'route'). If I have none,
               the line can be imported from OpenStreetMap (osm_find_lines, osm_line_stops).
            3. Show me one table first, without changing anything: per check-in its date, line, from → to, and what you
               propose — import onto route X, import a new route, or ignore (e.g. a duplicate or a test check-in). Per
               conflict: apply_times when only the times moved, reimport when it now starts or ends elsewhere, dismiss when
               my trip is right as it is. A check-in deleted on Träwelling can only be dismissed here.
            4. Ask me which to do. Then one at a time: prepare it (prepare_add_trip with traewelling_status_id and the
               route_id; prepare_import_route first for a new route, then prepare_add_trip onto it;
               prepare_traewelling_action for ignore, apply_times, reimport or dismiss), show me the preview and its
               warnings, and apply_change only after my yes. Ask about station visits separately; mark none unasked.

            If you have no prepare_ tools, my token is read-only: give me the table, and I will do it in the app.
            """);
    }

    [McpServerPrompt(Name = "find_incomplete_data", Title = "Find incomplete data")]
    [Description("Routes and trips that miss a type, operator, region, times or properties — and what can be fixed from here.")]
    public static GetPromptResult FindIncompleteData() =>
        Prompt("Find incomplete data", """
            Find the gaps in my OVDB data.

            How to go about it:
            1. get_profile, for my route types and the trip properties I use.
            2. query_trips with group_by 'route_type', 'operator' and 'country' (one call each): the groups '(no type)',
               '(no operator)' and '(no country)' count the trips with that gap. With group_by 'hour', '(no start time)'
               counts trips without times.
            3. To name the routes, only for a gap that exists: query_trips with group_by 'operator+route' (or
               'route_type+route'), sort 'key' and order 'desc' — the '(no …)' groups then come first; stop paging
               once they end.
            4. For the one or two properties I use most, query_trips with filter properties [{key, missing: true}] and
               show_properties ["*"]: the trips that lack it.

            Report per kind of gap how many trips and routes it affects, with a few examples and their links.
            A missing trip property can be fixed from here: when the value is clear from similar trips (same line and
            operator), propose it, and with my yes use prepare_edit_trips (a batch at a time), show the preview and
            apply_change. Route types, operators, regions and times are fixed in the app: give me the links.
            If you have no prepare_ tools, my token is read-only: just report.
            """);

    private static GetPromptResult Prompt(string description, string text) => new()
    {
        Description = description,
        Messages = [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = text } }]
    };
}
