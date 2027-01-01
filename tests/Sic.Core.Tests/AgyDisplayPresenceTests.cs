using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>When an Antigravity lead that goes on reporting work is shown at rest: its reply is done and stands, and its waiting command runs, by transcripts as agy 1.6.4 writes them.</summary>
public sealed class AgyDisplayPresenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sic-agy-display-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private const string Session = "11111111-1111-4111-8111-111111111111", Other = "22222222-2222-4222-8222-222222222222";
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 5, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    private static object User(string text) => new { source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", created_at = "2026-12-24T05:00:00Z", content = "<USER_REQUEST>\n" + text + "\n</USER_REQUEST>" };
    private static object Reply(string text, string status = "DONE") => new { source = "MODEL", type = "PLANNER_RESPONSE", status, created_at = "2026-12-24T05:00:05Z", content = text };
    private static object Calls(params string[] tools) => new { source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE", tool_calls = tools.Select(name => new { name }) };
    private static object Runs(string line = StandbyCommand.Line) => new { source = "MODEL", type = "GENERIC", status = "RUNNING", created_at = "2026-12-24T05:00:03Z", content = "Tool is running as a background task with task id: " + Session + "/task-2\nTask Description: " + line };
    private static object Ended() => new { source = "SYSTEM", type = "SYSTEM_MESSAGE", status = "DONE", created_at = "2026-12-24T05:00:09Z", content = "[Message] content=Task id \"" + Session + "/task-2\" finished with result:\nCommand exited with code 0." };

    private static readonly object[] Parked = [User("go"), Calls("run_command"), Runs(), Reply("PARKED")];
    private static AgyTurn Turn(params object[] steps) => AgyTurn.Of(Encoding.UTF8.GetBytes(string.Concat(steps.Select(step => JsonSerializer.Serialize(step) + "\n"))), out _);

    private static readonly AgyDisplayStamp Stamp = new(new SessionStamp(new RunKey("pane", 1), 1), Session, ProgramState.Working, T0, 4, null);
    private static AgyDisplayLook Look(object[] steps, string session = Session, bool waits = true, DateTimeOffset? entered = null) => new(new AgySeen(session, Turn(steps)), waits, At(5), entered);

    /// <summary>What is shown once the same was seen twice, <paramref name="seconds"/> apart.</summary>
    private static PaneState After(double seconds, AgyDisplayLook? look, AgyDisplayStamp? stamp = null, string? tool = "agy", PaneState state = PaneState.Working)
    {
        var (shown, under) = (new AgyDisplayPresence(tool), stamp ?? Stamp);
        shown.See(under, look, At(10), At(10));
        shown.See(under, look, At(10 + seconds), At(10 + seconds));
        return shown.Shown(state, under);
    }

    private static AgyDisplayPresence Resting()
    {
        var shown = new AgyDisplayPresence("agy");
        shown.See(Stamp, Look(Parked), At(10), At(10));
        shown.See(Stamp, Look(Parked), At(13), At(13));
        Assert.Equal(PaneState.Idle, shown.Shown(PaneState.Working, Stamp));
        return shown;
    }

    [Fact]
    public void ASettledReplyWithItsCommandWaiting_IsShownAtRest_AndNotBefore()
    {
        var shown = new AgyDisplayPresence("agy");
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, Stamp));
        foreach (var (at, state) in new[] { (10.0, PaneState.Working), (12.9, PaneState.Working), (13, PaneState.Idle), (4 * 3600, PaneState.Idle) })
        {
            shown.See(Stamp, Look(Parked), At(at), At(at));
            Assert.Equal(state, shown.Shown(PaneState.Working, Stamp));
        }
    }

    [Fact]
    public void TimeAlone_SettlesNothing()
    {
        var shown = new AgyDisplayPresence("agy");
        shown.See(Stamp, Look(Parked), At(10), At(10));
        Assert.False(shown.AtRest);
        // Another reply since, which has not stood yet.
        shown.See(Stamp, Look([.. Parked, Ended(), Runs(), Reply("AGAIN")]), At(14), At(14));
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, Stamp));
        // Nor does a clock that was set back.
        shown.See(Stamp, Look([.. Parked, Ended(), Runs(), Reply("AGAIN")]), At(-100), At(-100));
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, Stamp));
    }

    public static TheoryData<object[]> AtWork => new()
    {
        { [] },
        { [User("go")] },
        { [User("go"), Calls("run_command"), Runs()] },
        { [User("go"), Calls("run_command"), Runs(), Reply("half", "RUNNING")] },
        { [User("go"), Calls("run_command"), Runs(), Reply("half", "CANCELED")] },
        { [User("go"), Calls("run_command"), Runs(), Reply("", "ERROR")] },
        { [User("go"), Calls("run_command"), Runs(), Calls("ask_question")] },
        // Its command ended, which begins a turn; and that turn's reply, with none started again.
        { [.. Parked, Ended()] },
        { [.. Parked, Ended(), Reply("WOKEN")] },
        { [.. Parked, User("on")] }
    };

    [Theory]
    [MemberData(nameof(AtWork))]
    public void ATurnThatIsNotOverWithAReply_StaysAsReported(object[] steps) => Assert.Equal(PaneState.Working, After(3600, Look(steps)));

    [Fact]
    public void AnOrdinaryCommandInTheBackground_StaysAsReported()
    {
        object[] build = [User("go"), Calls("run_command"), Runs("npm run build"), Reply("It builds.")];
        Assert.Equal(PaneState.Working, After(3600, Look(build, waits: false)));
        // By its place held alone, or by the transcript alone, no waiting command is certain.
        Assert.Equal(PaneState.Working, After(3600, Look(build)));
        Assert.Equal(PaneState.Working, After(3600, Look(Parked, waits: false)));
    }

    private static object Compacted(string quotes) => new { source = "SYSTEM", type = "CHECKPOINT", status = "DONE", created_at = "2026-12-24T05:00:04Z", content = "# Resuming from a compaction\n\n" + quotes };

    /// <summary>The summary names the waiting command's task, which runs on. The user's own compaction after the reply begins no turn.</summary>
    [Fact]
    public void ACompaction_LeavesALeadWhoseReplyStands_AtRest()
    {
        var summary = Compacted("It runs as \"" + Session + "/task-2\".");
        foreach (var steps in new object[][] { [User("go"), Calls("run_command"), Runs(), summary, Calls("ls"), Reply("PARKED")], [.. Parked, User("/compact"), summary] })
        {
            Assert.Equal(PaneState.Working, After(2.9, Look(steps)));
            Assert.Equal(PaneState.Idle, After(3, Look(steps)));
            Assert.Equal(PaneState.Working, After(3600, Look(steps, waits: false)));
        }
        // The turn goes on behind it, or its command has ended.
        Assert.Equal(PaneState.Working, After(3600, Look([User("go"), Calls("run_command"), Runs(), summary])));
        Assert.Equal(PaneState.Working, After(3600, Look([.. Parked, User("on"), summary])));
        Assert.Equal(PaneState.Working, After(3600, Look([.. Parked, Ended(), summary, Reply("WOKEN")])));
    }

    /// <summary>Started long before the user's last message, the command is found for the display too, by its hold on the pane's place.</summary>
    [Fact]
    public void ACommandStartedLongAgo_IsSeen_WhileItHoldsThePlace()
    {
        Reports(Session, process: 77);
        Transcript(Session, [.. Parked, .. Enumerable.Range(0, 300).Select(_ => Reply(new string('x', 1000))), User("on"), Reply("PARKED")]);
        var lead = Lead(new PaneRecord { LaunchedAt = T0 });
        Assert.False(lead.See(new())!.Value.Turn.Standby);
        using var host = new StandbyHost(_root, PaneId);
        using var seat = new FileStream(StandbyFiles.Seat(_root, PaneId), FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.True(StandbyFiles.Hold(seat, Session));
        Assert.Equal((AgyTurnState.Ended, At(3)), lead.See(new())!.Value.Turn is var turn ? (turn.State, turn.StandbyAt) : default);
        Assert.False((lead with { LaunchedAt = At(10) }).See(new())!.Value.Turn.Standby);
    }

    [Fact]
    public void WithoutEvidence_StaysAsReported()
    {
        Assert.Equal(PaneState.Working, After(4 * 3600, null));
        // And what was seen before counts no more.
        var shown = Resting();
        shown.See(Stamp, null, At(14), At(14));
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, Stamp));
        shown.See(Stamp, Look(Parked), At(15), At(15));
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, Stamp));
    }

    [Fact]
    public void AnotherConversationsReply_IsNoEvidence()
    {
        Assert.Equal(PaneState.Working, After(3600, Look(Parked, Other)));
        // Where the carrier has not found one yet, the look itself is certain.
        Assert.Equal(PaneState.Idle, After(3600, Look(Parked, Other), Stamp with { Conversation = null }));
        var shown = new AgyDisplayPresence("agy");
        shown.See(Stamp with { Conversation = null }, Look(Parked), At(10), At(10));
        shown.See(Stamp with { Conversation = null }, Look(Parked, Other), At(14), At(14));
        Assert.False(shown.AtRest);
    }

    [Fact]
    public void WhatTheUserSentLast_HasToBeInTheTranscript()
    {
        // Written at 5: a request of 6 is not in it yet, however long the reply before it has stood.
        Assert.Equal(PaneState.Working, After(3600, Look(Parked, entered: At(6))));
        Assert.Equal(PaneState.Idle, After(3600, Look(Parked, entered: At(4))));
        Assert.Equal(PaneState.Working, After(3600, Look(Parked, entered: At(4)) with { WrittenAt = null }));
    }

    public static TheoryData<AgyDisplayStamp> Changes => new()
    {
        // The user types, a wake goes, other work is reported, the pane is linked to another conversation or found in one, and it runs anew.
        Stamp with { Input = 5 },
        Stamp with { Wake = "wake" },
        Stamp with { WorkingSince = At(20) },
        Stamp with { Place = Stamp.Place with { IdentityRevision = 2 } },
        Stamp with { Conversation = Other },
        Stamp with { Conversation = null },
        Stamp with { Place = new(new RunKey("pane", 2), 1) },
        Stamp with { Reported = ProgramState.Blocked },
        Stamp with { Reported = null }
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void AnyChange_EndsItAtOnce_AndForGood(AgyDisplayStamp now)
    {
        var shown = Resting();
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, now));
        // Back as it was, it has to be seen anew.
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, Stamp));
        Assert.Null(shown.Reply);
    }

    [Fact]
    public void AWakeUnderWay_IsNoRest() => Assert.Equal(PaneState.Working, After(3600, Look(Parked), Stamp with { Wake = "wake" }));

    [Fact]
    public void AfterAChange_ItSettlesAnew()
    {
        var (shown, typed) = (Resting(), Stamp with { Input = 5 });
        shown.See(typed, Look(Parked), At(20), At(20));
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, typed));
        shown.See(typed, Look(Parked), At(23), At(23));
        Assert.Equal(PaneState.Idle, shown.Shown(PaneState.Working, typed));
        shown.Forget();
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, typed));
    }

    [Theory]
    [InlineData(PaneState.Blocked)]
    [InlineData(PaneState.Error)]
    [InlineData(PaneState.Attention)]
    [InlineData(PaneState.Done)]
    [InlineData(PaneState.Idle)]
    public void OnlyWork_IsShownOtherwise(PaneState state) => Assert.Equal(state, Resting().Shown(state, Stamp));

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("opencode")]
    [InlineData("grok")]
    [InlineData("shell")]
    [InlineData(null)]
    public void EveryOtherAgent_IsShownAsItReports(string? tool) => Assert.Equal(PaneState.Working, After(3600, Look(Parked), tool: tool));

    [Fact]
    public void ThePanesOwnPresence_StaysAsReported()
    {
        var tracker = new PresenceTracker("agy", selected: false);
        tracker.Input(At(0));
        tracker.Report(new ProgramStatus(ProgramState.Working), At(1));
        var stamp = Stamp with { Reported = tracker.Reported, WorkingSince = tracker.Timing!.WorkingSince };
        var shown = new AgyDisplayPresence("agy");
        shown.See(stamp, Look(Parked), At(10), At(10));
        shown.See(stamp, Look(Parked), At(13), At(13));
        Assert.Equal(PaneState.Idle, shown.Shown(tracker.State(At(13)), stamp));
        Assert.Equal((PaneState.Working, 0), (tracker.State(At(4 * 3600)), tracker.TurnsEnded));
        // A prompt is shown as it comes, and its header words with it.
        tracker.Report(new ProgramStatus(ProgramState.Blocked), At(4 * 3600 + 1));
        Assert.Equal(PaneState.Blocked, shown.Shown(tracker.State(At(4 * 3600 + 1)), stamp with { Reported = tracker.Reported }));
        Assert.Equal(1, tracker.TurnsEnded);
    }

    // How long a look takes, and what overtakes it.

    [Fact]
    public async Task ASlowRead_IsNoTimeTheReplyHasStood()
    {
        var (shown, now) = (new AgyDisplayPresence("agy"), 10.0);
        async Task<PaneState> Looks(double from, double find, double confirm = 0)
        {
            now = from;
            var look = Look(Parked);
            Assert.True(await shown.LookAsync(Stamp, () => Stamp, () => { now += find; return Task.FromResult<AgySeen?>(look.Seen); }, _ => { now += confirm; return Task.FromResult<AgyDisplayLook?>(look); }, () => At(now)));
            return shown.Shown(PaneState.Working, Stamp);
        }
        // Begun at 10, and read at 15 only: it is known to stand since then.
        Assert.Equal(PaneState.Working, await Looks(10, find: 4, confirm: 1));
        Assert.Equal(PaneState.Working, await Looks(15.4, find: 0));
        Assert.Equal(PaneState.Working, await Looks(17.9, find: 0));
        // Nor does a later look that is slow say more than that it stood as that began.
        Assert.Equal(PaneState.Working, await Looks(17.9, find: 30));
        Assert.Equal(PaneState.Idle, await Looks(18, find: 0));
    }

    /// <summary>What a pane keeps of its launch, as the window has it: a wake goes by it.</summary>
    private sealed class PaneRecord
    {
        public AgyDisplayStamp? Now = Stamp;
        public int? Process;
        public DateTimeOffset ReadAt, LaunchedAt = DateTimeOffset.UtcNow.AddMinutes(-1);

        public void LaunchAgain()
        {
            Now = Stamp with { Place = new(new RunKey("pane", 2), 1) };
            (Process, ReadAt, LaunchedAt) = (null, default, DateTimeOffset.UtcNow);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ALaunchDuringALook_DropsIt_AndNothingOfThePaneIsChanged(int overtaken)
    {
        // The status line of the launch before names its process, which a wake's look would learn.
        Reports(Session, process: 77);
        Transcript(Session, Parked);
        var (pane, shown, marks) = (new PaneRecord(), Resting(), new AgyLeadMarks());
        var (steps, found) = (new List<string>(), (AgySeen?)null);
        TaskCompletionSource[] gates = [new(), new()];
        async Task<AgySeen?> Find()
        {
            steps.Add("find");
            var lead = Lead(pane);
            await gates[0].Task;
            return found = await Task.Run(() => lead.See(marks));
        }
        async Task<AgyDisplayLook?> Confirm(AgySeen seen)
        {
            steps.Add("confirm");
            await gates[1].Task;
            return new(seen, true, At(5), null);
        }

        if (overtaken == 0) pane.LaunchAgain();
        var look = shown.LookAsync(Stamp, () => pane.Now, Find, Confirm, () => At(4 * 3600));
        if (overtaken == 1) { Assert.False(look.IsCompleted); pane.LaunchAgain(); }
        gates[0].SetResult();
        if (overtaken == 2)
        {
            Assert.True(SpinWait.SpinUntil(() => steps.Contains("confirm"), 10_000));
            Assert.False(look.IsCompleted);
            // Read whole, by the process the reading named, and none of that is the pane's.
            Assert.Equal((Session, true), (found!.Value.Session, found.Value.Turn.Standby));
            Assert.Equal((null, default), (pane.Process, pane.ReadAt));
            pane.LaunchAgain();
        }
        var launched = pane.LaunchedAt;
        gates[1].SetResult();

        Assert.False(await look);
        // What was left of the look is not begun, and what it found is not taken.
        Assert.Equal(overtaken switch { 0 => [], 1 => ["find"], _ => new[] { "find", "confirm" } }, steps);
        Assert.Equal((null, false), (shown.Reply, shown.AtRest));
        Assert.Equal(PaneState.Working, shown.Shown(PaneState.Working, pane.Now!.Value));
        Assert.Equal((null, default, launched), (pane.Process, pane.ReadAt, pane.LaunchedAt));
        // Once the launch is over altogether, no more is there to look at.
        pane.Now = null;
        Assert.False(await shown.LookAsync(Stamp, () => pane.Now, () => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), () => At(0)));
    }

    [Fact]
    public void TheLeadsProcess_IsLearnedForTheLookAlone()
    {
        // The pane's own conversation is told by 77, which has gone on to another; a program inside the pane reports later still.
        Reports(Session, process: 77, ago: 30);
        Reports(Other, process: 77, ago: 20);
        Reports(Third, process: 88, ago: 10);
        Transcript(Other, Parked);
        var lead = Lead(new PaneRecord());
        Assert.Equal(Other, lead.See(new())?.Session);
        Assert.Null(lead.Process);
        // One the pane was told later stands against an older reading, and a reading of before the launch tells nothing.
        Assert.Equal(Third, (lead with { Process = 88, ProcessReadAt = DateTimeOffset.UtcNow }).See(new())?.Session);
        Assert.Equal(Third, (lead with { Reports = null }).See(new())?.Session);
    }

    // The launch marks.

    private const string Third = "33333333-3333-4333-8333-333333333333", PaneId = "0f1e2d3c4b5a69788776655443322110", Mark = "sic-abcdefghjkmn", OtherMark = "sic-pqrstuvwxyz2";
    private static readonly AgentDefinition Agy = new("agy", "agy", "agy", [], "");

    private static object[] Ls(string mark, string pane = PaneId) =>
    [
        new { source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE", tool_calls = new[] { new { name = "call_mcp_tool", args = new { ServerName = "sicterm_sicterm", ToolName = "ls" } } } },
        new { source = "MODEL", type = "GENERIC", status = "DONE", content = "Created At: 2026-12-24T05:00:00Z\n" + JsonSerializer.Serialize(new { pane = "local:" + pane, lead_mark = mark }) }
    ];

    private string Transcript(string session, params object[] steps)
    {
        var path = TranscriptTail.AgyTranscript(_root, session);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, string.Concat(steps.Select(step => JsonSerializer.Serialize(step) + "\n")));
        return path;
    }

    private void Reports(string session, int process, double ago = 5)
    {
        Directory.CreateDirectory(ClaudeStatusLine.ContextFolder(_root));
        File.WriteAllText(ClaudeStatusLine.ContextFile(_root, session)!, ContextWindow.Serialize(new(session, 10, null, null, "gemini", DateTimeOffset.UtcNow.AddSeconds(-ago), PaneId, process)));
    }

    private AgyDisplayLead Lead(PaneRecord pane) => new(new SavedPane(PaneId, "agy", "", _root, _root, Session), Session, _root, pane.LaunchedAt, pane.Process, pane.ReadAt, new HashSet<string>(), Mark);

    /// <summary>As the marks kept say, which has to be as the whole transcript does.</summary>
    private SessionEvidence Of(AgyLeadMarks marks, string session = Session)
    {
        var said = marks.Of(_root, session, Mark, PaneId);
        Assert.Equal(AgyHistoryReader.LeadEvidenceOf(Agy with { HistoryDirectory = _root }, session, Mark, PaneId), said);
        return said;
    }

    [Fact]
    public void ALeadKnownByItsMarkAlone_IsReadOnce_UntilATranscriptIsWritten()
    {
        // No status line: the conversation is found by the mark in it. Another program's, begun in the folder before it, is looked through too.
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        File.WriteAllLines(Path.Combine(_root, AgyHistoryReader.HistoryFile), new[] { Other, Session }.Select(id => JsonSerializer.Serialize(new { display = "go", timestamp = at, workspace = _root, conversationId = id })));
        object[] much = [.. Enumerable.Repeat(User(new string('x', 1000)), 400)];
        var size = new FileInfo(Transcript(Other, [.. Ls(OtherMark, "9f0e1d2c3b4a49588776655443322110"), .. much])).Length + new FileInfo(Transcript(Session, [.. Ls(Mark), .. much, .. Parked])).Length;
        var (lead, marks) = (Lead(new PaneRecord()) with { Reports = null }, new AgyLeadMarks());
        Assert.Equal(Session, lead.See(marks)?.Session);
        var first = marks.Read;
        Assert.InRange(first, size, size + 1024);
        for (var look = 0; look < 50; look++) Assert.Equal(Session, lead.See(marks)?.Session);
        Assert.Equal(first, marks.Read);
        // What goes on at work is read anew, once for each time it was written, and the one beside it is not.
        var again = new FileInfo(Transcript(Other, User("more"))).Length;
        for (var look = 0; look < 50; look++) Assert.Equal(Session, lead.See(marks)?.Session);
        Assert.Equal(first + again, marks.Read);
    }

    [Fact]
    public void AMarkAddedLater_CountsAsInTheWholeTranscript()
    {
        var marks = new AgyLeadMarks();
        Assert.Equal(SessionEvidence.Unknown, Of(marks));
        Transcript(Session, User("go"));
        Assert.Equal(SessionEvidence.Unknown, Of(marks));
        // The call, and in a later look what it gave, of which half a line is no evidence yet.
        var (ours, line) = (Ls(Mark), JsonSerializer.Serialize(Ls(Mark)[1]) + "\n");
        var path = Transcript(Session, ours[0]);
        Assert.Equal(SessionEvidence.Unknown, Of(marks));
        File.AppendAllText(path, line[..40]);
        Assert.Equal(SessionEvidence.Unknown, marks.Of(_root, Session, Mark, PaneId));
        File.AppendAllText(path, line[40..]);
        Assert.Equal(SessionEvidence.Ours, Of(marks));
        // Resumed in another pane, and back.
        Transcript(Session, Ls(OtherMark));
        Assert.Equal(SessionEvidence.NotOurs, Of(marks));
        Transcript(Session, [Reply("Zwölf."), .. Ls(Mark)]);
        Assert.Equal(SessionEvidence.Ours, Of(marks));
    }

    [Fact]
    public void ATranscriptThatIsAnotherNow_IsReadAnew()
    {
        var marks = new AgyLeadMarks();
        var path = Transcript(Session, [.. Ls(Mark), User("go"), Reply("done")]);
        Assert.Equal(SessionEvidence.Ours, Of(marks));
        // Shorter, longer with another end where it was read to, and gone.
        File.WriteAllText(path, "");
        Transcript(Session, Ls(OtherMark));
        Assert.Equal(SessionEvidence.NotOurs, Of(marks));
        File.WriteAllText(path, "");
        Transcript(Session, [User(new string('y', 2000)), .. Ls(Mark)]);
        Assert.Equal(SessionEvidence.Ours, Of(marks));
        File.Delete(path);
        Assert.Equal(SessionEvidence.Unknown, Of(marks));
        Transcript(Session, Ls(OtherMark));
        Assert.Equal(SessionEvidence.NotOurs, Of(marks));
        Assert.Equal(SessionEvidence.Unknown, marks.Of(_root, @"..\elsewhere", Mark, PaneId));
    }

    [Fact]
    public void AnEarlierMarkRewrittenAtTheSameLength_IsReadAnew()
    {
        var marks = new AgyLeadMarks();
        var path = Transcript(Session, [.. Ls(Mark), User(new string('x', 1000)), Reply("done")]);
        Assert.Equal(SessionEvidence.Ours, Of(marks));
        var (before, created, written, read) = (File.ReadAllBytes(path), File.GetCreationTimeUtc(path), File.GetLastWriteTimeUtc(path), marks.Read);
        // In place, so that only the mark and the date of the last write are others: the file, its length and its end stay.
        Assert.Equal(Mark.Length, OtherMark.Length);
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            file.Seek(before.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Mark)), SeekOrigin.Begin);
            file.Write(Encoding.UTF8.GetBytes(OtherMark));
        }
        File.SetLastWriteTimeUtc(path, written.AddSeconds(1));
        var after = File.ReadAllBytes(path);
        Assert.Equal((created, before.Length), (File.GetCreationTimeUtc(path), after.Length));
        Assert.Equal(before[^256..], after[^256..]);
        Assert.NotEqual(before, after);
        Assert.Equal(SessionEvidence.NotOurs, Of(marks));
        Assert.Equal(read + after.Length, marks.Read);
        // And not again while it stays as it is.
        Assert.Equal(SessionEvidence.NotOurs, Of(marks));
        Assert.Equal(read + after.Length, marks.Read);
    }
}
