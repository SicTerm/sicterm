using System.Text.Json;

namespace Sic.Core.Sessions.Live;

/// <summary>Turns the records of an agent's JSONL transcript into changes, one record at a time, in order.</summary>
public interface ILiveRecordDecoder
{
    /// <summary>The conversation the record says it is of; null when it does not say.</summary>
    string? SessionIdOf(JsonElement record);

    /// <summary>Adds what <paramref name="record"/> changes, nothing for most kinds. <paramref name="offset"/>: where its line begins in the file, which tells apart records with no id.</summary>
    void Decode(JsonElement record, long offset, List<LiveChange> changes);

    /// <summary>Forgets everything read, before the transcript is read anew.</summary>
    void Reset();
}

/// <summary>
/// Claude Code's transcript. A record holds one content block of a message, and those of one message share its id and stop reason; each block is
/// kept as its own. Who a record of the user's is from is told as <see cref="Teams.TranscriptTail"/> tells it: a command, and what a hook, a task or
/// Claude Code itself put in, by the record's <c>origin</c> or <c>promptSource</c>, is shown as an activity and never as the user's words. What a
/// sub-agent wrote (<c>isSidechain</c>) or Claude Code noted for the model (<c>isMeta</c>, a compaction's summary) is not shown.
/// <para>A turn ends with the words of a message whose stop reason is <c>end_turn</c>, with an interrupt, with Claude Code's notice of a failed
/// request, or by its own note that the turn is over. Work that goes on after that, as a Stop hook may have it, is a turn of its own.</para>
/// </summary>
public sealed class ClaudeLiveDecoder : ILiveRecordDecoder
{
    private string? _turn;
    private bool _open;
    /// <summary>In the turn: whether the model has written anything, whether a tool was rejected, and the last message's stop reason.</summary>
    private bool _spoke, _rejected;
    private string? _stop, _model;
    /// <summary>Claude Code has put something in for the model to go on with, and it has not written since.</summary>
    private bool _goesOn;
    /// <summary>The message being read, how many of its blocks have come, and the message whose words ended the turn.</summary>
    private string? _message, _ending;
    private int _blocks;
    /// <summary>The calls with no result yet, the oldest first, and the most there may be.</summary>
    private readonly List<(string Id, string? Tool)> _calls = [];
    internal const int MaxCalls = 256;
    /// <summary>The turn's tokens in the messages before this one, and in this one, which each of its records gives again.</summary>
    private (long Input, long Output) _earlier, _current;

    public void Reset()
    {
        _turn = _stop = _model = _message = _ending = null;
        _open = _spoke = _rejected = _goesOn = false;
        _blocks = 0;
        _calls.Clear();
        _earlier = _current = default;
    }

    public string? SessionIdOf(JsonElement record) => LiveJson.Flag(record, "isSidechain") ? null : LiveJson.Text(record, "sessionId");

    public void Decode(JsonElement record, long offset, List<LiveChange> changes)
    {
        if (record.ValueKind != JsonValueKind.Object || LiveJson.Flag(record, "isSidechain")) return;
        var to = new Writer(changes, LiveJson.Time(record, "timestamp"));
        var key = LiveJson.Key(record, "uuid") ?? "at" + offset;
        switch (LiveJson.Text(record, "type"))
        {
            case "user": User(record, key, to); break;
            case "assistant": Assistant(record, key, offset, to); break;
            case "system": Note(record, key, to); break;
        }
    }

    private readonly record struct Writer(List<LiveChange> Changes, DateTimeOffset? At)
    {
        public void Say(string? turn, LivePayload payload) => Changes.Add(new(turn, At, payload));

        /// <summary>A block that is written whole.</summary>
        public void Whole(string? turn, string id, BlockKind kind, string text, string? call = null, bool? isError = null)
        {
            Say(turn, new BlockChanged(id, kind, BlockChange.Start, text, null, call, isError));
            Say(turn, new BlockChanged(id, kind, BlockChange.Finish, null, null, call, isError));
        }
    }

    private void Begin(string key, string? model, Writer to)
    {
        _turn = "turn:" + key;
        _open = true;
        _spoke = _rejected = _goesOn = false;
        _stop = _ending = null;
        _model = model;
        _earlier = _current = default;
        to.Say(_turn, new TurnStarted(model));
    }

    private void End(TurnOutcome outcome, string? reason, Writer to)
    {
        if (!_open) return;
        // A call with no result written has none to come, and nothing says how it went.
        foreach (var call in _calls) Unresolved(call, to);
        _calls.Clear();
        to.Say(_turn, new TurnEnded(outcome, reason, _rejected));
        _open = false;
    }

    /// <summary>Ends a call's block with nothing said of how it went.</summary>
    private void Unresolved((string Id, string? Tool) call, Writer to) => to.Say(_turn, new BlockChanged(CallBlock(call.Id), BlockKind.ToolCall, BlockChange.Finish, null, call.Tool, call.Id));

    private static string CallBlock(string id) => "call:" + id;

    private void User(JsonElement record, string key, Writer to)
    {
        var content = LiveJson.Property(LiveJson.Property(record, "message"), "content");
        var parts = LiveJson.Items(content).ToList();
        if (parts.Exists(part => LiveJson.Text(part, "type") == "tool_result"))
        {
            foreach (var part in parts) if (LiveJson.Text(part, "type") == "tool_result") Result(part, key, to);
            // An interrupt during a tool's call comes as a text beside its result.
            if (parts.Exists(part => LiveJson.Text(part, "type") == "text" && IsInterrupt(LiveJson.Text(part, "text")))) End(TurnOutcome.Interrupted, "interrupted", to);
            return;
        }
        var said = content.ValueKind == JsonValueKind.String ? LiveJson.Text(content) ?? ""
            : string.Join("\n", parts.Where(part => LiveJson.Text(part, "type") == "text").Select(part => LiveJson.Text(part, "text") ?? "").Where(text => text.Trim().Length > 0 && !Begins(text, "<system-reminder>")));
        if (said.Length == 0 && parts.Exists(part => LiveJson.Text(part, "type") is "image" or "document")) said = "[Image]";
        if (said.Trim().Length == 0) return;
        if (IsInterrupt(said)) { End(TurnOutcome.Interrupted, "interrupted", to); return; }
        if (LiveJson.Flag(record, "isMeta") || LiveJson.Flag(record, "isCompactSummary"))
        {
            // The note beside a command of the user's asks the model for nothing.
            if (!Begins(said, "<local-command-")) _goesOn = true;
            return;
        }
        if (Begins(said, "<system-reminder>")) return;
        if (Begins(said, "<local-command-") || Begins(said, "<command-name>") || Begins(said, "<command-message>") || Begins(said, "<bash-"))
        {
            // A command of the user's, its name or its words first, or what it printed. If the model is to answer, its answer begins the turn.
            to.Whole(_open ? _turn : null, key, BlockKind.Activity, said);
            return;
        }
        if (Begins(said, "<task-notification>") || Generated(record))
        {
            // A background task's, a hook's or another agent's: part of the turn under way, which goes on with it, or the start of one.
            if (_open) _goesOn = true; else Begin(key, null, to);
            to.Whole(_turn, key, BlockKind.Activity, said);
            return;
        }
        // The turn before is over, and nothing written says how.
        End(TurnOutcome.Unknown, null, to);
        Begin(key, null, to);
        to.Whole(_turn, key, BlockKind.UserText, said);
    }

    /// <summary>
    /// Whether a record in the user's place is no person's words, as <see cref="Teams.TranscriptTail.ClaudeUserSays"/> tells it: Claude Code names whose
    /// they are (<c>origin</c>), and one that names nobody may still say that it put them in itself (<c>promptSource</c>).
    /// </summary>
    private static bool Generated(JsonElement record) => LiveJson.Property(record, "origin") is { ValueKind: JsonValueKind.Object } origin
        ? LiveJson.Text(origin, "kind") != "human" : LiveJson.Text(record, "promptSource") == "system";

    private void Result(JsonElement part, string key, Writer to)
    {
        if (LiveJson.Key(part, "tool_use_id") is not { } id) return;
        var failed = LiveJson.Flag(part, "is_error");
        var text = LiveJson.Words(LiveJson.Property(part, "content"));
        if (failed && IsRejection(text)) _rejected = true;
        var call = _calls.FindIndex(open => open.Id == id);
        to.Say(_turn, new BlockChanged(CallBlock(id), BlockKind.ToolCall, BlockChange.Finish, null, call < 0 ? null : _calls[call].Tool, id, failed));
        if (call >= 0) _calls.RemoveAt(call);
        to.Whole(_turn, "result:" + id, BlockKind.ToolResult, text, id, failed);
    }

    private void Assistant(JsonElement record, string key, long offset, Writer to)
    {
        var message = LiveJson.Property(record, "message");
        if (message.ValueKind != JsonValueKind.Object) return;
        var content = LiveJson.Property(message, "content");
        if (LiveJson.Flag(record, "isApiErrorMessage"))
        {
            // Claude Code's own notice of a failed request, a usage limit among them: no reply, and the turn's end.
            if (!_open) Begin(key, null, to);
            if (LiveJson.Words(content) is { Length: > 0 } notice) to.Whole(_turn, key, BlockKind.Notice, notice, isError: true);
            End(TurnOutcome.Failed, LiveJson.Text(record, "error") ?? LiveJson.Text(record, "apiError") ?? "api_error", to);
            return;
        }
        var model = LiveJson.Name(message, "model");
        // What Claude Code writes itself in the model's place says nothing.
        if (model == "<synthetic>") return;
        var id = LiveJson.Key(message, "id");
        // The rest of the message whose words ended the turn is still that turn's.
        var late = !_open && id is not null && id == _ending;
        if (!_open && !late) Begin(key, model, to);
        else if (model is not null && model != _model) { _model = model; to.Say(_turn, new TurnStarted(model)); }
        (_spoke, _goesOn) = (true, false);
        if (id is null || id != _message)
        {
            _earlier = (_earlier.Input + _current.Input, _earlier.Output + _current.Output);
            _current = default;
            (_message, _blocks) = (id, 0);
        }
        var (words, tools, place) = (false, false, 0);
        var blocks = content.ValueKind == JsonValueKind.String ? [content] : LiveJson.Items(content);
        foreach (var block in blocks)
        {
            // One record's id with the block's place in it, or the message's with its place in that.
            var name = LiveJson.Key(record, "uuid") is { } uuid ? uuid + "#" + place : (id ?? "at" + offset) + "#" + _blocks;
            place++;
            _blocks++;
            var type = block.ValueKind == JsonValueKind.String ? "text" : LiveJson.Text(block, "type");
            switch (type)
            {
                case "text":
                    if (LiveJson.Words(block) is { Length: > 0 } text) { to.Whole(_turn, name, BlockKind.AssistantText, text); words = true; }
                    break;
                case "thinking":
                    if (LiveJson.Text(block, "thinking") is { Length: > 0 } thought) to.Whole(_turn, name, BlockKind.Thinking, thought);
                    break;
                case "tool_use" or "server_tool_use":
                    tools = true;
                    if (LiveJson.Key(block, "id") is not { } call) break;
                    var tool = LiveJson.Name(block, "name");
                    if (!_calls.Exists(open => open.Id == call))
                    {
                        // One no longer followed is told as done with, as at the turn's end. Its result, should it come, is still taken.
                        if (_calls.Count >= MaxCalls) { Unresolved(_calls[0], to); _calls.RemoveAt(0); }
                        _calls.Add((call, tool));
                    }
                    to.Say(_turn, new BlockChanged(CallBlock(call), BlockKind.ToolCall, BlockChange.Start, LiveJson.Raw(LiveJson.Property(block, "input")), tool, call));
                    break;
                case { } result when result.EndsWith("tool_result", StringComparison.Ordinal): Result(block, key, to); break;
            }
        }
        Usage(LiveJson.Property(message, "usage"), to);
        _stop = LiveJson.Text(message, "stop_reason");
        // A message that only thought so far has its words still to come.
        if (_open && !tools && (words && _stop is "end_turn" or "stop_sequence" || _stop == "refusal"))
        {
            End(Outcome(_stop), _stop, to);
            _ending = id;
        }
    }

    private void Usage(JsonElement usage, Writer to)
    {
        if (usage.ValueKind != JsonValueKind.Object) return;
        var input = (LiveJson.Whole(usage, "input_tokens") ?? 0) + (LiveJson.Whole(usage, "cache_creation_input_tokens") ?? 0) + (LiveJson.Whole(usage, "cache_read_input_tokens") ?? 0);
        var output = LiveJson.Whole(usage, "output_tokens") ?? 0;
        if ((input, output) == _current) return;
        _current = (input, output);
        to.Say(_turn, new UsageChanged(UsageScope.Turn, IsDelta: false, _earlier.Input + input, _earlier.Output + output, null, null, null, null));
        to.Say(_turn, new UsageChanged(UsageScope.ContextWindow, IsDelta: false, null, null, input + output, null, null, null));
    }

    /// <summary>What Claude Code notes beside the messages.</summary>
    private void Note(JsonElement record, string key, Writer to)
    {
        switch (LiveJson.Text(record, "subtype"))
        {
            // Of the turn before when the model has not written in this one; and the hooks' summary is no end when one of them has it go on.
            case var end when end == "turn_duration" || end == "stop_hook_summary" && !_goesOn:
                if (_open && _spoke) End(LiveJson.Flag(record, "preventedContinuation") ? TurnOutcome.Unknown : Outcome(_stop), _stop ?? end, to);
                break;
            case "compact_boundary" or "microcompact_boundary":
                to.Whole(_open ? _turn : null, key, BlockKind.Notice, LiveJson.Text(record, "content") is { Length: > 0 } said ? said : "Conversation compacted");
                break;
            case "scheduled_task_fire" when LiveJson.Text(record, "content") is { Length: > 0 } fired: to.Whole(_open ? _turn : null, key, BlockKind.Activity, fired); break;
        }
    }

    /// <summary>How a turn that is over ended, by its last message's stop reason; with none, Claude Code's note of its end is all there is.</summary>
    private static TurnOutcome Outcome(string? stop) => stop switch
    {
        null or "end_turn" or "stop_sequence" => TurnOutcome.Completed,
        "max_tokens" or "model_context_window_exceeded" => TurnOutcome.Interrupted,
        "refusal" => TurnOutcome.Failed,
        _ => TurnOutcome.Unknown
    };

    private static bool Begins(string text, string tag) => text.AsSpan().TrimStart().StartsWith(tag, StringComparison.Ordinal);

    private static bool IsInterrupt(string? text) => text?.Trim() is "[Request interrupted by user]" or "[Request interrupted by user for tool use]";

    /// <summary>What Claude Code gives the model as the result of a tool the user would not allow.</summary>
    private static bool IsRejection(string text) => Begins(text, "The user doesn't want to proceed with this tool use") || Begins(text, "The user doesn't want to take this action right now");
}
