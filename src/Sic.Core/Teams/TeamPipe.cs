using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Sic.Core.Bridges;
using Sic.Core.Hosts;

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

    /// <summary>
    /// The same for an MCP server on a Linux host: what a pane there is given (<see cref="UnixEnvironment.ForPane"/>), the bridge's socket
    /// among it. It has no data folder of SicTerm's, which is on Windows.
    /// </summary>
    public static readonly IReadOnlyList<string> ForLinuxMcp = [Pane, Pipe, Token, LaunchVariables.Bridge];

    /// <summary>
    /// The variables a SicTerm started from a pane would otherwise hand down to every pane of its own: another SicTerm's pane id,
    /// pipe, token and data folder, and Claude Code's mark of a session it started, which turns transcript saving off in the
    /// Claude Code sessions under it. Each pane is given its own where it needs them.
    /// </summary>
    public static readonly IReadOnlyList<string> Inherited = [Pane, Pipe, Token, Data, "CLAUDE_CODE_CHILD_SESSION"];

    /// <summary>Clears every <see cref="Inherited"/> variable <paramref name="read"/> finds set, with <paramref name="write"/>; the names cleared.</summary>
    public static IReadOnlyList<string> ClearInherited(Func<string, string?> read, Action<string, string?> write)
    {
        var cleared = new List<string>();
        foreach (var name in Inherited)
        {
            if (string.IsNullOrEmpty(read(name))) continue;
            write(name, null);
            cleared.Add(name);
        }
        return cleared;
    }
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

    /// <summary>What may stand before a Unix socket's path where a pipe is named; the path by itself, which starts with a slash, says the same.</summary>
    public const string UnixPrefix = "unix:";

    /// <summary>The Unix socket <paramref name="pipe"/> names, on a Linux host; null for a Windows pipe's name.</summary>
    public static string? UnixSocket(string pipe) => pipe.StartsWith(UnixPrefix, StringComparison.Ordinal) ? pipe[UnixPrefix.Length..] : pipe.StartsWith('/') ? pipe : null;
}

/// <summary>A call the server refused, or answered with an error.</summary>
public sealed class TeamCallException(string reason, string message) : Exception(message)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The client end of the control pipe, or on Linux of the bridge's socket: connects, says hello as its pane, then makes calls one at a time. The <c>sic</c>
/// command and the <c>sic mcp</c> server use it; each connection is one pane's.
/// </summary>
public sealed class TeamClient : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly TeamLineReader _reader;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _id;

    private TeamClient(Stream stream, TeamLineReader reader, JsonObject hello) { _stream = stream; _reader = reader; Hello = hello; }

    /// <summary>The server's answer to hello: its host, its protocol version and what it can do.</summary>
    public JsonObject Hello { get; }

    /// <summary>
    /// A call ended without its answer read (cancelled, or the connection failed): an answer may still be on its way, so the
    /// connection is out of step and is not used again.
    /// </summary>
    public bool Broken { get; private set; }

    /// <summary>Connects to <paramref name="pipeName"/> and says hello as <paramref name="pane"/> with <paramref name="token"/>, naming itself <paramref name="client"/>.</summary>
    public static async Task<TeamClient> ConnectAsync(string pipeName, string pane, string token, TimeSpan timeout, CancellationToken cancellationToken = default,
        string client = TeamProtocol.CliClient)
    {
        if (TeamPipe.UnixSocket(pipeName) is { } socket)
        {
            if (OperatingSystem.IsLinux()) return await ConnectSocketAsync(socket, pane, token, timeout, cancellationToken, client).ConfigureAwait(false);
            throw new TeamCallException(TeamRefusal.Unavailable, "SICTERM_PIPE names a socket of another host.");
        }
        if (!OperatingSystem.IsWindows()) throw new TeamCallException(TeamRefusal.Unavailable, "SICTERM_PIPE names no socket on this host.");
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
            return await StartAsync(pipe, pane, token, cancellationToken, client).ConfigureAwait(false);
        }
        catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
    }

    [SupportedOSPlatform("linux")]
    private static Task<TeamClient> ConnectSocketAsync(string path, string pane, string token, TimeSpan timeout, CancellationToken cancellationToken, string client) =>
        ConnectUnixAsync(async stop => await LinuxNative.ConnectAsync(path, stop).ConfigureAwait(false), pane, token, timeout, cancellationToken, client);

    /// <summary>
    /// Connects to a bridge's socket. The socket, its folder and whoever listens there must be this user's before the pane's token is sent
    /// (<see cref="LinuxNative.ConnectAsync(string, CancellationToken)"/>). Unlike a pipe's other end, a bridge can be there
    /// with SicTerm out of reach behind it, so <paramref name="timeout"/> is for its answer to hello too.
    /// </summary>
    internal static async Task<TeamClient> ConnectUnixAsync(Func<CancellationToken, Task<Stream>> connect, string pane, string token, TimeSpan timeout, CancellationToken cancellationToken, string client)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        Stream? stream = null;
        try
        {
            stream = await connect(limit.Token).ConfigureAwait(false);
            await BridgeRelay.WriteKindAsync(stream, BridgeKind.Team, limit.Token).ConfigureAwait(false);
            return await StartAsync(stream, pane, token, limit.Token, client).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            if (exception is BridgeRefusedException refused) throw new TeamCallException(TeamRefusal.Unavailable, "SicTerm's socket is not used: " + refused.Message);
            if (exception is IOException or SocketException || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new TeamCallException(TeamRefusal.Unavailable, exception is OperationCanceledException ? "SicTerm did not answer in time." : "SicTerm is not connected to this host.");
            throw;
        }
    }

    /// <summary>Says hello on an open stream (a test's, or a pipe already connected).</summary>
    public static async Task<TeamClient> StartAsync(Stream stream, string pane, string token, CancellationToken cancellationToken = default,
        string client = TeamProtocol.CliClient)
    {
        var parameters = new JsonObject { ["protocol"] = TeamProtocol.Version, ["client"] = client, ["pane"] = pane, ["token"] = token };
        // The connection's one reader from here on: what follows the answer may have come with it.
        var reader = new TeamLineReader(stream);
        try
        {
            await TeamProtocol.WriteLineAsync(stream, TeamProtocol.Request(0, TeamProtocol.Hello, parameters), cancellationToken).ConfigureAwait(false);
            var answer = Unwrap(await ReadMessageAsync(reader, cancellationToken).ConfigureAwait(false) ?? throw new TeamCallException(TeamRefusal.Unavailable, "SicTerm closed the connection."));
            return new TeamClient(stream, reader, answer as JsonObject ?? new JsonObject());
        }
        catch { reader.Dispose(); throw; }
    }

    /// <summary>
    /// Calls <paramref name="method"/>; its result, or a <see cref="TeamCallException"/> with the server's reason. When the connection ends
    /// once the call may have reached SicTerm, the reason is <see cref="TeamRefusal.OutcomeUnknown"/>: nothing here says whether it was
    /// carried out, so it is not sent again.
    /// </summary>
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
                message = await ReadMessageAsync(_reader, cancellationToken).ConfigureAwait(false) ?? throw new EndOfStreamException();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                Broken = true;
                throw new TeamCallException(TeamRefusal.OutcomeUnknown, "The connection ended before SicTerm confirmed the operation. Check sic ls before trying again.");
            }
            catch { Broken = true; throw; }
        }
        finally { _gate.Release(); }
        return Unwrap(message);
    }

    /// <summary>The next message; null when the connection has ended.</summary>
    private static async Task<JsonObject?> ReadMessageAsync(TeamLineReader reader, CancellationToken cancellationToken) =>
        await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is not { } line ? null
            : TeamProtocol.Parse(line) ?? throw new TeamCallException(TeamRefusal.BadRequest, "SicTerm's answer was not JSON.");

    private static JsonNode? Unwrap(JsonObject message)
    {
        if (message["error"] is JsonObject error)
            throw new TeamCallException(error["data"]?["reason"]?.GetValue<string>() ?? TeamRefusal.BadRequest, error["message"]?.GetValue<string>() ?? "Refused.");
        return message["result"];
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync().ConfigureAwait(false);
        _reader.Dispose();
        _gate.Dispose();
    }
}

/// <summary>What the server end needs from SicTerm: who a pane and token are, and the calls themselves.</summary>
public interface ITeamHost
{
    /// <summary>The name and version the server gives in its hello.</summary>
    string ServerName { get; }

    /// <summary>The caller the pane and token stand for, on the host the pane runs on (<see cref="TeamCaller.Host"/>); null when they do not match a running pane.</summary>
    Task<TeamCaller?> AuthenticateAsync(string pane, string token);

    /// <summary>Carries out <paramref name="method"/> for <paramref name="caller"/>; a refusal is thrown as <see cref="TeamRefusal"/>.</summary>
    Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken);

    /// <summary>
    /// A hello was accepted for <paramref name="caller"/>, from the client that named itself <paramref name="client"/>
    /// (<see cref="TeamProtocol.CliClient"/>, <see cref="TeamProtocol.McpClient"/>, or whatever another client sent). Must not block.
    /// </summary>
    void Greeted(TeamCaller caller, string client) { }
}

/// <summary>
/// The server end of one connection: hello first, then calls answered one at a time, until the client goes. While a call is
/// answered the connection is only watched: its end cancels the call at once (a queued question, an open dialog, a long wait),
/// and a second request is refused, since a client makes one call at a time on a connection.
/// The caller's host is the connection's, given by whoever accepted it (this PC's Windows for the named pipe, a bridge's own host for a
/// bridge), never what the caller says: a hello naming a pane of another host, or a pane SicTerm runs on another host, is refused.
/// </summary>
public static class TeamServer
{
    /// <summary>How long a connection over a bridge may go without a hello that is accepted. Each takes one of the bridge's streams, of which there are few.</summary>
    public static readonly TimeSpan HelloLimit = TimeSpan.FromSeconds(30);

    /// <param name="transport">The host the connection was authenticated as coming from; this PC's Windows when not given.</param>
    /// <param name="time">What <see cref="HelloLimit"/> is counted by.</param>
    public static async Task ServeAsync(Stream stream, ITeamHost host, CancellationToken cancellationToken, HostTarget? transport = null, TimeProvider? time = null)
    {
        var from = transport ?? HostTarget.Local;
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = connection.Token;
        // The watch's refusals and the call's answer never interleave on the stream.
        using var writing = new SemaphoreSlim(1, 1);
        // One reader for the whole connection, the loop's and the watch's in turn, never both at once: the watch is stopped and awaited
        // before the loop reads again, and what either has read ahead is there for the other.
        using var reader = new TeamLineReader(stream);
        using var late = from.IsLocal ? null : new CancellationTokenSource(HelloLimit, time ?? TimeProvider.System);
        var unmet = late?.Token.Register(() =>
        {
            // Its place on the bridge is given back at once: closed alone, the stream would keep it until the far end closed as well.
            (stream as BridgeStream)?.Abort(BridgeReason.Cancelled, "No hello came in time.");
            connection.Cancel();
        }) ?? default;
        CancellationTokenRegistration registration = default;
        try
        {
            await ServeConnectionAsync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            unmet.Dispose();
            registration.Dispose();
            connection.Cancel();
        }

        async Task<bool> SendAsync(string line)
        {
            await writing.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await TrySendAsync(stream, line, cancellationToken).ConfigureAwait(false); }
            finally { writing.Release(); }
        }

        // Runs for the length of one call. The end of the stream, a cut-off line or a broken pipe ends the connection, and with
        // it the call; a whole line is a second request, refused without being run. Stopped at the call's end partway through a
        // line, the watch has taken bytes the main loop would never see: the connection ends rather than hand it a fragment.
        async Task WatchAsync(CancellationToken callDone)
        {
            using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, callDone);
            try
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync(watch.Token).ConfigureAwait(false);
                    if (line is null) { connection.Cancel(); return; }
                    if (!await SendAsync(TeamProtocol.Error(TeamProtocol.Parse(line)?["id"], TeamProtocol.InvalidRequest, TeamRefusal.BadRequest,
                        "A call is already running on this connection. Calls go one at a time; this one was not run.")).ConfigureAwait(false))
                    {
                        connection.Cancel();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (watch.IsCancellationRequested)
            {
                if (reader.Broken) connection.Cancel();
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidDataException or OperationCanceledException)
            {
                // A read the call's end interrupted is not the client going, unless it stopped partway through a line.
                if (!callDone.IsCancellationRequested || reader.Broken) connection.Cancel();
            }
        }

        async Task ServeConnectionAsync()
        {
            TeamCaller? caller = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line;
                try { line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false); }
                catch (InvalidDataException) { await SendAsync(TeamProtocol.Error(null, TeamProtocol.InvalidRequest, TeamRefusal.BadRequest, "The line is too long.")).ConfigureAwait(false); return; }
                catch (Exception error) when (error is IOException or ObjectDisposedException) { return; }
                if (line is null) return;
                var message = TeamProtocol.Parse(line);
                if (message is null || message["method"]?.GetValueKind() != System.Text.Json.JsonValueKind.String)
                {
                    await SendAsync(TeamProtocol.Error(message?["id"], TeamProtocol.ParseError, TeamRefusal.BadRequest, "Not a JSON-RPC request.")).ConfigureAwait(false);
                    continue;
                }
                var id = message["id"];
                var method = message["method"]!.GetValue<string>();
                var parameters = message["params"] as JsonObject ?? new JsonObject();
                string answer;
                if (caller is null)
                {
                    if (method != TeamProtocol.Hello) { await SendAsync(TeamProtocol.Error(id, TeamProtocol.InvalidRequest, TeamRefusal.Unauthorized, "Say hello first.")).ConfigureAwait(false); return; }
                    var version = parameters["protocol"] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;
                    if (version != TeamProtocol.Version)
                    {
                        await SendAsync(TeamProtocol.Error(id, TeamProtocol.Refused, TeamRefusal.ProtocolMismatch, $"SicTerm speaks protocol {TeamProtocol.Version}; the client asked for {version}.")).ConfigureAwait(false);
                        return;
                    }
                    var pane = parameters["pane"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? parameters["pane"]!.GetValue<string>() : "";
                    var token = parameters["token"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? parameters["token"]!.GetValue<string>() : "";
                    caller = TeamIds.TryParsePane(pane, from, out var named, out var paneId) && named == from && token.Length > 0
                        ? await host.AuthenticateAsync(paneId, token).WaitAsync(cancellationToken).ConfigureAwait(false) : null;
                    // A token that got out to another host is no pane's there.
                    if (caller is not null && caller.Host != from) caller = null;
                    if (caller is null) { await SendAsync(TeamProtocol.Error(id, TeamProtocol.Refused, TeamRefusal.Unauthorized, "This pane and token are not SicTerm's.")).ConfigureAwait(false); return; }
                    caller = caller with { Process = PipeClient.ProcessOf(stream) };
                    unmet.Dispose();
                    registration = caller.TokenLifetime.Register(connection.Cancel);
                    cancellationToken.ThrowIfCancellationRequested();
                    host.Greeted(caller, parameters["client"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? parameters["client"]!.GetValue<string>() : "");
                    answer = TeamProtocol.Result(id, new JsonObject
                    {
                        ["protocol"] = TeamProtocol.Version, ["host"] = from.ToString(), ["server"] = host.ServerName,
                        ["pane"] = TeamIds.Pane(caller.PaneId, from), ["capabilities"] = new JsonArray([.. TeamProtocol.LeadMethods.Append(TeamProtocol.WaitAck).Append(TeamProtocol.HookStop).Append(TeamProtocol.HookStopFailure).Append(TeamProtocol.Rules).Select(item => (JsonNode)item!)])
                    });
                }
                else
                {
                    using var callDone = new CancellationTokenSource();
                    var watching = WatchAsync(callDone.Token);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        answer = TeamProtocol.Result(id, await host.CallAsync(caller, method, parameters, cancellationToken).ConfigureAwait(false));
                    }
                    catch (TeamRefusal refusal) { answer = TeamProtocol.Error(id, TeamProtocol.Refused, refusal.Reason, refusal.Message); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                    finally
                    {
                        // The watch stops before the answer goes, so the client's next request is read here, not refused.
                        callDone.Cancel();
                        await watching.ConfigureAwait(false);
                    }
                    if (cancellationToken.IsCancellationRequested) return;
                }
                if (!await SendAsync(answer).ConfigureAwait(false)) return;
            }
        }
    }

    private static async Task<bool> TrySendAsync(Stream stream, string line, CancellationToken cancellationToken)
    {
        try { await TeamProtocol.WriteLineAsync(stream, line, cancellationToken).ConfigureAwait(false); return true; }
        catch (IOException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }
}
