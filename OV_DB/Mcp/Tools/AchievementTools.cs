#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OV_DB.Models;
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

[McpServerToolType]
public class AchievementTools(OVDBDatabaseContext dbContext, IAchievementService achievements, IFeatureService features, McpLookups lookups)
{
    [McpServerTool(Name = "get_achievements", Title = "Achievements", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "The user's achievements on one of their maps: for each, the current value, the tiers earned (with the date the " +
        "latest was reached) and how far it is to the next tier. Good for \"what am I close to?\" and \"what have I unlocked?\". " +
        "Achievements are per map; without a map the user's default map is used.")]
    public async Task<AchievementsResult> GetAchievements(
        ClaimsPrincipal? user,
        [Description("Map id (get_profile lists them). Default: the user's default map.")] int? map = null,
        CancellationToken cancellationToken = default)
    {
        var userId = lookups.Begin(user);
        var dutch = await lookups.PrefersDutchAsync(userId, cancellationToken);

        // The app shows achievements to everyone, to administrators only, or to nobody
        // (Features:Achievements). That is a question about the account, so it is answered from the
        // account — the token's principal deliberately never says "admin". It unlocks nothing but
        // the user's own achievements.
        var isAdministrator = await dbContext.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsAdmin)
            .SingleOrDefaultAsync(cancellationToken);
        if (!features.IsVisible(features.Achievements, isAdministrator))
        {
            throw new McpException("Achievements are not switched on for this account on this OVDB server.");
        }

        var maps = await dbContext.Maps.AsNoTracking()
            .Where(m => m.UserId == userId)
            .OrderByDescending(m => m.Default)
            .ThenBy(m => m.OrderNr)
            .Select(m => new { m.MapId, m.MapGuid, m.Name, m.NameNL })
            .ToListAsync(cancellationToken);
        var chosen = map == null ? maps.FirstOrDefault() : maps.FirstOrDefault(m => m.MapId == map);
        if (chosen == null)
        {
            throw new McpException(map == null
                ? "This user has no maps yet, so there are no achievements."
                : $"Not one of this user's maps: {map}. get_profile lists the maps with their ids.");
        }

        var built = await achievements.BuildAsync(chosen.MapGuid, userId, cancellationToken);
        var families = built.Families.Select(family => Describe(family, dutch)).ToList();
        return new AchievementsResult
        {
            Map = McpLookups.Pick(dutch, chosen.Name, chosen.NameNL),
            MapId = chosen.MapId,
            Families = families,
            Note = families.Count == 0 ? "No trips on this map yet, so there is nothing to unlock." : null
        };
    }

    private static AchievementItem Describe(AchievementFamilyDTO family, bool dutch)
    {
        // Fixed families are named by the app's translations; the ones generated from data (one
        // per country) carry their own name and share one description.
        var texts = AchievementTexts.Family(family.Key, dutch);
        var generatedName = McpLookups.Pick(dutch, family.Name, family.NameNL);
        return new AchievementItem
        {
            Key = family.Key,
            Name = generatedName.Length > 0 ? generatedName : texts?.Name ?? family.Key,
            Description = generatedName.Length > 0 ? AchievementTexts.SubdivisionsDescription(dutch) : texts?.Description,
            Unit = family.Unit,
            Value = Math.Round(family.CurrentValue, 1),
            Tiers = $"{family.EarnedTiers} of {family.TotalTiers}",
            Reached = family.CurrentTier == null ? null : new AchievementTier
            {
                Threshold = family.CurrentTier.Threshold,
                On = McpLookups.Day(family.CurrentTier.EarnedOn)
            },
            Next = family.NextTier == null ? null : new AchievementTier
            {
                Threshold = family.NextTier.Threshold,
                ToGo = Math.Round(Math.Max(0, family.NextTier.Threshold - family.CurrentValue), 1),
                ProgressPercent = (int)Math.Round(Math.Clamp(family.ProgressToNext, 0, 1) * 100)
            },
            Complete = family.NextTier == null && family.EarnedTiers > 0 ? true : null
        };
    }
}

public sealed class AchievementsResult
{
    public string Map { get; set; } = "";
    public int MapId { get; set; }
    public List<AchievementItem> Families { get; set; } = [];
    public string? Note { get; set; }
}

public sealed class AchievementItem
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>What the numbers are in: km, kmh, hours, minutes or count.</summary>
    public string? Unit { get; set; }
    public double Value { get; set; }
    /// <summary>"2 of 6": tiers earned of the tiers there are.</summary>
    public string Tiers { get; set; } = "";
    /// <summary>The highest tier earned, and when.</summary>
    public AchievementTier? Reached { get; set; }
    /// <summary>The tier being worked towards.</summary>
    public AchievementTier? Next { get; set; }
    public bool? Complete { get; set; }
}

public sealed class AchievementTier
{
    public double Threshold { get; set; }
    public string? On { get; set; }
    public double? ToGo { get; set; }
    public int? ProgressPercent { get; set; }
}
