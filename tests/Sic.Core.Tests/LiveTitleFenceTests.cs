using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class LiveTitleFenceTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("claude", true)]
    [InlineData("codex", true)]
    [InlineData("opencode", true)]
    [InlineData("agy", true)]
    [InlineData("shell", false)]
    [InlineData("my-custom-agent", false)]
    public void OnlyTheAgentsListen(string agent, bool enabled)
    {
        var fence = new LiveTitleFence(agent);
        Assert.Equal(enabled, fence.Enabled);
        fence.Offer("Refactor the parser", Start);
        Assert.Equal(enabled, fence.Advance(Start + LiveTitleFence.StabilityDelay));
        Assert.Equal(enabled ? "Refactor the parser" : null, fence.Adopted);
    }

    [Theory]
    [InlineData("✳ Refactor the parser", "Refactor the parser")]
    [InlineData("⠋ Refactor the parser", "Refactor the parser")]
    [InlineData("⣾⣽ Refactor the parser  ", "Refactor the parser")]
    [InlineData("• ● ◐ Fix login", "Fix login")]
    [InlineData("⏳ Fix login", "Fix login")]
    [InlineData("▶ Fix login", "Fix login")]
    [InlineData("  Plain title ", "Plain title")]
    [InlineData("Fix C:\\temp handling", "Fix C:\\temp handling")]
    public void SpinnersAndStatusGlyphsAreTakenOff(string raw, string expected) => Assert.Equal(expected, LiveTitleFence.Clean(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("✳")]
    [InlineData("ab")]
    [InlineData("✳ ok")]
    [InlineData("Claude Code")]
    [InlineData("✳ Claude Code")]
    [InlineData("codex")]
    [InlineData("OpenCode")]
    [InlineData("Antigravity")]
    [InlineData("PowerShell")]
    [InlineData("pwsh")]
    [InlineData("Terminal")]
    [InlineData("cmd")]
    [InlineData(@"C:\Batch\Repos\personal\sicterm")]
    [InlineData("C:/Batch/Repos")]
    [InlineData(@"\\server\share")]
    [InlineData("/home/chris/repo")]
    [InlineData("~/repo")]
    [InlineData("Working")]
    [InlineData("Working…")]
    [InlineData("✳ Working...")]
    [InlineData("Thinking")]
    [InlineData("Idle")]
    [InlineData("Ready")]
    [InlineData("Needs you")]
    public void TitlesThatSayNothingOfTheConversationAreRefused(string? raw) => Assert.Null(LiveTitleFence.Clean(raw));

    [Fact]
    public void ATitleIsAdoptedOnlyOnceItHasStoodForTheDelay()
    {
        var fence = new LiveTitleFence("claude");
        fence.Offer("✳ Draft the release notes", Start);
        Assert.Equal("Draft the release notes", fence.Candidate);
        Assert.False(fence.Advance(Start + TimeSpan.FromSeconds(1)));
        Assert.Null(fence.Adopted);
        // The spinner turning sets the same title again: the wait goes on from the first setting.
        fence.Offer("✶ Draft the release notes", Start + TimeSpan.FromSeconds(2));
        Assert.True(fence.Advance(Start + LiveTitleFence.StabilityDelay));
        Assert.Equal("Draft the release notes", fence.Adopted);
        // Adopted already: nothing changes.
        Assert.False(fence.Advance(Start + TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void AFlickeringTitleNeverShows_AndANewOneWaitsItsOwnDelay()
    {
        var fence = new LiveTitleFence("codex");
        fence.Offer("Plan the migration", Start);
        fence.Offer("Plan the rollout", Start + TimeSpan.FromSeconds(2));
        Assert.False(fence.Advance(Start + TimeSpan.FromSeconds(4)));
        Assert.Null(fence.Adopted);
        Assert.True(fence.Advance(Start + TimeSpan.FromSeconds(5)));
        Assert.Equal("Plan the rollout", fence.Adopted);
        // A later title replaces the adopted one only after its own delay.
        fence.Offer("Ship the rollout", Start + TimeSpan.FromSeconds(6));
        Assert.False(fence.Advance(Start + TimeSpan.FromSeconds(8)));
        Assert.Equal("Plan the rollout", fence.Adopted);
        Assert.True(fence.Advance(Start + TimeSpan.FromSeconds(9)));
        Assert.Equal("Ship the rollout", fence.Adopted);
    }

    [Fact]
    public void ARefusedTitleLeavesTheCandidateAndItsWaitAlone()
    {
        var fence = new LiveTitleFence("opencode");
        fence.Offer("Index the catalog", Start);
        fence.Offer("Working…", Start + TimeSpan.FromSeconds(1));
        fence.Offer("OpenCode", Start + TimeSpan.FromSeconds(2));
        Assert.Equal("Index the catalog", fence.Candidate);
        Assert.True(fence.Advance(Start + LiveTitleFence.StabilityDelay));
        Assert.Equal("Index the catalog", fence.Adopted);
    }

    [Fact]
    public void ResetForgetsEveryTitle()
    {
        var fence = new LiveTitleFence("claude");
        fence.Offer("Summarize the inbox", Start);
        fence.Advance(Start + LiveTitleFence.StabilityDelay);
        fence.Reset();
        Assert.Null(fence.Adopted);
        Assert.Null(fence.Candidate);
        Assert.False(fence.Advance(Start + TimeSpan.FromMinutes(1)));
    }
}
