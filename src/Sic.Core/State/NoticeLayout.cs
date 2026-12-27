namespace Sic.Core.State;

/// <summary>An area in the terminal area's own DIPs.</summary>
public readonly record struct NoticeArea(double Left, double Top, double Right, double Bottom)
{
    public bool IsEmpty => !(Right > Left && Bottom > Top);
}

/// <summary>Where a notice goes: its distance from the terminal area's left, right and bottom edges, and the most height it takes.</summary>
public readonly record struct NoticePlace(double Left, double Right, double Bottom, double MostHeight);

/// <summary>
/// Where a notice lies over the terminals. It takes no room from them, so one that comes, changes or goes resizes no terminal, and
/// it covers terminals only: never a pane's header or find bar, the tab strip, or Team Comms beside the panes.
/// </summary>
public static class NoticeLayout
{
    /// <summary>The most of a pane's terminal its own rows cover, or a line and its buttons, in DIPs, where that is more. What does not fit scrolls.</summary>
    public const double MostPaneShare = 0.5, PaneLine = 56;

    /// <summary>How far apart two panes' lower edges may be and still both be the lowest, for layout rounding.</summary>
    private const double Slack = 1;

    /// <summary>
    /// The window's notice, at the foot of the terminals along the lower edge of the shown tab: across the panes, its lower edge at the
    /// highest of those terminals' lower edges, and no higher than the lowest of their upper edges, however little that leaves: none
    /// where a terminal has no room itself, until it has some. With no pane laid out, across the whole area between
    /// <paramref name="stripTop"/> and <paramref name="stripBottom"/>, what the tab strip takes at either edge.
    /// </summary>
    /// <param name="panes">Each pane shown, and its terminal within it: the pane less its header and find bar.</param>
    public static NoticePlace OverWindow(double width, double height, IEnumerable<(NoticeArea Pane, NoticeArea Terminal)> panes, double stripTop, double stripBottom)
    {
        var shown = panes.Where(item => !item.Pane.IsEmpty).ToList();
        if (shown.Count == 0) return new(0, 0, Math.Max(0, stripBottom), Math.Max(0, height - stripTop - stripBottom));
        var foot = shown.Max(item => item.Pane.Bottom);
        var lowest = shown.Where(item => item.Pane.Bottom >= foot - Slack).ToList();
        var bottom = lowest.Min(item => item.Terminal.Bottom);
        var top = lowest.Max(item => item.Terminal.Top);
        return new(Math.Max(0, shown.Min(item => item.Pane.Left)), Math.Max(0, width - shown.Max(item => item.Pane.Right)), Math.Max(0, height - bottom), Math.Max(0, bottom - top));
    }

    /// <summary>The most height a pane's own rows take over its terminal, <paramref name="terminalHeight"/> high; never more than that.</summary>
    public static double MostOverPane(double terminalHeight) =>
        terminalHeight > 0 ? Math.Min(terminalHeight, Math.Max(PaneLine, terminalHeight * MostPaneShare)) : 0;

    /// <summary>Whether a notice given <paramref name="room"/> can be seen in it at all: by more than layout rounding.</summary>
    public static bool HasRoom(double room) => room > 0.5;

    /// <summary>Whether a notice <paramref name="content"/> high scrolls in <paramref name="room"/>: a part of it is out of view, by more than layout rounding, and a part in view.</summary>
    public static bool Scrolls(double content, double room) => HasRoom(room) && content - room > 0.5;
}
