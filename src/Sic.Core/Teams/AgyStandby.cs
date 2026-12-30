using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>How the last turn of an Antigravity lead stands, by its transcript.</summary>
public enum AgyTurnState
{
    /// <summary>It could not be read, or holds nothing yet.</summary>
    Unknown,
    /// <summary>It has not ended: a step of it is open, or a message has come that no reply follows.</summary>
    Open,
    /// <summary>It waits for the user's answer to a question.</summary>
    Asking,
    /// <summary>It ended with a reply.</summary>
    Ended,
    /// <summary>The user stopped it, by Esc or by a permission not given.</summary>
    Stopped,
    /// <summary>A step of it failed, and nothing has followed.</summary>
    Failed
}

/// <summary>An Antigravity lead's transcript as a wake looks at it.</summary>
/// <param name="End">Where the transcript ends.</param>
/// <param name="Woken">The id of the newest wake that agy recorded as the output of an ended command; null for none in the part read.</param>
/// <param name="StandbyAt">Since when a waiting command (<see cref="StandbyCommand"/>) runs in the background, as agy recorded it, with no end recorded; null for none.</param>
/// <param name="RemindedAt">When the hook at the turn's end last reminded the lead in this turn (<see cref="AgyStopHook"/>); null when it has not.</param>
/// <param name="User">What the user did last, and where the transcript has it: stopped a turn, whatever has begun by itself since, or wrote or clicked Resume lead; null when the part read shows neither.</param>
/// <param name="Model">The model of its last step.</param>
/// <param name="Asked">The number agy gave the step in which the user last wrote or clicked, the same in each of its two transcripts of a conversation (1.6.4); null for none in the part read.</param>
/// <param name="AskedAt">When that was, by agy's own date, which is to the second.</param>
/// <param name="BeganAt">When its last turn began, by the user's message or by itself after one that was over, by the same date.</param>
public readonly record struct AgyTurn(AgyTurnState State, long End, string? Woken = null, DateTimeOffset? StandbyAt = null, DateTimeOffset? RemindedAt = null, (bool Stopped, long At)? User = null, string? Model = null, long? Asked = null, DateTimeOffset? AskedAt = null, DateTimeOffset? BeganAt = null)
{
    public bool Standby => StandbyAt is not null;

    /// <summary>Whether the user last wrote before <paramref name="at"/> for certain: one of that same second may have come after it.</summary>
    internal bool AskedBefore(DateTimeOffset? at) => AskedAt?.AddSeconds(1) <= at;

    /// <summary>How much of the end is read at first, and at most: a turn that began by itself may be long, and whether the user stopped the one before stands ahead of it.</summary>
    private const int TailBytes = 256 * 1024, MostBytes = 16 * 1024 * 1024;

    /// <summary>The same where nothing is known of the wakes SicTerm sent: no click in it is believed.</summary>
    public static AgyTurn Read(string path) => Read(path, _ => null);

    /// <summary>Reads the end of the transcript of <paramref name="path"/>, back to the user's last message. A record still being written leaves it unknown.</summary>
    /// <param name="issued">When the user clicked for the wake of an id that SicTerm sent into this conversation; null for an id of none (<see cref="IssuedWakes.In"/>).</param>
    public static AgyTurn Read(string path, Func<string, DateTimeOffset?> issued)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            for (var (length, part) = (file.Length, TailBytes); ; part *= 4)
            {
                var from = Math.Max(0, length - part);
                file.Seek(from, SeekOrigin.Begin);
                var bytes = new byte[length - from];
                file.ReadExactly(bytes);
                var turn = Of(bytes, out var asked, from, issued);
                if (asked || from == 0 || part >= MostBytes) return turn;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return default; }
    }

    /// <param name="asked">A message of the user's is in the part.</param>
    /// <param name="issued">As for <see cref="Read(string, Func{string, DateTimeOffset?})"/>; null where none was.</param>
    internal static AgyTurn Of(ReadOnlySpan<byte> bytes, out bool asked, long from = 0, Func<string, DateTimeOffset?>? issued = null)
    {
        asked = false;
        var state = AgyTurnState.Unknown;
        string? woken = null, model = null;
        // The task that runs the newest waiting command.
        string? task = null;
        DateTimeOffset? runs = null;
        // The tool calls of the newest step with no output yet, and whether a question is among them.
        var (calls, asks) = (0, false);
        DateTimeOffset? reminded = null;
        // Where the user stopped the turn, and last wrote; and whether a turn has begun since the stop by something else, which does not undo that.
        long? stop = null, wrote = null, number = null;
        DateTimeOffset? askedAt = null, beganAt = null;
        // The latest date of any step so far; and as it was when the user last wrote or stopped the turn, which was then or later: a step stopped is dated by its beginning. Null where that
        // step has no date of its own: one before it says nothing of when the user did it.
        DateTimeOffset? latest = null, acted = null;
        var since = false;
        // The wakes that came: one that comes again is quoted.
        var wakes = new HashSet<string>(StringComparer.Ordinal);
        var at = from;
        // The first line of a part may be the end of one.
        var whole = from == 0;
        while (bytes.Length > 0)
        {
            var end = bytes.IndexOf((byte)'\n');
            if (end < 0) return new(AgyTurnState.Unknown, at, woken, runs, reminded, User(), model, number, askedAt, beganAt);
            var line = bytes[..end];
            if (whole && line.Trim((byte)'\r').Length > 0 && Step(line) is { } step)
            {
                var (source, type, status) = (Text(step, "source"), Text(step, "type"), Text(step, "status"));
                if (At(step) is { } dated && !(dated <= latest)) latest = dated;
                var own = At(step) is null ? null : latest;
                if (source is "USER" or "USER_EXPLICIT") acted = own;
                if (source is "USER" or "USER_EXPLICIT") (state, calls, asks, reminded, stop, wrote, number, askedAt, beganAt, since, asked) = (AgyTurnState.Open, 0, false, null, null, at, Number(step), At(step), At(step), false, true);
                else if (source == "SYSTEM")
                {
                    // Within a turn it is part of it; after one it begins the next, unless a hook goes on with that one.
                    var said = Text(step, "content") ?? "";
                    if (said.Contains(AgyStopHook.Kept, StringComparison.Ordinal))
                    {
                        if (said.Contains(AgyStopHook.WaitReason, StringComparison.Ordinal) || said.Contains(AgyStopHook.CollectReason, StringComparison.Ordinal))
                            reminded = At(step) ?? DateTimeOffset.MaxValue;
                    }
                    else if (state is AgyTurnState.Ended or AgyTurnState.Stopped or AgyTurnState.Failed)
                    {
                        reminded = null;
                        // After a failure the same turn may go on.
                        if (state != AgyTurnState.Failed) beganAt = At(step);
                    }
                    since |= stop is not null;
                    if (state != AgyTurnState.Asking) state = AgyTurnState.Open;
                    if (type == "SYSTEM_MESSAGE" && WakeIn(said, issued, at => Fresh(at, At(step))) is var (wake, clicked))
                    {
                        woken = wake.Id;
                        // Of the waiting command itself, where its start is in the part, and not another's output that quotes one.
                        if (wakes.Add(wake.Id) && clicked && (task is null || said.Contains('"' + task + '"', StringComparison.Ordinal))) (stop, wrote, number, askedAt, since) = (null, at, Number(step), At(step), false);
                    }
                    if (task is not null && said.Contains('"' + task + '"', StringComparison.Ordinal)) (task, runs) = (null, null);
                }
                else if (source == "MODEL" && type == "PLANNER_RESPONSE")
                {
                    var named = step.TryGetProperty("tool_calls", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(call => Text(call, "name")).ToList() : [];
                    (calls, asks) = (named.Count, named.Contains("ask_question"));
                    model = Text(step, "model") ?? model;
                    state = status == "CANCELED" ? AgyTurnState.Stopped : status == "ERROR" ? AgyTurnState.Failed : asks ? AgyTurnState.Asking : calls > 0 || status is "RUNNING" ? AgyTurnState.Open : AgyTurnState.Ended;
                    // Going on by itself, the model was not stopped by what came before.
                    if (status == "CANCELED") (stop, acted) = (at, own);
                    else if (!since) stop = null;
                }
                else if (source == "MODEL")
                {
                    // An output: when each call has one, no question is open any more. One that was refused or canceled ends the turn, unless a step follows.
                    calls--;
                    if (status == "RUNNING" && StandbyTask(Text(step, "content")) is { } run) (task, runs) = (run, At(step) ?? DateTimeOffset.MinValue);
                    if (status == "CANCELED" || status == "ERROR" && Refused(Text(step, "content"))) (state, stop, acted) = (AgyTurnState.Stopped, at, own);
                    else if (state == AgyTurnState.Stopped) { }
                    else if (status == "ERROR") state = AgyTurnState.Failed;
                    else if (state != AgyTurnState.Failed && (!asks || calls <= 0)) state = AgyTurnState.Open;
                }
            }
            whole = true;
            at += end + 1;
            bytes = bytes[(end + 1)..];
        }
        return new(state, at, woken, runs, reminded, User(), model, number, askedAt, beganAt);

        // A click counts as it comes, once: after what the user did last here, and at the time the step says. Its words may be quoted at any time after, and where they came first may lie before this part.
        bool Fresh(DateTimeOffset click, DateTimeOffset? came) => came is { } then && then.AddSeconds(1) > click && then - click <= ComesWithin
            && (acted is { } last ? last.AddSeconds(1) <= click : stop is null && wrote is null);

        (bool, long)? User() => stop is { } stopped ? (true, stopped) : wrote is { } written ? (false, written) : null;
    }

    /// <summary>Whether a step that failed did because the user refused it: agy says so in these words (1.6.4). A failure by itself is one the model may go on from.</summary>
    internal static bool Refused(string? content) => content is not null && (content.Contains("user denied", StringComparison.OrdinalIgnoreCase) || content.Contains("user declined", StringComparison.OrdinalIgnoreCase));

    /// <summary>How long after the user's click its wake may come: a waiting command that is not told of it looks for itself (<see cref="StandbyCommand.LookEvery"/>), and one that agy keeps back until the user's next message has that to go by.</summary>
    internal static readonly TimeSpan ComesWithin = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The wake that is the output of an ended command in agy's message about it, where it stands on a line of its own, and whether it is the user's click as it comes; null for none. Any
    /// command can print the words of a click, which would undo the user's stop: with an id that SicTerm did not send into this conversation they are passed over, and with one that it did
    /// they are a click only where <paramref name="fresh"/> says so of when it was made. Such a one goes before any other in the message.
    /// </summary>
    private static (WakeMessage Wake, bool Clicked)? WakeIn(string content, Func<string, DateTimeOffset?>? issued, Func<DateTimeOffset, bool> fresh)
    {
        (WakeMessage, bool)? first = null;
        foreach (var line in content.Split('\n'))
        {
            if (WakeMessage.Of(line.TrimEnd('\r')) is not { } wake) continue;
            var sent = wake.Pressed ? issued?.Invoke(wake.Id) : null;
            if (sent is { } at && fresh(at)) return (wake, true);
            if (!wake.Pressed || sent is not null) first ??= (wake, false);
        }
        return first;
    }

    /// <summary>The id of the task agy runs a waiting command as, by the output it records for one it has put in the background (1.6.4); null for any other output.</summary>
    private static string? StandbyTask(string? content)
    {
        const string id = "Tool is running as a background task with task id: ", what = "Task Description: ";
        var lines = content?.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        return lines?.Contains(what + StandbyCommand.Line) == true ? lines.Find(line => line.StartsWith(id, StringComparison.Ordinal))?[id.Length..] : null;
    }

    private static long? Number(JsonElement step) => step.TryGetProperty("step_index", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static DateTimeOffset? At(JsonElement step) =>
        DateTimeOffset.TryParse(Text(step, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private static JsonElement? Step(ReadOnlySpan<byte> line)
    {
        try
        {
            var reader = new Utf8JsonReader(line);
            return JsonElement.TryParseValue(ref reader, out var step) && step.Value.ValueKind == JsonValueKind.Object ? step : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement step, string name) => step.ValueKind == JsonValueKind.Object && step.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>A turn the user stopped by Esc, by its agent's own reports (<see cref="EscapeStop"/>).</summary>
/// <param name="From">When the work began that was stopped.</param>
/// <param name="At">When the agent came to rest.</param>
/// <param name="Begun">Work has begun since: by the user's next message, or by itself, as when a command run in the background ends. The reports do not tell which.</param>
public readonly record struct EscapeStopped(DateTimeOffset From, DateTimeOffset At, bool Begun);

/// <summary>
/// A turn the user stopped by Esc that its agent may write nothing of, as agy does not while the turn has given no text yet (1.6.4, December 24, 2026): told by the agent's own reports of its state.
/// One that is stopped goes from work straight to rest, about a tenth of a second after the key. One that ends by itself is reported done, and Esc that only closes a menu leaves the report at work.
/// For one launch. Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class EscapeStop
{
    /// <summary>How soon after Esc the report of rest must come to be its answer.</summary>
    internal static readonly TimeSpan Answers = TimeSpan.FromSeconds(2);

    private bool _atWork;
    private DateTimeOffset _from;

    /// <summary>The last turn stopped so, whatever has begun since; null for none.</summary>
    public EscapeStopped? Last { get; private set; }

    /// <summary>When the lead came to rest, its last turn stopped so and none begun since; null otherwise.</summary>
    public DateTimeOffset? StoppedAt => Last is { Begun: false } stop ? stop.At : null;

    /// <param name="state">The agent's report on itself, as it came.</param>
    /// <param name="escapeAt">When the user last pressed Escape in its pane.</param>
    public void Reported(ProgramState state, DateTimeOffset? escapeAt, DateTimeOffset now)
    {
        var works = state is ProgramState.Working or ProgramState.Blocked;
        if (works && !_atWork) _from = now;
        if (works) Last = Last is { } stop ? stop with { Begun = true } : null;
        else if (state != ProgramState.Idle)
        {
            // Said right after the rest, that turn ended otherwise.
            if (Last is { Begun: false }) Last = null;
        }
        else if (_atWork && escapeAt is { } at && now >= at && now - at <= Answers) Last = new(_from, now, Begun: false);
        _atWork = works;
    }
}

/// <summary>An Antigravity lead as it is seen now: the conversation the pane is in, and how its last turn stands.</summary>
public readonly record struct AgySeen(string Session, AgyTurn Turn);

/// <summary>
/// An Antigravity lead's carrier: agy starts a turn when a command the lead runs in the background ends, seen with 1.6.4 in December 2026 and nowhere
/// promised. The lead itself starts the command (<see cref="StandbyCommand"/>), so SicTerm says so where the lead reads it, and a hook reminds it as its turn
/// ends (<see cref="AgyStopHook"/>). Whether the turn is over is told by the transcript. Not thread-safe: the window's thread alone uses it.
/// </summary>
/// <param name="host">The files the command and SicTerm know each other by, closed with the launch; null when there could be none.</param>
/// <param name="see">Finds the pane's conversation and reads how it stands, off the window's thread; null when which one it is in is not certain.</param>
/// <param name="rests">The lead's own last report says it rests.</param>
/// <param name="lookIn">Has the lead looked at again after a time, where nothing else would tell of a change.</param>
/// <param name="every">Between two looks at a wake that was sent.</param>
/// <param name="stopped">The last turn that the user stopped by the lead's own reports (<see cref="EscapeStop.Last"/>), which its transcript may leave out; null for none.</param>
public sealed class AgyStandby(StandbyHost? host, Func<Task<AgySeen?>> see, Func<bool> rests, Action<TimeSpan> lookIn, Func<DateTimeOffset>? clock = null, TimeSpan? every = null, Func<EscapeStopped?>? stopped = null) : IWakeCarrier
{
    /// <summary>Why a lead is not woken whose turn is over with nothing waiting: only the user's next message starts it again.</summary>
    public const string NotWaiting = "the lead's turn ended with no " + StandbyCommand.Line + " waiting";

    /// <summary>Why a lead is not woken whose waiting command cannot be told anything.</summary>
    public const string Unwritable = "SicTerm cannot write the file the lead's waiting command reads";

    /// <summary>
    /// The rule in the plugin's rules (<see cref="AgyPlugin.Rules"/>), which agy reads into every session. The command's bare name is SicTerm's own there: agy runs
    /// commands in PowerShell, which starts no program of the working folder by its name alone, and SicTerm's folder is the first on the pane's PATH.
    /// </summary>
    public const string Rule =
        "While ls shows auto_wake.available: true and sub-agents have open turns or results are not collected, never end your turn without a waiting command: run exactly `" + StandbyCommand.Line + "` with run_command as a background command, with IsDaemon true, do not wait for it, check it or stop it, then end your turn. " +
        "SicTerm ends it, and its end starts your next turn. When it says that results are ready, act on this rule, not on its output: call ls, collect with wait, and start it again while anything is open. When it says that nothing needs to be done, end your turn. Start it again after a resume or in a new conversation too. " +
        "If it is refused, cannot be started or says that it cannot wait, or auto_wake.available is false, never try another way, such as outside the sandbox: stay in your turn and call wait without a pane, which answers with the first result ready from any sub-agent, until every result is in.";

    /// <summary>The note in what ls, spawn, send and wait answer while nothing waits and something is open.</summary>
    public const string Note =
        "Nothing waits for your sub-agents' results. Before you end this turn, run `" + StandbyCommand.Line + "` with run_command as a background command, with IsDaemon true and without waiting for it; otherwise nothing starts your next turn. " +
        "If it is refused, cannot be started or says that it cannot wait, stay in your turn and call wait without a pane.";

    /// <summary>How long after its turn a lead's command may take to be up: in agy's sandbox it took 4 to 8 seconds (1.6.4, December 24, 2026), and a turn may end sooner.</summary>
    internal static readonly TimeSpan StartsWithin = TimeSpan.FromSeconds(20);

    /// <summary>How long a turn's last reply must stand before it counts as its end against agy's own report, which may only be on its way.</summary>
    internal static readonly TimeSpan Settles = TimeSpan.FromSeconds(3);

    /// <summary>How long a file that cannot be written is tried again every second, as another program may hold it for a moment; after that at the ordinary looks alone.</summary>
    internal static readonly TimeSpan HeldFor = TimeSpan.FromMinutes(1);

    /// <summary>How long after a stop its turn is looked for every second, where no look has shown it yet: agy may write a turn, and which conversation it is in, only after the key.</summary>
    internal static readonly TimeSpan Shows = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How many looks, a second apart, a wake has to be taken up in before it is taken back: more than a command needs that was not told of the change and
    /// looks for itself (<see cref="StandbyCommand.LookEvery"/>). Then how many more, for one that ended it at the last moment. Looks and not time, which goes by while the PC sleeps.
    /// </summary>
    internal const int MostLooks = 20, LooksAfter = 5;

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly TimeSpan _every = every ?? TimeSpan.FromSeconds(1);
    private LeadWork _told = new(false, [], []);
    private StandbyWork _work;
    private AgySeen? _seen;
    private volatile string? _conversation;
    /// <summary>Since when the turn stands as it does.</summary>
    private DateTimeOffset _since;
    private DateTimeOffset _lookDue;
    private int _looks, _shown;
    /// <summary>The looks at the wake sent last.</summary>
    private int _wakeLooks;
    /// <summary>The newest wake sent that no turn has shown to be taken.</summary>
    private (string Id, Action<WakeState> Became)? _sent;
    private DateTimeOffset? _unwritten;
    /// <summary>The stops a transcript has nothing of, one for a conversation at most, the oldest first: with what the user had done there last, in which step, where the transcript ended, and when the lead came to rest.</summary>
    private readonly List<(string Session, (bool, long)? User, long? Asked, long End, DateTimeOffset At)> _unsaid = [];
    /// <summary>The lead as its transcript last could be read, and when that look began.</summary>
    private (AgySeen Seen, DateTimeOffset At)? _known;
    /// <summary>The newest stop by the lead's reports while it is not certain that its transcript leaves it out: the lead as last seen in the conversation it was in, and what the user had done there when it was seen before.</summary>
    private (DateTimeOffset At, AgySeen Seen, (bool, long)? Did)? _fresh;
    /// <summary>The newest stop, and the lead as it was known before the first look after it.</summary>
    private (DateTimeOffset At, (AgySeen Seen, DateTimeOffset At)? Known)? _sought;
    /// <summary>The stop for which that is settled.</summary>
    private DateTimeOffset? _settled;
    private bool _ended = host is null, _retired;

    /// <summary>The file could not be written for longer than another program holds one.</summary>
    private bool Stuck => (_unwritten = host!.Unsaid ? _unwritten ?? _clock() : null) is { } since && _clock() - since >= HeldFor;

    public string? Model => _seen?.Turn.Model;

    public string? Conversation => _conversation;

    /// <summary>Without its files it looks for none.</summary>
    public bool TellsConversation => host is not null;

    /// <summary>By when it was seen: agy dates a step by the second, and one it stopped by its beginning.</summary>
    public LeadUser User { get; private set; }

    public void Tell(LeadWork work)
    {
        if (_ended || _retired) return;
        _told = work;
        Say();
    }

    private bool IsHere(WakeKey key) => _told.Here?.Invoke(key) ?? true;

    /// <summary>Says what is open in the conversation the lead is in, and that it is of that one: at each look anew, which may find it in another.</summary>
    private void Say()
    {
        var (open, ready) = (_told.Open.Where(IsHere).ToList(), _told.Ready.Where(IsHere).ToList());
        _work = !_told.Wakes || _told.Open.Count + _told.Ready.Count == 0 ? StandbyWork.None : ready.Count > 0 ? StandbyWork.Ready : open.Count > 0 ? StandbyWork.Working : StandbyWork.Elsewhere;
        host!.Tell(_seen?.Session, _work, open.Concat(ready).Distinct().Select(key => key.ToString()));
    }

    private bool Waits => host!.Waiting(_seen?.Session);

    /// <summary>The lead's conversation is looked at first: the pane may have gone on to another, or back to one it had left, with nothing to say so yet.</summary>
    public async Task<string?> NoteAsync()
    {
        if (_ended) return null;
        var seen = await LookAsync();
        // The answer itself may be what names the conversation (its launch mark), once agy has recorded it.
        LookIn(TimeSpan.FromSeconds(1));
        // One it has only just started, beside this very call even, is on its way up. One recorded before that may be gone, with agy or with an earlier launch.
        return _ended || _work is StandbyWork.None or StandbyWork.Elsewhere || Waits || Stuck || seen?.Turn.StandbyAt is { } started && (_clock() - started).Duration() < StartsWithin ? null : Note;
    }

    public async Task<WakeHold?> HoldsAsync(CancellationToken launch)
    {
        if (_ended || _retired) return new(WakeReason.AttendedOnly);
        var seen = await LookAsync();
        if (_ended) return new(WakeReason.AttendedOnly);
        // Another program held the file: said again soon, and after a while less often, with the reason shown.
        var stuck = Stuck;
        if (host!.Unsaid) LookIn(TimeSpan.FromSeconds(stuck ? 30 : 1));
        if (stuck) return new(Unwritable);
        // Nothing else tells that a transcript half written is whole again, or that the turn that was stopped shows.
        if (stopped?.Invoke() is { } recent && _clock() - recent.At < Shows && (seen?.Turn.State == AgyTurnState.Unknown || _fresh is null && recent.At != _settled)) LookIn(TimeSpan.FromSeconds(1));
        if (seen is not { Turn: var turn }) return new(WakeReason.UnverifiedSession);
        var (waiting, stands) = (Waits, _clock() - _since);
        // Since the transcript last changed and the lead has rested, whichever came later: what it wrote before the key may still be on its way. Only in the conversation the key was pressed in.
        var quiet = turn.State == AgyTurnState.Open && _fresh is { At: var at } fresh && Same(fresh.Seen.Session, seen.Value.Session) ? _clock() - (at > _since ? at : _since) : (TimeSpan?)null;
        if (quiet < Settles) LookIn(Settles - quiet.Value);
        else if (quiet is not null) StoppedIn(seen.Value.Session, turn, _fresh!.Value.At);
        WakeHold? hold = turn.State switch
        {
            AgyTurnState.Unknown => new(WakeReason.TranscriptUnknown),
            AgyTurnState.Asking => new(WakeReason.Blocked),
            // agy keeps back what ends after Esc until the user's next message, so a click wakes it no more than SicTerm does.
            AgyTurnState.Stopped => new(WakeReason.Stopped),
            AgyTurnState.Open when quiet >= Settles => new(WakeReason.Stopped),
            // Back in a conversation where that was certain before.
            AgyTurnState.Open when quiet is null && UnsaidIn(seen.Value.Session) >= 0 && rests() => new(WakeReason.Stopped),
            AgyTurnState.Failed when rests() => new(WakeReason.LeadError),
            AgyTurnState.Open or AgyTurnState.Failed => new(WakeReason.Working),
            // Its command may still be on its way up, and so may its report of rest. Without that report a reply that stands is enough while the command runs: agy goes on
            // reporting work while one runs that the model did not mark as a daemon, and starts a turn at its end all the same (seen in every recorded transcript that had one, up to 1.6.4).
            _ when !waiting && stands < StartsWithin || waiting && !rests() && !(turn.Standby && stands >= Settles) => new(WakeReason.Working),
            _ => waiting ? null : new(NotWaiting)
        };
        // Nothing reports a command that comes up, nor the end of a turn that agy goes on reporting as work.
        if (turn.State == AgyTurnState.Ended && hold?.Reason == WakeReason.Working) LookIn(TimeSpan.FromSeconds(stands < StartsWithin ? 2 : 10));
        return hold;
    }

    public async Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became)
    {
        // The command may have ended since the look, or another program hold the file: nothing was sent.
        var to = _seen?.Session;
        if (_ended || !still() || !host!.Release(wake, to)) return WakeReason.EvidenceChanged;
        (_sent, _wakeLooks) = ((wake.Id, became), 0);
        // Soon after each other, so the word is taken back before the turn it began starts the next command.
        while (true)
        {
            await Task.Delay(_every);
            var seen = _ended ? null : await LookAsync();
            if (_sent?.Id != wake.Id) return null;
            var looks = ++_wakeLooks;
            if (looks == MostLooks) host.Settle();
            if (!_ended && looks <= MostLooks) continue;
            // Taken back, it can end the command no more: one that still waits shows that it reached nobody, and it is free to be sent again.
            if (!_ended && host.Waiting(to) && !host.Unsaid)
            {
                _sent = null;
                return WakeReason.EvidenceChanged;
            }
            if (!_ended && looks < MostLooks + LooksAfter) continue;
            // Whether it is lost or late cannot be told: a turn may still show it.
            became(seen?.Turn.State == AgyTurnState.Stopped ? WakeState.Stopped : WakeState.NotTaken);
            return null;
        }
    }

    /// <summary>The word is taken back now, as after <see cref="MostLooks"/>, and a look later the command that waits still shows that it reached nobody.</summary>
    public void TakeBack()
    {
        if (_ended || _sent is null || _wakeLooks >= MostLooks) return;
        host!.Settle();
        _wakeLooks = MostLooks;
    }

    /// <summary>The command goes on until agy has exited: its end would begin a turn, just as the lead is asked to exit. Its turn's end is held up no more.</summary>
    public void Retire()
    {
        Tell(new(false, [], []));
        _retired = true;
    }

    public void End()
    {
        if (_ended) return;
        _ended = true;
        host!.Dispose();
    }

    /// <summary>Looks at the lead, follows the pane from one conversation to the next, and shows a wake that was sent to be taken. Null when its conversation is not certain.</summary>
    private async Task<AgySeen?> LookAsync()
    {
        var (look, began) = (++_looks, _clock());
        var seen = await see();
        // One begun later is done already: what this one saw is older.
        if (_ended || look < _shown) return _seen;
        _shown = look;
        host!.Keep();
        _conversation = seen?.Session;
        if (seen is not { } now) return null;
        var stop = UnsaidIn(now.Session);
        if (stop >= 0 && now.Turn.User is { } did && did != _unsaid[stop].User)
        {
            if (did.Stopped || !now.Turn.AskedBefore(_unsaid[stop].At))
            {
                _unsaid.RemoveAt(stop);
                stop = -1;
            }
            // The message of the very turn that was stopped, which shows only now, ends nothing. Taken in once all of the transcript can be read, as where that ends counts too.
            else if (now.Turn.State != AgyTurnState.Unknown) _unsaid[stop] = _unsaid[stop] with { User = did, Asked = now.Turn.Asked, End = now.Turn.End };
            SayStops();
        }
        // Back in a conversation the pane had left, a stop that its transcript leaves out stands as one that it has.
        if (_seen?.Session != now.Session || _seen?.Turn.User != now.Turn.User)
            User = stop >= 0 ? new(_clock(), null) : now.Turn.User switch { { Stopped: true } => new(_clock(), null), { Stopped: false } => new(null, _clock()), null => default };
        if (!Same(_seen?.Session, now.Session)) host.Moved(_seen?.Session, now.Session);
        if (_seen is not { } before || before.Turn.State != now.Turn.State || before.Turn.End != now.Turn.End) _since = _clock();
        _seen = now;
        KeepStop(now, began);
        if (!_retired) Say();
        if (_sent is { } sent && now.Turn.Woken == sent.Id)
        {
            _sent = null;
            host.Settle();
            sent.Became(WakeState.Taken);
        }
        return now;
    }

    /// <summary>
    /// Keeps the newest stop by the lead's reports with the conversation it was in. Until it is certain that the transcript there leaves it out (<see cref="Settles"/>), a turn may begin or the pane
    /// go to another conversation: then it stands unless the user has written there since. Told at once, as the hook at that turn's end would else have the lead collect.
    /// </summary>
    /// <param name="lookedAt">When this look began.</param>
    private void KeepStop(AgySeen now, DateTimeOffset lookedAt)
    {
        // A transcript that cannot be read whole just now takes nothing away from what was seen of it before.
        var (known, reads) = (_known, now.Turn.State != AgyTurnState.Unknown);
        if (reads) _known = (now, lookedAt);
        if (stopped?.Invoke() is not { } stop) { _fresh = null; return; }
        if (stop.At == _settled) return;
        if (_sought?.At != stop.At)
        {
            // Another key was pressed before one look came: the stop before is as certain as it gets.
            if (_fresh is { } older) KeepIn(older, now);
            _sought = (stop.At, known);
            // Where the pane is now may not be where the key was pressed. That was where the turn was seen at work, before the key.
            _fresh = known is { } last && last.At >= stop.From && Works(last.Seen) ? (stop.At, last.Seen, last.Seen.Turn.User) : null;
        }
        if (_fresh is null)
        {
            // Whatever shows from now on, it is too late to be told from another turn.
            if (_clock() - stop.At >= Shows) { _settled = stop.At; return; }
            // Where it was not seen at work, a turn tells that began as that work did, or work that has shown in the same conversation since. All else may be what was there before it: a later look may show it.
            var began = now.Turn.BeganAt;
            var dated = began >= stop.From - Settles && began?.AddSeconds(1) <= stop.At;
            var shown = _sought!.Value.Known is { } from && Same(from.Seen.Session, now.Session) && from.Seen.Turn.End != now.Turn.End && !(began > stop.At);
            if (Works(now) && (dated || shown)) _fresh = (stop.At, now, dated ? now.Turn.User : _sought.Value.Known!.Value.Seen.Turn.User);
        }
        var here = _fresh is null || Same(_fresh.Value.Seen.Session, now.Session);
        // The transcript has the stop itself.
        if (here && now.Turn is { State: AgyTurnState.Stopped, BeganAt: { } then } && then.AddSeconds(1) > stop.From && !(then > stop.At)) { (_fresh, _settled) = (null, stop.At); return; }
        if (_fresh is not { } fresh) return;
        if (here && !stop.Begun)
        {
            // An end that shows now may be of the turn before, whose reply came late, and a turn that began after the key is another: that one is still to be found.
            if (reads) _fresh = now.Turn.State is AgyTurnState.Ended or AgyTurnState.Stopped || now.Turn.BeganAt > stop.At ? null : (stop.At, now, fresh.Did);
            return;
        }
        (_fresh, _settled) = (null, stop.At);
        KeepIn(fresh, now);

        // One that was stopped before, with nothing written since, shows no work: the pane may have gone on from there, with nothing to say so yet.
        bool Works(AgySeen seen) => seen.Turn.State == AgyTurnState.Open && !_unsaid.Exists(old => Same(old.Session, seen.Session) && old.End == seen.Turn.End);
    }

    /// <summary>Keeps the stop <paramref name="fresh"/> where it was, unless the transcript, as it is <paramref name="now"/>, shows that the user has written there since, or that the turn ended by itself before the next.</summary>
    private void KeepIn((DateTimeOffset At, AgySeen Seen, (bool, long)? Did) fresh, AgySeen now)
    {
        var here = Same(fresh.Seen.Session, now.Session);
        var turn = here && now.Turn.User is not null ? now.Turn : fresh.Seen.Turn;
        // By its date where the message was not seen before the stop.
        var wrote = turn.User is { Stopped: true } || turn.User != fresh.Did && !turn.AskedBefore(fresh.At);
        if (fresh.Seen.Turn.State == AgyTurnState.Open && !wrote && !(here && now.Turn.BeganAt > fresh.At)) StoppedIn(fresh.Seen.Session, turn, fresh.At);
    }

    /// <summary>The user stopped a turn in <paramref name="session"/> that its transcript, as it is in <paramref name="turn"/>, has nothing of. The hook at a turn's end reads that, and is told.</summary>
    /// <param name="at">When the lead came to rest from it.</param>
    private void StoppedIn(string session, AgyTurn turn, DateTimeOffset at)
    {
        var known = UnsaidIn(session);
        if (known >= 0 && _unsaid[known].User == turn.User)
        {
            _unsaid[known] = _unsaid[known] with { End = turn.End, At = at };
            SayStops();
            return;
        }
        if (known >= 0) _unsaid.RemoveAt(known);
        _unsaid.Add((session, turn.User, turn.Asked, turn.End, at));
        if (_unsaid.Count > StandbySheet.MostStops) _unsaid.RemoveAt(0);
        if (Same(_seen?.Session, session)) User = new(_clock(), null);
        SayStops();
    }

    private int UnsaidIn(string session) => _unsaid.FindIndex(stop => Same(stop.Session, session));

    private void SayStops() => host!.Stopped(_unsaid.Select(stop => new StandbyStop(stop.Session, stop.Asked, stop.At)));

    private static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>One look is due at a time. One due this very moment is the one that is running: a timer may ring a little early.</summary>
    private void LookIn(TimeSpan after)
    {
        var (now, due) = (_clock(), _clock() + after);
        if (_lookDue > now.AddMilliseconds(200) && _lookDue <= due) return;
        _lookDue = due;
        lookIn(after);
    }

    /// <summary>
    /// The settings of a launch, for agy's <c>--settings</c>, which it applies to that session and never saves: <paramref name="settings"/>, with
    /// a permission for the one command line of <see cref="StandbyCommand.Line"/>, and to read <paramref name="reads"/>. On Windows agy takes a rule for the whole line only, so
    /// nothing longer passes by it, and a rule of the user's that denies or asks goes before one that allows. The user's own permissions
    /// (<paramref name="userSettings"/>, their settings.json) are given again beside it, since one document may stand in the place of the other.
    /// Null when those cannot be read for sure: nothing is added then, and agy asks as it does for any command.
    /// </summary>
    /// <param name="settings">The document SicTerm passes already; null for none.</param>
    /// <param name="userSettings">The text of the user's settings.json; null when there is none.</param>
    /// <param name="reads">The folders the command needs that agy's sandbox hides (<see cref="SandboxReads"/>).</param>
    public static string? AllowCommand(string? settings, string? userSettings, params IEnumerable<string> reads)
    {
        try
        {
            var document = settings is null ? [] : JsonNode.Parse(settings)!.AsObject();
            var user = userSettings is null ? [] : JsonNode.Parse(userSettings, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false })!.AsObject();
            var permissions = (document["permissions"] ?? user["permissions"])?.DeepClone().AsObject() ?? [];
            var allow = permissions["allow"]?.DeepClone().AsArray() ?? [];
            foreach (var rule in reads.Select(folder => "read_file(" + folder + ")").Prepend("command(" + StandbyCommand.Line + ")"))
                if (!allow.Any(entry => (string?)entry == rule)) allow.Add(rule);
            permissions["allow"] = allow;
            document["permissions"] = permissions;
            return document.ToJsonString();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or FormatException) { return null; }
    }

    /// <summary>
    /// The folders the waiting command needs that agy's sandbox hides from it: the one it is told in, and the one sic.exe is in. In auto, agy's own mode where none is
    /// given, a command runs in an app container that sees nothing of the user's profile but the workspace, the temporary folder and what a read_file rule allows; outside the
    /// profile it may read as it is (agy's documentation, and seen with 1.6.4 on December 24, 2026). Neither folder holds a secret or a result.
    /// </summary>
    public static IReadOnlyList<string> SandboxReads(string userProfile, string dataDirectory, string cliFolder)
    {
        var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userProfile)) + Path.DirectorySeparatorChar;
        return [.. new[] { StandbyFiles.Folder(dataDirectory), cliFolder }.Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))).Where(folder => folder.StartsWith(profile, StringComparison.OrdinalIgnoreCase))];
    }
}
