using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>What a sub-agent holds for its lead: a turn of the lead's still in flight, or a reply no <c>wait</c> has returned yet.</summary>
public enum ChildPending { None, Working, Blocked, Ready }

/// <summary>How many of a lead's sub-agents hold something for it, by kind.</summary>
public readonly record struct ResumeWatchCount(int Working, int Blocked, int Ready)
{
    public bool Any => Working + Blocked + Ready > 0;

    public static ResumeWatchCount Of(IEnumerable<ChildPending> pending)
    {
        int working = 0, blocked = 0, ready = 0;
        foreach (var item in pending)
            switch (item)
            {
                case ChildPending.Working: working++; break;
                case ChildPending.Blocked: blocked++; break;
                case ChildPending.Ready: ready++; break;
            }
        return new(working, blocked, ready);
    }

    /// <summary>The counts as the bar shows them, e.g. "1 working · 1 ready"; empty when there are none.</summary>
    public string Summary => string.Join(" · ", new[] { (Working, "working"), (Blocked, "blocked"), (Ready, "ready") }
        .Where(part => part.Item1 > 0).Select(part => part.Item1 + " " + part.Item2));
}

/// <summary>
/// Team Comms' Resume watch bar: shown while a lead sits idle with no <c>wait</c> in flight and its sub-agents still hold work for
/// it (a side chat with the user ended its watch), so one click types <see cref="Line"/> into the lead's pane. Never typed unasked.
/// </summary>
public static class ResumeWatch
{
    /// <summary>What Resume watch types into the lead's pane, before its Enter.</summary>
    public const string Line = "Check on active sub-agents with ls and resume waiting for their replies.";

    public const string Tooltip = "The lead is not waiting on its sub-agents. Resume watch types a line into the lead's pane asking it to check them with ls and wait for their replies.";

    /// <summary>
    /// Whether the bar shows: the lead runs and is neither working nor waiting on a prompt of its own (which a typed line would
    /// answer), no <c>wait</c> of its is in flight, and a sub-agent holds a turn or a reply for it.
    /// </summary>
    public static bool Shows(bool leadRunning, PaneState leadState, int waitsInFlight, ResumeWatchCount count) =>
        leadRunning && leadState is not (PaneState.Working or PaneState.Blocked) && waitsInFlight == 0 && count.Any;
}
