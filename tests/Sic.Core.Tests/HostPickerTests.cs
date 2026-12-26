using Sic.Core.Agents;
using Sic.Core.Hosts;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What the window says of hosts, what New session offers on each, and what Settings says of a distribution's agents. No distribution is asked anything.</summary>
public sealed class HostPickerTests
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu"), Debian = HostTarget.Wsl("Debian");
    private static readonly AgentDefinition Claude = new("claude", "Claude Code", "claude", [], @"C:\Users\me\.claude");
    private static readonly AgentDefinition Codex = new("codex", "Codex", "codex", [], @"C:\Users\me\.codex");
    private static readonly AgentDefinition LinuxClaude = new("wclaude1", "Claude Code", "/usr/bin/claude", [], "/home/me/.claude", Tool: "claude", Host: Ubuntu);
    private static readonly AgentDefinition LinuxCodex = new("wcodex1", "Codex", "codex", [], "/home/me/.codex", Enabled: null, Tool: "codex", Host: Ubuntu);
    private static readonly AgentDefinition DebianClaude = new("wclaude2", "Claude Code", "/usr/bin/claude", [], "/home/me/.claude", Tool: "claude", Host: Debian);
    private static readonly AgentDefinition[] Agents = [Claude, Codex, LinuxClaude, LinuxCodex, DebianClaude];
    private static readonly IReadOnlyList<HostTarget> Both = [HostTarget.Local, Debian, Ubuntu];

    private static SavedWslHost Saved(string name, bool enabled = true, bool removing = false) =>
        new(name, 1000, "/home/me", "0.9.80", new string('a', 64), Enabled: enabled, Drives: "/mnt", RemovalPending: removing);

    private static string ToolOf(string id) => Agents.FirstOrDefault(agent => agent.Id == id)?.ToolId ?? "shell";

    // --- labels ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void WindowsHasNoBadge()
    {
        Assert.Null(HostLabels.Badge(null));
        Assert.Null(HostLabels.Badge(HostTarget.Local));
        Assert.Equal("Codex", HostLabels.Named("Codex", null));
        Assert.Equal("Codex", HostLabels.Named("Codex", HostTarget.Local));
        foreach (var folder in new[] { null, "", @"C:\Work", @"\\server\share", @"\\wsl.localhost\Ubuntu\home\me", "/home/me", "wsl:" }) Assert.Null(HostLabels.BadgeOf(folder));
    }

    [Fact]
    public void ADistributionIsNamed()
    {
        Assert.Equal("Ubuntu", HostLabels.Badge(Ubuntu));
        Assert.Equal("Ubuntu", HostLabels.BadgeOf(HostPath.KeyOf(Ubuntu, "/home/me/repo")));
        Assert.Equal("Codex · Ubuntu", HostLabels.Named("Codex", Ubuntu));
        Assert.Equal("Runs in Ubuntu", HostLabels.Spoken("Ubuntu"));
    }

    // --- New session -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void WithNoDistributionOn_ThereIsNoChoice()
    {
        Assert.Empty(HostPicker.Choices(null));
        Assert.Empty(HostPicker.Choices([]));
        Assert.Empty(HostPicker.Choices([Saved("Ubuntu", enabled: false), Saved("Debian", removing: true)]));
        // Whatever is left of a distribution in the settings, the dialog is Windows' alone.
        Assert.Equal(HostTarget.Local, HostPicker.Initial([], HostPath.KeyOf(Ubuntu, "/home/me"), LinuxClaude, Ubuntu, LinuxClaude));
        Assert.Equal(["claude", "codex", "shell"], HostPicker.Tiles(HostTarget.Local, Agents, _ => true).Select(tile => tile.Id));
    }

    [Fact]
    public void Choices_AreWindowsThenDistributionsByName()
    {
        Assert.Equal(Both, HostPicker.Choices([Saved("Ubuntu"), Saved("Debian"), Saved("Alpine", enabled: false)]));
        Assert.Equal(["Windows", "Debian", "Ubuntu"], Both.Select(HostPicker.NameOf));
    }

    [Fact]
    public void AFolderOfADistribution_ChoosesIt()
    {
        Assert.Equal(Ubuntu, HostPicker.HostOfFolder(HostPath.KeyOf(Ubuntu, "/home/me"), Both));
        Assert.Equal(Ubuntu, HostPicker.HostOfFolder(@"\\wsl.localhost\Ubuntu\home\me", Both));
        Assert.Equal(Ubuntu, HostPicker.HostOfFolder("//wsl$/Ubuntu/home/me", Both));
        Assert.Null(HostPicker.HostOfFolder(HostPath.KeyOf(Ubuntu, "/home/me"), [HostTarget.Local, Debian]));
        Assert.Null(HostPicker.HostOfFolder(@"C:\Work", Both));
        Assert.Null(HostPicker.HostOfFolder(null, Both));
    }

    [Fact]
    public void Initial_FollowsTheAgentThenTheFolderThenThePaneThenTheLast()
    {
        var folder = HostPath.KeyOf(Ubuntu, "/home/me");
        Assert.Equal(HostTarget.Local, HostPicker.Initial(Both, folder, Claude, Ubuntu, LinuxClaude));
        Assert.Equal(Debian, HostPicker.Initial(Both, folder, DebianClaude, null, null));
        Assert.Equal(Ubuntu, HostPicker.Initial(Both, folder, null, Debian, DebianClaude));
        Assert.Equal(Debian, HostPicker.Initial(Both, @"C:\Work", null, Debian, null));
        Assert.Equal(HostTarget.Local, HostPicker.Initial(Both, @"C:\Work", null, null, LinuxClaude));
        Assert.Equal(Ubuntu, HostPicker.Initial(Both, null, null, null, LinuxClaude));
        Assert.Equal(HostTarget.Local, HostPicker.Initial(Both, null, null, null, null));
    }

    [Fact]
    public void Tiles_AreTheHostsOwnAgentsThatAreOn_ThenItsShell()
    {
        var tiles = HostPicker.Tiles(Ubuntu, Agents, agent => agent.Id != "wclaude1");
        Assert.Equal([new SessionTile("wclaude1", "Claude Code", false), new SessionTile(Ubuntu.ToString(), "WSL shell — Ubuntu", true)], tiles);
        Assert.True(HostTarget.TryParse(tiles[^1].Id, out var host) && host == Ubuntu);
    }

    [Fact]
    public void Chosen_KeepsTheToolAcrossHosts()
    {
        var there = HostPicker.Tiles(Ubuntu, Agents, _ => true);
        Assert.Equal("wclaude1", HostPicker.Chosen(there, "wclaude1", null, ToolOf));
        Assert.Equal("wclaude1", HostPicker.Chosen(there, "claude", "claude", ToolOf));
        Assert.Equal(Ubuntu.ToString(), HostPicker.Chosen(there, "shell", "shell", ToolOf));
        // Codex is not on there, so the first is.
        Assert.Equal("wclaude1", HostPicker.Chosen(there, "codex", "codex", ToolOf));
        Assert.Equal("shell", HostPicker.Chosen(HostPicker.Tiles(HostTarget.Local, [], _ => true), "claude", "claude", ToolOf));
    }

    [Theory]
    [InlineData("/home/me/repo/", "/home/me/repo")]
    [InlineData("~", "/home/me")]
    [InlineData("~/repo", "/home/me/repo")]
    [InlineData(@"C:\Work\repo", "/mnt/c/Work/repo")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me\repo", "/home/me/repo")]
    [InlineData("//wsl.localhost/Ubuntu/home/me/repo", "/home/me/repo")]
    [InlineData(" //wsl$/Ubuntu/home/me/repo/ ", "/home/me/repo")]
    [InlineData("//wsl.localhost/Ubuntu", "/")]
    [InlineData("//wsl.localhost/Debian/home/me", null)]
    [InlineData("//wsl.localhost", null)]
    [InlineData("//wsl.localhostess/home", "/wsl.localhostess/home")]
    [InlineData(@"\\wsl.localhost\Debian\home\me", null)]
    [InlineData("repo", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void FolderOn_IsAsTheDistributionWritesIt(string? text, string? expected) => Assert.Equal(expected, HostPicker.FolderOn(Saved("Ubuntu"), text));

    [Fact]
    public void FolderOn_TakesTheDistributionsOwnKeysAlone()
    {
        Assert.Equal("/home/me/repo", HostPicker.FolderOn(Saved("Ubuntu"), HostPath.KeyOf(Ubuntu, "/home/me/repo")));
        Assert.Null(HostPicker.FolderOn(Saved("Ubuntu"), HostPath.KeyOf(Debian, "/home/me/repo")));
        // One without the Windows drives has no place for a Windows folder.
        Assert.Null(HostPicker.FolderOn(Saved("Ubuntu") with { Drives = null }, @"C:\Work"));
    }

    // --- Settings --------------------------------------------------------------------------------------------------------------

    private static AgentProbeReport Report(string claude, string codex) =>
        new([new("claude", claude, "/home/me/.claude", claude == AgentProbeResult.Found ? "/usr/bin/claude" : null), new("codex", codex, "/home/me/.codex")]);

    [Fact]
    public void Summary_BeforeALook_SaysNothingOfWhatIsMissing()
    {
        Assert.Equal(new WslAgentSummary("Agents not checked yet", null), WslAgentSummary.Of(Ubuntu, [Claude, DebianClaude], null));
        Assert.Equal(new WslAgentSummary("1 Linux agent: Claude Code", null), WslAgentSummary.Of(Ubuntu, Agents, null));
    }

    [Fact]
    public void Summary_AfterALook_SaysWhatIsWindowsOrMissing()
    {
        Assert.Equal(new WslAgentSummary("1 Linux agent: Claude Code", "Windows only: Codex"), WslAgentSummary.Of(Ubuntu, Agents, Report(AgentProbeResult.Found, AgentProbeResult.WindowsOnly)));
        Assert.Equal(new WslAgentSummary("No Linux agents found", "Windows only: Codex · Not installed: Claude Code"),
            WslAgentSummary.Of(Ubuntu, Agents, Report(AgentProbeResult.Missing, AgentProbeResult.WindowsOnly)));
        var codex = LinuxCodex with { Executable = "/usr/bin/codex", Enabled = true };
        Assert.Equal(new WslAgentSummary("2 Linux agents: Claude Code, Codex", null), WslAgentSummary.Of(Ubuntu, [LinuxClaude, codex], Report(AgentProbeResult.Found, AgentProbeResult.Found)));
    }

    [Fact]
    public void IsDetected_GoesByTheLookThenByWhatWasSaved()
    {
        Assert.True(WslAgentSummary.IsDetected(LinuxClaude, null));
        Assert.False(WslAgentSummary.IsDetected(LinuxCodex, null));
        Assert.False(WslAgentSummary.IsDetected(LinuxClaude, Report(AgentProbeResult.Missing, AgentProbeResult.Missing)));
    }
}
