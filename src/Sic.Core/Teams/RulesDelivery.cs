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
/// (<see cref="TryLeaveOut"/>), and gives them whole wherever that is not certain. The profiles and models it lists go the same way, each by itself, and
/// only beside rules that are left out (<see cref="Tell"/>). Not thread-safe: the window's thread alone uses it.
/// </summary>
/// <param name="saved">What was saved with the pane.</param>
/// <param name="resumed">The pane's conversations may be older than this, though nothing was saved of them: it was started again, or with a conversation there was.</param>
public sealed class RulesDelivery(SavedRules? saved = null, bool resumed = false)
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

    /// <summary>The fingerprints of an answer's lists (<see cref="PrintOf"/>); null for one it does not have.</summary>
    private readonly record struct Lists(string? Profiles, string? Models)
    {
        /// <summary>These without each that <paramref name="other"/> has another of.</summary>
        public Lists Without(Lists other) => new(Differ(Profiles, other.Profiles) ? null : Profiles, Differ(Models, other.Models) ? null : Models);
        private static bool Differ(string? one, string? other) => one is not null && other is not null && one != other;
    }
    /// <summary>The lists the agent is known to have, in this run of SicTerm alone: they are never saved. They hold only while its rules do (<see cref="_kept"/>).</summary>
    private Lists _lists;
    /// <summary>
    /// The conversations ls listed models to: once none are found any more, each has to be told so. When it is not known which one was, there were more than are kept
    /// (<see cref="MostKept"/>), or the pane had any before this, of which only the last is saved and that only with rules, any may be one of them.
    /// </summary>
    private readonly HashSet<string> _modelsTold = new(StringComparer.OrdinalIgnoreCase);
    private bool _modelsToldToAny = resumed || saved is not null;

    /// <summary>Rules, or changed lists alone, in an answer of ls that is not known to be written out yet.</summary>
    /// <param name="Version">The rules'; null for an answer that left them out and has a list alone.</param>
    /// <param name="Caller">The conversation that called; null when that was not certain.</param>
    /// <param name="Linked">The one the pane was linked to then.</param>
    /// <param name="Seen">There was a reading of that conversation not long before, to compare the next with: without one a compaction before that next one would not show.</param>
    /// <param name="Lists">What it lists, by fingerprint.</param>
    /// <param name="Sure">Those of them the agent has once it is written out: not one that an answer still on its way has another of, since that one may arrive last.</param>
    private sealed record Offered(string Id, string? Version, string? Caller, string? Linked, string? Profiles, bool Seen, long Breaks, DateTimeOffset At, Lists Lists, Lists Sure)
    {
        /// <summary>This as it counts beside <paramref name="other"/>, which may arrive after it.</summary>
        public Offered Beside(Offered other) => !MayBeSame(Caller, other.Caller) ? this
            : this with { Sure = Sure.Without(other.Lists), Seen = Seen && (Version is null || other.Version is null || (Version == other.Version && Profiles == other.Profiles)) };
    }
    /// <summary>The last one offered, which alone counts.</summary>
    private Offered? _offered;
    /// <summary>All answers whose receipt is not back, the oldest first. Calls overlap, so an older one may be written out after a newer; one with no receipt to come is among them too.</summary>
    private readonly List<Offered> _open = [];
    /// <summary>When the newest of those that are no longer kept in mind went out. What it had is not known any more, so it may differ in anything.</summary>
    private DateTimeOffset? _droppedAt;
    /// <summary>The last receipt that came back: the same one again says nothing new.</summary>
    private string? _lastBack;
    /// <summary>How long an answer may be on its way. After that it was written out or never will be, whether its receipt came or not, and what is offered then arrives after it.</summary>
    public static readonly TimeSpan OnItsWay = WaitReceipts.Hold;
    /// <summary>The most answers, and conversations, that are kept in mind.</summary>
    public const int MostKept = 32;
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
    public string Offer(string version, string? caller, DateTimeOffset now, string? profiles = null, string? linked = null) => Offer(version, caller, now, profiles, linked, default);

    private string Offer(string version, string? caller, DateTimeOffset now, string? profiles, string? linked, Lists lists)
    {
        _kept = false;
        _toldAt = now;
        return Send(new(TeamIds.NewToken(), version, caller, linked, profiles, _live && Same(_last?.Session, caller) && IsFresh(now), _breaks, now, lists, lists));
    }

    /// <summary>An answer goes out, beside those that may still be on their way.</summary>
    private string Send(Offered offered)
    {
        var sent = _open.Where(other => offered.At - other.At < OnItsWay).Aggregate(offered, (one, other) => one.Beside(other));
        if (_droppedAt is { } dropped && offered.At - dropped < OnItsWay) sent = Unsure(sent);
        Keep(sent);
        _offered = sent;
        return sent.Id;
    }

    private void Keep(Offered sent)
    {
        _open.Add(sent);
        if (_open.Count <= MostKept) return;
        _droppedAt = _open[0].At;
        _open.RemoveAt(0);
    }

    /// <summary><paramref name="offered"/> beside an answer that nothing is known of: once it is written out, nothing of it is counted on.</summary>
    private static Offered Unsure(Offered offered) => offered with { Sure = default, Seen = false };

    /// <summary>
    /// The answer of <paramref name="id"/> was written out: its rules are given, or, where it left them out, the lists it has. False, and nothing is given, for any but the last one
    /// offered, and for one a compaction came after. One that is not the last may have been written out after it: what the two do not agree on is given again, and all is after one that
    /// is no longer kept in mind.
    /// </summary>
    public bool Accept(string id)
    {
        if (_open.Find(open => open.Id == id) is not { } written)
        {
            if (id == _lastBack) return false;
            (_lists, _kept) = (default, false);
            if (_offered is { } last) _offered = Unsure(last);
            return false;
        }
        _open.Remove(written);
        _lastBack = id;
        if (_offered is not { } offered || offered.Id != id)
        {
            _offered = _offered?.Beside(written);
            if (!MayBeSame(Saved?.Session, written.Caller)) return false;
            _lists = _lists.Without(written.Lists);
            if (written.Version is { } older && (older != Saved?.Version || written.Profiles != _profiles)) _kept = false;
            return false;
        }
        if (offered.Version is not { } version)
        {
            _offered = null;
            // After a break everything is given again. Without one the rules stay as given as they were, and so does what the next reading is compared with.
            if (!_kept) return false;
            _lists = new(offered.Sure.Profiles ?? _lists.Profiles, offered.Sure.Models ?? _lists.Models);
            return true;
        }
        Given(version, offered.Caller ?? offered.Linked);
        _profiles = offered.Profiles;
        _lists = offered.Sure;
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

    /// <summary>The fields of ls's lists that may be left out, beside <see cref="SpawnModels.Field"/>, and of what is said in the place of each.</summary>
    public const string ProfilesField = "profiles", ProfilesState = "profiles_state", ModelsState = "models_state";

    /// <summary>
    /// ls's <paramref name="answer"/> to a directing lead whose caller sends the receipt back: with the posture and the rules, or without them (<see cref="TryLeaveOut"/>). Only beside
    /// rules left out is a list left out too, the profiles and the models each by itself: one the agent is known to have just as it is now. Whatever is given goes with a
    /// receipt. Lists alone leave what is known of the rules as it is, received or not. A conversation that was told of models, or may have been, is told when there are none any
    /// more, by an empty list.
    /// </summary>
    /// <param name="caller">The conversation that calls; null while that is not certain, and then all is given.</param>
    /// <param name="all">Everything was asked for (<see cref="AsksForAll"/>).</param>
    /// <param name="linked">The conversation the pane is linked to.</param>
    public JsonObject Tell(JsonObject answer, string? posture, string rules, string? caller, DateTimeOffset now, bool all = false, string? linked = null)
    {
        TellOfModels(answer, caller);
        var (version, profiles, lists) = (VersionOf(rules), ProfilesVersion(answer), ListsOf(answer));
        string id;
        if (all || !TryLeaveOut(version, caller, now, profiles))
        {
            PutIn(answer, posture, rules, leftOut: false);
            id = Offer(version, caller, now, profiles, linked, lists);
        }
        else
        {
            if (LeaveOut(answer, ProfilesField, ProfilesState, lists.Profiles, _lists.Profiles)) lists = lists with { Profiles = null };
            if (LeaveOut(answer, SpawnModels.Field, ModelsState, lists.Models, _lists.Models)) lists = lists with { Models = null };
            PutIn(answer, posture, rules, leftOut: true);
            if (lists == default) return answer;
            // Until this answer is known to have arrived, which of the two the agent has last is not.
            _lists = new(lists.Profiles is null ? _lists.Profiles : null, lists.Models is null ? _lists.Models : null);
            id = Send(new(TeamIds.NewToken(), null, caller, linked, null, true, _breaks, now, lists, lists));
        }
        answer[WaitReceipt.Field] = new JsonObject { ["rules"] = id };
        return answer;
    }

    private static bool LeaveOut(JsonObject answer, string field, string state, string? now, string? had)
    {
        if (now is null || now != had) return false;
        answer.Remove(field);
        answer[state] = Unchanged;
        return true;
    }

    /// <summary>
    /// ls gave <paramref name="answer"/> whole and with no receipt to come back, as while Direct is off or in a shell: when it arrives, and which lists the agent has last, is not known,
    /// and the next answer that may leave them out has them. A conversation that may have been told of models is told here too when there are none any more.
    /// </summary>
    /// <param name="version">The version of the rules in it; null without any.</param>
    /// <param name="caller">The conversation that calls; null while that is not certain.</param>
    public void Listed(JsonObject answer, string? version, string? caller, DateTimeOffset now)
    {
        TellOfModels(answer, caller);
        var lists = ListsOf(answer);
        Keep(new(TeamIds.NewToken(), version, caller, null, ProfilesVersion(answer), false, _breaks, now, lists, default));
        // What went to another conversation says nothing of what this one has.
        if (MayBeSame(Saved?.Session, caller)) _lists = default;
        if (_offered is { } offered && MayBeSame(offered.Caller, caller)) _offered = offered with { Sure = default };
    }

    /// <summary>
    /// The models of <paramref name="answer"/>, whichever way it is given: its conversation is one that was told of some when it lists any. With none, it says so by an empty list to a
    /// conversation that was told of some, or may have been, and nothing to any other.
    /// </summary>
    private void TellOfModels(JsonObject answer, string? caller)
    {
        if (answer[SpawnModels.Field] is JsonObject { Count: > 0 })
        {
            if (caller is null || (_modelsTold.Count >= MostKept && !_modelsTold.Contains(caller))) _modelsToldToAny = true;
            else _modelsTold.Add(caller);
        }
        else if (_modelsToldToAny || (caller is null ? _modelsTold.Count > 0 : _modelsTold.Contains(caller))) answer[SpawnModels.Field] = new JsonObject();
        else answer.Remove(SpawnModels.Field);
    }

    private static Lists ListsOf(JsonObject answer) => new(PrintOf(answer[ProfilesField]), PrintOf(answer[SpawnModels.Field]));

    /// <summary>A list's fingerprint, by every field it has: a profile's hosts and a limit reached too. Null for none.</summary>
    private static string? PrintOf(JsonNode? list) => list is null ? null : VersionOf(list.ToJsonString());

    /// <summary>
    /// The version of the profiles by what ls lists of each, whether agents may start it as Settings and the agents found have it: not the hosts it runs on, nor a limit
    /// reached. Another one has the rules given again; those two change the list alone.
    /// </summary>
    public static string ProfilesVersion(JsonObject answer) => VersionOf(string.Join("\n", (answer[ProfilesField] as JsonArray ?? []).OfType<JsonObject>()
        .Select(profile => string.Join("|", new[] { "id", "name", "agent", "permission_mode", "model", "agents_may_start" }.Select(field => profile[field]?.ToJsonString())))));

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

    /// <summary>Whether the two may be one conversation: not when both are known and are not.</summary>
    private static bool MayBeSame(string? one, string? other) => one is null || other is null || Same(one, other);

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
    /// and a <c>rules_hint</c> that say why and how to have them again. Not a <c>rules_note</c>, which has a lead call ls. Everything else in the answer stays as it is.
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

    /// <summary>ls's <c>rules_state</c>, <see cref="ProfilesState"/> and <see cref="ModelsState"/> for what it leaves out, and the <c>rules_hint</c> beside them.</summary>
    public const string Unchanged = "unchanged",
        UnchangedHint = "The posture and rules ls gave earlier in this conversation still apply, and so do its profiles and models where profiles_state or models_state is unchanged. If any of them is not in view, call ls with full: true.";

    /// <summary>Whether ls was asked for everything whole (<c>full</c>). Anything but a plain no counts as yes.</summary>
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
