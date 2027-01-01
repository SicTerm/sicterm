using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>A sub-agent with a process, as its lead's slots count it (<see cref="SlotCounts.Of"/>).</summary>
/// <param name="Uncollected">It holds a result no <c>wait</c> has given yet (<see cref="ChildTurns.Uncollected"/>).</param>
/// <param name="Elsewhere">It is of another conversation of its lead's pane, which alone may collect its results.</param>
public readonly record struct SlotChild(ChildState? State, ChildControl? Control, bool Uncollected = false, bool Elsewhere = false);

/// <summary>
/// A lead's sub-agent slots as they are now, in ls's <c>slots</c>. One the user has taken over, or that stopped at its usage
/// limit, holds a slot and is in <paramref name="Active"/> alone.
/// </summary>
/// <param name="Active">What the running limit counts (<see cref="TeamPolicy.Room"/>): every sub-agent started and not exited, an idle one left open among them, since its process still runs.</param>
/// <param name="Working">Those at work for the lead (<see cref="ParallelWork.AtWork"/>), or being started; not one the user has taken over.</param>
/// <param name="IdleOpen">Those that finished, whose results are collected, and were left open, which the lead may close; not one the user has taken over.</param>
/// <param name="Max">The running limit in Settings → SicTeams.</param>
/// <param name="Free">How many more the count limits leave room for: the running limit, the hourly one and the workspace's panes. The budgets may still refuse one.</param>
public readonly record struct SlotCounts(int Active, int Working, int IdleOpen, int Max, int Free)
{
    /// <summary>Those that finished with a result the lead is still to collect with <c>wait</c>: never among <see cref="IdleOpen"/>, since closing one now would lose sight of its reply.</summary>
    public int DoneUncollected { get; init; }

    /// <summary>What leaves fewer free than the running limit would, a <see cref="TeamRefusal"/> reason: <see cref="TeamRefusal.HourlyLimit"/> or <see cref="TeamRefusal.PaneLimit"/>; null when nothing does.</summary>
    public string? FreeLimitedBy { get; init; }

    /// <summary>The counts of a lead with <paramref name="starting"/> sub-agents on their way to a pane or a process, and <paramref name="open"/> ones running or exited.</summary>
    /// <param name="spawnsLastHour">As <see cref="TeamPolicy.Room"/> takes it.</param>
    /// <param name="panesRunning">As <see cref="TeamPolicy.Room"/> takes it: the lead's own pane among them.</param>
    public static SlotCounts Of(int starting, IEnumerable<SlotChild> open, TeamLimits limits, int spawnsLastHour, int panesRunning)
    {
        var (active, working, idle, uncollected) = (starting, starting, 0, 0);
        foreach (var child in open)
        {
            if (child.State == ChildState.Exited) continue;
            active++;
            if (child.Control == ChildControl.User) continue;
            if (ParallelWork.AtWork(child.State)) working++;
            else if (child.State != ChildState.Idle) continue;
            else if (!child.Uncollected) idle++;
            else if (!child.Elsewhere) uncollected++;
        }
        var (running, hourly, panes) = (limits.RunningChildren - active, limits.SpawnsPerHour - spawnsLastHour, limits.PanesRunning - panesRunning);
        var free = Math.Max(0, Math.Min(running, Math.Min(hourly, panes)));
        return new(active, working, idle, limits.RunningChildren, free)
        {
            DoneUncollected = uncollected,
            FreeLimitedBy = free >= Math.Max(0, running) ? null : hourly <= panes ? TeamRefusal.HourlyLimit : TeamRefusal.PaneLimit
        };
    }

    public JsonObject Json()
    {
        var json = new JsonObject { ["active"] = Active, ["working"] = Working, ["idle_open"] = IdleOpen, ["done_uncollected"] = DoneUncollected, ["max"] = Max, ["free"] = Free };
        if (FreeLimitedBy is { } by) json["free_limited_by"] = by;
        return json;
    }
}

/// <summary>
/// The one line that reminds a lead, as it is about to wait, that other work the user has approved may run beside its sub-agents:
/// the rules (<see cref="TeamSkill.LeadPosture"/>) are read once and forgotten. A fact, never an order, so custom orchestrator
/// instructions keep the last word. In ls's <c>parallel</c>, at the start of spawn's and send's <c>next</c>, and once for each
/// turn in wait's still_working answer, whose instance here is the sub-agent's. Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class ParallelWork
{
    /// <summary>
    /// The line for a lead with <paramref name="running"/> sub-agents at work; null when it may not direct now, when none is at
    /// work, or when the count limits leave no <paramref name="room"/> for another (<see cref="TeamPolicy.Room"/>). With tasks
    /// <paramref name="ready"/> on the lead's list (<see cref="LeadTaskList"/>) it names those instead, by their ids, also while nothing runs.
    /// </summary>
    public static string? Note(bool directing, int running, TeamDecision room, IReadOnlyList<LeadTask>? ready = null) => !directing || !room.Allowed ? null
        : ready is { Count: > 0 } ? "A sub-agent slot is free and the task list has ready: " + LeadTaskList.Named(ready) + "." +
          " What the user has approved of it can start now if it is independent and safe beside what is running, within the usage limits and budgets."
        : running < 1 ? null
        : (running == 1 ? "1 sub-agent is running." : running + " sub-agents are running.") +
          " Other work the user has already approved can start now if it is independent and safe beside " + (running == 1 ? "it" : "them") + ", within the usage limits and budgets.";

    /// <summary>Whether a sub-agent in <paramref name="state"/> is at work: on a turn, or on its way to one.</summary>
    public static bool AtWork(ChildState? state) => state is ChildState.Starting or ChildState.Working or ChildState.Blocked;

    /// <summary><paramref name="next"/> with the line before it; alone without one.</summary>
    public static string Before(string? note, string next) => note is null ? next : note + " " + next;

    private string? _told;

    /// <summary><paramref name="note"/> the first time there is one for <paramref name="turn"/>; null after that, so a lead that polls is not told each time.</summary>
    public string? ForWait(string turn, string? note)
    {
        if (note is null || _told == turn) return null;
        _told = turn;
        return note;
    }
}
