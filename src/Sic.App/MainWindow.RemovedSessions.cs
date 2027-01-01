using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.State;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

/// <summary>
/// A complete scan drops ordinary unpinned losses. Pinned conversations and those held for review stay
/// searchable with Resume off. Only explicit confirmation followed by a fresh check can delete a marked copy.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The note in the selected conversation's detail while it is removed in its agent.</summary>
    private TextBlock _previewRemoved = null!;
    /// <summary>Remove from SicTerm, in Resume's place in the detail of a conversation removed in its agent.</summary>
    private Button _previewRemove = null!;
    /// <summary>The detail's Resume in split, off for a conversation removed in its agent.</summary>
    private MenuFlyoutItem _previewResumeSplit = null!;

    /// <summary>The removal question while it is up: the dialog and the text it shows; for verification.</summary>
    private sealed record RemoveQuestionView(ContentDialog Dialog, TextBlock Text);
    private RemoveQuestionView? _removeQuestion;

    /// <summary>
    /// The lock a refresh holds while it judges an agent's scan and commits it (<see cref="HistoryIndexer.RemovalGate"/>). The pins
    /// are changed under it (<see cref="ChangePins"/>), and the pins and switches the refresh reads are taken under it
    /// (<see cref="NoteRemovalState"/>): a pin, or an agent switched off, is either seen by the scan or comes after its commit.
    /// </summary>
    private readonly object _removalGate = new();

    /// <summary>
    /// The pinned conversations, and the agents switched on, as they stood at the last change (<see cref="NoteRemovalState"/>), for
    /// the refresh's own thread (<see cref="HistoryIndexer.Pinned"/>, <see cref="HistoryIndexer.AgentEnabled"/>): replaced whole, never
    /// changed in place.
    /// </summary>
    private volatile IReadOnlySet<string> _pinnedNow = new HashSet<string>(StringComparer.Ordinal);
    private volatile IReadOnlySet<string> _agentsOnNow = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Takes the pins and the agents switched on as they stand now, under the removal gate; every save of the preferences calls this.</summary>
    private void NoteRemovalState()
    {
        lock (_removalGate)
        {
            _pinnedNow = RemovedConversations.ProtectedKeys(_preferences.PinnedConversations, _preferences.TabGroups);
            _agentsOnNow = _preferences.Agents.Where(agent => agent.IsOn).Select(agent => agent.Id).ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>Changes the pins under the removal gate and takes them at once, so no scan commits between the change and its being seen.</summary>
    private void ChangePins(Action<HashSet<string>> change)
    {
        lock (_removalGate)
        {
            change(_preferences.PinnedConversations);
            NoteRemovalState();
        }
    }

    /// <summary>Whether a conversation is pinned, as of the last change to the pins; safe from any thread.</summary>
    private bool PinnedNow(string key) => _pinnedNow.Contains(key);

    /// <summary>Whether an agent is switched on, as of the last change; safe from any thread.</summary>
    private bool AgentOnNow(string id) => _agentsOnNow.Contains(id);

    /// <summary>
    /// An indexer for this window's catalog that judges by the window's pins and switches under its removal gate, and tells the
    /// window each drop once it is committed (<see cref="DrainDropped"/>).
    /// </summary>
    private HistoryIndexer CreateIndexer() => new(_catalog)
    {
        Pinned = PinnedNow, AgentEnabled = AgentOnNow, RemovalGate = _removalGate, RemovalsClosed = () => _removals.Closed, Hosts = _hostHistory,
        DroppedCommitted = keys =>
        {
            foreach (var key in keys) _droppedCommitted.Enqueue(key);
            // Never once the close has begun: it follows them itself before the layout is written, and the next launch any after.
            DispatcherQueue.TryEnqueue(() => { if (!_closing) DrainDropped(); });
        }
    };

    /// <summary>Conversations a scan dropped and committed, not yet followed through on the window's thread.</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _droppedCommitted = new();

    /// <summary>
    /// Follows through on every drop committed so far (<see cref="ForgetDeleted"/>), on the window's thread: also run right after a
    /// refresh returns and before the close writes the layout, so none waits on the queue. Pins taken since a drop are kept.
    /// </summary>
    private void DrainDropped()
    {
        var keys = new List<string>();
        while (_droppedCommitted.TryDequeue(out var key)) keys.Add(key);
        if (keys.Count > 0) ForgetDeleted(keys.Distinct(StringComparer.Ordinal).ToList(), dropped: true);
    }

    /// <summary>
    /// Records in every pane, open or in a pinned tab layout, the conversations the catalog holds as deleted (deleted_conversations)
    /// that the pane does not record yet: a drop committed while a refresh was cancelled, or after the last layout was written, is
    /// never lost. Run at each refresh (the first at launch included) and before the close writes the layout.
    /// </summary>
    private async Task ReconcileDeletedAsync(bool closing = false)
    {
        var unrecorded = AllPanes.Where(pane => !pane.Descriptor.RemovedFromSicTerm).Select(pane => pane.ConversationKey).OfType<string>()
            .Concat(_preferences.TabGroups.SelectMany(group => group.Panes).Where(pane => pane is { SessionId: not null, RemovedFromSicTerm: false } && pane.AgentId != "shell")
                .Select(pane => TabLabels.Key(pane.AgentId, pane.SessionId!)))
            .Distinct(StringComparer.Ordinal).ToList();
        if (unrecorded.Count == 0) return;
        var deleted = await Task.Run(() => _catalog.DeletedKeys(unrecorded));
        // A refresh's reconcile that finds the close begun leaves it to the close's own.
        if (_closing && !closing) return;
        if (deleted.Count > 0) ForgetDeleted(deleted.ToList(), dropped: true);
    }
    /// <summary>How many conversations a refresh found newly gone from their agents: the pinned ones marked and the others dropped.</summary>
    private static int RemovedInAgents(IndexResult result) => result.MarkedRemoved + (result.Dropped?.Count ?? 0);

    /// <summary>The muted title and the "Removed in &lt;agent&gt;" line of a conversation row; the agent's tile is left as it is.</summary>
    private void MarkRemovedRow(Conversation conversation, TextBlock title, StackPanel lines)
    {
        if (!conversation.RemovedInAgent) return;
        title.Foreground = _theme.TextTertiary;
        var mark = _theme.Tertiary(RemovedConversations.Label(AgentName(conversation.AgentId)) + " · not resumable");
        ToolTipService.SetToolTip(mark, ResumeSource.RemovedInAgentText);
        lines.Children.Add(mark);
    }

    /// <summary>The detail's actions and note for a conversation removed in its agent, or as usual for any other.</summary>
    private void RefreshRemovedPreview(Conversation conversation, bool running)
    {
        var removed = conversation.RemovedInAgent;
        _previewRemoved.Text = removed ? RemovedConversations.Label(AgentName(conversation.AgentId)) + ". " + ResumeSource.RemovedInAgentText : "";
        _previewRemoved.Visibility = removed ? Visibility.Visible : Visibility.Collapsed;
        // A pane already running it keeps Go to terminal; nothing resumes it otherwise.
        _previewResume.Visibility = removed && !running ? Visibility.Collapsed : Visibility.Visible;
        _previewRemove.Visibility = removed ? Visibility.Visible : Visibility.Collapsed;
        _previewResumeSplit.IsEnabled = !removed;
    }

    /// <summary>
    /// A resume asked of a conversation removed in its agent from Sessions (a double-click, the menu, Resume): nothing opens or starts.
    /// Its row is selected, so its detail says why, and a notice says it too.
    /// </summary>
    private void RefuseRemoved(Conversation conversation)
    {
        var row = _history.Items.OfType<ListViewItem>().FirstOrDefault(item => item.Tag is Conversation listed && listed.Key == conversation.Key);
        if (row is not null && !ReferenceEquals(_history.SelectedItem, row)) _history.SelectedItem = row;
        Notify(InfoBarSeverity.Informational, RemovedConversations.Label(AgentName(conversation.AgentId)), ResumeSource.RemovedInAgentText);
    }

    private StackPanel _removalNotice = null!;
    private TextBlock _removalCount = null!;
    private IReadOnlyList<ConversationCatalog.RemovedEntry> _review = [];

    private StackPanel BuildRemovalNotice()
    {
        _removalNotice = new StackPanel { Visibility = Visibility.Collapsed, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        _removalCount = _theme.Caption("");
        _removalCount.TextWrapping = TextWrapping.Wrap;
        _removalCount.TextTrimming = TextTrimming.None;
        _removalNotice.Children.Add(_removalCount);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var remove = Theme.TextButton("Remove all…", "Remove the listed unpinned copies from SicTerm");
        var keep = Theme.TextButton("Keep", "Keep the saved copies and dismiss this notice");
        remove.Click += async (_, _) => await ReviewRemovedAsync(remove: true);
        keep.Click += async (_, _) => await ReviewRemovedAsync(remove: false);
        actions.Children.Add(remove);
        actions.Children.Add(keep);
        _removalNotice.Children.Add(actions);
        return _removalNotice;
    }

    private void ShowRemovalNotice(IReadOnlyList<ConversationCatalog.RemovedEntry> entries)
    {
        _review = RemovedConversations.PendingReview(entries, _pinnedNow);
        _removalCount.Text = _review.Count == 1 ? "1 conversation was removed in its agent"
            : _review.Count + " conversations were removed in their agents";
        _removalNotice.Visibility = _review.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ReviewRemovedAsync(bool remove)
    {
        var entries = RemovedConversations.PendingReview(_review, _pinnedNow);
        if (entries.Count == 0) return;
        try
        {
            if (remove) await RemoveEntriesAsync(entries, protectPins: true);
            else
            {
                await Task.Run(() => _catalog.KeepRemoved(entries));
                if (!_closing) await SearchAsync();
            }
        }
        catch (Exception exception) { if (!_closing) ShowError(exception.Message); }
    }

    /// <summary>Unpin from Sessions, a pane or a whole tab. Ask only about marks losing their last pin.</summary>
    private async Task<bool> UnpinKeysAsync(IReadOnlyCollection<string> keys, string? groupId = null)
    {
        try
        {
            var records = await Task.Run(() => _catalog.Find(keys));
            var otherPins = groupId is null ? RemovedConversations.HeldBy(_preferences.TabGroups)
                : RemovedConversations.ProtectedKeys(_preferences.PinnedConversations, TabGroups.Remove(_preferences.TabGroups, groupId));
            var entries = records.Where(row => row.RemovedInAgent && !otherPins.Contains(row.Key))
                .Select(row => ConversationCatalog.RemovedEntry.Of(row)!).ToList();
            if (entries.Count > 0 && !await ConfirmRemoveAsync(entries.Count, unpin: true)) return false;
            if (_closing || _removals.Closed) return false;
            ChangePins(pins =>
            {
                if (groupId is null) pins.ExceptWith(keys);
                else _preferences.TabGroups = TabGroups.Remove(_preferences.TabGroups, groupId);
            });
            SavePreferences();
            RefreshPinMarks();
            if (entries.Count > 0 && _removals.Admit(() => RemoveConfirmedAsync(entries, protectPins: true)) is { } removal)
                await removal;
            else await SearchAsync();
            return true;
        }
        catch (Exception exception) { if (!_closing) ShowError(exception.Message); return false; }
    }

    /// <summary>The question asked before conversations removed in their agents are deleted from SicTerm, with the count.</summary>
    private async Task<bool> ConfirmRemoveAsync(int count, bool unpin = false)
    {
        var message = !unpin ? RemovedConversations.ConfirmText(count) : count == 1
            ? "This conversation was already removed in its agent. Unpinning permanently deletes SicTerm’s remaining copy and its stored text."
            : count + " conversations were already removed in their agents. Unpinning permanently deletes their remaining copies and stored text from SicTerm.";
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 440, FontFamily = Theme.Body }.Sized(14);
        var dialog = unpin ? Dialog("Unpin and remove from SicTerm?", text, "Unpin and remove")
            : Dialog(count == 1 ? "Remove from SicTerm?" : "Remove " + count + " conversations from SicTerm?", text, "Remove");
        dialog.DefaultButton = ContentDialogButton.Close;
        _removeQuestion = new RemoveQuestionView(dialog, text);
        dialog.Closed += (_, _) => _removeQuestion = null;
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        catch (Exception) { _removeQuestion = null; return false; }
    }

    /// <summary>Remove from SicTerm, for conversations removed in their agents: asks, then deletes. Returns how many were deleted.</summary>
    private async Task<int> RemoveFromSicTermAsync(IReadOnlyList<string> keys)
    {
        if (keys.Count == 0) return 0;
        try
        {
            // Each conversation with its mark as it stands when the question is asked: a mark that changes while it is open (the
            // conversation found back, or found back and marked again with newer text) no longer matches, and that one is kept.
            var entries = await Task.Run(() => _catalog.Find(keys).Select(ConversationCatalog.RemovedEntry.Of).OfType<ConversationCatalog.RemovedEntry>().ToList());
            if (entries.Count == 0) { await SearchAsync(); return 0; }
            return await RemoveEntriesAsync(entries);
        }
        catch (Exception exception) { if (!_closing) ShowError(exception.Message); return 0; }
    }

    /// <summary>
    /// Asks about <paramref name="entries"/>, taken as the question opens, and deletes them on Remove. The removal is admitted through
    /// <see cref="_removals"/>, which runs removals one after another and keeps them for the close; a question answered once the close
    /// has begun deletes nothing.
    /// </summary>
    private async Task<int> RemoveEntriesAsync(IReadOnlyList<ConversationCatalog.RemovedEntry> entries, bool protectPins = false)
    {
        if (!await ConfirmRemoveAsync(entries.Count)) return 0;
        if (_removals.Admit(() => RemoveConfirmedAsync(entries, protectPins)) is not { } removal) return 0;
        return await removal;
    }

    /// <summary>Every Remove from SicTerm admitted and not yet finished, run one at a time; shut at the close (<see cref="FinishRemovalAsync"/>).</summary>
    private readonly RemovalGate _removals = new();

    /// <summary>
    /// For the close: shuts admission to new removals, then waits for every one admitted, up to ten seconds in all, so the
    /// conversations they delete are unpinned and their names forgotten before the preferences are written for the last time.
    /// Shut under the removal gate, so a refresh judging a scan either committed before (its drops told, for the close to follow
    /// through on) or judges nothing (<see cref="HistoryIndexer.RemovalsClosed"/>): no drop lands after the close's last look.
    /// </summary>
    private async Task FinishRemovalAsync()
    {
        Task<bool> closing;
        lock (_removalGate) closing = _removals.CloseAsync(TimeSpan.FromSeconds(10));
        if (!await closing) Diagnostics.Log("quit: a Remove from SicTerm did not finish within ten seconds");
    }


    /// <summary>
    /// Deletes those of <paramref name="entries"/> still marked as they were when asked about, and still gone from their agents'
    /// histories scanned again now (<see cref="RemovedConversations.Remove"/>), each with its text and search entries; forgets
    /// SicTerm's records of them (<see cref="ForgetDeleted"/>), closing or not; lists again; and says how many were kept for having
    /// changed. A running pane is never touched. Returns how many were deleted.
    /// </summary>
    private async Task<int> RemoveConfirmedAsync(IReadOnlyList<ConversationCatalog.RemovedEntry> entries, bool protectPins)
    {
        var defined = _preferences.Agents.ToList();
        var removal = await Task.Run(() => RemovedConversations.Remove(_catalog, entries, defined, protectPins ? PinnedNow : null, _removalGate, _hostHistory));
        _indexer.Forget(removal.ForgottenSources);
        var deleted = removal.Deleted;
        ForgetDeleted(deleted);
        if (_closing) return deleted.Count;
        await SearchAsync();
        if (RemovedConversations.KeptText(removal.Kept.Count) is { } kept) Notify(InfoBarSeverity.Informational, "Not removed from SicTerm", kept);
        if (deleted.Count > 0) UpdateStatus(deleted.Count == 1 ? "1 conversation removed from SicTerm" : deleted.Count + " conversations removed from SicTerm");
        return deleted.Count;
    }

    /// <summary>
    /// What SicTerm keeps of conversations deleted from the catalog, by Remove from SicTerm or by a complete scan that found them gone
    /// unpinned (<paramref name="dropped"/>, <see cref="HistoryIndexer.Pinned"/>): forgets their pins (for a dropped one, unless pinned
    /// since), and their names, colors and folders where no pane carries them (<see cref="RemovedConversations.ForgetMetadata"/>); records them deleted in pinned tab layouts and in the descriptors of
    /// open panes, saved now, closing or not; draws a placeholder that held one again; and lets go of the detail that showed one. A
    /// pane showing a terminal, running or exited, has only its descriptor changed, its terminal, process and status left as they are.
    /// </summary>
    private void ForgetDeleted(IReadOnlyCollection<string> deleted, bool dropped = false)
    {
        if (deleted.Count == 0) return;
        var gone = deleted.ToHashSet(StringComparer.Ordinal);
        _recentCopies.Forget(gone);
        PurgeComms(gone);
        // A pane open or kept in a pinned tab still carries its conversation's name, color and folder; only the pin goes for it.
        var held = new HashSet<string>(AllPanes.Select(pane => pane.ConversationKey).OfType<string>(), StringComparer.Ordinal);
        held.UnionWith(RemovedConversations.HeldBy(_preferences.TabGroups));
        // Pinned layouts keep the deleted state of their panes, so one opened again (or after a restart) keeps Resume off.
        var changed = RemovedConversations.MarkDeletedInLayouts(_preferences.TabGroups, gone);
        // Dropped by a scan, a conversation was unpinned when it was judged: a pin on it now was taken since, and is kept with its records.
        bool forgot;
        lock (_removalGate) { forgot = RemovedConversations.ForgetMetadata(_preferences, deleted, held, forgetPins: !dropped); NoteRemovalState(); }
        if (forgot | changed) { SavePreferences(); if (!_closing) RefreshPinMarks(); }
        // So do the open panes, in the layout saved now: a placeholder shows it.
        var holding = AllPanes.Where(pane => pane.ConversationKey is { } key && gone.Contains(key)).ToList();
        foreach (var pane in holding) pane.NoteDeletedFromSicTerm();
        if (holding.Count > 0) SaveLayout();
        if (_closing) return;
        foreach (var pane in holding.Where(pane => !pane.IsRunning && pane.Terminal is null)) ShowSavedPreview(pane, pane.ConversationKey!);
        if (_selectedConversation is { } selected && gone.Contains(selected.Key)) { DetachPreview(); _selectedConversation = null; }
    }

    /// <summary>
    /// After a refresh: a placeholder pane whose conversation's record changed state (marked removed in its agent, found back, or back
    /// in the catalog after it was deleted from SicTerm, <see cref="PlaceholderRecord"/>) has its page drawn again, so it offers Start
    /// new session here in Resume's place, or Resume again with its warning gone. Running panes, and panes showing a terminal, are left as they are, but one recorded as deleted
    /// from SicTerm whose conversation is back in the catalog has that record cleared.
    /// </summary>
    private async Task NoteRemovedSessionsAsync()
    {
        await RestoreLayoutsAsync();
        // Placeholders, and every pane recorded as deleted from SicTerm (a pane showing a terminal included, for its descriptor only).
        var shown = AllPanes.Where(pane => pane.ConversationKey is not null
            && (pane.Descriptor.RemovedFromSicTerm || !pane.IsRunning && pane.Terminal is null && !pane.Descriptor.Unsaved)).ToList();
        if (shown.Count == 0) return;
        var keys = shown.Select(pane => pane.ConversationKey!).Distinct(StringComparer.Ordinal).ToList();
        var records = await Task.Run(() => _catalog.Find(keys).ToDictionary(record => record.Key, StringComparer.Ordinal));
        if (_closing) return;
        var back = false;
        foreach (var pane in shown)
        {
            if (pane.ConversationKey is not { } key || HostOf(pane) is null) continue;
            var record = records.GetValueOrDefault(key);
            if (pane.IsRunning || pane.Terminal is not null)
            {
                // Its conversation imported again: the descriptor no longer says deleted; the terminal is not touched.
                if (record is not null && pane.Descriptor.RemovedFromSicTerm) { pane.ForgetDeletedFromSicTerm(); back = true; }
                continue;
            }
            if (pane.RecordFor(record) == pane.Record) continue;
            ShowSavedPreview(pane, key);
        }
        if (back) SaveLayout();
    }

    /// <summary>
    /// After a refresh: a pane of a pinned tab layout, open or closed, recorded as deleted from SicTerm whose conversation is in the
    /// catalog again has that record cleared (<see cref="RemovedConversations.RestoreInLayouts"/>), so a closed pinned tab opened
    /// again offers Resume, as its open panes do (<see cref="NoteRemovedSessionsAsync"/>).
    /// </summary>
    private async Task RestoreLayoutsAsync()
    {
        var recorded = _preferences.TabGroups.SelectMany(group => group.Panes).Where(pane => pane is { SessionId: not null, RemovedFromSicTerm: true } && pane.AgentId != "shell")
            .Select(pane => TabLabels.Key(pane.AgentId, pane.SessionId!)).Distinct(StringComparer.Ordinal).ToList();
        if (recorded.Count == 0) return;
        var present = await Task.Run(() => _catalog.Find(recorded).Select(record => record.Key).ToHashSet(StringComparer.Ordinal));
        if (RemovedConversations.RestoreInLayouts(_preferences.TabGroups, present)) SavePreferences();
    }
}
