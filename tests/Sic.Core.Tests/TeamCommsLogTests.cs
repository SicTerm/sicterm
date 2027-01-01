using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamCommsLogTests
{
    /// <summary>Whatever pane a line says it is about, it is the line of the lead it was added or restored to.</summary>
    [Fact]
    public void ALineIsOfTheLeadItWasAddedTo()
    {
        var log = new TeamCommsLog();
        var mine = log.Add("lead", CommsKind.TakenOver, "child", "Reviewer", "taken");
        log.Restore("other", [new(0, DateTimeOffset.UtcNow, CommsKind.TakenOver, "child", "Reviewer", "says it is about the first one's")]);
        Assert.Equal("lead", log.LeadOf(mine.Id));
        Assert.Equal("other", log.LeadOf(log.Of("other")[0].Id));
        Assert.Null(log.LeadOf(0));
        log.Forget("lead");
        Assert.Null(log.LeadOf(mine.Id));
    }

    [Fact]
    public void Observe_ReadsAConversationFromTheTurns()
    {
        var log = new TeamCommsLog();
        var turns = new ChildTurns(TurnSignal.StatusAndTranscript);
        var added = new List<CommsEntry>();
        log.Added += (lead, entry) => { Assert.Equal("lead", lead); added.Add(entry); };

        var first = turns.Begin();
        log.Add("lead", CommsKind.Task, "child", "Reviewer", "Read README.md", profile: "codex-ask", turn: first, via: "task file");
        Assert.Empty(log.Observe("lead", "child", "Reviewer", turns));
        turns.Reported(ProgramState.Working);
        Assert.Empty(log.Observe("lead", "child", "Reviewer", turns));
        turns.Reported(ProgramState.Blocked, "permission");
        var blocked = Assert.Single(log.Observe("lead", "child", "Reviewer", turns));
        Assert.Equal(CommsKind.Blocked, blocked.Kind);
        Assert.Equal("Reviewer waits on a permission prompt.", blocked.Text);
        Assert.Equal("permission", blocked.Detail);
        turns.Reported(ProgramState.Working);
        turns.Reported(ProgramState.Idle);
        Assert.True(turns.TryConfirm(first, "Three things.", "gpt-6-luna"));
        var reply = Assert.Single(log.Observe("lead", "child", "Reviewer", turns));
        Assert.Equal((CommsKind.Reply, "Three things.", first, "transcript", "gpt-6-luna"), (reply.Kind, reply.Text, reply.Turn, reply.Via, reply.Model));
        Assert.True(reply.IsMessage);
        Assert.Empty(log.Observe("lead", "child", "Reviewer", turns));

        var second = turns.Begin();
        log.Add("lead", CommsKind.Message, "child", "Reviewer", "Now the tests.", turn: second, via: "typed line");
        turns.Reported(ProgramState.Working);
        turns.Reported(ProgramState.Idle);
        Assert.True(turns.TryConfirm(second, "Tests pass."));
        Assert.Equal("transcript", Assert.Single(log.Observe("lead", "child", "Reviewer", turns)).Via);

        Assert.Equal([CommsKind.Task, CommsKind.Blocked, CommsKind.Reply, CommsKind.Message, CommsKind.Reply], log.Of("lead").Select(entry => entry.Kind));
        Assert.Equal(log.Of("lead"), added);
        Assert.True(log.Of("lead").Select(entry => entry.Id).SequenceEqual(log.Of("lead").Select(entry => entry.Id).Order()));
    }

    [Fact]
    public void Observe_LogsAStopOnlyOnceTheTranscriptConfirmsIt()
    {
        var log = new TeamCommsLog();
        var turns = new ChildTurns(TurnSignal.StopHook);
        var turn = turns.Begin(new TurnExpectation("m4n5pq"));
        Assert.True(turns.StopHookFired(DateTimeOffset.UtcNow));
        Assert.Empty(log.Observe("lead", "child", "Reviewer", turns));
        Assert.True(turns.TryConfirm(turn, "Three things.", "claude-fixture"));
        var reply = Assert.Single(log.Observe("lead", "child", "Reviewer", turns));
        Assert.Equal(("Three things.", "Stop hook", "claude-fixture"), (reply.Text, reply.Via, reply.Model));
    }

    [Fact]
    public void Restore_IsNoNews_AndItsIdsRise()
    {
        var log = new TeamCommsLog();
        log.Add("other", CommsKind.Message, "x", "X", "Before.");
        var raised = new List<string>();
        log.Added += (_, entry) => raised.Add("added " + entry.Text);
        log.Recorded += (_, entry, whole) => raised.Add("recorded " + whole);
        log.Dropped += _ => raised.Add("dropped");
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        log.Restore("lead", Enumerable.Range(0, TeamCommsLog.MaxEntries + 5).Select(line => new CommsEntry(0, at, CommsKind.Message, "child", "Reviewer", "line " + line)));
        Assert.Empty(raised);
        var restored = log.Of("lead");
        Assert.Equal((TeamCommsLog.MaxEntries, "line 5", at), (restored.Count, restored[0].Text, restored[0].At));
        var whole = new string('a', TeamCommsLog.MaxText + 10);
        var next = log.Add("lead", CommsKind.Reply, "child", "Reviewer", whole);
        Assert.Equal(["dropped", "recorded " + whole, "added " + next.Text], raised);
        var ids = log.Of("other").Concat(log.Of("lead")).Select(entry => entry.Id).ToList();
        Assert.Equal(ids.Distinct().Order(), ids);
        // For the launch alone: a lead that has lines keeps those.
        log.Restore("other", restored);
        Assert.Equal("Before.", Assert.Single(log.Of("other")).Text);
        log.Restore("none", []);
        Assert.False(log.Has("none"));
    }

    [Fact]
    public void Restore_ThenARejoin_TellsNothingTwice()
    {
        var turns = new ChildTurns(TurnSignal.StatusAndTranscript);
        var before = new TeamCommsLog();
        var turn = turns.Begin();
        before.Add("lead", CommsKind.Task, "child", "Reviewer", "Read it.", turn: turn);
        turns.Reported(ProgramState.Working);
        turns.Reported(ProgramState.Idle);
        Assert.True(turns.TryConfirm(turn, "Three things."));
        Assert.Single(before.Observe("lead", "child", "Reviewer", turns));

        var after = new TeamCommsLog();
        after.Restore("lead", before.Of("lead"));
        after.Rejoined("child", turns);
        Assert.Empty(after.Observe("lead", "child", "Reviewer", turns));
        Assert.Equal(["Read it.", "Three things."], after.Of("lead").Select(entry => entry.Text));
        var second = turns.Begin();
        turns.Reported(ProgramState.Working);
        turns.Reported(ProgramState.Idle);
        Assert.True(turns.TryConfirm(second, "And one more."));
        Assert.Equal("And one more.", Assert.Single(after.Observe("lead", "child", "Reviewer", turns)).Text);
    }

    [Fact]
    public void Restore_LeavesOneNoticeOfSeveralJoins_AndNoPromptThatWaits()
    {
        CommsEntry Line(CommsKind kind, string child, string text) => new(0, DateTimeOffset.UtcNow, kind, child, child, text, Turn: "turn_1");
        var log = new TeamCommsLog();
        log.Restore("lead", [Line(CommsKind.Joined, "a", "1"), Line(CommsKind.Joined, "b", "2"), Line(CommsKind.Joined, "a", "3"), Line(CommsKind.Reply, "a", "4"), Line(CommsKind.Joined, "a", "5"),
            Line(CommsKind.NotJoined, "a", "6"), Line(CommsKind.NotJoined, "a", "7"), Line(CommsKind.Blocked, "b", "8")]);
        Assert.Equal(["2", "3", "4", "5", "7", "8"], log.Of("lead").Select(entry => entry.Text));
        // Neither of a turn that waits now nor, with null, of a pane that has none.
        Assert.Equal("", log.Of("lead")[^1].Turn);
        Assert.Equal("turn_1", log.Of("lead")[2].Turn);
    }

    [Fact]
    public void AJoinToldAgain_TakesThePlaceOfTheOneBefore()
    {
        var log = new TeamCommsLog();
        var gone = new List<long>();
        log.Dropped += gone.AddRange;
        CommsEntry Say(CommsKind kind, string child, string text) => log.Add("lead", kind, child, child, text);
        // As it is after a restart: the notice of the launch before is there again.
        log.Restore("lead", [new(0, DateTimeOffset.UtcNow, CommsKind.Joined, "a", "a", "1")]);
        var restored = Assert.Single(log.Of("lead")).Id;
        Say(CommsKind.Message, "b", "2");
        Say(CommsKind.Joined, "a", "3");
        Assert.Equal([restored], gone);
        Assert.False(log.Holds(restored));
        // Not where something came between, nor another's, nor one that says otherwise.
        Say(CommsKind.Message, "a", "4");
        Say(CommsKind.Joined, "a", "5");
        Say(CommsKind.Joined, "b", "6");
        Say(CommsKind.NotJoined, "a", "7");
        var before = Say(CommsKind.NotJoined, "b", "8").Id;
        Say(CommsKind.NotJoined, "b", "9");
        Assert.Equal(["2", "3", "4", "5", "6", "7", "9"], log.Of("lead").Select(entry => entry.Text));
        Assert.Equal([restored, before], gone);
        // Other notices are told each time.
        Say(CommsKind.TakenOver, "a", "10");
        Say(CommsKind.TakenOver, "a", "11");
        Assert.Equal(9, log.Of("lead").Count);
    }

    [Fact]
    public void AJoinToldAgainInAFullLog_TakesNoOtherLineWithIt()
    {
        var log = new TeamCommsLog();
        for (var line = 0; line < TeamCommsLog.MaxEntries - 1; line++) log.Add("lead", CommsKind.Message, "b", "b", "line " + line);
        log.Add("lead", CommsKind.Joined, "a", "a", "joined");
        log.Add("lead", CommsKind.Joined, "a", "a", "joined again");
        var lines = log.Of("lead");
        Assert.Equal((TeamCommsLog.MaxEntries, "line 0", "joined again"), (lines.Count, lines[0].Text, lines[^1].Text));
    }

    [Fact]
    public void ReadNoticeIsOncePerTakeoverEvenAcrossQuickHandBacks()
    {
        var log = new TeamCommsLog();
        var turns = new ChildTurns(TurnSignal.StopHook);
        Assert.Null(log.ObserveRead("lead", "child", null, turns));
        turns.TakeOver();
        Assert.StartsWith("The sub-agent", log.ObserveRead("lead", "child", null, turns)!.Text);
        turns.UserInput();
        Assert.Null(log.ObserveRead("lead", "child", null, turns));
        turns.HandBack();
        Assert.Null(log.ObserveRead("lead", "child", null, turns));
        turns.TakeOver();
        Assert.StartsWith("Reviewer", log.ObserveRead("lead", "child", "Reviewer", turns)!.Text);
        Assert.Equal([CommsKind.Read, CommsKind.Read], log.Of("lead").Select(entry => entry.Kind));
    }

    [Fact]
    public void Observe_NotesTakeoverHandBackAndExitOnce()
    {
        var log = new TeamCommsLog();
        var turns = new ChildTurns(TurnSignal.StopHook);
        turns.Begin();
        log.Observe("lead", "child", "Fixer", turns);
        turns.TakeOver();
        var takeover = Assert.Single(log.Observe("lead", "child", "Fixer", turns));
        Assert.Equal(CommsKind.TakenOver, takeover.Kind);
        Assert.Contains("lead can still read", takeover.Text);
        turns.HandBack();
        var notice = Assert.Single(log.Observe("lead", "child", "", turns));
        Assert.Equal(CommsKind.HandedBack, notice.Kind);
        Assert.StartsWith("The sub-agent is back", notice.Text);
        turns.Begin();
        turns.Exited();
        Assert.Equal(CommsKind.Exited, Assert.Single(log.Observe("lead", "child", "Fixer", turns)).Kind);
        Assert.Null(log.ObserveExit("lead", "child", "Fixer"));
        Assert.NotNull(log.ObserveExit("lead", "other", "Idle one"));

        var working = new ChildTurns(TurnSignal.StopHook);
        working.Begin();
        log.Observe("lead", "third", "Writer", working);
        Assert.NotNull(log.ObserveExit("lead", "third", "Writer"));
        working.Exited();
        Assert.Empty(log.Observe("lead", "third", "Writer", working));
    }

    [Fact]
    public void Log_IsBoundedForEachLeadAndForgotten()
    {
        var log = new TeamCommsLog();
        for (var i = 0; i < TeamCommsLog.MaxEntries + 20; i++) log.Add("a", CommsKind.Message, "c", "R", "m" + i);
        log.Add("b", CommsKind.Message, "d", "R", new string('x', TeamCommsLog.MaxText + 50));
        Assert.Equal(TeamCommsLog.MaxEntries, log.Of("a").Count);
        Assert.Equal("m20", log.Of("a")[0].Text);
        Assert.Equal(TeamCommsLog.MaxText + 1, log.Of("b")[0].Text.Length);
        Assert.EndsWith("…", log.Of("b")[0].Text);
        log.Forget("a", ["c"]);
        Assert.Empty(log.Of("a"));
        Assert.False(log.Has("a"));
        Assert.True(log.Has("b"));
    }

    [Theory]
    [InlineData("permission", "a permission prompt")]
    [InlineData("question", "a question")]
    [InlineData("auth", "a sign-in")]
    [InlineData(null, "a prompt")]
    public void PromptWords_NameTheKind(string? kind, string words) => Assert.Equal(words, TeamCommsLog.PromptWords(kind));

    [Theory]
    [InlineData("right", false, false, CommsEdge.Right)]
    [InlineData("right", true, false, CommsEdge.Left)]
    [InlineData("right", true, true, CommsEdge.Left)]
    [InlineData("bottom", false, false, CommsEdge.Bottom)]
    [InlineData("bottom", true, false, CommsEdge.Bottom)]
    [InlineData("bottom", false, true, CommsEdge.Top)]
    [InlineData("bottom", true, true, CommsEdge.Top)]
    [InlineData(null, false, false, CommsEdge.Right)]
    public void ResolveEdge_OpposesSidebarAndTabBar(string? dock, bool sidebarRight, bool tabsBottom, CommsEdge expected) =>
        Assert.Equal(expected, CommsLayout.ResolveEdge(dock, sidebarRight, tabsBottom));

    [Fact]
    public void Preview_CutsByLinesOrCharacters_AndLeavesShortMessagesWhole()
    {
        var (shortText, shortCut) = CommsLayout.Preview("Quick reply.");
        Assert.False(shortCut);
        Assert.Equal("Quick reply.", shortText);

        var manyLines = string.Join('\n', Enumerable.Range(1, 10).Select(i => "Line " + i));
        var (linePreview, lineCut) = CommsLayout.Preview(manyLines, maxChars: 500, maxLines: 4);
        Assert.True(lineCut);
        Assert.Equal("Line 1\nLine 2\nLine 3\nLine 4…", linePreview);

        var longWords = string.Join(' ', Enumerable.Repeat("word", 120));
        var (charPreview, charCut) = CommsLayout.Preview(longWords, maxChars: 50, maxLines: 6);
        Assert.True(charCut);
        Assert.EndsWith("…", charPreview);
        Assert.True(charPreview.Length <= 51);
    }

    [Fact]
    public void FormatTime_UsesTwelveHourClockWithMeridiem()
    {
        var localAfternoon = new DateTimeOffset(new DateTime(2026, 12, 16, 22, 35, 0, DateTimeKind.Local));
        var localMorning = new DateTimeOffset(new DateTime(2026, 12, 16, 9, 5, 0, DateTimeKind.Local));
        Assert.Equal("10:35 PM", CommsLayout.FormatTime(localAfternoon));
        Assert.Equal("9:05 AM", CommsLayout.FormatTime(localMorning));
        Assert.Contains("10:35 PM", CommsLayout.FormatDayTime(localAfternoon));
    }

    [Theory]
    [InlineData(1, "Wake sent · 1 result")]
    [InlineData(3, "Wake sent · 3 results")]
    public void WakeSentWords_CountTheResults(int results, string words) => Assert.Equal(words, TeamCommsLog.WakeSentWords(results));

    [Theory]
    [InlineData(null, null, null, "Codex")]
    [InlineData(null, "model-a", "high requested", "Codex · model model-a requested · effort high requested")]
    [InlineData("model-a", "model-a", "high", "Codex · model model-a · effort high")]
    [InlineData("model-a", null, "max unavailable", "Codex · model model-a · effort max unavailable")]
    [InlineData("model-a", "alias-a", null, "Codex · model model-a (alias-a requested)")]
    public void Metadata_NamesTheAgentModelAndEffortWithTheirQualifiers(string? verified, string? requested, string? effort, string expected) =>
        Assert.Equal(expected, CommsLayout.Metadata("Codex", verified, requested, effort));

    [Theory]
    // An alias, a date, an effort, a provider or a context window is the same model.
    [InlineData("claude-opus-5-5", "opus", false)]
    [InlineData("claude-opus-5-5-20260901", "claude-opus-5-5", false)]
    [InlineData("claude-opus-5-5", "claude-opus-5-5-high", false)]
    [InlineData("claude-opus-5.5", "Claude-Opus-5-5[1m]", false)]
    [InlineData("gpt-6.3-astra", "openai/gpt-6.3-astra#high", false)]
    [InlineData("claude-opus-5-5", "default", false)]
    [InlineData("claude-opus-5-5", null, false)]
    [InlineData(null, "claude-opus-5-5", false)]
    [InlineData("claude-sonnet-5-5", "claude-opus-5-5", true)]
    [InlineData("claude-opus-4-6", "claude-opus-5-5", true)]
    [InlineData("claude-sonnet-5-5", "opus", true)]
    [InlineData("gpt-6-mini", "gpt-6", true)]
    public void IsOtherModel_OnlyWhereItIsCertain(string? verified, string? requested, bool other) => Assert.Equal(other, CommsLayout.IsOtherModel(verified, requested));

    [Theory]
    [InlineData("claude-opus-5-5", "opus", "high requested", null)]
    [InlineData("claude-sonnet-5-5", "claude-opus-5-5", "high", "Model is claude-sonnet-5-5, not claude-opus-5-5 as requested")]
    [InlineData(null, "claude-opus-5-5", "max unavailable", "Effort max unavailable")]
    [InlineData("b-2", "a-1", "max unavailable", "Model is b-2, not a-1 as requested · Effort max unavailable")]
    public void Warning_NamesWhatIsNotAsAsked(string? verified, string? requested, string? effort, string? expected) => Assert.Equal(expected, CommsLayout.Warning(verified, requested, effort));

    [Theory]
    [InlineData(CommsKind.Task, "Codex gave a task to Reviewer")]
    [InlineData(CommsKind.Message, "Codex sent a message to Reviewer")]
    [InlineData(CommsKind.Reply, "Reviewer replied to Codex")]
    public void Spoken_SaysWhoToWhom(CommsKind kind, string expected) => Assert.Equal(expected, CommsLayout.Spoken(kind, "Codex", "Reviewer"));

    [Fact]
    public void CutWords_SayWhatCopyHas()
    {
        var log = new TeamCommsLog();
        var whole = log.Add("lead", CommsKind.Reply, "a", "Builder", new string('x', TeamCommsLog.MaxText));
        var cut = log.Add("lead", CommsKind.Reply, "a", "Builder", new string('x', TeamCommsLog.MaxText + 1));
        Assert.Null(CommsLayout.CutWords(whole, drawn: true, copied: true));
        Assert.Equal("Only the first 8,000 characters are shown. Copy has all of it.", CommsLayout.CutWords(cut, drawn: true, copied: true));
        Assert.Equal("Only the first 8,000 characters are shown.", CommsLayout.CutWords(cut, drawn: true, copied: false));
        // Not all of what the line holds is drawn: then the line's own bound is not what is shown.
        Assert.Equal("Only part of it is shown. Copy has all of it.", CommsLayout.CutWords(whole, drawn: false, copied: true));
        Assert.Equal("Only part of the first 8,000 characters is shown. Copy has all of it.", CommsLayout.CutWords(cut, drawn: false, copied: true));
        Assert.Equal("Only part of the first 8,000 characters is shown.", CommsLayout.CutWords(cut, drawn: false, copied: false));
    }

    [Fact]
    public void OpenedCards_GoWithTheirLines()
    {
        var log = new TeamCommsLog();
        var opened = new CommsOpened();
        log.Dropped += opened.Drop;
        CommsEntry Open(string lead)
        {
            var entry = log.Add(lead, CommsKind.Reply, "a", "Builder", "**Built.**");
            opened.Toggle(entry.Id);
            opened.Document(entry);
            return entry;
        }
        var (first, second, other) = (Open("lead"), Open("lead"), Open("other"));
        for (var i = 0; i < TeamCommsLog.MaxEntries - 1; i++) log.Add("lead", CommsKind.Message, "a", "Builder", "m");
        // The oldest line is gone, and its card's state with it.
        Assert.Equal((false, true, true), (opened.IsOpen(first.Id), opened.IsOpen(second.Id), opened.IsOpen(other.Id)));
        Assert.Equal((2, 2), (opened.Open, opened.Documents));
        Assert.Equal((false, true), (log.Holds(first.Id), log.Holds(second.Id)));
        log.Forget("lead");
        Assert.Equal((1, 1, true), (opened.Open, opened.Documents, opened.IsOpen(other.Id)));
        log.Forget("other");
        Assert.Equal((0, 0), (opened.Open, opened.Documents));
    }

    [Fact]
    public void OpenedCards_HoldNoMoreThanTheirBounds()
    {
        var log = new TeamCommsLog();
        var opened = new CommsOpened();
        var entries = new List<CommsEntry>();
        // Every line is live, on several leads.
        for (var i = 0; i < CommsOpened.MostOpen + 50; i++) entries.Add(log.Add("lead" + i % 5, CommsKind.Reply, "a", "Builder", "**Built** " + i));
        foreach (var entry in entries) { opened.Toggle(entry.Id); opened.Document(entry); }
        Assert.Equal((CommsOpened.MostOpen, CommsOpened.MostDocuments), (opened.Open, opened.Documents));
        Assert.Equal((false, true), (opened.IsOpen(entries[0].Id), opened.IsOpen(entries[^1].Id)));
        // Kept while it is shown, read once; let go as it closes.
        Assert.Same(opened.Document(entries[^1]), opened.Document(entries[^1]));
        opened.Toggle(entries[^1].Id);
        Assert.Equal((CommsOpened.MostOpen - 1, CommsOpened.MostDocuments - 1), (opened.Open, opened.Documents));
    }

    [Fact]
    public void ARoutineWake_ShowsWithDetailsAlone_AndIsNeverCountedAsNew()
    {
        var log = new TeamCommsLog();
        var first = log.Add("lead", CommsKind.Reply, "a", "Builder", "Built.");
        var follow = new CommsFollow();
        follow.Drawn([first.Id]);
        follow.Moved(500, 500);
        follow.Moved(0, 500);
        var sent = log.Add("lead", CommsKind.Wake, "lead", "", "Wake sent · 1 result", detail: WakeDetail.Sent);
        Assert.False(CommsLayout.Shows(sent, details: false));
        Assert.True(CommsLayout.Shows(sent, details: true));
        follow.Drawn(log.Of("lead").Where(entry => CommsLayout.Shows(entry, details: false)).Select(entry => entry.Id));
        Assert.Equal(0, follow.Unseen);

        // One held, or not taken, is news.
        var held = log.Add("lead", CommsKind.Wake, "lead", "", "Results wait.", detail: WakeDetail.Held);
        var stopped = log.Add("lead", CommsKind.Wake, "lead", "", "Auto-wake stopped.", detail: WakeDetail.NotTaken);
        Assert.True(CommsLayout.Shows(held, details: false) && CommsLayout.Shows(stopped, details: false) && CommsLayout.Shows(first, details: false));
        follow.Drawn(log.Of("lead").Where(entry => CommsLayout.Shows(entry, details: false)).Select(entry => entry.Id));
        Assert.Equal(2, follow.Unseen);
    }

    [Theory]
    [InlineData("Builder", "Kept worktree: uncommitted changes remain.", null, "Builder's worktree kept · uncommitted changes remain")]
    [InlineData("", "In use", "Ubuntu", "The sub-agent's worktree kept · In use")]
    public void WorktreeKeptLine_LeavesTheFolderOut(string role, string reason, string? distribution, string expected)
    {
        const string path = @"C:\Users\Someone\worktrees\a. Folder: b";
        var words = TeamCommsLog.WorktreeKeptWords(role, reason, path, distribution);
        Assert.Equal(expected, TeamCommsLog.WorktreeKeptLine(new TeamCommsLog().Add("lead", CommsKind.Worktree, "a", role, words, detail: path)));
        Assert.Equal(words, TeamCommsLog.WorktreeKeptLine(new TeamCommsLog().Add("lead", CommsKind.Worktree, "a", role, words)));
    }

    [Fact]
    public void ATakeover_IsSaidInItsFirstSentence()
    {
        var turns = new ChildTurns(TurnSignal.StopHook);
        turns.TakeOver();
        var entry = Assert.Single(new TeamCommsLog().Observe("lead", "child", "Dr. No", turns));
        Assert.Equal(("Dr. No is under the user's control.", "Its lead can still read the conversation but cannot send to the pane or close it."), CommsSummary.FirstSentence(entry.Text, entry.Role.Length));
    }

    // One line of a lead and five, each 50 wide with 4 between: 320 holds all six, and 260 four of them with a count of 40.
    [Theory]
    // Room for all of them: none is hidden, whatever they need.
    [InlineData(320, new[] { 5 }, -1, new[] { 0, 1, 2, 3, 4, 5 })]
    // Nobody needs anyone: the last go, as ever.
    [InlineData(260, new int[0], -1, new[] { 0, 1, 2, 3 })]
    // The one that needs someone stays, in its place, and the last of the others go.
    [InlineData(260, new[] { 5 }, -1, new[] { 0, 1, 2, 5 })]
    [InlineData(260, new[] { 3, 5 }, -1, new[] { 0, 1, 3, 5 })]
    // So does the one whose lines are shown, before any other.
    [InlineData(260, new[] { 3, 5 }, 4, new[] { 0, 3, 4, 5 })]
    [InlineData(260, new int[0], 5, new[] { 0, 1, 2, 5 })]
    // More of them than fit: the last of those go too, never the one whose lines are shown.
    [InlineData(260, new[] { 1, 2, 3, 4, 5 }, -1, new[] { 0, 1, 2, 3 })]
    [InlineData(260, new[] { 1, 2, 3, 4, 5 }, 5, new[] { 0, 1, 2, 5 })]
    // Room for one beside the count: the chosen one, else the lead.
    [InlineData(100, new[] { 1, 2 }, 5, new[] { 5 })]
    [InlineData(100, new[] { 1, 2 }, -1, new[] { 0 })]
    [InlineData(20, new[] { 1 }, 3, new[] { 3 })]
    public void FitRoster_HidesThoseThatNeedNobodyFirst(double available, int[] troubled, int chosen, int[] expected) =>
        Assert.Equal(expected, CommsLayout.FitRoster([50, 50, 50, 50, 50, 50], [.. Enumerable.Range(0, 6).Select(troubled.Contains)], chosen, 4, available, 40, 1));

    [Theory]
    [InlineData(new double[] { 70, 158, 158, 158, 158 }, 323, 2)]
    [InlineData(new double[] { 70, 110, 110, 110, 110, 110 }, 323, 2)]
    [InlineData(new double[] { 70, 108, 108, 108, 108, 108, 108 }, 223, 3)]
    [InlineData(new double[] { 300, 50 }, 200, 1)]
    [InlineData(new double[0], 200, 1)]
    public void FitRoster_WithNobodyInNeed_KeepsWhatFitRowsKeeps(double[] widths, double available, int rows) =>
        Assert.Equal(Enumerable.Range(0, CommsLayout.FitRows(widths, 4, available, 58, rows)), CommsLayout.FitRoster(widths, new bool[widths.Length], -1, 4, available, 58, rows));

    [Fact]
    public void FitRoster_OnSeveralLines_KeepsTheLastInNeed() =>
        // A side panel at its default width: the lead and one, then one more beside the count, which is the failed one at the end.
        Assert.Equal([0, 1, 5], CommsLayout.FitRoster([70, 158, 158, 158, 158, 158], [false, false, false, false, false, true], -1, 4, 323, 58, 2));

    [Theory]
    // Short, whatever the room; then two lines of chips and Show less, exactly, and one short.
    [InlineData(219, 200, false)]
    [InlineData(220, 89, true)]
    [InlineData(220, 88, false)]
    [InlineData(700, 350, true)]
    public void RosterOpens_InPlaceWhereThereIsRoom(double panel, double room, bool expected) => Assert.Equal(expected, CommsLayout.RosterOpens(panel, room));

    [Theory]
    // 85 is the header, Jump to latest and the filter's bar: a low panel leaves too little to open in, and less with a prompt.
    [InlineData(220, 85, false, 79)]
    [InlineData(300, 85, false, 150)]
    [InlineData(300, 85, true, 87)]
    // A tall one gives it half, whoever waits; one with nothing left gives none.
    [InlineData(800, 85, true, 400)]
    [InlineData(150, 120, true, 0)]
    public void RosterRoom_LeavesTheMessagesAndAPromptTheirs(double panel, double others, bool waiting, double expected)
    {
        var room = CommsLayout.RosterRoom(panel, others, waiting);
        Assert.Equal(expected, room);
        if (room > 0) Assert.True(panel - others - room >= CommsLayout.LeastFeed + (waiting ? CommsLayout.LeastPrompts : 0));
    }

    // The strips of a panel with a filter: the header and the edges, one line of roster, the status bar, a prompt at its least and the tasks' line of counts.
    private const double FilterStrips = 30 + 33 + 25 + CommsLayout.LeastPinned + 25;

    [Fact]
    public void FilterRoom_AtTheLeastHeight_WithAPromptTwoTasksAndTheStatusBar_LeavesTheMessagesTheirs()
    {
        const double panel = 220, bars = 27 + 28;
        var tasks = CommsLayout.TasksRoom(panel);
        // Stacked, nothing is left for the messages; with the filter's bar in the header alone, too little.
        Assert.False(CommsLayout.IsShort(panel));
        Assert.True(panel - FilterStrips - tasks - bars <= 0);
        Assert.True(panel - FilterStrips - tasks < CommsLayout.LeastFeed);
        Assert.Equal((true, true), CommsLayout.FilterRoom(panel, FilterStrips, tasks, bars));
        Assert.True(panel - FilterStrips >= CommsLayout.LeastFeed);
        // The prompts are then held to what leaves the messages that.
        Assert.True(panel - (FilterStrips - CommsLayout.LeastPinned) - CommsLayout.PinnedRoom(panel, FilterStrips - CommsLayout.LeastPinned, false) >= CommsLayout.LeastFeed);
    }

    [Theory]
    // The filter's bar goes first; the tasks only where that is not enough; neither where there is room.
    [InlineData(312, 44, false, false)]
    [InlineData(311, 44, true, false)]
    [InlineData(257, 44, true, false)]
    [InlineData(256, 44, true, true)]
    // No task listed: none to fold.
    [InlineData(200, 0, true, false)]
    public void FilterRoom_GivesWayInTurn(double panel, double tasks, bool lift, bool fold) =>
        Assert.Equal((lift, fold), CommsLayout.FilterRoom(panel, FilterStrips, tasks, 55));

    [Theory]
    // A title of 80, Go to pane of 90 or 28, the ✕ and the edges of 42 and a name of 40: with Jump to latest, 160 more.
    [InlineData(412, 160, true, true, true)]
    [InlineData(411, 160, false, true, true)]
    [InlineData(350, 160, false, true, true)]
    [InlineData(349, 160, false, false, true)]
    [InlineData(270, 160, false, false, true)]
    [InlineData(269, 160, false, false, false)]
    [InlineData(252, 0, true, true, true)]
    [InlineData(251, 0, false, true, true)]
    public void FilterHeader_GivesWayInTurn_SoItsButtonsStay(double available, double jump, bool go, bool title, bool jumpWords) =>
        Assert.Equal((go, title, jumpWords), CommsLayout.FilterHeader(available, 80, 90, 28, 42, jump));

    [Fact]
    public void JumpShort_KeepsTheCount()
    {
        var follow = new CommsFollow();
        follow.Drawn([1, 2]);
        Assert.Equal("↓", follow.JumpShort);
        follow.Moved(500, 500);
        follow.Moved(0, 500);
        follow.Drawn([1, 2, 3]);
        Assert.Equal(("↓ 1", "↓ Jump to latest · 1 new"), (follow.JumpShort, follow.JumpText));
    }

    [Fact]
    public void Feed_OfOneSubAgent_KeepsEveryPromptThatWaits()
    {
        var log = new TeamCommsLog();
        var task = log.Add("lead", CommsKind.Task, "a", "Builder", "Build it.");
        var other = log.Add("lead", CommsKind.Task, "b", "Reviewer", "Review it.");
        var answered = log.Add("lead", CommsKind.Blocked, "b", "Reviewer", "Reviewer waits on a question.");
        var mine = log.Add("lead", CommsKind.Blocked, "a", "Builder", "Builder waits on a permission prompt.");
        var theirs = log.Add("lead", CommsKind.Blocked, "b", "Reviewer", "Reviewer waits on a permission prompt.");
        var wake = log.Add("lead", CommsKind.Wake, "lead", "", "Wake sent · 1 result");
        var reply = log.Add("lead", CommsKind.Reply, "a", "Builder", "Built.");
        bool Waits(CommsEntry entry) => entry == mine || entry == theirs;

        var (waiting, lines) = CommsLayout.Feed(log.Of("lead"), Waits, "a");
        Assert.Equal([mine, theirs], waiting);
        Assert.Equal([task, reply], lines);

        (waiting, lines) = CommsLayout.Feed(log.Of("lead"), Waits, null);
        Assert.Equal([mine, theirs], waiting);
        Assert.Equal([task, other, answered, wake, reply], lines);

        (waiting, lines) = CommsLayout.Feed(log.Of("lead"), Waits, "c");
        Assert.Equal([mine, theirs], waiting);
        Assert.Empty(lines);
    }

    [Fact]
    public void FitRow_KeepsRoomForTheCountOfTheRest()
    {
        Assert.Equal(0, CommsLayout.FitRow([], 4, 100, 40));
        Assert.Equal(3, CommsLayout.FitRow([50, 50, 50], 4, 158, 40));
        // One pixel short of all three: the count needs room too, so only one stays.
        Assert.Equal(1, CommsLayout.FitRow([50, 50, 50], 4, 147, 40));
        Assert.Equal(2, CommsLayout.FitRow([50, 50, 50], 4, 157, 40));
        Assert.Equal(1, CommsLayout.FitRow([300, 50], 4, 200, 40));
    }

    [Theory]
    [InlineData(new double[0], 100, 0)]
    [InlineData(new double[] { 50, 50, 50 }, 158, 3)]
    [InlineData(new double[] { 50, 50, 50 }, 157, 2)]
    [InlineData(new double[] { 50, 50, 50 }, 147, 1)]
    [InlineData(new double[] { 300, 50 }, 200, 1)]
    public void FitRows_OnOneLineIsFitRow(double[] widths, double available, int expected)
    {
        Assert.Equal(expected, CommsLayout.FitRows(widths, 4, available, 40, 1));
        Assert.Equal(CommsLayout.FitRow(widths, 4, available, 40), CommsLayout.FitRows(widths, 4, available, 40, 1));
    }

    [Theory]
    // A side panel at its default width: the lead and one, then two more; a fifth sends the last of those behind the count too.
    [InlineData(new double[] { 70, 158, 158, 158 }, 323, 4)]
    [InlineData(new double[] { 70, 158, 158, 158, 158 }, 323, 3)]
    // Short roles leave the count its room after five.
    [InlineData(new double[] { 70, 110, 110, 110, 110, 110 }, 323, 5)]
    // The least width: still two sub-agents to a line.
    [InlineData(new double[] { 70, 108, 108, 108 }, 223, 4)]
    [InlineData(new double[] { 70, 108, 108, 108, 108 }, 223, 3)]
    // The count needs 44 after the last one that stays: exactly there, and one short.
    [InlineData(new double[] { 100, 56, 100 }, 100, 2)]
    [InlineData(new double[] { 100, 57, 100 }, 100, 1)]
    // One wider than the line has it to itself.
    [InlineData(new double[] { 300, 50 }, 200, 2)]
    [InlineData(new double[] { 300, 50, 200 }, 200, 2)]
    public void FitRows_WrapsOntoTheSecondLineAndKeepsRoomForTheCountThere(double[] widths, double available, int expected) =>
        Assert.Equal(expected, CommsLayout.FitRows(widths, 4, available, 40, 2));

    [Theory]
    // A tall side panel at its default and its least width: the lead and five sub-agents, with no count.
    [InlineData(new double[] { 70, 158, 158, 158, 158, 158 }, 323, 6)]
    [InlineData(new double[] { 70, 108, 108, 108, 108, 108 }, 223, 6)]
    // A sixth sends the last of those behind the count too, which needs its room on the third line.
    [InlineData(new double[] { 70, 158, 158, 158, 158, 158, 158 }, 323, 5)]
    [InlineData(new double[] { 70, 108, 108, 108, 108, 108, 108 }, 223, 5)]
    // The count needs 62 after the last one that stays: exactly there, and one short.
    [InlineData(new double[] { 100, 100, 38, 100 }, 100, 3)]
    [InlineData(new double[] { 100, 100, 39, 100 }, 100, 2)]
    public void FitRows_OnThreeLinesFitsALeadAndFive(double[] widths, double available, int expected) =>
        Assert.Equal(expected, CommsLayout.FitRows(widths, 4, available, 58, 3));

    [Theory]
    [InlineData(120, true, 1)]
    [InlineData(240, false, 1)]
    [InlineData(479.5, true, 1)]
    [InlineData(479.5, false, 1)]
    [InlineData(480, true, 2)]
    [InlineData(480, false, 2)]
    [InlineData(639.5, true, 2)]
    [InlineData(640, true, 3)]
    [InlineData(900, true, 3)]
    // At the top or bottom the lines are long: never a third.
    [InlineData(640, false, 2)]
    [InlineData(900, false, 2)]
    public void RosterRows_FollowThePanelsHeightAndSide(double panel, bool side, int expected) => Assert.Equal(expected, CommsLayout.RosterRows(panel, side));

    [Fact]
    public void Follow_StaysAtTheEndUntilTheReaderLeavesIt()
    {
        var follow = new CommsFollow();
        follow.Drawn([1, 2, 3]);
        Assert.Equal((true, 0), (follow.Following, follow.Unseen));
        // Within the tolerance is still the end.
        follow.Moved(offset: 976, scrollable: 1000);
        Assert.True(follow.Following);
        follow.Drawn([1, 2, 3, 4]);
        Assert.Equal((true, 0), (follow.Following, follow.Unseen));

        follow.Moved(offset: 975, scrollable: 1000);
        Assert.False(follow.Following);
        Assert.Equal("↓ Jump to latest", follow.JumpText);
        follow.Drawn([1, 2, 3, 4, 5, 6]);
        Assert.Equal((false, 2), (follow.Following, follow.Unseen));
        Assert.Equal("↓ Jump to latest · 2 new", follow.JumpText);
        // Drawn again with nothing new, and moved while still reading: the count stands.
        follow.Drawn([2, 3, 4, 5, 6]);
        follow.Moved(offset: 100, scrollable: 1000);
        Assert.Equal(2, follow.Unseen);

        follow.Restart();
        Assert.Equal((true, 0), (follow.Following, follow.Unseen));
        follow.Moved(offset: 0, scrollable: 1000);
        follow.Drawn([2, 3, 4, 5, 6, 7]);
        Assert.Equal(1, follow.Unseen);
        // Scrolled back to the end by hand.
        follow.Moved(offset: 1000, scrollable: 1000);
        Assert.Equal((true, 0), (follow.Following, follow.Unseen));
    }

    [Fact]
    public void Follow_StartsOverForAnotherTeamWithOlderLines()
    {
        var follow = new CommsFollow();
        follow.Drawn([10, 11]);
        follow.Moved(400, 500);
        follow.Moved(0, 500);
        follow.Open();
        // The view still stands where the last team's lines left it, and the way to the end is no scroll of the reader's.
        Assert.False(follow.Moved(100, 900, placing: true));
        follow.Drawn([1, 2]);
        Assert.True(follow.Following);
        follow.Moved(0, 500);
        follow.Drawn([1, 2, 3]);
        Assert.Equal(1, follow.Unseen);
    }

    [Fact]
    public void Follow_AScrollUpEndsThePlacingAtOnce()
    {
        var follow = new CommsFollow();
        follow.Drawn([1, 2]);
        Assert.False(follow.Moved(1000, 1000, placing: true));
        // The panel's own way down to an end that grew meanwhile is not the reader's.
        Assert.False(follow.Moved(1000, 1200, placing: true));
        Assert.False(follow.Moved(1200, 1200, placing: true));
        Assert.True(follow.Following);
        // The first steps of a wheel turn or a drag, still within the tolerance: left alone, with no button yet.
        Assert.False(follow.Moved(1199.4, 1200, moving: true, placing: true));
        Assert.True(follow.Moved(1198.5, 1200, moving: true, placing: true));
        Assert.Equal((false, false), (follow.Following, follow.Away));
        Assert.True(follow.Moved(1100, 1200, moving: true));
        Assert.Equal((false, true), (follow.Following, follow.Away));
        follow.Moved(1100, 1200);
        Assert.Equal((false, true), (follow.Following, follow.Away));
        // One that stops within the tolerance follows again.
        follow.Moved(1200, 1200);
        Assert.True(follow.Moved(1190, 1200, moving: true));
        Assert.False(follow.Following);
        follow.Moved(1190, 1200);
        Assert.True(follow.Following);
    }

    [Fact]
    public void Follow_AScrollUpRightAfterOpeningAtTheEndStands()
    {
        var follow = new CommsFollow();
        follow.Drawn([1, 2]);
        follow.Moved(1000, 1000);
        // Opened again on a view already at the end: bringing it there moves nothing, so the reader's move up is the first one seen.
        follow.Open();
        follow.Drawn([1, 2]);
        follow.Placing(1000, 1000);
        Assert.True(follow.Moved(900, 1000, moving: true, placing: true));
        Assert.Equal((false, true), (follow.Following, follow.Away));

        // Opened on lines the old view reaches past: neither its cut to them nor the way to an end that grew is the reader's.
        follow.Open();
        follow.Placing(1000, 600);
        Assert.False(follow.Moved(600, 900, placing: true));
        Assert.False(follow.Moved(900, 900, placing: true));
        Assert.True(follow.Following);
        // Jump to latest from far up is followed all the way down.
        follow.Moved(0, 900);
        follow.Restart();
        follow.Placing(0, 900);
        Assert.False(follow.Moved(0, 900, placing: true));
        Assert.True(follow.Following);
    }

    [Fact]
    public void Follow_AViewItsLinesNoLongerReachWasNotScrolled()
    {
        var follow = new CommsFollow();
        follow.Moved(1000, 1000);
        follow.Extent(600);
        Assert.False(follow.Moved(600, 900, placing: true));
        Assert.True(follow.Following);
        Assert.True(follow.Moved(500, 900, placing: true));
        Assert.False(follow.Following);
    }

    [Theory]
    // The least panel: the header and two rules, one line of prompts, opened or not.
    [InlineData(120, 30)]
    [InlineData(219, 30)]
    // Stacked strips from the header down: roster, status bar, Jump to latest.
    [InlineData(220, 30 + 33 + 31 + 28)]
    [InlineData(240, 30 + 33 + 31 + 28)]
    [InlineData(900, 30 + 33 + 60 + 28)]
    // The roster on two lines, from the least height it takes them at.
    [InlineData(480, 30 + 61 + 60 + 28)]
    [InlineData(900, 30 + 61 + 60 + 28)]
    // On three, at the side.
    [InlineData(640, 30 + 89 + 60 + 28)]
    [InlineData(900, 30 + 89 + 60 + 28)]
    public void PinnedRoom_LeavesTheMessagesTheirHeight(double panel, double others)
    {
        var room = CommsLayout.PinnedRoom(panel, others, CommsLayout.IsShort(panel));
        Assert.InRange(room, CommsLayout.IsShort(panel) ? 28 : 44, 160);
        Assert.True(panel - others - room >= 48, $"{panel - others - room} px left");
    }
}
