using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// Settings → SicTeams → View copies: the git worktrees SicTerm has made on this PC (<see cref="WorktreeInventory"/>), each with where it is, its
/// changed files, its commits since it was made and whether a pane is open in it. They are there to be looked at, and opened in File Explorer or a terminal.
/// Worktrees in WSL distributions are not listed.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>How many worktrees git is asked about at once.</summary>
    private static readonly int WorktreesAtOnce = Math.Clamp(Environment.ProcessorCount - 2, 3, 6);

    /// <summary>The folders this PC's worktrees may be in, by the settings as they are now. Asked for on the window's thread.</summary>
    private WorktreeFolders CopiesFolders => CopiesFolder.All(_preferences, LocalHostRuntime.Instance.TempFolder);

    /// <summary>The dialog while it is up.</summary>
    private ContentDialog? _worktreesDialog;

    /// <summary>Which of them a start or a removal has now: a sub-agent's launch and its close both ask here.</summary>
    private readonly WorktreeClaims _worktreeClaims = new();
    private const string WorktreeTaken = "a sub-agent is starting in it, or it is being removed already.";

    /// <summary>Why a pane does not start in its folder: it is in a worktree that is being removed.</summary>
    private string? WorktreeGoing(SavedPane pane) =>
        _worktreeClaims.IsBeingRemoved(pane, there => WslHostOf(there)?.Installation.User) ? "The worktree it is in is being removed: " + pane.WorkingDirectory : null;

    /// <summary>Waits until a dialog that was just closed is counted so; whether another may open.</summary>
    private async Task<bool> DialogsGoneAsync()
    {
        for (var wait = 0; _dialogsOpen > 0 && wait < 20; wait++) await Task.Delay(50);
        return _dialogsOpen == 0 && !_closing;
    }

    private async Task ShowWorktreesAsync()
    {
        if (_dialogsOpen > 0 || _worktreesDialog is not null) return;
        var rows = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 16, 0) };
        var summary = Wrapped(_theme.Caption(""));
        var said = Wrapped(_theme.Caption(""));
        said.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(said, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        void Say(string? words) { said.Text = words ?? ""; said.Visibility = words is null ? Visibility.Collapsed : Visibility.Visible; }
        var refresh = CompactButton("Refresh", "List the copies and ask git about each again");

        // As in the keyboard reference: the last row takes what height is left, and the list scrolls in it.
        var content = new Grid { RowSpacing = 10, MinWidth = 400 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var row = 0; row < 3; row++) content.RowDefinitions.Add(new RowDefinition { Height = row == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        content.Children.Add(summary);
        Grid.SetColumn(refresh, 1); content.Children.Add(refresh);
        Grid.SetRow(said, 1); Grid.SetColumnSpan(said, 2); content.Children.Add(said);
        var scroll = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2); Grid.SetColumnSpan(scroll, 2); content.Children.Add(scroll);

        var dialog = Dialog(CopiesFolder.View, content, "");
        dialog.CloseButtonText = "Close";
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.Resources["ContentDialogMaxWidth"] = 760.0;

        string? terminal = null;
        CancellationTokenSource? asking = null;
        // Cancelling ends the git that runs, which is not the window's thread's to wait for.
        void StopAsking() { var last = asking; asking = null; if (last is not null) _ = last.CancelAsync(); }

        async Task LoadAsync()
        {
            StopAsking();
            var mine = asking = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            // An answer to an earlier Refresh, or after the dialog closed, is not shown.
            bool Current() => ReferenceEquals(asking, mine);
            var (data, folders, stop) = (_options.DataDirectory, CopiesFolders, mine.Token);
            // Asked for on this thread. Where the panes' folders lead is looked at for every copy, which is not this thread's to wait for.
            (IReadOnlyList<SavedPane>, Func<HostTarget, WslCapabilities?>) PanesNow()
            {
                var panes = AllPanes.Select(pane => pane.Descriptor).DistinctBy(pane => (pane.Host, pane.WorkingDirectory)).ToList();
                var hosts = panes.Select(pane => pane.Host).OfType<HostTarget>().Distinct().ToDictionary(host => host, host => WslHostOf(host)?.Installation.User);
                return (panes, hosts.GetValueOrDefault);
            }
            try
            {
                Say(null);
                summary.Text = "Reading the copies…";
                var (listing, open) = await WorktreeInventory.ListAsync(data, folders, PanesNow, stop);
                if (!Current()) return;
                rows.Children.Clear();
                var waiting = new List<(WorktreeEntry Entry, Action<WorktreeStatus> Show)>();
                foreach (var entry in listing.Entries)
                {
                    var (row, show) = WorktreeRow(entry, open.Contains(entry), OpenAsync);
                    rows.Children.Add(row);
                    if (entry.IsVerified) waiting.Add((entry, show));
                }
                var counted = WorktreeInventory.CountWords(listing.Entries);
                summary.Text = string.Join(" ", listing.Notes.Prepend(waiting.Count > 0 ? counted + " Checking…" : counted));
                using var places = new SemaphoreSlim(WorktreesAtOnce);
                await Task.WhenAll(waiting.Select(async item =>
                {
                    await places.WaitAsync(stop);
                    try
                    {
                        var status = await Task.Run(() => WorktreeInventory.Probe(item.Entry, data, folders, stop), stop);
                        if (Current()) item.Show(status);
                    }
                    finally { places.Release(); }
                }));
                if (Current()) summary.Text = string.Join(" ", listing.Notes.Prepend(counted));
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Diagnostics.Log("worktrees: the list failed: " + exception.Message);
                if (Current()) { summary.Text = ""; Say("The copies could not be listed: " + exception.Message); }
            }
            // One that was stopped is left to its cancelling, which may still be going on.
            if (Current()) { asking = null; mine.Dispose(); }
        }

        // The folder is looked at anew at each click: it may have been replaced since it was listed.
        var clicks = new CopyClicks((path, forShell) =>
        {
            var (data, folders) = (_options.DataDirectory, CopiesFolders);
            return Task.Run(() => WorktreeInventory.OpenProblem(path, data, folders, forShell));
        });
        async Task OpenAsync(string path, bool forShell)
        {
            var (counts, problem) = await clicks.ClickAsync(path, forShell);
            if (!counts) return;
            Say(problem is null ? null : "Not opened: " + problem);
            if (problem is not null) return;
            // With no other wait, in which a later click could come.
            if (!forShell) { StartExplorer(path); return; }
            terminal = path;
            dialog.Hide();
        }

        refresh.Click += async (_, _) => await LoadAsync();
        _worktreesDialog = dialog;
        // As it begins to close, by Close, Escape or Hide: an answer that comes while it goes out of sight opens nothing.
        dialog.Closing += (_, _) => clicks.End();
        dialog.Closed += (_, _) => { _worktreesDialog = null; StopAsking(); };
        var loading = LoadAsync();
        // Refused when another dialog was asked for in the same moment and has not opened yet.
        try { await dialog.ShowAsync(); }
        catch (Exception) { _worktreesDialog = null; clicks.End(); StopAsking(); return; }
        await loading;
        if (terminal is not { } folder) return;
        // This dialog's own close is counted before the next one opens.
        if (!await DialogsGoneAsync()) return;
        try
        {
            var offer = await OfferFolderAsync(folder);
            if (offer == FolderOffer.Cancel) return;
            var (data, folders) = (_options.DataDirectory, CopiesFolders);
            // The question may have been up for long.
            if (await Task.Run(() => WorktreeInventory.OpenProblem(folder, data, folders, forShell: true)) is { } since) { ShowError("The terminal was not opened: " + since); return; }
            await StartNewAsync("shell", folder, scratch: offer == FolderOffer.Scratch);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }

    /// <summary>One worktree's row, and what puts git's answer in it.</summary>
    private (FrameworkElement Row, Action<WorktreeStatus> Show) WorktreeRow(WorktreeEntry entry, bool open, Func<string, bool, Task> openIn)
    {
        var repository = entry.Repository ?? "Repository unknown";
        var name = repository + " · " + (entry.Record is { Role.Length: > 0 } saved ? saved.Role : "role unknown");
        var lines = new StackPanel { Spacing = 2 };
        var heading = _theme.BodyText(name, 13, 600);
        var branch = Wrapped(_theme.MonoText(WorktreeInventory.BranchWords(entry, null)));
        // A folder without a record is dated by itself, and says so.
        var age = entry.Record is { } record ? "made " + Paths.RelativeTime(record.CreatedAt) : entry.FolderMade is { } made ? "folder dated " + Paths.RelativeTime(made) : "age unknown";
        lines.Children.Add(heading);
        lines.Children.Add(branch);
        lines.Children.Add(Wrapped(_theme.Caption(string.Join(" · ", WorktreeInventory.LocationWords(entry.Location), age, open ? "open in SicTerm" : "not open"))));
        var changes = Wrapped(_theme.Caption(entry.IsVerified ? "Checking…" : ""));
        var commits = Wrapped(_theme.Caption(""));
        var note = Wrapped(_theme.Tertiary(entry.Note ?? ""));
        foreach (var line in new[] { changes, commits, note }) { line.Visibility = line.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed; lines.Children.Add(line); }
        ToolTipService.SetToolTip(lines, entry.Path);

        var buttons = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        void Add(string words, string about, Func<Task> act)
        {
            var button = CompactButton(words, entry.Path);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetName(button, about + " " + name);
            button.Click += async (_, _) => await act();
            buttons.Children.Add(button);
        }
        Add("Open in Explorer", "Open in File Explorer:", () => openIn(entry.Path, false));
        if (entry.IsVerified) Add("Open terminal", "Open a terminal in", () => openIn(entry.Path, true));

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(lines);
        Grid.SetColumn(buttons, 1); grid.Children.Add(buttons);
        var card = new Border { Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 8, 12, 10), Child = grid };
        AutomationProperties.SetName(card, name + ", " + entry.Path);
        return (card, Show);

        void Show(WorktreeStatus status)
        {
            // Where it is on another branch than the one it was made with, that is said beside the commits.
            branch.Text = WorktreeInventory.BranchWords(entry, status);
            changes.Text = WorktreeInventory.ChangesWords(status);
            commits.Text = WorktreeInventory.CommitsWords(entry, status);
            note.Text = string.Join(" ", new[] { entry.Note, status.Problem, status.NotCompared }.OfType<string>());
            foreach (var line in new[] { changes, commits, note }) line.Visibility = line.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
