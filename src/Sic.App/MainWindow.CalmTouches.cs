using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.State;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

/// <summary>A finished session's one pulse, dots that hold still for whoever wants them to, and the status bar's quiet word that nothing is asked.</summary>
internal sealed partial class MainWindow
{
    /// <summary>For the smoke, which runs whatever Windows is set to: whether Windows' animations count as on; null asks Windows.</summary>
    internal bool? WindowsAnimatesOverride { get; set; }

    /// <summary>Windows' own animation effects (Settings → Accessibility → Visual effects).</summary>
    private bool WindowsAnimates => WindowsAnimatesOverride ?? _windowsSettings.AnimationsEnabled;

    /// <summary>
    /// Pulses the marks of a session whose turn has just ended out of view, once: its tab's and its row's in the sidebar
    /// (<see cref="CompletionPulse"/>). A tab that shows another session's state, one that needs the user, say, is left alone.
    /// </summary>
    private void PulseMarks(TabHost host, SessionPane pane)
    {
        if (!CompletionPulse.Wanted(turnEnded: true, pane.PresenceState, _preferences.Motion, WindowsAnimates)) return;
        foreach (var mark in MarksOf(host, pane)) if (mark.Shown == StatusMark.YourTurn) mark.Pulse();
    }

    /// <summary>The marks a session has now: its tab's, and those of its own rows in the Agent Workspaces panel.</summary>
    private List<StatusMarkView> MarksOf(TabHost host, SessionPane pane) =>
    [
        host.Status,
        .. _workspaceRows.Values.SelectMany(view => view.TabRows.Where(row => !row.Group && ReferenceEquals(row.Host, host)).Select(row => row.Parts.Mark)
            .Concat(view.PaneRows.Where(row => ReferenceEquals(row.Pane, pane)).Select(row => row.Parts.Mark)))
    ];

    /// <summary>Settings → Alerts → Steady dots. Saved and applied at once.</summary>
    internal void SetSteadyDots(bool on)
    {
        _preferences.SteadyDots = on;
        SavePreferences();
        RefreshBlink();
    }

    private void BuildSteadyDotsSetting(StackPanel page)
    {
        var steady = new ToggleSwitch { Header = "Steady dots", IsOn = _preferences.SteadyDots };
        steady.Toggled += (_, _) => { if (steady.IsOn != _preferences.SteadyDots) SetSteadyDots(steady.IsOn); };
        const string says = "The dot of a session that waits, failed or is done holds still instead of blinking";
        var row = WithInfo(steady, "Steady dots", "Stops status dots from blinking when a session waits, fails, or finishes.");
        RegisterSetting(SettingsTabs.Alerts, "Steady dots", row, says, "blink blinking dot still motion animation attention status");
        page.Children.Add(row);
        _steadyDots = steady;
    }

    private ToggleSwitch? _steadyDots;

    /// <summary>What the status bar adds while nothing is asked of the user (<see cref="StatusMarks.CaughtUp"/>); nothing in a narrow window, whose bar has no room to spare.</summary>
    private string CaughtUpWords(int running, IReadOnlyCollection<PaneState> sessions) =>
        !_statusCompact && StatusMarks.CaughtUp(running, sessions) ? " · " + StatusMarks.AllCaughtUp : "";
}
