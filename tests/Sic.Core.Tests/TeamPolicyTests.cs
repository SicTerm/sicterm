using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamPolicyTests
{
    private static readonly TeamLimits Limits = new(RunningChildren: 4, SpawnsPerHour: 12, PanesRunning: 32);
    private static readonly TeamProfile Ask = new("claude-ask", "Claude Code · Ask", "claude", ["--permission-mode", "default"], "Ask", true);
    private static readonly TeamCaller Lead = new("lead", "claude", IsChild: false, DirectOn: true, Confirmed: true);
    private const string Folder = @"C:\Repos\sicterm";

    private static SpawnFacts Facts(TeamProfile? profile = null, string folder = Folder, int running = 0, int lastHour = 0, int panes = 3, bool agentOn = true, string? tool = null) =>
        new(profile ?? Ask, agentOn, folder, [Folder, @"D:\Work\shared"], running, lastHour, panes, tool);

    [Fact]
    public void Spawn_AllowedForAConfirmedLeadInItsOwnFolder() =>
        Assert.True(TeamPolicy.Spawn(true, Limits, Lead, Facts()).Allowed);

    [Fact]
    public void Spawn_FirstTimeNeedsTheUsersYes()
    {
        var decision = TeamPolicy.Spawn(true, Limits, Lead with { Confirmed = false }, Facts());
        Assert.True(decision.Allowed);
        Assert.True(decision.NeedsConfirmation);
    }

    [Fact]
    public void Spawn_RefusedWhileTheSettingIsOff_BeforeAnythingElse()
    {
        // Even a caller that is no lead at all hears about the setting first: it is the one switch that turns everything on.
        var decision = TeamPolicy.Spawn(false, Limits, Lead with { Tool = "shell", DirectOn = false }, Facts(profile: null));
        Assert.Equal(TeamRefusal.DirectionDisabled, decision.Reason);
    }

    [Fact]
    public void Spawn_RefusedWithDirectOffInThePaneHeader() =>
        Assert.Equal(TeamRefusal.DirectOff, TeamPolicy.Spawn(true, Limits, Lead with { DirectOn = false }, Facts()).Reason);

    [Theory]
    [InlineData("shell")]
    [InlineData("hermes")]
    [InlineData("unknown")]
    public void Spawn_RefusedFromAPaneThatCannotLead(string tool) =>
        Assert.Equal(TeamRefusal.NotALead, TeamPolicy.Spawn(true, Limits, Lead with { Tool = tool }, Facts()).Reason);

    [Fact]
    public void Spawn_RefusedFromASubAgent_NoGrandchildren() =>
        Assert.Equal(TeamRefusal.NotALead, TeamPolicy.Spawn(true, Limits, Lead with { IsChild = true }, Facts()).Reason);

    [Fact]
    public void Spawn_RefusedForAnUnknownProfile() =>
        Assert.Equal(TeamRefusal.UnknownProfile, TeamPolicy.Spawn(true, Limits, Lead, new SpawnFacts(null, true, Folder, [Folder], 0, 0, 1)).Reason);

    [Fact]
    public void Spawn_RefusedForAManualOnlyProfile() =>
        Assert.Equal(TeamRefusal.ProfileManualOnly, TeamPolicy.Spawn(true, Limits, Lead, Facts(Ask with { AllowSpawn = false })).Reason);

    [Fact]
    public void Spawn_RefusedWhenTheProfilesAgentIsOff() =>
        Assert.Equal(TeamRefusal.AgentOff, TeamPolicy.Spawn(true, Limits, Lead, Facts(agentOn: false)).Reason);

    [Theory]
    [InlineData("shell")]
    [InlineData("copilot")]
    public void Spawn_RefusedForAnAgentThatCannotBeASubAgentYet(string agent) =>
        Assert.Equal(TeamRefusal.ToolUnsupported, TeamPolicy.Spawn(true, Limits, Lead, Facts(Ask with { Agent = agent })).Reason);

    [Fact]
    public void Spawn_GoesByTheToolOfTheProfilesAgent()
    {
        // A definition under another id that starts Claude Code can be a sub-agent; one whose tool SicTerm does not know cannot.
        Assert.True(TeamPolicy.Spawn(true, Limits, Lead, Facts(Ask with { Agent = "fable" }, tool: "claude")).Allowed);
        Assert.Equal(TeamRefusal.ToolUnsupported, TeamPolicy.Spawn(true, Limits, Lead, Facts(Ask with { Agent = "claude" }, tool: "copilot")).Reason);
    }

    [Theory]
    [InlineData(@"C:\Repos\sicterm", true)]
    [InlineData(@"C:\Repos\sicterm\", true)]
    [InlineData(@"c:\repos\SICTERM\src", true)]
    [InlineData(@"D:\Work\shared\deep\er", true)]
    [InlineData(@"C:\Repos\sicterm-other", false)]
    [InlineData(@"C:\Repos", false)]
    [InlineData(@"C:\Repos\sicterm\..\secrets", false)]
    [InlineData(@"relative\path", false)]
    [InlineData(@"\\server\share", false)]
    [InlineData("", false)]
    public void Spawn_FolderMustBeTheLeadsOrItsWorkspaces(string folder, bool allowed)
    {
        var decision = TeamPolicy.Spawn(true, Limits, Lead, Facts(folder: folder));
        Assert.Equal(allowed, decision.Allowed);
        if (!allowed) Assert.Equal(TeamRefusal.FolderNotAllowed, decision.Reason);
    }

    [Fact]
    public void FolderAllowed_ADriveRootAdmitsWhatIsOnIt() =>
        Assert.True(TeamPolicy.FolderAllowed(@"C:\anything", [@"C:\"]));

    [Fact]
    public void Spawn_OnlyRunningSubAgentsCountTowardTheCap()
    {
        Assert.True(TeamPolicy.Spawn(true, Limits, Lead, Facts(running: 3)).Allowed);
        Assert.Equal(TeamRefusal.RunningLimit, TeamPolicy.Spawn(true, Limits, Lead, Facts(running: 4)).Reason);
    }

    [Fact]
    public void Spawn_RefusedPastTheHourlyCap() =>
        Assert.Equal(TeamRefusal.HourlyLimit, TeamPolicy.Spawn(true, Limits, Lead, Facts(lastHour: 12)).Reason);

    [Fact]
    public void Spawn_RefusedAtTheWorkspacesPaneLimit() =>
        Assert.Equal(TeamRefusal.PaneLimit, TeamPolicy.Spawn(true, Limits, Lead, Facts(panes: 32)).Reason);

    private static ChildFacts Child(ChildState state = ChildState.Idle, ChildControl control = ChildControl.Lead, string lead = "lead") => new("child", lead, state, control);

    [Fact]
    public void Send_AllowedToAnIdleChildTheLeadDrives() => Assert.True(TeamPolicy.Send(true, Lead, Child()).Allowed);

    [Theory]
    [InlineData(ChildState.Working, TeamRefusal.Busy)]
    [InlineData(ChildState.Starting, TeamRefusal.Busy)]
    [InlineData(ChildState.Blocked, TeamRefusal.Blocked)]
    [InlineData(ChildState.Exited, TeamRefusal.Exited)]
    public void Send_RefusedUnlessTheChildIsIdle(ChildState state, string reason) =>
        Assert.Equal(reason, TeamPolicy.Send(true, Lead, Child(state)).Reason);

    [Fact]
    public void Send_AndClose_RefusedWhileTheUserHasControl()
    {
        Assert.Equal(TeamRefusal.TakenOver, TeamPolicy.Send(true, Lead, Child(control: ChildControl.User)).Reason);
        Assert.Equal(TeamRefusal.TakenOver, TeamPolicy.Close(true, Lead, Child(control: ChildControl.User)).Reason);
        // Watching is still the lead's: wait and read tell it what happened.
        Assert.True(TeamPolicy.Observe(true, Lead, Child(control: ChildControl.User)).Allowed);
    }

    [Fact]
    public void EveryTargetCall_OnlyTheLeadsOwnChildren()
    {
        var other = Child(lead: "someone-else");
        Assert.Equal(TeamRefusal.NotYourPane, TeamPolicy.Send(true, Lead, other).Reason);
        Assert.Equal(TeamRefusal.NotYourPane, TeamPolicy.Close(true, Lead, other).Reason);
        Assert.Equal(TeamRefusal.NotYourPane, TeamPolicy.Observe(true, Lead, other).Reason);
        // A pane that is not a sub-agent at all (a shell, a pane the user opened) has no lead, so it is no one's.
        Assert.Equal(TeamRefusal.NotYourPane, TeamPolicy.Send(true, Lead, new ChildFacts("shell", null, ChildState.Idle, ChildControl.Lead)).Reason);
        Assert.Equal(TeamRefusal.UnknownPane, TeamPolicy.Close(true, Lead, null).Reason);
    }

    [Fact]
    public void Close_AllowedOnAFinishedOrWorkingChildTheLeadDrives()
    {
        Assert.True(TeamPolicy.Close(true, Lead, Child(ChildState.Working)).Allowed);
        Assert.True(TeamPolicy.Close(true, Lead, Child(ChildState.Exited)).Allowed);
    }

    [Fact]
    public void TargetCalls_StopWhenTheSettingOrDirectGoesOff()
    {
        Assert.Equal(TeamRefusal.DirectionDisabled, TeamPolicy.Observe(false, Lead, Child()).Reason);
        Assert.Equal(TeamRefusal.DirectOff, TeamPolicy.Send(true, Lead with { DirectOn = false }, Child()).Reason);
    }

    [Fact]
    public void Profiles_DefaultsLetAgentsStartOnlyTheOnesThatAsk()
    {
        var defaults = TeamProfiles.Defaults();
        Assert.All(defaults, profile => Assert.Equal(profile.PermissionMode == "Ask", profile.AllowSpawn));
        Assert.Contains(defaults, profile => profile.Agent == "claude" && profile.AllowSpawn);
        Assert.Contains(defaults, profile => profile.Agent == "codex" && profile.AllowSpawn);
        // OpenCode, with or without --auto, and Hermes's smart approvals pass actions without the user: Manual only until turned on.
        Assert.All(defaults.Where(profile => profile.Agent is "opencode" or "hermes"), profile => Assert.False(profile.AllowSpawn, profile.Id));
        Assert.Equal(["--auto"], defaults.Single(profile => profile.Id == "opencode-auto").Arguments);
        // Claude Code's Auto-edit is acceptEdits (edits approved, commands asked), Manual only until turned on.
        var autoEdit = defaults.Single(profile => profile.Id == "claude-auto-edit");
        Assert.Equal(("claude", "Claude Code · Auto-edit", "Auto-edit", false), (autoEdit.Agent, autoEdit.Name, autoEdit.PermissionMode, autoEdit.AllowSpawn));
        Assert.Equal(["--permission-mode", "acceptEdits"], autoEdit.Arguments);
        Assert.All(defaults, profile => Assert.True(AgentAdapters.Of(profile.Agent).CanBeChild, profile.Id));
    }

    [Fact]
    public void Profiles_MergeKeepsTheUsersAndDropsTheMalformed()
    {
        var saved = new[]
        {
            new TeamProfile("claude-ask", "Mine", "claude", ["--model", "claude-fable-5-2"], "Ask", false),
            new TeamProfile("Bad Id", "x", "claude", [], "Ask", true),
            new TeamProfile("no-agent", "x", "", [], "Ask", true),
            new TeamProfile("claude-ask", "Repeat", "claude", [], "Ask", true),
            new TeamProfile("fable", "Fable reviewer", "claude", ["--model", "claude-fable-5-2"], "Ask", true)
        };
        var merged = TeamProfiles.Merge(saved);
        Assert.Equal("Mine", merged.Single(profile => profile.Id == "claude-ask").Name);
        Assert.False(merged.Single(profile => profile.Id == "claude-ask").AllowSpawn);
        Assert.DoesNotContain(merged, profile => profile.Id is "Bad Id" or "no-agent");
        Assert.Equal("claude-fable-5-2", merged.Single(profile => profile.Id == "fable").Model);
        Assert.Contains(merged, profile => profile.Id == "codex-ask");
        Assert.Equal(TeamProfiles.Defaults().Count, TeamProfiles.Merge(null).Count);
    }

    [Fact]
    public void Profiles_LabelNamesTheModeOnce()
    {
        Assert.Equal(["Claude Code · Ask", "Claude Code · Auto-edit", "Codex · Ask", "Codex · Auto-edit", "Antigravity · Auto", "OpenCode · Default", "OpenCode · Auto", "Hermes · Smart approvals"],
            TeamProfiles.Defaults().Select(profile => profile.Label));
        Assert.Equal("Fable reviewer · Ask · claude-fable-5-2", new TeamProfile("fable", "Fable reviewer", "claude", ["--model", "claude-fable-5-2"], "Ask", true).Label);
        Assert.Equal("Quiet", new TeamProfile("quiet", "Quiet", "claude", [], "", true).Label);
    }
}
