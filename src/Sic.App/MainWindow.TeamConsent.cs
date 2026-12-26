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
        public required StackPanel Content { get; init; }
        /// <summary>The profile that starts, by its own name; the lead's name is beside it.</summary>
        public required TextBlock Target { get; init; }
        public required TileWrapPanel Badges { get; init; }
        /// <summary>What the profile that starts does without asking, a lower one it starts as, or why nothing starts.</summary>
        public required TextBlock Notice { get; init; }
        public required TextBlock Brief { get; init; }
        public required Expander Task { get; init; }
        public ScrollViewer? Scroll { get; set; }
        public ComboBox? Ceiling { get; set; }
        public TextBlock? CeilingText { get; set; }
        /// <summary>One row for each agent Allow covers, then the agents it does not.</summary>
        public StackPanel? Agents { get; set; }
        /// <summary>The custom profiles, each with its tick, always in view.</summary>
        public StackPanel? Custom { get; set; }
        public Expander? Covered { get; set; }
        /// <summary>The profiles Allow covers as the question stands, one element each, as many as the expander's header says.</summary>
        public StackPanel? Profiles { get; set; }
        /// <summary>Under them, the profiles it does not: a custom one not selected, and one that cannot start.</summary>
        public StackPanel? NotCovered { get; set; }
        public CheckBox? Save { get; set; }
        public Button? Rest { get; set; }
    }

    private static TeamRefusal NoProfile(AgentDefinition agent, string tier) =>
        new(TeamRefusal.Unavailable, $"{agent.Name} has no built-in profile at or below {TeamTiers.ShortLabel(tier)}.");

    private static TeamRefusal SpawnDeclined() => new(TeamRefusal.Declined, "The user declined this sub-agent.");

    private TextBlock ConsentLine(string text, bool caption = false)
    {
        var line = caption ? _theme.Caption(text) : _theme.BodyText(text, 13);
        line.TextWrapping = TextWrapping.Wrap;
        line.TextTrimming = TextTrimming.None;
        return line;
    }

    private Border ConsentBadge(string text, string tip)
    {
        var words = _theme.Caption(text);
        words.Sized(11);
        var badge = new Border
        {
            Child = words, BorderBrush = _theme.StrokeStrong, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 2), VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(badge, tip);
        return badge;
    }

    private Expander ConsentExpander(string header, UIElement content, bool expanded = false) => new()
    {
        Header = _theme.BodyText(header, 13), Content = content, IsExpanded = expanded, MinHeight = 36, Padding = new Thickness(12, 8, 4, 10),
        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
    };

    private static ScrollViewer ConsentScroll(UIElement content, double height = 200) => new() { Content = content, MaxHeight = height, Padding = new Thickness(0, 0, 12, 0) };

    /// <summary>A host as the questions name it.</summary>
    private static string ConsentHost(HostTarget host) => host.IsLocal ? "Windows" : "WSL " + host.Name;

    /// <summary>
    /// What both questions open with: who asks and what starts, each with its agent's own icon, then the role, the task in short and
    /// the folder on a line each, and the full task under them. The role and the task are the lead's words, and say so.
    /// </summary>
    private SpawnView SpawnRequest(SessionPane lead, AgentDefinition agent, string role, string summary, string folder, string? root, string task, bool taskOpen, double taskHeight = 200)
    {
        const string leadsWords = "In the lead's words";
        var leadName = _theme.BodyText(TeamAgentName(lead.Descriptor.AgentId), 14, 600);
        var target = _theme.BodyText("", 14, 600);
        var route = new RouteRow { Lead = leadName, Role = target, HorizontalAlignment = HorizontalAlignment.Left };
        // Where the two are not both on this PC, each has its host beside its name.
        var hosts = !lead.Descriptor.RunsOn.IsLocal || !agent.RunsOn.IsLocal;
        foreach (var part in new UIElement?[] { _theme.AgentTile(ToolOfAgent(lead.Descriptor.AgentId), 20), leadName, hosts ? HostBadge(ConsentHost(lead.Descriptor.RunsOn)) : null,
            _theme.BodyText("→"), _theme.AgentTile(agent.ToolId, 20), target, hosts ? HostBadge(ConsentHost(agent.RunsOn)) : null })
            if (part is not null) route.Children.Add(part);
        var badges = new TileWrapPanel { Spacing = 6 };
        var notice = ConsentLine("", true);
        var facts = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Fact(string label, string value, string? tip, int lines = 1)
        {
            var row = facts.RowDefinitions.Count;
            facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = _theme.Caption(label);
            name.VerticalAlignment = VerticalAlignment.Top;
            var words = _theme.BodyText(value, 12);
            if (lines > 1) { words.TextWrapping = TextWrapping.Wrap; words.MaxLines = lines; }
            ToolTipService.SetToolTip(words, tip is null ? value : tip + ": " + value);
            Grid.SetRow(name, row); Grid.SetRow(words, row); Grid.SetColumn(words, 1);
            facts.Children.Add(name); facts.Children.Add(words);
        }
        if (HostOf(lead) is { } host && WorkspaceOf(host) is { } found && WorkspaceName(found) is { Length: > 0 } workspace) Fact("Workspace", workspace, null);
        Fact("Role", role, leadsWords);
        Fact("Task", summary, leadsWords, lines: 2);
        Fact("Folder", HostPath.TrySplit(folder, out _, out var path) ? path : folder, null, lines: hosts ? 3 : 1);
        if (root is not null) Fact("Listed folder", root, "The folder in SicTerm's list that holds it");
        var request = new StackPanel { Spacing = 8 };
        foreach (var part in new UIElement[] { route, badges, notice, facts }) request.Children.Add(part);
        var brief = _theme.MonoText(task);
        brief.TextWrapping = TextWrapping.Wrap;
        brief.TextTrimming = TextTrimming.None;
        brief.IsTextSelectionEnabled = true;
        var full = ConsentExpander("Full task from the lead", ConsentScroll(brief, taskHeight), taskOpen);
        // Steady while the ceiling and the expanders change what is in it.
        var content = new StackPanel { Spacing = 10, MaxWidth = 540, MinWidth = Math.Clamp(_root.ActualWidth - 100, 240, 540) };
        content.Children.Add(new Border
        {
            Child = request, Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12)
        });
        content.Children.Add(full);
        return new SpawnView { Content = content, Target = target, Badges = badges, Notice = notice, Brief = brief, Task = full };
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
        if (TeamTiers.Level(profile, agent.ToolId) == TeamLevel.Custom) view.Badges.Children.Add(ConsentBadge("Custom profile", "Options set in Settings → SicTeams"));
        if ((effort is null ? requestedEffort : effort.Display is "Agent default" ? null : effort.Display) is { } level) view.Badges.Children.Add(ConsentBadge("Effort: " + level, "Reasoning effort"));
        if ((effort is null ? requestedModel : effort.LaunchModel) is { } model)
            view.Badges.Children.Add(ConsentBadge("Model: " + model, requestedModel is null ? "The model it starts with" : "The lead asked for " + requestedModel));
        if (worktree) view.Badges.Children.Add(ConsentBadge("New git worktree", "Works in its own copy of the folder"));
        view.Badges.Visibility = view.Badges.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowNotice(SpawnView view, string? text, bool problem = false)
    {
        view.Notice.Text = text ?? "";
        view.Notice.Foreground = problem ? _theme.WarningInk : _theme.TextSecondary;
        view.Notice.Visibility = text is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    }

    private ContentDialog SpawnDialog(string title, SpawnView view)
    {
        // As tall as the window allows, so the question fits unscrolled; a short window, or an open expander, scrolls it.
        view.Scroll = new ScrollViewer { Content = view.Content, MaxHeight = Math.Clamp(_root.ActualHeight - 200, 240, 660) };
        var dialog = Dialog(title, view.Scroll, "Allow", trackOpen: false);
        dialog.Tag = view;
        dialog.CloseButtonText = "Deny";
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.Resources["ContentDialogMaxWidth"] = 640.0;
        dialog.Resources["ContentDialogMaxHeight"] = 880.0;
        return dialog;
    }

    private async Task<bool> ShowSpawnQuestionAsync(ContentDialog dialog, Action chargeQuestion, CancellationToken stop, Button? allowRest = null)
    {
        while (_dialogsOpen > 0) await Task.Delay(100, stop);
        stop.ThrowIfCancellationRequested();
        dialog.Opened += (_, _) =>
        {
            chargeQuestion();
            _spawnQuestion = dialog;
            if (stop.IsCancellationRequested) dialog.Hide();
        };
        var rest = false;
        if (allowRest is not null) allowRest.Click += (_, _) => { rest = true; dialog.Hide(); };
        var denied = false;
        dialog.CloseButtonClick += (_, _) => denied = true;
        _dialogsOpen++;
        try
        {
            UpdateDragRegions();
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
    /// The first question in a conversation: this start, the ceiling, and the agents it covers, a line each, with every profile
    /// under Covered profiles. Under Every time, and while SicTerm cannot follow the lead's conversation, it is also this start's own
    /// question, so the task shows in full; under Every time in a conversation it can follow, Allow for the rest of this
    /// conversation is offered beside Allow. Custom profiles keep their own ticks in view, outside every expander. <paramref name="held"/> is the approval that holds for the lead's
    /// confirmed conversation, if one does: the ceiling and the custom ticks start from it.
    /// </summary>
    private async Task<(TeamConsent Consent, bool SaveAsDefault, bool AllowRest)> ConfirmFirstSpawnAsync(SessionPane lead, TeamProfile profile,
        AgentDefinition definition, string role, string folder, string? root, string summary, string task, string? requestedEffort, string? requestedModel, bool useWorktree,
        TeamConsent? held, bool canTrack, Action chargeQuestion, CancellationToken stop)
    {
        // Those of the host it is to run on: an approval is for that host alone (TeamConversation).
        var target = definition.RunsOn;
        var profiles = ProfilesOn(target);
        var agents = target.IsLocal ? WindowsAgents : _preferences.Agents.Where(agent => agent.RunsOn == target).ToList();
        var everyTime = _preferences.TeamAskEverySpawn;
#if SICTERM_TEST_RIG
        if (RigFirstSpawnAnswer() is { } answer)
        {
            if (!answer.Allowed) throw SpawnDeclined();
            return (new TeamConsent(answer.Tier, SpawnChoice.ForTier(agents, TeamTiers.Effective(profiles, answer.Tier, answer.SaveAsDefault, ToolOfAgent), answer.Tier, requestedEffort), RigTicks()), answer.SaveAsDefault, false);
        }
#endif
        // A shorter box than the next question's, since the ceiling and the agents are under it.
        var view = SpawnRequest(lead, definition, role, summary, folder, root, task, taskOpen: everyTime || !canTrack, taskHeight: 120);
        var content = view.Content;
        var tierBox = view.Ceiling = new ComboBox { MinWidth = 140 };
        AutomationProperties.SetName(tierBox, "Permission ceiling for this conversation");
        foreach (var word in TeamTiers.Choices) tierBox.Items.Add(new ComboBoxItem { Content = TeamTiers.ShortLabel(word), Tag = word });
        var initial = held?.Tier ?? TeamTiers.Of(TeamModes.Of(profiles, ToolOfAgent), profile);
        tierBox.SelectedItem = tierBox.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == initial);
        string Tier() => tierBox.SelectedItem is ComboBoxItem { Tag: string word } ? word : initial;
        var ceiling = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        ceiling.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ceiling.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ceiling.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ceiling.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ceiling.Children.Add(_theme.BodyText("Permission ceiling", 13, 600));
        Grid.SetColumn(tierBox, 1);
        ceiling.Children.Add(tierBox);
        var tierLabel = view.CeilingText = ConsentLine("", true);
        Grid.SetRow(tierLabel, 1); Grid.SetColumnSpan(tierLabel, 2);
        ceiling.Children.Add(tierLabel);
        content.Children.Add(ceiling);
        var covers = new StackPanel { Spacing = 6 };
        covers.Children.Add(ConsentLine(!canTrack
            ? "SicTerm cannot verify the current conversation, so it asks before each start."
            : everyTime ? "SicTerm still asks before each start." : target.IsLocal ? "Allow covers these agents for the rest of this conversation." : "Allow covers these agents in " + target.Name + " for the rest of this conversation.", true));
        var rows = view.Agents = new StackPanel { Spacing = 4 };
        covers.Children.Add(rows);
        content.Children.Add(covers);
        var customs = view.Custom = new StackPanel { Spacing = 4 };
        content.Children.Add(customs);
        var details = view.Profiles = new StackPanel { Spacing = 10 };
        var excluded = view.NotCovered = new StackPanel { Spacing = 10 };
        var inspect = new StackPanel { Spacing = 10 };
        inspect.Children.Add(details);
        inspect.Children.Add(excluded);
        var coveredHeader = _theme.BodyText("", 13);
        var covered = view.Covered = ConsentExpander("", ConsentScroll(inspect));
        covered.Header = coveredHeader;
        content.Children.Add(covered);
        var save = view.Save = new CheckBox { Content = "Save this ceiling as the default in Settings → SicTeams" };
        content.Children.Add(save);
        // Read-only matches no Settings preset, so it cannot be saved as the default.
        var saveNote = ConsentLine("Read-only applies to this conversation only; no Settings → SicTeams preset matches it.", true);
        content.Children.Add(saveNote);
        var dialog = SpawnDialog("Allow sub-agents in this conversation?", view);
        Button? rest = null;
        if (everyTime && canTrack)
        {
            rest = view.Rest = new Button { Content = "Allow for the rest of this conversation", HorizontalAlignment = HorizontalAlignment.Stretch };
            content.Children.Add(rest);
            // Available exactly when Allow is: a custom profile still unticked, or no profile at this ceiling, allows neither.
            var restButton = rest;
            dialog.RegisterPropertyChangedCallback(ContentDialog.IsPrimaryButtonEnabledProperty, (_, _) => restButton.IsEnabled = dialog.IsPrimaryButtonEnabled);
        }
        var shown = new List<SpawnChoice>();
        var ticks = new Dictionary<string, CheckBox>();
        var entries = new List<(StackPanel Detail, Func<bool> Covered)>();
        var refreshing = false;
        void RefreshRows()
        {
            refreshing = true;
            try { FillRows(); }
            finally { refreshing = false; }
        }
        // Saving changes which profiles agents may start, so the rows are previewed against the list the save would leave
        // (TeamTiers.Effective), and the spawn resolves against that same list; unticked, against the profiles as they are.
        save.Checked += (_, _) => { if (!refreshing) RefreshRows(); };
        save.Unchecked += (_, _) => { if (!refreshing) RefreshRows(); };
        // The header's count and the list under it are one: what Allow covers now. The rest are listed apart, under their own words.
        void ListProfiles()
        {
            details.Children.Clear();
            excluded.Children.Clear();
            excluded.Children.Add(_theme.BodyText("Not covered", 13));
            foreach (var (detail, isCovered) in entries) (isCovered() ? details : excluded).Children.Add(detail);
            excluded.Visibility = excluded.Children.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            coveredHeader.Text = $"Covered profiles ({details.Children.Count})";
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
            var savable = TeamTiers.ModeOf(tier) is not null;
            save.IsEnabled = savable;
            if (!savable) save.IsChecked = false;
            saveNote.Visibility = savable ? Visibility.Collapsed : Visibility.Visible;
            var effective = TeamTiers.Effective(profiles, tier, save.IsChecked == true, ToolOfAgent);
            var resolved = TeamTiers.Resolve(profile, tier, effective, definition.ToolId);
            var choices = SpawnChoice.ForTier(agents, effective, tier, requestedEffort);
            foreach (var coverage in SpawnCoverage.Of(choices))
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(_theme.AgentTile(coverage.Agent.ToolId, 18));
                row.Children.Add(_theme.BodyText(coverage.Agent.Name, 13, 600));
                row.Children.Add(_theme.Caption(coverage.Text));
                rows.Children.Add(row);
            }
            // The agents Allow covers nothing of. Under Read-only, one with no profile agents may start is named as well.
            var none = tier == TeamTiers.ReadOnly ? SpawnChoice.ReadOnlyCoverage(agents, effective).Uncovered : [];
            dialog.IsPrimaryButtonEnabled = false;
            ShowTarget(view, resolved ?? profile, definition, null, requestedEffort, requestedModel, useWorktree);
            ShowNotice(view, NoProfile(definition, tier).Message, problem: true);
            foreach (var group in TeamProfiles.Presented(effective.Where(item => item.AllowSpawn)).GroupBy(item => item.Agent))
            {
                var agent = agents.FirstOrDefault(item => item.Id == group.Key);
                if (agent is not { IsOn: true } || !AgentAdapters.Of(agent).CanBeChild) continue;
                var available = choices.Where(item => item.Agent.Id == agent.Id).OrderByDescending(item => item.Level == TeamLevel.Custom ? -1 : (int)item.Level).ToList();
                // An agent with only custom profiles has none at Read-only either, since that ceiling admits no custom profile.
                if (!available.Any(item => item.Level != TeamLevel.Custom)
                    && (group.Any(item => TeamTiers.Level(item, agent.ToolId) != TeamLevel.Custom) || available.Count == 0)
                    && !none.Contains(agent.Name))
                    none.Add(agent.Name);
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
                            : (starts.Id == profile.Id ? "" : $"{TeamProfiles.FullName(profile, agent.Name)} was requested; this ceiling lowers it. ") + note);
                        dialog.IsPrimaryButtonEnabled = display is not null && !custom;
                    }
                    if (!custom) continue;
                    // Unticked is no decision: a later request for this profile asks again. One already allowed in this
                    // conversation, as shown now, starts ticked so a new answer keeps it.
                    var allowed = held?.Covers(starts, agent, preview.ConsentModel) == true;
                    var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    label.Children.Add(_theme.AgentTile(agent.ToolId, 18));
                    var name = _theme.BodyText(TeamProfiles.FullName(starts, agent.Name), 13, 600);
                    name.MaxWidth = 360;
                    ToolTipService.SetToolTip(name, name.Text);
                    label.Children.Add(name);
                    label.Children.Add(ConsentBadge("Custom", CustomWarning));
                    var tick = new CheckBox { Content = label, IsChecked = allowed };
                    AutomationProperties.SetName(tick, TeamProfiles.FullName(starts, agent.Name) + ", custom profile");
                    ticks.Add(starts.Id, tick);
                    tick.Checked += (_, _) => ListProfiles();
                    tick.Unchecked += (_, _) => ListProfiles();
                    if (requested)
                    {
                        dialog.IsPrimaryButtonEnabled = allowed && display is not null;
                        tick.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = display is not null;
                        tick.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
                    }
                    var options = ConsentLine(CustomOptions(starts) + " · Model " + ((display ?? preview).LaunchModel ?? "Agent default"), true);
                    options.Margin = new Thickness(28, 0, 0, 0);
                    customs.Children.Add(tick);
                    customs.Children.Add(options);
                }
            }
            if (none.Count > 0) rows.Children.Add(ConsentLine($"No profile at or below {TeamTiers.ShortLabel(tier)} · " + string.Join(", ", none), true));
            if (ticks.Count > 0) customs.Children.Add(ConsentLine(CustomWarning + " Each starts only when selected.", true));
            customs.Visibility = ticks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ListProfiles();
        }
        tierBox.SelectionChanged += (_, _) => RefreshRows();
        RefreshRows();
        if (rest is not null) rest.IsEnabled = dialog.IsPrimaryButtonEnabled;
        var allowRest = await ShowSpawnQuestionAsync(dialog, chargeQuestion, stop, rest);
        return (new TeamConsent(Tier(), shown, ticks.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key)), save.IsChecked == true, allowRest);
    }

    /// <summary>One start's own question, under an approval that already covers it: the same request, with the task in full.</summary>
    private async Task<bool> ConfirmNextSpawnAsync(SessionPane lead, TeamProfile profile, AgentDefinition agent, string role,
        string folder, string? root, string summary, string task, SpawnEffort effort, bool useWorktree, bool canTrack, Action chargeQuestion, CancellationToken stop)
    {
#if SICTERM_TEST_RIG
        if (_rigSpawnAnswer is { } answer)
        {
            if (answer == "deny") throw SpawnDeclined();
            return canTrack && answer == "rest";
        }
#endif
        var view = SpawnRequest(lead, agent, role, summary, folder, root, task, taskOpen: true);
        ShowTarget(view, profile, agent, effort, null, effort.RequestedModel, useWorktree);
        ShowNotice(view, TeamTiers.Unasked(profile, agent.ToolId) ?? CustomWarning);
        view.Content.Children.Add(ConsentLine(ProfileLine(profile, agent, effort), true));
        if (TeamTiers.Level(profile, agent.ToolId) == TeamLevel.Custom) view.Content.Children.Add(ConsentLine(CustomOptions(profile), true));
        var dialog = SpawnDialog("Allow this sub-agent?", view);
        if (!canTrack)
        {
            view.Content.Children.Add(ConsentLine("SicTerm cannot verify the current conversation. Each start requires confirmation.", true));
            return await ShowSpawnQuestionAsync(dialog, chargeQuestion, stop);
        }
        var rest = view.Rest = new Button { Content = "Allow for the rest of this conversation", HorizontalAlignment = HorizontalAlignment.Stretch };
        view.Content.Children.Add(rest);
        return await ShowSpawnQuestionAsync(dialog, chargeQuestion, stop, rest);
    }
}
