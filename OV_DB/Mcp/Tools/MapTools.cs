#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OV_DB.Mcp.Rendering;
using OVDB_database.Database;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Tools;

#pragma warning disable IDE1006, CA1707 // snake_case tool parameters: see TripTools

[McpServerToolType]
public class MapTools(OVDBDatabaseContext dbContext, DiagramDataService data, IDiagramRenderer renderer, DiagramCache cache, McpLookups lookups)
{
    private static readonly string[] Subjects = ["trips", "journey", "stations", "line"];

    // OpenWorld because of subject 'line', which reads the line from OpenStreetMap.
    [McpServerTool(Name = "render_map", Title = "Draw a diagram", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(
        "Draws a picture (PNG) of the user's travel: a diagram, not a map — lines and station names on a plain canvas, no " +
        "background. subject 'trips': the routes of the trips matching 'filter' (same filter as query_trips, so dates, " +
        "near, regions all work), coloured by route type, with the stations the user visited along them and the named ends of " +
        "walks and other non-rail routes; with a regions filter the picture is cut to those regions. subject 'journey': one " +
        "day ('date') or given trips ('trip_ids'), legs numbered in the order ridden, with times at the stations. subject " +
        "'stations': the given 'station_ids', or every station of one 'region_id', coloured by the user's own record " +
        "(got on/off, stopped, or not visited), over the user's own routes there (other railway lines are not drawn). " +
        "subject 'line': a line from OpenStreetMap ('osm_relation_id' from osm_find_lines, optionally the section 'from_stop' to " +
        "'to_stop') drawn dashed over the user's own routes, its stops coloured by what is known of the user there — the " +
        "picture to go with line_history. " +
        "Use it when a picture answers better than a table (\"where have I been in Germany?\", \"show my trip on 3 May\"); " +
        "for numbers use query_trips. An image costs tokens in proportion to its size: keep 'medium' unless detail is needed.")]
    public async Task<CallToolResult> RenderMap(
        ClaimsPrincipal? user,
        [Description("What to draw: 'trips', 'journey', 'stations' or 'line'.")] string subject,
        [Description("For subject 'trips': which trips, exactly as in query_trips. Leave out for everything (slow for a large history — prefer a region or a year).")] TripFilter? filter = null,
        [Description("For subject 'journey': the day, YYYY-MM-DD. For subject 'line': the line as OpenStreetMap had it that day (leave out for now).")] string? date = null,
        [Description("For subject 'journey', instead of date: the trips to draw (at most 50).")] int[]? trip_ids = null,
        [Description("For subject 'stations': station ids from resolve (at most 50).")] int[]? station_ids = null,
        [Description("For subject 'stations', instead of station_ids: every station of this region (from resolve, kind 'region'), up to 3000.")] int? region_id = null,
        [Description("For subject 'line': the relation's id, from osm_find_lines.")] long? osm_relation_id = null,
        [Description("For subject 'line': first stop of a section, an osm_stop_id from osm_line_stops.")] long? from_stop = null,
        [Description("For subject 'line': last stop of the section.")] long? to_stop = null,
        [Description("'small', 'medium' (default, about 800×600) or 'large' (four times the area and the tokens).")] string? size = null,
        [Description("'light' (default) or 'dark'.")] string? theme = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var what = subject?.Trim().ToLowerInvariant();
        if (what == null || !Subjects.Contains(what))
        {
            throw new McpException($"subject must be one of: {string.Join(", ", Subjects)}.");
        }
        var budget = (size?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "medium" => DiagramRequest.DefaultPixelBudget,
            "small" => DiagramRequest.DefaultPixelBudget / 2,
            "large" => DiagramRequest.MaxPixelBudget,
            _ => throw new McpException("size must be 'small', 'medium' or 'large'.")
        };
        var dark = (theme?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "light" => false,
            "dark" => true,
            _ => throw new McpException("theme must be 'light' or 'dark'.")
        };

        // Same question, same data: same picture. The data version makes a new trip or a newly
        // marked station show up at once rather than after the cache's five minutes.
        var key = JsonSerializer.Serialize(new { userId, what, filter, date, trip_ids, station_ids, region_id, osm_relation_id, from_stop, to_stop, budget, dark, version = await DataVersionAsync(userId, cancellationToken) });
        if (cache.TryGet<CallToolResult>(key, out var cached))
        {
            return cached;
        }

        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);
        var drawn = what switch
        {
            "trips" => await data.ForTripsAsync(userId, filter, dutch, cancellationToken),
            "journey" => await data.ForJourneyAsync(userId, date, trip_ids, dutch, cancellationToken),
            "line" => await data.ForLineAsync(userId, osm_relation_id, from_stop, to_stop, date, cancellationToken),
            _ => await data.ForStationsAsync(userId, station_ids, cancellationToken, region_id)
        };

        DiagramResult image;
        try
        {
            image = renderer.Render(drawn.Request with { PixelBudget = budget, Dark = dark });
        }
        catch (ArgumentException)
        {
            throw new McpException("There is nothing to draw for this subject.");
        }

        var summary = new RenderSummary
        {
            Subject = what,
            Width = image.Width,
            Height = image.Height,
            Routes = drawn.Routes > 0 ? drawn.Routes : null,
            Trips = drawn.Trips > 0 ? drawn.Trips : null,
            StationsDrawn = image.StationsDrawn,
            StationsLabelled = image.Labels.Select(l => l.Station).Distinct().Count(),
            Legend = drawn.Request.Legend.Count > 0 ? drawn.Request.Legend.Select(l => l.Label).ToList() : null,
            Notes = drawn.Notes.Count > 0 ? drawn.Notes : null
        };
        var result = new CallToolResult
        {
            Content =
            [
                ImageContentBlock.FromBytes(image.Png, "image/png"),
                new TextContentBlock { Text = JsonSerializer.Serialize(summary, McpSetup.JsonOptions) }
            ]
        };
        cache.Set(key, result);
        return result;
    }

    /// <summary>Changes whenever something a diagram shows could have: a trip, a route or a station visit added or removed.</summary>
    private async Task<string> DataVersionAsync(int userId, CancellationToken cancellationToken)
    {
        var owned = dbContext.RouteInstances.AsNoTracking().Where(ri => ri.Route.RouteMaps.Any(rm => rm.Map.UserId == userId));
        var trips = await owned.CountAsync(cancellationToken);
        var newestTrip = await owned.MaxAsync(ri => (int?)ri.RouteInstanceId, cancellationToken) ?? 0;
        var visits = dbContext.StationVisits.AsNoTracking().Where(v => v.UserId == userId);
        var visitCount = await visits.CountAsync(cancellationToken);
        var newestVisit = await visits.MaxAsync(v => (long?)v.Id, cancellationToken) ?? 0;
        return $"{trips}.{newestTrip}.{visitCount}.{newestVisit}";
    }
}

public sealed class RenderSummary
{
    public string Subject { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int? Routes { get; set; }
    public int? Trips { get; set; }
    /// <summary>Station dots in the picture.</summary>
    public int StationsDrawn { get; set; }
    /// <summary>How many of them have their name written next to them.</summary>
    public int StationsLabelled { get; set; }
    public List<string>? Legend { get; set; }
    public List<string>? Notes { get; set; }
}
