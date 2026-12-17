using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// Settings → SicTeams, agent teams' own tab beside Agents since December 16, 2026: whether agents may direct panes, the mode
/// (Safe (Ask) or Safe Auto, read from the profiles' switches and Custom when they match neither), and what a lead says before
/// spawning, always in view; the team's voice (the user's name, the style, a sub-agent's opening line, the user's
/// own instructions for leads and teammates, and a preview of the rules they make); then two cards folded by default, the
/// profiles agents may start with the limits on them, and the Antigravity plugin with the notifications and the rules to copy.
/// Each change is saved at once and reaches leads and sub-agents started after it: a lead asks SicTerm for its rules as it
/// starts (TeamProtocol.Rules), and each brief is written as its sub-agent starts.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The SicTeams page's summaries, read again when the tab is shown.</summary>
    private Action? _sicTeamsRefresh;

    private void BuildSicTeamsPage(StackPanel page)
    {
        page.Children.Add(Section("SicTeams"));

        // 1. Enable and narration, always in view.
        var allow = new ToggleSwitch { Header = "Let agents direct other panes", IsOn = _preferences.AllowAgentTeams };
        allow.Toggled += (_, _) => SetAllowAgentTeams(allow.IsOn);
        Explain(allow, "Claude Code, Codex and OpenCode panes started from now on get SicTerm's tools, and Antigravity panes with its plugin installed (Connectors & alerts). A pane directs sub-agents once the Direct switch in its header is on and the first one is allowed.");
        page.Children.Add(allow);

        // The mode is read from the profiles' switches below, never saved, so a change made profile by profile shows as Custom.
        var mode = new ComboBox { Header = "Mode", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var word in TeamModes.Presets) mode.Items.Add(new ComboBoxItem { Content = TeamModes.Label(word), Tag = word });
        var custom = new ComboBoxItem { Content = TeamModes.Label(TeamModes.Custom), Tag = TeamModes.Custom, IsEnabled = false };
        mode.Items.Add(custom);
        var profileToggles = new Dictionary<string, ToggleSwitch>(StringComparer.Ordinal);
        var syncing = false;
        void ShowMode()
        {
            var now = TeamModes.Of(Profiles);
            syncing = true;
            mode.SelectedItem = mode.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == now);
            syncing = false;
        }
        var modeCaption = _theme.Caption("Safe (Ask): agents start only profiles that ask before each edit and command. Safe Auto also lets them start Claude Code · Auto-edit, Codex · Auto-edit and Antigravity · Auto. In both, each pane's first sub-agent is confirmed, folders stay bounded, and any other prompt waits for the user.");
        modeCaption.TextWrapping = TextWrapping.Wrap; modeCaption.TextTrimming = TextTrimming.None;
        page.Children.Add(mode);
        page.Children.Add(modeCaption);
        var narration = TeamChoiceBox("Before spawning", TeamNarration.Choices, TeamNarration.Label, _preferences.TeamLeadNarration, word => { _preferences.TeamLeadNarration = word; SavePreferences(); });
        Explain(narration, "What a lead says, or asks, before it starts, follows up with or closes a sub-agent");
        page.Children.Add(narration);

        // 2. The team's voice.
        page.Children.Add(Section("Team voice & communication"));
        var name = new TextBox { Header = "Your name", Text = _preferences.TeamUserName ?? "", PlaceholderText = "e.g. Chris", MaxLength = TeamVoice.MaxName };
        name.TextChanged += (_, _) => { _preferences.TeamUserName = string.IsNullOrWhiteSpace(name.Text) ? null : name.Text; SavePreferences(); };
        Explain(name, "What leads and sub-agents call the user; without one, a lead asks once");
        page.Children.Add(name);
        var style = TeamChoiceBox("Communication style", TeamStyle.Choices, TeamStyle.Label, _preferences.TeamStyle, word => { _preferences.TeamStyle = word; SavePreferences(); });
        Explain(style, "How leads and sub-agents talk. Minimal keeps SicTerm's protocol rules alone.");
        page.Children.Add(style);
        var greeting = new ToggleSwitch { Header = "Opening acknowledgment", IsOn = _preferences.TeamSubAgentGreeting };
        greeting.Toggled += (_, _) => { _preferences.TeamSubAgentGreeting = greeting.IsOn; SavePreferences(); };
        Explain(greeting, "A sub-agent opens with a one-line acknowledgment of its task");
        page.Children.Add(greeting);
        page.Children.Add(TeamInstructionsBox("Custom orchestrator instructions", "Added to every lead's rules", _preferences.TeamLeadCustomRules, text => _preferences.TeamLeadCustomRules = text));
        page.Children.Add(TeamInstructionsBox("Custom teammate instructions", "Added to every sub-agent's brief", _preferences.TeamChildCustomRules, text => _preferences.TeamChildCustomRules = text));
        var preview = Theme.TextButton("Preview composed rules", "The rules a lead gets and the guidelines at the head of a sub-agent's brief, as these settings make them now");
        preview.HorizontalAlignment = HorizontalAlignment.Left;
        var previewFlyout = new Flyout { Placement = FlyoutPlacementMode.Bottom };
        previewFlyout.Opening += (_, _) => previewFlyout.Content = RulesPreview();
        preview.Flyout = previewFlyout;
        page.Children.Add(preview);
        var applies = _theme.Tertiary("Applies to leads and sub-agents started from now on.");
        applies.TextWrapping = TextWrapping.Wrap; applies.TextTrimming = TextTrimming.None;
        page.Children.Add(applies);

        // 3. Profiles and limits, folded.
        var profiles = new StackPanel();
        var (profilesCard, profilesSummary) = TeamFoldingCard("Sub-agent profiles & limits", profiles);
        void ProfilesSummary() => profilesSummary.Text = Profiles.Count(profile => profile.AllowSpawn) + " of " + Profiles.Count + " enabled · " + TeamLimitsNow.RunningChildren + " active max";
        var note = _theme.Caption("Agents start sub-agents only from these profiles, by id, and never pass options of their own. A sub-agent's permission prompts are answered by the user only.");
        note.TextWrapping = TextWrapping.Wrap; note.TextTrimming = TextTrimming.None;
        profiles.Children.Add(note);
        foreach (var profile in Profiles)
        {
            var toggle = new ToggleSwitch { Header = profile.Label, OnContent = "Agents may start it", OffContent = "Manual only", IsOn = profile.AllowSpawn };
            var id = profile.Id;
            toggle.Toggled += (_, _) =>
            {
                if (syncing) return;
                SetProfileSpawn(id, toggle.IsOn);
                ProfilesSummary();
                ShowMode();
            };
            ToolTipService.SetToolTip(toggle, "Profile " + profile.Id + ": " + string.Join(' ', profile.Arguments));
            profileToggles[id] = toggle;
            profiles.Children.Add(toggle);
        }
        mode.SelectionChanged += (_, _) =>
        {
            if (syncing || mode.SelectedItem is not ComboBoxItem { Tag: string word } || word == TeamModes.Custom) return;
            SetTeamMode(word);
            syncing = true;
            foreach (var profile in Profiles) if (profileToggles.TryGetValue(profile.Id, out var toggle)) toggle.IsOn = profile.AllowSpawn;
            syncing = false;
            ProfilesSummary();
            ShowMode();
        };
        ShowMode();
        profiles.Children.Add(TeamLimitBox("Sub-agents running at once, per lead", "Finished sub-agents left open do not count", TeamLimits.MaxRunning, () => _preferences.TeamRunningLimit,
            value => { _preferences.TeamRunningLimit = TeamLimits.ClampRunning(value); ProfilesSummary(); }));
        profiles.Children.Add(TeamLimitBox("Sub-agents started per hour, per lead", "So a loop cannot spend a plan", TeamLimits.MaxHourly, () => _preferences.TeamHourlyLimit,
            value => _preferences.TeamHourlyLimit = TeamLimits.ClampHourly(value)));
        ProfilesSummary();
        page.Children.Add(profilesCard);

        // 4. Connectors and alerts, folded.
        var connectors = new StackPanel();
        var (connectorsCard, connectorsSummary) = TeamFoldingCard("Connectors & alerts", connectors);
        void ConnectorsSummary() => connectorsSummary.Text = (AgyPluginHere == AgyPluginState.Installed ? "Antigravity plugin installed" : "Antigravity plugin not installed")
            + " · notifications " + (_preferences.TeamNotifications ? "on" : "off");
        BuildAgyPluginRow(connectors, ConnectorsSummary);
        var notify = new ToggleSwitch { Header = "Notify when a sub-agent waits", IsOn = _preferences.TeamNotifications };
        notify.Toggled += (_, _) => { _preferences.TeamNotifications = notify.IsOn; SavePreferences(); ConnectorsSummary(); };
        Explain(notify, "A Windows notification when a sub-agent waits on a prompt only the user answers while SicTerm is not in front; a click goes to its pane. Windows' Do not disturb holds it back.");
        connectors.Children.Add(notify);
        var copy = Theme.TextButton("Copy the agent rules (sic --skill)", "The rules SicTerm gives agents that direct sub-agents, as these settings make them now, for an agent that prefers them in a file of its own");
        copy.HorizontalAlignment = HorizontalAlignment.Left;
        copy.Click += (_, _) =>
        {
            try { ClipboardWrite.SetText(TeamSkill.Build(TeamVoiceNow)); NotifyBriefly("Copied to the clipboard", "The agent rules, as sic --skill prints them in a SicTerm pane."); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError("Not copied: " + exception.Message); }
        };
        connectors.Children.Add(copy);
        ConnectorsSummary();
        page.Children.Add(connectorsCard);

        _sicTeamsRefresh = () => { ProfilesSummary(); ConnectorsSummary(); ShowMode(); };
    }

    /// <summary>A drop list of <paramref name="words"/> by their labels, on <paramref name="current"/>; a choice is handed to <paramref name="chosen"/>.</summary>
    private static ComboBox TeamChoiceBox(string header, IReadOnlyList<string> words, Func<string, string> label, string current, Action<string> chosen)
    {
        var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var word in words) box.Items.Add(new ComboBoxItem { Content = label(word), Tag = word });
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == current) ?? box.Items[0];
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is ComboBoxItem { Tag: string word }) chosen(word); };
        return box;
    }

    /// <summary>A box for the user's own instructions, several lines, saved as typed (null when blank).</summary>
    private TextBox TeamInstructionsBox(string header, string tooltip, string? current, Action<string?> save)
    {
        var box = new TextBox
        {
            Header = header, Text = current ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, MaxHeight = 160,
            MaxLength = TeamSkill.MaxCustom, PlaceholderText = "Optional"
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        box.TextChanged += (_, _) => { save(TeamSettings.Instructions(box.Text)); SavePreferences(); };
        Explain(box, tooltip);
        return box;
    }

    /// <summary>A whole-number box from 1 to <paramref name="maximum"/>; a cleared box goes back to the value it had.</summary>
    private NumberBox TeamLimitBox(string header, string tooltip, int maximum, Func<int> current, Action<int> set)
    {
        var box = new NumberBox { Header = header, Minimum = 1, Maximum = maximum, Value = current(), SmallChange = 1, LargeChange = 4, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        box.ValueChanged += (_, args) =>
        {
            if (!double.IsFinite(args.NewValue)) { box.Value = current(); return; }
            var value = (int)Math.Round(args.NewValue);
            if (value == current()) return;
            set(value);
            SavePreferences();
            if (current() != value) box.Value = current();
        };
        Explain(box, tooltip);
        return box;
    }

    /// <summary>A card with a title and a summary line over <paramref name="details"/>, which a chevron shows and hides; folded to start with.</summary>
    private (Border Card, TextBlock Summary) TeamFoldingCard(string title, StackPanel details)
    {
        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(_theme.BodyText(title, 13, 600));
        var summary = _theme.Caption("");
        labels.Children.Add(summary);
        head.Children.Add(labels);
        var down = ((char)0xE70D).ToString();
        var up = ((char)0xE70E).ToString();
        var more = _theme.IconButton(down, "Show", 28, 12);
        more.VerticalAlignment = VerticalAlignment.Center;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, title);
        Grid.SetColumn(more, 1); head.Children.Add(more);
        details.Spacing = 10;
        details.Margin = new Thickness(0, 10, 4, 2);
        details.Visibility = Visibility.Collapsed;
        more.Click += (_, _) =>
        {
            var open = details.Visibility != Visibility.Visible;
            details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            more.Content = Theme.Icon(open ? up : down, 12, _theme.TextSecondary);
            ToolTipService.SetToolTip(more, open ? "Hide" : "Show");
        };
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(head);
        Grid.SetRow(details, 1); body.Children.Add(details);
        var card = new Border
        {
            Child = body, Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 6, 8)
        };
        return (card, summary);
    }

    /// <summary>Preview composed rules: the lead's rules and a sample brief's guidelines, as Settings → SicTeams makes them now.</summary>
    private UIElement RulesPreview()
    {
        var voice = TeamVoiceNow;
        var stack = new StackPanel { Spacing = 8, Width = 460 };
        void Part(string heading, string text)
        {
            var title = _theme.BodyText(heading, 13, 600);
            stack.Children.Add(title);
            var body = _theme.MonoText(text.TrimEnd());
            body.TextWrapping = TextWrapping.Wrap; body.TextTrimming = TextTrimming.None; body.IsTextSelectionEnabled = true;
            stack.Children.Add(body);
        }
        Part("Lead rules", TeamSkill.Build(voice));
        Part("Sub-agent brief guidelines (sample, from Claude Code as lead)", TaskFiles.Guidelines(voice, "Claude Code (lead)"));
        return new ScrollViewer { Content = stack, MaxHeight = 460, Padding = new Thickness(0, 0, 12, 0) };
    }
}
