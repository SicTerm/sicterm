using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Terminals;

namespace Sic.Core.Teams;

/// <summary>A sub-agent's state as its lead sees it. Quota: its lead's last turn stopped at its usage limit and the user has not taken it over.</summary>
public enum ChildState { Starting, Working, Blocked, Idle, Exited, Quota }

/// <summary>Who drives a sub-agent: its lead, or the user, who took it over and has not handed it back.</summary>
public enum ChildControl { Lead, User }

/// <summary>How far a lead's send to a sub-agent is: nothing typed, its line typed, or its Enter pressed.</summary>
public enum SendStep { None, Typed, Entered }

/// <summary>The limits on what one directing pane may start and send.</summary>
/// <param name="RunningChildren">Sub-agents running at once, per directing pane; a finished one left open counts until it is closed or exits.</param>
/// <param name="SpawnsPerHour">Spawn questions and starts without a question per hour, per directing pane.</param>
/// <param name="PanesRunning">Panes running at once across the workspace: SicTerm's own limit, which every start is held to (<see cref="Sessions.ResumeAll.LiveLimit"/>).</param>
/// <param name="SendsPerHour">Messages sent to its sub-agents in any hour, per directing pane, counted as spawns are.</param>
/// <param name="WakesPerHour">Wakes of a lead at rest in any hour, per lead (<see cref="TeamWake"/>): a stop against a loop that runs away.</param>
public sealed record TeamLimits(int RunningChildren = TeamLimits.DefaultRunning, int SpawnsPerHour = TeamLimits.DefaultHourly, int PanesRunning = Sessions.ResumeAll.LiveLimit,
    int SendsPerHour = TeamLimits.DefaultSends, int WakesPerHour = TeamLimits.DefaultWakes)
{
    public const int DefaultRunning = 6, DefaultHourly = 60, MaxHourly = 10_000, DefaultSends = 200, MaxSends = 10_000, DefaultWakes = 120, MaxWakes = 10_000;

    /// <summary>
    /// The most sub-agents one lead may run. Not bound by the panes of a tab (<see cref="State.PaneLayout.MaxPanes"/>), as a sub-agent the lead's tab has no room
    /// for gets a tab of its own; only by the panes a workspace runs, of which it is half, so that one lead at its most leaves room for others.
    /// </summary>
    public const int MaxRunning = Sessions.ResumeAll.LiveLimit / 2;

    /// <summary>Settings → SicTeams' running limit, within 1 and <see cref="MaxRunning"/>.</summary>
    public static int ClampRunning(int value) => Math.Clamp(value, 1, MaxRunning);

    /// <summary>Settings → SicTeams' hourly limit, within 1 and <see cref="MaxHourly"/>.</summary>
    public static int ClampHourly(int value) => Math.Clamp(value, 1, MaxHourly);

    /// <summary>Settings → SicTeams' hourly send limit, within 1 and <see cref="MaxSends"/>.</summary>
    public static int ClampSends(int value) => Math.Clamp(value, 1, MaxSends);

    /// <summary>Settings → SicTeams' hourly wake limit, within 1 and <see cref="MaxWakes"/>.</summary>
    public static int ClampWakes(int value) => Math.Clamp(value, 1, MaxWakes);

    /// <summary>The fewest spawn requests a lead may have waiting or being asked about, and the fewest across the window.</summary>
    private const int LeastQueued = 4, LeastQueuedInWindow = 16;

    /// <summary>
    /// The most spawn requests one lead may have waiting or being asked about: as many as it may run, so that it can fill its slots in one go; but
    /// four for a start the user may be asked about (<paramref name="mayAsk"/>, <see cref="SpawnChoice.MayAsk"/>), so that no user is given a long row of questions.
    /// </summary>
    public static int SpawnQueuePerLead(int runningLimit, bool mayAsk) => mayAsk ? LeastQueued : Math.Clamp(runningLimit, LeastQueued, MaxRunning);

    /// <summary>The same across the window: room for four leads that each have <paramref name="perLead"/>.</summary>
    public static int SpawnQueueInWindow(int perLead) => Math.Max(LeastQueuedInWindow, Math.Clamp(perLead, LeastQueued, MaxRunning) * 4);

    /// <summary>The limits Settings → SicTeams sets, each clamped.</summary>
    public static TeamLimits From(int running, int hourly, int sends = DefaultSends, int wakes = DefaultWakes) =>
        new(ClampRunning(running), ClampHourly(hourly), SendsPerHour: ClampSends(sends), WakesPerHour: ClampWakes(wakes));

    /// <summary>
    /// The times in <paramref name="times"/> within the hour before <paramref name="now"/>: the sliding hour spawns and sends are
    /// counted over. Older ones are dropped from the list.
    /// </summary>
    public static int LastHour(List<DateTimeOffset> times, DateTimeOffset now)
    {
        times.RemoveAll(time => now - time >= TimeSpan.FromHours(1));
        return times.Count;
    }

    /// <summary>
    /// <see cref="LastHour"/> for a send checked again at its Enter, already charged at <paramref name="ownCharge"/>: that charge is
    /// not counted against the send itself.
    /// </summary>
    public static int LastHourBesides(List<DateTimeOffset> times, DateTimeOffset now, DateTimeOffset? ownCharge) =>
        LastHour(times, now) - (ownCharge is { } charged && times.Contains(charged) ? 1 : 0);
}

/// <summary>The pane that calls, as SicTerm knows it.</summary>
/// <param name="PaneId">Its pane id.</param>
/// <param name="Tool">The tool it runs (<see cref="AgentDefinition.ToolId"/>); "shell" for a PowerShell tab.</param>
/// <param name="IsChild">It is itself a sub-agent.</param>
/// <param name="DirectOn">The pane header's Direct switch is on.</param>
public sealed record TeamCaller(string PaneId, string Tool, bool IsChild, bool DirectOn)
{
    /// <summary>
    /// Where the pane runs, as SicTerm knows it. Over a connection it is the host the connection was authenticated as coming from too:
    /// <see cref="TeamServer"/> refuses a caller whose pane is elsewhere.
    /// </summary>
    public HostTarget Host { get; init; } = HostTarget.Local;

    /// <summary>The process at the other end of the connection as Windows names it (<see cref="PipeClient"/>), whatever it says of itself; null where that is not known.</summary>
    public int? Process { get; init; }

    /// <summary>Cancelled when the pane token is retired, including while a pipe is idle.</summary>
    public CancellationToken TokenLifetime { get; init; }
}

/// <summary>What a spawn would do, gathered by the host.</summary>
/// <param name="Profile">The profile asked for; null when there is none of that id.</param>
/// <param name="AgentOn">The profile's agent is on in Settings → Agents.</param>
/// <param name="Folder">The folder asked for, full. On a host other than this PC, its key (<see cref="HostPath.Key"/>).</param>
/// <param name="AllowedFolders">The caller's own folder and its workspace's listed folders, as keys; one on another host than the sub-agent's allows nothing.</param>
/// <param name="RunningChildren">The caller's sub-agents running now.</param>
/// <param name="SpawnsLastHour">Spawn questions and starts without a question in the last hour.</param>
/// <param name="PanesRunning">Panes running now in the caller's workspace.</param>
/// <param name="Tool">The tool the profile's agent starts (<see cref="AgentDefinition.ToolId"/>); null for the agent's id itself.</param>
/// <param name="Budget">The profile's plan read at or above its budget in Settings → SicTeams (<see cref="TeamBudget.Check"/>); null when not.</param>
/// <param name="Host">Where the profile's agent runs; null for this PC's Windows.</param>
/// <param name="HostOn">That host is one the user has turned on. Asked only of a host other than this PC, and off until SicTerm says so.</param>
/// <param name="Runtime">What answers for that host's folders; null for this PC's own, or when the other host cannot be asked, which refuses the start.</param>
/// <param name="Yolo">YOLO mode is on in Settings → SicTeams (<see cref="State.AppPreferences.AllowYoloMode"/>); off until SicTerm says so.</param>
public sealed record SpawnFacts(TeamProfile? Profile, bool AgentOn, string Folder, IReadOnlyList<string> AllowedFolders, int RunningChildren, int SpawnsLastHour, int PanesRunning, string? Tool = null,
    BudgetBreach? Budget = null,
    HostTarget? Host = null, bool HostOn = false, IHostRuntime? Runtime = null, bool Yolo = false);

/// <summary>
/// A sub-agent as the policy needs it, on <paramref name="Host"/> (null for this PC's Windows), which <paramref name="HostOn"/> says the user
/// has turned on; asked, as of a spawn, only of a host other than this PC.
/// </summary>
public sealed record ChildFacts(string PaneId, string? LeadPaneId, ChildState State, ChildControl Control, HostTarget? Host = null, bool HostOn = false)
{
    /// <summary>It is known to be of another conversation of its lead's pane than the one there now (<see cref="TeamWake.IsElsewhere"/>).</summary>
    public bool Elsewhere { get; init; }

    /// <summary>
    /// The facts of a sub-agent a caller named on <paramref name="named"/>; null, no such pane, unless SicTerm's own record of the pane
    /// (<paramref name="runsOn"/>) puts it there. The name alone is no evidence of where a pane runs, so a pane with no record is none.
    /// </summary>
    public static ChildFacts? Of(HostTarget named, HostTarget? runsOn, string paneId, string? leadPaneId, ChildState state, ChildControl control, bool hostOn) =>
        runsOn is not null && runsOn == named ? new(paneId, leadPaneId, state, control, runsOn, hostOn) : null;
}

/// <summary>The policy's answer: allowed or refused with a reason.</summary>
public readonly record struct TeamDecision(string? Reason, string Message)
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
/// A pane on this PC's Windows may direct sub-agents here and on the WSL distributions the user has turned on; one on a distribution or
/// an SSH host stays on its own host, and never reaches Windows or another (<see cref="Reaches"/>).
/// The pane token behind these checks guards against a confused agent, not against a program running as the user, which can
/// read SicTerm's files anyway.
/// </summary>
public static class TeamPolicy
{
    /// <summary>
    /// The log's line for a takeover: the pane, and what caused it, never what was typed. With no <paramref name="source"/> it was Take over
    /// itself, in the pane's header or a menu. <paramref name="kind"/> says what kind of input typing was (<see cref="TerminalInput.LogKind"/>).
    /// </summary>
    public static string TakeoverLine(string paneId, InputSource? source, string? kind = null) => $"teams: the user took over {paneId} " + source switch
    {
        InputSource.Typing => "by typing" + (kind is null ? "" : $" ({kind})"),
        InputSource.Paste => "by a paste",
        InputSource.Drop => "by a drop",
        InputSource.Click => "by a click during a send",
        InputSource.Insert => "by text put in from another pane",
        _ => "with Take over in the header or a menu"
    };

    /// <summary>
    /// Whether input to a sub-agent is the user stepping in (<see cref="ChildTurns.UserInput"/>). A click is only from the moment its lead's send
    /// types until the send's turn has begun or the send is over; at any other time it leaves the lead in control.
    /// </summary>
    public static bool InputCounts(InputSource source, SendStep send, ChildState state) =>
        source != InputSource.Click || send == SendStep.Typed || (send == SendStep.Entered && state == ChildState.Starting);

    /// <summary>How long after a click in a sub-agent a send waits before it types: the click may have opened something there.</summary>
    public static readonly TimeSpan ClickHold = TimeSpan.FromSeconds(10);

    /// <summary>How long a send waits in all while the user goes on clicking, before it is refused: well inside what a <c>wait</c> may hold.</summary>
    public static readonly TimeSpan LongestClickWait = TimeSpan.FromSeconds(30);

    /// <summary>What is left of <see cref="ClickHold"/>, both times in <see cref="Environment.TickCount64"/>'s milliseconds; zero when a send may type.</summary>
    public static TimeSpan ClickHeld(long? clickedAt, long now) =>
        clickedAt is { } at && ClickHold - TimeSpan.FromMilliseconds(now - at) is { Ticks: > 0 } left ? left : TimeSpan.Zero;

    /// <summary>Only a sub-agent still directed by its lead reserves the first click for focus.</summary>
    public static bool ConsumeFocusingClick(string? leadId, ChildControl? control) => leadId is not null && control == ChildControl.Lead;

    /// <summary>The checks every call makes first: the setting, the Direct switch, and that the caller can lead at all.</summary>
    public static TeamDecision Lead(bool allowDirection, TeamCaller caller)
    {
        if (!allowDirection) return TeamDecision.Refuse(TeamRefusal.DirectionDisabled, "Agents directing panes is off in Settings → SicTeams.");
        if (caller.Tool == "shell" || !AgentAdapters.Of(caller.Tool).CanLead) return TeamDecision.Refuse(TeamRefusal.NotALead, "This pane's agent cannot direct other panes.");
        if (caller.IsChild) return TeamDecision.Refuse(TeamRefusal.NotALead, "A sub-agent cannot direct panes of its own.");
        if (!caller.DirectOn) return TeamDecision.Refuse(TeamRefusal.DirectOff, "Direct is off in this pane's header.");
        return TeamDecision.Allow;
    }

    /// <summary>
    /// Whether a pane on <paramref name="caller"/> may direct one on <paramref name="target"/> at all: from this PC's Windows, one here or on
    /// a WSL distribution; from anywhere else, only one on the same host.
    /// </summary>
    public static bool Reaches(HostTarget caller, HostTarget target) => caller.IsLocal ? target.Kind is HostKind.Local or HostKind.Wsl : caller == target;

    /// <summary>
    /// Whether <paramref name="caller"/> may direct a sub-agent on <paramref name="host"/> (null for this PC's Windows) now: within its reach
    /// (<see cref="Reaches"/>), and, for any other host than this PC, turned on. Asked of a start, of its launch and of every call on a sub-agent.
    /// </summary>
    public static TeamDecision OnHost(TeamCaller caller, HostTarget? host, bool hostOn)
    {
        var target = host ?? HostTarget.Local;
        if (!Reaches(caller.Host, target)) return TeamDecision.Refuse(TeamRefusal.HostNotAllowed, "A pane on " + caller.Host + " cannot direct a sub-agent on " + target + ".");
        return target.IsLocal || hostOn ? TeamDecision.Allow : TeamDecision.Refuse(TeamRefusal.HostNotAllowed, target + " is not turned on in SicTerm.");
    }

    /// <summary>
    /// Whether a sub-agent of <paramref name="caller"/> may open in <paramref name="folder"/> on <paramref name="host"/>: the host allowed
    /// (<see cref="OnHost"/>), <paramref name="runtime"/> there to ask of its folders, and the folder within <paramref name="roots"/>
    /// (<see cref="CheckFolder"/>). A spawn asks it, and the launch asks it again just before the process is made.
    /// </summary>
    public static TeamDecision Place(TeamCaller caller, HostTarget? host, bool hostOn, IHostRuntime? runtime, string? folder, IEnumerable<string> roots)
    {
        var allowed = OnHost(caller, host, hostOn);
        if (!allowed.Allowed) return allowed;
        var target = host ?? HostTarget.Local;
        runtime ??= target.IsLocal ? LocalHostRuntime.Instance : null;
        if (runtime is null || runtime.Host != target) return TeamDecision.Refuse(TeamRefusal.Unavailable, "SicTerm cannot reach " + target + ".");
        var place = CheckFolder(folder, roots, runtime);
        return !place.Allowed && place.Message == OutsideFolders && target != caller.Host
            ? TeamDecision.Refuse(TeamRefusal.FolderNotAllowed, "A sub-agent on " + target + " opens only in or under a folder added to SicTerm for " + target + ".") : place;
    }

    /// <summary>Whether <paramref name="caller"/> may start a sub-agent as <paramref name="facts"/> describe, subject to the conversation's consent.</summary>
    public static TeamDecision Spawn(bool allowDirection, TeamLimits limits, TeamCaller caller, SpawnFacts facts)
    {
        var lead = Lead(allowDirection, caller);
        if (!lead.Allowed) return lead;
        if (facts.Profile is not { } profile) return TeamDecision.Refuse(TeamRefusal.UnknownProfile, "There is no profile of that name in Settings → SicTeams.");
        // By its id, whatever its options are, and before its switch: with YOLO off there is no such profile to turn on.
        if (!facts.Yolo && TeamProfiles.IsYolo(profile.Id)) return TeamDecision.Refuse(TeamRefusal.YoloOff, profile.Name + " needs YOLO mode, which is off in Settings → SicTeams.");
        if (TeamLaunch.ChangedYolo(facts.Tool ?? profile.Agent, profile) is { } changed) return TeamDecision.Refuse(TeamRefusal.ToolUnsupported, changed);
        if (!profile.AllowSpawn) return TeamDecision.Refuse(TeamRefusal.ProfileManualOnly, profile.Name + " is Manual only in Settings → SicTeams.");
        if (!facts.AgentOn) return TeamDecision.Refuse(TeamRefusal.AgentOff, profile.Name + "'s agent is off in Settings → Agents.");
        if (!AgentAdapters.Of(facts.Tool ?? profile.Agent).CanBeChild) return TeamDecision.Refuse(TeamRefusal.ToolUnsupported, profile.Name + "'s agent cannot be a sub-agent yet.");
        var place = Place(caller, facts.Host, facts.HostOn, facts.Runtime, facts.Folder, facts.AllowedFolders);
        if (!place.Allowed) return place;
        var room = Room(limits, facts.RunningChildren, facts.SpawnsLastHour, facts.PanesRunning);
        return room.Allowed ? Budget(facts.Budget) : room;
    }

    /// <summary>
    /// Whether the count limits leave room for one more sub-agent, whatever it would be. The hourly limit comes first: at it, closing a sub-agent makes no room, which
    /// the running limit's refusal would have a lead believe.
    /// </summary>
    public static TeamDecision Room(TeamLimits limits, int runningChildren, int spawnsLastHour, int panesRunning)
    {
        if (spawnsLastHour >= limits.SpawnsPerHour)
            return TeamDecision.Refuse(TeamRefusal.HourlyLimit, $"This pane has reached its limit of {limits.SpawnsPerHour} sub-agent requests in the last hour.");
        if (runningChildren >= limits.RunningChildren)
            return TeamDecision.Refuse(TeamRefusal.RunningLimit, $"{limits.RunningChildren} sub-agents are already running from this pane.");
        if (panesRunning >= limits.PanesRunning)
            return TeamDecision.Refuse(TeamRefusal.PaneLimit, $"The limit is {limits.PanesRunning} panes running at once across a workspace's tabs.");
        return TeamDecision.Allow;
    }

    /// <summary>
    /// Whether a send may go now by the count: refused once the directing pane has sent <see cref="TeamLimits.SendsPerHour"/>
    /// messages in the last hour (<paramref name="sendsLastHour"/>), and by the budget guard.
    /// </summary>
    public static TeamDecision SendLimits(TeamLimits limits, int sendsLastHour, BudgetBreach? budget)
    {
        if (sendsLastHour >= limits.SendsPerHour)
            return TeamDecision.Refuse(TeamRefusal.SendLimit, $"This pane has reached its limit of {limits.SendsPerHour} messages to sub-agents in the last hour. Nothing was sent.");
        return Budget(budget);
    }

    /// <summary>Refused while the plan a spawn or send would draw on is read at or above its budget (<see cref="TeamBudget"/>).</summary>
    public static TeamDecision Budget(BudgetBreach? budget) =>
        budget is null ? TeamDecision.Allow : TeamDecision.Refuse(TeamRefusal.BudgetLimit, TeamBudget.Message(budget));

    /// <summary>
    /// Whether <paramref name="caller"/> may end <paramref name="child"/>'s open turn (<c>end_turn</c>): its own, in the lead's
    /// hands, not exited, and not waiting on a prompt only the user answers.
    /// </summary>
    public static TeamDecision EndTurn(bool allowDirection, TeamCaller caller, ChildFacts? child)
    {
        var own = OwnHere(allowDirection, caller, child);
        if (!own.Allowed) return own;
        if (child!.Control == ChildControl.User) return TeamDecision.Refuse(TeamRefusal.TakenOver, "The user has control of this sub-agent until it is handed back.");
        return child.State switch
        {
            ChildState.Exited => TeamDecision.Refuse(TeamRefusal.Exited, "This sub-agent has exited."),
            ChildState.Blocked => TeamDecision.Refuse(TeamRefusal.Blocked, "This sub-agent is waiting on the user, who alone answers it."),
            _ => TeamDecision.Allow
        };
    }

    /// <summary>
    /// Whether <paramref name="caller"/> may follow up with <paramref name="child"/>: its own, in the lead's hands, idle; never one
    /// stopped at its usage limit, which the lead closes or leaves for the user.
    /// </summary>
    public static TeamDecision Send(bool allowDirection, TeamCaller caller, ChildFacts? child)
    {
        var own = OwnHere(allowDirection, caller, child);
        if (!own.Allowed) return own;
        if (child!.Control == ChildControl.User) return TeamDecision.Refuse(TeamRefusal.TakenOver, "The user has control of this sub-agent until it is handed back.");
        return child.State switch
        {
            ChildState.Exited => TeamDecision.Refuse(TeamRefusal.Exited, "This sub-agent has exited."),
            ChildState.Quota => TeamDecision.Refuse(TeamRefusal.QuotaStopped, "This sub-agent stopped at its usage limit; its turn is over. Close it before failing over, or leave it for the user."),
            ChildState.Blocked => TeamDecision.Refuse(TeamRefusal.Blocked, "This sub-agent is waiting on the user, who alone answers it."),
            ChildState.Working or ChildState.Starting => TeamDecision.Refuse(TeamRefusal.Busy, "This sub-agent is still working; wait for its turn to end."),
            _ => TeamDecision.Allow
        };
    }

    /// <summary>
    /// Whether <paramref name="caller"/> may close <paramref name="child"/>: its own, and not taken over by the user. One of another conversation of the pane too, so that none is left
    /// that nobody can close.
    /// </summary>
    public static TeamDecision Close(bool allowDirection, TeamCaller caller, ChildFacts? child)
    {
        var own = Own(allowDirection, caller, child);
        if (!own.Allowed) return own;
        return child!.Control == ChildControl.User ? TeamDecision.Refuse(TeamRefusal.TakenOver, "The user has control of this sub-agent until it is handed back.") : TeamDecision.Allow;
    }

    /// <summary>Whether <paramref name="caller"/> may wait on or read <paramref name="child"/>: its own, whoever drives it now.</summary>
    public static TeamDecision Observe(bool allowDirection, TeamCaller caller, ChildFacts? child) => OwnHere(allowDirection, caller, child);

    /// <summary>
    /// Both the requested path and its final target must be inside the same workspace root. Resolve by handle so
    /// junctions and links anywhere along either path are followed. A folder that cannot be opened is not allowed.
    /// </summary>
    public static bool FolderAllowed(string? folder, IEnumerable<string> roots, IHostRuntime? runtime = null) => CheckFolder(folder, roots, runtime).Allowed;

    /// <summary>A missing folder gets its own refusal only when its nearest existing ancestor resolves inside
    /// the same root. An inaccessible directory or an unresolved link always gets the workspace refusal.
    /// Folders are keys (<see cref="HostPath.Key"/>), looked at on <paramref name="runtime"/>'s host, this PC's Windows when null: one of
    /// any other host is neither allowed nor allows anything.</summary>
    public static TeamDecision CheckFolder(string? folder, IEnumerable<string> roots, IHostRuntime? runtime = null)
    {
        var host = runtime ?? LocalHostRuntime.Instance;
        var (comparison, separator) = host.Host.IsLocal ? (StringComparison.OrdinalIgnoreCase, Path.DirectorySeparatorChar) : (StringComparison.Ordinal, '/');
        bool Inside(string path, string root) =>
            string.Equals(path, root, comparison) || path.StartsWith(root.EndsWith(separator) ? root : root + separator, comparison);
        // A key as its own host writes the path; null for a path on any host but this one.
        string? Normal(string? key) => HostPath.TryParseHostKey(key, out var elsewhere) ? elsewhere.Host == host.Host ? host.FullPath(elsewhere.Path) : null
            : host.Host.IsLocal ? host.FullPath(key) : null;

        var outside = TeamDecision.Refuse(TeamRefusal.FolderNotAllowed, OutsideFolders);
        if (Normal(folder) is not { } wanted) return outside;
        foreach (var root in roots)
        {
            // Reject unrelated paths before touching the filesystem.
            if (Normal(root) is not { } allowed || !Inside(wanted, allowed)) continue;
            if (ExistingDirectory(host, wanted, allowed, separator) is not { } existing || host.Resolve(existing) is not { } target
                || host.Resolve(allowed) is not { } resolved || !Inside(target, resolved)) continue;
            return existing == wanted ? TeamDecision.Allow : TeamDecision.Refuse(TeamRefusal.FolderNotAllowed, "The folder does not exist: " + (host.Host.IsLocal ? folder : HostText.Line(folder, HostText.LogLength)));
        }
        return outside;
    }

    private const string OutsideFolders = "A sub-agent opens only in this pane's folder or a folder listed for its workspace.";

    private static string? ExistingDirectory(IHostRuntime host, string path, string root, char separator)
    {
        while (true)
        {
            switch (host.Look(path))
            {
                case HostFolder.Found: return path;
                case HostFolder.Missing when path.Length > root.Length && Parent(path) is { } parent: path = parent; break;
                default: return null;
            }
        }

        string? Parent(string child) => host.Host.IsLocal ? Path.GetDirectoryName(child) : child.LastIndexOf(separator) switch { < 0 => null, 0 => child.Length > 1 ? "/" : null, var cut => child[..cut] };
    }

    /// <summary>The refusal of what only the conversation that started a sub-agent gets, to another of the same pane.</summary>
    public static TeamDecision Elsewhere { get; } = TeamDecision.Refuse(TeamRefusal.OtherConversation,
        StartedElsewhere + " Here it can only be closed.");

    /// <summary>The same of one that is no longer joined to its lead, and so not the lead's to close (<see cref="TeamRejoin.Refusal"/>).</summary>
    internal const string StartedElsewhere = "This sub-agent was " + TeamWake.OfAnother + ". Nothing was done.";

    private static TeamDecision OwnHere(bool allowDirection, TeamCaller caller, ChildFacts? child)
    {
        var own = Own(allowDirection, caller, child);
        return own.Allowed && child!.Elsewhere ? Elsewhere : own;
    }

    private static TeamDecision Own(bool allowDirection, TeamCaller caller, ChildFacts? child)
    {
        var lead = Lead(allowDirection, caller);
        if (!lead.Allowed) return lead;
        if (child is null) return TeamDecision.Refuse(TeamRefusal.UnknownPane, "There is no such pane.");
        if (child.LeadPaneId != caller.PaneId) return TeamDecision.Refuse(TeamRefusal.NotYourPane, "A pane directs only the sub-agents it started.");
        return OnHost(caller, child.Host, child.HostOn);
    }
}
