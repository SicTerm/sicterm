using System.Text.Json;
using Sic.Core.Sessions.Runtime;

namespace Sic.Core.Sessions.Live;

/// <summary>Which way a JSON-RPC message went. Each side numbers its own requests, so an id alone does not say whose it is.</summary>
public enum LiveDirection { FromAgent, ToAgent }

/// <summary>
/// Turns the JSON-RPC messages between SicTerm and an agent into <see cref="LiveEvent"/>s, for one session of the connection: the same messages
/// always give the same events. Both directions are given, since a request for approval is answered in what goes to the agent. A message
/// of another session, of a kind not known, or that is no JSON gives nothing. Whether an approval was rejected, and how the turn then
/// ended, are told apart, each from its own message; that a turn ended says nothing of whether what it ran succeeded.
/// <para>What is kept between messages is bounded, whatever the agent leaves open: past <see cref="MaxOpen"/> blocks or <see cref="MaxApprovals"/>
/// requests, or <see cref="MaxKeptBytes"/> of either, the oldest is told as done with.</para>
/// </summary>
public abstract class NativeLiveNormalizer
{
    private sealed record OpenBlock(string Id, BlockKind Kind, string? TurnId, string? Tool, string? Call)
    {
        public readonly long Bytes = EntryCost + LiveBounds.Bytes(Id) + LiveBounds.Bytes(TurnId) + LiveBounds.Bytes(Tool) + LiveBounds.Bytes(Call);
        /// <summary>Set by <see cref="NativeLiveNormalizer.Mark"/>, and gone with the block.</summary>
        public bool Marked;
    }

    internal const int MaxOpen = 1000, MaxApprovals = 100;

    /// <summary>The most all the open blocks may take together, in bytes of memory, and all the requests, their options among them. One of either is always far smaller.</summary>
    internal const long MaxKeptBytes = LiveReducer.DefaultBudget / 8;

    /// <summary>What an entry of a list or a dictionary counts for beside its texts.</summary>
    private const int EntryCost = 64;

    private protected sealed class Approval(string requestId, string? turnId, string? callId, string? summary, IReadOnlyDictionary<string, ApprovalState>? options)
    {
        public readonly string RequestId = requestId;
        public readonly string? TurnId = turnId, CallId = callId, Summary = summary;
        public ApprovalState State = ApprovalState.Pending;
        public bool Actionable = !LiveBounds.WasShortened(requestId);
        /// <summary>What choosing each of the request's options means, for a protocol that answers with one. It goes with the request, however that ends.</summary>
        public readonly IReadOnlyDictionary<string, ApprovalState>? Options = options;
        public readonly long Bytes = EntryCost + LiveBounds.Bytes(requestId) + LiveBounds.Bytes(turnId) + LiveBounds.Bytes(callId) + LiveBounds.Bytes(summary)
            + (options?.Keys.Sum(option => EntryCost + LiveBounds.Bytes(option)) ?? 0);
        /// <summary>When it was asked, among the others.</summary>
        public long Place;
    }

    private readonly LiveNumbering _numbers;
    private readonly List<LiveChange> _changes = [];
    private readonly List<OpenBlock> _open = [];
    /// <summary>The turns something was rejected in, the oldest first.</summary>
    private readonly List<string> _rejected = [];
    private DateTimeOffset? _at;
    private int _notes;
    private long _asked, _openBytes;

    /// <summary>The requests for approval not yet done with, by their id.</summary>
    private protected readonly Dictionary<string, Approval> Approvals = new(StringComparer.Ordinal);

    /// <summary>How many requests and blocks are kept (tests).</summary>
    internal (int Approvals, int Blocks) Kept => (Approvals.Count, _open.Count);

    /// <summary>What they count for, each held to <see cref="MaxKeptBytes"/> (tests).</summary>
    internal (long Approvals, long Blocks) KeptBytes => (Approvals.Values.Sum(approval => approval.Bytes), _openBytes);

    private protected NativeLiveNormalizer(SessionStamp session) => _numbers = new LiveNumbering(session);

    /// <summary>The events one message gives, none for most. <paramref name="at"/>: when it was sent or came, if known.</summary>
    public IReadOnlyList<LiveEvent> Normalize(LiveDirection direction, string message, DateTimeOffset? at = null)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            return Normalize(direction, document.RootElement, at);
        }
        catch (JsonException) { return []; }
    }

    /// <inheritdoc cref="Normalize(LiveDirection, string, DateTimeOffset?)"/>
    public IReadOnlyList<LiveEvent> Normalize(LiveDirection direction, JsonElement message, DateTimeOffset? at = null)
    {
        _at = at;
        Read(direction, message);
        return _numbers.Take(_changes);
    }

    private protected abstract void Read(LiveDirection direction, JsonElement message);

    /// <summary>Takes the time the agent itself gives a message, in place of when it came. Null leaves that.</summary>
    private protected void Sent(DateTimeOffset? at) => _at = at ?? _at;

    private protected void Say(string? turnId, LivePayload payload) => _changes.Add(new(turnId, _at, payload));

    private protected bool IsOpen(string blockId) => Find(blockId) is not null;

    /// <summary>Marks an open block, for the protocol to know it by for as long as it is open.</summary>
    private protected void Mark(string blockId) { if (Find(blockId) is { } open) open.Marked = true; }

    private protected bool IsMarked(string blockId) => Find(blockId) is { Marked: true };

    private OpenBlock? Find(string blockId)
    {
        var id = LiveBounds.Id(blockId);
        return _open.Find(block => block.Id == id);
    }

    private protected void Start(string? turnId, string blockId, BlockKind kind, string? text, string? tool = null, string? call = null)
    {
        if (IsOpen(blockId)) return;
        var open = new OpenBlock(LiveBounds.Id(blockId), kind, turnId, LiveBounds.Cut(tool, LiveBounds.NameLimit), LiveBounds.Id(call));
        while (_open.Count >= MaxOpen || _open.Count > 0 && _openBytes + open.Bytes > MaxKeptBytes) Change(_open[0].Id, BlockChange.Finish, null);
        _open.Add(open);
        _openBytes += open.Bytes;
        Say(turnId, new BlockChanged(open.Id, kind, BlockChange.Start, text, open.Tool, open.Call));
    }

    /// <summary>Changes an open block. One that is not open is left as it ended.</summary>
    private protected void Change(string blockId, BlockChange change, string? text, bool? isError = null)
    {
        if (Find(blockId) is not { } open) return;
        if (change == BlockChange.Finish && _open.Remove(open)) _openBytes -= open.Bytes;
        Say(open.TurnId, new BlockChanged(open.Id, open.Kind, change, text, open.Tool, open.Call, isError));
    }

    private protected void Whole(string? turnId, string blockId, BlockKind kind, string text, bool? isError = null)
    {
        Say(turnId, new BlockChanged(blockId, kind, BlockChange.Start, text, IsError: isError));
        Say(turnId, new BlockChanged(blockId, kind, BlockChange.Finish, null, IsError: isError));
    }

    /// <summary>A note that has no id of its own.</summary>
    private protected void Note(string? turnId, BlockKind kind, string? text, bool? isError = null)
    {
        if (!string.IsNullOrWhiteSpace(text)) Whole(turnId, "note:" + ++_notes, kind, text, isError);
    }

    private protected void Asked(string requestId, string? turnId, string? callId, string? summary, IReadOnlyDictionary<string, ApprovalState>? options = null)
    {
        if (Approvals.ContainsKey(requestId)) return;
        var asked = new Approval(requestId, turnId, callId, LiveBounds.Cut(summary, LiveBounds.WordsLimit), options) { Place = ++_asked };
        while (Approvals.Count >= MaxApprovals || Approvals.Count > 0 && KeptBytes.Approvals + asked.Bytes > MaxKeptBytes)
        {
            var oldest = Approvals.Values.MinBy(approval => approval.Place)!;
            Settle(oldest, ApprovalState.Expired);
            Approvals.Remove(oldest.RequestId);
        }
        Approvals[requestId] = asked;
        Say(turnId, new ApprovalChanged(requestId, ApprovalState.Pending, callId, asked.Summary, asked.Actionable));
    }

    /// <summary>Settles a request, or with <see cref="ApprovalState.Pending"/> says that it takes no answer any more though what was decided is not known.</summary>
    private protected void Settle(Approval approval, ApprovalState state)
    {
        if (approval.State != ApprovalState.Pending || state == ApprovalState.Pending && !approval.Actionable) return;
        (approval.State, approval.Actionable) = (state, false);
        if (state == ApprovalState.Rejected) Rejected(approval.TurnId);
        Say(approval.TurnId, new ApprovalChanged(approval.RequestId, state, approval.CallId, approval.Summary, Actionable: false));
    }

    /// <summary>Notes that something was rejected in the turn. What is of no turn marks none.</summary>
    private protected void Rejected(string? turnId)
    {
        if (turnId is null || _rejected.Contains(turnId)) return;
        if (_rejected.Count >= MaxApprovals) _rejected.RemoveAt(0);
        _rejected.Add(turnId);
    }

    /// <summary>
    /// Ends a turn: what was still asked in it can no longer be answered, and what was still open is done, with nothing said of how it went.
    /// </summary>
    private protected void End(string? turnId, TurnOutcome outcome, string? reason)
    {
        foreach (var approval in Approvals.Values.Where(approval => approval.TurnId == turnId).ToList())
        {
            Settle(approval, ApprovalState.Expired);
            Approvals.Remove(approval.RequestId);
        }
        foreach (var block in _open.Where(block => block.TurnId == turnId).ToList()) Change(block.Id, BlockChange.Finish, null);
        Say(turnId, new TurnEnded(outcome, reason, turnId is not null && _rejected.Remove(turnId)));
    }
}
