using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

internal sealed partial class MainWindow
{
    /// <summary>
    /// Deleted Sessions, option 1 (removedSessions): three Claude Code conversations in a fixture home of their own, outside the data
    /// folder so no other check's rows or folders change, imported into the app's own catalog, the first pinned, then deleted from that
    /// home. A refresh that cannot read the home (moved away) drops and marks nothing. A complete one, judging by the app's own pins,
    /// keeps the pinned one, marked removed in its agent: listed, searchable and previewable, its row saying so in quiet ink with Claude
    /// Code's tile untouched, and not resumable (Resume gives way to Remove from SicTerm, Resume from Sessions opens nothing, a
    /// placeholder pane holding it offers Start new session here and refuses to resume). It drops the two unpinned ones with their
    /// text, search entries and fingerprints, recorded as deleted: a placeholder pane that held one says so with Resume off, also once
    /// its descriptor is opened again, and a pane running a terminal under the other keeps that very terminal and process, the removal
    /// recorded on its descriptor alone and cleared once the conversation is imported again. No line in Sessions counts them. Remove
    /// from SicTerm on the pinned one, cancelled, then confirmed while its transcript is back (kept), then confirmed with it gone,
    /// deletes it with its pin; its transcript put back, the next refresh imports it again and its placeholder is active once more.
    /// Pinned and deleted again, it stays on Cancel and goes immediately on confirmed Unpin. The published sic.exe's search and show follow throughout. The catalog ends as it began.
    /// </summary>
    private async Task<bool> CheckRemovedSessionsAsync(string data)
    {
        const string word = "quokkaremovedfixture";
        var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-removed-smoke-" + Guid.NewGuid().ToString("N"))).FullName;
        var searchBefore = _search.Text;
        var hosts = new List<TabHost>();
        var sicData = new Dictionary<string, string?> { [TeamVariables.Data] = _options.DataDirectory };
        var keys = Array.Empty<string>();
        try
        {
            var projects = Path.Combine(home, "projects");
            var project = Directory.CreateDirectory(Path.Combine(projects, "removed-fixture")).FullName;
            var agent = new AgentDefinition("claude", "Claude Code", "claude", [], home);
            var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid().ToString()).ToArray();
            keys = ids.Select(id => "claude:" + id).ToArray();
            string[] Lines(int index) => [
                JsonSerializer.Serialize(new { type = "user", sessionId = ids[index], cwd = data, timestamp = "2026-12-21T09:00:0" + index + "Z", message = new { role = "user", content = "Removed fixture " + index + " asks about the " + word } }),
                JsonSerializer.Serialize(new { type = "assistant", sessionId = ids[index], cwd = data, timestamp = "2026-12-21T09:01:0" + index + "Z", message = new { role = "assistant", content = "Removed fixture reply " + index } })];
            var files = ids.Select((id, index) => { var path = Path.Combine(project, id + ".jsonl"); File.WriteAllLines(path, Lines(index)); return path; }).ToArray();
            // The app's own pins decide, as for the refresh of Sessions (RefreshOnceAsync), and what it drops is forgotten the same way.
            var indexer = CreateIndexer();
            async Task<IndexResult> RefreshAsync()
            {
                var result = await Task.Run(() => indexer.Refresh([agent]));
                DrainDropped();
                await NoteRemovedSessionsAsync();
                return result;
            }
            async Task<IndexResult> RefreshUnreadAsync()
            {
                Directory.Move(projects, projects + "-away");
                try { return await RefreshAsync(); }
                finally { Directory.Move(projects + "-away", projects); }
            }
            bool ResumeOffered(SessionPane on, bool enabled) => Buttons(on).Any(button => button.Content as string == "Resume conversation" && button.IsEnabled == enabled);
            bool FreshOffered(SessionPane on) => Buttons(on).Any(button => button.Content as string == "Start new session here");
            async Task<JsonArray?> CliSearchAsync() => JsonNode.Parse((await RunSicAsync(sicData, null, "search", word, "--json")).Output)?["results"] as JsonArray;

            var imported = await Task.Run(() => indexer.Refresh([agent]));
            if (imported.Imported != 3 || keys.Any(key => _catalog.GetHeader(key) is not { RemovedInAgent: false }))
                throw new InvalidOperationException($"The removed-sessions fixture was not imported: imported={imported.Imported} failed={imported.Failed}.");

            // A saved pane of the agent SicTerm no longer has says nothing of linking it to a conversation: its page has no transcript part.
            var goneHost = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Removed agent", [new SavedPane(Guid.NewGuid().ToString("N"), BuiltInAgents.Removed, "Removed agent", data, home, "20260926_140330_dbff4d")]));
            hosts.Add(goneHost);
            var removedAgentPage = await EventuallyAsync(() => ResumeOffered(goneHost.Panes[0], enabled: false))
                && !Descendants(goneHost.Panes[0]).OfType<TextBlock>().Any(text => text.Text.StartsWith("The saved transcript appears here", StringComparison.Ordinal));

            // A pane running a terminal under the second before anything is deleted (a shell stands in for its agent): the drops and
            // removals that follow leave that very terminal and process as they are, its page untouched.
            var other = _catalog.GetHeader(keys[1]) ?? throw new InvalidOperationException("The second fixture conversation was not imported.");
            var runningPane = await OpenConversationAsync(other) ?? throw new InvalidOperationException("The second fixture conversation did not open as a tab.");
            hosts.Add(HostOf(runningPane)!);
            await runningPane.StartAsync(CreateShellRequest(["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 120"], data), SmokeStart);
            var runningStarted = await EventuallyAsync(() => runningPane.IsRunning && runningPane.Terminal?.ProcessId is not null);
            var runningTerminal = runningPane.Terminal;
            var runningProcess = runningTerminal?.ProcessId;
            bool Untouched() => runningStarted && runningPane.IsRunning && runningTerminal is not null && ReferenceEquals(runningPane.Terminal, runningTerminal)
                && runningTerminal.ProcessId == runningProcess && runningPane.HistoryMissing is null && runningPane.Record == PlaceholderRecord.Active;
            // A placeholder pane under the third, and the first pinned.
            var third = _catalog.GetHeader(keys[2]) ?? throw new InvalidOperationException("The third fixture conversation was not imported.");
            var held = await OpenConversationAsync(third) ?? throw new InvalidOperationException("The third fixture conversation did not open as a tab.");
            hosts.Add(HostOf(held)!);
            await PinKeysAsync([keys[0]], refresh: false);

            // Deleted in the agent. A refresh that cannot read the home drops and marks nothing.
            foreach (var file in files) File.Delete(file);
            var unread = await RefreshUnreadAsync();
            var nothingJudged = unread.MarkedRemoved == 0 && unread.Dropped is not { Count: > 0 } && keys.All(key => _catalog.GetHeader(key) is { RemovedInAgent: false })
                && SearchRows(word) == 3 && !held.Descriptor.RemovedFromSicTerm && !runningPane.Descriptor.RemovedFromSicTerm;

            // A fourth transcript stays in the home so the two ordinary losses do not trip the empty-home guard.
            var anchor = Guid.NewGuid().ToString();
            var anchorPath = Path.Combine(project, anchor + ".jsonl");
            File.WriteAllLines(anchorPath, Lines(0).Select(line => line.Replace(ids[0], anchor).Replace(word, "anchor")));
            // A complete scan: the pinned one kept and marked, the two others dropped with their text, search entries and fingerprints.
            var refreshed = await RefreshAsync();
            var fingerprints = await Task.Run(() => _catalog.Fingerprints());
            var kept = refreshed.MarkedRemoved == 1 && _catalog.GetHeader(keys[0]) is { RemovedInAgent: true } header
                && ResumeSource.Check(agent, header, header.SessionId) == ResumeVerdict.RemovedInAgent
                && _catalog.Get(keys[0])?.Body.Contains(word, StringComparison.Ordinal) == true
                && _catalog.Search(word) is { Count: 1 } found && found.All(item => item.Key == keys[0] && item.RemovedInAgent);
            var dropped = (refreshed.Dropped ?? []).Order(StringComparer.Ordinal).SequenceEqual(keys[1..].Order(StringComparer.Ordinal))
                && keys[1..].All(key => _catalog.Get(key) is null) && SearchRows(word) == 1
                && !fingerprints.Keys.Any(source => files.Any(file => source.EndsWith(file, StringComparison.OrdinalIgnoreCase)))
                && _catalog.DeletedKeys(keys).SetEquals(keys[1..]);
            // The placeholder under a dropped one says so, Resume off; the running pane is untouched, the drop on its descriptor alone.
            var heldTold = await EventuallyAsync(() => held.Record == PlaceholderRecord.DeletedFromSicTerm && held.HistoryMissing == ResumeSource.RemovedFromSicTermText
                && held.Descriptor is { RemovedFromSicTerm: true, Unsaved: false } && FreshOffered(held) && ResumeOffered(held, enabled: false));
            var runningRecorded = runningPane.Descriptor.RemovedFromSicTerm && Untouched();
            // As after a restart: both descriptors opened again (in tabs not shown) are deleted placeholders Resume all passes over.
            async Task<bool> ReopenedDeletedAsync(SessionPane from, string title)
            {
                var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), title, [from.Descriptor with { Id = Guid.NewGuid().ToString("N") }]), select: false);
                hosts.Add(host);
                var reopened = host.Panes[0];
                return await EventuallyAsync(() => reopened.Record == PlaceholderRecord.DeletedFromSicTerm && reopened.HistoryMissing == ResumeSource.RemovedFromSicTermText)
                    && StateOf(host, reopened) == PaneStartState.NotResumable;
            }
            var heldReopened = await ReopenedDeletedAsync(held, "Removed fixture, dropped, reopened");
            var runningReopenedHost = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Removed fixture, running, reopened", [runningPane.Descriptor with { Id = Guid.NewGuid().ToString("N") }]), select: false);
            hosts.Add(runningReopenedHost);
            var runningReopenedPane = runningReopenedHost.Panes[0];
            var runningReopened = await EventuallyAsync(() => runningReopenedPane.Record == PlaceholderRecord.DeletedFromSicTerm && runningReopenedPane.HistoryMissing == ResumeSource.RemovedFromSicTermText)
                && StateOf(runningReopenedHost, runningReopenedPane) == PaneStartState.NotResumable;

            // The published sic.exe reads the kept one, saying it was removed in its agent, and refuses the dropped ones.
            var cliKept = await CliSearchAsync();
            var shown = await RunSicAsync(sicData, null, "show", keys[0], "--json");
            var cliShown = JsonNode.Parse(shown.Output) as JsonObject;
            var cliRead = cliKept is { Count: 1 } && cliKept.All(item => item?["removed_in_agent"]?.GetValue<bool>() == true)
                && shown.Exit == 0 && cliShown?["removed_in_agent"]?.GetValue<bool>() == true && cliShown["end"]?.GetValue<string>().Contains(word, StringComparison.Ordinal) == true
                && await ShowRefusedAsync(keys[1]) && await ShowRefusedAsync(keys[2]);

            // The list: one row, muted with its mark, the tile as it always is; no line counts removed conversations or removes them all.
            _search.Text = word;
            await SearchAsync();
            var rows = _history.Items.OfType<ListViewItem>().Where(row => row.Tag is Conversation).ToList();
            var label = RemovedConversations.Label(Theme.AgentName("claude")) + " · not resumable";
            bool RowMarked(ListViewItem row) => row.Content is StackPanel body && body.Children.Count > 0 && body.Children[0] is Grid content && content.Children.Count > 1
                && content.Children[0] is Border { Opacity: 1 } tile && tile.Visibility == Visibility.Visible
                && content.Children[1] is StackPanel lines && lines.Children.Count > 0 && lines.Children[0] is TextBlock title && ReferenceEquals(title.Foreground, _theme.TextTertiary)
                && lines.Children.OfType<TextBlock>().Any(text => text.Text == label);
            var sessions = _panels["sessions"].Content as Grid;
            var noBanner = sessions is not null && _removalNotice.Visibility == Visibility.Collapsed && _review.Count == 0;
            var listed = rows.Count == 1 && rows[0].Tag is Conversation { RemovedInAgent: true } row0 && row0.Key == keys[0] && RowMarked(rows[0]) && noBanner;

            // The detail: readable, Resume gone, Remove from SicTerm in its place, and why.
            _history.SelectedItem = rows[0];
            await EventuallyAsync(() => _previewCard.Visibility == Visibility.Visible && !_previewExcerpt.Text.StartsWith("Loading", StringComparison.Ordinal));
            var previewed = _previewExcerpt.Text.Contains(word, StringComparison.Ordinal) && _previewResume.Visibility == Visibility.Collapsed
                && _previewRemove.Visibility == Visibility.Visible && !_previewResumeSplit.IsEnabled
                && _previewRemoved.Visibility == Visibility.Visible && _previewRemoved.Text.StartsWith(RemovedConversations.Label(Theme.AgentName("claude")), StringComparison.Ordinal);

            // Resume from Sessions opens and starts nothing; a placeholder pane that holds it offers Start new session here and refuses Resume.
            var first = (Conversation)rows[0].Tag;
            var tabsBefore = _tabs.TabItems.Count;
            await ResumeConversationAsync(first, new("the removed-sessions check", DateTimeOffset.UtcNow));
            var notOpened = _tabs.TabItems.Count == tabsBefore && FindPane(first) is null;
            var pane = await OpenConversationAsync(first) ?? throw new InvalidOperationException("The removed conversation did not open as a tab.");
            hosts.Add(HostOf(pane)!);
            var placeholderOffers = await EventuallyAsync(() => pane.Record == PlaceholderRecord.MarkedRemoved && pane.HistoryMissing == ResumeSource.RemovedInAgentText
                && FreshOffered(pane) && ResumeOffered(pane, enabled: false));
            var resumed = await ResumePaneAsync(pane, new("the removed-sessions check", DateTimeOffset.UtcNow), report: _ => { });
            var refused = !resumed && !pane.IsRunning && pane.Terminal is null && _catalog.GetHeader(first.Key) is { RemovedInAgent: true };

            // Remove from SicTerm on it: cancelled, nothing changes (the question defaults to Cancel).
            var cancelling = RemoveFromSicTermAsync([first.Key]);
            var askedOne = await EventuallyAsync(() => _removeQuestion is not null && _dialogsOpen == 1);
            var oneQuestion = _removeQuestion is { Dialog.Title: "Remove from SicTerm?" } one && one.Text.Text == RemovedConversations.ConfirmText(1)
                && one.Dialog.DefaultButton == ContentDialogButton.Close;
            _removeQuestion?.Dialog.Hide();
            var cancelled = await cancelling == 0 && _catalog.GetHeader(first.Key) is { RemovedInAgent: true };
            // Confirmed while its transcript is back on disk: the scan made as it deletes finds it, and it is kept, pin and all.
            File.WriteAllLines(files[0], Lines(0));
            var revalidating = RemoveFromSicTermAsync([first.Key]);
            await EventuallyAsync(() => _removeQuestion is not null && _dialogsOpen == 1);
            Answer();
            var revalidated = await revalidating == 0 && _catalog.GetHeader(first.Key) is { RemovedInAgent: true } && _preferences.PinnedConversations.Contains(first.Key);
            // Confirmed with it gone: it goes with its text, search entries and pin.
            File.Delete(files[0]);
            var confirming = RemoveFromSicTermAsync([first.Key]);
            await EventuallyAsync(() => _removeQuestion is not null && _dialogsOpen == 1);
            Answer();
            var removedOne = await confirming == 1 && _catalog.Get(first.Key) is null && _catalog.Search(word).Count == 0 && SearchRows(word) == 0
                && !_preferences.PinnedConversations.Contains(first.Key)
                && (await CliSearchAsync())?.Count == 0 && await ShowRefusedAsync(first.Key)
                && await EventuallyAsync(() => !_history.Items.OfType<ListViewItem>().Any(row => row.Tag is Conversation));
            // Its placeholder says so, Resume off; the running pane is as it was.
            var placeholderTold = await EventuallyAsync(() => pane.Record == PlaceholderRecord.DeletedFromSicTerm && pane.HistoryMissing == ResumeSource.RemovedFromSicTermText
                && !pane.IsRunning && FreshOffered(pane) && ResumeOffered(pane, enabled: false)) && Untouched();

            // Its transcript put back: the next refresh imports it again, and the placeholder is active, Resume on, its warning gone.
            File.WriteAllLines(files[0], Lines(0));
            var back = await RefreshAsync();
            var cameBack = back.Imported == 1 && _catalog.GetHeader(first.Key) is { RemovedInAgent: false } && _catalog.DeletedKeys([first.Key]).Count == 0
                && !pane.Descriptor.RemovedFromSicTerm
                && await EventuallyAsync(() => pane.Record == PlaceholderRecord.Active && pane.HistoryMissing is null && ResumeOffered(pane, enabled: true));
            // Pinned and deleted again, it is marked again, and the placeholder says so once more.
            await PinKeysAsync([first.Key], refresh: false);
            File.Delete(files[0]);
            var again = await RefreshAsync();
            var markedAgain = again.MarkedRemoved == 1 && again.Dropped is not { Count: > 0 } && _catalog.GetHeader(first.Key) is { RemovedInAgent: true }
                && await EventuallyAsync(() => pane.Record == PlaceholderRecord.MarkedRemoved && pane.HistoryMissing == ResumeSource.RemovedInAgentText && ResumeOffered(pane, enabled: false))
                && Untouched();
            // The row and pane use the same confirmation. Cancel keeps both the mark and the pin.
            var cancelUnpin = TogglePinAsync(first);
            var askedUnpin = await EventuallyAsync(() => _removeQuestion?.Dialog.Title as string == "Unpin and remove from SicTerm?");
            _removeQuestion?.Dialog.Hide();
            await cancelUnpin;
            var keptOnCancel = askedUnpin && IsPinned(first) && _catalog.GetHeader(first.Key) is { RemovedInAgent: true };
            var confirmUnpin = UnpinKeysAsync([first.Key]);
            await EventuallyAsync(() => _removeQuestion is not null && _dialogsOpen == 1);
            Answer();
            var droppedOnUnpin = await confirmUnpin && !IsPinned(first) && _catalog.Get(first.Key) is null && SearchRows(word) == 0
                && await EventuallyAsync(() => pane.Record == PlaceholderRecord.DeletedFromSicTerm && pane.HistoryMissing == ResumeSource.RemovedFromSicTermText)
                && Untouched();

            // The running pane's transcript put back and imported again: the record is cleared on it, the same terminal and process
            // still there, and its reopened placeholder is active once more.
            File.WriteAllLines(files[1], Lines(1));
            var otherBack = await RefreshAsync();
            var runningBack = otherBack.Imported == 1 && _catalog.GetHeader(other.Key) is { RemovedInAgent: false } && !runningPane.Descriptor.RemovedFromSicTerm && Untouched()
                && await EventuallyAsync(() => runningReopenedPane.Record == PlaceholderRecord.Active && runningReopenedPane.HistoryMissing is null);
            // Gone again, so the catalog ends as it began: dropped once more, the running pane still as it was.
            File.Delete(files[1]);
            var gone = await RefreshAsync();
            var cleaned = gone.Dropped is { Count: 1 } && gone.Dropped[0] == other.Key && keys.All(key => _catalog.Get(key) is null)
                && runningPane.Descriptor.RemovedFromSicTerm && Untouched();

            // The last transcript triggers review. Remove all must confirm before clearing the remaining fixture.
            File.Delete(anchorPath);
            await RefreshAsync();
            await SearchAsync();
            var guarded = _removalNotice.Visibility == Visibility.Visible && _review.Count == 1 && _review[0].Key == "claude:" + anchor;
            if (guarded)
            {
                var removeAll = ReviewRemovedAsync(remove: true);
                await EventuallyAsync(() => _removeQuestion is not null && _dialogsOpen == 1);
                Answer();
                await removeAll;
                guarded = _catalog.GetHeader("claude:" + anchor) is null && _removalNotice.Visibility == Visibility.Collapsed;
            }
            var passed = removedAgentPage && guarded && nothingJudged && kept && dropped && heldTold && runningRecorded && heldReopened && runningReopened && cliRead && listed && previewed
                && notOpened && placeholderOffers && refused && askedOne && oneQuestion && cancelled && revalidated && removedOne && placeholderTold
                && cameBack && markedAgain && keptOnCancel && droppedOnUnpin && runningBack && cleaned;
            if (!passed)
                throw new InvalidOperationException($"Deleted sessions were not dropped, kept, shown, refused or removed as expected: removedAgentPage={removedAgentPage} guarded={guarded} nothingJudged={nothingJudged} (marked={unread.MarkedRemoved} dropped={unread.Dropped?.Count}) kept={kept} (marked={refreshed.MarkedRemoved}) dropped={dropped} (dropped=[{string.Join(", ", refreshed.Dropped ?? [])}]) heldTold={heldTold} (record={held.Record}) runningRecorded={runningRecorded} heldReopened={heldReopened} runningReopened={runningReopened} cli={cliRead} listed={listed} (rows={rows.Count} noBanner={noBanner}) previewed={previewed} (excerpt='{_previewExcerpt.Text}' note='{_previewRemoved.Text}') notOpened={notOpened} placeholder={placeholderOffers} (record={pane.Record} missing='{pane.HistoryMissing}') refused={refused} askedOne={askedOne} oneQuestion={oneQuestion} cancelled={cancelled} revalidated={revalidated} removedOne={removedOne} told={placeholderTold} cameBack={cameBack} (imported={back.Imported}) markedAgain={markedAgain} keptOnCancel={keptOnCancel} droppedOnUnpin={droppedOnUnpin} runningBack={runningBack} (imported={otherBack.Imported}) cleaned={cleaned}.");
            return true;
        }
        finally
        {
            foreach (var host in hosts) if (_open.Values.Contains(host)) await CloseTabAsync(host.Item, decided: true);
            var unpin = false;
            ChangePins(pins => { foreach (var key in keys) unpin |= pins.Remove(key); });
            if (unpin) { SavePreferences(); RefreshPinMarks(); }
            _search.Text = searchBefore;
            await SearchAsync();
            try { Directory.Delete(home, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        void Answer()
        {
            var primary = _removeQuestion is { } open ? Descendants(open.Dialog).OfType<Button>().FirstOrDefault(button => button.Name == "PrimaryButton") : null;
            if (primary is not null) new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(primary).Invoke();
            else _removeQuestion?.Dialog.Hide();
        }

        // sic show of a conversation not in the catalog answers a refusal, exit 1.
        async Task<bool> ShowRefusedAsync(string key)
        {
            var answer = await RunSicAsync(sicData, null, "show", key, "--json");
            return answer.Exit == 1 && (JsonNode.Parse(answer.Output) as JsonObject)?["refused"] is not null;
        }

        long SearchRows(string text)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _catalog.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM conversation_search WHERE conversation_search MATCH $match;";
            command.Parameters.AddWithValue("$match", "\"" + text + "\"");
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static IEnumerable<Button> Buttons(DependencyObject parent) => Descendants(parent).OfType<Button>();

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var inner in Descendants(child)) yield return inner;
        }
    }
}
