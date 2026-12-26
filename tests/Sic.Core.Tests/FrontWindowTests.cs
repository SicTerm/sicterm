using Sic.Core.Agents;
using Sic.Core.Alerts;
using Xunit;

namespace Sic.Core.Tests;

public sealed class FrontWindowTests
{
    private const int SicTerm = 100;

    // SicTerm (100) started OpenConsole (200), a pane's console host, and agy (300) under it, which started a tool (400);
    // Explorer (10) started SicTerm and Notepad (20).
    private static readonly Dictionary<int, int> Parents = new() { [100] = 10, [200] = 100, [300] = 200, [400] = 300, [20] = 10, [10] = 4 };

    private static int? ParentOf(int id) => Parents.TryGetValue(id, out var parent) ? parent : null;

    private static FrontWindow Shown(int processId) => new(processId, Visible: true, Cloaked: false, Minimized: false);

    [Fact]
    public void AHiddenWindowInFront_KeepsSicTermWatched()
    {
        // A console program brought its pseudoconsole's hidden window forward: nobody can be looking at it.
        Assert.True(new FrontWindow(999, Visible: false, Cloaked: false, Minimized: false).KeepsWatched(SicTerm, ParentOf));
        Assert.True(new FrontWindow(999, Visible: true, Cloaked: true, Minimized: false).KeepsWatched(SicTerm, ParentOf));
        Assert.True(new FrontWindow(999, Visible: true, Cloaked: false, Minimized: true).KeepsWatched(SicTerm, ParentOf));
    }

    [Fact]
    public void APanesProgramInFront_KeepsSicTermWatched()
    {
        Assert.True(Shown(SicTerm).KeepsWatched(SicTerm, ParentOf));
        Assert.True(Shown(200).KeepsWatched(SicTerm, ParentOf));
        Assert.True(Shown(400).KeepsWatched(SicTerm, ParentOf));
    }

    [Fact]
    public void AnotherAppInFront_OrNothing_LeavesSicTermOutOfView()
    {
        Assert.False(Shown(20).KeepsWatched(SicTerm, ParentOf));
        Assert.False(Shown(10).KeepsWatched(SicTerm, ParentOf));
        Assert.False(Shown(555).KeepsWatched(SicTerm, ParentOf));
        // A locked desktop, or nothing active.
        Assert.False(FrontWindow.None.KeepsWatched(SicTerm, ParentOf));
    }

    [Fact]
    public void DescendsFrom_StopsAtALoopOrAMissingParent()
    {
        var looped = new Dictionary<int, int> { [1] = 2, [2] = 3, [3] = 1 };
        Assert.False(FrontWindow.DescendsFrom(1, SicTerm, id => looped.TryGetValue(id, out var parent) ? parent : null));
        Assert.False(FrontWindow.DescendsFrom(7, SicTerm, _ => null));
        Assert.False(FrontWindow.DescendsFrom(7, SicTerm, _ => 0));
    }

    [Fact]
    public void ATurnEndingWhileStillWatched_IsSeen()
    {
        // The window says it is in view while a hidden window holds the active one, so the pane stays selected: agy's done is
        // seen as it arrives, nothing blinks and no chime rings.
        var start = DateTimeOffset.UnixEpoch;
        var held = new FrontWindow(999, Visible: false, Cloaked: false, Minimized: false).KeepsWatched(SicTerm, ParentOf);
        var tracker = new PresenceTracker("agy", selected: true);
        tracker.Input(start);
        tracker.Report(new ProgramStatus(ProgramState.Working), start.AddSeconds(1));
        tracker.Selected(held, start.AddSeconds(5));
        tracker.Report(new ProgramStatus(ProgramState.Done), start.AddSeconds(20));
        Assert.Equal(PaneState.Idle, tracker.State(start.AddSeconds(20)));
        Assert.Equal(0, tracker.TurnsEnded);
    }
}
