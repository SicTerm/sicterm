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
    [InlineData("solid", 70, 100)]
    [InlineData("frosted", 70, 70)]
    [InlineData("clear", 70, 70)]
    [InlineData("clear", 5, 20)]
    [InlineData("glass", 70, 100)]
    [InlineData(null, 70, 100)]
    public void TheTerminalsAreSolidUnderTheSolidChrome_AndAtTheSavedShareOtherwise(string? chrome, int percent, int expected) =>
        Assert.Equal(expected, TerminalOpacity.Effective(chrome, percent));

    [Fact]
    public void TheBarsDefaultToTheShareTheyAlwaysHad_AndThePanelStaysMoreSolid()
    {
        Assert.Equal(0.55, BarOpacity.RailAlpha(BarOpacity.Default), 6);
        Assert.Equal(0.72, BarOpacity.PanelAlpha(BarOpacity.Default), 6);
        Assert.Equal(1.0, BarOpacity.PanelAlpha(100), 6);
        Assert.Equal(0.3, BarOpacity.RailAlpha(10), 6);
        Assert.True(BarOpacity.PanelAlpha(30) > BarOpacity.RailAlpha(30));
        Assert.Equal(100, BarOpacity.Clamp(140));
    }

    [Fact]
    public void AnOldWindowOpacityBecomesTheClearChromeWithBothSharesAtIt_Once()
    {
        var preferences = new Sic.Core.State.AppPreferences { Chrome = "solid", WindowOpacity = 80 };
        preferences.FoldWindowOpacity();
        Assert.Equal(("clear", 80, 80, (int?)null), (preferences.Chrome, preferences.TerminalOpacity, preferences.BarOpacity, preferences.WindowOpacity));
        preferences.Chrome = "solid";
        preferences.FoldWindowOpacity();
        Assert.Equal("solid", preferences.Chrome);
    }

    [Fact]
    public void AnOldWindowOpacityOverAFrostedChromeKeepsTheChrome_AndLowersOnlyWhatWasMoreSolid()
    {
        var preferences = new Sic.Core.State.AppPreferences { Chrome = "frosted", WindowOpacity = 70, TerminalOpacity = 50 };
        preferences.FoldWindowOpacity();
        Assert.Equal(("frosted", 50, 55), (preferences.Chrome, preferences.TerminalOpacity, preferences.BarOpacity));
    }

    [Fact]
    public void ASolidOldWindowOpacityChangesNothing()
    {
        var preferences = new Sic.Core.State.AppPreferences { Chrome = "solid", WindowOpacity = 100 };
        preferences.FoldWindowOpacity();
        Assert.Equal(("solid", 100, 55, (int?)null), (preferences.Chrome, preferences.TerminalOpacity, preferences.BarOpacity, preferences.WindowOpacity));
    }
}
