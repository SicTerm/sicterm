namespace Sic.Core.Teams;

/// <summary>
/// Ready results of a lead's sub-agents that the lead does not take up, whatever holds them. Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class HeldResults
{
    /// <summary>How long results are ready, the lead not in a turn, before that is shown.</summary>
    public static readonly TimeSpan After = TimeSpan.FromSeconds(60);

    /// <summary>How long a lead must work for that to be a turn: a background task of a resting lead's reports work too, until its carrier is asked.</summary>
    public static readonly TimeSpan TurnSettle = TimeSpan.FromSeconds(15);

    private readonly Dictionary<WakeKey, DateTimeOffset> _seen = [];
    private DateTimeOffset? _rest, _busy;

    /// <summary>Whether <paramref name="ready"/>, the results no <c>wait</c> has taken or is on, is to be shown now.</summary>
    /// <param name="busy">The lead is in a turn, waits on other results, or is being woken.</param>
    public bool Look(IReadOnlyCollection<WakeKey> ready, bool busy, DateTimeOffset now)
    {
        foreach (var key in _seen.Keys.Except(ready).ToList()) _seen.Remove(key);
        foreach (var key in ready) _seen.TryAdd(key, now);
        if (busy)
        {
            _busy ??= now;
            if (now - _busy >= TurnSettle) _rest = null;
            return false;
        }
        _busy = null;
        _rest ??= now;
        return _seen.Count > 0 && now - _rest >= After && now - _seen.Values.Min() >= After;
    }

    /// <summary>
    /// What of <paramref name="facts"/> is to be shown: where results of the lead's conversation are ready only just now, and may still wake it, those of an earlier conversation are what it does
    /// not take up, and are shown alone.
    /// </summary>
    public WakeFacts Shown(WakeFacts facts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return facts.Elsewhere is null || facts.Ready.Keys.Any(key => _seen.TryGetValue(key, out var since) && now - since >= After) ? facts : facts with { Ready = new Dictionary<WakeKey, bool>() };
    }
}

/// <summary>What a lead's agent says of itself by its own reports (OSC 7501), whatever its transcript shows.</summary>
public enum LeadSays
{
    /// <summary>It reports nothing, or has only just come to rest.</summary>
    Nothing,
    Works,
    /// <summary>It has reported itself at rest for as long as results are ready before they are shown (<see cref="HeldResults.After"/>).</summary>
    Rests
}

/// <summary>What is shown of results a lead does not take up, the same in its header, in Team Comms and in the notification.</summary>
/// <param name="Reason">What holds them, a short fact; null where that is not certain.</param>
/// <param name="Age">Since the first of them was ready.</param>
/// <param name="CanWake">The user's click may wake the lead (Resume lead); else Team Comms' goes to the lead's pane, which has no button itself.</param>
/// <param name="Message">A message to the lead is what has it go on, and is asked for in place of the reason.</param>
public sealed record HeldNotice(int Results, string Age, string? Reason, bool CanWake, bool Message = false)
{
    public const string ResumeLead = "Resume lead", ShowLead = "Show lead";

    public const string ResumeTip = "Resumes the lead to collect the results of its sub-agents. Nothing is typed into its pane.",
        ShowTip = "Shows the lead's pane. The lead is not resumed.";

    /// <summary>The button in Team Comms.</summary>
    public string Button => CanWake ? ResumeLead : ShowLead;
    public string Tip => CanWake ? ResumeTip : ShowTip;

    /// <summary>The button in the lead's own pane; null for none.</summary>
    public string? PaneButton => CanWake ? ResumeLead : null;

    /// <summary>"2 results of sub-agents ready for 4 min, not collected · the lead's last turn was stopped before its end", or "2 sub-agent results ready. Send the lead a message to continue."</summary>
    public string Text => Message || Reason is null ? (Results == 1 ? "Sub-agent result ready." : Results + " sub-agent results ready.") + (Message ? " Send the lead a message to continue." : "")
        : (Results == 1 ? "1 result of a sub-agent" : Results + " results of sub-agents") + " ready for " + Age + ", not collected · " + Reason;

    /// <summary>The notification's title.</summary>
    public string Title => Results == 1 ? "1 sub-agent result not collected" : Results + " sub-agent results not collected";

    /// <summary>What the notification says below that and the lead's name.</summary>
    public string Detail => Message || Reason is null ? Text : "Ready for " + Age + " · " + Reason;

    public static HeldNotice Of(LeadWake wake, WakeFacts facts, TimeSpan age, DateTimeOffset now)
    {
        var (hold, clicked) = (Now(wake.Hold(facts, now)), Now(wake.Hold(facts, now, pressed: true)));
        var reason = hold?.Words ?? "the lead has not begun a turn";
        if (hold?.Reason == WakeReason.WakeLimit && TeamWake.LimitEndsAt(wake.Ledger, now, facts.WakesPerHour) is { } at) reason += " · goes on at " + CommsLayout.FormatTime(at);
        // A turn with no end in the transcript is one at work only where the lead's agent says that it works: it may have been stopped with nothing written of it.
        return new(facts.Ready.Count > 0 ? facts.Ready.Count : facts.Elsewhere?.Count ?? 0, AgeWords(age), hold?.Reason == WakeReason.Working && facts.Says != LeadSays.Works ? null : reason,
            clicked is null, clicked is not null && MessageHelps(clicked.Reason, facts.Says));

        // A lead whose agent reports a failure is not at work, whatever its transcript still has it do.
        WakeHold? Now(WakeHold? held) => held?.Reason == WakeReason.Working && facts.Failed ? new(WakeReason.LeadError) : held;
    }

    /// <summary>
    /// Whether a message has the lead go on where <paramref name="hold"/> keeps a click from it: what a lead at rest needs, whatever SicTerm lacks to wake it. Not one that is at work,
    /// waits for another answer, cannot collect, or may not be the one the results are for.
    /// </summary>
    private static bool MessageHelps(string hold, LeadSays says) => hold switch
    {
        WakeReason.Working => says == LeadSays.Rests,
        WakeReason.Exited or WakeReason.Closing or WakeReason.NotDirect or WakeReason.ToolsPending or WakeReason.ToolsMissing or WakeReason.OtherConversation or WakeReason.UnverifiedSession
            or WakeReason.TranscriptUnknown or WakeReason.Blocked or WakeReason.LeadQuota or WakeReason.Collected or WakeReason.InFlight or WakeReason.EvidenceChanged => false,
        // The next message drops for good what was undone; a wake in the queue may still be taken; a plugin on its way may still wake it.
        OpenCodeWake.Undone or OpenCodeWake.TurnUnknown or OpenCodeWake.PluginPending or CodexWakeReason.Outstanding => false,
        _ => says != LeadSays.Works
    };

    /// <summary>Whole minutes, then hours, then days, never rounded up.</summary>
    public static string AgeWords(TimeSpan age) => age.TotalHours < 1 ? Math.Max(1, (int)age.TotalMinutes) + " min"
        : age.TotalDays < 2 ? (int)age.TotalHours + " h" : (int)age.TotalDays + " days";
}

/// <summary>
/// What a sub-agent holds for its lead: a turn of the lead's still in flight, a reply no <c>wait</c> has returned yet, or a turn
/// that stopped at the usage limit that no <c>wait</c> has reported yet. Restored: either of these from before the sub-agent was joined
/// to its lead again, which wakes nobody (<see cref="TurnRecord.Restored"/>).
/// </summary>
public enum ChildPending { None, Working, Blocked, Ready, Quota, Restored }

/// <summary>Team Comms' status bar about a lead: what its header says of results it does not take up, with the button; or, while it rests, what its sub-agents hold for it.</summary>
public sealed record WatchBar(string Text = "", HeldNotice? Held = null)
{
    public bool Shown => Text.Length > 0;

    /// <param name="rests">The lead runs, is not in a turn, waits on no prompt, and has no <c>wait</c> in flight.</param>
    /// <param name="wakes">Nothing holds a wake once a result is ready.</param>
    public static WatchBar Of(HeldNotice? held, bool rests, bool wakes, IEnumerable<ChildPending> pending)
    {
        if (held is not null) return new(held.Text, held);
        var counts = string.Join(" · ", pending.CountBy(item => item).Where(item => item.Key != ChildPending.None).OrderBy(item => item.Key).Select(item => item.Value + " " + item.Key switch
        {
            ChildPending.Working => "working", ChildPending.Blocked => "blocked", ChildPending.Ready => "ready", ChildPending.Quota => "at limit", _ => "awaiting collection"
        }));
        return !rests || counts.Length == 0 ? new() : new((wakes ? "Auto-wake on · " : "") + counts);
    }
}
