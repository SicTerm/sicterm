namespace Sic.Core.Teams;

/// <summary>
/// A turn that ended on an error by the agent's own record of its end. OpenCode's session has one (<see cref="QuotaSignals.OpenCodeFailure"/>), read once it
/// is at rest. Codex's task_complete carries one, and Codex reports no rest after it, so nothing but its rollout says that the turn is over. It is told by one of <see cref="QuotaSignals.ClaudeErrors"/>, a usage limit by
/// <see cref="QuotaSignals.ClaudeQuotaError"/>; the error's message is never read.
/// </summary>
public static class TurnFailure
{
    /// <summary>
    /// Ends <paramref name="turn"/> where the newest record in its transcript says that its work failed: at the usage limit, or as an error. Which
    /// request that was of is looked for as its reply would be: the one with the turn's marker; after a hand-back the user's newest one, if they
    /// made any; for work of the sub-agent's own, what it wrote since that began. What it failed on, or null when nothing was ended.
    /// </summary>
    /// <param name="generation"><see cref="ChildTurns.EndGeneration"/>, taken before this is asked.</param>
    /// <exception cref="IOException">The transcript could not be read.</exception>
    public static async Task<string?> TakeAsync(IChildReads read, ChildTurns turns, TurnRecord turn, long generation, CancellationToken cancellationToken = default)
    {
        // The end of the transcript first: the whole of it, from the request on, is read only once it shows such an end.
        if (await read.FailureAsync(cancellationToken).ConfigureAwait(false) is null) return null;
        // Work of its own that begins later starts past this end, which is not that work's too (ChildTurns.TranscriptAt).
        if (await read.StandsAsync(cancellationToken).ConfigureAwait(false) is { Position: { } position, Stamp: { } stamp }) turns.TranscriptAt(position, stamp, generation);
        var (failure, requests) = ((string?)null, 0);
        if (turn.Expect is not { } expect)
        {
            if (turns.Current is { Self: true, SelfStart: { Stamp: not null } from } own && own.Id == turn.Id)
                failure = OfOwn(own, await read.AfterAsync(from, cancellationToken).ConfigureAwait(false));
        }
        else if (turns.Reopened(turn.Id))
        {
            if (await read.TakeoverAsync(turns, expect, cancellationToken).ConfigureAwait(false) is { } takeover)
                (failure, requests) = takeover.HandedBack.Requests.Count is > 0 and var made ? (takeover.HandedBack.Failure, made) : (takeover.Marked.Failure, 0);
        }
        else failure = (await read.MarkedAsync(expect, cancellationToken).ConfigureAwait(false))?.Failure;
        return failure is not null && await EndAsync(read, turns, turn, generation, failure, requests, cancellationToken).ConfigureAwait(false) ? failure : null;
    }

    /// <summary>
    /// What work of the sub-agent's own failed on, by a read of what it wrote since that began. A place read only after it began
    /// (<see cref="TurnRecord.SelfStartLate"/>) may lie past it, so a failure there counts only with the start of what failed.
    /// </summary>
    public static string? OfOwn(TurnRecord own, SelfRead? since) => own.SelfStartLate && since is not { Began: true } ? null : since?.Failure;

    /// <summary>Ends <paramref name="turn"/> on <paramref name="failure"/>, which a read begun at <paramref name="generation"/> gave for it; false when it is not to end now.</summary>
    /// <param name="requests">The requests of the user's own that the read found.</param>
    /// <exception cref="IOException">The transcript could not be read.</exception>
    public static async Task<bool> EndAsync(IChildReads read, ChildTurns turns, TurnRecord turn, long generation, string failure, int requests = 0, CancellationToken cancellationToken = default)
    {
        var stop = failure != QuotaSignals.ClaudeQuotaError ? null
            : (await read.QuotaAsync(turn.StartedAt, QuotaSuspicion.Recorded, noReply: true, cancellationToken).ConfigureAwait(false) ?? new(QuotaSource.Log, null, null)) with { Source = QuotaSource.Log };
        return turns.TryEndFailed(turn.Id, generation, failure, stop, requests);
    }
}
