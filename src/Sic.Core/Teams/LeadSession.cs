using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Terminals;

namespace Sic.Core.Teams;

/// <summary>
/// Reads the same session evidence as a pane link, independent of the usage meter and its watcher. Null means unknown: no
/// evidence, evidence that could not be read in full, or more than one new session to choose from. Never the previous session
/// for want of evidence.
/// </summary>
public static class LeadSession
{
    /// <summary>
    /// The session the lead pane is in now. Claude Code and Antigravity: the newest status-line report of this pane and launch.
    /// Then the sessions begun in the pane's folder since its launch: for a Codex or Antigravity pane with a launch mark
    /// (<paramref name="mark"/>, <see cref="TeamSkill.NewMark"/>), the session whose own record holds that mark, which names this
    /// pane whatever else runs in the folder (<see cref="CodexSessions.LeadEvidenceOf"/>, <see cref="AgyHistoryReader.LeadEvidenceOf"/>):
    /// the newest such, unless a newer one cannot tell yet; sessions that hold another pane's mark are passed over. Without a
    /// mark, the newest begun there, when it is the only new one besides the linked session.
    /// </summary>
    /// <param name="submittedAt">
    /// When the user last submitted something in the pane (<see cref="Submits"/>), for Claude Code and Codex: it may have been /clear or
    /// /resume, so what was reported before it is no evidence (<see cref="Since"/>), nor is a Codex session nothing was written to since
    /// (<see cref="CodexSessions.WrittenSince"/>). Null when nothing was, or to go by the launch alone.
    /// </param>
    /// <param name="certain">Whether the only new session in the folder is not enough without a mark: it may be any other program's.</param>
    /// <param name="agyMarks">What is kept of Antigravity's transcripts between one look and the next; null to read each in full.</param>
    public static string? Current(SavedPane pane, string tool, string data, DateTimeOffset launchedAt, int? process,
        IReadOnlySet<string> otherSessions, string? mark = null, DateTimeOffset? submittedAt = null, bool certain = false, AgyLeadMarks? agyMarks = null)
    {
        var id = Found(pane, tool, data, launchedAt, process, otherSessions, mark, submittedAt, certain, agyMarks);
        // A session picked up again in the pane shows nowhere else: it began before the launch, or is one of another pane's, passed over here.
        return id is not null && tool == "codex" && submittedAt is { } at && !CodexSessions.WrittenSince(pane.HistoryDirectory, id, at) ? null : id;
    }

    private static string? Found(SavedPane pane, string tool, string data, DateTimeOffset launchedAt, int? process,
        IReadOnlySet<string> otherSessions, string? mark, DateTimeOffset? submittedAt, bool certain, AgyLeadMarks? agyMarks)
    {
        // A pane on another host keeps its history there, unread here: which session it is in is not known.
        if (pane.Host is not null) return null;
        // A Claude Code started inside the pane has the pane's id too. Until the pane's own process is known, whose word a report is cannot be told.
        if (tool == "claude" && process is null) return null;
        try
        {
            if (tool is "claude" or "agy" && Directory.Exists(ClaudeStatusLine.ContextFolder(data)))
            {
                // Only reports from this launch and this pane's agent process can identify an in-place session switch. A report
                // written since the launch that cannot be read may be this pane's newest, so the answer is unknown.
                var readings = new List<ContextReading>();
                foreach (var file in new DirectoryInfo(ClaudeStatusLine.ContextFolder(data)).EnumerateFiles("*.json"))
                {
                    if (file.LastWriteTimeUtc < launchedAt.UtcDateTime || ClaudeStatusLine.ContextSessionOf(file.Name) is not { } id) continue;
                    if (ClaudeStatusLine.ReadContext(data, id) is not { } reading) return null;
                    readings.Add(reading);
                }
                var since = tool == "claude" ? Since(launchedAt, submittedAt) : launchedAt;
                var latest = readings.Where(reading => reading.Pane == pane.Id && reading.ReadAt >= since && PaneOrigin.Moves(null, process, reading))
                    .MaxBy(reading => reading.ReadAt);
                if (latest is not null) return latest.SessionId;
            }
            // A join is looked for unasked, and a look at a history inside a WSL distribution would start one that is stopped.
            if (certain && !Hosts.WindowsFolders.MayLook(pane.HistoryDirectory)) return null;
            // A new rollout, history entry or session row can appear after the pane was already linked. Ignore other panes.
            var agent = new AgentDefinition(tool, tool, tool, [], pane.HistoryDirectory);
            var complete = false;
            var rollouts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            IEnumerable<string>? sessions = tool switch
            {
                "codex" => CodexSessions.FindCreated(agent, pane.WorkingDirectory, launchedAt, otherSessions, out complete)
                    .OrderBy(item => item.StartedAt).Select(item => { rollouts[item.SessionId] = item.Path; return item.SessionId; }),
                "agy" => AgyHistoryReader.FindCreated(agent, pane.WorkingDirectory, launchedAt, otherSessions, out complete),
                // Claude Code without its status line, OpenCode and the rest leave no record of a switch made in place.
                _ => null
            };
            var ordered = sessions?.ToList();
            // A history that could not be read in full may be missing the newest session.
            if (ordered is null || !complete) return null;
            // Nothing begun since the launch, read in full: the pane is still in the conversation it was linked to, a resumed one
            // included. Unknown when it was never linked.
            if (ordered.Count == 0) return pane.SessionId;
            if (mark is { Length: > 0 } && tool is "codex" or "agy")
            {
                var evidence = ordered.Select(id => (Id: id, Of: tool == "codex"
                    ? CodexSessions.LeadEvidenceOf(rollouts[id], mark)
                    : agyMarks?.Of(pane.HistoryDirectory, id, mark, pane.Id) ?? AgyHistoryReader.LeadEvidenceOf(agent, id, mark, pane.Id))).Where(item => item.Of != SessionEvidence.NotOurs).ToList();
                // Every new session holds another pane's mark: this pane is still where it was linked.
                if (evidence.Count == 0) return pane.SessionId;
                // The newest of this pane's own; a newer session that cannot tell yet may be this pane's latest, so unknown.
                var ours = evidence.FindLastIndex(item => item.Of == SessionEvidence.Ours);
                return ours >= 0 && ours == evidence.Count - 1 ? evidence[ours].Id : null;
            }
            // Ignore earlier sessions, but never guess between multiple unlinked sessions in the same folder.
            var current = ordered.IndexOf(pane.SessionId ?? "");
            if (certain || ordered.Count - current > 2) return null;
            return ordered[^1];
        }
        // Unreadable history counts as unknown, never as the same conversation.
        catch (Exception error) when (error is not OperationCanceledException) { }
        // An id assigned at launch alone cannot establish which conversation is active now.
        return null;
    }

    /// <summary>
    /// The conversation a Codex sub-agent on this PC is in after what the user last submitted in its pane, which may have been /new or /resume: the
    /// <paramref name="known"/> one, or the one it went on to. Null when that is not certain, as where an older one was picked up again. It gives no word of
    /// its own, so one that began in its folder since is taken for its own only while nothing was written to the known one.
    /// </summary>
    public static string? AfterSubmit(SavedPane pane, string known, DateTimeOffset launchedAt, DateTimeOffset submittedAt, IReadOnlySet<string> otherSessions) =>
        pane.Host is not null || !Hosts.WindowsFolders.MayLook(pane.HistoryDirectory) ? null
        : CodexSessions.WrittenSince(pane.HistoryDirectory, known, submittedAt) ? known
        : Current(pane with { SessionId = known }, "codex", "", launchedAt, null, otherSessions, submittedAt: submittedAt);

    /// <summary>
    /// The same of any other sub-agent, by the last messages of its known conversation: it is in that one still only when what the user submitted is
    /// there, or so much was written since that all of these are later. Antigravity dates by the whole second: of the second it was submitted in, only a message
    /// written behind <paramref name="from"/> is it (<see cref="TranscriptTail.AgyPrompts"/>).
    /// </summary>
    /// <param name="from">For Antigravity, where the transcript ended then (<see cref="UserSubmissions.EnteredFrom"/>).</param>
    public static string? AfterSubmit(IReadOnlyList<TranscriptMessage> messages, string known, DateTimeOffset submittedAt, AgyPromptPosition? from = null) =>
        messages.Any(message => message.Role == "user" && message.At is { } at
            && (at >= submittedAt || from is not null && UserSubmissions.InItsSecond(submittedAt, from, at, message.PromptPosition, DateTimeOffset.MaxValue)))
        || messages is [{ At: var oldest }, ..] && oldest >= submittedAt ? known : null;

    /// <summary>
    /// The earliest a status line's word on a Claude Code pane's session counts for a start: this launch, or the last thing the user
    /// submitted in it, when that is later. For <see cref="Current"/>, and for a lead on another host as <see cref="HostLead.Since"/>.
    /// </summary>
    public static DateTimeOffset Since(DateTimeOffset launchedAt, DateTimeOffset? submittedAt) => submittedAt is { } at && at > launchedAt ? at : launchedAt;

    /// <summary>
    /// Whether an Enter may have moved the pane to another session: one that sent a line, a command line included. An Enter on an empty
    /// line answers a question of the agent's, which may be whether to make this very start, and nothing is reported after it. A session
    /// chosen that way from a list asks for nothing before the user's next line. Nor did one that answers a prompt, by whatever keys the answer was picked or typed.
    /// </summary>
    /// <param name="answers">Whether the agent waits on a prompt or a question of its own, asked only when it matters (<see cref="Waits"/>).</param>
    public static bool Submits(DraftSubmit submitted, Func<bool>? answers = null) => submitted != DraftSubmit.Empty && answers?.Invoke() != true;

    /// <summary>Whether an Enter now answers the agent: it reports that it waits on the user, or its transcript shows a question of its own open, which it may not report.</summary>
    public static bool Waits(ProgramState? reported, Func<bool>? questionShown) => reported == ProgramState.Blocked || questionShown?.Invoke() == true;

    /// <summary>
    /// The session a lead on another host is in now, or null when that is not certain, and the user is then asked: what was approved for one
    /// conversation never covers another. An id SicTerm gave or linked is no evidence of where the pane is now.
    /// Claude Code: what the pane's own agent last said, in this launch, over the connection there is now; what was said over one since lost
    /// may have been followed by more that never came. It counts from when it was said, not from when it came.
    /// Codex: the newest session begun in the pane's folder since its start that is not another pane's, when the rules Codex recorded in it carry
    /// this launch's mark; with none, the one the pane was started to resume. Either way it must be the last one written in that home: a
    /// <c>/resume</c> in the pane leaves its trace only there, and a lead that asks for something has just written. Another
    /// pane's session written later is most likely that pane's doing, but the lead may be in it: only one of the lead's own written since the
    /// user's last line there says it is not.
    /// </summary>
    /// <param name="status">For Claude Code (<see cref="HostReadings.SessionOf"/>).</param>
    /// <param name="rollouts">For Codex, asked now (<see cref="HostHistory.FindLeadAsync"/>).</param>
    public static string? OnHost(HostLead lead, PaneSession? status, LeadRollouts? rollouts)
    {
        if (lead.Connection is null || lead.Process is null) return null;
        var since = lead.Clock is { } clock ? new HostTimes(clock).NoEarlier(lead.Since) : (DateTimeOffset?)null;
        return lead.Tool switch
        {
            "claude" => status is { Tool: "claude" } && status.Process == lead.Process && status.Connection == lead.Connection && status.At >= lead.Since && status.Said >= since ? status.Session : null,
            "codex" when rollouts is { Complete: true } => Written(rollouts.Sessions, lead.Resumed, since),
            _ => null
        };

        static string? Written(IReadOnlyList<LeadRollout> sessions, string? resumed, DateTimeOffset? since)
        {
            var begun = sessions.Where(item => item is { Begun: true, Elsewhere: false } && item.Evidence != SessionEvidence.NotOurs).OrderBy(item => item.Started).ToList();
            // Two begun at one moment cannot be told apart by when they began.
            if (begun.Count > 0 && (begun[^1].Evidence != SessionEvidence.Ours || begun.Count > 1 && begun[^2].Started == begun[^1].Started)) return null;
            var id = begun.Count > 0 ? begun[^1].SessionId : resumed;
            return sessions.FirstOrDefault(item => item.SessionId == id) is { Elsewhere: false } own
                && sessions.All(item => item == own || item.Written < own.Written || item.Elsewhere && own.Written >= since) ? id : null;
        }
    }

}

/// <summary>A lead pane on another host as it runs now, for <see cref="LeadSession.OnHost"/>.</summary>
/// <param name="Process">The process this launch of the pane was started with there (<see cref="Bridges.Supervisor.Shell"/>); null when not known.</param>
/// <param name="Connection">The host's bridge connection now (<see cref="Bridges.BridgeMux.Generation"/>); null when there is none.</param>
/// <param name="Since">By this PC's clock, the earliest a status line's word counts: this launch, or the last line submitted in the pane, which may have been <c>/clear</c> or <c>/resume</c> (<see cref="LeadSession.Since"/>).</param>
/// <param name="Resumed">The session this launch was started to resume; null for a new one, whatever it was linked to since.</param>
/// <param name="Clock">How far the host's clock is from this PC's now (<see cref="Hosts.HostBridgeManager.ClockSampleAsync"/>); with null, nothing timed there is known to be of after <paramref name="Since"/>.</param>
public sealed record HostLead(string Tool, int? Process, string? Connection, DateTimeOffset Since, string? Resumed = null, BridgeClockSample? Clock = null);

/// <summary>A session Codex has written in a lead's home since the lead was started.</summary>
/// <param name="Begun">It began since then, in the lead's folder.</param>
/// <param name="Evidence">Whose it is, for one that did.</param>
/// <param name="Started">By the host's clock, as <paramref name="Written"/> is.</param>
/// <param name="Written">When it was last written.</param>
/// <param name="Elsewhere">Another pane is linked to it. It is never confirmed as the lead's, but the lead may have gone there.</param>
public sealed record LeadRollout(string SessionId, bool Begun, SessionEvidence Evidence, DateTimeOffset Started, DateTimeOffset Written, bool Elsewhere = false);

/// <summary>Every such session, those of other panes included; not <paramref name="Complete"/> when one may be missing.</summary>
public sealed record LeadRollouts(IReadOnlyList<LeadRollout> Sessions, bool Complete)
{
    public static LeadRollouts Unknown { get; } = new([], false);
}
