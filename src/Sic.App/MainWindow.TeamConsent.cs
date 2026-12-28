using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.App;

internal sealed partial class MainWindow
{
    private ContentDialog? _spawnQuestion;

    /// <summary>The parts of a consent question, kept on its dialog (<see cref="FrameworkElement.Tag"/>) for what fills them and for the smoke.</summary>
    private sealed class SpawnView
    {
        /// <summary>The dialog's whole content: what scrolls, and under it the controls that never do.</summary>
        public required Grid Shell { get; init; }
        /// <summary>Scrolls the question as one, only where the window leaves the reader too little height of its own (<see cref="PlaceReader"/>).</summary>
        public required ScrollViewer Scroll { get; init; }
        /// <summary><see cref="Head"/>, and the reader in the height left.</summary>
        public required Grid Content { get; init; }
        /// <summary>All that stands above the reader: the request, then the ceiling, the custom profiles and the tabs.</summary>
        public required StackPanel Head { get; init; }
        /// <summary>The request: who asks and what starts.</summary>
        public required StackPanel Request { get; init; }
        /// <summary>The names on the route, each cut to the width there is.</summary>
        public required TextBlock Lead { get; init; }
        /// <summary>The profile that starts, by its own name; the lead's name is beside it.</summary>
        public required TextBlock Target { get; init; }
        /// <summary>Whether each name has its host beside it.</summary>
        public required bool Hosts { get; init; }
        public required TileWrapPanel Badges { get; init; }
        /// <summary>What the profile that starts does without asking, a lower one it starts as, or why nothing starts.</summary>
        public required TextBlock Notice { get; init; }
        public required TextBlock Brief { get; init; }
        /// <summary>What the reader holds, one of them shown at a time; both stay in the tree.</summary>
        public required ScrollViewer TaskPane { get; init; }
        public required ScrollViewer CoveredPane { get; init; }
        public SelectorBar? Tabs { get; set; }
        public SelectorBarItem? TaskTab { get; set; }
        public SelectorBarItem? CoveredTab { get; set; }
        public ComboBox? Ceiling { get; set; }
        public TextBlock? CeilingText { get; set; }
        /// <summary>One row for each level Allow covers agents up to, their icons in it, then the agents it does not cover.</summary>
        public StackPanel? Agents { get; set; }
        /// <summary>The custom profiles, each with its tick, always in view.</summary>
        public StackPanel? Custom { get; set; }
        /// <summary>The profiles Allow covers as the question stands, one element each, as many as the tab says.</summary>
        public StackPanel? Profiles { get; set; }
        /// <summary>Under them, the profiles it does not: a custom one not selected, and one that cannot start.</summary>
        public StackPanel? NotCovered { get; set; }
        public CheckBox? Save { get; set; }
        /// <summary>What Save as default changes while it is ticked.</summary>
        public TextBlock? SaveNote { get; set; }
        public Button? Rest { get; set; }
    }

    private static TeamRefusal NoProfile(TeamProfile requested, AgentDefinition agent, string tier) =>
        new(TeamRefusal.Unavailable, TeamTiers.Refusal(requested, tier, agent.Name, agent.ToolId));

    private static TeamRefusal SpawnDeclined() => new(TeamRefusal.Declined, "The user declined this sub-agent.");

    private TextBlock ConsentLine(string text, bool caption = false)
    {
        var line = caption ? _theme.Caption(text) : _theme.BodyText(text, 13);
        line.TextWrapping = TextWrapping.Wrap;
        line.TextTrimming = TextTrimming.None;
        return line;
    }

    /// <param name="warning">In the theme's warning color, as YOLO's is.</param>
    private Border ConsentBadge(string text, string tip, bool warning = false)
    {
        var words = _theme.Caption(text);
        words.Sized(11);
        if (warning) (words.Foreground, words.FontWeight) = (_theme.WarningInk, Microsoft.UI.Text.FontWeights.SemiBold);
        var badge = new Border
        {
            Child = words, BorderBrush = warning ? _theme.WarningInk : _theme.StrokeStrong, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 2), VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(badge, tip);
        return badge;
    }

    /// <summary>A host as the questions name it.</summary>
    private static string ConsentHost(HostTarget host) => host.IsLocal ? "Windows" : "WSL " + host.Name;

    /// <summary>The least height the reader is left before the question scrolls as one instead, and the gap above it.</summary>
    private const double LeastReader = 200, ReaderGap = 8;

    /// <summary>
    /// What both questions open with: who asks and what starts, each with its agent's own icon, what the profile does unasked, then
    /// <paramref name="lines"/>, the role, in the lead's words, and the folder. The full task is in the reader under them.
    /// </summary>
    private SpawnView SpawnRequest(SessionPane lead, AgentDefinition agent, string role, string folder, string? root, string task, params string[] lines)
    {
        var leadName = _theme.BodyText(TeamAgentName(lead.Descriptor.AgentId), 14, 600);
        ToolTipService.SetToolTip(leadName, leadName.Text);
        var target = _theme.BodyText("", 14, 600);
        // Where the two are not both on this PC, each has its host beside its name.
        var hosts = !lead.Descriptor.RunsOn.IsLocal || !agent.RunsOn.IsLocal;
        StackPanel End(params UIElement?[] parts)
        {
            var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var part in parts) if (part is not null) end.Children.Add(part);
            return end;
        }
        // On a narrow window what starts goes on a line of its own, its arrow with it.
        var route = new TileWrapPanel { Spacing = 6 };
        route.Children.Add(End(_theme.AgentTile(ToolOfAgent(lead.Descriptor.AgentId), 20), leadName, hosts ? HostBadge(ConsentHost(lead.Descriptor.RunsOn)) : null));
        route.Children.Add(End(_theme.BodyText("→"), _theme.AgentTile(agent.ToolId, 20), target, hosts ? HostBadge(ConsentHost(agent.RunsOn)) : null));
        var badges = new TileWrapPanel { Spacing = 6 };
        var notice = ConsentLine("", true);
        var facts = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Fact(string label, string value, string? tip, int most = 1)
        {
            var row = facts.RowDefinitions.Count;
            facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = _theme.Caption(label);
            name.VerticalAlignment = VerticalAlignment.Top;
            var words = _theme.BodyText(value, 12);
            if (most > 1) { words.TextWrapping = TextWrapping.Wrap; words.MaxLines = most; }
            ToolTipService.SetToolTip(words, tip is null ? value : tip + ": " + value);
            Grid.SetRow(name, row); Grid.SetRow(words, row); Grid.SetColumn(words, 1);
            facts.Children.Add(name); facts.Children.Add(words);
        }
        Fact("Role", role, "In the lead's words");
        var path = HostPath.TrySplit(folder, out _, out var own) ? own : folder;
        Fact("Folder", path, null, most: 3);
        if (root is not null && root != path) Fact("Listed folder", root, "The folder in SicTerm's list that holds it");
        // A workspace mostly has its folder's name, which the line above has said.
        if (HostOf(lead) is { } host && WorkspaceOf(host) is { } found && WorkspaceName(found) is { Length: > 0 } workspace
            && !workspace.Equals(Paths.Leaf(path), StringComparison.OrdinalIgnoreCase)) Fact("Workspace", workspace, null);
        var request = new StackPanel { Spacing = 8 };
        foreach (var part in new UIElement[] { route, badges, notice }) request.Children.Add(part);
        foreach (var line in lines) request.Children.Add(ConsentLine(line, true));
        request.Children.Add(facts);
        var head = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        head.Children.Add(new Border
        {
            Child = request, Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12)
        });

        var brief = _theme.MonoText(task);
        brief.TextWrapping = TextWrapping.Wrap;
        brief.TextTrimming = TextTrimming.None;
        brief.VerticalAlignment = VerticalAlignment.Top;
        brief.IsTextSelectionEnabled = true;
        // Each takes the keyboard, whose arrow keys then scroll it.
        ScrollViewer Pane(UIElement? content, string name)
        {
            var pane = new ScrollViewer { Content = content, Padding = new Thickness(12, 8, 16, 8), IsTabStop = true, UseSystemFocusVisuals = true };
            AutomationProperties.SetName(pane, name);
            return pane;
        }
        var taskPane = Pane(brief, "Full task from the lead");
        var coveredPane = Pane(null, "Covered profiles");
        coveredPane.Visibility = Visibility.Collapsed;
        var panes = new Grid();
        panes.Children.Add(taskPane);
        panes.Children.Add(coveredPane);
        var reader = new Border { Child = panes, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };

        // The scroll bar of the whole, when there is one, is in the dialog's own margin, so the text wraps alike with and without it.
        const double bar = 16;
        var content = new Grid { RowSpacing = ReaderGap, Margin = new Thickness(0, 0, bar, 0) };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(reader, 1);
        content.Children.Add(head);
        content.Children.Add(reader);
        var scroll = new ScrollViewer { Content = content, Margin = new Thickness(0, 0, -bar, 0) };
        ScrollsDown(scroll, false);
        // Asks for more height than there is, so the dialog is as tall as the window allows and stays so while what is in it changes.
        var filler = new Border { Height = MostSpawnHeight, IsHitTestVisible = false };
        var shell = new Grid { RowSpacing = 12 };
        shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.Children.Add(filler);
        shell.Children.Add(scroll);
        var view = new SpawnView
        {
            Shell = shell, Scroll = scroll, Content = content, Head = head, Request = request, Lead = leadName, Target = target, Hosts = hosts, Badges = badges, Notice = notice,
            Brief = brief, TaskPane = taskPane, CoveredPane = coveredPane
        };
        scroll.SizeChanged += (_, _) => PlaceReader(view);
        head.SizeChanged += (_, _) => PlaceReader(view);
        SizeSpawnView(view);
        return view;
    }

    /// <summary>The most a question's content is tall, which a window of 960 or more allows.</summary>
    private const double MostSpawnHeight = 760;

    /// <summary>Fits a question to the window as it is: the dialog's title, buttons and margins take the 200 left over.</summary>
    private void SizeSpawnView(SpawnView view)
    {
        view.Shell.MaxHeight = Math.Clamp(_root.ActualHeight - 200, 240, MostSpawnHeight);
        var width = view.Shell.Width = Math.Clamp(_root.ActualWidth - 100, 240, 540);
        // Inside the card's edge and padding: an icon beside each name, its host where shown, and the arrow before what starts.
        var name = width - 26 - 26 - (view.Hosts ? 126 : 0);
        view.Lead.MaxWidth = Math.Max(40, name);
        view.Target.MaxWidth = Math.Max(40, name - 24);
    }

    private static void ScrollsDown(ScrollViewer scroll, bool on)
    {
        scroll.VerticalScrollMode = on ? ScrollMode.Auto : ScrollMode.Disabled;
        scroll.VerticalScrollBarVisibility = on ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }

    /// <summary>
    /// One scroll bar: the reader takes the height left under what is above it and scrolls alone, or, with less than
    /// <see cref="LeastReader"/> left (a short window, large text, many custom profiles), is as tall as what it holds and the question
    /// scrolls as one. What is above it is as tall either way, so the two never alternate.
    /// </summary>
    private static void PlaceReader(SpawnView view)
    {
        var height = view.Scroll.ActualHeight;
        if (height <= 0 || view.Head.ActualHeight <= 0) return;
        var whole = height - view.Head.ActualHeight - ReaderGap < LeastReader;
        view.Content.Height = whole ? double.NaN : height;
        ScrollsDown(view.Scroll, whole);
        ScrollsDown(view.TaskPane, !whole);
        ScrollsDown(view.CoveredPane, !whole);
    }

    /// <summary>Under what scrolls, always in view with Allow and Deny.</summary>
    private static Button RestButton(SpawnView view)
    {
        var rest = view.Rest = new Button { Content = "Allow for the rest of this conversation", HorizontalAlignment = HorizontalAlignment.Stretch };
        Grid.SetRow(rest, 1);
        view.Shell.Children.Add(rest);
        return rest;
    }

    /// <summary>
    /// Heads the question with <paramref name="profile"/> by name, never by its id, and its effort and model as the child gets them.
    /// Without <paramref name="effort"/> nothing starts as asked, and the badges are the request's own.
    /// </summary>
    private void ShowTarget(SpawnView view, TeamProfile profile, AgentDefinition agent, SpawnEffort? effort, string? requestedEffort, string? requestedModel, bool worktree)
    {
        view.Target.Text = TeamProfiles.FullName(profile, agent.Name);
        ToolTipService.SetToolTip(view.Target, view.Target.Text + " · Profile " + profile.Id);
        view.Badges.Children.Clear();
        if (TeamTiers.Level(profile, agent.ToolId) == TeamLevel.Yolo) view.Badges.Children.Add(YoloBadge());
        if ((effort is null ? requestedModel : effort.LaunchModel) is { } model)
            view.Badges.Children.Add(ConsentBadge("Model: " + model, requestedModel is null ? "The model it starts with" : "The lead asked for " + requestedModel));
        if ((effort is null ? requestedEffort : effort.Display is "Agent default" ? null : effort.Display) is { } level) view.Badges.Children.Add(ConsentBadge("Effort: " + level, "Reasoning effort"));
        if (worktree) view.Badges.Children.Add(ConsentBadge("New git worktree", "Works in its own copy of the folder"));
        if (TeamTiers.Level(profile, agent.ToolId) == TeamLevel.Custom) view.Badges.Children.Add(ConsentBadge("Custom profile", "Options set in Settings → SicTeams"));
        view.Badges.Visibility = view.Badges.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border YoloBadge() => ConsentBadge(YoloLaunch.Name, "Runs any command and changes any file without asking", warning: true);

    private void ShowNotice(SpawnView view, string? text, bool problem = false)
    {
        view.Notice.Text = text ?? "";
        view.Notice.Foreground = problem ? _theme.WarningInk : _theme.TextSecondary;
        view.Notice.Visibility = text is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    }

    private ContentDialog SpawnDialog(string title, SpawnView view)
    {
        var dialog = Dialog(title, view.Shell, "Allow", trackOpen: false);
        dialog.Tag = view;
        dialog.CloseButtonText = "Deny";
        dialog.DefaultButton = ContentDialogButton.Close;
        // A key meant for a terminal lands on Deny, never on the ceiling: WinUI gives the keyboard to the first control in the content,
        // sooner or later after Opened, and Deny takes it from there, that once.
        void Landed(object sender, RoutedEventArgs args)
        {
            view.Shell.GotFocus -= Landed;
            FindNamed<Button>(dialog, "CloseButton")?.Focus(FocusState.Programmatic);
        }
        view.Shell.GotFocus += Landed;
        dialog.Resources["ContentDialogMaxWidth"] = 640.0;
        dialog.Resources["ContentDialogMaxHeight"] = MostSpawnHeight + 220;
        return dialog;
    }

    /// <summary>Whether <paramref name="question"/> has to wait for the dialog that is open. One answered without being shown waits for none.</summary>
    private bool SpawnQuestionWaits(SpawnQuestion question)
    {
#if SICTERM_TEST_RIG
        // The first is answered by the ceiling the rig was given (RigFirstSpawnAnswer), a start's own by _rigSpawnAnswer. A first question with only the latter is still shown, so it waits.
        if (question == SpawnQuestion.First ? _rigFirstSpawnTier is not null : _rigSpawnAnswer is not null) return false;
#endif
        return question != SpawnQuestion.None && _dialogsOpen > 0;
    }

    /// <summary>Verification: set while a start waits for another dialog to close.</summary>
    private bool _spawnAwaitsDialog;

    /// <summary>Waits until no dialog is open. What the question shows is read after it (SpawnAsync), never before.</summary>
    private async Task DialogsClosedAsync(CancellationToken stop)
    {
        _spawnAwaitsDialog = true;
        try { while (_dialogsOpen > 0) await Task.Delay(100, stop); }
        finally { _spawnAwaitsDialog = false; }
    }

    /// <summary>Shows a question made just now, with nothing awaited since the window was found free (<see cref="DialogsClosedAsync"/>).</summary>
    private async Task<bool> ShowSpawnQuestionAsync(ContentDialog dialog, Action chargeQuestion, CancellationToken stop, Button? allowRest = null)
    {
        if (_dialogsOpen > 0) throw new InvalidOperationException("Another dialog opened first.");
        stop.ThrowIfCancellationRequested();
        dialog.Opened += (_, _) =>
        {
            chargeQuestion();
            _spawnQuestion = dialog;
            if (stop.IsCancellationRequested) dialog.Hide();
        };
        void Resized(object sender, SizeChangedEventArgs args) { if (dialog.Tag is SpawnView view) SizeSpawnView(view); }
        var rest = false;
        if (allowRest is not null) allowRest.Click += (_, _) => { rest = true; dialog.Hide(); };
        var denied = false;
        dialog.CloseButtonClick += (_, _) => denied = true;
        _dialogsOpen++;
        try
        {
            UpdateDragRegions();
            _root.SizeChanged += Resized;
            using var cancel = stop.Register(() => DispatcherQueue.TryEnqueue(() => { if (_spawnQuestion == dialog) dialog.Hide(); }));
            stop.ThrowIfCancellationRequested();
            var result = await dialog.ShowAsync();
            stop.ThrowIfCancellationRequested();
            if (result == ContentDialogResult.Primary || rest) return rest;
            if (denied) throw SpawnDeclined();
            throw new TeamRefusal(TeamRefusal.Busy, "The SicTerm question closed without an answer. No sub-agent started.");
        }
        finally
        {
            _root.SizeChanged -= Resized;
            _spawnQuestion = null;
            _dialogsOpen--;
            UpdateDragRegions();
        }
    }

    private const string CustomWarning = "Custom options can allow edits and commands without asking.";

    private static string CustomOptions(TeamProfile profile) => "Custom options · " + (profile.Arguments.Length == 0 ? "None" : string.Join(" ", profile.Arguments));

    /// <summary>A profile's permission mode in its own words with the level it counts as where they differ, its model, and its id.</summary>
    private static string ProfileLine(TeamProfile profile, AgentDefinition agent, SpawnEffort preview)
    {
        var level = TeamTiers.Level(profile, agent.ToolId);
        var name = TeamTiers.LevelLabel(level);
        var mode = profile.PermissionMode is not { Length: > 0 } own || own == name ? name : level == TeamLevel.Custom ? own : $"{own} ({name} level)";
        return $"{mode} · Model {preview.LaunchModel ?? "Agent default"} · Profile {profile.Id}";
    }

    /// <summary>
    /// An agent Allow covers, by its icon alone where it has its own; its name is the tooltip's and a screen reader's. One drawn as a
    /// letter has its name beside it, since a letter alone does not say which agent it is.
    /// </summary>
    private StackPanel CoverageMark(SpawnCoverage coverage)
    {
        // A background, so the whole of it has the tooltip.
        var mark = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Background = _theme.Transparent };
        mark.Children.Add(_theme.AgentTile(coverage.Agent.ToolId, 20));
        if (!_theme.HasAgentImage(coverage.Agent.ToolId, 20)) mark.Children.Add(_theme.BodyText(coverage.Agent.Name, 13));
        ToolTipService.SetToolTip(mark, coverage.Spoken);
        AutomationProperties.SetName(mark, coverage.Spoken);
        return mark;
    }

    /// <summary>
    /// The first question in a conversation: this start, the ceiling, and the agents it covers by the level each reaches, then the full
    /// task and every profile covered, a tab each. Under Every time in a conversation SicTerm can follow, Allow for the rest of this
    /// conversation is offered above Allow. Custom profiles keep their own ticks in view, outside both tabs. <paramref name="held"/> is
    /// the approval that holds for the lead's confirmed conversation, if one does: the ceiling and the custom ticks start from it.
    /// </summary>
    private async Task<(TeamConsent Consent, bool SaveAsDefault, bool AllowRest)> ConfirmFirstSpawnAsync(SessionPane lead, TeamProfile profile,
        AgentDefinition definition, string role, string folder, string? root, string task, string? requestedEffort, string? requestedModel, bool useWorktree,
        TeamConsent? held, bool canTrack, Action chargeQuestion, CancellationToken stop)
    {
        // Those of the host it is to run on: an approval is for that host alone (TeamConversation).
        var target = definition.RunsOn;
        var agents = target.IsLocal ? WindowsAgents : _preferences.Agents.Where(agent => agent.RunsOn == target).ToList();
        // With Never only a custom profile gets here, asked about for every start.
        var (everyTime, never, offersRest) = (_preferences.TeamAskEverySpawn, _preferences.TeamSpawnPrompt == SpawnPrompts.Never, SpawnPrompts.OffersRest(_preferences.TeamSpawnPrompt, canTrack));
#if SICTERM_TEST_RIG
        if (RigFirstSpawnAnswer() is { } answer)
        {
            if (!answer.Allowed) throw SpawnDeclined();
            return (new TeamConsent(answer.Tier, SpawnChoice.ForTier(agents, ProfilesOn(target), answer.Tier, requestedEffort), RigTicks()), answer.SaveAsDefault, false);
        }
#endif
        var view = SpawnRequest(lead, definition, role, folder, root, task);
        var tierBox = view.Ceiling = new ComboBox { MinWidth = 120 };
        AutomationProperties.SetName(tierBox, "Permission ceiling for this conversation");
        var yolo = _preferences.AllowYoloMode;
        foreach (var word in TeamTiers.ChoicesFor(yolo)) tierBox.Items.Add(new ComboBoxItem { Content = TeamTiers.ShortLabel(word), Tag = word });
        var defaultCeiling = _preferences.TeamDefaultCeiling;
        var initial = held?.Tier ?? TeamTiers.Opening(defaultCeiling, profile, definition.ToolId, yolo);
        tierBox.SelectedItem = tierBox.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == initial);
        string Tier() => tierBox.SelectedItem is ComboBoxItem { Tag: string word } ? word : initial;
        var save = view.Save = new CheckBox { Content = "Save as default" };
        ToolTipService.SetToolTip(save, "Makes this the default permission ceiling, the Mode in Settings → SicTeams. Profile switches stay as they are.");
        var ceilingRow = new TileWrapPanel { Spacing = 12 };
        ceilingRow.Children.Add(new Border { Child = _theme.BodyText("Permission ceiling", 13, 600), MinHeight = 32 });
        ceilingRow.Children.Add(tierBox);
        ceilingRow.Children.Add(save);
        // Once Save is ticked, the default it replaces.
        var saveNote = view.SaveNote = ConsentLine("", true);
        var tierLabel = view.CeilingText = ConsentLine("", true);
        var ceiling = new StackPanel { Spacing = 4 };
        foreach (var part in new UIElement[] { ceilingRow, saveNote, tierLabel, ConsentLine(never
            ? "SicTerm asks before each custom profile starts. Built-in profiles start unasked, up to " + TeamTiers.ShortLabel(TeamTiers.DefaultCeiling(defaultCeiling, yolo)) + "."
            : !canTrack ? "SicTerm cannot verify the current conversation, so it asks before each start."
            : everyTime ? "SicTerm still asks before each start." : target.IsLocal ? "Allow covers these agents for the rest of this conversation." : "Allow covers these agents in " + target.Name + " for the rest of this conversation.", true) })
            ceiling.Children.Add(part);
        view.Head.Children.Add(ceiling);
        var rows = view.Agents = new StackPanel { Spacing = 6 };
        view.Head.Children.Add(rows);
        var customs = view.Custom = new StackPanel { Spacing = 4 };
        view.Head.Children.Add(customs);
        var details = view.Profiles = new StackPanel { Spacing = 10 };
        var excluded = view.NotCovered = new StackPanel { Spacing = 10 };
        var inspect = new StackPanel { Spacing = 10 };
        inspect.Children.Add(details);
        inspect.Children.Add(excluded);
        inspect.Children.Add(ConsentLine("Manage profiles in Settings → SicTeams", true));
        view.CoveredPane.Content = inspect;
        var taskTab = view.TaskTab = new SelectorBarItem { Text = "Full task from the lead" };
        var coveredTab = view.CoveredTab = new SelectorBarItem();
        // Its first word in line with the rest, without the bar's own margin round it.
        var tabs = view.Tabs = new SelectorBar { Margin = new Thickness(-12, -8, 0, -8) };
        tabs.Items.Add(taskTab);
        tabs.Items.Add(coveredTab);
        tabs.SelectedItem = taskTab;
        tabs.SelectionChanged += (_, _) =>
        {
            // Not the item's own IsSelected, which waits until the bar is in view.
            var covered = tabs.SelectedItem == coveredTab;
            view.TaskPane.Visibility = covered ? Visibility.Collapsed : Visibility.Visible;
            view.CoveredPane.Visibility = covered ? Visibility.Visible : Visibility.Collapsed;
        };
        view.Head.Children.Add(tabs);
        var dialog = SpawnDialog("Allow sub-agents in this conversation?", view);
        Button? rest = null;
        if (offersRest)
        {
            var restButton = rest = RestButton(view);
            // Available exactly when Allow is: a custom profile still unticked, or no profile at this ceiling, allows neither.
            dialog.RegisterPropertyChangedCallback(ContentDialog.IsPrimaryButtonEnabledProperty, (_, _) => restButton.IsEnabled = dialog.IsPrimaryButtonEnabled);
        }
        var shown = new List<SpawnChoice>();
        var ticks = new Dictionary<string, CheckBox>();
        // What was ticked or unticked by hand, kept while the rows are made anew.
        var byHand = new CustomTicks();
        var entries = new List<(StackPanel Detail, Func<bool> Covered)>();
        // Saving changes the default ceiling and no profile, so the rows are the same either way.
        save.Checked += (_, _) => SaySaved();
        save.Unchecked += (_, _) => SaySaved();
        void SaySaved()
        {
            var changes = save.IsChecked == true ? TeamTiers.SaveNote(defaultCeiling, Tier(), yolo) : null;
            saveNote.Text = changes is null ? "" : changes + (_preferences.Agents.Any(agent => !agent.RunsOn.IsLocal) ? " Settings → SicTeams applies to Windows and WSL alike." : "");
            saveNote.Visibility = saveNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        // The tab's count and the list in it are one: what Allow covers now. The rest are listed apart, under their own words.
        void ListProfiles()
        {
            details.Children.Clear();
            excluded.Children.Clear();
            excluded.Children.Add(_theme.BodyText("Not covered", 13));
            foreach (var (detail, isCovered) in entries) (isCovered() ? details : excluded).Children.Add(detail);
            excluded.Visibility = excluded.Children.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            coveredTab.Text = $"Covered profiles ({details.Children.Count})";
        }
        void FillRows()
        {
            rows.Children.Clear();
            customs.Children.Clear();
            entries.Clear();
            shown.Clear();
            ticks.Clear();
            var tier = Tier();
            tierLabel.Text = TeamTiers.Label(tier);
            SaySaved();
            // Those of this host, as they are: what the start resolves against.
            var effective = ProfilesOn(target);
            var resolved = TeamTiers.Resolve(profile, tier, effective, definition.ToolId);
            var choices = SpawnChoice.ForTier(agents, effective, tier, requestedEffort);
            foreach (var (level, covered) in SpawnCoverage.ByLevel(SpawnCoverage.Of(choices)))
            {
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var name = _theme.Caption("Up to " + TeamTiers.LevelLabel(level));
                name.MinWidth = 92;
                var marks = new TileWrapPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
                foreach (var coverage in covered) marks.Children.Add(CoverageMark(coverage));
                Grid.SetColumn(marks, 1);
                row.Children.Add(name);
                row.Children.Add(marks);
                rows.Children.Add(row);
            }
            // The agents Allow covers nothing of, by name. Under Read-only, one with no profile agents may start is named as well.
            var (none, cannotStart) = SpawnCoverage.Uncovered(agents, effective, choices, tier);
            dialog.IsPrimaryButtonEnabled = false;
            ShowTarget(view, resolved ?? profile, definition, null, requestedEffort, requestedModel, useWorktree);
            ShowNotice(view, NoProfile(profile, definition, tier).Message, problem: true);
            foreach (var group in TeamProfiles.Presented(effective.Where(item => item.AllowSpawn)).GroupBy(item => item.Agent))
            {
                var agent = agents.FirstOrDefault(item => item.Id == group.Key);
                if (agent is not { IsOn: true } || !AgentAdapters.Of(agent).CanBeChild) continue;
                var available = choices.Where(item => item.Agent.Id == agent.Id).OrderByDescending(item => item.Level == TeamLevel.Custom ? -1 : (int)item.Level).ToList();
                foreach (var choice in available)
                {
                    var starts = choice.Profile;
                    var requested = starts.Id == resolved?.Id;
                    var custom = choice.Level == TeamLevel.Custom;
                    var note = TeamTiers.Unasked(starts, agent.ToolId) ?? CustomWarning;
                    var detail = new StackPanel { Spacing = 2 };
                    entries.Add((detail, () => choice.Preview is not null && (!custom || ticks.GetValueOrDefault(starts.Id)?.IsChecked == true)));
                    var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    heading.Children.Add(_theme.AgentTile(agent.ToolId, 16));
                    heading.Children.Add(_theme.BodyText(TeamProfiles.FullName(starts, agent.Name), 13, 600));
                    if (custom) heading.Children.Add(ConsentBadge("Custom", "Starts only when selected above"));
                    if (choice.Level == TeamLevel.Yolo) heading.Children.Add(YoloBadge());
                    detail.Children.Add(heading);
                    if (choice.Preview is not { } preview)
                    {
                        detail.Children.Add(ConsentLine("Does not start · " + choice.Problem, true));
                        if (requested) ShowNotice(view, choice.Problem, problem: true);
                        continue;
                    }
                    shown.Add(choice);
                    // The requested start shows the model and effort the child gets, spawn's model included; consent still compares the
                    // preview without it. A model this start refuses shows the refusal, and Allow stays off.
                    var (display, refused) = requested ? choice.ShownFor(profile, requestedModel, effective) : (preview, (string?)null);
                    var line = ProfileLine(starts, agent, display ?? preview);
                    detail.Children.Add(ConsentLine(line, true));
                    if (custom) detail.Children.Add(ConsentLine(CustomOptions(starts), true));
                    detail.Children.Add(ConsentLine(note, true));
                    if (requested)
                    {
                        ShowTarget(view, starts, agent, display, requestedEffort, requestedModel, useWorktree);
                        if (display is null) ShowNotice(view, refused, problem: true);
                        else ShowNotice(view, custom ? "Starts only when selected below. " + note
                            : WithLowered(profile, starts, agent, tier, note), problem: choice.Level == TeamLevel.Yolo);
                        dialog.IsPrimaryButtonEnabled = display is not null && !custom;
                    }
                    if (!custom) continue;
                    // Unticked is no decision: a later request for this profile asks again. One already allowed in this
                    // conversation, as shown now, starts ticked so a new answer keeps it. One set by hand stays as it was set.
                    var ticked = byHand.IsTicked(starts.Id, held?.Covers(starts, agent, preview.ConsentModel) == true);
                    var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    label.Children.Add(_theme.AgentTile(agent.ToolId, 18));
                    var name = _theme.BodyText(TeamProfiles.FullName(starts, agent.Name), 13, 600);
                    name.MaxWidth = 360;
                    ToolTipService.SetToolTip(name, name.Text);
                    label.Children.Add(name);
                    label.Children.Add(ConsentBadge("Custom", CustomWarning));
                    var tick = new CheckBox { Content = label, IsChecked = ticked };
                    AutomationProperties.SetName(tick, TeamProfiles.FullName(starts, agent.Name) + ", custom profile");
                    ticks.Add(starts.Id, tick);
                    tick.Checked += (_, _) => { byHand.Set(starts.Id, true); ListProfiles(); };
                    tick.Unchecked += (_, _) => { byHand.Set(starts.Id, false); ListProfiles(); };
                    if (requested)
                    {
                        dialog.IsPrimaryButtonEnabled = ticked && display is not null;
                        tick.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = display is not null;
                        tick.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
                    }
                    // The model too, unless it is among the options just named.
                    var model = (display ?? preview).LaunchModel ?? "Agent default";
                    var options = ConsentLine(CustomOptions(starts) + (starts.Arguments.Contains(model) ? "" : " · Model " + model), true);
                    options.Margin = new Thickness(28, 0, 0, 0);
                    customs.Children.Add(tick);
                    customs.Children.Add(options);
                }
            }
            if (none.Count > 0) rows.Children.Add(ConsentLine($"No profile at or below {TeamTiers.ShortLabel(tier)} · " + string.Join(", ", none), true));
            if (cannotStart.Count > 0) rows.Children.Add(ConsentLine("No built-in profile can start · " + string.Join(", ", cannotStart), true));
            if (ticks.Count > 0) customs.Children.Add(ConsentLine(CustomWarning + " Each starts only when selected.", true));
            customs.Visibility = ticks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ListProfiles();
        }
        tierBox.SelectionChanged += (_, _) => FillRows();
        FillRows();
        if (rest is not null) rest.IsEnabled = dialog.IsPrimaryButtonEnabled;
        var allowRest = await ShowSpawnQuestionAsync(dialog, chargeQuestion, stop, rest);
        return (new TeamConsent(Tier(), shown, ticks.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key)), save.IsChecked == true, allowRest);
    }

    /// <summary>What a profile does unasked, after the profile the lead asked for where the ceiling put this one in its place.</summary>
    private static string WithLowered(TeamProfile requested, TeamProfile starts, AgentDefinition agent, string tier, string note) =>
        TeamTiers.Lowered(requested, starts, agent.Name, tier) is { } lowered ? lowered + " " + note : note;

    /// <summary>
    /// One start's own question, under an approval that already covers it: the same request, with the rest of the height for its task.
    /// <paramref name="requested"/> is the profile the lead asked for, which the approval's ceiling, <paramref name="tier"/>, may have
    /// lowered to <paramref name="profile"/>.
    /// </summary>
    private async Task<bool> ConfirmNextSpawnAsync(SessionPane lead, TeamProfile requested, TeamProfile profile, string tier, AgentDefinition agent, string role,
        string folder, string? root, string task, SpawnEffort effort, bool useWorktree, bool canTrack, Action chargeQuestion, CancellationToken stop)
    {
        var offersRest = SpawnPrompts.OffersRest(_preferences.TeamSpawnPrompt, canTrack);
#if SICTERM_TEST_RIG
        if (_rigSpawnAnswer is { } answer)
        {
            if (answer == "deny") throw SpawnDeclined();
            return offersRest && answer == "rest";
        }
#endif
        var custom = TeamTiers.Level(profile, agent.ToolId) == TeamLevel.Custom;
        var view = SpawnRequest(lead, agent, role, folder, root, task, [ProfileLine(profile, agent, effort), .. custom ? new[] { CustomOptions(profile) } : []]);
        ShowTarget(view, profile, agent, effort, null, effort.RequestedModel, useWorktree);
        ShowNotice(view, WithLowered(requested, profile, agent, tier, TeamTiers.Unasked(profile, agent.ToolId) ?? CustomWarning), problem: TeamTiers.Level(profile, agent.ToolId) == TeamLevel.Yolo);
        if (!canTrack) view.Head.Children.Add(ConsentLine("SicTerm cannot verify the current conversation. Each start requires confirmation.", true));
        view.Head.Children.Add(_theme.BodyText("Full task from the lead", 13, 600));
        var dialog = SpawnDialog("Allow this sub-agent?", view);
        return await ShowSpawnQuestionAsync(dialog, chargeQuestion, stop, offersRest ? RestButton(view) : null);
    }
}
