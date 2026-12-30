using System.Text;
using System.Text.Json;
using Sic.Core.Consult;
using Sic.Core.Sessions.Live;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What an app view shows of a Codex rollout, and what is read of one to tell which session a pane is in. The rollouts are synthetic, in a folder of the test's own.</summary>
public sealed class CodexRolloutDecoderTests : IDisposable
{
    private static readonly SessionStamp Stamp = new(new RunKey("pane-1", 1), 0);
    private const string Session = "01a2c3ad-baf2-7e23-b367-6db64eb83e01", Other = "01a2c3ad-baf2-7e23-b367-6db64eb83e02";
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

    private readonly string _home = Path.Combine(Path.GetTempPath(), "sic-codex-live-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;
    private readonly LiveReducer _shown = new(Stamp);

    public CodexRolloutDecoderTests()
    {
        _path = PathOf(Session);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private string PathOf(string session) => Path.Combine(_home, "sessions", "2026", "12", "28", "rollout-2026-12-28T10-00-00-" + session + ".jsonl");
    private static HybridLiveTarget Target(string session, string home) => new("codex", home, session, Stamp);
    private HybridLiveTarget Mine => Target(Session, _home);

    private JsonlLiveReader Reader(JsonlLiveOptions? options = null) => new(_path, Stamp, new CodexRolloutDecoder(), options, expectedSessionId: Session, namedFirst: true);

    private IReadOnlyList<LiveEvent> Look(JsonlLiveReader reader)
    {
        var events = reader.Poll();
        foreach (var live in events) _shown.Apply(live);
        return events;
    }

    private LiveSnapshot Shown(params string[] lines)
    {
        Append(lines);
        Look(Reader());
        return _shown.Snapshot();
    }

    private void Append(params string[] lines) => Write(string.Concat(lines.Select(line => line + "\n")));

    private void Write(string text)
    {
        using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    private static IReadOnlyList<string> Texts(LiveSnapshot shown, BlockKind kind) => [.. shown.Blocks.Where(block => block.Kind == kind).Select(block => block.Text)];

    private static string Line(string type, object payload, DateTimeOffset? at = null) => JsonSerializer.Serialize(new { timestamp = (at ?? Start).ToString("O"), type, payload });
    private static string Meta(string id = Session) => Line("session_meta", new { id, session_id = id, cwd = @"C:\repo" });
    private static string Event(object payload, DateTimeOffset? at = null) => Line("event_msg", payload, at);
    private static string Begins(string turn = "t1", string trigger = "user") => Event(new { type = "task_started", turn_id = turn, turn_attribution = new { turn_trigger = trigger } });
    private static string Ends(string turn = "t1", string? last = null, object? error = null) => Event(new { type = "task_complete", turn_id = turn, last_agent_message = last, error });
    private static string Model(string model, string turn = "t1") => Line("turn_context", new { turn_id = turn, model });
    private static string Item(object item, string turn = "t1", string thread = Session, DateTimeOffset? at = null) => Event(new { type = "item_completed", thread_id = thread, turn_id = turn, item }, at);
    private static string Asks(string text, string id = "u1", string turn = "t1", string thread = Session, DateTimeOffset? at = null) =>
        Item(new { type = "UserMessage", id, content = new[] { new { type = "text", text } } }, turn, thread, at);
    private static string Says(string id, string text, string turn = "t1", string thread = Session) => Item(new { type = "AgentMessage", id, content = new[] { new { type = "Text", text } }, phase = "commentary" }, turn, thread);
    private static string Response(object payload) => Line("response_item", payload);
    private static object Of(string turn) => new { turn_id = turn };
    private static string Message(string role, string? id, string text, string turn = "t1") =>
        Response(new { type = "message", id, role, content = new[] { new { type = "output_text", text } }, internal_chat_message_metadata_passthrough = Of(turn) });
    private static string Calls(string call, string input, string name = "exec", string turn = "t1") =>
        Response(new { type = "custom_tool_call", id = "ctc_" + call, call_id = call, name, input, internal_chat_message_metadata_passthrough = Of(turn) });
    private static string Gives(string call, string text, string turn = "t1") =>
        Response(new { type = "custom_tool_call_output", id = "ctco_" + call, call_id = call, output = new[] { new { type = "input_text", text } }, internal_chat_message_metadata_passthrough = Of(turn) });
    private static string Ran(string id, string status, int? exit, string output = "out", string turn = "t1") =>
        Item(new { type = "CommandExecution", id, command = new[] { "git", "status" }, status, exit_code = exit, aggregated_output = output }, turn);

    [Fact]
    public void Turn_ShowsTheUsersWordsAndTheAgentsOnce_ThoughTheRolloutHasThemTwice()
    {
        var shown = Shown(Meta(), Begins(), Message("developer", "d", "rules"), Model("gpt-fixture"), Message("user", "e", "<environment_context>"), Asks("Do it"),
            Says("m1", "Looking"), Message("assistant", "m1", "Looking"), Says("m2", "Done"), Message("assistant", "m2", "Done"), Ends(last: "Done"));
        Assert.Equal([(BlockKind.UserText, "Do it"), (BlockKind.AssistantText, "Looking"), (BlockKind.AssistantText, "Done")], shown.Blocks.Select(block => (block.Kind, block.Text)));
        Assert.All(shown.Blocks, block => Assert.Equal(("t1", true), (block.TurnId, block.Finished)));
        var turn = Assert.Single(shown.Turns);
        Assert.Equal(("t1", "gpt-fixture", TurnOutcome.Completed), (turn.TurnId, turn.Model, turn.Outcome!.Value));
    }

    [Fact]
    public void OlderRecords_WithNoItemsAndNoIds_AreShownOnceToo()
    {
        var shown = Shown(Meta(), Begins(), Event(new { type = "user_message", message = "Do it" }), Asks("Do it"), Event(new { type = "agent_message", message = "Done" }),
            Message("assistant", null, "Done"), Says("m1", "More"), Message("assistant", null, "More"), Ends(last: "More"), Begins("t2"), Asks("Do it", "u2", "t2"));
        Assert.Equal(["Do it", "Do it"], Texts(shown, BlockKind.UserText));
        Assert.Equal(["Done", "More"], Texts(shown, BlockKind.AssistantText));
    }

    [Fact]
    public void LastMessage_IsShownOnlyWhereNoWordsOfTheTurnWere()
    {
        var shown = Shown(Meta(), Begins(), Ends(last: "Only here"), Begins("t2"), Says("m1", "Said", "t2"), Ends("t2", "Said otherwise"));
        Assert.Equal(["Only here", "Said"], Texts(shown, BlockKind.AssistantText));
    }

    [Fact]
    public void Reasoning_IsItsSummaryOrElseItsText_AndNothingWhenEncrypted()
    {
        var shown = Shown(Meta(), Begins(),
            Item(new { type = "Reasoning", id = "r1", summary_text = new[] { "First", "Second" }, raw_content = new[] { "raw" } }),
            Response(new { type = "reasoning", id = "r1", summary = new[] { new { type = "summary_text", text = "First" } } }),
            Item(new { type = "Reasoning", id = "r2", summary_text = Array.Empty<string>(), raw_content = Array.Empty<string>() }),
            Response(new { type = "reasoning", id = "r2", summary = Array.Empty<string>(), encrypted_content = "gAAA" }),
            Response(new { type = "reasoning", id = "r3", summary = new[] { new { type = "summary_text", text = "Third" } } }),
            Item(new { type = "Reasoning", id = "r4", summary_text = Array.Empty<string>(), raw_content = new[] { "raw" } }));
        Assert.Equal(["First\n\nSecond", "Third", "raw"], Texts(shown, BlockKind.Thinking));
    }

    [Fact]
    public void Call_IsOpenUntilItsOutput_WhichIsLinkedByTheCallsId()
    {
        Append(Meta(), Begins(), Calls("c1", "run()"), Response(new { type = "function_call", id = "fc", call_id = "c2", name = "wait", arguments = "{\"cell\":1}" }));
        var reader = Reader();
        Look(reader);
        Assert.Equal([("c1", "exec", "run()", false), ("c2", "wait", "{\"cell\":1}", false)], _shown.Snapshot().Blocks.Select(block => (block.CallId, block.ToolName, block.Text, block.Finished)));
        // The outputs come in another order than the calls, and one in the older form, a text.
        Append(Response(new { type = "function_call_output", call_id = "c2", output = "waited" }), Gives("c1", "Script failed\nboom"));
        Look(reader);
        var blocks = _shown.Snapshot().Blocks;
        Assert.Equal([("c1", true, true), ("c2", true, null)], blocks.Where(block => block.Kind == BlockKind.ToolCall).Select(block => (block.CallId, block.Finished, block.IsError)));
        Assert.Equal([("c2", "waited", null), ("c1", "Script failed\nboom", true)], blocks.Where(block => block.Kind == BlockKind.ToolResult).Select(block => (block.CallId, block.Text, block.IsError)));
    }

    [Fact]
    public void WhatACallRan_IsInItsOutput_AndIsShownByItselfOnlyWithNoCallUnderWay()
    {
        var shown = Shown(Meta(), Begins(), Calls("c1", "run()"), Ran("exec-1", "failed", 1), Gives("c1", "Script completed\nfine"),
            Calls("c2", "ls", "shell"), Ran("c2", "failed", 2), Gives("c2", "no such folder"),
            Ran("exec-2", "completed", 0, "clean"), Ran("exec-3", "completed", 1, ""),
            Item(new { type = "McpToolCall", id = "exec-4", server = "docs", tool = "search", arguments = new { q = "x" }, status = "failed", error = new { message = "offline" } }),
            Item(new { type = "FileChange", id = "exec-5", status = "completed", changes = new Dictionary<string, object> { ["a.txt"] = new { type = "update", unified_diff = "+one" } } }),
            Item(new { type = "Extension", kind = "web.search", id = "exec-6", query = "news", results = new[] { new { title = "One", url = "https://one.example" } } }),
            Item(new { type = "SomethingNew", id = "exec-7" }));
        Assert.Equal([("c1", "exec", "run()", false), ("c2", "shell", "ls", true), ("exec-2", "command", "git status", false), ("exec-3", "command", "git status", true),
            ("exec-4", "docs/search", "{\"q\":\"x\"}", true), ("exec-5", "file change", "a.txt", false), ("exec-6", "web.search", "news", (bool?)null)],
            shown.Blocks.Where(block => block.Kind == BlockKind.ToolCall).Select(block => (block.CallId!, block.ToolName!, block.Text, block.IsError)));
        Assert.Equal([("c1", "Script completed\nfine"), ("c2", "no such folder"), ("exec-2", "clean"), ("exec-4", "offline"), ("exec-5", "+one"), ("exec-6", "One https://one.example")],
            shown.Blocks.Where(block => block.Kind == BlockKind.ToolResult).Select(block => (block.CallId!, block.Text)));
    }

    [Fact]
    public void Calls_WithNoOutput_AreDoneWithAtTheTurnsEnd_AndOnesPastTheMostToo()
    {
        Append([Meta(), Begins(), .. Enumerable.Range(0, CodexRolloutDecoder.MaxCalls + 1).Select(call => Calls("c" + call, "run()"))]);
        var reader = Reader();
        Look(reader);
        Assert.Equal(["c0"], _shown.Snapshot().Blocks.Where(block => block.Finished).Select(block => block.CallId));
        Append(Event(new { type = "turn_aborted", turn_id = "t1", reason = "interrupted" }));
        Look(reader);
        var shown = _shown.Snapshot();
        Assert.All(shown.Blocks, block => Assert.Equal((true, null), (block.Finished, block.IsError)));
        Assert.Equal((TurnOutcome.Interrupted, "interrupted"), (shown.Turns[0].Outcome!.Value, shown.Turns[0].ProviderReason));
    }

    [Fact]
    public void Ends_AreEachOfTheTurnTheyName()
    {
        var shown = Shown(Meta(), Begins(), Says("m1", "One"), Event(new { type = "turn_aborted", turn_id = "t1", reason = "interrupted" }), Ends("t1", "late"),
            Begins("t2"), Ends("t1"), Ran("exec-1", "failed", 1, turn: "t1"), Ran("exec-2", "declined", null, turn: "t2"),
            Ends("t2", null, new { message = "You are out of credits", codex_error_info = "usage_limit_exceeded" }), Begins("t3"), Begins("t4"));
        Assert.Equal([("t1", TurnOutcome.Interrupted, false), ("t2", TurnOutcome.Failed, true), ("t3", TurnOutcome.Unknown, false), ("t4", (TurnOutcome?)null, false)],
            shown.Turns.Select(turn => (turn.TurnId!, turn.Outcome, turn.ApprovalRejected)));
        Assert.Equal("usage_limit_exceeded", shown.Turns[1].ProviderReason);
        // What was run for the first turn and ended after it is the first turn's.
        Assert.Equal("t1", shown.Blocks.Single(block => block.BlockId == "call:exec-1").TurnId);
        Assert.Equal(["You are out of credits"], Texts(shown, BlockKind.Notice));
        Assert.Equal(["One"], Texts(shown, BlockKind.AssistantText));
    }

    [Fact]
    public void Error_ToldAsItHappensAndAtTheEnd_IsShownOnce_AndACompactionToo()
    {
        var shown = Shown(Meta(), Begins(), Line("compacted", new { message = "", replacement_history = new[] { new { type = "message", role = "user" } } }), Model("gpt-fixture"),
            Item(new { type = "ContextCompaction", id = "x" }), Says("m1", "On"), Line("compacted", new { message = "" }), Event(new { type = "error", message = "Lost" }), Ends("t1", null, new { message = "Lost" }),
            Event(new { type = "thread_rolled_back", num_turns = 2 }));
        Assert.Equal(["The conversation was compacted.", "The conversation was compacted.", "Lost", "The last 2 turns were taken back."], Texts(shown, BlockKind.Notice));
        Assert.Equal(TurnOutcome.Failed, shown.Turns[0].Outcome);
    }

    [Fact]
    public void Usage_IsTheTurnsAndTheWindows_AndNeverTheAccounts()
    {
        Append(Meta(), Begins(), Line("token_usage_record", new { thread_id = Session, turn_id = "t1", turn_token_usage = new { input_tokens = 100, cached_input_tokens = 60, output_tokens = 7 } }),
            Event(new { type = "token_count", info = new { last_token_usage = new { total_tokens = 90 }, model_context_window = 1000 }, rate_limits = new { limit_id = "codex", primary = new { used_percent = 5.0 } } }));
        Assert.Equal([new UsageChanged(UsageScope.Turn, false, 100, 7, null, null, null, null), new UsageChanged(UsageScope.ContextWindow, false, null, null, 90, 1000, null, null)],
            Look(Reader()).Select(live => live.Payload).OfType<UsageChanged>());
    }

    [Fact]
    public void Wake_IsAnActivity_AndNoPromptOfTheUsers()
    {
        var wake = new WakeMessage(WakeMessage.NewId()).Text;
        var shown = Shown(Meta(), Begins(trigger: "queue"), Asks(wake), Ends());
        Assert.Equal([wake], Texts(shown, BlockKind.Activity));
        Assert.Empty(Texts(shown, BlockKind.UserText));
        Assert.Empty(HybridLiveSourceFactory.Prompts(Mine));
    }

    [Fact]
    public void DamagedLines_ArePassedOver_AndOneWithNoEndWaitsForTheRestOfIt()
    {
        var whole = Says("m2", "Caf\u00E9 \U0001F680");
        Append(Meta(), Begins(), "{\"type\":\"event_msg\",\"payl", "[1]", "null", "7", "{\"type\":\"event_msg\"}", "{\"type\":\"event_msg\",\"payload\":7}", Event(new { type = "item_completed", item = 3 }),
            Item(new { type = "AgentMessage", id = 5, content = "text" }), Item(new { type = "CommandExecution", id = "exec-1", command = "x", status = 1, exit_code = "y" }),
            Response(new { type = "function_call", name = 3 }), Response(new { type = "function_call_output", output = new { } }), Response(new { type = 4 }), "\0\0\0", Says("m1", "One"));
        var reader = Reader();
        Write(whole[..^20]);
        Look(reader);
        Assert.Equal(["text", "One"], Texts(_shown.Snapshot(), BlockKind.AssistantText));
        Assert.Equal((1, 0), (reader.MalformedLines, reader.ForeignRecords));
        Write(whole[^20..] + "\n");
        Look(reader);
        Assert.Equal(["text", "One", "Caf\u00E9 \U0001F680"], Texts(_shown.Snapshot(), BlockKind.AssistantText));
    }

    [Fact]
    public void Reset_ForgetsAllOfIt_SoThatTheSameRolloutGivesTheSameAgain()
    {
        string[] lines = [Meta(), Begins(), Model("gpt-fixture"), Asks("Do it"), Says("m1", "One"), Calls("c1", "run()")];
        var decoder = new CodexRolloutDecoder();
        List<LiveChange> Read()
        {
            var changes = new List<LiveChange>();
            for (var line = 0; line < lines.Length; line++) { using var record = JsonDocument.Parse(lines[line]); decoder.Decode(record.RootElement, line, changes); }
            return changes;
        }
        var first = Read();
        decoder.Reset();
        Assert.Equal(first, Read());
    }

    [Fact]
    public void Reader_OfARolloutWrittenAnew_BeginsAgain()
    {
        Append(Meta(), Begins(), Says("m1", "Before"), Calls("c1", "run()"));
        var reader = Reader();
        Look(reader);
        File.WriteAllText(_path, Meta() + "\n" + Begins() + "\n" + Says("m1", "After") + "\n");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["After"], _shown.Snapshot().Blocks.Select(block => block.Text));
    }

    [Fact]
    public void AnotherSessionsRecords_CopiedInByAForkAsWell_AreNotShown()
    {
        var shown = Shown(Meta(), Meta(Other), Begins("p1"), Asks("theirs", turn: "p1", thread: Other), Message("assistant", "m0", "theirs too", "p1"), Ends("p1", "theirs last"),
            Says("m1", "Ours", "t1"), Message("assistant", "m2", "Ours too"), Says("m3", "another thread's", "t9", Other), Message("assistant", "m4", "and after it", "t9"));
        Assert.Equal(["Ours", "Ours too"], shown.Blocks.Select(block => block.Text));
        Assert.Equal(["t1"], shown.Turns.Select(turn => turn.TurnId));
    }

    [Fact]
    public void ALongRollout_IsReadFromTheFirstRecordThatNamesTheSession()
    {
        var filler = Message("developer", "d", new string('x', 4000));
        Append(Meta(), Begins(), Asks("long ago"), filler, Message("assistant", "m0", "whose?"), Says("m1", "Ours"), Calls("c1", "run()"));
        // The part that is read begins within the filler.
        var tail = (int)(new FileInfo(_path).Length - Encoding.UTF8.GetByteCount(Meta() + Begins() + Asks("long ago")) - 100);
        var reader = Reader(new() { SnapshotBytes = tail });
        Look(reader);
        var shown = _shown.Snapshot();
        Assert.Equal(["Ours", "run()"], shown.Blocks.Select(block => block.Text));
        Assert.Equal((1, "t1"), (reader.ForeignRecords, Assert.Single(shown.Turns).TurnId));
    }

    [Fact]
    public void ARequestToldByBothKindsOfRecord_IsOne_WhateverStandsBetweenThem_AndTheSameWordsSaidAgainAreAnother()
    {
        static string Old(string text) => Event(new { type = "user_message", message = text });
        var shown = Shown(Meta(), Old("go"), Begins(), Says("m1", "On it"), Asks("go", "u1"), Old("go"), Asks("go", "u2"), Asks("more", "u3"), Calls("c1", "run()"), Old("more"), Asks("more", "u4"), Asks("more", "u5"), Ends(),
            Begins("t2"), Asks("more", "u6", "t2"));
        Assert.Equal(["go", "go", "more", "more", "more", "more"], Texts(shown, BlockKind.UserText));
    }

    // ---- the factory ----

    private static string Unnamed(string text, DateTimeOffset at) => Event(new { type = "user_message", message = text }, at);

    [Fact]
    public async Task Open_ShowsNothingBeforeTheSessionIsNamed_NorOnceTheRolloutIsWrittenAnew()
    {
        Append(Unnamed("whose?", Start), Message("assistant", "m0", "whose too?"), Meta(), Asks("ours"));
        await using var source = HybridLiveSourceFactory.Open(Mine)!;
        var reader = Assert.IsType<JsonlLiveReader>(source.Events);
        Look(reader);
        Assert.Equal(["ours"], _shown.Snapshot().Blocks.Select(block => block.Text));
        File.WriteAllText(_path, Unnamed("whose now?", Start) + "\n");
        Assert.IsType<SourceReset>(Assert.Single(Look(reader)).Payload);
        Assert.Empty(_shown.Snapshot().Blocks);
        Append(Meta(), Asks("ours again"));
        Look(reader);
        Assert.Equal(["ours again"], _shown.Snapshot().Blocks.Select(block => block.Text));
    }

    /// <summary>Writes over a part of the rollout where it stands: the file stays the one it was, and as long as it was.</summary>
    private void WriteOver(string line, string with)
    {
        var at = File.ReadAllText(_path).IndexOf(line, StringComparison.Ordinal);
        Assert.True(at > 0 || line == File.ReadLines(_path).First());
        Assert.Equal(line.Length, with.Length);
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(at, SeekOrigin.Begin);
        stream.Write(Encoding.UTF8.GetBytes(with));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reading_OfARolloutWhoseSessionIsWrittenOverInPlace_TakesNothingByTheNameItHad(bool header)
    {
        // The id stands behind the first 512 bytes, by which the file is known, and well before the last 512.
        static string Named(string id) => Line("session_meta", new { instructions = new string('x', 600), id, cwd = @"C:\repo" });
        static string Said(string thread) => Says("m1", new string('y', 600), thread: thread);
        var filler = Message("developer", "d", new string('z', 2000));
        Append([Named(Session), filler, .. header ? [] : new[] { Said(Session), filler }]);
        await using var source = HybridLiveSourceFactory.Open(Mine)!;
        var reader = Assert.IsType<JsonlLiveReader>(source.Events);
        Look(reader);
        // Read once more with nothing changed, it is the same rollout.
        Append(Message("assistant", "m2", "ours"));
        Assert.DoesNotContain(Look(reader), live => live.Payload is SourceReset);
        Assert.Contains("ours", Texts(_shown.Snapshot(), BlockKind.AssistantText));
        Append(filler);
        Look(reader);
        var (created, bytes) = (File.GetCreationTimeUtc(_path), File.ReadAllBytes(_path));
        if (header) WriteOver(Named(Session), Named(Other)); else WriteOver(Said(Session), Said(Other));
        var after = File.ReadAllBytes(_path);
        Assert.Equal((created, bytes.Length), (File.GetCreationTimeUtc(_path), after.Length));
        Assert.True(bytes.AsSpan(0, 512).SequenceEqual(after.AsSpan(0, 512)) && bytes.AsSpan(^512).SequenceEqual(after.AsSpan(^512)) && !bytes.AsSpan().SequenceEqual(after));
        Append(Message("assistant", "m3", "theirs"), Unnamed("theirs too", Start));
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Look(reader);
        Assert.Empty(_shown.Snapshot().Blocks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reading_OfALineWhoseBeginningIsWrittenOverBeforeItsEndComes_TakesNothingByTheNameItHad(bool header)
    {
        // The name is in what was read of the line, neither in the first 512 bytes of the file nor in the last 512.
        static string Header(string id) => Line("session_meta", new { instructions = new string('x', 600), id, cwd = new string('y', 600) });
        static string Said(string thread) => Says("m1", new string('y', 600), thread: thread);
        if (!header) Append(Header(Session));
        var (ours, theirs) = header ? (Header(Session), Header(Other)) : (Said(Session), Said(Other));
        Write(ours[..^20]);
        var reader = Reader();
        Look(reader);
        Assert.Equal(20, ours.Length - (reader.ReadOffset - reader.CommittedOffset));
        var (created, before) = (File.GetCreationTimeUtc(_path), File.ReadAllBytes(_path));
        WriteOver(ours[..^20], theirs[..^20]);
        var after = File.ReadAllBytes(_path);
        Assert.Equal(created, File.GetCreationTimeUtc(_path));
        Assert.True(before.AsSpan(0, 512).SequenceEqual(after.AsSpan(0, 512)) && before.AsSpan(^512).SequenceEqual(after.AsSpan(^512)) && !before.AsSpan().SequenceEqual(after));
        // The rest of it, and what follows it, come before the next look.
        Append(theirs[^20..], Message("assistant", "m2", "theirs"), Unnamed("theirs too", Start));
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Look(reader);
        Assert.Empty(_shown.Snapshot().Blocks);
        Assert.Equal(3, reader.ForeignRecords);
    }

    [Fact]
    public void Prompts_OfAnItemThatIsReplayed_AreOne_ThoughItOnlyToldAgainWhatWasThere()
    {
        var proof = new PaneProof();
        proof.Began("codex", Session, Start.AddMinutes(-5));
        proof.Entered(DraftSubmit.Text, blocked: false, Start);
        var (before, later) = (Start.AddSeconds(-2), Start.AddSeconds(1));
        Append(Meta(), Begins(), Unnamed("go", before), Asks("go", "u1", at: before), Asks("go", "u1", at: later));
        Assert.Equal([before], HybridLiveSourceFactory.Prompts(Mine).Select(prompt => prompt.At!.Value));
        // However much came between, in a later turn, and with the same words said anew before it: that is still one more alone, and its item belongs to it.
        Append([.. Enumerable.Range(0, CodexRolloutDecoder.MaxGiven + 1).Select(said => Says("m" + said, "said " + said)), Ends(), Begins("t2"), Ends("t2"), Begins("t3"),
            Unnamed("go", before.AddSeconds(1)), Asks("go", "u1", at: later), Asks("go", "u2", "t3", at: later)]);
        Assert.Equal([before, before.AddSeconds(1)], HybridLiveSourceFactory.Prompts(Mine).Select(prompt => prompt.At!.Value));
        Assert.False(proof.Holds(Session, HybridLiveSourceFactory.Prompts(Mine), TimeSpan.Zero));
        Look(Reader());
        Assert.Equal(["t1", "t2", "t3"], _shown.Snapshot().Turns.Select(turn => turn.TurnId));
        Append(Asks("go", "u3", "t3", at: later));
        Assert.True(proof.Holds(Session, HybridLiveSourceFactory.Prompts(Mine), TimeSpan.Zero));
    }

    [Fact]
    public void Prompts_BeforeTheSessionIsNamed_ProveNothing()
    {
        var proof = new PaneProof();
        proof.Began("codex", Session, Start.AddMinutes(-5));
        proof.Entered(DraftSubmit.Text, blocked: false, Start);
        Append(Unnamed("whose?", Start.AddSeconds(1)), Meta());
        Assert.False(proof.Holds(Session, HybridLiveSourceFactory.Prompts(Mine), TimeSpan.Zero));
        Assert.Empty(HybridLiveSourceFactory.Prompts(Mine));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Prompts_ToldTwice_AreOneOfTheTimeOfTheFirst_SoThatTheSecondProvesNothing(bool between)
    {
        var proof = new PaneProof();
        proof.Began("codex", Session, Start.AddMinutes(-5));
        proof.Entered(DraftSubmit.Text, blocked: false, Start);
        Append(Meta(), Begins(), Unnamed("before", Start.AddSeconds(-1)));
        if (between) Append(Says("m1", "On it"));
        Append(Asks("before", at: Start.AddSeconds(1)));
        Assert.Equal(("before", Start.AddSeconds(-1)), Assert.Single(HybridLiveSourceFactory.Prompts(Mine).Select(prompt => (prompt.Text, prompt.At!.Value))));
        Assert.False(proof.Holds(Session, HybridLiveSourceFactory.Prompts(Mine), TimeSpan.Zero));
    }

    [Theory]
    [InlineData(700_000, false, true)]
    [InlineData(5_000_000, false, false)]
    [InlineData(5_000_000, true, false)]
    public void Open_LooksForTheSessionOnlyInTheRolloutsBeginning(int length, bool lines, bool found)
    {
        // A first record that is no JSON, in one line or in many.
        var filler = lines ? string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", length / 100)) : new string('x', length) + "\n";
        Write(filler);
        Append(Meta(), Asks("ours"));
        Assert.Equal(found, TranscriptTail.CodexOfSession(_home, Session, null) is not null);
        Assert.Equal(found, HybridLiveSourceFactory.Open(Mine) is not null);
    }

    [Fact]
    public async Task Open_ReadsTheRolloutOfThatSessionAlone_ToTheAgentsExit()
    {
        Assert.Null(HybridLiveSourceFactory.Open(Mine));
        File.WriteAllText(PathOf(Other), Meta(Other) + "\n" + Says("m", "theirs", thread: Other) + "\n");
        Assert.Null(HybridLiveSourceFactory.Open(Mine));
        Append(Meta(), Begins(), Says("m1", "Ours"));
        await using var source = Assert.IsType<HybridLiveSource>(HybridLiveSourceFactory.Open(Mine));
        Assert.False(source.StartsLate);
        Append(Ends(last: "Ours"));
        source.Finish();
        await foreach (var live in source.Events.ReadAsync(CancellationToken.None)) _shown.Apply(live);
        Assert.Equal(["Ours"], _shown.Snapshot().Blocks.Select(block => block.Text));
        Assert.Equal(TurnOutcome.Completed, _shown.Snapshot().Turns[0].Outcome);
        await using var late = HybridLiveSourceFactory.Open(Mine, new() { SnapshotBytes = 100 });
        // Known once it is read.
        late!.Finish();
        await foreach (var _ in late.Events.ReadAsync(CancellationToken.None)) { }
        Assert.False(source.StartsLate);
        Assert.True(late.StartsLate);
    }

    [Fact]
    public void Open_OfARolloutThatIsNotCertain_IsNull()
    {
        // Named as the session's, and of another by what it holds.
        Append(Meta(Other), Says("m", "theirs"));
        Assert.Null(HybridLiveSourceFactory.Open(Mine));
        Assert.Empty(HybridLiveSourceFactory.Prompts(Mine));
        File.WriteAllText(_path, Meta() + "\n");
        Assert.NotNull(HybridLiveSourceFactory.Open(Mine));
        Assert.Null(HybridLiveSourceFactory.Open(Target("..", _home)));
        // Two of the same name: neither is it for certain.
        var second = Path.Combine(_home, "sessions", "2026", "12", "29", Path.GetFileName(_path));
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.Copy(_path, second);
        Assert.Null(HybridLiveSourceFactory.Open(Mine));
    }

    [Fact]
    public void Prompts_ProveThePane_ByWhatTheUserAskedInThatSessionSinceTheEnter()
    {
        var proof = new PaneProof();
        proof.Began("codex", Session, Start.AddMinutes(-5));
        proof.Entered(DraftSubmit.Text, blocked: false, Start);
        bool Proved() => proof.Holds(Session, HybridLiveSourceFactory.Prompts(Mine), TimeSpan.Zero);
        Assert.False(Proved());
        var later = Start.AddSeconds(1);
        Append(Meta(), Begins(), Asks("before", at: Start.AddSeconds(-1)), Message("user", "e", "<environment_context>"), Asks("theirs", "u2", thread: Other, at: later),
            Event(new { type = "user_message", message = "after theirs" }, later));
        Assert.Equal(["before"], HybridLiveSourceFactory.Prompts(Mine).Select(prompt => prompt.Text));
        Assert.False(Proved());
        Append(Asks(TranscriptTail.CodexQuestionReply + "yes", "u3", at: later));
        var answer = HybridLiveSourceFactory.Prompts(Mine)[^1];
        // An answer to Codex's own question asks for nothing, and is the user's all the same.
        Assert.Equal(("user", false, later), (answer.Role, answer.IsUserPrompt, answer.At!.Value));
        Assert.True(Proved());
    }
}
