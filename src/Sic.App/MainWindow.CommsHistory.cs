using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// Team Comms across a restart or a crash: <see cref="TeamCommsJournal"/> has each team's lines on disk, without the keys, tokens and passwords found in them, and the launch puts back those of the teams
/// whose panes are back. The file of a team goes with the last of its panes, but never by a quit, and the lines of a conversation go when that is deleted from SicTerm.
/// </summary>
internal sealed partial class MainWindow
{
    private TeamCommsStore _commsStore = null!;
    private TeamCommsJournal _commsJournal = null!;

    private void StartCommsHistory()
    {
        _commsStore = new(_options.DataDirectory);
        _commsJournal = new(_commsStore, log: words => Diagnostics.Log("team comms: " + words)) { Deleted = _catalog.DeletedKeys };
        _comms.Recorded += KeepComms;
    }

    /// <summary>A line was added: it goes to the journal, unless its team has closed meanwhile, whose file would be back by it.</summary>
    private void KeepComms(string leadId, CommsEntry entry, string whole)
    {
        if (!_teamMembers.Retains(leadId) && PaneById(leadId) is not { Closing: false }) return;
        var open = _teamMembers.OpenMembersOf(leadId);
        var agents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in open.Append(leadId).Append(entry.ChildId))
            if ((_commsAgents.GetValueOrDefault(id) ?? PaneById(id)?.Descriptor.AgentId) is { } agent) agents[id] = agent;
        _commsJournal.Record(leadId, entry, whole, open, agents, ConversationOfLead(leadId), entry.ChildId == leadId ? null : ConversationOfChild(entry.ChildId));
    }

    /// <summary>
    /// The conversation a lead's pane is in, as the catalog names it: what its carrier told of, or, where that never tells, the one the pane is linked to. Null while it is not known, as for a fresh lead whose agent has yet
    /// to name its conversation: what is said until then is noted once it has (<see cref="NoteCommsConversation"/>).
    /// </summary>
    private string? ConversationOfLead(string leadId)
    {
        if (PaneById(leadId) is not { } pane) return null;
        if (_paneTeams.GetValueOrDefault(leadId) is not { } team) return pane.ConversationKey;
        if (team.Transfer is { IsPending: true }) return null;
        return ConversationOf(pane, team).Told(team.Carrier, LeadIsIn(leadId)).SessionId is { } session ? Sic.Core.Appearance.TabLabels.Key(pane.Descriptor.AgentId, session) : null;
    }

    /// <summary>
    /// The conversation a lead's call came from, as the catalog names it (<see cref="LeadCall.Caller"/>): one that Codex names runs on in its own while the pane shows another. Null while it is not known, and for a call without
    /// a name to a fresh lead whose agent has yet to name its conversation: until then the word is of the one before.
    /// </summary>
    private string? ConversationOfCall(LeadCall call)
    {
        if (PaneById(call.Lead) is not { } pane || _paneTeams.GetValueOrDefault(call.Lead) is not { } team || call.Named is null && team.Transfer is { IsPending: true }) return null;
        return SavedConversation.Of(pane.Descriptor, team.Tool, call.Caller(LeadIsIn(call.Lead))).SessionId is { } session ? Sic.Core.Appearance.TabLabels.Key(pane.Descriptor.AgentId, session) : null;
    }

    /// <summary>What a lead's call has Team Comms say of <paramref name="child"/>: in the conversation that called, and in the sub-agent's own, also once its pane is closed.</summary>
    private CommsSaidIn SaidIn(LeadCall call, PaneTeam? child = null) => new(ConversationOfCall(call), child?.LeftConversation);

    /// <summary>
    /// The conversation a pane counts as in where nothing is certain: the one known to be a sub-agent's own, else the one the pane is linked to, else the one a sub-agent's record names, whose pane is not linked to it
    /// while another is.
    /// </summary>
    private string? LikelyConversationOf(SessionPane pane) =>
        (_paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.KnownSession ?? pane.Descriptor.SessionId ?? (pane.Descriptor.Team is { Problem: null } record ? record.Child.SessionId : null)) is { } session
            && pane.Descriptor.AgentId != "shell" ? Sic.Core.Appearance.TabLabels.Key(pane.Descriptor.AgentId, session) : null;

    /// <summary>
    /// Notes the conversation of a lead or a sub-agent on its lines that have none yet, so that they go when it is deleted, however its pane stands by then.
    /// </summary>
    /// <param name="leaves">The pane closes or goes on to another conversation: where nothing is certain, the likely one counts (<see cref="LikelyConversationOf"/>), as it does while the pane is open (<see cref="PurgeComms"/>).</param>
    private void NoteCommsConversation(SessionPane pane, bool leaves = false)
    {
        var id = pane.Descriptor.Id;
        if (RecordsHeld || _teamMembers.TeamOf(id) is not { } leadId) return;
        if ((id == leadId ? ConversationOfLead(id) : ConversationOfChild(id)) is { } known) _commsJournal.Learn(leadId, id, known);
        else if (leaves && LikelyConversationOf(pane) is { } likely) _commsJournal.Learn(leadId, id, likely);
    }

    /// <summary>
    /// Once the layout's panes are back: the lines of each lead that has a pane, or a sub-agent with one, as SicTerm had them when it was closed. They count as read. A sub-agent is its lead's again only
    /// once it is joined (MainWindow.TeamRejoin.cs); until then it is one that is not, as it is when its lead has closed. No file that cannot be read keeps SicTerm from starting.
    /// A line of a conversation that was deleted may still be in a file, where its purge could not be done until SicTerm closed: the catalog is asked before any line is shown, and what it has as deleted goes from the files now.
    /// </summary>
    private void RestoreCommsHistory()
    {
        try
        {
            var panes = AllPanes.ToList();
            var children = panes.Where(pane => pane.Descriptor.Team is { Problem: null }).ToLookup(pane => pane.Descriptor.Team!.LeadPaneId, StringComparer.Ordinal);
            var leads = panes.Select(pane => pane.Descriptor.Id).Concat(children.Select(team => team.Key)).Distinct(StringComparer.Ordinal).ToList();
            // Most panes never led: one look at the folder, and not one for each.
            var kept = _commsStore.LeadsAtOnce();
            var files = leads.Where(lead => kept?.Contains(lead) != false).Select(lead => (Lead: lead, Load: _commsStore.Load(lead))).ToList();
            // A line that notes no conversation is of the one its pane is linked to.
            var linked = panes.Select(pane => (pane.Descriptor.Id, Key: LikelyConversationOf(pane))).Where(pane => pane.Key is not null).ToList();
            IReadOnlySet<string> deleted = new HashSet<string>();
            try { if (files.Any(file => file.Load.Saved is not null)) deleted = _catalog.DeletedKeys(files.SelectMany(file => file.Load.Saved?.Conversations() ?? deleted).Concat(linked.Select(pane => pane.Key!))); }
            // Not known to be there still, no line is shown, and none is written over.
            catch (Exception exception) when (exception is not OutOfMemoryException) { foreach (var (lead, _) in files) _commsJournal.LeaveAlone(lead); throw; }
            var without = linked.Where(pane => deleted.Contains(pane.Key!)).Select(pane => pane.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var (lead, load) in files) RestoreComms(lead, load, deleted, without, [.. children[lead]]);
            if (deleted.Count > 0) _commsJournal.Purge(deleted, without);
            _commsJournal.PurgeEarlier();
            _commsJournal.Prune(leads);
            QueueCommsRefresh();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("team comms: not restored: " + exception.GetType().Name + ": " + exception.Message); }
    }

    /// <param name="deleted">The conversations that are deleted from SicTerm, and with <paramref name="without"/> the panes linked to one: what is of them is not shown, and goes from the file with the purge that follows.</param>
    private void RestoreComms(string leadId, CommsLoad load, IReadOnlySet<string> deleted, IReadOnlySet<string> without, IReadOnlyList<SessionPane> children)
    {
        var (file, saved) = load;
        if (file is CommsFile.Locked or CommsFile.NotOurs) _commsJournal.LeaveAlone(leadId);
        if (file is not (CommsFile.None or CommsFile.Read)) Diagnostics.Log($"team comms: the file of {leadId} was not read: {file}");
        // One without a line is no team's yet.
        if (saved?.Without(deleted, without).ToEntries() is not { Count: > 0 } entries) return;
        // In the order they started; one the file does not name yet comes last.
        var open = children.Select(pane => pane.Descriptor.Id).ToList();
        _commsJournal.Restore(saved, open);
        _comms.Restore(leadId, entries);
        if (!_comms.Has(leadId)) return;
        foreach (var (id, agent) in saved.Agents) _commsAgents.TryAdd(id, agent);
        var lead = PaneById(leadId);
        foreach (var pane in lead is null ? children : children.Append(lead)) _commsAgents[pane.Descriptor.Id] = pane.Descriptor.AgentId;
        _teamMembers.Restore(leadId, lead is not null, saved.Members.Where(open.Contains).Union(open, StringComparer.Ordinal));
        foreach (var pane in children)
            if (!_paneTeams.ContainsKey(pane.Descriptor.Id)) _orphans[pane.Descriptor.Id] = (leadId, pane.Descriptor.Team!.Role);
    }

    /// <summary>Conversations were deleted from SicTerm: their lines go from disk, in a quit too. What the Team page shows stays until SicTerm closes, as the other cards of a deleted conversation do.</summary>
    private void PurgeComms(IReadOnlySet<string> conversations) =>
        _commsJournal.Purge(conversations, AllPanes.Where(pane => LikelyConversationOf(pane) is { } key && conversations.Contains(key)).Select(pane => pane.Descriptor.Id));

    /// <summary>SicTerm is to quit: every line until now is on disk before an agent is asked to exit, and what the agents do then is no news.</summary>
    private void FreezeComms()
    {
        _commsJournal.Freeze();
        FlushComms();
    }

    private void FlushComms() => _commsJournal.Flush();
}
