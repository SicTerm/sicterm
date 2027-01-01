using Sic.Core.Sessions.Live;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// A pane's session, apart from the terminal that shows it: made with the pane and kept for as long as it is open, through moves between tabs and
/// through restarts. It says which run the pane is in, and holds what belongs to the pane rather than to one run. What belongs to a run (its
/// terminal, presence, title and the user's line) is made anew by <see cref="SessionPane.StartAsync"/>.
/// </summary>
internal sealed class SessionController(string? conversation)
{
    private readonly SessionRunTracker _runs = new(Guid.NewGuid().ToString("N"), conversation);

    internal string LiveId => _runs.LiveId;

    /// <summary>Safe from any thread, as all that is asked of the run is.</summary>
    internal RunKey CurrentRunKey => _runs.CurrentRunKey;
    internal SessionStamp CurrentStamp => _runs.CurrentStamp;
    internal bool IsCurrentRun(RunKey run) => _runs.IsCurrent(run);
    internal bool IsCurrentStamp(SessionStamp stamp) => _runs.IsCurrent(stamp);

    /// <summary>The user's input across every run of the pane: a count taken before a restart is still behind one taken after it.</summary>
    internal InputOwnership UserInput { get; } = new();

    /// <summary>How each run of the pane ended. On the window's thread.</summary>
    internal RunExits Exits { get; } = new();

    /// <summary>A start of the pane is being prepared (<see cref="SessionRunTracker.ReserveRun"/>).</summary>
    internal RunKey ReserveRun() => _runs.ReserveRun();

    /// <summary>That start never begins (<see cref="SessionRunTracker.AbandonRun"/>). <see cref="Exits"/> knows only of runs that were begun.</summary>
    internal bool AbandonRun(RunKey reserved) => _runs.AbandonRun(reserved);

    /// <summary>
    /// The last look before a start of the pane begins. The pane can close while the start is being prepared, and a terminal made for it after that would be closed by
    /// nobody, its page never loaded: the start ends here, as a cancellation, and the run it was prepared as goes with it.
    /// </summary>
    /// <param name="open">Whether the pane is there still, with no close of it decided.</param>
    /// <param name="prepared">The run the start was prepared as; null for none.</param>
    internal void RequireOpen(bool open, RunKey? prepared)
    {
        if (open) return;
        if (prepared is { } run) AbandonRun(run);
        throw new OperationCanceledException("The pane closed before its terminal started.");
    }

    /// <summary>A start of the pane is attempted, as the run it was prepared as when it was (<see cref="SessionRunTracker.BeginRun"/>).</summary>
    internal RunKey BeginRun(RunKey? reserved)
    {
        var run = _runs.BeginRun(reserved);
        Exits.Begin(run);
        return run;
    }

    /// <summary>The pane is linked to <paramref name="session"/>, or to none (<see cref="SessionRunTracker.InConversation"/>).</summary>
    internal bool InConversation(string? session) => _runs.InConversation(session);

    private long _activation;

    /// <summary>The reading of the pane's conversation while its app view is seen; null for all the rest of the time, when nothing is read.</summary>
    internal HybridFeedLease? Feed { get; private set; }

    /// <summary>
    /// Begins to read <paramref name="target"/> for the pane's app view, in place of any reading before it. On the window's thread, as all of the reading's own is.
    /// </summary>
    /// <param name="now">What the pane would have read at the moment of asking; null for nothing. Another target than this one voids the reading.</param>
    /// <param name="open">Finds the source (<see cref="HybridLiveSourceFactory.Open"/>).</param>
    internal HybridFeedLease ActivateFeed(HybridLiveTarget target, Func<HybridLiveTarget?> now, Func<HybridLiveTarget, HybridLiveSource?>? open = null, TimeProvider? time = null)
    {
        ReleaseFeed();
        // A change of the view alone moves no stamp, so each activation has a number of its own as well.
        return Feed = new HybridFeedLease(target, ++_activation, open ?? (wanted => HybridLiveSourceFactory.Open(wanted)),
            lease => ReferenceEquals(Feed, lease) && lease.Generation == _activation && IsCurrentStamp(lease.Target.Stamp) && now() == lease.Target, time);
    }

    /// <summary>The app view is covered or out of sight, or there is nothing it may read: the reader stops at once, and nothing is looked at from then on.</summary>
    internal void ReleaseFeed()
    {
        var gone = Feed;
        Feed = null;
        gone?.Dispose();
    }
}
