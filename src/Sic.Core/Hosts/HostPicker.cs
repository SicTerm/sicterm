using Sic.Core.Agents;

namespace Sic.Core.Hosts;

/// <summary>What the window says of the host something is on. This PC's Windows is never said, so a PC without a distribution turned on shows nothing of hosts.</summary>
public static class HostLabels
{
    /// <summary>The words between a name and its host.</summary>
    private const string Between = " · ";

    /// <summary>The badge of a pane, a conversation or an agent on <paramref name="host"/>: the distribution's name; null on Windows, which has none.</summary>
    public static string? Badge(HostTarget? host) => host is { IsLocal: false } ? host.Name : null;

    /// <summary>The badge of a folder or a history home by its key (<see cref="HostPath.Key"/>); null for a Windows path, a network path to a distribution included, and for a malformed key.</summary>
    public static string? BadgeOf(string? key) => HostPath.TryParseHostKey(key, out var path) ? Badge(path.Host) : null;

    /// <summary><paramref name="name"/> with its host where a badge has no place, as in a menu; the name alone on Windows.</summary>
    public static string Named(string name, HostTarget? host) => Badge(host) is { } badge ? name + Between + badge : name;

    /// <summary>What a badge is read out as.</summary>
    public static string Spoken(string badge) => "Runs in " + badge;
}

/// <summary>A tile of the New session dialog.</summary>
/// <param name="Id">The agent's id, <c>shell</c>, or for a distribution's shell the host as it is written.</param>
/// <param name="Detected">Whether the last look found its program.</param>
public sealed record SessionTile(string Id, string Name, bool Detected);

/// <summary>
/// New session's choice of host: which it offers, which it opens on, and what can be started on each. None of it asks a distribution
/// anything, so the dialog opens the same whether one runs or not.
/// </summary>
public static class HostPicker
{
    /// <summary>The hosts to choose from, Windows first and the distributions that are on by name; empty, for no choice, when none is.</summary>
    public static IReadOnlyList<HostTarget> Choices(IEnumerable<SavedWslHost>? saved)
    {
        var on = (saved ?? []).Where(host => host is { Enabled: true, RemovalPending: false }).Select(host => host.Host).Distinct()
            .OrderBy(host => host.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return on.Count == 0 ? [] : [HostTarget.Local, .. on];
    }

    public static string NameOf(HostTarget host) => HostLabels.Badge(host) ?? "Windows";

    /// <summary>The distribution whose folder <paramref name="folder"/> is, by its key or its network path, when it is among <paramref name="choices"/>; null for a Windows folder or anything else.</summary>
    public static HostTarget? HostOfFolder(string? folder, IReadOnlyList<HostTarget> choices)
    {
        var named = HostPath.TryParseHostKey(folder, out var key) ? key : WslShares.TryFromWindows(folder, out var shared) ? shared : null;
        return named is not null && !named.Host.IsLocal && choices.Contains(named.Host) ? named.Host : null;
    }

    /// <summary>
    /// The host the dialog opens on: the asked for agent's, else that of the folder it was opened for, else that of the pane being split. A
    /// Windows folder it was opened for opens it on Windows. Opened for nothing in particular, it is on the host of the agent started last.
    /// </summary>
    public static HostTarget Initial(IReadOnlyList<HostTarget> choices, string? folder, AgentDefinition? asked, HostTarget? beside, AgentDefinition? last)
    {
        HostTarget? Offered(HostTarget? host) => host is not null && choices.Contains(host) ? host : null;
        if (asked is not null) return Offered(asked.RunsOn) ?? HostTarget.Local;
        if (HostOfFolder(folder, choices) is { } named) return named;
        if (Offered(beside) is { IsLocal: false } split) return split;
        return string.IsNullOrWhiteSpace(folder) ? Offered(last?.RunsOn) ?? HostTarget.Local : HostTarget.Local;
    }

    /// <summary>
    /// What can be started on <paramref name="host"/>: its agents that are on, in the order Settings has them, and its shell last. PowerShell is
    /// Windows' alone, and each host's agents are its own.
    /// </summary>
    public static IReadOnlyList<SessionTile> Tiles(HostTarget host, IEnumerable<AgentDefinition> agents, Func<AgentDefinition, bool> detected) =>
        [.. agents.Where(agent => agent.IsOn && agent.RunsOn == host).Select(agent => new SessionTile(agent.Id, agent.Name, detected(agent))),
            host.IsLocal ? new SessionTile("shell", "PowerShell", true) : new SessionTile(host.ToString(), "WSL shell — " + host.Name, true)];

    /// <summary>
    /// The tile chosen as the dialog comes to a host: <paramref name="wanted"/> when it is there, else the same tool's as
    /// <paramref name="tool"/>, else the first. There is always one, each host having its shell.
    /// </summary>
    public static string Chosen(IReadOnlyList<SessionTile> tiles, string? wanted, string? tool, Func<string, string> toolOf) =>
        (tiles.FirstOrDefault(tile => tile.Id == wanted) ?? (tool is null ? null : tiles.FirstOrDefault(tile => toolOf(tile.Id) == tool)) ?? tiles[0]).Id;

    /// <summary>
    /// The folder a text names on a distribution, as that writes it: a path there or <c>~</c>, a folder of its own by key or network path, or a
    /// Windows folder where the distribution has it mounted. Null for another distribution's, or none; whether it is there, only the distribution can say.
    /// </summary>
    public static string? FolderOn(SavedWslHost host, string? text)
    {
        var named = text?.Trim();
        if (string.IsNullOrEmpty(named)) return null;
        // A network path to a distribution may be written with forward slashes, and is then no path of Linux' own.
        if (!WslShares.IsShare(named) && (named.StartsWith('/') || named.StartsWith('~'))) return host.FolderOf(named);
        try { return LinuxLaunchPlan.FolderFor(host, named); }
        catch (ArgumentException) { return null; }
    }
}

/// <summary>What Settings says of the agents of a distribution that is on.</summary>
/// <param name="Text">How many were found, and which.</param>
/// <param name="Note">Which are Windows' programs and which are not there; null while nothing has looked.</param>
public sealed record WslAgentSummary(string Text, string? Note)
{
    /// <summary>
    /// The summary from what is saved of the distribution's agents and, once there has been a look this run, what it found. Before one it
    /// says what an earlier run saved, and nothing of what is missing.
    /// </summary>
    public static WslAgentSummary Of(HostTarget host, IEnumerable<AgentDefinition> agents, AgentProbeReport? report)
    {
        var saved = agents.Where(agent => agent.RunsOn == host).ToList();
        if (saved.Count == 0 && report is null) return new("Agents not checked yet", null);
        var found = saved.Where(agent => IsDetected(agent, report)).Select(agent => agent.Name).ToList();
        var text = found.Count switch { 0 => "No Linux agents found", 1 => "1 Linux agent: ", _ => found.Count + " Linux agents: " } + string.Join(", ", found);
        if (report is null) return new(text, null);
        string? Line(string says, string status)
        {
            var names = saved.Where(agent => ResultOf(report, agent.ToolId)?.Status == status).Select(agent => agent.Name).ToList();
            return names.Count == 0 ? null : says + ": " + string.Join(", ", names);
        }
        var notes = new[] { Line("Windows only", AgentProbeResult.WindowsOnly), Line("Not installed", AgentProbeResult.Missing) }.OfType<string>().ToList();
        return new(text, notes.Count == 0 ? null : string.Join(" · ", notes));
    }

    /// <summary>Whether the agent's program is there as far as is known: by this run's look, else by the full path an earlier one saved.</summary>
    public static bool IsDetected(AgentDefinition agent, AgentProbeReport? report) =>
        HostPath.NormalizePosix(agent.Executable) is not null && (report is null || ResultOf(report, agent.ToolId) is not { IsFound: false });

    private static AgentProbeResult? ResultOf(AgentProbeReport report, string tool) => report.Tools.FirstOrDefault(result => result.ToolId == tool);
}
