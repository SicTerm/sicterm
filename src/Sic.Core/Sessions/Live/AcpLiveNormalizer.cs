using System.Text.Json;
using Sic.Core.Sessions.Runtime;

namespace Sic.Core.Sessions.Live;

/// <summary>
/// One session of an Agent Client Protocol connection (Antigravity, OpenCode, Grok). The protocol has no turn of its own: a turn is one
/// <c>session/prompt</c> request, from when it is sent to its answer, whose <c>stopReason</c> says how it ended. After the user rejects
/// something, Antigravity answers <c>end_turn</c> and OpenCode and Grok <c>cancelled</c>: the outcome is that answer, and the rejection
/// is the user's answer to <c>session/request_permission</c>.
/// </summary>
public sealed class AcpLiveNormalizer(SessionStamp session, string sessionId) : NativeLiveNormalizer(session)
{
    private sealed class Call(string block, string id, string? tool)
    {
        public readonly string Block = block, Id = id;
        public readonly string? Tool = tool;
        public string? Title, Input;
        /// <summary><see cref="Forgotten"/>: title and input were let go of, so what the call shows is told anew only once both are given again.</summary>
        public bool Rejected, Forgotten;
        /// <summary>The characters it is known by, which stay, and those of its texts.</summary>
        public int Names => Block.Length + Id.Length + (Tool?.Length ?? 0);
        public int Length => (Title?.Length ?? 0) + (Input?.Length ?? 0);
        public string Shown => string.Join("\n", new[] { Title, Input }.Where(part => part is { Length: > 0 }));
    }

    /// <summary>
    /// The most that is kept: calls of a turn, characters of what they are known by and of their titles and inputs, prompts sent, characters of those
    /// waiting, options of a request, changes of the settings, and models.
    /// </summary>
    internal const int MaxCalls = 1000, MaxCallNames = 128 * 1024, MaxCallText = 128 * 1024, MaxPrompts = 100, MaxWaitingWords = 128 * 1024, MaxOptions = 50, MaxSettings = 100, MaxModels = 200;

    /// <summary>The prompts sent and not answered yet, by their request's id, oldest first: the first is the turn under way, and the rest wait for it. The words are kept only while they wait.</summary>
    private readonly List<(string Id, string Words)> _prompts = [];
    /// <summary>The turn's calls, in the order they began.</summary>
    private readonly OrderedDictionary<string, Call> _calls = new(StringComparer.Ordinal);
    /// <summary>How many calls are kept, and the characters they are known by (tests).</summary>
    internal (int Calls, int Names) KeptCalls => (_calls.Count, _calls.Values.Sum(kept => kept.Names));
    /// <summary>The message being streamed: its block, its kind and the agent's id for it.</summary>
    private (string Block, BlockKind Kind, string? Message)? _stream;
    private int _messages;
    /// <summary>The request that loads the session, until it is answered, and the model, once an answer names it.</summary>
    private string? _opening, _model;
    /// <summary>The changes of the session's settings asked for and not answered yet, by their request's id: the model asked for, or null for one that the answer names.</summary>
    private readonly OrderedDictionary<string, string?> _pendingSettings = new(StringComparer.Ordinal);
    /// <summary>The size of each model's context, for those that give it.</summary>
    private readonly Dictionary<string, long> _limits = new(StringComparer.Ordinal);

    private string? Turn => _prompts.Count > 0 ? TurnOf(_prompts[0].Id) : null;

    private static string TurnOf(string prompt) => LiveBounds.Id("prompt:" + prompt);

    private protected override void Read(LiveDirection direction, JsonElement message)
    {
        var method = LiveJson.Text(message, "method");
        var id = LiveJson.Id(LiveJson.Property(message, "id"));
        var given = LiveJson.Property(message, "params");
        if (method is null)
        {
            if (id is null) return;
            if (direction == LiveDirection.ToAgent) Answered(id, message); else Ended(id, message);
            return;
        }
        if (LiveJson.Text(given, "sessionId") != sessionId) return;
        switch (method)
        {
            case "session/prompt" when direction == LiveDirection.ToAgent && id is not null && !_prompts.Exists(prompt => prompt.Id == id):
                if (_prompts.Count >= MaxPrompts) break;
                var words = LiveJson.Words(LiveJson.Property(given, "prompt"));
                _prompts.Add((id, _prompts.Count == 0 ? words : LiveBounds.Cut(words, MaxWaitingWords - _prompts.Sum(waiting => waiting.Words.Length))));
                if (_prompts.Count == 1) Begin();
                break;
            case "session/load" or "session/resume" when direction == LiveDirection.ToAgent: _opening = id; break;
            // Only asked for: the answer says whether the session has it.
            case "session/set_model" or "session/set_config_option" when direction == LiveDirection.ToAgent && id is not null:
                if (_pendingSettings.Count >= MaxSettings) _pendingSettings.RemoveAt(0);
                _pendingSettings[id] = method == "session/set_model" ? LiveJson.Name(given, "modelId") : null;
                break;
            case "session/request_permission" when direction == LiveDirection.FromAgent && id is not null: Permission(id, given); break;
            case "session/update" when direction == LiveDirection.FromAgent: Update(LiveJson.Property(given, "update")); break;
        }
    }

    private void Begin()
    {
        EndStream();
        _calls.Clear();
        var turn = TurnOf(_prompts[0].Id);
        Say(turn, new TurnStarted(_model));
        Said(turn, _prompts[0].Words);
        _prompts[0] = (_prompts[0].Id, "");
    }

    private void Said(string turn, string words)
    {
        if (words.Length > 0) Whole(turn, turn + "/user", BlockKind.UserText, words);
    }

    /// <summary>The agent's answer to a prompt.</summary>
    private void Ended(string id, JsonElement message)
    {
        var at = _prompts.FindIndex(prompt => prompt.Id == id);
        var result = LiveJson.Property(message, "result");
        if (at < 0)
        {
            if (_pendingSettings.Remove(id, out var asked))
            {
                // One refused leaves the model as it was. One taken may say itself what there is now.
                if (result.ValueKind == JsonValueKind.Undefined || LiveJson.Property(message, "error").ValueKind == JsonValueKind.Object) return;
                _model = asked ?? _model;
                Settings(result);
            }
            // What opens a session names its model; the answer to session/load names no session, and comes after all that it replays.
            else if (id == _opening || LiveJson.Text(result, "sessionId") == sessionId) Opened(result);
            return;
        }
        var turn = TurnOf(id);
        // One answered before its turn came never began: it is told as a turn that ended, beside the one under way, whose usage and stream are left as they are.
        if (at > 0) Said(turn, _prompts[at].Words); else EndStream();
        var error = LiveJson.Property(message, "error");
        if (error.ValueKind == JsonValueKind.Object)
        {
            Note(turn, BlockKind.Notice, LiveJson.Text(error, "message"), isError: true);
            End(turn, TurnOutcome.Failed, LiveJson.Id(LiveJson.Property(error, "code")) ?? "error");
        }
        else
        {
            var (reason, details) = (LiveJson.Text(result, "stopReason"), LiveJson.Property(result, "_meta"));
            var usage = LiveJson.Property(result, "usage");
            if (at == 0) Used(turn, usage.ValueKind == JsonValueKind.Object ? usage : LiveJson.Property(details, "usage"));
            // Grok sends no usage_update: how full the context is comes with the answer.
            if (at == 0 && LiveJson.Whole(details, "totalTokens") is { } context)
            {
                long? limit = _model is not null && _limits.TryGetValue(_model, out var size) ? size : null;
                Say(turn, new UsageChanged(UsageScope.ContextWindow, IsDelta: false, null, null, context, limit, null, null));
            }
            End(turn, reason switch
            {
                "end_turn" => TurnOutcome.Completed,
                "cancelled" => TurnOutcome.Cancelled,
                "max_tokens" or "max_turn_requests" => TurnOutcome.Interrupted,
                "refusal" => TurnOutcome.Failed,
                _ => TurnOutcome.Unknown
            }, reason);
        }
        _prompts.RemoveAt(at);
        if (at == 0 && _prompts.Count > 0) Begin();
    }

    private void Opened(JsonElement result)
    {
        _opening = null;
        if (Turn is null) EndStream();
        Settings(result);
    }

    /// <summary>Takes the session's model from its list of models (Antigravity, Grok) or its options (OpenCode).</summary>
    private void Settings(JsonElement given)
    {
        var models = LiveJson.Property(given, "models");
        _model = LiveJson.Name(models, "currentModelId")
            ?? LiveJson.Items(LiveJson.Property(given, "configOptions")).Where(option => LiveJson.Text(option, "category") == "model").Select(option => LiveJson.Name(option, "currentValue")).FirstOrDefault()
            ?? _model;
        foreach (var model in LiveJson.Items(LiveJson.Property(models, "availableModels")))
            if (LiveJson.Name(model, "modelId") is { } name && LiveJson.Whole(LiveJson.Property(model, "_meta"), "totalContextTokens") is { } size && (_limits.Count < MaxModels || _limits.ContainsKey(name))) _limits[name] = size;
    }

    /// <summary>
    /// A turn's tokens. The agents add them up differently, and the total tells how: Grok's input includes what came from a cache, and the others
    /// give that beside it; OpenCode gives its thinking beside the output, and the others include it.
    /// </summary>
    private void Used(string? turn, JsonElement usage)
    {
        if (turn is null || LiveJson.Whole(usage, "inputTokens") is not { } input || LiveJson.Whole(usage, "outputTokens") is not { } output) return;
        var total = LiveJson.Whole(usage, "totalTokens");
        if (total != input + output) input += (LiveJson.Whole(usage, "cachedReadTokens") ?? 0) + (LiveJson.Whole(usage, "cachedWriteTokens") ?? 0);
        if (LiveJson.Whole(usage, "thoughtTokens") is { } thought && total == input + output + thought) output += thought;
        Say(turn, new UsageChanged(UsageScope.Turn, IsDelta: false, input, output, null, null, null, null));
    }

    private void Update(JsonElement update)
    {
        switch (LiveJson.Text(update, "sessionUpdate"))
        {
            // The user's words of a turn under way are those of its prompt. Without one, a session is being replayed.
            case "user_message_chunk": if (Turn is null) Chunk(BlockKind.UserText, update); break;
            case "agent_message_chunk": Chunk(BlockKind.AssistantText, update); break;
            case "agent_thought_chunk": Chunk(BlockKind.Thinking, update); break;
            case "tool_call" or "tool_call_update": Tool(update, out _); break;
            case "plan": Plan(LiveJson.Property(update, "entries")); break;
            case "usage_update":
                var (used, size) = (LiveJson.Whole(update, "used"), LiveJson.Whole(update, "size"));
                if (used is not null || size is not null) Say(Turn, new UsageChanged(UsageScope.ContextWindow, IsDelta: false, null, null, used, size, null, null));
                // Antigravity gives the turn's tokens so far with it, in the form of the prompt's answer.
                Used(Turn, LiveJson.Property(LiveJson.Property(LiveJson.Property(update, "_meta"), "antigravity"), "turnUsage"));
                break;
            case "config_option_update": Settings(update); break;
            case "notice":
                Note(Turn, BlockKind.Notice, string.Join("\n", new[] { LiveJson.Text(update, "title"), LiveJson.Text(update, "description") }.Where(part => part is { Length: > 0 })),
                    LiveJson.Text(update, "severity") == "error" ? true : null);
                break;
        }
    }

    /// <summary>A piece of a message. Pieces of one kind are one message until something else comes between, or the agent's own id for it changes.</summary>
    private void Chunk(BlockKind kind, JsonElement update)
    {
        var text = LiveJson.Words(LiveJson.Property(update, "content"));
        if (text.Length == 0) return;
        var id = LiveJson.Key(update, "messageId");
        if (_stream is not { } stream || stream.Kind != kind || stream.Message != id)
        {
            EndStream();
            _stream = stream = ("message:" + ++_messages, kind, id);
            Start(Turn, stream.Block, kind, null);
        }
        Change(stream.Block, BlockChange.Append, text);
    }

    private void EndStream()
    {
        if (_stream is { } stream) Change(stream.Block, BlockChange.Finish, null);
        _stream = null;
    }

    /// <summary>A tool call, or what changed of one: only the fields given. Null when it names none. <paramref name="now"/>: what the call shows.</summary>
    private Call? Tool(JsonElement update, out string? now)
    {
        now = null;
        if (LiveJson.Key(update, "toolCallId") is not { } id) return null;
        var began = !_calls.TryGetValue(id, out var call);
        if (call is null)
        {
            // A call's id may be used again in a later turn.
            call = new Call(LiveBounds.Id((Turn is { } turn ? turn + "/" : "") + "call:" + id), id,
                LiveJson.Name(update, "name") ?? LiveJson.Name(LiveJson.Property(LiveJson.Property(update, "_meta"), "x.ai/tool"), "name") ?? LiveJson.Name(update, "kind"));
            // Room is made for this one too before it is kept.
            for (var names = KeptCalls.Names + call.Names; _calls.Count >= MaxCalls || names > MaxCallNames; _calls.RemoveAt(0)) names -= _calls.GetAt(0).Value.Names;
            _calls[id] = call;
        }
        var shown = call.Shown;
        var (title, input) = (LiveBounds.Cut(LiveJson.Text(update, "title"), LiveBounds.WordsLimit), LiveJson.Raw(LiveJson.Property(update, "rawInput")));
        if (!call.Forgotten || title is not null && input is not null) (call.Title, call.Input, call.Forgotten) = (title ?? call.Title, input ?? call.Input, false);
        now = call.Shown;
        if (began)
        {
            EndStream();
            Start(Turn, call.Block, BlockKind.ToolCall, now, call.Tool, id);
        }
        else if (now != shown) Change(call.Block, BlockChange.Replace, now);
        // The oldest calls' go first, and this one's too when it is too long by itself.
        var text = _calls.Values.Sum(kept => (long)kept.Length);
        for (var at = 0; text > MaxCallText; at++) text -= Forget(_calls.GetAt(at).Value);

        var output = call.Block + ":output";
        var content = LiveJson.Property(update, "content");
        var result = Output(content);
        // Grok first gives a call's own description as its content, before it has run or been approved: that is no result.
        if (content.ValueKind == JsonValueKind.Array && (result.Length == 0 || result != LiveJson.Text(LiveJson.Property(update, "rawInput"), "description")))
        {
            if (result.Length > 0) Start(Turn, output, BlockKind.ToolResult, null, call: id);
            // Content given empty takes the place of what was there too.
            Change(output, BlockChange.Replace, result);
        }
        var status = LiveJson.Text(update, "status");
        if (status is not ("completed" or "failed")) return call;
        // An agent may report a call that was rejected as completed: it was dealt with, not run.
        bool? failed = status == "failed" ? true : call.Rejected ? null : false;
        Change(call.Block, BlockChange.Finish, null, failed);
        Change(output, BlockChange.Finish, null, failed);
        // Done, it changes no more.
        Forget(call);
        return call;
    }

    /// <summary>Lets go of a call's texts, and gives how long they were.</summary>
    private static int Forget(Call call)
    {
        var length = call.Length;
        (call.Title, call.Input, call.Forgotten) = (null, null, true);
        return length;
    }

    /// <summary>A tool call's content, which each update gives whole.</summary>
    private static string Output(JsonElement content) => string.Join("\n", LiveJson.Items(content).Select(part => LiveJson.Text(part, "type") switch
    {
        "content" => LiveJson.Words(LiveJson.Property(part, "content")),
        "diff" => LiveJson.Text(part, "path") + "\n" + LiveJson.Text(part, "newText"),
        "terminal" => "[Terminal]",
        _ => ""
    }).Where(text => text.Length > 0));

    private void Plan(JsonElement entries)
    {
        var text = string.Join("\n", LiveJson.Items(entries).Select(entry => "[" + (LiveJson.Text(entry, "status") ?? "pending") + "] " + LiveJson.Text(entry, "content")));
        var block = (Turn is { } turn ? turn + "/" : "") + "plan";
        Start(Turn, block, BlockKind.Activity, null);
        Change(block, BlockChange.Replace, text);
    }

    private void Permission(string id, JsonElement given)
    {
        if (Approvals.ContainsKey(id)) return;
        var call = Tool(LiveJson.Property(given, "toolCall"), out var shown);
        var options = new Dictionary<string, ApprovalState>(StringComparer.Ordinal);
        foreach (var option in LiveJson.Items(LiveJson.Property(given, "options")))
            if (options.Count < MaxOptions && LiveJson.Text(option, "optionId") is { Length: <= LiveBounds.IdLimit } name && Meaning(LiveJson.Text(option, "kind")) is { } meaning) options[name] = meaning;
        Asked(id, Turn, call?.Id, shown, options);
    }

    private static ApprovalState? Meaning(string? kind) => kind switch
    {
        "allow_once" or "allow_always" => ApprovalState.Accepted,
        "reject_once" or "reject_always" => ApprovalState.Rejected,
        _ => null
    };

    /// <summary>SicTerm's answer to a request for permission.</summary>
    private void Answered(string id, JsonElement message)
    {
        if (!Approvals.TryGetValue(id, out var approval)) return;
        var outcome = LiveJson.Property(LiveJson.Property(message, "result"), "outcome");
        // The outcome "cancelled" is how a client must answer once it cancels the turn: nobody rejected anything.
        var state = ApprovalState.Expired;
        if (LiveJson.Text(outcome, "outcome") == "selected" && LiveJson.Text(outcome, "optionId") is { } option && approval.Options is { } options && options.TryGetValue(option, out var chosen)) state = chosen;
        if (state == ApprovalState.Rejected && approval.CallId is { } rejected && _calls.TryGetValue(rejected, out var call)) call.Rejected = true;
        Settle(approval, state);
        // A later request may have the same id only once this one is done with.
        Approvals.Remove(id);
    }
}
