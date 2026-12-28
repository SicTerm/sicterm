using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.App.Controls;
using Sic.Core.Appearance;
using Sic.Core.Shell;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// The two-step Get set up guide (<see cref="SetupGuide"/>; December 21, 2026), a popup over the window wherever it is opened.
/// <para>
/// Step 1, Shell and coding agents: PowerShell 7 and the five built-in agents, each with its own icon, Installed ✓ or Install,
/// the same rows as the home panel's (MainWindow.Setup.cs) and the same install popup, winget and Node.js steps and Add to
/// PATH. Next: Lead agents goes on; Close ends the guide. WinUI shows one popup at a time, so Install puts the guide away for
/// the install popup; when that popup is closed without opening a tab the guide comes back at step 1, and when it opens one
/// the guide gives way to the tab and says so (<see cref="SetupGuideResult.InstallStarted"/>), so Add folders does not follow
/// over it after the welcome. The guide is then unfinished: the notice of the finished install has Continue Get set up, which opens
/// step 2, or step 1 while no agent is found, and so has a notice at the next launch, until Finish, Skip for now or Close ends it.
/// </para>
/// <para>
/// Step 2, Lead agents, optional: two sentences on SicTeams, the four agents that can lead with whether each is ready here and
/// Antigravity's plugin a click away, then Enable SicTeams, on in a new install as in Settings. It explains history access in every pane,
/// and offers the default access level, whether to ask before each sub-agent, and the user's name. Finish saves them and Enable's
/// state; Skip for now and Back save nothing. The steps scroll inside the popup on a short window.
/// </para>
/// <para>
/// It opens on its own once, after the welcome's Start using SicTerm on a fresh install (an upgrade is marked seen on load,
/// <see cref="SetupGuide.Adopt"/>), and from Settings → SicTeams, Settings → General and F1 whenever asked. An upgrade gets one
/// notice on SicTeams instead, whose button opens step 2. The launch notice and the home panel for a missing PowerShell 7 or
/// agent are unchanged.
/// </para>
/// </summary>
internal sealed partial class MainWindow
{
    private ContentDialog? _setupGuide;
    private bool _setupGuideOpening;
    /// <summary>Step 1's rows while the guide is up, kept in step with the PC by RefreshSetupRows.</summary>
    private readonly List<SetupRow> _guideRows = [];
    /// <summary>Step 2's lead agents while the guide is up, brought up to date with each detection.</summary>
    private Action? _guideLeadsRefresh;
    private Border? _guideLeads;
    private ToggleSwitch? _guideEnable;
    private Panel? _guideModes, _guideConsent;
    private TextBox? _guideName;

    /// <summary>The step on show, 0 while the guide is closed; for verification.</summary>
    internal int SetupGuideStep { get; private set; }

    /// <summary>The guide's facts while it is up, for verification: step 1's rows, step 2's lead agents and Enable SicTeams.</summary>
    internal (IReadOnlyList<(string Id, string Status, IReadOnlyList<string> Buttons)> Rows, IReadOnlyList<(string Id, string Status, string? Action)> Leads, bool Enable)? SetupGuideFacts =>
        _setupGuide is null ? null : (
            _guideRows.Select(row => (row.Item.Id, row.Status.Text, (IReadOnlyList<string>)new[] { row.AddPath, row.Install }
                .Where(button => button.Visibility == Visibility.Visible).Select(button => button.Content as string ?? "").ToList())).ToList(),
            _guideLeads is null ? [] : LeadAgentFacts(_guideLeads),
            _guideEnable?.IsOn == true);

    /// <summary>The notice generation of the SicTeams notice, once shown in this run.</summary>
    private int _sicTeamsNoticeGeneration = -1;

    /// <summary>
    /// An upgrade's one notice that SicTeams is new (<see cref="Sic.Core.State.AppPreferences.SicTeamsNoticeDue"/>), at the end of a launch with
    /// nothing else to show. A launch with a dialog, the welcome or another notice up leaves it due for the next one.
    /// </summary>
    private void ShowSicTeamsNoticeAtLaunch()
    {
        if (!_preferences.SicTeamsNoticeDue || _preferences.AllowAgentTeams) return;
        if (_options.SmokeTest || _options.RestoreOnly || _options.Open is not null || WelcomeDue || _closing) return;
        if (_dialogsOpen > 0 || _welcomeFilm is not null || _notice.IsOpen || _setupNoticeDue) return;
        var setUp = Theme.TextButton(SetupGuide.NoticeButton);
        setUp.Click += async (_, _) =>
        {
            _notice.IsOpen = false;
            await ShowSetupGuideAsync(step: 2);
        };
        Notify(InfoBarSeverity.Informational, SetupGuide.NoticeTitle, SetupGuide.NoticeMessage, setUp);
        _sicTeamsNoticeGeneration = _noticeGeneration;
        _preferences.SicTeamsNoticeDue = false;
        SavePreferences();
    }

    /// <summary>
    /// SicTeams was turned on or the guide opened: the notice is no longer due, and goes if it is up. Returns whether the
    /// settings changed, for the caller to save.
    /// </summary>
    private bool EndSicTeamsNotice()
    {
        if (_notice.IsOpen && _noticeGeneration == _sicTeamsNoticeGeneration) _notice.IsOpen = false;
        if (!_preferences.SicTeamsNoticeDue) return false;
        _preferences.SicTeamsNoticeDue = false;
        return true;
    }

    /// <summary>The notice generation of Continue Get set up's own notice, once shown in this run, and whether one waits for a notice already up to go.</summary>
    private int _continueNoticeGeneration = -1;
    private bool _continueNoticeDue;

    /// <summary>Whether the window's notice is the one that offers Continue Get set up now.</summary>
    internal bool ContinueNoticeShown => _notice.IsOpen && _noticeGeneration == _continueNoticeGeneration;

    /// <summary>A launch with a guide still unfinished offers the way back to it, ahead of the launch's other setup notices.</summary>
    private void ShowContinueNoticeAtLaunch()
    {
        if (_options.SmokeTest || _options.RestoreOnly || _options.Open is not null || WelcomeDue) return;
        ShowContinueNotice();
    }

    /// <summary>
    /// Continue Get set up in a notice of its own, while the guide is unfinished (<see cref="Sic.Core.State.AppPreferences.SetupGuideUnfinished"/>): at a launch, once the guide gave way to
    /// Settings, and once an install's tab was closed with nothing found. It waits for a notice already up. Its X ends the guide, as Close does.
    /// </summary>
    internal void ShowContinueNotice()
    {
        _continueNoticeDue = false;
        if (_closing || !_preferences.SetupGuideUnfinished || _setupGuideOpening || _welcomeFilm is not null || ContinueNoticeShown) return;
        if (_notice.IsOpen) { _continueNoticeDue = true; return; }
        var more = Theme.TextButton(SetupGuide.ContinueButton);
        more.Click += async (_, _) => await ContinueSetupGuideAsync();
        ShowNotice(InfoBarSeverity.Informational, SetupGuide.ContinueTitle, SetupGuide.ContinueMessage(SetupGuide.ContinueStep(SetupGaps)), more, brief: false);
        _continueNoticeGeneration = _noticeGeneration;
    }

    /// <summary>The X of that notice: the guide is not offered again.</summary>
    internal void CloseContinueNotice()
    {
        if (_noticeGeneration == _continueNoticeGeneration && _preferences.SetupGuideUnfinished && SetupGuide.End(_preferences, SetupGuideResult.Closed)) SavePreferences();
    }

    /// <summary>Continue Get set up: the guide where it is left, at step 2, or at step 1 while no agent is found.</summary>
    internal async Task<SetupGuideResult> ContinueSetupGuideAsync()
    {
        _notice.IsOpen = false;
        return await ShowSetupGuideAsync(SetupGuide.ContinueStep(SetupGaps));
    }

    /// <summary>
    /// Opens the guide at <paramref name="step"/> and returns how it ended, once it has closed. One at a time, and not while another
    /// popup is up (it waits a second for one that is closing, as Add folders does). It is marked seen as the user ends it, by Finish, Skip for now or Close;
    /// until then it is unfinished, so one that gave way to an install, or was up as SicTerm ended, is offered again (<see cref="SetupGuide.End"/>).
    /// <see cref="SetupGuideResult.InstallStarted"/> when an Install in step 1 opened its tab:
    /// whoever opened the guide then leaves that tab in front (<see cref="SetupGuide.OffersFolders"/>).
    /// </summary>
    internal async Task<SetupGuideResult> ShowSetupGuideAsync(int step = 1)
    {
        if (_setupGuideOpening || _setupGuide is not null || _closing) return SetupGuideResult.Closed;
        _setupGuideOpening = true;
        var result = SetupGuideResult.Closed;
        // Not for one that another popup kept from coming back, or that SicTerm's own end took away.
        var ended = false;
        try
        {
            for (var wait = 0; _dialogsOpen > 0 && wait < 20; wait++) await Task.Delay(50);
            if (_dialogsOpen > 0 || _closing) return result;
            _continueNoticeDue = false;
            if (ContinueNoticeShown) _notice.IsOpen = false;
            var noticeEnded = EndSicTeamsNotice();
            if (SetupGuide.Begin(_preferences) || noticeEnded) SavePreferences();
            while (!_closing)
            {
                (result, var install) = await SetupGuideOnceAsync(step);
                if (_closing) break;
                if (install is null) { ended = true; break; }
                // The guide's own close is counted before the install popup asks whether another is up.
                for (var wait = 0; _dialogsOpen > 0 && wait < 20; wait++) await Task.Delay(50);
                var started = _installsStarted;
                await ShowInstallAsync(install);
                // A tab was opened for the install: the guide gives way to it. Otherwise it comes back where Install was clicked.
                if (_installsStarted != started) { (result, ended) = (SetupGuideResult.InstallStarted, true); break; }
                result = SetupGuideResult.Closed;
                step = 1;
                for (var wait = 0; _dialogsOpen > 0 && wait < 20; wait++) await Task.Delay(50);
                if (_dialogsOpen > 0) break;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Diagnostics.Log("setup guide: " + exception);
            if (!_closing) ShowError("Get set up did not finish: " + exception.Message);
        }
        finally
        {
            _setupGuideOpening = false;
            _setupGuide = null;
            SetupGuideStep = 0;
        }
        if (ended && SetupGuide.End(_preferences, result)) SavePreferences();
        if (result == SetupGuideResult.SettingsOpened) ShowContinueNotice();
        Diagnostics.Log("setup guide: " + result);
        return result;
    }

    /// <summary>
    /// The guide shown once: how it closed, and the item whose Install was clicked (null when it was closed any other way). Its
    /// steps scroll inside it, so step 2 with its choices open never runs past a short window.
    /// </summary>
    private async Task<(SetupGuideResult Result, SetupItem? Install)> SetupGuideOnceAsync(int step)
    {
        SetupItem? install = null;
        var toSettings = false;
        _guideRows.Clear();
        var one = BuildGuideStepOne(item =>
        {
            install = item;
            _setupGuide?.Hide();
            return Task.CompletedTask;
        }, () =>
        {
            toSettings = true;
            _setupGuide?.Hide();
            OpenSettings(SettingsTabs.Agents);
        });
        var two = BuildGuideStepTwo();
        var steps = new Grid { MinWidth = 500, MaxWidth = 600 };
        steps.Children.Add(one); steps.Children.Add(two);
        var room = _root.ActualHeight > 0 ? _root.ActualHeight - 240 : 560;
        var content = new ScrollViewer
        {
            Content = steps, MaxHeight = Math.Max(280, room), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 14, 0)
        };
        var dialog = _setupGuide = Dialog(SetupCatalog.Heading, content, SetupGuide.NextButton);
        dialog.Resources["ContentDialogMaxWidth"] = 700.0;
        void Show(int shown)
        {
            SetupGuideStep = shown;
            one.Visibility = shown == 1 ? Visibility.Visible : Visibility.Collapsed;
            two.Visibility = shown == 2 ? Visibility.Visible : Visibility.Collapsed;
            dialog.PrimaryButtonText = shown == 1 ? SetupGuide.NextButton : "Finish";
            dialog.SecondaryButtonText = shown == 1 ? "" : "Back";
            dialog.CloseButtonText = shown == 1 ? "Close" : "Skip for now";
            content.ChangeView(null, 0, null, disableAnimation: true);
            if (shown == 2) _guideLeadsRefresh?.Invoke();
        }
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (SetupGuideStep == 1) { args.Cancel = true; Show(2); return; }
            FinishSetupGuide();
        };
        dialog.SecondaryButtonClick += (_, args) => { args.Cancel = true; Show(1); };
        Show(step);
        RefreshSetupRows();
        ContentDialogResult closed;
        // Step 2's close (Skip for now, or Esc) saves nothing, as step 1's Close does; only Finish is Primary here.
        var lastStep = step;
        dialog.Closing += (_, _) => lastStep = SetupGuideStep;
        try { closed = await dialog.ShowAsync(); }
        finally
        {
            _setupGuide = null;
            SetupGuideStep = 0;
            _guideRows.Clear();
            _guideWsl = null;
            _guideLeadsRefresh = null; _guideLeads = null; _guideEnable = null; _guideModes = null; _guideConsent = null; _guideName = null;
        }
        var result = closed == ContentDialogResult.Primary ? SetupGuideResult.Finished : toSettings ? SetupGuideResult.SettingsOpened
            : lastStep == 2 ? SetupGuideResult.Skipped : SetupGuideResult.Closed;
        return (result, install);
    }

    /// <summary>Step 1: the step's name, one line, then PowerShell 7 and the agents under their labels, as the home panel lists them.</summary>
    private StackPanel BuildGuideStepOne(Func<SetupItem, Task> onInstall, Action onSettings)
    {
        var step = new StackPanel { Spacing = 6 };
        step.Children.Add(_theme.Eyebrow(SetupGuide.StepLabel(1)));
        step.Children.Add(_theme.Heading(SetupGuide.StepOneTitle, 16));
        step.Children.Add(Wrapped(_theme.Caption(SetupGuide.StepOneIntro)));
        var rows = new StackPanel();
        foreach (var agents in new[] { false, true })
        {
            var header = _theme.Eyebrow(agents ? SetupCatalog.AgentsLabel : SetupCatalog.ShellLabel);
            header.Margin = new Thickness(0, agents ? 12 : 6, 0, 0);
            rows.Children.Add(header);
            foreach (var item in SetupCatalog.Items.Where(item => (item.Id != SetupCatalog.PowerShell) == agents))
            {
                var row = BuildSetupRow(item, onInstall);
                row.Divider = _theme.Divider();
                rows.Children.Add(row.Divider);
                rows.Children.Add(row.Root);
                _guideRows.Add(row);
            }
        }
        step.Children.Add(rows);
        step.Children.Add(BuildGuideWsl(onSettings));
        var footnote = Wrapped(_theme.Tertiary(SetupCatalog.Footnote));
        footnote.Margin = new Thickness(0, 6, 0, 0);
        step.Children.Add(footnote);
        return step;
    }

    /// <summary>The guide's WSL2 row while it is open.</summary>
    private FrameworkElement? _guideWsl;

    /// <summary>One optional row that leads to WSL2 in Settings → Agents; it shows only on a PC with a distribution registered.</summary>
    private FrameworkElement BuildGuideWsl(Action onSettings)
    {
        var part = new StackPanel { Visibility = Visibility.Collapsed };
        var header = _theme.Eyebrow("WSL2 · optional");
        header.Margin = new Thickness(0, 12, 0, 0);
        part.Children.Add(header);
        part.Children.Add(_theme.Divider());
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 8, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(_theme.BodyText("Linux distributions", 13, 600));
        words.Children.Add(Wrapped(_theme.Caption("Shells and agents in WSL2. Each distribution is turned on in Settings → Agents.")));
        row.Children.Add(words);
        var open = Theme.TextButton("Open Settings");
        open.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(open, "Open Settings for WSL2 distributions");
        open.Click += (_, _) => onSettings();
        Grid.SetColumn(open, 1); row.Children.Add(open);
        part.Children.Add(row);
        _guideWsl = part;
        ShowGuideWsl();
        return part;
    }

    /// <summary>Shows the guide's WSL2 row once the list of distributions, which starts none of them, has one that can be turned on.</summary>
    private void ShowGuideWsl()
    {
        if (_guideWsl is { } part) part.Visibility = _wslSeen.Distributions.Any(distribution => distribution.Generation == 2) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Step 2: what SicTeams is, the lead agents, and Enable SicTeams; history access in every pane, then the
    /// starting choices.
    /// </summary>
    private StackPanel BuildGuideStepTwo()
    {
        var step = new StackPanel { Spacing = 10 };
        var title = new StackPanel { Spacing = 6 };
        title.Children.Add(_theme.Eyebrow(SetupGuide.StepLabel(2)));
        title.Children.Add(_theme.Heading(SetupGuide.StepTwoTitle, 16));
        title.Children.Add(Wrapped(_theme.BodyText(SetupGuide.StepTwoIntro, 13)));
        step.Children.Add(title);
        var (leads, refresh) = LeadAgentsView(everyLead: true);
        _guideLeads = leads;
        _guideLeadsRefresh = refresh;
        step.Children.Add(leads);
        // Grok joins a team without leading: its icon as it is, beside the one line that says so.
        var teammates = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(2, -4, 0, 0) };
        teammates.Children.Add(_theme.AgentTile("grok", 16));
        teammates.Children.Add(_theme.Caption(SetupGuide.TeammatesNote));
        step.Children.Add(teammates);

        var enable = _guideEnable = new ToggleSwitch { Header = SetupGuide.EnableHeader, IsOn = _preferences.AllowAgentTeams };
        _theme.Accentuate(enable.Resources);
        Explain(enable, "Settings → SicTeams → Let agents direct other panes");
        step.Children.Add(enable);
        var off = Wrapped(_theme.Caption(SetupGuide.EnableOffNote));
        step.Children.Add(off);

        // The local history commands also work with SicTeams off.
        var history = Wrapped(_theme.Caption(SetupGuide.HistoryNote));
        AutomationProperties.SetName(history, "Conversation history");
        step.Children.Add(history);
        var choices = new StackPanel { Spacing = 10 };
        choices.Children.Add(_theme.Eyebrow("Mode"));
        var group = "sicteams-guide-" + Guid.NewGuid().ToString("N");
        var modes = new StackPanel { Spacing = 4 };
        _guideModes = modes;
        var now = TeamModeNow;
        foreach (var mode in TeamTiers.ChoicesFor(_preferences.AllowYoloMode))
        {
            var face = new StackPanel { Spacing = 1 };
            face.Children.Add(_theme.BodyText(TeamTiers.ShortLabel(mode), 13, 600));
            face.Children.Add(Wrapped(_theme.Caption(TeamTiers.Caption(mode))));
            var choice = new RadioButton { GroupName = group, Content = face, Tag = mode, IsChecked = mode == now };
            AutomationProperties.SetName(choice, TeamTiers.ShortLabel(mode));
            modes.Children.Add(choice);
        }
        choices.Children.Add(modes);
        choices.Children.Add(_theme.Eyebrow("Ask before each sub-agent starts"));
        var consentGroup = group + "-consent";
        var consent = new TileWrapPanel { Spacing = 16 };
        _guideConsent = consent;
        var consentNote = Wrapped(_theme.Caption(SpawnPrompts.Caption(_preferences.TeamSpawnPrompt)));
        foreach (var word in SpawnPrompts.Choices)
        {
            var choice = new RadioButton { GroupName = consentGroup, Content = SpawnPrompts.Label(word), Tag = word, IsChecked = word == _preferences.TeamSpawnPrompt };
            choice.Checked += (_, _) => consentNote.Text = SpawnPrompts.Caption(word);
            consent.Children.Add(choice);
        }
        choices.Children.Add(consent);
        choices.Children.Add(consentNote);
        var name = _guideName = new TextBox { Header = SetupGuide.NameHeader, Text = _preferences.TeamUserName ?? "", PlaceholderText = "What leads and sub-agents call the user", MaxLength = TeamVoice.MaxName };
        choices.Children.Add(name);
        step.Children.Add(choices);

        void Follow()
        {
            choices.Visibility = enable.IsOn ? Visibility.Visible : Visibility.Collapsed;
            off.Visibility = enable.IsOn ? Visibility.Collapsed : Visibility.Visible;
        }
        enable.Toggled += (_, _) => Follow();
        Follow();
        return step;
    }

    /// <summary>
    /// Finish: Enable SicTeams' state is saved, and while it is on the mode picked (the default permission ceiling, no
    /// profile's switch), the consent choice and the name. Settings → SicTeams takes it all up.
    /// </summary>
    private void FinishSetupGuide()
    {
        var on = _guideEnable?.IsOn == true;
        if (on)
        {
            if (_guideModes?.Children.OfType<RadioButton>().FirstOrDefault(choice => choice.IsChecked == true) is { Tag: string mode } && mode != TeamModeNow)
            {
                SaveDefaultCeiling(mode);
                _teamModeChanged?.Invoke();
            }
            if (_guideConsent?.Children.OfType<RadioButton>().FirstOrDefault(choice => choice.IsChecked == true) is { Tag: string word })
                _preferences.TeamSpawnPrompt = word;
            if (_guideName is { } name) _preferences.TeamUserName = TeamText.OneLine(name.Text, TeamVoice.MaxName) is { Length: > 0 } typed ? typed : null;
            SavePreferences();
        }
        if (on != _preferences.AllowAgentTeams) SetAllowAgentTeams(on);
        Diagnostics.Log("setup guide: finished, SicTeams " + (on ? "on" : "off"));
        _sicTeamsRefresh?.Invoke();
        RefreshSettingsSummaries();
    }
}
