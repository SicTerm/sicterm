using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// Team Comms: what a lead and its sub-agents say to each other, as cards, in a drawer docked right of the panes or under them
/// (Sic.Core.Teams.TeamCommsLog keeps it, in memory). It shows the team of the tab on screen, the focused pane's when it has one,
/// while Settings → SicTeams → Let agents direct other panes is on and an agent in the tab directs others; the status bar's Team
/// Comms button hides it and shows it again, also for a tab without a team. The drawer lies below the tab strip, in the room the
/// tab content gives up (the TabView's content presenter keeps clear of it), and its inner edge drags its size.
/// </summary>
internal sealed partial class MainWindow
{
    private const int CommsMinWidth = 240, CommsMinHeight = 120, CommsDefaultWidth = 340, CommsDefaultHeight = 240;
    private const int CommsShownText = 1500;

    private readonly TeamCommsLog _comms = new();
    /// <summary>Each team pane's agent, kept past its pane, for the cards' tiles.</summary>
    private readonly Dictionary<string, string> _commsAgents = new(StringComparer.Ordinal);
    private readonly Grid _commsDrawer = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _commsList = new() { Spacing = 2, Padding = new Thickness(8, 4, 8, 14) };
    private readonly ScrollViewer _commsScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly HashSet<long> _commsExpanded = [];
    private TextBlock _commsWho = null!;
    private ToggleButton _commsDetails = null!;
    private Button _commsDockRight = null!, _commsDockBottom = null!;
    private PaneSplitter _commsRightEdge = null!, _commsBottomEdge = null!;
    private Button _commsToggle = null!;
    private Microsoft.UI.Xaml.Shapes.Ellipse _commsUnreadDot = null!;
    private ContentPresenter? _tabContent;
    /// <summary>The leads with lines not yet seen in the drawer; the status bar's button wears a dot while there are any.</summary>
    private readonly HashSet<string> _commsUnseen = new(StringComparer.Ordinal);
    private bool _commsForced, _commsQueued;
    private Grid? _resumeBar;
    private TextBlock _resumeText = null!;

    /// <summary>The drawer, for the work area (BuildWork); laid out by LayoutComms.</summary>
    private FrameworkElement BuildCommsDrawer()
    {
        var drawer = _commsDrawer;
        drawer.Background = _theme.Panel;
        drawer.BorderBrush = _theme.PanelEdge;
        drawer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        drawer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        drawer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        drawer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(drawer, "Team Comms");
        var header = new Grid { Height = 28, Padding = new Thickness(10, 0, 2, 0), BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, 0, 0, 1) };
        for (var column = 0; column < 5; column++) header.ColumnDefinitions.Add(new ColumnDefinition { Width = column == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var title = _theme.BodyText("Team Comms", 12, 600);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        _commsWho = _theme.Caption("");
        _commsWho.Margin = new Thickness(8, 0, 4, 0);
        Grid.SetColumn(_commsWho, 1); header.Children.Add(_commsWho);
        _commsDockRight = _theme.IconButton("\uE90D", "Dock at the right", 24, 12);
        _commsDockRight.Click += (_, _) => SetCommsDock("right");
        Grid.SetColumn(_commsDockRight, 2); header.Children.Add(_commsDockRight);
        _commsDockBottom = _theme.IconButton("\uE90E", "Dock at the bottom", 24, 12);
        _commsDockBottom.Click += (_, _) => SetCommsDock("bottom");
        Grid.SetColumn(_commsDockBottom, 3); header.Children.Add(_commsDockBottom);
        var hide = _theme.IconButton("\uE711", "Hide Team Comms", 24, 10);
        hide.Click += (_, _) => SetCommsOpen(false);
        Grid.SetColumn(hide, 4); header.Children.Add(hide);
        drawer.Children.Add(header);
        var resumeBar = BuildResumeWatch();
        Grid.SetRow(resumeBar, 1); drawer.Children.Add(resumeBar);
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Padding = new Thickness(10, 4, 8, 2) };
        _commsDetails = new ToggleButton
        {
            Content = "Protocol details", FontSize = 11, Padding = new Thickness(8, 1, 8, 2), MinHeight = 22, MinWidth = 0,
            IsChecked = _preferences.TeamCommsDetails
        };
        ToolTipService.SetToolTip(_commsDetails, "How each message travelled: the profile, the turn, a Stop hook or the transcript, the model");
        _commsDetails.Click += (_, _) => { _preferences.TeamCommsDetails = _commsDetails.IsChecked == true; SavePreferences(); QueueCommsRefresh(); };
        bar.Children.Add(_commsDetails);
        Grid.SetRow(bar, 2); drawer.Children.Add(bar);
        _commsScroll.Content = _commsList;
        Grid.SetRow(_commsScroll, 3); drawer.Children.Add(_commsScroll);
        // The inner edge drags the size: the left edge docked right, the top edge docked at the bottom.
        _commsRightEdge = new PaneSplitter(rows: false, () => _commsDrawer.ActualWidth, size => ResizeComms(size, rows: false), _theme, line: false)
        { Reversed = true, HorizontalAlignment = HorizontalAlignment.Left };
        _commsBottomEdge = new PaneSplitter(rows: true, () => _commsDrawer.ActualHeight, size => ResizeComms(size, rows: true), _theme, line: false)
        { Reversed = true, VerticalAlignment = VerticalAlignment.Top };
        foreach (var edge in new[] { _commsRightEdge, _commsBottomEdge })
        {
            Grid.SetRowSpan(edge, 4);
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

    /// <summary>The status bar's Team Comms button, shown while agents may direct others, with a dot for lines not yet seen.</summary>
    private FrameworkElement BuildCommsToggle()
    {
        var content = new Grid();
        content.Children.Add(Theme.Icon("\uE8F2", 13, _theme.BarInk));
        _commsUnreadDot = Theme.Dot(_theme.Accent, 6);
        _commsUnreadDot.HorizontalAlignment = HorizontalAlignment.Right; _commsUnreadDot.VerticalAlignment = VerticalAlignment.Top;
        _commsUnreadDot.Margin = new Thickness(0, -2, -3, 0); _commsUnreadDot.Visibility = Visibility.Collapsed;
        content.Children.Add(_commsUnreadDot);
        _commsToggle = _theme.MarkButton(content, "Team Comms: what agents in this tab say to each other", 24);
        _commsToggle.Height = 22;
        _commsToggle.Visibility = _preferences.AllowAgentTeams ? Visibility.Visible : Visibility.Collapsed;
        _commsToggle.Click += (_, _) => SetCommsOpen(_commsDrawer.Visibility != Visibility.Visible);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_commsToggle, "Team Comms");
        return _commsToggle;
    }

    /// <summary>The Resume watch bar, at the drawer's top under its header; hidden until <see cref="UpdateResumeWatch"/> shows it.</summary>
    private FrameworkElement BuildResumeWatch()
    {
        _resumeBar = new Grid
        {
            ColumnSpacing = 8, Padding = new Thickness(10, 4, 8, 4), Visibility = Visibility.Collapsed,
            Background = Tint(_theme.Accent, 0.08), BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, 0, 0, 1)
        };
        _resumeBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _resumeBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _resumeText = _theme.Caption("");
        _resumeText.VerticalAlignment = VerticalAlignment.Center;
        _resumeBar.Children.Add(_resumeText);
        var resume = _theme.PrimaryButton("Resume watch", ResumeWatch.Tooltip);
        resume.MinHeight = 22; resume.Height = 22; resume.Padding = new Thickness(8, 0, 8, 1); resume.FontSize = 11;
        resume.VerticalAlignment = VerticalAlignment.Center;
        resume.Click += async (_, _) => await ResumeWatchAsync();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(resume, "Resume watch");
        Grid.SetColumn(resume, 1); _resumeBar.Children.Add(resume);
        return _resumeBar;
    }

    /// <summary>The shown team's lead, when the Resume watch bar should show for it, with what its sub-agents hold.</summary>
    private (SessionPane Lead, PaneTeam Team, ResumeWatchCount Count)? ResumeWatchFor(string? lead)
    {
        if (lead is null || PaneById(lead) is not { } pane || _paneTeams.GetValueOrDefault(lead) is not { LeadId: null } team) return null;
        var count = ResumeWatchCount.Of(_paneTeams.Values.Where(child => child.LeadId == lead && child.Turns is not null).Select(child => child.Turns!.Pending));
        return ResumeWatch.Shows(pane.IsRunning, pane.PresenceState, _leadWaits.GetValueOrDefault(lead), count) ? (pane, team, count) : null;
    }

    /// <summary>Shows the Resume watch bar while the shown lead sits idle, with no wait in flight, and its sub-agents still hold work for it.</summary>
    private void UpdateResumeWatch()
    {
        if (_resumeBar is null) return;
        var watch = _commsDrawer.Visibility == Visibility.Visible ? ResumeWatchFor(ShownLead()) : null;
        _resumeBar.Visibility = watch is null ? Visibility.Collapsed : Visibility.Visible;
        if (watch is { Count: var count }) _resumeText.Text = "Not watching · " + count.Summary;
    }

    /// <summary>
    /// Resume watch, on the user's click only: types <see cref="ResumeWatch.Line"/> into the lead's pane, then Enter after a pause,
    /// as a send to a sub-agent is typed; if the lead began working, or a wait, meanwhile, the line is cleared instead.
    /// </summary>
    private async Task ResumeWatchAsync()
    {
        var lead = ShownLead();
        if (ResumeWatchFor(lead) is not { Lead: var pane, Team: var team } || pane.Terminal is not { } terminal) { UpdateResumeWatch(); return; }
        _resumeBar!.Visibility = Visibility.Collapsed;
        await terminal.WriteAsync(ResumeWatch.Line);
        await Task.Delay(AgentExit.EnterPause);
        if (ResumeWatchFor(lead) is null)
        {
            if (pane.IsRunning) await terminal.WriteAsync(AgentExit.For(team.Tool)?.ClearLine ?? "\u0005\u0015");
            Diagnostics.Log($"teams: Resume watch for {lead} withdrawn, the lead's state changed");
        }
        else
        {
            await terminal.WriteAsync("\r");
            Diagnostics.Log($"teams: Resume watch typed into {lead}");
        }
        UpdateResumeWatch();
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

    private bool CommsRight => _preferences.TeamCommsDock != "bottom";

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
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RenderComms);
    }

    /// <summary>Shows or hides the drawer where its dock says, and keeps the tab content clear of it.</summary>
    private void LayoutComms()
    {
        _commsToggle.Visibility = _preferences.AllowAgentTeams ? Visibility.Visible : Visibility.Collapsed;
        var lead = ShownLead();
        var shown = _preferences.AllowAgentTeams && _preferences.TeamCommsOpen && SelectedHost is not null && (lead is not null || _commsForced);
        var right = CommsRight;
        var area = _work.ActualHeight > 0 ? (_work.ActualWidth, _work.ActualHeight) : (double.PositiveInfinity, double.PositiveInfinity);
        var width = Math.Clamp(_preferences.TeamCommsWidth, CommsMinWidth, Math.Max(CommsMinWidth, area.Item1 - 360));
        var height = Math.Clamp(_preferences.TeamCommsHeight, CommsMinHeight, Math.Max(CommsMinHeight, area.Item2 - 200));
        var strip = TabsBottom ? BottomStripHeight : StripHeight;
        _commsDrawer.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (right)
        {
            _commsDrawer.HorizontalAlignment = HorizontalAlignment.Right; _commsDrawer.VerticalAlignment = VerticalAlignment.Stretch;
            _commsDrawer.Width = width; _commsDrawer.Height = double.NaN;
            _commsDrawer.Margin = TabsBottom ? new Thickness(0, 0, 0, strip) : new Thickness(0, strip, 0, 0);
            _commsDrawer.BorderThickness = new Thickness(1, 0, 0, 0);
        }
        else
        {
            _commsDrawer.HorizontalAlignment = HorizontalAlignment.Stretch; _commsDrawer.VerticalAlignment = VerticalAlignment.Bottom;
            _commsDrawer.Width = double.NaN; _commsDrawer.Height = height;
            _commsDrawer.Margin = TabsBottom ? new Thickness(0, 0, 0, strip) : new Thickness(0);
            _commsDrawer.BorderThickness = new Thickness(0, 1, 0, 0);
        }
        _commsRightEdge.Visibility = right ? Visibility.Visible : Visibility.Collapsed;
        _commsBottomEdge.Visibility = right ? Visibility.Collapsed : Visibility.Visible;
        _commsDockRight.Foreground = right ? _theme.Accent : _theme.TextSecondary;
        _commsDockBottom.Foreground = right ? _theme.TextSecondary : _theme.Accent;
        if (_commsDockRight.Content is FontIcon rightIcon) rightIcon.Foreground = _commsDockRight.Foreground;
        if (_commsDockBottom.Content is FontIcon bottomIcon) bottomIcon.Foreground = _commsDockBottom.Foreground;
        _tabContent ??= FindNamed<ContentPresenter>(_tabs, "TabContentPresenter");
        if (_tabContent is not null)
            _tabContent.Margin = !shown ? new Thickness(0) : right ? new Thickness(0, 0, width, 0) : new Thickness(0, 0, 0, height);
    }

    /// <summary>Lays the drawer out and fills it with the shown team's lines.</summary>
    private void RenderComms()
    {
        _commsQueued = false;
        LayoutComms();
        var lead = ShownLead();
        UpdateResumeWatch();
        if (_commsDrawer.Visibility != Visibility.Visible) return;
        if (lead is not null) _commsUnseen.Remove(lead);
        _commsUnreadDot.Visibility = _commsUnseen.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var leadPane = lead is null ? null : PaneById(lead);
        var leadAgent = lead is null ? null : _commsAgents.GetValueOrDefault(lead) ?? leadPane?.Descriptor.AgentId;
        var children = lead is null ? 0 : _paneTeams.Count(entry => entry.Value.LeadId == lead);
        _commsWho.Text = leadAgent is null ? "" : TeamAgentName(leadAgent) + (leadPane is null ? "" : " in “" + leadPane.Label + "”") + (children > 0 ? " + " + children : "");
        var atEnd = _commsScroll.ScrollableHeight - _commsScroll.VerticalOffset < 24;
        _commsList.Children.Clear();
        var entries = lead is null ? [] : _comms.Of(lead);
        if (entries.Count == 0)
        {
            var empty = _theme.Caption(lead is null
                ? "No agent in this tab directs others. The Direct switch in an agent's pane header lets it start sub-agents."
                : TeamAgentName(leadAgent ?? "") + " may direct sub-agents. What it sends them, and what they answer, shows here.");
            empty.TextWrapping = TextWrapping.Wrap; empty.TextTrimming = TextTrimming.None; empty.Margin = new Thickness(4, 10, 4, 0);
            _commsList.Children.Add(empty);
        }
        var latestControl = entries.Where(entry => entry.Kind is CommsKind.TakenOver or CommsKind.HandedBack).GroupBy(entry => entry.ChildId).ToDictionary(group => group.Key, group => group.Last().Id);
        var latestBlocked = entries.Where(entry => entry.Kind == CommsKind.Blocked).GroupBy(entry => entry.ChildId).ToDictionary(group => group.Key, group => group.Last().Id);
        foreach (var entry in entries)
            _commsList.Children.Add(entry.IsMessage ? MessageCard(entry, leadAgent ?? "") : NoteCard(entry, latestControl.GetValueOrDefault(entry.ChildId) == entry.Id || latestBlocked.GetValueOrDefault(entry.ChildId) == entry.Id));
        if (atEnd)
        {
            _commsScroll.UpdateLayout();
            _commsScroll.ChangeView(null, _commsScroll.ScrollableHeight, null, disableAnimation: true);
        }
    }

    /// <summary>A message between agents: who to whom, when, the text, and how it travelled when Protocol details is on.</summary>
    private Grid MessageCard(CommsEntry entry, string leadAgent)
    {
        var fromLead = entry.Kind != CommsKind.Reply;
        var childAgent = _commsAgents.GetValueOrDefault(entry.ChildId) ?? "";
        var card = new Grid { ColumnSpacing = 8, RowSpacing = 2, Padding = new Thickness(4, 7, 4, 7), CornerRadius = new CornerRadius(6) };
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var row = 0; row < 3; row++) card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var tile = _theme.AgentTile(TeamToolOf(fromLead ? leadAgent : childAgent), 20);
        tile.VerticalAlignment = VerticalAlignment.Top; tile.Margin = new Thickness(0, 1, 0, 0);
        Grid.SetRowSpan(tile, 3); card.Children.Add(tile);
        var line = new Grid { ColumnSpacing = 5 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var leadName = TeamAgentName(leadAgent);
        var from = _theme.BodyText(fromLead ? leadName : entry.Role, 12, 600);
        line.Children.Add(from);
        var to = _theme.Caption("→ " + (fromLead ? entry.Role : leadName) + (entry.Kind == CommsKind.Task ? " · task" : ""));
        Grid.SetColumn(to, 1); line.Children.Add(to);
        var time = _theme.Tertiary(entry.At.ToLocalTime().ToString("HH:mm"));
        time.FontSize = 11;
        ToolTipService.SetToolTip(time, entry.At.ToLocalTime().ToString("f"));
        Grid.SetColumn(time, 2); line.Children.Add(time);
        Grid.SetColumn(line, 1); card.Children.Add(line);
        var full = entry.Text.Trim();
        var cut = full.Length > CommsShownText && !_commsExpanded.Contains(entry.Id);
        var text = _theme.BodyText(full.Length == 0 ? "(no text)" : cut ? full[..CommsShownText] + "…" : full, 13);
        text.TextWrapping = TextWrapping.Wrap; text.TextTrimming = TextTrimming.None; text.IsTextSelectionEnabled = true;
        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(text);
        if (full.Length > CommsShownText)
        {
            var more = new HyperlinkButton { Content = cut ? "Show all" : "Show less", FontSize = 11, Padding = new Thickness(0), MinHeight = 0 };
            more.Click += (_, _) => { if (!_commsExpanded.Remove(entry.Id)) _commsExpanded.Add(entry.Id); RenderComms(); };
            body.Children.Add(more);
        }
        Grid.SetRow(body, 1); Grid.SetColumn(body, 1); card.Children.Add(body);
        if (_preferences.TeamCommsDetails)
        {
            var parts = new[] { entry.Profile, entry.Turn, entry.Via, entry.Model, TeamIds.Pane(entry.ChildId) }.Where(part => part is { Length: > 0 });
            var tags = _theme.MonoText(string.Join(" · ", parts));
            tags.FontSize = 10.5; tags.TextWrapping = TextWrapping.Wrap; tags.TextTrimming = TextTrimming.None; tags.Foreground = _theme.TextTertiary;
            Grid.SetRow(tags, 2); Grid.SetColumn(tags, 1); card.Children.Add(tags);
        }
        return card;
    }

    /// <summary>
    /// A note about a sub-agent: its prompt, its control, its end; the newest of its kind with Go to pane while it still waits, and
    /// Hand back while the user still has it. A prompt still waiting is the user's to answer, not a word between agents, so its card
    /// stands apart from theirs: tinted and edged in the theme's danger, under a Waiting on badge with the user's name.
    /// </summary>
    private FrameworkElement NoteCard(CommsEntry entry, bool latest)
    {
        var child = _paneTeams.GetValueOrDefault(entry.ChildId);
        var pane = PaneById(entry.ChildId);
        var stillBlocked = entry.Kind == CommsKind.Blocked && latest && child?.Turns is { } turns && turns.State == ChildState.Blocked && turns.Current?.Id == entry.Turn && pane is not null;
        var stillUser = entry.Kind == CommsKind.TakenOver && latest && child?.Turns is { Control: ChildControl.User } && pane is not null;
        var card = new Grid { ColumnSpacing = 7, Padding = new Thickness(6, 5, 4, 5) };
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tone = entry.Kind switch
        {
            CommsKind.Blocked => stillBlocked ? _theme.DangerDot : _theme.Neutral,
            CommsKind.TakenOver => stillUser ? _theme.WarningDot : _theme.Neutral,
            CommsKind.HandedBack => _theme.SuccessDot,
            _ => _theme.Neutral
        };
        var dot = Theme.Dot(tone, 6);
        dot.VerticalAlignment = VerticalAlignment.Top; dot.Margin = new Thickness(0, 6, 0, 0);
        card.Children.Add(dot);
        var text = stillBlocked || stillUser ? _theme.BodyText(entry.Text, 12) : _theme.Caption(entry.Text);
        text.FontSize = 11.5; text.TextWrapping = TextWrapping.Wrap; text.TextTrimming = TextTrimming.None;
        if (stillBlocked)
        {
            var words = new StackPanel { Spacing = 3 };
            var label = _theme.BodyText(TeamCommsLog.WaitingLabel(_preferences.TeamUserName), 11, 600);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            words.Children.Add(new Border
            {
                Child = label, Background = Tint(_theme.DangerDot, 0.2), BorderBrush = _theme.DangerDot, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 0, 5, 1), HorizontalAlignment = HorizontalAlignment.Left
            });
            words.Children.Add(text);
            Grid.SetColumn(words, 1); card.Children.Add(words);
        }
        else { Grid.SetColumn(text, 1); card.Children.Add(text); }
        Button? action = null;
        if (stillBlocked)
        {
            action = Theme.TextButton("Go to pane", "Show the sub-agent's pane; only the user answers its prompt");
            action.Click += (_, _) => { if (PaneById(entry.ChildId) is { } target) GoToPane(target); };
        }
        else if (stillUser)
        {
            action = Theme.TextButton("Hand back", "Give the sub-agent back to its lead");
            action.Click += (_, _) =>
            {
                if (_paneTeams.GetValueOrDefault(entry.ChildId) is { Turns: { Control: ChildControl.User } handed }) handed.HandBack();
                if (PaneById(entry.ChildId) is { } shown) ShowTeamBadges(shown);
            };
        }
        if (action is not null)
        {
            action.MinHeight = 22; action.Height = 22; action.Padding = new Thickness(8, 0, 8, 1); action.FontSize = 11;
            action.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(action, 2); card.Children.Add(action);
        }
        var time = _theme.Tertiary(entry.At.ToLocalTime().ToString("HH:mm"));
        time.FontSize = 11; time.VerticalAlignment = VerticalAlignment.Top; time.Margin = new Thickness(0, 1, 0, 0);
        Grid.SetColumn(time, 3); card.Children.Add(time);
        if (!stillBlocked) return card;
        return new Border
        {
            Child = card, Background = Tint(_theme.DangerDot, 0.1), BorderBrush = Tint(_theme.DangerDot, 0.7), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 2, 0, 2)
        };
    }

    /// <summary><paramref name="brush"/>'s color at <paramref name="opacity"/>, for a card's tint or edge.</summary>
    private static Microsoft.UI.Xaml.Media.SolidColorBrush Tint(Microsoft.UI.Xaml.Media.SolidColorBrush brush, double opacity) => new(Theme.WithAlpha(brush.Color, opacity));

    /// <summary>
    /// A sub-agent waits on a prompt only the user answers: while SicTerm is not in front (another window active, minimized, in the
    /// tray), a Windows notification names it, its role, its lead and its folder; a click brings SicTerm back on that pane. Windows'
    /// own Do not disturb holds it back, and so does Settings → SicTeams → Notify when a sub-agent waits.
    /// </summary>
    private void NotifyBlocked(string childId, CommsEntry entry)
    {
        if (!_preferences.TeamNotifications || WindowInView || _tray is null || PaneById(childId) is not { } pane) return;
        var agent = TeamAgentName(pane.Descriptor.AgentId);
        var lead = _paneTeams.GetValueOrDefault(childId)?.LeadId is { } leadId && PaneById(leadId) is { } leadPane
            ? TeamAgentName(leadPane.Descriptor.AgentId) + " in “" + leadPane.Label + "”" : "its lead";
        var title = agent + " · " + entry.Role + " waits on " + TeamCommsLog.PromptWords(entry.Detail);
        var text = "Sub-agent of " + lead + ".\n" + Paths.Leaf(pane.Descriptor.WorkingDirectory) + " · " + pane.Descriptor.WorkingDirectory + "\nOnly the user answers it.";
        var shown = _tray.Notify(title, text, () => DispatcherQueue.TryEnqueue(() =>
        {
            ShowFromTray();
            if (PaneById(childId) is { } target) GoToPane(target);
        }));
        Diagnostics.Log($"teams: notification for {childId} waiting on {entry.Detail ?? "a prompt"}: {(shown ? "shown" : "not taken")}");
    }

    /// <summary>What the team's cards, questions and notifications call an agent: its definition's name (a second definition of one tool keeps its own), else the built-in name.</summary>
    private string TeamAgentName(string agentId) => _preferences.Agents.FirstOrDefault(agent => agent.Id == agentId) is { Name.Length: > 0 } definition ? definition.Name : Theme.AgentName(agentId);

    /// <summary>The tool an agent id runs, for its tile: a definition's Tool, else the id itself.</summary>
    private string TeamToolOf(string agentId) => _preferences.Agents.FirstOrDefault(agent => agent.Id == agentId)?.ToolId ?? agentId;

    /// <summary>Shows a pane's tab and gives the pane the keyboard.</summary>
    private void GoToPane(SessionPane pane)
    {
        if (HostOf(pane) is not { } host) return;
        ShowHost(host);
        SetActivePane(pane);
        pane.FocusInput();
    }

    /// <summary>A line was added: drawn if its team shows, else marked unseen on the status bar's button.</summary>
    private void OnCommsAdded(string lead, CommsEntry entry)
    {
        if (_commsDrawer.Visibility != Visibility.Visible || ShownLead() != lead)
        {
            _commsUnseen.Add(lead);
            _commsUnreadDot.Visibility = Visibility.Visible;
        }
        QueueCommsRefresh();
    }
}
