using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// What is saved of a sub-agent with its pane (<see cref="SavedTeam"/>), and the starts that go by it. The record is on the pane from before its
/// first start, is kept as things stand while its lead has it, and stays on the pane when the lead has closed and after a restart. Every start
/// of a pane that has one, whoever asks for it, is given the limits of the first (<see cref="TeamResume"/>) or is refused with the reason.
/// </summary>
internal sealed partial class MainWindow
{
    // Once SicTerm is to quit, the records stay as they were at that moment: what the agents do as they are asked to exit is no news of theirs.
    private volatile bool _teamRecordsFrozen;

    /// <summary>Why nothing is started then.</summary>
    private const string QuittingText = "SicTerm was asked to quit, so nothing was started.";

    // ---- keeping it ----

    /// <summary>
    /// Brings the record of a sub-agent up to date, or those of a lead's sub-agents, and writes them at once: a reply that was read, a turn or a
    /// conversation is not to wait for the layout to be quiet. Nothing is written when the records say the same already.
    /// </summary>
    private void NoteTeam(string paneId)
    {
        if (NoteTeamRecords(paneId)) _ = _saveLayout.SaveNowAsync();
        if (PaneById(paneId) is { } pane) NoteCommsConversation(pane);
    }

    /// <summary>The same once what is happening now is over: a pane's session changes before what SicTerm knows of its team does.</summary>
    private void QueueTeamNote(string paneId) => DispatcherQueue.TryEnqueue(() => NoteTeam(paneId));

    private bool RecordsHeld => _teamRecordsFrozen || _exitDecided || _closing;

    /// <summary>How often the records were frozen. A send under way at one is called off, also when SicTerm stays open after all: its exit commands may have been typed.</summary>
    private int _recordFreezes;

    private bool SendCalledOff(int freezes) => RecordsHeld || _recordFreezes != freezes;

    /// <summary>
    /// A request that was about to be sent was not sent: it goes from the sub-agent's record too, also when its lead was closed meanwhile and
    /// nothing else of it is followed any more.
    /// </summary>
    private void NoteNotSent(string childId, PaneTeam child)
    {
        child.SendingRequest = null;
        if (_paneTeams.GetValueOrDefault(childId) == child) { NoteTeam(childId); return; }
        if (RecordsHeld || child.Turns is not { } turns || PaneById(childId) is not { Descriptor.Team: { } record } pane) return;
        var now = record.NotSent(turns);
        if (ReferenceEquals(now, record)) return;
        pane.KeepTeam(now);
        _ = _saveLayout.SaveNowAsync();
    }

    private bool NoteTeamRecords(string paneId)
    {
        if (RecordsHeld) return false;
        // One that went on to another conversation than it was joined in takes no record with it.
        foreach (var (childId, child) in _paneTeams.Where(entry => entry.Value.Joined is not null && (entry.Key == paneId || entry.Value.LeadId == paneId)).ToArray())
            if (JoinEnded(childId, child) is { } ended) EndJoin(childId, child, ended);
        var changed = false;
        if (_paneTeams.GetValueOrDefault(paneId) is { LeadId: null } leads) LearnConversation(paneId, leads);
        foreach (var (childId, child) in _paneTeams)
        {
            if (child is not { LeadId: { } leadId, Turns: { } turns } || childId != paneId && leadId != paneId) continue;
            if (PaneById(childId) is not { Descriptor.Team: { } record } pane) continue;
            var lead = PaneById(leadId) is { } leadPane && _paneTeams.GetValueOrDefault(leadId) is { } team
                ? OwnerOf(leadPane, team, child.LeadConversation, ofLaunch: child.LeadLaunch == team.Generation) : null;
            var now = record.Now(lead, ConversationOf(pane, child), turns, child.SendingRequest);
            if (ReferenceEquals(now, record)) continue;
            pane.KeepTeam(now);
            changed = true;
        }
        return changed;
    }

    /// <summary>The pane's conversation as a record names it: none while it is only guessed.</summary>
    private static SavedConversation ConversationOf(SessionPane pane, PaneTeam team) => SavedConversation.Of(pane.Descriptor, team.Tool,
        FindsItsSession(team) ? team.KnownSession : team.LinkGuessed ? null : team.Conversation.SessionId ?? pane.Descriptor.SessionId);

    /// <summary>The lead's conversation a sub-agent is of, as its record names it: the one its results wake, where the lead's carrier tells of any (<see cref="SavedConversation.Told"/>).</summary>
    /// <param name="owner">The one that started it, as far as that is known.</param>
    /// <param name="ofLaunch">Whether this launch of the lead started it.</param>
    private static SavedConversation OwnerOf(SessionPane lead, PaneTeam team, string? owner, bool ofLaunch) => ConversationOf(lead, team).Told(team.Carrier, owner, ofLaunch);

    /// <summary>Whether it is a sub-agent whose session has to be found, since its agent names it itself (<see cref="ChildLink"/>).</summary>
    private static bool FindsItsSession(PaneTeam team) => team.LeadId is not null && ChildLink.NamesItself(team.Tool);

    /// <summary>
    /// Puts a request that is about to be sent in the sub-agent's record and on disk, so that it is known after a restart that it may have
    /// been sent. <see cref="PaneTeam.SendingRequest"/> holds it until its turn has begun, or it is not sent after all.
    /// </summary>
    /// <returns>Whether it is on disk; true for a pane that has no record.</returns>
    private async Task<bool> RecordRequestAsync(string childId, PaneTeam child, TurnExpectation expect)
    {
        if (PaneById(childId) is not { Descriptor.Team: not null }) return true;
        child.SendingRequest = SavedTurn.Sending(child.Turns!.LastTurn + 1, expect, DateTimeOffset.UtcNow);
        if (!NoteTeamRecords(childId)) return false;
        return await SavedTeam.OnDiskAsync(_saveLayout.SaveNowAsync(), RecordLimit);
    }

    // ---- its conversation ----

    /// <summary>
    /// The session that begins with a sub-agent's first request was found, so it is the sub-agent's own: its record names it, and its pane is linked to
    /// it, in place of a guess or of none. Another pane that was linked to it by a guess lets go of it. One whose conversation is known already, which
    /// went on to another on purpose among them, is left as it is.
    /// </summary>
    private void LinkVerified(string childId, PaneTeam child, string session)
    {
        if (_closing || _paneTeams.GetValueOrDefault(childId) != child || PaneById(childId) is not { } pane || child.KnownSession is not null) return;
        child.KnownSession = session;
        pane.Proof.ProvedFromStart(session);
        if (!string.Equals(pane.Descriptor.SessionId, session, StringComparison.OrdinalIgnoreCase))
        {
            if (!HeldFor(pane, session)) LinkInPlace(pane, session);
            else
            {
                // Its record names the session it has; the pane is linked to nobody else's meanwhile.
                Diagnostics.Log($"teams: warning: {childId}'s session is linked to another pane already");
                if (pane.Descriptor.SessionId is not null) Unlink(pane);
            }
        }
        QueueTeamNote(childId);
    }

    /// <summary>The other panes linked to <paramref name="session"/> of the pane's agent, host and history folder.</summary>
    private IEnumerable<SessionPane> OthersWith(SessionPane pane, string session)
    {
        SavedConversation Of(SavedPane saved, string? id) => SavedConversation.Of(saved, ToolOfAgent(saved.AgentId), id);
        var its = Of(pane.Descriptor, session);
        return AllPanes.Where(other => other != pane && Of(other.Descriptor, other.Descriptor.SessionId).Is(its));
    }

    private bool IsGuess(SessionPane pane) => _paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { } team && FindsItsSession(team) ? team.KnownSession is null : ChildLink.IsGuess(pane.Descriptor);

    /// <summary>Whether another pane has the session for certain.</summary>
    private bool HeldFor(SessionPane pane, string session) => OthersWith(pane, session).Any(other => !IsGuess(other));

    /// <summary>Links a pane to its own session, which any other that guessed it lets go of.</summary>
    private void LinkInPlace(SessionPane pane, string session)
    {
        foreach (var other in OthersWith(pane, session).Where(IsGuess).ToArray()) Unlink(other);
        Diagnostics.Log($"teams: {pane.Descriptor.Id} is linked to {session}, which begins with its first request" + (pane.Descriptor.SessionId is { } was ? ", and not to " + was : ""));
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { } team) team.Conversation = new(session);
        pane.UpdateIdentity(pane.Descriptor with { SessionId = session });
        if (HostOf(pane) is { } host) { AdoptIdentity(host, pane, Sic.Core.Appearance.TabLabels.Key(pane.Descriptor.AgentId, session)); RefreshTabStatus(host); PaintTab(host); }
        SaveLayout();
        RefreshConversationRows();
    }

    /// <summary>Takes back a link that was a guess, and wrong.</summary>
    private void Unlink(SessionPane pane)
    {
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { } team) team.Conversation = new();
        pane.UpdateIdentity(pane.Descriptor with { SessionId = null });
        if (HostOf(pane) is { } host) { RefreshTabStatus(host); PaintTab(host); }
        SaveLayout();
    }

    /// <summary>The user chose the pane's conversation: it is known from here on, and a record that names none takes it.</summary>
    private void NameConversation(SessionPane pane)
    {
        if (pane.Descriptor is not { SessionId: { } session, Team: { } record }) return;
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { } team && FindsItsSession(team)) team.KnownSession = session;
        if (RecordsHeld) return;
        pane.KeepTeam(record.Naming(session));
        SaveLayout();
    }

    /// <summary>
    /// Settles which conversation a sub-agent's pane is resumed with, before it is: where its record names none, the session that begins with its first
    /// request is looked for (<see cref="ChildLink.ForResume"/>).
    /// </summary>
    /// <exception cref="TeamRefusal">It is not known, or another pane has the conversation. Nothing is started.</exception>
    private async Task SettleLinkAsync(SessionPane pane)
    {
        var search = ChildLink.MustSearch(pane.Descriptor) ? await FindFirstRequestAsync(pane.Descriptor, pane.Descriptor.Team!) : default;
        SavedPane Settled() => ChildLink.ForResume(pane.Descriptor, search, session => HeldFor(pane, session));
        await FindSubAgentAsync(pane, () => { }, Settled());
        // As things stand after that look.
        var (saved, settled) = (pane.Descriptor, Settled());
        if (settled.Team is { } team && !ReferenceEquals(team, saved.Team))
        {
            pane.KeepTeam(team);
            if (_paneTeams.GetValueOrDefault(saved.Id) is { } child && FindsItsSession(child)) child.KnownSession = settled.SessionId;
        }
        if (settled.SessionId is { } own && !string.Equals(own, saved.SessionId, StringComparison.OrdinalIgnoreCase)) LinkInPlace(pane, own);
        else SaveLayout();
    }

    /// <summary>Looks in the history of <paramref name="pane"/>'s agent for the session that begins with the first request of <paramref name="record"/>'s sub-agent.</summary>
    private async Task<ChildSearch> FindFirstRequestAsync(SavedPane pane, SavedTeam record) =>
        RunsInWsl(pane) ? await TeamHostOf(pane.Host!).FindSessionAsync(record, HostPath.NormalizePosix(pane.HistoryDirectory) ?? pane.HistoryDirectory, _lifetime.Token)
            : await Task.Run(() => TranscriptTail.FindChildSession(record.Child.Tool, pane.HistoryDirectory, record.BriefFolder ?? "", record.Nonce, record.StartedAt));

    /// <summary>How long a send, or a start, waits for its record to be on disk.</summary>
    private static readonly TimeSpan RecordLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// SicTerm is to quit: every record is brought up to date once more, and the layout is on disk before an agent is asked to exit. Asked again,
    /// it changes nothing.
    /// </summary>
    private void FreezeTeamRecords()
    {
        if (_teamRecordsFrozen) { FlushComms(); return; }
        // One still waiting for its save or its Enter is not sent any more (SendReservedAsync). One whose Enter was pressed has its turn, and stays.
        _recordFreezes++;
        foreach (var team in _paneTeams.Values) team.SendingRequest = null;
        foreach (var lead in LeadsWithSubAgents()) NoteTeamRecords(lead);
        // Nor was the first request of one whose process was not begun yet, its first save or its terminal's page still under way.
        foreach (var pane in AllPanes)
            if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { Launching: true, FirstLaunch: var launch } && launch.Hold() && pane.Descriptor.Team is { Problem: null } record)
                pane.KeepTeam(record with { LastTurn = 0, Turns = null });
        _teamRecordsFrozen = true;
        // A team whose sub-agents have closed still has its lines.
        FreezeComms();
        if (!AllPanes.Any(pane => pane.Descriptor.Team is not null)) return;
        SaveLayout();
        FlushState();
    }

    /// <summary>The quit came to nothing: the records follow again.</summary>
    private void ThawTeamRecords()
    {
        if (!_teamRecordsFrozen || _closing || _exitDecided) return;
        _teamRecordsFrozen = false;
        _commsJournal.Thaw();
        foreach (var team in _paneTeams.Values) team.FirstLaunch.Release();
        foreach (var lead in LeadsWithSubAgents()) NoteTeam(lead);
        QueueJoins();
    }

    /// <summary>Windows asked whether its session may end. When SicTerm is still here well after its agents were asked to exit, it did not.</summary>
    private async Task ThawedLaterAsync(Task[] exits)
    {
        try { await Task.WhenAll(exits); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { /* The exit's own path says what went wrong. */ }
        try { await Task.Delay(TimeSpan.FromSeconds(30), _lifetime.Token); }
        catch (OperationCanceledException) { return; }
        ThawTeamRecords();
    }

    private List<string> LeadsWithSubAgents() => [.. _paneTeams.Values.Select(team => team.LeadId).OfType<string>().Distinct(StringComparer.Ordinal)];

    // ---- starting by it ----

    /// <summary>What a sub-agent's pane is started with again; null for a pane without a record, which starts with its agent's own options.</summary>
    /// <exception cref="TeamRefusal">It cannot be given the limits it was started with.</exception>
    private TeamResume? TeamResumeOf(SavedPane saved)
    {
        var resume = TeamResume.Of(saved, _preferences.Agents.FirstOrDefault(agent => agent.Id == saved.AgentId), Profiles, CurrentLayout(), _preferences.AllowYoloMode);
        if (resume is { LeftOut.Count: > 0 }) Diagnostics.Log($"teams: {saved.Id} starts without options no longer in Settings: " + string.Join(", ", resume.LeftOut));
        return resume;
    }

    /// <summary>
    /// Starts a sub-agent's pane again, with the conversation <paramref name="resumeId"/> names or, for null, under the identity the pane has. Its
    /// hooks, status line, variables and, in a distribution, its sandbox's trial are made anew as for a first start; it is given no tools to lead with.
    /// </summary>
    /// <param name="start">Makes the pane's terminal with the launch.</param>
    /// <exception cref="TeamRefusal">It cannot be started with those limits. Nothing was started.</exception>
    private async Task StartTeamPaneAsync(SessionPane pane, TeamResume team, string? resumeId, Func<TerminalLaunchRequest, Task> start)
    {
        var saved = pane.Descriptor;
        var adapter = AgentAdapters.Of(team.Agent);
        var newId = resumeId is null && adapter.AssignsSessionId ? saved.SessionId : null;
        // It names nobody until the sub-agent is joined to its lead again (Join): what its hooks say with it before is let go.
        var token = TeamIds.NewToken();
        _teamStarts[saved.Id] = new(token, DateTimeOffset.UtcNow, team, pane.UserInput.Count);
        Task BeginAsync(TerminalLaunchRequest launch) { PartForStart(pane); return start(launch); }
        if (RunsInWsl(saved))
        {
            var (on, _) = await ConnectWslPaneAsync(pane);
            var place = await team.PrepareAsync(saved, TeamHostOf(saved.Host!), on.Drives, _lifetime.Token);
            await StartInWslAsync(pane, BeginAsync, now => team.OnLinux(saved, now, place.Options, place.Briefs, resumeId, newId, _preferences.ShowUsageLimits ? saved.Id : null),
                adapter.TurnSignal == TurnSignal.StopHook ? new LaunchTeam(saved.Id, token) : null, place.Folder);
            return;
        }
        // Off the UI thread: the folder and the user's status line may be on a slow drive.
        var (leadsTo, (made, light)) = await Task.Run(() => (LocalHostRuntime.Instance.Resolve(saved.WorkingDirectory), MadeForChild(team.Agent, team.Profile.Arguments, saved.WorkingDirectory,
            team.Team.BriefFolder is { } briefs ? TaskFiles.ChildFolder(adapter, _options.DataDirectory, System.IO.Path.GetTempPath(), briefs) : null)));
        var launch = team.OnWindows(saved, leadsTo, AgentDetection.PowerShellPath, resumeId, newId, made, light: light);
        pane.TeamEnvironment = ChildEnvironment(saved.Id, token, team.Agent.ToolId);
        GiveCliPath(pane);
        await BeginAsync(launch);
    }

    /// <summary>
    /// The options SicTerm makes for a sub-agent on this PC at each start: Claude Code's hooks, status line and the rule to read its briefs, and
    /// Antigravity's status line, each with the light theme where its terminal is to be light, and how it is told so; null for a dark one.
    /// </summary>
    /// <param name="profile">Its profile's options, which can set a theme as the agent's own can.</param>
    private (string[] Arguments, LightLaunch? Light) MadeForChild(AgentDefinition agent, IReadOnlyList<string> profile, string folder, string? briefs)
    {
        var light = LightLaunchNoted(agent, folder, profile);
        return agent.ToolId switch
        {
            "claude" => ClaudeChildArguments(agent, folder, briefs, light),
            "agy" when LightLaunch.Compose(light, LimitSettings(agent, folder), json => SettingsArguments(agent, json)) is var (made, told) => (made ?? [], told),
            _ => ([], light)
        };
    }

    /// <summary>Shows on the pane why it was not started, with Start new session here beside it. An ended terminal gives way to the placeholder, which it would cover.</summary>
    private static void ShowTeamRefusal(SessionPane pane, string reason)
    {
        pane.LimitsRefused = reason;
        pane.ReturnToPlaceholder();
        pane.RefreshPreview();
    }

    /// <summary>
    /// The pane has a session of the user's own now (Start new session here): what a lead had it for goes, as when a pane closes, and the
    /// session is an ordinary one, which may lead. Of a pane that was no sub-agent's nothing changes.
    /// </summary>
    private void LeaveTeam(SessionPane pane)
    {
        var id = pane.Descriptor.Id;
        var child = _paneTeams.GetValueOrDefault(id) is { LeadId: not null } its ? its : null;
        pane.TeamEnvironment = null;
        _teamStarts.Remove(id);
        _notJoined.Remove(id);
        if (child?.WorktreeShown is { } tree) NoteWorktreeKept(child.LeadId!, id, child.Role, child.RunsOn, tree, "its pane went on to another session", new(Child: child.LeftConversation));
        if (child is not null)
        {
            _paneTeams.Remove(id);
            child.TokenLifetime.Cancel();
        }
        if (_orphans.Remove(id) || child is not null) CloseMembership(id);
        ShowTeamBadges(pane);
        if (child?.LeadId is { } leadId && PaneById(leadId) is { } lead) ShowTeamBadges(lead);
        RefreshTeamMarks();
        QueueCommsRefresh();
    }

    /// <summary>The pane is no member of a team any more. A team's lines go with the last of its panes, its lead or a sub-agent, those its lead left behind included (<see cref="TeamMembership"/>), and from disk too, but for a quit.</summary>
    private void CloseMembership(string paneId)
    {
        foreach (var closed in _teamMembers.Close(paneId))
        {
            ShowKeptWorktrees(closed.LeadId);
            _comms.Forget(closed.LeadId, closed.Members);
            _commsUnseen.Remove(closed.LeadId);
            // A quit closes every pane, and what was said is there again at the next launch.
            if (!RecordsHeld) _commsJournal.Delete(closed.LeadId);
        }
    }
}
