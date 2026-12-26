using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

/// <summary>
/// Home's Continue recent work: the last sessions that can be opened (<see cref="RecentWork"/>), as a small card over New session. A click opens
/// one as the Sessions list does, resting until Resume. It is made of the catalog's records, which hold no transcript, and is not there
/// without a saved session, so not on a first run. Its cross turns it off (Settings → Layout → Continue recent work).
/// </summary>
internal sealed partial class MainWindow
{
    private Border? _recentHomeSlot;
    private Border? _recentCard;
    private StackPanel? _recentRows;
    private Button? _recentTitles;
    private int _recentAsked;
    /// <summary>The sessions the card lists.</summary>
    private IReadOnlyList<Conversation> _recentChosen = [];
    /// <summary>How long a folder may take to say whether it is there before its session is listed, or opened, all the same.</summary>
    private static readonly TimeSpan RecentFolderPatience = TimeSpan.FromSeconds(1);
    /// <summary>What the card was last asked for: the sessions open then. It is asked anew when that changes while Home shows.</summary>
    private string? _recentFor;

    /// <summary>The card's rows as (session, what the row says to the eye, what it says to a screen reader); empty while there is no card. For verification.</summary>
    internal IReadOnlyList<(string Key, string Shown, string Spoken)> RecentWorkShown => _recentCard is not { Visibility: Visibility.Visible } || _recentRows is null ? []
        : _recentRows.Children.OfType<Button>().Select(row => ((string)row.Tag, string.Join("\n", TextsIn((Grid)row.Content)), AutomationProperties.GetName(row) + "\n" + ToolTipService.GetToolTip(row))).ToList();

    private static IEnumerable<string> TextsIn(Panel panel) => panel.Children.SelectMany(child => child switch { TextBlock text => [text.Text], Panel inner => TextsIn(inner), _ => Array.Empty<string>() });

    private string RecentWorkSignature() => string.Join('\n', AllPanes.Select(pane => pane.ConversationKey).OfType<string>().Order(StringComparer.Ordinal)) + "\0" + string.Join('\n', HiddenAgents())
        + "\0" + string.Join('\n', HostsOn().Select(host => host.ToString()).Order(StringComparer.Ordinal));

    /// <summary>The distributions that are on in Settings → Agents.</summary>
    private HashSet<HostTarget> HostsOn() => (_preferences.WslHosts ?? []).Where(saved => saved.Enabled).Select(saved => saved.Host).ToHashSet();

    /// <summary>From the status line, which follows every tab that opens or closes: brings the card up to date if Home shows and what is open has changed.</summary>
    private void FollowRecentWork()
    {
        if (_welcome.Visibility != Visibility.Visible) { _recentFor = null; return; }
        if (_recentFor != RecentWorkSignature()) _ = RefreshRecentWorkAsync();
    }

    /// <summary>Brings the card up to date, while Home shows and Get set up does not stand there.</summary>
    internal async Task RefreshRecentWorkAsync()
    {
        if (_recentHomeSlot is null || _closing || _welcome.Visibility != Visibility.Visible) return;
        var asked = ++_recentAsked;
        _recentFor = RecentWorkSignature();
        IReadOnlyList<Conversation> chosen = [];
        if (_setupReady && _preferences.ShowRecentWork && _setupPanel is not { Visibility: Visibility.Visible })
        {
            var open = AllPanes.Select(pane => pane.ConversationKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var hidden = HiddenAgents();
            var names = new Dictionary<string, string>(_preferences.ConversationNames, StringComparer.Ordinal);
            var kept = new Dictionary<string, string>(_preferences.ConversationFolders, StringComparer.Ordinal);
            var on = HostsOn();
            // A host that is off and a folder that is gone leave the place to the next; each folder is looked for once.
            var gone = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            bool Opens(Conversation item)
            {
                if (!RecentWork.HostIsOn(item, on)) return false;
                var folder = item.WorkingDirectory is { Length: > 0 } recorded ? recorded : kept.GetValueOrDefault(item.Key);
                if (folder is null) return true;
                if (!gone.TryGetValue(folder, out var missing)) gone[folder] = missing = RecentWork.FolderGoneAsync(folder, FolderFinder, RecentFolderPatience).GetAwaiter().GetResult();
                return !missing;
            }
            try { chosen = await Task.Run(() => RecentWork.Choose(_catalog.Newest(hidden, names), open, hidden, Opens)); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("recent work: " + exception.Message); }
        }
        if (asked != _recentAsked || _closing) return;
        if (chosen.Count > 0 && _recentCard is null) _recentHomeSlot.Child = _recentCard = BuildRecentCard();
        _recentChosen = chosen;
        ShowRecentRows();
    }

    /// <summary>The card as its sessions and Hide titles have it, at once.</summary>
    private void ShowRecentRows()
    {
        if (_recentCard is null || _recentRows is null) return;
        // Rows that would say the same stay, and with them the keyboard's place on one.
        var rows = _recentChosen.Select(RecentRow).ToList();
        if (!rows.Select(AutomationProperties.GetName).SequenceEqual(_recentRows.Children.OfType<Button>().Select(AutomationProperties.GetName))
            || !rows.Select(row => row.Tag).SequenceEqual(_recentRows.Children.OfType<Button>().Select(row => row.Tag)))
        {
            _recentRows.Children.Clear();
            foreach (var row in rows) _recentRows.Children.Add(row);
        }
        PaintRecentTitles();
        _recentCard.Visibility = _recentChosen.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border BuildRecentCard()
    {
        var top = new Grid { ColumnSpacing = 2 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var heading = _theme.Heading("Continue recent work", 14);
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        heading.Margin = new Thickness(8, 0, 0, 0);
        top.Children.Add(heading);
        _recentTitles = _theme.IconButton(IconGlyph(0xE7B3), "Hide titles", 28, 13);
        _recentTitles.Click += (_, _) => SetHideRecentTitles(!_preferences.HideRecentTitles);
        Grid.SetColumn(_recentTitles, 1); top.Children.Add(_recentTitles);
        var close = _theme.IconButton(IconGlyph(0xE711), "Close", 28, 12);
        AutomationProperties.SetName(close, "Close recent work");
        close.Click += (_, _) => SetShowRecentWork(false);
        Grid.SetColumn(close, 2); top.Children.Add(close);
        _recentRows = new StackPanel { Spacing = 0 };
        var content = new StackPanel { Spacing = 4 };
        content.Children.Add(top); content.Children.Add(_recentRows);
        var card = new Border
        {
            Child = content, Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 8, 8), Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Center
        };
        // One width whatever its rows say, so the eye and the cross stay in place as titles come and go; less where Home has less room.
        void Fit() => card.Width = Math.Clamp(_welcome.ActualWidth - 32, 160, 400);
        _welcome.SizeChanged += (_, _) => Fit();
        Fit();
        return card;
    }

    /// <summary>The eye on the card: open while the titles show.</summary>
    private void PaintRecentTitles()
    {
        if (_recentTitles is null) return;
        var says = _preferences.HideRecentTitles ? "Show titles" : "Hide titles";
        _recentTitles.Content = Theme.Icon(IconGlyph(_preferences.HideRecentTitles ? 0xED1A : 0xE7B3), 13, _theme.TextSecondary);
        ToolTipService.SetToolTip(_recentTitles, says);
        AutomationProperties.SetName(_recentTitles, says);
    }

    private Button RecentRow(Conversation conversation)
    {
        HostPath.TrySplit(conversation.HistoryDirectory, out var host, out _);
        var agent = AgentName(conversation.AgentId);
        var title = RecentWork.Title(conversation.Title, agent, _preferences.HideRecentTitles);
        var folder = FolderOf(conversation) is { Length: > 0 } known ? Sic.Core.Teams.SeparateCopies.Label(known) ?? Paths.Leaf(HostPath.TrySplit(known, out _, out var native) && native is not null ? native : known) : null;
        var about = string.Join(" · ", new[] { folder, HostLabels.Badge(host), Paths.RelativeTime(conversation.UpdatedAt) }.OfType<string>());
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(_theme.AgentTile(conversation.AgentId, 16));
        var name = _theme.BodyText(title, 13); Grid.SetColumn(name, 1); row.Children.Add(name);
        var detail = _theme.Tertiary(about); detail.MaxWidth = 220; Grid.SetColumn(detail, 2); row.Children.Add(detail);
        var button = new Button
        {
            Content = row, Tag = conversation.Key, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = _theme.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(8, 6, 8, 6), MinHeight = 32, CornerRadius = new CornerRadius(4)
        };
        ToolTipService.SetToolTip(button, title + "\n" + agent + (about.Length > 0 ? " · " + about : ""));
        AutomationProperties.SetName(button, "Open " + title + (title.StartsWith(agent, StringComparison.Ordinal) ? "" : ", " + agent) + (about.Length > 0 ? ", " + about.Replace(" · ", ", ", StringComparison.Ordinal) : ""));
        button.Click += async (_, _) =>
        {
            try
            {
                // As it is now: since the card was drawn the session may have moved to another folder, or it, its host or its folder have gone.
                var saved = RecentWork.AsSaved(conversation, await Task.Run(() => _catalog.GetHeader(conversation.Key)));
                if (await WhyNotOpenedAsync(saved) is { } why) { await RefreshRecentWorkAsync(); NotifyBriefly("Session not opened", why); return; }
                await OpenConversationAsync(saved!);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { if (!_closing) ShowError(exception.Message); }
        };
        return button;
    }

    /// <summary>What keeps a listed session from being opened, by what is saved of it now, null when nothing is; null when nothing does.</summary>
    private async Task<string?> WhyNotOpenedAsync(Conversation? conversation)
    {
        if (conversation is null) return "It is no longer saved.";
        if (!RecentWork.HostIsOn(conversation, HostsOn())) return (HostPath.TrySplit(conversation.HistoryDirectory, out var host, out _) ? host?.Name : null) + " is off in Settings → Agents.";
        var folder = KnownFolder(conversation.WorkingDirectory, conversation.Key);
        return await RecentWork.FolderGoneAsync(folder, FolderFinder, RecentFolderPatience) ? "The folder does not exist: " + folder : null;
    }

    /// <summary>The card's cross, and Settings → Layout → Continue recent work.</summary>
    internal void SetShowRecentWork(bool on) { SetLayoutPreference(preferences => preferences.ShowRecentWork = on); _ = RefreshRecentWorkAsync(); }

    /// <summary>The card's eye: its rows with their titles, or without.</summary>
    internal void SetHideRecentTitles(bool on) { _preferences.HideRecentTitles = on; ShowRecentRows(); SavePreferences(); }
}
