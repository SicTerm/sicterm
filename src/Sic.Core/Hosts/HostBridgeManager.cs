using System.ComponentModel;
using Sic.Core.Bridges;
using Sic.Core.Limits;
using Sic.Core.Teams;

namespace Sic.Core.Hosts;

/// <summary>Where a host's bridge is. <see cref="Disconnected"/> and <see cref="Offline"/> are of one with panes: their shells may run still, and only the user makes the connection again.</summary>
public enum HostBridgeState
{
    /// <summary>No bridge, and nothing that needs one.</summary>
    Dormant,
    Starting,
    Ready,
    /// <summary>Let go after its last pane: it finishes what is open and ends.</summary>
    Draining,
    /// <summary>Lost, with the host still running as far as is known.</summary>
    Disconnected,
    Reconnecting,
    /// <summary>Lost, and the host has stopped.</summary>
    Offline
}

/// <summary>One physical connection to be made: to which host and user, as which instance and generation, and what the user asked for that needs it.</summary>
public sealed record HostBridgeRequest(HostTarget Host, string Instance, uint Uid, string Generation, WslAccessReason Reason);

/// <summary>A pane's hold on its host's bridge, taken before its first start and kept across restarts in the pane, until it is closed. Disposing it twice lets go once.</summary>
public sealed class HostBridgeLease : IDisposable
{
    private readonly BridgeLink.Lease _lease;

    internal HostBridgeLease(HostBridgeManager.Entry entry, BridgeLink.Lease lease) => (Entry, _lease) = (entry, lease);

    internal HostBridgeManager.Entry Entry { get; }
    public HostTarget Host => Entry.Host;
    public uint Uid => Entry.Uid;
    public void Dispose() => _lease.Dispose();
}

/// <summary>
/// The bridges to every host SicTerm has panes on, one for each host and user of this data folder. A bridge is started for the first pane
/// that needs it, shared by the rest, and let go ten seconds after the last (<see cref="BridgeLink"/>). What comes over it is served here
/// as from the host it was made to, whatever it says of itself: a pane's launch, its supervisor, and calls to SicTerm's tools. A bridge is
/// asked for its time every fifteen seconds, and ended when it has not answered three times; one that is lost is not made again until the
/// user asks, since making it could start a distribution the user has stopped.
/// </summary>
/// <param name="connect">Starts the program at the far end; it checks first that the reason may, and that what it starts is the right one.</param>
/// <param name="running">Whether a host is running, asked without starting it when its bridge is lost; null when that is not known.</param>
public sealed class HostBridgeManager(string dataDirectory, string userSid, string product, ITeamHost team, Func<HostBridgeRequest, CancellationToken, Task<IBridgeTransport>> connect,
    IWslWakePolicy? policy = null, Func<HostTarget, CancellationToken, Task<bool?>>? running = null, TimeProvider? time = null, Action<string>? log = null) : IHostStreams, IAsyncDisposable
{
    /// <summary>Between two questions to a bridge.</summary>
    public static readonly TimeSpan Beat = TimeSpan.FromSeconds(15);
    /// <summary>Questions in a row without an answer after which a bridge is given up.</summary>
    public const int MissedBeats = 3;
    /// <summary>How much later than asked a beat may come before the PC is taken to have slept.</summary>
    public static readonly TimeSpan SleepSlack = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(10), LookLimit = TimeSpan.FromSeconds(10), RunningLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan[] Delays = [.. new[] { 1, 2, 4, 8, 15 }.Select(seconds => TimeSpan.FromSeconds(seconds))];
    /// <summary>Times one start asks a host whose bridge from before has not let go yet.</summary>
    private const int BusyTries = 4;

    internal sealed class Entry(HostTarget host, uint uid, string instance)
    {
        public HostTarget Host { get; } = host;
        public uint Uid { get; } = uid;
        public string Instance { get; } = instance;
        public BridgeLink Link { get; set; } = null!;
        // Under the manager's lock.
        public HostBridgeState State;
        public string? Generation;
        /// <summary>What the user last asked for that may start the host; null while nobody who asked waits.</summary>
        public WslAccessReason? Reason;
        /// <summary>How many who asked still wait.</summary>
        public int Asking;
        public BridgeClock? Clock;
        /// <summary>One round of the clock at a time.</summary>
        public readonly SemaphoreSlim Probing = new(1, 1);
        /// <summary>Each connection's serving, done when its process is gone too.</summary>
        public readonly HashSet<Task> Serving = [];
        public bool Closed;
    }

    private readonly IWslWakePolicy _policy = policy ?? ExplicitWslWakePolicy.Instance;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<(HostTarget Host, uint Uid), Entry> _entries = [];
    /// <summary>The ends under way, each until its processes are gone.</summary>
    private readonly List<(HostTarget Host, Task Task)> _ending = [];
    private readonly CancellationTokenSource _life = new();
    private LaunchRegistry? _launches;
    private int _attempts;
    private bool _disposed;

    /// <summary>The panes' supervisors, whatever connection they are reached over.</summary>
    public SupervisorDesk Supervisors { get; } = new(time);

    /// <summary>What the status lines of the panes on other hosts have said of their agents.</summary>
    public HostReadings Readings { get; } = new(dataDirectory, time);

    /// <summary>A status line's reading was kept; raised on whatever thread took it.</summary>
    public event Action<HostTarget, HostReading>? ReadingKept;

    /// <summary>The starts under way, on every host.</summary>
    public LaunchRegistry Launches => LazyInitializer.EnsureInitialized(ref _launches, () => new LaunchRegistry(_time, Supervisors));

    /// <summary>A host's bridge changed; raised on whatever thread learned of it.</summary>
    public event Action<HostTarget, HostBridgeState>? StateChanged;

    /// <summary>This SicTerm's name on a host: the same at every start for one data folder, Windows user and host.</summary>
    public string InstanceOn(HostTarget host) => UnixSocketPaths.Instance(dataDirectory, userSid, host);

    public HostBridgeState StateOf(HostTarget host)
    {
        // A host whose user changed has a bridge of each for a while: the one that has something to say counts.
        lock (_lock) return _entries.Values.Where(entry => entry.Host == host).Select(entry => entry.State).DefaultIfEmpty(HostBridgeState.Dormant).Max();
    }

    /// <summary>How far the host's clock is from this PC's; null before its bridge has been asked.</summary>
    public BridgeClock? ClockOf(HostTarget host) { lock (_lock) return _entries.Values.FirstOrDefault(entry => entry.Host == host && entry.Clock is not null)?.Clock; }

    /// <summary>How long to wait before the next try, 1, 2, 4, 8 and then 15 seconds, a fifth more or less so that several do not try together.</summary>
    /// <param name="spread">From 0 to 1.</param>
    public static TimeSpan RetryAfter(int attempt, double spread) => TimeSpan.FromSeconds(Math.Min(15, Delays[Math.Clamp(attempt, 0, Delays.Length - 1)].TotalSeconds * (0.8 + 0.4 * Math.Clamp(spread, 0, 1))));

    /// <summary>
    /// Takes a lease on the bridge to <paramref name="host"/> for a pane, starting it when there is none and <paramref name="reason"/> may.
    /// For any other reason the bridge there is does, and no bridge is made.
    /// </summary>
    /// <exception cref="WslAsleepException">There is no bridge, and the reason may not start the host.</exception>
    public async Task<HostBridgeLease> AcquireAsync(HostTarget host, uint uid, WslAccessReason reason, CancellationToken cancellationToken = default)
    {
        if (host.IsLocal) throw new ArgumentException("This PC has no bridge.", nameof(host));
        var entry = EntryOf(host, uid);
        if (entry.Link.TryAcquire() is { } live) return new(entry, live);
        return new(entry, await AskedAsync(entry, reason, () => entry.Link.AcquireAsync(cancellationToken)).ConfigureAwait(false));
    }

    /// <summary>The connection the lease is on now, made again when it has been lost and <paramref name="reason"/> may: an act of the user's, Start terminal or Reconnect.</summary>
    public async Task<BridgeMux> EnsureAsync(HostBridgeLease lease, WslAccessReason reason, CancellationToken cancellationToken = default)
    {
        if (lease.Entry.Link.Current is { Completion.IsCompleted: false } current) return current;
        return await AskedAsync(lease.Entry, reason, () => lease.Entry.Link.ReconnectAsync(cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Makes a lost connection to a host again for the panes that hold it. Their shells are found again by their supervisors; none is started.</summary>
    public async Task ReconnectAsync(HostTarget host, CancellationToken cancellationToken = default)
    {
        Entry[] lost;
        lock (_lock) lost = [.. _entries.Values.Where(entry => entry.Host == host && entry.Link.Leases > 0)];
        foreach (var entry in lost)
        {
            if (entry.Link.Current is { Completion.IsCompleted: false }) continue;
            await AskedAsync(entry, WslAccessReason.Reconnect, () => entry.Link.ReconnectAsync(cancellationToken)).ConfigureAwait(false);
        }
    }

    /// <summary>Registers a start of <paramref name="pane"/> with the connection there is, right before its process is made. A start that used its launch up is never tried again by itself.</summary>
    public async Task<LaunchTicket> RegisterAsync(HostBridgeLease lease, string pane, LaunchDescriptor descriptor, WslAccessReason reason, CancellationToken cancellationToken = default)
    {
        var bridge = await EnsureAsync(lease, reason, cancellationToken).ConfigureAwait(false);
        var ticket = Launches.Register(new(lease.Host, lease.Entry.Instance, pane, bridge.Generation, Interlocked.Increment(ref _attempts)), lease.Uid, descriptor);
        // The connection may have ended since it was looked at, and its launches with it.
        if (bridge.Completion.IsCompleted) Launches.EndGeneration(bridge.Generation);
        return ticket;
    }

    /// <summary>What is at a path on the lease's host, as its bridge sees it; <see cref="BridgeStat.Unavailable"/> when it does not say. It uses the connection there is, and makes none.</summary>
    public async Task<string> LookAsync(HostBridgeLease lease, string path, CancellationToken cancellationToken = default)
    {
        if (!BridgeProtocol.IsStatPath(path) || lease.Entry.Link.Current is not { } bridge) return BridgeStat.Unavailable;
        using var late = new CancellationTokenSource(LookLimit, _time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(late.Token, cancellationToken);
        try
        {
            await using var stream = bridge.Open(new(BridgeKind.Stat, Path: path));
            stream.CompleteWrites();
            using var answer = new MemoryStream();
            var buffer = new byte[4096];
            while (answer.Length <= BridgeProtocol.MaxControlJson && await stream.ReadAsync(buffer, limit.Token).ConfigureAwait(false) is > 0 and var read) answer.Write(buffer, 0, read);
            return BridgeProtocol.Deserialize<BridgeStat>(answer.ToArray().AsSpan().TrimEnd((byte)'\n')).Found;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { return BridgeStat.Unavailable; }
    }

    /// <summary>
    /// How far a host's clock is from this PC's, as of now: the last look while it still stands, else a new one over the bridge there is. Null
    /// when there is no bridge or no look came of it, and then no time of the host's can be told.
    /// </summary>
    public async Task<BridgeClockSample?> ClockSampleAsync(HostTarget host, CancellationToken cancellationToken = default)
    {
        Entry[] entries;
        lock (_lock) entries = _disposed ? [] : [.. _entries.Values.Where(entry => entry.Host == host && !entry.Closed)];
        foreach (var entry in entries)
        {
            using var hold = entry.Link.TryAcquire();
            if (hold is null) continue;
            BridgeClock? clock;
            // Each connection has a clock of its own.
            lock (_lock) clock = entry.Generation == hold.Bridge.Generation ? entry.Clock : null;
            if (clock is null) continue;
            if (clock.NeedsProbe) await ProbeAsync(entry, hold.Bridge, clock, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!clock.NeedsProbe && !hold.Bridge.Completion.IsCompleted) return clock.Best;
        }
        return null;
    }

    /// <summary>
    /// Opens a stream to ask a host something, over the bridge there is, which it holds until the stream is let go. Null without one: no
    /// question makes a bridge, or starts a host.
    /// </summary>
    public HostStream? TryOpen(HostTarget host, string kind)
    {
        if (BridgeKind.Opener(kind) != BridgeSide.Windows) throw new ArgumentException("Not a kind of stream Windows opens.", nameof(kind));
        Entry[] entries;
        lock (_lock) entries = _disposed ? [] : [.. _entries.Values.Where(entry => entry.Host == host && !entry.Closed)];
        foreach (var entry in entries)
        {
            if (entry.Link.TryAcquire() is not { } hold) continue;
            try
            {
                var bridge = hold.Bridge;
                var stream = bridge.Open(new(kind));
                return new(stream, stream.CompleteWrites, () => stream.Abort(), () => !bridge.Completion.IsCompleted && entry.Link.Current == bridge, hold);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException) { hold.Dispose(); }
        }
        return null;
    }

    /// <summary>
    /// Has a pane's supervisor end its shell and everything it started, orderly or <paramref name="now"/>, and waits for word that it has.
    /// False when there is no supervisor to ask, or none came in time: the end of the pane's terminal then asks for the same.
    /// </summary>
    public async Task<bool> EndAsync(string launch, bool now, TimeSpan budget)
    {
        if (Supervisors.Find(launch) is not { } supervisor) return false;
        var began = _time.GetTimestamp();
        using var late = new CancellationTokenSource(budget, _time);
        try
        {
            if (!await supervisor.EndAsync(now, late.Token).ConfigureAwait(false)) return false;
            var left = budget - _time.GetElapsedTime(began);
            await supervisor.Exited.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, _time).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException) { return false; }
    }

    /// <summary>The pane is gone: its launch is not waited for any more, and its supervisor is not known.</summary>
    public void Forget(string launch)
    {
        Launches.Cancel(launch);
        Supervisors.Forget(launch);
    }

    /// <summary>Ends a host's bridge now, whatever holds it, and waits until its process is gone: before its helper is removed or replaced.</summary>
    public async Task CloseAsync(HostTarget host)
    {
        Task[] ending;
        lock (_lock)
        {
            var closing = _entries.Values.Where(entry => entry.Host == host).ToArray();
            foreach (var entry in closing) End(entry);
            // One that another call is ending is waited for as well.
            ending = [.. _ending.Where(end => end.Host == host).Select(end => end.Task)];
        }
        await Task.WhenAll(ending).ConfigureAwait(false);
        if (ending.Length > 0) StateChanged?.Invoke(host, StateOf(host));
    }

    /// <summary>Ends every bridge. The panes have had their ends asked for, and heard, before this.</summary>
    public async ValueTask DisposeAsync()
    {
        Task[] ending;
        lock (_lock)
        {
            _disposed = true;
            foreach (var entry in _entries.Values.ToArray()) End(entry);
            ending = [.. _ending.Select(end => end.Task)];
        }
        await Task.WhenAll(ending).ConfigureAwait(false);
        await _life.CancelAsync().ConfigureAwait(false);
    }

    // Under the lock, which its own work takes on another thread.
    private void End(Entry entry)
    {
        entry.Closed = true;
        _entries.Remove((entry.Host, entry.Uid));
        var ending = Task.Run(() => EndAsync(entry));
        _ending.Add((entry.Host, ending));
        _ = ending.ContinueWith(done => { lock (_lock) _ending.RemoveAll(end => end.Task == done); }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private async Task EndAsync(Entry entry)
    {
        // With it a start under way: its process is gone too when this returns.
        await entry.Link.DisposeAsync().ConfigureAwait(false);
        Task[] serving;
        lock (_lock) serving = [.. entry.Serving];
        await Task.WhenAll(serving).ConfigureAwait(false);
    }

    private Entry EntryOf(HostTarget host, uint uid)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue((host, uid), out var known)) return known;
            var entry = new Entry(host, uid, InstanceOn(host));
            entry.Link = new BridgeLink((generation, stop) => ConnectAsync(entry, generation, stop), _time);
            entry.Link.Lost += (bridge, end) => Lost(entry, bridge, end);
            entry.Link.Resting += bridge => Change(entry, bridge.Generation, HostBridgeState.Draining);
            return _entries[(host, uid)] = entry;
        }
    }

    /// <summary>
    /// Has the connection made for <paramref name="reason"/>, which stands for as long as anyone who asked waits, however that ends: what
    /// failed, or was given up, starts nothing later, and a retry asked for as it fails keeps its own.
    /// </summary>
    private async Task<T> AskedAsync<T>(Entry entry, WslAccessReason reason, Func<Task<T>> make)
    {
        if (!_policy.MayStart(reason)) throw new WslAsleepException(entry.Host.Name ?? entry.Host.ToString());
        lock (_lock) (entry.Reason, entry.Asking) = (reason, entry.Asking + 1);
        try { return await make().ConfigureAwait(false); }
        finally { lock (_lock) if (--entry.Asking == 0) entry.Reason = null; }
    }

    // ---- one connection ----

    private async Task<BridgeMux> ConnectAsync(Entry entry, string generation, CancellationToken stop)
    {
        WslAccessReason? asked;
        HostBridgeState before;
        lock (_lock) (asked, before) = (entry.Reason, entry.State);
        // Nobody asked for it who may.
        if (asked is not { } reason) throw new WslAsleepException(entry.Host.Name!);
        Change(entry, null, before is HostBridgeState.Disconnected or HostBridgeState.Offline ? HostBridgeState.Reconnecting : HostBridgeState.Starting);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                // Each try can start the distribution, so each needs one who asks for it still: everyone may have given up while it waited.
                lock (_lock) reason = entry.Reason ?? throw new WslAsleepException(entry.Host.Name!);
                var transport = await connect(new(entry.Host, entry.Instance, entry.Uid, generation, reason), stop).ConfigureAwait(false);
                try
                {
                    var hello = new BridgeHello(generation, entry.Instance, product, TeamProtocol.Version, BridgeProtocol.Window, BridgeProtocol.MaxStreams) { Required = BridgeProtocol.Features };
                    var bridge = await BridgeMux.ConnectAsync(transport, hello, entry.Uid, _time, stop).ConfigureAwait(false);
                    Begin(entry, bridge, transport);
                    return bridge;
                }
                catch (Exception exception)
                {
                    await QuietlyAsync(transport).ConfigureAwait(false);
                    if (transport.Diagnostics is { Length: > 0 } said) log?.Invoke($"bridge {entry.Host}: {HostText.Line(said, HostText.LogLength)}");
                    if (exception is BridgeRefusedException { Reason: BridgeReason.InstanceBusy } && attempt + 1 < BusyTries)
                    {
                        // The bridge before it is on its way out. A new process is a new connection, under a generation of its own.
                        await Task.Delay(RetryAfter(attempt, Random.Shared.NextDouble()), _time, stop).ConfigureAwait(false);
                        generation = BridgeProtocol.NewGeneration();
                        continue;
                    }
                    throw exception switch
                    {
                        BridgeRefusedException { Reason: BridgeReason.Incompatible } => new WslException("The Linux helper in " + entry.Host.Name + " does not match this SicTerm. Repair is required.", exception),
                        BridgeRefusedException refused => new WslException("The bridge to " + entry.Host.Name + " did not start: " + HostText.Line(refused.Message), exception),
                        IOException lost => new WslException("The bridge to " + entry.Host.Name + " did not start: " + HostText.Line(lost.Message), exception),
                        _ => exception
                    };
                }
            }
        }
        catch
        {
            // Panes that lost their bridge are as they were; a first start leaves nothing.
            Change(entry, null, before is HostBridgeState.Disconnected or HostBridgeState.Offline ? before : HostBridgeState.Dormant);
            throw;
        }
    }

    private static async Task QuietlyAsync(IAsyncDisposable disposed)
    {
        try { await disposed.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception) { }
    }

    private void Begin(Entry entry, BridgeMux bridge, IBridgeTransport transport)
    {
        var clock = new BridgeClock(_time);
        lock (_lock) (entry.Generation, entry.Clock) = (bridge.Generation, clock);
        Change(entry, bridge.Generation, HostBridgeState.Ready);
        var serving = ServeAsync(entry, bridge, transport, clock);
        lock (_lock) entry.Serving.Add(serving);
        _ = serving.ContinueWith(done => { lock (_lock) entry.Serving.Remove(done); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Everything of one connection, until it has ended and the process that carried it is gone. It never faults.</summary>
    private async Task ServeAsync(Entry entry, BridgeMux bridge, IBridgeTransport transport, BridgeClock clock)
    {
        // Not on the thread that made the connection, which its callers wait for.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var stop = new CancellationTokenSource();
        var work = Task.WhenAll(AcceptAsync(entry, bridge, stop.Token), BeatAsync(entry, bridge, clock, stop.Token), FollowAsync(bridge, transport, stop.Token));
        var end = await bridge.Completion.ConfigureAwait(false);
        // Before anything waits: no launch of this connection is to be redeemed over the next.
        Launches.EndGeneration(bridge.Generation);
        await stop.CancelAsync().ConfigureAwait(false);
        // Whatever became of the work, what follows is done.
        try { await work.ConfigureAwait(false); }
        catch (Exception exception) { log?.Invoke($"bridge {entry.Host} {bridge.Generation[..8]}: serving it failed: {exception.GetType().Name}: {HostText.Line(exception.Message, HostText.LogLength)}"); }
        await bridge.DisposeAsync().ConfigureAwait(false);
        await QuietlyAsync(transport).ConfigureAwait(false);
        log?.Invoke($"bridge {entry.Host} {bridge.Generation[..8]} ended: {end.Reason}{(transport.Diagnostics is { Length: > 0 } said ? "; " + HostText.Line(said, HostText.LogLength) : "")}");
        lock (_lock) if (entry.Link.Leases > 0 && !entry.Closed) return;
        // Let go, not lost.
        Change(entry, bridge.Generation, HostBridgeState.Dormant, only: [HostBridgeState.Ready, HostBridgeState.Draining]);
    }

    private async Task AcceptAsync(Entry entry, BridgeMux bridge, CancellationToken stop)
    {
        var open = new List<Task>();
        try
        {
            await foreach (var stream in bridge.AcceptAllAsync(stop).ConfigureAwait(false))
            {
                open.RemoveAll(task => task.IsCompleted);
                open.Add(ServeStreamAsync(entry, bridge, stream, stop));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException) { }
        await Task.WhenAll(open).ConfigureAwait(false);
    }

    /// <summary>One stream, to its end. Whatever goes wrong with it ends it alone: this never faults.</summary>
    private async Task ServeStreamAsync(Entry entry, BridgeMux bridge, BridgeStream stream, CancellationToken stop)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            await using (stream.ConfigureAwait(false))
            try
            {
                // The bridge says who the kernel found at the other end: the user it runs as, or nobody SicTerm answers.
                if (stream.Opened.Uid != entry.Uid) { stream.Abort(BridgeReason.Unsupported, "Another user's."); return; }
                switch (stream.Opened.Kind)
                {
                    case BridgeKind.Team: await TeamServer.ServeAsync(stream, team, stop, entry.Host).ConfigureAwait(false); break;
                    case BridgeKind.Redeem:
                        if (await Launches.ServeAsync(stream, entry.Host, bridge.Generation, entry.Uid, stop).ConfigureAwait(false) is not LaunchRefusal.None and var refusal)
                            log?.Invoke($"bridge {entry.Host}: a launch was refused ({refusal})");
                        break;
                    case BridgeKind.Supervisor: await Supervisors.ServeAsync(stream, entry.Host, entry.Instance, entry.Uid, stop).ConfigureAwait(false); break;
                    case BridgeKind.Catalog: await HostCatalog.ServeAsync(stream, entry.Host, dataDirectory, stop).ConfigureAwait(false); break;
                    case BridgeKind.StatusLine:
                        if (await Readings.ServeAsync(stream, stream.Opened, entry.Host, pane => Supervisors.FindPane(entry.Host, entry.Instance, pane)?.Shell, stop).ConfigureAwait(false) is { } kept) ReadingKept?.Invoke(entry.Host, kept);
                        break;
                    default: stream.Abort(BridgeReason.Unsupported, "Not a kind of stream this SicTerm serves."); break;
                }
            }
            catch (Exception exception) when (exception is not (IOException or OperationCanceledException))
            {
                // One cut short with its connection is no failure.
                if (!stop.IsCancellationRequested) log?.Invoke($"bridge {entry.Host}: a {stream.Opened.Kind} stream failed: {exception.GetType().Name}: {HostText.Line(exception.Message, HostText.LogLength)}");
                stream.Abort(BridgeReason.Closed, "SicTerm could not serve it.");
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
    }

    /// <summary>The process that carries the connection went without its streams ending, which would leave the connection waiting on nobody.</summary>
    private async Task FollowAsync(BridgeMux bridge, IBridgeTransport transport, CancellationToken stop)
    {
        try
        {
            await transport.Completion.WaitAsync(stop).ConfigureAwait(false);
            // What it wrote last is still on its way.
            await Task.Delay(BridgeLink.Drain, _time, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { }
        await bridge.DisposeAsync().ConfigureAwait(false);
    }

    private async Task BeatAsync(Entry entry, BridgeMux bridge, BridgeClock clock, CancellationToken stop)
    {
        var missed = 0;
        Task probe = Task.CompletedTask;
        try
        {
            while (true)
            {
                if (clock.NeedsProbe && probe.IsCompleted) probe = ProbeAsync(entry, bridge, clock, stop);
                var (began, wall) = (_time.GetTimestamp(), _time.GetUtcNow());
                var ping = Answered(bridge.PingAsync(stop));
                await Task.Delay(Beat, _time, stop).ConfigureAwait(false);
                var (counted, passed) = (_time.GetElapsedTime(began), _time.GetUtcNow() - wall);
                if ((counted > passed ? counted : passed) > Beat + SleepSlack)
                {
                    // The PC slept, or its clock was set: the silence is this end's own. The next beats judge the bridge, and its clock is asked for again.
                    clock.Resumed();
                    missed = 0;
                    continue;
                }
                if (ping.IsCompleted && await ping.ConfigureAwait(false)) { missed = 0; continue; }
                if (++missed < MissedBeats) continue;
                log?.Invoke($"bridge {entry.Host} {bridge.Generation[..8]}: no answer {missed} times");
                // On its own: ending the connection waits for what this is part of.
                _ = bridge.DisposeAsync().AsTask();
                return;
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException) { }
        finally { await probe.ConfigureAwait(false); }

        static async Task<bool> Answered(Task<(long, long, long, long, TimeSpan)> ping)
        {
            try { await ping.ConfigureAwait(false); return true; }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException) { return false; }
        }
    }

    private async Task ProbeAsync(Entry entry, BridgeMux bridge, BridgeClock clock, CancellationToken stop)
    {
        using var late = new CancellationTokenSource(ProbeLimit, _time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(late.Token, stop);
        try
        {
            await entry.Probing.WaitAsync(limit.Token).ConfigureAwait(false);
            // Another asked for it while this one waited its turn: that round does.
            try { if (clock.NeedsProbe) await bridge.ProbeAsync(clock, limit.Token).ConfigureAwait(false); }
            finally { entry.Probing.Release(); }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    // ---- what became of it ----

    private void Lost(Entry entry, BridgeMux bridge, BridgeEnd end)
    {
        log?.Invoke($"bridge {entry.Host} {bridge.Generation[..8]} lost: {end.Reason}");
        var held = entry.Link.Leases > 0;
        if (Change(entry, bridge.Generation, held ? HostBridgeState.Disconnected : HostBridgeState.Dormant, only: [HostBridgeState.Ready, HostBridgeState.Draining]) && held && running is not null) _ = LookWhetherOfflineAsync(entry, bridge.Generation);
    }

    /// <summary>Whether the host itself has stopped, for what the panes say of it. The question starts nothing, and nothing is started on its answer.</summary>
    private async Task LookWhetherOfflineAsync(Entry entry, string generation)
    {
        try
        {
            using var late = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            late.CancelAfter(RunningLimit);
            if (await running!(entry.Host, late.Token).ConfigureAwait(false) == false) Change(entry, generation, HostBridgeState.Offline, only: [HostBridgeState.Disconnected]);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or TimeoutException or InvalidOperationException or ObjectDisposedException) { }
    }

    /// <summary>Moves the entry on, unless <paramref name="generation"/> is of a connection already replaced, or it is not in one of <paramref name="only"/>.</summary>
    private bool Change(Entry entry, string? generation, HostBridgeState state, HostBridgeState[]? only = null)
    {
        lock (_lock)
        {
            if (generation is not null && entry.Generation != generation || only is not null && !only.Contains(entry.State) || entry.State == state) return false;
            entry.State = state;
            if (entry.Closed) return false;
        }
        StateChanged?.Invoke(entry.Host, state);
        return true;
    }
}
