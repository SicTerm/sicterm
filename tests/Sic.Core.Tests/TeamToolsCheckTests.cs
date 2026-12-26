using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamToolsCheckTests
{
    /// <summary>A moment on the check's monotonic clock; any start serves.</summary>
    private static readonly TimeSpan Start = TimeSpan.FromHours(5);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    private static TimeSpan At(double seconds) => Start + TimeSpan.FromSeconds(seconds);
    private static TeamToolsCheck Eager() => new(startsOnFirstTurn: false, Grace);
    private static TeamToolsCheck Lazy() => new(startsOnFirstTurn: true, Grace);

    [Fact]
    public void Connected_AHelloBeforeTheAgentIsReady_IsConnected_AndNeverJudgedMissing()
    {
        var check = Eager();
        Assert.False(check.Hello());
        Assert.Equal(ToolsVerdict.Connected, check.Verdict);
        Assert.False(check.Reported(ProgramState.Idle, Start));
        Assert.Null(check.DueAt);
        Assert.False(check.Evaluate(At(3600)));
        Assert.Equal(ToolsVerdict.Connected, check.Verdict);
    }

    [Fact]
    public void Connected_AHelloWithinTheGrace_IsConnected()
    {
        var check = Eager();
        Assert.True(check.Reported(ProgramState.Idle, Start));
        Assert.Equal(Start + Grace, check.DueAt);
        Assert.False(check.Evaluate(At(29)));
        Assert.False(check.Hello());
        Assert.False(check.Evaluate(At(30)));
        Assert.Equal(ToolsVerdict.Connected, check.Verdict);
    }

    [Fact]
    public void NotConnected_ReadyAndTheGracePassedWithNoHello_IsMissing_Once()
    {
        var check = Eager();
        check.Reported(ProgramState.Idle, Start);
        // Further ready reports and work keep the clock where it started.
        Assert.False(check.Reported(ProgramState.Idle, At(10)));
        Assert.False(check.Reported(ProgramState.Working, At(12)));
        Assert.False(check.Reported(ProgramState.Done, At(20)));
        Assert.Equal(Start + Grace, check.DueAt);
        Assert.True(check.Evaluate(At(30)));
        Assert.Equal(ToolsVerdict.Missing, check.Verdict);
        Assert.Null(check.DueAt);
        Assert.False(check.Evaluate(At(330)));
    }

    [Fact]
    public void LateHello_ClearsTheMissingVerdict()
    {
        var check = Eager();
        check.Reported(ProgramState.Done, Start);
        Assert.True(check.Evaluate(At(30)));
        Assert.True(check.Hello());
        Assert.Equal(ToolsVerdict.Connected, check.Verdict);
        // A second hello (another connection of the same server) clears nothing more.
        Assert.False(check.Hello());
        Assert.False(check.Reported(ProgramState.Idle, At(120)));
        Assert.False(check.Evaluate(At(600)));
    }

    [Fact]
    public void StillStarting_NoReport_IsNeverJudged()
    {
        var check = Eager();
        Assert.Null(check.DueAt);
        Assert.False(check.Started);
        Assert.False(check.Evaluate(At(7200)));
        Assert.Equal(ToolsVerdict.Pending, check.Verdict);
    }

    [Fact]
    public void StillStarting_ASignInBeforeReady_StartsNothing()
    {
        var check = Eager();
        Assert.False(check.Reported(ProgramState.Blocked, Start));
        // Working on the way out of a sign-in is not ready yet either.
        Assert.False(check.Reported(ProgramState.Working, At(60)));
        Assert.False(check.Evaluate(At(600)));
        Assert.False(check.Started);
        Assert.True(check.Reported(ProgramState.Idle, At(600)));
        Assert.Equal(At(630), check.DueAt);
    }

    [Fact]
    public void Prompt_PausesTheClock_KeepingTheGraceUsed_AndResumesTheRest()
    {
        var check = Eager();
        check.Reported(ProgramState.Idle, Start);
        // 10 s used, then a trust question: paused, nothing judged however long it waits.
        Assert.True(check.Reported(ProgramState.Blocked, At(10)));
        Assert.Null(check.DueAt);
        Assert.False(check.Running);
        Assert.True(check.Started);
        Assert.False(check.Evaluate(At(900)));
        // Answered at 900 s: the 20 s left run from there.
        Assert.True(check.Reported(ProgramState.Working, At(900)));
        Assert.Equal(At(920), check.DueAt);
        Assert.False(check.Evaluate(At(919)));
        // A second prompt at 915 s keeps 25 s used; ready again at 1000 s leaves 5 s.
        check.Reported(ProgramState.Blocked, At(915));
        Assert.True(check.Reported(ProgramState.Idle, At(1000)));
        Assert.Equal(At(1005), check.DueAt);
        Assert.False(check.Evaluate(At(1004)));
        Assert.True(check.Evaluate(At(1005)));
        Assert.Equal(ToolsVerdict.Missing, check.Verdict);
    }

    [Fact]
    public void Prompt_AHelloWhilePaused_IsConnected()
    {
        var check = Eager();
        check.Reported(ProgramState.Idle, Start);
        check.Reported(ProgramState.Blocked, At(25));
        Assert.False(check.Hello());
        check.Reported(ProgramState.Idle, At(500));
        Assert.False(check.Evaluate(At(600)));
        Assert.Equal(ToolsVerdict.Connected, check.Verdict);
    }

    [Fact]
    public void StillStarting_ErrorAndClearReports_DoNotStartTheClock()
    {
        var check = Eager();
        Assert.False(check.Reported(ProgramState.Error, Start));
        Assert.False(check.Reported(ProgramState.Clear, Start));
        Assert.Null(check.DueAt);
    }

    [Fact]
    public void Lazy_IdleBeforeTheFirstTurn_IsNotJudged_TheClockStartsAtThatTurnsEnd()
    {
        var check = Lazy();
        Assert.False(check.Reported(ProgramState.Idle, Start));
        Assert.False(check.Evaluate(At(3600)));
        Assert.False(check.Reported(ProgramState.Working, At(3600)));
        Assert.Null(check.DueAt);
        Assert.False(check.Started);
        Assert.True(check.Reported(ProgramState.Idle, At(3780)));
        Assert.Equal(At(3810), check.DueAt);
        Assert.True(check.Evaluate(At(3810)));
        Assert.Equal(ToolsVerdict.Missing, check.Verdict);
    }

    [Fact]
    public void Lazy_AHelloDuringTheFirstTurn_IsConnected()
    {
        var check = Lazy();
        check.Reported(ProgramState.Idle, Start);
        check.Reported(ProgramState.Working, At(5));
        Assert.False(check.Hello());
        check.Reported(ProgramState.Idle, At(40));
        Assert.False(check.Evaluate(At(300)));
        Assert.Equal(ToolsVerdict.Connected, check.Verdict);
    }

    [Fact]
    public void Lazy_TheFirstTurnsEndIsLatched_LaterTurnsDoNotResetIt()
    {
        var check = Lazy();
        check.Reported(ProgramState.Working, Start);
        Assert.True(check.Reported(ProgramState.Idle, At(10)));
        Assert.True(check.Started);
        // Turns less than 30 s apart keep the first turn's deadline.
        Assert.False(check.Reported(ProgramState.Working, At(20)));
        Assert.False(check.Reported(ProgramState.Idle, At(28)));
        Assert.False(check.Reported(ProgramState.Working, At(35)));
        Assert.Equal(At(40), check.DueAt);
        Assert.True(check.Evaluate(At(40)));
        Assert.Equal(ToolsVerdict.Missing, check.Verdict);
    }

    [Theory]
    [InlineData("claude", false)]
    [InlineData("codex", false)]
    [InlineData("opencode", true)]
    [InlineData("agy", true)]
    public void For_EachLeadingAgent(string tool, bool lazy)
    {
        var check = TeamToolsCheck.For(tool);
        Assert.Equal(lazy, check.LazyStart);
        Assert.Equal(TeamToolsCheck.DefaultGrace, check.Grace);
        Assert.Equal(ToolsVerdict.Pending, check.Verdict);
    }

    [Fact]
    public void Clock_IsMonotonicAndMovesForward()
    {
        var first = TeamToolsCheck.Clock;
        var second = TeamToolsCheck.Clock;
        Assert.True(second >= first);
        Assert.True(first > TimeSpan.Zero);
    }

    [Fact]
    public void Words_AreSicTermsOwn()
    {
        Assert.Equal("SicTerm tools did not connect in this pane.", TeamToolsCheck.MissingText);
        Assert.DoesNotContain("you", TeamToolsCheck.MissingText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("you", TeamToolsCheck.ConnectedText, StringComparison.OrdinalIgnoreCase);
    }
}
