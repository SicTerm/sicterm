using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// Settings → SicTeams → Manage copies: the git worktrees SicTerm has made on this PC (<see cref="WorktreeInventory"/>), each with where it is, its
/// changed files, its commits since it was made and whether a pane is open in it. A worktree can be opened in File Explorer or a terminal, and
/// one that is known to be SicTerm's own, in every way <see cref="WorktreeCleanup"/> asks for, can be removed; any other says why it cannot.
/// Worktrees in WSL distributions are not listed.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>How many worktrees git is asked about at once.</summary>
    private const int WorktreesAtOnce = 3;

    /// <summary>The folders this PC's worktrees may be in, by the settings as they are now. Asked for on the window's thread.</summary>
    private WorktreeFolders CopiesFolders => CopiesFolder.All(_preferences, LocalHostRuntime.Instance.TempFolder);

    /// <summary>The dialog while it is up.</summary>
    private ContentDialog? _worktreesDialog;

    /// <summary>Which of them a start or a removal has now: a sub-agent's launch, its close and the user's own removal all ask here.</summary>
    private readonly WorktreeClaims _worktreeClaims = new();
    private const string WorktreeTaken = "a sub-agent is starting in it, or it is being removed already.";

    /// <summary>Why a pane does not start in its folder: it is in a worktree that is being removed.</summary>
    private string? WorktreeGoing(SavedPane pane) =>
        _worktreeClaims.IsBeingRemoved(pane, there => WslHostOf(there)?.Installation.User) ? "The worktree it is in is being removed: " + pane.WorkingDirectory : null;

    /// <summary>Whether any pane is open in a worktree of this PC's, or in a folder of it, one of a distribution's by its mounted drives included.</summary>
    private bool IsWorktreeOpen(WorktreeEntry entry) =>
        WorktreeInventory.IsOpenIn(entry, AllPanes.Select(pane => pane.Descriptor), there => WslHostOf(there)?.Installation.User);

    /// <summary>The same, asked from another thread. Without an answer, as while SicTerm closes, it counts as open.</summary>
    private bool IsWorktreeOpenAsked(WorktreeEntry entry)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = DispatcherQueue.TryEnqueue(() =>
        {
            try { answer.TrySetResult(_closing || _exitDecided || IsWorktreeOpen(entry)); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { answer.TrySetResult(true); }
        });
        return !asked || !answer.Task.Wait(TimeSpan.FromSeconds(10)) || answer.Task.Result;
    }

    /// <summary>Removes a worktree as the user asked. It is claimed until git has ended, so that no pane starts in it meanwhile.</summary>
    private async Task<string> RemoveWorktreeAsync(WorktreeRemoval asked)
    {
        using var claim = _worktreeClaims.Remove(asked.Entry.Path);
        if (claim is null) return TeamWorktrees.KeptPrefix + WorktreeTaken;
        var (data, folders, stop) = (_options.DataDirectory, CopiesFolders, _lifetime.Token);
        var result = await Task.Run(() => WorktreeCleanup.Remove(asked, data, folders, () => IsWorktreeOpenAsked(asked.Entry), stop));
        Diagnostics.Log($"worktrees: {asked.Action} of {asked.Entry.Record?.Branch}: {TeamWorktrees.LogWords(result.Reason)}");
        return result.Reason;
    }

    /// <summary>Asks for the name of the worktree's branch before it is removed with its changes; null when the user did not go on.</summary>
    private async Task<WorktreeRemoval?> ConfirmForceRemoveAsync(WorktreeRemoval asked)
    {
        if (asked.Entry.Record is not { } record) return null;
        var content = new StackPanel { Spacing = 10, MinWidth = 400 };
        content.Children.Add(Wrapped(_theme.BodyText("This worktree has changes or commits of its own. Removing it cannot be undone.", 14)));
        var path = Wrapped(_theme.MonoText(asked.Entry.Path));
        path.IsTextSelectionEnabled = true;
        content.Children.Add(path);
        foreach (var words in WorktreeCleanup.ForceWords(asked)) content.Children.Add(Wrapped(_theme.BodyText(words, 13)));
        content.Children.Add(Wrapped(_theme.Caption("To go on, type the name of its branch:")));
        var branch = Wrapped(_theme.MonoText(record.Branch));
        branch.IsTextSelectionEnabled = true;
        content.Children.Add(branch);
        var typed = new TextBox { FontFamily = Theme.Mono, IsSpellCheckEnabled = false };
        AutomationProperties.SetName(typed, "The branch's name, " + record.Branch);
        content.Children.Add(typed);
        var dialog = Dialog("Force remove worktree?", content, "Force Remove");
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.IsPrimaryButtonEnabled = false;
        dialog.Resources["ContentDialogMaxWidth"] = 760.0;
        typed.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = WorktreeCleanup.IsConfirmed(asked.Entry, typed.Text);
        return await dialog.ShowAsync() == ContentDialogResult.Primary && WorktreeCleanup.IsConfirmed(asked.Entry, typed.Text) ? asked with { Typed = typed.Text } : null;
    }

    /// <summary>Waits until a dialog that was just closed is counted so; whether another may open.</summary>
    private async Task<bool> DialogsGoneAsync()
    {
        for (var wait = 0; _dialogsOpen > 0 && wait < 20; wait++) await Task.Delay(50);
        return _dialogsOpen == 0 && !_closing;
    }

    /// <param name="confirmed">A forced removal the user has just confirmed in a dialog of its own, done as the list opens again.</param>
    private async Task ShowWorktreesAsync(WorktreeRemoval? confirmed = null)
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

        var dialog = Dialog(CopiesFolder.Manage, content, "");
        dialog.CloseButtonText = "Close";
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.Resources["ContentDialogMaxWidth"] = 760.0;

        string? terminal = null;
        WorktreeRemoval? toConfirm = null;
        CancellationTokenSource? asking = null;
        // Cancelling ends the git that runs, which is not the window's thread's to wait for.
        void StopAsking() { var last = asking; asking = null; if (last is not null) _ = last.CancelAsync(); }

        // The words of what was done before stay above the new list.
        async Task LoadAsync(string? done = null)
        {
            StopAsking();
            var mine = asking = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            // An answer to an earlier Refresh, or after the dialog closed, is not shown.
            bool Current() => ReferenceEquals(asking, mine);
            var (data, folders, stop) = (_options.DataDirectory, CopiesFolders, mine.Token);
            try
            {
                Say(done);
                summary.Text = "Reading the copies…";
                var listing = await Task.Run(() => WorktreeInventory.List(data, folders, stop), stop);
                if (!Current()) return;
                rows.Children.Clear();
                var waiting = new List<(WorktreeEntry Entry, Action<WorktreeLook> Show)>();
                foreach (var entry in listing.Entries)
                {
                    var (row, show) = WorktreeRow(entry, OpenFolderAsync, OpenTerminalAsync, RemoveAsync, ForgetAsync);
                    rows.Children.Add(row);
                    if (entry.IsVerified) waiting.Add((entry, show));
                }
                var counted = listing.Entries.Count switch { 0 => "No copies on this PC.", 1 => "1 copy on this PC.", var count => count + " copies on this PC." };
                summary.Text = string.Join(" ", listing.Notes.Prepend(waiting.Count > 0 ? counted + " Checking…" : counted));
                using var places = new SemaphoreSlim(WorktreesAtOnce);
                await Task.WhenAll(waiting.Select(async item =>
                {
                    await places.WaitAsync(stop);
                    try
                    {
                        var look = await Task.Run(() => WorktreeInventory.Look(item.Entry, data, folders, stop), stop);
                        if (Current()) item.Show(look);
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
        async Task<bool> MayOpenAsync(string path, bool forShell)
        {
            var (data, folders) = (_options.DataDirectory, CopiesFolders);
            var problem = await Task.Run(() => WorktreeInventory.OpenProblem(path, data, folders, forShell));
            Say(problem is null ? null : "Not opened: " + problem);
            return problem is null;
        }
        async Task OpenFolderAsync(string path) { if (await MayOpenAsync(path, forShell: false)) await OpenInExplorerAsync(path); }
        async Task OpenTerminalAsync(string path) { if (await MayOpenAsync(path, forShell: true)) { terminal = path; dialog.Hide(); } }

        // One at a time, with the list out of reach meanwhile; it is read again after, whatever came of it.
        async Task ActAsync(string doing, Func<Task<string>> act)
        {
            StopAsking();
            (scroll.IsEnabled, refresh.IsEnabled) = (false, false);
            Say(doing);
            string done;
            try { done = await act(); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Diagnostics.Log("worktrees: a removal failed: " + exception.Message);
                done = "That did not work: " + exception.Message;
            }
            if (_closing) return;
            // The list was closed before git had ended.
            if (!ReferenceEquals(_worktreesDialog, dialog)) { Notify(InfoBarSeverity.Informational, CopiesFolder.Manage, done); return; }
            (scroll.IsEnabled, refresh.IsEnabled) = (true, true);
            await LoadAsync(done);
        }
        Task ForceAsync(WorktreeRemoval asked) => ActAsync("Removing " + asked.Entry.Path + "…", () => RemoveWorktreeAsync(asked));
        async Task RemoveAsync(WorktreeRemoval asked)
        {
            // Asked about in a dialog of its own, for which this one has to go.
            if (asked.Action == WorktreeAction.ForceRemove) { toConfirm = asked; dialog.Hide(); }
            else await ActAsync("Removing " + asked.Entry.Path + "…", () => RemoveWorktreeAsync(asked));
        }
        Task ForgetAsync(WorktreeEntry entry)
        {
            var (data, folders) = (_options.DataDirectory, CopiesFolders);
            return ActAsync("Forgetting the record of " + entry.Path + "…", () => Task.Run(() => WorktreeCleanup.Forget(entry, data, folders).Words));
        }

        refresh.Click += async (_, _) => await LoadAsync();
        _worktreesDialog = dialog;
        dialog.Closed += (_, _) => { _worktreesDialog = null; StopAsking(); };
        var loading = confirmed is null ? LoadAsync() : ForceAsync(confirmed);
        // Refused when another dialog was asked for in the same moment and has not opened yet.
        try { await dialog.ShowAsync(); }
        catch (Exception) { _worktreesDialog = null; StopAsking(); return; }
        await loading;
        if (toConfirm is { } question)
        {
            if (!await DialogsGoneAsync()) return;
            WorktreeRemoval? answer;
            // Refused when another dialog came first: nothing was agreed to.
            try { answer = await ConfirmForceRemoveAsync(question); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("worktrees: the question did not open: " + exception.Message); return; }
            if (await DialogsGoneAsync()) await ShowWorktreesAsync(answer);
            else if (answer is not null) Notify(InfoBarSeverity.Warning, CopiesFolder.Manage, "The worktree was not removed, since another dialog is open: " + question.Entry.Path);
            return;
        }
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
    private (FrameworkElement Row, Action<WorktreeLook> Show) WorktreeRow(WorktreeEntry entry, Func<string, Task> openFolder, Func<string, Task> openTerminal, Func<WorktreeRemoval, Task> remove, Func<WorktreeEntry, Task> forget)
    {
        var repository = entry.Repository ?? "Repository unknown";
        var name = repository + " · " + (entry.Record is { Role.Length: > 0 } saved ? saved.Role : "role unknown");
        var lines = new StackPanel { Spacing = 2 };
        var heading = _theme.BodyText(name, 13, 600);
        var branch = _theme.MonoText(entry.Record?.Branch ?? Paths.Leaf(entry.Path));
        // A folder without a record is dated by itself, and says so.
        var age = entry.Record is { } record ? "made " + Paths.RelativeTime(record.CreatedAt) : entry.FolderMade is { } made ? "folder dated " + Paths.RelativeTime(made) : "age unknown";
        var open = IsWorktreeOpen(entry);
        lines.Children.Add(heading);
        lines.Children.Add(branch);
        lines.Children.Add(Wrapped(_theme.Caption(string.Join(" · ", WorktreeInventory.LocationWords(entry.Location), age, open ? "open in SicTerm" : "not open"))));
        var changes = Wrapped(_theme.Caption(entry.IsVerified ? "Checking…" : ""));
        var commits = Wrapped(_theme.Caption(""));
        // What git has to be asked about first says so while it is.
        var first = WorktreeCleanup.Offer(entry, null, open);
        var note = Wrapped(_theme.Tertiary(entry.IsVerified ? entry.Note ?? "" : NoteWords(first, entry.Note)));
        foreach (var line in new[] { changes, commits, note }) { line.Visibility = line.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed; lines.Children.Add(line); }
        ToolTipService.SetToolTip(lines, entry.Path);

        var buttons = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        void Add(string words, string about, Func<Task> act, string? tip = null)
        {
            var button = CompactButton(words, tip ?? entry.Path);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetName(button, about + " " + name);
            button.Click += async (_, _) => await act();
            buttons.Children.Add(button);
        }
        if (entry.Location != WorktreeLocation.Missing) Add("Open in Explorer", "Open in File Explorer:", () => openFolder(entry.Path));
        if (entry.IsVerified) Add("Open terminal", "Open a terminal in", () => openTerminal(entry.Path));
        if (first.Action == WorktreeAction.Forget) Add("Forget record", "Forget the record of", () => forget(entry), "Drop SicTerm's record of this worktree, which is no longer there. Its branch stays.");

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(lines);
        Grid.SetColumn(buttons, 1); grid.Children.Add(buttons);
        var card = new Border { Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 8, 12, 10), Child = grid };
        AutomationProperties.SetName(card, name + ", " + entry.Path);
        return (card, Show);

        // Why it is there to be looked at only, once, before whatever else there is to say.
        static string NoteWords(WorktreeOffer offer, params string?[] others)
        {
            var words = others.OfType<string>().Where(other => other != offer.Why).ToList();
            if (offer.Why is { } why) words.Insert(0, "Inspect only: " + why);
            return string.Join(" ", words);
        }

        void Show(WorktreeLook look)
        {
            var status = look.Status;
            var offer = WorktreeCleanup.Offer(entry, look, IsWorktreeOpen(entry));
            if (offer.Action == WorktreeAction.Remove) Add("Remove", "Remove", () => remove(new(entry, look, WorktreeAction.Remove)), "Remove this clean worktree, and its branch, which has no commits of its own");
            if (offer.Action == WorktreeAction.ForceRemove) Add("Force Remove…", "Force remove", () => remove(new(entry, look, WorktreeAction.ForceRemove)), "Remove this worktree with its changes; asks for the name of its branch first");
            // The branch it is on now; the one it was made with is said beside the commits where they differ.
            if (status.Branch is { } on) branch.Text = on;
            changes.Text = WorktreeInventory.ChangesWords(status);
            commits.Text = WorktreeInventory.CommitsWords(entry, status);
            note.Text = NoteWords(offer, entry.Note, status.Problem, status.NotCompared);
            foreach (var line in new[] { changes, commits, note }) line.Visibility = line.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
