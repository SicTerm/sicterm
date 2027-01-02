using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Path = System.IO.Path;

namespace Sic.App;

/// <summary>Runtime state of one tab: its saved descriptor, its panes in the order of its split tree, the canvas that tiles them, and the header widgets that show status.</summary>
internal sealed class TabHost
{
    internal required TabViewItem Item { get; init; }
    /// <summary>The tab as it would be saved now: its panes in tree order and its tree, kept current on every split, close and divider drag.</summary>
    internal required SavedTab Saved { get; set; }
    internal List<SessionPane> Panes { get; } = [];
    internal required PaneCanvas Content { get; init; }
    internal required Grid Header { get; init; }
    internal required TextBlock Title { get; init; }
    internal required Ellipse Dot { get; init; }
    /// <summary>Takes the dot's place while an agent in the tab works.</summary>
    internal required ProgressRing Ring { get; init; }
    /// <summary>The dot and the ring in their slot, which keeps its width whatever it shows.</summary>
    internal required StatusMarkView Status { get; init; }
    internal required Border TileHost { get; init; }
    /// <summary>The agent whose icon the tab wears, its first pane's (<see cref="MainWindow.RefreshTabTile"/>).</summary>
    internal required string TileAgent { get; set; }
    /// <summary>The emoji of the pinned folder the first pane works in, before the title; collapsed without one (docs/decisions/folder-emoji.md).</summary>
    internal required TextBlock Mark { get; init; }
    internal TabPaint Paint { get; } = new();
    /// <summary>The in-place rename box while a rename is open.</summary>
    internal TextBox? Editor { get; set; }
    /// <summary>The tab's state: its panes' together, the most urgent of them (<see cref="SessionState.Together"/>).</summary>
    internal SessionState Session => SessionState.Together(Panes.Select(pane => pane.Session).ToList());
    internal PaneState Presence => Session.State;
    /// <summary>Its panes' states as the tab and the rows last showed them.</summary>
    internal IReadOnlyList<SessionState> Shown { get; set; } = [];
    /// <summary>Set once a close has been decided and its agents are being asked to exit; the layout no longer saves the tab.</summary>
    internal bool Closing { get; set; }
    /// <summary>The tab's hover card (MainWindow.AutoTitles.cs), made with the tab.</summary>
    internal HoverCard? Card { get; set; }
    /// <summary>The hover card's first lines as text: the tab's full name, its first pane's folder and its state.</summary>
    internal string TipText { get; set; } = "";
    /// <summary>The tab's team mark beside its name: a team's people and count, or an overflowed sub-agent's link (MainWindow.TeamSpine.cs).</summary>
    internal StackPanel? TeamMark { get; set; }
    /// <summary>Whether the tab's close button shows only under the pointer, taking the room from the name (<see cref="MainWindow.FitTabs"/>).</summary>
    internal bool CloseOverName { get; set; }
    /// <summary>Whether the pointer is on the tab.</summary>
    internal bool Hovered { get; set; }
    /// <summary>The most room the strip has for the name, before a close button shown over it takes some.</summary>
    internal double TitleRoom { get; set; } = TabFit.Usual;
    /// <summary>What the team mark shows now, so an unchanged one is not drawn again.</summary>
    internal string TeamMarkKey { get; set; } = "";
}

/// <summary>Where a new session goes when it splits a pane: the tab, the pane, and which way.</summary>
internal sealed record SplitTarget(TabHost Host, SessionPane Pane, PaneSplit Direction);

internal sealed partial class MainWindow
{
    private const double TeamMarkRest = 0.75;

    /// <summary>A tab's marks are quieter than its name; on a see-through strip, whose ink has no contrast to spare, they are not.</summary>
    private double TeamMarkOpacity => _theme.Frosted ? 1 : _theme.Faded(TeamMarkRest);

    /// <summary>
    /// Opens a tab for <paramref name="descriptor"/>, at the strip's end or at <paramref name="at"/>. A pane in <paramref name="reuse"/>
    /// is taken as it is, its terminal included, rather than made afresh: a pane moved out of another tab (<see cref="MovePaneToNewTab"/>).
    /// </summary>
    private TabHost CreateTab(SavedTab descriptor, bool select = true, int? at = null, IReadOnlyDictionary<string, SessionPane>? reuse = null)
    {
        // The tree the tab tiles by: the saved one, or one derived for a tab saved before there were trees. The panes are
        // listed in its order from here on, and the ratios of the old grid are not written again.
        var tree = PaneLayout.TreeOf(descriptor);
        // Whether the tab keeps its panes even: as saved, or, for a tab saved before there was the choice, when none of its
        // dividers has been dragged (docs/decisions/keep-panes-even.md). One that does is evened now: three columns become thirds.
        var keepEven = descriptor.KeepEven ?? PaneLayout.Untouched(tree);
        if (keepEven) tree = PaneLayout.Even(tree);
        var byId = descriptor.Panes.ToDictionary(pane => pane.Id, StringComparer.Ordinal);
        descriptor = descriptor with { Panes = PaneLayout.Leaves(tree).Select(id => byId[id]).ToList(), Layout = tree, KeepEven = keepEven, SplitRatio = null, RowRatio = null };
        var display = DisplayTitle(descriptor);
        // A transparent fill makes the whole header, not just the glyphs, a double-click target.
        // The tile, the folder emoji, the title, and the dot or the ring. The row overhangs the tab's content area by 4 px at the
        // bottom, so the tab is 28 px (TabHeight) round a 24 px row, with the row 4 px clear of the color stripe at the top.
        var header = new Grid { ColumnSpacing = TabGap, Height = TabContentHeight, Margin = new Thickness(0, 0, 0, -TabContentOverhang), Background = _theme.Transparent };
        // The tile, the folder emoji, the title, the pin while the tab is pinned, and the dot or the ring.
        for (var column = 0; column < 5; column++) header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tileHost = new Border { VerticalAlignment = VerticalAlignment.Center, Child = _theme.AgentTile(descriptor.Panes[0].AgentId, 16) };
        header.Children.Add(tileHost);
        // A collapsed column takes no spacing, so a tab without an emoji is laid out as before (RefreshTabMark).
        var mark = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed }.Sized(13);
        Grid.SetColumn(mark, 1); header.Children.Add(mark);
        var title = _theme.BodyText(TabLabels.TruncateWords(TabLabel(descriptor), 28), 13); title.MaxWidth = TabFit.Usual;
        // Inherit the ink the tab's visual states set (see PaintTab); a fixed brush ignored selection and the rail color.
        title.ClearValue(TextBlock.ForegroundProperty);
        Grid.SetColumn(title, 2); header.Children.Add(title);
        // The team mark, collapsed (and so spaced out) for a tab of no team (RefreshTeamMark); dimmed in the tab's own ink.
        var teamMark = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Opacity = TeamMarkOpacity, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        Grid.SetColumn(teamMark, 3); header.Children.Add(teamMark);
        var status = StatusMarkView.ForRow();
        Grid.SetColumn(status, 4); header.Children.Add(status);
        // The template's 32 px minimum would hold the tab above its content.
        var tab = new TabViewItem { Header = header, Tag = descriptor, IsClosable = true, MinHeight = 0 };
        var content = new PaneCanvas(_theme, tree);
        var host = new TabHost { Item = tab, Saved = descriptor, Content = content, Header = header, Title = title, Dot = status.Dot, Ring = status.Ring, Status = status, TileHost = tileHost, TileAgent = descriptor.Panes[0].AgentId, Mark = mark, TeamMark = teamMark };
        // The hover card is the tab's tooltip from the start; RefreshTabStatus brings it up to date (MainWindow.AutoTitles.cs).
        host.Card = HoverCardOn(tab);
        host.TipText = display + "\n" + descriptor.Panes[0].WorkingDirectory;
        host.Card.Show(new HoverFacts(display, descriptor.Panes[0].AgentId, Theme.PaneAgentName(descriptor.Panes[0], _preferences.Agents), null, descriptor.Panes[0].WorkingDirectory, "Not running"));
        // A dragged divider is the tab's own tiling from then on: a tab that kept its panes even stops (docs/decisions/keep-panes-even.md).
        content.RatioChanged += (_, _) =>
        {
            host.Saved = host.Saved with { Layout = content.Tree, KeepEven = false };
            host.Item.Tag = host.Saved;
            foreach (var pane in host.Panes) pane.KeepEven = false;
            SaveLayout();
        };
        WatchPaneDrops(content);
        content.DimPressed += id => ZoomPressed(host, id);
        host.Paint.Attach(tab);
        tab.Loaded += (_, _) => { AttachStripe(host); FitCloseButton(tab); ShowTabClose(host); TrimTabFeet(host); MirrorTab(host); };
        // A mark that came or went leaves the names more or less room.
        tab.SizeChanged += (_, args) => { if (Math.Abs(args.NewSize.Width - args.PreviousSize.Width) >= 0.5) QueueTabFit(); };
        // An unselected tab's close button shows while the pointer is on it.
        tab.PointerEntered += (_, _) => { host.Hovered = true; ShowTabClose(host); };
        tab.PointerExited += (_, _) => { host.Hovered = false; ShowTabClose(host); };
        tab.PointerCanceled += (_, _) => { host.Hovered = false; ShowTabClose(host); };
        // A tab's width moves the empty strip after the tabs, which drags the window.
        tab.SizeChanged += (_, _) => QueueDragRegionsUpdate();
        header.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, args) =>
        {
            if (host.Editor is not null) return;
            args.Handled = true;
            BeginRename(host);
        }), handledEventsToo: true);
        foreach (var saved in descriptor.Panes)
        {
            if (reuse is not null && reuse.TryGetValue(saved.Id, out var kept)) { kept.Rechrome(host.Paint); host.Panes.Add(kept); }
            else host.Panes.Add(CreatePane(host, saved));
        }
        LayoutPanes(host);
        // A tab saved zoomed comes back zoomed, its zoomed pane the one focused in it (MainWindow.Zoom.cs).
        if (host.Panes.FirstOrDefault(pane => pane.Descriptor.Id == descriptor.Zoomed) is { } zoomed) zoomed.LastActive = ++_activations;
        ApplyZoom(host);
        var menu = new MenuFlyout();
        var rename = new MenuFlyoutItem { Text = "Rename tab", KeyboardAcceleratorTextOverride = "Ctrl+F2", Icon = new FontIcon { Glyph = "\uE8AC", FontFamily = Theme.Icons } };
        // The menu also opens on the tab's rows in the Workspaces panel, where the tab may be parked in another workspace: the
        // strip switches to it first, since the editor and the swatches belong to the tab in the strip.
        rename.Click += (_, _) => { ShowHost(host); BeginRename(host); };
        var color = new MenuFlyoutItem { Text = "Tab color…", Icon = new FontIcon { Glyph = "\uE790", FontFamily = Theme.Icons } };
        // Opened after the menu has closed, so the two light-dismiss popups do not fight.
        color.Click += (_, _) =>
        {
            ShowHost(host);
            DispatcherQueue.TryEnqueue(() =>
            {
                try { ShowColorFlyout(host); }
                catch (Exception exception) { Diagnostics.Log("tab color flyout: " + exception.Message); }
            });
        };
        // The splits act on the tab's focused pane, the one a shortcut would split.
        MenuFlyoutItem SplitItem(PaneSplit direction)
        {
            var item = Theme.SplitMenuItem(direction);
            item.Click += async (_, _) => await SplitAsync(host, FocusedPane(host), direction);
            menu.Opening += (_, _) => item.IsEnabled = host.Panes.Count < PaneLayout.MaxPanes && FocusedPane(host).FitsSplit(direction);
            return item;
        }
        var splitRight = SplitItem(PaneSplit.Columns);
        var splitDown = SplitItem(PaneSplit.Rows);
        var evenItem = new ToggleMenuFlyoutItem { Text = "Keep panes even" };
        ToolTipService.SetToolTip(evenItem, Theme.KeepEvenTip);
        evenItem.Click += (_, _) => SetKeepEven(host, evenItem.IsChecked);
        menu.Opening += (_, _) => evenItem.IsChecked = host.Saved.KeepEven == true;
        var duplicate = new MenuFlyoutItem { Text = "Duplicate tab", KeyboardAcceleratorTextOverride = "Ctrl+Shift+D", Icon = new FontIcon { Glyph = "\uE8C8", FontFamily = Theme.Icons } };
        duplicate.Click += async (_, _) => await DuplicateAsync(FocusedPane(host));
        // The focused pane out to a tab of its own, after this one; greyed in a tab of one pane, which already is one.
        var moveOut = new MenuFlyoutItem { Text = "Move pane to new tab", Icon = new FontIcon { Glyph = "\uE8A7", FontFamily = Theme.Icons } };
        moveOut.Click += (_, _) => { try { MovePaneToNewTab(FocusedPane(host), named: false); } catch (Exception exception) { ShowError(exception.Message); } };
        menu.Opening += (_, _) => moveOut.IsEnabled = host.Panes.Count > 1;
        var resumeAll = new MenuFlyoutItem { Text = "Resume all tabs", KeyboardAcceleratorTextOverride = "F5", Icon = ResumeAllMark.Icon() };
        resumeAll.Click += async (_, _) => await ResumeAllFromUserAsync(new("Resume all tabs on the tab's right-click menu", DateTimeOffset.UtcNow));
        menu.Opening += (_, _) => resumeAll.IsEnabled = !ResumingAll && AllPanes.Any(WaitsToResume);
        // The tab's own workspace, read as the menu opens and as it is clicked: the tab may have moved to another meanwhile.
        var resumeHere = new MenuFlyoutItem { Text = "Resume workspace tabs", KeyboardAcceleratorTextOverride = "Ctrl+F5", Icon = ResumeAllMark.Icon() };
        resumeHere.Click += async (_, _) => await ResumeWorkspaceFromUserAsync(WorkspaceOf(host), new("Resume workspace tabs on the tab's right-click menu", DateTimeOffset.UtcNow));
        menu.Opening += (_, _) => resumeHere.IsEnabled = !ResumingAll && WorkspaceOf(host) is { } own && HasResumable(own);
        var consolidate = new MenuFlyoutItem { Text = "Consolidate tabs by folder", KeyboardAcceleratorTextOverride = "F6", Icon = new FontIcon { Glyph = ConsolidateGlyph, FontFamily = Theme.Icons } };
        // The tab's own workspace's tabs, shown first when the menu opened on a parked tab's row in the Workspaces panel.
        consolidate.Click += (_, _) => { using var moving = MovingTabs(); ShowHost(host); ConsolidateTabsFromUser(); };
        menu.Opening += (_, _) => consolidate.IsEnabled = ConsolidationGroups(workspace: WorkspaceOf(host)).Count > 0;
        // The other tabs of this tab's workspace; another workspace's tabs are out of view and out of reach here.
        var closeOthers = new MenuFlyoutItem { Text = "Close other tabs" };
        closeOthers.Click += async (_, _) =>
        {
            if (WorkspaceOf(host) is not { } own) return;
            await CloseTabsAsync(ItemsOf(own).Where(item => item != tab && _open.ContainsKey(item)).ToArray());
        };
        // Pin: the tab goes to the top of Sessions, so a tab closed to make room in the strip is a click away: a split tab whole, as
        // a group (MainWindow.Groups.cs), a tab of one pane through its conversation. Pin tab keeps the tab open and reads Unpin tab
        // while the tab is pinned; Pin and close tab closes it too. Both are greyed for a tab of one pane with nothing saved to pin
        // (a shell, an agent pane not yet linked, a new session nothing was typed into).
        var pinTab = new MenuFlyoutItem { Text = "Pin tab", Icon = new FontIcon { Glyph = PinGlyph, FontFamily = Theme.Icons } };
        pinTab.Click += async (_, _) => await TogglePinTabAsync(tab);
        var pinClose = new MenuFlyoutItem { Text = "Pin and close tab", KeyboardAcceleratorTextOverride = "Ctrl+Shift+F4", Icon = new FontIcon { Glyph = PinGlyph, FontFamily = Theme.Icons } };
        pinClose.Click += async (_, _) => await PinAndCloseTabAsync(tab);
        menu.Opening += (_, _) =>
        {
            var canPin = CanPinTab(host);
            var pinned = canPin && IsTabPinned(host);
            pinTab.IsEnabled = pinClose.IsEnabled = canPin;
            pinTab.Text = pinned ? "Unpin tab" : "Pin tab";
            pinTab.Icon = new FontIcon { Glyph = pinned ? Theme.UnpinGlyph : PinGlyph, FontFamily = Theme.Icons };
        };
        var close = new MenuFlyoutItem { Text = "Close tab", Icon = new FontIcon { Glyph = "\uE711", FontFamily = Theme.Icons } };
        close.Click += async (_, _) => await CloseTabAsync(tab);
        menu.Items.Add(rename); menu.Items.Add(color); menu.Items.Add(splitRight); menu.Items.Add(splitDown); menu.Items.Add(evenItem); menu.Items.Add(moveOut); menu.Items.Add(duplicate); menu.Items.Add(resumeAll); menu.Items.Add(resumeHere); menu.Items.Add(consolidate); menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(closeOthers); menu.Items.Add(pinTab); menu.Items.Add(pinClose); menu.Items.Add(close);
        // Opened with Ctrl+Shift+M, it hands the keyboard back to the tab's focused pane (MainWindow.Focus.cs).
        menu.Closed += (_, _) => TabMenuClosed(host);
        tab.ContextFlyout = menu;
        tab.Content = content;
        _open.Add(tab, host);
        if (at is { } index && index >= 0 && index < _tabs.TabItems.Count) _tabs.TabItems.Insert(index, tab);
        else _tabs.TabItems.Add(tab);
        if (select) _tabs.SelectedItem = tab;
        PaintTab(host);
        RefreshTabStatus(host);
        // A restore brings the status bar up to date once, after its last tab (MainWindow's constructor).
        if (!_restoring) UpdateStatus();
        return host;
    }

    /// <summary>
    /// A program put text on the clipboard (OSC 52): Claude Code and Codex copy what is selected in their own screens this way.
    /// Just after the user's own key, click or drag in the pane an agent says "copied" itself, so nothing is added, and a
    /// PowerShell pane gets a brief notice. A copy nobody asked for, which anything a pane prints can make, gets a notice that
    /// stays, with the start of the text, so it is seen before it is pasted (<see cref="ClipboardText.NoticeForProgramCopy"/>).
    /// </summary>
    private void NoteProgramCopy(SessionPane source, string text, TimeSpan? sinceGesture, bool held)
    {
        if (held)
        {
            // Output alone does not replace the clipboard (Settings → Terminal, Let programs copy without a click or key): the text
            // waits here until Copy is clicked.
            var copy = new Button { Content = "Copy" };
            copy.Click += (_, _) =>
            {
                try
                {
                    source.CopyHeldProgramText(text);
                    NotifyBriefly("Copied to the clipboard", Characters(text.Length) + " from " + CopyingProgram(source) + ".");
                }
                catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError("Not copied: " + exception.Message); }
            };
            Notify(InfoBarSeverity.Warning, "A program asked to copy", CopyingProgram(source) + " asked to copy " + Characters(text.Length) + " without a click or keypress: “"
                + ClipboardText.Preview(text) + "”. The clipboard is unchanged until Copy.", copy);
            return;
        }
        switch (ClipboardText.NoticeForProgramCopy(source.Descriptor.AgentId == "shell", sinceGesture))
        {
            case ProgramCopyNotice.Brief: NotifyBriefly("Copied to the clipboard", Characters(text.Length) + " from " + CopyingProgram(source) + ": “" + ClipboardText.Preview(text) + "”."); break;
            case ProgramCopyNotice.Held:
                Notify(InfoBarSeverity.Warning, "A program changed the clipboard", CopyingProgram(source) + " copied " + Characters(text.Length) + " without a click or keypress: “" + ClipboardText.Preview(text) + "”.");
                break;
        }
    }

    private string CopyingProgram(SessionPane source) =>
        Theme.PaneAgentName(source.Descriptor, _preferences.Agents) + (HostOf(source) is { } owner ? " in “" + (owner.Panes.Count > 1 ? source.Label : DisplayTitle(owner.Saved)) + "”" : "");

    private static string Characters(int count) => count.ToString("N0") + (count == 1 ? " character" : " characters");

    private SessionPane CreatePane(TabHost host, SavedPane saved)
    {
        SeparateCopies.Remember(saved.Team?.Worktree);
        var pane = new SessionPane(saved, Path.Combine(_options.DataDirectory, "WebView2"), _preferences, _theme, host.Paint,
            started => ResumePaneAsync(started, new(started.Descriptor.AgentId == "shell" ? "the pane's Start terminal button" : "the pane's Resume conversation button", DateTimeOffset.UtcNow)),
            LinkPaneAsync, RenamePaneAsync, static _ => null, ConfirmPasteAsync, candidate => PinnableKey(candidate) is not null) { FolderProblem = WorktreeGoing, HeaderAtBottom = TabsBottom, RingWidth = _preferences.PaneBorderWidth, RingColor = PaneBorderColor };
        // A click in a pane lets go of a folder chosen in the Folders panel: the next New session starts in this pane's folder.
        pane.Selected += (selected, byUser) =>
        {
            ForgetSelectedFolder();
            // A move of the user's still under way ends where they were, not where the start takes the keyboard.
            if (!byUser) SettlePaneMove();
            // It tells of a press on the header too; one in the terminal has ended a wait already (SessionPane.TakePress).
            SetActivePane(selected, moved: byUser, by: PaneTurn.Pressed);
        };
        pane.KeyboardReturned += back => SetActivePane(back, moved: false, own: true);
        pane.PinRequested += async source => await TogglePinPaneAsync(source);
        pane.PinAndCloseRequested += async source => { if (HostOf(source) is { } owner) await PinAndClosePaneAsync(owner, source); };
        pane.TurnOnAgentRequested += id => SetAgentEnabled(id, true);
        pane.RuntimeDownloadRequested += () => OpenWebPage(WebViewRuntime.Page);
        pane.StartNewHereRequested += async source => await StartNewHereAsync(source);
        // The pane's tab is looked up at each event rather than kept from here: a pane moves to another tab when its tab is
        // dropped into one (MoveTabInto), and the tab it was made in is gone by then.
        pane.StatusChanged += () => { if (HostOf(pane) is { } owner) RefreshTabStatus(owner); UpdateStatus(); RefreshConversationRows(); if (pane.IsRunning) WatchPresence(); SettleRuntimeIfRunning(pane); LookAtAttention(pane); };
        pane.Disposed += gone => _attention.Forget(gone.Descriptor.Id);
        pane.Presence.Selected(ReferenceEquals(_tabs.SelectedItem, host.Item) && WindowInView, DateTimeOffset.UtcNow);
        // Its app view (SessionPane.AppMode.cs): read while it is seen, and the view chosen for the pane is kept.
        pane.InSight(ReferenceEquals(_tabs.SelectedItem, host.Item) && WindowShown);
        pane.ViewModeChanged += _ => SaveLayout();
        pane.PresenceChanged += _ => { if (HostOf(pane) is { } owner) RefreshPresence(owner); };
        pane.PresenceChanged += PassKeyboardOnceAnswered;
        pane.SplitRequested += async (source, direction) => await SplitAsync(HostOf(source), source, direction);
        pane.KeepEvenRequested += (source, on) => { if (HostOf(source) is { } home) SetKeepEven(home, on); };
        pane.DuplicateRequested += async source => await DuplicateAsync(source);
        pane.MoveOutRequested += source => { try { MovePaneToNewTab(source); } catch (Exception exception) { ShowError(exception.Message); } };
        // The saved zoom, not the card: a tab of one pane keeps the zoom without showing one (MainWindow.Zoom.cs).
        pane.ZoomRequested += source => { if (HostOf(source) is { } owner) SetZoomOn(owner.Saved.Zoomed != source.Descriptor.Id, owner, source); };
        pane.MoveRequested += BeginPaneDrag;
        pane.CloseDecided = CloseDecided;
        pane.KeyboardHeldElsewhere = KeyboardHeldOutsidePanes;
        pane.KeyboardTakes = () => _keyboardTakes;
        pane.KeyboardMoves = () => _keyboardMoves.Count;
        pane.KeyboardInPopup = KeyboardInPopup;
        pane.IsInAnotherPane = UserIsInAnotherPane;
        pane.KeyboardInAnotherPane = KeyboardIsInAnotherPane;
        pane.KeyboardGoesOn = KeyboardGoesOnFrom;
        pane.KeyboardFor = KeyboardFor;
        pane.KeyDown += (_, args) => TellKeyboardWaits(pane, args.Key);
        pane.KeyboardPassed += to => SetActivePane(to, focusZoomed: false, moved: false);
        pane.BesideSubAgent = asked => HostOf(asked) is { } owner && HasSubAgent(owner);
        pane.IsSubAgent = asked => LeadIdOf(asked) is not null;
        // Where an Enter's prompt will stand (UserSubmissions.EnteredFrom).
        pane.AgySubmissionSource = () =>
        {
            // A distribution's transcript is never opened from here, whatever its path would name on this PC.
            if (pane.Descriptor.Host is not null) return null;
            var team = _paneTeams.GetValueOrDefault(pane.Descriptor.Id);
            var id = team?.Conversation.SessionId ?? pane.Descriptor.SessionId;
            return id is not null && AgentLaunchBuilder.IsExactSessionId("agy", id)
                ? new TranscriptSource(TranscriptTail.AgyTranscript(pane.Descriptor.HistoryDirectory, id)) : team?.Transcript;
        };
        pane.CloseRequested += async closing => { if (HostOf(closing) is { } owner) await ClosePaneAsync(owner, closing); };
        pane.Shortcut += async name => await HandleShortcutAsync(name);
        pane.ProgramCopied += NoteProgramCopy;
        // Agent teams (MainWindow.Teams.cs): a sub-agent's reports, typing, exit and header controls, a lead's Direct switch.
        WireTeam(pane);
        // Second opinions (MainWindow.Consult.cs).
        WireConsult(pane);
        // Text picked in its terminal, for another pane's prompt (MainWindow.SendSelection.cs).
        WireSendSelection(pane);
        // Its agent's finished replies, for the clipboard (MainWindow.CleanCopy.cs).
        WireCleanCopy(pane);
        pane.ProgramCopyRefused += (source, characters) => Notify(InfoBarSeverity.Warning, "Not copied",
            CopyingProgram(source) + " tried to copy " + Characters(characters) + ", over the 1 MB limit. Shift+drag selects the text for copying instead.");
        pane.TextTooLarge += (_, copying) =>
        {
            var (title, message) = ClipboardText.TooLarge(copying);
            Notify(InfoBarSeverity.Warning, title, message);
        };
        // The placeholder page, once: with the saved conversation when the pane has one, else the page for a shell or an unlinked pane.
        if (saved.SessionId is not null) ShowSavedPreview(pane, TabLabels.Key(saved.AgentId, saved.SessionId));
        else pane.ShowPreview(null);
        return pane;
    }

    /// <summary>The records a launch's restore read in one query, for the panes it makes (<see cref="ShowSavedPreview"/>); null outside a restore.</summary>
    private Dictionary<string, Conversation>? _restoredRecords;

    /// <summary>
    /// The placeholder for a saved conversation: its record read here, which is small (from the restore's one query for every
    /// restored pane, else one of its own), and the part of its transcript the page shows, read off the UI thread and filled in
    /// when it arrives. Only that part leaves the catalog (one character past the page's limit, which tells the page the text
    /// was cut); the whole transcript, which can run to megabytes, used to be read for every restored pane. Restoring a layout
    /// of many panes no longer reads every transcript first.
    /// </summary>
    private void ShowSavedPreview(SessionPane pane, string key)
    {
        var record = _restoredRecords is { } restored ? restored.GetValueOrDefault(key) : _catalog.GetHeader(key);
        var deleted = pane.Descriptor.RemovedFromSicTerm;
        pane.ShowPreview(record, loadBody: () => Task.Run(() => _catalog.GetBodyStart(key, SessionPane.TranscriptPreviewLimit + 1)?.Text));
        // A pane kept as deleted from SicTerm whose conversation is back in the catalog no longer says so; the layout keeps that.
        if (deleted && !pane.Descriptor.RemovedFromSicTerm && _restoredRecords is null) SaveLayout();
    }

    /// <summary>
    /// Tiles the tab's panes as its split tree says (<see cref="PaneLayout"/>), with a draggable divider at every split. The
    /// canvas keeps every pane a direct child and only arranges them, so a live terminal is moved rather than unloaded.
    /// </summary>
    private void LayoutPanes(TabHost host)
    {
        host.Content.Show(host.Saved.Layout!, host.Panes);
        foreach (var pane in host.Panes)
        {
            pane.CanSplit = host.Panes.Count < PaneLayout.MaxPanes;
            pane.CanMoveOut = host.Panes.Count > 1;
            pane.KeepEven = host.Saved.KeepEven == true;
            // The sides its terminal takes Alt+Arrow toward: those another pane lies on, never the tab strip's. They change only with the tree.
            pane.Neighbors = PaneLayout.NeighborsOf(host.Saved.Layout!, pane.Descriptor.Id);
        }
    }

    /// <summary>
    /// Adds a pane to a tab that has room for one, splitting <paramref name="after"/>'s room with it (to its right for columns,
    /// below it for rows), and retiles the tab. The new pane follows the one it split in the tab's order.
    /// </summary>
    private SessionPane AddPane(TabHost host, SavedPane saved, SessionPane after, PaneSplit direction)
    {
        if (host.Panes.Count >= PaneLayout.MaxPanes) throw new InvalidOperationException($"A tab holds up to {PaneLayout.MaxPanes} panes.");
        if (!host.Panes.Contains(after)) throw new InvalidOperationException("The pane to split is no longer in the tab.");
        var tree = PaneLayout.Split(host.Content.Tree, after.Descriptor.Id, direction, saved.Id);
        var pane = CreatePane(host, saved);
        host.Panes.Insert(host.Panes.IndexOf(after) + 1, pane);
        SetTree(host, tree);
        RefreshTabStatus(host);
        return pane;
    }

    /// <summary>
    /// Gives the tab a new tree, lists its panes in the tree's order, and retiles it. A tab that keeps its panes even is given
    /// the tree evened (<see cref="PaneLayout.Even"/>): every split, close, move and drop goes through here, and a divider drag does not.
    /// With the zoom on, the zoomed pane keeps it while it stays in the tab, and one that leaves passes it to the pane focused (MainWindow.Zoom.cs).
    /// </summary>
    private void SetTree(TabHost host, PaneNode tree)
    {
        if (host.Saved.KeepEven == true) tree = PaneLayout.Even(tree);
        var order = PaneLayout.Leaves(tree).Select((id, index) => (id, index)).ToDictionary(pair => pair.id, pair => pair.index, StringComparer.Ordinal);
        host.Panes.Sort((left, right) => order[left.Descriptor.Id].CompareTo(order[right.Descriptor.Id]));
        var zoomed = host.Saved.Zoomed is { } kept && order.ContainsKey(kept) ? kept : _zoomOn && host.Saved.Zoomed is not null && host.Panes.Count > 0 ? FocusedPane(host).Descriptor.Id : null;
        host.Saved = host.Saved with { Panes = host.Panes.Select(item => item.Descriptor).ToList(), Layout = tree, Zoomed = zoomed };
        host.Item.Tag = host.Saved;
        RefreshTabTile(host);
        LayoutPanes(host);
        ApplyZoom(host);
    }

    /// <summary>The tab's icon is its first pane's agent's: drawn again when a close, a move or a drop puts another agent first.</summary>
    private void RefreshTabTile(TabHost host)
    {
        if (host.Panes.Count == 0 || host.Panes[0].Descriptor.AgentId is not { } agent || agent == host.TileAgent) return;
        host.TileAgent = agent;
        host.TileHost.Child = _theme.AgentTile(agent, 16);
    }

    /// <summary>
    /// Turns keeping the tab's panes even on or off, from the tab's menu or a pane's (docs/decisions/keep-panes-even.md). On,
    /// the tab is evened now and after every split and close, until a divider is dragged; off, its ratios stay as they are.
    /// </summary>
    private void SetKeepEven(TabHost host, bool on)
    {
        host.Saved = host.Saved with { KeepEven = on };
        host.Item.Tag = host.Saved;
        SetTree(host, host.Content.Tree);
        SaveLayout();
    }

    /// <summary>The tab's tree, a divider drag under way included, less the panes whose close is decided.</summary>
    private static PaneNode TreeWithout(TabHost host, IReadOnlyCollection<SessionPane> kept)
    {
        var tree = host.Content.Tree;
        foreach (var pane in host.Panes.Where(pane => !kept.Contains(pane))) tree = PaneLayout.Remove(tree, pane.Descriptor.Id)!;
        return tree;
    }

    private SessionPane? FindPane(Conversation conversation) =>
        AllPanes.FirstOrDefault(pane => pane.Descriptor.AgentId == conversation.AgentId && pane.Descriptor.SessionId == conversation.SessionId);

    private TabHost? HostOf(SessionPane pane) => _open.Values.FirstOrDefault(host => host.Panes.Contains(pane));

    /// <summary>
    /// Starts a new session of the pane's agent in the pane's folder, in a tab of its own. Nothing is resumed and neither the
    /// name nor the color is copied: it is a different conversation that happens to share the folder.
    /// </summary>
    private async Task DuplicateAsync(SessionPane source)
    {
        try
        {
            if (!RunsInWsl(source.Descriptor)) RequireThisPc(source.Descriptor, null);
            await StartNewAsync(source.Descriptor.AgentId, source.Descriptor.WorkingDirectory, elsewhere: source.Descriptor.Host);
        }
        catch (Exception exception) { ShowError(exception.Message); }
    }

    /// <summary>
    /// The tab's focused pane: the one with keyboard focus when it is in that tab, else the one focused last in it (its first,
    /// when none has been). What a duplicate copies, a shortcut splits, Alt+Arrow moves from, and a tab shown again focuses.
    /// </summary>
    private SessionPane FocusedPane(TabHost host) => _activePane is { } active && host.Panes.Contains(active) ? active : host.Panes.MaxBy(pane => pane.LastActive)!;

    /// <summary>The way the pane splits when none is named: along its longer side, or the other way when only that has the room; null when neither does.</summary>
    private static PaneSplit? SplitThatFits(SessionPane pane) => PaneLayout.SplitThatFits(pane.ActualWidth, pane.ActualHeight, PaneSplitter.GrabSize);

    /// <summary>
    /// Splits <paramref name="source"/> with a new session, to its right (columns) or below it (rows): the New session dialog,
    /// then a pane in the room the source gives up. Refused briefly when the tab is full or the pane has not the room that way.
    /// </summary>
    private async Task SplitAsync(TabHost? host, SessionPane? source, PaneSplit direction)
    {
        if (host is null || source is null) { await ShowNewSessionAsync(); return; }
        if (host.Panes.Count >= PaneLayout.MaxPanes) { NotifyBriefly("This tab is full", $"A tab holds up to {PaneLayout.MaxPanes} panes."); return; }
        if (!source.FitsSplit(direction))
        {
            var columns = direction == PaneSplit.Columns;
            NotifyBriefly(columns ? "This pane is too narrow to split" : "This pane is too short to split",
                (columns ? "Two side-by-side panes need " : "Two stacked panes need ") + PaneLayout.LeastToSplit(direction, PaneSplitter.GrabSize) + " px.");
            return;
        }
        await ShowNewSessionAsync(source.Descriptor.Host is null ? source.Descriptor.WorkingDirectory : source.Descriptor.FolderKey, new SplitTarget(host, source, direction));
    }

    /// <summary>The tab's name: its own, or its first pane's (<see cref="TabLabels.TabTitle"/>).</summary>
    private string DisplayTitle(SavedTab descriptor) => TabLabels.TabTitle(descriptor, _preferences.ConversationNames);

    /// <summary>The title the tab itself shows: no harness name, because the agent tile beside it says that. The tooltip keeps the full title.</summary>
    private string TabLabel(SavedTab descriptor) => TabLabels.WithoutAgentName(DisplayTitle(descriptor));

    /// <summary>
    /// A PowerShell tab's arguments: the PowerShell card's own, and the hook by which the tab reports its state
    /// (<see cref="Sic.Core.Shell.ShellStatus"/>). Under the smoke test, the fixture script instead, so a verification run never
    /// loads the user's profile and a shell it starts through the ordinary paths answers the fixture's verbs.
    /// </summary>
    private IReadOnlyList<string> NewShellArguments => _options.SmokeTest ? SmokeShellArguments : Sic.Core.Shell.ShellStatus.Arguments(_preferences.ShellArguments);

    private static TerminalLaunchRequest CreateShellRequest(IReadOnlyList<string> arguments, string directory) => new(AgentDetection.PowerShellPath, arguments, directory,
        Environment: new Dictionary<string, string?> { ["TERM"] = "xterm-256color", ["COLORTERM"] = "truecolor", ["TERM_PROGRAM"] = "SIC", ["TERMINAL_CWD"] = directory },
        PathPrepend: File.Exists(CliPath) ? [CliFolder] : null);
}
