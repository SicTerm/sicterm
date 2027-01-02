using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// Team Comms: what a lead and its sub-agents say to each other, as cards, in a drawer docked opposite the sidebar or opposite
/// the tab bar (Sic.Core.Teams.TeamCommsLog keeps it, and MainWindow.CommsHistory.cs has it on disk). It shows the team of the tab on screen, the focused pane's
/// when it has one, while Settings → SicTeams → Let agents direct other panes is on and an agent in the tab directs others; the
/// status bar's Comms button at the bottom right hides it and shows it again, also for a tab without a team. The drawer keeps
/// clear of the tab strip, in the room the tab content gives up (the TabView's content presenter keeps clear of it), and its
/// inner edge drags its size.
/// </summary>
internal sealed partial class MainWindow
{
    private const int CommsMinWidth = 240, CommsMinHeight = 120, CommsDefaultWidth = 340, CommsDefaultHeight = 240;

    private readonly TeamCommsLog _comms = new();
    /// <summary>Each team pane's agent, kept past its pane, for the cards' tiles.</summary>
    private readonly Dictionary<string, string> _commsAgents = new(StringComparer.Ordinal);
    private readonly Grid _commsDrawer = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _commsList = new() { Spacing = 6, Padding = new Thickness(8, 4, 8, 14) };
    private readonly ScrollViewer _commsScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly CommsOpened _commsOpened = new();
    private TextBlock _commsWho = null!;
    /// <summary>The lead's distribution and name in the header.</summary>
    private readonly Grid _commsWhoRow = new();
    /// <summary>Holds the lead's distribution before its name; empty for one on Windows.</summary>
    private readonly Border _commsHost = new() { VerticalAlignment = VerticalAlignment.Center };
    private ToggleButton _commsDetails = null!;
    private Button _commsDockRight = null!, _commsDockBottom = null!;
    private PaneSplitter _commsRightEdge = null!, _commsBottomEdge = null!;
    private Button _commsToggle = null!;
    private TextBlock? _commsToggleLabel;
    private Microsoft.UI.Xaml.Shapes.Ellipse _commsUnreadDot = null!;
    private ContentPresenter? _tabContent;
    /// <summary>The leads with lines not yet seen in the drawer; the status bar's button wears a dot while there are any.</summary>
    private readonly HashSet<string> _commsUnseen = new(StringComparer.Ordinal);
    private bool _commsForced, _commsQueued;
    /// <summary>How many times running drawing the drawer failed in WinUI (<see cref="CommsFailed"/>).</summary>
    private int _commsFailures;
    private const int CommsRetries = 3;
    private Grid? _watchRow;
    private WatchBar _watchBar = new();
    private TextBlock _watchText = null!;
    private Button _watchButton = null!;
    /// <summary>The panel width under which the status bar's button goes below its words.</summary>
    private const double WatchStackWidth = 420;

    /// <summary>Whether the lines follow the newest one, and what came in while they do not.</summary>
    private readonly CommsFollow _commsFollow = new();
    private Button _commsJump = null!;
    private Grid _commsHeader = null!;
    private TextBlock _commsTitle = null!;
    /// <summary>The panel is docked at an edge and too short to stack its strips (<see cref="CommsLayout.IsShort"/>).</summary>
    private bool _commsShort;
    /// <summary>What the lines were last drawn for; another team or tab, Show details, another filter, or the drawer opening starts at the newest line.</summary>
    private (string? Lead, TabHost? Host, bool Details, string? Child)? _commsView;
    /// <summary>
    /// Brings the newest line into view until it is there on two looks running, at most <see cref="CommsSettleTries"/> times: a
    /// ScrollViewer not laid out yet ignores ChangeView, and its extent can still grow after the first frame.
    /// </summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _commsSettle;
    private (string? Lead, TabHost? Host, bool Details, string? Child)? _commsSettleView;
    private int _commsSettleTries, _commsSettledLooks;
    private const int CommsSettleTries = 12;

    private const int CommsLinesRow = 3, CommsJumpRow = 4;
    private const double CommsHeaderHeight = 28, CommsJumpHeight = 28;

    /// <summary>The drawer, for the work area (BuildWork); laid out by LayoutComms.</summary>
    private FrameworkElement BuildCommsDrawer()
    {
        var drawer = _commsDrawer;
        drawer.Background = _theme.Panel;
        drawer.BorderBrush = _theme.PanelEdge;
        // The header, the roster strip with the filter's bar, the status bar with the pinned prompts, the lines, and Jump to latest in a row of its own,
        // so it never covers a card.
        for (var row = 0; row < 5; row++) drawer.RowDefinitions.Add(new RowDefinition { Height = row == CommsLinesRow ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        drawer.SizeChanged += (_, _) => FitCommsPinned();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(drawer, "Team Comms");
        var header = _commsHeader = new Grid { Height = CommsHeaderHeight, Padding = new Thickness(10, 0, 2, 0), BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, 0, 0, 1) };
        for (var column = 0; column < 7; column++) header.ColumnDefinitions.Add(new ColumnDefinition { Width = column == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        header.SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) FitCommsHeader(); };
        var title = _commsTitle = _theme.BodyText("Team Comms", 12, 600);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        _commsWho = _theme.Caption("");
        _commsWho.Margin = new Thickness(8, 0, 4, 0);
        var who = _commsWhoRow;
        who.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        who.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        who.Children.Add(_commsHost);
        Grid.SetColumn(_commsWho, 1); who.Children.Add(_commsWho);
        Grid.SetColumn(who, 1); header.Children.Add(who);
        _commsDetails = new ToggleButton
        {
            Content = Theme.Icon("\uE946", 12), Width = 24, Height = 22, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
            BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0), IsChecked = _preferences.TeamCommsDetails
        };
        ToolTipService.SetToolTip(_commsDetails, "Show details: each message's model and effort, its profile, turn, route and pane, and the wakes sent to the lead");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_commsDetails, "Show details");
        _commsDetails.Click += (_, _) => { _preferences.TeamCommsDetails = _commsDetails.IsChecked == true; SavePreferences(); QueueCommsRefresh(); };
        Grid.SetColumn(_commsDetails, 3); header.Children.Add(_commsDetails);
        _commsDockRight = _theme.IconButton("\uE90D", "Dock at the right", 24, 12);
        _commsDockRight.Click += (_, _) => SetCommsDock("right");
        Grid.SetColumn(_commsDockRight, 4); header.Children.Add(_commsDockRight);
        _commsDockBottom = _theme.IconButton("\uE90E", "Dock at the bottom", 24, 12);
        _commsDockBottom.Click += (_, _) => SetCommsDock("bottom");
        Grid.SetColumn(_commsDockBottom, 5); header.Children.Add(_commsDockBottom);
        var hide = _theme.IconButton("\uE711", "Hide Team Comms", 24, 10);
        hide.Click += (_, _) => SetCommsOpen(false);
        Grid.SetColumn(hide, 6); header.Children.Add(hide);
        drawer.Children.Add(header);
        var roster = BuildCommsRoster();
        Grid.SetRow(roster, 1); drawer.Children.Add(roster);
        var attention = BuildCommsAttention();
        Grid.SetRow(attention, 2); drawer.Children.Add(attention);
        _commsScroll.Content = _commsList;
        _commsScroll.ViewChanged += (_, args) => CommsScrolled(args.IsIntermediate);
        // The text wraps anew and the extent changes with the size: the end is held while it is followed.
        _commsScroll.SizeChanged += (_, _) => CommsResized();
        _commsList.SizeChanged += (_, _) => CommsResized();
        Grid.SetRow(_commsScroll, CommsLinesRow); drawer.Children.Add(_commsScroll);
        _commsJump = _theme.PrimaryButton(_commsFollow.JumpText, "Show the newest line and follow new ones");
        _commsJump.MinHeight = 22; _commsJump.Padding = new Thickness(10, 0, 10, 1); _commsJump.Sized(11);
        _commsJump.CornerRadius = new CornerRadius(11); _commsJump.Visibility = Visibility.Collapsed;
        _commsJump.HorizontalAlignment = HorizontalAlignment.Center; _commsJump.VerticalAlignment = VerticalAlignment.Center;
        _commsJump.Click += (_, _) => JumpToLatest();
        drawer.Children.Add(_commsJump);
        PlaceCommsJump();
        // The inner edge drags the size: the left edge docked right, the top edge docked at the bottom.
        _commsRightEdge = new PaneSplitter(rows: false, () => _commsDrawer.ActualWidth, size => ResizeComms(size, rows: false), _theme, line: false)
        { Reversed = true, HorizontalAlignment = HorizontalAlignment.Left };
        _commsBottomEdge = new PaneSplitter(rows: true, () => _commsDrawer.ActualHeight, size => ResizeComms(size, rows: true), _theme, line: false)
        { Reversed = true, VerticalAlignment = VerticalAlignment.Top };
        foreach (var edge in new[] { _commsRightEdge, _commsBottomEdge })
        {
            Grid.SetRowSpan(edge, 5);
            edge.Released += SaveCommsSize;
            HoldFitsWhileDragged(edge);
            edge.AddHandler(UIElement.DoubleTappedEvent, new Microsoft.UI.Xaml.Input.DoubleTappedEventHandler((_, args) =>
            {
                args.Handled = true;
                _preferences.TeamCommsWidth = CommsDefaultWidth; _preferences.TeamCommsHeight = CommsDefaultHeight;
                SavePreferences(); LayoutComms();
            }), handledEventsToo: true);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(edge, "Team Comms size: drag to resize, double-click to reset");
            drawer.Children.Add(edge);
        }
        _tabs.Loaded += (_, _) => LayoutComms();
        return drawer;
    }

    /// <summary>The status bar's Team Comms button (bottom right, beside usage limits), shown while SicTeams is on, with a dot for unseen lines.</summary>
    private FrameworkElement BuildCommsToggle()
    {
        var iconHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
        iconHost.Children.Add(Theme.Icon("\uE8F2", 13, _theme.BarInk));
        _commsUnreadDot = Theme.Dot(_theme.Accent, 6);
        _commsUnreadDot.HorizontalAlignment = HorizontalAlignment.Right; _commsUnreadDot.VerticalAlignment = VerticalAlignment.Top;
        _commsUnreadDot.Margin = new Thickness(0, -2, -3, 0); _commsUnreadDot.Visibility = Visibility.Collapsed;
        iconHost.Children.Add(_commsUnreadDot);
        _commsToggleLabel = _theme.Tertiary("Comms");
        _commsToggleLabel.Foreground = _theme.BarInk;
        _commsToggleLabel.VerticalAlignment = VerticalAlignment.Center;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(iconHost);
        row.Children.Add(_commsToggleLabel);
        _commsToggle = new Button
        {
            Content = row, MinHeight = 22, MinWidth = 0, Padding = new Thickness(6, 0, 6, 0),
            Background = _theme.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = _preferences.AllowAgentTeams ? Visibility.Visible : Visibility.Collapsed
        };
        ToolTipService.SetToolTip(_commsToggle, "Team Comms: what agents in this tab say to each other");
        _commsToggle.Click += (_, _) => SetCommsOpen(_commsDrawer.Visibility != Visibility.Visible);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_commsToggle, "Team Comms");
        return _commsToggle;
    }

    /// <summary>The status bar, under the drawer's header and roster (<see cref="WatchBar"/>); hidden until <see cref="UpdateWatchBar"/> shows it.</summary>
    private FrameworkElement BuildWatchBar()
    {
        _watchRow = new Grid
        {
            Padding = new Thickness(10, 4, 8, 4), Visibility = Visibility.Collapsed, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, 0, 0, 1)
        };
        _watchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _watchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _watchRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _watchRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _watchText = _theme.Caption("");
        _watchText.TextWrapping = TextWrapping.Wrap; _watchText.TextTrimming = TextTrimming.None;
        _watchRow.Children.Add(_watchText);
        _watchButton = _theme.PrimaryButton(HeldNotice.ResumeLead, HeldNotice.ResumeTip);
        _watchButton.Click += (_, _) => { if (ShownLead() is { } shownLead) AnswerHeld(shownLead); };
        _watchButton.MinHeight = 22; _watchButton.Padding = new Thickness(8, 0, 8, 1); _watchButton.Sized(11);
        _watchButton.VerticalAlignment = VerticalAlignment.Center;
        _watchButton.Visibility = Visibility.Collapsed;
        _watchRow.Children.Add(_watchButton);
        StackWatchButton(stacked: true);
        _watchRow.SizeChanged += (_, args) => { StackWatchButton(!_commsShort && args.NewSize.Width < WatchStackWidth); FitCommsPinned(); };
        return _watchRow;
    }

    /// <summary>The status bar's button below its words, or beside them where the panel is wide enough.</summary>
    private void StackWatchButton(bool stacked)
    {
        Grid.SetRow(_watchButton, stacked ? 1 : 0);
        Grid.SetColumn(_watchButton, stacked ? 0 : 1);
        Grid.SetColumnSpan(_watchText, stacked ? 2 : 1);
        _watchButton.Margin = stacked ? new Thickness(0, 4, 0, 2) : new Thickness(10, 0, 0, 0);
    }

    /// <summary>What a lead's sub-agents hold for it: every uncollected terminal turn counts, not only each one's newest, so an older result is never hidden by a newer turn.</summary>
    private IEnumerable<ChildPending> PendingOf(string lead) =>
        _paneTeams.Values.Where(child => child.LeadId == lead && child.Turns is not null).SelectMany(child => child.Turns!.AllPending());

    /// <summary>Draws the status bar for the shown lead, as things stand now.</summary>
    private void UpdateWatchBar()
    {
        if (_watchRow is null) return;
        _watchBar = _commsDrawer.Visibility == Visibility.Visible && ShownLead() is { } shown && PaneById(shown) is { } pane && _paneTeams.GetValueOrDefault(shown) is { LeadId: null, Equipped: true } team
            ? WatchBar.Of(team.HeldShown, pane.IsRunning && !LeadBusy(team, pane) && pane.PresenceState != PaneState.Blocked && _leadWaits.GetValueOrDefault(shown) == 0,
                TeamWake.HoldsAfterTurn(WakeFactsOf(shown, team, pane), team.WakeLedger, DateTimeOffset.UtcNow) is null, PendingOf(shown))
            : new();
        var held = _watchBar.Held;
        _watchText.Text = _watchBar.Text;
        _watchText.Foreground = held is null ? _theme.TextSecondary : _theme.Text;
        ToolTipService.SetToolTip(_watchText, held?.Text);
        _watchRow.Background = held is null ? _theme.Transparent : Tint(_theme.Accent, 0.08);
        _watchButton.Visibility = held is null ? Visibility.Collapsed : Visibility.Visible;
        if (held is not null && _watchButton.Content as string != held.Button)
        {
            _watchButton.Content = held.Button;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_watchButton, held.Button);
            ToolTipService.SetToolTip(_watchButton, held.Tip);
        }
        ArrangeCommsAttention();
    }

    private void SetCommsOpen(bool open)
    {
        _preferences.TeamCommsOpen = open;
        _commsForced = open;
        SavePreferences();
        RenderComms();
    }

    private void SetCommsDock(string dock)
    {
        _preferences.TeamCommsDock = dock;
        SavePreferences();
        RenderComms();
    }

    private void ResizeComms(double size, bool rows)
    {
        if (rows) _preferences.TeamCommsHeight = (int)Math.Round(size);
        else _preferences.TeamCommsWidth = (int)Math.Round(size);
        LayoutComms();
    }

    private void SaveCommsSize() => SavePreferences();

    /// <summary>The lead whose comms show: the focused pane's team in the tab on screen, else the first team in that tab; null for none.</summary>
    private string? ShownLead()
    {
        if (SelectedHost is not { } host) return null;
        string? LeadOf(SessionPane pane)
        {
            var id = pane.Descriptor.Id;
            return _paneTeams.GetValueOrDefault(id) switch
            {
                { LeadId: { } lead } => lead,
                { Equipped: true, DirectOn: true } => id,
                // A sub-agent its lead left behind still shows its team's lines while they are kept (MainWindow.TeamSpine.cs).
                null when _orphans.TryGetValue(id, out var orphan) && _teamMembers.Retains(orphan.LeadId) => orphan.LeadId,
                _ => _comms.Has(id) ? id : null
            };
        }
        var focused = _activePane is { } active && host.Panes.Contains(active) ? active : host.Panes.FirstOrDefault();
        return (focused is null ? null : LeadOf(focused)) ?? host.Panes.Select(LeadOf).FirstOrDefault(id => id is not null);
    }

    /// <summary>Renders the drawer once the current work is done: many changes at once render once.</summary>
    private void QueueCommsRefresh()
    {
        if (_commsQueued) return;
        _commsQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            // What leaves a queued callback never reaches Application.UnhandledException: it ends SicTerm without a word.
            try { RenderComms(); }
            catch (Exception exception) { CommsFailed(exception, retry: false); }
        });
    }

    /// <summary>
    /// Draws the drawer (<see cref="DrawComms"/>). WinUI fails an element's adding with no more than E_FAIL once an object in it that only C# made has been collected; the drawer is then drawn
    /// anew, from new elements, at most <see cref="CommsRetries"/> times running.
    /// </summary>
    private void RenderComms(long? toggled)
    {
        try
        {
            DrawComms(toggled);
            _commsFailures = 0;
        }
        catch (COMException exception) when (exception.HResult == unchecked((int)0x80004005)) { CommsFailed(exception, retry: true); }
    }

    /// <summary>Notes in the log that the drawer could not be drawn, and has it drawn again, or leaves it until the next change.</summary>
    private void CommsFailed(Exception exception, bool retry)
    {
        retry = retry && !_closing && _commsFailures < CommsRetries;
        if (retry) _commsFailures++;
        Diagnostics.Log("team comms: not drawn, " + (retry ? "trying again, " + _commsFailures + " of " + CommsRetries : "left until the next change") + Environment.NewLine + exception);
        if (retry) QueueCommsRefresh();
    }

    /// <summary>Shows or hides the drawer opposite the sidebar or opposite the tab bar, and keeps the tab content clear of it.</summary>
    private void LayoutComms()
    {
        _commsToggle.Visibility = _preferences.AllowAgentTeams ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(_commsToggle, SidebarRight ? 0 : 4);
        _commsToggle.Margin = SidebarRight ? new Thickness(0, 0, 10, 0) : new Thickness(10, 0, 0, 0);
        var lead = ShownLead();
        var shown = _preferences.AllowAgentTeams && _preferences.TeamCommsOpen && SelectedHost is not null && (lead is not null || _commsForced);
        var edge = CommsLayout.ResolveEdge(_preferences.TeamCommsDock, SidebarRight, TabsBottom);
        var side = CommsLayout.IsSide(edge);
        var area = _work.ActualHeight > 0 ? (_work.ActualWidth, _work.ActualHeight) : (double.PositiveInfinity, double.PositiveInfinity);
        var width = Math.Clamp(_preferences.TeamCommsWidth, CommsMinWidth, Math.Max(CommsMinWidth, area.Item1 - 360));
        var height = Math.Clamp(_preferences.TeamCommsHeight, CommsMinHeight, Math.Max(CommsMinHeight, area.Item2 - 200));
        var strip = TabsBottom ? BottomStripHeight : StripHeight;
        _commsDrawer.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        // Shown again, it starts at the newest line.
        if (!shown) { _commsView = null; StopCommsSettle(); }
        var isShort = !side && CommsLayout.IsShort(height);
        if (_commsShort != isShort)
        {
            _commsShort = isShort;
            PlaceCommsJump();
            PlaceCommsFilter();
            QueueCommsRefresh();
        }
        switch (edge)
        {
            case CommsEdge.Right:
                _commsDrawer.HorizontalAlignment = HorizontalAlignment.Right; _commsDrawer.VerticalAlignment = VerticalAlignment.Stretch;
                _commsDrawer.Width = width; _commsDrawer.Height = double.NaN;
                _commsDrawer.Margin = TabsBottom ? new Thickness(0, 0, 0, strip) : new Thickness(0, strip, 0, 0);
                _commsDrawer.BorderThickness = new Thickness(1, 0, 0, 0);
                _commsRightEdge.HorizontalAlignment = HorizontalAlignment.Left; _commsRightEdge.Reversed = true;
                break;
            case CommsEdge.Left:
                _commsDrawer.HorizontalAlignment = HorizontalAlignment.Left; _commsDrawer.VerticalAlignment = VerticalAlignment.Stretch;
                _commsDrawer.Width = width; _commsDrawer.Height = double.NaN;
                _commsDrawer.Margin = TabsBottom ? new Thickness(0, 0, 0, strip) : new Thickness(0, strip, 0, 0);
                _commsDrawer.BorderThickness = new Thickness(0, 0, 1, 0);
                _commsRightEdge.HorizontalAlignment = HorizontalAlignment.Right; _commsRightEdge.Reversed = false;
                break;
            case CommsEdge.Bottom:
                _commsDrawer.HorizontalAlignment = HorizontalAlignment.Stretch; _commsDrawer.VerticalAlignment = VerticalAlignment.Bottom;
                _commsDrawer.Width = double.NaN; _commsDrawer.Height = height;
                _commsDrawer.Margin = new Thickness(0);
                _commsDrawer.BorderThickness = new Thickness(0, 1, 0, 0);
                _commsBottomEdge.VerticalAlignment = VerticalAlignment.Top; _commsBottomEdge.Reversed = true;
                break;
            case CommsEdge.Top:
                _commsDrawer.HorizontalAlignment = HorizontalAlignment.Stretch; _commsDrawer.VerticalAlignment = VerticalAlignment.Top;
                _commsDrawer.Width = double.NaN; _commsDrawer.Height = height;
                _commsDrawer.Margin = new Thickness(0);
                _commsDrawer.BorderThickness = new Thickness(0, 0, 0, 1);
                _commsBottomEdge.VerticalAlignment = VerticalAlignment.Bottom; _commsBottomEdge.Reversed = false;
                break;
        }
        _commsRightEdge.Visibility = side ? Visibility.Visible : Visibility.Collapsed;
        _commsBottomEdge.Visibility = side ? Visibility.Collapsed : Visibility.Visible;
        _commsDockRight.Foreground = side ? _theme.Accent : _theme.TextSecondary;
        _commsDockBottom.Foreground = side ? _theme.TextSecondary : _theme.Accent;
        ToolTipService.SetToolTip(_commsDockRight, SidebarRight ? "Dock at the left" : "Dock at the right");
        ToolTipService.SetToolTip(_commsDockBottom, TabsBottom ? "Dock at the top" : "Dock at the bottom");
        if (_commsDockRight.Content is FontIcon sideIcon)
        {
            sideIcon.Glyph = SidebarRight ? "\uE90C" : "\uE90D";
            sideIcon.Foreground = _commsDockRight.Foreground;
        }
        if (_commsDockBottom.Content is FontIcon edgeIcon)
        {
            edgeIcon.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            edgeIcon.RenderTransform = TabsBottom ? new ScaleTransform { ScaleY = -1 } : null;
            edgeIcon.Foreground = _commsDockBottom.Foreground;
        }
        _tabContent ??= FindNamed<ContentPresenter>(_tabs, "TabContentPresenter");
        if (_tabContent is not null)
            _tabContent.Margin = !shown ? new Thickness(0) : edge switch
            {
                CommsEdge.Right => new Thickness(0, 0, width, 0),
                CommsEdge.Left => new Thickness(width, 0, 0, 0),
                CommsEdge.Bottom => new Thickness(0, 0, 0, height),
                CommsEdge.Top => new Thickness(0, height, 0, 0),
                _ => new Thickness(0)
            };
    }

    /// <summary>
    /// Lays the drawer out and fills it with the shown team's lines, oldest first. The newest line stays in view while it is
    /// followed; otherwise the line being read stays where it is. <paramref name="toggled"/> is a card just opened or closed with
    /// Show more or Show less: that card stays where it is, followed or not.
    /// </summary>
    private void DrawComms(long? toggled)
    {
        _commsQueued = false;
        LayoutComms();
        var lead = ShownLead();
        KeepCommsFilter(lead);
        UpdateWatchBar();
        if (_commsDrawer.Visibility != Visibility.Visible) { _commsRosterFocus = null; return; }
        var leadPane = lead is null ? null : PaneById(lead);
        var leadAgent = lead is null ? null : _commsAgents.GetValueOrDefault(lead) ?? leadPane?.Descriptor.AgentId;
        _commsWho.Text = leadAgent is null ? "" : TeamAgentName(leadAgent) + (leadPane is null ? "" : " in “" + leadPane.Label + "”");
        _commsHost.Child = HostBadge(Sic.Core.Hosts.HostLabels.Badge(leadPane?.Descriptor.Host ?? HostOfAgent(leadAgent)));
        if (_commsHost.Child is FrameworkElement named) named.Margin = new Thickness(8, 0, 0, 0);
        var view = (lead, SelectedHost, _preferences.TeamCommsDetails, _commsFilter?.Child);
        if (_commsView != view)
        {
            // One team's opened prompts and roster are not another's.
            if (_commsView?.Lead != lead) _commsPinnedAll = _commsRosterAll = false;
            _commsView = view;
            _commsFollow.Open();
            toggled = null;
        }
        var held = _commsFollow.Following && toggled is null ? null : CommsHeld(toggled);
        _commsList.Children.Clear();
        RenderCommsRoster(lead);
        RenderCommsTasks(lead);
        var entries = lead is null ? [] : _comms.Of(lead).Where(entry => CommsLayout.Shows(entry, _preferences.TeamCommsDetails)).ToList();
        // With a lead the feed stays empty until there is something to show.
        if (lead is null)
        {
            var empty = _theme.Caption("No agent in this tab directs others. The Direct switch in an agent's pane header lets it start sub-agents.");
            empty.TextWrapping = TextWrapping.Wrap; empty.TextTrimming = TextTrimming.None; empty.Margin = new Thickness(4, 10, 4, 0);
            _commsList.Children.Add(empty);
        }
        var latestControl = entries.Where(entry => entry.Kind is CommsKind.TakenOver or CommsKind.HandedBack).GroupBy(entry => entry.ChildId).ToDictionary(group => group.Key, group => group.Last().Id);
        var latestBlocked = entries.Where(entry => entry.Kind == CommsKind.Blocked).GroupBy(entry => entry.ChildId).ToDictionary(group => group.Key, group => group.Last().Id);
        // What a sub-agent was started with, and the model its replies named: kept with the lines, so a closed pane's cards keep them.
        var tasks = entries.Where(entry => entry.Kind == CommsKind.Task).GroupBy(entry => entry.ChildId).ToDictionary(group => group.Key, group => group.Last());
        var models = entries.Where(entry => entry is { Kind: CommsKind.Reply, Model.Length: > 0 }).GroupBy(entry => entry.ChildId).ToDictionary(group => group.Key, group => group.Last().Model);
        // A prompt still waiting is pinned above the lines, out of the scroll, so replies coming in never push it away, and whoever's
        // lines alone are shown; once answered it is a note in its place among them.
        var (waiting, lines) = CommsLayout.Feed(entries, entry => !entry.IsMessage && StillBlocked(entry, latestBlocked.GetValueOrDefault(entry.ChildId) == entry.Id), _commsFilter?.Child);
        if (lines.Count == 0 && entries.Count > 0 && _commsFilter is not null)
        {
            var none = _theme.Caption("No messages with " + _commsFilterName.Text + ".");
            none.TextWrapping = TextWrapping.Wrap; none.TextTrimming = TextTrimming.None; none.Margin = new Thickness(4, 10, 4, 0);
            _commsList.Children.Add(none);
        }
        var drawn = new List<long>();
        // What the cards are made of, until all of them are in the window: a button collected before its card is there fails the card's adding.
        var keepAlive = new List<object>();
        foreach (var entry in lines)
        {
            var latest = latestControl.GetValueOrDefault(entry.ChildId) == entry.Id || latestBlocked.GetValueOrDefault(entry.ChildId) == entry.Id;
            FrameworkElement card;
            if (entry.IsMessage)
            {
                var (metadata, warning) = CardMetadata(entry, tasks.GetValueOrDefault(entry.ChildId), models.GetValueOrDefault(entry.ChildId));
                card = MessageCard(entry, leadAgent ?? "", metadata, warning, keepAlive);
            }
            else card = NoteCard(entry, latest, keep: keepAlive);
            card.Tag = entry.Id;
            _commsList.Children.Add(card);
            drawn.Add(entry.Id);
        }
        RenderCommsPinned(waiting, keepAlive);
        GC.KeepAlive(keepAlive);
        _commsFollow.Drawn(drawn);
        if (held is { } reading) HoldComms(reading, toggled is { } closed && !_commsOpened.IsOpen(closed));
        else if (_commsFollow.Following)
        {
            _commsScroll.UpdateLayout();
            FollowCommsEnd();
        }
        ShowCommsJump();
        // Only now are they there to be seen.
        if (lead is not null) _commsUnseen.Remove(lead);
        _commsUnreadDot.Visibility = _commsUnseen.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderComms() => RenderComms(null);

    // ---- Following the newest line ----

    /// <summary>The card to hold in place through a redraw, with its top in the view: <paramref name="card"/>, else the first one in view.</summary>
    private (long Id, double Top)? CommsHeld(long? card)
    {
        foreach (var element in _commsList.Children.OfType<FrameworkElement>())
        {
            if (element.Tag is not long id || element.ActualHeight <= 0 || (card is not null && id != card)) continue;
            var top = element.TransformToVisual(_commsScroll).TransformPoint(default).Y;
            if (card is not null || top + element.ActualHeight > 0) return (id, top);
        }
        return null;
    }

    /// <summary>
    /// Puts the card held through a redraw back where it was, whatever came or went above it. One closed with Show less, whose top
    /// was scrolled out of view, is brought to the top instead of out of view.
    /// </summary>
    private void HoldComms((long Id, double Top) held, bool closed)
    {
        StopCommsSettle();
        _commsScroll.UpdateLayout();
        _commsFollow.Extent(_commsScroll.ScrollableHeight);
        var offset = _commsScroll.VerticalOffset;
        if (_commsList.Children.OfType<FrameworkElement>().FirstOrDefault(element => element.Tag is long id && id == held.Id) is { } card)
        {
            var top = card.TransformToVisual(_commsScroll).TransformPoint(default).Y;
            offset = Math.Clamp(offset + top - (closed ? Math.Max(0, held.Top) : held.Top), 0, _commsScroll.ScrollableHeight);
            if (Math.Abs(offset - _commsScroll.VerticalOffset) >= 0.5) _commsScroll.ChangeView(null, offset, null, disableAnimation: true);
        }
        _commsFollow.Moved(offset, _commsScroll.ScrollableHeight);
    }

    /// <summary>Brings the newest line into view now, and looks again until it is (<see cref="_commsSettle"/>).</summary>
    private void FollowCommsEnd()
    {
        if (_commsSettle is null)
        {
            _commsSettle = DispatcherQueue.CreateTimer();
            _commsSettle.Interval = TimeSpan.FromMilliseconds(30);
            _commsSettle.Tick += (_, _) => SettleComms();
        }
        // A redraw meanwhile starts the looks over for what it drew.
        (_commsSettleView, _commsSettleTries, _commsSettledLooks) = (_commsView, 0, 0);
        _commsFollow.Placing(_commsScroll.VerticalOffset, _commsScroll.ScrollableHeight);
        _commsScroll.ChangeView(null, _commsScroll.ScrollableHeight, null, disableAnimation: true);
        _commsSettle.Start();
    }

    private void SettleComms()
    {
        // Closed, or on another team or tab since: what is shown now does its own looks.
        if (_closing || _commsView is null || _commsView != _commsSettleView || !_commsFollow.Following) { StopCommsSettle(); return; }
        // The reader scrolled up since the last look, its event not in yet: never pulled back down.
        if (_commsFollow.Moved(_commsScroll.VerticalOffset, _commsScroll.ScrollableHeight, moving: true, placing: true)) { StopCommsSettle(); ShowCommsJump(); return; }
        var there = _commsScroll.ViewportHeight > 0 && _commsScroll.ScrollableHeight - _commsScroll.VerticalOffset <= 1;
        _commsSettledLooks = there ? _commsSettledLooks + 1 : 0;
        if (_commsSettledLooks >= 2 || ++_commsSettleTries >= CommsSettleTries) { StopCommsSettle(); return; }
        if (there) return;
        _commsScroll.UpdateLayout();
        _commsFollow.Extent(_commsScroll.ScrollableHeight);
        _commsScroll.ChangeView(null, _commsScroll.ScrollableHeight, null, disableAnimation: true);
    }

    /// <summary>Ends the looks, and holds no closed tab for them.</summary>
    private void StopCommsSettle()
    {
        _commsSettle?.Stop();
        _commsSettleView = null;
    }

    /// <summary>The view moved: a move up is the reader's (<see cref="CommsFollow.Moved"/>) and ends the looks for the newest line at once.</summary>
    private void CommsScrolled(bool moving)
    {
        if (_commsView is null) return;
        if (_commsFollow.Moved(_commsScroll.VerticalOffset, _commsScroll.ScrollableHeight, moving, placing: _commsSettle?.IsRunning == true)) StopCommsSettle();
        ShowCommsJump();
    }

    private void CommsResized()
    {
        if (_commsView is null) return;
        _commsFollow.Extent(_commsScroll.ScrollableHeight);
        if (_commsFollow.Following) FollowCommsEnd();
        else CommsScrolled(moving: false);
    }

    /// <summary>Jump to latest in its own row under the lines, or in the header of a panel without the room for one (<see cref="CommsHeaderHolds"/>): never over a card.</summary>
    private void PlaceCommsJump()
    {
        var home = CommsHeaderHolds ? _commsHeader : _commsDrawer;
        if (!home.Children.Contains(_commsJump))
        {
            (CommsHeaderHolds ? _commsDrawer : _commsHeader).Children.Remove(_commsJump);
            home.Children.Add(_commsJump);
        }
        Grid.SetRow(_commsJump, CommsHeaderHolds ? 0 : CommsJumpRow);
        Grid.SetColumn(_commsJump, CommsHeaderHolds ? 2 : 0);
        _commsJump.Margin = CommsHeaderHolds ? new Thickness(0, 0, 6, 0) : new Thickness(0, 3, 0, 3);
    }

    private void ShowCommsJump()
    {
        _commsJump.Content = _commsFollow.JumpText;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_commsJump, _commsFollow.JumpText.TrimStart('↓', ' '));
        _commsJump.Visibility = !_commsFollow.Following && _commsFollow.Away ? Visibility.Visible : Visibility.Collapsed;
        FitCommsHeader();
        FitCommsPinned();
    }

    private void JumpToLatest()
    {
        _commsFollow.Restart();
        ShowCommsJump();
        FollowCommsEnd();
    }

    // ---- Cards ----

    /// <summary>
    /// A message card's agent, model and effort (<see cref="CommsLayout.Metadata"/>): a reply's model is the one it named; a task's or a
    /// follow-up's is the sub-agent's as last read, else <paramref name="seen"/> in its replies, else the one asked for. And what of it is
    /// not as it was asked for (<see cref="CommsLayout.Warning"/>), once where it shows: the model on the reply that names it, the effort on the task.
    /// </summary>
    private (string Metadata, string? Warning) CardMetadata(CommsEntry entry, CommsEntry? task, string? seen)
    {
        var child = _paneTeams.GetValueOrDefault(entry.ChildId);
        var agent = _commsAgents.GetValueOrDefault(entry.ChildId) is { Length: > 0 } id ? TeamAgentName(id) : "";
        var read = entry.Kind == CommsKind.Reply ? entry.Model ?? seen : child?.Turns?.Model ?? seen;
        var (model, effort) = (task?.Model ?? child?.Effort?.Model ?? child?.Profile?.Model, task?.Detail ?? child?.Effort?.Label);
        return (CommsLayout.Metadata(agent, read, model, effort), CommsLayout.Warning(entry.Kind == CommsKind.Reply ? entry.Model : null, model, entry.Kind == CommsKind.Task ? entry.Detail : null));
    }

    /// <summary>What a sub-agent runs on, for its icon's and its chip's tooltip: its agent, model and effort as last known.</summary>
    private string MemberMetadata(string childId)
    {
        var child = _paneTeams.GetValueOrDefault(childId);
        var agent = _commsAgents.GetValueOrDefault(childId) ?? PaneById(childId)?.Descriptor.AgentId;
        return CommsLayout.Metadata(agent is { Length: > 0 } id ? TeamAgentName(id) : "", child?.Turns?.Model, child?.Effort?.Model ?? child?.Profile?.Model, child?.Effort?.Label);
    }

    /// <summary>
    /// A message between agents. The lead's icon is always at the left, and the arrow says which way it went: to the sub-agent, in a box
    /// of an edge alone, or back from it, filled. Under it the message in a line or two (<see cref="CommsSummary"/>), or, opened with Show
    /// more, all of it with the sub-agent's agent, model and effort. With Show details on, these and how it travelled are on every card;
    /// what is not as it was asked for is always there (<paramref name="warning"/>).
    /// </summary>
    /// <param name="keep">Takes what the card is made of, for the caller to hold until the card is in the window.</param>
    private Grid MessageCard(CommsEntry entry, string leadAgent, string metadata, string? warning, List<object>? keep = null)
    {
        keep ??= [];
        var reply = entry.Kind == CommsKind.Reply;
        var details = _preferences.TeamCommsDetails;
        var childAgent = _commsAgents.GetValueOrDefault(entry.ChildId) ?? "";
        var role = entry.Role.Length > 0 ? entry.Role : "Sub-agent";
        var card = new Grid
        {
            RowSpacing = 2, Padding = new Thickness(10, 6, 10, 7), CornerRadius = new CornerRadius(6),
            Background = reply ? _theme.Layer : _theme.Transparent, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1)
        };
        for (var row = 0; row < 4; row++) card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var line = new Grid { ColumnSpacing = 6 };
        keep.AddRange([card, line]);
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var roleWords = _theme.BodyText(role, 12, (ushort)(reply ? 600 : 400));
        var childTile = _theme.AgentTile(ToolOfAgent(childAgent), 16);
        var arrow = reply ? _theme.Caption("←") : _theme.Tertiary("→");
        if (reply) arrow.Foreground = _theme.PanelAccent;
        var route = new RouteRow { Role = roleWords, HorizontalAlignment = HorizontalAlignment.Left };
        // A sub-agent in a distribution has its name beside it; the drawer's header has the lead's.
        var (leadOn, childOn) = (HostOfAgent(leadAgent), PaneById(entry.ChildId)?.Descriptor.Host ?? HostOfAgent(childAgent));
        foreach (var part in new UIElement?[] { _theme.AgentTile(ToolOfAgent(leadAgent), 16), arrow, childTile, roleWords, HostBadge(Sic.Core.Hosts.HostLabels.Badge(childOn)) }.OfType<UIElement>()) { keep.Add(part); route.Children.Add(part); }
        keep.Add(route);
        var spoken = CommsLayout.Spoken(entry.Kind, Sic.Core.Hosts.HostLabels.Named(TeamAgentName(leadAgent), leadOn), Sic.Core.Hosts.HostLabels.Named(role, childOn));
        var when = entry.At.ToLocalTime().ToString("f");
        ToolTipService.SetToolTip(route, spoken + "\n" + when);
        ToolTipService.SetToolTip(childTile, spoken + "\n" + when + (metadata.Length > 0 ? "\n" + metadata : ""));
        line.Children.Add(route);
        var time = _theme.Tertiary(CommsLayout.FormatTime(entry.At));
        keep.Add(time);
        time.Sized(11);
        ToolTipService.SetToolTip(time, when);
        Grid.SetColumn(time, 1); line.Children.Add(time);
        if (CommsCopyButton(entry) is { } copyReply)
        {
            keep.Add(copyReply);
            // One that is off is in a place of its own.
            if (copyReply is Border { Child: { } off }) keep.Add(off);
            Grid.SetColumn(copyReply, 2); line.Children.Add(copyReply);
        }
        card.Children.Add(line);
        // In a narrow panel the role has the time's room, and the tooltip the time.
        FitTime(_commsDrawer.ActualWidth);
        card.SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) FitTime(_commsDrawer.ActualWidth); };
        void FitTime(double width) => time.Visibility = width is > 0 and < CommsLayout.TimeFrom ? Visibility.Collapsed : Visibility.Visible;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, spoken + ", " + time.Text);
        if (details && metadata.Length > 0 || warning is not null)
        {
            var about = _theme.Caption(details && metadata.Length > 0 ? metadata : warning!);
            keep.Add(about);
            about.Sized(11); about.TextWrapping = TextWrapping.Wrap; about.TextTrimming = TextTrimming.None;
            if (warning is not null) { about.Foreground = _theme.WarningInk; ToolTipService.SetToolTip(about, warning); }
            Grid.SetRow(about, 1); card.Children.Add(about);
        }
        var brief = entry.Brief ?? new CommsSummary(entry.Text.Trim(), false);
        var opened = brief.HasMore && _commsOpened.IsOpen(entry.Id);
        var body = new StackPanel { Spacing = opened ? 6 : 2, Margin = new Thickness(0, 2, 0, 0) };
        keep.Add(body);
        if (opened)
        {
            var view = new MarkdownView(_commsOpened.Document(entry), _theme, compact: true, keep: keep);
            body.Children.Add(view.Root);
            var cut = CommsLayout.CutWords(entry, view.Whole, CommsCopiesWhole(entry));
            foreach (var words in new[] { cut, details ? null : metadata })
            {
                if (words is not { Length: > 0 }) continue;
                var foot = _theme.Tertiary(words);
                keep.Add(foot);
                foot.Sized(11); foot.TextWrapping = TextWrapping.Wrap; foot.TextTrimming = TextTrimming.None;
                body.Children.Add(foot);
            }
        }
        else
        {
            var text = BriefText(brief);
            keep.Add(text);
            body.Children.Add(text);
        }
        if (brief.HasMore)
        {
            var more = new HyperlinkButton { Content = opened ? "Show less" : "Show more", Padding = new Thickness(0), MinHeight = 0 }.Sized(11);
            more.Click += (_, _) => { if (_comms.Holds(entry.Id)) _commsOpened.Toggle(entry.Id); RenderComms(entry.Id); };
            var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            keep.AddRange([more, foot]);
            foot.Children.Add(more);
            if (brief.OpenItems && !opened)
            {
                var open = _theme.Caption("· open items");
                keep.Add(open);
                open.Sized(11);
                ToolTipService.SetToolTip(open, "The reply names what is still open");
                foot.Children.Add(open);
            }
            body.Children.Add(foot);
        }
        Grid.SetRow(body, 2); card.Children.Add(body);
        if (details)
        {
            // The model is on the line under the header.
            var parts = new[] { entry.Profile, entry.Turn, entry.Via, TeamPaneName(entry.ChildId) }.Where(part => part is { Length: > 0 });
            var tags = _theme.MonoText(string.Join(" · ", parts));
            keep.Add(tags);
            tags.Sized(10.5); tags.TextWrapping = TextWrapping.Wrap; tags.TextTrimming = TextTrimming.None; tags.Foreground = _theme.TextTertiary;
            Grid.SetRow(tags, 3); card.Children.Add(tags);
        }
        return card;
    }

    /// <summary>Whether the card's Copy has the whole message: a reply's alone, while its turn keeps it.</summary>
    private bool CommsCopiesWhole(CommsEntry entry) => entry.Kind == CommsKind.Reply && WholeReply(entry) is not null;

    /// <summary>A message's summary, the verdict it opens with in that verdict's ink.</summary>
    private TextBlock BriefText(CommsSummary brief)
    {
        var text = _theme.BodyText(brief.Text.Length == 0 ? "(no text)" : brief.VerdictWords.Length == 0 ? brief.Text : "", 13);
        text.TextWrapping = TextWrapping.Wrap; text.TextTrimming = TextTrimming.None; text.IsTextSelectionEnabled = true;
        if (brief.VerdictWords.Length == 0) return text;
        text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = brief.VerdictWords, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = brief.Verdict switch { CommsVerdict.Approved => _theme.SuccessInk, CommsVerdict.Warning => _theme.WarningInk, _ => _theme.DangerInk }
        });
        text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = brief.Text[brief.VerdictWords.Length..] });
        return text;
    }

    /// <summary>
    /// The sub-agent a card is about, while it is the one of the lead whose line that is; null for any other. What a button on a card does goes by this, as it is drawn and as it is clicked: a line that was
    /// saved names the pane its file says, which may be damaged or edited, and that pane may be another lead's.
    /// </summary>
    private PaneTeam? ChildOfCard(CommsEntry entry) =>
        _comms.LeadOf(entry.Id) is { } lead && _paneTeams.GetValueOrDefault(entry.ChildId) is { LeadId: { } its } child && its == lead ? child : null;

    /// <summary>
    /// A note about a sub-agent: its prompt, its control, its end; the newest of its kind with Hand back while the user still has it.
    /// A prompt still waiting is a card of its own (<see cref="PromptCard"/>), on one line with <paramref name="oneLine"/>.
    /// What it is made of goes in <paramref name="keep"/>, as a message card's does.
    /// </summary>
    private FrameworkElement NoteCard(CommsEntry entry, bool latest, bool oneLine = false, List<object>? keep = null)
    {
        keep ??= [];
        if (StillBlocked(entry, latest)) return PromptCard(entry, oneLine, keep);
        var child = _paneTeams.GetValueOrDefault(entry.ChildId);
        var stillUser = entry.Kind == CommsKind.TakenOver && latest && ChildOfCard(entry)?.Turns is { Control: ChildControl.User } && PaneById(entry.ChildId) is not null;
        var card = new Grid { ColumnSpacing = 7, Padding = new Thickness(6, 5, 4, 5) };
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tone = entry.Kind switch
        {
            CommsKind.TakenOver => stillUser ? _theme.PanelWarning : _theme.Neutral,
            CommsKind.HandedBack or CommsKind.Joined => _theme.PanelSuccess,
            CommsKind.Quota => child?.Turns is { State: ChildState.Quota, Current: { } current } && current.Id == entry.Turn ? _theme.PanelDanger : _theme.Neutral,
            // The lead's own line: warning while its tools are still missing, success once they connected.
            CommsKind.Tools => entry.Detail == TeamToolsCheck.ConnectedDetail ? _theme.PanelSuccess : child?.Tools?.Verdict == ToolsVerdict.Missing ? _theme.PanelWarning : _theme.Neutral,
            // Danger while the turn that failed is its last.
            CommsKind.TurnEnded => child?.Turns?.Current is { Status: TurnStatus.Error } ended && ended.Id == entry.Turn ? _theme.PanelDanger : _theme.Neutral,
            // With a turn, it exited in the middle of it.
            CommsKind.Exited => entry.Turn is null ? _theme.Neutral : _theme.PanelWarning,
            // The lead's own wake line: success once taken, warning when it was not.
            CommsKind.Wake => entry.Detail == WakeDetail.Sent ? _theme.PanelSuccess : entry.Detail == WakeDetail.NotTaken ? _theme.PanelWarning : _theme.Neutral,
            _ => _theme.Neutral
        };
        var dot = Theme.Dot(tone, 6);
        dot.VerticalAlignment = VerticalAlignment.Top; dot.Margin = new Thickness(0, 6, 0, 0);
        card.Children.Add(dot);
        var kept = entry is { Kind: CommsKind.Worktree, Detail.Length: > 0 };
        var words = kept ? TeamCommsLog.WorktreeKeptLine(entry) : entry.Kind == CommsKind.TakenOver ? CommsSummary.FirstSentence(entry.Text, entry.Role.Length).First : entry.Text;
        var text = stillUser ? _theme.BodyText(words, 12) : _theme.Caption(words);
        keep.AddRange([card, dot, text]);
        text.Sized(11.5);
        // A kept worktree is one line, its folder in the tooltip and on Copy path.
        if (!kept) { text.TextWrapping = TextWrapping.Wrap; text.TextTrimming = TextTrimming.None; }
        if (words != entry.Text) ToolTipService.SetToolTip(text, entry.Text);
        Grid.SetColumn(text, 1); card.Children.Add(text);
        if (stillUser)
        {
            var action = Theme.TextButton("Hand back", "Give the sub-agent back to its lead");
            keep.Add(action);
            action.Click += (_, _) =>
            {
                if (ChildOfCard(entry) is not { } its) return;
                if (its.Turns is { Control: ChildControl.User } handed) handed.HandBack();
                if (PaneById(entry.ChildId) is { } shown) ShowTeamBadges(shown);
            };
            action.MinHeight = 22; action.Padding = new Thickness(8, 0, 8, 1); action.Sized(11);
            action.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(action, 2); card.Children.Add(action);
        }
        if (kept)
        {
            var copy = _theme.IconButton(CopyGlyph, "Copy path\n" + entry.Detail, 20, 11);
            keep.Add(copy);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(copy, "Copy path");
            copy.Click += (_, _) =>
            {
                try { ClipboardWrite.SetText(entry.Detail!); NotifyBriefly("Copied to the clipboard", entry.Detail!); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError("Not copied: " + exception.Message); }
            };
            Grid.SetColumn(copy, 2); card.Children.Add(copy);
        }
        var time = NoteTime(entry);
        keep.Add(time);
        Grid.SetColumn(time, 3); card.Children.Add(time);
        return card;
    }

    /// <summary>
    /// A prompt still waiting. It is the user's to answer, not a word between agents, so its card stands apart from theirs: tinted
    /// and edged in the theme's danger, heavier at the left, with a Waiting on badge with the user's name and a filled Go to pane
    /// over the prompt; with <paramref name="oneLine"/>, for a short panel, all on one line.
    /// </summary>
    private Border PromptCard(CommsEntry entry, bool oneLine, List<object> keep)
    {
        var label = _theme.BodyText(TeamCommsLog.WaitingLabel(_preferences.TeamUserName), 11, 600);
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        var badge = new Border
        {
            Child = label, Background = Tint(_theme.PanelDanger, 0.2), BorderBrush = _theme.PanelDanger, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 0, 5, 1), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
        };
        var text = _theme.BodyText(entry.Text, 12);
        text.Sized(11.5);
        var action = _theme.PrimaryButton("Go to pane", "Show the sub-agent's pane; only the user answers its prompt");
        action.VerticalAlignment = VerticalAlignment.Center;
        action.Click += (_, _) => { if (ChildOfCard(entry) is not null && PaneById(entry.ChildId) is { } target) GoToPane(target); };
        var time = NoteTime(entry);
        keep.AddRange([label, badge, text, action, time]);
        FrameworkElement content;
        if (oneLine)
        {
            action.MinHeight = 22; action.Padding = new Thickness(8, 0, 8, 1); action.Sized(11);
            text.TextWrapping = TextWrapping.NoWrap; text.TextTrimming = TextTrimming.CharacterEllipsis; text.VerticalAlignment = VerticalAlignment.Center;
            ToolTipService.SetToolTip(text, entry.Text);
            time.VerticalAlignment = VerticalAlignment.Center;
            var line = Line(2, Theme.Dot(_theme.PanelDanger, 6), badge, text, action, time);
            line.Padding = new Thickness(6, 0, 4, 0);
            content = line;
        }
        else
        {
            action.MinHeight = 24; action.Padding = new Thickness(10, 2, 10, 3); action.Sized(11.5);
            text.TextWrapping = TextWrapping.Wrap; text.TextTrimming = TextTrimming.None;
            var rows = new StackPanel { Spacing = 3, Padding = new Thickness(7, 5, 6, 5) };
            keep.Add(rows);
            rows.Children.Add(Line(0, badge, action));
            rows.Children.Add(Line(0, text, time));
            content = rows;
        }
        return new Border
        {
            Child = content, Background = Tint(_theme.PanelDanger, 0.1), BorderBrush = _theme.PanelDanger, BorderThickness = new Thickness(3, 1, 1, 1),
            CornerRadius = new CornerRadius(6), Margin = oneLine ? new Thickness(0) : new Thickness(0, 2, 0, 2)
        };

        // The parts side by side, the one at wide taking the room the others leave.
        Grid Line(int wide, params FrameworkElement[] parts)
        {
            var line = new Grid { ColumnSpacing = 7 };
            keep.Add(line);
            for (var i = 0; i < parts.Length; i++)
            {
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = i == wide ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
                Grid.SetColumn(parts[i], i); line.Children.Add(parts[i]);
            }
            return line;
        }
    }

    /// <summary>When a note was made, for its right end, with the whole date in its tooltip.</summary>
    private TextBlock NoteTime(CommsEntry entry)
    {
        var time = _theme.Tertiary(CommsLayout.FormatTime(entry.At));
        time.Sized(11); time.VerticalAlignment = VerticalAlignment.Top; time.Margin = new Thickness(0, 1, 0, 0);
        ToolTipService.SetToolTip(time, entry.At.ToLocalTime().ToString("f"));
        return time;
    }

    /// <summary><paramref name="brush"/>'s color at <paramref name="opacity"/>, for a card's tint or edge.</summary>
    private static Microsoft.UI.Xaml.Media.SolidColorBrush Tint(Microsoft.UI.Xaml.Media.SolidColorBrush brush, double opacity) => new(Theme.WithAlpha(brush.Color, opacity));

    /// <summary>
    /// A sub-agent waits on a prompt only the user answers, or stopped at its usage limit: while SicTerm is not in front (another window active, minimized, in the
    /// tray), a Windows notification names it, its role, its lead and its folder; a click brings SicTerm back on that pane. Windows'
    /// own Do not disturb holds it back, and so does Settings → SicTeams → Notify when a sub-agent waits.
    /// </summary>
    private void NotifyBlocked(string childId, CommsEntry entry)
    {
        if (!_preferences.TeamNotifications || WindowInView || _tray is null || PaneById(childId) is not { } pane) return;
        var agent = TeamAgentName(pane.Descriptor.AgentId);
        var lead = _paneTeams.GetValueOrDefault(childId)?.LeadId is { } leadId && PaneById(leadId) is { } leadPane
            ? TeamAgentName(leadPane.Descriptor.AgentId) + " in “" + leadPane.Label + "”" : "its lead";
        var quota = entry.Kind == CommsKind.Quota;
        var title = agent + " · " + (quota ? entry.Text : entry.Role + " waits on " + TeamCommsLog.PromptWords(entry.Detail));
        var text = "Sub-agent of " + lead + ".\n" + (SeparateCopies.Label(pane.Descriptor.WorkingDirectory) ?? Paths.Leaf(pane.Descriptor.WorkingDirectory) + " · " + pane.Descriptor.WorkingDirectory)
            + (quota ? "\nIts lead's turn with it is over." : "\nOnly the user answers it.");
        var shown = _tray.Notify(title, text, () => DispatcherQueue.TryEnqueue(() =>
        {
            ShowFromTray();
            if (PaneById(childId) is { } target) GoToPane(target);
        }));
        Diagnostics.Log($"teams: notification for {childId} {(quota ? "at its usage limit" : "waiting on " + (entry.Detail ?? "a prompt"))}: {(shown ? "shown" : "not taken")}");
    }

    /// <summary>What the team's cards, questions and notifications call an agent: its definition's name (a second definition of one tool keeps its own), else the built-in name.</summary>
    private string TeamAgentName(string agentId) => _preferences.Agents.FirstOrDefault(agent => agent.Id == agentId) is { Name.Length: > 0 } definition ? definition.Name : Theme.AgentName(agentId);

    /// <summary>What the rest of the window calls an agent (<see cref="Theme.AgentName(string, IEnumerable{AgentDefinition})"/>).</summary>
    private string AgentName(string agentId) => Theme.AgentName(agentId, _preferences.Agents);

    /// <summary>Shows a pane's tab and gives the pane the keyboard: for a pane the user named.</summary>
    private void GoToPane(SessionPane pane)
    {
        if (HostOf(pane) is not { } host) return;
        ShowHost(host);
        ChoosePane(pane);
        pane.FocusInput(named: true);
    }

    /// <summary>
    /// Shows the tab of a pane that SicTerm picked for what the user named (a folder, a pinned tab). The pane has the keyboard as after
    /// <see cref="GoToPane"/>, but a sub-agent the user has not chosen passes it on (<see cref="KeyboardFor"/>), the zoom with it.
    /// The user chose neither the pane nor its tab: one that waits for them since a close waits on, and so does one that is only passed through or left.
    /// </summary>
    /// <param name="focus">False to leave the keyboard to the tab's own showing where the tab has no sub-agent.</param>
    private void ShowPickedPane(SessionPane pane, bool focus = true)
    {
        if (HostOf(pane) is not { } host) return;
        using var moving = MovingTabs();
        ShowHost(host);
        SetActivePane(KeyboardFor(pane).Pane, by: PaneTurn.Picked);
        if (focus || HasSubAgent(host)) pane.FocusInput(named: true);
    }

    /// <summary>A line was added: drawn if its team shows, else marked unseen on the status bar's button. One that is not shown is no news.</summary>
    private void OnCommsAdded(string lead, CommsEntry entry)
    {
        if (!CommsLayout.Shows(entry, _preferences.TeamCommsDetails)) return;
        if (_commsDrawer.Visibility != Visibility.Visible || ShownLead() != lead)
        {
            _commsUnseen.Add(lead);
            _commsUnreadDot.Visibility = Visibility.Visible;
        }
        QueueCommsRefresh();
    }
}
