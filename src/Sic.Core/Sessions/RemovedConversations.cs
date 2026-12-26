using Sic.Core.Agents;
using Sic.Core.State;
using Sic.Core.Hosts;

namespace Sic.Core.Sessions;

/// <summary>
/// Conversations removed in their agent (<see cref="Conversation.RemovedInAgent"/>): how they are named, and what SicTerm forgets
/// of one when it is removed from SicTerm too (<see cref="ConversationCatalog.DeleteRemoved"/>).
/// </summary>
public static class RemovedConversations
{
    /// <summary>Both individual pins and pinned tab layouts protect saved text.</summary>
    public static IReadOnlySet<string> ProtectedKeys(IEnumerable<string> pins, IEnumerable<SavedTab> groups)
    {
        var keys = new HashSet<string>(pins, StringComparer.Ordinal);
        keys.UnionWith(HeldBy(groups));
        return keys;
    }

    /// <summary>Only new, unprotected marks belong to the notice. Keep applies to those marks permanently.</summary>
    public static IReadOnlyList<ConversationCatalog.RemovedEntry> PendingReview(IEnumerable<ConversationCatalog.RemovedEntry> entries, IReadOnlySet<string> pins) =>
        entries.Where(entry => entry.NeedsReview && !pins.Contains(entry.Key)).ToList();

    /// <summary>The short mark a row and its detail carry: "Removed in Claude Code".</summary>
    public static string Label(string agentName) => "Removed in " + agentName;

    /// <summary>
    /// What the confirmation says before one or more marked conversations are deleted from SicTerm: the count, that their stored
    /// text goes with them, and that nothing else changes.
    /// </summary>
    public static string ConfirmText(int count) => (count == 1
        ? "This permanently deletes the saved conversation and its stored text from SicTerm."
        : "This permanently deletes " + count + " saved conversations and their stored text from SicTerm.")
        + " Search no longer finds " + (count == 1 ? "it" : "them") + ". The agents' own histories, open tabs and other conversations are not changed.";

    /// <summary>
    /// What a saved pane's page says in the transcript's place when the catalog has no conversation for it; "" where a link would bring
    /// none: a terminal, a new session nothing has been saved in, a conversation missing from its history, and an agent SicTerm no longer
    /// has (none of <paramref name="agents"/>), whose conversations are cleared (<see cref="ConversationCatalog.ClearRemovedAgent"/>).
    /// </summary>
    public static string NoTranscriptText(SavedPane pane, bool historyMissing, IEnumerable<AgentDefinition> agents) =>
        pane.AgentId == "shell" || pane.Unsaved || historyMissing || !agents.Any(agent => agent.Id == pane.AgentId) ? ""
            : "The saved transcript appears here once the pane is linked to a conversation. Restoring this pane never starts an agent.";

    /// <summary>
    /// The scan of <paramref name="agent"/>'s history as a refresh makes it (<see cref="HistoryIndexer"/>), with a transcript taken as
    /// read when the catalog holds its import fingerprint (<paramref name="fingerprints"/>): one there that the catalog has not read
    /// (put back since the last refresh, say) leaves the scan incomplete. An agent whose history SicTerm does not read is Unavailable.
    /// </summary>
    public static HistoryScan ScanOf(AgentDefinition agent, IReadOnlyDictionary<string, string> fingerprints) => HistoryScan.Elsewhere(agent) ?? agent switch
    {
        { ToolId: "grok" } => GrokHistoryReader.Scan(agent),
        { ToolId: "agy" } => AgyHistoryReader.Scan(agent),
        { ToolId: "opencode" } => OpenCodeHistoryReader.Scan(agent),
        { ToolId: "claude" or "codex" } => TranscriptScan.Scan(agent, path => IdentityNow(agent, path, fingerprints), live: true),
        _ => HistoryScan.Unavailable("SicTerm does not read this agent's history.")
    };

    /// <summary>
    /// The session inside the transcript at <paramref name="path"/> as it is on disk now, for the confirmation's scan: only for a file
    /// the catalog has read and that has not changed since (its fingerprint still matches), and read from the file itself (the id
    /// inside it, never its name). Null for one not read, changed, unreadable or without a supported id, which leaves the scan incomplete.
    /// </summary>
    private static string? IdentityNow(AgentDefinition agent, string path, IReadOnlyDictionary<string, string> fingerprints)
    {
        if (!fingerprints.TryGetValue(agent.Id + "|" + path, out var recorded)) return null;
        try { return HistoryIndexer.FingerprintMatches(recorded, path) ? TranscriptReader.ReadSessionId(agent, path) : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>
    /// Whether a conversation marked removed is still gone from its agent's history now, for <see cref="ConversationCatalog.DeleteRemoved"/>
    /// to ask right before it deletes: each of <paramref name="agents"/>, one per agent and home (the homes the conversations were
    /// read from), is scanned once, here, before the delete takes the catalog's write lock. Only a complete scan of the conversation's
    /// own home that does not hold it says gone; anything else (no agent and home given for it, a scan that could not finish, the
    /// conversation back on disk) keeps it.
    /// </summary>
    /// <param name="elsewhere">Scans the home of an agent on another host; without it such a home is not scanned, and what was read from it is kept.</param>
    public static Func<Conversation, bool> StillGone(IEnumerable<AgentDefinition> agents, ConversationCatalog catalog, Func<AgentDefinition, IReadOnlyDictionary<string, string>, HistoryScan>? elsewhere = null)
    {
        var fingerprints = catalog.Fingerprints();
        var scans = new Dictionary<(string Agent, string Home), HistoryScan>();
        foreach (var agent in agents)
            if (ConversationCatalog.FolderKey(agent.HistoryKey) is { } home && !scans.ContainsKey((agent.Id, home))) scans[(agent.Id, home)] = agent.Host is not null && elsewhere is not null ? elsewhere(agent, fingerprints) : ScanOf(agent, fingerprints);
        return conversation => ConversationCatalog.FolderKey(conversation.HistoryDirectory) is { } home && scans.TryGetValue((conversation.AgentId, home), out var scan)
            && scan.IsComplete && !scan.Holds(conversation.SessionId, conversation.SourcePath);
    }

    /// <summary>
    /// The agents to scan for <paramref name="conversations"/>: each one's agent as <paramref name="defined"/> (Settings → Agents),
    /// at the home the conversation was read from, once per agent and home. A conversation of an agent not defined, or whose home is a malformed
    /// key and so on no host, is not scanned, and so kept.
    /// </summary>
    public static IReadOnlyList<AgentDefinition> HomesOf(IEnumerable<Conversation> conversations, IEnumerable<AgentDefinition> defined)
    {
        var byId = defined.GroupBy(agent => agent.Id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        return conversations.Where(conversation => !string.IsNullOrWhiteSpace(conversation.HistoryDirectory) && byId.ContainsKey(conversation.AgentId))
            .Select(conversation => HomeOf(byId[conversation.AgentId], conversation.HistoryDirectory)).OfType<AgentDefinition>()
            .DistinctBy(agent => (agent.Id, ConversationCatalog.FolderKey(agent.HistoryKey))).ToList();
    }

    /// <summary>The agent at the home a conversation was read from, on that home's own host, whatever host the agent is set to now; null for a malformed key.</summary>
    private static AgentDefinition? HomeOf(AgentDefinition agent, string home) =>
        HostPath.TrySplit(home, out var host, out var path) ? agent with { Host = host, HistoryDirectory = path } : null;

    /// <summary>
    /// Remove from SicTerm, once the question was answered: deletes each of <paramref name="entries"/> (taken when the question was
    /// asked) that still carries the same mark and that its agent's history, scanned again now at its own home, still lacks
    /// (<see cref="StillGone"/>). Anything changed or back since is kept and named in <see cref="ConversationCatalog.Removal.Kept"/>.
    /// </summary>
    /// <param name="hosts">Asks the hosts of conversations from elsewhere, over the connections there are.</param>
    public static ConversationCatalog.Removal Remove(ConversationCatalog catalog, IReadOnlyCollection<ConversationCatalog.RemovedEntry> entries, IEnumerable<AgentDefinition> defined,
        Func<string, bool>? pinned = null, object? removalGate = null, HostHistory? hosts = null)
    {
        if (entries.Count == 0) return ConversationCatalog.Removal.None;
        var records = catalog.Find(entries.Select(entry => entry.Key).ToList());
        var gone = StillGone(HomesOf(records, defined), catalog, hosts is null ? null : (agent, fingerprints) => hosts.Verify(agent, records, fingerprints));
        return catalog.DeleteRemoved(entries, record => pinned?.Invoke(record.Key) != true && gone(record), removalGate);
    }

    /// <summary>
    /// What a removal tells when some of the conversations asked for were kept: they changed or came back in their agent after the
    /// question was asked. Null when every one was deleted.
    /// </summary>
    public static string? KeptText(int kept) => kept switch
    {
        <= 0 => null,
        1 => "One conversation was not removed from SicTerm: it changed or came back in its agent after the question was asked.",
        _ => kept + " conversations were not removed from SicTerm: they changed or came back in their agents after the question was asked."
    };

    /// <summary>
    /// The pinned group to open for <paramref name="row"/>, which a Sessions row may have held since before a change: the group under
    /// its id in <paramref name="groups"/> (the preferences' own), else the row's, brought in line with the conversations the catalog
    /// records as removed from SicTerm (<paramref name="deletedKeys"/>, <see cref="ConversationCatalog.DeletedKeys"/>), so no pane opens
    /// unsaved, or undeleted, under a removed conversation's id (<see cref="KeepDeletions"/>).
    /// </summary>
    /// <param name="open">Every open pane.</param>
    /// <param name="toolOf">The tool an agent starts, by the agent's id.</param>
    /// <param name="subAgent">The open pane that has a sub-agent of that very group (<see cref="TabGroups.OpenSubAgent"/>), which is gone to instead; null when none has.</param>
    public static SavedTab GroupToOpen(IEnumerable<SavedTab> groups, SavedTab row, Func<IEnumerable<string>, IReadOnlySet<string>> deletedKeys, IEnumerable<SavedPane> open, Func<string, string> toolOf,
        out SavedPane? subAgent)
    {
        var group = GroupToOpen(groups, row, deletedKeys);
        subAgent = TabGroups.OpenSubAgent(group, open, toolOf);
        return group;
    }

    /// <summary>The group alone.</summary>
    internal static SavedTab GroupToOpen(IEnumerable<SavedTab> groups, SavedTab row, Func<IEnumerable<string>, IReadOnlySet<string>> deletedKeys)
    {
        var group = TabGroups.Find(groups, row.Id) ?? row;
        var held = group.Panes.Where(pane => pane is { SessionId: not null } && pane.AgentId != "shell").Select(pane => Appearance.TabLabels.Key(pane.AgentId, pane.SessionId!)).ToList();
        return held.Count == 0 ? group : KeepDeletions(group, [], deletedKeys(held));
    }

    /// <summary>
    /// A pinned group taken before its tab closed (Pin and close tab), brought in line with what was recorded while it closed: a pane
    /// whose descriptor now (<paramref name="now"/>, by pane id) records its conversation removed from SicTerm, or whose conversation
    /// is among <paramref name="deleted"/>, is recorded so in the group too (<see cref="Deleted"/>, no longer unsaved). Everything else
    /// stays as the tab stood.
    /// </summary>
    public static SavedTab KeepDeletions(SavedTab group, IEnumerable<SavedPane> now, IReadOnlySet<string> deleted)
    {
        var recorded = now.Where(pane => pane.RemovedFromSicTerm).Select(pane => pane.Id).ToHashSet(StringComparer.Ordinal);
        var kept = group with { Panes = group.Panes.Select(pane => recorded.Contains(pane.Id) ? Deleted(pane) : pane).ToList() };
        MarkDeletedInLayouts([kept], deleted);
        return kept;
    }

    /// <summary>
    /// Marks every pane of <paramref name="tabs"/> (pinned tab layouts) that holds one of the <paramref name="deleted"/> conversations
    /// as removed from SicTerm (<see cref="SavedPane.RemovedFromSicTerm"/>), so a layout opened again keeps its Resume off. Returns
    /// whether any changed.
    /// </summary>
    /// <summary>
    /// <paramref name="pane"/> with its conversation recorded as removed from SicTerm, and no longer unsaved: a pane started and
    /// pinned before its first message keeps <see cref="SavedPane.Unsaved"/>, which would otherwise start a new session under the
    /// removed conversation's id (<see cref="FreshStart.Replaces"/>).
    /// </summary>
    public static SavedPane Deleted(SavedPane pane) => pane with { RemovedFromSicTerm = true, Unsaved = false };

    public static bool MarkDeletedInLayouts(IEnumerable<SavedTab> tabs, IReadOnlySet<string> deleted)
    {
        var changed = false;
        foreach (var tab in tabs)
            for (var index = 0; index < tab.Panes.Count; index++)
                if (tab.Panes[index] is { SessionId: { } id } saved && (!saved.RemovedFromSicTerm || saved.Unsaved) && saved.AgentId != "shell" && deleted.Contains(Appearance.TabLabels.Key(saved.AgentId, id)))
                {
                    tab.Panes[index] = Deleted(saved);
                    changed = true;
                }
        return changed;
    }

    /// <summary>
    /// Clears the removed-from-SicTerm record of every pane of <paramref name="tabs"/> (pinned tab layouts, open or closed) whose
    /// conversation is in the catalog again (<paramref name="present"/>, imported since it was dropped or removed), so a closed pinned
    /// tab opened again offers Resume once more, as an open pane does (the reverse of <see cref="MarkDeletedInLayouts"/>). Returns whether any changed.
    /// </summary>
    public static bool RestoreInLayouts(IEnumerable<SavedTab> tabs, IReadOnlySet<string> present)
    {
        var changed = false;
        foreach (var tab in tabs)
            for (var index = 0; index < tab.Panes.Count; index++)
                if (tab.Panes[index] is { SessionId: { } id, RemovedFromSicTerm: true } saved && saved.AgentId != "shell" && present.Contains(Appearance.TabLabels.Key(saved.AgentId, id)))
                {
                    tab.Panes[index] = saved with { RemovedFromSicTerm = false };
                    changed = true;
                }
        return changed;
    }

    /// <summary>The conversations panes of <paramref name="tabs"/> (pinned tab layouts) hold, by key, once each; shells left out.</summary>
    public static IReadOnlySet<string> HeldBy(IEnumerable<SavedTab> tabs) => tabs.SelectMany(tab => tab.Panes)
        .Where(pane => pane is { SessionId: not null } && pane.AgentId != "shell").Select(pane => Appearance.TabLabels.Key(pane.AgentId, pane.SessionId!))
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Forgets SicTerm's own records of the deleted <paramref name="keys"/>: the pin, and the local name, tab color and folder
    /// unless a pane (open or in a pinned tab) still carries the conversation, whose tab they name and color
    /// (<paramref name="heldByPanes"/>). Pinned tabs themselves are the user's layouts and are left whole. With
    /// <paramref name="forgetPins"/> false (a conversation a scan dropped, which was not pinned when it was judged), a conversation
    /// pinned now was pinned after it was dropped: that pin is the person's, and it and the conversation's other records are kept.
    /// Returns whether anything changed.
    /// </summary>
    public static bool ForgetMetadata(AppPreferences preferences, IEnumerable<string> keys, IReadOnlySet<string> heldByPanes, bool forgetPins = true)
    {
        var changed = false;
        foreach (var key in keys)
        {
            if (forgetPins) changed |= preferences.PinnedConversations.Remove(key);
            else if (preferences.PinnedConversations.Contains(key)) continue;
            if (heldByPanes.Contains(key)) continue;
            changed |= preferences.ConversationNames.Remove(key);
            changed |= preferences.ConversationColors.Remove(key);
            changed |= preferences.ConversationFolders.Remove(key);
        }
        return changed;
    }
}
