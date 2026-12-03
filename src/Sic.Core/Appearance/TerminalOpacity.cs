namespace Sic.Core.Appearance;

/// <summary>
/// How solid the terminals' background is, in percent (Settings → Terminal opacity; docs/decisions/window-transparency.md).
/// Below 100 what is behind the window shows through the background of every terminal while their text stays solid, as
/// Windows Terminal's opacity has it. 100, the default, is the terminals as they always were. Window opacity, which fades
/// the whole window with its text, is a separate setting.
/// </summary>
public static class TerminalOpacity
{
    /// <summary>The least solid the background goes; the text stays solid, so this is about the background still reading as the terminal's.</summary>
    public const int Min = 20;
    public const int Max = 100;

    public static int Clamp(int percent) => Math.Clamp(percent, Min, Max);

    /// <summary>Whether the terminals let the window's backdrop show through.</summary>
    public static bool SeeThrough(int percent) => Clamp(percent) < Max;

    /// <summary>The background's alpha, 0 to 1, for the page.</summary>
    public static double Alpha(int percent) => Clamp(percent) / 100.0;

    /// <summary>
    /// The backdrop the window needs, a <see cref="ChromeStyle"/> word. A frosted or clear chrome keeps its own; under a solid
    /// chrome, see-through terminals need the clear backdrop, since the solid chrome's own backdrop (Mica) is not see-through.
    /// The chrome is still painted solid over it.
    /// </summary>
    public static string Backdrop(string? chrome, int percent)
    {
        var style = ChromeStyle.Normalize(chrome);
        return style == ChromeStyle.Solid && SeeThrough(percent) ? ChromeStyle.Clear : style;
    }
}
