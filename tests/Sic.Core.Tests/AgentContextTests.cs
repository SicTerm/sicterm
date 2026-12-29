using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Xunit;

namespace Sic.Core.Tests;

public sealed class AgentContextTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-agent-context-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 10, 16, 15, 0, 0, TimeSpan.Zero);
    private const string CodexId = "01a14526-de57-7fa0-9c16-259122354299";

    public AgentContextTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>When the rollout's usage was written, whenever it is read.</summary>
    private static readonly DateTimeOffset Counted = DateTimeOffset.Parse("2026-10-16T14:39:02.263Z", System.Globalization.CultureInfo.InvariantCulture);
    private static string TurnContext(string model, string? effort = null) => JsonSerializer.Serialize(new { timestamp = "2026-10-16T14:39:00.127Z", type = "turn_context", payload = new { cwd = @"C:\repo", approval_policy = "on-request", model, effort, summary = "none" } });
    private static string SessionMeta(string id) => JsonSerializer.Serialize(new { timestamp = "2026-10-16T14:38:59Z", type = "session_meta", payload = new { id, cwd = @"C:\repo" } });
    /// <summary>Tool output of <paramref name="kilobytes"/>, 4 to the line.</summary>
    private static IEnumerable<string> Output(int kilobytes) => Enumerable.Repeat(JsonSerializer.Serialize(new { type = "response_item", payload = new { type = "message", content = new string('x', 4040) } }), kilobytes / 4);
    private static string TokenCount(long total, long? window) => JsonSerializer.Serialize(new
    {
        timestamp = "2026-10-16T14:39:02.263Z", type = "event_msg",
        payload = new { type = "token_count", info = new { total_token_usage = new { total_tokens = total }, last_token_usage = new { input_tokens = total - 14, cached_input_tokens = 13184, output_tokens = 14, reasoning_output_tokens = 0, total_tokens = total }, model_context_window = window }, rate_limits = (object?)null }
    });

    /// <summary>Codex's own rule: remaining = round((window − 12,000 − max(0, total − 12,000)) / (window − 12,000) × 100), used = 100 − remaining.</summary>
    [Theory]
    [InlineData(17007, 475000, 1)]
    [InlineData(120000, 475000, 23)]
    [InlineData(12000, 475000, 0)]
    [InlineData(475000, 475000, 100)]
    [InlineData(600000, 475000, 100)]
    [InlineData(5000, 12000, 100)]
    public void TheShareFollowsCodexsBaselineRule(long total, long window, double expected) => Assert.Equal(expected, CodexContext.UsedPercent(total, window));

    [Fact]
    public void ACodexRolloutGivesTheModelOfItsLastTurnAndTheUsageOfItsLastResponse()
    {
        var path = Path.Combine(_root, "rollout-2026-10-16T09-38-57-" + CodexId + ".jsonl");
        File.WriteAllLines(path, [
            JsonSerializer.Serialize(new { timestamp = "2026-10-16T14:38:59Z", type = "session_meta", payload = new { id = CodexId, cwd = @"C:\repo" } }),
            TurnContext("gpt-6-sol"), TokenCount(17007, 475000),
            TurnContext("gpt-6.1-sol"), JsonSerializer.Serialize(new { type = "event_msg", payload = new { type = "token_count", info = (object?)null, rate_limits = new { } } }), TokenCount(120000, 475000)]);
        var reading = CodexContext.Read(CodexId, path, Now)!;
        Assert.Equal(new ContextReading(CodexId, 23, 475000, 120000, "gpt-6.1-sol", Now) { UsedAt = Counted }, reading);
        Assert.Equal("Context window · 120k of 475k tokens · gpt-6.1-sol", ContextWindow.Describe(reading));
        // No window: the model and the tokens, no share. No usage at all: the model alone.
        File.WriteAllLines(path, [TurnContext("gpt-6.1-sol"), TokenCount(120000, null)]);
        Assert.Equal(new ContextReading(CodexId, null, null, 120000, "gpt-6.1-sol", Now) { UsedAt = Counted }, CodexContext.Read(CodexId, path, Now));
        File.WriteAllLines(path, [TurnContext("gpt-6.1-sol"), "{\"type\":\"event_msg\",\"payload\":{\"type\":\"turn_started\"}}", "{broken"]);
        Assert.Equal(new ContextReading(CodexId, null, null, null, "gpt-6.1-sol", Now), CodexContext.Read(CodexId, path, Now));
        File.WriteAllLines(path, [JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = CodexId } })]);
        Assert.Null(CodexContext.Read(CodexId, path, Now));
        Assert.Null(CodexContext.Read(CodexId, path + ".missing", Now));
    }

    [Fact]
    public void ACodexTurnLongerThanTheTailStillNamesItsModelFromTheHead()
    {
        var path = Path.Combine(_root, "rollout-long.jsonl");
        var filler = JsonSerializer.Serialize(new { type = "response_item", payload = new { type = "message", content = new string('x', 4000) } });
        File.WriteAllLines(path, [TurnContext("gpt-6.1-sol"), .. Enumerable.Repeat(filler, 120), TokenCount(300000, 475000)]);
        Assert.True(new FileInfo(path).Length > 256 * 1024);
        var reading = CodexContext.Read(CodexId, path, Now)!;
        Assert.Equal("gpt-6.1-sol", reading.Model);
        Assert.Equal(CodexContext.UsedPercent(300000, 475000), reading.UsedPercent);
    }

    [Fact]
    public void ACodexTurnNamesItsEffortBesideItsModel()
    {
        var path = Path.Combine(_root, "rollout-effort.jsonl");
        File.WriteAllLines(path, [SessionMeta(CodexId), TurnContext("gpt-6-sol", "low"), TurnContext("gpt-6.3-astra", "high"), TokenCount(120000, 475000)]);
        var reading = CodexContext.Read(CodexId, path, Now)!;
        Assert.Equal(new ContextReading(CodexId, 23, 475000, 120000, "gpt-6.3-astra", Now, Effort: "high") { UsedAt = Counted }, reading);
        Assert.Equal("Context window · 120k of 475k tokens · gpt-6.3-astra (High)", ContextWindow.Describe(reading));
        // The last turn's, though it names none.
        File.WriteAllLines(path, [TurnContext("gpt-6-sol", "low"), TurnContext("gpt-6-sol")]);
        Assert.Null(CodexContext.Read(CodexId, path, Now)!.Effort);
    }

    /// <summary>The first turn context comes after Codex's instructions, well past the first 64 KB; a turn of many tool calls puts the last one far from the end.</summary>
    [Fact]
    public void ACodexTurnLongerThanTheTailKeepsItsOwnModelAndEffort_AndOneLongerStillTheFirst()
    {
        var path = Path.Combine(_root, "rollout-longer.jsonl");
        File.WriteAllLines(path, [SessionMeta(CodexId), .. Output(100), TurnContext("gpt-6-sol", "low"), TurnContext("gpt-6.3-astra", "xhigh"), .. Output(600), TokenCount(300000, 475000)]);
        var reading = CodexContext.Read(CodexId, path, Now)!;
        Assert.Equal(("gpt-6.3-astra", "xhigh", 300000L), (reading.Model, reading.Effort, reading.UsedTokens));
        File.WriteAllLines(path, [SessionMeta(CodexId), .. Output(100), TurnContext("gpt-6-sol", "low"), .. Output(CodexContext.LongTailBytes / 1024 + 8), TokenCount(300000, 475000)]);
        reading = CodexContext.Read(CodexId, path, Now)!;
        Assert.Equal(("gpt-6-sol", "low", 300000L), (reading.Model, reading.Effort, reading.UsedTokens));
    }

    /// <summary>A Codex pane just linked, a second opinion's too: the catalog has nothing of its session until the next look at the history.</summary>
    [Fact]
    public void ANewCodexSessionIsReadFromTheNewestLogs_ByTheIdInThem()
    {
        const string other = "01a14526-de57-7fa0-9c16-259122354300";
        var home = Path.Combine(_root, "codex");
        string Log(DateTime day, string id) => Path.Combine(Directory.CreateDirectory(UsageLimits.CodexDayFolder(home, day)).FullName, "rollout-2026-10-16T09-38-57-" + id + ".jsonl");
        ContextReading? Read(params string[] sources) => CodexContext.ReadSession(CodexId, home, sources, Now);
        Assert.Null(Read());
        // Its first record alone, before the first turn, says nothing yet.
        var log = Log(DateTime.Now, CodexId);
        File.WriteAllLines(log, [SessionMeta(CodexId)]);
        File.WriteAllLines(Log(DateTime.Now, other), [SessionMeta(other), TurnContext("gpt-other", "low"), TokenCount(1000, 475000)]);
        Assert.Null(Read());
        File.WriteAllLines(log, [SessionMeta(CodexId), TurnContext("gpt-6.3-astra", "high")]);
        Assert.Equal(new ContextReading(CodexId, null, null, null, "gpt-6.3-astra", Now, Effort: "high"), Read());
        File.WriteAllLines(log, [SessionMeta(CodexId), TurnContext("gpt-6.3-astra", "high"), TokenCount(120000, 475000)]);
        Assert.Equal(23, Read()!.UsedPercent);
        // A source that is gone, or is another session's, is passed over; the session's own comes before the newest.
        Assert.Equal("gpt-6.3-astra", Read(Path.Combine(home, "gone.jsonl"), Log(DateTime.Now, other))!.Model);
        var kept = Path.Combine(_root, "kept.jsonl");
        File.WriteAllLines(kept, [SessionMeta(CodexId), TurnContext("gpt-kept")]);
        Assert.Equal("gpt-kept", Read(kept)!.Model);
        // A log named for the session that is another's is not its own.
        File.WriteAllLines(log, [SessionMeta(other), TurnContext("gpt-other")]);
        Assert.Null(Read());
    }

    /// <summary>A home copied from another holds the same session, which goes on in each by itself: a pane shows its own home's, never the other's.</summary>
    [Fact]
    public void ACodexPaneShowsNoOtherHomesSession()
    {
        string Home(string name) => Path.Combine(_root, name);
        string Log(string home, string id, string model)
        {
            var path = Path.Combine(Directory.CreateDirectory(UsageLimits.CodexDayFolder(home, DateTime.Now)).FullName, "rollout-2026-10-16T09-38-57-" + CodexId + ".jsonl");
            File.WriteAllLines(path, [SessionMeta(id), TurnContext(model, "high")]);
            return path;
        }
        Conversation Found(string home, string path) => new("codex", CodexId, "One", null, Now, Now, path, home, "");
        var agent = new AgentDefinition("codex", "Codex", "codex", [], Home("own"));
        string? Shown(Conversation? found) => CodexContext.ReadPane(agent, CodexId, found, Now)?.Model;

        var other = Log(Home("other"), CodexId, "gpt-other");
        Assert.Null(Shown(Found(Home("other"), other)));
        var own = Log(Home("own"), CodexId, "gpt-own");
        Assert.Equal("gpt-own", Shown(Found(Home("other"), other)));
        Assert.Equal("gpt-own", Shown(null));
        // The same home however its path is written, and an old log only the catalog knows of.
        File.Move(own, own = Path.Combine(Home("own"), "old.jsonl"));
        Assert.Null(Shown(null));
        Assert.Equal("gpt-own", Shown(Found(Home("own").ToUpperInvariant() + Path.DirectorySeparatorChar, own)));
        // The home's own log, but of another session by the id in it.
        File.WriteAllLines(own, [SessionMeta("01a14526-de57-7fa0-9c16-259122354300"), TurnContext("gpt-own")]);
        Assert.Null(Shown(Found(Home("own"), own)));
    }

    /// <summary>A slow read never puts back what a later one, a status line's word or the setting turned off has replaced.</summary>
    [Fact]
    public void AReadThatIsLateIsNotShown()
    {
        var order = new ReadingOrder();
        var (first, second) = (order.Begin(), order.Begin());
        Assert.True(order.Take(second));
        Assert.True(order.IsLate(first));
        Assert.False(order.Take(first));
        // In the order they began, each is shown: reads that never stop coming do not keep the header from its news.
        var (third, fourth) = (order.Begin(), order.Begin());
        Assert.True(order.Take(third));
        Assert.True(order.Take(fourth));
        var under = order.Begin();
        order.Supersede();
        Assert.False(order.Take(under));
        Assert.True(order.Take(order.Begin()));
    }

    [Fact]
    public void AnAntigravityTranscriptsSlugKeepsItsEffort_WhichTheLabelSaysOnce()
    {
        var path = Path.Combine(_root, "transcript.jsonl");
        ContextReading Read(string? model)
        {
            File.WriteAllLines(path, [JsonSerializer.Serialize(new { type = "PLANNER_RESPONSE", created_at = "2026-10-16T14:39:02Z", model, input_tokens = 2302, cache_read_tokens = 8762 })]);
            return AgyContext.Read(CodexId, path, Now)!;
        }
        var reading = Read("gemini-4-hydrogen-low");
        Assert.Equal(("gemini-4-hydrogen-low", "low", 11064L), (reading.Model, reading.Effort, reading.UsedTokens));
        Assert.Equal("gemini-4-hydrogen (Low)", ContextWindow.Label(reading));
        Assert.Equal("claude-opus-5-5 (Max)", ContextWindow.Label(Read("claude-opus-5-5-max")));
        Assert.Equal("gemini-4-neon", ContextWindow.Label(Read("gemini-4-neon")));
        Assert.Equal((null, null), (Read(null).Model, Read(null).Effort));
    }

    // ---- Grok ----

    private static readonly GrokFixtureTurn High = new("One", "Done.", Model: "grok-4.7", Effort: "high");

    private T WithOwnCopies<T>(Func<T> read)
    {
        var before = GrokHistoryReader.CopyFolderOverride;
        GrokHistoryReader.CopyFolderOverride = Path.Combine(_root, "copies");
        try { return read(); }
        finally { GrokHistoryReader.CopyFolderOverride = before; }
    }

    private ContextReading? Grok(string session) => WithOwnCopies(() => GrokContext.Read(session, _root, Now));

    [Fact]
    public void AGrokSessionGivesTheModelAndEffortOfItsLastEndedTurn_AndItsWindow()
    {
        var session = CanonicalGuid.New();
        using var fixture = GrokSessionFixture.Create(_root, session, [High], context: (64_000, 256_000));
        var reading = Grok(session)!;
        Assert.Equal(new ContextReading(session, 25, 256_000, 64_000, "grok-4.7", Now, Effort: "high"), reading);
        Assert.Equal("Context window · 64k of 256k tokens · grok-4.7 (High)", ContextWindow.Describe(reading));
        // Another model and effort for the next turn; while a third runs Grok has written neither for it, and the last ended one's stand.
        fixture.Publish([High, High with { Model = "grok-5", Effort = "low" }, new("Three", null, State: 1)], context: (128_000, 256_000));
        Assert.Equal((50d, "grok-5 (Low)"), (Grok(session)!.UsedPercent!.Value, ContextWindow.Label(Grok(session)!)));
    }

    [Fact]
    public void AGrokSessionThatSaysNoEffortOrWindow_HasNone()
    {
        var session = CanonicalGuid.New();
        using var fixture = GrokSessionFixture.Create(_root, session, [new("One", "Done.")]);
        Assert.Equal(new ContextReading(session, null, null, null, "grok-fixture", Now), Grok(session));
        Assert.Equal("Model · grok-fixture · context usage not reported", ContextWindow.Describe(Grok(session)!));
        // Before the first turn's end there is nothing, and nothing is made up of an empty count.
        fixture.Publish([new("One", null, State: 1)], context: (0, 0));
        Assert.Null(Grok(session));
        Assert.Null(Grok(CanonicalGuid.New()));
        Assert.Null(Grok("not-an-id"));
    }

    [Fact]
    public void WhileGrokWrites_WhatWasVerifiedLastStands_AndNothingIsLeftInItsFolder()
    {
        var session = CanonicalGuid.New();
        using var fixture = GrokSessionFixture.Create(_root, session, [High], context: (64_000, 256_000));
        var files = Directory.GetFiles(fixture.Folder).Order().ToArray();
        var reading = Grok(session);
        Assert.NotNull(reading);
        Assert.Equal(files, Directory.GetFiles(fixture.Folder).Order());
        // meta.json names a root the database does not have yet.
        fixture.WriteMeta(meta => meta["latestRootBlobIdHex"] = new string('a', 64));
        Assert.Equal(reading, Grok(session));
        // Never read before, it gives nothing; and one that is gone is not remembered.
        GrokHistoryReader.ForgetUnder(_root);
        Assert.Null(Grok(session));
        fixture.WriteMeta();
        Assert.Equal(reading, Grok(session));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(fixture.Folder, recursive: true);
        Assert.Null(Grok(session));
    }

    [Fact]
    public void AnOpenCodeSessionGivesItsModelAndTheUsageAfterItsLastCompaction()
    {
        var home = Path.Combine(_root, "opencode");
        Directory.CreateDirectory(home);
        var path = Path.Combine(home, "opencode.db");
        var catalog = JsonSerializer.Serialize(new { openai = new { id = "openai", models = new Dictionary<string, object> { ["gpt-5.6-sol-fast"] = new { limit = new { context = 400000, output = 128000 } } } } });
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE session_v2(id TEXT PRIMARY KEY, parent_id TEXT, directory TEXT, title TEXT, model TEXT, time_created INTEGER, time_updated INTEGER);
                CREATE TABLE session_message(id TEXT PRIMARY KEY, session_id TEXT, type TEXT, seq INTEGER, time_created INTEGER, time_updated INTEGER, data TEXT);
                CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT, time_created INTEGER, time_updated INTEGER);
                INSERT INTO session_v2 VALUES('ses_one', NULL, 'C:/repo', 'A session', '{"id":"gpt-5.6-sol-fast","providerID":"openai","variant":"high"}', 1, 2);
                INSERT INTO session_message VALUES('m1','ses_one','user',1,1,1,'{"content":[]}');
                INSERT INTO session_message VALUES('m2','ses_one','assistant',2,1,1,'{"model":{"id":"gpt-5.6-sol-fast","providerID":"openai"},"tokens":{"input":300000,"output":100,"reasoning":0,"cache":{"read":50000,"write":0}}}');
                INSERT INTO session_message VALUES('m3','ses_one','compaction',3,1,1,'{"status":"completed","tokens":{"input":1,"output":1,"reasoning":0,"cache":{"read":0,"write":0}}}');
                INSERT INTO session_message VALUES('m4','ses_one','assistant',4,1760625542263,1760629999999,'{"model":{"id":"gpt-5.6-sol-fast","providerID":"openai"},"tokens":{"input":6076,"output":15,"reasoning":9,"cache":{"read":100,"write":200}}}');
                INSERT INTO session_message VALUES('m5','ses_one','assistant',5,1,1,'{"model":{"id":"gpt-5.6-sol-fast","providerID":"openai"},"content":[]}');
                INSERT INTO session_v2 VALUES('ses_fresh', NULL, 'C:/repo', 'Nothing sent', '{"id":"gpt-5.6-sol-fast","providerID":"openai"}', 1, 2);
                INSERT INTO kv VALUES('models-dev:catalog', $catalog, 1, 7);
                """;
            command.Parameters.AddWithValue("$catalog", JsonSerializer.Serialize(new { updatedAt = 7, body = catalog }));
            command.ExecuteNonQuery();
        }
        var agent = new AgentDefinition("opencode", "OpenCode", "opencode", [], home);
        var reading = OpenCodeContext.Read(agent, "ses_one", Now)!;
        // The last assistant message with tokens after the completed compaction: 6076 + 15 + 9 + 100 + 200 = 6400 of 400,000.
        Assert.Equal(new ContextReading("ses_one", 2, 400000, 6400, "gpt-5.6-sol-fast", Now, Effort: "high") { UsedAt = DateTimeOffset.FromUnixTimeMilliseconds(1760625542263) }, reading);
        Assert.Equal(new ContextReading("ses_fresh", null, 400000, null, "gpt-5.6-sol-fast", Now), OpenCodeContext.Read(agent, "ses_fresh", Now));
        Assert.Null(OpenCodeContext.Read(agent, "ses_missing", Now));
        // A provider plugin's own window for the model stands over the catalog's.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO kv VALUES('plugin:6f70656e636f6465:models:acct', '[{\"slug\":\"gpt-5.6-sol-fast\",\"context_window\":500000}]', 1, 8);";
            command.ExecuteNonQuery();
        }
        Assert.Equal(new ContextReading("ses_one", 1, 500000, 6400, "gpt-5.6-sol-fast", Now, Effort: "high") { UsedAt = DateTimeOffset.FromUnixTimeMilliseconds(1760625542263) }, OpenCodeContext.Read(agent, "ses_one", Now));
        Assert.Null(OpenCodeContext.Read(agent with { HistoryDirectory = Path.Combine(_root, "nowhere") }, "ses_one", Now));
        // The message's own variant stands over the session's, "default" too, which is no level; the session's is not another model's.
        string? Label(string message, string session = """{"id":"gpt-5.6-sol-fast","providerID":"openai","variant":"high"}""")
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE session_v2 SET model=$session WHERE id='ses_one'; UPDATE session_message SET data=json_set(data,'$.model',json($model)) WHERE id='m4'";
            command.Parameters.AddWithValue("$session", session);
            command.Parameters.AddWithValue("$model", message);
            command.ExecuteNonQuery();
            return ContextWindow.Label(OpenCodeContext.Read(agent, "ses_one", Now)!);
        }
        Assert.Equal("gpt-5.6-sol-fast (Extra high)", Label("""{"id":"gpt-5.6-sol-fast","providerID":"openai","variant":"xhigh"}"""));
        Assert.Equal("gpt-5.6-sol-fast", Label("""{"id":"gpt-5.6-sol-fast","providerID":"openai","variant":"default"}"""));
        Assert.Equal("gpt-6.1-sol", Label("""{"id":"gpt-6.1-sol","providerID":"openai"}"""));
        // Another provider's model of the same name is another model; one that names no provider is the session's.
        Assert.Equal("gpt-5.6-sol-fast", Label("""{"id":"gpt-5.6-sol-fast","providerID":"openrouter"}"""));
        Assert.Equal("gpt-5.6-sol-fast (Low)", Label("""{"id":"gpt-5.6-sol-fast","providerID":"openrouter","variant":"low"}"""));
        Assert.Equal("gpt-5.6-sol-fast (High)", Label("""{"id":"gpt-5.6-sol-fast","providerID":"openai"}"""));
        Assert.Equal("gpt-5.6-sol-fast (High)", Label("""{"id":"gpt-5.6-sol-fast"}"""));
    }
}
