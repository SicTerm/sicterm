namespace Sic.Core.State;

/// <summary>
/// How wide the rail's panel may be. The user drags its edge; the width stays between <see cref="MinWidth"/> (the session
/// list's rows and the Settings controls still fit) and <see cref="MaxWidth"/>, and never leaves the terminal area beside it
/// narrower than <see cref="MinTerminalWidth"/>.
/// </summary>
public static class PanelLayout
{
    public const int DefaultWidth = 320, MinWidth = 240, MaxWidth = 560, MinTerminalWidth = 400;

    /// <summary>
    /// The height saved for a Settings drawer nobody has dragged, which it also has until the window is laid out; its least, in
    /// pixels; and the share of the panel's room it may take at most.
    /// </summary>
    public const int DefaultSettingsHeight = 420, MinSettingsHeight = 200;
    public const double MaxSettingsShare = 0.85;

    /// <summary>
    /// The Settings drawer's height for a requested one: at least <see cref="MinSettingsHeight"/>, at most
    /// <see cref="MaxSettingsShare"/> of <paramref name="room"/> (the panel's height under its header), never under the minimum.
    /// With the room unknown (before the window is laid out) only the minimum applies.
    /// </summary>
    public static int ClampSettingsHeight(int requested, double room = double.PositiveInfinity)
    {
        var ceiling = double.IsFinite(room) && room > 0 ? Math.Max(MinSettingsHeight, (int)Math.Floor(room * MaxSettingsShare)) : int.MaxValue;
        return Math.Clamp(requested, MinSettingsHeight, ceiling);
    }

    /// <summary>The strip of the panel left in view above a Settings drawer nobody has dragged: a workspace and a few of its rows, in pixels.</summary>
    public const int SettingsStrip = 180;

    /// <summary>
    /// The height the Settings drawer has while open. One the user dragged (<paramref name="draggedHeight"/>) is kept, fitted to
    /// <paramref name="room"/>. Without one it takes the room but for <see cref="SettingsStrip"/>, at the interface's
    /// <paramref name="textScale"/>, and never less than three quarters of a small room. Always within
    /// <see cref="ClampSettingsHeight"/>; <see cref="DefaultSettingsHeight"/> while the room is unknown.
    /// </summary>
    public static int OpenSettingsHeight(double room, int? draggedHeight, double textScale = 1)
    {
        if (draggedHeight is { } dragged) return ClampSettingsHeight(dragged, room);
        if (!double.IsFinite(room) || room <= 0) return DefaultSettingsHeight;
        return ClampSettingsHeight((int)Math.Round(room - Math.Min(SettingsStrip * textScale, room / 4)), room);
    }

    /// <summary>
    /// The height a drag of the Settings drawer's edge chose, or null when it left the drawer as tall as it was: a click, a slip
    /// sideways, or a pull against the drawer's most or least. The height saved, which a small window may be showing fitted, then stays.
    /// </summary>
    public static int? HeightDraggedTo(double from, double to) => (int)Math.Round(to) is var height && height != (int)Math.Round(from) ? height : null;

    /// <summary>
    /// The width to use for a requested one. <paramref name="sharedWidth"/> is the room the panel and the terminal area share
    /// (the window less the rail); unknown, as when settings load before the window is laid out, it is unbounded. When the
    /// window is too narrow for both floors the panel keeps its own minimum, since a panel narrower than that is no use.
    /// </summary>
    public static int ClampWidth(int requested, double sharedWidth = double.PositiveInfinity)
    {
        var ceiling = double.IsFinite(sharedWidth) ? Math.Min(MaxWidth, (int)Math.Floor(sharedWidth) - MinTerminalWidth) : MaxWidth;
        return Math.Max(MinWidth, Math.Min(requested, ceiling));
    }

    /// <summary>
    /// How much of the title-bar row the caption buttons (minimize, maximize, close) cover that the tab strip and the panel
    /// header must each keep clear, in DIPs. The buttons overlay the window's top-right corner, <paramref name="captionWidth"/>
    /// wide. With the rail on the left they sit over the end of the tab strip. With it on the right the rail takes the first
    /// <paramref name="railWidth"/> of them and the rest reaches over the panel header, and over the end of the tab strip for as
    /// much as the panel, <paramref name="panelWidth"/> wide where it is (sliding, or 0 when shut), leaves uncovered.
    /// </summary>
    public static (double Strip, double Header) CaptionReserve(bool right, double captionWidth, double railWidth, double panelWidth)
    {
        var width = double.IsFinite(captionWidth) ? Math.Max(0, captionWidth) : 0;
        if (!right) return (width, 0);
        var beyondRail = Math.Max(0, width - railWidth);
        return (Math.Max(0, beyondRail - (double.IsFinite(panelWidth) ? Math.Max(0, panelWidth) : 0)), beyondRail);
    }
}
