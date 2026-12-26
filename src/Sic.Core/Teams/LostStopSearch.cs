namespace Sic.Core.Teams;

/// <summary>
/// When a sub-agent's transcript is looked through for a Stop whose report was lost (<see cref="ChildTurns.StopMissing"/>): twice for each time it is
/// asked for, since the transcript may be written, or the report arrive, a moment later, and then no more. Asked for again while it runs, it starts
/// its count over, so what the last look came too early for is looked for once more; there is never more than one look at a time.
/// </summary>
public sealed class LostStopSearch(TimeProvider? time = null)
{
    public const int Looks = 2;

    /// <summary>How long after one look the next is made.</summary>
    public static readonly TimeSpan Between = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private int _left;
    private bool _running;

    /// <param name="look">One look; whether nothing is left to be looked for. Made where this was called.</param>
    /// <param name="now">The first look is made at once; otherwise the report is given <see cref="Between"/> to arrive by itself.</param>
    public async Task AskAsync(Func<Task<bool>> look, bool now, CancellationToken stop = default)
    {
        lock (_gate)
        {
            _left = Looks;
            if (_running) return;
            _running = true;
        }
        try
        {
            for (var wait = !now; ; wait = true)
            {
                if (wait) await Task.Delay(Between, _time, stop).ConfigureAwait(true);
                int left;
                lock (_gate) left = --_left;
                var settled = await look().ConfigureAwait(true);
                lock (_gate)
                {
                    // Asked for again during the look, it goes on: that may be of a later turn.
                    if (settled && _left == left) _left = 0;
                    if (_left > 0) continue;
                    _running = false;
                    return;
                }
            }
        }
        catch (Exception exception)
        {
            lock (_gate) (_running, _left) = (false, 0);
            if (exception is not OperationCanceledException) throw;
        }
    }
}
