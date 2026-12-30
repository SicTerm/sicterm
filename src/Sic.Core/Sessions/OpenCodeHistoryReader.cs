using Sic.Core.Agents;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Sic.Core.Sessions;

/// <summary>
/// Reads OpenCode 2.0's history: one SQLite database, opencode.db in the history home, with a row per session in session_v2
/// and a JSON row per message in session_message, and since OpenCode 2.5 an assistant's words as "text" rows in session_part. Only top-level sessions are read, as OpenCode's own session list shows
/// them; a session with a parent is a subagent's, run inside another session's turn, and cannot be resumed on its own. Each
/// session's import carries a fingerprint of the session row and its messages, so a later import reads the messages only of
/// the sessions that changed.
/// </summary>
public static class OpenCodeHistoryReader
{
    public const string DatabaseName = "opencode.db";

    private sealed record Listed(Conversation Header, string Fingerprint);

    /// <summary>Every top-level session with its messages, newest first.</summary>
    public static IReadOnlyList<Conversation> Read(AgentDefinition agent) => Read(agent, _ => null).Imported.Select(item => item.Conversation).ToList();

    /// <summary>
    /// The top-level sessions whose fingerprint is not what <paramref name="known"/> gives for their id, with their messages;
    /// the rest are counted, not read.
    /// </summary>
    public static ImportedSessions Read(AgentDefinition agent, Func<string, string?> known)
    {
        if (agent.Host is not null) return new([], 0);
        var path = Path.Combine(agent.HistoryDirectory, DatabaseName);
        if (!File.Exists(path)) return new([], 0);
        using var connection = SqliteHistory.OpenReadOnly(path);
        using var snapshot = Checked(connection);
        var imported = new List<(Conversation, string)>();
        var unchanged = 0;
        var unlisted = new List<string>();
        foreach (var listed in List(connection, agent, path, unlisted))
        {
            if (known(listed.Header.SessionId) == listed.Fingerprint) { unchanged++; continue; }
            imported.Add((Load(connection, agent, listed.Header), listed.Fingerprint));
        }
        return new(imported, unchanged, unlisted);
    }

    /// <summary>
    /// Every session the database holds, of any kind (a sub-agent's too: holding more is the safe side), for the removed-in-agent
    /// mark (<see cref="HistoryScan"/>). No database is <see cref="ScanCompleteness.Unavailable"/>; a database reached through a link (itself,
    /// its write-ahead log or a folder above it), or that cannot be opened
    /// or read to its end (held, locked, damaged, of another shape) is <see cref="ScanCompleteness.Incomplete"/>.
    /// </summary>
    public static HistoryScan Scan(AgentDefinition agent)
    {
        if (HistoryScan.Elsewhere(agent) is { } elsewhere) return elsewhere;
        var path = Path.Combine(agent.HistoryDirectory, DatabaseName);
        try
        {
            if (!File.Exists(path)) return HistoryScan.Unavailable(path + " is not there.");
            if ((HistoryScan.Redirected(path) ?? HistoryScan.Redirected(path + "-wal")) is { } redirected) return redirected;
            using var connection = SqliteHistory.OpenReadOnly(path);
            using var snapshot = Checked(connection);
            return HistoryScan.Complete(SqliteHistory.Ids(connection, "SELECT id FROM session_v2"));
        }
        catch (Exception exception) when (HistoryScan.IsScanFailure(exception)) { return HistoryScan.Incomplete(exception.Message); }
    }

    /// <summary>
    /// Whether the history home holds the top-level session <paramref name="sessionId"/>, the kind <see cref="Read"/> imports.
    /// One indexed row lookup, where <see cref="Read"/> lists every session: this is what an exact resume checks.
    /// </summary>
    public static bool Exists(AgentDefinition agent, string sessionId)
    {
        if (agent.Host is not null) return false;
        var path = Path.Combine(agent.HistoryDirectory, DatabaseName);
        if (!File.Exists(path)) return false;
        using var connection = SqliteHistory.OpenReadOnly(path);
        using var snapshot = Checked(connection);
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT 1 FROM session_v2 WHERE id=$id AND parent_id IS NULL LIMIT 1";
        query.Parameters.AddWithValue("$id", sessionId);
        return query.ExecuteScalar() is not null;
    }

    /// <summary>
    /// The provider of the session's model (session_v2.model's <c>providerID</c>, "openai" for an OpenAI login or key), or null
    /// when the session is not there yet or names none. One row of the sessions table; the account and credential tables are
    /// never read. The usage limits use it to tell an OpenCode pane on the ChatGPT plan (docs/decisions/usage-limits.md).
    /// </summary>
    public static string? Provider(AgentDefinition agent, string sessionId, CancellationToken cancellationToken = default)
    {
        if (agent.Host is not null) return null;
        using var connection = Limits.AgentFiles.OpenDatabase(Path.Combine(agent.HistoryDirectory, DatabaseName), cancellationToken);
        if (connection is null) return null;
        using var snapshot = Checked(connection);
        if (!SqliteHistory.Columns(connection, "session_v2").Contains("model")) return null;
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT model FROM session_v2 WHERE id=$id LIMIT 1";
        query.Parameters.AddWithValue("$id", sessionId);
        if (query.ExecuteScalar() is not string model) return null;
        try
        {
            using var document = JsonDocument.Parse(model);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("providerID", out var provider)
                && provider.ValueKind == JsonValueKind.String ? provider.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Begins a read whose every query sees the database as it was when its schema was checked here (<see cref="RequireSchema"/>), whatever is written meanwhile: nothing can take a
    /// table's place in between. OpenCode goes on writing beside it, as its database has a write-ahead log.
    /// </summary>
    private static SqliteTransaction Checked(SqliteConnection connection)
    {
        var snapshot = connection.BeginTransaction(deferred: true);
        try { RequireSchema(connection); return snapshot; }
        catch { snapshot.Dispose(); throw; }
    }

    private static void RequireSchema(SqliteConnection connection)
    {
        // Each a real table, before any row is asked for; session_part may be missing, as before OpenCode 2.5.
        if (SqliteHistory.KindOf(connection, "session_v2") != "table" || SqliteHistory.KindOf(connection, "session_message") != "table" || SqliteHistory.KindOf(connection, "session_part") is not (null or "table") ||
            !new[] { "id", "parent_id", "directory", "title", "time_created", "time_updated" }.All(SqliteHistory.Columns(connection, "session_v2").Contains) ||
            !new[] { "session_id", "type", "seq", "data" }.All(SqliteHistory.Columns(connection, "session_message").Contains))
            throw new InvalidDataException("This OpenCode history schema is not supported; the source was not changed.");
    }

    /// <summary>
    /// The top-level sessions, newest first, each without its messages and with its fingerprint. A session whose id is in a form
    /// SicTerm does not resume is left out, its id added to <paramref name="unlisted"/> (docs/decisions/unlisted-sessions.md).
    /// </summary>
    private static List<Listed> List(SqliteConnection connection, AgentDefinition agent, string path, List<string> unlisted)
    {
        var messages = SqliteHistory.MessageFingerprints(connection,
            "SELECT session_id,COUNT(*),MAX(seq),SUM(LENGTH(data)) FROM session_message WHERE type IN ('user','assistant') GROUP BY session_id");
        // Since OpenCode 2.5 a reply's words are parts written after its message row, so they count in the fingerprint too.
        var parts = HasTextParts(connection)
            ? SqliteHistory.MessageFingerprints(connection, "SELECT session_id,COUNT(*),SUM(LENGTH(data)) FROM session_part WHERE type='text' GROUP BY session_id")
            : [];
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT id,directory,title,time_created,time_updated FROM session_v2 WHERE parent_id IS NULL ORDER BY time_created DESC";
        var listed = new List<Listed>();
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            if (!AgentLaunchBuilder.IsExactSessionId("opencode", id)) { unlisted.Add(id); continue; }
            var directory = rows.IsDBNull(1) ? null : rows.GetString(1);
            // OpenCode stores folders with forward slashes ("C:/Users/…"); the catalog groups and resumes by Windows paths.
            // A time outside what a time can hold (a malformed row) reads as 1970 rather than failing the whole list.
            if (directory is not null && Path.IsPathFullyQualified(directory)) directory = Path.GetFullPath(directory);
            var header = new Conversation(agent.Id, id, rows.IsDBNull(2) ? "" : rows.GetString(2), directory,
                SqliteHistory.FromUnixMilliseconds(rows.GetInt64(3)) ?? DateTimeOffset.UnixEpoch, SqliteHistory.FromUnixMilliseconds(rows.GetInt64(4)) ?? DateTimeOffset.UnixEpoch,
                path, agent.HistoryDirectory, "");
            listed.Add(new(header, string.Join('|', header.Title, header.WorkingDirectory, header.StartedAt.UtcTicks, header.UpdatedAt.UtcTicks, messages.GetValueOrDefault(id, ""), parts.GetValueOrDefault(id, ""))));
        }
        return listed;
    }

    /// <summary>The session with its messages read and its title resolved.</summary>
    private static Conversation Load(SqliteConnection connection, AgentDefinition agent, Conversation header)
    {
        var parts = TextParts(connection, header.SessionId);
        using var messages = connection.CreateCommand();
        messages.CommandText = "SELECT type,data," + (parts.Count > 0 ? "id" : "NULL") + " FROM session_message WHERE session_id=$id AND type IN ('user','assistant') ORDER BY seq";
        messages.Parameters.AddWithValue("$id", header.SessionId);
        var text = new List<string>();
        string? firstUser = null, firstMeaningful = null;
        using var reader = messages.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(1)) continue;
            var user = reader.GetString(0) == "user";
            string content;
            try
            {
                using var document = JsonDocument.Parse(reader.GetString(1));
                // A user message holds its text. An assistant message's words are its "text" parts in session_part since
                // OpenCode 2.5 (its own content list is then empty), and before it the "text" blocks of that list; "reasoning"
                // and tool calls are not said to the user.
                content = user ? TranscriptReader.Text(document.RootElement, "text") ?? ""
                    : !reader.IsDBNull(2) && parts.TryGetValue(reader.GetString(2), out var said) ? string.Join("\n", said)
                    : TranscriptReader.ReadText(TranscriptReader.Property(document.RootElement, "content"));
            }
            catch (JsonException exception) { throw new InvalidDataException("An OpenCode message is not valid JSON; import was stopped instead of guessing.", exception); }
            if (string.IsNullOrWhiteSpace(content)) continue;
            if (user) { firstUser ??= content; if (firstMeaningful is null && ConversationTitles.IsMeaningful(content)) firstMeaningful = content; }
            text.Add((user ? "You" : agent.Name) + "\n" + content);
        }
        // OpenCode titles a session "New session - <time>" until it names it: that says nothing, so the first request titles it instead.
        var title = Sic.Core.Appearance.TabLabels.IsPlaceholderTitle(header.Title) ? null : header.Title;
        var (resolved, fromPrompt) = ConversationTitles.FromSource(title, firstUser, firstMeaningful);
        return header with { Title = resolved, TitleFromPrompt = fromPrompt, Body = string.Join("\n\n", text) };
    }

    /// <summary>Whether the database keeps assistant words as parts (OpenCode 2.5's session_part), with the columns read here.</summary>
    private static bool HasTextParts(SqliteConnection connection) =>
        new[] { "message_id", "session_id", "ordinal", "type", "data" }.All(SqliteHistory.Columns(connection, "session_part").Contains)
        && SqliteHistory.Columns(connection, "session_message").Contains("id");

    /// <summary>
    /// The session's "text" parts by message id, in order, as <see cref="Sic.Core.Teams.TranscriptTail"/> reads them; empty for a
    /// database from before OpenCode 2.5, whose assistant messages hold their words themselves.
    /// </summary>
    private static Dictionary<string, List<string>> TextParts(SqliteConnection connection, string sessionId)
    {
        var parts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (!HasTextParts(connection)) return parts;
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT message_id,data FROM session_part WHERE session_id=$id AND type='text' ORDER BY message_id,ordinal";
        query.Parameters.AddWithValue("$id", sessionId);
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
            string? text;
            try
            {
                using var part = JsonDocument.Parse(reader.GetString(1));
                text = TranscriptReader.Text(part.RootElement, "text");
            }
            catch (JsonException exception) { throw new InvalidDataException("An OpenCode message part is not valid JSON; import was stopped instead of guessing.", exception); }
            if (string.IsNullOrEmpty(text)) continue;
            if (!parts.TryGetValue(reader.GetString(0), out var list)) parts[reader.GetString(0)] = list = [];
            list.Add(text);
        }
        return parts;
    }
}
