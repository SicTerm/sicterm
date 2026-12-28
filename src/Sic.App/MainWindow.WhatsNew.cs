using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.App.Controls;
using Sic.Core.Appearance;
using Sic.Core.Markdown;
using Sic.Core.Shell;

namespace Sic.App;

/// <summary>
/// What's new (<see cref="WhatsNew"/>): the notes of a downloaded release beside Restart now, from the update's own package; and those of this version, from the file
/// beside SicTerm.exe, once on the first launch after an upgrade and from Settings → Updates at any time. Nothing is fetched for either.
/// </summary>
internal sealed partial class MainWindow
{
    private static string BundledNotes => Path.Combine(AppContext.BaseDirectory, "Assets", "whats-new.md");

    /// <summary>This launch is the first of this version on an install that had another (set as the settings load).</summary>
    private bool _whatsNewDue;
    /// <summary>The dialog while it is up, or about to be.</summary>
    private ContentDialog? _whatsNew;

    /// <summary>Whether the launch may put the dialog up by itself: not over the welcome or a dialog, nor on a launch that was asked for something else.</summary>
    private bool WhatsNewFits => !_options.SmokeTest && !_options.RestoreOnly && _options.Open is null && !WelcomeDue && _welcomeFilm is null && _dialogsOpen == 0 && !_setupGuideOpening && !_closing;

    /// <summary>This version's notes, from the file it came with.</summary>
    private Task<bool> ShowWhatsNewHereAsync(bool atLaunch = false)
    {
        string? notes = null;
        try { notes = File.ReadAllText(BundledNotes); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Diagnostics.Log("what's new: " + exception.Message); }
        return ShowWhatsNewAsync(TeamVersion, notes, atLaunch);
    }

    /// <summary>The notes of the release that is downloaded and waits for a restart.</summary>
    private async Task ShowWhatsNewReadyAsync()
    {
        if (_updates?.Ready is { } ready) await ShowWhatsNewAsync(ready.Version.ToString(), ready.NotesMarkdown, atLaunch: false);
    }

    /// <summary>
    /// The dialog; returns, once it has closed, whether it was up. At a launch it counts as seen when it opens, and says first what the upgrade updated by itself or left to be updated.
    /// </summary>
    private async Task<bool> ShowWhatsNewAsync(string version, string? notes, bool atLaunch)
    {
        if (_dialogsOpen > 0 || _whatsNew is not null || _closing) return false;
        var stack = new StackPanel { Spacing = 14, Margin = new Thickness(0, 0, 16, 0) };
        // As the dialog's buttons lead elsewhere, it closes first.
        void Leave(Action then) { _whatsNew?.Hide(); then(); }
        if (_upgradeGate is { } gate && (atLaunch || version == TeamVersion))
        {
            foreach (var action in gate.Left) stack.Children.Add(BuildUpgradeCallout(action.Id, () => Leave(() => OpenSettings(SettingsTabs.Teams))));
            foreach (var line in gate.UpdatedByThemselves)
            {
                var updated = _theme.BodyText(line);
                updated.TextWrapping = TextWrapping.Wrap; updated.TextTrimming = TextTrimming.None; updated.Foreground = _theme.SuccessInk;
                stack.Children.Add(updated);
            }
        }
        var view = new MarkdownView(SafeMarkdown.Parse(notes), _theme);
        if (view.Root.Children.Count > 0) stack.Children.Add(view.Root);
        else stack.Children.Add(_theme.BodyText("The notes of this release are on GitHub."));
        if (view.Root.Children.Count > 0 && !view.Whole) stack.Children.Add(_theme.Tertiary("The rest is on GitHub."));
        stack.Children.Add(new HyperlinkButton { Content = "Release on GitHub", NavigateUri = new Uri(WhatsNew.ReleasePage(Updates.Repository, version)), Padding = new Thickness(0), MinHeight = 0 }.Sized(13));
        // One row that takes what height is left, so the notes scroll in a short window (as the keyboard reference's do).
        var content = new Grid { MinWidth = 440 };
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var dialog = Dialog(WhatsNew.Title(version), content, "");
        dialog.CloseButtonText = "Close";
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.Resources["ContentDialogMaxWidth"] = 680.0;
        AutomationProperties.SetName(dialog, WhatsNew.Title(version));
        var opened = false;
        dialog.Opened += (_, _) =>
        {
            opened = true;
            if (!atLaunch) return;
            _whatsNewDue = false;
            WhatsNew.Shown(_preferences, TeamVersion);
            SavePreferences();
        };
        _whatsNew = dialog;
        // Refused when another dialog was asked for in the same moment and has not opened yet: at a launch, the next one shows it.
        try { await dialog.ShowAsync(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("what's new did not open: " + exception.Message); }
        finally { _whatsNew = null; }
        return opened;
    }
}
