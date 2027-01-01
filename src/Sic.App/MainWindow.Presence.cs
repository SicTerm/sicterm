using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Path = System.IO.Path;

namespace Sic.App;

/// <summary>What the tabs show of their panes: the status dots and their blink, the tab mark, each tab's presence, and the ready chime.</summary>
internal sealed partial class MainWindow
{
    // The dots that want the user blink together on one timer at the terminal cursor's cadence (StateDots.BlinkHalf), unless
    // Settings → Alerts → Steady dots has them hold still; off the beat they dim rather than vanish, and only as far as the surface under them leaves them readable (PanelColors.DimOn).
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _blinkTimer;
    private bool _blinkOffBeat;
    /// <summary>Whether any dot is blinking: a tab out of view wants the user or holds an unseen result. For verification.</summary>
    internal bool Blinking => _blinkTimer is { IsRunning: true };

    /// <summary>
    /// Whether the tab's dot blinks: Your turn and Done are only ever shown out of view and blink; Needs you and Failed, which the
    /// agent itself reported, show in view too, where they hold still, since nothing blinks beside the terminal being read
    /// (docs/decisions/state-dots.md, docs/decisions/program-status.md).
    /// </summary>
    private bool Blinks(TabHost host) => host.Presence switch
    {
        PaneState.Attention or PaneState.Done => true,
        PaneState.Blocked or PaneState.Error => !(ReferenceEquals(host, SelectedHost) && WindowInView),
        _ => false
    };

    /// <summary>Starts or stops the blink as the tabs stand: called whenever a tab's dot is repainted or the status is updated.</summary>
    private void RefreshBlink()
    {
        var wanted = !_preferences.SteadyDots && _open.Values.Any(host => Blinks(host) && host.Dot.Visibility == Visibility.Visible);
        if (!wanted)
        {
            _blinkTimer?.Stop();
            _blinkOffBeat = false;
            foreach (var host in _open.Values) host.Dot.Opacity = 1;
            RefreshSwitcherStates();
            RefreshElsewhereMark();
            return;
        }
        if (_blinkTimer is null)
        {
            _blinkTimer = DispatcherQueue.CreateTimer();
            _blinkTimer.Interval = StateDots.BlinkHalf;
            _blinkTimer.Tick += (_, _) => { if (_closing) { _blinkTimer?.Stop(); return; } if (_inSizeMove) return; _blinkOffBeat = !_blinkOffBeat; ApplyBlink(); };
        }
        if (!_blinkTimer.IsRunning) _blinkTimer.Start();
        ApplyBlink();
    }

    /// <summary>Every blinking dot on the beat or off it, in step; any other dot at full opacity.</summary>
    private void ApplyBlink()
    {
        foreach (var host in _open.Values) host.Dot.Opacity = _blinkOffBeat && Blinks(host) ? host.Status.Shown == StatusMark.NeedsYou ? host.Paint.NeedsYouDim : host.Paint.YourTurnDim : 1;
        // The open workspace switcher's dots, and the indicator's mark for the other workspaces, blink on the same beat.
        RefreshSwitcherStates();
        RefreshElsewhereMark();
    }

    private void RefreshTabStatus(TabHost host) => RefreshTabStatus([host]);

    /// <summary>These tabs' states drawn again, and once after them all what shows every tab's: the blinking marks and the sidebar's rows.</summary>
    private void RefreshTabStatus(IReadOnlyCollection<TabHost> hosts)
    {
        foreach (var host in hosts) PaintTabStatus(host);
        RefreshBlink();
        RefreshWorkspaceStates();
    }

    private void PaintTabStatus(TabHost host)
    {
        // A tab between its panes leaving and its own removal (a move) has nothing to show.
        if (host.Panes.Count == 0) return;
        var session = host.Session;
        host.Shown = host.Panes.Select(pane => pane.Session).ToList();
        // The user is wanted, or a result waits unseen: the tab says so in bold, and its dot takes the state's hue (docs/decisions/program-status.md).
        // Running and ready has no mark; the hover card and the tab's name say it.
        var mark = session.Mark;
        host.Status.Show(mark, host.Paint.Marks);
        host.Title.FontWeight = new Windows.UI.Text.FontWeight { Weight = (ushort)(StatusMarks.Wanted(mark) ? 600 : 400) };
        // A tab without a name of its own is called after its first pane, so a pane rename or close can change it; the strip trims
        // it at a word, the selected tab wider with Expand selected tab on (MainWindow.AutoTitles.cs).
        RefreshTabLabel(host);
        RefreshPinMarks(host);
        var state = session.Words == SidebarRows.Ready ? "Running" : session.Words;
        ShowTabCard(host, state);
        var spoken = HostTitle(host) + ", " + state;
        if (AutomationProperties.GetName(host.Item) != spoken) AutomationProperties.SetName(host.Item, spoken);
        RefreshTeamMark(host);
    }

    /// <summary>Re-reads each pane's tracker, rings the ready chime for a turn that ended, and repaints the tab and the status bar when anything changed.</summary>
    private void RefreshPresence(TabHost host)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pane in host.Panes) LookAtAgyPresence(pane);
        var before = host.Panes.Select(pane => pane.PresenceState).ToArray();
        var after = host.Panes.Select(pane => pane.RefreshPresence(now)).ToArray();
        foreach (var pane in host.Panes.ToArray()) LookAtAttention(pane);
        // A title the agent set on its terminal that has stood long enough names its pane from now (MainWindow.AutoTitles.cs).
        var renamed = AdvanceLiveTitles(host, now);
        string? endedIn = null;
        var ended = false;
        List<SessionPane>? finished = null;
        foreach (var pane in host.Panes)
        {
            if (!pane.TakeEndedTurn()) continue;
            (finished ??= []).Add(pane);
            if (!AlertGate.RingsReady(pane.PresenceState, _preferences.AttentionChime)) continue;
            ended = true;
            endedIn ??= ShownFolder(pane.Descriptor.FolderKey);
        }
        if (ended) RingReadyChime(endedIn);
        // An agent that writes its usage to its own log or database has done so by the time its turn ends: the pane's model and
        // context window are read again then, rather than at the timer's next tick. Claude Code's comes by its own file, and
        // Codex's rollout is watched too (WatchCodexRollouts); this is the fallback for a day folder the watcher had not found.
        // How often the session was compacted is counted again with them (RefreshPaneContextAsync), and for Claude Code by itself: its
        // file is written for the usage limits alone, which may not be shown. In view or not.
        for (var index = 0; index < host.Panes.Count; index++)
        {
            if (before[index] != PaneState.Working || after[index] == PaneState.Working) continue;
            if (host.Panes[index].Descriptor is { SessionId: { } session } descriptor)
            {
                var tool = ToolOfAgent(descriptor.AgentId);
                if (tool is "codex" or "opencode" or "agy" or "grok") _ = RefreshContextAsync(session);
                else if (tool == "claude") _ = RefreshPaneCompactionsAsync(host.Panes[index]);
            }
            // A turn's end is when an agent names its conversation: its title is read from its history shortly after (MainWindow.AutoTitles.cs).
            if (host.Panes[index].AwaitsAgentTitle) ScheduleTitleRefresh(host.Panes[index], TurnEndTitleDelays);
        }
        // A lead whose shown state changed (a clean end out of view showing as done, then seen) is looked at again for a wake.
        for (var index = 0; index < host.Panes.Count && index < before.Length && index < after.Length; index++)
            if (before[index] != after[index] && _paneTeams.GetValueOrDefault(host.Panes[index].Descriptor.Id) is { LeadId: null, Equipped: true })
                QueueWakeScan(host.Panes[index].Descriptor.Id);
        // A change of a pane's process or team repaints the tab as it comes (SessionPane.StatusChanged); its agent's is seen here.
        // Its words count too: an agent that waited for a permission and now waits for a sign-in is blocked as before.
        var same = before.SequenceEqual(after) && host.Panes.Select(pane => pane.Session).SequenceEqual(host.Shown);
        if (!same || renamed) RefreshTabStatus(host);
        // Its marks as they are drawn by now. A turn's end is one whether or not they had to be drawn anew: a bell during the work had
        // marked the tab already.
        foreach (var pane in finished ?? []) PulseMarks(host, pane);
        if (same) return;
        UpdateStatus();
        RefreshConversationRows();
        // A lead that starts or stops working changes Team Comms' status bar.
        UpdateWatchBar();
    }

    // Whether the window is the active one, from its Activated events; in view also needs it shown and not minimized.
    private bool _windowActive;
    // The smoke cannot count on its window being in the foreground of a PC in use, so it says itself whether it is.
    private bool _smokeWindowActive = true;

    /// <summary>
    /// Whether the user can be watching the window: it is active (or only a window nobody sees, or one of its panes' programs,
    /// took that from it: <see cref="ReadFrontWindow"/>), shown and not minimized. A pane is in view when its tab is
    /// the selected one in such a window; a turn that ends there is being watched, so it neither asks for attention nor rings
    /// the chime (<see cref="PresenceTracker.Selected"/>).
    /// </summary>
    internal bool WindowInView => (_options.SmokeTest ? _smokeWindowActive : _windowActive || _frontKeepsWatched) && WindowShown;

    /// <summary>For the smoke: makes the window count as active or not, whatever Windows says.</summary>
    internal void SetSmokeWindowActive(bool active) { _smokeWindowActive = active; RefreshInView(); }

    private void WatchWindowInView()
    {
        Activated += (_, args) =>
        {
            _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            if (!_windowActive) _themes?.Forget();
            _frontRead = null;
            ReadFrontWindow();
            RefreshInView();
        };
        AppWindow.Changed += (_, args) => { if (args.DidVisibilityChange || args.DidPresenterChange) RefreshInView(); };
    }

    // While the window is not the active one: the window in front when last read, and whether it leaves SicTerm watched
    // (FrontWindow.KeepsWatched). A pane's program can take the active window to a window nobody sees, its pseudoconsole's.
    private nint? _frontRead;
    private bool _frontKeepsWatched;

    /// <summary>
    /// Reads the window in front while SicTerm's is not the active one, and whether the user can still be watching SicTerm
    /// (<see cref="FrontWindow.KeepsWatched"/>): read as the window is deactivated and with every presence check after it, since
    /// a window that took the active one and went leaves no event of SicTerm's. True when the answer changed. Each window in
    /// front is judged once; one that keeps SicTerm watched is logged, naming its process.
    /// </summary>
    private bool ReadFrontWindow()
    {
        var before = _frontKeepsWatched;
        if (_windowActive || _options.SmokeTest) { _frontRead = null; _frontKeepsWatched = false; return before; }
        var (handle, front) = FrontWindows.Read();
        if (_frontRead == handle) return false;
        _frontRead = handle;
        var parents = new Lazy<Dictionary<int, int>>(FrontWindows.Parents);
        _frontKeepsWatched = front.KeepsWatched(Environment.ProcessId, id => parents.Value.TryGetValue(id, out var parent) ? parent : null);
        if (_frontKeepsWatched)
            Diagnostics.Log("presence: the window is not the active one, but still watched: in front, " + FrontWindows.ProcessName(front.ProcessId) + " (" + front.ProcessId
                + (front.Visible ? "" : ", hidden") + (front.Cloaked ? ", cloaked" : "") + (front.Minimized ? ", minimized" : "") + (parents.IsValueCreated ? ", started by SicTerm" : "") + ")");
        return _frontKeepsWatched != before;
    }

    /// <summary>Tells every pane whether it is in view (its tab selected in a window in view), and repaints what changed.</summary>
    private void RefreshInView()
    {
        // Activation and visibility changes still arrive while the window closes, after the panes have gone.
        if (_closing) return;
        var host = SelectedHost;
        // A window beside the active one is seen too: an app view is read there (SessionPane.InSight).
        var (inView, shown) = (WindowInView, WindowShown);
        var now = DateTimeOffset.UtcNow;
        foreach (var open in _open.Values)
        {
            foreach (var item in open.Panes)
            {
                item.Presence.Selected(inView && ReferenceEquals(open, host), now);
                item.InSight(shown && ReferenceEquals(open, host));
            }
            RefreshPresence(open);
            // A Needs you dot holds still in view and blinks out of it, which a change of view alone decides.
            if (open.Presence is PaneState.Blocked or PaneState.Error) RefreshBlink();
        }
        ResumeLimits();
    }

    private readonly AttentionWatch _attention = new();
    private readonly AlertGate _alerts = new();

    /// <summary>Sounds the window rang, or would have rung in the smoke, which counts them instead of sounding them.</summary>
    internal int ChimesRung { get; private set; }

    /// <summary>The id of the sound the last chime rang, or would have rung in the smoke.</summary>
    internal string? LastSoundRung { get; private set; }

    /// <summary>
    /// Rings the ready chime for a turn that ended out of view (Settings → Chime when an agent is ready): in another tab, or with
    /// the window behind another, minimized or in the tray; once for turns that end together, and not over an agent that needs the user
    /// (<see cref="AlertGate"/>). The sound is the one for the folder the turn ended in (<see cref="SoundFor"/>): a pinned folder's own, or the one chosen in Settings.
    /// </summary>
    private void RingReadyChime(string? workingDirectory = null)
    {
        if (_alerts.Ready(muted: !_preferences.ReadyChime)) Ring(SoundFor(workingDirectory));
    }

    /// <summary>
    /// Looks at whether a pane needs the user, and calls them once for each time it does (<see cref="AttentionWatch"/>). It is told whatever the settings are, so
    /// turning the sound on rings for nothing of before.
    /// </summary>
    private void LookAtAttention(SessionPane pane)
    {
        // A pane on its way out asks for nothing, however its process ends. What was seen of it is kept: a Quit can still be called off.
        if (CloseDecided(pane)) return;
        HearAlertSettings();
        if (_attention.Look(AttentionOf(pane), pane.Heard, pane.IsRunning, pane.Breaks)) RingAttention(pane);
        if (_attention.Waiting) WatchPresence();
    }

    /// <summary>What a sub-agent's team record tells of it that its terminal may not: a stop at its usage limit, an upgrade prompt, a failed turn.</summary>
    private void HearAttention(string childId, CommsEntry entry)
    {
        HearAlertSettings();
        if (PaneById(childId) is { } pane && !CloseDecided(pane) && _attention.Team(AttentionOf(pane), entry)) RingAttention(pane);
    }

    /// <summary>With the sounds muted, or this one off, nothing that needs the user now is kept for later: called as either setting changes too, so that a moment of it is enough.</summary>
    private void HearAlertSettings() => _attention.On = _preferences.ReadyChime && _preferences.AttentionChime;

    /// <summary>With the zoom on, the pane in use is the one on the card: the others are behind it.</summary>
    private AttentionPane AttentionOf(SessionPane pane)
    {
        var turn = _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.Turns?.Current;
        return new(pane.Descriptor.Id, pane.HeardRun, SubAgent: LeadIdOf(pane) is not null,
            InUse: WindowInView && pane == _activePane && ReferenceEquals(HostOf(pane), SelectedHost), Shell: pane.Descriptor.AgentId == "shell", pane.RunInput.At,
            turn?.Id, turn is { Status: TurnStatus.Blocked, BlockedKind: WaitAnswer.QuotaUpgrade } ? turn.Upgrade : null, pane.RunInput.EnteredAt);
    }

    private void RingAttention(SessionPane pane)
    {
        if (_alerts.Attention(muted: !_preferences.ReadyChime, _preferences.AttentionChime))
            Ring(SoundCatalog.Attention(SoundFor(ShownFolder(pane.Descriptor.FolderKey)).Id));
    }

    private void Ring(Sound sound)
    {
        ChimesRung++;
        LastSoundRung = sound.Id;
        if (!_options.SmokeTest && !ChimeSound.Play(sound)) Diagnostics.Log("alerts: the sound " + sound.Id + " did not play: no audio device took it");
    }
}
