using Sic.Core.State;

namespace Sic.Core.Sessions;

/// <summary>
/// The panes whose new session is known only by its agent, its folder and the time it began, and is not linked yet. A session found there
/// belongs to a pane for certain only when no other such pane of the agent runs in the folder; and what began while one did is nobody's for
/// certain once that one has ended unlinked, since it may have been its own. One that was linked took its session with it, and keeps it
/// from the others after it is closed (<see cref="Take"/>).
/// Not thread-safe: SicTerm uses it from the UI thread only.
/// </summary>
public sealed class CreationClaims
{
    /// <summary>What a pane's end is put off by, over how far before the time asked for the agents' histories are searched.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    private readonly List<CreationClaim> _open = [];
    private readonly Dictionary<string, HashSet<string>> _taken = new(StringComparer.Ordinal);

    /// <summary>
    /// A pane of the agent has the session, however it came by it. No other pane is given it from here on, though its own may be closed, or
    /// go on to another session, while they still run unlinked.
    /// </summary>
    public void Take(string agentId, string sessionId)
    {
        if (!_taken.TryGetValue(agentId, out var taken)) _taken[agentId] = taken = new(StringComparer.OrdinalIgnoreCase);
        taken.Add(sessionId);
    }

    /// <summary>The same of the session a pane has now, when it is a distribution's and has one: said as the pane is made, linked already or not, and at each change.</summary>
    public void Take(SavedPane pane)
    {
        if (pane is { Host: not null, SessionId: { } had }) Take(pane.AgentId, had);
    }

    /// <summary>The agent's sessions that some pane has had.</summary>
    public IReadOnlySet<string> TakenOf(string agentId) => _taken.GetValueOrDefault(agentId) ?? None;
    private static readonly HashSet<string> None = [];

    /// <summary>A pane's session was launched in <paramref name="folder"/>, by its key. An earlier one of the same pane has ended, whatever became of it.</summary>
    public CreationClaim Enter(string pane, string agentId, string folder, DateTimeOffset launchedAt)
    {
        foreach (var former in _open.Where(claim => claim.Pane == pane).ToList()) Leave(former, sessionId: null, launchedAt);
        var entered = new CreationClaim(pane, agentId, folder, launchedAt);
        _open.Add(entered);
        return entered;
    }

    /// <summary>Whether the claim still stands: its pane has started nothing since.</summary>
    public bool Holds(CreationClaim claim) => _open.Contains(claim);

    /// <summary>Whether no other pane's session could be the one found.</summary>
    public bool IsAlone(CreationClaim claim) => Holds(claim) && !Others(claim).Any();

    /// <summary>The pane was linked to <paramref name="sessionId"/>, or ended without (null): then what began up to now is left to the user to link.</summary>
    public void Leave(CreationClaim claim, string? sessionId, DateTimeOffset at)
    {
        if (!_open.Remove(claim)) return;
        if (sessionId is not null) { Take(claim.AgentId, sessionId); return; }
        foreach (var other in Others(claim)) if (at + Slack > other.Since) other.Since = at + Slack;
    }

    private IEnumerable<CreationClaim> Others(CreationClaim claim) => _open.Where(other => other.Pane != claim.Pane && other.AgentId == claim.AgentId && string.Equals(other.Folder, claim.Folder, StringComparison.Ordinal));
}

/// <summary>One pane's (<see cref="CreationClaims"/>).</summary>
public sealed class CreationClaim
{
    internal CreationClaim(string pane, string agentId, string folder, DateTimeOffset launchedAt) => (Pane, AgentId, Folder, Since) = (pane, agentId, folder, launchedAt);

    public string Pane { get; }
    public string AgentId { get; }
    public string Folder { get; }

    /// <summary>What began before this is not known to be the pane's: its launch, or the end of another pane that was never linked.</summary>
    public DateTimeOffset Since { get; internal set; }

    /// <summary>
    /// The time an agent's sessions on another host are asked for from, for one of a pane that was started at <paramref name="since"/>. Antigravity's
    /// are looked for from before the time asked for (<see cref="AgyHistoryReader.Before"/>), which is taken back here: that is as long as a start waits
    /// for the answer about its theme (<see cref="Hosts.HostLight"/>), and a conversation begun meanwhile is another's. Its own comes seconds after.
    /// </summary>
    public static DateTimeOffset SearchFrom(string toolId, DateTimeOffset since) => toolId == "agy" ? since + AgyHistoryReader.Before : since.AddSeconds(-1);
}
