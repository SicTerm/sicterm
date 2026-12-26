using Sic.Core.Agents;
using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The pulse of a finished session's mark, and when the window may say that nothing is asked of the user.</summary>
public sealed class CalmTouchesTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(PaneState.Done, true)]
    [InlineData(PaneState.Attention, true)]
    [InlineData(PaneState.Blocked, false)]
    [InlineData(PaneState.Error, false)]
    [InlineData(PaneState.Working, false)]
    [InlineData(PaneState.Idle, false)]
    public void AFinishedTurnPulses_AndNothingElse(PaneState now, bool pulses)
    {
        Assert.Equal(pulses, CompletionPulse.Wanted(turnEnded: true, now, MotionSetting.On, windowsAnimates: true));
        Assert.False(CompletionPulse.Wanted(turnEnded: false, now, MotionSetting.On, windowsAnimates: true));
        Assert.False(CompletionPulse.Wanted(turnEnded: true, now, MotionSetting.Off, windowsAnimates: true));
        Assert.False(CompletionPulse.Wanted(turnEnded: true, now, MotionSetting.On, windowsAnimates: false));
    }

    [Fact]
    public void ThePulseStaysInsideTheMarksOwnSlot() =>
        Assert.True(InterfaceSizes.Default.StatusDot * CompletionPulse.Swell <= InterfaceSizes.Default.StatusSlot);

    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 1)]
    public void AWatchedTurnAndAResumeAreNoFinishedTurn(bool inView, bool typed, int ended)
    {
        var tracker = new PresenceTracker("claude", selected: inView);
        if (typed) tracker.Input(Start);
        tracker.Report(new ProgramStatus(ProgramState.Working), Start.AddSeconds(1));
        tracker.Report(new ProgramStatus(ProgramState.Done), Start.AddSeconds(30));
        Assert.Equal(ended, tracker.TurnsEnded);
    }

    [Fact]
    public void AllIsCaughtUpOnlyWhileSessionsRunAndNoneWantsAnything()
    {
        Assert.True(StatusMarks.CaughtUp(2, [PaneState.Idle, PaneState.Idle]));
        Assert.True(StatusMarks.CaughtUp(2, [PaneState.Idle, PaneState.Working]));
        Assert.False(StatusMarks.CaughtUp(0, []));
        foreach (var wants in new[] { PaneState.Blocked, PaneState.Attention, PaneState.Error, PaneState.Done })
            Assert.False(StatusMarks.CaughtUp(3, [PaneState.Idle, PaneState.Working, wants]), wants.ToString());
    }
}
