using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.State;

namespace Sic.App;

/// <summary>
/// YOLO mode: the switch in Settings → SicTeams and Settings → Agents that lets an agent be started with every permission question and its sandbox off
/// (<see cref="YoloLaunch"/>, <see cref="AppPreferences.AllowYoloMode"/>), the warning it is turned on through, and the refusal of a start of one while it is off.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The switch as the two Settings pages show it, kept alike.</summary>
    private readonly List<ToggleSwitch> _yoloSwitches = [];
    private bool _syncingYolo;

    /// <summary>The warning while it is up, for verification.</summary>
    private ContentDialog? _yoloDialog;

    private const string YoloCaption = "Off by default. No prompts, no sandbox.";

    private const string YoloInfo =
        "Adds the YOLO level and profiles for sub-agents, and a YOLO (skip permissions) box in New session, unticked for each session.\n\n" +
        "A YOLO agent runs any command, and changes or deletes any file the account can reach, without asking. Its header says YOLO.\n\n" +
        "Off again\nThe mode goes from YOLO to Ask, and no YOLO agent starts or resumes. One already running keeps its permissions until it is closed.";

    /// <summary>The switch for one of the pages, with its line and (i).</summary>
    private FrameworkElement YoloSwitch(string page)
    {
        var toggle = new ToggleSwitch { Header = YoloLaunch.SettingName, IsOn = _preferences.AllowYoloMode };
        toggle.Toggled += async (_, _) =>
        {
            if (_syncingYolo || toggle.IsOn == _preferences.AllowYoloMode) return;
            var on = toggle.IsOn;
            try { if (!on || await ConfirmYoloAsync()) SetAllowYoloMode(on); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError("YOLO mode was not turned " + (on ? "on" : "off") + ": " + exception.Message); }
            finally { SyncYoloSwitches(); }
        };
        _yoloSwitches.Add(toggle);
        RegisterSetting(page, YoloLaunch.SettingName, toggle, "Agents without prompts or sandboxes, for sub-agents and new sessions",
            "yolo unrestricted dangerous bypass skip permissions sandbox full access never ask");
        return Captioned(toggle, InfoLine(_theme.Caption(YoloCaption), YoloLaunch.SettingName, () => YoloInfo));
    }

    private void SyncYoloSwitches()
    {
        _syncingYolo = true;
        try { foreach (var toggle in _yoloSwitches) if (toggle.IsOn != _preferences.AllowYoloMode) toggle.IsOn = _preferences.AllowYoloMode; }
        finally { _syncingYolo = false; }
    }

    /// <summary>
    /// What YOLO mode does, before it is turned on. Cancel is the default and has the keyboard; only the button that names it turns it on. False too while another dialog is up,
    /// since the window shows one at a time.
    /// </summary>
    private async Task<bool> ConfirmYoloAsync()
    {
        if (_dialogsOpen > 0) return false;
        var content = new StackPanel { Spacing = 12, MaxWidth = 480 };
        var first = Wrapped(_theme.BodyText("YOLO starts agents with their safety prompts and sandboxes off.", 14, 600));
        first.Foreground = _theme.WarningInk;
        content.Children.Add(first);
        foreach (var line in new[]
        {
            "A YOLO agent runs any command, and modifies or deletes any file this account can reach, without asking.",
            "Codex loses its workspace sandbox. In WSL2 it also loses the sandbox that keeps it out of the briefs of other sub-agents.",
            "It applies to sub-agents started at the YOLO level, and to a new session where YOLO is ticked. Every other start keeps its limits.",
            "With Never under Ask before each sub-agent starts and YOLO as the mode, a lead with Direct on starts YOLO sub-agents with no question at all."
        })
            content.Children.Add(Wrapped(_theme.BodyText(line, 13)));
        var dialog = _yoloDialog = Dialog("Allow YOLO (unrestricted) mode?", content, "Turn on YOLO mode");
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.Opened += (_, _) => FindNamed<Button>(dialog, "CloseButton")?.Focus(FocusState.Programmatic);
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        finally { _yoloDialog = null; }
    }

    /// <summary>
    /// Turns YOLO mode on or off. Off, the default ceiling goes from YOLO to Ask in the same moment, which every launch still on its way looks at as its process is made
    /// (<see cref="AppPreferences.AllowYoloMode"/>), and what conversations approved under the YOLO ceiling is taken back.
    /// </summary>
    private void SetAllowYoloMode(bool on)
    {
        _preferences.AllowYoloMode = on;
        if (!on) foreach (var team in _paneTeams.Values) team.Conversation.WithdrawYolo();
        // A session refused while it was off can be resumed: its pane does not go on saying otherwise.
        else foreach (var pane in AllPanes.Where(pane => pane.LimitsRefused is not null && pane.Descriptor.NeedsYolo).ToList()) { pane.LimitsRefused = null; pane.RefreshPreview(); }
        SavePreferences();
        Diagnostics.Log("yolo mode: " + (on ? "on" : "off"));
        SyncYoloSwitches();
        _teamModeChanged?.Invoke();
        RefreshSettingsSummaries();
    }

    /// <summary>
    /// Why a start of <paramref name="pane"/>, its own session's or a sub-agent's, is refused by YOLO mode as it is now; null when it is not. Asked as the start is decided; what counts is the
    /// look on the worker that makes the process (<see cref="BeginPane"/>).
    /// </summary>
    private string? YoloRefusal(SessionPane pane) => pane.Descriptor.NeedsYolo && !_preferences.AllowYoloMode ? YoloResumeOff : null;

    /// <summary>
    /// The last question before the process of <paramref name="pane"/> is made (<see cref="YoloLaunch.Begin"/>), on the worker that makes it: null when it is to be. Once Windows asked to end its session
    /// and the agents were asked to exit, a sub-agent whose record is held then is not started any more; that too is looked at only after <paramref name="checks"/>.
    /// </summary>
    /// <param name="launch">What is to be started. Whether that needs YOLO mode was settled with its arguments; the pane may have been linked to another conversation since, and is not asked.</param>
    /// <param name="off">What it is refused with while YOLO mode is off.</param>
    /// <param name="checks">What may wait, the catalog's answer among it.</param>
    private string? BeginPane(SessionPane pane, Sic.Core.Terminals.TerminalLaunchRequest launch, string off, Func<string?>? checks = null) =>
        YoloLaunch.Begin(_preferences, launch.NeedsYolo, off, checks, () => _teamRecordsFrozen && pane.Descriptor.Team is not null ? QuittingText : null);

    private const string YoloResumeOff = "This session was started in YOLO mode, which is off in Settings → SicTeams. Nothing was started; the pane keeps its session.";
}
