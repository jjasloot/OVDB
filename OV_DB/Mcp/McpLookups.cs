#nullable enable
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using OVDB_database.Database;
using OVDB_database.Enums;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp;

/// <summary>
/// What every tool needs around its own query: who is asking, in which language, how to link back
/// to the app, and the region hierarchy (small, and read without its polygons).
/// </summary>
public class McpLookups(OVDBDatabaseContext dbContext, IOptions<McpOptions> options)
{
    /// <summary>One heavy filter must not tie up the database.</summary>
    public const int QueryTimeoutSeconds = 15;
    /// <summary>No list a tool returns is longer than this, whatever limit was asked for.</summary>
    public const int MaxRows = 500;

    private RegionIndex? _regions;
    private bool? _dutch;

    /// <summary>The caller's user id, with the query timeout applied to this request's database context.</summary>
    public int Begin(ClaimsPrincipal? user)
    {
        var userId = user.GetUserId();
        if (userId < 0)
        {
            throw new McpException("Not signed in: this server needs an OVDB access token.");
        }
        if (dbContext.Database.IsRelational())
        {
            dbContext.Database.SetCommandTimeout(QueryTimeoutSeconds);
        }
        return userId;
    }

    public static int Limit(int? requested, int fallback) => Math.Clamp(requested ?? fallback, 1, MaxRows);

    /// <summary>Whether names come out in Dutch (where a Dutch name exists) for this user.</summary>
    public async Task<bool> PrefersDutchAsync(int userId, CancellationToken cancellationToken)
    {
        _dutch ??= await dbContext.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.PreferredLanguage)
            .SingleOrDefaultAsync(cancellationToken) == PreferredLanguage.Dutch;
        return _dutch.Value;
    }

    public static string Pick(bool dutch, string? name, string? nameNL) =>
        (dutch && !string.IsNullOrWhiteSpace(nameNL) ? nameNL : name) ?? "";

    public async Task<RegionIndex> RegionsAsync(CancellationToken cancellationToken)
    {
        if (_regions != null)
        {
            return _regions;
        }
        // Without Geometry: the polygons are megabytes and nothing here draws them.
        var rows = await dbContext.Regions.AsNoTracking()
            .Select(r => new RegionIndex.Entry(r.Id, r.Name, r.NameNL, r.ParentRegionId, r.FlagEmoji, r.IsoCode, r.OriginalName))
            .ToListAsync(cancellationToken);
        return _regions = new RegionIndex(rows);
    }

    private string BaseUrl => options.Value.PublicUrl.TrimEnd('/');
    public string RouteLink(int routeId) => $"{BaseUrl}/admin/routes/{routeId.ToString(CultureInfo.InvariantCulture)}";
    public string RouteTripsLink(int routeId) => $"{BaseUrl}/admin/routes/instances/{routeId.ToString(CultureInfo.InvariantCulture)}";
    public string MapLink(Guid mapGuid) => $"{BaseUrl}/map/{mapGuid}";
    public string TraewellingLink() => $"{BaseUrl}/admin/traewelling";
    public string ProfileLink() => $"{BaseUrl}/profile";

    public static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string? Day(DateTime? date) => date is { } value ? Day(value) : null;
    /// <summary>A clock-face time at the location, exactly as stored: no offset, no conversion.</summary>
    public static string? LocalTime(DateTime? time) => time?.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
    public static double Km(double value) => Math.Round(value, 1);

    /// <summary>The level of a visit, derived from which dates are set — as the app derives it.</summary>
    public static string VisitLevel(StationVisit visit) =>
        visit.FirstEntryExitDate.HasValue ? VisitLevels.GotOnOff
        : visit.FirstStoppedDate.HasValue ? VisitLevels.Stopped
        : VisitLevels.Undated;
}

public static class VisitLevels
{
    public const string GotOnOff = "got_on_off";
    public const string Stopped = "stopped";
    /// <summary>Marked visited, but with no date at either level yet, so the level is not known.</summary>
    public const string Undated = "visited_undated";
}

/// <summary>The region hierarchy: countries at the top, up to two levels below.</summary>
public sealed class RegionIndex
{
    public sealed record Entry(int Id, string Name, string NameNL, int? ParentId, string? Flag, string? IsoCode, string? OriginalName = null);

    private readonly Dictionary<int, Entry> _byId;

    public RegionIndex(IEnumerable<Entry> entries) => _byId = entries.ToDictionary(e => e.Id);

    public IEnumerable<Entry> All => _byId.Values;
    public Entry? Find(int id) => _byId.GetValueOrDefault(id);
    public bool IsCountry(int id) => _byId.TryGetValue(id, out var entry) && entry.ParentId == null;

    /// <summary>The country a region belongs to (itself, for a country).</summary>
    public Entry? Country(int id)
    {
        var entry = Find(id);
        for (var guard = 0; entry?.ParentId != null && guard < 10; guard++)
        {
            entry = Find(entry.ParentId.Value);
        }
        return entry;
    }

    /// <summary>"Netherlands › Gelderland": enough to tell two regions of the same name apart.</summary>
    public string Path(int id, bool dutch)
    {
        var names = new List<string>();
        var entry = Find(id);
        for (var guard = 0; entry != null && guard < 10; guard++)
        {
            names.Add(McpLookups.Pick(dutch, entry.Name, entry.NameNL));
            entry = entry.ParentId is { } parent ? Find(parent) : null;
        }
        names.Reverse();
        return string.Join(" › ", names);
    }

    /// <summary>Of a station's or route's regions (which include every level), the most specific one.</summary>
    public int? Deepest(IEnumerable<int> regionIds)
    {
        int? best = null;
        var bestDepth = -1;
        foreach (var id in regionIds)
        {
            var depth = 0;
            for (var entry = Find(id); entry?.ParentId != null && depth < 10; entry = Find(entry.ParentId.Value))
            {
                depth++;
            }
            if (depth > bestDepth)
            {
                (best, bestDepth) = (id, depth);
            }
        }
        return best;
    }
}
