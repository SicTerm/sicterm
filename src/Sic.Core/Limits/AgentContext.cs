using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Sessions;

namespace Sic.Core.Limits;

/// <summary>
/// A Codex session's model, effort and context window, from its rollout log (docs/decisions/context-window.md). The last
/// <c>turn_context</c> record names the model (a slug, as Codex's own interface maps it to a display name only in memory) and the effort, and
/// the last <c>event_msg</c> of type <c>token_count</c> with an <c>info</c> carries the last response's usage and the usable
/// window, already 95 % of the model's; Codex's own percentage takes 12,000 tokens off both for the prompt, the tools and the
/// room a compaction needs, which is what <see cref="UsedPercent"/> does. Read from the tail of the log, where both records
/// are: the usage follows every response, the turn context opens every turn. A turn longer than the tail is looked for in a longer
/// one (<see cref="LongTailBytes"/>), and one longer than that falls back to the first turn context at the head of the log.
/// </summary>
public static class CodexContext
{
    /// <summary>Codex's BASELINE_TOKENS: what it takes off the window and the usage before working out the share remaining.</summary>
    public const long BaselineTokens = 12_000;
    private const int TailBytes = 256 * 1024;
    /// <summary>The tail read when the turn began before the last <see cref="TailBytes"/>, as a turn of many tool calls does.</summary>
    internal const int LongTailBytes = 4 * 1024 * 1024;
    private const int HeadBytes = 64 * 1024;
    /// <summary>The most that is read for the first record, and for the first turn context, which comes after it and the instructions: some 90 KB in (December 28, 2026).</summary>
    private const int FirstRecordBytes = 1024 * 1024;
    /// <summary>How many of the newest logs are looked through for a session whose log the catalog does not know yet.</summary>
    private const int MostRecent = 100;

    /// <summary>The share used as Codex shows it: 100 less the share remaining of the window past the baseline; 100 for a window within the baseline.</summary>
    public static double UsedPercent(long totalTokens, long contextWindow)
    {
        if (contextWindow <= BaselineTokens) return 100;
        var effective = contextWindow - BaselineTokens;
        var used = Math.Max(0, totalTokens - BaselineTokens);
        var remaining = Math.Max(0, effective - used);
        return 100 - Math.Clamp(Math.Round(100.0 * remaining / effective), 0, 100);
    }

    /// <summary>
    /// The reading of a pane's session on this PC, of <paramref name="agent"/>'s home alone: a session the catalog has from another home (one copied from
    /// this) has its log there, where it goes its own way.
    /// </summary>
    /// <param name="found">What the catalog has under the session's id; null for a new session.</param>
    public static ContextReading? ReadPane(Agents.AgentDefinition agent, string sessionId, Conversation? found, DateTimeOffset readAt) =>
        ReadSession(sessionId, agent.HistoryDirectory, found is not null && Agents.LocalAgents.ShareHome(agent, agent with { HistoryDirectory = found.HistoryDirectory }) ? [found.SourcePath] : [], readAt);

    /// <summary>
    /// The session's reading, here and in a distribution alike: from the log the catalog names, else from one of the newest named for it, since a new
    /// session's is not in the catalog before the next look at the history. Either is the session's by the id in it, not by its name.
    /// </summary>
    /// <param name="sources">Where the catalog says the session's log is; none for a new session.</param>
    /// <param name="mostADay">How many logs of one day are listed at the most.</param>
    public static ContextReading? ReadSession(string sessionId, string codexHome, IEnumerable<string> sources, DateTimeOffset readAt, int mostADay = int.MaxValue, CancellationToken cancellationToken = default) =>
        sources.Select(path => ReadOwn(sessionId, path, readAt)).FirstOrDefault(reading => reading is not null)
            ?? UsageLimits.RecentCodexRollouts(codexHome, DateTime.Now, MostRecent, mostADay, cancellationToken).Where(path => path.EndsWith("-" + sessionId + ".jsonl", StringComparison.OrdinalIgnoreCase))
                .Select(path => ReadOwn(sessionId, path, readAt)).FirstOrDefault(reading => reading is not null);

    /// <summary>The session's reading from its rollout at <paramref name="path"/>, or null when the log names no model and holds no usage.</summary>
    public static ContextReading? Read(string sessionId, string path, DateTimeOffset readAt) => AgentFiles.Read(path, log => Read(sessionId, log, readAt));

    /// <summary><see cref="Read(string, string, DateTimeOffset)"/>, of a log that is the session's by its own first record, from the one file opened: whatever takes its place on disk meanwhile is not read for it.</summary>
    internal static ContextReading? ReadOwn(string sessionId, string path, DateTimeOffset readAt) =>
        AgentFiles.Read(path, log => string.Equals(SessionOf(log), sessionId, StringComparison.OrdinalIgnoreCase) ? Read(sessionId, log, readAt) : null);

    /// <summary>The session a log says it is of in its first record, which holds Codex's instructions too; null for a file that is not one.</summary>
    private static string? SessionOf(Stream log)
    {
        var start = AgentFiles.Start(log, HeadBytes);
        var end = Array.IndexOf(start, (byte)'\n');
        if (end < 0 && start.Length == HeadBytes) end = Array.IndexOf(start = AgentFiles.Start(log, FirstRecordBytes), (byte)'\n');
        try
        {
            using var document = JsonDocument.Parse(start.AsMemory(0, end < 0 ? start.Length : end));
            var root = document.RootElement;
            return Text(root, "type") == "session_meta" && root.TryGetProperty("payload", out var payload) ? Text(payload, "id") ?? Text(payload, "session_id") : null;
        }
        catch (JsonException) { return null; }
    }

    private static ContextReading? Read(string sessionId, Stream log, DateTimeOffset readAt)
    {
        (string Model, string? Effort)? turn = null;
        long? total = null, window = null;
        DateTimeOffset? usedAt = null;
        var usageFound = false;
        var cut = true;
        // A long turn can push its turn context out of the tail; the longer one is read only then.
        foreach (var most in new[] { TailBytes, LongTailBytes })
        {
            if (turn is not null || !cut) break;
            (var tail, cut) = AgentFiles.Tail(log, most);
            foreach (var line in tail.Split('\n').Reverse())
            {
                if (!usageFound && line.Contains("\"token_count\"", StringComparison.Ordinal) && Usage(line) is { } usage) { (total, window, usedAt) = usage; usageFound = true; }
                if (turn is null && line.Contains("\"turn_context\"", StringComparison.Ordinal)) turn = Turn(line);
                if (usageFound && turn is not null) break;
            }
        }
        // The first one in the log is at its head.
        if (turn is null && cut) turn = HeadTurn(log);
        if (turn is null && !usageFound) return null;
        var percent = total is { } tokens && window is { } size ? UsedPercent(tokens, size) : (double?)null;
        return new ContextReading(sessionId, percent, window, total, turn?.Model, readAt, Effort: turn?.Effort) { UsedAt = usedAt };
    }

    /// <summary>The model and effort of the first turn context in the log's first <see cref="FirstRecordBytes"/>, or null.</summary>
    private static (string Model, string? Effort)? HeadTurn(Stream log)
    {
        foreach (var line in Encoding.UTF8.GetString(AgentFiles.Start(log, FirstRecordBytes)).Split('\n'))
            if (line.Contains("\"turn_context\"", StringComparison.Ordinal) && Turn(line) is { } first) return first;
        return null;
    }

    /// <summary>The last response's total tokens, the usable window and when that was written, from a token_count record with an info, or null for any other line.</summary>
    private static (long Total, long? Window, DateTimeOffset? At)? Usage(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object
                || Text(payload, "type") != "token_count" || !payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object
                || !info.TryGetProperty("last_token_usage", out var last) || last.ValueKind != JsonValueKind.Object || Integer(last, "total_tokens") is not { } total)
                return null;
            return (total, Integer(info, "model_context_window"), Time(Text(root, "timestamp")));
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The model a turn context names, and its effort when it has one; null for any other line.</summary>
    private static (string Model, string? Effort)? Turn(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "type") != "turn_context" || !root.TryGetProperty("payload", out var payload)) return null;
            return Text(payload, "model") is { Length: > 0 } model ? (model, ContextWindow.EffortLevel(Text(payload, "effort"))) : null;
        }
        catch (JsonException) { return null; }
    }

    internal static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A record's time; null for none, or for one that is not a time.</summary>
    internal static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null;

    internal static long? Integer(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.TryGetInt64(out var whole) ? whole : value.TryGetDouble(out var real) ? (long)real : null : null;
}

/// <summary>
/// An OpenCode session's model, effort (its <c>variant</c>) and context window, from opencode.db: the session row's model, and what OpenCode's own
/// interface shows as context usage, the tokens of the last assistant message that carries any after the last completed
/// compaction (input, output, reasoning, cache read and cache write together) over the model's context limit. The limit is the
/// models.dev catalog's, which OpenCode keeps in the same database's kv table, with a provider plugin's own figure for its
/// models (the ChatGPT plugin lists its models with their windows there too) standing over it. A message whose tokens hold no
/// count gives no usage: a sum of nothing is not a zero that was reported. Read-only; the account and credential tables are
/// never touched.
/// </summary>
public static class OpenCodeContext
{
    private const string CatalogKey = "models-dev:catalog";
    /// <summary>The catalog is a 5 MB JSON document; each model's limit is kept once per catalog version.</summary>
    private static readonly ConcurrentDictionary<string, (long Stamp, long? Context)> Limits = new(StringComparer.Ordinal);

    /// <param name="mostPluginLists">How many plugin lists to look through at the most. With more than that, and the model in none of those, its window is not known: one not looked at may name it.</param>
    public static ContextReading? Read(AgentDefinition agent, string sessionId, DateTimeOffset readAt, int mostPluginLists = int.MaxValue, CancellationToken cancellationToken = default)
    {
        if (agent.Host is not null) return null;
        var path = Path.Combine(agent.HistoryDirectory, OpenCodeHistoryReader.DatabaseName);
        // What a read that did not hold found is not kept: it may be of a file half written.
        (string Key, long Stamp, long? Context)? found = null;
        var reading = OpenCodeHistoryReader.ReadInBackground(path, connection => Read(connection, path, sessionId, readAt, mostPluginLists, out found, cancellationToken), cancellationToken);
        if (found is { } limit) Limits[limit.Key] = (limit.Stamp, limit.Context);
        return reading;
    }

    private static ContextReading? Read(Microsoft.Data.Sqlite.SqliteConnection connection, string path, string sessionId, DateTimeOffset readAt, int mostPluginLists,
        out (string Key, long Stamp, long? Context)? found, CancellationToken cancellationToken)
    {
        found = null;
        if (!OpenCodeHistoryReader.AreTables(connection, ["session_v2"], "session_message", "kv")) return null;
        var sessionColumns = SqliteHistory.Columns(connection, "session_v2");
        if (!sessionColumns.Contains("id") || !sessionColumns.Contains("model")) return null;
        string? modelId = null, providerId = null, variant = null;
        using (var session = connection.CreateCommand())
        {
            session.CommandText = "SELECT model FROM session_v2 WHERE id=$id LIMIT 1";
            session.Parameters.AddWithValue("$id", sessionId);
            if (session.ExecuteScalar() is string model)
            {
                try
                {
                    using var document = JsonDocument.Parse(model);
                    modelId = CodexContext.Text(document.RootElement, "id") ?? CodexContext.Text(document.RootElement, "modelID");
                    providerId = CodexContext.Text(document.RootElement, "providerID");
                    variant = CodexContext.Text(document.RootElement, "variant");
                }
                catch (JsonException) { }
            }
        }
        long? tokens = null;
        DateTimeOffset? usedAt = null;
        var messageColumns = SqliteHistory.Columns(connection, "session_message");
        if (new[] { "session_id", "type", "seq", "data" }.All(messageColumns.Contains))
        {
            using var last = connection.CreateCommand();
            // When the message began: its row's last change may be of old tool output taken out of it, long after its tokens were counted.
            last.CommandText = "SELECT data," + (messageColumns.Contains("time_created") ? "time_created" : "NULL") + """
                 FROM session_message WHERE session_id=$id AND type='assistant' AND CASE WHEN json_valid(data) THEN json_extract(data,'$.tokens') END IS NOT NULL
                  AND seq > COALESCE((SELECT MAX(seq) FROM session_message WHERE session_id=$id AND type='compaction' AND CASE WHEN json_valid(data) THEN json_extract(data,'$.status') END='completed'), -1)
                ORDER BY seq DESC LIMIT 1
                """;
            last.Parameters.AddWithValue("$id", sessionId);
            string? data = null;
            using (var row = last.ExecuteReader())
                if (row.Read())
                {
                    data = row.GetValue(0) as string;
                    if (row.GetValue(1) is long began and > 0 and < 253_402_300_800_000) usedAt = DateTimeOffset.FromUnixTimeMilliseconds(began);
                }
            if (data is not null)
            {
                try
                {
                    using var document = JsonDocument.Parse(data);
                    var root = document.RootElement;
                    if (root.TryGetProperty("tokens", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        var cache = usage.TryGetProperty("cache", out var cached) && cached.ValueKind == JsonValueKind.Object ? cached : default;
                        var counts = new[] { CodexContext.Integer(usage, "input"), CodexContext.Integer(usage, "output"), CodexContext.Integer(usage, "reasoning"),
                            CodexContext.Integer(cache, "read"), CodexContext.Integer(cache, "write") }.Where(count => count >= 0).ToList();
                        if (counts.Count > 0) tokens = counts.Aggregate((long?)0, (sum, count) => sum + count);
                    }
                    // The message's own model stands over the session's, which a switch after it would have changed.
                    if (root.TryGetProperty("model", out var messageModel) && messageModel.ValueKind == JsonValueKind.Object)
                    {
                        var messageId = CodexContext.Text(messageModel, "id") ?? CodexContext.Text(messageModel, "modelID") ?? modelId;
                        var messageProvider = CodexContext.Text(messageModel, "providerID") ?? providerId;
                        // So does its variant, "default" included. Without one the session's holds, but not for another model, or another provider's of the same name.
                        variant = CodexContext.Text(messageModel, "variant") ?? (messageId == modelId && messageProvider == providerId ? variant : null);
                        (modelId, providerId) = (messageId, messageProvider);
                    }
                }
                catch (JsonException) { }
            }
        }
        if (modelId is null && tokens is null) return null;
        var window = modelId is null ? null : ContextLimit(connection, path, providerId, modelId, mostPluginLists, out found, cancellationToken);
        var percent = tokens is { } used && window is > 0 ? Math.Clamp(Math.Round(100.0 * used / window.Value), 0, 100) : (double?)null;
        return new ContextReading(sessionId, percent, window, tokens, modelId, readAt, Effort: modelId is null ? null : ContextWindow.EffortLevel(variant)) { UsedAt = tokens is null ? null : usedAt };
    }

    /// <summary>The model's context limit from the kv table: a provider plugin's list first, then the models.dev catalog; null when neither names it.</summary>
    /// <param name="read">What was read of the catalog now, to be kept.</param>
    private static long? ContextLimit(Microsoft.Data.Sqlite.SqliteConnection connection, string path, string? providerId, string modelId, int mostPluginLists,
        out (string Key, long Stamp, long? Context)? read, CancellationToken cancellationToken)
    {
        read = null;
        var kvColumns = SqliteHistory.Columns(connection, "kv");
        if (!kvColumns.Contains("key") || !kvColumns.Contains("value")) return null;
        using (var plugins = connection.CreateCommand())
        {
            plugins.CommandText = "SELECT value FROM kv WHERE key LIKE 'plugin:%:models:%'";
            using var rows = plugins.ExecuteReader();
            for (var looked = 0; rows.Read(); looked++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (looked == mostPluginLists) return null;
                if (rows.IsDBNull(0)) continue;
                try
                {
                    using var document = JsonDocument.Parse(rows.GetString(0));
                    if (document.RootElement.ValueKind != JsonValueKind.Array) continue;
                    foreach (var model in document.RootElement.EnumerateArray())
                        if (CodexContext.Text(model, "slug") == modelId && CodexContext.Integer(model, "context_window") is > 0 and { } window) return window;
                }
                catch (JsonException) { }
            }
        }
        if (providerId is null) return null;
        // The row's stamp alone first: the catalog's value is megabytes, which SQLite reads whole for any query that selects
        // it, and the answer is kept per stamp, so the value is read only when the catalog has changed.
        var stamped = kvColumns.Contains("time_updated");
        long stamp = 0;
        using (var when = connection.CreateCommand())
        {
            when.CommandText = "SELECT " + (stamped ? "time_updated" : "0") + " FROM kv WHERE key=$key LIMIT 1";
            when.Parameters.AddWithValue("$key", CatalogKey);
            if (when.ExecuteScalar() is not { } found || found is DBNull) return null;
            stamp = Convert.ToInt64(found, CultureInfo.InvariantCulture);
        }
        var cacheKey = path + "|" + providerId + "|" + modelId;
        if (Limits.TryGetValue(cacheKey, out var kept) && kept.Stamp == stamp) return kept.Context;
        using var catalog = connection.CreateCommand();
        catalog.CommandText = "SELECT value FROM kv WHERE key=$key LIMIT 1";
        catalog.Parameters.AddWithValue("$key", CatalogKey);
        if (catalog.ExecuteScalar() is not string value) return null;
        cancellationToken.ThrowIfCancellationRequested();
        long? limit = null;
        try
        {
            using var envelope = JsonDocument.Parse(value);
            if (CodexContext.Text(envelope.RootElement, "body") is { } body)
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty(providerId, out var provider) && provider.TryGetProperty("models", out var models)
                    && models.TryGetProperty(modelId, out var model) && model.TryGetProperty("limit", out var limits))
                    limit = CodexContext.Integer(limits, "context");
            }
        }
        catch (JsonException) { }
        read = (cacheKey, stamp, limit);
        return limit;
    }
}

/// <summary>
/// An Antigravity conversation's model and context from its transcript, for a pane whose status line SicTerm does not run (the
/// usage-limits setting off when it started): the last <c>PLANNER_RESPONSE</c> names the model as agy's slug
/// (gemini-4-hydrogen-low), whose end is the effort, and its prompt's tokens, <c>input_tokens</c> and <c>cache_read_tokens</c> (agy 1.5.30, December 13,
/// 2026). The transcript does not give the window's size, so the reading is the tokens in use and the model, never a share.
/// The status line's reading (<see cref="ContextWindow.FromAgyStatusLine"/>) comes first wherever there is one.
/// </summary>
public static class AgyContext
{
    private const int TailBytes = 256 * 1024;

    /// <summary>The conversation's reading from its transcript at <paramref name="path"/>, or null when no response in its tail says.</summary>
    public static ContextReading? Read(string sessionId, string path, DateTimeOffset readAt)
    {
        string tail;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - TailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            tail = reader.ReadToEnd();
            if (start > 0 && tail.IndexOf('\n') is var first and >= 0) tail = tail[(first + 1)..];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        foreach (var line in tail.Split('\n').Reverse())
        {
            if (!line.Contains("\"PLANNER_RESPONSE\"", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                if (row.ValueKind != JsonValueKind.Object || TranscriptReader.Text(row, "type") != "PLANNER_RESPONSE") continue;
                var model = TranscriptReader.Text(row, "model");
                long? Tokens(string name) => TranscriptReader.Property(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) ? count : null;
                var input = Tokens("input_tokens");
                var cached = Tokens("cache_read_tokens");
                long? used = input is null && cached is null ? null : (input ?? 0) + (cached ?? 0);
                if (model is null && used is null) continue;
                return new ContextReading(sessionId, null, null, used, model, readAt, Effort: ContextWindow.SlugEffort(model)) { UsedAt = used is null ? null : CodexContext.Time(TranscriptReader.Text(row, "created_at")) };
            }
            catch (JsonException) { }
        }
        return null;
    }
}

/// <summary>
/// A Grok session's model, effort and context window, from its own database (<see cref="GrokSessionDecoder"/>): the model and the
/// <c>reasoning_effort</c> of the last turn Grok wrote the usage of, which it does as a turn ends, and the tokens in use of the window beside
/// the turns. Read as the session's history is, from a private copy, and for display alone, so a root read before costs no copy. While Grok
/// writes, a read may not verify; what was verified last stands then. Grok does not say when it counted the tokens, and nor does the reading.
/// </summary>
public static class GrokContext
{
    /// <summary>The session's reading in the Grok home <paramref name="grokHome"/>, or null when Grok has written no turn's end for it yet.</summary>
    public static ContextReading? Read(string sessionId, string grokHome, DateTimeOffset readAt, CancellationToken cancellationToken = default)
    {
        // Made in the background: a home in a distribution is not looked at by its network path (AgentFiles).
        if (!Hosts.WindowsFolders.CanProbe(grokHome)) return null;
        var read = GrokHistoryReader.Read(grokHome, sessionId, cancellationToken, shown: true);
        var session = read.Status switch
        {
            GrokReadStatus.Ready => read.Session,
            GrokReadStatus.Unavailable => GrokHistoryReader.LastVerified(grokHome, sessionId),
            _ => null
        };
        if (session is null) return null;
        var turn = session.Turns.LastOrDefault(turn => turn.Model is not null);
        var (used, window) = (session.UsedTokens, session.WindowTokens);
        if (turn is null && used is null) return null;
        var percent = used is { } tokens && window is { } size ? Math.Clamp(Math.Round(100.0 * tokens / size), 0, 100) : (double?)null;
        return new ContextReading(sessionId, percent, window, used, turn?.Model, readAt, Effort: ContextWindow.EffortLevel(turn?.Effort));
    }
}
