using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Sic.App.Controls;
using Sic.Core.Appearance;
using Sic.Core.Shell;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// Settings → SicTeams, agent teams' own tab beside Agents since December 16, 2026, made compact on December 21, 2026. Always in
/// view: whether agents may direct panes; the lead agents found on this PC, each with its own icon and whether it is ready, and
/// Antigravity's plugin with its Install, Update or Remove beside it; history access in every pane; the mode (Read-only, Ask,
/// Auto-edit or Auto, the default permission ceiling, apart from the profiles' switches) with one line on the mode
/// picked; whether each sub-agent is asked for; waking leads; the sub-agent notification; and the setup guide. Then three cards
/// folded by default: the profiles agents may start, grouped under each agent's icon and name; the limits and plan budgets; and
/// the team's voice and the user's own instructions. Agent icons are drawn as they are, never dimmed, tinted or covered.
/// A note on the page is one line; the whole account is a click away in its (i) (<see cref="SettingsInfo"/>).
/// Each change is saved at once and reaches leads and sub-agents started after it: a lead asks SicTerm for its rules as it
/// starts (TeamProtocol.Rules), and each brief is written as its sub-agent starts.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The SicTeams page's summaries, read again when the category is shown.</summary>
    private Action? _sicTeamsRefresh;
    /// <summary>The page's lead agents, read again after each detection.</summary>
    private Action? _sicTeamsLeadsRefresh;
    /// <summary>Every "Notify when a sub-agent waits" toggle (SicTeams and Alerts), kept in step.</summary>
    private readonly List<ToggleSwitch> _teamNotifySwitches = [];
    private bool _syncingTeamNotify;

    /// <summary>Updates TeamNotifications and keeps the Alerts and SicTeams toggles in step.</summary>
    private void SetTeamNotifications(bool on)
    {
        if (_syncingTeamNotify) return;
        _preferences.TeamNotifications = on;
        SavePreferences();
        _syncingTeamNotify = true;
        try { foreach (var toggle in _teamNotifySwitches) if (toggle.IsOn != on) toggle.IsOn = on; }
        finally { _syncingTeamNotify = false; }
        _sicTeamsRefresh?.Invoke();
        RefreshSettingsSummaries();
    }

    private void BuildSicTeamsPage(StackPanel page)
    {
        page.Children.Add(Section("SicTeams"));
        // Set while the page takes up a change made elsewhere (the setup guide), so its handlers save nothing again.
        var pageSyncing = false;

        // 1. Always in view: the switch, the lead agents, history, mode, consent, wake, notifications and the guide.
        var allow = new ToggleSwitch { Header = "Let agents direct other panes", IsOn = _preferences.AllowAgentTeams };
        allow.Toggled += (_, _) => { if (pageSyncing) return; SetAllowAgentTeams(allow.IsOn); RefreshSettingsSummaries(); };
        var allowRow = WithInfo(allow, "Let agents direct other panes", "Gives new panes team tools (Antigravity also needs its plugin below).\n\nA pane still needs Direct switched on in its header.");
        RegisterSetting(SettingsTabs.Teams, "Let agents direct other panes", allowRow, "Enable SicTeams orchestration across panes", "direct orchestrate subagents spawn");
        page.Children.Add(allowRow);

        var (leads, refreshLeads) = LeadAgentsView(everyLead: false);
        // Brought up to date with each detection too (RefreshSetupRows), not only when the page is shown.
        _sicTeamsLeadsRefresh = refreshLeads;
        // Search outlines the card without washing over it, so no agent icon in it is covered (MarkSetting).
        _outlinedMarks.Add(leads);
        RegisterSetting(SettingsTabs.Teams, "Lead agents", leads, "Which agents on this PC can lead, and whether each is ready", "lead ready claude codex opencode antigravity");
        RegisterSetting(SettingsTabs.Teams, "Antigravity plugin", leads, "Install, update or remove SicTerm's Antigravity plugin", "agy plugin mcp install update remove");
        page.Children.Add(leads);

        var history = InfoLine(_theme.Caption("All panes can read history with teams off."), "Conversation history", () => SetupGuide.HistoryNote);
        RegisterSetting(SettingsTabs.Teams, "Conversation history", history, "Which saved history a pane can read, with SicTeams on or off", "search show history conversations privacy wsl distribution");
        page.Children.Add(history);

        // The mode is the default permission ceiling: the profiles' switches below neither follow it nor change it.
        var mode = new ComboBox { Header = "Mode", HorizontalAlignment = HorizontalAlignment.Stretch };
        var modeCaption = _theme.Caption("");
        var profileToggles = new Dictionary<string, ToggleSwitch>(StringComparer.Ordinal);
        var syncing = false;
        void ShowMode()
        {
            var now = TeamModeNow;
            syncing = true;
            // YOLO is among them only while YOLO mode is on.
            var words = TeamTiers.ChoicesFor(_preferences.AllowYoloMode);
            if (mode.Items.Count != words.Count)
            {
                mode.Items.Clear();
                foreach (var word in words) mode.Items.Add(new ComboBoxItem { Content = TeamTiers.ShortLabel(word), Tag = word });
            }
            mode.SelectedItem = mode.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == now);
            syncing = false;
            modeCaption.Text = TeamTiers.Caption(now);
            modeCaption.Foreground = now == TeamTiers.Yolo ? _theme.WarningInk : _theme.TextSecondary;
        }
        RegisterSetting(SettingsTabs.Teams, "Mode", mode, "The default permission ceiling: Read-only, Ask, Auto-edit or Auto", "read-only ask auto-edit auto safe walk away default access level ceiling permission");
        page.Children.Add(Captioned(mode, InfoLine(modeCaption, "Mode", () => TeamTiers.DetailsFor(_preferences.AllowYoloMode))));

        var consentCaption = _theme.Caption(SpawnPrompts.Caption(_preferences.TeamSpawnPrompt));
        var consent = TeamChoiceBox("Ask before each sub-agent starts", SpawnPrompts.Choices, SpawnPrompts.Label, _preferences.TeamSpawnPrompt,
            word =>
            {
                consentCaption.Text = SpawnPrompts.Caption(word);
                if (pageSyncing) return;
                _preferences.TeamSpawnPrompt = word;
                SavePreferences();
            });
        RegisterSetting(SettingsTabs.Teams, "Ask before each sub-agent starts", consent, "Every time, once per conversation, or never while Direct is on", "spawn consent confirmation prompt never automatic unasked");
        page.Children.Add(Captioned(consent, InfoLine(consentCaption, "Ask before each sub-agent starts", () => SpawnPrompts.Details)));
        page.Children.Add(YoloSwitch(SettingsTabs.Teams));

        // Host auto-wake (MainWindow.TeamWake.cs): one switch for every lead agent, on by default.
        var autoWake = new ToggleSwitch { Header = "Wake leads when teammates finish", IsOn = _preferences.TeamAutoWake };
        autoWake.Toggled += (_, _) => { if (!pageSyncing) SetTeamAutoWake(autoWake.IsOn); };
        var autoWakeNote = InfoLine(_theme.Caption("Wakes a lead at rest. Nothing is typed."), "Wake leads when teammates finish", () => WakeCaption);
        RegisterSetting(SettingsTabs.Teams, "Wake leads when teammates finish", autoWake, "Wake a lead at rest to collect sub-agent results when they are ready",
            "auto wake now resume lead show notify idle rest esc");
        page.Children.Add(Captioned(autoWake, autoWakeNote));

        var notify = new ToggleSwitch { Header = "Notify when a sub-agent waits", IsOn = _preferences.TeamNotifications };
        notify.Toggled += (_, _) => SetTeamNotifications(notify.IsOn);
        _teamNotifySwitches.Add(notify);
        var notifyRow = WithInfo(notify, "Notify when a sub-agent waits", TeamNotifyDetails);
        RegisterSetting(SettingsTabs.Teams, "Notify when a sub-agent waits", notifyRow, "Windows notification when a sub-agent waits on a prompt", "alerts blocked notification toast");
        page.Children.Add(notifyRow);

        var guide = Theme.TextButton(SetupGuide.OpenButton, "Get set up again: the shell and coding agents, then the lead agents and SicTeams");
        guide.HorizontalAlignment = HorizontalAlignment.Left;
        guide.Click += async (_, _) => await ShowSetupGuideAsync();
        RegisterSetting(SettingsTabs.Teams, "Open setup guide", guide, "The two-step Get set up guide: agents, then lead agents and SicTeams", "setup guide wizard onboarding get set up");
        page.Children.Add(guide);

        var (copies, refreshCopies) = CopiesFolderView();
        page.Children.Add(copies);

        // 2. Sub-agent profiles, folded: under each agent's icon and name, one line a profile with its switch.
        var profiles = new StackPanel();
        var (profilesCard, profilesSummary, openProfiles) = SettingsFoldingCard("Sub-agent profiles", profiles);
        void ProfilesSummary() => profilesSummary.Text = Profiles.Count(profile => profile.AllowSpawn) + " of " + Profiles.Count + " enabled";
        profiles.Children.Add(InfoLine(_theme.Caption("Only the user answers prompts."), "Sub-agent profiles", ProfileDetails));
        // Filled again when YOLO mode is turned on or off, which adds its profiles or takes them away.
        var listed = new List<string>();
        var profileLines = new List<FrameworkElement>();
        void FillProfiles()
        {
            List<string> ids = [.. Profiles.Select(profile => profile.Id)];
            if (listed.SequenceEqual(ids)) return;
            listed = ids;
            _settingsEntries.RemoveAll(entry => profileLines.Contains(entry.Target));
            profileLines.Clear();
            profileToggles.Clear();
            while (profiles.Children.Count > 1) profiles.Children.RemoveAt(profiles.Children.Count - 1);
            foreach (var (agent, group) in TeamProfiles.Grouped(Profiles))
            {
                var agentName = AgentDisplayName(agent);
                var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
                head.Children.Add(_theme.AgentTile(agent, 18));
                head.Children.Add(_theme.BodyText(agentName, 13, 600));
                profiles.Children.Add(head);
                var lines = new StackPanel { Spacing = 0, Margin = new Thickness(26, -6, 0, 0) };
                foreach (var profile in group)
                {
                    var line = new Grid { ColumnSpacing = 8, MinHeight = 32 };
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var label = _theme.BodyText(TeamProfiles.ShortLabel(profile, agentName), 13);
                    if (TeamTiers.Level(profile) == TeamLevel.Yolo) label.Foreground = _theme.WarningInk;
                    line.Children.Add(label);
                    profileLines.Add(line);
                    var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, IsOn = profile.AllowSpawn, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, -6, 0) };
                    _theme.Accentuate(toggle.Resources);
                    AutomationProperties.SetName(toggle, profile.Label);
                    var id = profile.Id;
                    toggle.Toggled += (_, _) =>
                    {
                        if (syncing) return;
                        SetProfileSpawn(id, toggle.IsOn);
                        ProfilesSummary();
                    };
                    var tip = "Profile " + profile.Id + ": " + string.Join(' ', profile.Arguments);
                    ToolTipService.SetToolTip(toggle, tip);
                    ToolTipService.SetToolTip(label, tip);
                    Grid.SetColumn(toggle, 1); line.Children.Add(toggle);
                    RegisterSetting(SettingsTabs.Teams, profile.Label, line, "Profile " + profile.Id, "profile spawn " + profile.Agent, openProfiles);
                    profileToggles[id] = toggle;
                    lines.Children.Add(line);
                }
                profiles.Children.Add(lines);
            }
        }
        FillProfiles();
        // The switches and the mode as they are saved: after a default saved from a consent question, or the setup guide.
        void ShowProfiles()
        {
            FillProfiles();
            syncing = true;
            foreach (var profile in Profiles) if (profileToggles.TryGetValue(profile.Id, out var toggle)) toggle.IsOn = profile.AllowSpawn;
            syncing = false;
            ProfilesSummary();
            ShowMode();
        }
        _teamModeChanged = ShowProfiles;
        mode.SelectionChanged += (_, _) =>
        {
            if (syncing || mode.SelectedItem is not ComboBoxItem { Tag: string word }) return;
            SaveDefaultCeiling(word);
            ShowMode();
            RefreshSettingsSummaries();
        };
        ShowMode();
        ProfilesSummary();
        page.Children.Add(profilesCard);

        // 3. Limits and plan budgets, folded: two columns of short boxes, their whole account behind the card's (i) and Plan budgets'.
        var limits = new StackPanel();
        var (limitsCard, limitsSummary, openLimits) = SettingsFoldingCard("Limits & plan budgets", limits,
            () => "Active at once\nRunning sub-agents per lead (a finished one counts until its pane is closed or its agent exits).\n\n" +
                "Requests / hour\nStart requests per lead, including denied ones.\n\n" +
                "Messages / hour\nFollow-up messages per lead (refused ones don't count).\n\n" +
                "Wakes / hour\nAutomatic wakes per lead while Wake leads when teammates finish is on (Resume lead clicks don't count).");
        Wrapped(limitsSummary);
        void LimitsSummary()
        {
            var budgets = _preferences.TeamBudgets.Count;
            limitsSummary.Text = _preferences.TeamRunningLimit + " active · " + _preferences.TeamSendLimit + " sends/hr · " + _preferences.TeamWakeLimit + " wakes/hr · " + (budgets == 0 ? "budgets off" : budgets == 1 ? "1 budget set" : budgets + " budgets set");
        }
        var runLimit = TeamLimitBox("Active at once", TeamLimits.MaxRunning, () => _preferences.TeamRunningLimit,
            value => { _preferences.TeamRunningLimit = TeamLimits.ClampRunning(value); LimitsSummary(); });
        var hourLimit = TeamLimitBox("Requests / hour", TeamLimits.MaxHourly, () => _preferences.TeamHourlyLimit,
            value => _preferences.TeamHourlyLimit = TeamLimits.ClampHourly(value));
        var sendLimit = TeamLimitBox("Messages / hour", TeamLimits.MaxSends, () => _preferences.TeamSendLimit,
            value => { _preferences.TeamSendLimit = TeamLimits.ClampSends(value); LimitsSummary(); });
        // A lead held by the limit is looked at again against the new one, as after a change to a budget.
        var wakeLimit = TeamLimitBox("Wakes / hour", TeamLimits.MaxWakes, () => _preferences.TeamWakeLimit,
            value => { _preferences.TeamWakeLimit = TeamLimits.ClampWakes(value); LimitsSummary(); WakeSwitchesChanged(); });
        limits.Children.Add(TwoColumns([runLimit, hourLimit, sendLimit, wakeLimit]));
        RegisterSetting(SettingsTabs.Teams, "Sub-agents running at once, per lead", runLimit, "Maximum active sub-agents per lead", "limit running active", openLimits);
        RegisterSetting(SettingsTabs.Teams, "Sub-agent requests per hour, per lead", hourLimit, "Hourly spawn and confirmation limit per lead", "limit hourly requests", openLimits);
        RegisterSetting(SettingsTabs.Teams, "Messages to sub-agents per hour, per lead", sendLimit, "Hourly send limit per lead", "limit send messages", openLimits);
        RegisterSetting(SettingsTabs.Teams, "Wakes per hour, per lead", wakeLimit, "Hourly auto-wake limit per lead", "limit auto wake hourly", openLimits);
        // The budget guard: per plan, the share of its usage at which spawn and send to a sub-agent on it are refused.
        var budgetNote = InfoLine(_theme.Caption("Starts and sends stop at this %."), "Plan budgets", () => BudgetDetails);
        budgetNote.Margin = new Thickness(0, 4, 0, 0);
        limits.Children.Add(budgetNote);
        var budgetBoxes = new List<FrameworkElement>();
        foreach (var (plan, planName) in TeamBudget.Plans)
        {
            var budget = TeamBudgetBox(plan, planName, BudgetHeader(plan, planName), LimitsSummary);
            budgetBoxes.Add(budget);
            // Its header holds the plan.s agent icon: search outlines the box and never washes over it.
            _outlinedMarks.Add(budget);
            RegisterSetting(SettingsTabs.Teams, planName + " budget", budget, "Usage share at which sub-agent work on the " + planName + " plan stops", "budget limit usage quota " + plan, openLimits);
        }
        limits.Children.Add(TwoColumns(budgetBoxes));
        LimitsSummary();
        page.Children.Add(limitsCard);

        // 4. The team's voice and the user's own instructions, folded.
        var voice = new StackPanel();
        // When a change to the instructions takes effect is behind the card's own (i), in view folded or not.
        var (voiceCard, voiceSummary, openVoice) = SettingsFoldingCard("Team voice & instructions", voice, () => RulesApply);
        void VoiceSummary()
        {
            var count = (_preferences.TeamLeadCustomRules is { Length: > 0 } ? 1 : 0) + (_preferences.TeamChildCustomRules is { Length: > 0 } ? 1 : 0);
            voiceSummary.Text = TeamStyle.Label(_preferences.TeamStyle) + " · " + (count == 0 ? "no custom rules" : count == 1 ? "1 custom rule set" : "2 custom rules set");
        }
        var name = new TextBox { Header = "Your name", Text = _preferences.TeamUserName ?? "", PlaceholderText = "e.g. Chris", MaxLength = TeamVoice.MaxName };
        name.TextChanged += (_, _) => { if (pageSyncing) return; _preferences.TeamUserName = string.IsNullOrWhiteSpace(name.Text) ? null : name.Text; SavePreferences(); };
        Explain(name, "What leads and sub-agents call the user; without one, a lead asks once");
        RegisterSetting(SettingsTabs.Teams, "Your name", name, "What leads and sub-agents call you", "voice greeting", openVoice);
        voice.Children.Add(name);
        var style = TeamChoiceBox("Communication style", TeamStyle.Choices, TeamStyle.Label, _preferences.TeamStyle, word => { _preferences.TeamStyle = word; SavePreferences(); VoiceSummary(); });
        var styleRow = WithInfo(style, "Communication style", "Tone for leads and sub-agents.\n\nMinimal keeps only SicTerm's protocol rules.");
        RegisterSetting(SettingsTabs.Teams, "Communication style", styleRow, "Human teammates, Concise or Minimal", "voice tone", openVoice);
        voice.Children.Add(styleRow);
        var narration = TeamChoiceBox("Before spawning", TeamNarration.Choices, TeamNarration.Label, _preferences.TeamLeadNarration, word => { _preferences.TeamLeadNarration = word; SavePreferences(); });
        var narrationRow = WithInfo(narration, "Before spawning", "Whether a lead announces or asks first before starting, messaging, or closing a sub-agent.");
        RegisterSetting(SettingsTabs.Teams, "Before spawning", narrationRow, "What a lead says or asks before starting a sub-agent", "narration ask", openVoice);
        voice.Children.Add(narrationRow);
        var greeting = new ToggleSwitch { Header = "Opening acknowledgment", IsOn = _preferences.TeamSubAgentGreeting };
        greeting.Toggled += (_, _) => { _preferences.TeamSubAgentGreeting = greeting.IsOn; SavePreferences(); };
        var greetingRow = WithInfo(greeting, "Opening acknowledgment", "Sub-agents open with a one-line confirmation of their task.");
        RegisterSetting(SettingsTabs.Teams, "Opening acknowledgment", greetingRow, "Sub-agent opens with a one-line acknowledgment", "greeting brief", openVoice);
        voice.Children.Add(greetingRow);
        var leadBox = TeamInstructionsBox("Custom orchestrator instructions", "Added to every lead's rules", _preferences.TeamLeadCustomRules, text => { _preferences.TeamLeadCustomRules = text; VoiceSummary(); });
        var childBox = TeamInstructionsBox("Custom teammate instructions", "Added to every sub-agent's brief", _preferences.TeamChildCustomRules, text => { _preferences.TeamChildCustomRules = text; VoiceSummary(); });
        voice.Children.Add(leadBox);
        voice.Children.Add(childBox);
        var preview = CompactButton("Preview rules", "What a lead gets at its start and in ls, and a sub-agent in its brief and later, as these settings make it now");
        AutomationProperties.SetName(preview, "Preview composed rules");
        var previewFlyout = new Flyout { Placement = FlyoutPlacementMode.Bottom };
        previewFlyout.Opening += (_, _) => previewFlyout.Content = RulesPreview();
        preview.Flyout = previewFlyout;
        var copy = CompactButton("Copy rules", "sic --skill: the rules SicTerm gives agents that direct sub-agents, as these settings make them now, for an agent that prefers them in a file of its own");
        AutomationProperties.SetName(copy, "Copy agent rules");
        copy.Click += (_, _) =>
        {
            try { ClipboardWrite.SetText(TeamSkill.Build(TeamVoiceNow)); NotifyBriefly("Copied to the clipboard", "The agent rules, as sic --skill prints them in a SicTerm pane."); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError("Not copied: " + exception.Message); }
        };
        // Side by side down to the panel's narrowest; with larger interface text there, the second goes under the first.
        var ruleButtons = new TileWrapPanel { Spacing = 6 };
        ruleButtons.Children.Add(preview); ruleButtons.Children.Add(copy);
        voice.Children.Add(ruleButtons);
        RegisterSetting(SettingsTabs.Teams, "Custom orchestrator instructions", leadBox, "Added to every lead's rules", "prompt lead instructions compaction", openVoice);
        RegisterSetting(SettingsTabs.Teams, "Custom teammate instructions", childBox, "Added to every sub-agent's brief", "prompt child instructions compaction", openVoice);
        RegisterSetting(SettingsTabs.Teams, "Preview composed rules", preview, "Inspect composed lead rules and brief guidelines", "skill rules", openVoice);
        RegisterSetting(SettingsTabs.Teams, "Copy agent rules", copy, "Copy SicTeams agent instructions to clipboard (sic --skill)", "sic --skill skill rules copy agent rules", openVoice);
        VoiceSummary();
        page.Children.Add(voiceCard);

        // Shown again, and anything changed elsewhere (the setup guide) taken up without saving it a second time.
        _sicTeamsRefresh = () =>
        {
            pageSyncing = true;
            try
            {
                if (allow.IsOn != _preferences.AllowAgentTeams) allow.IsOn = _preferences.AllowAgentTeams;
                if (autoWake.IsOn != _preferences.TeamAutoWake) autoWake.IsOn = _preferences.TeamAutoWake;
                var consentWord = _preferences.TeamSpawnPrompt;
                if (consent.SelectedItem is not ComboBoxItem { Tag: string shown } || shown != consentWord)
                    consent.SelectedItem = consent.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == consentWord);
                if (name.Text != (_preferences.TeamUserName ?? "")) name.Text = _preferences.TeamUserName ?? "";
            }
            finally { pageSyncing = false; }
            SyncYoloSwitches();
            FillProfiles();
            refreshLeads();
            refreshCopies();
            VoiceSummary(); ProfilesSummary(); LimitsSummary(); ShowMode(); RefreshSettingsSummaries();
        };
    }

    /// <summary>
    /// Folder for agents' copies (<see cref="CopiesFolder"/>): the folder in use, Change… and Reset, and beside them Manage copies, the worktrees SicTerm has made, there to
    /// be looked at and removed with SicTeams off too (MainWindow.Worktrees.cs). A folder is looked at off the window's thread before it is taken; one that is not says why
    /// on the page, as does one in use that can no longer be used.
    /// </summary>
    /// <returns>The setting, and what shows it anew.</returns>
    private (FrameworkElement View, Action Refresh) CopiesFolderView()
    {
        var view = new StackPanel { Spacing = 4 };
        view.Children.Add(InfoLine(_theme.BodyText(CopiesFolder.Heading, 14), CopiesFolder.Heading, () => CopiesFolder.Details));
        view.Children.Add(Wrapped(_theme.Caption(CopiesFolder.Caption)));
        var path = Wrapped(_theme.MonoText(""));
        path.IsTextSelectionEnabled = true;
        view.Children.Add(path);
        var said = Wrapped(_theme.Caption(""));
        said.Foreground = _theme.WarningInk;
        said.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(said, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        view.Children.Add(said);
        var change = CompactButton("Change…", "Choose the folder for new copies");
        var reset = CompactButton("Reset", "Back to the default folder");
        var manage = CompactButton(CopiesFolder.Manage, "The copies made for agents: where they are, their changes and commits, and removing them");
        AutomationProperties.SetName(change, "Change the folder for agents' copies");
        AutomationProperties.SetName(reset, "Reset the folder for agents' copies");
        var buttons = new TileWrapPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var button in new[] { change, reset, manage }) buttons.Children.Add(button);
        view.Children.Add(buttons);
        RegisterSetting(SettingsTabs.Teams, CopiesFolder.Heading, view, CopiesFolder.Caption, CopiesFolder.Keywords);
        RegisterSetting(SettingsTabs.Teams, CopiesFolder.Manage, manage, "The copies made for agents, with their changes, commits and folders", "worktree inventory branch separate copy git folder uncommitted durable temp remove delete clean up forget record");

        // An answer about a folder that is no longer the one shown is not.
        var asked = 0;
        var picking = false;
        var choice = new CopiesFolderChoice(folder => CopiesFolder.Look(folder, _options.DataDirectory));
        bool Ended() => _closing || _exitDecided;
        void Say(string? words) { said.Text = words ?? ""; said.Visibility = words is null ? Visibility.Collapsed : Visibility.Visible; }
        async void Show(string? refused = null)
        {
            // An exception that left this async void would end SicTerm and every agent with it.
            try
            {
                if (Ended()) return;
                var mine = ++asked;
                var place = CopiesFolder.PlaceOf(_preferences, _options.DataDirectory);
                path.Text = place.Root;
                reset.IsEnabled = place.IsChosen;
                Say(refused);
                if (refused is not null || !place.IsChosen) return;
                var problem = await Task.Run(() => CopiesFolder.Problem(place.Root, place.DataDirectory));
                if (!Ended() && mine == asked && problem is not null) Say("No new copies can be made. " + problem);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("the folder for agents' copies was not shown: " + exception.GetType().Name + ": " + exception.Message); }
        }
        void Take(string? folder)
        {
            CopiesFolder.Use(_preferences, folder, _options.DataDirectory);
            SavePreferences();
            Show();
        }
        change.Click += async (_, _) =>
        {
            if (picking) return;
            try
            {
                string? picked;
                picking = true;
                try { picked = await PickFolderAsync(CopiesFolder.PlaceOf(_preferences, _options.DataDirectory).Root); }
                finally { picking = false; }
                // From here on another folder may be picked, or the default chosen: that counts then.
                if (picked is null || Ended() || await choice.PickAsync(picked) is not var (folder, problem) || Ended()) return;
                if (problem is null) Take(folder); else Show("Not changed to " + folder + ". " + problem);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Diagnostics.Log("the folder for agents' copies was not changed: " + exception.GetType().Name + ": " + exception.Message);
                if (!Ended()) ShowError("The folder was not changed: " + exception.Message);
            }
        };
        reset.Click += (_, _) => { choice.Reset(); Take(null); };
        manage.Click += async (_, _) => await ShowWorktreesAsync();
        Show();
        return (view, () => Show());
    }

    /// <summary>A control with one line under it, close enough to read as the control's own.</summary>
    private static StackPanel Captioned(FrameworkElement control, FrameworkElement caption)
    {
        var both = new StackPanel { Spacing = 4 };
        both.Children.Add(control);
        both.Children.Add(caption);
        return both;
    }

    private static TextBlock Wrapped(TextBlock text)
    {
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.None;
        return text;
    }

    // ---- The (i) beside a setting ----

    /// <summary>How an info button's accessible name starts; what it is about follows.</summary>
    private const string InfoNamePrefix = "More information about ";
    /// <summary>An info button's flyout at its widest, the padding round its words, and the words at their tallest before they scroll.</summary>
    private const double InfoWidth = 340, InfoPadding = 14, InfoHeight = 360;

    /// <summary>What an info button tells, kept as its Tag: what it is about and its words, read anew each time it opens.</summary>
    private sealed record InfoHelp(string Subject, Func<string> Details);

    /// <summary>
    /// The (i) beside a setting: a click, Enter or Space opens the whole account of <paramref name="subject"/> in a flyout, so the
    /// page keeps one line. The words are asked for as it opens, for the settings and the text size as they are then. A blank line
    /// parts <paramref name="details"/>' paragraphs, and a paragraph's first line, when more follow it, is its heading.
    /// </summary>
    private Button SettingsInfo(string subject, Func<string> details)
    {
        var button = _theme.IconButton(IconGlyph(0xE946), "More information", 26, 14);
        button.MinWidth = 0; button.MinHeight = 0;
        button.VerticalAlignment = VerticalAlignment.Center;
        button.Tag = new InfoHelp(subject, details);
        AutomationProperties.SetName(button, InfoNamePrefix + subject);
        Theme.Override(button.Resources, "ButtonBackgroundPointerOver", _theme.Hover);
        Theme.Override(button.Resources, "ButtonBackgroundPressed", _theme.Pressed);
        foreach (var border in new[] { "ButtonBorderBrush", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed" }) Theme.Override(button.Resources, border, _theme.Transparent);
        var presenter = new Style(typeof(FlyoutPresenter));
        presenter.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(InfoPadding)));
        presenter.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        presenter.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, InfoWidth));
        var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom, FlyoutPresenterStyle = presenter };
        flyout.Opening += (_, _) => flyout.Content = InfoText(subject, details());
        button.Flyout = flyout;
        return button;
    }

    /// <summary>An info button's words laid out: wrapped, selectable, and scrolling past <see cref="InfoHeight"/>.</summary>
    private ScrollViewer InfoText(string subject, string details)
    {
        const double bar = 12;
        // A flyout's content has all the width it asks for, so its words wrap only at a width of their own: the flyout's, less its
        // padding, its border and the scroll bar's room.
        var stack = new StackPanel { Spacing = 8, MaxWidth = InfoWidth - 2 * InfoPadding - 2 - bar };
        void Add(string words, ushort weight)
        {
            var text = Wrapped(_theme.BodyText(words, 12, weight));
            text.IsTextSelectionEnabled = true;
            stack.Children.Add(text);
        }
        foreach (var paragraph in details.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = paragraph.IndexOf('\n');
            if (line < 0) { Add(paragraph, 400); continue; }
            Add(paragraph[..line].TrimEnd(), 600);
            Add(paragraph[(line + 1)..].TrimStart(), 400);
        }
        // A tab stop, so it has the keyboard as the flyout opens and the arrow keys scroll it.
        var scroll = new ScrollViewer
        {
            Content = stack, MaxHeight = InfoHeight, Padding = new Thickness(0, 0, bar, 0), IsTabStop = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled
        };
        AutomationProperties.SetName(scroll, subject);
        return scroll;
    }

    /// <summary>Notify when a sub-agent waits' (i), on SicTeams and on Alerts.</summary>
    private const string TeamNotifyDetails = "Windows notification when a sub-agent needs input while SicTerm is in the background.\n\nClick to jump to that pane.";

    /// <summary>
    /// A setting with its (i) at the right edge of its header's line. A header in words is lifted out of the control onto that line, where
    /// it wraps, so the control under it is as wide as those without an (i); the control keeps the words as its accessible name. A
    /// control without one shares its own line with the (i).
    /// </summary>
    private Grid WithInfo(FrameworkElement control, string subject, string details, VerticalAlignment place = VerticalAlignment.Top)
    {
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(control);
        if (LiftHeader(control) is { } header)
        {
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.Children.Insert(0, header);
            Grid.SetRow(control, 1); Grid.SetColumnSpan(control, 2);
        }
        var info = AddRowInfo(row, subject, details, place);
        // Taller than the header's line, and takes no height for it.
        if (row.RowDefinitions.Count > 0) info.Margin = new Thickness(0, -3, 0, -3);
        return row;
    }

    /// <summary>Takes a control's header in words off it, as a text that looks as WinUI draws it there, gray while the control is disabled; null for a control without one.</summary>
    private TextBlock? LiftHeader(FrameworkElement element)
    {
        string? words;
        // The room under a header in WinUI's templates: ToggleSwitchTopHeaderMargin, ComboBoxTopHeaderMargin and TextBoxTopHeaderMargin.
        double under;
        switch (element)
        {
            case ToggleSwitch toggle: (words, under) = (toggle.Header as string, 4); if (words is not null) toggle.Header = null; break;
            case ComboBox box: (words, under) = (box.Header as string, 8); if (words is not null) box.Header = null; break;
            case NumberBox number: (words, under) = (number.Header as string, 8); if (words is not null) number.Header = null; break;
            default: return null;
        }
        if (words is null) return null;
        AutomationProperties.SetName(element, words);
        var header = new TextBlock { Text = words, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 0, under) }.Sized(14);
        var control = (Control)element;
        void Ink() { if (control.IsEnabled) header.ClearValue(TextBlock.ForegroundProperty); else header.Foreground = _theme.TextTertiary; }
        control.IsEnabledChanged += (_, _) => Ink();
        Ink();
        return header;
    }

    /// <summary>Puts an (i) in a row's last column, at its right edge: over the value at the foot of a slider's row, or alone.</summary>
    private Button AddRowInfo(Grid row, string subject, string details, VerticalAlignment place = VerticalAlignment.Top)
    {
        var info = SettingsInfo(subject, () => details);
        info.VerticalAlignment = place;
        info.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(info, row.ColumnDefinitions.Count - 1); row.Children.Add(info);
        return info;
    }

    /// <summary>One line of words with its (i) at the right edge. The button is taller than the line and takes no height for it.</summary>
    private Grid InfoLine(TextBlock text, string subject, Func<string> details)
    {
        var line = new Grid { ColumnSpacing = 4 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(Wrapped(text));
        var info = SettingsInfo(subject, details);
        info.VerticalAlignment = VerticalAlignment.Top;
        info.Margin = new Thickness(0, -5, 0, -5);
        Grid.SetColumn(info, 1); line.Children.Add(info);
        return line;
    }

    /// <summary>A section's heading (<see cref="Section"/>) with its (i) right beside it.</summary>
    private StackPanel InfoSection(string heading, string subject, Func<string> details)
    {
        var words = Section(heading);
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = words.Margin };
        words.Margin = new Thickness(0);
        line.Children.Add(words);
        var info = SettingsInfo(subject, details);
        info.Margin = new Thickness(0, -6, 0, -6);
        line.Children.Add(info);
        return line;
    }

    /// <summary>The profiles' (i): how agents use them, then each one's id and the options it starts with, as they are now.</summary>
    private string ProfileDetails() =>
        "Agents start sub-agents only from these profiles, by id, and never pass options of their own. Each starts only within the permission ceiling allowed in its conversation (the mode itself, where Ask before each sub-agent starts is Never), and only while its agent is on in Settings → Agents. A profile switched off is Manual only: agents are refused it without a question. A sub-agent's permission prompts are answered by the user only.\n\n"
        + string.Join("\n\n", Profiles.Select(profile => profile.Label + "\n" + profile.Id + (profile.Arguments.Length > 0 ? ": " + string.Join(' ', profile.Arguments) : "")));

    /// <summary>The plan budgets' (i).</summary>
    private const string BudgetDetails =
        "A budget is a share of a plan's usage. SicTerm refuses spawn and send when current usage reaches the plan's budget. An empty budget is off.\n\n" +
        "Antigravity\nThe fullest pool counts when the model is unknown.\n\n" +
        "OpenCode\nThe provider's plan counts. If the plan is unknown, both ChatGPT and Claude budgets apply.\n\n" +
        "No current reading\nOnly the hourly limits apply.";

    /// <summary>An agent's name as SicTerm lists it, for an agent id: the settings' own name, else the setup catalog's, else the id.</summary>
    private string AgentDisplayName(string id) =>
        _preferences.Agents.FirstOrDefault(agent => agent.Id == id)?.Name ?? SetupCatalog.Item(id)?.Name ?? id;

    /// <summary><paramref name="cells"/> two to a row, the columns sharing the width.</summary>
    private static Grid TwoColumns(IReadOnlyList<FrameworkElement> cells)
    {
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var index = 0; index < cells.Count; index++)
        {
            if (index % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var cell = cells[index];
            cell.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetRow(cell, index / 2); Grid.SetColumn(cell, index % 2);
            grid.Children.Add(cell);
        }
        return grid;
    }

    /// <summary>A plan budget's header: the icon of the agent on that plan, as it is, and the plan's name.</summary>
    private StackPanel BudgetHeader(string plan, string planName)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (PlanAgent(plan) is { } agent) header.Children.Add(_theme.AgentTile(agent, 14));
        header.Children.Add(new TextBlock { Text = planName, VerticalAlignment = VerticalAlignment.Center }.Sized(14));
        return header;
    }

    /// <summary>The built-in agent whose icon stands for a plan: Claude Code for Claude, Codex for ChatGPT, Antigravity for its pool, Grok for Grok.</summary>
    private static string? PlanAgent(string plan) => plan switch { "claude" => "claude", "chatgpt" => "codex", "gemini" => "agy", "grok" => "grok", _ => null };

    /// <summary>The lead agents' readiness, the facts for verification: each id shown, its word, and the plugin's action when it has one.</summary>
    internal IReadOnlyList<(string Id, string Status, string? Action)> LeadAgentFacts(FrameworkElement view) =>
        view.Tag is List<LeadAgentRow> rows
            ? rows.Where(row => row.Root.Visibility == Visibility.Visible)
                .Select(row => (row.Id, row.Status.Text, row.Install is { Visibility: Visibility.Visible } install ? install.Content as string : null)).ToList()
            : [];

    private sealed record LeadAgentRow(string Id, FrameworkElement Root, TextBlock Status, Button? Install, Button? Remove);

    /// <summary>
    /// The lead agents, each on a line of its own with its icon as it is, its name and whether it is ready (<see cref="SetupGuide.LeadStatus"/>):
    /// in Settings → SicTeams those found on this PC, switched on or off, and in the setup guide all four. Antigravity's line has its
    /// plugin's Install or Update, and in Settings Remove too: one alone at the line's right where there is room for it, and
    /// otherwise side by side under the line; so the plugin is never more than a click from the top of the page. While a plugin
    /// operation runs, from here or the other view, every plugin button is off and Antigravity says Working…
    /// (<see cref="RunAgyPluginAsync"/>). Returns the view and what brings it up to date; the view's Tag holds its rows for verification.
    /// </summary>
    private (Border View, Action Refresh) LeadAgentsView(bool everyLead)
    {
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(_theme.Eyebrow("Lead agents"));
        var rows = new List<LeadAgentRow>();
        var none = InfoLine(_theme.Caption("No lead agents found."), "Lead agents",
            () => "No lead agent was found on this PC. Antigravity, Claude Code, Codex and OpenCode can lead. Settings → Agents installs them and looks for them again.");
        Action placePlugin = () => { };
        foreach (var id in SetupGuide.LeadAgents)
        {
            var root = new StackPanel { Spacing = 2 };
            // The icon at the left, the name over its status at the right: a long status (Off in Settings → Agents) never
            // squeezes the name, down to the panel's narrowest, and wraps where it is wider than the card. The gaps are margins of
            // the words and of a button beside them, so a line without one keeps its whole width for the words.
            const double gap = 8, tile = 20;
            var line = new Grid { MinHeight = 30, Padding = new Thickness(0, 2, 0, 2) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.Children.Add(_theme.AgentTile(id, tile));
            var words = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(gap, 0, 0, 0) };
            var agentName = AgentDisplayName(id);
            words.Children.Add(_theme.BodyText(agentName, 13, 600));
            var status = Wrapped(_theme.BodyText("", 12));
            words.Children.Add(status);
            Grid.SetColumn(words, 1); line.Children.Add(words);
            root.Children.Add(line);
            Button? install = null, remove = null;
            if (id == "agy")
            {
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                // Side by side; one under the other only where the two are wider than the card.
                var actions = new TileWrapPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                install = CompactButton("Install plugin", "Write SicTerm's plugin and install it with agy plugin install");
                AutomationProperties.SetName(install, "Install Antigravity plugin");
                install.Click += async (_, _) => await RunAgyPluginAsync(installing: true);
                actions.Children.Add(install);
                if (!everyLead)
                {
                    remove = CompactButton("Remove plugin", "Uninstall it with agy plugin uninstall " + AgyPlugin.Name);
                    AutomationProperties.SetName(remove, "Remove Antigravity plugin");
                    remove.Click += async (_, _) => await RunAgyPluginAsync(installing: false);
                    actions.Children.Add(remove);
                }
                line.Children.Add(actions);
                // One button goes at the line's right where the name and the status keep their whole width beside it; two, or one
                // without that room, go under the line from its left edge. Neither place changes the line's width.
                placePlugin = () =>
                {
                    var shown = actions.Children.OfType<Button>().Where(button => button.Visibility == Visibility.Visible).ToList();
                    // A pixel or two to spare, so rounding to the screen's pixels never wraps a status beside the button.
                    var beside = shown.Count == 1
                        && tile + gap + Math.Max(TextWidth(agentName, 13, 600), TextWidth(status.Text, 12)) + gap + CompactButtonWidth((string)shown[0].Content) + 2 <= line.ActualWidth;
                    Grid.SetRow(actions, beside ? 0 : 1);
                    Grid.SetColumn(actions, beside ? 2 : 0);
                    Grid.SetColumnSpan(actions, beside ? 1 : 3);
                    actions.Margin = beside ? new Thickness(gap, 0, 0, 0) : new Thickness(0, 4, 0, 2);
                };
                line.SizeChanged += (_, _) => placePlugin();
            }
            rows.Add(new LeadAgentRow(id, root, status, install, remove));
            stack.Children.Add(root);
        }
        stack.Children.Add(none);
        void Refresh()
        {
            // Not checked while detection has not answered or failed; never Not installed on no answer.
            var answered = !_detectionFailed && _detection.Count > 0;
            var plugin = AgyPluginHere;
            var actionable = AgyPluginActionable && !_agyPluginBusy;
            foreach (var row in rows)
            {
                bool? found = answered ? _detection.GetValueOrDefault(row.Id)?.Available == true : null;
                var on = AgentOn(row.Id);
                row.Root.Visibility = everyLead || found == true ? Visibility.Visible : Visibility.Collapsed;
                var busy = row.Id == "agy" && _agyPluginBusy && found == true;
                row.Status.Text = busy ? "Working…" : SetupGuide.LeadStatus(row.Id, found, on, plugin);
                row.Status.Foreground = busy ? _theme.TextTertiary : SetupGuide.LeadReady(row.Id, found, on, plugin) ? _theme.SuccessInk : found == true ? _theme.WarningInk : _theme.TextTertiary;
                ToolTipService.SetToolTip(row.Status, row.Id == "agy" && found == true ? AgyPluginExplanation(plugin) : null);
                // The plugin's buttons show for Antigravity found and on; agy installs and removes it.
                var offers = found == true && on;
                if (row.Install is { } install)
                {
                    var action = SetupGuide.PluginAction(plugin);
                    install.Content = action ?? "Install plugin";
                    install.Visibility = offers && action is not null ? Visibility.Visible : Visibility.Collapsed;
                    install.IsEnabled = actionable;
                }
                if (row.Remove is { } remove)
                {
                    remove.Visibility = offers && plugin != AgyPluginState.Absent ? Visibility.Visible : Visibility.Collapsed;
                    remove.IsEnabled = actionable;
                    // Beside another button that names the plugin, or the copy, the one word is enough; its accessible name says it all.
                    remove.Content = row.Install is { Visibility: Visibility.Visible } ? "Remove" : "Remove plugin";
                }
                // The buttons' own line goes with the buttons.
                if (row.Install?.Parent is Panel actions)
                    actions.Visibility = actions.Children.OfType<Button>().Any(button => button.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
            }
            placePlugin();
            none.Visibility = !everyLead && answered && rows.All(row => row.Root.Visibility != Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        }
        Refresh();
        var card = new Border
        {
            Child = stack, Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 6), Tag = rows
        };
        return (card, Refresh);
    }

    /// <summary>A small text button, for a line of buttons under a row.</summary>
    private static Button CompactButton(string text, string? tooltip = null)
    {
        var button = Theme.TextButton(text, tooltip);
        Compact(button);
        return button;
    }

    private static void Compact(Button button)
    {
        button.MinHeight = 26; button.Sized(12); button.Padding = new Thickness(CompactPadding, 2, CompactPadding, 3);
    }

    private const double CompactPadding = 8;

    /// <summary>How wide a <see cref="CompactButton"/> saying <paramref name="text"/> is: its words, its padding and its border.</summary>
    private double CompactButtonWidth(string text) => TextWidth(text, 12) + 2 * CompactPadding + 2;

    /// <summary>How wide <paramref name="text"/> is on one line, at the interface text size now.</summary>
    private double TextWidth(string text, double size, ushort weight = 400)
    {
        var probe = _theme.BodyText(text, size, weight);
        probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return Math.Ceiling(probe.DesiredSize.Width);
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
    private NumberBox TeamLimitBox(string header, int maximum, Func<int> current, Action<int> set)
    {
        var box = new NumberBox { Header = header, Minimum = 1, Maximum = maximum, Value = current(), SmallChange = 1, LargeChange = 4, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        box.ValueChanged += (_, args) =>
        {
            if (!double.IsFinite(args.NewValue)) { box.Value = current(); return; }
            var value = (int)Math.Round(args.NewValue);
            if (value == current()) return;
            set(value);
            SavePreferences();
            if (current() != value) box.Value = current();
        };
        return box;
    }

    /// <summary>
    /// A plan's budget (<see cref="TeamBudget"/>): a share from <see cref="TeamBudget.Min"/> to <see cref="TeamBudget.Max"/> percent, or
    /// empty for off, the default. Its header is the plan's icon and name (<see cref="BudgetHeader"/>).
    /// </summary>
    private NumberBox TeamBudgetBox(string plan, string name, object header, Action? changed = null)
    {
        var box = new NumberBox
        {
            Header = header, Minimum = TeamBudget.Min, Maximum = TeamBudget.Max, PlaceholderText = "Off", SmallChange = 5, LargeChange = 10,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = _preferences.TeamBudgets.TryGetValue(plan, out var set) && TeamBudget.Clamp(set) is { } shown ? shown : double.NaN
        };
        AutomationProperties.SetName(box, name + " budget, % used");
        box.ValueChanged += (_, args) =>
        {
            var value = double.IsFinite(args.NewValue) ? TeamBudget.Clamp((int)Math.Round(args.NewValue)) : null;
            var before = _preferences.TeamBudgets.TryGetValue(plan, out var was) ? was : (int?)null;
            if (value == before) return;
            if (value is { } kept) _preferences.TeamBudgets[plan] = kept; else _preferences.TeamBudgets.Remove(plan);
            SavePreferences();
            // A budget changed: every lead's queued wake writes refuse, and each is looked at again against it.
            WakeSwitchesChanged();
            changed?.Invoke();
            if (value is { } clamped && Math.Abs(box.Value - clamped) > 0.01) box.Value = clamped;
        };
        return box;
    }

    /// <summary>
    /// A card with a title and a summary line over <paramref name="details"/>, which a chevron shows and hides; folded to start with.
    /// With <paramref name="help"/>, an (i) sits on the title's line before the chevron, and the summary keeps its whole width under
    /// it. Returns an action that opens the card (for Settings search).
    /// </summary>
    private (Border Card, TextBlock Summary, Action Open) SettingsFoldingCard(string title, StackPanel details, Func<string>? help = null)
    {
        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(help is null ? _theme.BodyText(title, 13, 600) : InfoLine(_theme.BodyText(title, 13, 600), title, help));
        var summary = _theme.Caption("");
        labels.Children.Add(summary);
        head.Children.Add(labels);
        var down = ((char)0xE70D).ToString();
        var up = ((char)0xE70E).ToString();
        var more = _theme.IconButton(down, "Show", 28, 12);
        more.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(more, title);
        Grid.SetColumn(more, 1); head.Children.Add(more);
        details.Spacing = 10;
        details.Margin = new Thickness(0, 10, 4, 2);
        details.Visibility = Visibility.Collapsed;
        void SetOpen(bool open)
        {
            details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            more.Content = Theme.Icon(open ? up : down, 12, _theme.TextSecondary);
            ToolTipService.SetToolTip(more, open ? "Hide" : "Show");
        }
        more.Click += (_, _) => SetOpen(details.Visibility != Visibility.Visible);
        head.Background = _theme.Transparent;
        head.Tapped += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject source && Ancestor<Button>(source) is not null) return;
            SetOpen(details.Visibility != Visibility.Visible);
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
        return (card, summary, () => SetOpen(true));
    }

    /// <summary>When a change to the custom instructions takes effect: the Team voice &amp; instructions card's (i).</summary>
    private static readonly string RulesApply =
        "Lead instructions\nIncluded at startup (up to " + $"{TeamSkill.StartLimit:N0}" + " characters) and in full on every ls while Direct is on. Running leads refresh on their next tool call.\n\n" +
        "Teammate instructions\nSent in each new sub-agent's brief, or with the lead's next message for running ones.\n\n" +
        "After compaction\nRe-sent automatically when usage limits detect compaction.";

    /// <summary>
    /// Preview composed rules: what an agent really gets and when, as Settings → SicTeams makes it now. A lead's start is shown as far as
    /// Claude Code reads it (<see cref="TeamSkill.StartLimit"/>), since the rest is the same as in ls.
    /// </summary>
    private UIElement RulesPreview()
    {
        var voice = TeamVoiceNow;
        // Within a flyout's widest, 456, less its padding and the scroll bar's.
        var stack = new StackPanel { Spacing = 8, Width = 408 };
        void Part(string heading, string text)
        {
            var title = _theme.BodyText(heading, 13, 600);
            stack.Children.Add(title);
            var body = _theme.MonoText(text.TrimEnd());
            body.TextWrapping = TextWrapping.Wrap; body.TextTrimming = TextTrimming.None; body.IsTextSelectionEnabled = true;
            stack.Children.Add(body);
        }
        void Note(string text) => stack.Children.Add(Wrapped(_theme.Tertiary(text)));
        var start = TeamSkill.Start(voice);
        Part($"Lead, at its start: the first {TeamSkill.StartLimit:N0} of {start.Length:N0} characters", start[..Math.Min(start.Length, TeamSkill.StartLimit)]);
        Note("Claude Code reads this far, and before its version 2.1.296 only 2,048 characters. OpenCode reads on to the end. Codex promises the first 512 characters. Antigravity reads none of it at its start; its plugin has it call ls.");
        var whole = TeamSkill.Build(voice);
        Part($"Lead, in every ls while Direct is on: all {whole.Length:N0} characters", whole);
        Part("Sub-agent, at the head of its first brief (sample, from Claude Code as lead)", TaskFiles.Guidelines(voice, "Claude Code (lead)"));
        const string sample = "<the lead's message>";
        var later = RulesDelivery.AfterMessage(voice.CustomTeammateInstructions, RulesDue.Compacted);
        Part("Sub-agent, with the next message after a compaction", later is null ? sample : sample + "\n\n" + later);
        Note(later is null ? "Without custom teammate instructions nothing is added." : "After a change in Settings it is the same, with the reason named. Every other message goes as the lead wrote it.");
        return new ScrollViewer { Content = stack, MaxHeight = 460, Padding = new Thickness(0, 0, 12, 0) };
    }
}
