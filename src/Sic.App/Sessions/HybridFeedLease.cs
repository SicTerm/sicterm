using Sic.Core.Sessions.Live;

namespace Sic.App;

/// <summary>How far a reading of a conversation has come.</summary>
internal enum FeedPhase
{
    /// <summary>The record is being looked for, for the first time.</summary>
    Opening,
    /// <summary>It was not there, and is looked for again.</summary>
    Waiting,
    Reading,
    /// <summary>The agent has exited, and all it wrote was read.</summary>
    Finished,
    /// <summary>The view was covered or hidden, or shows another conversation: nothing is read any more.</summary>
    Released
}

/// <summary>
/// One reading of a pane's conversation, from the moment its app view is seen until it is not. It alone holds the reader: nothing is looked for or polled before
/// <see cref="Start"/>, nor after <see cref="Dispose"/>. It is never used again: a view seen once more has another, with the next <see cref="Generation"/>.
/// Knows nothing of the window, so that the tests can run it.
/// </summary>
internal sealed class HybridFeedLease : IDisposable
{
    /// <summary>The waits between one look for the record and the next; the last is that of every further one.</summary>
    internal static readonly IReadOnlyList<TimeSpan> Waits = [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];
    /// <summary>After how many looks that found nothing a record that should be there is told as missing.</summary>
    internal const int MissesTold = 4;
    /// <summary>How often a reader that fails after the agent has exited is made anew.</summary>
    private const int LastTries = 3;

    private readonly Func<HybridLiveTarget, HybridLiveSource?> _open;
    private readonly Func<HybridFeedLease, bool> _current;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private volatile HybridLiveSource? _source;
    private volatile FeedPhase _phase = FeedPhase.Opening;
    private volatile int _misses;
    private volatile bool _startsLate, _disposed;
    private int _started;

    /// <param name="generation">Which activation of the pane's view this is.</param>
    /// <param name="open">Finds the conversation's source, off the window's thread; null while there is none.</param>
    /// <param name="current">Whether the pane still is where this was made for, asked on the window's thread before anything read is shown.</param>
    internal HybridFeedLease(HybridLiveTarget target, long generation, Func<HybridLiveTarget, HybridLiveSource?> open, Func<HybridFeedLease, bool> current, TimeProvider? time = null)
    {
        (Target, Generation, _open, _current, _time) = (target, generation, open, current, time ?? TimeProvider.System);
        Feed = new LiveSessionFeed(target.Stamp);
    }

    internal HybridLiveTarget Target { get; }
    internal long Generation { get; }
    internal LiveSessionFeed Feed { get; }
    internal FeedPhase Phase => _phase;
    /// <summary>How many looks in a row have found no record.</summary>
    internal int Misses => _misses;
    /// <summary>The conversation began before what is read of it, as the source has it now, or had it last.</summary>
    internal bool StartsLate => _source is { } source ? source.StartsLate : _startsLate;
    /// <summary>Ends once nothing is read any more, and never fails.</summary>
    internal Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>The phase, or the count of misses, is another. On any thread.</summary>
    internal event Action? Changed;

    /// <summary>Whether what is read may be shown: the reading goes on or has ended by itself, and the pane is in the same run, conversation and history folder as when it began.</summary>
    internal bool IsCurrent => !_disposed && _current(this);

    /// <summary>Begins to read, once.</summary>
    internal void Start()
    {
        if (_disposed || Interlocked.Exchange(ref _started, 1) != 0) return;
        Completion = Task.Run(RunAsync);
    }

    /// <summary>The agent has exited: what it wrote is read to its end, and then nothing more is looked at. A record not found by then is looked for once more.</summary>
    internal void Finish()
    {
        _finish.TrySetResult();
        lock (_gate) _source?.Finish();
    }

    private async Task RunAsync()
    {
        var stop = _stop.Token;
        var (failures, again) = (0, false);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                // Asked before the look, so that a record written as the agent exited is found.
                var last = _finish.Task.IsCompleted;
                var found = Found();
                if (found is null)
                {
                    _misses++;
                    if (last) break;
                    Enter(FeedPhase.Waiting);
                    await WaitAsync(_misses, stop).ConfigureAwait(false);
                    continue;
                }
                bool ended;
                await using (found.ConfigureAwait(false))
                {
                    if (!Hold(found)) break;
                    _misses = 0;
                    // A reader made anew begins at the beginning, and so does what is shown.
                    if (again) Publish(new SourceReset("The conversation is read again."));
                    Enter(FeedPhase.Reading);
                    ended = await ReadAsync(found, stop).ConfigureAwait(false);
                    _startsLate = found.StartsLate;
                    lock (_gate) _source = null;
                }
                failures++;
                if (ended || _finish.Task.IsCompleted && failures >= LastTries) break;
                again = true;
                await WaitAsync(failures, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            // What was read stands, and whoever shows it is told that no more comes.
            Feed.Dispose();
            Enter(_disposed ? FeedPhase.Released : FeedPhase.Finished);
        }
    }

    private HybridLiveSource? Found()
    {
        try { return _open(Target); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Publish(new SourceUnavailable("The conversation cannot be read: " + exception.Message));
            return null;
        }
    }

    /// <summary>Keeps the source to be told of the agent's exit; false when nothing is to be read any more.</summary>
    private bool Hold(HybridLiveSource source)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            _source = source;
            if (_finish.Task.IsCompleted) source.Finish();
            return true;
        }
    }

    /// <summary>Whether the source came to its own end; false when it failed, which the feed has told.</summary>
    private async Task<bool> ReadAsync(HybridLiveSource source, CancellationToken stop)
    {
        try
        {
            await Feed.RunAsync(source.Events, stop).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException)) { return false; }
    }

    private void Publish(LivePayload payload) => Feed.Publish(new LiveEvent(Target.Stamp, 0, null, null, payload));

    /// <summary>Waits as long as is due after so many looks, or until the agent exits.</summary>
    private async Task WaitAsync(int looks, CancellationToken stop)
    {
        var wait = Task.Delay(Waits[Math.Min(looks, Waits.Count) - 1], _time, stop);
        // With the exit told already, the wait is all there is to wait for.
        await (_finish.Task.IsCompleted ? wait : await Task.WhenAny(wait, _finish.Task).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private void Enter(FeedPhase phase)
    {
        _phase = phase;
        Changed?.Invoke();
    }

    /// <summary>Nothing is read or given from now on, whatever is under way. Waits for nothing.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        // Its callbacks go on with the reading's own work, which is none of the window's thread.
        _ = _stop.CancelAsync();
        Feed.Dispose();
        if (Volatile.Read(ref _started) == 0) _phase = FeedPhase.Released;
    }
}
