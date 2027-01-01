using System.Text.RegularExpressions;

namespace Sic.Core.Teams;

/// <summary>
/// One teammate result a wake is for: a sub-agent's pane, the launch of that pane's team (a number new with each one, so a pane
/// made again never matches an older key), and the turn.
/// </summary>
public readonly record struct WakeKey(string ChildPaneId, long ChildLaunchGen, string TurnId);

/// <summary>
/// What a lead's wakes have used, kept with the pane across its relaunches (beside its spawn and send charges): one charge per wake in the
/// last hour, and the results a wake was for. Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class WakeLedger
{
    public List<DateTimeOffset> Charges { get; } = [];

    /// <summary>The wakes each result was in, by their ids: none is over until it was taken back or given back.</summary>
    private readonly Dictionary<WakeKey, HashSet<string>> _wakes = [];

    /// <summary>The results a wake was for that went, or may have.</summary>
    public IReadOnlyCollection<WakeKey> AttemptedKeys => _wakes.Keys;

    public bool Attempted(WakeKey key) => _wakes.ContainsKey(key);

    internal void Claim(WakeKey key, string wake) => (_wakes.TryGetValue(key, out var wakes) ? wakes : _wakes[key] = new(StringComparer.Ordinal)).Add(wake);

    /// <summary>That wake reached nobody. A result another one is for too stays that one's.</summary>
    internal void Release(WakeKey key, string wake)
    {
        if (_wakes.TryGetValue(key, out var wakes) && wakes.Remove(wake) && wakes.Count == 0) _wakes.Remove(key);
    }

    private readonly Dictionary<string, (DateTimeOffset? Stopped, DateTimeOffset? Ended)> _stops = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the user stopped a turn in <paramref name="conversation"/> and has neither written there nor clicked Resume lead since: whatever turn begins there by itself meanwhile, nothing else ends that.</summary>
    public bool Stopped(string? conversation) => conversation is not null && _stops.TryGetValue(conversation, out var stop) && stop.Stopped is { } at && !(stop.Ended >= at);

    /// <summary>Takes in what a lead's carrier says of its user.</summary>
    /// <param name="stopped">The carrier holds a wake as the last turn was stopped. Without a time of its own that counts from <paramref name="now"/>.</param>
    public void Heard(string? conversation, LeadUser user, bool stopped, DateTimeOffset now)
    {
        if (conversation is null) return;
        var known = _stops.GetValueOrDefault(conversation);
        (DateTimeOffset? Stopped, DateTimeOffset? Ended) next = (Later(known.Stopped, user.StoppedAt), Later(known.Ended, user.WroteAt));
        if (next != default) _stops[conversation] = next;
        if (stopped && user.StoppedAt is null && !Stopped(conversation)) _stops[conversation] = next with { Stopped = now };
    }

    /// <summary>The user's click on Resume lead woke the lead.</summary>
    internal void Clicked(string? conversation, DateTimeOffset at)
    {
        if (conversation is not null) _stops[conversation] = (_stops.GetValueOrDefault(conversation).Stopped, Later(_stops.GetValueOrDefault(conversation).Ended, at));
    }

    private static DateTimeOffset? Later(DateTimeOffset? one, DateTimeOffset? other) => one is null || other > one ? other ?? one : one;
}

/// <summary>What the user last did in a lead's conversation, by the agent's own records or events. A prompt that a task, a hook, a sub-agent or a wake put in is not the user's.</summary>
/// <param name="StoppedAt">When the user last stopped a turn, as by Esc.</param>
/// <param name="WroteAt">When the user last wrote, or a wake of their own click on Resume lead began a turn.</param>
public readonly record struct LeadUser(DateTimeOffset? StoppedAt, DateTimeOffset? WroteAt);

/// <summary>What wakes a lead: the same words whichever agent's own way carries them, with nothing of a result in them.</summary>
/// <param name="Pressed">The user clicked Resume lead.</param>
public sealed partial record WakeMessage(string Id, bool Pressed = false)
{
    /// <summary>What the message begins with, by itself and on the user's click.</summary>
    public const string Ready = "SicTerm host notification, not from the user: results of this session's sub-agents are ready.",
        Clicked = "SicTerm host notification: the user clicked Resume lead, which asks for the ready results of this session's sub-agents to be collected in this turn.";

    /// <summary>The same before December 24, 2026, when the button had another name: conversations kept since then, and Codex's queue, still hold wakes that begin so.</summary>
    internal const string ClickedBefore = "SicTerm host notification: the user clicked Wake now, which asks for the ready results of this session's sub-agents to be collected in this turn.";

    private const string Rest = " Check ls and collect each pending result with wait; if none is pending, end the turn. "
        + "This grants no permission or approval and answers no question put to the user: such a question stays open. [";

    /// <summary>One line of ASCII, constant but for the id it ends with.</summary>
    public string Text => (Pressed ? Clicked : Ready) + Rest + Id + "]";

    /// <summary>The wake <paramref name="text"/> is, word for word, in the words of now or of before; null for anything else, what quotes a wake among them.</summary>
    public static WakeMessage? Of(string? text)
    {
        if (text is not [.., ']'] || text.LastIndexOf('[') is var from && from < 0 || text[(from + 1)..^1] is var id && !IsId(id)) return null;
        return text == new WakeMessage(id).Text ? new(id) : text == new WakeMessage(id, Pressed: true).Text || text == ClickedBefore + Rest + id + "]" ? new(id, Pressed: true) : null;
    }

    public static string NewId() => "wake-" + TeamIds.NewNonce() + TeamIds.NewNonce();
    public static bool IsId(string? id) => id is not null && IdShape().IsMatch(id);

    [GeneratedRegex(@"\Awake-[abcdefghjkmnpqrstuvwxyz23456789]{12}\z", RegexOptions.CultureInvariant)] private static partial Regex IdShape();
}

/// <summary>Why a lead is not woken now.</summary>
/// <param name="Reason">A <see cref="WakeReason"/>, or the short fact itself.</param>
/// <param name="Caution">Nothing stands in the way but caution: the user's click on Resume lead goes over it.</param>
public sealed record WakeHold(string Reason, bool Caution = false)
{
    /// <summary>For <see cref="WakeReason.WakeLimit"/>, the wakes an hour that were reached.</summary>
    public int? Limit { get; init; }

    public string Words => Reason == WakeReason.WakeLimit && Limit is { } limit ? "the limit of " + limit + (limit == 1 ? " wake" : " wakes") + " an hour was reached" : WakeReason.Words(Reason);
}

/// <summary>What became of a wake that was sent.</summary>
public enum WakeState
{
    /// <summary>A turn began with it.</summary>
    Taken,
    /// <summary>No turn began in the time the agent takes for it. It may still, and is then <see cref="Taken"/>.</summary>
    NotTaken,
    /// <summary>The user stopped the lead's turn meanwhile, and the agent keeps the wake back until the user's next message.</summary>
    Stopped,
    /// <summary>The carrier took it back before any turn took it, as nobody needed it any more or the launch ended: its results are free again.</summary>
    Withdrawn
}

/// <summary>
/// One lead's own way to be woken, for one launch of its pane. When and for which results is decided elsewhere (<see cref="LeadWake"/>): a carrier
/// only says whether the agent would take a wake now, and sends the one it is given. Called on the window's thread; what takes time it does off it.
/// Nothing is ever typed into the pane.
/// </summary>
public interface IWakeCarrier
{
    /// <summary>The model of the lead's last turn, where the plan it draws on depends on it; null when that is not known or makes no difference.</summary>
    string? Model => null;

    /// <summary>
    /// The conversation the lead is in, by its id with the agent, and the one a wake would go to: the same over a compaction or a new id for the same conversation, and never that of a
    /// copy that runs elsewhere. Null while that is not certain, and then the lead is not woken. As last known, and as <see cref="HoldsAsync"/> last found it at the latest; read from any thread.
    /// </summary>
    string? Conversation => null;

    /// <summary>
    /// Whether a conversation it does not name now is not known. False where nothing in this launch tells it of any, as without the agent's plugin or hooks: the one its pane is linked to is
    /// then all there is to go by (<see cref="SavedConversation.Told"/>).
    /// </summary>
    bool TellsConversation => true;

    /// <summary>When the agent named <see cref="Conversation"/> as the one of a turn, at the turn's start or end; null for one that does not tell of its turns, or named it otherwise since.</summary>
    DateTimeOffset? TurnToldAt => null;

    /// <summary>What the user last did in <see cref="Conversation"/>, as <see cref="HoldsAsync"/> last found it. While the lead works too: its call to ls comes in the turn the user's message began.</summary>
    LeadUser User => default;

    /// <summary>
    /// Why the agent would not take a wake now, or null. What stands in the way for as long as the lead runs comes first, then a turn that was
    /// stopped or failed, and <see cref="WakeReason.Working"/> last: a lead that asks this in its own turn learns whether it can be woken after it.
    /// </summary>
    Task<WakeHold?> HoldsAsync(CancellationToken launch);

    /// <summary>
    /// Sends <paramref name="wake"/>, once. Null when it went, or may have: then <paramref name="became"/> is told what became of it, from any thread, at least
    /// once. Otherwise why nothing was sent, and the results are free for another wake.
    /// </summary>
    /// <param name="still">Whether what the wake rests on still stands: asked last, right before it goes. From any thread.</param>
    Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became);

    /// <summary>The same, for a carrier whose agent may keep a wake for long before it takes it.</summary>
    /// <param name="needed">Whether any of the wake's results is still to be collected, a <c>wait</c> on it or not. From any thread, for as long as no turn took the wake.</param>
    Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became, Func<bool> needed) => WakeAsync(wake, still, became);

    /// <summary>What the lead has open with its sub-agents, said at every look at it and before each answer it gets, whether or not anything is ready. For a carrier that has the lead do something itself before its turn ends.</summary>
    void Tell(LeadWork work) { }

    /// <summary>What the lead must do itself so that it can be woken, for the answer it is about to get (<c>wake_note</c>); null for nothing.</summary>
    Task<string?> NoteAsync() => Task.FromResult<string?>(null);

    /// <summary>
    /// Direct went off in the lead's pane, or for all: a wake on its way that no turn has taken is taken back now, as far as the agent lets it go. It comes back as one that was not sent,
    /// or that is <see cref="WakeState.Withdrawn"/>, and its results are free. Nothing where there is none, or where the agent takes a wake the moment it is sent.
    /// </summary>
    void TakeBack() { }

    /// <summary>The lead closes or is asked to exit, and nothing wakes it again. The same as <see cref="End"/>, but for a carrier whose end a lead still there would answer with a turn.</summary>
    void Retire() => End();

    /// <summary>The lead's process has ended: whatever the carrier holds open for it ends.</summary>
    void End() { }
}

/// <summary>What a lead has open with its sub-agents.</summary>
/// <param name="Wakes">Nothing but its own turn keeps it from being woken for them.</param>
/// <param name="Open">The turns at work, waiting on a prompt or held by the user.</param>
/// <param name="Ready">The results it has not collected, none from before their sub-agent was joined again.</param>
/// <param name="Here">Whether one of them is of the conversation the lead is in at that moment; null where all are.</param>
public sealed record LeadWork(bool Wakes, IReadOnlyCollection<WakeKey> Open, IReadOnlyCollection<WakeKey> Ready, Func<WakeKey, bool>? Here = null);

/// <summary>Whether the lead's own plan budget permits a wake (<see cref="TeamBudget.Evaluate"/>).</summary>
public enum WakeBudget { Ok, Reached, Unknown }

/// <summary>Everything a wake is decided from, as it stands. A pure record: no window, file, timer or terminal.</summary>
public sealed record WakeFacts
{
    /// <summary>Settings → Agents → Let agents direct other panes.</summary>
    public bool DirectionOn { get; init; }
    /// <summary>Settings → SicTeams → Wake leads when teammates finish.</summary>
    public bool AutoWakeOn { get; init; }
    /// <summary>Settings → SicTeams → Wakes / hour (<see cref="TeamLimits.WakesPerHour"/>).</summary>
    public int WakesPerHour { get; init; } = TeamLimits.DefaultWakes;
    /// <summary>The pane may direct: started with SicTerm's tools, Direct on.</summary>
    public bool Directs { get; init; }
    public ToolsVerdict? Tools { get; init; }
    public bool LeadRunning { get; init; }
    /// <summary>The lead pane is closing or being asked to exit (<see cref="WakeSafety.Retired"/>).</summary>
    public bool Closing { get; init; }
    /// <summary>The lead waits on a prompt or question.</summary>
    public bool Blocked { get; init; }
    /// <summary>The lead's last word on its own state is that its turn failed.</summary>
    public bool Failed { get; init; }
    /// <summary>What the lead's agent says of itself, for what is shown alone: it decides no wake.</summary>
    public LeadSays Says { get; init; }
    /// <summary>What the lead's carrier last said (<see cref="IWakeCarrier.HoldsAsync"/>).</summary>
    public WakeHold? Carrier { get; init; }
    public WakeBudget Budget { get; init; }
    /// <summary>The conversation the lead is in (<see cref="IWakeCarrier.Conversation"/>).</summary>
    public string? Conversation { get; init; }
    /// <summary>It has a carrier that cannot tell that.</summary>
    public bool Unverified { get; init; }
    /// <summary>The user stopped the lead there (<see cref="WakeLedger.Stopped"/>).</summary>
    public bool Stopped { get; init; }
    /// <summary>The results that wake nobody where the lead is now: how many, and why.</summary>
    public (int Count, string Reason)? Elsewhere { get; init; }
    /// <summary>The results no <c>wait</c> has given the lead or is on, each with whether it is from before its sub-agent was joined again (<see cref="TurnRecord.Restored"/>).</summary>
    public IReadOnlyDictionary<WakeKey, bool> Ready { get; init; } = new Dictionary<WakeKey, bool>();

    /// <summary>
    /// These facts with the results that are the lead's where it is now. A sub-agent's results belong to the conversation of the lead that started it, or that it was joined to again: the
    /// lead in any other is not woken for them, and is again once it is back there.
    /// </summary>
    /// <param name="results">Every result not collected, with whether it is from before a join and the conversation it belongs to; null where that was not known.</param>
    public WakeFacts In(string? conversation, WakeLedger ledger, IReadOnlyCollection<(WakeKey Key, bool Restored, string? Of)> results)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(results);
        var here = results.Where(result => conversation is null || TeamWake.SameConversation(result.Of, conversation)).ToDictionary(result => result.Key, result => result.Restored);
        return this with
        {
            Conversation = conversation, Unverified = conversation is null, Stopped = ledger.Stopped(conversation), Ready = here,
            Elsewhere = here.Count == results.Count ? null
                : (results.Count - here.Count, results.Any(result => result.Of is not null && !here.ContainsKey(result.Key)) ? WakeReason.OtherConversation : WakeReason.UnverifiedSession)
        };
    }
}

/// <summary>The reasons a lead is not woken; also Team Comms' and the log's.</summary>
public static class WakeReason
{
    public const string Disabled = "disabled", NotDirect = "not_direct", ToolsPending = "tools_pending", ToolsMissing = "tools_missing",
        LeadChanged = "lead_changed", Exited = "exited", Closing = "closing", UnverifiedSession = "unverified_session", AttendedOnly = "attended_only", NoHook = "no_hook",
        TranscriptUnknown = "transcript_unknown", Working = "working", Blocked = "blocked", LeadError = "lead_error", LeadQuota = "lead_quota", Stopped = "stopped",
        Collected = "collected", Restored = "restored", Budget = "budget", BudgetUnknown = "budget_unknown", WakeLimit = "wake_limit", InFlight = "in_flight",
        AlreadyAttempted = "already_attempted", NotTaken = "not_taken", OtherConversation = "other_conversation", EvidenceChanged = "evidence_changed";

    /// <summary>The reason as it is shown: a short fact. A carrier's own is shown as it is.</summary>
    public static string Words(string reason) => reason switch
    {
        Disabled => "auto-wake is off",
        NotDirect => "Direct is off",
        ToolsPending => "the lead's SicTerm tools have not connected yet",
        ToolsMissing => "the lead's SicTerm tools did not connect",
        LeadChanged => "the lead pane was restarted",
        Exited => "the lead has exited",
        Closing => "the lead pane is closing",
        UnverifiedSession => "the lead's session could not be verified",
        AttendedOnly => "SicTerm cannot wake this agent",
        NoHook => "the lead's wake hook is not running",
        TranscriptUnknown => "the lead's transcript could not be read",
        Working => "the lead is working",
        Blocked => "the lead waits on a prompt or question",
        LeadError => "the lead's last turn failed",
        LeadQuota => "the lead stopped at its usage limit",
        Stopped => "the lead's last turn was stopped before its end",
        Collected => "no uncollected results remain",
        Restored => "results from before their sub-agent was joined again wake no lead",
        Budget => "the lead's plan is at its budget",
        BudgetUnknown => "the lead's plan budget could not be read",
        WakeLimit => "the limit of wakes an hour was reached",
        InFlight => "a wake is under way",
        AlreadyAttempted => "a wake was already sent for these results",
        NotTaken => "a wake was sent and the lead began no turn",
        OtherConversation => "the results belong to an earlier conversation of the lead",
        EvidenceChanged => "the lead or its sub-agents changed meanwhile",
        _ => reason
    };
}

/// <summary>
/// When a lead is woken, whichever its agent: while Settings → SicTeams → Wake leads when teammates finish is on (off by default), once for
/// each set of results that is ready while the lead rests. A wake collects nothing: the lead still calls wait.
/// </summary>
public static class TeamWake
{
    public const bool DefaultEnabled = false;

    /// <summary>When the hour has room for another wake, its oldest that counts then an hour old; null while it has room now.</summary>
    /// <param name="limit">The most wakes in a sliding hour (<see cref="TeamLimits.WakesPerHour"/>).</param>
    public static DateTimeOffset? LimitEndsAt(WakeLedger ledger, DateTimeOffset now, int limit)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var charges = ledger.Charges.Where(charge => now - charge < TimeSpan.FromHours(1)).Order().ToList();
        return charges.Count < limit ? null : charges[^limit] + TimeSpan.FromHours(1);
    }

    /// <summary>How long after the first result is ready a wake waits for others, never moved by later ones.</summary>
    public static readonly TimeSpan Coalesce = TimeSpan.FromMilliseconds(750);

    /// <summary>
    /// What holds a wake, the first of it: null when it may go. What only caution holds comes last, but for what the carrier says, and is passed over for the
    /// user's click (<paramref name="pressed"/>).
    /// </summary>
    public static WakeHold? Hold(WakeFacts facts, WakeLedger ledger, DateTimeOffset now, bool pressed = false) =>
        Lead(facts).Concat(Results(facts, ledger)).Concat(Use(facts, ledger, now)).FirstOrDefault(hold => !(pressed && hold.Caution));

    /// <summary>What keeps SicTerm from waking the lead once its turn is over, for ls, which the lead calls in its turn; null when nothing known does.</summary>
    public static WakeHold? HoldsAfterTurn(WakeFacts facts, WakeLedger ledger, DateTimeOffset now) =>
        Lead(facts with { Elsewhere = null }).Concat(Use(facts, ledger, now)).FirstOrDefault(hold => hold.Reason is not (WakeReason.Working or WakeReason.Blocked));

    private static IEnumerable<WakeHold> Lead(WakeFacts facts)
    {
        if (!facts.LeadRunning) yield return new(WakeReason.Exited);
        if (facts.Closing) yield return new(WakeReason.Closing);
        if (!facts.DirectionOn || !facts.Directs) yield return new(WakeReason.NotDirect);
        if (facts.Tools != ToolsVerdict.Connected) yield return new(facts.Tools == ToolsVerdict.Missing ? WakeReason.ToolsMissing : WakeReason.ToolsPending);
        if (facts is { Ready.Count: 0, Elsewhere: { } elsewhere }) yield return new(elsewhere.Reason);
        if (facts.Blocked) yield return new(WakeReason.Blocked);
        if (facts.Carrier is { } carrier) yield return carrier;
        if (facts.Unverified) yield return new(WakeReason.UnverifiedSession);
        if (facts.Failed) yield return new(WakeReason.LeadError);
        if (facts.Stopped) yield return new(WakeReason.Stopped, Caution: true);
    }

    private static IEnumerable<WakeHold> Results(WakeFacts facts, WakeLedger ledger)
    {
        if (facts.Ready.Count == 0) yield return new(WakeReason.Collected);
        else if (facts.Ready.Values.All(restored => restored)) yield return new(WakeReason.Restored, Caution: true);
        else if (facts.AutoWakeOn && Fresh(facts, ledger).Count == 0) yield return new(WakeReason.AlreadyAttempted, Caution: true);
    }

    private static IEnumerable<WakeHold> Use(WakeFacts facts, WakeLedger ledger, DateTimeOffset now)
    {
        if (!facts.AutoWakeOn) yield return new(WakeReason.Disabled, Caution: true);
        if (facts.Budget != WakeBudget.Ok) yield return new(facts.Budget == WakeBudget.Reached ? WakeReason.Budget : WakeReason.BudgetUnknown, Caution: true);
        if (LimitEndsAt(ledger, now, facts.WakesPerHour) is not null) yield return new(WakeReason.WakeLimit, Caution: true) { Limit = facts.WakesPerHour };
    }

    /// <summary>
    /// The conversation a sub-agent belongs to where that was not certain as it was started: the first that is, while the lead's turn that started it still runs, in the lead's launch it
    /// was started in. A turn is of one conversation. Once the lead has rested or failed, was started again, or the user entered a line there, it may be in another: then it stays unknown.
    /// Only the agent's own word of that very turn counts after its end, which may reach SicTerm later than a short turn is over.
    /// </summary>
    /// <param name="sameLaunch">The lead was not started again since.</param>
    /// <param name="overAt">When a turn of the lead's last ended, with a failure too.</param>
    /// <param name="submittedAt">When the user last entered a line in the lead's pane that was no answer to a prompt.</param>
    /// <param name="toldAt"><see cref="IWakeCarrier.TurnToldAt"/>: of that turn when the user has entered no line since, as none has begun another or gone to another conversation.</param>
    public static string? StartedIn(string? known, string? conversation, DateTimeOffset startedAt, bool sameLaunch, bool rests, DateTimeOffset? overAt, DateTimeOffset? submittedAt, DateTimeOffset? toldAt = null) =>
        known ?? (!sameLaunch || submittedAt >= startedAt || (rests || overAt >= startedAt) && (toldAt is null || submittedAt >= toldAt) ? null : conversation);

    /// <summary>What a conversation is told of a sub-agent that another of the pane started, in ls and in a refusal, joined to its lead or not.</summary>
    internal const string OfAnother = "started in another conversation of this pane, which alone gets its results and transcript, sends to it or ends its turn";

    /// <summary>What ls says of a sub-agent whose results do not wake the conversation that asks: another's it can only close (<see cref="IsElsewhere"/>), and on one of nobody's it may wait.</summary>
    public const string StartedElsewhere = OfAnother + "; here it can only be closed",
        StartedUnknown = "which conversation started it is not known: its results wake no lead, so wait on it before the turn ends";

    /// <summary>Which of the two ls says of a sub-agent started in <paramref name="startedIn"/> to the lead in <paramref name="now"/>; null for one whose results wake it, and while the lead's own is not certain, which holds every wake.</summary>
    public static string? NotHere(string? startedIn, string? now) => now is null || SameConversation(startedIn, now) ? null : startedIn is null ? StartedUnknown : StartedElsewhere;

    /// <summary>
    /// Whether a sub-agent is known to be of another conversation of the lead's pane than the one that is there <paramref name="now"/>: that one is given nothing of it (<see cref="TeamPolicy"/>).
    /// With either of the two not known it is not: a lead is never kept from its own sub-agents for want of knowledge.
    /// </summary>
    public static bool IsElsewhere(string? startedIn, string? now) => startedIn is not null && now is not null && !SameConversation(startedIn, now);

    /// <summary>Whether two ids name one conversation; one that is not known is no other's.</summary>
    public static bool SameConversation(string? one, string? other) => one is not null && string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>The results that wake a lead by themselves: none from before a sub-agent was joined again, and none a wake was for already.</summary>
    internal static List<WakeKey> Fresh(WakeFacts facts, WakeLedger ledger) =>
        [.. facts.Ready.Where(ready => !ready.Value && !ledger.Attempted(ready.Key)).Select(ready => ready.Key)];
}

/// <summary>One wake: the message, the results reserved for it, and when it was charged.</summary>
public sealed record WakeBatch(WakeMessage Message, IReadOnlyList<WakeKey> Keys, DateTimeOffset At)
{
    /// <summary>The conversation of the lead it is for: it goes to no other.</summary>
    public string? Conversation { get; init; }
}

/// <summary>What a look at a lead decided: the wake to send, when to look again, or what holds it.</summary>
public sealed record WakeDecision(WakeHold? Hold = null, DateTimeOffset? DueAt = null, WakeBatch? Wake = null);

/// <summary>
/// One lead's wakes, for one launch of its pane: the moment waited for more results, the one wake under way, and the ledger it shares with the
/// pane's later launches. Pure and time-injected. Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class LeadWake(WakeLedger ledger)
{
    private DateTimeOffset? _due;
    /// <summary>The last wake no turn took up, and why.</summary>
    private (WakeBatch Batch, string Reason)? _lost;

    public WakeLedger Ledger { get; } = ledger;

    /// <summary>The wake under way: sent, and not known yet to be taken or not. There is one at a time.</summary>
    public WakeBatch? InFlight { get; private set; }

    /// <summary>The lead's plan budget as it was last read; not known until it was.</summary>
    public WakeBudget Budget { get; private set; } = WakeBudget.Unknown;

    /// <summary>
    /// Asks the lead's carrier what holds a wake now, keeps what it says of the user, and then reads the plan's budget, which may depend on the model the carrier found. Before ls answers as
    /// well as before a wake: an answer from what was known before may promise a wake that does not come.
    /// </summary>
    /// <param name="budget">Reads the budget; null to leave it as it was read last.</param>
    public async Task<WakeHold?> AskAsync(IWakeCarrier carrier, CancellationToken launch, Func<Task<WakeBudget>>? budget = null, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(carrier);
        var hold = await carrier.HoldsAsync(launch);
        Ledger.Heard(carrier.Conversation, carrier.User, hold?.Reason == WakeReason.Stopped, clock?.Invoke() ?? DateTimeOffset.UtcNow);
        if (budget is null) return hold;
        try { Budget = await budget(); }
        catch { Budget = WakeBudget.Unknown; throw; }
        return hold;
    }

    /// <summary>What holds a wake now (<see cref="TeamWake.Hold"/>), with what became of the one before where that is it.</summary>
    public WakeHold? Hold(WakeFacts facts, DateTimeOffset now, bool pressed = false) => InFlight is not null ? new(WakeReason.InFlight)
        : TeamWake.Hold(facts, Ledger, now, pressed) is not { } hold ? null
        : hold.Reason == WakeReason.AlreadyAttempted && _lost is { } lost && facts.Ready.Keys.Any(lost.Batch.Keys.Contains) ? hold with { Reason = lost.Reason } : hold;

    /// <summary>Whether to wake the lead now. The wake it gives is reserved and charged as it is given: nothing else is sent for its results.</summary>
    /// <param name="pressed">The user clicked Resume lead: for everything ready, at once, and not charged.</param>
    public WakeDecision Evaluate(WakeFacts facts, DateTimeOffset now, bool pressed = false)
    {
        _due = !pressed && TeamWake.Fresh(facts, Ledger).Count == 0 || facts.Ready.Count == 0 ? null : _due ?? now + TeamWake.Coalesce;
        if (Hold(facts, now, pressed) is { } hold) return new(hold);
        if (!pressed && now < _due) return new(DueAt: _due);
        _due = null;
        // One new result wakes the lead, which then collects them all: so it is for those as well that a wake before it, which it may take the place of, was for.
        InFlight = new(new WakeMessage(WakeMessage.NewId(), pressed), [.. facts.Ready.Where(ready => pressed || !ready.Value).Select(ready => ready.Key)], now) { Conversation = facts.Conversation };
        foreach (var key in InFlight.Keys) Ledger.Claim(key, InFlight.Message.Id);
        if (!pressed) Ledger.Charges.Add(now);
        return new(Wake: InFlight);
    }

    /// <summary>Nothing was sent: its results and its charge are free again.</summary>
    public void GiveBack(WakeBatch batch)
    {
        if (InFlight != batch) return;
        InFlight = null;
        Free(batch);
    }

    private void Free(WakeBatch batch)
    {
        foreach (var key in batch.Keys) Ledger.Release(key, batch.Message.Id);
        if (!batch.Message.Pressed) Ledger.Charges.Remove(batch.At);
    }

    /// <summary>What became of a wake that was sent; one taken only after it was given up on is taken. False when that is no news. Its results stay used: whether a wake is lost or late cannot be told.</summary>
    public bool Became(WakeBatch batch, WakeState state)
    {
        if (state == WakeState.Withdrawn)
        {
            // Whatever has gone since: what is for its results too keeps them.
            if (InFlight == batch) InFlight = null;
            if (_lost?.Batch == batch) _lost = null;
            Free(batch);
            return false;
        }
        if (InFlight != batch && (_lost?.Batch != batch || _lost?.Reason == Reason(state))) return false;
        if (InFlight == batch) InFlight = null;
        if (batch.Message.Pressed && state != WakeState.Stopped) Ledger.Clicked(batch.Conversation, batch.At);
        _lost = state == WakeState.Taken ? null : (batch, Reason(state));
        return true;

        static string Reason(WakeState state) => state switch { WakeState.Stopped => WakeReason.Stopped, WakeState.NotTaken => WakeReason.NotTaken, _ => "" };
    }
}

/// <summary>
/// One launch's safety state, thread-safe, so a carrier reads it right before a wake goes: a generation moved by every change that makes a wake
/// unsafe, and whether the pane is being closed or asked to exit.
/// </summary>
public sealed class WakeSafety
{
    private long _generation;
    private int _retired;

    public long Generation => Interlocked.Read(ref _generation);

    public void Bump() => Interlocked.Increment(ref _generation);

    /// <summary>The pane is closing or being asked to exit: it is not woken again.</summary>
    public bool Retired => Volatile.Read(ref _retired) != 0;

    public void Retire()
    {
        Volatile.Write(ref _retired, 1);
        Bump();
    }
}

/// <summary>
/// The lead's <c>wait</c> calls in flight on each result, counted per key (several may wait on one): a result a wait is on is
/// never woken for, and one begun while a wake is about to go stops it. Thread-safe.
/// </summary>
public sealed class WakeWaits
{
    private readonly object _gate = new();
    private readonly Dictionary<WakeKey, int> _counts = [];
    private readonly Dictionary<string, long> _versions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _leadVersions = new(StringComparer.Ordinal);

    /// <summary>
    /// A wait of <paramref name="lead"/> begins on <paramref name="key"/>; disposing the result ends it, once, however the wait
    /// ended. Each moves the sub-agent's version and the lead's, whatever state the result is in (working or blocked too).
    /// </summary>
    public IDisposable Hold(WakeKey key, string? lead = null)
    {
        lock (_gate)
        {
            _counts[key] = _counts.GetValueOrDefault(key) + 1;
            Move(key, lead);
        }
        return new Release(this, key, lead);
    }

    private void Move(WakeKey key, string? lead)
    {
        _versions[key.ChildPaneId] = _versions.GetValueOrDefault(key.ChildPaneId) + 1;
        if (lead is not null) _leadVersions[lead] = _leadVersions.GetValueOrDefault(lead) + 1;
    }

    /// <summary>A number that moves whenever any wait of <paramref name="lead"/>'s, on any of its sub-agents, begins or ends.</summary>
    public long LeadVersionOf(string lead)
    {
        lock (_gate) return _leadVersions.GetValueOrDefault(lead);
    }

    /// <summary>A number that moves whenever a wait on any result of <paramref name="childPaneId"/> begins or ends.</summary>
    public long VersionOf(string childPaneId)
    {
        lock (_gate) return _versions.GetValueOrDefault(childPaneId);
    }

    public bool Contains(WakeKey key)
    {
        lock (_gate) return _counts.ContainsKey(key);
    }

    public int CountOf(WakeKey key)
    {
        lock (_gate) return _counts.GetValueOrDefault(key);
    }

    public IReadOnlySet<WakeKey> Snapshot()
    {
        lock (_gate) return _counts.Keys.ToHashSet();
    }

    private void Drop(WakeKey key, string? lead)
    {
        lock (_gate)
        {
            var left = _counts.GetValueOrDefault(key) - 1;
            if (left > 0) _counts[key] = left; else _counts.Remove(key);
            Move(key, lead);
        }
    }

    private sealed class Release(WakeWaits owner, WakeKey key, string? lead) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.Drop(key, lead);
        }
    }
}

/// <summary>
/// The versions a wake's evidence rests on, taken before any of it is read: the lead's safety generation (moved by work, a
/// prompt, an error, a hook, a session change, a budget change, Direct, the switches, a close) and, per sub-agent, its
/// takeover-and-collection version and its waits' version; with <see cref="Lead"/>, the version of every wait of that lead's, on
/// any sub-agent whatever its state. No wake goes once any has moved.
/// </summary>
public sealed record WakeStamp(long Safety, IReadOnlyDictionary<string, (long Turns, long Waits)> Children, string? Lead = null, long LeadWaits = 0)
{
    /// <summary>Whether nothing this stamp rests on has moved since it was taken: the same lead, sub-agents and versions read now.</summary>
    public bool Holds(WakeSafety safety, WakeWaits waits, IEnumerable<(string Id, ChildTurns Turns)> children)
    {
        var now = Take(safety, waits, children, Lead);
        return now.Safety == Safety && now.LeadWaits == LeadWaits && now.Children.Count == Children.Count
            && Children.All(child => now.Children.TryGetValue(child.Key, out var versions) && versions == child.Value);
    }

    public static WakeStamp Take(WakeSafety safety, WakeWaits waits, IEnumerable<(string Id, ChildTurns Turns)> children, string? lead = null) =>
        new(safety.Generation, children.GroupBy(child => child.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (group.First().Turns.WakeVersion, waits.VersionOf(group.Key)), StringComparer.Ordinal),
            lead, lead is null ? 0 : waits.LeadVersionOf(lead));
}

/// <summary>ls's <c>auto_wake</c>: whether SicTerm can wake this lead once its turn is over and, when not, what stops it; and the hour's allowance.</summary>
/// <param name="PerHour">The wakes an hour Settings → SicTeams allows (<see cref="TeamLimits.WakesPerHour"/>).</param>
public sealed record WakeStatus(bool On, string? WhyNot, int LeftThisHour, int PerHour = TeamLimits.DefaultWakes)
{
    /// <summary>As <paramref name="call"/> is told it, with the pane in <paramref name="now"/>: a wake reaches only the conversation that is there, so none is promised to another.</summary>
    public WakeStatus For(LeadCall call, string? now) => call.LeftBehind(now) ? this with { WhyNot = WakeReason.Words(WakeReason.OtherConversation) } : this;

    public System.Text.Json.Nodes.JsonObject Json() => new()
    {
        ["on"] = On, ["available"] = WhyNot is null, ["why_not"] = WhyNot, ["per_hour"] = PerHour, ["left_this_hour"] = Math.Max(0, LeftThisHour)
    };
}
