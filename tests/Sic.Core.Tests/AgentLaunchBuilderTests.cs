using System.Text;
using Sic.Core.Agents;
using Xunit;

namespace Sic.Core.Tests;

public sealed class AgentLaunchBuilderTests
{
    [Theory]
    [InlineData("claude", "--dangerously-skip-permissions --allowedTools private another --permission-mode=auto", "--dangerously-skip-permissions --allowedTools --permission-mode")]
    [InlineData("claude", "--allow-dangerously-skip-permissions --allowed-tools=private --permission-prompts host", "--allow-dangerously-skip-permissions --allowed-tools --permission-prompts")]
    [InlineData("codex", "-anever -s=danger-full-access --approve-for-me --config approval_policy=private --yolo", "-a -s --approve-for-me --config --yolo")]
    [InlineData("codex", "--dangerously-bypass-approvals-and-sandbox -cprivate --ask-for-approval never --add-dir private", "--dangerously-bypass-approvals-and-sandbox -c --ask-for-approval --add-dir")]
    [InlineData("agy", "--mode auto --add-dir private --dangerously-skip-permissions", "--mode --add-dir --dangerously-skip-permissions")]
    [InlineData("agy", "-mode auto -add-dir private -dangerously-skip-permissions", "--mode --add-dir --dangerously-skip-permissions")]
    [InlineData("grok", "--allow private --sandbox disabled --permission-mode auto", "--allow --sandbox --permission-mode")]
    [InlineData("opencode", "--auto", "--auto")]
    public void Follower_UsesOnlyProfilePermissions_ReportsOnlyOptionNames(string tool, string options, string names)
    {
        var home = tool == "agy" ? BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) : Path.Combine(Path.GetTempPath(), tool);
        var agent = new AgentDefinition("custom", "Custom", tool, [.. options.Split(' '), "--model", "my-model"], home, Tool: tool);
        var ignored = new List<string>();
        var profile = Teams.TeamProfiles.Defaults().First(profile => profile.Agent == tool);
        var request = AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(), follower: true, ignoredOptions: ignored,
            newSessionId: tool == "grok" ? Guid.NewGuid().ToString("D") : null, extraArguments: profile.Arguments);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
        Assert.Equal(names.Split(' '), ignored);
        Assert.DoesNotContain("private", script);
        Assert.DoesNotContain("'another'", script);
        Assert.Contains("'--model' 'my-model'", script);
        foreach (var arg in profile.Arguments) Assert.Contains("'" + arg + "'", script);
        foreach (var arg in options.Split(' ').Except(profile.Arguments)) Assert.DoesNotContain("'" + arg + "'", script);
    }

    [Theory]
    [InlineData("claude", "--restricted --disallowedTools WebFetch Bash --disallowed-tools=Edit --tools Read Grep --setting-sources user --permission-prompts none")]
    [InlineData("agy", "--sandbox")]
    [InlineData("agy", "--sandbox=true")]
    [InlineData("grok", "--deny Bash --disallowedTools WebFetch --disallowed-tools=Edit --tools Read --sandbox enabled")]
    [InlineData("codex", "--strict-config -c model_provider=custom --config=model_reasoning_effort=medium -cmodel_verbosity=low -c=model=custom")]
    [InlineData("opencode", "--standalone")]
    public void Follower_KeepsRestrictionsAndModelSettings(string tool, string options)
    {
        var args = options.Split(' ');
        var ignored = new List<string>();
        var profile = Teams.TeamProfiles.Defaults().First(item => item.Agent == tool);
        Assert.Equal(args, Teams.TeamLaunch.FollowerArguments(tool, args, ignored, profile.Arguments));
        Assert.Empty(ignored);
    }

    [Theory]
    [InlineData("claude", "--allowedTools private another --permission-mode auto --add-dir=private", "--allowedTools --permission-mode --add-dir")]
    [InlineData("agy", "--mode=auto --add-dir private --sandbox=false", "--mode --add-dir --sandbox")]
    [InlineData("agy", "-mode=auto -add-dir private -sandbox=false", "--mode --add-dir --sandbox")]
    [InlineData("agy", "-mode auto -add-dir=private -Dangerously-Skip-Permissions", "--mode --add-dir --Dangerously-Skip-Permissions")]
    [InlineData("codex", "-a never -s danger-full-access --config sandbox_mode=private -c approval_policy=private", "-a -s --config -c")]
    [InlineData("grok", "--allow private --allowed-tools=private --add-dir private --permission-mode auto", "--allow --allowed-tools --add-dir --permission-mode")]
    public void Follower_RemovesValuesButLeavesFollowingOption(string tool, string options, string names)
    {
        var ignored = new List<string>();
        var kept = Teams.TeamLaunch.FollowerArguments(tool, [.. options.Split(' '), "--model", "keep"], ignored, []);
        Assert.Equal(["--model", "keep"], kept);
        Assert.Equal(names.Split(' '), ignored);
    }

    private static string[] ProfileArguments(string id) => Teams.TeamProfiles.Defaults().Single(item => item.Id == id).Arguments;

    [Theory]
    [InlineData("-s read-only", "-s")]
    [InlineData("--sandbox=read-only", "--sandbox")]
    [InlineData("-sread-only", "-s")]
    [InlineData("-s workspace-write", "-s")]
    [InlineData("--sandbox danger-full-access", "--sandbox")]
    [InlineData("-a on-request -s workspace-write", "-a -s")]
    public void Follower_CodexReadOnlyKeepsItsOwnSandbox_WhateverSettingsGive(string options, string names)
    {
        var ignored = new List<string>();
        var kept = Teams.TeamLaunch.FollowerArguments("codex", [.. options.Split(' '), "--model", "keep"], ignored, ProfileArguments("codex-read-only"));
        Assert.Equal(["--model", "keep"], kept);
        Assert.Equal(names.Split(' '), ignored);
    }

    [Fact]
    public void Follower_CodexReadOnlyLaunchRunsInTheReadOnlySandbox()
    {
        var profile = ProfileArguments("codex-read-only");
        Assert.Equal(["--sandbox", "read-only", "--ask-for-approval", "never"], profile);
        var agent = new AgentDefinition("codex", "Codex", "codex", ["-s", "workspace-write", "--model", "my-model"], Path.Combine(Path.GetTempPath(), "codex"));
        var ignored = new List<string>();
        var request = AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(), follower: true, ignoredOptions: ignored, extraArguments: profile);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
        Assert.Contains("'--sandbox' 'read-only' '--ask-for-approval' 'never'", script);
        Assert.DoesNotContain("workspace-write", script);
        Assert.Equal(["-s"], ignored);
        // Settings' read-only beside a profile that names another sandbox is refused, never widened.
        Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("codex", ["-s", "read-only"], ProfileArguments("codex-ask")));
    }

    [Theory]
    [InlineData("agy-plan", "--mode plan", "--mode")]
    [InlineData("agy-plan", "--mode=auto", "--mode")]
    [InlineData("agy-plan", "-mode=auto", "--mode")]
    [InlineData("agy-auto", "-mode accept-edits", "--mode")]
    [InlineData("agy-plan", "--mode accept-edits", "--mode")]
    [InlineData("agy-auto", "--mode accept-edits", "--mode")]
    public void Follower_AntigravityModeFromSettingsLeavesTheProfilesMode(string id, string options, string names)
    {
        var ignored = new List<string>();
        Assert.Empty(Teams.TeamLaunch.FollowerArguments("agy", options.Split(' '), ignored, ProfileArguments(id)));
        Assert.Equal(names.Split(' '), ignored);
    }

    [Fact]
    public void Follower_AntigravityPlanFromSettingsIsKeptOrRefused_NeverWidened()
    {
        // A profile with no mode of its own keeps the user's plan mode.
        var ignored = new List<string>();
        Assert.Equal(["--mode", "plan"], Teams.TeamLaunch.FollowerArguments("agy", ["--mode", "plan"], ignored, []));
        Assert.Empty(ignored);
        // Beside a profile that names another mode it is refused rather than dropped.
        foreach (var id in new[] { "agy-accept-edits", "agy-auto", "agy-opus" })
            Assert.Contains("--mode", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("agy", ["--mode=plan"], ProfileArguments(id))).Message);
        Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("agy", ["--mode", "other"], ProfileArguments("agy-plan")));
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("devbox")]
    [InlineData("read-only")]
    [InlineData("strict")]
    [InlineData("enabled")]
    public void Follower_GrokSandboxRestrictionsFromSettingsAreKept(string sandbox)
    {
        var ignored = new List<string>();
        Assert.Equal(["--sandbox", sandbox], Teams.TeamLaunch.FollowerArguments("grok", ["--sandbox", sandbox], ignored, ProfileArguments("grok-default")));
        Assert.Equal(["--sandbox=" + sandbox], Teams.TeamLaunch.FollowerArguments("grok", ["--sandbox=" + sandbox], ignored, ProfileArguments("grok-auto")));
        Assert.Empty(ignored);
        // A profile naming the same sandbox carries it alone; another one is refused.
        Assert.Empty(Teams.TeamLaunch.FollowerArguments("grok", ["--sandbox", sandbox], ignored, ["--sandbox", sandbox]));
        Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("grok", ["--sandbox", sandbox], ["--sandbox", sandbox == "strict" ? "workspace" : "strict"]));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("disabled")]
    public void Follower_GrokSandboxOffFromSettingsIsDropped_AndRefusedFromAProfile(string sandbox)
    {
        var ignored = new List<string>();
        Assert.Equal(["--model", "keep"], Teams.TeamLaunch.FollowerArguments("grok", ["--sandbox", sandbox, "--model", "keep"], ignored, ProfileArguments("grok-auto")));
        Assert.Equal(["--sandbox"], ignored);
        Assert.Null(GrokLaunch.Problem(["--sandbox", sandbox], follower: false));
        Assert.Equal("A Grok sub-agent's sandbox cannot be disabled.", GrokLaunch.Problem(["--sandbox", sandbox], follower: true));
    }

    [Theory]
    [InlineData("--sandbox=my-profile")]
    [InlineData("--sandbox", "my-profile")]
    [InlineData("--sandbox", "workspace-write")]
    [InlineData("--sandbox=Strict")]
    public void Follower_GrokProfileSandboxOutsideTheAllowlistIsRefusedAtLaunch(params string[] profile)
    {
        // Settings name no sandbox, so nothing reconciles it: the final check of what the sub-agent runs refuses it.
        Assert.Empty(Teams.TeamLaunch.FollowerArguments("grok", [], null, profile));
        Assert.StartsWith("A Grok sub-agent's sandbox cannot be ", GrokLaunch.Problem(profile, follower: true));
        Assert.Null(GrokLaunch.Problem(profile, follower: false));
        var agent = new AgentDefinition("grok", "Grok", "grok", [], Path.Combine(Path.GetTempPath(), "grok-home"));
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(), follower: true, newSessionId: Guid.NewGuid().ToString("D"), extraArguments: profile));
    }

    [Theory]
    [InlineData("--sandbox", "strict", "--sandbox", "workspace")]
    [InlineData("--sandbox=strict", "--sandbox=workspace")]
    [InlineData("--sandbox=strict", "--sandbox", "workspace")]
    [InlineData("--sandbox", "strict", "--sandbox=strict")]
    public void Follower_GrokSandboxNamedTwiceIsRefused(params string[] options)
    {
        Assert.Equal("Grok's options name the sandbox more than once.", GrokLaunch.Problem(options, follower: true));
        Assert.Equal("Grok's options name the sandbox more than once.", GrokLaunch.Problem(options, follower: false));
        // Twice in Settings, twice in the profile, or once in each with different names: refused before anything starts.
        Assert.Contains("--sandbox", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("grok", options, ProfileArguments("grok-default"))).Message);
        Assert.Contains("--sandbox", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("grok", [], options)).Message);
        Assert.Contains("--sandbox", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("grok", ["--sandbox", "strict"], options)).Message);
    }

    [Fact]
    public void Follower_AntigravityConflictingModesAreRefused()
    {
        string[] twoModes = ["--mode", "plan", "--mode", "auto"];
        Assert.Contains("--mode", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("agy", [], twoModes)).Message);
        Assert.Contains("--mode", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("agy", ["--mode", "plan"], twoModes)).Message);
        Assert.Contains("--mode", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("agy", ["--mode=plan"], ["--mode=plan", "--mode=accept-edits"])).Message);
        // The same mode twice from Settings, beside a profile with none, conflicts with nothing.
        Assert.Equal(["--mode", "plan", "--mode=plan"], Teams.TeamLaunch.CheckFollowerOptions("agy", ["--mode", "plan", "--mode=plan"], []));
        // A Settings mode the profile overrides is dropped, so it never conflicts.
        Assert.Empty(Teams.TeamLaunch.CheckFollowerOptions("agy", ["--mode", "auto"], ProfileArguments("agy-plan")));
        // With one dash, as Antigravity takes it too, the same.
        Assert.Contains("--mode", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("agy", [], ["-mode", "plan", "--mode", "auto"])).Message);
        Assert.Contains("--mode", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("agy", ["-mode=plan"], ["--mode=plan", "-mode=accept-edits"])).Message);
        Assert.Empty(Teams.TeamLaunch.CheckFollowerOptions("agy", ["-mode", "auto"], ProfileArguments("agy-plan")));
    }

    [Fact]
    public void Follower_AntigravitySwitchWithOneDash_IsRemovedAsWithTwo()
    {
        var ignored = new List<string>();
        Assert.Equal(["keep"], Teams.TeamLaunch.FollowerArguments("agy", ["-dangerously-skip-permissions", "keep"], ignored, []));
        Assert.Equal(["--dangerously-skip-permissions"], ignored);
        // The sandbox and other restrictions stay, now with the two dashes the rest are compared by.
        Assert.Equal(["--sandbox", "--sandbox=true"], Teams.TeamLaunch.FollowerArguments("agy", ["-sandbox", "-sandbox=true"], ignored, []));
    }

    [Theory]
    [InlineData("agy", "-10", "-10")]
    [InlineData("agy", "-1.5", "-1.5")]
    [InlineData("agy", "-_x", "-_x")]
    [InlineData("agy", "-p", "-p")]
    [InlineData("agy", "-", "-")]
    [InlineData("agy", "--mode", "--mode")]
    [InlineData("agy", "-mode=plan", "--mode=plan")]
    [InlineData("agy", "-Mode", "--Mode")]
    [InlineData("claude", "-mode", "-mode")]
    public void AWordWithOneDash_IsALongOptionOfAntigravitysOnlyWhenItBeginsWithALetter(string tool, string word, string expected) =>
        Assert.Equal(expected, Teams.LaunchFolder.LongForm(tool, word));

    /// <summary>Saved with the pane, read again and resumed: the options are given as they were, by the names they are compared by.</summary>
    [Fact]
    public void SavedStart_AntigravityOptionsWithOneDash_ComeBackAsTheyWereGiven()
    {
        var home = BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var agent = new AgentDefinition("agy", "Antigravity", "agy", ["-model", "gemini-3-pro", "-sandbox", "-log-file=C:\\logs\\a private.txt"], home);
        var plan = Teams.TeamProfiles.Defaults().First(item => item.Id == "agy-plan") with { Arguments = ["-mode=plan"] };
        var pane = new State.SavedPane(SavedTeamTests.Pane, "agy", "Builder", @"C:\work\repo", home, SavedTeamTests.Session) { Team = SavedTeamTests.Record(agent, plan, @"C:\work\repo") };
        var written = System.Text.Json.JsonSerializer.Serialize(pane);
        Assert.DoesNotContain("private", written);
        var read = System.Text.Json.JsonSerializer.Deserialize<State.SavedPane>(written)!;
        var again = Teams.TeamResume.Of(read, agent, [plan], SavedTeamTests.Open(read))!;
        Assert.Empty(again.LeftOut);
        Assert.Equal(["--model", "gemini-3-pro", "--sandbox", "--log-file=C:\\logs\\a private.txt"], again.Agent.Arguments);
        Assert.Equal(["--mode=plan"], again.Profile.Arguments);
        // Once more, from what was resumed.
        var twice = Teams.SavedStart.Of(again.Agent, again.Profile);
        Assert.Null(twice.Problem("agy"));
        Assert.True(twice.Allows("agy", [.. again.Agent.Arguments, .. again.Profile.Arguments]));
        // Settings has it with two dashes by now: the same option still.
        var renamed = agent with { Arguments = ["--log-file=C:\\logs\\a private.txt"] };
        Assert.Equal(again.Agent.Arguments, Teams.TeamResume.Of(read, renamed, [plan], SavedTeamTests.Open(read))!.Agent.Arguments);
    }

    [Theory]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("-dangerously-skip-permissions")]
    [InlineData("-mode=auto")]
    public void SavedStart_AntigravityWideningWithOneDash_DoesNotFitAPlanProfile(string option)
    {
        var plan = Teams.TeamProfiles.Defaults().First(item => item.Id == "agy-plan");
        var agent = new AgentDefinition("agy", "Antigravity", "agy", [], BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        var wider = plan with { Arguments = option.StartsWith("-mode", StringComparison.Ordinal) ? [option] : [.. plan.Arguments, option] };
        var saved = Teams.SavedStart.Of(agent, wider);
        Assert.Equal("its options are not those of its permission mode", saved.Problem("agy"));
        Assert.False(saved.Allows("agy", [option]));
        Assert.True(Teams.SavedStart.Of(agent, plan).Allows("agy", plan.Arguments));
    }

    [Theory]
    [InlineData("my-profile")]
    [InlineData("Workspace")]
    [InlineData("workspace-write")]
    public void Follower_GrokCustomOrUnknownSandboxIsRefused(string sandbox) =>
        Assert.Contains("--sandbox", Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions("grok", ["--sandbox", sandbox], ProfileArguments("grok-default"))).Message);

    [Theory]
    [InlineData("claude", "--dangerously-skip-permissions")]
    [InlineData("agy", "--dangerously-skip-permissions")]
    [InlineData("codex", "--approve-for-me")]
    [InlineData("grok", "--always-approve")]
    [InlineData("opencode", "--auto")]
    public void Follower_RemovedSwitchNeverTakesTheNextWord(string tool, string flag)
    {
        var ignored = new List<string>();
        Assert.Equal(["keep"], Teams.TeamLaunch.FollowerArguments(tool, [flag, "keep"], ignored, []));
        Assert.Equal([flag], ignored);
    }

    [Theory]
    [InlineData("agy", "--settings=private", "--settings")]
    [InlineData("agy", "-settings=private", "--settings")]
    [InlineData("agy", "-settings private", "--settings")]
    [InlineData("agy", "-agent private", "--agent")]
    [InlineData("agy", "-agent=private", "--agent")]
    [InlineData("agy", "-mode plan", "--mode")]
    [InlineData("agy", "--mode plan", "--mode")]
    [InlineData("claude", "--permission-mode=private", "--permission-mode")]
    [InlineData("grok", "--permission-mode dontAsk", "--permission-mode")]
    [InlineData("claude", "--agent private", "--agent")]
    [InlineData("grok", "--sandbox private", "--sandbox")]
    [InlineData("codex", "--profile=private", "--profile")]
    [InlineData("codex", "-sread-only", "-s")]
    [InlineData("codex", "--sandbox=private", "--sandbox")]
    public void Follower_RefusesAmbiguousOrConflictingOptionsByName(string tool, string options, string name)
    {
        var profile = Teams.TeamProfiles.Defaults().First(item => item.Agent == tool);
        var refusal = Assert.Throws<Teams.TeamRefusal>(() => Teams.TeamLaunch.CheckFollowerOptions(tool, options.Split(' '), profile.Arguments));
        Assert.Contains(name, refusal.Message);
        Assert.DoesNotContain("private", refusal.Message);
    }

    [Fact]
    public void Follower_DoesNotChangeStandaloneOrLoseModelPreferences()
    {
        var agent = new AgentDefinition("codex", "Codex", "codex", ["-c", "model_reasoning_effort=high", "-C", ".", "-a", "never"], Path.GetTempPath());
        string Script(bool follower) => Encoding.Unicode.GetString(Convert.FromBase64String(
            AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(), follower: follower).Arguments.Last()));
        Assert.Contains("'-c' 'model_reasoning_effort=high' '-C' '.'", Script(true));
        Assert.DoesNotContain("'never'", Script(true));
        Assert.Contains("'-a' 'never'", Script(false));
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build("pwsh", agent with { Arguments = ["--"] }, Path.GetTempPath(), follower: true));
    }

    [Theory]
    [InlineData("claude", "not-a-uuid")]
    [InlineData("codex", "0123456789ab4def8123456789abcdef")]
    [InlineData("opencode", "ses_custom")]
    [InlineData("opencode", "01234567-89ab-4def-8123-456789abcdef")]
    public void Build_RejectsAnInexactOrMalformedSessionId(string agentId, string id)
    {
        var agent = new AgentDefinition(agentId, agentId, agentId, [], Path.GetTempPath());
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, Path.GetTempPath(), resumeId: id));
    }

    [Fact]
    public void Build_NewClaudeConversationReceivesItsOwnIdentityAndHistoryHome()
    {
        const string id = "01234567-89ab-4def-8123-456789abcdef";
        var agent = new AgentDefinition("claude", "Claude Code", "claude", ["--verbose"], @"C:\history\claude");
        var request = AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, Path.GetTempPath(), newSessionId: id);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
        Assert.Contains("'--session-id' '" + id + "'", script);
        Assert.Equal(agent.HistoryDirectory, request.Environment!["CLAUDE_CONFIG_DIR"]);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("trailing separator")]
    [InlineData("other case")]
    [InlineData("forward slashes")]
    public void Build_ClaudeAtItsDefaultHomeRunsWithoutClaudeConfigDir(string form)
    {
        // Set, even to the default, CLAUDE_CONFIG_DIR moves Claude Code's global state, and its user-scope MCP servers with it.
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        home = form switch
        {
            "trailing separator" => home + Path.DirectorySeparatorChar,
            "other case" => home.ToUpperInvariant(),
            "forward slashes" => home.Replace('\\', '/') + "/",
            _ => home
        };
        var request = AgentLaunchBuilder.Build(@"C:\pwsh.exe", new AgentDefinition("claude", "Claude Code", "claude", [], home), Path.GetTempPath());
        Assert.True(request.Environment!.TryGetValue("CLAUDE_CONFIG_DIR", out var value));
        Assert.Null(value);
    }

    /// <summary>
    /// Codex at its default home runs without CODEX_HOME, so on a PC where it has never run it creates the folder itself: set,
    /// CODEX_HOME must name a folder that exists ("Error finding codex home"; a Windows Sandbox run, November 27, 2026). Any
    /// other home is named.
    /// </summary>
    [Theory]
    [InlineData(".codex", null)]
    [InlineData(@".codex\", null)]
    [InlineData(".CODEX", null)]
    [InlineData(".codex-work", ".codex-work")]
    public void Build_CodexAtItsDefaultHomeRunsWithoutCodexHome(string underProfile, string? expected)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var request = AgentLaunchBuilder.Build(@"C:\pwsh.exe", new AgentDefinition("codex", "Codex", "codex", [], Path.Combine(profile, underProfile)), Path.GetTempPath());
        Assert.True(request.Environment!.TryGetValue("CODEX_HOME", out var value));
        Assert.Equal(expected is null ? null : Path.Combine(profile, expected), value);
    }

    [Theory]
    [InlineData(".claude-work")]
    [InlineData(@".claude\isolated")]
    public void Build_ClaudeAtAnyOtherHomeIsPointedAtIt(string underProfile)
    {
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), underProfile);
        var request = AgentLaunchBuilder.Build(@"C:\pwsh.exe", new AgentDefinition("claude", "Claude Code", "claude", [], home), Path.GetTempPath());
        Assert.Equal(home, request.Environment!["CLAUDE_CONFIG_DIR"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("01234567-89ab-4def-8123-456789abcdef")]
    public void Build_CodexRunsInsideThePaneWithoutTheSharedDaemon(string? resumeId)
    {
        var agent = new AgentDefinition("codex", "Codex", "codex", [], Path.GetTempPath());
        var request = AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, Path.GetTempPath(), resumeId: resumeId);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
        Assert.EndsWith("'--no-daemon'; if ($null -ne $LASTEXITCODE) { exit $LASTEXITCODE }", script);
        if (resumeId is not null) Assert.Contains("'resume' '" + resumeId + "' '--cd' '.'", script);
        Assert.Equal(agent.HistoryDirectory, request.Environment!["CODEX_HOME"]);
        var explicitly = AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent with { Arguments = ["--no-daemon"] }, Path.GetTempPath(), resumeId: resumeId);
        var once = Encoding.Unicode.GetString(Convert.FromBase64String(explicitly.Arguments.Last()));
        Assert.Equal(1, once.Split("'--no-daemon'").Length - 1);
        var claude = AgentLaunchBuilder.Build(@"C:\pwsh.exe", new AgentDefinition("claude", "Claude", "claude", [], Path.GetTempPath()), Path.GetTempPath());
        Assert.DoesNotContain("--no-daemon", Encoding.Unicode.GetString(Convert.FromBase64String(claude.Arguments.Last())));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ses_ef18561f8ffeGZqmbqg6IknrnW")]
    public void Build_OpenCodeRunsItsOwnServerAndKeepsHistoryInTheChosenHome(string? resumeId)
    {
        var agent = new AgentDefinition("opencode", "OpenCode", "opencode", [], @"C:\history\share\opencode\");
        var newId = resumeId is null ? OpenCodeSessionIds.New(DateTimeOffset.UtcNow) : null;
        var request = AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, Path.GetTempPath(), resumeId: resumeId, newSessionId: newId);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
        Assert.Contains("'--session' '" + (resumeId ?? newId) + "'", script);
        Assert.EndsWith("'--standalone'; if ($null -ne $LASTEXITCODE) { exit $LASTEXITCODE }", script);
        Assert.Equal(@"C:\history\share", request.Environment!["XDG_DATA_HOME"]);
        var explicitly = AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent with { Arguments = ["--standalone"] }, Path.GetTempPath(), resumeId: resumeId, newSessionId: newId);
        Assert.Equal(1, Encoding.Unicode.GetString(Convert.FromBase64String(explicitly.Arguments.Last())).Split("'--standalone'").Length - 1);
        // The version check runs before OpenCode itself, in the pane's PowerShell, and only for OpenCode.
        Assert.Contains(AgentLaunchBuilder.OpenCodeVersionCheck("opencode") + " & 'opencode'", script);
        var claude = AgentLaunchBuilder.Build(@"C:\pwsh.exe", new AgentDefinition("claude", "Claude", "claude", [], Path.GetTempPath()), Path.GetTempPath());
        Assert.DoesNotContain("--version", Encoding.Unicode.GetString(Convert.FromBase64String(claude.Arguments.Last())));
    }

    private static string PowerShell => TestShells.PowerShell;

    /// <summary>
    /// The launch script, run in PowerShell against a stand-in opencode on PATH: a 1.x answers "--version" the way 1.18.35
    /// does and would print its help to anything else, and 2.0 answers the way 2.0.26 does and is then started with the
    /// session arguments. Stderr noise around the version is ignored, as the real command's would be.
    /// </summary>
    [Theory]
    [InlineData("1.18.35", false)]
    [InlineData("opencode v2.0.26", true)]
    public async Task Build_OpenCodeBefore2ExplainsItselfInThePaneInsteadOfStarting(string version, bool starts)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-opencode-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "opencode.ps1"),
                "if ($args -contains '--version') { [Console]::Error.WriteLine('noise'); '" + version + "'; exit 0 }\n" +
                "'STARTED ' + ($args -join ' '); exit 7\n");
            var agent = new AgentDefinition("opencode", "OpenCode", "opencode", [], Path.Combine(folder, "share", "opencode"));
            var request = AgentLaunchBuilder.Build(PowerShell, agent, folder, newSessionId: OpenCodeSessionIds.New(DateTimeOffset.UtcNow), loadProfile: false);
            var start = new System.Diagnostics.ProcessStartInfo(request.Executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = request.WorkingDirectory
            };
            // The stand-in is a script: run where scripts may, so the test is the version check in either PowerShell
            // (Build_AnNpmInstallStartsWhereThePolicyRefusesScripts is the one about the policy).
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("RemoteSigned");
            foreach (var argument in request.Arguments) start.ArgumentList.Add(argument);
            start.Environment["PATH"] = folder + ";" + Environment.GetEnvironmentVariable("PATH");
            start.Environment.Remove("PSModulePath");
            foreach (var (key, value) in request.Environment!) if (value is not null) start.Environment[key] = value;
            using var process = System.Diagnostics.Process.Start(start)!;
            // Read together: a long error on stderr would otherwise fill its pipe while stdout is read to its end.
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            await errors;
            Assert.True(process.WaitForExit(30_000), "PowerShell did not finish.");
            if (starts)
            {
                Assert.Contains("STARTED --session ses_", output);
                Assert.Contains("--standalone", output);
                Assert.DoesNotContain("SicTerm needs OpenCode", output);
                Assert.Equal(7, process.ExitCode);
            }
            else
            {
                Assert.Contains("SicTerm needs OpenCode 2.0 or later, and opencode (" + Path.Combine(folder, "opencode.ps1") + ") reports: 1.18.35", output);
                Assert.Contains("@opencode/cli", output);
                Assert.DoesNotContain("STARTED", output);
                Assert.Equal(1, process.ExitCode);
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static string WindowsPowerShell => TestShells.WindowsPowerShell;

    /// <summary>
    /// The launch script against npm's three shims for a tool (sh, .cmd and .ps1, stand-ins here), in PowerShell 7 and in Windows
    /// PowerShell 5.1, which a PC without PowerShell 7 runs every pane in. Where the execution policy allows scripts the .ps1
    /// runs, as PowerShell resolves the name; under Restricted, Windows 11's default for 5.1, the .cmd runs instead of the
    /// refusal. The .cmd writes to stderr around its version, as a native program can, through the version check's 2>&amp;1.
    /// </summary>
    [Theory]
    [InlineData("7", "RemoteSigned", "PS1", "opencode v2.0.26")]
    [InlineData("7", "Restricted", "CMD", "opencode v2.0.26")]
    [InlineData("5.1", "RemoteSigned", "PS1", "opencode v2.0.26")]
    [InlineData("5.1", "Restricted", "CMD", "opencode v2.0.26")]
    [InlineData("5.1", "Restricted", "CMD", "1.18.35")]
    public async Task Build_AnNpmInstallStartsWhereThePolicyRefusesScripts(string version, string policy, string runs, string answer)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-shims-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "opencode"), "#!/bin/sh\necho SH-STARTED\n");
            File.WriteAllText(Path.Combine(folder, "opencode.cmd"),
                "@echo off\r\nif \"%~1\"==\"--version\" (echo noise 1>&2& echo " + answer + "& exit /b 0)\r\necho CMD-STARTED %* NDC=%NoDefaultCurrentDirectoryInExePath%\r\nexit /b 7\r\n");
            File.WriteAllText(Path.Combine(folder, "opencode.ps1"),
                "if ($args -contains '--version') { '" + answer + "'; exit 0 }\n'PS1-STARTED ' + ($args -join ' '); exit 7\n");
            var agent = new AgentDefinition("opencode", "OpenCode", "opencode", [], Path.Combine(folder, "share", "opencode"));
            var request = AgentLaunchBuilder.Build(version == "7" ? PowerShell : WindowsPowerShell, agent, folder,
                newSessionId: OpenCodeSessionIds.New(DateTimeOffset.UtcNow), loadProfile: false);
            var start = new System.Diagnostics.ProcessStartInfo(request.Executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = request.WorkingDirectory
            };
            // The policy for this process only, ahead of the script, as a machine's own would be.
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add(policy);
            foreach (var argument in request.Arguments) start.ArgumentList.Add(argument);
            start.Environment["PATH"] = folder + ";" + Environment.GetEnvironmentVariable("PATH");
            // Inherited from a PowerShell 7 that started the tests, its module path points 5.1 at 7's modules.
            start.Environment.Remove("PSModulePath");
            // Claude Code sets it for its own shell, and tests it started would inherit it: the pane's own setting is what is tested.
            start.Environment.Remove("NoDefaultCurrentDirectoryInExePath");
            foreach (var (key, value) in request.Environment!) if (value is not null) start.Environment[key] = value;
            using var process = System.Diagnostics.Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            Assert.True(process.WaitForExit(30_000), "PowerShell did not finish.");
            Assert.DoesNotContain("SH-STARTED", output);
            if (answer.StartsWith('1'))
            {
                // The explanation names the program that answered, the .cmd behind the alias.
                Assert.True(output.Contains("SicTerm needs OpenCode 2.0 or later, and opencode (" + Path.Combine(folder, "opencode." + runs.ToLowerInvariant()) + ") reports: 1.18.35",
                    StringComparison.Ordinal), "Output: " + output + "\nErrors: " + await errors);
                Assert.DoesNotContain("-STARTED", output);
                Assert.Equal(1, process.ExitCode);
                return;
            }
            Assert.True(output.Contains(runs + "-STARTED --session ses_", StringComparison.Ordinal), "Output: " + output + "\nErrors: " + await errors);
            Assert.Contains("--standalone", output);
            // The .cmd reached through the alias runs with the current folder off cmd.exe's search, so a node.exe planted in
            // the session's folder is not found ahead of the real one.
            if (runs == "CMD") Assert.Contains("NDC=1", output);
            Assert.DoesNotContain("SicTerm needs OpenCode", output);
            Assert.Equal(7, process.ExitCode);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData(@"C:\history\opencode-data")]
    [InlineData(@"C:\")]
    public void Build_RefusesAnOpenCodeHomeThatXdgDataHomeCannotName(string home)
    {
        var agent = new AgentDefinition("opencode", "OpenCode", "opencode", [], home);
        Assert.Throws<InvalidDataException>(() => AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, Path.GetTempPath()));
    }

    [Fact]
    public void Build_OnlyClaudeAndOpenCodeTakeANewSessionId()
    {
        var codex = new AgentDefinition("codex", "Codex", "codex", [], Path.GetTempPath());
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build(@"C:\pwsh.exe", codex, Path.GetTempPath(), newSessionId: "01234567-89ab-4def-8123-456789abcdef"));
        var opencode = new AgentDefinition("opencode", "OpenCode", "opencode", [], @"C:\history\opencode");
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build(@"C:\pwsh.exe", opencode, Path.GetTempPath(), newSessionId: "01234567-89ab-4def-8123-456789abcdef"));
    }

    [Fact]
    public void OpenCodeSessionIds_AreMadeAsOpenCodeMakesThemSoNewerSortsFirst()
    {
        // Recorded from OpenCode 2.0.23: ses_ef18561f8ffe… was made 8 ms before its time_created, with counter 1; SIC's counter is 0.
        var id = OpenCodeSessionIds.New(DateTimeOffset.FromUnixTimeMilliseconds(1791244279303));
        Assert.StartsWith("ses_ef18561f8fff", id);
        Assert.True(OpenCodeSessionIds.IsValid(id));
        var later = OpenCodeSessionIds.New(DateTimeOffset.FromUnixTimeMilliseconds(1791244279304));
        Assert.True(string.CompareOrdinal(later, id) < 0);
    }

    [Fact]
    public void BuiltInAgents_MergeAddsOnlyTheAgentsASavedListLacks()
    {
        var builtIn = BuiltInAgents.Create(@"C:\Users\someone");
        // Saved in the old order, OpenCode first, with an agent of the user's own: the built-ins come in Create's order, settings kept.
        AgentDefinition[] saved = [builtIn[4], builtIn[1] with { Executable = "claude-custom" }, new("copilot", "Copilot", "copilot", [], @"C:\copilot", true)];
        var merged = BuiltInAgents.Merge(saved, builtIn);
        Assert.Equal(["agy", "claude", "codex", "grok", "opencode", "copilot"], merged.Select(agent => agent.Id));
        Assert.Equal("claude-custom", merged[1].Executable);
        Assert.Equal("opencode", Path.GetFileName(merged[4].HistoryDirectory));
        Assert.Equal(BuiltInAgents.GrokHome(@"C:\Users\someone"), merged[3].HistoryDirectory);
        Assert.Equal(@"C:\Users\someone\.gemini\antigravity-cli", merged[0].HistoryDirectory);
        Assert.All(builtIn, agent => Assert.Null(agent.Enabled));
        Assert.Null(merged[4].Enabled);
    }

    [Theory]
    [InlineData(@"..\..\x")]
    [InlineData("a b --open C:\\")]
    [InlineData("Copilot")]
    [InlineData("")]
    public void BuiltInAgents_MergeDropsASavedAgentWhoseIdIsNotAWord(string id)
    {
        var builtIn = BuiltInAgents.Create(@"C:\Users\someone");
        var merged = BuiltInAgents.Merge([new(id, "Other", "other", [], @"C:\other", true)], builtIn);
        Assert.Equal(["agy", "claude", "codex", "grok", "opencode"], merged.Select(agent => agent.Id));
        Assert.False(BuiltInAgents.IsWellFormedId(id));
    }

    [Fact]
    public void BuiltInAgents_DecideTurnsOnOnlyUndecidedAgentsDetectionFound()
    {
        AgentDefinition Agent(string id, bool? enabled) => new(id, id, id, [], @"C:\h\" + id, enabled);
        AgentDefinition[] agents = [Agent("grok", true), Agent("claude", false), Agent("codex", null), Agent("opencode", null), Agent("copilot", null)];
        var found = new Dictionary<string, bool> { ["grok"] = false, ["claude"] = true, ["codex"] = true, ["opencode"] = false };
        var decided = BuiltInAgents.Decide(agents, id => found.TryGetValue(id, out var value) ? value : null)!;
        // OpenCode, not found, stays undecided rather than off: it is turned on once it is installed and found.
        Assert.Equal(new bool?[] { true, false, true, null, null }, decided.Select(agent => agent.Enabled));
        Assert.Equal(new[] { true, false, true, false, false }, decided.Select(agent => agent.IsOn));
        Assert.Null(BuiltInAgents.Decide(decided, id => found.TryGetValue(id, out var value) ? value : null));
        found["opencode"] = true;
        var installed = BuiltInAgents.Decide(decided, id => found.TryGetValue(id, out var value) ? value : null)!;
        Assert.Equal(new bool?[] { true, false, true, true, null }, installed.Select(agent => agent.Enabled));
    }

    [Fact]
    public void BuiltInAgents_ForgetDetectedOffsMakesOnlyOffAgentsUndecided()
    {
        AgentDefinition Agent(string id, bool? enabled) => new(id, id, id, [], @"C:\h\" + id, enabled);
        AgentDefinition[] agents = [Agent("grok", true), Agent("claude", false), Agent("codex", null), Agent("opencode", false)];
        var forgotten = BuiltInAgents.ForgetDetectedOffs(agents)!;
        Assert.Equal(new bool?[] { true, null, null, null }, forgotten.Select(agent => agent.Enabled));
        Assert.Null(BuiltInAgents.ForgetDetectedOffs(forgotten));
    }

    [Fact]
    public void Build_RejectsConflictingNewAndResumeIdentities()
    {
        var agent = new AgentDefinition("claude", "Claude", "claude", [], Path.GetTempPath());
        const string id = "01234567-89ab-4def-8123-456789abcdef";
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, Path.GetTempPath(), id, id));
    }

    [Theory]
    [InlineData("claude", "01234567-89ab-4def-8123-456789abcdef", "'--resume' '01234567-89ab-4def-8123-456789abcdef'")]
    [InlineData("codex", "01234567-89ab-4def-8123-456789abcdef", "'resume' '01234567-89ab-4def-8123-456789abcdef' '--cd'")]
    [InlineData("opencode", "ses_ef18561f8ffeGZqmbqg6IknrnW", "'--session' 'ses_ef18561f8ffeGZqmbqg6IknrnW'")]
    public void Build_ResumesExactIdentityInExactFolderWithoutBypassingApprovals(string agentId, string sessionId, string expected)
    {
        var folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "O'Brien; $(Write-Output BAD)"));
        var agent = new AgentDefinition(agentId, agentId, agentId, [], Path.Combine(Path.GetTempPath(), agentId));
        var result = AgentLaunchBuilder.Build(@"C:\Program Files\PowerShell\7\pwsh.exe", agent, folder, resumeId: sessionId);
        Assert.Equal(folder, result.WorkingDirectory);
        Assert.Contains("-EncodedCommand", result.Arguments);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(result.Arguments.Last()));
        Assert.Contains(expected, script);
        Assert.Contains("Set-Location -LiteralPath '" + folder.Replace("'", "''") + "'", script);
        Assert.DoesNotContain("--yolo", script);
        Assert.DoesNotContain("bypass", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--last", script);
        Assert.DoesNotContain("-NoProfile", result.Arguments);
    }

    [Fact]
    public void Build_ClearsTheProfilesOutputBeforeTheAgentOnlyWhenTheProfileLoads()
    {
        var folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "profile banner"));
        foreach (var id in new[] { "agy", "opencode" })
        {
            var agent = new AgentDefinition(id, id, id, [], id == "agy" ? BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) : Path.Combine(Path.GetTempPath(), id));
            var withProfile = Encoding.Unicode.GetString(Convert.FromBase64String(AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, folder).Arguments.Last()));
            var clear = withProfile.IndexOf(AgentLaunchBuilder.ClearProfileOutput, StringComparison.Ordinal);
            Assert.True(clear > withProfile.IndexOf("Set-Location", StringComparison.Ordinal));
            Assert.True(clear < withProfile.IndexOf("& '" + id + "'", StringComparison.Ordinal));
            if (id == "opencode") Assert.True(clear < withProfile.IndexOf(AgentLaunchBuilder.OpenCodeVersionCheck(id), StringComparison.Ordinal));
            var withoutProfile = Encoding.Unicode.GetString(Convert.FromBase64String(AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, folder, loadProfile: false).Arguments.Last()));
            Assert.DoesNotContain("[Console]::Clear()", withoutProfile);
        }
    }

    [Fact]
    public void Build_ResumesAnAntigravityConversationByItsIdInItsHomeAndNoOther()
    {
        var folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "agy project"));
        var home = BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var agent = new AgentDefinition("agy", "Antigravity", "agy", [], home);
        const string id = "3eeb1467-edc4-4b22-a29d-c4e4ae8f5809";
        var resumed = AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, folder, resumeId: id, extraArguments: ["--settings", @"C:\data\limits\agy-settings.json"]);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(resumed.Arguments.Last()));
        Assert.Contains("& 'agy' '--settings' 'C:\\data\\limits\\agy-settings.json' '--conversation' '" + id + "'", script);
        // No variable points agy at its home, and a new conversation is started bare: agy takes no ID for one.
        Assert.DoesNotContain("", resumed.Environment!.Keys);
        var fresh = Encoding.Unicode.GetString(Convert.FromBase64String(AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, folder).Arguments.Last()));
        Assert.Contains("& 'agy' ; if", fresh);
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, folder, newSessionId: id));
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, folder, resumeId: "latest"));
        Assert.Throws<InvalidDataException>(() => AgentLaunchBuilder.HistoryVariable(agent with { HistoryDirectory = @"C:\elsewhere\antigravity-cli" }));
        Assert.True(AgentExit.For("agy") is { Command: "/exit" });
    }

    // A folder named with a typographic quote must not end the literal it is written in: the rest of its name would run as
    // PowerShell before the agent starts (security review, December 4, 2026).
    [Theory]
    [InlineData("claude", 0x2019)]
    [InlineData("codex", 0x2018)]
    [InlineData("claude", 0x201B)]
    [InlineData("opencode", 0x201A)]
    public void Build_AFolderNamedWithATypographicQuoteStaysOneLiteral(string agentId, int code)
    {
        var quote = (char)code;
        var folder = @"C:\repo\a" + quote + "$(calc)" + quote;
        // OpenCode's history home has to be a folder named opencode.
        var agent = new AgentDefinition(agentId, agentId, agentId, [], agentId == "opencode" ? Path.Combine(Path.GetTempPath(), "opencode") : Path.GetTempPath());
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, folder).Arguments.Last()));
        var doubled = @"C:\repo\a" + quote + quote + "$(calc)" + quote + quote;
        Assert.Contains("Set-Location -LiteralPath '" + doubled + "'", script);
        // Nowhere in the script does the folder appear with a lone quote character.
        Assert.DoesNotContain(@"a" + quote + "$(calc)", script);
    }
}
