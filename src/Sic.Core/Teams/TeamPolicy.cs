using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>A sub-agent's state as its lead sees it.</summary>
public enum ChildState { Starting, Working, Blocked, Idle, Exited }

/// <summary>Who drives a sub-agent: its lead, or the user, who took it over and has not handed it back.</summary>
public enum ChildControl { Lead, User }

/// <summary>The limits on what one directing pane may start.</summary>
/// <param name="RunningChildren">Sub-agents running at once, per directing pane; finished ones left open do not count.</param>
/// <param name="SpawnsPerHour">Sub-agents started in any hour, per directing pane, so a loop cannot spend the user's plan.</param>
/// <param name="PanesRunning">Panes running at once across the workspace (SicTerm's own limit).</param>
public sealed record TeamLimits(int RunningChildren = TeamLimits.DefaultRunning, int SpawnsPerHour = TeamLimits.DefaultHourly, int PanesRunning = 32)
{
    public const int DefaultRunning = 4, MaxRunning = 16, DefaultHourly = 12, MaxHourly = 120;

    /// <summary>Settings → SicTeams' running limit, within 1 and <see cref="MaxRunning"/> (SicTerm's panes per tab).</summary>
    public static int ClampRunning(int value) => Math.Clamp(value, 1, MaxRunning);

    /// <summary>Settings → SicTeams' hourly limit, within 1 and <see cref="MaxHourly"/>.</summary>
    public static int ClampHourly(int value) => Math.Clamp(value, 1, MaxHourly);

    /// <summary>The limits Settings → SicTeams sets, each clamped.</summary>
    public static TeamLimits From(int running, int hourly) => new(ClampRunning(running), ClampHourly(hourly));
}

/// <summary>The pane that calls, as SicTerm knows it.</summary>
/// <param name="PaneId">Its pane id.</param>
/// <param name="Tool">The tool it runs (<see cref="AgentDefinition.ToolId"/>); "shell" for a PowerShell tab.</param>
/// <param name="IsChild">It is itself a sub-agent.</param>
/// <param name="DirectOn">The pane header's Direct switch is on.</param>
/// <param name="Confirmed">The user has answered Allow to its first-spawn question.</param>
public sealed record TeamCaller(string PaneId, string Tool, bool IsChild, bool DirectOn, bool Confirmed);

/// <summary>What a spawn would do, gathered by the host.</summary>
/// <param name="Profile">The profile asked for; null when there is none of that id.</param>
/// <param name="AgentOn">The profile's agent is on in Settings → Agents.</param>
/// <param name="Folder">The folder asked for, full.</param>
/// <param name="AllowedFolders">The caller's own folder and its workspace's listed folders.</param>
/// <param name="RunningChildren">The caller's sub-agents running now.</param>
/// <param name="SpawnsLastHour">Sub-agents the caller started in the last hour.</param>
/// <param name="PanesRunning">Panes running now in the caller's workspace.</param>
/// <param name="Tool">The tool the profile's agent starts (<see cref="AgentDefinition.ToolId"/>); null for the agent's id itself.</param>
public sealed record SpawnFacts(TeamProfile? Profile, bool AgentOn, string Folder, IReadOnlyList<string> AllowedFolders, int RunningChildren, int SpawnsLastHour, int PanesRunning, string? Tool = null);

/// <summary>A sub-agent as the policy needs it.</summary>
public sealed record ChildFacts(string PaneId, string? LeadPaneId, ChildState State, ChildControl Control);

/// <summary>The policy's answer: allowed, allowed once the user agrees, or refused with a reason.</summary>
public readonly record struct TeamDecision(string? Reason, string Message, bool NeedsConfirmation = false)
{
    public bool Allowed => Reason is null;
    public static TeamDecision Allow { get; } = new(null, "");
    public static TeamDecision Refuse(string reason, string message) => new(reason, message);
    public TeamRefusal ToRefusal() => new(Reason ?? TeamRefusal.BadRequest, Message);
}

/// <summary>
/// Who may direct whom, as plain rules checked on every call, in this order: the window's setting, the pane's own Direct switch,
/// what the pane is, then what is asked. A pane directs only the sub-agents it started; it never reaches a shell, an unrelated
/// pane, a folder outside its own and its workspace's, or a profile the user has not opened to agents. It never answers a
/// permission prompt: a send to a sub-agent waiting on the user is refused, and a send waits for the sub-agent to be idle.
/// The pane token behind these checks guards against a confused agent, not against a program running as the user, which can
/// read SicTerm's files anyway.
/// </summary>
public static class TeamPolicy
{
    /// <summary>The checks every call makes first: the setting, the Direct switch, and that the caller can lead at all.</summary>
    public static TeamDecision Lead(bool allowDirection, TeamCaller caller)
    {
        if (!allowDirection) return TeamDecision.Refuse(TeamRefusal.DirectionDisabled, "Agents directing panes is off in Settings → SicTeams.");
        if (caller.Tool == "shell" || !AgentAdapters.Of(caller.Tool).CanLead) return TeamDecision.Refuse(TeamRefusal.NotALead, "This pane's agent cannot direct other panes.");
        if (caller.IsChild) return TeamDecision.Refuse(TeamRefusal.NotALead, "A sub-agent cannot direct panes of its own.");
        if (!caller.DirectOn) return TeamDecision.Refuse(TeamRefusal.DirectOff, "Direct is off in this pane's header.");
        return TeamDecision.Allow;
    }

    /// <summary>Whether <paramref name="caller"/> may start a sub-agent as <paramref name="facts"/> describe; the first time, once the user agrees.</summary>
    public static TeamDecision Spawn(bool allowDirection, TeamLimits limits, TeamCaller caller, SpawnFacts facts)
    {
        var lead = Lead(allowDirection, caller);
        if (!lead.Allowed) return lead;
        if (facts.Profile is not { } profile) return TeamDecision.Refuse(TeamRefusal.UnknownProfile, "There is no profile of that name in Settings → SicTeams.");
        if (!profile.AllowSpawn) return TeamDecision.Refuse(TeamRefusal.ProfileManualOnly, profile.Name + " is Manual only in Settings → SicTeams.");
        if (!facts.AgentOn) return TeamDecision.Refuse(TeamRefusal.AgentOff, profile.Name + "'s agent is off in Settings → Agents.");
        if (!AgentAdapters.Of(facts.Tool ?? profile.Agent).CanBeChild) return TeamDecision.Refuse(TeamRefusal.ToolUnsupported, profile.Name + "'s agent cannot be a sub-agent yet.");
        if (!FolderAllowed(facts.Folder, facts.AllowedFolders))
            return TeamDecision.Refuse(TeamRefusal.FolderNotAllowed, "A sub-agent opens only in this pane's folder or a folder listed for its workspace.");
        if (facts.RunningChildren >= limits.RunningChildren)
            return TeamDecision.Refuse(TeamRefusal.RunningLimit, $"{limits.RunningChildren} sub-agents are already running from this pane.");
        if (facts.SpawnsLastHour >= limits.SpawnsPerHour)
            return TeamDecision.Refuse(TeamRefusal.HourlyLimit, $"This pane has started {limits.SpawnsPerHour} sub-agents in the last hour.");
        if (facts.PanesRunning >= limits.PanesRunning)
            return TeamDecision.Refuse(TeamRefusal.PaneLimit, $"The limit is {limits.PanesRunning} panes running at once across a workspace's tabs.");
        return caller.Confirmed ? TeamDecision.Allow : new TeamDecision(null, "", NeedsConfirmation: true);
    }

    /// <summary>Whether <paramref name="caller"/> may follow up with <paramref name="child"/>: its own, in the lead's hands, idle.</summary>
    public static TeamDecision Send(bool allowDirection, TeamCaller caller, ChildFacts? child)
    {
        var own = Own(allowDirection, caller, child);
        if (!own.Allowed) return own;
        if (child!.Control == ChildControl.User) return TeamDecision.Refuse(TeamRefusal.TakenOver, "The user has control of this sub-agent until it is handed back.");
        return child.State switch
        {
            ChildState.Exited => TeamDecision.Refuse(TeamRefusal.Exited, "This sub-agent has exited."),
            ChildState.Blocked => TeamDecision.Refuse(TeamRefusal.Blocked, "This sub-agent is waiting on the user, who alone answers it."),
            ChildState.Working or ChildState.Starting => TeamDecision.Refuse(TeamRefusal.Busy, "This sub-agent is still working; wait for its turn to end."),
            _ => TeamDecision.Allow
        };
    }

    /// <summary>Whether <paramref name="caller"/> may close <paramref name="child"/>: its own, and not taken over by the user.</summary>
    public static TeamDecision Close(bool allowDirection, TeamCaller caller, ChildFacts? child)
    {
        var own = Own(allowDirection, caller, child);
        if (!own.Allowed) return own;
        return child!.Control == ChildControl.User ? TeamDecision.Refuse(TeamRefusal.TakenOver, "The user has control of this sub-agent until it is handed back.") : TeamDecision.Allow;
    }

    /// <summary>Whether <paramref name="caller"/> may wait on or read <paramref name="child"/>: its own, whoever drives it now.</summary>
    public static TeamDecision Observe(bool allowDirection, TeamCaller caller, ChildFacts? child) => Own(allowDirection, caller, child);

    /// <summary>
    /// Whether <paramref name="folder"/> is one of <paramref name="roots"/> or inside one: full paths, compared without case and
    /// by whole names, so C:\Repos\sic does not admit C:\Repos\sicterm. A relative or malformed path is never allowed.
    /// </summary>
    public static bool FolderAllowed(string? folder, IEnumerable<string> roots)
    {
        if (Normal(folder) is not { } wanted) return false;
        foreach (var root in roots)
        {
            if (Normal(root) is not { } allowed) continue;
            if (string.Equals(wanted, allowed, StringComparison.OrdinalIgnoreCase)) return true;
            if (wanted.StartsWith(allowed.EndsWith('\\') || allowed.EndsWith('/') ? allowed : allowed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static TeamDecision Own(bool allowDirection, TeamCaller caller, ChildFacts? child)
    {
        var lead = Lead(allowDirection, caller);
        if (!lead.Allowed) return lead;
        if (child is null) return TeamDecision.Refuse(TeamRefusal.UnknownPane, "There is no such pane.");
        if (child.LeadPaneId != caller.PaneId) return TeamDecision.Refuse(TeamRefusal.NotYourPane, "A pane directs only the sub-agents it started.");
        return TeamDecision.Allow;
    }

    private static string? Normal(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
}
