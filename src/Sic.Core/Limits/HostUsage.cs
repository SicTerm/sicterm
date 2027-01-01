using System.Collections.Concurrent;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;

namespace Sic.Core.Limits;

/// <summary>What a host said of a session: its context window, when its agent has written one down, and the provider it draws on.</summary>
/// <param name="Provider">One of <see cref="UsageRequests.Providers"/>; null for any other, and for one the agent has not confirmed.</param>
/// <param name="Compactions">How often the session was compacted; null when the host did not say.</param>
public sealed record HostContext(ContextReading? Reading, string? Provider, int? Compactions = null);

/// <summary>What came of asking a host for a plan.</summary>
/// <param name="Answered">The host was asked and read it. Otherwise nothing is known now.</param>
/// <param name="Reading">The agent's reading that counts now; null when none does.</param>
/// <param name="Problem">Why it was not read; null when the host was not asked, being not connected or it not being the agent's turn.</param>
public sealed record HostPlan(bool Answered, LimitReading? Reading = null, string? Problem = null)
{
    /// <summary>
    /// What there is to show now of <paramref name="tool"/>'s plan, where <paramref name="shown"/> was. An ask that came to nothing leaves it,
    /// with the time it was read, but for Codex's: whose login that is was not confirmed. Nor does an answer of Codex's count once none of the
    /// panes it was asked for runs (<paramref name="wanted"/>): the login may have changed since.
    /// </summary>
    public LimitReading? After(string tool, LimitReading? shown, bool wanted = true) => tool == "codex" ? Answered && wanted ? Reading : null : Answered ? Reading : shown;
}

/// <summary>
/// The usage of the agents on other hosts that have no status line to tell it: Codex, Grok and OpenCode. Asked over the bridge there is
/// (<see cref="IHostStreams.TryOpen"/>), so a distribution that is stopped stays so. The agents' files are read there (<see cref="UsageRequests"/>);
/// here an answer is checked, put on this PC's clock, and kept as the one agent's it was asked of (<see cref="HostPlanSource"/>). One that did
/// not come, or is not whole, gives no reading.
/// </summary>
public sealed class HostUsage(IHostStreams hosts, HostReadings readings, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly HostHistory _host = new(hosts);
    private readonly Lock _lock = new();
    /// <summary>When each agent was last asked for a plan by its usage command, and how often in a row it has failed.</summary>
    private readonly Dictionary<string, (long At, int Failures)> _commands = new(StringComparer.Ordinal);
    /// <summary>The time each Codex home's last record has there, and the one it was given here.</summary>
    private readonly ConcurrentDictionary<HostPlanSource, (DateTimeOffset There, DateTimeOffset Here)> _dated = [];
    /// <summary>The times there of the records that were dated ahead of their host's clock when they were seen.</summary>
    private readonly ConcurrentDictionary<(HostPlanSource Source, DateTimeOffset There), bool> _ahead = [];
    private const int MostAheadKept = 1000;

    /// <summary>How long a reading of files may take.</summary>
    public TimeSpan ReadLimit { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>How long an agent's own usage command may take, the login shell's profile included.</summary>
    public TimeSpan CommandLimit { get; init; } = LinuxShell.Limit + TimeSpan.FromSeconds(35);
    /// <summary>Between two runs of an agent's usage command.</summary>
    public TimeSpan CommandInterval { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>The same once it has failed <see cref="FailuresToRest"/> times in a row.</summary>
    public TimeSpan CommandRest { get; init; } = TimeSpan.FromMinutes(30);
    internal const int FailuresToRest = 3;

    /// <summary>Whether the tool's sessions are read this way. The other two have a status line.</summary>
    public static bool ReadsContext(string tool) => tool is "codex" or "opencode" or "grok";

    /// <summary>Whether a host's answer counts the tool's compactions (<see cref="HostContext.Compactions"/>): of those read this way Grok writes none down.</summary>
    public static bool CountsCompactions(string tool) => tool is "codex" or "opencode";

    /// <summary>
    /// Asks for each plan once the one before it was answered, and only if it is still <paramref name="wanted"/> as its turn comes: its last pane
    /// may have closed while another's answer was waited for. It goes on in the caller's context, whose panes these are.
    /// </summary>
    public static async Task AskInTurnAsync<T>(IReadOnlyList<T> plans, Func<T, bool> wanted, Func<T, Task> ask)
    {
        foreach (var plan in plans) if (wanted(plan)) await ask(plan);
    }

    /// <summary>A session's context window and provider; null when the host is not connected or did not answer.</summary>
    /// <param name="source">The conversation's source as the catalog has it, where it has one.</param>
    public async Task<HostContext?> ContextAsync(AgentDefinition agent, string session, string? source, CancellationToken cancellationToken = default)
    {
        if (agent.Host is not { } host || !ReadsContext(agent.ToolId) || !AgentLaunchBuilder.IsExactSessionId(agent.ToolId, session)) return null;
        var asked = _time.GetUtcNow();
        try
        {
            var answer = await AskAsync(host, new(UsageRequest.Context, HostHistory.Named(agent), session, Sources(host, [source])), ReadLimit, cancellationToken).ConfigureAwait(false);
            if (answer.Problem is not null) return null;
            var reading = Whole(ContextWindow.Deserialize(answer.Context), session);
            // By this PC's clock, and counted from the asking, so never later than it was.
            if (reading?.UsedAt is { } used) reading = reading with { UsedAt = Ahead(used, answer.At) ? null : Moved(used, answer.At, asked) };
            return new(reading, answer.Provider is { } provider && UsageRequests.Providers.Contains(provider) ? provider : null, answer.Compactions is >= 0 ? answer.Compactions : null);
        }
        catch (HostUnavailableException) { return null; }
    }

    /// <summary>
    /// Codex's plan, from its logs on the host, under the account it is logged in as there (<see cref="HostReadings.KeepChatGpt"/>): the
    /// answer's reading is the one that counts, null when none does.
    /// </summary>
    /// <param name="sources">The running sessions' sources, as the catalog has them.</param>
    public Task<HostPlan> CodexPlanAsync(AgentDefinition agent, IEnumerable<string?> sources, CancellationToken cancellationToken = default) =>
        PlanAsync(agent, "codex", host => new(UsageRequest.Plan, HostHistory.Named(agent), Sources: Sources(host, sources)), ReadLimit, (source, answer, reading, asked) =>
        {
            var account = BridgeProtocol.IsHex(answer.Account, 32) ? answer.Account : null;
            foreach (var early in (answer.Ahead ?? []).Take(UsageRequests.MostSources * 2)) KeepAhead(source, early);
            return new(true, readings.KeepChatGpt(source, account, reading is not null && Dated(source, reading.ReadAt, answer.At, asked) is { } at ? reading with { ReadAt = at } : null));
        }, cancellationToken);

    /// <summary>Grok's plan, as the host's own Grok tells it.</summary>
    public Task<HostPlan> GrokPlanAsync(AgentDefinition agent, string? drives, CancellationToken cancellationToken = default) =>
        CommandAsync(agent, "grok", GrokUsage.ReadingFile, () => new(UsageRequest.Plan, HostHistory.Named(agent), Executable: agent.Executable, Drives: drives), cancellationToken);

    /// <summary>Has the agent run its own usage command, when it is its turn: each home's agent has turns of its own, for each plan.</summary>
    private async Task<HostPlan> CommandAsync(AgentDefinition agent, string tool, string fileName, Func<UsageRequest> request, CancellationToken cancellationToken)
    {
        if (HostPlanSource.Of(agent) is not { } own) return new(false);
        var key = own.PlanId(fileName);
        (long At, int Failures) last;
        bool asked;
        lock (_lock)
        {
            asked = _commands.TryGetValue(key, out last);
            if (asked && _time.GetElapsedTime(last.At) < (last.Failures >= FailuresToRest ? CommandRest : CommandInterval)) return new(false);
            _commands[key] = (_time.GetTimestamp(), last.Failures);
        }
        var plan = await PlanAsync(agent, tool, _ => request(), CommandLimit, (source, answer, reading, _) =>
        {
            if (reading is null) return new(false, Problem: "The answer holds no reading.");
            if (Ahead(reading.ReadAt, answer.At)) return new(false, Problem: "The reading is dated ahead of the host's clock.");
            // Fetched as it was asked for, so the answer's arrival is the nearer end.
            var now = _time.GetUtcNow();
            var here = Moved(reading.ReadAt, answer.At, now);
            reading = reading with { ReadAt = here > now ? now : here };
            readings.WriteLimits(source, fileName, reading);
            return new(true, reading);
        }, cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            if (plan.Answered) _commands[key] = (_commands[key].At, 0);
            else if (plan.Problem is not null) _commands[key] = (_commands[key].At, last.Failures + 1);
            // The host was not there to be asked: the turn is still to come.
            else if (asked) _commands[key] = last;
            else _commands.Remove(key);
        }
        return plan;
    }

    private async Task<HostPlan> PlanAsync(AgentDefinition agent, string tool, Func<HostTarget, UsageRequest> request, TimeSpan limit, Func<HostPlanSource, UsageAnswer, LimitReading?, DateTimeOffset, HostPlan> keep, CancellationToken cancellationToken)
    {
        if (agent.ToolId != tool || HostPlanSource.Of(agent) is not { } source) return new(false);
        try
        {
            var asked = _time.GetUtcNow();
            var answer = await AskAsync(source.Host, request(source.Host), limit, cancellationToken).ConfigureAwait(false);
            if (answer.Problem is { } problem) return new(false, Problem: HostText.Line(problem, HostText.LogLength));
            var reading = default(LimitReading);
            if (answer.Limits is { } text && UsageLimits.Parsed(text, out reading, unknownLength: tool == "grok") != KeptRead.Valid) return new(false, Problem: "The answer holds no whole reading.");
            // Its owner is this PC's to say, from the mark sent beside it.
            return keep(source, answer, reading is null ? null : HostReadings.Named(reading) with { Account = null }, asked);
        }
        catch (HostUnavailableException exception) { return new(false, Problem: exception.IsOffline ? null : HostText.Line(exception.Message, HostText.LogLength)); }
    }

    private Task<UsageAnswer> AskAsync(HostTarget host, UsageRequest request, TimeSpan limit, CancellationToken cancellationToken) =>
        _host.AskAsync<UsageRequest, UsageAnswer>(host, BridgeKind.UsageRead, request, limit, cancellationToken);

    /// <summary>The sources that are the host's own, by its paths; the newest logs are looked through there in any case.</summary>
    private static IReadOnlyList<string>? Sources(HostTarget host, IEnumerable<string?> sources) =>
        sources.Select(source => HostHistory.PathOn(host, source)).OfType<string>().Distinct(StringComparer.Ordinal).Take(UsageRequests.MostSources).ToList() is { Count: > 0 } own ? own : null;

    // ---- a host's times, by this PC's clock ----

    private static bool Ahead(DateTimeOffset at, DateTimeOffset answered) => at - answered >= UsageRequests.MostAhead;

    /// <summary>A time there, by this PC's clock, which read <paramref name="here"/> when the host's read <paramref name="there"/>.</summary>
    private static DateTimeOffset Moved(DateTimeOffset at, DateTimeOffset there, DateTimeOffset here) =>
        new(Math.Clamp(at.UtcTicks + (here.UtcTicks - there.UtcTicks), DateTimeOffset.MinValue.UtcTicks, DateTimeOffset.MaxValue.UtcTicks), TimeSpan.Zero);

    /// <summary>
    /// When a record of Codex's was written; null for one dated ahead of its host, then and ever after: once the host's clock has caught up it
    /// would pass for newer than it is. Which account it is of hangs on this, so it errs early: the host read its clock after it was asked, so
    /// the time counted from the asking is never later than the true one, however slow the answer. And a record keeps the time it was first
    /// given, at every reading after.
    /// </summary>
    private DateTimeOffset? Dated(HostPlanSource source, DateTimeOffset at, DateTimeOffset answered, DateTimeOffset asked)
    {
        if (_dated.TryGetValue(source, out var known) && known.There == at) return known.Here;
        if (_ahead.ContainsKey((source, at))) return null;
        if (Ahead(at, answered)) { KeepAhead(source, at); return null; }
        var here = Moved(at, answered, asked);
        _dated[source] = (at, here);
        return here;
    }

    private void KeepAhead(HostPlanSource source, DateTimeOffset at) { if (_ahead.Count < MostAheadKept) _ahead[(source, at)] = true; }

    /// <summary>The reading when it is of the session asked for and says only what one can.</summary>
    private ContextReading? Whole(ContextReading? reading, string session) =>
        reading is { HasContent: true } && string.Equals(reading.SessionId, session, StringComparison.OrdinalIgnoreCase) && reading.UsedPercent is null or >= 0 and <= 100
            && reading.WindowTokens is null or > 0 && reading.UsedTokens is null or >= 0 && reading.Model is null or { Length: <= 200 } && reading.Effort is null or { Length: <= 40 }
            ? HostReadings.Named(reading) with { ReadAt = _time.GetUtcNow(), Pane = null, AgentProcess = null } : null;
}
