using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// A Codex lead's wake by Codex's own queue (<see cref="CodexCarrier"/>), with nothing typed: what this window knows of the pane, handed to the carrier off its thread, and
/// what became of the wake, handed back on it. Which results a wake is for, and when, is the wake scan's to decide.
/// </summary>
internal sealed partial class MainWindow
{
    private CodexCarrier? _codexCarrier;

    /// <summary>What Codex itself showed of the session a lead's launch is in: its titles, and its last tool call.</summary>
    /// <param name="launch">The launch's own token, which a Codex that ends by itself leaves as it is.</param>
    private sealed class CodexSeen(CancellationToken launch)
    {
        public CancellationTokenSource Ends { get; } = CancellationTokenSource.CreateLinkedTokenSource(launch);
        public CodexPaneTitle Title { get; } = new();
        public CodexCall? Called { get; set; }
    }

    /// <summary>By the launch, so a new one begins with nothing.</summary>
    private readonly ConditionalWeakTable<PaneTeam, CodexSeen> _codexSeen = [];

    private CodexCarrier CodexCarrierNow => _codexCarrier ??= new(new CodexWakes(_options.DataDirectory));

    private CodexSeen? CodexSeenOf(string paneId) => _paneTeams.GetValueOrDefault(paneId) is { Tool: "codex", LeadId: null, Equipped: true } team ? CodexSeenBy(team) : null;

    private CodexSeen CodexSeenBy(PaneTeam team) => _codexSeen.GetValue(team, made => new(made.TokenLifetime.Token));

    private void WireCodexWake(SessionPane pane)
    {
        pane.TitleReported += (source, title) =>
        {
            if (CodexSeenOf(source.Descriptor.Id) is not { Title: var shown }) return;
            var before = shown.LeftAt;
            shown.Titled(title, DateTimeOffset.UtcNow);
            if (shown.LeftAt is { } left && left != before) (_paneTeams[source.Descriptor.Id].Carrier as CodexLead)?.Left();
        };
        pane.ProgramReported += (source, status) => { if (status is { Id: null, State: ProgramState.Working }) CodexSeenOf(source.Descriptor.Id)?.Title.TurnBegan(); };
        // A wake left in the queue would begin a turn wherever the session is resumed next.
        pane.ProcessExited += (source, run) => { if (TeamEndedWith(source, run) is { Tool: "codex", LeadId: null, Equipped: true } team) CodexSeenBy(team).Ends.Cancel(); };
    }

    /// <summary>Takes what Codex said of itself out of a call's parameters, before any tool reads them; kept for a lead, as far as it tells of the pane. On any thread.</summary>
    private CodexCall? TakeCodexCall(string paneId, JsonObject parameters)
    {
        if (CodexCall.Take(parameters, DateTimeOffset.UtcNow) is not { } call) return null;
        DispatcherQueue.TryEnqueue(() => { if (CodexSeenOf(paneId) is { } seen) seen.Called = CodexCall.OfPane(seen.Called, call); });
        return call;
    }

    /// <summary>The lead's pane as the carrier takes it; null for a lead that is no Codex of this PC's started with SicTerm's tools.</summary>
    private CodexPane? CodexPaneOf(PaneTeam team, SessionPane lead) => team is { Tool: "codex", LeadId: null, Equipped: true, LeadMark: { } mark } && lead.Descriptor.Host is null
        && CodexSeenBy(team) is var seen
        ? new(lead.Descriptor.HistoryDirectory, mark, team.LaunchedAt, team.LinkGuessed ? null : lead.Descriptor.SessionId, seen.Title.LeftAt, OtherSessionsOf(lead), seen.Called)
        : null;

    /// <summary>The carrier of a Codex lead's launch, made with it.</summary>
    private CodexLead CodexCarrierOf(SessionPane lead)
    {
        CodexLead? carrier = null;
        return carrier = new(CodexCarrierNow, () => _paneTeams.GetValueOrDefault(lead.Descriptor.Id) is { } team && ReferenceEquals(team.Carrier, carrier)
            && lead is { IsRunning: true, Terminal.ProcessId: { } shell } && AgentInPane(lead.Descriptor) is { } agent && CodexPaneOf(team, lead) is { } pane && lead.CurrentRunKey is var run
            // Looked for off the window's thread: in the shell of that run, never by a process id that another has by then.
            ? new(pane, () => lead.IsCurrentRun(run) ? CodexProgram.Of(shell, agent) : null, CodexSeenBy(team).Ends.Token) : null, () => _closing, words => Diagnostics.Log("teams: " + words));
    }

    /// <summary>
    /// Before SicTerm resumes a Codex session: takes back the wakes left in its queue, which would begin a turn by themselves (<see cref="CodexCarrier.WithdrawAllAsync"/>). Not
    /// while another pane runs the session, whose wake it is. The resume waits for it a few seconds at most, and goes on whatever came of it.
    /// </summary>
    private async Task ClearCodexQueueAsync(SessionPane pane, AgentDefinition agent, string session)
    {
        if (agent.ToolId != "codex" || agent.Host is not null
            || AllPanes.Any(other => other != pane && other.IsRunning && (other.Descriptor.SessionId == session || _paneTeams.GetValueOrDefault(other.Descriptor.Id)?.Conversation.SessionId == session))) return;
        var carrier = CodexCarrierNow;
        var found = _detection.GetValueOrDefault(agent.Id) is { Available: true } detected ? detected.Path : null;
        try { await Task.Run(() => carrier.WithdrawAllAsync(session, AgentLaunchBuilder.HistoryVariable(agent), CodexCarrier.ResumeWaits, () => CodexQueue.ProgramsOf(agent, found))); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("teams: the wakes left in Codex's queue were not looked at: " + exception.Message); }
    }
}
