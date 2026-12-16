using System.Text;
using System.Text.Json;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>An agent's message, read from its own transcript, with when it was written and the model that wrote it.</summary>
public sealed record TranscriptMessage(string Role, string Text, DateTimeOffset? At, string? Model);

/// <summary>
/// Where a sub-agent's transcript is: a file the agent writes (Claude Code, Codex, Antigravity), or a session in the SQLite
/// database it keeps its history in (OpenCode's opencode.db, Hermes's state.db), named by <paramref name="SessionId"/>.
/// </summary>
public sealed record TranscriptSource(string Path, string? SessionId = null);

/// <summary>
/// Reads a sub-agent's replies from the end of its own transcript, as the agent wrote them, rather than from the screen: Claude
/// Code's session JSONL, Codex's rollout and Antigravity's <c>transcript_full.jsonl</c> (formats as recorded December 15, 2026:
/// Claude Code 2.1.348, Codex 0.173.0, agy 1.5.31), and one session's newest rows in OpenCode's opencode.db and Hermes's state.db
/// (December 16, 2026: OpenCode 2.5.1, Hermes 1.0.5), opened read-only as the history readers open them. Only the file's end is read. A line that does not parse, or a format that
/// moved, yields nothing rather than a wrong reply: <c>wait</c> then keeps waiting.
/// </summary>
public static class TranscriptTail
{
    /// <summary>How much of a transcript's end is read.</summary>
    public const int TailBytes = 512 * 1024;

    /// <summary>The messages in the transcript's end, oldest first: the user's and the agent's final words, without tool calls.</summary>
    public static IReadOnlyList<TranscriptMessage> Messages(string tool, string path, int tailBytes = TailBytes)
    {
        var lines = TailLines(path, tailBytes);
        var messages = new List<TranscriptMessage>();
        var state = new ParseState();
        foreach (var line in lines)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var message = tool switch
                {
                    "claude" => Claude(document.RootElement, messages, state),
                    "codex" => Codex(document.RootElement, state),
                    "agy" => Agy(document.RootElement),
                    _ => null
                };
                if (message is not null) messages.Add(message);
            }
            catch (JsonException) { }
            catch (InvalidOperationException) { }
        }
        return messages;
    }

    /// <summary>The messages at the end of <paramref name="source"/>, oldest first: a file's end, or a session's newest rows.</summary>
    public static IReadOnlyList<TranscriptMessage> Messages(string tool, TranscriptSource source, int tailBytes = TailBytes) => tool switch
    {
        "opencode" when source.SessionId is { } session => OpenCode(source.Path, session),
        "hermes" when source.SessionId is { } session => Hermes(source.Path, session),
        "opencode" or "hermes" => [],
        _ => Messages(tool, source.Path, tailBytes)
    };

    /// <summary>The agent's last reply in <paramref name="source"/> written after <paramref name="since"/>; null when there is none yet.</summary>
    public static TranscriptMessage? LastReply(string tool, TranscriptSource source, DateTimeOffset? since = null, int tailBytes = TailBytes) =>
        Latest(Messages(tool, source, tailBytes), since);

    /// <summary>The agent's last reply written after <paramref name="since"/>; null when there is none yet.</summary>
    public static TranscriptMessage? LastReply(string tool, string path, DateTimeOffset? since = null, int tailBytes = TailBytes) =>
        Latest(Messages(tool, path, tailBytes), since);

    private static TranscriptMessage? Latest(IReadOnlyList<TranscriptMessage> messages, DateTimeOffset? since) =>
        messages.LastOrDefault(message => message.Role == "assistant" && message.Text.Length > 0 && (since is null || message.At is null || message.At >= since));

    /// <summary>How many of a session's newest messages a SQLite transcript is read for: more than <c>read</c> asks for at most.</summary>
    public const int SessionRows = 40;

    /// <summary>
    /// OpenCode: one session's newest user and assistant messages in opencode.db. A user message holds its text; since OpenCode
    /// 2.5 an assistant message's words are its "text" parts in session_part (its own content list is empty), and before it the
    /// "text" blocks of that list. The model is the message's own. Reasoning and tool calls are left out.
    /// </summary>
    private static IReadOnlyList<TranscriptMessage> OpenCode(string database, string session) => Sqlite(database, connection =>
    {
        var rows = new List<(string Id, string Type, long Created, string Data)>();
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT id,type,time_created,data FROM session_message WHERE session_id=$id AND type IN ('user','assistant') ORDER BY seq DESC LIMIT $rows";
            query.Parameters.AddWithValue("$id", session);
            query.Parameters.AddWithValue("$rows", SessionRows);
            using var reader = query.ExecuteReader();
            while (reader.Read()) if (!reader.IsDBNull(3)) rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? 0 : reader.GetInt64(2), reader.GetString(3)));
        }
        rows.Reverse();
        var parts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (SqliteHistory.Columns(connection, "session_part").Contains("message_id"))
        {
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT message_id,data FROM session_part WHERE session_id=$id AND type='text' AND message_id IN (SELECT id FROM session_message WHERE session_id=$id AND type='assistant' ORDER BY seq DESC LIMIT $rows) ORDER BY message_id,ordinal";
            query.Parameters.AddWithValue("$id", session);
            query.Parameters.AddWithValue("$rows", SessionRows);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(1)) continue;
                using var part = JsonDocument.Parse(reader.GetString(1));
                if (TranscriptReader.Text(part.RootElement, "text") is { Length: > 0 } text)
                {
                    if (!parts.TryGetValue(reader.GetString(0), out var list)) parts[reader.GetString(0)] = list = [];
                    list.Add(text);
                }
            }
        }
        var messages = new List<TranscriptMessage>();
        foreach (var (id, type, created, data) in rows)
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            var at = created > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(created) : (DateTimeOffset?)null;
            if (type == "user")
            {
                if (TranscriptReader.Text(root, "text") is { Length: > 0 } said) messages.Add(new("user", said, at, null));
                continue;
            }
            var text = parts.TryGetValue(id, out var list) ? string.Join("\n", list) : TranscriptReader.ReadText(TranscriptReader.Property(root, "content"));
            if (text.Length > 0) messages.Add(new("assistant", text, at, TranscriptReader.Text(TranscriptReader.Property(root, "model"), "id")));
        }
        return messages;
    });

    /// <summary>
    /// Hermes: one session's newest user and assistant messages in state.db, the ones still in the conversation (<c>active</c>);
    /// a message's content is its text, or a list of blocks. The model is the session's.
    /// </summary>
    private static IReadOnlyList<TranscriptMessage> Hermes(string database, string session) => Sqlite(database, connection =>
    {
        var columns = SqliteHistory.Columns(connection, "messages");
        string? model = null;
        if (SqliteHistory.Columns(connection, "sessions").Contains("model"))
        {
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT model FROM sessions WHERE id=$id";
            query.Parameters.AddWithValue("$id", session);
            model = query.ExecuteScalar() as string;
        }
        var messages = new List<TranscriptMessage>();
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT role,content," + (columns.Contains("timestamp") ? "timestamp" : "NULL") + " FROM messages WHERE session_id=$id AND role IN ('user','assistant')"
                + (columns.Contains("active") ? " AND COALESCE(active,1)=1" : "") + " ORDER BY id DESC LIMIT $rows";
            query.Parameters.AddWithValue("$id", session);
            query.Parameters.AddWithValue("$rows", SessionRows);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(1)) continue;
                var content = reader.GetString(1);
                if (content.TrimStart().StartsWith('['))
                {
                    try { using var blocks = JsonDocument.Parse(content); content = TranscriptReader.ReadText(blocks.RootElement); }
                    catch (JsonException) { /* Plain text beginning with '[' is still the message's text. */ }
                }
                if (content.Length == 0) continue;
                var at = reader.IsDBNull(2) ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(checked((long)(reader.GetDouble(2) * 1000)));
                var assistant = reader.GetString(0) == "assistant";
                messages.Add(new(assistant ? "assistant" : "user", content, at, assistant ? model : null));
            }
        }
        messages.Reverse();
        return messages;
    });

    /// <summary>
    /// The Hermes session begun since <paramref name="since"/> whose user messages name <paramref name="nonce"/>: the one a
    /// sub-agent began with that task. Hermes gives a session its id itself, so a sub-agent's is found by its first message,
    /// which holds the nonce, and two sub-agents in one folder are never confused.
    /// </summary>
    public static string? FindHermesSession(string hermesHome, string nonce, DateTimeOffset since)
    {
        var database = Path.Combine(hermesHome, "state.db");
        if (!File.Exists(database)) return null;
        try
        {
            using var connection = SqliteHistory.OpenReadOnly(database);
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT s.id FROM sessions s WHERE s.started_at>=$from AND EXISTS (SELECT 1 FROM messages m WHERE m.session_id=s.id AND m.role='user' AND instr(m.content,$nonce)>0) ORDER BY s.started_at DESC LIMIT 1";
            query.Parameters.AddWithValue("$from", since.AddSeconds(-2).ToUnixTimeMilliseconds() / 1000.0);
            query.Parameters.AddWithValue("$nonce", nonce);
            return query.ExecuteScalar() as string;
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A read of an agent's database, read-only; a database that cannot be read, or rows that do not parse, yield nothing.</summary>
    private static IReadOnlyList<TranscriptMessage> Sqlite(string database, Func<Microsoft.Data.Sqlite.SqliteConnection, IReadOnlyList<TranscriptMessage>> read)
    {
        if (!File.Exists(database)) return [];
        try
        {
            using var connection = SqliteHistory.OpenReadOnly(database);
            return read(connection);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or OverflowException) { return []; }
    }

    /// <summary>
    /// The newest Codex rollout written since <paramref name="since"/> whose start names <paramref name="nonce"/>: the session a
    /// sub-agent began with that task. Today's and yesterday's day folders are looked in.
    /// </summary>
    public static string? FindCodexRollout(string codexHome, string nonce, DateTimeOffset since)
    {
        var days = new[] { since.LocalDateTime.Date, DateTime.Now.Date }.Distinct();
        var files = days.Select(day => Path.Combine(codexHome, "sessions", day.ToString("yyyy"), day.ToString("MM"), day.ToString("dd")))
            .Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "rollout-*.jsonl"));
        return Newest(files, nonce, since);
    }

    /// <summary>The Antigravity transcript of a conversation begun since <paramref name="since"/> whose start names <paramref name="nonce"/>.</summary>
    public static string? FindAgyTranscript(string agyHome, string nonce, DateTimeOffset since)
    {
        var brain = Path.Combine(agyHome, "brain");
        if (!Directory.Exists(brain)) return null;
        var files = Directory.EnumerateDirectories(brain).Select(folder => Path.Combine(folder, ".system_generated", "logs", "transcript_full.jsonl")).Where(File.Exists);
        return Newest(files, nonce, since);
    }

    /// <summary>Antigravity's transcript for a known conversation id.</summary>
    public static string AgyTranscript(string agyHome, string conversationId) =>
        Path.Combine(agyHome, "brain", conversationId, ".system_generated", "logs", "transcript_full.jsonl");

    private static string? Newest(IEnumerable<string> files, string nonce, DateTimeOffset since)
    {
        string? best = null;
        var bestTime = DateTime.MinValue;
        foreach (var file in files)
        {
            try
            {
                var written = File.GetLastWriteTimeUtc(file);
                if (written < since.UtcDateTime.AddSeconds(-2) || written <= bestTime) continue;
                if (!HeadContains(file, nonce)) continue;
                best = file; bestTime = written;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return best;
    }

    private static bool HeadContains(string path, string text, int headBytes = 256 * 1024)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[(int)Math.Min(headBytes, stream.Length)];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Encoding.UTF8.GetString(buffer, 0, read).Contains(text, StringComparison.Ordinal);
    }

    private static IReadOnlyList<string> TailLines(string path, int tailBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - tailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[stream.Length - start];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            // A tail that began mid-line drops that piece; the last line may still be being written, and fails to parse.
            if (start > 0 && lines.Count > 0) lines.RemoveAt(0);
            return lines;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Claude Code: a line of type "assistant" holds one content block of a message; the blocks of one message share its id. A
    /// message's text is its text blocks, joined, and it is final when its stop reason is end_turn.
    /// </summary>
    private static TranscriptMessage? Claude(JsonElement line, List<TranscriptMessage> messages, ParseState state)
    {
        var type = String(line, "type");
        if (type is not ("assistant" or "user") || !line.TryGetProperty("message", out var message)) return null;
        if (line.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) return null;
        var at = Time(String(line, "timestamp"));
        if (type == "user")
        {
            var said = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() : null;
            return said is { Length: > 0 } ? new TranscriptMessage("user", said, at, null) : null;
        }
        if (!message.TryGetProperty("content", out var blocks) || blocks.ValueKind != JsonValueKind.Array) return null;
        var text = string.Join("\n", blocks.EnumerateArray().Where(block => String(block, "type") == "text").Select(block => String(block, "text") ?? ""));
        if (text.Length == 0) return null;
        var model = String(message, "model");
        // Text blocks of the same message, written as separate lines, make one reply.
        var id = String(message, "id");
        if (id is not null && messages.Count > 0 && messages[^1] is { Role: "assistant" } previous && previous.Model == model && state.ClaudeId == id)
        {
            messages.RemoveAt(messages.Count - 1);
            text = previous.Text + "\n" + text;
        }
        state.ClaudeId = id;
        return new TranscriptMessage("assistant", text, at, model);
    }

    /// <summary>Codex: the user's messages, and each turn's end (task_complete's last agent message), with the turn's model.</summary>
    private static TranscriptMessage? Codex(JsonElement line, ParseState state)
    {
        var at = Time(String(line, "timestamp"));
        if (!line.TryGetProperty("payload", out var payload)) return null;
        var type = String(line, "type");
        var kind = String(payload, "type");
        if (type == "turn_context") { state.CodexModel = String(payload, "model"); return null; }
        if (type == "event_msg" && kind == "task_complete" && String(payload, "last_agent_message") is { Length: > 0 } last)
            return new TranscriptMessage("assistant", last, at, state.CodexModel);
        if (type == "event_msg" && kind == "user_message" && String(payload, "message") is { Length: > 0 } said)
            return new TranscriptMessage("user", said, at, null);
        return null;
    }

    /// <summary>What one read carries from line to line: the Claude Code message being joined, and Codex's model.</summary>
    private sealed class ParseState { public string? ClaudeId; public string? CodexModel; }

    /// <summary>Antigravity: a model step with words and no tool calls is a reply; a user step is the user's input.</summary>
    private static TranscriptMessage? Agy(JsonElement line)
    {
        var at = Time(String(line, "created_at"));
        var source = String(line, "source");
        if (source == "MODEL" && String(line, "type") == "PLANNER_RESPONSE" && String(line, "content") is { Length: > 0 } text
            && !(line.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0))
            return new TranscriptMessage("assistant", text, at, String(line, "model"));
        if (source == "USER" && String(line, "content") is { Length: > 0 } said) return new TranscriptMessage("user", said, at, null);
        return null;
    }

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Time(string? text) =>
        text is not null && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}
