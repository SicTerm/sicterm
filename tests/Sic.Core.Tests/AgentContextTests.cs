using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Limits;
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
    private static string TurnContext(string model) => JsonSerializer.Serialize(new { timestamp = "2026-10-16T14:39:00.127Z", type = "turn_context", payload = new { cwd = @"C:\repo", approval_policy = "on-request", model, summary = "none" } });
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
        Assert.Equal(new ContextReading("ses_one", 2, 400000, 6400, "gpt-5.6-sol-fast", Now) { UsedAt = DateTimeOffset.FromUnixTimeMilliseconds(1760625542263) }, reading);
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
        Assert.Equal(new ContextReading("ses_one", 1, 500000, 6400, "gpt-5.6-sol-fast", Now) { UsedAt = DateTimeOffset.FromUnixTimeMilliseconds(1760625542263) }, OpenCodeContext.Read(agent, "ses_one", Now));
        Assert.Null(OpenCodeContext.Read(agent with { HistoryDirectory = Path.Combine(_root, "nowhere") }, "ses_one", Now));
    }
}
