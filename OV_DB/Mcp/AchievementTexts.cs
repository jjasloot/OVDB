#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace OV_DB.Mcp;

/// <summary>
/// The names and descriptions of achievements, as the app shows them. They exist only in the
/// frontend's translation files, so those are embedded (see OV_DB.csproj) and read here rather
/// than copied: a renamed achievement is renamed in one place.
/// </summary>
public static class AchievementTexts
{
    private sealed record Texts(Dictionary<string, (string Name, string? Description)> Families, string? SubdivisionsDescription);

    private static readonly Lazy<Texts> English = new(() => Load("en"));
    private static readonly Lazy<Texts> Dutch = new(() => Load("nl"));

    /// <summary>A fixed family's name and description; null when the translations do not know the key.</summary>
    public static (string Name, string? Description)? Family(string key, bool dutch) =>
        (dutch ? Dutch : English).Value.Families.TryGetValue(key, out var texts) ? texts : null;

    /// <summary>The shared description of the families generated per country.</summary>
    public static string? SubdivisionsDescription(bool dutch) => (dutch ? Dutch : English).Value.SubdivisionsDescription;

    private static Texts Load(string language)
    {
        var families = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
        string? subdivisions = null;

        using var stream = typeof(AchievementTexts).Assembly.GetManifestResourceStream($"OV_DB.i18n.{language}.json");
        if (stream == null)
        {
            return new Texts(families, subdivisions);
        }
        using var document = JsonDocument.Parse(stream);
        if (!document.RootElement.TryGetProperty("STATS", out var stats)
            || !stats.TryGetProperty("ACHIEVEMENTS", out var achievements))
        {
            return new Texts(families, subdivisions);
        }

        if (achievements.TryGetProperty("SUBDIVISIONS_DESC", out var description))
        {
            subdivisions = description.GetString();
        }
        if (achievements.TryGetProperty("FAMILY", out var family))
        {
            foreach (var entry in family.EnumerateObject())
            {
                if (entry.Value.TryGetProperty("NAME", out var name) && name.GetString() is { Length: > 0 } text)
                {
                    families[entry.Name] = (text, entry.Value.TryGetProperty("DESC", out var desc) ? desc.GetString() : null);
                }
            }
        }
        return new Texts(families, subdivisions);
    }
}
