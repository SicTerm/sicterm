namespace Sic.Core.Teams;

/// <summary>
/// When to read the transcript of a sub-agent whose turns it alone ends (<see cref="Sic.Core.Agents.TurnSignal.Transcript"/>), for as
/// long as a turn is open. A read copies and verifies the whole session, so one is made only when its folder shows a change
/// (<see cref="TranscriptTail.ChangeStamp"/>), when one is asked for (a wait, a hand-back), and otherwise ever further apart, up to
/// <see cref="LongestRetry"/>, for a read that failed with nothing written since. The folder is looked at once every <see cref="Tick"/>.
/// </summary>
public sealed class TranscriptWatch(Func<long>? milliseconds = null, TimeSpan? tick = null)
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    /// <summary>Before the first read, for a turn just begun; no longer than a tick.</summary>
    public static readonly TimeSpan FirstRead = TimeSpan.FromMilliseconds(300);
    /// <summary>The least time between two reads of a session that keeps changing.</summary>
    public static readonly TimeSpan ChangeGap = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan LongestRetry = TimeSpan.FromSeconds(30);

    private readonly Func<long> _now = milliseconds ?? (() => Environment.TickCount64);
    private (long Written, long Length)? _stamp;
    private long? _readAt;
    private TimeSpan _retry = FirstRetry;

    /// <summary>How many reads in a row have been the watch's own: none asked for, and nothing written since the one before.</summary>
    public int Retries { get; private set; }

    /// <summary>
    /// Reads (<paramref name="look"/>) as they fall due, one at a time, until one settles the turn (true) or the turn is no longer
    /// <paramref name="open"/> (false). <paramref name="asks"/> ends the wait between two reads at once; one asked for while a read runs
    /// is made right after it. A read that fails on the file system is tried again later. Cancelled with <paramref name="cancellationToken"/>.
    /// </summary>
    public async Task<bool> RunAsync(LookSignal asks, Func<bool> open, Func<(long Written, long Length)?> stamp, Func<Task<bool>> look, CancellationToken cancellationToken = default)
    {
        var step = tick ?? Tick;
        for (var first = true; ; first = false)
        {
            var asked = await asks.WaitAsync(first && FirstRead < step ? FirstRead : step, cancellationToken).ConfigureAwait(false);
            if (!open()) return false;
            if (!Due(stamp(), asked)) continue;
            try
            {
                if (await look().ConfigureAwait(false)) return true;
                asks.Retries = Retries;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Whether to read now, given how the session's folder stands (<paramref name="stamp"/>); true counts as that read.</summary>
    public bool Due((long Written, long Length)? stamp, bool asked)
    {
        var now = _now();
        var changed = stamp != _stamp;
        if (!asked && _readAt is { } last && now - last < (changed ? ChangeGap : _retry).TotalMilliseconds) return false;
        _retry = asked || changed || _readAt is null ? FirstRetry : _retry * 2 < LongestRetry ? _retry * 2 : LongestRetry;
        Retries = asked || changed || _readAt is null ? 0 : Retries + 1;
        _stamp = stamp;
        _readAt = now;
        return true;
    }
}

/// <summary>Asks a sub-agent's <see cref="TranscriptWatch"/> for a read now. Asks made before one is taken count as one; none is lost.</summary>
public sealed class LookSignal
{
    private readonly SemaphoreSlim _asked = new(0, 1);
    private readonly object _gate = new();
    private volatile int _retries;

    /// <summary>
    /// <see cref="TranscriptWatch.Retries"/> as of the last read that left the turn open. The live smoke watches it, and asks for nothing, to know that the watch goes back
    /// to a silent session by itself, ever further apart.
    /// </summary>
    public int Retries { get => _retries; internal set => _retries = value; }

    public void Ask()
    {
        // The lock keeps two asks from both finding it free; the watch only ever lowers the count.
        lock (_gate) if (_asked.CurrentCount == 0) _asked.Release();
    }

    /// <summary>True as soon as a read is asked for, taking the ask; false after <paramref name="most"/> without one.</summary>
    public Task<bool> WaitAsync(TimeSpan most, CancellationToken cancellationToken = default) => _asked.WaitAsync(most, cancellationToken);
}
