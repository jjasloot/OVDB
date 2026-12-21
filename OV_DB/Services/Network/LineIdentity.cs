using System;
using System.Linq;
using OVDB_database.Models;

namespace OV_DB.Services.Network;

public enum LineMatch
{
    /// <summary>Tagged as different lines: never merged, each has to be ridden.</summary>
    Different,
    /// <summary>Nothing says they differ, so parallel tracks count as one line.</summary>
    Unknown,
    /// <summary>Tagged as the same line: also merged where its tracks spread out.</summary>
    Same
}

/// <summary>
/// Whether two parallel tracks belong to one line. Equivalent tracks (the four between Utrecht and
/// Amsterdam) are one line unless OpenStreetMap says otherwise; a separately numbered line beside
/// another (an S-Bahn next to the main line) is its own.
/// </summary>
public static class LineIdentity
{
    public static LineMatch Compare(NetworkEdgeDraft a, NetworkEdgeDraft b, bool useRefs)
    {
        if (!KindsMix(a.Kind, b.Kind))
            return LineMatch.Different;
        // The line number is the infrastructure's own identity, so it outranks names.
        if (useRefs && a.Ref != null && b.Ref != null)
            return SharesRef(a.Ref, b.Ref) ? LineMatch.Same : LineMatch.Different;
        if (a.Name != null && b.Name != null)
            return a.Name == b.Name ? LineMatch.Same : LineMatch.Different;
        return LineMatch.Unknown;
    }

    /// <summary>
    /// A metro is never the tram above it. Light rail mixes with both: a Stadtbahn is tagged as
    /// tram, light rail or subway from one stretch to the next.
    /// </summary>
    private static bool KindsMix(TrackKind a, TrackKind b) =>
        (a, b) is not ((TrackKind.Subway, TrackKind.Tram) or (TrackKind.Tram, TrackKind.Subway));

    public static bool SharesRef(string a, string b)
    {
        var others = b.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return a.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(others.Contains);
    }
}
