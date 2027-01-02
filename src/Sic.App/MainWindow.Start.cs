using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Path = System.IO.Path;

namespace Sic.App;

/// <summary>Opening and starting sessions: a saved conversation as a placeholder, its resume, a new session, and the binding of a new Codex or Antigravity session to its identity.</summary>
internal sealed partial class MainWindow
{
    /// <summary>
    /// Opens a saved conversation as an inactive placeholder: as a new tab, or, asked for a split, beside or below the selected
    /// tab's focused pane, along its longer side, or the other way when only that fits. A tab with no room gives it a tab of its own.
    /// </summary>
    private Task<SessionPane?> OpenConversationAsync(Conversation conversation, bool split = false)
    {
        try
        {
            if (FindPane(conversation) is { } existing)
            {
                // In another workspace's tab too: the strip switches there first.
                ShowHost(HostOf(existing)!);
                ChoosePane(existing);
                return Task.FromResult<SessionPane?>(existing);
            }
            // The catalog keeps the paths as keys; a pane has its host, and the paths as that host writes them.
            if (!HostPath.TrySplit(conversation.HistoryDirectory, out var runsOn, out var home)) throw new InvalidOperationException("The conversation's history folder cannot be read: " + conversation.HistoryDirectory);
            var pane = new SavedPane(Guid.NewGuid().ToString("N"), conversation.AgentId, conversation.Title,
                FolderOn(runsOn, FolderOf(conversation)), home, conversation.SessionId, Host: runsOn) { ViewMode = _preferences.DefaultPaneView };
            SessionPane created;
            if (split && SelectedHost is { Closing: false } target && target.Panes.Count < PaneLayout.MaxPanes && FocusedPane(target) is { } source && SplitThatFits(source) is { } direction)
                created = AddPane(target, pane, source, direction);
            else
            {
                if (_tabs.TabItems.Count >= Workspaces.MaxTabs) throw new InvalidOperationException($"A workspace holds up to {Workspaces.MaxTabs} tabs.");
                var original = _catalog.GetHeader(conversation.Key)?.Title ?? conversation.Title;
                var alias = _preferences.ConversationNames.GetValueOrDefault(conversation.Key);
                var made = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), original, [pane], alias));
                created = made.Panes[0];
                // The tab goes to its folder's workspace, the strip following (the folder decides; docs/decisions/workspaces.md).
                PlaceTab(made);
            }
            ShowSavedPreview(created, conversation.Key);
            SetActivePane(created);
            SaveLayout();
            RefreshConversationRows();
            return Task.FromResult<SessionPane?>(created);
        }
        catch (Exception exception) { ShowError(exception.Message); return Task.FromResult<SessionPane?>(null); }
    }

    private async Task ResumeConversationAsync(Conversation conversation, StartRequest request, bool split = false)
    {
        // Removed in its agent: previewed, never opened to resume. A pane already running it is still gone to.
        if (conversation.RemovedInAgent && FindPane(conversation) is not { IsRunning: true }) { RefuseRemoved(conversation); return; }
        var pane = await OpenConversationAsync(conversation, split);
        if (pane is not null && !pane.IsRunning) await ResumePaneAsync(pane, request);
    }

    /// <summary>
    /// Resumes the pane's conversation, or starts its shell. Every way of asking (the pane's button, Resume in Sessions, a
    /// double-click on the conversation, its right-click menu, Resume all) comes here, and a request made while the pane's
    /// resume is under way waits for it instead of making a second start. Returns whether the pane runs afterwards. What
    /// went wrong is shown as a notice, or handed to <paramref name="report"/> when the caller gathers several into one.
    /// </summary>
    /// <param name="again">Start the pane's session again under the identity it has (<see cref="StartAgainAsync"/>) rather than resume it.</param>
    /// <param name="asked">The count of the user's moves (<see cref="KeyboardMoves"/>) as the start was asked for, when that was before this.</param>
    private async Task<bool> ResumePaneAsync(SessionPane pane, StartRequest request, Action<string>? report = null, bool again = false, long? asked = null)
    {
        pane.AskStart(asked ?? _keyboardMoves.Count);
        try { return await ResumeAskedAsync(pane, request, report, again); }
        finally { pane.EndAsk(); }
    }

    private async Task<bool> ResumeAskedAsync(SessionPane pane, StartRequest request, Action<string>? report, bool again)
    {
        Task<bool> StartAsync() => pane.ResumeOnceAsync(() => StartPaneAsync(pane, request, report, again));
        if (request.Together) return await StartAsync();
        // Asked for in this pane alone, by the user: a sub-agent too has the keyboard then, from the row or the button it was asked with,
        // but not back from wherever the user has gone since. Any other pane takes it as it starts.
        pane.Chosen = true;
        object? Focused() => _root.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        var from = Focused();
        var runs = await StartAsync();
        if (runs && !_closing && pane.Chosen && LeadIdOf(pane) is not null && HostOf(pane) is { } host && host == SelectedHost && ReferenceEquals(Focused(), from)) pane.FocusInput();
        return runs;
    }

    private async Task<bool> StartPaneAsync(SessionPane pane, StartRequest request, Action<string>? report = null, bool again = false)
    {
        void Report(string text) { if (report is null) ShowError(text); else report(text); }
        // Where this request spent its wait, for the notice should another start reach the pane meanwhile: the checks of the
        // saved history, and the refresh when the catalog as last read no longer matched them.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan? refresh = null;
        // Set once the terminal start begins: a failure before it belongs to a request that may have been abandoned since.
        var launching = false;
        // Another start of the pane was first.
        var launched = false;
        // Set once the pane has its distribution connected for the checks: a start that comes to nothing lets go of it.
        var connected = false;
        // Held until the session runs: whether it may lead is read from the plugin below, and it loads the plugin as it starts.
        IDisposable? plugin = null;
        var ran = pane.IsRunning;
        try
        {
            if (!pane.IsRunning && !Leaving(pane)) plugin = await AgyStartTurnAsync(pane.Descriptor.AgentId, pane.Descriptor.Host, quiet: request.Together);
            if (_closing) return false;
            if (pane.IsRunning)
            {
                // Another start was first while this one waited, here or for its turn among several, and the user may have gone elsewhere in that time.
                if (StartTakesKeyboard(pane, request) && (ran && !request.Together || !pane.UserWentSinceAsked(startedAlone: !request.Together))) await ReturnKeyboardToAsync(pane, request.Together);
                return true;
            }
            // A pane or tab on its way out takes no new agent: its teardown would stop the agent without asking it to exit.
            if (Leaving(pane)) { UpdateStatus("That pane is closing"); return false; }
            if (LiveOrStarting(except: pane) >= ResumeAll.LiveLimit) throw new InvalidOperationException($"Stop a terminal before starting another. The limit is {ResumeAll.LiveLimit} panes running at once across a workspace's tabs.");
            await FindSubAgentAsync(pane, () => connected = true);
            if (Leaving(pane) || CloseDecided(pane)) return false;
            GiveClosedRecord(pane);
            var saved = pane.Descriptor;
            var elsewhere = RunsInWsl(saved);
            // Never PowerShell in its place: a distribution that is off, or does not answer, leaves the placeholder with the reason.
            if (elsewhere && saved.AgentId == "shell")
            {
                launching = true;
                await StartInWslAsync(pane, launch => StartTerminalAsync(pane, launch, request));
                RefreshConversationRows();
                return pane.IsRunning;
            }
            // A new session's own start is under way in the distribution: this request has its outcome.
            if (elsewhere && pane.HostStart.Current is { } underway) { await underway; return pane.IsRunning; }
            // The home the start below gives the agent is the pane's own, whichever way it came to be saved.
            if (elsewhere) RequireWslAgent(saved, _preferences.Agents.FirstOrDefault(agent => agent.Id == saved.AgentId));
            else
            {
                RequireThisPc(saved, _preferences.Agents.FirstOrDefault(agent => agent.Id == saved.AgentId));
                if (saved.AgentId != "shell") RequireHome(saved.AgentId, saved.HistoryDirectory);
            }
            // A start the user asked for reads the pane's own history wherever it is; no other refresh here starts a distribution.
            bool ReadsDistribution() => !request.Unasked && saved.Host is null && !WindowsFolders.MayLook(saved.HistoryDirectory);
            // A pane opened from Sessions took the folder known at that moment, perhaps none,
            // and kept it for good. The history or SIC's own record may know it by now; the history is refreshed once
            // when neither does yet. Only a recorded folder fills the pane, never a guess.
            if (saved.WorkingDirectory.Length == 0 && saved.SessionId is { } recordedId)
            {
                var recordedKey = TabLabels.Key(saved.AgentId, recordedId);
                // The catalog is read off the UI thread: a read can wait on a history refresh's write (up to half a second).
                var found = KnownFolder((await Task.Run(() => _catalog.GetHeader(recordedKey)))?.WorkingDirectory, recordedKey);
                if (found is null)
                {
                    var refreshing = System.Diagnostics.Stopwatch.StartNew();
                    await RefreshHistoryAsync(ReadsDistribution());
                    refresh = refreshing.Elapsed;
                    found = KnownFolder((await Task.Run(() => _catalog.GetHeader(recordedKey)))?.WorkingDirectory, recordedKey);
                }
                if (found is not null)
                {
                    saved = saved with { WorkingDirectory = FolderOn(saved.Host, found) };
                    pane.UpdateIdentity(saved);
                    pane.RefreshPreview();
                    SaveLayout();
                }
            }
            // The folder may have come from the history just now. One in a distribution is not looked at for a start nobody asked for, which
            // leaves the placeholder as it is, as Resume all on launch does with those it knows of beforehand.
            if (request.Unasked && !ResumeAll.MayStartUnasked(saved)) return false;
            // Whether a distribution's folder is there, its own bridge says below; this PC is not asked about it.
            if (elsewhere) { if (HostPath.NormalizePosix(saved.WorkingDirectory) is null) throw new DirectoryNotFoundException(FolderTrouble(saved)); }
            else if (!Path.IsPathFullyQualified(saved.WorkingDirectory) || !await Task.Run(() => Directory.Exists(saved.WorkingDirectory))) throw new DirectoryNotFoundException(FolderTrouble(saved));
            if (saved.AgentId == "shell")
            {
                launching = true;
                await StartTerminalAsync(pane, CreateShellRequest(NewShellArguments, saved.WorkingDirectory) with { Light = LightTerminals }, request);
                RefreshConversationRows();
                return pane.IsRunning;
            }
            if (!AgentOn(saved.AgentId)) throw new InvalidOperationException(AgentName(saved.AgentId) + " is off in Settings → Agents.");
            var definition = _preferences.Agents.Single(agent => agent.Id == saved.AgentId) with { HistoryDirectory = saved.HistoryDirectory };
            // One asked for a second opinion starts with its safest options every time, or not at all (ConsultProfiles.Limited).
            // The effort and model chosen for it go with every start too, resolved against the agent's own options before those are limited.
            Sic.Core.Teams.SpawnEffort? chosen = null;
            if (saved.Consult is { } consult) (chosen, definition) = (Sic.Core.Consult.ConsultProfiles.Chosen(definition, consult), Sic.Core.Consult.ConsultProfiles.Limited(definition));
            // The awaits above may have seen the pane's close decided: it is then in no layout any more, by which its record is checked.
            if (Leaving(pane) || CloseDecided(pane)) return false;
            // A sub-agent's pane is started with the limits of its first start, or not at all, whichever way its start was asked for. Before
            // its distribution is started for it.
            var team = TeamResumeOf(saved);
            // Nor is a YOLO session resumed with YOLO off, and never as another: neither with its permissions nor without a word that it has fewer.
            if (YoloRefusal(pane) is { } off) throw new Sic.Core.Teams.TeamRefusal(Sic.Core.Teams.TeamRefusal.YoloOff, off);
            // The user asked for this pane, which may start its distribution. The checks below are then the distribution's own answers.
            if (elsewhere) { connected = true; await ConnectWslPaneAsync(pane); }
            if (again) { launching = true; return await StartAgainAsync(pane, definition, request, team, unsaved: false, chosen); }
            if (team is not null)
            {
                await SettleLinkAsync(pane);
                if (Leaving(pane) || CloseDecided(pane)) return false;
                saved = pane.Descriptor;
            }
            var id = saved.SessionId;
            // A pane whose conversation was removed from SicTerm, by its descriptor (SavedPane.RemovedFromSicTerm) or by the catalog's
            // record (a descriptor that missed it: a stale copy, a save the close cut short), unsaved or not, starts nothing under its
            // id: not a resume, and not a new session in the removed conversation's place. Back in the catalog, it resumes as before.
            if (id is not null && saved.AgentId != "shell")
            {
                var removedKey = TabLabels.Key(saved.AgentId, id);
                var (deleted, record) = await Task.Run(() => (_catalog.DeletedKeys([removedKey]).Count > 0, _catalog.GetHeader(removedKey)));
                if (record is null && (deleted || saved.RemovedFromSicTerm))
                {
                    if (!pane.Descriptor.RemovedFromSicTerm) { pane.NoteDeletedFromSicTerm(); SaveLayout(); }
                    throw Refused(pane);
                }
                if (record is not null && saved.RemovedFromSicTerm)
                {
                    pane.ForgetDeletedFromSicTerm();
                    saved = pane.Descriptor;
                    SaveLayout();
                }
            }

            // A new session closed before its first message: nothing to resume, so it starts again (FreshStart).
            if (id is null && FreshStart.Replaces(pane.Descriptor, null)) { launching = true; return await StartAgainAsync(pane, definition, request, team, unsaved: true, chosen); }
            if (id is null) throw new InvalidOperationException("This tab is not linked to a saved conversation.");
            // The catalog as last read names the source, and the source names the session: no refresh is needed to resume
            // exactly. Only when that no longer holds is the history refreshed (a source that moved or appeared since) and
            // checked again; a refresh already under way is waited for rather than skipped.
            var key = TabLabels.Key(saved.AgentId, id);
            // No verdict for a start nobody asked for whose transcript the history has in a distribution: the very record the check would take,
            // the refreshed one too, is asked about first, and its transcript is not looked for.
            async Task<(Conversation? Header, ResumeVerdict? Verdict)> CheckAsync()
            {
                if (!elsewhere)
                    return await Task.Run(() =>
                    {
                        var record = _catalog.GetHeader(key);
                        return (record, request.Unasked && !ResumeAll.MayCheckUnasked(record) ? (ResumeVerdict?)null : ResumeSource.Check(definition, record, id));
                    });
                var known = await Task.Run(() => _catalog.GetHeader(key));
                var answer = await _hostHistory.CheckAsync(definition, known, id, _lifetime.Token);
                // Not connected says nothing of the conversation: it is not missing, no other session takes its place, and the pane stays as it is.
                return answer == ResumeVerdict.Offline ? throw NotConnected(saved.Host!) : (known, answer);
            }
            var (header, checkedFirst) = await CheckAsync();
            if (checkedFirst is not { } verdict) return false;
            if (verdict != ResumeVerdict.Ready)
            {
                var refreshing = System.Diagnostics.Stopwatch.StartNew();
                await RefreshHistoryAsync(ReadsDistribution());
                refresh = (refresh ?? TimeSpan.Zero) + refreshing.Elapsed;
                (header, var checkedAgain) = await CheckAsync();
                if (checkedAgain is not { } refreshed) return false;
                verdict = refreshed;
                // The pane's descriptor as it is now, not as the start found it: a Remove from SicTerm while the refresh ran has
                // recorded the deletion on it, which no new session under its id may pass over.
                if (verdict != ResumeVerdict.Ready && FreshStart.Replaces(pane.Descriptor, verdict))
                {
                    if (Leaving(pane) || CloseDecided(pane)) return false;
                    launching = true;
                    return await StartAgainAsync(pane, definition, request, team, unsaved: true, chosen);
                }
                if (verdict != ResumeVerdict.Ready)
                {
                    // The placeholder offers Start new session here from now on, beside the error. History that could not be read this
                    // time is not missing, and its pane keeps its session; it is offered Start new session here too, as a choice, since
                    // a session that stays unreadable would otherwise leave the pane no way on (FreshStart.Offered). An exited pane's
                    // terminal gives way to the placeholder, which it would otherwise cover, offer and all.
                    if (verdict == ResumeVerdict.Unavailable) { pane.HistoryUnreadable = true; pane.ReturnToPlaceholder(); pane.RefreshPreview(); }
                    else if (verdict != ResumeVerdict.IdentityChanged) { pane.HistoryMissing = ResumeSource.Describe(verdict); pane.ReturnToPlaceholder(); pane.RefreshPreview(); }
                    throw new InvalidDataException(ResumeSource.Describe(verdict));
                }
            }
            pane.HistoryUnreadable = false;
            await ClearCodexQueueAsync(pane, definition, id);
            // The pane, or its tab, was closed or began closing while this request waited, or SIC is quitting: there is nothing
            // left to start.
            if (Leaving(pane) || CloseDecided(pane)) return false;
            // Saved once the agent keeps a conversation in it. A Grok session is Ready only once it holds a turn, so it is saved here.
            if (saved.Unsaved) { saved = saved with { Unsaved = false }; pane.UpdateIdentity(saved); }
            // Off the UI thread: the user's status line is looked for in the folder, which may be on a slow network or WSL path.
            var lead = EquipsLead(pane, definition);
            var settings = elsewhere || team is not null ? default : await Task.Run(() => LaunchSettings(definition, saved.WorkingDirectory, lead));
            // Closed during that look: no lead's record or run is made for a pane that is gone.
            if (pane.IsGone || CloseDecided(pane)) return false;
            launching = true;
            if (!elsewhere) GiveCliPath(pane);
            // Asked again right before the process is made (TerminalView.StartAsync): a refresh that marked the conversation removed in
            // its agent, or a Remove from SicTerm that deleted it, while the start waited (the folder's status line, the page) calls the
            // start off. A conversation the catalog did not hold when it was checked is not refused for being absent now.
            var held = header is not null || saved.RemovedFromSicTerm;
            string? Refusal() => _catalog.GetHeader(key) switch
            {
                { RemovedInAgent: true } => ResumeSource.RemovedInAgentText,
                null when held => ResumeSource.RemovedFromSicTermText,
                _ => null
            };
            try
            {
                if (team is not null) await StartTeamPaneAsync(pane, team, id, launch => StartTerminalAsync(pane, launch, request, Refusal));
                else if (elsewhere) await StartInWslAsync(pane, launch => StartTerminalAsync(pane, launch, request, Refusal), on => WslPlan(definition, on, pane, resumeId: id, effort: chosen));
                else
                {
                    var leads = LeadArguments(pane, definition, out var run, resume: true, statusLine: settings.StatusLine);
                    await StartTerminalAsync(pane, AgentLaunchBuilder.Build(AgentDetection.PowerShellPath, definition, saved.WorkingDirectory, resumeId: id, extraArguments: Joined(settings.Arguments, leads), effort: chosen, light: settings.Light, yolo: saved.Yolo) with { Run = run }, request, Refusal);
                }
            }
            catch (InvalidOperationException exception) when (exception.InnerException is StartRefusedException refused)
            {
                if (refused.Message == ResumeSource.RemovedFromSicTermText) { pane.NoteDeletedFromSicTerm(); SaveLayout(); }
                // YOLO mode was turned off while the start waited: said on the pane too, as when it was off from the start.
                if (refused.Message == YoloResumeOff) pane.LimitsRefused = refused.Message;
                ShowSavedPreview(pane, key);
                throw;
            }
            SaveLayout();
            RefreshConversationRows();
            return pane.IsRunning;
        }
        catch (PaneStartedException started)
        {
            launched = true;
            var conflict = StartConflictOf(pane, request, started, refresh, refresh is { } spent ? waited.Elapsed - spent : null);
            Diagnostics.Log("start conflict: " + conflict.Describe());
            Report(conflict.Summary);
        }
        // The pane or its tab closed, or SIC quit, while the start waited (a terminal waits for its tab to be shown): closing its
        // terminal ended the wait, and there is nothing to report.
        catch (OperationCanceledException) when (Leaving(pane) || CloseDecided(pane)) { }
        // The saved-history checks failed after the pane's close was decided: the request was abandoned. A terminal that fails
        // to start is still reported, and so is a failure while a close only waits on its question, which may yet be cancelled.
        catch (Exception) when (!launching && CloseDecided(pane)) { }
        // A sub-agent's limits could not be given again, or YOLO mode is off: said on the pane too, which offers a new session. Nothing else is tried in its place.
        catch (TeamRefusal refusal) { ShowTeamRefusal(pane, refusal.Message); Report(refusal.Message); RefreshConversationRows(); }
        catch (Exception exception) { Report(exception.Message); RefreshConversationRows(); }
        finally
        {
            plugin?.Dispose();
            if (connected && !pane.IsRunning && !pane.HostStart.Running) ReleaseWslPane(pane);
            // A lead that did not start, or whose start was called off, exits at no time: what its launch made to wake it goes now. Another start's stays.
            if (!launched && !pane.IsRunning) EndUnstarted(pane);
        }
        return pane.IsRunning;
    }

    /// <summary>The refusal of a start whose distribution did not answer: the conversation is kept, and nothing takes its place.</summary>
    private static InvalidDataException NotConnected(HostTarget host) => new(host.Name + " is not connected. Nothing was started; the pane keeps its session.");

    /// <summary>What an agent is started with in its distribution, in the pane's folder: a new session, or exactly the one <paramref name="resumeId"/> names.</summary>
    /// <param name="effort">The effort and model chosen for an agent asked for a second opinion; null for any other.</param>
    private LinuxLaunchPlan WslPlan(AgentDefinition definition, SavedWslHost on, SessionPane pane, string? resumeId = null, Sic.Core.Teams.SpawnEffort? effort = null) =>
        LinuxLaunchPlan.Create(definition, on, pane.Descriptor.WorkingDirectory, resumeId, resumeId is null && AgentAdapters.Of(definition).AssignsSessionId ? pane.Descriptor.SessionId : null,
            effort: effort, statusLinePane: _preferences.ShowUsageLimits ? pane.Descriptor.Id : null, yolo: pane.Descriptor.Yolo);

    /// <summary>A folder's key as <paramref name="host"/> writes the path; "" for none, or for a folder of another host.</summary>
    private static string FolderOn(HostTarget? host, string? key) => HostPath.TrySplit(key, out var on, out var path) && on == host ? path : "";

    /// <summary>Whether the pane's shell or agent runs in a WSL distribution (MainWindow.Wsl.cs).</summary>
    private static bool RunsInWsl(SavedPane saved) => saved.Host is { Kind: HostKind.Wsl };

    /// <summary>Refuses to start a distribution's pane whose agent is not that distribution's, or while the distribution is off. Nothing is asked of it yet.</summary>
    private void RequireWslAgent(SavedPane saved, AgentDefinition? definition)
    {
        if (definition is null || definition.Host != saved.Host) throw new InvalidOperationException(AgentName(saved.AgentId) + " is not set up in " + saved.Host!.Name + ".");
        RequireWslOn(saved.Host!);
        if (HostPath.NormalizePosix(saved.HistoryDirectory) is null) throw new InvalidOperationException(definition.Name + "'s history folder is not a full path in " + saved.Host!.Name + ": " + saved.HistoryDirectory);
    }

    /// <summary>
    /// Refuses to start a pane of another host on this PC, or one of an agent now set to another: that host's folder and history are never
    /// taken for this PC's.
    /// </summary>
    private void RequireThisPc(SavedPane? saved, AgentDefinition? definition)
    {
        if ((saved?.Host ?? definition?.Host) is not { } elsewhere) return;
        throw new InvalidOperationException(AgentName(definition?.Id ?? saved!.AgentId) + " runs on " + elsewhere + ", where SicTerm cannot start it.");
    }

    /// <summary>
    /// Refuses a history home that is no full path on this PC (<see cref="WindowsFolders.IsHome"/>), a malformed host key among them: an agent
    /// is never linked to one, nor started with one.
    /// </summary>
    private void RequireHome(string agentId, string? home)
    {
        if (!WindowsFolders.IsHome(home)) throw new InvalidOperationException(AgentName(agentId) + "'s history folder is not a full path on this PC: " + home);
    }

    /// <summary>
    /// Why the pane cannot start in its folder, and for a conversation where its folder is set: a conversation resumes only in
    /// the folder it ran in, so one SIC does not know is chosen with Link. "The saved working folder is missing or unknown" said neither.
    /// </summary>
    private static string FolderTrouble(SavedPane saved)
    {
        var shell = saved.AgentId == "shell";
        var what = shell ? "terminal" : "conversation";
        var trouble = saved.WorkingDirectory.Length == 0 ? $"The folder this {what} ran in is unknown." : $"The folder this {what} ran in no longer exists: {saved.WorkingDirectory}.";
        return shell ? trouble : trouble + " A conversation resumes only in its own folder, set with Link saved conversation.";
    }

    /// <summary>
    /// Starts the pane's terminal. A failure names the agent and tab, because it can be reported while another tab is showing:
    /// "The operation has timed out." alone did not say which of several resumes had failed.
    /// </summary>
    private async Task StartTerminalAsync(SessionPane pane, TerminalLaunchRequest launch, StartRequest request, Func<string?>? refusal = null)
    {
        try
        {
            await pane.StartAsync(launch, request, () => !CloseDecided(pane), HeadlessGrid(pane), refusal: () => BeginPane(pane, launch, YoloResumeOff, refusal), takeKeyboard: StartTakesKeyboard(pane, request));
            QueueJoins();
        }
        catch (Exception exception) when (exception is not (PaneStartedException or OperationCanceledException))
        {
            var host = HostOf(pane);
            var where = Theme.PaneAgentName(pane.Descriptor, _preferences.Agents) + (host is null ? "" : " in “" + DisplayTitle(host.Saved) + "”");
            throw new InvalidOperationException(where + (pane.IsRunning ? " started, but its terminal reported: " : " did not start: ") + exception.Message, exception);
        }
    }

    /// <summary>
    /// The grid for a pane whose tab is not showing, so its terminal starts now rather than when the tab is shown
    /// (TerminalView.StartAsync's headless start, December 13, 2026): its share of the content area the shown tab measures, at
    /// the cell a shown terminal measures, or the font's when none has. Null for a pane in the shown tab, which starts with its
    /// page at the page's own measure.
    /// </summary>
    private (int Columns, int Rows)? HeadlessGrid(SessionPane pane)
    {
        if (HostOf(pane) is not { } host || ReferenceEquals(SelectedHost, host)) return null;
        var shown = SelectedHost;
        // Every tab has the same content area; one laid out gives it when the shown one has not been yet.
        var laidOut = shown is { Content.LaidOutSize.Width: > 0 } ? shown : _open.Values.FirstOrDefault(item => item.Content.LaidOutSize is { Width: > 0, Height: > 0 });
        var (areaWidth, areaHeight) = laidOut is null ? (0d, 0d) : laidOut.Content.LaidOutSize;
        var measured = shown?.Panes.Select(item => item.Measure()).FirstOrDefault(item => item is not null);
        (double, double)? cell = measured is { } known ? (known.CellWidth, known.CellHeight) : null;
        // Before any tab has been laid out (a Resume all on launch) there is nothing to measure: the old default stands, and the
        // page's own measure replaces it when the tab is shown.
        var grid = InitialGridEstimator.ForPane(host.Content.Tree, pane.Descriptor.Id, areaWidth, areaHeight, PaneSplitter.GrabSize,
            measured?.ChromeWidth ?? 2, measured?.ChromeHeight ?? 26, _preferences.FontSize, cell) ?? (120, 30);
        Diagnostics.Log($"terminal: headless start at {grid.Columns}x{grid.Rows} (area {areaWidth:0}x{areaHeight:0}, cell {(cell is { } known2 ? $"{known2.Item1:0.0}x{known2.Item2:0.0}" : "font")})");
        return grid;
    }

    /// <summary>
    /// Panes that hold a terminal or are getting one, for the running limit, counted over the current workspace's tabs since
    /// November 7, 2026 (docs/decisions/workspaces.md). A start under way holds no process yet, but will, so it counts;
    /// <paramref name="except"/> is the pane asking, counted over its own workspace's tabs, which since Resume all stopped
    /// showing each workspace in turn (December 13, 2026) need not be the current one. A sub-agent a lead has reserved a slot for
    /// has no pane yet but will have one in the lead's workspace, so it counts too.
    /// </summary>
    private int LiveOrStarting(SessionPane? except = null)
    {
        var panes = (except is not null && HostOf(except) is { } asking && WorkspaceOf(asking) is { } workspace ? HostsOf(workspace) : StripHosts).SelectMany(host => host.Panes).ToList();
        return panes.Count(item => item != except && (item.IsRunning || item.Status == PaneStatus.Starting || item.Resuming || _paneTeams.GetValueOrDefault(item.Descriptor.Id)?.Launching == true))
            + panes.Sum(item => _paneTeams.GetValueOrDefault(item.Descriptor.Id)?.Reserved ?? 0);
    }

    /// <summary>Whether the pane is gone, or its close or its tab's has begun.</summary>
    private bool Leaving(SessionPane pane) => HostOf(pane) is not { } host || host.Closing || _closingTabs.Contains(host.Item) || _closingPanes.Contains(pane);

    /// <summary>A request that found its pane started by another: both requests, the pane, and where this one waited, for the notice and the log.</summary>
    private StartConflict StartConflictOf(SessionPane pane, StartRequest request, PaneStartedException started, TimeSpan? refresh, TimeSpan? checks)
    {
        var host = HostOf(pane);
        return new StartConflict
        {
            Request = request, Holder = started.Holder, Running = started.Running, Agent = Theme.PaneAgentName(pane.Descriptor, _preferences.Agents),
            Tab = host is null ? null : DisplayTitle(host.Saved), PaneNumber = host is null ? 1 : host.Panes.IndexOf(pane) + 1, PaneCount = host?.Panes.Count ?? 1,
            SessionId = pane.Descriptor.SessionId, ProcessId = started.ProcessId, ProcessStartedAt = started.ProcessStartedAt,
            Refresh = refresh, Checks = checks, Now = DateTimeOffset.UtcNow
        };
    }

    /// <param name="elsewhere">For a shell, the WSL distribution it runs in; an agent of a distribution's runs in its own. <paramref name="directory"/> is then a folder there, or one of this PC's drives as it is mounted there. Null for this PC.</param>
    /// <param name="scratch">The user chose Open in Scratch for it (<see cref="OfferFolderAsync"/>).</param>
    /// <param name="yolo">The user ticked YOLO for this session (<see cref="YoloLaunch"/>).</param>
    private async Task<SessionPane?> StartNewAsync(string agentId, string directory, SplitTarget? target = null, string? title = null, HostTarget? elsewhere = null, bool scratch = false, bool yolo = false)
    {
        // The folder, the plugin's turn and a distribution can each take a while: where the user goes meanwhile counts.
        var asked = _keyboardMoves.Count;
        var from = _activePane;
        var went = false;
        var definition = _preferences.Agents.FirstOrDefault(agent => agent.Id == agentId);
        if (yolo && !_preferences.AllowYoloMode) throw new InvalidOperationException(YoloLaunch.OffText);
        if (yolo && (definition is null || YoloLaunch.Flags(definition.ToolId) is null)) throw new InvalidOperationException(AgentName(agentId) + " has no YOLO mode.");
        if (definition?.Host is { Kind: HostKind.Wsl } its) elsewhere ??= its;
        else RequireThisPc(null, definition);
        if (elsewhere is { IsLocal: false })
        {
            if (agentId != "shell" && definition?.Host != elsewhere) throw new InvalidOperationException(AgentName(agentId) + " cannot be started on " + elsewhere + ".");
            // Whether it is there, its own bridge says (ConnectWslPaneAsync); this PC is not asked about a path of another host's.
            directory = HostPicker.FolderOn(RequireWslOn(elsewhere), directory) ?? throw new DirectoryNotFoundException("The working folder must be a full Linux path, or a folder on a drive " + elsewhere.Name + " can reach.");
        }
        else
        {
            // Found a moment ago, it may answer no more: this look has an end too.
            var found = Path.IsPathFullyQualified(directory) ? await FolderFinder.FindAsync(directory, FolderFinder.PatienceFor(directory)) : LaunchFolder.NoPath;
            if (found == LaunchFolder.Looking) throw new IOException("The folder does not answer: " + directory);
            if (found != LaunchFolder.Stands) throw new DirectoryNotFoundException("The working folder must be an existing full path.");
        }
        if (definition is null && agentId != "shell") throw new InvalidOperationException(AgentName(agentId) + " is not set up in Settings.");
        // Before the pane is made, so that none stands there empty for as long as the plugin takes; what the wait may have changed is asked below.
        using var plugin = await AgyStartTurnAsync(agentId, definition?.Host);
        if (_closing) return null;
        if (!AgentOn(agentId)) throw new InvalidOperationException(AgentName(agentId) + " is off in Settings → Agents.");
        if (definition is { Host: null }) RequireHome(agentId, definition.HistoryDirectory);
        if (LiveOrStarting() >= ResumeAll.LiveLimit) throw new InvalidOperationException($"The limit is {ResumeAll.LiveLimit} panes running at once across a workspace's tabs.");
        var id = FreshStart.NewIdentity(definition?.ToolId ?? agentId, DateTimeOffset.UtcNow);
        var saved = new SavedPane(Guid.NewGuid().ToString("N"), agentId, title ?? (agentId == "shell" && elsewhere is { IsLocal: false } ? elsewhere.Name + " · " + Paths.Leaf(directory) : NewTitle(agentId, directory)), directory, definition?.HistoryDirectory ?? "", id, Unsaved: agentId != "shell", Host: elsewhere ?? definition?.Host) { Yolo = yolo, ViewMode = _preferences.DefaultPaneView };
        var tabTitle = saved.Title;
        SessionPane pane;
        // A tab that began closing, or closed, while the new-session dialog was up, or whose pane to split has gone, gets a tab of its own instead.
        if (target is not null && CanSplit(target))
        {
            var into = target.Host;
            went = WentToAnotherPane(into, from, target.Pane);
            pane = AddPane(into, saved, target.Pane, target.Direction);
            _tabs.SelectedItem = into.Item;
        }
        else
        {
            RequirePlace(saved.FolderKey, scratch);
            var made = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), tabTitle, [saved]));
            pane = made.Panes[0];
            // The tab goes to its folder's workspace, the strip following (the folder decides; docs/decisions/workspaces.md), or to Scratch when the user said so.
            PlaceTab(made, scratch: scratch);
        }
        pane.AskStart(asked);
        if (!went) SetActivePane(pane);
        SaveLayout();
        var launchedAt = DateTimeOffset.UtcNow;
        // Begun when it is, not when its distribution was asked for, which may have had to start and is asked about its theme: its session is found by the time.
        Task StartAsync(TerminalLaunchRequest launch)
        {
            launchedAt = DateTimeOffset.UtcNow;
            return pane.StartAsync(launch, new("a new session", launchedAt), () => !CloseDecided(pane), takeSpare: () => _terminalPool?.Take(launch.Light), refusal: () => BeginPane(pane, launch, YoloLaunch.OffText));
        }
        try
        {
            // Its launch too is refused in a folder that is being removed (LeadArguments), and leaves no pane behind.
            var request = RunsInWsl(saved) ? null : agentId == "shell" ? CreateShellRequest(NewShellArguments, directory) with { Light = LightTerminals } : await NewSessionLaunchAsync(definition!, saved, pane);
            await (request is not null ? StartAsync(request) : StartInWslAsync(pane, StartAsync, definition is null ? null : on => WslPlan(definition, on, pane)));
        }
        // Closed, or SIC quit, while its terminal waited for its tab to be shown: nothing started, nothing to report.
        catch (OperationCanceledException) when (Leaving(pane) || CloseDecided(pane)) { return null; }
        // Nothing began, so there is no conversation to come back to: a placeholder left behind would offer a Resume that
        // looks for a session that was never saved. The pane goes, and the error is reported by the caller.
        catch (Exception exception) when (!pane.IsRunning && HostOf(pane) is { } failed)
        {
            // No close of the user's: what they type on is meant for this pane, and a shell beside it holds the keyboard it is given. Only the one they split, and type in still, keeps it.
            await ClosePaneAsync(failed, pane, decided: true, startFailed: true, splitOf: target?.Pane);
            throw new InvalidOperationException("The new " + Theme.PaneAgentName(saved, _preferences.Agents) + " session did not start: " + exception.Message, exception);
        }
        finally { pane.EndAsk(); }
        if (agentId != "shell") { BindCreated(pane, definition!, launchedAt); pane.Proof.BeganEmpty(); }
        return pane;
    }

    /// <summary>Whether the pane to split is still there, in a tab that stays open and has room for another.</summary>
    private bool CanSplit(SplitTarget target) => target.Host is { Closing: false } into && _open.ContainsKey(into.Item) && !_closingTabs.Contains(into.Item) && into.Panes.Count < PaneLayout.MaxPanes && into.Panes.Contains(target.Pane);

    /// <summary>Whether the user went from <paramref name="from"/>, the active pane as they asked for a split, to another of the tab shown while the split was made ready. Not where that pane closed, or a start moved the keyboard.</summary>
    /// <param name="split">The pane to split, which they were in or named.</param>
    private bool WentToAnotherPane(TabHost into, SessionPane? from, SessionPane split) =>
        SelectedHost == into && from is not null && into.Panes.Contains(from) && _activePane is { } now && now != from && now != split && now is not { FocusedByStart: true, Chosen: false };

    /// <summary>What a new session's pane and tab are called until the conversation has a title: the agent and the folder's name.</summary>
    private string NewTitle(string agentId, string directory) => AgentName(agentId) + " · " + Paths.Leaf(directory);

    /// <summary>The launch of a new session under the pane's identity (<see cref="FreshStart.NewIdentity"/>).</summary>
    /// <param name="effort">The effort and model chosen for an agent asked for a second opinion; null for any other.</param>
    private async Task<TerminalLaunchRequest> NewSessionLaunchAsync(AgentDefinition definition, SavedPane saved, SessionPane? pane = null, Sic.Core.Teams.SpawnEffort? effort = null)
    {
        // Off the UI thread: the user's status line is looked for in the folder, which may be on a slow network or WSL path.
        if (pane is not null) GiveCliPath(pane);
        var lead = pane is not null && EquipsLead(pane, definition);
        var settings = await Task.Run(() => LaunchSettings(definition, saved.WorkingDirectory, lead));
        // Closed during that look: no lead's record or run is made for a pane that is gone.
        if (pane is not null && (pane.IsGone || CloseDecided(pane))) throw new OperationCanceledException("The pane closed before its terminal started.");
        var leads = LeadArguments(pane, definition, out var run, statusLine: settings.StatusLine);
        return AgentLaunchBuilder.Build(AgentDetection.PowerShellPath, definition, saved.WorkingDirectory,
            newSessionId: AgentAdapters.Of(definition).AssignsSessionId ? saved.SessionId : null, extraArguments: Joined(settings.Arguments, leads), effort: effort, light: settings.Light, yolo: saved.Yolo) with { Run = run };
    }

    /// <summary>Two lists of launch options as one; null when both are.</summary>
    private static string[]? Joined(string[]? first, string[]? second) => first is null ? second : second is null ? first : [.. first, .. second];

    /// <summary>Links a new Codex or Antigravity session to its saved conversation once the agent has written it.</summary>
    private void BindCreated(SessionPane pane, AgentDefinition definition, DateTimeOffset launchedAt)
    {
        // A new conversation of the agent's own naming, whatever the pane was linked to before.
        if (!AgentAdapters.Of(definition).AssignsSessionId) pane.Proof.NamesItsOwn();
        if (definition.Host is not null)
        {
            if (AgentAdapters.Of(definition).AssignsSessionId) return;
            UpdateStatus("New " + definition.Name + " session · it is linked to its saved conversation once the first message is sent");
            _ = BindCreatedOnHostAsync(pane, definition, launchedAt);
            return;
        }
        if (definition.ToolId == "codex")
        {
            UpdateStatus(_paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadMark is null
                ? "New Codex session · it is linked to its saved conversation once the first message is sent"
                : "New Codex lead session · it is linked to its saved conversation once its first turn records SicTerm's rules");
            _ = BindCreatedCodexAsync(pane, definition, launchedAt);
        }
        if (definition.ToolId == "agy")
        {
            UpdateStatus(_paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadMark is null
                ? "New Antigravity session · it is linked to its saved conversation once the first message is sent"
                : "New Antigravity lead session · it is linked to its saved conversation once it lists the panes, or its status line reports");
            _ = BindCreatedAgyAsync(pane, definition, launchedAt);
        }
    }

    /// <summary>
    /// Starts the pane's session again in its folder, under the identity it has (<see cref="FreshStart"/>): an unsaved session
    /// on resume, or one Start new session here has just given a new identity. A pane without the identity its agent needs
    /// (a Claude Code or OpenCode pane with no session ID) is given one.
    /// </summary>
    /// <param name="team">For a sub-agent's pane, what it was limited to, which holds for its session begun again too; null for any other.</param>
    /// <param name="unsaved">The pane is an unsaved session resumed, which the status bar explains; otherwise Start new session here.</param>
    /// <param name="effort">The effort and model chosen for an agent asked for a second opinion; null for any other.</param>
    private async Task<bool> StartAgainAsync(SessionPane pane, AgentDefinition definition, StartRequest request, TeamResume? team, bool unsaved, Sic.Core.Teams.SpawnEffort? effort = null)
    {
        var saved = pane.Descriptor;
        // A pane whose conversation was removed from SicTerm starts nothing under its id; Start new session here gives it a new
        // one first, which clears the record (SessionPane.UpdateIdentity).
        if (saved.RemovedFromSicTerm && saved.AgentId != "shell") throw Refused(pane);
        // Nor one the catalog records as removed from SicTerm, should the descriptor have missed it; the descriptor learns it here.
        if (saved.AgentId != "shell" && await Task.Run(() => FreshStart.Refusal(saved, DeletedInCatalog)) is not null)
        {
            if (!pane.Descriptor.RemovedFromSicTerm) { pane.NoteDeletedFromSicTerm(); SaveLayout(); }
            throw Refused(pane);
        }

        // The identity the tool it starts needs (FreshStart.ForRestart): an agent the user defined to start Claude Code, OpenCode or
        // Grok gets that tool's kind of ID, whatever the agent's own id.
        // A Grok session already under the pane's id, one with no turn yet, holds nothing, and Grok refuses --session-id for it: the
        // pane gets a new id. The id is kept only when its folder is known absent (GrokHistoryReader.IdTaken).
        var elsewhere = RunsInWsl(saved);
        var idTaken = definition.ToolId == "grok" && (elsewhere ? saved.SessionId is { } grokId && await _hostHistory.IsTakenAsync(definition, grokId, _lifetime.Token)
            : await Task.Run(() => GrokHistoryReader.IdTaken(definition.HistoryDirectory, saved.SessionId)));
        if (FreshStart.ForRestart(saved, definition.ToolId, DateTimeOffset.UtcNow, idTaken) is var restarted && restarted != saved)
        {
            saved = restarted;
            pane.UpdateIdentity(saved);
            SaveLayout();
        }
        var launch = elsewhere || team is not null ? null : await NewSessionLaunchAsync(definition, saved, pane, effort);
        var launchedAt = DateTimeOffset.UtcNow;
        // Asked again on the worker right before the process is made: a removal recorded on the pane meanwhile calls it off.
        Task StartAsync(TerminalLaunchRequest ready)
        {
            launchedAt = DateTimeOffset.UtcNow;
            return StartTerminalAsync(pane, ready, request, () => FreshStart.Refusal(pane.Descriptor, DeletedInCatalog));
        }
        try
        {
            await (team is not null ? StartTeamPaneAsync(pane, team, null, StartAsync)
                : launch is null ? StartInWslAsync(pane, StartAsync, on => WslPlan(definition, on, pane, effort: effort)) : StartAsync(launch));
        }
        catch (InvalidOperationException exception) when (exception.InnerException is StartRefusedException { Message: ResumeSource.RemovedFromSicTermText }) { throw Refused(pane); }
        // Once it runs, whatever else came of the start.
        finally
        {
            if (pane.IsRunning && ChildLink.BeganAgain(pane.Descriptor, launchedAt) is { Team: { } record } began && began != pane.Descriptor) { pane.UpdateIdentity(began); pane.KeepTeam(record); _ = _saveLayout.SaveNowAsync(); }
        }
        BindCreated(pane, definition, launchedAt);
        // An unsaved session's transcript may be missing rather than not begun, and a sub-agent's is its lead's.
        if (!unsaved && team is null) pane.Proof.BeganEmpty();
        SaveLayout();
        RefreshConversationRows();
        if (pane.IsRunning && unsaved) UpdateStatus(AgentName(saved.AgentId) + " resumed in " + Paths.Leaf(saved.WorkingDirectory) + " · no session history to restore");
        else if (pane.IsRunning && definition.ToolId is not ("codex" or "agy")) UpdateStatus("New " + AgentName(saved.AgentId) + " session in " + Paths.Leaf(saved.WorkingDirectory));
        return pane.IsRunning;
    }

    /// <summary>
    /// The refusal of a start for a pane whose conversation was removed from SicTerm: its placeholder is drawn again, in place of an exited
    /// terminal too, saying so with Resume off, and the error says what happened. Nothing was started.
    /// </summary>
    private InvalidOperationException Refused(SessionPane pane)
    {
        pane.ReturnToPlaceholder();
        if (pane.Terminal is null && pane.ConversationKey is { } key) ShowSavedPreview(pane, key);
        return new InvalidOperationException(ResumeSource.RemovedFromSicTermText);
    }

    /// <summary>Whether the catalog records the conversation <paramref name="key"/> as removed from SicTerm and not imported since; off the UI thread.</summary>
    private bool DeletedInCatalog(string key) => _catalog.DeletedKeys([key]).Count > 0;

    /// <summary>
    /// The placeholder's Start new session here: a new session of the pane's agent in the pane's folder, in the pane, under a
    /// new identity. The conversation the pane held, if any, is left in its history and in Sessions.
    /// </summary>
    private async Task StartNewHereAsync(SessionPane pane)
    {
        // The new identity is given inside the pane's single start: a second click while it runs joins that start, rather than
        // giving the pane another ID while the launch built for the first runs under it.
        pane.AskStart(_keyboardMoves.Count);
        try
        {
            await pane.ResumeOnceAsync(async () =>
            {
                // After the start is recorded as under way, so the placeholder drawn again below shows Start new session here off.
                await Task.Yield();
                var saved = pane.Descriptor;
                if (!AgentOn(saved.AgentId)) throw new InvalidOperationException(AgentName(saved.AgentId) + " is off in Settings → Agents.");
                var definition = _preferences.Agents.Single(agent => agent.Id == saved.AgentId);
                if (RunsInWsl(saved))
                {
                    RequireWslAgent(saved with { HistoryDirectory = definition.HistoryDirectory }, definition);
                    // Before the pane lets go of the conversation it has: one whose distribution does not answer keeps it.
                    try { await ConnectWslPaneAsync(pane); }
                    catch { if (!pane.IsRunning) ReleaseWslPane(pane); throw; }
                }
                else
                {
                    RequireThisPc(saved, definition);
                    RequireHome(saved.AgentId, definition.HistoryDirectory);
                }
                var renewed = FreshStart.Renewed(saved, NewTitle(saved.AgentId, saved.WorkingDirectory), definition.HistoryDirectory, DateTimeOffset.UtcNow, definition.ToolId);
                // The conversation it leaves is in Sessions still, and is a sub-agent's as one whose pane was closed.
                KeepRecord(pane);
                var consult = pane.Descriptor.Consult;
                pane.UpdateIdentity(renewed);
                if (consult is not null) EndConsult(pane, consult, another: true);
                // Another conversation: the tasks and the rules given were the one's before it.
                pane.KeepNotes(renewed.Tasks, null);
                // The user's own session: the pane leaves the team it was a sub-agent of.
                LeaveTeam(pane);
                if (HostOf(pane) is { } host)
                {
                    host.Saved = host.Saved with { Panes = host.Panes.Select(item => item.Descriptor).ToList() };
                    if (host.Panes.Count == 1) host.Saved = host.Saved with { Title = renewed.Title };
                    host.Item.Tag = host.Saved;
                    RefreshTabStatus(host);
                    PaintTab(host);
                }
                pane.RefreshPreview();
                SaveLayout();
                return await StartPaneAsync(pane, new("the pane's Start new session here button", DateTimeOffset.UtcNow), again: true);
            });
        }
        catch (Exception exception) { ShowError(exception.Message); pane.RefreshPreview(); }
        finally { pane.EndAsk(); }
    }

    /// <summary>
    /// Codex names nothing at launch and writes its rollout, with the session ID, when the first message is sent. This watches
    /// the sessions home for the rollout of a session started in the pane's folder after the launch, for as long as the pane
    /// runs unlinked, and binds the pane to it, so the tab's name and color follow the conversation and it can be resumed. A lead
    /// pane's launch mark, which its rollout records with SicTerm's rules at the first turn (<see cref="CodexSessions.LeadEvidenceOf"/>),
    /// names its session exactly, whatever else began in the folder; a rollout that holds another pane's mark is never this pane's.
    /// A marked pane is linked by nothing else, and stays unlinked while its rollout cannot tell. A pane without a mark takes the
    /// one rollout that cannot tell by the folder and the time, once it is a few seconds old, and that link is recorded as a guess
    /// (<c>PaneTeam.LinkGuessed</c>). The link is checked again just before it is made: a session another pane linked meanwhile is that pane's.
    /// </summary>
    private async Task BindCreatedCodexAsync(SessionPane pane, AgentDefinition agent, DateTimeOffset launchedAt)
    {
        try
        {
            while (pane.IsRunning && pane.Descriptor.SessionId is null && !_lifetime.IsCancellationRequested)
            {
                await Task.Delay(2000, _lifetime.Token);
                if (!pane.IsRunning || pane.Descriptor.SessionId is not null || KnowsItsSession(pane)) return;
                var directory = pane.Descriptor.WorkingDirectory;
                var bound = AllPanes.Select(item => item.Descriptor.SessionId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                var mark = _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadMark;
                var found = await Task.Run(() => CodexSessions.FindCreated(agent, directory, launchedAt, bound)
                    .Select(rollout => (Rollout: rollout, Of: CodexSessions.LeadEvidenceOf(rollout.Path, mark))).ToList());
                if (found.Count == 0) continue;
                CodexRollout created;
                var guessed = false;
                if (found.Where(item => item.Of == SessionEvidence.Ours).OrderBy(item => item.Rollout.StartedAt).LastOrDefault().Rollout is { } ours) created = ours;
                // A lead pane SicTerm marked is linked only by its mark: until its session's record holds it, the pane stays unlinked.
                else if (mark is not null) continue;
                else
                {
                    var open = found.Where(item => item.Of == SessionEvidence.Unknown).Select(item => item.Rollout).ToList();
                    if (open.Count == 0 || open.Any(rollout => rollout.StartedAt > DateTimeOffset.UtcNow.AddSeconds(-3))) continue;
                    if (open.Count > 1) throw new InvalidDataException("More than one Codex session started in this folder. Link on the pane picks the right one.");
                    created = open[0];
                    guessed = true;
                }
                if (!pane.IsRunning || pane.Descriptor.SessionId is not null || KnowsItsSession(pane)) return;
                // Another pane linked to it while the rollouts were read: it is that pane's.
                if (AllPanes.Any(item => item != pane && string.Equals(item.Descriptor.SessionId, created.SessionId, StringComparison.OrdinalIgnoreCase))) continue;
                if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { } linkedTeam) linkedTeam.LinkGuessed = guessed;
                if (!guessed) pane.Proof.ProvedFromStart(created.SessionId);
                pane.UpdateIdentity(pane.Descriptor with { SessionId = created.SessionId, HistoryDirectory = agent.HistoryDirectory });
                _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.Conversation.Bind(created.SessionId);
                if (HostOf(pane) is { } host) { AdoptIdentity(host, pane, TabLabels.Key(agent.Id, created.SessionId)); RefreshTabStatus(host); PaintTab(host); }
                SaveLayout();
                UpdateStatus("Codex session linked · " + created.SessionId);
                await RefreshHistoryAsync();
                RefreshConversationRows();
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { SayNotLinked(pane, "The new Codex session was not linked: " + exception.Message); }
    }

    /// <summary>A new session was not told from others by the folder and the time. That is an error where Link is the only way left, and a line in the log for a sub-agent's, which its first request tells (<see cref="LinkVerified"/>).</summary>
    private void SayNotLinked(SessionPane pane, string text)
    {
        if (_closing) return;
        if (ChildLink.IsFoundByRequest(pane.Descriptor)) Diagnostics.Log($"teams: {pane.Descriptor.Id}: {text}");
        else ShowError(text);
    }

    /// <summary>
    /// agy names nothing at launch either: it makes the conversation, and its ID, with the first prompt. Its status line, which
    /// SicTerm runs for the panes it starts, reports the ID with the pane's own (<see cref="ContextWrittenAsync"/>), and that
    /// links the pane at once; this is the fallback for a pane started with the usage-limits setting off, or a status line that
    /// did not run: every two seconds, history.jsonl for a conversation begun in the pane's folder since the launch
    /// (<see cref="AgyHistoryReader.FindCreated"/>), for as long as the pane runs unlinked. A lead pane's launch mark, once its
    /// conversation has called ls (<see cref="AgyHistoryReader.LeadEvidenceOf"/>), names it exactly, and such a pane is linked by
    /// nothing else: it stays unlinked until then. A pane without a mark takes the one conversation that cannot tell by the folder
    /// and the time, and that link is recorded as a guess (<c>PaneTeam.LinkGuessed</c>).
    /// </summary>
    private async Task BindCreatedAgyAsync(SessionPane pane, AgentDefinition agent, DateTimeOffset launchedAt)
    {
        try
        {
            while (pane.IsRunning && pane.Descriptor.SessionId is null && !_lifetime.IsCancellationRequested)
            {
                await Task.Delay(2000, _lifetime.Token);
                if (!pane.IsRunning || pane.Descriptor.SessionId is not null || KnowsItsSession(pane)) return;
                var directory = pane.Descriptor.WorkingDirectory;
                var bound = AllPanes.Select(item => item.Descriptor.SessionId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                var mark = _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadMark;
                var paneId = pane.Descriptor.Id;
                var found = await Task.Run(() => AgyHistoryReader.FindCreated(agent, directory, launchedAt, bound)
                    .Select(id => (Id: id, Of: AgyHistoryReader.LeadEvidenceOf(agent, id, mark, paneId))).ToList());
                if (found.Count == 0) continue;
                var ours = found.LastOrDefault(item => item.Of == SessionEvidence.Ours).Id;
                // A lead pane SicTerm marked is linked only by its mark (or its status line): never by the folder and the time.
                var open = mark is null ? found.Where(item => item.Of == SessionEvidence.Unknown).Select(item => item.Id).ToList() : new List<string>();
                if (ours is null && open.Count == 0) continue;
                if (ours is null && open.Count > 1) throw new InvalidDataException("More than one Antigravity session started in this folder. Link on the pane picks the right one.");
                if (!pane.IsRunning || pane.Descriptor.SessionId is not null || KnowsItsSession(pane)) return;
                var chosen = ours ?? open[0];
                // Another pane linked to it while the history was read: it is that pane's.
                if (AllPanes.Any(item => item != pane && string.Equals(item.Descriptor.SessionId, chosen, StringComparison.OrdinalIgnoreCase))) continue;
                if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { } linkedTeam) linkedTeam.LinkGuessed = ours is null;
                if (ours is not null) pane.Proof.ProvedFromStart(ours);
                LinkCreated(pane, agent, chosen);
                await RefreshHistoryAsync();
                RefreshConversationRows();
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { SayNotLinked(pane, "The new Antigravity session was not linked: " + exception.Message); }
    }

    /// <summary>
    /// Links a new session of a distribution's agent that names its own (Codex, Antigravity), as the two above do on this PC: the
    /// distribution is asked for the one begun in the pane's folder since the launch, by its own clock, for as long as the pane runs
    /// unlinked. While it is not connected nothing is known, and it is asked again. Two that could be the pane's link neither, and neither
    /// is linked while another unlinked pane of the agent runs in the folder, whose session it may be (<see cref="CreationClaims"/>): Link on
    /// the pane is then the way, or the status line, which names its pane.
    /// </summary>
    private async Task BindCreatedOnHostAsync(SessionPane pane, AgentDefinition agent, DateTimeOffset launchedAt)
    {
        var claim = _hostCreations.Enter(pane.Descriptor.Id, agent.Id, HostPath.KeyOf(agent.Host, pane.Descriptor.WorkingDirectory), launchedAt);
        var told = false;
        bool Unlinked() => !_lifetime.IsCancellationRequested && _hostCreations.Holds(claim) && pane.IsRunning && pane.Descriptor.SessionId is null && HostOf(pane) is not null && !KnowsItsSession(pane);
        // The same id under another agent is another conversation: two distributions can hold copies of one home. One a pane has had stays that
        // pane's, closed or not.
        bool Bound(string sessionId) => AllPanes.Any(item => item != pane && item.Descriptor.AgentId == agent.Id && item.Descriptor.SessionId == sessionId) || _hostCreations.TakenOf(agent.Id).Contains(sessionId);
        try
        {
            for (var attempt = 0; Unlinked(); attempt++)
            {
                await Task.Delay(attempt < 60 ? 2000 : 5000, _lifetime.Token);
                if (!Unlinked()) return;
                var ahead = _bridges.ClockOf(agent.Host!)?.Best is { } clock ? TimeSpan.FromMicroseconds(clock.Offset) : TimeSpan.Zero;
                var bound = AllPanes.Where(item => item.Descriptor.AgentId == agent.Id).Select(item => item.Descriptor.SessionId).OfType<string>().Concat(_hostCreations.TakenOf(agent.Id)).ToHashSet(StringComparer.Ordinal);
                var since = claim.Since;
                var (found, complete) = await _hostHistory.FindCreatedAsync(agent, pane.Descriptor.WorkingDirectory, CreationClaim.SearchFrom(agent.ToolId, since) + ahead, bound, _lifetime.Token);
                if (!Unlinked()) return;
                var created = found.Where(conversation => !Bound(conversation.SessionId)).ToList();
                if (!_hostCreations.IsAlone(claim))
                {
                    if (created.Count == 0 || told) continue;
                    told = true;
                    if (!ChildLink.IsFoundByRequest(pane.Descriptor)) UpdateStatus("New " + HostLabels.Named(agent.Name, agent.Host) + " session not linked · another unlinked pane shares its folder; Link on the pane picks the right one");
                    continue;
                }
                // Another pane there ended while the distribution was asked: what was found may be from before that.
                if (claim.Since != since) continue;
                // Codex may be writing a second one's first lines: what is a few seconds old waits.
                if (!complete || created.Count == 0 || agent.ToolId == "codex" && created.Any(conversation => conversation.StartedAt > DateTimeOffset.UtcNow.AddSeconds(-3) + ahead)) continue;
                if (created.Count > 1) throw new InvalidDataException("More than one " + agent.Name + " session started in this folder. Link on the pane picks the right one.");
                LinkCreated(pane, agent, created[0].SessionId);
                await RefreshHistoryAfterCurrentAsync();
                RefreshConversationRows();
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { SayNotLinked(pane, "The new " + HostLabels.Named(agent.Name, agent.Host) + " session was not linked: " + exception.Message); }
        finally
        {
            // One that was given up still runs unlinked, and what begins in the folder may be its own until it ends.
            try { while (Unlinked()) await Task.Delay(1000, _lifetime.Token); } catch (OperationCanceledException) { }
            _hostCreations.Leave(claim, pane.Descriptor.SessionId, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>Whether a sub-agent's session is known: the folder and the time say nothing then, also while another pane has that session.</summary>
    private bool KnowsItsSession(SessionPane pane) => _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.KnownSession is not null;

    /// <summary>The panes of distributions whose new sessions are still to be linked.</summary>
    private readonly CreationClaims _hostCreations = new();

    /// <summary>Links a running pane that has no conversation yet to the one its agent has just made, so its tab follows it and it can be resumed.</summary>
    private void LinkCreated(SessionPane pane, AgentDefinition agent, string sessionId)
    {
        pane.UpdateIdentity(pane.Descriptor with { SessionId = sessionId, HistoryDirectory = agent.HistoryDirectory });
        _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.Conversation.Bind(sessionId);
        if (HostOf(pane) is { } host) { AdoptIdentity(host, pane, TabLabels.Key(agent.Id, sessionId)); RefreshTabStatus(host); PaintTab(host); }
        SaveLayout();
        UpdateStatus(agent.Name + " session linked · " + sessionId);
    }
}
