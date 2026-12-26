using Sic.Core.Agents;
using Sic.Core.Hosts;

namespace Sic.Core.Sessions;

/// <summary>What the check of a conversation's saved history before an exact resume found.</summary>
/// <remarks>
/// <see cref="Unavailable"/>: the history could not be read this time (a file held, a write under way, a check that did not hold),
/// which says nothing of whether the conversation is there: it is never a reason to start a session in its place.
/// <see cref="RemovedInAgent"/>: the catalog marks the conversation removed in its agent (a complete scan of the agent's history found it
/// gone, <see cref="HistoryScan"/>): it is kept to be read and searched in SicTerm and is never resumed, nor anything started in its place by itself.
/// <see cref="Offline"/>: the conversation is on another host, which SicTerm has no connection to now (<see cref="HostHistory.CheckAsync"/>). It is as it was, and
/// nothing is started in its place.
/// </remarks>
public enum ResumeVerdict { Ready, SourceMissing, SessionMissing, IdentityChanged, Unavailable, RemovedInAgent, Offline }

/// <summary>
/// The check an exact resume makes of the authoritative saved history before anything starts: the catalog's entry for the
/// conversation, its source on disk, and the session's own identity read from that source (the transcript's first record
/// that names its session for Claude Code and Codex, the session's row for OpenCode, the verified session folder for
/// Grok). It keeps no message text and needs no catalog refresh, so a resume
/// of a conversation the catalog already records no longer waits for one; on a real history the
/// refresh took up to 6.7 s, and 14.6 s the first time after launch. Since
/// October 16, 2026 the transcript is read only as far as its first session ID (<see cref="TranscriptReader.ReadSessionId"/>):
/// the whole-file scan it replaced took 90–270 ms per large transcript, paid tab by tab in Resume all. A verdict other
/// than <see cref="ResumeVerdict.Ready"/> is worth one refresh and a second check, since the refresh finds a source that
/// moved or appeared since the catalog was last read; after that, <see cref="Describe"/> is the error.
/// </summary>
public static class ResumeSource
{
    /// <summary>
    /// Checks <paramref name="entry"/>, the catalog's record of <paramref name="sessionId"/> (null when it has none), against
    /// the source it names. A transcript that cannot be read, or that has no usable session ID, throws as it does on import.
    /// An Antigravity conversation is
    /// checked by its transcript, which agy keeps under the conversation's ID (<see cref="AgyHistoryReader.Exists"/>).
    /// </summary>
    public static ResumeVerdict Check(AgentDefinition agent, Conversation? entry, string sessionId)
    {
        // Marked removed in its agent by a complete scan: no resume is tried. A refresh that finds it back clears the mark first.
        if (entry is { RemovedInAgent: true }) return ResumeVerdict.RemovedInAgent;
        // A history on another host, or under a home that is no full path here (WindowsFolders.IsHome), the agent's or the one the catalog
        // recorded, is not read, which says nothing of whether the conversation is there.
        if (agent.Host is not null || !WindowsFolders.IsHome(agent.HistoryDirectory) || entry is not null && !WindowsFolders.IsHome(entry.HistoryDirectory)) return ResumeVerdict.Unavailable;
        // An agy conversation is its brain folder's transcript, named by the ID; a new one is linked before the catalog holds it.
        if (agent.ToolId == "agy") return AgyHistoryReader.Exists(agent, sessionId) ? ResumeVerdict.Ready : ResumeVerdict.SessionMissing;
        // A Grok session is its folder under the id SicTerm gave it, read and verified from a private copy of its database
        // (GrokHistoryReader), entry or none: one with no turn yet is nothing to resume, and one that cannot be read this time is
        // Unavailable, which starts nothing in its place. One the catalog holds is never taken for missing (GrokHistoryReader.Check).
        if (agent.ToolId == "grok") return GrokHistoryReader.Check(agent, sessionId, known: entry is not null);
        if (entry is null || !File.Exists(entry.SourcePath)) return ResumeVerdict.SourceMissing;
        if (agent.ToolId == "opencode") return OpenCodeHistoryReader.Exists(agent, sessionId) ? ResumeVerdict.Ready : ResumeVerdict.SessionMissing;
        return TranscriptReader.ReadSessionId(agent, entry.SourcePath) == sessionId ? ResumeVerdict.Ready : ResumeVerdict.IdentityChanged;
    }

    /// <summary>What is said of a conversation removed in its agent, as an error and on its placeholder.</summary>
    public const string RemovedInAgentText = "The conversation was removed in its agent. SicTerm keeps its text to read and search; it cannot be resumed.";

    /// <summary>What a placeholder pane says once its conversation, removed in its agent, was removed from SicTerm too: there is nothing left to resume or read.</summary>
    public const string RemovedFromSicTermText = "The conversation was removed in its agent and from SicTerm. No new conversation was started.";

    /// <summary>The error for a verdict that still stands after a refresh. No replacement conversation is started for any of them.</summary>
    public static string Describe(ResumeVerdict verdict) => verdict switch
    {
        ResumeVerdict.SourceMissing => "The saved conversation was not found. No new conversation was started.",
        ResumeVerdict.SessionMissing => "The session no longer exists in the agent's history.",
        ResumeVerdict.IdentityChanged => "The saved conversation's file now holds a different session.",
        ResumeVerdict.Unavailable => "The saved conversation could not be read just now. Nothing was started; the pane keeps its session.",
        ResumeVerdict.RemovedInAgent => RemovedInAgentText,
        ResumeVerdict.Offline => "The saved conversation's host is not connected. Nothing was started; the pane keeps its session.",
        _ => throw new ArgumentOutOfRangeException(nameof(verdict), verdict, "A ready source has nothing to describe.")
    };
}
