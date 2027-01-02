using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

/// <summary>
/// Resume all: every placeholder in every tab of every workspace from one request. Since December 13, 2026 nothing is shown
/// for it: a pane in a tab that is not showing starts without its page (TerminalView's headless start) and its page catches
/// up when the tab is shown, so the run starts up to <see cref="ResumeAllParallel"/> panes at a time, the current workspace
/// and its selected tab first, and leaves the strip as it was. Until then it showed each workspace and each of its tabs in
/// turn, for as long as its panes took to start, and came back to where it began. One notice at the end says what started and what
/// did not, in place of a notice per pane: brief when everything started, held when anything fell short. Until November 9,
/// 2026 it took the current workspace only, while the rail's button was lit for a placeholder in any (Chris: "resume all for
/// all folders"). Since November 26, 2026 a run can take one workspace alone: Resume workspace tabs, on the workspace's
/// and the tab's menus and Ctrl+F5 (Chris: "resume only items in the selected workspace").
/// </summary>
internal sealed partial class MainWindow
{
    // One run at a time: a second request (the shortcut pressed again, the menu, the startup setting) joins the one under way.
    private readonly SingleFlight<bool> _resumeAll = new();

    internal bool ResumingAll => _resumeAll.Running;

    /// <summary>Panes a Resume all starts at once: each start's history checks and console host overlap, within what the PC takes in one go.</summary>
    private const int ResumeAllParallel = 6;

    /// <summary>
    /// Whether the launch has a placeholder to resume by itself. A pane of a distribution, or of this PC with a folder in one, stays a placeholder: starting it would
    /// start the distribution, which only the user does.
    /// </summary>
    private bool ResumesOnLaunch => RestoredPanes().Count > 0;

    /// <summary>The placeholders the launch resumes by itself, none with the setting off.</summary>
    private HashSet<SessionPane> RestoredPanes() =>
        _preferences.ResumeAllOnLaunch ? AllPanes.Where(pane => !pane.IsRunning && ResumeAll.MayStartUnasked(pane.Descriptor)).ToHashSet() : [];

    /// <summary>Of the placeholders there were at the launch, those still as they were: neither started since, however that went, nor closed. None once the setting is off.</summary>
    private HashSet<SessionPane> StillWaiting(IReadOnlySet<SessionPane> restored) =>
        RestoredPanes().Where(pane => restored.Contains(pane) && pane.Status == PaneStatus.Idle && !pane.Resuming).ToHashSet();

    /// <summary>
    /// What a launch does with the placeholders it restored: resumes them when Settings → Resume all sessions on launch is on.
    /// Otherwise they wait, and the rail's Resume all button is lit for as long as any does.
    /// </summary>
    private void ResumeRestoredSessions()
    {
        if (ResumesOnLaunch)
            _ = ResumeAllAsync(new("Resume all sessions on launch, in Settings", DateTimeOffset.UtcNow, Unasked: true));
    }

    /// <summary>
    /// The same after a wait, for the placeholders there were at the launch (<paramref name="restored"/>): the window was in use meanwhile, and what the user opened, started or
    /// stopped in it is theirs. A run the user asked for goes first, since joining it would leave out what it does not take.
    /// </summary>
    private async Task ResumeRestoredSessionsAsync(IReadOnlySet<SessionPane> restored)
    {
        if (_resumeAll.Current is { } run)
        {
            // Its failures are its own notice's.
            try { await run; } catch (Exception exception) when (exception is not OutOfMemoryException) { }
            await Task.Yield();
        }
        if (!_closing && StillWaiting(restored) is { Count: > 0 } waiting)
            await ResumeAllAsync(new("Resume all sessions on launch, in Settings", DateTimeOffset.UtcNow, Unasked: true), among: waiting);
    }

    /// <summary>
    /// Resume all as the user asks for it (the rail button, F5, the tab menu), run as <see cref="ResumeAllAsync"/>. The panel stays
    /// as it is: with the tabs spread over workspaces, the Agent Workspaces panel is how the run is followed (it closed for the run until
    /// November 9, 2026).
    /// </summary>
    internal Task<bool> ResumeAllFromUserAsync(StartRequest request) => ResumeAllAsync(request);

    /// <summary>
    /// Resume workspace tabs (Ctrl+F5, the workspace's menu, the tab's menu): Resume all for one workspace's tabs, the rest
    /// left waiting. The run shows that workspace and stays on it: from another workspace's menu, the workspace asked for is the
    /// one the user is going to, as Consolidate tabs on the same menu goes there.
    /// </summary>
    internal Task<bool> ResumeWorkspaceFromUserAsync(Workspace? workspace, StartRequest request)
    {
        if (workspace is null || !_workspaces.Contains(workspace)) return Task.FromResult(false);
        if (!ReferenceEquals(workspace, _workspace)) SwitchWorkspace(workspace);
        return ResumeAllAsync(request, workspace);
    }

    /// <summary>Whether a workspace has a pane that is not running, for its menus' Resume workspace tabs.</summary>
    internal bool HasResumable(Workspace workspace) => HostsOf(workspace).Any(host => !host.Closing && host.Panes.Any(WaitsToResume));

    /// <summary>Whether Resume all has something to do for <paramref name="pane"/>: it is not running.</summary>
    private static bool WaitsToResume(SessionPane pane) => !pane.IsRunning;

    /// <summary>
    /// Runs Resume all, for every workspace or for <paramref name="only"/>, or joins the run under way (whichever it takes). The
    /// rail button is greyed for the run and re-read after it.
    /// </summary>
    /// <param name="request">One that nobody asked for passes over the panes that would start a distribution (<see cref="ResumeAll.MayStartUnasked"/>).</param>
    /// <param name="among">The panes it is for, when not all.</param>
    internal async Task<bool> ResumeAllAsync(StartRequest request, Workspace? only = null, IReadOnlySet<SessionPane>? among = null)
    {
        var run = _resumeAll.RunAsync(() => StartTogetherAsync(() => ResumeAllOnceAsync(request with { Together = true }, only, among)));
        UpdateStatus();
        try { return await run; }
        finally { if (!_closing) UpdateStatus(); }
    }

    /// <summary>Returns whether everything asked for started; a run cut short by a Quit, or with any failure, returns false.</summary>
    private async Task<bool> ResumeAllOnceAsync(StartRequest request, Workspace? only, IReadOnlySet<SessionPane>? among)
    {
        if (_closing || _quitting) return false;
        // Where the user goes from here on counts for the last pane too, which may start long after.
        var asked = _keyboardMoves.Count;
        var taken = only is null ? _workspaces.ToList() : _workspaces.Where(workspace => ReferenceEquals(workspace, only)).ToList();
        if (taken.All(workspace => !HostsOf(workspace).Any()))
        {
            NotifyBriefly("Nothing to resume", only is null ? "No tabs are open." : "No tabs are open in " + WorkspaceName(only) + ".");
            return false;
        }
        var home = _workspace;
        var origin = _tabs.SelectedItem as TabViewItem;
        // Every workspace's tabs and panes as they are now, and its plan, the current workspace first and the rest in the panel's
        // order; a tab or pane closed during the run is passed over when its turn comes. The live limit is a workspace's (a
        // start counts the strip's, LiveOrStarting), so each plan has its own room, counted from its own tabs.
        // The conversations the catalog marks removed in their agent, read once for the run: their placeholders are never resumed and
        // take none of the room under the limit, which the panes that can resume keep (ResumeAll.Plan, PaneStartState.NotResumable).
        var keys = taken.SelectMany(HostsOf).SelectMany(host => host.Panes).Select(pane => pane.ConversationKey).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var removed = await Task.Run(() => _catalog.Find(keys).Where(record => record.RemovedInAgent).Select(record => record.Key).ToHashSet(StringComparer.Ordinal));
        if (_closing || _quitting) return false;
        var runs = new List<(Workspace Workspace, List<TabHost> Hosts, List<List<SessionPane>> Panes, ResumeAllPlan Plan)>();
        foreach (var workspace in taken.OrderBy(workspace => ReferenceEquals(workspace, home) ? 0 : 1))
        {
            var hosts = HostsOf(workspace).ToList();
            var panesOf = hosts.Select(host => host.Panes.Where(pane => (!request.Unasked || ResumeAll.MayStartUnasked(pane.Descriptor)) && among?.Contains(pane) != false).ToList()).ToList();
            var selectedId = ReferenceEquals(workspace, home) ? (origin is not null && _open.TryGetValue(origin, out var shown) ? shown.Saved.Id : null) : workspace.SelectedTabId;
            var live = hosts.SelectMany(host => host.Panes).Count(pane => pane.IsRunning || pane.Status == PaneStatus.Starting || pane.Resuming);
            var plan = ResumeAll.Plan(hosts.Select((host, index) => (IReadOnlyList<PaneStartState>)panesOf[index].Select(pane => StateOf(host, pane, removed)).ToList()).ToList(),
                hosts.FindIndex(host => host.Saved.Id == selectedId), live);
            runs.Add((workspace, hosts, panesOf, plan));
        }
        var requested = runs.Sum(run => run.Plan.Requested);
        var failures = new List<string>();
        var started = 0; var done = 0; var stopped = false;
        _notice.IsOpen = false;
        // The variables are read once for the run; the starts that follow find them fresh (EnvironmentRefresh.ApplyIfStale).
        await Task.Run(EnvironmentRefresh.Apply);
        using var slots = new SemaphoreSlim(ResumeAllParallel);
        async Task ResumeOneAsync(TabHost host, SessionPane pane)
        {
            // Antigravity's wait for a change of its plugin before they take a place, which the other agents then have.
            if (LocalToolOf(pane.Descriptor) == "agy") await _agyPluginTurns.SettledAsync();
            await slots.WaitAsync();
            try
            {
                // A Quit decided meanwhile has asked the running agents to exit; one started now would be stopped unasked.
                if (_closing || _exitDecided) { stopped = true; return; }
                // A pane or tab closed during the run is passed over when its turn comes.
                if (!host.Panes.Contains(pane) || !_open.ContainsKey(host.Item) || host.Closing || _closingTabs.Contains(host.Item)) return;
                UpdateStatus($"Resuming {++done} of {requested} · {DisplayTitle(host.Saved)}");
                if (await ResumePaneAsync(pane, request, failure => failures.Add(Where(host, pane, failure)), asked: asked)) started++;
            }
            finally { slots.Release(); }
        }
        // In the plans' order: the current workspace's selected tab, then its other tabs, then the other workspaces'. All on
        // the UI thread, so the counts need no lock.
        await Task.WhenAll(runs.SelectMany(run => run.Plan.Steps.SelectMany(step => step.Panes.Select(index => (Host: run.Hosts[step.Tab], Pane: run.Panes[step.Tab][index]))))
            .Select(item => ResumeOneAsync(item.Host, item.Pane)).ToList());
        if (_closing) return false;
        var (title, message, trouble) = ResumeAll.Summarize(new(requested, started, failures, runs.Sum(run => run.Plan.Running), runs.Sum(run => run.Plan.Unlinked),
            runs.Sum(run => run.Plan.LeftOver), stopped, runs.Sum(run => run.Plan.AgentOff), runs.Sum(run => run.Plan.NotResumable)));
        // A clean run's notice confirms what the tabs already show, so it passes; one that fell short stays until read.
        if (trouble) Notify(InfoBarSeverity.Warning, title, message); else NotifyBriefly(title, message);
        UpdateStatus(title);
        return !trouble;
    }

    /// <summary>
    /// What Resume all can do for <paramref name="pane"/>. A placeholder whose conversation is in <paramref name="removed"/> (marked
    /// removed in its agent) or was deleted from SicTerm (PlaceholderRecord) is not resumable; a running pane is never asked.
    /// </summary>
    private PaneStartState StateOf(TabHost host, SessionPane pane, IReadOnlySet<string>? removed = null) =>
        pane.IsRunning || pane.Status == PaneStatus.Starting || pane.Resuming ? PaneStartState.Running
        : pane.Closing || host.Closing || _closingTabs.Contains(host.Item) || _closingPanes.Contains(pane) ? PaneStartState.Closing
        : !AgentOn(pane.Descriptor.AgentId) || !HostOn(pane.Descriptor.Host) ? PaneStartState.AgentOff
        // Before the unsaved mark: a pane started and pinned before its first message, whose conversation was then removed, is not resumable.
        : pane.Descriptor.AgentId != "shell"
            && !ChildLink.MayResume(pane.Descriptor, pane.Record == PlaceholderRecord.DeletedFromSicTerm || pane.Descriptor.RemovedFromSicTerm || pane.ConversationKey is { } key && removed?.Contains(key) == true) ? PaneStartState.NotResumable
        // A sub-agent's conversation is looked for as it is resumed (SettleLinkAsync), linked to one or not.
        : pane.Descriptor.AgentId != "shell" && pane.Descriptor.SessionId is null && pane.Descriptor is { Unsaved: false, Team: null } ? PaneStartState.Unlinked
        : PaneStartState.Resumable;

    /// <summary>A failure as the summary lists it: which pane did not start, unless the message already names the tab (a terminal start's does).</summary>
    private string Where(TabHost host, SessionPane pane, string failure)
    {
        var tab = DisplayTitle(host.Saved);
        if (failure.Contains("“" + tab + "”", StringComparison.Ordinal)) return failure;
        return Theme.PaneAgentName(pane.Descriptor, _preferences.Agents) + " in “" + tab + "”" + (host.Panes.Count > 1 ? ", pane “" + pane.Label + "”," : "") + " did not start: " + failure;
    }
}
