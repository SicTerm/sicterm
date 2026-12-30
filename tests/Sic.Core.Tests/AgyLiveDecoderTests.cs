using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Consult;
using Sic.Core.Sessions.Live;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What an app view shows of an Antigravity transcript, and what is read of one to tell which conversation a pane is in. The transcripts are synthetic, in a folder of the test's own.</summary>
public sealed class AgyLiveDecoderTests : IDisposable
{
    private static readonly SessionStamp Stamp = new(new RunKey("pane-1", 1), 0);
    private const string Session = "6b1f0c3e-2f4a-4d5b-9c7e-1a2b3c4d5e01", Other = "6b1f0c3e-2f4a-4d5b-9c7e-1a2b3c4d5e02";
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

    private readonly string _home = Path.Combine(Path.GetTempPath(), "sic-agy-live-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;
    private readonly LiveReducer _shown = new(Stamp);
    private int _step;

    public AgyLiveDecoderTests()
    {
        _path = TranscriptTail.AgyTranscript(_home, Session);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private HybridLiveTarget Mine => new("agy", _home, Session, Stamp);
    private JsonlLiveReader Reader(JsonlLiveOptions? options = null) => new(_path, Stamp, new AgyLiveDecoder(), options);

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

    /// <summary>A step with the next number, or with <paramref name="index"/>.</summary>
    private string Step(string source, string type, string status, object? more = null, int? index = null, DateTimeOffset? at = null)
    {
        var step = new JsonObject { ["step_index"] = index ?? _step, ["source"] = source, ["type"] = type, ["status"] = status, ["created_at"] = (at ?? Start).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ") };
        _step = (index ?? _step) + 1;
        if (more is not null) foreach (var (name, value) in JsonSerializer.SerializeToNode(more)!.AsObject()) step[name] = value?.DeepClone();
        return step.ToJsonString();
    }

    private string Asks(string text, DateTimeOffset? at = null) =>
        Step("USER_EXPLICIT", "USER_INPUT", "DONE", new { content = $"<USER_REQUEST>\n{text}\n</USER_REQUEST>\n<ADDITIONAL_METADATA>\nlocal time\n</ADDITIONAL_METADATA>" }, at: at);
    private string Says(string text, string status = "DONE", int? index = null, string model = "gemini-fixture") => Step("MODEL", "PLANNER_RESPONSE", status, new { content = text, model }, index);
    private string Calls(params string[] tools) => Step("MODEL", "PLANNER_RESPONSE", "DONE", new { model = "gemini-fixture", tool_calls = tools.Select(tool => new { name = tool, args = new { of = tool } }) });
    private string Gives(string text, string status = "DONE", int? exit = null) =>
        Step("MODEL", "GENERIC", status, exit is null ? new { content = Header + text } : new { content = Header + text, exit_code = exit });
    private string Notes(string text) => Step("SYSTEM", "SYSTEM_MESSAGE", "DONE", new { content = "The following is a <SYSTEM_MESSAGE> not actually sent by the user.\n\n<SYSTEM_MESSAGE>\n" + text + "\n</SYSTEM_MESSAGE>" });
    private const string Header = "Created At: 2026-12-28T10:00:00Z\nCompleted At: 2026-12-28T10:00:01Z\n";

    private static IEnumerable<(BlockKind, string)> Blocks(LiveSnapshot shown) => shown.Blocks.Select(block => (block.Kind, block.Text));

    [Fact]
    public void Turn_ShowsTheRequestTheThoughtsTheWordsAndTheTools_InOrder()
    {
        var shown = Shown(Asks("Do it"), Step("MODEL", "PLANNER_RESPONSE", "DONE", new { model = "gemini-fixture", thinking = "Hm", content = "Looking", tool_calls = new[] { new { name = "view_file", args = new { Path = "a" } } } }),
            Gives("the file"), Says("Done"));
        Assert.Equal([(BlockKind.UserText, "Do it"), (BlockKind.Thinking, "Hm"), (BlockKind.AssistantText, "Looking"), (BlockKind.ToolCall, "{\"Path\":\"a\"}"), (BlockKind.ToolResult, "the file"), (BlockKind.AssistantText, "Done")], Blocks(shown));
        Assert.All(shown.Blocks, block => Assert.True(block.Finished));
        var turn = Assert.Single(shown.Turns);
        Assert.Equal(("gemini-fixture", TurnOutcome.Completed, false), (turn.Model, turn.Outcome!.Value, turn.ApprovalRejected));
        Assert.Equal(["view_file"], shown.Blocks.Where(block => block.Kind == BlockKind.ToolCall).Select(block => block.ToolName));
    }

    [Fact]
    public void Outputs_AreLinkedWithTheCalls_ByTheirOrder()
    {
        Append(Asks("Do it"), Calls("one", "two", "three", "four"), Gives("1"), Gives("2", exit: 3));
        var reader = Reader();
        Look(reader);
        var blocks = _shown.Snapshot().Blocks;
        Assert.Equal([("one", true, false), ("two", true, true), ("three", false, null), ("four", false, (bool?)null)],
            blocks.Where(block => block.Kind == BlockKind.ToolCall).Select(block => (block.ToolName!, block.Finished, block.IsError)));
        // One that runs on in the background is answered at once, and nothing says yet how it goes. One that failed may have said so in its error alone.
        Append(Gives("runs", "RUNNING"), Step("MODEL", "GENERIC", "ERROR", new { error = "broke" }), Says("Done"));
        Look(reader);
        blocks = _shown.Snapshot().Blocks;
        var calls = blocks.Where(block => block.Kind == BlockKind.ToolCall).ToList();
        var results = blocks.Where(block => block.Kind == BlockKind.ToolResult).ToList();
        Assert.Equal(["1", "2", "runs", "broke"], results.Select(block => block.Text));
        Assert.Equal(calls.Select(block => (block.CallId, block.IsError)), results.Select(block => (block.CallId, block.IsError)));
        Assert.Equal([false, true, null, true], results.Select(block => block.IsError));
        Assert.Equal(4, calls.Select(block => block.CallId).Distinct().Count());
        Assert.Equal(TurnOutcome.Completed, Assert.Single(_shown.Snapshot().Turns).Outcome);
    }

    [Fact]
    public void Calls_WithNoOutput_AreDoneWithOnceTheModelGoesOn_AndTakeNoLaterOnes()
    {
        var shown = Shown(Asks("Do it"), Calls("one", "two"), Gives("1"), Calls("three"), Gives("3"));
        var calls = shown.Blocks.Where(block => block.Kind == BlockKind.ToolCall).ToList();
        Assert.Equal([("one", true, false), ("two", true, null), ("three", true, (bool?)false)], calls.Select(block => (block.ToolName!, block.Finished, block.IsError)));
        Assert.Equal([calls[0].CallId, calls[2].CallId], shown.Blocks.Where(block => block.Kind == BlockKind.ToolResult).Select(block => block.CallId));
        Assert.Null(Assert.Single(shown.Turns).Outcome);
    }

    [Fact]
    public void AStepWrittenAgain_TakesThePlaceOfWhatItSaid()
    {
        Append(Asks("Do it"), Says("Wor", "RUNNING", 1));
        var reader = Reader();
        Look(reader);
        Assert.Equal(("Wor", false), (_shown.Snapshot().Blocks[^1].Text, _shown.Snapshot().Blocks[^1].Finished));
        Assert.Null(_shown.Snapshot().Turns[0].Outcome);
        Append(Says("Working", "RUNNING", 1), Says("Working on it", index: 1));
        Look(reader);
        Assert.Equal([(BlockKind.UserText, "Do it"), (BlockKind.AssistantText, "Working on it")], Blocks(_shown.Snapshot()));
        Assert.Equal((true, TurnOutcome.Completed), (_shown.Snapshot().Blocks[^1].Finished, Assert.Single(_shown.Snapshot().Turns).Outcome!.Value));
        // An earlier number is no such step: what stands there stays, and this comes after it.
        Append(Says("Back", index: 0), Says("On", index: 1));
        Look(reader);
        Assert.Equal(["Do it", "Working on it", "Back", "On"], _shown.Snapshot().Blocks.Select(block => block.Text));
    }

    private string Plans(object calls, string status = "DONE", int? index = null) => Step("MODEL", "PLANNER_RESPONSE", status, new { model = "gemini-fixture", tool_calls = calls }, index);

    [Fact]
    public void Outputs_AfterThoseOfTheCallsThatAreShown_AreLinkedWithNone()
    {
        const int Most = AgyLiveDecoder.MaxCalls, All = Most + 4;
        var shown = Shown([Asks("Do it"), Calls([.. Enumerable.Range(0, All).Select(call => "t" + call)]), .. Enumerable.Range(0, All - 1).Select(call => Gives("o" + call)), Gives("user denied", "ERROR"), Asks("More")]);
        var calls = shown.Blocks.Where(block => block.Kind == BlockKind.ToolCall).ToList();
        var results = shown.Blocks.Where(block => block.Kind == BlockKind.ToolResult).ToList();
        Assert.Equal(Enumerable.Range(0, Most).Select(call => "t" + call), calls.Select(block => block.ToolName));
        Assert.Equal(calls.Select(block => block.CallId).Concat(Enumerable.Repeat((string?)null, All - Most)), results.Select(block => block.CallId));
        Assert.Equal(Enumerable.Range(0, Most).Select(call => "o" + call), results.Take(Most).Select(block => block.Text));
        Assert.Equal(["Calls of this step that are not shown: 4."], shown.Blocks.Where(block => block.Kind == BlockKind.Notice).Select(block => block.Text));
        // The refusal of the last of them ends the turn, and not before that.
        Assert.Equal([(TurnOutcome.Interrupted, true), ((TurnOutcome?)null, false)], shown.Turns.Select(turn => (turn.Outcome, turn.ApprovalRejected)));
    }

    [Fact]
    public void AStepOfAnyNumberOfCalls_GivesABoundedNumberOfChanges()
    {
        Append(Asks("Do it"), Plans(Enumerable.Repeat(new { name = "x" }, 60_000)), Plans(Enumerable.Repeat(0, 200_000)));
        Assert.InRange(Look(Reader()).Count, 1, 4 * AgyLiveDecoder.MaxCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\u00A0")]
    public void Outputs_AfterAnEntryThatIsNoCall_AreLinkedWithNone(string? name)
    {
        var shown = Shown(Asks("Do it"), Plans(new object[] { new { name = "one" }, new { name, args = 1 }, new { name = "three" } }), Gives("1"), Gives("2"), Gives("3"), Says("Done"));
        var calls = shown.Blocks.Where(block => block.Kind == BlockKind.ToolCall).ToList();
        Assert.Equal([("one", true, false), ("three", true, (bool?)null)], calls.Select(block => (block.ToolName!, block.Finished, block.IsError)));
        Assert.Equal([("1", calls[0].CallId), ("2", null), ("3", null)], shown.Blocks.Where(block => block.Kind == BlockKind.ToolResult).Select(block => (block.Text, block.CallId)));
    }

    [Fact]
    public void AStepWrittenAgain_GivesItsCallsAnew_WithWhatTheyAskForNow()
    {
        Append(Asks("Do it"), Plans(new object[] { new { name = "one", args = new { Path = "a" } }, new { name = "tw" }, new { name = "gone" } }, "RUNNING", 1));
        var reader = Reader();
        Look(reader);
        Append(Plans(new object[] { new { name = "one", args = new { Path = "abc" } }, new { name = "two", args = new { Of = 2 } } }, index: 1), Gives("1"), Gives("2"));
        Look(reader);
        var blocks = _shown.Snapshot().Blocks;
        var calls = blocks.Where(block => block.Kind == BlockKind.ToolCall).ToList();
        Assert.Equal([("one", "{\"Path\":\"abc\"}", true, false), ("two", "{\"Of\":2}", true, false), ("gone", "", true, (bool?)null)], calls.Select(block => (block.ToolName!, block.Text, block.Finished, block.IsError)));
        Assert.Equal([calls[0].CallId, calls[1].CallId], blocks.Where(block => block.Kind == BlockKind.ToolResult).Select(block => block.CallId));
    }

    [Fact]
    public void ACallThatIsGoneFromAStepAndComesBack_IsACallOfItsOwn_WithWhatItAsksForThen()
    {
        static object Call(string name, string path) => new { name, args = new { Path = path } };
        Append(Asks("Do it"), Plans(new[] { Call("one", "a"), Call("two", "old") }, "RUNNING", 1));
        var reader = Reader();
        Look(reader);
        Append(Plans(new[] { Call("one", "b") }, "RUNNING", 1));
        Look(reader);
        Append(Plans(new[] { Call("one", "c"), Call("two", "new") }, "RUNNING", 1));
        Look(reader);
        List<LiveBlock> Calls() => [.. _shown.Snapshot().Blocks.Where(block => block.Kind == BlockKind.ToolCall)];
        Assert.Equal([("one", "{\"Path\":\"c\"}", false), ("two", "{\"Path\":\"old\"}", true), ("two", "{\"Path\":\"new\"}", false)], Calls().Select(block => (block.ToolName!, block.Text, block.Finished)));
        // Written once more it is the same call still, and its output is linked with it.
        Append(Plans(new[] { Call("one", "c"), Call("two", "newer") }, index: 1), Gives("1"), Gives("2", exit: 1));
        Look(reader);
        Assert.Equal([("{\"Path\":\"c\"}", true, false), ("{\"Path\":\"old\"}", true, null), ("{\"Path\":\"newer\"}", true, (bool?)true)], Calls().Select(block => (block.Text, block.Finished, block.IsError)));
        Assert.Equal([Calls()[0].CallId, Calls()[2].CallId], _shown.Snapshot().Blocks.Where(block => block.Kind == BlockKind.ToolResult).Select(block => block.CallId));
        Assert.Equal(3, Calls().Select(block => block.CallId).Distinct().Count());
    }

    [Fact]
    public void AStepOfAnotherKindUnderTheSameNumber_IsAStepOfItsOwn()
    {
        var shown = Shown(Asks("Do it"), Step("MODEL", "PLANNER_RESPONSE", "DONE", new { tool_calls = new[] { new { name = "one" } } }, 1), Step("MODEL", "GENERIC", "DONE", new { content = "1" }, 1));
        Assert.Equal(shown.Blocks.Single(block => block.Kind == BlockKind.ToolCall).CallId, shown.Blocks.Single(block => block.Kind == BlockKind.ToolResult).CallId);
    }

    [Fact]
    public void EachTurn_HasItsModel_ThoughItIsThatOfTheTurnBefore()
    {
        var shown = Shown(Asks("1"), Says("One"), Asks("2"), Says("Two"), Notes("a task ended"), Says("Three"));
        Assert.Equal(["gemini-fixture", "gemini-fixture", "gemini-fixture"], shown.Turns.Select(turn => turn.Model));
    }

    [Fact]
    public void SystemMessage_IsAnActivity_WhichBeginsATurnOnlyAfterAReply()
    {
        var shown = Shown(Asks("Do it"), Calls("one"), Notes("a task ended"), Gives("1"), Says("Done"), Notes("another ended"), Says("Noted"));
        Assert.Equal(["a task ended", "another ended"], shown.Blocks.Where(block => block.Kind == BlockKind.Activity).Select(block => block.Text));
        Assert.Equal([TurnOutcome.Completed, TurnOutcome.Completed], shown.Turns.Select(turn => turn.Outcome));
        Assert.Equal([shown.Turns[0].TurnId, shown.Turns[1].TurnId], shown.Blocks.Where(block => block.Kind == BlockKind.Activity).Select(block => block.TurnId));
        Assert.Single(shown.Blocks, block => block.Kind == BlockKind.UserText);
    }

    [Fact]
    public void Checkpoint_AndTheModelsError_AreNoticesOfNoNewTurn()
    {
        var shown = Shown(Asks("Do it"), Says("Done"), Step("SYSTEM", "CHECKPOINT", "DONE", new { content = "# Resuming\nall of it again" }), Step("SYSTEM", "ERROR_MESSAGE", "DONE", new { content = "Error: model output error" }));
        Assert.Equal([("The conversation was compacted.", null), ("Error: model output error", true)], shown.Blocks.Where(block => block.Kind == BlockKind.Notice).Select(block => (block.Text, block.IsError)));
        Assert.Single(shown.Turns);
    }

    [Fact]
    public void ATurnCutOff_SaysHow()
    {
        var shown = Shown(
            // Stopped as the model wrote.
            Asks("1"), Says("Half", "CANCELED"),
            // Refused by the user, once each call is settled.
            Asks("2"), Calls("one", "two"), Gives("user denied permission", "ERROR"), Gives("2"),
            // Refused, and the model goes on.
            Asks("3"), Calls("one"), Gives("The user declined", "ERROR"), Says("Then not"),
            // A failure alone is no end.
            Asks("4"), Calls("one"), Gives("no such file", "ERROR"), Says("Sorry"),
            Asks("5"), Calls("one"), Gives("stopped", "CANCELED"),
            Asks("6"), Step("MODEL", "PLANNER_RESPONSE", "ERROR", new { error = "overloaded" }),
            Asks("7"), Calls("one"),
            Asks("8"));
        Assert.Equal([(TurnOutcome.Cancelled, false), (TurnOutcome.Interrupted, true), (TurnOutcome.Interrupted, true), (TurnOutcome.Completed, false), (TurnOutcome.Completed, false), (TurnOutcome.Cancelled, false),
            (TurnOutcome.Failed, false), (TurnOutcome.Unknown, false), ((TurnOutcome?)null, false)], shown.Turns.Select(turn => (turn.Outcome, turn.ApprovalRejected)));
        Assert.Equal(["overloaded"], shown.Blocks.Where(block => block.Kind == BlockKind.Notice).Select(block => block.Text));
    }

    [Fact]
    public void Usage_CountsWhatCameFromTheCache_AndAddsUpTheTurnsSteps()
    {
        object Used(int input, int cache, int output) => new { content = "x", input_tokens = input, cache_read_tokens = cache, output_tokens = output, tool_calls = new[] { new { name = "one" } } };
        Append(Asks("Do it"), Step("MODEL", "PLANNER_RESPONSE", "RUNNING", Used(10, 90, 2), 1), Step("MODEL", "PLANNER_RESPONSE", "DONE", Used(10, 90, 5), 1), Step("MODEL", "PLANNER_RESPONSE", "DONE", Used(20, 100, 1), 2));
        var used = Look(Reader()).Select(live => live.Payload).OfType<UsageChanged>().ToList();
        Assert.Equal([(100L, 2L), (100L, 5L), (220L, 6L)], used.Where(usage => usage.Scope == UsageScope.Turn).Select(usage => (usage.Input!.Value, usage.Output!.Value)));
        Assert.Equal([102L, 105L, 121L], used.Where(usage => usage.Scope == UsageScope.ContextWindow).Select(usage => usage.ContextUsed!.Value));
        // The call of the step written twice is one call.
        Assert.Equal(2, _shown.Snapshot().Blocks.Count(block => block.Kind == BlockKind.ToolCall));
    }

    [Fact]
    public void DamagedLines_ArePassedOver_AndOneWithNoEndWaitsForTheRestOfIt()
    {
        Append(Asks("Do it"), "{\"step_index\":1,\"source\":\"MOD", "[1]", "null", "7", "{}", "{\"source\":7}", "{\"source\":\"MODEL\"}", "{\"source\":\"MODEL\",\"type\":\"PLANNER_RESPONSE\",\"status\":\"RUNNING\",\"tool_calls\":[3,{}],\"content\":4,\"step_index\":\"x\"}",
            "{\"source\":\"NEW\",\"content\":\"x\"}", "\0\0");
        var whole = Says("Caf\u00E9 \U0001F680");
        Write(whole[..^20]);
        var reader = Reader();
        Look(reader);
        Assert.Equal(1, reader.MalformedLines);
        Assert.DoesNotContain(_shown.Snapshot().Blocks, block => block.Kind == BlockKind.AssistantText);
        Write(whole[^20..] + "\n");
        Look(reader);
        Assert.Equal("Caf\u00E9 \U0001F680", Assert.Single(_shown.Snapshot().Blocks, block => block.Kind == BlockKind.AssistantText).Text);
    }

    [Fact]
    public void Reader_BegunInTheMiddle_ShowsAnOutputWithoutItsCall_AndOfAFileWrittenAnewBeginsAgain()
    {
        Append(Asks(new string('x', 4000)), Calls("one"));
        var before = new FileInfo(_path).Length;
        Append(Gives("1"), Says("Done"));
        var reader = Reader(new() { SnapshotBytes = (int)(new FileInfo(_path).Length - before) });
        Look(reader);
        Assert.Equal([(BlockKind.ToolResult, "1"), (BlockKind.AssistantText, "Done")], Blocks(_shown.Snapshot()));
        Assert.Null(_shown.Snapshot().Blocks[0].CallId);
        _step = 0;
        File.WriteAllText(_path, Asks("Anew") + "\n");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal([(BlockKind.UserText, "Anew")], Blocks(_shown.Snapshot()));
    }

    [Fact]
    public void Reset_ForgetsAllOfIt_SoThatTheSameTranscriptGivesTheSameAgain()
    {
        string[] lines = [Asks("Do it"), Says("One"), Asks("More"), Calls("one", "two"), Gives("user denied", "ERROR")];
        var decoder = new AgyLiveDecoder();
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

    // ---- the factory ----

    [Fact]
    public async Task Open_ReadsTheTranscriptInTheConversationsOwnFolderAlone_ToTheAgentsExit()
    {
        var theirs = TranscriptTail.AgyTranscript(_home, Other);
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        File.WriteAllText(theirs, Says("theirs") + "\n");
        Assert.Null(HybridLiveSourceFactory.Open(Mine));
        Assert.Null(HybridLiveSourceFactory.Open(Mine with { Session = "..\\" + Other }));
        _step = 0;
        Append(Asks("Do it"));
        await using var source = Assert.IsType<HybridLiveSource>(HybridLiveSourceFactory.Open(Mine));
        Append(Says("Ours"));
        source.Finish();
        await foreach (var live in source.Events.ReadAsync(CancellationToken.None)) _shown.Apply(live);
        Assert.Equal(["Do it", "Ours"], _shown.Snapshot().Blocks.Select(block => block.Text));
        await using var late = HybridLiveSourceFactory.Open(Mine, new() { SnapshotBytes = 100 });
        // Known once it is read.
        late!.Finish();
        await foreach (var _ in late.Events.ReadAsync(CancellationToken.None)) { }
        Assert.Equal((false, true), (source.StartsLate, late.StartsLate));
    }

    /// <summary>Makes a junction (/J) or a second name of a file (/H): neither needs a right that a test may lack, as a symbolic link does.</summary>
    private static void Link(string kind, string at, string to)
    {
        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", kind, at, to]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reading_OfAPlaceThatHasBecomeALinkSince_TakesNothingFromWhereItLeads(bool brain)
    {
        var theirs = TranscriptTail.AgyTranscript(_home, Other);
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        File.WriteAllText(theirs, Asks("theirs") + "\n");
        _step = 0;
        Append(Asks("ours"));
        await using var source = HybridLiveSourceFactory.Open(Mine)!;
        var reader = Assert.IsType<JsonlLiveReader>(source.Events);
        Look(reader);
        // The conversation's own folder, or the one that holds them all, where the same name then leads to another file.
        var place = brain ? Path.Combine(_home, "brain") : Path.Combine(_home, "brain", Session);
        var elsewhere = Path.Combine(_home, "elsewhere");
        Directory.Move(place, Path.Combine(_home, "kept"));
        if (brain)
        {
            var copy = Path.Combine(elsewhere, Path.GetRelativePath(place, _path));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.WriteAllText(copy, Asks("theirs", Start.AddSeconds(5)) + "\n");
        }
        Link("/J", place, brain ? elsewhere : Path.Combine(_home, "brain", Other));
        Assert.True(File.Exists(_path));
        for (var look = 0; look < 10; look++) Look(reader);
        Assert.Equal(["ours"], _shown.Snapshot().Blocks.Select(block => block.Text));
        Assert.Empty(HybridLiveSourceFactory.Prompts(Mine));
        Assert.Null(HybridLiveSourceFactory.Open(Mine));
        // Back in its place it is read again.
        Directory.Delete(place);
        Directory.Move(Path.Combine(_home, "kept"), place);
        Append(Says("ours too"));
        Look(reader);
        Assert.Equal(["ours", "ours too"], _shown.Snapshot().Blocks.Select(block => block.Text));
        Assert.Single(HybridLiveSourceFactory.Prompts(Mine));
    }

    [Fact]
    public void ATranscriptWithASecondName_IsNotRead()
    {
        var theirs = TranscriptTail.AgyTranscript(_home, Other);
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        File.WriteAllText(theirs, Asks("theirs") + "\n");
        Link("/H", _path, theirs);
        Assert.Null(HybridLiveSourceFactory.Open(Mine));
        Assert.Empty(HybridLiveSourceFactory.Prompts(Mine));
    }

    [Fact]
    public void Open_OfAFolderThatIsALinkToAnotherConversations_IsNull()
    {
        var theirs = TranscriptTail.AgyTranscript(_home, Other);
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        File.WriteAllText(theirs, Asks("theirs") + "\n");
        var mine = Path.Combine(_home, "brain", Session);
        Directory.Delete(mine, recursive: true);
        Link("/J", mine, Path.Combine(_home, "brain", Other));
        Assert.True(File.Exists(_path));
        Assert.Null(HybridLiveSourceFactory.Open(Mine));
        Assert.Empty(HybridLiveSourceFactory.Prompts(Mine));
        Directory.Delete(mine);
        Assert.NotNull(HybridLiveSourceFactory.Open(Mine with { Session = Other }));
    }

    [Fact]
    public void Prompts_ProveThePane_ByTheirPlaceWithinTheSecondOfTheEnter()
    {
        var entered = Start.AddMilliseconds(400);
        Append(Asks("just before", Start), Says("Done"));
        var proof = new PaneProof();
        proof.Began("agy", Session, Start.AddMinutes(-5));
        proof.Entered(DraftSubmit.Text, blocked: false, entered, AgyPromptPosition.Capture(new(_path)));
        bool Proved() => proof.Holds(Session, HybridLiveSourceFactory.Prompts(Mine), TimeSpan.Zero);
        Assert.Equal((1, false), (HybridLiveSourceFactory.Prompts(Mine).Count, Proved()));
        // A background task's message is nobody's request.
        Append(Notes("a task ended"));
        Assert.False(Proved());
        Append(Asks("since", Start));
        Assert.Equal(2, HybridLiveSourceFactory.Prompts(Mine).Count);
        Assert.True(Proved());
    }

    [Fact]
    public void Prompts_FindTheRequest_BehindALongTurn()
    {
        // A text cut within a character stands in the way of nothing after it.
        Append("{\"source\":\"USER_EXPLICIT\",\"type\":\"USER_INPUT\",\"content\":\"cut \\ud83d\"}", Asks("since", Start.AddSeconds(5)), Calls("one"), Gives(new string('x', TranscriptTail.TailBytes)));
        Assert.Empty(TranscriptTail.AgyPrompts(new(_path)));
        Assert.Single(HybridLiveSourceFactory.Prompts(Mine));
    }
}
