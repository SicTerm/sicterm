using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

/// <summary>
/// Settings → Updates and the checks behind it (<see cref="Updates"/>): a quiet check a little after launch and every six hours
/// while SIC runs, a held notice once a newer release has downloaded, Restart now and What's new (MainWindow.WhatsNew.cs), and the hand-off to Velopack's updater as
/// SIC quits, after its agents have been dealt with.
/// </summary>
internal sealed partial class MainWindow
{
    private static readonly TimeSpan FirstUpdateCheck = TimeSpan.FromSeconds(20), UpdateCheckInterval = TimeSpan.FromHours(6);
    private Updates? _updates;
    private TextBlock _updateStatus = null!;
    private Button _checkUpdates = null!, _restartToUpdate = null!, _whatsNewReady = null!, _whatsNewHere = null!;
    private StackPanel _readyButtons = null!;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _updateTimer;
    private bool _checkingUpdates, _restartAfterUpdate;
    private string? _updateProblem;
    private DateTimeOffset? _updatesCheckedAt;

    private void CreateUpdates()
    {
        try { _updates = new Updates(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { _updateProblem = exception.Message; }
    }

    /// <summary>Starts the quiet checks: one a little after launch, then every six hours. Only an installed copy checks.</summary>
    private void StartUpdateChecks()
    {
        if (_options.SmokeTest || _updates is not { UpdatesItself: true }) return;
        _updateTimer = DispatcherQueue.CreateTimer();
        _updateTimer.Interval = UpdateCheckInterval;
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync(quiet: true);
        _updateTimer.Start();
        _ = FirstCheckAsync();
        async Task FirstCheckAsync()
        {
            try { await Task.Delay(FirstUpdateCheck, _lifetime.Token); }
            catch (OperationCanceledException) { return; }
            await CheckForUpdatesAsync(quiet: true);
        }
    }

    /// <summary>
    /// Checks for a newer release and downloads it. A new release is announced once; a quiet check says nothing when it finds
    /// nothing or fails, since the next one tries again. Settings shows the outcome either way.
    /// </summary>
    internal async Task CheckForUpdatesAsync(bool quiet)
    {
        if (_updates is not { UpdatesItself: true } updates || _checkingUpdates || _closing) return;
        _checkingUpdates = true; _updateProblem = null;
        RefreshUpdateState("Checking for updates…");
        try
        {
            var before = updates.Ready?.Version;
            var version = await updates.CheckAsync(_lifetime.Token);
            _updatesCheckedAt = DateTimeOffset.Now;
            if (version is not null && updates.Ready?.Version != before) AnnounceUpdate(version);
            else if (version is null && !quiet) NotifyBriefly("SicTerm is up to date", "Version " + updates.Version + " is the newest release.");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _updateProblem = Updates.Describe(exception);
            if (!quiet) Notify(InfoBarSeverity.Warning, "Updates", _updateProblem);
        }
        finally { _checkingUpdates = false; RefreshUpdateState(); }
    }

    private void AnnounceUpdate(string version)
    {
        var restart = Theme.TextButton("Restart now", "Quit SicTerm and start version " + version);
        restart.Click += async (_, _) => await RestartToUpdateAsync();
        var news = Theme.TextButton("What's new", "What changed in version " + version);
        news.Click += async (_, _) => await ShowWhatsNewReadyAsync();
        // Two buttons, where a notice has room for one of its own.
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 12) };
        buttons.Children.Add(restart); buttons.Children.Add(news);
        ShowNotice(InfoBarSeverity.Informational, "Update ready", "SicTerm " + version + " is downloaded and installs when SicTerm quits.", null, brief: false, content: buttons);
    }

    /// <summary>Quits as Quit does, asking about running agents as usual, and starts the new version once it is applied.</summary>
    internal async Task RestartToUpdateAsync()
    {
        if (_updates?.Ready is null) return;
        _restartAfterUpdate = true;
        await CloseAsync();
        if (!_closing) _restartAfterUpdate = false;
    }

    /// <summary>As SIC quits: a downloaded release goes to the updater, which applies it once this process has exited.</summary>
    private void ApplyUpdateOnQuit()
    {
        try { _updates?.ApplyOnExit(_restartAfterUpdate); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { /* The next launch applies it instead. */ }
    }

    private void AddUpdatesSettings(StackPanel stack)
    {
        stack.Children.Add(Section("Updates"));
        _updateStatus = _theme.Tertiary("");
        stack.Children.Add(InfoLine(_updateStatus, "Updates", UpdateDetails));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _checkUpdates = Theme.IconTextButton("", "Check for updates");
        _checkUpdates.Click += async (_, _) => await CheckForUpdatesAsync(quiet: false);
        _restartToUpdate = Theme.TextButton("Restart to update", "Quit SicTerm and start the downloaded version");
        _restartToUpdate.Click += async (_, _) => await RestartToUpdateAsync();
        _whatsNewHere = Theme.TextButton("What's new", "What changed in version " + TeamVersion);
        _whatsNewHere.Click += async (_, _) => await ShowWhatsNewHereAsync();
        buttons.Children.Add(_checkUpdates); buttons.Children.Add(_whatsNewHere);
        // A line of their own for a downloaded release: the panel is too narrow for all of them on one.
        _whatsNewReady = Theme.TextButton("What's new");
        _whatsNewReady.Click += async (_, _) => await ShowWhatsNewReadyAsync();
        _readyButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _readyButtons.Children.Add(_restartToUpdate); _readyButtons.Children.Add(_whatsNewReady);
        stack.Children.Add(buttons); stack.Children.Add(_readyButtons);
        RefreshUpdateState();
    }

    private void RefreshUpdateState(string? busy = null)
    {
        if (_updateStatus is null) return;
        _checkUpdates.IsEnabled = _updates is { UpdatesItself: true } && !_checkingUpdates;
        _restartToUpdate.Visibility = _readyButtons.Visibility = _updates?.Ready is null ? Visibility.Collapsed : Visibility.Visible;
        if (_updates?.Ready is { } release) _whatsNewReady.Content = "What's new in " + release.Version;
        _updateStatus.Text = busy ?? UpdateStatusText();
    }

    private string UpdateStatusText()
    {
        if (_updates is null) return "Updates are unavailable: " + _updateProblem;
        if (!_updates.IsInstalled) return "This copy is not installed.";
        var text = "Version " + _updates.Version + ".";
        if (_updates.IsManaged) return text + " Installed for every user of this PC.";
        if (_updates.Ready is { } ready) return text + " Version " + ready.Version + " is downloaded and installs when SicTerm quits.";
        if (_updateProblem is not null) return text + " " + _updateProblem;
        if (_updatesCheckedAt is { } at) return text + " Up to date as of " + at.ToString("t") + ".";
        return text + " Updates come from " + UpdateOrigin + ".";
    }

    private static string UpdateOrigin => Updates.Origin == Updates.Repository ? "GitHub" : Updates.Origin;

    /// <summary>The update line's (i): where this copy runs from and what updates it. What a check finds stays on the line itself.</summary>
    private string UpdateDetails() => _updates switch
    {
        null => "SicTerm's releases are on GitHub. This copy cannot look for them, for the reason on the line.",
        { IsInstalled: false } => "This copy does not update itself. Copies installed with SicTerm's Setup update themselves.\n\nRuns from\n" + AppContext.BaseDirectory.TrimEnd('\\'),
        { IsManaged: true } => "This copy does not update itself. A newer SicTerm MSI installed on the PC updates it.\n\nInstalled in\n" + Updates.InstallRoot.TrimEnd('\\'),
        _ => "Updates come from " + UpdateOrigin + ". SicTerm checks shortly after it starts and every " + UpdateCheckInterval.TotalHours.ToString("0") + " hours. A newer release downloads in the background and installs when SicTerm quits."
    };
}
