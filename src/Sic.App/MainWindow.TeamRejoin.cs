using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// Joins a sub-agent that was resumed to its lead again, once both are in the conversations its record names (<see cref="TeamRejoin"/>), so that the
/// lead's wait, send, read and close go on as before SicTerm was closed. Which of the two was resumed first does not matter: it is looked at after
/// each start and whenever something a refusal rested on may have changed. Nothing is typed and nobody is asked; Direct stays as it is in the lead's
/// header, off after a restart. So it is, while SicTerm stays open, with one whose pane was closed and is opened again, and one that ended and is resumed
/// in its pane. A sub-agent that is not joined shows why, in its header, in its lead's ls and in the refusal of a call. When either
/// pane goes on to another conversation the join ends, before the record could name that one.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>A sub-agent's start by its record: what its hooks answer to, when it was, the limits it has, and how much the user had typed there until then.</summary>
    private sealed record TeamStart(string Token, DateTimeOffset At, TeamResume With, long Input);

    /// <param name="Said">The reason Team Comms last gave.</param>
    /// <param name="Read">What the transcript was read for, when it is what refused: nothing else in it is found by reading it for the same again.</param>
    private sealed record NotJoined(string Reason, string? Said, object? Read);

    private readonly Dictionary<string, TeamStart> _teamStarts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NotJoined> _notJoined = new(StringComparer.Ordinal);
    /// <summary>When the user last submitted a line in a pane.</summary>
    private readonly Dictionary<string, (DateTimeOffset At, AgyPromptPosition? From)> _submittedAt = new(StringComparer.Ordinal);
    private readonly HashSet<string> _joining = new(StringComparer.Ordinal), _joinAgain = new(StringComparer.Ordinal), _joinTimers = new(StringComparer.Ordinal);
    /// <summary>The transcript being read for each sub-agent, and whether what it is read for still is so.</summary>
    private readonly Dictionary<string, (CancellationTokenSource Stop, Func<bool> Same)> _joinReads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _joinLooks = new(StringComparer.Ordinal);
    private bool _joinsQueued;

    /// <summary>How often what is not known yet is looked for by itself, a little later each time; after that something has to happen.</summary>
    private const int MaxJoinLooks = 6;

    private DateTimeOffset? SubmittedSince(string paneId, DateTimeOffset since) => _submittedAt.TryGetValue(paneId, out var submitted) && submitted.At >= since ? submitted.At : null;

    /// <summary>The sub-agents that are not joined, of <paramref name="leadId"/> alone when it is given.</summary>
    private List<SessionPane> UnjoinedPanes(string? leadId = null) =>
        [.. AllPanes.Where(pane => pane.Descriptor.Team is { } team && !_paneTeams.ContainsKey(pane.Descriptor.Id) && (leadId is null || team.Problem is null && team.LeadPaneId == leadId))];

    private string NotJoinedReason(string paneId) => _notJoined.GetValueOrDefault(paneId)?.Reason ?? "it has not been resumed";

    /// <summary>Something happened that a join may rest on: once what is happening is over, joins that no longer hold are ended and the others looked at.</summary>
    private void QueueJoins()
    {
        if (_joinsQueued || _closing || !AllPanes.Any(pane => pane.Descriptor.Team is not null)) return;
        _joinsQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _joinsQueued = false;
            foreach (var reading in _joinReads.Values)
                if (!reading.Same()) reading.Stop.Cancel();
            if (RecordsHeld) return;
            EndMovedJoins();
            _joinLooks.Clear();
            foreach (var pane in UnjoinedPanes()) _ = JoinSoonAsync(pane);
        });
    }

    /// <summary>One look at a time for each sub-agent; one asked for meanwhile follows it.</summary>
    private async Task JoinSoonAsync(SessionPane pane)
    {
        var id = pane.Descriptor.Id;
        if (!_joining.Add(id)) { _joinAgain.Add(id); return; }
        try
        {
            do
            {
                _joinAgain.Remove(id);
                await TryJoinAsync(pane);
            } while (_joinAgain.Contains(id) && !_closing);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log($"teams: {id} could not be looked at to be joined to its lead: {exception.Message}"); }
        finally { _joining.Remove(id); }
    }

    private async Task JoinLaterAsync(SessionPane pane)
    {
        var id = pane.Descriptor.Id;
        var looks = _joinLooks.GetValueOrDefault(id);
        if (looks >= MaxJoinLooks || !_joinTimers.Add(id)) return;
        _joinLooks[id] = looks + 1;
        try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << looks)), _lifetime.Token); }
        catch (OperationCanceledException) { return; }
        finally { _joinTimers.Remove(id); }
        if (PaneById(id) == pane && !_paneTeams.ContainsKey(id)) await JoinSoonAsync(pane);
    }

    private async Task TryJoinAsync(SessionPane pane)
    {
        var id = pane.Descriptor.Id;
        if (RecordsHeld || CloseDecided(pane) || _paneTeams.ContainsKey(id) || pane.Descriptor.Team is not { } team) return;
        var lead = team.Problem is null ? PaneById(team.LeadPaneId) : null;
        if (lead is not null && !team.Lead.RunsOn.IsLocal)
        {
            ShowNotJoined(pane, new(RejoinVerdict.Not, "its lead runs in " + team.Lead.RunsOn.Name + ", where a lead is not joined to its sub-agents again"));
            return;
        }
        var start = pane.IsRunning ? _teamStarts.GetValueOrDefault(id) : null;
        var leadTeam = lead is { IsRunning: true } && _paneTeams.GetValueOrDefault(lead.Descriptor.Id) is { LeadId: null } its ? its : null;
        // What the answers below are of; whatever changed while one was waited for is looked at anew.
        (RejoinEvidence, SessionStamp, TeamStart?, bool, PaneTeam?, TeamConversation?, SessionStamp?, bool, DateTimeOffset?, DateTimeOffset?) Facts() =>
            (RejoinEvidence.Of(pane.Descriptor), pane.CurrentStamp, start, pane.IsRunning && (start is null || ReferenceEquals(_teamStarts.GetValueOrDefault(id), start)), leadTeam, leadTeam?.Conversation, lead?.CurrentStamp,
                lead is { IsRunning: true } && PaneById(lead.Descriptor.Id) == lead && (leadTeam is null || _paneTeams.GetValueOrDefault(lead.Descriptor.Id) == leadTeam),
                lead is null ? null : SubmittedSince(lead.Descriptor.Id, DateTimeOffset.MinValue), SubmittedSince(id, DateTimeOffset.MinValue));
        var facts = Facts();
        bool Same() => !RecordsHeld && !CloseDecided(pane) && PaneById(id) == pane && !_paneTeams.ContainsKey(id) && Facts() == facts;
        async Task<(string? Lead, string? Child)> SessionsAsync() => start is null || leadTeam is null || lead is null ? default
            : (LeadTells(leadTeam) ? await LeadConversationAsync(lead, leadTeam) : null, await ChildConversationAsync(pane, team.Child, start.At));
        RejoinDecision Decide((string? Lead, string? Child) now, Func<RejoinPane, List<RejoinPane>, RejoinDecision> rule)
        {
            // What was typed counts up to this moment, sent or not: none of it shows in a transcript until it is sent. Once a line was, the pane alone does not say where it is.
            var child = AsItIs(pane) with { Tells = start is not null && SubmittedSince(id, start.At) is not null, Session = now.Child, Typed = start is not null && pane.UserInput.Count > start.Input };
            var others = AllPanes.Where(other => other != pane).Select(other => other != lead ? AsItIs(other) : LeadAsItIs(now.Lead)).ToList();
            return rule(child, others);
        }
        RejoinPane LeadAsItIs(string? session)
        {
            var its = AsItIs(lead!);
            // What would end a join keeps it from being made (JoinEnded).
            if (_paneTeams.GetValueOrDefault(its.PaneId) is { } known && LinkedElsewhere(team.Lead, lead!, known) is { } elsewhere) its = its with { Conversation = elsewhere };
            // Its pane stays linked to the one it was resumed with, and the user may have gone back from there to the record's.
            else if (leadTeam?.OpenCode is { Tells: true } link) its = its with { Conversation = its.Conversation.Told(link, link.Session) };
            return leadTeam is null ? its with { Leads = false } : its with
            {
                Tells = LeadTells(leadTeam), Session = session, Leads = leadTeam.Equipped,
                Typed = LeadTells(leadTeam) ? SubmittedSince(its.PaneId, leadTeam.LaunchedAt) is not null : LeadTyped(lead!, leadTeam)
            };
        }

        var sessions = await SessionsAsync();
        if (!Same()) { Again(); return; }
        var first = Decide(sessions, (child, others) => TeamRejoin.Conversations(team, child, others));
        // Its agent has run all the while its lead was gone: what became of the lead's last request is not told by the record.
        if (first.Verdict != RejoinVerdict.Not && pane.IsRunning && start is null) first = new(RejoinVerdict.Wait, "it has not been resumed since its lead was closed");
        if (first.Verdict != RejoinVerdict.Join || start is null || lead is null || leadTeam is null || team.Child.SessionId is not { } session)
        {
            ShowNotJoined(pane, first);
            if (first.Verdict == RejoinVerdict.Wait && start is not null && leadTeam is not null) _ = JoinLaterAsync(pane);
            return;
        }
        object asked = (team, start, _submittedAt.GetValueOrDefault(id));
        if (_notJoined.GetValueOrDefault(id)?.Read is { } before && before.Equals(asked)) return;

        // There is one read for a pane, and it ends as soon as it is of no more use (QueueJoins).
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _joinReads[id] = (reading, Same);
        RejoinRead? read;
        TranscriptSource? source;
        string? path, unread;
        try { (read, source, path, unread) = await ReadForJoinAsync(pane, team, session, start, reading.Token); }
        finally { _joinReads.Remove(id); }
        if (!Same()) { Again(); return; }
        // Either may have gone on to another while its transcript was read.
        sessions = await SessionsAsync();
        if (!Same()) { Again(); return; }
        var decision = Decide(sessions, (child, others) => TeamRejoin.Decide(team, child, others, read, unread));
        if (decision.Verdict == RejoinVerdict.Join) { Join(pane, lead, leadTeam, team, start, read!, decision.ByHand, source, path); return; }
        ShowNotJoined(pane, decision, decision.Verdict == RejoinVerdict.Not ? asked : null);
        if (decision.Verdict == RejoinVerdict.Wait) _ = JoinLaterAsync(pane);

        void Again() { if (!RecordsHeld && PaneById(id) == pane) _joinAgain.Add(id); }
    }

    /// <summary>What the sub-agent's transcript says of its requests, and where it is; nothing when it could not be read. Its file is read off the window's thread, or in its distribution.</summary>
    private async Task<(RejoinRead? Read, TranscriptSource? Source, string? Path, string? Unread)> ReadForJoinAsync(SessionPane pane, SavedTeam team, string session, TeamStart start, CancellationToken stop)
    {
        var (saved, turns) = (pane.Descriptor, team.Turns!);
        try
        {
            string? path = null;
            return await Task.Run(async () => ReadsOfSession(saved, team.Child.Tool, session, start.At, found => Volatile.Write(ref path, found)) is var (reads, source) && reads is not null
                ? (await reads.RejoinAsync(turns, stop), source, Volatile.Read(ref path), null) : default((RejoinRead?, TranscriptSource?, string?, string?)), stop);
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested) { return default; }
        catch (Exception exception) when (Unreadable(exception))
        {
            Diagnostics.Log($"teams: {saved.Id}'s transcript could not be read to join it to its lead: {exception.Message}");
            return (null, null, null, (exception as OldHelperException)?.Reason);
        }
    }

    /// <summary>The reads of a known conversation's transcript, on whichever host it is; none where it is not found.</summary>
    /// <param name="found">Told its path, for one on another host.</param>
    private (IChildReads? Reads, TranscriptSource? Source) ReadsOfSession(SavedPane saved, string tool, string session, DateTimeOffset since, Action<string> found)
    {
        if (RunsInWsl(saved)) return (HostPath.NormalizePosix(saved.HistoryDirectory) is { } home ? TeamHostOf(saved.Host!).ReadsOf(new("", tool, home, session, Launched: since), found) : null, null);
        return TranscriptTail.OfSession(tool, saved.HistoryDirectory, session) is { } source ? (new LocalChildReads(tool, source), source) : default;
    }

    private static bool Unreadable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or TeamRefusal;

    // ---- which conversation a pane is in ----

    /// <summary>A pane as SicTerm itself knows it, without any word of its agent's.</summary>
    private RejoinPane AsItIs(SessionPane pane)
    {
        var saved = pane.Descriptor;
        return new(saved.Id, _paneTeams.GetValueOrDefault(saved.Id) is { } known ? ConversationOf(pane, known) : SavedConversation.Of(saved, ToolOfAgent(saved.AgentId), IsGuess(pane) ? null : saved.SessionId), pane.IsRunning, Tells: false);
    }

    /// <summary>Whether the lead leaves word of its conversation (<see cref="TeamRejoin.LeadTells"/>).</summary>
    private static bool LeadTells(PaneTeam lead) => TeamRejoin.LeadTells(lead.Tool, lead.StatusLineAtLaunch, lead.Carrier);

    private static string? HookedIn(PaneTeam lead) => TeamRejoin.HookedIn(lead.StatusLineAtLaunch, lead.Carrier);

    /// <summary>The conversation the lead is in, by what was left of it since the user last submitted something there; null while that is not known.</summary>
    private async Task<string?> LeadConversationAsync(SessionPane lead, PaneTeam team)
    {
        // For the join alone: consent does not go by it (RefreshLeadSessionAsync).
        if (team.OpenCode is { } link) return link.SessionSince(SubmittedSince(lead.Descriptor.Id, team.LaunchedAt));
        if (HookedIn(team) is { } hooked) return hooked;
        await LearnLeadProcessAsync(lead, team);
        var pane = lead.Descriptor;
        var bound = pane with { SessionId = team.LinkGuessed ? null : team.Conversation.SessionId ?? pane.SessionId };
        var (tool, data, launched, process, mark) = (team.Tool, _options.DataDirectory, team.LaunchedAt, lead.AgentProcess, team.LeadMark);
        var (others, submitted) = (OtherSessionsOf(lead), SubmittedSince(pane.Id, team.LaunchedAt));
        return await Task.Run(() => LeadSession.Current(bound, tool, data, launched, process, others, mark, submitted, certain: true));
    }

    /// <summary>Whether the user used a lead that leaves no word of its conversation, since it was started.</summary>
    private static bool LeadTyped(SessionPane lead, PaneTeam team) => lead.UserInput.Count > team.InputAtLaunch;

    /// <summary>The conversation a sub-agent is in by what became of the line the user last submitted there, which may have moved it: <paramref name="its"/> own, or another. Null when there was none, and while it cannot be told.</summary>
    private async Task<string?> ChildConversationAsync(SessionPane pane, SavedConversation its, DateTimeOffset since)
    {
        if (its.SessionId is not { } known || SubmittedSince(pane.Descriptor.Id, since) is not { } submitted) return null;
        var (saved, from) = (pane.Descriptor, _submittedAt[pane.Descriptor.Id].From);
        if (its is { Tool: "codex", RunsOn.IsLocal: true })
        {
            var others = OtherSessionsOf(pane);
            return await Task.Run(() => LeadSession.AfterSubmit(saved, known, since, submitted, others));
        }
        // Claude Code's status line says it of a command too, which no message shows.
        if (its is { Tool: "claude", RunsOn.IsLocal: true })
        {
            var (data, process) = (_options.DataDirectory, pane.AgentProcess);
            if (await Task.Run(() => LeadSession.Current(saved, "claude", data, since, process, new HashSet<string>(), submittedAt: submitted)) is { } said) return said;
        }
        try
        {
            return await Task.Run(async () =>
            {
                var (reads, source) = ReadsOfSession(saved, its.Tool, known, since, _ => { });
                if (reads is null) return null;
                var messages = await reads.MessagesAsync(_lifetime.Token);
                return LeadSession.AfterSubmit(its.Tool == "agy" && source is not null ? [.. messages, .. TranscriptTail.AgyPrompts(source)] : messages, known, submitted, from);
            }, _lifetime.Token);
        }
        catch (Exception exception) when (Unreadable(exception)) { return null; }
    }

    // ---- closed or ended, and started again ----

    private readonly ClosedSubAgents _closedSubAgents = new();
    private readonly DateTimeOffset _opened = DateTimeOffset.UtcNow;

    /// <summary>A record whose session began again in an earlier SicTerm: that session ended with it, at the latest.</summary>
    private SavedTeam EndedBefore(SavedTeam team) => team.Again is { } again && again.From < _opened ? team.AgainUntil(_opened) : team;

    /// <summary>A pane closes: a sub-agent's record is kept while its lead's pane is open, and a lead's sub-agents' are let go of.</summary>
    private void KeepClosed(SessionPane pane)
    {
        _closedSubAgents.LeadClosed(pane.Descriptor.Id);
        KeepRecord(pane);
    }

    /// <summary>A sub-agent's conversation is left by its pane, which closes or begins a session of the user's own: its record is kept while its lead's pane is open.</summary>
    private void KeepRecord(SessionPane pane)
    {
        var id = pane.Descriptor.Id;
        NoteCommsConversation(pane, leaves: true);
        // What is said of it from here on is of that one still, and its pane tells it no more.
        if (_paneTeams.GetValueOrDefault(id) is { LeadId: not null } left) left.LeftConversation = ConversationOfChild(id) ?? LikelyConversationOf(pane);
        if (RecordsHeld || pane.Descriptor.Team is null) return;
        if (_paneTeams.GetValueOrDefault(id) is { } child) child.SendingRequest = null;
        NoteTeamRecords(id);
        if (pane.Descriptor.Team is not { } team) return;
        _closedSubAgents.Closed(pane.Descriptor with { Team = EndedBefore(team) }, OpenAsItIs, DateTimeOffset.UtcNow);
    }

    /// <summary>An open pane by its id, as the closed sub-agents' records are held against it.</summary>
    private RejoinPane? OpenAsItIs(string paneId) => PaneById(paneId) is { IsGone: false } open ? AsItIs(open) : null;

    /// <summary>
    /// Before that: whether the conversation the pane is to be started with is, or may be, a sub-agent's, by how it begins (<see cref="ClosedSubAgents.FindAsync"/>).
    /// </summary>
    /// <param name="connecting">Called before the pane takes hold of its distribution, whose history is looked in: the user asked for this pane.</param>
    /// <param name="settled">For a sub-agent's pane, as it is to be resumed.</param>
    /// <exception cref="TeamRefusal">It is another's, or it cannot be told, so neither can the limits the conversation is to have. Nothing may be started.</exception>
    private async Task FindSubAgentAsync(SessionPane pane, Action connecting, SavedPane? settled = null)
    {
        if ((settled ?? pane.Descriptor) is not { SessionId: not null, AgentId: not "shell" } saved || settled is null && saved.Team is not null) return;
        await _closedSubAgents.FindAsync(saved, ToolOfAgent(saved.AgentId), OpenAsItIs, async () =>
        {
            if (RunsInWsl(saved)) connecting();
            return await BeginningOfAsync(pane, saved);
        }, () => OtherSubAgents(pane));
    }

    private IEnumerable<SavedPane> OtherSubAgents(SessionPane pane) =>
        AllPanes.Where(other => other != pane && !other.IsGone && other.Descriptor.Team is not null).Select(other => other.Descriptor with { Team = EndedBefore(other.Descriptor.Team!) });

    /// <summary>How the conversation <paramref name="saved"/> names begins, <paramref name="pane"/>'s as it is to be. Takes hold of its distribution for it.</summary>
    private async Task<Beginning> BeginningOfAsync(SessionPane pane, SavedPane saved)
    {
        var (tool, session) = (ToolOfAgent(saved.AgentId), saved.SessionId!);
        var header = _catalog.GetHeader(Sic.Core.Appearance.TabLabels.Key(saved.AgentId, session));
        var folder = FolderOn(saved.Host, header?.WorkingDirectory) is { Length: > 0 } began ? began : null;
        try
        {
            if (RunsInWsl(saved))
            {
                // No other agent that names its sessions is a sub-agent there.
                if (tool != "codex") return new(Read: true);
                await ConnectWslPaneAsync(pane);
                var (read, marker) = await TeamHostOf(saved.Host!).FirstMarkerAsync(HostPath.NormalizePosix(saved.HistoryDirectory) ?? saved.HistoryDirectory, session, _lifetime.Token);
                return new(read, marker, _bridges.ClockOf(saved.Host!)?.Best is { } clock ? header?.StartedAt - TimeSpan.FromMicroseconds(clock.Offset) : null, folder);
            }
            return await Task.Run(() =>
            {
                var (read, marker) = TranscriptTail.FirstMarker(tool, saved.HistoryDirectory, session, header?.SourcePath);
                var its = !read || marker is not null ? SessionEvidence.Unknown
                    : tool == "agy" ? AgyHistoryReader.LeadEvidenceOf(new(saved.AgentId, tool, tool, [], saved.HistoryDirectory, Tool: tool), session, mark: null, paneId: null)
                    : tool == "codex" && TranscriptTail.CodexRollout(saved.HistoryDirectory, session, header?.SourcePath) is { } rollout ? CodexSessions.LeadEvidenceOf(rollout, mark: null) : SessionEvidence.Unknown;
                return new Beginning(read, marker, header?.StartedAt, folder, OfALead: its == SessionEvidence.NotOurs);
            }, _lifetime.Token);
        }
        catch (Exception exception) when (Unreadable(exception))
        {
            Diagnostics.Log($"teams: how the conversation {session} begins could not be read: {exception.Message}");
            return new(Read: false) { Unread = (exception as OldHelperException)?.Reason };
        }
    }

    /// <summary>Before Link changes anything: <paramref name="linked"/> is the pane as it would be, and a conversation that is another sub-agent's stays that one's.</summary>
    /// <exception cref="TeamRefusal">It is, or a sub-agent's pane is to be linked and that is not known.</exception>
    private async Task RefuseLinkAsync(SessionPane pane, SavedPane linked)
    {
        var tool = ToolOfAgent(linked.AgentId);
        // Without a hold of its own on the distribution, the pane has one for this look alone.
        var held = !RunsInWsl(linked) || pane.IsRunning || _wslPanes.ContainsKey(pane);
        var begins = new Beginning(Read: !ChildLink.NamesItself(tool));
        try { if (!begins.Read) begins = await BeginningOfAsync(pane, linked); }
        // A distribution that is off or does not answer: an ordinary pane is linked as ever.
        catch (Exception exception) when (exception is not OperationCanceledException) { Diagnostics.Log($"teams: {pane.Descriptor.Id}: how the conversation to link begins could not be read: {exception.Message}"); }
        finally { if (!held && !pane.IsRunning) ReleaseWslPane(pane); }
        if (_closedSubAgents.LinkRefusal(linked with { Team = pane.Descriptor.Team }, tool, OpenAsItIs, begins, OtherSubAgents(pane)) is { } refused) throw new TeamRefusal(TeamRefusal.Unavailable, refused);
    }

    /// <summary>
    /// Before a pane is started, whichever way it was opened: one that has the conversation of a sub-agent whose pane was closed is that sub-agent's
    /// again, with its limits, while its lead is open and in the same conversation; any other is an ordinary one.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another pane has the sub-agent's conversation: two agents would go on with it.</exception>
    private void GiveClosedRecord(SessionPane pane)
    {
        if (pane.Descriptor is not { Team: null, SessionId: { } session, AgentId: not "shell" } saved) return;
        if (OthersWith(pane, session).Any(other => other.Descriptor.Team is not null && !IsGuess(other))) throw new InvalidOperationException("Another pane has this conversation, as a sub-agent. Nothing was started.");
        if (_closedSubAgents.Reopened(saved, ToolOfAgent(saved.AgentId), OpenAsItIs) is not { Team: { } team } its) return;
        if (its.WorkingDirectory != saved.WorkingDirectory) pane.UpdateIdentity(saved with { WorkingDirectory = its.WorkingDirectory });
        pane.KeepTeam(team);
        PassFromNewSubAgent(pane);
        pane.KeepNotes(pane.Descriptor.Tasks, its.Rules);
        Diagnostics.Log($"teams: {its.Id} has the conversation of a sub-agent of {team.LeadPaneId} whose pane was closed");
        ShowTeamBadges(pane);
        SaveLayout();
    }

    /// <summary>
    /// A sub-agent whose process ended is about to be started again in its pane: what its lead had of it goes with that process, and it is joined by its
    /// record, which has every turn whose end the lead has not heard, as one that was closed is.
    /// </summary>
    private void PartForStart(SessionPane pane)
    {
        var id = pane.Descriptor.Id;
        if (RecordsHeld || _paneTeams.GetValueOrDefault(id) is not { LeadId: { } leadId } child) return;
        child.SendingRequest = null;
        NoteTeamRecords(id);
        if (_paneTeams.Remove(id)) child.TokenLifetime.Cancel();
        _orphans[id] = (leadId, child.Role ?? "");
        if (pane.Descriptor.Team is { } record) pane.KeepTeam(record.Ended());
    }

    // ---- the join ----

    private void Join(SessionPane pane, SessionPane lead, PaneTeam leadTeam, SavedTeam team, TeamStart start, RejoinRead read, bool byHand, TranscriptSource? source, string? hostPath)
    {
        var (saved, id, leadId, tool) = (pane.Descriptor, pane.Descriptor.Id, lead.Descriptor.Id, team.Child.Tool);
        var adapter = AgentAdapters.Of(tool);
        var turns = ChildTurns.Restore(adapter.TurnSignal, team, read, byHand);
        turns.Conversation = () => pane.Descriptor.SessionId;
        var child = new PaneTeam
        {
            Token = start.Token, Tool = tool, LeadId = leadId, LeadConversation = team.Lead.SessionId, Profile = start.With.Profile, Effort = start.With.Effort, Role = team.Role, Turns = turns, LaunchedAt = start.At, RunsOn = saved.RunsOn, Run = pane.CurrentRunKey,
            // One in a distribution has its briefs there (TeamHost.WriteBriefAsync).
            BriefFolder = RunsInWsl(saved) ? null : team.BriefFolder is { } briefs ? TaskFiles.ChildFolder(adapter, _options.DataDirectory, System.IO.Path.GetTempPath(), briefs)
                : TaskFiles.NewChildFolder(adapter, _options.DataDirectory, System.IO.Path.GetTempPath()),
            Nonce = team.Nonce, Transcript = source, HostTranscript = hostPath, KnownSession = ChildLink.NamesItself(tool) ? team.Child.SessionId : null, Conversation = new(team.Child.SessionId),
            WorktreeBefore = team.Worktree, Joined = (team.Lead, team.Child)
        };
        _paneTeams[id] = child;
        _orphans.Remove(id);
        _notJoined.Remove(id);
        _teamMembers.AddMember(leadId, id);
        (_commsAgents[leadId], _commsAgents[id]) = (lead.Descriptor.AgentId, saved.AgentId);
        TasksFollow(pane, leadId);
        _comms.Rejoined(id, turns);
        _comms.Add(leadId, CommsKind.Joined, id, team.Role, TeamRejoin.JoinedWords(team.Role, turns, leadTeam.DirectOn), profile: child.Profile?.Id);
        turns.Changed += () => DispatcherQueue.TryEnqueue(() => TurnsChanged(id));
        // What it said of itself before it had anyone to say it to.
        if (pane.Presence.Reported is { } standing)
        {
            turns.Reported(standing);
            if (turns.Current is { Self: true, Status: TurnStatus.Working or TurnStatus.Blocked } self) CaptureSelfStart(id, child, self.Id);
        }
        Diagnostics.Log($"teams: {id} was joined to {leadId} again" + (turns.Control == ChildControl.User ? ", under the user's control" : ""));
        TurnsChanged(id);
    }

    /// <summary>Says why a sub-agent is not joined; in Team Comms once, and only when both run, since nothing is wrong while one has yet to be resumed.</summary>
    /// <param name="read">What its transcript was read for, when that is what refused.</param>
    private void ShowNotJoined(SessionPane pane, RejoinDecision decision, object? read = null)
    {
        if (decision.Reason is not { } reason || pane.Descriptor.Team is not { } team) return;
        var id = pane.Descriptor.Id;
        var before = _notJoined.GetValueOrDefault(id);
        var says = decision.Verdict == RejoinVerdict.Not && before?.Said != reason && team.Problem is null && pane.IsRunning && PaneById(team.LeadPaneId) is { IsRunning: true };
        _notJoined[id] = new(reason, says ? reason : before?.Said, read);
        if (says)
        {
            _commsAgents[id] = pane.Descriptor.AgentId;
            _comms.Add(team.LeadPaneId, CommsKind.NotJoined, id, team.Role, TeamRejoin.NotJoinedWords(team.Role, reason, was: false));
        }
        if (before?.Reason == reason) return;
        Diagnostics.Log($"teams: {id} is not joined to its lead: {reason}");
        ShowTeamBadges(pane);
        QueueCommsRefresh();
    }

    // ---- its end ----

    /// <summary>
    /// Why a join does not hold any more (<see cref="TeamRejoin.Ended"/>). Null while it holds, and for one that was never apart.
    /// </summary>
    /// <param name="ofLead">Only by what the lead did.</param>
    private string? JoinEnded(string childId, PaneTeam child, bool ofLead = false)
    {
        if (child is not { Joined: { } joined, LeadId: { } leadId }) return null;
        // By what it is linked to: what its agent says of itself moves that (FollowSession, CheckJoinsAsync).
        RejoinPane? Linked(string paneId, SavedConversation was) => PaneById(paneId) is { } pane && _paneTeams.GetValueOrDefault(paneId) is { } team
            ? AsItIs(pane) with { Conversation = LinkedElsewhere(was, pane, team) ?? was, Typed = team.LeadId is null && !LeadTells(team) && LeadTyped(pane, team) } : null;
        return TeamRejoin.Ended(joined.Lead, joined.Child, Linked(leadId, joined.Lead), ofLead ? null : Linked(childId, joined.Child), [.. AllPanes.Select(AsItIs)]);
    }

    /// <summary>The conversation a pane is linked to, by its team, by its own record or by the word of an OpenCode lead's plugin or a Claude Code lead's hooks, that is not <paramref name="was"/>; null when there is none.</summary>
    private SavedConversation? LinkedElsewhere(SavedConversation was, SessionPane pane, PaneTeam team) =>
        // Where the plugin or the hooks tell of it, the pane's own link says nothing: it does not follow the user.
        (team.OpenCode is { Tells: true } link ? [ConversationOf(pane, team).Told(link, link.Session)] : HookedIn(team) is { } hooked ? [ConversationOf(pane, team).Told(team.Carrier, hooked)] : new[] { ConversationOf(pane, team), SavedConversation.Of(pane.Descriptor, team.Tool, IsGuess(pane) ? null : pane.Descriptor.SessionId), ConversationOf(pane, team) with { SessionId = team.OpenCode?.Session } })
            .FirstOrDefault(now => now.SessionId is not null && TeamRejoin.Moved(was, new(pane.Descriptor.Id, now, pane.IsRunning, Tells: false)));

    private void EndMovedJoins()
    {
        foreach (var (childId, child) in _paneTeams.Where(entry => entry.Value.Joined is not null).ToArray())
            if (JoinEnded(childId, child) is { } reason) EndJoin(childId, child, reason);
    }

    /// <summary>The two are no team any more. The record stays as it was while they were, so that they can be one again in the same conversations.</summary>
    private void EndJoin(string childId, PaneTeam child, string reason)
    {
        if (child is not { Joined: { } joined, LeadId: { } leadId, Turns: { } turns } || !_paneTeams.Remove(childId, out var removed)) return;
        removed.TokenLifetime.Cancel();
        LeaveAnyWaits(childId, child, reason);
        // A request that waits for its Enter is not sent now (SendReservedAsync).
        child.SendingRequest = null;
        _orphans[childId] = (leadId, child.Role ?? "");
        ForgetStartAtWork(childId, child);
        _notJoined[childId] = new(reason, reason, null);
        Diagnostics.Log($"teams: {childId} is no longer joined to {leadId}: {reason}");
        if (PaneById(childId) is { } pane)
        {
            if (!RecordsHeld && pane.Descriptor.Team is { } record && record.Now(joined.Lead, joined.Child, turns) is var last && !ReferenceEquals(last, record))
            {
                pane.KeepTeam(last);
                _ = _saveLayout.SaveNowAsync();
            }
            ShowTeamBadges(pane);
        }
        if (PaneById(leadId) is { } lead)
        {
            _comms.Add(leadId, CommsKind.NotJoined, childId, child.Role ?? "", TeamRejoin.NotJoinedWords(child.Role ?? "", reason, was: true));
            ShowTeamBadges(lead);
        }
        RefreshTeamMarks();
        QueueCommsRefresh();
        QueueJoins();
    }

    /// <summary>One left at work on a request goes on with it unseen: its record would have that interrupted, so it is joined again only after its next start.</summary>
    private void ForgetStartAtWork(string childId, PaneTeam child)
    {
        if (child.Turns?.Turns.Any(turn => turn.Status is TurnStatus.Working or TurnStatus.Blocked) == true) _teamStarts.Remove(childId);
    }

    private static TeamRefusal LeadUnknown() =>
        new(TeamRefusal.Unavailable, "SicTerm cannot tell which conversation this pane is in now, and the sub-agent was started in another run of it. Nothing was done.");

    /// <summary>
    /// Before a lead's call: Codex and Antigravity say nothing when they go on to another conversation, so what they left is looked at again after each
    /// line the user submitted, in the lead and in a sub-agent. A join that ended is then ended before the call is answered.
    /// So it is for a lead with tasks and no such sub-agent: they stay behind in the conversation they were noted in.
    /// </summary>
    /// <param name="target">The sub-agent the call names; null for one that names none.</param>
    /// <param name="notes">The call may note the lead's first tasks, which are to be those of the conversation it is in now.</param>
    /// <exception cref="TeamRefusal">Which conversation the lead or the sub-agent is in cannot be told, and the call is on a sub-agent joined again.</exception>
    private async Task<bool> CheckJoinsAsync(string leadId, string? target, CancellationToken stop, bool notes = false)
    {
        var joined = _paneTeams.Where(entry => entry.Value.LeadId == leadId && entry.Value.Joined is not null).ToArray();
        if (PaneById(leadId) is not { } lead || _paneTeams.GetValueOrDefault(leadId) is not { } team) return true;
        // Which conversation a lead on another host is in is not found here (LeadSession.Current): no call waits on that for the tasks alone.
        var tasks = team.LeadId is null && lead.Descriptor.Host is null && (notes || lead.Descriptor.Tasks is { Tasks.Count: > 0 });
        if (joined.Length == 0 && !tasks) return true;
        var run = lead.CurrentRunKey;
        bool Named(string childId) => TeamIds.TryParsePane(target, lead.Descriptor.RunsOn, out _, out var named) && named == childId;
        if (team.Tool is "codex" or "agy")
        {
            LeadPlace? Unchecked() => _paneTeams.GetValueOrDefault(leadId) == team && lead.IsCurrentRun(run) && SubmittedSince(leadId, team.LaunchedAt) is { } submitted && team.JoinCheckedAt != submitted
                ? new(submitted, team.Conversation, team.Conversation.SessionId, lead.Descriptor.SessionId) : null;
            var known = await team.LeadLook.AskAsync(Unchecked, () => LeadConversationAsync(lead, team), (place, now) =>
            {
                team.JoinCheckedAt = place.Submitted;
                if (string.Equals(now, place.Session ?? place.Linked, StringComparison.OrdinalIgnoreCase)) return;
                team.Conversation = team.Conversation.Observe(now);
                LeadSessionChanged(leadId);
                QueueTeamNote(leadId);
            }, tasksOnly: joined.Length == 0).WaitAsync(stop);
            if (_paneTeams.GetValueOrDefault(leadId) != team || !lead.IsCurrentRun(run)) return true;
            if (!known && joined.Any(entry => Named(entry.Key))) throw LeadUnknown();
        }
        else if (joined.Any(entry => Named(entry.Key)) && team.OpenCode is { Tells: true } link)
        {
            // SicTerm's plugin says it, after each line the user submitted and after a connection that ended anew.
            bool Known() => link.SessionSince(SubmittedSince(leadId, team.LaunchedAt)) is not null;
            for (var looks = 1; looks < LeadLook.Tries && !Known(); looks++) await Task.Delay(LeadLook.Between, stop);
            if (_paneTeams.GetValueOrDefault(leadId) != team || !lead.IsCurrentRun(run)) return true;
            if (!Known()) throw LeadUnknown();
        }
        foreach (var (childId, child) in joined)
        {
            var its = child.Joined!.Value.Child;
            if (PaneById(childId) is not { } pane || SubmittedSince(childId, child.LaunchedAt) is not { } at || child.JoinCheckedAt == at) continue;
            var stamp = pane.CurrentStamp;
            string? now = null;
            for (var looks = 0; looks < (Named(childId) ? 6 : 1) && now is null; looks++)
            {
                if (looks > 0) await Task.Delay(500, stop);
                now = await ChildConversationAsync(pane, its, child.LaunchedAt);
            }
            if (_paneTeams.GetValueOrDefault(childId) != child || !pane.IsCurrentRun(stamp.Run)) continue;
            // Linked to another conversation meanwhile: what was read may be of the one before, and says nothing of this.
            if (!pane.IsCurrentStamp(stamp)) now = null;
            // It is in that conversation until the user submits something else there.
            if (string.Equals(now, its.SessionId, StringComparison.OrdinalIgnoreCase)) child.JoinCheckedAt = at;
            else if (now is not null) EndJoin(childId, child, "it is in another conversation");
            // While it is the user's its lead does nothing with it, and what a call says of that is no news of where it is.
            else if (Named(childId) && child.Turns!.Control == ChildControl.Lead)
                throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm cannot tell which conversation the sub-agent is in since the user entered a line there. Nothing was done.");
        }
        EndMovedJoins();
        return true;
    }
}
