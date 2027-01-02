using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Path = System.IO.Path;
using VirtualKey = Windows.System.VirtualKey;

namespace Sic.App;

/// <summary>Which tab and pane have the keyboard: tab selection, the active pane, and Alt+Arrow between panes.</summary>
internal sealed partial class MainWindow
{
    /// <summary>The tab painted as the selected one, so a selection repaints it and the new one rather than every tab (<see cref="PaintTab"/> reads the selection for two of its inks).</summary>
    private TabHost? _paintedSelected;

    private void OnTabSelected()
    {
        // The strip's items are being swapped for another workspace's (SwitchWorkspace): the selection settles once they are.
        if (_switchingWorkspace) return;
        var host = SelectedHost;
        RefreshInView();
        var previous = _paintedSelected;
        _paintedSelected = host;
        if (previous is not null && previous != host && _open.ContainsKey(previous.Item)) PaintTab(previous);
        if (host is not null) PaintTab(host);
        // With Expand selected tab on, the tab chosen widens and every other goes back to the usual width (MainWindow.AutoTitles.cs):
        // all the strip's tabs, so none keeps a width from an earlier selection, a workspace switch or a change of the setting.
        foreach (var shown in StripHosts.ToList()) RefreshTabLabel(shown);
        FitTabs();
        var pane = host is { Panes.Count: > 0 } ? KeyboardPaneOf(host) : null;
        // Before the zoom follows, which may give the pane the keyboard, and also where a menu, a dialog or a search box has it, and gives it back later.
        if (_tabClosedByLead && pane is not null) BringKeyboard(pane, byUser: false, _closedTabUnstarted);
        // With the zoom on, the tab shown zooms that pane (MainWindow.Zoom.cs).
        if (host is not null) ShowZoom(host, pane);
        SetActivePane(pane, focusZoomed: host is not null && !HasSubAgent(host), by: PaneTurn.Chosen);
        QueueCommsRefresh();
        // A tab chosen on the tab strip from the keyboard (Space on a tab the arrow keys reached) keeps the keyboard there, as a
        // list does; Enter, Down and any Alt+Arrow there go into the tab (EnterTab, the strip's KeyDown handler, MoveFocus). A click,
        // a shortcut or a new tab gives it to the pane, running or not (a placeholder's first control, so Enter starts it). The
        // TabView itself moves the keyboard to the new tab when the old tab's content had it: the content leaves the window, the
        // focus falls back to the strip's first stop and the TabView puts it on the tab, in Keyboard state after a key. That is
        // not the strip chosen from the keyboard; only moves that began on the strip are (StripMoves).
        var onStrip = _root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TabViewItem { FocusState: FocusState.Keyboard } focused && ReferenceEquals(focused, host?.Item)
            && _stripMoves.Brought(focused);
        if (pane is not null && host?.Editor is null && !onStrip && !(_tabClosedByLead && KeyboardHeldOutsidePanes()))
            pane.FocusInput();
        if (_started && !_closing) SaveLayout();
    }

    // Above 0 while SicTerm moves tabs, shows a pane it picked, or shows a tab for a drag and goes back: it selects tabs then, and with them panes, that the user did not go to.
    private int _tabMoves;

    /// <summary>Until it is disposed of, a pane that another takes the place of as the active one waits on for the user, where it held the keyboard since a close (<see cref="BringKeyboard"/>).</summary>
    /// <param name="settles">A tab is taken out of the strip, which selects another then, or in a pass right after: it lasts until that pass is over.</param>
    private TabMove MovingTabs(bool settles = false) => new(this, settles);

    private sealed class TabMove : IDisposable
    {
        private readonly MainWindow _window;
        private readonly bool _settles;
        internal TabMove(MainWindow window, bool settles) { _window = window; _settles = settles; _window._tabMoves++; }
        public void Dispose()
        {
            if (!_settles || !_window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _window._tabMoves--)) _window._tabMoves--;
        }
    }

    // Counts activations, so each pane's LastActive says which of two panes was focused later.
    private long _activations;

    /// <param name="focusZoomed">False when the zoom follows without giving the pane the keyboard: the caller does, or it stays where it is.</param>
    /// <param name="moved">False when SicTerm passes the keyboard on by itself, which is no move of the user's to go back from (MainWindow.PaneSwitcher.cs).</param>
    /// <param name="own">SicTerm gave a pane back the keyboard it had: the one it takes the place of waits on, where it did.</param>
    /// <param name="by">Only where the user chose the pane, or its tab, does a wait end that was kept while another pane was the active one.</param>
    private void SetActivePane(SessionPane? pane, bool focusZoomed = true, bool moved = true, bool own = false, PaneTurn by = PaneTurn.Passed)
    {
        // As the user leaves it, before another pane of its tab takes the choice from it.
        if (_activePane is { } left && left != pane) { left.Choice.Leave(); left.Handover.Left(byUser: !own && _tabMoves == 0); }
        // The user's choice of a sub-agent stands until another pane of its tab is the active one.
        if (pane is not null && HostOf(pane) is { } home) foreach (var other in home.Panes) if (other != pane) other.Chosen = false;
        if (_activePane == pane) return;
        if (moved) NotePaneMove();
        _activePane?.SetActive(false);
        _activePane?.CancelFocus();
        _activePane = pane;
        if (pane is not null) pane.LastActive = ++_activations;
        // Before the zoom follows, which may give it the keyboard.
        pane?.Handover.Reached(by, movingTabs: _tabMoves > 0);
        RefreshActiveRing();
        // With the zoom on, it goes where the keyboard does (MainWindow.Zoom.cs).
        if (pane is not null) FollowZoom(pane, focusZoomed);
        // The Workspaces panel lights the row of the pane with the keyboard.
        if (!_restoring) RefreshWorkspaceStates();
        // Team Comms shows the focused pane's team.
        QueueCommsRefresh();
    }

    // ---- the keyboard's gate ----
    //
    // A key typed in a sub-agent takes it over from its lead, so only the user gives one the keyboard. Whoever asks, it is asked as the
    // keyboard is given, of the pane's team as it is then (KeyboardFor, KeyboardGate): by SessionPane.FocusInput, which every giver of
    // the keyboard calls, and by KeepFromSubAgents for each move of the focus that WinUI makes by itself. What the user does in or with
    // one pane marks it as their choice (ChoosePane, SessionPane.Chosen). A tab without a sub-agent never meets any of this.

    /// <summary>Makes <paramref name="pane"/> the active one because the user chose it: a click in it, a key or a command that names it. A sub-agent may have the keyboard then.</summary>
    private void ChoosePane(SessionPane pane)
    {
        pane.Chosen = true;
        SetActivePane(pane, by: PaneTurn.Chosen);
    }

    /// <summary>The pane that has the keyboard when it is meant for <paramref name="pane"/>, and whether that pane only holds it (<see cref="KeyboardGate.For"/>).</summary>
    private (SessionPane Pane, bool Hold) KeyboardFor(SessionPane pane)
    {
        if (LeadIdOf(pane) is null || pane.Chosen || HostOf(pane) is not { } host) return (pane, pane.Handover.Waits);
        var (id, hold) = KeyboardGate.For(KeyboardPanes(host, pane), pane.Descriptor.Id);
        var to = host.Panes.First(other => other.Descriptor.Id == id);
        return (to, hold || to.Handover.Waits);
    }

    /// <summary>
    /// A close is about to give <paramref name="pane"/> the keyboard. One the user did not ask for leaves it on the pane itself when that is a shell
    /// (<see cref="KeyboardHandover"/>): a command may stand at its prompt, and a held Enter would run it. The same for an agent that has a permission question
    /// open, while it has (<see cref="PassKeyboardOnceAnswered"/>): the Enter would allow what it asks. What ends that is the user's: a press in its
    /// terminal or placeholder, a key or a command that names it or goes into it (<see cref="ChoosePane"/>, <see cref="EnterTab"/>, <see cref="MoveFocus"/>), another
    /// pane or tab chosen, and the keyboard moved into it, as Tab and a screen reader do. A tab that SicTerm shows as it moves tabs is none chosen (<see cref="MovingTabs"/>), nor is a pane pressed on its header or picked for a folder (<see cref="PaneTurn"/>).
    /// </summary>
    /// <param name="startFailed">What closes is a pane whose session did not start, which the notice then says (<see cref="TellKeyboardWaits"/>).</param>
    /// <param name="keptIt">The pane had the keyboard all along (<see cref="KeyboardHandover.KeptByShell"/>).</param>
    private void BringKeyboard(SessionPane pane, bool byUser, bool startFailed, bool keptIt = false) =>
        pane.Handover.Brought(byUser, shell: pane.Descriptor.AgentId == "shell" && !_paneTeams.ContainsKey(pane.Descriptor.Id), asks: AsksPermission(pane), startFailed, keptIt);

    /// <summary>Whether the pane's agent has a permission question open, by its newest report, which may be ahead of what the window was told.</summary>
    private static bool AsksPermission(SessionPane pane) => pane.IsRunning && pane.Terminal?.Watch?.Prompt is { AsksPermission: true };

    /// <summary>The pane's state changed: one that held the keyboard for its agent's permission question gives it to the agent once that is no longer open.</summary>
    private void PassKeyboardOnceAnswered(SessionPane pane)
    {
        if (pane.Handover.ForQuestion && !AsksPermission(pane) && pane.Handover.Answered() && pane.KeyboardWaits) pane.FocusInput();
    }

    /// <summary>
    /// A key on a shell, or an agent that asks for a permission, that holds the keyboard since a close reaches no program, which looks like a fault: the first one typed has a brief notice say
    /// so, once for each wait. A key that only goes with others, a shortcut, and Tab, which goes into the pane, are not typed. A notice says itself to a
    /// screen reader as it opens, once the reader knows of it; one that is open already only changes its words, so they are said here.
    /// </summary>
    private void TellKeyboardWaits(SessionPane pane, VirtualKey key)
    {
        if (key is VirtualKey.Tab or VirtualKey.Shift or VirtualKey.Control or VirtualKey.Menu or VirtualKey.CapitalLock or VirtualKey.NumberKeyLock or VirtualKey.Scroll
            or VirtualKey.LeftWindows or VirtualKey.RightWindows or (>= VirtualKey.LeftShift and <= VirtualKey.RightMenu)) return;
        if (AltHeld || KeyHeld(VirtualKey.Control) && key != VirtualKey.V) return;
        if (!pane.KeyboardWaits || !pane.Handover.Tell()) return;
        var (title, words) = pane.Handover.Notice;
        var open = _notice.IsOpen;
        var reader = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(_notice);
        NotifyBriefly(title, words);
        if (open) reader?.RaiseNotificationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationKind.Other,
            Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationProcessing.ImportantMostRecent, title + ". " + words, "SicTermKeyboardWaits");
    }

    /// <summary>The tab's panes for the gate: <paramref name="asked"/>, and the others that are not on their way out.</summary>
    private List<KeyboardPane> KeyboardPanes(TabHost host, SessionPane asked) =>
        [.. host.Panes.Where(pane => pane == asked || !pane.Closing && !_closingPanes.Contains(pane)).Select(pane => new KeyboardPane(pane.Descriptor.Id, LeadIdOf(pane), pane.LastActive, pane.Chosen))];

    /// <summary>The pane of the tab that SicTerm gives the keyboard: its focused pane, or the one in place of a sub-agent the user did not choose.</summary>
    private SessionPane KeyboardPaneOf(TabHost host) => KeyboardFor(FocusedPane(host)).Pane;

    /// <summary>The pane id of the lead whose sub-agent <paramref name="pane"/> is, wherever that lead is; null for any other pane.</summary>
    private string? LeadIdOf(SessionPane pane) => _paneTeams.TryGetValue(pane.Descriptor.Id, out var team) ? team.LeadId : pane.Descriptor.Team?.LeadPaneId;

    private bool HasSubAgent(TabHost host) => host.Panes.Any(pane => LeadIdOf(pane) is not null);

    /// <summary>
    /// A move of the focus into a sub-agent the user did not choose, before it is made: WinUI makes one by itself when what had the focus is
    /// disabled or taken away, to the next control. It goes to the pane the gate names instead. A press in the pane and the Tab key are the
    /// user's, told by the button or the key being down: WinUI calls its own move from a control that was clicked a pointer's too.
    /// It is turned away as the focus is about to be lost (FocusManager.LosingFocus), before the terminal is told that it is getting it: a
    /// WebView2 told so notes a focus still to be passed on to its page, which nothing takes back when the move is turned away, and passes it
    /// on as its tab is hidden and shown again within 200 ms. The page then has the keys while the pane seems to hold them.
    /// The same for any pane that holds the keyboard since a close (<see cref="BringKeyboard"/>), but only for what WinUI passes on: a screen reader moves it in from a control that stays.
    /// </summary>
    private void KeepFromSubAgents(LosingFocusEventArgs args)
    {
        if (args.NewFocusedElement is not { } next || PaneHolding(next) is not { } pane || !pane.SendsKeysFrom(next)) return;
        var passed = pane.Handover.Waits && PassedOn(args.OldFocusedElement) && !PressedOn(pane);
        if (!passed && (pane.Chosen || LeadIdOf(pane) is null)) return;
        if (args.FocusState == FocusState.Pointer && PressedOn(pane) || Tabbed(args.Direction)) { pane.Chosen = true; return; }
        var (to, hold) = KeyboardFor(pane);
        if (to.KeyboardStop(hold) is { } stop && args.TrySetNewFocusedElement(stop)) return;
        // That pane has not loaded: the focus stays, or falls nowhere, until it has.
        args.TryCancel();
        DispatcherQueue.TryEnqueue(() => { if (!_closing && HostOf(to) == SelectedHost && !KeyboardHeldOutsidePanes()) to.FocusInput(); });
    }

    /// <summary>Whether WinUI passes the keyboard on by itself: from nothing, or from what is disabled, hidden, taken out, or in a menu or a dialog that closes.</summary>
    private bool PassedOn(DependencyObject? from) => from is null or Control { IsEnabled: false } || !InWindow(from);

    private static bool Tabbed(FocusNavigationDirection direction) => direction != FocusNavigationDirection.None && KeyHeld(Windows.System.VirtualKey.Tab);

    /// <summary>
    /// Notes in a pane the focus moves into whether a start moved it: the start gave its pane the keyboard, or took away the button that had it,
    /// from where WinUI passes it to the next control. Several panes started together each do so. A press in the pane or the Tab key meanwhile is
    /// the user's, and what else the user does names the pane first (<see cref="ChoosePane"/>), so a move with neither is the start's.
    /// </summary>
    private void MarkStartFocus(GettingFocusEventArgs args)
    {
        if (args.NewFocusedElement is not { } next || PaneHolding(next) is not { } pane || args.OldFocusedElement is { } old && PaneHolding(old) == pane) return;
        pane.FocusedByStart = (_givingToStarted == pane || HostOf(pane) is { } host && host.Panes.Any(other => other.Starting)) && !PressedOn(pane) && !Tabbed(args.Direction);
    }

    /// <summary>Whether another pane than <paramref name="pane"/> is the active one of the tab shown, or another tab is shown.</summary>
    /// <param name="startedAlone">The user started this pane alone: one that is active only since the keyboard fell there from the start's button is none they went to.</param>
    private bool UserIsInAnotherPane(SessionPane pane, bool startedAlone) => HostOf(pane) is not { } host || host != SelectedHost || _activePane != pane && !(startedAlone && _activePane is { FocusedByStart: true, Chosen: false });

    /// <summary>Whether the keyboard goes on from <paramref name="pane"/>, whose browser has it and is taken out for a moment (<see cref="KeyboardWait.GoesOn"/>). From a tab no longer shown it always does.</summary>
    private bool KeyboardGoesOnFrom(SessionPane pane) => HostOf(pane) is not { } host || host != SelectedHost
        || KeyboardWait.GoesOn(anotherIsActive: _activePane != pane, onItsWay: _placingZoom || _activePane is { FocusWanted: true });

    /// <summary>Whether another pane than <paramref name="pane"/> has the keyboard, in its terminal or placeholder or held by the pane itself. Asked of the focus, which a pane hears of later.</summary>
    private bool KeyboardIsInAnotherPane(SessionPane pane) => _root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused
        && PaneHolding(focused) is { } holder && holder != pane && (ReferenceEquals(holder, focused) || holder.SendsKeysFrom(focused));

    // The running pane a resume of several gives the keyboard, while it does.
    private SessionPane? _givingToStarted;

    /// <summary>A resume of a pane that already runs gives it the keyboard; as one of several resumed together, that is no move of the user's.</summary>
    private Task ReturnKeyboardToAsync(SessionPane pane, bool together)
    {
        if (!together) return pane.ReturnKeyboardAsync(pane.Terminal!);
        // The focus itself moves before the call returns; only its page is waited for.
        _givingToStarted = pane;
        try { return pane.ReturnKeyboardAsync(pane.Terminal!); }
        finally { _givingToStarted = null; }
    }

    /// <summary>Whether a mouse button is down with the cursor on <paramref name="pane"/>, and not on a notice over its terminal. A touch is not told so: the pane takes the keyboard as its press arrives (SessionPane).</summary>
    private static bool PressedOn(SessionPane pane)
    {
        if (!MouseHeld) return false;
        if (pane.XamlRoot is not { } root || !GetCursorPos(out var screen)) return false;
        try
        {
            var at = root.CoordinateConverter.ConvertScreenToLocal(new Windows.Graphics.PointInt32(screen.X, screen.Y));
            bool On(FrameworkElement part) => part.ActualHeight > 0 && part.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, part.ActualWidth, part.ActualHeight)).Contains(at);
            return On(pane) && !On(pane.NoticeRows);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("keyboard: the cursor's place could not be read: " + exception.Message); return false; }
    }

    private static SessionPane? PaneHolding(DependencyObject element)
    {
        for (var at = element; at is not null; at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at)) if (at is SessionPane pane) return pane;
        return null;
    }

    /// <summary>A pane has just become a sub-agent: keys that would have gone to the program of an ordinary pane go where the gate says, unless the user chose the pane.</summary>
    private void PassFromNewSubAgent(SessionPane pane)
    {
        if ((pane.HoldsKeys() || pane.FocusWanted) && KeyboardFor(pane) != (pane, false)) pane.FocusInput();
    }

    /// <summary>
    /// Runs starts of several panes at once (<see cref="StartRequest.Together"/>). In a tab with a sub-agent they leave the keyboard where it
    /// is; the rail's Resume all, greyed for the run, gives it to the tab first, and it is given to it afterwards when nothing has it. A
    /// sub-agent the user chose stays chosen unless it is itself started (SessionPane.StartAsync).
    /// </summary>
    private async Task<T> StartTogetherAsync<T>(Func<Task<T>> starts)
    {
        void Give(TabHost host)
        {
            var pane = KeyboardPaneOf(host);
            SetActivePane(pane, focusZoomed: false, moved: false);
            pane.FocusInput();
        }
        if (SelectedHost is { Editor: null } host && HasSubAgent(host) && _root.XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), _railItems["resume"].Button))
            Give(host);
        try { return await starts(); }
        finally
        {
            if (!_closing && SelectedHost is { Editor: null } shown && HasSubAgent(shown) && !KeyboardHeldOutsidePanes() && !KeyboardOnStrip() && !shown.Panes.Any(pane => pane.HoldsFocus() || pane.FocusWanted)) Give(shown);
        }
    }

    /// <summary>Whether a start asked for so gives the pane the keyboard: always when the user asked for that pane alone, and never one of several beside a sub-agent.</summary>
    private bool StartTakesKeyboard(SessionPane pane, StartRequest request) => !request.Together || HostOf(pane) is { } host && !HasSubAgent(host);

    // Set while a tab goes that its lead closed: the tab shown next leaves the keyboard to a setting, a search box or a dialog that has it (OnTabSelected).
    private bool _tabClosedByLead;
    // With it: no lead closed that tab, its last pane's session did not start.
    private bool _closedTabUnstarted;

    /// <summary>Before a pane of a team's tab goes, so that nothing typed meanwhile is lost or lands in the next sub-agent: the keyboard goes on by <see cref="KeyboardGate.After"/>.</summary>
    /// <param name="decided">Its lead closed it, or its session did not start: the keyboard moves only when the pane had it.</param>
    /// <param name="startFailed">Its session did not start.</param>
    /// <param name="splitOf">The pane the user split for it, when it did not start.</param>
    private void PassKeyboardOn(TabHost host, SessionPane pane, bool decided, bool startFailed, SessionPane? splitOf)
    {
        if (!HasSubAgent(host) || FocusedPane(host) != pane || KeyboardGate.After(KeyboardPanes(host, pane), pane.Descriptor.Id) is not { } to) return;
        var next = host.Panes.First(other => other.Descriptor.Id == to.Pane);
        var had = !decided || pane.HoldsFocus() || pane.FocusWanted;
        // Also where a menu, a dialog or a search box has the keyboard, and gives it to the tab's active pane later.
        if (SelectedHost == host) BringKeyboard(next, byUser: !decided, startFailed, KeyboardHandover.KeptByShell(next == splitOf, had, next.HoldsKeys()));
        if (_activePane == pane) SetActivePane(next, focusZoomed: false, moved: false); else next.LastActive = ++_activations;
        if (had && SelectedHost == host) next.FocusInput();
    }

    // Set while Settings → Session Indicator Width's slider has the keyboard.
    private bool _paneBorderPreview;

    /// <summary>
    /// The slider of Settings → Session Indicator Width taking the keyboard, or letting it go: while it has it, the active pane
    /// wears its border even alone in its tab, so the width shows as the slider moves.
    /// </summary>
    private void PreviewPaneBorder(bool on)
    {
        _paneBorderPreview = on;
        RefreshActiveRing();
    }

    /// <summary>
    /// Draws the active pane's border in a tab of two or more panes, on a zoomed pane's card, or in any tab while the width is
    /// being set; faint while the keyboard is on the tab strip, where typing does not reach the pane (<see cref="KeyboardOnStrip"/>).
    /// </summary>
    private void RefreshActiveRing()
    {
        if (_activePane is not { } pane) return;
        var host = _open.Values.FirstOrDefault(item => item.Panes.Contains(pane));
        pane.SetActive(host is not null && (host.Panes.Count > 1 || host.Content.Zoomed is not null || _paneBorderPreview), faint: !_paneBorderPreview && KeyboardOnStrip());
    }

    private bool _ringRefreshQueued;

    // The keyboard focus's moves in one pass of the UI thread (a key and all it sets off, a tab switch with the TabView's own
    // moves among them), from FocusManager.GettingFocus, which is raised before each move and in step with it, while the window
    // has the input: whether they brought it to a tab from the tab strip.
    private readonly StripMoves _stripMoves = new();

    private void FocusMoving(GettingFocusEventArgs args)
    {
        MarkStartFocus(args);
        if (!args.Cancel) _keyboardFall.Moved(args.OldFocusedElement, args.NewFocusedElement, args.FocusState == FocusState.Programmatic, IsEndStop, LeavesWithTab(args.OldFocusedElement));
        var takes = !_givingBack && TakesKeyboard(args.OldFocusedElement, args.NewFocusedElement);
        if (!args.Cancel && takes) _keyboardTakes++;
        // The window's own scroller has it where nothing has.
        if (!args.Cancel) _keyboardMoves.Moved(args.OldFocusedElement, args.NewFocusedElement is ScrollViewer && !takes ? null : args.NewFocusedElement, InPopup(args.NewFocusedElement), takes, InWindow);
        if (!args.Cancel && args.NewFocusedElement is { } given) _keyboardFall.Given(given, PaneHolding(given));
        var toOtherTab = args.NewFocusedElement is TabViewItem tab && !ReferenceEquals(tab, _tabs.SelectedItem);
        if (args.Cancel || !_stripMoves.Moved(args.OldFocusedElement, OnStrip(args.OldFocusedElement), args.NewFocusedElement, toOtherTab)) return;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, _stripMoves.EndPass)) _stripMoves.EndPass();
    }

    // Where WinUI put the keyboard by itself, as the window got the input back with nothing focused or as the button that had it left with its
    // tab: nobody gave it to that control.
    private readonly KeyboardFall _keyboardFall = new();

    /// <summary>
    /// A press on the control the keyboard fell on, or a key that acts on it, gives it the keyboard on purpose. WinUI reports no move then, the
    /// control having it already, so the press or key counts as one: before the control acts on it, which may name a pane. Any other key is no
    /// use of the control: a shortcut may name a pane itself, and letters are meant for the pane that loads.
    /// </summary>
    private void WatchKeyboardUse()
    {
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) => { _keyboardMoves.Pressed(); KeyboardUsed(args.OriginalSource as DependencyObject); }), handledEventsToo: true);
        _root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, args) =>
        {
            // One held down since before is no other key.
            if (!args.KeyStatus.WasKeyDown) _keyboardMoves.Pressed();
            if (args.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space) && args.OriginalSource is not TextBox) return;
            if (!KeyHeld(Windows.System.VirtualKey.Control) && !KeyHeld(Windows.System.VirtualKey.Menu)) KeyboardUsed(args.OriginalSource as DependencyObject);
        }), handledEventsToo: true);
    }

    private void KeyboardUsed(DependencyObject? at)
    {
        if (at is null || _root.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not DependencyObject focused || !_keyboardFall.IsOn(focused)) return;
        if (Within(at, focused) && _keyboardFall.Used(focused)) { _keyboardTakes++; _keyboardMoves.Used(); }
    }

    /// <summary>
    /// Whether <paramref name="from"/> is in a pane whose tab closes or is no longer the one shown. While WinUI passes the keyboard on from a
    /// button, the button still counts as loaded but no longer leads up to its pane, so the pane is the one noted as it was given the keyboard.
    /// From a terminal nothing is passed on: it leaves nothing with the keyboard.
    /// </summary>
    private bool LeavesWithTab(DependencyObject? from) =>
        from is not null && (_keyboardFall.PaneOf(from) as SessionPane ?? PaneHolding(from)) is { } left && KeyboardFall.Leaves(HostOf(left), SelectedHost);

    private bool IsEndStop(object stop) => ReferenceEquals(stop, FocusManager.FindFirstFocusableElement(_root)) || ReferenceEquals(stop, FocusManager.FindLastFocusableElement(_root));

    // How many moves of the focus gave the keyboard to something that keeps it from a pane named before (SessionPane.FocusInput), counted
    // as each is made: FocusManager.GotFocus comes later, and would count a move made before the pane was named.
    private long _keyboardTakes;

    // How often the user went to such a control, counted for a start from when it is asked for (SessionPane.AskStart): what SicTerm's own menus and
    // dialogs do with the keyboard as they open and close is none of it.
    private readonly KeyboardMoves _keyboardMoves = new();

    // Set while the keyboard is put back on a control drawn anew in place of the one that had it.
    private bool _givingBack;

    /// <summary>Gives the keyboard to the control that stands for the one that had it before a list was drawn anew: no move of the user's, which a pane that starts would leave it to.</summary>
    private void GiveBack(UIElement? control, FocusState how)
    {
        _givingBack = true;
        try { control?.Focus(how); }
        finally { _givingBack = false; }
    }

    /// <summary>Whether a control is still shown in the window: WinUI passes the keyboard on by itself from one that was taken out or is hidden.</summary>
    private bool InWindow(object control)
    {
        for (var at = control as DependencyObject; at is not (null or UIElement { Visibility: Visibility.Collapsed }); at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at))
            if (ReferenceEquals(at, _root)) return true;
        return false;
    }

    /// <summary>Whether <paramref name="part"/> is in a menu, a dialog or a flyout: each is a popup of its own, not under the window's root.</summary>
    private bool InPopup(DependencyObject? part) => part is not (null or ScrollViewer) && !Within(part, _root);

    private bool KeyboardInPopup() => !_closing && _root.XamlRoot is { } root && InPopup(FocusManager.GetFocusedElement(root) as DependencyObject);

    /// <summary>
    /// Whether a move of the focus gives the keyboard to something on purpose: a control outside the panes, a name box on the tab strip, or a
    /// pane's find bar, header or notice. Not a move WinUI makes by itself, from what is disabled or leaves the window with its tab, nor
    /// one to where the keyboard falls (<see cref="KeyboardHeldOutsidePanes"/>). A terminal or placeholder makes its pane the active one, which
    /// is enough (<see cref="SetActivePane"/>), and a pane that holds the keyboard itself waits for it still.
    /// </summary>
    private bool TakesKeyboard(DependencyObject? from, DependencyObject? to)
    {
        if (to is null || ReferenceEquals(from, to) || _keyboardFall.IsOn(to)) return false;
        if (from is Control { IsEnabled: false } or FrameworkElement { IsLoaded: false } || LeavesWithTab(from)) return false;
        if (to is ScrollViewer) return ReferenceEquals(NoticeHolding(to), to);
        if (PaneHolding(to) is { } pane) return !ReferenceEquals(pane, to) && !pane.SendsKeysFrom(to);
        return to is TextBox || !OnStrip(to);
    }

    /// <summary>The scroller of the notice that <paramref name="part"/> is in, or is: the window's or a pane's own; null when it is in none.</summary>
    private ScrollViewer? NoticeHolding(DependencyObject part)
    {
        for (var at = part; at is not null; at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at))
            if (at is ScrollViewer view && (view == _noticeScroll || AllPanes.Any(pane => pane.NoticeRows == view))) return view;
        return null;
    }

    /// <summary>The keyboard focus moved: the border is drawn again once the move has settled, so a focus passing through the strip does not flicker it.</summary>
    private void FocusMoved()
    {
        // Closing, the panes going take the focus with them; the window may be gone by the time a refresh would run.
        if (_ringRefreshQueued || _closing) return;
        _ringRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _ringRefreshQueued = false; if (!_closing) RefreshActiveRing(); })) _ringRefreshQueued = false;
    }

    /// <summary>Whether the keyboard focus is on the tab strip (a tab, its close button, the new-tab button) rather than in a pane.</summary>
    private bool KeyboardOnStrip() => _root.XamlRoot is { } root && OnStrip(FocusManager.GetFocusedElement(root) as DependencyObject);

    /// <summary>
    /// Whether the keyboard is held outside the panes and the tab strip: a setting, the search box, a dialog or a menu. Not when
    /// nothing has it, or the strip, where it falls when a tab's content leaves the window, or a control it fell on by itself
    /// (<see cref="KeyboardFall"/>): a focus a pane waits to take then is still wanted (SessionPane.FocusInput).
    /// </summary>
    private bool KeyboardHeldOutsidePanes()
    {
        if (_root.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not Control focused || focused is ScrollViewer || _keyboardFall.IsOn(focused)) return false;
        for (var element = (DependencyObject)focused; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
            if (element is SessionPane || ReferenceEquals(element, _tabs)) return false;
        // Under the window's root, or in a popup of its own (a dialog, a menu); an element taken out of the window has no root.
        return focused.XamlRoot is not null;
    }

    /// <summary>Whether <paramref name="focused"/> is on the tab strip: inside the TabView and not inside a pane.</summary>
    private bool OnStrip(DependencyObject? focused)
    {
        if (focused is not UIElement) return false;
        for (var element = focused; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is SessionPane) return false;
            if (ReferenceEquals(element, _tabs)) return true;
        }
        return false;
    }

    /// <summary>
    /// Alt+Arrow: moves the keyboard focus from the selected tab's focused pane to the pane on that side
    /// (<see cref="PaneLayout.Neighbor"/>), and does nothing else. False when no pane lies that way, the tab strip's side
    /// included, so the key goes on to where it was pressed, as Windows Terminal passes it on.
    /// </summary>
    private bool MovePaneFocus(PaneDirection direction)
    {
        if (SelectedHost is not { Panes.Count: > 0 } host) return false;
        var panes = host.Panes.ToDictionary(pane => pane.Descriptor.Id, StringComparer.Ordinal);
        var next = PaneLayout.Neighbor(host.Content.Tree, FocusedPane(host).Descriptor.Id, direction, id => panes.TryGetValue(id, out var pane) ? pane.LastActive : 0);
        if (next is null || !panes.TryGetValue(next, out var target)) return false;
        ChoosePane(target);
        target.FocusInput();
        return true;
    }

    /// <summary>
    /// The window's Alt+Arrow keys, pressed anywhere but in a terminal: a terminal decides in its page, the only place that can
    /// still pass the key to the program. With the keyboard on the tab strip (a click, Tab), any of them gives it to the
    /// selected tab's focused pane and switches no tab; anywhere else they move between the selected tab's panes. Where no pane lies
    /// that way, they go into one that holds the keyboard since a close (<see cref="BringKeyboard"/>), which may be alone in its tab.
    /// </summary>
    private bool MoveFocus(PaneDirection direction) => FocusManager.GetFocusedElement(_root.XamlRoot) switch
    {
        WebView2 => false,
        _ when KeyboardOnStrip() => _tabs.SelectedItem is TabViewItem selected && EnterTab(selected),
        _ => MovePaneFocus(direction) || _activePane is { Handover.Waits: true } && _tabs.SelectedItem is TabViewItem shown && EnterTab(shown)
    };

    /// <summary>Shows the tab and gives the keyboard to the pane focused last in it: Down, Enter or any Alt+Arrow on the tab strip (Up with the tabs at the bottom), and Esc for the tab showing.</summary>
    /// <param name="enters">False where the keyboard only goes back after a menu: a pane that held it since a close holds it on (<see cref="BringKeyboard"/>).</param>
    private bool EnterTab(TabViewItem tab, bool enters = true)
    {
        if (!_open.TryGetValue(tab, out var host)) return false;
        _tabs.SelectedItem = tab;
        var pane = KeyboardPaneOf(host);
        SetActivePane(pane, by: enters ? PaneTurn.Chosen : PaneTurn.Passed);
        // Not while the pane still loads: the tab has the keyboard only until then, and an Enter held since before the tab was shown comes here.
        if (enters && !pane.FocusWanted) pane.Handover.End();
        pane.FocusInput();
        return true;
    }

    /// <summary>The tab whose right-click menu Ctrl+Shift+M opened, until the menu has closed (<see cref="ShowTabMenu"/>).</summary>
    private TabHost? _tabMenuFromKey;

    /// <summary>
    /// Ctrl+Shift+M, from a terminal or anywhere else: opens the selected tab's right-click menu at the tab, with the keyboard
    /// in the menu, since Tab color, Keep panes even, Move pane to new tab, Close other tabs and the Pin items have no key of
    /// their own. The tab takes the keyboard first, so the menu takes it from a terminal too (its WebView2 keeps it otherwise)
    /// and hands it back there; closed with the keyboard still on the tab, it goes back to the tab's focused pane
    /// (<see cref="TabMenuClosed"/>).
    /// </summary>
    private void ShowTabMenu()
    {
        if (SelectedHost is not { } host || host.Item.ContextFlyout is not MenuFlyout menu || menu.IsOpen) return;
        _tabMenuFromKey = host;
        host.Item.Focus(FocusState.Keyboard);
        menu.ShowAt(host.Item, new FlyoutShowOptions
        {
            Placement = TabsBottom ? FlyoutPlacementMode.TopEdgeAlignedLeft : FlyoutPlacementMode.BottomEdgeAlignedLeft, ShowMode = FlyoutShowMode.Standard
        });
    }

    /// <summary>
    /// A tab's menu closed. Opened with Ctrl+Shift+M and left with the keyboard on the tab (Esc, a click away, or a choice that
    /// takes it nowhere else), the keyboard goes back to the tab's focused pane; a choice that took it elsewhere (Rename tab's
    /// editor, Tab color, a question) keeps it. Read once the choice has run, which may come after the close.
    /// </summary>
    private void TabMenuClosed(TabHost host)
    {
        if (_tabMenuFromKey != host) return;
        _tabMenuFromKey = null;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closing || !_open.ContainsKey(host.Item) || SelectedHost != host || host.Editor is not null) return;
            if (_root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is var focused && (focused is null || ReferenceEquals(focused, host.Item)))
                EnterTab(host.Item, enters: false);
        });
    }

    private static bool MouseHeld => KeyHeld(Windows.System.VirtualKey.LeftButton) || KeyHeld(Windows.System.VirtualKey.RightButton) || KeyHeld(Windows.System.VirtualKey.MiddleButton);

    private static bool AltHeld => KeyHeld(Windows.System.VirtualKey.Menu);

    private static bool KeyHeld(Windows.System.VirtualKey key) => (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
}
