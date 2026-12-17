namespace Sic.Core.Teams;

/// <summary>What one line of Team Comms says happened.</summary>
public enum CommsKind
{
    /// <summary>The lead started a sub-agent on a task (lead → sub-agent).</summary>
    Task,
    /// <summary>The lead sent a sub-agent a follow-up (lead → sub-agent).</summary>
    Message,
    /// <summary>A sub-agent's turn ended with its reply (sub-agent → lead).</summary>
    Reply,
    /// <summary>A sub-agent waits on a prompt only the user answers.</summary>
    Blocked,
    /// <summary>The user took a sub-agent over.</summary>
    TakenOver,
    /// <summary>The user handed a sub-agent back to its lead.</summary>
    HandedBack,
    /// <summary>The lead closed a sub-agent.</summary>
    Closed,
    /// <summary>A sub-agent's process ended.</summary>
    Exited
}

/// <summary>
/// One line of Team Comms. <paramref name="Via"/> says how it travelled (a task file, a typed line, a Stop hook, the transcript),
/// for the drawer's protocol details; <paramref name="Detail"/> is a blocked prompt's kind.
/// </summary>
public sealed record CommsEntry(long Id, DateTimeOffset At, CommsKind Kind, string ChildId, string Role, string Text,
    string? Profile = null, string? Turn = null, string? Via = null, string? Model = null, string? Detail = null)
{
    /// <summary>Whether it is a message between agents (a task, a follow-up, a reply), not a note about a sub-agent.</summary>
    public bool IsMessage => Kind is CommsKind.Task or CommsKind.Message or CommsKind.Reply;
}

/// <summary>
/// What a lead and its sub-agents said to each other, and what happened to them, as Team Comms shows it: kept in memory for each
/// lead, the newest <see cref="MaxEntries"/> only, and gone when the lead's pane goes. The transcripts in Sessions stay the record.
/// The host adds what it does itself (a spawn, a send, a close); <see cref="Observe"/> reads the rest from a sub-agent's turns as
/// they change, whatever told them (a Stop hook, a transcript, the user's keys), so nothing depends on an agent reporting back.
/// </summary>
public sealed class TeamCommsLog(Func<DateTimeOffset>? clock = null)
{
    /// <summary>The most lines kept for one lead; older ones go first.</summary>
    public const int MaxEntries = 300;

    /// <summary>The longest text kept for one line, in characters; the rest is cut with an ellipsis.</summary>
    public const int MaxText = 8000;

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly object _gate = new();
    private readonly Dictionary<string, List<CommsEntry>> _byLead = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Seen> _seen = new(StringComparer.Ordinal);
    private long _next;

    /// <summary>What <see cref="Observe"/> last saw of a sub-agent.</summary>
    private sealed class Seen
    {
        public Dictionary<string, TurnStatus> Turns { get; } = new(StringComparer.Ordinal);
        public ChildControl Control { get; set; } = ChildControl.Lead;
        public bool Exited { get; set; }
    }

    /// <summary>Raised after a line is added, with the lead it belongs to, outside the lock.</summary>
    public event Action<string, CommsEntry>? Added;

    /// <summary>Adds a line to <paramref name="leadId"/>'s comms and returns it.</summary>
    public CommsEntry Add(string leadId, CommsKind kind, string childId, string role, string text, string? profile = null, string? turn = null,
        string? via = null, string? model = null, string? detail = null)
    {
        var entry = new CommsEntry(0, _clock(), kind, childId, role, Bounded(text), profile, turn, via, model, detail);
        lock (_gate)
        {
            entry = entry with { Id = ++_next };
            if (!_byLead.TryGetValue(leadId, out var entries)) _byLead[leadId] = entries = [];
            entries.Add(entry);
            if (entries.Count > MaxEntries) entries.RemoveRange(0, entries.Count - MaxEntries);
        }
        Added?.Invoke(leadId, entry);
        return entry;
    }

    /// <summary>The lines of <paramref name="leadId"/>'s comms, oldest first.</summary>
    public IReadOnlyList<CommsEntry> Of(string leadId)
    {
        lock (_gate) return _byLead.TryGetValue(leadId, out var entries) ? entries.ToArray() : [];
    }

    /// <summary>Whether <paramref name="leadId"/> has any lines.</summary>
    public bool Has(string leadId)
    {
        lock (_gate) return _byLead.TryGetValue(leadId, out var entries) && entries.Count > 0;
    }

    /// <summary>Drops a lead's lines, and what was seen of its sub-agents, as its pane goes.</summary>
    public void Forget(string leadId, IEnumerable<string>? childIds = null)
    {
        lock (_gate)
        {
            _byLead.Remove(leadId);
            foreach (var child in childIds ?? []) _seen.Remove(child);
        }
    }

    /// <summary>
    /// Compares a sub-agent's turns and control with what was last seen of them and adds a line for each change: a turn ended
    /// with a reply, a prompt the user must answer, a takeover or a hand back, the process's end. The first look at a sub-agent
    /// sees the turn the host has just begun; it adds no line for that.
    /// </summary>
    public IReadOnlyList<CommsEntry> Observe(string leadId, string childId, string role, ChildTurns turns)
    {
        var records = turns.Turns;
        var control = turns.Control;
        var pending = new List<(CommsKind Kind, string Text, string? Turn, string? Via, string? Model, string? Detail)>();
        lock (_gate)
        {
            if (!_seen.TryGetValue(childId, out var seen)) _seen[childId] = seen = new Seen();
            foreach (var turn in records)
            {
                var before = seen.Turns.GetValueOrDefault(turn.Id, TurnStatus.Working);
                seen.Turns[turn.Id] = turn.Status;
                if (turn.Status == before) continue;
                switch (turn.Status)
                {
                    case TurnStatus.Done:
                        pending.Add((CommsKind.Reply, turn.Reply ?? "", turn.Id, turn.EndedBy switch { "stop_hook" => "Stop hook", "status_and_transcript" => "transcript", var other => other }, turns.Model, null));
                        break;
                    case TurnStatus.Blocked:
                        pending.Add((CommsKind.Blocked, role + " waits on " + PromptWords(turn.BlockedKind) + ".", turn.Id, null, null, turn.BlockedKind));
                        break;
                    case TurnStatus.Exited when !seen.Exited:
                        seen.Exited = true;
                        pending.Add((CommsKind.Exited, role + " exited.", turn.Id, null, null, null));
                        break;
                }
            }
            if (control != seen.Control)
            {
                seen.Control = control;
                pending.Add(control == ChildControl.User
                    ? (CommsKind.TakenOver, role + " is under the user's control; its lead cannot send to it or close it.", null, null, null, null)
                    : (CommsKind.HandedBack, role + " is back under its lead's control.", null, null, null, null));
            }
        }
        return [.. pending.Select(item => Add(leadId, item.Kind, childId, role, item.Text, turn: item.Turn, via: item.Via, model: item.Model, detail: item.Detail))];
    }

    /// <summary>A sub-agent's process ended with no turn of the lead's working: a line once, unless a turn's end already said so.</summary>
    public CommsEntry? ObserveExit(string leadId, string childId, string role)
    {
        lock (_gate)
        {
            if (!_seen.TryGetValue(childId, out var seen)) _seen[childId] = seen = new Seen();
            if (seen.Exited) return null;
            seen.Exited = true;
        }
        return Add(leadId, CommsKind.Exited, childId, role, role + " exited.");
    }

    /// <summary>A blocked prompt's kind in words: "a permission prompt", "a question", "a sign-in".</summary>
    public static string PromptWords(string? kind) => kind switch
    {
        "permission" => "a permission prompt",
        "question" => "a question",
        "auth" => "a sign-in",
        _ => "a prompt"
    };

    /// <summary>
    /// The badge on a sub-agent whose prompt only the user answers, in Team Comms and in its pane header: "Waiting on Chris"
    /// with Settings → SicTeams' name (<see cref="TeamVoice.Name"/>), else "Waiting on prompt".
    /// </summary>
    public static string WaitingLabel(string? userName) => "Waiting on " + (new TeamVoice(userName).Name ?? "prompt");

    private static string Bounded(string? text)
    {
        text ??= "";
        return text.Length <= MaxText ? text : text[..MaxText] + "…";
    }
}
