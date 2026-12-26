using Sic.Core.Appearance;
using Sic.Core.Teams;

namespace Sic.Core.Agents;

/// <summary>How a session's process stands.</summary>
public enum SessionProcess { NotRunning, Starting, Running, Exited, Failed }

/// <summary>What a sub-agent's team record holds it at, over what its agent says itself: a prompt that waits for the user, or its usage limit;
/// and a lead at results of its sub-agents it does not take up (<see cref="HeldNotice"/>).</summary>
public enum TeamHold { None, Waiting, LimitReached, Results }

/// <summary>
/// A session's state as every surface shows it: its pane's header, its tab, its rows in the side panel, the badges and marks that
/// stand for several sessions, the status bar, the hover card and the names a screen reader speaks. Its process, its agent and its
/// team are read together here and nowhere else, so no two of them can disagree.
/// </summary>
/// <param name="State">What it counts as among others (<see cref="StatusMarks.Rank"/>).</param>
/// <param name="Process">How its process stands; for several sessions, <see cref="Together"/>.</param>
/// <param name="Words">The state in words: "Needs you (permission)", "Limit reached", "Working…", "Ready".</param>
public sealed record SessionState(PaneState State, SessionProcess Process, string Words)
{
    public bool Running => Process == SessionProcess.Running;

    /// <summary>The state of a lead that does not take up results of its sub-agents.</summary>
    public const string ResultsWaiting = "Results waiting";

    /// <param name="agent">What its agent is doing, as last read (<see cref="PresenceTracker"/>).</param>
    /// <param name="blockedKind">What the agent said it waits for; null when it did not say.</param>
    /// <param name="team">What its team record holds it at; it counts only while the process runs.</param>
    public static SessionState Of(SessionProcess process, PaneState agent, string? blockedKind = null, TeamHold team = TeamHold.None)
    {
        var running = process == SessionProcess.Running;
        // What the lead itself waits for, or its failure, says more than what waits for it.
        var held = running && !(team == TeamHold.Results && agent is PaneState.Blocked or PaneState.Error) ? team : TeamHold.None;
        var state = held == TeamHold.None ? StatusMarks.With(agent, process == SessionProcess.Failed) : PaneState.Blocked;
        var words = held == TeamHold.LimitReached ? QuotaSignals.HeaderBadge : held == TeamHold.Results ? ResultsWaiting : state switch
        {
            PaneState.Blocked when running => blockedKind is { Length: > 0 } kind ? "Needs you (" + (kind == "auth" ? "sign-in" : kind) + ")" : "Needs you",
            // "Your turn" rather than "Finished" where the agent did not say how its turn ended: Claude Code's title reads the same at
            // a permission prompt as after a finished turn.
            PaneState.Attention when running => "Your turn",
            PaneState.Done when running => "Done",
            // The agent's own word for its failure, and another for a process that could not start or broke off.
            PaneState.Error => agent == PaneState.Error ? "Failed" : "Error",
            PaneState.Working => "Working…",
            _ => process switch
            {
                SessionProcess.Running => SidebarRows.Ready,
                SessionProcess.Starting => "Starting",
                SessionProcess.Exited => "Exited",
                SessionProcess.Failed => "Error",
                _ => SidebarRows.NotRunning
            }
        };
        return new SessionState(state, process, words);
    }

    /// <summary>
    /// The state that stands for several sessions, as a tab, a workspace or a folder shows it: the most urgent one's, in its words.
    /// While none stands out, whether any of them starts, runs or has exited.
    /// </summary>
    public static SessionState Together(IReadOnlyCollection<SessionState> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var process = new[] { SessionProcess.Starting, SessionProcess.Running, SessionProcess.Exited, SessionProcess.Failed }.FirstOrDefault(each => sessions.Any(session => session.Process == each));
        var most = sessions.MaxBy(session => StatusMarks.Rank(session.State));
        return most is null || StatusMarks.Rank(most.State) == 0 ? Of(process, PaneState.Idle) : most with { Process = process };
    }

    /// <summary>The session's mark (<see cref="StatusMarks"/>): none while it runs and is ready.</summary>
    public StatusMark Mark => StatusMarks.Of(State, Running, Process == SessionProcess.Starting, failed: false);
}
