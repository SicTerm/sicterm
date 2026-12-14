using System.Globalization;
using System.Text;
using System.Text.Json;
using Sic.Core.Agents;

namespace Sic.Core.Sessions;

/// <summary>One line of Antigravity's history.jsonl that names its conversation.</summary>
public sealed record AgyHistoryEntry(string ConversationId, string? Workspace, DateTimeOffset At, string Display, bool SlashCommand);

/// <summary>
/// The conversations of Antigravity's command line, agy, as it keeps them in its home (%USERPROFILE%\.gemini\antigravity-cli;
/// read from agy 1.5.30, December 13, 2026). Its transcripts name no folder: each prompt is a line of <see cref="HistoryFile"/>,
/// the text as typed (<c>display</c>), the time in Unix milliseconds, the folder (<c>workspace</c>) and the conversation's ID,
/// slash commands marked <c>"type":"slash_command"</c>, and a conversation's first prompt written twice, once before it has an
/// ID. The conversation itself is <c>brain\&lt;id&gt;\.system_generated\logs\transcript.jsonl</c>, a record per step:
/// <c>USER_INPUT</c> with the request inside &lt;USER_REQUEST&gt; tags and agy's own metadata after it, and
/// <c>PLANNER_RESPONSE</c> with the reply's text in <c>content</c> beside its thinking and tool calls, which are not read. A
/// conversation is listed when history.jsonl names it and its transcript is there: one agy has cleaned away keeps its history
/// lines but not its transcript, and cannot be resumed.
/// </summary>
public static class AgyHistoryReader
{
    public const string HistoryFile = "history.jsonl";
    /// <summary>How much of history.jsonl's end a new pane's search reads: the prompts typed since a launch are at its end.</summary>
    private const int CreatedTailBytes = 256 * 1024;
    private const string RequestOpen = "<USER_REQUEST>", RequestClose = "</USER_REQUEST>";

    /// <summary>The transcript agy keeps for a conversation.</summary>
    public static string TranscriptPath(AgentDefinition agent, string conversationId) =>
        Path.Combine(agent.HistoryDirectory, "brain", conversationId, ".system_generated", "logs", "transcript.jsonl");

    /// <summary>Whether agy can resume the conversation: its ID is one, and its transcript is there.</summary>
    public static bool Exists(AgentDefinition agent, string conversationId) =>
        AgentLaunchBuilder.IsExactSessionId("agy", conversationId) && File.Exists(TranscriptPath(agent, conversationId));

    /// <summary>
    /// Every conversation history.jsonl names whose transcript is there, read again only when its fingerprint (the transcript's
    /// size and write time, and its history lines) differs from <paramref name="known"/>'s. A transcript over
    /// <paramref name="fullTextLimit"/> gives its first request alone, as a large Claude Code transcript does. IDs that are not
    /// agy's GUIDs are left out and named in <see cref="ImportedSessions.Unlisted"/>.
    /// </summary>
    public static ImportedSessions Read(AgentDefinition agent, Func<string, string?> known, long fullTextLimit = HistoryIndexer.DefaultFullTextLimit)
    {
        var history = Path.Combine(agent.HistoryDirectory, HistoryFile);
        if (!File.Exists(history)) return new([], 0);
        var imported = new List<(Conversation, string)>();
        var unlisted = new List<string>();
        var unchanged = 0;
        foreach (var lines in ReadHistory(ReadAllShared(history)).GroupBy(entry => entry.ConversationId, StringComparer.OrdinalIgnoreCase))
        {
            var id = lines.Key;
            if (!AgentLaunchBuilder.IsExactSessionId("agy", id)) { unlisted.Add(id); continue; }
            var transcript = new FileInfo(TranscriptPath(agent, id));
            if (!transcript.Exists) continue;
            var entries = lines.ToList();
            var fingerprint = string.Join(':', transcript.Length, transcript.LastWriteTimeUtc.Ticks, entries.Count, entries[^1].At.ToUnixTimeMilliseconds());
            if (known(id) == fingerprint) { unchanged++; continue; }
            var note = transcript.Length > fullTextLimit
                ? $"Transcript is {transcript.Length / 1048576.0:N1} MiB, above the {fullTextLimit / 1048576.0:N0} MiB full-text limit. Identity, timing and the first message were imported; its text is not searchable."
                : null;
            imported.Add((ReadConversation(agent, id, entries, transcript.FullName, includeText: note is null, note), fingerprint));
        }
        return new(imported, unchanged, unlisted);
    }

    /// <summary>
    /// The conversations begun in <paramref name="directory"/> since <paramref name="launchedAt"/>, for a new agy pane, which
    /// learns its conversation's ID only once agy has made one, with the first prompt: those history.jsonl names there since the
    /// launch whose brain folder was made since the launch too, so a conversation resumed in the folder is not taken for a new
    /// one. IDs in <paramref name="exclude"/> (other panes') are left out. Only the end of history.jsonl is read.
    /// </summary>
    public static IReadOnlyList<string> FindCreated(AgentDefinition agent, string directory, DateTimeOffset launchedAt, IReadOnlySet<string>? exclude = null)
    {
        var history = Path.Combine(agent.HistoryDirectory, HistoryFile);
        string tail;
        try
        {
            using var stream = new FileStream(history, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - CreatedTailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            tail = reader.ReadToEnd();
            if (start > 0 && tail.IndexOf('\n') is var first and >= 0) tail = tail[(first + 1)..];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
        var since = launchedAt.AddSeconds(-2);
        var found = new List<string>();
        foreach (var entry in ReadHistory(tail))
        {
            if (entry.At < since || entry.Workspace is null || !SameFolder(entry.Workspace, directory)) continue;
            if (!AgentLaunchBuilder.IsExactSessionId("agy", entry.ConversationId) || exclude?.Contains(entry.ConversationId) == true) continue;
            if (found.Contains(entry.ConversationId, StringComparer.OrdinalIgnoreCase)) continue;
            var brain = Path.Combine(agent.HistoryDirectory, "brain", entry.ConversationId);
            try { if (!Directory.Exists(brain) || Directory.GetCreationTimeUtc(brain) < since.UtcDateTime) continue; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            found.Add(entry.ConversationId);
        }
        return found;
    }

    /// <summary>The lines of history.jsonl text that name a conversation, in order; a line that is not a JSON object with an ID is skipped.</summary>
    public static IReadOnlyList<AgyHistoryEntry> ReadHistory(string text)
    {
        var entries = new List<AgyHistoryEntry>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                if (TranscriptReader.Text(row, "conversationId") is not { Length: > 0 } id) continue;
                var at = TranscriptReader.Property(row, "timestamp") is { ValueKind: JsonValueKind.Number } stamp && stamp.TryGetInt64(out var milliseconds)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : DateTimeOffset.MinValue;
                entries.Add(new(id, TranscriptReader.Text(row, "workspace"), at, TranscriptReader.Text(row, "display") ?? "", TranscriptReader.Text(row, "type") == "slash_command"));
            }
            catch (Exception exception) when (exception is JsonException or ArgumentOutOfRangeException) { }
        }
        return entries;
    }

    /// <summary>The request in a USER_INPUT's content: what is inside its &lt;USER_REQUEST&gt; tags, or the content when it has none.</summary>
    public static string Request(string content)
    {
        var open = content.IndexOf(RequestOpen, StringComparison.Ordinal);
        if (open < 0) return content.Trim();
        var start = open + RequestOpen.Length;
        var close = content.IndexOf(RequestClose, start, StringComparison.Ordinal);
        return (close < 0 ? content[start..] : content[start..close]).Trim();
    }

    private static Conversation ReadConversation(AgentDefinition agent, string id, IReadOnlyList<AgyHistoryEntry> entries, string transcript, bool includeText, string? note)
    {
        string? firstUser = null, firstMeaningful = null;
        DateTimeOffset? started = null, updated = null;
        void Seen(DateTimeOffset at)
        {
            if (at == DateTimeOffset.MinValue) return;
            if (started is null || at < started) started = at;
            if (updated is null || at > updated) updated = at;
        }
        var messages = new List<string>();
        using (var stream = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream))
        {
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonDocument document;
                // agy may be writing the last record as it is read.
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) when (reader.EndOfStream) { break; }
                using (document)
                {
                    var row = document.RootElement;
                    if (DateTimeOffset.TryParse(TranscriptReader.Text(row, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) Seen(at);
                    var type = TranscriptReader.Text(row, "type");
                    var content = TranscriptReader.Text(row, "content");
                    if (string.IsNullOrWhiteSpace(content) || type is not ("USER_INPUT" or "PLANNER_RESPONSE")) continue;
                    var user = type == "USER_INPUT";
                    var text = user ? Request(content) : content.Trim();
                    if (text.Length == 0) continue;
                    if (user)
                    {
                        firstUser ??= text;
                        if (firstMeaningful is null && ConversationTitles.IsMeaningful(text)) firstMeaningful = text;
                    }
                    if (includeText) messages.Add((user ? "You" : agent.Name) + "\n" + text);
                }
            }
        }
        foreach (var entry in entries) Seen(entry.At);
        // A transcript without its request yet (agy writes the history line first) is titled from the line as typed.
        var typed = entries.FirstOrDefault(entry => !entry.SlashCommand && entry.Display.Trim().Length > 0)?.Display.Trim();
        var title = ConversationTitles.Resolve(null, firstMeaningful ?? firstUser ?? typed);
        var fallback = new DateTimeOffset(File.GetLastWriteTimeUtc(transcript));
        var excerpt = firstMeaningful ?? firstUser ?? typed;
        var body = includeText ? string.Join("\n\n", messages)
            : excerpt is null ? "" : "You\n" + (excerpt.Length > TranscriptReader.ExcerptLength ? excerpt[..TranscriptReader.ExcerptLength] + "…" : excerpt);
        // The folder the conversation began in: a later resume elsewhere writes that folder on its own lines.
        var folder = entries.Select(entry => entry.Workspace).FirstOrDefault(workspace => !string.IsNullOrWhiteSpace(workspace));
        return new Conversation(agent.Id, id, title, folder, started ?? fallback, updated ?? fallback, Path.GetFullPath(transcript), agent.HistoryDirectory,
            body, TextIndexed: includeText, TextNote: note);
    }

    private static string ReadAllShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static bool SameFolder(string first, string second) => string.Equals(Normalize(first), Normalize(second), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }
}
