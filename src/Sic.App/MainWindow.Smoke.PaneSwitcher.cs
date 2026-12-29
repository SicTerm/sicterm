using System.Runtime.InteropServices;
using System.Text;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Sic.App;

/// <summary>Verification of Ctrl+Shift+B and Ctrl+Shift+P (MainWindow.PaneSwitcher.cs).</summary>
internal sealed partial class MainWindow
{
    /// <summary>
    /// Both keys pressed in live terminals: back and to and fro between two tabs with the zoom on and off, to a workspace not shown and to one
    /// pane of a split tab there, past a closed pane; then the list, its search, Esc and Enter. <paramref name="first"/> and
    /// <paramref name="second"/> are running panes in two tabs of the workspace shown. Returns what went wrong, or null.
    /// </summary>
    private async Task<string?> WrongPaneSwitchAsync(SessionPane first, SessionPane second, string data)
    {
        var misses = new List<string>();
        void Must(bool holds, string miss) { if (!holds) misses.Add(miss + " (on " + (_activePane?.NameText ?? "no pane") + ")"); }
        async Task PressAsync(SessionPane from, string key, string what) => Must(await from.Terminal!.PressKeyAsync(key, ctrl: true, shift: true), what + ": the key was left to the program");
        SavedPane Waiting(string title, string folder) => new(Guid.NewGuid().ToString("N"), "shell", title, folder, "");

        // The keys are the window's too, and no two shortcuts share one.
        var keys = _root.KeyboardAccelerators.Select(accelerator => (accelerator.Key, accelerator.Modifiers)).ToList();
        const VirtualKeyModifiers both = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;
        Must(keys.Distinct().Count() == keys.Count, "two of the window's shortcuts share a key");
        foreach (var key in new[] { VirtualKey.B, VirtualKey.P, VirtualKey.K, VirtualKey.T, VirtualKey.W, VirtualKey.D, VirtualKey.R, VirtualKey.F, VirtualKey.E, VirtualKey.S, VirtualKey.A, VirtualKey.Z, VirtualKey.M, VirtualKey.J, VirtualKey.Y, VirtualKey.Tab })
            Must(keys.Contains((key, both)), "Ctrl+Shift+" + key + " is not among the window's shortcuts");

        var home = _workspace!;
        var hidden = _preferences.HideRecentTitles;
        var folder = PinnedFolders.Normalize(Path.Combine(data, "switch-pane"));
        Directory.CreateDirectory(folder);
        var made = new List<TabHost>();
        try
        {
            var running = AllPanes.Where(pane => pane.IsRunning).ToHashSet();

            GoToPane(first);
            Must(await SwitchedToAsync(first), "the first pane did not take the keyboard");
            GoToPane(second);
            Must(await SwitchedToAsync(second), "the second pane did not take the keyboard");
            await PressAsync(second, "B", "back");
            Must(await SwitchedToAsync(first), "Ctrl+Shift+B did not go back");
            await PressAsync(first, "B", "back again");
            Must(await SwitchedToAsync(second), "Ctrl+Shift+B did not go to and fro");

            // The zoom stays on and goes with the keyboard.
            var zoomWas = _zoomOn;
            SetZoomOn(true, HostOf(second)!, second);
            await PressAsync(second, "B", "back with the zoom on");
            Must(await SwitchedToAsync(first) && _zoomOn && HostOf(first)!.Saved.Zoomed == first.Descriptor.Id, "going back did not keep the zoom");
            SetZoomOn(zoomWas, HostOf(first)!, first);

            // A workspace not shown, which remembers its other tab: only the pane gone to is recorded.
            var elsewhere = AddFolder(folder);
            TabHost Make(string title, params SavedPane[] panes)
            {
                var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), title, [.. panes]), select: false);
                made.Add(host);
                PlaceTab(host, follow: false);
                return host;
            }
            var away = Make("Switch away", Waiting("Switch away", folder));
            var split = Make("Switch split", Waiting("Switch left", folder), Waiting("Switch right", folder));
            var right = split.Panes[1];
            elsewhere.SelectedTabId = away.Saved.Id;
            Must(ReferenceEquals(_workspace, home) && !_tabs.TabItems.Contains(split.Item), "the tabs of the other workspace are on the strip");
            GoToPane(first);
            Must(await SwitchedToAsync(first), "the first pane did not take the keyboard again");
            GoToPane(right);
            Must(await SwitchedToAsync(right) && ReferenceEquals(_workspace, elsewhere), "a pane of a workspace not shown was not gone to");
            Must(!_paneHistory.Recent.Contains(away.Panes[0].LiveId) && !_paneHistory.Recent.Contains(split.Panes[0].LiveId), "a pane shown on the way was recorded");
            await HandleShortcutAsync("previous-pane");
            Must(await SwitchedToAsync(first) && ReferenceEquals(_workspace, home), "Ctrl+Shift+B did not go back to the other workspace");
            await PressAsync(first, "B", "back to a workspace not shown");
            Must(await SwitchedToAsync(right) && ReferenceEquals(_workspace, elsewhere), "Ctrl+Shift+B did not go to the pane in a workspace not shown");

            // The list, from a terminal: every open pane, the one before first and chosen; a second press opens no other.
            await HandleShortcutAsync("previous-pane");
            Must(await SwitchedToAsync(first), "the first pane was not gone back to before the list");
            async Task<PaneSwitcherView?> OpenAsync()
            {
                await PressAsync(first, "P", "the list");
                Must(await EventuallyAsync(() => _paneSwitcher is { Search.FocusState: not FocusState.Unfocused } && _dialogsOpen == 1), "Ctrl+Shift+P did not open the list with the keyboard in its search box");
                return _paneSwitcher;
            }
            List<string> Rows(PaneSwitcherView view) => [.. view.List.Items.OfType<ListViewItem>().Select(item => (string)item.Tag)];
            string? Chosen(PaneSwitcherView view) => (view.List.SelectedItem as ListViewItem)?.Tag as string;
            async Task ShutAsync() => Must(await SwitcherShutAsync(), "the list did not close");
            async Task HoldAsync(PaneSwitcherView view, VirtualKey key, string where) => Must(await HeldKeyAsync(key, () => _paneSwitcher == view), key + " acted before it came up, " + where);
            if (await OpenAsync() is { } view)
            {
                var rows = Rows(view);
                Must(rows.Count == AllPanes.Count() && rows.Distinct().Count() == rows.Count && rows[0] == first.LiveId && rows[1] == right.LiveId && Chosen(view) == right.LiveId,
                    $"the list does not have every open pane, the latest first: {rows.Count} of {AllPanes.Count()}");
                await HandleShortcutAsync("pane-list");
                await HandleShortcutAsync("previous-pane");
                Must(_dialogsOpen == 1 && _paneSwitcher == view && _activePane == first, "a shortcut pressed over the list did something");
                await TapKeyAsync(VirtualKey.Down);
                Must(await EventuallyAsync(() => Chosen(view) == rows[Math.Min(2, rows.Count - 1)]), "Down did not move the choice");
                for (var up = 0; up < 3; up++) await TapKeyAsync(VirtualKey.Up);
                Must(await EventuallyAsync(() => Chosen(view) == rows[^1]), "Up did not go round the end");
                view.Search.Text = "switch-pane right";
                Must(await EventuallyAsync(() => Rows(view).SequenceEqual([right.LiveId])) && Chosen(view) == right.LiveId, "the search did not find the pane by its folder and name");
                view.Search.Text = "no pane is called this";
                Must(await EventuallyAsync(() => view.List.Items.Count == 0 && view.Empty.Visibility == Visibility.Visible && !view.Dialog.IsPrimaryButtonEnabled), "a search that finds nothing does not say so");
                await TapKeyAsync(VirtualKey.Enter);
                Must(_paneSwitcher == view, "Enter with nothing found closed the list");
                try { await CaptureAsync(view.Dialog, Path.Combine(data, "pane-switcher-native.png")); } catch (Exception exception) { Diagnostics.Log("pane switcher: not captured: " + exception.Message); }
                await HoldAsync(view, VirtualKey.Escape, "in the search box");
                await ShutAsync();
                Must(await SwitchedToAsync(first) && first.Terminal!.HasFocus && ReferenceEquals(_workspace, home), "Esc did not give the keyboard back to the terminal");
                Must(_paneHistory.Recent.Take(2).SequenceEqual([first.LiveId, right.LiveId]), "Esc changed the order of the panes");
            }
            // Titles hidden on Home are hidden here, from the search and a screen reader too.
            SetHideRecentTitles(true);
            if (await OpenAsync() is { } untitled)
            {
                Must(!untitled.List.Items.OfType<ListViewItem>().Any(item => AutomationProperties.GetName(item).Contains("Switch right", StringComparison.Ordinal) || TextsIn((Panel)item.Content).Any(text => text.Contains("Switch", StringComparison.Ordinal))),
                    "a hidden title was in the list");
                untitled.Search.Text = "Switch right";
                Must(await EventuallyAsync(() => untitled.List.Items.Count == 0), "a search found a hidden title");
                untitled.Search.Text = "switch-pane";
                Must(await EventuallyAsync(() => untitled.List.Items.Count == 3), "a search did not find the panes of a folder with titles hidden");
                await TapKeyAsync(VirtualKey.Escape);
                await ShutAsync();
            }
            SetHideRecentTitles(hidden);
            Must(await SwitchedToAsync(first), "Esc did not give the keyboard back a second time");
            if (await OpenAsync() is { } pick)
            {
                pick.Search.Text = "switch-pane right";
                Must(await EventuallyAsync(() => Rows(pick).SequenceEqual([right.LiveId])), "the search did not find the pane to go to");
                await HoldAsync(pick, VirtualKey.Enter, "in the search box");
                await ShutAsync();
                Must(await SwitchedToAsync(right) && ReferenceEquals(_workspace, elsewhere), "Enter did not go to the pane chosen");
            }

            // From a pane that is not running, its button having the keyboard: held on the dialog's own buttons and on a row too, no key reaches it.
            GoToPane(right);
            Must(await SwitchedToAsync(right), "the pane that is not running did not take the keyboard");
            var button = SwitcherFocus();
            Must(button is Button, "the pane that is not running has no button with the keyboard");
            foreach (var (key, where, there) in new (VirtualKey, string, Func<object?, bool>)[]
            {
                (VirtualKey.Escape, "in the search box", at => at is TextBox), (VirtualKey.Escape, "on Cancel", at => at is Button { Name: "CloseButton" }), (VirtualKey.Escape, "on a row", at => at is ListViewItem),
                (VirtualKey.Enter, "on Cancel", at => at is Button { Name: "CloseButton" }), (VirtualKey.Space, "on Cancel", at => at is Button { Name: "CloseButton" })
            })
            {
                if (await OpenSwitcherAsync() is not { } over) { misses.Add("the list did not open over a pane that is not running"); break; }
                Must(await TabToAsync(there), "Tab did not reach the place " + where);
                await HoldAsync(over, key, where);
                await ShutAsync();
                Must(await SwitchedToAsync(right) && ReferenceEquals(SwitcherFocus(), button) && !right.IsRunning && !right.Starting, key + " " + where + " did not leave the pane that is not running as it was");
            }
            // Picked with each key that picks: the pane gone to is not running either.
            var left = split.Panes[0];
            foreach (var (key, where, there) in new (VirtualKey, string, Func<object?, bool>)[]
            {
                (VirtualKey.Enter, "on Switch", at => at is Button { Name: "PrimaryButton" }), (VirtualKey.Space, "on a row", at => at is ListViewItem), (VirtualKey.Enter, "on a row", at => at is ListViewItem)
            })
            {
                GoToPane(right);
                Must(await SwitchedToAsync(right), "the pane that is not running did not take the keyboard again");
                if (await OpenSwitcherAsync() is not { } over) { misses.Add("the list did not open to pick from"); break; }
                over.Search.Text = "switch-pane left";
                // Its tab is called after its first pane, so the other pane of it is found by the name as well; the one gone to is chosen.
                Must(await EventuallyAsync(() => Rows(over).SequenceEqual([right.LiveId, left.LiveId]) && Chosen(over) == left.LiveId), "the search did not find a split tab's panes by its name, and choose the one not current, " + where);
                Must(await TabToAsync(there), "Tab did not reach the place " + where);
                await HoldAsync(over, key, where);
                await ShutAsync();
                Must(await SwitchedToAsync(left) && !left.IsRunning && !left.Starting && !right.IsRunning && !right.Starting, key + " " + where + " did not go to the pane chosen, or started one");
            }

            // From the find bar, Esc gives the keyboard back to its box, not to the terminal.
            GoToPane(first);
            Must(await SwitchedToAsync(first), "the first pane was not gone to before its find bar");
            first.OpenFind();
            Must(await EventuallyAsync(() => SwitcherFocus() is TextBox), "the find bar did not take the keyboard");
            var box = SwitcherFocus();
            if (await OpenSwitcherAsync() is { } fromFind)
            {
                await HoldAsync(fromFind, VirtualKey.Escape, "opened from the find bar");
                await ShutAsync();
                await Task.Delay(300);
                Must(ReferenceEquals(SwitcherFocus(), box) && first.Find.IsOpen && !first.HoldsKeys(), "Esc did not give the keyboard back to the find bar's box");
            }
            else misses.Add("the list did not open from the find bar");
            first.Find.Close();
            Must(await EventuallyAsync(first.HoldsKeys), "the find bar did not give the keyboard back to the terminal");

            // From a notice over the terminal that is being scrolled, Esc gives the keyboard back to the notice.
            first.ShowHostNotice(string.Join(" ", Enumerable.Repeat("The connection was lost.", 150)), null);
            Must(await EventuallyAsync(() => first.NoticeRows.IsTabStop) && first.NoticeRows.Focus(FocusState.Keyboard) && await EventuallyAsync(() => ReferenceEquals(SwitcherFocus(), first.NoticeRows)), "a notice did not take the keyboard to be scrolled");
            if (await OpenSwitcherAsync() is { } fromNotice)
            {
                await HoldAsync(fromNotice, VirtualKey.Escape, "opened from a notice");
                await ShutAsync();
                await Task.Delay(300);
                Must(ReferenceEquals(SwitcherFocus(), first.NoticeRows) && _activePane == first && !first.HoldsKeys(), "Esc did not give the keyboard back to the notice");
            }
            else misses.Add("the list did not open from a notice");
            first.ShowHostNotice(null, null);
            Must(await EventuallyAsync(first.HoldsKeys), "the notice did not give the keyboard back to the terminal");

            // The notice closes, is left no room or is hidden while the list is up: the terminal has the keyboard, not a notice out of view.
            var noticeRows = first.NoticeRows;
            var words = string.Join(" ", Enumerable.Repeat("The connection was lost.", 150));
            void ShowTall() => Notify(InfoBarSeverity.Informational, "Switch smoke", string.Join("\n", Enumerable.Range(1, 60).Select(number => "Line " + number)));
            // Without an undo it is gone for good.
            foreach (var (how, scroller, show, go, undo) in new (string, ScrollViewer, Action, Action, Action?)[]
            {
                ("closed", noticeRows, () => first.ShowHostNotice(words, null), () => first.ShowHostNotice(null, null), null),
                ("left no room", noticeRows, () => first.ShowHostNotice(words, null), () => noticeRows.MaxHeight = 0, () => noticeRows.MaxHeight = NoticeLayout.MostOverPane(first.TerminalArea.ActualHeight)),
                ("hidden", noticeRows, () => first.ShowHostNotice(words, null), () => noticeRows.Visibility = Visibility.Collapsed, () => noticeRows.Visibility = Visibility.Visible),
                ("closed, the window's own", _noticeScroll, ShowTall, () => _notice.IsOpen = false, null),
                ("hidden with what it is in", _noticeScroll, ShowTall, () => _noticeHost.Visibility = Visibility.Collapsed, () => _noticeHost.Visibility = Visibility.Visible)
            })
            {
                show();
                Must(await EventuallyAsync(() => scroller.IsTabStop && NoticeScroll.InView(scroller)) && scroller.Focus(FocusState.Keyboard) && await EventuallyAsync(() => ReferenceEquals(SwitcherFocus(), scroller)), "a notice to be " + how + " did not take the keyboard");
                if (await OpenSwitcherAsync() is { } over)
                {
                    go();
                    Must(await EventuallyAsync(() => !scroller.IsTabStop), "a notice " + how + " is still a stop for the Tab key");
                    await HoldAsync(over, VirtualKey.Escape, "opened from a notice " + how + " since");
                    await ShutAsync();
                    Must(await EventuallyAsync(() => _activePane == first && first.HoldsKeys()), "Esc did not give the terminal the keyboard of a notice " + how);
                }
                else misses.Add("the list did not open from a notice to be " + how);
                if (undo is not null)
                {
                    undo();
                    Must(await EventuallyAsync(() => scroller.IsTabStop), "a notice " + how + " and shown again is no stop for the Tab key");
                }
                first.ShowHostNotice(null, null);
                _notice.IsOpen = false;
                GoToPane(first);
                Must(await SwitchedToAsync(first) && await EventuallyAsync(first.HoldsKeys), "the terminal does not have the keyboard after a notice " + how);
            }

            // The notice gone, and the keyboard given to the search box as the list closes, and to a button from there: it stays.
            var (panelWas, panelWasOpen) = (_preferences.ActivePanel, _panelOpen);
            OpenPanel("sessions", persist: false, animate: false);
            await Task.Delay(300);
            foreach (var further in new[] { false, true })
            {
                var railButton = _railItems["folders"].Button;
                bool Stays() => further ? ReferenceEquals(SwitcherFocus(), railButton) : SwitcherFocus() is TextBox at && Ancestor<AutoSuggestBox>(at) == _search;
                var place = further ? "a button" : "the search box";
                GoToPane(first);
                Must(await SwitchedToAsync(first), "the first pane was not gone to before " + place);
                ShowTall();
                Must(await EventuallyAsync(() => _noticeScroll.IsTabStop) && _noticeScroll.Focus(FocusState.Keyboard) && await EventuallyAsync(() => ReferenceEquals(SwitcherFocus(), _noticeScroll)), "a notice did not take the keyboard before " + place);
                if (await OpenSwitcherAsync() is { } over)
                {
                    _notice.IsOpen = false;
                    var given = false;
                    over.Dialog.Closed += (_, _) => { FocusSearch(); if (further) railButton.Focus(FocusState.Keyboard); given = Stays(); };
                    await HoldAsync(over, VirtualKey.Escape, "opened from a notice before " + place);
                    await ShutAsync();
                    Must(given, "the keyboard was not given to " + place + " as the list closed");
                    await Task.Delay(300);
                    Must(Stays(), "the closed list took the keyboard from " + place);
                }
                else misses.Add("the list did not open from a notice before " + place);
                _notice.IsOpen = false;
            }
            if (panelWasOpen) OpenPanel(panelWas, persist: false, animate: false); else await SetPanelOpen(false, persist: false, animate: false);

            if (await WrongDelayedJumpAsync(first, right) is { } delayed) misses.Add(delayed);

            if (await WrongPaneTwinsAsync(first, folder, Make) is { } twins) misses.Add(twins);
            // Neither key starts an agent or a shell.
            Must(AllPanes.Where(pane => pane.IsRunning).ToHashSet().SetEquals(running), "a pane was started or stopped");

            // A closed pane is passed over and does not come back.
            GoToPane(right);
            await SwitchedToAsync(right);
            GoToPane(first);
            Must(await SwitchedToAsync(first), "the first pane was not gone to before a close");
            var closed = right.LiveId;
            await ClosePaneAsync(split, right, decided: true);
            Must(!AllPanes.Any(pane => pane.LiveId == closed) && !_paneHistory.Recent.Contains(closed), "a closed pane is still recorded");
            await HandleShortcutAsync("previous-pane");
            Must(await EventuallyAsync(() => _activePane is { } now && now != first && now != right) && !AllPanes.Any(pane => pane.LiveId == closed), "Ctrl+Shift+B did not pass over a closed pane");

            if (await WrongStartedPanesAsync(first, data, made) is { } started) misses.Add(started);
        }
        finally
        {
            _paneSwitcher?.Dialog.Hide();
            await EventuallyAsync(() => _paneSwitcher is null && _dialogsOpen == 0);
            if (_preferences.HideRecentTitles != hidden) SetHideRecentTitles(hidden);
            foreach (var host in made) if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            if (!ReferenceEquals(_workspace, home)) SwitchWorkspace(home);
            if (WorkspaceOfFolder(folder) is not null) RemoveFolder(folder);
            _notice.IsOpen = false;
            GoToPane(second);
            await SwitchedToAsync(second);
        }
        return misses.Count == 0 ? null : string.Join("; ", misses);
    }

    /// <summary>Whether the user is in the pane, with the move there recorded: two moves in one turn of the UI thread, as no user makes them, are one.</summary>
    private async Task<bool> SwitchedToAsync(SessionPane pane) => await EventuallyAsync(() => _activePane == pane && SelectedHost == HostOf(pane) && pane.HoldsFocus() && !_paneHistory.Moving);

    private object? SwitcherFocus() => FocusManager.GetFocusedElement(_root.XamlRoot);

    /// <summary>Opens the list as its key does, from wherever the keyboard is.</summary>
    private async Task<PaneSwitcherView?> OpenSwitcherAsync()
    {
        _ = HandleShortcutAsync("pane-list");
        return await EventuallyAsync(() => _paneSwitcher is { Search.FocusState: not FocusState.Unfocused } && _dialogsOpen == 1) ? _paneSwitcher : null;
    }

    private async Task<bool> SwitcherShutAsync() => await EventuallyAsync(() => _paneSwitcher is null && _dialogsOpen == 0);

    /// <summary>
    /// A pane named whose tab has yet to load has the keyboard once it has loaded, from a button that has kept it meanwhile; not when the
    /// keyboard went from that button and came back to it, nor when a find box or a notice was given it. <paramref name="first"/> runs, and
    /// <paramref name="away"/> is in a tab of another workspace. Returns what went wrong, or null.
    /// </summary>
    private async Task<string?> WrongDelayedJumpAsync(SessionPane first, SessionPane away)
    {
        var misses = new List<string>();
        void Must(bool holds, string miss) { if (!holds) misses.Add(miss + " (on " + (SwitcherFocus()?.GetType().Name ?? "nothing") + ")"); }
        // Moves the keyboard as the pane, or a part of it, loads, before the pane's own queued turn to take it.
        void AsItLoads(SessionPane pane, Action move, FrameworkElement? part = null)
        {
            var loads = part ?? pane;
            void Moves(object sender, RoutedEventArgs args) { loads.Loaded -= Moves; if (pane.FocusWanted) move(); else misses.Add("the pane was not waiting for the keyboard as it loaded"); }
            loads.Loaded += Moves;
        }
        async Task StaysAsync(SessionPane pane, object? on, string what)
        {
            Must(await EventuallyAsync(() => pane.IsLoaded && !pane.FocusWanted), "the pane gone to did not load, " + what);
            await Task.Delay(300);
            Must(ReferenceEquals(SwitcherFocus(), on), "a pane that loaded late took the keyboard " + what);
        }
        var (button, other) = (_railItems["folders"].Button, _railItems["sessions"].Button);
        try
        {
            foreach (var moved in new[] { false, true })
            {
                GoToPane(first);
                Must(await SwitchedToAsync(first), "the first pane was not gone to before a late one");
                Must(button.Focus(FocusState.Keyboard) && ReferenceEquals(SwitcherFocus(), button), "a button of the rail did not take the keyboard");
                if (moved) AsItLoads(away, () => { other.Focus(FocusState.Keyboard); button.Focus(FocusState.Keyboard); });
                GoToPane(away);
                Must(away.FocusWanted, "the pane gone to had loaded already");
                if (moved) await StaysAsync(away, button, "from the button it had come back to");
                else Must(await SwitchedToAsync(away), "a pane that loaded late did not take the keyboard from the button it was named from");
            }

            // A find box in the pane itself, open since before.
            GoToPane(first);
            Must(await SwitchedToAsync(first), "the first pane was not gone to before its find box");
            first.OpenFind();
            Must(await EventuallyAsync(() => SwitcherFocus() is TextBox), "the find box did not take the keyboard");
            var box = SwitcherFocus() as TextBox;
            GoToPane(away);
            Must(await SwitchedToAsync(away), "the late pane was not gone to from a find box");
            AsItLoads(first, () => box?.Focus(FocusState.Keyboard));
            GoToPane(first);
            await StaysAsync(first, box, "from its find box");
            first.Find.Close();

            // And a notice to be scrolled.
            first.ShowHostNotice(string.Join(" ", Enumerable.Repeat("The connection was lost.", 150)), null);
            Must(await EventuallyAsync(() => first.NoticeRows.IsTabStop), "the notice has nothing to scroll");
            GoToPane(away);
            Must(await SwitchedToAsync(away), "the late pane was not gone to from a notice");
            AsItLoads(first, () => first.NoticeRows.Focus(FocusState.Keyboard), first.NoticeRows);
            GoToPane(first);
            await StaysAsync(first, first.NoticeRows, "from a notice");
        }
        finally
        {
            first.Find.Close();
            first.ShowHostNotice(null, null);
            GoToPane(first);
            await SwitchedToAsync(first);
        }
        return misses.Count == 0 ? null : string.Join("; ", misses);
    }

    /// <summary>
    /// Two open panes with one saved id: a pinned split tab whose panes were moved into another tab, opened again from its pin. Each is a pane
    /// of its own to go back to and to pick. Returns what went wrong, or null.
    /// </summary>
    private async Task<string?> WrongPaneTwinsAsync(SessionPane first, string folder, Func<string, SavedPane[], TabHost> make)
    {
        SavedPane Waiting(string title) => new(Guid.NewGuid().ToString("N"), "shell", title, folder, "");
        var target = make("Switch target", [Waiting("Switch target")]);
        var source = make("Switch pinned", [Waiting("Switch one"), Waiting("Switch two")]);
        ShowHost(source);
        var group = SavedNow(source);
        TabHost? again = null;
        try
        {
            PinGroup(group);
            var moved = source.Panes.ToArray();
            MoveTabInto(source, target, target.Panes[0].Descriptor.Id, PaneDirection.Right);
            again = OpenGroup(group);
            if (again is null || !moved.All(pane => again.Panes.Any(twin => twin != pane && twin.Descriptor.Id == pane.Descriptor.Id))) return "the pinned tab opened again does not have the ids of the panes moved out of it";
            var twins = again.Panes.ToArray();
            GoToPane(moved[0]);
            if (!await SwitchedToAsync(moved[0])) return "a moved pane was not gone to";
            GoToPane(twins[0]);
            if (!await SwitchedToAsync(twins[0])) return "the pane with the same saved id was not gone to";
            foreach (var expected in new[] { moved[0], twins[0] })
            {
                await HandleShortcutAsync("previous-pane");
                if (!await SwitchedToAsync(expected)) return "Ctrl+Shift+B did not go between two panes with one saved id";
            }
            if (await OpenSwitcherAsync() is not { } view) return "the list did not open with two panes of one saved id";
            var rows = view.List.Items.OfType<ListViewItem>().Select(item => (string)item.Tag).ToList();
            await TapKeyAsync(VirtualKey.Enter);
            if (!await SwitcherShutAsync() || !await SwitchedToAsync(moved[0])) return "the list did not go to the other pane of one saved id";
            if (rows.Count != AllPanes.Count() || rows.Distinct().Count() != rows.Count) return "the list does not have both panes of one saved id";
            // One closes: the other keeps its place.
            await CloseTabAsync(again.Item, decided: true);
            return _paneHistory.Recent.Contains(moved[0].LiveId) && !_paneHistory.Recent.Contains(twins[0].LiveId) ? null : "closing a pane dropped the other of its saved id";
        }
        finally
        {
            if (again is not null && _open.ContainsKey(again.Item)) await CloseTabAsync(again.Item, decided: true);
            ChangePins(_ => _preferences.TabGroups = TabGroups.Remove(_preferences.TabGroups, group.Id));
            SavePreferences();
            GoToPane(first);
            await SwitchedToAsync(first);
        }
    }

    /// <summary>
    /// Panes started together: the keyboard that goes from one to the next as they start is no move of the user's; and a sub-agent the user had
    /// chosen, restarted in the background, is not given the keyboard by Ctrl+Shift+B, with the zoom on or off. Returns what went wrong, or null.
    /// </summary>
    private async Task<string?> WrongStartedPanesAsync(SessionPane first, string data, List<TabHost> made)
    {
        var misses = new List<string>();
        void Must(bool holds, string miss) { if (!holds) misses.Add(miss + " (on " + (_activePane?.NameText ?? "no pane") + ")"); }
        TabHost Make(string title)
        {
            SavedPane Waiting(string name) => new(Guid.NewGuid().ToString("N"), "shell", title + " " + name, data, "");
            var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), title, [Waiting("one"), Waiting("two")]), select: false);
            made.Add(host);
            return host;
        }
        async Task TogetherAsync(TabHost host)
        {
            await StartTogetherAsync(() => Task.WhenAll(host.Panes.Select(pane => ResumePaneAsync(pane, SmokeStart with { Together = true }))));
            Must(host.Panes.All(pane => pane.IsRunning), "the panes started together do not all run");
            await Task.Delay(300);
        }
        async Task StopAsync(TabHost host)
        {
            foreach (var pane in host.Panes) await pane.Terminal!.StopAsync();
            Must(await EventuallyAsync(() => host.Panes.All(pane => !pane.IsRunning)), "the panes did not stop");
        }

        // Ordinary panes, in the tab shown: from their buttons, and once more with one of them running already.
        var plain = Make("Switch started");
        GoToPane(first);
        await SwitchedToAsync(first);
        GoToPane(plain.Panes[0]);
        Must(await SwitchedToAsync(plain.Panes[0]), "the pane to start was not gone to");
        SettlePaneMove();
        var before = _paneHistory.Recent.ToList();
        await TogetherAsync(plain);
        SettlePaneMove();
        Must(_paneHistory.Recent.SequenceEqual(before), "panes started together were recorded as gone to");
        await plain.Panes[1].Terminal!.StopAsync();
        Must(await EventuallyAsync(() => !plain.Panes[1].IsRunning), "a pane did not stop");
        await TogetherAsync(plain);
        SettlePaneMove();
        Must(_paneHistory.Recent.SequenceEqual(before), "a pane started beside a running one was recorded as gone to");

        // A lead and its sub-agent.
        var team = Make("Switch team");
        var (lead, child) = (team.Panes[0], team.Panes[1]);
        var (leadId, childId) = (lead.Descriptor.Id, child.Descriptor.Id);
        var zoomWas = _zoomOn;
        try
        {
            _paneTeams[leadId] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude" };
            AddChild(leadId, childId, "claude", Profiles.First(profile => profile.Agent == "claude"), "Switched", DateTimeOffset.UtcNow);
            foreach (var zoom in new[] { false, true })
            {
                var how = zoom ? ", the zoom on" : ", the zoom off";
                GoToPane(first);
                await SwitchedToAsync(first);
                if (_zoomOn != zoom) SetZoomOn(zoom, HostOf(first)!, first);
                GoToPane(child);
                Must(await SwitchedToAsync(child), "the sub-agent named was not gone to" + how);
                GoToPane(first);
                Must(await SwitchedToAsync(first) && child.Choice.WhenLeft, "the sub-agent left is not remembered as chosen" + how);
                await TogetherAsync(team);
                Must(_activePane == first && !child.Chosen && !child.Choice.WhenLeft, "a sub-agent started in the background is still the user's" + how);
                await HandleShortcutAsync("previous-pane");
                await Task.Delay(300);
                Must(await SwitchedToAsync(lead) && !child.HoldsFocus() && !child.Chosen, "Ctrl+Shift+B gave a restarted sub-agent the keyboard" + how);
                if (zoom) Must(team.Saved.Zoomed == leadId, "the zoom did not go to the lead");

                // Named and left since it runs, it is gone back to; the list opened from it and closed leaves it as it was.
                GoToPane(child);
                Must(await SwitchedToAsync(child), "the running sub-agent named was not gone to" + how);
                GoToPane(first);
                await SwitchedToAsync(first);
                await HandleShortcutAsync("previous-pane");
                Must(await SwitchedToAsync(child) && child.HoldsKeys(), "Ctrl+Shift+B did not go back to the sub-agent the user had" + how);
                foreach (var key in new[] { VirtualKey.Escape, VirtualKey.Enter })
                {
                    if (await OpenSwitcherAsync() is not { } view) { misses.Add("the list did not open over a sub-agent" + how); break; }
                    if (key == VirtualKey.Enter) Must(await TabToAsync(at => at is Button { Name: "CloseButton" }), "Tab did not reach Cancel over a sub-agent" + how);
                    Must(await HeldKeyAsync(key, () => _paneSwitcher == view), key + " acted before it came up over a sub-agent" + how);
                    Must(await SwitcherShutAsync() && await SwitchedToAsync(child) && child.HoldsKeys(), key + " did not give the sub-agent the keyboard back" + how);
                }
                Must(_paneTeams[childId].Turns?.Control == ChildControl.Lead, "a key took the sub-agent over from its lead" + how);
                await StopAsync(team);
            }
        }
        finally
        {
            GoToPane(first);
            await SwitchedToAsync(first);
            if (_zoomOn != zoomWas) SetZoomOn(zoomWas, HostOf(first)!, first);
            foreach (var host in new[] { plain, team }) if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            _paneTeams.Remove(childId); _paneTeams.Remove(leadId);
            _comms.Forget(leadId);
        }
        return misses.Count == 0 ? null : string.Join("; ", misses);
    }

    // ---- keys through the window, as Windows delivers them ----
    //
    // Posted to the window's own input site, which routes them to whatever in the window has the keyboard, active or not: they reach no other
    // window, as sent input would. A terminal has a window of its own and takes its keys by TerminalView.PressKeyAsync.

    private const uint KeyDownMessage = 0x0100, KeyUpMessage = 0x0101;

    private void PostKey(VirtualKey key, bool down, bool again = false)
    {
        nint site = 0;
        EnumChildWindows(WinRT.Interop.WindowNative.GetWindowHandle(this), (window, _) =>
        {
            var name = new StringBuilder(64);
            if (GetClassName(window, name, name.Capacity) == 0 || name.ToString() != "InputSiteWindowClass") return true;
            site = window;
            return false;
        }, 0);
        // The count of one, whether the key was down already, and whether it goes up.
        if (site == 0 || !PostMessage(site, down ? KeyDownMessage : KeyUpMessage, (nuint)key, down ? again ? 0x40000001 : 1 : unchecked((nint)0xC0000001u)))
            throw new InvalidOperationException("The window took no key.");
    }

    private async Task TapKeyAsync(VirtualKey key)
    {
        PostKey(key, down: true);
        await Task.Delay(40);
        PostKey(key, down: false);
        await Task.Delay(60);
    }

    /// <summary>Holds the key down until it repeats, then lets it go. Whether <paramref name="still"/> held all the while.</summary>
    private async Task<bool> HeldKeyAsync(VirtualKey key, Func<bool> still)
    {
        PostKey(key, down: true);
        var held = true;
        for (var again = 0; again < 3; again++)
        {
            await Task.Delay(80);
            held &= still();
            PostKey(key, down: true, again: true);
        }
        await Task.Delay(80);
        held &= still();
        PostKey(key, down: false);
        return held;
    }

    /// <summary>Tabs through the dialog until the keyboard is <paramref name="there"/>.</summary>
    private async Task<bool> TabToAsync(Func<object?, bool> there)
    {
        for (var tabs = 0; tabs < 8 && !there(SwitcherFocus()); tabs++) await TapKeyAsync(VirtualKey.Tab);
        return there(SwitcherFocus());
    }

    private delegate bool ChildWindow(nint window, nint data);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumChildWindows(nint parent, ChildWindow each, nint data);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int length);
}
