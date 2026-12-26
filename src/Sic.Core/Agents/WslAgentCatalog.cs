using System.Security.Cryptography;
using System.Text;
using Sic.Core.Hosts;

namespace Sic.Core.Agents;

/// <summary>
/// The agents of WSL distributions among the saved ones. Each tool in each distribution is an agent of its own, under an id made from the
/// two alone, so it is the same at every start and on every PC and never another's: <c>w</c>, the tool, and the first 22 hexadecimal digits
/// of the SHA-256 of the distribution's identity and the tool, <c>wclaude4f…</c>. The id is what the catalog, the pins and the saved panes
/// keep, so one that has been saved stays that agent's, switched off or not, for as long as it is saved.
/// </summary>
public static class WslAgentCatalog
{
    /// <summary>The tools looked for in a distribution, in the order agents are listed in.</summary>
    public static readonly IReadOnlyList<string> Tools = ["agy", "claude", "codex", "grok", "opencode"];

    private const int DigestLength = 22;

    /// <summary>The id of <paramref name="toolId"/> on <paramref name="host"/>; <paramref name="attempt"/> counts the ids before it that were another agent's.</summary>
    public static string IdFor(HostTarget host, string toolId, int attempt = 0)
    {
        if (host.Kind != HostKind.Wsl) throw new ArgumentException("Not a WSL distribution.", nameof(host));
        if (!Tools.Contains(toolId)) throw new ArgumentException("Not a tool SicTerm knows.", nameof(toolId));
        ArgumentOutOfRangeException.ThrowIfNegative(attempt);
        return IdOf(host, toolId, attempt);
    }

    /// <summary><see cref="IdFor"/> without its checks: asked of a tool SicTerm no longer has too.</summary>
    internal static string IdOf(HostTarget host, string toolId, int attempt = 0)
    {
        var input = host.Identity + "\0" + toolId + (attempt == 0 ? "" : "\0" + attempt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return "w" + toolId + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..DigestLength];
    }

    /// <summary>
    /// The id the tool has on the host: the one saved for it, else the first of <see cref="IdFor(HostTarget, string, int)"/>'s that no saved
    /// agent has, one switched off included.
    /// </summary>
    public static string Allocate(HostTarget host, string toolId, IEnumerable<AgentDefinition> saved) => Allocate(host, toolId, saved, IdFor);

    /// <summary><see cref="Allocate(HostTarget, string, IEnumerable{AgentDefinition})"/> with the ids <paramref name="idFor"/> gives, for a test of two that meet.</summary>
    internal static string Allocate(HostTarget host, string toolId, IEnumerable<AgentDefinition> saved, Func<HostTarget, string, int, string> idFor)
    {
        var agents = saved.ToList();
        if (Find(agents, host, toolId) is { } known) return known.Id;
        var taken = agents.Select(agent => agent.Id).ToHashSet(StringComparer.Ordinal);
        for (var attempt = 0; ; attempt++)
            if (idFor(host, toolId, attempt) is var id && !taken.Contains(id)) return id;
    }

    /// <summary>The saved agent that is <paramref name="toolId"/> on <paramref name="host"/>; null when there is none.</summary>
    public static AgentDefinition? Find(IEnumerable<AgentDefinition> agents, HostTarget host, string toolId) =>
        agents.FirstOrDefault(agent => agent.RunsOn == host && agent.ToolId == toolId);

    /// <summary>The ids saved for more than one agent, each a different tool or host. What is kept under one could be either's, so neither is changed.</summary>
    public static IReadOnlyList<string> Conflicts(IEnumerable<AgentDefinition> agents) =>
        [.. agents.GroupBy(agent => agent.Id, StringComparer.Ordinal).Where(group => group.Select(agent => (agent.RunsOn, agent.ToolId)).Distinct().Count() > 1).Select(group => group.Key)];

    /// <summary>
    /// <paramref name="saved"/> with what a look at <paramref name="host"/> found, or null when nothing changes. Only a look that came to its
    /// end changes anything: a host that is not running, or did not answer, leaves every agent as it was. A tool not saved yet is added,
    /// undecided, and turned on when it was found; one that is off stays off, and one that is on stays on. An executable and a history home
    /// that were saved are kept, but for a bare name, which becomes the path found, and a path nothing is at any more.
    /// </summary>
    public static List<AgentDefinition>? Merge(IEnumerable<AgentDefinition> saved, HostTarget host, AgentProbeReport? report)
    {
        if (host.Kind != HostKind.Wsl) throw new ArgumentException("Not a WSL distribution.", nameof(host));
        if (report is null) return null;
        var agents = saved.ToList();
        var conflicts = Conflicts(agents);
        var changed = false;
        foreach (var tool in Tools)
        {
            // One result for each tool; a report that says two things of one says nothing of it.
            if (report.Tools.Where(result => result.ToolId == tool).ToList() is not [var result] || PathOf(result.HistoryHome) is not { } home) continue;
            var found = result.IsFound && PathOf(result.Executable) is not null ? result.Executable : null;
            var index = agents.FindIndex(agent => agent.RunsOn == host && agent.ToolId == tool);
            if (index < 0)
            {
                agents.Add(new(Allocate(host, tool, agents), NameOf(tool), found ?? tool, [], home, found is null ? null : true, Tool: tool, Host: host));
                changed = true;
                continue;
            }
            var agent = agents[index];
            if (conflicts.Contains(agent.Id)) continue;
            var settled = agent with
            {
                Executable = found is not null && (!agent.Executable.StartsWith('/') || result.ConfiguredMissing == true) ? found : agent.Executable,
                HistoryDirectory = string.IsNullOrWhiteSpace(agent.HistoryDirectory) ? home : agent.HistoryDirectory,
                Enabled = agent.Enabled ?? (found is null ? null : true)
            };
            if (settled == agent) continue;
            agents[index] = settled;
            changed = true;
        }
        return changed ? agents : null;
    }

    /// <summary>A full path as the settings may keep it; null for any other, and for one longer than Linux takes (as <see cref="Bridges.BridgeProtocol.IsStatPath"/>).</summary>
    private static string? PathOf(string? path) => path is not null && Encoding.UTF8.GetByteCount(path) < 4096 ? HostPath.NormalizePosix(path) : null;

    private static string NameOf(string tool) => tool switch
    {
        "agy" => "Antigravity",
        "claude" => "Claude Code",
        "codex" => "Codex",
        "grok" => "Grok",
        "opencode" => "OpenCode",
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, "Not a tool SicTerm knows.")
    };
}
