namespace Sic.Core.Appearance;

/// <summary>A theme and its variants, one card of the theme picker.</summary>
public sealed record ThemeFamily(string Name, IReadOnlyList<ThemeDefinition> Variants)
{
    /// <summary>What sets a variant apart from the others: its name less the family's, "Dark" of "Harbor Dark"; "Original" for one named as the family is.</summary>
    public string VariantName(ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var rest = theme.Name.StartsWith(Name, StringComparison.OrdinalIgnoreCase) ? theme.Name[Name.Length..].Trim() : theme.Name;
        return rest.Length > 0 ? rest : "Original";
    }

    /// <summary>The variant the card shows: the theme in use when it is of this family, else the first of its mode, else the first.</summary>
    public ThemeDefinition Shown(ThemeDefinition current) =>
        Variants.FirstOrDefault(theme => theme.Id == current.Id) ?? Variants.FirstOrDefault(theme => theme.Light == current.Light) ?? Variants[0];
}

/// <summary>The theme picker's groups: the recommended families, themes of the user's own by mode, the bold ones, and the palettes known from editors.</summary>
public static class ThemeGroups
{
    public const string Recommended = "Recommended", Dark = "Dark", Light = "Light", Bold = "Bold", Editor = "Editor palettes";

    private static readonly string[] RecommendedFamilies = ["SIC", "Windows", "Harbor", "Lagoon", "Paper", "High Contrast"], BoldFamilies = ["Garnet", "Aurora", "Outrun"];

    /// <summary>The groups with a family in them, in the picker's order, every theme in one of them.</summary>
    public static IReadOnlyList<(string Title, IReadOnlyList<ThemeFamily> Families)> Of(IReadOnlyList<ThemeDefinition> themes)
    {
        ArgumentNullException.ThrowIfNull(themes);
        var families = themes.GroupBy(theme => theme.Family, StringComparer.OrdinalIgnoreCase).ToList();
        ThemeFamily Family(IEnumerable<ThemeDefinition> variants, string family)
        {
            var all = variants.ToList();
            return new ThemeFamily(family == "SIC" ? "SicTerm" : all.Count == 1 ? all[0].Name : family, all);
        }
        IEnumerable<ThemeFamily> Named(string[] names) => names.SelectMany(name => families.Where(group => string.Equals(group.Key, name, StringComparison.OrdinalIgnoreCase)).Select(group => Family(group, name)));
        var rest = families.Where(group => !RecommendedFamilies.Concat(BoldFamilies).Contains(group.Key, StringComparer.OrdinalIgnoreCase)).ToList();
        var own = rest.Where(group => !group.All(theme => ThemeCatalog.IsBuiltIn(theme.Id))).ToList();
        var result = new List<(string, IReadOnlyList<ThemeFamily>)>
        {
            (Recommended, Named(RecommendedFamilies).ToList()),
            (Dark, own.Where(group => !group.First().Light).Select(group => Family(group, group.Key)).ToList()),
            (Light, own.Where(group => group.First().Light).Select(group => Family(group, group.Key)).ToList()),
            (Bold, Named(BoldFamilies).ToList()),
            (Editor, rest.Except(own).Select(group => Family(group, group.Key)).ToList())
        };
        return result.Where(group => group.Item2.Count > 0).ToList();
    }

    /// <summary>
    /// The theme to show for the one saved, once the user's own are read: it, or the default when it is not among
    /// <paramref name="themes"/>; and with Match Windows on, its family's for the mode Windows' apps are in (<see cref="ForMode"/>).
    /// </summary>
    public static ThemeDefinition Settle(string? saved, bool matchWindows, bool light, string? other, IReadOnlyList<ThemeDefinition> themes)
    {
        ArgumentNullException.ThrowIfNull(themes);
        var id = ThemeCatalog.Normalize(saved);
        var chosen = themes.FirstOrDefault(theme => theme.Id == id) ?? ThemeCatalog.Default;
        return matchWindows ? ForMode(chosen, light, other, themes) : chosen;
    }

    /// <summary>
    /// The theme Match Windows turns to when Windows' apps are light or dark: the one in use when it is of that mode;
    /// <paramref name="other"/>, the one last used in the other mode, when it is of the same family; else the family's first of
    /// that mode, or the one in use when the family has none.
    /// </summary>
    public static ThemeDefinition ForMode(ThemeDefinition current, bool light, string? other, IReadOnlyList<ThemeDefinition> themes)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(themes);
        if (current.Light == light) return current;
        var counterparts = themes.Where(theme => theme.Light == light && string.Equals(theme.Family, current.Family, StringComparison.OrdinalIgnoreCase))
            .OrderBy(theme => ThemeCatalog.IsBuiltIn(theme.Id) != ThemeCatalog.IsBuiltIn(current.Id)).ToList();
        return counterparts.FirstOrDefault(theme => theme.Id == other) ?? counterparts.FirstOrDefault() ?? current;
    }
}

/// <summary>
/// The theme picker's preview: a theme shown without being chosen, and the way back. Only <see cref="Choose"/> changes what is
/// chosen; whatever else ends the preview, a card left, the page or the window closed, shows the chosen theme again.
/// </summary>
public sealed class ThemePreview(string chosen)
{
    /// <summary>How long the pointer rests on a card before its theme is shown, and how long after it leaves before the chosen one is back, so a move from card to card does not flash.</summary>
    public static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(500), Leave = TimeSpan.FromMilliseconds(120);

    /// <summary>The theme chosen.</summary>
    public string Chosen { get; private set; } = chosen;
    /// <summary>The theme shown now, <see cref="Chosen"/> but for a preview.</summary>
    public string Shown { get; private set; } = chosen;
    public bool Active => Shown != Chosen;

    /// <summary>Shows a theme as a preview; the id to paint, or null when it is shown already.</summary>
    public string? Show(string id) => Turn(id);

    /// <summary>Ends a preview; the id to paint, or null when there was none.</summary>
    public string? End() => Turn(Chosen);

    /// <summary>Takes a theme as the one chosen, however it was chosen.</summary>
    public void Choose(string id) => Chosen = Shown = id;

    private string? Turn(string id)
    {
        if (Shown == id) return null;
        return Shown = id;
    }
}
