using System.Text.Json;
using Sic.Core.Agents;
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
        foreach (var profile in new[] { Yolo(id), Yolo(id) with { AllowSpawn = false }, Yolo(id) with { Arguments = [] }, new("mine-yolo", "Mine", Yolo(id).Agent, [], "Mine", true) })
            Assert.Equal(TeamRefusal.YoloOff, Ask(profile, yolo: false).Reason);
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
        foreach (var other in new[] { There("codex-yolo") with { Id = "mine" }, There("codex-yolo") with { Id = "mine-yolo" }, There("codex-yolo") with { Arguments = ["--dangerously-bypass-approvals-and-sandbox", "--search"] } })
            Assert.Throws<TeamRefusal>(() => HostChildOptions.Check(codex, other, yolo: true));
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
        Assert.False(ask.StartsYolo);
    }

    // ---- the app's own part ----

    private static string Source(string file) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");

    [Fact]
    public void App_AsksBeforeItIsOn_AndLooksAgainAsEachProcessIsMade()
    {
        var yolo = Source("MainWindow.Yolo.cs");
        Assert.Contains("if (!on || await ConfirmYoloAsync()) SetAllowYoloMode(on);", yolo);
        Assert.Contains("dialog.DefaultButton = ContentDialogButton.Close;", yolo);
        Assert.Contains("pane.Descriptor.StartsYolo && !_preferences.AllowYoloMode ? YoloResumeOff : null", yolo);
        var start = Source("MainWindow.Start.cs");
        // A new session's process, and every other's of a pane.
        Assert.Contains("refusal: () => YoloRefusal(pane) is null ? null : YoloLaunch.OffText)", start);
        Assert.Contains("refusal: () => YoloRefusal(pane) ?? held?.Invoke()", start);
        // The box is not there while it is off, and never ticked beforehand.
        Assert.Contains("_preferences.AllowYoloMode ? new CheckBox { Content = \"YOLO (skip permissions)\" } : null;", Source("MainWindow.Dialogs.cs"));
    }
}
