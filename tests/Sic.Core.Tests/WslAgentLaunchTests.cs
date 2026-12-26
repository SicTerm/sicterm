using System.Diagnostics;
using System.Text;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>How each agent is started, resumed and ended on a distribution: by its own arguments, with nothing of Windows' or of PowerShell's.</summary>
public sealed class WslAgentLaunchTests
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");
    private static readonly SavedWslHost Host = new("Ubuntu", 1000, "/home/me", "0.9.80", new string('a', 64), Enabled: true, RuntimeFolder: "/run/user/1000", Drives: "/mnt");
    private const string Guid1 = "01234567-89ab-4def-8123-456789abcdef";

    private static AgentDefinition Agent(string tool, string? home = null) =>
        new(WslAgentCatalog.IdFor(Ubuntu, tool), tool, "/usr/bin/" + tool, [], home ?? LinuxAgentProbe.HistoryHome(tool, "/home/me", new Dictionary<string, string>()), true, Tool: tool, Host: Ubuntu);

    private static string SessionOf(string tool) => tool switch { "opencode" => "ses_0123456789abABCDEFGHIJKLMN", _ => Guid1 };

    [Theory]
    [InlineData("claude", "--resume")]
    [InlineData("codex", "resume")]
    [InlineData("agy", "--conversation")]
    [InlineData("opencode", "--session")]
    [InlineData("grok", "--resume")]
    public void EachTool_StartsAndResumes_WithTheArgumentsItHasOnWindows(string tool, string option)
    {
        var agent = Agent(tool);
        var windows = agent with { Host = null, HistoryDirectory = tool == "opencode" ? @"C:\h\opencode" : @"C:\h" };
        foreach (var session in new[] { null, SessionOf(tool) })
        {
            // Grok's is named by SicTerm as it starts.
            var named = tool == "grok" && session is null ? Guid1 : null;
            var plan = LinuxLaunchPlan.Create(agent, Host, "/home/me/a repo", resumeId: session, newSessionId: named);
            var (arguments, _) = AgentLaunchBuilder.Arguments(windows, "/home/me/a repo", session, named);
            Assert.Equal(arguments, plan.Arguments);
            Assert.Equal((agent.Id, tool, "/usr/bin/" + tool, "/home/me/a repo", "/mnt"), (plan.AgentId, plan.ToolId, plan.Executable, plan.WorkingDirectory, plan.Drives));
            Assert.Null(plan.Problem());
            if (session is null) { Assert.DoesNotContain(plan.Arguments, argument => argument.Contains("resume", StringComparison.Ordinal)); continue; }
            Assert.Equal(session, plan.Arguments[plan.Arguments.ToList().IndexOf(option) + 1]);
            Assert.DoesNotContain(plan.Arguments, argument => argument is "--continue" or "--last" or "-c");
        }
        Assert.ThrowsAny<ArgumentException>(() => LinuxLaunchPlan.Create(agent, Host, "/home/me", resumeId: "latest"));
    }

    [Fact]
    public void TheHistoryHome_IsGivenAsEachToolTakesIt()
    {
        KeyValuePair<string, string?> Variable(string tool, string? home = null) => LinuxLaunchPlan.HistoryVariable(Agent(tool, home), "/home/me");
        Assert.Equal(new("CLAUDE_CONFIG_DIR", null), Variable("claude"));
        Assert.Equal(new("CLAUDE_CONFIG_DIR", "/data/claude"), Variable("claude", "/data/claude"));
        // Linux tells these two apart.
        Assert.Equal(new("CLAUDE_CONFIG_DIR", "/home/me/.Claude"), Variable("claude", "/home/me/.Claude"));
        Assert.Equal(new("CODEX_HOME", null), Variable("codex"));
        Assert.Equal(new("GROK_HOME", "/home/me/.grok"), Variable("grok"));
        Assert.Equal(new("XDG_DATA_HOME", "/home/me/.local/share"), Variable("opencode"));
        Assert.Equal("", Variable("agy").Key);
        Assert.Throws<InvalidDataException>(() => Variable("agy", "/data/agy"));
        Assert.Throws<InvalidDataException>(() => Variable("opencode", "/data/history"));
        Assert.Throws<InvalidDataException>(() => Variable("claude", @"C:\Users\Me\.claude"));
        var grok = LinuxLaunchPlan.Create(Agent("grok"), Host, "/home/me", newSessionId: Guid1);
        Assert.All(GrokLaunch.Always, pair => Assert.Equal(pair.Value, grok.Environment[pair.Key]));
    }

    [Fact]
    public void AFolder_IsTheHostsOwn_OrAWindowsOneWhereItIsMounted()
    {
        string Folder(string folder, string? drives = "/mnt") => LinuxLaunchPlan.FolderFor(Host with { Drives = drives }, folder);
        Assert.Equal("/mnt/c/repo", Folder(@"C:\repo"));
        Assert.Equal("/windows/c/My Repo", Folder(@"c:\My Repo\", "/windows"));
        Assert.Equal("/c/repo", Folder(@"C:\repo", "/"));
        Assert.Equal("/mnt/c/home/me", Folder(@"C:\..\..\home\me"));
        Assert.Equal("/mnt/c/etc", Folder("C:/repo/../../../etc"));
        Assert.Equal("/home/me/repo", Folder("wsl:Ubuntu:/home/me/repo"));
        Assert.Equal("/home/me/repo", Folder(@"\\wsl.localhost\Ubuntu\home\me\repo"));
        Assert.Equal("/srv", Folder("/srv"));
        foreach (var other in new[] { "wsl:Debian:/home/me", @"\\wsl.localhost\Debian\home", @"\\server\share", "wsl:Ubuntu:relative", "repo" })
            Assert.Throws<ArgumentException>(() => Folder(other));
        // Without the mounts, no guess is made of them.
        Assert.Throws<ArgumentException>(() => Folder(@"C:\repo", null));
        // A Windows agent keeps its Windows folder: nothing of the plan is for it.
        Assert.Throws<ArgumentException>(() => LinuxLaunchPlan.Create(Agent("claude") with { Host = null }, Host, "/mnt/c/repo"));
    }

    private const string LeadMcp = """{"mcpServers":{"sicterm":{"type":"stdio","command":"/home/me/.local/share/sicterm/0.9.80/sic","args":["mcp"],"env":{"DOTNET_BUNDLE_EXTRACT_BASE_DIR":"/home/me/.local/share/sicterm/0.9.80/extract"}}}}""";

    [Theory]
    [InlineData(null, "--session-id")]
    [InlineData(Guid1, "--resume")]
    public void AClaudeCodeLead_HasItsTools_NewAndResumed(string? resume, string option)
    {
        string[] Of(params string[] own)
        {
            var agent = Agent("claude") with { Arguments = own };
            var plan = LinuxLaunchPlan.Create(agent, Host, "/home/me/repo", resumeId: resume, newSessionId: resume is null ? Guid1 : null, extraArguments: TeamLaunch.LinuxLeadArguments(agent, Host), statusLinePane: "p1");
            Assert.Null(plan.Problem());
            // None of them is a settings option, which would take the status line away.
            Assert.Equal("p1", plan.StatusLinePane);
            Assert.Null(plan.Briefs);
            return [.. plan.Arguments];
        }
        // --mcp-config takes every word up to the next option, so one always follows it.
        Assert.Equal(["--add-dir", "/srv", "--mcp-config", LeadMcp, "--append-system-prompt", TeamLaunch.ClaudeLeadPrompt, option, Guid1], Of("--add-dir", "/srv"));
        Assert.Equal(["--append-system-prompt=Be terse.", "--mcp-config", LeadMcp, option, Guid1], Of("--append-system-prompt=Be terse."));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Guid1)]
    public void ACodexLead_HasItsTools_NewAndResumed(string? resume)
    {
        var agent = Agent("codex") with { Arguments = ["--search"] };
        var plan = LinuxLaunchPlan.Create(agent, Host, "/home/me/repo", resumeId: resume, extraArguments: TeamLaunch.LinuxLeadArguments(agent, Host));
        Assert.Null(plan.Problem());
        Assert.Equal((string[])
        [
            "--search",
            "-c", "mcp_servers.sicterm.command='/home/me/.local/share/sicterm/0.9.80/sic'",
            "-c", "mcp_servers.sicterm.args=[\"mcp\"]",
            "-c", "mcp_servers.sicterm.env_vars=[\"SICTERM_PANE\",\"SICTERM_PIPE\",\"SICTERM_TOKEN\",\"SICTERM_BRIDGE\"]",
            "-c", "mcp_servers.sicterm.env={DOTNET_BUNDLE_EXTRACT_BASE_DIR='/home/me/.local/share/sicterm/0.9.80/extract'}",
            "-c", "mcp_servers.sicterm.tool_timeout_sec=600",
            "-c", "mcp_servers.sicterm.default_tools_approval_mode=\"writes\"",
            .. resume is null ? (string[])[] : ["resume", resume, "--cd", "."],
            "--no-daemon"
        ], plan.Arguments);
        // A quote in the home is no end of the text.
        var quoted = TeamLaunch.LinuxLeadArguments(agent, Host with { Home = "/home/o'brien" })!;
        Assert.Contains("mcp_servers.sicterm.env={DOTNET_BUNDLE_EXTRACT_BASE_DIR=\"/home/o'brien/.local/share/sicterm/0.9.80/extract\"}", quoted);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void ALeadsToken_IsInItsPanesVariables_AndInNoArgument(string tool)
    {
        var agent = Agent(tool);
        var plan = LinuxLaunchPlan.Create(agent, Host, "/home/me/repo", resumeId: Guid1, extraArguments: TeamLaunch.LinuxLeadArguments(agent, Host));
        var team = new LaunchTeam("wsl:Ubuntu:p1", TeamIds.NewToken());
        var descriptor = WslLaunch.Descriptor(plan, team);
        var pane = UnixEnvironment.ForPane(descriptor, Bridges.Socket);
        // Every variable the server is given by name is one the pane has.
        Assert.Equal([team.Pane, Bridges.Socket, team.Token, Bridges.Socket], TeamVariables.ForLinuxMcp.Select(name => pane[name]));
        var ticket = new LaunchRegistry(new ManualTime()).Register(new(Ubuntu, Bridges.Instance, "p1", BridgeProtocol.NewGeneration(), 1), 1000, descriptor);
        var request = WslLaunch.Agent(@"C:\Windows\System32\wsl.exe", Host.Installation, ticket, plan, @"C:\Users\Me", null);
        var start = LinuxShell.Start(LinuxShell.Choose("/bin/bash", _ => true)!, plan.WorkingDirectory, [], plan.Environment, plan.Executable, plan.Arguments);
        foreach (var hidden in new[] { team.Token, team.Pane, Bridges.Socket })
            Assert.DoesNotContain([.. plan.Arguments, .. request.Arguments ?? [], .. start.Words], word => word.Contains(hidden, StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyClaudeCodeAndCodex_LeadOnADistribution() =>
        Assert.Equal(["claude", "codex"], WslAgentCatalog.Tools.Where(tool => TeamLaunch.LinuxLeadArguments(Agent(tool), Host) is not null).Order());

    [Fact]
    public void WhatIsAskedFor_StaysOutOfEveryCommandLine()
    {
        const string prompt = "$(touch /tmp/x) `id` 'quoted' \"x\"";
        var plan = LinuxLaunchPlan.Create(Agent("claude", "/data/claude"), Host, "/home/me/a repo", newSessionId: Guid1, firstPrompt: prompt, statusLinePane: "p1");
        Assert.Equal("p1", plan.StatusLinePane);
        var registry = new LaunchRegistry(new ManualTime());
        var generation = BridgeProtocol.NewGeneration();
        var ticket = registry.Register(new(Ubuntu, Bridges.Instance, "p1", generation, 1), 1000, WslLaunch.Descriptor(plan));
        var request = WslLaunch.Agent(@"C:\Windows\System32\wsl.exe", Host.Installation, ticket, plan, @"C:\Users\Me", null);
        Assert.Equal("claude", request.Tool);
        var line = request.ToString() + string.Join('\n', request.Arguments ?? []) + string.Join('\n', (request.Environment ?? new Dictionary<string, string?>()).Select(pair => pair.Key + "=" + pair.Value));
        foreach (var hidden in new[] { prompt, Guid1, "/data/claude" }) Assert.DoesNotContain(hidden, line);
        Assert.DoesNotContain(prompt, plan.ToString());

        // On Linux the agent's own arguments are each a word of their own after a fixed script. Its folder and its variables are on no command line.
        var shell = LinuxShell.Choose("/bin/zsh", _ => true)!;
        var secret = new Dictionary<string, string?>(plan.Environment) { ["API_KEY"] = "s3cret value", ["GONE"] = null };
        var start = LinuxShell.Start(shell, plan.WorkingDirectory, ["/opt/sicterm"], secret, plan.Executable, plan.Arguments);
        var words = start.Words;
        Assert.Equal(["/bin/zsh", "-l", "-i", "-c", LinuxShell.StartScript, "sic"], words.Take(6));
        Assert.Matches("^[0-9a-f]{32}$", words[6]);
        Assert.Equal(["/opt/sicterm", "/usr/bin/claude", .. plan.Arguments], words.Skip(7));
        Assert.NotEmpty(plan.Environment);
        foreach (var (name, value) in secret)
        {
            Assert.DoesNotContain(words, word => word.Contains(name, StringComparison.Ordinal));
            if (value is not null) Assert.DoesNotContain(words, word => word.Contains(value, StringComparison.Ordinal));
        }
        Assert.DoesNotContain(words, word => word.Contains("/home/me/a repo", StringComparison.Ordinal));
        Assert.Contains("API_KEY=s3cret value", start.Given);
        Assert.DoesNotContain("s3cret", start.ToString());
        Assert.NotEqual(words[6], LinuxShell.Start(shell, plan.WorkingDirectory, [], secret, plan.Executable, []).Words[6]);
        // The variable they come in is nobody's to pass on, or to set.
        Assert.Contains(LaunchVariables.Start, LaunchVariables.Bootstrap);
        Assert.NotNull((plan with { Environment = new Dictionary<string, string?> { [LaunchVariables.Start] = "x" } }).Problem());
        foreach (var name in new[] { "", "A=B", "-u", "1A", "A B" }) Assert.Throws<ArgumentException>(() => LinuxShell.Start(shell, "/", [], new Dictionary<string, string?> { [name] = "x" }, "/usr/bin/claude", []));
        Assert.Throws<ArgumentException>(() => LinuxShell.Start(shell, "/", [], new Dictionary<string, string?> { ["A"] = "x\0B=y" }, "/usr/bin/claude", []));
        Assert.Throws<ArgumentException>(() => LinuxShell.Start(shell, "repo", [], new Dictionary<string, string?>(), "/usr/bin/claude", []));
        Assert.DoesNotContain(words, word => word.Contains("pwsh", StringComparison.OrdinalIgnoreCase) || word.Contains("powershell", StringComparison.OrdinalIgnoreCase));
        // A shell with options of its own is not guessed at.
        Assert.Equal("/bin/bash", LinuxShell.Choose("/usr/bin/fish", _ => true)!.Path);
        Assert.Equal(["-l"], LinuxShell.Choose("/usr/bin/fish", path => path == "/bin/sh")!.Options);
    }

    /// <summary>The start script run by a shell of Git's, where this PC has them: what the program it starts is given, and how it ended.</summary>
    private static (int Code, string Output)? Run(string shell, LinuxShell.AgentStart start, string? given, params (string Name, string Value)[] before)
    {
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(folder => folder.Length > 0 && File.Exists(Path.Combine(folder, "git.exe")))
            .SelectMany(folder => new[] { Path.Combine(folder, "..", "usr", "bin", shell), Path.Combine(folder, "..", "..", "usr", "bin", shell) }).Select(Path.GetFullPath).FirstOrDefault(File.Exists);
        if (path is null) return null;
        var info = new ProcessStartInfo(path) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var word in start.Words.Skip(1)) info.ArgumentList.Add(word);
        foreach (var (name, value) in before) info.Environment[name] = value;
        if (given is not null) info.Environment[LaunchVariables.Start] = given;
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        errors.Wait();
        return (process.ExitCode, output);
    }

    [Theory]
    [InlineData("bash.exe")]
    [InlineData("dash.exe")]
    public void AnAgent_HasItsVariables_AsTheyWereGiven_AndNoneOfTheStart(string shell)
    {
        var values = new Dictionary<string, string?>
        {
            ["SIC_T_PLAIN"] = "plain", ["SIC_T_EMPTY"] = "", ["SIC_T_WORDS"] = "  two  words ", ["SIC_T_QUOTES"] = "it's \"quoted\" \\ $(echo no) `echo no` $HOME * ~",
            ["SIC_T_EQUALS"] = "a=b=c", ["SIC_T_LINES"] = "one\ntwo\n\n", ["SIC_T_NAME"] = "SIC_T_GONE", ["SIC_T_OTHER"] = "über", ["SIC_T_PROFILE"] = "given", ["SIC_T_GONE"] = null, ["SIC_T_NEVER"] = null
        };
        var choice = new LinuxShell.Choice("/bin/sh", []);
        var start = LinuxShell.Start(choice, "/usr/bin", ["/opt/sicterm"], values, "/usr/bin/env", ["-0"]);
        // What a profile may have had them as.
        if (Run(shell, start, start.Given, ("SIC_T_PROFILE", "the profile's"), ("SIC_T_GONE", "still here")) is not { } ran) return;
        Assert.Equal(0, ran.Code);
        var got = ran.Output[(ran.Output.IndexOf("\u001b[3J", StringComparison.Ordinal) + 4)..].Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
        foreach (var (name, value) in values) Assert.Equal(value, got.GetValueOrDefault(name));
        Assert.DoesNotContain(got.Keys, name => name == LaunchVariables.Start || name.StartsWith("sic_", StringComparison.Ordinal));
        Assert.StartsWith("/opt/sicterm:", got["PATH"]);
        Assert.Equal("/usr/bin", got["PWD"]);

        // Its arguments are as they were, too.
        string[] arguments = ["%s|", "$(echo no)", "$HOME", "a  b", "", "-x"];
        var said = LinuxShell.Start(choice, "/", [], values, "/usr/bin/printf", arguments);
        Assert.EndsWith("$(echo no)|$HOME|a  b||-x|", Run(shell, said, said.Given)!.Value.Output);

        // Without all of what it is to be started with, it is not started.
        foreach (var given in new[] { null, "", start.Given[..^1], "/usr/bin", said.Given }) Assert.Equal((125, ""), Run(shell, start, given)!.Value);
        var nowhere = LinuxShell.Start(choice, "/no/such/folder", [], values, "/usr/bin/env", []);
        Assert.Equal((125, ""), Run(shell, nowhere, nowhere.Given)!.Value);

        // Nor in another folder than the one it was allowed, whatever the way there is called.
        Assert.Equal(0, Run(shell, LinuxShell.Start(choice, "/usr/bin", [], values, "/usr/bin/env", [], "/usr/bin") is var there ? there : null!, there.Given)!.Value.Code);
        foreach (var real in new[] { "/usr", "/usr/bin/", "/usr/bin\n" })
        {
            var moved = LinuxShell.Start(choice, "/usr/bin", [], values, "/usr/bin/env", [], real);
            Assert.Equal((125, ""), Run(shell, moved, moved.Given)!.Value);
        }
    }

    [Fact]
    public async Task ThePlan_ComesOverTheBridgeAsItWas()
    {
        var plan = LinuxLaunchPlan.Create(Agent("claude"), Host, "/home/me", resumeId: Guid1, statusLinePane: "p1");
        var (near, far) = Bridges.Duplex();
        await BridgeLines.WriteAsync(near, WslLaunch.Descriptor(plan), CancellationToken.None);
        using var reader = new TeamLineReader(far);
        var read = (await BridgeLines.ReadAsync<LaunchDescriptor>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!.Agent!;
        Assert.Equal(plan.Arguments, read.Arguments);
        Assert.Equal(plan.Environment.OrderBy(pair => pair.Key), read.Environment.OrderBy(pair => pair.Key));
        Assert.Null(read.Problem());
        Assert.Equal("p1", UnixEnvironment.ForPane(WslLaunch.Descriptor(read), Bridges.Socket)[TeamVariables.Pane]);
        Assert.Equal(Bridges.Socket, UnixEnvironment.ForPane(WslLaunch.Descriptor(read), Bridges.Socket)[LaunchVariables.Bridge]);
    }

    [Fact]
    public void AProgram_IsLookedAtAgainAtEveryStart()
    {
        Assert.Null(LinuxAgentProbe.Problem(new FakeLinux().With("/usr/bin/claude"), "/usr/bin/claude", "/mnt"));
        // Replaced since by a link to Windows'.
        Assert.Contains("Windows program", LinuxAgentProbe.Problem(new FakeLinux().With("/usr/bin/claude", "/mnt/c/claude"), "/usr/bin/claude", "/mnt"));
        Assert.Contains("not found", LinuxAgentProbe.Problem(new FakeLinux(), "/usr/bin/claude", "/mnt"));
        Assert.Contains("not found", LinuxAgentProbe.Problem(new FakeLinux(), "claude", "/mnt"));
        Assert.Null(LinuxLaunchPlan.OpenCodeProblem("/usr/bin/opencode", "Welcome 1.2.3\n2.0.1\n"));
        Assert.Contains("OpenCode 2.0", LinuxLaunchPlan.OpenCodeProblem("/usr/bin/opencode", "1.14.0\n"));
        Assert.Contains("did not say", LinuxLaunchPlan.OpenCodeProblem("/usr/bin/opencode", ""));
    }

    [Theory]
    [InlineData(WslPresence.Running, WslAgentState.Ready)]
    [InlineData(WslPresence.Offline, WslAgentState.Offline)]
    [InlineData(WslPresence.Unknown, WslAgentState.Offline)]
    [InlineData(WslPresence.Missing, WslAgentState.Missing)]
    public void AStoppedDistribution_IsNotAMissingOne(WslPresence presence, WslAgentState state)
    {
        Assert.Equal(state, WslAgentStates.Of(Host, presence));
        Assert.Equal(presence == WslPresence.Missing ? WslAgentState.Missing : WslAgentState.NotEnabled, WslAgentStates.Of(Host with { Enabled = false }, presence));
    }

    [Fact]
    public void AnExit_IsTheToolsOwn_AndNothingOfPowerShells()
    {
        foreach (var tool in WslAgentCatalog.Tools)
        {
            var exit = AgentExit.For(tool, Ubuntu);
            Assert.Equal(AgentExit.For(tool), exit);
            Assert.NotEqual(AgentExit.PowerShellClear, exit!.ClearLine);
            Assert.Equal(AgentInput.ClearDraft(tool), AgentInput.ClearDraft(tool, Ubuntu));
        }
        Assert.Null(AgentInput.ClearDraft("shell", Ubuntu));
        Assert.Equal("\x1b", AgentInput.ClearDraft("shell"));
        Assert.NotEqual(AgentExit.PowerShellClear, AgentExit.For("shell", Ubuntu)?.ClearLine);
    }
}
