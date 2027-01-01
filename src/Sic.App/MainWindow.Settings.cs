using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace Sic.App;

/// <summary>
/// Settings (SettingsTabs), a panel of the rail (MainWindow.SettingsPanel.cs), opening on the category
/// last shown: its page under the panel's header; and at the panel's foot a title bar with that category's glyph and name
/// over a strip of the eight categories' glyphs in equal columns, each cell keeping its place whatever is shown, the shown one lit with a short accent bar
/// under it, its tooltip giving the category's name and how it is set now (← → Home End along the strip, Ctrl+PageUp and
/// Ctrl+PageDown anywhere in Settings); and under the strip a search box pinned along the panel's foot that finds any registered
/// setting by its name, description or keywords, opens its category and the fold it is in, and marks it for a moment. The strip
/// and the search box never move or change shape; the hub and the page bar's back button and switcher they replace went on
/// December 18, 2026, and Quit, which sat at the hub's foot, is at General's foot and on the rail's Settings button's menu.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The theme cards and, under the theme buttons, the theme files that could not be used.</summary>
    private ThemePicker _themes = null!;
    private TextBlock _themeProblems => _themes.Problems;
    private ScrollViewer _settingsScroll = null!;
    /// <summary>Whether the scroller goes to its top as it is next loaded: what it shows was changed while it was out of the window's tree.</summary>
    private bool _settingsFromTop;

    /// <summary>One setting Settings search finds: its entry, the control it points at, and what opens the fold it sits in.</summary>
    private sealed record SettingsRegistration(SettingsEntry Entry, FrameworkElement Target, Action? Open);
    private readonly List<SettingsRegistration> _settingsEntries = [];
    private readonly Dictionary<string, StackPanel> _settingsPages = new(StringComparer.Ordinal);
    /// <summary>What the scroller shows: a category's page or search hits; <see cref="_settingsMarks"/> lies over it.</summary>
    private Border _settingsShown = null!;
    private Canvas _settingsMarks = null!;
    /// <summary>The title bar at the panel's foot, over the strip: the shown category's glyph and name, or what search shows.</summary>
    private Grid _settingsHeader = null!;
    private FontIcon _settingsHeaderIcon = null!;
    private TextBlock _settingsHeaderLabel = null!;
    /// <summary>
    /// The strip at the panel's foot, over the search box: a cell per category in equal columns, each in the same place whatever
    /// is shown, and under them the accent bar that marks the shown one.
    /// </summary>
    private Grid _settingsStrip = null!;
    private readonly Dictionary<string, (Button Cell, FontIcon Icon, TextBlock Summary)> _settingsStripCells = new(StringComparer.Ordinal);
    private Border _settingsStripBar = null!;
    private readonly TranslateTransform _settingsStripBarShift = new();
    private Storyboard? _settingsStripBarMotion;
    private double _settingsStripBarTarget;
    private AutoSuggestBox _settingsSearch = null!;
    /// <summary>The category whose page is shown, or null while search hits are.</summary>
    private string? _settingsCategory;
    /// <summary>While search shows its hits, the category to go back to when the search is cleared.</summary>
    private (bool Searching, string? Before) _settingsSearchState;
    private Action? _openThemeFiles;
    private TextBlock? _themeFilesSummary;
    private TextBlock? _consoleHostText;
    private bool _syncingExplorerMenuSwitch;

    /// <summary>The control a search hit last went to and marked, for verification.</summary>
    internal FrameworkElement? SettingsMarked { get; private set; }

    /// <summary>
    /// Controls a search marks with the accent outline alone, no wash: the agents' cards, whose icons (an agent's own logo, Grok's
    /// drawn only as it is) nothing is drawn over.
    /// </summary>
    private readonly HashSet<FrameworkElement> _outlinedMarks = [];

    /// <summary>What Settings shows now: a category's page or search hits.</summary>
    internal UIElement? SettingsShown => _settingsShown?.Child;

    private static string IconGlyph(int code) => ((char)code).ToString();

    /// <summary>
    /// Makes <paramref name="target"/> findable by Settings search under <paramref name="categoryId"/>; <paramref name="openFold"/>
    /// opens the folded card it sits in, if any, before it is brought into view.
    /// </summary>
    private void RegisterSetting(string categoryId, string header, FrameworkElement target, string? description = null, string? keywords = null, Action? openFold = null)
        => _settingsEntries.Add(new SettingsRegistration(new SettingsEntry(SettingsTabs.Normalize(categoryId), header, description, keywords), target, openFold));

    private Grid BuildSettingsPanel()
    {
        _settingsEntries.Clear();
        _outlinedMarks.Clear();
        _settingsPages.Clear();
        _teamNotifySwitches.Clear();
        _yoloSwitches.Clear();
        foreach (var id in SettingsTabs.Choices) _settingsPages[id] = new StackPanel { Spacing = 12, Padding = new Thickness(16, 12, 16, 16) };
        BuildGeneralSettings(_settingsPages[SettingsTabs.General]);
        BuildAppearanceSettings(_settingsPages[SettingsTabs.Appearance]);
        BuildLayoutSettings(_settingsPages[SettingsTabs.Layout]);
        BuildTerminalSettings(_settingsPages[SettingsTabs.Terminal]);
        BuildAlertSettings(_settingsPages[SettingsTabs.Alerts]);
        var agents = _settingsPages[SettingsTabs.Agents];
        BuildAgentsPage(agents);
        foreach (var definition in _preferences.Agents)
            if (_agentRows.TryGetValue(definition.Id, out var row))
            {
                var card = CardOn(agents, row.Switch);
                _outlinedMarks.Add(card);
                RegisterSetting(SettingsTabs.Agents, definition.Name, card, definition.Name + " on or off, its command and history folder", "agent install command history path " + definition.Id);
            }
        BuildSicTeamsPage(_settingsPages[SettingsTabs.Teams]);
        BuildAboutSettings(_settingsPages[SettingsTabs.About]);

        // Pages read from the top; search hits sit at the foot, just over the search box they answer (SearchSettings), so the
        // shown content's host is at least the viewport's height.
        _settingsShown = new Border { VerticalAlignment = VerticalAlignment.Top };
        _settingsMarks = new Canvas { IsHitTestVisible = false };
        var host = new Grid();
        host.Children.Add(_settingsShown); host.Children.Add(_settingsMarks);
        _settingsScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = host };
        _settingsScroll.SizeChanged += (_, args) => host.MinHeight = args.NewSize.Height;
        // A page chosen while another panel showed starts from its top too.
        _settingsScroll.Loaded += (_, _) =>
        {
            if (!_settingsFromTop) return;
            _settingsFromTop = false;
            _settingsScroll.ChangeView(null, 0, null, disableAnimation: true);
        };

        // Pinned along the panel's foot, beside the rail's Settings button.
        _settingsSearch = new AutoSuggestBox { PlaceholderText = "Search settings…", QueryIcon = new SymbolIcon(Symbol.Find), Margin = new Thickness(12, 6, 12, 10) };
        AutomationProperties.SetName(_settingsSearch, "Search settings");
        _settingsSearch.TextChanged += (_, args) => { if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) SearchSettings(_settingsSearch.Text); };
        _settingsSearch.QuerySubmitted += (_, _) => { if (MatchSettings(_settingsSearch.Text) is [var first, ..]) JumpToSetting(first); };
        _settingsSearch.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Key != VirtualKey.Escape || !_settingsSearchState.Searching && _settingsSearch.Text.Length == 0) return;
            LeaveSettingsSearch();
            args.Handled = true;
        }), handledEventsToo: true);

        // The pages straight under the panel's header, then the foot: the title bar (the category shown) over the strip of
        // categories over the search box.
        _settingsHeader = BuildSettingsHeader();
        _settingsStrip = BuildSettingsStrip();
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(_settingsScroll);
        var foot = new StackPanel();
        foot.Children.Add(_settingsHeader);
        foot.Children.Add(_settingsStrip);
        foot.Children.Add(_settingsSearch);
        var footBar = new Border { Child = foot, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, 1, 0, 0) };
        Grid.SetRow(footBar, 1); root.Children.Add(footBar);
        root.PreviewKeyDown += SettingsPreviewKeyDown;
        // Settings opens on the category last shown, General the first time.
        ShowSettingsTab(_preferences.SettingsTab, persist: false);
        return root;
    }

    /// <summary>The element of <paramref name="page"/> that holds <paramref name="element"/>: an agent's card, for its switch.</summary>
    private static FrameworkElement CardOn(Panel page, FrameworkElement element)
    {
        var current = element;
        while (current.Parent is FrameworkElement parent && !ReferenceEquals(parent, page)) current = parent;
        return current;
    }

    // ---- The title bar, the strip and moving between categories ----

    /// <summary>The title bar over the strip: the shown category's glyph, in the accent, and its name, or what search shows.</summary>
    private Grid BuildSettingsHeader()
    {
        var header = new Grid { ColumnSpacing = 8, Padding = new Thickness(16, 6, 16, 2), MinHeight = 32 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _settingsHeaderIcon = Theme.Icon(SettingsTabs.Glyph(SettingsTabs.General), 14, _theme.Accent);
        _settingsHeaderIcon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(_settingsHeaderIcon);
        _settingsHeaderLabel = _theme.BodyText("", 14, 600);
        _settingsHeaderLabel.VerticalAlignment = VerticalAlignment.Center;
        _settingsHeaderLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(_settingsHeaderLabel, 1); header.Children.Add(_settingsHeaderLabel);
        return header;
    }

    /// <summary>The title bar's words: the shown category's glyph and name, or, while search hits show, the query they answer.</summary>
    private void ShowSettingsTitle(string? query = null)
    {
        if (query is not null)
        {
            _settingsHeaderIcon.Visibility = Visibility.Collapsed;
            _settingsHeaderLabel.Text = "Results for “" + query.Trim() + "”";
            AutomationProperties.SetName(_settingsHeaderLabel, "Settings: " + _settingsHeaderLabel.Text);
            return;
        }
        var tab = _settingsCategory ?? SettingsTabs.Normalize(_preferences.SettingsTab);
        _settingsHeaderIcon.Glyph = SettingsTabs.Glyph(tab);
        _settingsHeaderIcon.Visibility = Visibility.Visible;
        _settingsHeaderLabel.Text = SettingsTabs.Label(tab);
        AutomationProperties.SetName(_settingsHeaderLabel, "Settings: " + SettingsTabs.Label(tab));
    }

    /// <summary>
    /// The strip: a cell per category in equal columns that never wrap, so each keeps its place at any panel width (about 30 px a
    /// cell at the narrowest panel), and under them a track for the short accent bar that marks the shown one. A cell's tooltip,
    /// above it, gives the category's name and how it is set now. The strip is one tab stop; ← → Home End move along it, opening
    /// each category as they go.
    /// </summary>
    private Grid BuildSettingsStrip()
    {
        var strip = new Grid { Padding = new Thickness(8, 2, 8, 0), TabFocusNavigation = KeyboardNavigationMode.Once };
        strip.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
        strip.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
        _settingsStripCells.Clear();
        for (var index = 0; index < SettingsTabs.Choices.Count; index++)
        {
            var id = SettingsTabs.Choices[index];
            strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var icon = Theme.Icon(SettingsTabs.Glyph(id), 16, _theme.TextSecondary);
            var cell = new Button
            {
                Content = icon, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(0), Margin = new Thickness(1, 0, 1, 0), MinWidth = 0,
                Background = _theme.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(4)
            };
            // Name and line, read again as the tooltip opens so it is never stale.
            var summary = _theme.Tertiary("");
            summary.Sized(11);
            summary.TextWrapping = TextWrapping.Wrap;
            summary.TextTrimming = TextTrimming.None;
            var words = new StackPanel { Spacing = 1, MaxWidth = 280 };
            words.Children.Add(_theme.BodyText(SettingsTabs.Label(id), 13, 600));
            words.Children.Add(summary);
            var tip = new ToolTip { Content = words };
            tip.Opened += (_, _) => summary.Text = SettingsSummary(id);
            ToolTipService.SetToolTip(cell, tip);
            ToolTipService.SetPlacement(cell, PlacementMode.Top);
            AutomationProperties.SetName(cell, SettingsTabs.Label(id) + " settings");
            AutomationProperties.SetPositionInSet(cell, index + 1);
            AutomationProperties.SetSizeOfSet(cell, SettingsTabs.Choices.Count);
            cell.Click += (_, _) => ShowSettingsTab(id);
            Grid.SetColumn(cell, index);
            strip.Children.Add(cell);
            _settingsStripCells[id] = (cell, icon, summary);
        }
        _settingsStripBar = new Border
        {
            Width = 16, Height = 3, CornerRadius = new CornerRadius(1.5), Background = _theme.Accent, Opacity = 0, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, RenderTransform = _settingsStripBarShift
        };
        Grid.SetRow(_settingsStripBar, 1); Grid.SetColumnSpan(_settingsStripBar, SettingsTabs.Choices.Count);
        strip.Children.Add(_settingsStripBar);
        strip.SizeChanged += (_, _) => PlaceSettingsStripBar(animate: false);
        // Back after another panel, at a size that may not have changed.
        strip.Loaded += (_, _) => PlaceSettingsStripBar(animate: false);
        strip.PreviewKeyDown += SettingsStripKeyDown;
        return strip;
    }

    /// <summary>
    /// The strip in step with what is shown: the shown category's cell lit in the accent's soft wash, its glyph in the accent, and
    /// the bar under it; no cell lit and no bar while search hits show.
    /// </summary>
    private void MarkSettingsStrip(bool animate)
    {
        foreach (var (id, item) in _settingsStripCells)
        {
            var lit = id == _settingsCategory;
            item.Cell.Background = lit ? _theme.AccentSoft : _theme.Transparent;
            item.Icon.Foreground = lit ? _theme.Accent : _theme.TextSecondary;
        }
        PlaceSettingsStripBar(animate);
    }

    /// <summary>
    /// The accent bar to the middle of the shown category's cell: sliding there (150 ms, eased out) when asked to and Settings →
    /// Motion permits, put there at once otherwise, and when it was hidden; hidden while search hits show.
    /// </summary>
    private void PlaceSettingsStripBar(bool animate)
    {
        if (_settingsStripBar is null) return;
        var index = _settingsCategory is { } shown ? IndexOfSettingsTab(shown) : -1;
        var width = _settingsStrip.ActualWidth - _settingsStrip.Padding.Left - _settingsStrip.Padding.Right;
        var running = _settingsStripBarMotion;
        _settingsStripBarMotion = null;
        // A slide cut short ends where it was going, and the next starts from there.
        if (running is not null) { running.Stop(); _settingsStripBarShift.X = _settingsStripBarTarget; }
        if (index < 0 || width <= 0) { _settingsStripBar.Opacity = 0; return; }
        var cell = width / SettingsTabs.Choices.Count;
        var target = _settingsStripBarTarget = index * cell + (cell - _settingsStripBar.Width) / 2;
        var wasHidden = _settingsStripBar.Opacity == 0;
        _settingsStripBar.Opacity = 1;
        if (!animate || wasHidden || !PanelSlides || !_settingsStrip.IsLoaded || Math.Abs(_settingsStripBarShift.X - target) < 0.5)
        {
            _settingsStripBarShift.X = target;
            return;
        }
        var slide = new DoubleAnimation
        {
            To = target, Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, _settingsStripBarShift);
        Storyboard.SetTargetProperty(slide, "X");
        var motion = new Storyboard();
        motion.Children.Add(slide);
        motion.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_settingsStripBarMotion, motion)) return;
            _settingsStripBarMotion = null;
            _settingsStripBarShift.X = target;
            motion.Stop();
        };
        _settingsStripBarMotion = motion;
        motion.Begin();
    }

    private static int IndexOfSettingsTab(string tab)
    {
        for (var i = 0; i < SettingsTabs.Choices.Count; i++) if (SettingsTabs.Choices[i] == tab) return i;
        return -1;
    }

    /// <summary>← and → (wrapping round), Home and End on a strip cell: the category beside, the first or the last, opened, its cell taking the keyboard.</summary>
    private void SettingsStripKeyDown(object sender, KeyRoutedEventArgs args)
    {
        var from = _settingsStripCells.FirstOrDefault(item => ReferenceEquals(item.Value.Cell, args.OriginalSource)).Key;
        if (from is null) return;
        string? to = args.Key switch
        {
            VirtualKey.Left => SettingsTabs.Step(from, -1),
            VirtualKey.Right => SettingsTabs.Step(from, 1),
            VirtualKey.Home => SettingsTabs.Choices[0],
            VirtualKey.End => SettingsTabs.Choices[^1],
            _ => null
        };
        if (to is null) return;
        ShowSettingsTab(to);
        _settingsStripCells[to].Cell.Focus(FocusState.Keyboard);
        args.Handled = true;
    }

    /// <summary>
    /// Shows a category's page from its top, its glyph and name in the title bar and its cell lit on the strip, and remembers it
    /// unless restoring; any search is cleared.
    /// </summary>
    internal void ShowSettingsTab(string tab, bool persist = true)
    {
        tab = SettingsTabs.Normalize(tab);
        EndSettingsSearch();
        _settingsCategory = tab;
        ShowSettingsTitle();
        MarkSettingsStrip(animate: SettingsOpen);
        // A start can fall back to Windows' console host after the panel was built.
        if (tab == SettingsTabs.About && _consoleHostText is { } host) host.Text = ConsoleHostLine();
        // The Antigravity plugin may have been installed or removed outside SicTerm since.
        if (tab == SettingsTabs.Teams) _sicTeamsRefresh?.Invoke();
        // The View menu may have turned a switch since.
        if (tab == SettingsTabs.Layout) SyncLayoutSwitches();
        // The agents' own settings may have changed since.
        if (tab == SettingsTabs.Appearance) RefreshTerminalBackground();
        ShowSettingsContent(_settingsPages[tab]);
        if (persist && _preferences.SettingsTab != tab) { _preferences.SettingsTab = tab; SavePreferences(); }
    }

    /// <summary>Shows a page or search hits: pages from the top, hits (<paramref name="atFoot"/>) just over the search box.</summary>
    private void ShowSettingsContent(UIElement content, bool atFoot = false)
    {
        _themes?.Forget();
        _settingsMarks.Children.Clear();
        _settingsShown.VerticalAlignment = atFoot ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        if (ReferenceEquals(_settingsShown.Child, content)) return;
        _settingsShown.Child = content;
        _settingsFromTop = !_settingsScroll.IsLoaded;
        if (!_settingsFromTop) _settingsScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>Verification: the category whose cell the strip lights (null while search hits show), and whether its bar shows.</summary>
    internal (string? Lit, bool Bar) SettingsStripMarked =>
        (_settingsStripCells.FirstOrDefault(item => ReferenceEquals(item.Value.Cell.Background, _theme.AccentSoft)).Key, _settingsStripBar.Opacity > 0);

    /// <summary>
    /// Ctrl+PageUp and Ctrl+PageDown, ahead of the controls, anywhere in Settings: the previous or next category (from search hits,
    /// next to the one search will go back to), the strip's cell for it taking the keyboard for the next step.
    /// </summary>
    private void SettingsPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.PageUp or VirtualKey.PageDown)) return;
        if ((Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) == 0) return;
        var delta = args.Key == VirtualKey.PageDown ? 1 : -1;
        var from = _settingsCategory ?? _settingsSearchState.Before ?? _preferences.SettingsTab;
        var to = SettingsTabs.Step(from, delta);
        ShowSettingsTab(to);
        _settingsStripCells[to].Cell.Focus(FocusState.Keyboard);
        args.Handled = true;
    }

    // ---- Live summaries ----

    /// <summary>One line saying how a category is set now, under its name in its strip cell's tooltip.</summary>
    internal string SettingsSummary(string category) => SettingsTabs.Normalize(category) switch
    {
        SettingsTabs.Appearance => ChosenTheme.Name + " · " + ChromeStyle.Label(_preferences.Chrome) + " chrome",
        SettingsTabs.Layout => "Panel " + SidebarSide.Label(_preferences.Sidebar).ToLowerInvariant() + " · tabs " + TabBarSide.Label(_preferences.TabBar).ToLowerInvariant()
            + (_preferences.SidebarAutoHide ? " · " + SidebarAutoHideMode.Summary(_preferences.SidebarAutoHideMode) : ""),
        SettingsTabs.Terminal => _preferences.FontFamily + " " + _preferences.FontSize + " · " + TerminalOptions.CursorLabel(_preferences.CursorStyle).ToLowerInvariant() + " cursor",
        SettingsTabs.Alerts => (_preferences.ReadyChime ? SoundCatalog.Find(_preferences.Sound).Name : "No sound") + " · sub-agent notifications " + (_preferences.TeamNotifications ? "on" : "off"),
        SettingsTabs.Agents => WindowsAgents.Count(agent => agent.IsOn) + " of " + WindowsAgents.Count + " agents on" + (_preferences.ShowUsageLimits ? " · usage limits shown" : ""),
        SettingsTabs.Teams => _preferences.AllowAgentTeams ? "On · " + TeamTiers.ShortLabel(TeamModeNow) : "Off",
        SettingsTabs.About => "Version " + (typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.0") + " · updates, data, shortcuts",
        _ => CloseAndMinimize.Label(_preferences.CloseAndMinimize) + " · " + (_preferences.ResumeAllOnLaunch ? "resume on launch" : "resume with F5")
    };

    /// <summary>Reads every strip cell's tooltip line again; nothing before the strip is built.</summary>
    private void RefreshSettingsSummaries()
    {
        foreach (var (id, item) in _settingsStripCells) item.Summary.Text = SettingsSummary(id);
    }

    // ---- Search ----

    /// <summary>The registered settings that match <paramref name="query"/>, best first.</summary>
    internal IReadOnlyList<(string Category, string Header)> SettingsSearchHits(string query) => MatchSettings(query).Select(hit => (hit.Entry.CategoryId, hit.Entry.Header)).ToList();

    private List<SettingsRegistration> MatchSettings(string? query) =>
        SettingsSearch.Match(_settingsEntries.Select(item => item.Entry), query).Select(hit => _settingsEntries.First(item => ReferenceEquals(item.Entry, hit))).ToList();

    /// <summary>
    /// Search as it is typed: the hits in place of the page, the title bar saying what they answer and no strip cell lit; or, once
    /// the box is empty, the category shown before. The strip and the box stay where they are either way.
    /// </summary>
    internal void SearchSettings(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) { LeaveSettingsSearch(); return; }
        if (!_settingsSearchState.Searching) _settingsSearchState = (true, _settingsCategory ?? SettingsTabs.Normalize(_preferences.SettingsTab));
        _settingsCategory = null;
        ShowSettingsTitle(query);
        MarkSettingsStrip(animate: false);
        ShowSettingsContent(SettingsHitList(query), atFoot: true);
    }

    /// <summary>The search cleared (Escape or an emptied box), and the category shown before it back.</summary>
    private void LeaveSettingsSearch()
    {
        var (searching, before) = _settingsSearchState;
        EndSettingsSearch();
        if (!searching) return;
        ShowSettingsTab(before ?? _preferences.SettingsTab, persist: false);
    }

    private void EndSettingsSearch()
    {
        _settingsSearchState = (false, null);
        if (_settingsSearch is { Text.Length: > 0 } box) box.Text = "";
    }

    /// <summary>The hits, flat: each with its category's glyph (the strip's), its category and name, and its description under them.</summary>
    private StackPanel SettingsHitList(string query)
    {
        var list = new StackPanel { Spacing = 2, Padding = new Thickness(8, 4, 8, 6) };
        var hits = MatchSettings(query);
        var count = _theme.Tertiary(hits.Count == 0 ? "No settings match" : hits.Count == 1 ? "1 setting" : hits.Count + " settings");
        count.Margin = new Thickness(8, 0, 8, 4);
        list.Children.Add(count);
        foreach (var hit in hits)
        {
            var words = new StackPanel { Spacing = 1 };
            var crumb = new TextBlock { FontFamily = Theme.Body, Foreground = _theme.Text, TextTrimming = TextTrimming.CharacterEllipsis }.Sized(13);
            crumb.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = SettingsTabs.Label(hit.Entry.CategoryId) + " › ", Foreground = _theme.TextSecondary });
            crumb.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = hit.Entry.Header, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            words.Children.Add(crumb);
            if (hit.Entry.Description is { Length: > 0 } description) words.Children.Add(_theme.Tertiary(description));
            var face = new Grid { ColumnSpacing = 10 };
            face.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            face.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var glyph = Theme.Icon(SettingsTabs.Glyph(hit.Entry.CategoryId), 14, _theme.TextSecondary);
            glyph.VerticalAlignment = VerticalAlignment.Top;
            glyph.Margin = new Thickness(0, 2, 0, 0);
            face.Children.Add(glyph);
            Grid.SetColumn(words, 1); face.Children.Add(words);
            var button = new Button
            {
                Content = face, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = _theme.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(6)
            };
            AutomationProperties.SetName(button, SettingsTabs.Label(hit.Entry.CategoryId) + ", " + hit.Entry.Header);
            button.Click += (_, _) => JumpToSetting(hit);
            list.Children.Add(button);
        }
        return list;
    }

    /// <summary>Settings search's hit by its category and name, gone to as a click on it goes (for verification).</summary>
    internal bool JumpToSetting(string category, string header)
    {
        var hit = _settingsEntries.FirstOrDefault(item => item.Entry.CategoryId == SettingsTabs.Normalize(category) && item.Entry.Header == header);
        if (hit is null) return false;
        JumpToSetting(hit);
        return true;
    }

    /// <summary>A hit's category opened, its fold opened, and the control brought into view and marked once laid out.</summary>
    private void JumpToSetting(SettingsRegistration hit)
    {
        ShowSettingsTab(hit.Entry.CategoryId);
        hit.Open?.Invoke();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _settingsScroll.UpdateLayout();
            // A control put away for now, such as the opacity sliders under a solid chrome, is left where it is.
            if (hit.Target.ActualHeight <= 0) return;
            hit.Target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.3 });
            MarkSetting(hit.Target);
        });
    }

    /// <summary>
    /// An accent outline and wash round the control a search went to, which fades after a little over a second; the outline alone
    /// round an agent's card (<see cref="_outlinedMarks"/>), drawn outside it, so nothing covers the agent's icon.
    /// </summary>
    private void MarkSetting(FrameworkElement target)
    {
        _settingsMarks.Children.Clear();
        Windows.Foundation.Rect bounds;
        try { bounds = target.TransformToVisual(_settingsMarks).TransformBounds(new Windows.Foundation.Rect(0, 0, target.ActualWidth, target.ActualHeight)); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return; }
        var accent = _theme.Accent.Color;
        var mark = new Border
        {
            Width = bounds.Width + 12, Height = bounds.Height + 8, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1.5),
            BorderBrush = _theme.Accent,
            Background = _outlinedMarks.Contains(target) ? null : new SolidColorBrush(Windows.UI.Color.FromArgb(0x26, accent.R, accent.G, accent.B))
        };
        Canvas.SetLeft(mark, bounds.X - 6); Canvas.SetTop(mark, bounds.Y - 4);
        _settingsMarks.Children.Add(mark);
        SettingsMarked = target;
        var fade = new DoubleAnimation { From = 1, To = 0, BeginTime = TimeSpan.FromMilliseconds(800), Duration = TimeSpan.FromMilliseconds(400) };
        Storyboard.SetTarget(fade, mark);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var story = new Storyboard();
        story.Children.Add(fade);
        story.Completed += (_, _) => _settingsMarks.Children.Remove(mark);
        story.Begin();
    }

    // ---- The pages ----

    /// <summary>General: starting and closing, the welcome tour and the setup guide, and quitting.</summary>
    private void BuildGeneralSettings(StackPanel page)
    {
        var count = page.Children.Count;
        BuildRunAtStartupSwitch(page);
        if (page.Children.Count > count) RegisterSetting(SettingsTabs.General, "Run at Startup", (FrameworkElement)page.Children[count], "SicTerm starts at sign-in to Windows", "startup sign in login boot autostart");
        var closeAndMinimize = new ComboBox { Header = "Close and minimize", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var choice in CloseAndMinimize.Choices) closeAndMinimize.Items.Add(new ComboBoxItem { Content = CloseAndMinimize.Label(choice), Tag = choice });
        closeAndMinimize.SelectedItem = closeAndMinimize.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == _preferences.CloseAndMinimize);
        closeAndMinimize.SelectionChanged += (_, _) => { if (closeAndMinimize.SelectedItem is ComboBoxItem { Tag: string choice }) SetCloseAndMinimize(choice); };
        var closeAndMinimizeRow = WithInfo(closeAndMinimize, "Close and minimize", "In the tray, SicTerm and your running sessions stay alive in the background.");
        RegisterSetting(SettingsTabs.General, "Close and minimize", closeAndMinimizeRow, "In the tray, SicTerm and its sessions keep running", "tray taskbar quit window minimize");
        page.Children.Add(closeAndMinimizeRow);
        count = page.Children.Count;
        BuildExplorerMenuSwitch(page);
        if (page.Children.Count > count) RegisterSetting(SettingsTabs.General, "Open in SicTerm Explorer Context Menu", (FrameworkElement)page.Children[count], "File Explorer's right-click menu on a folder", "explorer context menu right-click folder shell");
        var alwaysExitCleanly = new ToggleSwitch { Header = "Always exit cleanly", IsOn = _preferences.AlwaysExitCleanly };
        alwaysExitCleanly.Toggled += (_, _) => SetAlwaysExitCleanly(alwaysExitCleanly.IsOn);
        var alwaysExitCleanlyRow = WithInfo(alwaysExitCleanly, "Always exit cleanly", "Sends each running agent its exit command on close instead of asking first.");
        RegisterSetting(SettingsTabs.General, "Always exit cleanly", alwaysExitCleanlyRow, "Each agent gets its exit command on close, without a question", "exit quit close agents");
        page.Children.Add(alwaysExitCleanlyRow);
        var resumeAllOnLaunch = new ToggleSwitch { Header = "Resume sessions on launch", IsOn = _preferences.ResumeAllOnLaunch };
        resumeAllOnLaunch.Toggled += (_, _) => SetResumeAllOnLaunch(resumeAllOnLaunch.IsOn);
        var resumeAllOnLaunchRow = WithInfo(resumeAllOnLaunch, "Resume sessions on launch", "Reopens saved sessions live at startup.\n\nOff: tabs stay paused until you press F5.");
        RegisterSetting(SettingsTabs.General, "Resume sessions on launch", resumeAllOnLaunchRow, "Off: resume with F5", "restore reopen launch start F5");
        page.Children.Add(resumeAllOnLaunchRow);
        page.Children.Add(Section("Welcome"));
        // The first-run film and card again, with the tour over the live window from its card (docs/decisions/first-run.md).
        var welcome = Theme.IconTextButton(IconGlyph(0xE768), "Welcome tour", "The film shown on the first run, then a tour of the window");
        welcome.Click += async (_, _) => await ShowWelcomeAsync();
        RegisterSetting(SettingsTabs.General, "Welcome tour", welcome, "The first run's film, then a tour of the window", "first run film tour intro");
        // The two-step Get set up guide again, under the tour, so both fit the panel at its narrowest (MainWindow.SetupGuide.cs).
        var setupGuide = Theme.IconTextButton(IconGlyph(0xE713), "Get set up", "The setup guide: the shell and coding agents, then the lead agents and SicTeams");
        setupGuide.Click += async (_, _) => await ShowSetupGuideAsync();
        RegisterSetting(SettingsTabs.General, "Get set up", setupGuide, "The two-step setup guide: agents, then lead agents and SicTeams", "setup guide wizard onboarding install agents");
        var welcomeButtons = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Left };
        welcomeButtons.Children.Add(welcome);
        welcomeButtons.Children.Add(setupGuide);
        page.Children.Add(welcomeButtons);
        // Quit, as the tray menu's Quit does, asking about live agents first: at General's foot under a rule since the hub it sat
        // on gave way to the strip (December 18, 2026), and on the rail's Settings button's right-click menu.
        page.Children.Add(new Border { Height = 1, Background = _theme.Stroke, Margin = new Thickness(0, 4, 0, 0) });
        var quit = Theme.IconTextButton(IconGlyph(0xE7E8), "Quit SicTerm", "Quits as the tray menu's Quit does, asking about live agents first");
        quit.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(quit, "Quit SicTerm");
        quit.Click += async (_, _) => await CloseAsync();
        RegisterSetting(SettingsTabs.General, "Quit SicTerm", quit, "Quits as the tray menu's Quit does, asking about live agents first", "quit exit close shut down end");
        page.Children.Add(quit);
    }

    /// <summary>Appearance: the interface's text size, the chrome and its opacity, menu animation, then the theme cards and the theme files, folded.</summary>
    private void BuildAppearanceSettings(StackPanel page)
    {
        // The window's text first: it is what the rest is read by.
        var text = ChoiceBox(SettingsTabs.Appearance, "Interface text size", InterfaceText.Choices, InterfaceText.Label, () => _preferences.InterfaceText, SetInterfaceText,
            "The bars, the panels, the tabs, the pane headers and the dialogs, on top of Windows' own text size. The terminals' font has a size of its own, under Terminal.", "font scale zoom bigger larger smaller accessibility readable",
            "Scales panels, tabs, headers, and dialogs on top of Windows text scaling.\n\nTerminal font size is under Terminal & Shell.");
        page.Children.Add(text);
        var chrome = new ComboBox { Header = "Chrome", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var style in ChromeStyle.Choices) chrome.Items.Add(new ComboBoxItem { Content = ChromeStyle.Label(style), Tag = style });
        chrome.SelectedItem = chrome.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == _preferences.Chrome);
        chrome.SelectionChanged += (_, _) => { if (chrome.SelectedItem is ComboBoxItem { Tag: string style }) SetChrome(style); };
        var chromeRow = WithInfo(chrome, "Chrome", "Solid is opaque.\n\nFrosted blurs the desktop behind SicTerm (solid over Remote Desktop).\n\nClear shows the desktop straight through.");
        RegisterSetting(SettingsTabs.Appearance, "Chrome", chromeRow, "Solid, Frosted or Clear: how much of the desktop shows through", "transparency transparent acrylic mica frosted clear solid see-through");
        page.Children.Add(chromeRow);
        page.Children.Add(ChoiceBox(SettingsTabs.Appearance, "Terminal background", TerminalBackground.Choices, TerminalBackground.Label, () => _preferences.TerminalBackground, SetTerminalBackground,
            "Dark or Light. Each agent uses its own light theme in a light terminal; its settings files stay as they are.", "light dark white mode theme color colour terminal agent",
            "In Light mode, each agent uses its own light theme without changing your agent config files."));
        _terminalBackgroundFacts = _theme.Caption("");
        _terminalBackgroundFacts.TextWrapping = TextWrapping.Wrap;
        page.Children.Add(_terminalBackgroundFacts);
        ShowTerminalBackgroundFacts();
        // Under a frosted or clear chrome only, each applied as its slider moves (MainWindow.Opacity.cs).
        _opacityRows.Clear();
        _terminalOpacitySlider = OpacityRow("Terminal opacity", TerminalOpacity.Min, TerminalOpacity.Max, _preferences.TerminalOpacity, SetTerminalOpacity,
            null, out _terminalOpacityValue, "Terminal background transparency; text stays solid.\n\nCtrl+Shift+scroll over a terminal adjusts this too.");
        RegisterSetting(SettingsTabs.Appearance, "Terminal opacity", _opacityRows[^1], "The terminals' background, under a Frosted or Clear chrome", "transparency see-through wheel");
        _barOpacitySlider = OpacityRow("Bar and panel opacity", BarOpacity.Min, BarOpacity.Max, _preferences.BarOpacity, SetBarOpacity,
            "The sidebar, the panel, the tab strip and the status bar.", out _barOpacityValue);
        RegisterSetting(SettingsTabs.Appearance, "Bar and panel opacity", _opacityRows[^1], "The sidebar, panel, tab strip and status bar, under a Frosted or Clear chrome", "transparency see-through sidebar");
        ShowOpacityRows();

        Slider OpacityRow(string header, int minimum, int maximum, int value, Action<int> set, string? explanation, out TextBlock shown, string? info = null)
        {
            var slider = new Slider
            {
                Header = header, Minimum = minimum, Maximum = maximum, StepFrequency = 1, SmallChange = 1, LargeChange = 5,
                Value = value, IsThumbToolTipEnabled = false
            };
            slider.ValueChanged += (_, args) => set((int)Math.Round(args.NewValue));
            // Null for one whose (i) says it.
            if (explanation is not null) Explain(slider, explanation);
            shown = _theme.Caption(value + "%");
            shown.VerticalAlignment = VerticalAlignment.Bottom;
            shown.Margin = new Thickness(0, 0, 0, 8);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(slider);
            Grid.SetColumn(shown, 1); row.Children.Add(shown);
            if (info is not null) AddRowInfo(row, header, info);
            page.Children.Add(row);
            _opacityRows.Add(row);
            return slider;
        }
        var motion = new ComboBox { Header = "Menu Animation", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var choice in MotionSetting.Choices) motion.Items.Add(new ComboBoxItem { Content = MotionSetting.Label(choice), Tag = choice });
        motion.SelectedItem = motion.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == _preferences.Motion);
        motion.SelectionChanged += (_, _) => { if (motion.SelectedItem is ComboBoxItem { Tag: string choice }) SetMotion(choice); };
        var motionRow = WithInfo(motion, "Menu Animation", "Panel slide animations and the brief pulse on a finished session's dot.");
        RegisterSetting(SettingsTabs.Appearance, "Menu Animation", motionRow, "How the panel opens and shuts, and whether the dot of a session that has just finished swells once", "motion animation reduce effects pulse");
        page.Children.Add(motionRow);

        // The themes last, since their cards take several screens: a card for every theme family (ThemePicker), and over them the
        // switch that lets Windows pick between its light and its dark one.
        var themes = new StackPanel { Spacing = 8 };
        themes.Children.Add(_theme.BodyText("Theme"));
        var match = _matchWindows = new ToggleSwitch { OnContent = "Match Windows", OffContent = "Match Windows", IsOn = _preferences.MatchWindows, MinHeight = 0 };
        AutomationProperties.SetName(match, "Match Windows");
        match.Toggled += (_, _) => SetMatchWindows(match.IsOn);
        var matchRow = WithInfo(match, "Match Windows", "Follows Windows light or dark mode.\n\nSingle-variant themes stay as they are.", VerticalAlignment.Center);
        themes.Children.Add(matchRow);
        _themes = new ThemePicker(_theme, () => LightTerminals ? ThemeCatalog.LightTerminal : ThemeCatalog.Terminal, ChooseTheme, PreviewTheme, EndThemePreview);
        FillThemePicker();
        themes.Children.Add(_themes);
        RegisterSetting(SettingsTabs.Appearance, "Theme", themes, "The colors of the window, its bars and panels", "color colour dark light palette swatch accent preview card");
        RegisterSetting(SettingsTabs.Appearance, "Match Windows", matchRow, "The theme's light or dark variant, as Windows' apps are", "theme mode dark light system automatic follow");
        page.Children.Add(themes);
        RefreshThemePicker();

        // Themes as files (docs/decisions/theme-files.md): a theme of the user's own is a .json file in the themes folder, listed
        // after the built-in ones. Export writes the chosen theme there as a complete starting point. Folded, and opened when a
        // file could not be used, so its problem is in view.
        var files = new StackPanel();
        var (filesCard, filesSummary, openFiles) = SettingsFoldingCard("Theme files & export", files,
            () => "Custom themes are .json files in the Themes folder.\n\nUse Export for a starter copy, edit it, then Reload.");
        _themeFilesSummary = filesSummary;
        _openThemeFiles = openFiles;
        var themeTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var themesFolder = Theme.IconTextButton(IconGlyph(0xE8B7), "Themes");
        themesFolder.Click += (_, _) => OpenThemesFolder();
        var reloadThemes = Theme.IconTextButton(IconGlyph(0xE72C), "Reload");
        reloadThemes.Click += (_, _) => ReloadThemes(notify: true);
        var copyTheme = Theme.IconTextButton(IconGlyph(0xE8C8), "Export", "Save this theme as a .json file to edit");
        copyTheme.Click += (_, _) => CopyThemeToFile();
        themeTools.Children.Add(themesFolder); themeTools.Children.Add(reloadThemes); themeTools.Children.Add(copyTheme);
        files.Children.Add(themeTools);
        files.Children.Add(_themes.Problems);
        RegisterSetting(SettingsTabs.Appearance, "Themes folder", themesFolder, "The folder theme files are read from", "json custom theme files", openFiles);
        RegisterSetting(SettingsTabs.Appearance, "Reload themes", reloadThemes, "Read the themes folder again", "json custom theme files refresh", openFiles);
        RegisterSetting(SettingsTabs.Appearance, "Export theme", copyTheme, "Save this theme as a .json file to edit", "json custom copy theme file", openFiles);
        page.Children.Add(filesCard);
        RefreshThemeProblems();
    }

    /// <summary>Layout: where the panel and the tabs are, the sidebar's rows and the tabs' widths, and the panes' highlight and zoom.</summary>
    private void BuildLayoutSettings(StackPanel page)
    {
        var sidebar = new ComboBox { Header = "Side Panel", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var side in SidebarSide.Choices) sidebar.Items.Add(new ComboBoxItem { Content = SidebarSide.Label(side), Tag = side });
        sidebar.SelectedItem = sidebar.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == _preferences.Sidebar);
        sidebar.SelectionChanged += (_, _) => { if (sidebar.SelectedItem is ComboBoxItem { Tag: string side }) SetSidebarSide(side); };
        RegisterSetting(SettingsTabs.Layout, "Side Panel", sidebar, "The side of the window the rail and its panel are on", "sidebar rail left right");
        page.Children.Add(sidebar);
        var autoHide = new ComboBox { Header = "Autohide sidebar", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var mode in SidebarAutoHideMode.Choices) autoHide.Items.Add(new ComboBoxItem { Content = SidebarAutoHideMode.Label(mode), Tag = mode });
        autoHide.SelectedItem = autoHide.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == _preferences.SidebarAutoHideMode);
        autoHide.SelectionChanged += (_, _) => { if (autoHide.SelectedItem is ComboBoxItem { Tag: string mode }) SetSidebarAutoHide(mode); };
        var autoHideRow = WithInfo(autoHide, "Autohide sidebar", "Hides until your mouse reaches the edge.\n\nRail only hides when the panel is closed; Rail & open panel hides both.");
        RegisterSetting(SettingsTabs.Layout, "Autohide sidebar", autoHideRow, "What hides until the pointer reaches the edge: nothing, the rail, or the rail and an open panel", "rail panel hide auto-hide overlay full screen");
        page.Children.Add(autoHideRow);
        var tabBar = new ComboBox { Header = "Tabs", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var side in TabBarSide.Choices) tabBar.Items.Add(new ComboBoxItem { Content = TabBarSide.Label(side), Tag = side });
        tabBar.SelectedItem = tabBar.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == _preferences.TabBar);
        tabBar.SelectionChanged += (_, _) => { if (tabBar.SelectedItem is ComboBoxItem { Tag: string side }) SetTabBarSide(side); };
        var tabBarRow = WithInfo(tabBar, "Tabs", "Bottom moves tabs, pane headers, and window buttons to the bottom edge and drops the top title bar.");
        RegisterSetting(SettingsTabs.Layout, "Tabs", tabBarRow, "The edge the tabs, pane headers and window buttons are on", "tab bar strip top bottom title bar edge");
        page.Children.Add(tabBarRow);

        // The sidebar's rows and the tabs' widths. The page draws no preview of its own: the Agent Workspaces panel's View menu has the
        // same switches, where the rows are seen as they change.
        page.Children.Add(Section("Sidebar & tabs"));
        // The switches and the Agent Workspaces panel's View menu share the setters; each shows the other's change (SyncLayoutSwitches).
        _layoutSwitches.Clear();
        void LayoutSwitch(string key, string header, bool on, Action<bool> set, string explanation, string keywords, string info)
        {
            var toggle = new ToggleSwitch { Header = header, IsOn = on };
            toggle.Toggled += (_, _) => { if (!_syncingLayoutSwitches) set(toggle.IsOn); };
            var row = WithInfo(toggle, header, info);
            RegisterSetting(SettingsTabs.Layout, header, row, explanation, keywords);
            _layoutSwitches[key] = toggle;
            page.Children.Add(row);
        }
        LayoutSwitch(nameof(AppPreferences.AutoNameSessions), "Auto-name sessions", _preferences.AutoNameSessions, SetAutoNameSessions,
            "A session not renamed takes its title from its agent's history or the terminal's title; a name given by hand always wins", "title rename auto name session",
            "Names sessions from agent history or the terminal title.\n\nManual names always win.");
        page.Children.Add(ChoiceBox(SettingsTabs.Layout, "Interface density", InterfaceDensity.Choices, InterfaceDensity.Label, () => _preferences.InterfaceDensity, SetInterfaceDensity,
            "The sidebar's rows and the pane headers. Compact: one line for each session. Comfortable: a quieter second line. Spacious: more room round both.", "sidebar rows two-line second line compact spacing height",
            "Compact fits sessions on one line.\n\nComfortable adds a second detail line.\n\nSpacious adds extra padding."));
        page.Children.Add(ChoiceBox(SettingsTabs.Layout, "Sidebar details", SidebarDetail.Choices, SidebarDetail.Label, () => _preferences.SidebarDetail, SetSidebarDetail,
            "What a session's row says beside its name. Smart: the two most useful of what it waits for, where it runs, its folder and its model. Detailed: all of them. Minimal: only that it waits or failed.", "sidebar second line model status host folder",
            "Extra info shown per session.\n\nSmart: top two of status, host, folder, or model.\n\nDetailed: all of them.\n\nMinimal: waiting or failed only."));
        LayoutSwitch(nameof(AppPreferences.ShowAgentNames), "Show agent names", _preferences.ShowAgentNames, SetShowAgentNames,
            "The agent's name after a session's details; its icon shows it either way", "sidebar agent name icon label",
            "Adds the agent's name next to session details.\n\nIts icon always shows either way.");
        LayoutSwitch(nameof(AppPreferences.ShowSubfolderNames), "Show subfolder names", _preferences.ShowSubfolderNames, SetShowSubfolderNames,
            // SidebarRows.Subfolder: the folder's own name (its leaf), and every session's in Scratch, which has no folder.
            "Shows the session's folder name when it differs from its workspace folder, on the second line or, with Compact density, at the right. Scratch shows each session's folder name.",
            "folder label subfolder workspace root path redundant sidebar scratch",
            "Shows a session's folder when it isn't the workspace root (always shown in Scratch).");
        LayoutSwitch(nameof(AppPreferences.HideEmptyWorkspaces), "Hide inactive workspaces", _preferences.HideEmptyWorkspaces, SetHideEmptyWorkspaces,
            "Agent Workspaces leaves out workspaces with no open tabs, but for the one shown; Folders still lists every folder", "empty inactive workspace hide show all",
            "Hides workspaces with no open tabs from Agent Workspaces, except the current one.\n\nFolders still lists everything.");
        LayoutSwitch(nameof(AppPreferences.ExpandSelectedTab), "Expand selected tab", _preferences.ExpandSelectedTab, SetExpandSelectedTab,
            "The selected tab widens to show more of its title; the others keep the usual width", "tab width title compact",
            "Widens the active tab to show more of its title.");
        page.Children.Add(Section("Home"));
        LayoutSwitch(nameof(AppPreferences.ShowRecentWork), "Continue recent work", _preferences.ShowRecentWork, SetShowRecentWork,
            "Home lists the last three sessions that are not open. A click opens one, and it rests until Resume. The eye on the list hides the titles.", "home recent sessions last continue privacy titles",
            "Shows your last 3 unopened sessions on the empty Home screen.\n\nClick one to reopen it paused; the eye icon masks titles.");

        page.Children.Add(Section("Panes"));
        // The color that marks where the keyboard and a search are: the active pane's border and the match find is on
        // (MainWindow.PaneBorderColor.cs).
        var highlightRow = new Grid { ColumnSpacing = 8 };
        highlightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        highlightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        highlightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var highlightLabel = new TextBlock { Text = "Highlight color", VerticalAlignment = VerticalAlignment.Center }.Sized(14);
        highlightRow.Children.Add(highlightLabel);
        var paneBorderColor = BuildPaneBorderColorButton();
        Grid.SetColumn(paneBorderColor, 1); highlightRow.Children.Add(paneBorderColor);
        AddRowInfo(highlightRow, "Highlight color", "Color of the active pane border and the current Find match.", VerticalAlignment.Center);
        RegisterSetting(SettingsTabs.Layout, "Highlight color", highlightRow, "The border of the active pane and the match find is on", "accent focus border find color colour");
        page.Children.Add(highlightRow);
        // Whole pixels on a slider with the width beside it, applied as it moves (docs/decisions/pane-border.md). While the slider
        // has the keyboard, the pane with the keyboard before it wears the border even alone in its tab, so the width shows.
        var paneBorder = _paneBorderSlider = new Slider
        {
            Header = "Session Indicator Width", Minimum = PaneBorder.Min, Maximum = PaneBorder.Max, StepFrequency = 1, SmallChange = 1, LargeChange = 1,
            Value = _preferences.PaneBorderWidth, IsThumbToolTipEnabled = false
        };
        paneBorder.ValueChanged += (_, args) => SetPaneBorder((int)Math.Round(args.NewValue));
        paneBorder.GotFocus += (_, _) => PreviewPaneBorder(true);
        paneBorder.LostFocus += (_, _) => PreviewPaneBorder(false);
        _paneBorderValue = _theme.Caption(PaneBorder.Label(_preferences.PaneBorderWidth));
        _paneBorderValue.VerticalAlignment = VerticalAlignment.Bottom;
        _paneBorderValue.Margin = new Thickness(0, 0, 0, 8);
        var paneBorderRow = new Grid { ColumnSpacing = 8 };
        paneBorderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        paneBorderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        paneBorderRow.Children.Add(paneBorder);
        Grid.SetColumn(_paneBorderValue, 1); paneBorderRow.Children.Add(_paneBorderValue);
        AddRowInfo(paneBorderRow, "Session Indicator Width", "Border thickness around the active pane in a split tab.");
        RegisterSetting(SettingsTabs.Layout, "Session Indicator Width", paneBorderRow, "The accent line round the pane that has the keyboard", "pane border width ring focus");
        page.Children.Add(paneBorderRow);
        // The zoomed pane's card (Ctrl+Shift+Z, MainWindow.Zoom.cs): its share of the terminal area, applied at once.
        var zoomSize = new Slider
        {
            Header = "Zoomed pane size", Minimum = PaneZoom.MinPercent, Maximum = PaneZoom.MaxPercent, StepFrequency = 5, SmallChange = 5, LargeChange = 10,
            Value = _preferences.PaneZoomPercent, IsThumbToolTipEnabled = false
        };
        zoomSize.ValueChanged += (_, args) => SetPaneZoom((int)Math.Round(args.NewValue));
        _paneZoomValue = _theme.Caption(PaneZoom.PercentLabel(_preferences.PaneZoomPercent));
        _paneZoomValue.VerticalAlignment = VerticalAlignment.Bottom;
        _paneZoomValue.Margin = new Thickness(0, 0, 0, 8);
        var zoomSizeRow = new Grid { ColumnSpacing = 8 };
        zoomSizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        zoomSizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        zoomSizeRow.Children.Add(zoomSize);
        Grid.SetColumn(_paneZoomValue, 1); zoomSizeRow.Children.Add(_paneZoomValue);
        AddRowInfo(zoomSizeRow, "Zoomed pane size", "Card size when zooming a pane with Ctrl+Shift+Z.");
        RegisterSetting(SettingsTabs.Layout, "Zoomed pane size", zoomSizeRow, "The zoomed pane's card, as a share of the room the panes have", "zoom Ctrl+Shift+Z card focus");
        page.Children.Add(zoomSizeRow);
    }

    /// <summary>Terminal & Shell: the font and cursor, PowerShell, and scrollback and the clipboard, folded.</summary>
    private void BuildTerminalSettings(StackPanel page)
    {
        var font = new ComboBox { Header = "Font family", IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var candidate in TerminalOptions.FontFamilies) font.Items.Add(candidate);
        font.Text = _preferences.FontFamily;
        if (font.Items.Contains(_preferences.FontFamily)) font.SelectedItem = _preferences.FontFamily;
        font.SelectionChanged += async (_, _) => { if (font.SelectedItem is string chosen) await ApplyFontAsync(chosen, _preferences.FontSize); };
        font.TextSubmitted += async (_, args) => { args.Handled = true; await ApplyFontAsync(args.Text, _preferences.FontSize); };
        Explain(font, "Or type any installed font");
        RegisterSetting(SettingsTabs.Terminal, "Font family", font, "The terminals' font; any installed font can be typed", "typeface monospace cascadia");
        page.Children.Add(font);
        var size = new NumberBox { Header = "Font size", Minimum = TerminalOptions.MinFontSize, Maximum = TerminalOptions.MaxFontSize, Value = _preferences.FontSize, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, SmallChange = 1 };
        size.ValueChanged += async (_, args) => { if (double.IsFinite(args.NewValue) && (int)args.NewValue != _preferences.FontSize) await ApplyFontAsync(_preferences.FontFamily, (int)args.NewValue); };
        _fontSizeBox = size;
        RegisterSetting(SettingsTabs.Terminal, "Font size", size, "In every terminal; Ctrl+wheel changes it too", "text size zoom points");
        page.Children.Add(size);
        var cursor = new ComboBox { Header = "Cursor", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var style in TerminalOptions.CursorStyles) cursor.Items.Add(new ComboBoxItem { Content = TerminalOptions.CursorLabel(style), Tag = style });
        cursor.SelectedItem = cursor.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == _preferences.CursorStyle);
        cursor.SelectionChanged += async (_, _) => { if (cursor.SelectedItem is ComboBoxItem { Tag: string style }) await ApplyTerminalOptionsAsync(preferences => preferences.CursorStyle = style); };
        RegisterSetting(SettingsTabs.Terminal, "Cursor", cursor, "The terminal cursor's shape", "caret block bar underline");
        page.Children.Add(cursor);
        var blink = new ToggleSwitch { Header = "Cursor blink", IsOn = _preferences.CursorBlink };
        blink.Toggled += async (_, _) => await ApplyTerminalOptionsAsync(preferences => preferences.CursorBlink = blink.IsOn);
        RegisterSetting(SettingsTabs.Terminal, "Cursor blink", blink, "Whether the terminal cursor blinks", "caret flash");
        page.Children.Add(blink);
        AddDefaultPaneView(page);
        // PowerShell, a card like an agent's (MainWindow.Setup.cs); under Agents until it joined the terminal's settings.
        var count = page.Children.Count;
        BuildShellSection(page);
        if (page.Children.Count > count)
        {
            _outlinedMarks.Add((FrameworkElement)page.Children[^1]);
            RegisterSetting(SettingsTabs.Terminal, "PowerShell", (FrameworkElement)page.Children[^1], "Which PowerShell SicTerm runs, Install while 7 is missing, and extra arguments for PowerShell tabs", "shell pwsh powershell 7 arguments install");
        }

        var clipboard = new StackPanel();
        var (clipboardCard, clipboardSummary, openClipboard) = SettingsFoldingCard("Scrollback & clipboard", clipboard);
        void ClipboardSummary() => clipboardSummary.Text = _preferences.Scrollback.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) + " lines · copy on select " + (_preferences.CopyOnSelect ? "on" : "off");
        var scrollback = new NumberBox
        {
            Header = "Scrollback lines per pane", Minimum = TerminalOptions.MinScrollback, Maximum = TerminalOptions.MaxScrollback, Value = _preferences.Scrollback,
            SmallChange = 1000, LargeChange = 10000, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };
        scrollback.ValueChanged += async (_, args) =>
        {
            if (double.IsFinite(args.NewValue) && (int)args.NewValue != _preferences.Scrollback) await ApplyTerminalOptionsAsync(preferences => preferences.Scrollback = (int)args.NewValue);
            ClipboardSummary();
        };
        var scrollbackRow = WithInfo(scrollback, "Scrollback lines per pane", "How many lines of terminal history each pane keeps.");
        RegisterSetting(SettingsTabs.Terminal, "Scrollback lines per pane", scrollbackRow, "How many lines each pane keeps to scroll back through", "history buffer lines", openClipboard);
        clipboard.Children.Add(scrollbackRow);
        var copyOnSelect = new ToggleSwitch { Header = "Copy on select", IsOn = _preferences.CopyOnSelect };
        copyOnSelect.Toggled += async (_, _) => { await ApplyTerminalOptionsAsync(preferences => preferences.CopyOnSelect = copyOnSelect.IsOn); ClipboardSummary(); };
        RegisterSetting(SettingsTabs.Terminal, "Copy on select", copyOnSelect, "Selected terminal text goes to the clipboard at once", "clipboard selection copy", openClipboard);
        clipboard.Children.Add(copyOnSelect);
        var programCopy = new ToggleSwitch { Header = "Let programs copy without a click or key", IsOn = _preferences.ProgramCopyUnasked };
        programCopy.Toggled += (_, _) => { _preferences.ProgramCopyUnasked = programCopy.IsOn; SavePreferences(); };
        var programCopyRow = WithInfo(programCopy, "Let programs copy without a click or key", "Lets terminal apps copy straight to your clipboard.\n\nOff: asks you to click Copy first.");
        RegisterSetting(SettingsTabs.Terminal, "Let programs copy without a click or key", programCopyRow, "Off: such a copy waits for Copy on its notice", "clipboard OSC 52 program copy", openClipboard);
        clipboard.Children.Add(programCopyRow);
        var confirmPaste = _confirmPasteSwitch = new ToggleSwitch { Header = "Confirm multi-line pastes into PowerShell", IsOn = _preferences.ConfirmMultiLinePaste };
        confirmPaste.Toggled += (_, _) => SetConfirmMultiLinePaste(confirmPaste.IsOn);
        var confirmPasteRow = WithInfo(confirmPaste, "Confirm multi-line pastes into PowerShell", "Warns before multi-line pastes, since PowerShell runs each line immediately.");
        RegisterSetting(SettingsTabs.Terminal, "Confirm multi-line pastes into PowerShell", confirmPasteRow, "PowerShell runs each pasted line at once", "clipboard paste lines", openClipboard);
        clipboard.Children.Add(confirmPasteRow);
        ClipboardSummary();
        page.Children.Add(clipboardCard);
    }

    /// <summary>Alerts: the sound a turn that ends rings, the one of an agent that needs the user, and the notification a sub-agent waiting on the user sends.</summary>
    private void BuildAlertSettings(StackPanel page)
    {
        var count = page.Children.Count;
        BuildSoundSettings(page);
        RegisterSetting(SettingsTabs.Alerts, "Sound", (FrameworkElement)page.Children[count], "Plays when an agent is ready; None turns it off", "chime ready ding wav audio ring");
        const string needs = "Sound when an agent needs input, even while SicTerm is active";
        var attention = new ToggleSwitch { Header = needs, IsOn = _preferences.AttentionChime };
        attention.Toggled += (_, _) => SetAttentionChime(attention.IsOn);
        var attentionRow = WithInfo(attention, needs, "A sound of its own for a prompt, a usage limit or a failure.\n\nThe pane you are using waits 10 seconds for your answer first. Silent while Sound is None.");
        RegisterSetting(SettingsTabs.Alerts, needs, attentionRow, "A prompt, a usage limit or a failure sounds at once; the pane in use waits for your answer first", "chime ding blocked permission question waits attention sub-agent audio");
        page.Children.Add(attentionRow);
        page.Children.Add(Section("Dots"));
        BuildSteadyDotsSetting(page);
        page.Children.Add(Section("Sub-agents"));
        var notify = new ToggleSwitch { Header = "Notify when a sub-agent waits", IsOn = _preferences.TeamNotifications };
        notify.Toggled += (_, _) => SetTeamNotifications(notify.IsOn);
        _teamNotifySwitches.Add(notify);
        var notifyRow = WithInfo(notify, "Notify when a sub-agent waits", TeamNotifyDetails);
        RegisterSetting(SettingsTabs.Alerts, "Notify when a sub-agent waits", notifyRow, "Windows notification when a sub-agent waits on a prompt", "notification toast blocked sub-agent teams");
        page.Children.Add(notifyRow);
    }

    /// <summary>About & Data: the version, the console host, updates, the local data folder and the keyboard reference.</summary>
    private void BuildAboutSettings(StackPanel page)
    {
        page.Children.Add(BuildAbout(tagline: true));
        _consoleHostText = _theme.Tertiary(ConsoleHostLine());
        var consoleHost = InfoLine(_consoleHostText, "Console host", ConsoleHostDetails);
        RegisterSetting(SettingsTabs.About, "Console host", consoleHost, "The console host under the terminals", "openconsole conhost version");
        page.Children.Add(consoleHost);
        AddUpdatesSettings(page);
        RegisterSetting(SettingsTabs.About, "Check for updates", _checkUpdates, "SicTerm's releases on GitHub; a newer one installs when SicTerm quits", "update version release download upgrade");
        RegisterSetting(SettingsTabs.About, "What's new", _whatsNewHere, "What changed in this version of SicTerm", "release notes changelog changes version upgrade");
        page.Children.Add(InfoSection("Local data", "Local data", () =>
            "SicTerm keeps its settings, layout, search index and log in this folder.\n\nThe agents' own histories stay in the agents' folders. SicTerm reads them and never changes them."));
        var dataPath = _theme.MonoText(_options.DataDirectory); dataPath.TextWrapping = TextWrapping.Wrap; dataPath.TextTrimming = TextTrimming.None;
        RegisterSetting(SettingsTabs.About, "Local data", dataPath, "Settings, layout, search index and log", "data folder settings.json log index");
        page.Children.Add(dataPath);
        var dataButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var refresh = Theme.IconTextButton(IconGlyph(0xE72C), "Refresh history");
        refresh.Click += async (_, _) => await RefreshHistoryAsync(asked: true);
        var openFolder = Theme.IconTextButton(IconGlyph(0xE838), "Open data folder");
        openFolder.Click += (_, _) =>
        {
            if (_options.SmokeTest) return;
            try { Paths.OpenInExplorer(_options.DataDirectory); }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException) { ShowError(exception.Message); }
        };
        dataButtons.Children.Add(refresh); dataButtons.Children.Add(openFolder);
        RegisterSetting(SettingsTabs.About, "Refresh history", refresh, "Read every agent's history again", "reindex scan conversations");
        page.Children.Add(dataButtons);

        page.Children.Add(Section("Keyboard"));
        // The reference itself is the F1 dialog's; here one button opens it, rather than the same twenty-five rows again.
        var shortcuts = Theme.IconTextButton(IconGlyph(0xE765), "Keyboard shortcuts", "F1");
        shortcuts.Click += async (_, _) => await ShowKeyboardHelpAsync();
        RegisterSetting(SettingsTabs.About, "Keyboard shortcuts", shortcuts, "Every key SicTerm answers (F1)", "keys hotkeys F1 reference");
        page.Children.Add(shortcuts);
    }

    /// <summary>The drop lists of a few words each, by their heading, kept in line with changes made elsewhere (<see cref="SyncLayoutSwitches"/>).</summary>
    private readonly Dictionary<string, (ComboBox Box, Func<string> Now)> _choiceBoxes = new(StringComparer.Ordinal);

    /// <summary>A drop list of one of several words, set at once and found by Settings search, in a row with its (i), which says <paramref name="info"/>.</summary>
    private Grid ChoiceBox(string page, string header, IReadOnlyList<string> words, Func<string, string> label, Func<string> now, Action<string> set, string explanation, string keywords, string info)
    {
        var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var word in words) box.Items.Add(new ComboBoxItem { Content = label(word), Tag = word });
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == now());
        box.SelectionChanged += (_, _) => { if (!_syncingLayoutSwitches && box.SelectedItem is ComboBoxItem { Tag: string word } && word != now()) set(word); };
        var row = WithInfo(box, header, info);
        RegisterSetting(page, header, row, explanation, keywords);
        _choiceBoxes[header] = (box, now);
        return row;
    }

    /// <summary>Settings → Layout → Sidebar & tabs: saved at once, and the names, the tabs and the sidebar's rows drawn again (MainWindow.AutoTitles.cs).</summary>
    internal void SetLayoutPreference(Action<AppPreferences> change)
    {
        change(_preferences);
        SavePreferences();
        ApplyLayoutPreferences();
        SyncLayoutSwitches();
        RefreshSettingsSummaries();
    }

    // The switches of Settings → Layout → Sidebar & tabs, which the Agent Workspaces panel's View menu turns too.
    internal void SetAutoNameSessions(bool on) => SetLayoutPreference(preferences => preferences.AutoNameSessions = on);
    internal void SetShowSubfolderNames(bool on) => SetLayoutPreference(preferences => preferences.ShowSubfolderNames = on);
    internal void SetHideEmptyWorkspaces(bool on) => SetLayoutPreference(preferences => preferences.HideEmptyWorkspaces = on);
    internal void SetExpandSelectedTab(bool on) => SetLayoutPreference(preferences => preferences.ExpandSelectedTab = on);

    /// <summary>Layout's Sidebar &amp; tabs switches, by the preference each turns.</summary>
    private readonly Dictionary<string, ToggleSwitch> _layoutSwitches = new(StringComparer.Ordinal);
    /// <summary>Set while the switches are brought in line with the preferences, so their Toggled does not set them again.</summary>
    private bool _syncingLayoutSwitches;

    /// <summary>Brings Layout's switches in line with the preferences after a change made elsewhere (the View menu).</summary>
    private void SyncLayoutSwitches()
    {
        _syncingLayoutSwitches = true;
        try
        {
            foreach (var (key, toggle) in _layoutSwitches)
            {
                var on = LayoutPreference(key);
                if (toggle.IsOn != on) toggle.IsOn = on;
            }
            foreach (var (box, now) in _choiceBoxes.Values)
                if ((box.SelectedItem as ComboBoxItem)?.Tag as string != now()) box.SelectedItem = box.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == now());
        }
        finally { _syncingLayoutSwitches = false; }
    }

    private bool LayoutPreference(string key) => key switch
    {
        nameof(AppPreferences.AutoNameSessions) => _preferences.AutoNameSessions,
        nameof(AppPreferences.ShowAgentNames) => _preferences.ShowAgentNames,
        nameof(AppPreferences.ShowSubfolderNames) => _preferences.ShowSubfolderNames,
        nameof(AppPreferences.HideEmptyWorkspaces) => _preferences.HideEmptyWorkspaces,
        nameof(AppPreferences.ShowRecentWork) => _preferences.ShowRecentWork,
        _ => _preferences.ExpandSelectedTab
    };

    /// <summary>Verification: Layout's Sidebar &amp; tabs switches as they stand, by the preference each turns.</summary>
    internal IReadOnlyDictionary<string, bool> LayoutSwitchesShown => _layoutSwitches.ToDictionary(item => item.Key, item => item.Value.IsOn, StringComparer.Ordinal);

    /// <summary>
    /// Settings → General → Open in SicTerm Explorer Context Menu. Its state is the registry's, not settings.json's, so it tells the
    /// truth after an update or when another copy of SIC has the entry: on when the entry points at this exe, otherwise off,
    /// saying which copy has it. On registers this copy; off removes the entry, whichever copy it pointed at. A copy with a data
    /// folder of its own (the smoke) shows the switch disabled and leaves the real menu alone.
    /// </summary>
    private void BuildExplorerMenuSwitch(StackPanel stack)
    {
        var executable = Environment.ProcessPath ?? "";
        string? registered = null;
        string? problem = null;
        var mode = ExplorerMenuMode.None;
        try { registered = ExplorerMenuRegistration.RegisteredExecutable(); mode = ExplorerMenuRegistration.Mode(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { problem = exception.Message; }
        var toggle = new ToggleSwitch { Header = "Open in SicTerm Explorer Context Menu", OnContent = "On", OffContent = "Off", IsOn = OwnsExplorerMenu(registered), IsEnabled = !_options.Isolated && problem is null };
        var changing = false;
        // On and Off, with the facts that are not: where the entry is, and another copy holding it.
        void Describe(string? pointsAt, ExplorerMenuMode current) => Explain(toggle,
            pointsAt is not null ? "Points at another copy: " + pointsAt
            : current == ExplorerMenuMode.Classic ? "Under Show more options" : null);
        Describe(OwnsExplorerMenu(registered) ? null : registered, mode);
        toggle.Toggled += async (_, _) =>
        {
            if (_syncingExplorerMenuSwitch) return;
            // One change at a time: the switch rests while Windows registers or removes the entry, which can take seconds.
            if (changing) return;
            changing = true;
            toggle.IsEnabled = false;
            try
            {
                if (toggle.IsOn)
                {
                    var result = await ExplorerMenuRegistration.RegisterAsync(executable, WindowsAgents, IconSourceFor, LibraryIconFor);
                    Describe(null, result.Mode);
                    if (result.PackageProblem is { } packageProblem)
                    {
                        // Windows' own words go to the log; the notice says the one thing a reader can act on. The untrusted
                        // certificate (0x800B0109) is the usual case on a PC that has not imported it (README, Install and update).
                        Diagnostics.Log("explorer menu package: " + packageProblem);
                        Notify(InfoBarSeverity.Warning, "Open in SicTerm", packageProblem.Contains("0x800B0109", StringComparison.OrdinalIgnoreCase)
                            ? "This PC does not trust the certificate that puts Open in SicTerm in Windows 11's own right-click menu. For now the entry is under Show more options."
                            : "Windows 11's own menu was not available, so the entry is under Show more options: " + packageProblem);
                    }
                    else if (result.Mode == ExplorerMenuMode.Package)
                        NotifyBriefly("Open in SicTerm", "Added to File Explorer's menu. It may need a File Explorer restart or a new sign-in to appear.");
                }
                else
                {
                    await ExplorerMenuRegistration.UnregisterAsync();
                    Describe(null, ExplorerMenuMode.None);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ShowError("The File Explorer menu could not be changed: " + exception.Message);
                _syncingExplorerMenuSwitch = true;
                try { toggle.IsOn = !toggle.IsOn; } finally { _syncingExplorerMenuSwitch = false; }
            }
            finally { changing = false; toggle.IsEnabled = true; }
        };
        stack.Children.Add(WithInfo(toggle, "Open in SicTerm Explorer Context Menu", "Adds \"Open in SicTerm\" to File Explorer's folder right-click menu.\n\nOn Windows 11, it may sit under \"Show more options\" until the certificate is trusted."));
        // A disabled switch shows no tooltip, so the two reasons it can be disabled are said on the page.
        if (problem is not null || _options.Isolated)
        {
            var note = _theme.Tertiary(problem is not null ? "The registry could not be read: " + problem : "Not offered to a SicTerm started with its own data folder (--data-dir).");
            note.TextWrapping = TextWrapping.Wrap; note.TextTrimming = TextTrimming.None;
            stack.Children.Add(note);
        }
    }

    /// <summary>Settings → About's line on the console host under the terminals (docs/decisions/console-host.md); why it is Windows' own stays on the line.</summary>
    private static string ConsoleHostLine() => ConsoleHost.Current == ConsoleHost.Packaged
        ? "Console host: OpenConsole " + ConsoleHost.PackagedVersion
        : "Console host: Windows' own, because " + ConsoleHost.FallbackReason;

    /// <summary>The console host line's (i).</summary>
    private static string ConsoleHostDetails() =>
        "The console host runs under every terminal on this PC. OpenConsole is Microsoft's packaged console host, shipped with SicTerm."
        + (ConsoleHost.Current == ConsoleHost.Packaged ? " Windows' own console host takes its place if it cannot start." : " Windows' own console host is in its place until SicTerm starts again.");

    /// <summary>
    /// The mark and the wordmark, with the version: Settings → About, and the head of the F1 dialog, whose version line also says
    /// what SicTerm is. With <paramref name="tagline"/>, the line under the wordmark says what Sic stands for, Super-Intelligent-Chat Terminal; About,
    /// the welcome page (on two lines, <see cref="BuildWelcome"/>) and the website are the only places that say it, and everywhere
    /// else the name is just SicTerm.
    /// </summary>
    private Grid BuildAbout(bool tagline)
    {
        var about = new Grid { ColumnSpacing = 12 };
        about.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        about.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var aboutMark = Sic.App.Controls.SicMark.Create(48, () => Theme.Over(_theme.Panel.Color, _theme.Base.Color)); aboutMark.VerticalAlignment = VerticalAlignment.Top;
        about.Children.Add(aboutMark);
        var aboutText = new StackPanel { Spacing = 2 };
        aboutText.Children.Add(Sic.App.Controls.SicMark.Wordmark(_theme, 18));
        if (tagline)
            aboutText.Children.Add(new TextBlock
            {
                Text = "Super-Intelligent-Chat Terminal", FontFamily = Theme.AzeretMono, Foreground = _theme.TextSecondary,
                FontWeight = new Windows.UI.Text.FontWeight { Weight = 600 }, Margin = new Thickness(0, 4, 0, 2), TextWrapping = TextWrapping.Wrap
            }.Sized(11));
        var version = typeof(MainWindow).Assembly.GetName().Version;
        var aboutMeta = _theme.Tertiary("Version " + (version is null ? "0.0" : version.ToString(3)) + (tagline ? "" : " · one window for Antigravity, Claude Code, Codex, Grok and OpenCode sessions"));
        aboutMeta.TextWrapping = TextWrapping.Wrap; aboutMeta.TextTrimming = TextTrimming.None;
        aboutText.Children.Add(aboutMeta);
        Grid.SetColumn(aboutText, 1); about.Children.Add(aboutText);
        return about;
    }

    /// <summary>The keyboard reference, by what the keys act on. F1 shows it.</summary>
    internal (string Group, (string Keys, string Action)[] Shortcuts)[] KeyboardReference =>
    [
        ("Tabs",
        [
            ("Ctrl+Shift+T", "New session"), ("Ctrl+Shift+D", "Duplicate tab (same agent and folder)"),
            ("Ctrl+Tab", "Next tab (with Shift, the previous one)"),
            ("Ctrl+Shift+J", "Next session waiting, in any workspace"), ("Ctrl+1 … 9", "Go to a tab (9 is the last)"), ("Alt+1 … 9", "Go to a tab, like Ctrl+1 to 9"),
            ("Ctrl+F2", "Rename the tab"), ("Ctrl+Shift+M", "Open the tab's menu"), ("Ctrl+Shift+F4", "Pin the tab to Sessions and close it"), ("F5", "Resume all tabs in every workspace (also Ctrl+Shift+R)"), ("Ctrl+F5", "Resume this workspace's tabs only"), ("F6", "Consolidate this workspace's tabs by folder")
        ]),
        ("Agent workspaces",
        [
            ("Ctrl+Shift+A", "List workspaces to switch to"),
            ("Ctrl+Alt+1 … 9", "Go to a workspace, in panel order (9 is the last)"),
            ("Ctrl+Alt+Left / Right", "Previous or next workspace")
        ]),
        ("Panes",
        [
            ("F2", "Rename the pane, or the tab when it has one pane"),
            ("Alt+Shift+Plus", "Split right: new session beside the pane"), ("Alt+Shift+Minus", "Split down: new session below (up to " + PaneLayout.MaxPanes + " panes per tab)"),
            ("Alt+Arrow", "Move to the pane on that side"),
            ("Ctrl+Shift+B", "Back to the previous pane, in any workspace"), ("Ctrl+Shift+P", "Search open panes to switch to"),
            ("Ctrl+F4 or Ctrl+Shift+W", "Close the pane, or the tab when it is the last one"),
            ("Ctrl+Shift+Z", "Zoom the pane over the others, and back"),
            ("Ctrl+Shift+E", "Open the current folder in File Explorer"), ("Ctrl+Shift+Y", "Copy last reply")
        ]),
        ("Terminal", [("Ctrl+Shift+F", "Find in terminal"), ("F3", "Find next (with Shift, the previous one)"), ("Ctrl+C", "Copy when text is selected"), ("Ctrl+V, Ctrl+Shift+V or Shift+Insert", "Paste"), ("Ctrl+click", "Open a link"), ("Ctrl+wheel", "Font size, in every terminal"), ("Ctrl+Shift+wheel", "Terminal opacity (Frosted or Clear chrome)")]),
        ("Window",
        [
            ("F1", "These keyboard shortcuts"), ("Ctrl+Shift+K", "Search conversations (outside a terminal, Ctrl+K too)"), ("Ctrl+Shift+S", "Show or hide the panel"),
            ("F11", "Full screen, and back")
        ])
    ];

    /// <summary>The keyboard reference laid out: each group's name over its keys and what they do.</summary>
    private Grid BuildShortcutList()
    {
        var keys = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        keys.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        keys.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Add(FrameworkElement element, int column = 0, int span = 1)
        {
            Grid.SetRow(element, keys.RowDefinitions.Count - 1); Grid.SetColumn(element, column); Grid.SetColumnSpan(element, span);
            keys.Children.Add(element);
        }
        foreach (var (group, shortcuts) in KeyboardReference)
        {
            keys.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var heading = _theme.BodyText(group, 12, 600); heading.Foreground = _theme.TextSecondary;
            heading.Margin = new Thickness(0, keys.RowDefinitions.Count == 1 ? 0 : 8, 0, 0);
            Add(heading, span: 2);
            foreach (var (chord, what) in shortcuts)
            {
                keys.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var keysText = _theme.MonoText(chord); keysText.Foreground = _theme.Text; keysText.VerticalAlignment = VerticalAlignment.Top;
                Add(keysText);
                var action = _theme.Tertiary(what); action.TextWrapping = TextWrapping.Wrap; action.TextTrimming = TextTrimming.None;
                Add(action, column: 1);
            }
        }
        return keys;
    }

    private TextBlock Section(string text)
    {
        var eyebrow = _theme.Eyebrow(text);
        eyebrow.Margin = new Thickness(0, 10, 0, 0);
        _displayText.Add(eyebrow);
        return eyebrow;
    }

    /// <summary>
    /// What a setting without an (i) does, on its control rather than on the page: a Settings page is labels and controls, with the
    /// README as the full account (docs/decisions/settings-labels.md). Status that changes, such as the update state or a console
    /// host, stays on the page as a line of its own. A setting with an (i) (<see cref="SettingsInfo"/>) says it there alone, and its
    /// control has a tooltip only for a fact that changes, such as another copy holding the entry.
    /// </summary>
    private static void Explain(DependencyObject control, string? text) => ToolTipService.SetToolTip(control, text);

    /// <summary>Marks the saved theme's card, without applying it again.</summary>
    private void RefreshThemePicker() => _themes?.Select(ChosenTheme.Id);

    /// <summary>The folder the user's theme files are read from: themes, under SIC's data folder.</summary>
    internal string ThemesFolder => Path.Combine(_options.DataDirectory, "themes");

    /// <summary>Fills the cards from the catalog as it is now, the user's own files among them.</summary>
    private void FillThemePicker() => _themes.Fill(ThemeCatalog.All);

    /// <summary>
    /// The theme files that could not be used, each with its error, under the theme buttons; nothing while every file reads. The
    /// fold's summary says how many themes are the user's and how many files were refused, and a refusal opens the fold.
    /// </summary>
    private void RefreshThemeProblems()
    {
        _themes?.ShowProblems(ThemeCatalog.Problems.Select(problem => (problem.File, problem.Error)).ToList());
        var problems = ThemeCatalog.Problems.Count;
        if (_themeFilesSummary is { } summary)
        {
            var own = ThemeCatalog.All.Count - ThemeCatalog.BuiltIn.Count;
            summary.Text = (own == 1 ? "1 custom theme" : own + " custom themes") + (problems == 0 ? "" : problems == 1 ? " · 1 file not loaded" : " · " + problems + " files not loaded");
        }
        if (problems > 0) _openThemeFiles?.Invoke();
    }

    /// <summary>
    /// Settings → Reload: reads the themes folder again and lists what it holds. The theme chosen (or <paramref name="apply"/>) is applied again, so an edit
    /// to its file shows at once. The default takes its place when its file is gone, and stands in for it while its file cannot be used.
    /// </summary>
    internal void ReloadThemes(bool notify, string? apply = null)
    {
        var problems = ThemeCatalog.Reload(ThemesFolder);
        foreach (var problem in problems) Diagnostics.Log("theme file " + problem.File + ": " + problem.Error);
        FillThemePicker();
        RefreshThemeProblems();
        var chosen = apply is not null && ThemeCatalog.Has(apply) ? apply : _preferences.Theme;
        ApplyTheme(SettledTheme(chosen).Id, ThemeCatalog.IsAway(chosen));
        if (!notify) return;
        var own = ThemeCatalog.All.Count - ThemeCatalog.BuiltIn.Count;
        var listed = own == 1 ? "1 custom theme loaded" : own + " custom themes loaded";
        if (problems.Count == 0) NotifyBriefly("Themes", listed + ".");
        else Notify(InfoBarSeverity.Warning, "Themes", listed + ". Not loaded: " + string.Join(", ", problems.Select(problem => problem.File)) + ". Details are under the Theme buttons.");
    }

    /// <summary>Settings → Themes folder: opens it in File Explorer, making it first. The smoke records nothing and opens nothing.</summary>
    private void OpenThemesFolder()
    {
        try
        {
            Directory.CreateDirectory(ThemesFolder);
            if (!_options.SmokeTest) Paths.OpenInExplorer(ThemesFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowError("The themes folder could not be opened: " + exception.Message);
        }
    }

    /// <summary>
    /// Settings → Export: the chosen theme written to the themes folder under a new id and name, every value in it,
    /// listed and applied at once, and the folder opened beside it; edit the file and Reload.
    /// </summary>
    private void CopyThemeToFile()
    {
        // What shows may be a preview: the pointer can rest on another card while the keyboard presses this.
        _themes?.Forget();
        var theme = ChosenTheme;
        try
        {
            Directory.CreateDirectory(ThemesFolder);
            var copy = ThemeFiles.CopyOf(theme, taken => ThemeCatalog.All.Any(item => item.Id == taken) || File.Exists(Path.Combine(ThemesFolder, taken + ThemeFiles.Extension)));
            var id = copy.Id;
            var path = Path.Combine(ThemesFolder, id + ThemeFiles.Extension);
            File.WriteAllText(path, ThemeFiles.Write(copy));
            ReloadThemes(notify: false, apply: id);
            // Said applied only when the copy loaded and is the theme now; a refused file is told by the reload's own notice.
            if (_theme.Definition.Id == id) NotifyBriefly("Themes", Path.GetFileName(path) + " created and applied. Edits apply on Reload.");
            else ShowError(Path.GetFileName(path) + " was written but did not load. Details are in sic.log.");
            if (!_options.SmokeTest) Paths.OpenInExplorer(ThemesFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowError("The theme could not be written: " + exception.Message);
        }
    }

    private const string DefaultPaneViewSetting = "Default pane view";

    /// <summary>The choice of the view new agent sessions start in, and its place in Settings search; neither while the gate is off (<see cref="AppModeGate"/>).</summary>
    private void AddDefaultPaneView(StackPanel page)
    {
        if (!AppModeGate.IsOn) return;
        page.Children.Add(ChoiceBox(SettingsTabs.Terminal, DefaultPaneViewSetting, [nameof(ViewMode.Terminal), nameof(ViewMode.App)], static word => word, () => _preferences.DefaultPaneView.ToString(), SetDefaultPaneView,
            "How a new agent session is shown: its terminal, or its conversation as an app", "app view terminal view mode conversation transcript chat default",
            "How newly opened agent sessions start. Switch any pane with the button in its header.\n\nApp shows the conversation over the terminal, for Claude Code so far."));
    }

    /// <summary>Settings → Always exit cleanly. Saved at once; the next close of a tab, a pane or the app reads it.</summary>
    internal void SetAlwaysExitCleanly(bool on)
    {
        _preferences.AlwaysExitCleanly = on;
        SavePreferences();
    }

    /// <summary>Settings → Default pane view. Saved at once; the next agent session opened starts so, and no open pane changes.</summary>
    internal void SetDefaultPaneView(string view)
    {
        _preferences.DefaultPaneView = ViewModes.Parse(view);
        SavePreferences();
    }

    /// <summary>Settings → Menu Animation. Saved at once; the next time the panel opens or shuts reads it.</summary>
    internal void SetMotion(string setting)
    {
        _preferences.Motion = MotionSetting.Normalize(setting);
        SavePreferences();
    }

    /// <summary>Settings → Side Panel. Saved and applied at once: the rail and its panel move to that side of the window.</summary>
    internal void SetSidebarSide(string side)
    {
        _preferences.Sidebar = SidebarSide.Normalize(side);
        SavePreferences();
        ApplySidebarSide();
        KeepSidebarOut();
    }

    /// <summary>
    /// Settings → Autohide sidebar, a <see cref="SidebarAutoHideMode"/> word. Saved and applied at once
    /// (<see cref="ApplySidebarAutoHide"/>). Full screen hides the sidebar whatever it is.
    /// </summary>
    internal void SetSidebarAutoHide(string mode)
    {
        _preferences.SidebarAutoHideMode = SidebarAutoHideMode.Normalize(mode);
        SavePreferences();
        ApplySidebarAutoHide();
    }

    /// <summary>
    /// Settings → Chrome. Saved and applied at once: frosted or clear, the window's backdrop becomes acrylic or nothing
    /// and the rail, the panel, the strip and the status bar are painted part-clear over it at Bar and panel opacity, the
    /// terminals at Terminal opacity; solid, the theme's own colors, Mica and solid terminals come back, and the two opacity
    /// sliders are put away until the chrome is see-through again.
    /// </summary>
    internal void SetChrome(string style)
    {
        style = ChromeStyle.Normalize(style);
        _preferences.Chrome = style;
        SavePreferences();
        _theme.Frosted = ChromeStyle.SeeThrough(style);
        _backdrop.Style = style;
        _theme.Apply(_theme.Definition);
        ApplyThemeChrome();
        PaintTabs();
        RefreshWorkspaceChip();
        ApplyTerminalOpacity();
        ShowOpacityRows();
    }

    /// <summary>Settings → Tabs. Saved and applied at once: the tabs, the pane headers and the window buttons move to that edge, the running terminals with them as they are.</summary>
    internal void SetTabBarSide(string side)
    {
        _preferences.TabBar = TabBarSide.Normalize(side);
        SavePreferences();
        ApplyTabBarSide();
        KeepSidebarOut();
    }

    private Slider? _paneBorderSlider;
    private TextBlock? _paneBorderValue;

    /// <summary>
    /// Settings → Session Indicator Width. Saved and applied at once to every pane, the one with the keyboard showing it; no
    /// terminal is resized. The slider and the width beside it follow a change made from code.
    /// </summary>
    internal void SetPaneBorder(int width)
    {
        _preferences.PaneBorderWidth = PaneBorder.Clamp(width);
        SavePreferences();
        foreach (var pane in AllPanes) pane.RingWidth = _preferences.PaneBorderWidth;
        if (_paneBorderValue is not null) _paneBorderValue.Text = PaneBorder.Label(_preferences.PaneBorderWidth);
        if (_paneBorderSlider is { } slider && slider.Value != _preferences.PaneBorderWidth) slider.Value = _preferences.PaneBorderWidth;
    }

    private TextBlock? _paneZoomValue;

    /// <summary>Settings → Zoomed pane size. Saved, and every zoomed pane's card made again at once.</summary>
    internal void SetPaneZoom(int percent)
    {
        _preferences.PaneZoomPercent = PaneZoom.Clamp(percent);
        SavePreferences();
        if (_paneZoomValue is not null) _paneZoomValue.Text = PaneZoom.PercentLabel(_preferences.PaneZoomPercent);
        RefreshZooms();
    }

    /// <summary>Settings → Close and minimize. Saved at once; the next close or minimize reads it.</summary>
    internal void SetCloseAndMinimize(string choice)
    {
        _preferences.CloseAndMinimize = CloseAndMinimize.Normalize(choice);
        SavePreferences();
    }

    /// <summary>Settings → Sound, None or a sound: whether a turn that ends rings. Saved at once; the next turn that ends reads it.</summary>
    internal void SetReadyChime(bool on)
    {
        _preferences.ReadyChime = on;
        HearAlertSettings();
        SavePreferences();
        RefreshSoundPicker();
    }

    /// <summary>Settings → Sound when an agent needs input. Saved at once; the next agent that needs the user reads it.</summary>
    internal void SetAttentionChime(bool on)
    {
        _preferences.AttentionChime = on;
        HearAlertSettings();
        SavePreferences();
    }

    /// <summary>Settings → Resume sessions on launch. Saved at once; the next launch reads it.</summary>
    internal void SetResumeAllOnLaunch(bool on)
    {
        _preferences.ResumeAllOnLaunch = on;
        SavePreferences();
    }

    private ToggleSwitch? _confirmPasteSwitch;

    /// <summary>
    /// Settings → Terminal → Confirm multi-line pastes into PowerShell, or the paste question's Don't ask again, which the switch
    /// then shows. Saved at once; the next paste reads it.
    /// </summary>
    internal void SetConfirmMultiLinePaste(bool on)
    {
        _preferences.ConfirmMultiLinePaste = on;
        SavePreferences();
        if (_confirmPasteSwitch is { } toggle && toggle.IsOn != on) toggle.IsOn = on;
    }

    /// <summary>Changes a terminal option, keeps it within its bounds, saves it, and applies it to every live terminal.</summary>
    internal async Task ApplyTerminalOptionsAsync(Action<AppPreferences> change)
    {
        change(_preferences);
        _preferences.CursorStyle = TerminalOptions.NormalizeCursorStyle(_preferences.CursorStyle);
        _preferences.Scrollback = TerminalOptions.ClampScrollback(_preferences.Scrollback);
        SavePreferences();
        await ApplyAppearanceToAllAsync();
    }

    private async Task ApplyFontAsync(string family, int size)
    {
        family = family.Trim();
        if (family.Length is 0 or > 128 || size < TerminalOptions.MinFontSize || size > TerminalOptions.MaxFontSize) { ShowError($"The font must have a name and a size from {TerminalOptions.MinFontSize} to {TerminalOptions.MaxFontSize}."); return; }
        _preferences.FontFamily = family; _preferences.FontSize = size;
        SavePreferences();
        await ApplyAppearanceToAllAsync();
    }

    /// <summary>
    /// Applies the terminal settings to every pane open now; a tab opened or closed meanwhile does not disturb the loop. The
    /// Settings controls call this from async void handlers, where an exception would end SIC and every agent with it, so a
    /// pane that fails is reported and the rest still get the change.
    /// </summary>
    private async Task ApplyAppearanceToAllAsync()
    {
        // The spare view opened with the settings before this change.
        _terminalPool?.Invalidate();
        foreach (var pane in AllPanes.ToArray())
        {
            try { await pane.ApplyAppearanceAsync(); }
            // Closed meanwhile: there is no terminal left to take them.
            catch (OperationCanceledException) { }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError("A terminal did not take the new settings: " + exception.Message); }
        }
    }
}
