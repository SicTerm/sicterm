using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// The check that a lead's agent loaded SicTerm's tools (<see cref="TeamToolsCheck"/>): an equipped lead's agent reports its state
/// over OSC 7501, and its <c>sic mcp</c> server says hello over the control pipe as it is loaded. With no hello by the check's
/// time, the lead's Direct switch carries a warning while Direct is on, and Team Comms says so once; a later hello clears the
/// warning and Team Comms says the tools connected. A new launch of the pane starts a new check.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>Whether <paramref name="team"/>'s header shows that its tools did not connect: a lead with Direct on, its check missing.</summary>
    private static bool ToolsMissingShown(PaneTeam team) => team.DirectOn && team.Tools?.Verdict == ToolsVerdict.Missing;

    /// <summary>The tools check's events of a pane, wired once as it is made (WireTeam).</summary>
    private void WireTeamTools(SessionPane pane)
    {
        pane.ProgramReported += (source, status) =>
        {
            if (status.Id is not null) return;
            var id = source.Descriptor.Id;
            if (_paneTeams.GetValueOrDefault(id) is not { LeadId: null, Tools: { } check } team) return;
            if (check.Reported(status.State, TeamToolsCheck.Clock)) ScheduleToolsCheck(id, team);
        };
        // Direct turned on after the check found the tools missing: the warning shows, and Team Comms says so now if it has not.
        pane.DirectToggled += (source, _) =>
        {
            if (_paneTeams.GetValueOrDefault(source.Descriptor.Id) is { Tools.Verdict: ToolsVerdict.Missing } team) ShowToolsState(source.Descriptor.Id, team);
        };
    }

    /// <summary>
    /// Looks again at <paramref name="team"/>'s check when it falls due, unless its token is retired first. Times are on the check's
    /// monotonic clock, so a change of the wall clock moves nothing; a look that finds the check still pending and not yet due
    /// (a pause on a prompt moved its time on) schedules the next.
    /// </summary>
    private void ScheduleToolsCheck(string paneId, PaneTeam team)
    {
        if (team.Tools?.DueAt is not { } due) return;
        var delay = due - TeamToolsCheck.Clock;
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        var retired = team.TokenLifetime.Token;
        _ = Task.Run(async () =>
        {
            // A moment past the time, so the clock has passed it when the check is judged.
            try { await Task.Delay(delay + TimeSpan.FromMilliseconds(250), retired).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            DispatcherQueue.TryEnqueue(() => EvaluateTools(paneId, team));
        });
    }

    /// <summary>Judges <paramref name="team"/>'s check, if it is still the pane's own and the pane still runs.</summary>
    private void EvaluateTools(string paneId, PaneTeam team)
    {
        if (!ReferenceEquals(_paneTeams.GetValueOrDefault(paneId), team) || team.Tools is not { } check) return;
        if (PaneById(paneId) is not { IsRunning: true }) return;
        if (!check.Evaluate(TeamToolsCheck.Clock))
        {
            // Not due yet (its time moved on): look again then. Paused or judged, there is no time to look at.
            ScheduleToolsCheck(paneId, team);
            return;
        }
        Diagnostics.Log($"teams: {paneId} ({team.Tool}) was ready {check.Grace.TotalSeconds:0} s with no hello from its SicTerm tools");
        ShowToolsState(paneId, team);
    }

    /// <summary>A pane's <c>sic mcp</c> said hello: its check is connected, and a warning shown for it goes.</summary>
    private void ToolsGreeted(TeamCaller caller)
    {
        if (_paneTeams.GetValueOrDefault(caller.PaneId) is not { Tools: { } check } team || team.TokenLifetime.Token != caller.TokenLifetime) return;
        var before = check.Verdict;
        var cleared = check.Hello();
        if (before == ToolsVerdict.Connected) return;
        Diagnostics.Log($"teams: {caller.PaneId} ({team.Tool}) SicTerm tools connected" + (cleared ? ", after the check found them missing" : ""));
        ShowToolsState(caller.PaneId, team);
        QueueWakeScan(caller.PaneId);
    }

    /// <summary>
    /// The header and Team Comms as <paramref name="team"/>'s check is now: Team Comms' missing line once, while Direct is on, and
    /// its connected line after it.
    /// </summary>
    private void ShowToolsState(string paneId, PaneTeam team)
    {
        if (PaneById(paneId) is { } pane) ShowTeamBadges(pane);
        var verdict = team.Tools?.Verdict;
        if (verdict == ToolsVerdict.Missing && team.DirectOn && !team.ToolsNoted)
        {
            team.ToolsNoted = true;
            _comms.Add(paneId, CommsKind.Tools, paneId, "", TeamToolsCheck.MissingText, detail: TeamToolsCheck.MissingDetail);
        }
        else if (verdict == ToolsVerdict.Connected && team.ToolsNoted)
        {
            team.ToolsNoted = false;
            _comms.Add(paneId, CommsKind.Tools, paneId, "", TeamToolsCheck.ConnectedText, detail: TeamToolsCheck.ConnectedDetail);
        }
        QueueCommsRefresh();
    }
}
