using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Whether a sub-agent is its lead's again after a restart, and what its turns are then.</summary>
public sealed class TeamRejoinTests : IDisposable
{
    private const string Child = SavedTeamTests.Session, Lead = SavedTeamTests.LeadSession, Other = "21234567-89ab-4def-8123-456789abcdef", One = "m4n5pq", Two = "q2w3e4", Three = "r5t6y7";
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
    private readonly string _home = Directory.CreateTempSubdirectory("sic-rejoin-").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    public static TheoryData<string> Agents => [.. SavedTeam.Tools];

    // ---- which conversations ----

    private static SavedTeam Team(string lead = "claude", string child = "codex", HostTarget? host = null, params SavedTurn[] turns) =>
        SavedTeamTests.Record(new(child, child, child, [], host is null ? @"C:\h\" + child : "/home/me/." + child, Host: host), TeamProfiles.Defaults().First(item => item.Agent == child), host is null ? @"C:\work" : "/home/me/work") is var record
            ? record with
            {
                Lead = new(lead, Lead, @"C:\h\lead"), Child = record.Child with { SessionId = Child }, LastTurn = turns.Length == 0 ? 1 : turns[^1].Number,
                Turns = turns.Length == 0 ? [new(1, TurnStatus.Working, One, Now)] : turns
            } : null!;

    private static RejoinPane ChildPane(SavedTeam team, bool tells = true) => new(team.PaneId, team.Child, Running: true, tells, tells ? Child : null);
    private static RejoinPane LeadPane(SavedTeam team, bool tells = true) => new(team.LeadPaneId, team.Lead, Running: true, tells, tells ? Lead : null);
    private static readonly RejoinRead Read = new(Asked: true, ByHand: false, new(10, 1), []);

    private static void Is(RejoinVerdict verdict, string? reason, RejoinDecision decision)
    {
        Assert.Equal(verdict, decision.Verdict);
        if (reason is null) Assert.Null(decision.Reason); else Assert.Contains(reason, decision.Reason);
        if (verdict != RejoinVerdict.Join) Assert.False(decision.ByHand);
    }

    /// <summary>With a status line of the user's own there is none of SicTerm's: Claude Code's hooks say where the lead is from the first on, and what is typed there ends no join.</summary>
    [Fact]
    public void AClaudeLeadWithoutTheStatusLine_TellsByItsHooks()
    {
        var hooks = new LeadWaiters(Lead, _ => LeadRest.Ended, () => 100);
        (bool Tells, string? In) Of(bool statusLine) => (TeamRejoin.LeadTells("claude", statusLine, hooks), TeamRejoin.HookedIn(statusLine, hooks));
        Assert.Equal((false, null), Of(statusLine: false));
        hooks.Arrive(new(LeadHook.Resume, Lead, null, 1, 7));
        Assert.Equal((true, Lead), Of(statusLine: false));
        hooks.Arrive(new(LeadHook.Moved, Other, null, 2, 7));
        Assert.Equal((true, Other), Of(statusLine: false));
        // SicTerm's own says it as ever, and no other agent's lead has such hooks.
        Assert.Equal((true, null), Of(statusLine: true));
        Assert.True(TeamRejoin.LeadTells("codex", false, null));
        Assert.False(TeamRejoin.LeadTells("claude", false, null));
        Assert.False(TeamRejoin.LeadTells("grok", true, null));
    }

    /// <summary>A lead started again without SicTerm's tools has no carrier, and its pane may be linked to another conversation by then: nothing it did not start becomes that one's.</summary>
    [Fact]
    public void ASubAgentOfAnEarlierLaunch_IsNotGivenTheConversationOfALaterOne()
    {
        var link = new SavedConversation("claude", Other, @"C:\h\lead");
        Assert.Null(link.Told(null, null, ofLaunch: false).SessionId);
        Assert.Null(link.Told(new LeadWaiters(Other, _ => LeadRest.Ended), null, ofLaunch: false).SessionId);
        Assert.Equal(Lead, link.Told(null, Lead, ofLaunch: false).SessionId);
        // What this launch started is its own, by the link where nothing else tells.
        Assert.Equal(link, link.Told(null, null));
        var unowned = Team() with { Lead = link with { SessionId = null } };
        var turns = new ChildTurns(AgentAdapters.Of("codex").TurnSignal);
        Assert.Null(unowned.Now(link.Told(null, null, ofLaunch: false), unowned.Child, turns).Lead.SessionId);
    }

    [Fact]
    public void BothInTheirConversations_AreJoined_WhicheverWasResumedFirst()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team), LeadPane(team));
        Is(RejoinVerdict.Join, null, TeamRejoin.Decide(team, child, [lead], Read));
        Is(RejoinVerdict.Wait, "lead has not been resumed", TeamRejoin.Decide(team, child, [lead with { Running = false }], Read));
        Is(RejoinVerdict.Wait, "it has not been resumed", TeamRejoin.Decide(team, child with { Running = false }, [lead], Read));
        // Not said yet, which is not another.
        Is(RejoinVerdict.Wait, "its lead is in is not known", TeamRejoin.Decide(team, child, [lead with { Session = null }], Read));
        Is(RejoinVerdict.Wait, "it is in is not known", TeamRejoin.Decide(team, child with { Session = null }, [lead], Read));
        // Its transcript is asked last, and one that could not be read says nothing.
        Is(RejoinVerdict.Join, null, TeamRejoin.Conversations(team, child, [lead]));
        Is(RejoinVerdict.Wait, "could not be read", TeamRejoin.Decide(team, child, [lead], null));
        Is(RejoinVerdict.Not, "last request", TeamRejoin.Decide(team, child, [lead], Read with { Asked = false }));
    }

    [Fact]
    public void APanesIdAlone_ProvesNothing()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team), LeadPane(team));
        // Moved on in place, as by /clear.
        Is(RejoinVerdict.Not, "its lead is in another", TeamRejoin.Decide(team, child, [lead with { Session = Other }], Read));
        Is(RejoinVerdict.Not, "it is in another", TeamRejoin.Decide(team, child with { Session = Other }, [lead], Read));
        // The same id in another history folder, on another host or of another agent is another conversation.
        foreach (var other in new[] { team.Lead with { HistoryDirectory = @"C:\h\other" }, team.Lead with { Tool = "codex" }, new SavedConversation("claude", Lead, "/home/me/.claude", HostTarget.Wsl("Ubuntu")) })
            Is(RejoinVerdict.Not, "its lead is in another", TeamRejoin.Decide(team, child, [lead with { Conversation = other }], Read));
        Is(RejoinVerdict.Not, "it is in another", TeamRejoin.Decide(team, child with { Conversation = team.Child with { HistoryDirectory = @"C:\h\other" } }, [lead], Read));
        Is(RejoinVerdict.Not, "another pane's", TeamRejoin.Decide(team, child with { PaneId = new('c', 32) }, [lead], Read));
        // The conversation without its pane: the lead was closed, and opened again elsewhere.
        Is(RejoinVerdict.Not, "was closed", TeamRejoin.Decide(team, child, [lead with { PaneId = new('c', 32) }], Read));
        Is(RejoinVerdict.Not, "was closed", TeamRejoin.Decide(team, child, [], Read));
    }

    [Fact]
    public void AConversationThatWasNeverKnown_JoinsNothing()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team), LeadPane(team));
        Is(RejoinVerdict.Not, "was not known", TeamRejoin.Decide(team with { Lead = team.Lead with { SessionId = null } }, child, [lead], Read));
        // Link can still say which is the sub-agent's.
        Is(RejoinVerdict.Wait, "is not known", TeamRejoin.Decide(team with { Child = team.Child with { SessionId = null } }, child, [lead], Read));
        Is(RejoinVerdict.Not, "never given a request", TeamRejoin.Decide(team with { Turns = null, LastTurn = 0 }, child, [lead], Read));
        var damaged = JsonSerializer.Deserialize<SavedTeam>("{}", new JsonSerializerOptions { Converters = { new SavedTeam.Converter() } })!;
        Is(RejoinVerdict.Not, "cannot be read", TeamRejoin.Decide(damaged, child, [lead], Read));
    }

    [Fact]
    public void TwoPossibleLeads_AreNone()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team), LeadPane(team));
        var second = lead with { PaneId = new('c', 32) };
        Is(RejoinVerdict.Not, "another pane too", TeamRejoin.Decide(team, child, [lead, second], Read));
        // Resumed with it, and not heard from yet.
        Is(RejoinVerdict.Not, "another pane too", TeamRejoin.Decide(team, child, [second with { Session = null }, lead], Read));
        Is(RejoinVerdict.Join, null, TeamRejoin.Decide(team, child, [lead, second with { Session = Other }], Read));
        // One that does not run has it to resume.
        Is(RejoinVerdict.Not, "another pane too", TeamRejoin.Decide(team, child, [lead, second with { Running = false, Session = null }], Read));
        // The same look once they are joined.
        Assert.True(TeamRejoin.AlsoLeads(team.Lead, lead.PaneId, [child, lead, second with { Session = null }]));
        Assert.False(TeamRejoin.AlsoLeads(team.Lead, lead.PaneId, [child, lead, second with { Session = Other }]));
        // Two panes of one id: which of them a record means cannot be told.
        Is(RejoinVerdict.Not, "more than one pane", TeamRejoin.Decide(team, child, [lead, lead with { Conversation = team.Lead with { SessionId = Other }, Session = Other }], Read));
        Is(RejoinVerdict.Not, "same id", TeamRejoin.Decide(team, child, [lead, child with { Running = false }], Read));
    }

    [Fact]
    public void WhatWasResumed_AndWhatItSaysItIsIn_HaveToAgree()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team), LeadPane(team));
        // Resumed with nothing, or its link is a guess: its word alone is not taken, whichever of the two it is.
        Is(RejoinVerdict.Wait, "its lead is in is not known", TeamRejoin.Decide(team, child, [lead with { Conversation = team.Lead with { SessionId = null } }], Read));
        foreach (var tells in new[] { true, false })
            Is(RejoinVerdict.Wait, "it is in is not known", TeamRejoin.Decide(team, ChildPane(team, tells) with { Conversation = team.Child with { SessionId = null } }, [lead], Read));
        Is(RejoinVerdict.Wait, "it is in is not known", TeamRejoin.Decide(team, child with { Conversation = team.Child with { SessionId = Other } }, [lead], Read));
        // A helper of an earlier version is named as what it waits for.
        Is(RejoinVerdict.Wait, "earlier version", TeamRejoin.Decide(team, child, [lead], null, new OldHelperException(HostTarget.Wsl("Ubuntu"), new IOException("x")).Reason));
    }

    [Fact]
    public void ALeadThatDoesNotTell_IsTakenOnlyWhileNothingWasTypedInIt()
    {
        var team = Team("opencode");
        var (child, lead) = (ChildPane(team), LeadPane(team, tells: false));
        Is(RejoinVerdict.Join, null, TeamRejoin.Decide(team, child, [lead], Read));
        Is(RejoinVerdict.Not, "used since it was resumed", TeamRejoin.Decide(team, child, [lead with { Typed = true }], Read));
        // Resumed with another, or begun new.
        Is(RejoinVerdict.Not, "its lead is in another", TeamRejoin.Decide(team, child, [lead with { Conversation = team.Lead with { SessionId = null } }], Read));
        // One that tells is known wherever it was typed in.
        Is(RejoinVerdict.Join, null, TeamRejoin.Decide(team, child, [LeadPane(team) with { Typed = true }], Read));
    }

    [Fact]
    public void ASubAgentUsedMeanwhile_IsJoinedUnderTheUsersControl()
    {
        foreach (var host in new[] { null, HostTarget.Wsl("Ubuntu") })
        {
            var team = Team(host: host);
            var (child, lead) = (ChildPane(team), LeadPane(team));
            Assert.False(TeamRejoin.Decide(team, child, [lead], Read).ByHand);
            Assert.Equal(new(RejoinVerdict.Join, ByHand: true), TeamRejoin.Decide(team, child, [lead], Read with { ByHand = true }));
            // Typed, and not in the transcript yet.
            Assert.Equal(new(RejoinVerdict.Join, ByHand: true), TeamRejoin.Decide(team, child with { Typed = true }, [lead], Read));
        }
    }

    [Fact]
    public void ATeam_IsUndoneOnlyOnceEitherIsKnownToHaveMoved()
    {
        var team = Team();
        var lead = LeadPane(team);
        Assert.False(TeamRejoin.Moved(team.Lead, lead));
        Assert.False(TeamRejoin.Moved(team.Lead, lead with { Session = null, Typed = true }));
        Assert.True(TeamRejoin.Moved(team.Lead, lead with { Session = Other }));
        Assert.True(TeamRejoin.Moved(team.Lead, LeadPane(team, tells: false) with { Conversation = team.Lead with { SessionId = Other } }));
    }

    [Fact]
    public void AJoin_HoldsByTheSameEvidenceAsItWasMade()
    {
        var team = Team("opencode");
        var (child, lead) = (ChildPane(team, tells: false), LeadPane(team, tells: false));
        string? Ended(RejoinPane? leadPane, RejoinPane? childPane, params RejoinPane[] others) => TeamRejoin.Ended(team.Lead, team.Child, leadPane, childPane, [lead, child, .. others]);
        Assert.Null(Ended(lead, child));
        Assert.Null(Ended(null, null));
        // It does not say where it is, and was used: it may be in another conversation.
        Assert.Equal(TeamRejoin.LeadUsed, Ended(lead with { Typed = true }, child));
        // One that tells is known wherever it was typed in, and the sub-agent may be used by hand.
        Assert.Null(Ended(LeadPane(team) with { Typed = true }, child with { Typed = true }));
        Assert.Equal("its lead is in another conversation", Ended(lead with { Conversation = team.Lead with { SessionId = Other } }, child));
        Assert.Equal("it is in another conversation", Ended(lead, child with { Conversation = team.Child with { SessionId = Other } }));
        Assert.Equal(TeamRejoin.TwoLeads, Ended(lead, child, lead with { PaneId = new('c', 32) }));
        Assert.Equal(TeamRejoin.TwoOfIt, Ended(lead, child, child with { PaneId = new('c', 32) }));
    }

    [Fact]
    public void ASubAgentWhoseConversationRunsInAnotherPaneToo_IsNotJoined()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team), LeadPane(team));
        var second = child with { PaneId = new('c', 32) };
        Is(RejoinVerdict.Not, "open in another pane too", TeamRejoin.Decide(team, child, [lead, second], Read));
        Is(RejoinVerdict.Not, "open in another pane too", TeamRejoin.Decide(team, child, [lead, second with { Tells = false, Session = null }], Read));
        Is(RejoinVerdict.Not, "open in another pane too", TeamRejoin.Decide(team, child, [lead, second with { Conversation = team.Child with { SessionId = Other } }], Read));
        // One that does not run does nothing with it, and is refused as it is started. Another conversation is no matter.
        Is(RejoinVerdict.Join, null, TeamRejoin.Decide(team, child, [lead, second with { Running = false, Tells = false, Session = null }], Read));
        Is(RejoinVerdict.Join, null, TeamRejoin.Decide(team, child, [lead, second with { Session = Other }], Read));
        Is(RejoinVerdict.Join, null, TeamRejoin.Decide(team, child, [lead, second with { Conversation = team.Child with { HistoryDirectory = @"C:\h\other" } }], Read));
    }

    [Fact]
    public void ALineOfTheUsersInASubAgent_LeavesItUnjoined_UntilItIsKnownWhereItIs()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team) with { Typed = true }, LeadPane(team));
        Is(RejoinVerdict.Wait, "it is in is not known", TeamRejoin.Decide(team, child with { Session = null }, [lead], Read));
        Is(RejoinVerdict.Not, "it is in another", TeamRejoin.Decide(team, child with { Session = Other }, [lead], Read));
        Assert.Equal(new(RejoinVerdict.Join, ByHand: true), TeamRejoin.Decide(team, child, [lead], Read));
    }

    [Fact]
    public void ALeadThatSaysNothing_IsWaitedFor_AndAfterALineUntilItsNextTurn()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team), LeadPane(team) with { Session = null });
        Is(RejoinVerdict.Wait, "is not known yet", TeamRejoin.Decide(team, child, [lead], Read));
        Is(RejoinVerdict.Wait, "only after the lead's next turn", TeamRejoin.Decide(team, child, [lead with { Typed = true }], Read));
    }

    [Fact]
    public void ALeadLinkedToAnotherConversation_IsNotTakenAtAnOldWord()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team), LeadPane(team));
        // The pane went on, and its agent last spoke before that.
        var on = lead with { Conversation = team.Lead with { SessionId = Other } };
        Is(RejoinVerdict.Wait, "is not known yet", TeamRejoin.Decide(team, child, [on], Read));
        Is(RejoinVerdict.Not, "its lead is in another", TeamRejoin.Decide(team, child, [on with { Session = Other }], Read));
    }

    [Fact]
    public void ALeadWithoutSicTermsTools_IsWaitedFor_AndSaysNothingOfWhatWasTyped()
    {
        var team = Team();
        var (child, lead) = (ChildPane(team), LeadPane(team));
        Is(RejoinVerdict.Wait, "without SicTerm's tools", TeamRejoin.Decide(team, child, [lead with { Leads = false }], Read));
        Is(RejoinVerdict.Wait, "without SicTerm's tools", TeamRejoin.Decide(team, child, [LeadPane(team, tells: false) with { Leads = false, Typed = true }], Read));
        // In another conversation it is no matter what it was started with.
        Is(RejoinVerdict.Not, "its lead is in another", TeamRejoin.Decide(team, child, [lead with { Leads = false, Session = Other }], Read));
    }

    // ---- what it failed on ----

    [Fact]
    public async Task ARestoredTurn_IsNotAtTheUsageLimit_ByTheRecordOfIt_AndTheNextOneIsByItsOwn()
    {
        foreach (var (words, held) in new[] { ((string?)null, false), ("As far as it came.", false), (null, true), ("As far as it came.", true) })
        {
            var story = new Story("codex", Path.Combine(_home, words is null ? "none" : "words", held ? "held" : "open"));
            void Fails(string? last) => story.Line(new { timestamp = "2026-12-23T09:30:00.000Z", type = "event_msg", payload = new { type = "task_complete", last_agent_message = last, error = new { message = "x", codex_error_info = "usage_limit_exceeded" } } });
            var asked = story.Asks(1, One);
            Fails(words);
            var team = Team(turns: [held ? asked with { Status = TurnStatus.Interrupted, Interrupted = SavedTurn.TakenOver } : asked]) with { Control = held ? ChildControl.User : ChildControl.Lead };
            var read = TranscriptTail.Rejoin("codex", story.Source, team.Turns!)!;
            Assert.Equal((true, false, (string?)null, true), (read.Asked, read.ByHand, read.Turns[0].Reply, read.Turns[0].Ended));
            var turns = ChildTurns.Restore(TurnSignal.StatusAndTranscript, team, read, byHand: false);
            var reads = new LocalChildReads("codex", story.Source);
            Task<string?> Look() => TurnFailure.TakeAsync(reads, turns, turns.Current!, turns.EndGeneration);
            Assert.Null(await Look());
            if (held) turns.HandBack();
            Assert.Null(await Look());
            Assert.Equal((TurnStatus.Interrupted, WaitAnswer.NoReply, ChildState.Idle), (turns.Current!.Status, turns.Current.EndedBy, turns.State));

            var next = story.Asks(2, Two);
            turns.Begin(new(Two, next.Baseline, next.Stamp));
            Assert.Null(await Look());
            Fails(words);
            Assert.NotNull(await Look());
            Assert.Equal((TurnStatus.Quota, TurnStatus.Interrupted), (turns.Current!.Status, turns.Turns[0].Status));
        }
    }

    // ---- closed and opened again ----

    /// <summary>The pane its conversation is opened in from Sessions.</summary>
    private static SavedPane Opened(SavedTeam team, string id = "dddddddddddddddddddddddddddddddd") =>
        new(id, team.Child.Tool, "Its conversation", team.WorkingDirectory + (team.Child.Host is null ? @"\part" : "/part"), team.Child.HistoryDirectory, team.Child.SessionId, Host: team.Child.Host);

    [Fact]
    public void ASubAgentWhosePaneWasClosed_HasItsRecordInTheNextOne_AndIsJoinedByTheSameProof()
    {
        foreach (var host in new[] { null, HostTarget.Wsl("Ubuntu") })
        {
            var team = Team(host: host, turns: [new(1, TurnStatus.Done, One, Now)]) with { Worktree = new(host is null ? @"C:\work" : "/home/me/work", "sicterm/builder"), Control = ChildControl.User };
            var closed = new ClosedSubAgents();
            var rules = new SavedRules("v1", team.Child.SessionId);
            closed.Keep(team, rules: rules);
            var pane = Opened(team);
            var again = closed.Reopened(pane, "codex", id => id == team.LeadPaneId ? LeadPane(team) : null)!;
            // Everything of it but the pane is as it was: its limits, its folder, its worktree, whose it is and what it was asked.
            Assert.Equal(team with { PaneId = pane.Id, FormerPaneId = team.PaneId }, again.Team);
            Assert.Equal(pane with { WorkingDirectory = team.WorkingDirectory, Team = again.Team, Rules = rules }, again);
            Assert.Null(SavedTeam.ProblemOf(again, SavedTeamTests.Open(again)));
            Is(RejoinVerdict.Join, null, TeamRejoin.Decide(again.Team!, ChildPane(again.Team!), [LeadPane(team)], Read));
            Is(RejoinVerdict.Not, "last request", TeamRejoin.Decide(again.Team!, ChildPane(again.Team!), [LeadPane(team)], Read with { Asked = false }));
            Assert.Equal(ChildControl.User, ChildTurns.Restore(TurnSignal.StatusAndTranscript, again.Team!, Read, byHand: false).Control);
            // It is that pane's now, and no second one's.
            Assert.Null(closed.Reopened(Opened(team, new('e', 32)), "codex", _ => LeadPane(team)));
        }
    }

    [Fact]
    public void OneReopenedTwiceBeforeItIsJoined_StillNamesThePaneItsTasksDo_AndKeepsWhatItWasGiven()
    {
        var team = Team();
        var rules = new SavedRules("v1", team.Child.SessionId);
        RejoinPane? Lead(string id) => id == team.LeadPaneId ? LeadPane(team) : null;
        var closed = new ClosedSubAgents();
        closed.Closed(Opened(team, team.PaneId) with { Team = team, Rules = rules }, Lead, Now);
        var second = closed.Reopened(Opened(team), "codex", Lead)!;
        closed.Closed(second, Lead, Now);
        var third = closed.Reopened(Opened(team, new('e', 32)), "codex", Lead)!;
        Assert.Equal((team.PaneId, rules), (third.Team!.FormerPaneId, third.Rules));
        // It is on disk with the record, so a restart before the join loses nothing.
        Assert.Equal(team.PaneId, System.Text.Json.JsonSerializer.Deserialize<SavedPane>(System.Text.Json.JsonSerializer.Serialize(third))!.Team!.FormerPaneId);
        // Back in the pane the tasks name, there is nothing to move.
        closed.Closed(third, Lead, Now);
        Assert.Null(closed.Reopened(Opened(team, team.PaneId), "codex", Lead)!.Team!.FormerPaneId);
    }

    [Fact]
    public void WhileItsLeadIsGoneOrElsewhere_ItsConversationIsAnOrdinaryOne()
    {
        var team = Team();
        var closed = new ClosedSubAgents();
        closed.Keep(team);
        SavedPane? With(RejoinPane? lead) => closed.Reopened(Opened(team), "codex", id => id == team.LeadPaneId ? lead : null);
        Assert.Null(With(null));
        Assert.Null(With(LeadPane(team) with { Session = Other }));
        Assert.Null(With(LeadPane(team, tells: false) with { Conversation = team.Lead with { SessionId = Other } }));
        Assert.Null(With(LeadPane(team, tells: false) with { Conversation = team.Lead with { HistoryDirectory = @"C:\h\else" } }));
        // It is found once the lead is back, whether its agent runs or has yet to be resumed. Where the lead is not known to be elsewhere, the limits stay.
        Assert.NotNull(With(LeadPane(team, tells: false) with { Running = false }));
        closed.Keep(team);
        Assert.NotNull(With(LeadPane(team) with { Session = null }));
        closed.Keep(team);
        Assert.NotNull(With(LeadPane(team, tells: false) with { Conversation = team.Lead with { SessionId = null } }));
        var guessed = team with { Lead = team.Lead with { SessionId = null } };
        closed.Keep(guessed);
        Assert.NotNull(With(LeadPane(team)));
    }

    [Fact]
    public void AReplyReadJustAsItsSubAgentWasClosed_IsNotToldAgainOnceThatIsBack()
    {
        var team = Team(turns: [new(1, TurnStatus.Done, One, Now, EndedAt: Now), new(2, TurnStatus.Done, Two, Now, EndedAt: Now)]);
        IEnumerable<string> Pending(params string[] read)
        {
            var closed = new ClosedSubAgents();
            closed.Keep(team);
            foreach (var marker in read) closed.Read(marker);
            return ChildTurns.Restore(TurnSignal.StatusAndTranscript, closed.Reopened(Opened(team), "codex", _ => LeadPane(team))!.Team!, Read, byHand: false).PendingTurns.Select(turn => turn.Turn.Id);
        }
        Assert.Equal(["turn_1", "turn_2"], Pending());
        Assert.Equal(["turn_1"], Pending(Two));
        Assert.Equal(["turn_1", "turn_2"], Pending(Three));
    }

    [Fact]
    public void TheRecordsOfClosedSubAgents_GoWithTheirLeadsPane()
    {
        var (team, other) = (Team(), Team() with { LeadPaneId = new('c', 32), Nonce = Three, Child = Team().Child with { SessionId = Other } });
        var closed = new ClosedSubAgents();
        closed.Keep(team, rules: new("v1"));
        closed.Keep(other, rules: new("v2"));
        closed.LeadClosed(team.LeadPaneId);
        // What it was given of the instructions goes with the record.
        Assert.Equal(1, closed.RulesKept);
        // Another pane of that id, a pinned tab opened again, is not the lead that was open.
        Assert.Null(closed.Reopened(Opened(team), "codex", _ => LeadPane(team)));
        Assert.Equal("v2", closed.Reopened(Opened(other), "codex", _ => LeadPane(other))?.Rules?.Version);
    }

    [Fact]
    public void OnlyThatVeryConversation_HasTheRecord_AndTheLastOfIt()
    {
        var team = Team();
        var closed = new ClosedSubAgents();
        closed.Keep(team);
        closed.Keep(team with { LastTurn = 7 });
        SavedPane? Of(SavedPane pane, string tool = "codex") => closed.Reopened(pane, tool, _ => LeadPane(team));
        var pane = Opened(team);
        Assert.Null(Of(pane with { SessionId = Other }));
        Assert.Null(Of(pane with { SessionId = null }));
        Assert.Null(Of(pane with { HistoryDirectory = @"C:\h\else" }));
        Assert.Null(Of(pane with { Host = HostTarget.Wsl("Ubuntu"), HistoryDirectory = "/home/me/.codex" }));
        Assert.Null(Of(pane, "claude"));
        // A pane that has a record keeps its own.
        Assert.Null(Of(pane with { Team = team }));
        Assert.Equal(7, Of(pane)!.Team!.LastTurn);
        Assert.Null(Of(pane));
        // One whose conversation was never known is nobody's: not of a pane that has none either.
        closed.Keep(team with { Child = team.Child with { SessionId = null } });
        Assert.Null(Of(pane with { SessionId = null }));
    }

    /// <summary>A sub-agent closed before its conversation was known, and the pane <paramref name="team"/>'s conversation is opened in from Sessions.</summary>
    private static (SavedTeam Unknown, SavedPane Pane) ClosedEarly(SavedTeam team) => (team with { Child = team.Child with { SessionId = null } }, Opened(team));

    private static Task Finds(ClosedSubAgents closed, SavedPane pane, SavedTeam team, Beginning begins, params SavedPane[] open) =>
        closed.FindAsync(pane, team.Child.Tool, _ => LeadPane(team), () => Task.FromResult(begins), () => open);

    private static async Task Refuses(string why, ClosedSubAgents closed, SavedPane pane, SavedTeam team, Beginning begins, params SavedPane[] open)
    {
        var refusal = await Assert.ThrowsAsync<TeamRefusal>(() => Finds(closed, pane, team, begins, open));
        Assert.Contains(why, refusal.Message);
        Assert.DoesNotContain("you", refusal.Message);
    }

    /// <summary>Another sub-agent of the same lead, in the same folder and with wider limits, whose pane was linked by hand to <paramref name="team"/>'s conversation.</summary>
    private static SavedTeam LinkedByHand(SavedTeam team) => team with { PaneId = new('c', 32), Nonce = Three, Role = "Fixer", Start = team.Start with { ProfileName = "Wider" }, Turns = null };

    [Fact]
    public async Task OneClosedBeforeItsConversationWasKnown_IsFoundByItsFirstRequest_WithItsLimits()
    {
        foreach (var tool in new[] { "codex", "agy" })
        foreach (var host in new[] { null, HostTarget.Wsl("Ubuntu") })
        {
            var team = Team(child: tool, host: host);
            var (unknown, pane) = ClosedEarly(team);
            var closed = new ClosedSubAgents();
            closed.Keep(unknown);
            // One whose history cannot be read is not started, and found once it can be.
            await Refuses("history could not be read. Nothing was started.", closed, pane, team, new(Read: false));
            await Finds(closed, pane, team, new(Read: true, unknown.Nonce));
            var again = closed.Reopened(pane, tool, _ => LeadPane(team))!;
            Assert.Equal((unknown.Start, Child), (again.Team!.Start, again.Team.Child.SessionId));
        }
    }

    [Fact]
    public async Task AConversationThatIsNoClosedSubAgents_IsStartedAsAnOrdinaryOne()
    {
        var team = Team();
        var (unknown, pane) = ClosedEarly(team);
        var closed = new ClosedSubAgents();
        closed.Keep(unknown);
        Task Unasked(SavedPane opened, string tool, RejoinPane? lead) => closed.FindAsync(opened, tool, _ => lead, () => throw new InvalidOperationException("a look that was not called for"), () => []);
        // Another agent's, host's or history's; a lead that is gone or elsewhere; a pane with no conversation.
        await Unasked(pane, "claude", LeadPane(team));
        await Unasked(pane with { HistoryDirectory = @"C:\h\else" }, "codex", LeadPane(team));
        await Unasked(pane with { Host = HostTarget.Wsl("Ubuntu"), HistoryDirectory = "/home/me/.codex" }, "codex", LeadPane(team));
        await Unasked(pane with { SessionId = null }, "codex", LeadPane(team));
        await Unasked(pane, "codex", null);
        await Unasked(pane, "codex", LeadPane(team) with { Session = Other });
        // It begins with no lead's request, or with one to a sub-agent nobody has a record of.
        foreach (var marker in new[] { null, "zzzzzz" })
        {
            await Finds(closed, pane, team, new(Read: true, marker, Now, team.WorkingDirectory));
            Assert.Null(closed.Reopened(pane, "codex", _ => LeadPane(team)));
        }
        // One whose session SicTerm names was in none before it was known.
        closed.Keep(Team(child: "claude") is var named ? named with { Child = named.Child with { SessionId = null } } : null!);
        await Unasked(Opened(Team(child: "claude")), "claude", LeadPane(team));
    }

    [Fact]
    public async Task OfTwoLinkedToOneConversation_TheOneItsFirstRequestNames_HasIt_WhicheverClosedFirst()
    {
        var team = Team();
        var other = LinkedByHand(team);
        foreach (var itsOwnFirst in new[] { true, false })
        foreach (var its in new[] { team, ClosedEarly(team).Unknown })
        {
            var closed = new ClosedSubAgents();
            // As their panes close one after the other, both open with that conversation until then.
            foreach (var record in itsOwnFirst ? new[] { its, other } : [other, its])
                closed.Closed(Opened(team, record.PaneId) with { Team = record }, id => id == team.LeadPaneId ? LeadPane(team) : id == its.PaneId || id == other.PaneId ? ChildPane(team) with { PaneId = id } : null, Now);
            // The other's own pane does not get it either.
            await Refuses("Fixer was not resumed: its conversation is that of another sub-agent.", closed, Opened(team, other.PaneId) with { Team = other }, team, new(Read: true, team.Nonce));
            await Finds(closed, Opened(team), team, new(Read: true, team.Nonce));
            Assert.Equal(team.Start, closed.Reopened(Opened(team), "codex", _ => LeadPane(team))!.Team!.Start);
            Assert.Null(closed.Reopened(Opened(team), "codex", _ => LeadPane(team)));
        }
        // Where it names neither, both had it by hand alone.
        var both = new ClosedSubAgents();
        both.Keep(team);
        both.Keep(other);
        await Refuses("more than one was linked to it. Nothing was started.", both, Opened(team), team, new(Read: true));
        // Its pane is open, and not verified yet.
        var alone = new ClosedSubAgents();
        alone.Keep(other);
        await Refuses("is that of a sub-agent whose pane is open", alone, Opened(team), team, new(Read: true, team.Nonce), Opened(team, team.PaneId) with { SessionId = null, Team = ClosedEarly(team).Unknown });
    }

    [Fact]
    public async Task ASubAgentLinkedByHandToAnotherConversation_StillHasItsOwn_ByItsMarker()
    {
        var team = Team();
        // Linked to one of the user's own.
        var astray = team with { Child = team.Child with { SessionId = Other } };
        var closed = new ClosedSubAgents();
        closed.Keep(astray);
        await Finds(closed, Opened(team), team, new(Read: true, team.Nonce));
        Assert.Equal((team.Start, Child), closed.Reopened(Opened(team), "codex", _ => LeadPane(team)) is { Team: { } again } ? (again.Start, again.Child.SessionId) : default);
        // While its pane is open, that one is not started beside it.
        await Refuses("whose pane is open", closed, Opened(team), team, new(Read: true, team.Nonce), Opened(team, team.PaneId) with { SessionId = Other, Team = astray });
        // Linked to another sub-agent's: that one gets its own, and this one's is there to find after it.
        var other = LinkedByHand(team);
        closed.Keep(team);
        closed.Keep(other);
        await Finds(closed, Opened(team), team, new(Read: true, team.Nonce));
        Assert.Equal(team.Start, closed.Reopened(Opened(team), "codex", _ => LeadPane(team))!.Team!.Start);
        var its = Opened(team) with { SessionId = Other };
        await Finds(closed, its, team, new(Read: true, other.Nonce));
        Assert.Equal((other.Start, Other), closed.Reopened(its, "codex", _ => LeadPane(team)) is { Team: { } found } ? (found.Start, found.Child.SessionId) : default);
        // Any other conversation is an ordinary one meanwhile.
        closed.Keep(astray);
        await Finds(closed, Opened(team), team, new(Read: true));
        Assert.Null(closed.Reopened(Opened(team), "codex", _ => LeadPane(team)));
    }

    [Fact]
    public async Task AConversationThatBeginsWithARequestToAnother_IsNotStartedByALinkByHand_WhereThatOneIsGone()
    {
        var team = Team();
        var other = LinkedByHand(team);
        var pane = Opened(team, other.PaneId) with { Team = other };
        var closed = new ClosedSubAgents();
        // Its own pane, with no other record left: as after a restart.
        await Refuses("Fixer was not resumed: its conversation is that of another sub-agent.", closed, pane, team, new(Read: true, team.Nonce));
        await Finds(closed, pane, team, new(Read: true, other.Nonce));
        await Finds(closed, pane, team, new(Read: true));
        await Finds(closed, pane, team, new(Read: false));
        // Closed, and its conversation opened from Sessions.
        closed.Keep(other);
        await Refuses("it begins with a request to another. Nothing was started.", closed, Opened(team), team, new(Read: true, team.Nonce));
        // Once its record is gone too, it is an ordinary one.
        closed.LeadClosed(other.LeadPaneId);
        await Finds(closed, Opened(team), team, new(Read: true, team.Nonce));
        Assert.Null(closed.Reopened(Opened(team), "codex", _ => LeadPane(team)));
    }

    [Fact]
    public void Link_IsRefusedForAnotherSubAgentsConversation_AndMadeForAnyOther()
    {
        var team = Team();
        var other = LinkedByHand(team) with { Child = team.Child with { SessionId = null } };
        var (sub, ordinary) = (Opened(team, other.PaneId) with { Team = other }, Opened(team, new('e', 32)));
        var closed = new ClosedSubAgents();
        string? Links(SavedPane pane, Beginning begins, params SavedPane[] open) => closed.LinkRefusal(pane, "codex", _ => LeadPane(team), begins, open);
        const string another = "The session was not linked: it is another sub-agent's.";
        // Its own and any ordinary one.
        foreach (var pane in new[] { sub, ordinary }) Assert.Null(Links(pane, new(Read: true), Opened(team, team.PaneId) with { SessionId = Other, Team = team with { Child = team.Child with { SessionId = Other } } }));
        Assert.Null(Links(sub, new(Read: true, other.Nonce)));
        foreach (var pane in new[] { sub, ordinary })
        {
            // Open and known; open and not verified yet, by its request alone.
            Assert.Equal(another, Links(pane, new(Read: true), Opened(team, team.PaneId) with { Team = team }));
            Assert.Equal(another, Links(pane, new(Read: true, team.Nonce), Opened(team, team.PaneId) with { SessionId = null, Team = ClosedEarly(team).Unknown }));
        }
        // Not read: a sub-agent's pane is not linked, an ordinary one is.
        Assert.Contains("could not be read", Links(sub, new(Read: false)));
        Assert.Null(Links(ordinary, new(Read: false)));
        // Closed, whether or not its request is in it.
        closed.Keep(team);
        foreach (var pane in new[] { sub, ordinary }) Assert.Equal(another, Links(pane, new(Read: true)));
        Assert.Null(Links(Opened(team) with { Team = team }, new(Read: true)));
    }

    [Fact]
    public async Task ASessionBegunAgain_IsNotOpenedAsAnOrdinaryOne_LinkedToNothingOrByHandToAnother()
    {
        foreach (var host in new[] { null, HostTarget.Wsl("Ubuntu") })
        foreach (var byHand in new[] { false, true })
        {
            var team = Team(host: host);
            var (unknown, pane) = ClosedEarly(team);
            unknown = unknown with { Again = new(Now) };
            if (byHand) unknown = unknown.Naming(Other);
            var until = Now.AddHours(1);
            const string why = "this one was begun in its folder meanwhile. Nothing was started.";
            Beginning Begun(DateTimeOffset? at, string? folder = null) => new(Read: true, At: at, Folder: folder ?? team.WorkingDirectory);
            var closed = new ClosedSubAgents();
            // Its pane is open still.
            var open = pane with { Id = unknown.PaneId, SessionId = unknown.Child.SessionId, Team = unknown };
            await Refuses(why, closed, pane, team, Begun(Now.AddMinutes(5)), open);
            // Another one was guessed for it, which may be wrong.
            await Refuses(why, closed, pane, team, Begun(Now.AddMinutes(5)), open with { SessionId = Other });
            closed.Closed(open, _ => LeadPane(team), until);
            // The one it was linked to by hand is its own, as far as is known.
            if (byHand)
            {
                await Finds(closed, pane with { SessionId = Other }, team, Begun(Now));
                Assert.Equal(team.Start, closed.Reopened(pane with { SessionId = Other }, "codex", _ => LeadPane(team))!.Team!.Start);
                closed.Closed(open, _ => LeadPane(team), until);
            }
            foreach (var at in new DateTimeOffset?[] { Now, until, null }) await Refuses(why, closed, pane, team, Begun(at));
            await Refuses(why, closed, pane, team, new(Read: true, At: Now));
            // Nor by another sub-agent's pane, which would have it with its own limits.
            await Refuses(why, closed, Opened(team, new('c', 32)) with { Team = LinkedByHand(team) }, team, Begun(Now));
            // An ordinary conversation of the same folder: begun before or after, a lead's, or another sub-agent's; and one of another folder.
            await Finds(closed, pane, team, Begun(Now.AddMinutes(-1)));
            await Finds(closed, pane, team, Begun(until.AddSeconds(4)));
            await Finds(closed, pane, team, Begun(Now) with { OfALead = true });
            await Finds(closed, pane, team, Begun(Now) with { Marker = "zzzzzz" });
            await Finds(closed, pane, team, Begun(Now, host is null ? @"C:\other" : "/home/me/other"));
            Assert.Null(closed.Reopened(pane, "codex", _ => LeadPane(team)));
            // It ends with its record.
            closed.LeadClosed(team.LeadPaneId);
            await Finds(closed, pane, team, Begun(Now));
        }
    }

    [Fact]
    public async Task OneLinkedByAGuessAsItClosed_KeepsThatConversation_AndAnyOtherThatMayBeIts()
    {
        var team = Team();
        var (unknown, pane) = ClosedEarly(team);
        var closed = new ClosedSubAgents();
        closed.Closed(pane with { Id = unknown.PaneId, Team = unknown with { Again = new(Now) } }, _ => LeadPane(team), Now.AddHours(1));
        await Refuses("by the folder and the time alone. Nothing was started.", closed, pane, team, new(Read: true, At: Now));
        // The guess was another's, begun first, and this is its own.
        var second = pane with { SessionId = Other };
        await Refuses("this one was begun in its folder meanwhile. Nothing was started.", closed, second, team, new(Read: true, At: Now.AddMinutes(5), Folder: team.WorkingDirectory));
        // A lead's, another sub-agent's, and one begun after it had ended.
        await Finds(closed, second, team, new(Read: true, At: Now, Folder: team.WorkingDirectory, OfALead: true));
        await Finds(closed, second, team, new(Read: true, "zzzzzz", Now, team.WorkingDirectory));
        await Finds(closed, second, team, new(Read: true, At: Now.AddHours(2), Folder: team.WorkingDirectory));
        Assert.Null(closed.Reopened(second, "codex", _ => LeadPane(team)));
        // One that did not begin again has its first request in it: the guess alone may be its own.
        var first = new ClosedSubAgents();
        first.Keep(unknown, linked: Child);
        await Finds(first, second, team, new(Read: true, At: Now, Folder: team.WorkingDirectory));
        // Why it was not read is said, where that is known.
        await Refuses("its helper is older. Nothing was started.", first, pane, team, new(Read: false) { Unread = "its helper is older" });
    }

    [Fact]
    public void ATurnOpenAsThePaneClosed_WasInterrupted_WhateverIsFoundOfIt()
    {
        SavedTurn[] open =
        [
            new(3, TurnStatus.Working, Three, Now), new(3, TurnStatus.Blocked, Three, Now), new(3, TurnStatus.Exited, Three, Now),
            new(3, TurnStatus.Interrupted, Three, Now, Interrupted: SavedTurn.TakenOver), new(3, TurnStatus.Working, Three, Now, Takeover: TurnTakeover.Assisted)
        ];
        foreach (var last in open)
        {
            var team = Team(turns: [new(1, TurnStatus.Done, One, Now), new(2, TurnStatus.Error, Two, Now, Error: "server_error"), last]) with { Control = ChildControl.User };
            var closed = new ClosedSubAgents();
            closed.Keep(team);
            var again = closed.Reopened(Opened(team), "codex", _ => LeadPane(team))!;
            Assert.Null(SavedTeam.ProblemOf(again, SavedTeamTests.Open(again)));
            var turns = ChildTurns.Restore(TurnSignal.StatusAndTranscript, again.Team!, Read with { Turns = [new(1, "Ready."), new(3, "Late.", Ended: true)] }, byHand: false);
            Assert.Equal([(TurnStatus.Done, "Ready."), (TurnStatus.Error, null), (TurnStatus.Interrupted, null)], turns.Turns.Select(turn => (turn.Status, turn.Reply)));
            Assert.Equal(WaitAnswer.SessionEnded, turns.Current!.EndedBy);
            // Handing it back does not open it again.
            turns.HandBack();
            Assert.Equal((TurnStatus.Interrupted, WaitAnswer.SessionEnded), (turns.Current!.Status, turns.Current.EndedBy));
            Assert.Equal("Builder was joined to its lead again. Its reply to turn_1 is ready. turn_2 ended without a reply. turn_3 was interrupted when its process ended.",
                TeamRejoin.JoinedWords("Builder", turns, directOn: true));
        }
        var over = Team(turns: [new(1, TurnStatus.Done, One, Now), new(2, TurnStatus.Interrupted, Two, Now, Interrupted: WaitAnswer.NoReply)]);
        Assert.Same(over, over.Ended());
    }

    [Fact]
    public void AReplyThatIsNotFoundAgain_IsSaidToBeThat()
    {
        var turns = ChildTurns.Restore(TurnSignal.StatusAndTranscript, Team(turns: [new(1, TurnStatus.Done, One, Now), new(2, TurnStatus.Error, Two, Now, Error: "server_error")]), Read with { Turns = [new(1)] }, byHand: false);
        Assert.Equal(WaitAnswer.ReplyUnavailable, turns.Turns[0].EndedBy);
        Assert.Equal("Builder was joined to its lead again. Its reply to turn_1 was not found again. turn_2 ended without a reply.", TeamRejoin.JoinedWords("Builder", turns, directOn: true));
        // The pane may only have been closed and opened again.
        Assert.DoesNotContain("restart", TeamProtocol.WaitJson(turns.Answer("turn_1"), ChildControl.Lead).ToJsonString());
    }

    [Fact]
    public async Task AWaitThatDoesNotCollect_LeavesTheAnswerToBeAskedFor()
    {
        var turns = ChildTurns.Restore(TurnSignal.StatusAndTranscript, Team(turns: [new(1, TurnStatus.Done, One, Now)]), Read with { Turns = [new(1, "Ready.")] }, byHand: false);
        Assert.Equal("Ready.", (await turns.WaitAsync("turn_1", TimeSpan.FromSeconds(5), CancellationToken.None, collect: false)).Reply);
        Assert.Equal([ChildPending.Restored], turns.AllPending());
        Assert.Equal("Ready.", (await turns.WaitAsync("turn_1", TimeSpan.FromSeconds(5))).Reply);
        Assert.Empty(turns.AllPending());
    }

    // ---- in words ----

    [Fact]
    public void WhyItIsNotJoined_IsSaidInTheSameWordsEverywhere()
    {
        var team = Team();
        var reason = TeamRejoin.Decide(team, ChildPane(team), [LeadPane(team) with { Running = false }], Read).Reason!;
        Assert.Equal("Not joined to its lead: its lead has not been resumed. It keeps the limits it was started with.", TeamRejoin.Tip(reason));
        var refusal = TeamRejoin.Refusal("Builder", reason);
        Assert.Equal(("not_joined", "Builder is not joined to its lead: its lead has not been resumed."), (refusal.Reason, refusal.Message));
        // To a lead in another conversation it is what it is of any sub-agent the one before started, in the refusal and in ls.
        refusal = TeamRejoin.Refusal("Builder", TeamRejoin.LeadElsewhere);
        var other = TeamPolicy.Observe(true, new("lead", "opencode", IsChild: false, DirectOn: true), new("child", "lead", ChildState.Idle, ChildControl.Lead) { Elsewhere = true });
        Assert.Equal((TeamRefusal.OtherConversation, other.Reason), (refusal.Reason, TeamRefusal.OtherConversation));
        Assert.Equal(refusal.Message + " Here it can only be closed.", other.Message);
        Assert.Equal(TeamWake.StartedElsewhere, TeamRejoin.InList(TeamRejoin.LeadElsewhere) + "; here it can only be closed");
        Assert.Equal(reason, TeamRejoin.InList(reason));
        Assert.Equal("Builder was not joined: its lead is in another conversation.", TeamRejoin.NotJoinedWords("Builder", "its lead is in another conversation", was: false));
        Assert.Equal("The sub-agent is no longer joined to its lead: its lead is in another conversation.", TeamRejoin.NotJoinedWords(" ", "its lead is in another conversation", was: true));
    }

    [Fact]
    public void TeamComms_SaysOnceWhatIsLeft_AndTellsNothingOldAgain()
    {
        SavedTurn[] saved =
        [
            new(1, TurnStatus.Done, One, Now, Collected: true), new(2, TurnStatus.Done, Two, Now), new(3, TurnStatus.Error, Three, Now, Error: "server_error"), new(4, TurnStatus.Working, "u8i9p2", Now)
        ];
        var read = Read with { Turns = [new(1, "Old."), new(2, "Ready.")] };
        var turns = ChildTurns.Restore(TurnSignal.StatusAndTranscript, Team(turns: saved), read, byHand: false);
        Assert.Equal("Builder was joined to its lead again. Its reply to turn_2 is ready. turn_3 ended without a reply. turn_4 was interrupted when SicTerm closed. Direct is off.", TeamRejoin.JoinedWords("Builder", turns, directOn: false));
        Assert.EndsWith("SicTerm closed.", TeamRejoin.JoinedWords("Builder", turns, directOn: true));
        var comms = new TeamCommsLog(() => Now);
        comms.Rejoined("child", turns);
        Assert.Empty(comms.Observe("lead", "child", "Builder", turns));
        // What happens from here on is news.
        turns.TakeOver();
        Assert.Equal(CommsKind.TakenOver, Assert.Single(comms.Observe("lead", "child", "Builder", turns)).Kind);

        var byHand = ChildTurns.Restore(TurnSignal.StatusAndTranscript, Team(turns: saved), read, byHand: true);
        Assert.Equal("Builder was joined to its lead again, under the user's control. Direct is off.", TeamRejoin.JoinedWords("Builder", byHand, directOn: false));
        comms.Rejoined("child", byHand);
        Assert.Empty(comms.Observe("lead", "child", "Builder", byHand));
        Assert.NotNull(comms.ObserveExit("lead", "child", "Builder"));
    }

    // ---- what the transcripts say ----

    private const string OpenCodeSession = "ses_0123456789abABCDEFGHIJKLMN";

    /// <summary>One conversation as each agent writes it.</summary>
    private sealed class Story
    {
        private readonly string _tool, _file, _session;
        private readonly List<GrokFixtureTurn> _grok = [];
        private readonly GrokSessionFixture? _fixture;
        private int _rows, _seconds;

        internal TranscriptSource Source { get; }

        internal Story(string tool, string home)
        {
            _tool = tool;
            _session = tool == "opencode" ? OpenCodeSession : Child;
            var day = Path.Combine(home, "sessions", "2026", "12", "23");
            _file = tool switch
            {
                "claude" => Path.Combine(home, "projects", "C--work", Child + ".jsonl"), "codex" => Path.Combine(day, "rollout-2026-12-23T09-00-00-" + Child + ".jsonl"),
                "agy" => TranscriptTail.AgyTranscript(home, Child), "opencode" => Path.Combine(home, "opencode.db"), _ => ""
            };
            if (tool == "grok") _file = (_fixture = GrokSessionFixture.Create(home, Child, [])).Database;
            else Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            if (tool == "codex") Line(new { timestamp = At(), type = "session_meta", payload = new { id = Child } });
            if (tool == "opencode") Sql("CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,data TEXT NOT NULL);");
            Source = new(_file, tool is "opencode" or "grok" ? _session : null);
        }

        private string At() => Now.AddSeconds(++_seconds).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        internal void Line(object record) => File.AppendAllText(_file, JsonSerializer.Serialize(record) + "\n");

        private void Sql(string sql, string? data = null)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _file, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            if (data is not null) command.Parameters.AddWithValue("$data", data);
            command.ExecuteNonQuery();
        }

        private void Row(string type, object data) { _rows++; Sql($"INSERT INTO session_message VALUES('m{_rows}','{_session}','{type}',{_rows},{1797450940000 + _rows},0,$data);", JsonSerializer.Serialize(data)); }

        /// <summary>The lead's request that carries <paramref name="marker"/>.</summary>
        internal SavedTurn Asks(int number, string marker)
        {
            var turn = new SavedTurn(number, TurnStatus.Working, marker, Now, TranscriptTail.Position(_tool, Source) ?? 0, TranscriptTail.Stamp(_tool, Source));
            Types("[From Claude Code (lead) #" + marker + "] Review part " + number + ".");
            return turn;
        }

        internal void Types(string text)
        {
            switch (_tool)
            {
                case "claude": Line(new { type = "user", timestamp = At(), message = new { role = "user", content = text } }); break;
                case "codex":
                    Line(new { timestamp = At(), type = "event_msg", payload = new { type = "task_started" } });
                    Line(new { timestamp = At(), type = "event_msg", payload = new { type = "user_message", message = text } });
                    break;
                case "agy": Line(new { source = "USER_EXPLICIT", type = "USER_INPUT", created_at = At(), content = "<USER_REQUEST>\n" + text + "\n</USER_REQUEST>" }); break;
                case "opencode": Row("user", new { text }); break;
                default: _grok.Add(new(text, null, State: 1)); _fixture!.Publish(_grok); break;
            }
        }

        /// <summary>The agent's words; without <paramref name="ends"/>, as they stand while its turn is not over by its own record.</summary>
        internal void Says(string text, bool ends = true)
        {
            switch (_tool)
            {
                case "claude":
                    Line(new { type = "assistant", timestamp = At(), message = new { id = "m" + ++_rows, model = "m", role = "assistant", stop_reason = "end_turn", content = new[] { new { type = "text", text } } } });
                    if (ends) Hooked();
                    break;
                case "codex": Line(new { timestamp = At(), type = "event_msg", payload = ends ? (object)new { type = "task_complete", last_agent_message = text } : new { type = "agent_message", message = text } }); break;
                case "agy": Line(new { source = "MODEL", type = "PLANNER_RESPONSE", created_at = At(), model = "m", content = text, tool_calls = ends ? [] : new[] { new { name = "read_file" } } }); break;
                case "opencode": Row("assistant", new { model = new { id = "m" }, content = new[] { new { type = "text", text } }, finish = ends ? "stop" : null }); break;
                default: _grok[^1] = _grok[^1] with { Reply = text, State = ends ? GrokTurn.Done : 1 }; _fixture!.Publish(_grok); break;
            }
        }

        /// <summary>A message of the user's with a picture and not a word.</summary>
        internal void Attaches()
        {
            switch (_tool)
            {
                case "codex": Line(new { timestamp = At(), type = "event_msg", payload = new { type = "item_completed", item = new { type = "UserMessage", id = "u", content = new[] { new { type = "local_image", path = "x.png" } } } } }); break;
                case "agy": Line(new { source = "USER_EXPLICIT", type = "USER_INPUT", created_at = At() }); break;
                case "opencode": Row("user", new { text = "", files = new[] { new { name = "x.png" } } }); break;
            }
        }

        internal void Raw(string text) => File.AppendAllText(_file, text);
        /// <summary>As the file is found some time after it was last written to.</summary>
        internal void Settles() => File.SetLastWriteTimeUtc(_file, DateTime.UtcNow - TranscriptTail.CutOffAfter - TimeSpan.FromSeconds(1));

        internal void Hooked(string subtype = "stop_hook_summary") => Line(new { type = "system", subtype, timestamp = At(), preventedContinuation = false });

        internal SavedPosition Here => new(TranscriptTail.Position(_tool, Source)!.Value, TranscriptTail.Stamp(_tool, Source));
        /// <summary>Where the reply to <paramref name="turn"/> ends, as the read that confirmed it live found.</summary>
        internal SavedTurn Answered(SavedTurn turn) => turn with
        {
            Status = TurnStatus.Done, EndedAt = Now,
            ReplyEnd = TranscriptTail.MarkedReply(_tool, Source, new(turn.Marker, turn.Baseline, turn.Stamp))!.End is { } end ? new(end.Position!.Value, end.Stamp) : null
        };

        internal RejoinRead? Read(params SavedTurn[] turns) => TranscriptTail.Rejoin(_tool, Source, turns);
        internal TurnRecord After(SavedTurn turn, params SavedTurn[] later) => turn.Restored(Read([turn, .. later])!.Turns.FirstOrDefault(item => item.Number == turn.Number), "transcript", Now);
    }

    [Theory, MemberData(nameof(Agents))]
    public void ATurnThatWasOpen_IsDoneOnlyByItsOwnEnd(string tool)
    {
        var story = new Story(tool, _home);
        var asked = story.Asks(1, One);
        Assert.Equal((TurnStatus.Interrupted, WaitAnswer.SicTermRestarted), (story.After(asked).Status, story.After(asked).EndedBy));
        // Words, and no word of the end.
        story.Says("Half of it.", ends: false);
        Assert.Equal((TurnStatus.Interrupted, WaitAnswer.SicTermRestarted, null), story.After(asked) is var half ? (half.Status, half.EndedBy, half.Reply) : default);
        story.Says("All of it.");
        var done = story.After(asked);
        Assert.Equal((TurnStatus.Done, "All of it.", "transcript"), (done.Status, done.Reply, done.EndedBy));
        Assert.Equal(new(One, asked.Baseline, asked.Stamp), done.Expect);
        // Where it ends is known from then on, and the same place is found again.
        var again = SavedTurn.Of(done, collected: false)!;
        Assert.NotNull(again.ReplyEnd);
        Assert.Equal("All of it.", story.After(again).Reply);
        // With a prompt open, or its process ended first, what came of it was no longer its lead's: interrupted, whatever is there.
        foreach (var status in new[] { TurnStatus.Blocked, TurnStatus.Exited })
            Assert.Equal((TurnStatus.Interrupted, null, null), story.After(asked with { Status = status }) is var left ? (left.Status, left.Reply, left.ReplyEnd) : default);
        Assert.Equal((TurnStatus.Done, TurnTakeover.Assisted), story.After(asked with { Status = TurnStatus.Interrupted, Interrupted = SavedTurn.TakenOver }) is var held ? (held.Status, held.Takeover) : default);
    }

    [Theory, MemberData(nameof(Agents))]
    public void ALaterRequest_ProvesNothingOfAnEarlierTurn(string tool)
    {
        var story = new Story(tool, _home);
        var asked = story.Asks(1, One);
        story.Says("Half of it.", ends: false);
        story.Types("Something of the user's.");
        story.Says("Another answer.");
        var turn = story.After(asked);
        Assert.Equal((TurnStatus.Interrupted, WaitAnswer.SicTermRestarted, null), (turn.Status, turn.EndedBy, turn.Reply));
        Assert.True(story.Read(asked)!.ByHand);
    }

    [Theory, MemberData(nameof(Agents))]
    public void ASavedReply_IsFoundAgainWhereItEnded_OrIsUnavailable(string tool)
    {
        var story = new Story(tool, _home);
        story.Types("Before any lead.");
        story.Says("Something old.");
        var first = story.Asks(2, One);
        story.Says("The first answer.");
        first = story.Answered(first);
        Assert.NotNull(first.ReplyEnd);
        var second = story.Asks(3, Two);
        story.Says("The second answer.");
        second = story.Answered(second);
        Assert.Equal(["The first answer.", "The second answer."], story.Read(first, second)!.Turns.Select(turn => turn.Reply));
        Assert.False(story.Read(first, second)!.ByHand);
        // Without its place, by its own end; but not where the user's messages came between, since which reply it was is not known then.
        Assert.Equal("The first answer.", story.After(first with { ReplyEnd = null }, second).Reply);
        foreach (var lost in new[] { first with { ReplyEnd = null, Takeover = TurnTakeover.Redirected }, first with { Marker = Three }, first with { ReplyEnd = first.ReplyEnd! with { At = second.ReplyEnd!.At + 1 } } })
        {
            var turn = story.After(lost, second);
            Assert.Equal((TurnStatus.Interrupted, WaitAnswer.ReplyUnavailable, null, null), (turn.Status, turn.EndedBy, turn.Reply, turn.Takeover));
        }
    }

    [Theory, MemberData(nameof(Agents))]
    public void ARedirectedReply_IsTheOneItEndedWith(string tool)
    {
        var story = new Story(tool, _home);
        var asked = story.Asks(1, One);
        story.Says("The first answer.");
        story.Types("Look at the lexer too.");
        story.Says("Both reviewed.");
        var done = asked with { Status = TurnStatus.Done, EndedAt = Now, Takeover = TurnTakeover.Redirected, ReplyEnd = story.Answered(asked).ReplyEnd, ReplyMark = SavedTurn.MarkOf(One, "Both reviewed.") };
        // Claude Code's own note after the words is no part of them.
        var ends = tool == "claude" ? new SavedPosition(File.ReadAllText(story.Source.Path).LastIndexOf("{\"type\":\"system\"", StringComparison.Ordinal), done.ReplyEnd!.Stamp) : story.Here;
        done = done with { ReplyEnd = ends };
        var turn = story.After(done);
        Assert.Equal((TurnStatus.Done, "Both reviewed.", TurnTakeover.Redirected), (turn.Status, turn.Reply, turn.Takeover));
        // What the user wrote then was handed back with it.
        Assert.False(story.Read(done)!.ByHand);
        story.Types("And the parser.");
        Assert.True(story.Read(done)!.ByHand);
        Assert.Equal("Both reviewed.", story.After(done).Reply);
        // Not known again by what was saved of it, it may be anybody's; and then nothing shows that what the user wrote was handed back.
        foreach (var other in new[] { done with { ReplyMark = null }, done with { ReplyMark = SavedTurn.MarkOf(One, "Another.") } })
            Assert.Equal((TurnStatus.Interrupted, WaitAnswer.ReplyUnavailable, null), story.After(other) is var lost ? (lost.Status, lost.EndedBy, lost.Reply) : default);
    }

    [Theory, MemberData(nameof(Agents))]
    public void AReplyBeyondAnotherRequest_IsNotTheEarlierOnes(string tool)
    {
        var story = new Story(tool, _home);
        var asked = story.Asks(1, One);
        story.Says("The first answer.");
        story.Types("Something of the user's.");
        story.Says("Another answer.");
        // Its place fits, as in a file written anew where the first one was; whose it is does not.
        var ends = tool == "claude" ? new SavedPosition(File.ReadAllText(story.Source.Path).LastIndexOf("{\"type\":\"system\"", StringComparison.Ordinal), story.Here.Stamp) : story.Here;
        var turn = story.After(asked with { Status = TurnStatus.Done, EndedAt = Now, ReplyEnd = ends });
        Assert.Equal((TurnStatus.Interrupted, WaitAnswer.ReplyUnavailable, null), (turn.Status, turn.EndedBy, turn.Reply));
        // Nor does it cover what was written by hand before it.
        Assert.True(story.Read(asked with { Status = TurnStatus.Done, EndedAt = Now, ReplyEnd = ends })!.ByHand);
    }

    [Theory, MemberData(nameof(Agents))]
    public void TheLeadsLineSentAgain_IsByHand(string tool)
    {
        var story = new Story(tool, _home);
        var asked = story.Asks(1, One);
        story.Says("The first answer.");
        Assert.False(story.Read(asked)!.ByHand);
        story.Types("[From Claude Code (lead) #" + One + "] Review part 1, and the lexer.");
        Assert.True(story.Read(asked)!.ByHand);
    }

    [Theory, MemberData(nameof(Agents))]
    public void AMessageOfAnAttachmentAlone_IsByHand(string tool)
    {
        // Grok's and Claude Code's have words for it.
        if (tool is "grok" or "claude") return;
        var story = new Story(tool, _home);
        var asked = story.Asks(1, One);
        story.Says("The first answer.");
        story.Attaches();
        Assert.True(story.Read(asked)!.ByHand);
        story.Says("A picture.");
        Assert.Equal("The first answer.", story.After(asked).Reply);
    }

    // ---- a transcript as it is really written ----

    /// <summary>What Claude Code 2 writes as SicTerm has it exit and resumes it: the command's three records, or its own note of one, and its bookkeeping.</summary>
    private static void QuitsAndResumes(Story story, bool asNote)
    {
        if (asNote) story.Line(new { type = "system", subtype = "local_command", timestamp = Now, content = "<command-name>/exit</command-name>\n<command-message>exit</command-message>" });
        else
        {
            story.Line(new { type = "user", isMeta = true, timestamp = Now, message = new { role = "user", content = "<local-command-caveat>Caveat: the messages below were generated by the user while running local commands.</local-command-caveat>" } });
            story.Line(new { type = "user", timestamp = Now, message = new { role = "user", content = "<command-name>/exit</command-name>\n            <command-message>exit</command-message>\n            <command-args></command-args>" } });
            story.Line(new { type = "user", timestamp = Now, message = new { role = "user", content = "<local-command-stdout>Bye!</local-command-stdout>" } });
        }
        story.Line(new { type = "last-prompt", lastPrompt = "[From Claude Code (lead) #" + One + "] Review part 1.", sessionId = Child });
        story.Line(new { type = "mode", mode = "normal", sessionId = Child });
        story.Line(new { type = "permission-mode", permissionMode = "default", sessionId = Child });
        story.Line(new { type = "file-history-snapshot", messageId = "x", snapshot = new { } });
        story.Line(new { type = "system", subtype = "bridge_status", timestamp = Now, content = "x" });
        story.Line(new { type = "system", subtype = "away_summary", timestamp = Now, content = "The review is done." });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClaudeCodesOrdinaryRestart_IsNothingByHand(bool asNote)
    {
        var story = new Story("claude", _home);
        var asked = story.Asks(1, One);
        story.Says("The first answer.");
        story.Hooked("turn_duration");
        var done = story.Answered(asked);
        for (var restarts = 0; restarts < 2; restarts++)
        {
            QuitsAndResumes(story, asNote);
            foreach (var turn in new[] { asked, done })
                Assert.Equal((false, "The first answer."), (story.Read(turn)!.ByHand, story.After(turn).Reply));
        }
        // What the agent writes by itself as it goes on after a cut is not the user's either.
        story.Line(new { type = "user", isMeta = true, timestamp = Now, message = new { role = "user", content = "Continue from where you left off." } });
        story.Line(new { type = "assistant", timestamp = Now, message = new { id = "s", model = "<synthetic>", role = "assistant", stop_reason = "stop_sequence", content = new[] { new { type = "text", text = "No response requested." } } } });
        story.Line(new { type = "user", timestamp = Now, origin = new { kind = "task-notification" }, message = new { role = "user", content = "<task-notification>build finished</task-notification>" } });
        Assert.False(story.Read(done)!.ByHand);
        Assert.Equal("The first answer.", story.After(done).Reply);
    }

    public static TheoryData<string> CommandsByHand =>
    [
        """{"type":"user","message":{"role":"user","content":"<command-name>/model</command-name>\n<command-message>model</command-message>\n<command-args>opus</command-args>"}}""",
        """{"type":"user","message":{"role":"user","content":"<command-message>review</command-message>\n<command-name>/review</command-name>"}}""",
        """{"type":"system","subtype":"local_command","content":"<command-name>/context</command-name>\n<command-message>context</command-message>"}""",
        """{"type":"user","message":{"role":"user","content":"<bash-input>git status</bash-input>"}}""",
        """{"type":"user","message":{"role":"user","content":"<command-name>/exit-plan</command-name>\n<command-message>exit-plan</command-message>"}}"""
    ];

    [Theory, MemberData(nameof(CommandsByHand))]
    public void ACommandOrASkill_IsByHand(string line)
    {
        var story = new Story("claude", _home);
        var asked = story.Asks(1, One);
        story.Says("The first answer.");
        QuitsAndResumes(story, asNote: false);
        Assert.False(story.Read(asked)!.ByHand);
        story.Raw(line + "\n");
        Assert.True(story.Read(asked)!.ByHand);
        Assert.Equal("The first answer.", story.After(asked).Reply);
    }

    [Theory, MemberData(nameof(CommandsByHand))]
    public void WhatFollowsACommand_IsNotTheReplyToTheRequestBeforeIt(string line)
    {
        foreach (var words in new[] { null, "Half of it." })
        {
            var story = new Story("claude", Path.Combine(_home, words is null ? "none" : "half"));
            var asked = story.Asks(1, One);
            if (words is not null) story.Says(words, ends: false);
            story.Raw(line + "\n");
            story.Says("What the command came to.");
            var turn = story.After(asked);
            Assert.Equal((TurnStatus.Interrupted, WaitAnswer.SicTermRestarted, null), (turn.Status, turn.EndedBy, turn.Reply));
            Assert.True(story.Read(asked)!.ByHand);
            // Nor where it was saved as the reply, unless it was the user's to redirect.
            var ends = new SavedPosition(File.ReadAllText(story.Source.Path).LastIndexOf("{\"type\":\"system\"", StringComparison.Ordinal), story.Here.Stamp);
            var saved = asked with { Status = TurnStatus.Done, EndedAt = Now, ReplyEnd = ends };
            Assert.Equal((TurnStatus.Interrupted, WaitAnswer.ReplyUnavailable, null), story.After(saved) is var lost ? (lost.Status, lost.EndedBy, lost.Reply) : default);
            var redirected = saved with { Takeover = TurnTakeover.Redirected, ReplyMark = SavedTurn.MarkOf(One, "What the command came to.") };
            Assert.Equal((TurnStatus.Done, "What the command came to."), story.After(redirected) is var theirs ? (theirs.Status, theirs.Reply) : default);
        }
    }

    [Fact]
    public void ASavedReplyBeyondATaskSetForThatTime_IsNotTheRequests()
    {
        var story = new Story("claude", _home);
        var asked = story.Asks(1, One);
        story.Line(new { type = "system", subtype = "scheduled_task_fire", timestamp = Now });
        story.Says("The task's words.");
        var ends = new SavedPosition(File.ReadAllText(story.Source.Path).LastIndexOf("{\"type\":\"system\"", StringComparison.Ordinal), story.Here.Stamp);
        Assert.Equal(WaitAnswer.ReplyUnavailable, story.After(asked with { Status = TurnStatus.Done, EndedAt = Now, ReplyEnd = ends }).EndedBy);
    }

    [Fact]
    public void AnEndThatIsNotTheTurnsOwn_ProvesNothing()
    {
        TurnRecord After(params object[] records)
        {
            var story = new Story("claude", Path.Combine(_home, Guid.NewGuid().ToString("N")));
            var asked = story.Asks(1, One);
            story.Says("Half of it.", ends: false);
            foreach (var record in records) story.Line(record);
            return story.After(asked);
        }
        object Note(string subtype, bool prevented = false) => new { type = "system", subtype, timestamp = Now, preventedContinuation = prevented };
        var over = Note("stop_hook_summary");
        Assert.Equal("Half of it.", After(over).Reply);
        // A hook stopped it there.
        Assert.Equal(TurnStatus.Interrupted, After(Note("stop_hook_summary", prevented: true)).Status);
        // The end of a compaction, of a task set for that time, or of a request that failed.
        foreach (var other in new[] { "compact_boundary", "microcompact_boundary", "scheduled_task_fire" })
        {
            Assert.Equal(TurnStatus.Interrupted, After(Note(other), over).Status);
            Assert.Equal("Half of it.", After(over, Note(other), over).Reply);
        }
        // A long turn is compacted in the middle and goes on: what is said and ended after that is its own. What follows a task set for that time is the task's.
        object summary = new { type = "user", isCompactSummary = true, timestamp = Now, message = new { role = "user", content = "This session is being continued." } };
        object words = new { type = "assistant", timestamp = Now, message = new { id = "w", model = "m", role = "assistant", stop_reason = "end_turn", content = new[] { new { type = "text", text = "All of it." } } } };
        Assert.Equal("All of it.", After(Note("compact_boundary"), summary, words, over).Reply);
        Assert.Equal(TurnStatus.Interrupted, After(Note("compact_boundary"), summary, over).Status);
        Assert.Equal(TurnStatus.Interrupted, After(Note("scheduled_task_fire"), words, over).Status);
        Assert.Equal(TurnStatus.Interrupted, After(new { type = "assistant", timestamp = Now, isApiErrorMessage = true, message = new { id = "e", model = "<synthetic>", role = "assistant", content = new[] { new { type = "text", text = "API Error" } } } }, over).Status);
    }

    // ---- damaged ----

    public static TheoryData<string> Files => ["claude", "codex", "agy"];

    [Theory, MemberData(nameof(Files))]
    public void ALineCutOffByAHardEnd_LeavesItsTurnInterrupted_AndTheLeadInControl(string tool)
    {
        var story = new Story(tool, _home);
        var first = story.Asks(1, One);
        story.Says("The first answer.");
        first = story.Answered(first);
        var second = story.Asks(2, Two);
        story.Raw(tool switch { "claude" => "{\"type\":\"assistant\",\"message\":{\"role\":\"assis", "codex" => "{\"timestamp\":\"2026-12-23T09:00:30Z\",\"type\":\"event_msg\",\"payl", _ => "{\"source\":\"MODEL\",\"type\":\"PLANNER_RES" });
        // It may still be on its way to being written.
        Assert.Null(story.Read(first, second));
        story.Settles();
        for (var resumed = 0; resumed < 2; resumed++)
        {
            var read = story.Read(first, second)!;
            Assert.Equal((true, false, new ChildStand(story.Here.At, story.Here.Stamp)), (read.Asked, read.ByHand, read.Stands));
            Assert.Equal("The first answer.", story.After(first, second).Reply);
            Assert.Equal((TurnStatus.Interrupted, WaitAnswer.SicTermRestarted, null), story.After(second) is var cut ? (cut.Status, cut.EndedBy, cut.Reply) : default);
            // Resumed, the agent writes on behind it, on the same line and then on new ones: no end there is the turn's.
            story.Says("Something later.");
        }
        Assert.Equal(TurnStatus.Interrupted, story.After(second).Status);
        story.Types("Something of the user's.");
        Assert.True(story.Read(first, second)!.ByHand);
    }

    [Theory, MemberData(nameof(Files))]
    public void ADamagedLineThatMayBeTheUsers_LeavesItToThem(string tool)
    {
        var cut = tool switch
        {
            "claude" => "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"And th", "codex" => "{\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"And th",
            _ => "{\"source\":\"USER_EXPLICIT\",\"type\":\"USER_INPUT\",\"content\":\"<USER_REQUEST>And th"
        };
        var story = new Story(tool, _home);
        var asked = story.Asks(1, One);
        story.Says("The first answer.");
        asked = story.Answered(asked);
        var unsent = new SavedTurn(2, TurnStatus.Working, Two, Now, story.Here.At, story.Here.Stamp);
        story.Raw(cut);
        story.Settles();
        Assert.True(story.Read(asked)!.ByHand);
        Assert.Equal("The first answer.", story.After(asked).Reply);
        // It may be the lead's last request as well, which it takes to be joined: that is not known.
        Assert.Null(story.Read(asked, unsent));
    }

    [Fact]
    public void ACutResultOfATool_IsNotTheUsers()
    {
        var story = new Story("claude", _home);
        var asked = story.Asks(1, One);
        story.Raw("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"tool_use_id\":\"t\",\"type\":\"tool_result\",\"content\":\"half");
        story.Settles();
        Assert.False(story.Read(asked)!.ByHand);
        Assert.Equal(TurnStatus.Interrupted, story.After(asked).Status);
    }

    [Fact]
    public void AReadThatIsOfNoMoreUse_Ends()
    {
        var story = new Story("codex", _home);
        var asked = story.Asks(1, One);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => TranscriptTail.Rejoin("codex", story.Source, [asked], stop: stop.Token));
    }

    [Theory, MemberData(nameof(Agents))]
    public void ATranscriptWithoutTheLastRequest_SaysNothingElse(string tool)
    {
        var story = new Story(tool, _home);
        var asked = story.Asks(1, One);
        story.Says("The first answer.");
        var unsent = new SavedTurn(2, TurnStatus.Working, Two, Now, story.Here.At, story.Here.Stamp);
        var read = story.Read(story.Answered(asked), unsent)!;
        Assert.False(read.Asked);
        Assert.Empty(read.Turns);
        // Quoted by the user, the marker is no request.
        story.Types("What was #" + Two + " about?");
        Assert.False(story.Read(unsent)!.Asked);
        Assert.Null(TranscriptTail.Rejoin(tool, tool == "grok" ? new(Path.Combine(_home, "none", "session.sqlite"), Child) : story.Source with { Path = Path.Combine(_home, "none") }, [asked]));
    }

    [Fact]
    public void AReplacedTranscript_IsReadFromItsStart()
    {
        var story = new Story("codex", _home);
        story.Types("Some words before it, so that the place of the request is further on.");
        story.Says("Yes.");
        var asked = story.Asks(1, One);
        story.Says("The first answer.");
        var done = story.Answered(asked);
        // The same words in a new file: no place of the old one says anything, and the turn's own end still does.
        var replaced = done with { Stamp = done.Stamp - 1, Baseline = done.ReplyEnd!.At, ReplyEnd = done.ReplyEnd with { At = done.ReplyEnd.At + 1, Stamp = done.Stamp - 1 } };
        Assert.Equal("The first answer.", story.After(replaced).Reply);
        Assert.Equal(WaitAnswer.ReplyUnavailable, story.After(replaced with { Takeover = TurnTakeover.Redirected }).EndedBy);
    }

    [Fact]
    public void ClaudeCodesTurn_IsOverOnceItsStopHooksRan_AndNotIfOneHadItGoOn()
    {
        var story = new Story("claude", _home);
        var asked = story.Asks(1, One);
        story.Says("Done.", ends: false);
        Assert.Equal(TurnStatus.Interrupted, story.After(asked).Status);
        // A Stop hook sends it on: its feedback is no request, and the note that follows is no end.
        story.Line(new { type = "user", isMeta = true, timestamp = Now, message = new { role = "user", content = "Stop hook feedback: run the tests." } });
        story.Hooked();
        Assert.Equal(TurnStatus.Interrupted, story.After(asked).Status);
        story.Says("Tests pass.", ends: false);
        Assert.Equal(TurnStatus.Interrupted, story.After(asked).Status);
        story.Hooked("turn_duration");
        Assert.Equal("Tests pass.", story.After(asked).Reply);
        Assert.False(story.Read(asked)!.ByHand);
        // A tool's call after the note: it went on.
        story.Line(new { type = "assistant", timestamp = Now, message = new { id = "t", model = "m", role = "assistant", stop_reason = "tool_use", content = new[] { new { type = "tool_use", id = "x", name = "Read", input = new { } } } } });
        Assert.Equal(TurnStatus.Interrupted, story.After(asked).Status);
    }

    [Fact]
    public void AMessageQueuedInClaudeCode_IsTheUsers_AndANoticeIsNot()
    {
        void Queue(Story story, string content) => story.Line(new { type = "queue-operation", operation = "enqueue", timestamp = Now, content });
        var story = new Story("claude", _home);
        // A line typed as the agent works is queued first, and the prompt itself comes after it.
        Queue(story, "[From Claude Code (lead) #" + One + "] Review part 1.");
        var asked = story.Asks(1, One);
        Queue(story, "<task-notification>build finished</task-notification>");
        story.Line(new { type = "user", timestamp = Now, message = new { role = "user", content = "<task-notification>build finished</task-notification>" } });
        Assert.False(story.Read(asked)!.ByHand);
        Queue(story, "And the lexer.");
        Assert.True(story.Read(asked)!.ByHand);
    }

    [Fact]
    public void ACodexTurnCutOff_OrEndedWithoutWords_IsNoReply()
    {
        var story = new Story("codex", _home);
        var asked = story.Asks(1, One);
        story.Line(new { timestamp = Now, type = "event_msg", payload = new { type = "turn_aborted" } });
        Assert.Equal(WaitAnswer.SicTermRestarted, story.After(asked).EndedBy);
        var next = story.Asks(2, Two);
        story.Line(new { timestamp = Now, type = "event_msg", payload = new { type = "task_complete" } });
        Assert.Equal((TurnStatus.Interrupted, WaitAnswer.NoReply), story.After(next) is var turn ? (turn.Status, turn.EndedBy) : default);
    }

    [Theory, MemberData(nameof(Agents))]
    public void AKnownConversationsTranscript_IsFoundByItsId(string tool)
    {
        var story = new Story(tool, _home);
        story.Types("Hello.");
        Assert.Equal(story.Source, TranscriptTail.OfSession(tool, _home, story.Source.SessionId ?? Child));
        Assert.Null(TranscriptTail.OfSession(tool, _home, "../" + Child));
        if (tool is "claude" or "codex" or "agy") Assert.Null(TranscriptTail.OfSession(tool, _home, Other));
        if (tool != "codex") return;
        // By what it holds and not its name alone, and never one of two.
        var folder = Path.Combine(_home, "sessions", "2026", "12", "24");
        Directory.CreateDirectory(folder);
        var copy = Path.Combine(folder, "rollout-2026-12-24T09-00-00-" + Other + ".jsonl");
        File.Copy(story.Source.Path, copy);
        Assert.Null(TranscriptTail.OfSession(tool, _home, Other));
        File.Move(copy, Path.Combine(folder, "rollout-2026-12-24T09-00-00-" + Child + ".jsonl"));
        Assert.Null(TranscriptTail.OfSession(tool, _home, Child));
    }

    // ---- the turns after that ----

    private static readonly SavedTurn Answered = new(3, TurnStatus.Done, Two, Now, 100, 7, EndedAt: Now, ReplyEnd: new(200, 7));

    private static ChildTurns Restored(RejoinRead read, bool byHand, ChildControl control, params SavedTurn[] turns) =>
        ChildTurns.Restore(TurnSignal.StopHook, Team(turns: turns) with { Control = control, LastTurn = 5 }, read, byHand, () => Now.AddMinutes(1));

    private static RejoinRead Says(params FoundTurn[] turns) => Read with { Turns = turns, Stands = new(300, 7) };

    [Fact]
    public async Task WhatTheLeadHadNotRead_IsThereToAskFor_AndWakesNobody()
    {
        var read = Answered with { Number = 1, Marker = One, Collected = true };
        var turns = Restored(Says(new(1, "Old."), new(3, "The answer.", "opus", new(200, 7))), false, ChildControl.Lead, read, Answered,
            new(4, TurnStatus.Working, Three, Now, 200, 7));
        Assert.Equal(["turn_1", "turn_3", "turn_4"], turns.Turns.Select(turn => turn.Id));
        Assert.Equal(["turn_3", "turn_4"], turns.PendingTurns.Select(turn => turn.Turn.Id));
        Assert.Equal(ChildState.Idle, turns.State);
        Assert.False(turns.ReadHeld);
        // Shown as ready, and held from waking by itself (WakeReason.Restored).
        Assert.True(Assert.Single(turns.Uncollected) is { Id: "turn_3", Restored: true });
        var answer = await turns.WaitAsync("turn_3", TimeSpan.FromSeconds(5));
        Assert.Equal(("done", "The answer.", "opus"), (answer.Status, answer.Reply, answer.Model));
        answer = turns.Answer("turn_4");
        Assert.Equal((WaitAnswer.Interrupted, WaitAnswer.SicTermRestarted), (answer.Status, answer.Kind));
        Assert.Contains("SicTerm closed", (string?)TeamProtocol.WaitJson(answer, ChildControl.Lead)["next"]);
        Assert.Empty(turns.PendingTurns);
        // New work goes on after the last number given, and wakes as ever.
        Assert.Equal("turn_6", turns.Begin(new("z9x8c7", 300, 7)));
        turns.Reported(ProgramState.Working);
        Assert.True(turns.StopHookFired(Now.AddMinutes(1)));
        Assert.True(turns.TryConfirm("turn_6", "New."));
        Assert.Equal("turn_6", Assert.Single(turns.Uncollected).Id);
    }

    [Fact]
    public void WorkOfItsOwn_AfterTheJoin_StartsWhereTheTranscriptStood()
    {
        var turns = Restored(Says(new FoundTurn(3, "The answer.")), false, ChildControl.Lead, Answered);
        turns.Reported(ProgramState.Working);
        Assert.Equal((true, "turn_3", new TurnExpectation("", 300, 7)), turns.Current is { } own ? (own.Self, own.Follows, own.SelfStart) : default);
    }

    [Fact]
    public void AnyOtherEnd_IsAsItWasSaved()
    {
        var stop = new SavedQuota(QuotaSource.Limits, "chatgpt:all", Now.AddHours(1));
        SavedTurn[] saved =
        [
            new(1, TurnStatus.Error, One, Now, EndedAt: Now, Error: "server_error"), new(2, TurnStatus.Interrupted, Two, Now, EndedAt: Now, Interrupted: WaitAnswer.EndedByLead),
            new(3, TurnStatus.Interrupted, Three, Now, EndedAt: Now, Interrupted: WaitAnswer.ReplyUnavailable), new(4, TurnStatus.Quota, "u8i9o0", Now, EndedAt: Now, Quota: stop)
        ];
        var turns = Restored(Says(), false, ChildControl.Lead, saved);
        Assert.Equal(ChildState.Quota, turns.State);
        Assert.Equal(("server_error", stop.Stop), (turns.Answer("turn_1").Kind, turns.Answer("turn_4").Stop));
        Assert.Equal(WaitAnswer.EndedByLead, turns.Answer("turn_2").Kind);
        // And they are saved again as they were.
        var team = Team(turns: saved);
        var again = team.Now(null, team.Child, Restored(Says(), false, ChildControl.Lead, saved));
        Assert.Equal(saved, again.Turns);
        // In the user's hands the stop is theirs to rescue, as a takeover makes it.
        var rescued = Restored(Says(), true, ChildControl.Lead, saved);
        rescued.HandBack();
        Assert.Equal(ChildState.Idle, rescued.State);
    }

    [Fact]
    public void WhatWasSettled_IsSavedAsThat()
    {
        var team = Team(turns: [Answered, new(4, TurnStatus.Working, Three, Now, 200, 7)]);
        var turns = ChildTurns.Restore(TurnSignal.StopHook, team, Says(new FoundTurn(4, "It.", null, new(290, 7), Ended: true)), false, () => Now.AddMinutes(1));
        var saved = team.Now(null, team.Child, turns).Turns!;
        Assert.Equal([(TurnStatus.Interrupted, WaitAnswer.ReplyUnavailable, null), (TurnStatus.Done, null, new SavedPosition(290, 7))], saved.Select(turn => (turn.Status, turn.Interrupted, turn.ReplyEnd)));
        Assert.All(saved, turn => Assert.True(turn.IsWhole));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATurnTheUserHeld_StaysTheirs_AndIsSettledAtTheHandBack(bool finished)
    {
        var held = new SavedTurn(4, TurnStatus.Interrupted, Three, Now, 200, 7, EndedAt: Now, Interrupted: SavedTurn.TakenOver);
        var turns = Restored(Says(finished ? new FoundTurn(4, "It.", null, new(290, 7), Ended: true) : new FoundTurn(4)), false, ChildControl.User, held);
        Assert.Equal((ChildControl.User, WaitAnswer.TakenOver, null), turns.Answer("turn_4") is var before ? (turns.Control, before.Status, before.Reply) : default);
        Assert.Equal(held, Assert.Single(Team(turns: held).Now(null, Team().Child, turns).Turns!));
        // What the user's own work reports meanwhile is not its end.
        turns.Reported(ProgramState.Working);
        turns.StopHookFired(Now.AddMinutes(1));
        turns.ErrorFired("server_error", Now.AddMinutes(1));
        Assert.False(turns.QuotaHitFired(new(QuotaSource.Hook, null, Now.AddHours(1)), Now.AddMinutes(1)));
        turns.HandBack();
        // Nothing goes on that could end it: it is over, and not open again.
        Assert.False(turns.Settling);
        var after = turns.Answer("turn_4");
        Assert.Equal(finished ? (WaitAnswer.Done, "It.", null, TurnTakeover.Assisted) : (WaitAnswer.Interrupted, null, WaitAnswer.SicTermRestarted, null), (after.Status, after.Reply, after.Kind, after.Takeover));
        Assert.Empty(turns.Uncollected);
    }

    [Fact]
    public void OneUsedMeanwhile_IsTheUsers_AndIsNotReadUntilTheHandBack()
    {
        var turns = Restored(Says(new FoundTurn(3, "The answer.")), true, ChildControl.Lead, Answered);
        Assert.Equal((ChildControl.User, true), (turns.Control, turns.ReadHeld));
        Assert.Equal(InputOutcome.AlreadyUser, turns.UserInput());
        // The reply it had given before is its lead's.
        Assert.Equal(("done", "The answer."), turns.Answer("turn_3") is var answer ? (answer.Status, answer.Reply) : default);
        turns.HandBack();
        Assert.Equal((ChildControl.Lead, false), (turns.Control, turns.ReadHeld));
        // A later takeover is watched live, as ever.
        turns.TakeOver();
        Assert.False(turns.ReadHeld);
    }

    [Fact]
    public void ARedirectedReply_SaysWhereTheUsersMessagesAre()
    {
        var turns = Restored(Says(new FoundTurn(3, "Both.")), false, ChildControl.Lead, Answered with { Takeover = TurnTakeover.Redirected });
        var json = TeamProtocol.WaitJson(turns.Answer("turn_3"), ChildControl.Lead);
        Assert.Equal(TurnTakeover.Redirected, (string?)json["takeover"]);
        Assert.Null(json["user_messages"]);
        Assert.Contains("in its transcript", (string?)json["next"]);
    }

    // ---- what a join rests on ----

    /// <summary>What a pane only looks like has no sub-agent looked at again; where it is, and in which conversation, has.</summary>
    [Fact]
    public void AJoinRestsOnTheConversationAndNotOnWhatThePaneLooksLike()
    {
        var team = Team();
        var pane = Opened(team) with { Team = team };
        var evidence = RejoinEvidence.Of(pane);
        Assert.Equal(evidence, RejoinEvidence.Of(pane with { Title = "Another", CustomTitle = "A name", TitleFromPrompt = true, RemovedFromSicTerm = true, ViewMode = Sessions.Runtime.ViewMode.App }));
        SavedPane[] moved =
        [
            pane with { Id = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee" }, pane with { AgentId = "another" }, pane with { WorkingDirectory = @"C:\another" },
            pane with { HistoryDirectory = @"C:\h\another" }, pane with { SessionId = Other }, pane with { SessionId = null }, pane with { Unsaved = !pane.Unsaved },
            pane with { Host = HostTarget.Parse("wsl:Ubuntu") }, pane with { Team = null }, pane with { Team = team with { LastTurn = team.LastTurn + 1 } }
        ];
        Assert.All(moved, other => Assert.NotEqual(evidence, RejoinEvidence.Of(other)));
        // Every part of it was changed above: one added later is to be told of here.
        Assert.Equal(8, typeof(RejoinEvidence).GetProperties().Length);
    }
}
