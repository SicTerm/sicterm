using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sic.Core.Teams;

/// <summary>
/// What told SicTerm a sub-agent stopped at its usage limit: a typed hook report (Claude Code's StopFailure), a typed record in
/// the agent's own log (OpenCode's failed idle; Antigravity's own message counts as one, though only its screen may have it, <see cref="AgyQuotaWatch"/>), or the sub-agent's own session reading of its plan's windows (Codex's rollout).
/// </summary>
public enum QuotaSource { Hook, Log, Limits }

/// <summary>
/// A sub-agent's turn that ended at a usage limit: where that was read, the plan's pool when it is known for certain
/// (<see cref="QuotaPools"/>), and when the pool resets when the reading says. Nothing in it is text an agent or a provider wrote.
/// </summary>
public sealed record QuotaStop(QuotaSource Source, string? Pool, DateTimeOffset? ResetsAt)
{
    /// <summary>The source's word on the wire: hook, log or limits.</summary>
    public string SourceWord => Source switch { QuotaSource.Hook => "hook", QuotaSource.Log => "log", _ => "limits" };

    /// <summary>The same stop with a pool <see cref="QuotaPools"/> accepts, else none.</summary>
    public QuotaStop Sanitized() => Pool is null || QuotaPools.Valid(Pool) is not null ? this : this with { Pool = null };
}

/// <summary>
/// The pools a quota stop or hint may name: <c>&lt;plan&gt;:&lt;pool&gt;</c>, the plan one of SicTerm's own words (claude, chatgpt,
/// antigravity) and the pool the agent's own key for it (all, gemini, 3p), both short words of lowercase letters, digits, '_'
/// and '-'. A display name, a model string or anything else is never a pool.
/// </summary>
public static partial class QuotaPools
{
    public const string Claude = "claude", ChatGpt = "chatgpt", Antigravity = "antigravity";

    /// <summary>The plans a pool may belong to.</summary>
    public static IReadOnlyList<string> Plans { get; } = [Claude, ChatGpt, Antigravity];

    [GeneratedRegex("^[a-z0-9_-]{1,24}:[a-z0-9_-]{1,32}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    /// <summary><paramref name="pool"/> when it has the shape and a known plan; null otherwise.</summary>
    public static string? Valid(string? pool) =>
        pool is { Length: <= 57 } && Shape().IsMatch(pool) && Plans.Contains(pool[..pool.IndexOf(':')]) ? pool : null;

    /// <summary>The pool <paramref name="id"/> of <paramref name="plan"/>, or null when the two do not make a valid pool.</summary>
    public static string? Of(string plan, string? id) => id is null ? null : Valid(plan + ":" + id);
}

/// <summary>
/// The answer a <c>wait</c> gives for a turn that ended at a usage limit, a closed schema: the status, the turn id, the pool or
/// null, the reset as ISO-8601 UTC or null, the source's word, a null reply, who drives the sub-agent, and SicTerm's own fixed
/// <see cref="Next"/>. No terminal text, model words or error message ever reaches it.
/// </summary>
public static class QuotaAnswer
{
    public const string Next =
        "The sub-agent stopped at its usage limit and this turn is over; do not send to it until ls shows it idle, after the reset. Tell the user in one line. " +
        "To fail over, follow the team rules: close it first or give the backup worktree: true, check limits, pick a profile on a pool that is not exhausted, at most once per task.";

    /// <summary>The fields a quota answer has, in order.</summary>
    public static IReadOnlyList<string> Fields { get; } = ["status", "turn", "pool", "resets_at", "source", "reply", "control", "next"];

    /// <summary>The answer for <paramref name="turn"/>, stopped as <paramref name="stop"/> says.</summary>
    public static JsonObject Json(string turn, QuotaStop stop, ChildControl control) => new()
    {
        ["status"] = WaitAnswer.Quota,
        ["turn"] = TeamIds.TryParseTurn(turn, out _) ? turn : null,
        ["pool"] = QuotaPools.Valid(stop.Pool),
        ["resets_at"] = Iso(stop.ResetsAt),
        ["source"] = stop.SourceWord,
        ["reply"] = null,
        ["control"] = control == ChildControl.User ? "user" : "lead",
        ["next"] = Next
    };

    /// <summary>A time as ISO-8601 UTC to the second (2026-12-19T15:40:00Z), or null.</summary>
    public static string? Iso(DateTimeOffset? at) => at?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
