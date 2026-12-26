using Sic.Core.Agents;
using Xunit;

namespace Sic.Core.Tests;

public sealed class StatusMarksTests
{
    [Theory]
    [InlineData(PaneState.Blocked, StatusMark.NeedsYou)]
    [InlineData(PaneState.Error, StatusMark.NeedsYou)]
    [InlineData(PaneState.Attention, StatusMark.YourTurn)]
    [InlineData(PaneState.Done, StatusMark.YourTurn)]
    [InlineData(PaneState.Working, StatusMark.Working)]
    [InlineData(PaneState.Idle, StatusMark.None)]
    public void ARunningSessionIsMarkedByItsState_AndNotAtAllWhenReady(PaneState state, StatusMark expected) =>
        Assert.Equal(expected, StatusMarks.Of(state, running: true, starting: false, failed: false));

    [Fact]
    public void AReadySessionHasNoMark_AloneOrBesideOthersThatAreReady()
    {
        var ready = SessionState.Of(SessionProcess.Running, PaneState.Idle);
        Assert.Equal(StatusMark.None, StatusMarks.Of(PaneState.Idle, running: true, starting: false, failed: false));
        Assert.Equal(StatusMark.None, ready.Mark);
        Assert.Equal(StatusMark.None, SessionState.Together([ready, ready]).Mark);
    }

    [Fact]
    public void WhatIsNotRunningIsHollow_StartingSpins_AndAFailureIsRed()
    {
        Assert.Equal(StatusMark.NotRunning, StatusMarks.Of(PaneState.Idle, running: false, starting: false, failed: false));
        Assert.Equal(StatusMark.Working, StatusMarks.Of(PaneState.Idle, running: false, starting: true, failed: false));
        Assert.Equal(StatusMark.NeedsYou, StatusMarks.Of(PaneState.Idle, running: false, starting: false, failed: true));
        // One failed session beside one that runs: the tab they share shows the failure.
        Assert.Equal(StatusMark.NeedsYou, StatusMarks.Of(PaneState.Idle, running: true, starting: false, failed: true));
    }

    [Theory]
    [InlineData(PaneState.Idle, PaneState.Error)]
    [InlineData(PaneState.Working, PaneState.Error)]
    [InlineData(PaneState.Done, PaneState.Error)]
    [InlineData(PaneState.Attention, PaneState.Error)]
    [InlineData(PaneState.Error, PaneState.Error)]
    [InlineData(PaneState.Blocked, PaneState.Blocked)]
    public void AProcessThatFailedIsAFailure_WhateverItsAgentWasDoing(PaneState state, PaneState expected)
    {
        Assert.Equal(expected, StatusMarks.With(state, failed: true));
        Assert.Equal(state, StatusMarks.With(state, failed: false));
        Assert.Equal(StatusMark.NeedsYou, StatusMarks.Of(state, running: true, starting: false, failed: true));
    }

    [Fact]
    public void ANameIsBoldWhileItsSessionWaitsOrFailed() =>
        Assert.Equal([StatusMark.YourTurn, StatusMark.NeedsYou], Enum.GetValues<StatusMark>().Where(StatusMarks.Wanted));

    [Fact]
    public void AFailureStandsAboveAFinishedTurn_ThoughTheStatesAreNumberedTheOtherWay()
    {
        Assert.True(PaneState.Attention > PaneState.Error);
        Assert.Equal(PaneState.Error, StatusMarks.MostUrgent([PaneState.Attention, PaneState.Error, PaneState.Working]));
        Assert.Equal(PaneState.Blocked, StatusMarks.MostUrgent([PaneState.Error, PaneState.Blocked]));
        Assert.Equal(PaneState.Attention, StatusMarks.MostUrgent([PaneState.Done, PaneState.Attention]));
        Assert.Equal(PaneState.Working, StatusMarks.MostUrgent([PaneState.Idle, PaneState.Working]));
        Assert.Equal(PaneState.Idle, StatusMarks.MostUrgent([]));
        // The same order the indicator for the other workspaces has.
        foreach (var a in Enum.GetValues<PaneState>())
            foreach (var b in Enum.GetValues<PaneState>())
                if (OtherWorkspaces.Of(a) > OtherWorkspaces.Of(b)) Assert.Equal(a, StatusMarks.MostUrgent([a, b]));
    }

    [Fact]
    public void AFoldedWorkspaceNamesOnlyWhatIsOutOfTheOrdinary()
    {
        Assert.Null(StatusMarks.Exception([]));
        Assert.Null(StatusMarks.Exception([PaneState.Idle, PaneState.Working]));
        Assert.Equal(("2 waiting", StatusMark.NeedsYou), StatusMarks.Exception([PaneState.Blocked, PaneState.Attention, PaneState.Done, PaneState.Idle]));
        Assert.Equal(("1 waiting", StatusMark.YourTurn), StatusMarks.Exception([PaneState.Attention, PaneState.Done]));
        Assert.Equal(("1 failed", StatusMark.NeedsYou), StatusMarks.Exception([PaneState.Attention, PaneState.Error]));
        Assert.Equal(("2 done", StatusMark.YourTurn), StatusMarks.Exception([PaneState.Done, PaneState.Done, PaneState.Working]));
    }

    [Fact]
    public void AFoldersBadgeSaysHowManyAndWhatTheyDo()
    {
        Assert.Equal("", StatusMarks.Count([]));
        Assert.Equal("1 session", StatusMarks.Count([PaneState.Idle]));
        Assert.Equal("3 sessions: 1 waiting, 1 working", StatusMarks.Count([PaneState.Working, PaneState.Blocked, PaneState.Idle]));
    }

    [Fact]
    public void ItsTooltipNamesEveryState()
    {
        Assert.Equal("", StatusMarks.Summary([PaneState.Idle]));
        Assert.Equal("2 waiting, 1 failed, 1 done, 1 working", StatusMarks.Summary([PaneState.Working, PaneState.Blocked, PaneState.Error, PaneState.Attention, PaneState.Done, PaneState.Idle]));
    }

    [Fact]
    public void TheStatusBarCountsWhatRuns_AndNamesEachStateItsDotCanStandFor()
    {
        Assert.Equal("3 running · 1 tab", StatusMarks.Line(3, [PaneState.Idle, PaneState.Idle, PaneState.Idle], 1));
        Assert.Equal("6 running · 1 working · 2 waiting · 1 failed · 1 done · 4 tabs",
            StatusMarks.Line(6, [PaneState.Working, PaneState.Blocked, PaneState.Attention, PaneState.Error, PaneState.Done, PaneState.Idle], 4));
        Assert.Equal("0 tabs · nothing running", StatusMarks.Line(0, [], 0));
        Assert.Equal("1 failed · 2 tabs · nothing running", StatusMarks.Line(0, [PaneState.Error], 2));
    }
}
