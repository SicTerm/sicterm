using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>Where a sub-agent's transcript stands: its position, and the stamp of the file it is in (<see cref="TranscriptTail.Position"/>, <see cref="TranscriptTail.Stamp"/>).</summary>
public sealed record ChildStand(long? Position, long? Stamp);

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
    public Task<RejoinRead?> RejoinAsync(IReadOnlyList<SavedTurn> turns, CancellationToken cancellationToken) => Of(() => TranscriptTail.Rejoin(tool, source, turns, snapshot, cancellationToken));
    public Task<IReadOnlyList<TranscriptMessage>> MessagesAsync(CancellationToken cancellationToken) => Of(() => TranscriptTail.Messages(tool, source));

    private static Task<T> Of<T>(Func<T> read)
    {
        try { return Task.FromResult(read()); }
        catch (Exception exception) { return Task.FromException<T>(exception); }
    }
}
