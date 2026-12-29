using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Path = System.IO.Path;

namespace Sic.App;

/// <summary>The keyboard shortcuts routed by name, and the tab offset they move by.</summary>
internal sealed partial class MainWindow
{
    private async Task HandleShortcutAsync(string name)
    {
        // From a terminal its keys do not come through the window's own (WatchPreviewKeys).
        _themes?.Forget();
        try
        {
            switch (name)
            {
                case "search": FocusSearch(); break;
                case "new-tab": await ShowNewSessionAsync(); break;
                case "close-pane": await CloseFocusedPaneAsync(); break;
                case "next-tab": SelectTabOffset(1); break;
                case "previous-tab": SelectTabOffset(-1); break;
                case "find": _activePane?.OpenFind(); break;
                case "find-next": _activePane?.FindStep(backward: false); break;
                case "find-previous": _activePane?.FindStep(backward: true); break;
                case "pin-close-tab": await PinAndCloseSelectedTabAsync(); break;
                case "open-folder": await OpenChosenFolderAsync(); break;
                case "split": await SplitAsync(SelectedHost, SelectedHost is { } splitting ? FocusedPane(splitting) : null, PaneSplit.Columns); break;
                case "split-down": await SplitAsync(SelectedHost, SelectedHost is { } stacking ? FocusedPane(stacking) : null, PaneSplit.Rows); break;
                case "duplicate-tab": if (SelectedHost is { } duplicating) await DuplicateAsync(FocusedPane(duplicating)); break;
                case "rename": RenamePaneOrTab(); break;
                case "resume-all": await ResumeAllFromUserAsync(new("F5 or Ctrl+Shift+R", DateTimeOffset.UtcNow)); break;
                case "resume-workspace": await ResumeWorkspaceFromUserAsync(_workspace, new("Ctrl+F5", DateTimeOffset.UtcNow)); break;
                case "consolidate": ConsolidateTabsFromUser(); break;
                case "help": await ShowKeyboardHelpAsync(); break;
                case "toggle-panel": await TogglePanelFromKeyAsync(); break;
                case "full-screen": SetFullScreen(!_fullScreen); break;
                case "rename-tab": if (SelectedHost is { } renaming) BeginRename(renaming); break;
                case "next-workspace": StepWorkspace(1); break;
                case "previous-workspace": StepWorkspace(-1); break;
                case "workspace-list": ShowWorkspaceSwitcher(); break;
                case "zoom": ToggleZoom(); break;
                case "tab-menu": ShowTabMenu(); break;
                case "next-wanted": GoToNextWanted(); break;
                case "previous-pane": GoBackToPreviousPane(); break;
                case "pane-list": await ShowPaneSwitcherAsync(); break;
                case "copy-reply": if (SelectedHost is { } copying) await CopyReplyAsync(FocusedPane(copying)); break;
                // From a terminal's page, which only sends these toward a pane.
                case "focus-left": MovePaneFocus(PaneDirection.Left); break;
                case "focus-right": MovePaneFocus(PaneDirection.Right); break;
                case "focus-up": MovePaneFocus(PaneDirection.Up); break;
                case "focus-down": MovePaneFocus(PaneDirection.Down); break;
                // Ctrl+wheel and Ctrl+Shift+wheel over a terminal (terminal.ts): toward the screen is larger and more solid.
                case "font-up": await StepFontSizeAsync(1); break;
                case "font-down": await StepFontSizeAsync(-1); break;
                case "opacity-up": StepTerminalOpacity(1); break;
                case "opacity-down": StepTerminalOpacity(-1); break;
                default:
                    if (name.StartsWith("tab-", StringComparison.Ordinal) && int.TryParse(name[4..], out var digit) && _tabs.TabItems.Count > 0)
                        _tabs.SelectedIndex = digit >= 9 ? _tabs.TabItems.Count - 1 : Math.Min(digit - 1, _tabs.TabItems.Count - 1);
                    else if (name.StartsWith("workspace-", StringComparison.Ordinal) && int.TryParse(name[10..], out var place)) SelectWorkspaceByDigit(place);
                    break;
            }
        }
        catch (Exception exception) { ShowError(exception.Message); }
    }

    /// <summary>
    /// Ctrl+Shift+F4: Pin and close tab on the selected tab. A tab with nothing saved to pin, where the menu item is greyed, stays
    /// open, and a brief notice says why, since a key that did nothing would look broken.
    /// </summary>
    private async Task PinAndCloseSelectedTabAsync()
    {
        if (SelectedHost is not { } host) return;
        if (!CanPinTab(host)) { NotifyBriefly("Nothing to pin yet", "The tab holds no saved conversation, so it stays open."); return; }
        await PinAndCloseTabAsync(host.Item);
    }

    /// <summary>F2: the focused pane of a split tab, or the tab of one pane, whose name is its pane's too. Ctrl+F2 renames the tab whatever it holds.</summary>
    private void RenamePaneOrTab()
    {
        if (SelectedHost is not { } host) return;
        if (host.Panes.Count > 1) FocusedPane(host).BeginRename();
        else BeginRename(host);
    }

    /// <summary>
    /// F2 pressed outside a terminal: on the tab strip it renames the tab with the keyboard focus, and anywhere else it does what
    /// it does from a terminal. A terminal's own F2 never asks where the window's focus is, since it may lag the key.
    /// </summary>
    private void RenameFocused()
    {
        if (FocusManager.GetFocusedElement(_root.XamlRoot) is TabViewItem focused && _open.TryGetValue(focused, out var onStrip)) BeginRename(onStrip);
        else RenamePaneOrTab();
    }

    /// <summary>
    /// Ctrl+Shift+W, as Windows Terminal has it, and Ctrl+F4: closes the selected tab's focused pane, the same way as the pane's own close
    /// button (the same question while its session runs), and the tab only when that pane is its last. A slip closes one
    /// session, not a whole split; the tab's menu still has Close tab.
    /// </summary>
    private async Task CloseFocusedPaneAsync()
    {
        if (SelectedHost is not { } host) return;
        if (host.Panes.Count > 1) await ClosePaneAsync(host, FocusedPane(host));
        else await CloseTabAsync(host.Item);
    }

    /// <summary>
    /// Ctrl+Shift+J: the keyboard goes to the next session that wants the user (<see cref="WantedPanes.Next"/>), after the pane
    /// that has it, in the Workspaces panel's order, Blocked ones first. It goes there as a click on that pane's row in the
    /// panel does: its workspace and tab shown, the pane made the active one with the keyboard (a placeholder's first control),
    /// so the zoom follows and the state is seen as for any pane that comes into view. With nothing wanted, nothing moves.
    /// </summary>
    private void GoToNextWanted()
    {
        var panes = _workspaces.SelectMany(workspace => HostsOf(workspace).Where(host => !host.Closing)
            .SelectMany(host => host.Panes.Where(pane => !pane.Closing).Select(pane => (Host: host, Pane: pane)))).ToList();
        var current = _activePane is { } active ? panes.FindIndex(entry => entry.Pane == active) : -1;
        if (WantedPanes.Next(panes.Select(entry => entry.Pane.Session.State).ToList(), current) is not { } next)
        {
            NotifyBriefly("No session waiting", "");
            return;
        }
        var (host, pane) = panes[next];
        ShowHost(host);
        if (!host.Panes.Contains(pane)) return;
        ChoosePane(pane);
        pane.FocusInput();
    }

    private void SelectTabOffset(int offset)
    {
        var count = _tabs.TabItems.Count;
        if (count == 0) return;
        _tabs.SelectedIndex = ((_tabs.SelectedIndex + offset) % count + count) % count;
    }
}
