using System.Text;
using System.Text.Json;
using Sic.Core.Sessions.Live;
using Sic.Core.Sessions.Runtime;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Following a JSONL transcript as it is written, and Claude Code's records in it. The transcripts are synthetic, in a folder of the test's own.</summary>
public sealed class JsonlLiveReaderTests : IDisposable
{
    private static readonly SessionStamp Stamp = new(new RunKey("pane-1", 1), 0);
    private const string Session = "5d0c5c0e-8a51-4a0b-9f0e-3c1f0f7f0a01";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sic-live-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;
    private readonly LiveReducer _shown = new(Stamp);
    private int _records;

    public JsonlLiveReaderTests()
    {
        Directory.CreateDirectory(_folder);
        _path = Path.Combine(_folder, Session + ".jsonl");
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private JsonlLiveReader Reader(JsonlLiveOptions? options = null) => new(_path, Stamp, new ClaudeLiveDecoder(), options);

    /// <summary>One look, taken in to what is shown.</summary>
    private IReadOnlyList<LiveEvent> Look(JsonlLiveReader reader)
    {
        var events = reader.Poll();
        foreach (var live in events) _shown.Apply(live);
        return events;
    }

    private IReadOnlyList<string> Texts(BlockKind kind) => [.. _shown.Snapshot().Blocks.Where(block => block.Kind == kind).Select(block => block.Text)];

    private void Append(string text) => Append(Encoding.UTF8.GetBytes(text));

    private void Append(byte[] bytes)
    {
        using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(bytes);
    }

    private string User(object content, string session = Session, bool meta = false, bool sidechain = false) =>
        JsonSerializer.Serialize(new { type = "user", uuid = "u" + ++_records, sessionId = session, isMeta = meta, isSidechain = sidechain, timestamp = "2026-12-28T10:00:00Z", message = new { role = "user", content } });

    private string Says(string id, object block, string? stop, string model = "claude-fixture", bool sidechain = false) =>
        JsonSerializer.Serialize(new { type = "assistant", uuid = "a" + ++_records, sessionId = Session, isSidechain = sidechain, timestamp = "2026-12-28T10:00:01Z", message = new { id, model, role = "assistant", stop_reason = stop, content = new[] { block } } });

    private static object Words(string text) => new { type = "text", text };
    private static object Calls(string id, string command) => new { type = "tool_use", id, name = "Bash", input = new { command } };
    private static object Gives(string id, string text, bool failed = false) => new { type = "tool_result", tool_use_id = id, content = text, is_error = failed };
    private static string Notes(string subtype) => JsonSerializer.Serialize(new { type = "system", subtype, sessionId = Session, content = "Noted" });

    /// <summary>A record written with its characters as they are, not escaped, so that they take several bytes.</summary>
    private static string Raw(string uuid, string text) =>
        "{\"type\":\"assistant\",\"uuid\":\"" + uuid + "\",\"sessionId\":\"" + Session + "\",\"message\":{\"id\":\"m-" + uuid + "\",\"model\":\"claude-fixture\",\"role\":\"assistant\",\"stop_reason\":null,\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}]}}";

    [Fact]
    public void Read_ByteByByte_GivesTheSameEventsAsReadAtOnce_AndNoCharacterInHalf()
    {
        var bytes = Encoding.UTF8.GetBytes(Raw("a", "Caf\u00E9 \u65E5\u672C \U0001F600") + "\n" + Raw("b", "\U0001F680 done") + "\r\n");
        var reader = Reader();
        File.WriteAllBytes(_path, []);
        var events = new List<LiveEvent>();
        foreach (var one in bytes) { Append([one]); events.AddRange(Look(reader)); }
        Assert.Equal(["Caf\u00E9 \u65E5\u672C \U0001F600", "\U0001F680 done"], Texts(BlockKind.AssistantText));
        Assert.Equal(0, reader.MalformedLines);
        Assert.Equal(Enumerable.Range(1, events.Count).Select(number => (long)number), events.Select(live => live.Sequence));
        Assert.Equal(Reader().Poll(), events);
        Assert.Equal((bytes.Length, bytes.Length), ((int)reader.ReadOffset, (int)reader.CommittedOffset));
    }

    [Fact]
    public void Read_ALineWithNoEndWaitsForTheRestOfIt()
    {
        var (first, second) = (Raw("a", "One"), Raw("b", "Two"));
        // Whole JSON, but nothing says yet that it is the whole line.
        Append(first + "\n" + second);
        var reader = Reader();
        Look(reader);
        Assert.Equal(["One"], Texts(BlockKind.AssistantText));
        Assert.Equal((first.Length + 1, first.Length + 1 + second.Length), ((int)reader.CommittedOffset, (int)reader.ReadOffset));
        Assert.Empty(Look(reader));
        Append("\n");
        Look(reader);
        Assert.Equal(["One", "Two"], Texts(BlockKind.AssistantText));
        Assert.Equal(reader.ReadOffset, reader.CommittedOffset);
    }

    [Fact]
    public void Read_AMarkAtTheStartAndWindowsLineEndsAndEmptyLinesAreNoPartOfARecord()
    {
        Append([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(Raw("a", "One") + "\r\n\r\n\n" + Raw("b", "Two") + "\r\n")]);
        var reader = Reader();
        Look(reader);
        Assert.Equal(["One", "Two"], Texts(BlockKind.AssistantText));
        Assert.Equal(0, reader.MalformedLines);
    }

    [Fact]
    public void Read_ALineThatCannotBeReadIsPassedOver_AndTheRestIsRead()
    {
        Append(Raw("a", "One") + "\n{\"type\":\"assistant\",\n" + new string('\0', 4096) + "\n" + new string('\0', 100) + Raw("b", "After nulls") + "\n[1]\nnot json\n");
        // Bytes that are no UTF-8, and half a surrogate pair as a text cut short leaves it.
        Append([.. Encoding.UTF8.GetBytes(Raw("c", "Bad ")[..^5]), 0xFF, .. Encoding.UTF8.GetBytes("\"}]}}\n")]);
        Append(Raw("d", "Cut \\ud83d") + "\n");
        var reader = Reader();
        Look(reader);
        Assert.Equal(["One", "After nulls", "Bad \uFFFD", "Cut \uFFFD"], Texts(BlockKind.AssistantText));
        Assert.Equal(2, reader.MalformedLines);
        Assert.Null(_shown.Snapshot().Unavailable);
    }

    [Fact]
    public void Read_ALineTooLongIsPassedOverWithANotice_HoweverItComes()
    {
        var reader = Reader(new() { LineBytes = 1000 });
        Append(Raw("a", "One") + "\n" + Raw("b", new string('x', 3000)));
        Look(reader);
        Assert.Empty(Texts(BlockKind.Notice));
        Append(new string('y', 3000));
        Look(reader);
        Append("\n" + Raw("c", "Two") + "\n");
        Look(reader);
        Assert.Equal(["One", "Two"], Texts(BlockKind.AssistantText));
        Assert.Single(Texts(BlockKind.Notice));
        Assert.Equal((1, 0), (reader.OversizeLines, reader.MalformedLines));
    }

    [Fact]
    public void Read_AFileCutShortOrReplacedIsReadAnew()
    {
        Append(Raw("a", "One") + "\n" + Raw("b", "Two") + "\n");
        var reader = Reader();
        Look(reader);
        // Cut short, as the same file.
        File.WriteAllText(_path, Raw("c", "Three") + "\n");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["Three"], Texts(BlockKind.AssistantText));
        // The same length, other bytes.
        var length = new FileInfo(_path).Length;
        File.WriteAllText(_path, Raw("d", "Seven") + "\n");
        Assert.Equal(length, new FileInfo(_path).Length);
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["Seven"], Texts(BlockKind.AssistantText));
        // Longer, but not the one read.
        File.WriteAllText(_path, Raw("e", "Nine") + "\n" + Raw("f", "Ten") + "\n");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["Nine", "Ten"], Texts(BlockKind.AssistantText));
        Assert.Empty(Look(reader));
    }

    [Fact]
    public void Read_ALineNotEndedYetThatIsWrittenAnewIsReadAnew()
    {
        Append(Raw("a", "One") + "\n" + Raw("b", "Tw"));
        var reader = Reader();
        Look(reader);
        File.WriteAllText(_path, Raw("a", "One") + "\n" + Raw("c", "Four") + "\n");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["One", "Four"], Texts(BlockKind.AssistantText));
    }

    [Fact]
    public void Read_ARecordOfAnotherConversationBeginsAnew()
    {
        Append(User("Before") + "\n");
        var reader = Reader();
        Look(reader);
        var other = "5d0c5c0e-8a51-4a0b-9f0e-3c1f0f7f0a02";
        Append(User("After", other) + "\n");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["After"], Texts(BlockKind.UserText));
        Append(User("Then", other) + "\n");
        Assert.DoesNotContain(Look(reader), live => live.Payload is SourceReset);
        Assert.Equal(["After", "Then"], Texts(BlockKind.UserText));
    }

    [Fact]
    public void Read_ALongTranscriptBeginsAtAWholeLineOfItsEnd()
    {
        var lines = Enumerable.Range(0, 100).Select(i => Raw("r" + i.ToString("000"), "Line " + i.ToString("000")) + "\n").ToList();
        Append(string.Concat(lines));
        // Ten lines and half of one; then ten lines just so, the first of which is whole.
        foreach (var bytes in new[] { lines[0].Length * 10 + lines[0].Length / 2, lines[0].Length * 10 })
        {
            var reader = Reader(new() { SnapshotBytes = bytes });
            var said = reader.Poll().Select(live => live.Payload).OfType<BlockChanged>().Where(block => block.Change == BlockChange.Start).Select(block => block.Text!).ToList();
            Assert.Equal(Enumerable.Range(90, 10).Select(i => "Line " + i.ToString("000")), said);
            Assert.Empty(reader.Poll());
        }
    }

    [Fact]
    public void Read_ATranscriptThatCannotBeReadKeepsWhatIsShown_AndIsToldOnlyWhenItLasts()
    {
        Append(Raw("a", "One") + "\n");
        var reader = Reader(new() { FailuresTold = 3 });
        Look(reader);
        using (new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(Look(reader));
            Assert.Empty(Look(reader));
        }
        // Let go of in time: nothing was told, and nothing is read twice.
        Assert.Empty(Look(reader));
        File.Delete(_path);
        Look(reader);
        Look(reader);
        Assert.IsType<SourceUnavailable>(Assert.Single(Look(reader)).Payload);
        Assert.Empty(Look(reader));
        Assert.Equal(["One"], Texts(BlockKind.AssistantText));
        Append(Raw("b", "Two") + "\n");
        Look(reader);
        Assert.Null(_shown.Snapshot().Unavailable);
        Assert.Equal(["Two"], Texts(BlockKind.AssistantText));
    }

    [Fact]
    public async Task ReadAsync_FollowsTheFile_ReadsItOnceMoreWhenTheAgentExits_AndEnds()
    {
        await using var reader = Reader(new() { Interval = TimeSpan.FromMilliseconds(5) });
        Append(Raw("a", "One") + "\n");
        var said = new List<string>();
        await foreach (var live in reader.ReadAsync(CancellationToken.None))
        {
            if (live.Payload is not BlockChanged { Change: BlockChange.Start, Text: { } text }) continue;
            said.Add(text);
            if (text == "One") Append(Raw("b", "Two") + "\n");
            // Written just before the exit; the line with no end never gets one.
            if (text == "Two") { Append(Raw("c", "Three") + "\n" + Raw("d", "Cut off")); reader.Finish(); }
        }
        Assert.Equal(["One", "Two", "Three"], said);
    }

    [Fact]
    public async Task ReadAsync_EndsWithoutAnExceptionWhenItIsStopped_IsForOneReaderAtATime_AndGoesOnWhereItStopped()
    {
        await using var reader = Reader(new() { Interval = TimeSpan.FromMinutes(5) });
        Append(Raw("a", "One") + "\n" + Raw("b", "Two") + "\n" + Raw("c", "Three") + "\n");
        using var stop = new CancellationTokenSource();
        var events = new List<LiveEvent>();
        await foreach (var live in reader.ReadAsync(stop.Token))
        {
            events.Add(live);
            if (events.Count > 1) continue;
            await Assert.ThrowsAsync<InvalidOperationException>(async () => { await foreach (var _ in reader.ReadAsync(CancellationToken.None)) { } });
            stop.Cancel();
        }
        Assert.Single(events);
        // Left in the middle by its reader too, without a word.
        await foreach (var live in reader.ReadAsync(CancellationToken.None)) { events.Add(live); if (events.Count == 3) break; }
        Append(Raw("d", "Four") + "\n");
        reader.Finish();
        await foreach (var live in reader.ReadAsync(CancellationToken.None)) events.Add(live);
        // Every event once, in order, as a reader never stopped gives them.
        Assert.Equal(Reader().Poll(), events);
        await foreach (var _ in reader.ReadAsync(CancellationToken.None)) Assert.Fail("All was given.");
    }

    [Fact]
    public async Task ReadAsync_AfterTheAgentExitsNothingWrittenLaterIsRead_HoweverSmallTheLooks()
    {
        var lines = new[] { Raw("a", "One") + "\n", Raw("b", "Two") + "\n", Raw("c", "Three") + "\n" };
        Append(string.Concat(lines));
        var length = new FileInfo(_path).Length;
        // The last look would go past the end as it was, had it been free to.
        await using var reader = Reader(new() { Interval = TimeSpan.FromMilliseconds(1), PassBytes = lines[0].Length + 10 });
        reader.Finish();
        var said = new List<string>();
        await foreach (var live in reader.ReadAsync(CancellationToken.None))
            if (live.Payload is BlockChanged { Change: BlockChange.Start, Text: { } text }) { said.Add(text); Append(Raw("late" + said.Count, "Late") + "\n"); }
        Assert.Equal(["One", "Two", "Three"], said);
        Assert.Equal((length, length), (reader.ReadOffset, reader.CommittedOffset));
    }

    private const string Foreign = "0f6c1d52-6f0e-4d0a-9a54-9b2f6d0a7c11";

    private JsonlLiveReader ReaderOf(string expected) => new(_path, Stamp, new ClaudeLiveDecoder(), expectedSessionId: expected);

    [Fact]
    public void Read_OfATranscriptThatHoldsAnotherConversation_GivesNothingOfIt()
    {
        Append(User("Theirs", Foreign) + "\n" + User("Theirs too", Foreign) + "\n");
        var reader = ReaderOf(Session);
        var told = Assert.Single(Look(reader));
        Assert.IsType<SourceUnavailable>(told.Payload);
        Assert.Equal((2, 0), (reader.ForeignRecords, reader.MalformedLines));
        Assert.Empty(_shown.Snapshot().Blocks);
        Assert.NotNull(_shown.Snapshot().Unavailable);
        // The pane's own is given as soon as there is any of it.
        Append(User("Ours") + "\n");
        Look(reader);
        Assert.Equal(["Ours"], Texts(BlockKind.UserText));
        Assert.Null(_shown.Snapshot().Unavailable);
    }

    [Fact]
    public void Read_OfATranscriptThatGoesOnWithAnotherConversation_KeepsWhatItGave_AndTakesNothingOfTheOther()
    {
        Append(User("Ours") + "\n");
        // An id is the same in capitals.
        var reader = ReaderOf(Session.ToUpperInvariant());
        Look(reader);
        // In one look, and in the next one, with a record between them that names no conversation.
        Append(User("Theirs", Foreign) + "\n{\"type\":\"user\",\"uuid\":\"n\",\"message\":{\"role\":\"user\",\"content\":\"Whose\"}}\n");
        var told = Look(reader);
        Append(User("Theirs too", Foreign) + "\n");
        Assert.Empty(Look(reader));
        Assert.IsType<SourceUnavailable>(Assert.Single(told).Payload);
        Assert.Equal(["Ours"], Texts(BlockKind.UserText));
        Assert.Equal(3, reader.ForeignRecords);
        // Nor is the pane's own another one for being written in capitals.
        Append(User("Ours again") + "\n" + User("And again", Session.ToUpperInvariant()) + "\n");
        Assert.DoesNotContain(Look(reader), live => live.Payload is SourceReset);
        Assert.Equal(["Ours", "Ours again", "And again"], Texts(BlockKind.UserText));
    }

    [Fact]
    public void Read_BegunInTheMiddleOfATranscript_GivesNothingBeforeARecordThatNamesTheConversation()
    {
        static string Unnamed(string text) => JsonSerializer.Serialize(new { type = "user", uuid = "n-" + text, message = new { role = "user", content = text } }) + "\n";
        // Whose the unnamed ones are was said before the part that is read; one of them is too long to be shown.
        var end = Unnamed("Whose") + Unnamed(new string('x', 2000)) + Unnamed("Whose too");
        Append(User("Theirs", Foreign) + "\n" + new string(' ', 5000) + "\n" + end);
        JsonlLiveOptions options = new() { SnapshotBytes = end.Length + 10, LineBytes = 1000 };
        var reader = new JsonlLiveReader(_path, Stamp, new ClaudeLiveDecoder(), options, expectedSessionId: Session);
        Assert.Empty(Look(reader));
        Assert.Equal((2, 1), (reader.ForeignRecords, reader.OversizeLines));
        // One of the pane's own tells it, and what names none after that is its own too.
        Append(User("Ours") + "\n" + Unnamed("Ours as well"));
        Look(reader);
        Assert.Equal(["Ours", "Ours as well"], Texts(BlockKind.UserText));
        // Read from its start, or for no conversation in particular, a transcript is given as before.
        Assert.Contains(new JsonlLiveReader(_path, Stamp, new ClaudeLiveDecoder(), options).Poll(), live => live.Payload is BlockChanged { Text: "Whose too" });
        File.WriteAllText(_path, Unnamed("First") + User("Ours") + "\n");
        Assert.Contains(ReaderOf(Session).Poll(), live => live.Payload is BlockChanged { Text: "First" });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Options_WithWhichNothingWouldEverBeReadAreRefused(int none)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Reader(new() { PassBytes = none }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Reader(new() { LineBytes = none }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Reader(new() { SnapshotBytes = none }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Reader(new() { FailuresTold = none }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Reader(new() { Interval = TimeSpan.FromMilliseconds(none) }));
    }

    // Claude Code's records.

    [Fact]
    public void Claude_EachBlockOfAMessageIsItsOwn_AndAToolsResultIsLinkedToItsCall()
    {
        Append(string.Join("\n", User("List the files"), Says("m1", new { type = "thinking", thinking = "Hm" }, "tool_use"), Says("m1", Words("Looking."), "tool_use"),
            Says("m1", Calls("toolu_1", "ls"), "tool_use"), Says("m1", Calls("toolu_2", "pwd"), "tool_use")) + "\n");
        var reader = Reader();
        Look(reader);
        var calls = _shown.Snapshot().Blocks.Where(block => block.Kind == BlockKind.ToolCall).ToList();
        Assert.Equal(["toolu_1", "toolu_2"], calls.Select(call => call.CallId));
        Assert.All(calls, call => Assert.False(call.Finished));
        Assert.Equal("{\"command\":\"ls\"}", calls[0].Text);
        Append(User(new[] { Gives("toolu_2", "No such folder", failed: true) }) + "\n" + User(new[] { Gives("toolu_1", "a.txt") }) + "\n");
        Look(reader);
        var state = _shown.Snapshot();
        Assert.Equal([(BlockKind.UserText, "List the files"), (BlockKind.Thinking, "Hm"), (BlockKind.AssistantText, "Looking."), (BlockKind.ToolCall, "{\"command\":\"ls\"}"), (BlockKind.ToolCall, "{\"command\":\"pwd\"}"),
            (BlockKind.ToolResult, "No such folder"), (BlockKind.ToolResult, "a.txt")], state.Blocks.Select(block => (block.Kind, block.Text)));
        foreach (var kind in new[] { BlockKind.ToolCall, BlockKind.ToolResult })
        {
            Assert.False(state.Blocks.Single(block => block.Kind == kind && block.CallId == "toolu_1").IsError);
            Assert.True(state.Blocks.Single(block => block.Kind == kind && block.CallId == "toolu_2").IsError);
        }
        Assert.Equal("Bash", state.Blocks.First(block => block.Kind == BlockKind.ToolCall).ToolName);
        Assert.NotNull(state.OpenTurn);
        // The last message's words end the turn; a further block of that message is still the turn's.
        Append(Says("m2", new { type = "thinking", thinking = "So" }, "end_turn") + "\n");
        Look(reader);
        Assert.NotNull(_shown.Snapshot().OpenTurn);
        Append(Says("m2", Words("One file."), "end_turn") + "\n" + Says("m2", Words("That is all."), "end_turn") + "\n" + Notes("stop_hook_summary") + "\n" + Notes("turn_duration") + "\n");
        Look(reader);
        var turn = Assert.Single(_shown.Snapshot().Turns);
        Assert.Equal(("claude-fixture", TurnOutcome.Completed, "end_turn", false), (turn.Model, turn.Outcome!.Value, turn.ProviderReason, turn.ApprovalRejected));
        Assert.All(_shown.Snapshot().Blocks, block => Assert.Equal(turn.TurnId, block.TurnId));
    }

    [Fact]
    public void Claude_AnInterruptARejectionAndAFailedRequestEndATurnEachInItsWay()
    {
        Append(string.Join("\n",
            User("Stop this"), Says("m1", Words("Working"), null), User(new[] { Words("[Request interrupted by user]") }),
            User("Delete it"), Says("m2", Calls("toolu_1", "del"), "tool_use"),
            User(new[] { Gives("toolu_1", "The user doesn't want to proceed with this tool use. The tool use was rejected.", failed: true) }), User(new[] { Words("[Request interrupted by user for tool use]") }),
            User("Go on"), JsonSerializer.Serialize(new { type = "assistant", uuid = "e1", sessionId = Session, isApiErrorMessage = true, error = "rate_limit", message = new { id = "s1", model = "<synthetic>", role = "assistant", content = new[] { Words("The limit was reached.") } } }),
            User("And this"), Says("m3", Words("Yes."), null), Notes("turn_duration"),
            User("Unanswered"), User("Asked after it")) + "\n");
        Look(Reader());
        var state = _shown.Snapshot();
        Assert.Equal([(TurnOutcome.Interrupted, false), (TurnOutcome.Interrupted, true), (TurnOutcome.Failed, false), (TurnOutcome.Completed, false), (TurnOutcome.Unknown, false)],
            state.Turns.Where(turn => turn.Outcome is not null).Select(turn => (turn.Outcome!.Value, turn.ApprovalRejected)));
        Assert.Equal("rate_limit", state.Turns[2].ProviderReason);
        Assert.Equal(["The limit was reached."], Texts(BlockKind.Notice));
        Assert.Equal(["Working", "Yes."], Texts(BlockKind.AssistantText));
        Assert.Equal(state.Turns[5], state.OpenTurn);
    }

    [Fact]
    public void Claude_WhatIsNotTheConversationsIsNotShown_AndANoticeOrAHookBeginsATurn()
    {
        Append(string.Join("\n",
            User("Go"), User("A sub-agent's", sidechain: true), Says("s1", Words("A sub-agent's"), "end_turn", sidechain: true), User("A note", meta: true),
            User(new object[] { Words("<system-reminder>Hidden</system-reminder>") }), Says("x", Words("No response requested."), "end_turn", model: "<synthetic>"),
            Says("m1", Words("Done."), "end_turn"),
            // A Stop hook has it go on: the hooks' summary is no end, and the work after it is a turn.
            User("Stop hook feedback: run the tests", meta: true), Notes("stop_hook_summary"), Says("m2", Words("Tests pass."), "end_turn"),
            User("<command-name>/cost</command-name>"),
            User("<task-notification>Built</task-notification>"), Says("m3", Words("It is built."), "end_turn"), Notes("compact_boundary")) + "\n");
        Look(Reader());
        var state = _shown.Snapshot();
        Assert.Equal(["Go"], Texts(BlockKind.UserText));
        Assert.Equal(["Done.", "Tests pass.", "It is built."], Texts(BlockKind.AssistantText));
        Assert.Equal(["<command-name>/cost</command-name>", "<task-notification>Built</task-notification>"], Texts(BlockKind.Activity));
        Assert.Equal(["Noted"], Texts(BlockKind.Notice));
        Assert.Equal([TurnOutcome.Completed, TurnOutcome.Completed, TurnOutcome.Completed], state.Turns.Select(turn => turn.Outcome!.Value));
        Assert.Null(state.Blocks.Single(block => block.Text.StartsWith("<command-name>", StringComparison.Ordinal)).TurnId);
    }

    /// <summary>A record in the user's place, with what Claude Code says of whose it is.</summary>
    private string Put(string content, string? origin, string? source) => origin is null
        ? JsonSerializer.Serialize(new { type = "user", uuid = "p" + ++_records, sessionId = Session, promptSource = source, message = new { role = "user", content } })
        : JsonSerializer.Serialize(new { type = "user", uuid = "p" + ++_records, sessionId = Session, origin = new { kind = origin }, promptSource = source, message = new { role = "user", content } });

    [Theory]
    [InlineData("<command-message>review</command-message>\n<command-name>/review</command-name>", null, null)]
    [InlineData("Stop hook feedback: run the tests", "task-notification", "system")]
    [InlineData("Check the build", null, "system")]
    [InlineData("From another agent", "agent", null)]
    public void Claude_WhatNoPersonWroteIsNoRequest_AndEndsNoTurnUnderWay(string content, string? origin, string? source)
    {
        var reader = Reader();
        Append(string.Join("\n", User("Go"), Says("m1", Words("Looking."), null), Says("m2", Calls("toolu_1", "ls"), "tool_use"), Put(content, origin, source)) + "\n");
        Look(reader);
        var during = _shown.Snapshot();
        Assert.Null(Assert.Single(during.Turns).Outcome);
        Assert.Equal(["Go"], Texts(BlockKind.UserText));
        Assert.Equal([content], Texts(BlockKind.Activity));
        Assert.Equal(during.OpenTurn!.TurnId, during.Blocks.Single(block => block.Kind == BlockKind.Activity).TurnId);
        Assert.False(during.Blocks.Single(block => block.Kind == BlockKind.ToolCall).Finished);
        Append(string.Join("\n", User(new[] { Gives("toolu_1", "a.txt") }), Says("m3", Words("Done."), "end_turn"),
            // After the turn's end, what is put in is answered in a turn of its own.
            Put(content, origin, source), Says("m4", Words("Answered."), "end_turn"),
            // A person's words are theirs, as Claude Code says itself.
            Put("Mine", "human", "typed"), Says("m5", Words("Yours."), "end_turn")) + "\n");
        Look(reader);
        var state = _shown.Snapshot();
        Assert.Equal([TurnOutcome.Completed, TurnOutcome.Completed, TurnOutcome.Completed], state.Turns.Select(turn => turn.Outcome!.Value));
        Assert.Equal(["Go", "Mine"], Texts(BlockKind.UserText));
        Assert.Equal([content, content], Texts(BlockKind.Activity));
    }

    [Fact]
    public void Claude_AHooksSummaryIsNoEndOfATurnThatFeedbackHasGoOn()
    {
        Append(string.Join("\n", User("Go"), Says("m1", Words("Working"), null), Put("Stop hook feedback: go on", "task-notification", "system"), Notes("stop_hook_summary")) + "\n");
        Look(Reader());
        Assert.NotNull(_shown.Snapshot().OpenTurn);
    }

    [Fact]
    public void Claude_CallsPastTheMostThatAreFollowedAreToldAsDone_AndOneWrittenTwiceIsNoOther()
    {
        var reader = Reader();
        Append(User("Go") + "\n" + string.Concat(Enumerable.Range(0, ClaudeLiveDecoder.MaxCalls).Select(i => Says("m1", Calls("toolu_" + i, "ls"), "tool_use") + "\n")));
        Look(reader);
        static IEnumerable<string?> Done(IEnumerable<LiveEvent> events) => events.Select(live => live.Payload).OfType<BlockChanged>().Where(block => block is { Kind: BlockKind.ToolCall, Change: BlockChange.Finish }).Select(block => block.CallId);
        // As many as may be, and the first and the last of them again: none is let go of.
        Append(Says("m1", Calls("toolu_0", "ls"), "tool_use") + "\n" + Says("m1", Calls("toolu_255", "ls"), "tool_use") + "\n");
        Assert.Empty(Done(Look(reader)));
        Append(Says("m1", Calls("toolu_256", "ls"), "tool_use") + "\n");
        Assert.Equal(["toolu_0"], Done(Look(reader)));
        var first = _shown.Snapshot().Blocks.First(block => block.Kind == BlockKind.ToolCall);
        Assert.Equal(("toolu_0", "Bash", true, (bool?)null), (first.CallId!, first.ToolName!, first.Finished, first.IsError));
        // Its result is taken all the same.
        Append(User(new[] { Gives("toolu_0", "a.txt") }) + "\n" + User(new[] { Words("[Request interrupted by user]") }) + "\n");
        Look(reader);
        var state = _shown.Snapshot();
        Assert.Equal(TurnOutcome.Interrupted, Assert.Single(state.Turns).Outcome);
        var calls = state.Blocks.Where(block => block.Kind == BlockKind.ToolCall).ToList();
        Assert.Equal(ClaudeLiveDecoder.MaxCalls + 1, calls.Count);
        Assert.All(calls, call => Assert.True(call.Finished));
        Assert.False(calls[0].IsError);
        Assert.Null(calls[1].IsError);
    }

    [Fact]
    public void Claude_AMessagesUsageIsCountedOnce_ThoughEachOfItsRecordsGivesIt()
    {
        string Used(string uuid, string id, long input, long cached, long output) => JsonSerializer.Serialize(new
        {
            type = "assistant", uuid, sessionId = Session,
            message = new { id, model = "claude-fixture", role = "assistant", stop_reason = "tool_use", content = new[] { Words("x") }, usage = new { input_tokens = input, cache_read_input_tokens = cached, output_tokens = output } }
        });
        Append(string.Join("\n", User("Go"), Used("a", "m1", 10, 1000, 5), Used("b", "m1", 10, 1000, 5), Used("c", "m2", 20, 2000, 7)) + "\n");
        Look(Reader());
        var usage = _shown.Snapshot().Usage;
        Assert.Equal(new LiveUsage(UsageScope.Turn, 3030, 12, null, null, null, null), usage[0]);
        Assert.Equal(new LiveUsage(UsageScope.ContextWindow, null, null, 2027, null, null, null), usage[1]);
    }
}
