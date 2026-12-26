using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>
/// What a caller may see of SicTerm's saved history and plan readings, by the host it was authenticated as calling from, never one it
/// names (<see cref="TeamServer"/>). A caller on this PC's Windows sees everything, as it always has. One on a WSL distribution or an SSH
/// host sees the conversations of the agents on that host alone: none of Windows', none of another host's, and none that cannot be
/// placed. SicTerm's readings in its limits folder are of the accounts its agents use on this PC, so such a caller gets none of
/// them, only those kept of its own host's agents (<see cref="Limits.HostReadings"/>).
/// </summary>
public sealed class TeamHostScope
{
    private readonly HashSet<string>? _agents;

    public TeamHostScope(HostTarget caller, IEnumerable<AgentDefinition> agents)
    {
        Caller = caller;
        if (!caller.IsLocal) _agents = agents.Where(agent => agent.RunsOn == caller).Select(agent => agent.Id).ToHashSet(StringComparer.Ordinal);
    }

    public HostTarget Caller { get; }

    /// <summary>The agents a search is kept to; null for every agent.</summary>
    public IReadOnlyCollection<string>? Agents => _agents;

    /// <summary>Whether the caller may read this PC's plan limits, or be told anything taken from them: the notes ls and spawn give among them.</summary>
    public bool SeesLimits => Caller.IsLocal;

    /// <summary>Whether a note of <paramref name="agent"/>'s plan may be given to the caller: never of an agent on another host, whose account is not one SicTerm reads.</summary>
    public bool SeesLimitsOf(AgentDefinition? agent) => SeesLimits && agent?.Host is null;

    /// <summary>
    /// Whether the caller may see a conversation: for a caller on another host, one of an agent there, read from a home there, so what an
    /// agent left in the catalog before it was moved to that host stays out.
    /// </summary>
    public bool Sees(Conversation conversation) =>
        _agents is null || _agents.Contains(conversation.AgentId) && HostPath.TryParseHostKey(conversation.HistoryDirectory, out var home) && home.Host == Caller;
}
