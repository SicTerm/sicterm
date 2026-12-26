using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sic.Core.Sessions;

namespace Sic.App.Controls;

/// <summary>
/// New session's one line over Start (<see cref="LaunchSummary"/>): what Start will do as the choices stand. It is read anew at every
/// choice, and every other second besides while the dialog is up, since a folder can go, and an agent be found, meanwhile. Folders are
/// looked for by <paramref name="folders"/>, off the window's thread and once typing rests; the line waits for none.
/// </summary>
/// <param name="read">The plan as the dialog has it now, null between two sets of tiles, and the folder of this PC to look for, null when there is none to.</param>
internal sealed class LaunchLine(TextBlock view, Brush starts, Brush stays, FolderFinder folders, Func<(LaunchPlan Plan, string? Look)?> read)
{
    /// <summary>How long the line may go on saying what was so before it says that the folder is looked for.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(250);
    private CancellationTokenSource? _look;
    private string? _lookingFor;
    private (string Folder, LaunchFolder State)? _known;
    private DispatcherQueueTimer? _again, _slow;
    private bool _stopped;

    internal TextBlock View => view;

    /// <summary>Whether the line is kept true still; for verification.</summary>
    internal bool Watching => _again is { IsRunning: true };

    /// <summary>Keeps the line true while the dialog is up; <see cref="Stop"/> ends it for good.</summary>
    internal void Watch()
    {
        _slow = view.DispatcherQueue.CreateTimer();
        _slow.Interval = Patience; _slow.IsRepeating = false;
        _slow.Tick += (_, _) => { if (!_stopped && read() is { } now) Say(now.Plan with { State = LaunchFolder.Looking }); };
        _again = view.DispatcherQueue.CreateTimer();
        _again.Interval = TimeSpan.FromSeconds(2);
        // A folder that has yet to answer is not asked for again.
        _again.Tick += (_, _) => { if (_lookingFor is null) Refresh(); };
        _again.Start();
        Refresh();
    }

    internal void Stop()
    {
        _stopped = true;
        _again?.Stop(); _slow?.Stop();
        Drop();
    }

    internal void Refresh()
    {
        if (_stopped || read() is not { } now) return;
        if (now.Look is not { } folder) { Drop(); _slow?.Stop(); Say(now.Plan); return; }
        var known = _known is { } last && last.Folder == folder ? last.State : (LaunchFolder?)null;
        if (known is { } state) Say(now.Plan with { State = state });
        if (_lookingFor == folder) return;
        Drop();
        // Not begun again at every key: a line about a folder that is no longer the one chosen does not stand for long.
        if (known is not null) _slow?.Stop(); else if (_slow is { IsRunning: false }) _slow.Start();
        _look = new CancellationTokenSource();
        _lookingFor = folder;
        // Only typing is waited for: not the folder the dialog opens with, nor one looked for again.
        _ = AnswerAsync(folder, view.Text.Length == 0 || known is not null ? TimeSpan.Zero : FolderFinder.TypingPause, _look.Token);
    }

    private async Task AnswerAsync(string folder, TimeSpan pause, CancellationToken superseded)
    {
        LaunchFolder state;
        try { state = await folders.FindUnaskedAsync(folder, pause, superseded); }
        catch (OperationCanceledException) { return; }
        if (superseded.IsCancellationRequested) return;
        _lookingFor = null;
        _slow?.Stop();
        _known = (folder, state);
        if (read() is { } now && now.Look == folder) Say(now.Plan with { State = state });
    }

    /// <summary>The same look for Start, which goes wherever the folder is and waits for it, though not without end (<see cref="FolderFinder.PatienceFor"/>).</summary>
    internal async Task<LaunchFolder> FindForStartAsync(string folder, CancellationToken closed)
    {
        _slow?.Start();
        var state = await folders.FindAsync(folder, FolderFinder.PatienceFor(folder), closed);
        if (_stopped) return state;
        _slow?.Stop();
        if (state != LaunchFolder.Looking) _known = (folder, state);
        Refresh();
        return state;
    }

    private void Drop()
    {
        _look?.Cancel();
        _look = null;
        _lookingFor = null;
    }

    private void Say(LaunchPlan plan)
    {
        var words = LaunchSummary.Of(plan);
        view.Foreground = plan.Detected && plan.Limit is null && plan.State is not (LaunchFolder.Missing or LaunchFolder.NoPath) ? starts : stays;
        if (view.Text == words) return;
        view.Text = words;
        ToolTipService.SetToolTip(view, words);
        AutomationProperties.SetLiveSetting(view, AutomationLiveSetting.Polite);
        FrameworkElementAutomationPeer.FromElement(view)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
