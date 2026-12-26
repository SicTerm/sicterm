using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ThemeGroupsTests
{
    private static ThemeDefinition Named(string id) => ThemeCatalog.BuiltIn.Single(theme => theme.Id == id);

    [Fact]
    public void EveryBuiltInThemeIsOnOneCard_TheRecommendedFirst()
    {
        var groups = ThemeGroups.Of(ThemeCatalog.BuiltIn);
        Assert.Equal(["Recommended", "Bold", "Editor palettes"], groups.Select(group => group.Title));
        Assert.Equal(["SicTerm", "Windows", "Harbor", "Lagoon", "Paper", "High Contrast"], groups[0].Families.Select(family => family.Name));
        var shown = groups.SelectMany(group => group.Families).SelectMany(family => family.Variants).Select(theme => theme.Id).ToList();
        Assert.Equal(ThemeCatalog.BuiltIn.Select(theme => theme.Id).Order(), shown.Order());
    }

    [Fact]
    public void AVariantIsNamedByWhatSetsItApart()
    {
        var families = ThemeGroups.Of(ThemeCatalog.BuiltIn).SelectMany(group => group.Families).ToList();
        IEnumerable<string> Variants(string name) { var family = families.Single(item => item.Name == name); return family.Variants.Select(family.VariantName); }
        Assert.Equal(["Dark", "Light"], Variants("SicTerm"));
        Assert.Equal(["Mocha", "Macchiato", "Frappé", "Latte"], Variants("Catppuccin"));
        Assert.Equal(["Original", "Storm", "Moon", "Day"], Variants("Tokyo Night"));
        Assert.Equal(["Dark", "Light"], Variants("High Contrast"));
        Assert.All(families, family => Assert.Equal(family.Variants.Count, family.Variants.Select(family.VariantName).Distinct().Count()));
    }

    [Fact]
    public void ThemesOfTheUsersOwnGoByTheirMode()
    {
        var groups = ThemeGroups.Of([.. ThemeCatalog.BuiltIn, Named("sic-dark") with { Id = "mine", Name = "Mine", Family = "Mine" }, Named("sic-light") with { Id = "pale", Name = "Pale", Family = "Pale" }]);
        Assert.Equal(["Recommended", "Dark", "Light", "Bold", "Editor palettes"], groups.Select(group => group.Title));
        Assert.Equal("Mine", Assert.Single(groups[1].Families).Name);
        Assert.Equal("Pale", Assert.Single(groups[2].Families).Name);
    }

    [Fact]
    public void ACardShowsTheThemeInUse_OrTheVariantOfItsMode()
    {
        var harbor = ThemeGroups.Of(ThemeCatalog.BuiltIn)[0].Families.Single(family => family.Name == "Harbor");
        Assert.Equal("navy-light", harbor.Shown(Named("navy-light")).Id);
        Assert.Equal("navy-light", harbor.Shown(Named("sic-light")).Id);
        Assert.Equal("navy-dark", harbor.Shown(Named("dracula")).Id);
    }

    [Fact]
    public void MatchingWindows_StaysInTheFamily_AndGoesBackToTheVariantItLeft()
    {
        string Turn(string id, bool light, string? other = null) => ThemeGroups.ForMode(Named(id), light, other, ThemeCatalog.BuiltIn).Id;
        Assert.Equal("sic-light", Turn("sic-dark", light: true));
        Assert.Equal("sic-dark", Turn("sic-dark", light: false));
        Assert.Equal("catppuccin-frappe", Turn("catppuccin-latte", light: false, other: "catppuccin-frappe"));
        Assert.Equal("catppuccin-mocha", Turn("catppuccin-latte", light: false, other: "nord"));
        // A family with no light one stays as it is.
        Assert.Equal("dracula", Turn("dracula", light: true));
    }

    [Fact]
    public void AThemeIsSettledOnceTheUsersOwnAreRead_WithMatchWindowsOrWithout()
    {
        var own = Named("sic-dark") with { Id = "own-dark", Name = "Own Dark", Family = "Own" };
        var light = Named("sic-light") with { Id = "own-light", Name = "Own Light", Family = "Own" };
        IReadOnlyList<ThemeDefinition> all = [.. ThemeCatalog.BuiltIn, own, light];
        string Settled(string? saved, bool match, bool lightNow, IReadOnlyList<ThemeDefinition> themes, string? other = null) => ThemeGroups.Settle(saved, match, lightNow, other, themes).Id;
        Assert.Equal("own-dark", Settled("own-dark", match: true, lightNow: false, all));
        Assert.Equal("own-light", Settled("own-dark", match: true, lightNow: true, all));
        Assert.Equal("own-dark", Settled("own-dark", match: false, lightNow: true, all));
        // One with no light one of its family stays.
        Assert.Equal("own-dark", Settled("own-dark", match: true, lightNow: true, [.. ThemeCatalog.BuiltIn, own]));
        // Its file gone: the default, in Windows' mode when that is followed.
        Assert.Equal(ThemeCatalog.Default.Id, Settled("own-dark", match: false, lightNow: true, ThemeCatalog.BuiltIn));
        Assert.Equal("sic-light", Settled("own-dark", match: true, lightNow: true, ThemeCatalog.BuiltIn));
        Assert.Equal("sic-light", Settled("Light", match: false, lightNow: false, ThemeCatalog.BuiltIn));
    }

    [Fact]
    public void APreviewIsUndoneWhole_UnlessItIsChosen()
    {
        var preview = new ThemePreview("sic-dark");
        Assert.Null(preview.End());
        Assert.Equal("aurora", preview.Show("aurora"));
        Assert.Null(preview.Show("aurora"));
        Assert.Equal("outrun", preview.Show("outrun"));
        Assert.Equal(("sic-dark", true), (preview.Chosen, preview.Active));
        Assert.Equal("sic-dark", preview.End());
        Assert.False(preview.Active);
        preview.Show("nord");
        preview.Choose("nord");
        Assert.Null(preview.End());
        Assert.Equal("nord", preview.Chosen);
    }

    [Fact]
    public void TheDarkThemesTerminalIsUntouched_AndItsQuietTextIsNoLongerCyan()
    {
        // Every live terminal wears this palette, whatever the window's theme is.
        var dark = Named("sic-dark");
        Assert.Equal(new TerminalPalette("011726", "E3EBF0", "88CADF", "003C55", "01263E", "E5342B", "2E9E4F", "E0A526", "3E699A", "B07AC4", "009AAD", "E6E7E4",
            "6C7C85", "F0736A", "5FC27A", "F2C55E", "6F97C8", "CFA3DE", "88D7DF", "FFFFFF"), dark.Terminal);
        Assert.Equal(("01263E", "003050", "009DC1"), (dark.Base, dark.Panel, dark.Accent));
        var (r, g, b) = (Convert.ToInt32(dark.TextSecondary[..2], 16), Convert.ToInt32(dark.TextSecondary[2..4], 16), Convert.ToInt32(dark.TextSecondary[4..6], 16));
        Assert.True(Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) < 40, "blue-grey, not a color of its own");
    }
}
