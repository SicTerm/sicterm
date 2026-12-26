using System.Globalization;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Hosts;

namespace Sic.Core.Sessions;

/// <summary>A Codex rollout as its first line identifies it: the session ID, the folder the session runs in, and when it started.</summary>
public sealed record CodexRollout(string SessionId, string Path, string? WorkingDirectory, DateTimeOffset StartedAt);

/// <summary>What a session's own record says of whether it is a given pane's: the pane's mark is there, another's is, or it cannot tell.</summary>
public enum SessionEvidence { Unknown, Ours, NotOurs }

/// <summary>
/// Finds the rollout Codex writes for a new interactive session. Nothing in the launch names the session: Codex creates
/// <c>sessions/YYYY/MM/DD/rollout-&lt;local time&gt;-&lt;id&gt;.jsonl</c> when the first message is sent, not when its interface
/// starts, with a <c>session_meta</c> record on the first line. A pane started without an ID learns it from that file: the
/// rollout of a session that started in the pane's folder at or after the launch.
/// </summary>
public static class CodexSessions
{
    /// <summary>Every rollout started in <paramref name="directory"/> at or after <paramref name="launchedAt"/> whose ID is not in <paramref name="exclude"/>.</summary>
    public static IReadOnlyList<CodexRollout> FindCreated(AgentDefinition agent, string directory, DateTimeOffset launchedAt, IReadOnlySet<string>? exclude = null) =>
        FindCreated(agent, directory, launchedAt, exclude, out _);

    /// <summary>
    /// As <see cref="FindCreated(AgentDefinition, string, DateTimeOffset, IReadOnlySet{string}?)"/>; <paramref name="complete"/> is
    /// false when the list may be missing a session: no sessions folder, a rollout written since the launch whose first line
    /// could not be read (one still being written, say), one begun since the launch that records no folder, or a home on another host,
    /// which is not looked at. An empty list is then no evidence that nothing began.
    /// </summary>
    public static IReadOnlyList<CodexRollout> FindCreated(AgentDefinition agent, string directory, DateTimeOffset launchedAt, IReadOnlySet<string>? exclude, out bool complete)
    {
        complete = agent.Host is null;
        if (!complete) return [];
        var root = System.IO.Path.Combine(agent.HistoryDirectory, "sessions");
        if (!Directory.Exists(root)) { complete = false; return []; }
        var found = new List<CodexRollout>();
        var folders = DayFolders(root, launchedAt, DateTimeOffset.UtcNow, out var spanned);
        if (!spanned) complete = false;
        foreach (var folder in folders)
        {
            // The listing carries each file's write time, so no file is stat'ed on its own (the poll runs every two seconds).
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("rollout-*.jsonl"))
            {
                // A rollout not written since the launch cannot be the new session's; this keeps the poll from reading every header.
                if (file.LastWriteTimeUtc < launchedAt.UtcDateTime.AddMinutes(-1)) continue;
                var rollout = ReadHeader(agent, file.FullName);
                if (rollout is null) { complete = false; continue; }
                if (rollout.StartedAt < launchedAt.AddSeconds(-2)) continue;
                // Begun since the launch with no folder recorded: it may be this pane's, so the list may be missing it.
                if (rollout.WorkingDirectory is null) { complete = false; continue; }
                if (!SameFolder(agent.Host, rollout.WorkingDirectory, directory) || exclude?.Contains(rollout.SessionId) == true) continue;
                found.Add(rollout);
            }
        }
        return found;
    }

    /// <summary>The session_meta record on a rollout's first line, or null when the file does not start with a usable one.</summary>
    public static CodexRollout? ReadHeader(AgentDefinition agent, string path)
    {
        if (agent.Host is not null) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string? line;
            while ((line = reader.ReadLine()) is not null && string.IsNullOrWhiteSpace(line)) { }
            if (line is null) return null;
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            if (TranscriptReader.Text(row, "type") != "session_meta") return null;
            var payload = TranscriptReader.Property(row, "payload");
            var id = TranscriptReader.Text(payload, "id") ?? TranscriptReader.Text(payload, "session_id");
            if (id is null || !AgentLaunchBuilder.IsExactSessionId(agent.ToolId, id)) return null;
            if (!DateTimeOffset.TryParse(TranscriptReader.Text(payload, "timestamp") ?? TranscriptReader.Text(row, "timestamp"),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started))
                started = new DateTimeOffset(File.GetCreationTimeUtc(path));
            return new CodexRollout(id, System.IO.Path.GetFullPath(path), TranscriptReader.Text(payload, "cwd"), started);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>
    /// Whether Codex has recorded anything in a session of this PC's at or after <paramref name="at"/>, by the records' own times: a file's is
    /// not up to date on Windows while Codex holds it open. A turn that a message from Codex's queue began is passed over, unless the user wrote in it:
    /// it runs in a session out of view too (<see cref="Teams.CodexWake"/>). False when that cannot be told.
    /// </summary>
    public static bool WrittenSince(string historyDirectory, string sessionId, DateTimeOffset at)
    {
        const int tail = 256 * 1024;
        if (!AgentLaunchBuilder.IsExactSessionId("codex", sessionId)) return false;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3 };
            foreach (var path in Directory.EnumerateFiles(System.IO.Path.Combine(historyDirectory, "sessions"), "rollout-*" + sessionId + ".jsonl", options))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // From the newest back to where the turn that holds the first record since began; with no beginning in what was read, it is the user's.
                var since = false;
                foreach (var line in Limits.AgentFiles.Tail(stream, tail).Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
                {
                    if (since && !line.Contains("\"task_started\"", StringComparison.Ordinal) && !line.Contains("\"UserMessage\"", StringComparison.Ordinal)) continue;
                    try
                    {
                        using var document = JsonDocument.Parse(line);
                        if (!DateTimeOffset.TryParse(TranscriptReader.Text(document.RootElement, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var written)) continue;
                        if (written < at && !since) return false;
                        since = true;
                        var payload = TranscriptReader.Property(document.RootElement, "payload");
                        if (TranscriptReader.Text(payload, "type") == "task_started")
                        {
                            if (TranscriptReader.Text(TranscriptReader.Property(payload, "turn_attribution"), "turn_trigger") != "queue") return true;
                            if (written < at) return false;
                            since = false;
                        }
                        else if (written >= at && TranscriptReader.Text(TranscriptReader.Property(payload, "item"), "type") == "UserMessage"
                            && Teams.CodexWake.IdOf(TranscriptReader.ReadText(TranscriptReader.Property(TranscriptReader.Property(payload, "item"), "content"))) is null) return true;
                    }
                    // The last one may still be being written, and the first be cut.
                    catch (JsonException) { }
                }
                if (since) return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>The key under which Codex records SicTerm's MCP server among a turn's tools.</summary>
    private const string SicTermTools = "mcp__sicterm";

    /// <summary>How many of a rollout's first lines are read for its first turn's record of its tools.</summary>
    private const int EvidenceLines = 64;

    /// <summary>
    /// Whether the rollout at <paramref name="path"/> is the session of the lead pane whose launch mark is <paramref name="mark"/>
    /// (<see cref="Teams.TeamSkill.Marked"/>). Codex records, at a session's first turn (a world_state record), each MCP server's
    /// instructions cut to their first words, among them SicTerm's rules, which carry the mark of the pane they were given to.
    /// <see cref="SessionEvidence.Ours"/> when they hold <paramref name="mark"/>; <see cref="SessionEvidence.NotOurs"/> only when
    /// they hold another pane's mark; <see cref="SessionEvidence.Unknown"/> when the rollout records no tools yet, lists them with
    /// no SicTerm server (a record that leaves a server out, as one begun with /new may, says nothing of whose it is), or SicTerm's
    /// rules without any mark (a SicTerm that gave none). For a pane with no mark, too, only another lead's mark is evidence.
    /// </summary>
    public static SessionEvidence LeadEvidenceOf(string path, string? mark)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            for (var count = 0; count < EvidenceLines && reader.ReadLine() is { } line; count++)
            {
                if (!line.Contains("\"world_state\"", StringComparison.Ordinal)) continue;
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using (document)
                {
                    var tools = TranscriptReader.Property(TranscriptReader.Property(TranscriptReader.Property(document.RootElement, "payload"), "state"), "tools");
                    if (tools.ValueKind != JsonValueKind.Object) continue;
                    return EvidenceOf(TranscriptReader.Text(tools, SicTermTools), mark);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return SessionEvidence.Unknown;
    }

    /// <summary>A complete launch mark as SicTerm writes it (<see cref="Teams.TeamSkill.NewMark"/>), in its brackets.</summary>
    private static readonly System.Text.RegularExpressions.Regex WholeMark = new(@"\[sic-[abcdefghjkmnpqrstuvwxyz23456789]{12}\]",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// <see cref="LeadEvidenceOf"/> more strictly: only a root record whose type is exactly world_state is read, a
    /// line that names world_state but does not parse is unknown (never skipped for a later one), and the rules must hold a
    /// complete mark (a fragment of one is unknown, not another pane's).
    /// </summary>
    public static SessionEvidence StrictLeadEvidenceOf(string path, string mark)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            for (var count = 0; count < EvidenceLines && reader.ReadLine() is { } line; count++)
            {
                if (!line.Contains("world_state", StringComparison.Ordinal)) continue;
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { return SessionEvidence.Unknown; }
                using (document)
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object || TranscriptReader.Text(document.RootElement, "type") != "world_state") continue;
                    var tools = TranscriptReader.Property(TranscriptReader.Property(TranscriptReader.Property(document.RootElement, "payload"), "state"), "tools");
                    if (tools.ValueKind != JsonValueKind.Object) return SessionEvidence.Unknown;
                    var rules = TranscriptReader.Text(tools, SicTermTools);
                    if (rules is null) return SessionEvidence.Unknown;
                    var marks = WholeMark.Matches(rules).Select(match => match.Value).Distinct(StringComparer.Ordinal).ToList();
                    if (marks.Count == 0) return SessionEvidence.Unknown;
                    if (marks.Count > 1) return SessionEvidence.Unknown;
                    return marks[0] == "[" + mark + "]" ? SessionEvidence.Ours : SessionEvidence.NotOurs;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return SessionEvidence.Unknown;
    }

    /// <summary>The longest span since a launch that <see cref="FindCreated(AgentDefinition, string, DateTimeOffset, IReadOnlySet{string}?, out bool)"/> looks through.</summary>
    public static readonly TimeSpan DiscoveryDays = TimeSpan.FromDays(30);

    /// <summary>
    /// What a session's record of SicTerm's rules (null: no SicTerm server among its tools) says of the pane marked
    /// <paramref name="mark"/>. A missing record is no evidence either way: only another pane's mark is NotOurs.
    /// </summary>
    internal static SessionEvidence EvidenceOf(string? rules, string? mark)
    {
        var marked = rules?.Contains("[sic-", StringComparison.Ordinal) == true;
        if (mark is not { Length: > 0 }) return marked ? SessionEvidence.NotOurs : SessionEvidence.Unknown;
        if (rules is null) return SessionEvidence.Unknown;
        if (rules.Contains("[" + mark + "]", StringComparison.Ordinal)) return SessionEvidence.Ours;
        return marked ? SessionEvidence.NotOurs : SessionEvidence.Unknown;
    }

    /// <summary>The most calendar dates <see cref="DayFolders"/> looks through: <see cref="DiscoveryDays"/> plus the local and UTC dates either side.</summary>
    public const int MaxDayFolders = 33;

    /// <summary>
    /// Codex names the day folder by date; every local and UTC date from the launch until <paramref name="now"/> is tried, oldest
    /// first. <paramref name="spanned"/> is false when the span has more dates than <see cref="MaxDayFolders"/>: the newest are then
    /// the ones looked through, and the list is not complete.
    /// </summary>
    internal static List<string> DayFolders(string root, DateTimeOffset launchedAt, DateTimeOffset now, out bool spanned)
    {
        var first = new[] { launchedAt.UtcDateTime.Date, launchedAt.LocalDateTime.Date }.Min();
        var last = new[] { now.UtcDateTime.Date, now.LocalDateTime.Date }.Max();
        spanned = (last - first).TotalDays < MaxDayFolders;
        if (!spanned) first = last.AddDays(1 - MaxDayFolders);
        var folders = new List<string>();
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            var folder = System.IO.Path.Combine(root, day.ToString("yyyy", CultureInfo.InvariantCulture), day.ToString("MM", CultureInfo.InvariantCulture), day.ToString("dd", CultureInfo.InvariantCulture));
            if (Directory.Exists(folder)) folders.Add(folder);
        }
        return folders;
    }

    private static bool SameFolder(HostTarget? host, string first, string second) => host is not null ? FolderIdentity.Same(host, first, second)
        : string.Equals(Normalize(first), Normalize(second), LocalPaths.Comparison);

    private static string Normalize(string path)
    {
        try { return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }
}
