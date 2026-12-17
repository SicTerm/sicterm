using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ChildTurnsTests
{
    private DateTimeOffset _now = new(2026, 12, 15, 21, 0, 0, TimeSpan.Zero);

    private ChildTurns New(TurnSignal signal = TurnSignal.StopHook) => new(signal, () => _now);

    [Fact]
    public void Turns_AreNumberedFromOne()
    {
        var child = New();
        Assert.Equal("turn_1", child.Begin());
        child.StopHook("first", "claude-fable-5-2");
        Assert.Equal("turn_2", child.Begin());
        Assert.Equal(["turn_1", "turn_2"], child.Turns.Select(turn => turn.Id));
    }

    [Fact]
    public void StopHook_EndsTheTurnWithItsReplyAndModel()
    {
        var child = New();
        var turn = child.Begin();
        Assert.Equal(WaitAnswer.StillWorking, child.Answer(turn).Status);
        child.StopHook("Verdict: build it.", "claude-fable-5-2");
        var answer = child.Answer(turn);
        Assert.Equal(WaitAnswer.Done, answer.Status);
        Assert.Equal("Verdict: build it.", answer.Reply);
        Assert.Equal("claude-fable-5-2", answer.Model);
        Assert.Equal(ChildState.Idle, child.State);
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
        child.Confirmed("PROBE3-OK x7q3", "gpt-6-luna");
        Assert.False(child.EndPending);
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, turn, "PROBE3-OK x7q3", Model: "gpt-6-luna"), child.Answer(turn));
    }

    [Fact]
    public void ADoneReportedBeforeATurnBegan_SaysNothingAboutIt()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        child.Begin();
        child.Reported(ProgramState.Working);
        child.Confirmed("one");
        child.Reported(ProgramState.Done);
        child.Begin();
        Assert.False(child.EndPending);
        Assert.Equal(ChildState.Starting, child.State);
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
        child.StopHook("Confirmed.", null);
        Assert.Equal(WaitAnswer.Done, child.Answer(turn).Status);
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
        child.StopHook("An answer to the user.", null);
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
        child.StopHook("done", null);
        _now += ChildTurns.AssistGrace + TimeSpan.FromSeconds(1);
        Assert.Equal(InputOutcome.TakeOver, child.UserInput());
    }

    [Fact]
    public void ADoneTurnStaysTheLeads_EvenAfterATakeover()
    {
        var child = New();
        var turn = child.Begin();
        child.StopHook("finished first", null);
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
        child.StopHook("ok", null);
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
        child.StopHook("the reply", null);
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
        child.StopHook("Allowed and done.", null);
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
}
