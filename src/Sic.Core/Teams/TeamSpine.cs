namespace Sic.Core.Teams;

/// <summary>
/// What a pane's header says of its part in an agent team, by the edge at its left (the spine) and the parts beside it:
/// <list type="bullet">
/// <item><see cref="None"/>: no team (S0), a lead with Direct off (S1), or on with no sub-agent open (S2): no spine.</item>
/// <item><see cref="Lead"/>: Direct on and one or more sub-agents open (S3): an accent spine and the Lead · N chip.</item>
/// <item><see cref="Follower"/>: a sub-agent its lead directs (F1): an accent spine.</item>
/// <item><see cref="Blocked"/>: a sub-agent waiting on a prompt only the user answers (F2): a danger spine.</item>
/// <item><see cref="TakenOver"/>: a sub-agent the user took over (F3): a warning spine.</item>
/// <item><see cref="Orphaned"/>: a sub-agent whose lead closed (F4), or is not back since a restart: no spine, its role kept, muted.</item>
/// <item><see cref="Exited"/>: a sub-agent whose process ended (F5): a neutral spine.</item>
/// </list>
/// </summary>
public enum SpineState { None, Lead, Follower, Blocked, TakenOver, Orphaned, Exited }

/// <summary>A sub-agent on its lead's Lead · N chip: working, taken over, waiting on the user, exited, failed (its last turn ended on an error and none has begun since), or ready, which has no pip, as a ready session has no dot.</summary>
public enum PipState { Working, TakenOver, Blocked, Exited, Ready, Failed }

/// <summary>What a pane's spine is decided from.</summary>
/// <param name="DirectOn">A lead's Direct switch is on.</param>
/// <param name="ActiveFollowers">The lead's sub-agents still open.</param>
/// <param name="IsFollower">The pane is a sub-agent whose lead is open.</param>
/// <param name="State">A sub-agent's state.</param>
/// <param name="Control">Who drives a sub-agent.</param>
/// <param name="Orphaned">The pane is a sub-agent that is not joined to its lead: the lead closed, or it was not joined again since a restart.</param>
public sealed record SpineFacts(bool DirectOn = false, int ActiveFollowers = 0, bool IsFollower = false, ChildState? State = null,
    ChildControl Control = ChildControl.Lead, bool Orphaned = false);

/// <summary>The pips a Lead · N chip shows: at most <see cref="TeamSpine.MaxPips"/>, in the order the sub-agents started, how many more there are, and how many are ready and so have none.</summary>
public sealed record PipSummary(IReadOnlyList<PipState> Shown, int More, int Ready = 0)
{
    /// <summary>Every sub-agent counted, shown or not.</summary>
    public int Total => Shown.Count + More + Ready;

    /// <summary>What follows the pips: "+n" past the pips shown, else nothing.</summary>
    public string MoreText => More > 0 ? "+" + More : "";
}

/// <summary>The rules for a team pane's spine and its lead's pips.</summary>
public static class TeamSpine
{
    /// <summary>The most pips a Lead · N chip shows before "+n".</summary>
    public const int MaxPips = 4;

    /// <summary>
    /// The spine for <paramref name="facts"/>. A sub-agent's end outranks a prompt, a prompt outranks a takeover (the user must
    /// act on it whoever has control), and a takeover outranks its lead's control. A lead needs Direct on and a sub-agent open.
    /// </summary>
    public static SpineState Of(SpineFacts facts)
    {
        if (facts.IsFollower)
        {
            if (facts.State == ChildState.Exited) return SpineState.Exited;
            // Stopped at its usage limit needs the user's eye as a prompt does.
            if (facts.State is ChildState.Blocked or ChildState.Quota) return SpineState.Blocked;
            return facts.Control == ChildControl.User ? SpineState.TakenOver : SpineState.Follower;
        }
        if (facts.Orphaned) return SpineState.Orphaned;
        return facts.DirectOn && facts.ActiveFollowers > 0 ? SpineState.Lead : SpineState.None;
    }

    /// <summary>
    /// A sub-agent's pip: exited, waiting on the user, taken over, working (starting included), failed, or else ready. One whose
    /// turn ended on an error is at rest and takes a send again, so its state is idle; <paramref name="failed"/> tells it from one that is ready.
    /// </summary>
    public static PipState Pip(ChildState state, ChildControl control, bool failed = false) => state switch
    {
        ChildState.Exited => PipState.Exited,
        ChildState.Blocked or ChildState.Quota => PipState.Blocked,
        _ => control == ChildControl.User ? PipState.TakenOver : state == ChildState.Idle ? failed ? PipState.Failed : PipState.Ready : PipState.Working
    };

    /// <summary>The pip of the sub-agent <paramref name="turns"/> are of.</summary>
    public static PipState Pip(ChildTurns turns) => Pip(turns.State, turns.Control, Failed(turns));

    /// <summary>Whether a sub-agent of its lead's is at rest after a turn that ended on an error; its next turn, or one of its own, ends that. One the user took over is theirs to see to, so it is not said to have failed until Hand back.</summary>
    public static bool Failed(ChildTurns turns) => turns.Control == ChildControl.Lead && turns.State == ChildState.Idle && turns.Current?.Status == TurnStatus.Error;

    /// <summary>Whether a sub-agent needs someone: it waits on a prompt, stopped at its usage limit, or failed. Team Comms' roster hides these last.</summary>
    public static bool Troubled(PipState pip) => pip is PipState.Blocked or PipState.Failed;

    /// <summary>A sub-agent's state in words, for its lead's roster and Team Comms' chips, with the user's name for a prompt that waits (<see cref="TeamCommsLog.WaitingLabel"/>).</summary>
    public static string StateWords(ChildTurns turns, string? userName) => turns.State switch
    {
        ChildState.Exited => "Exited",
        ChildState.Blocked => TeamCommsLog.WaitingLabel(userName),
        ChildState.Quota => QuotaSignals.HeaderBadge,
        _ when turns.Control == ChildControl.User => "User control",
        ChildState.Starting => "Starting",
        ChildState.Working => "Working",
        _ => Failed(turns) ? "Failed" : "Ready"
    };

    /// <summary>The pips of <paramref name="followers"/>, given in the order they started: the first <paramref name="max"/>, and a count of the rest.</summary>
    public static PipSummary Summarize(IEnumerable<PipState> followers, int max = MaxPips)
    {
        var all = followers.ToList();
        // One that is ready takes no place from one that is not, so a waiting sub-agent is not left in the count of the rest.
        var marked = all.Where(pip => pip != PipState.Ready).ToList();
        var shown = Math.Max(0, Math.Min(max, marked.Count));
        return new PipSummary(marked.Take(shown).ToList(), marked.Count - shown, all.Count - marked.Count);
    }

    /// <summary>The chip's words: "Lead · 3".</summary>
    public static string LeadLabel(int followers) => "Lead · " + followers;

    /// <summary>The words for a pip's state, for the roster and a screen reader.</summary>
    public static string Words(PipState pip) => pip switch
    {
        PipState.Blocked => "Needs you",
        PipState.TakenOver => "You have it",
        PipState.Exited => "Exited",
        PipState.Failed => "Failed",
        PipState.Ready => "Ready",
        _ => "Working"
    };
}

/// <summary>A team whose last pane closed: its lead and every sub-agent it started.</summary>
public sealed record ClosedTeam(string LeadId, IReadOnlyList<string> Members);

/// <summary>
/// Who belongs to which team, for as long as Team Comms keeps its lines: a team is its lead and every sub-agent it started, and
/// its lines stay until the last of them closes, so a sub-agent left behind by its lead (an orphan) still shows what was said.
/// Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class TeamMembership
{
    private readonly Dictionary<string, Team> _teams = new(StringComparer.Ordinal);

    private sealed class Team
    {
        public bool LeadOpen { get; set; } = true;
        /// <summary>Every sub-agent the lead started, in order, open or closed.</summary>
        public List<string> Members { get; } = [];
        public HashSet<string> Open { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Records that <paramref name="leadId"/> started <paramref name="childId"/>.</summary>
    public void AddMember(string leadId, string childId)
    {
        if (!_teams.TryGetValue(leadId, out var team)) _teams[leadId] = team = new Team();
        // A lead that was closed and is open again has its sub-agent back.
        team.LeadOpen = true;
        if (!team.Members.Contains(childId)) team.Members.Add(childId);
        team.Open.Add(childId);
    }

    /// <summary>
    /// Has a team as it was when SicTerm was closed, of the panes that are back. Unlike <see cref="AddMember"/> it takes no sub-agent for a sign that the lead is open: where the lead's pane is gone,
    /// the team goes with the last of <paramref name="members"/>.
    /// </summary>
    /// <param name="members">The lead's sub-agents that have a pane, in the order they started.</param>
    public void Restore(string leadId, bool leadOpen, IEnumerable<string> members)
    {
        var open = members.ToList();
        // Nothing would ever close it.
        if (!leadOpen && open.Count == 0) return;
        foreach (var member in open) AddMember(leadId, member);
        if (!_teams.TryGetValue(leadId, out var team)) _teams[leadId] = team = new Team();
        team.LeadOpen = leadOpen;
    }

    /// <summary>The lead of the team <paramref name="paneId"/> belongs to, its own id for a lead; null for a pane of no team.</summary>
    public string? TeamOf(string paneId)
    {
        if (_teams.ContainsKey(paneId)) return paneId;
        foreach (var (lead, team) in _teams) if (team.Open.Contains(paneId)) return lead;
        return null;
    }

    /// <summary>Whether <paramref name="leadId"/>'s lead pane is still open.</summary>
    public bool LeadOpen(string leadId) => _teams.TryGetValue(leadId, out var team) && team.LeadOpen;

    /// <summary>Every sub-agent the lead started, open or closed, in order.</summary>
    public IReadOnlyList<string> MembersOf(string leadId) => _teams.TryGetValue(leadId, out var team) ? team.Members.ToArray() : [];

    /// <summary>The lead's sub-agents still open, in the order they started.</summary>
    public IReadOnlyList<string> OpenMembersOf(string leadId) => _teams.TryGetValue(leadId, out var team) ? team.Members.Where(team.Open.Contains).ToArray() : [];

    /// <summary>Whether a team's lines are kept: its lead or one of its sub-agents is still open.</summary>
    public bool Retains(string leadId) => _teams.TryGetValue(leadId, out var team) && (team.LeadOpen || team.Open.Count > 0);

    /// <summary>
    /// <paramref name="paneId"/> closed: it leaves the teams it was in. Returns the teams now empty, with every sub-agent they had,
    /// whose lines may go; a pane of no team is returned as a team of its own, as a lead that never started a sub-agent may have lines.
    /// </summary>
    public IReadOnlyList<ClosedTeam> Close(string paneId)
    {
        var emptied = new List<ClosedTeam>();
        var known = false;
        foreach (var (lead, team) in _teams.ToArray())
        {
            if (lead == paneId) { team.LeadOpen = false; known = true; }
            else if (team.Open.Remove(paneId)) known = true;
            else continue;
            if (!team.LeadOpen && team.Open.Count == 0) { _teams.Remove(lead); emptied.Add(new ClosedTeam(lead, team.Members.ToArray())); }
        }
        if (!known) emptied.Add(new ClosedTeam(paneId, []));
        return emptied;
    }
}
