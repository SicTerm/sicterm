using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The side panel's inks, marks and selection in every theme that ships.</summary>
public sealed class PanelColorsTests
{
    public static TheoryData<string> Themes()
    {
        var data = new TheoryData<string>();
        foreach (var theme in ThemeCatalog.BuiltIn) data.Add(theme.Id);
        return data;
    }

    [Fact]
    public void EveryShippedThemeIsChecked() => Assert.Equal(34, ThemeCatalog.BuiltIn.Count);

    [Theory]
    [MemberData(nameof(Themes))]
    public void EveryInkReadsOnEverySurfaceOfTheSidebar(string id)
    {
        var colors = PanelColors.For(ThemeCatalog.Find(id));
        foreach (var (name, ink) in new[] { ("text", colors.Text), ("secondary", colors.Secondary), ("tertiary", colors.Tertiary), ("success", colors.SuccessInk), ("warning", colors.WarningInk), ("danger", colors.DangerInk) })
            foreach (var surface in colors.Surfaces)
                Assert.True(Contrast(ink, surface) >= PanelColors.TextContrast, $"{id}: {name} {ink} on {surface} is {Contrast(ink, surface):0.00}:1");
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void EveryMarkReadsOnEverySurfaceOfTheSidebar(string id)
    {
        var colors = PanelColors.For(ThemeCatalog.Find(id));
        foreach (var (name, mark) in new[] { ("success", colors.Success), ("warning", colors.Warning), ("danger", colors.Danger), ("accent", colors.Accent), ("hollow", colors.Hollow) })
            foreach (var surface in colors.Surfaces)
                Assert.True(Contrast(mark, surface) >= PanelColors.MarkContrast, $"{id}: {name} {mark} on {surface} is {Contrast(mark, surface):0.00}:1");
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void AFoldersBadgeReadsOnARowUnderThePointer_AndUnderThePointerItself(string id)
    {
        // The badge is laid over the row's own fill, and that over the panel: SicTerm Dark's ring was 2.9:1 there.
        var theme = ThemeCatalog.Find(id);
        var colors = PanelColors.For(theme);
        var hovered = LimitColors.Over(theme.Hover, colors.Surface);
        foreach (var badge in new[] { LimitColors.Over(theme.Layer, hovered), LimitColors.Over(theme.Pressed, hovered) })
        {
            Assert.True(Contrast(colors.Text, badge) >= PanelColors.TextContrast, $"{id}: the count on {badge} is {Contrast(colors.Text, badge):0.00}:1");
            foreach (var (name, mark) in new[] { ("ready", colors.Success), ("ring", colors.Accent), ("your turn", colors.Warning), ("needs you", colors.Danger), ("not running", colors.Hollow) })
                Assert.True(Contrast(mark, badge) >= PanelColors.MarkContrast, $"{id}: {name} {mark} on the badge {badge} is {Contrast(mark, badge):0.00}:1");
        }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void EverythingReadsOnTheSelectedTab_InEveryColorATabCanHave(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var colors = PanelColors.For(theme);
        var dark = ThemeFiles.Luminance(PanelColors.SelectedTab(theme)) < 0.4;
        foreach (var color in TabColors.Presets.Concat(TabColors.ThemeRoles).Select(preset => TabColors.Resolve(preset.Id, dark, theme)).Prepend(null))
        {
            var fill = PanelColors.SelectedTab(theme, color);
            var inks = PanelColors.TabInks(fill, colors.Text, colors.Secondary, colors.Tertiary);
            foreach (var (name, ink) in new[] { ("title", inks.Title), ("header", inks.Header), ("quiet", inks.Muted) })
                Assert.True(Contrast(ink, fill) >= PanelColors.TextContrast, $"{id}: {name} {ink} on a tab in {color ?? "no color"}, {fill}, is {Contrast(ink, fill):0.00}:1");
            var marks = PanelColors.MarksOn(fill, theme.Success, theme.Warning, theme.Danger, theme.Accent, LimitColors.Over(inks.Muted, fill));
            foreach (var (name, mark) in new[]
            {
                ("ready", marks.Ready), ("ring", marks.Working), ("your turn", marks.YourTurn), ("needs you", marks.NeedsYou), ("not running", marks.NotRunning),
                ("your turn, off beat", PanelColors.Dimmed(marks.YourTurn, fill, marks.YourTurnDim)), ("needs you, off beat", PanelColors.Dimmed(marks.NeedsYou, fill, marks.NeedsYouDim))
            })
                Assert.True(Contrast(mark, fill) >= PanelColors.MarkContrast, $"{id}: {name} {mark} on a tab in {color ?? "no color"}, {fill}, is {Contrast(mark, fill):0.00}:1");
        }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void ASeeThroughPanelReadsOverABlackAndAWhiteDesktop_WhereAnInkCan(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var share = BarOpacity.PanelAlpha(BarOpacity.Default);
        var solid = PanelColors.For(theme);
        var colors = PanelColors.For(theme, solid: share);
        var surfaces = PanelColors.SeenThrough(colors.Surface, share);
        // Over a white desktop some dark panels are a mid-tone that white itself hardly reads on; what no ink can do stays the theme's.
        var best = PanelColors.Best(surfaces);
        void Reads(double needs, double ratio, params (string Ink, string Usual)[] inks)
        {
            foreach (var (ink, usual) in inks)
                if (best < needs) Assert.Equal(usual, ink);
                else Assert.True(PanelColors.Worst(ink, surfaces) >= ratio, $"{id}: {ink} over a black or a white desktop is {PanelColors.Worst(ink, surfaces):0.00}:1");
        }
        if (best >= PanelColors.TextContrast) Reads(PanelColors.TextContrast, PanelColors.TextContrast, (colors.Text, solid.Text));
        Reads(PanelColors.TextContrast * PanelColors.MainLead, PanelColors.TextContrast, (colors.Secondary, solid.Secondary), (colors.Tertiary, solid.Tertiary));
        Reads(PanelColors.MarkContrast, PanelColors.MarkContrast, (colors.Hollow, solid.Hollow));
        // A state's color reads there too, or it is the one a solid panel has: never one that lost what tells it apart.
        foreach (var (mark, usual, ratio) in new[]
        {
            (colors.Success, solid.Success, PanelColors.MarkContrast), (colors.Warning, solid.Warning, PanelColors.MarkContrast), (colors.Danger, solid.Danger, PanelColors.MarkContrast), (colors.Accent, solid.Accent, PanelColors.MarkContrast),
            (colors.SuccessInk, solid.SuccessInk, PanelColors.TextContrast), (colors.WarningInk, solid.WarningInk, PanelColors.TextContrast), (colors.DangerInk, solid.DangerInk, PanelColors.TextContrast)
        })
            Assert.True(mark == usual || PanelColors.Worst(mark, surfaces) >= ratio && PanelColors.Chroma(mark) >= PanelColors.Chroma(usual) / 2, $"{id}: {mark}, on a solid panel {usual}, is {PanelColors.Worst(mark, surfaces):0.00}:1");
        // The main text still leads, and every light panel has inks that read.
        Assert.True(PanelColors.Worst(colors.Text, [colors.Surface]) >= PanelColors.Worst(colors.Secondary, [colors.Surface]));
        Assert.True(!theme.Light || best >= PanelColors.TextContrast * PanelColors.MainLead);
    }

    [Theory]
    [InlineData("sic-light")]
    [InlineData("sic-dark")]
    public void ASeeThroughSicTermPanelHasMarksThatReadOverBothDesktops(string id)
    {
        var share = BarOpacity.PanelAlpha(BarOpacity.Default);
        var colors = PanelColors.For(ThemeCatalog.Find(id), solid: share);
        foreach (var mark in new[] { colors.Success, colors.Warning, colors.Danger, colors.Accent, colors.Hollow })
            Assert.True(PanelColors.Worst(mark, PanelColors.SeenThrough(colors.Surface, share)) >= PanelColors.MarkContrast, $"{id}: {mark}");
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void ASeeThroughPaneHeaderReadsOverBothDesktops_WhereAnInkCan(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var colors = PanelColors.For(theme);
        var share = BarOpacity.RailAlpha(BarOpacity.Default);
        var fill = PanelColors.SelectedTab(theme);
        var surfaces = PanelColors.SeenThrough(fill, share);
        var inks = PanelColors.TabInks(fill, colors.Text, colors.Secondary, colors.Tertiary, share);
        if (theme.Light) foreach (var ink in new[] { inks.Title, inks.Header, inks.Muted }) Assert.True(PanelColors.Worst(ink, [fill, .. surfaces]) >= PanelColors.TextContrast, $"{id}: {ink} is {PanelColors.Worst(ink, surfaces):0.00}:1");
        else Assert.Equal(PanelColors.TabInks(fill, colors.Text, colors.Secondary, colors.Tertiary), inks);
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void ASeeThroughTabsMarksReadOverBothDesktops_WhereOneThatKeepsItsColorDoes(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var share = BarOpacity.RailAlpha(BarOpacity.Default);
        foreach (var (fill, tab) in new[] { (PanelColors.SelectedTab(theme), true), (LimitColors.Over(theme.Rail, theme.Base[..6]), false) })
        {
            PanelColors.Marks On(double solid) => PanelColors.MarksOn(fill, theme.Success, theme.Warning, theme.Danger, theme.Accent, LimitColors.Over(theme.TextTertiary, fill), solid);
            var (usual, seen) = (On(1), On(share));
            var surfaces = PanelColors.SeenThrough(fill, share);
            foreach (var (mark, solid) in new[] { (seen.Ready, usual.Ready), (seen.Working, usual.Working), (seen.YourTurn, usual.YourTurn), (seen.NeedsYou, usual.NeedsYou), (seen.NotRunning, usual.NotRunning) })
            {
                var reads = PanelColors.Worst(mark, [fill, .. surfaces]) >= PanelColors.MarkContrast;
                Assert.True(reads || mark == solid, $"{id}: {mark} on {fill} is {PanelColors.Worst(mark, surfaces):0.00}:1");
                // Every light theme's selected tab has room for all five.
                Assert.True(reads || !(tab && theme.Light), $"{id}: {mark} on {fill} is {PanelColors.Worst(mark, surfaces):0.00}:1");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void ASeeThroughStripsInkReadsOverBothDesktops_WhereAnyInkDoes(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var strip = Strip(theme);
        var share = BarOpacity.RailAlpha(BarOpacity.Default);
        var surfaces = PanelColors.SeenThrough(strip, share);
        var ink = PanelColors.StripInk(theme.RailText, strip, share);
        Assert.True(Contrast(ink, strip) >= PanelColors.TextContrast);
        if (PanelColors.Best([strip, .. surfaces]) >= PanelColors.TextContrast) Assert.All(surfaces, surface => Assert.True(Contrast(ink, surface) >= PanelColors.TextContrast));
        else Assert.Equal(PanelColors.StripInk(theme.RailText, strip, 1), ink);
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void TheTabsOfASeeThroughStripReadOverBothDesktops_AtEveryOpacity(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var (strip, fill, needs) = (Strip(theme), PanelColors.SelectedTab(theme), ContrastNeeds.Of(theme));
        var text = PanelColors.For(theme);
        foreach (var percent in new[] { BarOpacity.Min, BarOpacity.Default, 80, BarOpacity.Max })
        {
            var solid = BarOpacity.RailAlpha(percent);
            // At rest, under the pointer, and on a strip in a workspace's color, which darkens its tabs.
            string[] fills = [strip + "00", theme.Hover.Length == 8 ? theme.Hover : theme.Hover + "14", "00000047"];
            var (backing, ink, painted) = PanelColors.SeeThroughTab(theme.RailText, strip, solid, fills, needs);
            Assert.Equal(fills, painted);
            foreach (var desktop in new[] { "000000", "FFFFFF" })
            {
                var under = LimitColors.Over(strip + Share(backing), LimitColors.Over(strip + Share(solid), desktop));
                foreach (var laid in fills) Assert.True(Contrast(ink, LimitColors.Over(laid, under)) >= needs.Text - 0.1, $"{id} at {percent}%: {ink} on {laid} over {desktop} is {Contrast(ink, LimitColors.Over(laid, under)):0.00}:1");
                var title = PanelColors.TabInks(fill, text.Text, text.Secondary, text.Tertiary, BarOpacity.RailAlpha(Math.Max(percent, BarOpacity.Default)), needs).Title;
                var share = PanelColors.SelectedTabSolid(title, fill, strip, solid, needs);
                var selected = LimitColors.Over(fill + Share(share), LimitColors.Over(strip + Share(solid), desktop));
                Assert.True(share >= solid && Contrast(title, selected) >= needs.Text - 0.1, $"{id} at {percent}%: the selected tab's {title} over {desktop} is {Contrast(title, selected):0.00}:1");
            }
            // Solid bars are left as they are.
            if (percent == BarOpacity.Max) Assert.Equal((0d, 1d), (backing, PanelColors.SelectedTabSolid(text.Text, fill, strip, solid, needs)));
        }
        static string Share(double share) => ((int)Math.Round(share * 255)).ToString("X2");
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void ATabsInkReadsUnderThePointerToo_WhateverTheWorkspacesColorAndItsOwn(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var needs = ContrastNeeds.Of(theme);
        foreach (var workspace in new[] { "202020", "808080", "FFFFFF" })
            foreach (var own in new[] { "FFFFFF", "000000" })
                foreach (var percent in new[] { BarOpacity.Min, BarOpacity.Default, BarOpacity.Max })
                {
                    // As the tab is painted: the workspace's color washed over the strip, its shade at rest, and the tab's own color under the pointer and pressed.
                    var strip = LimitColors.Over(workspace + "66", Strip(theme));
                    string[] fills = ["00000047", own + "1F", own + "17"];
                    var solid = BarOpacity.RailAlpha(percent);
                    var (backing, ink, painted) = PanelColors.SeeThroughTab(theme.RailText, strip, solid, fills, needs);
                    foreach (var desktop in new[] { "000000", "FFFFFF" })
                    {
                        var under = LimitColors.Over(strip + ((int)Math.Round(backing * 255)).ToString("X2"), LimitColors.Over(strip + ((int)Math.Round(solid * 255)).ToString("X2"), desktop));
                        // On some mid-tones no ink at all has the contrast high contrast asks for: there it is the most any has at rest.
                        var least = Math.Min(needs.Text, PanelColors.Best([LimitColors.Over(painted[0], under)]));
                        foreach (var fill in painted)
                            Assert.True(Contrast(ink, LimitColors.Over(fill, under)) >= least - 0.1, $"{id}, {workspace} and {own} at {percent}%: {ink} on {fill} over {desktop} is {Contrast(ink, LimitColors.Over(fill, under)):0.00}:1");
                        // What the pointer is on still shows.
                        Assert.NotEqual(LimitColors.Over(painted[0], under), LimitColors.Over(painted[1], under));
                    }
                }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void EveryMarkReadsOnThePaneHeaderUnderTheSelectedTab(string id)
    {
        var theme = ThemeCatalog.Find(id);
        var header = SelectedTab(theme);
        foreach (var color in new[] { theme.Success, theme.Warning, theme.Danger })
            Assert.True(Contrast(PanelColors.MarkOn(color, header), header) >= PanelColors.MarkContrast, $"{id}: {color} on {header} is {Contrast(PanelColors.MarkOn(color, header), header):0.00}:1");
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void EveryMarkReadsOnTheStrip_AndOnTheSelectedTab_AtEveryMoment(string id)
    {
        // The strip has its own background, dark over white panes in several light themes, and the selected tab is as light as they are.
        // A waiting dot blinks, and its off beat has to read too.
        var theme = ThemeCatalog.Find(id);
        foreach (var (place, surface) in new[] { ("strip", Strip(theme)), ("selected tab", SelectedTab(theme)) })
        {
            var marks = PanelColors.MarksOn(surface, theme.Success, theme.Warning, theme.Danger, theme.Accent, theme.TextTertiary);
            foreach (var (name, mark) in new[]
            {
                ("ready", marks.Ready), ("ring", marks.Working), ("your turn", marks.YourTurn), ("needs you", marks.NeedsYou), ("not running", marks.NotRunning),
                ("your turn, off beat", PanelColors.Dimmed(marks.YourTurn, surface, marks.YourTurnDim)), ("needs you, off beat", PanelColors.Dimmed(marks.NeedsYou, surface, marks.NeedsYouDim))
            })
                Assert.True(Contrast(mark, surface) >= PanelColors.MarkContrast, $"{id}: {name} {mark} on the {place} {surface} is {Contrast(mark, surface):0.00}:1");
            // Both still blink: the off beat is clearly fainter.
            foreach (var (mark, dim) in new[] { (marks.YourTurn, marks.YourTurnDim), (marks.NeedsYou, marks.NeedsYouDim) })
                Assert.True(Contrast(mark, surface) >= 1.25 * Contrast(PanelColors.Dimmed(mark, surface, dim), surface), $"{id}: {mark} on the {place} hardly blinks at {dim}");
        }
    }

    [Fact]
    public void AMarkMadeForOneSurfaceIsNotTheOthers()
    {
        // The fault this guards: the dot of a waiting tab on a dark strip at 30 % opacity was 1.85:1 in SicTerm Light.
        var theme = ThemeCatalog.Find("sic-light");
        var strip = PanelColors.MarksOn(Strip(theme), theme.Success, theme.Warning, theme.Danger, theme.Accent, theme.TextTertiary);
        var selected = PanelColors.MarksOn(SelectedTab(theme), theme.Success, theme.Warning, theme.Danger, theme.Accent, theme.TextTertiary);
        Assert.True(Contrast(PanelColors.Dimmed(strip.YourTurn, Strip(theme), StateDots.BlinkDim), Strip(theme)) < PanelColors.MarkContrast);
        Assert.NotEqual(strip.YourTurn, selected.YourTurn);
        Assert.True(Contrast(strip.YourTurn, SelectedTab(theme)) < PanelColors.MarkContrast);
    }

    private static string Strip(ThemeDefinition theme) => LimitColors.Over(theme.Rail, theme.Base);
    private static string SelectedTab(ThemeDefinition theme) => PanelColors.SelectedTab(theme);

    [Theory]
    [MemberData(nameof(Themes))]
    public void TheSelectedRowStandsOffThePanelInEveryTheme(string id)
    {
        var colors = PanelColors.For(ThemeCatalog.Find(id));
        var fill = LimitColors.Over(colors.Selected, colors.Surface);
        Assert.True(LimitColors.Contrast(fill, colors.Surface) >= PanelColors.SelectedContrast, $"{id}: selected {fill} on {colors.Surface} is {LimitColors.Contrast(fill, colors.Surface):0.00}:1");
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void TheMainInkStandsAboveTheQuieterOnes(string id)
    {
        var colors = PanelColors.For(ThemeCatalog.Find(id));
        var text = PanelColors.Worst(colors.Text, colors.Surfaces);
        foreach (var (name, ink) in new[] { ("secondary", colors.Secondary), ("tertiary", colors.Tertiary) })
            Assert.True(text >= PanelColors.MainLead * PanelColors.Worst(ink, colors.Surfaces), $"{id}: text {text:0.00}:1, {name} {PanelColors.Worst(ink, colors.Surfaces):0.00}:1");
    }

    [Theory]
    [InlineData("sic-light")]
    [InlineData("lagoon-light")]
    [InlineData("garnet-light")]
    public void ALightPanelBesideADarkStripHasDotsOfItsOwn(string id)
    {
        // A dot made vivid for the dark strip is a pale one, which a white panel hides.
        var theme = ThemeCatalog.Find(id);
        var colors = PanelColors.For(theme);
        Assert.True(ThemeFiles.Luminance(LimitColors.Over(theme.Rail, theme.Base)) < 0.4);
        Assert.True(Contrast(StateDots.Vivid(theme.Success, onDark: true), colors.Surface) < PanelColors.MarkContrast);
        Assert.True(Contrast(colors.Success, colors.Surface) >= PanelColors.MarkContrast);
        // The panel and the layer are the same white there, so the layer never showed a selection.
        Assert.Equal(theme.Panel, theme.Layer);
    }

    [Fact]
    public void AColorThatAlreadyReadsIsKept()
    {
        var theme = ThemeCatalog.Find("sic-light");
        var colors = PanelColors.For(theme);
        Assert.Equal(theme.Text, colors.Text);
        Assert.Equal(theme.TextSecondary, colors.Secondary);
        Assert.Equal("1F2629", colors.Text);
        Assert.True(Contrast(colors.Text, colors.Surface) > 1.5 * Contrast(colors.Secondary, colors.Surface));
    }

    [Fact]
    public void AnAccentFromWindowsIsUsedForTheSelectionAndTheRing()
    {
        var theme = ThemeCatalog.Find("fluent-light");
        var colors = PanelColors.For(theme, "8E562E");
        Assert.StartsWith("8E562E", colors.Selected);
        Assert.Equal("8E562E", colors.Accent);
    }

    [Fact]
    public void AnAccentAsLightAsItsPanelStillLeavesAVisibleSelection()
    {
        var theme = ThemeCatalog.Find("sic-light") with { Accent = "FDFDFD" };
        var colors = PanelColors.For(theme);
        Assert.True(LimitColors.Contrast(LimitColors.Over(colors.Selected, colors.Surface), colors.Surface) >= PanelColors.SelectedContrast);
        Assert.All(colors.Surfaces, surface => Assert.True(Contrast(colors.Accent, surface) >= PanelColors.MarkContrast));
    }

    private static double Contrast(string ink, string surface) => LimitColors.Contrast(LimitColors.Over(ink, surface), surface);
}
