using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What a terminal under another view of its pane still lets through.</summary>
public sealed class CoveredInputTests
{
    [Theory]
    [InlineData("pointer-down")]
    [InlineData("program-click")]
    [InlineData("link")]
    [InlineData("drop")]
    [InlineData("contextmenu")]
    [InlineData("shortcut")]
    [InlineData("too-large")]
    [InlineData("focus-input")]
    public void NothingTheUserDidCounts(string type) => Assert.False(CoveredInput.Counts(type, fromUser: false) || CoveredInput.Counts(type, fromUser: true));

    /// <summary>A program that asked where the cursor is waits for the answer, whatever lies over it.</summary>
    [Fact]
    public void AnInputCountsWhenTheTerminalMadeItAndNotTheUser()
    {
        Assert.True(CoveredInput.Counts("input", fromUser: false));
        Assert.False(CoveredInput.Counts("input", fromUser: true));
    }

    /// <summary>The page goes on: it draws, acknowledges, tells its size and whether it works, and what the program copies.</summary>
    [Theory]
    [InlineData("ready")]
    [InlineData("output-ack")]
    [InlineData("visibility")]
    [InlineData("resize")]
    [InlineData("activity")]
    [InlineData("screen")]
    [InlineData("program-copy")]
    [InlineData("insert-result")]
    [InlineData("renderer-error")]
    [InlineData(null)]
    public void WhatThePageSaysOfItselfCounts(string? type) => Assert.True(CoveredInput.Counts(type, fromUser: true) && CoveredInput.Counts(type, fromUser: false));

    /// <summary>The app's part, which only its window shows (CheckViewFlipsAsync in the smoke run).</summary>
    [Fact]
    public void TheTerminalAsksBeforeItTakesAMessage_AndOnceADropWasRead()
    {
        var terminal = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "TerminalView.cs")).ReplaceLineEndings("\n");
        Assert.InRange(terminal.IndexOf("if (_covered && !CoveredInput.Counts(", StringComparison.Ordinal), 0, terminal.IndexOf("            switch (type)", StringComparison.Ordinal));
        Assert.Contains("if (dropped.Length > 0 && !_covered) Dropped?.Invoke(dropped, asked);", terminal);
        // Text the host puts in is asked about as it begins, as the page judges it, and off the window's thread right before it is written.
        Assert.Contains("private volatile bool _covered;", terminal);
        Assert.Contains("private bool TakesInsert => !_covered && ", terminal);
        Assert.Contains("run.Watch?.Standing(given, () => !_covered && current())", terminal);
        // Both ways the uppermost view changes move the keyboard alike.
        var host = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "Sessions", "PaneViewHost.cs"));
        Assert.Equal(3, host.Split("Rearrange(uncovered => _layers.").Length - 1);
    }
}
