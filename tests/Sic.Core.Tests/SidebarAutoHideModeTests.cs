using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SidebarAutoHideModeTests
{
    [Theory]
    [InlineData("off", "off")]
    [InlineData("rail", "rail")]
    [InlineData("all", "all")]
    [InlineData(" ALL ", "all")]
    [InlineData("Rail", "rail")]
    [InlineData("panel", "off")]
    [InlineData("", "off")]
    [InlineData(null, "off")]
    public void AnUnknownWordKeepsTheSidebarDocked(string? mode, string expected) => Assert.Equal(expected, SidebarAutoHideMode.Normalize(mode));

    [Fact]
    public void TheEarlierSwitchIsRailOnlyOrOff()
    {
        Assert.Equal("rail", SidebarAutoHideMode.FromSwitch(true));
        Assert.Equal("off", SidebarAutoHideMode.FromSwitch(false));
    }

    [Theory]
    [InlineData("off", false, false)]
    [InlineData("off", true, false)]
    [InlineData("rail", false, true)]
    [InlineData("rail", true, false)]
    [InlineData("all", false, true)]
    [InlineData("all", true, true)]
    [InlineData("sideways", false, false)]
    public void OnlyRailAndOpenPanelOverlaysWithThePanelOpen(string mode, bool panelOpen, bool overlays) =>
        Assert.Equal(overlays, SidebarAutoHideMode.Overlays(mode, panelOpen));

    [Fact]
    public void EveryChoiceIsItsOwnWordWithALabelAndASummary()
    {
        Assert.Equal(["off", "rail", "all"], SidebarAutoHideMode.Choices);
        foreach (var choice in SidebarAutoHideMode.Choices) Assert.Equal(choice, SidebarAutoHideMode.Normalize(choice));
        Assert.Equal(["Off", "Rail only", "Rail & open panel"], SidebarAutoHideMode.Choices.Select(SidebarAutoHideMode.Label));
        Assert.Equal(["", "rail autohides", "sidebar & panel autohide"], SidebarAutoHideMode.Choices.Select(SidebarAutoHideMode.Summary));
    }
}
