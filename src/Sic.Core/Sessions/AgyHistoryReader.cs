using System.Globalization;
using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Hosts;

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
    /// <summary>How far before the launch a new conversation is looked for (<see cref="FindCreated(AgentDefinition, string, DateTimeOffset, IReadOnlySet{string}?)"/>).</summary>
    internal static readonly TimeSpan Before = TimeSpan.FromSeconds(2);
    private const string RequestOpen = "<USER_REQUEST>", RequestClose = "</USER_REQUEST>";

    /// <summary>The transcript agy keeps for a conversation.</summary>
    public static string TranscriptPath(AgentDefinition agent, string conversationId) =>
        Path.Combine(agent.HistoryDirectory, "brain", conversationId, ".system_generated", "logs", "transcript.jsonl");

    /// <summary>Whether agy can resume the conversation: its ID is one, and its transcript is there.</summary>
    public static bool Exists(AgentDefinition agent, string conversationId) =>
        agent.Host is null && AgentLaunchBuilder.IsExactSessionId("agy", conversationId) && File.Exists(TranscriptPath(agent, conversationId));

    /// <summary>
    /// Every conversation history.jsonl names whose transcript is there, read again only when its fingerprint (the transcript's
    /// size and write time, its history lines, and the title agy gave it, <see cref="ReadSummaryTitles"/>) differs from
    /// <paramref name="known"/>'s. A conversation agy titled is listed under that title; one it has not titled yet, under its
    /// first request (Conversation.TitleFromPrompt). A transcript over
    /// <paramref name="fullTextLimit"/> gives its first request alone, as a large Claude Code transcript does. IDs that are not
    /// agy's GUIDs are left out and named in <see cref="ImportedSessions.Unlisted"/>, and transcripts that could not be read in
    /// <see cref="ImportedSessions.Failed"/>; a transcript's damaged lines are passed over.
    /// </summary>
    public static ImportedSessions Read(AgentDefinition agent, Func<string, string?> known, long fullTextLimit = HistoryIndexer.DefaultFullTextLimit)
    {
        if (agent.Host is not null) return new([], 0);
        var history = Path.Combine(agent.HistoryDirectory, HistoryFile);
        if (!File.Exists(history)) return new([], 0);
        var imported = new List<(Conversation, string)>();
        var unlisted = new List<string>();
        var failed = new List<(string, Exception)>();
        var unchanged = 0;
        var summaries = ReadSummaryTitles(agent);
        foreach (var lines in ReadHistory(ReadAllShared(history)).GroupBy(entry => entry.ConversationId, StringComparer.OrdinalIgnoreCase))
        {
            var id = lines.Key;
            if (!AgentLaunchBuilder.IsExactSessionId("agy", id)) { unlisted.Add(id); continue; }
            var transcript = new FileInfo(TranscriptPath(agent, id));
            if (!transcript.Exists) continue;
            var entries = lines.ToList();
            var summary = summaries.GetValueOrDefault(id) ?? ReadAnnotationTitle(agent, id);
            // The title agy gave is part of the fingerprint by its value, so a conversation it names after its import is read again.
            var fingerprint = string.Join(':', transcript.Length, transcript.LastWriteTimeUtc.Ticks, entries.Count, entries[^1].At.ToUnixTimeMilliseconds(), summary ?? "");
            if (known(id) == fingerprint) { unchanged++; continue; }
            var note = transcript.Length > fullTextLimit
                ? $"Transcript is {transcript.Length / 1048576.0:N1} MiB, above the {fullTextLimit / 1048576.0:N0} MiB full-text limit. Identity, timing and the first message were imported; its text is not searchable."
                : null;
            // One transcript that cannot be read keeps none of the others from being listed.
            try { imported.Add((ReadConversation(agent, id, entries, transcript.FullName, includeText: note is null, note, summary), fingerprint)); }
            catch (Exception exception) when (HistoryReader.IsSourceError(exception)) { failed.Add((transcript.FullName, exception)); }
        }
        return new(imported, unchanged, unlisted, failed);
    }

    /// <summary>
    /// What agy holds, for the removed-in-agent mark (<see cref="HistoryScan"/>): a conversation is held while its brain folder is
    /// listed and its transcript is there or cannot be shown to be gone, as <see cref="Exists"/> resumes it. No history.jsonl or no
    /// brain folder is <see cref="ScanCompleteness.Unavailable"/>; a history.jsonl or brain folder reached through a link (itself or a
    /// folder above it, <see cref="HistoryScan.RedirectedAt"/>), or a brain folder that cannot be listed in full or holds more than
    /// <see cref="HistoryScan.EntryLimit"/> entries, is <see cref="ScanCompleteness.Incomplete"/>. A conversation whose transcript is
    /// reached through a link is held.
    /// </summary>
    public static HistoryScan Scan(AgentDefinition agent)
    {
        if (HistoryScan.Elsewhere(agent) is { } elsewhere) return elsewhere;
        var history = Path.Combine(agent.HistoryDirectory, HistoryFile);
        var brain = Path.Combine(agent.HistoryDirectory, "brain");
        try
        {
            if (!File.Exists(history)) return HistoryScan.Unavailable(history + " is not there.");
            if (!Directory.Exists(brain)) return HistoryScan.Unavailable(brain + " is not there.");
            if ((HistoryScan.Redirected(history) ?? HistoryScan.Redirected(brain)) is { } redirected) return redirected;
            if (HistoryScan.ListUpTo(brain, HistoryScan.Limit) is not { } entries) return HistoryScan.Incomplete(brain + " holds more than " + HistoryScan.Limit + " entries.");
            var folders = entries.Select(entry => entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // A listed folder whose transcript is not seen is held unless its absence is shown by a listing (a file refused reads as not
            // there), and unless the way to it passes through a link (the conversation's folder a junction retargeted, say).
            bool Holds(string id) => folders.Contains(id)
                && (!AgentLaunchBuilder.IsExactSessionId("agy", id) || File.Exists(TranscriptPath(agent, id)) || HistoryScan.RedirectedAt(TranscriptPath(agent, id)) is not null
                    || !GrokHistoryReader.KnownAbsent(TranscriptPath(agent, id)));
            return HistoryScan.Complete((id, _) => Holds(id), !folders.Any(id => AgentLaunchBuilder.IsExactSessionId("agy", id) && Holds(id)));
        }
        catch (Exception exception) when (HistoryScan.IsScanFailure(exception)) { return HistoryScan.Incomplete(exception.Message); }
    }

    /// <summary>The database where agy keeps each conversation's summary, with the title it gives the conversation.</summary>
    public const string SummariesFile = "conversation_summaries.db";

    /// <summary>
    /// The titles agy gave its conversations, by ID, from <see cref="SummariesFile"/> (conversation_summaries: conversation_id,
    /// title; read from agy 1.5.30, December 19, 2026). agy titles a conversation a few seconds after its first request, in Title
    /// Case, kept as written; its background helpers stay untitled. Read only, with a short wait for agy's lock: a database that
    /// is missing, locked, unreadable or of another shape gives none, and each conversation falls back to its annotation file and
    /// then to its first request.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReadSummaryTitles(AgentDefinition agent)
    {
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (agent.Host is not null) return titles;
        var path = Path.Combine(agent.HistoryDirectory, SummariesFile);
        if (!File.Exists(path)) return titles;
        try
        {
            using var connection = SqliteHistory.OpenReadOnly(path, timeoutSeconds: 1);
            var columns = SqliteHistory.Columns(connection, "conversation_summaries");
            if (!columns.Contains("conversation_id") || !columns.Contains("title")) return titles;
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT conversation_id, title FROM conversation_summaries WHERE title <> ''";
            using var rows = query.ExecuteReader();
            while (rows.Read())
            {
                if (rows.IsDBNull(0) || rows.IsDBNull(1) || rows.GetValue(0) is not string id || rows.GetValue(1) is not string title) continue;
                if (Clean(title) is { } clean) titles[id] = clean;
            }
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException) { titles.Clear(); }
        return titles;
    }

    /// <summary>
    /// The title in agy's annotation file for a conversation (annotations\&lt;id&gt;.pbtxt, a text-format record whose
    /// <c>title:"…"</c> field agy writes beside the summaries database), or null when there is none or it cannot be read.
    /// </summary>
    public static string? ReadAnnotationTitle(AgentDefinition agent, string conversationId)
    {
        if (agent.Host is not null || !AgentLaunchBuilder.IsExactSessionId("agy", conversationId)) return null;
        var path = Path.Combine(agent.HistoryDirectory, "annotations", conversationId + ".pbtxt");
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024) return null;
            return AnnotationTitle(ReadAllShared(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The <c>title</c> field of a text-format record, its escapes read (\" \\ \n \t \r, octal and \x bytes as UTF-8); null when it has none.</summary>
    public static string? AnnotationTitle(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text, @"(?:^|[\s{])title\s*:\s*""((?:[^""\\\r\n]|\\.)*)""");
        if (!match.Success) return null;
        var raw = match.Groups[1].Value;
        var result = new StringBuilder(raw.Length);
        // Escaped bytes are gathered and read as UTF-8 together, since one character may take several.
        var bytes = new List<byte>();
        void Flush()
        {
            if (bytes.Count == 0) return;
            result.Append(Encoding.UTF8.GetString(bytes.ToArray()));
            bytes.Clear();
        }
        for (var index = 0; index < raw.Length; index++)
        {
            var character = raw[index];
            if (character != '\\' || index + 1 >= raw.Length) { Flush(); result.Append(character); continue; }
            var next = raw[++index];
            switch (next)
            {
                case >= '0' and <= '7':
                    var octal = 0;
                    for (var digits = 0; digits < 3 && index < raw.Length && raw[index] is >= '0' and <= '7'; digits++, index++) octal = octal * 8 + (raw[index] - '0');
                    index--;
                    bytes.Add((byte)octal);
                    break;
                case 'x' when index + 2 < raw.Length && byte.TryParse(raw.AsSpan(index + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex):
                    bytes.Add(hex);
                    index += 2;
                    break;
                default:
                    Flush();
                    result.Append(next switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => next });
                    break;
            }
        }
        Flush();
        return Clean(result.ToString());
    }

    /// <summary>A title as agy wrote it, trimmed; null when it is blank or not one line.</summary>
    private static string? Clean(string title) => title.Trim() is { Length: > 0 } trimmed && !trimmed.Any(char.IsControl) ? trimmed : null;

    /// <summary>
    /// The conversations begun in <paramref name="directory"/> since <paramref name="launchedAt"/>, for a new agy pane, which
    /// learns its conversation's ID only once agy has made one, with the first prompt: those history.jsonl names there since the
    /// launch whose brain folder was made since the launch too, so a conversation resumed in the folder is not taken for a new
    /// one. IDs in <paramref name="exclude"/> (other panes') are left out. Only the end of history.jsonl is read.
    /// </summary>
    public static IReadOnlyList<string> FindCreated(AgentDefinition agent, string directory, DateTimeOffset launchedAt, IReadOnlySet<string>? exclude = null) =>
        FindCreated(agent, directory, launchedAt, exclude, out _);

    /// <summary>
    /// As <see cref="FindCreated(AgentDefinition, string, DateTimeOffset, IReadOnlySet{string}?)"/>; <paramref name="complete"/> is
    /// false when the list may be missing a conversation: history.jsonl could not be read, or a conversation named there since the
    /// launch has a brain folder that is missing or unreadable, so whether it is new is unknown, or a record that cannot be read
    /// may be from since the launch.
    /// </summary>
    public static IReadOnlyList<string> FindCreated(AgentDefinition agent, string directory, DateTimeOffset launchedAt, IReadOnlySet<string>? exclude, out bool complete)
    {
        complete = agent.Host is null;
        if (!complete) return [];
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { complete = false; return []; }
        var since = launchedAt - Before;
        var found = new List<string>();
        var entries = ReadHistory(tail, since, out var unreadableSince);
        if (unreadableSince) complete = false;
        foreach (var entry in entries)
        {
            if (entry.At < since || entry.Workspace is null || !SameFolder(agent.Host, entry.Workspace, directory)) continue;
            if (!AgentLaunchBuilder.IsExactSessionId("agy", entry.ConversationId) || exclude?.Contains(entry.ConversationId) == true) continue;
            if (found.Contains(entry.ConversationId, StringComparer.OrdinalIgnoreCase)) continue;
            var brain = Path.Combine(agent.HistoryDirectory, "brain", entry.ConversationId);
            try
            {
                if (!Directory.Exists(brain)) { complete = false; continue; }
                if (Directory.GetCreationTimeUtc(brain) < since.UtcDateTime) continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { complete = false; continue; }
            found.Add(entry.ConversationId);
        }
        return found;
    }

    /// <summary>The key under which SicTerm's ls gives a lead pane its launch mark (Teams.TeamSkill.NewMark).</summary>
    public const string LeadMarkKey = "lead_mark";

    private static readonly System.Text.RegularExpressions.Regex LeadMarkPattern =
        new("^sic-[a-z0-9]{12}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether the conversation <paramref name="conversationId"/> is the lead pane's whose launch mark is <paramref name="mark"/>.
    /// agy keeps no record of the MCP server instructions per conversation, but its full transcript
    /// (brain\&lt;id&gt;\.system_generated\logs\transcript_full.jsonl) records each model step's tool calls, then each call's
    /// output, in the calls' order, as a model step of its own (<c>GENERIC</c>; agy 1.5 gives a call no id), and SicTerm's ls gives
    /// a lead its pane's mark (<see cref="LeadMarkKey"/>). A mark counts only from the output of an actual ls call to SicTerm's
    /// server, matched to that call by its place, whose JSON holds a valid pane name and a valid mark: text the model, a command or
    /// the user wrote that merely looks like ls's answer is no evidence. <see cref="SessionEvidence.Ours"/> when the newest such
    /// mark is <paramref name="mark"/> and its pane is <paramref name="paneId"/> (the lead pane's own id, as ls names it after its
    /// host), <see cref="SessionEvidence.NotOurs"/> when it names another mark or pane, and <see cref="SessionEvidence.Unknown"/>
    /// before the conversation has called ls, or when the transcript cannot be read.
    /// </summary>
    public static SessionEvidence LeadEvidenceOf(AgentDefinition agent, string conversationId, string? mark, string? paneId)
    {
        if (agent.Host is not null || !AgentLaunchBuilder.IsExactSessionId("agy", conversationId)) return SessionEvidence.Unknown;
        var path = Path.Combine(agent.HistoryDirectory, "brain", conversationId, ".system_generated", "logs", "transcript_full.jsonl");
        var marks = new LeadMarks();
        try
        {
            if (!File.Exists(path)) return SessionEvidence.Unknown;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line) marks.Take(line);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return SessionEvidence.Unknown; }
        return marks.Of(mark, paneId);
    }

    /// <summary>What <see cref="LeadEvidenceOf"/> goes by, taken in line by line, so that it can be kept while a transcript stays as it was read (<see cref="Sic.Core.Teams.AgyLeadMarks"/>).</summary>
    internal sealed class LeadMarks
    {
        private (string Pane, string Mark)? _newest;
        /// <summary>The newest model step's tool calls whose outputs have not come yet, in order: whether each is SicTerm's ls.</summary>
        private readonly Queue<bool> _pending = new();

        public void Take(string line)
        {
            // With no call waiting on its output, only a step that calls tools matters.
            if (_pending.Count == 0 && !line.Contains("\"tool_calls\"", StringComparison.Ordinal)) return;
            try
            {
                using var document = JsonDocument.Parse(line);
                var step = document.RootElement;
                var source = TranscriptReader.Text(step, "source");
                var type = TranscriptReader.Text(step, "type");
                if (source == "MODEL" && type == "GENERIC")
                {
                    if (_pending.Count > 0 && _pending.Dequeue() && LsMark(TranscriptReader.Text(step, "content")) is { } found) _newest = found;
                    return;
                }
                // Any other step ends the outputs of the calls before it.
                _pending.Clear();
                if (source == "MODEL" && type == "PLANNER_RESPONSE" && step.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    foreach (var call in calls.EnumerateArray()) _pending.Enqueue(IsSicTermLs(call));
            }
            catch (JsonException) { _pending.Clear(); }
        }

        public SessionEvidence Of(string? mark, string? paneId) => _newest is not { } said ? SessionEvidence.Unknown
            : mark is { Length: > 0 } && paneId is { Length: > 0 } && said.Mark == mark && string.Equals(said.Pane, paneId, StringComparison.OrdinalIgnoreCase)
                ? SessionEvidence.Ours : SessionEvidence.NotOurs;
    }

    /// <summary>
    /// The names agy gives the server SicTerm's plugin adds (<see cref="Sic.Core.Teams.AgyPlugin"/>): the plugin's name, then the
    /// server's, joined by an underscore. Only these count; another server that merely has SicTerm in its name is not SicTerm's.
    /// </summary>
    private static readonly string[] SicTermServers = [Sic.Core.Teams.AgyPlugin.Name + "_" + Sic.Core.Teams.AgyPlugin.Name];

    /// <summary>Whether an agy tool call is a call of SicTerm's ls (call_mcp_tool, to SicTerm's own server).</summary>
    private static bool IsSicTermLs(JsonElement call) =>
        call.ValueKind == JsonValueKind.Object && TranscriptReader.Text(call, "name") == "call_mcp_tool"
        && call.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object
        && TranscriptReader.Text(args, "ToolName") == "ls"
        && TranscriptReader.Text(args, "ServerName") is { } server && SicTermServers.Contains(server, StringComparer.Ordinal);

    /// <summary>
    /// The pane and mark in an ls call's output as agy records it: its header lines (Created At, Completed At, Duration), then
    /// ls's JSON object and nothing else, with a valid pane name and a valid mark. Null for anything else.
    /// </summary>
    private static (string Pane, string Mark)? LsMark(string? content)
    {
        if (content is null) return null;
        var rest = content.AsSpan().TrimStart();
        while (rest.Length > 0 && rest[0] != '{')
        {
            var end = rest.IndexOf('\n');
            var header = (end < 0 ? rest : rest[..end]).Trim();
            if (!(header.StartsWith("Created At:", StringComparison.Ordinal) || header.StartsWith("Completed At:", StringComparison.Ordinal)
                || header.StartsWith("Duration:", StringComparison.Ordinal)) || end < 0) return null;
            rest = rest[(end + 1)..].TrimStart();
        }
        if (rest.Length == 0) return null;
        try
        {
            using var json = JsonDocument.Parse(rest.ToString());
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !Sic.Core.Teams.TeamIds.TryParsePane(TranscriptReader.Text(root, "pane"), out _, out var pane)) return null;
            return TranscriptReader.Text(root, LeadMarkKey) is { } found && LeadMarkPattern.IsMatch(found) ? (pane, found) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The lines of history.jsonl text that name a conversation, in order; a line that is not a JSON object with an ID is skipped.</summary>
    public static IReadOnlyList<AgyHistoryEntry> ReadHistory(string text) => ReadHistory(text, DateTimeOffset.MinValue, out _);

    /// <summary>
    /// As <see cref="ReadHistory(string)"/>; <paramref name="unreadableSince"/> is true when a line that is not JSON, or a record
    /// with an ID but no usable time, has no record from before <paramref name="since"/> after it. history.jsonl is written in
    /// order, so such a line may be a record from <paramref name="since"/> on.
    /// </summary>
    private static IReadOnlyList<AgyHistoryEntry> ReadHistory(string text, DateTimeOffset since, out bool unreadableSince)
    {
        unreadableSince = false;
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
                if (at == DateTimeOffset.MinValue) unreadableSince = true;
                else if (at < since) unreadableSince = false;
                entries.Add(new(id, TranscriptReader.Text(row, "workspace"), at, TranscriptReader.Text(row, "display") ?? "", TranscriptReader.Text(row, "type") == "slash_command"));
            }
            catch (Exception exception) when (exception is JsonException or ArgumentOutOfRangeException) { unreadableSince = true; }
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

    private static Conversation ReadConversation(AgentDefinition agent, string id, IReadOnlyList<AgyHistoryEntry> entries, string transcript, bool includeText, string? note, string? summary)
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
        bool valid = false, damaged = false;
        using (var stream = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream))
        {
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                // A damaged line is passed over; agy may be writing the last one as it is read.
                var document = TranscriptReader.ParseLine(line);
                if (document is null) { damaged |= !TranscriptReader.IsUnfinished(line, reader.EndOfStream); continue; }
                using (document)
                {
                    valid = true;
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
        // One with nothing in it yet is a conversation just begun.
        if (damaged && !valid) throw new DamagedTranscriptException("The transcript holds no record that can be read.");
        foreach (var entry in entries) Seen(entry.At);
        // A transcript without its request yet (agy writes the history line first) is titled from the line as typed.
        var typed = entries.FirstOrDefault(entry => !entry.SlashCommand && entry.Display.Trim().Length > 0)?.Display.Trim();
        // The title agy gave the conversation (its summaries database or annotation file), else one made from the first request.
        var (title, fromPrompt) = ConversationTitles.FromSource(summary, ConversationTitles.TitleSource(firstUser, firstMeaningful) ?? typed, null);
        var fallback = new DateTimeOffset(File.GetLastWriteTimeUtc(transcript));
        var excerpt = firstMeaningful ?? firstUser ?? typed;
        var body = includeText ? string.Join("\n\n", messages)
            : excerpt is null ? "" : "You\n" + (excerpt.Length > TranscriptReader.ExcerptLength ? excerpt[..TranscriptReader.ExcerptLength] + "…" : excerpt);
        // The folder the conversation began in: a later resume elsewhere writes that folder on its own lines.
        var folder = entries.Select(entry => entry.Workspace).FirstOrDefault(workspace => !string.IsNullOrWhiteSpace(workspace));
        return new Conversation(agent.Id, id, title, folder, started ?? fallback, updated ?? fallback, Path.GetFullPath(transcript), agent.HistoryDirectory,
            body, TextIndexed: includeText, TextNote: note, TitleFromPrompt: fromPrompt);
    }

    private static string ReadAllShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static bool SameFolder(HostTarget? host, string first, string second) => host is not null ? FolderIdentity.Same(host, first, second)
        : string.Equals(Normalize(first), Normalize(second), LocalPaths.Comparison);

    private static string Normalize(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }
}
