using System.Text.Json;
using Sic.Core.Teams;

namespace Sic.Core.Sessions.Live;

/// <summary>
/// Antigravity's <c>transcript_full.jsonl</c> (read of agy 1.5 and 1.6, December 2026): a record for each step, numbered in order. What a step says of its turn is as
/// <see cref="AgyTurn"/> has it: the user's message begins one, and so does a message of the system's after a reply (a background task's, or a Stop hook's); a reply that
/// calls no tool ends it, as does a step that was canceled, or refused by the user with nothing after it.
/// <para>A call has no id: the outputs follow the step that called, one step each, in the order of its calls. Each is given an id here, by the step and its place in it. An output
/// whose call that order does not tell for certain is shown with none.</para>
/// <para>No record names the conversation. The folder the transcript is in does, and whoever opens it answers for that (<see cref="TranscriptTail.CheckAgyTranscript"/>).</para>
/// </summary>
public sealed class AgyLiveDecoder : ILiveRecordDecoder
{
    private string? _turn, _model;
    private bool _open, _rejected;
    /// <summary>The turn is over once the calls under way are settled, unless the model goes on: one of them was canceled or refused.</summary>
    private TurnOutcome? _cut;
    /// <summary>The last step's number and what kind of step it was, and what tells the steps after a return to an earlier number from those that had theirs before.</summary>
    private long? _step;
    private string _kind = "", _again = "";
    /// <summary>The calls of the last step of the model's by their place in it, as far as they are shown, and the most that are; and how often that step was written again.</summary>
    private Dictionary<int, string> _made = [];
    private int _revision;
    internal const int MaxCalls = 256;
    /// <summary>
    /// Of those the ones with no output yet, in order; the ones shown whose output cannot be told, as they follow what is no call; and how many outputs are still to come
    /// after those of the first, which are linked with none.
    /// </summary>
    private readonly Queue<string> _calls = new();
    private readonly List<string> _loose = [];
    private int _unlinked;
    /// <summary>The call answered last.</summary>
    private string? _answered;
    /// <summary>The turn's tokens in the steps before this one, and in this one.</summary>
    private (long Input, long Output) _earlier, _current;

    public void Reset()
    {
        _turn = _model = null;
        _open = _rejected = false;
        (_cut, _step, _kind, _again, _made, _revision, _unlinked, _answered) = (null, null, "", "", [], 0, 0, null);
        _calls.Clear();
        _loose.Clear();
        _earlier = _current = default;
    }

    public string? SessionIdOf(JsonElement record) => null;

    public void Decode(JsonElement record, long offset, List<LiveChange> changes)
    {
        if (LiveJson.Text(record, "source") is not { } source) return;
        var to = new RecordWriter(changes, LiveJson.Time(record, "created_at"));
        var (key, rewritten, kind) = ("at" + offset, false, "");
        if (LiveJson.Whole(record, "step_index") is { } step)
        {
            // The same step once more, with what has come of it since.
            kind = source + "/" + LiveJson.Text(record, "type");
            rewritten = step == _step && kind == _kind;
            if (step <= _step && !rewritten) _again = "@" + offset;
            _step = step;
            key = "step-" + step + _again;
        }
        _kind = kind;
        switch (source)
        {
            case "USER" or "USER_EXPLICIT": User(record, key, rewritten, to); break;
            case "SYSTEM": Note(record, key, rewritten, to); break;
            case "MODEL" when LiveJson.Text(record, "type") == "PLANNER_RESPONSE": Plans(record, key, rewritten, to); break;
            case "MODEL": Returned(record, key, rewritten, to); break;
        }
    }

    // ---- turns ----

    private void Begin(string key, string? model, RecordWriter to)
    {
        Settle(to);
        (_turn, _open, _rejected, _cut) = ("turn:" + key, true, false, null);
        // The turn is told its model anew, though it be the same as the last one's.
        _model = model;
        _earlier = _current = default;
        to.Say(_turn, new TurnStarted(model));
    }

    private void End(TurnOutcome outcome, string? reason, RecordWriter to)
    {
        if (!_open) return;
        Settle(to);
        to.Say(_turn, new TurnEnded(outcome, reason, _rejected));
        (_open, _cut) = (false, null);
    }

    /// <summary>The calls that have no output have none to come, and nothing says how they went.</summary>
    private void Settle(RecordWriter to)
    {
        foreach (var call in _calls.Concat(_loose)) Unresolved(call, to);
        _calls.Clear();
        _loose.Clear();
        _unlinked = 0;
    }

    private void Unresolved(string call, RecordWriter to) => to.Say(_turn, new BlockChanged(CallBlock(call), BlockKind.ToolCall, BlockChange.Finish, null, null, call));

    // ---- steps ----

    private static string CallBlock(string id) => "call:" + id;

    /// <summary>A step's text: whole, or with more to come while it runs. A step written again gives all of it anew.</summary>
    private void Put(string id, BlockKind kind, string text, bool rewritten, RecordWriter to, bool runs = false, string? call = null, bool? isError = null)
    {
        to.Say(_turn, new BlockChanged(id, kind, rewritten ? BlockChange.Replace : BlockChange.Start, text, null, call, isError));
        if (!runs) to.Say(_turn, new BlockChanged(id, kind, BlockChange.Finish, null, null, call, isError));
    }

    private void User(JsonElement record, string key, bool rewritten, RecordWriter to)
    {
        if (!rewritten)
        {
            // The turn before is over, and nothing written says how, but for one that was cut off.
            End(_cut ?? TurnOutcome.Unknown, null, to);
            Begin(key, null, to);
        }
        // Beside the request stands what agy adds for the model.
        var said = AgyHistoryReader.Request(LiveJson.Text(record, "content") ?? "");
        if (said.Length == 0 && LiveJson.Items(LiveJson.Property(record, "media")).Any()) said = "[Image]";
        if (said.Length > 0) Put(key, BlockKind.UserText, said, rewritten, to);
    }

    private void Note(JsonElement record, string key, bool rewritten, RecordWriter to)
    {
        var said = LiveJson.Text(record, "content") ?? "";
        switch (LiveJson.Text(record, "type"))
        {
            // A summary for the model of what is shown above.
            case "CHECKPOINT": Put(key, BlockKind.Notice, "The conversation was compacted.", rewritten, to); break;
            case "ERROR_MESSAGE":
                if (said.Length > 0) Put(key, BlockKind.Notice, said, rewritten, to, isError: true);
                break;
            default:
                if (!_open && !rewritten) Begin(key, null, to);
                if (Message(said) is { Length: > 0 } message) Put(key, BlockKind.Activity, message, rewritten, to);
                break;
        }
    }

    private void Plans(JsonElement record, string key, bool rewritten, RecordWriter to)
    {
        var (status, model) = (LiveJson.Text(record, "status"), LiveJson.Name(record, "model"));
        if (!_open && !rewritten) Begin(key, model, to);
        else if (_open && model is not null && model != _model) to.Say(_turn, new TurnStarted(model));
        _model = model ?? _model;
        // The model goes on, whatever became of the calls before.
        if (!rewritten) { Settle(to); _cut = null; }
        var runs = status == "RUNNING";
        if (LiveJson.Text(record, "thinking") is { Length: > 0 } thought) Put(key + "#thinking", BlockKind.Thinking, thought, rewritten, to, runs);
        if (LiveJson.Text(record, "content") is { Length: > 0 } words) Put(key + "#text", BlockKind.AssistantText, words, rewritten, to, runs);
        var calls = Called(LiveJson.Property(record, "tool_calls"), key, rewritten, to);
        Used(record, rewritten, to);
        switch (status)
        {
            case "CANCELED": End(TurnOutcome.Cancelled, status, to); break;
            case "ERROR":
                if (LiveJson.Text(record, "error") is { Length: > 0 } error) Put(key + "#error", BlockKind.Notice, error, rewritten, to, isError: true);
                End(TurnOutcome.Failed, status, to);
                break;
            default:
                if (!runs && calls == 0) End(TurnOutcome.Completed, status, to);
                break;
        }
    }

    /// <summary>
    /// The calls of a step, and how many there are. Those past <see cref="MaxCalls"/> are only counted, so that an output after those of the others is taken for none of them.
    /// A step written again gives each of them anew, what it asks for too, and none is answered before the next step. One that is gone from it is done with, and a call that
    /// stands in its place later is another.
    /// </summary>
    private int Called(JsonElement list, string key, bool rewritten, RecordWriter to)
    {
        var before = rewritten ? _made : [];
        _revision = rewritten ? _revision + 1 : 0;
        _made = [];
        _calls.Clear();
        _loose.Clear();
        var count = list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : 0;
        if (count > 0)
        {
            var (place, certain) = (0, true);
            foreach (var call in list.EnumerateArray().Take(MaxCalls))
            {
                var at = place++;
                // What names no tool is no call. Whether an output comes for it is not known, so the order says nothing of those after it.
                if (LiveJson.Name(call, "name") is not { } tool || string.IsNullOrWhiteSpace(tool)) { certain = false; continue; }
                var known = before.Remove(at, out var id);
                id ??= key + "#" + at + (_revision > 0 ? "~" + _revision : "");
                _made.Add(at, id);
                if (certain) _calls.Enqueue(id); else _loose.Add(id);
                to.Say(_turn, new BlockChanged(CallBlock(id), BlockKind.ToolCall, known ? BlockChange.Replace : BlockChange.Start, LiveJson.Raw(LiveJson.Property(call, "args")) ?? "", tool, id));
            }
            if (count > _made.Count) Put(key + "#more", BlockKind.Notice, $"Calls of this step that are not shown: {count - _made.Count}.", rewritten, to);
        }
        _unlinked = count - _calls.Count;
        foreach (var gone in before.Values) Unresolved(gone, to);
        return count;
    }

    /// <summary>The output of a call. One that runs on in the background is answered at once, and told of by the system once it ends.</summary>
    private void Returned(JsonElement record, string key, bool rewritten, RecordWriter to)
    {
        // Of a call before what is read, there is only the output.
        if (!rewritten && !_calls.TryDequeue(out _answered) && _unlinked > 0) _unlinked--;
        var (status, content, error) = (LiveJson.Text(record, "status"), LiveJson.Text(record, "content") ?? "", LiveJson.Text(record, "error"));
        bool? failed = status switch
        {
            "ERROR" or "INVALID" or "CANCELED" => true,
            "DONE" => LiveJson.Whole(record, "exit_code") is not (null or 0),
            _ => null
        };
        if (_answered is { } call) to.Say(_turn, new BlockChanged(CallBlock(call), BlockKind.ToolCall, BlockChange.Finish, null, null, call, failed));
        if ((Output(content) is { Length: > 0 } output ? output : error) is { Length: > 0 } text) Put(key, BlockKind.ToolResult, text, rewritten, to, call: _answered, isError: failed);
        if (status == "ERROR" && AgyTurn.Refused(content)) (_rejected, _cut) = (true, _cut ?? TurnOutcome.Interrupted);
        else if (status == "CANCELED") _cut = TurnOutcome.Cancelled;
        if (_cut is { } cut && _calls.Count == 0 && _unlinked == 0) End(cut, status, to);
    }

    /// <summary>agy counts what it read from the cache apart from the input.</summary>
    private void Used(JsonElement record, bool rewritten, RecordWriter to)
    {
        if (LiveJson.Whole(record, "input_tokens") is not { } fresh || LiveJson.Whole(record, "output_tokens") is not { } output) return;
        var input = fresh + (LiveJson.Whole(record, "cache_read_tokens") ?? 0);
        if (!rewritten) _earlier = (_earlier.Input + _current.Input, _earlier.Output + _current.Output);
        _current = (input, output);
        to.Say(_turn, new UsageChanged(UsageScope.Turn, IsDelta: false, _earlier.Input + input, _earlier.Output + output, null, null, null, null));
        to.Say(_turn, new UsageChanged(UsageScope.ContextWindow, IsDelta: false, null, null, input + output, null, null, null));
    }

    // ---- texts ----

    /// <summary>A system message without the frame agy puts around it for the model.</summary>
    private static string Message(string content)
    {
        const string Open = "<SYSTEM_MESSAGE>\n", Close = "</SYSTEM_MESSAGE>";
        var (from, to) = (content.IndexOf(Open, StringComparison.Ordinal), content.LastIndexOf(Close, StringComparison.Ordinal));
        return (from >= 0 && to >= from + Open.Length ? content[(from + Open.Length)..to] : content).Trim();
    }

    private static readonly string[] Headers = ["Created At:", "Completed At:", "Duration:"];

    /// <summary>An output without the lines agy begins it with, which say when it was made.</summary>
    private static string Output(string content)
    {
        var rest = content.AsSpan();
        foreach (var header in Headers)
        {
            if (!rest.StartsWith(header, StringComparison.Ordinal)) continue;
            var end = rest.IndexOf('\n');
            rest = end < 0 ? [] : rest[(end + 1)..];
        }
        return rest.Length == content.Length ? content : rest.Trim("\r\n").ToString();
    }
}
