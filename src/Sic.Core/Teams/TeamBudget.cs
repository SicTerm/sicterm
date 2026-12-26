using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>A plan's fresh reading at or above the share Settings → SicTeams sets for it (<see cref="TeamBudget.Check"/>).</summary>
/// <param name="Plan">The plan's id among SicTerm's readings: claude, chatgpt, gemini (Antigravity's) or grok.</param>
/// <param name="Pool">The pool's name when the plan reports several (Antigravity's model groups); null for the plan as a whole.</param>
/// <param name="UsedPercent">The share of the window used, as read.</param>
/// <param name="Threshold">The share set in Settings → SicTeams.</param>
/// <param name="ResetsAt">When the window resets.</param>
/// <param name="Window">The window's short label (5h, 7d); empty when its length is not known.</param>
public sealed record BudgetBreach(string Plan, string? Pool, double UsedPercent, int Threshold, DateTimeOffset ResetsAt, string Window);

/// <summary>
/// The budget guard (Settings → SicTeams): for each of the four plans that report their limits, a share of its usage at which
/// SicTerm refuses <c>spawn</c> and <c>send</c> to a sub-agent on that plan. Off for every plan until a share is set. Only a
/// fresh reading counts: a window that has not reset since it was read, read within that window, so usage that can only have
/// grown since stands. With no such reading, or no share set, only the count limits apply.
/// </summary>
public static class TeamBudget
{
    /// <summary>The lowest and highest share a plan's guard takes, in percent; none (or 0) is off.</summary>
    public const int Min = 1, Max = 100;

    /// <summary>The plans the guard reads, by their ids among SicTerm's readings, with the names Settings shows.</summary>
    public static IReadOnlyList<(string Plan, string Name)> Plans { get; } =
        [("claude", "Claude"), ("chatgpt", "ChatGPT"), ("gemini", "Antigravity"), ("grok", "Grok")];

    /// <summary>The plan a tool draws on, including the provider of a multi-provider session.</summary>
    public static string? PlanOf(string tool, string? provider = null) => tool switch
    {
        "claude" => "claude", "codex" => "chatgpt", "agy" => "gemini", "grok" => "grok",
        "opencode" => provider?.Trim().ToLowerInvariant() switch
        {
            ChatGptPlan.OpenCodeProvider or ChatGptPlan.CodexProvider => "chatgpt",
            ClaudeStatusLine.Provider => "claude",
            _ => null
        },
        _ => null
    };

    /// <summary>The provider in "provider/model", or in "provider/" where the model is not known; null for a model that names none.</summary>
    public static string? ModelProvider(string? model) => model?.IndexOf('/') is > 0 and var slash ? model[..slash] : null;

    /// <summary>Read the session even when the usage bar is hidden. Before the session exists, use the launch
    /// model. OpenCode's includes its inline configuration.</summary>
    public static string? ProviderOf(AgentDefinition agent, string? model, string? session)
    {
        if (session is { Length: > 0 } && agent.ToolId == "opencode")
        {
            try
            {
                if (OpenCodeHistoryReader.Provider(agent, session) is { } active && !string.IsNullOrWhiteSpace(active)) return active;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
            {
                return null;
            }
        }
        return ModelProvider(model);
    }

    /// <summary>A plan's name as Settings shows it; the id itself for one not known.</summary>
    public static string Name(string plan) => Plans.FirstOrDefault(item => item.Plan == plan).Name ?? plan;

    /// <summary>A share set in Settings: null when it is none or 0 (off), else within <see cref="Min"/> and <see cref="Max"/>.</summary>
    public static int? Clamp(int? percent) => percent is not { } value || value <= 0 ? null : Math.Clamp(value, Min, Max);

    /// <summary>The shares Settings keeps, as loaded: known plans only, each clamped, and none that is off.</summary>
    public static Dictionary<string, int> Clean(IReadOnlyDictionary<string, int>? thresholds)
    {
        var clean = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (plan, _) in Plans)
            if (thresholds?.GetValueOrDefault(plan) is var value && Clamp(value) is { } kept) clean[plan] = kept;
        return clean;
    }

    /// <summary>How far ahead of SicTerm's clock a reading's time may be (a clock read a moment apart on the same PC); any later is no reading.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether a window read at <paramref name="readAt"/> still tells the usage now: it has not reset, was read within it, and was
    /// not read in the future (a reading dated ahead of <see cref="ClockSkew"/> is no reading, whatever it says).
    /// </summary>
    public static bool Fresh(LimitWindow window, DateTimeOffset readAt, DateTimeOffset now) =>
        now < window.ResetsAt && readAt <= now + ClockSkew && (window.Length <= TimeSpan.Zero || readAt >= window.ResetsAt - window.Length);

    /// <summary>
    /// The fullest fresh window at or above its budget. Antigravity uses the matching pool when known, otherwise
    /// all pools. OpenCode with no identifiable plan checks both supported plans.
    /// </summary>
    public static BudgetBreach? Check(string tool, string? model, IReadOnlyDictionary<string, int> thresholds, IReadOnlyDictionary<string, LimitReading> readings,
        AgyQuotaGroups? groups, DateTimeOffset now, string? provider = null)
    {
        if (PlanOf(tool, provider ?? ModelProvider(model)) is { } plan) return Breach(plan);
        return tool == "opencode" ? Breach("chatgpt") ?? Breach("claude") : null;

        BudgetBreach? Breach(string id)
        {
            if (Clamp(thresholds.GetValueOrDefault(id)) is not { } threshold || readings.GetValueOrDefault(id) is not { } reading) return null;
            BudgetBreach? fullest = null;
            void Consider(IEnumerable<LimitWindow> windows, string? pool = null)
            {
                foreach (var window in windows)
                    if (Fresh(window, reading.ReadAt, now) && window.UsedPercent >= threshold && (fullest is null || window.UsedPercent > fullest.UsedPercent))
                        fullest = new(id, pool, window.UsedPercent, threshold, window.ResetsAt, window.Label);
            }

            if (id == "gemini" && reading.Pools is { Count: > 0 } pools)
            {
                if (model is { Length: > 0 } && groups?.PoolOf(model, pools) is { } match) Consider(match.Windows, match.DisplayName);
                else foreach (var pool in pools) Consider(pool.Windows, pool.DisplayName);
            }
            else Consider(reading.Windows);
            return fullest;
        }
    }

    /// <summary>
    /// The lead's own plan, for a wake (<see cref="TeamWake"/>). The pool that applies is resolved first and only its
    /// reading is judged: the plan the tool draws on (a provider for OpenCode), and for Antigravity the pool of the
    /// model of its last turn. OK when no budget is set for that plan. Unknown, failing closed, when a budget is set anywhere
    /// the lead may draw on but its plan or pool cannot be told (no model, no mapping, no group for it), or the pool has no
    /// reading, or any of its windows is not fresh (reset since it was read, or read in the future). Reached when a window of it
    /// is at or above the budget.
    /// </summary>
    public static WakeBudget Evaluate(string tool, string? model, IReadOnlyDictionary<string, int> thresholds, IReadOnlyDictionary<string, LimitReading> readings,
        AgyQuotaGroups? groups, DateTimeOffset now, string? provider = null, bool showUsageLimits = true, DateTimeOffset? restedAt = null)
    {
        provider ??= ModelProvider(model);
        var plan = PlanOf(tool, provider);
        if (plan is null)
        {
            // A provider that is known and draws on no plan here: no budget is of it.
            if (tool == "opencode" && !string.IsNullOrWhiteSpace(provider)) return WakeBudget.Ok;
            string[] possible = tool == "opencode" ? ["chatgpt", "claude"] : [.. Plans.Select(item => item.Plan)];
            return possible.Any(id => Clamp(thresholds.GetValueOrDefault(id)) is not null) ? WakeBudget.Unknown : WakeBudget.Ok;
        }
        if (Clamp(thresholds.GetValueOrDefault(plan)) is not { } threshold) return WakeBudget.Ok;
        if (readings.GetValueOrDefault(plan) is not { } reading) return WakeBudget.Unknown;
        // Hidden limits stop the live watchers. A cached window can remain valid for days without a new reading.
        if (!showUsageLimits && (restedAt is null || reading.ReadAt < restedAt)) return WakeBudget.Unknown;
        IReadOnlyList<LimitWindow> windows;
        if (plan == "gemini")
        {
            // Antigravity: the pool of the model of its last turn, never any pool's freshness standing in for it. A reading of
            // one pool names it (PoolId); one that names no pool cannot say whose windows it holds.
            IReadOnlyList<QuotaPool>? pools = reading.Pools is { Count: > 0 } several ? several
                : reading.PoolId is { Length: > 0 } only ? [new QuotaPool(only, only, reading.Short, reading.Long)] : null;
            if (pools is null || model is not { Length: > 0 } || groups is null || groups.Stale(now) || groups.PoolOf(model, pools) is not { } match) return WakeBudget.Unknown;
            windows = [.. match.Windows];
        }
        else windows = [.. reading.Windows];
        if (windows.Count == 0 || windows.Any(window => !Fresh(window, reading.ReadAt, now))) return WakeBudget.Unknown;
        return windows.Any(window => window.UsedPercent >= threshold) ? WakeBudget.Reached : WakeBudget.Ok;
    }

    /// <summary>
    /// The reading a wake may judge for a plan other than ChatGPT: the newer of the kept one just read and the one SicTerm holds, only
    /// when the read worked (<see cref="KeptRead.Valid"/>); a refresh that failed (no file, one that could not be read or holds no
    /// reading) leaves none, so a reading held from before never stands in for it.
    /// </summary>
    public static LimitReading? Refreshed(KeptRead read, LimitReading? disk, LimitReading? held) =>
        read == KeptRead.Valid ? UsageLimits.Latest(held, disk) : null;

    /// <summary>
    /// The ChatGPT plan's reading a wake may judge: none unless Codex's login was read now (<paramref name="currentKey"/>, null when
    /// its file could not be read) and the account observed from it is that login (a kept account standing in for an unread file is
    /// not); then the newer of the kept reading on disk and the one SicTerm holds, each counted from the account's start, the held
    /// one only while the account is the one last published (<paramref name="known"/>) and it was kept under that same account
    /// (<paramref name="heldOwner"/>, <see cref="HeldAccountReading.Owner"/>), since it may be the previous account's, dated after
    /// the new one's start by a clock running ahead; each only when it is the account's own (<see cref="PlanAccount.Owned"/>: kept
    /// under it, or naming no account and clear of the change's clock skew); none when the kept file's read failed
    /// (<see cref="Refreshed"/>).
    /// </summary>
    public static LimitReading? ChatGptReading(string? currentKey, PlanAccount? account, PlanAccount? known, KeptRead read, LimitReading? disk, LimitReading? held,
        string? heldOwner)
    {
        if (read != KeptRead.Valid || currentKey is null || account is null || account.IsUnreadable || account.Key != currentKey) return null;
        return UsageLimits.Latest(account.Owned(disk), account == known && heldOwner == account.Key ? account.Owned(held) : null);
    }

    /// <summary>The refusal's words: the plan and pool, the share used against the one set, and when the window resets, ISO-8601 UTC.</summary>
    public static string Message(BudgetBreach breach)
    {
        var what = Name(breach.Plan) + (breach.Pool is { Length: > 0 } pool ? " (" + pool + ")" : "");
        var window = breach.Window.Length > 0 ? breach.Window + " window" : "window";
        return $"{what} usage is at {Math.Round(breach.UsedPercent)}% of its {window}, at or above the {breach.Threshold}% budget in Settings → SicTeams. " +
            $"It resets at {QuotaAnswer.Iso(breach.ResetsAt)}. Nothing was started or sent.";
    }
}
