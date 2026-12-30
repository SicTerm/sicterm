using Sic.Core.Agents;

namespace Sic.Core.Sessions;

/// <summary>
/// A transcript that lost what says whose it is: it holds no record that can be read, or lost some and has no conversation ID among the rest. One
/// with damaged lines and an ID is read without those lines.
/// </summary>
public sealed class DamagedTranscriptException(string message) : IOException(message);

public static class TranscriptReader
{
    /// <summary>Longest first-message excerpt kept when a transcript's full text is not imported.</summary>
    public const int ExcerptLength = 2000;

    /// <summary>
    /// Reads identity, folder, title, timing and every user/assistant message of a Claude Code or Codex transcript. Null, with no file
    /// opened, for an agent on another host, as <see cref="ReadMetadata"/> and <see cref="ReadSessionId"/> are: its transcripts are there,
    /// and a file of the same path here is not one of them.
    /// </summary>
    public static Conversation? ReadJsonLines(AgentDefinition agent, string path) => Read(agent, path, includeText: true, note: null);

    /// <summary>
    /// Streams the transcript for identity, folder, title, timing and a bounded first-message excerpt without holding the
    /// message text in memory. Applies the same identity checks as <see cref="ReadJsonLines"/>. The result is flagged
    /// <see cref="Conversation.TextIndexed"/> = false and carries <paramref name="note"/> for the interface.
    /// </summary>
    public static Conversation? ReadMetadata(AgentDefinition agent, string path, string? note = null) => Read(agent, path, includeText: false, note);

    /// <summary>
    /// The transcript's own session ID, read from the first record that carries one (Claude Code writes it on every record,
    /// Codex on its first, the session_meta) and no further: what an exact resume checks the saved ID against. On a 35 MB
    /// transcript this is a fraction of a millisecond where <see cref="ReadMetadata"/>, which scans every record, took 270 ms
    /// (measured October 16, 2026). A line that is not valid JSON is passed over, and a transcript with no usable ID
    /// before its end refused, as the import does; the import's scan of the whole file still catches a later record naming another session.
    /// </summary>
    public static string? ReadSessionId(AgentDefinition agent, string path)
    {
        if (agent.Host is not null) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ReadSessionId(agent.ToolId, stream);
    }

    /// <summary>The same of a transcript that is open, from its start: the file that is read is then the one whose ID was checked, whatever stands at its path since. The stream stays open.</summary>
    /// <param name="most">How many characters are looked through at most. An ID that is not in them whole counts as none.</param>
    internal static string? ReadSessionId(string tool, Stream stream, long most = long.MaxValue)
    {
        stream.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, leaveOpen: true);
        bool valid = false, damaged = false;
        while ((most == long.MaxValue ? reader.ReadLine() : ReadLine(reader, ref most)) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = ParseLine(line);
            if (document is null) { damaged |= !IsUnfinished(line, reader.EndOfStream); continue; }
            valid = true;
            var row = document.RootElement;
            if (Property(row, "isSidechain").ValueKind == System.Text.Json.JsonValueKind.True ||
                Property(row, "isMeta").ValueKind == System.Text.Json.JsonValueKind.True) continue;
            string? id = null;
            if (tool == "claude") id = Text(row, "sessionId");
            else if (tool == "codex" && Text(row, "type") == "session_meta")
            {
                var payload = Property(row, "payload");
                id = Text(payload, "id") ?? Text(payload, "session_id");
            }
            if (id is null) continue;
            if (!AgentLaunchBuilder.IsExactSessionId(tool, id)) break;
            return id;
        }
        throw NoId(valid, damaged);
    }

    /// <summary>The next line, of no more than <paramref name="left"/> characters, which it takes from; null at the end, and for one that is longer, which is not held.</summary>
    private static string? ReadLine(StreamReader reader, ref long left)
    {
        var line = new System.Text.StringBuilder();
        while (left > 0 && reader.Read() is >= 0 and var next)
        {
            left--;
            if (next == '\n') return line.ToString();
            line.Append((char)next);
        }
        return left > 0 && line.Length > 0 ? line.ToString() : null;
    }

    private static Conversation? Read(AgentDefinition agent, string path, bool includeText, string? note)
    {
        if (agent.Host is not null) return null;
        string? id = null, directory = null, title = null, firstUser = null, firstMeaningful = null;
        DateTimeOffset? started = null, updated = null;
        var messages = new List<string>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        bool valid = false, damaged = false;
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = ParseLine(line);
            if (document is null) { damaged |= !IsUnfinished(line, reader.EndOfStream); continue; }
            valid = true;
            var row = document.RootElement;
            if (Property(row, "isSidechain").ValueKind == System.Text.Json.JsonValueKind.True ||
                Property(row, "isMeta").ValueKind == System.Text.Json.JsonValueKind.True) continue;
            var type = Text(row, "type");
            var time = Text(row, "timestamp");
            if (DateTimeOffset.TryParse(time, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var instant))
            {
                if (started is null || instant < started) started = instant;
                if (updated is null || instant > updated) updated = instant;
            }
            System.Text.Json.JsonElement message = default;
            if (agent.ToolId == "claude")
            {
                var candidateId = Text(row, "sessionId");
                if (candidateId is not null && id is not null && candidateId != id)
                    throw new InvalidDataException("The transcript contains conflicting conversation IDs.");
                id ??= candidateId;
                directory = Text(row, "cwd") ?? directory;
                if (type == "ai-title") title = Text(row, "aiTitle") ?? title;
                if (type == "custom-title") title = Text(row, "customTitle") ?? title;
                if (type is "user" or "assistant") message = Property(row, "message");
            }
            else if (agent.ToolId == "codex")
            {
                var payload = Property(row, "payload");
                if (type == "session_meta")
                {
                    var candidateId = Text(payload, "id") ?? Text(payload, "session_id");
                    if (id is not null && candidateId != id)
                        throw new InvalidDataException("The transcript contains conflicting conversation IDs.");
                    id = candidateId;
                    directory = Text(payload, "cwd");
                }
                if (type == "response_item" && Text(payload, "type") == "message") message = payload;
            }
            var role = Text(message, "role");
            if (role is not ("user" or "assistant")) continue;
            var text = ReadText(Property(message, "content"));
            if (string.IsNullOrWhiteSpace(text)) continue;
            // SicTerm's wake of a Codex lead stands among the user's messages, and is none of theirs.
            if (role == "user" && agent.ToolId == "codex" && Teams.CodexWake.IdOf(text) is not null) { if (includeText) messages.Add("SicTerm\n" + text); continue; }
            // Codex's preamble (its environment block, the folder's AGENTS.md) is a user message in the rollout but not a request: it neither titles nor opens the excerpt.
            if (role == "user" && !ConversationTitles.IsAgentPreamble(text))
            {
                firstUser ??= text;
                // Slash-command records and tool XML start with '<' or '/'; the excerpt and the title should show the first real request.
                if (firstMeaningful is null && ConversationTitles.IsMeaningful(text)) firstMeaningful = text.TrimStart();
            }
            if (includeText) messages.Add((role == "user" ? "You" : agent.Name) + "\n" + text);
        }
        if (id is null || !AgentLaunchBuilder.IsExactSessionId(agent.ToolId, id))
            throw NoId(valid, damaged);
        // A transcript that opens with /clear is titled after the request that follows it, not "<command-name>/clear</command-name>".
        // Claude Code's ai-title and custom-title are its own; a Codex rollout carries none (its thread names are in session_index.jsonl, HistoryIndexer).
        (title, var fromPrompt) = ConversationTitles.FromSource(title, firstUser, firstMeaningful);
        var fallback = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
        var body = includeText ? string.Join("\n\n", messages)
            : (firstMeaningful ?? firstUser) is { } first ? "You\n" + (first.Length > ExcerptLength ? first[..ExcerptLength] + "…" : first) : "";
        return new Conversation(agent.Id, id, title, directory, started ?? fallback, updated ?? fallback,
            Path.GetFullPath(path), agent.HistoryDirectory, body, TextIndexed: includeText, TextNote: includeText ? null : note, TitleFromPrompt: fromPrompt);
    }

    /// <summary>
    /// A line's record, or null for one that is none. A PC that stops while an agent writes leaves lines cut short, and stretches of null
    /// characters where the text never reached the disk, sometimes with the next record right after them; those round a record are not part of it.
    /// </summary>
    internal static System.Text.Json.JsonDocument? ParseLine(string line)
    {
        var record = line.AsMemory().Trim("\0 \t\uFEFF");
        if (record.IsEmpty || record.Span[0] != '{') return null;
        try { return System.Text.Json.JsonDocument.Parse(record); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Whether a line that is no record is the file's last, which its agent may be writing now: no damage.</summary>
    internal static bool IsUnfinished(string line, bool atEnd) => atEnd && !line.Contains('\0');

    /// <summary>Why a transcript names no conversation: it is damaged, when it holds no record at all or lost some; otherwise it is whole, and none of its records has an ID.</summary>
    private static Exception NoId(bool valid, bool damaged) => valid && !damaged
        ? new InvalidDataException("The transcript has no supported authoritative conversation ID.")
        : new DamagedTranscriptException(valid ? "The transcript has damaged lines and no supported authoritative conversation ID." : "The transcript holds no record that can be read.");

    internal static System.Text.Json.JsonElement Property(System.Text.Json.JsonElement value, string key) =>
        value.ValueKind == System.Text.Json.JsonValueKind.Object && value.TryGetProperty(key, out var found) ? found : default;

    internal static string? Text(System.Text.Json.JsonElement value, string key)
    {
        var found = Property(value, key);
        return found.ValueKind == System.Text.Json.JsonValueKind.String ? String(found) : null;
    }

    /// <summary>A string's text; null for one that is no text, as one cut through the middle of a character is, which is no reason to refuse the rest.</summary>
    private static string? String(System.Text.Json.JsonElement text)
    {
        try { return text.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    internal static string ReadText(System.Text.Json.JsonElement content)
    {
        if (content.ValueKind == System.Text.Json.JsonValueKind.String) return String(content) ?? "";
        if (content.ValueKind != System.Text.Json.JsonValueKind.Array) return "";
        return string.Join("\n", content.EnumerateArray()
            .Where(block => Text(block, "type") is "text" or "input_text" or "output_text")
            .Select(block => Text(block, "text") ?? ""));
    }
}
