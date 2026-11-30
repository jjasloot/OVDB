#nullable enable
using System.Collections.Generic;

namespace OV_DB.Mcp.Rendering;

/// <summary>A position in degrees (WGS 84).</summary>
public readonly record struct DiagramPoint(double Lon, double Lat);

/// <summary>How a station is drawn: by what is known about the user having been there.</summary>
public enum DiagramStationStyle
{
    /// <summary>The user got on or off here: open dot, emphasised label.</summary>
    GotOnOff,
    /// <summary>A train the user was on stopped here: filled dot.</summary>
    Stopped,
    /// <summary>A line of theirs passes; unknown whether it stopped: small muted dot.</summary>
    Passed,
    /// <summary>Not visited, drawn because that is the question: hollow muted dot.</summary>
    NotVisited,
    /// <summary>No statement about visits (a journey's stops, say): plain filled dot.</summary>
    Plain
}

/// <param name="Points">The line, in order. At least two points.</param>
/// <param name="Colour">Stroke colour as #RRGGBB.</param>
/// <param name="Dashed">A planned line rather than a ridden one.</param>
/// <param name="Badge">Short text in a disc at the middle of the line, e.g. a journey's leg number.</param>
/// <param name="Offset">Pixels to shift the line sideways (right of its direction when positive), so lines on one track show side by side.</param>
public sealed record DiagramLine(IReadOnlyList<DiagramPoint> Points, string Colour, bool Dashed = false, string? Badge = null, float Offset = 0f);

/// <param name="Priority">Lower is labelled first when labels compete for room.</param>
/// <param name="MustLabel">Always gets a label, whatever the crowding.</param>
/// <param name="Detail">A second, smaller label line: times at this station, for instance.</param>
public sealed record DiagramStation(
    string Name, double Lat, double Lon, DiagramStationStyle Style, int Priority,
    bool MustLabel = false, string? Detail = null);

/// <summary>One legend row: a line sample (colour, dashed or not) or a station dot sample.</summary>
public sealed record DiagramLegendEntry(string Label, string? LineColour = null, bool Dashed = false, DiagramStationStyle? Station = null);

/// <param name="PixelBudget">Roughly width × height; the canvas takes the subject's aspect ratio within it.</param>
public sealed record DiagramRequest(
    IReadOnlyList<DiagramLine> Lines,
    IReadOnlyList<DiagramStation> Stations,
    IReadOnlyList<DiagramLegendEntry> Legend,
    int PixelBudget = DiagramRequest.DefaultPixelBudget,
    bool Dark = false)
{
    /// <summary>800×600: an image costs the model tokens in proportion to its area.</summary>
    public const int DefaultPixelBudget = 480_000;
    public const int MaxPixelBudget = 4 * DefaultPixelBudget;
}

/// <summary>A label as placed, in pixels: what the no-overlap guarantee is checked against.</summary>
public sealed record DiagramLabel(string Station, float X, float Y, float Width, float Height);

public sealed record DiagramResult(byte[] Png, int Width, int Height, IReadOnlyList<DiagramLabel> Labels, int StationsDrawn);

/// <summary>
/// Draws a diagram, not a map: lines, stations, a scale bar and a legend on a plain canvas. No
/// tiles, no place names, no region outlines — orientation comes from the station names.
/// </summary>
public interface IDiagramRenderer
{
    /// <exception cref="System.ArgumentException">There is nothing to draw.</exception>
    DiagramResult Render(DiagramRequest request);
}
