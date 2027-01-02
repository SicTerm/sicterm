using Microsoft.UI.Xaml.Controls.Primitives;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// A run of chosen smoke sections alone (<c>--smoke-section</c>, <see cref="SmokeSections"/>). The full suite calls the same checks from the middle of its own steps, which leave them
/// tabs, settings and stand-ins; here each section is given those by its own runner, which takes them back, so that it runs alone or after any other as it does there.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>How long each part of this run took; both kinds of run write it into the report.</summary>
    private SmokeTimings _smokeTimings = new();

    /// <summary>
    /// Writes a script that says <paramref name="ready"/>, then reads keys and ends on the second Ctrl+Q, as Grok does, with each key's code noted in <paramref name="keys"/> if that is given.
    /// Returns the line that runs it, as the last of a stand-in's .cmd in the same folder.
    /// </summary>
    private static string KeysUntilQuit(string folder, string name, string ready, string? keys = null)
    {
        File.WriteAllText(Path.Combine(folder, name + ".ps1"), "$codes = @(); Write-Host '" + ready + "'\r\n"
            + "while ($true) { $key = [Console]::ReadKey($true); $codes += [int]$key.KeyChar" + (keys is null ? "" : "; Set-Content -LiteralPath '" + keys.Replace("'", "''") + "' -Value ($codes -join ',')") + "\r\n"
            + "  if (@($codes | Where-Object { $_ -eq 17 }).Count -ge 2) { exit 0 } }\r\n");
        return "powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File \"%~dp0" + name + ".ps1\"\r\n";
    }

    /// <summary>Runs the sections chosen and writes the report. A failure goes on to the smoke's own report of one, and the sections after it do not run.</summary>
    private async Task RunSmokeSectionsAsync(IReadOnlyList<string> chosen, string data)
    {
        // As the full suite begins (RunSmokeTestAsync), with one PowerShell session open and running in the tab shown.
        WorkspaceRowsAlwaysFresh = true;
        RefreshWorkspacePanel();
        _preferences.AlwaysExitCleanly = false;
        SetAllowAgentTeams(false);
        SetTeamAutoWake(false);
        ChooseReadySound(AlertSounds.None);
        ChooseAttentionSound(AlertSounds.None);
        await SetGroupingAsync(ConversationListing.ByDate);
        OpenPanel("workspaces", animate: false);
        var shell = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "PowerShell · integration check", [SmokeFixture("shell", "PowerShell · integration check", data)]));
        await StartSmokeFixtureAsync(shell.Panes[0], data);
        await RestAfterSectionAsync(shell, "the start");
        foreach (var section in SmokeSections.ToStart(chosen))
        {
            await _smokeTimings.SectionAsync(section, async () =>
            {
                await RunSmokeSectionAsync(section, shell, data);
                await RestAfterSectionAsync(shell, section);
            });
        }
        _smokeTimings.Mark("after the last section");
        // One that another ran as its part has an outcome of its own only if it did run there.
        var outcomes = _smokeTimings.Outcomes(chosen);
        if (chosen.Where(name => !outcomes.GetValueOrDefault(name)).ToList() is { Count: > 0 } without) throw new InvalidOperationException("No pass was recorded for the smoke section(s) " + string.Join(", ", without) + ".");
        _options.WriteReport(new
        {
            success = true, scoped = true, sections = chosen, sectionResults = outcomes, phases = _smokeTimings.Phases, smokeMs = _smokeTimings.TotalMilliseconds,
            note = "Only the sections chosen ran. The full suite, with the restore and --quit stages after it, runs without --smoke-section."
        });
    }

    private Task RunSmokeSectionAsync(string section, TabHost shell, string data)
    {
        switch (section)
        {
            case "yolo": return SmokeYoloAloneAsync(data);
            case "exit": return CheckUnseenExitAsync(data);
            case "light": return SmokeLightTerminalsAsync(data);
            case "calm": return SmokeCalmAloneAsync(data);
            case "pane-switcher": return SmokePaneSwitcherAloneAsync(shell.Panes[0], data);
            case "removed-sessions": return HeldAsync(section, () => CheckRemovedSessionsAsync(data));
            case "settings-info": return OnAppearanceAsync(CheckSettingsInfoAsync);
            case "interface": return SmokeInterfaceAloneAsync(data);
            case "send-selection": return CheckSendSelectionAsync(data);
            case "notices": return SmokeNoticesAsync(data);
            case "views": return CheckPaneViewsAsync(data);
            case "setup-guide": return OnAppearanceAsync(() => SmokeSetupGuideAsync(data));
            case "teams": return HeldAsync(section, async () => (await RunTeamSmokeAsync(data)).Held);
            case "agy-standby": return WithTeamsAsync(data, () => HeldAsync(section, () => CheckAgyAutoWakeAsync(data)));
            case "rejoin": return WithTeamsAsync(data, () => CheckRejoinAsync(data));
            default: throw new InvalidOperationException("The smoke has no runner for the section " + section + ".");
        }
    }

    /// <summary>A check that answers whether it held, which the full suite reports as a field of its own, fails its section here when it did not.</summary>
    private static async Task HeldAsync(string section, Func<Task<bool>> check)
    {
        if (!await check()) throw new InvalidOperationException("The checks of the smoke section " + section + " did not all hold.");
    }

    private static SavedPane SmokeFixture(string agent, string title, string folder) => new(Guid.NewGuid().ToString("N"), agent, title, folder, "");

    private static async Task StartSmokeFixtureAsync(SessionPane pane, string data)
    {
        await pane.StartAsync(CreateShellRequest(SmokeShellArguments, data), SmokeStart);
        await WaitForAsync(async () => pane.Terminal is { } terminal && (await terminal.ReadScreenAsync()).Contains("READY"));
    }

    /// <summary>The window as every section finds it: the PowerShell session alone, shown and with the keyboard, and no Settings, notice or dialog. What a section left open is its failure, not the next one's.</summary>
    private async Task RestAfterSectionAsync(TabHost shell, string after)
    {
        _notice.IsOpen = false;
        LastNotice = null;
        OpenPanel("workspaces", persist: false, animate: false);
        ShowHost(shell);
        shell.Panes[0].FocusInput();
        var rests = await EventuallyAsync(() => SelectedHost == shell && _activePane == shell.Panes[0] && shell.Panes[0] is { IsRunning: true, Terminal.HasFocus: true } && _dialogsOpen == 0 && _open.Count == 1);
        if (!rests)
            throw new InvalidOperationException($"The window was not left as it was after {after}: tabs [{string.Join(", ", _open.Values.Select(host => host.Saved.Title))}], shown {SelectedHost?.Saved.Title}, "
                + $"PowerShell running={shell.Panes[0].IsRunning} has the keyboard={shell.Panes[0].Terminal?.HasFocus}, dialogs={_dialogsOpen}.");
    }

    /// <summary>With Settings open on Appearance and laid out, where the full suite has it for the checks of the window's look.</summary>
    private async Task OnAppearanceAsync(Func<Task> check)
    {
        OpenSettings(SettingsTabs.Appearance, animate: false);
        if (!await EventuallyAsync(() => _themes.IsLoaded && _themes.ActualWidth > 0)) throw new InvalidOperationException("Settings did not open on Appearance.");
        await check();
    }

    /// <summary>The setting with its warning, and an ordinary session, Claude Code being a stand-in that prints what it was started with. A sub-agent at that level needs a team, and is checked in teams.</summary>
    private async Task SmokeYoloAloneAsync(string data)
    {
        var agents = _preferences.Agents;
        var standIn = Path.Combine(data, "stand-in-claude.cmd");
        File.WriteAllText(standIn, "@echo off\r\necho STAND-IN-CLAUDE %*\r\npause >nul\r\n");
        _preferences.Agents = [.. agents.Select(agent => agent.Id == "claude" ? agent with { Executable = standIn, Enabled = true } : agent)];
        try { await CheckYoloSessionAsync(data); }
        finally { _preferences.Agents = agents; SavePreferences(); }
        await OnAppearanceAsync(() => CheckYoloSettingAsync(SettingsParts(_settingsPages[SettingsTabs.Teams]).OfType<Microsoft.UI.Xaml.Controls.ComboBox>().Single(box => box.Header as string == "Mode")));
    }

    /// <summary>The controls of a settings page, in its panels and cards.</summary>
    private static IEnumerable<Microsoft.UI.Xaml.FrameworkElement> SettingsParts(Microsoft.UI.Xaml.UIElement element) => element switch
    {
        Microsoft.UI.Xaml.Controls.Panel panel => panel.Children.OfType<Microsoft.UI.Xaml.FrameworkElement>().SelectMany(child => SettingsParts(child).Prepend(child)),
        Microsoft.UI.Xaml.Controls.Border { Child: Microsoft.UI.Xaml.FrameworkElement child } => SettingsParts(child).Prepend(child),
        _ => []
    };

    /// <summary>Its five checks, which the full suite makes in five places. Grok has a tile in New session whether or not this PC has it: Windows PowerShell stands in for it, and nothing starts it.</summary>
    private async Task SmokeCalmAloneAsync(string data)
    {
        if (await WrongUnseenEndAsync(data) is { } unseenEnd) throw new InvalidOperationException("A session that finished and ended unseen: " + unseenEnd + ".");
        await OnAppearanceAsync(() => CheckCalmLooksAsync(data));
        var agents = _preferences.Agents;
        _preferences.Agents = [.. agents.Select(agent => agent.Id == "grok" ? agent with { Executable = "powershell", Enabled = true } : agent)];
        try
        {
            await DetectToolsAsync();
            RefreshAgentRows();
            var closed = ShowNewSessionAsync(data);
            try
            {
                if (!await EventuallyAsync(() => _dialogsOpen == 1 && _newSessionTiles?.Children.OfType<ToggleButton>().Any(tile => tile.Tag as string == "grok") == true)) throw new InvalidOperationException("New session did not open with a tile for Grok.");
                if (await WrongLaunchLineAsync(data) is { } line) throw new InvalidOperationException("New session's line over Start did not say what Start would do: " + line + ".");
            }
            finally { _newSessionDialog?.Hide(); await closed; }
            var folder = Directory.CreateDirectory(Path.Combine(data, "open-in-sic")).FullName;
            if (await WrongStartsAsync(folder) is { } start) throw new InvalidOperationException("Start in a folder that answers late: " + start + ".");
            if (await WrongSecondDialogAsync(folder) is { } second) throw new InvalidOperationException("A New session dialog opened while the last one's session started: " + second + ".");
        }
        finally
        {
            _preferences.Agents = agents;
            SavePreferences();
            await DetectToolsAsync();
            await ApplyAgentSwitchesAsync(refreshHistory: false);
        }
    }

    /// <summary>Between the PowerShell session and a running Claude Code pane in a second tab.</summary>
    private async Task SmokePaneSwitcherAloneAsync(SessionPane first, string data)
    {
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Claude Code · switch smoke", [SmokeFixture("claude", "Claude Code · switch smoke", data)]));
        try
        {
            await StartSmokeFixtureAsync(host.Panes[0], data);
            if (await WrongPaneSwitchAsync(first, host.Panes[0], data) is { } miss) throw new InvalidOperationException("Ctrl+Shift+B or Ctrl+Shift+P went wrong: " + miss + ".");
        }
        finally { await CloseSmokeFixtureAsync(host); }
    }

    /// <summary>Beside a second tab, whose pane has a folder and is not running.</summary>
    private async Task SmokeInterfaceAloneAsync(string data)
    {
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "PowerShell · at rest", [SmokeFixture("shell", "PowerShell · at rest", data)]), select: false);
        try { await OnAppearanceAsync(CheckInterfaceAsync); }
        finally { await CloseSmokeFixtureAsync(host); }
    }

    private async Task CloseSmokeFixtureAsync(TabHost host)
    {
        foreach (var pane in host.Panes.Where(pane => pane.IsRunning)) await pane.Terminal!.StopAsync();
        if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
    }

    /// <summary>The notices section, which the full suite runs whole as well.</summary>
    private async Task SmokeNoticesAsync(string data)
    {
        await CheckNoticesAsync(data);
        await CheckNoticePressAsync(data);
    }

    /// <summary>With SicTeams set as the teams section has it around these checks (RunTeamSmokeAsync and CheckSpawnEffortAsync), and Grok a stand-in, so that no agent of this PC's can start.</summary>
    private async Task WithTeamsAsync(string data, Func<Task> check)
    {
        var (allow, agents, profiles, ceiling, asks, running, hourly) = (_preferences.AllowAgentTeams, _preferences.Agents, _preferences.TeamProfiles, _preferences.TeamDefaultCeiling,
            _preferences.TeamSpawnPrompt, _preferences.TeamRunningLimit, _preferences.TeamHourlyLimit);
        var standIn = Path.Combine(data, "team-smoke-grok.cmd");
        File.WriteAllText(standIn, "@echo off\r\necho FOLLOWER %*\r\n" + KeysUntilQuit(data, "team-smoke-grok", "FOLLOWER-END"));
        try
        {
            _preferences.AllowAgentTeams = true;
            _preferences.Agents = [.. agents.Select(agent => agent.Id switch
            {
                "claude" => agent with { Enabled = true }, "grok" => agent with { Executable = standIn, Enabled = true, Arguments = [], HistoryDirectory = data }, _ => agent
            })];
            _preferences.TeamProfiles = [.. TeamProfiles.Defaults().Select(item => item with { AllowSpawn = item.Id is "grok-auto" or "grok-default" or "claude-ask" })];
            (_preferences.TeamDefaultCeiling, _preferences.TeamSpawnPrompt, _preferences.TeamRunningLimit, _preferences.TeamHourlyLimit) = (TeamTiers.Ask, SpawnPrompts.Every, TeamLimits.MaxRunning, TeamLimits.MaxHourly);
            await check();
        }
        finally
        {
            (_preferences.AllowAgentTeams, _preferences.Agents, _preferences.TeamProfiles, _preferences.TeamDefaultCeiling) = (allow, agents, profiles, ceiling);
            (_preferences.TeamSpawnPrompt, _preferences.TeamRunningLimit, _preferences.TeamHourlyLimit) = (asks, running, hourly);
            SavePreferences();
            QueueCommsRefresh();
        }
    }
}
