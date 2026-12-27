using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Sic.Core.Limits;

namespace Sic.Core.Teams;

/// <summary>Which rules a pane's agent was last given, by their version, and in which conversation; saved with the pane (<see cref="State.SavedPane.Rules"/>).</summary>
/// <param name="Compactions">How many compactions were noticed (<see cref="RulesDelivery.Compactions"/>); not written while none was.</param>
/// <param name="CompactedIn">The conversation they are of, whichever one the rules were given in.</param>
public sealed record SavedRules(string Version, string? Session = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Compactions = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CompactedIn = null);

/// <summary>Why an agent may no longer have the rules as they are now.</summary>
public enum RulesDue
{
    /// <summary>It has them, as far as SicTerm can tell.</summary>
    None,
    /// <summary>It was given none in this conversation, or SicTerm does not know of it.</summary>
    NotGiven,
    /// <summary>They changed in Settings since.</summary>
    Changed,
    /// <summary>Its conversation was compacted since, so they may be gone from it.</summary>
    Compacted
}

/// <summary>
/// Whether an agent still has the rules it was given: a lead's, which only <c>ls</c> gives whole, and the user's instructions in a
/// sub-agent's brief. SicTerm is told of no compaction by most agents, so it goes by the context readings it has for the pane's
/// header, alike for all: the tokens in use fall by a third or more only when a conversation is compacted. Without readings
/// (usage limits not shown, an agent that reports none) a compaction is not seen. So ls leaves the rules out only where one would have been
/// (<see cref="TryLeaveOut"/>), and gives them whole wherever that is not certain. Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class RulesDelivery(SavedRules? saved = null)
{
    /// <summary>What is left of the most tokens in use, at most, after a compaction. An agent that only drops old tool output stays above it, as a rule.</summary>
    public const double LeftAfterCompaction = 2.0 / 3;

    /// <summary>
    /// A fall of this many tokens, or of this many points of the share, whichever shows, is no compaction, but may be old tool output an agent dropped, and ls's
    /// rules are tool output of about this size: ls gives them again. A point is what rounding makes of nothing.
    /// </summary>
    public const double DroppedTokens = 3_000, DroppedPercent = 2;

    /// <summary>How old the agent's own word of what is in use may be, for ls to go by it. A compaction since would not show in it, should its reporting have stopped.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    /// <summary>From this many compactions on the lead's header says so (<see cref="HeaderNote"/>).</summary>
    public const int ManyCompactions = 3;

    /// <summary>A reading: tokens, or the share of the window from an agent that reports only that. The two are never compared.</summary>
    /// <param name="At">When the agent said so (<see cref="ContextReading.UsedAt"/>); null when that is not known.</param>
    private sealed record Level(string Session, long? Tokens, double? Percent, DateTimeOffset? At)
    {
        public double Used => Tokens ?? Percent ?? 0;
        public bool IsLike(Level other) => Tokens is null == other.Tokens is null && Same(Session, other.Session);
        /// <summary>Whether this is far enough below <paramref name="most"/> for tool output to be gone, by either measure both have.</summary>
        public bool DroppedFrom(Level most) => most.Tokens - Tokens >= DroppedTokens || most.Percent - Percent >= DroppedPercent;
    }

    /// <summary>The most in use since the rules were given, and the newest reading.</summary>
    private Level? _most, _last;
    private bool _compacted;
    /// <summary>The newest reading had what is in use, and when that was.</summary>
    private bool _live;
    /// <summary>The rules given were written out in this run of SicTerm, to a conversation that was certain, and the readings are unbroken since (<see cref="Break"/>).</summary>
    private bool _kept;
    /// <summary>How often the readings were broken: rules offered before the last time are given, but not known to be still there.</summary>
    private long _breaks;
    /// <summary>When ls last answered with the rules, or without them. What was in use before says nothing of what became of them since.</summary>
    private DateTimeOffset _toldAt = DateTimeOffset.MinValue;
    /// <summary>The conversation <see cref="Compactions"/> is of: that of the readings, whichever one the rules were given in.</summary>
    private string? _countedIn = saved?.CompactedIn;

    /// <summary>Rules in an answer of ls that is not known to be written out yet.</summary>
    /// <param name="Caller">The conversation that called; null when that was not certain.</param>
    /// <param name="Linked">The one the pane was linked to then.</param>
    /// <param name="Seen">There was a reading of that conversation not long before, to compare the next with: without one a compaction before that next one would not show.</param>
    private sealed record Offered(string Id, string Version, string? Caller, string? Linked, string? Profiles, bool Seen, long Breaks);
    private Offered? _offered;
    /// <summary>The version of the profiles ls listed with the rules given.</summary>
    private string? _profiles;

    /// <summary>How many compactions of the conversation the readings are of were noticed. Not exact: one between two readings may be missed, and going back in a conversation looks the same.</summary>
    public int Compactions { get; private set; } = saved is { CompactedIn: not null } ? Math.Max(0, saved.Compactions) : 0;

    /// <summary>What to save with the pane; null while nothing was given.</summary>
    public SavedRules? Saved { get; private set; } = saved;

    /// <summary>A text's version: the same for the same words, and no part of them.</summary>
    public static string VersionOf(string? text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? "")))[..12].ToLowerInvariant();

    /// <summary>The agent was given the rules of <paramref name="version"/> in the conversation <paramref name="session"/> (null while it is not known).</summary>
    public void Given(string version, string? session)
    {
        Saved = Counted(new(version, session));
        // What is in use now, so a compaction before the next reading shows in that one.
        _most = _last;
        _compacted = _kept = false;
        _offered = null;
    }

    /// <summary>
    /// An answer of ls has the rules, and counts as having given them once it was written out (<see cref="Accept"/>): one that never arrived is no reason to leave
    /// them out of the next, whatever was given before: the agent may have asked again because that is gone. The id its receipt goes by; a later answer's takes its place.
    /// </summary>
    /// <param name="caller">The conversation that calls; null while that is not certain, and then no later ls leaves them out for this answer.</param>
    /// <param name="profiles">The version of the profiles it lists.</param>
    /// <param name="linked">The conversation the pane is linked to, which the <c>rules_note</c> goes by where the caller's is not certain.</param>
    public string Offer(string version, string? caller, DateTimeOffset now, string? profiles = null, string? linked = null)
    {
        _offered = new(TeamIds.NewToken(), version, caller, linked, profiles, _live && Same(_last?.Session, caller) && IsFresh(now), _breaks);
        _kept = false;
        _toldAt = now;
        return _offered.Id;
    }

    /// <summary>The answer of <paramref name="id"/> was written out: its rules are given. False, and nothing changes, for any but the last one offered, and for one a compaction came after.</summary>
    public bool Accept(string id)
    {
        if (_offered is not { } offered || offered.Id != id) return false;
        Given(offered.Version, offered.Caller ?? offered.Linked);
        _profiles = offered.Profiles;
        // What became of them in a break since is not known, however late the receipt.
        _kept = offered.Seen && offered.Breaks == _breaks;
        return true;
    }

    /// <summary>
    /// Whether ls leaves the rules of <paramref name="version"/> out of the answer it gives now, since the agent has them: it was given them in this very conversation and this
    /// run of SicTerm, they and the profiles are as they were, and the readings since then, of which the agent gave one after the last ls and not long ago, show that
    /// nothing was dropped. False wherever any of that is not known.
    /// </summary>
    /// <param name="caller">The conversation that calls; null while that is not certain.</param>
    public bool TryLeaveOut(string version, string? caller, DateTimeOffset now, string? profiles = null)
    {
        if (!_kept || caller is null || !Same(_last?.Session, caller) || _profiles != profiles || WantsNewer(now) || !_live || Due(version, caller) != RulesDue.None) return false;
        _toldAt = now;
        return true;
    }

    /// <summary>Whether there are readings, but the newest is too old to go by, or from before the last ls: the one of the response that calls may be on its way.</summary>
    public bool WantsNewer(DateTimeOffset now) => _live && !(IsFresh(now) && _last!.At > _toldAt);

    /// <summary>How long ls waits for the newest reading in all, and between two looks for it.</summary>
    public static readonly TimeSpan MostWait = TimeSpan.FromSeconds(1), BetweenLooks = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Has <paramref name="look"/> read the context window until <paramref name="wanting"/> says there is nothing newer to wait for. False when <see cref="MostWait"/> was over first,
    /// however long one look takes: then what there is may be from before a compaction, and the rules are given.
    /// </summary>
    /// <param name="look">Reads it once. One still at it when the time is over is left to end by itself.</param>
    /// <exception cref="OperationCanceledException">The call was cancelled.</exception>
    public static async Task<bool> SeeNowAsync(Func<CancellationToken, Task> look, Func<bool> wanting, TimeProvider time, CancellationToken cancellationToken)
    {
        using var late = new CancellationTokenSource(MostWait, time);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, late.Token);
        try
        {
            while (true)
            {
                // Where the caller is, in the app the UI thread.
                await look(over.Token).WaitAsync(over.Token);
                if (!wanting()) return true;
                await Task.Delay(BetweenLooks, time, over.Token);
                if (!wanting()) return true;
            }
        }
        catch (OperationCanceledException) when (over.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>Whether the agent gave the newest reading not long before <paramref name="now"/>. One dated after it is by another clock, and says nothing.</summary>
    private bool IsFresh(DateTimeOffset now) => _last?.At is { } at && at <= now && now - at <= Fresh;

    private static bool Same(string? one, string? other) => one is not null && string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>A reading of the pane's context window came in.</summary>
    public void Read(ContextReading? reading)
    {
        // Whose they are is known without any use too, as from the first word of a new conversation.
        if (reading?.SessionId is { Length: > 0 } session && !Same(_countedIn, session))
        {
            _countedIn = session;
            Count(0);
        }
        if ((reading?.UsedTokens is { } tokens ? tokens : reading?.UsedPercent) is not > 0)
        {
            // What happens until the next one is not seen.
            _live = false;
            Break();
            return;
        }
        var read = new Level(reading!.SessionId, reading.UsedTokens, reading.UsedPercent, reading.UsedAt);
        // One with no time is an older word shown again, as after Claude Code's /compact, or may be: it still tells a fall, and never that there was none.
        _live = read.At is not null;
        if (!_live) Break();
        // The same use is the same word of the agent's said again, as a status line does each time it is drawn: no newer than it was.
        if (_live && _last is { } last && last.IsLike(read) && last.Used == read.Used) read = read with { At = last.At };
        _last = read;
        if (_most is not { } most || !most.IsLike(read)) { _most = read; Break(); return; }
        if (read.DroppedFrom(most)) Break();
        if (read.Used <= most.Used * LeftAfterCompaction)
        {
            Break();
            _offered = null;
            _compacted = Saved is not null;
            _most = read;
            Count(Compactions + 1);
        }
        else if (read.Used > most.Used) _most = read;
    }

    /// <summary>What the agent was given, or is being given, may be gone from its conversation, or that would not have been seen.</summary>
    private void Break()
    {
        _kept = false;
        _breaks++;
    }

    private void Count(int compactions)
    {
        Compactions = compactions;
        if (Saved is not null) Saved = Counted(Saved);
    }

    private SavedRules Counted(SavedRules rules) => rules with { Compactions = Compactions, CompactedIn = Compactions > 0 ? _countedIn : null };

    /// <summary>Whether the agent, in <paramref name="session"/> now, is to be given the rules of <paramref name="version"/>, and why.</summary>
    public RulesDue Due(string version, string? session)
    {
        if (Saved is not { } saved) return RulesDue.NotGiven;
        if (session is not null)
        {
            // Some agents name a conversation only after its first message.
            if (saved.Session is null) Saved = saved with { Session = session };
            else if (!string.Equals(saved.Session, session, StringComparison.OrdinalIgnoreCase)) return RulesDue.NotGiven;
        }
        return saved.Version != version ? RulesDue.Changed : _compacted ? RulesDue.Compacted : RulesDue.None;
    }

    /// <summary>
    /// ls's <c>posture</c> and <c>rules</c>, last in <paramref name="answer"/>: both whole, or, with <paramref name="leftOut"/>, both null with a <c>rules_state</c>
    /// and a <c>rules_hint</c> that say why and how to have them again. Not a <c>rules_note</c>, which has a lead call ls. Everything else in the answer is live, and stays as it is.
    /// </summary>
    /// <param name="rules">The rules as they are now; null for a pane that does not direct, which has no state of them either.</param>
    public static JsonObject PutIn(JsonObject answer, string? posture, string? rules, bool leftOut)
    {
        leftOut &= rules is not null;
        answer["posture"] = leftOut ? null : posture;
        if (leftOut) (answer["rules_state"], answer["rules_hint"]) = (Unchanged, UnchangedHint);
        answer["rules"] = leftOut ? null : rules;
        return answer;
    }

    /// <summary>ls's <c>rules_state</c> when it leaves the posture and the rules out, and the <c>rules_hint</c> beside it.</summary>
    public const string Unchanged = "unchanged",
        UnchangedHint = "The posture and rules ls gave earlier in this conversation still apply. If they are not in view, call ls with full: true.";

    /// <summary>Whether ls was asked for the posture and rules whole (<c>full</c>). Anything but a plain no counts as yes.</summary>
    public static bool AsksForAll(JsonObject parameters) => parameters["full"] is { } full && full.GetValueKind() != System.Text.Json.JsonValueKind.False;

    /// <summary>What a lead's header says of its conversation after many compactions; null before. About how many, since they are only noticed (<see cref="Compactions"/>).</summary>
    public static string? HeaderNote(int compactions) => compactions < ManyCompactions ? null
        : "About " + compactions + " context resets noticed in this conversation. A fresh lead may help if replies feel sluggish.";

    /// <summary>The line a lead gets with an answer (<c>rules_note</c>) until it calls <c>ls</c>; null when it has the rules.</summary>
    public static string? LeadNote(RulesDue due) => due switch
    {
        RulesDue.NotGiven => "ls has not given its rules in this conversation yet. Call ls and follow them.",
        RulesDue.Changed => "The team rules changed in Settings since the last ls. Call ls and follow them as they are now.",
        RulesDue.Compacted => "This conversation was compacted since the last ls, so the team rules may be gone from it. Call ls and follow them.",
        _ => null
    };

    /// <summary>
    /// What goes after a message to a sub-agent (<see cref="TaskFiles.Write"/>): the user's teammate instructions, when they changed since it
    /// was given them, its conversation was compacted since, or SicTerm has no record of giving them there; null when nothing does.
    /// </summary>
    /// <param name="custom">The instructions as they are now (<see cref="TeamVoice.CustomTeammateInstructions"/>).</param>
    public static string? AfterMessage(string? custom, RulesDue due)
    {
        var why = due switch
        {
            RulesDue.Changed => "changed since they were last given here", RulesDue.Compacted => "given again after a compaction",
            RulesDue.NotGiven => "not recorded as given in this conversation", _ => null
        };
        if (why is null) return null;
        return TeamSkill.Custom(custom) is { } text ? TeamSkill.TeammateHeading + " These were " + why + ":\n" + text
            : due == RulesDue.Changed ? "The user removed the custom instructions from Settings → SicTeams; those given here earlier no longer apply." : null;
    }
}
