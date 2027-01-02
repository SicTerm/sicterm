using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What counts as an agent's finished reply, by its own record, on synthetic records in a folder of the test's own.</summary>
[Collection(RealTimeLimits.Name)]
public sealed class FinishedReplyReaderTests : IDisposable
{
    private const string Session = "01234567-89ab-4def-8123-456789abcdef", OpenCodeSession = "ses_ef18561f8ffeGZqmbqg6IknrnW";
    private const string At = "2026-12-28T10:00:00Z";
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");

    private readonly string _home = Path.Combine(Path.GetTempPath(), "sic-finished-" + Guid.NewGuid().ToString("N"));
    private readonly string? _copiesBefore = GrokHistoryReader.CopyFolderOverride;

    public FinishedReplyReaderTests()
    {
        Directory.CreateDirectory(_home);
        GrokHistoryReader.CopyFolderOverride = Path.Combine(_home, "copies");
    }

    public void Dispose()
    {
        GrokHistoryReader.CopyFolderOverride = _copiesBefore;
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_home, true); } catch (IOException) { }
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private string PathOf(string tool) => tool switch
    {
        "claude" => Path.Combine(_home, "projects", "C--Work-cobalt", Session + ".jsonl"),
        "codex" => Path.Combine(_home, "sessions", "2026", "12", "28", "rollout-2026-12-28T10-00-00-" + Session + ".jsonl"),
        _ => TranscriptTail.AgyTranscript(_home, Session)
    };

    private string Write(string tool, params string[] lines)
    {
        var path = PathOf(tool);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string[] head = tool switch { "claude" => [Prompt("Begin", id: "u0")], "codex" => [Json(new { timestamp = At, type = "session_meta", payload = new { id = Session } })], _ => [] };
        File.WriteAllText(path, string.Concat(head.Concat(lines).Select(line => line + "\n")));
        return path;
    }

    private FinishedReplyResult Read(string tool, int count = 1) => FinishedReplyReader.Read(tool, _home, tool == "opencode" ? OpenCodeSession : Session, count: count);

    private static void Is(FinishedReplyResult result, bool newer, params string[] replies)
    {
        Assert.Equal(replies, result.Replies.Select(reply => reply.Markdown));
        Assert.Equal((replies.Length > 0 ? FinishedReplyStatus.Ready : FinishedReplyStatus.None, newer), (result.Status, result.NewerWorkInProgress));
    }

    // ---- Claude Code ----

    private static string Prompt(object content, string id = "u", bool meta = false, bool side = false, bool summary = false) =>
        Json(new { type = "user", uuid = id, sessionId = Session, timestamp = At, isMeta = meta, isSidechain = side, isCompactSummary = summary, message = new { role = "user", content } });

    private static string Says(string id, string? stop, params object[] blocks) =>
        Json(new { type = "assistant", sessionId = Session, timestamp = At, message = new { id, role = "assistant", model = "claude-test", stop_reason = stop, content = blocks } });

    private static object Words(string text) => new { type = "text", text };
    private static object Thinks(string text) => new { type = "thinking", thinking = text };
    private static readonly object Tool = new { type = "tool_use", id = "x", name = "Read", input = new { } };
    private static readonly object[] ToolResult = [new { type = "tool_result", tool_use_id = "x", content = "ok" }];
    private static string Note(string subtype) => Json(new { type = "system", subtype, timestamp = At });

    [Fact]
    public void Claude_JoinsTheTextOfOneMessage_AndLeavesOutTheRest()
    {
        Write("claude", Says("m1", "tool_use", Words("Looking.")), Says("m1", "tool_use", Tool), Prompt(ToolResult),
            Says("m2", null, Thinks("PRIVATE")), Says("m2", null, Words("First part.")),
            Json(new { type = "assistant", isSidechain = true, sessionId = Session, timestamp = At, message = new { id = "s1", model = "claude-test", stop_reason = "end_turn", content = new[] { Words("Of a sub-agent.") } } }),
            Says("m2", "end_turn", Words("Second part.")), Note("turn_duration"));
        var result = Read("claude");
        Is(result, false, "First part.\nSecond part.");
        var reply = result.Replies[0];
        Assert.Equal((Session, "m2", "claude-test", DateTimeOffset.Parse(At, System.Globalization.CultureInfo.InvariantCulture)), (reply.SessionId, reply.TurnKey, reply.Model, reply.EndedAt!.Value));
        Assert.False(result.HasEarlier);
        Assert.DoesNotContain("part", result.ToString() + reply);
    }

    public static TheoryData<string, string[]> ClaudeUnfinished => new()
    {
        { "asked", [Prompt("Next")] },
        { "being written", [Prompt("Next"), Says("m2", null, Words("So far"))] },
        { "calling a tool", [Prompt("Next"), Says("m2", "tool_use", Words("Looking."), Tool)] },
        { "after a tool", [Prompt("Next"), Says("m2", "tool_use", Tool), Prompt(ToolResult)] },
        { "thinking alone", [Prompt("Next"), Says("m2", "end_turn", Thinks("PRIVATE"))] },
        { "cut at its length", [Prompt("Next"), Says("m2", "max_tokens", Words("So far"))] },
        { "interrupted", [Prompt("Next"), Says("m2", null, Words("So far")), Prompt("[Request interrupted by user]")] },
        { "interrupted at a tool", [Prompt("Next"), Says("m2", "tool_use", Tool), Prompt(new object[] { ToolResult[0], Words("[Request interrupted by user for tool use]") })] },
        { "failed", [Prompt("Next"), Json(new { type = "assistant", isApiErrorMessage = true, timestamp = At, message = new { id = "e", model = "<synthetic>", stop_reason = "end_turn", content = new[] { Words("Usage limit reached.") } } })] },
        { "a background task's notice", [Prompt("<task-notification>\n<summary>Done</summary>\n</task-notification>")] },
        { "sent back by a Stop hook", [Prompt("Next"), Says("m2", "end_turn", Words("Too early.")), Prompt("Stop hook feedback:\nrun the tests", meta: true), Note("stop_hook_summary")] },
        { "going on after a Stop hook", [Prompt("Next"), Says("m2", "end_turn", Words("Too early.")), Prompt("Stop hook feedback:\nrun the tests", meta: true), Says("m3", "tool_use", Tool)] }
    };

    [Theory]
    [MemberData(nameof(ClaudeUnfinished))]
    public void Claude_ANewerTurnWithoutAReply_IsSaid(string what, string[] lines)
    {
        Write("claude", [Says("m1", "end_turn", Words("Earlier.")), Note("turn_duration"), .. lines]);
        var result = Read("claude", 5);
        Assert.True(result is { NewerWorkInProgress: true, Replies: [{ Markdown: "Earlier." }] }, what + ": " + result);
        Write("claude", lines);
        Is(Read("claude"), true);
    }

    [Fact]
    public void Claude_WhatIsNoTurn_ChangesNothing()
    {
        Write("claude", Says("m1", "end_turn", Words("Done.")), Note("stop_hook_summary"), Note("turn_duration"),
            Prompt("<command-name>/model</command-name>"), Prompt("<local-command-stdout>Set</local-command-stdout>"), Prompt("<bash-input>ls</bash-input>"),
            Prompt("<local-command-caveat>Generated</local-command-caveat>", meta: true), Note("compact_boundary"), Prompt("A summary of it all", summary: true), Prompt("Of a sub-agent", side: true),
            Json(new { type = "assistant", timestamp = At, message = new { id = "n", model = "<synthetic>", stop_reason = "stop_sequence", content = new[] { Words("No response requested.") } } }));
        Is(Read("claude"), false, "Done.");
    }

    [Fact]
    public void Claude_AStopHookThatHadItGoOn_LeavesOnlyTheLastWords()
    {
        Write("claude", Says("m1", "end_turn", Words("Too early.")), Prompt("Stop hook feedback:\nrun the tests", meta: true), Note("stop_hook_summary"), Says("m2", "end_turn", Words("Tests pass.")), Note("turn_duration"));
        Is(Read("claude", 5), false, "Tests pass.");
    }

    [Fact]
    public void SeveralAreGivenNewestFirst_AndNoMoreThanFive()
    {
        Write("claude", [.. Enumerable.Range(1, 7).SelectMany(i => new[] { Prompt("Ask " + i), Says("m" + i, "end_turn", Words("Reply " + i)) })]);
        var three = Read("claude", 3);
        Is(three, false, "Reply 7", "Reply 6", "Reply 5");
        Assert.True(three.HasEarlier);
        Assert.Equal(FinishedReplyReader.Most, Read("claude", 50).Replies.Count);
        Assert.Single(Read("claude", 0).Replies);
    }

    [Fact]
    public void Claude_OnlyTheSessionsOwnFileIsRead()
    {
        var path = Write("claude", Says("m1", "end_turn", Words("Done.")));
        var elsewhere = Path.Combine(_home, "elsewhere.jsonl");
        File.WriteAllText(elsewhere, Says("m9", "end_turn", Words("Not this.")) + "\n");
        // A path that is not the session's place is passed over for the one that is.
        Is(FinishedReplyReader.Read("claude", _home, Session, elsewhere), false, "Done.");
        // The place is right, and it holds another session.
        File.WriteAllText(path, File.ReadAllText(path).Replace(Session, "11234567-89ab-4def-8123-456789abcdef", StringComparison.Ordinal));
        Assert.Equal(FinishedReplyStatus.Missing, Read("claude").Status);
        Assert.Equal(FinishedReplyStatus.Missing, FinishedReplyReader.Read("claude", _home, "not-a-session").Status);
        Assert.Equal(FinishedReplyStatus.Missing, FinishedReplyReader.Read("codex", _home, Session).Status);
    }

    // ---- the end of a file ----

    [Fact]
    public void ALongTail_IsReadFurtherBack_AndNeverFromTheMiddleOfAMessage()
    {
        // The reply is behind more than the first half MiB, and the first part read begins within it.
        var filler = Enumerable.Range(0, 30).Select(i => Says("t" + i, "tool_use", Words(new string('x', 30_000)), Tool)).ToArray();
        Write("claude", [Says("m1", null, Words("First part.")), Says("m1", "end_turn", Words("Second part.")), Note("turn_duration"), Prompt("Next"), .. filler]);
        Is(Read("claude"), true, "First part.\nSecond part.");

        // The first part read holds the message's second line, and not its first.
        var second = new string('y', 200_000);
        Write("claude", [Says("m1", null, Words("First part." + new string('x', 400_000))), Says("m1", "end_turn", Words(second)), Note("turn_duration")]);
        var whole = Read("claude");
        Assert.StartsWith("First part.", Assert.Single(whole.Replies).Markdown);
        Assert.EndsWith(second, whole.Replies[0].Markdown);
    }

    [Fact]
    public void PastTheMostThatIsRead_NoneIsFound_AndThatIsSaid()
    {
        var filler = Enumerable.Range(0, 10).Select(i => Says("t" + i, "tool_use", Words(new string('x', 900_000)), Tool)).ToArray();
        Write("claude", [Says("m1", "end_turn", Words("Long ago.")), Prompt("Next"), .. filler]);
        var result = Read("claude");
        Is(result, true);
        Assert.True(result.HasEarlier);
    }

    [Fact]
    public void AnUnfinishedOrDamagedLastRecord_IsRefused()
    {
        var path = Write("claude", Says("m1", "end_turn", Words("Done.")));
        var whole = File.ReadAllText(path);
        File.WriteAllText(path, whole + "{\"type\":\"user\",\"mess");
        Assert.Equal((FinishedReplyStatus.Unavailable, 0), (Read("claude").Status, Read("claude").Replies.Count));
        File.WriteAllText(path, whole + "{\"type\":\"user\",\"mess\n");
        Assert.Equal(FinishedReplyStatus.Unavailable, Read("claude").Status);
        // Damage further back leaves the turns after it as they are.
        File.WriteAllText(path, "{damaged\n" + whole);
        Is(Read("claude"), false, "Done.");
        File.WriteAllText(path, whole + "{damaged\n" + Prompt("Next") + "\n" + Says("m2", "end_turn", Words("Whole.")) + "\n");
        Is(Read("claude"), false, "Whole.");
    }

    [Fact]
    public void AFileThatGrowsWhileItIsRead_IsReadOnceMore()
    {
        var path = Write("claude", Says("m1", "end_turn", Words("First.")));
        var reads = 0;
        var result = FinishedReplyReader.Read("claude", _home, Session, null, 1, () => { if (++reads == 1) File.AppendAllText(path, Prompt("Next") + "\n" + Says("m2", "end_turn", Words("Second.")) + "\n"); });
        Is(result, false, "Second.");
        Assert.Equal(2, reads);
        // Growing still: what was read is not said to be the newest.
        reads = 0;
        result = FinishedReplyReader.Read("claude", _home, Session, null, 1, () => { reads++; File.AppendAllText(path, Prompt("Again") + "\n"); });
        Is(result, true, "Second.");
        Assert.Equal(2, reads);
        // Another file in its place both times.
        var text = File.ReadAllText(path);
        result = FinishedReplyReader.Read("claude", _home, Session, null, 1, () => File.WriteAllText(path, text = text[..text.LastIndexOf('\n', text.Length - 2)] + "\n"));
        Assert.Equal(FinishedReplyStatus.Unavailable, result.Status);
    }

    // ---- whose file it is ----

    private const string OtherSession = "11234567-89ab-4def-8123-456789abcdef";

    /// <summary>That tool's file, whole, with one finished reply, of <paramref name="session"/>.</summary>
    private static string FileFor(string tool, string session, string reply) => (tool == "claude"
        ? Lines(Prompt("Begin"), Says("m1", "end_turn", Words(reply)), Note("turn_duration"))
        : Lines(Json(new { timestamp = At, type = "session_meta", payload = new { id = Session } }), Started("t1"), Ended("t1", reply))).Replace(Session, session, StringComparison.Ordinal);

    [Theory]
    [InlineData("claude", 1, false)]
    [InlineData("claude", 1, true)]
    [InlineData("claude", 2, false)]
    [InlineData("claude", 2, true)]
    [InlineData("codex", 1, false)]
    [InlineData("codex", 1, true)]
    [InlineData("codex", 2, false)]
    [InlineData("codex", 2, true)]
    public void AFileReplacedByAnothersBetweenReads_GivesNoReplyOfEither(string tool, int after, bool inPlace)
    {
        var path = Write(tool);
        File.WriteAllText(path, FileFor(tool, Session, "Mine."));
        Is(Read(tool), false, "Mine.");
        var reads = 0;
        var result = FinishedReplyReader.Read(tool, _home, Session, path, 1, () =>
        {
            reads++;
            // For a replacement after the second read, the first has to have something to be read again for.
            if (reads < after) { File.AppendAllText(path, "\n"); return; }
            if (reads > after) return;
            var others = FileFor(tool, OtherSession, "Another conversation's, and longer than the one that stood here before it.");
            if (inPlace) { File.WriteAllText(path, others); return; }
            var made = Path.Combine(_home, "made.jsonl");
            File.WriteAllText(made, others);
            File.Move(made, path, overwrite: true);
        });
        Assert.Equal((FinishedReplyStatus.Missing, 0, false), (result.Status, result.Replies.Count, result.NewerWorkInProgress));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Claude_RecordsOfTwoConversations_GiveNoReply()
    {
        string Of(string line) => line.Replace(Session, OtherSession, StringComparison.Ordinal);
        var mine = Says("m1", "end_turn", Words("Mine."));
        foreach (var lines in new string[][] { [mine, Of(Prompt("Next")), Of(Says("m2", "end_turn", Words("Another's.")))], [Of(Says("m0", "end_turn", Words("Another's."))), Prompt("Next"), mine] })
        {
            Write("claude", lines);
            Assert.Equal((FinishedReplyStatus.Unavailable, 0), (Read("claude").Status, Read("claude").Replies.Count));
        }
    }

    [Fact]
    public void Codex_ASecondSessionMeta_IsRefusedUnlessItIsItsOwn_HoweverFarBack()
    {
        string Meta(string id) => Json(new { timestamp = At, type = "session_meta", payload = new { id } });
        Write("codex", Meta(Session), Started("t1"), Ended("t1", "Mine."));
        Is(Read("codex"), false, "Mine.");
        Write("codex", Started("t1"), Ended("t1", "Mine."), Meta(OtherSession), Started("t2"), Ended("t2", "Another's."));
        Assert.Equal((FinishedReplyStatus.Unavailable, 0), (Read("codex").Status, Read("codex").Replies.Count));
        // Before the part that is read for the newest reply; and only quoted in a message, which is no such record.
        var filler = Enumerable.Range(0, 30).Select(i => Event(new { type = "agent_reasoning", text = new string('x', 30_000) + "\"session_meta\"" })).ToArray();
        Write("codex", [Started("t1"), .. filler, Ended("t1", "Mine.")]);
        Is(Read("codex"), false, "Mine.");
        Write("codex", [Meta(OtherSession), Started("t1"), .. filler, Ended("t1", "Mine.")]);
        Assert.Equal((FinishedReplyStatus.Unavailable, 0), (Read("codex").Status, Read("codex").Replies.Count));
    }

    /// <summary>Records of a turn, <paramref name="count"/> times 30,000 characters of them, that say nothing of its reply.</summary>
    private static string[] Filler(int count = 30) => [.. Enumerable.Range(0, count).Select(_ => Event(new { type = "agent_reasoning", text = new string('x', 30_000) }))];

    [Fact]
    public void Codex_ATurnLongerThanTheFirstPartRead_IsReadFromItsBeginning()
    {
        var wake = new WakeMessage(WakeMessage.NewId()).Text;
        string[] before = [Queued("t1", "user"), Typed("Ask"), Ended("t1", "Earlier.")];
        FinishedReplyResult After(params string[] lines) { Write("codex", [.. before, .. lines]); return Read("codex"); }

        // Aborted, by any name, or its last words a comment on its progress: said more than half a MiB before its end.
        Is(After([Started("t2"), Aborted("t2"), .. Filler(), Ended("t2", "Cut short")]), true, "Earlier.");
        Is(After([Started("t2"), Aborted(null), .. Filler(), Ended("t2", "Cut short")]), true, "Earlier.");
        Is(After([Started("t2"), Event(new { type = "agent_message", message = "Looking.", phase = "commentary" }), .. Filler(), Ended("t2", "Looking.")]), true, "Earlier.");
        // Begun by a wake, and by a wake with the user's words after it.
        var woken = After([Queued("t2"), Typed(wake), .. Filler(), Ended("t2", "Collected.")]);
        Is(woken, false, "Collected.");
        Assert.True(woken.Replies[0].Woken);
        var asked = After([Queued("t2"), Typed(wake), Typed("And this"), .. Filler(), Ended("t2", "Both.")]);
        Is(asked, false, "Both.");
        Assert.False(asked.Replies[0].Woken);
        // Nothing of the kind.
        Is(After([Started("t2"), .. Filler(), Ended("t2", "Whole.")]), false, "Whole.");
        // The newest turn is short, and the long one before it is asked for as well.
        Write("codex", [.. before, Started("t2"), Aborted("t2"), .. Filler(), Ended("t2", "Cut short"), Started("t3"), Ended("t3", "Newest.")]);
        Is(Read("codex"), false, "Newest.");
        Is(Read("codex", 2), false, "Newest.", "Earlier.");
    }

    [Fact]
    public void Codex_ATurnLongerThanTheMostThatIsRead_GivesTheReplyItEndsOn()
    {
        Write("codex", [Started("t1"), Ended("t1", "Earlier."), Started("t2"), .. Filler(300), Ended("t2", "Whole.")]);
        var result = Read("codex");
        Is(result, false, "Whole.");
        Assert.True(result.HasEarlier);
    }

    [Fact]
    public void Claude_ARecordOfClaudeCodesOwn_IsNoReply_WhateverItSaysOfItsEnd()
    {
        static string Meta(string line) { var record = JsonNode.Parse(line)!; record["isMeta"] = true; return record.ToJsonString(); }
        static string Of(string line) => line.Replace(Session, OtherSession, StringComparison.Ordinal);
        var mine = Says("m1", "end_turn", Words("Mine."));
        foreach (var own in new[] { Meta(Of(Says("m2", "end_turn", Words("Another's.")))), Meta(Says("m2", "end_turn", Words("Not said."))) })
        {
            Write("claude", mine, own);
            Is(Read("claude", 5), false, "Mine.");
            Write("claude", mine, Note("turn_duration"), Prompt("Next"), own);
            Is(Read("claude", 5), true, "Mine.");
            // Between the parts of a message it is no part of it.
            Write("claude", Says("m1", null, Words("First part.")), own, Says("m1", "end_turn", Words("Second part.")));
            Is(Read("claude", 5), false, "First part.\nSecond part.");
            Write("claude", own);
            Is(Read("claude", 5), true);
        }
        // The user's of that kind still count: a Stop hook takes the reply away.
        Write("claude", mine, Prompt("Stop hook feedback:\nrun the tests", meta: true));
        Is(Read("claude", 5), true);
    }

    [Fact]
    public void AHistoryInADistributionsShare_IsNotLookedAt_BeforeTheCheckEither()
    {
        const string share = @"\\wsl.localhost\NoSuchDistribution\home\me\.claude", file = share + @"\projects\-home-me\" + Session + ".jsonl";
        AgentDefinition Agent(string home) => new("claude", "Claude Code", "claude", [], home);
        Conversation Kept(string home, string source) => new("claude", Session, "", null, default, default, source, home, "");
        var looks = 0;
        ResumeVerdict Look(AgentDefinition agent, Conversation? entry, string session) { looks++; return ResumeVerdict.Ready; }
        foreach (var (home, entry) in new (string, Conversation?)[]
        {
            (share, null), (share, Kept(share, file)), (share.Replace('\\', '/'), null), (_home, Kept(share, file)), (_home, Kept(_home, file)), (_home, Kept(share, "")),
            (share.Replace("wsl.localhost", "wsl$", StringComparison.Ordinal), null)
        })
        {
            Assert.False(FinishedReplyReader.MayLook(home, entry));
            Assert.Equal(ResumeVerdict.Unavailable, FinishedReplyReader.Check(Agent(home), entry, Session, Look));
            Assert.Equal(ResumeVerdict.Unavailable, FinishedReplyReader.Check(Agent(home), entry, Session));
        }
        Assert.Equal(0, looks);
        Assert.Equal(ResumeVerdict.Ready, FinishedReplyReader.Check(Agent(_home), Kept(_home, PathOf("claude")), Session, Look));
        Assert.Equal(1, looks);
        // On this PC it is the check a resume makes.
        Assert.Equal(ResumeVerdict.SourceMissing, FinishedReplyReader.Check(Agent(_home), Kept(_home, PathOf("claude")), Session));
        Write("claude", Says("m1", "end_turn", Words("Done.")));
        Assert.Equal(ResumeVerdict.Ready, FinishedReplyReader.Check(Agent(_home), Kept(_home, PathOf("claude")), Session));
    }

    // ---- Codex ----

    private static string Event(object payload) => Json(new { timestamp = At, type = "event_msg", payload });
    private static string Started(string turn) => Event(new { type = "task_started", turn_id = turn });
    private static string Ended(string turn, string? last) => Event(new { type = "task_complete", turn_id = turn, last_agent_message = last });

    [Fact]
    public void Codex_TakesATurnsLastMessage()
    {
        Write("codex", Started("t1"), Json(new { timestamp = At, type = "turn_context", payload = new { model = "gpt-test" } }), Event(new { type = "user_message", message = "Plan it" }),
            Event(new { type = "agent_message", message = "Looking.", phase = "commentary" }), Event(new { type = "agent_message", message = "Planned.", phase = "final_answer" }), Ended("t1", "Planned."));
        var result = Read("codex");
        Is(result, false, "Planned.");
        Assert.Equal(("t1", "gpt-test"), (result.Replies[0].TurnKey, result.Replies[0].Model));
    }

    public static TheoryData<string, string[]> CodexUnfinished => new()
    {
        { "running", [Started("t2"), Event(new { type = "user_message", message = "Next" }), Event(new { type = "agent_message", message = "So far" })] },
        { "aborted", [Started("t2"), Event(new { type = "turn_aborted", turn_id = "t2", reason = "interrupted" })] },
        { "failed", [Started("t2"), Event(new { type = "task_complete", turn_id = "t2", last_agent_message = "Partial", error = new { codex_error_info = "unknown" } })] },
        { "at its limit", [Started("t2"), Event(new { type = "task_complete", turn_id = "t2", last_agent_message = (string?)null, error = new { codex_error_info = "usage_limit_exceeded" } })] },
        { "empty", [Started("t2"), Ended("t2", "  ")] },
        { "without words", [Started("t2"), Ended("t2", null)] },
        { "commentary", [Started("t2"), Event(new { type = "agent_message", message = "Looking.", phase = "commentary" }), Ended("t2", "Looking.")] },
        { "a prompt newly written", [Event(new { type = "item_completed", item = new { type = "UserMessage", content = new[] { new { type = "text", text = "Next" } } } })] }
    };

    [Theory]
    [MemberData(nameof(CodexUnfinished))]
    public void Codex_ANewerTurnWithoutAReply_IsSaid(string what, string[] lines)
    {
        Write("codex", [Started("t1"), Ended("t1", "Earlier."), .. lines]);
        var result = Read("codex", 5);
        Assert.True(result is { NewerWorkInProgress: true, Replies: [{ Markdown: "Earlier." }] }, what + ": " + result);
    }

    private static string Aborted(string? turn) => Event(new { type = "turn_aborted", turn_id = turn, reason = "interrupted" });
    private static string Queued(string turn, string trigger = "queue") => Event(new { type = "task_started", turn_id = turn, turn_attribution = new { turn_id = turn, turn_trigger = trigger } });
    private static string Typed(string text) => Event(new { type = "item_completed", item = new { type = "UserMessage", content = new[] { new { type = "text", text } } } });

    [Fact]
    public void Codex_AnEndOfAnAbortedTurn_IsNoReply()
    {
        // Named, or the turn under way.
        foreach (var (cut, end) in new (string?, string?)[] { ("t2", "t2"), ("t2", null), (null, "t2"), (null, null) })
        {
            Write("codex", Started("t1"), Ended("t1", "Earlier."), Started("t2"), Aborted(cut), Event(new { type = "task_complete", turn_id = end, last_agent_message = "Cut short" }));
            Is(Read("codex", 5), true, "Earlier.");
        }
        // The turn after it is not taken for it.
        Write("codex", Started("t1"), Aborted("t1"), Started("t2"), Ended("t2", "Whole."));
        Is(Read("codex", 5), false, "Whole.");
        // Its end comes once the next turn runs, and ends neither.
        Write("codex", Started("t1"), Ended("t1", "Earlier."), Started("t2"), Aborted("t2"), Started("t3"), Ended("t2", "Cut short"));
        Is(Read("codex", 5), true, "Earlier.");
        // A turn begun without an id, with one in any, all or none of the records after it.
        var unnamed = Event(new { type = "task_started" });
        foreach (var cut in new[] { null, "t2" })
            foreach (var end in new[] { null, "t2", "t3" })
            {
                Write("codex", Started("t1"), Ended("t1", "Earlier."), unnamed, Aborted(cut), Event(new { type = "task_complete", turn_id = end, last_agent_message = "Cut short" }));
                Is(Read("codex", 5), true, "Earlier.");
            }
        // The one after it is another turn, and one that was not aborted has its reply under any name.
        Write("codex", unnamed, Aborted(null), unnamed, Ended("t2", "Whole."));
        Is(Read("codex", 5), false, "Whole.");
    }

    [Fact]
    public void Codex_AnEndOfAnotherTurnThanTheOneUnderWay_IsNoReply()
    {
        Write("codex", Started("t1"), Ended("t1", "Earlier."), Started("t2"), Ended("t0", "Of another turn"));
        Is(Read("codex", 5), true, "Earlier.");
        // One turn has one reply, however often its end is written.
        Write("codex", Started("t1"), Ended("t1", "First words."), Ended("t1", "Last words."));
        Is(Read("codex", 5), false, "Last words.");
    }

    private static string Undone(object? turns) => Event(new { type = "thread_rolled_back", num_turns = turns });

    /// <summary>Codex takes the last turns back that the user wrote in: a turn without a reply among them counts, and a compaction goes with the turn before it uncounted.</summary>
    [Fact]
    public void Codex_TurnsTheUserUndid_HaveNoReply()
    {
        string[] Turn(int number, string? last) => [Started("t" + number), Typed("Ask " + number), Ended("t" + number, last)];
        string[] two = [.. Turn(1, "First."), .. Turn(2, "Second.")], cut = [Started("t3"), Typed("Ask 3"), Aborted("t3")], compacted = [Started("c"), Event(new { type = "context_compacted" }), Ended("c", null)];
        FinishedReplyResult After(params string[] lines) { Write("codex", [.. two, .. lines]); return Read("codex", 5); }
        Is(After(Undone(1)), true, "First.");
        // It does not say how many, or says none: one, as the session's view has it.
        Is(After(Undone(null)), true, "First.");
        Is(After(Undone(0)), true, "First.");
        Is(After(Undone(2)), true);
        Is(After(Undone(9)), true);
        // One after the other.
        Is(After(Undone(1), Undone(1)), true);
        // Cut off, failed, or ended without a word.
        Is(After([.. cut, Undone(1)]), true, "Second.", "First.");
        Is(After([.. cut, Undone(2)]), true, "First.");
        Is(After([.. Turn(3, null), Undone(2)]), true, "First.");
        Is(After([.. compacted, Undone(1)]), true, "First.");
        // What comes after stands, and its end is its own alone.
        Is(After([Undone(1), .. Turn(3, "Third.")]), false, "Third.", "First.");
        Is(After(Undone(1), Ended("t2", "Second.")), true, "First.");
        // The turns are further back than the first part that is read, and the one before the undone ones with them.
        Is(After([.. Filler(), Undone(1)]), true, "First.");
        Is(After([Started("t3"), Typed("Ask 3"), .. Filler(), Ended("t3", "Third."), Undone(2)]), true, "First.");
    }

    [Fact]
    public void Codex_ATurnBegunByAWake_IsToldFromTheUsers()
    {
        var wake = new WakeMessage(WakeMessage.NewId()).Text;
        string[] before = [Queued("t1", "user"), Typed("Ask"), Ended("t1", "Mine.")];
        bool[] Woken(params string[] lines) { Write("codex", [.. before, .. lines]); return [.. Read("codex", 5).Replies.Select(reply => reply.Woken)]; }

        Assert.Equal([true, false], Woken(Queued("t2"), Typed(wake), Ended("t2", "Collected.")));
        Is(Read("codex"), false, "Collected.");
        // The older form of the record.
        Assert.Equal([true, false], Woken(Queued("t2"), Event(new { type = "user_message", message = wake }), Ended("t2", "Collected.")));
        // The user wrote in it as well, queued a message of their own, or typed the very words.
        Assert.Equal([false, false], Woken(Queued("t2"), Typed(wake), Typed("And this"), Ended("t2", "Both.")));
        Assert.Equal([false, false], Woken(Queued("t2"), Typed("My own"), Ended("t2", "Yours.")));
        Assert.Equal([false, false], Woken(Queued("t2", "user"), Typed(wake), Ended("t2", "Typed.")));
        // The next turn is not of the wake.
        Assert.Equal([false, true, false], Woken(Queued("t2"), Typed(wake), Ended("t2", "Collected."), Queued("t3", "user"), Typed("Next"), Ended("t3", "Next done.")));
    }

    [Fact]
    public void Codex_AWakeWithoutAReply_LeavesTheOneBeforeItAsEarlier()
    {
        var wake = new WakeMessage(WakeMessage.NewId()).Text;
        foreach (var lines in new string[][] { [], [Aborted("t2")], [Aborted("t2"), Ended("t2", "Cut short")], [Ended("t2", null)], [Ended("t2", wake)] })
        {
            Write("codex", [Queued("t1", "user"), Typed("Ask"), Ended("t1", "Mine."), Queued("t2"), Typed(wake), .. lines]);
            var result = Read("codex", 5);
            Is(result, true, "Mine.");
            Assert.False(result.Replies[0].Woken);
        }
    }

    [Fact]
    public void Codex_ARolloutOfAnotherSession_IsNotRead()
    {
        var path = Write("codex", Started("t1"), Ended("t1", "Done."));
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"id\":\"" + Session, "\"id\":\"11234567-89ab-4def-8123-456789abcdef", StringComparison.Ordinal));
        Assert.Equal(FinishedReplyStatus.Missing, Read("codex").Status);
    }

    // ---- Antigravity ----

    private static string Step(int index, string source, string type, string? content, string? status = "DONE", params string[] calls) =>
        Json(new { step_index = index, source, type, status, created_at = At, model = "gemini-test", content, tool_calls = calls.Select(name => new { name }) });

    [Fact]
    public void Agy_ReadsTheFullTranscript_AndNotTheOther()
    {
        var path = Write("agy", Step(0, "USER_EXPLICIT", "USER_INPUT", "Ask"), Step(1, "MODEL", "PLANNER_RESPONSE", "Looking.", "DONE", "view_file"), Step(2, "MODEL", "GENERIC", "output"), Step(3, "MODEL", "PLANNER_RESPONSE", "Whole answer."));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "transcript.jsonl"), Step(3, "MODEL", "PLANNER_RESPONSE", "Whole <truncated>") + "\n");
        var result = Read("agy", 5);
        Is(result, false, "Whole answer.");
        Assert.Equal(("step-3", "gemini-test"), (result.Replies[0].TurnKey, result.Replies[0].Model));
        File.Delete(path);
        Assert.Equal(FinishedReplyStatus.Missing, Read("agy").Status);
    }

    public static TheoryData<string, string[]> AgyUnfinished => new()
    {
        { "asked", [] },
        { "running", [Step(3, "MODEL", "PLANNER_RESPONSE", "So far", "RUNNING")] },
        { "stopped", [Step(3, "MODEL", "PLANNER_RESPONSE", "So far", "CANCELED")] },
        { "failed", [Step(3, "MODEL", "PLANNER_RESPONSE", "So far", "ERROR")] },
        { "calling a tool", [Step(3, "MODEL", "PLANNER_RESPONSE", "Looking.", "DONE", "view_file")] },
        { "asking", [Step(3, "MODEL", "PLANNER_RESPONSE", "Which?", "DONE", "ask_question")] },
        { "without words", [Step(3, "MODEL", "PLANNER_RESPONSE", "")] },
        { "sent back by a Stop hook", [Step(3, "MODEL", "PLANNER_RESPONSE", "Too early."), Step(4, "SYSTEM", "SYSTEM_MESSAGE", "[Message] content=" + AgyStopHook.Kept + "wait")] }
    };

    [Theory]
    [MemberData(nameof(AgyUnfinished))]
    public void Agy_ANewerTurnWithoutAReply_IsSaid(string what, string[] lines)
    {
        Write("agy", [Step(0, "USER_EXPLICIT", "USER_INPUT", "Ask"), Step(1, "MODEL", "PLANNER_RESPONSE", "Earlier."), Step(2, "USER_EXPLICIT", "USER_INPUT", "Next"), .. lines]);
        var result = Read("agy", 5);
        Assert.True(result is { NewerWorkInProgress: true, Replies: [{ Markdown: "Earlier." }] }, what + ": " + result);
    }

    /// <summary>A command's output, or the summary of a compaction, may quote what a Stop hook said: the reply before it stands, and what follows is the next turn's.</summary>
    [Fact]
    public void Agy_AHooksWordsInACommandsOutput_TakeNoReplyAway()
    {
        var words = AgyStopHook.Kept + AgyStopHook.WaitReason;
        const string head = "[Message] timestamp=T sender=x priority=P content=";
        foreach (var (type, content) in new[]
                 {
                     ("SYSTEM_MESSAGE", head + "Task id \"x/task-3\" finished with result:\nCommand output:\n" + words), ("SYSTEM_MESSAGE", head + "Task id \"x/task-3\" finished with result:\n[Message] content=" + words),
                     ("SYSTEM_MESSAGE", head + "Background command is still running: " + words), ("CHECKPOINT", "# Resuming\n[Message] content=" + words)
                 })
        {
            string[] lines = [Step(0, "USER_EXPLICIT", "USER_INPUT", "Ask"), Step(1, "MODEL", "PLANNER_RESPONSE", "First."), Step(2, "SYSTEM", type, content)];
            Write("agy", lines);
            Is(Read("agy"), true, "First.");
            Write("agy", [.. lines, Step(3, "MODEL", "PLANNER_RESPONSE", "Second.")]);
            Assert.Equal(["Second.", "First."], Read("agy", 5).Replies.Select(reply => reply.Markdown));
        }
    }

    [Fact]
    public void Agy_ASystemMessageAfterAReply_BeginsTheNextTurn()
    {
        string[] lines = [Step(0, "USER_EXPLICIT", "USER_INPUT", "Ask"), Step(1, "MODEL", "PLANNER_RESPONSE", "First."), Step(2, "SYSTEM", "SYSTEM_MESSAGE", "A task ended")];
        Write("agy", lines);
        Is(Read("agy"), true, "First.");
        Write("agy", [.. lines, Step(3, "MODEL", "PLANNER_RESPONSE", "Second.")]);
        Is(Read("agy", 5), false, "Second.", "First.");
    }

    // ---- OpenCode ----

    private void Sql(string text)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_home, "opencode.db"), Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = text;
        command.ExecuteNonQuery();
    }

    private void OpenCode(bool parts)
    {
        Sql("CREATE TABLE session_v2(id TEXT PRIMARY KEY,parent_id TEXT,directory TEXT,title TEXT,time_created INTEGER,time_updated INTEGER);"
            + "CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,time_created INTEGER,time_updated INTEGER,data TEXT NOT NULL);"
            + "INSERT INTO session_v2 VALUES('" + OpenCodeSession + "',NULL,'C:/Work','T',1,1);");
        if (parts) Sql("CREATE TABLE session_part(id TEXT PRIMARY KEY,message_id TEXT,session_id TEXT,ordinal INTEGER,type TEXT,data TEXT)");
    }

    private void Row(int seq, string type, object data) =>
        Sql($"INSERT INTO session_message VALUES('m{seq}','{OpenCodeSession}','{type}',{seq},{1791244279000 + seq},0,'{Json(data).Replace("'", "''")}')");

    private void Part(int message, int ordinal, string type, string text) =>
        Sql($"INSERT INTO session_part VALUES('p{message}-{ordinal}','m{message}','{OpenCodeSession}',{ordinal},'{type}','{Json(new { type, text })}')");

    private static object Said(string text, string? finish = "stop") => new { finish, model = new { id = "open-test" }, content = new object[] { new { type = "reasoning", text = "PRIVATE" }, new { type = "text", text } } };
    private static readonly object Succeeded = new { outcome = "succeeded" };

    [Fact]
    public void OpenCode_JoinsAMessagesPartsInTheirOrder()
    {
        OpenCode(parts: true);
        Row(1, "user", new { text = "Ask" });
        Row(2, "assistant", new { finish = "tool-calls", content = Array.Empty<object>() });
        Part(2, 0, "text", "Looking.");
        Row(3, "assistant", new { finish = "stop", model = new { id = "open-test" }, content = Array.Empty<object>() });
        Part(3, 2, "text", "Second.");
        Part(3, 0, "reasoning", "PRIVATE");
        Part(3, 1, "text", "First.");
        // Its end is not written yet.
        Is(Read("opencode"), true);
        Row(4, "idle", Succeeded);
        var result = Read("opencode");
        Is(result, false, "First.\nSecond.");
        Assert.Equal(("m3", "open-test", DateTimeOffset.FromUnixTimeMilliseconds(1791244279004)), (result.Replies[0].TurnKey, result.Replies[0].Model, result.Replies[0].EndedAt!.Value));
    }

    [Theory]
    [InlineData("stop", """{"outcome":"interrupted"}""")]
    [InlineData("stop", """{"outcome":"failed","error":{"type":"provider.quota"}}""")]
    [InlineData("tool-calls", """{"outcome":"succeeded"}""")]
    [InlineData(null, """{"outcome":"succeeded"}""")]
    [InlineData("stop", null)]
    public void OpenCode_ANewerTurnWithoutAReply_IsSaid(string? finish, string? idle)
    {
        // As before 2.5: the words are in the message itself.
        OpenCode(parts: false);
        Row(1, "user", new { text = "Ask" });
        Row(2, "assistant", Said("Earlier."));
        Row(3, "idle", Succeeded);
        Is(Read("opencode"), false, "Earlier.");
        Row(4, "user", new { text = "Next" });
        Is(Read("opencode"), true, "Earlier.");
        Row(5, "assistant", Said("Not this.", finish));
        if (idle is not null) Row(6, "idle", JsonNode.Parse(idle)!);
        Is(Read("opencode", 5), true, "Earlier.");
    }

    [Fact]
    public void OpenCode_LooksFurtherBack_AndOnlyInTheSession()
    {
        OpenCode(parts: false);
        Row(1, "user", new { text = "Ask" });
        Row(2, "assistant", Said("Long ago."));
        Row(3, "idle", Succeeded);
        Row(4, "user", new { text = "Next" });
        for (var seq = 5; seq < 60; seq++) Row(seq, "assistant", Said("Step", "tool-calls"));
        Is(Read("opencode"), true, "Long ago.");
        Assert.Equal(FinishedReplyStatus.Missing, FinishedReplyReader.Read("opencode", _home, "ses_ef18561f8ff0AAAAbbbbCCCCdd").Status);
    }

    // ---- Grok ----

    [Fact]
    public void Grok_TakesTheEndedTurnsOfAVerifiedSession()
    {
        using var fixture = GrokSessionFixture.Create(_home, Session, [new("One", "First."), new("Two", "Second.")]);
        var result = Read("grok", 5);
        Is(result, false, "Second.", "First.");
        Assert.Equal("grok-fixture", result.Replies[0].Model);
        // The reply is written before the turn's end: until then it is no finished one.
        fixture.Publish([new("One", "First."), new("Two", "Second."), new("Three", "So far", State: 1)]);
        Is(Read("grok"), true, "Second.");
        Assert.Equal(FinishedReplyStatus.Missing, FinishedReplyReader.Read("grok", _home, "11234567-89ab-4def-8123-456789abcdef").Status);
    }

    [Fact]
    public void Grok_ASessionThatDoesNotVerify_YieldsNothing()
    {
        using var fixture = GrokSessionFixture.Create(_home, Session, [new("One", "First.")]);
        Is(Read("grok"), false, "First.");
        var meta = Path.Combine(fixture.Folder, "meta.json");
        File.WriteAllText(meta, File.ReadAllText(meta).Replace(fixture.Root, new string('0', fixture.Root.Length), StringComparison.Ordinal));
        Assert.Equal((FinishedReplyStatus.Unavailable, 0), (Read("grok").Status, Read("grok").Replies.Count));
    }

    // ---- another host ----

    private const string FarHome = "/home/me/.claude", FarPath = FarHome + "/projects/-home-me-repo/" + Session + ".jsonl";
    private static readonly AgentDefinition Claude = new("wclaude1", "Claude Code", "/usr/bin/claude", [], FarHome, true, Tool: "claude", Host: Ubuntu);

    private static Conversation Entry(string source = "wsl:Ubuntu:" + FarPath) => new(Claude.Id, Session, "", null, default, default, source, "wsl:Ubuntu:" + FarHome, "");

    private static string Lines(params string[] lines) => string.Concat(lines.Select(line => line + "\n"));

    [Fact]
    public async Task ADistributionsReplies_AreReadThere_OverTheBridgeThereIs()
    {
        await using var far = await FarHost.StartAsync(Ubuntu);
        far.Write(FarPath, Lines(Prompt("One"), Says("m1", "end_turn", Words("Première \U0001F600")), Prompt("Two"), Says("m2", "end_turn", Words("Second.")), Prompt("Three")));
        var hosts = new HostHistory(far);
        var newest = await hosts.FinishedRepliesAsync(Claude, Entry());
        Is(newest, true, "Second.");
        Assert.True(newest.HasEarlier);
        Is(await hosts.FinishedRepliesAsync(Claude, Entry(), 5), true, "Second.", "Première \U0001F600");
        // Where it is was not known here, and is found there by its id.
        Is(await hosts.FinishedRepliesAsync(Claude, Entry("")), true, "Second.");
        Assert.All(far.Opened, kind => Assert.Equal(BridgeKind.TranscriptRead, kind));
        File.Delete(far.File(FarPath));
        Assert.Equal(FinishedReplyStatus.Missing, (await hosts.FinishedRepliesAsync(Claude, Entry())).Status);
        // Not connected: nothing is opened for it.
        var opened = far.Opened.Count;
        far.Live = false;
        Assert.Equal(FinishedReplyStatus.Offline, (await hosts.FinishedRepliesAsync(Claude, Entry())).Status);
        Assert.Equal(opened, far.Opened.Count);
    }

    [Fact]
    public async Task AReplyTooLongForALine_IsNotCut()
    {
        await using var far = await FarHost.StartAsync(Ubuntu);
        var hosts = new HostHistory(far);
        // Each fits by itself, and the two together do not.
        var (first, second) = (new string('a', 600_000), new string('b', 600_000));
        far.Write(FarPath, Lines(Prompt("One"), Says("m1", "end_turn", Words(first)), Prompt("Two"), Says("m2", "end_turn", Words(second))));
        var one = await hosts.FinishedRepliesAsync(Claude, Entry(), 5);
        Is(one, false, second);
        Assert.True(one.HasEarlier);
        far.Write(FarPath, Lines(Prompt("One"), Says("m1", "end_turn", Words("Short.")), Prompt("Two"), Says("m2", "end_turn", Words(second + second))));
        var none = await hosts.FinishedRepliesAsync(Claude, Entry());
        Assert.Equal((FinishedReplyStatus.TooLong, 0), (none.Status, none.Replies.Count));
    }

    [Fact]
    public void AnAnswerStaysUnderTheMostALineMayHave()
    {
        // Every character of these is six bytes once it is escaped.
        FinishedReplyResult Found(params int[] lengths) => new(FinishedReplyStatus.Ready, [.. lengths.Select((length, at) => new FinishedReply(Session, "t" + at, new string('é', length), null, null))], false, false);
        foreach (var lengths in new int[][] { [10], [100_000, 100_000, 10], [174_000], [174_750], [300_000], [10, 300_000] })
        {
            var fitted = AgentRequests.Fitting(Found(lengths));
            Assert.True(Encoding.UTF8.GetByteCount(BridgeLines.LineOf(new TranscriptAnswer(Finished: fitted))) < TeamProtocol.MaxLine);
            Assert.Equal(lengths.Take(fitted.Replies.Count), fitted.Replies.Select(reply => reply.Markdown.Length));
            Assert.Equal(lengths[0] == 300_000 || lengths[0] == 174_750, fitted.Status == FinishedReplyStatus.TooLong);
        }
        Assert.Equal((1, true), (AgentRequests.Fitting(Found(10, 300_000)).Replies.Count, AgentRequests.Fitting(Found(10, 300_000)).HasEarlier));
    }
}
