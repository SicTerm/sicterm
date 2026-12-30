using System.Runtime.CompilerServices;
using Sic.Core.Agents;
using Sic.Core.Sessions.Runtime;

namespace Sic.Core.Sessions.Live;

/// <summary>
/// How a <see cref="GrokLiveReader"/> reads: how often it looks at meta.json, the least time between two reads of the database (each copies it), the longest wait
/// after reads that failed, how many of those before it is told, and how much of the session's newest turns it begins with, in bytes of memory.
/// </summary>
public sealed record GrokLiveOptions
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan ReadGap { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan LongestRetry { get; init; } = TimeSpan.FromSeconds(5);
    public int FailuresTold { get; init; } = 8;
    public int SnapshotBytes { get; init; } = LiveReducer.DefaultBudget;
}

/// <summary>
/// Follows a Grok session. Grok keeps no log: it writes each state of the session whole, under a new root. So each look takes the root meta.json
/// names, passes over one already read, and has <see cref="GrokHistoryReader"/> read and verify any other in full (a private copy, every
/// hash, one identity). What changed is told by the turns' own record hashes, in order, so a reply that grows within one turn is a
/// <see cref="BlockChange.Replace"/> though there are as many turns as before.
/// <para>A read that fails says nothing of the session: Grok may not have made it yet, or be writing it, and meta.json and the database
/// may name different roots for a moment. It is tried again, ever further apart, and what was verified last stands; a session that was
/// there is never taken for empty, missing or over. Reasoning and what tools read are not shown, as in every other read of Grok's sessions.</para>
/// <para>No text is kept of what was told, only marks to know it by: of the newest <see cref="Window"/> turns those of what they hold, and of the turns
/// before them their ids' alone. A change to one of these is not told, unless another turn stands in its place.</para>
/// </summary>
public sealed class GrokLiveReader : ILiveEventSource
{
    /// <summary>A turn as it was told. <see cref="Shown"/>: false for one before what the reading began with, which is only counted.</summary>
    private sealed class Told(string id, bool shown)
    {
        public readonly string Id = id;
        public readonly bool Shown = shown;
        public TurnMark Mark;
        /// <summary>The marks of the turn's record as last read, and of the user's words and the reply in it.</summary>
        public ulong Record, UserText, Reply;
        public string? Model;
        public bool Replying, Ended;
    }

    /// <summary>What a turn is known by: the marks of its id and of its message's, 0 for one that is not written yet.</summary>
    private readonly record struct TurnMark(ulong Turn, ulong Message)
    {
        /// <summary>Whether they are two turns. An id that is not written yet says nothing.</summary>
        public bool Differs(TurnMark other) => Turn != 0 && other.Turn != 0 && Turn != other.Turn || Message != 0 && other.Message != 0 && Message != other.Message;
    }

    /// <summary>How many of the newest turns are followed for changes within them.</summary>
    internal const int Window = 64;

    /// <summary>How many looks are made for the last state of a session whose agent has exited.</summary>
    private const int LastLooks = 5;

    private readonly Func<CancellationToken, GrokRead> _read;
    private readonly Func<string?> _namedRoot;
    private readonly GrokLiveOptions _options;
    private readonly TimeProvider _time;
    private readonly LiveNumbering _numbers;
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _disposed = new();
    /// <summary>The turns before those in <see cref="_turns"/>, and the newest ones.</summary>
    private readonly List<TurnMark> _past = [];
    private readonly List<Told> _turns = [];
    /// <summary>What was read and not given yet, of one look at most: the session is not looked at again before all of it is.</summary>
    private readonly Queue<LiveEvent> _waiting = new();
    private string? _root;
    private int _reading, _failures;
    private bool _told;
    private string? _why;
    private volatile bool _startsLate;

    /// <summary>Follows session <paramref name="sessionId"/> of a Grok home, which need not be there yet.</summary>
    public GrokLiveReader(string grokHome, string sessionId, SessionStamp session, GrokLiveOptions? options = null, TimeProvider? time = null)
        : this(session, stop => LinkedAt(grokHome, sessionId) is { } linked ? GrokRead.Unavailable(linked) : GrokHistoryReader.Read(grokHome, sessionId, stop), () => NamedRoot(grokHome, sessionId), options, time)
    {
        if (!CanonicalGuid.IsValid(sessionId)) throw new ArgumentException("The id is not a Grok session id.", nameof(sessionId));
    }

    /// <summary>With the reads given (tests).</summary>
    internal GrokLiveReader(SessionStamp session, Func<CancellationToken, GrokRead> read, Func<string?> namedRoot, GrokLiveOptions? options = null, TimeProvider? time = null)
    {
        (_read, _namedRoot, _options, _time) = (read, namedRoot, options ?? new(), time ?? TimeProvider.System);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.Interval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.FailuresTold, nameof(options));
        _numbers = new LiveNumbering(session);
    }

    /// <summary>The session holds turns before the first one the reading began with, since its last reset. On any thread.</summary>
    internal bool StartsLate => _startsLate;

    /// <summary>The root of the last state that was verified; null before the first. A reading that was stopped may still have some of its events to give.</summary>
    public string? VerifiedRoot => _root;

    /// <summary>How many turns are followed for changes, and how many are known by their ids alone (tests).</summary>
    internal (int Followed, int Past) Kept => (_turns.Count, _past.Count);

    /// <summary>The agent has exited: the session is read once more, and the events end.</summary>
    public void Finish() => _finish.TrySetResult();

    public async IAsyncEnumerable<LiveEvent> ReadAsync([EnumeratorCancellation] CancellationToken stop)
    {
        ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
        if (Interlocked.Exchange(ref _reading, 1) != 0) throw new InvalidOperationException("The session is being read already.");
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, _disposed.Token);
            var token = either.Token;
            var last = 0;
            var (finishing, over) = (false, false);
            TimeSpan? wait = null;
            while (!token.IsCancellationRequested)
            {
                // Taken off just as it is given: the rest stays for the next reading if this one is stopped.
                if (_waiting.Count > 0) { yield return _waiting.Dequeue(); continue; }
                if (over) yield break;
                if (wait is { } time)
                {
                    wait = null;
                    var next = Task.Delay(time, _time, token);
                    await (finishing ? Task.WhenAny(next) : Task.WhenAny(next, _finish.Task)).ConfigureAwait(false);
                    continue;
                }
                // Asked before the look, so that what Grok wrote last is in it.
                finishing = _finish.Task.IsCompleted;
                var began = _time.GetTimestamp();
                var (events, read) = await Task.Run(() => Look(token), CancellationToken.None).ConfigureAwait(false);
                foreach (var live in events) _waiting.Enqueue(live);
                over = finishing && !token.IsCancellationRequested && (_failures == 0 || ++last >= LastLooks);
                // No look is had any more, and the last ones failed: that is said, however few they were.
                if (over && _failures > 0 && !_told)
                {
                    _told = true;
                    foreach (var live in _numbers.Take([new(null, null, new SourceUnavailable(_why ?? "The session cannot be read."))])) _waiting.Enqueue(live);
                }
                wait = Wait(read, _time.GetElapsedTime(began));
            }
        }
        finally { Volatile.Write(ref _reading, 0); }
    }

    /// <summary>
    /// How long until the next look: longer after each read that failed; after one that read the database, long enough that reading takes no more
    /// than a fifth of the time, however large the session.
    /// </summary>
    internal TimeSpan Wait(bool read, TimeSpan took)
    {
        if (_failures > 0) return Least(_options.Interval * Math.Pow(2, Math.Min(_failures - 1, 16)), _options.LongestRetry);
        if (!read) return _options.Interval;
        return took * 4 > _options.ReadGap ? took * 4 : _options.ReadGap;

        static TimeSpan Least(TimeSpan one, TimeSpan other) => one < other ? one : other;
    }

    /// <summary>One look: what the session's state adds to what was told of it.</summary>
    internal IReadOnlyList<LiveEvent> Poll(CancellationToken stop = default) => Look(stop).Events;

    private (IReadOnlyList<LiveEvent> Events, bool Read) Look(CancellationToken stop)
    {
        // The root names every turn, so one already told holds nothing new.
        if (_root is not null && !_told && _namedRoot() == _root) { _failures = 0; return ([], false); }
        GrokRead read;
        try { read = _read(stop); }
        catch (OperationCanceledException) { return ([], true); }
        var changes = new List<LiveChange>();
        switch (read)
        {
            case { Status: GrokReadStatus.Ready, Session: { } session }: Tell(session, changes); break;
            // No turn yet, by its own meta.json. Of a session that had some, that is no proof they are gone.
            case { Status: GrokReadStatus.Empty } when _root is null:
                if (_told) changes.Add(new(null, null, new SourceReset("The session can be read again.")));
                (_failures, _told) = (0, false);
                break;
            default:
                _why = read.Status == GrokReadStatus.Missing ? "The session is not there." : read.Reason ?? "The session cannot be read.";
                if (++_failures == _options.FailuresTold)
                {
                    _told = true;
                    changes.Add(new(null, null, new SourceUnavailable(_why)));
                }
                break;
        }
        return (_numbers.Take(changes), true);
    }

    private void Tell(GrokSession session, List<LiveChange> changes)
    {
        var turns = session.Turns;
        if (Departs(turns) is { } reason)
        {
            _past.Clear();
            _turns.Clear();
            changes.Add(new(null, null, new SourceReset(reason)));
        }
        var first = 0;
        if (_turns.Count == 0) _startsLate = (first = FirstShown(turns)) > 0;
        for (var i = _past.Count; i < turns.Count; i++)
        {
            var at = i - _past.Count;
            if (at < _turns.Count) Update(_turns[at], turns[i], changes);
            else
            {
                var told = new Told(LiveBounds.Id("turn:" + (turns[i].TurnId is { Length: > 0 } id ? id : i.ToString(System.Globalization.CultureInfo.InvariantCulture))), i >= first);
                _turns.Add(told);
                if (told.Shown) Begin(told, turns[i], changes);
                Take(told, turns[i]);
            }
            // A turn that another follows is over, whatever its record says.
            if (i < turns.Count - 1) End(_turns[at], TurnOutcome.Unknown, null, null, changes);
        }
        if (_turns.Count > Window)
        {
            _past.AddRange(_turns.Take(_turns.Count - Window).Select(turn => turn.Mark));
            _turns.RemoveRange(0, _turns.Count - Window);
        }
        _root = session.Root;
        // Read again, and nothing is new: said by naming the last turn once more, which changes nothing of it. With no turn, nothing is shown that a reset could take away.
        if (_told && changes.Count == 0)
            changes.Add(_turns.LastOrDefault() is { } newest ? new LiveChange(newest.Id, null, new TurnStarted(newest.Model)) : new LiveChange(null, null, new SourceReset("The session can be read again.")));
        (_failures, _told) = (0, false);
    }

    /// <summary>Why the turns do not go on from those told: fewer, or another in the place of one; null when they do.</summary>
    private string? Departs(IReadOnlyList<GrokTurn> turns)
    {
        if (turns.Count < _past.Count + _turns.Count) return "The session holds fewer turns than before.";
        for (var i = 0; i < _past.Count + _turns.Count; i++)
            if ((i < _past.Count ? _past[i] : _turns[i - _past.Count].Mark).Differs(MarkOf(turns[i]))) return "The session's turns were replaced.";
        return null;
    }

    private static TurnMark MarkOf(GrokTurn turn) => new(LiveBounds.MarkOf(turn.TurnId), LiveBounds.MarkOf(turn.UserMessageId));

    /// <summary>Notes what a turn holds as it is told. An id once known stays.</summary>
    private static void Take(Told told, GrokTurn turn)
    {
        var mark = MarkOf(turn);
        told.Mark = new(mark.Turn != 0 ? mark.Turn : told.Mark.Turn, mark.Message != 0 ? mark.Message : told.Mark.Message);
        (told.Record, told.UserText, told.Reply) = (LiveBounds.MarkOf(turn.RecordHash), LiveBounds.MarkOf(turn.UserText), LiveBounds.MarkOf(turn.Reply));
        told.Model = LiveBounds.Cut(turn.Model, LiveBounds.NameLimit) ?? told.Model;
    }

    /// <summary>The first of the newest turns that together stay within <see cref="GrokLiveOptions.SnapshotBytes"/>; the last one in any case.</summary>
    private int FirstShown(IReadOnlyList<GrokTurn> turns)
    {
        var first = turns.Count;
        for (long bytes = 0; first > 0; first--)
        {
            bytes += 2L * (turns[first - 1].UserText.Length + turns[first - 1].Reply.Length) + 2 * LiveReducer.BlockCost;
            if (bytes > _options.SnapshotBytes && first < turns.Count) break;
        }
        return first;
    }

    private static void Begin(Told told, GrokTurn turn, List<LiveChange> changes)
    {
        changes.Add(new(told.Id, turn.UserAt, new TurnStarted(turn.Model)));
        if (turn.UserText.Length > 0)
        {
            changes.Add(new(told.Id, turn.UserAt, new BlockChanged(told.Id + "/user", BlockKind.UserText, BlockChange.Start, turn.UserText)));
            changes.Add(new(told.Id, turn.UserAt, new BlockChanged(told.Id + "/user", BlockKind.UserText, BlockChange.Finish, null)));
        }
        Reply(told, turn, changes);
        Ended(told, turn, changes);
    }

    private static void Update(Told told, GrokTurn now, List<LiveChange> changes)
    {
        if (told.Record == LiveBounds.MarkOf(now.RecordHash)) return;
        var (userText, reply, model) = (told.UserText, told.Reply, told.Model);
        Take(told, now);
        if (!told.Shown) return;
        // The model is written with the turn's end.
        if (told.Model != model) changes.Add(new(told.Id, now.UserAt, new TurnStarted(told.Model)));
        if (told.UserText != userText) changes.Add(new(told.Id, now.UserAt, new BlockChanged(told.Id + "/user", BlockKind.UserText, BlockChange.Replace, now.UserText)));
        if (told.Reply != reply) Reply(told, now, changes);
        Ended(told, now, changes);
    }

    private static void Reply(Told told, GrokTurn turn, List<LiveChange> changes)
    {
        if (turn.Reply.Length == 0 && !told.Replying) return;
        changes.Add(new(told.Id, turn.ReplyAt, new BlockChanged(told.Id + "/reply", BlockKind.AssistantText, told.Replying ? BlockChange.Replace : BlockChange.Start, turn.Reply)));
        told.Replying = true;
    }

    /// <summary>Ends a turn whose record says that it is done. One that ended with nothing said may have been stopped, which the record does not tell.</summary>
    private static void Ended(Told told, GrokTurn turn, List<LiveChange> changes)
    {
        if (turn.Complete) End(told, turn.Reply.Length > 0 ? TurnOutcome.Completed : TurnOutcome.Unknown, "done", turn.EndedAt, changes);
    }

    private static void End(Told told, TurnOutcome outcome, string? reason, DateTimeOffset? at, List<LiveChange> changes)
    {
        if (told.Ended) return;
        told.Ended = true;
        if (!told.Shown) return;
        if (told.Replying) changes.Add(new(told.Id, at, new BlockChanged(told.Id + "/reply", BlockKind.AssistantText, BlockChange.Finish, null)));
        changes.Add(new(told.Id, at, new TurnEnded(outcome, reason, ApprovalRejected: false)));
    }

    /// <summary>Why nothing of the session is read: its folder, one above it, or a file of it is a link; null when none is.</summary>
    internal static string? LinkedAt(string grokHome, string sessionId) => GrokHistoryReader.DatabasePath(grokHome, sessionId) is not { } database ? null
        : new[] { database, database + "-wal", database + "-shm", Path.Combine(Path.GetDirectoryName(database)!, GrokSessionDecoder.MetaFile) }.Select(SqliteUntouched.Linked).FirstOrDefault(why => why is not null);

    /// <summary>
    /// The root meta.json names now, when all that <see cref="GrokHistoryReader"/> asks of a session before it reads the database holds: its folder is no
    /// link, meta.json names the folder's session and a native origin, and the database is there. Null otherwise, so that the session is read in full, which
    /// says what is wrong: a root told before does not make up for any of it.
    /// </summary>
    private static string? NamedRoot(string grokHome, string sessionId)
    {
        try
        {
            if (GrokHistoryReader.DatabasePath(grokHome, sessionId) is not { } database || Path.GetDirectoryName(database) is not { } folder) return null;
            if (LinkedAt(grokHome, sessionId) is not null) return null;
            var meta = GrokSessionDecoder.ReadMeta(folder);
            return string.Equals(meta.SessionId, Path.GetFileName(folder), StringComparison.Ordinal) && meta.Origin == GrokSessionDecoder.NativeOrigin && File.Exists(database) ? meta.Root : null;
        }
        catch (Exception exception) when (SqliteHistory.IsReadFailure(exception)) { return null; }
    }

    public ValueTask DisposeAsync()
    {
        // Not disposed itself: a read under way still looks at it.
        _disposed.Cancel();
        return ValueTask.CompletedTask;
    }
}
