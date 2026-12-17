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
    [InlineData(null, "general")]
    [InlineData("", "general")]
    [InlineData("keyboard", "general")]
    public void AnUnknownWordOpensGeneral(string? tab, string expected) => Assert.Equal(expected, SettingsTabs.Normalize(tab));

    [Fact]
    public void SixTabsEachWithALabelThatNormalizeToThemselves()
    {
        Assert.Equal(6, SettingsTabs.Choices.Count);
        Assert.Equal("SicTeams", SettingsTabs.Label(SettingsTabs.Teams));
        foreach (var choice in SettingsTabs.Choices)
        {
            Assert.Equal(choice, SettingsTabs.Normalize(choice));
            Assert.NotEmpty(SettingsTabs.Label(choice));
        }
        Assert.Equal("General", SettingsTabs.Label("sideways"));
    }
}
