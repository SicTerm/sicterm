using Sic.Core.Hosts;
using Sic.Core.Terminals;

namespace Sic.Core.Agents;

public static class AgentLaunchBuilder
{
    /// <param name="light">
    /// The terminal is light and the agent is told so. Its <see cref="LightLaunch.Setting"/> is in the settings among
    /// <paramref name="extraArguments"/> already; its variables go into the process's environment and nowhere else: OpenCode's holds
    /// the user's own settings, and any program can read a command line. A PowerShell profile that sets one of them has the last word.
    /// </param>
    /// <param name="startWord">The file an OpenCode sub-agent's plugin says in what came of the first prompt (<see cref="Teams.OpenCodeStart.WithFirstPrompt"/>).</param>
    /// <param name="yolo">This launch is YOLO's (<see cref="Arguments"/>).</param>
    public static TerminalLaunchRequest Build(string powerShell, AgentDefinition agent, string directory,
        string? resumeId = null, string? newSessionId = null, bool loadProfile = true, IReadOnlyList<string>? extraArguments = null,
        string? firstPrompt = null, bool follower = false, ICollection<string>? ignoredOptions = null,
        Teams.SpawnEffort? effort = null, bool restoring = false, LightLaunch? light = null, string? startWord = null, bool yolo = false)
    {
        // The script below is PowerShell for this PC's Windows: an agent of another host is never started here under its name.
        if (agent.Host is { } elsewhere) throw new InvalidOperationException(agent.Name + " runs on " + elsewhere + ", and is started there, by its LinuxLaunchPlan.");
        var (arguments, environment) = Arguments(agent, directory, resumeId, newSessionId, extraArguments, firstPrompt, follower, ignoredOptions, effort, restoring, startWord, yolo);
        var tool = agent.ToolId;
        var history = HistoryVariable(agent);
        var grokVariables = tool == "grok" ? GrokVariables(history, follower) : null;
        // A profile's own output (a fastfetch banner, a greeting) is cleared before the agent starts, so an agent that draws
        // inline, as agy does, begins at the top of an empty pane. A console that cannot be cleared is left as it is.
        var script = "$ErrorActionPreference = 'Stop'; Set-Location -LiteralPath " + Literal(directory) +
            "; $env:TERMINAL_CWD = (Get-Location).ProviderPath; " + (loadProfile ? ClearProfileOutput + " " : "") +
            (environment.ContainsKey(Teams.SpawnEffort.ClaudeVariable) ? "$env:CLAUDE_CODE_EFFORT_LEVEL = $null; " : "") +
            (grokVariables is null ? "" : Overrides(grokVariables) + " ") + ScriptShimFallback(agent.Executable) + " " +
            (tool == "opencode" ? OpenCodeVersionCheck(agent.Executable) + " " : "") +
            "& " + Literal(agent.Executable) + " " +
            string.Join(" ", arguments.Select(Literal)) + "; if ($null -ne $LASTEXITCODE) { exit $LASTEXITCODE }";
        var shellArguments = new List<string> { "-NoLogo" };
        if (!loadProfile) shellArguments.Add("-NoProfile");
        shellArguments.AddRange(["-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script))]);
        if (history.Key.Length > 0) environment[history.Key] = history.Value;
        if (grokVariables is not null) foreach (var (name, value) in grokVariables) environment[name] = value;
        if (light is not null) foreach (var (name, value) in light.Variables) environment[name] = value;
        return new TerminalLaunchRequest(powerShell, shellArguments, directory, Environment: environment, Tool: tool, Light: light is not null) { NeedsYolo = yolo };
    }

    /// <summary>
    /// What a launch gives the agent itself, whichever system starts it: every check of what was asked for, the agent's arguments in their
    /// order, and the variables that go with them. The start has already changed into the folder, so the arguments name it <c>.</c>.
    /// </summary>
    /// <param name="restoring">A sub-agent is started again in its pane, with its conversation or, where the agent had saved none, without one.</param>
    /// <param name="yolo">
    /// This launch is YOLO's, which the caller has seen to be allowed. An ordinary pane's agent then has its own switch for it, and none of its options that say otherwise
    /// (<see cref="YoloLaunch.Apply"/>); a sub-agent's profile has the switch already.
    /// </param>
    internal static (List<string> Arguments, Dictionary<string, string?> Environment) Arguments(AgentDefinition agent, string directory, string? resumeId = null, string? newSessionId = null,
        IReadOnlyList<string>? extraArguments = null, string? firstPrompt = null, bool follower = false, ICollection<string>? ignoredOptions = null,
        Teams.SpawnEffort? effort = null, bool restoring = false, string? startWord = null, bool yolo = false)
    {
        if (resumeId is not null && newSessionId is not null)
            throw new ArgumentException("A launch cannot be both new and resumed.");
        var tool = agent.ToolId;
        if (resumeId is not null && !IsExactSessionId(tool, resumeId))
            throw new ArgumentException("Resume requires the exact stored session ID, not a title, picker, or latest-session selector.", nameof(resumeId));
        // A Grok launch always names its session: a new one under the id SicTerm gave it, or the one it resumes. Grok started with
        // neither would begin a session SicTerm could never name again.
        if (tool == "grok" && resumeId is null && newSessionId is null)
            throw new ArgumentException("A Grok launch needs the session ID SicTerm assigned it.", nameof(newSessionId));
        if (newSessionId is not null && (!AgentAdapters.Of(tool).AssignsSessionId || !IsExactSessionId(tool, newSessionId)))
            throw new ArgumentException(AgentAdapters.Of(tool).AssignsSessionId
                ? "A new conversation ID must be in the exact form the agent takes."
                : "This agent cannot be given a new conversation ID at launch: it names its own.", nameof(newSessionId));
        // The first message is checked before anything is built: one line, for an agent that takes one at launch.
        var promptArguments = firstPrompt is null ? null : tool == "opencode" ? OpenCodePrompt(agent, firstPrompt, newSessionId, startWord)
            : AgentAdapters.FirstPromptArguments(tool, firstPrompt) ?? throw new ArgumentException("This agent takes no first message at launch.", nameof(firstPrompt));
        // Grok's are looked at as a whole below (GrokLaunch.Problem).
        if (follower && tool != "grok") Teams.TeamLaunch.RefuseUnfit(tool, agent.Arguments, extraArguments ?? [], asStarted: true, host: agent.Host);
        var own = follower ? Teams.TeamLaunch.FollowerArguments(tool, agent.Arguments, ignoredOptions, extraArguments) : yolo ? YoloLaunch.Apply(tool, agent.Arguments) : agent.Arguments;
        var arguments = new List<string>(own);
        // Options SIC adds of its own, as Claude Code's --settings for the usage-limit status line (ClaudeStatusLine), a
        // sub-agent's profile and first message, and a lead's MCP server.
        if (extraArguments is not null) arguments.AddRange(extraArguments);
        var environment = new Dictionary<string, string?>
        {
            ["TERM"] = "xterm-256color", ["COLORTERM"] = "truecolor", ["TERM_PROGRAM"] = "SIC",
            ["TERMINAL_CWD"] = directory
        };
        effort?.Apply(tool, arguments, environment);
        if (tool == "opencode") OpenCodeLayer(arguments, environment, agent.Host is null, firstPrompt is null ? null : (newSessionId!, firstPrompt, startWord!));
        if (tool == "codex" && follower) arguments.AddRange([.. Teams.CodexConfinement.FollowerOptions(arguments, restoring || resumeId is not null)]);
        // Grok's options are checked against what SicTerm passes on every time a launch is built: Settings checks them when they
        // are saved, and a settings file edited by hand is caught here (GrokLaunch). Checked as they will run, after a spawn's model
        // or effort has replaced the options it supersedes (a Settings -mX among them); any other unsupported spelling is refused.
        if (tool == "grok" && GrokLaunch.Problem(arguments, follower, yolo) is { } refused) throw new ArgumentException(refused);
        // Every other agent takes its first message here, right after the options, where a sub-agent's pointer has always gone
        // (before Claude Code's --session-id, OpenCode's --session and --standalone, and Codex's --no-daemon).
        if (tool != "grok" && promptArguments is not null) arguments.AddRange(promptArguments);
        if (tool == "grok") GrokOptions(arguments, follower);
        // OpenCode's --session continues that session, or creates it under that ID when it does not exist.
        if (newSessionId is not null) arguments.AddRange([tool == "opencode" ? "--session" : "--session-id", newSessionId]);
        if (resumeId is not null)
        {
            arguments.AddRange(tool switch
            {
                "claude" => new[] { "--resume", resumeId },
                "codex" => new[] { "resume", resumeId, "--cd", "." },
                "opencode" => new[] { "--session", resumeId },
                // agy also takes -r and --resume; --conversation is the name its own exit message gives (agy --conversation=<id>).
                "agy" => new[] { "--conversation", resumeId },
                "grok" => new[] { "--resume", resumeId },
                _ => throw new ArgumentException("Unknown agent identity.", nameof(agent))
            });
        }
        // Codex otherwise runs the session in a shared app-server daemon it starts without a console, inside the pane's
        // process tree: every console program that daemon runs (git, the Windows-sandboxed pwsh for each command and for the
        // post-turn memory pass) gets a brand-new console, which Windows hands to the default terminal as a visible window, and
        // closing the pane kills the daemon under every other Codex session. In-process, they inherit the pane's own console.
        if (tool == "codex" && !arguments.Contains("--no-daemon")) arguments.Add("--no-daemon");
        // OpenCode otherwise attaches to a background server that every OpenCode session shares, starting one if none runs
        // (docs/decisions/opencode-standalone.md): the agent's commands would run in that server instead of the pane, it would
        // use whichever history home it was started with, and one started from a pane dies with that pane's job.
        if (tool == "opencode" && !arguments.Contains("--standalone")) arguments.Add("--standalone");
        // Grok's first message last, after every option SicTerm or the user gives: an option after its positional message could
        // be taken as part of it.
        if (tool == "grok" && promptArguments is not null) arguments.AddRange(promptArguments);
        return (arguments, environment);
    }

    /// <summary>OpenCode's first prompt is never on its command line, but with the plugin that sends it (<see cref="OpenCodeLayer"/>).</summary>
    /// <exception cref="ArgumentException">There can be no plugin, so which model the prompt would go to is not certain.</exception>
    private static string[]? OpenCodePrompt(AgentDefinition agent, string line, string? session, string? word)
    {
        AgentAdapters.FirstPromptArguments("opencode", line);
        if (agent.Host is { } host) throw new ArgumentException(agent.Name + " is given no first prompt in " + host + ": SicTerm's plugin for OpenCode is not there, so which model it would go to is not certain.");
        if (session is null || word is null) throw new ArgumentException("An OpenCode sub-agent's first prompt needs the session it begins and a file for the plugin's word.");
        return null;
    }

    /// <summary>The model, which is no option of OpenCode's window, and a sub-agent's first prompt go into the launch's config layer (<see cref="Teams.OpenCodeStart"/>).</summary>
    /// <param name="here">On this PC, where the agent has SicTerm's own layer and can read SicTerm's files.</param>
    /// <param name="first">A sub-agent's first prompt, the session it begins and the file for the plugin's word; null when none goes with the launch.</param>
    private static void OpenCodeLayer(List<string> arguments, Dictionary<string, string?> environment, bool here, (string Session, string Prompt, string Word)? first)
    {
        const string name = Teams.TeamLaunch.OpenCodeConfigVariable;
        var before = environment.TryGetValue(name, out var given) ? given : here ? Environment.GetEnvironmentVariable(name) : null;
        // Resolved once for both, a --variant of its own in it.
        var model = Teams.SpawnEffort.TakeModel("opencode", [.. arguments]);
        var layer = Teams.OpenCodeStart.WithModel(arguments, before);
        if (first is var (session, prompt, word)) layer = Teams.OpenCodeStart.WithFirstPrompt(layer, Path.Combine(AppContext.BaseDirectory, Teams.OpenCodeStart.PluginFolder), session, model, prompt, word);
        if (layer != before) environment[name] = layer;
    }

    /// <summary>
    /// Grok's options around the user's, in place: <c>--cwd .</c> first, the folder the script has already changed into (a full
    /// path reaching a shim through cmd.exe would split at an ampersand); the permission mode after the user's options, once,
    /// <see cref="GrokLaunch.DefaultPermissionMode"/> when they name none; and for a sub-agent, <see cref="GrokLaunch.FollowerFlags"/>
    /// not already given. The session's own options and the first message follow.
    /// </summary>
    private static void GrokOptions(List<string> arguments, bool follower)
    {
        arguments.InsertRange(0, ["--cwd", "."]);
        if (GrokLaunch.PermissionMode(arguments) is null) arguments.AddRange(["--permission-mode", GrokLaunch.DefaultPermissionMode]);
        if (follower) foreach (var flag in GrokLaunch.FollowerFlags) if (!arguments.Contains(flag)) arguments.Add(flag);
    }

    /// <summary>
    /// Grok's variables, a null value for one taken away: its home and <see cref="GrokLaunch.Always"/> on every launch, and for a
    /// sub-agent, its discovery of other harnesses' configuration switched off and every team variable it could inherit taken
    /// away, the current names and the legacy ones. A Grok sub-agent reports nothing to SicTerm itself (its turns are read from its
    /// own history), so it needs neither the pipe nor a token.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> GrokVariables(KeyValuePair<string, string?> home, bool follower)
    {
        var variables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [home.Key] = home.Value };
        foreach (var (name, value) in GrokLaunch.Always) variables[name] = value;
        if (!follower) return variables;
        foreach (var name in GrokLaunch.FollowerDiscoveryVariables) variables[name] = "false";
        foreach (var name in Teams.TeamVariables.Inherited.Concat(GrokLaunch.LegacyTeamVariables)) variables[name] = null;
        variables[Teams.TeamLaunch.OpenCodeConfigVariable] = null;
        return variables;
    }

    /// <summary>
    /// The variables set again, or taken away, in the launch script itself: it runs after the user's PowerShell profile, which
    /// could otherwise change what the process was started with before the agent starts.
    /// </summary>
    private static string Overrides(IReadOnlyDictionary<string, string?> variables) =>
        string.Concat(variables.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => "[Environment]::SetEnvironmentVariable(" + Literal(pair.Key) + ", " + (pair.Value is null ? "$null" : Literal(pair.Value)) + "); "))
            .TrimEnd();

    /// <summary>
    /// The environment variable, and its value, that points the agent at <see cref="AgentDefinition.HistoryDirectory"/>.
    /// OpenCode's is XDG_DATA_HOME, the folder above its own "opencode" data folder, so a history home of any other name
    /// cannot be expressed; it is refused rather than read from one place while OpenCode writes to another.
    /// Claude Code's default home, %USERPROFILE%\.claude, gets a null value: no CLAUDE_CONFIG_DIR at all. Set, even to that
    /// same folder, it makes Claude Code read its global state from %CLAUDE_CONFIG_DIR%\.claude.json instead of
    /// %USERPROFILE%\.claude.json, where every MCP server added at user scope is kept, so the pane would have none of them.
    /// Codex's default home, %USERPROFILE%\.codex, gets a null value too: set, CODEX_HOME must name a folder that exists, and on a
    /// PC where Codex has never run it does not, so Codex stopped at "Error finding codex home" instead of creating it (a Windows
    /// Sandbox run, November 27, 2026).
    /// Antigravity's agy has none: its home is .gemini\antigravity-cli in the profile, which only USERPROFILE moves, and that
    /// would move its sign-in and everything else of the account's too. Its key is empty, and a home anywhere else is refused.
    /// </summary>
    /// <exception cref="InvalidDataException">The home is no full path on this PC, a malformed host key among them (<see cref="WindowsFolders.IsHome"/>): the agent would keep its history somewhere no one chose.</exception>
    public static KeyValuePair<string, string?> HistoryVariable(AgentDefinition agent)
    {
        if (agent.Host is { } elsewhere) throw new InvalidOperationException(agent.Name + " runs on " + elsewhere + ", where SicTerm cannot start it.");
        if (!WindowsFolders.IsHome(agent.HistoryDirectory)) throw new InvalidDataException(agent.Name + "'s history home is not a full path on this PC: " + agent.HistoryDirectory);
        switch (agent.ToolId)
        {
            // Null removes it from what the pane inherits too: a SIC started from an older SIC's pane has it set to the default.
            case "claude": return new("CLAUDE_CONFIG_DIR", IsDefaultHome(agent.HistoryDirectory, ".claude") ? null : agent.HistoryDirectory);
            case "codex": return new("CODEX_HOME", IsDefaultHome(agent.HistoryDirectory, ".codex") ? null : agent.HistoryDirectory);
            // Always given, default or not: a GROK_HOME the pane inherits (from the user's profile, or a SicTerm started from a
            // pane) would otherwise point Grok somewhere other than the home SicTerm reads. It moves Grok's sign-in and
            // configuration as well as its sessions.
            case "grok":
                if (!Path.IsPathFullyQualified(agent.HistoryDirectory))
                    throw new InvalidDataException("Grok's home must be a full path: GROK_HOME holds Grok's configuration, sign-in and sessions.");
                return new("GROK_HOME", Path.TrimEndingDirectorySeparator(Path.GetFullPath(agent.HistoryDirectory)));
            case "agy":
                if (!IsDefaultHome(agent.HistoryDirectory, Path.Combine(".gemini", "antigravity-cli")))
                    throw new InvalidDataException("Antigravity keeps its history in .gemini\\antigravity-cli in the user's profile, and it cannot be given another.");
                return new("", null);
            case "opencode":
                var home = Path.TrimEndingDirectorySeparator(agent.HistoryDirectory);
                if (!Path.GetFileName(home).Equals("opencode", StringComparison.OrdinalIgnoreCase) || Path.GetDirectoryName(home) is not { Length: > 0 } parent)
                    throw new InvalidDataException("OpenCode's history home must be a folder named opencode: OpenCode keeps its history in the opencode folder under XDG_DATA_HOME.");
                return new("XDG_DATA_HOME", parent);
            default: throw new ArgumentException("Unknown agent.", nameof(agent));
        }
    }

    /// <summary>Whether <paramref name="home"/> is %USERPROFILE%\<paramref name="folder"/>: full paths compared without a trailing separator, ignoring case.</summary>
    /// <param name="userHome">The profile; null for the user's.</param>
    internal static bool IsDefaultHome(string home, string folder, string? userHome = null)
    {
        static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Path.IsPathFullyQualified(home) && string.Equals(Normal(home),
            Normal(Path.Combine(userHome ?? LocalHostRuntime.Instance.UserHome, folder)), StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExactSessionId(string agent, string id) => agent switch
    {
        "claude" or "codex" or "agy" or "grok" => CanonicalGuid.IsValid(id),
        "opencode" => OpenCodeSessionIds.IsValid(id),
        _ => false
    };

    /// <summary>
    /// The PowerShell that runs before the agent, so an npm install starts where the execution policy refuses scripts. npm puts
    /// three shims for each tool on PATH: an extensionless one for sh, a .cmd and a .ps1, and PowerShell resolves the name to the
    /// .ps1. Windows PowerShell 5.1's default policy on Windows 11 is Restricted, so on a PC without PowerShell 7 the .ps1 is
    /// refused ("running scripts is disabled on this system"; seen on DEVBOX, November 26, 2026), where PowerShell 7 runs it under
    /// its own RemoteSigned. Under a policy that refuses unsigned scripts (Restricted, AllSigned, or Default and Undefined, which
    /// mean Restricted on Windows 11), or when the policy cannot be read, a name that resolves to a script whose .cmd or .exe is
    /// also on PATH gets an alias to that program: an alias comes before a script, so the agent's own invocation, and OpenCode's
    /// version check, run the program unchanged. The policy is left as it is, and a name already answered by an alias, a
    /// function or an application is left alone. An alias to a .cmd or .bat also sets NoDefaultCurrentDirectoryInExePath for
    /// the session, since cmd.exe runs the shim from the session's folder and would otherwise find a node.exe planted there
    /// before the real one (the December 4, 2026 scan); a program the agent then runs through cmd.exe by a bare name is found
    /// on PATH only, as PowerShell itself finds one.
    /// </summary>
    public static string ScriptShimFallback(string executable) =>
        "$sicPolicy = ''; try { $sicPolicy = [string](Get-ExecutionPolicy) } catch { }; " +
        "if ($sicPolicy -in '','Restricted','AllSigned','Default','Undefined') { " +
        "$sicFound = Get-Command -Name " + Literal(executable) + " -ErrorAction SilentlyContinue | Select-Object -First 1; " +
        "if ($sicFound -is [System.Management.Automation.ExternalScriptInfo]) { " +
        "$sicProgram = Get-Command -Name " + Literal(executable) + " -CommandType Application -ErrorAction SilentlyContinue | " +
        "Where-Object { $_.Extension -and ($_.Extension -in ($env:PATHEXT -split ';')) } | Select-Object -First 1; " +
        "if ($null -ne $sicProgram) { if ($sicProgram.Extension -in '.cmd','.bat') { $env:NoDefaultCurrentDirectoryInExePath = '1' }; " +
        "Set-Alias -Name " + Literal(executable) + " -Value $sicProgram.Path } } };";

    /// <summary>What clears the profile's output from the pane before the agent starts; nothing when the console cannot be cleared.</summary>
    public const string ClearProfileOutput = "try { [Console]::Clear() } catch { };";

    /// <summary>
    /// The PowerShell that runs before OpenCode, so a version before 2.0 ends the pane with a plain explanation. Only 2.0 has
    /// <c>--standalone</c>: an older OpenCode rejects it, prints its whole help and stops, which reads as a hang. The npm
    /// package <c>opencode-ai</c> stays at 1.x; 2.0 is <c>@opencode/cli</c>. <c>opencode --version</c> prints "opencode v2.0.26"
    /// from 2.0 and "1.18.35" before it, so the first dotted number is the version; output with none is shown as it came.
    /// </summary>
    public static string OpenCodeVersionCheck(string executable) =>
        // Windows PowerShell 5.1 turns each stderr line of a native program redirected with 2>&1 into an error, which the
        // script's Stop makes terminating: the version is read under Continue, with any such line kept as its text alone.
        "$sicVersion = & { $ErrorActionPreference = 'Continue'; ((& " + Literal(executable) + " '--version' 2>&1 | " +
        "ForEach-Object { if ($_ -is [System.Management.Automation.ErrorRecord]) { $_.Exception.Message } else { $_ } }) | Out-String).Trim() }; " +
        "$sicFound = $sicVersion -match '(\\d+)\\.\\d+\\.\\d+'; if ($sicFound) { $sicVersion = $Matches[0] }; " +
        "if (-not $sicFound -or [int]$Matches[1] -lt 2) { " +
        "Write-Host ('SicTerm needs OpenCode 2.0 or later, and ' + " + Literal(executable) + " + ' (' + " +
        // An alias (ScriptShimFallback's) has no Path: its Definition is the program it runs.
        "$(foreach ($sicCommand in @(Get-Command -Name " + Literal(executable) + " -ErrorAction SilentlyContinue | Select-Object -First 1)) { " +
        "if ($sicCommand -is [System.Management.Automation.AliasInfo]) { $sicCommand.Definition } else { $sicCommand.Path } }) + ') reports: ' + $sicVersion); " +
        "Write-Host 'SicTerm starts OpenCode with --standalone, so its server runs in this pane; versions before 2.0 do not have it.'; " +
        "Write-Host 'OpenCode 2.0 is the npm package @opencode/cli, not opencode-ai: npm install -g --allow-scripts=@opencode/cli @opencode/cli@latest'; " +
        "exit 1 };";

    private static string Literal(string value) => PathPaste.Literal(value);
}
