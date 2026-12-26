using Sic.Core.Agents;
using Xunit;

namespace Sic.Core.Tests;

public sealed class OtherWorkspacesTests
{
    private const PaneState I = PaneState.Idle, W = PaneState.Working, D = PaneState.Done, E = PaneState.Error, A = PaneState.Attention, B = PaneState.Blocked;
    private const OtherWorkspacesState None = OtherWorkspacesState.None, Ring = OtherWorkspacesState.Working, Yellow = OtherWorkspacesState.YourTurn, Red = OtherWorkspacesState.NeedsYou;

    private static OtherWorkspacesState Mark(int current, params PaneState[][] workspaces) => OtherWorkspaces.Mark(workspaces, current, listShown: false);

    [Fact]
    public void EachTabStateTakesTheRowsColor()
    {
        Assert.Equal(None, OtherWorkspaces.Of(I));
        Assert.Equal(Ring, OtherWorkspaces.Of(W));
        Assert.Equal(Yellow, OtherWorkspaces.Of(D));
        Assert.Equal(Yellow, OtherWorkspaces.Of(A));
        Assert.Equal(Red, OtherWorkspaces.Of(E));
        Assert.Equal(Red, OtherWorkspaces.Of(B));
    }

    [Fact]
    public void RedOutranksYellowOutranksTheRing()
    {
        Assert.Equal(Red, Mark(0, [I], [W, A], [B, D]));
        Assert.Equal(Red, Mark(0, [I], [A], [E]));
        Assert.Equal(Yellow, Mark(0, [I], [W, W], [A]));
        Assert.Equal(Yellow, Mark(0, [I], [D, W]));
        Assert.Equal(Ring, Mark(0, [I], [I, W], [I]));
    }

    [Fact]
    public void ASplitTabsFailedPaneOutranksItsYourTurnSibling()
    {
        // One tab split into a Failed pane and a Your-turn pane: its collapsed state is Attention, which alone reads yellow, so
        // the panes are counted one by one and the failure shows red.
        PaneState[] splitTab = [E, A];
        Assert.Equal(A, splitTab.Max());
        Assert.Equal(Yellow, Mark(0, [I], [splitTab.Max()]));
        Assert.Equal(Red, Mark(0, [I], splitTab));
        Assert.Equal(Red, Mark(0, [I], [A, E, W]));
        Assert.Equal(Red, Mark(0, [I], [W, A], [D, E]));
    }

    [Fact]
    public void NothingWantedOrWorkingShowsNothing()
    {
        Assert.Equal(None, Mark(0, [B], [I, I], []));
        Assert.Equal(None, Mark(0, [W]));
        Assert.Equal(None, Mark(-1));
    }

    [Fact]
    public void TheCurrentWorkspaceIsLeftOut()
    {
        Assert.Equal(None, Mark(1, [I], [B, A, W], [I]));
        Assert.Equal(Ring, Mark(1, [W], [B], [I]));
        Assert.Equal(Yellow, Mark(2, [D], [I], [B]));
    }

    [Fact]
    public void WithNoCurrentWorkspaceEveryOneCounts()
    {
        Assert.Equal(Red, Mark(-1, [B], [W]));
    }

    [Fact]
    public void HiddenWhileTheWorkspacesListShows()
    {
        PaneState[][] workspaces = [[I], [B], [A], [W]];
        Assert.Equal(Red, OtherWorkspaces.Mark(workspaces, 0, listShown: false));
        Assert.Equal(None, OtherWorkspaces.Mark(workspaces, 0, listShown: true));
    }
}
