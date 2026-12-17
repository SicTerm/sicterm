using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>
/// The environment SicTerm gives a pane that may use its tools: the pane's id (the variable the status line already reads),
/// the control pipe's name, the pane's token, and the data folder, so a review copy started with -DataDir is the one answered.
/// </summary>
public static class TeamVariables
{
    public const string Pane = Limits.PaneOrigin.PaneVariable;
    public const string Pipe = "SICTERM_PIPE";
    public const string Token = "SICTERM_TOKEN";
    public const string Data = "SICTERM_DATA";

    /// <summary>The variables a launch-time MCP server needs passed through (Codex passes only the ones named).</summary>
    public static readonly IReadOnlyList<string> ForMcp = [Pane, Pipe, Token, Data, "LOCALAPPDATA", "USERPROFILE", "TEMP", "TMP"];
}

/// <summary>
/// The control pipe: one per data folder and user, so a review or smoke copy of SicTerm with its own data folder never answers
/// for the real one. The server allows only the user's own account (<see cref="PipeOptions.CurrentUserOnly"/>), and the client
/// connects only to a pipe that account created.
/// </summary>
public static class TeamPipe
{
    /// <summary>The pipe's name for <paramref name="dataDirectory"/> and the user whose SID is <paramref name="userSid"/>.</summary>
    public static string Name(string dataDirectory, string userSid)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory)).ToLowerInvariant() + "|" + userSid;
        return "sicterm-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20].ToLowerInvariant();
    }
}

/// <summary>A call the server refused, or answered with an error.</summary>
public sealed class TeamCallException(string reason, string message) : Exception(message)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The client end of the control pipe: connects, says hello as its pane, then makes calls one at a time. The <c>sic</c>
/// command and the <c>sic mcp</c> server use it; each connection is one pane's.
/// </summary>
public sealed class TeamClient : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _id;

    private TeamClient(Stream stream, JsonObject hello) { _stream = stream; Hello = hello; }

    /// <summary>The server's answer to hello: its host, its protocol version and what it can do.</summary>
    public JsonObject Hello { get; }

    /// <summary>
    /// A call ended without its answer read (cancelled, or the connection failed): an answer may still be on its way, so the
    /// connection is out of step and is not used again.
    /// </summary>
    public bool Broken { get; private set; }

    /// <summary>Connects to <paramref name="pipeName"/> and says hello as <paramref name="pane"/> with <paramref name="token"/>.</summary>
    public static async Task<TeamClient> ConnectAsync(string pipeName, string pane, string token, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(timeout);
                try { await pipe.ConnectAsync(limit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TeamCallException(TeamRefusal.Unavailable, "SicTerm is not running, or this copy of SicTerm has not opened its control pipe.");
                }
            }
            return await StartAsync(pipe, pane, token, cancellationToken).ConfigureAwait(false);
        }
        catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>Says hello on an open stream (a test's, or a pipe already connected).</summary>
    public static async Task<TeamClient> StartAsync(Stream stream, string pane, string token, CancellationToken cancellationToken = default)
    {
        var parameters = new JsonObject { ["protocol"] = TeamProtocol.Version, ["client"] = "sic", ["pane"] = pane, ["token"] = token };
        await TeamProtocol.WriteLineAsync(stream, TeamProtocol.Request(0, TeamProtocol.Hello, parameters), cancellationToken).ConfigureAwait(false);
        var answer = Unwrap(await ReadMessageAsync(stream, cancellationToken).ConfigureAwait(false));
        return new TeamClient(stream, answer as JsonObject ?? new JsonObject());
    }

    /// <summary>Calls <paramref name="method"/>; its result, or a <see cref="TeamCallException"/> with the server's reason.</summary>
    public async Task<JsonNode?> CallAsync(string method, JsonObject? parameters, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        JsonObject message;
        try
        {
            if (Broken) throw new TeamCallException(TeamRefusal.Unavailable, "The connection to SicTerm is out of step after a call that did not finish.");
            try
            {
                await TeamProtocol.WriteLineAsync(_stream, TeamProtocol.Request(++_id, method, parameters), cancellationToken).ConfigureAwait(false);
                message = await ReadMessageAsync(_stream, cancellationToken).ConfigureAwait(false);
            }
            catch { Broken = true; throw; }
        }
        finally { _gate.Release(); }
        return Unwrap(message);
    }

    private static async Task<JsonObject> ReadMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var line = await TeamProtocol.ReadLineAsync(stream, cancellationToken).ConfigureAwait(false)
            ?? throw new TeamCallException(TeamRefusal.Unavailable, "SicTerm closed the connection.");
        return TeamProtocol.Parse(line) ?? throw new TeamCallException(TeamRefusal.BadRequest, "SicTerm's answer was not JSON.");
    }

    private static JsonNode? Unwrap(JsonObject message)
    {
        if (message["error"] is JsonObject error)
            throw new TeamCallException(error["data"]?["reason"]?.GetValue<string>() ?? TeamRefusal.BadRequest, error["message"]?.GetValue<string>() ?? "Refused.");
        return message["result"];
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}

/// <summary>What the server end needs from SicTerm: who a pane and token are, and the calls themselves.</summary>
public interface ITeamHost
{
    /// <summary>The name and version the server gives in its hello.</summary>
    string ServerName { get; }

    /// <summary>The caller the pane and token stand for; null when they do not match a running pane.</summary>
    Task<TeamCaller?> AuthenticateAsync(string pane, string token);

    /// <summary>Carries out <paramref name="method"/> for <paramref name="caller"/>; a refusal is thrown as <see cref="TeamRefusal"/>.</summary>
    Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken);
}

/// <summary>The server end of one connection: hello first, then calls answered in order, until the client goes.</summary>
public static class TeamServer
{
    public static async Task ServeAsync(Stream stream, ITeamHost host, CancellationToken cancellationToken)
    {
        TeamCaller? caller = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try { line = await TeamProtocol.ReadLineAsync(stream, cancellationToken).ConfigureAwait(false); }
            catch (InvalidDataException) { await TrySendAsync(stream, TeamProtocol.Error(null, TeamProtocol.InvalidRequest, TeamRefusal.BadRequest, "The line is too long."), cancellationToken).ConfigureAwait(false); return; }
            if (line is null) return;
            var message = TeamProtocol.Parse(line);
            if (message is null || message["method"]?.GetValueKind() != System.Text.Json.JsonValueKind.String)
            {
                await TrySendAsync(stream, TeamProtocol.Error(message?["id"], TeamProtocol.ParseError, TeamRefusal.BadRequest, "Not a JSON-RPC request."), cancellationToken).ConfigureAwait(false);
                continue;
            }
            var id = message["id"];
            var method = message["method"]!.GetValue<string>();
            var parameters = message["params"] as JsonObject ?? new JsonObject();
            string answer;
            if (caller is null)
            {
                if (method != TeamProtocol.Hello) { await TrySendAsync(stream, TeamProtocol.Error(id, TeamProtocol.InvalidRequest, TeamRefusal.Unauthorized, "Say hello first."), cancellationToken).ConfigureAwait(false); return; }
                var version = parameters["protocol"] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;
                if (version != TeamProtocol.Version)
                {
                    await TrySendAsync(stream, TeamProtocol.Error(id, TeamProtocol.Refused, TeamRefusal.ProtocolMismatch, $"SicTerm speaks protocol {TeamProtocol.Version}; the client asked for {version}."), cancellationToken).ConfigureAwait(false);
                    return;
                }
                var pane = parameters["pane"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? parameters["pane"]!.GetValue<string>() : "";
                var token = parameters["token"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? parameters["token"]!.GetValue<string>() : "";
                caller = TeamIds.TryParsePane(pane, out _, out var paneId) && token.Length > 0 ? await host.AuthenticateAsync(paneId, token).ConfigureAwait(false) : null;
                if (caller is null) { await TrySendAsync(stream, TeamProtocol.Error(id, TeamProtocol.Refused, TeamRefusal.Unauthorized, "This pane and token are not SicTerm's."), cancellationToken).ConfigureAwait(false); return; }
                answer = TeamProtocol.Result(id, new JsonObject
                {
                    ["protocol"] = TeamProtocol.Version, ["host"] = TeamIds.LocalHost, ["server"] = host.ServerName,
                    ["pane"] = TeamIds.Pane(caller.PaneId), ["capabilities"] = new JsonArray([.. TeamProtocol.LeadMethods.Append(TeamProtocol.HookStop).Append(TeamProtocol.Rules).Select(item => (JsonNode)item!)])
                });
            }
            else
            {
                try { answer = TeamProtocol.Result(id, await host.CallAsync(caller, method, parameters, cancellationToken).ConfigureAwait(false)); }
                catch (TeamRefusal refusal) { answer = TeamProtocol.Error(id, TeamProtocol.Refused, refusal.Reason, refusal.Message); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            }
            if (!await TrySendAsync(stream, answer, cancellationToken).ConfigureAwait(false)) return;
        }
    }

    private static async Task<bool> TrySendAsync(Stream stream, string line, CancellationToken cancellationToken)
    {
        try { await TeamProtocol.WriteLineAsync(stream, line, cancellationToken).ConfigureAwait(false); return true; }
        catch (IOException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }
}
