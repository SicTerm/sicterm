using Sic.Core.Hosts;
using Sic.Core.State;

namespace Sic.Core.Agents;

/// <summary>
/// The agents on this PC's Windows, among those of every host. What SicTerm runs, detects, turns on or reads by itself is asked of these
/// alone: another host's executable and home are that host's own names, and mean nothing, or something else, here.
/// </summary>
public static class LocalAgents
{
    public static IEnumerable<AgentDefinition> Of(IEnumerable<AgentDefinition> agents) => agents.Where(agent => agent.Host is null);

    /// <summary>
    /// The agent as <paramref name="pane"/> runs it: Settings' definition with the pane's own history home, which it was started or resumed
    /// with and keeps when the setting changes. Null for a pane on another host, of an agent not defined here, or whose home is none
    /// (<see cref="WindowsFolders.IsHome"/>).
    /// </summary>
    public static AgentDefinition? InPane(IEnumerable<AgentDefinition> agents, SavedPane pane)
    {
        if (pane.Host is not null || agents.FirstOrDefault(agent => agent.Id == pane.AgentId) is not { Host: null } defined) return null;
        if (string.IsNullOrWhiteSpace(pane.HistoryDirectory)) return defined;
        return WindowsFolders.IsHome(pane.HistoryDirectory) ? defined with { HistoryDirectory = pane.HistoryDirectory } : null;
    }

    /// <summary>
    /// The agent whose account and home stand for <paramref name="tool"/> here: of the agents of the <paramref name="running"/> panes, in
    /// order, that start it, each with its pane's home (<see cref="InPane"/>), the built-in one, whose id is the tool's, else the first; and
    /// when none runs, the built-in one, else the first defined. So an agent defined under another id, or a pane resumed from a home the
    /// setting no longer names, is read from that home while it is the one that runs. Of built-in panes with different homes, one with the
    /// home Settings has now comes first.
    /// </summary>
    public static AgentDefinition? For(IEnumerable<AgentDefinition> agents, string tool, IEnumerable<SavedPane>? running = null)
    {
        var starts = Of(agents).Where(agent => agent.ToolId == tool).ToList();
        var builtIn = starts.FirstOrDefault(agent => agent.Id == tool);
        var now = (running ?? []).Select(pane => InPane(starts, pane)).OfType<AgentDefinition>().ToList();
        return now.FirstOrDefault(agent => agent.Id == tool && ShareHome(agent, builtIn!)) ?? now.FirstOrDefault(agent => agent.Id == tool) ?? now.FirstOrDefault()
            ?? builtIn ?? starts.FirstOrDefault();
    }

    /// <summary>
    /// Whether <paramref name="other"/> keeps its history and login where <paramref name="agent"/> does: the same tool and home here. What
    /// one reads there is the other's too; of an agent with another home, it may be another account's.
    /// </summary>
    public static bool ShareHome(AgentDefinition agent, AgentDefinition other) => agent.Host is null && other.Host is null && agent.ToolId == other.ToolId
        && HomeKey(agent) == HomeKey(other);

    /// <summary>What tells one home's readings from another's: the tool and its home, however the path is cased or closed.</summary>
    public static string HomeKey(AgentDefinition agent) => agent.ToolId + "|" + Path.TrimEndingDirectorySeparator(agent.HistoryDirectory.Replace('/', '\\')).ToUpperInvariant();

    /// <summary>
    /// What a reading of one session is kept under: its home and its id. The id alone would let two homes that hold the same one (a home
    /// copied to begin another) answer for each other.
    /// </summary>
    public static string SessionKey(AgentDefinition agent, string sessionId) => HomeKey(agent) + "|" + sessionId;
}
