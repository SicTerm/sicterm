using Sic.Core.Agents;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A session's one state, from its process, its agent and its team.</summary>
public sealed class SessionStateTests
{
    private static SessionState Running(PaneState agent, string? kind = null, TeamHold team = TeamHold.None) => SessionState.Of(SessionProcess.Running, agent, kind, team);

    [Theory]
    [InlineData(PaneState.Idle, null, "Ready", StatusMark.None)]
    [InlineData(PaneState.Working, null, "Working…", StatusMark.Working)]
    [InlineData(PaneState.Attention, null, "Your turn", StatusMark.YourTurn)]
    [InlineData(PaneState.Done, null, "Done", StatusMark.YourTurn)]
    [InlineData(PaneState.Error, null, "Failed", StatusMark.NeedsYou)]
    [InlineData(PaneState.Blocked, null, "Needs you", StatusMark.NeedsYou)]
    [InlineData(PaneState.Blocked, "permission", "Needs you (permission)", StatusMark.NeedsYou)]
    [InlineData(PaneState.Blocked, "auth", "Needs you (sign-in)", StatusMark.NeedsYou)]
    public void ARunningSessionIsWhatItsAgentDoes(PaneState agent, string? kind, string words, StatusMark mark)
    {
        var session = Running(agent, kind);
        Assert.Equal((agent, words, mark), (session.State, session.Words, session.Mark));
    }

    [Theory]
    [InlineData(SessionProcess.NotRunning, "Not running", StatusMark.NotRunning)]
    [InlineData(SessionProcess.Starting, "Starting", StatusMark.Working)]
    [InlineData(SessionProcess.Exited, "Exited", StatusMark.NotRunning)]
    [InlineData(SessionProcess.Failed, "Error", StatusMark.NeedsYou)]
    public void OneThatDoesNotRunIsWhatItsProcessDid(SessionProcess process, string words, StatusMark mark)
    {
        var session = SessionState.Of(process, PaneState.Idle);
        Assert.Equal((words, mark), (session.Words, session.Mark));
        Assert.Equal(process == SessionProcess.Failed ? PaneState.Error : PaneState.Idle, session.State);
    }

    [Theory]
    [InlineData(PaneState.Idle)]
    [InlineData(PaneState.Working)]
    [InlineData(PaneState.Attention)]
    public void AFailedProcessIsAFailure_WhateverItsAgentWasDoing(PaneState agent) => Assert.Equal(PaneState.Error, SessionState.Of(SessionProcess.Failed, agent).State);

    [Theory]
    [InlineData(PaneState.Idle)]
    [InlineData(PaneState.Working)]
    [InlineData(PaneState.Done)]
    public void ASubAgentItsTeamHoldsNeedsTheUser_WhateverItsAgentSays(PaneState agent)
    {
        var limit = Running(agent, team: TeamHold.LimitReached);
        Assert.Equal((PaneState.Blocked, "Limit reached", StatusMark.NeedsYou), (limit.State, limit.Words, limit.Mark));
        var waiting = Running(agent, team: TeamHold.Waiting);
        Assert.Equal((PaneState.Blocked, "Needs you"), (waiting.State, waiting.Words));
        // Its process gone, the team holds nothing.
        Assert.Equal("Exited", SessionState.Of(SessionProcess.Exited, PaneState.Idle, team: TeamHold.LimitReached).Words);
    }

    [Fact]
    public void ALeadWithResultsItDoesNotTakeUp_NeedsTheUser_UnlessItSaysMoreItself()
    {
        foreach (var agent in new[] { PaneState.Idle, PaneState.Attention, PaneState.Done })
        {
            var held = Running(agent, team: TeamHold.Results);
            Assert.Equal((PaneState.Blocked, "Results waiting", StatusMark.NeedsYou), (held.State, held.Words, held.Mark));
        }
        Assert.Equal("Needs you (permission)", Running(PaneState.Blocked, "permission", TeamHold.Results).Words);
        Assert.Equal((PaneState.Error, "Failed"), (Running(PaneState.Error, team: TeamHold.Results).State, Running(PaneState.Error, team: TeamHold.Results).Words));
    }

    [Fact]
    public void SeveralSessionsShowTheMostUrgent_InItsWords()
    {
        var together = SessionState.Together([Running(PaneState.Attention), SessionState.Of(SessionProcess.Failed, PaneState.Idle), Running(PaneState.Working)]);
        Assert.Equal((PaneState.Error, "Error", true), (together.State, together.Words, together.Running));
        Assert.Equal("Limit reached", SessionState.Together([Running(PaneState.Working), Running(PaneState.Idle, team: TeamHold.LimitReached)]).Words);
        Assert.Equal(StatusMark.NeedsYou, SessionState.Together([Running(PaneState.Idle), SessionState.Of(SessionProcess.Failed, PaneState.Idle)]).Mark);
    }

    [Fact]
    public void WhileNoneStandsOut_WhetherAnyRuns()
    {
        Assert.Equal("Ready", SessionState.Together([SessionState.Of(SessionProcess.Exited, PaneState.Idle), Running(PaneState.Idle)]).Words);
        Assert.Equal(StatusMark.Working, SessionState.Together([Running(PaneState.Idle), SessionState.Of(SessionProcess.Starting, PaneState.Idle)]).Mark);
        Assert.Equal("Exited", SessionState.Together([SessionState.Of(SessionProcess.NotRunning, PaneState.Idle), SessionState.Of(SessionProcess.Exited, PaneState.Idle)]).Words);
        Assert.Equal(("Not running", StatusMark.NotRunning), (SessionState.Together([]).Words, SessionState.Together([]).Mark));
    }
}
