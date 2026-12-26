namespace Sic.Core.Appearance;

/// <summary>
/// The inks, status marks and selection of the side panel, worked out from any theme rather than chosen per theme, since anyone
/// can add a theme file. The panel is not the tab strip: several light themes put a dark strip over a white panel, so a dot made
/// vivid for the strip fades on the panel. Every ink reaches <see cref="TextContrast"/> and every mark <see cref="MarkContrast"/>
/// (WCAG 1.4.3 and 1.4.11) on each surface a row can have: the panel itself, a card on it, a row under the pointer, a folder's
/// badge on such a row and under the pointer itself, and the selected row; and the window's base, where the same inks are used
/// beside the panel. A theme's color that already reads is kept as it is.
/// </summary>
public static class PanelColors
{
    public const double TextContrast = 4.5;
    public const double MarkContrast = 3.0;
    /// <summary>How much stronger the main text is than the stronger of the two quieter inks, at least.</summary>
    public const double MainLead = 1.2;
    /// <summary>How far the selected row's fill stands off the panel. With its marker and heavier title it need not be strong.</summary>
    public const double SelectedContrast = 1.2;

    /// <summary>The panel's colors for one theme, as RRGGBB, or RRGGBBAA for a theme's own translucent ink and for the selected row's fill.</summary>
    /// <param name="Surface">The panel, opaque.</param>
    /// <param name="Surfaces">Everything a row's text and marks may lie on, opaque.</param>
    /// <param name="Success">A state's mark; <paramref name="SuccessInk"/>, <paramref name="WarningInk"/> and <paramref name="DangerInk"/> are the same states as text.</param>
    /// <param name="Hollow">The ring of a session that is not running.</param>
    /// <param name="Selected">The selected row's fill, laid over the panel.</param>
    public sealed record Palette(string Surface, IReadOnlyList<string> Surfaces, string Text, string Secondary, string Tertiary,
        string Success, string Warning, string Danger, string Accent, string Hollow, string Selected, string SuccessInk, string WarningInk, string DangerInk);

    /// <param name="accent">The accent in use, for a theme that follows Windows' accent color; null for the theme's own.</param>
    /// <param name="solid">How solid the panel is, 0 to 1 (<see cref="BarOpacity.PanelAlpha"/>): below 1 the inks and marks are to read over a black and over a white desktop too, where they can (<see cref="SeenThrough"/>).</param>
    public static Palette For(ThemeDefinition theme, string? accent = null, double solid = 1)
    {
        accent = Opaque(accent ?? theme.Accent);
        var needs = ContrastNeeds.Of(theme);
        var ground = Opaque(theme.Base);
        var panel = LimitColors.Over(theme.Panel, ground);
        var selected = SelectedFill(accent, panel, Opaque(theme.Text));
        string[] On(string under) { var hovered = LimitColors.Over(theme.Hover, under); return [under, LimitColors.Over(theme.Layer, under), hovered, LimitColors.Over(theme.Layer, hovered), LimitColors.Over(theme.Pressed, hovered), LimitColors.Over(selected, under)]; }
        string[] surfaces = [.. On(panel), ground];
        // A see-through panel is a mid-tone over a white desktop, or over a black one if it is light: what an ink is to reach there it
        // reaches on the rows' fills too, or on the panel alone, or, where neither black nor white would, it stays as it is.
        string[] plain = solid < 1 ? [.. SeenThrough(panel, solid)] : [], filled = [.. plain.SelectMany(On)];
        string[] Reaching(double ratio) => plain.Length == 0 ? surfaces : Best(filled) >= ratio ? [.. surfaces, .. filled] : Best(plain) >= ratio ? [.. surfaces, .. plain] : surfaces;
        // The quieter inks only where the main text can still stand above them.
        var quiet = Reaching(needs.Text * MainLead);
        // A state's color says what it is, so it goes only as far as it keeps half of its own: a red lifted to near white is none.
        string Colored(string color, double ratio)
        {
            var usual = Lifted(color, surfaces, ratio);
            foreach (var more in plain.Length == 0 ? [] : new[] { filled, plain })
                if (Lifted(color, [.. surfaces, .. more], ratio) is var lifted && Worst(lifted, more) >= ratio && Chroma(lifted) >= Chroma(usual) / 2) return lifted;
            return usual;
        }
        var dark = ThemeFiles.Luminance(panel) < 0.4;
        string Mark(string color) => Colored(StateDots.Vivid(Opaque(color), dark), needs.Mark);
        string Ink(string color) => Colored(Opaque(color), needs.Text);
        var secondary = Legible(theme.TextSecondary, quiet, needs.Text);
        var tertiary = Legible(theme.TextTertiary, quiet, needs.Text);
        // Where the quieter inks had to rise, a palette's own text can be left no stronger than they are; it keeps a lead on both.
        var lead = MainLead * Math.Max(Worst(secondary, quiet), Worst(tertiary, quiet));
        var text = Legible(Legible(theme.Text, quiet, Math.Max(needs.Text, lead)), Reaching(needs.Text), needs.Text);
        return new Palette(panel, surfaces, text, secondary, tertiary,
            Mark(theme.Success), Mark(theme.Warning), Mark(theme.Danger), Colored(accent, needs.Mark),
            Lifted(LimitColors.Over(theme.Neutral, panel), Reaching(needs.Mark), needs.Mark), selected,
            Ink(theme.Success), Ink(theme.Warning), Ink(theme.Danger));
    }

    /// <summary>A name in a color of the user's own on a row of the panel, in high contrast: legible on every fill a row can have, not on the panel alone.</summary>
    public static string NameInk(string color, IReadOnlyList<string> surfaces, ContrastNeeds needs)
    {
        ArgumentNullException.ThrowIfNull(needs);
        return Legible(Opaque(color), surfaces, needs.ColoredName);
    }

    /// <summary>What a surface as solid as this looks like at its two extremes: over a black desktop and over a white one.</summary>
    public static IReadOnlyList<string> SeenThrough(string surface, double solid) => [Mixed(surface, "000000", solid), Mixed(surface, "FFFFFF", solid)];

    private static string Mixed(string top, string under, double share) =>
        LimitColors.Over(Opaque(top) + ((int)Math.Round(share * 255)).ToString("X2", System.Globalization.CultureInfo.InvariantCulture), under);

    /// <summary>The contrast that black or white, whichever does better, keeps on every one of the surfaces: the most any one ink can.</summary>
    public static double Best(IReadOnlyList<string> surfaces) => Math.Max(Worst("000000", surfaces), Worst("FFFFFF", surfaces));

    /// <summary>
    /// A strip's ink: legible on the strip, and, where the strip lets the desktop through (<paramref name="solid"/> below 1), over a
    /// black and a white one as well if any ink is. On a dark strip none is, and its ink stays as it is.
    /// </summary>
    public static string StripInk(string ink, string strip, double solid, ContrastNeeds? needs = null)
    {
        var least = (needs ?? ContrastNeeds.Usual).Text;
        IReadOnlyList<string> surfaces = solid < 1 ? [strip, .. SeenThrough(strip, solid)] : [strip];
        return Legible(ink, Best(surfaces) >= least ? surfaces : [strip], least);
    }

    /// <summary>
    /// What makes the name of a tab that is not selected read on a see-through strip, over a black desktop and a white one: the strip's own
    /// color laid under the tab, at the least share, 0 to 1, that leaves some ink the contrast text has, and the ink for it. Black and white
    /// alone reach it on a light strip at the usual opacity, so nothing is laid there; on a dark one over a white desktop neither does.
    /// Fills too far apart for one ink however solid the strip is (a light color's under the pointer, on a mid-tone strip) keep the ink of
    /// the first, and each other one it does not read on becomes the first, a little farther from the ink.
    /// </summary>
    /// <param name="strip">The strip, opaque; <paramref name="solid"/> is how solid it is painted.</param>
    /// <param name="fills">The tab's own fills, at rest, under the pointer and pressed, each laid over that. They come back as they are to be painted.</param>
    public static (double Backing, string Ink, IReadOnlyList<string> Fills) SeeThroughTab(string ink, string strip, double solid, IReadOnlyList<string> fills, ContrastNeeds? needs = null)
    {
        ArgumentNullException.ThrowIfNull(fills);
        var least = (needs ?? ContrastNeeds.Usual).Text;
        for (var percent = 0; ; percent++)
        {
            var under = SeenThrough(strip, 1 - (1 - solid) * (1 - percent / 100d));
            string[] surfaces = [.. fills.SelectMany(fill => under.Prepend(Opaque(strip)).Select(at => LimitColors.Over(fill, at)))];
            if (Best(surfaces) >= least) return (percent / 100d, Legible(ink, surfaces, least), fills);
            if (percent < 100) continue;
            var rest = LimitColors.Over(fills[0], strip);
            var kept = Legible(ink, [rest], least);
            var away = Mixed(LimitColors.Contrast(LimitColors.Over(kept, rest), "000000") >= LimitColors.Contrast(LimitColors.Over(kept, rest), "FFFFFF") ? "000000" : "FFFFFF", rest, StateShade);
            return (1, kept, [fills[0], .. fills.Skip(1).Select(fill => Worst(kept, [LimitColors.Over(fill, strip)]) >= least ? fill : away)]);
        }
    }

    /// <summary>How far such a fill is from the one at rest: as much as a color of the tab's own shows under the pointer.</summary>
    private const double StateShade = 0.12;

    /// <summary>How solid the selected tab's fill is on a see-through strip: as the strip is, or as much more as its title needs to read over a black desktop and a white one.</summary>
    public static double SelectedTabSolid(string title, string fill, string strip, double solid, ContrastNeeds? needs = null)
    {
        var least = (needs ?? ContrastNeeds.Usual).Text;
        var under = SeenThrough(strip, solid);
        for (var share = solid; share < 1; share += 0.01)
            if (Worst(title, [.. under.Select(at => Mixed(fill, at, share))]) >= least) return share;
        return 1;
    }

    // ---- the selected tab, whose fill its pane headers share ----

    /// <summary>The contrast the selected tab keeps against the strip where the theme allows it (near-white on a near-white strip cannot).</summary>
    public const double SelectedTabLift = 1.6;
    /// <summary>How strongly a tab's own color washes the selected tab.</summary>
    public const double SelectedTabWash = 0.3;

    /// <summary>The selected tab's fill, opaque, washed with the tab's color when it has one.</summary>
    public static string SelectedTab(ThemeDefinition theme, string? color = null)
    {
        var fill = Separate(LimitColors.Over(theme.Layer, theme.Terminal.Background), LimitColors.Over(theme.Rail, Opaque(theme.Base)), SelectedTabLift);
        return color is null ? fill : Mixed(color, fill, TabWash(fill, color, ContrastNeeds.Of(theme)));
    }

    /// <summary>
    /// How strongly a color washes a selected tab: <see cref="SelectedTabWash"/>, or as much less as leaves black or white the contrast
    /// the theme's text has. Black or white has 4.5:1 on any color, so only a high contrast theme ever holds a wash back.
    /// </summary>
    public static double TabWash(string fill, string color, ContrastNeeds needs)
    {
        ArgumentNullException.ThrowIfNull(needs);
        var wash = SelectedTabWash;
        while (wash > 0.05 && Best([Mixed(color, fill, wash)]) < needs.Text) wash -= 0.02;
        return wash;
    }

    /// <summary>
    /// The inks on a selected tab and its pane headers, each at least <see cref="TextContrast"/> on their fill: the title's, the header's
    /// and the quietest. One of the theme's that does not reach it there gives way to the next stronger, and the title's to black or white.
    /// Where the fill lets the desktop through (<paramref name="solid"/> below 1) and any ink reads over a black and a white one, these do.
    /// </summary>
    public static (string Title, string Header, string Muted) TabInks(string fill, string text, string secondary, string tertiary, double solid = 1, ContrastNeeds? needs = null)
    {
        var least = (needs ?? ContrastNeeds.Usual).Text;
        IReadOnlyList<string> through = solid < 1 ? [fill, .. SeenThrough(fill, solid)] : [];
        if (through.Count > 0 && Best(through) >= least * MainLead)
            return (Legible(text, through, least * MainLead), Legible(secondary, through, least), Legible(tertiary, through, least));
        bool Reads(string ink) => Worst(ink, [fill]) >= least;
        var title = Reads(text) ? text : Worst("FFFFFF", [fill]) >= Worst("000000", [fill]) ? "FFFFFF" : "000000";
        var header = Reads(secondary) ? secondary : title;
        return (title, header, Reads(tertiary) ? tertiary : header);
    }

    /// <summary>
    /// Moves a surface away from another, lighter or darker as it already leans, until the two reach the ratio or it runs out of
    /// room. On a dark strip a surface that leans darker and runs out of room rises instead (Harbor dark, whose header is darker
    /// than its strip): an active tab darker than its strip reads as pressed. A near-white surface on a light strip stays where it
    /// is; darker would read as pressed too, and the active tab's edge does the work there.
    /// </summary>
    public static string Separate(string surface, string from, double ratio)
    {
        string Move(string toward)
        {
            var moved = surface;
            for (var percent = 1; LimitColors.Contrast(moved, from) < ratio && percent <= 30; percent++) moved = Mixed(toward, surface, percent / 100d);
            return moved;
        }
        var lighter = ThemeFiles.Luminance(surface) >= ThemeFiles.Luminance(from);
        var moved = Move(lighter ? "FFFFFF" : "000000");
        if (lighter || LimitColors.Contrast(moved, from) >= ratio || ThemeFiles.Luminance(from) >= 0.4) return moved;
        var risen = Move("FFFFFF");
        return LimitColors.Contrast(risen, from) > LimitColors.Contrast(moved, from) ? risen : moved;
    }

    /// <summary>A state's mark on one opaque surface, such as a pane's header or the selected tab: the theme's hue made vivid for it (<see cref="StateDots"/>), and at least <paramref name="ratio"/> against it.</summary>
    public static string MarkOn(string color, string surface, double ratio = MarkContrast) =>
        Lifted(StateDots.Vivid(Opaque(color), ThemeFiles.Luminance(surface) < 0.4), [surface], ratio);

    /// <summary>
    /// What a mark on a tab or the status bar reaches at its strongest. More than <see cref="MarkContrast"/>: a dot that blinks needs
    /// room to dim and still reach that, and the ring is an arc a pixel or so wide.
    /// </summary>
    public const double StrongMarkContrast = 4.5;

    /// <summary>The status marks on one surface, as RRGGBB, and the opacity a blinking dot dims to there on its off beat.</summary>
    public sealed record Marks(string Ready, string Working, string YourTurn, string NeedsYou, string NotRunning, double YourTurnDim, double NeedsYouDim);

    /// <summary>
    /// The marks for one opaque surface: the strip under a tab that is not selected (its tint included), the selected tab's own
    /// fill, or the status bar. Each has a surface of its own, so none borrows another's colors.
    /// </summary>
    /// <param name="accent">The accent the ring is made from.</param>
    /// <param name="quiet">The ink the hollow circle is made from.</param>
    /// <param name="solid">How solid the surface is, 0 to 1. Below 1 a mark goes on to read over a black and a white desktop too, where one that keeps half its color does.</param>
    public static Marks MarksOn(string surface, string success, string warning, string danger, string accent, string quiet, double solid = 1, ContrastNeeds? needs = null)
    {
        var (_, least, strong, _) = needs ??= ContrastNeeds.Usual;
        surface = Opaque(surface);
        string[] through = solid < 1 ? [surface, .. SeenThrough(surface, solid)] : [];
        // Straight toward black or white, which keeps the hue: a dark red is not lightened first for the mid-tone the surface is over the other desktop.
        string Through(string mark, bool colored = true) =>
            through.Length > 0 && Legible(mark, through, least) is var lifted && Worst(lifted, through) >= least && (!colored || Chroma(lifted) >= Chroma(mark) / 2) ? lifted : mark;
        var (yourTurn, needsYou) = (Through(MarkOn(warning, surface, strong)), Through(MarkOn(danger, surface, strong)));
        return new Marks(Through(MarkOn(success, surface, strong)), Through(Lifted(Opaque(accent), [surface], strong)), yourTurn, needsYou,
            Through(Lifted(LimitColors.Over(quiet, surface), [surface], least), colored: false), DimOn(yourTurn, surface, needs), DimOn(needsYou, surface, needs));
    }

    /// <summary>The off beat of a blinking dot on a surface: as dim as <see cref="StateDots.BlinkDim"/>, or only as far as leaves the dot the contrast a mark has.</summary>
    public static double DimOn(string mark, string surface, ContrastNeeds? needs = null)
    {
        var least = (needs ?? ContrastNeeds.Usual).Mark;
        for (var percent = (int)Math.Round(StateDots.BlinkDim * 100); percent < 100; percent += 5)
            if (LimitColors.Contrast(Dimmed(mark, surface, percent / 100d), surface) >= least) return percent / 100d;
        return 1;
    }

    /// <summary>A mark as it looks at an opacity over an opaque surface.</summary>
    public static string Dimmed(string mark, string surface, double opacity) =>
        LimitColors.Over(Opaque(mark) + ((int)Math.Floor(opacity * 255)).ToString("X2", System.Globalization.CultureInfo.InvariantCulture), Opaque(surface));

    /// <summary>How much of the terminal's color is in the line between a light header and a dark terminal, or the other way round, and how light a light one is.</summary>
    public const double SeamShare = 0.38, LightHeader = 0.4;

    /// <summary>
    /// The line between a pane's header and its terminal. Where one is light and the other dark the theme's hairline is
    /// lost between the two and the light breaks off at the dark; the line there is the header's own color, a tab's wash included,
    /// part of the way to the terminal's. Two of a kind keep <paramref name="stroke"/>.
    /// </summary>
    public static string HeaderSeam(string header, string terminal, string stroke) =>
        ThemeFiles.Luminance(Opaque(header)) >= LightHeader != ThemeFiles.Luminance(Opaque(terminal)) >= LightHeader ? Mixed(terminal, Opaque(header), SeamShare) : stroke;

    /// <summary>
    /// The accent over the panel, as thin as it can be and still show. An accent about as light as its panel shows at no strength,
    /// so there the text's color tints the row instead, and the marker keeps the accent.
    /// </summary>
    private static string SelectedFill(string accent, string panel, string text)
    {
        foreach (var tint in new[] { accent, text })
            for (var alpha = 0x1C; alpha <= 0x60; alpha += 4)
            {
                var fill = tint + alpha.ToString("X2", System.Globalization.CultureInfo.InvariantCulture);
                if (LimitColors.Contrast(LimitColors.Over(fill, panel), panel) >= SelectedContrast) return fill;
            }
        return accent + "60";
    }

    /// <summary>
    /// The ink as it is while it reaches <paramref name="ratio"/> on every one of <paramref name="surfaces"/>; otherwise moved toward
    /// black or white, whichever reads better on the first of them, only as far as the ratio needs.
    /// </summary>
    public static string Legible(string ink, IReadOnlyList<string> surfaces, double ratio)
    {
        if (Worst(ink, surfaces) >= ratio) return ink;
        var solid = LimitColors.Over(ink, surfaces[0]);
        var toward = LimitColors.Contrast("FFFFFF", surfaces[0]) >= LimitColors.Contrast("000000", surfaces[0]) ? "FFFFFF" : "000000";
        for (var amount = 5; amount < 255; amount += 5)
        {
            var moved = LimitColors.Over(toward + amount.ToString("X2", System.Globalization.CultureInfo.InvariantCulture), solid);
            if (Worst(moved, surfaces) >= ratio) return moved;
        }
        return toward;
    }

    /// <summary>A mark's color with its hue kept and its lightness moved until it reaches <paramref name="ratio"/> on every surface (<see cref="LimitColors.Floor"/>).</summary>
    private static string Lifted(string color, IReadOnlyList<string> surfaces, double ratio)
    {
        foreach (var surface in surfaces) color = LimitColors.Floor(color, surface, ratio);
        // A hue with no room left on its own side of a mid-tone panel goes toward black or white instead.
        return Legible(color, surfaces, ratio);
    }

    /// <summary>The least contrast of an ink, translucent allowed, over the surfaces.</summary>
    public static double Worst(string ink, IReadOnlyList<string> surfaces) => surfaces.Min(surface => LimitColors.Contrast(LimitColors.Over(ink, surface), surface));

    private static string Opaque(string color) => color[..6];

    /// <summary>How much color a color has, 0 for a gray: the span of its three parts.</summary>
    public static int Chroma(string color)
    {
        var parts = new[] { 0, 2, 4 }.Select(at => Convert.ToInt32(color.Substring(at, 2), 16)).ToArray();
        return parts.Max() - parts.Min();
    }
}
