using System.Text.Json;
using Sic.Core.Sessions.Runtime;

namespace Sic.Core.Sessions.Live;

/// <summary>
/// One thread of a Codex App Server connection (the v2 protocol: <c>turn/*</c>, <c>item/*</c>, and the server's requests for approval). An
/// item's <c>item/completed</c> is the whole of it, whatever its deltas gave. A message that names no thread is taken for this one's.
/// </summary>
public sealed class CodexLiveNormalizer(SessionStamp session, string threadId) : NativeLiveNormalizer(session)
{
    private string? _turn, _ended, _model;
    /// <summary>The thread's tokens so far, and those before the turn <see cref="_counted"/>, the last one they were given for; null while not known.</summary>
    private (long Input, long Output)? _total, _before;
    private string? _counted;
    /// <summary>The last error told in the turn, which its end gives again: as much of it as tells it apart.</summary>
    private string? _error;
    /// <summary>
    /// The turn's reasoning items that are done, the oldest first, by the marks of their blocks: what still comes for one is in its whole text already.
    /// One still open is marked itself once its summary is shown, so that its raw text is not.
    /// </summary>
    private readonly OrderedDictionary<ulong, bool> _reasoned = [];
    internal const int MaxReasoned = 4096;

    private protected override void Read(LiveDirection direction, JsonElement message)
    {
        var method = LiveJson.Text(message, "method");
        var id = LiveJson.Id(LiveJson.Property(message, "id"));
        var given = LiveJson.Property(message, "params");
        if (LiveJson.Whole(message, "emittedAtMs") is { } emitted) Sent(SqliteHistory.FromUnixMilliseconds(emitted));
        if (direction == LiveDirection.ToAgent)
        {
            if (method is null) { if (id is not null) Answered(id, message); }
            else if (method == "turn/start" && Ours(given)) _model = LiveJson.Name(given, "model") ?? _model;
            return;
        }
        if (method is null)
        {
            // The answer to thread/start or thread/resume names the thread's model, and that to account/rateLimits/read gives the plan.
            var result = LiveJson.Property(message, "result");
            Plan(LiveJson.Property(result, "rateLimits"));
            if (LiveJson.Text(LiveJson.Property(result, "thread"), "id") == threadId) _model = LiveJson.Name(result, "model") ?? _model;
            return;
        }
        if (method == "account/rateLimits/updated") { Plan(LiveJson.Property(given, "rateLimits")); return; }
        if (!Ours(given)) return;

        var turn = LiveJson.Key(given, "turnId") ?? LiveJson.Key(LiveJson.Property(given, "turn"), "id") ?? _turn;
        var itemId = LiveJson.Key(given, "itemId");
        var block = Key(turn, itemId ?? "");
        var delta = LiveJson.Text(given, "delta");
        switch (method)
        {
            case "turn/started":
                // A thread runs one turn at a time: the end of the one before was not seen.
                if (_turn is { } unended && turn is not null && turn != unended && turn != _ended) End(unended, TurnOutcome.Unknown, null);
                Begin(turn);
                break;
            case "turn/completed": Completed(turn, LiveJson.Property(given, "turn")); break;
            case "item/started": Begin(turn); ItemStarted(turn, LiveJson.Property(given, "item")); break;
            case "item/completed": Begin(turn); ItemCompleted(turn, LiveJson.Property(given, "item")); break;
            case "item/agentMessage/delta": Delta(turn, block, BlockKind.AssistantText, delta); break;
            case "item/plan/delta": Delta(turn, block, BlockKind.Activity, delta); break;
            case "item/reasoning/textDelta" when !IsMarked(block) && !Reasoned(turn, block): Delta(turn, block, BlockKind.Thinking, delta); break;
            case "item/reasoning/summaryTextDelta" when !Reasoned(turn, block):
                Begin(turn);
                Start(turn, block, BlockKind.Thinking, null);
                // The summary takes the place of the raw text shown until now.
                Change(block, IsMarked(block) ? BlockChange.Append : BlockChange.Replace, delta);
                Mark(block);
                break;
            case "item/reasoning/summaryPartAdded" when IsMarked(block): Change(block, BlockChange.Append, "\n\n"); break;
            case "item/commandExecution/outputDelta": Output(turn, block, itemId, delta); break;
            case "thread/tokenUsage/updated": Tokens(turn, LiveJson.Property(given, "tokenUsage")); break;
            case "thread/settings/updated": _model = LiveJson.Name(LiveJson.Property(given, "threadSettings"), "model") ?? _model; break;
            case "model/rerouted":
                _model = LiveJson.Name(given, "toModel") ?? _model;
                if (turn is not null && turn == _turn) Say(turn, new TurnStarted(_model));
                break;
            case "serverRequest/resolved":
                // It says that the request was answered or cleared, not which: the answer sent, or the item's end, does.
                if (LiveJson.Id(LiveJson.Property(given, "requestId")) is { } resolved && Approvals.TryGetValue(resolved, out var done))
                {
                    Settle(done, done.TurnId is null ? ApprovalState.Expired : ApprovalState.Pending);
                    // Of no turn, it has no item either: nothing more comes of it.
                    if (done.TurnId is null) Approvals.Remove(resolved);
                }
                break;
            // Not the turn's end, which turn/completed alone tells: Codex may be about to try again.
            case "error":
                var told = LiveJson.Text(LiveJson.Property(given, "error"), "message");
                _error = LiveBounds.Cut(told, LiveBounds.WordsLimit);
                Note(turn, BlockKind.Notice, told, LiveJson.Flag(given, "willRetry") ? null : true);
                break;
            case "warning": Note(turn, BlockKind.Notice, LiveJson.Text(given, "message")); break;
            case "thread/closed": Say(null, new SourceUnavailable("The thread was closed.")); break;
            case "item/tool/requestUserInput":
                Note(turn, BlockKind.Activity, string.Join("\n", LiveJson.Items(LiveJson.Property(given, "questions")).Select(question => LiveJson.Text(question, "question")).Where(text => text is not null)));
                break;
            // An MCP server's question may be of no turn, and says so: it is not taken for one of the turn under way.
            case "mcpServer/elicitation/request" when id is not null: Asked(id, LiveJson.Key(given, "turnId"), null, LiveJson.Text(given, "message")); break;
            case var request when id is not null && request.EndsWith("/requestApproval", StringComparison.Ordinal): Begin(turn); Asked(id, turn, itemId, Summary(given)); break;
        }
    }

    private bool Ours(JsonElement given) => LiveJson.Text(given, "threadId") is not { } thread || thread == threadId;

    /// <summary>An item's block. The turn is part of it: a thread resumed may number its items anew in each.</summary>
    private static string Key(string? turn, string item) => LiveBounds.Id(turn is null ? item : turn + "/" + item);

    /// <summary>Begins a turn, also at the first item of one that began before this was listening. What comes late for the one just ended begins nothing.</summary>
    private void Begin(string? turn)
    {
        if (turn is null || turn == _turn || turn == _ended) return;
        _turn = turn;
        Say(turn, new TurnStarted(_model));
    }

    private void Completed(string? turn, JsonElement ended)
    {
        if (turn is null) return;
        var error = LiveJson.Property(ended, "error");
        if (LiveJson.Text(error, "message") is { } message && LiveBounds.Cut(message, LiveBounds.WordsLimit) != _error) Note(turn, BlockKind.Notice, message, isError: true);
        _error = null;
        var status = LiveJson.Text(ended, "status");
        End(turn, status switch
        {
            "completed" => TurnOutcome.Completed,
            "interrupted" => TurnOutcome.Interrupted,
            "failed" => TurnOutcome.Failed,
            _ => TurnOutcome.Unknown
        }, Kind(LiveJson.Property(error, "codexErrorInfo")) ?? status);
        _ended = turn;
        if (_turn == turn) _turn = null;
        _reasoned.Clear();
    }

    /// <summary>A name that is given alone, or as the one property of an object with its details.</summary>
    internal static string? Kind(JsonElement named) =>
        named.ValueKind == JsonValueKind.Object ? named.EnumerateObject().Select(property => property.Name).FirstOrDefault() : LiveJson.Text(named);

    private void Delta(string? turn, string block, BlockKind kind, string? text)
    {
        if (text is not { Length: > 0 }) return;
        Begin(turn);
        // Late for an item that is done: its whole text was given then.
        if (turn is not null && turn == _ended) return;
        Start(turn, block, kind, null);
        Change(block, BlockChange.Append, text);
    }

    /// <summary>Whether a reasoning item is done, or its turn is.</summary>
    private bool Reasoned(string? turn, string block) => turn is not null && turn == _ended || _reasoned.ContainsKey(LiveBounds.MarkOf(block));

    private void Output(string? turn, string block, string? itemId, string? text)
    {
        if (text is not { Length: > 0 } || !IsOpen(block)) return;
        Start(turn, block + ":output", BlockKind.ToolResult, null, call: itemId);
        Change(block + ":output", BlockChange.Append, text);
    }

    private void ItemStarted(string? turn, JsonElement item)
    {
        if (LiveJson.Key(item, "id") is not { } id) return;
        var (kind, tool, text) = Described(item);
        Start(turn, Key(turn, id), kind, text, tool, kind == BlockKind.ToolCall ? id : null);
    }

    private void ItemCompleted(string? turn, JsonElement item)
    {
        if (LiveJson.Key(item, "id") is not { } id) return;
        ItemStarted(turn, item);
        var block = Key(turn, id);
        var (kind, _, text) = Described(item);
        var status = LiveJson.Text(item, "status");
        var failed = kind == BlockKind.ToolCall ? Failed(item, status) : null;
        Change(block, BlockChange.Finish, text.Length > 0 ? text : null, failed);
        if (kind == BlockKind.Thinking && _reasoned.TryAdd(LiveBounds.MarkOf(block), true) && _reasoned.Count > MaxReasoned) _reasoned.RemoveAt(0);
        if (kind == BlockKind.ToolCall && Result(item) is { Length: > 0 } result)
        {
            Start(turn, block + ":output", BlockKind.ToolResult, null, call: id);
            Change(block + ":output", BlockChange.Finish, result, failed);
        }
        else Change(block + ":output", BlockChange.Finish, null, failed);
        if (status == "declined") Rejected(turn);
        // An approval whose answer was not seen: a declined item was rejected, and one that ran was not.
        foreach (var approval in Approvals.Values.Where(approval => approval.CallId == id && approval.TurnId == turn).ToList())
            if (status is "declined") Settle(approval, ApprovalState.Rejected);
            else if (status is "completed") Settle(approval, ApprovalState.Accepted);
    }

    private static (BlockKind Kind, string? Tool, string Text) Described(JsonElement item)
    {
        var type = LiveJson.Text(item, "type") ?? "";
        string Field(string name) => LiveJson.Text(item, name) ?? "";
        string Listed(string name) => string.Join("\n\n", LiveJson.Items(LiveJson.Property(item, name)).Select(LiveJson.Words).Where(text => text.Length > 0));
        static (BlockKind, string?, string) Is(BlockKind kind, string? tool, string text) => (kind, tool, text);
        return type switch
        {
            "userMessage" => Is(BlockKind.UserText, null, LiveJson.Words(LiveJson.Property(item, "content"))),
            "agentMessage" => Is(BlockKind.AssistantText, null, Field("text")),
            "reasoning" => Is(BlockKind.Thinking, null, Listed("summary") is { Length: > 0 } summary ? summary : Listed("content")),
            "plan" => Is(BlockKind.Activity, null, Field("text")),
            "commandExecution" => Is(BlockKind.ToolCall, type, Field("command")),
            "fileChange" => Is(BlockKind.ToolCall, type, string.Join("\n", LiveJson.Items(LiveJson.Property(item, "changes")).Select(change => LiveJson.Text(change, "path")).Where(path => path is not null))),
            "mcpToolCall" => Is(BlockKind.ToolCall, Field("server") + "/" + Field("tool"), LiveJson.Raw(LiveJson.Property(item, "arguments")) ?? ""),
            "dynamicToolCall" => Is(BlockKind.ToolCall, Field("tool"), LiveJson.Raw(LiveJson.Property(item, "arguments")) ?? ""),
            "collabAgentToolCall" => Is(BlockKind.ToolCall, Field("tool"), Field("prompt")),
            "webSearch" => Is(BlockKind.ToolCall, type, Field("query")),
            "imageView" => Is(BlockKind.ToolCall, type, Field("path")),
            "imageGeneration" => Is(BlockKind.ToolCall, type, Field("revisedPrompt")),
            "functionCallOutput" => Is(BlockKind.ToolResult, Field("name"), LiveJson.Words(LiveJson.Property(item, "output"))),
            "hookPrompt" => Is(BlockKind.Activity, null, LiveJson.Words(LiveJson.Property(item, "fragments"))),
            "subAgentActivity" => Is(BlockKind.Activity, null, Field("agentPath") + ": " + Field("kind")),
            "contextCompaction" => Is(BlockKind.Notice, null, "The conversation was compacted."),
            "enteredReviewMode" or "exitedReviewMode" => Is(BlockKind.Activity, null, Field("review")),
            _ => Is(BlockKind.Activity, null, type)
        };
    }

    /// <summary>What a tool gave back, once it is done.</summary>
    private static string? Result(JsonElement item) => LiveJson.Text(item, "type") switch
    {
        "commandExecution" => LiveJson.Text(item, "aggregatedOutput"),
        "fileChange" => string.Join("\n", LiveJson.Items(LiveJson.Property(item, "changes")).Select(change => LiveJson.Text(change, "diff")).Where(diff => diff is { Length: > 0 })),
        "mcpToolCall" => LiveJson.Text(LiveJson.Property(item, "error"), "message") ?? LiveJson.Words(LiveJson.Property(LiveJson.Property(item, "result"), "content")),
        "dynamicToolCall" => LiveJson.Words(LiveJson.Property(item, "contentItems")),
        _ => null
    };

    /// <summary>Whether a tool failed, by its own status and exit code; null when it has neither, or is not done by them.</summary>
    private static bool? Failed(JsonElement item, string? status) => status switch
    {
        "failed" or "declined" => true,
        "completed" => LiveJson.Whole(item, "exitCode") is not (null or 0) || LiveJson.Property(item, "success").ValueKind == JsonValueKind.False
            || LiveJson.Property(item, "error").ValueKind == JsonValueKind.Object,
        _ => null
    };

    private static string? Summary(JsonElement given)
    {
        if (LiveJson.Property(given, "networkApprovalContext") is { ValueKind: JsonValueKind.Object } network && LiveJson.Text(network, "host") is { } host) return "Network access: " + host;
        return LiveJson.Text(given, "command") ?? LiveJson.Text(given, "reason") ?? LiveJson.Text(given, "grantRoot") ?? LiveJson.Raw(LiveJson.Property(given, "permissions"));
    }

    /// <summary>SicTerm's answer to one of the server's requests.</summary>
    private void Answered(string id, JsonElement message)
    {
        if (!Approvals.TryGetValue(id, out var approval)) return;
        var result = LiveJson.Property(message, "result");
        var decision = LiveJson.Property(result, "decision");
        var state = (Kind(decision) ?? LiveJson.Text(result, "action")) switch
        {
            "accept" or "acceptForSession" or "acceptWithExecpolicyAmendment" => ApprovalState.Accepted,
            "decline" or "cancel" => ApprovalState.Rejected,
            // A rule for the host from now on, which may be either.
            "applyNetworkPolicyAmendment" => LiveJson.Text(LiveJson.Property(LiveJson.Property(decision, "applyNetworkPolicyAmendment"), "network_policy_amendment"), "action") switch
            {
                "allow" => ApprovalState.Accepted,
                "deny" => ApprovalState.Rejected,
                _ => ApprovalState.Pending
            },
            null when LiveJson.Property(result, "permissions") is { ValueKind: JsonValueKind.Object } granted => Granted(granted),
            _ when LiveJson.Property(message, "error").ValueKind == JsonValueKind.Object => ApprovalState.Expired,
            _ => ApprovalState.Pending
        };
        Settle(approval, state);
        // One of no turn, or of one that is over, is done with here, as no turn's end will clear it.
        if (approval.TurnId is null || approval.TurnId != _turn) Approvals.Remove(id);
    }

    /// <summary>
    /// What an answer to a request for permissions decided. It names what is granted, and a permission that is named may still grant nothing: a network
    /// that is not enabled, or a file system with no path but those denied. Nothing granted is a refusal; of a kind of permission not known here,
    /// it is not told which it is.
    /// </summary>
    private static ApprovalState Granted(JsonElement permissions)
    {
        var files = LiveJson.Property(permissions, "fileSystem");
        if (LiveJson.Flag(LiveJson.Property(permissions, "network"), "enabled")
            || LiveJson.Items(LiveJson.Property(files, "entries")).Any(entry => LiveJson.Text(entry, "access") is "read" or "write")
            || new[] { "read", "write" }.Any(access => LiveJson.Items(LiveJson.Property(files, access)).Any())) return ApprovalState.Accepted;
        return permissions.EnumerateObject().Any(part => part.Name is not ("network" or "fileSystem") && part.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
            ? ApprovalState.Pending : ApprovalState.Rejected;
    }

    private void Tokens(string? turn, JsonElement usage)
    {
        var (total, last) = (LiveJson.Property(usage, "total"), LiveJson.Property(usage, "last"));
        // A thread resumed gives the count of its last turn again, before any turn begins here: it is the thread's, and no turn's under way.
        var current = turn == (_turn ?? _ended);
        if (LiveJson.Whole(total, "inputTokens") is { } input && LiveJson.Whole(total, "outputTokens") is { } output)
        {
            if (turn != _counted || _before is null)
            {
                (_before, _counted) = (_total, turn);
                // Listening since the middle of a thread: what it used before its last response is not this turn's.
                if (_before is null && LiveJson.Whole(last, "inputTokens") is { } lastInput && LiveJson.Whole(last, "outputTokens") is { } lastOutput) _before = (input - lastInput, output - lastOutput);
            }
            _total = (input, output);
            // After an interruption Codex gives the count unchanged: what the turn used was not counted, which is not the same as none.
            if (current && _before is { } before && before != (input, output)) Say(turn, new UsageChanged(UsageScope.Turn, IsDelta: false, Math.Max(0, input - before.Input), Math.Max(0, output - before.Output), null, null, null, null));
        }
        var (used, limit) = (LiveJson.Whole(last, "totalTokens"), LiveJson.Whole(usage, "modelContextWindow"));
        if (used is not null || limit is not null) Say(current ? turn : null, new UsageChanged(UsageScope.ContextWindow, IsDelta: false, null, null, used, limit, null, null));
    }

    /// <summary>The account's plan, by whichever of its windows is nearest its end.</summary>
    private void Plan(JsonElement limits)
    {
        if (LiveJson.Text(limits, "limitId") is { } limit && limit != "codex") return;
        var tightest = new[] { "primary", "secondary" }.Select(name => LiveJson.Property(limits, name)).Where(window => LiveJson.Real(window, "usedPercent") is not null)
            .OrderByDescending(window => LiveJson.Real(window, "usedPercent")).FirstOrDefault();
        if (LiveJson.Real(tightest, "usedPercent") is not { } used) return;
        var resets = LiveJson.Whole(tightest, "resetsAt") is { } seconds and >= 0 and < SqliteHistory.MaxUnixMilliseconds / 1000 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;
        Say(null, new UsageChanged(UsageScope.AccountPlan, IsDelta: false, null, null, null, null, Math.Clamp(100 - used, 0, 100), resets));
    }
}
