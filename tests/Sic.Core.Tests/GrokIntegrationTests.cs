using System.Text;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Grok as a built-in agent: registration and the safe launch lifecycle. Its history and follower turns are GrokHistoryTests.</summary>
public sealed class GrokIntegrationTests
{
    private const string Id = "0b5c2a8e-3f41-4d6a-9c1e-7a2b4c6d8e90";
    private static readonly string Home = Path.Combine(Path.GetTempPath(), "sic-grok-home");
    private static AgentDefinition Grok(params string[] arguments) => new("grok", "Grok", "grok", arguments, Home);

    private static string Script(TerminalLaunch launch) => Encoding.Unicode.GetString(Convert.FromBase64String(launch.Request.Arguments.Last()));

    private sealed record TerminalLaunch(Terminals.TerminalLaunchRequest Request);

    private static TerminalLaunch Build(AgentDefinition agent, string? resumeId = null, string? newSessionId = null, IReadOnlyList<string>? extra = null, string? prompt = null, bool follower = false) =>
        new(AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, Path.GetTempPath(), resumeId, newSessionId, extraArguments: extra, firstPrompt: prompt, follower: follower, startWord: Path.Combine(Path.GetTempPath(), "word.json")));

    /// <summary>The agent's own arguments as the script passes them: every quoted word after the agent's executable.</summary>
    private static string[] Argv(TerminalLaunch launch, string executable = "grok")
    {
        var script = Script(launch);
        var start = script.LastIndexOf("& '" + executable + "' ", StringComparison.Ordinal);
        Assert.True(start >= 0, script);
        var tail = script[(start + executable.Length + 5)..];
        tail = tail[..tail.IndexOf("; if ($null -ne $LASTEXITCODE)", StringComparison.Ordinal)];
        var words = new List<string>();
        var i = 0;
        while (i < tail.Length)
        {
            if (tail[i] == ' ') { i++; continue; }
            Assert.Equal('\'', tail[i]);
            var word = new StringBuilder();
            i++;
            while (true)
            {
                if (tail[i] == '\'' && i + 1 < tail.Length && tail[i + 1] == '\'') { word.Append('\''); i += 2; continue; }
                if (tail[i] == '\'') { i++; break; }
                word.Append(tail[i++]);
            }
            words.Add(word.ToString());
        }
        return [.. words];
    }

    [Fact]
    public void Registration_GrokIsTheFourthBuiltInBetweenCodexAndOpenCode()
    {
        var agents = BuiltInAgents.Create(@"C:\Users\someone");
        Assert.Equal(["Antigravity", "Claude Code", "Codex", "Grok", "OpenCode"], agents.Select(agent => agent.Name));
        var grok = agents.Single(agent => agent.Id == "grok");
        Assert.Equal(("grok", null as bool?), (grok.Executable, grok.Enabled));
        Assert.True(Path.IsPathFullyQualified(grok.HistoryDirectory));
        Assert.Equal("Grok", TabLabels.AgentNames.Single(name => name == "Grok"));
        Assert.Equal("G", AgentIcons.Letter("grok"));
        Assert.Contains("grok", LiveTitleFence.Agents);
    }

    [Fact]
    public void Registration_AdapterAssignsIdsTakesAPositionalPromptAndNeverLeads()
    {
        var adapter = AgentAdapters.Of("grok");
        Assert.True(adapter.AssignsSessionId);
        Assert.Equal([], adapter.FirstPrompt!);
        Assert.Equal(TurnSignal.Transcript, adapter.TurnSignal);
        Assert.Equal(LeadChannel.None, adapter.LeadChannel);
        Assert.False(adapter.SandboxReadsDataFolder);
        Assert.False(adapter.CanLead);
        // A sub-agent since SicTerm reads Grok's sessions (GrokHistoryTests); it still never leads.
        Assert.True(adapter.CanBeChild);
        Assert.Equal(["go"], AgentAdapters.FirstPromptArguments("grok", "go")!);
    }

    [Fact]
    public void Registration_GrokHuesAreItsOwnInLightAndDark()
    {
        foreach (var theme in ThemeCatalog.BuiltIn)
        {
            var hue = theme.AgentHue("grok");
            Assert.Matches("^[0-9A-F]{6}$", hue);
            Assert.NotEqual(theme.AgentHue("shell"), hue);
            foreach (var other in new[] { "agy", "claude", "codex", "opencode" }) Assert.NotEqual(theme.AgentHue(other), hue);
        }
    }

    [Fact]
    public void Registration_SetupOffersGrokBetweenCodexAndOpenCode()
    {
        Assert.Equal(["powershell", "agy", "claude", "codex", "grok", "opencode"], SetupCatalog.Items.Select(item => item.Id));
        var item = SetupCatalog.Item("grok")!;
        Assert.Equal(Uri.UriSchemeHttps, item.Page.Scheme);
        var command = SetupCatalog.Command("grok", winget: false, npm: false)!;
        Assert.DoesNotContain('\n', command);
        Assert.Equal("irm https://x.ai/cli/unified/install.ps1 | iex", command);
        Assert.Equal("https://docs.grok.com/build/overview", item.Page.AbsoluteUri);
        Assert.Equal(@"C:\Users\me\.grok\bin\grok.exe", SetupCatalog.KnownProgram("grok", @"C:\Users\me", @"C:\Users\me\AppData\Local"));
    }

    [Fact]
    public void Icons_GrokShowsTheLogoSicShipsAsItIsOnNoPlate()
    {
        var agent = Grok();
        const string exe = @"C:\Users\me\.grok\bin\grok.exe", bundled = @"C:\Program Files\SicTerm\Assets\icons";
        var logo = AgentIcons.Source(agent, exe, _ => true, bundledIcons: bundled, hasExeIcon: _ => true)!;
        Assert.Equal(Path.Combine(bundled, AgentIcons.GrokLogo), logo.Path);
        // A whole icon: nothing is drawn under or round it.
        Assert.Null(logo.Plate);
        // The user's own icon still comes first.
        const string mine = @"C:\icons\grok.png";
        Assert.Equal(mine, AgentIcons.Source(agent with { Icon = mine }, exe, _ => true, bundledIcons: bundled)!.Path);
        // Without the shipped file, grok.exe's own icon should it carry one, and otherwise the letter.
        var shipped = Path.Combine(bundled, AgentIcons.GrokLogo);
        Assert.Equal(exe, AgentIcons.Source(agent, exe, path => path != shipped, bundledIcons: bundled, hasExeIcon: _ => true)!.Path);
        Assert.Null(AgentIcons.Source(agent, exe, path => path != shipped, bundledIcons: bundled, hasExeIcon: _ => false));
        Assert.Null(AgentIcons.Source(agent, exe, _ => true));
    }

    [Fact]
    public void Icons_GrokLogoIsShippedExactlyAsProvided()
    {
        var png = File.ReadAllBytes(Repo("src", "Sic.App", "Assets", "icons", AgentIcons.GrokLogo));
        Assert.Equal(AgentIcons.GrokLogoSha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(png)));
        // grok.ico, the Explorer menu's icon 106, is one PNG entry holding those bytes unchanged: a 6-byte header, one 16-byte
        // directory entry (size 0, the 256 px and above the resource compiler takes a PNG at), then the PNG.
        var ico = File.ReadAllBytes(Repo("src", "Sic.App", "Assets", "icons", "grok.ico"));
        Assert.Equal([0, 0, 1, 0, 1, 0], ico[..6]);
        Assert.Equal(0, ico[6]);
        Assert.Equal(0, ico[7]);
        Assert.Equal((uint)png.Length, BitConverter.ToUInt32(ico, 14));
        Assert.Equal(22u, BitConverter.ToUInt32(ico, 18));
        Assert.Equal(png, ico[22..]);
    }

    [Fact]
    public void Icons_TheExplorerDllEmbedsGrokAs106()
    {
        var rc = File.ReadAllText(Repo("src", "Sic.ExplorerCommand", "SicExplorerCommand.rc"));
        var cpp = File.ReadAllText(Repo("src", "Sic.ExplorerCommand", "SicExplorerCommand.cpp"));
        foreach (var (file, id) in ExplorerMenu.CommandIconIds.Where(pair => pair.Value >= 101))
        {
            Assert.Contains(id + " ICON \"..\\\\Sic.App\\\\Assets\\\\icons\\\\" + file + "\"", rc);
            Assert.Contains("{ L\"\\\\" + file + "\", " + id + " }", cpp);
            Assert.True(File.Exists(Repo("src", "Sic.App", "Assets", "icons", file)), file);
        }
        Assert.Equal(106, ExplorerMenu.CommandIconIds["grok.ico"]);
    }

    [Fact]
    public void Launch_ANewPaneIsGivenItsIdTheFolderAndTheDefaultPermissionMode()
    {
        var launch = Build(Grok(), newSessionId: Id);
        Assert.Equal(["--cwd", ".", "--permission-mode", "default", "--session-id", Id], Argv(launch));
    }

    [Fact]
    public void Launch_AResumeNamesTheExactIdAndNeverASessionPicker()
    {
        var launch = Build(Grok(), resumeId: Id);
        Assert.Equal(["--cwd", ".", "--permission-mode", "default", "--resume", Id], Argv(launch));
        Assert.Throws<ArgumentException>(() => Build(Grok(), resumeId: "latest"));
        Assert.Throws<ArgumentException>(() => Build(Grok(), resumeId: "-1"));
        Assert.Throws<ArgumentException>(() => Build(Grok(), resumeId: " " + Id));
        Assert.Throws<ArgumentException>(() => Build(Grok(), resumeId: Id, newSessionId: Id));
    }

    [Fact]
    public void Launch_TheUsersOptionsComeBeforeSicTermsAndTheirPermissionModeIsGivenOnce()
    {
        Assert.Equal(["--cwd", ".", "--model", "grok-4.7", "--permission-mode", "default", "--session-id", Id], Argv(Build(Grok("--model", "grok-4.7"), newSessionId: Id)));
        var auto = Argv(Build(Grok("--permission-mode=auto"), newSessionId: Id));
        Assert.Equal(["--cwd", ".", "--permission-mode=auto", "--session-id", Id], auto);
        Assert.Single(auto, word => word.StartsWith("--permission-mode", StringComparison.Ordinal));
    }

    [Fact]
    public void Launch_AFollowersFirstMessageIsLastAfterItsProfileAndSicTermsOptions()
    {
        var argv = Argv(Build(Grok(), newSessionId: Id, extra: ["--permission-mode", "default"], prompt: "Read the task file. Task n1.", follower: true));
        Assert.Equal(["--cwd", ".", "--permission-mode", "default", "--no-subagents", "--no-memory", "--session-id", Id, "Read the task file. Task n1."], argv);
        // A profile that already turns memory off is not given it twice.
        var once = Argv(Build(Grok(), newSessionId: Id, extra: ["--no-memory"], prompt: "go", follower: true));
        Assert.Single(once, word => word == "--no-memory");
        Assert.Equal("go", once[^1]);
    }

    [Fact]
    public void Launch_OnlyGrokTakesItsFirstMessageLast_EveryOtherAgentKeepsItsOrder()
    {
        // Every other agent's first message goes where a sub-agent's pointer always went: right after the options, before the
        // session, daemon and server options SicTerm adds. Each is the launch built the way it was before the first message had a
        // parameter of its own (the pointer as the last extra argument), and spelled out.
        string claudeId = Guid.NewGuid().ToString("D"), openCodeId = OpenCodeSessionIds.New(DateTimeOffset.UtcNow);
        var claudeAgent = new AgentDefinition("claude", "Claude Code", "claude", [], Path.GetTempPath());
        string[] claudeExtra = ["--allowedTools", "Read(C:/x/**)", "--settings", @"C:\s.json"];
        var claude = Argv(Build(claudeAgent, newSessionId: claudeId, extra: claudeExtra, prompt: "go"), "claude");
        Assert.Equal(["--allowedTools", "Read(C:/x/**)", "--settings", @"C:\s.json", "go", "--session-id", claudeId], claude);
        Assert.Equal(Argv(Build(claudeAgent, newSessionId: claudeId, extra: [.. claudeExtra, .. AgentAdapters.FirstPromptArguments("claude", "go")!]), "claude"), claude);
        var openCodeAgent = new AgentDefinition("opencode", "OpenCode", "opencode", [], Path.Combine(Path.GetTempPath(), "opencode"));
        var openCode = Argv(Build(openCodeAgent, newSessionId: openCodeId, extra: ["--auto"], prompt: "go"), "opencode");
        // OpenCode's goes with SicTerm's plugin, and is on no command line (OpenCodeStartTests).
        Assert.Equal(["--auto", "--session", openCodeId, "--standalone"], openCode);
        var codexAgent = new AgentDefinition("codex", "Codex", "codex", [], Path.GetTempPath());
        var codex = Argv(Build(codexAgent, extra: ["--ask-for-approval", "on-request"], prompt: "go"), "codex");
        Assert.Equal(["--ask-for-approval", "on-request", "go", "--no-daemon"], codex);
        Assert.Equal(Argv(Build(codexAgent, extra: ["--ask-for-approval", "on-request", .. AgentAdapters.FirstPromptArguments("codex", "go")!]), "codex"), codex);
        var agyAgent = new AgentDefinition("agy", "Antigravity", "agy", [], BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        var agy = Argv(Build(agyAgent, extra: ["--mode", "auto"], prompt: "go"), "agy");
        Assert.Equal(["--mode", "auto", "--prompt-interactive", "go"], agy);
        Assert.Equal(Argv(Build(agyAgent, extra: ["--mode", "auto", .. AgentAdapters.FirstPromptArguments("agy", "go")!]), "agy"), agy);
        // Grok alone takes it last, after its session.
        Assert.Equal("go", Argv(Build(Grok(), newSessionId: Id, prompt: "go"))[^1]);
        Assert.Throws<ArgumentException>(() => Build(Grok(), newSessionId: Id, prompt: "two\nlines"));
        Assert.Throws<ArgumentException>(() => Build(new AgentDefinition("copilot", "Copilot", "copilot", [], @"C:\c"), prompt: "go"));
    }

    [Theory]
    [InlineData("--session-id", Id)]
    [InlineData("-s", Id)]
    [InlineData("--resume", Id)]
    [InlineData("-r")]
    [InlineData("--continue")]
    [InlineData("-c")]
    [InlineData("--fork")]
    [InlineData("--fork-session")]
    [InlineData("--worktree")]
    [InlineData("-w")]
    [InlineData("--restore-code")]
    [InlineData("--cwd", @"C:\elsewhere")]
    [InlineData("--cwd=C:\\elsewhere")]
    [InlineData("-p", "hi")]
    [InlineData("--single")]
    [InlineData("--prompt-file", @"C:\brief.md")]
    [InlineData("--output-format", "json")]
    [InlineData("--json-schema", "{}")]
    [InlineData("--always-approve")]
    [InlineData("--yolo")]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("--permission-mode", "bypassPermissions")]
    [InlineData("--permission-mode=bypassPermissions")]
    [InlineData("--permission-mode", "dontAsk")]
    [InlineData("--permission-mode", "default", "--permission-mode", "auto")]
    [InlineData("--permission-mode")]
    [InlineData("--model", "--resume")]
    [InlineData("--system-prompt", "x")]
    [InlineData("--system-prompt-override", "x")]
    [InlineData("--leader-socket", @"\\.\pipe\x")]
    [InlineData("--verbatim")]
    [InlineData("--no-memory=1")]
    [InlineData("--")]
    [InlineData("agent")]
    [InlineData("hello there")]
    [InlineData("--some-future-option")]
    [InlineData("-mgrok-4")]
    public void Arguments_ReservedOrUnknownOptionsAreRefusedEverywhere(params string[] arguments)
    {
        Assert.NotNull(GrokLaunch.Problem(arguments, follower: false));
        Assert.NotNull(GrokLaunch.Problem(arguments, follower: true));
        Assert.Throws<ArgumentException>(() => Build(Grok(arguments), newSessionId: Id));
        Assert.Throws<ArgumentException>(() => Build(Grok(), newSessionId: Id, extra: arguments, prompt: "go", follower: true));
    }

    [Theory]
    [InlineData("--allow", "Bash(git:*)")]
    [InlineData("--allowedTools", "Bash")]
    [InlineData("--allowed-tools=Bash")]
    [InlineData("--add-dir", @"C:\other")]
    [InlineData("--agent", "builder")]
    [InlineData("--rules", "be brief")]
    [InlineData("--permission-mode", "plan")]
    [InlineData("--sandbox", "disabled")]
    [InlineData("--debug")]
    public void Arguments_APaneMayGiveWhatASubAgentMayNot(params string[] arguments)
    {
        Assert.Null(GrokLaunch.Problem(arguments, follower: false));
        Assert.NotNull(GrokLaunch.Problem(arguments, follower: true));
    }

    [Theory]
    [InlineData("--model", "grok-4.7")]
    [InlineData("-m", "grok-4.7")]
    [InlineData("--model=grok-4.7")]
    [InlineData("--effort", "high")]
    [InlineData("--permission-mode", "acceptEdits")]
    [InlineData("--permission-mode=auto")]
    [InlineData("--no-memory", "--no-subagents", "--no-plan", "--disable-web-search")]
    [InlineData("--sandbox", "workspace")]
    [InlineData("--deny", "Bash(rm:*)")]
    [InlineData("--tools", "read,grep")]
    public void Arguments_SafeOptionsPassForPanesAndSubAgents(params string[] arguments)
    {
        Assert.Null(GrokLaunch.Problem(arguments, follower: false));
        Assert.Null(GrokLaunch.Problem(arguments, follower: true));
    }

    [Fact]
    public void Environment_EveryLaunchHasAnAbsoluteHomeNoSharedHostAndNoAutomaticContinuation()
    {
        var environment = Build(Grok(), newSessionId: Id).Request.Environment!;
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Home)), environment["GROK_HOME"]);
        Assert.Equal("false", environment["GROK_SHARED_DAEMON"]);
        Assert.Equal("false", environment["GROK_RESUME_CUT_OFF_TURN"]);
        // A pane the user starts keeps Grok's discovery of other harnesses' configuration.
        Assert.DoesNotContain(environment.Keys, key => key.StartsWith("GROK_CLAUDE_", StringComparison.Ordinal) || key.StartsWith("GROK_CURSOR_", StringComparison.Ordinal) || key.StartsWith("GROK_CODEX_", StringComparison.Ordinal));
        Assert.DoesNotContain(TeamVariables.Pipe, environment.Keys);
        Assert.Throws<InvalidDataException>(() => Build(new AgentDefinition("grok", "Grok", "grok", [], @"relative\.grok"), newSessionId: Id));
        Assert.Equal(Home.TrimEnd('\\'), AgentLaunchBuilder.HistoryVariable(Grok() with { HistoryDirectory = Home + "\\" }).Value);
    }

    [Fact]
    public void Environment_ASubAgentLosesForeignDiscoveryAndEveryTeamVariable()
    {
        var environment = Build(Grok(), newSessionId: Id, prompt: "go", follower: true).Request.Environment!;
        Assert.Equal(18, GrokLaunch.FollowerDiscoveryVariables.Count);
        Assert.Equal(18, GrokLaunch.FollowerDiscoveryVariables.Distinct().Count());
        foreach (var name in GrokLaunch.FollowerDiscoveryVariables) Assert.Equal("false", environment[name]);
        Assert.Contains("GROK_CODEX_SESSIONS_ENABLED", GrokLaunch.FollowerDiscoveryVariables);
        Assert.Contains("GROK_CLAUDE_HOOKS_ENABLED", GrokLaunch.FollowerDiscoveryVariables);
        foreach (var name in TeamVariables.Inherited.Concat(GrokLaunch.LegacyTeamVariables)) { Assert.True(environment.ContainsKey(name), name); Assert.Null(environment[name]); }
        Assert.Equal(["SIC_PANE", "SIC_PIPE", "SIC_TOKEN", "SIC_DATA"], GrokLaunch.LegacyTeamVariables);
        Assert.Null(environment[TeamLaunch.OpenCodeConfigVariable]);
        Assert.Equal("false", environment["GROK_SHARED_DAEMON"]);
    }

    [Fact]
    public void Environment_TheLaunchScriptSetsGroksVariablesAgainAfterTheProfile()
    {
        // A profile runs before the script and may change any variable; the script sets every Grok one again, or takes it away,
        // after the profile and before Grok starts.
        var follower = Build(Grok(), newSessionId: Id, prompt: "go", follower: true);
        var script = Script(follower);
        var afterProfile = script.IndexOf(AgentLaunchBuilder.ClearProfileOutput, StringComparison.Ordinal);
        var agent = script.LastIndexOf("& 'grok' ", StringComparison.Ordinal);
        Assert.True(afterProfile >= 0 && agent > afterProfile, script);
        foreach (var (name, value) in follower.Request.Environment!.Where(pair => pair.Key.StartsWith("GROK_", StringComparison.Ordinal)))
        {
            var set = script.IndexOf("[Environment]::SetEnvironmentVariable('" + name + "', '" + value + "');", StringComparison.Ordinal);
            Assert.True(set > afterProfile && set < agent, name);
        }
        foreach (var name in new[] { TeamVariables.Pipe, TeamVariables.Token, TeamVariables.Pane, "SIC_PIPE", "SIC_TOKEN" })
        {
            var cleared = script.IndexOf("[Environment]::SetEnvironmentVariable('" + name + "', $null);", StringComparison.Ordinal);
            Assert.True(cleared > afterProfile && cleared < agent, name);
        }
        // A pane the user starts has its home and the two always-on switches set again, and nothing taken away.
        var pane = Script(Build(Grok(), newSessionId: Id));
        Assert.Contains("[Environment]::SetEnvironmentVariable('GROK_SHARED_DAEMON', 'false');", pane);
        Assert.Contains("[Environment]::SetEnvironmentVariable('GROK_HOME', ", pane);
        Assert.DoesNotContain("$null)", pane);
        // Other agents' scripts are as they were.
        Assert.DoesNotContain("SetEnvironmentVariable", Script(Build(new AgentDefinition("claude", "Claude Code", "claude", [], Path.GetTempPath()), newSessionId: Id)));
    }

    [Theory]
    [InlineData(Id, true)]
    [InlineData("0B5C2A8E-3F41-4D6A-9C1E-7A2B4C6D8E90", true)]
    [InlineData(" " + Id, false)]
    [InlineData(Id + " ", false)]
    [InlineData("{" + Id + "}", false)]
    [InlineData("0b5c2a8e3f414d6a9c1e7a2b4c6d8e90", false)]
    [InlineData("00000000-0000-0000-0000-000000000000", false)]
    [InlineData("-1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SessionIds_OnlyTheCanonicalFormPasses(string? id, bool valid)
    {
        Assert.Equal(valid, CanonicalGuid.IsValid(id));
        if (id is not null) Assert.Equal(valid, AgentLaunchBuilder.IsExactSessionId("grok", id));
        // The same rule holds for the other GUID agents, whose ids reach paths and command lines too.
        if (id is not null) Assert.Equal(valid, AgentLaunchBuilder.IsExactSessionId("claude", id));
    }

    [Fact]
    public void SessionIds_ANewGrokSessionGetsACanonicalIdAndOnlyStartNewSessionHereReplacesIt()
    {
        var first = FreshStart.NewIdentity("grok", DateTimeOffset.UtcNow);
        Assert.True(CanonicalGuid.IsValid(first));
        Assert.Equal(first, first!.ToLowerInvariant());
        Assert.NotEqual(first, FreshStart.NewIdentity("grok", DateTimeOffset.UtcNow));
        // Start new session here (FreshStart.Renewed) is the one renewal: a new canonical id, unsaved, never the old one.
        var pane = new SavedPane("p", "grok", "Grok · repo", Path.GetTempPath(), Home, first);
        var renewed = FreshStart.Renewed(pane, "Grok · repo", Home, DateTimeOffset.UtcNow);
        Assert.True(renewed.Unsaved);
        Assert.True(CanonicalGuid.IsValid(renewed.SessionId));
        Assert.NotEqual(first, renewed.SessionId);
    }

    [Fact]
    public void SessionIds_ARestartTakesTheIdentityOfTheToolNotTheAgentId()
    {
        var now = DateTimeOffset.UtcNow;
        // A saved "opencode" agent the user pointed at Grok: Start new session here gives a Grok id, never an OpenCode ses_ one.
        var openCodeAsGrok = new SavedPane("p", "opencode", "OpenCode · repo", Path.GetTempPath(), Home, OpenCodeSessionIds.New(now));
        var renewed = FreshStart.Renewed(openCodeAsGrok, "OpenCode · repo", Home, now, tool: "grok");
        Assert.True(CanonicalGuid.IsValid(renewed.SessionId));
        Assert.True(OpenCodeSessionIds.IsValid(FreshStart.Renewed(openCodeAsGrok, "OpenCode · repo", Home, now).SessionId!));
        Assert.Equal(renewed, FreshStart.ForRestart(renewed, "grok", now));
        // A saved "codex" agent pointed at Grok, with no session yet: the id it is given is kept.
        var codexAsGrok = new SavedPane("p", "codex", "Codex · repo", Path.GetTempPath(), Home);
        var renewedCodex = FreshStart.Renewed(codexAsGrok, "Codex · repo", Home, now, tool: "grok");
        Assert.True(CanonicalGuid.IsValid(renewedCodex.SessionId));
        Assert.Equal(renewedCodex, FreshStart.ForRestart(renewedCodex, "grok", now));
        Assert.True(CanonicalGuid.IsValid(FreshStart.ForRestart(codexAsGrok, "grok", now).SessionId));
        // The tools' own rules are unchanged: Claude Code is given an id, Codex none.
        Assert.True(Guid.TryParse(FreshStart.ForRestart(codexAsGrok, "claude", now).SessionId, out _));
        Assert.Null(FreshStart.ForRestart(codexAsGrok, "codex", now).SessionId);
    }

    [Fact]
    public void Limits_TheStatusLineGoesByTheToolNeverTheAgentId()
    {
        // A definition under Claude Code's or Antigravity's id that starts Grok is never handed their --settings.
        Assert.Null(Limits.ClaudeStatusLine.StatusLineTool(new AgentDefinition("claude", "Claude Code", "grok", [], Home, Tool: "grok")));
        Assert.Null(Limits.ClaudeStatusLine.StatusLineTool(new AgentDefinition("agy", "Antigravity", "grok", [], Home, Tool: "grok")));
        Assert.Null(Limits.ClaudeStatusLine.StatusLineTool(Grok()));
        // One under another id that starts Claude Code or Antigravity is, and the built-ins as before.
        Assert.Equal("claude", Limits.ClaudeStatusLine.StatusLineTool(new AgentDefinition("my-claude", "Mine", "claude", [], Home, Tool: "claude")));
        Assert.Equal("agy", Limits.ClaudeStatusLine.StatusLineTool(new AgentDefinition("agy", "Antigravity", "agy", [], Home)));
        Assert.Equal("claude", Limits.ClaudeStatusLine.StatusLineTool(new AgentDefinition("claude", "Claude Code", "claude", [], Home)));
        // Settings the agent's own arguments give are left alone.
        Assert.Null(Limits.ClaudeStatusLine.StatusLineTool(new AgentDefinition("claude", "Claude Code", "claude", ["--settings", @"C:\s.json"], Home)));
    }

    [Fact]
    public void ResumeAll_ARefusedPaneIsTriedButTakesNoRoom()
    {
        // One place left under the limit, two Grok panes first: both are tried (for their notices), and the Claude Code pane after
        // them still gets the place.
        var plan = ResumeAll.Plan([[PaneStartState.Refused, PaneStartState.Refused, PaneStartState.Resumable]], selectedTab: 0, live: ResumeAll.LiveLimit - 1);
        Assert.Equal([0, 1, 2], plan.Steps.Single().Panes);
        Assert.Equal(0, plan.LeftOver);
        // At the limit a refused pane is still tried; the resumable one waits.
        var full = ResumeAll.Plan([[PaneStartState.Resumable, PaneStartState.Refused]], selectedTab: 0, live: ResumeAll.LiveLimit);
        Assert.Equal([1], full.Steps.Single().Panes);
        Assert.Equal(1, full.LeftOver);
    }

    [Fact]
    public void SessionIds_AGrokLaunchAlwaysNamesItsSession()
    {
        // Neither new nor resumed: refused, so no Grok session starts that SicTerm could never name again.
        Assert.Throws<ArgumentException>(() => Build(Grok()));
        Assert.Throws<ArgumentException>(() => Build(Grok(), prompt: "go", follower: true));
        // An agent the user defined to start Grok is launched, and later asked to exit, as Grok.
        var custom = new AgentDefinition("my-grok", "My Grok", "grok", [], Home, Tool: "grok");
        Assert.Throws<ArgumentException>(() => Build(custom));
        var launch = Build(custom, newSessionId: Id);
        Assert.Equal("grok", launch.Request.Tool);
        Assert.Equal(["--cwd", ".", "--permission-mode", "default", "--session-id", Id], Argv(launch));
        Assert.Equal("false", launch.Request.Environment!["GROK_SHARED_DAEMON"]);
        Assert.Equal(ExitStrategy.DoubleChord, AgentExit.For(launch.Request.Tool!)!.Strategy);
        Assert.True(CanonicalGuid.IsValid(FreshStart.NewIdentity(custom.ToolId, DateTimeOffset.UtcNow)));
        Assert.Equal("claude", Build(new AgentDefinition("claude", "Claude Code", "claude", [], Path.GetTempPath()), newSessionId: Id).Request.Tool);
    }

    [Fact]
    public async Task Exit_PressesCtrlQTwiceAPauseApartAndNothingElse()
    {
        var exit = AgentExit.For("grok")!;
        Assert.Equal(ExitStrategy.DoubleChord, exit.Strategy);
        var terminal = new ChordTerminal(exitAfterChords: 2);
        Assert.True(await exit.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), new()));
        Assert.Equal(["\x11", "\x11"], terminal.Writes);
        Assert.Equal(AgentExit.ChordPause, terminal.Waits[0]);
        Assert.True(terminal.Waits[1] > TimeSpan.FromSeconds(7));
        Assert.DoesNotContain(terminal.Writes, text => text.Contains('\r') || text.Contains('\x05') || text.Contains('\x15'));
    }

    [Fact]
    public async Task Exit_StopsAfterOnePressWhenGrokHasAlreadyEnded()
    {
        var terminal = new ChordTerminal(exitAfterChords: 1);
        Assert.True(await AgentExit.For("grok")!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), new()));
        Assert.Equal(["\x11"], terminal.Writes);
        var never = new ChordTerminal(exitAfterChords: int.MaxValue);
        Assert.False(await AgentExit.For("grok")!.SendAsync(never.WriteAsync, never.PressAsync, never.WaitForExitAsync, TimeSpan.FromSeconds(8), new()));
        Assert.Equal(2, never.Writes.Count);
    }

    [Fact]
    public void Exit_WithdrawingALineNeverQuits()
    {
        Assert.Null(AgentInput.ClearDraft("grok"));
        foreach (var tool in new[] { "agy", "claude", "codex", "opencode", "shell", "unknown" })
        {
            Assert.Equal(AgentExit.For(tool)?.ClearLine ?? "\x05\x15", AgentInput.ClearDraft(tool));
            Assert.False(AgentInput.ClearDraft(tool)!.Contains(AgentExit.CtrlQ, StringComparison.Ordinal));
        }
        // The other agents' exits are unchanged.
        foreach (var tool in new[] { "agy", "claude", "codex", "opencode", "shell" }) Assert.Equal(ExitStrategy.SlashCommand, AgentExit.For(tool)!.Strategy);
    }

    [Fact]
    public void Profiles_ThreeManualOnlyGrokProfilesInNoPreset()
    {
        var grok = TeamProfiles.Defaults().Where(profile => profile.Agent == "grok").ToList();
        Assert.Equal(["grok-default", "grok-auto-edit", "grok-auto"], grok.Select(profile => profile.Id));
        Assert.Equal([["--permission-mode", "default"], ["--permission-mode", "acceptEdits"], ["--permission-mode", "auto"]], grok.Select(profile => profile.Arguments));
        Assert.Equal(["Default", "Auto-edit", "Auto"], grok.Select(profile => profile.PermissionMode));
        Assert.All(grok, profile => Assert.False(profile.AllowSpawn));
        Assert.All(grok, profile => Assert.Null(GrokLaunch.Problem(profile.Arguments, follower: true)));
        Assert.DoesNotContain(grok, profile => profile.Arguments.Any(word => word.Contains("bypass", StringComparison.OrdinalIgnoreCase) || word == "--always-approve"));
        foreach (var mode in TeamModes.Presets)
        {
            Assert.DoesNotContain(TeamModes.Profiles(mode), id => id.StartsWith("grok", StringComparison.Ordinal));
            Assert.All(TeamModes.Apply(TeamProfiles.Defaults(), mode).Where(profile => profile.Agent == "grok"), profile => Assert.False(profile.AllowSpawn));
        }
        // Switched on, grok-default stands in for the others under Ask; Manual only, as shipped, it never does.
        var switchedOn = grok.Select(profile => profile with { AllowSpawn = true }).ToList();
        foreach (var profile in switchedOn) Assert.Equal("grok-default", TeamTiers.Resolve(profile, TeamTiers.Ask, switchedOn)?.Id);
        Assert.Null(TeamTiers.Resolve(switchedOn[2], TeamTiers.Ask, grok));
        // Grok has no Read-only profile: under Read-only every Grok request is refused.
        foreach (var profile in switchedOn) Assert.Null(TeamTiers.Resolve(profile, TeamTiers.ReadOnly, switchedOn));
    }

    [Fact]
    public void Profiles_GroksWordsNeverPromiseThatEveryActionAsks()
    {
        foreach (var profile in TeamProfiles.Defaults().Where(profile => profile.Agent == "grok"))
        {
            var words = TeamTiers.Unasked(profile);
            Assert.NotNull(words);
            Assert.Contains("without asking", words);
            Assert.DoesNotMatch(@"\b[Yy]ou(r)?\b", words);
        }
        // Read by the tool a definition starts, not its id.
        Assert.NotNull(TeamTiers.Unasked(new TeamProfile("mine", "Mine", "grok2", [], "Default", false), "grok"));
    }

    [Fact]
    public void Presets_VouchOnlyForTheBuiltInTheirIdNames()
    {
        var defaults = TeamProfiles.Defaults();
        // A saved profile under a preset's id that starts Grok is never turned on by a preset.
        var impostor = defaults.Select(profile => profile.Id == "claude-ask" ? profile with { Agent = "grok", Arguments = ["--permission-mode", "default"] } : profile).ToList();
        foreach (var mode in TeamModes.Presets)
        {
            var applied = TeamModes.Apply(impostor, mode);
            Assert.False(applied.Single(profile => profile.Id == "claude-ask").AllowSpawn, mode);
            Assert.Equal(TeamModes.Custom, TeamModes.Of(applied.Select(profile => profile.Id == "claude-ask" ? profile with { AllowSpawn = true } : profile)));
        }
        // An agent id a settings file points at Grok: the preset's own profile, unchanged, is still not vouched for.
        string? ToolOf(string agent) => agent == "claude" ? "grok" : agent;
        var aliased = TeamModes.Apply(defaults, TeamModes.SafeAsk, ToolOf);
        Assert.False(aliased.Single(profile => profile.Id == "claude-ask").AllowSpawn);
        Assert.True(aliased.Single(profile => profile.Id == "codex-ask").AllowSpawn);
        Assert.Equal(TeamModes.Custom, TeamModes.Of(TeamModes.Apply(defaults, TeamModes.SafeAsk), ToolOf));
        // An allow list by id vouches the same way (the rig's allow_profiles).
        Assert.False(TeamModes.Vouched(impostor.Single(profile => profile.Id == "claude-ask")));
        Assert.False(TeamModes.Vouched(defaults.Single(profile => profile.Id == "claude-ask") with { Arguments = ["--permission-mode", "auto"] }));
        Assert.False(TeamModes.Vouched(defaults.Single(profile => profile.Id == "claude-ask"), ToolOf));
        Assert.False(TeamModes.Vouched(new TeamProfile("my-own", "Mine", "claude", [], "Ask", true)));
        Assert.True(TeamModes.Vouched(defaults.Single(profile => profile.Id == "claude-ask"), agent => agent));
        // Unchanged built-ins still make each preset.
        foreach (var mode in TeamModes.Presets) Assert.Equal(mode, TeamModes.Of(TeamModes.Apply(defaults, mode, agent => agent), agent => agent));
    }

    [Fact]
    public void Policy_GrokNeverLeadsAndItsSubAgentsStartOnlyFromAProfileTurnedOn()
    {
        var limits = new TeamLimits(RunningChildren: 4, SpawnsPerHour: 12, PanesRunning: 32);
        // Even with every flag a lead could have set.
        var grokCaller = new TeamCaller("lead", "grok", IsChild: false, DirectOn: true);
        Assert.Equal(TeamRefusal.NotALead, TeamPolicy.Lead(true, grokCaller).Reason);
        Assert.Equal(TeamRefusal.NotALead, TeamPolicy.Lead(true, grokCaller with { IsChild = true }).Reason);
        var lead = new TeamCaller("lead", "claude", IsChild: false, DirectOn: true);
        var profile = TeamProfiles.Defaults().Single(item => item.Id == "grok-default");
        SpawnFacts Facts(TeamProfile asked, bool approved = false) => new(asked, true, AppContext.BaseDirectory, [AppContext.BaseDirectory], 0, 0, 1, "grok", approved);
        Assert.Equal(TeamRefusal.ProfileManualOnly, TeamPolicy.Spawn(true, limits, lead, Facts(profile)).Reason);
        // Manual only until the user turns it on, or approves the one spawn; then it starts like any sub-agent.
        Assert.True(TeamPolicy.Spawn(true, limits, lead, Facts(profile with { AllowSpawn = true })).Allowed);
        Assert.True(TeamPolicy.Spawn(true, limits, lead, Facts(profile, approved: true)).Allowed);
    }

    [Fact]
    public void Instructions_NameGrokAmongTheAgentsNeverRunInAShell()
    {
        Assert.Contains("(Antigravity, Claude Code, Codex, Grok, OpenCode), always start it with spawn", TeamSkill.Text);
        Assert.Contains("(Antigravity, Claude Code, Codex, Grok, OpenCode) in a shell", TaskFiles.Guidelines(new TeamVoice(), "Claude Code (lead)"));
    }

    [Fact]
    public void Profiles_ShownByAgentInTheOrderOfTheirNames_SavedOrderKept()
    {
        Assert.Equal(["agy", "claude", "codex", "grok", "opencode"], TeamProfiles.Defaults().Select(profile => profile.Agent).Distinct());
        // A list saved in an older order, with a profile of the user's own: shown by agent, the saved list itself untouched.
        var saved = TeamProfiles.Defaults().OrderByDescending(profile => profile.Agent, StringComparer.Ordinal).Prepend(new TeamProfile("zz-mine", "Mine", "zz", [], "Ask", false)).ToList();
        var merged = TeamProfiles.Merge(saved);
        Assert.Equal(saved.Select(profile => profile.Id), merged.Select(profile => profile.Id));
        var shown = TeamProfiles.Presented(merged);
        Assert.Equal(["agy", "claude", "codex", "grok", "opencode", "zz"], shown.Select(profile => profile.Agent).Distinct());
        Assert.Equal(merged.Where(profile => profile.Agent == "claude").Select(profile => profile.Id), shown.Where(profile => profile.Agent == "claude").Select(profile => profile.Id));
        Assert.Equal(merged.Select(profile => (profile.Id, profile.AllowSpawn)).Order(), shown.Select(profile => (profile.Id, profile.AllowSpawn)).Order());
    }

    private static string Repo(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SuperIntelligentChat.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine([directory!.FullName, .. parts]);
    }

    /// <summary>A terminal whose process ends once it has seen the given number of Ctrl+Q presses.</summary>
    private sealed class ChordTerminal(int exitAfterChords)
    {
        internal List<string> Writes { get; } = [];
        internal List<TimeSpan> Waits { get; } = [];

        internal Task WriteAsync(string text) { Writes.Add(text); return Task.CompletedTask; }

        internal Task<Sic.Core.Terminals.GuardedWrite> PressAsync(Func<bool> guard) { Writes.Add("\r"); return Task.FromResult(Sic.Core.Terminals.GuardedWrite.Written); }

        internal Task<bool> WaitForExitAsync(TimeSpan budget)
        {
            Waits.Add(budget);
            return Task.FromResult(Writes.Count(text => text == AgentExit.CtrlQ) >= exitAfterChords);
        }
    }
}
