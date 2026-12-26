using Sic.Core.Appearance;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SidebarRowsTests
{
    [Theory]
    [InlineData("Mythos 5.2", null, "Refactor logging pipeline", "Mythos 5.2 · Refactor logging pipeline")]
    [InlineData("Opus 5.5", null, null, "Opus 5.5")]
    [InlineData("Opus 5.5", "Working…", "Draft release notes", "Opus 5.5 · Working… · Draft release notes")]
    [InlineData(null, "Waiting on Sam", null, "Waiting on Sam")]
    [InlineData(null, null, null, "")]
    [InlineData("  ", "", " ", "")]
    public void Line_JoinsTheNonEmptyParts(string? model, string? state, string? subfolder, string expected) =>
        Assert.Equal(expected, SidebarRows.Line(model, state, subfolder));

    [Theory]
    [InlineData("Ready", null)]
    [InlineData("Working…", "Working…")]
    [InlineData("Your turn", "Your turn")]
    [InlineData("Not running", null)]
    [InlineData("Needs you", "Needs you")]
    [InlineData("You have it", "You have it")]
    [InlineData("Starting", "Starting")]
    [InlineData("Exited", "Exited")]
    [InlineData("Failed", "Failed")]
    public void State_LeavesOutReadyAndNotRunning(string state, string? expected) => Assert.Equal(expected, SidebarRows.State(state));

    [Fact]
    public void Line_IsEmptyForAPlaceholderThatIsNotRunning_WithNoModelOrSubfolder()
    {
        Assert.Equal("", SidebarRows.Line(null, SidebarRows.State(SidebarRows.NotRunning), null));
        Assert.Equal("Opus 5.5", SidebarRows.Line("Opus 5.5", SidebarRows.State(SidebarRows.NotRunning), null));
        Assert.Equal("Reports", SidebarRows.Line(null, SidebarRows.State(SidebarRows.NotRunning), "Reports"));
    }

    [Fact]
    public void Subfolder_NamesALeafButNeverTheWorkspacesOwnFolder()
    {
        Assert.Equal("Refactor logging pipeline", SidebarRows.Subfolder(@"C:\Projects\Demo", @"C:\Projects\Demo\Refactor logging pipeline", show: true));
        Assert.Equal("deep", SidebarRows.Subfolder(@"C:\Projects\Demo", @"C:\Projects\Demo\a\deep\", show: true));
        Assert.Null(SidebarRows.Subfolder(@"C:\Projects\Demo", @"c:\projects\demo\", show: true));
        Assert.Null(SidebarRows.Subfolder(@"C:\Projects\Demo", @"C:\Projects\Demo\sub", show: false));
        Assert.Null(SidebarRows.Subfolder(@"C:\Projects\Demo", "", show: true));
        Assert.Null(SidebarRows.Subfolder(@"C:\Projects\Demo", null, show: true));
        // Scratch has no folder of its own, so every session's is named.
        Assert.Equal("Downloads", SidebarRows.Subfolder(null, @"C:\Users\me\Downloads", show: true));
        Assert.Equal(@"C:\", SidebarRows.Subfolder(null, @"C:\", show: true));
    }

    [Fact]
    public void Listed_HidesInactiveWorkspaces_ButTheCurrentOne_AndNeverAll()
    {
        (int, bool)[] workspaces = [(2, false), (0, false), (0, true), (1, false), (0, false)];
        var (listed, hidden) = SidebarRows.Listed(workspaces, hideInactive: true);
        Assert.Equal([true, false, true, true, false], listed);
        Assert.Equal(2, hidden);
        var (all, none) = SidebarRows.Listed(workspaces, hideInactive: false);
        Assert.All(all, Assert.True);
        Assert.Equal(0, none);
        // Every workspace empty: all of them listed, so the panel is never blank.
        var (empty, emptyHidden) = SidebarRows.Listed([(0, false), (0, false), (0, false)], hideInactive: true);
        Assert.All(empty, Assert.True);
        Assert.Equal(0, emptyHidden);
        Assert.Empty(SidebarRows.Listed([], hideInactive: true).Listed);
    }

    [Theory]
    [InlineData(false, false, 200d, 28)]
    [InlineData(false, true, 200d, 28)]
    [InlineData(true, false, 200d, 28)]
    [InlineData(true, true, 360d, 60)]
    public void WithRoomForAll_ATabHasItsUsualWidth(bool expand, bool selected, double width, int characters)
    {
        var fit = TabFit.FitStrip(5000, [(500, 40), (500, 40)], 0, expand, close: 36);
        Assert.Equal((width, characters), (selected ? fit.Selected : fit.Others, TabLabels.TabCharacters(expand, selected)));
    }

    [Theory]
    [InlineData(200, 90, 48, 48)]
    [InlineData(140, 90, 48, 44)]
    [InlineData(120, 90, 48, 0)]
    [InlineData(100, 100, 48, 0)]
    // A short badge is whole or not there.
    [InlineData(120, 90, 24, 24)]
    [InlineData(118, 90, 24, 0)]
    [InlineData(200, 90, 0, 0)]
    public void ABadgeHasOnlyWhatTheNameLeaves(double room, double name, double badge, double expected) => Assert.Equal(expected, SidebarRows.BadgeRoom(room, name, badge, 6));

    [Theory]
    [InlineData(420, double.PositiveInfinity, 420)]
    [InlineData(10, double.PositiveInfinity, PanelLayout.MinSettingsHeight)]
    [InlineData(5000, 1000, 850)]
    [InlineData(500, 1000, 500)]
    [InlineData(420, 300, 255)]
    [InlineData(420, 200, PanelLayout.MinSettingsHeight)]
    [InlineData(150, 0, PanelLayout.MinSettingsHeight)]
    public void ClampSettingsHeight_KeepsTheDrawerBetweenItsBounds(int requested, double room, int expected) =>
        Assert.Equal(expected, PanelLayout.ClampSettingsHeight(requested, room));

    [Fact]
    public void Preferences_DefaultToTheNewSidebarAndSettingsDrawer()
    {
        var preferences = new AppPreferences();
        Assert.True(preferences.ShowSubfolderNames);
        Assert.True(preferences.HideEmptyWorkspaces);
        Assert.False(preferences.SettingsOpen);
        Assert.Equal(PanelLayout.DefaultSettingsHeight, preferences.SettingsHeight);
        Assert.Equal(420, PanelLayout.DefaultSettingsHeight);
        Assert.Null(preferences.DraggedSettingsHeight);
    }
}
