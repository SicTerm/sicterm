using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Sic.Core.Sessions.Runtime;

namespace Sic.Core.Sessions.Live;

/// <summary>
/// One session's events for whoever shows it: taken one at a time from any thread, numbered without a gap, and reduced to how the session
/// stands. <see cref="Subscribe"/> gives that and what follows it as one step, so a view attached in the middle of a turn misses
/// nothing and is told nothing twice.
/// </summary>
public sealed class LiveSessionFeed : IDisposable
{
    private readonly Lock _gate = new();
    private readonly LiveReducer _reducer;
    private readonly List<LiveSubscription> _subscriptions = [];
    private long _sequence;
    private bool _closed;

    public LiveSessionFeed(SessionStamp session, int budget = LiveReducer.DefaultBudget) => (Session, _reducer) = (session, new LiveReducer(session, budget));

    public SessionStamp Session { get; }

    /// <summary>The number of the last event taken; 0 before the first.</summary>
    public long Sequence { get { lock (_gate) return _sequence; } }

    /// <summary>
    /// Takes one event, and gives it back with the feed's own number, as the subscribers get it. Null, with no number used, for one that
    /// changes nothing, that is of another run or conversation, or that comes after the feed was closed.
    /// </summary>
    public LiveEvent? Publish(LiveEvent live)
    {
        lock (_gate)
        {
            if (_closed) return null;
            // The subscribers get what the reducer keeps, held to the same limits.
            live = LiveBounds.Fit(live);
            if (!_reducer.Apply(live)) return null;
            var numbered = live with { Sequence = ++_sequence };
            _subscriptions.RemoveAll(subscription => !subscription.Offer(numbered));
            return numbered;
        }
    }

    /// <summary>
    /// Publishes what <paramref name="source"/> gives until it ends. An event numbered no higher than one before it is a repeat, and is passed
    /// over. A source that fails leaves the session unavailable, and its exception is the caller's.
    /// </summary>
    public async Task RunAsync(ILiveEventSource source, CancellationToken stop = default)
    {
        long last = 0;
        try
        {
            await foreach (var live in source.ReadAsync(stop).ConfigureAwait(false))
            {
                if (live.Sequence <= last) continue;
                last = live.Sequence;
                Publish(live);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Publish(new LiveEvent(Session, 0, null, null, new SourceUnavailable(exception.Message)));
            throw;
        }
    }

    /// <summary>How the session stands, and everything after that.</summary>
    public LiveSubscription Subscribe()
    {
        lock (_gate)
        {
            var subscription = new LiveSubscription(this, _reducer.Snapshot(), _sequence);
            if (_closed) subscription.End(); else _subscriptions.Add(subscription);
            return subscription;
        }
    }

    internal void Remove(LiveSubscription subscription)
    {
        lock (_gate) _subscriptions.Remove(subscription);
        subscription.End();
    }

    /// <summary>Ends every subscription once it has given what it holds.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            foreach (var subscription in _subscriptions) subscription.End();
            _subscriptions.Clear();
        }
    }
}

/// <summary>
/// One view's place in a <see cref="LiveSessionFeed"/>: <see cref="Snapshot"/> holds every event up to <see cref="SequenceWatermark"/>, and
/// <see cref="ReadAllAsync"/> gives every one after it, once. A view too far behind is not fed without end: its events stop with
/// <see cref="Lagged"/> set, and it subscribes again. So it is after one event larger than all that may wait, which a snapshot holds the end of.
/// </summary>
public sealed class LiveSubscription : IDisposable
{
    internal const int MaxWaiting = 4096;
    internal const long MaxWaitingBytes = LiveReducer.DefaultBudget;

    private readonly LiveSessionFeed _feed;
    private readonly Channel<LiveEvent> _events = Channel.CreateUnbounded<LiveEvent>(new UnboundedChannelOptions { SingleReader = true });
    private int _waiting;
    private long _waitingBytes;
    private volatile bool _lagged;

    internal LiveSubscription(LiveSessionFeed feed, LiveSnapshot snapshot, long watermark) => (_feed, Snapshot, SequenceWatermark) = (feed, snapshot, watermark);

    public LiveSnapshot Snapshot { get; }
    public long SequenceWatermark { get; }

    /// <summary>Whether the events ended because too many, or too much, waited to be read.</summary>
    public bool Lagged => _lagged;

    /// <summary>The events after <see cref="SequenceWatermark"/>, in order, until the feed closes or this is disposed. For one reader.</summary>
    public async IAsyncEnumerable<LiveEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken stop = default)
    {
        await foreach (var live in _events.Reader.ReadAllAsync(stop).ConfigureAwait(false))
        {
            Interlocked.Decrement(ref _waiting);
            Interlocked.Add(ref _waitingBytes, -LiveBounds.Size(live));
            yield return live;
        }
    }

    /// <summary>Under the feed's lock. False once the view is too far behind.</summary>
    internal bool Offer(LiveEvent live)
    {
        var size = LiveBounds.Size(live);
        if (Volatile.Read(ref _waiting) >= MaxWaiting || Interlocked.Read(ref _waitingBytes) + size > MaxWaitingBytes)
        {
            _lagged = true;
            End();
            return false;
        }
        Interlocked.Increment(ref _waiting);
        Interlocked.Add(ref _waitingBytes, size);
        return _events.Writer.TryWrite(live);
    }

    internal void End() => _events.Writer.TryComplete();

    public void Dispose() => _feed.Remove(this);
}
