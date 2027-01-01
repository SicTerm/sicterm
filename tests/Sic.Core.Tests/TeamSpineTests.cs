using Sic.Core.Agents;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamSpineTests
{
    [Fact]
    public void Of_NoTeamOrNoFollowers_IsNone()
    {
        Assert.Equal(SpineState.None, TeamSpine.Of(new SpineFacts()));                                   // S0
        Assert.Equal(SpineState.None, TeamSpine.Of(new SpineFacts(DirectOn: false, ActiveFollowers: 2))); // S1
        Assert.Equal(SpineState.None, TeamSpine.Of(new SpineFacts(DirectOn: true, ActiveFollowers: 0)));  // S2
    }

    [Fact]
    public void Of_DirectOnWithFollowers_IsLead() => Assert.Equal(SpineState.Lead, TeamSpine.Of(new SpineFacts(DirectOn: true, ActiveFollowers: 1)));

    [Theory]
    [InlineData(ChildState.Starting, ChildControl.Lead, SpineState.Follower)]  // F1
    [InlineData(ChildState.Working, ChildControl.Lead, SpineState.Follower)]
    [InlineData(ChildState.Idle, ChildControl.Lead, SpineState.Follower)]
    [InlineData(ChildState.Blocked, ChildControl.Lead, SpineState.Blocked)]    // F2
    [InlineData(ChildState.Blocked, ChildControl.User, SpineState.Blocked)]
    [InlineData(ChildState.Working, ChildControl.User, SpineState.TakenOver)]  // F3
    [InlineData(ChildState.Idle, ChildControl.User, SpineState.TakenOver)]
    [InlineData(ChildState.Exited, ChildControl.Lead, SpineState.Exited)]      // F5
    [InlineData(ChildState.Exited, ChildControl.User, SpineState.Exited)]
    public void Of_Follower_FollowsItsStateAndControl(ChildState state, ChildControl control, SpineState expected) =>
        Assert.Equal(expected, TeamSpine.Of(new SpineFacts(IsFollower: true, State: state, Control: control)));

    [Fact]
    public void Of_Orphan_IsOrphanedWhateverItsState()
    {
        Assert.Equal(SpineState.Orphaned, TeamSpine.Of(new SpineFacts(Orphaned: true)));                            // F4
        Assert.Equal(SpineState.Orphaned, TeamSpine.Of(new SpineFacts(Orphaned: true, State: ChildState.Blocked)));
    }

    [Theory]
    [InlineData(ChildState.Working, ChildControl.Lead, PipState.Working)]
    [InlineData(ChildState.Idle, ChildControl.Lead, PipState.Ready)]
    [InlineData(ChildState.Idle, ChildControl.User, PipState.TakenOver)]
    [InlineData(ChildState.Starting, ChildControl.Lead, PipState.Working)]
    [InlineData(ChildState.Working, ChildControl.User, PipState.TakenOver)]
    [InlineData(ChildState.Blocked, ChildControl.User, PipState.Blocked)]
    [InlineData(ChildState.Blocked, ChildControl.Lead, PipState.Blocked)]
    [InlineData(ChildState.Exited, ChildControl.User, PipState.Exited)]
    public void Pip_MapsStateAndControl(ChildState state, ChildControl control, PipState expected) => Assert.Equal(expected, TeamSpine.Pip(state, control));

    [Fact]
    public void Summarize_UpToFour_ShowsEveryPipInOrder()
    {
        var summary = TeamSpine.Summarize([PipState.Working, PipState.Blocked, PipState.Exited, PipState.TakenOver]);
        Assert.Equal([PipState.Working, PipState.Blocked, PipState.Exited, PipState.TakenOver], summary.Shown);
        Assert.Equal(0, summary.More);
        Assert.Equal("", summary.MoreText);
        Assert.Equal(4, summary.Total);
    }

    [Fact]
    public void Summarize_PastFour_ShowsTheFirstFourAndCountsTheRest()
    {
        var summary = TeamSpine.Summarize([PipState.Working, PipState.Working, PipState.Blocked, PipState.Working, PipState.Exited, PipState.Blocked]);
        Assert.Equal([PipState.Working, PipState.Working, PipState.Blocked, PipState.Working], summary.Shown);
        Assert.Equal(2, summary.More);
        Assert.Equal("+2", summary.MoreText);
        Assert.Equal(6, summary.Total);
    }

    [Fact]
    public void Summarize_Ready_IsCountedWithoutAPip_AndHidesNoOneWhoWaits()
    {
        var summary = TeamSpine.Summarize([PipState.Ready, PipState.Ready, PipState.Ready, PipState.Ready, PipState.Blocked, PipState.Working]);
        Assert.Equal([PipState.Blocked, PipState.Working], summary.Shown);
        Assert.Equal("", summary.MoreText);
        Assert.Equal((4, 6), (summary.Ready, summary.Total));
    }

    [Fact]
    public void Summarize_None_IsEmpty()
    {
        var summary = TeamSpine.Summarize([]);
        Assert.Empty(summary.Shown);
        Assert.Equal(0, summary.Total);
    }

    [Theory]
    [InlineData(ChildState.Idle, ChildControl.Lead, PipState.Failed)]
    [InlineData(ChildState.Idle, ChildControl.User, PipState.TakenOver)]
    [InlineData(ChildState.Starting, ChildControl.Lead, PipState.Working)]
    [InlineData(ChildState.Working, ChildControl.Lead, PipState.Working)]
    [InlineData(ChildState.Blocked, ChildControl.Lead, PipState.Blocked)]
    [InlineData(ChildState.Quota, ChildControl.Lead, PipState.Blocked)]
    [InlineData(ChildState.Exited, ChildControl.Lead, PipState.Exited)]
    public void Pip_Failed_IsOfOneAtRestAlone(ChildState state, ChildControl control, PipState expected) => Assert.Equal(expected, TeamSpine.Pip(state, control, failed: true));

    [Theory]
    [InlineData(PipState.Blocked, true)]
    [InlineData(PipState.Failed, true)]
    [InlineData(PipState.Working, false)]
    [InlineData(PipState.TakenOver, false)]
    [InlineData(PipState.Exited, false)]
    [InlineData(PipState.Ready, false)]
    public void Troubled_IsOneThatNeedsSomeone(PipState pip, bool expected) => Assert.Equal(expected, TeamSpine.Troubled(pip));

    [Fact]
    public void AFailedTurn_IsFailedInWordsAndPip_UntilTheNextTurn()
    {
        var now = DateTimeOffset.UtcNow;
        var turns = new ChildTurns(TurnSignal.StatusAndTranscript, () => now);
        turns.Begin();
        turns.Reported(ProgramState.Working);
        Assert.Equal(("Working", PipState.Working), Shown());
        Assert.True(turns.ErrorFired("server_error", now));
        Assert.Equal(("Failed", PipState.Failed), Shown());
        Assert.Equal("Failed", TeamSpine.Words(TeamSpine.Pip(turns)));
        // It takes a send again, so its state itself stays idle.
        Assert.Equal(ChildState.Idle, turns.State);
        turns.Begin();
        Assert.Equal(("Starting", PipState.Working), Shown());

        (string, PipState) Shown() => (TeamSpine.StateWords(turns, "Chris"), TeamSpine.Pip(turns));
    }

    [Fact]
    public void AFailedTurn_UnderTheUsersControl_IsTheUsers()
    {
        var now = DateTimeOffset.UtcNow;
        var turns = new ChildTurns(TurnSignal.StatusAndTranscript, () => now);
        turns.Begin();
        turns.Reported(ProgramState.Working);
        Assert.True(turns.ErrorFired("server_error", now));
        turns.TakeOver();
        Assert.Equal(("User control", PipState.TakenOver), (TeamSpine.StateWords(turns, null), TeamSpine.Pip(turns)));
        // The task it is on does not ask for its lead either, until it has it back.
        Assert.False(TeamSpine.Failed(turns));
        turns.HandBack();
        Assert.True(TeamSpine.Failed(turns));
        Assert.Equal(("Failed", PipState.Failed), (TeamSpine.StateWords(turns, null), TeamSpine.Pip(turns)));
    }

    [Fact]
    public void Summarize_Failed_HasAPip()
    {
        var summary = TeamSpine.Summarize([PipState.Ready, PipState.Failed]);
        Assert.Equal([PipState.Failed], summary.Shown);
        Assert.Equal(1, summary.Ready);
    }

    [Fact]
    public void LeadLabel_CountsFollowers() => Assert.Equal("Lead · 3", TeamSpine.LeadLabel(3));

    [Fact]
    public void Membership_KeepsCommsUntilTheLastPaneOfTheTeamCloses()
    {
        var teams = new TeamMembership();
        teams.AddMember("lead", "a");
        teams.AddMember("lead", "b");
        Assert.Equal("lead", teams.TeamOf("a"));
        Assert.Equal("lead", teams.TeamOf("lead"));
        Assert.Empty(teams.Close("lead"));            // the orphans still hold the team's lines
        Assert.True(teams.Retains("lead"));
        Assert.False(teams.LeadOpen("lead"));
        Assert.Equal("lead", teams.TeamOf("b"));
        Assert.Empty(teams.Close("a"));
        Assert.Equal(["b"], teams.OpenMembersOf("lead"));
        Assert.Equal(["a", "b"], teams.MembersOf("lead"));
        var closed = Assert.Single(teams.Close("b"));       // the last one: the lines may go
        Assert.Equal("lead", closed.LeadId);
        Assert.Equal(["a", "b"], closed.Members);
        Assert.False(teams.Retains("lead"));
        Assert.Null(teams.TeamOf("b"));
    }

    [Fact]
    public void Membership_ALeadThatIsBack_KeepsItsLinesAfterItsSubAgentsClose()
    {
        var teams = new TeamMembership();
        teams.AddMember("lead", "a");
        Assert.Empty(teams.Close("lead"));
        teams.AddMember("lead", "a");
        Assert.True(teams.LeadOpen("lead"));
        Assert.Empty(teams.Close("a"));
        Assert.True(teams.Retains("lead"));
    }

    [Fact]
    public void Membership_FollowersClosingFirst_LeadKeepsItsLines()
    {
        var teams = new TeamMembership();
        teams.AddMember("lead", "a");
        Assert.Empty(teams.Close("a"));
        Assert.True(teams.Retains("lead"));
        Assert.Equal("lead", Assert.Single(teams.Close("lead")).LeadId);
    }

    [Fact]
    public void Membership_RestoredWithoutItsLead_GoesWithItsLastSubAgent()
    {
        var teams = new TeamMembership();
        teams.Restore("lead", leadOpen: false, ["b", "a"]);
        Assert.True(teams.Retains("lead"));
        Assert.False(teams.LeadOpen("lead"));
        Assert.Equal(["b", "a"], teams.OpenMembersOf("lead"));
        Assert.Empty(teams.Close("b"));
        var closed = Assert.Single(teams.Close("a"));
        Assert.Equal("lead", closed.LeadId);
        Assert.Equal(["b", "a"], closed.Members);
        Assert.False(teams.Retains("lead"));
        // Nothing would ever close one that has nobody.
        teams.Restore("lead", leadOpen: false, []);
        Assert.Null(teams.TeamOf("lead"));
    }

    [Fact]
    public void Membership_RestoredWithItsLead_StaysUntilBothHaveClosed()
    {
        var teams = new TeamMembership();
        teams.Restore("lead", leadOpen: true, ["a"]);
        Assert.Empty(teams.Close("a"));
        Assert.True(teams.Retains("lead"));
        Assert.Single(teams.Close("lead"));
        teams.Restore("alone", leadOpen: true, []);
        Assert.Equal("alone", Assert.Single(teams.Close("alone")).LeadId);
    }

    [Fact]
    public void Membership_APaneOfNoTeam_IsItsOwnLead()
    {
        var teams = new TeamMembership();
        Assert.Null(teams.TeamOf("solo"));
        var solo = Assert.Single(teams.Close("solo"));
        Assert.Equal("solo", solo.LeadId);
        Assert.Empty(solo.Members);
    }
}
