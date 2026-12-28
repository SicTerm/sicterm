using System.Text.Json.Nodes;
using Sic.Core.Limits;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// The plugin of an OpenCode lead's, by which it is woken (<see cref="OpenCodeWake"/>, <see cref="OpenCodeLink"/>): its two calls on the control pipe, and its place in the launch.
/// </summary>
internal sealed partial class MainWindow
{
    private static readonly string OpenCodePlugin = Path.Combine(AppContext.BaseDirectory, OpenCodeWake.PluginFolder);

    /// <summary>One call of the plugin of <paramref name="paneId"/>: a report or its question whether a wake may still go, answered at once, or the call that waits for a wake, off the window's thread while it does.</summary>
    /// <param name="process">The process the call came from, by Windows' word (<see cref="PipeClient"/>); one that is not known has no link.</param>
    private async Task<JsonNode?> OpenCodeCallAsync(string paneId, int? process, string method, JsonObject parameters, CancellationToken gone)
    {
        if (method == OpenCodeWake.State)
        {
            if (process is not { } from || OpenCodeWake.Read(parameters, from) is not { } report) return new JsonObject { ["held"] = false };
            var run = await ProveOpenCodeAsync(paneId, report).ConfigureAwait(false);
            return new JsonObject { ["held"] = await OnUi(() => OpenCodeReported(paneId, report, run)).ConfigureAwait(false) };
        }
        if (method == OpenCodeWake.Send)
            return new JsonObject
            {
                ["send"] = process is { } asks && OpenCodeWake.LinkOf(parameters) is { } its && OpenCodeWake.WakeOf(parameters) is { } wake
                    && await OnUi(() => OpenCodeLinkOf(paneId)?.MaySend(its, asks, wake) == true).ConfigureAwait(false)
            };
        var (link, waiter) = await OnUi(() =>
        {
            gone.ThrowIfCancellationRequested();
            var own = OpenCodeLinkOf(paneId);
            var held = process is { } from && OpenCodeWake.LinkOf(parameters) is { } name ? own?.Wait(name, from) : null;
            if (held is not null) QueueWakeScan(paneId);
            return (own, held);
        }).ConfigureAwait(false);
        if (link is null || waiter is null) return OpenCodeWake.Answer(null);
        try { return OpenCodeWake.Answer(await waiter.Answer.WaitAsync(gone).ConfigureAwait(false)); }
        catch (OperationCanceledException)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_closing || !link.Gone(waiter)) return;
                Diagnostics.Log($"teams: the OpenCode plugin of {paneId} disconnected");
                QueueWakeScan(paneId);
            });
            throw;
        }
    }

    /// <summary>At a link's first report: whether its process is of the OpenCode the pane runs, and not of one that a command of the lead's started.</summary>
    /// <returns>The run the pane was in as the report came.</returns>
    private async Task<RunKey?> ProveOpenCodeAsync(string paneId, OpenCodeReport report)
    {
        var (link, shell, run) = await OnUi(() => (OpenCodeLinkOf(paneId), PaneById(paneId)?.Terminal?.ProcessId, RunOf(paneId))).ConfigureAwait(false);
        if (link is null || shell is not { } pane || await OnUi(() => link.Owns(report.Link, report.Process)).ConfigureAwait(false) is not null) return run;
        // Asked off the window's thread: it goes through every process.
        if (PaneOrigin.RunsIn(pane, report.Process) is not { } own) return run;
        // Started again while they were gone through: the answer is of the shell before.
        var proved = await OnUi(() =>
        {
            if (Restarted(paneId, run)) return false;
            link.Prove(report.Link, report.Process, own);
            return true;
        }).ConfigureAwait(false);
        if (proved && !own) Diagnostics.Log($"teams: OpenCode process {report.Process} has SicTerm's plugin and the variables of {paneId}, but is not the one the pane runs");
        return run;
    }

    /// <summary>The carrier of an OpenCode lead started now. Its plan is that of its session's provider, which OpenCode's database names.</summary>
    private OpenCodeLink OpenCodeCarrier(SessionPane lead)
    {
        var agent = AgentInPane(lead.Descriptor);
        return new(DateTimeOffset.UtcNow, session => agent is null ? null : TeamBudget.ProviderOf(agent, null, session));
    }

    /// <summary>The config layer for an OpenCode lead's launch, with SicTerm's server and plugin.</summary>
    /// <param name="layer">What it is added to: the one SicTerm was started with, and the model in Settings.</param>
    private static OpenCodeLayer OpenCodeLeadLayer(SavedPane pane, string? layer) =>
        OpenCodeWake.WithPlugin(TeamLaunch.OpenCodeConfigContent(CliPath, layer), OpenCodePlugin, pane.SessionId,
            OpenCodeWake.IdleTimeoutSet(pane.WorkingDirectory, Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));

    private OpenCodeLink? OpenCodeLinkOf(string paneId) =>
        !_closing && _paneTeams.GetValueOrDefault(paneId) is { LeadId: null, Safety.Retired: false } team && PaneById(paneId) is { Closing: false } ? team.OpenCode : null;

    /// <summary>A report of the plugin's: kept, and the lead looked at with it. False when it is not the lead's, or came from a run before <paramref name="run"/> ended.</summary>
    private bool OpenCodeReported(string paneId, OpenCodeReport report, RunKey? run)
    {
        if (Restarted(paneId, run) || OpenCodeLinkOf(paneId) is not { } link) return false;
        var before = (link.Session, link.Holds());
        if (!link.Report(report)) return false;
        var team = _paneTeams[paneId];
        if (before != (link.Session, link.Holds())) team.Safety.Bump();
        if (report.Turn == OpenCodeTurn.Idle && before.Item2 is not null) team.LeadRestedAt = DateTimeOffset.UtcNow;
        QueueWakeScan(paneId);
        // The records of the sub-agents it started before its session was known name it from now on.
        if (before.Session != link.Session) QueueTeamNote(paneId);
        // By its word a sub-agent is joined to it again, or is its own no more.
        if (before.Session != link.Session || UnjoinedPanes(paneId).Count > 0) QueueJoins();
        return true;
    }
}
