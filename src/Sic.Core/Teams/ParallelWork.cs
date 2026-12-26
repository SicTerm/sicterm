namespace Sic.Core.Teams;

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
