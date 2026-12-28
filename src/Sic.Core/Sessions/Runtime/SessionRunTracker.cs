namespace Sic.Core.Sessions.Runtime;

/// <summary>
/// Which run a pane is in, and which conversation, so that whatever was asked of one is never taken for the next (<see cref="RunKey"/>,
/// <see cref="SessionStamp"/>). A run begins with each start that is attempted, one that comes to nothing among them. How the pane is shown is nothing
/// it knows of: a view that changes leaves the run as it is. Safe from any thread, and what it says is always of one moment.
/// </summary>
public sealed class SessionRunTracker
{
    /// <param name="Given">The last generation given to a run, one that was abandoned among them, so that none is given twice.</param>
    /// <param name="Before">While the run is a start's that is still being prepared (<see cref="ReserveRun"/>), the last one that was begun; null otherwise.</param>
    private sealed record Place(SessionStamp Stamp, string? Conversation, long Given = 0, RunKey? Before = null);

    private Place _now;

    /// <param name="liveId">The open pane's own id, for as long as it is open.</param>
    /// <param name="conversation">The conversation it is linked to as it is made; null for none.</param>
    public SessionRunTracker(string liveId, string? conversation = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(liveId);
        LiveId = liveId;
        _now = new(new(new(liveId, 0), 0), conversation);
    }

    public string LiveId { get; }

    /// <summary>The run there is, or was last; generation 0 before the first start.</summary>
    public RunKey CurrentRunKey => CurrentStamp.Run;

    /// <summary>That run, and the conversation it is in.</summary>
    public SessionStamp CurrentStamp => Volatile.Read(ref _now).Stamp;

    /// <summary>Whether <paramref name="run"/> is still the pane's: nothing was started in it since.</summary>
    public bool IsCurrent(RunKey run) => CurrentRunKey == run;

    /// <summary>Whether the pane is in the same run and the same conversation still.</summary>
    public bool IsCurrent(SessionStamp stamp) => CurrentStamp == stamp;

    /// <summary>
    /// A start is being prepared, and this is the run it will be: whatever is made for it ahead of its process is made under this key, and is told from what
    /// the run before still says. It goes to <see cref="BeginRun"/> with the start, or to <see cref="AbandonRun"/> when that never comes.
    /// </summary>
    public RunKey ReserveRun() => Next(reserved: true, null);

    /// <summary>
    /// The start that <paramref name="reserved"/> was prepared for is refused before it begins: the pane is in the run it was in before, since nothing was
    /// started, and no later run is given this key. Nothing changes for a run that has begun, or that another start came after.
    /// </summary>
    /// <returns>Whether it was reserved still.</returns>
    public bool AbandonRun(RunKey reserved)
    {
        var (was, now) = Change(place => place.Before is { } before && place.Stamp.Run == reserved ? place with { Stamp = place.Stamp with { Run = before }, Before = null } : place);
        return !ReferenceEquals(was, now);
    }

    /// <summary>A start is attempted: what was asked of the run before is of that one alone. Called before anything of the start is waited for.</summary>
    /// <param name="reserved">The run the start was prepared as; another is begun when it was begun already, or another start came after it.</param>
    public RunKey BeginRun(RunKey? reserved = null) => Next(reserved: false, reserved);

    private RunKey Next(bool reserved, RunKey? prepared) => Change(place => place.Before is not null && place.Stamp.Run == prepared ? place with { Before = null }
        : place with { Stamp = place.Stamp with { Run = new(LiveId, place.Given + 1) }, Given = place.Given + 1, Before = reserved ? place.Before ?? place.Stamp.Run : null }).Now.Stamp.Run;

    /// <summary>
    /// The pane's conversation is <paramref name="session"/>, or not known. The revision goes up when that is another than before, the first one found and
    /// one let go of among them, and never goes back, in a later run either.
    /// </summary>
    /// <returns>Whether it is another.</returns>
    public bool InConversation(string? session)
    {
        var (was, now) = Change(place => string.Equals(place.Conversation, session, StringComparison.OrdinalIgnoreCase) ? place
            : place with { Stamp = place.Stamp with { IdentityRevision = place.Stamp.IdentityRevision + 1 }, Conversation = session });
        return !ReferenceEquals(was, now);
    }

    private (Place Was, Place Now) Change(Func<Place, Place> change)
    {
        while (true)
        {
            var was = Volatile.Read(ref _now);
            var now = change(was);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _now, now, was), was)) return (was, now);
        }
    }
}
