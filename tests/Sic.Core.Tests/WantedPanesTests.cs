using Sic.Core.Agents;
using Xunit;

namespace Sic.Core.Tests;

public sealed class WantedPanesTests
{
    private const PaneState I = PaneState.Idle, W = PaneState.Working, D = PaneState.Done, E = PaneState.Error, A = PaneState.Attention, B = PaneState.Blocked;

    [Fact]
    public void TheFourStatesThatShowInBoldAreWanted()
    {
        Assert.Equal([D, E, A, B], Enum.GetValues<PaneState>().Where(WantedPanes.IsWanted));
    }

    [Fact]
    public void GoesToTheNextWantedPaneInPanelOrder()
    {
        PaneState[] panes = [I, A, W, D, I];
        Assert.Equal(1, WantedPanes.Next(panes, 0));
        Assert.Equal(3, WantedPanes.Next(panes, 1));
        Assert.Equal(3, WantedPanes.Next(panes, 2));
    }

    [Fact]
    public void WrapsRoundFromTheEnd()
    {
        PaneState[] panes = [E, I, A, I];
        Assert.Equal(0, WantedPanes.Next(panes, 2));
        Assert.Equal(0, WantedPanes.Next(panes, 3));
    }

    [Fact]
    public void WithNoPaneFocusedStartsAtTheFirst()
    {
        Assert.Equal(0, WantedPanes.Next([D, A], -1));
        Assert.Equal(1, WantedPanes.Next([I, A], -1));
    }

    [Fact]
    public void BlockedPanesComeFirst()
    {
        PaneState[] panes = [A, B, D, E, B, A];
        Assert.Equal(1, WantedPanes.Next(panes, 0));
        Assert.Equal(4, WantedPanes.Next(panes, 1));
        Assert.Equal(1, WantedPanes.Next(panes, 4));
        // From a pane that is not Blocked itself, past the wanted ones that are not.
        Assert.Equal(4, WantedPanes.Next(panes, 2));
    }

    [Fact]
    public void NothingWantedMovesNothing()
    {
        Assert.Null(WantedPanes.Next([I, W, I], 1));
        Assert.Null(WantedPanes.Next([], -1));
    }

    [Fact]
    public void TheCurrentPaneIsChosenOnlyWhenItAloneIsWanted()
    {
        Assert.Equal(1, WantedPanes.Next([I, A, W], 1));
        Assert.Equal(2, WantedPanes.Next([I, A, D], 1));
        Assert.Equal(1, WantedPanes.Next([A, B, D], 1));
    }
}
