using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// The hooks of a Claude Code lead's, by which it is woken (<see cref="LeadWaiters"/>): each is one call of <c>sic hook lead</c> on the control pipe, held here
/// until there is a wake for it or SicTerm ends it.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>One hook of <paramref name="paneId"/>'s, off the window's thread while it waits. Its connection's end, by the hook or by the lead's launch, ends it.</summary>
    private async Task<JsonNode?> LeadHookAsync(string paneId, JsonObject parameters, CancellationToken gone)
    {
        if (await OnUi(() => LeadHooked(paneId, parameters)) is not { } hook) return new JsonObject();
        // At once, whatever the window's thread does: a wake let go meanwhile would reach nobody (LeadWaiter.Leave).
        using var leaves = gone.Register(hook.Waiter.Leave);
        try { return await hook.Waiter.Answer.ConfigureAwait(false) is { } wake ? new JsonObject { ["wake"] = wake.Id, ["pressed"] = wake.Pressed } : new JsonObject(); }
        catch (OperationCanceledException)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_closing || !hook.Hooks.Gone(hook.Waiter)) return;
                Diagnostics.Log($"teams: the hook of {paneId} ended without a wake");
                QueueWakeScan(paneId);
            });
            throw;
        }
    }

    /// <summary>A hook reached SicTerm: the lead is looked at with it. Null when it is to end at once.</summary>
    private (LeadWaiters Hooks, LeadWaiter Waiter)? LeadHooked(string paneId, JsonObject parameters)
    {
        if (_closing || LeadReport.Read(parameters) is not { } report || _paneTeams.GetValueOrDefault(paneId) is not { LeadId: null, Hooks: { } hooks } team
            || PaneById(paneId) is not { Closing: false } lead) return null;
        // One that takes a conversation up again waits only in the pane's own: in another, picked in the pane, nobody has written yet.
        var before = hooks.Conversation;
        var waiter = hooks.Arrive(report, !team.Safety.Retired && (report.Hook != LeadHook.Resume || string.Equals(report.Session, lead.Descriptor.SessionId, StringComparison.OrdinalIgnoreCase)));
        team.Safety.Bump();
        // Whether its sub-agents are joined to it may rest on that alone (LeadTells).
        if (hooks.Conversation != before) QueueJoins();
        // While usage limits are hidden nothing else follows the pane to the conversation its reply was in.
        if (report.Hook == LeadHook.Stop && _contextWatcher is null) _ = ContextWrittenAsync(report.Session);
        QueueWakeScan(paneId);
        if (waiter is null) return null;
        QueueWakeScan(paneId, LeadWaiters.Settle + TimeSpan.FromMilliseconds(100));
        return (hooks, waiter);
    }

    /// <summary>Whether a launch of <paramref name="definition"/> in <paramref name="pane"/> gets SicTerm's tools (<see cref="LeadArguments"/>).</summary>
    private bool EquipsLead(SessionPane pane, AgentDefinition definition)
    {
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadId is not null || pane.Descriptor is { Team: not null } or { Consult: not null }) return false;
        var adapter = AgentAdapters.Of(definition);
        return _preferences.AllowAgentTeams && _teamPipe is not null && File.Exists(CliPath) && adapter.CanLead
            && (adapter.LeadChannel != LeadChannel.Plugin || AgyPluginHere is AgyPluginState.Installed or AgyPluginState.Outdated);
    }
}
