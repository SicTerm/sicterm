using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Limits;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>An agent's message, read from its own transcript, with when it was written and the model that wrote it.</summary>
public sealed record TranscriptMessage(string Role, string Text, DateTimeOffset? At, string? Model)
{
    internal bool IsUserPrompt { get; init; } = Role == "user";
    /// <summary>Read by a helper of an earlier SicTerm, which says none of what follows: whether it is the user's own request, or a last word, is not known.</summary>
    internal bool Unmarked { get; init; }
    internal AgyPromptPosition? PromptPosition { get; init; }
    /// <summary>Dated as the user submitted it, whatever the agent was doing then.</summary>
    internal bool Submitted { get; init; }
    /// <summary>
    /// The record begins a turn of the agent's: a request typed to it, or work something other than its lead handed it (a
    /// background task's notice, another conversation's message). Read by <see cref="TranscriptTail.MarkedReply"/>.
    /// </summary>
    internal bool StartsTurn { get; init; }
    /// <summary>The agent's own record of a turn's end (Codex's task_complete), with its final words or none.</summary>
    internal bool EndsTurn { get; init; }
    /// <summary>For such an end, what the turn failed on (<see cref="TurnFailure"/>); null when it did not.</summary>
    internal string? Failure { get; init; }
    /// <summary>The turn was cut off before its end (Claude Code's interrupt line, Codex's turn_aborted).</summary>
    internal bool Aborts { get; init; }
    /// <summary>
    /// The agent calls a tool here (Claude Code: a tool_use block, or a message whose stop reason is tool_use): the turn goes on,
    /// so words with it, or before it, are progress, not the reply.
    /// </summary>
    internal bool UsesTool { get; init; }
    /// <summary>
    /// By the agent's own record the turn went no further than this: the last step of an answer that calls no tool, or Claude Code's note that
    /// its Stop hooks ran or how long the turn took, which has no words of its own. Read by <see cref="TranscriptTail.Rejoin"/> alone.
    /// </summary>
    internal bool Final { get; init; }
    /// <summary>Something the user did there that asks the agent for nothing: a command of Claude Code's own. For <see cref="TranscriptTail.Rejoin"/> alone, as the next two.</summary>
    internal bool ByHand { get; init; }
    /// <summary>Claude Code ran a task it had set for a time: what ends after that is the end of other work.</summary>
    internal bool OtherWork { get; init; }
    /// <summary>Claude Code compacted the conversation here, as it often does in the middle of a long turn: an end proves nothing until the agent has said something again.</summary>
    internal bool Compacted { get; init; }
    /// <summary>What is written here cannot be read. With <see cref="ByHand"/>, it may be something of the user's.</summary>
    internal bool Damaged { get; init; }
    /// <summary>Where the transcript stood once this record was written, as <see cref="TranscriptTail.Position"/> counts it; null when it was read without that.</summary>
    internal long? End { get; init; }
}

/// <summary>
/// What a sub-agent's turn waits for, taken as SicTerm submits the lead's message: the marker that message carries (its brief's
/// or follow-up file's nonce, or the reference in a typed line; new for every message) and where the transcript stood just before
/// it was sent (<see cref="Baseline"/>: the file's length in bytes for Claude Code, Codex and Antigravity, the newest row's seq or
/// id for OpenCode, the number of turns for Grok). 0 when the transcript was not known yet: the marker alone then keeps
/// every earlier request out, as none can carry a marker made for this one. Only a reply to the request that carries the marker,
/// found after the baseline, ends the turn (<see cref="TranscriptTail.MarkedReply"/>). <see cref="Stamp"/>: for a file, when it
/// was created (<see cref="TranscriptTail.Stamp"/>), so a file replaced since is read from its start, not from the old one's length.
/// </summary>
public sealed record TurnExpectation(string Marker, long Baseline = 0, long? Stamp = null);

/// <summary>
/// The agent's answer to one marked request, as its transcript shows it (<see cref="TranscriptTail.MarkedReply"/>): the request
/// is there, and <see cref="Reply"/> is its last reply so far, null while there is none. <see cref="Closed"/>: the agent's own
/// record ends that turn, or a later turn has begun, so the reply is final whatever the agent reports next. <see cref="Aborted"/>:
/// the turn was cut off, and has no reply of its own. <see cref="Superseded"/>: closed by a later turn's start with no reply of
/// its own, so anything after that start (a usage-limit stop among it) is the later turn's. <see cref="LaterAt"/>: when a later
/// turn's start closed it, that start's time, if the transcript records one: a usage-limit stop the hook reported before then
/// was this turn's.
/// </summary>
public sealed record MarkedTurn(string? Reply = null, string? Model = null, DateTimeOffset? At = null, bool Closed = false, bool Aborted = false, bool Superseded = false,
    DateTimeOffset? LaterAt = null)
{
    /// <summary>Where the transcript stood with the last record of this turn in it, and nothing later; null when that is not known.</summary>
    public ChildStand? End { get; init; }
    /// <summary>What the turn failed on, by the agent's own record of its end (<see cref="TurnFailure"/>).</summary>
    public string? Failure { get; init; }
    /// <summary>The user asked something after this request. Said by <see cref="TranscriptTail.ConsultReply"/> alone, and to nobody else.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AskedSince { get; init; }
}

/// <summary>
/// What a sub-agent's transcript shows after one marked request once the user took it over and handed it back
/// (<see cref="ChildTurns.ReadTakeover"/>): the requests matched to keyboard submissions after that one (<see cref="UserMessages"/>; an
/// answer to the agent's own question is none), and the sub-agent's newest reply. <see cref="Closed"/>: the work after the newest
/// request (or after the marked one, when the user typed none) has ended by the transcript's own record, was cut off, or was
/// followed by work the agent began on its own. <see cref="Reply"/>: that work's last reply; once it is closed with none, the
/// newest reply before it. <see cref="LastRequestAt"/>: when the newest request was written.
/// </summary>
public sealed record HandBackTurn(IReadOnlyList<TranscriptMessage> Requests, string? Reply, string? Model, bool Closed, DateTimeOffset? LastRequestAt)
{
    public IReadOnlyList<string> UserMessages => [.. Requests.Select(record => record.Text)];
    /// <summary>Where the transcript stood with the last record of that work in it, and nothing later; null when that is not known.</summary>
    public ChildStand? End { get; init; }
    /// <summary>What the newest of that work failed on (<see cref="TurnFailure"/>).</summary>
    public string? Failure { get; init; }
}

/// <summary>One read of a reopened turn's transcript: the marked request's answer and what followed it (<see cref="TranscriptTail.AfterTakeover"/>).</summary>
public sealed record HandBackRead(MarkedTurn Marked, HandBackTurn HandedBack);

/// <summary>A read of what the agent wrote after a position (<see cref="TranscriptTail.AfterPosition"/>): its newest reply, or null when there is none.</summary>
public sealed record SelfRead(TranscriptMessage? Reply)
{
    /// <summary>What the newest of that work failed on (<see cref="TurnFailure"/>).</summary>
    public string? Failure { get; init; }
    /// <summary>Whether what failed also began after that position.</summary>
    public bool Began { get; init; }
}

/// <summary>
/// Where a sub-agent's transcript is: a file the agent writes (Claude Code, Codex, Antigravity), or a session in the SQLite
/// database it keeps its history in (OpenCode's opencode.db), named by <paramref name="SessionId"/>.
/// </summary>
public sealed record TranscriptSource(string Path, string? SessionId = null)
{
    /// <summary>The conversation the transcript is of, for one of <paramref name="tool"/>'s: by its database's session, or by the name its agent gives the file or its folder. Null when that says none.</summary>
    public string? SessionOf(string tool) => (SessionId ?? tool switch
    {
        "claude" => System.IO.Path.GetFileNameWithoutExtension(Path),
        "codex" => CodexSessionIndex.SessionIdOf(Path),
        // brain\<id>\.system_generated\logs\transcript_full.jsonl
        "agy" => System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(Path)))),
        _ => null
    }) is { } id && Agents.AgentLaunchBuilder.IsExactSessionId(tool, id) ? id : null;
}

/// <summary>Byte position in one generation of an Antigravity transcript. No prompt text is retained.</summary>
public sealed record AgyPromptPosition(string Path, long CreatedTicks, long Offset)
{
    /// <summary>Capture the end before the terminal writes Enter, even if the file has no records yet.</summary>
    public static AgyPromptPosition? Capture(TranscriptSource? source)
    {
        if (source is null) return null;
        try
        {
            var file = new FileInfo(source.Path);
            return file.Exists ? new(file.FullName, file.CreationTimeUtc.Ticks, file.Length) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}

/// <summary>
/// A Grok turn that answers one dispatched message: its place in the session (<see cref="Index"/>, from 0), Grok's id for it, its
/// visible reply, the model that wrote it and when it ended (<see cref="TranscriptTail.GrokTurnReply"/>).
/// </summary>
public sealed record GrokTurnEvidence(int Index, string? TurnId, string Reply, string? Model, DateTimeOffset? EndedAt);

/// <summary>
/// Reads a sub-agent's replies from the end of its own transcript, as the agent wrote them, rather than from the screen: Claude
/// Code's session JSONL, Codex's rollout and Antigravity's <c>transcript_full.jsonl</c> (formats as recorded December 15, 2026:
/// Claude Code 2.1.348, Codex 0.173.0, agy 1.5.31), and one session's newest rows in OpenCode's opencode.db
/// (December 16, 2026: OpenCode 2.5.1), opened read-only as the history readers open them. Only the file's end is read. A line that does not parse, or a format that
/// moved, yields nothing rather than a wrong reply: <c>wait</c> then keeps waiting.
/// </summary>
public static class TranscriptTail
{
    /// <summary>Claude stores one projects/&lt;project&gt;/&lt;session&gt;.jsonl under its configured home.
    /// Check the Stop hook's path before probing it, then verify the final target. Repeat before reading a cached path.</summary>
    public static TranscriptSource? ClaudeTranscript(string? home, string? session, string? path)
    {
        static bool Local(string value) => Path.IsPathFullyQualified(value) && (OperatingSystem.IsWindows()
            ? char.IsAsciiLetter(value[0]) && value[1] == ':' && !value.AsSpan(2).Contains(':')
            : !value.StartsWith("//", StringComparison.Ordinal));
        if (string.IsNullOrEmpty(home) || string.IsNullOrEmpty(path) || !Local(path) || !Local(home) || !CanonicalGuid.IsValid(session)) return null;
        try
        {
            var projects = Path.Combine(Path.GetFullPath(home), "projects");
            var file = Path.GetFullPath(path);
            var project = Path.GetDirectoryName(file);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (project is null || !string.Equals(Path.GetDirectoryName(project), projects, comparison)
                || !string.Equals(Path.GetFileName(file), session + ".jsonl", comparison)) return null;
            // Check from the top down so a junction cannot redirect the next probe to another folder or share.
            foreach (var entry in new[] { projects, project, file })
                if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint)) return null;
            if (!File.Exists(file)) return null;
            if (OperatingSystem.IsWindows())
            {
                if (FolderIdentity.Resolved(home) is not { } root || !Local(root) || FolderIdentity.Resolved(file) is not { } target
                    || !string.Equals(target, Path.Combine(root, "projects", Path.GetFileName(project), session + ".jsonl"), comparison)) return null;
            }
            return new(file);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// The transcript of the Claude Code session <paramref name="session"/> under <paramref name="home"/>: the one file of that
    /// name in any of its project folders, before a Stop hook has named it. Null when there is none, or more than one. The caller
    /// still checks it (<see cref="ClaudeTranscript"/>).
    /// </summary>
    public static string? FindClaudeSession(string? home, string? session)
    {
        if (string.IsNullOrEmpty(home) || !CanonicalGuid.IsValid(session)) return null;
        try
        {
            var projects = Path.Combine(home, "projects");
            if (!Directory.Exists(projects)) return null;
            var found = Directory.EnumerateDirectories(projects).Select(folder => Path.Combine(folder, session + ".jsonl")).Where(File.Exists).Take(2).ToList();
            return found.Count == 1 ? found[0] : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    /// <summary>How much of a transcript's end is read.</summary>
    public const int TailBytes = 512 * 1024;

    /// <summary>The messages in the transcript's end, oldest first: the user's and the agent's final words, without tool calls.</summary>
    public static IReadOnlyList<TranscriptMessage> Messages(string tool, string path, int tailBytes = TailBytes) =>
        Shown(Parse(tool, TailLines(path, tailBytes)));

    /// <summary>Like Messages, with byte offsets for the whole-second user steps that may confirm an Enter.</summary>
    public static IReadOnlyList<TranscriptMessage> AgyPrompts(TranscriptSource source) => AgyPrompts(source, TailBytes);

    /// <param name="check">Throws an <see cref="IOException"/> for a file that is not to be read. It is given the one that is.</param>
    internal static IReadOnlyList<TranscriptMessage> AgyPrompts(TranscriptSource source, int tailBytes, Action<FileStream>? check = null)
    {
        try
        {
            // One file, opened once: the place of a prompt is in the very file its words are of.
            using var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            check?.Invoke(stream);
            var file = new AgyPromptPosition(Path.GetFullPath(source.Path), File.GetCreationTimeUtc(stream.SafeFileHandle).Ticks, 0);
            if (RecordsAtEnd(stream, tailBytes, out _) is not { } records) return [];
            var prompts = new List<TranscriptMessage>();
            var state = new ParseState();
            foreach (var (offset, line) in records)
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    if (Agy(document.RootElement, state) is { IsUserPrompt: true } message)
                        prompts.Add(message with { PromptPosition = file with { Offset = offset } });
                }
                // No JSON, or with a text that is cut within a character.
                catch (Exception error) when (error is JsonException or InvalidOperationException) { }
            }
            return prompts;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return []; }
    }

    /// <summary>The records a reader is shown: the user's and the agent's, with words. The turn records the parse keeps for <see cref="MarkedReply"/> are left out.</summary>
    private static IReadOnlyList<TranscriptMessage> Shown(IReadOnlyList<TranscriptMessage> records)
    {
        var shown = new List<TranscriptMessage>();
        foreach (var record in records)
        {
            if (record.Role is "user" or "assistant" && record.Text.Length > 0) shown.Add(record);
            // The tool's call, or the cut-off, that is left out makes the words before it progress: that is said of them.
            else if ((record.UsesTool || record.Aborts) && shown.Count > 0 && shown[^1] is { Role: "assistant", EndsTurn: false } before) shown[^1] = before with { UsesTool = true };
        }
        return shown;
    }

    /// <summary>Every record of a transcript file's lines, oldest first, its turns' starts, ends and cut-offs included.</summary>
    private static List<TranscriptMessage> Parse(string tool, IEnumerable<string> lines) => Parse(tool, lines.Select(line => (line, (long?)null)));

    /// <summary>The same of lines given with where the file stands after each (<see cref="TranscriptMessage.End"/>).</summary>
    /// <param name="noted">For <see cref="Rejoin"/>: with what the others pass over, each in its place. Claude Code's notes (<see cref="ClaudeNote"/>) and commands, messages of attachments alone, and lines that cannot be read.</param>
    private static List<TranscriptMessage> Parse(string tool, IEnumerable<(string Line, long? End)> lines, bool noted = false)
    {
        var messages = new List<TranscriptMessage>();
        var notes = new List<TranscriptMessage>();
        var state = new ParseState { Noted = noted };
        foreach (var (line, end) in lines)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                if (noted && document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
                var message = tool switch
                {
                    "claude" => Claude(document.RootElement, messages, state),
                    "codex" => Codex(document.RootElement, state),
                    "agy" => Agy(document.RootElement, state),
                    _ => null
                };
                if (noted && tool == "claude" && message is not null) message = ClaudeCommand(message);
                if (message is not null) messages.Add(message with { End = end });
                if (noted && tool == "claude" && ClaudeNote(document.RootElement) is { } note) notes.Add(note with { End = end });
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                if (noted) notes.Add(new("turn", "", null, null) { Damaged = true, ByHand = MayBeTheUsers(tool, line), End = end });
            }
        }
        return notes.Count == 0 ? messages : [.. messages.Concat(notes).OrderBy(record => record.End)];
    }

    /// <summary>How many of a session's rows after a baseline a marked reply is looked for in (OpenCode).</summary>
    public const int MarkedRows = 400;

    /// <summary>
    /// The reply to one marked request (<see cref="TurnExpectation"/>) in <paramref name="source"/>: the first user request after
    /// the baseline that holds the marker, and the agent's last reply after it up to that turn's end, which is the agent's own
    /// record of it (Codex's task_complete), the start of a later turn (another request, or work something other than the lead
    /// handed the agent) or the transcript's end. Null while no such request is there, and whenever the transcript cannot be read:
    /// no other request's reply is ever taken for it. Claude Code, Codex and Antigravity: the file from the baseline on; OpenCode:
    /// the session's rows after it; Grok: the turn whose request holds the marker, once its record says it ended
    /// (<see cref="GrokTurnReply"/>).
    /// </summary>
    public static MarkedTurn? MarkedReply(string tool, TranscriptSource source, TurnExpectation expect, GrokSession? snapshot = null)
    {
        var marker = expect.Marker.Trim();
        if (marker.Length == 0) return null;
        try
        {
            if (tool == "grok")
                return GrokTurnReply(source, (int)Math.Clamp(expect.Baseline, 0, int.MaxValue), marker, text => Requests(text, marker), snapshot) is { } grok
                    ? new MarkedTurn(grok.Reply, grok.Model, grok.EndedAt, Closed: true) { End = new(grok.Index + 1, null) } : null;
            var stamp = Stamp(tool, source);
            return MarkedRecords(tool, source, expect, marker, toEnd: false) is { } records && Answer(records, marker) is { } answer ? answer with { End = Stamped(answer.End, tool, source, stamp) } : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// <see cref="MarkedReply"/> for a second opinion, whose first turn may be long over when it is looked at: with every way the turn ended not well said of the turn itself,
    /// OpenCode's stop at a limit and its interruption included, which a lead is told of by other means (<see cref="QuotaSignals.FromOpenCodeIdle"/>), and with
    /// whether anything was asked since.
    /// </summary>
    public static MarkedTurn? ConsultReply(string tool, TranscriptSource source, string nonce)
    {
        var marker = nonce.Trim();
        if (tool == "grok" || marker.Length == 0) return MarkedReply(tool, source, new(nonce));
        try
        {
            if (MarkedRecords(tool, source, new(marker), marker, toEnd: false, outcomes: true) is not { } records || Answer(records, marker) is not { } answer) return null;
            var asked = records.SkipWhile(record => record is not { Role: "user", IsUserPrompt: true } || !Requests(record.Text, marker)).Skip(1);
            return answer with { AskedSince = asked.Any(record => record is { Role: "user", IsUserPrompt: true }) };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A place in what was just read, with the stamp of the file it is in; null when that is not the file that was there before the read.</summary>
    private static ChildStand? Stamped(ChildStand? end, string tool, TranscriptSource source, long? before) =>
        end is null || Stamp(tool, source) != before || FileBacked(tool) && before is null ? null : end with { Stamp = before };

    /// <summary>
    /// The records after <paramref name="expect"/>'s baseline: a file read from there (a file replaced since the send, with another
    /// creation time, from its start: the marker alone tells the request there), a session's rows after it, page by page until the
    /// marked turn closes or, with <paramref name="toEnd"/>, to the session's end; Grok's turns from it. Null when what was read is incomplete.
    /// </summary>
    /// <param name="outcomes">For <see cref="ConsultReply"/>.</param>
    private static IReadOnlyList<TranscriptMessage>? MarkedRecords(string tool, TranscriptSource source, TurnExpectation expect, string marker, bool toEnd, GrokSession? snapshot = null, bool noted = false, CancellationToken stop = default, bool outcomes = false)
    {
        var offset = expect.Stamp is { } stamp && Stamp(tool, source) != stamp ? 0 : expect.Baseline;
        return tool switch
        {
            "claude" or "codex" or "agy" => Parse(tool, RecordsFrom(source.Path, offset).Select(record => { stop.ThrowIfCancellationRequested(); return record; }), noted),
            "opencode" when source.SessionId is { } session => Paged((skip, read) => OpenCode(source.Path, session, expect.Baseline, skip, read, noted, outcomes), marker, toEnd),
            "grok" => GrokRecords(snapshot ?? GrokSnapshot(source), (int)Math.Clamp(expect.Baseline, 0, int.MaxValue)),
            _ => []
        };
    }

    /// <summary>
    /// For work the agent began on its own: the newest reply written after <paramref name="from"/>, where the transcript stood
    /// when that work began (a <see cref="Position"/>, with its file's <see cref="Stamp"/>), read to the end. <see cref="SelfRead.Reply"/>
    /// is null when the read found none. Null when the transcript cannot be read in full, and when the position no longer stands
    /// (a file replaced since, with another creation time or none known, or cut shorter than it): read from the start instead, with
    /// no marker to tell the turns apart, earlier replies would count. Either says nothing about a reply.
    /// </summary>
    public static SelfRead? AfterPosition(string tool, TranscriptSource source, long from, long? stamp, GrokSession? snapshot = null)
    {
        try
        {
            if (tool is "claude" or "codex" or "agy" && (stamp is not { } kept || Stamp(tool, source) != kept || Position(tool, source) is not { } end || end < from)) return null;
            return MarkedRecords(tool, source, new TurnExpectation("", from, stamp), "", toEnd: true, snapshot) is { } records ? new SelfRead(NewestReply(records)) { Failure = NewestFailure(records), Began = NewestBegan(records) } : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// <see cref="QuestionOpen"/> from where the transcript stood as a turn began: a send's baseline (<see cref="TurnExpectation"/>
    /// of the lead's turn) or where work of the sub-agent's own began (its <see cref="TurnExpectation"/> with no marker). A file
    /// replaced since, or a turn with neither, reads the file's tail.
    /// </summary>
    public static bool QuestionSince(string tool, TranscriptSource source, TurnExpectation? from, int tailBytes = 128 * 1024) => QuestionKnown(tool, source, from, tailBytes) == true;

    /// <summary>
    /// <see cref="QuestionSince"/>, and null when no question was seen but one may be there: the transcript could not be read, or a record of it could
    /// not, one still being written among them.
    /// </summary>
    internal static bool? QuestionKnown(string tool, TranscriptSource source, TurnExpectation? from, int tailBytes = 128 * 1024) => QuestionsKnown(tool, source, from, tailBytes).Open;

    /// <summary><see cref="QuestionKnown"/>, with the questions there that were answered.</summary>
    internal static QuestionRead QuestionsKnown(string tool, TranscriptSource source, TurnExpectation? from, int tailBytes = 128 * 1024) =>
        ReadQuestion(tool, source, tailBytes, from is not { } start || (start.Stamp is { } stamp && Stamp(tool, source) != stamp) ? null : start.Baseline);

    /// <summary>
    /// <see cref="QuestionSince"/> for <paramref name="turn"/>: from its send's baseline, or from where its own work began when that
    /// was known as it began. A start read only after the work began (<see cref="TurnRecord.SelfStartLate"/>) may lie past a question
    /// the turn already asked, and a file position with no stamp marks nothing: the file's tail is read then, as for a turn with neither.
    /// </summary>
    public static bool QuestionFor(string tool, TranscriptSource source, TurnRecord turn, int tailBytes = 128 * 1024) => QuestionSince(tool, source, QuestionFrom(tool, turn), tailBytes);

    /// <summary><see cref="QuestionFor"/>, with the questions of the turn that were answered: one may come and go between two looks.</summary>
    public static QuestionRead QuestionsFor(string tool, TranscriptSource source, TurnRecord turn) => QuestionsKnown(tool, source, QuestionFrom(tool, turn));

    /// <summary>Where the questions of <paramref name="turn"/> are looked for from; null when that is not known.</summary>
    internal static TurnExpectation? QuestionFrom(string tool, TurnRecord turn) =>
        turn.Expect ?? (turn.SelfStartLate || turn.SelfStart is { Stamp: null } && FileBacked(tool) ? null : turn.SelfStart);

    /// <summary>What the agent's newest work failed on, by the end of its transcript (<see cref="TurnFailure"/>); null when it did not, or goes on.</summary>
    public static string? Failure(string tool, TranscriptSource source) => tool == "codex" ? NewestFailure(Parse(tool, ReadTail(source.Path, FailureBytes).Select(line => (line, (long?)null)))) : null;

    /// <summary>
    /// For Antigravity: the words of the error in the transcript's newest whole record and when that was written, when it is one of agy's own (source SYSTEM, type
    /// ERROR_MESSAGE) written since <paramref name="turn"/> began; null otherwise. One such record was seen, of another error, which the agent went on after: only as the last
    /// does it say anything. agy dates by the whole second: of the second the turn began in, only one behind where the transcript ended then counts.
    /// </summary>
    internal static (string Words, DateTimeOffset At)? AgyError(TranscriptSource source, TurnRecord turn)
    {
        try
        {
            foreach (var line in ReadTail(source.Path, FailureBytes).Reverse())
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (String(root, "source") is null) continue;
                    if (String(root, "source") != "SYSTEM" || String(root, "type") != "ERROR_MESSAGE" || String(root, "error") is not { } words || Time(String(root, "created_at")) is not { } at) return null;
                    return at >= turn.StartedAt || at.ToUnixTimeSeconds() == turn.StartedAt.ToUnixTimeSeconds() && turn.Expect is not null && AgySince(source, turn).Any(since => since.Trim() == line.Trim())
                        ? (words, at) : null;
                }
                // The last line may still be being written: what it says is not known yet.
                catch (JsonException) { return null; }
            }
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// For Antigravity: whether one record since <paramref name="turn"/> began, other than an error of agy's own, has each of <paramref name="words"/>. They are then on
    /// the screen because the agent read or wrote them. Null when the transcript cannot be read.
    /// </summary>
    internal static bool? AgyQuotes(TranscriptSource source, TurnRecord turn, IReadOnlyList<string> words)
    {
        try
        {
            // Words of agy's own have nothing JSON writes in another way but the apostrophe.
            string[] sought = [.. words.Select(word => word.Split('\'').MaxBy(part => part.Length)!)];
            return AgySince(source, turn).Any(line => sought.All(word => line.Contains(word, StringComparison.OrdinalIgnoreCase)) && !line.Contains("\"ERROR_MESSAGE\"", StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The records of Antigravity's transcript since <paramref name="turn"/> began; all of them when where that was is not known, or the file is another by now.</summary>
    private static IEnumerable<string> AgySince(TranscriptSource source, TurnRecord turn) => (turn.Expect ?? turn.SelfStart) is { } from && !(from.Stamp is { } stamp && Stamp("agy", source) != stamp)
        ? LinesFrom(source.Path, from.Baseline) : LinesFrom(source.Path, 0);

    /// <summary>What little may follow a turn's end before the next one begins fits in this many times over.</summary>
    private const int FailureBytes = 64 * 1024;

    /// <summary>What the last turn to end among <paramref name="records"/> failed on, with nothing begun after it.</summary>
    internal static string? NewestFailure(IReadOnlyList<TranscriptMessage> records) => records.LastOrDefault(record => record.EndsTurn || record.StartsTurn || record.Aborts || record.IsUserPrompt)?.Failure;

    /// <summary>Whether the last turn to end among <paramref name="records"/> began among them too.</summary>
    private static bool NewestBegan(IReadOnlyList<TranscriptMessage> records) =>
        records.Reverse().SkipWhile(record => !record.EndsTurn).Skip(1).TakeWhile(record => !record.EndsTurn && !record.Aborts).Any(record => record.StartsTurn);

    /// <summary>When a line of Codex's rollout says that a turn stopped at the usage limit; null for any other.</summary>
    internal static DateTimeOffset? CodexLimitAt(string line) => line.Contains("usage_limit_exceeded", StringComparison.Ordinal)
        && Parse("codex", [line]) is [{ EndsTurn: true, Failure: QuotaSignals.ClaudeQuotaError, At: var at }] ? at : null;

    /// <summary>The agent's newest words among <paramref name="records"/> with no tool call or request after them.</summary>
    internal static TranscriptMessage? NewestReply(IReadOnlyList<TranscriptMessage> records)
    {
        TranscriptMessage? reply = null;
        foreach (var record in records)
        {
            if (record is { Role: "user", IsUserPrompt: true } || record.UsesTool || record.Aborts) reply = null;
            else if (record.Role == "assistant" && record.Text.Length > 0) reply = record;
        }
        return reply;
    }

    /// <summary>
    /// For a turn reopened at a hand-back: the marked request's answer (<see cref="Answer"/>) and what followed it
    /// (<see cref="AfterHandBack"/>), both from one read of the transcript to its end, so the two never disagree about what is
    /// there. Grok's included: its turns are read as records, so a request of the user's own is seen whether or not the marked
    /// request was answered. Null when the transcript cannot be read in full, or the marked request is not there yet.
    /// </summary>
    internal static HandBackRead? AfterTakeover(string tool, TranscriptSource source, TurnExpectation expect, IReadOnlyList<ChildTurns.Submission>? submissions = null,
        GrokSession? snapshot = null)
    {
        var marker = expect.Marker.Trim();
        if (marker.Length == 0) return null;
        try
        {
            var stamp = Stamp(tool, source);
            if (MarkedRecords(tool, source, expect, marker, toEnd: true, snapshot) is not { } records) return null;
            return Answer(records, marker) is { } answer && AfterHandBack(records, marker, tool, submissions) is { } handed
                ? new HandBackRead(answer with { End = Stamped(answer.End, tool, source, stamp) }, handed with { End = Stamped(handed.End, tool, source, stamp) }) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// <see cref="AfterTakeover"/> over <paramref name="records"/> (oldest first): after the request that holds <paramref name="marker"/>,
    /// each matched request (a prompt; an answer to the agent's own question, an interrupt line or a command is none) starts
    /// the work the newest reply answers. Work the agent began on its own (a background task's notice, say) closes that work, and
    /// its words are not taken: it is a turn of its own. Words before a tool call are progress, not a reply.
    /// </summary>
    internal static HandBackTurn? AfterHandBack(IReadOnlyList<TranscriptMessage> records, string marker, string? tool = null,
        IReadOnlyList<ChildTurns.Submission>? submissions = null)
    {
        var start = -1;
        for (var index = 0; index < records.Count && start < 0; index++)
            if (records[index] is { Role: "user", IsUserPrompt: true } record && Requests(record.Text, marker)) start = index;
        if (start < 0) return null;
        var messages = new List<TranscriptMessage>();
        TranscriptMessage? latest = null, earlier = null;
        var closed = false;
        var lastAt = records[start].At;
        var end = records[start].End;
        string? failure = null;
        long? earlierEnd = null;
        for (var index = start + 1; index < records.Count; index++)
        {
            var record = records[index];
            if (record is { Role: "user", IsUserPrompt: true })
            {
                // An unmatched prompt is a boundary only. Its text and the reply to it cannot
                // displace the last matched request or be passed on as the user's words.
                if (submissions is not null && (messages.Count >= submissions.Count || !submissions[messages.Count].Matches(record.At)))
                {
                    closed = true;
                    continue;
                }
                // Antigravity writes the request inside its own tags, with its metadata after them: only the words the user typed go on.
                // Only Antigravity's, and only a message that begins with its tag: any other agent's text, tags quoted in it included, goes on as written.
                messages.Add(tool == "agy" && record.Text.TrimStart().StartsWith("<USER_REQUEST>", StringComparison.Ordinal)
                    ? record with { Text = AgyHistoryReader.Request(record.Text) } : record);
                if (latest is not null) (earlier, earlierEnd) = (latest, end);
                latest = null;
                failure = null;
                closed = false;
                lastAt = record.At;
                end = record.End;
                continue;
            }
            if (closed) continue;
            // Work the agent began on its own (a Codex task_started is followed at once by the request it begins, which reopens).
            if (record is { StartsTurn: true, Aborts: false, EndsTurn: false }) { closed = true; continue; }
            end = record.End;
            if (record.Aborts) { closed = true; continue; }
            if (record.EndsTurn)
            {
                if (record.Text.Length > 0) latest = record;
                failure = record.Failure;
                closed = true;
                continue;
            }
            if (record.UsesTool) latest = null;
            else if (record.Role == "assistant" && record.Text.Length > 0) latest = record;
        }
        var reply = latest ?? (closed ? earlier : null);
        // An earlier request's reply ends where it did, not with the later one that was cut off.
        if (latest is null && reply is not null) end = earlierEnd;
        return new HandBackTurn(messages, reply?.Text, reply?.Model, closed, lastAt) { End = end is { } at ? new(at, null) : null, Failure = failure };
    }

    /// <summary>
    /// What a sub-agent's transcript says of the requests its record holds, as it is joined to its lead again (<see cref="TeamRejoin"/>): all from
    /// one read, from before the first of them to the end. A reply is only ever a request's own. One saved as answered is looked for where it ended
    /// (<see cref="SavedTurn.ReplyEnd"/>); one that was open has its reply only with the agent's own record of that turn's end, and never because
    /// something later came. Null when the transcript could not be read whole just now, or was being written, or a damaged line in it may be the last
    /// request: that says nothing.
    /// </summary>
    /// <remarks>
    /// A line cut off by a hard end stays as it is. The turn it is in is then not known to have ended, and nothing else changes: until then SicTerm
    /// itself saw what the user typed. Only one that reads as something of the user's counts as that, as a message the agent wrote right behind it does.
    /// </remarks>
    public static RejoinRead? Rejoin(string tool, TranscriptSource source, IReadOnlyList<SavedTurn> turns, GrokSession? snapshot = null, CancellationToken stop = default)
    {
        if (turns.Count == 0) return null;
        try
        {
            if (tool == "grok" && (snapshot ??= GrokSnapshot(source)) is null) return null;
            var stamp = Stamp(tool, source);
            if (Position(tool, source, snapshot) is not { } stands || FileBacked(tool) && stamp is null) return null;
            // A place in a file that was replaced since says nothing: read from its start, the markers alone tell the requests.
            var from = turns.Min(turn => FileBacked(tool) && turn.Stamp != stamp ? 0 : turn.Baseline);
            // What it began in the middle of is no line of its own.
            var piece = FileBacked(tool) && CutsLine(source.Path, from);
            if (MarkedRecords(tool, source, new("", from, stamp), "", toEnd: true, snapshot, noted: true, stop) is not { } read || Stamp(tool, source) != stamp
                // It stands where this read ended, or the read is not of all of it.
                || tool != "grok" && Position(tool, source) != stands) return null;
            var records = read.ToList();
            if (piece && records is [{ Damaged: true }, ..]) records.RemoveAt(0);
            if (records is [.., { Damaged: true, End: { } cut }] && cut == stands && BeingWritten(source.Path)) return null;
            int Asked(SavedTurn turn) => records.FindIndex(record => record is { Role: "user", IsUserPrompt: true } && Requests(record.Text, turn.Marker));
            var last = turns[^1];
            var stand = new ChildStand(stands, stamp);
            var asked = Asked(last);
            // The line that was cut may be the request itself, as it was being written: whether it was asked is not known then.
            if (asked < 0)
                return records.Exists(record => record is { Damaged: true, ByHand: true } && (FileBacked(tool) && last.Stamp != stamp || record.End > last.Baseline)) ? null : new(Asked: false, ByHand: false, stand, []);
            List<FoundTurn> found = [.. turns.Where(turn => turn.Status == TurnStatus.Done || turn.IsOpen)
                .Select(turn => Asked(turn) is >= 0 and var at ? Found(turn, records, at, stamp) : new(turn.Number))];
            // What the user wrote before a redirected reply was theirs to hand back with it, once that reply is known to be it. The lead's own line sent once more is theirs too.
            var known = last is { Takeover: TurnTakeover.Redirected, ReplyEnd: { } end } && found[^1] is { Reply: not null } its && its.Number == last.Number ? end.At : -1;
            var byHand = records.Skip(asked + 1).Any(record => record.End > known && (record.ByHand || record.Role == "user" && (record.IsUserPrompt || record.Submitted)));
            return new(Asked: true, byHand, stand, found);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What became of <paramref name="turn"/>, whose request is at <paramref name="asked"/> among <paramref name="records"/>.</summary>
    private static FoundTurn Found(SavedTurn turn, List<TranscriptMessage> records, int asked, long? stamp)
    {
        var after = records.Skip(asked + 1);
        if (turn is { Status: TurnStatus.Done, ReplyEnd: { } end } && end.Stamp == stamp)
        {
            // Something else may stand in that place by now: a transcript can be written anew, and a database gives a number again.
            List<TranscriptMessage> run = [.. after.Where(record => record.End <= end.At)];
            return run is [.., { End: var place }] && place == end.At && !run.Any(record => record.Damaged) && NewestReply(run) is { } kept
                && (turn.Takeover == TurnTakeover.Redirected ? turn.ReplyMark == SavedTurn.MarkOf(turn.Marker, kept.Text)
                    // The reply to a request is never beyond another one.
                    : !run.Any(record => record.OtherWork || BeginsAnother(record)))
                ? new(turn.Number, kept.Text, kept.Model, end) : new(turn.Number);
        }
        // Its reply answered the user's own messages, and which of the replies that was is not known.
        if (turn is { Status: TurnStatus.Done, Takeover: TurnTakeover.Redirected }) return new(turn.Number);
        TranscriptMessage? reply = null;
        // Said last, with nothing after it: a Stop hook may have the agent go on after its words.
        var (said, ended, own) = (false, false, false);
        foreach (var record in after)
        {
            if (record.Damaged) return new(turn.Number);
            if (BeginsAnother(record)) break;
            if (record.Role == Passed) continue;
            if (record.OtherWork || record.Compacted)
            {
                if (ended) break;
                if (record.OtherWork) return new(turn.Number);
                (reply, said) = (null, false);
                continue;
            }
            // It went on after words that end a turn by themselves: whose words those were is not plain.
            if (own) return new(turn.Number);
            if (record.EndsTurn)
            {
                // What it failed on outranks whatever words it has, as while its lead has it (TurnFailure): it ended, and without a reply.
                reply = record.Failure is not null ? null : record.Text.Length > 0 ? record : reply;
                ended = true;
                break;
            }
            if (record is { Role: "assistant", UsesTool: false, Text.Length: > 0 }) (reply, said, ended, own) = (record, true, record.Final, record.Final);
            else if (record.Final) ended |= said;
            else (reply, said, ended) = (record.UsesTool ? null : reply, false, false);
        }
        return ended && reply is { End: { } at } ? new(turn.Number, reply.Text, reply.Model, new(at, stamp), Ended: true) : new(turn.Number, Ended: ended);
    }

    /// <summary>Whether what follows a record may answer something else than the request before it: another request, or a command of the user's, which may have begun work of its own. The end of a session is neither (<see cref="ClaudeCommand"/>).</summary>
    private static bool BeginsAnother(TranscriptMessage record) => record.Aborts || record.StartsTurn || record.ByHand || record.Role == "user" && (record.IsUserPrompt || record.Submitted);

    /// <summary>
    /// The transcript of the conversation <paramref name="session"/> under <paramref name="home"/>, an agent's history on this machine: for a
    /// sub-agent whose conversation its record names. Null when its file is not there, or there is more than one; whether a database holds it, its reads tell.
    /// Nobody asked for the look, so a history in a distribution is not looked at: that would start one that is stopped.
    /// </summary>
    public static TranscriptSource? OfSession(string tool, string home, string session) => !AgentLaunchBuilder.IsExactSessionId(tool, session) || !Hosts.WindowsFolders.MayLook(home) ? null : tool switch
    {
        "claude" => ClaudeTranscript(home, session, FindClaudeSession(home, session)),
        "codex" => CodexOfSession(home, session, null) is { } rollout ? new(rollout) : null,
        "agy" => AgyTranscript(home, session) is var log && File.Exists(log) ? new(log) : null,
        "opencode" => new(Path.Combine(home, OpenCodeHistoryReader.DatabaseName), session),
        "grok" => GrokHistoryReader.DatabasePath(home, session) is { } database ? new(database, session) : null,
        _ => null
    };

    /// <summary>
    /// A Grok session's turns from <paramref name="baseline"/> on as records: each turn's request, and once its record says it ended,
    /// its end with its visible reply (<see cref="TranscriptMessage.EndsTurn"/>). Null when the session cannot be read this time.
    /// </summary>
    private static IReadOnlyList<TranscriptMessage>? GrokRecords(GrokSession? read, int baseline)
    {
        if (read is null) return null;
        var records = new List<TranscriptMessage>();
        var index = (long)Math.Max(0, baseline);
        foreach (var turn in read.Turns.Skip(Math.Max(0, baseline)))
        {
            index++;
            records.Add(new TranscriptMessage("user", turn.UserText, turn.UserAt, null) { StartsTurn = true, End = index });
            if (turn.Complete) records.Add(new TranscriptMessage("assistant", turn.Reply, turn.EndedAt ?? turn.ReplyAt, turn.Model) { EndsTurn = true, End = index });
        }
        return records;
    }

    /// <summary>
    /// The answer to the request that holds <paramref name="marker"/> among <paramref name="records"/> (oldest first), as
    /// <see cref="MarkedReply"/> describes it; null when no user request holds it (<see cref="Requests"/>). A cut-off turn has no
    /// reply, and neither has one that another typed request overtook within it (the user steering the agent while it was taken
    /// over): that turn's end answers the other request. The reply is the agent's last words with no tool call after them; words
    /// before a tool call are progress.
    /// </summary>
    internal static MarkedTurn? Answer(IReadOnlyList<TranscriptMessage> records, string marker)
    {
        var start = -1;
        for (var index = 0; index < records.Count && start < 0; index++)
            if (records[index] is { Role: "user", IsUserPrompt: true } record && Requests(record.Text, marker)) start = index;
        if (start < 0) return null;
        TranscriptMessage? reply = null;
        var end = records[start].End;
        MarkedTurn Of(bool closed) => new(reply?.Text, reply?.Model, reply?.At, closed) { End = end is { } at ? new(at, null) : null };
        for (var index = start + 1; index < records.Count; index++)
        {
            var record = records[index];
            if (record.Aborts) return new MarkedTurn(null, null, record.At, Closed: true, Aborted: true);
            if (record.EndsTurn)
            {
                if (record.Text.Length > 0) reply = record;
                end = record.End;
                return Of(closed: true) with { Failure = record.Failure };
            }
            if (record.StartsTurn) return Of(closed: true) with { Superseded = reply is null, LaterAt = record.At };
            // A request typed within the turn (an answer to the agent's own question is no request): it overtakes the lead's.
            if (record is { Role: "user", IsUserPrompt: true }) return new MarkedTurn(null, null, record.At, Closed: true, Aborted: true);
            end = record.End;
            if (record.UsesTool) reply = null;
            else if (record.Role == "assistant" && record.Text.Length > 0) reply = record;
        }
        return Of(closed: false);
    }

    /// <summary>
    /// Whether a user request is the one SicTerm sent with <paramref name="marker"/>: a line from a lead begins with its sender's
    /// bracket, and the marker either closes that bracket ("[From Codex (lead) #k3m9ab] …", <see cref="TeamText.FollowUp"/>) or
    /// ends the name of the brief or follow-up file the line points to ("…-k3m9ab.md", <see cref="TaskFiles.FileName"/>). The marker
    /// anywhere else (quoted in a summary, a notice or another message) is not it. Antigravity's own tags around the request are
    /// passed over.
    /// </summary>
    internal static bool Requests(string text, string marker)
    {
        if (marker.Length == 0 || Sent(text) is not { } sent) return false;
        // A typed line: the marker closes the sender's bracket.
        if (sent.Said[..sent.Close].EndsWith(" #" + marker, StringComparison.Ordinal)) return true;
        return FileOf(text) is { } path && Path.GetFileName(path).EndsWith("-" + marker + ".md", StringComparison.Ordinal);
    }

    /// <summary>A line of a lead's, without Antigravity's own tag or a terminal's answers about its colors before it, and where its sender's bracket closes; null for any other text.</summary>
    private static (string Said, int Close)? Sent(string text)
    {
        const string AgyTag = "<USER_REQUEST>";
        var said = text.TrimStart();
        if (said.StartsWith(AgyTag, StringComparison.Ordinal)) said = said[AgyTag.Length..].TrimStart();
        said = Terminals.TerminalReplies.WithoutLeadingColors(said);
        if (!said.StartsWith("[From ", StringComparison.Ordinal)) return null;
        // The sender's bracket ends where its brackets balance: a sender's own name may hold some ("Claude [work] (lead)").
        for (int index = 0, depth = 0; index < said.Length && said[index] is not ('\r' or '\n'); index++)
            if (said[index] == '[') depth++;
            else if (said[index] == ']' && --depth == 0) return (said, index);
        return null;
    }

    /// <summary>The file a lead's line points to (<see cref="TaskFiles.Pointer"/>); null for any other text, one that quotes such a line among them.</summary>
    /// <param name="first">Whether it is a sub-agent's first request that is looked for: a follow-up, which a session begun with /new may begin with, is none.</param>
    private static string? FileOf(string text, bool first = false)
    {
        // Its bracket names sender and role, and its own path, which ends its line, names the file.
        if (Sent(text) is not { } sent || !sent.Said[..sent.Close].Contains(" -> ", StringComparison.Ordinal)) return null;
        var end = sent.Said.IndexOfAny(['\r', '\n']);
        var line = (end >= 0 ? sent.Said[..end] : sent.Said).TrimEnd();
        const string Tail = "; read it and follow its instructions.";
        if (!line.EndsWith(Tail, StringComparison.Ordinal) || sent.Close + 1 > line.Length - Tail.Length) return null;
        var body = line[(sent.Close + 1)..^Tail.Length];
        // The path follows the last such words: the summary before them is the sender's.
        var (at, last) = (-1, "");
        foreach (var lead in PointerLeads)
            if (body.LastIndexOf(lead, StringComparison.Ordinal) is var found and >= 0 && found + lead.Length > at) (at, last) = (found + lead.Length, lead);
        return at < 0 || first && last == FollowUpLead ? null : body[at..].Trim();
    }

    private const string FollowUpLead = " - full message at ";

    /// <summary>The words before a pointer's path (<see cref="TaskFiles.Pointer"/>).</summary>
    private static readonly string[] PointerLeads = [" - full brief at ", FollowUpLead, "Full brief at "];

    /// <summary>How many pages of <see cref="MarkedRows"/> a session's rows after a baseline are read through at most.</summary>
    private const int MarkedPages = 25;

    /// <summary>
    /// A session's rows after a baseline, page by page (<paramref name="page"/>: the rows from an offset, with how many it read, or
    /// -1 when the read failed), until the marked turn's end or the session's (with <paramref name="toEnd"/>, the session's alone): a turn
    /// longer than one page is read to its end.
    /// Null when a page could not be read, or the pages ran out first: what was read is incomplete, and settles nothing.
    /// </summary>
    private static List<TranscriptMessage>? Paged(Func<int, System.Runtime.CompilerServices.StrongBox<int>, IReadOnlyList<TranscriptMessage>> page, string marker, bool toEnd = false)
    {
        var all = new List<TranscriptMessage>();
        for (var index = 0; index < MarkedPages; index++)
        {
            var read = new System.Runtime.CompilerServices.StrongBox<int>(-1);
            all.AddRange(page(index * MarkedRows, read));
            if (read.Value < 0) return null;
            if (read.Value < MarkedRows || (!toEnd && Answer(all, marker) is { Closed: true })) return all;
        }
        return null;
    }

    /// <summary>
    /// Where <paramref name="source"/> stands now, as a <see cref="TurnExpectation.Baseline"/>: the file's length (Claude Code,
    /// Codex, Antigravity), the session's newest row's seq (OpenCode), or its number of turns (Grok). Null when it
    /// cannot be read now.
    /// </summary>
    public static long? Position(string tool, TranscriptSource source, GrokSession? snapshot = null)
    {
        try
        {
            return tool switch
            {
                "claude" or "codex" or "agy" => File.Exists(source.Path) ? new FileInfo(source.Path).Length : (long?)null,
                "grok" => (snapshot ?? GrokSnapshot(source))?.Turns.Count,
                "opencode" when source.SessionId is { } session => NewestRow(source.Path, "SELECT COALESCE(MAX(seq),0) FROM session_message WHERE session_id=$id", session),
                _ => null
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Whether the agent's transcript is a file read from a byte position, with a <see cref="Stamp"/> (Claude Code, Codex, Antigravity).</summary>
    public static bool FileBacked(string tool) => tool is "claude" or "codex" or "agy";

    /// <summary>
    /// When a transcript file was created, in UTC ticks, as a <see cref="TurnExpectation.Stamp"/> (Claude Code, Codex,
    /// Antigravity); null for the other agents and when it cannot be read.
    /// </summary>
    public static long? Stamp(string tool, TranscriptSource source)
    {
        if (tool is not ("claude" or "codex" or "agy")) return null;
        try { return File.Exists(source.Path) ? OperatingSystem.IsLinux() ? Bridges.LinuxNative.FileStamp(source.Path) : File.GetCreationTimeUtc(source.Path).Ticks : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static long? NewestRow(string database, string sql, string session)
    {
        if (!File.Exists(database)) return null;
        try
        {
            return OpenCodeHistoryReader.ReadDatabase(database, connection =>
            {
                if (!OpenCodeHistoryReader.AreTables(connection, ["session_message"])) return (long?)null;
                using var query = connection.CreateCommand();
                query.CommandText = sql;
                query.Parameters.AddWithValue("$id", session);
                return query.ExecuteScalar() is { } value and not DBNull ? Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) : 0;
            });
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidCastException or FormatException or OverflowException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// Whether the agent shows a question of its own now, as the end of its transcript records it, so that the user's keys answer
    /// it rather than take the agent over. Claude Code: an AskUserQuestion or ExitPlanMode call with no result yet. Codex: a
    /// request_user_input call no user message has followed (the answer comes as one, headed send_user_message_question_reply,
    /// within the same turn), or one called without waiting that has no output yet. Antigravity: an ask_question call that is its
    /// newest step (the step with the answer is written once it is answered). False for the other agents, which record no such
    /// call in a form read here (OpenCode, Grok and Codex's approvals rely on their own blocked report), and whenever the
    /// transcript cannot be read. A question dismissed without an answer is not recorded; the turn's end (Codex's task_complete),
    /// its cut-off (turn_aborted, Claude Code's interrupt line) or the next request closes it. With <paramref name="from"/>, only
    /// the transcript from that offset on is read (the lead's open turn's baseline), so a question of an earlier turn never counts.
    /// </summary>
    public static bool QuestionOpen(string tool, TranscriptSource source, int tailBytes = 256 * 1024, long? from = null) => ReadQuestion(tool, source, tailBytes, from).Open == true;

    /// <summary>Whether an agent asks questions of its own that its transcript alone shows.</summary>
    public static bool Asks(string tool) => tool is "claude" or "codex" or "agy";

    /// <summary>The question a transcript stands at as it is read through, and those answered on the way.</summary>
    private sealed class Asking
    {
        /// <summary>How many answered ones are kept: only one of this moment is asked about.</summary>
        private const int Most = 8;
        private DateTimeOffset? _at;

        public bool Open { get; private set; }
        /// <summary>The call whose result is its answer; null where a message is.</summary>
        public string? Call { get; private set; }
        public List<AnsweredQuestion> Answered { get; } = [];

        public void Ask(string? call, DateTimeOffset? at) => (Open, Call, _at) = (true, call, at);

        /// <param name="answered">When, for one that was answered; null for one that is only over.</param>
        public void Close(DateTimeOffset? answered = null)
        {
            if (Open && _at is { } asked && answered is { } at) Answered.Add(new(asked, at));
            if (Answered.Count > Most) Answered.RemoveAt(0);
            (Open, Call, _at) = (false, null, null);
        }
    }

    private static QuestionRead ReadQuestion(string tool, TranscriptSource source, int tailBytes, long? from)
    {
        if (!Asks(tool)) return new(false, []);
        var (asking, unread) = (new Asking(), false);
        try
        {
            // What is left of a record that began before the offset is no record of the part that is read.
            var cut = from is { } at && CutsLine(source.Path, at);
            foreach (var line in from is { } offset ? LinesFrom(source.Path, offset) : ReadTail(source.Path, tailBytes))
            {
                var piece = cut;
                cut = false;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    switch (tool)
                    {
                        case "claude":
                            ClaudeQuestion(root, asking);
                            break;
                        case "codex":
                            CodexQuestion(root, asking);
                            break;
                        default:
                            // Each step is the newest until the next: only an ask_question call as the last step is open. The agent's own step after it has the answer.
                            if (String(root, "source") is not { } by) break;
                            var stepAt = Time(String(root, "created_at"));
                            asking.Close(by == "MODEL" ? stepAt : null);
                            if (by == "MODEL" && String(root, "type") == "PLANNER_RESPONSE" && CallsTool(root, "ask_question")) asking.Ask(null, stepAt);
                            break;
                    }
                }
                catch (JsonException) { unread |= !piece; }
                catch (InvalidOperationException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return new(null, []); }
        return new(asking.Open ? true : unread ? null : false, asking.Answered);
    }

    private static readonly string[] ClaudeQuestionTools = ["AskUserQuestion", "ExitPlanMode"];

    private static void ClaudeQuestion(JsonElement line, Asking asking)
    {
        var type = String(line, "type");
        if (type is not ("assistant" or "user") || !line.TryGetProperty("message", out var message)) return;
        if (line.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) return;
        var at = Time(String(line, "timestamp"));
        if (type == "user")
        {
            // A new request, or an interrupt (Esc on the question cancels it), closes it.
            if (String(message, "content") is { } said) { if (ClaudePrompt(line, said) || ClaudeInterrupt(said)) asking.Close(); return; }
            if (!message.TryGetProperty("content", out var results) || results.ValueKind != JsonValueKind.Array) return;
            if (results.EnumerateArray().Any(block => String(block, "type") == "text" && ClaudeInterrupt(String(block, "text")))) asking.Close();
            else if (asking.Call is { } asked && results.EnumerateArray().Any(block => String(block, "type") == "tool_result" && String(block, "tool_use_id") == asked)) asking.Close(at);
            return;
        }
        if (!message.TryGetProperty("content", out var blocks) || blocks.ValueKind != JsonValueKind.Array) return;
        foreach (var block in blocks.EnumerateArray())
            if (String(block, "type") == "tool_use" && String(block, "name") is { } name && ClaudeQuestionTools.Contains(name) && String(block, "id") is { } id) asking.Ask(id, at);
    }

    private static void CodexQuestion(JsonElement line, Asking asking)
    {
        if (!line.TryGetProperty("payload", out var payload)) return;
        var type = String(line, "type");
        var kind = String(payload, "type");
        var at = Time(String(line, "timestamp"));
        // Called without waiting (request_user_input_async), its output says only that it was taken; the answer is a user message.
        if (type == "response_item" && kind is "function_call" or "custom_tool_call" && String(payload, "name") is { } name && name.StartsWith("request_user_input", StringComparison.Ordinal))
            asking.Ask(name == "request_user_input" ? String(payload, "call_id") : null, at);
        else if (type == "response_item" && kind is "function_call_output" or "custom_tool_call_output" && asking.Call is { } asked && String(payload, "call_id") == asked) asking.Close(at);
        // A wake and the turn it begins answer no question.
        else if (type == "event_msg" && (kind == "task_started" && String(TranscriptReader.Property(payload, "turn_attribution"), "turn_trigger") == "queue" || Teams.CodexWake.IdOf(CodexUserSaid(payload)) is not null)) { }
        else if (type == "event_msg" && (kind is "user_message" or "task_started" or "task_complete" or "turn_aborted"
            || kind == "item_completed" && String(TranscriptReader.Property(payload, "item"), "type") == "UserMessage"))
            asking.Close(CodexUserSaid(payload)?.TrimStart().StartsWith(CodexQuestionReply, StringComparison.Ordinal) == true ? at : null);
    }

    private static string? CodexUserSaid(JsonElement payload) => String(payload, "message")
        ?? (TranscriptReader.Property(TranscriptReader.Property(payload, "item"), "content") is { ValueKind: JsonValueKind.Array } parts && parts.GetArrayLength() == 1 ? String(parts[0], "text") : null);

    /// <summary>Whether an Antigravity step calls the named tool.</summary>
    private static bool CallsTool(JsonElement step, string name) =>
        step.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array && calls.EnumerateArray().Any(call => String(call, "name") == name);

    /// <summary>The messages at the end of <paramref name="source"/>, oldest first: a file's end, or a session's newest rows.</summary>
    public static IReadOnlyList<TranscriptMessage> Messages(string tool, TranscriptSource source, int tailBytes = TailBytes) => tool switch
    {
        "opencode" when source.SessionId is { } session => OpenCode(source.Path, session),
        "grok" when source.SessionId is { } session => Grok(source, session),
        "opencode" or "grok" => [],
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

    /// <summary>
    /// How a Claude Code lead's last turn stands, by the transcript as it is now: over only where Claude Code's own note of a turn's end is the last thing of
    /// the conversation's. Its other notes, titles, modes and the user's own commands are written at any time and say nothing.
    /// </summary>
    public static LeadRest ClaudeRest(TranscriptSource source, int tailBytes = TailBytes)
    {
        var rest = LeadRest.Unknown;
        // Something was put in for the model to go on with, and it has not written since.
        var goesOn = false;
        try
        {
            if (RecordsAtEnd(source.Path, tailBytes, out _) is not { } records) return LeadRest.Working;
            foreach (var (_, text) in records)
            {
                using var document = JsonDocument.Parse(text);
                var line = document.RootElement;
                if (line.ValueKind != JsonValueKind.Object || (line.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True)) continue;
                switch (String(line, "type"))
                {
                    case "api-request" or "call-started": rest = LeadRest.Working; break;
                    case "user":
                        var message = line.TryGetProperty("message", out var held) && held.ValueKind == JsonValueKind.Object ? held : default;
                        if (message.ValueKind != JsonValueKind.Object) break;
                        var said = ClaudeUserWords(message, out var toolResult, out var cut);
                        if (cut || ClaudeInterrupt(said)) (rest, goesOn) = (LeadRest.Stopped, false);
                        else if (toolResult || said is not null && ClaudePrompt(line, said)) (rest, goesOn) = (LeadRest.Working, false);
                        // A Stop hook's feedback, or another note of Claude Code's own, has the turn go on, or begins one. The note beside a command of the user's does neither.
                        else if (said?.Trim() is { Length: > 0 } note && line.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True
                            && !note.StartsWith("<local-command-", StringComparison.Ordinal)) (rest, goesOn) = (LeadRest.Working, true);
                        break;
                    case "assistant" when line.TryGetProperty("isApiErrorMessage", out var failed) && failed.ValueKind == JsonValueKind.True:
                        rest = text.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) || text.Contains("usage limit", StringComparison.OrdinalIgnoreCase) ? LeadRest.Quota : LeadRest.Error;
                        break;
                    case "assistant": (rest, goesOn) = (LeadRest.Working, false); break;
                    case "system":
                        var subtype = String(line, "subtype");
                        if (GoesOn(subtype)) rest = LeadRest.Working;
                        // The hooks' summary is no end when one of them has continued the turn, as in TurnOver.
                        else if ((subtype == "turn_duration" || subtype == "stop_hook_summary" && !goesOn) && rest is LeadRest.Working or LeadRest.Unknown) rest = LeadRest.Ended;
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return LeadRest.Unknown; }
        return rest;
    }

    /// <summary>
    /// When Claude Code last ran SicTerm's Stop hook in this session, by its own record of it (<c>stop_hook_summary</c>, which names each hook it ran
    /// and how long it took); for a Stop whose report did not arrive. Null unless that record is the last thing of the session's: anything said,
    /// asked, queued or noted after it but what Claude Code notes at a turn's end, a record still being written or one that cannot be read
    /// leaves it unknown. The time is the earliest the hook can have begun.
    /// </summary>
    public static DateTimeOffset? StopHookRan(TranscriptSource source, int tailBytes = TailBytes)
    {
        List<(long Offset, string Line)>? records;
        try { records = RecordsAtEnd(source.Path, tailBytes, out _); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        DateTimeOffset? ran = null;
        foreach (var (_, text) in records ?? [])
        {
            JsonDocument document;
            try { document = JsonDocument.Parse(text); }
            catch (JsonException) { ran = null; continue; }
            using (document)
            {
                var line = document.RootElement;
                if (line.ValueKind != JsonValueKind.Object) { ran = null; continue; }
                if (line.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) continue;
                switch (String(line, "type"))
                {
                    case "attachment" when IsPromptSnapshot(line): break;
                    case "user" or "assistant" or "attachment" or "queue-operation" or null: ran = null; break;
                    case "system": ran = String(line, "subtype") switch { "stop_hook_summary" => Began(line), "turn_duration" or "away_summary" => ran, _ => null }; break;
                }
            }
        }
        return ran;

        static DateTimeOffset? Began(JsonElement line)
        {
            if (line.TryGetProperty("preventedContinuation", out var prevented) && prevented.ValueKind == JsonValueKind.True) return null;
            if (Time(String(line, "timestamp")) is not { } at || !line.TryGetProperty("hookInfos", out var hooks) || hooks.ValueKind != JsonValueKind.Array) return null;
            foreach (var hook in hooks.EnumerateArray())
                // As LinuxStatusLine.HookFor writes it.
                if (hook.ValueKind == JsonValueKind.Object && String(hook, "command")?.EndsWith("/sic' hook stop", StringComparison.Ordinal) == true
                    && hook.TryGetProperty("durationMs", out var took) && took.TryGetDouble(out var milliseconds) && milliseconds is >= 0 and <= 600_000)
                    return at - TimeSpan.FromMilliseconds(milliseconds);
            return null;
        }
    }

    /// <summary>
    /// Whether the turn a Claude Code session stopped at <paramref name="stoppedAt"/> is over by its own records: its end was noted
    /// (<c>turn_duration</c>, or the summary of the Stop hooks) and nothing of a turn came after. False when a turn went on after that Stop: a hook
    /// continued it, or another began. Null when that is not known: the records may not have reached that Stop yet, as while the reply is still to be
    /// written or its hooks run, so what is no later than it, or has no time, tells nothing. Nor is it known while something queued since, as a
    /// background task's notice, waits to be written as the message that begins a turn.
    /// </summary>
    public static bool? TurnOver(TranscriptSource source, DateTimeOffset stoppedAt, int tailBytes = TailBytes)
    {
        bool? over = null;
        // What was queued since and not taken back, and whether something was taken from the queue, whose message is still to come.
        var (queued, taken) = (new List<string>(), false);
        // A host's times are right within a moment, and an earlier turn's end is further off than that.
        var ended = stoppedAt - TimeSpan.FromSeconds(1);
        if (RecordsAtEnd(source.Path, tailBytes, out _) is not { } records) return null;
        foreach (var (_, text) in records)
        {
            JsonDocument document;
            try { document = JsonDocument.Parse(text); }
            catch (JsonException) { over = null; continue; }
            using (document)
            {
                var line = document.RootElement;
                if (line.ValueKind != JsonValueKind.Object || (line.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True)) continue;
                var at = Time(String(line, "timestamp"));
                bool? wentOn = at > stoppedAt ? false : null;
                switch (String(line, "type"))
                {
                    case "attachment" when IsPromptSnapshot(line): break;
                    case "queue-operation":
                        var words = String(line, "content") ?? "";
                        switch (String(line, "operation"))
                        {
                            case "enqueue" when at > ended: queued.Add(words); break;
                            case "dequeue" when at > ended: taken = true; break;
                            case "remove": queued.Remove(words); break;
                            // The user took back what they had queued; a notice is not theirs.
                            case "popAll": queued.RemoveAll(item => !IsNotice(item)); break;
                        }
                        break;
                    case "user" or "attachment" or "api-request" or "call-started": over = wentOn; break;
                    case "assistant":
                        over = line.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object && String(message, "stop_reason") is "tool_use" ? wentOn : null;
                        break;
                    case "system":
                        var subtype = String(line, "subtype");
                        // The hooks' summary is no end when one of them has continued the turn.
                        if (at > ended && (subtype == "turn_duration" || (subtype == "stop_hook_summary" && over != false))) over = true;
                        else if (GoesOn(subtype)) over = wentOn;
                        break;
                }
            }
        }
        return over == true && (taken || queued.Count > 0) ? null : over;
    }

    /// <summary>A note of Claude Code's that a turn goes on after: a compaction, whose summary follows it, and a task it runs at a set time.</summary>
    private static bool GoesOn(string? subtype) => subtype is "compact_boundary" or "microcompact_boundary" or "scheduled_task_fire";

    /// <summary>
    /// The complete records at a file's end, each with its byte offset; null when the last one has no line end yet (still being
    /// written). A tail begun mid-line drops that piece; <paramref name="truncated"/> says the file holds records before it.
    /// </summary>
    private static List<(long Offset, string Line)>? RecordsAtEnd(string path, int tailBytes, out bool truncated)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return RecordsAtEnd(stream, tailBytes, out truncated);
    }

    private static List<(long Offset, string Line)>? RecordsAtEnd(FileStream stream, int tailBytes, out bool truncated)
    {
        var start = Math.Max(0, stream.Length - tailBytes);
        truncated = start > 0;
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[stream.Length - start];
        var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var records = new List<(long, string)>();
        var from = 0;
        var first = true;
        for (var i = 0; i < count; i++)
        {
            if (buffer[i] != (byte)'\n') continue;
            var line = Encoding.UTF8.GetString(buffer, from, i - from).TrimEnd('\r');
            if (!(first && start > 0) && line.Trim().Length > 0) records.Add((start + from, line));
            first = false;
            from = i + 1;
        }
        // Bytes after the last line end: a record not finished yet.
        if (Encoding.UTF8.GetString(buffer, from, count - from).Trim().Length > 0) return null;
        return records;
    }

    /// <summary>Claude Code's copy of its own prompt, which it may write with a turn's last reply. Every other attachment is something the session was given.</summary>
    private static bool IsPromptSnapshot(JsonElement line) =>
        line.TryGetProperty("attachment", out var attachment) && attachment.ValueKind == JsonValueKind.Object && String(attachment, "type") == "prompt_snapshot";

    /// <summary>A record of a message the user submitted while a turn was under way, dated then.</summary>
    private static bool QueuedByUser(JsonElement line) => String(line, "operation") == "enqueue" && String(line, "content") is { Length: > 0 } words && !IsNotice(words);

    private static bool IsNotice(string words) => NoticeTags.Any(tag => words.AsSpan().TrimStart().StartsWith(tag, StringComparison.Ordinal));

    /// <summary>What a queued notice begins with: a background task's, a message of another conversation, agent or channel, a reminder. Anything else in a tag may be the user's own.</summary>
    private static readonly string[] NoticeTags = ["<task-notification>", "<agent-message", "<cross-session-message", "<teammate-message", "<channel source=", "<system-reminder>"];

    /// <summary>
    /// A Claude Code user record that begins a turn, classified exactly as the transcript reader classifies one
    /// (<see cref="ClaudeUserWords"/>, then <see cref="ClaudePrompt(JsonElement, string)"/>): the user's own words, never a tool's
    /// result, a hook's system reminder, a command or its output, a background task's notice, an interrupt, a note Claude Code adds
    /// itself (<c>isMeta</c>) or a compaction's summary.
    /// </summary>
    private static bool ClaudePrompt(JsonElement line) =>
        line.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
        && ClaudeUserWords(message, out var toolResult, out _) is { Length: > 0 } said && !toolResult && ClaudePrompt(line, said);

    /// <summary>How many of a session's newest messages a SQLite transcript is read for: more than <c>read</c> asks for at most.</summary>
    public const int SessionRows = 40;

    /// <summary>
    /// OpenCode: one session's newest user and assistant messages in opencode.db. A user message holds its text; since OpenCode
    /// 2.5 an assistant message's words are its "text" parts in session_part (its own content list is empty), and before it the
    /// "text" blocks of that list. The model is the message's own. Reasoning and tool calls are left out.
    /// </summary>
    /// <remarks>
    /// With <paramref name="after"/>, the session's rows after that seq instead, oldest first, a page of <see cref="MarkedRows"/>
    /// from <paramref name="skip"/> on, with how many rows it read in <paramref name="read"/> (<see cref="MarkedReply"/>, <see cref="Paged"/>).
    /// Each user message begins a turn, and an <c>idle</c> row that says its work failed ends it (<see cref="QuotaSignals.OpenCodeFailure"/>).
    /// With <paramref name="outcomes"/>, one that says it was stopped at a limit or interrupted does too.
    /// Without <paramref name="after"/>, such a row is said of the turn's last words (<see cref="QuotaSignals.OpenCodeEnded"/>).
    /// </remarks>
    private static IReadOnlyList<TranscriptMessage> OpenCode(string database, string session, long? after = null, int skip = 0,
        System.Runtime.CompilerServices.StrongBox<int>? read = null, bool noted = false, bool outcomes = false) => Sqlite(database, read, connection =>
    {
        // Before any row is asked for; no read, rather than an empty one.
        if (!OpenCodeHistoryReader.AreTables(connection, ["session_message"], "session_part")) return ([], -1);
        // The newest rows, or the rows after a baseline: the same filter for the messages and for their parts.
        var which = after is null ? " ORDER BY seq DESC LIMIT $rows" : " AND seq>$after ORDER BY seq LIMIT $rows OFFSET $skip";
        var limit = after is null ? SessionRows : MarkedRows;
        var types = after is null ? "'user','assistant'" : "'user','assistant','idle'";
        var rows = new List<(string Id, string Type, long Created, string Data, long Seq)>();
        // Every row the page read, counted only once all of it is read: a read that failed partway counts as no read (Paged).
        var count = 0;
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT id,type,time_created,data,seq FROM session_message WHERE session_id=$id AND type IN (" + types + ")" + which;
            query.Parameters.AddWithValue("$id", session);
            query.Parameters.AddWithValue("$rows", limit);
            if (after is { } seq) { query.Parameters.AddWithValue("$after", seq); query.Parameters.AddWithValue("$skip", skip); }
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                count++;
                if (!reader.IsDBNull(3)) rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? 0 : reader.GetInt64(2), reader.GetString(3), reader.GetInt64(4)));
            }
        }
        if (after is null)
        {
            rows.Reverse();
            // Beside the newest messages, not among them: they are as many as before.
            if (rows.Count > 0)
            {
                using var query = connection.CreateCommand();
                query.CommandText = "SELECT id,data,seq FROM session_message WHERE session_id=$id AND type='idle' AND seq>$first";
                query.Parameters.AddWithValue("$id", session);
                query.Parameters.AddWithValue("$first", rows[0].Seq);
                using var reader = query.ExecuteReader();
                while (reader.Read()) if (!reader.IsDBNull(1)) rows.Add((reader.GetString(0), "idle", 0, reader.GetString(1), reader.GetInt64(2)));
                rows.Sort((one, other) => one.Seq.CompareTo(other.Seq));
            }
        }
        var parts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (SqliteHistory.Columns(connection, "session_part").Contains("message_id"))
        {
            using var query = connection.CreateCommand();
            // The same rows as the messages' own query (its page among all its types of rows alike), so an offset picks the same page.
            query.CommandText = "SELECT message_id,data FROM session_part WHERE session_id=$id AND type='text' AND message_id IN (SELECT id FROM session_message WHERE session_id=$id AND type IN (" + types + ")" + which + ") ORDER BY message_id,ordinal";
            query.Parameters.AddWithValue("$id", session);
            query.Parameters.AddWithValue("$rows", limit);
            if (after is { } seq) { query.Parameters.AddWithValue("$after", seq); query.Parameters.AddWithValue("$skip", skip); }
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
        var turn = 0;
        foreach (var (id, type, created, data, seq) in rows)
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            var at = created > 0 ? SqliteHistory.FromUnixMilliseconds(created) : null;
            if (type == "user")
            {
                if ((TranscriptReader.Text(root, "text") is { Length: > 0 } words ? words : noted ? Attached : null) is { } said) messages.Add(new("user", said, at, null) { StartsTurn = true, End = seq });
                turn = messages.Count;
                continue;
            }
            if (type == "idle" && after is null)
            {
                if (messages.Count > turn) messages[^1] = QuotaSignals.OpenCodeEnded(messages[^1], root);
                continue;
            }
            if (type == "idle")
            {
                if (QuotaSignals.OpenCodeFailure(root) is { } failure) messages.Add(new("turn", "", at, null) { EndsTurn = true, Failure = failure, End = seq });
                else if (outcomes && QuotaSignals.OpenCodeEnded(new("turn", "", at, null) { End = seq }, root) is var ended && (ended.Aborts || ended.Failure is not null)) messages.Add(ended with { EndsTurn = !ended.Aborts });
                continue;
            }
            var text = parts.TryGetValue(id, out var list) ? string.Join("\n", list) : TranscriptReader.ReadText(TranscriptReader.Property(root, "content"));
            // A message that finished to call tools ("finish":"tool-calls") is progress: the turn goes on after it.
            var finish = TranscriptReader.Text(root, "finish");
            var tools = finish == "tool-calls";
            if (text.Length > 0) messages.Add(new("assistant", text, at, TranscriptReader.Text(TranscriptReader.Property(root, "model"), "id")) { UsesTool = tools, Final = finish == "stop", End = seq });
            else if (tools && after is not null) messages.Add(new("turn", "", at, null) { UsesTool = true, End = seq });
        }
        return (messages, count);
    });

    /// <summary>
    /// The verified Grok session a transcript source names: its database must be <c>session.sqlite</c> in a folder named by the
    /// source's session id. Null when it does not, or when the session cannot be read this time; the caller keeps what it had.
    /// Verified in full on every call, unless <paramref name="shown"/> says the turns are only shown (the lead's <c>read</c>): a turn's
    /// count and its reply are never taken from memory (<see cref="GrokHistoryReader.ReadFolder"/>).
    /// </summary>
    private static GrokSession? GrokSessionOf(TranscriptSource source, string session, bool shown = false)
    {
        if (!CanonicalGuid.IsValid(session) || Path.GetDirectoryName(source.Path) is not { } folder
            || !string.Equals(Path.GetFileName(folder), session, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(source.Path), GrokSessionDecoder.DatabaseFile, StringComparison.OrdinalIgnoreCase)) return null;
        return GrokHistoryReader.ReadFolder(folder, shown: shown) is { Status: GrokReadStatus.Ready, Session: { } read } ? read : null;
    }

    /// <summary>
    /// Grok: the newest turns of a verified session (<see cref="GrokHistoryReader"/>), each its user's request and, once the turn's
    /// record says it ended, its visible reply with the turn's model. A reply whose turn has not ended is left out: Grok writes
    /// the reply before the turn's end, and the reply alone is no end.
    /// </summary>
    private static IReadOnlyList<TranscriptMessage> Grok(TranscriptSource source, string session)
    {
        if (GrokSessionOf(source, session, shown: true) is not { } read) return [];
        var messages = new List<TranscriptMessage>();
        foreach (var turn in read.Turns.Skip(Math.Max(0, read.Turns.Count - SessionRows / 2)))
        {
            if (turn.UserText.Length > 0) messages.Add(new("user", turn.UserText, turn.UserAt, null));
            if (turn.Complete && turn.Reply.Length > 0) messages.Add(new("assistant", turn.Reply, turn.EndedAt ?? turn.ReplyAt, turn.Model));
        }
        return messages;
    }

    /// <summary>
    /// The Grok session <paramref name="source"/> names, read and verified in full now; null when it cannot be read this time. A look
    /// reads it once and gives it to each reader it asks (<see cref="Position"/>, <see cref="MarkedReply"/>,
    /// <see cref="AfterPosition"/>, a hand-back's), so all of them speak of the same state and the database is copied and verified once.
    /// </summary>
    public static GrokSession? GrokSnapshot(TranscriptSource source) => source.SessionId is { } session ? GrokSessionOf(source, session) : null;

    /// <summary>Whether <paramref name="snapshot"/> holds the request <paramref name="expect"/> waits on, ended or not: Grok took it.</summary>
    public static bool GrokRequestTaken(GrokSession snapshot, TurnExpectation expect) => expect.Marker.Trim() is { Length: > 0 } marker
        && snapshot.Turns.Skip((int)Math.Clamp(expect.Baseline, 0, int.MaxValue)).Any(turn => Requests(turn.UserText, marker));

    /// <summary>
    /// How many turns the Grok session holds now, taken before a message is sent so the reply is looked for only in a turn after
    /// them; null when the session cannot be read this time.
    /// </summary>
    public static int? GrokTurnCount(TranscriptSource source) =>
        GrokSnapshot(source)?.Turns.Count;

    /// <summary>
    /// What shows, without a read of the session, that a Grok session was written: when its meta.json was last written, and its
    /// length. Grok writes that file last, so a turn's end always moves it. Null for any other agent and when there is no such file yet.
    /// </summary>
    public static (long Written, long Length)? ChangeStamp(string tool, TranscriptSource source)
    {
        if (tool != "grok" || Path.GetDirectoryName(source.Path) is not { Length: > 0 } folder) return null;
        try { return new FileInfo(Path.Combine(folder, GrokSessionDecoder.MetaFile)) is { Exists: true } meta ? (meta.LastWriteTimeUtc.Ticks, meta.Length) : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The reply to one dispatched message in a Grok session: the first turn at or after <paramref name="baseline"/> whose user
    /// request holds <paramref name="marker"/> (the nonce of the message's own task file), once that same turn's record
    /// says it ended (<see cref="GrokTurn.Complete"/>) and it has visible text. Null until then, and whenever the session cannot be
    /// read: no other turn's reply, and never the newest reply in the session as such, is taken for it.
    /// </summary>
    /// <remarks>
    /// With <paramref name="requests"/>, a turn's request must pass it, not merely hold the marker (<see cref="MarkedReply"/> passes
    /// <see cref="Requests"/>: the marker in the pointer's own file name, not quoted anywhere in a message).
    /// </remarks>
    public static GrokTurnEvidence? GrokTurnReply(TranscriptSource source, int baseline, string marker, Func<string, bool>? requests = null, GrokSession? snapshot = null)
    {
        if (marker.Trim().Length == 0 || (snapshot ?? GrokSnapshot(source)) is not { } read) return null;
        var turn = read.Turns.Skip(Math.Max(0, baseline)).FirstOrDefault(each => requests is null
            ? each.UserText.Contains(marker.Trim(), StringComparison.Ordinal) : requests(each.UserText));
        if (turn is not { Complete: true, Reply.Length: > 0 }) return null;
        return new GrokTurnEvidence(turn.Index, turn.TurnId, turn.Reply, turn.Model, turn.EndedAt);
    }

    /// <summary>
    /// A read of OpenCode's database, read-only and with nothing made beside it; a database that cannot be read, or rows that do not parse, yield nothing. How many rows
    /// <paramref name="read"/> says it read is in <paramref name="counted"/> only once the read held: it may be made more than once, and what one that did not hold counted
    /// is no page that was read (<see cref="Paged"/>), which is -1.
    /// </summary>
    internal static IReadOnlyList<TranscriptMessage> Sqlite(string database, System.Runtime.CompilerServices.StrongBox<int>? counted,
        Func<Microsoft.Data.Sqlite.SqliteConnection, (IReadOnlyList<TranscriptMessage> Messages, int Count)> read)
    {
        if (counted is not null) counted.Value = -1;
        if (!File.Exists(database)) return [];
        try
        {
            var (messages, count) = OpenCodeHistoryReader.ReadDatabase(database, read);
            if (counted is not null) counted.Value = count;
            return messages;
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or InvalidDataException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or OverflowException or ArgumentOutOfRangeException)
        {
            return [];
        }
    }

    /// <summary>
    /// The session of a sub-agent of <paramref name="tool"/>, one that names its session itself (<see cref="ChildLink"/>): the one begun since
    /// <paramref name="since"/> whose first request points at a brief in <paramref name="folder"/>, the sub-agent's own, that carries
    /// <paramref name="nonce"/>. What else a session holds, the same line quoted or typed later among that, says nothing.
    /// </summary>
    public static ChildSearch FindChildSession(string tool, string home, string folder, string nonce, DateTimeOffset since) =>
        folder.Length == 0 || nonce.Length == 0 ? default : FindChildSession(tool, home, file => IsBrief(file, folder, nonce), since);

    /// <summary>The same by whether <paramref name="isIts"/> takes the path of the brief.</summary>
    internal static ChildSearch FindChildSession(string tool, string home, Func<string, bool> isIts, DateTimeOffset since)
    {
        var found = new List<TranscriptSource>();
        var unread = false;
        try
        {
            // A history that is not there now is not one that holds nothing.
            if (!ChildLink.NamesItself(tool) || !Directory.Exists(home)) return default;
            foreach (var file in tool == "codex" ? CodexRollouts(home, since) : AgyTranscripts(home))
            {
                try { if (File.GetLastWriteTimeUtc(file) >= since.UtcDateTime.AddSeconds(-2) && BeganWith(tool, file, isIts)) found.Add(new(file)); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { unread = true; }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { unread = true; }
        return found.Count switch
        {
            0 => new(unread ? ChildFound.Unread : ChildFound.Nothing),
            1 => new(ChildFound.One, found[0].SessionOf(tool), found[0]),
            _ => new(ChildFound.Several)
        };
    }

    /// <summary>Whether a file is a sub-agent's first brief: in a folder of its own, here or on another host, its name ending with the marker (<see cref="TaskFiles.FileName"/>).</summary>
    private static bool IsBrief(string file, string folder, string nonce) =>
        file.Split('/', '\\') is [.. var folders, var name] && name.EndsWith("-" + nonce + ".md", StringComparison.Ordinal) && folders.Contains(folder, StringComparer.Ordinal);

    /// <summary>
    /// What the first request of <paramref name="session"/> carries when it is a lead's to a sub-agent: whichever pane is linked to it, it is that
    /// sub-agent's. Of an agent that names its session itself. Not read when it could not be, or no such session is there.
    /// </summary>
    /// <param name="known">Where the transcript was last found.</param>
    public static (bool Read, string? Marker) FirstMarker(string tool, string home, string session, string? known = null)
    {
        if (!ChildLink.NamesItself(tool) || !AgentLaunchBuilder.IsExactSessionId(tool, session)) return default;
        try
        {
            if ((tool == "agy" ? AgyTranscript(home, session) : CodexRollout(home, session, known)) is not { } path || !File.Exists(path)) return default;
            var name = FirstBrief(tool, path) is { } brief ? Path.GetFileNameWithoutExtension(brief.Split('/', '\\')[^1]) : "";
            // One that began with a second opinion's file is no lead's.
            return (true, !name.StartsWith(Consult.ConsultPacket.FilePrefix, StringComparison.Ordinal) && name[(name.LastIndexOf('-') + 1)..] is var marker && SavedTeam.IsMarker(marker) ? marker : null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return default; }
    }

    /// <summary>The one rollout of <paramref name="session"/> by its name, among those Codex has archived too, reached by no link; null when there is none, or more than one.</summary>
    public static string? CodexRollout(string codexHome, string session, string? known)
    {
        if (known is not null && CodexSessionIndex.SessionIdOf(known) == session && File.Exists(known)) return known;
        var anywhere = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        return new[] { "sessions", "archived_sessions" }.SelectMany(folder => Listed(() => Directory.GetFiles(Path.Combine(codexHome, folder), "rollout-*-" + session + ".jsonl", anywhere))).ToArray() is [var one] ? one : null;
    }

    /// <summary>The rollouts in the day folders of <paramref name="since"/>, the next day (a start right before midnight) and today, and those Codex has archived.</summary>
    private static IEnumerable<string> CodexRollouts(string codexHome, DateTimeOffset since)
    {
        var days = new[] { since.LocalDateTime.Date, since.LocalDateTime.Date.AddDays(1), DateTime.Now.Date }.Distinct();
        return days.Select(day => Path.Combine(codexHome, "sessions", day.ToString("yyyy"), day.ToString("MM"), day.ToString("dd"))).Append(Path.Combine(codexHome, "archived_sessions"))
            .SelectMany(folder => Listed(() => Directory.GetFiles(folder, "rollout-*.jsonl")));
    }

    /// <summary>What a folder holds; nothing when it is not there. One that cannot be read says so.</summary>
    private static string[] Listed(Func<string[]> list)
    {
        try { return list(); }
        catch (DirectoryNotFoundException) { return []; }
    }

    /// <summary>Whether the first request of a Codex or Antigravity session points at a brief <paramref name="isIts"/> takes.</summary>
    /// <exception cref="JsonException">A line before the first request cannot be read, and may be it.</exception>
    private static bool BeganWith(string tool, string path, Func<string, bool> isIts) => FirstBrief(tool, path) is { } file && isIts(file);

    /// <summary>
    /// The brief that the first request of a Codex or Antigravity session points at; null when it is no such request, or there is none yet. Told by the
    /// messages alone, so whatever the agent writes before the first one, instructions of any length, does not put it out of reach.
    /// </summary>
    /// <exception cref="JsonException">A line before the first request cannot be read, and may be it.</exception>
    private static string? FirstBrief(string tool, string path)
    {
        var state = new ParseState();
        var started = false;
        foreach (var line in LinesFrom(path, 0))
        {
            // Codex's few records that count, looked for before a line is parsed.
            if (tool == "codex" && !FirstTurnRecords.Any(kind => line.Contains(kind, StringComparison.Ordinal))) continue;
            TranscriptMessage? record;
            using (var document = JsonDocument.Parse(line))
            {
                try { record = tool == "codex" ? Codex(document.RootElement, state) : Agy(document.RootElement, state); }
                catch (InvalidOperationException) { continue; }
            }
            if (record is { Role: "user", IsUserPrompt: true }) return FileOf(record.Text, first: true);
            // A first turn that is over, or cut off, asked for nothing.
            if (tool != "codex" || record is null) continue;
            if (record.EndsTurn || record.Aborts || record.StartsTurn && started) return null;
            started |= record.StartsTurn;
        }
        return null;
    }

    private static readonly string[] FirstTurnRecords = ["task_started", "user_message", "UserMessage", "task_complete", "turn_aborted"];

    /// <summary>
    /// <paramref name="path"/> when it is a rollout under <paramref name="codexHome"/>'s sessions, reached by no link, that began with
    /// <paramref name="brief"/> (<see cref="BeganWith"/>); null for any other file.
    /// </summary>
    internal static string? CodexTranscript(string codexHome, string brief, string? path)
    {
        try { return CodexFile(codexHome, path) is { } file && BeganWith("codex", file, asked => asked == brief) ? file : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>The one rollout under <paramref name="codexHome"/>'s sessions, reached by no link, that is of <paramref name="session"/> by its name and by what it holds.</summary>
    /// <param name="known">Where it was last found.</param>
    /// <param name="files">A test's own; the system's when null.</param>
    /// <remarks>
    /// Codex begins a rollout with what names its session. One that does not do so within <see cref="CodexHeader"/> is of none, and no more of it is read. Nor is
    /// anything but a regular file, which is refused before it is waited for (<see cref="AgentFiles.OpenOwn"/>).
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="stop"/> was cancelled while the folders were looked through.</exception>
    internal static string? CodexOfSession(string codexHome, string session, string? known, IPlainFiles? files = null, CancellationToken stop = default)
    {
        if (!AgentLaunchBuilder.IsExactSessionId("codex", session)) return null;
        bool Its(string? path) => path is not null && CodexSessionIndex.SessionIdOf(path) == session;
        try
        {
            if (!Its(known))
            {
                var found = Listed(() => RolloutsNamed(Path.Combine(codexHome, "sessions"), session, MostListed, stop));
                known = found.Length == 1 ? found[0] : null;
            }
            if (CodexFile(codexHome, known) is not { } file || !Its(file)) return null;
            using var stream = AgentFiles.OpenOwn(file, files);
            return TranscriptReader.ReadSessionId("codex", stream, CodexHeader) == session ? file : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return null; }
    }

    /// <summary>How many files and folders are looked through for a session's rollout at the most: far more than years of use leave.</summary>
    internal const int MostListed = 500_000;

    /// <summary>The rollouts under <paramref name="folder"/> named for <paramref name="session"/>, no link followed; two at the most, since more than one is none.</summary>
    /// <exception cref="IOException">There is more there than <paramref name="most"/>: whether another is named for it is not known.</exception>
    internal static string[] RolloutsNamed(string folder, string session, int most, CancellationToken stop)
    {
        var (name, seen) = ("rollout-*-" + session + ".jsonl", 0);
        // Asked of every entry there is, whatever it is named: between two that match there may be any number.
        bool Looked()
        {
            stop.ThrowIfCancellationRequested();
            return ++seen <= most ? true : throw new IOException("There are too many files to look through.");
        }
        return new FileSystemEnumerable<string>(folder, (ref FileSystemEntry entry) => entry.ToSpecifiedFullPath(),
            new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => Looked() && !entry.IsDirectory && FileSystemName.MatchesSimpleExpression(name, entry.FileName, ignoreCase: OperatingSystem.IsWindows())
        }.Take(2).ToArray();
    }

    /// <summary>How many characters of a rollout's beginning are looked through for its session. Its first record holds Codex's instructions too: some 20,000 characters in December 2026.</summary>
    internal const int CodexHeader = 4 * 1024 * 1024;

    /// <summary><paramref name="path"/> when it is a rollout under <paramref name="codexHome"/>'s sessions that no link leads to; null for any other file.</summary>
    private static string? CodexFile(string codexHome, string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var sessions = Path.Combine(Path.GetFullPath(codexHome), "sessions");
            var file = Path.GetFullPath(path);
            var name = Path.GetFileName(file);
            if (!file.StartsWith(sessions + Path.DirectorySeparatorChar, LocalPaths.Comparison) || !name.StartsWith("rollout-", StringComparison.Ordinal) || !name.EndsWith(".jsonl", StringComparison.Ordinal)) return null;
            for (var entry = file; entry is not null && entry.Length >= sessions.Length; entry = Path.GetDirectoryName(entry))
                if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint)) return null;
            return File.Exists(file) ? file : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    /// <summary>Every conversation's transcript, whether or not it is there yet.</summary>
    private static IEnumerable<string> AgyTranscripts(string agyHome) =>
        Listed(() => Directory.GetDirectories(Path.Combine(agyHome, "brain"))).Select(folder => Path.Combine(folder, ".system_generated", "logs", "transcript_full.jsonl"));

    /// <summary>Antigravity's transcript for a known conversation id.</summary>
    public static string AgyTranscript(string agyHome, string conversationId) => Path.Combine(agyHome, AgyPlace(conversationId));

    private static string AgyPlace(string conversationId) => Path.Combine("brain", conversationId, ".system_generated", "logs", "transcript_full.jsonl");

    /// <summary>
    /// Makes sure that an open file is the transcript of <paramref name="conversationId"/>. Nothing in it says so, only its place does: so it has to stand there itself, with no
    /// link on the way from Antigravity's home, and to stand nowhere else (<see cref="FolderIdentity.StandsIn"/>).
    /// </summary>
    /// <exception cref="IOException">It is not, or that cannot be told.</exception>
    internal static void CheckAgyTranscript(FileStream file, string agyHome, string conversationId)
    {
        if (!FolderIdentity.StandsIn(file.SafeFileHandle, agyHome, AgyPlace(conversationId))) throw new IOException("It is reached through a link, and may be another conversation's.");
    }

    private static IReadOnlyList<string> TailLines(string path, int tailBytes)
    {
        try { return ReadTail(path, tailBytes); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IReadOnlyList<string> ReadTail(string path, int tailBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // Asked for once: the file may be cut short meanwhile, and would then end before the start.
        var length = stream.Length;
        var start = Math.Max(0, length - tailBytes);
        // Whether the tail begins within a line, its line break included: only the byte before it tells.
        var cut = false;
        if (start > 0)
        {
            stream.Seek(start - 1, SeekOrigin.Begin);
            cut = stream.ReadByte() != '\n';
        }
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[length - start];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var whole = 0;
        if (cut)
        {
            // What is left of that line goes, be it no more than its line break. The line after it is whole, and stays.
            var end = Array.IndexOf(buffer, (byte)'\n', 0, read);
            whole = end < 0 ? read : end + 1;
        }
        // The last line may still be being written, and fails to parse.
        return Encoding.UTF8.GetString(buffer, whole, read - whole).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>Whether <paramref name="offset"/> lies inside a line, so that what <see cref="LinesFrom"/> gives first is the rest of one.</summary>
    private static bool CutsLine(string path, long offset)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (offset <= 0 || offset >= stream.Length) return false;
        stream.Seek(offset - 1, SeekOrigin.Begin);
        return stream.ReadByte() != '\n' && stream.ReadByte() is not ('\r' or '\n');
    }

    /// <summary>
    /// The lines of a transcript file from <paramref name="offset"/> on, read as they come rather than all at once. A file shorter
    /// than the offset was replaced, and is read from its start: the marker alone then tells the request. A first line cut by the
    /// offset fails to parse and is passed over.
    /// </summary>
    private static IEnumerable<string> LinesFrom(string path, long offset) => RecordsFrom(path, offset).Select(record => record.Line);

    /// <summary><see cref="LinesFrom"/>, each line with where the file stands after it, its line break included.</summary>
    private static IEnumerable<(string Line, long? End)> RecordsFrom(string path, long offset)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var at = offset > 0 && offset <= stream.Length ? offset : 0;
        stream.Seek(at, SeekOrigin.Begin);
        var first = at == 0;
        var buffer = new byte[64 * 1024];
        using var line = new MemoryStream();
        for (int read; (read = stream.Read(buffer, 0, buffer.Length)) > 0;)
        {
            for (var from = 0; from < read;)
            {
                var found = Array.IndexOf(buffer, (byte)'\n', from, read - from);
                var to = found < 0 ? read : found + 1;
                line.Write(buffer, from, to - from);
                at += to - from;
                from = to;
                if (found >= 0 && Taken() is { } whole) yield return (whole, at);
            }
        }
        if (Taken() is { } last) yield return (last, at);

        // What has been gathered as text, less its line break and a mark at the start of the file; null for an empty line.
        string? Taken()
        {
            var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
            if (first && bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
            first = false;
            var text = Encoding.UTF8.GetString(bytes).Trim();
            line.SetLength(0);
            return text.Length > 0 ? text : null;
        }
    }

    /// <summary>
    /// Claude Code: a line of type "assistant" holds one content block of a message; the blocks of one message share its id. A
    /// message's text is its text blocks, joined, and it is final when its stop reason is end_turn. A typed prompt or a background
    /// task's notice begins a turn; an interrupt line cuts the turn off.
    /// </summary>
    private static TranscriptMessage? Claude(JsonElement line, List<TranscriptMessage> messages, ParseState state)
    {
        var type = String(line, "type");
        if (type is not ("assistant" or "user") || !line.TryGetProperty("message", out var message)) return null;
        if (line.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) return null;
        var at = Time(String(line, "timestamp"));
        if (type == "user")
        {
            var said = ClaudeUserWords(message, out var toolResult, out var interruptedTool);
            // A tool's result is no request: an interrupt during a tool call comes as a text block beside it.
            if (toolResult) return interruptedTool ? new TranscriptMessage("user", "", at, null) { IsUserPrompt = false, Aborts = true } : null;
            if (said is not { Length: > 0 }) return null;
            var prompt = ClaudePrompt(line, said);
            return new TranscriptMessage("user", said, at, null)
            {
                IsUserPrompt = prompt, Aborts = ClaudeInterrupt(said),
                StartsTurn = prompt || said.TrimStart().StartsWith("<task-notification>", StringComparison.Ordinal)
            };
        }
        if (!message.TryGetProperty("content", out var blocks) || blocks.ValueKind != JsonValueKind.Array) return null;
        // Claude Code's own notice of a failed request ("isApiErrorMessage": true, with "apiError" and the model "<synthetic>"), a
        // usage limit among them, is no reply.
        if (line.TryGetProperty("isApiErrorMessage", out var failed) && failed.ValueKind == JsonValueKind.True) return null;
        var text = string.Join("\n", blocks.EnumerateArray().Where(block => String(block, "type") == "text").Select(block => String(block, "text") ?? ""));
        // Every line of a message carries the message's stop reason: tool_use on words written before a tool call, end_turn on the
        // final reply. A line with a tool call, or of a message that stops for one, is progress.
        var tools = String(message, "stop_reason") == "tool_use" || blocks.EnumerateArray().Any(block => String(block, "type") == "tool_use");
        var id = String(message, "id");
        if (text.Length == 0)
        {
            if (!tools) return null;
            state.ClaudeId = id;
            return new TranscriptMessage("turn", "", at, null) { UsesTool = true };
        }
        var model = String(message, "model");
        // Text blocks of the same message, written as separate lines, make one reply.
        if (id is not null && messages.Count > 0 && messages[^1] is { Role: "assistant" } previous && previous.Model == model && state.ClaudeId == id)
        {
            messages.RemoveAt(messages.Count - 1);
            text = previous.Text + "\n" + text;
            tools |= previous.UsesTool;
        }
        state.ClaudeId = id;
        return new TranscriptMessage("assistant", text, at, model) { UsesTool = tools };
    }

    /// <summary>Whether a transcript was written to a moment ago, so that a last line without an end may still get one.</summary>
    private static bool BeingWritten(string path)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.Length == 0) return false;
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() == '\n') return false;
        }
        return DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < CutOffAfter;
    }

    /// <summary>How long a line without an end has to stay so before it is taken for one that was cut off.</summary>
    internal static readonly TimeSpan CutOffAfter = TimeSpan.FromSeconds(5);

    /// <summary>Whether a line that cannot be read has the mark of something the user sent in it. In Claude Code's transcript a tool's result has it too, and says what it is.</summary>
    private static bool MayBeTheUsers(string tool, string line) => tool switch
    {
        "claude" => line.Contains("\"type\":\"user\"", StringComparison.Ordinal) && !line.Contains("\"tool_result\"", StringComparison.Ordinal) || line.Contains("\"operation\":\"enqueue\"", StringComparison.Ordinal),
        "codex" => line.Contains("\"user_message\"", StringComparison.Ordinal) || line.Contains("\"UserMessage\"", StringComparison.Ordinal),
        _ => line.Contains("\"USER", StringComparison.Ordinal)
    };

    /// <summary>
    /// A record of the Claude Code user's as <see cref="Rejoin"/> takes it. A skill or a command with a prompt of its own is a request, and any other command
    /// was at least done by hand. A command's output is neither, nor is the command SicTerm itself has it exit with: of those only the place is left.
    /// </summary>
    private static TranscriptMessage ClaudeCommand(TranscriptMessage message)
    {
        if (message.Role == "assistant") return message.Model == "<synthetic>" ? new("turn", "", message.At, null) : message;
        const string Name = "<command-name>";
        var said = message.Text.TrimStart();
        TranscriptMessage Nothing() => new(Passed, "", message.At, null);
        if (said.StartsWith("<local-command-", StringComparison.Ordinal)) return Nothing();
        // Its name and its words come in either order.
        if (said.StartsWith("<command-", StringComparison.Ordinal) && said.IndexOf(Name, StringComparison.Ordinal) is >= 0 and var named && IsExit(said[(named + Name.Length)..])) return Nothing();
        if (said.StartsWith("<command-message>", StringComparison.Ordinal)) return message with { Submitted = true };
        if (!said.StartsWith(Name, StringComparison.Ordinal)) return message;
        return new("turn", "", message.At, null) { ByHand = true };
    }

    /// <summary>The role of a record that says nothing of any turn.</summary>
    private const string Passed = "passed";

    private static bool IsExit(string command) => command.StartsWith("/exit<", StringComparison.Ordinal) || command.StartsWith("/quit<", StringComparison.Ordinal);

    /// <summary>
    /// What Claude Code notes beside its messages: that a turn is over, that it went on or other work began, a command, and a message the user queued
    /// behind a turn. One without any mark says only that something followed. Null for any other record.
    /// </summary>
    private static TranscriptMessage? ClaudeNote(JsonElement line)
    {
        if (line.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) return null;
        var at = Time(String(line, "timestamp"));
        return String(line, "type") switch
        {
            // A hook that had it go no further is no word of the agent's that it was done.
            "system" when String(line, "subtype") is "stop_hook_summary" or "turn_duration" =>
                new("turn", "", at, null) { Final = !(line.TryGetProperty("preventedContinuation", out var prevented) && prevented.ValueKind == JsonValueKind.True) },
            "system" when String(line, "subtype") is var subtype && GoesOn(subtype) => new("turn", "", at, null) { OtherWork = subtype == "scheduled_task_fire", Compacted = subtype != "scheduled_task_fire" },
            "system" when String(line, "subtype") == "local_command" && String(line, "content") is { } content && content.IndexOf("<command-name>", StringComparison.Ordinal) is >= 0 and var named
                && !IsExit(content[(named + "<command-name>".Length)..]) => new("turn", "", at, null) { ByHand = true },
            "assistant" when line.TryGetProperty("isApiErrorMessage", out var failed) && failed.ValueKind == JsonValueKind.True => new("turn", "", at, null),
            "attachment" when !IsPromptSnapshot(line) => new("turn", "", at, null),
            "api-request" or "call-started" => new("turn", "", at, null),
            "queue-operation" when QueuedByUser(line) => new("user", String(line, "content")!, at, null) { IsUserPrompt = false, Submitted = true },
            _ => null
        };
    }

    /// <summary>
    /// A Claude Code user record's words, as the transcript reader and <see cref="ClaudeRest"/> take them: its string content, or its
    /// text blocks joined (an image's "[Image #1]" among them), less text a hook added (a system reminder); "[Image]" for a prompt of
    /// attachments alone. <paramref name="toolResult"/>: the record carries a tool's result, so it is no request (null words), with
    /// <paramref name="interruptedTool"/> when an interrupt came beside it.
    /// </summary>
    private static string? ClaudeUserWords(JsonElement message, out bool toolResult, out bool interruptedTool)
    {
        toolResult = interruptedTool = false;
        var said = String(message, "content");
        if (said is null && message.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            if (parts.EnumerateArray().Any(part => String(part, "type") == "tool_result"))
            {
                toolResult = true;
                interruptedTool = parts.EnumerateArray().Any(part => String(part, "type") == "text" && ClaudeInterrupt(String(part, "text")));
                return null;
            }
            said = string.Join("\n", parts.EnumerateArray().Where(part => String(part, "type") == "text").Select(part => String(part, "text") ?? "")
                .Where(text => text.Trim().Length > 0 && !text.TrimStart().StartsWith("<system-reminder>", StringComparison.Ordinal)));
            if (said.Length == 0 && parts.EnumerateArray().Any(part => String(part, "type") is "image" or "document")) said = "[Image]";
        }
        return said;
    }

    // Claude also uses the user role for commands, interrupts and generated text. Keep these in
    // the lead's transcript excerpt without treating them as evidence that a draft was sent.
    private static bool ClaudePrompt(JsonElement line, string content)
    {
        if (line.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True
            || line.TryGetProperty("isCompactSummary", out var summary) && summary.ValueKind == JsonValueKind.True) return false;
        var text = content.Trim();
        return text.Length > 0
            && !text.StartsWith("<task-notification>", StringComparison.Ordinal)
            && !text.StartsWith("<local-command-", StringComparison.Ordinal)
            && !text.StartsWith("<command-name>", StringComparison.Ordinal)
            && !text.StartsWith("<command-message>", StringComparison.Ordinal)
            && !text.StartsWith("<bash-stdout>", StringComparison.Ordinal)
            && !text.StartsWith("<bash-stderr>", StringComparison.Ordinal)
            && !text.StartsWith("<system-reminder>", StringComparison.Ordinal)
            && !ClaudeInterrupt(text);
    }

    /// <summary>
    /// What a record says of the user: a prompt that a scheduled task, a hook, another agent or a wake put in is not theirs, whatever began a turn with it. Claude Code names whose a message is
    /// (<c>origin</c>); one before that did not.
    /// </summary>
    internal static ClaudeUserRecord ClaudeUserSays(JsonElement line)
    {
        if (String(line, "type") is "attachment") return ClaudeUserRecord.Note;
        if (String(line, "type") is not "user" || !line.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return ClaudeUserRecord.None;
        var said = ClaudeUserWords(message, out var toolResult, out var cut);
        if (cut || ClaudeInterrupt(said)) return ClaudeUserRecord.Stopped;
        if (toolResult || said is null) return ClaudeUserRecord.None;
        if (line.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True) return ClaudeUserRecord.Note;
        if (line.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.Object) return String(origin, "kind") == "human" ? ClaudeUserRecord.Human : ClaudeUserRecord.Note;
        return ClaudePrompt(line, said) && String(line, "promptSource") != "system" ? ClaudeUserRecord.Unnamed : ClaudeUserRecord.None;
    }

    private static bool ClaudeInterrupt(string? text) => text?.Trim() is "[Request interrupted by user]" or "[Request interrupted by user for tool use]";

    /// <summary>The head of the user message that carries an answer to Codex's own question (request_user_input).</summary>
    internal const string CodexQuestionReply = "<send_user_message_question_reply>";

    /// <summary>
    /// Codex: the user's messages, and each turn's end (task_complete's last agent message), with the turn's model. A user message
    /// is an event_msg of type user_message (Codex 0.173) or an item_completed whose item is a UserMessage (0.179, which writes no
    /// user_message); the same words in both, one after the other, are one message. A turn begins at task_started, so a message
    /// within a turn (an answer to Codex's question, or the user steering it) begins none; turn_aborted cuts the turn off.
    /// </summary>
    private static TranscriptMessage? Codex(JsonElement line, ParseState state)
    {
        var at = Time(String(line, "timestamp"));
        if (!line.TryGetProperty("payload", out var payload)) return null;
        var type = String(line, "type");
        var kind = String(payload, "type");
        if (type == "turn_context") { state.CodexModel = String(payload, "model"); return null; }
        if (type != "event_msg") return null;
        switch (kind)
        {
            case "task_started":
                state.CodexUser = null;
                return new TranscriptMessage("turn", "", at, null) { StartsTurn = true };
            case "turn_aborted":
                return new TranscriptMessage("turn", "", at, null) { Aborts = true };
            case "task_complete":
                state.CodexUser = null;
                return new TranscriptMessage("assistant", String(payload, "last_agent_message") ?? "", at, state.CodexModel) { EndsTurn = true, Failure = CodexFailure(payload) };
            case "user_message" when String(payload, "message") is { Length: > 0 } said:
                return CodexUser(said, at, state);
            case "item_completed" when TranscriptReader.Property(payload, "item") is var item && String(item, "type") == "UserMessage"
                && item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array:
                var text = string.Join("\n", content.EnumerateArray().Where(part => String(part, "type") == "text").Select(part => String(part, "text") ?? ""));
                return text.Length > 0 ? CodexUser(text, at, state) : state.Noted && content.GetArrayLength() > 0 ? CodexUser(Attached, at, state) : null;
            case "user_message" when state.Noted:
                return CodexUser(Attached, at, state);
            default:
                return null;
        }
    }

    /// <summary>
    /// What a task_complete says the turn failed on, by its error's own type (Codex 0.179.0): a usage limit whatever else it holds, any other error when
    /// the turn has no last words. unauthorized is the one other type a rollout was seen to hold; the rest are unknown.
    /// </summary>
    private static string? CodexFailure(JsonElement end)
    {
        if (!end.TryGetProperty("error", out var error) || error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        var type = error.ValueKind == JsonValueKind.Object ? String(error, "codex_error_info") : null;
        if (type == "usage_limit_exceeded") return QuotaSignals.ClaudeQuotaError;
        return String(end, "last_agent_message") is { Length: > 0 } ? null : type == "unauthorized" ? "authentication_failed" : "unknown";
    }

    /// <summary>Stands for a message of attachments without a word.</summary>
    private const string Attached = "[Image]";

    private static TranscriptMessage? CodexUser(string said, DateTimeOffset? at, ParseState state)
    {
        if (state.CodexUser == said) return null;
        state.CodexUser = said;
        // SicTerm's own, left in Codex's queue: nobody's message, though it begins a turn.
        if (Teams.CodexWake.IdOf(said) is not null) return new TranscriptMessage("host", said, at, null);
        return new TranscriptMessage("user", said, at, null) { IsUserPrompt = !said.TrimStart().StartsWith(CodexQuestionReply, StringComparison.Ordinal) };
    }

    /// <summary>
    /// What one read carries from line to line: the Claude Code message being joined, Codex's model and its last user message,
    /// and whether Antigravity's last model step was a reply that called no tool.
    /// </summary>
    private sealed class ParseState { public bool Noted; public string? ClaudeId; public string? CodexModel; public string? CodexUser; public bool AgyAnswered; }

    /// <summary>
    /// Antigravity: a model step with words and no tool calls is a reply; a user step is the user's input, and begins a turn. A
    /// system message (one of agy's own background tasks reporting) begins a turn only after a reply: mid-turn, it is part of it.
    /// </summary>
    private static TranscriptMessage? Agy(JsonElement line, ParseState state)
    {
        var at = Time(String(line, "created_at"));
        var source = String(line, "source");
        var type = String(line, "type");
        if (source == "MODEL")
        {
            var calls = line.TryGetProperty("tool_calls", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0;
            if (type == "PLANNER_RESPONSE") state.AgyAnswered = !calls;
            if (type == "PLANNER_RESPONSE" && !calls && String(line, "content") is { Length: > 0 } text) return new TranscriptMessage("assistant", text, at, String(line, "model")) { Final = true };
            return null;
        }
        // agy 1.5 writes the user's input as source USER_EXPLICIT, type USER_INPUT, with the request inside <USER_REQUEST> tags.
        if (source is "USER" or "USER_EXPLICIT" && (String(line, "content") is { Length: > 0 } words ? words : state.Noted ? Attached : null) is { } said) { state.AgyAnswered = false; return new TranscriptMessage("user", said, at, null) { StartsTurn = true }; }
        if (source == "SYSTEM" && type == "SYSTEM_MESSAGE" && state.AgyAnswered) { state.AgyAnswered = false; return new TranscriptMessage("turn", "", at, null) { StartsTurn = true }; }
        return null;
    }

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Time(string? text) =>
        text is not null && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}

/// <summary>How a lead's last turn stands (<see cref="TranscriptTail.ClaudeRest"/>).</summary>
public enum LeadRest
{
    /// <summary>The transcript could not be read, or holds no turn.</summary>
    Unknown,
    Working,
    Ended,
    /// <summary>The user stopped it.</summary>
    Stopped,
    /// <summary>It failed.</summary>
    Error,
    /// <summary>It failed at the usage limit.</summary>
    Quota
}
