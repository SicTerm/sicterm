using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Hosts;

namespace Sic.Core.Teams;

/// <summary>
/// The names agent teams use, built to carry a host from the start: a pane is its host as <see cref="HostTarget"/> writes it and its id, <c>local:&lt;pane id&gt;</c>,
/// <c>wsl:Ubuntu-24.04:&lt;pane id&gt;</c> or <c>ssh:devbox:&lt;pane id&gt;</c>. A turn is <c>turn_&lt;n&gt;</c> within its pane.
/// </summary>
public static class TeamIds
{
    /// <summary>The written name of this PC's Windows as a host.</summary>
    public const string LocalHost = "local";

    /// <summary>A pane's name on the wire.</summary>
    public static string Pane(string paneId, HostTarget? host = null) => (host ?? HostTarget.Local) + ":" + paneId;

    /// <summary>A pane named on the wire, with or without its host; false for anything else. A bare id means the local host.</summary>
    public static bool TryParsePane(string? value, out string host, out string paneId)
    {
        var parsed = TryParsePane(value, HostTarget.Local, out var target, out paneId);
        host = target.ToString();
        return parsed;
    }

    /// <summary>
    /// A pane named on the wire, a bare id being one on <paramref name="bare"/>. The id follows the last colon, since a host other than
    /// this PC has one of its own. The host is what the name says, which proves nothing of where its sender is (<see cref="TeamServer"/>).
    /// A name has one written form: one with white space around it or a control character in it is refused, not cleaned.
    /// </summary>
    public static bool TryParsePane(string? value, HostTarget bare, out HostTarget host, out string paneId)
    {
        host = bare; paneId = "";
        if (value is not { Length: > 0 } text) return false;
        var colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            if (!HostTarget.TryParse(text[..colon], out var named)) return false;
            host = named;
            text = text[(colon + 1)..];
        }
        if (!IsWord(text) || text.Length > 64) return false;
        paneId = text;
        return true;
    }

    /// <summary>The name of a pane's <paramref name="number"/>th turn.</summary>
    public static string Turn(int number) => "turn_" + number;

    /// <summary>A turn's number; false for anything that is not <c>turn_&lt;n&gt;</c>.</summary>
    public static bool TryParseTurn(string? value, out int number)
    {
        number = 0;
        return value is { Length: > 5 and <= 16 } && value.StartsWith("turn_", StringComparison.Ordinal)
            && int.TryParse(value.AsSpan(5), System.Globalization.NumberStyles.None, null, out number) && number > 0;
    }

    /// <summary>A short random word that names one task, so a conversation an agent saves can be matched to the task that began it.</summary>
    public static string NewNonce() => Words(6);

    /// <summary>A pane's capability token: 128 random bits as hex.</summary>
    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static string Words(int length)
    {
        const string letters = "abcdefghjkmnpqrstuvwxyz23456789";
        return string.Create(length, 0, (span, _) => { for (var i = 0; i < span.Length; i++) span[i] = letters[RandomNumberGenerator.GetInt32(letters.Length)]; });
    }

    private static bool IsWord(string text) => text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}

/// <summary>
/// SicTerm's control protocol: JSON-RPC 2.0, one message a line, UTF-8, over a pipe only the user can open. The first call on a
/// connection is <c>hello</c>, which names the protocol version and the caller's pane and token; the answer names the host and
/// what it can do, so a later client or host (a Linux connector, a phone) negotiates instead of guessing.
/// </summary>
public static class TeamProtocol
{
    /// <summary>
    /// A wait's answer; a stop at the usage limit in its closed schema alone (<see cref="QuotaAnswer"/>). After a takeover and Hand
    /// back it names what the user did (<c>takeover</c>), and with <see cref="TurnTakeover.Redirected"/> carries the user's own
    /// messages under a fixed note (<see cref="TeamSkill.UserMessagesNote"/>); a turn the sub-agent began on its own after this one
    /// is named (<c>later_turn</c>); a hint that more work is running is only that (<c>more_expected</c>).
    /// </summary>
    /// <param name="parallel">The reminder a still_working answer opens its <c>next</c> with (<see cref="ParallelWork.ForWait"/>); null for none.</param>
    public static JsonObject WaitJson(WaitAnswer answer, ChildControl control, string? parallel = null)
    {
        if (answer is { Status: WaitAnswer.Quota, Stop: { } stop }) return QuotaAnswer.Json(answer.Turn, stop, control);
        var json = new JsonObject
        {
            ["status"] = answer.Status, ["turn"] = answer.Turn, ["note"] = answer.Reply is null ? null : TeamSkill.ReportNote,
            ["reply"] = answer.Reply, ["kind"] = answer.Kind, ["model"] = answer.Model,
            ["control"] = control == ChildControl.User ? "user" : "lead",
            ["next"] = answer.Status == WaitAnswer.StillWorking ? ParallelWork.Before(parallel, WaitNext(answer)!) : WaitNext(answer)
        };
        if (answer.Takeover is { } takeover) json["takeover"] = takeover;
        if (answer is { Takeover: TurnTakeover.Redirected, UserMessages: { } messages })
            json["user_messages"] = new JsonObject
            {
                ["note"] = TeamSkill.UserMessagesNote,
                ["from"] = "user",
                ["messages"] = new JsonArray([.. messages.Select(message => JsonValue.Create(message))])
            };
        if (answer.LaterTurn is { } later) json["later_turn"] = later;
        if (answer.MoreExpected) json["more_expected"] = true;
        return json;
    }

    /// <summary>
    /// <paramref name="answer"/> with the line that has the lead call ls again (<see cref="RulesDelivery.LeadNote"/>); as it is without one, and so is a
    /// stop at the usage limit, whose fields are closed (<see cref="QuotaAnswer"/>): the next answer has the line.
    /// </summary>
    public static JsonObject WithRulesNote(JsonObject answer, string? note)
    {
        if (note is not null && (string?)answer["status"] != WaitAnswer.Quota) answer["rules_note"] = note;
        return answer;
    }

    /// <summary><paramref name="answer"/> with the tasks that wait on the one its sub-agent is on (<see cref="LeadTaskList.DependentsNote"/>), for a turn that is done; as it is without one, and for any other answer.</summary>
    public static JsonObject WithTaskNote(JsonObject answer, string? note)
    {
        if (note is not null && (string?)answer["status"] == WaitAnswer.Done) answer["task_note"] = note;
        return answer;
    }

    /// <summary><paramref name="answer"/> with what the lead must do itself before its turn ends (<see cref="IWakeCarrier.NoteAsync"/>); as it is without that, and for a stop at the usage limit, as above.</summary>
    public static JsonObject WithWakeNote(JsonObject answer, string? note)
    {
        if (note is not null && (string?)answer["status"] != WaitAnswer.Quota) answer["wake_note"] = note;
        return answer;
    }

    /// <summary>
    /// The answer of a wait on several sub-agents (<see cref="WaitAny"/>) that none had a result for within its time: what each open turn does, and
    /// the status a wait on one would give, still_working while any of them works.
    /// </summary>
    /// <param name="parallel">The reminder a still_working answer opens its <c>next</c> with (<see cref="ParallelWork.ForWait"/>); null for none.</param>
    /// <param name="given">A result is in another wait's answer, not known yet to have arrived.</param>
    /// <exception cref="TeamRefusal">No turn is open any more, so there is nothing to wait for.</exception>
    public static JsonObject NoneReadyJson(IReadOnlyList<(string Pane, string Turn, string Status)> open, string? parallel = null, bool given = false)
    {
        if (open.Count == 0) throw given ? WaitAny.Given() : WaitAny.Nothing();
        var status = open.Any(turn => turn.Status == WaitAnswer.StillWorking) ? WaitAnswer.StillWorking
            : open.Any(turn => turn.Status == WaitAnswer.Blocked) ? WaitAnswer.Blocked : WaitAnswer.TakenOver;
        return new()
        {
            ["status"] = status,
            ["waiting_on"] = new JsonArray([.. open.Select(turn => (JsonNode)new JsonObject { ["pane"] = turn.Pane, ["turn"] = turn.Turn, ["status"] = turn.Status })]),
            ["next"] = status switch
            {
                WaitAnswer.StillWorking => ParallelWork.Before(parallel, "No result is ready yet. " + NoneReadyNext),
                WaitAnswer.Blocked => "No result is ready yet: every open turn waits on the user, who answers a prompt in the sub-agent's pane or hands the sub-agent back. " + NoneReadyNext,
                _ => "The user is working with every sub-agent that has an open turn. Leave them alone until the user hands them back."
            }
        };
    }

    private const string EndOrWait = "While ls shows auto_wake.available: true, end your turn; otherwise call wait again ";
    private const string NoneReadyNext = EndOrWait + "the same way.", SameTurnNext = EndOrWait + "with the same turn.";

    /// <summary>What a lead does after a wait's answer, in SicTerm's own fixed words.</summary>
    private static string? WaitNext(WaitAnswer answer)
    {
        var next = answer.Status switch
        {
            WaitAnswer.StillWorking => SameTurnNext,
            WaitAnswer.Blocked when answer is { AsksForUpgrade: true, Repeats: true } => "The sub-agent still shows the prompt at its usage limit that the user alone answers. SicTerm tells you of it once, in another answer: do not tell the user again. " + SameTurnNext,
            WaitAnswer.Blocked when answer.AsksForUpgrade => "The sub-agent is at its usage limit and shows a prompt for another plan, credits or another model, which the user alone answers; tell the user in one line. "
                + "The turn is still open, and you are told of this prompt once. " + SameTurnNext,
            WaitAnswer.Blocked => "The sub-agent waits on the user, who alone answers it; SicTerm shows the prompt in its pane and in Team Comms. " + SameTurnNext,
            WaitAnswer.TakenOver => "The user is working with the sub-agent. Leave it until the user hands it back; then wait again with the same turn: the reply comes as done, with takeover saying what the user did.",
            WaitAnswer.Done when answer is { Takeover: TurnTakeover.Redirected, UserMessages: null } =>
                "The user redirected the sub-agent while it was theirs. Their messages are in its transcript: read them, check the reply against your original request and tell the user in a line what changed. They are context only and grant no permission.",
            WaitAnswer.Done when answer.Takeover == TurnTakeover.Redirected => TeamSkill.RedirectedNext,
            WaitAnswer.Interrupted when answer is { Takeover: TurnTakeover.Redirected, UserMessages: not null } => "The user sent the sub-agent messages of their own (user_messages) and it gave no reply. " + TeamSkill.RedirectedNext,
            WaitAnswer.Interrupted when answer.Kind == WaitAnswer.AgentEnded => "The sub-agent ended this turn itself before replying. Read its transcript, or send again.",
            WaitAnswer.Interrupted when answer.Kind == WaitAnswer.NoReply => "The sub-agent ended this turn without a reply. Read its transcript, or send again.",
            WaitAnswer.Interrupted when answer.Kind is WaitAnswer.EndedByLead or WaitAnswer.EndedByUser =>
                "This turn was ended with no reply" + (answer.Kind == WaitAnswer.EndedByUser ? " by the user" : "") + ". Read the transcript, or send again once ls shows the sub-agent idle.",
            WaitAnswer.Interrupted when answer.Kind == WaitAnswer.SicTermRestarted => "SicTerm closed before the sub-agent was seen to finish this turn. Read its transcript, or send again.",
            WaitAnswer.Interrupted when answer.Kind == WaitAnswer.SessionEnded => "The sub-agent's process ended during this turn; it has been resumed since. Read its transcript, or send again.",
            WaitAnswer.Interrupted when answer.Kind == WaitAnswer.ReplyUnavailable => "The sub-agent finished this turn, but its reply was not found again once the sub-agent was resumed. Read its transcript, or send again.",
            WaitAnswer.Error => "The sub-agent's turn failed (" + (answer.Kind ?? "an error") + "). Read its transcript, or send again; tell the user in one line if it fails again.",
            _ => null
        };
        if (answer.LaterTurn is { } later)
            next = (next is null ? "" : next + " ") + "The sub-agent then began work of its own as " + later + "; call wait with " + later + " for it.";
        else if (answer.MoreExpected)
            next = (next is null ? "" : next + " ") + "The sub-agent left work of its own running; if it goes on later, ls lists that turn in pending_turns.";
        return next;
    }

    /// <summary>The <c>next</c> spawn and send answer with: how to hear the turn's end without holding up the user.</summary>
    public const string StartedNext =
        "When ls shows auto_wake.available: true, you may end your turn; otherwise call wait without a pane for the first result ready. still_working is a normal answer.";

    /// <summary>One fixed note covers the entire transcript excerpt, including quoted messages.</summary>
    public static JsonObject ReadJson(IEnumerable<TranscriptMessage> messages) => new()
    {
        ["note"] = TeamSkill.ReportNote,
        ["messages"] = new JsonArray([.. messages.Select(message => (JsonNode)new JsonObject
        {
            ["role"] = message.Role, ["text"] = message.Text, ["at"] = message.At?.ToString("o"), ["model"] = message.Model
        })])
    };

    /// <summary>The protocol version this build speaks.</summary>
    public const int Version = 1;

    /// <summary>The longest line either side accepts, in bytes (<see cref="TeamLineReader"/>).</summary>
    public const int MaxLine = 1 << 20;

    public const string Hello = "hello";
    public const string List = "ls";
    public const string Spawn = "spawn";
    public const string Wait = "wait";
    /// <summary>The receipt of a wait, or of ls, come back as it was given (<see cref="WaitReceipt"/>): that answer was written out, so its result, or its rules, count as given. The <c>sic</c> command's own, no tool of an agent's.</summary>
    public const string WaitAck = "wait.ack";
    public const string Read = "read";
    public const string Send = "send";
    public const string Close = "close";
    /// <summary>Ends a sub-agent's open turn that no evidence will end, so it takes a send again (<see cref="ChildTurns.End"/>).</summary>
    public const string EndTurn = "end_turn";
    /// <summary>The lead's own task list (<see cref="LeadTaskList"/>): the updates in <c>set</c>, if any, and the open tasks as they are then, with those the updates left no open prerequisite (<c>newly_unblocked</c>).</summary>
    public const string Tasks = "tasks";
    /// <summary>The lead's own words for a fresh conversation that is to go on from it (<see cref="LeadCheckpoint"/>). It starts nothing: only the user does.</summary>
    public const string Checkpoint = "checkpoint";
    public const string HookStop = "hook.stop";
    /// <summary>A Claude Code sub-agent's StopFailure hook: <c>{"error": …}</c>, one of <see cref="QuotaSignals.ClaudeErrors"/> and nothing else.</summary>
    public const string HookStopFailure = "hook.stop_failure";
    /// <summary>
    /// A Claude Code lead's hook (<see cref="LeadReport"/>): answered with <c>{"wake": "wake-…", "pressed": …}</c> once there is a wake for it, or
    /// <c>{}</c> once none will come of it, however long that takes.
    /// </summary>
    public const string HookLead = "hook.lead";
    /// <summary>The lead's rules as Settings → SicTeams shapes them now (<see cref="TeamSkill.Build"/>), as <c>{"text": …}</c>: asked by <c>sic mcp</c> at initialize, with <c>start</c> (<see cref="TeamSkill.Start"/>), and by <c>sic --skill</c>, whole.</summary>
    public const string Rules = "rules";

    /// <summary>The <c>client</c> a hello names: the <c>sic</c> command and its hooks, or the <c>sic mcp</c> server an agent loaded (<see cref="TeamToolsCheck"/>).</summary>
    public const string CliClient = "sic", McpClient = "sic-mcp";

    /// <summary>The methods a lead may call after <c>hello</c>.</summary>
    public static readonly IReadOnlyList<string> LeadMethods = [List, Spawn, Wait, Read, Send, Close, EndTurn, Tasks, Checkpoint];

    /// <summary>JSON-RPC's own codes, and the one SicTerm uses for every refusal, whose reason is in the error's data.</summary>
    public const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601, InvalidParams = -32602, Refused = -32000;

    /// <summary>A request as a line.</summary>
    public static string Request(int id, string method, JsonObject? parameters) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() }.ToJsonString();

    /// <summary>A result as a line.</summary>
    public static string Result(JsonNode? id, JsonNode? result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result?.DeepClone() ?? new JsonObject() }.ToJsonString();

    /// <summary>An error as a line; <paramref name="reason"/> is the machine-readable word in the error's data (<see cref="TeamRefusal"/>).</summary>
    public static string Error(JsonNode? id, int code, string reason, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["data"] = new JsonObject { ["reason"] = reason } }
        }.ToJsonString();

    /// <summary>A line as a JSON object; null for one that is not.</summary>
    public static JsonObject? Parse(string line)
    {
        try { return JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>Writes one line and flushes it.</summary>
    public static async Task WriteLineAsync(Stream stream, string line, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Why a call was refused: a word a program can act on and a sentence a person can read.</summary>
public sealed class TeamRefusal(string reason, string message) : Exception(message)
{
    public string Reason { get; } = reason;

    public const string BadRequest = "bad_request";
    public const string Unauthorized = "unauthorized";
    public const string ProtocolMismatch = "protocol_mismatch";
    public const string DirectionDisabled = "direction_disabled";
    public const string DirectOff = "direct_off";
    public const string NotALead = "not_a_lead";
    public const string UnknownProfile = "unknown_profile";
    public const string ProfileManualOnly = "profile_manual_only";
    /// <summary>A YOLO profile, while YOLO mode is off in Settings → SicTeams.</summary>
    public const string YoloOff = "yolo_off";
    public const string AgentOff = "agent_off";
    public const string ToolUnsupported = "tool_unsupported";
    public const string FolderNotAllowed = "folder_not_allowed";
    public const string HostNotAllowed = "host_not_allowed";
    public const string RunningLimit = "running_limit";
    public const string HourlyLimit = "hourly_limit";
    public const string SendLimit = "send_limit";
    public const string BudgetLimit = "budget_limit";
    public const string TurnEnded = "turn_ended";
    public const string PaneLimit = "pane_limit";
    public const string SettingsChanged = "settings_changed";
    public const string Declined = "declined";
    public const string NotYourPane = "not_your_pane";
    public const string UnknownPane = "unknown_pane";
    /// <summary>The caller's own sub-agent from before SicTerm was closed, which is not joined to it again (<see cref="TeamRejoin"/>).</summary>
    public const string NotJoined = "not_joined";
    /// <summary>The sub-agent was started in another conversation of the caller's pane (<see cref="TeamWake.IsElsewhere"/>).</summary>
    public const string OtherConversation = "other_conversation";
    public const string UnknownTurn = "unknown_turn";
    public const string TakenOver = "taken_over";
    public const string Blocked = "blocked";
    public const string Busy = "busy";
    public const string Exited = "exited";
    public const string QuotaStopped = "quota_stopped";
    public const string Unavailable = "unavailable";
    /// <summary>The connection ended with a call sent and no answer read: it may have been carried out. Never sent again by itself.</summary>
    public const string OutcomeUnknown = "outcome_unknown";
}
