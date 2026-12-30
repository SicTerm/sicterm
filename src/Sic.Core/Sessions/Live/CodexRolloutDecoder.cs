using System.Text.Json;
using Sic.Core.Teams;

namespace Sic.Core.Sessions.Live;

/// <summary>
/// Codex's rollout, the file it keeps a session in (read of 0.172 to 0.180, December 2026); what its App Server sends is <see cref="CodexLiveNormalizer"/>'s. A rollout
/// says most things twice: as what went to and from the model (<c>response_item</c>), and as what happened (<c>event_msg</c>). Here:
/// <list type="bullet">
/// <item>The user's words are the events' alone, as <see cref="TranscriptTail"/> has it: in the user's place the model is also given what Codex itself puts in. A wake of SicTerm's (<see cref="CodexWake"/>) is an activity.</item>
/// <item>The agent's words and thoughts are taken from whichever comes first, by the id both give them.</item>
/// <item>A tool is what the model called, linked with its output by the call's id. What Codex ran for a call under way, as each command of a script is, is in that call's
/// output, and shown by itself only when it was run for none.</item>
/// </list>
/// A turn begins with <c>task_started</c>, or for a reading begun in the middle with the first record of it, and ends with <c>task_complete</c> or <c>turn_aborted</c>.
/// <para>The session is named by <c>session_meta</c>, the first record, and since by the thread that most events name.</para>
/// </summary>
public sealed class CodexRolloutDecoder : ILiveRecordDecoder
{
    /// <summary>The turn under way or the last one, whether it is under way, and the one before it, of which something may still come.</summary>
    private string? _turn, _before;
    private bool _open;
    /// <summary>In the turn: whether the agent has said anything, and whether something it wanted to run was declined.</summary>
    private bool _spoke, _rejected;
    private string? _model;
    /// <summary>
    /// What the user said in the turn that only one of the two kinds of record has told so far, an item or a <c>user_message</c>: the other kind may follow, at once or after
    /// more has come. And the last of it while nothing else has, for a kind that tells it twice in a row with no id.
    /// </summary>
    private readonly List<(ulong Mark, bool Item)> _asked = [];
    private (ulong Mark, bool Item)? _repeated;
    internal const int MaxAsked = 64;
    /// <summary>The newest items of the user's, by their ids, those among them that only told again what a <c>user_message</c> had: one that comes once more is no new request.</summary>
    private readonly Queue<string> _userItems = new();
    /// <summary>The last error, and whether the last thing told was a compaction, while nothing else has come: each may be told twice in a row.</summary>
    private string? _error;
    private bool _compacted;
    /// <summary>The last words of the agent's, by which a message with no id is known again.</summary>
    private ulong _said;
    /// <summary>The newest blocks given, by their ids, and the most that are kept. The two records of one stand close together.</summary>
    private readonly Queue<string> _given = new();
    internal const int MaxGiven = 256;
    /// <summary>The calls with no output yet, the oldest first, with whether what ran for each failed, and the most there may be.</summary>
    private readonly List<(string Id, string? Tool, bool? Failed)> _calls = [];
    internal const int MaxCalls = 256;

    public void Reset()
    {
        _turn = _before = _model = _error = null;
        _open = _spoke = _rejected = _compacted = false;
        _said = 0;
        _repeated = null;
        _asked.Clear();
        _userItems.Clear();
        _given.Clear();
        _calls.Clear();
    }

    public string? SessionIdOf(JsonElement record)
    {
        var payload = LiveJson.Property(record, "payload");
        return LiveJson.Text(record, "type") switch
        {
            "session_meta" => LiveJson.Text(payload, "id") ?? LiveJson.Text(payload, "session_id"),
            "event_msg" or "token_usage_record" => LiveJson.Text(payload, "thread_id"),
            _ => null
        };
    }

    public void Decode(JsonElement record, long offset, List<LiveChange> changes)
    {
        var payload = LiveJson.Property(record, "payload");
        if (payload.ValueKind != JsonValueKind.Object) return;
        var to = new RecordWriter(changes, LiveJson.Time(record, "timestamp"));
        var place = "at" + offset;
        switch (LiveJson.Text(record, "type"))
        {
            case "event_msg": Event(payload, place, to); break;
            case "response_item": Response(payload, place, to); break;
            case "turn_context":
                Enter(TurnOf(payload), to);
                Model(LiveJson.Name(payload, "model"), to);
                break;
            case "token_usage_record": Used(payload, to); break;
            case "compacted": Compacted(_turn, place, to); break;
        }
    }

    /// <summary>What an event says stands in the user's place, a wake too: <c>user_message</c>, or since 0.179 an item of its own. Null for another event.</summary>
    private static string? InUsersPlace(JsonElement payload)
    {
        const string Image = "[Image]";
        switch (LiveJson.Text(payload, "type"))
        {
            case "user_message":
                return LiveJson.Text(payload, "message") is { Length: > 0 } said ? said
                    : LiveJson.Items(LiveJson.Property(payload, "images")).Any() || LiveJson.Items(LiveJson.Property(payload, "local_images")).Any() ? Image : "";
            case "item_completed" when LiveJson.Property(payload, "item") is var item && LiveJson.Text(item, "type") == "UserMessage":
                var parts = LiveJson.Items(LiveJson.Property(item, "content")).ToList();
                var words = string.Join("\n", parts.Where(part => LiveJson.Text(part, "type") == "text").Select(part => LiveJson.Text(part, "text") ?? ""));
                return words.Length == 0 && parts.Exists(part => LiveJson.Text(part, "type")?.Contains("image", StringComparison.OrdinalIgnoreCase) == true) ? Image : words;
            default: return null;
        }
    }

    // ---- turns ----

    private static string? TurnOf(JsonElement payload) =>
        LiveJson.Key(payload, "turn_id") ?? LiveJson.Key(LiveJson.Property(payload, "internal_chat_message_metadata_passthrough"), "turn_id");

    private void Begin(string turn, RecordWriter to)
    {
        // Codex runs one turn at a time: the end of the one before was not written, or not read.
        End(TurnOutcome.Unknown, null, to);
        (_before, _turn, _open) = (_turn, turn, true);
        (_spoke, _rejected, _compacted, _repeated, _error, _said) = (false, false, false, null, null, 0);
        to.Say(turn, new TurnStarted(_model));
    }

    /// <summary>The turn something is of. One whose beginning was not read begins with it, but not one that is over already, of which this comes late.</summary>
    private string? Enter(string? named, RecordWriter to)
    {
        if (named is null) return _turn;
        if (named != _turn && named != _before) Begin(named, to);
        return named;
    }

    private void End(TurnOutcome outcome, string? reason, RecordWriter to)
    {
        if (!_open) return;
        // A call with no output written has none to come, and nothing says how it went.
        foreach (var call in _calls) Unresolved(call.Id, call.Tool, to);
        _calls.Clear();
        _asked.Clear();
        to.Say(_turn, new TurnEnded(outcome, reason, _rejected));
        _open = false;
    }

    private void Unresolved(string call, string? tool, RecordWriter to) => to.Say(_turn, new BlockChanged(CallBlock(call), BlockKind.ToolCall, BlockChange.Finish, null, tool, call));

    private void Model(string? model, RecordWriter to)
    {
        if (model is null || model == _model) return;
        _model = model;
        if (_open) to.Say(_turn, new TurnStarted(model));
    }

    private void Completed(JsonElement payload, string place, RecordWriter to)
    {
        // Not the end of another turn than the one under way, nor of one that was cut off.
        var turn = LiveJson.Key(payload, "turn_id") ?? _turn;
        if (_turn is not null && (turn != _turn || !_open)) return;
        Enter(turn ?? place, to);
        var error = LiveJson.Property(payload, "error");
        if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            Failure(LiveJson.Text(error, "message") ?? LiveJson.Text(error), place, to);
            End(TurnOutcome.Failed, CodexLiveNormalizer.Kind(LiveJson.Property(error, "codex_error_info")) ?? "error", to);
            return;
        }
        // Its last words are given again with the end: they are news only where they were not read before.
        if (!_spoke && LiveJson.Text(payload, "last_agent_message") is { Length: > 0 } last) Show("last:" + place, BlockKind.AssistantText, last, _turn, to);
        End(TurnOutcome.Completed, null, to);
    }

    // ---- what happened ----

    private void Event(JsonElement payload, string place, RecordWriter to)
    {
        switch (LiveJson.Text(payload, "type"))
        {
            case "task_started":
                if ((LiveJson.Key(payload, "turn_id") ?? place) is var turn && !(_open && turn == _turn)) Begin(turn, to);
                break;
            case "task_complete": Completed(payload, place, to); break;
            case "turn_aborted":
                if ((LiveJson.Key(payload, "turn_id") ?? _turn) is { } cut && (_turn is null || cut == _turn))
                {
                    Enter(cut, to);
                    End(TurnOutcome.Interrupted, LiveJson.Text(payload, "reason") ?? "aborted", to);
                }
                break;
            case "user_message": User(payload, null, place, to); break;
            case "item_completed": Item(payload, LiveJson.Property(payload, "item"), place, to); break;
            // Not the turn's end, which task_complete alone tells.
            case "error": Failure(LiveJson.Text(payload, "message"), place, to); break;
            case "context_compacted": Compacted(_turn, place, to); break;
            case "thread_rolled_back":
                // What was shown of them stands above, as in the terminal's own scrollback.
                Show("note:" + place, BlockKind.Notice, LiveJson.Whole(payload, "num_turns") is > 1 and var turns ? $"The last {turns} turns were taken back." : "The last turn was taken back.", _open ? _turn : null, to);
                break;
            case "token_count":
                var info = LiveJson.Property(payload, "info");
                var (used, limit) = (LiveJson.Whole(LiveJson.Property(info, "last_token_usage"), "total_tokens"), LiveJson.Whole(info, "model_context_window"));
                if (used is not null || limit is not null) to.Say(_turn, new UsageChanged(UsageScope.ContextWindow, IsDelta: false, null, null, used, limit, null, null));
                break;
        }
    }

    /// <summary>What a turn used so far, its input with what came from the cache. The account's plan, which some events give too, is not told: in a session read again it would be of another day.</summary>
    private void Used(JsonElement payload, RecordWriter to)
    {
        var usage = LiveJson.Property(payload, "turn_token_usage");
        if (LiveJson.Whole(usage, "input_tokens") is not { } input || LiveJson.Whole(usage, "output_tokens") is not { } output) return;
        to.Say(LiveJson.Key(payload, "turn_id") ?? _turn, new UsageChanged(UsageScope.Turn, IsDelta: false, input, output, null, null, null, null));
    }

    private void User(JsonElement payload, string? id, string place, RecordWriter to)
    {
        if (InUsersPlace(payload) is not { } said || said.Trim().Length == 0) return;
        // Before all else: an item that is replayed stands for no other request, and begins no turn.
        if (id is not null)
        {
            if (_userItems.Contains(id)) return;
            if (_userItems.Count >= MaxGiven) _userItems.Dequeue();
            _userItems.Enqueue(id);
        }
        var turn = Enter(TurnOf(payload), to);
        var asked = (Mark: LiveBounds.MarkOf(said), Item: LiveJson.Text(payload, "type") == "item_completed");
        // Told by the other kind of record before, or again by the same: the first stands, with its time.
        if (_asked.FindIndex(other => other.Mark == asked.Mark && other.Item != asked.Item) is >= 0 and var told) { _asked.RemoveAt(told); return; }
        if (id is null && _repeated == asked) return;
        // Within a turn it is the user steering it, or answering Codex: no turn of its own.
        if (!Show(id is null ? place : "item:" + id, CodexWake.IdOf(said) is null ? BlockKind.UserText : BlockKind.Activity, said, turn, to)) return;
        if (_asked.Count >= MaxAsked) _asked.RemoveAt(0);
        _asked.Add(asked);
        _repeated = asked;
    }

    private void Item(JsonElement payload, JsonElement item, string place, RecordWriter to)
    {
        var id = LiveJson.Key(item, "id");
        switch (LiveJson.Text(item, "type"))
        {
            case null: break;
            case "UserMessage": User(payload, id, place, to); break;
            case "AgentMessage": Says(id, LiveJson.Words(LiveJson.Property(item, "content")), TurnOf(payload), place, to); break;
            case "Reasoning": Thinks(id, item, "summary_text", "raw_content", TurnOf(payload), place, to); break;
            case "Plan":
                if (LiveJson.Text(item, "text") is { Length: > 0 } plan) Show(id is null ? place : "item:" + id, BlockKind.Activity, plan, Enter(TurnOf(payload), to), to);
                break;
            case "ContextCompaction": Compacted(TurnOf(payload) ?? _turn, place, to); break;
            // It may end after its turn has, and begins none.
            case { } type: Ran(type, item, id ?? place, TurnOf(payload) ?? _turn, to); break;
        }
    }

    /// <summary>Something Codex ran, once it is done.</summary>
    private void Ran(string type, JsonElement item, string id, string? turn, RecordWriter to)
    {
        var status = LiveJson.Text(item, "status");
        if (status == "declined" && turn == _turn) _rejected = true;
        var failed = Failed(item, status);
        var call = _calls.FindIndex(open => open.Id == id);
        // For the call itself: its output is still to come, and does not say how it went.
        if (call >= 0) { _calls[call] = _calls[call] with { Failed = failed }; return; }
        if (_calls.Count > 0 || _given.Contains(CallBlock(id)) || Described(type, item) is not { } what) return;
        Give(CallBlock(id));
        to.Whole(turn, CallBlock(id), BlockKind.ToolCall, what.Asked, what.Tool, id, failed);
        if (what.Result is { Length: > 0 }) to.Whole(turn, ResultBlock(id), BlockKind.ToolResult, what.Result, null, id, failed);
    }

    private static (string Tool, string Asked, string? Result)? Described(string type, JsonElement item)
    {
        string Field(string name) => LiveJson.Text(item, name) ?? "";
        static string Lines(IEnumerable<string?> lines) => string.Join("\n", lines.Where(line => line is { Length: > 0 }));
        switch (type)
        {
            case "CommandExecution":
                return ("command", string.Join(" ", LiveJson.Items(LiveJson.Property(item, "command")).Select(LiveJson.Text)), Field("aggregated_output"));
            case "McpToolCall":
                var error = LiveJson.Property(item, "error");
                return (Field("server") + "/" + Field("tool"), LiveJson.Raw(LiveJson.Property(item, "arguments")) ?? "",
                    LiveJson.Text(error, "message") ?? LiveJson.Text(error) ?? LiveJson.Words(LiveJson.Property(LiveJson.Property(item, "result"), "content")));
            case "FileChange":
                var changes = LiveJson.Property(item, "changes") is { ValueKind: JsonValueKind.Object } files ? files.EnumerateObject().ToList() : [];
                return ("file change", Lines(changes.Select(change => change.Name)), Lines(changes.Select(change => LiveJson.Text(change.Value, "unified_diff"))));
            case "ImageView": return ("view image", Field("path"), null);
            case "WebSearch" or "Extension":
                return (LiveJson.Name(item, "kind") ?? "web.search", Field("query"),
                    Lines(LiveJson.Items(LiveJson.Property(item, "results")).Select(result => string.Join(" ", new[] { LiveJson.Text(result, "title"), LiveJson.Text(result, "url") }.Where(part => part is { Length: > 0 })))));
            default: return null;
        }
    }

    /// <summary>Whether what ran failed, by its own status and exit code; null when it has neither.</summary>
    private static bool? Failed(JsonElement item, string? status) => status switch
    {
        "failed" or "declined" => true,
        "completed" => LiveJson.Whole(item, "exit_code") is not (null or 0) || LiveJson.Flag(LiveJson.Property(item, "result"), "isError"),
        _ => null
    };

    // ---- what went to and from the model ----

    private void Response(JsonElement payload, string place, RecordWriter to)
    {
        var id = LiveJson.Key(payload, "id");
        switch (LiveJson.Text(payload, "type"))
        {
            // Of the user's and the developer's, most is Codex's own.
            case "message":
                if (LiveJson.Text(payload, "role") == "assistant") Says(id, LiveJson.Words(LiveJson.Property(payload, "content")), TurnOf(payload), place, to);
                break;
            case "reasoning": Thinks(id, payload, "summary", "content", TurnOf(payload), place, to); break;
            case { } call when call.EndsWith("_call", StringComparison.Ordinal): Called(call, payload, id, place, to); break;
            case { } output when output.EndsWith("_output", StringComparison.Ordinal): Returned(payload, to); break;
        }
    }

    private void Says(string? id, string words, string? named, string place, RecordWriter to)
    {
        if (words.Trim().Length == 0) return;
        var turn = Enter(named, to);
        var mark = LiveBounds.MarkOf(words);
        if (id is null && mark == _said) return;
        if (!Show(id is null ? place : "item:" + id, BlockKind.AssistantText, words, turn, to)) return;
        _said = mark;
        if (turn == _turn) _spoke = true;
    }

    /// <summary>Codex mostly keeps its thoughts encrypted, and then there is nothing to show.</summary>
    private void Thinks(string? id, JsonElement from, string summary, string raw, string? named, string place, RecordWriter to)
    {
        string Listed(string name) => string.Join("\n\n", LiveJson.Items(LiveJson.Property(from, name)).Select(LiveJson.Words).Where(text => text.Length > 0));
        var thought = Listed(summary) is { Length: > 0 } summed ? summed : Listed(raw);
        if (thought.Length > 0) Show(id is null ? place : "item:" + id, BlockKind.Thinking, thought, Enter(named, to), to);
    }

    private void Called(string type, JsonElement payload, string? id, string place, RecordWriter to)
    {
        var turn = Enter(TurnOf(payload), to);
        var call = LiveJson.Key(payload, "call_id");
        var key = call ?? id ?? place;
        if (_given.Contains(CallBlock(key))) return;
        Give(CallBlock(key));
        var tool = LiveJson.Name(payload, "name") ?? type[..^"_call".Length];
        if (LiveJson.Name(payload, "namespace") is { Length: > 0 } space) tool = LiveBounds.Cut(space + "/" + tool, LiveBounds.NameLimit);
        var (arguments, action) = (LiveJson.Property(payload, "arguments"), LiveJson.Property(payload, "action"));
        var asked = LiveJson.Text(payload, "input") ?? LiveJson.Text(arguments) ?? LiveJson.Raw(arguments) ?? LiveJson.Text(action, "query")
            ?? (LiveJson.Items(LiveJson.Property(action, "command")).ToList() is { Count: > 0 } command ? string.Join(" ", command.Select(LiveJson.Text)) : LiveJson.Raw(action)) ?? "";
        // With no call id there is no output to wait for: the model's host ran it.
        if (call is null) { to.Whole(turn, CallBlock(key), BlockKind.ToolCall, asked, tool, key); return; }
        // One no longer followed is told as done with, as at the turn's end. Its output, should it come, is still taken.
        if (_calls.Count >= MaxCalls) { Unresolved(_calls[0].Id, _calls[0].Tool, to); _calls.RemoveAt(0); }
        _calls.Add((call, tool, null));
        to.Say(turn, new BlockChanged(CallBlock(call), BlockKind.ToolCall, BlockChange.Start, asked, tool, call));
    }

    private void Returned(JsonElement payload, RecordWriter to)
    {
        if (LiveJson.Key(payload, "call_id") is not { } id) return;
        var turn = Enter(TurnOf(payload), to);
        var output = LiveJson.Property(payload, "output");
        var words = LiveJson.Words(output) is { Length: > 0 } said ? said : LiveJson.Words(LiveJson.Property(output, "content"));
        var at = _calls.FindIndex(open => open.Id == id);
        var (tool, failed) = at < 0 ? default : (_calls[at].Tool, _calls[at].Failed);
        if (at >= 0) _calls.RemoveAt(at);
        // A script says itself how it went. One that runs on has not said yet.
        if (tool == "exec") failed ??= words.StartsWith("Script failed", StringComparison.Ordinal) ? true : words.StartsWith("Script completed", StringComparison.Ordinal) ? false : null;
        to.Say(turn, new BlockChanged(CallBlock(id), BlockKind.ToolCall, BlockChange.Finish, null, tool, id, failed));
        if (words.Length > 0) to.Whole(turn, ResultBlock(id), BlockKind.ToolResult, words, null, id, failed);
        Give(ResultBlock(id));
    }

    // ---- blocks ----

    private static string CallBlock(string id) => "call:" + id;
    private static string ResultBlock(string id) => "result:" + id;

    /// <summary>Shows a block that is written whole, unless it was just shown by the other record of it.</summary>
    private bool Show(string id, BlockKind kind, string text, string? turn, RecordWriter to, bool? isError = null)
    {
        if (_given.Contains(id)) return false;
        Give(id);
        to.Whole(turn, id, kind, text, isError: isError);
        return true;
    }

    private void Give(string id)
    {
        (_repeated, _error, _compacted) = (null, null, false);
        if (_given.Count >= MaxGiven) _given.Dequeue();
        _given.Enqueue(id);
    }

    /// <summary>An error is told as it happens, and may be told again by the end of the turn.</summary>
    private void Failure(string? message, string place, RecordWriter to)
    {
        if (message is not { Length: > 0 } || message == _error) return;
        Show("error:" + place, BlockKind.Notice, message, _turn, to, isError: true);
        _error = message;
    }

    /// <summary>A compaction leaves two records, with none between them that shows anything.</summary>
    private void Compacted(string? turn, string place, RecordWriter to)
    {
        if (_compacted) return;
        Show("compacted:" + place, BlockKind.Notice, "The conversation was compacted.", turn, to);
        _compacted = true;
    }
}
