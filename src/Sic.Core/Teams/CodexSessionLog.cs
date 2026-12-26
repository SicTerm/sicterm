using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sic.Core.Agents;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>A turn as Codex records it.</summary>
/// <param name="Trigger">What began it, in Codex's word: "user" for a message typed there, or "queue" for one from its queue. Null for a turn without a message, as /compact, /review and a
/// command after ! begin one (Codex 0.180.0), and from a Codex that does not say.</param>
/// <param name="EndedAt">Null while it goes on.</param>
/// <param name="Aborted">It was cut off, as by Esc.</param>
/// <param name="Fault">Why it failed, as a <see cref="WakeReason"/>; null when it did not.</param>
public sealed record CodexTurn(string? Id, string? Trigger, DateTimeOffset StartedAt, DateTimeOffset? EndedAt = null, bool Aborted = false, string? Fault = null);

/// <summary>
/// What one Codex session file says that a wake rests on: whose session it is, its turns, and the wakes it took. Reads only what was added since the last look, and
/// nothing of a message but whether it is a wake of SicTerm's. Not thread-safe.
/// </summary>
public sealed partial class CodexSessionLog(string path)
{
    private readonly List<(long Ordinal, DateTimeOffset At, string? Mark)> _marks = [];
    private readonly Dictionary<string, DateTimeOffset> _wakes = new(StringComparer.Ordinal);
    private long _read, _lines;
    private DateTimeOffset _last;
    private DateTime _created;

    public string Path { get; } = path;
    public string? SessionId { get; private set; }
    /// <summary>The session is one a person talks to, not one Codex began for an agent of its own.</summary>
    public bool Own { get; private set; }
    public DateTimeOffset StartedAt { get; private set; }
    /// <summary>The session this one was forked from, and the place in it before which its records are this one's too.</summary>
    public (string Session, long Before)? ForkedFrom { get; private set; }
    /// <summary>The file holds more than one session's records, or does not begin with a session's: it proves nothing.</summary>
    public bool Unclear { get; private set; }
    public CodexTurn? LastTurn { get; private set; }
    /// <summary>The newest turn that a message typed in Codex began. One that came from the queue is not the user's.</summary>
    public CodexTurn? UserTurn { get; private set; }
    /// <summary>
    /// When a turn was stopped, as by Esc or with Codex itself, with no message typed since: only that ends it, or the user's click on Resume lead, not a turn that begins by itself or
    /// without a message. Null when none was.
    /// </summary>
    public DateTimeOffset? StoppedAt { get; private set; }
    /// <summary>When the user last began a turn, by a message typed or by the click on Resume lead. Null when they did not.</summary>
    public DateTimeOffset? WroteAt { get; private set; }
    /// <summary>It was stopped by Esc: Codex 0.180.0 then takes nothing from the session's queue until a message is typed, started again or not. One cut off as Codex ended does not have it do so.</summary>
    public bool QueueHeld { get; private set; }
    /// <summary>
    /// The time of the last record before one that could not be read, as when Codex was cut off while it wrote. That one may have been a turn's beginning or its end, by Esc too, so what
    /// the session does is not known until a turn since then is seen to end, or a message typed. Null when that is so, and when every record could be read.
    /// </summary>
    public DateTimeOffset? DoubtAt { get; private set; }
    /// <summary>A record since the last launch mark could not be read, and may have been a newer one.</summary>
    public bool MarkInDoubt { get; private set; }
    /// <summary>The Codex that wrote this says what begins a turn.</summary>
    public bool Tells { get; private set; }
    /// <summary>When a launch mark was last recorded in this file itself; null when none was.</summary>
    public DateTimeOffset? MarkedAt => _marks.Count > 0 ? _marks[^1].At : null;

    /// <summary>When Codex took the wake <paramref name="id"/>: a turn its queue began, with exactly that wake as its message. Null when it did not yet.</summary>
    public DateTimeOffset? TookWake(string id) => _wakes.TryGetValue(id, out var at) ? at : null;

    /// <summary>
    /// The mark of the SicTerm launch this session last ran in (<see cref="TeamSkill.NewMark"/>), by the tools Codex records: all of them as a session begins, then only what
    /// changed. A fork records none until something does, so its origin's stands for it. Null when it last ran without SicTerm's tools, or that is not known.
    /// </summary>
    /// <param name="origin">The log of a session, for a fork; null when it is not there.</param>
    public string? Mark(Func<string, CodexSessionLog?> origin) => MarkBefore(long.MaxValue, origin, 0);

    private string? MarkBefore(long before, Func<string, CodexSessionLog?> origin, int depth)
    {
        if (Unclear) return null;
        for (var index = _marks.Count - 1; index >= 0; index--) if (_marks[index].Ordinal < before) return _marks[index].Mark;
        return ForkedFrom is { } from && depth < 16 ? origin(from.Session)?.MarkBefore(Math.Min(from.Before, before), origin, depth + 1) : null;
    }

    /// <summary>Takes in what was written since the last look. False when the file cannot be read now; what is known then stands as it was.</summary>
    public bool Read()
    {
        try
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            var created = File.GetCreationTimeUtc(Path);
            // Another file in its place, or one cut short: read anew.
            if (stream.Length < _read || _created != default && created != _created) Reset();
            _created = created;
            if (stream.Length == _read) return true;
            stream.Position = _read;
            var (line, buffer) = (new MemoryStream(), new byte[1 << 16]);
            for (int count; (count = stream.Read(buffer)) > 0;)
            {
                var from = 0;
                for (int end; (end = Array.IndexOf(buffer, (byte)'\n', from, count - from)) >= 0; from = end + 1)
                {
                    line.Write(buffer, from, end - from);
                    // A record still being written has no end, and is read whole the next time.
                    _read += line.Length + 1;
                    Take(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length));
                    line.SetLength(0);
                }
                line.Write(buffer, from, count - from);
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private void Reset()
    {
        (_read, _lines) = (0, 0);
        _marks.Clear();
        _wakes.Clear();
        (SessionId, Own, StartedAt, ForkedFrom, Unclear, LastTurn, UserTurn, StoppedAt, Tells) = (null, false, default, null, false, null, null, null, false);
        (_last, DoubtAt, MarkInDoubt, QueueHeld, WroteAt) = (default, null, false, false, null);
    }

    private static readonly string[] Wanted = ["\"session_meta\"", "\"world_state\"", "\"task_started\"", "\"task_complete\"", "\"turn_aborted\"", "\"UserMessage\"", "\"user_message\""];

    /// <summary>What a record begins with. Inside another it would have its quotes escaped, so there it is the next one, written after one that was cut off.</summary>
    private const string Head = "{\"timestamp\":";

    private void Take(string line)
    {
        var place = _lines++;
        line = line.TrimEnd('\r');
        if (line.Length == 0) return;
        var next = line.LastIndexOf(Head, StringComparison.Ordinal);
        // Most of a session is replies and tools' output: only a record that may be one of these is parsed, and one that was cut off and may have been one.
        if (line[0] == '{' && line[^1] == '}' && next <= 0 && !Wanted.Any(word => line.Contains(word, StringComparison.Ordinal))) return;
        if (Record(line, place)) return;
        // Nothing before the session's own first record is of use.
        if (SessionId is null) { Unclear = true; return; }
        DoubtAt ??= _last;
        MarkInDoubt = true;
        if (next > 0) Record(line[next..], place);
    }

    /// <summary>Takes in one record; false when it cannot be read.</summary>
    private bool Record(string line, long place)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            var payload = TranscriptReader.Property(row, "payload");
            var ordinal = TranscriptReader.Property(row, "ordinal") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var said) ? said : place;
            if (!DateTimeOffset.TryParse(TranscriptReader.Text(row, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return false;
            _last = at;
            switch (TranscriptReader.Text(row, "type"))
            {
                case "session_meta": Began(payload, at); break;
                case "world_state": Tools(payload, ordinal, at); break;
                case "event_msg": Event(payload, at); break;
            }
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { return false; }
    }

    private void Began(JsonElement payload, DateTimeOffset at)
    {
        var id = TranscriptReader.Text(payload, "id");
        // A second one is another session's, copied in: which of the records are this one's cannot be told.
        if (SessionId is not null || id is null || !AgentLaunchBuilder.IsExactSessionId("codex", id)) { Unclear = true; return; }
        SessionId = id;
        StartedAt = DateTimeOffset.TryParse(TranscriptReader.Text(payload, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started) ? started : at;
        Own = TranscriptReader.Property(payload, "source").ValueKind != JsonValueKind.Object && TranscriptReader.Text(payload, "thread_source") is null or "user";
        if (TranscriptReader.Text(payload, "forked_from_id") is { } from
            && TranscriptReader.Property(payload, "forked_from_ordinal_exclusive") is { ValueKind: JsonValueKind.Number } before && before.TryGetInt64(out var place)) ForkedFrom = (from, place);
    }

    /// <summary>All tools (full), where SicTerm's may be missing; or those that changed, where one taken away is null and one not named stays.</summary>
    private void Tools(JsonElement payload, long ordinal, DateTimeOffset at)
    {
        var tools = TranscriptReader.Property(TranscriptReader.Property(payload, "state"), "tools");
        if (tools.ValueKind != JsonValueKind.Object) return;
        var named = tools.TryGetProperty("mcp__" + TeamLaunch.ServerName, out var rules);
        if (!named && TranscriptReader.Property(payload, "full").ValueKind != JsonValueKind.True) return;
        var marks = named && rules.ValueKind == JsonValueKind.String ? LaunchMark().Matches(rules.GetString()!).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList() : [];
        _marks.Add((ordinal, at, marks is [var mark] ? mark : null));
        MarkInDoubt = false;
    }

    private void Event(JsonElement payload, DateTimeOffset at)
    {
        switch (TranscriptReader.Text(payload, "type"))
        {
            case "task_started":
                // One with no end was cut off as Codex ended: Codex begins no turn while another runs. Unless its end is what could not be read.
                if (LastTurn is { EndedAt: null } && DoubtAt is null) StoppedAt ??= at;
                LastTurn = new(TranscriptReader.Text(payload, "turn_id"), TranscriptReader.Text(TranscriptReader.Property(payload, "turn_attribution"), "turn_trigger"), at);
                Tells |= LastTurn.Trigger is not null;
                if (LastTurn.Trigger == "user") (UserTurn, StoppedAt, DoubtAt, QueueHeld, WroteAt) = (LastTurn, null, null, false, at);
                break;
            case "task_complete": Ended(aborted: false); break;
            case "turn_aborted": Ended(aborted: true); break;
            case "user_message": Message(TranscriptReader.Text(payload, "message")); break;
            case "item_completed" when TranscriptReader.Property(payload, "item") is var item && TranscriptReader.Text(item, "type") == "UserMessage"
                && TranscriptReader.Property(item, "content") is { ValueKind: JsonValueKind.Array } parts && parts.GetArrayLength() == 1:
                Message(TranscriptReader.Text(parts[0], "text"));
                break;
        }

        void Ended(bool aborted)
        {
            var id = TranscriptReader.Text(payload, "turn_id");
            var turn = LastTurn;
            if (turn is not { EndedAt: null } || id is not null && turn.Id is not null && id != turn.Id)
            {
                // Of a turn whose beginning could not be read.
                if (DoubtAt is null || id is null || id == turn?.Id) return;
                turn = new(id, null, at);
            }
            var error = TranscriptReader.Property(payload, "error");
            LastTurn = turn with
            {
                EndedAt = at, Aborted = aborted,
                Fault = error.ValueKind != JsonValueKind.Object ? null : TranscriptReader.Text(error, "codex_error_info") == "usage_limit_exceeded" ? WakeReason.LeadQuota : WakeReason.LeadError
            };
            DoubtAt = null;
            if (aborted) (StoppedAt, QueueHeld) = (StoppedAt ?? at, true);
            if (ReferenceEquals(UserTurn, turn)) UserTurn = LastTurn;
        }

        // The same words typed by hand are the user's own.
        void Message(string? text)
        {
            if (LastTurn is not { Trigger: "queue", EndedAt: null } || CodexWake.IdOf(text) is not { } wake) return;
            _wakes.TryAdd(wake, at);
            if (WakeMessage.Of(text!.TrimEnd()) is { Pressed: true }) (StoppedAt, QueueHeld, WroteAt) = (null, false, at);
        }
    }

    [GeneratedRegex(@"\[(sic-[abcdefghjkmnpqrstuvwxyz23456789]{12})\]", RegexOptions.CultureInvariant)] private static partial Regex LaunchMark();
}
