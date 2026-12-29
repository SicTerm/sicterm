using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>
/// A <c>wait</c> on several sub-agents at once: the first turn of any of them that ended with an answer no wait has given, as ls's
/// <c>pending_turns</c> lists them (<see cref="ChildTurns.PendingTurns"/>). It counts nothing as given; whoever tells the answer does.
/// </summary>
public static class WaitAny
{
    /// <summary>
    /// Whether a wait's parameters name no one turn but any of several sub-agents, and which <paramref name="panes"/>, each once; none named is every
    /// one of the lead's. A pane or a turn by itself is a wait on one, refused as such for what it leaves out.
    /// </summary>
    /// <exception cref="TeamRefusal">panes is no list of names, or stands beside a pane or a turn.</exception>
    public static bool Asked(JsonObject parameters, out IReadOnlyList<string> panes)
    {
        panes = [];
        if (parameters["panes"] is { } given)
        {
            if (given is not JsonArray list || list.Any(item => item?.GetValueKind() != JsonValueKind.String)) throw new TeamRefusal(TeamRefusal.BadRequest, "panes is a list of panes, as spawn or ls gave them.");
            panes = [.. list.Select(item => item!.GetValue<string>()).Distinct(StringComparer.Ordinal)];
        }
        var one = parameters["pane"] is not null || parameters["turn"] is not null;
        if (one && panes.Count > 0) throw new TeamRefusal(TeamRefusal.BadRequest, "wait takes a pane and its turn, or panes, not both.");
        return !one;
    }

    /// <summary>Whether a wait on a turn of <paramref name="status"/> is over for good: not at work, waiting on the user or held while the user has the sub-agent.</summary>
    public static bool Ended(string status) => status is not (WaitAnswer.StillWorking or WaitAnswer.Blocked or WaitAnswer.TakenOver);

    /// <summary>The turn that ended first among <paramref name="children"/>, of those no wait has given or is giving (<see cref="ChildTurns.Reserve"/>); null when none has.</summary>
    public static (ChildTurns Child, string Turn)? First(IEnumerable<ChildTurns> children) => Over(children).Select(ready => ((ChildTurns, string)?)ready).FirstOrDefault();

    /// <summary>All such turns, the one that ended first before the others.</summary>
    internal static IEnumerable<(ChildTurns Child, string Turn)> Over(IEnumerable<ChildTurns> children) =>
        children.SelectMany(child => child.PendingTurns.Where(pending => Ended(pending.Status) && !child.Reserved(pending.Turn.Id)).Select(pending => (Child: child, pending.Turn)))
            .OrderBy(ready => ready.Turn.EndedAt ?? DateTimeOffset.MinValue).Select(ready => (ready.Child, ready.Turn.Id));

    /// <summary>The refusal of a wait on several that no answer can come of.</summary>
    public static TeamRefusal Nothing() => new(TeamRefusal.UnknownTurn, "There is no open turn and no uncollected result to wait for.");

    /// <summary>The same while another wait's answer has the last result: should that answer never arrive, the result is there again (<see cref="WaitReceipts.Hold"/>).</summary>
    public static TeamRefusal Given() => new(TeamRefusal.Busy, "No turn is open, and the last result is in the answer of another wait. Call wait again if that answer does not arrive.");
}

/// <summary>
/// One <see cref="WaitAny"/> in flight, for <paramref name="lead"/>: the sub-agents it is on, which may come and go meanwhile. Each of their turns the lead
/// has not heard the end of is held from a wake for as long as it lasts, one that begins during it too, so that none is typed for a result it may answer
/// with. The result it finds is reserved for it until it looks again or is over, so that no other wait gives the same one; a receipt then keeps it
/// (<see cref="WaitReceipts.Give"/>). Thread-safe.
/// </summary>
public sealed class AnyWait(WakeWaits waits, string lead) : IDisposable
{
    private sealed class Member(string id, long launch, ChildTurns turns)
    {
        public string Id { get; } = id;
        public long Launch { get; } = launch;
        public ChildTurns Turns { get; } = turns;
        public Dictionary<string, IDisposable> Holds { get; } = new(StringComparer.Ordinal);
        public Action? Changed;
    }

    private readonly object _gate = new();
    private readonly List<Member> _members = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TeamRefusal? _ended;
    private bool _over;
    /// <summary>The result it found last.</summary>
    private IDisposable? _found;

    /// <summary>The sub-agents it is on now.</summary>
    public IReadOnlyList<ChildTurns> Children { get { lock (_gate) return [.. _members.Select(member => member.Turns)]; } }

    /// <summary>Waits on this sub-agent as well, from now on; its deadline stays. Nothing changes when it does already, or is over.</summary>
    public void Add(string id, long launch, ChildTurns turns)
    {
        var member = new Member(id, launch, turns);
        member.Changed = () => Look(member);
        lock (_gate)
        {
            if (_over || _members.Exists(known => known.Turns == turns)) return;
            _members.Add(member);
            turns.Changed += member.Changed;
            turns.Freed += member.Changed;
        }
        Look(member);
    }

    /// <summary>Waits on this one no longer, and holds nothing of it.</summary>
    public void Remove(ChildTurns turns)
    {
        lock (_gate)
            if (_members.Find(member => member.Turns == turns) is { } member) Leave(member);
    }

    /// <summary>Ends the wait with <paramref name="why"/>, whatever is ready. The result it found last is free at once.</summary>
    public void End(TeamRefusal why)
    {
        lock (_gate) { _ended ??= why; _changed.TrySetResult(); }
        Let();
    }

    /// <exception cref="TeamRefusal">It was ended (<see cref="End"/>).</exception>
    public void ThrowIfEnded() { lock (_gate) if (_ended is { } why) throw why; }

    /// <summary>
    /// <see cref="WaitAny.First"/> with its sub-agent, at once or as soon as there is one; null after <paramref name="timeout"/>. A prompt for the user, a
    /// takeover or a change without a result in any of them does not end it, but for a prompt the lead is to be told of (<see cref="ChildTurns.Attention"/>):
    /// with no result ready, that turn is given, still open.
    /// </summary>
    /// <exception cref="TeamRefusal">It was ended (<see cref="End"/>).</exception>
    public async Task<(string Id, ChildTurns Child, string Turn)?> NextAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Let();
        var deadline = Task.Delay(timeout, cancellationToken);
        for (var late = false; ;)
        {
            Task changed;
            lock (_gate)
            {
                ThrowIfEnded();
                // Renewed before the look, so a change after it is not missed.
                if (_changed.Task.IsCompleted) _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                changed = _changed.Task;
                // Another wait may have been quicker: then the next one.
                foreach (var ready in WaitAny.Over(_members.Select(member => member.Turns)))
                    if ((_found = ready.Child.Reserve(ready.Turn, alone: true)) is not null) return (_members.Find(member => member.Turns == ready.Child)!.Id, ready.Child, ready.Turn);
                foreach (var member in _members)
                    if (member.Turns.Attention is { } attention && (_found = member.Turns.ReserveAttention(attention.Turn)) is not null) return (member.Id, member.Turns, attention.Turn);
            }
            if (late) return null;
            late = await Task.WhenAny(changed, deadline).ConfigureAwait(false) == deadline;
            if (late) cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>The prompt <see cref="NextAsync"/> gave last, which is kept for the answer to it; null when it gave a result, or nothing.</summary>
    public AttentionHold? Kept => Volatile.Read(ref _found) as AttentionHold;

    /// <summary>Lets go of the result it found last. Outside the lock: the other waits are told.</summary>
    private void Let() => Interlocked.Exchange(ref _found, null)?.Dispose();

    private void Look(Member member)
    {
        lock (_gate)
        {
            if (_over || !_members.Contains(member)) return;
            foreach (var (turn, _) in member.Turns.PendingTurns)
                if (!member.Holds.ContainsKey(turn.Id)) member.Holds[turn.Id] = waits.Hold(new WakeKey(member.Id, member.Launch, turn.Id), lead);
            _changed.TrySetResult();
        }
    }

    private void Leave(Member member)
    {
        _members.Remove(member);
        member.Turns.Changed -= member.Changed;
        member.Turns.Freed -= member.Changed;
        foreach (var hold in member.Holds.Values) hold.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _over = true;
            foreach (var member in _members.ToArray()) Leave(member);
        }
        Let();
    }
}
