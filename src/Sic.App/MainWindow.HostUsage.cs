using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.State;

namespace Sic.App;

/// <summary>
/// The context windows and plans of the distributions' agents that have no status line to tell them: Codex, OpenCode, and Grok's plan
/// (docs/decisions/usage-limits.md). They are read in the distribution, by its helper, over the connection its panes have; none is made to
/// ask, and none is asked of a distribution in which no such pane runs (<see cref="HostUsage"/>). What is learned of one stays its own, and
/// so does what each agent with its own history home says of a plan (<see cref="HostPlanSource"/>).
/// </summary>
internal sealed partial class MainWindow
{
    private HostUsage _hostUsage = null!;
    /// <summary>The provider each session there draws on, as last answered.</summary>
    private readonly HostProviders _hostProviders = new();
    /// <summary>The panes whose context is being asked for.</summary>
    private readonly HashSet<string> _hostContextAsking = new(StringComparer.Ordinal);
    /// <summary>The distributions whose plans are being asked for: a slow one keeps no other waiting.</summary>
    private readonly HashSet<HostTarget> _hostPlansAsking = [];
    /// <summary>The plans answered for in this run: what was kept of them before it stands no more.</summary>
    private readonly HashSet<string> _hostPlansAnswered = new(StringComparer.Ordinal);
    /// <summary>What last kept each plan from being read, so that it is logged once.</summary>
    private readonly Dictionary<string, string> _hostPlanProblems = new(StringComparer.Ordinal);

    /// <summary>The agent as a distribution's pane runs it, with the pane's own history home; null for any other pane, or while the distribution is off.</summary>
    private AgentDefinition? HostAgentInPane(SavedPane pane) =>
        pane.Host is { } host && HostOn(host) && _preferences.Agents.FirstOrDefault(agent => agent.Id == pane.AgentId) is { } defined && defined.Host == host
            ? string.IsNullOrWhiteSpace(pane.HistoryDirectory) ? defined : defined with { HistoryDirectory = pane.HistoryDirectory } : null;

    /// <summary>The provider a distribution's pane draws on (<see cref="HostProviders"/>).</summary>
    private string? HostProviderOf(SavedPane pane) => HostAgentInPane(pane) is { } agent ? _hostProviders.Of(agent, pane.SessionId) : null;

    /// <summary>The agent of a distribution's panes that stands for a tool's plan there, as one does on this PC: of the first home, always the same one while its pane runs.</summary>
    /// <param name="provider">Of the panes that draw on it alone.</param>
    private AgentDefinition? HostAgentFor(IEnumerable<SavedPane> there, string tool, string? provider = null) =>
        there.Where(pane => ToolOfAgent(pane.AgentId) == tool && (provider is null || HostProviderOf(pane) == provider)).Select(HostAgentInPane).OfType<AgentDefinition>()
            .OrderBy(agent => agent.Id, StringComparer.Ordinal).ThenBy(agent => agent.HistoryKey, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>The plans a distribution's agents tell of themselves, of the panes that run there, each with the agent whose reading it is and what it is held under.</summary>
    private IEnumerable<(string Id, string Plan, string FileName, HostPlanSource Source, AgentDefinition Agent)> HostPlansOf(IReadOnlyList<SavedPane> there)
    {
        foreach (var (plan, tool, fileName) in new[] { (ChatGptPlanId, "codex", ChatGptPlan.ReadingFile), (GrokPlan, "grok", GrokUsage.ReadingFile) })
            if (HostAgentFor(there, tool) is { } agent && HostPlanSource.Of(agent) is { } source) yield return (source.PlanId(plan), plan, fileName, source, agent);
    }

    /// <summary>The groups of those plans that have a reading, each of its own agent, with the OpenCode panes on Codex's provider beside Codex as on this PC.</summary>
    private IEnumerable<(string Plan, IReadOnlyList<string> Agents)> HostGroupsOf(IReadOnlyList<SavedPane> there)
    {
        foreach (var (id, plan, _, source, _) in HostPlansOf(there))
        {
            if (_limitReadings.GetValueOrDefault(id) is not { } reading || plan == GrokPlan && !(reading.Long?.ResetsAt > DateTimeOffset.UtcNow)) continue;
            yield return (id, source.Tool == "codex" && HostAgentFor(there, "opencode", ChatGptPlan.OpenCodeProvider) is not null ? [source.Tool, "opencode"] : [source.Tool]);
        }
    }

    /// <summary>The readings kept of those plans, of the agents that run now.</summary>
    private (string Id, Func<LimitReading?> Read)[] KeptHostPlans() => AllPanes.Where(pane => pane.IsRunning && pane.Descriptor.Host is not null).Select(pane => pane.Descriptor).GroupBy(pane => pane.Host!)
        .SelectMany(there => HostPlansOf([.. there])).Select(item => (item.Id, (Func<LimitReading?>)(() => _bridges.Readings.ReadLimits(item.Source, item.FileName)))).ToArray();

    private string? HostSource(string agentId, string? session) => session is null ? null : _catalog.GetHeader(TabLabels.Key(agentId, session))?.SourcePath;

    /// <summary>Asks a pane's distribution for its session's context window and shows it; without an answer the pane shows none.</summary>
    private async Task RefreshHostContextAsync(SessionPane pane)
    {
        if (pane.Descriptor is not { SessionId: { } session } saved || HostAgentInPane(saved) is not { } agent) { pane.ShowContext(null); return; }
        if (!_hostContextAsking.Add(saved.Id)) return;
        var stamp = pane.CurrentStamp;
        var number = pane.ContextReads.Begin();
        var compactions = pane.CompactionReads.Begin();
        try
        {
            var answer = await Task.Run(async () => await _hostUsage.ContextAsync(agent, session, HostSource(agent.Id, session), _lifetime.Token));
            if (_closing) return;
            if (answer is not null) KeepHostProvider(agent, session, answer.Provider);
            TakeHostCompactions(pane, stamp, compactions, answer);
            // The pane may have exited, been started again, or gone to another session while the reading was made, and come back to this one too.
            if (pane.IsRunning && _preferences.ShowUsageLimits && pane.IsCurrentStamp(stamp)) pane.ShowContextRead(answer?.Reading, number);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Diagnostics.Log("context window: " + agent.Id + " " + session + ": " + exception.GetType().Name + ": " + exception.Message); }
        finally { _hostContextAsking.Remove(saved.Id); }
        // It was asked of the session the pane was in then; the one it is in now was not asked of meanwhile, nor was this one again once its
        // number was taken away, as by the setting turned off and on.
        if (!_closing && _preferences.ShowUsageLimits && pane.IsRunning && (!pane.IsCurrentStamp(stamp) || pane.ContextReads.IsLate(number))) await RefreshHostContextAsync(pane);
    }

    private void KeepHostProvider(AgentDefinition agent, string session, string? provider)
    {
        if (!_hostProviders.Keep(agent, session, provider)) return;
        // Which plan's group the pane is in may have changed, and with it whose kept reading there is to show.
        RenderLimits();
        _ = ReadHostLimitsAsync();
    }

    /// <summary>Reads the plans of every distribution's running panes, each distribution by itself.</summary>
    private void RefreshHostPlans()
    {
        if (_closing || !_preferences.ShowUsageLimits) return;
        foreach (var there in AllPanes.Where(pane => pane.IsRunning && pane.Descriptor.Host is not null).Select(pane => pane.Descriptor).GroupBy(pane => pane.Host!).ToArray())
            _ = RefreshHostPlansAsync(there.Key, [.. there]);
    }

    /// <summary>Whether a pane runs now of the agent whose plan it is, in the home it is of.</summary>
    private bool HostPlanWanted(HostPlanSource source) => !_closing && _preferences.ShowUsageLimits
        && AllPanes.Any(pane => pane.IsRunning && HostAgentInPane(pane.Descriptor) is { } agent && HostPlanSource.Of(agent) == source);

    private async Task RefreshHostPlansAsync(HostTarget host, IReadOnlyList<SavedPane> panes)
    {
        if (!_hostPlansAsking.Add(host)) return;
        try
        {
            var drives = WslHostOf(host)?.Drives;
            await HostUsage.AskInTurnAsync(HostPlansOf(panes).ToArray(), item => HostPlanWanted(item.Source), async item =>
            {
                var (id, _, _, _, agent) = item;
                switch (agent.ToolId)
                {
                    case "codex":
                        var sessions = panes.Where(pane => HostAgentInPane(pane) is { ToolId: "codex" } other && other.HistoryKey == agent.HistoryKey).Select(pane => (pane.Id, pane.AgentId, pane.SessionId)).ToArray();
                        var answer = await Task.Run(async () => await _hostUsage.CodexPlanAsync(agent, sessions.Select(item => HostSource(item.AgentId, item.SessionId)).ToArray(), _lifetime.Token));
                        TakeHostPlan(id, agent.ToolId, answer, wanted: AllPanes.Any(pane => pane.IsRunning && sessions.Any(item => item.Id == pane.Descriptor.Id)));
                        break;
                    case "grok" when agent.IsOn: TakeHostPlan(id, agent.ToolId, await Task.Run(() => _hostUsage.GrokPlanAsync(agent, drives, _lifetime.Token))); break;
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Diagnostics.Log("usage limits: " + host + ": " + exception.GetType().Name + ": " + exception.Message); }
        finally { _hostPlansAsking.Remove(host); }
    }

    /// <summary>
    /// Shows what an agent there said of its plan, under the id it was asked for. One that could not be read leaves what was read before, with
    /// the time it was, but for Codex's (<see cref="HostPlan.After"/>); nothing is made up.
    /// </summary>
    /// <param name="wanted">Whether any of the panes it was asked for still runs.</param>
    private void TakeHostPlan(string id, string tool, HostPlan answer, bool wanted = true)
    {
        if (_closing) return;
        if (answer.Answered)
        {
            _hostPlanProblems.Remove(id);
            _hostPlansAnswered.Add(id);
        }
        else if (answer.Problem is { } problem && _hostPlanProblems.GetValueOrDefault(id) != problem) Diagnostics.Log("usage limits: " + id + ": " + (_hostPlanProblems[id] = problem));
        var before = _limitReadings.GetValueOrDefault(id);
        var now = answer.After(tool, before, wanted);
        if (now is not null) _limitReadings[id] = now;
        else { _limitReadings.Remove(id); _planLinger.Lost(id, before, answer, wanted); }
        if (!SameBar(before, now) || (before is null) != (now is null) || now is null && answer.Answered) RenderLimits();
    }

    /// <summary>
    /// Drops the readings of each Codex that runs in no pane there now: it may be logged in to another account when one next does. The bar
    /// alone keeps the last for its hour (<see cref="PlanLinger.Keep"/>), with the time it was read.
    /// </summary>
    private void ForgetHostAccounts()
    {
        var running = AllPanes.Where(pane => pane.IsRunning && pane.Descriptor.Host is not null).Select(pane => pane.Descriptor).GroupBy(pane => pane.Host!)
            .SelectMany(there => HostPlansOf([.. there])).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _limitReadings.Keys.Where(id => HostPlanSource.Parse(id).Tool == "codex" && !running.Contains(id)).ToArray())
            if (_limitReadings.Remove(id, out var last)) _planLinger.Keep(id, last);
    }
}
