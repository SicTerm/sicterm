using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SettingsTabsTests
{
    [Theory]
    [InlineData("agents", "agents")]
    [InlineData(" Terminal ", "terminal")]
    [InlineData("about", "about")]
    [InlineData("Teams", "teams")]
    [InlineData("Appearance", "appearance")]
    [InlineData("LAYOUT", "layout")]
    [InlineData("alerts", "alerts")]
    [InlineData(null, "general")]
    [InlineData("", "general")]
    [InlineData("keyboard", "general")]
    public void AnUnknownWordOpensGeneral(string? tab, string expected) => Assert.Equal(expected, SettingsTabs.Normalize(tab));

    [Fact]
    public void EightCategoriesInStripOrderEachWithALabelAndAGlyph()
    {
        Assert.Equal(["general", "appearance", "layout", "terminal", "alerts", "agents", "teams", "about"], SettingsTabs.Choices);
        Assert.Equal("SicTeams", SettingsTabs.Label(SettingsTabs.Teams));
        Assert.Equal("Terminal & Shell", SettingsTabs.Label(SettingsTabs.Terminal));
        Assert.Equal("About & Data", SettingsTabs.Label(SettingsTabs.About));
        foreach (var choice in SettingsTabs.Choices)
        {
            Assert.Equal(choice, SettingsTabs.Normalize(choice));
            Assert.NotEmpty(SettingsTabs.Label(choice));
            // One Segoe Fluent Icons glyph, from the Private Use Area.
            var glyph = Assert.Single(SettingsTabs.Glyph(choice));
            Assert.InRange(glyph, '\uE000', '\uF8FF');
        }
        Assert.Equal(SettingsTabs.Choices.Count, SettingsTabs.Choices.Select(SettingsTabs.Label).Distinct().Count());
        Assert.Equal(SettingsTabs.Choices.Count, SettingsTabs.Choices.Select(SettingsTabs.Glyph).Distinct().Count());
        Assert.Equal("General", SettingsTabs.Label("sideways"));
        Assert.Equal(SettingsTabs.Glyph(SettingsTabs.General), SettingsTabs.Glyph("sideways"));
    }

    [Fact]
    public void NoCategoryWearsAGlyphOfTheRailBesideTheDrawer()
    {
        Assert.Equal(["\uE713", "\uE99A"], SettingsTabs.RailGlyphs);
        Assert.Equal("\uE9E9", SettingsTabs.Glyph(SettingsTabs.General));
        Assert.Equal("\uEC7A", SettingsTabs.Glyph(SettingsTabs.Agents));
        foreach (var choice in SettingsTabs.Choices) Assert.DoesNotContain(SettingsTabs.Glyph(choice), SettingsTabs.RailGlyphs);
    }

    [Theory]
    [InlineData("general", 1, "appearance")]
    [InlineData("appearance", -1, "general")]
    [InlineData("about", 1, "general")]
    [InlineData("general", -1, "about")]
    [InlineData("layout", 3, "agents")]
    [InlineData("terminal", 8, "terminal")]
    [InlineData("terminal", -9, "layout")]
    [InlineData("agents", 0, "agents")]
    [InlineData("sideways", 1, "appearance")]
    [InlineData(null, -1, "about")]
    public void StepWrapsRoundTheCategories(string? current, int delta, string expected) => Assert.Equal(expected, SettingsTabs.Step(current, delta));
}
