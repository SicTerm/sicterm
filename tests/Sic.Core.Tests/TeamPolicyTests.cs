using System.Diagnostics;
using Sic.Core.Agents;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamPolicyTests
{
    private static readonly TeamLimits Limits = new(RunningChildren: 4, SpawnsPerHour: 12, PanesRunning: 32);
    private static readonly TeamProfile Ask = new("claude-ask", "Claude Code · Ask", "claude", ["--permission-mode", "default"], "Ask", true);
    private static readonly TeamCaller Lead = new("lead", "claude", IsChild: false, DirectOn: true);
    private static readonly string Folder = AppContext.BaseDirectory;

    private static SpawnFacts Facts(TeamProfile? profile = null, string? folder = null, int running = 0, int lastHour = 0, int panes = 3, bool agentOn = true, string? tool = null) =>
        new(profile ?? Ask, agentOn, folder ?? Folder, [Folder, Path.GetTempPath()], running, lastHour, panes, tool);

    [Fact]
    public void Spawn_AllowedForALeadInItsOwnFolder() =>
        Assert.True(TeamPolicy.Spawn(true, Limits, Lead, Facts()).Allowed);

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
    [InlineData("grok")]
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
    public void Spawn_UserApprovedLiftsManualOnlyAlone()
    {
        // A ceiling just saved as the default may have turned the request's switch off; that alone gives way, nothing else.
        var manual = Ask with { Id = "claude-auto", AllowSpawn = false };
        Assert.True(TeamPolicy.Spawn(true, Limits, Lead, Facts(manual) with { UserApproved = true }).Allowed);
        Assert.Equal(TeamRefusal.DirectOff, TeamPolicy.Spawn(true, Limits, Lead with { DirectOn = false }, Facts(manual) with { UserApproved = true }).Reason);
        Assert.Equal(TeamRefusal.DirectionDisabled, TeamPolicy.Spawn(false, Limits, Lead, Facts(manual) with { UserApproved = true }).Reason);
        Assert.Equal(TeamRefusal.AgentOff, TeamPolicy.Spawn(true, Limits, Lead, Facts(manual, agentOn: false) with { UserApproved = true }).Reason);
        Assert.Equal(TeamRefusal.ToolUnsupported, TeamPolicy.Spawn(true, Limits, Lead, Facts(manual with { Agent = "copilot" }) with { UserApproved = true }).Reason);
        Assert.Equal(TeamRefusal.FolderNotAllowed, TeamPolicy.Spawn(true, Limits, Lead, Facts(manual, folder: @"C:\Elsewhere") with { UserApproved = true }).Reason);
        Assert.Equal(TeamRefusal.RunningLimit, TeamPolicy.Spawn(true, Limits, Lead, Facts(manual, running: 4) with { UserApproved = true }).Reason);
        Assert.Equal(TeamRefusal.HourlyLimit, TeamPolicy.Spawn(true, Limits, Lead, Facts(manual, lastHour: 12) with { UserApproved = true }).Reason);
        Assert.Equal(TeamRefusal.PaneLimit, TeamPolicy.Spawn(true, Limits, Lead, Facts(manual, panes: 32) with { UserApproved = true }).Reason);
    }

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
    [InlineData(@"C:\Repos\sicterm-other")]
    [InlineData(@"C:\Repos")]
    [InlineData(@"C:\Repos\sicterm\..\secrets")]
    [InlineData(@"relative\path")]
    [InlineData(@"\\server\share")]
    [InlineData("")]
    public void Spawn_RefusesFoldersOutsideTheWorkspace(string folder)
    {
        var facts = Facts(folder: folder) with { AllowedFolders = [@"C:\Repos\sicterm"] };
        Assert.Equal(TeamRefusal.FolderNotAllowed, TeamPolicy.Spawn(true, Limits, Lead, facts).Reason);
    }

    [Fact]
    public void Spawn_AllowsExistingFoldersInEitherRoot()
    {
        var temp = Directory.CreateTempSubdirectory("sic-spawn-");
        try
        {
            var nested = temp.CreateSubdirectory(Path.Combine("deep", "er")).FullName;
            foreach (var folder in new[] { Folder, Path.TrimEndingDirectorySeparator(Folder), temp.FullName.ToUpperInvariant(), nested })
                Assert.True(TeamPolicy.Spawn(true, Limits, Lead, Facts(folder: folder)).Allowed);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void FolderAllowed_ADriveRootAdmitsWhatIsOnIt() =>
        Assert.True(TeamPolicy.FolderAllowed(Folder, [Path.GetPathRoot(Folder)!]));

    [Fact]
    public void Spawn_MissingDescendantOfAnAllowedFolderGetsTheMissingFolderMessage()
    {
        var temp = Directory.CreateTempSubdirectory("sic-missing-");
        try
        {
            var missing = Path.Combine(temp.CreateSubdirectory("existing").FullName, "missing", "nested");
            var facts = Facts(folder: missing) with { AllowedFolders = [temp.FullName] };
            var decision = TeamPolicy.Spawn(true, Limits, Lead, facts);
            Assert.False(TeamPolicy.FolderAllowed(missing, facts.AllowedFolders));
            Assert.Equal(TeamRefusal.FolderNotAllowed, decision.Reason);
            Assert.Equal("The folder does not exist: " + missing, decision.Message);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void FolderAllowed_ChecksBothPathsThroughAJunction()
    {
        var temp = Directory.CreateTempSubdirectory("sic-policy-");
        var root = temp.CreateSubdirectory("allowed").FullName;
        var outside = temp.CreateSubdirectory("allowed-other").FullName;
        var link = Path.Combine(root, "link");
        try
        {
            var nested = Directory.CreateDirectory(Path.Combine(outside, "nested")).FullName;
            using var junction = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{outside}\"")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            junction.WaitForExit();
            Assert.Equal(0, junction.ExitCode);
            var through = Path.Combine(link, "nested");
            Assert.True(Directory.Exists(through));
            Assert.False(TeamPolicy.FolderAllowed(link, [root]));
            Assert.False(TeamPolicy.FolderAllowed(through, [root]));
            var missing = Path.Combine(through, "missing", "nested");
            var facts = Facts(folder: missing) with { AllowedFolders = [root] };
            var decision = TeamPolicy.Spawn(true, Limits, Lead, facts);
            Assert.False(TeamPolicy.FolderAllowed(missing, [root]));
            Assert.Equal(TeamRefusal.FolderNotAllowed, decision.Reason);
            Assert.StartsWith("A sub-agent opens only", decision.Message);
            Assert.Equal("The folder does not exist: " + missing, TeamPolicy.CheckFolder(missing, [temp.FullName]).Message);
            Assert.False(TeamPolicy.FolderAllowed(nested, [link]));
            Assert.False(TeamPolicy.FolderAllowed(outside, [root]));
            Assert.False(TeamPolicy.FolderAllowed(Path.Combine(root, "missing"), [root]));
            Assert.True(TeamPolicy.FolderAllowed(through, [link]));
            Assert.True(TeamPolicy.FolderAllowed(through, [temp.FullName]));
            Assert.True(TeamPolicy.FolderAllowed(nested.ToUpperInvariant(), [root, outside + Path.DirectorySeparatorChar]));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            temp.Delete(recursive: true);
        }
    }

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

    [Fact]
    public void TheLogSaysWhatCausedATakeover() =>
        Assert.Equal(["by typing", "by a paste", "by a drop", "by a click during a send", "with Take over in the header or a menu"],
            new InputSource?[] { InputSource.Typing, InputSource.Paste, InputSource.Drop, InputSource.Click, null }.Select(source => TeamPolicy.TakeoverLine("p1", source)["teams: the user took over p1 ".Length..]));

    [Fact]
    public void TheLogSaysWhatKindOfTypingATakeoverWas()
    {
        Assert.Equal("teams: the user took over p1 by typing (arrow, 2 to 8 characters, from a key press)", TeamPolicy.TakeoverLine("p1", InputSource.Typing, "arrow, 2 to 8 characters, from a key press"));
        Assert.Equal("teams: the user took over p1 by a paste", TeamPolicy.TakeoverLine("p1", InputSource.Paste, "text, over 8 characters, not from a key press"));
    }

    [Fact]
    public void AClickCountsOnlyFromASendsTypingUntilItsTurnBegins_AnythingElseAlways()
    {
        foreach (var state in Enum.GetValues<ChildState>())
            foreach (var send in Enum.GetValues<SendStep>())
            {
                Assert.Equal(send == SendStep.Typed || (send == SendStep.Entered && state == ChildState.Starting), TeamPolicy.InputCounts(InputSource.Click, send, state));
                Assert.All([InputSource.Typing, InputSource.Paste, InputSource.Drop], source => Assert.True(TeamPolicy.InputCounts(source, send, state)));
            }
    }

    /// <summary>The app's part, which only its window shows (CheckSpawnEffortAsync in the smoke run): a key typed on to the lead landed in the sub-agent just started, and took it over.</summary>
    [Fact]
    public void ASubAgentsStartLeavesTheKeyboardWhereItIs()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "src", "Sic.App", "MainWindow.Teams.cs"))) root = root.Parent;
        string Source(string file) => File.ReadAllText(Path.Combine(root.FullName, "src", "Sic.App", file)).ReplaceLineEndings("\n");
        var teams = Source("MainWindow.Teams.cs");
        var start = teams[teams.IndexOf("StartChildAsync(SessionPane lead", StringComparison.Ordinal)..];
        start = start[..start.IndexOf("\n    }\n", StringComparison.Ordinal)];
        var calls = start.Split("pane.StartAsync(")[1..];
        // On this PC, and on another host.
        Assert.Equal(2, calls.Length);
        Assert.All(calls, call => Assert.EndsWith("takeKeyboard: false", call[..call.IndexOf(");", StringComparison.Ordinal)]));
        // The pane gives it, by what it is then, and a terminal never takes it of itself.
        Assert.Contains("else if (takeKeyboard && shown && IsSubAgent?.Invoke(this) != true) await view.FocusInputAsync();", Source("SessionPane.cs"));
        var terminal = Source("TerminalView.cs");
        var body = terminal[terminal.IndexOf("internal async Task StartAsync(", StringComparison.Ordinal)..];
        body = body[..body.IndexOf("\n    }\n", StringComparison.Ordinal)];
        Assert.DoesNotContain("FocusInputAsync", body);
    }

    /// <summary>The app's part, which only its window shows (CheckStartsTogetherAsync in the smoke run): Resume all left the keyboard in whichever pane started last.</summary>
    [Fact]
    public void PanesStartedTogetherLeaveTheKeyboardWhereItIs()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "src", "Sic.App", "MainWindow.Teams.cs"))) root = root.Parent;
        string Source(string file) => File.ReadAllText(Path.Combine(root.FullName, "src", "Sic.App", file));
        Assert.False(new StartRequest("the pane's Resume conversation button", DateTimeOffset.UnixEpoch).Together);
        Assert.Contains("StartTogetherAsync(() => ResumeAllOnceAsync(request with { Together = true }, only))", Source("MainWindow.ResumeAll.cs"));
        Assert.Contains("if (host.Panes.Count > 1) request = request with { Together = true };", Source("MainWindow.Groups.cs"));
        // A resume, of an agent or a shell, on this PC or on another host, starts its terminal in one place.
        var start = Source("MainWindow.Start.cs");
        Assert.Contains("takeKeyboard: StartTakesKeyboard(pane, request));", start);
        Assert.Contains("if (StartTakesKeyboard(pane, request)) await ReturnKeyboardToAsync(pane, request.Together);", start);
        // It is given by the pane, which asks whose it is, and by nothing else.
        var focus = Source("MainWindow.Focus.cs");
        var give = focus[focus.IndexOf("private Task ReturnKeyboardToAsync(", StringComparison.Ordinal)..].ReplaceLineEndings("\n");
        give = give[..give.IndexOf("\n    }\n", StringComparison.Ordinal)];
        Assert.Equal(2, give.Split("return pane.ReturnKeyboardAsync(pane.Terminal!);").Length - 1);
        Assert.DoesNotContain("FocusInput", give);
        // The rail's button is greyed for the run, and gives the keyboard to a pane first.
        Assert.Contains("_railItems[\"resume\"].Button))", Source("MainWindow.Focus.cs"));
        // The placeholder's focus waits on its pane, and falls to no other.
        Assert.Contains("if (_keepsForStart && HoldsKeys()) FocusInput();", Source("SessionPane.cs"));
    }

    /// <summary>The app's part, which only its window shows (CheckKeyboardStaysAsync in the smoke run): the other ways the keyboard came to a sub-agent the user had not gone to.</summary>
    [Fact]
    public void ASubAgentOpenedBehindOrClosedByItsLeadLeavesTheKeyboardFromOtherSubAgents()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "src", "Sic.App", "MainWindow.Teams.cs"))) root = root.Parent;
        string Source(string file) => File.ReadAllText(Path.Combine(root.FullName, "src", "Sic.App", file));
        // Its tab in a workspace not shown is not the one that workspace shows next.
        Assert.Contains("follow: false, remember: false);", Source("MainWindow.Teams.cs"));
        Assert.Contains("if (remember) target.SelectedTabId = host.Saved.Id;", Source("MainWindow.Workspaces.cs"));
        // Closed, its keyboard goes on before its terminal does.
        var close = Source("MainWindow.Close.cs");
        var passed = close.IndexOf("PassKeyboardOn(host, pane, decided);", StringComparison.Ordinal);
        Assert.InRange(passed, 0, close.IndexOf("await pane.DisposeAsync();", StringComparison.Ordinal));
        // Whatever moves it, a sub-agent the user did not choose is asked about in one place, and WinUI's own moves are too.
        Assert.Contains("KeyboardGate.For(", Source("MainWindow.Focus.cs"));
        Assert.Contains("KeepFromSubAgents(args);", Source("MainWindow.Focus.cs"));
        // A zoomed pane with the keyboard is not taken out and put back as another joins its tab.
        var canvas = Source(Path.Combine("Controls", "PaneCanvas.cs"));
        Assert.Contains("if (above.Count == 0) return;", canvas);
        Assert.Contains("if (!zoomed.HoldsFocus())", canvas);
    }

    [Fact]
    public void ASendWaitsUntilTenSecondsAfterTheLastClick()
    {
        Assert.Equal(TimeSpan.Zero, TeamPolicy.ClickHeld(null, 50_000));
        Assert.Equal(TimeSpan.FromSeconds(10), TeamPolicy.ClickHeld(50_000, 50_000));
        Assert.Equal(TimeSpan.FromSeconds(3), TeamPolicy.ClickHeld(50_000, 57_000));
        Assert.Equal(TimeSpan.FromMilliseconds(1), TeamPolicy.ClickHeld(50_000, 59_999));
        Assert.Equal(TimeSpan.Zero, TeamPolicy.ClickHeld(50_000, 60_000));
        // Room for more clicks, within the longest a tool of SicTerm's holds already.
        Assert.True(TeamPolicy.LongestClickWait == 3 * TeamPolicy.ClickHold && TeamPolicy.LongestClickWait < TimeSpan.FromSeconds(TeamLaunch.MaxWaitSeconds));
    }

    [Fact]
    public void FocusingClickIsConsumedOnlyWhileTheLeadControlsTheSubAgent()
    {
        Assert.False(TeamPolicy.ConsumeFocusingClick(null, null)); // Ordinary pane or lead
        var turns = new ChildTurns(TurnSignal.StopHook);
        Assert.True(TeamPolicy.ConsumeFocusingClick("lead", turns.Control));
        turns.TakeOver();
        Assert.False(TeamPolicy.ConsumeFocusingClick("lead", turns.Control));
        turns.HandBack();
        Assert.True(TeamPolicy.ConsumeFocusingClick("lead", turns.Control));
        Assert.False(TeamPolicy.ConsumeFocusingClick(null, turns.Control)); // Detached
    }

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
        // The Ask profiles, and Codex · Read-only, whose sandbox refuses every write.
        Assert.All(defaults, profile => Assert.Equal(profile.PermissionMode is "Ask" or "Read-only", profile.AllowSpawn));
        Assert.Equal(["codex-read-only"], defaults.Where(profile => profile.PermissionMode == "Read-only").Select(profile => profile.Id));
        // Antigravity · Plan is a workflow, not a sandbox: Manual only.
        Assert.False(defaults.Single(profile => profile.Id == "agy-plan").AllowSpawn);
        Assert.Contains(defaults, profile => profile.Agent == "claude" && profile.AllowSpawn);
        Assert.Contains(defaults, profile => profile.Agent == "codex" && profile.AllowSpawn);
        // OpenCode, with or without --auto, passes actions without the user: Manual only until turned on.
        Assert.All(defaults.Where(profile => profile.Agent == "opencode"), profile => Assert.False(profile.AllowSpawn, profile.Id));
        Assert.Equal(["--auto"], defaults.Single(profile => profile.Id == "opencode-auto").Arguments);
        // Claude Code's Auto-edit is acceptEdits (edits approved, commands asked), Manual only until turned on.
        var autoEdit = defaults.Single(profile => profile.Id == "claude-auto-edit");
        Assert.Equal(("claude", "Claude Code · Auto-edit", "Auto-edit", false), (autoEdit.Agent, autoEdit.Name, autoEdit.PermissionMode, autoEdit.AllowSpawn));
        Assert.Equal(["--permission-mode", "acceptEdits"], autoEdit.Arguments);
        // Grok's three are Manual only and in no preset, though a Grok sub-agent can start once one is turned on.
        Assert.All(defaults.Where(profile => profile.Agent == "grok"), profile => Assert.False(profile.AllowSpawn, profile.Id));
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
        Assert.Equal(["Antigravity · Auto-edit", "Antigravity · Auto", "Antigravity · Opus 5.5 · Auto · claude-opus-5-5-high", "Antigravity · Plan", "Claude Code · Ask", "Claude Code · Auto-edit", "Claude Code · Auto", "Codex · Ask", "Codex · Auto-edit", "Codex · Read-only", "Grok · Default", "Grok · Auto-edit", "Grok · Auto", "OpenCode · Default", "OpenCode · Auto"],
            TeamProfiles.Defaults().Select(profile => profile.Label));
        var agyOpus = TeamProfiles.Defaults().Single(profile => profile.Id == "agy-opus");
        Assert.Equal("claude-opus-5-5-high", agyOpus.Model);
        Assert.False(agyOpus.AllowSpawn);
        Assert.Equal("Fable reviewer · Ask · claude-fable-5-2", new TeamProfile("fable", "Fable reviewer", "claude", ["--model", "claude-fable-5-2"], "Ask", true).Label);
        Assert.Equal("Quiet", new TeamProfile("quiet", "Quiet", "claude", [], "", true).Label);
    }
}
