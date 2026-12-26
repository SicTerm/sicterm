using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TabFitTests
{
    private const double Beside = 60;
    private static List<(double, double)> Tabs(int count, double name = 180) => Enumerable.Repeat((name, Beside), count).ToList();
    private static double Taken(IReadOnlyList<(double Name, double Beside)> tabs, int selected, TabFit.Widths widths) =>
        tabs.Select((tab, index) => tab.Beside + Math.Min(tab.Name, index == selected ? widths.Selected : widths.Others)).Sum();

    [Fact]
    public void WithRoom_TheSelectedTabWidens_AndNoneNarrows()
    {
        Assert.Equal(new TabFit.Widths(360, 200), TabFit.Fit(2000, Tabs(4), 0, expand: true));
        Assert.Equal(new TabFit.Widths(200, 200), TabFit.Fit(2000, Tabs(4), 0, expand: false));
        // Before the strip is laid out.
        Assert.Equal(new TabFit.Widths(360, 200), TabFit.Fit(0, Tabs(4), 0, expand: true));
    }

    [Fact]
    public void TheSelectedTabGivesUpItsExtraRoomFirst() =>
        Assert.Equal(new TabFit.Widths(250, 200), TabFit.Fit(3 * Beside + 2 * 200 + 250, Tabs(3, 340), 1, expand: true));

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    [InlineData(9)]
    public void ThenTheOthersNarrow_BeforeTheStripScrolls(int count)
    {
        var tabs = Tabs(count);
        var widths = TabFit.Fit(1200, tabs, 0, expand: true);
        Assert.InRange(widths.Others, TabFit.Least, 179);
        Assert.True(widths.Selected >= widths.Others);
        Assert.InRange(Taken(tabs, 0, widths), 1200 - count, 1200);
    }

    [Theory]
    [InlineData(170, 84)]
    [InlineData(154, 84)]
    [InlineData(153, 0)]
    [InlineData(120, 0)]
    [InlineData(0, 0)]
    public void TheArrowsStayAwayWhereTheyLeaveNoRoomForTheSelectedTabsIconAndCloseButton(double room, double arrows)
    {
        Assert.Equal(arrows, TabFit.ArrowsIn(room, 84, beside: 100, spare: 30));
        var widths = TabFit.Fit(Math.Max(1, room), [(180, 100), (180, 60)], 0, expand: true, arrows: arrows, spare: 30);
        // Down to a strip narrower than those two alone.
        if (room >= 70) Assert.InRange(widths.Selected + 100 - (widths.Compact ? 30 : 0), 0, room - arrows);
    }

    [Theory]
    [InlineData(150, 25, false)]
    [InlineData(125, 0, false)]
    // As on a tab in a distribution at a text size of 130 %: its marks would push the close button out of 120 px.
    [InlineData(120, 65, true)]
    [InlineData(55, 0, true)]
    public void TheMarksGiveWayBeforeTheSelectedTabsCloseButton(double room, double name, bool bare)
    {
        // 150 beside the name: gaps to spare of 25, marks of 70, and what stays, the icon and the close button among it.
        var widths = TabFit.FitStrip(room, [(180, 150), (180, 60)], 0, expand: true, close: 36, scale: 1.3, arrows: 0, spare: 25, marks: 70);
        Assert.Equal((name, bare, true), (widths.Selected, widths.Bare, widths.Compact));
        Assert.True(widths.Selected + 150 - 25 - (bare ? 70 : 0) <= room);
        // A tab with none has none to leave out.
        Assert.False(TabFit.FitStrip(room, [(180, 150), (180, 60)], 0, expand: true, close: 36, scale: 1.3, arrows: 0, spare: 25).Bare);
    }

    [Fact]
    public void ThePlaceForCloseButtonsIsTheFirstToGo()
    {
        var tabs = Tabs(4);
        // Four tabs of 240, and 36 for each of the three that are not selected.
        Assert.Equal(new TabFit.Widths(360, 200, Reserve: true), TabFit.FitStrip(4 * 240 + 3 * 36, tabs, 0, expand: true, close: 36));
        var tighter = TabFit.FitStrip(4 * 240 + 3 * 36 - 1, tabs, 0, expand: true, close: 36);
        Assert.False(tighter.Reserve);
        Assert.Equal(200, tighter.Others);
        // Before the strip is laid out, as with all the room there is.
        Assert.True(TabFit.FitStrip(0, tabs, 0, expand: true, close: 36).Reserve);
    }

    [Fact]
    public void WithTooManyTabs_NoneGoesUnderItsLeast_AndTheSelectedOneIsNotCutForNothing()
    {
        // The strip scrolls then, and cutting the selected tab's name would gain nothing.
        Assert.Equal(new TabFit.Widths(TabFit.Usual, TabFit.Least), TabFit.Fit(900, Tabs(30), 0, expand: true));
        Assert.Equal(new TabFit.Widths(TabFit.Usual * 1.3, TabFit.Least * 1.3), TabFit.Fit(900, Tabs(30), 0, expand: true, 1.3));
        // Nor would it be read whole in a strip narrower than the tab.
        Assert.Equal(150, TabFit.Fit(Beside + 150, Tabs(30), 0, expand: true).Selected);
        // The scroll arrows take their part of that room first.
        Assert.Equal(110, TabFit.Fit(Beside + 150, Tabs(30), 0, expand: true, arrows: 40).Selected);
        Assert.Equal(30, TabFit.Fit(Beside + 70, Tabs(30), 0, expand: true, arrows: 40).Selected);
        // What it can spare beside it goes to a name so short, and stays where there is room for one.
        Assert.Equal((50d, true), TabFit.Fit(Beside + 70, Tabs(30), 0, expand: true, arrows: 40, spare: 20) is var tight ? (tight.Selected, tight.Compact) : default);
        Assert.Equal((0d, true), TabFit.Fit(Beside, Tabs(30), 0, expand: true, arrows: 40, spare: 20) is var none ? (none.Selected, none.Compact) : default);
        Assert.False(TabFit.Fit(Beside + 150, Tabs(30), 0, expand: true, arrows: 40, spare: 20).Compact);
        // Its close button is in sight whatever is left of the name.
        Assert.Equal(0, TabFit.Fit(Beside, Tabs(30), 0, expand: true, arrows: 40).Selected);
        // With room for every tab at its least, it is cut to fit.
        var cut = TabFit.Fit(9 * (Beside + TabFit.Least) + Beside + 120, Tabs(10), 0, expand: true);
        Assert.Equal(TabFit.Least, cut.Others);
        Assert.InRange(cut.Selected, 119, 120);
    }

    [Theory]
    [InlineData(8, 200)]
    [InlineData(40, 200)]
    [InlineData(56, 56)]
    [InlineData(180, 72)]
    [InlineData(180, 20)]
    public void ATabIsAsWideWithItsCloseButtonOverItsNameAsWithout(double name, double room)
    {
        var (least, most) = TabFit.NameWidth(name, room, 36, over: true, closeShown: false);
        var under = TabFit.NameWidth(name, room, 36, over: true, closeShown: true);
        Assert.Equal((least, most), (most, least));
        Assert.Equal(Math.Max(36, most), under.Most + 36);
        Assert.True(most <= room);
        // A short name has room for the button from the start, or the tab would grow under the pointer.
        Assert.True(most >= Math.Min(room, 36 + TabFit.NameBesideClose));
        // With a place kept for the button the name takes what it needs.
        Assert.Equal((0, room), TabFit.NameWidth(name, room, 36, over: false, closeShown: true));
    }

    [Fact]
    public void TheRoomAShortNameHasForItsCloseButtonIsCounted()
    {
        List<(double, double)> tabs = [(180, Beside), (10, Beside), (10, Beside)];
        // Names of 52, though they need 10.
        Assert.Equal(new TabFit.Widths(150, TabFit.Least), TabFit.FitStrip(3 * Beside + 150 + 2 * 52, tabs, 0, expand: false, close: 36));
    }

    [Fact]
    public void AShortNameLeavesItsRoomToTheOthers()
    {
        List<(double, double)> tabs = [(180, Beside), (40, Beside), (40, Beside), (300, Beside), (300, Beside)];
        Assert.Equal(200, TabFit.Fit(5 * Beside + 180 + 80 + 2 * 200, tabs, 0, expand: true).Others);
    }
}
