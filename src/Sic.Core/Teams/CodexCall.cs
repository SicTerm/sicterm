using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>
/// What Codex sends of itself with a tool call (MCP's <c>_meta</c>): the session that calls, and when its turn began. <c>sic mcp</c> hands it to SicTerm in the call's
/// parameters under <see cref="Field"/>, over the pane's own connection. It only tells which of the sessions the pane's launch may own is the one in use
/// (<see cref="CodexPaneSession"/>), so a call that names another moves nothing. The call itself is that session's whatever the pane is in (<see cref="LeadCall"/>).
/// </summary>
/// <param name="At">When SicTerm got the call.</param>
/// <param name="ByUser">The user began the turn. One from the queue may run out of view, so its call says nothing of where the pane is (<see cref="OfPane"/>).</param>
public sealed record CodexCall(string Session, DateTimeOffset TurnStartedAt, DateTimeOffset At, bool ByUser = true)
{
    /// <summary>The parameter's name; no tool has one of its own by it.</summary>
    public const string Field = "codex_call";

    /// <summary>Puts it among a call's <paramref name="arguments"/>, in place of whatever the model wrote there.</summary>
    public static void Put(JsonObject arguments, JsonNode? meta)
    {
        arguments.Remove(Field);
        if (meta is not JsonObject || JsonSerializer.SerializeToElement(meta) is var all && TranscriptReader.Property(all, "x-codex-turn-metadata") is not { ValueKind: JsonValueKind.Object } turn) return;
        if ((TranscriptReader.Text(turn, "thread_id") ?? TranscriptReader.Text(all, "threadId")) is not { } session || !AgentLaunchBuilder.IsExactSessionId("codex", session)
            || TranscriptReader.Text(turn, "thread_source") is not (null or "user")) return;
        var call = new JsonObject { ["session"] = session };
        if (TranscriptReader.Text(turn, "turn_trigger") is not "user") call["user_turn"] = false;
        if (TranscriptReader.Property(turn, "turn_started_at_unix_ms") is { ValueKind: JsonValueKind.Number } began && began.TryGetInt64(out var at)) call["turn_started_at"] = at;
        arguments[Field] = call;
    }

    /// <summary>Takes it out of a call's <paramref name="parameters"/>, which the tools then read as they were; null when there is none, or it cannot be so.</summary>
    public static CodexCall? Take(JsonObject parameters, DateTimeOffset now)
    {
        if (!parameters.Remove(Field, out var sent) || sent is not JsonObject || JsonSerializer.SerializeToElement(sent) is var call && TranscriptReader.Text(call, "session") is not { } session
            || !AgentLaunchBuilder.IsExactSessionId("codex", session)) return null;
        var began = TranscriptReader.Property(call, "turn_started_at") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var ms) && ms > 0 && ms <= now.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : now;
        return new(session, began, now, TranscriptReader.Property(call, "user_turn") is not { ValueKind: JsonValueKind.False });
    }

    /// <summary>What tells of the pane's session once <paramref name="call"/> came: that call when it is of the newest turn the user began, else <paramref name="before"/>.</summary>
    public static CodexCall? OfPane(CodexCall? before, CodexCall call) => !call.ByUser || before?.TurnStartedAt > call.TurnStartedAt ? before : call;

    /// <summary>
    /// Whether the pane was in this call's session as it came: the user began its turn, and since then has begun none that called (<paramref name="newest"/>, by <see cref="OfPane"/>)
    /// and left no session (<paramref name="leftAt"/>, by <see cref="CodexPaneTitle"/>). An older turn of theirs may still run in one the pane has left.
    /// </summary>
    public bool IsWherePaneIs(CodexCall? newest, DateTimeOffset? leftAt) => ByUser && !(newest?.TurnStartedAt > TurnStartedAt) && !(leftAt >= TurnStartedAt);
}

/// <summary>
/// Whether a Codex pane left the session it was in, by the title Codex gives the terminal: "first message | folder", which falls back to the folder alone as another session is
/// opened (/new, /clear, a choice in its list of sessions), and only then takes the other one's words. Panels, an empty Enter and any other key leave it as it is, and
/// so does a new name. A title without the session's words, as the user may have set it, tells of no move, and one that says something is asked, with the whole title after it, none either.
/// </summary>
public sealed class CodexPaneTitle
{
    /// <summary>What stands before the title while something is asked, in both forms Codex 0.180.0 has.</summary>
    private static readonly string[] Asking = ["[ ! ] Action Required", "[ . ] Action Required"];

    private string? _title, _left;

    /// <summary>
    /// When the pane last left a session; null when it never did, or is back before a turn began. A turn in the next one does not end it: Codex reports work a moment before
    /// that session has a file, and until it has, the one left would be taken for the pane's (<see cref="CodexPaneSession.Find"/> looks for one used since).
    /// </summary>
    public DateTimeOffset? LeftAt { get; private set; }

    public void Titled(string title, DateTimeOffset at)
    {
        if (title == _title || Asking.Any(asking => title.StartsWith(asking, StringComparison.Ordinal))) return;
        if (_left is not null) { if (title == _left) (_left, LeftAt) = (null, null); }
        else if (title.Length > 0 && _title?.EndsWith(" | " + title, StringComparison.Ordinal) == true) (_left, LeftAt) = (_title, at);
        _title = title;
    }

    /// <summary>Codex reports work: the turn is of the session shown, which is the next that can be left.</summary>
    public void TurnBegan() => _left = null;
}
