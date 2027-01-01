using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.Teams;
using Windows.Foundation;

namespace Sic.App;

/// <summary>
/// How an agent team looks: each team pane's header spine and a lead's Lead · N chip with its roster (SessionPane, TeamSpine),
/// the tab strip's team marks, and Team Comms' roster strip and pinned prompts. A team's lines are kept until the last of its
/// panes closes (TeamMembership), so a sub-agent its lead left behind (an orphan) still shows what was said, under a muted
/// Lead closed chip. A sub-agent's record is saved with its pane (MainWindow.TeamRecord.cs), and a team's lines in a file of
/// their own, from which they are back after a restart (MainWindow.CommsHistory.cs).
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>Who belongs to which team, so Team Comms keeps a team's lines until the last of its panes closes.</summary>
    private readonly TeamMembership _teamMembers = new();

    /// <summary>
    /// Sub-agents whose lead closed (F4): no longer in <see cref="_paneTeams"/>, so nothing directs them and TeamPolicy sees no
    /// sub-agent, but their lead and role are kept for the header's muted role and for Team Comms. Their panes keep their records,
    /// and so their limits.
    /// </summary>
    private readonly Dictionary<string, (string LeadId, string Role)> _orphans = new(StringComparer.Ordinal);

    private const string LinkGlyph = "\uE71B";

    /// <summary>
    /// A team pane changed (a sub-agent's state, its control, its start, end or close, a lead's Direct switch): its header, its
    /// lead's (the chip and its pips) and the strip's team marks follow.
    /// </summary>
    private void TeamChanged(string paneId)
    {
        if (PaneById(paneId) is { } pane) ShowTeamBadges(pane);
        if (_paneTeams.GetValueOrDefault(paneId)?.LeadId is { } lead && PaneById(lead) is { } leadPane) ShowTeamBadges(leadPane);
        RefreshTeamMarks();
    }

    /// <summary>A lead's sub-agents for its chip, in the order they started, or null while it is not a lead with one open (S3).</summary>
    private (SpineState Spine, PipSummary? Pips) LeadSpine(SessionPane pane, PaneTeam team)
    {
        var followers = FollowersOf(pane);
        var spine = TeamSpine.Of(new SpineFacts(DirectOn: team.DirectOn, ActiveFollowers: followers.Count));
        if (spine != SpineState.Lead) return (spine, null);
        return (spine, TeamSpine.Summarize(followers.Select(follower => _paneTeams.GetValueOrDefault(follower.Descriptor.Id)?.Turns is { } turns
            ? TeamSpine.Pip(turns) : PipState.Working)));
    }

    /// <summary>A sub-agent's state in words, for its lead's roster and Team Comms' strip.</summary>
    private string FollowerWords(PaneTeam team) => team.Turns is { } turns ? TeamSpine.StateWords(turns, _preferences.TeamUserName) : "";

    /// <summary>A pip's brush in the window's inks, for the roster and the strip: the accent while it works, warning, danger while it waits or once it failed, a quiet one once it exited, and none while it is ready.</summary>
    private SolidColorBrush PipBrush(PipState pip) => pip switch
    {
        PipState.Blocked or PipState.Failed => _theme.PanelDanger,
        PipState.TakenOver => _theme.PanelWarning,
        PipState.Exited => _theme.PanelHollow,
        PipState.Working => _theme.PanelAccent,
        _ => _theme.Transparent
    };

    // ---- The lead's roster ----

    /// <summary>
    /// The roster a lead's Lead · N chip opens: each sub-agent with its tile, role and state, a click on its row showing its pane,
    /// and Take over or Hand back; and Open Team Comms.
    /// </summary>
    private void ShowLeadRoster(SessionPane lead, FrameworkElement anchor)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var presenter = new Style(typeof(FlyoutPresenter));
        presenter.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6)));
        presenter.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        flyout.FlyoutPresenterStyle = presenter;
        void Fill() => flyout.Content = LeadRoster(lead, flyout, Fill);
        Fill();
        flyout.ShowAt(anchor);
    }

    private StackPanel LeadRoster(SessionPane lead, Flyout flyout, Action refill)
    {
        var list = new StackPanel { Spacing = 2, Width = 300 };
        var title = _theme.Eyebrow("Sub-agents of " + lead.Label);
        title.Margin = new Thickness(6, 2, 6, 4);
        list.Children.Add(title);
        var followers = FollowersOf(lead);
        if (followers.Count == 0)
        {
            var none = _theme.Caption("No sub-agent is open.");
            none.Margin = new Thickness(6, 0, 6, 4);
            list.Children.Add(none);
        }
        foreach (var follower in followers)
        {
            var id = follower.Descriptor.Id;
            if (_paneTeams.GetValueOrDefault(id) is not { } team) continue;
            var pip = team.Turns is { } turns ? TeamSpine.Pip(turns) : PipState.Working;
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(6, 4, 4, 4), CornerRadius = new CornerRadius(4), Background = _theme.Transparent };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var tile = _theme.AgentTile(follower.Descriptor.AgentId, 16);
            tile.VerticalAlignment = VerticalAlignment.Center;
            if (MemberMetadata(id) is { Length: > 0 } runs) ToolTipService.SetToolTip(tile, runs);
            row.Children.Add(tile);
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var role = _theme.BodyText(team.Role ?? follower.Label, 12, 600); role.TextTrimming = TextTrimming.CharacterEllipsis;
            var state = _theme.Caption(FollowerWords(team)); state.Sized(11);
            if (HostBadge(Sic.Core.Hosts.HostLabels.Badge(follower.Descriptor.Host)) is { } badge)
            {
                var named = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                named.Children.Add(role); named.Children.Add(badge);
                words.Children.Add(named);
            }
            else words.Children.Add(role);
            words.Children.Add(state);
            Grid.SetColumn(words, 1); row.Children.Add(words);
            var dot = Theme.Dot(PipBrush(pip), 6);
            Grid.SetColumn(dot, 2); row.Children.Add(dot);
            if (team.Turns is { State: not ChildState.Exited } control)
            {
                var user = control.Control == ChildControl.User;
                var action = SessionPane.TeamControlAction(user);
                var button = Theme.TextButton(action.Text, action.Tip);
                button.MinHeight = 22; button.Padding = new Thickness(8, 0, 8, 1); button.Sized(11); button.VerticalAlignment = VerticalAlignment.Center;
                button.Click += (_, _) =>
                {
                    follower.RequestTeamControl(takeOver: !user);
                    refill();
                };
                Grid.SetColumn(button, 3); row.Children.Add(button);
            }
            AutomationProperties.SetName(row, (team.Role ?? follower.Label) + ", " + FollowerWords(team));
            row.PointerEntered += (_, _) => row.Background = _theme.Hover;
            row.PointerExited += (_, _) => row.Background = _theme.Transparent;
            row.Tapped += (_, args) =>
            {
                if (args.OriginalSource is DependencyObject source && FindParent<Button>(source) is not null) return;
                flyout.Hide();
                GoToPane(follower);
            };
            list.Children.Add(row);
        }
        var open = Theme.TextButton("Open Team Comms", "Show what the lead and its sub-agents say to each other");
        open.HorizontalAlignment = HorizontalAlignment.Left; open.Margin = new Thickness(2, 4, 0, 0);
        open.Click += (_, _) =>
        {
            flyout.Hide();
            GoToPane(lead);
            SetCommsOpen(true);
        };
        list.Children.Add(open);
        return list;
    }

    /// <summary>The nearest <typeparamref name="T"/> at or above <paramref name="element"/>.</summary>
    private static T? FindParent<T>(DependencyObject? element) where T : DependencyObject
    {
        for (var at = element; at is not null; at = VisualTreeHelper.GetParent(at)) if (at is T found) return found;
        return null;
    }

    // ---- The tab strip's team marks ----

    /// <summary>Every tab's team mark (<see cref="RefreshTeamMark"/>).</summary>
    private void RefreshTeamMarks()
    {
        foreach (var host in _open.Values.ToArray()) RefreshTeamMark(host);
    }

    /// <summary>
    /// A tab's team mark, beside its name: a people glyph and the team's count (the lead and its sub-agents) on the tab of a lead
    /// with sub-agents open; a link glyph on the tab of a sub-agent that did not fit beside its lead; a split glyph and the count on
    /// any other tab of several panes; and the distribution's name on one that does not run on this PC.
    /// </summary>
    private void RefreshTeamMark(TabHost host)
    {
        if (host.TeamMark is not { } mark) return;
        string key, glyph = "", count = "", tip = "";
        var lead = host.Panes.FirstOrDefault(pane => _paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { LeadId: null, DirectOn: true } && FollowersOf(pane).Count > 0);
        var overflow = lead is null ? host.Panes.Select(pane => _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadId is { } id ? PaneById(id) : null)
            .FirstOrDefault(leader => leader is not null && HostOf(leader) is { } leaderHost && !ReferenceEquals(leaderHost, host)) : null;
        if (lead is not null)
        {
            var members = 1 + FollowersOf(lead).Count;
            (glyph, count) = (SessionPane.PeopleGlyph, members.ToString());
            tip = "Agent team: " + lead.Label + " and " + (members - 1 == 1 ? "1 sub-agent" : members - 1 + " sub-agents");
            key = "team:" + members;
        }
        else if (overflow is not null && HostOf(overflow) is { } leadHost)
        {
            glyph = LinkGlyph;
            tip = "Sub-agent of " + TeamAgentName(overflow.Descriptor.AgentId) + " in '" + HostLabel(leadHost) + "'";
            key = "link:" + tip;
        }
        else if (host.Panes.Count > 1)
        {
            (glyph, count) = (SplitGlyph, host.Panes.Count.ToString());
            tip = host.Panes.Count + " panes";
            key = "split:" + count;
        }
        else key = "";
        // Where it runs, when that is not this PC: the distribution's name, small and trimmed; the tooltip has it whole.
        var hosts = string.Join(", ", host.Panes.Select(pane => HostLabels.Badge(pane.Descriptor.Host)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase));
        if (hosts.Length > 0) { key += "@" + hosts; tip += (tip.Length > 0 ? ". " : "") + HostLabels.Spoken(hosts); }
        if (host.TeamMarkKey == key) return;
        host.TeamMarkKey = key;
        // Left out of a strip too narrow for it, it changes no tab's size, on which the tabs are fitted again.
        if (mark.MaxWidth == 0) QueueTabFit();
        mark.Children.Clear();
        mark.Visibility = key.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (key.Length == 0) { ToolTipService.SetToolTip(mark, null); return; }
        if (hosts.Length > 0) mark.Children.Add(new TextBlock { Text = hosts, FontFamily = Theme.Body, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 44 * TextSizes.Scale }.Sized(10));
        // No brush of their own: the glyph and the count take the tab's ink as its title does, dimmed.
        if (glyph.Length > 0) mark.Children.Add(new FontIcon { Glyph = glyph, FontFamily = Theme.Icons, FontSize = 10, VerticalAlignment = VerticalAlignment.Center });
        if (count.Length > 0) mark.Children.Add(new TextBlock { Text = count, FontFamily = Theme.Body, VerticalAlignment = VerticalAlignment.Center }.Sized(10));
        ToolTipService.SetToolTip(mark, tip);
        AutomationProperties.SetName(mark, tip);
    }

    /// <summary>
    /// Where a sub-agent's own tab goes: after its lead's tab and the tabs of the lead's sub-agents already beside it, so a team's
    /// tabs stand together in the order they started.
    /// </summary>
    private int AfterLeadTabs(IReadOnlyList<TabViewItem> items, int leadIndex, string leadId)
    {
        var at = leadIndex + 1;
        while (at < items.Count && _open.TryGetValue(items[at], out var next) && next.Panes.Count > 0
               && next.Panes.All(pane => _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadId == leadId)) at++;
        return at;
    }

    // ---- Team Comms: the roster strip and pinned prompts ----

    private readonly Controls.TileWrapPanel _commsRoster = new() { Spacing = 4 };
    private Border _commsRosterBar = null!;
    private string? _commsRosterLead;
    /// <summary>The roster's chips in order, the lead's first: whose each is, its words and state for the "+N", and what shows its pane, null where there is none.</summary>
    private readonly List<(string Id, FrameworkElement Chip, string Words, bool Troubled, Action? Go)> _commsRosterChips = [];
    /// <summary>The "+N" or Show less after the chips; null while every chip fits.</summary>
    private Button? _commsRosterMore;
    /// <summary>The roster shows every chip, on as many lines as they take, until Show less or another team.</summary>
    private bool _commsRosterAll;
    /// <summary>The sub-agent whose lines alone Team Comms shows, with its lead; null for every line. Kept until its chip, the ✕, another team or its pane's close ends it, and never saved.</summary>
    private (string Lead, string Child)? _commsFilter;
    private Border _commsFilterBar = null!;
    private TextBlock _commsFilterName = null!, _commsFilterGoWords = null!;
    private Button _commsFilterGo = null!, _commsFilterClear = null!;
    /// <summary>The least room kept for the "+N" chip after the ones that fit: its count, dot and chevron. Larger text takes more (<see cref="FitCommsRoster"/>).</summary>
    private const double CommsRosterMoreWidth = 58;
    /// <summary>The lines the roster was last fitted to, and whether "+N" opens it in place; zero lines before the first time.</summary>
    private (int Rows, bool Opens) _commsRosterRoom;
    /// <summary>The roster's chips, which scroll once the roster is opened in place and takes more than its room; Show less stands under them, out of the scroll.</summary>
    private ScrollViewer _commsRosterScroll = null!;
    private readonly StackPanel _commsRosterStack = new();

    /// <summary>
    /// The most height the roster takes opened in place, its padding and Show less included (<see cref="CommsLayout.RosterRoom"/>). Jump
    /// to latest and the filter's bar count whether or not they are shown, so that neither folds the roster as it comes.
    /// </summary>
    private double CommsRosterHeightRoom()
    {
        var others = CommsHeaderHeight + 2 + CommsJumpHeight + Math.Max(CommsFilterHeight, CommsHeaderHolds ? 0 : _commsFilterBar.ActualHeight);
        if (_watchRow is { Visibility: Visibility.Visible }) others += _watchRow.ActualHeight;
        if (_commsTasksBar.Visibility == Visibility.Visible) others += _commsTasksBar.ActualHeight;
        return CommsLayout.RosterRoom(_commsDrawer.ActualHeight, others, _commsPinnedBar.Visibility == Visibility.Visible);
    }

    private (int Rows, bool Opens) CommsRosterRoom() =>
        (CommsLayout.RosterRows(_commsDrawer.ActualHeight, CommsAtSide), CommsLayout.RosterOpens(_commsDrawer.ActualHeight, CommsRosterHeightRoom()));

    /// <summary>The filter's bar is in the header although the panel is not short, for the messages' sake (<see cref="FitCommsFilter"/>).</summary>
    private bool _commsFilterLifted, _commsFilterFitQueued;

    /// <summary>The header holds the filter's bar and Jump to latest, rather than a row of their own each.</summary>
    private bool CommsHeaderHolds => _commsShort || _commsFilterLifted;

    /// <summary>
    /// Has the filter's bar, and where that is not enough the tasks, give way where all the strips would leave the messages too
    /// little (<see cref="CommsLayout.FilterRoom"/>). Reckoned from the strips as they are with nothing given way, Jump to latest among
    /// them shown or not, so that the answer never changes for having been followed or for a scroll. It is asked during layout, where
    /// nothing can move to another parent, so what changes does so right after (<paramref name="now"/>).
    /// </summary>
    private void FitCommsFilter(bool now = false)
    {
        var (lift, fold) = (false, false);
        if (!_commsShort && _commsFilterBar.Visibility == Visibility.Visible)
        {
            // The drawer's edge and the pinned region's own rule; the roster opened in place only takes what the others leave.
            var others = CommsHeaderHeight + 2 + Math.Min(_commsRosterBar.ActualHeight > 0 ? _commsRosterBar.ActualHeight : CommsRosterHeight, _commsRosterAll ? CommsLayout.LeastOpenRoster : double.PositiveInfinity);
            if (_watchRow is { Visibility: Visibility.Visible }) others += _watchRow.ActualHeight;
            if (_commsPinnedBar.Visibility == Visibility.Visible) others += CommsLayout.LeastPinned;
            if (_commsTasksBar.Visibility == Visibility.Visible) others += Math.Max(_commsTasksHead.MinHeight, _commsTasksHead.ActualHeight) + 1;
            (lift, fold) = CommsLayout.FilterRoom(_commsDrawer.ActualHeight, others, Math.Min(_commsTasksWanted, CommsLayout.TasksRoom(_commsDrawer.ActualHeight)),
                CommsFilterHeight * Math.Max(1, TextSizes.Scale) + CommsJumpHeight);
        }
        if ((_commsFilterLifted, _commsTasksSqueezed) == (lift, fold)) return;
        if (!now)
        {
            if (_commsFilterFitQueued) return;
            _commsFilterFitQueued = DispatcherQueue.TryEnqueue(() =>
            {
                _commsFilterFitQueued = false;
                if (_closing) return;
                FitCommsFilter(now: true);
                FitCommsPinned();
            });
            return;
        }
        if (_commsFilterLifted != lift)
        {
            _commsFilterLifted = lift;
            PlaceCommsJump();
            PlaceCommsFilter();
        }
        if (_commsTasksSqueezed == fold) return;
        _commsTasksSqueezed = fold;
        RenderCommsTasks(_commsRosterLead);
    }

    /// <summary>Holds the chips of the roster opened in place to their room, Show less under them; folded, they take their lines whole.</summary>
    private void HoldCommsRoster()
    {
        var height = double.PositiveInfinity;
        if (_commsRosterMore is { } less && ReferenceEquals(less.Parent, _commsRosterStack))
            height = Math.Max(24, Math.Floor(CommsRosterHeightRoom() - Math.Max(24, less.ActualHeight) - less.Margin.Top - _commsRosterBar.Padding.Top - _commsRosterBar.Padding.Bottom - 1));
        if (_commsRosterScroll.MaxHeight != height) _commsRosterScroll.MaxHeight = height;
    }
    /// <summary>Team Comms is docked at the side, not at the top or bottom.</summary>
    private bool CommsAtSide => CommsLayout.IsSide(CommsLayout.ResolveEdge(_preferences.TeamCommsDock, SidebarRight, TabsBottom));
    /// <summary>The most width a chip's words take, and the least they are cut to for two chips to share a line.</summary>
    private const double CommsRosterWords = 160, CommsRosterLeastWords = 40;
    private readonly StackPanel _commsPinned = new() { Spacing = 2, Padding = new Thickness(8, 4, 8, 4), Visibility = Visibility.Collapsed };
    /// <summary>Every waiting prompt is shown, not only the first; until fewer than two wait.</summary>
    private bool _commsPinnedAll;
    private Border _commsPinnedBar = null!;
    private ScrollViewer _commsPinnedScroll = null!;
    /// <summary>The roster strip's height with one line of chips, for the room it takes until it is laid out.</summary>
    private const double CommsRosterHeight = 33;
    /// <summary>The same of the filter's bar.</summary>
    private const double CommsFilterHeight = 27;
    /// <summary>What stands for a pane elsewhere: on the lead's chip, whose click always goes there, and on Go to pane.</summary>
    private const string GoGlyph = "\uE8A7";

    /// <summary>The roster strip, under the drawer's header, filled by <see cref="RenderCommsRoster"/>, and the filter's bar under it.</summary>
    private FrameworkElement BuildCommsRoster()
    {
        _commsRosterScroll = new ScrollViewer { Content = _commsRoster, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _commsRosterStack.Children.Add(_commsRosterScroll);
        _commsRosterBar = new Border
        {
            Child = _commsRosterStack, Padding = new Thickness(8, 4, 8, 4), BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(_commsRosterBar, "Team roster");
        _commsRosterBar.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width != args.PreviousSize.Width) FitCommsRoster();
            if (args.NewSize.Height != args.PreviousSize.Height) FitCommsPinned();
        };
        _commsStrips.Children.Add(_commsRosterBar);
        BuildCommsFilter();
        PlaceCommsFilter();
        return _commsStrips;
    }

    /// <summary>The roster and, in a panel that is not short, the filter's bar under it.</summary>
    private readonly StackPanel _commsStrips = new();

    /// <summary>The bar that says whose lines alone are shown: the sub-agent's name, which alone is cut, Go to pane, and ✕ to show every line again.</summary>
    private void BuildCommsFilter()
    {
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _commsFilterName = _theme.BodyText("", 12, 600);
        row.Children.Add(_commsFilterName);
        var words = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        _commsFilterGoWords = new TextBlock { Text = "Go to pane", FontFamily = Theme.Body, VerticalAlignment = VerticalAlignment.Center }.Sized(11);
        words.Children.Add(_commsFilterGoWords);
        words.Children.Add(Theme.Icon(GoGlyph, 10));
        var go = _commsFilterGo = new Button { Content = words, MinHeight = 22, MinWidth = 0, Padding = new Thickness(8, 0, 8, 1), VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(go, "Show the sub-agent's pane");
        AutomationProperties.SetName(go, "Go to pane");
        go.Click += (_, _) => { if (_commsFilter is { } filter && PaneById(filter.Child) is { } pane) GoToPane(pane); };
        Grid.SetColumn(go, 1); row.Children.Add(go);
        var clear = _commsFilterClear = _theme.IconButton("\uE711", "Show every message", 22, 10);
        AutomationProperties.SetName(clear, "Show every message");
        clear.Click += (_, _) => { if (_commsFilter is { } filter) ToggleCommsFilter(filter.Lead, filter.Child); };
        Grid.SetColumn(clear, 2); row.Children.Add(clear);
        _commsFilterBar = new Border { Child = row, BorderBrush = _theme.Stroke, Visibility = Visibility.Collapsed };
        _commsFilterBar.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Height != args.PreviousSize.Height) FitCommsPinned();
            if (args.NewSize.Width != args.PreviousSize.Width) FitCommsHeader();
        };
    }

    /// <summary>
    /// Keeps the filter's Go to pane and ✕ whole in the header, beside Jump to latest and however narrow the panel: what
    /// gives way for them, in turn, is <see cref="CommsLayout.FilterHeader"/>'s to say. Elsewhere everything is shown in full.
    /// </summary>
    private void FitCommsHeader()
    {
        if (_commsFilterBar is null || _commsJump is null) return;
        var (go, title, jump) = (true, true, true);
        if (CommsHeaderHolds && _commsFilterBar.Visibility == Visibility.Visible && _commsHeader.ActualWidth > 0)
        {
            _commsJump.Content = _commsFollow.JumpText;
            _commsTitle.Visibility = _commsFilterGoWords.Visibility = Visibility.Visible;
            var full = Width(_commsFilterGo);
            _commsFilterGoWords.Visibility = Visibility.Collapsed;
            var row = (Grid)_commsFilterBar.Child;
            (go, title, jump) = CommsLayout.FilterHeader(
                _commsHeader.ActualWidth - _commsHeader.Padding.Left - _commsHeader.Padding.Right - _commsHeader.Children.OfType<FrameworkElement>().Where(part => Grid.GetColumn(part) > 2).Sum(Width),
                Width(_commsTitle), full, Width(_commsFilterGo), Width(_commsFilterClear) + _commsFilterBar.Padding.Left + _commsFilterBar.Padding.Right + 2 * row.ColumnSpacing,
                _commsJump.Visibility == Visibility.Visible ? Width(_commsJump) : 0);
        }
        _commsFilterGoWords.Visibility = go ? Visibility.Visible : Visibility.Collapsed;
        _commsTitle.Visibility = title ? Visibility.Visible : Visibility.Collapsed;
        _commsJump.Content = jump ? _commsFollow.JumpText : _commsFollow.JumpShort;

        static double Width(FrameworkElement part)
        {
            part.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return part.DesiredSize.Width;
        }
    }

    /// <summary>
    /// The filter's bar under the roster, or in the header, in place of the lead's name, of a panel without the room for one more strip
    /// (<see cref="CommsHeaderHolds"/>). In a short one the roster gives way to prompts (<see cref="ArrangeCommsAttention"/>), and the bar still
    /// shows that lines are left out.
    /// </summary>
    private void PlaceCommsFilter()
    {
        Panel home = CommsHeaderHolds ? _commsHeader : _commsStrips;
        if (!home.Children.Contains(_commsFilterBar))
        {
            (CommsHeaderHolds ? (Panel)_commsStrips : _commsHeader).Children.Remove(_commsFilterBar);
            home.Children.Add(_commsFilterBar);
        }
        Grid.SetColumn(_commsFilterBar, CommsHeaderHolds ? 1 : 0);
        _commsFilterBar.Padding = CommsHeaderHolds ? new Thickness(8, 0, 4, 0) : new Thickness(10, 2, 6, 2);
        _commsFilterBar.BorderThickness = new Thickness(0, 0, 0, CommsHeaderHolds ? 0 : 1);
        _commsFilterBar.Background = CommsHeaderHolds ? _theme.Transparent : _theme.AccentSoft;
        _commsWhoRow.Visibility = CommsHeaderHolds && _commsFilterBar.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        FitCommsHeader();
    }

    /// <summary>Shows <paramref name="child"/>'s lines alone, or every line again when they already are.</summary>
    private void ToggleCommsFilter(string lead, string child)
    {
        if (_commsFilter == (lead, child)) EndCommsFilter(); else _commsFilter = (lead, child);
        RenderComms();
    }

    /// <summary>Every line is shown again. The filter's bar goes, and the keyboard, when it was on it, goes on to the chip of the sub-agent it named.</summary>
    private void EndCommsFilter()
    {
        if (_commsFilter is { } filter && CommsFocus() is { } focus && Within(focus, _commsFilterBar)) _commsRosterFocus = (filter.Child, focus.FocusState);
        _commsFilter = null;
    }

    /// <summary>Ends the filter once Team Comms shows another team, or its sub-agent has no pane any more.</summary>
    private void KeepCommsFilter(string? lead)
    {
        if (_commsFilter is { } filter && (filter.Lead != lead || !CommsMembers(lead).Any(pane => pane.Descriptor.Id == filter.Child))) EndCommsFilter();
    }

    /// <summary>The sub-agents of <paramref name="lead"/> with a pane open, in the order they started.</summary>
    private IEnumerable<SessionPane> CommsMembers(string? lead) =>
        lead is null ? [] : _teamMembers.OpenMembersOf(lead).Select(PaneById).OfType<SessionPane>().Where(pane => !pane.Closing);

    /// <summary>What the keyboard is on; null for none, or before the window is shown.</summary>
    private UIElement? CommsFocus() => _root.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as UIElement : null;

    private static bool Within(DependencyObject element, DependencyObject ancestor)
    {
        for (var at = element; at is not null; at = VisualTreeHelper.GetParent(at)) if (ReferenceEquals(at, ancestor)) return true;
        return false;
    }

    /// <summary>The chip the keyboard goes to once the roster is drawn anew, by whose it is, "" for the "+N"; null while it was on none.</summary>
    private (string Id, FocusState State)? _commsRosterFocus;

    /// <summary>Notes the chip the keyboard is on, before the roster drops it.</summary>
    private void NoteRosterFocus()
    {
        if (_commsRosterFocus is not null || CommsFocus() is not { FocusState: not FocusState.Unfocused } focused) return;
        if (ReferenceEquals(focused, _commsRosterMore)) _commsRosterFocus = ("", focused.FocusState);
        else if (_commsRosterChips.FirstOrDefault(item => ReferenceEquals(item.Chip, focused)) is { Chip: not null } item) _commsRosterFocus = (item.Id, focused.FocusState);
    }

    /// <summary>
    /// Gives the keyboard back to the chip that stands for the one it was on, or to the "+N" that chip went behind, once they are laid
    /// out. A pane or a dialog that took the keyboard meanwhile keeps it.
    /// </summary>
    private void ReturnToRoster()
    {
        if (_commsRosterFocus is not { } wanted) return;
        _commsRosterFocus = null;
        if (_closing || _commsRosterBar.Visibility != Visibility.Visible || _root.XamlRoot is not { } root) return;
        if (FindParent<SessionPane>(CommsFocus()) is not null || VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count > 0) return;
        var chip = _commsRosterChips.FirstOrDefault(item => item.Id == wanted.Id && item.Chip.Visibility == Visibility.Visible).Chip as Button
            ?? _commsRosterMore ?? _commsRosterChips.Select(item => item.Chip).OfType<Button>().FirstOrDefault(item => item.Visibility == Visibility.Visible);
        chip?.Focus(wanted.State);
    }

    /// <summary>The pinned prompts, under the status bar and outside the scrolled lines.</summary>
    private FrameworkElement BuildCommsPinned()
    {
        _commsPinnedScroll = new ScrollViewer { Content = _commsPinned, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _commsPinnedBar = new Border { Child = _commsPinnedScroll, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, 0, 0, 1), Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(_commsPinnedBar, "Prompts waiting on the user");
        return _commsPinnedBar;
    }

    /// <summary>The status bar with the pinned prompts under it, or beside it in a short panel (<see cref="ArrangeCommsAttention"/>), and the lead's tasks below both.</summary>
    private FrameworkElement BuildCommsAttention()
    {
        var attention = new Grid();
        for (var part = 0; part < 3; part++) attention.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var part = 0; part < 2; part++)
        {
            attention.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        var pinned = BuildCommsPinned();
        attention.Children.Add(BuildWatchBar());
        attention.Children.Add(pinned);
        var tasks = BuildCommsTasks();
        Grid.SetRow(tasks, 2); Grid.SetColumnSpan(tasks, 2);
        attention.Children.Add(tasks);
        ArrangeCommsAttention();
        return attention;
    }

    /// <summary>
    /// Places the status bar and the pinned prompts. A short panel with prompts waiting keeps its height for the messages: the two
    /// stand side by side, one line each, the roster steps aside, and so does a status line that asks for nothing.
    /// </summary>
    private void ArrangeCommsAttention()
    {
        if (_watchRow is null) return;
        var tight = _commsShort && _commsPinnedBar.Visibility == Visibility.Visible;
        _watchRow.Visibility = !_watchBar.Shown || (tight && _watchBar.Held is null) ? Visibility.Collapsed : Visibility.Visible;
        if (tight) _commsRosterBar.Visibility = _commsTasksBar.Visibility = Visibility.Collapsed;
        var beside = tight && _watchRow.Visibility == Visibility.Visible;
        Grid.SetRow(_commsPinnedBar, beside ? 0 : 1);
        Grid.SetColumn(_commsPinnedBar, beside ? 1 : 0);
        Grid.SetColumnSpan(_commsPinnedBar, beside ? 1 : 2);
        Grid.SetColumnSpan(_watchRow, beside ? 1 : 2);
        _watchRow.Padding = _commsShort ? new Thickness(10, 2, 8, 2) : new Thickness(10, 4, 8, 4);
        _watchText.TextWrapping = _commsShort ? TextWrapping.NoWrap : TextWrapping.Wrap;
        _watchText.TextTrimming = _commsShort ? TextTrimming.CharacterEllipsis : TextTrimming.None;
        StackWatchButton(!_commsShort && _watchRow.ActualWidth < WatchStackWidth);
        FitCommsPinned();
    }

    /// <summary>
    /// Holds the pinned prompts, opened or not, to what leaves the messages their least height (<see cref="CommsLayout.PinnedRoom"/>),
    /// from the panel's height and what its other strips take now; past it they scroll.
    /// </summary>
    private void FitCommsPinned()
    {
        if (_commsPinnedScroll is null || _watchRow is null || _commsDrawer.ActualHeight <= 0) return;
        // Against the lines last fitted, not the previous size: the dock may have moved between the side and an edge too.
        if (_commsRosterBar.Visibility == Visibility.Visible)
        {
            if (CommsRosterRoom() != _commsRosterRoom) FitCommsRoster();
            HoldCommsRoster();
        }
        FitCommsFilter();
        if (CommsLayout.TasksRoom(_commsDrawer.ActualHeight) is var tasks && _commsTasksScroll.MaxHeight != tasks) _commsTasksScroll.MaxHeight = tasks;
        // The drawer's edge and the pinned region's own rule.
        var others = CommsHeaderHeight + 2;
        if (_commsRosterBar.Visibility == Visibility.Visible) others += _commsRosterBar.ActualHeight > 0 ? _commsRosterBar.ActualHeight : CommsRosterHeight;
        if (_watchRow.Visibility == Visibility.Visible && Grid.GetRow(_commsPinnedBar) == 1) others += _watchRow.ActualHeight;
        if (_commsFilterBar.Visibility == Visibility.Visible && !CommsHeaderHolds) others += _commsFilterBar.ActualHeight > 0 ? _commsFilterBar.ActualHeight : CommsFilterHeight;
        if (_commsTasksBar.Visibility == Visibility.Visible) others += _commsTasksBar.ActualHeight;
        if (!CommsHeaderHolds && _commsJump.Visibility == Visibility.Visible) others += CommsJumpHeight;
        var room = CommsLayout.PinnedRoom(_commsDrawer.ActualHeight, others, _commsShort);
        if (_commsPinnedScroll.MaxHeight != room) _commsPinnedScroll.MaxHeight = room;
    }

    /// <summary>
    /// The prompts still waiting, the oldest first with its Go to pane at once in reach; the others behind a line with their count,
    /// so prompts never take the panel from its messages.
    /// </summary>
    /// <param name="keep">Takes what the cards are made of, for the caller to hold until they are in the window.</param>
    private void RenderCommsPinned(IReadOnlyList<CommsEntry> waiting, List<object>? keep = null)
    {
        keep ??= [];
        _commsPinned.Children.Clear();
        _commsPinned.Padding = _commsShort ? new Thickness(8, 1, 8, 1) : new Thickness(8, 4, 8, 4);
        if (waiting.Count < 2) _commsPinnedAll = false;
        foreach (var entry in _commsPinnedAll ? waiting : waiting.Take(1)) _commsPinned.Children.Add(NoteCard(entry, latest: true, oneLine: _commsShort, keep));
        if (waiting.Count > 1)
        {
            var others = waiting.Count - 1;
            var more = new HyperlinkButton
            {
                Content = _commsPinnedAll ? "Show first only" : others == 1 ? "+1 more prompt" : "+" + others + " more prompts",
                Padding = new Thickness(6, 1, 6, 1), MinHeight = 0
            }.Sized(11);
            keep.Add(more);
            more.Click += (_, _) => { _commsPinnedAll = !_commsPinnedAll; RenderComms(); };
            // In a short panel the count is beside the first prompt, where the one line there is shows both.
            if (_commsShort)
            {
                var first = (FrameworkElement)_commsPinned.Children[0];
                keep.Add(first);
                _commsPinned.Children.RemoveAt(0);
                var line = new Grid { ColumnSpacing = 4 };
                keep.Add(line);
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(more, 1); more.VerticalAlignment = VerticalAlignment.Center;
                line.Children.Add(first); line.Children.Add(more);
                _commsPinned.Children.Insert(0, line);
            }
            else _commsPinned.Children.Add(more);
        }
        _commsPinned.Visibility = _commsPinnedBar.Visibility = waiting.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ArrangeCommsAttention();
        GC.KeepAlive(keep);
    }

    /// <summary>
    /// The roster strip for <paramref name="lead"/>'s team: the lead's chip (its pane's, or a muted Lead closed once it closed),
    /// then a chip per sub-agent still open, in the order they started, wherever their tabs are. A click on a sub-agent's shows its
    /// lines alone, or every line again, and its menu goes to its pane; every line is the lead's too, so a click on that one's goes
    /// to its pane, as its arrow says. One to three lines: the chips that do not fit are behind a "+N" (<see cref="FitCommsRoster"/>).
    /// Shown while the team has a sub-agent open.
    /// </summary>
    private void RenderCommsRoster(string? lead)
    {
        NoteRosterFocus();
        _commsRosterLead = lead;
        DropCommsRosterMore();
        _commsRoster.Children.Clear();
        _commsRosterChips.Clear();
        var members = CommsMembers(lead).ToList();
        var filtered = _commsFilter is { } filter && filter.Lead == lead && members.Any(pane => pane.Descriptor.Id == filter.Child) ? filter.Child : null;
        // Set once: collapsed even for a moment, the bar would lose the keyboard.
        _commsFilterBar.Visibility = filtered is null ? Visibility.Collapsed : Visibility.Visible;
        if (lead is null || members.Count == 0) { _commsRosterBar.Visibility = Visibility.Collapsed; _commsRosterFocus = null; PlaceCommsFilter(); return; }
        var leadAgent = _commsAgents.GetValueOrDefault(lead) ?? "";
        if (PaneById(lead) is { } leadPane)
        {
            // The drawer's header names the lead's pane, so its chip need not.
            var chip = RosterChip(leadPane.Descriptor.AgentId, "Lead", null, _theme.Accent, 1, "Go to lead " + leadPane.Label, () => GoToPane(leadPane));
            ToolTipService.SetToolTip(chip, "Go to lead · " + leadPane.Label);
            Add(lead, chip, "Lead · " + leadPane.Label, false, () => GoToPane(leadPane));
        }
        else
        {
            var closed = RosterChip(leadAgent, "Lead closed", _theme.Neutral, _theme.Stroke, 0.6, "Lead closed", null);
            ToolTipService.SetToolTip(closed, "The lead closed; nothing directs its sub-agents now. Its lines stay until the last of them closes.");
            Add(lead, closed, "Lead closed", false, null);
        }
        foreach (var member in members)
        {
            var id = member.Descriptor.Id;
            string role, words, tip;
            FrameworkElement chip;
            var troubled = false;
            if (_paneTeams.GetValueOrDefault(id) is { Turns: { } turns } team)
            {
                var pip = TeamSpine.Pip(turns);
                role = team.Role ?? member.Label;
                troubled = TeamSpine.Troubled(pip);
                words = role + " · " + FollowerWords(team);
                tip = MemberMetadata(id) is { Length: > 0 } runs ? words + "\n" + runs : words;
                chip = RosterChip(member.Descriptor.AgentId, role + (pip == PipState.TakenOver ? " · User control" : ""), PipBrush(pip), pip == PipState.Blocked ? _theme.PanelDanger : _theme.Stroke,
                    pip == PipState.Exited ? 0.5 : 1, role + ", " + FollowerWords(team), () => ToggleCommsFilter(lead, id), pip == PipState.Blocked ? 1.5 : 1);
            }
            else
            {
                role = _orphans.TryGetValue(id, out var orphan) && orphan.Role.Length > 0 ? orphan.Role : member.Label;
                (words, tip) = (role + " · Not joined to its lead", TeamRejoin.Tip(NotJoinedReason(id)));
                chip = RosterChip(member.Descriptor.AgentId, role, member.IsRunning ? _theme.PanelSuccess : _theme.Neutral, _theme.Stroke, member.IsRunning ? 0.8 : 0.5,
                    role + ", not joined to its lead", () => ToggleCommsFilter(lead, id));
            }
            ToolTipService.SetToolTip(chip, tip);
            if (id == filtered)
            {
                ChooseRosterChip((Button)chip);
                _commsFilterName.Text = role;
                ToolTipService.SetToolTip(_commsFilterName, role);
                AutomationProperties.SetName(_commsFilterBar, "Only messages with " + role);
            }
            Add(id, chip, words, troubled, () => GoToPane(member));
        }
        PlaceCommsFilter();
        _commsRosterBar.Visibility = Visibility.Visible;
        FitCommsRoster();
        // Chips just made may not have their template yet, so they are measured again once laid out, and take the keyboard only then.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { FitCommsRoster(); ReturnToRoster(); });

        void Add(string id, FrameworkElement chip, string words, bool troubled, Action? go)
        {
            if (go is not null)
            {
                var item = new MenuFlyoutItem { Text = "Go to pane", Icon = new FontIcon { Glyph = GoGlyph, FontFamily = Theme.Icons } };
                item.Click += (_, _) => go();
                chip.ContextFlyout = new MenuFlyout { Items = { item } };
            }
            _commsRosterChips.Add((id, chip, words, troubled, go));
            _commsRoster.Children.Add(chip);
        }
    }

    private void DropCommsRosterMore()
    {
        (_commsRosterMore?.Parent as Panel)?.Children.Remove(_commsRosterMore);
        _commsRosterMore = null;
    }

    /// <summary>Marks the chip whose lines alone are shown: filled in the accent, under the pointer too, and edged in it unless its edge says it waits.</summary>
    private void ChooseRosterChip(Button chip)
    {
        chip.Background = _theme.AccentSoft;
        foreach (var key in new[] { "ButtonBackgroundPointerOver", "ButtonBackgroundPressed" }) Theme.Override(chip.Resources, key, _theme.AccentSoft);
        if (ReferenceEquals(chip.BorderBrush, _theme.Stroke)) chip.BorderBrush = _theme.PanelAccent;
        AutomationProperties.SetItemStatus(chip, "Only its messages are shown");
    }

    /// <summary>
    /// Keeps the roster to its lines (<see cref="CommsLayout.RosterRows"/>): the chips that fit, those that need nobody giving way
    /// first (<see cref="CommsLayout.FitRoster"/>), and a "+N" chip for the rest. It opens the roster in place, onto as many lines as
    /// it takes, which scroll past their room (<see cref="HoldCommsRoster"/>), with Show less under them; in a panel without that room its menu lists the rest by name and state, each going to its pane. While
    /// one of those needs someone it is edged in danger and carries a danger dot, which stays when the pointer is over it and the
    /// button draws its own edge. In a panel at the side, two sub-agents' chips share a line. Only a chip's words are ever cut, so
    /// its dot always shows.
    /// </summary>
    private void FitCommsRoster()
    {
        if (_commsRosterBar.Visibility != Visibility.Visible || _commsRosterChips.Count == 0) return;
        // Whole pixels, so rounding in the layout never wraps a chip counted as fitting.
        var available = Math.Floor(_commsRosterBar.ActualWidth - _commsRosterBar.Padding.Left - _commsRosterBar.Padding.Right);
        // Not laid out yet: its SizeChanged comes back here.
        if (available <= 0) return;
        NoteRosterFocus();
        DropCommsRosterMore();
        var side = CommsAtSide;
        var (rows, opens) = _commsRosterRoom = CommsRosterRoom();
        var half = Math.Floor((available - _commsRoster.Spacing) / 2) - 1;
        for (var i = 0; i < _commsRosterChips.Count; i++)
        {
            _commsRosterChips[i].Chip.Visibility = Visibility.Visible;
            // The lead's chip is short as it is.
            if (side && i > 0) CapRosterChip(_commsRosterChips[i].Chip, half, CommsRosterLeastWords);
            else CapRosterChip(_commsRosterChips[i].Chip, available, 0);
        }
        // The widest "+N" this roster can need, at the text size in use: its content, its padding and its edge.
        var widest = MoreContent("+" + _commsRosterChips.Count, true, "\uE70D");
        widest.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var room = Math.Max(CommsRosterMoreWidth, Math.Ceiling(widest.DesiredSize.Width) + 17);
        var chosen = _commsFilter is { } filter && filter.Lead == _commsRosterLead ? _commsRosterChips.FindIndex(1, item => item.Id == filter.Child) : -1;
        var shown = CommsLayout.FitRoster([.. _commsRosterChips.Select(item => item.Chip.DesiredSize.Width)], [.. _commsRosterChips.Select(item => item.Troubled)], chosen,
            _commsRoster.Spacing, available, room, rows);
        var hidden = _commsRosterChips.Where((_, index) => !shown.Contains(index)).ToList();
        if (hidden.Count == 0) { HoldCommsRoster(); ReturnToRosterSoon(); return; }
        if (_commsRosterAll && opens)
        {
            var less = MoreButton(_commsRosterStack, MoreContent("Show less", false, "\uE70E"), false, "Show fewer agents");
            less.HorizontalAlignment = HorizontalAlignment.Left; less.Margin = new Thickness(0, _commsRoster.Spacing, 0, 0);
            less.Click += (_, _) => OpenCommsRoster(false);
            AutomationProperties.SetName(less, "Show less");
            HoldCommsRoster();
            return;
        }
        HoldCommsRoster();
        foreach (var item in hidden) item.Chip.Visibility = Visibility.Collapsed;
        // The one chip left is cut rather than left out when even it does not fit.
        if (shown.Count == 1 && rows == 1) CapRosterChip(_commsRosterChips[shown[0]].Chip, available - _commsRoster.Spacing - room, 0);
        var troubled = hidden.Count(item => item.Troubled);
        var tip = (hidden.Count == 1 ? "Show 1 more agent" : "Show " + hidden.Count + " more agents")
            + (troubled == 0 ? "" : troubled == 1 ? " · 1 needs attention" : " · " + troubled + " need attention");
        var more = MoreButton(_commsRoster, MoreContent("+" + hidden.Count, troubled > 0, "\uE70D"), troubled > 0, tip);
        AutomationProperties.SetName(more, tip + ": " + string.Join(", ", hidden.Select(item => item.Words)));
        if (opens) { more.Click += (_, _) => OpenCommsRoster(true); return; }
        var menu = new MenuFlyout();
        foreach (var (_, _, words, _, go) in hidden)
        {
            var item = new MenuFlyoutItem { Text = go is null ? words : "Go to " + words, IsEnabled = go is not null };
            if (go is not null)
            {
                item.Icon = new FontIcon { Glyph = "\uE72A", FontFamily = Theme.Icons };
                item.Click += (_, _) => go();
            }
            menu.Items.Add(item);
        }
        more.Flyout = menu;

        StackPanel MoreContent(string words, bool danger, string glyph)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(_theme.BodyText(words, 11));
            if (danger) row.Children.Add(Theme.Dot(_theme.PanelDanger, 6));
            row.Children.Add(Theme.Icon(glyph, 8, _theme.TextSecondary));
            return row;
        }

        Button MoreButton(Panel home, StackPanel content, bool danger, string tip)
        {
            var button = _commsRosterMore = new Button
            {
                Content = content, MinHeight = 24, MinWidth = 0, Padding = new Thickness(7, 1, 7, 1), CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(danger ? 1.5 : 1), BorderBrush = danger ? _theme.PanelDanger : _theme.Stroke, Background = _theme.Transparent
            };
            ToolTipService.SetToolTip(button, tip);
            home.Children.Add(button);
            ReturnToRosterSoon();
            return button;
        }
    }

    /// <summary>The roster's chips were fitted anew: the keyboard goes back to where it was once they are laid out.</summary>
    private void ReturnToRosterSoon()
    {
        if (_commsRosterFocus is not null) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ReturnToRoster);
    }

    /// <summary>Opens the roster in place, or folds it again; the lines keep to what is left, as after any change of its height.</summary>
    private void OpenCommsRoster(bool open)
    {
        _commsRosterAll = open;
        FitCommsRoster();
    }

    /// <summary>Cuts a chip's words, not the chip, so that it is at most <paramref name="width"/> wide with its icon and its dot whole; its words keep <paramref name="least"/>. Leaves it measured.</summary>
    private static void CapRosterChip(FrameworkElement chip, double width, double least)
    {
        var open = new Size(double.PositiveInfinity, double.PositiveInfinity);
        var words = ((StackPanel)(chip is Border still ? still.Child : ((Button)chip).Content)).Children.OfType<TextBlock>().First();
        words.MaxWidth = CommsRosterWords;
        chip.Measure(open);
        if (chip.DesiredSize.Width <= width) return;
        words.MaxWidth = Math.Clamp(Math.Floor(width - (chip.DesiredSize.Width - words.DesiredSize.Width)), least, CommsRosterWords);
        chip.Measure(open);
    }

    /// <summary>A chip on the roster strip: a tile, words and a dot, or an arrow with no <paramref name="dot"/>, edged; a click runs <paramref name="click"/>. One that goes nowhere is no button, so nothing draws it disabled and its tooltip still shows.</summary>
    private FrameworkElement RosterChip(string agentId, string text, Brush? dot, Brush edge, double opacity, string name, Action? click, double thickness = 1)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (agentId.Length > 0) { var tile = _theme.AgentTile(ToolOfAgent(agentId), 14); tile.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(tile); }
        var words = _theme.BodyText(text, 11); words.MaxWidth = CommsRosterWords; words.TextTrimming = TextTrimming.CharacterEllipsis; words.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(words);
        if (HostBadge(Sic.Core.Hosts.HostLabels.Badge(HostOfAgent(agentId))) is { } badge) row.Children.Add(badge);
        FrameworkElement state = dot is null ? Theme.Icon(GoGlyph, 9, _theme.TextSecondary) : Theme.Dot(dot, 6);
        row.Children.Add(state);
        // A chip of a closed or idle member fades its words and dot, never its agent's icon, which is drawn as it is.
        words.Opacity = state.Opacity = _theme.Faded(opacity);
        if (click is null)
        {
            var still = new Border
            {
                Child = row, MinHeight = 24, Padding = new Thickness(4, 1, 8, 1), CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(thickness), BorderBrush = edge, Background = _theme.Transparent
            };
            AutomationProperties.SetName(still, name);
            return still;
        }
        var chip = new Button
        {
            Content = row, MinHeight = 24, MinWidth = 0, Padding = new Thickness(4, 1, 8, 1), CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(thickness), BorderBrush = edge, Background = _theme.Transparent
        };
        chip.Click += (_, _) => click();
        AutomationProperties.SetName(chip, name);
        return chip;
    }

    /// <summary>Whether a prompt's card still waits: the newest of its sub-agent's, on the turn it is still blocked on, its pane open.</summary>
    private bool StillBlocked(CommsEntry entry, bool latest) =>
        entry.Kind == CommsKind.Blocked && latest && _paneTeams.GetValueOrDefault(entry.ChildId)?.Turns is { } turns && turns.State == ChildState.Blocked
        && turns.Current?.Id == entry.Turn && PaneById(entry.ChildId) is not null;
}

/// <summary>
/// A message card's route on one line: the lead's icon, an arrow, the sub-agent's icon and its role. The icons and the arrow keep their
/// size; the role alone is cut where there is no room for it.
/// </summary>
internal sealed class RouteRow : Panel
{
    private const double Gap = 5;

    /// <summary>The child that is the sub-agent's role.</summary>
    public required UIElement Role { get; init; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var open = new Size(double.PositiveInfinity, double.PositiveInfinity);
        double fixedWidth = Gap * Math.Max(0, Children.Count - 1);
        foreach (var child in Children)
        {
            child.Measure(open);
            if (child != Role) fixedWidth += child.DesiredSize.Width;
        }
        var room = Math.Max(0, availableSize.Width - fixedWidth);
        if (Role.DesiredSize.Width > room) Role.Measure(new Size(room, double.PositiveInfinity));
        return new Size(Math.Min(availableSize.Width, fixedWidth + Role.DesiredSize.Width), Children.Max(child => child.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        foreach (var child in Children)
        {
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, finalSize.Height));
            x += child.DesiredSize.Width + Gap;
        }
        return finalSize;
    }
}
