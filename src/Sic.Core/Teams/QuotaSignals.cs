using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Limits;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>A profile's pool that a kept reading shows at its limit, for <c>ls</c> and <c>spawn</c>: advisory, since the reading may be stale.</summary>
public sealed record QuotaHint(string Pool, DateTimeOffset ResetsAt);

/// <summary>What Limit reached on a sub-agent needs now (<see cref="QuotaSignals.LookAt"/>): nothing, to be taken off, or a look at the plan's reading.</summary>
public enum LimitLook { None, TakeOff, ReadPlan }

/// <summary>
/// How SicTerm tells that a sub-agent stopped at its usage limit, from typed signals: never words an agent or a provider wrote, and never the screen but
/// Antigravity's, which has no other sign. Formats as read from the installed agents, read-only, on December 19, 2026:
/// <list type="bullet">
/// <item>Claude Code 2.1.353: the StopFailure hook, run in place of Stop when a turn ends on an API error, with the error's type
/// in <c>error</c> (<see cref="ClaudeErrors"/>). <c>rate_limit</c> is the usage limit; any other type ends the turn as error.</item>
/// <item>OpenCode 2.6.3: an <c>idle</c> row in <c>session_message</c> (Session.Message.Idle) whose <c>outcome</c> is
/// <c>failed</c> after the provider's retries, with <c>error.type</c> a word of its own (<see cref="OpenCodeQuotaErrors"/>).</item>
/// <item>Codex 0.179.0: the <c>task_complete</c> that ends a turn in its rollout carries an <c>error</c> whose <c>codex_error_info</c> is
/// <c>usage_limit_exceeded</c> (read on December 23, 2026), with no report that the agent is at rest, so the rollout is watched for one while a turn is
/// open (<see cref="TurnFailure"/>). The pool and its reset are of the plan's windows, which the rollout carries with each token count
/// (<see cref="FromCodexFailure"/>). Without such an end, a window used to 100 is taken once the sub-agent has stopped (<see cref="FromCodexRollout"/>).</item>
/// <item>Antigravity 1.5.30: no typed signal is known, and its transcript only stops, so its screen is followed while a turn is open, for its own whole message or
/// its prompt for an upgrade alone (<see cref="AgyQuotaWatch"/>, December 28, 2026). Its and Claude Code's windows are kept for the account as a
/// whole, not for one session, so they never decide a sub-agent's stop; they only advise <c>ls</c> and <c>spawn</c>.</item>
/// </list>
/// </summary>
public static class QuotaSignals
{
    /// <summary>The words a sub-agent's header shows while it is stopped at its limit.</summary>
    public const string HeaderBadge = "Limit reached";

    /// <summary>Claude Code's StopFailure error types, as its hooks documentation lists them: the only words <c>sic hook stop-failure</c> passes on.</summary>
    public static IReadOnlyList<string> ClaudeErrors { get; } =
    [
        "rate_limit", "authentication_failed", "oauth_org_not_allowed", "account_on_hold", "billing_error", "invalid_request",
        "model_not_found", "server_error", "max_output_tokens", "cloud_credential_error", "unknown"
    ];

    /// <summary>The StopFailure error type that is a usage limit; every other type ends a sub-agent's turn as error.</summary>
    public const string ClaudeQuotaError = "rate_limit";

    /// <summary><paramref name="error"/> when it is one of <see cref="ClaudeErrors"/> exactly; null for anything else.</summary>
    public static string? ClaudeError(string? error) => error is not null && ClaudeErrors.Contains(error) ? error : null;

    /// <summary>A Claude Code sub-agent's StopFailure: a stop at its limit for <see cref="ClaudeQuotaError"/>, nothing for any other type.</summary>
    public static QuotaStop? FromClaudeStopFailure(string? error) =>
        ClaudeError(error) == ClaudeQuotaError ? new QuotaStop(QuotaSource.Hook, null, null) : null;

    /// <summary>
    /// The time a StopFailure hook reported it fired, as <c>sic hook stop-failure</c> writes it: a round-trip ISO-8601 time
    /// ("o"), parsed exactly; null for anything else.
    /// </summary>
    public static DateTimeOffset? HookTime(string? text) =>
        text is { Length: <= 40 } && DateTimeOffset.TryParseExact(text, "o", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) ? at : null;

    /// <summary>A Claude Code session id as SicTerm assigns it and the hook reports it: a GUID in its usual form; null for anything else.</summary>
    public static string? SessionId(string? text) =>
        text is { Length: 36 } && Guid.TryParseExact(text, "D", out var id) ? id.ToString("D") : null;

    /// <summary>
    /// Whether a hook's session may be the pane's: once the pane's session is known, only the same GUID is (a hook with none, or
    /// with one that is not a GUID, is not); while it is not known, any. A hook from another session (a /clear moved the agent to
    /// one SicTerm has not followed) is not the lead's turn.
    /// </summary>
    public static bool SameSession(string? hookSession, string? paneSession) =>
        string.IsNullOrEmpty(paneSession) || (SessionId(hookSession) is { } hook && SessionId(paneSession) is { } pane && hook == pane);

    /// <summary>
    /// Whether a Claude Code Stop hook's session may be the pane's: it must always be a GUID (<see cref="SessionId"/>), so a
    /// report with none or a malformed one is never taken, and, once the pane's session is known, the same one
    /// (<see cref="SameSession"/>). While the pane's session is not yet known, any GUID is.
    /// </summary>
    public static bool StopHookSession(string? hookSession, string? paneSession) =>
        SessionId(hookSession) is not null && SameSession(hookSession, paneSession);

    /// <summary>Unix milliseconds as a time; null outside the range a time can hold, so a malformed row is no evidence rather than an error.</summary>
    public static DateTimeOffset? FromUnixMilliseconds(long milliseconds) => SqliteHistory.FromUnixMilliseconds(milliseconds);

    /// <summary>OpenCode's error types that end a session's run at a usage limit or a provider's quota.</summary>
    public static IReadOnlyList<string> OpenCodeQuotaErrors { get; } =
        ["provider.quota", "provider.rate-limit", "provider.chatgpt-limit", "provider.chatgpt-workspace-limit", "provider.free-limit", "provider.go-limit"];

    /// <summary>
    /// What an OpenCode <c>idle</c> row says its session's work failed on, as one of <see cref="ClaudeErrors"/>: a model it does not have, or an error SicTerm has no
    /// word for. Null for work that did not fail, and for a stop at a limit (<see cref="FromOpenCodeIdle"/>). The error's message is never read.
    /// </summary>
    internal static string? OpenCodeFailure(JsonElement idle)
    {
        if (idle.ValueKind != JsonValueKind.Object || Word(idle, "outcome") != "failed") return null;
        var type = idle.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? Word(error, "type") : null;
        return type is not null && OpenCodeQuotaErrors.Contains(type) ? null : type == "provider.no-route" ? "model_not_found" : "unknown";
    }

    /// <summary>
    /// The last words of an OpenCode turn, with how its <c>idle</c> row says it ended when that was not well: failed, a stop at a limit included, or interrupted.
    /// The words are then what was said until it did. Also for a record of the turn's end itself.
    /// </summary>
    internal static TranscriptMessage OpenCodeEnded(TranscriptMessage last, JsonElement idle) => (idle.ValueKind == JsonValueKind.Object ? Word(idle, "outcome") : null) switch
    {
        "failed" => last with { Failure = OpenCodeFailure(idle) ?? ClaudeQuotaError },
        "interrupted" => last with { Aborts = true },
        _ => last
    };

    /// <summary>
    /// One OpenCode <c>idle</c> row: a stop at a limit when it was written at or after <paramref name="since"/> (its own time, in
    /// Unix milliseconds; none is no stop), its <c>outcome</c> is <c>failed</c>, and its <c>error.type</c> is one of
    /// <see cref="OpenCodeQuotaErrors"/>. The error's message is never read.
    /// </summary>
    public static QuotaStop? FromOpenCodeIdle(string? data, long createdMilliseconds, DateTimeOffset since)
    {
        if (data is null || createdMilliseconds <= 0 || FromUnixMilliseconds(createdMilliseconds) is not { } created || created < since) return null;
        try
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Word(root, "outcome") != "failed") return null;
            if (!root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return null;
            return Word(error, "type") is { } type && OpenCodeQuotaErrors.Contains(type) ? new QuotaStop(QuotaSource.Log, null, null) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// An OpenCode sub-agent's session in opencode.db, read-only: its newest <c>idle</c> row, as <see cref="FromOpenCodeIdle"/>
    /// reads it. Null when the database cannot be read or the run did not end at a limit.
    /// </summary>
    public static QuotaStop? ReadOpenCode(string database, string session, DateTimeOffset since)
    {
        if (!File.Exists(database)) return null;
        try
        {
            return OpenCodeHistoryReader.ReadDatabase(database, connection =>
            {
                if (!OpenCodeHistoryReader.AreTables(connection, ["session_message"])) return null;
                using var query = connection.CreateCommand();
                query.CommandText = "SELECT time_created,data FROM session_message WHERE session_id=$id AND type='idle' ORDER BY seq DESC LIMIT 1";
                query.Parameters.AddWithValue("$id", session);
                using var reader = query.ExecuteReader();
                if (!reader.Read() || reader.IsDBNull(1)) return null;
                return FromOpenCodeIdle(reader.GetString(1), reader.IsDBNull(0) ? 0 : reader.GetInt64(0), since);
            });
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or InvalidCastException) { return null; }
    }

    /// <summary>
    /// A Codex sub-agent's own rollout: its newest token count that has a time of its own, at its limit (<see cref="FromSessionReading"/>).
    /// The rollout is the sub-agent's session alone, so its windows are the plan it runs on, whichever account that is.
    /// </summary>
    public static QuotaStop? FromCodexRollout(string path, DateTimeOffset now) =>
        FromSessionReading(UsageLimits.FromCodexRollout(path, requireTimestamp: true), QuotaPools.ChatGpt, "all", now);

    /// <summary>
    /// The stop of a Codex turn whose own end says it was the usage limit: that is certain, and only the turn's last reading of the plan before that end
    /// can say which window it was: one between its own start and that end, never an earlier request's. It does when one window alone was near its limit
    /// (Codex stops by its own count, and 95 was seen just before) and none had reset between the two. Otherwise, as when the limit was reached before the turn and Codex wrote no windows, neither pool nor reset is given.
    /// </summary>
    /// <param name="since">When the turn began: others may have used the plan since a reading made before.</param>
    public static QuotaStop FromCodexFailure(string path, DateTimeOffset since)
    {
        var tail = AgentFiles.Read(path, log => { var (text, cut) = AgentFiles.Tail(log, 256 * 1024); return new { Lines = text.Split('\n'), Cut = cut }; });
        var lines = tail?.Lines ?? [];
        var end = Array.FindLastIndex(lines, line => TranscriptTail.CodexLimitAt(line) is not null);
        var start = end < 0 || TurnOf(lines[end], "task_complete") is not { } failed ? -1 : Array.FindLastIndex(lines, end, line => TurnOf(line, "task_started") == failed);
        // A long turn's start may lie before what was read: with no other turn's start in it, all of it up to the end is that turn's.
        if (start < 0 && end >= 0 && tail is { Cut: true } && !lines.Take(end).Any(line => TurnOf(line, "task_started") is not null)) start = 0;
        var reading = start < 0 ? null : lines[start..end].Reverse().Where(line => line.Contains("\"rate_limits\"", StringComparison.Ordinal))
            .Select(line => UsageLimits.FromCodexRecord(line, requireTimestamp: true)).FirstOrDefault(found => found is not null);
        return reading is not null && reading.ReadAt >= since && reading.Windows.All(window => window.ResetsAt > TranscriptTail.CodexLimitAt(lines[end]))
            && reading.Windows.Where(window => window.UsedPercent >= UsageLimits.NearPercent).ToList() is [var spent]
            ? new(QuotaSource.Log, QuotaPools.Of(QuotaPools.ChatGpt, "all"), spent.ResetsAt) : new(QuotaSource.Log, null, null);
    }

    /// <summary>The turn a line of a Codex rollout is the <paramref name="kind"/> event of, empty where it names none; null for any other line.</summary>
    private static string? TurnOf(string line, string kind)
    {
        if (!line.Contains(kind, StringComparison.Ordinal)) return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
                && payload.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == kind
                ? payload.TryGetProperty("turn_id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : "" : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Whether SicTerm's reading of the plan shows that the limit a sub-agent stopped at has reset: no window near its limit still stands, and either one
    /// of those has run out since the stop, or another had begun after it by the time it was read. A window begins anew only at a reset, so an old reading
    /// written again never passes, nor does one of a window that is yet to come. A reading dated later than now shows nothing.
    /// </summary>
    public static bool ResetSince(LimitReading reading, DateTimeOffset stoppedAt, DateTimeOffset now)
    {
        var near = reading.Windows.Where(window => window.UsedPercent >= UsageLimits.NearPercent).ToList();
        return reading.ReadAt <= now && near.All(window => window.ResetsAt <= now)
            && (near.Any(window => window.ResetsAt > stoppedAt)
                || reading.Windows.Any(window => window.Length > TimeSpan.Zero && window.ResetsAt - window.Length is var began && stoppedAt < began && began <= reading.ReadAt));
    }

    /// <summary>How often the plan of a sub-agent stopped at its limit is looked at for a reset.</summary>
    public static readonly TimeSpan PlanLookEvery = TimeSpan.FromSeconds(30);

    /// <summary>
    /// What Limit reached needs, looked at again and again since time alone ends a limit and nothing says so: to be taken off once the sub-agent is not held
    /// any more (<see cref="ChildTurns.State"/> goes by the reset's time), and until then the plan's reading now and then, which may show a reset no record told of.
    /// </summary>
    /// <param name="shown">Whether its header says Limit reached.</param>
    /// <param name="sincePlanLook">Since the plan's reading was last looked at for it.</param>
    public static LimitLook LookAt(bool shown, ChildState state, TimeSpan sincePlanLook) =>
        state == ChildState.Quota ? sincePlanLook >= PlanLookEvery ? LimitLook.ReadPlan : LimitLook.None : shown ? LimitLook.TakeOff : LimitLook.None;

    /// <summary>
    /// What the sub-agent's own records say of a turn that looks stopped (<see cref="ChildTurns.QuotaSuspect"/>), read once, as
    /// each agent allows: OpenCode's failed idle when it reported an error or stopped (a typed record; a prompt is never one);
    /// Codex's own windows at their limit when it reported an error or waits on a prompt, or stopped and no reply was found
    /// (<paramref name="noReply"/>). Nothing for any other agent: Claude Code's comes by its hook, and Antigravity
    /// keeps no record of its own session's limit that SicTerm can read.
    /// </summary>
    public static QuotaStop? Read(string tool, TranscriptSource? transcript, DateTimeOffset since, QuotaSuspicion why, bool noReply, DateTimeOffset now) => tool switch
    {
        "opencode" when transcript is { SessionId: { } session } && why != QuotaSuspicion.Blocked => ReadOpenCode(transcript.Path, session, since),
        "codex" when transcript is { SessionId: null } && why == QuotaSuspicion.Recorded => FromCodexFailure(transcript.Path, since),
        "codex" when transcript is { SessionId: null } && (why != QuotaSuspicion.Stopped || noReply) => FromCodexRollout(transcript.Path, now),
        _ => null
    };

    /// <summary>
    /// A reading of the sub-agent's own session: a stop at its limit when a window is used to 100 and has not reset by
    /// <paramref name="now"/>, whenever the reading was taken (a pool spent before the turn began stops it as surely); the reset
    /// is the latest of the spent windows'. 99 is not a stop, nor a window past its reset.
    /// </summary>
    public static QuotaStop? FromSessionReading(LimitReading? reading, string plan, string pool, DateTimeOffset now)
    {
        if (reading is null) return null;
        var spent = reading.Windows.Where(window => UsageLimits.State(window, now) == LimitState.Reached).ToList();
        return spent.Count == 0 ? null : new QuotaStop(QuotaSource.Limits, QuotaPools.Of(plan, pool), spent.Max(window => window.ResetsAt));
    }

    /// <summary>
    /// The pool a profile would draw on, when a kept reading shows it at its limit: Claude Code's plan-wide windows, the ChatGPT
    /// plan for Codex, and for Antigravity the pool whose group lists the profile's model by name (<see cref="AgyQuotaGroups.PoolOf"/>),
    /// never the first pool for want of one. Null for any other agent, a model whose pool is not known, or a pool not at its limit.
    /// <paramref name="readings"/> are SicTerm's kept readings by plan: claude, chatgpt and gemini (Antigravity's).
    /// </summary>
    public static QuotaHint? Hint(string tool, string? model, IReadOnlyDictionary<string, LimitReading> readings, AgyQuotaGroups? groups, DateTimeOffset now)
    {
        if (HintPlan(tool) is not { } plan) return null;
        switch (tool)
        {
            case "claude": return Spent(readings.GetValueOrDefault(plan)?.Windows, QuotaPools.Of(QuotaPools.Claude, "all"), now);
            case "codex": return Spent(readings.GetValueOrDefault(plan)?.Windows, QuotaPools.Of(QuotaPools.ChatGpt, "all"), now);
            default:
                if (model is not { Length: > 0 } || groups is null || readings.GetValueOrDefault(plan)?.Pools is not { Count: > 0 } pools) return null;
                return groups.PoolOf(model, pools) is { } pool ? Spent(pool.Windows, QuotaPools.Of(QuotaPools.Antigravity, pool.Id), now) : null;
        }
    }

    /// <summary>
    /// The kept reading a tool's hint reads (<see cref="Hint"/>): claude for Claude Code, chatgpt for Codex, gemini for
    /// Antigravity; null for any other tool. Before a hint is given, a fresher reading of that plan, kept by Latest, replaces a
    /// spent one, so a plan read below its limit since gives none.
    /// </summary>
    public static string? HintPlan(string tool) => tool switch { "claude" => "claude", "codex" => "chatgpt", "agy" => "gemini", _ => null };

    /// <summary>A hint as <c>ls</c> shows it on a profile: <c>{"pool": …, "state": "reached", "resets_at": …}</c>, ISO-8601 UTC.</summary>
    public static JsonObject HintJson(QuotaHint hint) => new() { ["pool"] = QuotaPools.Valid(hint.Pool), ["state"] = "reached", ["resets_at"] = QuotaAnswer.Iso(hint.ResetsAt) };

    /// <summary><c>spawn</c>'s warning when the profile it started draws on a pool a kept reading shows at its limit.</summary>
    public const string SpawnWarning = "quota_reached";

    private static QuotaHint? Spent(IEnumerable<LimitWindow>? windows, string? pool, DateTimeOffset now)
    {
        if (pool is null || windows is null) return null;
        var spent = windows.Where(window => UsageLimits.State(window, now) == LimitState.Reached).ToList();
        return spent.Count == 0 ? null : new QuotaHint(pool, spent.Max(window => window.ResetsAt));
    }

    private static string? Word(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
