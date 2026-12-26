using Sic.Core.Sessions;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>New session's line over Start says what Start will do, or why it will do nothing.</summary>
public sealed class LaunchSummaryTests
{
    private static readonly LaunchPlan Plain = new("Codex", @"C:\Repos\sicterm", LaunchFolder.Stands);

    [Fact]
    public void ItNamesTheAgentTheFolderAndTheHost()
    {
        Assert.Equal("Start Codex in sicterm", LaunchSummary.Of(Plain));
        Assert.Equal("Start Codex in sicterm on Windows", LaunchSummary.Of(Plain with { Host = "Windows" }));
        Assert.Equal("Start Codex in sicterm on Ubuntu", LaunchSummary.Of(Plain with { Folder = "/home/ann/sicterm/", Host = "Ubuntu" }));
        Assert.Equal("Start PowerShell in sicterm, to the right of “Search page”", LaunchSummary.Of(Plain with { Name = "PowerShell", Beside = "Search page" }));
        Assert.Equal("Start Codex in sicterm, below “Search page”", LaunchSummary.Of(Plain with { Beside = "Search page", Below = true }));
    }

    [Fact]
    public void WhatIsNotCertainIsSaidToBeSo()
    {
        // An agent not found is tried all the same.
        Assert.Equal("Try Codex in sicterm · not detected so far", LaunchSummary.Of(Plain with { Detected = false }));
        Assert.Equal("Start Codex in sicterm, after a question about adding the folder", LaunchSummary.Of(Plain with { Asks = true }));
        Assert.Equal("Start Codex in app on Ubuntu, if that folder exists there", LaunchSummary.Of(Plain with { Folder = "/srv/app", Host = "Ubuntu", State = LaunchFolder.Unseen }));
        Assert.Equal("Start Codex in app, if that folder exists", LaunchSummary.Of(Plain with { Folder = @"\\wsl.localhost\Ubuntu\srv\app", State = LaunchFolder.Unchecked }));
        Assert.Equal("Looking for the folder…", LaunchSummary.Of(Plain with { State = LaunchFolder.Looking }));
    }

    [Theory]
    [InlineData(LaunchFolder.Missing, null, "Nothing starts: the folder does not exist")]
    [InlineData(LaunchFolder.NoPath, null, "Nothing starts without a full folder path")]
    [InlineData(LaunchFolder.Stands, 16, "Nothing starts: 16 sessions are running, which is the limit")]
    [InlineData(LaunchFolder.Missing, 16, "Nothing starts: 16 sessions are running, which is the limit")]
    public void ItPromisesNothingWhenNothingWouldStart(LaunchFolder state, int? limit, string line)
    {
        // Whatever else is chosen, a line about a start that will not happen would be untrue.
        foreach (var plan in new[] { Plain, Plain with { Detected = false }, Plain with { Asks = true, Host = "Ubuntu" }, Plain with { Beside = "Search page" } })
            Assert.Equal(line, LaunchSummary.Of(plan with { State = state, Limit = limit }));
    }

    [Theory]
    [InlineData(@"C:\Repos\sicterm\", "sicterm")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"\\server\share\work", "work")]
    [InlineData("/", "/")]
    [InlineData("~", "~")]
    [InlineData("/home/ann", "ann")]
    [InlineData(" C:/Repos/Field Guide ", "Field Guide")]
    public void AFolderGoesByItsOwnName(string path, string name) => Assert.Equal(name, LaunchSummary.FolderName(path));
}
