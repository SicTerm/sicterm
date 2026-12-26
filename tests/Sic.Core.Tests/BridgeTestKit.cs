using System.IO.Pipelines;
using Sic.Core.Bridges;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A clock a test moves by hand: the monotonic one and its timers with <see cref="Advance"/>, the wall clock alone with <see cref="SetWall"/>.</summary>
internal sealed class ManualTime : TimeProvider
{
    private sealed class Timer(ManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        public long? Due;
        public TimeSpan Set;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._lock) (Set, Due) = (dueTime, dueTime == Timeout.InfiniteTimeSpan ? null : owner._ticks + dueTime.Ticks);
            return true;
        }
        public void Fire() => callback(state);
        public void Dispose() { lock (owner._lock) { Due = null; owner._timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private readonly Lock _lock = new();
    private readonly List<Timer> _timers = [];
    private DateTimeOffset _wall = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (_lock) return _ticks; }
    public override DateTimeOffset GetUtcNow() { lock (_lock) return _wall; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        lock (_lock) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void SetWall(TimeSpan by) { lock (_lock) _wall += by; }

    /// <summary>Whether something waits that was set to wait for so long.</summary>
    public bool IsWaiting(TimeSpan set) { lock (_lock) return _timers.Any(timer => timer.Due is not null && timer.Set == set); }

    public void Advance(TimeSpan by) => Advance(by, unless: null);

    /// <summary>Moves the clock, but not while anything waits that was set to wait for <paramref name="unless"/>: false then, and nothing has changed.</summary>
    public bool Advance(TimeSpan by, TimeSpan? unless)
    {
        Timer[] due;
        lock (_lock)
        {
            if (unless is { } set && _timers.Any(timer => timer.Due is not null && timer.Set == set)) return false;
            _ticks += by.Ticks;
            _wall += by;
            due = [.. _timers.Where(timer => timer.Due <= _ticks).OrderBy(timer => timer.Due)];
            foreach (var timer in due) timer.Due = null;
        }
        foreach (var timer in due) timer.Fire();
        return true;
    }
}

/// <summary>Two streams as one.</summary>
internal sealed class DuplexStream(Stream input, Stream output) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => output.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => output.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => input.ReadAsync(buffer, cancellationToken);
    public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => output.WriteAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <summary>Ends what this side writes alone, as a socket's shutdown does.</summary>
    public void EndWrites() => output.Dispose();
    protected override void Dispose(bool disposing) { if (disposing) { output.Dispose(); input.Dispose(); } base.Dispose(disposing); }
}

/// <summary>Gives a stream's bytes in the pieces a test names, whatever is asked for.</summary>
internal sealed class PiecesStream(params byte[][] pieces) : Stream
{
    private readonly Queue<byte[]> _pieces = new(pieces);
    public int Reads { get; private set; }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Reads++;
        if (!_pieces.TryDequeue(out var piece)) return new(0);
        var taken = Math.Min(piece.Length, buffer.Length);
        piece.AsSpan(0, taken).CopyTo(buffer.Span);
        if (taken < piece.Length) { var rest = _pieces.ToArray(); _pieces.Clear(); _pieces.Enqueue(piece[taken..]); foreach (var next in rest) _pieces.Enqueue(next); }
        return new(taken);
    }
    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>The far end of a connection as bare frames, to send what a proper one never would.</summary>
internal sealed class RawEnd(Stream input, Stream output)
{
    private readonly BridgeFrameReader _reader = new(input);

    public async Task SendAsync(BridgeFrameType type, uint stream, byte[] payload)
    {
        await output.WriteAsync(BridgeProtocol.Encode(type, stream, payload));
        await output.FlushAsync();
    }

    public Task SendAsync<T>(BridgeFrameType type, uint stream, T message) where T : class => SendAsync(type, stream, BridgeProtocol.Serialize(message));

    /// <summary>The next frame with its payload copied; null at the end.</summary>
    public async Task<(BridgeFrameType Type, uint Stream, byte[] Payload)?> NextAsync() =>
        await _reader.ReadAsync(CancellationToken.None).AsTask().WaitAsync(Bridges.Plumbing) is { } frame ? (frame.Type, frame.StreamId, frame.Payload.ToArray()) : null;

    /// <summary>The next frame of <paramref name="type"/>, others passed over.</summary>
    public async Task<(BridgeFrameType Type, uint Stream, byte[] Payload)> NextAsync(BridgeFrameType type)
    {
        while (await NextAsync() is { } frame) if (frame.Type == type) return frame;
        throw new EndOfStreamException("The connection ended with no " + type + " frame.");
    }

    public ValueTask EndAsync() => output.DisposeAsync();
}

/// <summary>Bridges in memory. No test here starts a process or reads a real clock for its result.</summary>
internal static class Bridges
{
    /// <summary>How long a test waits for what happens at once when the code is right; generous, since a loaded machine's pool can be late.</summary>
    public static readonly TimeSpan Plumbing = TimeSpan.FromSeconds(30);
    public const string Instance = "0123456789abcdef0123";
    public const string Socket = "/run/user/1000/sicterm/" + Instance + "/c.sock";

    public static BridgeHello Hello(int maxStreams = BridgeProtocol.MaxStreams) =>
        new(BridgeProtocol.NewGeneration(), Instance, "0.9.80", TeamProtocol.Version, BridgeProtocol.Window, maxStreams) { Required = BridgeProtocol.Features };

    public static BridgeReady Ready(BridgeHello hello) => new(hello.Generation, hello.Product, hello.TeamProtocol, 1000, Socket, BridgeProtocol.Features);

    /// <summary>One direction of a connection; a writer waits once <paramref name="holds"/> bytes are unread.</summary>
    public static (Stream Read, Stream Write) Wire(int holds = 1 << 20)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: holds, resumeWriterThreshold: Math.Max(1, holds / 2)));
        return (pipe.Reader.AsStream(), pipe.Writer.AsStream());
    }

    /// <summary>Two connected streams.</summary>
    public static (DuplexStream Near, DuplexStream Far) Duplex()
    {
        var (up, down) = (Wire(), Wire());
        return (new(down.Read, up.Write), new(up.Read, down.Write));
    }

    /// <summary>Both ends of a bridge, connected.</summary>
    public static async Task<(BridgeMux Windows, BridgeMux Linux)> ConnectAsync(BridgeHello? hello = null, TimeProvider? windowsTime = null, TimeProvider? linuxTime = null)
    {
        hello ??= Hello();
        var (up, down) = (Wire(), Wire());
        var linux = BridgeMux.AcceptAsync(up.Read, down.Write, hello.Product, (asked, _) => Task.FromResult(Ready(asked)), linuxTime);
        var windows = await BridgeMux.ConnectAsync(down.Read, up.Write, hello, 1000, windowsTime).WaitAsync(Plumbing);
        return (windows, await linux.WaitAsync(Plumbing));
    }

    /// <summary>Windows' end of a bridge, with a bare far end; <paramref name="holds"/> is what the wire to it takes before Windows' writes wait.</summary>
    public static async Task<(BridgeMux Windows, RawEnd Far)> WindowsAsync(int holds = 1 << 20, TimeProvider? time = null, int maxStreams = BridgeProtocol.MaxStreams, int window = BridgeProtocol.Window)
    {
        var hello = Hello(maxStreams) with { Window = window };
        var (up, down) = (Wire(holds), Wire());
        var connecting = BridgeMux.ConnectAsync(down.Read, up.Write, hello, 1000, time);
        await BridgeProtocol.ReadPrefaceAsync(up.Read, CancellationToken.None).WaitAsync(Plumbing);
        await down.Write.WriteAsync(BridgeProtocol.Preface.ToArray());
        var far = new RawEnd(up.Read, down.Write);
        await far.NextAsync(BridgeFrameType.Hello);
        await far.SendAsync(BridgeFrameType.Ready, 0, Ready(hello));
        return (await connecting.WaitAsync(Plumbing), far);
    }

    public static async Task<byte[]> ReadToEndAsync(Stream stream)
    {
        var all = new MemoryStream();
        await stream.CopyToAsync(all).WaitAsync(Plumbing);
        return all.ToArray();
    }

    /// <summary>Waits for what another task brings about; fails, naming it, when it never comes.</summary>
    public static async Task UntilAsync(Func<bool> done, string what)
    {
        for (var began = Environment.TickCount64; !done(); await Task.Delay(5))
            Assert.True(Environment.TickCount64 - began < Plumbing.TotalMilliseconds, what + " did not happen.");
    }

    public static byte[] Bytes(int count, int seed = 1)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
