using Sic.Core.Limits;
using Sic.Core.Terminals;

namespace Sic.Core.Teams;

/// <summary>What <see cref="AgyQuotaWatch"/> asks of a sub-agent's transcript, each only when it is needed. None throws for a file that cannot be read.</summary>
public interface IAgyQuotaRecords
{
    /// <summary>Where the transcript stands; null when that is not known.</summary>
    long? Position { get; }
    /// <summary>The words of the transcript's newest record when that is an error of agy's own, and when it was written; null otherwise.</summary>
    (string Words, DateTimeOffset At)? Error { get; }
    /// <summary>Whether one record since the turn began has all of <paramref name="words"/>: the agent read or wrote them. Null when that cannot be told.</summary>
    bool? Quotes(IReadOnlyList<string> words);
    /// <summary>For a turn handed back after a takeover, how many of the user's own requests the transcript has (<see cref="ChildTurns.ReadTakeover"/>).</summary>
    int Requests(ChildTurns turns);
}

/// <summary>A sub-agent's transcript for one turn (<see cref="TranscriptTail.AgyError"/>, <see cref="TranscriptTail.AgyQuotes"/>); with none known yet, nothing of it can be told.</summary>
public sealed class AgyQuotaRecords(TranscriptSource? source, TurnRecord turn) : IAgyQuotaRecords
{
    public long? Position => source is null ? null : TranscriptTail.Position("agy", source);
    public (string Words, DateTimeOffset At)? Error => source is null ? null : TranscriptTail.AgyError(source, turn);
    public bool? Quotes(IReadOnlyList<string> words) => source is null ? null : TranscriptTail.AgyQuotes(source, turn, words);

    public int Requests(ChildTurns turns)
    {
        if (source is null || turn.Expect is not { } expect) return 0;
        try { return turns.ReadTakeover("agy", source, expect)?.HandedBack.Requests.Count ?? 0; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
    }
}

/// <summary>
/// Follows an Antigravity sub-agent's screen (<see cref="AgyQuotaScreen"/>) through its lead's open turn, and tells its turns (<see cref="ChildTurns"/>) of a stop at
/// the usage limit, which agy itself reports to nobody:
/// <list type="bullet">
/// <item>Its prompt for another plan, credits or another model, there in some looks one after another with nothing written under it: the turn waits on the user (<see cref="ChildTurns.UpgradeShown"/>)
/// until the prompt is gone in two looks. Each prompt has a number of its own.</item>
/// <item>Its message that the limit is reached, with no such prompt, once nothing more was written on the screen or to the transcript for <see cref="Still"/>, or as the last record of its
/// transcript, whatever the screen shows: the turn ends there (<see cref="ChildTurns.TryEndFailed"/>).</item>
/// </list>
/// What was on the screen as the turn's message was sent (<see cref="Before"/>) is not of this turn, and what the agent read or wrote itself is no sign, nor is a pool at its limit: a message
/// of a pool the sub-agent's model does not draw on changes nothing. One look at a time; it keeps its state over a takeover and a hand-back.
/// </summary>
public sealed class AgyQuotaWatch(Func<DateTimeOffset>? clock = null)
{
    /// <summary>How often it is to look.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(1);

    /// <summary>In how many looks one after another a prompt is there before it counts, and in how many when less tells it: no choice of it is marked, or the transcript cannot be asked whether it is the agent's own words.</summary>
    private const int Looks = 3, MoreLooks = 5;

    /// <summary>In how many looks, with nothing more written, when words of the agent's own that looked the same stood there as the turn began: they may only have been drawn again.</summary>
    private const int RedrawnLooks = 10;

    /// <summary>How long a message stands, with nothing more written, before the turn is over: agy tries again by itself at first.</summary>
    public static readonly TimeSpan Still = TimeSpan.FromSeconds(10);

    /// <summary>How far a reset by agy's words and one by its reading of the same window may be apart.</summary>
    private static readonly TimeSpan Agrees = TimeSpan.FromMinutes(5);

    /// <summary>A message that stands on the screen.</summary>
    /// <param name="Seen">When it was first seen: the time to its reset is as of then.</param>
    /// <param name="Since">Since when nothing more was written.</param>
    /// <param name="Asked">How many requests of the user's own there were to find (<see cref="ChildTurns.Outstanding"/>).</param>
    private sealed record Standing(AgyQuotaSign Sign, DateTimeOffset Seen, DateTimeOffset Since, long? Position, int Asked);

    private sealed record Baseline(AgyQuotaSign? Sign);

    /// <summary>What stood on the screen as the user sent a request of their own; <paramref name="Read"/> is off when it could not be read then.</summary>
    private sealed record Request(DateTimeOffset At, bool Read, AgyQuotaSign? Sign);

    /// <summary>How many of the user's requests are kept: only the newest that counts is asked about.</summary>
    private const int MostRequests = 32;

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private string? _turn;
    /// <summary>What stood on the screen as the next turn's message was about to be sent, for the look that finds that turn.</summary>
    private Baseline? _ahead;
    /// <summary>What stood on the screen as the turn began. A prompt only until it was gone once.</summary>
    private AgyQuotaSign? _before;
    private AgyQuotaSign? _last;
    private int _seen, _gone;
    private bool _shown, _redrawn;
    private volatile bool _showing;
    /// <summary>With <see cref="_showing"/>: it may still be words of the agent's own that were only drawn again (<see cref="RedrawnLooks"/>).</summary>
    private volatile bool _doubtful;
    private long _instance;
    /// <summary>Where the transcript stood when it was last searched for a prompt shown.</summary>
    private long? _searched;
    private Standing? _message;
    private readonly List<Request> _requests = [];
    /// <summary>For a request whose screen was not read: what the first look after it saw, which may all be older.</summary>
    private Request? _unread;
    /// <summary>What looked like the prompt as the lead's message was about to be sent, and was the agent's own words: that one drawing of them.</summary>
    private volatile AgyQuotaSign? _quoted;

    /// <summary>Whether the last look saw what may be its prompt, before it counts as one: a key prompts are answered with is for that. From any thread.</summary>
    public bool Showing => _showing;

    /// <summary>
    /// Whether <paramref name="key"/> of the user's goes to what may be its prompt (<see cref="Showing"/>). While that may only be words of the agent's own drawn again, it is so for a key
    /// prompts are answered with; anything else is the user stepping in. Such a key is also for a prompt that no look has seen yet, and that may be gone by the next. From any thread.
    /// </summary>
    /// <param name="screen">What <see cref="DrawnText.Lines"/> gives as the key is pressed, before the program has it; null when the screen is not followed.</param>
    /// <param name="records">The transcript for the open turn, asked only when a prompt no look has seen stands there: whether those are the agent's own words.</param>
    public bool Takes(UserKey key, (IReadOnlyList<DrawnLine> Lines, bool Settled)? screen = null, Func<IAgyQuotaRecords>? records = null) => _showing && (key.MayAnswer || !_doubtful)
        || key.MayAnswer && screen is { } drawn && Asks(drawn) && records?.Invoke().Quotes(AgyQuotaScreen.Read(drawn.Lines)!.Parts) != true;

    /// <summary>
    /// The screen right before the lead's message is sent, which is what the turn it begins is told apart from: a limit reached before the first look of that turn is then
    /// its own. From any thread. False when the screen was in the middle of a frame, and nothing was taken.
    /// </summary>
    /// <param name="screen">What <see cref="DrawnText.Lines"/> gives of a screen that was followed since before the turn that ended last.</param>
    /// <param name="last">The transcript for that turn, asked only when what looks like the prompt stands there: whether those are the agent's own words, which keep no message back.</param>
    public bool Before((IReadOnlyList<DrawnLine> Lines, bool Settled) screen, IAgyQuotaRecords? last = null)
    {
        var sign = AgyQuotaScreen.Read(screen.Lines);
        _quoted = sign is { Menu: true } && last?.Quotes(sign.Parts) == true ? sign : null;
        Interlocked.Exchange(ref _ahead, screen.Settled ? new Baseline(sign) : null);
        _showing = false;
        return screen.Settled;
    }

    /// <summary>
    /// Whether <paramref name="screen"/> shows its prompt now, in one look: an Enter there would choose from it, so none is written, while whether the turn waits on it takes some looks
    /// (<see cref="Look"/>). Not the agent's own words as <see cref="Before"/> found them, until they are drawn again: that may be the prompt itself, in their place. From any thread.
    /// </summary>
    public bool Asks((IReadOnlyList<DrawnLine> Lines, bool Settled) screen) => AgyQuotaScreen.Read(screen.Lines) is { Menu: true } sign && _quoted?.Drawn != sign.Drawn;

    /// <summary>
    /// The user pressed Enter in the pane, with <paramref name="screen"/> as it was then: to be called back once that is known to have sent a request of their own, which may be later. A message
    /// that stood there already is no answer to it, however long it stays after the hand-back. From any thread.
    /// </summary>
    /// <param name="screen">What <see cref="DrawnText.Lines"/> gives; null when the screen is not followed.</param>
    public Action Entered((IReadOnlyList<DrawnLine> Lines, bool Settled)? screen)
    {
        var sign = screen is { } drawn ? AgyQuotaScreen.Read(drawn.Lines) : null;
        // In the middle of a frame, what is there is there; what is not may be about to be drawn again.
        var request = new Request(_clock(), sign is not null || screen is { Settled: true }, sign);
        return () =>
        {
            lock (_requests)
            {
                _requests.Add(request);
                if (_requests.Count > MostRequests) _requests.RemoveAt(0);
            }
        };
    }

    /// <summary>What stood on the screen as the user's request of <paramref name="newest"/> was sent. When that is not known, all that the first look after it sees (<paramref name="now"/>).</summary>
    private AgyQuotaSign? Stood(DateTimeOffset newest, AgyQuotaSign? now)
    {
        lock (_requests)
            if (_requests.LastOrDefault(request => request.At <= newest) is { Read: true } known) return known.Sign;
        if (_unread?.At != newest) _unread = new(newest, true, now);
        return _unread!.Sign;
    }

    /// <summary>Looks once at the open turn <paramref name="turn"/>. What it did, for the log; null for nothing.</summary>
    /// <param name="generation">The turns' <see cref="ChildTurns.EndGeneration"/> from before the screen was read.</param>
    /// <param name="screen">What <see cref="DrawnText.Lines"/> gave.</param>
    /// <param name="pool">The pool the sub-agent's model draws on (<see cref="PoolOf"/>), when that is known.</param>
    public string? Look(ChildTurns turns, TurnRecord turn, long generation, (IReadOnlyList<DrawnLine> Lines, bool Settled) screen, IAgyQuotaRecords records, QuotaPool? pool = null)
    {
        if (!screen.Settled) return null;
        var sign = AgyQuotaScreen.Read(screen.Lines);
        if (_turn != turn.Id)
        {
            // Nothing was followed before the first turn: what is there then came with it. Of a turn with no look before its message, the first one has to do.
            var ahead = Interlocked.Exchange(ref _ahead, null);
            var before = turns.Turns.Count <= 1 ? null : ahead is null ? sign : ahead.Sign;
            (_turn, _before, _last, _seen, _gone, _shown, _showing, _redrawn, _message) = (turn.Id, before, null, 0, 0, false, false, false, null);
        }
        // The same message is of before as long as it has the same time to its reset: one that agy writes now has less.
        var old = Exact(_before, sign);
        if (sign is not { Menu: true }) _redrawn = false;
        // What looked like a prompt then is of before while it is that drawing of it. Drawn again it is the prompt itself in its place, or only the same words.
        else if (old && sign.Drawn != _before!.Drawn) (old, _redrawn) = (false, true);
        if (_before is { Menu: true } && !old) _before = null;
        var (asked, sent) = turns.Outstanding;
        var stood = sent is { } newest ? Stood(newest, sign) : null;

        if (_shown)
        {
            // A record written since may show that the agent's own words were taken for it.
            var stands = records.Position;
            var quoted = sign is { Menu: true } && stands != _searched && records.Quotes(sign.Parts) == true;
            _searched = stands;
            if (quoted) _gone = 2;
            else _gone = sign is { Menu: true } ? 0 : _gone + 1;
            if (_gone < 2)
            {
                // Handed back after a takeover, the turn is open again and the prompt is the one it was: not told again.
                if (_gone == 0) turns.UpgradeShown(turn.Id, generation, _instance);
                return null;
            }
            (_shown, _showing, _last, _seen) = (false, false, null, 0);
            return turns.UpgradeGone(turn.Id) ? "its upgrade prompt is gone" : null;
        }

        if (sign is { Menu: true } && !old)
        {
            _message = null;
            _seen = Steady(_last, sign) ? _seen + 1 : 1;
            _last = sign;
            var quoted = records.Quotes(sign.Parts);
            if (_redrawn)
            {
                // The agent going on, by its transcript, begins the count anew: at the prompt itself it does not.
                var at = records.Position;
                if (at != _searched) (_seen, _searched) = (1, at);
            }
            // The user may answer it at once; that the turn waits on it is said only once it counts.
            _doubtful = _redrawn && _seen < RedrawnLooks;
            _showing = quoted != true;
            if (quoted == true || _seen < (_redrawn ? RedrawnLooks : sign.Chosen && quoted is not null ? Looks : MoreLooks)) return null;
            // Under the user's control, or at a permission: looked at again.
            if (!turns.UpgradeShown(turn.Id, generation, _instance + 1)) return null;
            (_shown, _gone, _searched) = (true, 0, records.Position);
            _instance++;
            return "it asks for an upgrade at its usage limit";
        }
        (_last, _seen, _showing) = (null, 0, false);

        // Its own record says so, as the last thing in it: no screen needs to agree, whatever stood on it before.
        if (records.Error is { } error && AgyQuotaScreen.Message(error.Words) is { } recorded && !OtherPool(recorded, pool)
            && End(turns, turn, generation, recorded, error.At, pool, Asked(turns, records, error.At)) is { } ended) return ended;
        if (old) return null;
        if (sign is null || OtherPool(sign, pool)) { _message = null; return null; }
        // It stood there before the user's newest request, and is no answer to that: agy says it again, with less time left, or in its transcript, when the limit holds for it too.
        if (Exact(stood, sign)) { _message = null; return null; }
        var (now, position) = (_clock(), records.Position);
        if (_message is not { } known || !Same(known.Sign, sign) || known.Asked != asked) { _message = new(sign, now, now, position, asked); return null; }
        // Written anew, with the time there is left now.
        if (!Exact(known.Sign, sign)) known = known with { Sign = sign, Seen = now };
        // The agent going on begins the wait anew.
        if (known.Position != position || !Steady(known.Sign, sign)) known = known with { Since = now, Position = position, Sign = known.Sign with { Under = sign.Under } };
        _message = known;
        if (now - known.Since < Still || records.Quotes(sign.Parts) != false) return null;
        return End(turns, turn, generation, known.Sign, known.Seen, pool, asked);
    }

    private static string? End(ChildTurns turns, TurnRecord turn, long generation, AgyQuotaSign sign, DateTimeOffset at, QuotaPool? pool, int requests) =>
        turns.TryEndFailed(turn.Id, generation, QuotaSignals.ClaudeQuotaError, Stop(sign, at, pool), requests) ? "it stopped at its usage limit" : null;

    /// <summary>
    /// How many of the user's own requests an error written <paramref name="at"/> is behind: all of them when it is younger than the newest, as nothing goes on at a spent limit, whether
    /// agy recorded each or not; else those the transcript has before it. agy dates by the whole second, and one of the same second may be from before.
    /// </summary>
    private static int Asked(ChildTurns turns, IAgyQuotaRecords records, DateTimeOffset at)
    {
        var (count, last) = turns.Outstanding;
        return last is not { } newest ? 0 : at.ToUnixTimeSeconds() > newest.ToUnixTimeSeconds() ? count : records.Requests(turns);
    }

    /// <summary>
    /// The stop a message says, written or seen <paramref name="at"/>: the pool by its words, else by the sub-agent's model, or none; the reset by its words, and to the moment by the reading of
    /// that window of <paramref name="pool"/> when the two agree. A reading that does not is of another window, or an old one.
    /// </summary>
    internal static QuotaStop Stop(AgyQuotaSign sign, DateTimeOffset at, QuotaPool? pool)
    {
        var (id, resets) = (sign.ThirdParty ? ThirdParty : pool?.Id, at + sign.ResetsIn);
        if (resets is { } said && pool is not null && string.Equals(pool.Id, id, StringComparison.OrdinalIgnoreCase))
        {
            LimitWindow?[] windows = sign.Words.Contains("5-hour", StringComparison.OrdinalIgnoreCase) ? [pool.Short] : sign.Words.Contains("weekly", StringComparison.OrdinalIgnoreCase) ? [pool.Long] : [pool.Short, pool.Long];
            if (windows.OfType<LimitWindow>().MinBy(window => (window.ResetsAt - said).Duration()) is { } near && (near.ResetsAt - said).Duration() <= Agrees) resets = near.ResetsAt;
        }
        return new QuotaStop(QuotaSource.Log, QuotaPools.Of(QuotaPools.Antigravity, id), resets).Sanitized();
    }

    /// <summary>agy's own key of the pool its messages call third-party.</summary>
    private const string ThirdParty = "3p";

    /// <summary>The pool <paramref name="model"/> draws on, by the groups agy names (<see cref="AgyQuotaGroups.PoolOf"/>): never the first one for want of it, and no matter how full it is.</summary>
    public static QuotaPool? PoolOf(string? model, LimitReading? reading, AgyQuotaGroups? groups) =>
        model is { Length: > 0 } && reading?.Pools is { Count: > 0 } pools ? groups?.PoolOf(model, pools) : null;

    /// <summary>The message is of the third-party pool, and the sub-agent's model is known to draw on another.</summary>
    private static bool OtherPool(AgyQuotaSign sign, QuotaPool? pool) => sign.ThirdParty && pool is not null && !string.Equals(pool.Id, ThirdParty, StringComparison.OrdinalIgnoreCase);

    /// <summary>The same, with nothing written under it in between.</summary>
    private static bool Steady(AgyQuotaSign? one, AgyQuotaSign? other) => Same(one, other) && one!.Under == other!.Under;

    /// <summary>The same, with the same time to its reset.</summary>
    private static bool Exact(AgyQuotaSign? one, AgyQuotaSign? other) => Same(one, other) && one!.ResetsIn == other!.ResetsIn;

    /// <summary>Whether two looks saw the same: the same prompt with whichever choice marked, or the same message.</summary>
    private static bool Same(AgyQuotaSign? one, AgyQuotaSign? other) =>
        one is not null && other is not null && one.Menu == other.Menu && string.Equals(one.Words, other.Words, StringComparison.OrdinalIgnoreCase);
}
