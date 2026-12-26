using Sic.Core.Bridges;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>How far a host's clock is from this PC's, and which looks at it are not believed.</summary>
public sealed class BridgeClockTests
{
    private const long Second = 1_000_000;

    [Theory]
    // Asked at 100 s; five seconds ahead there, 10 ms each way and 4 ms to answer.
    [InlineData(5 * Second)]
    [InlineData(-5 * Second)]
    [InlineData(0)]
    [InlineData(-7200 * Second)]
    public void AnEvenTrip_GivesTheOffsetExactly(long offset)
    {
        var t0 = 100 * Second;
        Assert.True(BridgeClock.TryMeasure(t0, t0 + 10_000 + offset, t0 + 14_000 + offset, t0 + 24_000, out var sample));
        Assert.Equal((offset, 20_000L, 10_000L), (sample.Offset, sample.RoundTrip, sample.Uncertainty));
    }

    [Fact]
    public void AnUnevenTrip_IsWrongByNoMoreThanItSays()
    {
        var t0 = 100 * Second;
        Assert.True(BridgeClock.TryMeasure(t0, t0 + 90_000 + Second, t0 + 90_000 + Second, t0 + 100_000, out var sample));
        Assert.InRange(sample.Offset - Second, -sample.Uncertainty, sample.Uncertainty);
        Assert.NotEqual(Second, sample.Offset);
    }

    [Theory]
    [InlineData(100, 50, 40, 200)] // answered before it was asked
    [InlineData(200, 50, 60, 100)] // heard before it was sent
    [InlineData(100, 0, 500, 200)] // held longer than the whole trip took
    [InlineData(0, 0, 0, 10_000_001)] // a trip past ten seconds
    [InlineData(0, long.MaxValue, long.MaxValue, 0)]
    [InlineData(long.MinValue, 0, 0, long.MaxValue)]
    [InlineData(0, long.MinValue, long.MaxValue, 0)]
    public void TimesThatCannotBe_AreNoSample(long t0, long t1, long t2, long t3) => Assert.False(BridgeClock.TryMeasure(t0, t1, t2, t3, out _));

    [Fact]
    public void ARound_KeepsItsShortestTrip_AndReplacesTheOneBeforeOnlyWithOne()
    {
        var clock = new BridgeClock(new ManualTime());
        bool Add(long trip, long offset) => clock.Add(0, trip / 2 + offset, trip / 2 + offset, trip, TimeSpan.FromMicroseconds(trip));
        Assert.True(clock.NeedsProbe);
        clock.BeginRound();
        Assert.True(Add(40_000, 900));
        Assert.True(Add(2_000, 1000));
        Assert.True(Add(90_000, 5000));
        Assert.Null(clock.Best);
        Assert.True(clock.EndRound());
        Assert.Equal(1000, clock.Best!.Value.Offset);
        Assert.False(clock.NeedsProbe);
        // A longer trip than the last round's is still newer.
        clock.BeginRound();
        Assert.True(Add(8_000, 3000));
        Assert.True(clock.EndRound());
        Assert.Equal(3000, clock.Best!.Value.Offset);
        clock.BeginRound();
        Assert.False(clock.Add(100, 50, 40, 200, TimeSpan.FromMicroseconds(100)));
        Assert.False(clock.EndRound());
        Assert.Equal(3000, clock.Best!.Value.Offset);
    }

    [Fact]
    public void ASampleTheClockWasSetDuring_IsDropped()
    {
        var clock = new BridgeClock(new ManualTime());
        clock.BeginRound();
        // Two seconds by the wall clock, a millisecond by the other: it was set forward, or the PC slept between.
        Assert.False(clock.Add(0, Second, Second, 2 * Second, TimeSpan.FromMilliseconds(1)));
        Assert.False(clock.Add(0, 500, 500, 1000, TimeSpan.FromSeconds(3)));
        Assert.True(clock.Add(0, 500, 500, 1000, TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public void ARoundIsDue_AfterFiveMinutes_ASleep_OrAClockSetEitherWay()
    {
        var time = new ManualTime();
        var clock = new BridgeClock(time);
        void Round() { clock.BeginRound(); Assert.True(clock.Add(0, 500, 500, 1000, TimeSpan.FromMilliseconds(1))); Assert.True(clock.EndRound()); Assert.False(clock.NeedsProbe); }
        Round();
        time.Advance(BridgeClock.ProbeEvery - TimeSpan.FromTicks(1));
        Assert.False(clock.NeedsProbe);
        time.Advance(TimeSpan.FromTicks(1));
        Assert.True(clock.NeedsProbe);
        foreach (var jump in new[] { TimeSpan.FromHours(1), TimeSpan.FromHours(-1), TimeSpan.FromMilliseconds(501) })
        {
            Round();
            time.SetWall(jump);
            Assert.True(clock.NeedsProbe);
        }
        Round();
        time.SetWall(TimeSpan.FromMilliseconds(400));
        Assert.False(clock.NeedsProbe);
        clock.Resumed();
        Assert.True(clock.NeedsProbe);
        // What there is stays in use until the round.
        Assert.NotNull(clock.Best);
    }

    [Fact]
    public void AFarTime_IsShownInThisPCs()
    {
        var clock = new BridgeClock(new ManualTime());
        var far = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(-5));
        Assert.Equal(far, clock.ToLocal(far));
        clock.BeginRound();
        clock.Add(0, 90 * Second, 90 * Second, 0, TimeSpan.Zero);
        clock.EndRound();
        Assert.Equal(far.AddSeconds(-90), clock.ToLocal(far));
        Assert.Equal(DateTimeOffset.MinValue, clock.ToLocal(DateTimeOffset.MinValue));
        Assert.Equal(1_500_000, BridgeClock.ToMicroseconds(DateTimeOffset.UnixEpoch.AddSeconds(1.5)));
        Assert.Equal(-1, BridgeClock.ToMicroseconds(DateTimeOffset.UnixEpoch.AddMicroseconds(-1)));
    }

    [Theory]
    [InlineData(90)]
    [InlineData(-90)]
    public async Task TwoEnds_FindTheirClocksApart(int seconds)
    {
        var (near, far) = (new ManualTime(), new ManualTime());
        far.SetWall(TimeSpan.FromSeconds(seconds));
        var (windows, linux) = await Bridges.ConnectAsync(windowsTime: near, linuxTime: far);
        await using (windows) await using (linux)
        {
            var clock = new BridgeClock(near);
            Assert.True(await windows.ProbeAsync(clock).WaitAsync(Bridges.Plumbing));
            Assert.Equal(new BridgeClockSample(seconds * Second, 0), clock.Best);
        }
    }
}
