using Sic.Core.Agents;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ChildTurnsTests
{
    private DateTimeOffset _now = new(2026, 12, 15, 21, 0, 0, TimeSpan.Zero);

    private ChildTurns New(TurnSignal signal = TurnSignal.StopHook) => new(signal, () => _now);

    [Fact]
    public void Transcript_ModelIsOneBoundedLine()
    {
        var child = New();
        child.Begin();
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "done", "fast\r\nmodel\t\u001b" + new string('x', 300)));
        Assert.StartsWith("fast model x", child.Model);
        Assert.InRange(child.Model!.Length, 12, SpawnModel.MaxVerified);
        Assert.DoesNotContain('\u001b', child.Model);
    }

    [Fact]
    public void StopCannotClearABlockedPromptOrVerifyAModel()
    {
        var child = New();
        var turn = child.Begin(new TurnExpectation("k3m9ab"));
        child.Reported(ProgramState.Blocked, "permission");
        var generation = child.EndGeneration;
        Assert.False(child.StopHookFired(_now));
        Assert.Equal(generation, child.EndGeneration);
        Assert.Equal(ChildState.Blocked, child.State);
        Assert.Equal(TurnEndResult.Blocked, child.End(turn, byUser: false));
        Assert.False(child.TryConfirm(turn, "Unverified.", "unverified"));
        Assert.Null(child.Model);
        child.Reported(ProgramState.Working);
        Assert.True(child.StopHookFired(_now));
        Assert.Null(child.Model);
        Assert.True(child.TryConfirm(turn, "Verified.", "claude-fixture"));
        Assert.Equal("claude-fixture", child.Model);
    }

    [Fact]
    public void Turns_AreNumberedFromOne()
    {
        var child = New();
        Assert.Equal("turn_1", child.Begin());
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "first", "claude-fable-5-2"));
        Assert.Equal("turn_2", child.Begin());
        Assert.Equal(["turn_1", "turn_2"], child.Turns.Select(turn => turn.Id));
    }

    [Fact]
    public void StopHook_WaitsForTheTranscriptReplyAndModel()
    {
        var child = New();
        var turn = child.Begin();
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "Verdict: build it.", "claude-fable-5-2"));
        var answer = child.Answer(turn);
        Assert.Equal(WaitAnswer.Done, answer.Status);
        Assert.Equal("Verdict: build it.", answer.Reply);
        Assert.Equal("claude-fable-5-2", answer.Model);
        Assert.Equal(ChildState.Idle, child.State);
    }

    [Fact]
    public void StopHookFired_EndsTheTurnWhenFiredDuringIt()
    {
        var child = New();
        var turn = child.Begin();
        _now += TimeSpan.FromSeconds(20);
        // Fired a moment ago, or a little ahead of SicTerm's clock (the same PC, read a moment apart): the turn's.
        Assert.True(child.StopHookFired(_now - TimeSpan.FromSeconds(1)));
        Assert.True(child.TryConfirm(child.Current!.Id, "Verdict: build it.", "claude-fable-5-2"));
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, turn, "Verdict: build it.", Model: "claude-fable-5-2"), child.Answer(turn));
        var next = child.Begin();
        Assert.True(child.StopHookFired(_now + ChildTurns.HookClockSkew));
        Assert.True(child.TryConfirm(child.Current!.Id, "next"));
        Assert.Equal(WaitAnswer.Done, child.Answer(next).Status);
        // With no turn yet, a report not ahead of the clock still says the agent is at rest.
        var fresh = New();
        Assert.True(fresh.StopHookFired(_now));
        Assert.Null(fresh.Model);
    }

    [Fact]
    public void StopHookFired_ALateStopOfAnEarlierTurnOrAFutureTimeChangesNothing()
    {
        var child = New();
        child.Begin();
        var firedForFirst = _now + TimeSpan.FromSeconds(5);
        _now += TimeSpan.FromSeconds(10);
        Assert.True(child.StopHookFired(firedForFirst - TimeSpan.FromSeconds(4)));
        Assert.True(child.TryConfirm(child.Current!.Id, "first", "claude-fable-5-2"));
        _now += TimeSpan.FromSeconds(10);
        var second = child.Begin();
        child.Reported(ProgramState.Working);
        _now += TimeSpan.FromSeconds(10);
        // The first turn's Stop, delivered late: fired before the second began, so neither the turn, the model nor the state moves.
        Assert.False(child.StopHookFired(firedForFirst));
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(second).Status);
        Assert.Equal("claude-fable-5-2", child.Model);
        Assert.Equal(ChildState.Working, child.State);
        // Fired further ahead of SicTerm's clock than the skew allows: no report either.
        Assert.False(child.StopHookFired(_now + ChildTurns.HookClockSkew + TimeSpan.FromSeconds(1)));
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(second).Status);
        Assert.False(New().StopHookFired(_now + TimeSpan.FromMinutes(1)));
        // The real one ends it.
        Assert.True(child.StopHookFired(_now));
        Assert.True(child.TryConfirm(child.Current!.Id, "second reply"));
        Assert.Equal("second reply", child.Answer(second).Reply);
    }

    [Fact]
    public void StatusAlone_NeverEndsAStopHookAgentsTurn()
    {
        var child = New(TurnSignal.StopHook);
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Done);
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        Assert.False(child.EndPending);
    }

    [Fact]
    public void StatusAndTranscript_DoneAfterWorkAsksForTheTranscript_WhichEndsTheTurn()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin();
        // Codex reports idle before it has started the turn (seen while its MCP servers start): that is no end.
        child.Reported(ProgramState.Idle);
        Assert.False(child.EndPending);
        child.Reported(ProgramState.Working);
        Assert.False(child.EndPending);
        child.Reported(ProgramState.Done);
        Assert.True(child.EndPending);
        // The host looked and found nothing new: the turn stays open, and wait keeps waiting.
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        Assert.True(child.TryConfirm(turn, "PROBE3-OK x7q3", "gpt-6-luna"));
        Assert.False(child.EndPending);
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, turn, "PROBE3-OK x7q3", Model: "gpt-6-luna"), child.Answer(turn));
    }

    [Fact]
    public void ADoneReportedBeforeATurnBegan_SaysNothingAboutIt()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var first = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(first, "one"));
        child.Reported(ProgramState.Done);
        child.Begin();
        Assert.False(child.EndPending);
        Assert.Equal(ChildState.Starting, child.State);
    }

    [Theory]
    [InlineData(ProgramState.Idle)]
    [InlineData(ProgramState.Done)]
    public void AnIdleOrDoneBeforeWork_KeepsTheTurnStarting_UntilWorkIsReported(ProgramState early)
    {
        var child = New(TurnSignal.StatusAndTranscript);
        child.Begin();
        child.Reported(early);
        Assert.Equal(ChildState.Starting, child.State);
        Assert.False(child.EndPending);
        child.Reported(ProgramState.Working);
        Assert.Equal(ChildState.Working, child.State);
        child.Reported(early);
        Assert.Equal(ChildState.Working, child.State);
        Assert.True(child.EndPending);
    }

    // Codex 0.178.0, December 17, 2026: a send's line was typed and its Enter let go by; Codex reported idle, and the turn read as
    // working, so the host never pressed Enter again and the lead waited on a turn that had not begun.
    [Fact]
    public void ASecondTurnWhoseEnterWasNotTaken_ReadsAsStarting()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var first = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(first, "first reply", "gpt-6-luna"));
        Assert.Equal(WaitAnswer.Done, child.Answer(first).Status);
        Assert.Equal(ChildState.Idle, child.State);
        var second = child.Begin();
        Assert.Equal(ChildState.Starting, child.State);
        child.Reported(ProgramState.Idle);
        Assert.Equal(ChildState.Starting, child.State);
        Assert.False(child.EndPending);
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(second).Status);
        // The Enter pressed again is taken: the turn works, then ends as any other.
        child.Reported(ProgramState.Working);
        Assert.Equal(ChildState.Working, child.State);
        child.Reported(ProgramState.Idle);
        Assert.True(child.EndPending);
        Assert.True(child.TryConfirm(second, "second reply"));
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, second, "second reply", Model: "gpt-6-luna"), child.Answer(second));
        Assert.Equal(ChildState.Idle, child.State);
    }

    [Fact]
    public void Blocked_IsWaitsAnswer_AndWorkingAgainReturnsToWork()
    {
        var child = New();
        var turn = child.Begin();
        child.Reported(ProgramState.Blocked, "permission");
        Assert.Equal(new WaitAnswer(WaitAnswer.Blocked, turn, Kind: "permission"), child.Answer(turn));
        Assert.Equal(ChildState.Blocked, child.State);
        child.Reported(ProgramState.Working);
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
    }

    [Fact]
    public void TypingIntoABlockedChild_IsAnAssist_AndTheLeadKeepsControl()
    {
        var child = New();
        var turn = child.Begin();
        child.Reported(ProgramState.Blocked, "permission");
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput());
        // The Enter after the y arrives once the agent is working again: still part of the answer.
        child.Reported(ProgramState.Working);
        _now += TimeSpan.FromSeconds(1);
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput());
        Assert.Equal(ChildControl.Lead, child.Control);
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "Confirmed."));
        Assert.Equal(WaitAnswer.Done, child.Answer(turn).Status);
    }

    /// <summary>As the window hands a pane's input to the turns.</summary>
    private static void Sends(ChildTurns child, TerminalInput input, SendStep send = SendStep.None)
    {
        if (input.TakesControl && TeamPolicy.InputCounts(input.Source, send, child.State)) child.UserInput();
    }

    /// <summary>A click the program was sent, and the arrow keys of an Alt+click.</summary>
    private static readonly TerminalInput[] Clicks = [TerminalInput.ProgramClick, new("\u001b[C\u001b[C", FromUser: true, Source: InputSource.Click)];

    /// <summary>Idle after a first turn that ended with its reply.</summary>
    private ChildTurns Idle()
    {
        var child = New();
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(turn, "Done."));
        child.Reported(ProgramState.Idle);
        Assert.Equal((ChildControl.Lead, ChildState.Idle), (child.Control, child.State));
        return child;
    }

    [Fact]
    public void AClickDuringASend_TakesTheSubAgentOver_UntilItsTurnBegins()
    {
        foreach (var click in Clicks)
        {
            // The line rests before its Enter.
            var typed = Idle();
            Sends(typed, click, SendStep.Typed);
            Assert.Equal(ChildControl.User, typed.Control);
            // The Enter may be pressed again: the lead's turn ends as taken over, and does not go on starting.
            var entered = Idle();
            var turn = entered.Begin();
            Sends(entered, click, SendStep.Entered);
            Assert.Equal((ChildControl.User, WaitAnswer.TakenOver), (entered.Control, entered.Answer(turn).Status));
            // The turn began, though the send still waits to see it.
            var begun = Idle();
            turn = begun.Begin();
            begun.Reported(ProgramState.Working);
            Sends(begun, click, SendStep.Entered);
            Assert.Equal((ChildControl.Lead, WaitAnswer.StillWorking), (begun.Control, begun.Answer(turn).Status));
        }
    }

    [Fact]
    public void AClickOutsideASend_LeavesTheLeadInControl_WhereAKeyAPasteOrADropTakesOver()
    {
        foreach (var working in new[] { false, true })
        {
            foreach (var click in Clicks)
            {
                var child = Idle();
                if (working) { child.Begin(); child.Reported(ProgramState.Working); }
                Sends(child, click);
                Assert.Equal(ChildControl.Lead, child.Control);
            }
            foreach (var source in new[] { InputSource.Typing, InputSource.Paste, InputSource.Drop })
            {
                var child = Idle();
                if (working) { child.Begin(); child.Reported(ProgramState.Working); }
                Sends(child, new("a", FromUser: true, Source: source));
                Assert.Equal(ChildControl.User, child.Control);
            }
        }
    }

    [Theory]
    [InlineData("permission")]
    [InlineData("question")]
    public void ClicksThatAnswerAPrompt_LeaveTheLeadInControl_AndItsTurnEndsWithTheReply(string kind)
    {
        var child = New();
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Blocked, kind);
        foreach (var click in Clicks) Sends(child, click);
        Assert.Equal((ChildControl.Lead, ChildState.Blocked), (child.Control, child.State));
        child.Reported(ProgramState.Working);
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(turn, "Built."));
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, turn, "Built."), child.Answer(turn));
    }

    [Fact]
    public void TypingBeforeTheFirstReport_AnswersAStartupQuestion()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin();
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput());
        Assert.Equal(ChildControl.Lead, child.Control);
        child.Reported(ProgramState.Working);
        _now += ChildTurns.AssistGrace + TimeSpan.FromSeconds(1);
        Assert.Equal(InputOutcome.TakeOver, child.UserInput());
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
    }

    [Fact]
    public void TypingIntoAWorkingChild_TakesItOver_AndTheLeadsTurnIsInterrupted()
    {
        var child = New();
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        Assert.Equal(InputOutcome.TakeOver, child.UserInput());
        Assert.Equal(ChildControl.User, child.Control);
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
        // The user's own turns end without touching the lead's.
        child.StopHookFired(_now);
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
        Assert.Equal(InputOutcome.AlreadyUser, child.UserInput());
    }

    [Fact]
    public void TypingIntoAnIdleChild_TakesItOver_LongAfterAnAssist()
    {
        var child = New();
        child.Begin();
        child.Reported(ProgramState.Blocked, "permission");
        child.UserInput();
        child.Reported(ProgramState.Working);
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "done"));
        _now += ChildTurns.AssistGrace + TimeSpan.FromSeconds(1);
        Assert.Equal(InputOutcome.TakeOver, child.UserInput());
    }

    [Fact]
    public void ADoneTurnStaysTheLeads_EvenAfterATakeover()
    {
        var child = New();
        var turn = child.Begin();
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "finished first"));
        child.TakeOver();
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, turn, "finished first"), child.Answer(turn));
    }

    [Fact]
    public void HandBack_ReturnsControl_AndTheNextSendIsANewTurn()
    {
        var child = New();
        var first = child.Begin();
        child.TakeOver();
        child.HandBack();
        Assert.Equal(ChildControl.Lead, child.Control);
        Assert.Equal(WaitAnswer.Interrupted, child.Answer(first).Status);
        var second = child.Begin();
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "ok"));
        Assert.Equal(WaitAnswer.Done, child.Answer(second).Status);
    }

    [Fact]
    public void Exit_EndsTheWorkingTurn_AndNoTurnBeginsAfter()
    {
        var child = New();
        var turn = child.Begin();
        child.Exited();
        Assert.Equal(WaitAnswer.Exited, child.Answer(turn).Status);
        Assert.Equal(ChildState.Exited, child.State);
        Assert.Throws<InvalidOperationException>(() => child.Begin());
    }

    [Fact]
    public void Answer_ForAnUnknownTurn_IsRefused()
    {
        var child = New();
        child.Begin();
        Assert.Equal(TeamRefusal.UnknownTurn, Assert.Throws<TeamRefusal>(() => child.Answer("turn_9")).Reason);
    }

    [Fact]
    public async Task Wait_AnswersStillWorkingAtItsLimit()
    {
        var child = new ChildTurns(TurnSignal.StopHook);
        var turn = child.Begin();
        var answer = await child.WaitAsync(turn, TimeSpan.FromMilliseconds(50));
        Assert.Equal(WaitAnswer.StillWorking, answer.Status);
    }

    [Fact]
    public async Task Wait_ReturnsAsSoonAsTheTurnEnds()
    {
        var child = new ChildTurns(TurnSignal.StopHook);
        var turn = child.Begin();
        var waiting = child.WaitAsync(turn, TimeSpan.FromSeconds(30));
        child.Reported(ProgramState.Working);
        Assert.False(waiting.IsCompleted);
        child.StopHookFired(DateTimeOffset.UtcNow);
        Assert.True(child.TryConfirm(child.Current!.Id, "the reply"));
        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WaitAnswer.Done, answer.Status);
        Assert.Equal("the reply", answer.Reply);
    }

    [Fact]
    public async Task Wait_HoldsWhileTheChildWaitsOnTheUser_AndReturnsTheReplyOnceItEnds()
    {
        var child = new ChildTurns(TurnSignal.StopHook);
        var turn = child.Begin();
        var waiting = child.WaitAsync(turn, TimeSpan.FromSeconds(30));
        child.Reported(ProgramState.Blocked, "permission");
        // The lead stays in its tool call while the user answers in the sub-agent's pane.
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput());
        child.Reported(ProgramState.Working);
        Assert.False(waiting.IsCompleted);
        child.StopHookFired(DateTimeOffset.UtcNow);
        Assert.True(child.TryConfirm(child.Current!.Id, "Allowed and done."));
        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WaitAnswer.Done, answer.Status);
        Assert.Equal("Allowed and done.", answer.Reply);
    }

    [Fact]
    public async Task Wait_AnswersBlockedAtItsLimitWhileThePromptStillWaits()
    {
        var child = new ChildTurns(TurnSignal.StatusAndTranscript);
        var turn = child.Begin();
        child.Reported(ProgramState.Blocked, "question");
        var answer = await child.WaitAsync(turn, TimeSpan.FromMilliseconds(50));
        Assert.Equal(WaitAnswer.Blocked, answer.Status);
        Assert.Equal("question", answer.Kind);
    }

    [Fact]
    public void Confirm_ALateReadAfterTheAgentWentBackToWorkIsIgnored_EvenWhenItsEndIsReportedAgain()
    {
        // Every agent whose turns end on a status report and a transcript read (Codex, agy, OpenCode, Grok).
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Done);
        Assert.True(child.EndPending);
        // The host's read begins here, and takes a while.
        var readBegan = child.EndGeneration;
        // Meanwhile the agent goes back to work: no end is pending, and a confirm with or without the read's mark is refused.
        child.Reported(ProgramState.Working);
        Assert.False(child.EndPending);
        Assert.False(child.TryConfirm(turn, readBegan, "partial reply"));
        Assert.False(child.TryConfirm(turn, "partial reply"));
        // Its end reported again before the late read lands: the read began before the work, so it still confirms nothing.
        child.Reported(ProgramState.Idle);
        Assert.True(child.EndPending);
        Assert.False(child.TryConfirm(turn, readBegan, "partial reply"));
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        // A read begun after this end confirms it.
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "whole reply", "model-x"));
        Assert.Equal(("whole reply", "model-x"), (child.Answer(turn).Reply, child.Answer(turn).Model));
    }

    [Fact]
    public void Confirm_ALateReadWhileTheAgentWaitsOnAPromptOrWasTakenOverIsIgnored()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        var readBegan = child.EndGeneration;
        child.Reported(ProgramState.Blocked, "question");
        Assert.False(child.TryConfirm(turn, readBegan, "reply"));
        Assert.False(child.TryConfirm(turn, "reply"));
        Assert.Equal(WaitAnswer.Blocked, child.Answer(turn).Status);
        // The prompt answered and the end reported again; then the user takes it over and hands it back before the read lands.
        child.Reported(ProgramState.Done);
        var again = child.EndGeneration;
        child.TakeOver();
        child.HandBack();
        Assert.False(child.TryConfirm(turn, again, "reply"));
        Assert.Equal(TurnStatus.Interrupted, child.Turns[^1].Status);
        // Repeating the same state moves nothing on: a read across a repeated idle still confirms.
        var next = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        var steady = child.EndGeneration;
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(next, steady, "reply"));
    }

    [Fact]
    public void MarkedTurn_AStopOnlyMakesItsEndPending_AndTheMarkedReplyEndsIt()
    {
        var child = New();
        var turn = child.Begin(new TurnExpectation("k3m9ab", 120));
        Assert.Equal(new TurnExpectation("k3m9ab", 120), child.Turns[^1].Expect);
        child.Reported(ProgramState.Working);
        _now += TimeSpan.FromSeconds(5);
        // A Stop may be another turn's (work the agent began on its own): the turn stays open, its end pending on the transcript.
        Assert.True(child.StopHookFired(_now));
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        Assert.True(child.EndPending);
        Assert.Null(child.Model);
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "The marked reply.", "claude-fable-5-2"));
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, turn, "The marked reply.", Model: "claude-fable-5-2"), child.Answer(turn));
        Assert.Equal("stop_hook", child.Turns[^1].EndedBy);
        // A turn begun without a marker also waits for a transcript reply.
        var next = child.Begin();
        _now += TimeSpan.FromSeconds(5);
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "Unmarked reply."));
        Assert.Equal("Unmarked reply.", child.Answer(next).Reply);
    }

    [Fact]
    public void MarkedTurn_WorkAfterAStopDropsItsPendingEnd()
    {
        // A background task's Stop, then the agent goes on working: that Stop was not the marked turn's end.
        var child = New();
        var turn = child.Begin(new TurnExpectation("k3m9ab"));
        _now += TimeSpan.FromSeconds(5);
        child.StopHookFired(_now);
        Assert.True(child.EndPending);
        child.Reported(ProgramState.Working);
        Assert.False(child.EndPending);
        Assert.False(child.TryConfirm(turn, child.EndGeneration, "I'll inspect the files."));
        _now += TimeSpan.FromSeconds(5);
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "The marked reply."));
    }

    [Fact]
    public void MarkedTurn_ClosedWithNoReply_EndsInterruptedNotDoneEmpty()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryEndUnanswered(turn, child.EndGeneration));
        var answer = child.Answer(turn);
        Assert.Equal((WaitAnswer.Interrupted, WaitAnswer.NoReply), (answer.Status, answer.Kind));
        Assert.Null(answer.Reply);
        Assert.Equal("The sub-agent ended this turn without a reply. Read its transcript, or send again.",
            TeamProtocol.WaitJson(answer, child.Control)["next"]!.GetValue<string>());
    }

    [Fact]
    public void HandBack_AQuotaStopDuringTheTakeoverIsHeldUntilTheTranscriptSaysWhoseItWas()
    {
        // The marked request stopped at the limit while the user had it: its transcript shows it still the newest, unanswered.
        var child = New();
        var turn = child.Begin(new TurnExpectation("k3m9ab"));
        child.Reported(ProgramState.Working);
        _now += TimeSpan.FromSeconds(5);
        child.TakeOver();
        _now += TimeSpan.FromSeconds(5);
        Assert.True(child.QuotaHitFired(new QuotaStop(QuotaSource.Hook, null, null), _now));
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
        child.HandBack();
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        Assert.True(child.Settling && child.TakeoverQuotaPending && child.Reopened(turn));
        Assert.True(child.TryEndAtTakeoverQuota(turn, child.EndGeneration));
        Assert.Equal(WaitAnswer.Quota, child.Answer(turn).Status);
        // No Stop since the limit shows it got past it: it is held as stopped, and the lead sends nothing.
        Assert.Equal(ChildState.Quota, child.State);

        // The other order: the marked request was answered while the user had it, then a request of the user's own stopped at the
        // limit. A stop at the limit during the takeover is final: the reply does not end the turn, the stop does.
        var other = New();
        var second = other.Begin(new TurnExpectation("m4n5pq"));
        other.Reported(ProgramState.Working);
        _now += TimeSpan.FromSeconds(5);
        other.TakeOver();
        _now += TimeSpan.FromSeconds(5);
        Assert.True(other.StopHookFired(_now));
        _now += TimeSpan.FromSeconds(5);
        Assert.True(other.QuotaHitFired(new QuotaStop(QuotaSource.Hook, null, null), _now));
        other.HandBack();
        Assert.True(other.TakeoverQuotaPending);
        Assert.False(other.TryConfirmClosed(second, other.EndGeneration, "The marked reply."));
        Assert.False(other.TryAbandon(second, other.EndGeneration));
        Assert.True(other.TryEndAtTakeoverQuota(second, other.EndGeneration));
        Assert.Equal(WaitAnswer.Quota, other.Answer(second).Status);
        Assert.False(other.TakeoverQuotaPending);
        // The newest request is the one at its limit: no Stop after it, so the sub-agent is held as stopped.
        Assert.Equal(ChildState.Quota, other.State);
    }

    [Fact]
    public void HandBack_AQuotaStopReportedAfterTheHandBackIsHeldTheSameWay()
    {
        // Answered while taken over; the user's own request stopped at the limit; its hook arrived only after the hand-back.
        var child = New();
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.Reported(ProgramState.Working);
        _now += TimeSpan.FromSeconds(5);
        child.TakeOver();
        _now += TimeSpan.FromSeconds(5);
        Assert.True(child.StopHookFired(_now));
        _now += TimeSpan.FromSeconds(5);
        var firedAt = _now;
        child.HandBack();
        _now += TimeSpan.FromSeconds(1);
        var before = child.EndGeneration;
        Assert.True(child.QuotaHitFired(new QuotaStop(QuotaSource.Hook, null, null), firedAt));
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        Assert.True(child.TakeoverQuotaPending);
        Assert.Equal<DateTimeOffset?>(firedAt, child.TakeoverQuotaAt);
        // A stop held for the reopened turn is final: no reply settles it, and it ends at quota.
        Assert.False(child.TryConfirmClosed(turn, child.EndGeneration, "The marked reply."));
        Assert.False(child.TryEndAtTakeoverQuota(turn, before));
        Assert.True(child.TryEndAtTakeoverQuota(turn, child.EndGeneration));
        Assert.Equal(WaitAnswer.Quota, child.Answer(turn).Status);
        Assert.Null(child.TakeoverQuotaAt);
        Assert.Equal(ChildState.Quota, child.State);

        // The marked request itself stopped at the limit, its hook after the hand-back: the transcript says so, and it ends there.
        var other = New();
        var second = other.Begin(new TurnExpectation("k3m9ab"));
        other.Reported(ProgramState.Working);
        other.TakeOver();
        other.HandBack();
        Assert.True(other.QuotaHitFired(new QuotaStop(QuotaSource.Hook, null, null), _now));
        Assert.True(other.TryEndAtTakeoverQuota(second, other.EndGeneration));
        Assert.Equal(WaitAnswer.Quota, other.Answer(second).Status);
        Assert.Equal(ChildState.Quota, other.State);
    }

    [Fact]
    public void HandBack_TwoQuotaStopsWhileTakenOver_TheEarliestIsHeld_WhateverOrderTheyArriveIn()
    {
        // The marked request stopped at the limit; the user typed a request of their own, which stopped there too. The earliest
        // stop came before the user's request began, so it was the marked request's: the turn ends at the limit.
        foreach (var lateFirst in new[] { false, true })
        {
            var child = New();
            var turn = child.Begin(new TurnExpectation("m4n5pq"));
            child.Reported(ProgramState.Working);
            _now += TimeSpan.FromSeconds(5);
            child.TakeOver();
            var markedStop = _now + TimeSpan.FromSeconds(5);
            var userRequestAt = _now + TimeSpan.FromSeconds(10);
            var userStop = _now + TimeSpan.FromSeconds(15);
            _now += TimeSpan.FromSeconds(20);
            var limit = new QuotaStop(QuotaSource.Hook, null, null);
            Assert.True(child.QuotaHitFired(limit, lateFirst ? userStop : markedStop));
            Assert.True(child.QuotaHitFired(limit, lateFirst ? markedStop : userStop));
            child.HandBack();
            Assert.Equal<DateTimeOffset?>(markedStop, child.TakeoverQuotaAt);
            // As the host reads it: the held stop fired before the later request that closed the turn began.
            Assert.True(child.TakeoverQuotaAt < userRequestAt);
            Assert.True(child.TryEndAtTakeoverQuota(turn, child.EndGeneration));
            Assert.Equal(WaitAnswer.Quota, child.Answer(turn).Status);
        }
    }

    [Fact]
    public void HandBack_AnInterruptWhileTakenOverSettlesTheReopenedTurn_WithNoStop()
    {
        // The user pressed Escape mid-tool while the sub-agent was theirs: no Stop fires, and the transcript's interrupt settles it.
        var child = New();
        var turn = child.Begin(new TurnExpectation("k3m9ab"));
        child.Reported(ProgramState.Working);
        child.TakeOver();
        child.HandBack();
        Assert.False(child.EndPending);
        Assert.True(child.Settling);
        // A reply nothing has closed still waits for the turn's end.
        Assert.False(child.TryConfirm(turn, child.EndGeneration, "Partial words."));
        Assert.True(child.TryAbandon(turn, child.EndGeneration));
        Assert.Equal(WaitAnswer.Interrupted, child.Answer(turn).Status);
        Assert.False(child.Settling);
    }

    [Fact]
    public void UserInput_TheAssistGraceRunsFromTheFirstKey_AndLaterKeysDoNotRenewIt()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Blocked, "question");
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput());
        child.Reported(ProgramState.Working);
        _now += TimeSpan.FromSeconds(2);
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput());
        _now += TimeSpan.FromSeconds(2);
        Assert.Equal(InputOutcome.TakeOver, child.UserInput());
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
    }

    [Fact]
    public void UserInput_AnsweringTheAgentsOwnQuestionIsAnAssist_NotATakeover()
    {
        // Codex asks with its own menu (request_user_input) and reports no blocked state: its transcript shows the question open.
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.Reported(ProgramState.Working);
        var asked = 0;
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput(() => { asked++; return true; }));
        Assert.Equal(1, asked);
        Assert.Equal(ChildControl.Lead, child.Control);
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        // The keys that follow within the grace are the same answer, and ask nothing more.
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput(() => { asked++; return true; }));
        Assert.Equal(1, asked);
        // A blocked report needs no look at the transcript.
        _now += ChildTurns.AssistGrace + TimeSpan.FromSeconds(1);
        child.Reported(ProgramState.Blocked, "question");
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput(() => throw new InvalidOperationException("Not asked.")));
        // No question open: past the grace, a key takes it over.
        child.Reported(ProgramState.Working);
        _now += ChildTurns.AssistGrace + TimeSpan.FromSeconds(1);
        Assert.Equal(InputOutcome.TakeOver, child.UserInput(() => false));
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
        // Already the user's: nothing is asked.
        Assert.Equal(InputOutcome.AlreadyUser, child.UserInput(() => throw new InvalidOperationException("Not asked.")));
    }

    [Fact]
    public void ATurnTheAgentCutOffItself_EndsInterrupted_WithItsKind()
    {
        // Codex wrote turn_aborted with no takeover: the lead's wait answers instead of hanging.
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.Reported(ProgramState.Working);
        Assert.False(child.TryEndCutOff(turn, child.EndGeneration));
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryEndCutOff(turn, child.EndGeneration));
        var answer = child.Answer(turn);
        Assert.Equal((WaitAnswer.Interrupted, WaitAnswer.AgentEnded), (answer.Status, answer.Kind));
        Assert.Equal("The sub-agent ended this turn itself before replying. Read its transcript, or send again.",
            TeamProtocol.WaitJson(answer, child.Control)["next"]!.GetValue<string>());
        Assert.Null(TeamProtocol.WaitJson(new WaitAnswer(WaitAnswer.Interrupted, turn), ChildControl.Lead)["next"]);
    }

    [Fact]
    public void HandBack_ReopensAMarkedTurnTheTakeoverCutOff_SoItsLaterReplyReachesTheLead()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin(new TurnExpectation("m4n5pq", 42));
        child.Reported(ProgramState.Working);
        child.TakeOver();
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
        child.HandBack();
        // The sub-agent works on that message after the hand-back: the same turn waits for its reply.
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        Assert.True(child.Reopened(turn));
        Assert.Equal(42L, child.Turns[^1].Expect!.Baseline);
        Assert.False(child.EndPending);
        child.Reported(ProgramState.Idle);
        Assert.True(child.EndPending);
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "Finished after the hand-back."));
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, turn, "Finished after the hand-back.", Takeover: TurnTakeover.Assisted), child.Answer(turn));
        Assert.False(child.Reopened(turn));
    }

    [Fact]
    public void HandBack_AReopenedTurnWithNoReplyOfItsOwnEndsInterrupted_AndAStopDuringTheTakeoverCounts()
    {
        var child = New();
        var turn = child.Begin(new TurnExpectation("k3m9ab"));
        child.Reported(ProgramState.Working);
        _now += TimeSpan.FromSeconds(5);
        child.TakeOver();
        _now += TimeSpan.FromSeconds(5);
        // The agent finished while the user had it: that Stop makes the reopened turn's end pending at once.
        Assert.True(child.StopHookFired(_now));
        child.HandBack();
        Assert.True(child.EndPending);
        Assert.False(child.TryAbandon("turn_9", child.EndGeneration));
        Assert.True(child.TryAbandon(turn, child.EndGeneration));
        Assert.Equal(TurnStatus.Interrupted, child.Turns[^1].Status);
        Assert.Equal("no_reply", child.Turns[^1].EndedBy);
        Assert.Equal(WaitAnswer.Interrupted, child.Answer(turn).Status);
        // An unmarked turn is not reopened, and only a reopened turn is given up.
        var plain = New(TurnSignal.StatusAndTranscript);
        var first = plain.Begin();
        plain.Reported(ProgramState.Working);
        plain.TakeOver();
        plain.HandBack();
        Assert.Equal(WaitAnswer.Interrupted, plain.Answer(first).Status);
        Assert.False(plain.TryAbandon(first, plain.EndGeneration));
    }
}
