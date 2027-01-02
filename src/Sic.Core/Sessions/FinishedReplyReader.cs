using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions.Live;
using Sic.Core.Teams;

namespace Sic.Core.Sessions;

/// <summary>What a read of a conversation's finished replies came to.</summary>
public enum FinishedReplyStatus
{
    /// <summary>There is at least one.</summary>
    Ready,
    /// <summary>The conversation was read and has none; with <see cref="FinishedReplyResult.HasEarlier"/>, none in the part of it that is read.</summary>
    None,
    /// <summary>The conversation was not found where its agent keeps them.</summary>
    Missing,
    /// <summary>It could not be read this time: a record still being written or damaged at its end, or a file held or replaced meanwhile.</summary>
    Unavailable,
    /// <summary>It is on another host, which SicTerm has no connection to now.</summary>
    Offline,
    /// <summary>The newest reply is longer than a host's answer may be. No part of it is given.</summary>
    TooLong
}

/// <summary>A reply an agent finished, whole and as it wrote it.</summary>
/// <param name="TurnKey">Names its turn within the session: the agent's own id for it where there is one.</param>
/// <param name="EndedAt">By the clock of the machine the agent runs on.</param>
public sealed record FinishedReply(string SessionId, string TurnKey, string Markdown, DateTimeOffset? EndedAt, string? Model)
{
    /// <summary>Its turn was begun by a wake of SicTerm's in Codex's queue (<see cref="CodexWake"/>), and the user wrote nothing in it: it answers no message of theirs.</summary>
    public bool Woken { get; init; }

    // A conversation's text is nobody's to log.
    public override string ToString() => nameof(FinishedReply) + " { " + TurnKey + " }";
}

/// <param name="Replies">The newest first.</param>
/// <param name="NewerWorkInProgress">Something came after the newest of them that has no finished reply: a turn that runs, failed or was stopped. They are then earlier replies, and are to be named so.</param>
/// <param name="HasEarlier">There are finished replies before these, or there may be, in what was not read.</param>
public sealed record FinishedReplyResult(FinishedReplyStatus Status, IReadOnlyList<FinishedReply> Replies, bool NewerWorkInProgress, bool HasEarlier)
{
    internal static FinishedReplyResult Without(FinishedReplyStatus status) => new(status, [], false, false);

    public override string ToString() => nameof(FinishedReplyResult) + " { " + Status + ", " + Replies.Count + " }";
}

/// <summary>
/// The replies an agent finished in one conversation, from the agent's own record of it and only from there, whole: what Clean Copy copies. A reply counts only
/// once the record says its turn came to its end, by each agent's own rule:
/// <list type="bullet">
/// <item>Claude Code: the text blocks of one message, which stopped for <c>end_turn</c> and called no tool. A Stop hook that sent the agent back to work takes it away again.</item>
/// <item>Codex: the <c>last_agent_message</c> of a <c>task_complete</c> without an error, of a turn that was not aborted.</item>
/// <item>Antigravity: a done <c>PLANNER_RESPONSE</c> with words and no tool calls in <c>transcript_full.jsonl</c>, by the rules of <see cref="AgyTurn"/>.</item>
/// <item>OpenCode: an assistant message that finished with <c>stop</c>, in a turn whose <c>idle</c> row says it succeeded.</item>
/// <item>Grok: a turn of the verified session whose record says it ended.</item>
/// </list>
/// A file is read only while it says it is the conversation's, checked on the very file that is read, each time; one that holds records of another
/// conversation too yields nothing, as the import takes nothing from it. A file is read from its end, as much more of it as it takes to find what was asked for, up to <see cref="MostBytes"/>. Whatever cannot be made out yields no
/// reply, never a part of one. Runs where the files are: on this PC, and in a distribution as part of <c>sic bridge</c> (<see cref="HostHistory.FinishedRepliesAsync"/>).
/// </summary>
public static class FinishedReplyReader
{
    /// <summary>How much of a file's end is read at first, and at most.</summary>
    public const int FirstBytes = 512 * 1024, MostBytes = 8 * 1024 * 1024;
    /// <summary>The most replies that may be asked for.</summary>
    public const int Most = 5;
    private const int FirstRows = 40;
    /// <summary>How long a file that was being written is left before it is read once more.</summary>
    private static readonly TimeSpan Again = TimeSpan.FromMilliseconds(120);

    /// <summary>The newest finished replies of <paramref name="session"/>, as many as <paramref name="count"/> (1 to <see cref="Most"/>). Does not throw for a history that cannot be read.</summary>
    /// <param name="home">The agent's history home, on the machine this runs on.</param>
    /// <param name="known">Where the conversation was last found, for an agent that keeps each in a file of its own. It is checked, and looked for by its id otherwise.</param>
    public static FinishedReplyResult Read(string tool, string home, string session, string? known = null, int count = 1, CancellationToken cancellationToken = default) =>
        Read(tool, home, session, known, count, null, cancellationToken);

    /// <summary>Whether a conversation's history may be looked at for a copy: neither its home nor where it was last found leads into a WSL distribution, which the look alone would start.</summary>
    public static bool MayLook(string? home, Conversation? entry) =>
        WindowsFolders.MayLook(home) && WindowsFolders.MayLook(entry?.HistoryDirectory) && WindowsFolders.MayLook(entry?.SourcePath);

    /// <summary><see cref="ResumeSource.Check"/> of a conversation no pane runs, before its replies are read: <see cref="ResumeVerdict.Unavailable"/>, with nothing looked at, where <see cref="MayLook"/> says no.</summary>
    public static ResumeVerdict Check(AgentDefinition agent, Conversation? entry, string session) => Check(agent, entry, session, ResumeSource.Check);

    internal static ResumeVerdict Check(AgentDefinition agent, Conversation? entry, string session, Func<AgentDefinition, Conversation?, string, ResumeVerdict> check) =>
        MayLook(agent.HistoryDirectory, entry) ? check(agent, entry, session) : ResumeVerdict.Unavailable;

    /// <param name="read">Called after each read of a file, before it is seen whether the file changed meanwhile.</param>
    internal static FinishedReplyResult Read(string tool, string home, string session, string? known, int count, Action? read, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(home) || !AgentLaunchBuilder.IsExactSessionId(tool, session)) return FinishedReplyResult.Without(FinishedReplyStatus.Missing);
        // A look at a distribution's share would start one that is stopped: its helper reads there instead.
        if (!WindowsFolders.MayLook(home) || !WindowsFolders.MayLook(known)) return FinishedReplyResult.Without(FinishedReplyStatus.Unavailable);
        count = Math.Clamp(count, 1, Most);
        try
        {
            switch (tool)
            {
                case "opencode": return OpenCode(home, session, count, cancellationToken);
                case "grok": return Grok(home, session, count, cancellationToken);
                default:
                    return FileOf(tool, home, session, known) is { } path ? OfFile(tool, path, session, count, read, cancellationToken) : FinishedReplyResult.Without(FinishedReplyStatus.Missing);
            }
        }
        catch (Exception exception) when (SqliteHistory.IsReadFailure(exception)) { return FinishedReplyResult.Without(FinishedReplyStatus.Unavailable); }
    }

    /// <summary>The file that is the conversation's by its place and its name; null when there is none. What it holds is checked as it is read (<see cref="Holds"/>).</summary>
    private static string? FileOf(string tool, string home, string session, string? known)
    {
        switch (tool)
        {
            case "claude":
                return (TranscriptTail.ClaudeTranscript(home, session, known) ?? TranscriptTail.ClaudeTranscript(home, session, TranscriptTail.FindClaudeSession(home, session)))?.Path;
            case "codex": return TranscriptTail.CodexOfSession(home, session, known);
            case "agy": return TranscriptTail.AgyTranscript(home, session) is var path && File.Exists(path) ? path : null;
            default: return null;
        }
    }

    // ---- a file ----

    private static FinishedReplyResult OfFile(string tool, string path, string session, int count, Action? read, CancellationToken cancellationToken)
    {
        var (found, before, after) = Look();
        if (before == after && found.Status != FinishedReplyStatus.Unavailable) return found;
        // Written or replaced while it was read, or caught in the middle of a record.
        cancellationToken.WaitHandle.WaitOne(Again);
        cancellationToken.ThrowIfCancellationRequested();
        (found, before, after) = Look();
        if (after.Length < before.Length) return FinishedReplyResult.Without(FinishedReplyStatus.Unavailable);
        // Still growing: what was read stands, and it is not the last of it.
        return after.Length > before.Length && found.Status is FinishedReplyStatus.Ready or FinishedReplyStatus.None ? found with { NewerWorkInProgress = true } : found;

        (FinishedReplyResult Found, (long Length, DateTime Written) Before, (long Length, DateTime Written) After) Look()
        {
            FinishedReplyResult look;
            (long, DateTime) stamp;
            using (var file = Open(path))
            {
                stamp = (file.Length, File.GetLastWriteTimeUtc(path));
                // Before the replies are read and after, of this very file: it may be written anew in its place as well.
                look = Holds(tool, file, session) ?? OfTail(tool, file, stamp.Item1, session, count, cancellationToken);
                look = Holds(tool, file, session) ?? (tool == "codex" && IsMixed(file, session, cancellationToken) ? FinishedReplyResult.Without(FinishedReplyStatus.Unavailable) : look);
            }
            read?.Invoke();
            using var now = Open(path);
            var since = (now.Length, File.GetLastWriteTimeUtc(path));
            // Another conversation's stands there by now: nothing is said of the one that is gone.
            return (since == stamp ? look : Holds(tool, now, session) ?? look, stamp, since);
        }
    }

    /// <summary>Null for a file that says it is <paramref name="session"/>'s, what is to be said of any other. Antigravity's names its conversation by its folder alone.</summary>
    private static FinishedReplyResult? Holds(string tool, FileStream file, string session)
    {
        if (tool == "agy") return null;
        try { return string.Equals(TranscriptReader.ReadSessionId(tool, file), session, StringComparison.OrdinalIgnoreCase) ? null : FinishedReplyResult.Without(FinishedReplyStatus.Missing); }
        // No record in it names one: it is only just being written, or damaged.
        catch (InvalidDataException) { return FinishedReplyResult.Without(FinishedReplyStatus.Unavailable); }
    }

    /// <summary>
    /// Whether a rollout names another session anywhere. Codex's records do not say whose they are, only its session_meta does, so one copied in before the part that is
    /// read counts as well. Lines without the word are not looked into.
    /// </summary>
    private static bool IsMixed(FileStream file, string session, CancellationToken cancellationToken)
    {
        file.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(file, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!line.Contains("\"session_meta\"", StringComparison.Ordinal)) continue;
            using var record = TranscriptReader.ParseLine(line);
            if (record is null || Text(record.RootElement, "type") != "session_meta") continue;
            var payload = TranscriptReader.Property(record.RootElement, "payload");
            if ((Text(payload, "id") ?? Text(payload, "session_id")) is { } id && !string.Equals(id, session, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static FinishedReplyResult OfTail(string tool, FileStream file, long length, string session, int count, CancellationToken cancellationToken)
    {
        for (var size = FirstBytes; ; size = Math.Min(size * 4, MostBytes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = Math.Max(0, length - size);
            var bytes = new byte[length - from];
            file.Seek(from, SeekOrigin.Begin);
            // Shorter than it was a moment ago: another file stands in its place, or will.
            try { file.ReadExactly(bytes); }
            catch (EndOfStreamException) { return FinishedReplyResult.Without(FinishedReplyStatus.Unavailable); }
            var (found, enough) = Of(tool, session, bytes, from, count);
            if (found.Status == FinishedReplyStatus.Unavailable || enough || from == 0 || size >= MostBytes) return found;
        }
    }

    /// <summary>
    /// The replies in a file's last <paramref name="bytes"/>, which begin at <paramref name="from"/>, and whether that is enough of it: there are as many as were asked
    /// for, and the turn of each is there from its beginning, wherever what came earlier in it bears on its reply.
    /// </summary>
    private static (FinishedReplyResult Found, bool Enough) Of(string tool, string session, ReadOnlySpan<byte> bytes, long from, int count)
    {
        Story story = tool switch
        {
            "claude" => new ClaudeStory(session, whole: from == 0),
            "codex" => new CodexStory(session),
            "agy" => new AgyStory(session),
            _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, "Not an agent that keeps a conversation in a file.")
        };
        var at = from;
        // What stands before the first line's end is the rest of a line that began earlier.
        var part = from > 0;
        var damaged = false;
        while (bytes.IndexOf((byte)'\n') is >= 0 and var end)
        {
            if (!part && Record(bytes[..end]) is { } text)
            {
                using var line = TranscriptReader.ParseLine(text);
                damaged = line is null;
                if (line is null) story.Damaged();
                else story.Take(line.RootElement, at);
                // Which of its records are whose cannot be told.
                if (story.IsMixed) return (FinishedReplyResult.Without(FinishedReplyStatus.Unavailable), false);
            }
            part = false;
            at += end + 1;
            bytes = bytes[(end + 1)..];
        }
        // The last record has no end yet, or cannot be read: what it says of the replies before it is not known.
        if (damaged || !part && Record(bytes) is not null) return (FinishedReplyResult.Without(FinishedReplyStatus.Unavailable), false);
        var told = story.Told(count, cut: from > 0);
        return (told, told.Replies.Count >= count && !told.Replies.Any(reply => reply.TurnKey == story.Unbegun));
    }

    /// <summary>A line's text; null for an empty one.</summary>
    private static string? Record(ReadOnlySpan<byte> line) => Encoding.UTF8.GetString(line) is var text && text.AsSpan().Trim("\0 \t\r\uFEFF").Length > 0 ? text : null;

    /// <summary>
    /// A conversation as its records come. A reply that looks finished is held until what follows settles it: the next turn, the agent's own note of the turn's
    /// end, or the end of the file. The same turn going on takes it away again.
    /// </summary>
    private abstract class Story(string session)
    {
        private readonly List<FinishedReply> _finished = [];
        private FinishedReply? _held;

        /// <summary>Something came after the newest finished reply.</summary>
        protected bool Newer { get; set; }

        /// <summary>The turn that has a reply here and whose beginning was not read: more of the file may say otherwise of it. Null when there is none.</summary>
        public string? Unbegun { get; protected set; }

        /// <summary>A record of another conversation was among them.</summary>
        public bool IsMixed { get; private set; }

        public abstract void Take(JsonElement line, long at);

        /// <summary>Notes which conversation a record says it is of, where it says so.</summary>
        protected void Names(string? id) => IsMixed |= id is not null && !string.Equals(id, session, StringComparison.OrdinalIgnoreCase);

        /// <summary>A record that cannot be read: whatever it was, it came after the replies before it.</summary>
        public virtual void Damaged() => Newer = true;

        protected void Hold(string turn, string text, DateTimeOffset? at, string? model, bool woken = false) => (_held, Newer) = (new(session, turn, text, at, model) { Woken = woken }, false);

        /// <summary>That turn has no finished reply after all.</summary>
        protected void TakeBack(string turn) => _finished.RemoveAll(reply => reply.TurnKey == turn);

        protected void Settle()
        {
            if (_held is { } reply) _finished.Add(reply);
            _held = null;
        }

        /// <summary>The turn of the reply held goes on, so it was not its last word.</summary>
        protected void GoesOn() => (_held, Newer) = (null, true);

        /// <summary>Another turn begins.</summary>
        protected void Begins() { Settle(); Newer = true; }

        /// <param name="cut">What came before was not read.</param>
        public FinishedReplyResult Told(int count, bool cut)
        {
            Settle();
            IReadOnlyList<FinishedReply> newest = [.. _finished.TakeLast(count).Reverse()];
            return new(newest.Count > 0 ? FinishedReplyStatus.Ready : FinishedReplyStatus.None, newest, Newer, cut || _finished.Count > count);
        }
    }

    /// <summary>
    /// Claude Code writes each block of a message as a line of its own, all with the message's id. Sidechains (its sub-agents'), thinking, notices of a failed
    /// request, what it writes itself (<c>&lt;synthetic&gt;</c>) and a compaction's summary are no part of a reply.
    /// </summary>
    /// <param name="whole">The records are read from the file's start, so the first message in them has all its lines.</param>
    private sealed class ClaudeStory(string session, bool whole) : Story(session)
    {
        private readonly List<string> _said = [];
        private string? _id, _model, _stop;
        private DateTimeOffset? _at;
        /// <summary>The message calls a tool; a part of it is or may be missing; what came right before the next one was read, so that one begins with its first line.</summary>
        private bool _tools, _spoiled, _preceded = whole;

        public override void Damaged()
        {
            // It may be a block of the message before it, or the first of the one after.
            GoesOn();
            (_spoiled, _preceded) = (true, false);
        }

        public override void Take(JsonElement line, long at)
        {
            if (True(line, "isSidechain")) return;
            if (!True(line, "isMeta")) Names(Text(line, "sessionId"));
            switch (Text(line, "type"))
            {
                case "assistant": Assistant(line, at); break;
                case "user": User(line); break;
                case "api-request" or "call-started": Newer = true; break;
                case "system":
                    var subtype = Text(line, "subtype");
                    if (subtype == "turn_duration") Settle();
                    else if (subtype == "scheduled_task_fire") Next();
                    break;
            }
        }

        private void Next() { Begins(); _id = null; }

        private void Assistant(JsonElement line, long at)
        {
            // Claude Code's own, whatever it says of its end: no message of the agent's, and nothing of the turn's.
            if (True(line, "isMeta")) return;
            if (True(line, "isApiErrorMessage")) { Newer = true; _id = null; return; }
            var message = TranscriptReader.Property(line, "message");
            var model = Text(message, "model");
            if (model == "<synthetic>") return;
            var id = Text(message, "id") ?? Text(line, "uuid") ?? Key(at);
            if (id != _id)
            {
                // Another message with nobody's prompt before it: the turn went on.
                GoesOn();
                _said.Clear();
                (_id, _stop, _at, _tools, _spoiled, _preceded) = (id, null, null, false, !_preceded, true);
            }
            var content = TranscriptReader.Property(message, "content");
            if (content.ValueKind == JsonValueKind.Array)
                foreach (var block in content.EnumerateArray())
                    switch (Text(block, "type"))
                    {
                        case "text" when Text(block, "text") is { } words: _said.Add(words); break;
                        case "text": _spoiled = true; break;
                        case "tool_use": _tools = true; break;
                    }
            // The reason comes with the message's last lines, or with all of them.
            (_stop, _model, _at) = (Text(message, "stop_reason") ?? _stop, model, Time(line, "timestamp") ?? _at);
            var text = string.Join("\n", _said);
            if (_stop == "end_turn" && !_tools && !_spoiled && !string.IsNullOrWhiteSpace(text)) Hold(id, text, _at, _model);
            else GoesOn();
        }

        private void User(JsonElement line)
        {
            _preceded = true;
            if (True(line, "isCompactSummary")) return;
            var content = TranscriptReader.Property(TranscriptReader.Property(line, "message"), "content");
            var blocks = content.ValueKind == JsonValueKind.Array ? content.EnumerateArray().ToList() : [];
            // A tool's result, with an interrupt beside it or not: the turn is not at its end.
            if (blocks.Any(block => Text(block, "type") == "tool_result")) { Newer = true; return; }
            var said = (content.ValueKind == JsonValueKind.String ? TranscriptReader.ReadText(content)
                : string.Join("\n", blocks.Where(block => Text(block, "type") == "text").Select(block => Text(block, "text") ?? "").Where(text => !text.TrimStart().StartsWith("<system-reminder>", StringComparison.Ordinal)))).Trim();
            bool Is(string start) => said.StartsWith(start, StringComparison.Ordinal);
            if (said is "[Request interrupted by user]" or "[Request interrupted by user for tool use]") { GoesOn(); _id = null; }
            else if (True(line, "isMeta"))
            {
                // A Stop hook that had the agent go on: what it had said was not its last word. Any other note only says that something came.
                if (Is("Stop hook feedback")) { GoesOn(); _id = null; }
                else if (said.Length > 0 && !Is("<local-command-")) Newer = true;
            }
            // Commands Claude Code runs itself, and shell lines of the user's: no turn of the agent's by themselves.
            else if (Is("<local-command-") || Is("<command-name>") || Is("<bash-")) { Settle(); _id = null; }
            else if (Is("<system-reminder>")) { }
            else if (said.Length > 0 || blocks.Any(block => Text(block, "type") is "image" or "document")) Next();
        }
    }

    /// <summary>
    /// Codex says at a turn's end what the agent's last words were. Its commentary, and prompts, are written elsewhere and never taken for them. An end counts for
    /// the turn it names: not for one that was aborted, nor for another than the one under way. A turn its queue began on a wake of SicTerm's
    /// (<see cref="CodexWake"/>) has a reply like any other, which is marked as such a turn's unless the user wrote in it too. Turns the user undid have none.
    /// </summary>
    private sealed class CodexStory(string session) : Story(session)
    {
        private readonly HashSet<string> _aborted = new(StringComparer.Ordinal);
        private string? _model, _commentary, _turn;
        /// <summary>A turn's beginning was read, so the turn under way is known from there on.</summary>
        private bool _began;
        /// <summary>Of the turn under way: it was aborted; Codex's queue began it; a wake was said in it; anything else was.</summary>
        private bool _over, _queued, _woken, _asked;
        /// <summary>The turns read and not undone, the oldest first: the name of its reply, and whether Codex counts it among those it takes back.</summary>
        private readonly List<(string? Reply, bool Counts)> _turns = [];

        /// <summary>The turn under way counts: something stood in the user's place in it, or it has a reply.</summary>
        private void Counted(string? reply = null)
        {
            // One whose beginning was not read.
            if (_turns.Count == 0) _turns.Add(default);
            _turns[^1] = (reply ?? _turns[^1].Reply, true);
        }

        /// <summary>
        /// The last turns were undone, and their replies with them. Codex counts those with a message in the user's place alone: one without, such as a compaction,
        /// goes with the one before it. Of more than were read, all that were read go.
        /// </summary>
        private void Undo(long turns)
        {
            for (; turns > 0 && _turns.Count > 0; _turns.RemoveAt(_turns.Count - 1))
            {
                if (_turns[^1].Reply is { } reply) TakeBack(reply);
                if (_turns[^1].Counts) turns--;
            }
            // None is under way until the next begins.
            (_over, Newer) = (true, true);
        }

        /// <summary>A message in the user's place. The words of a wake are SicTerm's only in a turn the queue began; typed by hand they are the user's.</summary>
        private void Said(string? text)
        {
            if (_queued && CodexWake.IdOf(text) is not null) _woken = true; else _asked = true;
            Counted();
            Newer = true;
        }

        public override void Take(JsonElement line, long at)
        {
            var payload = TranscriptReader.Property(line, "payload");
            var type = Text(line, "type");
            if (type == "session_meta") { Names(Text(payload, "id") ?? Text(payload, "session_id")); return; }
            if (type == "turn_context") { _model = Text(payload, "model") ?? _model; return; }
            if (type != "event_msg") return;
            switch (Text(payload, "type"))
            {
                case "task_started":
                    _turn = Text(payload, "turn_id");
                    if (_turn is not null) _aborted.Remove(_turn);
                    _queued = Text(TranscriptReader.Property(payload, "turn_attribution"), "turn_trigger") == "queue";
                    (_commentary, _began, _over, _woken, _asked, Newer) = (null, true, false, false, false, true);
                    _turns.Add(default);
                    break;
                case "turn_aborted":
                    var cut = Text(payload, "turn_id") ?? _turn;
                    if (cut is not null) { _aborted.Add(cut); TakeBack(cut); }
                    // Ids may be left out of any of the three records: a turn begun without one is the one that was cut off, by whatever name.
                    _over |= _turn is null || cut == _turn;
                    Newer = true;
                    break;
                case "user_message": Said(Text(payload, "message")); break;
                case "item_completed" when TranscriptReader.Property(payload, "item") is var item && Text(item, "type") == "UserMessage":
                    Said(TranscriptReader.Property(item, "content") is { ValueKind: JsonValueKind.Array } parts && parts.GetArrayLength() == 1 ? Text(parts[0], "text") : null);
                    break;
                // One turn where it does not say how many, as the session's view has it (CodexRolloutDecoder).
                case "thread_rolled_back": Undo(LiveJson.Whole(payload, "num_turns") is > 1 and var turns ? turns : 1); break;
                case "agent_message": _commentary = Text(payload, "phase") == "commentary" ? Text(payload, "message") : null; break;
                case "task_complete":
                    var ended = Text(payload, "turn_id") ?? _turn;
                    // Codex begins no turn while another runs: with the one under way cut off and none begun since, an end is that one's, by whatever name.
                    if (_over || ended is not null && _aborted.Contains(ended)) { Newer = true; break; }
                    // Of a turn before the one under way, which it does not end.
                    if (_turn is not null && ended != _turn) break;
                    var failed = TranscriptReader.Property(payload, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
                    // A turn that ended on a word about its progress has no reply.
                    if (failed || Text(payload, "last_agent_message") is not { } last || string.IsNullOrWhiteSpace(last) || last == _commentary || CodexWake.IdOf(last) is not null) { Newer = true; break; }
                    if (ended is not null) TakeBack(ended);
                    if (!_began) Unbegun = ended ?? Key(at);
                    Hold(ended ?? Key(at), last, Time(line, "timestamp"), _model, _woken && !_asked);
                    Counted(ended ?? Key(at));
                    Settle();
                    break;
            }
        }
    }

    /// <summary>Antigravity writes one record a step. What each says of its turn is as <see cref="AgyTurn"/> has it.</summary>
    private sealed class AgyStory(string session) : Story(session)
    {
        private string? _model;

        public override void Take(JsonElement line, long at)
        {
            var (source, status, content) = (Text(line, "source"), Text(line, "status"), Text(line, "content"));
            if (source is "USER" or "USER_EXPLICIT") { Begins(); return; }
            if (source == "SYSTEM")
            {
                // After a reply it begins the next turn, unless it is a Stop hook's that has the agent go on with this one: by what the message itself begins with, as a command's output may quote one.
                if (AgyTurn.Told(line)?.StartsWith(AgyStopHook.Kept, StringComparison.Ordinal) == true) GoesOn(); else Begins();
                return;
            }
            if (source != "MODEL") return;
            if (Text(line, "type") != "PLANNER_RESPONSE") { Newer = true; return; }
            _model = Text(line, "model") ?? _model;
            GoesOn();
            var calls = TranscriptReader.Property(line, "tool_calls") is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() > 0;
            if (calls || status is not (null or "DONE") || string.IsNullOrWhiteSpace(content)) return;
            Hold(TranscriptReader.Property(line, "step_index") is { ValueKind: JsonValueKind.Number } step ? "step-" + step.GetRawText() : Key(at), content, Time(line, "created_at"), _model);
        }
    }

    // ---- a database ----

    /// <summary>
    /// OpenCode: the session's newest rows in <c>opencode.db</c>, all read in one transaction, so its rows and their parts are of the same moment. The words of a
    /// message are its text parts (since 2.5), and those of its own content before; reasoning and tool calls are other parts.
    /// </summary>
    private static FinishedReplyResult OpenCode(string home, string session, int count, CancellationToken cancellationToken)
    {
        var database = Path.Combine(home, OpenCodeHistoryReader.DatabaseName);
        if (!File.Exists(database)) return FinishedReplyResult.Without(FinishedReplyStatus.Missing);
        return OpenCodeHistoryReader.ReadDatabase(database, connection => OpenCode(connection, session, count, cancellationToken), cancellationToken);
    }

    private static FinishedReplyResult OpenCode(SqliteConnection connection, string session, int count, CancellationToken cancellationToken)
    {
        if (!OpenCodeHistoryReader.AreTables(connection, ["session_v2", "session_message"], "session_part")) throw new InvalidDataException("This OpenCode history schema is not supported.");
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT 1 FROM session_v2 WHERE id=$id";
            query.Parameters.AddWithValue("$id", session);
            if (query.ExecuteScalar() is null) return FinishedReplyResult.Without(FinishedReplyStatus.Missing);
        }
        var parts = SqliteHistory.Columns(connection, "session_part").Contains("message_id");
        for (var limit = FirstRows; ; limit *= 4)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (rows, all, most) = NewestRows(connection, session, limit);
            var found = OfRows(rows, session, count, cut: !all, row => parts ? PartsOf(connection, session, row) : null);
            if (found.Replies.Count >= count || all || most) return found;
        }
    }

    private sealed record Row(string Id, string Type, long Created, string Data);

    /// <summary>The newest rows, oldest first; whether they are all the session has, and whether no more may be read.</summary>
    private static (List<Row> Rows, bool All, bool Most) NewestRows(SqliteConnection connection, string session, int limit)
    {
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT id,type,time_created,data FROM session_message WHERE session_id=$id AND type IN ('user','assistant','idle') ORDER BY seq DESC LIMIT $rows";
        query.Parameters.AddWithValue("$id", session);
        query.Parameters.AddWithValue("$rows", limit);
        var rows = new List<Row>();
        var (all, most, length) = (true, false, 0L);
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                var data = reader.IsDBNull(3) ? "" : reader.GetString(3);
                if (rows.Count > 0 && (length += data.Length) > MostBytes) { (all, most) = (false, true); break; }
                rows.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? 0 : reader.GetInt64(2), data));
            }
        if (rows.Count == limit) all = false;
        rows.Reverse();
        return (rows, all, most);
    }

    private static FinishedReplyResult OfRows(IReadOnlyList<Row> rows, string session, int count, bool cut, Func<string, string?> parts)
    {
        var finished = new List<FinishedReply>();
        Row? last = null;
        var newer = false;
        foreach (var row in rows)
        {
            if (row.Type != "idle") { (last, newer) = (row.Type == "assistant" ? row : null, true); continue; }
            using var idle = JsonDocument.Parse(row.Data.Length > 0 ? row.Data : "{}");
            // A turn that failed or was stopped: what its last message says is not its reply, however that message ended.
            var well = Text(idle.RootElement, "outcome") == "succeeded" && TranscriptReader.Property(idle.RootElement, "error").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;
            if (!well || last is null) { (last, newer) = (null, newer || !well); continue; }
            using var message = JsonDocument.Parse(last.Data.Length > 0 ? last.Data : "{}");
            var root = message.RootElement;
            if (Text(root, "finish") == "stop" && (parts(last.Id) ?? TranscriptReader.ReadText(TranscriptReader.Property(root, "content"))) is var text && !string.IsNullOrWhiteSpace(text))
            {
                var at = row.Created > 0 ? row.Created : last.Created;
                finished.Add(new(session, last.Id, text, at > 0 ? SqliteHistory.FromUnixMilliseconds(at) : null, Text(TranscriptReader.Property(root, "model"), "id")));
                newer = false;
            }
            last = null;
        }
        IReadOnlyList<FinishedReply> newest = [.. finished.TakeLast(count).Reverse()];
        return new(newest.Count > 0 ? FinishedReplyStatus.Ready : FinishedReplyStatus.None, newest, newer, cut || finished.Count > count);
    }

    /// <summary>A message's text parts in their order; null when it has none, as every message had before parts were kept.</summary>
    private static string? PartsOf(SqliteConnection connection, string session, string message)
    {
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT data FROM session_part WHERE session_id=$id AND message_id=$message AND type='text' ORDER BY ordinal";
        query.Parameters.AddWithValue("$id", session);
        query.Parameters.AddWithValue("$message", message);
        var said = new List<string>();
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            using var part = JsonDocument.Parse(reader.GetString(0));
            if (Text(part.RootElement, "text") is { Length: > 0 } text) said.Add(text);
        }
        return said.Count > 0 ? string.Join("\n", said) : null;
    }

    // ---- a verified session ----

    /// <summary>Grok: the turns of a session read and verified in full now, never those kept to be shown.</summary>
    private static FinishedReplyResult Grok(string home, string session, int count, CancellationToken cancellationToken)
    {
        var read = GrokHistoryReader.Read(home, session, cancellationToken, shown: false);
        if (read is not { Status: GrokReadStatus.Ready, Session: { } verified })
            return FinishedReplyResult.Without(read.Status switch { GrokReadStatus.Missing => FinishedReplyStatus.Missing, GrokReadStatus.Empty => FinishedReplyStatus.None, _ => FinishedReplyStatus.Unavailable });
        static bool Finished(GrokTurn turn) => turn.Complete && !string.IsNullOrWhiteSpace(turn.Reply);
        var finished = verified.Turns.Where(Finished).ToList();
        IReadOnlyList<FinishedReply> newest = [.. finished.TakeLast(count).Reverse().Select(turn => new FinishedReply(session, turn.TurnId ?? turn.RecordHash, turn.Reply, turn.EndedAt ?? turn.ReplyAt, turn.Model))];
        return new(newest.Count > 0 ? FinishedReplyStatus.Ready : FinishedReplyStatus.None, newest, verified.Turns.Count > 0 && !Finished(verified.Turns[^1]), finished.Count > count);
    }

    // ---- fields ----

    private static string? Text(JsonElement element, string name) => TranscriptReader.Text(element, name);

    private static bool True(JsonElement element, string name) => TranscriptReader.Property(element, name).ValueKind == JsonValueKind.True;

    private static DateTimeOffset? Time(JsonElement element, string name) =>
        DateTimeOffset.TryParse(Text(element, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>A turn's key where its agent gives it none: where its record stands in the file.</summary>
    private static string Key(long at) => "at-" + at.ToString(CultureInfo.InvariantCulture);
}
