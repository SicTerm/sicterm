using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// The sub-agents of a lead on this PC that run in a WSL distribution. Whether one may start, whose it is, its turns and its limits stay
/// SicTerm's here (MainWindow.Teams.cs); its folder, briefs, worktree and transcript are the distribution's, and are reached over the bridge
/// there is (<see cref="TeamHost"/>). Only an approved start makes one.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>What a start in a distribution goes on with, once it has been connected and has shown that the sub-agent can run there.</summary>
    /// <param name="Briefs">The folder the panes' brief folders are in.</param>
    /// <param name="RealFolder">Where the sub-agent's folder leads, which it still has to as the agent is started.</param>
    private sealed record HostSpawn(TeamHost Team, HostChildOptions Options, string Briefs, string RealFolder);

    /// <summary>How often a sub-agent's question is looked for, and how long what was seen of it holds.</summary>
    private static readonly TimeSpan HostQuestionEvery = TimeSpan.FromSeconds(2), HostQuestionLife = TimeSpan.FromSeconds(5);

    /// <summary>How often while a key waits to be settled (SettleKey), which it does for <see cref="ChildTurns.UnsureGrace"/> alone.</summary>
    private static readonly TimeSpan HostQuestionForKey = TimeSpan.FromMilliseconds(500);

    private static bool Elsewhere(PaneTeam child) => child.RunsOn is { IsLocal: false };

    private TeamHost TeamHostOf(HostTarget host) => new(_bridges, host, stop => _bridges.ClockSampleAsync(host, stop));

    /// <summary>The profiles as they start on <paramref name="host"/> (<see cref="TeamProfiles.On"/>).</summary>
    private List<TeamProfile> ProfilesOn(HostTarget host) => TeamProfiles.On(host, Profiles, _preferences.Agents);

    /// <summary>ls's <c>hosts</c>: where the caller's sub-agents may run, and the folders listed for each of the others. From the settings alone; null while no distribution is on.</summary>
    private JsonArray? HostsJson(HostTarget caller)
    {
        var hosts = HostChoices.Where(host => TeamPolicy.Reaches(caller, host)).ToList();
        return hosts.Count == 0 ? null : new JsonArray([.. hosts.Select(host =>
        {
            var item = new JsonObject { ["host"] = host.ToString() };
            if (host != caller) item["folders"] = new JsonArray([.. SpawnTarget.Roots(host, caller, "", null, Folders).Select(key => HostPath.TrySplit(key, out _, out var path) ? JsonValue.Create(path) : null).OfType<JsonNode>()]);
            return (JsonNode)item;
        })]);
    }

    // ---- a start ----

    /// <summary>Connects a distribution for a start the user has approved, starting it if it was stopped. The hold is the caller's to let go.</summary>
    private async Task<(SavedWslHost On, HostBridgeLease Bridge)> ConnectForSpawnAsync(HostTarget host, CancellationToken stop)
    {
        try
        {
            var on = await WslHelperCurrentAsync(host);
            var bridge = await _bridges.AcquireAsync(host, on.Uid, WslAccessReason.StartTerminal, stop);
            try
            {
                await _bridges.EnsureAsync(bridge, WslAccessReason.StartTerminal, stop);
                RequireWslOn(host);
                return (on, bridge);
            }
            catch { bridge.Dispose(); throw; }
        }
        catch (Exception exception) when (exception is not (TeamRefusal or OperationCanceledException or OutOfMemoryException))
        {
            Diagnostics.Log("teams: " + host + " was not connected for a sub-agent: " + HostText.Line(exception.Message, HostText.LogLength));
            throw new TeamRefusal(TeamRefusal.Unavailable, host.Name + " was not connected: " + HostText.Line(exception.Message));
        }
    }

    /// <summary>What the sub-agent is started with in its distribution. Its brief's pointer is its first message.</summary>
    private LinuxLaunchPlan HostChildPlan(HostSpawn hosted, SavedWslHost on, SessionPane pane, string? sessionId, TaskFile brief, SpawnEffort effort)
    {
        var agent = hosted.Options.Agent;
        return LinuxLaunchPlan.Create(agent, on, pane.Descriptor.WorkingDirectory, newSessionId: AgentAdapters.Of(agent).AssignsSessionId ? sessionId : null,
            extraArguments: hosted.Options.For(hosted.Briefs, pane.Descriptor.Id), firstPrompt: brief.Pointer, effort: effort,
            statusLinePane: _preferences.ShowUsageLimits ? pane.Descriptor.Id : null,
            briefs: hosted.Options.BriefsOf(hosted.Briefs, pane.Descriptor.Id), follower: true, yolo: _preferences.AllowYoloMode && pane.Descriptor.StartsYolo);
    }

    /// <summary>Removes a worktree, on whichever host it is, when nothing in it would be lost. No distribution is started for it.</summary>
    private async Task<WorktreeCleanupResult> DropWorktreeAsync(HostTarget host, TeamWorktree worktree, string childId)
    {
        // This PC's is claimed first, so that no pane starts in it, and the user does not remove it, from the look at the panes until git has ended.
        using var claim = host.IsLocal ? _worktreeClaims.Remove(worktree.WorktreePath) : null;
        if (host.IsLocal && claim is null) return new(false, TeamWorktrees.KeptPrefix + WorktreeTaken);
        if (TeamWorktrees.IsOpenIn(worktree, host, AllPanes.Select(pane => pane.Descriptor).Where(pane => pane.Id != childId), there => WslHostOf(there)?.Installation.User))
            return new(false, "Kept worktree: another pane is open in it.");
        var folders = CopiesFolders;
        var cleanup = host.IsLocal ? await Task.Run(() =>
        {
            // In the root it was made in: one of an earlier version is still under %TEMP%.
            var local = TeamWorktrees.TryRemoveIfClean(worktree, folders, _options.DataDirectory);
            if (local.Removed) new WorktreeRecords(_options.DataDirectory).Forget(worktree);
            return local;
        }) : await TeamHostOf(host).DropWorktreeAsync(worktree);
        // The worktree is gone, so nothing else says it where a start came to nothing.
        if (cleanup.BranchKept) Diagnostics.Log($"teams: warning: the branch {worktree.Branch} of {childId} was kept: {TeamWorktrees.LogWords(cleanup.Reason)}");
        return cleanup;
    }

    // ---- its transcript and its hooks ----

    /// <summary>The reads of a sub-agent's transcript, on whichever host it is; null while it cannot be found yet.</summary>
    private IChildReads? ReadsOf(string childId, PaneTeam child)
    {
        if (!Elsewhere(child)) return FindTranscript(childId, child) is { } source ? new LocalChildReads(child.Tool, source) : null;
        if (PaneById(childId)?.Descriptor is not { } saved || HostPath.NormalizePosix(saved.HistoryDirectory) is not { } home) return null;
        return AskOf(child, saved, home) is { } who ? TeamHostOf(child.RunsOn!).ReadsOf(who, path => DispatcherQueue.TryEnqueue(() => TranscriptFound(childId, child, path))) : null;
    }

    /// <summary>The same once a transcript on this PC was looked for, off the window's thread (<see cref="TranscriptAsync"/>).</summary>
    private async Task<IChildReads?> ReadsOfAsync(string childId, PaneTeam child)
    {
        if (!Elsewhere(child)) await TranscriptAsync(childId, child);
        return ReadsOf(childId, child);
    }

    /// <summary>The sub-agent as its transcript is asked for: Claude Code's is known by the session it was given, Codex's by the brief its session began with, or by its session once it was joined to its lead again.</summary>
    private static ChildAsk? AskOf(PaneTeam child, SavedPane saved, string home)
    {
        var session = child.Tool == "claude" ? saved.SessionId : child.Joined is not null ? child.KnownSession : null;
        return session is null && child.HostBrief is null ? null : new("", child.Tool, home, session, child.HostTranscript, child.HostBrief, child.LaunchedAt);
    }

    /// <summary>
    /// A Claude Code sub-agent that finished while there was no bridge has had its Stop hook run and the report lost. Claude Code's own record of
    /// that hook says so, and stands for the report; without one the turn stays open. Looked for as a bridge is there again, as the agent comes to
    /// rest with no Stop reported, and as the lead waits on that turn; a few looks each time (<see cref="LostStopSearch"/>). Nothing is looked for
    /// while no Stop is missing.
    /// </summary>
    private void FindLostStop(string childId, PaneTeam child, bool now)
    {
        if (Elsewhere(child) && child is { Tool: "claude", Turns.StopMissing: true }) _ = child.LostStop.AskAsync(() => LookForLostStopAsync(childId, child), now, _lifetime.Token);
    }

    /// <summary>One look; whether nothing is left to be looked for.</summary>
    private async Task<bool> LookForLostStopAsync(string childId, PaneTeam child)
    {
        try
        {
            if (_closing || _paneTeams.GetValueOrDefault(childId) != child) return true;
            // At work still, or not known to rest yet: the next look, or the report of its rest, comes back to it.
            if (child.Turns is not { StopMissing: true } turns) return false;
            if (PaneById(childId)?.Descriptor is not { } saved || HostPath.NormalizePosix(saved.HistoryDirectory) is not { } home || AskOf(child, saved, home) is not { } who) return true;
            var generation = turns.EndGeneration;
            if (await TeamHostOf(child.RunsOn!).StopHookRanAsync(who, _lifetime.Token) is not { } ran) return false;
            if (_closing || _paneTeams.GetValueOrDefault(childId) != child || child.Turns != turns || !turns.StopHookFound(ran, generation)) return false;
            Diagnostics.Log($"teams: {childId}'s Stop was not reported and was found in its transcript");
            if (turns.Current is { Self: true, Status: TurnStatus.Working } self && self.SelfStart?.Stamp is null) CaptureSelfStart(childId, child, self.Id);
            ConfirmTurnEnd(childId, child);
            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Diagnostics.Log($"teams: {childId}'s lost Stop could not be looked for: {exception.Message}");
            return false;
        }
    }

    /// <summary>A sub-agent's transcript was found in its distribution. Codex's names the session, and the brief it began with says whose it is, so the pane is linked to it.</summary>
    private void TranscriptFound(string childId, PaneTeam child, string path)
    {
        if (_closing || _paneTeams.GetValueOrDefault(childId) != child) return;
        child.HostTranscript = path;
        if (child.Tool == "codex" && CodexSessionIndex.SessionIdOf(path) is { } id) LinkVerified(childId, child, id);
    }

    /// <summary>
    /// When a hook of the sub-agent's fired, by this PC's clock; null when that cannot be told, and then the hook says nothing and the turn
    /// stays open. One on another host gives its own clock's time, which is told by a look at that clock (<see cref="HostHookTime"/>).
    /// </summary>
    private async Task<DateTimeOffset?> HookFiredAsync(string paneId, PaneTeam child, JsonObject parameters)
    {
        if (QuotaSignals.HookTime(Text(parameters, "at")) is not { } fired) return null;
        if (!Elsewhere(child)) return fired;
        BridgeClockSample? sample;
        try { sample = await _bridges.ClockSampleAsync(child.RunsOn!, _lifetime.Token); }
        catch (IOException) { sample = null; }
        // Another start may have the pane by now, whose hook this is not.
        return _paneTeams.GetValueOrDefault(paneId) == child ? HostHookTime.Earliest(fired, sample, child.LaunchedAt, DateTimeOffset.UtcNow) : null;
    }

    /// <summary>A distribution's bridge is there, or is there again: turns whose end could not be read meanwhile are read now, and old briefs go.</summary>
    private void TeamHostConnected(HostTarget host)
    {
        var children = _paneTeams.Where(entry => entry.Value.RunsOn == host && entry.Value.Turns is not null).ToList();
        foreach (var (childId, child) in children)
        {
            // A turn reopened at a hand-back can need both.
            if (child.Turns!.Settling) ConfirmTurnEnd(childId, child);
            FindLostStop(childId, child, now: true);
            WatchHostQuestion(childId, child);
        }
        // A transcript there that could not be read can be now.
        QueueJoins();
#if !SICTERM_TEST_RIG
        // Not in the test rig: the folder is shared by every SicTerm of the user's, and the rig knows its own panes alone. Its run takes out what it made.
        if (_options.WslCheck is not null) return;
        // The panes that are open, running or not, keep theirs.
        _ = TeamHostOf(host).PruneBriefsAsync(children.Select(entry => entry.Key).Concat(AllPanes.Where(pane => pane.Descriptor.Host == host).Select(pane => pane.Descriptor.Id)).Distinct());
#endif
    }

    // ---- a question of its own ----

    /// <summary>
    /// Whether the sub-agent's transcript last showed a question of its own open in this turn. A key pressed cannot wait for another host, so
    /// this is what was seen a moment ago (<see cref="WatchHostQuestion"/>); not known counts as none, and the key is then the user's takeover.
    /// </summary>
    private bool HostQuestionShown(string childId, PaneTeam child, TurnRecord open)
    {
        WatchHostQuestion(childId, child);
        return child.HostQuestion is { } seen && seen.Read.Open == true && seen.Turn == open.Id && DateTimeOffset.UtcNow - seen.At <= HostQuestionLife;
    }

    /// <summary>
    /// Whether a question of the sub-agent's own is open, on either host, read now for a lead that would end the turn: a look for its transcript is waited
    /// for, and it is refused when it cannot be told, a transcript that is not there included.
    /// </summary>
    private async Task<bool> QuestionOpenAsync(string childId, PaneTeam child, TurnRecord open, CancellationToken cancellationToken)
    {
        const string Unknown = "The sub-agent's transcript could not be read, and it may be waiting on the user; nothing was ended.";
        if (!TranscriptTail.Asks(child.Tool)) return false;
        try
        {
            return (await ReadsOfAsync(childId, child).WaitAsync(cancellationToken) is { } reads ? await Task.Run(() => reads.QuestionAsync(open, cancellationToken), cancellationToken) : null)
                ?? throw new TeamRefusal(TeamRefusal.Unavailable, Unknown);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw new TeamRefusal(TeamRefusal.Unavailable, Unknown + " " + exception.Message); }
    }

    /// <summary>
    /// Keeps up what is known of a question of the sub-agent's own for as long as a turn is open that it could be of: read every two seconds
    /// while its pane is the one with the keyboard, or while a question was last seen open, sooner while a key waits to be settled, and over the bridge there is.
    /// </summary>
    private void WatchHostQuestion(string childId, PaneTeam child)
    {
        if (!Elsewhere(child) || child.LeadId is null || MayAsk(child) is null || Interlocked.Exchange(ref child.QuestionWatched, 1) == 1) return;
        _ = Watch();

        async Task Watch()
        {
            try
            {
                var last = DateTimeOffset.MinValue;
                while (!_closing && _paneTeams.GetValueOrDefault(childId) == child && MayAsk(child) is { } open && PaneById(childId) is { IsRunning: true } pane)
                {
                    var settles = child.Turns?.UnsureSince is not null;
                    if (DateTimeOffset.UtcNow - last >= (settles ? HostQuestionForKey : HostQuestionEvery) && (settles || _activePane == pane || child.HostQuestion?.Read.Open == true) && ReadsOf(childId, child) is { } reads)
                    {
                        last = DateTimeOffset.UtcNow;
                        try { child.HostQuestion = (open.Id, await Task.Run(() => reads.QuestionsAsync(open, _lifetime.Token), _lifetime.Token), last); }
                        catch (IOException) { child.HostQuestion = null; }
                    }
                    await Task.Delay(250, _lifetime.Token);
                }
                child.HostQuestion = null;
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("teams: questions of " + childId + " are not looked for: " + exception.Message); }
            finally { Interlocked.Exchange(ref child.QuestionWatched, 0); }
        }
    }
}
