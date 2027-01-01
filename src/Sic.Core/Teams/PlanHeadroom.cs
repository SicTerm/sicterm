using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Limits;

namespace Sic.Core.Teams;

/// <summary>
/// What is left of each plan, for a lead that chooses where to start more work: ls's <c>plan_headroom</c> and the <c>headroom</c> of each plan in limits.
/// It is of this PC's accounts, so only for a caller that may see them (<see cref="TeamHostScope.SeesLimits"/>). Only fresh windows count
/// (<see cref="TeamBudget.Fresh"/>), none read longer ago than <see cref="MaxAge"/>: a plan without one is left out, never shown as free. Nor is there any while usage limits are
/// hidden in Settings, since nothing keeps the readings up then. Advice alone: <see cref="TeamBudget.Check"/> decides.
/// </summary>
public static class PlanHeadroom
{
    /// <summary>The field of a plan of several pools that has them, each by the name a <c>quota</c> note gives it (<see cref="QuotaPools"/>).</summary>
    public const string PoolsField = "pools";

    /// <summary>How long ago a reading may have been made: as long as the bar keeps a plan no pane draws on. A window of a week stays unreset for days after it, while the plan may be used elsewhere.</summary>
    public static readonly TimeSpan MaxAge = PlanLinger.Kept;

    /// <summary>From what age a reading is worth reading again before the next ls.</summary>
    private static readonly TimeSpan RefreshAge = TimeSpan.FromMinutes(1);

    /// <summary>Each plan in use (<see cref="InUse"/>) with a fresh reading, by the name limits gives it; null when none has. A reading of another host's plan has another id, and is not in it.</summary>
    /// <param name="agents">The agents in Settings.</param>
    /// <param name="chatGpt">The account Codex is logged in as, as far as is known: a ChatGPT reading of another one does not count (<see cref="PlanAccount.Owned"/>).</param>
    public static JsonObject? Json(IReadOnlyDictionary<string, LimitReading> readings, IReadOnlyDictionary<string, int> budgets, IReadOnlyCollection<AgentDefinition> agents, PlanAccount? chatGpt, DateTimeOffset now)
    {
        var plans = new JsonObject();
        foreach (var (plan, _) in TeamBudget.Plans)
        {
            if (!InUse(plan, agents) || readings.GetValueOrDefault(plan) is not { } reading) continue;
            if (plan == QuotaPools.ChatGpt && chatGpt is not null)
            {
                if (chatGpt.Owned(reading) is not { } owned) continue;
                reading = owned;
            }
            if (ForPlan(plan, reading, budgets, now) is { } headroom) plans[NameOf(plan)] = headroom;
        }
        return plans.Count > 0 ? plans : null;
    }

    /// <summary>
    /// Whether <paramref name="plan"/>, by its id or its name in limits, is one an agent on this PC may draw on: not once each agent of it here is off, or undecided, in Settings → Agents.
    /// The ChatGPT plan is OpenCode's too. One that no agent in <paramref name="agents"/> is of was not turned off.
    /// </summary>
    public static bool InUse(string plan, IEnumerable<AgentDefinition> agents)
    {
        var id = NameOf(plan) == QuotaPools.Antigravity ? AntigravityId : plan;
        var own = agents.Where(agent => agent is { Id: not null, Host: null } && (TeamBudget.PlanOf(agent.ToolId) == id || id == QuotaPools.ChatGpt && agent.ToolId == "opencode")).ToList();
        return own.Count == 0 || own.Any(agent => agent.IsOn);
    }

    /// <summary>The tools whose plan's kept reading is to be read again for the next ls, off the window's thread: those of a plan in use with none in <paramref name="readings"/>, or one that is not of this minute.</summary>
    public static IEnumerable<string> ToRefresh(IReadOnlyDictionary<string, LimitReading> readings, IReadOnlyCollection<AgentDefinition> agents, DateTimeOffset now) =>
        new[] { "claude", "codex", "agy" }.Where(tool => QuotaSignals.HintPlan(tool) is { } plan && InUse(plan, agents) && !(readings.GetValueOrDefault(plan) is { } reading && now - reading.ReadAt < RefreshAge));

    /// <summary>
    /// What is left of <paramref name="plan"/>, which is its id among SicTerm's readings and budgets (<see cref="TeamBudget.Plans"/>) or its name in limits, by its fullest fresh window; null without one. Antigravity has no window over all its models, so with several pools
    /// it has <see cref="PoolsField"/> alone, and one window or two that no pool is named for (kept before pools were read) are left out, since they would pass for all of it. Claude's pools of single models stand beside its plan-wide windows, without the budget, which is not of them.
    /// </summary>
    public static JsonObject? ForPlan(string plan, LimitReading reading, IReadOnlyDictionary<string, int> budgets, DateTimeOffset now)
    {
        var pooled = NameOf(plan) == QuotaPools.Antigravity;
        var budget = TeamBudget.Clamp(budgets.GetValueOrDefault(pooled ? AntigravityId : plan));
        var only = PoolName(plan, reading.PoolId);
        var headroom = pooled && (reading.Pools is { Count: > 0 } || only is null) ? null : Of([(reading.Short, reading.ReadAt), (reading.Long, reading.ReadAt)], budget, now);
        if (headroom is not null && only is not null) headroom["pool"] = only;
        var pools = new JsonObject();
        foreach (var pool in reading.Pools ?? [])
            if ((pooled || pool.Id != "all") && PoolName(plan, pool.Id) is { } name && Of([(pool.Short, reading.ReadAt), (pool.Long, reading.ReadAt)], pooled ? budget : null, now) is { } left) pools[name] = left;
        if (pools.Count > 0) (headroom ??= [])[PoolsField] = pools;
        return headroom;
    }

    /// <summary>Antigravity's plan among SicTerm's readings and budgets; limits, quota notes and pools call it by the agent's name.</summary>
    private const string AntigravityId = "gemini";

    private static string NameOf(string plan) => plan == AntigravityId ? QuotaPools.Antigravity : plan;

    /// <summary>A pool as a quota note names it; null for one whose key is not of that form, which is some agent's text.</summary>
    private static string? PoolName(string plan, string? pool) => QuotaPools.Of(NameOf(plan), pool);

    /// <param name="windows">Each window with when it was read.</param>
    private static JsonObject? Of((LimitWindow? Window, DateTimeOffset ReadAt)[] windows, int? budget, DateTimeOffset now)
    {
        // One read too long ago may be the fuller by now, so the other alone would tell of room there may not be.
        if (windows.Any(item => item.Window is { } old && now < old.ResetsAt && now - item.ReadAt > MaxAge)) return null;
        // Of two as full, the one that resets later holds the plan up longer.
        if (windows.Where(item => item.Window is { } read && TeamBudget.Fresh(read, item.ReadAt, now)).Select(item => item.Window!).OrderByDescending(window => window.UsedPercent).ThenByDescending(window => window.ResetsAt)
            .FirstOrDefault() is not { } window) return null;
        // Nothing is left exactly where the state says so (StateWord), however the share rounds: 79.6% of an 80% budget is 79% used and 1% left.
        var most = budget ?? 100;
        var spent = window.UsedPercent >= most;
        var used = (int)Math.Round(Math.Clamp(window.UsedPercent, 0, 100));
        if (!spent) used = Math.Min(used, most - 1);
        var left = new JsonObject { ["used_percent"] = used };
        if (budget is { } share) left["budget_percent"] = share;
        left["headroom_percent"] = spent ? 0 : most - used;
        if (window.Label.Length > 0) left["window"] = window.Label;
        if (StateWord(window, budget, now) is { } state) left["state"] = state;
        left["resets_at"] = QuotaAnswer.Iso(window.ResetsAt);
        return left;
    }

    /// <summary>How the window stands (<see cref="UsageLimits.State"/>), and whether the budget guard refuses its plan; null when its pace is not known.</summary>
    private static string? StateWord(LimitWindow window, int? budget, DateTimeOffset now) => UsageLimits.State(window, now) switch
    {
        LimitState.Reached => "reached",
        _ when window.UsedPercent >= budget => "budget_reached",
        LimitState.Near => "near",
        LimitState.Ahead => "ahead",
        LimitState.OnPace => "on_pace",
        _ => null
    };

    /// <summary>What a line of <c>sic limits</c> says of the <c>headroom</c> it was given, or of <paramref name="pool"/> in it: " · headroom 35% of the 80% budget (5h)"; empty without one.</summary>
    internal static string Words(JsonNode? headroom, string plan, string? pool = null)
    {
        var left = pool is null ? headroom : PoolName(plan, pool) is { } name ? headroom?[PoolsField]?[name] : null;
        if (left?["headroom_percent"] is not { } percent) return "";
        return " · headroom " + percent + "%" + (left["budget_percent"] is { } budget ? " of the " + budget + "% budget" : "") + (left["window"] is { } window ? " (" + window + ")" : "");
    }
}
