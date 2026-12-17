using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>
/// The names agent teams use, built to carry a host from the start: a pane is <c>local:&lt;pane id&gt;</c>, so a pane on another
/// host (a Linux connector, later) is told apart without changing the protocol. A turn is <c>turn_&lt;n&gt;</c> within its pane.
/// </summary>
public static class TeamIds
{
    /// <summary>The host of every pane SicTerm runs itself.</summary>
    public const string LocalHost = "local";

    /// <summary>A pane's name on the wire.</summary>
    public static string Pane(string paneId, string host = LocalHost) => host + ":" + paneId;

    /// <summary>A pane named on the wire, with or without its host; false for anything else. A bare id means the local host.</summary>
    public static bool TryParsePane(string? value, out string host, out string paneId)
    {
        host = LocalHost; paneId = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        var colon = text.IndexOf(':');
        if (colon >= 0) { host = text[..colon]; text = text[(colon + 1)..]; }
        if (!IsWord(host) || !IsWord(text) || text.Length > 64) return false;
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
    /// <summary>The protocol version this build speaks.</summary>
    public const int Version = 1;

    /// <summary>The longest line either side accepts, in bytes.</summary>
    public const int MaxLine = 1 << 20;

    public const string Hello = "hello";
    public const string List = "ls";
    public const string Spawn = "spawn";
    public const string Wait = "wait";
    public const string Read = "read";
    public const string Send = "send";
    public const string Close = "close";
    public const string HookStop = "hook.stop";
    /// <summary>The lead's rules as Settings → SicTeams shapes them now (<see cref="TeamSkill.Build"/>), as <c>{"text": …}</c>: asked by <c>sic mcp</c> at initialize and by <c>sic --skill</c>.</summary>
    public const string Rules = "rules";

    /// <summary>The methods a lead may call after <c>hello</c>.</summary>
    public static readonly IReadOnlyList<string> LeadMethods = [List, Spawn, Wait, Read, Send, Close];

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

    /// <summary>Reads one line of at most <see cref="MaxLine"/> bytes; null at the end of the stream. A longer line throws.</summary>
    public static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
            if (read == 0) return buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimEnd('\r');
            if (buffer.Length >= MaxLine) throw new InvalidDataException("A line longer than " + MaxLine + " bytes.");
            buffer.WriteByte(one[0]);
        }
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
    public const string AgentOff = "agent_off";
    public const string ToolUnsupported = "tool_unsupported";
    public const string FolderNotAllowed = "folder_not_allowed";
    public const string RunningLimit = "running_limit";
    public const string HourlyLimit = "hourly_limit";
    public const string PaneLimit = "pane_limit";
    public const string Declined = "declined";
    public const string NotYourPane = "not_your_pane";
    public const string UnknownPane = "unknown_pane";
    public const string UnknownTurn = "unknown_turn";
    public const string TakenOver = "taken_over";
    public const string Blocked = "blocked";
    public const string Busy = "busy";
    public const string Exited = "exited";
    public const string Unavailable = "unavailable";
}
