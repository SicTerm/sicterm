using Sic.Core.Hosts;

namespace Sic.Core.Limits;

/// <summary>
/// Which plans the status bar shows: those a running pane draws on, and for <see cref="Kept"/> after the last such pane closed, those one
/// drew on, with the agents' marks they had then and the last reading there is. Whether the hour has passed is told by the monotonic clock,
/// so setting the PC's clock neither hides a plan early nor keeps it late. Nothing is read here, and nothing should be read for a plan that
/// only lingers: the running plans are the caller's own list, which <see cref="Shown"/> is given and never adds to.
/// </summary>
public sealed class PlanLinger(TimeProvider? time = null)
{
    /// <summary>How long a plan stays on the bar once no pane that draws on it runs.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromMinutes(60);

    private const string Grok = "grok";
    /// <summary>The bar's order of the plans of this PC, and of a distribution, whose status lines' plans come first.</summary>
    private static readonly string[] HereOrder = ["claude", "chatgpt", "gemini", Grok], ThereOrder = ["claude", "gemini", "chatgpt", Grok];

    /// <param name="ClosedAt">The monotonic time from which no pane drew on it; null while one does.</param>
    /// <param name="Held">Its last reading, when the bar's own readings no longer have it (<see cref="Keep"/>).</param>
    private sealed record Use(IReadOnlyList<string> Agents, long? ClosedAt = null, LimitReading? Held = null);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, Use> _plans = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a plan that no running pane draws on may still be on the bar, which then has to be drawn again without a pane's doing. So it is
    /// until <see cref="Shown"/> has left the plan out, not merely until its hour is over: whoever stops drawing then leaves no bar behind.
    /// </summary>
    public bool Lingers => _plans.Values.Any(use => use.ClosedAt is not null);

    private bool IsOver(long closed) => _time.GetElapsedTime(closed) >= Kept;

    /// <summary>
    /// The plans to show now, in the bar's order, so a plan keeps its place when its last pane closes. A running plan is shown as it is given.
    /// One that lingers is shown only with a reading that has a window, never as an empty bar; Grok's only until its period resets, as while it
    /// runs; and none beside a running one of the same plan and host, which is another login's.
    /// </summary>
    /// <param name="on">Whether usage limits show at all. Off, nothing does, and what lingered is forgotten.</param>
    /// <param name="running">The plans running panes draw on, each with their agents.</param>
    /// <param name="readings">The reading the bar has of a plan now.</param>
    /// <param name="allowed">Whether a plan that lingers may show, as its agent and host are set; any may when null.</param>
    public IReadOnlyList<(string Plan, IReadOnlyList<string> Agents)> Shown(bool on, IReadOnlyList<(string Plan, IReadOnlyList<string> Agents)> running,
        Func<string, LimitReading?> readings, Func<string, bool>? allowed = null)
    {
        if (!on) { _plans.Clear(); return []; }
        var active = running.Select(plan => plan.Plan).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, use) in _plans.Where(item => !active.Contains(item.Key)).ToArray())
        {
            if (use.ClosedAt is not { } closed) _plans[id] = use with { ClosedAt = _time.GetTimestamp() };
            else if (IsOver(closed)) _plans.Remove(id);
        }
        foreach (var (id, agents) in running) _plans[id] = new([.. agents]);

        var shown = running.ToList();
        var taken = running.Select(plan => Place(plan.Plan)).ToHashSet();
        // The one closed last stands for its plan and host.
        foreach (var (id, use) in _plans.Where(item => item.Value.ClosedAt is not null).OrderByDescending(item => item.Value.ClosedAt))
            if (Reading(id, readings) is { } reading && MayLinger(id, reading) && allowed?.Invoke(id) != false && taken.Add(Place(id))) shown.Add((id, use.Agents));
        return [.. shown.OrderBy(plan => Place(plan.Plan).Host is not null).ThenBy(plan => Place(plan.Plan).Host?.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(plan => Place(plan.Plan).Host?.ToString(), StringComparer.Ordinal).ThenBy(plan => Rank(plan.Plan))];
    }

    /// <summary>The reading to show of a plan: the bar's own, else the one kept for it here.</summary>
    public LimitReading? Reading(string plan, Func<string, LimitReading?> readings) => readings(plan) ?? _plans.GetValueOrDefault(plan)?.Held;

    /// <summary>
    /// Keeps a reading that is about to leave the bar's own because no pane of its agent runs now, for as long as the plan lingers. It is for
    /// showing alone, with the time it was read: the login it is of may change before the agent next runs.
    /// </summary>
    public void Keep(string plan, LimitReading reading) { if (_plans.GetValueOrDefault(plan) is { } use) _plans[plan] = use with { Held = reading }; }

    /// <summary>
    /// Takes what came of asking a host for a plan, when it left the bar no reading of it. Asked for one that runs, the plan goes: the host said
    /// no reading counts, or did not confirm the one shown. But one still lingering from before the pane started stays until the host has
    /// answered. Asked for panes that have closed since (<paramref name="wanted"/> is false), the last reading lingers, unless the late answer
    /// says it is no longer the login's: that no reading counts there, or that the one that does is another account's.
    /// </summary>
    /// <param name="before">The bar's own reading until now; null when it had none.</param>
    public void Lost(string plan, LimitReading? before, HostPlan answer, bool wanted)
    {
        var last = before ?? _plans.GetValueOrDefault(plan)?.Held;
        // A reading that names no account was kept while none was known, and nothing says it changed (PlanAccount.Observe).
        var refuted = answer.Answered && (answer.Reading is null || last?.Account is { } owner && owner != answer.Reading.Account);
        if (wanted ? answer.Answered || before is not null : refuted) _plans.Remove(plan);
        else if (before is not null) Keep(plan, before);
    }

    private bool MayLinger(string plan, LimitReading reading) =>
        reading.Windows.Any() && (Place(plan).Plan != Grok || reading.Long?.ResetsAt > _time.GetUtcNow());

    /// <summary>What a group is seen as: the plan and its host, whichever agent's login there it is.</summary>
    private static (HostTarget? Host, string Plan) Place(string id) => HostPlanSource.Parse(id) is var (host, _, plan) ? (host, plan) : (null, id);

    private static int Rank(string id)
    {
        var (host, plan) = Place(id);
        var order = host is null ? HereOrder : ThereOrder;
        return Array.IndexOf(order, plan) is >= 0 and var at ? at : order.Length;
    }
}
