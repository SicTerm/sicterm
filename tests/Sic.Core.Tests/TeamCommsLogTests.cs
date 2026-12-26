using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamCommsLogTests
{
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
