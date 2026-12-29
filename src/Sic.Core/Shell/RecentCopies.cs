using System.Text;

namespace Sic.Core.Shell;

/// <summary>A reply copied a short while ago: its Markdown alone, from which every format is made again (<see cref="CleanCopy.Of"/>).</summary>
/// <param name="Id">Names it for as long as it is kept.</param>
/// <param name="Source">The conversation it is from, as the catalog names it.</param>
/// <param name="Agent">The agent's name.</param>
/// <param name="CopiedAt">When it was last copied.</param>
public sealed record RecentCopy(long Id, string Source, string Agent, string Markdown, DateTimeOffset CopiedAt)
{
    // A conversation's text is nobody's to log.
    public override string ToString() => nameof(RecentCopy) + " { " + Id + " }";
}

/// <summary>What became of a copy that was to be kept.</summary>
public enum RecentCopyOutcome
{
    Kept,
    /// <summary>The history is turned off.</summary>
    Off,
    /// <summary>It holds what is plainly a key, or could not be looked through for one.</summary>
    Secret,
    /// <summary>It is longer than one entry may be.</summary>
    TooLong,
    /// <summary>The conversation it is from is not known for certain, so it could not go with it.</summary>
    NoSource,
    /// <summary>The conversation it is from was deleted.</summary>
    Deleted
}

/// <summary>
/// The replies copied with Clean Copy in this window, newest first, to copy again in any format. They are in memory only and nothing of them is ever written: they
/// go when the window closes, when their conversation is deleted, thirty minutes after they were copied, or when the user clears them. Only an explicit copy of a
/// reply is recorded here, never a selection, a program's own copy or anything read from the clipboard.
/// </summary>
public sealed class RecentCopies : IDisposable
{
    public const int MostEntries = 8;
    /// <summary>The most bytes of UTF-8 one entry may have, and all of them together.</summary>
    public const int MostBytesEach = 128 * 1024, MostBytes = 512 * 1024;
    public static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(30);

    private readonly record struct Held(RecentCopy Copy, int Bytes, long Since);

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly List<Held> _held = [];
    /// <summary>The conversations deleted while the window is open: a copy that was under way then, or is made of what still shows of one, does not bring it back.</summary>
    private readonly HashSet<string> _deleted = new(StringComparer.Ordinal);
    private readonly ITimer _timer;
    private long _next;
    private bool _enabled = true, _closed;

    public RecentCopies(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        // So that an entry leaves memory when its time is up, not when somebody next looks.
        _timer = _time.CreateTimer(_ => { lock (_lock) Expire(); }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Whether copies are kept. Turned off, those there are go at once.</summary>
    public bool Enabled
    {
        get { lock (_lock) return _enabled; }
        set { lock (_lock) { _enabled = value; if (!value) Empty(); } }
    }

    /// <summary>What is kept now, newest first.</summary>
    public IReadOnlyList<RecentCopy> Entries { get { lock (_lock) { Expire(); return [.. _held.Select(held => held.Copy)]; } } }

    /// <summary>How many are in memory, without a look at the time.</summary>
    internal int InMemory { get { lock (_lock) return _held.Count; } }

    /// <summary>
    /// Keeps a reply that was just copied. The same text copied again is the entry it was, moved to the front. The oldest go when there are too many or too much.
    /// </summary>
    /// <param name="source">The conversation the text is from; null when that is not known for certain, and nothing is kept then, since its deletion could not take it away.</param>
    /// <param name="verdict">What <see cref="CleanCopy.Look"/> found in it: anything but <see cref="SecretVerdict.Clear"/> keeps nothing.</param>
    public RecentCopyOutcome Record(string? source, string agent, string markdown, SecretVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var bytes = Encoding.UTF8.GetByteCount(markdown);
        lock (_lock)
        {
            Expire();
            if (!_enabled || _closed) return RecentCopyOutcome.Off;
            if (verdict != SecretVerdict.Clear) return RecentCopyOutcome.Secret;
            if (source is null) return RecentCopyOutcome.NoSource;
            if (_deleted.Contains(source)) return RecentCopyOutcome.Deleted;
            if (bytes > MostBytesEach) return RecentCopyOutcome.TooLong;
            var before = _held.FindIndex(held => string.Equals(held.Copy.Markdown, markdown, StringComparison.Ordinal));
            var id = before >= 0 ? _held[before].Copy.Id : ++_next;
            if (before >= 0) _held.RemoveAt(before);
            _held.Insert(0, new(new(id, source, agent, markdown, _time.GetUtcNow()), bytes, _time.GetTimestamp()));
            while (_held.Count > MostEntries || _held.Sum(held => held.Bytes) > MostBytes) _held.RemoveAt(_held.Count - 1);
            Wait();
            return RecentCopyOutcome.Kept;
        }
    }

    /// <summary>The entry of that id; null once it is gone.</summary>
    public RecentCopy? Find(long id) => Entries.FirstOrDefault(copy => copy.Id == id);

    /// <summary>Drops what came from conversations that were deleted, and keeps nothing more from them until one is back (<see cref="Returned"/>).</summary>
    public void Forget(IReadOnlyCollection<string> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        lock (_lock) { _deleted.UnionWith(sources); _held.RemoveAll(held => sources.Contains(held.Copy.Source)); Wait(); }
    }

    /// <summary>Whether that conversation was deleted while the window is open.</summary>
    public bool IsDeleted(string source) { lock (_lock) return _deleted.Contains(source); }

    /// <summary>A conversation that was deleted was found in its agent's history again.</summary>
    public void Returned(string source) { lock (_lock) _deleted.Remove(source); }

    public void Clear() { lock (_lock) Empty(); }

    /// <summary>The window closes: everything goes, and nothing is kept from now on.</summary>
    public void Dispose()
    {
        lock (_lock) { _closed = true; Empty(); }
        _timer.Dispose();
    }

    private void Empty() { _held.Clear(); Wait(); }

    private void Expire()
    {
        _held.RemoveAll(held => _time.GetElapsedTime(held.Since) >= KeptFor);
        Wait();
    }

    /// <summary>Sets the timer for the oldest entry's end.</summary>
    private void Wait()
    {
        if (_closed) return;
        var left = _held.Count == 0 ? Timeout.InfiniteTimeSpan : KeptFor - _time.GetElapsedTime(_held.Min(held => held.Since));
        _timer.Change(left != Timeout.InfiniteTimeSpan && left < TimeSpan.Zero ? TimeSpan.Zero : left, Timeout.InfiniteTimeSpan);
    }
}
