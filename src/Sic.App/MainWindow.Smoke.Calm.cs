using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;

namespace Sic.App;

/// <summary>The smoke test's checks of the high contrast themes as painted, the line under a light header, a folder's look, and Home's recent work.</summary>
internal sealed partial class MainWindow
{
    /// <summary>How often a session's marks have pulsed: its tab's, then its rows' in the sidebar.</summary>
    private (int Tab, int Rows) PulsesOf(SessionPane pane)
    {
        var marks = MarksOf(HostOf(pane)!, pane);
        return (marks[0].Pulses, marks.Skip(1).Sum(mark => mark.Pulses));
    }

    /// <summary>Whether an agent's icon, and everything round it up to its row, stands as it is drawn: not moved, scaled or faded.</summary>
    private static bool IconsStandStill(Grid row)
    {
        static IEnumerable<FrameworkElement> Under(DependencyObject from)
        {
            for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(from); index++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(from, index);
                if (child is FrameworkElement element and not StatusMarkView) yield return element;
                if (child is not StatusMarkView) foreach (var inner in Under(child)) yield return inner;
            }
        }
        return Under(row).Prepend(row).All(element => element.Opacity == 1 && element.RenderTransform is null or Microsoft.UI.Xaml.Media.MatrixTransform { Matrix.IsIdentity: true });
    }

    /// <summary>
    /// The agents' icons on screen that are not at their full strength, or have no icon to show for it: one in something with an opacity of
    /// its own, or in something that is fading in now.
    /// </summary>
    private List<string> FadedIcons()
    {
        var wrong = new List<string>();
        foreach (var tile in Descendants(_root).Where(Theme.IsAgentTile).Cast<Border>())
        {
            if (EffectiveOpacity(tile) is var opacity && opacity != 1) wrong.Add($"an icon at {opacity}");
            for (DependencyObject? at = tile; at is not null; at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at))
                if (_stripFading.Contains(at)) wrong.Add("an icon in a fading " + at.GetType().Name);
        }
        return wrong;
    }

    /// <summary>What is wrong with the icons of the panes under a tab's dim: each is left out of it whole, with the shade behind it.</summary>
    private List<string> DimmedIcons(TabHost host)
    {
        var (wrong, left) = (FadedIcons(), host.Content.IconsLeftOut);
        var wells = host.Panes.Where(pane => pane.Descriptor.Id != host.Content.Zoomed).SelectMany(pane => pane.IconWells).ToList();
        foreach (var well in wells)
            if (well.ShownIn(host.Content) is { } at && (!left.Contains(at) || well.Shade.Visibility != Visibility.Visible || !ReferenceEquals(well.Children[0], well.Shade))) wrong.Add($"the icon at {at} is under the dim");
        if (wells.All(well => well.ShownIn(host.Content) is null)) wrong.Add("no icon under the dim");
        foreach (var well in host.Panes.Where(pane => pane.Descriptor.Id == host.Content.Zoomed).SelectMany(pane => pane.IconWells))
            if (well.Shade.Visibility == Visibility.Visible) wrong.Add("the zoomed pane's icon has a shade");
        return [.. wrong, .. CoveredIcons(host)];
    }

    /// <summary>What is painted over the icons in a tab's panes, but for the zoomed pane's card, which hides what it lies on.</summary>
    private List<string> CoveredIcons(TabHost host)
    {
        var card = host.Content.ZoomCard;
        return host.Panes.SelectMany(pane => pane.IconWells.Where(well => well.ShownIn(host.Content) is { } at
                && (pane.Descriptor.Id == host.Content.Zoomed || at.Right <= card.X || at.X >= card.Right || at.Bottom <= card.Y || at.Y >= card.Bottom)))
            .SelectMany(well => OverlaysOn((FrameworkElement)((well.Icon as Border)?.Child ?? well.Icon))).Select(over => "over an icon: " + over).ToList();
    }

    /// <summary>What is wrong with the selected tab in a strip too narrow for the tabs: its icon and its close button are wholly in the strip's view.</summary>
    private string? WrongSqueezedTab()
    {
        if (SelectedHost is not { } host || FindNamed<ListView>(_tabs, "TabListView") is not { } list || FindNamed<ScrollContentPresenter>(list, "ScrollContentPresenter") is not { } view
            || FindNamed<Button>(host.Item, "CloseButton") is not { } close || Descendants(host.Item).FirstOrDefault(Theme.IsAgentTile) is not Border icon) return "a part of the strip is missing";
        double Left(FrameworkElement part) => part.TransformToVisual(view).TransformPoint(default).X;
        var least = TabBeside(host) - TabSpare(host) - TabMarks(host);
        return _tabRoom < least || Left(icon) >= -0.5 && Left(close) + close.ActualWidth <= view.ActualWidth + 0.5 ? null
            : $"in a strip of {_tabRoom:0.#}, {least:0.#} needed, the icon is at {Left(icon):0.#} and the close button ends at {Left(close) + close.ActualWidth:0.#} of {view.ActualWidth:0.#}";
    }

    /// <summary>
    /// What is wrong with a Start whose folder is found only once something else was chosen, or the dialog was cancelled: neither starts
    /// anything, and Start pressed again goes by what is chosen then.
    /// </summary>
    private async Task<string?> WrongStartsAsync(string folder)
    {
        var (tabs, looks) = (_open.Count, LooksForFolder);
        ManualResetEventSlim answers = new(true);
        // The folder is there; it only takes its time.
        LooksForFolder = _ => { answers.Wait(TimeSpan.FromSeconds(20)); return true; };
        try
        {
            foreach (var cancels in new[] { false, true })
            {
                answers.Set();
                var shown = ShowNewSessionAsync(folder);
                if (!await EventuallyAsync(() => _newSessionTiles is not null && _dialogsOpen == 1)) return "no dialog";
                var tiles = _newSessionTiles!.Children.OfType<ToggleButton>().ToList();
                ToggleButton Tile(string id) => tiles.First(tile => (string)tile.Tag == id);
                Tile(cancels ? "shell" : "grok").IsChecked = true;
                var line = _newSessionLine!;
                await EventuallyAsync(() => line.View.Text.StartsWith("Start ", StringComparison.Ordinal));
                answers.Reset();
                var start = _newSessionStart!();
                await Task.Delay(100);
                if (start.IsCompleted) return "Start did not wait for the folder";
                if (cancels) _newSessionDialog!.Hide(); else Tile("shell").IsChecked = true;
                answers.Set();
                await start;
                if (!cancels)
                {
                    await Task.Delay(400);
                    if (_dialogsOpen != 1 || _newSessionDialog is null || _open.Count != tabs) return $"another tile chosen while the folder was looked for started it: dialogs={_dialogsOpen}, tabs {tabs} to {_open.Count}";
                    // Nor is the new choice held up by the look that was given up.
                    answers.Reset();
                    var again = _newSessionStart!();
                    if (again.IsCompleted) return "Start does nothing after another tile was chosen";
                    _newSessionDialog.Hide();
                    answers.Set();
                    await again;
                }
                await shown;
                if (!await EventuallyAsync(() => _dialogsOpen == 0)) return "the dialog stayed";
                await Task.Delay(200);
                if (_open.Count != tabs) return $"a cancelled Start went on: tabs {tabs} to {_open.Count}";
            }
            return null;
        }
        finally { answers.Set(); LooksForFolder = looks; }
    }

    /// <summary>What is wrong with a tab whose agent finished and then ended while another was looked at: it is marked, and the window is not all caught up.</summary>
    private async Task<string?> WrongUnseenEndAsync(string data)
    {
        var saved = new SavedPane(Guid.NewGuid().ToString("N"), "claude", "Ends unseen", data, "");
        var shown = _tabs.SelectedItem;
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), saved.Title, [saved]));
        var ends = host.Panes[0];
        try
        {
            await ends.StartAsync(CreateShellRequest(SmokeShellArguments, data), SmokeStart);
            await WaitForAsync(async () => (await ends.Terminal!.ReadScreenAsync()).Contains("READY"));
            _tabs.SelectedItem = shown;
            await ends.Terminal!.WriteAsync("STATUS:state=done\rEXIT\r");
            if (!await EventuallyAsync(() => !ends.IsRunning && host.Presence == PaneState.Done)) return $"it is {host.Presence}, running={ends.IsRunning}";
            UpdateStatus();
            return AllPanes.Any(item => item.IsRunning) && !_statusText.Text.Contains(StatusMarks.AllCaughtUp, StringComparison.Ordinal) && _statusText.Text.Contains(" done", StringComparison.Ordinal)
                ? null : $"beside its mark the status bar says '{_statusText.Text}'";
        }
        finally { await CloseTabAsync(host.Item, decided: true); _tabs.SelectedItem = shown; }
    }

    /// <summary>What is wrong when a New session dialog opens while what the last one started is still starting: the end of the first leaves the second as it is.</summary>
    private async Task<string?> WrongSecondDialogAsync(string folder)
    {
        var tabs = _open.Keys.ToHashSet();
        var first = ShowNewSessionAsync(folder);
        if (!await EventuallyAsync(() => _newSessionTiles is not null && _dialogsOpen == 1)) return "no first dialog";
        var line = _newSessionLine!;
        _newSessionTiles!.Children.OfType<ToggleButton>().First(tile => (string)tile.Tag == "shell").IsChecked = true;
        await _newSessionStart!();
        if (!await EventuallyAsync(() => _dialogsOpen == 0)) return "Start left the first dialog open";
        var early = !first.IsCompleted;
        var second = ShowNewSessionAsync(folder);
        var other = _newSessionLine;
        await first;
        var up = await EventuallyAsync(() => _dialogsOpen == 1);
        var right = !line.Watching && other is not null && !ReferenceEquals(other, line) && ReferenceEquals(_newSessionLine, other) && other.Watching;
        var said = $"early={early} up={up} first watching={line.Watching}, second watching={other?.Watching}, still its own={ReferenceEquals(_newSessionLine, other)}";
        _newSessionDialog?.Hide();
        await second;
        var stopped = other is { Watching: false } && _newSessionLine is null;
        var started = await EventuallyAsync(() => _open.Values.Any(host => !tabs.Contains(host.Item) && host.Panes[0] is { IsRunning: true, Descriptor.AgentId: "shell" }));
        foreach (var host in _open.Values.Where(host => !tabs.Contains(host.Item)).ToList()) await CloseTabAsync(host.Item, decided: true);
        return right && stopped && started ? null : said + $", stopped={stopped}, started={started}";
    }

    private async Task CheckCalmLooksAsync(string data)
    {
        var wrong = new List<string>();
        void Check(string what, bool right) { if (!right) wrong.Add(what); }
        var pane = AllPanes.First(item => item.IsRunning && ReferenceEquals(HostOf(item), SelectedHost));
        var paint = SelectedHost!.Paint;
        var chosen = _preferences.Theme;
        static Windows.UI.Color ColorOf(Microsoft.UI.Xaml.Media.Brush brush) => ((Microsoft.UI.Xaml.Media.SolidColorBrush)brush).Color;

        // The line under a light header is seen, and takes no more room than the one under a dark header.
        var heights = new HashSet<double>();
        foreach (var id in new[] { "sic-dark", "sic-light", "paper", "high-contrast-light", "high-contrast-dark" })
        {
            ApplyTheme(id);
            await Task.Delay(60);
            heights.Add(pane.Header.ActualHeight);
            var edge = pane.Header.BorderThickness;
            Check($"{id}: the header's line is {edge.Top + edge.Bottom} high", edge.Top + edge.Bottom == 1);
            var line = Theme.Contrast(ColorOf(pane.Header.BorderBrush), ColorOf(pane.Header.Background));
            if (_theme.Definition.Light && Theme.Luminance(paint.Selected.Color) >= PanelColors.LightHeader) Check($"{id}: the line under the header is {line:0.00}:1 against it", line is >= 1.4 and <= 3.2);
            if (!_theme.Definition.HighContrast) continue;
            // What the window is painted with, not only what the rules say.
            foreach (var (what, ink, under) in new[]
            {
                ("a tab's title", paint.SelectedInk, paint.Selected.Color), ("a header", paint.HeaderInk, paint.Selected.Color), ("a header's quiet words", paint.HeaderInkMuted, paint.Selected.Color),
                ("the strip", _theme.StripTextSecondary, _theme.StripSurface), ("the status bar", _theme.BarInk, _theme.StripSurface), ("the panel", _theme.TextTertiary, _theme.Panel.Color),
                ("a button", _theme.AccentText, _theme.Accent.Color), ("a pressed button", _theme.AccentText, _theme.AccentPressed.Color)
            })
                Check($"{id}: {what} is {Theme.Contrast(ink.Color, under):0.00}:1", Theme.Contrast(ink.Color, under) >= 7);
            foreach (var (what, mark, under) in new[]
            {
                ("the strip's ring", _theme.StripRing, _theme.StripSurface), ("the strip's red", _theme.DangerDot, _theme.StripSurface), ("the panel's ring", _theme.PanelAccent, _theme.Panel.Color),
                ("the panel's circle", _theme.PanelHollow, _theme.Panel.Color), ("a header's ring", paint.HeaderRing, paint.Selected.Color), ("the rail's accent", _theme.RailAccent, _theme.StripSurface)
            })
                Check($"{id}: {what} is {Theme.Contrast(mark.Color, under):0.00}:1", Theme.Contrast(mark.Color, under) >= 4.5);
            Check(id + ": the strip is tinted", StripTint is null);
            // Text and marks other themes fade are not faded, and a folder's own color is read on every fill its row can have.
            var chip = RosterChip("claude", "Lead closed", _theme.Neutral, _theme.Stroke, 0.6, "Lead closed", null);
            Check(id + ": a closed lead's chip is faded", chip is Border { Child: StackPanel parts } && parts.Children.All(part => part.Opacity == 1));
            Check(id + ": the workspace chip's chevron is faded", _workspaceChipChevron.Opacity == 1);
            if (HostOf(pane)?.TeamMark is { } mark2) Check(id + ": a tab's team mark is faded", mark2.Opacity == 1);
            var red = Path.Combine(data, "calm-red");
            _preferences.FolderColor[PinnedFolders.Normalize(red)] = "red";
            var worst = RowColor(red) is { } name ? _theme.PanelSurfaces.Min(fill => Theme.Contrast(name, Theme.Parse(fill))) : 0;
            _preferences.FolderColor.Remove(PinnedFolders.Normalize(red));
            Check($"{id}: a red folder's name is {worst:0.00}:1 on a row", worst >= 7);
        }
        ApplyTheme(chosen);
        await Task.Delay(60);
        Check("the header's height follows the theme: " + string.Join(", ", heights), heights.Count == 1);

        // A folder added from a tree is listed at once, with a notice that offers its color and emoji; neither is given unless chosen.
        var folder = Path.Combine(data, "calm-folder");
        Directory.CreateDirectory(folder);
        AddFolderAtOnce(folder);
        Check("the folder was not listed at once", IsFolder(folder) && _dialogsOpen == 0);
        Check("its notice offers no color and emoji", _notice.IsOpen && _notice.ActionButton is Button { Content: "Color and emoji…" } && LastNotice is { Brief: true });
        string? Color() => _preferences.FolderColor.GetValueOrDefault(PinnedFolders.Normalize(folder));
        string? Emoji() => _preferences.FolderEmoji.GetValueOrDefault(PinnedFolders.Normalize(folder));
        Check("a look nobody chose", Color() is null && Emoji() is null);
        _notice.IsOpen = false;
        var asking = AskFolderLookAsync(folder);
        Check("no dialog for the look", await EventuallyAsync(() => _folderOffer is not null && _dialogsOpen == 1));
        if (_folderOffer is { } offer)
        {
            // The emoji panel's chord goes to the box behind the button, and nowhere once the box has lost the keyboard.
            var click = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(offer.Look.Emoji);
            await EventuallyAsync(() => offer.Look.Emoji.IsLoaded);
            click.Invoke();
            Check("the emoji panel was not asked for", await EventuallyAsync(() => offer.Look.PanelsAsked == 1));
            click.Invoke();
            await EventuallyAsync(() => offer.Look.EmojiBox.FocusState != FocusState.Unfocused);
            offer.Look.Color.Focus(FocusState.Programmatic);
            await Task.Delay(250);
            Check($"the emoji panel was asked for {offer.Look.PanelsAsked} times, once after its box had lost the keyboard", offer.Look.PanelsAsked == 1);
            var unnamed = AutomationProperties.GetName(offer.Look.Color).EndsWith(", none", StringComparison.Ordinal) && AutomationProperties.GetName(offer.Look.Emoji).EndsWith(", none", StringComparison.Ordinal);
            offer.Look.Choose("green", "\u2693");
            Check("the look's buttons do not say what they hold", unnamed && offer.Look.ChosenColor == "green" && offer.Look.ChosenEmoji == "\u2693"
                && !AutomationProperties.GetName(offer.Look.Color).EndsWith(", none", StringComparison.Ordinal) && AutomationProperties.GetName(offer.Look.Emoji).EndsWith("\u2693", StringComparison.Ordinal));
            offer.Dialog.Hide();
            await asking;
            Check("a look given though the dialog was cancelled", Color() is null && Emoji() is null);
            offer.Look.GiveTo(folder);
            Check($"the look was not given: {Color()} {Emoji()}", Color() == "green" && Emoji() == "\u2693");
        }
        SetFolderColor(folder, null); SetFolderEmoji(folder, null);

        // Home, in that folder's workspace, which has no tab: the last sessions that are not open, each named as it is saved.
        var (before, host) = (_workspace!, SelectedHost);
        var running = AllPanes.Count(item => item.IsRunning);
        var tabs = _open.Count;
        SwitchWorkspace(_workspaces.First(workspace => workspace.Home is { } home && PinnedFolders.Same(home, folder)));
        var open = AllPanes.Select(item => item.ConversationKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        // The newest three are one of a distribution that is off, one whose folder is gone and one whose folder goes while it is listed.
        var (gone, goes) = (Path.Combine(data, "recent-gone"), Path.Combine(data, "recent-goes"));
        Directory.CreateDirectory(goes);
        Conversation Recent(string id, string history, string at, int ago) => new("claude", id, "Smoke " + id, at, DateTimeOffset.UtcNow.AddMinutes(5 - ago), DateTimeOffset.UtcNow.AddMinutes(5 - ago), Path.Combine(data, id + ".jsonl"), history, "");
        var elsewhere = HostTarget.Wsl("SmokeNotThere");
        var (offHistory, history) = (HostPath.KeyOf(elsewhere, "/home/smoke/.claude"), Path.Combine(data, "recent-history"));
        foreach (var item in new[] { Recent("smoke-off", offHistory, HostPath.KeyOf(elsewhere, "/home/smoke"), 0), Recent("smoke-gone", history, gone, 1), Recent("smoke-goes", history, goes, 2) }) _catalog.Upsert(item);
        _ = RefreshRecentWorkAsync();
        var due = RecentWork.Choose(_catalog.Newest(HiddenAgents(), _preferences.ConversationNames), open, HiddenAgents(),
            item => RecentWork.HostIsOn(item, []) && (KnownFolder(item.WorkingDirectory, item.Key) is not { } at || Directory.Exists(at)));
        Check("the session whose folder is there is not first", due.Count > 0 && due[0].SessionId == "smoke-goes" && due.All(item => item.SessionId is not ("smoke-off" or "smoke-gone")));
        Check("the smoke's history holds no session that is not open", due.Count > 0);
        Check("Home's recent work is not the last sessions: " + string.Join(", ", RecentWorkShown.Select(row => row.Key)) + ", not " + string.Join(", ", due.Select(item => item.Key)),
            await EventuallyAsync(() => RecentWorkShown.Select(row => row.Key).SequenceEqual(due.Select(item => item.Key))));
        Check("a session shows without its title", RecentWorkShown.Zip(due).All(pair => pair.First.Shown.Contains(pair.Second.Title, StringComparison.Ordinal)));
        Check("Home started or opened something", AllPanes.Count(item => item.IsRunning) == running && _open.Count == tabs);
        var cardWidth = _recentCard?.ActualWidth;
        SetHideRecentTitles(true);
        // At once, before the history is read again.
        Check("a hidden title is still told", RecentWorkShown.Count == due.Count && RecentWorkShown.Zip(due).All(pair =>
            !pair.First.Shown.Contains(pair.Second.Title, StringComparison.Ordinal) && !pair.First.Spoken.Contains(pair.Second.Title, StringComparison.Ordinal))
            && _recentRows!.Children.OfType<Button>().Zip(due).All(pair => ToolTipService.GetToolTip(pair.First) is string tip && !tip.Contains(pair.Second.Title, StringComparison.Ordinal)) && SavedPreferences(() => new AppPreferences()).HideRecentTitles);
        Check($"the card is {_recentCard?.ActualWidth} wide without titles, {cardWidth} with them", cardWidth > 0 && _recentCard?.ActualWidth == cardWidth);
        SetHideRecentTitles(false);
        SetShowRecentWork(false);
        Check("recent work stayed when it was closed", await EventuallyAsync(() => RecentWorkShown.Count == 0) && !SavedPreferences(() => new AppPreferences()).ShowRecentWork && !LayoutSwitchesShown[nameof(AppPreferences.ShowRecentWork)]);
        SetShowRecentWork(true);
        Check("recent work did not come back", await EventuallyAsync(() => RecentWorkShown.Count == due.Count));
        // Its folder goes while it is listed: the click opens nothing and says so, and the card is without it.
        Directory.Delete(goes);
        if (_recentRows?.Children.OfType<Button>().FirstOrDefault() is { } listed)
        {
            _notice.IsOpen = false;
            new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(listed).Invoke();
            Check("a click on a session whose folder went did not say so", await EventuallyAsync(() => _notice.IsOpen && LastNotice is { Title: "Session not opened" } notice && notice.Message.Contains(goes, StringComparison.Ordinal))
                && _open.Count == tabs && RecentWorkShown.All(row => !row.Key.Contains("smoke-goes", StringComparison.Ordinal)));
            _notice.IsOpen = false;
        }
        due = [.. due.Where(item => item.SessionId != "smoke-goes")];
        foreach (var at in new[] { offHistory, history }) _catalog.ApplyScan("claude", at, HistoryScan.Complete([]));
        if (due.Count > 0 && _recentRows?.Children.OfType<Button>().FirstOrDefault() is { } first)
        {
            new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(first).Invoke();
            var opened = await EventuallyAsync(() => AllPanes.Any(item => item.ConversationKey == due[0].Key));
            Check("a click did not open the session at rest", opened && AllPanes.First(item => item.ConversationKey == due[0].Key) is { IsRunning: false } && _open.Count == tabs + 1);
            if (AllPanes.FirstOrDefault(item => item.ConversationKey == due[0].Key) is { } made) await CloseTabAsync(HostOf(made)!.Item, decided: true);
        }
        // The strip fades in around the icons, from a workspace without a tab too: each stays at its full strength from the first frame.
        SwitchWorkspace(_workspaces.First(workspace => workspace.Home is { } home && PinnedFolders.Same(home, folder)));
        await EventuallyAsync(() => _tabs.TabItems.Count == 0 && _welcome.Visibility == Visibility.Visible);
        await Task.Delay(100);
        (FadesInSmoke, StripFade) = (true, TimeSpan.FromMilliseconds(600));
        SwitchWorkspace(before);
        Check($"of the strip {_stripFading.Count} parts fade in, with {Descendants(_tabs).Count(Theme.IsAgentTile)} icons in it and {_tabs.TabItems.Count} tabs", _stripFading.Count > 0 && Descendants(_tabs).Any(Theme.IsAgentTile));
        for (var look = 0; look < 4; look++)
        {
            if (FadedIcons() is { Count: > 0 } faded) { Check("in a workspace switch, " + string.Join(", ", faded.Distinct()), false); break; }
            await Task.Delay(60);
        }
        Check("the strip goes on fading", await EventuallyAsync(() => _stripFading.Count == 0));
        (FadesInSmoke, StripFade) = (false, TimeSpan.FromMilliseconds(85));
        static bool OnlyMoves(ListView? list) => list?.ItemContainerTransitions is { } moves && moves.All(move => move is Microsoft.UI.Xaml.Media.Animation.ReorderThemeTransition);
        Check("a row with an icon fades as it is added", OnlyMoves(_history) && OnlyMoves(FindNamed<ListView>(_tabs, "TabListView")));
        // Search's mark is an outline alone round what holds an agent's icon, the WSL2 section among them.
        var sectionWas = (_wslSeen, _wslSection!.Visibility);
        _wslSeen = new WslInventory(true, [new WslDistribution("Smoke", 2, false)]);
        ShowWslRows();
        static IEnumerable<UIElement> Within(UIElement element) => (element switch
        {
            Panel panel => panel.Children, Border { Child: { } child } => [child], ContentControl { Content: UIElement content } => [content], NumberBox { Header: UIElement header } => [header], _ => (IEnumerable<UIElement>)[]
        }).SelectMany(Within).Prepend(element);
        Check("the WSL2 section is not among Settings' search targets", _settingsEntries.Any(entry => ReferenceEquals(entry.Target, _wslSection) && Within(entry.Target).Any(Theme.IsAgentTile)));
        foreach (var entry in _settingsEntries.Where(entry => Within(entry.Target).Any(Theme.IsAgentTile) && !_outlinedMarks.Contains(entry.Target)))
            Check($"search's mark covers the icon in {entry.Entry.Header}", false);
        (_wslSeen, var sectionShown) = sectionWas;
        ShowWslRows();
        _wslSection.Visibility = sectionShown;
        // The words of a button with an icon are its name to a screen reader.
        foreach (var name in new[] { "Themes", "Reload", "Export" })
            Check($"the {name} button in Settings has no name", _settingsEntries.Any(entry => entry.Target is Button button && button.Content is StackPanel panel && panel.Children.OfType<TextBlock>().Any(words => words.Text == name) && AutomationProperties.GetName(button) == name));
        RemoveFolder(folder);
        if (host is not null) _tabs.SelectedItem = host.Item;
        await EventuallyAsync(() => ReferenceEquals(SelectedHost, host));
        Check("the tabs were not left as they were", _open.Count == tabs && ReferenceEquals(_workspace, before) && _welcome.Visibility == Visibility.Collapsed);
        if (wrong.Count > 0) throw new InvalidOperationException("High contrast, the line under a header, a folder's look or Home's recent work was not as expected: " + string.Join("; ", wrong) + ".");
    }

    /// <summary>
    /// What is wrong with how folders are looked for: one in a distribution only when Start is pressed, and one that does not answer without
    /// holding up typing, Start or the window, and asked for once.
    /// </summary>
    private async Task<string?> WrongFolderLooksAsync(LaunchLine line, TextBox box, string there)
    {
        var (asked, onWindow, looks) = (new System.Collections.Concurrent.ConcurrentQueue<string>(), false, LooksForFolder);
        using var answers = new ManualResetEventSlim();
        LooksForFolder = path =>
        {
            asked.Enqueue(path);
            onWindow |= DispatcherQueue.HasThreadAccess;
            if (path.StartsWith(@"\\gone", StringComparison.Ordinal)) answers.Wait(TimeSpan.FromSeconds(20));
            return false;
        };
        try
        {
            box.Text = @"\\wsl.localhost\SmokeNotThere\home";
            if (!await EventuallyAsync(() => line.View.Text.EndsWith(" in home, if that folder exists", StringComparison.Ordinal))) return $"a distribution's folder: '{line.View.Text}'";
            // Two of the line's own ticks later it has still not been looked for.
            await Task.Delay(4300);
            if (asked.Any(path => path.Contains("wsl", StringComparison.OrdinalIgnoreCase))) return "a distribution's folder was looked for before Start";
            var typing = System.Diagnostics.Stopwatch.StartNew();
            foreach (var typed in new[] { "o", "on", "one" }) { box.Text = @"\\gone\share\" + typed; await Task.Yield(); }
            if (typing.ElapsedMilliseconds > 1500) return $"three keys took {typing.ElapsedMilliseconds} ms";
            if (!await EventuallyAsync(() => line.View.Text == "Looking for the folder…")) return $"a server that does not answer: '{line.View.Text}'";
            typing.Restart();
            var start = _newSessionStart!();
            if (typing.ElapsedMilliseconds > 1500 || start.IsCompleted || _dialogsOpen != 1) return $"Start came back after {typing.ElapsedMilliseconds} ms, done={start.IsCompleted}";
            await Task.Delay(300);
            var gone = asked.Where(path => path.StartsWith(@"\\gone", StringComparison.Ordinal)).ToList();
            if (gone is not [@"\\gone\share\one"]) return "asked for " + string.Join(", ", gone);
            answers.Set();
            await start;
            if (_dialogsOpen != 1 || !await EventuallyAsync(() => line.View.Text == "Nothing starts: the folder does not exist")) return $"after the answer, dialogs={_dialogsOpen}: '{line.View.Text}'";
            return onWindow ? "a folder was looked for on the window's thread" : null;
        }
        finally { answers.Set(); LooksForFolder = looks; }
    }

    /// <summary>The line over Start while the New session dialog is up: it follows the tile and the folder, and is what is chosen.</summary>
    private async Task<string?> WrongLaunchLineAsync(string folder)
    {
        if (_newSessionLine is not { } line || _newSessionFolder is not { } box || _newSessionTiles is not { } tiles) return "no line";
        var wrong = new List<string>();
        var buttons = tiles.Children.OfType<ToggleButton>().ToList();
        async Task Says(string words) { if (!await EventuallyAsync(() => line.View.Text == words)) wrong.Add($"'{line.View.Text}', not '{words}'"); }
        var (chosen, typed) = (buttons.First(tile => tile.IsChecked == true), box.Text);
        var there = " in " + LaunchSummary.FolderName(folder);
        box.Text = folder;
        foreach (var id in new[] { "shell", "grok" })
        {
            buttons.First(tile => (string)tile.Tag == id).IsChecked = true;
            await Says("Start " + (id == "shell" ? "PowerShell" : AgentName(id)) + there);
        }
        box.Text = Path.Combine(folder, "not-there");
        await Says("Nothing starts: the folder does not exist");
        if (await WrongFolderLooksAsync(line, box, there) is { } looks) wrong.Add(looks);
        box.Text = "not a path";
        await Says("Nothing starts without a full folder path");
        // One made while the dialog is up is found without a word typed.
        var late = Path.Combine(folder, "late-folder");
        box.Text = late;
        await Says("Nothing starts: the folder does not exist");
        Directory.CreateDirectory(late);
        await Says("Start " + AgentName("grok") + " in late-folder");
        box.Text = typed; chosen.IsChecked = true;
        return wrong.Count == 0 ? null : string.Join("; ", wrong);
    }
}
