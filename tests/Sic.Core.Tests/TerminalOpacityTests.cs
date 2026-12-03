using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TerminalOpacityTests
{
    [Theory]
    [InlineData(100, 100)]
    [InlineData(70, 70)]
    [InlineData(20, 20)]
    [InlineData(5, 20)]
    [InlineData(0, 20)]
    [InlineData(-40, 20)]
    [InlineData(150, 100)]
    public void APercentOutOfRangeIsBroughtIntoIt(int percent, int expected) => Assert.Equal(expected, TerminalOpacity.Clamp(percent));

    [Fact]
    public void OnlyBelowAHundredIsSeeThrough_AndTheAlphaIsTheShare()
    {
        Assert.False(TerminalOpacity.SeeThrough(100));
        Assert.False(TerminalOpacity.SeeThrough(120));
        Assert.True(TerminalOpacity.SeeThrough(99));
        Assert.True(TerminalOpacity.SeeThrough(0));
        Assert.Equal(1.0, TerminalOpacity.Alpha(100));
        Assert.Equal(0.7, TerminalOpacity.Alpha(70), 6);
        Assert.Equal(0.2, TerminalOpacity.Alpha(3), 6);
    }

    [Theory]
    [InlineData("solid", 100, "solid")]
    [InlineData("solid", 70, "clear")]
    [InlineData("frosted", 100, "frosted")]
    [InlineData("frosted", 70, "frosted")]
    [InlineData("clear", 100, "clear")]
    [InlineData("clear", 70, "clear")]
    [InlineData("glass", 70, "clear")]
    [InlineData(null, 100, "solid")]
    public void SeeThroughTerminalsUnderASolidChromeTakeTheClearBackdrop_OtherwiseTheChromeKeepsItsOwn(string? chrome, int percent, string expected) =>
        Assert.Equal(expected, TerminalOpacity.Backdrop(chrome, percent));
}
