namespace Sic.Core.Appearance;

/// <summary>
/// The colors of Hand back in a sub-agent's pane header (RRGGBB), which stands out for as long as the user has the pane: the accent, with the theme's words for it where those read on it,
/// else black or white. Under the pointer and pressed the fill moves away from its words, so they read there at least as well; an accent button's moves toward them in some themes,
/// and the accent may be one the user chose, which no theme's words were picked for.
/// </summary>
public sealed record HandBackColors(string Fill, string Ink, string Hover, string Pressed)
{
    public static HandBackColors For(string accent, string accentText, ContrastNeeds needs)
    {
        var fill = LimitColors.Over(accent, "000000");
        var ink = LimitColors.Over(accentText, fill);
        if (Contrast(ink, fill) < needs.Text) ink = Contrast("FFFFFF", fill) >= Contrast("000000", fill) ? "FFFFFF" : "000000";
        var away = Contrast(ink, "000000") >= Contrast(ink, "FFFFFF") ? "000000" : "FFFFFF";
        // No ink reaches a high contrast on a color of middle lightness, which then gives way as far as it must.
        for (var step = 0; step < 20 && Contrast(ink, fill) < needs.Text; step++) fill = Toward(fill, away, "0D");
        return new(fill, ink, Toward(fill, away, "1A"), Toward(fill, away, "33"));
    }

    private static double Contrast(string ink, string surface) => PanelColors.Worst(ink, [surface]);
    private static string Toward(string color, string other, string share) => LimitColors.Over(other + share, color);
}
