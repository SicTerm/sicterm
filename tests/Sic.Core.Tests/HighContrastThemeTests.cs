using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What High Contrast promises: text at 7:1 and marks at 4.5:1 on every surface the window has. And the line under a light pane header.</summary>
[Collection("Theme catalog")]
public sealed class HighContrastThemeTests
{
    private const double Text = 7, Mark = 4.5;

    public static TheoryData<string> Both() => new() { "high-contrast-dark", "high-contrast-light" };

    private static void Reads(string what, string ink, string surface, double ratio) =>
        Assert.True(PanelColors.Worst(ink, [surface]) >= ratio, $"{what}: {ink} on {surface} is {PanelColors.Worst(ink, [surface]):0.00}:1, not {ratio}:1");

    [Fact]
    public void ThePairAloneIsHighContrast_AndEveryOtherThemeKeepsTheUsualContrast()
    {
        Assert.Equal(["high-contrast-dark", "high-contrast-light"], ThemeCatalog.BuiltIn.Where(theme => theme.HighContrast).Select(theme => theme.Id));
        Assert.Equal((Text, Mark), (ContrastNeeds.High.Text, ContrastNeeds.High.Mark));
        Assert.All(ThemeCatalog.BuiltIn.Where(theme => !theme.HighContrast), theme => Assert.Same(ContrastNeeds.Usual, ContrastNeeds.Of(theme)));
    }

    /// <summary>Hand back in a sub-agent's pane header reads at rest, under the pointer and pressed: in every theme that ships, and with any accent the user chooses.</summary>
    [Fact]
    public void HandBackReadsInEveryThemeAndAccent()
    {
        var random = new Random(983);
        foreach (var theme in ThemeCatalog.BuiltIn)
        {
            var needs = ContrastNeeds.Of(theme);
            foreach (var accent in Enumerable.Range(0, 200).Select(_ => random.Next(0x1000000).ToString("X6")).Prepend("808080").Prepend(theme.Accent))
            {
                var colors = HandBackColors.For(accent, theme.AccentText, needs);
                foreach (var fill in new[] { colors.Fill, colors.Hover, colors.Pressed }) Reads(theme.Id + " Hand back with " + accent, colors.Ink, fill, needs.Text);
            }
            // Each theme's own accent is the fill as it is, in the theme's own words for it where they read.
            var own = HandBackColors.For(theme.Accent, theme.AccentText, needs);
            Assert.Equal((theme.Accent, PanelColors.Worst(theme.AccentText, [theme.Accent]) >= needs.Text ? theme.AccentText : "000000"), (own.Fill, own.Ink));
            Assert.Equal(4, new HashSet<string> { own.Fill, own.Hover, own.Pressed, own.Ink }.Count);
        }
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void InTheSidebar(string id)
    {
        var colors = PanelColors.For(ThemeCatalog.Find(id));
        foreach (var surface in colors.Surfaces)
        {
            foreach (var ink in new[] { colors.Text, colors.Secondary, colors.Tertiary, colors.SuccessInk, colors.WarningInk, colors.DangerInk }) Reads(id + " text", ink, surface, Text);
            foreach (var mark in new[] { colors.Success, colors.Warning, colors.Danger, colors.Accent, colors.Hollow }) Reads(id + " mark", mark, surface, Mark);
        }
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void OnTabsAndPaneHeaders_InEveryColorATabCanHave(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var needs = ContrastNeeds.Of(theme);
        var colors = PanelColors.For(theme);
        var strip = LimitColors.Over(theme.Rail, theme.Base);
        var dark = !theme.Light;
        // Black, white and a mid gray beside the ones offered: a tab's color can be any.
        var choices = TabColors.Presets.Concat(TabColors.ThemeRoles).Select(preset => TabColors.Resolve(preset.Id, dark, theme)!).Concat(["000000", "FFFFFF", "808080", "FF0000", "FFFF00", "0000FF"]);
        foreach (var color in choices.Prepend(null))
        {
            var selected = PanelColors.SelectedTab(theme, color);
            var inks = PanelColors.TabInks(selected, colors.Text, colors.Secondary, colors.Tertiary, needs: needs);
            foreach (var ink in new[] { inks.Title, inks.Header, inks.Muted }) Reads($"{id} tab in {color}", ink, selected, Text);
            foreach (var (fill, quiet) in new[] { (selected, inks.Muted), (color is null ? strip : LimitColors.Over(color[..6] + "1F", strip), theme.TextSecondary) })
            {
                var marks = PanelColors.MarksOn(fill, theme.Success, theme.Warning, theme.Danger, theme.Accent, LimitColors.Over(quiet, fill), needs: needs);
                foreach (var mark in new[] { marks.Ready, marks.Working, marks.YourTurn, marks.NeedsYou, marks.NotRunning,
                    PanelColors.Dimmed(marks.YourTurn, fill, marks.YourTurnDim), PanelColors.Dimmed(marks.NeedsYou, fill, marks.NeedsYouDim) }) Reads($"{id} mark in {color}", mark, fill, Mark);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void ANameInAColorOfItsOwn_OnEveryFillARowHas(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var surfaces = PanelColors.For(theme).Surfaces;
        var choices = TabColors.Presets.Concat(TabColors.ThemeRoles).Select(preset => TabColors.Resolve(preset.Id, !theme.Light, theme)!).Concat(["C42B1C", "FF0000", "808080", "0000FF", "FFFF00"]).ToList();
        foreach (var color in choices)
            foreach (var surface in surfaces) Reads($"{id} name in {color}", PanelColors.NameInk(color, surfaces, ContrastNeeds.Of(theme)), surface, Text);
        // Against the panel alone, as other themes have it, one of them would fall short on a row under the pointer or the selected one.
        Assert.Contains(choices, color => PanelColors.Worst(PanelColors.Legible(color, [surfaces[0]], Text), surfaces) < Text);
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void WhatOtherThemesFadeIsNotFaded(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var (needs, colors) = (ContrastNeeds.Of(theme), PanelColors.For(theme));
        foreach (var opacity in new[] { 0.5, 0.6, 0.72, 0.75, 0.8 })
        {
            Assert.Equal(opacity, ContrastNeeds.Usual.Faded(opacity));
            // A closed lead's chip, an ended member's, a tab's team mark, a meter's label: as drawn, on every fill beneath.
            foreach (var surface in colors.Surfaces)
            {
                foreach (var ink in new[] { colors.Text, colors.Secondary, colors.Tertiary }) Reads($"{id} text at {opacity}", PanelColors.Dimmed(LimitColors.Over(ink, surface), surface, needs.Faded(opacity)), surface, Text);
                foreach (var mark in new[] { colors.Hollow, colors.Success, LimitColors.Over(theme.Neutral, surface) }) Reads($"{id} mark at {opacity}", PanelColors.Dimmed(mark, surface, needs.Faded(opacity)), surface, Mark);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void OnTheStripTheStatusBarAndTheButtons(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var strip = LimitColors.Over(theme.Rail, theme.Base);
        foreach (var ink in new[] { theme.Text, theme.TextSecondary, theme.RailText }) Reads(id + " strip", PanelColors.StripInk(ink, strip, 1, ContrastNeeds.High), strip, Text);
        var bar = LimitColors.For(theme);
        Reads(id + " status bar", bar.Ink, bar.Surface, Text);
        foreach (var meter in new[] { bar.OnPace, bar.Ahead, bar.Near }) Reads(id + " meter", meter, bar.Surface, Mark);
        // The accent button, and as the window shades it under the pointer and pressed.
        foreach (var share in new[] { "00", "1A", "33" }) Reads(id + " accent button", theme.AccentText, LimitColors.Over((theme.Light ? "FFFFFF" : "000000") + share, theme.Accent), Text);
        // Its lines show as well: where one thing ends is plain without a shade between them.
        foreach (var line in new[] { theme.Stroke, theme.StrokeStrong }) Reads(id + " line", line, theme.Panel, Mark);
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void InItsOwnTerminalColors(string id)
    {
        var terminal = ThemeCatalog.Find(id).Terminal;
        Reads(id + " terminal", terminal.Foreground, terminal.Background, Text);
        foreach (var color in new[] { terminal.Red, terminal.Green, terminal.Yellow, terminal.Blue, terminal.Magenta, terminal.Cyan, terminal.BrightBlack }) Reads(id + " terminal color", color, terminal.Background, Text);
    }

    [Fact]
    public void AThemeFileOfTheUsersOwnCanAskForIt()
    {
        var chrome = """ "chrome": { "base": "#202020", "text": "#909090", "accent": "#4cc2ff" } }""";
        ThemeDefinition Read(string more) => ThemeFiles.Parse("""{ "id": "mine", "name": "Mine", "light": false, """ + more + chrome, out _, ThemeCatalog.TerminalFor)!;
        Assert.False(Read("").HighContrast);
        Assert.DoesNotContain("highContrast", ThemeFiles.Write(Read("")));
        var high = Read("""  "highContrast": true, """);
        Assert.True(high.HighContrast);
        Assert.Contains("\"highContrast\": true", ThemeFiles.Write(high));
        var colors = PanelColors.For(high);
        foreach (var surface in colors.Surfaces) Reads("mine", colors.Text, surface, Text);
    }

    [Fact]
    public void ALightHeaderEndsInALineBetweenItsColorAndTheTerminals()
    {
        var terminal = ThemeCatalog.Terminal.Background;
        foreach (var theme in ThemeCatalog.BuiltIn)
            foreach (var color in TabColors.Presets.Select(preset => TabColors.Resolve(preset.Id, !theme.Light, theme)).Prepend(null))
            {
                var header = PanelColors.SelectedTab(theme, color);
                var line = PanelColors.HeaderSeam(header, terminal, theme.Stroke);
                if (ThemeFiles.Luminance(header) < PanelColors.LightHeader) { Assert.Equal(theme.Stroke, line); continue; }
                // Plainly darker than the header, and still nearer to it than to the terminal: a line, not a bar.
                Assert.InRange(LimitColors.Contrast(line, header), 1.5, 3);
                Assert.True(LimitColors.Contrast(line, terminal) >= 3, $"{theme.Id}: {line} is lost in the terminal");
            }
        // The headers of SicTerm Light had a hairline that hardly showed.
        Assert.True(LimitColors.Contrast(ThemeCatalog.Find("sic-light").Stroke, PanelColors.SelectedTab(ThemeCatalog.Find("sic-light"))) < 1.3);
    }
}
