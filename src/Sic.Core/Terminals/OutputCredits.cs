using System.Diagnostics;

namespace Sic.Core.Terminals;

/// <summary>
/// Output messages a shown page may hold unparsed (December 13, 2026). The page acknowledges each once xterm has parsed it
/// (output-ack); while this many are out the pump waits, so a flood fills the pseudoconsole's pipe and slows the program
/// rather than queuing seconds of writes in the browser ahead of a Ctrl+C. The wait is bounded: a hidden page (Chromium
/// throttles its timers, and xterm parses in them) is never waited for, which is what made the October 16 attempt hold up
/// agents in background tabs, and a page that has not acknowledged in <see cref="Patience"/> is taken to have
/// lost the count, which starts again. The host's OSC scanner reads every chunk before the wait, so a tab's presence never
/// waits on its page. A terminal under another view of its pane is no hidden page: it is drawn, and acknowledges, as ever.
/// </summary>
/// <param name="patience">For tests: another <see cref="Patience"/>.</param>
public sealed class OutputCredits(TimeSpan? patience = null)
{
    public const int Most = 4;
    public static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(250);

    private readonly TimeSpan _patience = patience ?? Patience;
    private readonly SemaphoreSlim _acknowledged = new(0);
    private int _inFlight, _acknowledgements, _timeouts;

    /// <summary>Acknowledgements received, and waits that ran out, since this was made.</summary>
    public int Acknowledgements => Volatile.Read(ref _acknowledgements);
    public int Timeouts => Volatile.Read(ref _timeouts);

    /// <summary>Takes the credit for one message, once there is one, or once the page is waited for no longer.</summary>
    /// <param name="waits">Whether the page is to be waited for, asked anew each time something changes.</param>
    public async Task TakeAsync(Func<bool> waits)
    {
        var since = Stopwatch.GetTimestamp();
        while (waits() && Volatile.Read(ref _inFlight) >= Most)
        {
            var left = _patience - Stopwatch.GetElapsedTime(since);
            if (left <= TimeSpan.Zero || !await _acknowledged.WaitAsync(left).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _timeouts);
                Reset();
                break;
            }
        }
        Interlocked.Increment(ref _inFlight);
    }

    /// <summary>The page has parsed a message.</summary>
    public void Acknowledge()
    {
        Interlocked.Increment(ref _acknowledgements);
        if (Interlocked.Decrement(ref _inFlight) < 0) Interlocked.Exchange(ref _inFlight, 0);
        if (_acknowledged.CurrentCount == 0) _acknowledged.Release();
    }

    /// <summary>The count starts again: the page is new, or is shown again, and whatever it had not acknowledged holds nothing back.</summary>
    public void Reset()
    {
        Interlocked.Exchange(ref _inFlight, 0);
        if (_acknowledged.CurrentCount == 0) _acknowledged.Release();
    }
}
