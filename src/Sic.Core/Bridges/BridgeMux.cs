using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Sic.Core.Bridges;

/// <summary>How a connection ended: a word of <see cref="BridgeReason"/> and a sentence.</summary>
public sealed record BridgeEnd(string Reason, string Message);

/// <summary>
/// One physical connection of a bridge, and the streams over it. One loop reads and never waits on an application, since every stream has
/// room for all the credit it gave; one loop writes, control first but not always first, and data in turns of 64 KiB from each stream that
/// has some. When the connection ends, however it does, every stream still open on it fails once and nothing is sent again: whether a call
/// that was under way was carried out is not known here. A connection is one generation; the one after it is another <see cref="BridgeMux"/>
/// with streams of its own, so nothing of an old one can reach it.
/// </summary>
public sealed class BridgeMux : IAsyncDisposable
{
    /// <summary>Control frames sent in a row while a stream has data waiting.</summary>
    private const int ControlTurn = 16;
    private const int MaxPings = 16;

    private readonly record struct Control(BridgeFrameType Type, uint Stream, byte[] Payload, BridgeStream? Opened)
    {
        public int Size => BridgeProtocol.HeaderSize + Payload.Length;
    }

    private sealed class PingWait
    {
        public readonly TaskCompletionSource<(long T0, long T1, long T2, long T3, TimeSpan Elapsed)> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long T0, SentAt;
        public bool Sent;
    }

    private readonly Lock _lock = new();
    private readonly Stream _input, _output;
    private readonly BridgeFrameReader _reader;
    private readonly BridgeSide _side;
    private readonly TimeProvider _time;
    private readonly int _maxStreams, _sendWindow, _receiveWindow;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly Channel<BridgeStream> _accepted = Channel.CreateUnbounded<BridgeStream>();
    private readonly TaskCompletionSource<BridgeEnd> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _farGoingAway = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _reading = Task.CompletedTask, _writing = Task.CompletedTask;

    // Under the lock.
    private readonly Dictionary<uint, BridgeStream> _streams = [];
    private readonly Queue<BridgeStream> _turns = new(), _windows = new();
    private readonly Queue<Control> _control = new();
    private readonly Dictionary<uint, PingWait> _pings = [];
    /// <summary>Streams that ended before anyone accepted them: each still waits in <see cref="_accepted"/>, so each still counts.</summary>
    private int _endedUnaccepted;
    private int _controlBytes, _controlRun;
    private bool _windowTurn, _goingAway, _farGone;
    private uint _nextLocal, _nextRemote, _nextPing;
    private BridgeEnd? _end;
    private byte[]? _farewell;
    private TaskCompletionSource? _drained;
    private int _disposed;

    private BridgeMux(Stream input, Stream output, BridgeFrameReader reader, BridgeSide side, BridgeHello hello, BridgeReady ready, TimeProvider time)
    {
        (_input, _output, _reader, _side, _time) = (input, output, reader, side, time);
        (Hello, Ready) = (hello, ready);
        _maxStreams = hello.MaxStreams;
        // HELLO's window is what Windows takes in; READY names none, so Linux takes in version 1's own.
        _sendWindow = side == BridgeSide.Linux ? hello.Window : BridgeProtocol.Window;
        _receiveWindow = side == BridgeSide.Windows ? hello.Window : BridgeProtocol.Window;
        (_nextLocal, _nextRemote) = side == BridgeSide.Windows ? (1u, 2u) : (2u, 1u);
    }

    public BridgeHello Hello { get; }

    public BridgeReady Ready { get; }

    public string Generation => Hello.Generation;

    /// <summary>Done when the connection has ended, with how. It never faults.</summary>
    public Task<BridgeEnd> Completion => _completion.Task;

    /// <summary>Done when the far end has said it takes no more streams.</summary>
    public Task FarGoingAway => _farGoingAway.Task;

    /// <summary>What the limit on streams counts: those open and those that ended unaccepted, so that what waits to be accepted is bounded too.</summary>
    private int Taken => _streams.Count + _endedUnaccepted;

    /// <summary>As <see cref="Taken"/>, for a test.</summary>
    internal int Held { get { lock (_lock) return Taken; } }

    /// <summary>The streams open now.</summary>
    public int Count { get { lock (_lock) return _streams.Count; } }

    /// <summary>The pings sent, or about to be, that have no answer yet.</summary>
    internal int Unanswered { get { lock (_lock) return _pings.Count; } }

    /// <summary>What every stream's queues take in memory, whatever of it is in use.</summary>
    internal (int Incoming, int Outgoing) Retained { get { lock (_lock) return (_streams.Values.Sum(stream => stream.Incoming.Capacity), _streams.Values.Sum(stream => stream.Outgoing.Capacity)); } }

    // ---- the handshake ----

    /// <summary>
    /// Windows' end: says the version and <paramref name="hello"/>, and takes the bridge's answer when it is this SicTerm's own
    /// (<see cref="BridgeProtocol.Refusal(BridgeHello, BridgeReady, uint?)"/>), all within five seconds. The streams are the connection's
    /// from here on; they are the caller's to close when this throws.
    /// </summary>
    /// <exception cref="BridgeRefusedException">The bridge refused, is another version, or did not answer in time.</exception>
    public static async Task<BridgeMux> ConnectAsync(Stream input, Stream output, BridgeHello hello, uint? uid = null, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        BridgeProtocol.Check(hello);
        time ??= TimeProvider.System;
        return await HandshakeAsync(time, async token =>
        {
            await output.WriteAsync(BridgeProtocol.Preface.ToArray(), token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
            await BridgeProtocol.ReadPrefaceAsync(input, token).ConfigureAwait(false);
            await output.WriteAsync(BridgeProtocol.Encode(BridgeFrameType.Hello, 0, BridgeProtocol.Serialize(hello)), token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
            var reader = new BridgeFrameReader(input);
            var ready = await FirstAsync<BridgeReady>(reader, BridgeFrameType.Ready, token).ConfigureAwait(false);
            if (BridgeProtocol.Refusal(hello, ready, uid) is { } refusal) throw refusal;
            return new BridgeMux(input, output, reader, BridgeSide.Windows, hello, ready, time);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>As <see cref="ConnectAsync(Stream, Stream, BridgeHello, uint?, TimeProvider?, CancellationToken)"/>, over a transport.</summary>
    public static Task<BridgeMux> ConnectAsync(IBridgeTransport transport, BridgeHello hello, uint? uid = null, TimeProvider? time = null, CancellationToken cancellationToken = default) =>
        ConnectAsync(transport.Input, transport.Output, hello, uid, time, cancellationToken);

    /// <summary>
    /// Linux' end: echoes the version, reads HELLO, and answers with what <paramref name="prepare"/> makes ready for it. A
    /// <see cref="BridgeRefusedException"/> from there, or a HELLO this build cannot serve, goes back as the reason.
    /// </summary>
    public static async Task<BridgeMux> AcceptAsync(Stream input, Stream output, string product, Func<BridgeHello, CancellationToken, Task<BridgeReady>> prepare, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        time ??= TimeProvider.System;
        return await HandshakeAsync(time, async token =>
        {
            await BridgeProtocol.ReadPrefaceAsync(input, token).ConfigureAwait(false);
            await output.WriteAsync(BridgeProtocol.Preface.ToArray(), token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
            var reader = new BridgeFrameReader(input);
            try
            {
                var hello = await FirstAsync<BridgeHello>(reader, BridgeFrameType.Hello, token).ConfigureAwait(false);
                BridgeProtocol.Check(hello);
                if (BridgeProtocol.Refusal(hello, product) is { } refusal) throw refusal;
                var ready = await prepare(hello, token).ConfigureAwait(false);
                await output.WriteAsync(BridgeProtocol.Encode(BridgeFrameType.Ready, 0, BridgeProtocol.Serialize(ready)), token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
                return new BridgeMux(input, output, reader, BridgeSide.Linux, hello, ready, time);
            }
            catch (Exception exception) when (exception is BridgeRefusedException or BridgeProtocolException)
            {
                var reason = exception is BridgeRefusedException refused ? refused.Reason : BridgeReason.ProtocolError;
                try
                {
                    await output.WriteAsync(BridgeProtocol.Encode(BridgeFrameType.GoAway, 0, BridgeProtocol.SerializeReason(reason, exception.Message)), token).ConfigureAwait(false);
                    await output.FlushAsync(token).ConfigureAwait(false);
                }
                catch (Exception lost) when (lost is IOException or ObjectDisposedException) { }
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<BridgeMux> HandshakeAsync(TimeProvider time, Func<CancellationToken, Task<BridgeMux>> work, CancellationToken cancellationToken)
    {
        using var late = new CancellationTokenSource(BridgeProtocol.HandshakeTimeout, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(late.Token, cancellationToken);
        var working = work(limit.Token);
        BridgeMux mux;
        // A read of a process's pipe may not heed its token, so the wait for it does.
        try { mux = await working.WaitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { Forget(working); throw new BridgeRefusedException(BridgeReason.Disconnected, "The bridge did not answer within " + BridgeProtocol.HandshakeTimeout.TotalSeconds + " seconds."); }
        catch (OperationCanceledException) { Forget(working); throw; }
        catch (IOException exception) when (exception is not (BridgeRefusedException or BridgeProtocolException)) { throw new BridgeRefusedException(BridgeReason.Disconnected, "The bridge ended before it was ready."); }
        mux._reading = Task.Run(mux.ReadLoopAsync, CancellationToken.None);
        mux._writing = Task.Run(mux.WriteLoopAsync, CancellationToken.None);
        return mux;

        static void Forget(Task task) => task.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static async Task<T> FirstAsync<T>(BridgeFrameReader reader, BridgeFrameType expected, CancellationToken cancellationToken) where T : class
    {
        var frame = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ?? throw new BridgeRefusedException(BridgeReason.Disconnected, "The bridge ended before it was ready.");
        if (frame.Type == expected) return BridgeProtocol.Deserialize<T>(frame.Payload.Span);
        if (frame.Type != BridgeFrameType.GoAway) throw new BridgeProtocolException("A " + frame.Type + " frame before " + expected + ".");
        var reason = BridgeProtocol.Deserialize<BridgeReasonMessage>(frame.Payload.Span);
        throw new BridgeRefusedException(reason.Reason, reason.Message ?? "The bridge refused the connection.");
    }

    // ---- streams ----

    /// <summary>Opens a stream; what is written to it follows at once, and a refusal comes back as a reset.</summary>
    /// <exception cref="BridgeStreamException">The connection has ended or is ending, or has all the streams it may.</exception>
    public BridgeStream Open(BridgeOpen open)
    {
        if (BridgeKind.Opener(open.Kind) != _side) throw new ArgumentException("This side does not open " + open.Kind + " streams.", nameof(open));
        var payload = BridgeProtocol.Serialize(open);
        BridgeStream stream;
        lock (_lock)
        {
            if (_end is { } end) throw new BridgeStreamException(end.Reason, end.Message);
            if (_goingAway || _farGone) throw new BridgeStreamException(BridgeReason.GoingAway, "The bridge is closing.");
            if (Taken >= _maxStreams || _controlBytes + BridgeProtocol.HeaderSize + payload.Length > BridgeProtocol.MaxControlQueue)
                throw new BridgeStreamException(BridgeReason.Busy, "The bridge has as many connections as it takes.");
            stream = new BridgeStream(this, _nextLocal, open, _sendWindow, _receiveWindow, openSent: false);
            _nextLocal = checked(_nextLocal + 2);
            _streams.Add(stream.Id, stream);
            Enqueue(new(BridgeFrameType.Open, stream.Id, payload, stream));
        }
        Wake();
        return stream;
    }

    /// <summary>The next stream the far end opens, one it has reset meanwhile passed over; null when the connection has ended.</summary>
    public async Task<BridgeStream?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        while (await _accepted.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            while (_accepted.Reader.TryRead(out var stream))
                lock (_lock)
                {
                    stream.Unaccepted = false;
                    if (!stream.Removed) return stream;
                    _endedUnaccepted--;
                    // Whole when the connection ended: what it was sent can still be read.
                    if (stream.FinReceived) return stream;
                }
        return null;
    }

    /// <summary>Every stream the far end opens, until the connection ends.</summary>
    public async IAsyncEnumerable<BridgeStream> AcceptAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await AcceptAsync(cancellationToken).ConfigureAwait(false) is { } stream) yield return stream;
    }

    /// <summary>Reads what has come; false, with what to wait on, when nothing has and more may.</summary>
    internal bool TryRead(BridgeStream stream, Span<byte> destination, out int read, out Task? wait)
    {
        var due = false;
        lock (_lock)
        {
            (read, wait) = (0, null);
            ObjectDisposedException.ThrowIf(stream.Closed, stream);
            if (stream.Incoming.Count == 0)
            {
                if (stream.FinReceived) return true;
                if (stream.Failure is { } failure) throw new BridgeStreamException((failure as BridgeStreamException)?.Reason ?? BridgeReason.Disconnected, failure.Message);
                if (destination.IsEmpty) return true;
                wait = (stream.Readable ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                return false;
            }
            read = stream.Incoming.Take(destination);
            stream.Consumed += read;
            // Given back in quarters of the window, or as soon as the sender has none left.
            if (!stream.FinReceived && !stream.Removed && (stream.Consumed >= BridgeProtocol.WindowReturn || stream.ReceiveCredit + stream.WindowDue == 0 && stream.Consumed > 0))
            {
                stream.WindowDue += stream.Consumed;
                stream.Consumed = 0;
                if (!stream.WindowQueued) { stream.WindowQueued = true; _windows.Enqueue(stream); }
                due = true;
            }
            RemoveIfDone(stream);
        }
        if (due) Wake();
        return true;
    }

    /// <summary>Queues what the stream's credit allows of <paramref name="bytes"/>; what to wait on for the rest, or null when all of it went.</summary>
    internal Task? TryWrite(BridgeStream stream, ReadOnlySpan<byte> bytes, out int written)
    {
        Task? wait = null;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(stream.Closed, stream);
            if (stream.Failure is { } failure) throw new BridgeStreamException((failure as BridgeStreamException)?.Reason ?? BridgeReason.Disconnected, failure.Message);
            if (stream.Completed) throw new InvalidOperationException("The stream's writes were completed.");
            // Credit is taken before the bytes are, so what all the streams hold is never past 64 windows, the connection's 16 MiB.
            written = Math.Min(bytes.Length, stream.SendCredit);
            if (written > 0)
            {
                stream.Outgoing.Append(bytes[..written]);
                stream.SendCredit -= written;
                TakeTurn(stream);
            }
            if (written < bytes.Length) wait = (stream.Writable ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        if (written > 0) Wake();
        return wait;
    }

    internal void Complete(BridgeStream stream)
    {
        lock (_lock)
        {
            if (stream.Completed || stream.Removed || stream.Failure is not null) return;
            stream.Completed = true;
            TakeTurn(stream);
        }
        Wake();
    }

    /// <summary>The application is done with the stream: its writes are completed, and what comes in is dropped with no credit given for it.</summary>
    internal void Close(BridgeStream stream)
    {
        TaskCompletionSource? readable, writable;
        lock (_lock)
        {
            if (stream.Closed) return;
            stream.Closed = true;
            stream.Incoming.Clear();
            if (!stream.Completed && !stream.Removed && stream.Failure is null) { stream.Completed = true; TakeTurn(stream); }
            RemoveIfDone(stream);
            (readable, writable) = Waiters(stream);
        }
        stream.Wake(readable, writable, aborted: false);
        Wake();
    }

    internal void Reset(BridgeStream stream, string reason, string? message)
    {
        var overflow = false;
        lock (_lock)
        {
            if (stream.Removed) return;
            overflow = !Enqueue(new(BridgeFrameType.Reset, stream.Id, BridgeProtocol.SerializeReason(reason, message), null));
        }
        Fail(stream, new(reason, message ?? "The connection was cancelled."));
        Wake();
        if (overflow) End(BridgeReason.Disconnected, "The bridge is not reading.");
    }

    /// <summary>Ends a stream before its time: what it holds is dropped and whoever waits on it hears why. Once only.</summary>
    private void Fail(BridgeStream stream, BridgeStreamException why)
    {
        TaskCompletionSource? readable, writable;
        lock (_lock)
        {
            if (stream.Failure is not null) return;
            Drop(stream, why);
            (readable, writable) = Waiters(stream);
        }
        stream.Wake(readable, writable, aborted: true);
    }

    private void Drop(BridgeStream stream, BridgeStreamException why)
    {
        stream.Failure = why;
        stream.Incoming.Clear();
        stream.Outgoing.Clear();
        // A reset stream has no ordinary end left to read.
        stream.FinReceived = false;
        Remove(stream);
    }

    private void RemoveIfDone(BridgeStream stream) { if (stream.FinSent && stream.FinReceived && stream.Incoming.Count == 0) Remove(stream); }

    private void Remove(BridgeStream stream)
    {
        if (stream.Removed) return;
        stream.Removed = true;
        _streams.Remove(stream.Id);
        if (stream.Unaccepted) _endedUnaccepted++;
    }

    private static (TaskCompletionSource? Readable, TaskCompletionSource? Writable) Waiters(BridgeStream stream)
    {
        var waiters = (stream.Readable, stream.Writable);
        (stream.Readable, stream.Writable) = (null, null);
        return waiters;
    }

    // ---- the connection's own ----

    /// <summary>Asks the far end for its time. The answer's four timestamps, and how long it took by the monotonic clock.</summary>
    public async Task<(long T0, long T1, long T2, long T3, TimeSpan Elapsed)> PingAsync(CancellationToken cancellationToken = default)
    {
        var wait = new PingWait();
        uint sequence;
        lock (_lock)
        {
            if (_end is { } end) throw new BridgeStreamException(end.Reason, end.Message);
            var payload = new byte[BridgeProtocol.PingSize];
            sequence = _nextPing;
            BridgeClock.WritePing(payload, sequence, 0);
            if (_pings.Count >= MaxPings || !Enqueue(new(BridgeFrameType.Ping, 0, payload, null))) throw new BridgeStreamException(BridgeReason.Busy, "The bridge has not answered the pings before this one.");
            _nextPing++;
            _pings.Add(sequence, wait);
        }
        Wake();
        try { return await wait.Answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally { lock (_lock) _pings.Remove(sequence); }
    }

    /// <summary>One round of <paramref name="clock"/>: three pings, one after another. False, with the clock as it was, when none could be used.</summary>
    public async Task<bool> ProbeAsync(BridgeClock clock, CancellationToken cancellationToken = default)
    {
        clock.BeginRound();
        for (var i = 0; i < BridgeClock.SamplesPerRound; i++)
        {
            var (t0, t1, t2, t3, elapsed) = await PingAsync(cancellationToken).ConfigureAwait(false);
            clock.Add(t0, t1, t2, t3, elapsed);
        }
        return clock.EndRound();
    }

    /// <summary>Says no more streams are taken, or opened: those open go on.</summary>
    public void GoAway(string reason = BridgeReason.GoingAway, string? message = null)
    {
        lock (_lock)
        {
            if (_goingAway || _end is not null) return;
            _goingAway = true;
            Enqueue(new(BridgeFrameType.GoAway, 0, BridgeProtocol.SerializeReason(reason, message), null));
        }
        Wake();
    }

    /// <summary>Says goodbye, waits up to <paramref name="drain"/> for the open streams to finish, and closes the connection.</summary>
    public async Task ShutdownAsync(TimeSpan drain, string reason = BridgeReason.GoingAway)
    {
        GoAway(reason);
        TaskCompletionSource drained;
        lock (_lock) drained = _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        Wake();
        try { await Task.WhenAny(drained.Task, Completion).WaitAsync(drain, _time).ConfigureAwait(false); }
        catch (TimeoutException) { }
        await DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Ends the connection now. Closing the output is what tells the far end.</summary>
    public async ValueTask DisposeAsync()
    {
        End(BridgeReason.Closed, "The bridge was closed.");
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // The writer closes the output when it is done; a far end that does not read is not waited for.
        await SettleAsync(_writing).ConfigureAwait(false);
        await QuietlyAsync(_output).ConfigureAwait(false);
        await _stop.CancelAsync().ConfigureAwait(false);
        await QuietlyAsync(_input).ConfigureAwait(false);
        await SettleAsync(_reading).ConfigureAwait(false);

        static async Task SettleAsync(Task task) { try { await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch (TimeoutException) { } }
        static async Task QuietlyAsync(Stream stream) { try { await stream.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch (Exception exception) when (exception is IOException or ObjectDisposedException or TimeoutException) { } }
    }

    /// <summary>Ends the connection once: every open stream fails, every ping is given up, and nothing more is sent but why, if it is to be said.</summary>
    private void End(string reason, string message, bool tell = false)
    {
        BridgeStream[] streams;
        PingWait[] pings;
        var waiters = new List<(BridgeStream Stream, TaskCompletionSource? Readable, TaskCompletionSource? Writable)>();
        var end = new BridgeEnd(reason, message);
        lock (_lock)
        {
            if (_end is not null) return;
            _end = end;
            if (tell) _farewell = BridgeProtocol.Encode(BridgeFrameType.GoAway, 0, BridgeProtocol.SerializeReason(reason, message));
            streams = [.. _streams.Values];
            pings = [.. _pings.Values];
            foreach (var stream in streams)
            {
                // One that had all it was sent is whole, whatever became of the connection since; what it could still write is lost.
                if (stream.FinReceived && stream.FinSent) { Remove(stream); continue; }
                if (stream.FinReceived) { stream.Failure = new BridgeStreamException(reason, message); stream.Outgoing.Clear(); Remove(stream); }
                else Drop(stream, new(reason, message));
                var (readable, writable) = Waiters(stream);
                waiters.Add((stream, readable, writable));
            }
            _control.Clear();
            _turns.Clear();
            _windows.Clear();
            _controlBytes = 0;
        }
        foreach (var (stream, readable, writable) in waiters) stream.Wake(readable, writable, aborted: true);
        foreach (var ping in pings) ping.Answer.TrySetException(new BridgeStreamException(reason, message));
        _accepted.Writer.TryComplete();
        _completion.TrySetResult(end);
        Wake();
    }

    private void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>Queues a control frame, under the lock; false when the far end has left 128 KiB of them unread.</summary>
    private bool Enqueue(Control control)
    {
        if (_controlBytes + control.Size > BridgeProtocol.MaxControlQueue) return false;
        _control.Enqueue(control);
        _controlBytes += control.Size;
        return true;
    }

    private void TakeTurn(BridgeStream stream)
    {
        if (stream.InTurn || stream.Removed || !stream.OpenSent) return;
        stream.InTurn = true;
        _turns.Enqueue(stream);
    }

    // ---- writing ----

    private async Task WriteLoopAsync()
    {
        var frame = new byte[BridgeProtocol.HeaderSize + BridgeProtocol.MaxPayload];
        try
        {
            while (true)
            {
                int length;
                lock (_lock) length = _end is null ? Next(frame) : -1;
                if (length < 0) break;
                if (length > 0) { await _output.WriteAsync(frame.AsMemory(0, length), _stop.Token).ConfigureAwait(false); continue; }
                await _output.FlushAsync(_stop.Token).ConfigureAwait(false);
                TaskCompletionSource? drained;
                lock (_lock) drained = _streams.Count == 0 && _control.Count == 0 && _windows.Count == 0 && _turns.Count == 0 ? _drained : null;
                drained?.TrySetResult();
                await _wake.Reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            }
            if (_farewell is { } farewell)
            {
                await _output.WriteAsync(farewell, _stop.Token).ConfigureAwait(false);
                await _output.FlushAsync(_stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            End(BridgeReason.Disconnected, "The connection to the bridge was lost.");
        }
        // Whatever else it is, the loop is over, and so the connection has to be.
        catch (Exception) { End(BridgeReason.ProtocolError, "The connection to the bridge failed."); }
    }

    /// <summary>Puts the next frame into <paramref name="frame"/>; its length, or 0 when there is none to send.</summary>
    private int Next(byte[] frame)
    {
        if (_controlRun < ControlTurn && NextControl(frame) is > 0 and var control) { _controlRun++; return control; }
        _controlRun = 0;
        return NextData(frame) is > 0 and var data ? data : NextControl(frame);
    }

    private int NextControl(byte[] frame)
    {
        // Turn about, so that neither a flood of pings nor busy readers hold up the other.
        _windowTurn = !_windowTurn;
        if ((_windowTurn || _control.Count == 0) && NextWindow(frame) is > 0 and var window) return window;
        if (!_control.TryDequeue(out var control)) return NextWindow(frame);
        _controlBytes -= control.Size;
        BridgeProtocol.WriteHeader(frame, control.Type, control.Stream, control.Payload.Length);
        var payload = frame.AsSpan(BridgeProtocol.HeaderSize, control.Payload.Length);
        control.Payload.CopyTo(payload);
        switch (control.Type)
        {
            // Stamped as they leave, so that what waited in the queue counts for neither leg.
            case BridgeFrameType.Ping when _pings.TryGetValue(BridgeClock.ReadPing(payload).Sequence, out var wait):
                (wait.T0, wait.SentAt, wait.Sent) = (Now(), _time.GetTimestamp(), true);
                BinaryPrimitives.WriteInt64LittleEndian(payload[4..], wait.T0);
                break;
            case BridgeFrameType.Pong: BinaryPrimitives.WriteInt64LittleEndian(payload[20..], Now()); break;
            case BridgeFrameType.Open when control.Opened is { Removed: false } opened:
                opened.OpenSent = true;
                if (opened.Outgoing.Count > 0 || opened.Completed) TakeTurn(opened);
                break;
        }
        return BridgeProtocol.HeaderSize + control.Payload.Length;
    }

    private int NextWindow(byte[] frame)
    {
        while (_windows.TryDequeue(out var stream))
        {
            stream.WindowQueued = false;
            if (stream.Removed || stream.FinReceived || stream.WindowDue == 0) continue;
            BridgeProtocol.WriteHeader(frame, BridgeFrameType.Window, stream.Id, BridgeProtocol.WindowSize);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(BridgeProtocol.HeaderSize), (uint)stream.WindowDue);
            stream.ReceiveCredit += stream.WindowDue;
            stream.WindowDue = 0;
            return BridgeProtocol.HeaderSize + BridgeProtocol.WindowSize;
        }
        return 0;
    }

    private int NextData(byte[] frame)
    {
        while (_turns.TryDequeue(out var stream))
        {
            stream.InTurn = false;
            if (stream.Removed) continue;
            var taken = stream.Outgoing.Take(frame.AsSpan(BridgeProtocol.HeaderSize, BridgeProtocol.MaxPayload));
            if (taken == 0 && (!stream.Completed || stream.FinSent)) continue;
            BridgeProtocol.WriteHeader(frame, taken > 0 ? BridgeFrameType.Data : BridgeFrameType.Fin, stream.Id, taken);
            if (taken == 0) { stream.FinSent = true; RemoveIfDone(stream); }
            // To the back of the line, for the rest of its data or for its end.
            else if (stream.Outgoing.Count > 0 || stream.Completed) TakeTurn(stream);
            return BridgeProtocol.HeaderSize + taken;
        }
        return 0;
    }

    private long Now() => BridgeClock.ToMicroseconds(_time.GetUtcNow());

    // ---- reading ----

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _reader.ReadHeaderAsync(_stop.Token).ConfigureAwait(false) is { } header)
            {
                var stream = header.StreamId == 0 ? null : Check(header);
                Take(await _reader.ReadPayloadAsync(header, _stop.Token).ConfigureAwait(false), stream);
            }
            End(BridgeReason.Disconnected, "The bridge ended.");
        }
        catch (BridgeProtocolException exception) { End(BridgeReason.ProtocolError, exception.Message, tell: true); }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            End(BridgeReason.Disconnected, "The connection to the bridge was lost.");
        }
        catch (Exception) { End(BridgeReason.ProtocolError, "The connection to the bridge failed.", tell: true); }
    }

    /// <summary>
    /// The stream a header is for, checked before its payload is read; null for an OPEN, and for a stream that has ended here while the
    /// frame was on its way, whose frames are read and dropped.
    /// </summary>
    private BridgeStream? Check(BridgeHeader header)
    {
        lock (_lock)
        {
            if (header.Type == BridgeFrameType.Open)
            {
                if (BridgeProtocol.Opens(_side, header.StreamId)) throw new BridgeProtocolException("Stream " + header.StreamId + " opened from the wrong side.");
                if (header.StreamId != _nextRemote) throw new BridgeProtocolException("Stream " + header.StreamId + " opened out of order.");
                return null;
            }
            if (!_streams.TryGetValue(header.StreamId, out var stream))
            {
                var known = header.StreamId < (BridgeProtocol.Opens(_side, header.StreamId) ? _nextLocal : _nextRemote);
                return known ? null : throw new BridgeProtocolException("A " + header.Type + " frame for stream " + header.StreamId + ", which was never opened.");
            }
            if (header.Type is BridgeFrameType.Data or BridgeFrameType.Fin && stream.FinReceived) throw new BridgeProtocolException("A " + header.Type + " frame after the end of stream " + header.StreamId + ".");
            if (header.Type == BridgeFrameType.Data && header.Length > stream.ReceiveCredit) throw new BridgeProtocolException("More data on stream " + header.StreamId + " than its credit.");
            return stream;
        }
    }

    private void Take(BridgeFrame frame, BridgeStream? stream)
    {
        var payload = frame.Payload.Span;
        TaskCompletionSource? readable = null, writable = null;
        switch (frame.Type)
        {
            case BridgeFrameType.Open: Accept(frame.StreamId, BridgeProtocol.Deserialize<BridgeOpen>(payload)); break;
            case BridgeFrameType.Data when stream is not null:
                lock (_lock)
                {
                    if (stream.Removed) break;
                    stream.ReceiveCredit -= payload.Length;
                    if (!stream.Closed) { stream.Incoming.Append(payload); (readable, stream.Readable) = (stream.Readable, null); }
                }
                break;
            case BridgeFrameType.Fin when stream is not null:
                lock (_lock)
                {
                    if (stream.Removed) break;
                    stream.FinReceived = true;
                    (readable, stream.Readable) = (stream.Readable, null);
                    RemoveIfDone(stream);
                }
                break;
            case BridgeFrameType.Window:
                var credit = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                if (credit == 0) throw new BridgeProtocolException("A WINDOW of nothing.");
                if (stream is null) break;
                lock (_lock)
                {
                    if (stream.Removed) break;
                    // What is queued was paid for already, so the credit left and what was sent since can never pass the window.
                    if (credit + (long)stream.SendCredit + stream.Outgoing.Count > _sendWindow) throw new BridgeProtocolException("More credit on stream " + frame.StreamId + " than its window.");
                    stream.SendCredit += (int)credit;
                    (writable, stream.Writable) = (stream.Writable, null);
                }
                break;
            case BridgeFrameType.Reset:
                var reset = BridgeProtocol.Deserialize<BridgeReasonMessage>(payload);
                if (stream is not null) Fail(stream, new(reset.Reason, reset.Message ?? "The far end ended the connection."));
                Wake();
                break;
            case BridgeFrameType.Ping:
                var received = Now();
                var (sequence, t0) = BridgeClock.ReadPing(payload);
                var pong = new byte[BridgeProtocol.PongSize];
                BridgeClock.WritePong(pong, sequence, t0, received, received);
                bool queued;
                lock (_lock) queued = Enqueue(new(BridgeFrameType.Pong, 0, pong, null));
                if (!queued) throw new BridgeProtocolException("More pings than answers read.");
                Wake();
                break;
            case BridgeFrameType.Pong: Answered(BridgeClock.ReadPong(payload)); break;
            case BridgeFrameType.GoAway:
                var away = BridgeProtocol.Deserialize<BridgeReasonMessage>(payload);
                lock (_lock) _farGone = true;
                _farGoingAway.TrySetResult();
                // The far end met something it could not read: nothing after this comes.
                if (away.Reason == BridgeReason.ProtocolError) End(BridgeReason.ProtocolError, "The bridge could not read what SicTerm sent.");
                break;
            case BridgeFrameType.Hello or BridgeFrameType.Ready: throw new BridgeProtocolException("A second " + frame.Type + " frame.");
        }
        stream?.Wake(readable, writable, aborted: false);
    }

    private void Accept(uint id, BridgeOpen open)
    {
        // A kind a later version adds is refused by itself; one this side alone may open is a far end that is not what it says.
        var opener = BridgeKind.Opener(open.Kind);
        if (opener == _side) throw new BridgeProtocolException("A " + open.Kind + " stream opened from the wrong side.");
        BridgeStream? stream = null;
        var queued = true;
        lock (_lock)
        {
            _nextRemote = unchecked(id + 2);
            var refusal = opener is null ? BridgeReason.Unsupported : _goingAway ? BridgeReason.GoingAway : Taken >= _maxStreams ? BridgeReason.Busy : null;
            if (refusal is not null) queued = Enqueue(new(BridgeFrameType.Reset, id, BridgeProtocol.SerializeReason(refusal, null), null));
            else _streams.Add(id, stream = new BridgeStream(this, id, open, _sendWindow, _receiveWindow, openSent: true) { Unaccepted = true });
        }
        if (!queued) throw new BridgeProtocolException("More streams than refusals read.");
        if (stream is not null) _accepted.Writer.TryWrite(stream);
        else Wake();
    }

    private void Answered((uint Sequence, long T0, long T1, long T2) pong)
    {
        var (t3, at) = (Now(), _time.GetTimestamp());
        PingWait? wait;
        lock (_lock)
        {
            if (!_pings.TryGetValue(pong.Sequence, out wait))
            {
                // One given up on, answered after all.
                if (pong.Sequence < _nextPing) return;
                throw new BridgeProtocolException("An answer to a ping that was never sent.");
            }
            if (!wait.Sent || wait.T0 != pong.T0) throw new BridgeProtocolException("An answer to another ping.");
        }
        wait.Answer.TrySetResult((pong.T0, pong.T1, pong.T2, t3, _time.GetElapsedTime(wait.SentAt, at)));
    }
}
