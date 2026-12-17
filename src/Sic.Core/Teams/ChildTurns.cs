using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>Where one of the lead's turns with a sub-agent stands.</summary>
public enum TurnStatus { Working, Blocked, Done, Interrupted, Exited }

/// <summary>One turn the lead started (a spawn's first message or a send), with its reply once it ended.</summary>
public sealed record TurnRecord(string Id, TurnStatus Status, DateTimeOffset StartedAt, DateTimeOffset? EndedAt = null, string? Reply = null,
    string? EndedBy = null, string? BlockedKind = null);

/// <summary>What the user's typing into a sub-agent did.</summary>
public enum InputOutcome
{
    /// <summary>It answered a prompt the sub-agent was waiting on: help, and the lead keeps control.</summary>
    BlockedAssist,
    /// <summary>The user took the sub-agent over: the lead's sends and close are refused until it is handed back.</summary>
    TakeOver,
    /// <summary>The user already had it.</summary>
    AlreadyUser
}

/// <summary>A <c>wait</c>'s answer: the turn's state, and its reply once it has one.</summary>
/// <param name="Status">done, blocked, exited, taken_over, interrupted or still_working.</param>
public sealed record WaitAnswer(string Status, string Turn, string? Reply = null, string? Kind = null, string? Model = null)
{
    public const string Done = "done", Blocked = "blocked", Exited = "exited", TakenOver = "taken_over", Interrupted = "interrupted", StillWorking = "still_working";
}

/// <summary>
/// One sub-agent's turns and who drives it, as plain state fed by the host: the agent's status reports, the Stop hook's report,
/// a transcript confirmation, the process's exit and the user's typing. A turn ends, in the order trusted, on a Stop hook's
/// report (it brings the reply), or on a status report of done or idle after work confirmed by a new assistant message in the
/// transcript (<see cref="EndPending"/> asks the host to look), or on the process's exit. A quiet terminal ends nothing.
/// Typing into a sub-agent that waits on a prompt answers it (<see cref="InputOutcome.BlockedAssist"/>); typing into one that is
/// idle or working, or Take over, hands it to the user, whose own turns are not the lead's, until Hand back.
/// </summary>
public sealed class ChildTurns(TurnSignal signal, Func<DateTimeOffset>? clock = null)
{
    /// <summary>How long after an answer to a prompt the user's keys still count as that answer (an Enter after the y, arrows in a menu).</summary>
    public static readonly TimeSpan AssistGrace = TimeSpan.FromSeconds(3);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly List<TurnRecord> _turns = [];
    private readonly List<TaskCompletionSource> _waiters = [];
    /// <summary>The turns whose reply an answer has given the lead.</summary>
    private readonly HashSet<string> _collected = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private ProgramState? _reported;
    private bool _exited;
    private DateTimeOffset _assistUntil = DateTimeOffset.MinValue;
    private bool _workedSinceTurnBegan;

    public TurnSignal Signal { get; } = signal;
    public ChildControl Control { get; private set; } = ChildControl.Lead;
    public string? Model { get; private set; }
    public IReadOnlyList<TurnRecord> Turns { get { lock (_gate) return _turns.ToArray(); } }
    public TurnRecord? Current { get { lock (_gate) return _turns.Count == 0 ? null : _turns[^1]; } }

    /// <summary>Raised after any change, outside the lock.</summary>
    public event Action? Changed;

    /// <summary>The sub-agent's state now: exited, waiting on the user, working, or idle; starting until it first reports.</summary>
    public ChildState State
    {
        get
        {
            lock (_gate)
            {
                if (_exited) return ChildState.Exited;
                return _reported switch
                {
                    ProgramState.Blocked => ChildState.Blocked,
                    ProgramState.Working => ChildState.Working,
                    null => _turns.Count > 0 && _turns[^1].Status == TurnStatus.Working ? ChildState.Starting : ChildState.Idle,
                    _ => _turns.Count > 0 && _turns[^1].Status == TurnStatus.Working ? ChildState.Working : ChildState.Idle
                };
            }
        }
    }

    /// <summary>
    /// What this sub-agent holds for its lead (Team Comms' Resume watch): the lead's latest turn still working or waiting on a
    /// prompt, or done with a reply no answer has given the lead yet; nothing while the user has it.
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
                    TurnStatus.Done when !_collected.Contains(turn.Id) => ChildPending.Ready,
                    _ => ChildPending.None
                };
            }
        }
    }

    /// <summary>
    /// For an agent whose turns end on a status report: the lead's turn is working and the agent has reported done or idle after
    /// working, so the host should look for a new assistant message in the transcript (<see cref="Confirmed"/>).
    /// </summary>
    public bool EndPending
    {
        get
        {
            lock (_gate)
                return Signal == TurnSignal.StatusAndTranscript && _turns.Count > 0 && _turns[^1].Status == TurnStatus.Working
                    && _workedSinceTurnBegan && _reported is ProgramState.Done or ProgramState.Idle;
        }
    }

    /// <summary>Starts the lead's next turn (a spawn's first message, or a send the host has just delivered); returns its id.</summary>
    public string Begin()
    {
        string id;
        lock (_gate)
        {
            if (_exited) throw new InvalidOperationException("The sub-agent has exited.");
            id = TeamIds.Turn(_turns.Count + 1);
            _turns.Add(new TurnRecord(id, TurnStatus.Working, _clock()));
            _workedSinceTurnBegan = false;
            // A report from before the turn began says nothing about it.
            if (_reported is ProgramState.Done or ProgramState.Idle or ProgramState.Error) _reported = null;
        }
        Raise();
        return id;
    }

    /// <summary>The agent reported its state (OSC 7501, or the host's reading of it).</summary>
    public void Reported(ProgramState state, string? kind = null)
    {
        lock (_gate)
        {
            if (state == ProgramState.Clear) { _reported = null; }
            else _reported = state;
            if (_turns.Count > 0 && _turns[^1] is { } turn && turn.Status is TurnStatus.Working or TurnStatus.Blocked)
            {
                if (state == ProgramState.Working) { _workedSinceTurnBegan = true; _turns[^1] = turn with { Status = TurnStatus.Working, BlockedKind = null }; }
                else if (state == ProgramState.Blocked) { _workedSinceTurnBegan = true; _turns[^1] = turn with { Status = TurnStatus.Blocked, BlockedKind = kind }; }
                else if (state is ProgramState.Done or ProgramState.Idle && turn.Status == TurnStatus.Blocked) _turns[^1] = turn with { Status = TurnStatus.Working, BlockedKind = null };
            }
        }
        Raise();
    }

    /// <summary>A Stop hook reported the end of a turn, with its reply and the model that wrote it. Ends the lead's turn if one is working.</summary>
    public void StopHook(string? reply, string? model)
    {
        lock (_gate)
        {
            if (model is { Length: > 0 }) Model = model;
            // The hook says the agent is at rest, whoever's turn it was.
            _reported = ProgramState.Idle;
            if (_turns.Count > 0 && _turns[^1].Status is TurnStatus.Working or TurnStatus.Blocked)
                _turns[^1] = _turns[^1] with { Status = TurnStatus.Done, EndedAt = _clock(), Reply = reply ?? "", EndedBy = "stop_hook", BlockedKind = null };
        }
        Raise();
    }

    /// <summary>The host found the turn's reply in the transcript after <see cref="EndPending"/>: the turn is done.</summary>
    public void Confirmed(string reply, string? model = null)
    {
        lock (_gate)
        {
            if (model is { Length: > 0 }) Model = model;
            if (_turns.Count > 0 && _turns[^1].Status is TurnStatus.Working or TurnStatus.Blocked)
                _turns[^1] = _turns[^1] with { Status = TurnStatus.Done, EndedAt = _clock(), Reply = reply, EndedBy = "status_and_transcript", BlockedKind = null };
        }
        Raise();
    }

    /// <summary>The model the session says it runs, from wherever the host read it.</summary>
    public void ModelSeen(string? model)
    {
        if (model is not { Length: > 0 }) return;
        lock (_gate) Model = model;
        Raise();
    }

    /// <summary>The process ended: the lead's working turn ends with it.</summary>
    public void Exited()
    {
        lock (_gate)
        {
            _exited = true;
            if (_turns.Count > 0 && _turns[^1].Status is TurnStatus.Working or TurnStatus.Blocked)
                _turns[^1] = _turns[^1] with { Status = TurnStatus.Exited, EndedAt = _clock(), EndedBy = "exit" };
        }
        Raise();
    }

    /// <summary>
    /// The user typed into the sub-agent. Waiting on a prompt (or just after answering one), it is an answer: the lead keeps it.
    /// Otherwise the user takes it over, and a turn of the lead's still working is the lead's no longer.
    /// </summary>
    public InputOutcome UserInput()
    {
        InputOutcome outcome;
        lock (_gate)
        {
            var now = _clock();
            // Before the sub-agent has reported anything of its first turn it is still starting, and what the user types answers
            // its own startup questions (a folder's trust, an update): help, as with a prompt. OpenCode and Hermes report idle as
            // they come up, before the first message is taken, and that idle is still the start.
            var starting = (_reported is null or ProgramState.Idle) && _turns.Count == 1 && _turns[0].Status == TurnStatus.Working && !_workedSinceTurnBegan;
            if (Control == ChildControl.User) outcome = InputOutcome.AlreadyUser;
            else if (!_exited && (_reported == ProgramState.Blocked || starting || now < _assistUntil))
            {
                outcome = InputOutcome.BlockedAssist;
                _assistUntil = now + AssistGrace;
            }
            else { TakeOverLocked(); outcome = InputOutcome.TakeOver; }
        }
        Raise();
        return outcome;
    }

    /// <summary>Take over, from the pane header: the user drives the sub-agent until Hand back.</summary>
    public void TakeOver()
    {
        lock (_gate) TakeOverLocked();
        Raise();
    }

    /// <summary>Hand back: the lead may send to the sub-agent and close it again.</summary>
    public void HandBack()
    {
        lock (_gate) Control = ChildControl.Lead;
        Raise();
    }

    /// <summary>The answer for <paramref name="turnId"/> now; <see cref="WaitAnswer.StillWorking"/> while it works and the lead drives it.</summary>
    public WaitAnswer Answer(string turnId)
    {
        lock (_gate) return AnswerLocked(turnId);
    }

    /// <summary>
    /// Waits for <paramref name="turnId"/> to end: its reply, the process's exit, an interrupt or a takeover. A prompt for the
    /// user does not end the wait, so a lead stays in its tool call while the user answers in the sub-agent's pane and hears the
    /// turn's end at once. After <paramref name="timeout"/>, the answer then: <see cref="WaitAnswer.StillWorking"/>, or
    /// <see cref="WaitAnswer.Blocked"/> with its kind while the prompt still waits, either answered by waiting again.
    /// </summary>
    public async Task<WaitAnswer> WaitAsync(string turnId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = Task.Delay(timeout, cancellationToken);
        while (true)
        {
            TaskCompletionSource changed;
            lock (_gate)
            {
                var answer = AnswerLocked(turnId);
                if (answer.Status is not (WaitAnswer.StillWorking or WaitAnswer.Blocked)) return answer;
                changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add(changed);
            }
            if (await Task.WhenAny(changed.Task, deadline).ConfigureAwait(false) == deadline)
            {
                lock (_gate) _waiters.Remove(changed);
                cancellationToken.ThrowIfCancellationRequested();
                return Answer(turnId);
            }
        }
    }

    private WaitAnswer AnswerLocked(string turnId)
    {
        var turn = _turns.FirstOrDefault(item => item.Id == turnId) ?? throw new TeamRefusal(TeamRefusal.UnknownTurn, "This sub-agent has no turn " + turnId + ".");
        if (turn.Status == TurnStatus.Done) _collected.Add(turn.Id);
        return turn.Status switch
        {
            TurnStatus.Done => new(WaitAnswer.Done, turn.Id, turn.Reply, Model: Model),
            TurnStatus.Exited => new(WaitAnswer.Exited, turn.Id, Model: Model),
            TurnStatus.Interrupted => new(Control == ChildControl.User ? WaitAnswer.TakenOver : WaitAnswer.Interrupted, turn.Id, Model: Model),
            _ when Control == ChildControl.User => new(WaitAnswer.TakenOver, turn.Id, Model: Model),
            TurnStatus.Blocked => new(WaitAnswer.Blocked, turn.Id, Kind: turn.BlockedKind, Model: Model),
            _ => new(WaitAnswer.StillWorking, turn.Id, Model: Model)
        };
    }

    private void TakeOverLocked()
    {
        Control = ChildControl.User;
        _assistUntil = DateTimeOffset.MinValue;
        if (_turns.Count > 0 && _turns[^1].Status is TurnStatus.Working or TurnStatus.Blocked)
            _turns[^1] = _turns[^1] with { Status = TurnStatus.Interrupted, EndedAt = _clock(), EndedBy = "taken_over" };
    }

    private void Raise()
    {
        TaskCompletionSource[] waiters;
        lock (_gate) { waiters = _waiters.ToArray(); _waiters.Clear(); }
        foreach (var waiter in waiters) waiter.TrySetResult();
        Changed?.Invoke();
    }
}
