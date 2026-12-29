using Sic.Core.Sessions.Live;

namespace Sic.App;

/// <summary>
/// Brings what one reading of a conversation gives (<see cref="HybridFeedLease"/>) to the rows an app view shows. It reads off the window's thread and changes the rows on
/// it: first a snapshot, once what the reading begins with has come, and then the events after it, together as they come close on one another. No more than one change
/// waits for the window's thread at a time, so a slow window is given larger ones and not more of them; one too far behind is given a snapshot anew. Nothing is changed
/// once the pane is elsewhere (<see cref="HybridFeedLease.IsCurrent"/>), or after <see cref="Dispose"/>. Knows nothing of the window, so that the tests can run it.
/// </summary>
internal sealed class AppFeedBinding : IDisposable
{
    /// <summary>For how long events are gathered before they are shown.</summary>
    internal static readonly TimeSpan Gather = TimeSpan.FromMilliseconds(60);
    /// <summary>What a reading begins with has come once nothing has for two of these.</summary>
    internal static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(40);
    /// <summary>It is shown after so many of them, though more keeps coming.</summary>
    private const int MostQuiet = 50;
    /// <summary>The most events shown at once.</summary>
    private const int MostTogether = 1024;

    private readonly HybridFeedLease _lease;
    private readonly AppTranscriptModel _model;
    private readonly Func<Action, bool> _post;
    private readonly Action _changed;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _telling;

    /// <param name="post">Has an action run on the window's thread, after those before it; false when there is none any more.</param>
    /// <param name="changed">Called on that thread after each change, of the rows or of how far the reading is.</param>
    internal AppFeedBinding(HybridFeedLease lease, AppTranscriptModel model, Func<Action, bool> post, Action changed, TimeProvider? time = null)
    {
        (_lease, _model, _post, _changed, _time) = (lease, model, post, changed, time ?? TimeProvider.System);
        _lease.Changed += OnPhase;
        OnPhase();
        Completion = Task.Run(RunAsync);
    }

    internal HybridFeedLease Lease => _lease;
    /// <summary>What the reading begins with is shown.</summary>
    internal bool Settled { get; private set; }
    /// <summary>The reading has ended, and all it gave is shown: the last of it may wait for the window's thread long after <see cref="FeedPhase.Finished"/>.</summary>
    internal bool Drained { get; private set; }
    /// <summary>The pane was elsewhere when something was to be shown: the reading shows nothing more, though the pane may be back.</summary>
    internal bool Voided { get; private set; }
    /// <summary>How many times the rows were changed, for verification.</summary>
    internal int Flushes { get; private set; }
    /// <summary>Ends once nothing more is shown, and never fails.</summary>
    internal Task Completion { get; }

    private void OnPhase()
    {
        if (_lease.Phase is not (FeedPhase.Opening or FeedPhase.Waiting)) _begun.TrySetResult();
        // Several that come together are told once.
        if (Interlocked.Exchange(ref _telling, 1) != 0) return;
        if (!_post(() => { Volatile.Write(ref _telling, 0); if (!_stop.IsCancellationRequested) _changed(); })) Volatile.Write(ref _telling, 0);
    }

    private async Task RunAsync()
    {
        var stop = _stop.Token;
        try
        {
            await _begun.Task.WaitAsync(stop).ConfigureAwait(false);
            await SettleAsync(stop).ConfigureAwait(false);
            while (true)
            {
                using var subscription = _lease.Feed.Subscribe();
                var snapshot = subscription.Snapshot;
                if (!await ShowAsync(() => { _model.Apply(snapshot); Settled = true; }, stop).ConfigureAwait(false)) return;
                if (!await FollowAsync(subscription, stop).ConfigureAwait(false)) return;
                if (subscription.Lagged) continue;
                await ShowAsync(() => Drained = true, stop).ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Failure = exception; }
    }

    /// <summary>What ended the showing before its time; null for nothing.</summary>
    internal Exception? Failure { get; private set; }

    /// <summary>
    /// Waits until what the reading begins with has come, which is thousands of events of a long conversation: shown as one change, they are drawn once, and rows that are
    /// there from an earlier reading stay where they are.
    /// </summary>
    private async Task SettleAsync(CancellationToken stop)
    {
        var (last, quiet) = (-1L, 0);
        for (var look = 0; look < MostQuiet && quiet < 2 && _lease.Phase == FeedPhase.Reading; look++)
        {
            await Task.Delay(Quiet, _time, stop).ConfigureAwait(false);
            var now = _lease.Feed.Sequence;
            (last, quiet) = (now, now == last ? quiet + 1 : 0);
        }
    }

    /// <summary>Shows the events of <paramref name="subscription"/> until they end; false when nothing more is to be shown.</summary>
    private async Task<bool> FollowAsync(LiveSubscription subscription, CancellationToken stop)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var events = subscription.ReadAllAsync(ending.Token).GetAsyncEnumerator(ending.Token);
        var next = events.MoveNextAsync().AsTask();
        try
        {
            while (await next.ConfigureAwait(false))
            {
                var together = new List<LiveEvent> { events.Current };
                next = events.MoveNextAsync().AsTask();
                var gathered = Task.Delay(Gather, _time, ending.Token);
                while (together.Count < MostTogether && (next.IsCompleted || await Task.WhenAny(next, gathered).ConfigureAwait(false) == next) && await next.ConfigureAwait(false))
                {
                    together.Add(events.Current);
                    next = events.MoveNextAsync().AsTask();
                }
                if (!await ShowAsync(() => _model.Apply(together), stop).ConfigureAwait(false)) return false;
            }
            return true;
        }
        finally
        {
            // The events cannot be let go of while the next one is waited for.
            await ending.CancelAsync().ConfigureAwait(false);
            try { await next.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            await events.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Makes a change on the window's thread and waits until it is made; false when it was not, since the pane is elsewhere or the window has gone.</summary>
    private async Task<bool> ShowAsync(Action change, CancellationToken stop)
    {
        var shown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_post(() =>
        {
            try
            {
                if (stop.IsCancellationRequested) { shown.TrySetResult(false); return; }
                if (!_lease.IsCurrent) { Voided = true; shown.TrySetResult(false); return; }
                change();
                Flushes++;
                _changed();
                shown.TrySetResult(true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { shown.TrySetException(exception); }
        })) return false;
        return await shown.Task.WaitAsync(stop).ConfigureAwait(false);
    }

    /// <summary>Shows nothing more, a change that already waits for the window's thread included. The rows stay as they are.</summary>
    public void Dispose()
    {
        _lease.Changed -= OnPhase;
        _ = _stop.CancelAsync();
    }
}
