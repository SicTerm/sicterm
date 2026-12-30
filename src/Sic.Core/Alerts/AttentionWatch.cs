using Sic.Core.Agents;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.Core.Alerts;

/// <summary>Where a pane stands with the user as it is looked at (<see cref="AttentionWatch"/>).</summary>
/// <param name="Run">Its run now: prompts, turns and upgrade prompts are counted anew in each.</param>
/// <param name="SubAgent">A lead directs it: the user may not be looking at it even where it can be seen.</param>
/// <param name="InUse">It has the keyboard, in the tab that shows, in a window in view.</param>
/// <param name="Shell">It is a shell, whose failed commands are routine.</param>
/// <param name="LastInput">When the user last sent this run anything (<see cref="RunInput.At"/>); null for never.</param>
/// <param name="Turn">A sub-agent's latest turn, open or over: what its program says now is of that one.</param>
/// <param name="Upgrade">The number of the upgrade prompt that turn waits on now (<see cref="TurnRecord.Upgrade"/>); null for none.</param>
/// <param name="LastEnter">When the user last pressed Enter in this run (<see cref="RunInput.EnteredAt"/>); null for never.</param>
public readonly record struct AttentionPane(string Id, long Run = 0, bool SubAgent = false, bool InUse = false, bool Shell = false, long? LastInput = null, string? Turn = null, long? Upgrade = null,
    long? LastEnter = null);

/// <summary>In which ways a pane needs the user to get it going again (<see cref="AttentionWatch.BreaksOf"/>).</summary>
[Flags]
public enum PaneBreaks
{
    None = 0,
    /// <summary>Its process did not start, or ended with an error nobody asked for.</summary>
    Process = 1,
    /// <summary>The page that shows it, or its output, is lost for good, whatever its process does.</summary>
    View = 2
}

/// <summary>
/// Decides when a pane is to call the user, once for each thing it needs them for: a prompt its program reports, a failure, or what only its team
/// record tells of (a stop at the usage limit, an upgrade prompt, a failed turn). A sub-agent calls at once wherever it is, and so does any pane but
/// the one in use. That one is given <see cref="AnswerTime"/>, counted from the user's last key in it, to be answered first: they may be reading it,
/// or have left for another desktop or monitor with the window still the active one.
/// <para>The terminal, the team record and the process can each tell of one and the same stop, seconds apart. They are matched by what they are of, never
/// by how close they come: the turn, the prompt or upgrade prompt by its number, and whether the agent has worked since (<see cref="Raise"/>).</para>
/// Whether a call may sound is <see cref="AlertGate"/>'s. Used on one thread; what falls due by time alone is found at the next look. The time is
/// <paramref name="time"/>'s timestamps, which no change of the PC's clock moves.
/// </summary>
public sealed class AttentionWatch(TimeProvider? time = null)
{
    /// <summary>How long the pane in use has, without a key from the user, before it calls them.</summary>
    public static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(10);

    /// <summary>An exit this soon after the user's last key in the pane is taken for theirs.</summary>
    public static readonly TimeSpan OwnExit = TimeSpan.FromSeconds(5);

    /// <summary>What a pane tells of. The first four are the terminal's, the next three the team record's, and the last two the pane's own.</summary>
    [Flags]
    private enum Tells
    {
        None = 0,
        /// <summary>A permission or a sign-in: never a word for a stop at the usage limit.</summary>
        Permission = 1,
        /// <summary>Any other prompt the program named.</summary>
        Question = 2,
        /// <summary>A prompt it did not name.</summary>
        Unnamed = 4,
        Error = 8,
        Limit = 16,
        TurnFailed = 32,
        Upgrade = 64,
        /// <summary><see cref="PaneBreaks.Process"/>: often the end of a failure told already.</summary>
        Ended = 128,
        /// <summary><see cref="PaneBreaks.View"/>: SicTerm's own trouble, which nothing the agent says accounts for.</summary>
        ViewLost = 256
    }

    /// <summary>What was told of a turn since the agent last worked, whether the user was called for it or not.</summary>
    /// <param name="At">When the last of it that was news came.</param>
    private sealed record Told(string? Turn, Tells What, long At);

    /// <summary>A need of the pane in use that waits for the user's answer. <paramref name="Prompt"/> is null for a failure.</summary>
    private sealed record Need(Tells What, long? Prompt, long Since);

    private sealed class Seen(long run)
    {
        public long Run => run;
        public PromptSnapshot Said { get; set; } = PromptSnapshot.None;
        public PaneBreaks Broken { get; set; }
        /// <summary>The turn whose end, at the limit or by an error, was told: it ends once.</summary>
        public string? StoppedTurn { get; set; }
        /// <summary>The last upgrade prompt told of. It is the same one after a takeover and a hand-back.</summary>
        public (string? Turn, long Number)? Upgrade { get; set; }
        public Told? Told { get; set; }
        /// <summary>When the view was lost, while it still is. Of the pane and not of a turn: no work, turn or conversation of the agent's brings it back.</summary>
        public long? ViewLostAt { get; set; }
        public Need? Waiting { get; set; }
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, Seen> _panes = new(StringComparer.Ordinal);
    private bool _on = true;

    /// <summary>
    /// Whether the user wants to be called at all: off while the sounds are muted, or this one is not wanted. What happens then is taken note of and is over: nothing is kept for
    /// later, and what waited as it was turned off waits no more.
    /// </summary>
    public bool On
    {
        get => _on;
        set
        {
            _on = value;
            if (!value) foreach (var seen in _panes.Values) seen.Waiting = null;
        }
    }

    /// <summary>Whether a pane in use has yet to be answered, so that the looks must go on.</summary>
    public bool Waiting => _panes.Values.Any(seen => seen.Waiting is not null);

    public void Forget(string id) => _panes.Remove(id);

    /// <summary>Looks at a pane, after each report of its program's and now and then. True when it is to call the user now.</summary>
    /// <param name="said">What its program last said of itself; a prompt said again keeps its number (<see cref="PromptSnapshot.Prompt"/>).</param>
    /// <param name="running">Whether its process runs: no prompt outlives it.</param>
    /// <param name="broken">What of the pane is broken (<see cref="BreaksOf"/>). Each calls for itself.</param>
    public bool Look(AttentionPane pane, PromptSnapshot said, bool running, PaneBreaks broken)
    {
        var seen = Of(pane);
        var (before, news) = (seen.Said, broken & ~seen.Broken);
        (seen.Said, seen.Broken) = (said, broken);
        var waits = running && said.Waits;
        // An agent at an upgrade prompt that says it works has not got past it.
        if (said.State == ProgramState.Working && before.State != ProgramState.Working && pane.Upgrade is null) seen.Told = null;
        if (seen.Waiting is { } need && Over(need)) seen.Waiting = null;

        var calls = false;
        if (waits && said.Prompt != before.Prompt) calls |= Raise(seen, pane, pane.Turn, PromptOf(said), said.Prompt);
        if (!pane.Shell && said.State == ProgramState.Error && before.State != ProgramState.Error) calls |= Raise(seen, pane, pane.Turn, Tells.Error);
        if ((news & PaneBreaks.View) != 0)
        {
            calls |= Raise(seen, pane, pane.Turn, Tells.ViewLost);
            seen.ViewLostAt = _time.GetTimestamp();
        }
        if ((news & PaneBreaks.Process) != 0) calls |= Raise(seen, pane, pane.Turn, Tells.Ended);
        // Only now: a start that failed for want of its page has let go of that by the time it says so.
        if ((broken & PaneBreaks.View) == 0) seen.ViewLostAt = null;
        if (seen.Waiting is { } due && _time.GetElapsedTime(pane.LastInput is { } input && input > due.Since ? input : due.Since) >= AnswerTime)
        {
            seen.Waiting = null;
            calls = true;
        }
        return calls;

        // A prompt is over with its answer; a key in it only gives it more time. A failure has none: the user's key in the pane says that they saw it.
        bool Over(Need need) => need.Prompt is { } prompt ? !waits || said.Prompt != prompt
            : pane.LastInput > need.Since || need.What switch
            {
                Tells.Ended => (broken & PaneBreaks.Process) == 0,
                Tells.ViewLost => (broken & PaneBreaks.View) == 0,
                _ => said.State is ProgramState.Working or ProgramState.Blocked
            };
    }

    /// <summary>
    /// A line that <see cref="TeamCommsLog.Observe"/> made of a sub-agent. True when it is to call the user now: a stop at the usage limit, a prompt for an
    /// upgrade, which no report tells of, or a failed turn. Any other prompt is the terminal's to tell, and replies and exits are routine.
    /// </summary>
    public bool Team(AttentionPane pane, CommsEntry entry)
    {
        var seen = Of(pane);
        if (entry is { Kind: CommsKind.Blocked, Detail: WaitAnswer.QuotaUpgrade })
        {
            if (entry.Upgrade is { } number)
            {
                // The team record tells of it once more when the sub-agent is handed back with that prompt still there.
                if (seen.Upgrade == (entry.Turn, number)) return false;
                seen.Upgrade = (entry.Turn, number);
            }
            return Raise(seen, pane, entry.Turn, Tells.Upgrade);
        }
        if (entry.Kind is not (CommsKind.Quota or CommsKind.TurnEnded)) return false;
        if (entry.Turn is not null && entry.Turn == seen.StoppedTurn) return false;
        seen.StoppedTurn = entry.Turn;
        return Raise(seen, pane, entry.Turn, entry.Kind == CommsKind.Quota ? Tells.Limit : Tells.TurnFailed);
    }

    /// <summary>
    /// The agent in the pane went on to another conversation: what it needed in the one it left is over. That is found out only later, when it may wait on a prompt of the one there
    /// is now, which still counts. Leaving a conversation takes an Enter (<c>/clear</c>, <c>/resume</c>), so a prompt that came after the last one is of the new, whatever other keys
    /// came since: arrows in its choices, say.
    /// </summary>
    public void NewConversation(AttentionPane pane)
    {
        var seen = Of(pane);
        seen.Told = null;
        if (seen.Waiting is { } need && pane.LastEnter > need.Since) seen.Waiting = null;
    }

    /// <summary>
    /// Whether an exit needs the user: an agent's own, with an error, that nobody asked for. Not a shell's, whose code is its last command's, nor one by
    /// Ctrl+C or right after the user's own keys. Judged once, as the process ends.
    /// </summary>
    /// <param name="sinceInput">How long ago the user last sent that run anything (<see cref="RunInput.Since"/>); null for never.</param>
    public static bool FailedExit(int code, bool shell, bool asked, TimeSpan? sinceInput) =>
        !shell && !asked && code is not (0 or 130 or unchecked((int)0xC000013A)) && !(sinceInput < OwnExit);

    /// <summary>
    /// Whether, and how, a pane needs the user to get it going again: its process did not start or failed (<see cref="FailedExit"/>), or it runs where nobody can see it, its output or the
    /// page that shows it being lost for good. A <see cref="SessionProcess.Failed"/> alone is none while the process runs: the page reports errors it goes on after, too.
    /// </summary>
    /// <param name="running">Whether the process runs, whatever <paramref name="process"/> says of it.</param>
    public static PaneBreaks BreaksOf(SessionProcess process, bool running, bool exitFailed, bool outputLost, bool viewLost) =>
        (outputLost || viewLost ? PaneBreaks.View : PaneBreaks.None)
        | (process == SessionProcess.Exited && exitFailed || process == SessionProcess.Failed && !running ? PaneBreaks.Process : PaneBreaks.None);

    private Seen Of(AttentionPane pane) => _panes.TryGetValue(pane.Id, out var seen) && seen.Run == pane.Run ? seen : _panes[pane.Id] = new(pane.Run);

    private static Tells PromptOf(PromptSnapshot said) => said.Kind switch { null => Tells.Unnamed, "permission" or "auth" => Tells.Permission, _ => Tells.Question };

    /// <summary>What may have told already of the stop that <paramref name="what"/> tells of, in the same turn with no work since.</summary>
    private static Tells Others(Tells what) => what switch
    {
        // An agent at its limit says that it failed, or asks what to do about it; its records confirm the limit some seconds later, or have before.
        Tells.Question or Tells.Unnamed => Tells.Limit,
        Tells.Error => Tells.Limit | Tells.TurnFailed,
        Tells.Limit => Tells.Question | Tells.Unnamed | Tells.Error | Tells.Upgrade | Tells.Ended,
        Tells.TurnFailed => Tells.Error | Tells.Ended,
        Tells.Ended => Tells.Error | Tells.Limit | Tells.TurnFailed,
        _ => Tells.None
    };

    private bool Raise(Seen seen, AttentionPane pane, string? turn, Tells what, long? prompt = null)
    {
        var now = _time.GetTimestamp();
        var told = seen.Told is { } last && last.Turn == turn ? last : null;
        var known = IsKnown();
        seen.Told = new(turn, (told?.What ?? Tells.None) | what, known && told is not null ? told.At : now);
        if (known || !On) return false;
        var waits = pane.InUse && !pane.SubAgent;
        seen.Waiting = waits ? new(what, prompt, now) : null;
        return !waits;

        bool IsKnown()
        {
            // The program's own word for the upgrade prompt that is there still, and was told.
            if (what == Tells.Unnamed && pane.Upgrade is { } number && seen.Upgrade == (turn, number)) return true;
            // Its process ends where nobody could see it, and nobody has come since that was told.
            if (what == Tells.Ended && seen.ViewLostAt is { } lost && !(pane.LastInput > lost)) return true;
            // The same one telling again tells of something new.
            if (told is null || (told.What & what) != 0) return false;
            // And the other way round: the prompt without a name that it still waits on.
            if (what == Tells.Upgrade) return (told.What & Tells.Unnamed) != 0 && seen.Said is { Waits: true, Kind: null };
            // One that breaks off after the user has dealt with its failure needs them again.
            return (told.What & Others(what)) != 0 && !(what == Tells.Ended && pane.LastInput > told.At);
        }
    }
}
