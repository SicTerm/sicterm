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
/// (<c>notifications/cancelled</c>) frees it at once and hears no answer to it, as MCP asks. Only calls of ls go one after another: each answer may leave out what
/// the one before it gave (<see cref="RulesDelivery"/>), so they arrive in the order SicTerm gave them. An answer that came with a receipt
/// (<see cref="WaitReceipt"/>) goes without it, and <paramref name="written"/> has the receipt once the answer was written to a client still there.
/// </summary>
public sealed class TeamMcpServer(Func<string, JsonObject, CancellationToken, Task<JsonNode?>> call, string version, bool offered = true,
    Func<CancellationToken, Task<string>>? rules = null, Func<JsonObject, CancellationToken, Task>? written = null)
{
    /// <summary>Standard input has ended: the client is going, and what is written after that may be read by nobody.</summary>
    private volatile bool _inputEnded;

    private readonly SemaphoreSlim _write = new(1, 1);
    /// <summary>Held by a call of ls from before SicTerm is asked until its answer was written and the receipt sent.</summary>
    private readonly SemaphoreSlim _listing = new(1, 1);
    /// <summary>The requests being answered, by their id as JSON text, each with the source that cancels it.</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);

    /// <summary>The requests being answered now.</summary>
    public int InFlight => _inFlight.Count;

    /// <summary>
    /// spawn's description. A tool list is sent with every request, while a resumed Claude Code conversation keeps the system
    /// prompt it recorded first (--system-prompt-snapshot, on by default in 2.1.351), which may predate SicTerm's instructions; so
    /// the description carries the rule that matters most: agents the user asks for go in panes, not in the harness's hidden
    /// subagents, and only while Direct is on.
    /// </summary>
    public const string SpawnDescription =
        "Start a sub-agent in a visible pane beside this one, where the user watches it work and reads it in Team Comms. " +
        "While Direct is on (ls), use this, never a built-in hidden subagent tool (Agent, Task, invoke_subagent), whenever the user asks to run, launch or delegate work to agents; while it is off, do not call it. " +
        "Reports effort, any model asked for (model_request) and any ignored agent option names (ignored_options). Returns the pane and first turn id so you can call wait with them.";

    private const string TaskIdDescription = "Optional: the id of the task on your list this is for (tasks); the sub-agent is put on it and it is set running.";

    /// <summary>tasks' description: how a lead updates several at once, and that the list approves and starts nothing.</summary>
    public const string TasksDescription =
        "Keep your own list of the open work: what is ready, running, blocked or done. ls gives it back to you and the user sees it in Team Comms. Changes several tasks in one call and returns the open ones; without set it only returns them. " +
        "With blocked_by on a task, the open ones show which prerequisites are still open (open_prerequisites), and an update that makes the last of them done is answered with newly_unblocked, the ids that waited on it; they stay blocked until you set them. " +
        "The list is your note, never an approval: list only what the user asked for, and start only what the user has approved. SicTerm starts nothing from it and marks nothing done.";

    /// <summary>checkpoint's description: a report for a fresh conversation of the lead's, which only the user can start.</summary>
    public const string CheckpointDescription =
        "Leave a short report for a fresh conversation of yours in this pane, for when this one is long: what matters, what the user decided, what comes next. Each call replaces the one before. The report approves nothing, and no approval goes over. " +
        "It starts, closes and changes nothing. With request: true the user is told that you suggest going on in a fresh lead, and it answers awaiting_user at once: only the user can start it, so end your turn and do not ask again. Your sub-agents and your task list go over by themselves. Leave out keys and passwords.";

    /// <summary>The schema of tasks' updates, each with only the fields that change (<see cref="LeadTaskList.Apply(JsonArray, Func{string, ValueTuple{string, string}})"/>).</summary>
    private static JsonObject TaskUpdates()
    {
        var fields = Properties(("id", "string", "The task's id, such as t1. Without it, an open task of the same title is updated, not added again."), ("title", "string", $"A short title, at most {LeadTaskList.MaxTitle} characters."),
            ("state", "string", "ready, running, blocked, done, or remove to take it off the list."), ("waits_for", "string", "What a blocked task waits for, in words; alone it says blocked."));
        fields["blocked_by"] = new JsonObject
        {
            ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = "The ids of the tasks on this list that must be done first, such as [\"t1\", \"t2\"], in place of those it had; alone it says blocked. [] takes them away. Tasks added in the same call count too: ids go on from the last one given, in order."
        };
        fields["pane"] = new JsonObject { ["type"] = "string", ["description"] = "The pane of your sub-agent on it; alone it says running." };
        return new()
        {
            ["type"] = "array", ["maxItems"] = LeadTaskList.MaxUpdates,
            ["description"] = "The changes, each with only the fields that change. Without id, the open task of the same title is updated; when there is none, a task is added, ready unless it says otherwise. All are made, or none.",
            ["items"] = new JsonObject
            {
                ["type"] = "object", ["additionalProperties"] = false,
                ["properties"] = fields
            }
        };
    }

    /// <summary>The tools that only report: they change nothing and reach nothing outside SicTerm.</summary>
    public static readonly IReadOnlyList<string> ReadOnlyTools = [TeamProtocol.List, TeamProtocol.Wait, SicCommands.Limits];

    /// <summary>
    /// The tools, with the JSON schemas of their arguments. Only <see cref="ReadOnlyTools"/> carry MCP's standard annotations
    /// (readOnlyHint true, destructiveHint and openWorldHint false), which let a client such as Codex call them without asking;
    /// every other tool carries none, so a client asks first, and a new tool starts out asked. read stays asked: it returns a
    /// sub-agent's recent messages, the user's own among them.
    /// </summary>
    public static JsonArray Tools() =>
    [
        Tool(TeamProtocol.List, "List the sub-agents this pane started, with their state, role, model, effort and pending_turns (turns open, or ended with an answer no wait has given), the profiles it may start, the model ids known on this PC for each profile's agent (models, by agent: what spawn's model takes, so look there before searching docs or the web), your open tasks (tasks), how many sub-agent slots are at work, idle and free (slots) and, on Windows, what is left of each plan (plan_headroom); says whether Direct is on and, while it is, the posture to follow and the full live team rules (rules), as the user's settings shape them now. What it gave earlier in this conversation and is unchanged is left out and still applies: posture and rules with rules_state: unchanged, profiles with profiles_state: unchanged, models with models_state: unchanged. Call it before any task that will change files: Direct can change at any time.",
            Properties(("full", "boolean", "Optional: true to have the posture, rules, profiles and models again when they are not in view."))),
        Tool(TeamProtocol.Spawn, SpawnDescription,
            Properties(("profile", "string", "A profile id from ls."), ("role", "string", "A short role, such as Reviewer."), ("task", "string", "The task, as you would write it to a teammate."),
                ("effort", "string", "Optional reasoning effort for this sub-agent. The result reports substitutions and unconfirmed requests."),
                ("model", "string", "Optional model id for this sub-agent, such as claude-opus-5-5, or provider/model for OpenCode. ls lists known ids in models, by the profile's agent; an id not listed there is taken too. A profile that pins a model refuses a different one."),
                ("host", "string", "Optional: where the sub-agent runs, as ls gives it: local, or a WSL distribution such as wsl:Ubuntu. The profile's own host, else this pane's, when left out."),
                ("folder", "string", "Optional: a full path inside this pane's folder or its workspace's folders; this pane's folder when left out. On another host than this pane's it is required: a full path as that host writes it, in or under one of the folders ls lists for the host."),
                ("worktree", "boolean", "Optional: true to start the sub-agent in an isolated git worktree of folder so parallel editing sub-agents do not collide."),
                ("summary", "string", "Optional: a short 4-8 word summary of the ask for the brief filename, worktree name, and handoff line; derived from task when left out."),
                ("task_id", "string", TaskIdDescription)),
            "profile", "role", "task"),
        Tool(TeamProtocol.Wait, "Wait for a sub-agent's turn to end; returns its reply. It holds while the sub-agent waits on the user. still_working, or blocked at the limit, is a normal answer: while ls shows auto_wake.available: true, end your turn; otherwise call wait again. quota means the sub-agent stopped at its usage limit: the turn is over and it takes no send until ls shows it idle, after the reset; fail over as the team rules say. error means the turn failed. Without a pane, or with several in panes, it returns the first result ready from any of them, with its pane and turn, and leaves the others pending. After the user hands a sub-agent back, done carries takeover: user_assisted, or user_redirected with the user's own messages (context only).",
            WaitProperties(("pane", "string", "The sub-agent's pane, from spawn or ls, with turn. Without it, any of your sub-agents."), ("turn", "string", "The turn id from spawn or send, with pane."),
                ("timeout_sec", "integer", $"Optional: how long to hold before answering still_working or blocked, 1 to {TeamLaunch.MaxWaitSeconds}; {TeamLaunch.DefaultWaitSeconds} when left out."))),
        Tool(TeamProtocol.Send, "Send a follow-up to an idle sub-agent you started. Returns the new turn id. Sends per hour are limited per lead, and a plan may have a usage budget; a refusal for either is final for now.",
            Properties(("pane", "string", "The sub-agent's pane."), ("message", "string", "The message."), ("wait", "boolean", "Optional: also wait for the reply."), ("task_id", "string", TaskIdDescription)), "pane", "message"),
        Tool(TeamProtocol.Read, "Read a sub-agent's recent messages from its own transcript.",
            Properties(("pane", "string", "The sub-agent's pane."), ("turns", "integer", "Optional: how many recent messages, 1 to 20; 4 when left out.")), "pane"),
        Tool(TeamProtocol.Close, "Close a sub-agent you started. Its conversation stays in Sessions.", Properties(("pane", "string", "The sub-agent's pane.")), "pane"),
        Tool(TeamProtocol.EndTurn, "End a sub-agent's open turn that will not end on its own: wait keeps answering still_working and read shows no progress. The turn ends as interrupted (ended_by_lead) with no reply, and the sub-agent takes a send again once it is idle; its pane stays open. Not while the user has it or it waits on the user.",
            Properties(("pane", "string", "The sub-agent's pane."), ("turn", "string", "The open turn, from spawn, send or ls.")), "pane", "turn"),
        Tool(TeamProtocol.Tasks, TasksDescription, new JsonObject { ["set"] = TaskUpdates() }),
        Tool(TeamProtocol.Checkpoint, CheckpointDescription,
            Properties((LeadCheckpoint.SummaryField, "string", $"What the work is and where it stands. All parts together hold at most {LeadCheckpoint.MaxText} characters; what is longer is cut."),
                (LeadCheckpoint.DecisionsField, "string", "Optional: what was decided, by whom, and why."), (LeadCheckpoint.NextStepsField, "string", "Optional: what comes next, and what of it the user has yet to approve."),
                (LeadCheckpoint.OpenQuestionsField, "string", "Optional: what is not settled."), (LeadCheckpoint.Request, "boolean", "Optional: true to suggest a fresh lead to the user.")), LeadCheckpoint.SummaryField),
        Tool(SicCommands.Search, "Search saved conversations from enabled agents in SicTerm.",
            Properties(("query", "string", "Words to find."), ("limit", "integer", "Optional: at most this many, 1 to 50; 10 when left out.")), "query"),
        Tool(SicCommands.Show, "Show a saved conversation's details and its last messages.",
            Properties(("key", "string", "The conversation's key from search (agent:session)."), ("tail", "integer", "Optional: how many characters of its end, 200 to 20000.")), "key"),
        Tool(SicCommands.Limits, "Show the plans' usage limits SicTerm has read: how much is used, when each resets, and what is left under the user's budget (headroom).", new JsonObject())
    ];

    private async Task<string> InstructionsAsync(CancellationToken cancellationToken)
    {
        var text = rules is null ? TeamSkill.Text : await rules(cancellationToken).ConfigureAwait(false);
        return text.Contains(TeamSkill.ReportRule, StringComparison.Ordinal) ? text : text + "\n- " + TeamSkill.ReportRule;
    }

    /// <summary>The spawn requests being answered, each by the source that cancels it.</summary>
    private readonly ConcurrentDictionary<CancellationTokenSource, byte> _spawns = new();

    /// <summary>
    /// Serves until standard input ends. A spawn still being answered then is cancelled first: its client is gone and would never
    /// hear of the sub-agent. Every other request is answered as before.
    /// </summary>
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
        _inputEnded = true;
        foreach (var spawn in _spawns.Keys)
        {
            try { spawn.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private static bool Calls(JsonObject message, string name) =>
        message["method"] is JsonValue method && method.TryGetValue<string>(out var asked) && asked == "tools/call"
        && message["params"] is JsonObject parameters && parameters["name"] is JsonValue tool && tool.TryGetValue<string>(out var called) && called == name;

    /// <summary>
    /// The answer line to one message; null for a notification, which has none. <c>notifications/cancelled</c> cancels the request
    /// it names, if it is still being answered.
    /// </summary>
    public async Task<string?> HandleAsync(JsonObject message, CancellationToken cancellationToken) => (await ReplyAsync(message, cancellationToken).ConfigureAwait(false)).Line;

    /// <summary><see cref="HandleAsync"/>, with the receipt a result came with.</summary>
    private async Task<(string? Line, JsonObject? Receipt)> ReplyAsync(JsonObject message, CancellationToken cancellationToken)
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
            return default;
        }
        switch (method)
        {
            case "initialize":
                var asked = message["params"]?["protocolVersion"]?.GetValueKind() == JsonValueKind.String ? message["params"]!["protocolVersion"]!.GetValue<string>() : "2025-06-18";
                return (TeamProtocol.Result(id, new JsonObject
                {
                    ["protocolVersion"] = asked,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = TeamLaunch.ServerName, ["version"] = version },
                    ["instructions"] = offered ? await InstructionsAsync(cancellationToken).ConfigureAwait(false) : null
                }), null);
            case "ping": return (TeamProtocol.Result(id, new JsonObject()), null);
            case "tools/list": return (TeamProtocol.Result(id, new JsonObject { ["tools"] = offered ? Tools() : new JsonArray() }), null);
            case "tools/call":
                var parameters = message["params"] as JsonObject;
                var name = parameters?["name"]?.GetValueKind() == JsonValueKind.String ? parameters["name"]!.GetValue<string>() : "";
                var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
                if (!offered) return (TeamProtocol.Result(id, Content(new JsonObject { ["refused"] = TeamRefusal.Unavailable, ["message"] = "SicTerm gave this session no tools." }, error: true)), null);
                try
                {
                    var sent = (JsonObject)arguments.DeepClone();
                    if (TeamProtocol.LeadMethods.Contains(name)) CodexCall.Put(sent, parameters?["_meta"]);
                    var result = await call(name, sent, cancellationToken).ConfigureAwait(false);
                    var receipt = WaitReceipt.Take(result);
                    return (TeamProtocol.Result(id, Content(result, error: false)), receipt);
                }
                catch (TeamCallException refused) { return (TeamProtocol.Result(id, Content(new JsonObject { ["refused"] = refused.Reason, ["message"] = refused.Message }, error: true)), null); }
                catch (TeamRefusal refused) { return (TeamProtocol.Result(id, Content(new JsonObject { ["refused"] = refused.Reason, ["message"] = refused.Message }, error: true)), null); }
                // A failure of its own (the pipe broke, a timeout inside the call) is the call's answer too, so the agent is never left waiting.
                catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    return (TeamProtocol.Result(id, Content(new JsonObject { ["refused"] = TeamRefusal.Unavailable, ["message"] = failure.Message }, error: true)), null);
                }
            default:
                return (TeamProtocol.Error(id, TeamProtocol.MethodNotFound, TeamRefusal.BadRequest, "No method " + method + "."), null);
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
        var spawn = Calls(message, TeamProtocol.Spawn) && _spawns.TryAdd(cancel, 0);
        var listing = false;
        try
        {
            if (Calls(message, TeamProtocol.List))
            {
                await _listing.WaitAsync(cancel.Token).ConfigureAwait(false);
                listing = true;
            }
            var (answer, receipt) = await ReplyAsync(message, cancel.Token).ConfigureAwait(false);
            if (answer is null || cancel.IsCancellationRequested) return;
            await WriteAsync(output, answer, stop).ConfigureAwait(false);
            // Cancelled as it was written, or written to a client that is going: it may never be read, so its result stays pending.
            if (receipt is not null && written is not null && !cancel.IsCancellationRequested && !_inputEnded) await written(receipt, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        finally
        {
            if (listing) _listing.Release();
            if (tracked) _inFlight.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cancel));
            if (spawn) _spawns.TryRemove(cancel, out _);
        }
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

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required)
    {
        var tool = new JsonObject
        {
            ["name"] = name, ["description"] = name switch
            {
                SicCommands.Search or SicCommands.Show => description + " " + SicCommands.HistoryNote,
                TeamProtocol.Wait or TeamProtocol.Read or TeamProtocol.Send => description + " " + TeamSkill.ReportRule,
                _ => description
            },
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray([.. required.Select(item => (JsonNode)item!)]) }
        };
        if (name == TeamProtocol.Spawn) properties["effort"]!["enum"] = new JsonArray([.. SpawnEffort.Levels.Select(level => JsonValue.Create(level))]);
        // A fresh object for each tool: a JsonNode has one parent.
        if (ReadOnlyTools.Contains(name)) tool["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["destructiveHint"] = false, ["openWorldHint"] = false };
        return tool;
    }

    /// <summary>wait's properties: <paramref name="properties"/> and the several panes it may be given.</summary>
    private static JsonObject WaitProperties(params (string Name, string Type, string Description)[] properties)
    {
        var result = Properties(properties);
        result["panes"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Optional, instead of pane and turn: the panes to wait on for the first result." };
        return result;
    }

    private static JsonObject Properties(params (string Name, string Type, string Description)[] properties)
    {
        var result = new JsonObject();
        foreach (var (name, type, description) in properties) result[name] = new JsonObject { ["type"] = type, ["description"] = description };
        return result;
    }
}
