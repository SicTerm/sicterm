using System.Security.Cryptography;
using System.Text;
using Sic.Core.Agents;
using Sic.Core.Hosts;

namespace Sic.Core.Limits;

/// <summary>
/// Whose a plan reading of another host is: one agent's, with one history home, which is where its login is. Two agents of a distribution may
/// be logged in to two accounts of one plan, and so may one agent with two homes, so each has its readings, its files and its turn to be
/// asked to itself, and none is ever shown as another's.
/// </summary>
/// <param name="Mark">A hash of the home, the same however long it is.</param>
public sealed record HostPlanSource(HostTarget Host, string Tool, string Mark)
{
    private const int MarkLength = 32;

    /// <summary>The agent's own; null for one of this PC, or whose home is not a full path on its host.</summary>
    public static HostPlanSource? Of(AgentDefinition agent) => agent.Host is { } host && HostPath.NormalizePosix(agent.HistoryDirectory) is { } home
        ? new(host, agent.ToolId, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(home)))[..MarkLength]) : null;

    /// <summary>What the agent's reading of <paramref name="plan"/> is held under.</summary>
    public string PlanId(string plan) => Host + "|" + Tool + ":" + Mark + "|" + plan;

    /// <summary>What a reading of <paramref name="plan"/> that the host's status lines tell is held under.</summary>
    public static string PlanId(HostTarget host, string plan) => host + "|" + plan;

    /// <summary>The host and the plan of an id, and the agent where it is one agent's; no host for a plan of this PC.</summary>
    public static (HostTarget? Host, string? Tool, string Plan) Parse(string id)
    {
        if (id.LastIndexOf('|') is not (> 0 and var at)) return (null, null, id);
        var (place, plan) = (id[..at], id[(at + 1)..]);
        // A distribution's name may have the same character in it, but not end as a mark does.
        if (place.LastIndexOf('|') is > 0 and var cut && place[(cut + 1)..].Split(':') is [{ Length: > 0 } tool, { Length: MarkLength } mark] && mark.All(char.IsAsciiHexDigitLower)
            && HostTarget.TryParse(place[..cut], out var host)) return (host, tool, plan);
        return HostTarget.TryParse(place, out host) ? (host, null, plan) : (null, null, id);
    }
}

/// <summary>
/// The provider each session on another host draws on, as last answered; none for a session whose provider is none of those SicTerm shows a plan
/// for, and for one not asked about yet.
/// </summary>
public sealed class HostProviders
{
    private readonly Dictionary<(string Home, string Session), string?> _answered = [];

    private static string Home(AgentDefinition agent) => agent.ToolId + "|" + agent.HistoryKey;

    /// <summary>Keeps an answer; true when it says something new.</summary>
    public bool Keep(AgentDefinition agent, string session, string? provider)
    {
        var key = (Home(agent), session);
        if (_answered.TryGetValue(key, out var known) && known == provider) return false;
        _answered[key] = provider;
        return true;
    }

    public string? Of(AgentDefinition agent, string? session) =>
        session is null ? null : _answered.GetValueOrDefault((Home(agent), session));
}
