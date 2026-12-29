using System.Text.Json.Nodes;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>A lead's <c>wait</c> on several sub-agents at once (<see cref="AnyWait"/>), and the receipts a wait's answers go with (<see cref="WaitReceipts"/>).</summary>
internal sealed partial class MainWindow
{
    private WaitReceipts? _waitReceipts;

    /// <summary>One whose receipt did not come back in time is looked at again for a wake.</summary>
    private WaitReceipts Receipts => LazyInitializer.EnsureInitialized(ref _waitReceipts, () => new(_wakeWaits, leadId => DispatcherQueue.TryEnqueue(() => QueueWakeScan(leadId))));

    /// <summary><paramref name="answer"/> with a receipt, when the caller <paramref name="asked"/> for one and the answer's result is still to count as given.</summary>
    /// <param name="tells">The prompt in the open turn that it tells the lead of (<see cref="ChildTurns.TellsPrompt"/>); null for none.</param>
    private JsonObject WithReceipt(bool asked, JsonObject answer, string childId, PaneTeam child, string? tells = null) => asked ? Receipts.Give(answer, child.LeadId!, childId, child.Generation, child.Turns!, tells) : answer;

    /// <summary>A receipt came back: that answer was written out to the lead, and its result counts as given, in the record of a sub-agent closed or let go of meanwhile too.</summary>
    private JsonNode WaitWritten(string leadId, JsonObject receipt)
    {
        // Of an answer of ls that had the rules (LeadRules).
        if (Text(receipt, "rules") is { } rules) return RulesWritten(leadId, rules);
        if (Receipts.Accept(leadId, receipt) is not { } given) return new JsonObject { ["collected"] = false };
        // Raises no change of the turns, as a wait that counts its answer as given at once does not.
        QueueCommsRefresh();
        QueueWakeScan(leadId);
        if (_paneTeams.GetValueOrDefault(given.Pane)?.Turns == given.Turns) NoteTeam(given.Pane);
        else if (given.Attention is null && given.Turns.Turns.FirstOrDefault(turn => turn.Id == given.Turn)?.Expect?.Marker is { } marker)
        {
            _closedSubAgents.Read(marker);
            if (!RecordsHeld && PaneById(given.Pane) is { Descriptor.Team: { } record } pane && record.Read(marker) is var read && !ReferenceEquals(read, record))
            {
                pane.KeepTeam(read);
                _ = _saveLayout.SaveNowAsync();
            }
        }
        return new JsonObject { ["collected"] = true };
    }

    /// <summary>Before a wait's answer is told: the sub-agent must still be the lead's, both in the conversations they were in. One that ended or was closed has its answer in its turns.</summary>
    /// <exception cref="TeamRefusal">It is not, or that cannot be told.</exception>
    private async Task CheckWaitedAsync(LeadCall call, string? target, string childId, PaneTeam child, CancellationToken stop)
    {
        await CheckJoinsAsync(call.Lead, target, stop);
        if (_paneTeams.GetValueOrDefault(childId) != child && child.Turns!.State != ChildState.Exited && OwnChild(call, target, TeamPolicy.Observe).Child != child)
            throw new TeamRefusal(TeamRefusal.Unavailable, "The sub-agent was joined to its lead again during the wait. Call wait again with the same turn.");
    }

    /// <summary>A wait on several in flight. On the UI thread alone, but for <see cref="Wait"/>.</summary>
    /// <param name="All">Whether it is on all the lead's sub-agents, one started or joined meanwhile too.</param>
    private sealed record LeadWait(LeadCall Call, bool All, AnyWait Wait)
    {
        /// <summary>Every sub-agent it was ever on, each counted as waited on until it is over.</summary>
        public List<(string Id, PaneTeam Child)> Taken { get; } = [];
        public bool On(PaneTeam child) => Wait.Children.Contains(child.Turns!);
    }

    private readonly List<LeadWait> _anyWaits = [];

    /// <summary>Of every wait in flight, on one sub-agent or several, each told as soon as its pane is known to be in another conversation (LearnConversation). On the UI thread alone.</summary>
    private readonly List<LeadCall> _waitCalls = [];

    /// <summary>A wait's sub-agents are to be chosen, with nothing awaited between.</summary>
    /// <exception cref="TeamRefusal">The lead went on to another conversation since the call arrived.</exception>
    private void CheckStillThere(LeadCall call)
    {
        call.See(LeadIsIn(call.Lead));
        call.ThrowIfLeft();
    }

    private void TakeInto(LeadWait any, string childId, PaneTeam child)
    {
        // One it left is not the lead's to be told of.
        if (any.Taken.Exists(taken => taken.Child == child)) return;
        any.Taken.Add((childId, child));
        Interlocked.Increment(ref child.Waiters);
        any.Wait.Add(childId, child.Generation, child.Turns!);
        ConfirmTurnEnd(childId, child, ask: true);
        FindLostStop(childId, child, now: true);
    }

    /// <summary>A sub-agent's turns changed, or its lead's Direct came on: the lead's waits on any of them are on this one too, started or joined since they began.</summary>
    private void JoinAnyWaits(string leadId, string childId, PaneTeam child)
    {
        if (PaneById(childId) is null || _anyWaits.Where(any => any.All && any.Call.Lead == leadId && !any.Taken.Exists(taken => taken.Child == child)).ToArray() is not { Length: > 0 } waits) return;
        foreach (var any in waits)
        {
            // As at the wait's beginning. One the lead may not ask of now, with Direct off say, or of another conversation than the wait's, is left out, and its result stays with it.
            try { OwnChild(any.Call, TeamPaneName(childId), TeamPolicy.Observe); }
            catch (TeamRefusal) { continue; }
            // That look may have found the lead in another conversation, whose sub-agent this is then.
            if (!any.Call.Left.IsCancellationRequested) TakeInto(any, childId, child);
        }
    }

    /// <summary>A join ended: so does a wait on several with the lead's part in it, or with nobody left, as a wait on that one alone does. Otherwise it goes on with the others.</summary>
    private void LeaveAnyWaits(string childId, PaneTeam child, string reason)
    {
        foreach (var any in _anyWaits.Where(any => any.On(child)).ToArray())
            if (EndsAnyWait(any, childId, child)) any.Wait.End(TeamRejoin.Refusal(child.Role ?? "", reason));
            else any.Wait.Remove(child.Turns!);
    }

    /// <summary>Before a wait is answered: its lead may direct still. Direct may have gone off during it.</summary>
    /// <exception cref="TeamRefusal">It may not, whichever sub-agent the answer is on.</exception>
    private void CheckWaitingLead(string leadId)
    {
        var caller = TeamCallerOf(leadId) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running.");
        if (TeamPolicy.Lead(_preferences.AllowAgentTeams, caller) is { Allowed: false } refused) throw refused.ToRefusal();
    }

    private bool EndsAnyWait(LeadWait any, string childId, PaneTeam child) => JoinEnded(childId, child, ofLead: true) is not null || any.Wait.Children.All(turns => turns == child.Turns);

    /// <summary>A wait on any of <paramref name="panes"/>, or of all the lead's sub-agents without any: the first result ready, which alone counts as given, or what each open turn does at the time's end.</summary>
    private async Task<JsonNode?> WaitOnAnyAsync(LeadCall call, IReadOnlyList<string> panes, JsonObject parameters, CancellationToken cancellationToken)
    {
        var paneId = call.Lead;
        var receipt = WaitReceipt.Asked(parameters);
        var seconds = Math.Clamp(parameters["timeout_sec"] is JsonValue value && value.TryGetValue<int>(out var asked) ? asked : TeamLaunch.DefaultWaitSeconds, 1, TeamLaunch.MaxWaitSeconds);
        var ends = Environment.TickCount64 + seconds * 1000L;
        var wait = new AnyWait(_wakeWaits, paneId);
        LeadWait? any = null;
        string? told = null;
        // On the UI thread: which sub-agents, each counted as waited on.
        bool Begin()
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckStillThere(call);
            var found = new List<(string Id, PaneTeam Child)>();
            TeamRefusal? elsewhere = null;
            if (panes.Count > 0) found.AddRange(panes.Select(pane => OwnChild(call, pane, TeamPolicy.Observe)).Select(own => (own.ChildId, own.Child)).DistinctBy(own => own.ChildId));
            else
                foreach (var id in _paneTeams.Where(entry => entry.Value.LeadId == paneId && PaneById(entry.Key) is not null).Select(entry => entry.Key).ToArray())
                {
                    // One whose join ended just now is not the lead's: ls says so, and the others are waited on.
                    try { found.Add((id, OwnChild(call, TeamPaneName(id), TeamPolicy.Observe).Child)); }
                    catch (TeamRefusal refusal) when (refusal.Reason is TeamRefusal.NotJoined or TeamRefusal.UnknownPane) { }
                    // Another conversation of the pane has its results.
                    catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.OtherConversation) { if (_paneTeams.GetValueOrDefault(id)?.Turns?.PendingTurns.Count > 0) elsewhere = refusal; }
                }
            if (found.All(own => own.Child.Turns!.PendingTurns.Count == 0)) throw elsewhere ?? WaitAny.Nothing();
            CountWait(paneId, +1);
            any = new(call, panes.Count == 0, wait);
            _waitCalls.Add(call);
            call.Left.Register(() => wait.End(LeadCall.Refusal));
            _anyWaits.Add(any);
            foreach (var (id, child) in found) TakeInto(any, id, child);
            return true;
        }
        // Whether the sub-agent is still to be told of. One that is not does not keep the others' results back, unless it is the lead that went on.
        async Task<bool> StillAsync(string id, PaneTeam child)
        {
            try
            {
                await CheckWaitedAsync(call, TeamPaneName(id), id, child, cancellationToken);
                CheckConversation(call, child);
                // One closed meanwhile has no pane to look at, and its answer in its turns.
                if (_paneTeams.GetValueOrDefault(id) == child) OwnChild(call, TeamPaneName(id), TeamPolicy.Observe);
            }
            catch (TeamRefusal) when (!EndsAnyWait(any!, id, child)) { wait.Remove(child.Turns!); }
            wait.ThrowIfEnded();
            CheckWaitingLead(paneId);
            return any!.On(child);
        }
        // On the UI thread: the answer, or null to look again.
        async Task<JsonObject?> AnswerAsync(ChildTurns? ready, string turn)
        {
            await SeeConversationAsync(paneId);
            wait.ThrowIfEnded();
            if (ready is not null)
            {
                var (id, child) = any!.Taken.Find(taken => taken.Child.Turns == ready);
                if (!await StillAsync(id, child)) return null;
                // Nobody listens any more: the result stays uncollected.
                cancellationToken.ThrowIfCancellationRequested();
                var result = ready.Answer(turn, collect: !receipt);
                // The user took it over at this moment: the turn is theirs until the hand-back.
                // A prompt the lead is to be told of leaves the turn open, and is told by one answer alone: this one, which the wait keeps it for.
                var tells = ready.TellsPrompt(wait.Kept, receipt, ref result);
                // Another prompt may have come in its place meanwhile: the wait looks again, and keeps that one.
                if (!WaitAny.Ended(result.Status) && tells is null) return null;
                var answer = WaitReply(call, child, result);
                answer["pane"] = TeamPaneName(id);
                told = id;
                return WithReceipt(receipt, TeamProtocol.WithRulesNote(answer, RulesNoteOf(call)), id, child, tells);
            }
            // The time is up. What is told names sub-agents, so that they are the lead's is looked at here too.
            foreach (var (id, child) in any!.Taken.Where(taken => any.On(taken.Child) && (taken.Child.Joined is not null || IsElsewhere(call, taken.Child))).ToArray()) await StillAsync(id, child);
            wait.ThrowIfEnded();
            CheckWaitingLead(paneId);
            // One may have ended since.
            return WaitAny.First(wait.Children) is null ? NoneReady(call, [.. any.Taken.Where(taken => any.On(taken.Child))]) : null;
        }
        try
        {
            await OnUi(Begin);
            while (true)
            {
                var ready = await wait.NextAsync(TimeSpan.FromMilliseconds(Math.Max(0, ends - Environment.TickCount64)), cancellationToken).ConfigureAwait(false);
                if (await OnUi(() => AnswerAsync(ready?.Child, ready?.Turn ?? "")).ConfigureAwait(false) is { } answer) return answer;
            }
        }
        finally
        {
            // The holds end at once, on any thread; what it left uncollected is looked at again for a wake after that.
            wait.Dispose();
            if (any is not null)
                DispatcherQueue.TryEnqueue(() =>
                {
                    _anyWaits.Remove(any);
                    _waitCalls.Remove(call);
                    foreach (var (_, child) in any.Taken) Interlocked.Decrement(ref child.Waiters);
                    CountWait(paneId, -1);
                    QueueWakeScan(paneId);
                    if (told is not null) NoteTeam(told);
                });
        }
    }

    /// <summary>The answer when no sub-agent waited on had a result in time, reminded of other approved work as a wait on one is.</summary>
    /// <exception cref="TeamRefusal">Nothing is open any more either.</exception>
    private JsonObject NoneReady(LeadCall call, IReadOnlyList<(string Id, PaneTeam Child)> waited)
    {
        var pending = waited.SelectMany(own => own.Child.Turns!.PendingTurns.Select(pending => (own.Child, Pane: TeamPaneName(own.Id), Turn: pending.Turn.Id, pending.Status))).ToList();
        var open = pending.Where(turn => !WaitAny.Ended(turn.Status)).ToList();
        var note = ParallelNoteOf(call);
        // Asked for every turn, so each counts as told.
        var reminder = open.Where(turn => turn.Status == WaitAnswer.StillWorking).Select(turn => turn.Child.Parallel.ForWait(turn.Turn, note)).ToList().Find(told => told is not null);
        var answer = TeamProtocol.NoneReadyJson([.. open.Select(turn => (turn.Pane, turn.Turn, turn.Status))], reminder, given: pending.Count > open.Count);
        return TeamProtocol.WithRulesNote(LeadTaskList.WithTitles(answer, reminder, TasksFor(call).Ready), RulesNoteOf(call));
    }
}
