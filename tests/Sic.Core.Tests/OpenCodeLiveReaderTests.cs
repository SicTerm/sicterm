using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Consult;
using Sic.Core.Sessions.Live;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Following an OpenCode session as OpenCode writes it, on databases with the tables and the JSON of OpenCode 2.5.</summary>
public sealed class OpenCodeLiveReaderTests : IDisposable
{
    private const string Session = "ses_ef18561f8ffeGZqmbqg6IknrnW", Other = "ses_ef18561f8ff0AAAAbbbbCCCCdd", Subagent = "ses_ef18561f8fe0ZZZZyyyyXXXXww";
    private const long Start = 1_797_450_940_000;
    private static readonly SessionStamp Stamp = new(new RunKey("pane-1", 1), 0);
    private const string Schema = """
        CREATE TABLE session_v2(id TEXT PRIMARY KEY,parent_id TEXT,directory TEXT NOT NULL,title TEXT,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL);
        CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,data TEXT NOT NULL);
        CREATE UNIQUE INDEX session_message_session_seq_idx ON session_message(session_id,seq);
        """;
    private const string PartSchema = """
        CREATE TABLE session_part(message_id TEXT NOT NULL,session_id TEXT NOT NULL,ordinal INTEGER NOT NULL,type TEXT NOT NULL,call_id TEXT,
          time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,data TEXT NOT NULL,PRIMARY KEY(message_id,ordinal));
        """;

    private readonly string _home = Path.Combine(Path.GetTempPath(), "sic-opencode-live-" + Guid.NewGuid().ToString("N"));
    private readonly LiveReducer _shown = new(Stamp);
    /// <summary>The time of the next write: each has its own.</summary>
    private long _now = Start;

    public OpenCodeLiveReaderTests() => Directory.CreateDirectory(_home);

    // Fails if a reader has left the database open: Windows deletes no file that is.
    public void Dispose() => Directory.Delete(_home, recursive: true);

    private string Database => Path.Combine(_home, "opencode.db");

    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private void Sql(string sql, params (string Name, object Value)[] values)
    {
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private void Create(bool parts = true)
    {
        Sql(Schema + (parts ? PartSchema : ""));
        AddSession(Session);
        AddSession(Other);
        AddSession(Subagent, Session);
    }

    private void AddSession(string id, string? parent = null) =>
        Sql("INSERT INTO session_v2 VALUES($id,$parent,'C:/Work','T',1,1)", ("$id", id), ("$parent", (object?)parent ?? DBNull.Value));

    /// <summary>Writes a row, or writes it again.</summary>
    private void Message(string id, string type, long seq, object data, string session = Session) => Sql("""
        INSERT INTO session_message VALUES($id,$session,$type,$seq,$now,$now,$data) ON CONFLICT(id) DO UPDATE SET data=$data,time_updated=$now
        """, ("$id", id), ("$session", session), ("$type", type), ("$seq", seq), ("$now", ++_now), ("$data", data as string ?? JsonSerializer.Serialize(data)));

    private void PartOf(string message, long ordinal, string type, object data, string session = Session) => Sql("""
        INSERT INTO session_part VALUES($id,$session,$ordinal,$type,NULL,$now,$now,$data) ON CONFLICT(message_id,ordinal) DO UPDATE SET data=$data,time_updated=$now
        """, ("$id", message), ("$session", session), ("$ordinal", ordinal), ("$type", type), ("$now", ++_now), ("$data", data as string ?? JsonSerializer.Serialize(data)));

    private void User(string id, long seq, string text, string session = Session) => Message(id, "user", seq, new { text, files = Array.Empty<object>(), time = new { created = _now } }, session);

    private void Assistant(string id, long seq, string? finish = null, (int Input, int Output)? tokens = null, string session = Session) => Message(id, "assistant", seq, new
    {
        agent = "build", model = new { id = "gpt-fixture", providerID = "openai" }, content = Array.Empty<object>(), finish,
        tokens = tokens is { } used ? new { input = used.Input, output = used.Output, reasoning = 1, cache = new { read = 10, write = 5 } } : null
    }, session);

    private void Text(string message, long ordinal, string text, string session = Session) => PartOf(message, ordinal, "text", new { type = "text", text }, session);

    private void Idle(string id, long seq, string outcome = "succeeded", object? error = null) => Message(id, "idle", seq, new { outcome, error });

    private static object Call(string status, object? input = null, string? result = null, string? error = null) => new
    {
        type = "tool", id = "call_1", name = "read", state = new
        {
            status, input = input ?? new { path = "a.txt" }, content = result is null ? null : new[] { new { type = "text", text = result } },
            error = error is null ? null : new { type = "tool.execution", message = error }
        }
    };

    private OpenCodeLiveReader Reader(OpenCodeLiveOptions? options = null) => new(_home, Session, Stamp, options);

    private IReadOnlyList<LiveEvent> Look(OpenCodeLiveReader reader)
    {
        var events = reader.Poll();
        foreach (var live in events) _shown.Apply(live);
        return events;
    }

    private IEnumerable<string> Texts => _shown.Snapshot().Blocks.Select(block => block.Text);

    private static HybridLiveTarget Target(string home, string session = Session) => new("opencode", home, session, Stamp);

    [Fact]
    public void Read_BeginsWithWhatTheSessionHolds_WithItsReasoningAndToolCalls()
    {
        Create();
        Message("s0", "agent-switched", 1, new { agent = "build" });
        User("u1", 4, "Find the lighthouse");
        Assistant("a1", 5, "tool-calls", (100, 20));
        PartOf("a1", 0, "reasoning", new { type = "reasoning", text = "Look at the file first.", time = new { completed = 2 } });
        PartOf("a1", 1, "tool", Call("completed", result: "a lighthouse"));
        Assistant("a2", 7, "stop", (200, 30));
        Text("a2", 0, "It is in a.txt.");
        Idle("i1", 9);
        Message("x1", "system", 10, new { text = "INSTRUCTIONS" });
        Look(Reader());
        var state = _shown.Snapshot();
        Assert.Equal([(BlockKind.UserText, "Find the lighthouse"), (BlockKind.Thinking, "Look at the file first."), (BlockKind.ToolCall, """{"path":"a.txt"}"""),
            (BlockKind.ToolResult, "a lighthouse"), (BlockKind.AssistantText, "It is in a.txt.")], state.Blocks.Select(block => (block.Kind, block.Text)));
        Assert.All(state.Blocks, block => Assert.True(block.Finished));
        var (call, result) = (state.Blocks[2], state.Blocks[3]);
        Assert.Equal(("read", false, call.CallId), (call.ToolName, call.IsError, result.CallId));
        var turn = Assert.Single(state.Turns);
        Assert.Equal(("gpt-fixture", TurnOutcome.Completed), (turn.Model, turn.Outcome!.Value));
        Assert.Equal((330, 52), (state.Usage[0].Input, state.Usage[0].Output));
        Assert.Equal(246, state.Usage[1].ContextUsed);
    }

    [Fact]
    public void Read_FollowsATurnAsItIsWritten()
    {
        Create();
        var reader = Reader();
        Assert.Empty(Look(reader));
        User("u1", 1, "Go");
        Look(reader);
        Assert.NotNull(_shown.Snapshot().OpenTurn);
        Assistant("a1", 2);
        PartOf("a1", 0, "reasoning", new { type = "reasoning", text = "" });
        Text("a1", 1, "Let me");
        Look(reader);
        // Only what was added is told, and nothing where nothing was written.
        Text("a1", 1, "Let me look.");
        Assert.True(Assert.Single(Look(reader)).Payload is BlockChanged { Change: BlockChange.Append, Text: " look." });
        Assert.Empty(Look(reader));
        // Written anew, it is told whole.
        Text("a1", 1, "I will look.");
        Assert.True(Assert.Single(Look(reader)).Payload is BlockChanged { Change: BlockChange.Replace, Text: "I will look." });
        Assert.False(_shown.Snapshot().Blocks[1].Finished);

        PartOf("a1", 2, "tool", Call("streaming", input: "{\"pa"));
        Look(reader);
        Assert.Equal((true, "{\"pa", false), (_shown.Snapshot().Blocks[1].Finished, _shown.Snapshot().Blocks[2].Text, _shown.Snapshot().Blocks[2].Finished));
        PartOf("a1", 2, "tool", Call("running"));
        Look(reader);
        Assert.Equal(("""{"path":"a.txt"}""", false), (_shown.Snapshot().Blocks[2].Text, _shown.Snapshot().Blocks[2].Finished));
        PartOf("a1", 2, "tool", Call("error", error: "no such file"));
        Assistant("a1", 2, "tool-calls");
        Look(reader);
        var blocks = _shown.Snapshot().Blocks;
        Assert.Equal((true, true, "no such file", true), (blocks[2].Finished, blocks[2].IsError, blocks[3].Text, blocks[3].IsError));
        Assert.NotNull(_shown.Snapshot().OpenTurn);

        Assistant("a2", 3, "stop");
        Text("a2", 0, "It is not there.");
        Idle("i1", 4);
        Look(reader);
        Assert.Equal(TurnOutcome.Completed, Assert.Single(_shown.Snapshot().Turns).Outcome);
        Assert.Equal("It is not there.", Texts.Last());
        Assert.Empty(Look(reader));
        // The output of an old call is taken out again.
        PartOf("a1", 2, "tool", Call("error", error: "[cleared]"));
        Look(reader);
        Assert.Equal("[cleared]", _shown.Snapshot().Blocks[3].Text);
    }

    [Theory]
    [InlineData("succeeded", TurnOutcome.Completed)]
    [InlineData("interrupted", TurnOutcome.Interrupted)]
    [InlineData("failed", TurnOutcome.Failed)]
    [InlineData("something new", TurnOutcome.Unknown)]
    public void Read_AnIdleRowSaysHowTheTurnEnded_AndEndsACallLeftRunning(string outcome, TurnOutcome expected)
    {
        Create();
        User("u1", 1, "Go");
        Assistant("a1", 2);
        PartOf("a1", 0, "tool", Call("running"));
        Idle("i1", 3, outcome, outcome == "failed" ? new { type = "provider.quota", message = "Limit reached" } : null);
        Look(Reader());
        var state = _shown.Snapshot();
        Assert.Equal((expected, outcome == "failed" ? "provider.quota" : outcome), (Assert.Single(state.Turns).Outcome!.Value, state.Turns[0].ProviderReason));
        Assert.Equal((true, null), (state.Blocks[1].Finished, state.Blocks[1].IsError));
        Assert.Equal(outcome == "failed" ? ["Limit reached"] : [], state.Blocks.Where(block => block.Kind == BlockKind.Notice).Select(block => block.Text));
    }

    [Fact]
    public void Read_ANotificationIsNoRequest_AndTheAnswerToItIsATurnOfItsOwn()
    {
        Create();
        User("u1", 1, "Go");
        Idle("i1", 2);
        Message("n1", "synthetic", 3, new { text = "FOR-THE-MODEL", description = "Results are ready" });
        var reader = Reader();
        Look(reader);
        Assert.Null(_shown.Snapshot().OpenTurn);
        Assistant("a1", 4);
        Text("a1", 0, "Reading them.");
        Message("c1", "compaction", 5, new { status = "running" });
        Look(reader);
        Assert.NotNull(_shown.Snapshot().OpenTurn);
        Message("c1", "compaction", 5, new { status = "completed" });
        Look(reader);
        Assert.Equal([(BlockKind.UserText, "Go"), (BlockKind.Activity, "Results are ready"), (BlockKind.AssistantText, "Reading them."), (BlockKind.Notice, "Conversation compacted")],
            _shown.Snapshot().Blocks.Select(block => (block.Kind, block.Text)));
    }

    [Fact]
    public void Read_MessagesFromBefore25HoldTheirWordsThemselves()
    {
        Create(parts: false);
        User("u1", 1, "Go");
        Message("a1", "assistant", 2, new { content = new[] { new { type = "reasoning", text = "Hm." }, new { type = "text", text = "Re" } } });
        var reader = Reader();
        Look(reader);
        Message("a1", "assistant", 2, new { content = new[] { new { type = "reasoning", text = "Hm." }, new { type = "text", text = "Ready." } }, finish = "stop" });
        Assert.True(Look(reader)[0].Payload is BlockChanged { Change: BlockChange.Append, Text: "ady." });
        Assert.Equal(["Go", "Hm.", "Ready."], Texts);
        Assert.All(_shown.Snapshot().Blocks, block => Assert.True(block.Finished));
    }

    [Fact]
    public void Read_ShowsNothingOfAnotherSession_NorOfASubagents()
    {
        Create();
        User("u1", 1, "ours");
        User("u2", 1, "theirs", Other);
        User("u3", 1, "a sub-agent's", Subagent);
        var reader = Reader();
        Look(reader);
        User("u4", 2, "theirs too", Other);
        Assistant("a4", 3, session: Other);
        Text("a4", 0, "their answer", Other);
        Assert.Empty(Look(reader));
        Assert.Equal(["ours"], Texts);
        // A sub-agent's session is no pane's, and an id is taken as it is written.
        Assert.Null(HybridLiveSourceFactory.Open(Target(_home, Subagent)));
        Assert.Null(HybridLiveSourceFactory.Open(Target(_home, Session.ToUpperInvariant())));
        Assert.Throws<ArgumentException>(() => new OpenCodeLiveReader(_home, "ses_%", Stamp));
    }

    [Fact]
    public void Read_RowsTakenBackOrReplacedBeginAnew()
    {
        Create();
        User("u1", 1, "First");
        Idle("i1", 2);
        User("u2", 3, "Second");
        Assistant("a2", 4);
        Text("a2", 0, "Half");
        var reader = Reader();
        Look(reader);
        Sql("DELETE FROM session_part WHERE message_id='a2'; DELETE FROM session_message WHERE seq>=3;");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["First"], Texts);
        // As many as before, and others.
        User("u3", 5, "Third");
        Look(reader);
        Sql("DELETE FROM session_message WHERE id='u3'");
        User("u4", 5, "Fourth");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["First", "Fourth"], Texts);
        // Another database in its place.
        File.Delete(Database);
        Create();
        User("v1", 1, "Another");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["Another"], Texts);
    }

    [Fact]
    public void Read_ALongSessionBeginsWithItsNewestTurns()
    {
        Create();
        for (var i = 0; i < 20; i++)
        {
            User("u" + i, 3 * i + 1, "Request " + i);
            Assistant("a" + i, 3 * i + 2, "stop");
            Text("a" + i, 0, new string('r', 1000));
            Idle("i" + i, 3 * i + 3);
        }
        var reader = Reader(new() { SnapshotBytes = 10_000 });
        Look(reader);
        var requests = _shown.Snapshot().Blocks.Where(block => block.Kind == BlockKind.UserText).Select(block => block.Text).ToList();
        Assert.True(reader.StartsLate);
        Assert.InRange(requests.Count, 2, 8);
        Assert.Equal(BlockKind.UserText, _shown.Snapshot().Blocks[0].Kind);
        Assert.Equal("Request 19", requests[^1]);
        User("u20", 100, "Request 20");
        Assert.DoesNotContain(Look(reader), live => live.Payload is SourceReset);
        // One undone long before what is followed is noticed too.
        Sql("DELETE FROM session_message WHERE id='u0'");
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        // Read whole, it does not.
        var whole = Reader();
        Assert.NotEmpty(whole.Poll());
        Assert.False(whole.StartsLate);
    }

    [Fact]
    public void Read_OnlyTheNewestRowsAreFollowed()
    {
        Create();
        var reader = Reader();
        for (var i = 1; i <= OpenCodeLiveReader.Window + 40; i++) User("u" + i, i, "r" + i);
        Look(reader);
        Assert.Equal((OpenCodeLiveReader.Window, 40), reader.Kept);
        Assert.Empty(Look(reader));
        User("last", 1000, "last");
        Assert.DoesNotContain(Look(reader), live => live.Payload is SourceReset);
        Assert.Equal((OpenCodeLiveReader.Window, 41), reader.Kept);
    }

    [Fact]
    public void Read_ARecordTooLongOrMalformedIsPassedOver_AndTheRestIsRead()
    {
        Create();
        User("u1", 1, "Go");
        Assistant("a1", 2, "stop");
        PartOf("a1", 0, "text", "{ not json");
        Text("a1", 1, new string('x', 5000));
        Text("a1", 2, "Done.");
        Message("a2", "assistant", 3, "[1");
        Message("u2", "user", 4, new { text = new string('y', 5000) });
        var reader = Reader(new() { RecordBytes = 2000 });
        Look(reader);
        var blocks = _shown.Snapshot().Blocks;
        Assert.Equal([BlockKind.UserText, BlockKind.Notice, BlockKind.AssistantText, BlockKind.Notice], blocks.Select(block => block.Kind));
        Assert.Equal("Done.", blocks[2].Text);
        Assert.Equal(_shown.Snapshot().OpenTurn!.TurnId, blocks[3].TurnId);
        Assert.Empty(Look(reader));
        PartOf("a1", 0, "text", new { type = "text", text = "Whole now." });
        Look(reader);
        Assert.Contains("Whole now.", Texts);
    }

    [Fact]
    public void Read_AMissingSessionIsToldWhenItLasts_AndWhatWasShownStands()
    {
        var reader = Reader(new() { FailuresTold = 2 });
        Assert.Empty(Look(reader));
        Create();
        User("u1", 1, "Go");
        Look(reader);
        File.Move(Database, Database + "-away");
        Assert.Empty(Look(reader));
        Assert.IsType<SourceUnavailable>(Assert.Single(Look(reader)).Payload);
        Assert.Empty(Look(reader));
        Assert.Equal(["Go"], Texts);
        Assert.NotNull(_shown.Snapshot().OpenTurn);
        File.Move(Database + "-away", Database);
        Assert.DoesNotContain(Look(reader), live => live.Payload is SourceReset or BlockChanged);
        Assert.Null(_shown.Snapshot().Unavailable);
        Assert.Empty(Look(reader));
        Sql("DELETE FROM session_v2 WHERE id='" + Session + "'");
        Look(reader);
        Assert.Contains("not there", Assert.IsType<SourceUnavailable>(Assert.Single(Look(reader)).Payload).Reason);
    }

    [Fact]
    public void Read_ALockedDatabaseIsTriedAgain_AndOpenedAllTheSame()
    {
        Create();
        User("u1", 1, "Go");
        var reader = Reader(new() { FailuresTold = 1 });
        using (var held = Connect())
        {
            using var command = held.CreateCommand();
            command.CommandText = "BEGIN EXCLUSIVE";
            command.ExecuteNonQuery();
            Assert.Contains("locked", Assert.IsType<SourceUnavailable>(Assert.Single(Look(reader)).Payload).Reason);
            Assert.Equal(TimeSpan.FromMilliseconds(250), reader.Wait(TimeSpan.FromSeconds(1)));
            Assert.Empty(HybridLiveSourceFactory.Prompts(Target(_home)));
        }
        Look(reader);
        Assert.Equal(["Go"], Texts);
        Assert.Null(_shown.Snapshot().Unavailable);
        Assert.Equal(TimeSpan.FromSeconds(4), reader.Wait(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task Read_ADatabaseOfAnotherFormIsNotRead()
    {
        File.WriteAllText(Database, new string('x', 8192));
        Assert.Contains("not a database", await WhyAsync());
        File.Delete(Database);
        Sql("CREATE TABLE session(id TEXT)");
        Assert.Contains("schema", await WhyAsync());
        File.Delete(Database);
        // Views by the tables' names, over whatever they may be.
        Sql(Schema.Replace("session_message", "kept_message", StringComparison.Ordinal) + "CREATE VIEW session_message AS SELECT * FROM kept_message;");
        AddSession(Session);
        Assert.Contains("schema", await WhyAsync());
        File.Delete(Database);
        Sql(Schema + PartSchema.Replace("session_part", "kept_part", StringComparison.Ordinal) + "CREATE VIEW session_part AS SELECT * FROM kept_part;");
        AddSession(Session);
        Assert.Contains("schema", await WhyAsync());

        async Task<string> WhyAsync()
        {
            Assert.Empty(HybridLiveSourceFactory.Prompts(Target(_home)));
            await using var source = HybridLiveSourceFactory.Open(Target(_home), new() { FailuresTold = 1 });
            source!.Finish();
            await foreach (var live in source.Events.ReadAsync(CancellationToken.None)) return Assert.IsType<SourceUnavailable>(live.Payload).Reason;
            throw new InvalidOperationException("Nothing was told.");
        }
    }

    [Fact]
    public void Read_WritesNothing_AndLetsOpenCodeWriteMeanwhile()
    {
        Create();
        Sql("PRAGMA journal_mode=WAL");
        using var writer = Connect();
        User("u1", 1, "Go");
        var before = Bytes();
        using (var command = writer.CreateCommand())
        {
            command.CommandText = "BEGIN IMMEDIATE; UPDATE session_message SET data='{\"text\":\"Unsaved\"}',time_updated=2;";
            command.ExecuteNonQuery();
            var reader = Reader();
            Look(reader);
            Assert.Equal(["Go"], Texts);
            command.CommandText = "COMMIT";
            command.ExecuteNonQuery();
            Look(reader);
            Assert.Equal(["Unsaved"], Texts);
        }
        Assert.Equal(before, Bytes());

        byte[] Bytes()
        {
            using var stream = new FileStream(Database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    [Fact]
    public async Task Open_GivesTheSessionFromItsAppearanceToTheAgentsExit()
    {
        Assert.Null(HybridLiveSourceFactory.Open(Target(_home)));
        Sql(Schema + PartSchema);
        // The database holds other sessions, and this one is still to come.
        AddSession(Other);
        Assert.Null(HybridLiveSourceFactory.Open(Target(_home)));
        AddSession(Session);
        User("u1", 1, "Go");
        await using var source = HybridLiveSourceFactory.Open(Target(_home), new() { Interval = TimeSpan.FromMilliseconds(5) })!;
        Assert.False(source.StartsLate);
        await foreach (var live in source.Events.ReadAsync(CancellationToken.None))
        {
            _shown.Apply(live);
            if (live.Payload is not BlockChanged { Kind: BlockKind.UserText }) continue;
            // Written as the agent exits.
            Assistant("a1", 2, "stop");
            Text("a1", 0, "Done.");
            Idle("i1", 3);
            source.Finish();
        }
        Assert.Equal(["Go", "Done."], Texts);
        Assert.Equal(TurnOutcome.Completed, Assert.Single(_shown.Snapshot().Turns).Outcome);
        await using var late = HybridLiveSourceFactory.Open(Target(_home), new() { SnapshotBytes = 1 })!;
        await foreach (var _ in late.Events.ReadAsync(CancellationToken.None)) break;
        Assert.True(late.StartsLate);
    }

    [Fact]
    public async Task ReadAsync_StoppedInTheMiddleOfALook_GoesOnWithTheRestOfIt()
    {
        Create();
        User("u1", 1, "One");
        User("u2", 2, "Two");
        var reader = Reader(new() { Interval = TimeSpan.FromMilliseconds(5) });
        using var stop = new CancellationTokenSource();
        var events = new List<LiveEvent>();
        await foreach (var live in reader.ReadAsync(stop.Token))
        {
            events.Add(live);
            if (events.Count == 2) stop.Cancel();
        }
        Assert.Equal(2, events.Count);
        reader.Finish();
        await foreach (var live in reader.ReadAsync(CancellationToken.None)) events.Add(live);
        Assert.Equal(Reader().Poll(), events);
        await reader.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => { await foreach (var _ in reader.ReadAsync(CancellationToken.None)) { } });
    }

    [Fact]
    public void Prompts_AreThoseOfThePanesOwnSession_SoThatAnothersProveNothing()
    {
        var entered = DateTimeOffset.FromUnixTimeMilliseconds(Start + 1000);
        var proof = new PaneProof();
        proof.Began("opencode", Session, entered.AddMinutes(-5));
        proof.Entered(DraftSubmit.Text, blocked: false, entered);
        bool Proved() => proof.Holds(Session, HybridLiveSourceFactory.Prompts(Target(_home)), TimeSpan.Zero);
        Assert.Empty(HybridLiveSourceFactory.Prompts(Target(_home)));
        Create();
        User("u1", 1, "before");
        _now = Start + 2000;
        User("u2", 1, "theirs", Other);
        User("u3", 1, "a sub-agent's", Subagent);
        Message("n1", "synthetic", 2, new { text = "a plugin's" });
        Message("u4", "user", 3, "not json");
        Assert.Equal(["before"], HybridLiveSourceFactory.Prompts(Target(_home)).Select(prompt => prompt.Text));
        Assert.False(Proved());
        Assert.Empty(HybridLiveSourceFactory.Prompts(Target(_home, Subagent)));
        User("u5", 4, "ours");
        Assert.Equal(["before", "ours"], HybridLiveSourceFactory.Prompts(Target(_home)).Select(prompt => prompt.Text));
        Assert.True(Proved());
    }

    // ---- the agent's folder is left as it is ----

    private Dictionary<string, string> Files(string? folder = null) => new DirectoryInfo(folder ?? _home).EnumerateFiles().ToDictionary(file => file.Name, file =>
    {
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return file.Name.EndsWith("-shm", StringComparison.Ordinal) ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    });

    private async Task ReadEverywayAsync(string home, params string[] expected)
    {
        Assert.Equal(["Go"], HybridLiveSourceFactory.Prompts(Target(home)).Select(prompt => prompt.Text));
        await using var source = HybridLiveSourceFactory.Open(Target(home))!;
        source.Finish();
        var shown = new LiveReducer(Stamp);
        await foreach (var live in source.Events.ReadAsync(CancellationToken.None)) shown.Apply(live);
        Assert.Equal(expected, shown.Snapshot().Blocks.Select(block => block.Text));
    }

    [Fact]
    public async Task Read_AnIdleWalDatabase_MakesNothingBesideIt()
    {
        Create();
        User("u1", 1, "Go");
        Sql("PRAGMA journal_mode=WAL");
        var before = Files();
        Assert.Equal(["opencode.db"], before.Keys);
        await ReadEverywayAsync(_home, "Go");
        Assert.Equal(before, Files());
    }

    [Fact]
    public async Task Read_AWalLeftBehind_IsReadAndLeftAsItIs_WithItsShmAndWithout()
    {
        Create();
        Sql("PRAGMA journal_mode=WAL");
        var (both, alone) = (Path.Combine(_home, "both"), Path.Combine(_home, "alone"));
        using (var writer = Connect())
        using (var holds = writer.CreateCommand())
        {
            // One that has read keeps the WAL there.
            holds.CommandText = "SELECT COUNT(*) FROM session_message";
            holds.ExecuteScalar();
            User("u1", 1, "Go");
            // As a crash leaves them: what was asked is in the WAL alone.
            foreach (var folder in new[] { both, alone })
            {
                Directory.CreateDirectory(folder);
                foreach (var end in folder == both ? new[] { "", "-wal", "-shm" } : ["", "-wal"])
                {
                    using var from = new FileStream(Database + end, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var to = File.Create(Path.Combine(folder, "opencode.db" + end));
                    from.CopyTo(to);
                }
            }
        }
        foreach (var folder in new[] { both, alone })
        {
            var before = Files(folder);
            Assert.Equal(folder == both ? 3 : 2, before.Count);
            await ReadEverywayAsync(folder, "Go");
            Assert.Equal(before, Files(folder));
        }
    }

    // ---- the pane's own session, and OpenCode's own tables ----

    [Theory]
    [InlineData("session_v2")]
    [InlineData("session_message")]
    [InlineData("session_part")]
    public void Read_AVirtualTableByOneOfTheNamesIsNotRead(string name)
    {
        var columns = name switch { "session_v2" => "id,parent_id", "session_message" => "id,session_id,type,seq,time_created,time_updated,data", _ => "message_id,session_id,ordinal,type,time_updated,data" };
        Sql(string.Concat((Schema + PartSchema).Split(';', StringSplitOptions.RemoveEmptyEntries).Where(sql => sql.Trim().Length > 0 && !sql.Contains(" " + name + "(", StringComparison.Ordinal) && !sql.Contains("INDEX", StringComparison.Ordinal))
            .Select(sql => sql + ";")) + $"CREATE VIRTUAL TABLE {name} USING fts5({columns});");
        if (name != "session_v2") AddSession(Session); else Sql("INSERT INTO session_v2(id,parent_id) VALUES('" + Session + "',NULL)");
        if (name == "session_message") Sql("INSERT INTO session_message VALUES('u1','" + Session + "','user',1,1,1,'{\"text\":\"Go\"}')"); else User("u1", 1, "Go");
        Assert.Contains("schema", Assert.IsType<SourceUnavailable>(Assert.Single(Reader(new() { FailuresTold = 1 }).Poll()).Payload).Reason);
        Assert.Empty(HybridLiveSourceFactory.Prompts(Target(_home)));
    }

    [Fact]
    public void Read_AnIdThatDiffersInCaseIsAnotherSessions_WhateverTheColumnsCollation()
    {
        var other = Session.ToLowerInvariant();
        Sql((Schema + PartSchema).Replace("session_id TEXT NOT NULL", "session_id TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal)
            .Replace("message_id TEXT NOT NULL", "message_id TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal).Replace("id TEXT PRIMARY KEY,parent_id", "id TEXT COLLATE NOCASE,parent_id", StringComparison.Ordinal));
        AddSession(other);
        User("u1", 1, "theirs", other);
        Assert.Null(HybridLiveSourceFactory.Open(Target(_home)));
        Assert.Empty(HybridLiveSourceFactory.Prompts(Target(_home)));
        AddSession(Session);
        Assert.Empty(HybridLiveSourceFactory.Prompts(Target(_home)));
        Look(Reader());
        Assert.Empty(Texts);
        // Parts of a message by an id that differs in its case alone.
        Assistant("a2", 2);
        Text("A2", 0, "a stray part");
        Text("a2", 1, "ours");
        Look(Reader());
        Assert.Equal(["ours"], Texts);
    }

    [Fact]
    public void Proof_TellsOpenCodesIdsApartByTheirCase()
    {
        var (at, other) = (DateTimeOffset.UnixEpoch, Session.ToLowerInvariant());
        var proof = new PaneProof();
        proof.Began("opencode", Session, at);
        Assert.Equal((true, true, false, false), (proof.Names(Session), proof.Holds(Session), proof.Names(other), proof.Holds(other)));
        proof.Entered(DraftSubmit.Text, blocked: false, at);
        Assert.False(proof.Holds(other, [new("user", "Go", at.AddSeconds(1), null)], TimeSpan.Zero));
        Assert.False(PaneProof.Same(Session, other));
        Assert.Equal(ConsultPlace.Elsewhere, ConsultInsert.Place(Session, other, known: true, empty: false));
        proof.Began("claude", "5D0C5C0E-8a51-4a0b-9f0e-3c1f0f7f0a01", at);
        Assert.True(proof.Holds("5d0c5c0e-8a51-4a0b-9f0e-3c1f0f7f0a01"));
    }

    [Fact]
    public void Read_NothingReachedThroughALinkIsRead()
    {
        var real = Directory.CreateDirectory(Path.Combine(_home, "real")).FullName;
        Create();
        User("u1", 1, "Go");
        File.Move(Database, Path.Combine(real, "opencode.db"));
        var link = Path.Combine(_home, "link");
        GrokLiveReaderTests.Junction(link, real);
        Refused(link);
        Directory.Delete(link);
        // Each file beside it. A junction in its place is as much a link, and any user may make one.
        foreach (var end in new[] { "-wal", "-shm", "-journal" })
        {
            var home = Directory.CreateDirectory(Path.Combine(_home, "file" + end)).FullName;
            File.Copy(Path.Combine(real, "opencode.db"), Path.Combine(home, "opencode.db"));
            GrokLiveReaderTests.Junction(Path.Combine(home, "opencode.db" + end), real);
            Refused(home);
            Directory.Delete(Path.Combine(home, "opencode.db" + end));
        }
        // The database itself, where Windows lets the user make a link to a file.
        var alone = Directory.CreateDirectory(Path.Combine(_home, "file")).FullName;
        try { File.CreateSymbolicLink(Path.Combine(alone, "opencode.db"), Path.Combine(real, "opencode.db")); }
        catch (IOException) { return; }
        Refused(alone);

        void Refused(string home)
        {
            var reader = new OpenCodeLiveReader(home, Session, Stamp, new() { FailuresTold = 1 });
            Assert.Contains("link", Assert.IsType<SourceUnavailable>(Assert.Single(reader.Poll()).Payload).Reason);
            Assert.Empty(HybridLiveSourceFactory.Prompts(Target(home)));
        }
    }

    // ---- bounds ----

    [Fact]
    public void Read_ATurnLongerThanAllAReadingBeginsWith_IsShownFromItsLastMessage()
    {
        Create();
        User("u1", 1, "Go");
        Assistant("a1", 2, "stop");
        Text("a1", 0, new string('r', 5000));
        Idle("i1", 3);
        var reader = Reader(new() { SnapshotBytes = 1000 });
        Look(reader);
        Assert.Equal([5000], Texts.Select(text => text.Length));
        Assert.Equal(TurnOutcome.Completed, Assert.Single(_shown.Snapshot().Turns).Outcome);
        Assert.True(reader.StartsLate);
    }

    [Fact]
    public async Task Read_MoreThanOneLookTakes_IsGivenByTheNextOnes_InItsOrder()
    {
        Create();
        User("u0", 1, "Request 0");
        var options = new OpenCodeLiveOptions { LookBytes = 3000, RecordBytes = 2000 };
        await using var reader = Reader(options);
        Look(reader);
        var expected = new List<string> { "Request 0" };
        for (var i = 1; i <= 6; i++)
        {
            Assistant("a" + i, 10 * i, "stop");
            for (var part = 0; part < 4; part++) { expected.Add($"{i}.{part} " + new string('r', 900)); Text("a" + i, part, expected[^1]); }
            Idle("i" + i, 10 * i + 1);
            User("u" + i, 10 * i + 2, "Request " + i);
            expected.Add("Request " + i);
        }
        var first = Look(reader);
        Assert.InRange(first.Sum(live => (live.Payload as BlockChanged)?.Text?.Length ?? 0), 1, 3000);
        // The agent has exited: all of it is given before the events end.
        reader.Finish();
        await foreach (var live in reader.ReadAsync(CancellationToken.None)) { Assert.IsNotType<SourceReset>(live.Payload); _shown.Apply(live); }
        Assert.Equal(expected, Texts);
        Assert.Equal(7, _shown.Snapshot().Turns.Count);
    }

    [Fact]
    public void Read_MoreRowsOrPartsThanAreFollowed_AreNotAskedAfter()
    {
        Create();
        User("u0", 1, "Request 0");
        var options = new OpenCodeLiveOptions { MostRows = 2 * OpenCodeLiveReader.Window, MostParts = 50, FailuresTold = 1 };
        var reader = Reader(options);
        Look(reader);
        using (var connection = Connect())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "WITH RECURSIVE n(i) AS (SELECT 2 UNION ALL SELECT i+1 FROM n WHERE i<1000) INSERT INTO session_message SELECT 'r'||i,'" + Session + "','user',i,1,1,'{\"text\":\"r'||i||'\"}' FROM n";
            command.ExecuteNonQuery();
        }
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.True(reader.StartsLate);
        Assert.InRange(_shown.Snapshot().Blocks.Count, 1, OpenCodeLiveReader.Window);
        Assert.Equal("r1000", Texts.Last());
        Assert.Empty(Look(reader));
        // Before what is followed no more are counted than that either.
        Assert.Equal(options.MostRows, reader.Kept.Before);
        Assistant("a1", 2000);
        Sql("WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i<60) INSERT INTO session_part SELECT 'a1','" + Session + "',i,'text',NULL,1,1,'{\"text\":\"p\"}' FROM n");
        Assert.Contains("more parts", Assert.IsType<SourceUnavailable>(Assert.Single(Look(reader)).Payload).Reason);
    }

    [Fact]
    public async Task Read_StoppedInTheMiddleOfAQuery_EndsAtOnce_AndIsNoFailure()
    {
        Create();
        User("u1", 1, "Go");
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var began = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<OperationCanceledException>(() => Task.Run(() => Sic.Core.Sessions.SqliteUntouched.Read(Database, (connection, _) =>
        {
            using var endless = connection.CreateCommand();
            endless.CommandText = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n) SELECT COUNT(*) FROM n";
            return endless.ExecuteScalar();
        }, stop.Token)));
        Assert.InRange(began.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        // A look that was stopped has told and lost nothing.
        var reader = Reader(new() { FailuresTold = 1 });
        Assert.Empty(reader.Poll(stop.Token));
        Look(reader);
        Assert.Equal(["Go"], Texts);
    }

    /// <summary>Looks until nothing is left: as many times as <paramref name="most"/>, and more is a failure.</summary>
    private void Drain(OpenCodeLiveReader reader, int bytes, int most = 50)
    {
        for (var quiet = 0; quiet < 10; most--)
        {
            Assert.True(most > 0, "it goes on without end");
            quiet = Look(reader).Count == 0 ? quiet + 1 : 0;
            Assert.InRange(reader.Taken, 0, bytes);
        }
    }

    [Fact]
    public void Read_ALookTakesNoMoreThanItMay_WithWhatItCompares_AndWithWhatItReadsAnew()
    {
        Create();
        User("u1", 1, "Go");
        Assistant("a1", 2);
        PartOf("a1", 0, "tool", Call("completed", result: "a result"));
        for (var i = 1; i <= 3; i++) Text("a1", i, i + new string('r', 900));
        var reader = Reader(new() { LookBytes = 3000, RecordBytes = 2000 });
        Drain(reader, 3000);
        // New ones take most of a look, and what is not changed is compared with the rest.
        for (var i = 4; i <= 5; i++) Text("a1", i, i + new string('r', 900));
        Drain(reader, 3000);
        Assert.Equal(["Go", "1", "2", "3", "4", "5"], Texts.Where(text => text is "Go" || text.EndsWith('r')).Select(text => text.TrimEnd('r')));
        // One that takes back what was told has all of it read anew, by the same look and the next ones.
        PartOf("a1", 0, "tool", Call("running"));
        for (var i = 1; i <= 2; i++) Text("a1", i, i + new string('s', 900));
        var anew = Look(reader);
        Assert.IsType<SourceReset>(anew[0].Payload);
        // What it took to find that out is counted too.
        Assert.InRange(anew.Sum(live => (live.Payload as BlockChanged)?.Text?.Length ?? 0), 1, 1500);
        Drain(reader, 3000);
        Assert.Equal(["Go", "1s", "2s", "3r", "4r", "5r"], Texts.Where(text => text is "Go" || text.Length > 900).Select(text => text.Length > 900 ? text[..2] : text));
        Assert.DoesNotContain("a result", Texts);
    }

    [Fact]
    public void Read_AnEditThatALookDoesNotReach_IsReadBeforeNewRowsPutItOutOfWhatIsFollowed()
    {
        Create();
        Assistant("a1", 1);
        Text("a1", 0, "One");
        User("u1", 2, "Go");
        var reader = Reader(new() { LookBytes = 20_000, RecordBytes = 15_000 });
        Look(reader);
        Text("a1", 0, new string('a', 11_000));
        User("u1", 2, new string('u', 10_000));
        for (var i = 0; i < OpenCodeLiveReader.Window + 20; i++) Message("n" + i, "synthetic", 3 + i, new { text = "n" });
        Look(reader);
        Assert.Equal(["Go"], Texts.Where(text => text.Length < 1000));
        Drain(reader, 20_000);
        Assert.Contains(new string('u', 10_000), Texts);
        Assert.Equal(OpenCodeLiveReader.Window + 20, Texts.Count(text => text == "n"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(OpenCodeLiveReader.Window + 20)]
    public async Task Finish_ComparesAllThatIsFollowed_InAsManyLooksAsItTakes_BeforeNewRowsPutItOut(int more)
    {
        Create();
        for (var i = 0; i < 12; i++) User("u" + i, 1 + i, "Request " + new string('r', 1800));
        // Two of them, and then as many new rows as put all of them out.
        await using var reader = Reader(new() { LookBytes = 5300, RecordBytes = 2000, VerifyBytes = 1 });
        for (var i = 0; i < 6; i++) Look(reader);
        Assert.Equal(12, Texts.Count());
        Sql("UPDATE session_message SET data=replace(data,'Request','Changed')");
        for (var i = 0; i < more; i++) Message("n" + i, "synthetic", 100 + i, new { text = "n" });
        reader.Finish();
        await foreach (var live in reader.ReadAsync(CancellationToken.None)) { _shown.Apply(live); Assert.InRange(reader.Taken, 0, 5300); }
        Assert.Equal(12, Texts.Count(text => text.StartsWith("Changed", StringComparison.Ordinal)));
        Assert.Equal(more, Texts.Count(text => text == "n"));
    }

    [Fact]
    public void Read_AMessagesOwnBlocksAreBoundedAsPartsAre()
    {
        Create(parts: false);
        void Say(string id, long seq, int blocks) => Message(id, "assistant", seq, new { content = Enumerable.Range(0, blocks).Select(i => new { type = "text", text = id + "." + i }) });
        User("u1", 1, "Go");
        Say("a1", 2, 20);
        Say("a2", 3, 20);
        var reader = Reader(new() { MostParts = 50 });
        Look(reader);
        Assert.Equal(41, Texts.Count());
        Assert.False(reader.StartsLate);
        // More than are followed at once: the reading begins anew with the newest that are not.
        Say("a3", 4, 20);
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(40, Texts.Count());
        Assert.Equal(("a2.0", "a3.19"), (Texts.First(), Texts.Last()));
        Assert.True(reader.StartsLate);
        Assert.Empty(Look(reader));
        // One that alone has more is passed over, and what comes after it is read.
        Say("a4", 5, 51);
        User("u2", 6, "On");
        Look(reader);
        Assert.DoesNotContain(Texts, text => text.StartsWith("a4.", StringComparison.Ordinal));
        Assert.Contains(_shown.Snapshot().Blocks, block => block.Kind == BlockKind.Notice && block.Text.Contains("not shown", StringComparison.Ordinal));
        Assert.Equal("On", Texts.Last());
        Assert.Null(_shown.Snapshot().Unavailable);
        Assert.Empty(Look(reader));
        // The same for a reading that begins with it, and one written again with fewer is shown.
        Sql("DELETE FROM session_message WHERE id IN('a1','a2')");
        var (again, shown) = (Reader(new() { MostParts = 50 }), new LiveReducer(Stamp));
        foreach (var live in again.Poll()) shown.Apply(live);
        Assert.False(again.StartsLate);
        Assert.Equal((20, 1), (shown.Snapshot().Blocks.Count(block => block.Kind == BlockKind.AssistantText), shown.Snapshot().Blocks.Count(block => block.Kind == BlockKind.Notice)));
        Say("a4", 5, 2);
        var fewer = again.Poll();
        Assert.IsType<SourceReset>(fewer[0].Payload);
        foreach (var live in fewer) shown.Apply(live);
        Assert.Equal(2, shown.Snapshot().Blocks.Count(block => block.Text.StartsWith("a4.", StringComparison.Ordinal)));
    }

    [Fact]
    public void Read_PartsAndMessagesOwnBlocksAreBoundedTogether_AndTheNewestMessagesAreKept()
    {
        Create();
        void Say(string id, long seq, int blocks) => Message(id, "assistant", seq, new { content = Enumerable.Range(0, blocks).Select(i => new { type = "text", text = id + "." + i }) });
        var options = new OpenCodeLiveOptions { MostParts = 2, FailuresTold = 1 };
        Say("a1", 1, 2);
        var follows = Reader(options);
        Look(follows);
        Assert.Equal(["a1.0", "a1.1"], Texts);
        // A newer one with a part of its own: one that follows, and one that begins, keep that.
        Say("a2", 2, 0);
        Text("a2", 0, "a2/0");
        Assert.IsType<SourceReset>(Look(follows)[0].Payload);
        Assert.Equal(["a2/0"], Texts);
        Begins(late: true, "a2/0");
        // The other way around. Blocks beside parts are not told, and take no room.
        Say("a2", 2, 2);
        Text("a2", 1, "a2/1");
        Begins(late: true, "a2/0", "a2/1");
        Say("a3", 3, 1);
        Begins(late: true, "a3.0");
        // Before one that alone has more parts than are followed.
        Text("a2", 2, "a2/2");
        Sql("DELETE FROM session_message WHERE id='a3'");
        Message("n1", "synthetic", 3, new { text = "A note" });
        User("u1", 4, "Go");
        Begins(late: true, "Go");
        Sql("DELETE FROM session_part WHERE ordinal=2");
        Sql("DELETE FROM session_message WHERE id='a1'");
        Begins(late: false, "a2/0", "a2/1", "A note", "Go");

        void Begins(bool late, params string[] texts)
        {
            var (reader, shown) = (Reader(options), new LiveReducer(Stamp));
            foreach (var live in reader.Poll()) shown.Apply(live);
            Assert.Null(shown.Snapshot().Unavailable);
            Assert.Equal(texts, shown.Snapshot().Blocks.Select(block => block.Text));
            Assert.Equal(late, reader.StartsLate);
            Assert.Empty(reader.Poll());
        }
    }

    // ---- what was told is made what the session holds ----

    [Fact]
    public void Read_ARewriteThatKeepsTheTimeAndTheLength_IsFound()
    {
        Create();
        User("u1", 1, "Go");
        Assistant("a1", 2);
        Text("a1", 0, "One");
        var reader = Reader();
        Look(reader);
        Sql("UPDATE session_part SET data=replace(data,'One','Two')");
        Look(reader);
        Assert.Equal(["Go", "Two"], Texts);
        Sql("UPDATE session_message SET data=replace(data,'Go','No') WHERE id='u1'");
        Look(reader);
        Assert.Equal(["No", "Two"], Texts);
        Assert.Empty(Look(reader));
    }

    [Fact]
    public void Read_WhatIsNotComparedAtOneLook_IsAtALaterOne()
    {
        Create();
        for (var i = 1; i <= 10; i++) User("u" + i, i, "Request " + i);
        var reader = Reader(new() { VerifyBytes = 1 });
        Look(reader);
        Sql("UPDATE session_message SET data=replace(data,'Request 7','Changed 7')");
        for (var i = 0; i < 10; i++) Look(reader);
        Assert.Equal("Changed 7", Texts.ElementAt(6));
    }

    [Fact]
    public void Read_AnotherDatabaseWithTheSameRowsIsAnother()
    {
        Create();
        User("u1", 1, "Go");
        var copy = Database + "-copy";
        File.Copy(Database, copy);
        var reader = Reader();
        Look(reader);
        File.Delete(Database);
        File.Move(copy, Database);
        Assert.Contains("replaced", Assert.IsType<SourceReset>(Look(reader)[0].Payload).Reason);
        Assert.Equal(["Go"], Texts);
        Assert.Empty(Look(reader));
    }

    [Fact]
    public void Read_ContentThatIsShorterOrOfAnotherKindBeginsAnew()
    {
        Create(parts: false);
        User("u1", 1, "Go");
        void Say(params object[] content) => Message("a1", "assistant", 2, new { content });
        Say(new { type = "text", text = "One" }, new { type = "text", text = "Two" });
        var reader = Reader();
        Look(reader);
        Say(new { type = "text", text = "One" });
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["Go", "One"], Texts);
        Say(new { type = "reasoning", text = "One" });
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal([BlockKind.UserText, BlockKind.Thinking], _shown.Snapshot().Blocks.Select(block => block.Kind));
        Say(Call("completed", result: "a result"));
        Look(reader);
        Say(Call("running"));
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal([BlockKind.UserText, BlockKind.ToolCall], _shown.Snapshot().Blocks.Select(block => block.Kind));
    }

    [Fact]
    public void Read_WhatTakesBackWhatWasToldBeginsAnew()
    {
        Create();
        User("u1", 1, "Go");
        Assistant("a1", 2, "stop");
        PartOf("a1", 0, "tool", Call("completed", result: "a result"));
        Idle("i1", 3);
        Message("n1", "synthetic", 4, new { text = "A note" });
        var reader = Reader(new() { RecordBytes = 2000 });
        Look(reader);
        Taken(() => Idle("i1", 3, "interrupted"));
        Assert.Equal(TurnOutcome.Interrupted, _shown.Snapshot().Turns[0].Outcome);
        Taken(() => PartOf("a1", 0, "tool", Call("running")));
        Assert.DoesNotContain("a result", Texts);
        Taken(() => Message("n1", "synthetic", 4, new { text = "" }));
        Assert.DoesNotContain("A note", Texts);
        Taken(() => User("u1", 1, new string('x', 3000)));
        Assert.DoesNotContain("Go", Texts);
        Taken(() => User("u1", 1, "Short again"));
        Assert.DoesNotContain(_shown.Snapshot().Blocks, block => block.Kind == BlockKind.Notice);

        void Taken(Action change)
        {
            change();
            Assert.IsType<SourceReset>(Look(reader)[0].Payload);
            Assert.Empty(Look(reader));
        }
    }

    // ---- the exit ----

    [Fact]
    public async Task Finish_OfASessionThatCannotBeRead_SaysSoAtLast_WithTheUsualSettings()
    {
        File.WriteAllText(Database, new string('x', 8192));
        await using var source = HybridLiveSourceFactory.Open(Target(_home))!;
        source.Finish();
        var events = new List<LiveEvent>();
        await foreach (var live in source.Events.ReadAsync(CancellationToken.None)) events.Add(live);
        Assert.Contains("not a database", Assert.IsType<SourceUnavailable>(Assert.Single(events).Payload).Reason);
    }

    [Fact]
    public async Task Finish_OfASessionWithNoTurnThatCanBeReadAgain_LosesNothingOfIt()
    {
        Create();
        Message("n1", "synthetic", 1, new { text = "A note" });
        await using var reader = Reader(new() { FailuresTold = 1, Interval = TimeSpan.FromMilliseconds(1) });
        Look(reader);
        File.Move(Database, Database + "-away");
        Look(reader);
        File.Move(Database + "-away", Database);
        reader.Finish();
        await foreach (var live in reader.ReadAsync(CancellationToken.None)) _shown.Apply(live);
        Assert.Equal(["A note"], Texts);
        Assert.Null(_shown.Snapshot().Unavailable);
    }
}
