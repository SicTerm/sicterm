using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>Where a sub-agent's transcript stands: its position, and the stamp of the file it is in (<see cref="TranscriptTail.Position"/>, <see cref="TranscriptTail.Stamp"/>).</summary>
public sealed record ChildStand(long? Position, long? Stamp);

/// <summary>A question of an agent's own that was answered, by its transcript.</summary>
/// <param name="AskedAt">When it was put.</param>
/// <param name="AnsweredAt">When its answer was recorded.</param>
public sealed record AnsweredQuestion(DateTimeOffset AskedAt, DateTimeOffset AnsweredAt)
{
    /// <summary>What a record's time may be off by: Antigravity's are whole seconds, and another host's clock is known only so well.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(1);

    /// <summary>Whether it was open at <paramref name="key"/>, when a key was pressed: put before it, and answered only then.</summary>
    public bool OpenAt(DateTimeOffset key) => AskedAt <= key + Slack && AnsweredAt >= key - Slack;
}

/// <summary>What a sub-agent's transcript shows of questions of its own in a turn.</summary>
/// <param name="Open">Whether one is open; null when that is not known.</param>
/// <param name="Answered">The newest of those that were answered, oldest first. One dismissed, or cut off with its turn, is none.</param>
public sealed record QuestionRead(bool? Open, IReadOnlyList<AnsweredQuestion> Answered)
{
    /// <summary>A key pressed at <paramref name="key"/> went to a question: one that is open still, or that was open then and has been answered since, between two reads.</summary>
    public bool TookKeyAt(DateTimeOffset key) => Open == true || Answered.Any(question => question.OpenAt(key));
}

/// <summary>
/// The reads of a sub-agent's transcript that its turns are ended by, on whichever host it is. Times are by this PC's clock. A read that could not
/// be made throws an <see cref="IOException"/> and says nothing: no turn is ended by it.
/// </summary>
public interface IChildReads
{
    /// <summary>Where the transcript stands; null while there is none.</summary>
    Task<ChildStand?> StandsAsync(CancellationToken cancellationToken = default);
    /// <summary><see cref="TranscriptTail.MarkedReply"/>.</summary>
    Task<MarkedTurn?> MarkedAsync(TurnExpectation expect, CancellationToken cancellationToken = default);
    /// <summary><see cref="ChildTurns.ReadTakeover"/>.</summary>
    Task<HandBackRead?> TakeoverAsync(ChildTurns turns, TurnExpectation expect, CancellationToken cancellationToken = default);
    /// <summary><see cref="TranscriptTail.AfterPosition"/>.</summary>
    Task<SelfRead?> AfterAsync(TurnExpectation from, CancellationToken cancellationToken = default);
    /// <summary><see cref="TranscriptTail.LastReply(string, TranscriptSource, DateTimeOffset?, int)"/>.</summary>
    Task<TranscriptMessage?> LastReplyAsync(DateTimeOffset since, CancellationToken cancellationToken = default);
    /// <summary><see cref="QuotaSignals.Read"/>.</summary>
    Task<QuotaStop?> QuotaAsync(DateTimeOffset since, QuotaSuspicion why, bool noReply, CancellationToken cancellationToken = default);
    /// <summary><see cref="TranscriptTail.Failure"/>.</summary>
    Task<string?> FailureAsync(CancellationToken cancellationToken = default);
    /// <summary><see cref="TranscriptTail.TurnOver"/>.</summary>
    Task<bool?> OverAsync(DateTimeOffset stoppedAt, CancellationToken cancellationToken = default);
    /// <summary>As <see cref="TranscriptTail.QuestionFor"/>, and null when it is not known: there is no transcript yet, or it could not be read.</summary>
    Task<bool?> QuestionAsync(TurnRecord turn, CancellationToken cancellationToken = default);
    /// <summary><see cref="TranscriptTail.QuestionsFor"/>.</summary>
    Task<QuestionRead> QuestionsAsync(TurnRecord turn, CancellationToken cancellationToken = default);
    /// <summary><see cref="TranscriptTail.Rejoin"/>, for the requests of the sub-agent's record.</summary>
    Task<RejoinRead?> RejoinAsync(IReadOnlyList<SavedTurn> turns, CancellationToken cancellationToken = default);
    /// <summary><see cref="TranscriptTail.Messages(string, TranscriptSource, int)"/>.</summary>
    Task<IReadOnlyList<TranscriptMessage>> MessagesAsync(CancellationToken cancellationToken = default);
}

/// <summary>The reads on this PC, made as they are asked for.</summary>
/// <param name="snapshot">A Grok session read and verified once for all of them.</param>
public sealed class LocalChildReads(string tool, TranscriptSource source, GrokSession? snapshot = null) : IChildReads
{
    public Task<ChildStand?> StandsAsync(CancellationToken cancellationToken) =>
        Of(() => (ChildStand?)new ChildStand(TranscriptTail.Position(tool, source, snapshot), TranscriptTail.Stamp(tool, source)));
    public Task<MarkedTurn?> MarkedAsync(TurnExpectation expect, CancellationToken cancellationToken) => Of(() => TranscriptTail.MarkedReply(tool, source, expect, snapshot));
    public Task<HandBackRead?> TakeoverAsync(ChildTurns turns, TurnExpectation expect, CancellationToken cancellationToken) => Of(() => turns.ReadTakeover(tool, source, expect, snapshot));
    public Task<SelfRead?> AfterAsync(TurnExpectation from, CancellationToken cancellationToken) => Of(() => TranscriptTail.AfterPosition(tool, source, from.Baseline, from.Stamp, snapshot));
    public Task<TranscriptMessage?> LastReplyAsync(DateTimeOffset since, CancellationToken cancellationToken) => Of(() => TranscriptTail.LastReply(tool, source, since: since));
    public Task<QuotaStop?> QuotaAsync(DateTimeOffset since, QuotaSuspicion why, bool noReply, CancellationToken cancellationToken) =>
        Of(() => QuotaSignals.Read(tool, source, since, why, noReply, DateTimeOffset.UtcNow));
    public Task<string?> FailureAsync(CancellationToken cancellationToken) => Of(() => TranscriptTail.Failure(tool, source));
    public Task<bool?> OverAsync(DateTimeOffset stoppedAt, CancellationToken cancellationToken) => Of(() => TranscriptTail.TurnOver(source, stoppedAt));
    public Task<bool?> QuestionAsync(TurnRecord turn, CancellationToken cancellationToken) => Of(() => TranscriptTail.QuestionKnown(tool, source, TranscriptTail.QuestionFrom(tool, turn)));
    public Task<QuestionRead> QuestionsAsync(TurnRecord turn, CancellationToken cancellationToken) => Of(() => TranscriptTail.QuestionsFor(tool, source, turn));
    public Task<RejoinRead?> RejoinAsync(IReadOnlyList<SavedTurn> turns, CancellationToken cancellationToken) => Of(() => TranscriptTail.Rejoin(tool, source, turns, snapshot, cancellationToken));
    public Task<IReadOnlyList<TranscriptMessage>> MessagesAsync(CancellationToken cancellationToken) => Of(() => TranscriptTail.Messages(tool, source));

    private static Task<T> Of<T>(Func<T> read)
    {
        try { return Task.FromResult(read()); }
        catch (Exception exception) { return Task.FromException<T>(exception); }
    }
}
