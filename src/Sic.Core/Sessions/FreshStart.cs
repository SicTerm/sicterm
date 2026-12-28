using Sic.Core.Agents;
using Sic.Core.State;

namespace Sic.Core.Sessions;

/// <summary>
/// A session started in a pane's folder in place of a resume. Two cases call for one:
/// <list type="bullet">
/// <item>A session SIC started whose conversation the agent never saved (<see cref="SavedPane.Unsaved"/>), as when a new
/// Claude Code session is closed before its first message: Claude Code writes its transcript only then, and the exact resume
/// of the ID SIC gave it found nothing ("The authoritative saved history was not found"). Such a pane starts again under the
/// same identity, since nothing was lost: Claude Code takes the same <c>--session-id</c> and OpenCode's <c>--session</c>
/// creates the session when it does not exist. Codex links on its first message as before.</item>
/// <item>A saved conversation whose history is gone, or a pane linked to none, when the user chooses Start new session here.
/// That never happens on its own: a blank session in a real conversation's place would pass for the conversation. It gets a
/// new identity, so the old conversation is not taken over should its history turn up again.</item>
/// </list>
/// </summary>
public static class FreshStart
{
    /// <summary>
    /// The identity a new session of <paramref name="agentId"/> is started under: the ID SIC assigns (Claude Code, OpenCode);
    /// none for Codex and Antigravity, linked on the first message, or for a shell.
    /// </summary>
    public static string? NewIdentity(string agentId, DateTimeOffset now) => agentId switch
    {
        "claude" => Guid.NewGuid().ToString(),
        "opencode" => OpenCodeSessionIds.New(now),
        // Grok takes the id with --session-id, which only creates: an id that already has a session is refused.
        "grok" => CanonicalGuid.New(),
        _ => null
    };

    /// <summary>
    /// Whether a resume of <paramref name="pane"/> starts its session again instead: it is unsaved and its history has no
    /// conversation under its identity, or it has no identity to look for. A transcript that names another session is still an error.
    /// Never for a pane whose conversation was removed from SicTerm (<see cref="SavedPane.RemovedFromSicTerm"/>): a session started under
    /// its id would take the removed conversation's place. Nor for a sub-agent whose conversation its agent named itself: it holds the sub-agent's first
    /// request, so a new session is not the same one.
    /// </summary>
    public static bool Replaces(SavedPane pane, ResumeVerdict? verdict) =>
        BeginsAgain(pane) && verdict is null or ResumeVerdict.SourceMissing or ResumeVerdict.SessionMissing;

    /// <summary>The same of the pane alone: a resume that finds no history begins its session again, and its placeholder says so.</summary>
    public static bool BeginsAgain(SavedPane pane) => pane.Unsaved && !pane.RemovedFromSicTerm && pane.AgentId != "shell"
        && (pane.SessionId is null || pane.Team is not { } team || !Teams.ChildLink.NamesItself(team.Child.Tool));

    /// <summary>
    /// The last question before a session starts again under a pane's identity, asked on the worker that makes the process with the
    /// pane's descriptor as it stands then (<paramref name="live"/>): one whose conversation was removed from SicTerm meanwhile is
    /// refused, so a removal that lands while the start waits never has a new session take the removed conversation's place.
    /// </summary>
    /// <param name="deleted">
    /// Whether the catalog records a conversation key as removed from SicTerm and not imported since
    /// (<see cref="ConversationCatalog.DeletedKeys"/>): asked too, so a descriptor that missed the record (a stale copy, a save the
    /// close cut short) is refused all the same. Null to go by the descriptor alone.
    /// </param>
    public static string? Refusal(SavedPane live, Func<string, bool>? deleted = null) =>
        live.AgentId == "shell" ? null
        : live.RemovedFromSicTerm || live.SessionId is { } id && deleted?.Invoke(Appearance.TabLabels.Key(live.AgentId, id)) == true ? ResumeSource.RemovedFromSicTermText
        : null;

    /// <summary>
    /// Whether the placeholder offers Start new session here: an agent pane that cannot resume, because its history was not
    /// found (<paramref name="historyMissing"/>) or it is linked to no conversation. A pane that begins again on Resume needs no offer (<see cref="BeginsAgain"/>); any other has one, marked unsaved or not.
    /// History that could not be read (<paramref name="historyUnreadable"/>, <see cref="ResumeVerdict.Unavailable"/>) is offered
    /// it too, saved or not: nothing starts in its place by itself, and a session that stays unreadable (a format a later version of
    /// its agent writes) would otherwise leave the pane with no way on. The unread conversation is left as it is. So is a sub-agent's pane
    /// whose resume was refused because its limits could not be given again (<paramref name="limitsRefused"/>, <see cref="Teams.TeamResume"/>), and a YOLO session's while YOLO mode is off.
    /// </summary>
    public static bool Offered(SavedPane pane, bool historyMissing, bool historyUnreadable = false, bool limitsRefused = false) =>
        pane.AgentId != "shell" && (historyUnreadable || limitsRefused || !BeginsAgain(pane) && (historyMissing || pane.SessionId is null));

    /// <summary>
    /// The pane as a new session in its folder, under a new identity, named as a new session is (<paramref name="title"/>). The
    /// identity is the kind <paramref name="tool"/> takes (<see cref="AgentDefinition.ToolId"/>), the pane's agent id when none is given.
    /// It is the user's own session: a sub-agent's team record stays with the conversation it was for.
    /// Its tasks go too, and their numbering goes on (<see cref="Teams.LeadTaskList.Cleared"/>). A consulted agent's pane becomes an ordinary one, and so does one of YOLO,
    /// which is chosen for one session at a time.
    /// </summary>
    public static SavedPane Renewed(SavedPane pane, string title, string historyDirectory, DateTimeOffset now, string? tool = null)
    {
        var id = NewIdentity(tool ?? pane.AgentId, now);
        return pane with { SessionId = id, Title = title, HistoryDirectory = historyDirectory, Unsaved = true, RemovedFromSicTerm = false, Team = null, Consult = null, Tasks = pane.Tasks?.Cleared(id), Rules = null, Yolo = false };
    }

    /// <summary>
    /// The identity a pane starts again under, for the tool its agent starts (<paramref name="tool"/>, never the agent's own id): a
    /// tool that is given its session ID (<see cref="AgentAdapter.AssignsSessionId"/>) gets a new one of its kind when the pane has
    /// none. The pane itself, unchanged, otherwise. A sub-agent's team record stays: the session is the one its lead asked for, under the same limits.
    /// </summary>
    /// <param name="idTaken">
    /// The tool already has a session under the pane's id that holds nothing to resume (a Grok session folder with no turn,
    /// <see cref="GrokHistoryReader.IdTaken"/>): Grok refuses <c>--session-id</c> for it, so the pane gets a new id of its kind.
    /// </param>
    public static SavedPane ForRestart(SavedPane pane, string tool, DateTimeOffset now, bool idTaken = false) =>
        AgentAdapters.Of(tool).AssignsSessionId && (pane.SessionId is null || idTaken) ? pane with { SessionId = NewIdentity(tool, now) } : pane;
}
