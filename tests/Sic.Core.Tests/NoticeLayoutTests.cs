using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class NoticeLayoutTests
{
    private const double Width = 1200, Height = 800, Strip = 40, Header = 30, FindBar = 36;

    /// <summary>A pane as it is laid out: its header above the terminal, or under it with the tabs at the bottom, and the find bar between them.</summary>
    private static (NoticeArea, NoticeArea) Pane(double left, double top, double right, double bottom, bool headerBelow = false, bool find = false)
    {
        var bars = Header + (find ? FindBar : 0);
        return (new(left, top, right, bottom), headerBelow ? new(left, top, right, bottom - bars) : new(left, top + bars, right, bottom));
    }

    [Fact]
    public void WithTheTabsAtTheTopItEndsAtTheTerminalsFootAndStopsUnderTheHeader() =>
        Assert.Equal(new NoticePlace(0, 0, 0, Height - Strip - Header), NoticeLayout.OverWindow(Width, Height, [Pane(0, Strip, Width, Height)], Strip, 0));

    [Fact]
    public void WithTheTabsAtTheBottomItClearsTheStripAndThePaneHeader() =>
        Assert.Equal(new NoticePlace(0, 0, Strip + Header, Height - Strip - Header), NoticeLayout.OverWindow(Width, Height, [Pane(0, 0, Width, Height - Strip, headerBelow: true)], 0, Strip));

    [Theory]
    [InlineData(true, Strip + Header + FindBar)]
    [InlineData(false, 0)]
    public void AnOpenFindBarIsNotCovered(bool tabsBottom, double bottom)
    {
        var (top, foot) = tabsBottom ? (0d, Height - Strip) : (Strip, Height);
        // Beside a pane without one: the notice spans both, so it clears the taller bars.
        var place = NoticeLayout.OverWindow(Width, Height, [Pane(0, top, 600, foot, tabsBottom), Pane(606, top, Width, foot, tabsBottom, find: true)], tabsBottom ? 0 : Strip, tabsBottom ? Strip : 0);
        Assert.Equal(new NoticePlace(0, 0, bottom, Height - Strip - Header - FindBar), place);
    }

    [Fact]
    public void OnlyThePanesAlongTheLowerEdgeSetItsHeight()
    {
        // One pane on the left, two stacked on the right: the lower right one is the shortest at the edge.
        var place = NoticeLayout.OverWindow(Width, Height, [Pane(0, Strip, 600, Height), Pane(606, Strip, Width, 500), Pane(606, 506, Width, Height)], Strip, 0);
        Assert.Equal(new NoticePlace(0, 0, 0, Height - 506 - Header), place);
    }

    [Fact]
    public void ItKeepsToThePanesBesideOrOverTeamComms()
    {
        Assert.Equal(300, NoticeLayout.OverWindow(Width, Height, [Pane(0, Strip, Width - 300, Height)], Strip, 0).Right);
        Assert.Equal(300, NoticeLayout.OverWindow(Width, Height, [Pane(300, Strip, Width, Height)], Strip, 0).Left);
        Assert.Equal(200, NoticeLayout.OverWindow(Width, Height, [Pane(0, Strip, Width, Height - 200)], Strip, 0).Bottom);
    }

    [Fact]
    public void WithNoPaneItKeepsToTheRoomBesideTheStrip()
    {
        Assert.Equal(new NoticePlace(0, 0, 0, Height - Strip), NoticeLayout.OverWindow(Width, Height, [], Strip, 0));
        Assert.Equal(new NoticePlace(0, 0, Strip, Height - Strip), NoticeLayout.OverWindow(Width, Height, [], 0, Strip));
        // A pane not laid out yet is none.
        Assert.Equal(new NoticePlace(0, 0, Strip, Height - Strip), NoticeLayout.OverWindow(Width, Height, [(default, default)], 0, Strip));
    }

    /// <summary>The lower of two stacked panes, too short for a whole notice: its header, and its find bar when open, stay uncovered.</summary>
    [Theory]
    [InlineData(120, false, false)]
    [InlineData(120, true, false)]
    [InlineData(120, false, true)]
    [InlineData(120, true, true)]
    [InlineData(54, false, false)]
    [InlineData(54, false, true)]
    // No more than its bars, and less than them: the terminal has no height at all.
    [InlineData(Header + FindBar, true, false)]
    [InlineData(Header + FindBar, true, true)]
    [InlineData(20, false, false)]
    [InlineData(20, true, true)]
    public void AShortPaneKeepsItsBarsUncovered(double paneHeight, bool find, bool tabsBottom)
    {
        var (top, foot) = tabsBottom ? (0d, Height - Strip) : (Strip, Height);
        var upper = Pane(0, top, Width, foot - paneHeight - 6, tabsBottom);
        var room = Math.Max(0, paneHeight - Header - (find ? FindBar : 0));
        // As a pane is laid out when its bars leave the terminal nothing: at the edge its header is not at.
        var edge = tabsBottom ? foot - paneHeight : foot;
        var pane = new NoticeArea(0, foot - paneHeight, Width, foot);
        var terminal = tabsBottom ? new NoticeArea(0, edge, Width, edge + room) : new NoticeArea(0, edge - room, Width, edge);
        var place = NoticeLayout.OverWindow(Width, Height, [upper, (pane, terminal)], tabsBottom ? 0 : Strip, tabsBottom ? Strip : 0);
        var lower = Height - place.Bottom;
        Assert.Equal(room, place.MostHeight);
        Assert.Equal(terminal.Bottom, lower);
        Assert.True(lower - place.MostHeight >= terminal.Top, "it reaches over the bars above the terminal");
    }

    [Fact]
    public void APaneWithNoTerminalRoomLeavesNoneBesideATallerOne()
    {
        var short_ = (new NoticeArea(606, 740, Width, Height), new NoticeArea(606, Height, Width, Height));
        Assert.Equal(0, NoticeLayout.OverWindow(Width, Height, [Pane(0, Strip, 600, Height), short_], Strip, 0).MostHeight);
    }

    [Theory]
    [InlineData(80, 60, true)]
    [InlineData(60.4, 60, false)]
    [InlineData(60, 60, false)]
    [InlineData(0, 0, false)]
    [InlineData(20, 0, false)]
    [InlineData(20, 0.4, false)]
    [InlineData(20, 1, true)]
    public void ScrollsOnlyWithAPartOutOfViewAndAPartInView(double content, double room, bool scrolls) => Assert.Equal(scrolls, NoticeLayout.Scrolls(content, room));

    [Theory]
    [InlineData(600, 300)]
    [InlineData(80, NoticeLayout.PaneLine)]
    [InlineData(40, 40)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    public void APanesOwnRowsCoverHalfItsTerminalOrALineAndNeverMoreThanIt(double terminal, double most) => Assert.Equal(most, NoticeLayout.MostOverPane(terminal));
}
