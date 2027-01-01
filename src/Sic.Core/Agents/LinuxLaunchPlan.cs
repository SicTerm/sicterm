using Sic.Core.Bridges;
using Sic.Core.Hosts;

namespace Sic.Core.Agents;

/// <summary>
/// An agent's start on a Linux host, as <c>sic run</c> is told it over the bridge once it has redeemed the launch: the program and its
/// arguments, each as it is given to the program, never as text for a shell to read. None of it stands in a command line of Windows'.
/// </summary>
/// <param name="AgentId">The definition's id.</param>
/// <param name="ToolId">Which tool it is.</param>
/// <param name="Executable">Its full path there, looked at again before it is started.</param>
/// <param name="Arguments">Its arguments, in <see cref="AgentLaunchBuilder"/>'s order.</param>
/// <param name="WorkingDirectory">The folder there.</param>
/// <param name="HistoryDirectory">Where it keeps its history there.</param>
/// <param name="Environment">Variables set after the user's own profile has run; a null value takes one away.</param>
/// <param name="StatusLinePane">The pane its status line's readings are for, where the tool has one and SicTerm reads it; <c>sic run</c> then gives it one.</param>
/// <param name="Drives">The folder the Windows drives are mounted in, where that is known: nothing under it is started.</param>
/// <param name="Briefs">The folder of a Claude Code sub-agent's briefs. <c>sic run</c> then lets it read there, and gives it the hooks that tell SicTerm its turns have ended.</param>
/// <param name="Light">Its terminal is light: <c>sic run</c> puts the theme in the settings it gives Claude Code or Antigravity, and Grok and OpenCode have a variable of SicTerm's (<see cref="LightLaunch.OwnVariables"/>).</param>
public sealed record LinuxLaunchPlan(string AgentId, string ToolId, string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory, string HistoryDirectory,
    IReadOnlyDictionary<string, string?> Environment, string? StatusLinePane = null, string? Drives = null, string? Briefs = null, bool? Light = null)
{
    /// <summary>Whether it is started only while YOLO mode is on (<see cref="TerminalLaunchRequest.NeedsYolo"/>). For SicTerm alone, and not told over the bridge.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsYolo { get; init; }

    /// <summary>
    /// The plan of a start: of a new conversation, or of exactly the one <paramref name="resumeId"/> names. The same checks and the same
    /// arguments as a start on Windows, with the host's own paths and nothing of PowerShell's.
    /// </summary>
    /// <param name="directory">The folder on the agent's host, as that host writes it (<see cref="FolderFor"/>).</param>
    /// <param name="statusLinePane">The pane's id, to have the agent's status line read; it is left out for a tool without one, or whose own arguments give settings.</param>
    /// <param name="briefs">The folder of the sub-agent's briefs there; for a sub-agent of Claude Code's alone, and it must have one.</param>
    /// <param name="follower">A sub-agent of a lead's: of the user's own arguments, only those that grant it nothing are kept (<see cref="Teams.TeamLaunch.CheckFollowerOptions"/>).</param>
    /// <param name="ignoredOptions">Takes the names of those left out.</param>
    /// <param name="restoring">A sub-agent is started again in its pane, with its conversation or, where the agent had saved none, without one.</param>
    /// <param name="yolo">This launch is YOLO's (<see cref="AgentLaunchBuilder.Arguments"/>).</param>
    /// <exception cref="ArgumentException">What was asked for is not something the agent takes.</exception>
    /// <exception cref="InvalidDataException">The history home cannot be given to the tool.</exception>
    public static LinuxLaunchPlan Create(AgentDefinition agent, SavedWslHost host, string directory, string? resumeId = null, string? newSessionId = null, IReadOnlyList<string>? extraArguments = null,
        string? firstPrompt = null, Teams.SpawnEffort? effort = null, string? statusLinePane = null,
        string? briefs = null, bool follower = false, ICollection<string>? ignoredOptions = null, bool restoring = false, bool yolo = false)
    {
        if (agent.RunsOn != host.Host) throw new ArgumentException(agent.Name + " does not run on " + host.Host + ".", nameof(host));
        if (HostPath.NormalizePosix(directory) is not { } folder) throw new ArgumentException("Not a full path on " + host.Host + ".", nameof(directory));
        if (HostPath.NormalizePosix(agent.Executable) is not { } executable) throw new ArgumentException(agent.Name + "'s program is not a full path on " + host.Host + ".", nameof(agent));
        // Claude Code's first message goes after the session's id, which takes one word: some options take every word up to the next one
        // (--add-dir, --allowedTools), and the user's own can end with such a one.
        var last = agent.ToolId == "claude" && (newSessionId ?? resumeId) is not null && firstPrompt is not null ? AgentAdapters.FirstPromptArguments("claude", firstPrompt) : null;
        var (arguments, environment) = AgentLaunchBuilder.Arguments(agent, folder, resumeId, newSessionId, extraArguments, last is null ? firstPrompt : null, follower, ignoredOptions, effort, restoring, yolo: yolo);
        if (last is not null) arguments.AddRange(last);
        // The terminal's own are the pane's, set before the user's profile, which may know better.
        foreach (var name in (string[])["TERM", "COLORTERM", "TERM_PROGRAM"]) environment.Remove(name);
        // With nothing of SicTerm's to say in OpenCode's layer, the one the user's profile there may set stays.
        if (environment.TryGetValue(Teams.TeamLaunch.OpenCodeConfigVariable, out var layer) && layer is null) environment.Remove(Teams.TeamLaunch.OpenCodeConfigVariable);
        var history = HistoryVariable(agent, host.Home);
        if (history.Key.Length > 0) environment[history.Key] = history.Value;
        if (agent.ToolId == "grok") foreach (var (name, value) in GrokLaunch.Always) environment[name] = value;
        // Claude Code takes one --settings, and a sub-agent's hooks go in it.
        if (follower) Teams.TeamLaunch.RefuseCustomClaudeSettings(agent.ToolId, agent.Arguments, extraArguments);
        if (follower && agent.ToolId == "claude" && briefs is null) throw new ArgumentException("A sub-agent of Claude Code's needs the folder of its briefs.", nameof(briefs));
        var pane = statusLinePane is not null && Limits.ClaudeStatusLine.StatusLineTool(agent) is not null && !Teams.TeamLaunch.HasSettingsOption(arguments)
            ? Limits.PaneOrigin.IsPaneId(statusLinePane) ? statusLinePane : throw new ArgumentException("Not a pane's id.", nameof(statusLinePane)) : null;
        return new(agent.Id, agent.ToolId, executable, arguments, folder, HostPath.NormalizePosix(agent.HistoryDirectory)!, environment, pane, host.Drives, follower && agent.ToolId == "claude" ? briefs : null) { NeedsYolo = yolo };
    }

    /// <summary>
    /// The variable that points the agent at its history home on Linux, by the rules of <see cref="AgentLaunchBuilder.HistoryVariable"/>
    /// with paths compared as Linux does, by their every letter.
    /// </summary>
    public static KeyValuePair<string, string?> HistoryVariable(AgentDefinition agent, string userHome)
    {
        if (HostPath.NormalizePosix(agent.HistoryDirectory) is not { } home) throw new InvalidDataException(agent.Name + "'s history home is not a full path on " + agent.RunsOn + ": " + agent.HistoryDirectory);
        var own = LinuxAgentProbe.HistoryHome(agent.ToolId, HostPath.NormalizePosix(userHome) ?? throw new ArgumentException("Not a full path.", nameof(userHome)), new Dictionary<string, string>());
        switch (agent.ToolId)
        {
            case "claude": return new("CLAUDE_CONFIG_DIR", home == own ? null : home);
            case "codex": return new("CODEX_HOME", home == own ? null : home);
            case "grok": return new("GROK_HOME", home);
            case "agy": return home == own ? new("", null) : throw new InvalidDataException("Antigravity keeps its history in .gemini/antigravity-cli in the user's home, and it cannot be given another.");
            case "opencode":
                return home.EndsWith("/opencode", StringComparison.Ordinal) && home.Length > "/opencode".Length ? new("XDG_DATA_HOME", home[..^"/opencode".Length])
                    : throw new InvalidDataException("OpenCode's history home must be a folder named opencode: OpenCode keeps its history in the opencode folder under XDG_DATA_HOME.");
            default: throw new ArgumentException("Unknown agent.", nameof(agent));
        }
    }

    /// <summary>
    /// The folder an agent of <paramref name="host"/> starts in, as the host writes it: a folder there, by its path, its key or its network
    /// path, or a folder on one of this PC's drives, where the host has it mounted. Another host's folder is no folder of this one.
    /// </summary>
    /// <exception cref="ArgumentException">It is none of these.</exception>
    public static string FolderFor(SavedWslHost host, string folder)
    {
        HostPath? named = null;
        if (HostPath.TryParseHostKey(folder, out var key)) named = key;
        else if (WslShares.TryFromWindows(folder, out var shared)) named = shared;
        if (named is not null) return named.Host == host.Host ? named.Path : throw new ArgumentException(named.Host + "'s folder cannot be opened on " + host.Host + ".", nameof(folder));
        if (HostPath.NamesHost(folder) || WslShares.IsShare(folder)) throw new ArgumentException("Not a full path on " + host.Host + ".", nameof(folder));
        return host.FolderOf(folder) ?? throw new ArgumentException(folder + " cannot be reached on " + host.Host + ".", nameof(folder));
    }

    /// <summary>Why the OpenCode that answered <c>--version</c> with <paramref name="output"/> cannot be started; null for 2.0 and later. A profile may have printed before it, so its line is the last with a version.</summary>
    internal static string? OpenCodeProblem(string executable, string output)
    {
        var version = System.Text.RegularExpressions.Regex.Matches(output, @"(?<![0-9.])([0-9]{1,6})\.[0-9]{1,6}\.[0-9]{1,6}") is { Count: > 0 } found ? found[^1] : null;
        return version is not null && int.Parse(version.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) >= 2 ? null
            : "SicTerm needs OpenCode 2.0 or later, and " + executable + (version is null ? " did not say its version." : " is " + version.Value + ".") + " OpenCode 2.0 is the npm package @opencode/cli, not opencode-ai.";
    }

    /// <summary>What cannot be so of a plan that came over the bridge; null when it can be started.</summary>
    internal string? Problem() =>
        !WslAgentCatalog.Tools.Contains(ToolId) || !BuiltInAgents.IsWellFormedId(AgentId) ? "The launch names no agent."
        : HostPath.NormalizePosix(Executable) != Executable || HostPath.NormalizePosix(WorkingDirectory) != WorkingDirectory || HostPath.NormalizePosix(HistoryDirectory) != HistoryDirectory ? "The launch's paths are not full ones."
        : Arguments.Any(argument => argument is null || argument.Contains('\0')) ? "The launch's arguments cannot be given."
        : Environment.Any(pair => !LinuxShell.IsVariable(pair.Key) || pair.Value?.Contains('\0') == true || pair.Value is not null && LaunchVariables.Bootstrap.Contains(pair.Key)) ? "The launch's variables cannot be set."
        : StatusLinePane is not null && !Limits.PaneOrigin.IsPaneId(StatusLinePane) ? "The launch's pane cannot be named."
        : Briefs is not null && (ToolId != "claude" || HostPath.NormalizePosix(Briefs) != Briefs || LinuxTaskFiles.RootOf(Briefs) is null) ? "The launch's briefs cannot be read."
        : null;

    // Its arguments can hold a conversation's first message.
    public override string ToString() => nameof(LinuxLaunchPlan) + " { " + AgentId + ", " + ToolId + " }";
}

/// <summary>Whether an agent of a distribution can be started, as far as is known without waking the distribution.</summary>
public enum WslAgentState
{
    Ready,
    /// <summary>The distribution is not running, or whether it is could not be told. The agent, its history and its panes are kept; a start by the user starts the distribution.</summary>
    Offline,
    /// <summary>The distribution is registered no more.</summary>
    Missing,
    /// <summary>SicTerm is not turned on in the distribution.</summary>
    NotEnabled
}

public static class WslAgentStates
{
    /// <summary>The state of an agent on <paramref name="host"/>. Only a certain <see cref="WslPresence.Missing"/> says the distribution is gone: any doubt is <see cref="WslAgentState.Offline"/>.</summary>
    public static WslAgentState Of(SavedWslHost? host, WslPresence presence) => presence switch
    {
        WslPresence.Missing => WslAgentState.Missing,
        _ when host is not { Enabled: true, RemovalPending: false } => WslAgentState.NotEnabled,
        WslPresence.Running => WslAgentState.Ready,
        _ => WslAgentState.Offline
    };
}
