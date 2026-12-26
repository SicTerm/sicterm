namespace Sic.Core.Appearance;

/// <summary>
/// The contrast a theme's text and marks reach on whatever they lie on. A theme's own colors are kept while they reach it and moved
/// only as far as it asks. <see cref="Usual"/> is WCAG's 4.5:1 for text and 3:1 for a graphic; a theme that says it is high contrast
/// (<see cref="ThemeDefinition.HighContrast"/>) asks for 7:1 and 4.5:1, its blinking dots at their dimmest included.
/// </summary>
/// <param name="Text">The least contrast of an ink.</param>
/// <param name="Mark">The least contrast of a mark, a meter or a blinking dot at its dimmest.</param>
/// <param name="StrongMark">What a mark on a tab, a header or the status bar has at its strongest, so that it has room to dim (<see cref="PanelColors.StrongMarkContrast"/>).</param>
/// <param name="ColoredName">The least contrast of a name in a color of the user's own choosing.</param>
public sealed record ContrastNeeds(double Text, double Mark, double StrongMark, double ColoredName)
{
    public static readonly ContrastNeeds Usual = new(PanelColors.TextContrast, PanelColors.MarkContrast, PanelColors.StrongMarkContrast, PanelColors.MarkContrast);
    public static readonly ContrastNeeds High = new(7, 4.5, 6, 7);

    /// <summary>The opacity a quieter text or mark is drawn at: <paramref name="opacity"/>, or full where high contrast is asked for, since fading takes contrast from a color that had just enough.</summary>
    public double Faded(double opacity) => Text > Usual.Text ? 1 : opacity;

    public static ContrastNeeds Of(ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        return theme.HighContrast ? High : Usual;
    }
}
