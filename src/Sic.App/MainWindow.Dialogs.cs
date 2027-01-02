using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Sic.App;

internal sealed partial class MainWindow
{
    private ContentDialog Dialog(string title, object content, string primary, bool trackOpen = true)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = _root.XamlRoot, Title = title, Content = content, PrimaryButtonText = primary,
            CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = _root.RequestedTheme
        };
        _theme.Accentuate(dialog.Resources);
        // The drag areas sit above everything in the window, the dialog and its overlay included, so they stand down while
        // a dialog is up, as WinUI's own title bar does.
        if (!trackOpen) return dialog;
        dialog.Opened += (_, _) => { _dialogsOpen++; UpdateDragRegions(); };
        dialog.Closed += (_, _) => { _dialogsOpen = Math.Max(0, _dialogsOpen - 1); UpdateDragRegions(); };
        return dialog;
    }

    /// <summary>The dialog F1 opened, while it is up; for verification.</summary>
    private ContentDialog? _keyboardHelp;
    private ScrollViewer? _keyboardHelpScroll;

    /// <summary>
    /// F1: the keyboard reference (<see cref="KeyboardReference"/>) in a dialog of its own, under the mark and the name as
    /// Settings → About shows them. Close, Enter or Esc closes it; Get set up and Welcome tour close it and open theirs. Nothing opens
    /// while another dialog is up, since WinUI shows one at a time.
    /// </summary>
    private async Task ShowKeyboardHelpAsync()
    {
        if (_dialogsOpen > 0 || _keyboardHelp is not null) return;
        // A grid whose last row takes what height is left: the list scrolls in it when the window is too short for all of it.
        // ContentDialog's own scroll viewer does not scroll down, and in a StackPanel the list ran past the dialog's bottom, cut off
        // (Chris, November 12, 2026).
        var content = new Grid { RowSpacing = 14 };
        for (var row = 0; row < 4; row++) content.RowDefinitions.Add(new RowDefinition { Height = row == 3 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        void Row(FrameworkElement element) { Grid.SetRow(element, content.Children.Count); content.Children.Add(element); }
        Row(BuildAbout(tagline: false));
        Row(_theme.Divider());
        Row(_theme.Eyebrow("Keyboard shortcuts"));
        var list = BuildShortcutList();
        // Room beside the list for the scroll bar, which would lie over the text.
        list.Margin = new Thickness(0, 0, 16, 0);
        Row(_keyboardHelpScroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var dialog = Dialog("", content, "");
        dialog.Title = null;
        dialog.PrimaryButtonText = "Get set up";
        dialog.SecondaryButtonText = "Welcome tour";
        dialog.CloseButtonText = "Close";
        dialog.DefaultButton = ContentDialogButton.Close;
        // Room for the keys and what they do side by side; ContentDialog's own limit is 548.
        dialog.Resources["ContentDialogMaxWidth"] = 720.0;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, "Keyboard shortcuts");
        _keyboardHelp = dialog;
        dialog.Closed += (_, _) => _keyboardHelp = null;
        // Refused when another dialog was asked for in the same moment and has not opened yet.
        var result = ContentDialogResult.None;
        try { result = await dialog.ShowAsync(); }
        catch (Exception) { _keyboardHelp = null; }
        if (result == ContentDialogResult.None) return;
        // This dialog's own close is counted before the next one opens.
        for (var wait = 0; _dialogsOpen > 0 && wait < 20; wait++) await Task.Delay(50);
        if (_dialogsOpen > 0 || _closing) return;
        if (result == ContentDialogResult.Primary) await ShowSetupGuideAsync();
        else await ShowWelcomeAsync();
    }

    private async Task<bool> ConfirmAsync(string title, string message, string primary) =>
        await Dialog(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 440, FontFamily = Theme.Body }.Sized(14), primary).ShowAsync() == ContentDialogResult.Primary;

    /// <summary>The multi-line paste question while it is up: the dialog, the text it shows and its Don't ask again box; for verification.</summary>
    private sealed record PasteQuestionView(ContentDialog Dialog, TextBlock Text, CheckBox DontAsk);
    private PasteQuestionView? _pasteQuestion;

    /// <summary>
    /// Settings → Terminal → Confirm multi-line pastes into PowerShell (docs/decisions/clipboard.md): the text as it will be
    /// sent, the first 4,000 characters of it, with Paste, the default as in Windows Terminal, and Cancel. Don't ask again, with
    /// Paste, turns the setting off. The keyboard starts on the text rather than on the box, so a stray Space does not tick it.
    /// With another dialog up the paste is not sent, since WinUI shows one at a time and the paste cannot have been meant then.
    /// </summary>
    private async Task<bool> ConfirmPasteAsync(string text, string shell)
    {
        if (_dialogsOpen > 0 || _pasteQuestion is not null) return false;
        var shown = text.Replace('\r', '\n');
        if (shown.Length > 4000) shown = shown[..(char.IsHighSurrogate(shown[3999]) ? 3999 : 4000)] + "\n…";
        var content = new StackPanel { Spacing = 12, MinWidth = 400, MaxWidth = 520 };
        var intro = _theme.BodyText(shell + " runs each line the moment it is pasted.", 13);
        intro.TextWrapping = TextWrapping.Wrap; intro.TextTrimming = TextTrimming.None;
        content.Children.Add(intro);
        var preview = new TextBlock { Text = shown, FontFamily = Theme.Mono, Foreground = _theme.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }.Sized(12);
        content.Children.Add(new Border
        {
            Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 8, 10, 8),
            Child = new ScrollViewer { Content = preview, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        });
        var dontAsk = new CheckBox { Content = "Don't ask again" };
        content.Children.Add(dontAsk);
        var title = "Paste " + ClipboardText.LineCount(text) + " lines into " + shell + "?";
        var focusHost = new ContentControl
        {
            Content = content, IsTabStop = true, UseSystemFocusVisuals = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(focusHost, title);
        var dialog = Dialog(title, focusHost, "Paste");
        _pasteQuestion = new PasteQuestionView(dialog, preview, dontAsk);
        dialog.Closed += (_, _) => _pasteQuestion = null;
        ContentDialogResult result;
        // Refused when another dialog was asked for in the same moment and has not opened yet.
        try { result = await dialog.ShowAsync(); }
        catch (Exception) { _pasteQuestion = null; return false; }
        if (result != ContentDialogResult.Primary) return false;
        if (dontAsk.IsChecked == true) SetConfirmMultiLinePaste(false);
        return true;
    }

    private enum CloseChoice { Graceful, Force, Cancel }

    /// <summary>Exit cleanly (default), Force, or Cancel, for closing anything with a live agent.</summary>
    private async Task<CloseChoice> AskCloseAsync(string title, string message)
    {
        var dialog = Dialog(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, FontFamily = Theme.Body }.Sized(14), "Exit cleanly");
        dialog.SecondaryButtonText = "Force";
        ContentDialogResult result;
        // Refused when another dialog was shown but has not opened yet; the default answer stands, as when one is already open.
        try { result = await dialog.ShowAsync(); }
        catch (Exception) { return CloseChoice.Graceful; }
        return result switch
        {
            ContentDialogResult.Primary => CloseChoice.Graceful,
            ContentDialogResult.Secondary => CloseChoice.Force,
            _ => CloseChoice.Cancel
        };
    }

    /// <summary>The quit dialog while it is open: its session rows and summary line, for verification.</summary>
    private sealed record ExitProgressView(ContentDialog Dialog, ContentControl FocusHost, StackPanel Rows, TextBlock Summary);
    private ExitProgressView? _exitProgress;

    /// <summary>
    /// Quitting cleanly: a dialog lists every live session, each is asked to exit, and the dialog closes itself once all have
    /// exited or run out of time, leaving the result on screen for a moment. Force quit now stops the waiting, and the
    /// teardown that follows stops whatever is still running. The exit sequence starts as the dialog opens (an unsent draft is
    /// discarded at once) and cannot be recalled, so there is no Cancel, and Esc does nothing. The keyboard focus starts on
    /// the content, not on Force quit now, so an Enter or Space still held from the Quit that opened it presses nothing.
    /// Returns how many were still running.
    /// </summary>
    private async Task<int> ExitWithProgressAsync(IReadOnlyList<SessionPane> panes)
    {
        var running = panes.Where(pane => pane.IsRunning).ToArray();
        if (running.Length == 0) return 0;
        // WinUI shows one dialog at a time; with another already up, the status bar reports instead.
        if (_dialogsOpen > 0) return await ExitPanesAsync(running);

        var content = new StackPanel { Spacing = 12, MinWidth = 400, MaxWidth = 460 };
        var intro = _theme.Caption($"Each agent is asked to end its own session so its history and locks are saved. SicTerm closes once they have exited; anything still running after {ExitBudget.TotalSeconds:0} seconds is stopped.");
        intro.TextWrapping = TextWrapping.Wrap; intro.TextTrimming = TextTrimming.None;
        content.Children.Add(intro);
        var rows = new StackPanel { Spacing = 8 };
        var states = new Dictionary<SessionPane, TextBlock>();
        foreach (var pane in running)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var tile = _theme.AgentTile(pane.Descriptor.AgentId, 16); tile.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(tile);
            var label = _theme.BodyText(ExitLabel(pane), 13); label.VerticalAlignment = VerticalAlignment.Center; label.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTipService.SetToolTip(label, pane.Descriptor.WorkingDirectory);
            Grid.SetColumn(label, 1); row.Children.Add(label);
            var state = _theme.Tertiary(ExitProgress.State(null)); state.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(state, 2); row.Children.Add(state);
            states[pane] = state;
            rows.Children.Add(row);
        }
        content.Children.Add(rows);
        var bar = new ProgressBar { IsIndeterminate = true, Maximum = running.Length };
        content.Children.Add(bar);
        var summary = _theme.BodyText(ExitProgress.Summary(running.Length, 0, 0), 13);
        summary.TextWrapping = TextWrapping.Wrap; summary.TextTrimming = TextTrimming.None;
        content.Children.Add(summary);

        // ContentDialog gives the first focusable element of its content the focus before its buttons; without one here the
        // only visible button, Force quit now, would take it.
        var focusHost = new ContentControl
        {
            Content = content, IsTabStop = true, UseSystemFocusVisuals = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(focusHost, "Closing sessions cleanly");
        var dialog = Dialog("Closing sessions cleanly", focusHost, "");
        dialog.CloseButtonText = "";
        dialog.SecondaryButtonText = "Force quit now";
        dialog.DefaultButton = ContentDialogButton.None;
        var done = false;
        dialog.Closing += (_, args) => { if (!done && args.Result != ContentDialogResult.Secondary) args.Cancel = true; };
        dialog.Closed += (_, _) => _exitProgress = null;
        _exitProgress = new ExitProgressView(dialog, focusHost, rows, summary);

        Task<ContentDialogResult> showing;
        try { showing = dialog.ShowAsync().AsTask(); }
        catch (Exception) { _exitProgress = null; return await ExitPanesAsync(running); }
        int exited = 0, stubborn = 0;
        var exits = ExitPanesAsync(running, (pane, ok) =>
        {
            if (ok) exited++; else stubborn++;
            states[pane].Text = ExitProgress.State(ok);
            states[pane].Foreground = ok ? _theme.SuccessInk : _theme.WarningInk;
            summary.Text = ExitProgress.Summary(running.Length, exited, stubborn);
            if (exited + stubborn == running.Length) { bar.IsIndeterminate = false; bar.Value = bar.Maximum; }
        });
        if (await Task.WhenAny(exits, showing) == exits)
        {
            await Task.WhenAny(Task.Delay(700), showing);
            done = true;
            dialog.Hide();
        }
        // A dialog that could not be shown leaves the status bar to report, and the exits run their course.
        try { await showing; }
        catch (Exception) { _exitProgress = null; await exits; }
        // Forced: whatever has not exited by now is stopped by the teardown that follows.
        return running.Length - exited;
    }

    /// <summary>A session's name in the quit dialog: its tab's name, or for a pane of a split tab, the pane's own name in that tab.</summary>
    private string ExitLabel(SessionPane pane) => HostOf(pane) is { Panes.Count: 1 } host
        ? host.Title.Text
        : pane.Label + (HostOf(pane) is { } split ? " · in " + DisplayTitle(split.Saved) : "");
    /// <summary>The New session dialog, its folder box and its agent tiles while the dialog is up; for verification.</summary>
    private ContentDialog? _newSessionDialog;
    private TextBox? _newSessionFolder;
    private Panel? _newSessionTiles;
    /// <summary>The line over Start in the New session dialog, while it is up; for verification.</summary>
    private Sic.App.Controls.LaunchLine? _newSessionLine;
    /// <summary>The dialog's Start, as its button and Enter on a tile have it; for verification.</summary>
    private Func<Task>? _newSessionStart;
    /// <summary>The New session dialog's YOLO box, while the dialog is up and YOLO mode is on.</summary>
    private CheckBox? _newSessionYolo;
    /// <summary>One for the window, so that a server that kept one dialog waiting is not asked once more by the next.</summary>
    private FolderFinder FolderFinder => _folderFinder ??= new(folder => LooksForFolder(folder));
    private FolderFinder? _folderFinder;
    /// <summary>How a folder is looked for; the smoke puts a slow one in its place.</summary>
    internal Func<string, bool> LooksForFolder { get; set; } = Directory.Exists;

    /// <summary>
    /// Agent tiles, a working folder with Browse and recent picks, then Start. With a split target the session opens beside or
    /// below that pane. The panel stays as it is: with tabs spread over workspaces it is how the rest are found, so a New session
    /// here no longer closes it (Chris, November 9, 2026).
    /// </summary>
    /// <param name="besidePane">Without a folder, whether the focused pane's is offered even while one is chosen in a folder tree.</param>
    private async Task ShowNewSessionAsync(string? folder = null, SplitTarget? target = null, string? agent = null, bool besidePane = false)
    {
        try
        {
            await ShowNewSessionDialogAsync(folder, target, agent, besidePane);
        }
        catch (Exception exception) { ShowError(exception.Message); }
    }

    /// <summary>The distribution a tile of the New session dialog is for; null for an agent's and PowerShell's.</summary>
    private static HostTarget? HostChoice(string id) => HostTarget.TryParse(id, out var host) ? HostTarget.OrNull(host) : null;

    /// <summary>How often a new session was asked for, so that one waiting for a look at a copy gives way to the next.</summary>
    private int _newSessionAsks;

    private async Task ShowNewSessionDialogAsync(string? folder, SplitTarget? target, string? agent, bool besidePane)
    {
        // What the focused pane gives is found out first, once: a pane in a separate copy has the copy looked at, off the window's thread, and any other is no wait.
        var (ask, paneHost, deciding) = (++_newSessionAsks, _activePane?.Descriptor.Host, FolderBesideAsync());
        if (!deciding.IsCompleted)
        {
            await deciding;
            if (ask != _newSessionAsks || _dialogsOpen > 0 || _closing) return;
        }
        var given = await deciding;
        string? Beside(HostTarget? host) => host == paneHost ? given : null;
        if (besidePane) folder ??= NewSessionFolder(Beside(null));
        var content = new StackPanel { Spacing = 14, MinWidth = 460 };
        // Windows and the distributions turned on in Settings → Agents → WSL2 (MainWindow.Wsl.cs), stopped or not: which, is not asked
        // here, and nothing in this dialog starts one. With none turned on there is no choice, and no row.
        var hosts = HostChoices;
        var opened = folder ?? _selectedFolder;
        var wanted = _preferences.Agents.FirstOrDefault(item => item.Id == (agent ?? _preferences.PreferredAgent));
        var runsOn = HostPicker.Initial(hosts, opened, agent is null ? null : wanted, target?.Pane.Descriptor.Host, wanted);
        var hostButtons = new List<(HostTarget Host, RadioButton Button)>();
        Action<HostTarget>? followHost = null;
        if (hosts.Count > 0)
        {
            content.Children.Add(_theme.Eyebrow("Runs on"));
            var places = new Sic.App.Controls.TileWrapPanel { Spacing = 16 };
            var hostGroup = "new-session-host-" + Guid.NewGuid().ToString("N");
            foreach (var place in hosts)
            {
                var button = new RadioButton { GroupName = hostGroup, Content = HostPicker.NameOf(place), MinWidth = 0, IsChecked = place == runsOn };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "Runs on " + HostPicker.NameOf(place));
                button.Checked += (_, _) => followHost?.Invoke(place);
                places.Children.Add(button);
                hostButtons.Add((place, button));
            }
            content.Children.Add(places);
        }
        content.Children.Add(_theme.Eyebrow("Agent"));
        // A wrapping row: seven tiles do not fit one row in a narrow window (Controls.TileWrapPanel).
        var tiles = new Sic.App.Controls.TileWrapPanel { Spacing = 8 };
        var group = new List<ToggleButton>();
        // The tiles are one stop for Tab, the chosen one, and the arrow keys move the choice along them, round the ends; Enter
        // on a tile is Start. The dialog opens on the chosen tile, so a new session is the arrows and Enter (Chris, December 4,
        // 2026); until then it opened in the folder box, where the arrows moved the caret, and Enter on a tile only pressed it.
        Action? startByKey = null;
        // What Start will do, said over it and followed through every choice (below).
        Sic.App.Controls.LaunchLine? launch = null;
        // The look for a folder that Start waits for, void once a tile, a host or a folder is chosen, or the dialog begins to close (below).
        CancellationTokenSource? asking = null;
        void Changed() { asking?.Cancel(); asking = null; launch?.Refresh(); }
        // What the dialog says under the folder, and whether YOLO is offered, go by the tile chosen.
        Action? followChoice = null;
        var undetected = new Dictionary<string, (ToggleButton Tile, TextBlock Note)>(StringComparer.Ordinal);
        // From the chosen tile, not the one with the keyboard: a tile clicked takes the choice at once.
        void ChooseByKey(int step)
        {
            var next = group[((group.FindIndex(tile => tile.IsChecked == true) + step) % group.Count + group.Count) % group.Count];
            next.IsChecked = true;
            next.Focus(FocusState.Keyboard);
        }
        // Where a tile belongs: its agent's place in Settings → Agents (alphabetical, then the user's own), the host's shell last.
        int ChoiceOrder(string id) => id == "shell" || HostChoice(id) is not null ? int.MaxValue : _preferences.Agents.FindIndex(agent => agent.Id == id) is var index and >= 0 ? index : int.MaxValue - 1;
        // A tile added while the dialog is up (found) goes where Settings → Agents lists its agent, before the first tile listed
        // after it (PowerShell's last of all), and leaves the choice already made alone.
        void AddChoice(string id, string name, bool detected, bool found = false, bool chosen = false)
        {
            var stack = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(_theme.AgentTile(HostChoice(id) is null ? id : "shell", 28));
            var label = _theme.BodyText(name, 12); label.HorizontalAlignment = HorizontalAlignment.Center;
            // A distribution's name takes a second line; one longer still is whole in the tooltip.
            if (HostChoice(id) is not null) { label.TextWrapping = TextWrapping.Wrap; label.TextAlignment = TextAlignment.Center; label.MaxLines = 2; label.TextTrimming = TextTrimming.CharacterEllipsis; }
            stack.Children.Add(label);
            TextBlock? note = null;
            if (!detected) { var missing = _theme.Tertiary("not detected"); missing.Sized(10); missing.Foreground = _theme.WarningInk; missing.HorizontalAlignment = HorizontalAlignment.Center; stack.Children.Add(missing); note = missing; }
            var button = new ToggleButton { Content = stack, Tag = id, Width = 104, Height = 84, Padding = new Thickness(4), IsChecked = chosen };
            if (note is not null) undetected[id] = (button, note);
            // The tile had no name of its own for a screen reader or UI Automation, only its picture and text inside.
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, detected ? name : name + ", not detected");
            if (HostChoice(id) is not null) ToolTipService.SetToolTip(button, name);
            foreach (var key in new[] { "ToggleButtonBackgroundChecked", "ToggleButtonBackgroundCheckedPointerOver", "ToggleButtonBackgroundCheckedPressed" }) Theme.Override(button.Resources, key, _theme.AccentSoft);
            foreach (var key in new[] { "ToggleButtonBorderBrushChecked", "ToggleButtonBorderBrushCheckedPointerOver", "ToggleButtonBorderBrushCheckedPressed" }) Theme.Override(button.Resources, key, _theme.Accent);
            foreach (var key in new[] { "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPointerOver", "ToggleButtonForegroundCheckedPressed" }) Theme.Override(button.Resources, key, _theme.Text);
            button.IsTabStop = button.IsChecked == true;
            // The keyboard goes with the choice. A tile that is no stop for Tab cannot take the keyboard, so a click chose it
            // and left the keyboard on the tile chosen before, and Enter there started that one.
            button.Checked += (sender, _) =>
            {
                // Read before the stops change: a tile that stops being one may give the keyboard up at once. The new tile
                // takes it the way the old one had it, so the arrows keep the keyboard's own focus mark.
                var held = group.Select(tile => tile.FocusState).FirstOrDefault(state => state != FocusState.Unfocused);
                foreach (var other in group) { if (!ReferenceEquals(other, sender)) other.IsChecked = false; other.IsTabStop = ReferenceEquals(other, sender); }
                if (held != FocusState.Unfocused) ((ToggleButton)sender).Focus(held == FocusState.Keyboard ? FocusState.Keyboard : FocusState.Programmatic);
                followChoice?.Invoke();
                Changed();
            };
            button.PreviewKeyDown += (_, args) =>
            {
                switch (args.Key)
                {
                    case Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Up: ChooseByKey(-1); break;
                    case Windows.System.VirtualKey.Right or Windows.System.VirtualKey.Down: ChooseByKey(1); break;
                    // Start takes the chosen tile (below), whichever tile heard the key.
                    case Windows.System.VirtualKey.Enter: startByKey?.Invoke(); break;
                    default: return;
                }
                args.Handled = true;
            };
            button.Unchecked += (sender, _) => { if (group.All(item => item.IsChecked != true)) ((ToggleButton)sender).IsChecked = true; };
            if (found)
            {
                var at = group.FindIndex(tile => ChoiceOrder((string)tile.Tag) > ChoiceOrder(id));
                if (at < 0) at = group.Count;
                group.Insert(at, button); tiles.Children.Insert(at, button);
            }
            else { group.Add(button); tiles.Children.Add(button); }
        }
        bool Detected(AgentDefinition definition) => definition.Host is { } its ? WslAgentSummary.IsDetected(definition, _wslReports.GetValueOrDefault(its)) : _available.GetValueOrDefault(definition.Id);
        string ToolOfTile(string id) => HostChoice(id) is null ? ToolOfAgent(id) : "shell";
        // The host's own agents and its shell, the one wanted chosen, else the same tool there.
        void ShowTiles(string? wantedId, bool sameTool)
        {
            group.Clear(); tiles.Children.Clear(); undetected.Clear();
            var offered = HostPicker.Tiles(runsOn, _preferences.Agents, Detected);
            var chosen = HostPicker.Chosen(offered, wantedId, sameTool && wantedId is not null ? ToolOfTile(wantedId) : null, ToolOfTile);
            foreach (var tile in offered) AddChoice(tile.Id, tile.Name, tile.Detected, chosen: tile.Id == chosen);
        }
        ShowTiles(agent ?? _preferences.PreferredAgent, sameTool: hosts.Count > 0 || wanted?.Host is not null);
        content.Children.Add(tiles);
        // No agent on this PC: the dialog says so and leads to Get set up (MainWindow.Setup.cs). It had shown PowerShell alone under
        // "Agent", with nothing to say agents exist (a Windows Sandbox run, November 27, 2026).
        var setUp = false;
        StackPanel? noAgents = null;
        if (SetupGaps.HasFlag(Sic.Core.Shell.SetupGap.Agent))
        {
            var none = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            none.Children.Add(_theme.Caption(Sic.Core.Shell.SetupAdvisor.For(Sic.Core.Shell.SetupGap.Agent)!.Message));
            var link = new HyperlinkButton { Content = "Set up", Padding = new Thickness(0), MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
            link.Click += (_, _) => { setUp = true; _newSessionDialog?.Hide(); };
            none.Children.Add(link);
            // It speaks of this PC's Windows.
            none.Visibility = runsOn.IsLocal ? Visibility.Visible : Visibility.Collapsed;
            noAgents = none;
            content.Children.Add(none);
        }

        TextBlock? error = null;
        content.Children.Add(_theme.Eyebrow("Working folder"));
        var folderRow = new Grid { ColumnSpacing = 8 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // The folder a distribution's box begins with, as it writes it: the one the dialog was opened for when that is its own, else the
        // focused pane's when that runs there (Workspaces.NewSessionFolder), else the one opened for where it has the Windows drives, else its home.
        string FolderThere(SavedWslHost there) => (HostPicker.HostOfFolder(opened, hosts) == there.Host ? HostPicker.FolderOn(there, opened) : null)
            ?? Beside(there.Host)
            ?? HostPicker.FolderOn(there, opened) ?? there.Home;
        var directory = new TextBox
        {
            // The folder named, else the one chosen in a folder tree, else the focused pane's, the current workspace's folder, the first listed folder, the profile (NewSessionFolder); one that is no Windows path is passed over.
            Text = WslHostOf(runsOn) is { } first ? FolderThere(first) : new[] { folder, _selectedFolder }.FirstOrDefault(WindowsFolders.CanOpen) ?? NewSessionFolder(Beside(null)),
            FontFamily = Theme.Mono, MinWidth = 300
        };
        folderRow.Children.Add(directory);
        var recentFolders = RecentFolders();
        var recent = new DropDownButton { Content = Theme.Icon("", 14), MinHeight = 32 };
        ToolTipService.SetToolTip(recent, "Recent folders");
        var recentMenu = new MenuFlyout();
        foreach (var path in recentFolders)
        {
            // A distribution's folder is shown as it is there, with its name.
            var linux = HostPath.TrySplit(path, out var on, out var native) && on is not null;
            var item = new MenuFlyoutItem { Text = linux ? HostLabels.Named(native, on) : Paths.Shorten(path, 3) };
            ToolTipService.SetToolTip(item, linux ? HostLabels.Named(native, on) : path);
            item.Click += (_, _) => TakeFolder(path);
            recentMenu.Items.Add(item);
        }
        recent.Flyout = recentMenu; recent.IsEnabled = recentFolders.Length > 0;
        Grid.SetColumn(recent, 1); folderRow.Children.Add(recent);
        var browse = Theme.TextButton("Browse…");
        browse.Click += async (_, _) =>
        {
            // An exception in this async void handler would end SIC through the unhandled-exception handler; say so instead.
            // The picker opens in the folder the box names, so a subfolder of the workspace's folder is a click away.
            try { if (await PickFolderAsync(directory.Text) is { } selected) TakeFolder(selected); }
            catch (Exception exception) { ShowError("The folder picker did not open: " + exception.Message); }
        };
        Grid.SetColumn(browse, 2); folderRow.Children.Add(browse);
        content.Children.Add(folderRow);
        var hint = _theme.Caption(target is null
            ? "The agent runs in this folder with its own authentication and approval prompts intact."
            : (target.Direction == PaneSplit.Columns ? "The new session opens to the right of pane “" : "The new session opens below pane “") + target.Pane.Label
                + "”, in the same tab, taking half of its room." + (target.Host.Panes.Count + 1 == PaneLayout.MaxPanes ? " That fills the tab." : ""));
        hint.TextWrapping = TextWrapping.Wrap; hint.TextTrimming = TextTrimming.None;
        content.Children.Add(hint);
        var (hintHere, hintInk) = (hint.Text, hint.Foreground);
        // Until this dialog makes its own, below.
        _newSessionYolo = null;
        followChoice = ShowHint;
        SavedWslHost? ChosenWsl() => WslHostOf(runsOn);
        // On a distribution the line says so, and for a Windows folder where it is there.
        void ShowHint()
        {
            var offered = group.FirstOrDefault(item => item.IsChecked == true)?.Tag is string id && HostChoice(id) is null && YoloLaunch.Flags(ToolOfAgent(id)) is not null;
            if (_newSessionYolo is { } box) box.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
            var skips = offered && _newSessionYolo?.IsChecked == true;
            hint.Foreground = skips ? _theme.WarningInk : hintInk;
            if (skips) { hint.Text = "YOLO: the agent runs any command and changes any file without asking, with no sandbox. Its header says YOLO."; return; }
            if (target is not null) { hint.Text = hintHere; return; }
            hint.Text = ChosenWsl() is not { } there ? hintHere
                : ((!directory.Text.TrimStart().StartsWith('/') || WslShares.IsShare(directory.Text)) && HostPicker.FolderOn(there, directory.Text) is { } mapped ? "Opens as " + mapped + " in " : "Runs in this folder of ") + there.Distribution + ", which starts if it is stopped.";
        }
        ShowHint();
        directory.TextChanged += (_, _) => { ShowHint(); Changed(); };
        // Each host keeps the folder its box had.
        var folders = new Dictionary<HostTarget, string>();
        followHost = next =>
        {
            if (next == runsOn) return;
            var before = (string)group.First(item => item.IsChecked == true).Tag;
            folders[runsOn] = directory.Text;
            runsOn = next;
            ShowTiles(before, sameTool: true);
            directory.Text = folders.GetValueOrDefault(next) ?? (ChosenWsl() is { } there ? FolderThere(there) : new[] { folder, _selectedFolder }.FirstOrDefault(WindowsFolders.CanOpen) ?? NewSessionFolder(Beside(null)));
            if (noAgents is not null) noAgents.Visibility = next.IsLocal ? Visibility.Visible : Visibility.Collapsed;
            ShowHint();
            Changed();
            if (error is not null) error.Text = "";
        };
        // A distribution's folder brings its distribution with it; one of this PC's stays with the host chosen, which may have it mounted.
        void TakeFolder(string path)
        {
            if (HostPicker.HostOfFolder(path, hosts) is { } its && WslHostOf(its) is { } there)
            {
                // Its button does the rest (followHost).
                hostButtons.First(item => item.Host == its).Button.IsChecked = true;
                directory.Text = HostPicker.FolderOn(there, path) ?? path;
            }
            else directory.Text = path;
        }
        // No folders listed yet: one line that leads to Add folders (MainWindow.FolderWizard.cs), unless the agent line above already leads somewhere.
        var addFolders = false;
        if (Folders.Count == 0 && !setUp && !SetupGaps.HasFlag(Sic.Core.Shell.SetupGap.Agent))
        {
            var noFolders = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            noFolders.Children.Add(_theme.Caption(FolderWizardText.NewSessionLine));
            var link = new HyperlinkButton { Content = "Add folders", Padding = new Thickness(0), MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
            link.Click += (_, _) => { addFolders = true; _newSessionDialog?.Hide(); };
            noFolders.Children.Add(link);
            content.Children.Add(noFolders);
        }
        error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = _theme.DangerInk, FontFamily = Theme.Body }.Sized(14);
        content.Children.Add(error);
        // YOLO for this one session, only while it is on in Settings, and never ticked beforehand. For an agent alone: a shell has no permissions to skip.
        var yolo = _newSessionYolo = _preferences.AllowYoloMode ? new CheckBox { Content = "YOLO (skip permissions)" } : null;
        if (yolo is not null)
        {
            ToolTipService.SetToolTip(yolo, "Starts the agent with its permission prompts and sandbox off, for this session alone");
            yolo.Checked += (_, _) => { ShowHint(); Changed(); };
            yolo.Unchecked += (_, _) => { ShowHint(); Changed(); };
            content.Children.Insert(content.Children.IndexOf(hint), yolo);
            ShowHint();
        }
        (LaunchPlan, string?)? Planned()
        {
            if (group.FirstOrDefault(item => item.IsChecked == true)?.Tag is not string id) return null;
            var definition = _preferences.Agents.FirstOrDefault(item => item.Id == id);
            var there = ChosenWsl();
            var named = there is not null ? HostPicker.FolderOn(there, directory.Text) : Path.IsPathFullyQualified(directory.Text) ? directory.Text : null;
            // Of a distribution's folder no more is known than that a session runs in it now, or that it is its home.
            var state = named is null ? LaunchFolder.NoPath : there is null ? LaunchFolder.Looking
                : named == there.Home || AllPanes.Any(pane => pane.IsRunning && pane.Descriptor.Host == there.Host && pane.Descriptor.WorkingDirectory == named) ? LaunchFolder.Stands : LaunchFolder.Unseen;
            return (new LaunchPlan(HostChoice(id) is not null ? "a shell" : definition?.Name ?? AgentName(id), named ?? "", state,
                hosts.Count > 0 ? HostPicker.NameOf(runsOn) : null, definition is null || Detected(definition),
                Asks: named is not null && target is null && AsksAboutFolder(there is null ? named : HostPath.KeyOf(there.Host, named)),
                Beside: target?.Pane.Label, Below: target is { Direction: not PaneSplit.Columns },
                Limit: LiveOrStarting() >= ResumeAll.LiveLimit ? ResumeAll.LiveLimit : null), state == LaunchFolder.Looking ? named : null);
        }
        launch = new(_theme.BodyText("", 13, 600), _theme.Text, _theme.WarningInk, FolderFinder, Planned);
        content.Children.Add(launch.View);
        var dialog = Dialog(target is null ? "New session" : "Split: new session", content, "Start");
        // Room for the tiles in one row, five agents and PowerShell, where the window has it; ContentDialog's own limit is 548. In a
        // narrower window the tiles wrap onto a second line.
        dialog.Resources["ContentDialogMaxWidth"] = 840.0;
        dialog.Opened += (_, _) => { directory.SelectAll(); group.First(item => item.IsChecked == true).Focus(FocusState.Keyboard); };
        // Start, by its button and by Enter: the folder is looked for as the line looks for it, off the window's thread, and the dialog
        // stays up, and can be cancelled, until that is known. What starts is what was chosen when Start was pressed, or nothing.
        (string Id, HostTarget Host, string Folder, bool Yolo) Chosen() => ((string)group.First(item => item.IsChecked == true).Tag, runsOn, directory.Text, yolo is { IsChecked: true, Visibility: Visibility.Visible });
        var closing = false;
        (string Id, HostTarget Host, string Folder, bool Yolo)? started = null;
        async Task StartAsync((string Id, HostTarget Host, string Folder, bool Yolo) request)
        {
            if (closing || asking is not null || request != Chosen()) return;
            var look = asking = new CancellationTokenSource();
            try
            {
                error.Text = "";
                // Of a folder in a distribution only its form is judged here; whether it is there, the distribution says once it runs.
                if (ChosenWsl() is { } there)
                {
                    if (HostPicker.FolderOn(there, directory.Text) is not { } named)
                    {
                        error.Text = "A full path in " + there.Distribution + " is required, such as " + there.Home + ", or a folder on a Windows drive it can reach.";
                        launch.Refresh();
                        return;
                    }
                    request.Folder = named;
                }
                else
                {
                    var state = Path.IsPathFullyQualified(request.Folder) ? await launch.FindForStartAsync(request.Folder, look.Token) : LaunchFolder.NoPath;
                    if (look.IsCancellationRequested || request != Chosen()) return;
                    if (state != LaunchFolder.Stands)
                    {
                        error.Text = state == LaunchFolder.Looking ? "The folder does not answer." : "Choose an existing absolute folder path.";
                        launch.Refresh();
                        return;
                    }
                }
                started = request;
                dialog.Hide();
            }
            catch (OperationCanceledException) when (look.IsCancellationRequested) { }
            finally { if (ReferenceEquals(asking, look)) asking = null; }
        }
        startByKey = () => { var request = Chosen(); DispatcherQueue.TryEnqueue(async () => await StartAsync(request)); };
        dialog.PrimaryButtonClick += (_, args) => { args.Cancel = true; startByKey(); };
        // As it begins to close, by Cancel, Escape or Hide: ShowAsync ends only once it is out of sight.
        dialog.Closing += (_, _) => { closing = true; asking?.Cancel(); };
        _newSessionDialog = dialog; _newSessionFolder = directory; _newSessionTiles = tiles; _newSessionLine = launch; _newSessionStart = () => StartAsync(Chosen());
        launch.Watch();
        // An agent installed since detection last looked: the detection under way, or one started now (DetectForNewSession),
        // turns it on, and its tile joins the dialog if it is still up.
        var looking = (Task?)_detect.Current ?? (DetectForNewSession ? DetectToolsAsync() : null);
        if (looking is not null) _ = AddFoundTilesAsync(looking);
        async Task AddFoundTilesAsync(Task detection)
        {
            await detection;
            if (!ReferenceEquals(_newSessionDialog, dialog)) return;
            foreach (var definition in _preferences.Agents.Where(agent => agent.IsOn && agent.RunsOn == runsOn && group.All(item => (string)item.Tag != agent.Id)))
                AddChoice(definition.Id, definition.Name, Detected(definition), found: true);
            // One that was listed as not detected, and is there now.
            foreach (var (tileId, (tile, note)) in undetected)
                if (_preferences.Agents.FirstOrDefault(agent => agent.Id == tileId) is { } now && Detected(now))
                {
                    note.Visibility = Visibility.Collapsed;
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tile, now.Name);
                }
            launch.Refresh();
        }
        try { await dialog.ShowAsync(); }
        finally
        {
            // This dialog's own, and only its own: another may be up by the time what this one started is done.
            launch.Stop();
            asking?.Cancel();
            if (ReferenceEquals(_newSessionDialog, dialog)) { _newSessionDialog = null; _newSessionFolder = null; _newSessionTiles = null; _newSessionLine = null; _newSessionStart = null; _newSessionYolo = null; }
        }
        if (started is not { } start)
        {
            if (setUp) OpenSetup();
            // The dialog is gone first: one dialog at a time.
            else if (addFolders) await ShowFolderWizardAsync();
            return;
        }
        // A folder outside every listed one may join the list first, or the session goes to Scratch (OfferFolderAsync); a split stays in its tab.
        var offer = target is null ? await OfferFolderAsync(start.Host.IsLocal ? start.Folder : HostPath.KeyOf(start.Host, start.Folder)) : FolderOffer.ByFolder;
        if (offer == FolderOffer.Cancel) return;
        var scratch = offer == FolderOffer.Scratch;
        if (HostChoice(start.Id) is { } distribution) { await StartNewAsync("shell", start.Folder, target, elsewhere: distribution, scratch: scratch); return; }
        if (start.Id != "shell") { _preferences.PreferredAgent = start.Id; SavePreferences(); }
        await StartNewAsync(start.Id, start.Folder, target, scratch: scratch, yolo: start.Yolo);
    }

    /// <summary>
    /// The New session dialog's Recent menu: the open panes' folders, the listed folders and the listed conversations' folders,
    /// ten at most. The list's group labels sit among its rows and hold no conversation, so rows are taken by what they hold
    /// rather than cast; casting them is what made the + button fail once the list was grouped.
    /// </summary>
    private string[] RecentFolders() => AllPanes.Select(pane => pane.Descriptor.FolderKey)
        .Concat(Folders)
        .Concat(_history.Items.OfType<ListViewItem>().Select(item => item.Tag).OfType<Conversation>().Select(conversation => conversation.WorkingDirectory ?? ""))
        // This PC's and those of the distributions that are on, where a new session starts.
        .Where(folder => WindowsFolders.CanOpen(folder) || HostPicker.HostOfFolder(folder, HostChoices) is not null).Distinct(FolderKeyComparer.Instance).Take(10).ToArray();

    private async Task LinkPaneAsync(SessionPane pane)
    {
        try
        {
            await RefreshHistoryAsync(asked: !WindowsFolders.MayLook(pane.Descriptor.HistoryDirectory));
            var search = new TextBox { PlaceholderText = "Filter by title or transcript text" };
            var choices = new ComboBox { PlaceholderText = "Choose the exact saved conversation", HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 420 };
            var directory = new TextBox { Header = "Working folder for future resume", Text = pane.Descriptor.WorkingDirectory, FontFamily = Theme.Mono };
            var error = new TextBlock { Foreground = _theme.DangerInk, TextWrapping = TextWrapping.Wrap }.Sized(14);
            // The choices are the newest matches, found off the UI thread once the typing pauses, as the Sessions list finds its
            // own; a keystroke during the search starts over. Fifty at most: a longer list is a filter to refine, not a menu to scroll.
            const int mostChoices = 50;
            CancellationTokenSource? filtering = null;
            async Task PopulateAsync(bool debounce)
            {
                filtering?.Cancel(); filtering?.Dispose();
                filtering = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                var cancellation = filtering.Token;
                var query = search.Text; var agent = pane.Descriptor.AgentId;
                var names = new Dictionary<string, string>(_preferences.ConversationNames, StringComparer.Ordinal);
                try
                {
                    if (debounce) await Task.Delay(150, cancellation);
                    var found = await Task.Run(() => _catalog.Search(query, agent, mostChoices, aliases: names), cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    choices.Items.Clear();
                    foreach (var conversation in found) choices.Items.Add(new ComboBoxItem { Content = conversation.Title + "\n" + conversation.SessionId, Tag = conversation });
                    if (found.Count == mostChoices) choices.Items.Add(new ComboBoxItem { Content = "Newest " + mostChoices + " shown · refine the filter", IsEnabled = false });
                    choices.SelectedIndex = -1;
                }
                catch (OperationCanceledException) { }
                catch (Exception exception) { error.Text = exception.Message; }
            }
            _ = PopulateAsync(debounce: false);
            search.TextChanged += (_, _) => _ = PopulateAsync(debounce: true);
            choices.SelectionChanged += (_, _) =>
            {
                if (choices.SelectedItem is ComboBoxItem { Tag: Conversation conversation } && !string.IsNullOrEmpty(conversation.WorkingDirectory))
                    directory.Text = pane.Descriptor.Host is null ? conversation.WorkingDirectory : FolderOn(pane.Descriptor.Host, conversation.WorkingDirectory) is { Length: > 0 } there ? there : directory.Text;
            };
            var content = new StackPanel { Spacing = 12 };
            var intro = _theme.Caption("Choose the session ID belonging to this pane. Linking changes only SicTerm's saved tab metadata; it does not restart or take over an agent. A new Codex pane links itself once Codex saves its first message; this is for a pane that was opened before that or whose session was started elsewhere.");
            intro.TextWrapping = TextWrapping.Wrap; intro.TextTrimming = TextTrimming.None; intro.MaxWidth = 440;
            content.Children.Add(intro);
            content.Children.Add(search); content.Children.Add(choices); content.Children.Add(directory); content.Children.Add(error);
            var dialog = Dialog("Link saved conversation", content, "Link this session");
            // As the pane's distribution writes the folder; one that is off has no drives to map it by, and takes a path of its own alone.
            string? FolderThere(HostTarget its) => WslHostOf(its) is { } there ? HostPicker.FolderOn(there, directory.Text) : WslShares.IsShare(directory.Text) ? null : HostPath.NormalizePosix(directory.Text.Trim());
            dialog.PrimaryButtonClick += (_, args) =>
            {
                // A distribution's pane is linked to a conversation of its own distribution, whose folder that one knows; neither is looked for here.
                if (pane.Descriptor.Host is { } its)
                {
                    if (choices.SelectedItem is ComboBoxItem { Tag: Conversation there } && FolderOn(its, there.HistoryDirectory).Length == 0)
                    { args.Cancel = true; error.Text = "That conversation's history is not in " + its.Name + ", so SicTerm cannot link it."; }
                    else if (choices.SelectedItem is not ComboBoxItem || FolderThere(its) is null)
                    { args.Cancel = true; error.Text = "Select a conversation and a full working folder path in " + its.Name + "."; }
                    return;
                }
                if (choices.SelectedItem is ComboBoxItem { Tag: Conversation chosen } && !WindowsFolders.IsHome(chosen.HistoryDirectory))
                { args.Cancel = true; error.Text = "That conversation's history is not in a folder on this PC, so SicTerm cannot link it."; }
                else if (choices.SelectedItem is not ComboBoxItem || !Path.IsPathFullyQualified(directory.Text) || !Directory.Exists(directory.Text))
                { args.Cancel = true; error.Text = "Select a conversation and an existing absolute working folder."; }
            };
            var linked = await dialog.ShowAsync() == ContentDialogResult.Primary;
            filtering?.Cancel();
            if (!linked) return;
            var selected = (Conversation)((ComboBoxItem)choices.SelectedItem).Tag;
            var elsewhere = pane.Descriptor.Host;
            if (elsewhere is null) RequireHome(pane.Descriptor.AgentId, selected.HistoryDirectory);
            var (folder, home) = elsewhere is null ? (directory.Text, selected.HistoryDirectory) : (FolderThere(elsewhere)!, FolderOn(elsewhere, selected.HistoryDirectory));
            await RefuseLinkAsync(pane, pane.Descriptor with { SessionId = selected.SessionId, HistoryDirectory = home });
            var host = HostOf(pane) ?? throw new InvalidOperationException("The pane is no longer open.");
            pane.Proof.Proved(selected.SessionId, DateTimeOffset.UtcNow);
            // YOLO was the user's word for the session the pane was started with: another one linked to a pane at rest is resumed as any other.
            pane.UpdateIdentity(pane.Descriptor with { SessionId = selected.SessionId, Title = selected.Title, WorkingDirectory = folder, HistoryDirectory = home, Unsaved = false, Yolo = pane.Descriptor.Yolo && (pane.IsRunning || selected.SessionId == pane.Descriptor.SessionId) });
            if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { } team)
            {
                if (team.Conversation.SessionId is { } previous && previous != selected.SessionId) team.Conversation = new();
                team.Conversation.Bind(selected.SessionId);
                // The user's own pick names the pane's session: no guess.
                team.LinkGuessed = false;
                QueueTeamNote(pane.Descriptor.Id);
            }
            NameConversation(pane);
            SettleTasks(pane.Descriptor.Id);
            // A name given to the pane, or to a tab of that one pane, now belongs to the conversation; a local name the
            // conversation already has shows on the pane, and on the tab when the tab has no name of its own.
            AdoptIdentity(host, pane, selected.Key);
            host.Saved = host.Saved with { Panes = host.Panes.Select(item => item.Descriptor).ToList() };
            if (host.Panes.Count == 1) host.Saved = host.Saved with { Title = _catalog.GetHeader(selected.Key)?.Title ?? selected.Title };
            host.Item.Tag = host.Saved;
            if (pane.Terminal is null) ShowSavedPreview(pane, selected.Key);
            RefreshTabStatus(host);
            PaintTab(host);
            SaveLayout(); UpdateStatus("Exact saved session linked"); RefreshConversationRows();
        }
        catch (Exception exception) { ShowError(exception.Message); }
    }
}
