using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
/// Lead closed chip. Nothing of this is saved but a sub-agent's record with its pane (MainWindow.TeamRecord.cs).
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
            ? TeamSpine.Pip(turns.State, turns.Control) : PipState.Working)));
    }

    /// <summary>A sub-agent's state in words, for its lead's roster and Team Comms' strip.</summary>
    private string FollowerWords(PaneTeam team)
    {
        if (team.Turns is not { } turns) return "";
        return turns.State switch
        {
            ChildState.Exited => "Exited",
            ChildState.Blocked => TeamCommsLog.WaitingLabel(_preferences.TeamUserName),
            ChildState.Quota => QuotaSignals.HeaderBadge,
            _ when turns.Control == ChildControl.User => "User control",
            ChildState.Starting => "Starting",
            ChildState.Working => "Working",
            _ => "Ready"
        };
    }

    /// <summary>A pip's brush in the window's inks, for the roster and the strip: the accent while it works, warning, danger, a quiet one once it exited, and none while it is ready.</summary>
    private SolidColorBrush PipBrush(PipState pip) => pip switch
    {
        PipState.Blocked => _theme.PanelDanger,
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
            var pip = team.Turns is { } turns ? TeamSpine.Pip(turns.State, turns.Control) : PipState.Working;
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(6, 4, 4, 4), CornerRadius = new CornerRadius(4), Background = _theme.Transparent };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var tile = _theme.AgentTile(follower.Descriptor.AgentId, 16);
            tile.VerticalAlignment = VerticalAlignment.Center;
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
    /// <summary>The roster's chips in order, each with its words and state for the "+N" menu and what a click on it does.</summary>
    private string? _commsRosterLead;
    private readonly List<(FrameworkElement Chip, string Words, bool Blocked, Action? Click)> _commsRosterChips = [];
    /// <summary>The least room kept for the "+N" chip after the ones that fit: its count, dot and chevron. Larger text takes more (<see cref="FitCommsRoster"/>).</summary>
    private const double CommsRosterMoreWidth = 58;
    /// <summary>The lines the roster was last fitted to; zero before the first time.</summary>
    private int _commsRosterRows;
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

    /// <summary>The roster strip, under the drawer's header; filled by <see cref="RenderCommsRoster"/>.</summary>
    private FrameworkElement BuildCommsRoster()
    {
        _commsRosterBar = new Border
        {
            Child = _commsRoster, Padding = new Thickness(8, 4, 8, 4), BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(_commsRosterBar, "Team roster");
        _commsRosterBar.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width != args.PreviousSize.Width) FitCommsRoster();
            if (args.NewSize.Height != args.PreviousSize.Height) FitCommsPinned();
        };
        return _commsRosterBar;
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
        if (CommsLayout.TasksRoom(_commsDrawer.ActualHeight) is var tasks && _commsTasksScroll.MaxHeight != tasks) _commsTasksScroll.MaxHeight = tasks;
        // The drawer's edge and the pinned region's own rule.
        var others = CommsHeaderHeight + 2;
        if (_commsRosterBar.Visibility == Visibility.Visible) others += _commsRosterBar.ActualHeight > 0 ? _commsRosterBar.ActualHeight : CommsRosterHeight;
        if (_watchRow.Visibility == Visibility.Visible && Grid.GetRow(_commsPinnedBar) == 1) others += _watchRow.ActualHeight;
        if (_commsTasksBar.Visibility == Visibility.Visible) others += _commsTasksBar.ActualHeight;
        if (!_commsShort && _commsJump.Visibility == Visibility.Visible) others += CommsJumpHeight;
        var room = CommsLayout.PinnedRoom(_commsDrawer.ActualHeight, others, _commsShort);
        if (_commsPinnedScroll.MaxHeight != room) _commsPinnedScroll.MaxHeight = room;
    }

    /// <summary>
    /// The prompts still waiting, the oldest first with its Go to pane at once in reach; the others behind a line with their count,
    /// so prompts never take the panel from its messages.
    /// </summary>
    private void RenderCommsPinned(IReadOnlyList<CommsEntry> waiting)
    {
        _commsPinned.Children.Clear();
        _commsPinned.Padding = _commsShort ? new Thickness(8, 1, 8, 1) : new Thickness(8, 4, 8, 4);
        if (waiting.Count < 2) _commsPinnedAll = false;
        foreach (var entry in _commsPinnedAll ? waiting : waiting.Take(1)) _commsPinned.Children.Add(NoteCard(entry, latest: true, oneLine: _commsShort));
        if (waiting.Count > 1)
        {
            var others = waiting.Count - 1;
            var more = new HyperlinkButton
            {
                Content = _commsPinnedAll ? "Show first only" : others == 1 ? "+1 more prompt" : "+" + others + " more prompts",
                Padding = new Thickness(6, 1, 6, 1), MinHeight = 0
            }.Sized(11);
            more.Click += (_, _) => { _commsPinnedAll = !_commsPinnedAll; RenderComms(); };
            // In a short panel the count is beside the first prompt, where the one line there is shows both.
            if (_commsShort)
            {
                var first = (FrameworkElement)_commsPinned.Children[0];
                _commsPinned.Children.RemoveAt(0);
                var line = new Grid { ColumnSpacing = 4 };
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
    }

    /// <summary>
    /// The roster strip for <paramref name="lead"/>'s team: the lead's chip (its pane's, or a muted Lead closed once it closed),
    /// then a chip per sub-agent still open, in the order they started, wherever their tabs are; a click shows the pane. One to
    /// three lines: the chips that do not fit are behind a "+N" (<see cref="FitCommsRoster"/>). Shown while the team has a sub-agent open.
    /// </summary>
    private void RenderCommsRoster(string? lead)
    {
        _commsRosterLead = lead;
        _commsRoster.Children.Clear();
        _commsRosterChips.Clear();
        var members = lead is null ? [] : _teamMembers.OpenMembersOf(lead).Select(PaneById).OfType<SessionPane>().Where(pane => !pane.Closing).ToList();
        if (lead is null || members.Count == 0) { _commsRosterBar.Visibility = Visibility.Collapsed; return; }
        var leadAgent = _commsAgents.GetValueOrDefault(lead) ?? "";
        if (PaneById(lead) is { } leadPane)
        {
            // The drawer's header names the lead's pane, so its chip need not.
            var chip = RosterChip(leadPane.Descriptor.AgentId, "Lead", _theme.Accent, _theme.Accent, 1, "Lead " + leadPane.Label, () => GoToPane(leadPane));
            ToolTipService.SetToolTip(chip, "Lead · " + leadPane.Label);
            Add(chip, "Lead · " + leadPane.Label, false, () => GoToPane(leadPane));
        }
        else
        {
            var closed = RosterChip(leadAgent, "Lead closed", _theme.Neutral, _theme.Stroke, 0.6, "Lead closed", null);
            ToolTipService.SetToolTip(closed, "The lead closed; nothing directs its sub-agents now. Its lines stay until the last of them closes.");
            Add(closed, "Lead closed", false, null);
        }
        foreach (var member in members)
        {
            var id = member.Descriptor.Id;
            var shown = member;
            if (_paneTeams.GetValueOrDefault(id) is { Turns: { } turns } team)
            {
                var pip = TeamSpine.Pip(turns.State, turns.Control);
                var role = team.Role ?? member.Label;
                var chip = RosterChip(member.Descriptor.AgentId, role + (pip == PipState.TakenOver ? " · User control" : ""), PipBrush(pip), pip == PipState.Blocked ? _theme.PanelDanger : _theme.Stroke,
                    pip == PipState.Exited ? 0.5 : 1, role + ", " + FollowerWords(team), () => GoToPane(shown), pip == PipState.Blocked ? 1.5 : 1);
                ToolTipService.SetToolTip(chip, role + " · " + FollowerWords(team));
                Add(chip, role + " · " + FollowerWords(team), pip == PipState.Blocked, () => GoToPane(shown));
            }
            else
            {
                var role = _orphans.TryGetValue(id, out var orphan) && orphan.Role.Length > 0 ? orphan.Role : member.Label;
                var chip = RosterChip(member.Descriptor.AgentId, role, member.IsRunning ? _theme.PanelSuccess : _theme.Neutral, _theme.Stroke, member.IsRunning ? 0.8 : 0.5,
                    role + ", not joined to its lead", () => GoToPane(shown));
                ToolTipService.SetToolTip(chip, TeamRejoin.Tip(NotJoinedReason(id)));
                Add(chip, role + " · Not joined to its lead", false, () => GoToPane(shown));
            }
        }
        _commsRosterBar.Visibility = Visibility.Visible;
        FitCommsRoster();
        // Chips just made may not have their template yet, so they are measured again once laid out.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FitCommsRoster);

        void Add(FrameworkElement chip, string words, bool blocked, Action? click)
        {
            _commsRosterChips.Add((chip, words, blocked, click));
            _commsRoster.Children.Add(chip);
        }
    }

    /// <summary>
    /// Keeps the roster to its lines (<see cref="CommsLayout.RosterRows"/>): the chips that fit, and a "+N" chip whose menu lists the
    /// rest by name and state, each going to its pane. While one of those needs the user it is edged in danger and carries a danger
    /// dot, which stays when the pointer is over it and the button draws its own edge. In a panel at the side, two sub-agents' chips
    /// share a line. Only a chip's words are ever cut, so its dot always shows.
    /// </summary>
    private void FitCommsRoster()
    {
        if (_commsRosterBar.Visibility != Visibility.Visible || _commsRosterChips.Count == 0) return;
        while (_commsRoster.Children.Count > _commsRosterChips.Count) _commsRoster.Children.RemoveAt(_commsRoster.Children.Count - 1);
        // Whole pixels, so rounding in the layout never wraps a chip counted as fitting.
        var available = Math.Floor(_commsRosterBar.ActualWidth - _commsRosterBar.Padding.Left - _commsRosterBar.Padding.Right);
        // Not laid out yet: its SizeChanged comes back here.
        if (available <= 0) return;
        var side = CommsAtSide;
        var rows = _commsRosterRows = CommsLayout.RosterRows(_commsDrawer.ActualHeight, side);
        var half = Math.Floor((available - _commsRoster.Spacing) / 2) - 1;
        for (var i = 0; i < _commsRosterChips.Count; i++)
        {
            _commsRosterChips[i].Chip.Visibility = Visibility.Visible;
            // The lead's chip is short as it is.
            if (side && i > 0) CapRosterChip(_commsRosterChips[i].Chip, half, CommsRosterLeastWords);
            else CapRosterChip(_commsRosterChips[i].Chip, available, 0);
        }
        // The widest "+N" this roster can need, at the text size in use: its content, its padding and its edge.
        var widest = MoreContent(_commsRosterChips.Count, true);
        widest.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var room = Math.Max(CommsRosterMoreWidth, Math.Ceiling(widest.DesiredSize.Width) + 17);
        var fit = CommsLayout.FitRows([.. _commsRosterChips.Select(item => item.Chip.DesiredSize.Width)], _commsRoster.Spacing, available, room, rows);
        var hidden = _commsRosterChips.Skip(fit).ToList();
        foreach (var item in hidden) item.Chip.Visibility = Visibility.Collapsed;
        if (hidden.Count == 0) return;
        // The first chip is cut rather than left out when even it does not fit.
        if (fit == 1 && rows == 1) CapRosterChip(_commsRosterChips[0].Chip, available - _commsRoster.Spacing - room, 0);
        var menu = new MenuFlyout();
        foreach (var (_, words, _, click) in hidden)
        {
            var item = new MenuFlyoutItem { Text = click is null ? words : "Go to " + words, IsEnabled = click is not null };
            if (click is not null)
            {
                item.Icon = new FontIcon { Glyph = "\uE72A", FontFamily = Theme.Icons };
                item.Click += (_, _) => click();
            }
            menu.Items.Add(item);
        }
        var waiting = hidden.Count(item => item.Blocked);
        var blocked = waiting > 0;
        var more = new Button
        {
            Content = MoreContent(hidden.Count, blocked), MinHeight = 24, MinWidth = 0, Padding = new Thickness(7, 1, 7, 1), CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(blocked ? 1.5 : 1), BorderBrush = blocked ? _theme.PanelDanger : _theme.Stroke, Background = _theme.Transparent, Flyout = menu
        };
        var tip = (hidden.Count == 1 ? "Show 1 more agent" : "Show " + hidden.Count + " more agents")
            + (waiting == 0 ? "" : waiting == 1 ? " · 1 needs attention" : " · " + waiting + " need attention");
        ToolTipService.SetToolTip(more, tip);
        AutomationProperties.SetName(more, tip + ": " + string.Join(", ", hidden.Select(item => item.Words)));
        _commsRoster.Children.Add(more);

        StackPanel MoreContent(int count, bool danger)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(_theme.BodyText("+" + count, 11));
            if (danger) row.Children.Add(Theme.Dot(_theme.PanelDanger, 6));
            row.Children.Add(Theme.Icon("\uE70D", 8, _theme.TextSecondary));
            return row;
        }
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

    /// <summary>A chip on the roster strip: a tile, words and a dot, edged; a click runs <paramref name="click"/>. One that goes nowhere is no button, so nothing draws it disabled and its tooltip still shows.</summary>
    private FrameworkElement RosterChip(string agentId, string text, Brush dot, Brush edge, double opacity, string name, Action? click, double thickness = 1)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (agentId.Length > 0) { var tile = _theme.AgentTile(ToolOfAgent(agentId), 14); tile.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(tile); }
        var words = _theme.BodyText(text, 11); words.MaxWidth = CommsRosterWords; words.TextTrimming = TextTrimming.CharacterEllipsis; words.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(words);
        if (HostBadge(Sic.Core.Hosts.HostLabels.Badge(HostOfAgent(agentId))) is { } badge) row.Children.Add(badge);
        var state = Theme.Dot(dot, 6);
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
/// A message card's route on one line: an icon and a name, an arrow, an icon and a name. The icons and the arrow keep their size;
/// when the names run out of room the role gives way first, down to <see cref="Least"/>, then the lead's name.
/// </summary>
internal sealed class RouteRow : Panel
{
    private const double Gap = 5, Least = 36;

    /// <summary>The child that is the sub-agent's role, and the one that is the lead's name.</summary>
    public required UIElement Role { get; init; }
    public required UIElement Lead { get; init; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var open = new Size(double.PositiveInfinity, double.PositiveInfinity);
        double fixedWidth = Gap * Math.Max(0, Children.Count - 1);
        foreach (var child in Children)
        {
            child.Measure(open);
            if (child != Role && child != Lead) fixedWidth += child.DesiredSize.Width;
        }
        double role = Role.DesiredSize.Width, lead = Lead.DesiredSize.Width, room = Math.Max(0, availableSize.Width - fixedWidth);
        if (role + lead > room)
        {
            role = Math.Min(role, Math.Max(Least, room - lead));
            lead = Math.Min(lead, Math.Max(0, room - role));
            Role.Measure(new Size(role, double.PositiveInfinity));
            Lead.Measure(new Size(lead, double.PositiveInfinity));
        }
        return new Size(Math.Min(availableSize.Width, fixedWidth + Role.DesiredSize.Width + Lead.DesiredSize.Width), Children.Max(child => child.DesiredSize.Height));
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
