using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>The smoke test's checks of YOLO mode (MainWindow.Yolo.cs): the switch and its warning, the choices it adds and takes away, and an ordinary session started and resumed so.</summary>
internal sealed partial class MainWindow
{
    private static void PressButton(Button button) => new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).Invoke();

    /// <summary>Turns the switch as a click does, and answers the warning it opens; what was wrong with the warning, or null.</summary>
    private async Task<string?> TurnYoloOnAsync(ToggleSwitch toggle, bool confirms)
    {
        toggle.IsOn = true;
        if (!await EventuallyAsync(() => _yoloDialog is not null && _dialogsOpen == 1 && FindNamed<Button>(_yoloDialog, "CloseButton") is not null)) return "no warning opened";
        var dialog = _yoloDialog!;
        var held = !_preferences.AllowYoloMode;
        var cancels = dialog.DefaultButton == ContentDialogButton.Close && dialog.CloseButtonText == "Cancel"
            && await EventuallyAsync(() => Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(_root.XamlRoot) is Button { Name: "CloseButton" });
        var words = string.Join(" ", ((Panel)dialog.Content).Children.OfType<TextBlock>().Select(line => line.Text));
        var says = new[] { "sandboxes off", "runs any command", "modifies or deletes any file", "without asking", "Codex loses its workspace sandbox", "WSL2" }.All(part => words.Contains(part, StringComparison.Ordinal));
        PressButton(FindNamed<Button>(dialog, confirms ? "PrimaryButton" : "CloseButton")!);
        var answered = await EventuallyAsync(() => _yoloDialog is null && _dialogsOpen == 0 && _preferences.AllowYoloMode == confirms && _yoloSwitches.All(item => item.IsOn == confirms));
        return held && cancels && says && answered ? null : $"on before the answer={!held}, Cancel is the default and has the keyboard={cancels}, says what it does={says} ('{words}'), answered={answered} (on={_preferences.AllowYoloMode})";
    }

    /// <summary>Settings → SicTeams and Settings → Agents: the switch, off, its warning, and Mode and the profiles with and without YOLO.</summary>
    private async Task CheckYoloSettingAsync(ComboBox modeBox)
    {
        var (profiles, ceiling) = (_preferences.TeamProfiles, _preferences.TeamDefaultCeiling);
        string Choices() => string.Join(",", modeBox.Items.OfType<ComboBoxItem>().Select(item => item.Tag));
        string Picked() => modeBox.SelectedItem is ComboBoxItem { Tag: string word } ? word : "";
        int Rows() => _settingsEntries.Count(item => item.Entry.CategoryId == SettingsTabs.Teams && item.Target is Grid && item.Entry.Header.EndsWith(YoloLaunch.Name, StringComparison.Ordinal));
        const string without = "read-only,ask,auto-edit,auto";
        try
        {
            var places = _settingsEntries.Where(item => item.Entry.Header == YoloLaunch.SettingName).Select(item => item.Entry.CategoryId).Order().ToList();
            if (_preferences.AllowYoloMode || _yoloSwitches.Count != 2 || _yoloSwitches.Any(toggle => toggle.IsOn) || !places.SequenceEqual(new[] { SettingsTabs.Agents, SettingsTabs.Teams }.Order())
                || !SettingsSearchHits("yolo").Any(hit => hit.Header == YoloLaunch.SettingName) || Choices() != without || Profiles.Any(profile => TeamProfiles.IsYolo(profile.Id)))
                throw new InvalidOperationException($"YOLO mode was not off and out of sight in a new install: on={_preferences.AllowYoloMode} switches={_yoloSwitches.Count} on {string.Join(", ", places)}, modes {Choices()}.");
            if (await TurnYoloOnAsync(_yoloSwitches[0], confirms: false) is { } cancelled) throw new InvalidOperationException("Cancel in YOLO mode's warning was wrong: " + cancelled + ".");
            if (SavedPreferences(() => new AppPreferences()).AllowYoloMode || Choices() != without) throw new InvalidOperationException("Cancel in YOLO mode's warning turned it on.");
            if (await TurnYoloOnAsync(_yoloSwitches[0], confirms: true) is { } confirmed) throw new InvalidOperationException("YOLO mode's warning was wrong: " + confirmed + ".");
            modeBox.SelectedItem = modeBox.Items.OfType<ComboBoxItem>().SingleOrDefault(item => item.Tag as string == TeamTiers.Yolo);
            var on = SavedPreferences(() => new AppPreferences());
            if (Choices() != without + ",yolo" || Picked() != TeamTiers.Yolo || !on.AllowYoloMode || on.TeamDefaultCeiling != TeamTiers.Yolo || on.TeamProfiles is not null != (profiles is not null)
                || Profiles.Count(profile => TeamProfiles.IsYolo(profile.Id) && profile.AllowSpawn) != 4)
                throw new InvalidOperationException($"YOLO mode did not add its level and profiles: modes {Choices()}, picked {Picked()}, saved {on.AllowYoloMode} {on.TeamDefaultCeiling}, profiles {string.Join(", ", Profiles.Where(profile => TeamProfiles.IsYolo(profile.Id)).Select(profile => profile.Id + " " + profile.AllowSpawn))}.");
            // Off, from the other page: no question, and the level goes with it.
            _yoloSwitches[^1].IsOn = false;
            var went = await EventuallyAsync(() => !_preferences.AllowYoloMode && _yoloSwitches.All(toggle => !toggle.IsOn));
            var off = SavedPreferences(() => new AppPreferences());
            if (!went || _yoloDialog is not null || Choices() != without || Picked() != TeamTiers.Ask || off.AllowYoloMode || off.TeamDefaultCeiling != TeamTiers.Ask || Profiles.Any(profile => TeamProfiles.IsYolo(profile.Id)) || Rows() != 0)
                throw new InvalidOperationException($"YOLO mode turned off left something: off={went} modes {Choices()} picked {Picked()} saved {off.AllowYoloMode} {off.TeamDefaultCeiling}, rows {Rows()}.");
        }
        finally
        {
            _yoloDialog?.Hide();
            if (_preferences.AllowYoloMode) SetAllowYoloMode(false);
            (_preferences.TeamProfiles, _preferences.TeamDefaultCeiling) = (profiles, ceiling);
            _teamModeChanged?.Invoke();
            SavePreferences();
        }
    }

    /// <summary>
    /// A sub-agent at the YOLO level: refused by name while YOLO mode is off; with it on, asked about under a warning badge, started with no question under Never, its header marked, and called off
    /// when YOLO mode is turned off while it is prepared.
    /// </summary>
    /// <param name="spawn">Asks for a sub-agent of the profile, in the role.</param>
    /// <param name="question">The next question that opens.</param>
    /// <param name="close">Closes a started sub-agent.</param>
    private async Task CheckYoloSubAgentAsync(PaneTeam lead, Func<string, string, Task<System.Text.Json.Nodes.JsonNode?>> spawn, Func<Task<ContentDialog>> question, Func<System.Text.Json.Nodes.JsonNode?, Task> close)
    {
        var (asks, ceiling, conversation, charged) = (_preferences.TeamSpawnPrompt, _preferences.TeamDefaultCeiling, lead.Conversation, lead.Spawns.ToArray());
        async Task RefusedAsync(string role, string reason, string what)
        {
            try { await spawn("grok-yolo", role).WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (TeamRefusal refusal) when (refusal.Reason == reason) { return; }
            catch (TeamRefusal refusal) { throw new InvalidOperationException(what + " was refused for another reason: " + refusal.Reason + ", " + refusal.Message); }
            throw new InvalidOperationException(what + " was started.");
        }
        try
        {
            lead.Conversation = new(conversation.SessionId);
            await RefusedAsync("Yolo off", TeamRefusal.YoloOff, "A YOLO profile with YOLO mode off");
            SetAllowYoloMode(true);
            (_preferences.TeamSpawnPrompt, _preferences.TeamDefaultCeiling) = (SpawnPrompts.Every, TeamTiers.Yolo);
            var asked = spawn("grok-yolo", "Yolo asked");
            var dialog = await question();
            var view = (SpawnView)dialog.Tag;
            var badge = view.Badges.Children.OfType<Border>().FirstOrDefault(item => item.Child is TextBlock { Text: YoloLaunch.Name });
            var warned = badge is not null && ReferenceEquals(((TextBlock)badge.Child).Foreground, _theme.WarningInk) && view.Ceiling!.SelectedItem is ComboBoxItem { Tag: TeamTiers.Yolo } && view.Target.Text == "Grok · YOLO";
            view.Ceiling!.SelectedItem = view.Ceiling.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == TeamTiers.Ask);
            var lowered = !view.Badges.Children.OfType<Border>().Any(item => item.Child is TextBlock { Text: YoloLaunch.Name });
            PressButton(FindNamed<Button>(dialog, "CloseButton")!);
            try { await asked; throw new InvalidOperationException("Deny started a YOLO sub-agent."); }
            catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.Declined) { }
            if (!warned || !lowered) throw new InvalidOperationException($"The question about a YOLO sub-agent was wrong: badge in the warning color at the YOLO ceiling={warned} ({view.Target.Text}), gone at Ask={lowered}.");
            _preferences.TeamSpawnPrompt = SpawnPrompts.Never;
            var started = await spawn("grok-yolo", "Yolo unasked").WaitAsync(TimeSpan.FromSeconds(60));
            var pane = AllPanes.Single(item => TeamIds.Pane(item.Descriptor.Id) == started?["pane"]?.GetValue<string>());
            var marked = await EventuallyAsync(() => pane.YoloBadgeInView) && pane.Descriptor.StartsYolo && !pane.Descriptor.Yolo;
            await close(started);
            if (_spawnQuestion is not null || started?["profile"]?.GetValue<string>() != "grok-yolo" || !marked) throw new InvalidOperationException($"Never at the YOLO level did not start a YOLO sub-agent unasked, with its badge: badge={marked} {started?.ToJsonString()}.");
            // Turned off as the process is about to be made.
            _launchBegins = _ => _preferences.AllowYoloMode = false;
            try { await RefusedAsync("Yolo taken back", TeamRefusal.YoloOff, "A YOLO start under way as YOLO mode was turned off"); }
            finally { _launchBegins = null; }
            if (lead.Reserved != 0 || _pendingSpawns != 0) throw new InvalidOperationException($"A refused YOLO start left something behind: reserved={lead.Reserved} queued={_pendingSpawns}.");
        }
        finally
        {
            SetAllowYoloMode(false);
            (_preferences.TeamSpawnPrompt, _preferences.TeamDefaultCeiling, lead.Conversation) = (asks, ceiling, conversation);
            lead.Spawns.Clear();
            lead.Spawns.AddRange(charged);
            SavePreferences();
        }
    }

    /// <summary>
    /// An ordinary session: New session has no YOLO box while the mode is off, one that is unticked and there for an agent alone while it is on; ticked, the agent gets its switch and the header
    /// its badge. Off again, the session is not resumed, and Start new session here begins an ordinary one. Claude Code is the stand-in that prints what it was started with.
    /// </summary>
    private async Task CheckYoloSessionAsync(string folder)
    {
        var shown = _tabs.SelectedItem;
        var before = _open.Keys.ToHashSet();
        var preferred = _preferences.PreferredAgent;
        static string Squashed(string text) => string.Concat(text.Where(character => !char.IsWhiteSpace(character)));
        async Task<string> ScreenAsync(SessionPane pane)
        {
            await WaitForAsync(async () => pane.Terminal is { } terminal && (await terminal.ReadScreenAsync()).Contains("STAND-IN-CLAUDE", StringComparison.Ordinal));
            return Squashed(await pane.Terminal!.ReadScreenAsync());
        }
        async Task OpenAsync(Func<Task> look)
        {
            var dialog = ShowNewSessionAsync(folder);
            if (!await EventuallyAsync(() => _newSessionTiles is not null && _dialogsOpen == 1)) throw new InvalidOperationException("New session did not open.");
            await look();
            _newSessionDialog?.Hide();
            await dialog;
        }
        void Pick(string id) => _newSessionTiles!.Children.OfType<ToggleButton>().First(tile => (string)tile.Tag == id).IsChecked = true;
        try
        {
            await OpenAsync(() => { Pick("claude"); return _newSessionYolo is null ? Task.CompletedTask : throw new InvalidOperationException("New session offered YOLO while YOLO mode is off."); });
            SetAllowYoloMode(true);
            await OpenAsync(async () =>
            {
                Pick("claude");
                var forAgent = _newSessionYolo is { IsChecked: false, Visibility: Visibility.Visible };
                Pick("shell");
                var forShell = _newSessionYolo?.Visibility == Visibility.Visible;
                Pick("claude");
                if (!forAgent || forShell) throw new InvalidOperationException($"New session's YOLO box was wrong: unticked and there for Claude Code={forAgent}, there for PowerShell={forShell}.");
                _newSessionYolo!.IsChecked = true;
                await _newSessionStart!();
            });
            var made = _open.Values.Where(host => !before.Contains(host.Item)).ToList();
            var pane = made.Count == 1 ? made[0].Panes[0] : throw new InvalidOperationException($"A YOLO session opened {made.Count} tabs.");
            var screen = await ScreenAsync(pane);
            var saved = CurrentLayout().Tabs.SelectMany(tab => tab.Panes).Single(item => item.Id == pane.Descriptor.Id);
            if (Squashed("--permission-mode bypassPermissions") is var flag && !screen.Contains(flag, StringComparison.Ordinal) || !await EventuallyAsync(() => pane.YoloBadgeInView) || !saved.Yolo)
                throw new InvalidOperationException($"A YOLO session was not started, marked and saved so: badge={pane.YoloBadgeInView} saved={saved.Yolo} '{screen}'.");
            await pane.Terminal!.StopAsync();
            SetAllowYoloMode(false);
            var said = "";
            var resumed = await ResumePaneAsync(pane, new("the verification's resume of a YOLO session", DateTimeOffset.UtcNow), failure => said = failure);
            var refused = !resumed && !pane.IsRunning && said == YoloResumeOff && pane.LimitsRefused == YoloResumeOff && pane.YoloBadgeInView && pane.Descriptor.Yolo;
            // On again, the pane no longer says so.
            SetAllowYoloMode(true);
            var cleared = pane.LimitsRefused is null;
            SetAllowYoloMode(false);
            await StartNewHereAsync(pane);
            screen = await ScreenAsync(pane);
            var ordinary = !screen.Contains(flag, StringComparison.Ordinal) && !pane.Descriptor.Yolo && !pane.YoloBadgeInView;
            await pane.Terminal!.StopAsync();
            if (!refused || !cleared || !ordinary) throw new InvalidOperationException($"A YOLO session with YOLO mode off: refused={refused} ('{said}'), cleared={cleared}, a new session here is ordinary={ordinary} '{screen}'.");
        }
        finally
        {
            _newSessionDialog?.Hide();
            SetAllowYoloMode(false);
            foreach (var host in _open.Values.Where(host => !before.Contains(host.Item)).ToList()) await CloseTabAsync(host.Item, decided: true);
            _preferences.PreferredAgent = preferred;
            SavePreferences();
            _tabs.SelectedItem = shown;
        }
    }
}
