namespace Sic.Core.Appearance;

/// <summary>
/// How solid the terminals' background is, in percent (Settings → Terminal opacity, or Ctrl+Shift+wheel over a terminal;
/// docs/decisions/window-transparency.md). Below 100 what is behind the window shows through the background of every terminal
/// while their text stays solid, as Windows Terminal's opacity has it. It takes a frosted or clear <see cref="ChromeStyle"/>:
/// the solid chrome's backdrop, Mica, is not see-through, so under it the terminals are solid whatever is saved, and the
/// saved share comes back with the chrome. <see cref="BarOpacity"/> does the same for the bars and the panel.
/// </summary>
public static class TerminalOpacity
{
    /// <summary>The least solid the background goes; the text stays solid, so this is about the background still reading as the terminal's.</summary>
    public const int Min = 20;
    public const int Max = 100;
    /// <summary>What one step of Ctrl+Shift+wheel moves it by.</summary>
    public const int Step = 5;

    public static int Clamp(int percent) => Math.Clamp(percent, Min, Max);

    /// <summary>Whether the terminals let the window's backdrop show through.</summary>
    public static bool SeeThrough(int percent) => Clamp(percent) < Max;

    /// <summary>The background's alpha, 0 to 1, for the page.</summary>
    public static double Alpha(int percent) => Clamp(percent) / 100.0;

    /// <summary>The share the terminals are painted at under that chrome: the saved one under a frosted or clear chrome, solid under the solid one.</summary>
    public static int Effective(string? chrome, int percent) => ChromeStyle.SeeThrough(chrome) ? Clamp(percent) : Max;
}

/// <summary>
/// How solid the rail, the panel, the tab strip and the status bar are under a frosted or clear <see cref="ChromeStyle"/>, in
/// percent (Settings → Bar and panel opacity; December 3, 2026). The default is the share those chromes always had. The panel,
/// which holds the most text, stays a little more solid than the bars at every setting, as it always was.
/// </summary>
public static class BarOpacity
{
    /// <summary>The least solid the bars go: their names and icons are inked against the theme's solid colors, and still read here.</summary>
    public const int Min = 30;
    public const int Max = 100;
    /// <summary>The rail's share before the setting existed (0.55), and so the default.</summary>
    public const int Default = 55;
    /// <summary>The panel's share at the default (0.72); it closes on solid as the bars do.</summary>
    private const double PanelAtDefault = 0.72;

    public static int Clamp(int percent) => Math.Clamp(percent, Min, Max);

    /// <summary>The rail's, the strip's and the status bar's alpha, 0 to 1.</summary>
    public static double RailAlpha(int percent) => Clamp(percent) / 100.0;

    /// <summary>The panel's alpha, 0 to 1: as far from solid as the rail is, scaled as it was at the default (0.72 to the rail's 0.55).</summary>
    public static double PanelAlpha(int percent) => 1 - (1 - RailAlpha(percent)) * (1 - PanelAtDefault) / (1 - Default / 100.0);
}
