using Sic.Core.Agents;
using Sic.Core.Terminals;

namespace Sic.Core.Teams;

/// <summary>
/// Where one of a sub-agent's turns stands. Quota: it ended at the sub-agent's usage limit, for good. Error: it failed on an
/// error the agent reported (Claude Code's StopFailure other than its usage limit). Void: a turn the sub-agent began on its own
/// ended with no new reply, so it holds nothing for the lead.
/// </summary>
public enum TurnStatus { Working, Blocked, Done, Interrupted, Exited, Quota, Error, Void }

/// <summary>One turn the lead started (a spawn's first message or a send), with its reply once it ended, or its stop at a usage limit.</summary>
public sealed record TurnRecord(string Id, TurnStatus Status, DateTimeOffset StartedAt, DateTimeOffset? EndedAt = null, string? Reply = null,
    string? EndedBy = null, string? BlockedKind = null, QuotaStop? Quota = null)
{
    /// <summary>
    /// What the turn waits for in the sub-agent's transcript: the marker its message carries and where the transcript stood as it
    /// was sent (<see cref="TurnExpectation"/>). Null for a turn begun without a marker.
    /// </summary>
    public TurnExpectation? Expect { get; init; }

    /// <summary>
    /// The sub-agent began this turn on its own after <see cref="Follows"/> ended (a background task's notice, say): work no
    /// request of the lead's asked for, shown to the lead as a turn of its own (<see cref="ChildTurns.PendingTurns"/>).
    /// </summary>
    public bool Self { get; init; }

    /// <summary>For a turn of the sub-agent's own, the turn it followed.</summary>
    public string? Follows { get; init; }

    /// <summary>After a takeover and Hand back: <see cref="TurnTakeover.Assisted"/> or <see cref="TurnTakeover.Redirected"/>; null otherwise.</summary>
    public string? Takeover { get; init; }

    /// <summary>With <see cref="TurnTakeover.Redirected"/>, the messages the user typed to the sub-agent while it was theirs, capped (<see cref="TurnTakeover.Cap"/>).</summary>
    public IReadOnlyList<string>? UserMessages { get; init; }

    /// <summary>With <see cref="TurnStatus.Error"/>, the error's type as the agent named it (<see cref="QuotaSignals.ClaudeErrors"/>).</summary>
    public string? Error { get; init; }

    /// <summary>With <see cref="WaitAnswer.QuotaUpgrade"/> as what it waits for, which such prompt it is (<see cref="ChildTurns.UpgradeShown"/>): the same one after a takeover and a hand-back.</summary>
    public long? Upgrade { get; init; }

    /// <summary>The agent said work it started was still running as the turn ended (Claude Code's background_tasks): a hint, nothing more.</summary>
    public bool MoreExpected { get; init; }

    /// <summary>
    /// For a turn of the sub-agent's own, where its transcript stood as that work began (a position, with its file's stamp, and no
    /// marker): its reply is looked for only after it (<see cref="TranscriptTail.AfterPosition"/>). Null until the host has read it.
    /// </summary>
    public TurnExpectation? SelfStart { get; init; }

    /// <summary>
    /// <see cref="SelfStart"/> was read after the work began, not known as it began: a reply written before that read lies before
    /// it, so a reply dated since the turn began counts first.
    /// </summary>
    public bool SelfStartLate { get; init; }

    /// <summary>The model the session ran as the turn ended, kept with the turn, so a later switch never changes an earlier answer.</summary>
    public string? Model { get; init; }

    /// <summary>With a reply of a marked request, where the transcript stood with that request's work in it and nothing later, as the read that confirmed it found; null when that is not known.</summary>
    public ChildStand? ReplyEnd { get; init; }

    /// <summary>It is from before its sub-agent was joined to its lead again (<see cref="ChildTurns.Restore"/>): its result is there to be asked for, and wakes nobody.</summary>
    public bool Restored { get; init; }
}

/// <summary>
/// What a takeover did to the lead's turn, once the user handed the sub-agent back (hand-back option D): the reply comes back as
/// done, held until Hand back, flagged <see cref="Assisted"/> when the user sent no message of their own (an answer to a prompt or
/// a question is none), or <see cref="Redirected"/> when they did, with those messages, capped. They are the user's words, context
/// only: they grant the lead nothing.
/// </summary>
public static class TurnTakeover
{
    public const string Assisted = "user_assisted", Redirected = "user_redirected";

    /// <summary>The most messages passed on, the newest; the longest one, and all of them together, in characters.</summary>
    public const int MaxMessages = 5, MaxMessage = 1000, MaxTotal = 3000;

    /// <summary>
    /// The user's messages as the lead gets them: the newest <see cref="MaxMessages"/> with words, oldest first, each cleaned and cut
    /// at <see cref="MaxMessage"/> characters, and older ones left out once <see cref="MaxTotal"/> is reached.
    /// </summary>
    public static IReadOnlyList<string> Cap(IEnumerable<string?> messages)
    {
        var kept = new List<string>();
        var total = 0;
        foreach (var message in messages.Reverse())
        {
            var text = TeamText.Clean(message).Trim();
            if (text.Length == 0) continue;
            if (text.Length > MaxMessage) text = text[..(MaxMessage - 1)] + "…";
            if (kept.Count >= MaxMessages || total + text.Length > MaxTotal) break;
            kept.Add(text);
            total += text.Length;
        }
        kept.Reverse();
        return kept;
    }
}

/// <summary>What the user's typing into a sub-agent did.</summary>
public enum InputOutcome
{
    /// <summary>It answered a prompt the sub-agent was waiting on: help, and the lead keeps control.</summary>
    BlockedAssist,
    /// <summary>The user took the sub-agent over: the lead's sends and close are refused until it is handed back.</summary>
    TakeOver,
    /// <summary>The user already had it.</summary>
    AlreadyUser,
    /// <summary>
    /// It is a key prompts are answered with, into a sub-agent at work that has shown no prompt: the prompt may only not have been told of yet. The lead keeps
    /// control until that is known, <see cref="ChildTurns.UnsureGrace"/> at most (<see cref="ChildTurns.SettleUnsure"/>).
    /// </summary>
    Unsure
}

/// <summary>A <c>wait</c>'s answer: the turn's state, and its reply once it has one.</summary>
/// <param name="Status">done, blocked, exited, taken_over, interrupted, error, quota or still_working.</param>
/// <param name="Stop">With quota, how the turn stopped (<see cref="QuotaAnswer"/> words it); null otherwise.</param>
/// <param name="Takeover">After a takeover and Hand back, <see cref="TurnTakeover.Assisted"/> or <see cref="TurnTakeover.Redirected"/>.</param>
/// <param name="UserMessages">With <see cref="TurnTakeover.Redirected"/>, the user's own messages to the sub-agent, capped.</param>
/// <param name="LaterTurn">The newest turn the sub-agent began on its own after this one ended, when only such turns followed it.</param>
/// <param name="MoreExpected">The agent said work it started was still running as the turn ended: a hint only.</param>
public sealed record WaitAnswer(string Status, string Turn, string? Reply = null, string? Kind = null, string? Model = null, QuotaStop? Stop = null,
    string? Takeover = null, IReadOnlyList<string>? UserMessages = null, string? LaterTurn = null, bool MoreExpected = false, bool Repeats = false)
{
    public const string Done = "done", Blocked = "blocked", Exited = "exited", TakenOver = "taken_over", Interrupted = "interrupted", StillWorking = "still_working",
        Quota = "quota", Error = "error";

    /// <summary>The <see cref="Kind"/> of an interrupted turn the sub-agent cut off itself, with no takeover (<see cref="ChildTurns.TryEndCutOff"/>).</summary>
    public const string AgentEnded = "agent_ended";

    /// <summary>The <see cref="Kind"/> of an interrupted turn whose transcript closed it with no reply (<see cref="ChildTurns.TryEndUnanswered"/>, <see cref="ChildTurns.TryAbandon"/>).</summary>
    public const string NoReply = "no_reply";

    /// <summary>The <see cref="Kind"/> of an open turn its lead (<c>end_turn</c>) or the user (the pane's End turn) ended with no reply (<see cref="ChildTurns.End"/>).</summary>
    public const string EndedByLead = "ended_by_lead", EndedByUser = "ended_by_user";

    /// <summary>
    /// The <see cref="Kind"/> of a turn of before its sub-agent was joined again (<see cref="ChildTurns.Restore"/>): it was open as SicTerm closed, or as the
    /// sub-agent's process ended, and is not shown to have finished; or it had, and its reply is not found again.
    /// </summary>
    public const string SicTermRestarted = "sicterm_restarted", SessionEnded = "session_ended", ReplyUnavailable = "reply_unavailable";

    /// <summary>
    /// The <see cref="Kind"/> of a blocked turn that stopped at the sub-agent's usage limit and asks there for another plan, credits or another model
    /// (<see cref="AgyQuotaScreen"/>). Unlike any other prompt its lead is told of it at once, once (<see cref="ChildTurns.Attention"/>).
    /// </summary>
    public const string QuotaUpgrade = "quota_upgrade";

    /// <summary>Whether the answer is of such a prompt; with <see cref="Repeats"/>, of one the lead was told of, or is being told of, by another answer.</summary>
    public bool AsksForUpgrade => Status == Blocked && Kind == QuotaUpgrade;

    /// <summary>The kinds an interrupted turn's answer names.</summary>
    internal static bool IsInterruptKind(string? word) => word is AgentEnded or NoReply or EndedByLead or EndedByUser or SicTermRestarted or SessionEnded or ReplyUnavailable;
}

/// <summary>What <see cref="ChildTurns.End"/> did.</summary>
public enum TurnEndResult
{
    /// <summary>The open turn ended with no reply.</summary>
    Ended,
    /// <summary>The turn had already ended, or a later turn has begun since.</summary>
    NotOpen,
    /// <summary>The user has the sub-agent: its lead ends nothing.</summary>
    TakenOver,
    /// <summary>The sub-agent waits on a prompt only the user answers: its lead ends nothing.</summary>
    Blocked,
    /// <summary>Something that bears on the turn changed since the check began (a question, a report, a takeover): nothing was ended.</summary>
    Changed
}

/// <summary>Why a sub-agent's turn may have stopped at its usage limit, as <see cref="ChildTurns.QuotaSuspect"/> sees it.</summary>
public enum QuotaSuspicion
{
    /// <summary>Its own record of the turn's end says so (<see cref="TurnFailure"/>): nothing is suspected, and its records are read for which pool, until when.</summary>
    Recorded,
    /// <summary>It reported an error.</summary>
    Error,
    /// <summary>It reported done or idle after working on the turn: once no reply is found, a usage limit may explain it.</summary>
    Stopped,
    /// <summary>It waits on a prompt other than a permission: only its own session's windows at their limit make that a stop.</summary>
    Blocked
}

/// <summary>
/// One sub-agent's turns and who drives it, as plain state fed by the host: the agent's status reports, the Stop hook's report,
/// a transcript confirmation, the process's exit and the user's typing. A turn begun with a marker (<see cref="TurnRecord.Expect"/>:
/// every turn the host begins) ends only on the reply to the request that carries it: a Stop hook's report, or a status report of
/// done or idle after work, asks the host to look in the transcript (<see cref="EndPending"/>), and the host confirms the reply it
/// finds there (<see cref="TryConfirm(string, long, string, string?)"/>). An unmarked turn also waits for transcript confirmation.
/// Any turn ends on the process's exit. A quiet terminal ends nothing. Typing into a sub-agent that waits on a prompt, or shows a question of its own the host found in its transcript,
/// answers it (<see cref="InputOutcome.BlockedAssist"/>); typing into one that is idle or working, or Take over, hands it to the
/// user, whose own turns are not the lead's, until Hand back. Hand back reopens a marked turn the takeover cut off, so a reply the
/// sub-agent goes on to give that message still reaches its lead under the same turn: as done, flagged for what the user did
/// (<see cref="TurnTakeover"/>). One lifecycle for every agent: a turn's reply is done and never changes after; work the
/// sub-agent starts on its own afterwards (a Working report, or a Stop, after the lead's turn ended) is a turn of its own
/// (<see cref="TurnRecord.Self"/>), void when it ends with no new reply. A turn that fails on an error the agent reports ends as
/// error (<see cref="ErrorFired"/>); one that never gets any evidence ends only when its lead or the user ends it (<see cref="End"/>).
/// A turn that stops at the sub-agent's usage limit (<see cref="QuotaHit"/>) is over for good: every <c>wait</c> on it answers quota,
/// the lead may not send to it, and the user's typing into it takes it over, so a rescue in the pane never runs under the lead
/// while the lead fails over elsewhere.
/// </summary>
public sealed class ChildTurns(TurnSignal signal, Func<DateTimeOffset>? clock = null)
{
    /// <summary>How long after an answer to a prompt the user's keys still count as that answer (an Enter after the y, arrows in a menu).</summary>
    public static readonly TimeSpan AssistGrace = TimeSpan.FromSeconds(3);

    /// <summary>How long a key that may answer a prompt nothing has told of yet waits for word of one (<see cref="InputOutcome.Unsure"/>).</summary>
    public static readonly TimeSpan UnsureGrace = TimeSpan.FromSeconds(3);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly List<TurnRecord> _turns = [];
    private readonly List<TaskCompletionSource> _waiters = [];
    /// <summary>The turns whose reply an answer has given the lead.</summary>
    private readonly HashSet<string> _collected = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private ProgramState? _reported;
    private bool _exited;
    /// <summary>What the agent said it waits for, with <see cref="_reported"/> blocked.</summary>
    private string? _reportedKind;
    private DateTimeOffset _assistUntil = DateTimeOffset.MinValue;

    /// <summary>One prompt the user answers: of one run of the pane, one conversation, one turn, by its number (<see cref="PromptSnapshot.Prompt"/>). Only a conversation that is not known yet fits any.</summary>
    private readonly record struct Answered(long Run, string? Session, string? Turn, long Prompt)
    {
        public bool Fits(Answered key) => Run == key.Run && Turn == key.Turn && Prompt == key.Prompt
            && SameConversation(Session, key.Session);
    }

    private static bool SameConversation(string? one, string? other) => one is null || other is null || string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The conversation the sub-agent's pane is in now, null while that is not known. A key that waits (<see cref="InputOutcome.Unsure"/>) was the answer to a prompt found later only
    /// in the conversation it was pressed in. Asked inside the lock and from any thread, so it does no more than read.
    /// </summary>
    public Func<string?>? Conversation { get; set; }

    /// <summary>The prompt <see cref="_assistUntil"/> is for: the grace of one is none for another, nor for another turn, conversation or run.</summary>
    private Answered _assistFor;

    /// <summary>The first of the keys that may have answered a prompt nothing has told of, until it is known, and the line an Enter among them sent.</summary>
    /// <param name="For">What it was pressed in, with the number of the last prompt before it.</param>
    /// <param name="Version">The program's newest report as it was pressed (<see cref="PromptSnapshot.Version"/>): only a later one can be of the prompt it answered.</param>
    /// <param name="Own">What is to be done of each Enter among them once they turn out to be the user's own (<see cref="UserEntered"/>).</param>
    private sealed record UnsureKey(Answered For, long Version, DateTimeOffset At, DateTimeOffset Until, (DraftSubmit Kind, Submission Sent)? Line = null)
    {
        public IReadOnlyList<Action> Own { get; init; } = [];
    }
    private UnsureKey? _unsure;
    /// <summary>The turn ended with such a key unsettled, and the user has the sub-agent for it: <see cref="SettleUnsure"/> is still to say so.</summary>
    private bool _takenLate;
    /// <summary>Of <see cref="UnsureKey.Own"/>, what is due, outside the lock (<see cref="Raise"/>).</summary>
    private readonly List<Action> _due = [];
    /// <summary>The program's report <see cref="_reported"/> is of, when that is known.</summary>
    private PromptSnapshot? _said;

    /// <summary>The upgrade prompt shown in the open turn (<see cref="UpgradeShown"/>), and the last one the lead was told of.</summary>
    private (string Turn, long Instance)? _upgrade, _upgradeTold;
    private bool _workedSinceTurnBegan;
    private bool _readDuringTakeover;
    /// <summary>The user took the sub-agent over after its turn stopped at its limit: it is the user's to rescue, not stopped.</summary>
    private bool _quotaRescued;
    /// <summary>
    /// A Stop hook reported a stop since the lead's marked turn began, and no work since: its end is pending on the transcript.
    /// Work reported after it drops it, as that Stop was not this turn's end.
    /// </summary>
    private bool _stopSinceTurnBegan;
    /// <summary>
    /// A usage-limit stop the hook reported, with when it fired by its own clock, for the lead's turn the takeover cut off: while
    /// the user had the sub-agent, or after the hand-back reopened that turn (<see cref="HandBack"/>). Held until the transcript says whose it was.
    /// </summary>
    private (QuotaStop Stop, DateTimeOffset At)? _takeoverQuota;
    /// <summary>When the newest of the stops held with <see cref="_takeoverQuota"/> fired: the sub-agent is at its limit from then until a later Stop shows it working again.</summary>
    private DateTimeOffset? _takeoverQuotaLast;
    /// <summary>When the last Stop hook fired, by its own clock, whoever's turn it was.</summary>
    private DateTimeOffset? _lastStopAt;
    /// <summary>The lead's latest turn was reopened at a hand-back (<see cref="HandBack"/>).</summary>
    private bool _reopened;
    /// <summary>The last Stop hook said work the agent started was still running (Claude Code's background_tasks): a hint for the turn it ends.</summary>
    private bool _lastStopBackground;
    /// <summary>
    /// The last Stop said such work still ran, and nothing but working was reported since: Claude Code reports work for as long as it runs
    /// (from 2.1.326), so that report says nothing of a turn (<see cref="Reported"/>), and only the transcript does (<see cref="ShowOver"/>).
    /// </summary>
    private bool _tasksReported;
    /// <summary>With <see cref="_tasksReported"/>: the transcript showed the turn that Stop was of to be over. Until then a hook may have continued it.</summary>
    private bool _overShown;
    // Match each Enter once, in order. A queued prompt may be dated only when earlier work finishes.
    // Its window stays open until the next takeover. Other prompts get a short flush allowance.
    internal readonly record struct Submission(DateTimeOffset Start, DateTimeOffset Sent, bool Queued, DateTimeOffset? Until = null)
    {
        public Submission HandedBack(DateTimeOffset flushUntil) => this with { Until = Queued ? DateTimeOffset.MaxValue : flushUntil };

        public bool Matches(DateTimeOffset? at)
        {
            if (at is not { } time || Until is not { } end || time > end) return false;
            // Antigravity records whole seconds. Compare both lower bounds at the precision of the record.
            if (time.Ticks % TimeSpan.TicksPerSecond == 0)
                return time.ToUnixTimeSeconds() >= Start.ToUnixTimeSeconds() && time.ToUnixTimeSeconds() >= Sent.ToUnixTimeSeconds();
            return time >= Start && time.ToUnixTimeMilliseconds() >= Sent.ToUnixTimeMilliseconds();
        }
    }

    private readonly List<Submission> _submissions = [];
    private DateTimeOffset? LastSubmittedAt => _submissions.Count == 0 ? null : _submissions[^1].Sent;
    /// <summary>When the agent last reported done or idle, by SicTerm's clock.</summary>
    private DateTimeOffset? _lastRestAt;
    /// <summary>A failure (its type) the hook reported, with when it fired, for the lead's turn a takeover cut off: settled at the hand-back.</summary>
    private (string Error, DateTimeOffset At)? _takeoverError;
    /// <summary>The agent reported work or a prompt after the user's last Enter (<see cref="LastSubmittedAt"/>): its rest after that ends the request.</summary>
    private bool _workedSinceSubmitted;
    /// <summary>When the agent last went from work to rest after the user's last Enter, by SicTerm's clock; a repeated rest report is not one.</summary>
    private DateTimeOffset? _restAfterSubmittedAt;
    /// <summary>When the user last took the sub-agent over, by SicTerm's clock: a takeover after a stop at the usage limit is the user's rescue.</summary>
    private DateTimeOffset? _takenOverAt;
    /// <summary>
    /// Where the transcript last stood with every turn so far written before it: a send's baseline, or a position the host read
    /// while the latest turn was still open. A turn the sub-agent begins on its own starts from it (<see cref="TurnRecord.SelfStart"/>).
    /// </summary>
    private TurnExpectation? _boundary;

    /// <summary>How the turn the user holds since before a restart came out: what it is once they hand the sub-agent back.</summary>
    private TurnRecord? _heldResult;

    /// <summary>
    /// The turns of a sub-agent that is joined to its lead again (<see cref="RejoinVerdict.Join"/>), from its record and its transcript: each request under
    /// its own id, over one way or another (<see cref="SavedTurn.Restored"/>), and still to be asked for when the lead had not read it. None of them
    /// wakes the lead. The user keeps the sub-agent when it was theirs, or when they used it meanwhile.
    /// </summary>
    /// <param name="byHand">They used it meanwhile (<see cref="RejoinDecision.ByHand"/>).</param>
    public static ChildTurns Restore(TurnSignal signal, SavedTeam team, RejoinRead read, bool byHand, Func<DateTimeOffset>? clock = null)
    {
        var turns = new ChildTurns(signal, clock);
        lock (turns._gate)
        {
            var now = turns._clock();
            foreach (var saved in team.Turns ?? [])
            {
                turns._turns.Add(saved.Restored(read.Turns.FirstOrDefault(turn => turn.Number == saved.Number), turns.ReplyEvidence, now));
                if (saved.Collected) turns._collected.Add(turns._turns[^1].Id);
            }
            turns._turnNumber = team.LastTurn;
            turns.Model = turns._turns.LastOrDefault(turn => turn.Model is not null)?.Model;
            // Whatever it does from here on is later than all of them.
            if (read.Stands.Position is { } stands) turns._boundary = new("", stands, read.Stands.Stamp);
            if (byHand || team.Control == ChildControl.User)
            {
                turns.Control = ChildControl.User;
                turns._takenOverAt = now;
                turns._quotaRescued = turns._turns is [.., { Status: TurnStatus.Quota }];
            }
            if (team is { Control: ChildControl.User, Turns: [.., { Interrupted: SavedTurn.TakenOver }] })
            {
                turns._heldResult = turns._turns[^1];
                turns._turns[^1] = turns._heldResult with { Status = TurnStatus.Interrupted, EndedBy = SavedTurn.TakenOver, Reply = null, ReplyEnd = null, Takeover = null };
            }
            turns._readHeld = byHand;
        }
        return turns;
    }

    private bool _readHeld;

    /// <summary>The user worked with the sub-agent while no lead had it: what was said then is not its lead's to read until they hand it back.</summary>
    public bool ReadHeld { get { lock (_gate) return _readHeld; } }

    public TurnSignal Signal { get; } = signal;
    public ChildControl Control { get; private set; } = ChildControl.Lead;

    // Moved under the lock with every change of who drives the sub-agent and every result collected (WakeVersion).
    private long _wakeVersion;

    /// <summary>
    /// A number that moves, under the lock, whenever a result a wake may be for could stop being one: a takeover, a hand-back or a
    /// result collected. A wake about to go compares it with the one taken before anything was read.
    /// </summary>
    public long WakeVersion { get { lock (_gate) return _wakeVersion; } }
    public string? Model { get; private set; }
    public IReadOnlyList<TurnRecord> Turns { get { lock (_gate) return _turns.ToArray(); } }
    public TurnRecord? Current { get { lock (_gate) return _turns.Count == 0 ? null : _turns[^1]; } }

    /// <summary>Raised after any change, outside the lock.</summary>
    public event Action? Changed;

    /// <summary>
    /// The sub-agent's state now: exited, stopped at its usage limit, waiting on the user, working, or idle; starting while the
    /// lead's turn has begun and the agent has not yet reported work for it. An idle or done reported in that time is still the
    /// start: Codex reports idle after a typed line whose Enter it did not take, and the host presses Enter again only while the
    /// turn is starting. Stopped at its limit lasts until the lead's next turn, or until the user takes it over.
    /// </summary>
    public ChildState State
    {
        get
        {
            lock (_gate)
            {
                if (_exited) return ChildState.Exited;
                if (QuotaStoppedLocked) return ChildState.Quota;
                var turnOpen = _turns.Count > 0 && _turns[^1].Status == TurnStatus.Working;
                if (_upgrade is not null) return ChildState.Blocked;
                return _reported switch
                {
                    ProgramState.Blocked => ChildState.Blocked,
                    ProgramState.Working => ChildState.Working,
                    null or ProgramState.Idle or ProgramState.Done when turnOpen && !_workedSinceTurnBegan => ChildState.Starting,
                    _ => turnOpen ? ChildState.Working : ChildState.Idle
                };
            }
        }
    }

    /// <summary>
    /// Everything the sub-agent holds for the lead, every turn counted: the newest turn while it works or waits on a prompt, and
    /// each terminal turn not collected yet (an older result is not hidden by a newer turn); nothing while the user has it.
    /// </summary>
    public IReadOnlyList<ChildPending> AllPending()
    {
        lock (_gate)
        {
            if (Control == ChildControl.User || _turns.Count == 0) return [];
            var pending = new List<ChildPending>();
            if (_turns[^1].Status == TurnStatus.Working) pending.Add(ChildPending.Working);
            else if (_turns[^1].Status == TurnStatus.Blocked) pending.Add(ChildPending.Blocked);
            foreach (var turn in _turns)
                if (!_collected.Contains(turn.Id))
                    if (turn is { Restored: true, Status: TurnStatus.Done or TurnStatus.Error or TurnStatus.Quota }) pending.Add(ChildPending.Restored);
                    else if (turn.Status is TurnStatus.Done or TurnStatus.Error) pending.Add(ChildPending.Ready);
                    else if (turn.Status == TurnStatus.Quota) pending.Add(ChildPending.Quota);
            return pending;
        }
    }

    /// <summary>
    /// What this sub-agent holds for its lead: its latest turn, the lead's or its own, still working or
    /// waiting on a prompt, or done or failed with an answer no wait has given the lead yet; nothing while the user has it.
    /// </summary>
    public ChildPending Pending
    {
        get
        {
            lock (_gate)
            {
                if (Control == ChildControl.User || _turns.Count == 0) return ChildPending.None;
                var turn = _turns[^1];
                return turn.Status switch
                {
                    TurnStatus.Working => ChildPending.Working,
                    TurnStatus.Blocked => ChildPending.Blocked,
                    TurnStatus.Done or TurnStatus.Error when !_collected.Contains(turn.Id) => ChildPending.Ready,
                    TurnStatus.Quota when !_collected.Contains(turn.Id) => ChildPending.Quota,
                    _ => ChildPending.None
                };
            }
        }
    }

    /// <summary>
    /// The turns its lead has not heard the end of (ls's <c>pending_turns</c>): each still working or waiting on a prompt, held
    /// while the user has the sub-agent, or ended with an answer no <c>wait</c> has given yet; the sub-agent's own turns among
    /// them, and none that ended void. Each with the status a <c>wait</c> would answer now.
    /// </summary>
    public IReadOnlyList<(TurnRecord Turn, string Status)> PendingTurns
    {
        get
        {
            lock (_gate)
                return [.. _turns.Where(turn => turn.Status != TurnStatus.Void && (turn.Status is TurnStatus.Working or TurnStatus.Blocked || !_collected.Contains(turn.Id)))
                    .Select(turn => (turn, StatusLocked(turn)))];
        }
    }

    /// <summary>
    /// Every turn that ended with a result no <c>wait</c> has given the lead (done, at the usage limit, or failed), the sub-agent's own among them: what a wake
    /// is for (<see cref="TeamWake"/>), older ones behind a newer turn too, and those from before it was joined again (<see cref="TurnRecord.Restored"/>). None that ended void, interrupted or with the process, and none while the user has it.
    /// </summary>
    public IReadOnlyList<TurnRecord> Uncollected
    {
        get
        {
            lock (_gate)
                return Control == ChildControl.User ? [] : [.. _turns.Where(turn => turn.Status is TurnStatus.Done or TurnStatus.Quota or TurnStatus.Error && !_collected.Contains(turn.Id))];
        }
    }

    /// <summary>The lead's last turn stopped at the usage limit, which has not reset since as far as is known, and the user has not taken the sub-agent over since.</summary>
    private bool QuotaStoppedLocked => _turns.Count > 0 && _turns[^1].Status == TurnStatus.Quota && !_quotaRescued && Control == ChildControl.Lead
        && !(_turns[^1].Quota?.ResetsAt <= _clock());

    /// <summary>
    /// The lead's open turn, when the sub-agent looks stopped in a way its usage limit could explain, and why: it reported an
    /// error, or done or idle after working on the turn, or it waits on a prompt that is not a permission. Null while it works, is
    /// starting, waits on a permission, is the user's or has exited. The host then reads its typed signals; this alone stops nothing.
    /// </summary>
    public (string Turn, QuotaSuspicion Why)? QuotaSuspect
    {
        get { lock (_gate) return QuotaSuspectLocked(); }
    }

    private (string Turn, QuotaSuspicion Why)? QuotaSuspectLocked()
    {
        if (_exited || Control == ChildControl.User || _turns.Count == 0) return null;
        var turn = _turns[^1];
        if (turn.Status is not (TurnStatus.Working or TurnStatus.Blocked)) return null;
        return _reported switch
        {
            ProgramState.Error => (turn.Id, QuotaSuspicion.Error),
            ProgramState.Done or ProgramState.Idle when _workedSinceTurnBegan && turn.Status == TurnStatus.Working => (turn.Id, QuotaSuspicion.Stopped),
            ProgramState.Blocked when turn.Status == TurnStatus.Blocked && turn.BlockedKind != "permission" => (turn.Id, QuotaSuspicion.Blocked),
            _ => null
        };
    }

    /// <summary>
    /// The lead's turn is working and its end has been reported, so the host should look for its reply in the transcript
    /// (<see cref="TryConfirm(string, long, string, string?)"/>): for an agent whose turns end on a status report, done or idle
    /// reported after work; for one whose turns end on a Stop hook, a Stop since a marked turn began with no work reported after
    /// it (work after a Stop shows that Stop was not the turn's end, and the next Stop is waited for). For one whose transcript
    /// alone tells (<see cref="TurnSignal.Transcript"/>), always while the lead's turn is working: no report is waited for, and
    /// only a record that closes the turn ends it. Work of its own is known by reports alone, so it ends by them too.
    /// </summary>
    public bool EndPending
    {
        get { lock (_gate) return EndPendingLocked; }
    }

    private bool EndPendingLocked => _turns.Count > 0 && _turns[^1].Status == TurnStatus.Working && Control == ChildControl.Lead && !_exited
        && Signal switch
        {
            TurnSignal.StatusAndTranscript => RestedLocked,
            TurnSignal.StopHook => _stopSinceTurnBegan,
            TurnSignal.Transcript => !_turns[^1].Self || RestedLocked,
            _ => false
        };

    /// <summary>The agent reported done or idle after work on the latest turn.</summary>
    private bool RestedLocked => _workedSinceTurnBegan && _reported is ProgramState.Done or ProgramState.Idle;

    /// <summary>What ended a turn that ended with its reply (<see cref="TurnRecord.EndedBy"/>).</summary>
    private string ReplyEvidence => Signal switch { TurnSignal.StopHook => "stop_hook", TurnSignal.Transcript => "transcript", _ => "status_and_transcript" };

    /// <summary>
    /// A count that moves on with every change that bears on a turn's end: a turn begun, a state reported that differs from the
    /// last, a takeover, a hand-back, an exit. Taken as a transcript read begins and given back to <see cref="TryConfirm(string, long, string, string?)"/>:
    /// a read whose count has moved on meanwhile (the agent went back to work, or waits on a prompt, or the user took it over) is
    /// stale, and confirms nothing.
    /// </summary>
    public long EndGeneration { get { lock (_gate) return _endGeneration; } }
    private long _endGeneration;

    /// <summary>
    /// The transcript shows the agent took the request of <paramref name="turnId"/>, for an agent whose transcript alone tells
    /// (<see cref="TurnSignal.Transcript"/>): it is at work, as a working report says of any other, so what the user types from then on
    /// takes the sub-agent over rather than helping it start. Says nothing of the turn's end, so a read under way stays good. False,
    /// and nothing changes, for any other turn, one already known to be at work, or while the user has the sub-agent.
    /// </summary>
    public bool RequestTaken(string turnId)
    {
        lock (_gate)
        {
            if (Signal != TurnSignal.Transcript || _exited || Control != ChildControl.Lead || _workedSinceTurnBegan
                || _turns.Count == 0 || _turns[^1] is not { Status: TurnStatus.Working } turn || turn.Id != turnId) return false;
            _workedSinceTurnBegan = true;
            _acceptedSinceBegin = true;
        }
        Raise();
        return true;
    }

    /// <summary>
    /// Starts the lead's next turn (a spawn's first message, or a send the host is delivering); returns its id. With
    /// <paramref name="expect"/>, the turn ends only on the reply to the request that carries its marker (<see cref="TurnRecord.Expect"/>).
    /// </summary>
    public string Begin(TurnExpectation? expect = null)
    {
        string id;
        lock (_gate)
        {
            if (_exited) throw new InvalidOperationException("The sub-agent has exited.");
            id = NextTurnIdLocked();
            // What Withdraw puts back if this turn's message never reaches the agent.
            _beforeBegin = (_quotaRescued, _workedSinceTurnBegan, _stopSinceTurnBegan, _reported, _boundary);
            _acceptedSinceBegin = false;
            _turns.Add(new TurnRecord(id, TurnStatus.Working, _clock()) { Expect = expect });
            // The send's baseline: everything before it is earlier turns'. A position with no file stamp at the transcript's start
            // (a first message, before the session's file exists) marks nothing, and leaves where later work starts unknown.
            if (expect is { } sent && (sent.Stamp is not null || sent.Baseline > 0)) _boundary = new TurnExpectation("", sent.Baseline, sent.Stamp);
            _endGeneration++;
            _workedSinceTurnBegan = false;
            _quotaRescued = false;
            _stopSinceTurnBegan = false;
            _tasksReported = false;
            SettledLocked();
            // A report from before the turn began says nothing about it.
            if (_reported is ProgramState.Done or ProgramState.Idle or ProgramState.Error) _reported = null;
        }
        Raise();
        return id;
    }

    /// <summary>The number of the last turn given, the sub-agent's own and withdrawn ones among them; the next is one more.</summary>
    public int LastTurn { get { lock (_gate) return _turnNumber; } }

    /// <summary>
    /// What is saved of the turns (<see cref="SavedTeam.Now"/>), all of one moment: who drives the sub-agent, whether its process has ended, the
    /// last turn's number, and the lead's last request with every one whose answer it has not read.
    /// </summary>
    internal (ChildControl Control, int LastTurn, IReadOnlyList<SavedTurn> Turns) ToSave()
    {
        lock (_gate)
        {
            var requests = _turns.Select(turn => SavedTurn.Of(turn, _collected.Contains(turn.Id))).OfType<SavedTurn>().ToList();
            return (Control, _turnNumber, [.. requests.Where((turn, index) => index == requests.Count - 1 || !turn.Collected)]);
        }
    }

    /// <summary>Each turn's id, the lead's and the sub-agent's own: never given twice, a withdrawn turn's included (<see cref="Withdraw"/>).</summary>
    private string NextTurnIdLocked() => TeamIds.Turn(++_turnNumber);
    private int _turnNumber;
    /// <summary>
    /// Since the lead's latest turn began, the agent showed it took a message: work or a prompt reported, or a Stop, whoever had
    /// it. Kept apart from the takeover's own state (a hand-back reopening a turn says nothing of delivery): <see cref="Withdraw"/> reads it.
    /// </summary>
    private bool _acceptedSinceBegin;
    /// <summary>The state <see cref="Begin"/> found, put back when <see cref="Withdraw"/> takes that turn back.</summary>
    private (bool QuotaRescued, bool Worked, bool Stopped, ProgramState? Reported, TurnExpectation? Boundary) _beforeBegin;

    /// <summary>
    /// Takes back <paramref name="turnId"/>, the turn <see cref="Begin"/> just started, when its message never reached the agent
    /// (its Enter could not be written): no turn was sent, so none is kept and none is waited on, and the sub-agent is as it was
    /// before (a stop at the usage limit the user rescued stays rescued). A takeover meanwhile holds it as the lead's cut-off
    /// turn; that is taken back too, so Hand back never reopens a request that was never sent. Its id is not given again. False,
    /// and nothing changes, once it is not the latest turn, has ended otherwise, or the agent showed it took it (work, a Stop, a
    /// request of the user's own): the caller then keeps the send, and its charge.
    /// </summary>
    /// <param name="unwritten">
    /// It is certain that no byte of its Enter was written: whatever the agent showed since is not of that message, and takes nothing away from it. Work or a prompt
    /// reported meanwhile is then the sub-agent's own, as after any turn.
    /// </param>
    public bool Withdraw(string turnId, bool unwritten = false)
    {
        lock (_gate)
        {
            if (_turns.Count == 0 || _turns[^1] is not { Self: false } turn || turn.Id != turnId) return false;
            var open = (turn.Status == TurnStatus.Working || unwritten && turn.Status == TurnStatus.Blocked) && Control == ChildControl.Lead;
            var held = turn is { Status: TurnStatus.Interrupted, EndedBy: "taken_over" } && Control == ChildControl.User;
            if (!(open || held) || !unwritten && (_acceptedSinceBegin || (_lastStopAt is { } stopped && stopped >= turn.StartedAt) || _submissions.Count > 0
                || _takeoverQuota is not null || _takeoverError is not null)) return false;
            (ProgramState State, string? Kind, PromptSnapshot? Said)? since = (open && _acceptedSinceBegin && _reported is { } last && last is ProgramState.Working or ProgramState.Blocked) ? (last, _reportedKind, _said) : null;
            _turns.RemoveAt(_turns.Count - 1);
            (_quotaRescued, _workedSinceTurnBegan, _stopSinceTurnBegan, _reported, _boundary) = _beforeBegin;
            if (held) _reported = null;
            ClearTurnLocked();
            _endGeneration++;
            if (since is { } own) ReportedLocked(own.State, own.Kind, _clock(), own.Said);
        }
        Raise();
        return true;
    }

    /// <summary>
    /// Starts a turn of the sub-agent's own (<see cref="TurnRecord.Self"/>) after its latest turn ended with a reply, an
    /// interruption, an error or nothing new, while the lead drives it; false otherwise. Never after a stop at the usage limit,
    /// which is the user's to rescue, nor after the process ended.
    /// </summary>
    private bool SelfBeginLocked(TurnStatus status, string? kind, DateTimeOffset at)
    {
        if (_exited || Control != ChildControl.Lead || _turns.Count == 0) return false;
        var last = _turns[^1];
        if (last.Status is not (TurnStatus.Done or TurnStatus.Interrupted or TurnStatus.Error or TurnStatus.Void)) return false;
        // Where it starts is known now, before anything it writes: the last boundary, with every earlier turn's words before it.
        _turns.Add(new TurnRecord(NextTurnIdLocked(), status, at, BlockedKind: kind) { Self = true, Follows = last.Id, SelfStart = _boundary });
        _endGeneration++;
        _workedSinceTurnBegan = true;
        _stopSinceTurnBegan = false;
        _quotaRescued = false;
        SettledLocked();
        return true;
    }

    /// <summary>
    /// A turn the sub-agent began on its own, whose end is pending, brought no new reply (the transcript has none since it began):
    /// it ends void and holds nothing for the lead. Only while nothing that bears on it has changed since <paramref name="endGeneration"/>.
    /// </summary>
    public bool TryVoid(string expectedTurnId, long endGeneration)
    {
        lock (_gate)
        {
            if (_turns.Count == 0 || _turns[^1] is not { Self: true } turn || turn.Id != expectedTurnId || !EndPendingLocked || OverUnshownLocked || endGeneration != _endGeneration) return false;
            _turns[^1] = turn with { Status = TurnStatus.Void, EndedAt = _clock(), EndedBy = WaitAnswer.NoReply, BlockedKind = null };
            SettledLocked();
            _endGeneration++;
        }
        Raise();
        return true;
    }

    // Stop and StopFailure share the pane's token. Neither can release a prompt, even across a takeover.
    private bool PromptBlockedLocked => _reported == ProgramState.Blocked || (_turns.Count > 0 && _turns[^1].Status == TurnStatus.Blocked);

    /// <summary>
    /// A hook's report that the sub-agent's turn failed on <paramref name="error"/>, an error type the agent named other than its
    /// usage limit (Claude Code's StopFailure), made at <paramref name="firedAt"/> by the hook's own clock: the open turn ends as
    /// error, so its wait answers at once and the sub-agent is at rest and takes a send again. While the user has the sub-agent, a
    /// failure of the lead's turn the takeover cut off is kept, and ends that turn as error at the hand-back unless a Stop or a
    /// request of the user's own came after it (<see cref="HandBack"/>). Only for a turn that began at or before then, and no more
    /// than <see cref="HookClockSkew"/> ahead of SicTerm's clock; false otherwise, and nothing changes.
    /// </summary>
    public bool ErrorFired(string error, DateTimeOffset firedAt)
    {
        lock (_gate)
        {
            if (_exited || _turns.Count == 0 || PromptBlockedLocked || firedAt > _clock() + HookClockSkew) return false;
            var turn = _turns[^1];
            var failure = TeamText.OneLine(error, 40);
            if (Control == ChildControl.User)
            {
                // The lead's turn the takeover cut off failed while the user had it: kept, with when, for the hand-back (HandBack).
                if (turn is not { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null, Restored: false } || firedAt < turn.StartedAt) return false;
                _takeoverError = (failure, firedAt);
                _reported = ProgramState.Idle;
                _lastRestAt = _clock();
                // A request the user submitted before it ended there.
                if (LastSubmittedAt is { } sent && firedAt >= sent) _restAfterSubmittedAt = _clock();
                _endGeneration++;
            }
            else
            {
                if (turn.Status != TurnStatus.Working || firedAt < turn.StartedAt) return false;
                // A stop at the usage limit held for this turn is final, a failure after it included (EndAtHeldQuotaLocked).
                if (!EndAtHeldQuotaLocked())
                {
                    _turns[^1] = turn with
                    {
                        Status = TurnStatus.Error, EndedAt = _clock(), EndedBy = "stop_failure", Error = failure, BlockedKind = null,
                        Takeover = _reopened && LastSubmittedAt is null ? TurnTakeover.Assisted : null
                    };
                    SettledLocked();
                    _endGeneration++;
                }
                _reported = ProgramState.Idle;
                _lastRestAt = _clock();
            }
        }
        Raise();
        return true;
    }

    /// <summary>
    /// Ends <paramref name="turnId"/>, the latest turn and still open, with no reply: for a turn that never gets the evidence that
    /// would end it, so the sub-agent takes a send again without its pane being closed. Nothing waits on a timer: only its lead
    /// (<c>end_turn</c>) or the user (<paramref name="byUser"/>, the pane's End turn) ends it. Its lead ends nothing while the user
    /// has the sub-agent or while it waits on a prompt only the user answers; the host also checks the transcript for a question
    /// of the agent's own first, and passes <paramref name="endGeneration"/>, from before that check, so nothing that changed
    /// meanwhile is ended. The user may also end the lead's turn the takeover holds, while the sub-agent is still theirs: Hand
    /// back then does not reopen it. A wait then answers interrupted, with <see cref="WaitAnswer.EndedByLead"/> or
    /// <see cref="WaitAnswer.EndedByUser"/> as its kind; a reply the sub-agent gives later is not this turn's (a Stop then is a
    /// turn of its own). A stop at the usage limit held for that turn stays final: it ends at quota instead.
    /// </summary>
    public TurnEndResult End(string turnId, bool byUser, long? endGeneration = null)
    {
        lock (_gate)
        {
            if (_exited || _turns.Count == 0 || _turns[^1].Id != turnId) return TurnEndResult.NotOpen;
            var turn = _turns[^1];
            var held = byUser && Control == ChildControl.User && turn is { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null };
            if (turn.Status is not (TurnStatus.Working or TurnStatus.Blocked) && !held) return TurnEndResult.NotOpen;
            if (!byUser && Control == ChildControl.User) return TurnEndResult.TakenOver;
            if (!byUser && (turn.Status == TurnStatus.Blocked || _reported == ProgramState.Blocked)) return TurnEndResult.Blocked;
            if (endGeneration is { } generation && generation != _endGeneration) return TurnEndResult.Changed;
            // A stop at the usage limit held for the turn is final: ending it by hand ends it there (EndAtHeldQuotaLocked).
            if (!EndAtHeldQuotaLocked())
            {
                _turns[^1] = turn with { Status = TurnStatus.Interrupted, EndedAt = _clock(), EndedBy = byUser ? WaitAnswer.EndedByUser : WaitAnswer.EndedByLead, BlockedKind = null };
                SettledLocked();
                _stopSinceTurnBegan = false;
                _endGeneration++;
            }
        }
        Raise();
        return TurnEndResult.Ended;
    }

    /// <summary>Read outside the lock using a snapshot of the keyboard submissions. A recalled line can
    /// be promoted only by a matching record. TryEndRedirected rechecks the evidence under the lock.</summary>
    public HandBackRead? ReadTakeover(string tool, TranscriptSource source, TurnExpectation expect, Sic.Core.Sessions.GrokSession? snapshot = null) =>
        TranscriptTail.AfterTakeover(tool, source, expect, Submitted(), snapshot);

    /// <summary>How many requests of the user's own the transcript is still to have for the turn (<see cref="TryEndFailed"/>), and when the newest was sent.</summary>
    internal (int Count, DateTimeOffset? Last) Outstanding { get { lock (_gate) return (_submissions.Count, LastSubmittedAt); } }

    /// <summary>The user's submissions during the takeover, as they are now.</summary>
    internal IReadOnlyList<Submission> Submitted() { lock (_gate) return _uncertain is { } pending ? [.. _submissions, pending] : [.. _submissions]; }

    /// <summary>
    /// Ends a turn reopened at a hand-back (<see cref="HandBack"/>) after the user sent the sub-agent messages of their own while
    /// it was theirs (hand-back option D): done with <paramref name="reply"/>, the sub-agent's newest reply, flagged
    /// <see cref="TurnTakeover.Redirected"/> with <paramref name="userMessages"/>, capped; interrupted with no reply when the
    /// transcript holds none. <paramref name="closed"/>: the transcript shows the work after the newest of those messages ended.
    /// Otherwise the end must be pending, and for an agent whose turns end on a Stop hook, a Stop must have fired at or after
    /// the newest message's time, so a reply to an earlier one is never taken while the newest
    /// still runs. Only while that turn is the lead's latest and nothing that bears on it has changed since <paramref name="endGeneration"/>.
    /// </summary>
    public bool TryEndRedirected(string expectedTurnId, long endGeneration, string? reply, string? model, IReadOnlyList<TranscriptMessage> userMessages, bool closed, ChildStand? end = null)
    {
        lock (_gate)
        {
            if (!ReopenedLocked || _turns[^1].Id != expectedTurnId || endGeneration != _endGeneration) return false;
            if (_takeoverQuota is not null) return false;
            // The transcript alone cannot grant even one message. A missing record still holds the
            // turn open, so an earlier reply cannot settle a later keyboard submission.
            if (userMessages.Count == 0 || userMessages.Count < _submissions.Count
                || userMessages.Count > _submissions.Count + (_uncertain is null ? 0 : 1)) return false;
            for (var i = 0; i < userMessages.Count; i++)
            {
                var submission = i < _submissions.Count ? _submissions[i] : _uncertain!.Value;
                if (userMessages[i] is not { Role: "user", IsUserPrompt: true } record || !submission.Matches(record.At)) return false;
            }
            if (userMessages.Count > _submissions.Count) PromoteUncertainLocked(worked: false);
            var lastRequestAt = userMessages[^1].At;
            if (!closed)
            {
                // The transcript is the only evidence: work it does not show ended is still running.
                if (Signal == TurnSignal.Transcript) return false;
                if (reply is null || !EndPendingLocked || !NewestRequestEndedLocked(lastRequestAt)) return false;
                if (Signal == TurnSignal.StopHook && lastRequestAt is { } asked && (_lastStopAt is not { } stopped || stopped < asked)) return false;
            }
            var messages = TurnTakeover.Cap(userMessages.Select(record => record.Text));
            if (messages.Count == 0) return false;
            var turn = _turns[^1];
            if (reply is not null && TeamText.OneLine(model, SpawnModel.MaxVerified) is { Length: > 0 } clean) Model = clean;
            _turns[^1] = reply is null
                ? turn with { Status = TurnStatus.Interrupted, EndedAt = _clock(), EndedBy = WaitAnswer.NoReply, BlockedKind = null, Takeover = TurnTakeover.Redirected, UserMessages = messages }
                : turn with
                {
                    Status = TurnStatus.Done, EndedAt = _clock(), Reply = reply, EndedBy = ReplyEvidence, BlockedKind = null,
                    Takeover = TurnTakeover.Redirected, UserMessages = messages, MoreExpected = Signal == TurnSignal.StopHook && _lastStopBackground, ReplyEnd = end
                };
            SettledLocked();
            _endGeneration++;
        }
        Raise();
        return true;
    }

    /// <summary>
    /// The agent reported its state (OSC 7501, or the host's reading of it). Work or a prompt reported after the latest turn ended,
    /// while the lead drives the sub-agent, is work it began on its own: a turn of its own (<see cref="TurnRecord.Self"/>).
    /// </summary>
    /// <param name="said">Which of the program's reports it is (<see cref="PromptSnapshot"/>), as this one may have waited behind keys pressed on a newer one.</param>
    /// <param name="run">The run of the pane it is of, as a key has it (<see cref="UserKey.Run"/>).</param>
    public void Reported(ProgramState state, string? kind = null, PromptSnapshot? said = null, long run = 0)
    {
        lock (_gate)
        {
            // Said for as long as its background work goes on, whether the turn is over, was continued by a hook, or another has begun: the transcript
            // tells (ShowOver). Not while the user has the sub-agent, nor while a request of theirs is open.
            if (state == ProgramState.Working && _tasksReported && Control == ChildControl.Lead && !_reopened && _submissions.Count == 0 && _uncertain is null) return;
            ReportedLocked(state, kind, _clock(), said, run);
        }
        Raise();
    }

    /// <summary>
    /// The last Stop left background work running, and the transcript has not shown yet that its turn is over: nothing is confirmed on that Stop
    /// until <see cref="ShowOver"/> says so.
    /// </summary>
    public bool OverUnshown { get { lock (_gate) return OverUnshownLocked && EndPendingLocked; } }

    private bool OverUnshownLocked => _tasksReported && !_overShown && !_reopened;

    /// <summary>
    /// The latest turn has ended, and background work of the sub-agent's goes on whose end can begin a turn of its own that no report tells of: the
    /// host looks at the transcript for one now and then.
    /// </summary>
    public bool MayBeginUnreported
    {
        get
        {
            lock (_gate) return _tasksReported && !_exited && Control == ChildControl.Lead && _turns.Count > 0
                && _turns[^1].Status is TurnStatus.Done or TurnStatus.Interrupted or TurnStatus.Error or TurnStatus.Void;
        }
    }

    /// <summary>When the agent last stopped, by its Stop hook: what <see cref="TranscriptTail.TurnOver"/> is asked about.</summary>
    public DateTimeOffset? LastStopAt { get { lock (_gate) return _lastStopAt; } }

    /// <summary>
    /// Why a message may not go to the sub-agent now, though its last turn has ended: its background work may have begun a turn that no report told of
    /// (<see cref="MayBeginUnreported"/>), whose reply the message's own turn would hide. Null when none can have. One that has begun is taken
    /// note of (<see cref="ShowOver"/>).
    /// </summary>
    /// <param name="over">What the transcript shows, read for this message; null when it does not tell.</param>
    /// <param name="generation"><see cref="EndGeneration"/> as that read began, and <paramref name="at"/> when.</param>
    public TeamRefusal? BeforeSend(bool? over, long generation, DateTimeOffset at)
    {
        if (!MayBeginUnreported) return null;
        if (over == true && generation == EndGeneration) return null;
        return over == false && ShowOver(false, generation, at)
            ? new(TeamRefusal.Busy, "The sub-agent's background work has begun a turn of its own; nothing was sent. Its reply comes first: call wait.")
            : new(TeamRefusal.Unavailable, "Whether the sub-agent's background work has begun a turn of its own could not be told just now; nothing was sent. Send again shortly.");
    }

    /// <summary>
    /// What the transcript shows of the turn the last Stop was of, for one that left background work running (<see cref="TranscriptTail.TurnOver"/>):
    /// <paramref name="over"/>, and that Stop ends it; or gone on, by a hook or by a turn begun since, and that is work as a report of it would be:
    /// the open turn waits for its next Stop, and after an ended one a turn of the sub-agent's own has begun. False, and nothing changes, when
    /// anything that bears on it has changed since the read began.
    /// </summary>
    /// <param name="generation"><see cref="EndGeneration"/> as the read began.</param>
    /// <param name="at">When it began: no Stop of the turn found under way is older.</param>
    public bool ShowOver(bool over, long generation, DateTimeOffset at)
    {
        lock (_gate)
        {
            if (!_tasksReported || _reopened || _exited || Control != ChildControl.Lead || _turns.Count == 0 || generation != _endGeneration) return false;
            if (over) return _overShown = true;
            ReportedLocked(ProgramState.Working, null, at);
        }
        Raise();
        return true;
    }

    private void ReportedLocked(ProgramState state, string? kind, DateTimeOffset at, PromptSnapshot? said = null, long run = 0)
    {
        _tasksReported = false;
        var now = state == ProgramState.Clear ? (ProgramState?)null : state;
        if (now != _reported) _endGeneration++;
        var was = _reported;
        (_reported, _reportedKind, _said) = (now, state == ProgramState.Blocked ? kind : null, said);
        // The prompt a key may have been for: it was, and what follows it is the answer still. Not one the program had put away again before that key, whose report only comes now.
        if (state == ProgramState.Blocked && _unsure is { } unsure && (said is null || said.Version > unsure.Version && run == unsure.For.Run)
            && StillInLocked(unsure) && _turns is [.., { } latest] && latest.Id == unsure.For.Turn) ConfirmLocked(unsure, said?.Prompt ?? unsure.For.Prompt);
        if (state is ProgramState.Done or ProgramState.Idle) _lastRestAt = _clock();
        // A request the user submitted: taken up once work is reported after it, ended at the rest after that work.
        if (state is ProgramState.Working or ProgramState.Blocked)
        {
            // Evidence the lead's latest message reached the agent, whoever has it now (Withdraw).
            _acceptedSinceBegin = true;
            // Work after a recalled line or a "/" command: it was a request.
            if (_uncertain is not null && was is not (ProgramState.Working or ProgramState.Blocked) && (Control == ChildControl.User || ReopenedLocked))
                PromoteUncertainLocked(worked: true);
        }
        // Rest with no work after a recalled line or a "/" command: it started nothing (a local command), and holds nothing.
        else if (state is ProgramState.Done or ProgramState.Idle) _uncertain = null;
        if (LastSubmittedAt is not null)
        {
            if (state is ProgramState.Working or ProgramState.Blocked) _workedSinceSubmitted = true;
            else if (state is ProgramState.Done or ProgramState.Idle && _workedSinceSubmitted && was is not (ProgramState.Done or ProgramState.Idle))
                _restAfterSubmittedAt = _clock();
            // A request queued behind work under way ends at the rest after that work, within the same stretch of work.
            if (state is ProgramState.Done or ProgramState.Idle && _submittedWhileWorking && was is ProgramState.Working or ProgramState.Blocked)
                _restAfterQueuedAt = _clock();
        }
        // Work after a Stop: that Stop was not the end of the lead's turn (a task of the agent's own, say), and holds nothing.
        if (state is ProgramState.Working or ProgramState.Blocked) _stopSinceTurnBegan = false;
        // Only a change into work counts: the same report again is no new work.
        if (state is ProgramState.Working or ProgramState.Blocked && was != now
            && SelfBeginLocked(state == ProgramState.Working ? TurnStatus.Working : TurnStatus.Blocked, state == ProgramState.Blocked ? kind : null, at)) { }
        else if (_turns.Count > 0 && _turns[^1] is { } turn && turn.Status is TurnStatus.Working or TurnStatus.Blocked)
        {
            // An upgrade prompt is on the screen, whatever the agent goes on saying of itself (UpgradeGone).
            if (_upgrade is not null) { if (state is ProgramState.Working or ProgramState.Blocked) _workedSinceTurnBegan = true; }
            else if (state == ProgramState.Working) { _workedSinceTurnBegan = true; _turns[^1] = turn with { Status = TurnStatus.Working, BlockedKind = null }; }
            else if (state == ProgramState.Blocked) { _workedSinceTurnBegan = true; _turns[^1] = turn with { Status = TurnStatus.Blocked, BlockedKind = kind }; }
            else if (state is ProgramState.Done or ProgramState.Idle && turn.Status == TurnStatus.Blocked) _turns[^1] = turn with { Status = TurnStatus.Working, BlockedKind = null };
        }
    }

    /// <summary>
    /// A pane can call its own Stop hook. Treat the time and background flag as hints to read the transcript.
    /// Only a status report can release a prompt. Even work that began and ended between reports needs a
    /// transcript reply after the previous boundary, or it ends void (<see cref="TryVoid"/>).
    /// </summary>
    public bool StopHookFired(DateTimeOffset firedAt, bool background = false)
    {
        lock (_gate)
        {
            if (_exited || PromptBlockedLocked || firedAt > _clock() + HookClockSkew
                || (_turns.Count > 0 && firedAt < _turns[^1].StartedAt)) return false;
            if (_reported != ProgramState.Idle) _endGeneration++;
            _reported = ProgramState.Idle;
            _lastStopAt = firedAt;
            _lastStopBackground = _tasksReported = background;
            _overShown = false;
            _acceptedSinceBegin = true;
            if (_turns.Count > 0 && _turns[^1].EndedAt is { } ended && firedAt > ended)
                SelfBeginLocked(TurnStatus.Working, null, _clock());
            if (_turns.Count > 0 && _turns[^1].Status == TurnStatus.Working)
            {
                _stopSinceTurnBegan = true;
                _workedSinceTurnBegan = true;
                _endGeneration++;
            }
        }
        Raise();
        return true;
    }

    /// <summary>
    /// The agent came to rest after work and no Stop was reported, for one whose turns end by it: its report may have been lost on the way
    /// (<see cref="StopHookFound"/>).
    /// </summary>
    public bool StopMissing { get { lock (_gate) return StopMissingLocked; } }

    private bool StopMissingLocked => Signal == TurnSignal.StopHook && _turns.Count > 0 && _turns[^1].Status == TurnStatus.Working && !_exited && RestedLocked && !_stopSinceTurnBegan;

    /// <summary>
    /// The agent's transcript shows a Stop that was not reported. It counts as its report would have (<see cref="StopHookFired"/>), and only while
    /// nothing has changed since the read began.
    /// </summary>
    /// <param name="generation"><see cref="EndGeneration"/> as the read began.</param>
    public bool StopHookFound(DateTimeOffset firedAt, long generation)
    {
        lock (_gate) if (generation != _endGeneration || !StopMissingLocked) return false;
        return StopHookFired(firedAt);
    }

    /// <summary>Whether <paramref name="turnId"/> is the lead's latest turn, reopened at a hand-back and still open.</summary>
    public bool Reopened(string turnId)
    {
        lock (_gate) return ReopenedLocked && _turns[^1].Id == turnId;
    }

    /// <summary>The lead's latest turn was reopened at a hand-back, is still open, and the lead drives the sub-agent.</summary>
    private bool ReopenedLocked => _reopened && _turns.Count > 0 && _turns[^1].Status == TurnStatus.Working && Control == ChildControl.Lead && !_exited;

    /// <summary>
    /// No request the user submitted while the sub-agent was theirs waits on its end, for an end the transcript gives with no
    /// message of the user's in it (<see cref="Confirm"/>, <see cref="EndUnanswered"/>): none was submitted. Once one was, only the
    /// transcript recording each of them settles the turn (<see cref="TryEndRedirected"/>), so a Stop or a rest of an earlier
    /// request never stands for a later one. No timer does.
    /// </summary>
    private bool SubmissionsSettledLocked => _submissions.Count == 0;

    /// <summary>
    /// The work after the user's newest request has ended, by a report rather than the transcript: a Stop fired after it, or the
    /// agent went from work it reported after it to rest. Work under way as it was submitted (an earlier request's) is not its,
    /// except that a request queued behind that work (<see cref="_submittedWhileWorking"/>) is ended by the rest that follows it:
    /// an agent that takes queued requests within one stretch of work (OpenCode) reports no work of their own. Taken only
    /// with the transcript recording every request (<see cref="TryEndRedirected"/>), so an earlier request's rest never ends a later one alone;
    /// and, with <paramref name="lastRequestAt"/>, the newest request's time in the transcript, only a rest at or after it, so a rest
    /// before that request was taken up (an earlier one's) never ends its partial reply.
    /// </summary>
    private bool NewestRequestEndedLocked(DateTimeOffset? lastRequestAt) => LastSubmittedAt is not { } sent || _lastStopAt >= sent
        || (_restAfterSubmittedAt is { } ended && ended >= sent && (lastRequestAt is not { } asked || ended >= asked))
        || (_submittedWhileWorking && _restAfterQueuedAt is { } rested && rested >= sent && (lastRequestAt is not { } queuedAsk || rested >= queuedAsk));

    /// <summary>
    /// The user submitted a line in the pane (<paramref name="submitted"/>, <see cref="DraftLine"/>) while the sub-agent was theirs
    /// and the lead's marked turn waits for the hand-back. A line of text is a request of theirs, whose record the transcript may
    /// not show yet: counted, and kept until the transcript records it (<see cref="SubmissionsSettledLocked"/>). A recalled line or a
    /// "/" command is a request only once the agent shows one (<see cref="_uncertain"/>). An empty line, or an Enter that answers
    /// a prompt: one the agent reported, or a question of its own only its transcript shows (Codex's request_user_input, read by
    /// <paramref name="questionShown"/> outside the lock, only for an Enter that would count), holds nothing; the transcript does not
    /// record such an answer as a request either.
    /// </summary>
    public void UserSubmitted(DraftSubmit submitted = DraftSubmit.Text, Func<bool>? questionShown = null)
    {
        bool Counts() => submitted != DraftSubmit.Empty && !_exited && Control == ChildControl.User && _turns.Count > 0 && _reported != ProgramState.Blocked
            && _turns[^1] is { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null };
        // Use the time of Enter, before a question check can spend time reading the transcript.
        Submission submission;
        lock (_gate)
        {
            // Whether the sub-agent is the user's is not known yet, and so the line is kept with the key: a request of theirs once it is (TakeOverLocked), else an answer.
            if (_unsure is { } unsure && Control == ChildControl.Lead)
            {
                _unsure = unsure with { Line = LineOf(unsure, submitted) };
                return;
            }
            if (!Counts() || _takenOverAt is not { } start) return;
            // An agent that reports nothing never shows it is at rest: the lead's request it was taken over on may still run.
            submission = new Submission(start, _clock(), Queued: _reported == ProgramState.Working || (Signal == TurnSignal.Transcript && _reported is null));
        }
        if (questionShown?.Invoke() == true) return;
        lock (_gate)
        {
            if (!Counts() || _takenOverAt != submission.Start) return;
            CountLocked(submitted, submission);
        }
    }

    private (DraftSubmit Kind, Submission Sent)? LineOf(UnsureKey unsure, DraftSubmit submitted) => submitted == DraftSubmit.Empty ? unsure.Line : (submitted, new Submission(unsure.At, _clock(), Queued: true));

    /// <summary>
    /// The user pressed Enter: whose it is was told once, for the key itself (<see cref="UserInput(UserKey, Func{bool})"/>), and what it sent goes by that. The answer to a prompt
    /// sends nothing. One whose key waits for a prompt to be found waits with it, and is dropped or carried out as that turns out. Any other is the user's own, and is
    /// theirs at once.
    /// </summary>
    /// <param name="outcome">What the key was; null when it was not put to the turns.</param>
    /// <param name="submitted">What the line held as their keys tell.</param>
    /// <param name="answers">Whether the sub-agent waits for an answer, by its report or its transcript; asked only for a line that would count.</param>
    /// <param name="own">What else is to be done once the Enter is the user's own, outside the lock and on any thread.</param>
    public void UserEntered(UserKey key, InputOutcome? outcome, DraftSubmit submitted, Func<bool> answers, Action own)
    {
        if (outcome == InputOutcome.Unsure)
            lock (_gate)
            {
                if (_unsure is { } unsure)
                {
                    _unsure = unsure with { Line = LineOf(unsure, submitted), Own = [.. unsure.Own, own] };
                    return;
                }
                // Settled in between: an answer, unless the user has the sub-agent for it.
                if (Control == ChildControl.Lead) return;
            }
        else if (outcome == InputOutcome.BlockedAssist && (key.MayAnswer || State == ChildState.Blocked)) return;
        if (submitted != DraftSubmit.Empty && answers()) return;
        UserSubmitted(submitted);
        own();
    }

    /// <summary>A line of the user's own counts (<see cref="UserSubmitted"/>).</summary>
    private void CountLocked(DraftSubmit submitted, Submission submission)
    {
        if (submitted == DraftSubmit.Uncertain)
        {
            // At most one held: the newest, whether the agent works or rests. Work it begins next makes it a request; a rest with no
            // work begun after it, or a line of text, drops it. Work already under way is not its.
            _uncertain = submission;
            return;
        }
        _uncertain = null;
        _submissions.Add(submission);
        _submittedWhileWorking = submission.Queued;
        _restAfterQueuedAt = null;
        // Its own work is what comes after: work under way now is an earlier request's, and its end is not this one's.
        _workedSinceSubmitted = false;
        _endGeneration++;
    }

    /// <summary>
    /// When the user last submitted a line whose content the keys did not tell (<see cref="DraftSubmit.Uncertain"/>), working or not:
    /// a request only once the agent shows one, by work it begins after it (a change into work, not work already under way), or a message of the user's more in the transcript
    /// (<see cref="PromoteUncertainLocked"/>). Only the newest is held, and none once a line of text is submitted or the agent
    /// reports rest with no work after it: a local command ("/model") followed by a request is one request, never two.
    /// </summary>
    private Submission? _uncertain;
    /// <summary>The user's newest request was submitted while the agent worked on an earlier one: queued behind it.</summary>
    private bool _submittedWhileWorking;
    /// <summary>When the agent went from work to rest after the user's newest request, queued, was submitted.</summary>
    private DateTimeOffset? _restAfterQueuedAt;

    /// <summary>The agent showed the uncertain line was a request: counted as submitted at its time, with work seen after it when <paramref name="worked"/>.</summary>
    private void PromoteUncertainLocked(bool worked)
    {
        if (_uncertain is not { } submission) return;
        _submissions.Add(submission);
        _workedSinceSubmitted = worked;
        // Shown by work it began, it has work of its own. Otherwise it may be queued behind earlier work.
        _submittedWhileWorking = !worked && submission.Queued;
        _restAfterQueuedAt = null;
        _uncertain = null;
        _endGeneration++;
    }

    /// <summary>
    /// The host should read the transcript for the lead's latest turn now: its end is pending (<see cref="EndPending"/>), or it was
    /// reopened at a hand-back, when what happened while the user had the sub-agent (an interrupt, a later request, a reply, a
    /// stop at the usage limit) may settle it with no Stop or status report to come (<see cref="HandBack"/>).
    /// </summary>
    public bool Settling
    {
        get { lock (_gate) return EndPendingLocked || ReopenedLocked; }
    }

    /// <summary>A stop at the usage limit reported for a reopened turn waits on the transcript to say whose it was (<see cref="TryEndAtTakeoverQuota"/>).</summary>
    public bool TakeoverQuotaPending
    {
        get { lock (_gate) return _takeoverQuota is not null && ReopenedLocked; }
    }

    /// <summary>
    /// When the held stop's hook fired, by its own clock (<see cref="TakeoverQuotaPending"/>); null when none is held. Before a
    /// later request's start in the transcript, the stop was the reopened turn's; after it, that request's.
    /// </summary>
    public DateTimeOffset? TakeoverQuotaAt
    {
        get { lock (_gate) return ReopenedLocked ? _takeoverQuota?.At : null; }
    }

    /// <summary>
    /// Ends the reopened turn at the usage limit a hook reported while the user had the sub-agent or after the hand-back: such a
    /// stop is final, whichever request it cut off and whatever the transcript's times say. Only while nothing that bears on it has
    /// changed since <paramref name="endGeneration"/>. The sub-agent is held as stopped (no send) unless a Stop of a turn that ended
    /// normally fired after the newest of those stops, which shows it got past its limit.
    /// </summary>
    public bool TryEndAtTakeoverQuota(string expectedTurnId, long endGeneration)
    {
        lock (_gate)
        {
            if (!ReopenedLocked || _turns[^1].Id != expectedTurnId || endGeneration != _endGeneration || !EndAtHeldQuotaLocked()) return false;
        }
        Raise();
        return true;
    }

    /// <summary>
    /// The one settlement of a stop at the usage limit held for the lead's turn a takeover cut off (<see cref="_takeoverQuota"/>),
    /// on every path that ends that turn: the transcript's look, <c>end_turn</c> or the pane's End turn, a failure, the process's
    /// exit. The stop is final over each of them: the turn ends at quota. The sub-agent is held as stopped (no send) unless it shows
    /// it got past its limit after the newest held stop (<see cref="QuotaRescuedLocked"/>). False, and nothing changes, when no stop
    /// is held or the latest turn is not that turn, still open or held by the takeover.
    /// </summary>
    private bool EndAtHeldQuotaLocked()
    {
        if (_takeoverQuota is not { Stop: var quota } || _turns.Count == 0) return false;
        var turn = _turns[^1];
        if (turn.Status is not (TurnStatus.Working or TurnStatus.Blocked) && turn is not { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null }) return false;
        var rescued = QuotaRescuedLocked;
        _turns[^1] = turn with { Status = TurnStatus.Quota, EndedAt = _clock(), EndedBy = "quota_" + quota.SourceWord, BlockedKind = null, Quota = quota };
        SettledLocked();
        _quotaRescued = rescued;
        _stopSinceTurnBegan = false;
        _endGeneration++;
        return true;
    }

    /// <summary>
    /// After the newest stop at the usage limit held for the turn, the sub-agent showed it got past its limit: a Stop of a turn that
    /// ended normally fired (a request of the user's own went through), or the user took it over again. Nothing else rescues it,
    /// the user's control at the moment included.
    /// </summary>
    private bool QuotaRescuedLocked => _takeoverQuotaLast is { } newest
        && ((_lastStopAt is { } stopped && stopped > newest) || (_takenOverAt is { } taken && taken > newest));

    /// <summary>What every end of the lead's turn clears: the reopening, a held takeover stop, the assist grace.</summary>
    private void SettledLocked()
    {
        var unsure = _unsure;
        ClearTurnLocked();
        // The model that ended it stays with the turn: taken here, as it ends, and never after.
        if (_turns.Count > 0 && _turns[^1] is { Status: not (TurnStatus.Working or TurnStatus.Blocked), Model: null } ended) _turns[^1] = ended with { Model = Model };
        // The turn is over, and no prompt was told of for the user's keys in it: they were the user's own, with whatever line they sent, and the user is told so (SettleUnsure).
        if (unsure is not null && !_exited && _turns is [.., { Status: not (TurnStatus.Working or TurnStatus.Blocked) } over] && over.Id == unsure.For.Turn)
        {
            _unsure = unsure;
            TakeOverLocked();
            _takenLate = true;
        }
    }

    /// <summary>What every end of the lead's turn clears (<see cref="SettledLocked"/>), without touching the turn itself.</summary>
    private void ClearTurnLocked()
    {
        _reopened = false;
        _takeoverQuota = null;
        _takeoverQuotaLast = null;
        _assistUntil = DateTimeOffset.MinValue;
        _unsure = null;
        if (_upgrade is not null) (_upgrade, _wakeVersion) = (null, _wakeVersion + 1);
        _submissions.Clear();
        _uncertain = null;
        _submittedWhileWorking = false;
        _restAfterQueuedAt = null;
        _workedSinceSubmitted = false;
        _restAfterSubmittedAt = null;
        _takeoverError = null;
    }

    /// <summary>
    /// Where the transcript stood as the sub-agent began <paramref name="turnId"/>, a turn of its own, read by the host after that
    /// work began, when no boundary was known as it began (<see cref="TurnRecord.SelfStart"/>, <see cref="TurnRecord.SelfStartLate"/>);
    /// false when that turn is no longer the latest, or already has one.
    /// </summary>
    public bool SelfStarted(string turnId, long position, long? stamp)
    {
        lock (_gate)
        {
            // A position with no file stamp gives way to one with a stamp: read before the file existed, it marked nothing.
            if (_turns.Count == 0 || _turns[^1] is not { Self: true } turn || turn.Id != turnId
                || (turn.SelfStart is { } known && (known.Stamp is not null || stamp is null))) return false;
            _turns[^1] = turn with { SelfStart = new TurnExpectation("", position, stamp), SelfStartLate = true };
        }
        return true;
    }

    /// <summary>
    /// Where the host found the transcript standing (<paramref name="position"/>, with its file's <paramref name="stamp"/>) in a read
    /// begun at <paramref name="endGeneration"/>, while the latest turn was still open: every turn so far began before it, so the
    /// next turn the sub-agent begins on its own starts from it. Kept only while nothing that bears on that turn changed since, so a
    /// position read as work of its own began is never taken for where that work starts; false otherwise.
    /// </summary>
    public bool TranscriptAt(long position, long? stamp, long endGeneration)
    {
        lock (_gate)
        {
            if (_turns.Count == 0 || _turns[^1].Status is not (TurnStatus.Working or TurnStatus.Blocked) || endGeneration != _endGeneration) return false;
            // Never back within the same file.
            if (_boundary is { } known && known.Stamp == stamp && known.Baseline > position) return false;
            _boundary = new TurnExpectation("", position, stamp);
        }
        return true;
    }

    /// <summary>
    /// Whether <paramref name="reply"/> is words an earlier turn already ended with (the newest done turn before <paramref name="turnId"/>):
    /// a turn of the sub-agent's own that finds only those brought no reply of its own.
    /// </summary>
    public bool KnownReply(string turnId, string reply)
    {
        lock (_gate)
        {
            var index = _turns.FindIndex(turn => turn.Id == turnId);
            if (index < 0) return false;
            for (var earlier = index - 1; earlier >= 0; earlier--)
                if (_turns[earlier].Status == TurnStatus.Done) return _turns[earlier].Reply == reply;
            return false;
        }
    }

    /// <summary>
    /// Ends a turn reopened at a hand-back (<see cref="HandBack"/>) as interrupted after all, when its transcript shows no reply
    /// of its own to give: the request was cut off, or a later request came first. No Stop or status report is needed: that
    /// evidence settles it. Only while that turn is the lead's latest and nothing that bears on it has changed since
    /// <paramref name="endGeneration"/>.
    /// </summary>
    public bool TryAbandon(string expectedTurnId, long endGeneration) => EndUnanswered(expectedTurnId, endGeneration, WaitAnswer.NoReply, reopenedOnly: true);

    /// <summary>
    /// Ends the lead's turn as interrupted when its transcript closes it with no reply (a turn end with no final words, or a later
    /// request begun before any): never done with an empty reply. wait then gives interrupted, with <see cref="WaitAnswer.NoReply"/>
    /// as its kind. Only while its end is pending and nothing that bears on it has changed since <paramref name="endGeneration"/>.
    /// </summary>
    public bool TryEndUnanswered(string expectedTurnId, long endGeneration) => EndUnanswered(expectedTurnId, endGeneration, WaitAnswer.NoReply, reopenedOnly: false);

    /// <summary>
    /// Ends the lead's turn as interrupted when its transcript shows the sub-agent cut it off itself, before any reply and with
    /// no takeover (Codex's turn_aborted), so the lead's wait answers instead of hanging: wait then gives interrupted, with
    /// <see cref="WaitAnswer.AgentEnded"/> as its kind. Only while its end is pending and nothing that bears on it has changed
    /// since <paramref name="endGeneration"/>.
    /// </summary>
    public bool TryEndCutOff(string expectedTurnId, long endGeneration) => EndUnanswered(expectedTurnId, endGeneration, WaitAnswer.AgentEnded, reopenedOnly: false);

    private bool EndUnanswered(string expectedTurnId, long endGeneration, string endedBy, bool reopenedOnly)
    {
        lock (_gate)
        {
            // A cut-off or a later request is evidence enough: a reopened turn needs no Stop or status report for it.
            if ((reopenedOnly && !_reopened) || _turns.Count == 0 || _turns[^1].Id != expectedTurnId || !(EndPendingLocked || ReopenedLocked)
                || endGeneration != _endGeneration) return false;
            if (_reopened && (!SubmissionsSettledLocked || _takeoverQuota is not null)) return false;
            // A turn reopened at a hand-back ends flagged: the user had it, and sent no message of their own the transcript shows (TryEndRedirected otherwise).
            _turns[^1] = _turns[^1] with { Status = TurnStatus.Interrupted, EndedAt = _clock(), EndedBy = endedBy, BlockedKind = null, Takeover = _reopened ? TurnTakeover.Assisted : null };
            SettledLocked();
            _endGeneration++;
        }
        Raise();
        return true;
    }

    /// <summary>
    /// The host found the reply to <paramref name="expectedTurnId"/> in the transcript: that turn is done, if its end is still
    /// pending (<see cref="EndPending"/>: still the lead's latest, still working with done or idle reported after work, the lead
    /// still drives the sub-agent and it has not exited). Checked under the same lock that ends it, so a read that took a while
    /// never completes a newer turn with an older reply, nor a turn that went back to work, waits on a prompt, was taken over or
    /// whose process ended meanwhile; false then, and nothing changes, the model included.
    /// </summary>
    public bool TryConfirm(string expectedTurnId, string reply, string? model = null) => Confirm(expectedTurnId, null, reply, model);

    /// <summary>
    /// <see cref="TryConfirm(string, string, string?)"/> for a transcript read that began at <paramref name="endGeneration"/>
    /// (<see cref="EndGeneration"/>): it confirms only if nothing that bears on the turn's end has happened since, checked under
    /// the lock that commits the reply. A read that took a while as the agent went back to work, began waiting on a prompt, or
    /// was taken over, confirms nothing, even if its end is reported again by the time the read is done.
    /// </summary>
    /// <param name="end">Where the reply ends in the transcript (<see cref="TurnRecord.ReplyEnd"/>).</param>
    public bool TryConfirm(string expectedTurnId, long endGeneration, string reply, string? model = null, ChildStand? end = null) => Confirm(expectedTurnId, endGeneration, reply, model, closed: false, end);

    /// <summary>
    /// <see cref="TryConfirm(string, long, string, string?)"/> for a reply whose turn the transcript shows closed (the agent's
    /// own record of its end, or a later turn begun after it): for a turn reopened at a hand-back that closing is evidence
    /// enough, with no Stop or status report to come; any other turn still needs its end pending. For an agent whose transcript
    /// alone tells (<see cref="TurnSignal.Transcript"/>), the lead's turn is confirmed only this way.
    /// </summary>
    public bool TryConfirmClosed(string expectedTurnId, long endGeneration, string reply, string? model = null, ChildStand? end = null) => Confirm(expectedTurnId, endGeneration, reply, model, closed: true, end);

    private bool Confirm(string expectedTurnId, long? endGeneration, string reply, string? model, bool closed = false, ChildStand? end = null)
    {
        lock (_gate)
        {
            if (_turns.Count == 0 || _turns[^1].Id != expectedTurnId || !(EndPendingLocked || (closed && ReopenedLocked))) return false;
            if (endGeneration is { } generation && generation != _endGeneration) return false;
            if (Signal == TurnSignal.Transcript && !closed && !_turns[^1].Self) return false;
            if (_reopened && (!SubmissionsSettledLocked || _takeoverQuota is not null)) return false;
            if (!closed && OverUnshownLocked) return false;
            if (TeamText.OneLine(model, SpawnModel.MaxVerified) is { Length: > 0 } clean) Model = clean;
            _turns[^1] = _turns[^1] with
            {
                Status = TurnStatus.Done, EndedAt = _clock(), Reply = reply, EndedBy = ReplyEvidence, BlockedKind = null,
                Takeover = _reopened ? TurnTakeover.Assisted : null, MoreExpected = Signal == TurnSignal.StopHook && _lastStopBackground, ReplyEnd = end
            };
            SettledLocked();
        }
        Raise();
        return true;
    }

    /// <summary>How far ahead of SicTerm's clock a hook's own time may be and still count (the same PC's clock, read a moment apart).</summary>
    public static readonly TimeSpan HookClockSkew = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The host read a typed signal that the sub-agent stopped at its usage limit during <paramref name="turnId"/>: the turn ends
    /// there, for good. Taken only while that turn is the lead's latest, still working or waiting on a prompt, and the lead drives
    /// the sub-agent; a late, repeated or stray report changes nothing and gives false. With <paramref name="suspected"/>, for a
    /// stop read from the agent's records after it looked stopped that way, the turn must still look stopped the same way now,
    /// under the same lock (<see cref="QuotaSuspect"/>): one that went back to work, now waits on a permission, or reported idle
    /// or done after an error while the records were read is not taken, since each way is read under its own rules
    /// (<see cref="QuotaSignals.Read"/>: a stop after idle or done needs no reply found); a prompt's stop must come from the
    /// sub-agent's own windows. The pool is kept only as <see cref="QuotaPools"/> allows.
    /// </summary>
    public bool QuotaHit(QuotaStop stop, string turnId, QuotaSuspicion? suspected = null)
    {
        lock (_gate)
        {
            if (_exited || Control == ChildControl.User || _turns.Count == 0 || _turns[^1].Id != turnId) return false;
            if (suspected is { } why && (QuotaSuspectLocked() is not { } suspect || suspect.Turn != turnId || suspect.Why != why
                || (why == QuotaSuspicion.Blocked && stop.Source != QuotaSource.Limits))) return false;
            if (!EndAtQuotaLocked(stop)) return false;
        }
        Raise();
        return true;
    }

    /// <summary>
    /// A hook's report that the sub-agent stopped at its usage limit, made at <paramref name="firedAt"/> by the hook's own clock
    /// (the same PC's): it ends the lead's latest turn only when that turn began at or before then, so a report from an earlier
    /// turn that arrives late, after the user took the sub-agent over, handed it back and the lead sent again, never ends the
    /// newer turn. A time more than <see cref="HookClockSkew"/> ahead of SicTerm's clock is no report. For the lead's turn a
    /// takeover cut off, whether the user still has the sub-agent or the hand-back reopened it, the stop is held with its time,
    /// since it may be a request of the user's own: the transcript tells (<see cref="TryEndAtTakeoverQuota"/>).
    /// </summary>
    public bool QuotaHitFired(QuotaStop stop, DateTimeOffset firedAt)
    {
        lock (_gate)
        {
            if (_exited || _turns.Count == 0) return false;
            if (firedAt < _turns[^1].StartedAt || firedAt > _clock() + HookClockSkew) return false;
            if (Control == ChildControl.User)
            {
                // The lead's turn the takeover cut off stopped at the limit while the user had it: kept for the hand-back.
                // One from before a restart has its end (_heldResult): the stop is of the user's own work.
                if (_turns[^1] is not { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null, Restored: false }) return false;
                HoldQuotaLocked(stop, firedAt);
                return true;
            }
            if (ReopenedLocked)
            {
                // Reported after the hand-back: held the same way. A read in flight that would confirm a partial reply is stale now.
                HoldQuotaLocked(stop, firedAt);
                _endGeneration++;
            }
            else if (!EndAtQuotaLocked(stop)) return false;
        }
        Raise();
        return true;
    }

    /// <summary>
    /// Holds a stop for the reopened turn, keeping the earliest by the hooks' own times whatever order they arrive in: the first
    /// may be the lead's request, and a later one a request the user typed after it (<see cref="TakeoverQuotaAt"/>).
    /// </summary>
    private void HoldQuotaLocked(QuotaStop stop, DateTimeOffset firedAt)
    {
        if (_takeoverQuotaLast is not { } newest || newest < firedAt) _takeoverQuotaLast = firedAt;
        if (_takeoverQuota is { } held && held.At <= firedAt) return;
        _takeoverQuota = (stop.Sanitized(), firedAt);
    }

    /// <summary>Ends the latest turn at the usage limit when it is still open; false otherwise.</summary>
    private bool EndAtQuotaLocked(QuotaStop stop)
    {
        var turn = _turns[^1];
        if (turn.Status is not (TurnStatus.Working or TurnStatus.Blocked)) return false;
        _turns[^1] = turn with { Status = TurnStatus.Quota, EndedAt = _clock(), EndedBy = "quota_" + stop.SourceWord, BlockedKind = null, Quota = stop.Sanitized() };
        SettledLocked();
        return true;
    }

    /// <summary>
    /// The agent's own record of the end of <paramref name="expectedTurnId"/> says that it failed (<see cref="TurnFailure"/>): it ends at the usage limit
    /// with <paramref name="stop"/>, else as error, and the agent is at rest, though it reported work; one that reported a prompt still waits on it until
    /// it says otherwise or the user takes it over. Only while that turn is the latest and open, the
    /// lead drives the sub-agent and nothing that bears on it has changed since <paramref name="endGeneration"/>. As with a hook's report, an error ends no
    /// turn that waits on a prompt, and a turn reopened at a hand-back waits until the transcript has every request the user made
    /// (<paramref name="userRequests"/>).
    /// </summary>
    public bool TryEndFailed(string expectedTurnId, long endGeneration, string error, QuotaStop? stop, int userRequests = 0)
    {
        lock (_gate)
        {
            if (_exited || Control != ChildControl.Lead || _turns.Count == 0 || endGeneration != _endGeneration || _turns[^1] is not { Status: TurnStatus.Working or TurnStatus.Blocked } turn
                || turn.Id != expectedTurnId || _reopened && userRequests < _submissions.Count || stop is null && PromptBlockedLocked) return false;
            var waits = PromptBlockedLocked;
            if (stop is not null) EndAtQuotaLocked(stop);
            else
            {
                _turns[^1] = turn with { Status = TurnStatus.Error, EndedAt = _clock(), EndedBy = "transcript", Error = TeamText.OneLine(error, 40), BlockedKind = null, Takeover = _reopened ? TurnTakeover.Assisted : null };
                SettledLocked();
            }
            _endGeneration++;
            _reported = waits ? ProgramState.Blocked : ProgramState.Idle;
            if (!waits) _lastRestAt = _clock();
        }
        Raise();
        return true;
    }

    /// <summary>
    /// The plan's own reading shows that the limit <paramref name="turnId"/> stopped at has reset (<see cref="QuotaSignals.ResetSince"/>): the sub-agent
    /// takes a send again, as at a reset known when it stopped. False when that turn is not what holds it.
    /// </summary>
    public bool QuotaReset(string turnId)
    {
        lock (_gate)
        {
            if (!QuotaStoppedLocked || _turns[^1].Id != turnId) return false;
            _quotaRescued = true;
        }
        Raise();
        return true;
    }

    /// <summary>The model the session says it runs, from wherever the host read it.</summary>
    public void ModelSeen(string? model)
    {
        if (model is not { Length: > 0 }) return;
        lock (_gate) Model = model;
        Raise();
    }

    /// <summary>The process ended: the lead's working turn ends with it, at quota when a stop at the usage limit is held for it (<see cref="EndAtHeldQuotaLocked"/>).</summary>
    public void Exited()
    {
        lock (_gate)
        {
            _exited = true;
            _endGeneration++;
            EndAtHeldQuotaLocked();
            // A turn that had already ended keeps the model it ended with, none included: only one the exit ends takes the model now.
            ClearTurnLocked();
            if (_turns.Count > 0 && _turns[^1].Status is TurnStatus.Working or TurnStatus.Blocked)
            {
                _turns[^1] = _turns[^1] with { Status = TurnStatus.Exited, EndedAt = _clock(), EndedBy = "exit" };
                SettledLocked();
            }
        }
        Raise();
    }

    /// <summary>
    /// The user typed into the sub-agent. Waiting on a prompt (or just after answering one), it is an answer: the lead keeps it.
    /// So it is while the sub-agent shows a question of its own without reporting blocked (Codex's request_user_input menu):
    /// <paramref name="questionShown"/> reads that from the transcript, and is asked only for a key that would otherwise take the
    /// sub-agent over, outside the lock. Otherwise the user takes it over, and a turn of the lead's still working is the lead's no longer.
    /// </summary>
    public InputOutcome UserInput(Func<bool>? questionShown = null) => UserInput(default, questionShown);

    /// <summary>
    /// The same with what was known of the key as it was pressed. What the program had said by then (<see cref="UserKey.Waits"/>) counts before what the window
    /// has been told, in both directions: the report of a prompt may be on its way here still, and so may the one that it is answered. While the prompt stands,
    /// each key of the answer renews the grace, however long the answer takes. Once it is gone the grace is for keys prompts are answered with alone
    /// (<see cref="UserKey.MayAnswer"/>): text, Escape or a paste is no longer an answer. Such a key into a turn at work that shows no prompt is
    /// <see cref="InputOutcome.Unsure"/>; any other takes the sub-agent over at once, with the keys before it.
    /// </summary>
    public InputOutcome UserInput(UserKey key, Func<bool>? questionShown = null)
    {
        var asked = false;
        if (questionShown is not null)
        {
            bool takes;
            // Only for the lead's open turn: a question read from the transcript says nothing once the turn is over.
            lock (_gate)
            {
                PromptSinceLocked(key);
                takes = OutcomeLocked(_clock(), key, asked: false) is InputOutcome.TakeOver or InputOutcome.Unsure && _turns.Count > 0 && _turns[^1].Status is TurnStatus.Working or TurnStatus.Blocked;
            }
            if (takes) asked = questionShown();
        }
        InputOutcome outcome;
        lock (_gate)
        {
            var now = _clock();
            PromptSinceLocked(key);
            outcome = OutcomeLocked(now, key, asked);
            if (outcome == InputOutcome.TakeOver)
            {
                // The time of a key that waited was up as this one was pressed, which alone would have waited too: that is said as at the time's end.
                _takenLate = _unsure is not null && key.MayAnswer;
                TakeOverLocked();
            }
            else if (outcome == InputOutcome.Unsure) _unsure ??= new(AnsweredLocked(key), key.Prompt?.Version ?? 0, now, now + UnsureGrace);
            // The grace runs from the last key while the prompt stood, and keys after it do not renew it: a stream of keys after the
            // prompt has gone takes the sub-agent over once the grace is out.
            else if (outcome == InputOutcome.BlockedAssist)
            {
                var shown = asked || WaitsLocked(key);
                // A key that waits went to this prompt as well. Not one of another run, turn or conversation, with the line it sent: that is settled for itself.
                if (shown && _unsure is { } unsure && (unsure.For with { Prompt = 0 }).Fits(AnsweredLocked(key) with { Prompt = 0 }) && StillInLocked(unsure)) _unsure = null;
                if (shown || now >= _assistUntil) (_assistUntil, _assistFor) = (now + AssistGrace, AnsweredLocked(key));
            }
        }
        Raise();
        return outcome;
    }

    /// <summary>
    /// Settles a key that may have answered a prompt (<see cref="InputOutcome.Unsure"/>), once it was looked for everywhere it may show: with
    /// <paramref name="asked"/>, the transcript shows a question open, and it was the answer. With none by the end of <see cref="UnsureGrace"/>, the user takes the
    /// sub-agent over as of that key, and a line sent with it is a request of theirs; so they did when the turn ended first, which this then says once. Null when
    /// nothing is held any more: a prompt was reported, or the user has the sub-agent. <see cref="InputOutcome.Unsure"/> while there is time left.
    /// </summary>
    /// <param name="key">The key the look was for (<see cref="UnsureSince"/>): a question found for one says nothing of another. Null for whichever waits.</param>
    public InputOutcome? SettleUnsure(bool asked = false, DateTimeOffset? key = null)
    {
        InputOutcome outcome;
        lock (_gate)
        {
            if (_takenLate)
            {
                _takenLate = false;
                return InputOutcome.TakeOver;
            }
            if (_unsure is not { } unsure || Control == ChildControl.User) return null;
            var now = _clock();
            if (asked && (key is null || key == unsure.At) && StillInLocked(unsure))
            {
                ConfirmLocked(unsure, unsure.For.Prompt);
                outcome = InputOutcome.BlockedAssist;
            }
            else if (now < unsure.Until) return InputOutcome.Unsure;
            else
            {
                TakeOverLocked();
                outcome = InputOutcome.TakeOver;
            }
        }
        Raise();
        return outcome;
    }

    /// <summary>When the key that waits (<see cref="InputOutcome.Unsure"/>) was pressed, the first of them; null when none does.</summary>
    public DateTimeOffset? UnsureSince { get { lock (_gate) return _unsure?.At; } }

    /// <summary>The sub-agent is in the conversation still that <paramref name="unsure"/> was pressed in, as far as either is known.</summary>
    private bool StillInLocked(UnsureKey unsure) => SameConversation(unsure.For.Session, Conversation?.Invoke());

    /// <summary>The key that waited was the answer to prompt <paramref name="prompt"/> of the run, the conversation and the turn it was pressed in: the grace is for that one alone.</summary>
    private void ConfirmLocked(UnsureKey unsure, long prompt) => (_unsure, _assistUntil, _assistFor) = (null, _clock() + AssistGrace, unsure.For with { Prompt = prompt });

    /// <summary>A prompt came up after the key that waits and before <paramref name="key"/>, answered already or not: the one before was for it, though its report is on its way here still.</summary>
    private void PromptSinceLocked(UserKey key)
    {
        if (_unsure is { } unsure && key.Prompt is { } seen && key.Run == unsure.For.Run && seen.Prompt > unsure.For.Prompt
            && SameConversation(unsure.For.Session, key.Session) && StillInLocked(unsure)) ConfirmLocked(unsure, seen.Prompt);
    }

    /// <summary>Whether the sub-agent waits on a prompt, as far as was known when <paramref name="key"/> was pressed.</summary>
    private bool WaitsLocked(UserKey key) => _upgrade is not null || (key.Waits ?? _reported == ProgramState.Blocked);

    private Answered AnsweredLocked(UserKey key) => new(key.Run, key.Session, _turns.Count == 0 ? null : _turns[^1].Id, key.Prompt?.Prompt ?? 0);

    /// <summary>What a key does now (<see cref="UserInput(UserKey, Func{bool})"/>); <paramref name="asked"/>: the sub-agent shows a question of its own.</summary>
    private InputOutcome OutcomeLocked(DateTimeOffset now, UserKey key, bool asked)
    {
        // Before the sub-agent has reported anything of its first turn it is still starting, and what the user types answers
        // its own startup questions (a folder's trust, an update): help, as with a prompt. OpenCode reports idle as
        // it comes up, before the first message is taken, and that idle is still the start.
        var starting = (_reported is null or ProgramState.Idle) && _turns.Count == 1 && _turns[0].Status == TurnStatus.Working && !_workedSinceTurnBegan;
        if (Control == ChildControl.User) return InputOutcome.AlreadyUser;
        // Stopped at its limit, whatever it shows: a keystroke there is the user's rescue (a model switched in the pane), never
        // help with the lead's turn, which is over.
        if (QuotaStoppedLocked) return InputOutcome.TakeOver;
        var answers = key.MayAnswer || key == default;
        if (!_exited && (WaitsLocked(key) || starting || answers && now < _assistUntil && _assistFor.Fits(AnsweredLocked(key)) || asked)) return InputOutcome.BlockedAssist;
        // The window shows a prompt still that the program has put away this moment: a key prompts are answered with was for that one.
        var putAway = _reported == ProgramState.Blocked && key.Waits == false;
        if (!_exited && key.MayAnswer && putAway && _unsure is null && _said is { } said && said.Prompt == key.Prompt!.Prompt) return InputOutcome.BlockedAssist;
        // Only in a turn at work, where a prompt comes up: a key into a sub-agent at rest, or one a message is on its way to, answers none.
        if (!_exited && key.MayAnswer && _workedSinceTurnBegan && (_reported is null or ProgramState.Working || putAway) && _turns is [.., { Status: TurnStatus.Working or TurnStatus.Blocked }]
            && !(now >= _unsure?.Until)) return InputOutcome.Unsure;
        return InputOutcome.TakeOver;
    }

    /// <summary>
    /// The sub-agent's screen shows that <paramref name="expectedTurnId"/> stopped at its usage limit and that it asks there for an upgrade, credits or another
    /// model (<see cref="AgyQuotaWatch"/>): the turn waits on the user, as <see cref="WaitAnswer.QuotaUpgrade"/>, until <see cref="UpgradeGone"/>, whatever the agent
    /// reports of itself meanwhile. Nothing is over: a model switched there goes on with the turn. Only while that turn is the latest and open, the lead drives
    /// the sub-agent, it waits on no permission, and nothing that bears on it has changed since <paramref name="endGeneration"/>.
    /// </summary>
    /// <param name="instance">Which such prompt it is: the lead is told of each once, whoever has had the sub-agent in between.</param>
    public bool UpgradeShown(string expectedTurnId, long endGeneration, long instance)
    {
        lock (_gate)
        {
            if (_exited || Control != ChildControl.Lead || _upgrade is not null || endGeneration != _endGeneration || _turns is not [.., { Status: TurnStatus.Working or TurnStatus.Blocked } turn]
                || turn.Id != expectedTurnId || turn is { Status: TurnStatus.Blocked, BlockedKind: "permission" }) return false;
            _upgrade = (turn.Id, instance);
            _turns[^1] = turn with { Status = TurnStatus.Blocked, BlockedKind = WaitAnswer.QuotaUpgrade, Upgrade = instance };
            if (_unsure is { } unsure && StillInLocked(unsure)) ConfirmLocked(unsure, unsure.For.Prompt);
            _endGeneration++;
            _wakeVersion++;
        }
        Raise();
        return true;
    }

    /// <summary>That prompt is gone, with the turn still open: it is at work, or waits, as the agent last said.</summary>
    public bool UpgradeGone(string expectedTurnId)
    {
        lock (_gate)
        {
            if (_upgrade is not { } shown || shown.Turn != expectedTurnId || _turns is not [.., { Status: TurnStatus.Blocked } turn] || turn.Id != expectedTurnId) return false;
            var waits = _reported == ProgramState.Blocked;
            _turns[^1] = turn with { Status = waits ? TurnStatus.Blocked : TurnStatus.Working, BlockedKind = waits ? _reportedKind : null, Upgrade = null };
            _upgrade = null;
            _endGeneration++;
            _wakeVersion++;
        }
        Raise();
        return true;
    }

    /// <summary>
    /// The upgrade prompt the lead has not been told of, for a wait under way or a wake: its turn, which stays open and is not collected, and a key that no
    /// other prompt of the sub-agent has. Null without one, and while the user has the sub-agent.
    /// </summary>
    public (string Turn, string Key)? Attention { get { lock (_gate) return AttentionLocked; } }

    private (string Turn, string Key)? AttentionLocked => _upgrade is { } shown && Control == ChildControl.Lead && !_exited && !(_upgradeTold is { } told && told == shown)
        ? (shown.Turn, shown.Turn + "#" + WaitAnswer.QuotaUpgrade + "-" + shown.Instance.ToString(System.Globalization.CultureInfo.InvariantCulture)) : null;

    /// <summary>The lead is told of <see cref="Attention"/> in <paramref name="turnId"/> with this; false when it was already, or there is none.</summary>
    /// <param name="key">Only when it is that prompt still; null for whichever there is.</param>
    public bool TellAttention(string turnId, string? key = null)
    {
        lock (_gate)
        {
            if (AttentionLocked is not { } attention || attention.Turn != turnId || key is not null && attention.Key != key) return false;
            _upgradeTold = _upgrade;
            _wakeVersion++;
            return true;
        }
    }

    /// <summary>Whether <paramref name="key"/>, what a wake is for, is still to be told: a turn's result (<see cref="AwaitsCollection"/>), or a prompt (<see cref="Attention"/>).</summary>
    public bool StillOwed(string key) => AwaitsCollection(key) || Attention?.Key == key;

    /// <summary>Keeps <see cref="Attention"/> for one answer, as <see cref="Reserve"/> keeps a result; null when there is none, or another has it.</summary>
    /// <param name="alone">Off for the receipt of the answer that has it (<see cref="WaitReceipts.Give"/>), which keeps it beyond that answer.</param>
    /// <param name="key">Only when it is that prompt still; null for whichever there is.</param>
    public AttentionHold? ReserveAttention(string turnId, bool alone = true, string? key = null)
    {
        lock (_gate) return AttentionLocked is { } attention && attention.Turn == turnId && (key is null || attention.Key == key) && !(alone && _reserved.ContainsKey(attention.Key))
            ? KeepAttentionLocked(attention) : null;
    }

    private AttentionHold KeepAttentionLocked((string Turn, string Key) attention)
    {
        _reserved[attention.Key] = _reserved.GetValueOrDefault(attention.Key) + 1;
        return new AttentionHold(attention.Turn, attention.Key, new Reservation(this, attention.Key));
    }

    /// <summary>
    /// What keeps the prompt there is now for an answer about to be made: <paramref name="kept"/> while it is that one still. Of one that is gone it is let go of, and the prompt that
    /// came in its place is kept, unless another answer has that; null when there is none to tell of.
    /// </summary>
    public AttentionHold? KeepAttention(AttentionHold? kept, string turnId)
    {
        if (kept is not null && Attention?.Key == kept.Key) return kept;
        kept?.Dispose();
        return ReserveAttention(turnId);
    }

    /// <summary>
    /// Whether <paramref name="result"/> is to tell the lead of an upgrade prompt: the key of that prompt, when it is the very one that is <paramref name="kept"/> for this answer. It is told
    /// with the answer when that asks for no <paramref name="receipt"/>, else once the receipt is back. Null for any other answer, which says that the lead is told of the prompt in another.
    /// </summary>
    public string? TellsPrompt(AttentionHold? kept, bool receipt, ref WaitAnswer result)
    {
        if (!result.AsksForUpgrade) return null;
        bool tells;
        lock (_gate)
            tells = kept is not null && kept.Turn == result.Turn && AttentionLocked is { } attention && attention.Key == kept.Key && (receipt || TellAttention(kept.Turn, kept.Key));
        result = result with { Repeats = !tells };
        return tells ? kept!.Key : null;
    }

    /// <summary>Take over, from the pane header: the user drives the sub-agent until Hand back.</summary>
    public void TakeOver()
    {
        lock (_gate) TakeOverLocked();
        Raise();
    }

    /// <summary>True once per takeover, on the lead's first read, even if hand-back and takeover precede a UI refresh.</summary>
    internal bool FirstReadDuringTakeover()
    {
        lock (_gate)
        {
            if (Control != ChildControl.User || _readDuringTakeover) return false;
            _readDuringTakeover = true;
            return true;
        }
    }

    /// <summary>
    /// Hand back: the lead may send to the sub-agent and close it again. A marked turn of the lead's that the takeover cut off is
    /// reopened under its own id, as the work the sub-agent did for that message may go on, or have ended, while the user had it:
    /// its end is then pending as usual (a Stop since the takeover counts, as does done or idle), and the reply to its marked
    /// request ends it (<see cref="TranscriptTail.MarkedReply"/>); the host gives it up as interrupted only when the transcript
    /// shows it cut off or followed by another request (<see cref="TryAbandon"/>). A wait on that turn answers still_working
    /// meanwhile. The host reads its transcript at once (<see cref="Settling"/>), since what the user did may already settle it.
    /// A stop at the usage limit reported while the user had it (<see cref="QuotaHitFired"/>) is held until the transcript says
    /// whose it was (<see cref="TryEndAtTakeoverQuota"/>).
    /// </summary>
    public void HandBack()
    {
        lock (_gate)
        {
            if (Control != ChildControl.User) return;
            var until = _clock().AddSeconds(3);
            for (var i = _submissions.Count - 1; i >= 0 && _submissions[i].Until is null; i--)
                _submissions[i] = _submissions[i].HandedBack(until);
            if (_uncertain is { Until: null } pending) _uncertain = pending.HandedBack(until);
            Control = ChildControl.Lead;
            _wakeVersion++;
            _readDuringTakeover = false;
            _readHeld = false;
            _endGeneration++;
            if (_heldResult is { } result && _turns.Count > 0 && _turns[^1] is { Status: TurnStatus.Interrupted, EndedBy: SavedTurn.TakenOver } held && held.Id == result.Id)
            {
                // It ended before SicTerm closed, and how is known: no work of its goes on that could end it now.
                _turns[^1] = result;
                ClearTurnLocked();
            }
            else if (!_exited && _turns.Count > 0 && _turns[^1] is { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null } failedTurn
                && _takeoverError is { } failed && _takeoverQuota is null
                && !(_lastStopAt is { } stoppedSince && stoppedSince > failed.At)
                && !(LastSubmittedAt is { } sent && sent > failed.At))
            {
                // The turn failed while the user had it, and nothing came after the failure (no Stop, no request of the user's own):
                // it ends as error now, with no Stop or reply to wait for. A Stop before the failure (the lead's request answered, then
                // a request of the user's that failed) leaves the failure the last word.
                _turns[^1] = failedTurn with
                {
                    Status = TurnStatus.Error, EndedAt = _clock(), EndedBy = "stop_failure", Error = failed.Error, BlockedKind = null, Takeover = TurnTakeover.Assisted
                };
                SettledLocked();
            }
            else if (!_exited && _turns.Count > 0 && _turns[^1] is { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null } taken)
            {
                _takeoverError = null;
                // A stop at the limit reported meanwhile stays held (_takeoverQuota): it may be a request of the user's own, after
                // this one was answered, and only the transcript tells (TryEndAtTakeoverQuota).
                _turns[^1] = taken with { Status = TurnStatus.Working, EndedAt = null, EndedBy = null };
                _reopened = true;
                _workedSinceTurnBegan = true;
                _stopSinceTurnBegan = _stopSinceTurnBegan || (_lastStopAt is { } stopped && taken.EndedAt is { } cut && stopped >= cut);
            }
            else
            {
                // No turn of the lead's is held: nothing the takeover kept bears on any.
                var reopened = _reopened;
                ClearTurnLocked();
                _reopened = reopened;
            }
        }
        Raise();
    }

    /// <summary>The answer for <paramref name="turnId"/> now; <see cref="WaitAnswer.StillWorking"/> while it works and the lead drives it.</summary>
    /// <param name="collect">Whether it counts as given to the lead with this; not where that waits for a receipt (<see cref="WaitReceipt"/>).</param>
    public WaitAnswer Answer(string turnId, bool collect = true)
    {
        lock (_gate) return AnswerLocked(turnId, collect);
    }

    /// <summary>Whether <paramref name="turnId"/> has ended for good with an answer not counted as given to the lead yet.</summary>
    public bool AwaitsCollection(string turnId)
    {
        lock (_gate) return _turns.Find(item => item.Id == turnId) is { } turn && !HeldLocked(turn) && !_collected.Contains(turnId);
    }

    /// <summary>How many answers under way have each turn.</summary>
    private readonly Dictionary<string, int> _reserved = new(StringComparer.Ordinal);

    /// <summary>A turn is reserved no more: a wait may look at it again. Raised on any thread, outside the lock.</summary>
    public event Action? Freed;

    /// <summary>Whether an answer under way has <paramref name="turnId"/>.</summary>
    public bool Reserved(string turnId) { lock (_gate) return _reserved.ContainsKey(turnId); }

    /// <summary>
    /// Keeps <paramref name="turnId"/> for one answer until that is disposed: a wait on any of several passes it over meanwhile (<see cref="WaitAny.First"/>). It counts nothing as given,
    /// so however the answer ends, the result is there again.
    /// </summary>
    /// <param name="alone">Null when another answer has it already, or its result was given.</param>
    public IDisposable? Reserve(string turnId, bool alone = false)
    {
        lock (_gate)
        {
            if (alone && (_reserved.ContainsKey(turnId) || !AwaitsCollection(turnId))) return null;
            _reserved[turnId] = _reserved.GetValueOrDefault(turnId) + 1;
        }
        return new Reservation(this, turnId);
    }

    private sealed class Reservation(ChildTurns turns, string turn) : IDisposable
    {
        private int _over;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _over, 1) != 0) return;
            TaskCompletionSource[] waiters;
            lock (turns._gate)
            {
                if (--turns._reserved[turn] > 0) return;
                turns._reserved.Remove(turn);
                waiters = turns._waiters.ToArray();
                turns._waiters.Clear();
            }
            // A wait on the turn alone passed over a prompt that was kept for another answer, which may not have arrived.
            foreach (var waiter in waiters) waiter.TrySetResult();
            turns.Freed?.Invoke();
        }
    }

    /// <summary>The answer for <paramref name="turnId"/> was written out to the lead (<see cref="WaitReceipt"/>) and counts as given; false, and nothing changes, unless it was still to be.</summary>
    public bool Collect(string turnId)
    {
        lock (_gate)
        {
            if (_turns.Find(item => item.Id == turnId) is not { } turn || HeldLocked(turn) || !_collected.Add(turnId)) return false;
            _wakeVersion++;
            return true;
        }
    }

    /// <summary>The turn is not over for the lead: open, or cut off by the user, who has the sub-agent.</summary>
    private bool HeldLocked(TurnRecord turn) => turn.Status is TurnStatus.Working or TurnStatus.Blocked || (turn.Status == TurnStatus.Interrupted && Control == ChildControl.User);

    /// <summary>
    /// Waits for <paramref name="turnId"/> to end: its reply, the process's exit, an interrupt or a takeover. A prompt for the
    /// user does not end the wait, so a lead stays in its tool call while the user answers in the sub-agent's pane and hears the
    /// turn's end at once. After <paramref name="timeout"/>, the answer then: <see cref="WaitAnswer.StillWorking"/>, or
    /// <see cref="WaitAnswer.Blocked"/> with its kind while the prompt still waits, either answered by waiting again. A prompt the lead is
    /// to be told of (<see cref="Attention"/>) answers at once, the first time, and leaves the turn open.
    /// </summary>
    /// <param name="collect">Whether the answer counts as given to the lead (<see cref="Answer"/>); not where it is told only after another look.</param>
    /// <param name="claim">
    /// Where it does not: given, inside the lock, what keeps that prompt for this answer alone (<see cref="ReserveAttention"/>), to be disposed once the answer is made. Without it called, the
    /// answer tells of no such prompt; another wait on the same turn goes on meanwhile.
    /// </param>
    public async Task<WaitAnswer> WaitAsync(string turnId, TimeSpan timeout, CancellationToken cancellationToken = default, bool collect = true, Action<AttentionHold>? claim = null)
    {
        var deadline = Task.Delay(timeout, cancellationToken);
        while (true)
        {
            TaskCompletionSource changed;
            lock (_gate)
            {
                var answer = AnswerLocked(turnId, collect);
                if (answer.Status is not (WaitAnswer.StillWorking or WaitAnswer.Blocked)) return answer;
                if (AttentionLocked is { } attention && attention.Turn == turnId && !_reserved.ContainsKey(attention.Key))
                {
                    if (collect) TellAttention(turnId);
                    else claim?.Invoke(KeepAttentionLocked(attention));
                    return answer;
                }
                changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add(changed);
            }
            if (await Task.WhenAny(changed.Task, deadline).ConfigureAwait(false) == deadline)
            {
                lock (_gate) _waiters.Remove(changed);
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate) return AnswerLocked(turnId, collect);
            }
        }
    }

    /// <summary>
    /// The answer for <paramref name="turnId"/>; with <paramref name="collect"/>, an answer that ends it for good (anything but
    /// still working, blocked, or held while the user has the sub-agent) counts as given to the lead (<see cref="PendingTurns"/>).
    /// An ended turn followed only by turns the sub-agent began on its own names the newest of them that holds a result (<see cref="WaitAnswer.LaterTurn"/>).
    /// </summary>
    private WaitAnswer AnswerLocked(string turnId, bool collect = true)
    {
        var index = _turns.FindIndex(item => item.Id == turnId);
        if (index < 0) throw new TeamRefusal(TeamRefusal.UnknownTurn, "This sub-agent has no turn " + turnId + ".");
        var turn = _turns[index];
        var held = HeldLocked(turn);
        if (collect && !held && _collected.Add(turn.Id)) _wakeVersion++;
        // The newest turn of the sub-agent's own after this one, when every turn after it is its own.
        string? later = null;
        for (var next = index + 1; next < _turns.Count; next++)
        {
            if (!_turns[next].Self) { later = null; break; }
            if (_turns[next].Status != TurnStatus.Void) later = _turns[next].Id;
        }
        // An ended turn answers with the model that ended it, none if none was known then; an open one with the model now.
        var model = held ? Model : turn.Model;
        var status = StatusLocked(turn);
        return turn.Status switch
        {
            TurnStatus.Done => new(status, turn.Id, turn.Reply, Model: model, Takeover: turn.Takeover, UserMessages: turn.UserMessages, LaterTurn: later,
                MoreExpected: turn.MoreExpected),
            // The same every time, whoever drives the sub-agent now: the turn is over, and nothing the agent wrote goes with it.
            TurnStatus.Quota => new(status, turn.Id, Stop: turn.Quota),
            TurnStatus.Exited => new(status, turn.Id, Model: model),
            TurnStatus.Error => new(status, turn.Id, Kind: turn.Error, Model: model, Takeover: turn.Takeover, LaterTurn: later),
            TurnStatus.Void => new(status, turn.Id, Kind: WaitAnswer.NoReply, Model: model, LaterTurn: later),
            TurnStatus.Interrupted => new(status, turn.Id, Kind: WaitAnswer.IsInterruptKind(turn.EndedBy) ? turn.EndedBy : null, Model: model, Takeover: turn.Takeover,
                UserMessages: turn.UserMessages, LaterTurn: later),
            TurnStatus.Blocked when Control != ChildControl.User => new(status, turn.Id, Kind: turn.BlockedKind, Model: model,
                Repeats: turn.BlockedKind == WaitAnswer.QuotaUpgrade && !(AttentionLocked is { } attention && !_reserved.ContainsKey(attention.Key))),
            _ => new(status, turn.Id, Model: model)
        };
    }

    /// <summary>The status a wait answers for <paramref name="turn"/> now, by its record alone.</summary>
    private string StatusLocked(TurnRecord turn) => turn.Status switch
    {
        TurnStatus.Done => WaitAnswer.Done,
        TurnStatus.Quota => WaitAnswer.Quota,
        TurnStatus.Exited => WaitAnswer.Exited,
        TurnStatus.Error => WaitAnswer.Error,
        TurnStatus.Void => WaitAnswer.Interrupted,
        TurnStatus.Interrupted => Control == ChildControl.User ? WaitAnswer.TakenOver : WaitAnswer.Interrupted,
        _ when Control == ChildControl.User => WaitAnswer.TakenOver,
        TurnStatus.Blocked => WaitAnswer.Blocked,
        _ => WaitAnswer.StillWorking
    };

    private void TakeOverLocked()
    {
        if (Control == ChildControl.User) return;
        if (QuotaStoppedLocked) _quotaRescued = true;
        // A prompt reported before its own record ended the turn is the user's now, and no report may follow of it (TryEndFailed).
        if (_reported == ProgramState.Blocked && _turns.Count > 0 && _turns[^1] is { Status: TurnStatus.Quota, Quota.Source: QuotaSource.Log }) _reported = null;
        var (now, unsure) = (_clock(), _unsure);
        // It began with the first key no prompt was found for.
        var from = unsure?.At ?? now;
        // A queued submission can outlive a later unqueued one, so check every outstanding window.
        for (var i = 0; i < _submissions.Count; i++)
            if (_submissions[i].Until > now) _submissions[i] = _submissions[i] with { Until = now };
        if (_uncertain is { } pending && pending.Until > now) _uncertain = pending with { Until = now };
        _takenOverAt = from;
        Control = ChildControl.User;
        _wakeVersion++;
        _endGeneration++;
        _assistUntil = DateTimeOffset.MinValue;
        (_unsure, _upgrade) = (null, null);
        if (_turns.Count > 0 && _turns[^1].Status is TurnStatus.Working or TurnStatus.Blocked)
            _turns[^1] = _turns[^1] with { Status = TurnStatus.Interrupted, EndedAt = from, EndedBy = "taken_over" };
        if (unsure?.Line is { } line && _turns is [.., { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null }]) CountLocked(line.Kind, line.Sent);
        if (unsure is not null) _due.AddRange(unsure.Own);
    }

    private void Raise()
    {
        TaskCompletionSource[] waiters;
        Action[] due;
        lock (_gate)
        {
            (waiters, due) = (_waiters.ToArray(), _due.ToArray());
            _waiters.Clear();
            _due.Clear();
        }
        foreach (var own in due) own();
        foreach (var waiter in waiters) waiter.TrySetResult();
        Changed?.Invoke();
    }
}
