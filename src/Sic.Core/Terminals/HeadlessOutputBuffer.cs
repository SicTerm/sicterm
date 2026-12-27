namespace Sic.Core.Terminals;

/// <summary>
/// A terminal's output kept for its page while the page has not loaded (a pane started in a tab that is not showing), handed
/// over whole when it has. Held to <see cref="Capacity"/>: past it the oldest chunks are let go, whole, never cut inside, so
/// what reaches the page is the newest output, as a scrollback would keep it, and a program's escape sequence is never split.
/// Safe to use from any thread: the output pump adds and the UI thread drains.
/// </summary>
public sealed class HeadlessOutputBuffer
{
    /// <summary>The most kept, counted in characters (the page messages are base64, one byte a character): 512 KB.</summary>
    public const int DefaultCapacity = 512 * 1024;

    private readonly Lock _gate = new();
    private readonly Queue<string> _chunks = new();
    private long _length, _dropped;

    public HeadlessOutputBuffer(int capacity = DefaultCapacity) => Capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));

    public int Capacity { get; }

    /// <summary>Characters held now.</summary>
    public long Length { get { lock (_gate) return _length; } }

    /// <summary>Whether any output has been let go since the last <see cref="Drain"/>.</summary>
    public bool Truncated { get { lock (_gate) return _dropped > 0; } }

    /// <summary>
    /// Keeps <paramref name="chunk"/>, letting go of the oldest chunks while more than <see cref="Capacity"/> is held. The newest
    /// chunk is always kept, even one larger than the capacity alone.
    /// </summary>
    public void Add(string chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if (chunk.Length == 0) return;
        lock (_gate)
        {
            _chunks.Enqueue(chunk);
            _length += chunk.Length;
            while (_length > Capacity && _chunks.Count > 1)
            {
                var oldest = _chunks.Dequeue();
                _length -= oldest.Length;
                _dropped += oldest.Length;
            }
        }
    }

    /// <summary>
    /// A kept page message, a JSON object, marked as the replay it is once the page is given it: its output came before, and was noted
    /// as it did, so the page must not report it as the agent's activity now (activity.ts).
    /// </summary>
    public static string AsReplay(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.EndsWith('}') ? message.Insert(message.Length - 1, ",\"replay\":true") : throw new ArgumentException("The message is not a JSON object.", nameof(message));
    }

    /// <summary>Everything held, oldest first, and how many characters were let go before it; the buffer is empty after.</summary>
    public (IReadOnlyList<string> Chunks, long Dropped) Drain()
    {
        lock (_gate)
        {
            var chunks = _chunks.ToArray();
            var dropped = _dropped;
            _chunks.Clear();
            _length = 0;
            _dropped = 0;
            return (chunks, dropped);
        }
    }
}
