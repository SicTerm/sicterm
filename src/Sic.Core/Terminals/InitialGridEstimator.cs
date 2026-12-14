using Sic.Core.State;

namespace Sic.Core.Terminals;

/// <summary>
/// The grid a terminal starts at before its page has measured it: a pane in a tab that is not showing has no page yet (TabView
/// holds the selected tab's content alone), so its pseudoconsole starts at this estimate and is resized once, to the page's own
/// measure, when the tab is first shown. The estimate only has to be close: what the program draws before that is redrawn at
/// the page's size.
/// </summary>
public static class InitialGridEstimator
{
    /// <summary>The smallest grid an estimate gives, whatever the room: a program started narrower wraps its first screen badly.</summary>
    public const int MinColumns = 40, MinRows = 12;

    /// <summary>The largest; past it an estimate is taken from a measure gone wrong rather than from a real pane.</summary>
    public const int MaxColumns = 1000, MaxRows = 500;

    /// <summary>A cell's size as a share of the font size when no terminal has been measured yet: about right for the monospace fonts offered.</summary>
    public const double FallbackCellWidth = 0.6, FallbackCellHeight = 1.2;

    /// <summary>
    /// The grid for a terminal area of <paramref name="width"/> by <paramref name="height"/> device-independent pixels, at
    /// <paramref name="cell"/> (a shown terminal's area over its grid) when known, or the fallback share of
    /// <paramref name="fontSize"/>.
    /// </summary>
    public static (int Columns, int Rows) Estimate(double width, double height, double fontSize, (double Width, double Height)? cell = null)
    {
        var font = double.IsFinite(fontSize) && fontSize > 0 ? Math.Clamp(fontSize, TerminalOptions.MinFontSize, TerminalOptions.MaxFontSize) : 14;
        var (cellWidth, cellHeight) = cell is { } measured && measured.Width > 0 && measured.Height > 0 && double.IsFinite(measured.Width) && double.IsFinite(measured.Height)
            ? measured
            : (font * FallbackCellWidth, font * FallbackCellHeight);
        return (Fit(width, cellWidth, MinColumns, MaxColumns), Fit(height, cellHeight, MinRows, MaxRows));
    }

    /// <summary>
    /// The grid for <paramref name="pane"/> in a tab laid out as <paramref name="tree"/> over a content area of
    /// <paramref name="areaWidth"/> by <paramref name="areaHeight"/>, less each pane's own <paramref name="chromeWidth"/> and
    /// <paramref name="chromeHeight"/> (its header and borders). Null when the pane is not in the tree.
    /// </summary>
    public static (int Columns, int Rows)? ForPane(PaneNode tree, string pane, double areaWidth, double areaHeight, double divider,
        double chromeWidth, double chromeHeight, double fontSize, (double Width, double Height)? cell = null)
    {
        if (!(double.IsFinite(areaWidth) && double.IsFinite(areaHeight)) || areaWidth <= 0 || areaHeight <= 0) return null;
        var placement = PaneLayout.Arrange(tree, areaWidth, areaHeight, Math.Max(0, divider)).Panes.FirstOrDefault(item => item.Pane == pane);
        if (placement is null) return null;
        return Estimate(placement.Rect.Width - Math.Max(0, chromeWidth), placement.Rect.Height - Math.Max(0, chromeHeight), fontSize, cell);
    }

    private static int Fit(double room, double cell, int min, int max) =>
        double.IsFinite(room) && room > 0 ? (int)Math.Clamp(Math.Floor(room / cell), min, max) : min;
}
