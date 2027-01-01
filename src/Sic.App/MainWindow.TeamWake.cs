using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// The one place that wakes leads (<see cref="TeamWake"/>), whichever their agent: while Settings → SicTeams → Wake leads when teammates finish is on, or as the
/// user clicks Resume lead, a lead with ready results no <c>wait</c> has taken is woken once for them, by its own carrier (<see cref="IWakeCarrier"/>). Every change
/// that may matter asks for a look, and while results are ready one is taken every few seconds: nothing else is timed, and nothing is typed.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The lead's <c>wait</c> calls in flight on each result: a result a wait is on is never woken for. Thread-safe.</summary>
    private readonly WakeWaits _wakeWaits = new();

    /// <summary>How often a lead with results ready is looked at, and how long after nothing could be sent.</summary>
    private static readonly TimeSpan WakeLookEvery = TimeSpan.FromSeconds(10), WakeRetryAfter = TimeSpan.FromSeconds(60);

    private readonly ClaudeUserLog _claudeUsers = new();

    /// <summary>The lead's own way to be woken; null for one SicTerm cannot wake.</summary>
    private IWakeCarrier? WakeCarrierOf(SessionPane lead, string tool) => lead.Descriptor.Host is not null ? null : tool switch
    {
        "claude" => new LeadWaiters(lead.Descriptor.SessionId, report => TranscriptTail.ClaudeTranscript(lead.Descriptor.HistoryDirectory, report.Session, report.Transcript) is { } source ? TranscriptTail.ClaudeRest(source) : LeadRest.Unknown,
            user: report => TranscriptTail.ClaudeTranscript(lead.Descriptor.HistoryDirectory, report.Session, report.Transcript) is { } source ? _claudeUsers.Of(source.Path) : default),
        "codex" => CodexCarrierOf(lead),
        "opencode" => OpenCodeCarrier(lead),
        "agy" => AgyCarrierOf(lead),
        _ => null
    };

    /// <summary>A pane is about to close or be asked to exit: nothing wakes it again.</summary>
    private void RetireWake(SessionPane pane)
    {
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { } team) return;
        team.Safety.Retire();
        team.Carrier?.Retire();
        if (team.LeadId is null) UpdateWatchBar();
        else if (_paneTeams.ContainsKey(team.LeadId)) QueueWakeScan(team.LeadId);
    }

    /// <summary>The lead's session changed under it (followed to another, linked, or found anew): no wake goes on what was seen of the old one.</summary>
    private void LeadSessionChanged(string paneId)
    {
        SettleTasks(paneId);
        if (_paneTeams.GetValueOrDefault(paneId) is not { LeadId: null } team) return;
        // Its carrier's word goes first for them, and may be older than this: it looks again. So it does for a fresh lead whose sub-agents wait for the name of its conversation, where nothing else may ask.
        if (team.Carrier is not null && (team.Transfer is { IsPending: true } || PaneById(paneId)?.Descriptor.Tasks is { Tasks.Count: > 0 })) _ = SeeConversationAsync(paneId, always: true);
        team.Safety.Bump();
        team.Hooks?.InSession(PaneById(paneId)?.Descriptor.SessionId);
        QueueWakeScan(paneId);
    }

    /// <summary>The lead's sub-agents with turns, as a stamp names them.</summary>
    private List<(string Id, ChildTurns Turns)> WakeChildrenOf(string leadId) =>
        [.. _paneTeams.Where(entry => entry.Value.LeadId == leadId && entry.Value.Turns is not null).Select(entry => (entry.Key, entry.Value.Turns!))];

    /// <summary>A lead's own root report: its raw state, before presence turns a selected pane's error into idle.</summary>
    private void LeadReported(string leadId, PaneTeam team, ProgramState state)
    {
        team.Stop.Reported(state, PaneById(leadId)?.UserInput.EscapeAt, DateTimeOffset.UtcNow);
        var rests = state is ProgramState.Idle or ProgramState.Done;
        if (rests && !team.LeadRests) team.LeadRestedAt = DateTimeOffset.UtcNow;
        if (state == ProgramState.Error && !team.LeadFailed) team.LeadFailedAt = DateTimeOffset.UtcNow;
        (team.LeadRests, team.LeadFailed) = (rests, state == ProgramState.Error);
        // Until its carrier is asked again.
        if (state == ProgramState.Working) team.CarrierHold = new(WakeReason.Working);
        if (!rests) team.Safety.Bump();
        QueueWakeScan(leadId);
    }

    /// <summary>Whether the lead is in a turn. One at rest whose background task goes on reports work too, and its carrier knows better.</summary>
    private static bool LeadBusy(PaneTeam team, SessionPane lead) =>
        lead.PresenceState == PaneState.Working && (team.Carrier is null || team.CarrierHold?.Reason == WakeReason.Working);

    /// <summary>Looks at <paramref name="leadId"/> for a wake, now or after <paramref name="after"/>.</summary>
    private void QueueWakeScan(string leadId, TimeSpan after = default)
    {
        if (_paneTeams.GetValueOrDefault(leadId) is not { LeadId: null } team) return;
        if (after > TimeSpan.Zero) LookLater(team, after, () => QueueWakeScan(leadId));
        else DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = ScanWakeAsync(leadId));
    }

    /// <summary>Runs <paramref name="look"/> on the window's thread after <paramref name="after"/>, unless the team's launch ends first.</summary>
    private void LookLater(PaneTeam team, TimeSpan after, Action look)
    {
        var retired = team.TokenLifetime.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(after, retired).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            DispatcherQueue.TryEnqueue(() => { if (!_closing) look(); });
        });
    }

    /// <summary>
    /// Whether <paramref name="team"/> is still the lead's live team in <paramref name="lead"/>: a relaunch cancels the old team's token as it makes the new one,
    /// which carries the wake ledger on, and a scan of another launch must never charge that.
    /// </summary>
    private bool WakeTeamLive(string leadId, PaneTeam team, SessionPane lead) =>
        !_closing && ReferenceEquals(_paneTeams.GetValueOrDefault(leadId), team) && ReferenceEquals(PaneById(leadId), lead) && !team.TokenLifetime.IsCancellationRequested;

    /// <summary>Whether <paramref name="childId"/>'s results are for the conversation <paramref name="team"/>'s lead is in, or which one that is is not certain now.</summary>
    private bool IsHere(string leadId, PaneTeam team, string childId)
    {
        LearnConversation(leadId, team);
        return _paneTeams.GetValueOrDefault(childId) is { } child && TeamWake.NotHere(child.LeadConversation, team.Carrier?.Conversation) is null;
    }

    /// <summary>A lead's conversation may be certain only after its first answer from SicTerm: its sub-agents started before learn it now (<see cref="TeamWake.StartedIn"/>).</summary>
    private void LearnConversation(string leadId, PaneTeam team)
    {
        if (team.Carrier?.Conversation is not { } now) return;
        // First of all: a fresh lead's agent has named its conversation, and what went over to it is that one's, whatever was typed there meanwhile. Until it has, the word is of the one before.
        if (team.Transfer is { IsPending: true } && !BindTransfer(leadId, team, now)) return;
        foreach (var wait in _waitCalls.Where(wait => wait.Lead == leadId).ToArray()) wait.See(now);
        if (!RecordsHeld) SettleTasks(leadId);
        var learned = false;
        foreach (var child in _paneTeams.Values.Where(child => child.LeadId == leadId && child.LeadConversation is null))
            learned |= (child.LeadConversation = TeamWake.StartedIn(null, now, child.LaunchedAt, child.LeadLaunch == team.Generation, team.LeadRests || team.LeadFailed,
                team.LeadFailedAt > team.LeadRestedAt || team.LeadRestedAt is null ? team.LeadFailedAt : team.LeadRestedAt, SubmittedSince(leadId, DateTimeOffset.MinValue), team.Carrier.TurnToldAt)) is not null;
        // Known from now on after a restart too.
        if (learned) QueueTeamNote(leadId);
    }

    /// <summary>Before a call that rests on whose a sub-agent or a list of tasks is: where the lead is now, by its carrier, which may have it from its agent's records alone.</summary>
    /// <param name="always">Without a sub-agent too: one is started, which is to be this conversation's, or it is about the tasks.</param>
    private async Task SeeConversationAsync(string leadId, bool always = false)
    {
        if (_paneTeams.GetValueOrDefault(leadId) is not { LeadId: null, Carrier: not null } team || !always && !_paneTeams.Values.Any(child => child.LeadId == leadId)) return;
        var run = RunOf(leadId);
        await AskCarrierAsync(team);
        // What the carrier of the run before says is not where the pane is now.
        if (!Restarted(leadId, run)) LearnConversation(leadId, team);
    }

    /// <summary>Where a lead's pane is by what is known now; null when it is not.</summary>
    private string? LeadIsIn(string leadId) => _paneTeams.GetValueOrDefault(leadId)?.Carrier?.Conversation;

    /// <summary>A lead's call arrived. On the UI thread, before anything is awaited.</summary>
    /// <param name="named">What Codex says of the call: the session it is of.</param>
    private LeadCall Arrived(string leadId, CodexCall? named = null) => new(leadId, LeadIsIn(leadId), named?.Session)
    {
        ByUser = CodexSeenOf(leadId) is { } seen && named?.IsWherePaneIs(seen.Called, seen.Title.LeftAt) == true, Input = PaneById(leadId)?.UserInput.Count ?? 0
    };

    /// <summary>The looks at the lead before a call are over: whose call it is, is settled (<see cref="LeadCall.Settle"/>).</summary>
    private void Settle(LeadCall call) =>
        // Claude Code's hooks and OpenCode's plugin say at once where the pane is, so what was known as the call arrived was so. The others' records are only looked at now and then:
        // there, a pane goes on by what the user enters in it.
        call.Settle(LeadIsIn(call.Lead), mayHaveMoved: _paneTeams.GetValueOrDefault(call.Lead)?.Carrier is LeadWaiters or OpenCodeLink || PaneById(call.Lead)?.UserInput.Count != call.Input);

    /// <summary>Whether <paramref name="child"/> is known to be of another conversation than <paramref name="call"/>, for every tool (<see cref="LeadCall.IsElsewhere"/>).</summary>
    private bool IsElsewhere(LeadCall call, PaneTeam child) => call.IsElsewhere(child.LeadConversation, LeadIsIn(call.Lead));

    /// <summary>Whether the pane went on without the conversation of <paramref name="call"/>.</summary>
    private bool LeftBehind(LeadCall call) => call.LeftBehind(LeadIsIn(call.Lead));

    /// <summary>Before a result is told, of a sub-agent closed meanwhile too.</summary>
    /// <exception cref="TeamRefusal">It is another conversation's.</exception>
    private void CheckConversation(LeadCall call, PaneTeam child)
    {
        if (IsElsewhere(call, child)) throw TeamPolicy.Elsewhere.ToRefusal();
    }

    /// <summary>Everything a wake of the lead is decided from, as it stands now, with what its carrier last said and what its budget last was.</summary>
    /// <param name="prompts">With the prompts it is to be told of (<see cref="ChildTurns.Attention"/>), which are no results.</param>
    private WakeFacts WakeFactsOf(string leadId, PaneTeam team, SessionPane lead, bool prompts = true)
    {
        LearnConversation(leadId, team);
        return new WakeFacts
        {
            DirectionOn = _preferences.AllowAgentTeams, AutoWakeOn = _preferences.TeamAutoWake, WakesPerHour = TeamLimitsNow.WakesPerHour,
            Directs = team is { Equipped: true, DirectOn: true } && TeamCallerOf(leadId) is { } caller && TeamPolicy.Lead(_preferences.AllowAgentTeams, caller).Allowed,
            Tools = team.Tools?.Verdict, LeadRunning = lead.IsRunning, Closing = team.Safety.Retired || lead.Closing,
            Blocked = lead.PresenceState == PaneState.Blocked, Failed = team.LeadFailed,
            Carrier = team.Carrier is null ? new(WakeReason.AttendedOnly) : team.CarrierHold, Budget = team.WakeBudget,
            Says = team.LeadRests ? DateTimeOffset.UtcNow - team.LeadRestedAt >= HeldResults.After ? LeadSays.Rests : LeadSays.Nothing : lead.Presence.Reported == ProgramState.Working ? LeadSays.Works : LeadSays.Nothing
        }.In(team.Carrier?.Conversation, team.WakeLedger, [.. ReadyResultsOf(leadId).Select(result => (result.Key, result.Value.Restored, _paneTeams.GetValueOrDefault(result.Key.ChildPaneId)?.LeadConversation)),
            .. prompts ? AttentionOf(leadId).Select(key => (key, false, _paneTeams.GetValueOrDefault(key.ChildPaneId)?.LeadConversation)) : []]);
    }

    /// <summary>The prompts of <paramref name="leadId"/>'s sub-agents it is to be woken for, each with a key of its own beside its turn's; none of a turn it waits on, whose wait tells it.</summary>
    private List<WakeKey> AttentionOf(string leadId)
    {
        var keys = new List<WakeKey>();
        foreach (var (id, child) in _paneTeams)
            if (child.LeadId == leadId && !child.Safety.Retired && child.Turns?.Attention is { } attention && PaneById(id) is { Closing: false }
                && !_wakeWaits.Contains(new WakeKey(id, child.Generation, attention.Turn))) keys.Add(new WakeKey(id, child.Generation, attention.Key));
        return keys;
    }

    /// <summary>What the lead's carrier says now, kept with the lead.</summary>
    /// <param name="budget">The plan's budget is read too (<see cref="LeadWake.AskAsync"/>).</param>
    /// <param name="restedAt">With usage limits hidden, the earliest reading of it that counts.</param>
    private async Task AskCarrierAsync(PaneTeam team, bool budget = false, DateTimeOffset? restedAt = null)
    {
        if (team.Carrier is not { } carrier) return;
        try { team.CarrierHold = await team.Wake.AskAsync(carrier, team.TokenLifetime.Token, budget ? () => WakeBudgetAsync(team.Tool, carrier.Model, restedAt) : null); }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            team.CarrierHold = new(WakeReason.TranscriptUnknown);
            Diagnostics.Log("teams: whether a lead can be woken could not be told: " + exception.Message);
        }
    }

    /// <summary>One scan at a time per lead; a scan asked for meanwhile runs once it is done.</summary>
    /// <param name="pressed">The user clicked Resume lead.</param>
    private async Task ScanWakeAsync(string leadId, bool pressed = false)
    {
        if (_paneTeams.GetValueOrDefault(leadId) is not { LeadId: null, Equipped: true } team || PaneById(leadId) is not { } lead) return;
        team.WakePressed |= pressed;
        team.WakeRescan = true;
        if (team.WakeScanning) return;
        team.WakeScanning = true;
        var stale = 0;
        var run = lead.CurrentRunKey;
        try
        {
            while (team.WakeRescan && lead.IsCurrentRun(run) && WakeTeamLive(leadId, team, lead))
            {
                (team.WakeRescan, pressed, team.WakePressed) = (false, team.WakePressed, false);
                // Taken before anything is asked or read: what changes meanwhile sets it aside, and stops a wake about to go.
                var (children, safety) = (WakeChildrenOf(leadId), team.Safety);
                var stamp = WakeStamp.Take(safety, _wakeWaits, children, leadId);
                team.Carrier?.Tell(LeadWorkOf(leadId, team, lead));
                if (PendingOf(leadId).Any(pending => pending != ChildPending.None)) await AskCarrierAsync(team, budget: !pressed && _preferences.TeamAutoWake, team.LeadRestedAt);
                if (!lead.IsCurrentRun(run) || !WakeTeamLive(leadId, team, lead))
                {
                    team.WakePressed |= pressed;
                    return;
                }
                if (!stamp.Holds(safety, _wakeWaits, WakeChildrenOf(leadId)))
                {
                    // At once a few times, then after a pause, so that a lead or sub-agent that keeps changing never spins this.
                    team.WakePressed |= pressed;
                    if (++stale <= 3) team.WakeRescan = true;
                    else QueueWakeScan(leadId, TimeSpan.FromSeconds(2));
                    continue;
                }
                var now = DateTimeOffset.UtcNow;
                // Only here: the answers above may be what links the pane to the conversation it is in.
                var place = lead.CurrentStamp;
                var facts = WakeFactsOf(leadId, team, lead);
                UpdateWatchBar();
                if (facts.Ready.Count > 0) LookWhileReady(leadId, team);
                if (!pressed && team.WakeRetryAt > now) continue;
                var decision = team.Wake.Evaluate(facts, now, pressed);
                if (pressed && decision.Hold is { } hold) Diagnostics.Log($"teams: Resume lead for {leadId} held: {hold.Words}");
                if (decision.DueAt is { } due) QueueWakeScan(leadId, due - now + TimeSpan.FromMilliseconds(1));
                if (decision.Wake is { } wake) await SendWakeAsync(leadId, team, wake, () => lead.IsCurrentStamp(place) && !safety.Retired && !team.TokenLifetime.IsCancellationRequested
                    && TeamWake.SameConversation(team.Carrier?.Conversation, wake.Conversation) && stamp.Holds(safety, _wakeWaits, children));
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log($"teams: wake scan for {leadId} failed: " + exception.Message); }
        finally
        {
            team.WakeScanning = false;
            // A launch makes the team's record before its process: a look begun in between is of the run before, and one is taken of this.
            if (!lead.IsCurrentRun(run) && WakeTeamLive(leadId, team, lead)) QueueWakeScan(leadId);
        }
    }

    /// <summary>While results are ready, what holds them may go without an event to say so: looked at again, one look at a time.</summary>
    private void LookWhileReady(string leadId, PaneTeam team)
    {
        if (team.WakeLook) return;
        team.WakeLook = true;
        LookLater(team, WakeLookEvery, () => { team.WakeLook = false; QueueWakeScan(leadId); });
    }

    /// <summary>Gives the lead's carrier a wake. One that was not sent leaves its results free; one that may have been is never sent again.</summary>
    private async Task SendWakeAsync(string leadId, PaneTeam team, WakeBatch wake, Func<bool> still)
    {
        string? unsent = null;
        var children = _paneTeams.ToDictionary(entry => entry.Key, entry => entry.Value);
        var results = wake.Keys.Where(key => children.GetValueOrDefault(key.ChildPaneId)?.Turns is not null).Select(key => (Child: children[key.ChildPaneId], key.TurnId)).ToList();
        Diagnostics.Log($"teams: waking {leadId} for {wake.Keys.Count} results{(wake.Message.Pressed ? ", on a click" : "")}");
        try { unsent = await team.Carrier!.WakeAsync(wake.Message, still, state => DispatcherQueue.TryEnqueue(() => WakeBecame(leadId, team, wake, state)),
            () => team.DirectOn && _preferences.AllowAgentTeams && results.Exists(result => !result.Child.Safety.Retired && result.Child.Turns!.StillOwed(result.TurnId))); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Diagnostics.Log($"teams: whether {leadId} was woken is not known: " + exception.Message);
            WakeBecame(leadId, team, wake, WakeState.NotTaken);
        }
        if (unsent is null) return;
        Diagnostics.Log($"teams: {leadId} was not woken: {WakeReason.Words(unsent)}");
        team.Wake.GiveBack(wake);
        if (unsent == WakeReason.EvidenceChanged) { QueueWakeScan(leadId, TimeSpan.FromSeconds(1)); return; }
        (team.CarrierHold, team.WakeRetryAt) = (new(unsent), DateTimeOffset.UtcNow + WakeRetryAfter);
        UpdateWatchBar();
    }

    /// <summary>What became of a wake, once in Team Comms and in the log.</summary>
    private void WakeBecame(string leadId, PaneTeam team, WakeBatch wake, WakeState state)
    {
        if (_closing) return;
        if (!team.Wake.Became(wake, state))
        {
            // Its results may be waiting still, a relaunch of the lead's too, which has the same ledger.
            if (state == WakeState.Withdrawn) QueueWakeScan(leadId);
            return;
        }
        var taken = state == WakeState.Taken;
        var words = taken ? TeamCommsLog.WakeSentWords(wake.Keys.Count) : "Auto-wake stopped: " + WakeReason.Words(state == WakeState.Stopped ? WakeReason.Stopped : WakeReason.NotTaken) + ".";
        Diagnostics.Log($"teams: {leadId}, {wake.Message.Id}: {words}");
        _comms.Add(leadId, CommsKind.Wake, leadId, "", words, via: "host auto-wake", detail: taken ? WakeDetail.Sent : WakeDetail.NotTaken);
        if (taken) team.CarrierHold = new(WakeReason.Working);
        // The word of a turn may be here before the pane shows one: until then the results it is for would be shown once more.
        if (!taken) LookAtHeldResults(leadId);
        UpdateWatchBar();
        QueueWakeScan(leadId);
    }

    /// <summary>The conversations of every other pane, which are not <paramref name="lead"/>'s.</summary>
    private HashSet<string> OtherSessionsOf(SessionPane lead) =>
        AllPanes.Where(other => other != lead)
            .SelectMany(other => new[] { other.Descriptor.SessionId, _paneTeams.GetValueOrDefault(other.Descriptor.Id)?.Conversation.SessionId })
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A Claude Code or Antigravity lead launched with SicTerm's status line learns its process from its own reading, whether or
    /// not the usage meter is shown now: the reading of the pane's own session that names the pane, as <see cref="ContextWrittenAsync"/> takes it.
    /// </summary>
    private async Task LearnLeadProcessAsync(SessionPane lead, PaneTeam team)
    {
        if (!team.StatusLineAtLaunch || team.Tool is not ("claude" or "agy") || lead.Descriptor.SessionId is not { } session) return;
        var data = _options.DataDirectory;
        var stamp = lead.CurrentStamp;
        var reading = await Task.Run(() => ClaudeStatusLine.ReadContext(data, session));
        if (lead.IsCurrentStamp(stamp)) LearnLeadProcess(lead, team, reading);
    }

    /// <summary>
    /// A lead's process, from a reading of its own session that names its pane, written during this launch and newer than the one
    /// it was last learned from: a reading of an earlier launch is never taken, and a later process (the session resumed in a new
    /// one) replaces an earlier, so an obsolete process is never kept.
    /// </summary>
    private static void LearnLeadProcess(SessionPane lead, PaneTeam team, ContextReading? reading)
    {
        if (lead.IsRunning && PaneOrigin.Tells(lead.Descriptor.Id, lead.Descriptor.SessionId, reading, team.LaunchedAt, team.ProcessReadAt))
        {
            team.ProcessReadAt = reading!.ReadAt;
            lead.AgentProcess = reading.AgentProcess;
        }
    }

    /// <summary>
    /// The lead's own plan budget for a wake, read from the kept readings on disk each time (whether or not the usage bar shows
    /// or its watchers run), the newer of that and the reading SicTerm holds; Antigravity's usage groups loaded when unknown.
    /// A kept file that is missing, cannot be read or holds no reading is a failed refresh: Unknown, never the held reading in its
    /// place (<see cref="TeamBudget.Refreshed"/>). ChatGPT's reading counts only from Codex's present login, read now and published
    /// through the account gate as every refresh is (<see cref="PublishChatGpt"/>), so the account's start stays where it was first
    /// seen: a login file that cannot be read, or another refresh publishing an account meanwhile, leaves no reading. Fails closed
    /// (<see cref="TeamBudget.Evaluate"/>).
    /// </summary>
    private async Task<WakeBudget> WakeBudgetAsync(string tool, string? model, DateTimeOffset? restedAt)
    {
        var budgets = _preferences.TeamBudgets;
        if (TeamBudget.PlanOf(tool, TeamBudget.ModelProvider(model)) is not { } plan || TeamBudget.Clamp(budgets.GetValueOrDefault(plan)) is null)
            return TeamBudget.Evaluate(tool, model, budgets, _limitReadings, null, DateTimeOffset.UtcNow);
        if (plan == GeminiPlan && (_keptAgyGroups is null || _keptAgyGroups.Stale(DateTimeOffset.UtcNow)) && !_closing) await ReadKeptAgyGroupsAsync();
        var data = _options.DataDirectory;
        var codexHome = LocalAgentOf("codex")?.HistoryDirectory;
        // Taken before anything is read, as every ChatGPT refresh takes it (PlanAccountGate).
        var (started, known) = (_chatGptAccount.Generation, _chatGptAccount.Current);
        var now = DateTimeOffset.UtcNow;
        var (read, disk, key, account) = await Task.Run(() =>
        {
            LimitReading? reading = null;
            try
            {
                switch (plan)
                {
                    case ClaudePlan: return (ClaudeStatusLine.TryRead(data, out reading), reading, (string?)null, (PlanAccount?)null);
                    case GeminiPlan: return (AgyStatusLine.TryRead(data, out reading), reading, null, null);
                    case ChatGptPlanId:
                        // The account Codex is logged in as now, read and known: nothing less says whose reading is whose.
                        var key = codexHome is null ? null : CodexAccount.ReadKey(codexHome);
                        var account = key is null ? null : CodexAccount.Observe(known, data, codexHome!, now);
                        return (ChatGptPlan.TryRead(data, out reading), reading, key, account);
                    default: return (KeptRead.Missing, null, null, null);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return (KeptRead.Unreadable, null, null, null); }
        });
        LimitReading? latest;
        if (plan == ChatGptPlanId)
        {
            // Another refresh published another account while this one read: whose reading this is cannot be told.
            if (read != KeptRead.Valid || key is null || account is null || account.IsUnreadable || _chatGptAccount.Generation != started) return WakeBudget.Unknown;
            // Published as any refresh publishes it, on this thread with the generation just checked: the account it observed
            // becomes the current one, its start kept where it was first seen, so the readings since count on the next look too.
            if (PublishChatGpt(started, account, null)) RenderLimits();
            var current = _chatGptAccount.Current;
            // The account known before this refresh: a held reading counts only while the login is the same one, so a previous
            // account's reading never survives a change published just now.
            latest = TeamBudget.ChatGptReading(key, current, known, read, disk, _limitReadings.GetValueOrDefault(plan), _chatGptHeld.Owner);
        }
        else latest = TeamBudget.Refreshed(read, disk, _limitReadings.GetValueOrDefault(plan));
        var readings = new Dictionary<string, LimitReading>(StringComparer.Ordinal);
        if (latest is not null) readings[plan] = latest;
        return TeamBudget.Evaluate(tool, model, budgets, readings, plan == GeminiPlan ? KeptAgyGroups() : null, DateTimeOffset.UtcNow,
            showUsageLimits: _preferences.ShowUsageLimits, restedAt: restedAt);
    }

    /// <summary>Any switch a wake depends on changed: every lead is looked at again.</summary>
    private void WakeSwitchesChanged()
    {
        UpdateWatchBar();
        foreach (var (id, team) in _paneTeams.Where(entry => entry.Value.LeadId is null).ToArray())
        {
            team.Safety.Bump();
            if (!_preferences.AllowAgentTeams) team.Carrier?.TakeBack();
            QueueWakeScan(id);
        }
    }

    /// <summary>Settings → SicTeams → Wake leads when teammates finish turned on or off.</summary>
    private void SetTeamAutoWake(bool on)
    {
        _preferences.TeamAutoWake = on;
        SavePreferences();
        WakeSwitchesChanged();
    }

    /// <summary>Settings → SicTeams → Wake leads when teammates finish: its (i), the facts of what it does.</summary>
    private string WakeCaption =>
        "Auto-wake (off by default)\nWakes an idle lead when sub-agent results are ready, without typing into its pane or touching your draft text.\n\n" +
        "Limits\nUp to " + TeamLimitsNow.WakesPerHour + " wakes per hour per lead (Wakes / hour in Limits & plan budgets), paused at plan budget limits, and never repeated for the same results.\n\n" +
        "After Esc, a lead stays paused until you message it.\n\n" +
        "Manual resume\nUncollected results show a Resume lead button after a minute (works even with auto-wake off, after Esc, or over limits).";

    /// <summary>A lead's sub-agents that count toward its running limit, those being started among them.</summary>
    private int RunningChildrenOf(string leadId, PaneTeam team) => team.Reserved + _paneTeams.Count(entry => entry.Value.LeadId == leadId
        && (entry.Value.Launching || PaneById(entry.Key) is { IsRunning: true } && entry.Value.Turns?.State != ChildState.Exited));

    /// <summary>The line that other approved work may start beside this lead's sub-agents, as things stand now (<see cref="ParallelWork.Note"/>).</summary>
    private string? ParallelNoteOf(LeadCall call)
    {
        // A start from another conversation than the pane's is refused.
        if (LeftBehind(call)) return null;
        var leadId = call.Lead;
        var working = _paneTeams.Count(entry => entry.Value.LeadId == leadId && PaneById(entry.Key) is { IsRunning: true } && ParallelWork.AtWork(entry.Value.Turns?.State));
        // SlotOf refuses a pane that may not direct, too.
        return ParallelWork.Note(true, working, SlotOf(leadId), TasksFor(call).Ready);
    }

    /// <summary>A wait's answer as its lead gets it, reminded of other approved work by the turn's first still_working that may be, and with the tasks that wait on its sub-agent's once it is done.</summary>
    private JsonObject WaitReply(LeadCall call, PaneTeam child, WaitAnswer answer)
    {
        var reminder = answer.Status == WaitAnswer.StillWorking ? child.Parallel.ForWait(answer.Turn, ParallelNoteOf(call)) : null;
        var tasks = TasksFor(call);
        var reply = TeamProtocol.WithTaskNote(TeamProtocol.WaitJson(answer, child.Turns!.Control, reminder), tasks.DependentsNote(pane => _paneTeams.GetValueOrDefault(pane) == child));
        return LeadTaskList.WithTitles(reply, reminder, tasks.Ready);
    }

    /// <summary>What spawn and send answer with once a turn began: what comes next, the reminder of other approved work before it, and whether to call ls again.</summary>
    private JsonObject Started(LeadCall call, JsonObject answer)
    {
        var reminder = ParallelNoteOf(call);
        answer["next"] = ParallelWork.Before(reminder, TeamProtocol.StartedNext);
        return TeamProtocol.WithRulesNote(LeadTaskList.WithTitles(answer, reminder, TasksFor(call).Ready), RulesNoteOf(call));
    }

    /// <summary>ls's <c>auto_wake</c>: whether SicTerm can wake this lead once its turn is over and, when not, what stops it.</summary>
    private WakeStatus WakeStatusOf(string leadId, PaneTeam team, SessionPane lead)
    {
        var (now, limit) = (DateTimeOffset.UtcNow, TeamLimitsNow.WakesPerHour);
        return new(_preferences.TeamAutoWake, TeamWake.HoldsAfterTurn(WakeFactsOf(leadId, team, lead), team.WakeLedger, now)?.Words,
            limit - TeamLimits.LastHour(team.WakeLedger.Charges, now), limit);
    }
}
