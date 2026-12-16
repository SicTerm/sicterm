using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Path = System.IO.Path;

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
        // With the zoom on, the tab shown zooms its focused pane (MainWindow.Zoom.cs).
        if (host is not null) ShowZoom(host);
        var pane = host is { Panes.Count: > 0 } ? FocusedPane(host) : null;
        SetActivePane(pane);
        QueueCommsRefresh();
        // A tab chosen on the tab strip from the keyboard (Space on a tab the arrow keys reached) keeps the keyboard there, as a
        // list does; Enter, Down and any Alt+Arrow there go into the tab (EnterTab, the strip's KeyDown handler, MoveFocus). A click,
        // a shortcut or a new tab gives it to the pane, running or not (a placeholder's first control, so Enter starts it). The
        // TabView itself moves the keyboard to the new tab when the old tab's content had it: the content leaves the window, the
        // focus falls back to the strip's first stop and the TabView puts it on the tab, in Keyboard state after a key. That is
        // not the strip chosen from the keyboard; only moves that began on the strip are (_focusMovesBeganOnStrip).
        var onStrip = _root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TabViewItem { FocusState: FocusState.Keyboard } focused && ReferenceEquals(focused, host?.Item)
            && _focusMovesBeganOnStrip;
        if (pane is not null && host?.Editor is null && !onStrip) pane.FocusInput();
        if (_started && !_closing) SaveLayout();
    }

    // Counts activations, so each pane's LastActive says which of two panes was focused later.
    private long _activations;

    private void SetActivePane(SessionPane? pane)
    {
        if (_activePane == pane) return;
        _activePane?.SetActive(false);
        _activePane?.CancelFocus();
        _activePane = pane;
        if (pane is not null) pane.LastActive = ++_activations;
        RefreshActiveRing();
        // With the zoom on, it goes where the keyboard does (MainWindow.Zoom.cs).
        if (pane is not null) FollowZoom(pane);
        // The Workspaces panel lights the row of the pane with the keyboard.
        if (!_restoring) RefreshWorkspaceStates();
        // Team Comms shows the focused pane's team.
        QueueCommsRefresh();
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
    // moves among them), from FocusManager.GettingFocus, which is raised before each move and in step with it: whether the
    // first of them began on the tab strip.
    private bool _focusMovesBeganOnStrip, _focusMovesOpen;

    private void FocusMoving(GettingFocusEventArgs args)
    {
        if (_focusMovesOpen) return;
        _focusMovesOpen = true;
        _focusMovesBeganOnStrip = OnStrip(args.OldFocusedElement);
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _focusMovesOpen = false)) _focusMovesOpen = false;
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
    /// nothing has it, or the strip, where it falls when a tab's content leaves the window: a focus a pane waits to take then is
    /// still wanted (SessionPane.FocusInput).
    /// </summary>
    private bool KeyboardHeldOutsidePanes()
    {
        if (_root.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not Control focused || focused is ScrollViewer) return false;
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
        SetActivePane(target);
        target.FocusInput();
        return true;
    }

    /// <summary>
    /// The window's Alt+Arrow keys, pressed anywhere but in a terminal: a terminal decides in its page, the only place that can
    /// still pass the key to the program. With the keyboard on the tab strip (a click, Tab), any of them gives it to the
    /// selected tab's focused pane and switches no tab; anywhere else they move between the selected tab's panes.
    /// </summary>
    private bool MoveFocus(PaneDirection direction) => FocusManager.GetFocusedElement(_root.XamlRoot) switch
    {
        WebView2 => false,
        _ when KeyboardOnStrip() => _tabs.SelectedItem is TabViewItem selected && EnterTab(selected),
        _ => MovePaneFocus(direction)
    };

    /// <summary>Shows the tab and gives the keyboard to the pane focused last in it: Down, Enter or any Alt+Arrow on the tab strip (Up with the tabs at the bottom), and Esc for the tab showing.</summary>
    private bool EnterTab(TabViewItem tab)
    {
        if (!_open.TryGetValue(tab, out var host)) return false;
        _tabs.SelectedItem = tab;
        var pane = FocusedPane(host);
        SetActivePane(pane);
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
                EnterTab(host.Item);
        });
    }

    private static bool AltHeld => (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
}
