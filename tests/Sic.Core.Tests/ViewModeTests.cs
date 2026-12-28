using Sic.Core.Sessions.Runtime;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ViewModeTests
{
    [Theory]
    [InlineData("App", ViewMode.App)]
    [InlineData("app", ViewMode.App)]
    [InlineData(" APP ", ViewMode.App)]
    [InlineData("Terminal", ViewMode.Terminal)]
    [InlineData("terminal", ViewMode.Terminal)]
    [InlineData(null, ViewMode.Terminal)]
    [InlineData("", ViewMode.Terminal)]
    [InlineData("  ", ViewMode.Terminal)]
    // One a newer SicTerm saved, and numbers, which Enum.Parse would take for a view.
    [InlineData("Split", ViewMode.Terminal)]
    [InlineData("1", ViewMode.Terminal)]
    [InlineData("App, Terminal", ViewMode.Terminal)]
    public void WhatIsNotKnownToBeTheAppViewIsATerminal(string? saved, ViewMode expected) => Assert.Equal(expected, ViewModes.Parse(saved));

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    [InlineData("grok")]
    [InlineData("opencode")]
    public void AnAgentsPaneHasTheViewThatWasAskedFor(string tool)
    {
        Assert.Equal(ViewMode.App, ViewModes.Normalize(ViewMode.App, tool));
        Assert.Equal(ViewMode.App, ViewModes.Normalize("app", tool));
        Assert.Equal(ViewMode.Terminal, ViewModes.Normalize(ViewMode.Terminal, tool));
        Assert.Equal(ViewMode.Terminal, ViewModes.Normalize((string?)null, tool));
    }

    [Theory]
    [InlineData("shell")]
    [InlineData("Shell")]
    [InlineData("powershell")]
    [InlineData("PowerShell")]
    [InlineData(" shell ")]
    [InlineData("")]
    [InlineData(null)]
    public void AShellIsAlwaysATerminal(string? tool)
    {
        Assert.Equal(ViewMode.Terminal, ViewModes.Normalize(ViewMode.App, tool));
        Assert.Equal(ViewMode.Terminal, ViewModes.Normalize("App", tool));
    }

    [Fact]
    public void AValueThatIsNoViewIsATerminalAndSoIsAPaneThatSaysNothing()
    {
        Assert.Equal(ViewMode.Terminal, ViewModes.Normalize((ViewMode)7, "claude"));
        Assert.Equal(ViewMode.Terminal, default(ViewMode));
    }
}
