using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Consult;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Whose a key into a sub-agent is: the answer to a prompt of its own, which leaves the lead in control, or the user stepping in.</summary>
public sealed class PromptOwnershipTests
{
    private DateTimeOffset _now = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);

    private const string Blocked = "\u001b]7501;state=blocked:kind=permission\u0007", Working = "\u001b]7501;state=working\u0007";
    private static TerminalInput Key(string data) => new(data, FromUser: true, Enter: data == "\r");

    private ChildTurns AtWork(out string turn, TurnSignal signal = TurnSignal.StatusAndTranscript)
    {
        var child = new ChildTurns(signal, () => _now);
        turn = child.Begin(new TurnExpectation("m4n5pq"));
        child.Reported(ProgramState.Working);
        return child;
    }

    /// <summary>A pane as the window has one: what the program says goes into <see cref="Watch"/> at once, and to the turns only when <see cref="Tell"/> is called.</summary>
    private sealed class Pane(ChildTurns child, string tool = "claude", long run = 1, string? session = "one")
    {
        private readonly UserSubmissions _line = new(tool, () => null);
        /// <summary>The lines that counted as the user's own, as the window notes them for its team calls.</summary>
        public List<DraftSubmit> Own { get; } = [];
        public PaneProof Proof { get; } = Began(tool);
        private static PaneProof Began(string tool) { var proof = new PaneProof(); proof.Began(tool, "one", DateTimeOffset.MinValue.AddDays(1)); return proof; }
        public OutputWatch Watch { get; } = new(ThemeCatalog.Terminal);
        public void Draw(string output) => Watch.Add(Encoding.UTF8.GetBytes(output));
        /// <summary>The newest report reaches the turns, or an older one that waited.</summary>
        public void Tell(PromptSnapshot? said = null) => child.Reported((said ?? Watch.Prompt).State!.Value, (said ?? Watch.Prompt).Kind, said ?? Watch.Prompt, run);

        public InputOutcome Press(string data, Func<bool>? question = null, SendStep send = SendStep.None)
        {
            var input = Key(data);
            var key = new UserKey(_line.MayAnswer(input) && send == SendStep.None, Watch.Prompt, run, session);
            var outcome = child.UserInput(key, question);
            var submitted = _line.Feed(input, key.Waits == true || outcome == InputOutcome.BlockedAssist && key.MayAnswer);
            if (input.Enter)
                child.UserEntered(key, outcome, submitted, () => key.Waits == true || question?.Invoke() == true, () =>
                {
                    Proof.Entered(submitted, key.Waits == true, DateTimeOffset.MaxValue);
                    Own.Add(submitted);
                });
            return outcome;
        }
    }

    // ---- what the program said, from any thread ----

    [Fact]
    public void Snapshot_IsOfTheProgramsOwnReports_AndNumbersEachPrompt()
    {
        var watch = new OutputWatch(ThemeCatalog.Terminal);
        void Draw(string output) => watch.Add(Encoding.UTF8.GetBytes(output));
        Assert.Equal((0L, false, null), (watch.Prompt.Version, watch.Waits, new UserKey(Prompt: watch.Prompt).Waits));
        Draw(Blocked);
        var first = watch.Prompt;
        Assert.Equal((1L, 1L, true, "permission"), (first.Version, first.Prompt, first.Waits, first.Kind));
        // Said again it is the same prompt; a part of its work says nothing of it.
        Draw(Blocked + "\u001b]7501;state=working:id=build\u0007");
        Assert.Equal((2L, 1L, true), (watch.Prompt.Version, watch.Prompt.Prompt, watch.Waits));
        Draw(Working);
        Assert.Equal((1L, false, null), (watch.Prompt.Prompt, watch.Waits, watch.Prompt.Kind));
        Draw(Blocked);
        Assert.Equal((2L, true), (watch.Prompt.Prompt, watch.Waits));
        // One taken before does not change.
        Assert.Equal(1L, first.Prompt);
    }

    [Theory]
    [InlineData("\r", true)]
    [InlineData("y", true)]
    [InlineData("N", true)]
    [InlineData("2", true)]
    [InlineData("\u001b[A", true)]
    [InlineData("\u001bOB", true)]
    [InlineData("\u001b", false)]
    [InlineData("a", false)]
    [InlineData("yes", false)]
    [InlineData("\t", false)]
    [InlineData("\u0003", false)]
    public void MayAnswer_IsAKeyPromptsAreAnsweredWith(string data, bool may)
    {
        Assert.Equal(may, Key(data).MayAnswer);
        Assert.False((Key(data) with { Source = InputSource.Paste }).MayAnswer);
        Assert.False((Key(data) with { FromUser = false }).MayAnswer);
    }

    [Fact]
    public void MayAnswer_IsNoLetterInTheMiddleOfALine()
    {
        var line = new UserSubmissions("claude", () => null);
        Assert.True(line.MayAnswer(Key("y")));
        line.Feed(Key("y"));
        Assert.True(line.MayAnswer(Key("\r")));
        Assert.False(line.MayAnswer(Key("n")));
        line.Feed(Key("e"));
        Assert.False(line.MayAnswer(Key("\r")));
    }

    // ---- the race ----

    [Theory]
    [InlineData("claude", TurnSignal.StopHook)]
    [InlineData("codex", TurnSignal.StatusAndTranscript)]
    [InlineData("agy", TurnSignal.StatusAndTranscript)]
    [InlineData("opencode", TurnSignal.StatusAndTranscript)]
    [InlineData("grok", TurnSignal.StatusAndTranscript)]
    public void AKeyAtAPromptTheWindowWasNotToldOfYet_IsItsAnswer(string tool, TurnSignal signal)
    {
        var child = AtWork(out var turn, signal);
        var pane = new Pane(child, tool);
        pane.Draw(Working);
        pane.Draw(Blocked);
        // The turns still have it at work: the report waits behind the key.
        Assert.Equal(ChildState.Working, child.State);
        Assert.Equal(InputOutcome.BlockedAssist, pane.Press("y"));
        Assert.Equal(InputOutcome.BlockedAssist, pane.Press("\r"));
        pane.Tell();
        pane.Draw(Working);
        pane.Tell();
        Assert.Equal((ChildControl.Lead, WaitAnswer.StillWorking), (child.Control, child.Answer(turn).Status));
        Assert.Empty(child.Submitted());
    }

    [Fact]
    public void AnAnswerOfManyKeys_MayTakeLongerThanTheGrace()
    {
        var child = AtWork(out var turn);
        var pane = new Pane(child);
        pane.Draw(Blocked);
        pane.Tell();
        foreach (var data in new[] { "\u001b[B", "\u001b[B", "u", "s", "e", " ", "t", "a", "b", "s", "\r" })
        {
            Assert.Equal(InputOutcome.BlockedAssist, pane.Press(data));
            _now += TimeSpan.FromSeconds(2);
        }
        pane.Draw(Working);
        pane.Tell();
        // The grace is of the last key at the prompt, and keys after it do not renew it.
        _now -= TimeSpan.FromSeconds(1);
        Assert.Equal(InputOutcome.BlockedAssist, pane.Press("\u001b[B"));
        Assert.Equal(ChildControl.Lead, child.Control);
        _now += TimeSpan.FromSeconds(3);
        Assert.Equal(InputOutcome.TakeOver, pane.Press("x"));
        Assert.Equal(WaitAnswer.TakenOver, child.Answer(turn).Status);
    }

    [Fact]
    public void TheGraceOfOneAnswer_IsNoneInAnotherTurnConversationOrRun()
    {
        foreach (var other in new[] { new UserKey(true, Run: 2, Session: "one"), new UserKey(true, Run: 1, Session: "two"), new UserKey(true, new PromptSnapshot(3, 2, ProgramState.Working), Run: 1, Session: "one") })
        {
            var child = AtWork(out _);
            child.Reported(ProgramState.Blocked, "permission");
            Assert.Equal(InputOutcome.BlockedAssist, child.UserInput(new UserKey(true, Run: 1, Session: "one")));
            child.Reported(ProgramState.Working);
            Assert.Equal(InputOutcome.BlockedAssist, child.UserInput(new UserKey(true, Run: 1, Session: "one")));
            // No answer to that prompt: looked into as any key with no prompt known.
            Assert.Equal(InputOutcome.Unsure, child.UserInput(other));
        }
        var next = AtWork(out var first);
        next.Reported(ProgramState.Blocked, "permission");
        next.UserInput();
        next.Reported(ProgramState.Working);
        next.Reported(ProgramState.Idle);
        Assert.True(next.TryConfirm(first, next.EndGeneration, "Done."));
        next.Begin(new TurnExpectation("q2w3e4"));
        next.Reported(ProgramState.Working);
        Assert.Equal(InputOutcome.TakeOver, next.UserInput());
    }

    // ---- no prompt known ----

    [Theory]
    [InlineData("\r")]
    [InlineData("y")]
    [InlineData("1")]
    [InlineData("\u001b[A")]
    public void AKeyThatMayAnswer_WithNoPromptKnown_WaitsForOne_AndIsItsAnswer(string data)
    {
        var child = AtWork(out var turn);
        var pane = new Pane(child);
        Assert.Equal(InputOutcome.Unsure, pane.Press(data));
        Assert.Equal((ChildControl.Lead, InputOutcome.Unsure), (child.Control, child.SettleUnsure()));
        _now += TimeSpan.FromSeconds(1);
        pane.Draw(Blocked);
        pane.Tell();
        Assert.Null(child.SettleUnsure());
        _now += TimeSpan.FromMinutes(1);
        Assert.Null(child.SettleUnsure());
        Assert.Equal((ChildControl.Lead, WaitAnswer.Blocked), (child.Control, child.Answer(turn).Status));
    }

    [Fact]
    public void AKeyThatMayAnswer_WithNoPromptFound_TakesOver_AsOfThatKey()
    {
        var child = AtWork(out var turn);
        var pane = new Pane(child);
        var pressed = _now;
        Assert.Equal(InputOutcome.Unsure, pane.Press("1"));
        Assert.Equal(InputOutcome.Unsure, pane.Press("\r"));
        Assert.Empty(child.Submitted());
        _now += ChildTurns.UnsureGrace;
        Assert.Equal(InputOutcome.TakeOver, child.SettleUnsure());
        Assert.Equal((ChildControl.User, WaitAnswer.TakenOver, pressed), (child.Control, child.Answer(turn).Status, child.Turns[^1].EndedAt!.Value));
        // The line went to the agent while it was theirs: a request of their own.
        Assert.Single(child.Submitted());
        Assert.Equal([DraftSubmit.Text], pane.Own);
        Assert.False(pane.Proof.Holds("one"));
        Assert.Null(child.SettleUnsure());
        // Theirs until they hand it back, whatever prompt comes.
        child.Reported(ProgramState.Blocked, "permission");
        Assert.Equal(ChildControl.User, child.Control);
    }

    [Fact]
    public void AQuestionOnlyTheTranscriptShows_FoundWhileTheKeyWaits_WasAnswered()
    {
        // As for an agent in WSL, whose transcript is read there every so often: the first look has no question yet.
        var child = AtWork(out _);
        var pane = new Pane(child, "codex");
        Assert.Equal(InputOutcome.Unsure, pane.Press("2", () => false));
        Assert.Equal(InputOutcome.Unsure, pane.Press("\r", () => false));
        _now += TimeSpan.FromSeconds(2);
        Assert.Equal(InputOutcome.BlockedAssist, child.SettleUnsure(asked: true));
        Assert.Equal(ChildControl.Lead, child.Control);
        Assert.Empty(child.Submitted());
        // Nor does the pane count as having gone on to another conversation, on which the next team call would be refused.
        Assert.Empty(pane.Own);
        Assert.True(pane.Proof.Holds("one"));
    }

    /// <summary>The records of a question an agent asks, of its answer, and of its being dropped without one.</summary>
    private static (string Asks, string Answered, string Dropped) Question(string tool, DateTimeOffset asked, DateTimeOffset over)
    {
        static string Line(object record) => JsonSerializer.Serialize(record) + "\n";
        string At(DateTimeOffset at) => at.UtcDateTime.ToString(tool == "agy" ? "yyyy-MM-ddTHH:mm:ssZ" : "yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        return tool switch
        {
            "claude" => (Line(new { type = "assistant", timestamp = At(asked), message = new { id = "m1", role = "assistant", content = new[] { new { type = "tool_use", id = "toolu_1", name = "AskUserQuestion", input = new { } } } } }),
                Line(new { type = "user", timestamp = At(over), message = new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = "toolu_1", content = "Both" } } } }),
                Line(new { type = "user", timestamp = At(over), message = new { role = "user", content = new[] { new { type = "text", text = "[Request interrupted by user for tool use]" } } } })),
            "codex" => (Line(new { timestamp = At(asked), type = "response_item", payload = new { type = "function_call", name = "request_user_input_async", call_id = "call_1", arguments = "{}" } }),
                Line(new { timestamp = At(over), type = "event_msg", payload = new { type = "user_message", message = "<send_user_message_question_reply>\n[{\"answer\":\"Both\"}]" } }),
                Line(new { timestamp = At(over), type = "event_msg", payload = new { type = "turn_aborted" } })),
            _ => (Line(new { source = "MODEL", type = "PLANNER_RESPONSE", created_at = At(asked), content = "", tool_calls = new[] { new { name = "ask_question" } } }),
                Line(new { source = "MODEL", type = "GENERIC", created_at = At(over), content = "Both" }),
                Line(new { source = "USER_EXPLICIT", type = "USER_INPUT", created_at = At(over), content = "Something else" }))
        };
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    public void AQuestionPutAndAnsweredBetweenTwoLooks_TookTheKey(string tool)
    {
        var path = Path.GetTempFileName();
        try
        {
            QuestionRead Read(ChildTurns of) => TranscriptTail.QuestionsFor(tool, new(path), of.Current!);
            foreach (var answered in new[] { true, false })
            {
                File.WriteAllText(path, "");
                var child = AtWork(out var turn);
                var pane = new Pane(child, tool);
                // The last look, with nothing there yet.
                var seen = Read(child);
                Assert.Equal(((bool?)false, 0), (seen.Open, seen.Answered.Count));
                // It comes up right after that, and is answered at once.
                var asked = _now += TimeSpan.FromMilliseconds(300);
                _now += TimeSpan.FromMilliseconds(900);
                Assert.Equal(InputOutcome.Unsure, pane.Press("1", () => seen.Open == true));
                Assert.Equal(InputOutcome.Unsure, pane.Press("\r", () => seen.Open == true));
                var key = child.UnsureSince!.Value;
                var (asks, answer, dropped) = Question(tool, asked, _now += TimeSpan.FromMilliseconds(200));
                File.AppendAllText(path, asks + (answered ? answer : dropped));
                _now += TimeSpan.FromMilliseconds(600);
                // The next look: it is not open any more.
                seen = Read(child);
                Assert.Equal(((bool?)false, answered), (seen.Open, seen.TookKeyAt(key)));
                Assert.Equal(answered ? InputOutcome.BlockedAssist : InputOutcome.Unsure, child.SettleUnsure(seen.TookKeyAt(key), key));
                _now += ChildTurns.UnsureGrace;
                // One that was dropped was answered by nobody.
                Assert.Equal(answered ? (InputOutcome?)null : InputOutcome.TakeOver, child.SettleUnsure(seen.TookKeyAt(key), key));
                Assert.Equal((answered ? ChildControl.Lead : ChildControl.User, answered ? 0 : 1), (child.Control, pane.Own.Count));
                if (answered) Assert.True(pane.Proof.Holds("one"));
                Assert.Equal(answered ? WaitAnswer.StillWorking : WaitAnswer.TakenOver, child.Answer(turn).Status);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AQuestionAnsweredBeforeTheKey_OrPutAfterIt_DidNotTakeIt()
    {
        var question = new AnsweredQuestion(_now, _now.AddSeconds(10));
        Assert.Equal([false, true, true, true, false], new[] { -5, 0, 5, 10, 15 }.Select(at => question.OpenAt(_now.AddSeconds(at))));
        // One found for another key than the one that waits now says nothing of this one.
        var child = AtWork(out _);
        new Pane(child).Press("1");
        Assert.Equal(InputOutcome.Unsure, child.SettleUnsure(asked: true, _now.AddSeconds(-1)));
        Assert.Equal(InputOutcome.BlockedAssist, child.SettleUnsure(asked: true, _now));
        Assert.Null(child.UnsureSince);
    }

    [Theory]
    [InlineData("report")]
    [InlineData("question")]
    [InlineData("upgrade")]
    [InlineData("next key")]
    public void APromptFoundInAnotherConversation_DoesNotSettleAKeyOfTheOneBefore(string found)
    {
        foreach (var moved in new[] { false, true })
        {
            var session = "one";
            var child = AtWork(out var turn);
            child.Conversation = () => session;
            var pane = new Pane(child);
            Assert.Equal(InputOutcome.Unsure, pane.Press("1"));
            // The same run and the same turn, and the pane has gone on to another conversation.
            if (moved) session = "two";
            pane.Draw(Blocked);
            if (found == "report") pane.Tell();
            else if (found == "question") child.SettleUnsure(asked: true);
            else if (found == "upgrade") Assert.True(child.UpgradeShown(turn, child.EndGeneration, 1));
            else
            {
                pane.Draw(Working);
                pane.Press("\r");
            }
            Assert.Equal(moved, child.UnsureSince is not null);
            _now += ChildTurns.UnsureGrace;
            Assert.Equal(moved ? InputOutcome.TakeOver : (InputOutcome?)null, child.SettleUnsure());
            Assert.Equal(moved ? ChildControl.User : ChildControl.Lead, child.Control);
        }
        // One that is not known yet, on either side, is no other.
        var starting = AtWork(out _);
        string? named = null;
        starting.Conversation = () => named;
        new Pane(starting).Press("1");
        Assert.Equal(InputOutcome.BlockedAssist, starting.SettleUnsure(asked: true));
        named = "one";
        var unnamed = new Pane(starting, session: null);
        _now += TimeSpan.FromMinutes(1);
        Assert.Equal(InputOutcome.Unsure, unnamed.Press("1"));
        Assert.Equal(InputOutcome.BlockedAssist, starting.SettleUnsure(asked: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAnswerToAPromptStillOpenInAnotherConversation_LosesNoKeyOfTheOneBefore(bool told)
    {
        foreach (var moved in new[] { false, true })
        {
            var session = "one";
            var child = AtWork(out _);
            child.Conversation = () => session;
            var before = new Pane(child);
            var key = _now;
            Assert.Equal(InputOutcome.Unsure, before.Press("1"));
            Assert.Equal(InputOutcome.Unsure, before.Press("\r"));
            if (moved) session = "two";
            var there = new Pane(child, session: session);
            _now += TimeSpan.FromSeconds(1);
            there.Draw(Blocked);
            if (told) there.Tell();
            // The prompt there is answered as any is, and stays open for now.
            Assert.Equal(InputOutcome.BlockedAssist, there.Press("y"));
            Assert.Equal(InputOutcome.BlockedAssist, there.Press("\r"));
            Assert.Equal(moved ? key : (DateTimeOffset?)null, child.UnsureSince);
            Assert.Equal(ChildControl.Lead, child.Control);
            // What was sent before is settled for itself: with no prompt found for it, it was the user's own request.
            _now = key + ChildTurns.UnsureGrace;
            Assert.Equal(moved ? InputOutcome.TakeOver : (InputOutcome?)null, child.SettleUnsure());
            Assert.Equal((moved ? ChildControl.User : ChildControl.Lead, moved ? 1 : 0, 0), (child.Control, before.Own.Count, there.Own.Count));
        }
    }

    [Fact]
    public void AnUpgradePromptOnlyTheScreenShows_AnsweredWithADigitAndEnter_SubmitsNothing()
    {
        var child = AtWork(out var turn);
        var pane = new Pane(child, "agy");
        Assert.Equal(InputOutcome.BlockedAssist, pane.Press("1", () => true));
        // It is gone with the digit, and the Enter comes after.
        Assert.Equal(InputOutcome.BlockedAssist, pane.Press("\r", () => false));
        Assert.True(child.UpgradeShown(turn, child.EndGeneration, 1));
        Assert.Equal(InputOutcome.BlockedAssist, pane.Press("2"));
        Assert.Equal(InputOutcome.BlockedAssist, pane.Press("\r"));
        Assert.Equal((ChildControl.Lead, 0, 0, true), (child.Control, child.Submitted().Count, pane.Own.Count, pane.Proof.Holds("one")));
    }

    [Fact]
    public void AReportOfAPromptFromBeforeTheKey_DoesNotSettleIt()
    {
        var child = AtWork(out _);
        var pane = new Pane(child);
        pane.Draw(Blocked);
        var old = pane.Watch.Prompt;
        pane.Draw(Working);
        Assert.Equal(InputOutcome.Unsure, pane.Press("1"));
        // The report of the prompt that was put away before the key comes only now.
        pane.Tell(old);
        Assert.Equal(InputOutcome.Unsure, child.SettleUnsure());
        pane.Tell();
        _now += ChildTurns.UnsureGrace;
        Assert.Equal((InputOutcome.TakeOver, ChildControl.User), (child.SettleUnsure(), child.Control));
    }

    [Fact]
    public void APromptOfAnotherRun_DoesNotSettleAKey()
    {
        var child = AtWork(out _);
        Assert.Equal(InputOutcome.Unsure, new Pane(child).Press("1"));
        var other = new Pane(child, run: 2);
        other.Draw(Blocked);
        other.Tell();
        Assert.Equal(InputOutcome.Unsure, child.SettleUnsure());
    }

    [Fact]
    public void APromptThatCameAndWentBetweenTwoKeys_WasAnsweredByBoth()
    {
        var child = AtWork(out _);
        var pane = new Pane(child);
        Assert.Equal(InputOutcome.Unsure, pane.Press("1"));
        pane.Draw(Blocked);
        pane.Draw(Working);
        Assert.Equal(InputOutcome.BlockedAssist, pane.Press("\r"));
        Assert.Null(child.SettleUnsure());
        Assert.Equal((ChildControl.Lead, 0), (child.Control, pane.Own.Count));
    }

    // ---- after the prompt ----

    [Theory]
    [InlineData("a")]
    [InlineData("\u001b")]
    [InlineData("\u0003")]
    [InlineData("please stop")]
    public void TypingAfterThePromptIsGone_TakesOver_WithinTheGraceToo(string data)
    {
        foreach (var told in new[] { true, false })
        {
            var child = AtWork(out _);
            var pane = new Pane(child);
            pane.Draw(Blocked);
            pane.Tell();
            Assert.Equal(InputOutcome.BlockedAssist, pane.Press("y"));
            pane.Draw(Working);
            // Whether or not the window has heard that it is gone.
            if (told) pane.Tell();
            Assert.Equal(InputOutcome.BlockedAssist, pane.Press("\r"));
            Assert.Equal((InputOutcome.TakeOver, ChildControl.User), (pane.Press(data), child.Control));
        }
    }

    [Fact]
    public void AnAnswerToAPromptTheWindowStillShows_IsNoTakeover()
    {
        var child = AtWork(out _);
        var pane = new Pane(child);
        pane.Draw(Blocked);
        pane.Tell();
        pane.Draw(Working);
        Assert.Equal(ChildState.Blocked, child.State);
        Assert.Equal(InputOutcome.BlockedAssist, pane.Press("1"));
        // With another prompt come and gone since, it is not known which it was for.
        var later = AtWork(out _);
        var second = new Pane(later);
        second.Draw(Blocked);
        second.Tell();
        second.Draw(Working + Blocked + Working);
        Assert.Equal(InputOutcome.Unsure, second.Press("1"));
        Assert.Equal(ChildControl.Lead, later.Control);
    }

    // ---- a turn that ends first ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATurnThatEndsBeforeAKeyIsSettled_LeavesTheSubAgentToTheUser_AndSaysSo(bool entered)
    {
        var child = AtWork(out var turn);
        var pane = new Pane(child);
        Assert.Equal(InputOutcome.Unsure, pane.Press("1"));
        if (entered) Assert.Equal(InputOutcome.Unsure, pane.Press("\r"));
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "Done."));
        // The lead still has its result.
        Assert.Equal((ChildControl.User, WaitAnswer.Done), (child.Control, child.Answer(turn).Status));
        Assert.Equal(entered ? 1 : 0, pane.Own.Count);
        Assert.Equal(InputOutcome.TakeOver, child.SettleUnsure());
        Assert.Null(child.SettleUnsure());
    }

    // ---- a message on its way ----

    [Fact]
    public void AMessageWhoseEnterAPromptKeptBack_IsNoTurn_AndThePromptIsTheSubAgentsOwn()
    {
        var child = AtWork(out var first);
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(first, child.EndGeneration, "Done."));
        var turn = child.Begin(new TurnExpectation("q2w3e4"));
        child.Reported(ProgramState.Blocked, "permission");
        // Of an Enter that may have gone, the prompt is a sign that it did.
        Assert.False(child.Withdraw(turn));
        Assert.True(child.Withdraw(turn, unwritten: true));
        Assert.DoesNotContain(child.Turns, known => known.Id == turn);
        Assert.True(child.Current is { Self: true, Status: TurnStatus.Blocked, BlockedKind: "permission" });
        Assert.Equal((ChildState.Blocked, ChildControl.Lead), (child.State, child.Control));
    }

    [Fact]
    public void KeysFoundToBeAnAnswer_AreInNoLine()
    {
        var line = new UserSubmissions("claude", () => null);
        line.Feed(Key("1"));
        Assert.False(line.MayAnswer(Key("y")));
        line.Answered();
        Assert.True(line.MayAnswer(Key("y")));
        Assert.Equal(DraftSubmit.Empty, line.Feed(Key("\r")));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("\u001b")]
    [InlineData("\u0003")]
    [InlineData("please stop")]
    public void AnythingElse_AtWork_TakesOverAtOnce(string data)
    {
        var child = AtWork(out var turn);
        Assert.Equal(InputOutcome.TakeOver, new Pane(child).Press(data));
        Assert.Equal((ChildControl.User, WaitAnswer.TakenOver), (child.Control, child.Answer(turn).Status));
    }

    [Fact]
    public void AWordThatBeginsLikeAnAnswer_TakesOverAtItsNextLetter()
    {
        var child = AtWork(out _);
        var pane = new Pane(child);
        Assert.Equal(InputOutcome.Unsure, pane.Press("n"));
        Assert.Equal(InputOutcome.TakeOver, pane.Press("o"));
        Assert.Equal(ChildControl.User, child.Control);
        // Never handed back by itself.
        pane.Draw(Blocked);
        pane.Tell();
        Assert.Equal(InputOutcome.AlreadyUser, pane.Press("y"));
        Assert.Null(child.SettleUnsure());
        Assert.Equal(ChildControl.User, child.Control);
    }

    [Fact]
    public void AKeyDuringASend_OrIntoASubAgentAtRest_IsNotWaitedOn()
    {
        var child = AtWork(out _);
        Assert.Equal(InputOutcome.TakeOver, new Pane(child).Press("y", send: SendStep.Typed));
        var idle = AtWork(out var turn);
        idle.Reported(ProgramState.Idle);
        Assert.True(idle.TryConfirm(turn, idle.EndGeneration, "Done."));
        Assert.Equal(InputOutcome.TakeOver, new Pane(idle).Press("y"));
    }

    [Fact]
    public void AnExplicitTakeover_WhileAKeyWaits_IsTheUsers()
    {
        var child = AtWork(out _);
        new Pane(child).Press("y");
        child.TakeOver();
        Assert.Null(child.SettleUnsure(asked: true));
        Assert.Equal(ChildControl.User, child.Control);
    }
}
