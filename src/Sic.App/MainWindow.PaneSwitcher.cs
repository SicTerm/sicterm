using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Sic.App;

/// <summary>
/// Back to previous work: Ctrl+Shift+B goes to the pane used before this one, and back again, and Ctrl+Shift+P lists every open pane to pick
/// one from. Both go by the panes used since SicTerm started (<see cref="PaneHistory"/>), whichever tab and workspace they are in now, and
/// neither opens or starts anything.
/// </summary>
internal sealed partial class MainWindow
{
    private readonly PaneHistory _paneHistory = new();
    private bool _paneSettleQueued;

    /// <summary>
    /// The user moves to another pane: called as the active pane is about to change. Showing a pane may pass through others at once (the tab
    /// another workspace remembers, that tab's own pane), so what is recorded is the pane active once all of it is done.
    /// </summary>
    private void NotePaneMove()
    {
        // What a restore shows is not the user's doing; the pane it ends on is recorded as they leave it.
        if (!_started || _closing || _restoring) return;
        _paneHistory.Begin(_activePane?.LiveId);
        if (_paneSettleQueued) return;
        _paneSettleQueued = DispatcherQueue.TryEnqueue(() => { _paneSettleQueued = false; SettlePaneMove(); });
    }

    /// <summary>Records the pane the user has come to. Not during a drag, which shows the tabs it is held over and goes back from them.</summary>
    private void SettlePaneMove()
    {
        if (_draggedPane is null && _draggedTab is null) _paneHistory.Settle(_activePane?.LiveId);
    }

    /// <summary>
    /// The pane that going back to <paramref name="pane"/> ends in: itself, or for a sub-agent the user had not chosen when they left it, or
    /// that was started since, the one that has the keyboard in its place. Going back is no choice of a sub-agent.
    /// </summary>
    private SessionPane LandingOf(SessionPane pane) => LeadIdOf(pane) is null || pane.Choice.WhenLeft ? pane : KeyboardFor(pane).Pane;

    /// <summary>Ctrl+Shift+B: shows the open pane used last before this one, in whatever tab and workspace it is, and gives it the keyboard.</summary>
    private void GoBackToPreviousPane()
    {
        if (_dialogsOpen > 0 || _paneSwitcher is not null || _draggedPane is not null || _draggedTab is not null) return;
        SettlePaneMove();
        var open = AllPanes.ToDictionary(pane => pane.LiveId, StringComparer.Ordinal);
        _paneHistory.Keep(open.Keys);
        // One on its way out is passed over; it keeps its place, since the question before its close may be answered with Cancel.
        if (_paneHistory.Previous(_activePane?.LiveId, id => open[id] is var pane && !Leaving(pane) && !pane.Closing && LandingOf(pane) != _activePane) is not { } previous)
        {
            NotifyBriefly("No previous pane", "");
            return;
        }
        var target = open[previous];
        if (LeadIdOf(target) is null || target.Choice.WhenLeft) GoToPane(target);
        else ShowPickedPane(target);
        SettlePaneMove();
    }

    /// <summary>The dialog Ctrl+Shift+P opened, while it is up; for verification.</summary>
    private sealed record PaneSwitcherView(ContentDialog Dialog, TextBox Search, ListView List, TextBlock Empty);
    private PaneSwitcherView? _paneSwitcher;

    /// <summary>The open panes as the switcher lists them (<see cref="PaneSwitcher.Ranked"/>), with their titles or, while Home hides those, without.</summary>
    private IReadOnlyList<PaneChoice> PaneChoices()
    {
        var hidden = _preferences.HideRecentTitles;
        var choices = new List<PaneChoice>();
        foreach (var workspace in _workspaces)
        {
            var name = WorkspaceName(workspace);
            var hosts = HostsOf(workspace).ToList();
            for (var tab = 0; tab < hosts.Count; tab++)
                for (var index = 0; index < hosts[tab].Panes.Count; index++)
                {
                    var (host, pane) = (hosts[tab], hosts[tab].Panes[index]);
                    if (Leaving(pane) || pane.Closing) continue;
                    var saved = pane.Descriptor;
                    var agent = Theme.PaneAgentName(saved, _preferences.Agents);
                    var title = RecentWork.Title(pane.Label, agent, hidden);
                    var place = hidden ? PaneSwitcher.Place(tab + 1, index + 1, host.Panes.Count) : HostLabel(host) is var label && label != title ? label : "";
                    var folder = SeparateCopies.Label(saved.FolderKey) ?? (saved.WorkingDirectory.Length > 0 ? Paths.Leaf(saved.WorkingDirectory) : "");
                    choices.Add(new(pane.LiveId, title, name, place, agent, folder, pane.Session.Words, pane == _activePane));
                }
        }
        return PaneSwitcher.Ranked(choices, _paneHistory.Recent);
    }

    /// <summary>
    /// Ctrl+Shift+P: the open panes in a dialog with the keyboard in its search box. Up and Down move the choice, Enter or a click goes to it as
    /// <see cref="GoToPane"/> does, and Esc leaves everything as it was, the keyboard where it came from. Not over another dialog.
    /// </summary>
    private async Task ShowPaneSwitcherAsync()
    {
        if (_dialogsOpen > 0 || _paneSwitcher is not null || _draggedPane is not null || _draggedTab is not null) return;
        SettlePaneMove();
        _paneHistory.Keep(AllPanes.Select(pane => pane.LiveId));
        var choices = PaneChoices();
        if (choices.Count == 0) { NotifyBriefly("No open panes", ""); return; }
        var fromPane = _activePane is not null && !KeyboardHeldOutsidePanes() && !KeyboardOnStrip();
        // The control the user was at, the find bar's box or a button. A terminal, and a pane that holds the keyboard itself, are none, and take it
        // their own way; so is a scroller, where the keyboard falls when nothing has it, but for a notice's, which is scrolled from there.
        var from = FocusManager.GetFocusedElement(_root.XamlRoot) as Control;
        var fromState = from?.FocusState ?? FocusState.Unfocused;
        var notice = from is null ? null : NoticeHolding(from);
        if (from is ScrollViewer && from != notice) from = null;

        // As they are now: a pane may close while the list is up.
        var looks = AllPanes.ToDictionary(pane => pane.LiveId, pane => (pane.Descriptor.AgentId, pane.Session.Mark), StringComparer.Ordinal);
        var search = new TextBox { PlaceholderText = "Search open panes", FontFamily = Theme.Body, IsSpellCheckEnabled = false };
        AutomationProperties.SetName(search, "Search open panes");
        // Its rows hold agents' icons, which do not fade (Theme.IconRowMotion).
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, ItemContainerTransitions = Theme.IconRowMotion() };
        AutomationProperties.SetName(list, "Open panes");
        var empty = _theme.Tertiary("No matching panes");
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        var body = new Grid();
        body.Children.Add(list); body.Children.Add(empty);
        // One width whatever the search leaves, and never less height than it has had, so the dialog stays in place as it is typed in.
        var content = new Grid { RowSpacing = 10, Width = Math.Clamp(_root.ActualWidth - 96, 260, 560) };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        list.MaxHeight = Math.Clamp(_root.ActualHeight - 280, 96, 380);
        body.SizeChanged += (_, args) => body.MinHeight = Math.Max(body.MinHeight, Math.Min(args.NewSize.Height, list.MaxHeight));
        Grid.SetRow(body, 1);
        content.Children.Add(search); content.Children.Add(body);

        var dialog = Dialog("Switch pane", content, "Switch");
        dialog.Resources["ContentDialogMaxWidth"] = 640.0;
        string? chosen = null;
        void Choose(string? id)
        {
            if (id is null) return;
            chosen = id;
            dialog.Hide();
        }
        string? Selected() => (list.SelectedItem as ListViewItem)?.Tag as string;
        void Select(int index)
        {
            list.SelectedIndex = index;
            if (index >= 0) list.ScrollIntoView(list.SelectedItem);
        }
        void Fill()
        {
            var shown = PaneSwitcher.Matching(choices, search.Text);
            list.Items.Clear();
            foreach (var choice in shown) list.Items.Add(SwitcherRow(choice, looks[choice.Id].AgentId, looks[choice.Id].Mark));
            empty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = shown.Count > 0;
            Select(PaneSwitcher.Start(shown));
        }
        // Enter and Esc, and Space on a row, act as they come up, wherever in the dialog the keyboard is: held down, they would go on into what
        // the dialog gives the keyboard back to, a terminal or the first button of a pane that is not running, which starts its agent. Left to
        // the dialog, they act as they go down, and Enter on Cancel switches. A key already down as the dialog opened does nothing.
        (VirtualKey Key, Action Act)? held = null;
        void KeyDown(KeyRoutedEventArgs args)
        {
            Action? act = args.Key switch
            {
                VirtualKey.Enter => args.OriginalSource is Button { Name: "CloseButton" } ? dialog.Hide : () => Choose(Selected()),
                VirtualKey.Escape => dialog.Hide,
                VirtualKey.Space when args.OriginalSource is ListViewItem => () => Choose(Selected()),
                _ => null
            };
            if (act is not null)
            {
                if (!args.KeyStatus.WasKeyDown) held = (args.Key, act);
                args.Handled = true;
            }
            else if (args.Key is VirtualKey.Up or VirtualKey.Down && args.OriginalSource is not Button)
            {
                Select(PaneSwitcher.Step(list.Items.Count, list.SelectedIndex, args.Key == VirtualKey.Down ? 1 : -1));
                if (args.OriginalSource is ListViewItem) (list.SelectedItem as Control)?.Focus(FocusState.Keyboard);
                args.Handled = true;
            }
        }
        void KeyUp(KeyRoutedEventArgs args)
        {
            if (held is not { } press || press.Key != args.Key) return;
            held = null;
            args.Handled = true;
            press.Act();
        }
        search.TextChanged += (_, _) => Fill();
        dialog.PreviewKeyDown += (_, args) => KeyDown(args);
        dialog.PreviewKeyUp += (_, args) => KeyUp(args);
        list.ItemClick += (_, args) => Choose((args.ClickedItem as FrameworkElement)?.Tag as string);
        dialog.PrimaryButtonClick += (_, _) => chosen ??= Selected();
        dialog.Opened += (_, _) => search.Focus(FocusState.Programmatic);
        Fill();
        _paneSwitcher = new(dialog, search, list, empty);
        // Whether the user has given the keyboard to something since the dialog let it go. Not where WinUI puts it as the dialog closes or the
        // notice it was opened from goes: back where it was or, that gone, on some button. A text box is never such a place.
        var moved = false;
        void Moving(object? sender, GettingFocusEventArgs args)
        {
            static bool Within(DependencyObject part, DependencyObject holder)
            {
                for (var at = part; at is not null; at = VisualTreeHelper.GetParent(at)) if (ReferenceEquals(at, holder)) return true;
                return false;
            }
            if (args.Cancel || args.NewFocusedElement is not { } to || Within(to, dialog)) return;
            var old = args.OldFocusedElement;
            var left = old is null or FrameworkElement { IsLoaded: false } || Within(old, dialog) || notice is not null && NoticeHolding(old) == notice;
            var asked = MouseHeld || Tabbed(args.Direction);
            if (ReferenceEquals(to, from) || left && !asked && to is not TextBox) moved = false;
            else if (asked || TakesKeyboard(left ? null : old, to)) moved = true;
        }
        FocusManager.GettingFocus += Moving;
        try
        {
            // Refused when another dialog was asked for in the same moment and has not opened yet.
            try { await dialog.ShowAsync(); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { chosen = null; Diagnostics.Log("pane switcher: " + exception.Message); }
            finally { _paneSwitcher = null; }
            // This dialog's own close is counted, and has given the keyboard back, before the pane takes it.
            for (var wait = 0; _dialogsOpen > 0 && wait < 20; wait++) await Task.Delay(50);
        }
        finally { FocusManager.GettingFocus -= Moving; }
        if (_dialogsOpen > 0 || _closing) return;
        if (chosen is not null)
        {
            if (AllPanes.FirstOrDefault(open => open.LiveId == chosen) is { } pane && !Leaving(pane) && !pane.Closing)
            {
                GoToPane(pane);
                SettlePaneMove();
                return;
            }
            NotifyBriefly("The pane has closed", "");
        }
        if (moved || from is not null && BackOn(from, fromState, notice)) return;
        // The pane active now: the one it was opened from may have closed meanwhile. From a notice no longer in view the keyboard goes there
        // from wherever the dialog let it fall, the window's own notice included, which is in no pane.
        if (_activePane is { } active && (notice is not null || fromPane && !KeyboardHeldOutsidePanes())) active.FocusInput();
    }

    /// <summary>
    /// Whether the keyboard is back on the control it was on before a dialog. The dialog gives it back itself; where it did not, it is given
    /// here. False for a control that has gone, whose pane is no longer the active one, or whose <paramref name="notice"/> closed, was hidden or
    /// has no room left; and for a notice's scroller with nothing to scroll any more.
    /// </summary>
    private bool BackOn(Control control, FocusState state, ScrollViewer? notice)
    {
        if (!control.IsLoaded || PaneHolding(control) is { } pane && pane != _activePane) return false;
        if (notice is not null && !(control == notice ? NoticeScroll.Scrolls(notice) : NoticeScroll.InView(notice))) return false;
        if (ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), control)) return true;
        return !KeyboardHeldOutsidePanes() && control.Focus(state == FocusState.Unfocused ? FocusState.Programmatic : state);
    }

    /// <summary>A pane's row in the switcher: its agent's tile, its title over where it is, and its state at the right.</summary>
    private ListViewItem SwitcherRow(PaneChoice choice, string agentId, StatusMark shown)
    {
        var row = new Grid { ColumnSpacing = 10, Tag = choice.Id, Padding = new Thickness(0, 6, 0, 6) };
        for (var column = 0; column < 4; column++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = column == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var tile = _theme.AgentTile(agentId, 20);
        tile.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(tile);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = _theme.BodyText(choice.Title, 13); name.TextTrimming = TextTrimming.CharacterEllipsis;
        words.Children.Add(name); words.Children.Add(_theme.Tertiary(choice.Detail));
        Grid.SetColumn(words, 1); row.Children.Add(words);
        var state = _theme.Tertiary(choice.Current ? "Current · " + choice.Status : choice.Status);
        Grid.SetColumn(state, 2); row.Children.Add(state);
        var mark = StatusMarkView.ForRow();
        mark.Show(shown, _theme.PanelMarks);
        mark.Visibility = shown == StatusMark.None ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(mark, 3); row.Children.Add(mark);
        var item = new ListViewItem { Content = row, Tag = choice.Id, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(item, choice.Spoken);
        return item;
    }
}
