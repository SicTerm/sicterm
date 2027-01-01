using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>YOLO mode: the switches, the profiles and level that are there only while it is on, and that nothing starts so once it is off.</summary>
[Collection(RealTimeLimits.Name)]
public sealed class YoloTests
{
    private static readonly string[] Ids = ["agy-yolo", "claude-yolo", "codex-yolo", "grok-yolo"];
    private static readonly string[] Agents = ["claude", "codex", "agy", "grok", "opencode"];
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");

    private static TeamProfile Yolo(string id) => TeamProfiles.Yolo().Single(profile => profile.Id == id);
    private static AgentDefinition Agent(string id, params string[] arguments) =>
        BuiltInAgents.Create(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Single(agent => agent.Id == id) with { Executable = id + ".exe", Arguments = arguments };
    private static AgentDefinition OnUbuntu(string tool, params string[] arguments) => new("w" + tool, tool, "/usr/bin/" + tool, arguments, "/home/me/." + tool, true, Tool: tool, Host: Ubuntu);

    // ---- the switches ----

    [Theory]
    [InlineData("claude", "--permission-mode bypassPermissions")]
    [InlineData("codex", "--dangerously-bypass-approvals-and-sandbox")]
    [InlineData("agy", "--dangerously-skip-permissions")]
    [InlineData("grok", "--permission-mode bypassPermissions")]
    [InlineData("opencode", "--auto")]
    public void EachAgent_HasItsOwnSwitch_AndAProfileHasTheSame(string tool, string flags)
    {
        Assert.Equal(flags.Split(' '), YoloLaunch.Flags(tool));
        Assert.Equal(flags.Split(' '), YoloLaunch.Apply(tool, []));
        if (tool != "opencode") Assert.Equal(flags.Split(' '), Yolo(tool + "-yolo").Arguments);
        // OpenCode's widest is its Auto, which every ceiling from Auto up allows.
        else Assert.Equal(flags.Split(' '), TeamProfiles.Defaults().Single(profile => profile.Id == "opencode-auto").Arguments);
    }

    [Fact]
    public void AShell_HasNone()
    {
        Assert.Null(YoloLaunch.Flags("shell"));
        Assert.Throws<ArgumentException>(() => YoloLaunch.Apply("shell", []));
    }

    [Theory]
    [InlineData("claude", "--permission-mode plan --model opus", "--model opus")]
    [InlineData("claude", "--permission-mode=acceptEdits --verbose", "--verbose")]
    [InlineData("claude", "--dangerously-skip-permissions --disallowedTools Bash", "--disallowedTools Bash")]
    [InlineData("codex", "--sandbox read-only --ask-for-approval on-request --model gpt", "--model gpt")]
    [InlineData("codex", "-s read-only -a never -C D:/work", "-C D:/work")]
    [InlineData("codex", "-sread-only -anever --search", "--search")]
    [InlineData("codex", "--sandbox=workspace-write --full-auto", "")]
    [InlineData("codex", "-c approval_policy=never -c model_verbosity=low", "-c model_verbosity=low")]
    [InlineData("codex", "-csandbox_mode=read-only -c=sandbox_workspace_write.network_access=true --config=approvals_reviewer=user", "")]
    [InlineData("codex", "--config permissions.mine.network=true --config model=gpt", "--config model=gpt")]
    [InlineData("agy", "--mode plan --sandbox --model pro", "--model pro")]
    [InlineData("agy", "--mode=accept-edits --sandbox=true", "")]
    [InlineData("grok", "--permission-mode default --sandbox workspace --always-approve --model grok-4", "--model grok-4")]
    [InlineData("grok", "--permission-mode=plan --sandbox=read-only --yolo", "")]
    [InlineData("opencode", "--auto --model x/y", "--model x/y")]
    // A value that is missing takes no other option's place.
    [InlineData("claude", "--permission-mode --model opus", "--model opus")]
    // What follows -- is no option.
    [InlineData("claude", "--permission-mode plan -- --permission-mode plan", "-- --permission-mode plan")]
    public void OptionsThatSayOtherwise_AreLeftOut_AndNothingElseIs(string tool, string given, string kept)
    {
        var words = YoloLaunch.Apply(tool, given.Split(' '));
        Assert.Equal([.. YoloLaunch.Flags(tool)!, .. kept.Split(' ', StringSplitOptions.RemoveEmptyEntries)], words);
    }

    // ---- an ordinary session ----

    [Fact]
    public void ASession_StartedInYolo_HasOneSwitch_NewAndResumed_AndAnyOtherHasNone()
    {
        foreach (var tool in Agents)
        {
            var agent = Agent(tool, tool switch { "codex" => ["--sandbox", "read-only"], "agy" => ["--mode", "plan"], "claude" or "grok" => ["--permission-mode", "plan"], _ => [] });
            var id = FreshStart.NewIdentity(tool, DateTimeOffset.UtcNow) ?? Guid.NewGuid().ToString();
            foreach (var resumes in new[] { false, true })
            {
                var (again, begun) = resumes ? (id, (string?)null) : (null, AgentAdapters.Of(tool).AssignsSessionId ? id : null);
                var script = Text(AgentLaunchBuilder.Build("pwsh.exe", agent, @"C:\work", again, begun, yolo: true));
                Assert.Equal(1, Count(script, YoloLaunch.Flags(tool)![^1]));
                Assert.DoesNotContain("read-only", script);
                Assert.DoesNotContain("plan", script);
                Assert.DoesNotContain(YoloLaunch.Flags(tool)![^1], Text(AgentLaunchBuilder.Build("pwsh.exe", agent, @"C:\work", again, begun)));
            }
        }
    }

    /// <summary>The words of a launch, its script among them whichever way it is handed over.</summary>
    private static string Text(TerminalLaunchRequest launch)
    {
        var words = JsonSerializer.Serialize(launch, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(words, "[A-Za-z0-9+/=]{80,}"))
            if (match.Value.Length % 4 == 0) try { words += System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(match.Value)); } catch (FormatException) { }
        return words;
    }

    private static int Count(string text, string word) => text.Split(word).Length - 1;

    [Fact]
    public void ASession_InADistribution_HasTheSwitchToo()
    {
        SavedWslHost on = new("Ubuntu", 1000, "/home/me", "0.9.82", new string('a', 64), Enabled: true, Drives: "/mnt");
        var agent = OnUbuntu("codex", "--sandbox", "read-only");
        var yolo = LinuxLaunchPlan.Create(agent, on, "/home/me/repo", yolo: true).Arguments;
        Assert.Contains("--dangerously-bypass-approvals-and-sandbox", yolo);
        Assert.DoesNotContain("--sandbox", yolo);
        // The terminal it is started in needs YOLO mode as the plan does, and the bridge is told nothing of it.
        foreach (var needs in new[] { false, true })
        {
            var plan = LinuxLaunchPlan.Create(agent, on, "/home/me/repo", yolo: needs);
            var ticket = new LaunchRegistry(new ManualTime()).Register(new(Ubuntu, BridgeProtocol.NewGeneration(), "p1", BridgeProtocol.NewGeneration(), 1), 1000, WslLaunch.Descriptor(plan));
            Assert.Equal(needs, (WslLaunch.Agent("wsl.exe", on.Installation, ticket, plan, @"C:\Users\Me", null) with { Light = true }).NeedsYolo);
            Assert.DoesNotContain("NeedsYolo", JsonSerializer.Serialize(plan), StringComparison.OrdinalIgnoreCase);
        }
        var ordinary = LinuxLaunchPlan.Create(agent, on, "/home/me/repo").Arguments;
        Assert.Contains("--sandbox", ordinary);
        Assert.DoesNotContain("--dangerously-bypass-approvals-and-sandbox", ordinary);
    }

    [Fact]
    public void ASavedPane_KeepsIt_AndNeitherANewSessionHereNorAnOlderFileHasIt()
    {
        var pane = new SavedPane("p1", "claude", "T", @"C:\w", @"C:\h", "11111111-1111-1111-1111-111111111111") { Yolo = true };
        var read = JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(pane))!;
        Assert.True(read.Yolo && read.StartsYolo);
        Assert.DoesNotContain("Yolo", JsonSerializer.Serialize(pane with { Yolo = false }));
        Assert.DoesNotContain("StartsYolo", JsonSerializer.Serialize(pane));
        Assert.False(JsonSerializer.Deserialize<SavedPane>("""{"Id":"p1","AgentId":"claude","Title":"T","WorkingDirectory":"C:\\w","HistoryDirectory":"C:\\h"}""")!.StartsYolo);
        // The same session begun again is as it was; another one is chosen anew.
        Assert.True(FreshStart.ForRestart(pane with { SessionId = null }, "claude", DateTimeOffset.UtcNow).Yolo);
        Assert.False(FreshStart.Renewed(pane, "New", @"C:\h", DateTimeOffset.UtcNow).Yolo);
    }

    // ---- Grok ----

    [Fact]
    public void Grok_TakesBypassPermissions_InAYoloLaunchAlone_AndNoOtherSpellingEver()
    {
        string[] bypass = ["--permission-mode", "bypassPermissions"];
        foreach (var follower in new[] { false, true })
        {
            Assert.NotNull(GrokLaunch.Problem(bypass, follower));
            Assert.Null(GrokLaunch.Problem(bypass, follower, yolo: true));
            foreach (var other in new string[][] { ["--always-approve"], ["--yolo"], ["--dangerously-skip-permissions"], ["--permission-mode", "always-approve"], ["--permission-mode", "yolo"], [.. bypass, .. bypass] })
                Assert.NotNull(GrokLaunch.Problem(other, follower, yolo: true));
        }
        var (grok, id) = (Agent("grok"), FreshStart.NewIdentity("grok", DateTimeOffset.UtcNow));
        string Launched(AgentDefinition agent, bool follower, bool yolo) =>
            Text(AgentLaunchBuilder.Build("pwsh.exe", agent, @"C:\work", newSessionId: id, extraArguments: follower ? Yolo("grok-yolo").Arguments : null, follower: follower, yolo: yolo));
        Assert.Contains("bypassPermissions", Launched(grok, follower: true, yolo: true));
        Assert.Contains("bypassPermissions", Assert.ThrowsAny<Exception>(() => Launched(grok, follower: true, yolo: false)).Message);
        // An ordinary Grok whose options in Settings name it is refused as before.
        Assert.Contains("bypassPermissions", Assert.ThrowsAny<Exception>(() => Launched(Agent("grok", bypass), follower: false, yolo: false)).Message);
    }

    // ---- the profiles ----

    [Fact]
    public void Profiles_AreThereOnlyWhileItIsOn_WithTheirSwitchesKeptMeanwhile()
    {
        Assert.Equal(Ids, TeamProfiles.Yolo().Select(profile => profile.Id));
        Assert.DoesNotContain(TeamProfiles.Merge(null), profile => TeamProfiles.IsYolo(profile.Id));
        Assert.DoesNotContain(TeamProfiles.Defaults(), profile => TeamProfiles.IsYolo(profile.Id));
        var on = TeamProfiles.Merge(null, yolo: true);
        Assert.Equal(Ids, on.Where(profile => TeamProfiles.IsYolo(profile.Id)).Select(profile => profile.Id).Order());
        Assert.All(on, profile => Assert.True(profile.AllowSpawn));
        // Nothing of the user's: nothing is saved, on or off.
        Assert.Null(TeamProfiles.ToSave(on));
        Assert.Null(TeamProfiles.ToSave(TeamProfiles.Merge(null)));
        // One switched off is kept so, and stays out of sight while YOLO is off.
        var saved = TeamProfiles.ToSave([.. on.Select(profile => profile.Id == "codex-yolo" ? profile with { AllowSpawn = false } : profile)]);
        Assert.Equal(["codex-yolo"], saved!.Where(profile => TeamProfiles.IsYolo(profile.Id)).Select(profile => profile.Id));
        Assert.DoesNotContain(TeamProfiles.Merge(saved), profile => TeamProfiles.IsYolo(profile.Id));
        Assert.Equal(["codex-yolo"], TeamProfiles.Merge(saved, yolo: true).Where(profile => !profile.AllowSpawn).Select(profile => profile.Id));
        // Another profile switched while YOLO is off leaves it.
        var after = TeamProfiles.ToSave([.. TeamProfiles.Merge(saved, yolo: true).Select(profile => profile.Id == "agy-plan" ? profile with { AllowSpawn = false } : profile)]);
        Assert.Equal(["agy-plan", "codex-yolo"], TeamProfiles.Merge(after, yolo: true).Where(profile => !profile.AllowSpawn).Select(profile => profile.Id).Order());
        // All on again: nothing to save.
        Assert.Null(TeamProfiles.ToSave([.. TeamProfiles.Merge(after, yolo: true).Select(profile => profile with { AllowSpawn = true })]));
    }

    [Fact]
    public void AnAgentIdThatStartsAnotherTool_HasNoYoloProfileOn()
    {
        var on = TeamProfiles.Merge(null, agent => agent == "claude" ? "codex" : agent, yolo: true);
        Assert.False(on.Single(profile => profile.Id == "claude-yolo").AllowSpawn);
        Assert.True(on.Single(profile => profile.Id == "codex-yolo").AllowSpawn);
        Assert.False(TeamProfiles.StartsYolo(Yolo("claude-yolo"), "codex"));
        Assert.True(TeamProfiles.StartsYolo(Yolo("claude-yolo"), "claude"));
        Assert.False(TeamProfiles.StartsYolo(Yolo("codex-yolo") with { Arguments = ["--dangerously-bypass-approvals-and-sandbox", "--search"] }, "codex"));
        Assert.False(TeamProfiles.StartsYolo(new("mine-yolo", "Mine", "codex", ["--dangerously-bypass-approvals-and-sandbox"], "YOLO", true), "codex"));
    }

    /// <summary>A YOLO profile the user changed, each in one thing, its switch kept: what the consent question calls custom.</summary>
    private static TeamProfile[] Changed(TeamProfile yolo) =>
        [yolo with { Name = "Mine" }, yolo with { PermissionMode = "Mine" }, yolo with { Agent = "mine", DefinedFor = null }, yolo with { Arguments = [.. yolo.Arguments, "--model", "x"] }];

    [Theory]
    [InlineData("claude-yolo")]
    [InlineData("codex-yolo")]
    [InlineData("agy-yolo")]
    [InlineData("grok-yolo")]
    public void OneTheUserChanged_IsCustom_AndNeverStartedAsYolo(string id)
    {
        var tool = Yolo(id).Agent;
        Assert.True(TeamProfiles.StartsYolo(Yolo(id), tool));
        // Its switch is no part of what it is.
        Assert.True(TeamProfiles.StartsYolo(Yolo(id) with { AllowSpawn = false }, tool));
        foreach (var changed in Changed(Yolo(id)))
        {
            Assert.Equal(TeamLevel.Custom, TeamTiers.Level(changed, tool));
            Assert.False(TeamProfiles.StartsYolo(changed, tool));
            // Under Never it is asked about, YOLO as the mode or not.
            Assert.Null(new SpawnChoice(changed, Agent(tool)).UnaskedTier(new AppPreferences { AllowYoloMode = true, TeamSpawnPrompt = SpawnPrompts.Never, TeamDefaultCeiling = TeamTiers.Yolo }));
        }
    }

    /// <summary>An agent's options that lift its limits, each way of saying so on its own.</summary>
    private static string[] Lifting(string tool) => tool switch
    {
        "claude" => ["--permission-mode bypassPermissions", "--permission-mode=bypassPermissions", "--dangerously-skip-permissions", "--permission-mode default --permission-mode bypassPermissions", "--settings C:/mine.json"],
        "codex" => ["--dangerously-bypass-approvals-and-sandbox", "--yolo", "--sandbox danger-full-access --ask-for-approval never", "--sandbox=danger-full-access", "-s danger-full-access", "-sdanger-full-access",
            "-c sandbox_mode=danger-full-access", "--config=sandbox_mode=\"danger-full-access\"", "-csandbox_mode='danger-full-access'", "--profile wide", "-p wide", "-c profile=wide"],
        "agy" => ["--dangerously-skip-permissions", "-dangerously-skip-permissions", "--dangerously-skip-permissions=true", "--mode auto --dangerously-skip-permissions",
            "--sandbox=false", "--sandbox=0", "-sandbox=false", "-sandbox=0", "--sandbox=False", "--sandbox=", "--sandbox false", "--mode auto --sandbox=0", "--sandbox --sandbox=false"],
        _ => ["--permission-mode bypassPermissions", "--permission-mode=bypassPermissions", "--always-approve", "--yolo", "--dangerously-skip-permissions"]
    };

    /// <summary>An agent's options that keep a limit.</summary>
    private static string[] Keeping(string tool) => tool switch
    {
        "codex" => ["--sandbox workspace-write --ask-for-approval on-request", "--sandbox read-only --ask-for-approval never"],
        "agy" => ["--mode accept-edits", "--mode auto", "--sandbox --mode auto", "--mode auto --sandbox", "--sandbox=true", "-sandbox=1"],
        _ => ["--permission-mode default", "--permission-mode acceptEdits"]
    };

    private const string Work = @"C:\work\tree\src";

    /// <summary>What Windows starts as a sub-agent of <paramref name="profile"/>'s for the first time, built as the window builds it, with YOLO mode on.</summary>
    private static string FirstLaunch(AgentDefinition agent, TeamProfile profile, bool on = true)
    {
        var id = AgentAdapters.Of(agent).AssignsSessionId ? FreshStart.NewIdentity(agent.ToolId, DateTimeOffset.UtcNow) : null;
        return Text(AgentLaunchBuilder.Build("pwsh.exe", agent, Work, newSessionId: id, extraArguments: profile.Arguments, follower: true, yolo: TeamLaunch.TakesYolo(agent.ToolId, profile, on)));
    }

    /// <summary>The pane of a sub-agent started under <paramref name="profile"/>, and what Windows starts as its conversation is resumed, with YOLO mode on.</summary>
    private static (SavedPane Pane, Func<string> Resume) Resumed(AgentDefinition agent, TeamProfile profile)
    {
        const string id = "0199c1c3-7d64-7f10-8a51-0a2b3c4d5e6f";
        var pane = new SavedPane(SavedTeamTests.Pane, agent.Id, "Builder", Work, agent.HistoryDirectory, id) { Team = SavedTeamTests.Record(agent, profile, Work) };
        return (pane, () => Text(TeamResume.Of(pane, agent, [profile], SavedTeamTests.Open(pane), yolo: true)!.OnWindows(pane, Work, "pwsh.exe", id)));
    }

    [Theory]
    [InlineData("claude-yolo")]
    [InlineData("codex-yolo")]
    [InlineData("agy-yolo")]
    [InlineData("grok-yolo")]
    public void OnWindows_AYoloProfileTheUserChanged_StartsAndResumesNothing_WhileItLiftsALimit(string id)
    {
        var tool = Yolo(id).Agent;
        var agent = Agent(tool);
        var flag = YoloLaunch.Flags(tool)![^1];
        // As SicTerm defines it: the switch is in what is started and resumed, and the header says so.
        Assert.Equal(1, Count(FirstLaunch(agent, Yolo(id)), flag));
        var (yolo, again) = Resumed(agent, Yolo(id));
        Assert.True(yolo.StartsYolo);
        Assert.Equal(1, Count(again(), flag));
        Assert.Equal(TeamRefusal.YoloOff, Assert.Throws<TeamRefusal>(() => FirstLaunch(agent, Yolo(id), on: false)).Reason);

        void Refused(AgentDefinition its, TeamProfile changed, bool leavesARecord = false)
        {
            // Before anything is asked, in the question, in what ls offers, and as the launch is built.
            var folder = Path.GetFullPath(AppContext.BaseDirectory);
            var decision = TeamPolicy.Spawn(true, new TeamLimits(), new TeamCaller("lead", "claude", IsChild: false, DirectOn: true), new SpawnFacts(changed, true, folder, [folder], 0, 0, 1, tool, Yolo: true));
            Assert.Equal((false, TeamRefusal.ToolUnsupported), (decision.Allowed, decision.Reason));
            var choice = new SpawnChoice(changed, its);
            Assert.True(choice.Preview is null && choice.Problem is not null);
            Assert.False(new TeamConsent(TeamTiers.Yolo, [choice], [changed.Id]).Covers(changed, its, null));
            Assert.Empty(TeamProfiles.Ready(HostTarget.Local, [changed with { Agent = its.Id }], [its with { Enabled = true }]));
            Assert.Contains("was changed and still turns", Assert.Throws<TeamRefusal>(() => FirstLaunch(its, changed)).Message);
            // Its record, as an earlier start would have left it.
            SavedPane pane; Func<string> resume;
            try { (pane, resume) = Resumed(its, changed); }
            // Options no sub-agent of any profile is given leave no record.
            catch (TeamRefusal) when (!leavesARecord) { return; }
            Assert.False(pane.StartsYolo);
            Assert.Contains(leavesARecord ? "was changed and still turns" : "was not resumed", Assert.Throws<TeamRefusal>(resume).Message);
        }
        foreach (var changed in Changed(Yolo(id))) Refused(changed.Agent == tool ? agent : agent with { Id = changed.Agent, Tool = tool }, changed, leavesARecord: true);
        foreach (var options in Lifting(tool)) Refused(agent, Yolo(id) with { Name = "Mine", Arguments = options.Split(' ') });
        // The name and mode alone kept, over the same thing said otherwise, is a changed one as well. Antigravity's option with one dash is kept in a record with two: that is SicTerm's own again, badge and all.
        foreach (var options in Lifting(tool).Where(options => "-" + options != Yolo(id).Arguments[0] && options != string.Join(' ', Yolo(id).Arguments))) Refused(agent, Yolo(id) with { Arguments = options.Split(' ') });

        // Changed to options that keep a limit it is a custom profile like any other, and neither its start nor its resume has the switch.
        foreach (var options in Keeping(tool))
        {
            var mine = Yolo(id) with { Name = "Mine", PermissionMode = "Mine", Arguments = options.Split(' ') };
            Assert.Null(TeamLaunch.ChangedYolo(tool, mine));
            Assert.DoesNotContain(flag, FirstLaunch(agent, mine));
            var (pane, resume) = Resumed(agent, mine);
            Assert.False(pane.StartsYolo);
            Assert.DoesNotContain(flag, resume());
        }
        // The same options under an id of the user's own are what they were.
        Assert.Null(TeamLaunch.ChangedYolo(tool, Yolo(id) with { Id = "mine" }));
    }

    [Theory]
    [InlineData("agy-yolo", "--log-file C:/logs/agy.log", "--mode auto")]
    [InlineData("claude-yolo", "--name Night", "--permission-mode acceptEdits")]
    [InlineData("codex-yolo", "--image C:/pictures/one.png", "--sandbox workspace-write --ask-for-approval on-request")]
    public void AResume_MakesNoYoloProfileOfAChangedOne_WhoseOptionIsInSettingsNoMore(string id, string option, string limited)
    {
        var tool = Yolo(id).Agent;
        const string session = "0199c1c3-7d64-7f10-8a51-0a2b3c4d5e6f";
        var there = OnUbuntu(tool == "agy" ? "codex" : tool);
        foreach (var (agent, folder) in new[] { (Agent(tool), Work), (there, "/home/me/repo") })
        {
            if (agent.ToolId != tool) continue;
            var own = Yolo(id) with { Agent = agent.Id, DefinedFor = agent.Host is null ? null : tool };
            SavedPane Pane(TeamProfile profile) =>
                new(SavedTeamTests.Pane, agent.Id, "Builder", folder, agent.HistoryDirectory, session, Host: agent.Host) { Team = SavedTeamTests.Record(agent, profile, folder) };
            var changed = Pane(own with { Arguments = [.. own.Arguments, .. option.Split(' ')] });
            // Its option is kept by a mark, so the resume finds it by Settings or leaves it out.
            Assert.Contains(changed.Team!.Start.Profile, item => item.Mark is not null);
            Assert.False(changed.StartsYolo);
            // Settings as it was, with the option gone, and with no such profile.
            foreach (var profiles in new TeamProfile[][] { [own with { Arguments = [.. own.Arguments, .. option.Split(' ')] }], [own], [] })
                Assert.Contains("was changed and still turns", Assert.Throws<TeamRefusal>(() => TeamResume.Of(changed, agent, profiles, SavedTeamTests.Open(changed), yolo: true)).Message);
            // SicTerm's own is resumed in YOLO, and its header says so.
            var yolo = Pane(own);
            Assert.True(yolo.StartsYolo && TeamResume.Of(yolo, agent, [own], SavedTeamTests.Open(yolo), yolo: true)!.Yolo);
            // One changed to options that keep a limit goes on without the harmless one, as any custom profile does.
            var mine = Pane(own with { Name = "Mine", PermissionMode = "Mine", Arguments = [.. limited.Split(' '), .. option.Split(' ')] });
            var resumed = TeamResume.Of(mine, agent, [own], SavedTeamTests.Open(mine), yolo: true)!;
            Assert.False(resumed.Yolo || mine.StartsYolo);
            Assert.Equal((limited, option.Split(' ')[0]), (string.Join(' ', resumed.Profile.Arguments), resumed.LeftOut.Single()));
        }
    }

    [Fact]
    public void ABuiltIn_LiftsNoLimit_AndTheWindowBuildsEverySubAgentByTheSameRule()
    {
        foreach (var profile in TeamProfiles.Defaults()) Assert.False(YoloLaunch.LiftsLimits(profile.Agent, profile.Arguments));
        foreach (var profile in TeamProfiles.Yolo()) Assert.True(YoloLaunch.LiftsLimits(profile.Agent, profile.Arguments));
        var teams = Source("MainWindow.Teams.cs");
        Assert.Contains("_ = TeamLaunch.TakesYolo(tool, profile, _preferences.AllowYoloMode);", teams);
        Assert.Contains("yolo: TeamLaunch.TakesYolo(tool, profile, _preferences.AllowYoloMode));", teams);
    }

    [Fact]
    public void AProfileOfTheUsersOwn_WhoseIdEndsSo_IsAnyOther()
    {
        var mine = new TeamProfile("mine-yolo", "Mine", "claude", ["--permission-mode", "plan"], "Plan", true);
        foreach (var id in new[] { "mine-yolo", "-yolo", "opencode-yolo", "claude-yolo-2", "Claude-yolo", "", null }) Assert.False(TeamProfiles.IsYolo(id));
        foreach (var id in Ids) Assert.True(TeamProfiles.IsYolo(id));
        // There with the mode off as with it on, its switch as it was, and saved.
        foreach (var yolo in new[] { false, true }) Assert.Equal(mine, TeamProfiles.Merge([mine], yolo: yolo).Single(profile => profile.Id == mine.Id));
        Assert.Contains(mine, TeamProfiles.ToSave(TeamProfiles.Merge([mine], yolo: true))!);
        // Its sub-agent has no badge, and is resumed with the mode off.
        var agent = Agent("claude");
        var pane = new SavedPane(SavedTeamTests.Pane, "claude", "Builder", @"C:\work\tree\src", agent.HistoryDirectory, "0199c1c3-7d64-4f10-8a51-0a2b3c4d5e6f") { Team = SavedTeamTests.Record(agent, mine, @"C:\work\tree\src") };
        Assert.False(pane.StartsYolo || pane.NeedsYolo);
        Assert.False(TeamResume.Of(pane, agent, [mine], SavedTeamTests.Open(pane))!.Yolo);
    }

    [Fact]
    public void AgyYolo_IsNeverLoweredToThePlanner()
    {
        var on = TeamProfiles.Merge(null, yolo: true);
        List<TeamProfile> Without(params string[] ids) => [.. on.Select(profile => ids.Contains(profile.Id) ? profile with { AllowSpawn = false } : profile)];
        Assert.Contains(TeamTiers.Resolve(Yolo("agy-yolo"), TeamTiers.Auto, on, "agy")!.Id, new[] { "agy-auto", "agy-opus" });
        // The other Auto profiles off, it is lowered further, and with nothing else left refused.
        var noAuto = Without("agy-auto", "agy-opus");
        Assert.True(noAuto.Single(profile => profile.Id == "agy-plan").AllowSpawn);
        Assert.Equal("agy-accept-edits", TeamTiers.Resolve(Yolo("agy-yolo"), TeamTiers.Auto, noAuto, "agy")?.Id);
        Assert.Null(TeamTiers.Resolve(Yolo("agy-yolo"), TeamTiers.Auto, Without("agy-auto", "agy-opus", "agy-accept-edits"), "agy"));
        // Asked for itself, it starts.
        Assert.Equal("agy-plan", TeamTiers.Resolve(noAuto.Single(profile => profile.Id == "agy-plan"), TeamTiers.Auto, noAuto, "agy")?.Id);
    }

    [Fact]
    public void TheHelpOnNever_DoesNotSayThatNothingAsks()
    {
        Assert.DoesNotContain("nothing prompts at all", SpawnPrompts.Details);
        Assert.Contains("Custom profiles prompt for every start.", SpawnPrompts.Details);
        Assert.Contains("an agent's own prompts and an organization's policies can still appear", SpawnPrompts.Details);
    }

    [Fact]
    public void Level_IsAboveAuto_AndAChoiceOnlyWhileItIsOn()
    {
        Assert.True(TeamLevel.Yolo > TeamLevel.Auto);
        Assert.Equal([TeamTiers.ReadOnly, TeamTiers.Ask, TeamTiers.AutoEdit, TeamTiers.Auto], TeamTiers.ChoicesFor(false));
        Assert.Equal([.. TeamTiers.Choices, TeamTiers.Yolo], TeamTiers.ChoicesFor(true));
        Assert.Equal(("YOLO", "YOLO"), (TeamTiers.ShortLabel(TeamTiers.Yolo), TeamTiers.LevelLabel(TeamLevel.Yolo)));
        foreach (var id in Ids) Assert.Equal(TeamLevel.Yolo, TeamTiers.Level(Yolo(id), Yolo(id).Agent));
        Assert.Equal((TeamTiers.Ask, TeamTiers.Yolo), (TeamTiers.DefaultCeiling(TeamTiers.Yolo), TeamTiers.DefaultCeiling(TeamTiers.Yolo, yolo: true)));
        Assert.Equal((TeamTiers.Ask, TeamTiers.Yolo), (TeamTiers.Opening(null, Yolo("claude-yolo")), TeamTiers.Opening(TeamTiers.Yolo, Yolo("claude-yolo"), yolo: true)));
        Assert.DoesNotContain("YOLO", TeamTiers.DetailsFor(false));
        Assert.Contains("YOLO", TeamTiers.DetailsFor(true));
        // Asked for under a lower ceiling, it is lowered; OpenCode's Auto stands under YOLO's.
        var on = TeamProfiles.Merge(null, yolo: true);
        Assert.Equal("claude-auto", TeamTiers.Resolve(Yolo("claude-yolo"), TeamTiers.Auto, on, "claude")?.Id);
        Assert.Equal("claude-yolo", TeamTiers.Resolve(Yolo("claude-yolo"), TeamTiers.Yolo, on, "claude")?.Id);
        Assert.Equal("opencode-auto", TeamTiers.Resolve(on.Single(profile => profile.Id == "opencode-auto"), TeamTiers.Yolo, on, "opencode")?.Id);
    }

    [Theory]
    [InlineData("claude-yolo")]
    [InlineData("codex-yolo")]
    [InlineData("agy-yolo")]
    [InlineData("grok-yolo")]
    public void Policy_RefusesOneByItsId_WhileItIsOff(string id)
    {
        var folder = Path.GetFullPath(AppContext.BaseDirectory);
        var caller = new TeamCaller("lead", "claude", IsChild: false, DirectOn: true);
        TeamDecision Ask(TeamProfile profile, bool yolo) => TeamPolicy.Spawn(true, new TeamLimits(), caller, new SpawnFacts(profile, true, folder, [folder], 0, 0, 1, profile.Agent, Yolo: yolo));
        // On the list or not, switched on or off, and with options that are not YOLO's.
        // So is a changed one, whose options are looked at only with the mode on.
        foreach (var profile in new[] { Yolo(id), Yolo(id) with { AllowSpawn = false }, Yolo(id) with { Arguments = [] }, Yolo(id) with { Name = "Mine" } })
            Assert.Equal(TeamRefusal.YoloOff, Ask(profile, yolo: false).Reason);
        // One of the user's own is no YOLO profile for the end of its id.
        Assert.True(Ask(new("mine-yolo", "Mine", Yolo(id).Agent, [], "Mine", true), yolo: false).Allowed);
        Assert.True(Ask(Yolo(id), yolo: true).Allowed);
        Assert.False(Ask(Yolo(id) with { AllowSpawn = false }, yolo: true).Allowed);
    }

    // ---- Codex in a distribution ----

    [Fact]
    public void CodexsConfinement_IsLeftOutForSicTermsOwnProfileAlone_AndOnlyWhileItIsOn()
    {
        var codex = OnUbuntu("codex");
        TeamProfile There(string id) => TeamProfiles.On(Ubuntu, TeamProfiles.Merge(null, yolo: true), [codex, OnUbuntu("claude")]).Single(profile => profile.Id == id);
        var yolo = HostChildOptions.Check(codex, There("codex-yolo"), yolo: true);
        Assert.True(yolo.Unconfined);
        Assert.Null(yolo.Mode);
        Assert.Equal(["--dangerously-bypass-approvals-and-sandbox"], yolo.Profile);
        Assert.Equal(TeamRefusal.YoloOff, Assert.Throws<TeamRefusal>(() => HostChildOptions.Check(codex, There("codex-yolo"))).Reason);
        Assert.Equal(TeamRefusal.YoloOff, Assert.Throws<TeamRefusal>(() => HostChildOptions.Check(OnUbuntu("claude"), There("claude-yolo"))).Reason);
        // Every other Codex profile is confined as ever, YOLO on or off.
        foreach (var id in TeamProfiles.Defaults().Where(profile => profile.Agent == "codex").Select(profile => profile.Id))
            foreach (var on in new[] { false, true })
            {
                var options = HostChildOptions.Check(codex, There(id), yolo: on);
                Assert.False(options.Unconfined);
                Assert.True(CodexConfinement.IsMode(options.Mode!));
            }
        // One of the user's with the same switch, or SicTerm's with an option more, is not SicTerm's own, and is refused as before.
        foreach (var other in new[] { There("codex-yolo") with { Id = "mine" }, There("codex-yolo") with { Id = "mine-yolo" }, There("codex-yolo") with { Arguments = ["--dangerously-bypass-approvals-and-sandbox", "--search"] } }.Concat(Changed(There("codex-yolo"))))
        {
            Assert.Equal(TeamLevel.Custom, TeamTiers.Level(other, "codex"));
            Assert.NotEqual(TeamRefusal.YoloOff, Assert.Throws<TeamRefusal>(() => HostChildOptions.Check(codex, other, yolo: true)).Reason);
        }
        // The word is no sandbox: nothing gives it a sandbox's options.
        Assert.False(CodexConfinement.IsMode(CodexConfinement.Unconfined));
    }

    // ---- the switch, and launches on their way ----

    private static (AppPreferences Settings, LeadStanding Lead, TeamConversation Conversation, SpawnChoice Requested) Never(string asked, string tier = TeamTiers.Yolo)
    {
        var settings = new AppPreferences { AllowAgentTeams = true, AllowYoloMode = true, Agents = [.. BuiltInAgents.Create(@"C:\home").Select(agent => agent with { Enabled = true })] };
        (settings.TeamSpawnPrompt, settings.TeamDefaultCeiling) = (SpawnPrompts.Never, tier);
        var conversation = new TeamConversation("session");
        var profile = TeamProfiles.Merge(null, yolo: true).Single(item => item.Id == asked);
        return (settings, new() { DirectOn = true, Conversation = conversation }, conversation, new(profile, settings.Agents.Single(agent => agent.Id == profile.Agent)));
    }

    [Fact]
    public void Off_TakesTheCeilingWithIt_AndNoFileBringsItBack()
    {
        var settings = new AppPreferences();
        Assert.False(settings.AllowYoloMode);
        (settings.AllowYoloMode, settings.TeamDefaultCeiling) = (true, TeamTiers.Yolo);
        var read = JsonSerializer.Deserialize<AppPreferences>(JsonSerializer.Serialize(settings))!;
        Assert.Equal((true, TeamTiers.Yolo), (read.AllowYoloMode, TeamTiers.DefaultCeiling(read.TeamDefaultCeiling, read.AllowYoloMode)));
        settings.AllowYoloMode = false;
        Assert.Equal(TeamTiers.Ask, settings.TeamDefaultCeiling);
        // Another ceiling stays.
        (settings.AllowYoloMode, settings.TeamDefaultCeiling) = (true, TeamTiers.Auto);
        settings.AllowYoloMode = false;
        Assert.Equal(TeamTiers.Auto, settings.TeamDefaultCeiling);
        // A file with the ceiling and no switch, or the switch off, in whichever order.
        foreach (var json in new[] { """{"TeamDefaultCeiling":"yolo"}""", """{"TeamDefaultCeiling":"yolo","AllowYoloMode":false}""", """{"AllowYoloMode":false,"TeamDefaultCeiling":"yolo"}""" })
        {
            var from = JsonSerializer.Deserialize<AppPreferences>(json)!;
            TeamProfiles.Adopt(from);
            Assert.False(from.AllowYoloMode);
            Assert.Equal(TeamTiers.Ask, TeamTiers.DefaultCeiling(from.TeamDefaultCeiling, from.AllowYoloMode));
        }
    }

    [Theory]
    [InlineData("claude-yolo")]
    [InlineData("codex-yolo")]
    [InlineData("agy-yolo")]
    [InlineData("grok-yolo")]
    [InlineData("opencode-auto")]
    public void NeverAndYolo_StartWithNoQuestion_WhileItIsOnAlone(string id)
    {
        var (settings, lead, conversation, requested) = Never(id);
        Assert.Equal(TeamTiers.Yolo, requested.UnaskedTier(settings));
        Assert.True(requested.TryBeginUnasked(settings, lead, conversation, new(), id, () => true));
        lead.DirectOn = false;
        Assert.Null(requested.TryBeginUnasked(settings, lead, conversation, new(), id, () => true));
        lead.DirectOn = true;
        // Lowered under a lower mode, and never raised to it.
        settings.TeamDefaultCeiling = TeamTiers.Auto;
        if (TeamProfiles.IsYolo(id)) Assert.Null(requested.TryBeginUnasked(settings, lead, conversation, new(), id, () => true));
        settings.TeamDefaultCeiling = TeamTiers.Yolo;
        settings.AllowYoloMode = false;
        Assert.Equal(TeamTiers.Ask, requested.UnaskedTier(settings));
        var launch = new FirstLaunch();
        Assert.Null(requested.TryBeginUnasked(settings, lead, conversation, launch, id, () => true));
        Assert.True(launch.Hold());
    }

    [Fact]
    public void AnApprovedStart_BeginsNothing_OnceItIsOff_AndTheApprovalIsWithdrawn()
    {
        foreach (var id in Ids)
        {
            var (settings, lead, conversation, requested) = Never(id);
            settings.TeamSpawnPrompt = SpawnPrompts.Once;
            var granted = new TeamConsent(TeamTiers.Yolo, SpawnChoice.ForTier(settings.Agents, TeamProfiles.Merge(null, yolo: true), TeamTiers.Yolo), []);
            conversation.Approve(granted, "session", allowRest: true);
            bool Approved(TeamProfile starts, AgentDefinition agent) => conversation.StillAllows(granted, starts, agent, SpawnEffort.Resolve(agent, starts, null).ConsentModel);
            Assert.True(requested.TryBegin(settings, lead, conversation, new(), id, TeamTiers.Yolo, Approved));
            settings.AllowYoloMode = false;
            Assert.Null(requested.TryBegin(settings, lead, conversation, new(), id, TeamTiers.Yolo, Approved));
            Assert.Null(requested.StartsNow(id, TeamTiers.Yolo, settings));
            // On again, what was approved before is asked about again.
            conversation.WithdrawYolo();
            settings.AllowYoloMode = true;
            Assert.Null(conversation.Consent);
            Assert.NotEqual(true, requested.TryBegin(settings, lead, conversation, new(), id, TeamTiers.Yolo, Approved));
        }
        // An approval under another ceiling stays.
        var held = new TeamConversation("session");
        held.Approve(new TeamConsent(TeamTiers.Auto, [], []), "session", allowRest: true);
        held.WithdrawYolo();
        Assert.Equal(TeamTiers.Auto, held.Consent?.Tier);
    }

    [Fact]
    public async Task TurningItOff_DoesNotComeBetweenTheLastLookAndTheBeginning()
    {
        foreach (var change in new Action<AppPreferences>[] { settings => settings.AllowYoloMode = false, settings => settings.TeamSpawnPrompt = SpawnPrompts.Every })
        {
            var (settings, lead, conversation, requested) = Never("codex-yolo");
            Task changed = Task.CompletedTask;
            using var started = new ManualResetEventSlim();
            var launch = new FirstLaunch();
            Assert.True(requested.TryBeginUnasked(settings, lead, conversation, launch, "codex-yolo", () =>
            {
                changed = Task.Factory.StartNew(() => { started.Set(); change(settings); }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
                Assert.False(changed.Wait(TimeSpan.FromMilliseconds(200)));
                return settings.AllowYoloMode;
            }));
            await changed.WaitAsync(TimeSpan.FromSeconds(10));
            // The next one finds it so.
            Assert.Null(requested.TryBeginUnasked(settings, lead, conversation, new(), "codex-yolo", () => true));
        }
    }

    // ---- a sub-agent resumed ----

    [Fact]
    public void ASubAgent_IsResumedInYolo_OrNotAtAll()
    {
        var agent = Agent("codex");
        var bare = new SavedPane(SavedTeamTests.Pane, "codex", "Builder", @"C:\work\tree\src", agent.HistoryDirectory, "0199c1c3-7d64-7f10-8a51-0a2b3c4d5e6f");
        var pane = bare with { Team = SavedTeamTests.Record(agent, Yolo("codex-yolo"), @"C:\work\tree\src") };
        Assert.True(pane.StartsYolo && !pane.Yolo);
        var refused = Assert.Throws<TeamRefusal>(() => TeamResume.Of(pane, agent, TeamProfiles.Merge(null), SavedTeamTests.Open(pane)));
        Assert.Contains("YOLO mode is off", refused.Message);
        var resume = TeamResume.Of(pane, agent, TeamProfiles.Merge(null, yolo: true), SavedTeamTests.Open(pane), yolo: true)!;
        Assert.True(resume.Yolo);
        Assert.Equal(["--dangerously-bypass-approvals-and-sandbox"], resume.Profile.Arguments);
        // Any other sub-agent is resumed as before, with YOLO on or off.
        var ask = bare with { Team = SavedTeamTests.Record(agent, TeamProfiles.Defaults().Single(profile => profile.Id == "codex-ask"), @"C:\work\tree\src") };
        foreach (var yolo in new[] { false, true }) Assert.False(TeamResume.Of(ask, agent, TeamProfiles.Defaults(), SavedTeamTests.Open(ask), yolo)!.Yolo);
        Assert.False(ask.StartsYolo || ask.NeedsYolo);
        // One started under the profile as the user changed it, without its switch, is resumed as the custom one it was: no badge, nothing of YOLO's, and not while the mode is off.
        var mine = bare with { Team = SavedTeamTests.Record(agent, Yolo("codex-yolo") with { Name = "Mine", PermissionMode = "Mine", Arguments = ["--sandbox", "read-only", "--ask-for-approval", "never"] }, @"C:\work\tree\src") };
        Assert.True(mine.NeedsYolo && !mine.StartsYolo);
        var changed = TeamResume.Of(mine, agent, [], SavedTeamTests.Open(mine), yolo: true)!;
        Assert.False(changed.Yolo);
        // What its start needs is in the launch, for each of them as its record says.
        TerminalLaunchRequest Launch(TeamResume its, SavedPane of) => its.OnWindows(of, of.Team!.ResolvedDirectory, "pwsh.exe", of.SessionId);
        Assert.True(Launch(resume, pane).NeedsYolo && Launch(changed, mine).NeedsYolo);
        Assert.False(Launch(TeamResume.Of(ask, agent, TeamProfiles.Defaults(), SavedTeamTests.Open(ask), yolo: true)!, ask).NeedsYolo);
        Assert.Contains("YOLO mode is off", Assert.Throws<TeamRefusal>(() => TeamResume.Of(mine, agent, [], SavedTeamTests.Open(mine))).Message);
    }

    [Fact]
    public void ASubAgentInADistribution_IsResumedInYolo_ByTheAgentItsProfileWasDefinedFor()
    {
        const string folder = "/home/me/repo";
        SavedPane Pane(AgentDefinition agent, TeamProfile profile)
        {
            var pane = new SavedPane(SavedTeamTests.Pane, agent.Id, "Builder", folder, agent.HistoryDirectory, Host: Ubuntu) { Team = SavedTeamTests.Record(agent, profile, folder) };
            // As it is read again after a restart.
            var read = JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(pane))!;
            Assert.Null(SavedTeam.ProblemOf(read, SavedTeamTests.Open(read)));
            return read;
        }
        AgentDefinition[] agents = [OnUbuntu("codex"), OnUbuntu("claude")];
        foreach (var agent in agents)
        {
            var id = agent.ToolId + "-yolo";
            var there = TeamProfiles.On(Ubuntu, TeamProfiles.Merge(null, yolo: true), agents).Single(profile => profile.Id == id);
            var pane = Pane(agent, there);
            Assert.Equal(agent.ToolId, pane.Team!.Start.DefinedFor);
            Assert.True(pane.StartsYolo && pane.NeedsYolo);
            var resume = TeamResume.Of(pane, agent, [], SavedTeamTests.Open(pane), yolo: true)!;
            Assert.True(resume.Yolo);
            Assert.Equal(agent.ToolId == "codex", resume.ForHost(pane, folder).Unconfined);
            Assert.Throws<TeamRefusal>(() => TeamResume.Of(pane, agent, [], SavedTeamTests.Open(pane)));
        }
        // The same words over the distribution's agent itself, which only the user can have written, are a custom profile's; so are changed ones.
        foreach (var changed in Changed(TeamProfiles.On(Ubuntu, TeamProfiles.Merge(null, yolo: true), agents).Single(profile => profile.Id == "codex-yolo")).Append(Yolo("codex-yolo") with { Agent = "wcodex" }))
        {
            var pane = Pane(agents[0], changed with { Agent = "wcodex" });
            Assert.True(pane.NeedsYolo && !pane.StartsYolo);
            Assert.Contains("was changed and still turns", Assert.Throws<TeamRefusal>(() => TeamResume.Of(pane, agents[0], [], SavedTeamTests.Open(pane), yolo: true)).Message);
        }
        // Claude Code, which has no confinement of SicTerm's there, is refused the same, started or resumed.
        foreach (var changed in Changed(TeamProfiles.On(Ubuntu, TeamProfiles.Merge(null, yolo: true), agents).Single(profile => profile.Id == "claude-yolo")))
        {
            Assert.Contains("was changed and still turns", Assert.Throws<TeamRefusal>(() => HostChildOptions.Check(agents[1], changed, yolo: true)).Message);
            var pane = Pane(agents[1], changed);
            Assert.Throws<TeamRefusal>(() => TeamResume.Of(pane, agents[1], [], SavedTeamTests.Open(pane), yolo: true));
        }
        // A built-in of any other level is told again too, and a record that names an agent SicTerm did not define the profile for is damaged.
        var ask = Pane(agents[0], TeamProfiles.On(Ubuntu, TeamProfiles.Defaults(), agents).Single(profile => profile.Id == "codex-ask"));
        Assert.Equal(TeamLevel.Ask, TeamTiers.Level(TeamResume.Of(ask, agents[0], [], SavedTeamTests.Open(ask))!.Profile, "codex"));
        var forged = ask with { Team = ask.Team! with { Start = ask.Team.Start with { DefinedFor = "claude" } } };
        Assert.NotNull(SavedTeam.ProblemOf(forged, SavedTeamTests.Open(forged)));
    }

    // ---- the process of a pane ----

    private const string Off = "off", Held = "held", Removed = "removed";

    /// <summary>The last question of a pane started in YOLO, its beginning kept in <paramref name="launch"/>.</summary>
    private static string? Begin(AppPreferences settings, FirstLaunch launch, Func<string?>? checks = null, bool needs = true) =>
        YoloLaunch.Begin(settings, needs, Off, checks, () => launch.TryBegin() ? null : Held);

    [Fact]
    public void AYoloPane_BeginsWhileItIsOn_AndAnyOtherWhateverItIs()
    {
        var settings = new AppPreferences { AllowYoloMode = true };
        Assert.Null(Begin(settings, new()));
        Assert.Null(YoloLaunch.Begin(settings, true, Off));
        settings.AllowYoloMode = false;
        var refused = new FirstLaunch();
        Assert.Equal(Off, Begin(settings, refused));
        // Nothing of it has begun.
        Assert.True(refused.Hold());
        Assert.Equal(Off, YoloLaunch.Begin(settings, true, Off));
        Assert.Null(Begin(settings, new(), needs: false));
        // What else refuses it counts, and comes first.
        var removed = new FirstLaunch();
        Assert.Equal(Removed, Begin(settings, removed, () => Removed));
        Assert.True(removed.Hold());
        var held = new FirstLaunch();
        held.Hold();
        Assert.Equal(Held, Begin(new() { AllowYoloMode = true }, held));
    }

    [Fact]
    public async Task TurnedOffWhileTheCatalogIsRead_TheProcessIsNeverMade()
    {
        var settings = new AppPreferences { AllowYoloMode = true };
        using var reading = new ManualResetEventSlim();
        using var answer = new ManualResetEventSlim();
        var launch = new FirstLaunch();
        var made = false;
        var start = Task.Factory.StartNew(() =>
        {
            var refused = Begin(settings, launch, () => { reading.Set(); Assert.True(answer.Wait(TimeSpan.FromSeconds(10))); return null; });
            made = refused is null;
            return refused;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
        // The read holds nothing that the switch waits for: the window goes on while the catalog is busy.
        await Task.Run(() => settings.AllowYoloMode = false).WaitAsync(TimeSpan.FromSeconds(10));
        answer.Set();
        Assert.Equal(Off, await start.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(made);
        Assert.True(launch.Hold());
    }

    [Fact]
    public async Task TurningItOff_WaitsForALaunchThatIsBeginning_AndFindsItBegun()
    {
        var settings = new AppPreferences { AllowYoloMode = true };
        var launch = new FirstLaunch();
        var off = Task.CompletedTask;
        using var turning = new ManualResetEventSlim();
        Assert.Null(YoloLaunch.Begin(settings, true, Off, begins: () =>
        {
            off = Task.Factory.StartNew(() => { turning.Set(); settings.AllowYoloMode = false; }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(turning.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(off.Wait(TimeSpan.FromMilliseconds(200)));
            Assert.True(settings.AllowYoloMode);
            return launch.TryBegin() ? null : Held;
        }));
        await off.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(launch.Hold());
        Assert.Equal(Off, Begin(settings, new()));
    }

    /// <summary>Linking a pane at rest to another conversation clears its YOLO (LinkPaneAsync) while the arguments that have it wait to be started.</summary>
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    [InlineData("grok")]
    [InlineData("opencode")]
    public void ALaunchBuiltInYolo_IsRefusedOnceTheModeIsOff_WhateverBecameOfItsPane(string tool)
    {
        var session = FreshStart.NewIdentity(tool, DateTimeOffset.UtcNow);
        var pane = new SavedPane("p1", tool, "T", @"C:\w", @"C:\h", session) { Yolo = true };
        TerminalLaunchRequest Build() => AgentLaunchBuilder.Build("pwsh.exe", Agent(tool), pane.WorkingDirectory, newSessionId: AgentAdapters.Of(tool).AssignsSessionId ? session : null, yolo: pane.Yolo);
        var launch = Build();
        pane = pane with { SessionId = null, Yolo = false };
        Assert.False(pane.NeedsYolo);
        Assert.Contains(YoloLaunch.Flags(tool)![^1], Text(launch));
        Assert.Equal(Off, YoloLaunch.Begin(new() { AllowYoloMode = false }, launch.NeedsYolo, Off));
        Assert.Null(YoloLaunch.Begin(new() { AllowYoloMode = true }, launch.NeedsYolo, Off));
        // As the terminal is given it, at its own size.
        Assert.True((launch with { Columns = 80, Rows = 25 }).NeedsYolo);
        // Nor is one built without it held up by a pane that says otherwise later.
        var ordinary = Build();
        pane = pane with { Yolo = true };
        Assert.DoesNotContain(YoloLaunch.Flags(tool)![^1], Text(ordinary));
        Assert.Null(YoloLaunch.Begin(new() { AllowYoloMode = false }, ordinary.NeedsYolo, Off));
    }

    // ---- the app's own part ----

    private static string Source(string file) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");

    [Fact]
    public void App_AsksTheLaunchAndNotThePane_AsTheProcessIsMade()
    {
        var yolo = Source("MainWindow.Yolo.cs");
        var begin = yolo[yolo.IndexOf("private string? BeginPane(", StringComparison.Ordinal)..];
        begin = begin[..begin.IndexOf(";\n", StringComparison.Ordinal)];
        Assert.Contains("YoloLaunch.Begin(_preferences, launch.NeedsYolo, off, checks,", begin);
        Assert.DoesNotContain("Descriptor.NeedsYolo", begin);
        Assert.DoesNotContain("Descriptor.Yolo", begin);
        // Every start that asks it hands over the very launch it starts.
        var start = Source("MainWindow.Start.cs");
        Assert.Equal(2, Count(start, "BeginPane("));
        Assert.Equal(2, Count(start, "BeginPane(pane, launch, "));
        Assert.Equal(2, Count(start, "pane.StartAsync(launch, "));
    }

    [Fact]
    public void App_AsksBeforeItIsOn_AndTicksNothingBeforehand()
    {
        var yolo = Source("MainWindow.Yolo.cs");
        Assert.Contains("if (!on || await ConfirmYoloAsync()) SetAllowYoloMode(on);", yolo);
        Assert.Contains("dialog.DefaultButton = ContentDialogButton.Close;", yolo);
        // The box is not there while it is off, and never ticked beforehand.
        Assert.Contains("_preferences.AllowYoloMode ? new CheckBox { Content = \"YOLO (skip permissions)\" } : null;", Source("MainWindow.Dialogs.cs"));
    }
}
