using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// Turn outcomes for every agent: turns a sub-agent begins on its own, hand-back after a takeover, failed turns, turns ended by
/// the lead or the user, and the send cap and per-plan budget that hold back spawn and send.
/// </summary>
public sealed class TurnOutcomesTests
{
    private DateTimeOffset _now = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
    private static readonly TeamCaller Lead = new("lead", "claude", IsChild: false, DirectOn: true);

    private ChildTurns New(TurnSignal signal = TurnSignal.StopHook) => new(signal, () => _now);

    private static string Request(string marker, string message = "Review the parser.") => TeamText.FollowUp("Claude Code (lead)", message, marker);

    // ---- Turns of the sub-agent's own ----

    [Fact]
    public void StatusAgent_WorkAfterItsTurnEnded_IsATurnOfItsOwn_NamedByTheEarlierAnswer()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var first = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(first, child.EndGeneration, "First reply."));
        Assert.Equal(WaitAnswer.Done, child.Answer(first).Status);
        Assert.Empty(child.PendingTurns);

        child.Reported(ProgramState.Working);
        var own = child.Current!;
        Assert.Equal(("turn_2", true, first), (own.Id, own.Self, own.Follows));
        Assert.Equal(ChildState.Working, child.State);
        var pending = Assert.Single(child.PendingTurns);
        Assert.Equal(("turn_2", WaitAnswer.StillWorking), (pending.Turn.Id, pending.Status));
        // The answer the lead already had stays done, and now names the later turn.
        var again = child.Answer(first);
        Assert.Equal((WaitAnswer.Done, "First reply.", "turn_2"), (again.Status, again.Reply, again.LaterTurn));
        Assert.Contains("call wait with turn_2", TeamProtocol.WaitJson(again, child.Control)["next"]!.GetValue<string>());
        Assert.Equal("turn_2", TeamProtocol.WaitJson(again, child.Control)["later_turn"]!.GetValue<string>());

        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm("turn_2", child.EndGeneration, "Found more on my own."));
        Assert.Equal((WaitAnswer.Done, "Found more on my own."), (child.Answer("turn_2").Status, child.Answer("turn_2").Reply));
        Assert.Equal(ChildState.Idle, child.State);
    }

    [Fact]
    public void StatusAgent_TheSameReportAgain_IsNoNewTurn()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "Reply."));
        child.Reported(ProgramState.Idle);
        Assert.Single(child.Turns);
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Working);
        Assert.Equal(2, child.Turns.Count);
    }

    [Fact]
    public void ATurnOfItsOwnWithNoNewReply_EndsVoid_AndLeavesNothingPending()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var first = child.Begin();
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(first, child.EndGeneration, "Reply."));
        child.Answer(first);
        // Only a turn of its own is voided, and only once its end is pending.
        Assert.False(child.TryVoid(first, child.EndGeneration));
        child.Reported(ProgramState.Working);
        Assert.False(child.TryVoid("turn_2", child.EndGeneration));
        child.Reported(ProgramState.Idle);
        var stale = child.EndGeneration - 1;
        Assert.False(child.TryVoid("turn_2", stale));
        Assert.True(child.TryVoid("turn_2", child.EndGeneration));
        Assert.Equal(TurnStatus.Void, child.Current!.Status);
        Assert.Empty(child.PendingTurns);
        Assert.Null(child.Answer(first).LaterTurn);
        Assert.Equal((WaitAnswer.Interrupted, WaitAnswer.NoReply), (child.Answer("turn_2").Status, child.Answer("turn_2").Kind));
        Assert.Equal(ChildPending.None, child.Pending);
        // A void turn is no turn to follow: new work after it is a turn of its own again.
        child.Reported(ProgramState.Working);
        Assert.Equal(("turn_3", "turn_2"), (child.Current!.Id, child.Current.Follows));
    }

    [Fact]
    public void NoTurnOfItsOwn_WhileTheUserHasIt_AfterItsUsageLimit_OrAfterItExited()
    {
        var taken = New(TurnSignal.StatusAndTranscript);
        var turn = taken.Begin();
        taken.Reported(ProgramState.Working);
        taken.Reported(ProgramState.Idle);
        Assert.True(taken.TryConfirm(turn, taken.EndGeneration, "Reply."));
        taken.TakeOver();
        taken.Reported(ProgramState.Working);
        Assert.Single(taken.Turns);

        var limited = New();
        var stopped = limited.Begin();
        Assert.True(limited.QuotaHitFired(new QuotaStop(QuotaSource.Hook, null, null), _now));
        Assert.Equal(WaitAnswer.Quota, limited.Answer(stopped).Status);
        _now += TimeSpan.FromSeconds(5);
        limited.StopHookFired(_now);
        Assert.Single(limited.Turns);

        var gone = New(TurnSignal.StatusAndTranscript);
        gone.Begin();
        gone.Exited();
        gone.Reported(ProgramState.Working);
        Assert.Single(gone.Turns);
    }

    [Fact]
    public void Claude_AStopAfterTheTurnEnded_IsADoneTurnOfItsOwn_OrVoidWithNothingNew()
    {
        var child = New();
        var first = child.Begin();
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "First reply.", "claude-fable-5-2"));
        Assert.Equal("First reply.", child.Answer(first).Reply);

        _now += TimeSpan.FromMinutes(2);
        child.StopHookFired(_now, background: true);
        Assert.True(child.ShowOver(true, child.EndGeneration, _now));
        Assert.True(child.TryConfirm(child.Current!.Id, "The background build finished: green."));
        var own = child.Current!;
        Assert.Equal(("turn_2", TurnStatus.Done, true, first), (own.Id, own.Status, own.Self, own.Follows));
        Assert.Equal(first, Assert.Single(child.PendingTurns).Turn.Follows);
        var answer = child.Answer("turn_2");
        Assert.Equal((WaitAnswer.Done, "The background build finished: green.", true), (answer.Status, answer.Reply, answer.MoreExpected));
        Assert.Equal("turn_2", child.Answer(first).LaterTurn);
        Assert.Equal(ChildState.Idle, child.State);

        // No new transcript reply after this Stop: void, and nothing pending.
        _now += TimeSpan.FromSeconds(30);
        child.StopHookFired(_now);
        Assert.True(child.EndPending);
        Assert.Null(child.Current!.Reply);
        Assert.True(child.TryVoid(child.Current.Id, child.EndGeneration));
        Assert.Equal(TurnStatus.Void, child.Current!.Status);
        Assert.Empty(child.PendingTurns);
        Assert.Equal("turn_2", child.Answer(first).LaterTurn);

        // A late Stop of a turn that already ended, fired before it ended, is no new turn.
        child.StopHookFired(_now - TimeSpan.FromMinutes(10));
        Assert.Equal(3, child.Turns.Count);
    }

    [Fact]
    public void Claude_BackgroundWorkStillRunning_IsAHintOnly()
    {
        var child = New();
        var turn = child.Begin();
        child.StopHookFired(_now, background: true);
        Assert.True(child.ShowOver(true, child.EndGeneration, _now));
        Assert.True(child.TryConfirm(child.Current!.Id, "Started the long test run in the background."));
        var answer = child.Answer(turn);
        Assert.Equal((WaitAnswer.Done, true), (answer.Status, answer.MoreExpected));
        var json = TeamProtocol.WaitJson(answer, child.Control);
        Assert.True(json["more_expected"]!.GetValue<bool>());
        Assert.Contains("pending_turns", json["next"]!.GetValue<string>());
        // Done stays done: the hint changes neither the status nor the reply.
        Assert.Equal(answer, child.Answer(turn));
        Assert.Null(TeamProtocol.WaitJson(new WaitAnswer(WaitAnswer.Done, turn, "Reply."), ChildControl.Lead)["more_expected"]);
    }

    [Fact]
    public void Claude_AMarkedTurnConfirmedAfterABackgroundStop_CarriesTheHint()
    {
        var child = New();
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.StopHookFired(_now, background: true);
        Assert.True(child.EndPending);
        Assert.True(child.ShowOver(true, child.EndGeneration, _now));
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "Reply."));
        Assert.True(child.Answer(turn).MoreExpected);
    }

    [Fact]
    public void PendingTurns_HoldTurnsWithAnAnswerNoWaitHasGiven_UntilAWaitGivesIt()
    {
        var child = New();
        var turn = child.Begin();
        Assert.Equal(WaitAnswer.StillWorking, Assert.Single(child.PendingTurns).Status);
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "Reply."));
        Assert.Equal(WaitAnswer.Done, Assert.Single(child.PendingTurns).Status);
        // Reading the list collects nothing.
        Assert.Single(child.PendingTurns);
        child.Answer(turn);
        Assert.Empty(child.PendingTurns);
    }

    // ---- Hand back (option D) ----

    [Fact]
    public void HandBack_WithNoMessagesOfTheUser_IsDoneFlaggedAssisted()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.Reported(ProgramState.Working);
        child.TakeOver();
        child.HandBack();
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "Reply after the user answered a prompt."));
        var answer = child.Answer(turn);
        Assert.Equal((WaitAnswer.Done, TurnTakeover.Assisted), (answer.Status, answer.Takeover));
        var json = TeamProtocol.WaitJson(answer, child.Control);
        Assert.Equal(TurnTakeover.Assisted, json["takeover"]!.GetValue<string>());
        Assert.Null(json["user_messages"]);
    }

    [Fact]
    public void HandBack_WithMessagesOfTheUser_IsDoneFlaggedRedirected_WithThemAsContextOnly()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.Reported(ProgramState.Working);
        child.TakeOver();
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
        child.UserSubmitted();
        // While the user has it, nothing ends it this way.
        Assert.False(child.TryEndRedirected(turn, child.EndGeneration, "Reply.", null, [new("user", "Skip the tests.", _now, null)], closed: true));
        child.HandBack();
        // Its end not reported yet, and the transcript not closed: it waits.
        Assert.False(child.TryEndRedirected(turn, child.EndGeneration, "Partial.", null, [new("user", "Skip the tests.", _now, null)], closed: false));
        child.Reported(ProgramState.Idle);
        Assert.False(child.TryEndRedirected(turn, child.EndGeneration - 1, "Stale.", null, [new("user", "Skip the tests.", _now, null)], closed: false));
        Assert.True(child.TryEndRedirected(turn, child.EndGeneration, "Reviewed the parser; tests skipped as asked.", "gpt-6", [new("user", "Skip the tests.", _now, null)], closed: false));

        var answer = child.Answer(turn);
        Assert.Equal((WaitAnswer.Done, TurnTakeover.Redirected), (answer.Status, answer.Takeover));
        Assert.Equal(["Skip the tests."], answer.UserMessages!);
        var json = TeamProtocol.WaitJson(answer, child.Control);
        Assert.Equal(TurnTakeover.Redirected, json["takeover"]!.GetValue<string>());
        var messages = json["user_messages"]!.AsObject();
        Assert.Equal(TeamSkill.UserMessagesNote, messages["note"]!.GetValue<string>());
        Assert.Equal("user", messages["from"]!.GetValue<string>());
        Assert.Equal("Skip the tests.", messages["messages"]![0]!.GetValue<string>());
        Assert.Equal(TeamSkill.RedirectedNext, json["next"]!.GetValue<string>());
        Assert.Contains("grant", TeamSkill.UserMessagesNote);
        Assert.Contains(TeamSkill.HandBackRule, TeamSkill.Text);
    }

    [Fact]
    public void HandBack_Redirected_ClaudeTakesNoReplyBeforeAStopAfterTheNewestMessage()
    {
        var child = New();
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.TakeOver();
        child.UserSubmitted();
        var first = _now;
        child.StopHookFired(_now);
        _now += TimeSpan.FromSeconds(10);
        child.UserSubmitted();
        child.HandBack();
        Assert.True(child.EndPending);
        var newest = _now;
        Assert.False(child.TryEndRedirected(turn, child.EndGeneration, "Reply to the first message.", null, [new("user", "One.", first, null), new("user", "Two.", newest, null)], closed: false));
        _now += TimeSpan.FromSeconds(20);
        child.StopHookFired(_now);
        Assert.True(child.TryEndRedirected(turn, child.EndGeneration, "Reply to the second message.", null, [new("user", "One.", first, null), new("user", "Two.", newest, null)], closed: false));
        Assert.Equal("Reply to the second message.", child.Answer(turn).Reply);
    }

    [Fact]
    public void HandBack_Redirected_WithNoReply_EndsInterruptedFlaggedRedirected()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.TakeOver();
        child.UserSubmitted();
        child.HandBack();
        Assert.True(child.TryEndRedirected(turn, child.EndGeneration, null, null, [new("user", "Stop that.", _now, null)], closed: true));
        var answer = child.Answer(turn);
        Assert.Equal((WaitAnswer.Interrupted, TurnTakeover.Redirected), (answer.Status, answer.Takeover));
        Assert.StartsWith("The user sent the sub-agent messages of their own", TeamProtocol.WaitJson(answer, child.Control)["next"]!.GetValue<string>());
    }

    [Fact]
    public void HandBack_AQuotaStopDuringTheTakeover_StaysQuota_WithNoFlag()
    {
        var child = New();
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.TakeOver();
        // Held for the hand-back, not ended while the user has it.
        Assert.True(child.QuotaHitFired(new QuotaStop(QuotaSource.Hook, null, null), _now));
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
        child.HandBack();
        Assert.True(child.TryEndAtTakeoverQuota(turn, child.EndGeneration));
        var answer = child.Answer(turn);
        Assert.Equal((WaitAnswer.Quota, null), (answer.Status, answer.Takeover));
        Assert.False(child.TryEndRedirected(turn, child.EndGeneration, "Late.", null, [new("user", "More.", _now, null)], closed: true));
    }

    [Fact]
    public void UserMessages_AreCapped_NewestKept_OldestFirst()
    {
        Assert.Equal(["3", "4", "5", "6", "7"], TurnTakeover.Cap(["1", "2", "3", "4", "5", "6", "7"]));
        var cut = Assert.Single(TurnTakeover.Cap([new string('a', 1500)]));
        Assert.Equal(TurnTakeover.MaxMessage, cut.Length);
        Assert.EndsWith("…", cut);
        var many = TurnTakeover.Cap([new string('a', 900), new string('b', 900), new string('c', 900), new string('d', 900)]);
        Assert.Equal(3, many.Count);
        Assert.StartsWith("b", many[0]);
        Assert.True(many.Sum(message => message.Length) <= TurnTakeover.MaxTotal);
        Assert.Equal(["kept"], TurnTakeover.Cap([null, " ", "kept\u001b[31m"]).Select(message => message.Replace("[31m", "")));
    }

    [Fact]
    public void AfterHandBack_Claude_CollectsTheUsersMessages_AndTheNewestReply()
    {
        var at = _now;
        TranscriptMessage[] records =
        [
            new("user", "Older request.", at, null),
            new("user", Request("m4n5pq"), at.AddSeconds(1), null),
            new("assistant", "Looking at it.", at.AddSeconds(2), "claude-fable-5-2") { UsesTool = true },
            new("user", "Skip the tests.", at.AddSeconds(3), null),
            new("assistant", "Running a check.", at.AddSeconds(4), "claude-fable-5-2") { UsesTool = true },
            new("assistant", "Parser reviewed; tests skipped.", at.AddSeconds(5), "claude-fable-5-2")
        ];
        var handed = TranscriptTail.AfterHandBack(records, "m4n5pq")!;
        Assert.Equal(["Skip the tests."], handed.UserMessages);
        Assert.Equal(("Parser reviewed; tests skipped.", "claude-fable-5-2", false, at.AddSeconds(3)), (handed.Reply, handed.Model, handed.Closed, handed.LastRequestAt));
        Assert.Null(TranscriptTail.AfterHandBack(records, "zzzzzz"));
        Assert.Empty(TranscriptTail.AfterHandBack(records[..3], "m4n5pq")!.UserMessages);
    }

    [Fact]
    public void AfterHandBack_AnEarlierReply_EndsWhereItDid_NotWithTheRequestThatWasCutOff()
    {
        TranscriptMessage[] records =
        [
            new("user", Request("m4n5pq"), _now, null) { End = 100 },
            new("assistant", "First pass done.", _now.AddSeconds(1), "gpt-6") { EndsTurn = true, End = 200 },
            new("event", "", _now.AddSeconds(2), null) { StartsTurn = true, IsUserPrompt = false, End = 250 },
            new("user", "Now check the lexer too.", _now.AddSeconds(2), null) { End = 300 },
            new("event", "", _now.AddSeconds(3), null) { Aborts = true, EndsTurn = true, IsUserPrompt = false, End = 400 }
        ];
        Assert.Equal(("First pass done.", 200L), TranscriptTail.AfterHandBack(records, "m4n5pq") is { } handed ? (handed.Reply, handed.End?.Position ?? 0) : default);
        // One that was answered ends with its answer.
        records[4] = new("assistant", "Lexer checked too.", _now.AddSeconds(3), "gpt-6") { EndsTurn = true, End = 500 };
        Assert.Equal(("Lexer checked too.", 500L), TranscriptTail.AfterHandBack(records, "m4n5pq") is { } both ? (both.Reply, both.End?.Position ?? 0) : default);
    }

    [Fact]
    public void AfterHandBack_Codex_ClosesAtEachTurnsEnd_AndKeepsAnEarlierReplyWhenTheNewestWasCutOff()
    {
        var at = _now;
        TranscriptMessage[] records =
        [
            new("user", Request("m4n5pq"), at, null),
            new("assistant", "First pass done.", at.AddSeconds(1), "gpt-6") { EndsTurn = true },
            new("event", "", at.AddSeconds(2), null) { StartsTurn = true, IsUserPrompt = false },
            new("user", "Now check the lexer too.", at.AddSeconds(2), null),
            new("assistant", "Lexer checked too.", at.AddSeconds(3), "gpt-6") { EndsTurn = true }
        ];
        var handed = TranscriptTail.AfterHandBack(records, "m4n5pq")!;
        Assert.Equal(["Now check the lexer too."], handed.UserMessages);
        Assert.Equal(("Lexer checked too.", true), (handed.Reply, handed.Closed));

        TranscriptMessage[] cut =
        [
            .. records[..4],
            new("event", "", at.AddSeconds(4), null) { Aborts = true, IsUserPrompt = false }
        ];
        var aborted = TranscriptTail.AfterHandBack(cut, "m4n5pq")!;
        Assert.Equal(("First pass done.", true), (aborted.Reply, aborted.Closed));

        // Still working on the user's message: no reply yet, and not closed.
        var open = TranscriptTail.AfterHandBack(records[..4], "m4n5pq")!;
        Assert.Equal((null, false), (open.Reply, open.Closed));
    }

    [Fact]
    public void AfterHandBack_Antigravity_PassesOnOnlyTheWordsTheUserTyped()
    {
        TranscriptMessage[] records =
        [
            new("user", "<USER_REQUEST>" + Request("m4n5pq") + "</USER_REQUEST>", _now, null),
            new("user", "<USER_REQUEST>\nUse the staging folder.\n</USER_REQUEST>\n<ADDITIONAL_METADATA>cursor 4</ADDITIONAL_METADATA>", _now.AddSeconds(1), null),
            new("assistant", "Moved to staging.", _now.AddSeconds(2), "gemini-4-neon")
        ];
        Assert.Equal(["Use the staging folder."], TranscriptTail.AfterHandBack(records, "m4n5pq", "agy")!.UserMessages);
    }

    // ---- Failed turns ----

    [Fact]
    public void Claude_AFailedTurnEndsAsError_WhileARateLimitStillEndsAtQuota()
    {
        Assert.Null(QuotaSignals.FromClaudeStopFailure("server_error"));
        Assert.NotNull(QuotaSignals.FromClaudeStopFailure("rate_limit"));

        var child = New();
        var turn = child.Begin();
        Assert.False(child.ErrorFired("server_error", _now - TimeSpan.FromMinutes(1)));
        Assert.False(child.ErrorFired("server_error", _now + TimeSpan.FromMinutes(1)));
        Assert.True(child.ErrorFired("server_error", _now));
        var answer = child.Answer(turn);
        Assert.Equal((WaitAnswer.Error, "server_error"), (answer.Status, answer.Kind));
        Assert.Equal(ChildState.Idle, child.State);
        Assert.Contains("server_error", TeamProtocol.WaitJson(answer, child.Control)["next"]!.GetValue<string>());
        // Already ended: a second report changes nothing.
        Assert.False(child.ErrorFired("overloaded", _now));
        Assert.Equal("server_error", child.Answer(turn).Kind);
    }

    [Fact]
    public void AFailureWhileTheUserHasTheSubAgent_IsTheUsersToSee()
    {
        var child = New();
        child.Begin();
        child.TakeOver();
        Assert.False(child.ErrorFired("server_error", _now));
    }

    [Fact]
    public void AFailedTurn_IsReadyForTheLead_AndInTeamComms()
    {
        var child = New();
        var turn = child.Begin();
        child.ErrorFired("authentication_failed", _now);
        Assert.Equal(ChildPending.Ready, child.Pending);
        var log = new TeamCommsLog();
        var line = Assert.Single(log.Observe("lead", "child", "Reviewer", child));
        Assert.Equal((CommsKind.TurnEnded, "Reviewer's turn failed (authentication_failed).", turn, "StopFailure hook"), (line.Kind, line.Text, line.Turn, line.Via));
        child.Answer(turn);
        Assert.Equal(ChildPending.None, child.Pending);
    }

    [Fact]
    public void ClaudeChildSettings_SendEveryStopFailureTypeToSicTerm()
    {
        var settings = JsonNode.Parse(TeamLaunch.ClaudeChildSettings(null, "sic hook stop", "sic hook stop-failure"))!;
        var failure = settings["hooks"]!["StopFailure"]![0]!.AsObject();
        Assert.False(failure.ContainsKey("matcher"));
    }

    // ---- Ending a turn that will not end on its own ----

    [Fact]
    public void End_ByTheLead_EndsAnOpenTurnWithNoReply_AndTheSubAgentTakesASendAgain()
    {
        var child = New(TurnSignal.StatusAndTranscript);
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        Assert.Equal(ChildState.Working, child.State);
        Assert.Equal(TurnEndResult.Ended, child.End(turn, byUser: false));
        var answer = child.Answer(turn);
        Assert.Equal((WaitAnswer.Interrupted, WaitAnswer.EndedByLead), (answer.Status, answer.Kind));
        Assert.Equal(ChildState.Idle, child.State);
        Assert.Contains("ended with no reply", TeamProtocol.WaitJson(answer, child.Control)["next"]!.GetValue<string>());
        Assert.Equal(TurnEndResult.NotOpen, child.End(turn, byUser: false));
        Assert.Equal("turn_2", child.Begin());
    }

    [Fact]
    public void End_ByTheLead_IsRefusedWhileTheUserHasItOrAPromptWaits_TheUserMayEndEither()
    {
        var blocked = New(TurnSignal.StatusAndTranscript);
        var turn = blocked.Begin();
        blocked.Reported(ProgramState.Blocked, "permission");
        Assert.Equal(TurnEndResult.Blocked, blocked.End(turn, byUser: false));
        Assert.Equal(TurnEndResult.Ended, blocked.End(turn, byUser: true));
        Assert.Equal(WaitAnswer.EndedByUser, blocked.Answer(turn).Kind);
        Assert.Contains("by the user", TeamProtocol.WaitJson(blocked.Answer(turn), blocked.Control)["next"]!.GetValue<string>());

        var taken = New();
        var other = taken.Begin(new TurnExpectation("m4n5pq"));
        taken.TakeOver();
        Assert.Equal(TurnEndResult.NotOpen, taken.End(other, byUser: false));
        taken.HandBack();
        Assert.Equal(TurnEndResult.Ended, taken.End(other, byUser: false));

        var older = New();
        var first = older.Begin();
        older.StopHookFired(_now);
        Assert.True(older.TryConfirm(older.Current!.Id, "Reply."));
        older.Begin();
        Assert.Equal(TurnEndResult.NotOpen, older.End(first, byUser: false));
    }

    [Fact]
    public void End_AReplyGivenAfterTheTurnWasEnded_IsATurnOfItsOwn()
    {
        var child = New();
        var turn = child.Begin(new TurnExpectation("m4n5pq"));
        Assert.Equal(TurnEndResult.Ended, child.End(turn, byUser: false));
        _now += TimeSpan.FromSeconds(5);
        child.StopHookFired(_now);
        Assert.True(child.TryConfirm(child.Current!.Id, "Finally done."));
        Assert.Equal((WaitAnswer.Interrupted, WaitAnswer.EndedByLead), (child.Answer(turn).Status, child.Answer(turn).Kind));
        Assert.Equal(("turn_2", "Finally done."), (child.Answer(turn).LaterTurn, child.Answer("turn_2").Reply));
    }

    [Fact]
    public void EndTurnPolicy_OwnChildInTheLeadsHands_NotBlockedOrExited()
    {
        Assert.True(TeamPolicy.EndTurn(true, Lead, new ChildFacts("c", "lead", ChildState.Working, ChildControl.Lead)).Allowed);
        Assert.True(TeamPolicy.EndTurn(true, Lead, new ChildFacts("c", "lead", ChildState.Starting, ChildControl.Lead)).Allowed);
        Assert.False(TeamPolicy.EndTurn(true, Lead, new ChildFacts("c", "other", ChildState.Working, ChildControl.Lead)).Allowed);
        Assert.Equal(TeamRefusal.TakenOver, TeamPolicy.EndTurn(true, Lead, new ChildFacts("c", "lead", ChildState.Working, ChildControl.User)).Reason);
        Assert.Equal(TeamRefusal.Blocked, TeamPolicy.EndTurn(true, Lead, new ChildFacts("c", "lead", ChildState.Blocked, ChildControl.Lead)).Reason);
        Assert.Equal(TeamRefusal.Exited, TeamPolicy.EndTurn(true, Lead, new ChildFacts("c", "lead", ChildState.Exited, ChildControl.Lead)).Reason);
        Assert.Equal(TeamRefusal.DirectionDisabled, TeamPolicy.EndTurn(false, Lead, new ChildFacts("c", "lead", ChildState.Working, ChildControl.Lead)).Reason);
    }

    [Fact]
    public void EndTurn_IsALeadMethod_AnMcpToolThatChanges_AndASicVerb()
    {
        Assert.Contains(TeamProtocol.EndTurn, TeamProtocol.LeadMethods);
        var tool = TeamMcpServer.Tools().Single(item => item!["name"]!.GetValue<string>() == "end_turn")!.AsObject();
        Assert.False(tool.ContainsKey("annotations"));
        Assert.Equal(["pane", "turn"], tool["inputSchema"]!["required"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Contains("end_turn", TeamSkill.Text);
        Assert.Contains("pending_turns", TeamSkill.Text);
    }

    // ---- Send cap ----

    [Fact]
    public void SendLimit_DefaultsToTwoHundred_ClampedToTenThousand()
    {
        Assert.Equal(200, new AppPreferences().TeamSendLimit);
        Assert.Equal(200, TeamLimits.From(4, 12).SendsPerHour);
        Assert.Equal(5000, TeamLimits.From(4, 12, 5000).SendsPerHour);
        Assert.Equal(10_000, TeamLimits.From(4, 12, 50_000).SendsPerHour);
        Assert.Equal(1, TeamLimits.From(4, 12, 0).SendsPerHour);
        var preferences = new AppPreferences { TeamSendLimit = 99_999 };
        TeamSettings.Normalize(preferences);
        Assert.Equal(TeamLimits.MaxSends, preferences.TeamSendLimit);
    }

    [Fact]
    public void LastHour_CountsTheSlidingHour_AndDropsOlderTimes()
    {
        List<DateTimeOffset> sends = [_now - TimeSpan.FromMinutes(61), _now - TimeSpan.FromMinutes(60), _now - TimeSpan.FromMinutes(59), _now];
        Assert.Equal(2, TeamLimits.LastHour(sends, _now));
        Assert.Equal(2, sends.Count);
    }

    [Fact]
    public void SendLimits_RefuseAtTheCap_WithAPlainMessage()
    {
        var limits = TeamLimits.From(4, 12, 60);
        Assert.True(TeamPolicy.SendLimits(limits, 59, null).Allowed);
        var refused = TeamPolicy.SendLimits(limits, 60, null);
        Assert.Equal(TeamRefusal.SendLimit, refused.Reason);
        Assert.Equal("This pane has reached its limit of 60 messages to sub-agents in the last hour. Nothing was sent.", refused.Message);
        Assert.DoesNotContain("you", refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("send_limit", TeamSkill.Text);
    }

    // ---- Budget guard ----

    private LimitWindow Window(double used, double hoursLeft = 2, double length = 5) =>
        new(used, _now + TimeSpan.FromHours(hoursLeft), TimeSpan.FromHours(length));

    private Dictionary<string, LimitReading> Readings(string plan, LimitReading reading) => new(StringComparer.Ordinal) { [plan] = reading };

    [Fact]
    public void Budget_OffByDefault_AndWithNoReading_OnlyTheCountsApply()
    {
        Assert.Empty(new AppPreferences().TeamBudgets);
        var readings = Readings("claude", new LimitReading(Window(99), null, _now));
        Assert.Null(TeamBudget.Check("claude", null, new Dictionary<string, int>(), readings, null, _now));
        Assert.Null(TeamBudget.Check("claude", null, new Dictionary<string, int> { ["claude"] = 80 }, new Dictionary<string, LimitReading>(), null, _now));
        Assert.Null(TeamBudget.Check("opencode", null, new Dictionary<string, int> { ["claude"] = 1 }, readings, null, _now, ChatGptPlan.OpenCodeProvider));
    }

    [Fact]
    public void Budget_RefusesAtOrAboveTheShare_NamingThePlanAndTheReset()
    {
        var readings = Readings("claude", new LimitReading(Window(80), Window(40, 72, 168), _now - TimeSpan.FromMinutes(5)));
        var thresholds = new Dictionary<string, int> { ["claude"] = 80 };
        var breach = TeamBudget.Check("claude", null, thresholds, readings, null, _now)!;
        Assert.Equal(("claude", null, 80.0, 80, "5h"), (breach.Plan, breach.Pool, breach.UsedPercent, breach.Threshold, breach.Window));
        Assert.Null(TeamBudget.Check("claude", null, new Dictionary<string, int> { ["claude"] = 81 }, readings, null, _now));

        var decision = TeamPolicy.SendLimits(TeamLimits.From(4, 12), 0, breach);
        Assert.Equal(TeamRefusal.BudgetLimit, decision.Reason);
        Assert.Equal("Claude usage is at 80% of its 5h window, at or above the 80% budget in Settings → SicTeams. It resets at "
            + QuotaAnswer.Iso(_now + TimeSpan.FromHours(2)) + ". Nothing was started or sent.", decision.Message);
        Assert.DoesNotContain("you", decision.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("budget_limit", TeamSkill.Text);
    }

    [Fact]
    public void Budget_TheFullestFreshWindowIsNamed()
    {
        var readings = Readings("chatgpt", new LimitReading(Window(85), Window(97, 72, 168), _now));
        var breach = TeamBudget.Check("codex", null, new Dictionary<string, int> { ["chatgpt"] = 80 }, readings, null, _now)!;
        Assert.Equal(("chatgpt", 97.0, "7d"), (breach.Plan, breach.UsedPercent, breach.Window));
        Assert.StartsWith("ChatGPT usage is at 97% of its 7d window", TeamBudget.Message(breach));
    }

    [Fact]
    public void Budget_AStaleOrResetWindowIsNoReading()
    {
        var thresholds = new Dictionary<string, int> { ["grok"] = 50 };
        // Reset since it was read.
        var reset = Readings("grok", new LimitReading(null, new LimitWindow(90, _now - TimeSpan.FromMinutes(1), TimeSpan.FromDays(7)), _now - TimeSpan.FromDays(1)));
        Assert.Null(TeamBudget.Check("grok", null, thresholds, reset, null, _now));
        // Read in an earlier window than the one it names.
        var window = Window(90);
        Assert.False(TeamBudget.Fresh(window, window.ResetsAt - window.Length - TimeSpan.FromMinutes(1), _now));
        Assert.True(TeamBudget.Fresh(window, window.ResetsAt - window.Length, _now));
        Assert.Null(TeamBudget.Check("grok", null, thresholds, Readings("grok", new LimitReading(null, window, window.ResetsAt - window.Length - TimeSpan.FromHours(1))), null, _now));
        Assert.NotNull(TeamBudget.Check("grok", null, thresholds, Readings("grok", new LimitReading(null, window, _now)), null, _now));
    }

    [Fact]
    public void Budget_Antigravity_UsesTheMatchedPoolOrTheFullestFreshPool()
    {
        var groups = new AgyQuotaGroups([new("Gemini Models", "Gemini 4 Neon, Gemini 4 Carbon", ["gemini"]), new("Claude and GPT models", "Claude Opus 5.5, GPT-6", ["3p"])], _now);
        var pools = new List<QuotaPool> { new("gemini", "Gemini Models", Window(30), null), new("3p", "Claude and GPT models", Window(92), null) };
        var readings = Readings("gemini", new LimitReading(null, null, _now, pools));
        var thresholds = new Dictionary<string, int> { ["gemini"] = 90 };
        var breach = TeamBudget.Check("agy", "Claude Opus 5.5", thresholds, readings, groups, _now)!;
        Assert.Equal(("gemini", "Claude and GPT models", 92.0), (breach.Plan, breach.Pool, breach.UsedPercent));
        Assert.StartsWith("Antigravity (Claude and GPT models) usage is at 92%", TeamBudget.Message(breach));
        Assert.Null(TeamBudget.Check("agy", "Gemini 4 Neon", thresholds, readings, groups, _now));
        pools.Add(new("expired", "Expired", Window(100, -1), null));
        pools.Add(new("other", "Other", Window(91), null));
        Assert.Equal(breach, TeamBudget.Check("agy", "unknown", thresholds, readings, groups, _now));
        Assert.Equal(breach, TeamBudget.Check("agy", "Claude Opus 5.5", thresholds, readings, null, _now));
        foreach (var id in new[] { "agy-auto", "agy-accept-edits" })
        {
            var profile = TeamProfiles.Defaults().Single(item => item.Id == id);
            var budget = TeamBudget.Check(profile.Agent, profile.Model, thresholds, readings, groups, _now);
            Assert.Equal(breach, budget);
            var folder = AppContext.BaseDirectory;
            var facts = new SpawnFacts(profile with { AllowSpawn = true }, true, folder, [folder], 0, 0, 1, Budget: budget);
            Assert.Equal(TeamRefusal.BudgetLimit, TeamPolicy.Spawn(true, new TeamLimits(), Lead, facts).Reason);
        }
        var overall = Readings("gemini", new LimitReading(Window(95), null, _now));
        Assert.Equal(95, TeamBudget.Check("agy", null, thresholds, overall, null, _now)!.UsedPercent);
    }

    [Theory]
    [InlineData("opencode", "openai", "chatgpt")]
    [InlineData("opencode", "openai-codex", "chatgpt")]
    [InlineData("opencode", "anthropic", "claude")]
    public void Budget_SharedPlansGuardSpawnsAndSends(string tool, string provider, string plan)
    {
        var thresholds = new Dictionary<string, int> { [plan] = 90 };
        var readings = Readings(plan, new LimitReading(Window(95), null, _now));
        Assert.Equal(plan, TeamBudget.PlanOf(tool, provider));
        var breach = TeamBudget.Check(tool, null, thresholds, readings, null, _now, provider);
        Assert.Equal(plan, breach!.Plan);
        Assert.Equal(TeamRefusal.BudgetLimit, TeamPolicy.SendLimits(new TeamLimits(), 0, breach).Reason);
        Assert.Equal(TeamRefusal.BudgetLimit, TeamPolicy.Budget(TeamBudget.Check(tool, provider + "/fixture", thresholds, readings, null, _now)).Reason);
        Assert.Equal(breach, TeamBudget.Check(tool, null, thresholds, readings, null, _now));
        Assert.Equal(breach, TeamBudget.Check(tool, null, thresholds, readings, null, _now, "unknown"));
        Assert.Null(TeamBudget.Check(tool, null, thresholds, readings, null, _now, plan == "claude" ? "openai-codex" : "anthropic"));
    }

    [Fact]
    public void Budget_RefusesASpawn_AfterTheCountLimits()
    {
        var profile = new TeamProfile("claude-ask", "Claude Code · Ask", "claude", ["--permission-mode", "default"], "Ask", true);
        var folder = AppContext.BaseDirectory;
        var breach = new BudgetBreach("claude", null, 95, 90, _now, "5h");
        var facts = new SpawnFacts(profile, true, folder, [folder], 0, 0, 1, "claude", Budget: breach);
        Assert.Equal(TeamRefusal.BudgetLimit, TeamPolicy.Spawn(true, TeamLimits.From(4, 12), Lead, facts).Reason);
        Assert.Equal(TeamRefusal.HourlyLimit, TeamPolicy.Spawn(true, TeamLimits.From(4, 1), Lead, facts with { SpawnsLastHour = 1 }).Reason);
        Assert.True(TeamPolicy.Spawn(true, TeamLimits.From(4, 12), Lead, facts with { Budget = null }).Allowed);
    }

    [Fact]
    public void Budget_Settings_KeepKnownPlansOnly_ClampedAndNeverOff()
    {
        Assert.Equal([("claude", "Claude"), ("chatgpt", "ChatGPT"), ("gemini", "Antigravity"), ("grok", "Grok")], TeamBudget.Plans);
        Assert.Equal((null, null, 1, 100), (TeamBudget.Clamp(0), TeamBudget.Clamp(null), TeamBudget.Clamp(1), TeamBudget.Clamp(150)));
        var clean = TeamBudget.Clean(new Dictionary<string, int> { ["claude"] = 85, ["chatgpt"] = 0, ["gemini"] = 400, ["openrouter"] = 50 });
        Assert.Equal(new Dictionary<string, int> { ["claude"] = 85, ["gemini"] = 100 }, clean);
        var preferences = new AppPreferences { TeamBudgets = new() { ["grok"] = -3, ["claude"] = 70 } };
        TeamSettings.Normalize(preferences);
        Assert.Equal(new Dictionary<string, int> { ["claude"] = 70 }, preferences.TeamBudgets);
    }

    // ---- Hints on spawn and send, and the hook's background count ----

    [Fact]
    public void StartedNext_PointsToWait_OrToTheEndOfTheTurn()
    {
        Assert.Contains("wait", TeamProtocol.StartedNext);
        Assert.Contains("When ls shows auto_wake.available: true, you may end your turn", TeamProtocol.StartedNext);
        Assert.Contains("still_working", TeamProtocol.StartedNext);
    }

    [Fact]
    public void StopReport_PassesOnOnlyHowManyBackgroundTasksRun()
    {
        var report = SicCommands.StopReport("""{"last_assistant_message":"Done.","background_tasks":[{"id":"t1","command":"secret-token run"},{"id":"t2","description":"x"}]}""", _now)!;
        Assert.Equal(2, report["background"]!.GetValue<int>());
        Assert.DoesNotContain("secret-token", report.ToJsonString());
        Assert.Null(SicCommands.StopReport("""{"last_assistant_message":"Done.","background_tasks":[]}""", _now)!["background"]);
        Assert.Null(SicCommands.StopReport("""{"last_assistant_message":"Done.","background_tasks":"many"}""", _now)!["background"]);
    }

    [Fact]
    public void TeamComms_SaysWhoEndedATurn()
    {
        Assert.Equal("Reviewer's turn_3 was ended by its lead with no reply.", TeamCommsLog.EndedWords("Reviewer", "turn_3", byUser: false));
        Assert.Equal("The sub-agent's turn_1 was ended by the user with no reply.", TeamCommsLog.EndedWords(" ", "turn_1", byUser: true));
        Assert.Equal("The sub-agent's turn failed.", TeamCommsLog.ErrorWords("", null));
    }
}
