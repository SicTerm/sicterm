namespace Sic.Core.Bridges;

/// <summary>
/// One host's bridge, shared by everything of this SicTerm's on it: made when it is first asked for, however many ask at once, held while
/// anyone has a lease, and closed ten seconds after the last one goes. Each physical connection is a generation of its own
/// (<see cref="BridgeProtocol.NewGeneration"/>); the end of one that has been replaced is nobody's news. A bridge that is lost is not made
/// again by itself, since that could start a distribution the user has stopped: the next <see cref="AcquireAsync"/> or
/// <see cref="ReconnectAsync"/>, each an act of the user's, does it.
/// </summary>
/// <param name="connect">Makes the connection for the generation it is given; it closes what it started before it fails or is cancelled.</param>
public sealed class BridgeLink(Func<string, CancellationToken, Task<BridgeMux>> connect, TimeProvider? time = null) : IAsyncDisposable
{
    public static readonly TimeSpan IdleGrace = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Drain = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly CancellationTokenSource _life = new();
    private BridgeMux? _current;
    private Task<BridgeMux>? _starting;
    private ITimer? _idle;
    private int _leases;
    private bool _disposed;
    private Task? _disposal;

    /// <summary>The connection in use; null while there is none.</summary>
    public BridgeMux? Current { get { lock (_lock) return _current; } }

    public int Leases { get { lock (_lock) return _leases; } }

    /// <summary>The connection in use ended without being asked to. Raised once for each, and never for one already replaced or let go.</summary>
    public event Action<BridgeMux, BridgeEnd>? Lost;

    /// <summary>The connection in use is let go, nobody having had a lease for <see cref="IdleGrace"/> or the link being closed: it says goodbye and ends.</summary>
    public event Action<BridgeMux>? Resting;

    /// <summary>A hold on the bridge; <see cref="Bridge"/> is the connection when it was taken. Disposing it twice lets go once.</summary>
    public sealed class Lease : IDisposable
    {
        private BridgeLink? _link;
        internal Lease(BridgeLink link, BridgeMux bridge) => (_link, Bridge) = (link, bridge);
        public BridgeMux Bridge { get; }
        public void Dispose() => Interlocked.Exchange(ref _link, null)?.Release();
    }

    /// <summary>Takes a lease, making the connection when there is none. A caller that gives up leaves the start to the others.</summary>
    public async Task<Lease> AcquireAsync(CancellationToken cancellationToken = default)
    {
        Task<BridgeMux> bridge;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _leases++;
            _idle?.Dispose();
            _idle = null;
            bridge = Ensure();
        }
        try { return new Lease(this, await bridge.WaitAsync(cancellationToken).ConfigureAwait(false)); }
        catch { Release(); throw; }
    }

    /// <summary>Takes a lease on the connection in use; null when there is none, which this never makes.</summary>
    public Lease? TryAcquire()
    {
        lock (_lock)
        {
            if (_disposed || _current is not { Completion.IsCompleted: false } current) return null;
            _leases++;
            _idle?.Dispose();
            _idle = null;
            return new Lease(this, current);
        }
    }

    /// <summary>Makes the connection again for the leases there are; the one in use when it still is.</summary>
    public Task<BridgeMux> ReconnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Ensure().WaitAsync(cancellationToken);
        }
    }

    private Task<BridgeMux> Ensure() => _current is { Completion.IsCompleted: false } current ? Task.FromResult(current) : _starting ??= Task.Run(StartAsync);

    private async Task<BridgeMux> StartAsync()
    {
        BridgeMux? made = null;
        try
        {
            made = await connect(BridgeProtocol.NewGeneration(), _life.Token).ConfigureAwait(false);
            lock (_lock)
            {
                if (!_disposed)
                {
                    _current = made;
                    // Everyone who asked gave up meanwhile.
                    if (_leases == 0) Rest();
                    _ = WatchAsync(made);
                    return made;
                }
            }
            await made.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(BridgeLink));
        }
        finally { lock (_lock) _starting = null; }
    }

    private async Task WatchAsync(BridgeMux bridge)
    {
        var end = await bridge.Completion.ConfigureAwait(false);
        lock (_lock)
        {
            if (_current != bridge) return;
            _current = null;
        }
        await bridge.DisposeAsync().ConfigureAwait(false);
        Lost?.Invoke(bridge, end);
    }

    private void Release()
    {
        lock (_lock)
        {
            if (--_leases == 0 && !_disposed) Rest();
        }
    }

    private void Rest()
    {
        _idle?.Dispose();
        ITimer? timer = null;
        // A timer that has fired already may still be on its way here when a lease is taken: only the one in place counts.
        _idle = timer = _time.CreateTimer(_ => { lock (_lock) { if (_leases > 0 || _idle is null || _idle != timer) return; } _ = LetGoAsync(); }, null, IdleGrace, Timeout.InfiniteTimeSpan);
    }

    private async Task LetGoAsync()
    {
        BridgeMux? bridge;
        lock (_lock)
        {
            if (_leases > 0) return;
            (bridge, _current) = (_current, null);
            _idle?.Dispose();
            _idle = null;
        }
        if (bridge is null) return;
        Resting?.Invoke(bridge);
        await bridge.ShutdownAsync(Drain).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the bridge, and a start of one that is under way: done only when that has given up and closed what it had started, however
    /// often, and by however many at once, it is asked for.
    /// </summary>
    public ValueTask DisposeAsync() { lock (_lock) { _disposed = true; return new(_disposal ??= Task.Run(DisposeOnceAsync)); } }

    private async Task DisposeOnceAsync()
    {
        BridgeMux? bridge;
        Task? starting;
        lock (_lock)
        {
            starting = _starting;
            (bridge, _current) = (_current, null);
            _idle?.Dispose();
            _idle = null;
        }
        await _life.CancelAsync().ConfigureAwait(false);
        // Whoever asked for it hears how it ended; here it only has to have.
        if (starting is not null) await starting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (bridge is null) return;
        Resting?.Invoke(bridge);
        await bridge.ShutdownAsync(Drain).ConfigureAwait(false);
    }
}
