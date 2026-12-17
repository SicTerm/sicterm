using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>
/// <c>sic mcp</c>: SicTerm's tools as an MCP server on standard input and output, for agents that take a server at launch
/// (Claude Code's <c>--mcp-config</c>, Codex's <c>-c mcp_servers…</c>). The server runs as the user, outside an agent's
/// sandbox, so it reaches the control pipe where a sandboxed shell cannot (probed December 15, 2026). Each tool call is passed
/// to <paramref name="call"/>; refusals come back as tool errors with their reason, so the agent reads why. Not <paramref name="offered"/>
/// (<c>sic mcp --plugin</c>, Antigravity's plugin, which every agy session loads, in a pane SicTerm gave no tools to), it lists no
/// tools and gives no rules, so a session outside SicTerm carries nothing of it. The rules it gives at initialize come from
/// <paramref name="rules"/> (SicTerm's, as Settings → SicTeams shapes them), or are <see cref="TeamSkill.Text"/> without it.
/// Requests are answered side by side, each with its own cancellation, so a client that gives up on a long <c>wait</c>
/// (<c>notifications/cancelled</c>) frees it at once and hears no answer to it, as MCP asks.
/// </summary>
public sealed class TeamMcpServer(Func<string, JsonObject, CancellationToken, Task<JsonNode?>> call, string version, bool offered = true,
    Func<CancellationToken, Task<string>>? rules = null)
{
    private readonly SemaphoreSlim _write = new(1, 1);
    /// <summary>The requests being answered, by their id as JSON text, each with the source that cancels it.</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);

    /// <summary>The requests being answered now.</summary>
    public int InFlight => _inFlight.Count;

    /// <summary>The tools, with the JSON schemas of their arguments.</summary>
    public static JsonArray Tools() =>
    [
        Tool(TeamProtocol.List, "List the sub-agents this pane started, with their state, role and model, and the profiles it may start.", new JsonObject()),
        Tool(TeamProtocol.Spawn, "Start a sub-agent in a pane beside this one. Returns its pane and its first turn id; call wait with them.",
            Properties(("profile", "string", "A profile id from ls."), ("role", "string", "A short role, such as Reviewer."), ("task", "string", "The task, as you would write it to a teammate."),
                ("folder", "string", "Optional: a full path inside this pane's folder or its workspace's folders; this pane's folder when left out.")),
            "profile", "role", "task"),
        Tool(TeamProtocol.Wait, "Wait for a sub-agent's turn to end; returns its reply. It holds while the sub-agent waits on the user. still_working, or blocked at the limit, is a normal answer: call wait again with the same turn.",
            Properties(("pane", "string", "The sub-agent's pane, from spawn or ls."), ("turn", "string", "The turn id from spawn or send."),
                ("timeout_sec", "integer", $"Optional: how long to hold before answering still_working or blocked, 1 to {TeamLaunch.MaxWaitSeconds}; {TeamLaunch.DefaultWaitSeconds} when left out.")),
            "pane", "turn"),
        Tool(TeamProtocol.Send, "Send a follow-up to an idle sub-agent you started. Returns the new turn id.",
            Properties(("pane", "string", "The sub-agent's pane."), ("message", "string", "The message."), ("wait", "boolean", "Optional: also wait for the reply.")), "pane", "message"),
        Tool(TeamProtocol.Read, "Read a sub-agent's recent messages from its own transcript.",
            Properties(("pane", "string", "The sub-agent's pane."), ("turns", "integer", "Optional: how many recent messages, 1 to 20; 4 when left out.")), "pane"),
        Tool(TeamProtocol.Close, "Close a sub-agent you started. Its conversation stays in Sessions.", Properties(("pane", "string", "The sub-agent's pane.")), "pane"),
        Tool(SicCommands.Search, "Search the saved conversations of every agent in SicTerm.",
            Properties(("query", "string", "Words to find."), ("limit", "integer", "Optional: at most this many, 1 to 50; 10 when left out.")), "query"),
        Tool(SicCommands.Show, "Show a saved conversation's details and its last messages.",
            Properties(("key", "string", "The conversation's key from search (agent:session)."), ("tail", "integer", "Optional: how many characters of its end, 200 to 20000.")), "key"),
        Tool(SicCommands.Limits, "Show the plans' usage limits SicTerm has read: how much is used and when each resets.", new JsonObject())
    ];

    /// <summary>Serves until standard input ends.</summary>
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken)
    {
        var running = new List<Task>();
        while (await input.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0) continue;
            JsonObject? message;
            try { message = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException) { await WriteAsync(output, TeamProtocol.Error(null, TeamProtocol.ParseError, TeamRefusal.BadRequest, "Not JSON."), cancellationToken).ConfigureAwait(false); continue; }
            if (message is null) continue;
            running.RemoveAll(task => task.IsCompleted);
            // Every request runs side by side (a wait must not hold up anything else); a notification is acted on in order.
            if (message["id"] is { } id) running.Add(AnswerAsync(message, id, output, cancellationToken));
            else await HandleAsync(message, cancellationToken).ConfigureAwait(false);
        }
        await Task.WhenAll(running).ConfigureAwait(false);
    }

    /// <summary>
    /// The answer line to one message; null for a notification, which has none. <c>notifications/cancelled</c> cancels the request
    /// it names, if it is still being answered.
    /// </summary>
    public async Task<string?> HandleAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var id = message["id"];
        var method = message["method"]?.GetValueKind() == JsonValueKind.String ? message["method"]!.GetValue<string>() : null;
        if (id is null)
        {
            if (method == "notifications/cancelled" && message["params"]?["requestId"] is { } requested && _inFlight.TryGetValue(requested.ToJsonString(), out var cancel))
            {
                try { cancel.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            return null;
        }
        switch (method)
        {
            case "initialize":
                var asked = message["params"]?["protocolVersion"]?.GetValueKind() == JsonValueKind.String ? message["params"]!["protocolVersion"]!.GetValue<string>() : "2025-06-18";
                return TeamProtocol.Result(id, new JsonObject
                {
                    ["protocolVersion"] = asked,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = TeamLaunch.ServerName, ["version"] = version },
                    ["instructions"] = offered ? (rules is null ? TeamSkill.Text : await rules(cancellationToken).ConfigureAwait(false)) : null
                });
            case "ping": return TeamProtocol.Result(id, new JsonObject());
            case "tools/list": return TeamProtocol.Result(id, new JsonObject { ["tools"] = offered ? Tools() : new JsonArray() });
            case "tools/call":
                var parameters = message["params"] as JsonObject;
                var name = parameters?["name"]?.GetValueKind() == JsonValueKind.String ? parameters["name"]!.GetValue<string>() : "";
                var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
                if (!offered) return TeamProtocol.Result(id, Content(new JsonObject { ["refused"] = TeamRefusal.Unavailable, ["message"] = "SicTerm gave this session no tools." }, error: true));
                try
                {
                    var result = await call(name, (JsonObject)arguments.DeepClone(), cancellationToken).ConfigureAwait(false);
                    return TeamProtocol.Result(id, Content(result, error: false));
                }
                catch (TeamCallException refused) { return TeamProtocol.Result(id, Content(new JsonObject { ["refused"] = refused.Reason, ["message"] = refused.Message }, error: true)); }
                catch (TeamRefusal refused) { return TeamProtocol.Result(id, Content(new JsonObject { ["refused"] = refused.Reason, ["message"] = refused.Message }, error: true)); }
                // A failure of its own (the pipe broke, a timeout inside the call) is the call's answer too, so the agent is never left waiting.
                catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    return TeamProtocol.Result(id, Content(new JsonObject { ["refused"] = TeamRefusal.Unavailable, ["message"] = failure.Message }, error: true));
                }
            default:
                return TeamProtocol.Error(id, TeamProtocol.MethodNotFound, TeamRefusal.BadRequest, "No method " + method + ".");
        }
    }

    /// <summary>
    /// Answers one request under a cancellation of its own, tracked by its id until it is answered. A cancelled request gets no
    /// answer; a request whose id is already being answered keeps the first one's cancellation for that one.
    /// </summary>
    private async Task AnswerAsync(JsonObject message, JsonNode id, TextWriter output, CancellationToken stop)
    {
        var key = id.ToJsonString();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var tracked = _inFlight.TryAdd(key, cancel);
        try
        {
            var answer = await HandleAsync(message, cancel.Token).ConfigureAwait(false);
            if (answer is not null && !cancel.IsCancellationRequested) await WriteAsync(output, answer, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        finally { if (tracked) _inFlight.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cancel)); }
    }

    private async Task WriteAsync(TextWriter output, string line, CancellationToken cancellationToken)
    {
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await output.WriteLineAsync(line).ConfigureAwait(false); await output.FlushAsync(cancellationToken).ConfigureAwait(false); }
        finally { _write.Release(); }
    }

    private static JsonObject Content(JsonNode? result, bool error) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}" }),
        ["isError"] = error
    };

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["name"] = name, ["description"] = description,
        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray([.. required.Select(item => (JsonNode)item!)]) }
    };

    private static JsonObject Properties(params (string Name, string Type, string Description)[] properties)
    {
        var result = new JsonObject();
        foreach (var (name, type, description) in properties) result[name] = new JsonObject { ["type"] = type, ["description"] = description };
        return result;
    }
}
