namespace Sic.Core.Bridges;

/// <summary>A stream of a bridge that ended before its time: reset by one side, or lost with the connection.</summary>
public sealed class BridgeStreamException(string reason, string message) : IOException(message)
{
    /// <summary>One of <see cref="BridgeReason"/>, or the far end's own word.</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// One of a bridge's streams, as an ordinary duplex <see cref="Stream"/>. Writing waits, without holding a thread, while the far
/// application has 256 KiB it has not read; reading gives that back as it goes. <see cref="CompleteWrites"/> ends this side alone: what was
/// written still arrives, and the other direction goes on. Disposing it ends this side the same way and drops whatever still comes in, so
/// a last answer written just before is not lost; <see cref="Abort"/> ends both at once. One reader and one writer at a time.
/// </summary>
public sealed class BridgeStream : Stream
{
    private readonly BridgeMux _mux;
    private readonly CancellationTokenSource _aborted = new();

    // Everything below is the mux's to keep, under its lock.
    internal readonly BridgeQueue Incoming = new(), Outgoing = new();
    /// <summary>What may still be written, and what the far end may still send.</summary>
    internal int SendCredit, ReceiveCredit;
    /// <summary>Read by the application since the last WINDOW, and the WINDOW owed for it.</summary>
    internal int Consumed, WindowDue;
    /// <summary>Opened by the far end and not yet taken by <see cref="BridgeMux.AcceptAsync(CancellationToken)"/>.</summary>
    internal bool Unaccepted;
    internal bool OpenSent, InTurn, WindowQueued, Completed, FinSent, FinReceived, Closed, Removed;
    internal IOException? Failure;
    internal TaskCompletionSource? Readable, Writable;

    internal BridgeStream(BridgeMux mux, uint id, BridgeOpen opened, int sendCredit, int receiveCredit, bool openSent)
    {
        (_mux, Id, Opened, SendCredit, ReceiveCredit, OpenSent) = (mux, id, opened, sendCredit, receiveCredit, openSent);
        Aborted = _aborted.Token;
    }

    public uint Id { get; }

    /// <summary>What it was opened for, as the side that opened it said.</summary>
    public BridgeOpen Opened { get; }

    /// <summary>The connection it is a stream of (<see cref="BridgeMux.Generation"/>).</summary>
    public string Generation => _mux.Generation;

    /// <summary>Cancelled when the stream is reset by either side or lost with its connection, never by its ordinary end.</summary>
    public CancellationToken Aborted { get; }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_mux.TryRead(this, buffer.Span, out var read, out var wait)) return read;
            await wait!.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var wait = _mux.TryWrite(this, buffer.Span, out var written);
            buffer = buffer[written..];
            if (wait is not null) await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Nothing to do: the connection's writer sends what is written as soon as its turn comes.</summary>
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override void Flush() { }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <summary>Says no more will be written (FIN), after all that was.</summary>
    public void CompleteWrites() => _mux.Complete(this);

    /// <summary>Ends both directions now (RESET): what is queued either way is dropped, and the far end's reads and writes fail.</summary>
    public void Abort(string reason = BridgeReason.Cancelled, string? message = null) => _mux.Reset(this, reason, message);

    /// <summary>Wakes whoever waits on the stream, outside the mux's lock, and tells them it was cut short when it was.</summary>
    internal void Wake(TaskCompletionSource? readable, TaskCompletionSource? writable, bool aborted)
    {
        // Registrations run what they like, so they run apart from the connection's reader.
        if (aborted) _ = _aborted.CancelAsync();
        readable?.TrySetResult();
        writable?.TrySetResult();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _mux.Close(this);
        base.Dispose(disposing);
    }
}

/// <summary>
/// The bytes a stream holds in one direction, in one ring that doubles as it fills, up to the most credit there ever is. It is given up
/// when it empties, so an idle stream holds nothing, and many small frames take no more than their bytes.
/// </summary>
internal sealed class BridgeQueue
{
    private const int Smallest = 1024;
    private byte[] _ring = [];
    private int _start;

    public int Count { get; private set; }

    /// <summary>What is allocated, whatever of it is in use.</summary>
    public int Capacity => _ring.Length;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (Count + bytes.Length > BridgeProtocol.Window) throw new InvalidOperationException("More than a stream's credit.");
        if (Count + bytes.Length > _ring.Length)
        {
            var larger = new byte[System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(Smallest, Count + bytes.Length))];
            Peek(larger.AsSpan(0, Count));
            (_ring, _start) = (larger, 0);
        }
        var end = (_start + Count) % _ring.Length;
        var first = Math.Min(bytes.Length, _ring.Length - end);
        bytes[..first].CopyTo(_ring.AsSpan(end));
        bytes[first..].CopyTo(_ring);
        Count += bytes.Length;
    }

    public int Take(Span<byte> destination)
    {
        var taken = Math.Min(destination.Length, Count);
        if (taken == 0) return 0;
        Peek(destination[..taken]);
        (_start, Count) = ((_start + taken) % _ring.Length, Count - taken);
        if (Count == 0) Clear();
        return taken;
    }

    public void Clear() { (_ring, _start) = ([], 0); Count = 0; }

    private void Peek(Span<byte> destination)
    {
        if (destination.IsEmpty) return;
        var first = Math.Min(destination.Length, _ring.Length - _start);
        _ring.AsSpan(_start, first).CopyTo(destination);
        _ring.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
    }
}
