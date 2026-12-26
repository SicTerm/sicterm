using System.Text.Json;
using System.Text.Json.Serialization;
using Sic.Core.Limits;

namespace Sic.Core.Teams;

/// <summary>
/// The wake of a Codex lead by Codex's own queue (<see cref="CodexQueue"/>), with nothing typed. It stands in the session as a message of the user's, so it is told by its exact
/// words (<see cref="WakeMessage"/>) wherever SicTerm reads whose message is whose.
/// </summary>
public static class CodexWake
{
    /// <summary>The id of the wake <paramref name="text"/> is, word for word; null for any other message, one that quotes a wake among them.</summary>
    public static string? IdOf(string? text) => WakeMessage.Of(text?.TrimEnd())?.Id;

    /// <summary>
    /// How long after it was queued, or after the turn then under way ended, a wake is given to be taken. Codex 0.180.0 looks into its queue every few seconds: at rest it
    /// took each message tried within 1 to 10 s. Three times the longest, and half the minute after which results not taken up are shown.
    /// </summary>
    public static readonly TimeSpan TakenWithin = TimeSpan.FromSeconds(30);
}

/// <summary>Why a Codex lead cannot be woken now, where that is Codex's own: short facts, shown as they are (<see cref="WakeHold.Words"/>).</summary>
public static class CodexWakeReason
{
    public const string NoProgram = "the Codex program the lead runs could not be found",
        NoQueue = "this version of Codex has no message queue that SicTerm knows",
        QueueUnknown = "Codex did not say whether it has a message queue",
        NoTriggers = "this version of Codex does not record what begins a turn",
        QueueHeld = "after a stopped turn, Codex takes no wake until a message is typed to the lead",
        Refused = "Codex did not take the message into its queue",
        Outstanding = "a wake is still in Codex's queue",
        NotKept = "the wake could not be recorded";
}

/// <summary>A Codex lead's pane, as far as it tells which session it is in.</summary>
/// <param name="History">Codex's home.</param>
/// <param name="Mark">This launch's mark (<see cref="TeamSkill.NewMark"/>).</param>
/// <param name="Linked">The session the pane is known to be of, for one started to resume it; null when it is linked by a guess.</param>
/// <param name="LeftAt">When the pane left the session it was in (<see cref="CodexPaneTitle"/>); null while it did not.</param>
/// <param name="Called">The last tool call that came from the pane, with the session Codex says it is of.</param>
/// <param name="Elsewhere">The sessions of the other panes.</param>
public sealed record CodexPane(string History, string Mark, DateTimeOffset LaunchedAt, string? Linked, DateTimeOffset? LeftAt, IReadOnlySet<string> Elsewhere, CodexCall? Called = null);

/// <summary>
/// Finds the session a Codex pane is in now, after /new, a resume and a fork too, or says that it cannot be told. After a move Codex keeps the session before it open and
/// still takes its queue there, out of view, so a wake left in the wrong one would be answered where nobody looks. Keeps what it read. Thread-safe.
/// </summary>
public sealed class CodexPaneSession
{
    /// <summary>How many of the newest session files are looked at.</summary>
    private const int MostFiles = 3000;

    private const int TailBytes = 64 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, CodexSessionLog> _logs = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The files last written before the launch looked at, by their length then.</summary>
    private readonly Dictionary<string, long> _older = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The pane's session: of those its launch owns, the one the user was last at work in, by the turns they began there (a turn from the queue is none, since a session out of view
    /// takes those too), by Codex's word with a tool call, and by a fork, which Codex writes as the pane goes to it. With none of these yet, the one the launch resumed. Null when
    /// it cannot be told, or when the pane left it since and nothing shows where to. A key by itself is no sign of a move: a wake that runs out of view does no harm, while a lead
    /// held back for one would sleep.
    /// </summary>
    public CodexSessionLog? Find(CodexPane pane)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (pane.Mark.Length == 0 || !Hosts.WindowsFolders.MayLook(pane.History)) return null;
        lock (_gate)
        {
            var logs = Written(pane.History, pane.LaunchedAt);
            if (logs is null) return null;
            var used = logs.Where(Owned).Select(log => (Log: log, At: LastUsed(log))).Where(entry => entry.At is not null).OrderByDescending(entry => entry.At).Take(2).ToList();
            if (used is [var last, ..])
                return (used.Count == 1 || used[1].At < last.At) && (pane.LeftAt is not { } left || last.At > left) && !pane.Elsewhere.Contains(last.Log.SessionId!) ? last.Log : null;
            if (pane.LeftAt is not null || pane.Linked is not { } linked || pane.Elsewhere.Contains(linked)) return null;
            // Nothing was written by hand in it yet. Run in another Codex since, it is that one's too.
            return Origin(linked) is { Unclear: false, Own: true } resumed && resumed.StartedAt < pane.LaunchedAt
                && (resumed.MarkedAt is not { } marked || marked < pane.LaunchedAt || resumed.Mark(Origin) == pane.Mark) ? resumed : null;

            CodexSessionLog? Origin(string session) => Of(pane.History, session);

            // By the launch's mark. A call came over the pane's own connection, so it stands for a mark Codex did not record in words known here, or that could not be read, but never against another's.
            bool Owned(CodexSessionLog log) => log is { Unclear: false, Own: true, SessionId: not null }
                && (log.Mark(Origin) is var mark && mark is not null && mark == pane.Mark
                    || (mark is null || log.MarkInDoubt) && CallOf(log) is { } call && (log.MarkedAt is not { } marked || marked <= call.At));

            CodexCall? CallOf(CodexSessionLog log) => pane.Called is { } call && call.Session == log.SessionId && call.At >= pane.LaunchedAt ? call : null;

            DateTimeOffset? LastUsed(CodexSessionLog log) => new[] { log.UserTurn?.StartedAt, CallOf(log)?.TurnStartedAt, log.ForkedFrom is null ? null : log.StartedAt }.Where(at => at >= pane.LaunchedAt).Max();
        }
    }

    /// <summary>The log of a session of that home, read up to now; null when there is none, or more than one file, or it cannot be read.</summary>
    public CodexSessionLog? Log(string history, string session)
    {
        if (!Hosts.WindowsFolders.MayLook(history)) return null;
        lock (_gate) return Of(history, session);
    }

    private CodexSessionLog? Of(string history, string session)
    {
        if (_logs.Values.FirstOrDefault(log => log.SessionId == session) is { } known && File.Exists(known.Path)) return known.Read() && known.SessionId == session ? known : null;
        if (!Agents.AgentLaunchBuilder.IsExactSessionId("codex", session)) return null;
        try
        {
            string[] files = [.. Directory.EnumerateFiles(Path.Combine(history, "sessions"), "rollout-*" + session + ".jsonl", Everywhere).Take(2)];
            return files is [var file] && LogOf(file) is { } log && log.SessionId == session ? log : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static readonly EnumerationOptions Everywhere = new() { RecurseSubdirectories = true, MaxRecursionDepth = 3, AttributesToSkip = FileAttributes.ReparsePoint };

    private CodexSessionLog? LogOf(string file)
    {
        var log = _logs.TryGetValue(file, out var known) ? known : new CodexSessionLog(file);
        if (!log.Read()) return null;
        return _logs[file] = log;
    }

    /// <summary>The sessions written since the launch, those begun before it included: /resume in the pane goes to one. Null when the folder cannot be read.</summary>
    private List<CodexSessionLog>? Written(string history, DateTimeOffset launchedAt)
    {
        try
        {
            var logs = new List<CodexSessionLog>();
            // Each file's name begins with when its session did.
            foreach (var file in Directory.EnumerateFiles(Path.Combine(history, "sessions"), "rollout-*.jsonl", Everywhere).OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Take(MostFiles))
                if ((_logs.ContainsKey(file) || Since(file, launchedAt)) && LogOf(file) is { } log) logs.Add(log);
            return logs;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Whether its last record is of since the launch. The time Windows gives for a file is not up to date while Codex has it open; its length by an open file is.</summary>
    private bool Since(string file, DateTimeOffset launchedAt)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (_older.TryGetValue(file, out var seen) && seen == length) return false;
            foreach (var line in AgentFiles.Tail(stream, TailBytes).Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                if (Stamp(line) is not { } at) continue;
                if (at >= launchedAt) return true;
                _older[file] = length;
                return false;
            }
            // No whole record in what was looked at: read it.
            return length > 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }

        static DateTimeOffset? Stamp(string line)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                return DateTimeOffset.TryParse(Sessions.TranscriptReader.Text(document.RootElement, "timestamp"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            }
            catch (JsonException) { return null; }
        }
    }
}

/// <summary>A wake given to Codex's queue, or about to be.</summary>
/// <param name="Id">The message's (<see cref="WakeMessage"/>).</param>
/// <param name="Program">The Codex it was given to, which can take it back when none runs in the pane any more.</param>
public sealed record CodexWakeSent(string Id, string Session, string History, DateTimeOffset At, string? Program = null, bool Pressed = false)
{
    /// <summary>The message as it stands in the queue.</summary>
    [JsonIgnore] public string Text => new WakeMessage(Id, Pressed).Text;
}

public enum CodexWakeState
{
    /// <summary>Given to Codex, or perhaps so, and not taken yet.</summary>
    Queued,
    /// <summary>A turn began with it.</summary>
    Taken,
    /// <summary>Not taken in time (<see cref="CodexWake.TakenWithin"/>), as while a menu is open. It may still be.</summary>
    NotTaken,
    /// <summary>A turn was stopped by Esc, so it waits for the user's next message.</summary>
    Stopped,
    /// <summary>It is no longer in the queue and no turn began with it: taken back.</summary>
    Gone
}

/// <summary>
/// The wakes in Codex's queues that no turn has taken, kept in SicTerm's data folder: Codex keeps its queue when it closes and takes what is in it as the session is resumed,
/// so SicTerm has to know of it after a restart too. Thread-safe.
/// </summary>
public sealed class CodexWakes
{
    private const string FileName = "codex-wakes.json";
    private readonly object _gate = new();
    private readonly string _path;
    private List<CodexWakeSent> _open = [];
    private bool _unread = true;

    public CodexWakes(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, FileName);
        Load();
    }

    /// <summary>
    /// Reads the record, again each time it is needed until it could be read: while it cannot, what is in the queues is not known, so nothing is added to them. One that is damaged will
    /// not get better: it is put aside, and a new one begun. The most that costs is one wake beside another.
    /// </summary>
    private void Load()
    {
        if (!_unread) return;
        try
        {
            try { _open = File.Exists(_path) ? [.. (JsonSerializer.Deserialize<List<CodexWakeSent?>>(File.ReadAllText(_path)) ?? []).OfType<CodexWakeSent>().Where(sent => sent is { Id: not null, Session: not null, History: not null })] : []; }
            catch (JsonException) { File.Move(_path, _path + ".damaged", overwrite: true); _open = []; }
            _unread = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The wakes of <paramref name="session"/> not known to be over, the oldest first.</summary>
    public IReadOnlyList<CodexWakeSent> Of(string session) { lock (_gate) { Load(); return _open.FindAll(sent => sent.Session == session); } }

    public bool Has(CodexWakeSent wake) { lock (_gate) return _open.Contains(wake); }

    /// <summary>The most wakes one session may have open: one, and one more when Codex does not say what became of the first.</summary>
    public const int Most = 2;

    /// <summary>
    /// Records <paramref name="message"/> for <paramref name="session"/> before Codex is given it, with <paramref name="beside"/> others there that could not be taken back. Null, and none may be sent,
    /// when there are more, or <see cref="Most"/>, or when it cannot be recorded.
    /// </summary>
    public CodexWakeSent? Begin(WakeMessage message, string session, string history, DateTimeOffset now, int beside = 0, string? program = null)
    {
        lock (_gate)
        {
            Load();
            var open = _open.Count(sent => sent.Session == session);
            if (_unread || open > beside || open >= Most) return null;
            var wake = new CodexWakeSent(message.Id, session, history, now, program, message.Pressed);
            _open.Add(wake);
            if (Save()) return wake;
            _open.Remove(wake);
            return null;
        }
    }

    /// <summary>It was taken, taken back, lost or refused.</summary>
    public void End(CodexWakeSent wake) { lock (_gate) if (_open.Remove(wake)) Save(); }

    /// <summary>What became of a wake, by its session's file; one that cannot be read now shows nothing new.</summary>
    public static CodexWakeState Look(CodexWakeSent wake, CodexSessionLog? log, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(wake);
        if (log?.TookWake(wake.Id) is not null) return CodexWakeState.Taken;
        var turn = log?.LastTurn;
        if (turn is { EndedAt: null }) return CodexWakeState.Queued;
        if (log?.QueueHeld == true) return CodexWakeState.Stopped;
        // The user wrote first: Codex takes the queue once that turn is over.
        var since = turn?.EndedAt > wake.At ? turn.EndedAt.Value : wake.At;
        return now - since < CodexWake.TakenWithin ? CodexWakeState.Queued : CodexWakeState.NotTaken;
    }

    private bool Save()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(_path)!); ClaudeStatusLine.WriteAtomically(_path, JsonSerializer.Serialize(_open)); return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>What came of waking a Codex lead.</summary>
/// <param name="Reason">Why there is no wake: a <see cref="WakeReason"/> or a <see cref="CodexWakeReason"/>; null when it was given to Codex.</param>
/// <param name="Wake">The wake under way.</param>
public sealed record CodexWakeAnswer(string? Reason, CodexWakeSent? Wake = null);

/// <summary>
/// Codex's carrier of a wake: whether a lead can be woken by its queue now, the one message, and what became of it. A wake Codex did not take in time holds back no later one:
/// it is taken back as the next is sent, so the queue has one at a time. Off the window's thread, since each reads files. Thread-safe.
/// </summary>
public sealed class CodexCarrier(CodexWakes wakes)
{
    /// <summary>The runs of Codex; a test's own instead.</summary>
    internal Func<CodexProgram, CancellationToken, Task<bool?>> Supported { get; init; } = CodexQueue.SupportedAsync;
    internal Func<CodexProgram, string, string, Task<CodexQueueOutcome>> Send { get; init; } = async (program, session, message) => (await CodexQueue.SendAsync(program, session, message).ConfigureAwait(false)).Outcome;
    internal Func<CodexProgram, string, string, CancellationToken, Task<CodexTakeBack>> TakeBack { get; init; } = CodexQueue.TakeBackAsync;

    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>How often a wake nobody needs is tried to be taken back; after that Codex may still run it, which does no harm.</summary>
    private const int TakeBackTries = 3;

    /// <summary>How long the resume of a session may wait for the wakes left in its queue to be taken back. One takes about a second.</summary>
    public static readonly TimeSpan ResumeWaits = TimeSpan.FromSeconds(4);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _tries = new(StringComparer.Ordinal);

    private readonly CodexPaneSession _sessions = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>
    /// What holds a wake of the lead now, or null (<see cref="IWakeCarrier.HoldsAsync"/>): first what stands in the way of every wake of this launch, then a session that cannot be told, a turn that was
    /// stopped or failed, and last one that goes on.
    /// </summary>
    /// <param name="program">The Codex the pane runs; null when it cannot be told.</param>
    public async Task<WakeHold?> HoldsAsync(CodexPane pane, CodexProgram? program, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        (await AskAsync(pane, program, now, cancellationToken).ConfigureAwait(false)).Hold;

    /// <summary>The same, with the session the pane is in and what the user last did there, whatever holds a wake.</summary>
    internal async Task<(WakeHold? Hold, string? Session, LeadUser User)> AskAsync(CodexPane pane, CodexProgram? program, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var runs = await RunsAsync(program, cancellationToken).ConfigureAwait(false);
        var (hold, session, _) = Look(pane, now);
        return (runs ?? hold, session?.SessionId, session is null ? default : new(session.StoppedAt, session.WroteAt));
    }

    internal WakeHold? Holds(CodexPane pane, DateTimeOffset now) => Look(pane, now).Hold;

    /// <summary>What of the program itself stands in the way.</summary>
    private async Task<WakeHold?> RunsAsync(CodexProgram? program, CancellationToken cancellationToken) => program is null ? new(CodexWakeReason.NoProgram)
        : await Supported(program, cancellationToken).ConfigureAwait(false) switch { true => null, false => new(CodexWakeReason.NoQueue), null => new(CodexWakeReason.QueueUnknown) };

    /// <summary>With the session, also the wakes before that Codex did not take in time.</summary>
    private (WakeHold? Hold, CodexSessionLog? Session, IReadOnlyList<CodexWakeSent> Untaken) Look(CodexPane pane, DateTimeOffset now)
    {
        if (_sessions.Find(pane) is not { SessionId: { } id } session) return (new(WakeReason.UnverifiedSession), null, []);
        var (untaken, queued) = (new List<CodexWakeSent>(), false);
        foreach (var before in wakes.Of(id))
            switch (CodexWakes.Look(before, session, now))
            {
                case CodexWakeState.Taken: wakes.End(before); break;
                case CodexWakeState.Queued: queued = true; break;
                default: untaken.Add(before); break;
            }
        // A fork nobody has written in rests where its origin was.
        var origin = session.UserTurn is null && session.ForkedFrom is { } from ? _sessions.Log(pane.History, from.Session) : null;
        var (last, launched) = (session.LastTurn ?? origin?.LastTurn, session.LastTurn?.StartedAt >= pane.LaunchedAt);
        return (last switch
        {
            null => new(WakeReason.UnverifiedSession),
            // Without it no turn could ever be shown to be the wake's. What an older Codex wrote before this launch says nothing of the one that runs now.
            _ when last.StartedAt >= pane.LaunchedAt && !session.Tells && origin?.Tells != true => new(CodexWakeReason.NoTriggers),
            // No click helps: the wake would stay in the queue, and come behind the user's next message.
            _ when session.QueueHeld => new(CodexWakeReason.QueueHeld),
            // Cut off as Codex ended, the one before this launch too; a fork's queue is its own.
            _ when session.StoppedAt is not null || origin?.StoppedAt < session.StartedAt || session.LastTurn is { EndedAt: null } && !launched => new(WakeReason.Stopped, Caution: true),
            { Fault: { } fault } => new(fault),
            _ when session.LastTurn is { EndedAt: null } => new(WakeReason.Working),
            _ when session.DoubtAt is not null || origin?.DoubtAt < session.StartedAt => new(WakeReason.TranscriptUnknown, Caution: true),
            _ => queued ? new(CodexWakeReason.Outstanding) : null
        }, session, untaken);
    }

    /// <summary>
    /// Gives Codex the wake for the pane's session, once. A wake that Codex refused is over; any other answer leaves it under way (<see cref="State"/>), even when the command
    /// did not say that it was queued. One before it that was not taken in time is taken back first; when Codex does not say whether it was, this one may go beside it, and no more.
    /// </summary>
    /// <param name="message">On the user's click it goes over what is only caution (<see cref="WakeHold.Caution"/>).</param>
    /// <param name="still">Whether the lead runs in the pane as it did and its results are still to be collected: asked last, right before the message goes.</param>
    /// <param name="conversation">The session the wake is for: none goes where the pane is in another by now. Null for whichever it is in.</param>
    public async Task<CodexWakeAnswer> WakeAsync(CodexPane pane, CodexProgram? program, WakeMessage message, Func<bool> still, CancellationToken cancellationToken = default, string? conversation = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(still);
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await RunsAsync(program, cancellationToken).ConfigureAwait(false) is { } runs) return new(runs.Reason);
            var (hold, session, untaken) = Look(pane, Clock());
            if (Holds(hold)) return new(hold!.Reason);
            if (untaken.Count > 0)
            {
                foreach (var before in untaken) await WithdrawNowAsync(program!, before).ConfigureAwait(false);
                // One may have been taken just now, and its turn runs.
                (hold, session, untaken) = Look(pane, Clock());
                if (Holds(hold)) return new(hold!.Reason);
                if (untaken.Count >= CodexWakes.Most) return new(CodexWakeReason.Outstanding);
            }
            if (conversation is not null && session!.SessionId != conversation || !still()) return new(WakeReason.EvidenceChanged);
            if (wakes.Begin(message, session!.SessionId!, pane.History, Clock(), untaken.Count, program!.Path) is not { } wake) return new(CodexWakeReason.NotKept);
            // Not ended with the pane once it runs: cut off, it could not be told whether the message is there.
            var outcome = await Send(program, wake.Session, wake.Text).ConfigureAwait(false);
            if (outcome != CodexQueueOutcome.Refused) return new(null, wake);
            wakes.End(wake);
            return new(CodexWakeReason.Refused);
        }
        finally { _one.Release(); }

        bool Holds(WakeHold? hold) => hold is not null && !(message.Pressed && hold.Caution);
    }

    /// <summary>Takes a wake back that no turn has taken, as when the pane's Codex ends: left in the queue, it would begin a turn by itself once the session is resumed.</summary>
    public async Task WithdrawAsync(CodexProgram program, CodexWakeSent wake)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try { if (wakes.Has(wake)) await WithdrawNowAsync(program, wake).ConfigureAwait(false); }
        finally { _one.Release(); }
    }

    private async Task WithdrawNowAsync(CodexProgram program, CodexWakeSent wake, CancellationToken cancellationToken = default)
    {
        if (await TakeBack(program, wake.Session, wake.Text, cancellationToken).ConfigureAwait(false) != CodexTakeBack.Unknown) wakes.End(wake);
    }

    /// <summary>
    /// Takes back what a session's queue still has of SicTerm's, before Codex resumes it: it would begin a turn by itself then. What cannot be taken back within
    /// <paramref name="limit"/> stays recorded, and the resume goes on; nothing that fails here is thrown.
    /// </summary>
    /// <param name="home">The home the resumed Codex is given (<see cref="CodexProgram.Home"/>).</param>
    /// <param name="own">Finds the agent's own program (<see cref="CodexQueue.ProgramsOf"/>), off the window's thread.</param>
    public async Task WithdrawAllAsync(string session, KeyValuePair<string, string?> home, TimeSpan limit, Func<IReadOnlyList<string>> own)
    {
        if (wakes.Of(session) is not { Count: > 0 } left) return;
        // Not disposed here, or its time would never run out for what is still under way as the wait below ends.
        var stop = new CancellationTokenSource(limit).Token;
        // Not waited for past the limit, whatever it is held up by, as a virus scan of the program can be.
        try { await Task.Run(AllAsync, CancellationToken.None).WaitAsync(limit).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }

        async Task AllAsync()
        {
            await _one.WaitAsync(stop).ConfigureAwait(false);
            try
            {
                // Never a program for the record's word alone: it has to be the agent's own (CodexQueue.Own).
                var programs = own();
                foreach (var wake in left)
                    if (!stop.IsCancellationRequested && State(wake, Clock()) != CodexWakeState.Taken && wakes.Has(wake) && CodexQueue.Own(wake.Program, programs) is { } path) await WithdrawNowAsync(new(path, home), wake, stop).ConfigureAwait(false);
            }
            finally { _one.Release(); }
        }
    }

    /// <summary>
    /// What became of <paramref name="wake"/> (<see cref="State"/>), and taken back first when no turn has taken it and nobody needs it (<paramref name="needed"/>) any more: after a stop, or
    /// behind a turn of the user's in which its results were collected, it would run as a turn for nothing.
    /// </summary>
    public async Task<CodexWakeState> FollowAsync(CodexProgram program, CodexWakeSent wake, Func<bool> needed, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(needed);
        var state = State(wake, now);
        if (state is CodexWakeState.Taken or CodexWakeState.Gone || needed() || _tries.AddOrUpdate(wake.Id, 1, (_, tried) => tried + 1) > TakeBackTries) return state;
        await WithdrawAsync(program, wake).ConfigureAwait(false);
        return State(wake, now);
    }

    /// <summary>What became of <paramref name="wake"/>; once taken it is no longer kept.</summary>
    public CodexWakeState State(CodexWakeSent wake, DateTimeOffset now)
    {
        var kept = wakes.Has(wake);
        var state = CodexWakes.Look(wake, _sessions.Log(wake.History, wake.Session), now);
        if (state == CodexWakeState.Taken) wakes.End(wake);
        return state == CodexWakeState.Taken || kept ? state : CodexWakeState.Gone;
    }
}

/// <summary>A Codex lead's launch as its window knows it now.</summary>
/// <param name="Program">Finds the Codex that runs in the pane (<see cref="CodexProgram.Of"/>), off the window's thread.</param>
/// <param name="Ends">Cancelled as the launch ends, by itself too.</param>
public sealed record CodexLaunch(CodexPane Pane, Func<CodexProgram?> Program, CancellationToken Ends);

/// <summary>
/// One Codex lead's own way to be woken, for one launch of its pane: <see cref="CodexCarrier"/>, and what becomes of each wake until a turn took it, it was taken back, or the launch ended.
/// </summary>
/// <param name="now">The launch, asked on the window's thread each time; null when it is over, or the pane is none that can be woken.</param>
/// <param name="closing">SicTerm closes, and the panes with it: a wake then stays recorded, and is taken back before its session is resumed (<see cref="CodexCarrier.WithdrawAllAsync"/>).</param>
public sealed class CodexLead(CodexCarrier carrier, Func<CodexLaunch?> now, Func<bool>? closing = null, Action<string>? log = null) : IWakeCarrier
{
    /// <summary>Between looks at whether a wake was taken: often while it is due, then for as long as the launch lasts, as it may still be.</summary>
    internal TimeSpan LookEvery { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan LateLookEvery { get; init; } = TimeSpan.FromSeconds(10);

    private volatile string? _session;
    /// <summary>How often the pane has left a session.</summary>
    private volatile int _left;
    /// <summary>How often what was under way was taken back.</summary>
    private volatile int _back;
    /// <summary>Done when the wakes under way are to be looked at now.</summary>
    private volatile TaskCompletionSource _hurry = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string? Conversation => _session;

    /// <summary>
    /// The pane's title shows that it left its session, as by /new: which one it is in is not certain now. Codex takes what is queued in the one before all the same, out of view, so
    /// a wake about to go stays, and one under way is taken back. On the window's thread.
    /// </summary>
    public void Left()
    {
        (_session, _left) = (null, _left + 1);
        Hurry();
    }

    /// <summary>What is in the queue is taken back, and what is about to go stays. On the window's thread.</summary>
    public void TakeBack()
    {
        _back++;
        Hurry();
    }

    private void Hurry()
    {
        var due = _hurry;
        _hurry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        due.TrySetResult();
    }

    public LeadUser User { get; private set; }

    public async Task<WakeHold?> HoldsAsync(CancellationToken launch)
    {
        if (now() is not { } lead) return new(WakeReason.AttendedOnly);
        var left = _left;
        // Back on the window's thread, which reads what is kept here.
        var (hold, session, user) = await Task.Run(() => carrier.AskAsync(lead.Pane, lead.Program(), carrier.Clock(), launch), launch);
        // Of before the pane left it.
        if (_left != left) return new(WakeReason.UnverifiedSession);
        (_session, User) = (session, user);
        return hold;
    }

    public Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became) => WakeAsync(wake, still, became, () => true);

    public async Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became, Func<bool> needed)
    {
        ArgumentNullException.ThrowIfNull(became);
        if (now() is not { } lead) return WakeReason.LeadChanged;
        CodexProgram? program = null;
        CodexWakeAnswer answer;
        var (session, left, back) = (_session, _left, _back);
        try { answer = await Task.Run(() => carrier.WakeAsync(lead.Pane, program = lead.Program(), wake, () => !lead.Ends.IsCancellationRequested && _left == left && _back == back && still(), lead.Ends, session), lead.Ends).ConfigureAwait(false); }
        catch (OperationCanceledException) { return WakeReason.LeadChanged; }
        // One before it may have been taken back, and its results are free now.
        if (answer is not { Reason: null, Wake: { } sent }) { Hurry(); return answer.Reason; }
        log?.Invoke(sent.Id + " is in Codex's queue");
        _ = Task.Run(() => FollowAsync(program!, sent, became, () => needed() && _left == left && _back == back && (_session ?? sent.Session) == sent.Session, lead.Ends), CancellationToken.None);
        return null;
    }

    private async Task FollowAsync(CodexProgram program, CodexWakeSent sent, Action<WakeState> became, Func<bool> needed, CancellationToken ends)
    {
        var last = CodexWakeState.Queued;
        // Taken before each look, so that what hurries during it is not missed. What is not needed any more as this begins is taken back at once.
        var hurry = _hurry.Task;
        try
        {
            var waits = needed();
            while (last is not (CodexWakeState.Taken or CodexWakeState.Gone))
            {
                if (waits) await Task.WhenAny(Task.Delay(last == CodexWakeState.Queued ? LookEvery : LateLookEvery, ends), hurry).ConfigureAwait(false);
                ends.ThrowIfCancellationRequested();
                (waits, hurry) = (true, _hurry.Task);
                Tell(await carrier.FollowAsync(program, sent, needed, carrier.Clock()).ConfigureAwait(false));
            }
        }
        catch (OperationCanceledException)
        {
            if (closing?.Invoke() == true) return;
            await carrier.WithdrawAsync(program, sent).ConfigureAwait(false);
            Tell(carrier.State(sent, carrier.Clock()));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { log?.Invoke(sent.Id + " is no longer followed: " + exception.Message); became(WakeState.NotTaken); }

        void Tell(CodexWakeState state)
        {
            if (state == last) return;
            last = state;
            log?.Invoke(sent.Id + " is " + state);
            if (state != CodexWakeState.Queued)
                became(state switch { CodexWakeState.Taken => WakeState.Taken, CodexWakeState.Stopped => WakeState.Stopped, CodexWakeState.Gone => WakeState.Withdrawn, _ => WakeState.NotTaken });
        }
    }
}
