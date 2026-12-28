using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Appearance;
using Sic.Core.Shell;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// The launch's part of an upgrade (<see cref="UpgradeGate"/>): what it left out of date, Antigravity's plugin first of all, is updated before Resume all on launch starts a
/// session; what could not be is offered in What's new, or in a notice where that does not come up, and the saved sessions then wait for the user.
/// </summary>
internal sealed partial class MainWindow
{
    private UpgradeGate? _upgradeGate;
    /// <summary>Resume all on launch had sessions to start when the gate held it.</summary>
    private bool _resumeHeld;
    private int _upgradeNoticeGeneration = -1;
    /// <summary>The notice was pushed aside by another, and comes back when that one goes.</summary>
    private bool _upgradeNoticeDue;

    private bool UpgradeNoticeShown => _notice.IsOpen && _noticeGeneration == _upgradeNoticeGeneration;

    /// <summary>
    /// Updates what is to be, resumes the saved sessions or holds them, and then shows What's new when this launch is to. A launch with nothing to update resumes at once. The window is
    /// in use meanwhile: what the user starts in it starts, but for Antigravity's, which wait for the plugin (<see cref="AgyStartTurnAsync"/>).
    /// </summary>
    private async Task StartRestoredSessionsAsync()
    {
        try
        {
            var checking = _options.SmokeTest || _options.RestoreOnly || _options.Measure is not null || _options.WslCheck is not null;
            // The plugin is looked at only where it could be this launch's to update.
            var facts = new UpgradeFacts(checking, _options.Isolated, _preferences.AllowAgentTeams, !checking && !_options.Isolated && _preferences.AllowAgentTeams && AgyPluginActionable, AgyPluginState.Absent, AgyPluginEnablement.Unknown);
            if (facts.AgyPluginActionable) facts = facts with { AgyPlugin = AgyPluginHere, AgyPluginEnablement = AgyPlugin.Enablement(UserProfile) };
            var gate = _upgradeGate = new(UpgradeGate.Detect(facts));
            if (gate.Actions.Count == 0) ResumeRestoredSessions();
            else
            {
                // As the launch left them: by the end of the wait there may be others.
                var restored = RestoredPanes();
                if (gate.Actions.Where(action => action.State == UpgradeActionState.Pending).Select(action => action.Name).ToList() is { Count: > 0 } pending)
                    NotifyBriefly("Updating " + string.Join(", ", pending), restored.Count > 0 ? "The saved sessions resume once it is done." : "");
                // Whatever the update does, the rest of the launch goes on first, the welcome among it, which a notice then waits for.
                await Task.Yield();
                await gate.RunAsync(_ => !AntigravityRuns, RunUpgradeActionAsync);
                if (_closing) return;
                _resumeHeld = gate.Paused && StillWaiting(restored).Count > 0;
                foreach (var action in gate.Actions) Diagnostics.Log("upgrade: " + action.Id + " " + action.State + (action.InUse ? ", in use" : action.Unsure ? ", its settings not readable" : "") + (_resumeHeld ? "; resume on launch held" : ""));
                if (gate.MayResume) _ = ResumeRestoredSessionsAsync(restored);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Diagnostics.Log("upgrade: " + exception);
            if (!_closing) ShowError(exception.Message);
        }
        await ShowUpgradeAsync();
    }

    /// <summary>What's new when it is due and fits; and what is still left of the upgrade, as a notice, where that did not come up or left it so.</summary>
    private async Task ShowUpgradeAsync()
    {
        try
        {
            if (_whatsNewDue && WhatsNewFits) await ShowWhatsNewHereAsync(atLaunch: true);
            ShowUpgradeNotice();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("upgrade: " + exception); }
    }

    /// <summary>A session of Antigravity's runs in a pane, which has the plugin's files open.</summary>
    private bool AntigravityRuns => AllPanes.Any(pane => pane.IsRunning && ToolOfAgent(pane.Descriptor.AgentId) == "agy");

    private async Task<UpgradeOutcome> RunUpgradeActionAsync(UpgradeAction action)
    {
        if (action.Id != UpgradeAction.AgyPlugin || await ChangeAgyPluginAsync(installing: true) is not { } run) return UpgradeOutcome.Failed;
        if (run.Problem is { } problem) Diagnostics.Log("upgrade: " + action.Id + ": " + problem);
        return run.Problem is null ? UpgradeOutcome.Updated : run.InUse ? UpgradeOutcome.InUse : UpgradeOutcome.Failed;
    }

    /// <summary>The update's button, in the notice or in What's new. Nothing is resumed after it: that is the user's to do.</summary>
    private async Task<UpgradeOutcome?> UpdateFromClickAsync(string id) => _upgradeGate is { } gate && !_closing ? await gate.ClickAsync(id, RunUpgradeActionAsync) : null;

    /// <summary>What is left of the upgrade, one at a time, until it is updated or its X is clicked.</summary>
    private void ShowUpgradeNotice()
    {
        // Under the welcome it would not be seen, and stays due until that closes (CloseWelcome).
        if (_welcomeFilm is not null) { _upgradeNoticeDue = _upgradeGate?.Left.Count > 0; return; }
        _upgradeNoticeDue = false;
        if (_closing || _upgradeGate?.Left.FirstOrDefault() is not { } action) return;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 12) };
        var update = Theme.TextButton(action.ButtonText);
        update.Click += async (_, _) =>
        {
            update.IsEnabled = false;
            update.Content = "Updating…";
            var generation = _noticeGeneration;
            var outcome = await UpdateFromClickAsync(action.Id);
            if (_closing) return;
            if (outcome == UpgradeOutcome.Updated) ShowUpgradeDone(action);
            // Another notice since is left up; this one comes back after it.
            else if (generation == _noticeGeneration) ShowUpgradeNotice();
        };
        var settings = new HyperlinkButton { Content = "Settings → SicTeams" };
        settings.Click += (_, _) => OpenSettings(SettingsTabs.Teams);
        buttons.Children.Add(update); buttons.Children.Add(settings);
        ShowNotice(InfoBarSeverity.Warning, UpgradeGate.LeftTitle(action), UpgradeGate.LeftMessage(action, _resumeHeld), null, brief: false, content: buttons);
        _upgradeNoticeGeneration = _noticeGeneration;
        // Where it took its own place, it was not pushed aside.
        _upgradeNoticeDue = false;
    }

    /// <summary>A click updated it. The notice stays, with Resume all where the launch held the sessions back.</summary>
    private void ShowUpgradeDone(UpgradeAction action)
    {
        Button? resume = null;
        if (_resumeHeld)
        {
            resume = Theme.TextButton("Resume all", "F5");
            resume.Click += async (_, _) => await ResumeAllFromUserAsync(new("Resume all on the plugin update's notice", DateTimeOffset.UtcNow));
        }
        ShowNotice(InfoBarSeverity.Success, UpgradeGate.ClickedTitle(action), UpgradeGate.ClickedMessage(_resumeHeld), resume, brief: false);
        // What else is left comes up after it.
        _upgradeNoticeDue = _upgradeGate?.Left.Count > 0;
    }

    /// <summary>The plugin was updated by its own button in Settings or the setup guide: the upgrade has nothing left of it.</summary>
    private void NoteAgyPluginInstalled()
    {
        _upgradeGate?.UpdatedElsewhere(UpgradeAction.AgyPlugin);
        _upgradeNoticeDue = false;
    }

    /// <summary>What is left, inside What's new: why, its button, and the way to its settings. Once updated it says so in the same place.</summary>
    private Border BuildUpgradeCallout(string id, Action toSettings)
    {
        var title = _theme.Heading("");
        var message = _theme.BodyText("", 13);
        message.TextWrapping = title.TextWrapping = TextWrapping.Wrap; message.TextTrimming = title.TextTrimming = TextTrimming.None;
        var update = Theme.TextButton("");
        var settings = new HyperlinkButton { Content = "Settings → SicTeams" };
        settings.Click += (_, _) => toSettings();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(update); buttons.Children.Add(settings);
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(title); stack.Children.Add(message); stack.Children.Add(buttons);
        var callout = new Border { Child = stack, Background = _theme.Layer, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10, 12, 12) };
        // Said by a screen reader as it changes.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        void Show()
        {
            if (_upgradeGate!.Actions.First(item => item.Id == id) is var action && action.State == UpgradeActionState.Updated)
            {
                (title.Text, message.Text) = (UpgradeGate.ClickedTitle(action), UpgradeGate.ClickedMessage(_resumeHeld));
                buttons.Visibility = Visibility.Collapsed;
                callout.BorderBrush = _theme.Success;
                return;
            }
            var running = action.State == UpgradeActionState.Running;
            (title.Text, message.Text) = (UpgradeGate.LeftTitle(action), UpgradeGate.LeftMessage(action, _resumeHeld));
            (update.Content, update.IsEnabled) = (running ? "Updating…" : action.ButtonText, !running);
            callout.BorderBrush = _theme.Warning;
        }
        update.Click += async (_, _) =>
        {
            var run = UpdateFromClickAsync(id);
            Show();
            await run;
            if (!_closing) Show();
        };
        Show();
        return callout;
    }
}
