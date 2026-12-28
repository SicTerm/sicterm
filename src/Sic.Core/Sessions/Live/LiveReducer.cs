using System.Text;
using Sic.Core.Sessions.Runtime;

namespace Sic.Core.Sessions.Live;

/// <summary>A turn as it stands. <see cref="Outcome"/> is null while it goes on.</summary>
public sealed record LiveTurn(string? TurnId, string? Model, DateTimeOffset? StartedAt, DateTimeOffset? EndedAt = null, TurnOutcome? Outcome = null,
    string? ProviderReason = null, bool ApprovalRejected = false);

/// <summary>A block as it stands. <see cref="Truncated"/>: its beginning is not here, let go of or never seen.</summary>
public sealed record LiveBlock(string BlockId, string? TurnId, BlockKind Kind, string Text, bool Finished, string? ToolName, string? CallId, bool? IsError,
    DateTimeOffset? At, bool Truncated);

public sealed record LiveApproval(string RequestId, string? TurnId, ApprovalState State, string? CallId, string? Summary, bool Actionable);

public sealed record LiveUsage(UsageScope Scope, long? Input, long? Output, long? ContextUsed, long? ContextLimit, double? RemainingPercent, DateTimeOffset? ResetsAt);

/// <summary>
/// A session as its events left it. Blocks, turns and approvals are in the order they began. <see cref="Unavailable"/>: why the source cannot be
/// read for now; null when it can. <see cref="EarlierDropped"/>: something of the session was let go of to stay within the budget.
/// <see cref="RetainedBytes"/>: what all that is kept counts for against it.
/// </summary>
public sealed record LiveSnapshot(SessionStamp Session, IReadOnlyList<LiveTurn> Turns, IReadOnlyList<LiveBlock> Blocks, IReadOnlyList<LiveApproval> Approvals,
    IReadOnlyList<LiveUsage> Usage, string? Unavailable, bool EarlierDropped, long RetainedBytes)
{
    /// <summary>The turn under way: the last one that began, when it has not ended. One that ended without ever having begun, as a prompt that failed while it waited, does not stand in for it.</summary>
    public LiveTurn? OpenTurn { get; init; }
}

/// <summary>
/// Reduces one session's events to how it stands. What is kept is bounded, every text of it by the memory it holds: turns and approvals have an
/// eighth of the budget each, the oldest going first (of the approvals, those settled), and the blocks have the rest. Of these the oldest
/// finished ones go first, then the text of older unfinished ones, and last the beginning of the block being written. An event that changes nothing (a notification sent twice)
/// is told apart, except text appended, which may rightly repeat. Not for use by several threads at once: <see cref="LiveSessionFeed"/> is.
/// </summary>
public sealed class LiveReducer
{
    /// <summary>What a session may take, in bytes of memory: two for each character there is room for, and <see cref="BlockCost"/> for each block, turn and approval.</summary>
    public const int DefaultBudget = 2 * 1024 * 1024;

    /// <summary>The smallest budget still holds the longest turn, approval and unwritten block that <see cref="LiveBounds"/> lets through.</summary>
    internal const int BlockCost = 256, SmallestBudget = 64 * 1024, MaxTurns = 500, MaxSettledApprovals = 100, MaxPendingApprovals = 100;

    private sealed class Block(string id, string? turnId, BlockKind kind, DateTimeOffset? at)
    {
        public readonly string Id = id;
        public readonly string? TurnId = turnId;
        public readonly BlockKind Kind = kind;
        public readonly DateTimeOffset? At = at;
        public StringBuilder Text = new();
        public string? ToolName, CallId;
        public bool? IsError;
        public bool Finished, Truncated;
        /// <summary>The text counts for the room its buffer has, which may be more than its length.</summary>
        public long Cost => BlockCost + 2L * Text.Capacity + LiveBounds.Bytes(Id) + LiveBounds.Bytes(TurnId) + LiveBounds.Bytes(ToolName) + LiveBounds.Bytes(CallId);
    }

    private static long CostOf(LiveTurn turn) => BlockCost + LiveBounds.Bytes(turn.TurnId) + LiveBounds.Bytes(turn.Model) + LiveBounds.Bytes(turn.ProviderReason);

    private static long CostOf(LiveApproval approval) =>
        BlockCost + LiveBounds.Bytes(approval.RequestId) + LiveBounds.Bytes(approval.TurnId) + LiveBounds.Bytes(approval.CallId) + LiveBounds.Bytes(approval.Summary);

    private readonly SessionStamp _session;
    private readonly int _budget;
    private readonly List<LiveTurn> _turns = [];
    private readonly List<Block> _blocks = [];
    private readonly Dictionary<string, Block> _byId = new(StringComparer.Ordinal);
    private readonly List<LiveApproval> _approvals = [];
    private readonly SortedDictionary<UsageScope, LiveUsage> _usage = [];
    private string? _unavailable;
    private bool _earlierDropped;
    private long _blockBytes, _turnBytes, _approvalBytes;
    /// <summary>The last turn that began, and the one the turn's usage is of. The first is told apart from a turn with no id by <see cref="_began"/>.</summary>
    private string? _active, _usageTurn;
    private bool _began;

    private long Retained => _blockBytes + _turnBytes + _approvalBytes + LiveBounds.Bytes(_unavailable);

    public LiveReducer(SessionStamp session, int budget = DefaultBudget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(budget, SmallestBudget);
        (_session, _budget) = (session, budget);
    }

    /// <summary>Takes one event of this session's; false when it changed nothing, or is another session's.</summary>
    public bool Apply(LiveEvent live)
    {
        if (live.Session != _session) return false;
        live = LiveBounds.Fit(live);
        if (live.Payload is SourceUnavailable gone)
        {
            if (_unavailable == gone.Reason) return false;
            _unavailable = gone.Reason;
            Trim(null);
            return true;
        }
        var changed = live.Payload switch
        {
            TurnStarted started => Started(started, live.TurnId, live.At),
            BlockChanged block => Changed(block, live.TurnId, live.At),
            ApprovalChanged approval => Approved(approval, live.TurnId),
            TurnEnded ended => Ended(ended, live.TurnId, live.At),
            UsageChanged usage => Used(usage, live.TurnId),
            SourceReset => Reset(),
            _ => false
        };
        // Anything the source says shows that it is read again, a repeat too.
        if (_unavailable is null) return changed;
        _unavailable = null;
        return true;
    }

    public LiveSnapshot Snapshot() => new(_session, [.. _turns],
        [.. _blocks.Select(block => new LiveBlock(block.Id, block.TurnId, block.Kind, block.Text.ToString(), block.Finished, block.ToolName, block.CallId, block.IsError, block.At, block.Truncated))],
        [.. _approvals], [.. _usage.Values], _unavailable, _earlierDropped, Retained) { OpenTurn = Active };

    private LiveTurn? Active => _began ? _turns.FindLast(turn => turn.TurnId == _active && turn.Outcome is null) : null;

    private bool Started(TurnStarted started, string? turnId, DateTimeOffset? at)
    {
        // With no id, only a turn still open can be the one meant again.
        var known = _turns.FindLastIndex(turn => turn.TurnId == turnId && (turnId is not null || turn.Outcome is null));
        if (known >= 0)
        {
            if (started.Model is null || started.Model == _turns[known].Model) return false;
            Set(known, _turns[known] with { Model = started.Model });
            return true;
        }
        (_active, _began) = (turnId, true);
        Add(new LiveTurn(turnId, started.Model, at));
        _usage.Remove(UsageScope.Turn);
        _usageTurn = turnId;
        return true;
    }

    private void Add(LiveTurn turn)
    {
        _turns.Add(turn);
        _turnBytes += CostOf(turn);
        Evict();
    }

    /// <summary>Changes a turn, which may make it larger. An older one may be let go of by it: no index into the turns is good after this.</summary>
    private void Set(int at, LiveTurn turn)
    {
        _turnBytes += CostOf(turn) - CostOf(_turns[at]);
        _turns[at] = turn;
        Evict();
    }

    /// <summary>Holds the turns to their share of the budget, and then all that is kept to the whole of it.</summary>
    private void Evict()
    {
        // The oldest go first, but neither the one under way nor the newest.
        var active = Active;
        while (_turns.Count > MaxTurns || _turnBytes > _budget / 8)
        {
            var oldest = _turns.FindIndex(0, _turns.Count - 1, other => !ReferenceEquals(other, active));
            if (oldest < 0) break;
            _turnBytes -= CostOf(_turns[oldest]);
            _turns.RemoveAt(oldest);
            _earlierDropped = true;
        }
        Trim(null);
    }

    private bool Ended(TurnEnded ended, string? turnId, DateTimeOffset? at)
    {
        var known = _turns.FindLastIndex(turn => turnId is null ? turn.Outcome is null : turn.TurnId == turnId);
        if (known < 0)
        {
            // The end of a turn whose start was never seen. One without an id could be any turn's.
            if (turnId is null) return false;
            Add(new LiveTurn(turnId, null, null));
            known = _turns.Count - 1;
        }
        // An end already told stands, unless nothing said how the turn ended and now something does.
        if (_turns[known].Outcome is { } before && (before != TurnOutcome.Unknown || ended.Outcome == TurnOutcome.Unknown)) return false;
        var id = _turns[known].TurnId;
        Set(known, _turns[known] with
        {
            Outcome = ended.Outcome, ProviderReason = ended.ProviderReason, EndedAt = at ?? _turns[known].EndedAt,
            ApprovalRejected = ended.ApprovalRejected || _turns[known].ApprovalRejected || id is not null && _approvals.Any(approval => approval.TurnId == id && approval.State == ApprovalState.Rejected)
        });
        return true;
    }

    private bool Changed(BlockChanged change, string? turnId, DateTimeOffset? at)
    {
        if (!_byId.TryGetValue(change.BlockId, out var block))
        {
            // The end of a block let go of, or never seen, with nothing to show for it.
            if (change is { Change: BlockChange.Finish or BlockChange.Append, Text: null or "" }) return false;
            block = new Block(change.BlockId, turnId, change.Kind, at) { Finished = change.Change == BlockChange.Finish, Truncated = change.Change == BlockChange.Append };
            Fill(block, change);
            if (change.Text is not null) Write(block, change.Text, replace: false);
            if (block.Finished) Fitted(block);
            _blocks.Add(block);
            _byId.Add(block.Id, block);
            _blockBytes += block.Cost;
            Trim(block);
            return true;
        }
        _blockBytes -= block.Cost;
        var changed = Fill(block, change);
        switch (change.Change)
        {
            case BlockChange.Start:
                // Sent again, or late: it says nothing of a block that has text.
                if (change.Text is { Length: > 0 } first && !block.Finished && block.Text.Length == 0 && !block.Truncated) { Write(block, first, replace: false); changed = true; }
                break;
            case BlockChange.Append:
                // What comes after the whole text is part of it already.
                if (change.Text is { Length: > 0 } more && !block.Finished) { Write(block, more, replace: false); changed = true; }
                break;
            case BlockChange.Replace or BlockChange.Finish:
                if (change.Text is { } whole && !block.Text.Equals(whole.AsSpan())) { Write(block, whole, replace: true); changed = true; }
                if (change.Change == BlockChange.Finish && !block.Finished) { block.Finished = changed = true; Fitted(block); }
                break;
        }
        _blockBytes += block.Cost;
        if (changed) Trim(block);
        return changed;
    }

    private static bool Fill(Block block, BlockChanged change)
    {
        var changed = false;
        if (change.ToolName is { } tool && tool != block.ToolName) { block.ToolName = tool; changed = true; }
        if (change.CallId is { } call && call != block.CallId) { block.CallId = call; changed = true; }
        if (change.IsError is { } error && error != block.IsError) { block.IsError = error; changed = true; }
        return changed;
    }

    /// <summary>Writes to a block's text. Of what is longer than all the budget only the end is taken, so that it is never held whole.</summary>
    private void Write(Block block, string text, bool replace)
    {
        var most = _budget / 2;
        if (text.Length > most)
        {
            var from = text.Length - most;
            if (char.IsLowSurrogate(text[from])) from++;
            block.Text = new StringBuilder(text, from, text.Length - from, text.Length - from);
            block.Truncated = true;
        }
        // A new buffer: one cleared would keep the room the longest text had.
        else if (replace) (block.Text, block.Truncated) = (new StringBuilder(text), false);
        else block.Text.Append(text);
    }

    /// <summary>Lets go of the room left in the buffer of a block that is done.</summary>
    private static void Fitted(Block block)
    {
        if (block.Text.Capacity > block.Text.Length + 64) block.Text = new StringBuilder(block.Text.ToString());
    }

    /// <summary>
    /// Lets go of what is past the budget, down to seven eighths of it, so that a session at its limit is not trimmed at every word.
    /// <paramref name="current"/>, which was just written, goes last; when it was no block that grew, the newest does.
    /// </summary>
    private void Trim(Block? current)
    {
        if (Retained <= _budget) return;
        current ??= _blocks.LastOrDefault();
        long target = _budget / 8 * 7;
        Drop(block => block.Finished);
        if (Retained > target)
            foreach (var block in _blocks)
            {
                if (Retained <= target) break;
                if (block != current) Cut(block, 0);
            }
        Drop(_ => true);
        if (current is not null && Retained > target) Cut(current, (int)Math.Max(0, (target - (Retained - 2L * current.Text.Capacity)) / 2));

        void Drop(Func<Block, bool> may)
        {
            var gone = new HashSet<Block>();
            foreach (var block in _blocks)
            {
                if (Retained <= target) break;
                if (block == current || !may(block)) continue;
                gone.Add(block);
                _byId.Remove(block.Id);
                _blockBytes -= block.Cost;
            }
            if (gone.Count == 0) return;
            _blocks.RemoveAll(gone.Contains);
            _earlierDropped = true;
        }

        void Cut(Block block, int keep)
        {
            var cut = Math.Max(0, block.Text.Length - keep);
            // Never half a surrogate pair.
            if (cut > 0 && cut < block.Text.Length && char.IsLowSurrogate(block.Text[cut])) cut++;
            _blockBytes -= block.Cost;
            // A new buffer again: text taken from the front of one frees nothing.
            block.Text = new StringBuilder(block.Text.ToString(cut, block.Text.Length - cut));
            block.Truncated |= cut > 0;
            _blockBytes += block.Cost;
        }
    }

    private bool Approved(ApprovalChanged change, string? turnId)
    {
        // The same id in another turn, or in none, is another request.
        var known = _approvals.FindLastIndex(approval => approval.RequestId == change.RequestId && approval.TurnId == turnId);
        if (known < 0)
        {
            var added = new LiveApproval(change.RequestId, turnId, change.State, change.CallId, change.Summary, change.Actionable);
            _approvals.Add(added);
            _approvalBytes += CostOf(added);
        }
        else
        {
            var before = _approvals[known];
            var after = before with { State = change.State, CallId = change.CallId ?? before.CallId, Summary = change.Summary ?? before.Summary, Actionable = change.Actionable };
            // A settled request sent again as pending is the old notification, not a new request.
            if (after == before || before.State != ApprovalState.Pending && change.State == ApprovalState.Pending) return false;
            _approvals[known] = after;
            _approvalBytes += CostOf(after) - CostOf(before);
        }
        while (_approvals.Count > 1)
        {
            var pending = _approvals.Count(approval => approval.State == ApprovalState.Pending);
            var (tooLarge, tooManySettled) = (_approvalBytes > _budget / 8, _approvals.Count - pending > MaxSettledApprovals);
            if (!tooLarge && !tooManySettled && pending <= MaxPendingApprovals) break;
            // The newest stays, and those settled go before any that waits for an answer.
            var others = _approvals.Count - 1;
            var oldest = tooLarge || tooManySettled ? _approvals.FindIndex(0, others, approval => approval.State != ApprovalState.Pending) : -1;
            if (oldest < 0) oldest = Math.Max(0, _approvals.FindIndex(0, others, approval => approval.State == ApprovalState.Pending));
            _approvalBytes -= CostOf(_approvals[oldest]);
            _approvals.RemoveAt(oldest);
            _earlierDropped = true;
        }
        Trim(null);
        return true;
    }

    private bool Used(UsageChanged change, string? turnId)
    {
        if (change.Scope == UsageScope.Turn && turnId is not null && turnId != _usageTurn)
        {
            // Another turn's does not touch that of the one under way.
            if (Active is not null) return false;
            _usage.Remove(UsageScope.Turn);
            _usageTurn = turnId;
        }
        var before = _usage.GetValueOrDefault(change.Scope) ?? new LiveUsage(change.Scope, null, null, null, null, null, null);
        long? Counted(long? had, long? given) => given is null ? had : change.IsDelta ? (had ?? 0) + given : given;
        var after = new LiveUsage(change.Scope, Counted(before.Input, change.Input), Counted(before.Output, change.Output), Counted(before.ContextUsed, change.ContextUsed),
            change.ContextLimit ?? before.ContextLimit, change.RemainingPercent ?? before.RemainingPercent, change.ResetsAt ?? before.ResetsAt);
        if (after == before) return false;
        _usage[change.Scope] = after;
        return true;
    }

    /// <summary>Everything read from the source goes. The account's plan is not the session's, and stays.</summary>
    private bool Reset()
    {
        _turns.Clear();
        _blocks.Clear();
        _byId.Clear();
        _approvals.Clear();
        _usage.Remove(UsageScope.Turn);
        _usage.Remove(UsageScope.ContextWindow);
        (_blockBytes, _turnBytes, _approvalBytes, _earlierDropped) = (0, 0, 0, false);
        (_active, _usageTurn, _began) = (null, null, false);
        return true;
    }
}
