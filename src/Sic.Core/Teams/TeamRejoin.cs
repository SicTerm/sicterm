using Sic.Core.Hosts;
using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>What a transcript says of one of the lead's requests (<see cref="TranscriptTail.Rejoin"/>).</summary>
/// <param name="Number">The request's (<see cref="SavedTurn.Number"/>).</param>
/// <param name="Reply">Its own reply; null when that is not certain to be there.</param>
/// <param name="End">Where the reply ends.</param>
/// <param name="Ended">Of a turn that was open: the agent's own record says it ended, with a reply or without.</param>
public sealed record FoundTurn(int Number, string? Reply = null, string? Model = null, SavedPosition? End = null, bool Ended = false);

/// <summary>One read of a sub-agent's transcript for the requests its record holds (<see cref="TranscriptTail.Rejoin"/>).</summary>
/// <param name="Asked">Whether the lead's last request is in it. Without that nothing else is said; where that cannot be told, there is no read.</param>
/// <param name="ByHand">Whether anything but the lead's requests was asked of the sub-agent after that one.</param>
/// <param name="Stands">Where the transcript stood.</param>
/// <param name="Turns">Those that were open or answered.</param>
public sealed record RejoinRead(bool Asked, bool ByHand, ChildStand Stands, IReadOnlyList<FoundTurn> Turns)
{
    // What an agent said is nobody's to log.
    public override string ToString() => nameof(RejoinRead);
}

/// <summary>A pane as it is now, for whether it is still in the conversation a record names.</summary>
/// <param name="Conversation">The one SicTerm resumed it with, with its host and history folder; without an id when it began a new one or its link is a guess.</param>
/// <param name="Running">Whether its agent runs.</param>
/// <param name="Tells">Whether its agent leaves word of the conversation it is in (<see cref="LeadSession"/>, <see cref="OpenCodeLink.Tells"/>). OpenCode without SicTerm's plugin does not, nor does Claude Code without its status line.</param>
/// <param name="Session">The conversation it is in by that word; null while there is none.</param>
/// <param name="Typed">Whether the user typed anything there since SicTerm started it, a draft that was not sent included; of one that <paramref name="Tells"/>, whether they sent it a line (<see cref="LeadSession.Submits"/>).</param>
public sealed record RejoinPane(string PaneId, SavedConversation Conversation, bool Running, bool Tells, string? Session = null, bool Typed = false)
{
    /// <summary>Whether it was started with SicTerm's tools: one without them directs nothing.</summary>
    public bool Leads { get; init; } = true;

    /// <summary>The conversation it is in; null while that is not known.</summary>
    internal SavedConversation? Now => !Tells ? Conversation : Session is { } session ? Conversation with { SessionId = session } : null;
}

/// <summary>
/// What of a sub-agent's saved pane its join rests on: when any of it changes while something is waited for, what was found is looked for anew. Named one by
/// one, so that what a pane only looks like (its name, its notes, how it is shown) never has a sub-agent looked at again.
/// </summary>
public sealed record RejoinEvidence(string PaneId, string AgentId, string WorkingDirectory, string HistoryDirectory, string? SessionId, bool Unsaved, HostTarget? Host, SavedTeam? Team)
{
    public static RejoinEvidence Of(SavedPane pane)
    {
        ArgumentNullException.ThrowIfNull(pane);
        return new(pane.Id, pane.AgentId, pane.WorkingDirectory, pane.HistoryDirectory, pane.SessionId, pane.Unsaved, pane.Host, pane.Team);
    }
}

public enum RejoinVerdict { Join, Wait, Not }

/// <summary>Whether a sub-agent is joined to its lead again.</summary>
/// <param name="Reason">Why it is not, or not yet, as the rest of a sentence about the sub-agent.</param>
/// <param name="ByHand">With <see cref="RejoinVerdict.Join"/>: the user worked with it meanwhile, so it is theirs until they hand it back.</param>
public sealed record RejoinDecision(RejoinVerdict Verdict, string? Reason = null, bool ByHand = false);

/// <summary>
/// Whether a sub-agent that was resumed is its lead's again: only when both are in the conversations its record names, each on its host and in its
/// history folder, and the sub-agent's transcript holds the lead's last request. A pane's id alone proves nothing. It goes by what it is given and
/// nothing else, so it is asked again, with what is so by then, after everything that had to be waited for.
/// </summary>
public static class TeamRejoin
{
    /// <param name="team">The sub-agent's record.</param>
    /// <param name="child">Its pane.</param>
    /// <param name="others">Every other pane that is open, running or not.</param>
    /// <param name="read">What its transcript says; null while it was not read, or could not be.</param>
    /// <param name="unread">Why it could not be, when that is known.</param>
    public static RejoinDecision Decide(SavedTeam team, RejoinPane child, IReadOnlyList<RejoinPane> others, RejoinRead? read, string? unread = null) =>
        Conversations(team, child, others) is { Verdict: not RejoinVerdict.Join } not ? not
        : read is null ? Wait(unread ?? "its transcript could not be read")
        : !read.Asked ? Not("its lead's last request is not in its conversation")
        : new(RejoinVerdict.Join, ByHand: read.ByHand || child.Typed);

    /// <summary>The part of <see cref="Decide"/> that needs no transcript: while it says anything but <see cref="RejoinVerdict.Join"/>, none has to be read.</summary>
    public static RejoinDecision Conversations(SavedTeam team, RejoinPane child, IReadOnlyList<RejoinPane> others)
    {
        if (team.Problem is not null) return Not("its team record cannot be read");
        if (team.PaneId != child.PaneId) return Not("its team record is another pane's");
        if (team.Turns is not { Count: > 0 }) return Not("it was never given a request");
        if (team.Lead.SessionId is null) return Not("which conversation its lead was in was not known");
        if (others.Any(pane => pane.PaneId == child.PaneId)) return Not("another pane has the same id");
        if (others.Count(pane => pane.PaneId == team.LeadPaneId) > 1) return Not("more than one pane may be its lead");
        if (others.FirstOrDefault(pane => pane.PaneId == team.LeadPaneId) is not { } lead) return Not("its lead was closed");
        if (team.Child.SessionId is null) return Wait("its conversation is not known");
        if (!child.Running) return Wait("it has not been resumed");
        if (child.Now is not { } its) return Wait("which conversation it is in is not known yet");
        if (its.SessionId is null) return Wait("which conversation it is in is not known yet");
        if (!its.Is(team.Child)) return Not("it is in another conversation");
        if (!child.Conversation.Is(team.Child)) return Wait("which conversation it is in is not known yet");
        if (AlsoHas(team.Child, child.PaneId, others)) return Not(TwoOfIt);
        if (!lead.Running) return Wait("its lead has not been resumed");
        // After a line was entered there (an answer to a question of the agent's at its start as well), Codex leaves word only with its next turn.
        if (lead.Now is not { } leads) return Wait(lead.Typed ? "which conversation its lead is in is known only after the lead's next turn" : "which conversation its lead is in is not known yet");
        if (!leads.Is(team.Lead)) return Not(LeadElsewhere);
        // Its link names another, and the agent's last word is of before that; or it names none, and one word alone is no proof.
        if (!lead.Conversation.Is(team.Lead)) return Wait("which conversation its lead is in is not known yet");
        if (!lead.Leads) return Wait("its lead was started without SicTerm's tools");
        // What was typed may have moved it to another, and nothing would say so.
        if (MayHaveMoved(lead)) return Not(LeadUsed);
        if (AlsoLeads(team.Lead, lead.PaneId, others)) return Not(TwoLeads);
        return new(RejoinVerdict.Join);
    }

    /// <summary>Why there is no join while <see cref="AlsoLeads"/>.</summary>
    public const string TwoLeads = "its lead's conversation is open in another pane too";

    /// <summary>
    /// Whether a pane besides the lead's has the lead's conversation, so that there are two that may be the lead. One that may be in it counts as well, running
    /// or not: it has it to resume, and has not said that it left.
    /// </summary>
    public static bool AlsoLeads(SavedConversation lead, string leadPaneId, IEnumerable<RejoinPane> others) => others.Any(pane => pane.PaneId != leadPaneId && (pane.Now ?? pane.Conversation).Is(lead));

    /// <summary>Why there is no join, or no longer, while the lead is in another conversation than the one that started the sub-agent.</summary>
    public const string LeadElsewhere = "its lead is in another conversation";

    /// <summary>Whether a pane has gone on to another conversation than <paramref name="was"/>, the one it was joined in: the two are then no team any more. False while that is not known.</summary>
    public static bool Moved(SavedConversation was, RejoinPane pane) => pane.Now is { } now && !now.Is(was);

    /// <summary>
    /// Whether a lead leaves word of the conversation it is in: Claude Code by SicTerm's status line, or by its hooks once one has named it, as with a status line of the user's own;
    /// OpenCode by SicTerm's plugin alone.
    /// </summary>
    /// <param name="statusLine">It was launched with SicTerm's status line.</param>
    public static bool LeadTells(string tool, bool statusLine, IWakeCarrier? carrier) =>
        tool is "codex" or "agy" || tool == "claude" && statusLine || HookedIn(statusLine, carrier) is not null || carrier is OpenCodeLink { Tells: true };

    /// <summary>The conversation a Claude Code lead without SicTerm's status line is in, by the newest of its hooks; null for any other lead, and before the first. Each start, resume and /clear runs one.</summary>
    public static string? HookedIn(bool statusLine, IWakeCarrier? carrier) => !statusLine && carrier is LeadWaiters hooks ? hooks.Conversation : null;

    /// <summary>Why there is no join, or no longer, while <see cref="MayHaveMoved"/>.</summary>
    public const string LeadUsed = "its lead was used since it was resumed, and does not say which conversation it is in";

    /// <summary>Whether a lead may be in another conversation by what was typed there, and nothing would say so.</summary>
    public static bool MayHaveMoved(RejoinPane lead) => lead is { Tells: false, Typed: true };

    /// <summary>Why there is no join while <see cref="AlsoHas"/>.</summary>
    public const string TwoOfIt = "its conversation is open in another pane too";

    /// <summary>Whether an agent in a pane besides the sub-agent's goes on with the sub-agent's conversation. One that does not run is not started with it.</summary>
    public static bool AlsoHas(SavedConversation child, string childPaneId, IEnumerable<RejoinPane> others) => others.Any(pane => pane.PaneId != childPaneId && pane.Running && (pane.Now ?? pane.Conversation).Is(child));

    /// <summary>Why the join of two panes does not hold any more, by the same evidence as it was made; null while it does.</summary>
    /// <param name="lead">The conversation the lead was joined in, <paramref name="child"/> the sub-agent's.</param>
    /// <param name="leadPane">The lead's pane; null once it is no lead's any more, whose end is seen to elsewhere. So is <paramref name="childPane"/>'s.</param>
    /// <param name="panes">Every open pane.</param>
    public static string? Ended(SavedConversation lead, SavedConversation child, RejoinPane? leadPane, RejoinPane? childPane, IReadOnlyList<RejoinPane> panes) =>
        leadPane is not null && Moved(lead, leadPane) ? LeadElsewhere
        : childPane is not null && Moved(child, childPane) ? "it is in another conversation"
        : leadPane is not null && MayHaveMoved(leadPane) ? LeadUsed
        : leadPane is not null && AlsoLeads(lead, leadPane.PaneId, panes) ? TwoLeads
        : childPane is not null && AlsoHas(child, childPane.PaneId, panes) ? TwoOfIt : null;

    // ---- in words ----

    /// <summary>What a sub-agent's header says of it while it is not joined, whatever the reason.</summary>
    public const string NotJoined = "Not joined to its lead";

    /// <summary>The same with the reason.</summary>
    /// <param name="reason"><see cref="RejoinDecision.Reason"/>.</param>
    public static string Tip(string reason) => NotJoined + ": " + reason + ". It keeps the limits it was started with.";

    /// <summary>The reason as the lead reads it in ls. In another conversation it is told what it is of any sub-agent started before (<see cref="TeamWake.StartedElsewhere"/>).</summary>
    public static string InList(string reason) => reason == LeadElsewhere ? TeamWake.OfAnother : reason;

    /// <summary>The refusal of its lead's call on it meanwhile; to a lead in another conversation the one that <see cref="TeamPolicy.Elsewhere"/> is.</summary>
    public static TeamRefusal Refusal(string role, string reason) => reason == LeadElsewhere ? new(TeamRefusal.OtherConversation, TeamPolicy.StartedElsewhere) : new(TeamRefusal.NotJoined, Who(role) + " is not joined to its lead: " + reason + ".");

    /// <summary>The one line of Team Comms once it is joined: what the lead finds of its requests, and that it directs nothing until the user has it do so.</summary>
    public static string JoinedWords(string role, ChildTurns turns, bool directOn)
    {
        var words = Who(role) + " was joined to its lead again" + (turns.Control == ChildControl.User ? ", under the user's control." : ".");
        if (turns.Control == ChildControl.Lead)
            foreach (var (turn, _) in turns.PendingTurns.Where(pending => pending.Turn.Restored))
                words += turn switch
                {
                    { Status: TurnStatus.Done } => " Its reply to " + turn.Id + " is ready.",
                    { Status: TurnStatus.Interrupted, EndedBy: WaitAnswer.SicTermRestarted } => " " + turn.Id + " was interrupted when SicTerm closed.",
                    { Status: TurnStatus.Interrupted, EndedBy: WaitAnswer.SessionEnded } => " " + turn.Id + " was interrupted when its process ended.",
                    { Status: TurnStatus.Interrupted, EndedBy: WaitAnswer.ReplyUnavailable } => " Its reply to " + turn.Id + " was not found again.",
                    { Status: TurnStatus.Quota } => " " + turn.Id + " stopped at its usage limit.",
                    _ => " " + turn.Id + " ended without a reply."
                };
        return words + (directOn ? "" : " Direct is off.");
    }

    /// <summary>The line when it is not joined, once both run, or is joined no longer.</summary>
    /// <param name="was">Whether it was joined until now.</param>
    public static string NotJoinedWords(string role, string reason, bool was) => Who(role) + (was ? " is no longer joined to its lead: " : " was not joined: ") + reason + ".";

    private static string Who(string role) => string.IsNullOrWhiteSpace(role) ? "The sub-agent" : role;

    private static RejoinDecision Wait(string reason) => new(RejoinVerdict.Wait, reason);

    private static RejoinDecision Not(string reason) => new(RejoinVerdict.Not, reason);
}
