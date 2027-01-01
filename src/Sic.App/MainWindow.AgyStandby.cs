using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// An Antigravity lead's way to be woken (<see cref="AgyStandby"/>): the lead runs a waiting command in the background before its turn ends, SicTerm ends
/// it when results are ready, and its end starts the lead's next turn. A lead on another host has none yet.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>An Antigravity lead is launched with SicTerm's tools: its command may wait from now on, and one of the launch before ends.</summary>
    private AgyStandby AgyCarrierOf(SessionPane lead)
    {
        var id = lead.Descriptor.Id;
        _paneTeams.GetValueOrDefault(id)?.Carrier?.End();
        StandbyHost? host = null;
        try
        {
            host = new(_options.DataDirectory, id);
            // Long before the lead can start it in its sandbox.
            _ = Task.Run(() => { if (!StandbyCommand.Prepare(CliPath)) Diagnostics.Log("teams: sic could not be run once for " + id); });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Diagnostics.Log($"teams: {id} can have no waiting command: " + exception.Message);
        }
        return new(host, () => SeeAgyAsync(lead), () => _paneTeams.GetValueOrDefault(id)?.LeadRests == true, after => QueueWakeScan(id, after),
            stopped: () => _paneTeams.GetValueOrDefault(id)?.Stop.Last,
            held: hold => Diagnostics.Log($"teams: {id}, what holds a wake: {hold.Reason ?? "nothing"} (turn={hold.State?.ToString() ?? "not certain"}, standby={hold.Standby}, waiting={hold.Waiting}, rests={hold.Rests})"));
    }

    /// <summary>The conversation an Antigravity lead is in, only where that is certain, and how its last turn stands by its transcript.</summary>
    private async Task<AgySeen?> SeeAgyAsync(SessionPane lead)
    {
        if (_paneTeams.GetValueOrDefault(lead.Descriptor.Id) is not { } team) return null;
        try
        {
            await LearnLeadProcessAsync(lead, team);
            var pane = lead.Descriptor with { SessionId = team.Conversation.SessionId ?? lead.Descriptor.SessionId };
            var (data, launchedAt, process, others, mark) = (_options.DataDirectory, team.LaunchedAt, lead.AgentProcess, OtherSessionsOf(lead), team.LeadMark);
            return await Task.Run(() => LeadSession.Current(pane, "agy", data, launchedAt, process, others, mark, certain: true) is { } session
                ? AgySeen.Read(pane.HistoryDirectory, session, data, pane.Id, launchedAt) : (AgySeen?)null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The settings of an Antigravity lead's launch with the permission for the one command (<see cref="AgyStandby.AllowCommand"/>), so it is
    /// not asked about in Accept edits, and to read what it needs in agy's sandbox (<see cref="AgyStandby.SandboxReads"/>); <paramref name="settings"/> as they are when the user's own cannot be read. Off the window's thread.
    /// </summary>
    private string? StandbySettings(AgentDefinition agent, string? settings)
    {
        try
        {
            var file = Path.Combine(agent.HistoryDirectory, "settings.json");
            return AgyStandby.AllowCommand(settings, File.Exists(file) ? File.ReadAllText(file) : null, AgyStandby.SandboxReads(UserProfile, _options.DataDirectory, CliFolder)) ?? settings;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return settings; }
    }

    /// <summary>What <paramref name="leadId"/> has open with its sub-agents now, where it is now, for its carrier (<see cref="IWakeCarrier.Tell"/>).</summary>
    private LeadWork LeadWorkOf(string leadId, PaneTeam team, SessionPane lead) => new(
        TeamWake.HoldsAfterTurn(WakeFactsOf(leadId, team, lead) with { Carrier = null, Failed = false, Unverified = false, Stopped = false }, team.WakeLedger, DateTimeOffset.UtcNow) is null,
        [.. _paneTeams.Where(entry => entry.Value.LeadId == leadId && entry.Value.Turns is not null && PaneById(entry.Key) is { Closing: false })
            .SelectMany(entry => entry.Value.Turns!.PendingTurns.Where(pending => !WaitAny.Ended(pending.Status)).Select(pending => new WakeKey(entry.Key, entry.Value.Generation, pending.Turn.Id)))],
        [.. ReadyResultsOf(leadId).Where(result => !result.Value.Restored).Select(result => result.Key), .. AttentionOf(leadId)],
        key => IsHere(leadId, team, key.ChildPaneId));

    /// <summary><paramref name="answer"/> to a lead's <paramref name="method"/>, with what the lead must do itself so that it can be woken (<see cref="IWakeCarrier.NoteAsync"/>). Its carrier knows what it has open before the lead reads it.</summary>
    private Task<JsonNode?> WithWakeNoteAsync(string leadId, string method, JsonNode? answer) =>
        method is not (TeamProtocol.List or TeamProtocol.Spawn or TeamProtocol.Send or TeamProtocol.Wait) || answer is not JsonObject said ? Task.FromResult(answer) : OnUi<JsonNode?>(async () =>
        {
            if (_paneTeams.GetValueOrDefault(leadId) is not { LeadId: null, Carrier: { } carrier } team || PaneById(leadId) is not { } lead) return said;
            try
            {
                carrier.Tell(LeadWorkOf(leadId, team, lead));
                TeamProtocol.WithWakeNote(said, await carrier.NoteAsync());
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log($"teams: the look at {leadId} before its answer failed: " + exception.Message); }
            return said;
        });
}
