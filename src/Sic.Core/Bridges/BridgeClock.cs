using System.Buffers.Binary;

namespace Sic.Core.Bridges;

/// <summary>
/// One look at how far apart two clocks are, in microseconds: <paramref name="Offset"/> is what the far clock shows beyond this one, and
/// <paramref name="RoundTrip"/> how long the question took on the wire. The truth is within half of that of the offset.
/// </summary>
public readonly record struct BridgeClockSample(long Offset, long RoundTrip)
{
    public long Uncertainty => (RoundTrip + 1) / 2;
}

/// <summary>
/// How a bridge's far clock differs from this PC's, by NTP's four timestamps: the far end says when it had the question and when it
/// answered. Of a round's three samples the one with the shortest trip is kept, since a delay on one leg alone is what falsifies an
/// offset. Timestamps are UTC, as signed microseconds since 1970; every deadline is taken from the monotonic clock instead, and an offset
/// never lengthens the life of a launch, a consent or a token.
/// </summary>
public sealed class BridgeClock(TimeProvider? time = null)
{
    public const int SamplesPerRound = 3;
    public static readonly TimeSpan ProbeEvery = TimeSpan.FromMinutes(5);

    /// <summary>A trip longer than this says nothing useful of the offset.</summary>
    public static readonly TimeSpan LongestTrip = TimeSpan.FromSeconds(10);

    /// <summary>How far the wall clock and the monotonic one may part over a sample or since the last round before the wall clock counts as set anew.</summary>
    public static readonly TimeSpan JumpTolerance = TimeSpan.FromMilliseconds(500);

    // Two clocks further apart than a century are not two clocks.
    private const long LargestOffset = 100L * 366 * 24 * 3600 * 1_000_000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private BridgeClockSample? _best, _round;
    private DateTimeOffset _wallAt;
    private long _monotonicAt;

    /// <summary>The offset in use; null before a round has given one.</summary>
    public BridgeClockSample? Best { get { lock (_lock) return _best; } }

    /// <summary>A time as the wire has it.</summary>
    public static long ToMicroseconds(DateTimeOffset at) => (at.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / TimeSpan.TicksPerMicrosecond;

    /// <summary>
    /// The sample four timestamps give: asked at <paramref name="t0"/> and heard at <paramref name="t3"/> here, received at
    /// <paramref name="t1"/> and answered at <paramref name="t2"/> there. False for a set that cannot be true: an answer before its
    /// question, a trip that took less than no time, or an offset past any clock's.
    /// </summary>
    public static bool TryMeasure(long t0, long t1, long t2, long t3, out BridgeClockSample sample)
    {
        sample = default;
        // The far end may send any 64 bits; 128 hold every sum of them.
        Int128 there = (Int128)t2 - t1, here = (Int128)t3 - t0, trip = here - there, offset = (((Int128)t1 - t0) + ((Int128)t2 - t3)) / 2;
        if (there < 0 || here < 0 || trip < 0 || trip > (Int128)LongestTrip.TotalMicroseconds || Int128.Abs(offset) > LargestOffset) return false;
        sample = new((long)offset, (long)trip);
        return true;
    }

    /// <summary>Begins a round; the offset in use stays until the round has a better one to put in its place (<see cref="EndRound"/>).</summary>
    public void BeginRound() { lock (_lock) _round = null; }

    /// <summary>
    /// Takes a sample whose question and answer were <paramref name="elapsed"/> apart by the monotonic clock. One over which this PC's
    /// wall clock was set, or that spans a sleep, is dropped: its timestamps are not of one clock.
    /// </summary>
    public bool Add(long t0, long t1, long t2, long t3, TimeSpan elapsed)
    {
        if (!TryMeasure(t0, t1, t2, t3, out var sample)) return false;
        if (Math.Abs(t3 - t0 - elapsed.TotalMicroseconds) > JumpTolerance.TotalMicroseconds) return false;
        lock (_lock)
        {
            if (_round is null || sample.RoundTrip < _round.Value.RoundTrip) _round = sample;
            return true;
        }
    }

    /// <summary>Puts the round's best sample to use. False, with the offset as it was, when the round had none.</summary>
    public bool EndRound()
    {
        lock (_lock)
        {
            if (_round is not { } best) return false;
            (_best, _round) = (best, null);
            (_wallAt, _monotonicAt) = (_time.GetUtcNow(), _time.GetTimestamp());
            return true;
        }
    }

    /// <summary>The PC slept or its clock was set: the offset stays, as the best there is, and a round is due at once.</summary>
    public void Resumed() { lock (_lock) _monotonicAt = long.MinValue; }

    /// <summary>Whether a round is due: none yet, five minutes since the last, a sleep, or a wall clock that has moved on its own since.</summary>
    public bool NeedsProbe
    {
        get
        {
            lock (_lock)
            {
                if (_best is null || _monotonicAt == long.MinValue) return true;
                var elapsed = _time.GetElapsedTime(_monotonicAt);
                return elapsed >= ProbeEvery || (_time.GetUtcNow() - _wallAt - elapsed).Duration() > JumpTolerance;
            }
        }
    }

    /// <summary>A far time in this PC's; the far one itself before there is an offset. Keep the original beside it.</summary>
    public DateTimeOffset ToLocal(DateTimeOffset far)
    {
        if (Best is not { } best) return far;
        var ticks = (Int128)far.UtcTicks - (Int128)best.Offset * TimeSpan.TicksPerMicrosecond;
        return new((long)Int128.Clamp(ticks, DateTimeOffset.MinValue.Ticks, DateTimeOffset.MaxValue.Ticks), TimeSpan.Zero);
    }

    /// <summary>A PING's payload: its number and when it went.</summary>
    internal static void WritePing(Span<byte> payload, uint sequence, long t0)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(payload, sequence);
        BinaryPrimitives.WriteInt64LittleEndian(payload[4..], t0);
    }

    /// <summary>A PONG's payload: the PING's own, when it came and when this answer goes.</summary>
    internal static void WritePong(Span<byte> payload, uint sequence, long t0, long t1, long t2)
    {
        WritePing(payload, sequence, t0);
        BinaryPrimitives.WriteInt64LittleEndian(payload[12..], t1);
        BinaryPrimitives.WriteInt64LittleEndian(payload[20..], t2);
    }

    internal static (uint Sequence, long T0) ReadPing(ReadOnlySpan<byte> payload) => (BinaryPrimitives.ReadUInt32LittleEndian(payload), BinaryPrimitives.ReadInt64LittleEndian(payload[4..]));

    internal static (uint Sequence, long T0, long T1, long T2) ReadPong(ReadOnlySpan<byte> payload) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(payload), BinaryPrimitives.ReadInt64LittleEndian(payload[4..]), BinaryPrimitives.ReadInt64LittleEndian(payload[12..]), BinaryPrimitives.ReadInt64LittleEndian(payload[20..]));
}
