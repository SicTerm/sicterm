namespace Sic.Core.Teams;

/// <summary>
/// Keeps an install, update or removal of Antigravity's plugin and the starts of Antigravity sessions out of each other's way: a session that starts during one would load the
/// old plugin, or half of the new, and hold its files open. A start waits for the change; a change does not wait for a start, it is refused, as it is with a session open.
/// Kept on the window's thread.
/// </summary>
public sealed class AgyPluginTurns
{
    private TaskCompletionSource? _change;
    private int _starts;

    /// <summary>The plugin is being changed.</summary>
    public bool Changing => _change is not null;

    /// <summary>A session is on its way to running.</summary>
    public bool Starting => _starts > 0;

    /// <summary>The turn of a change, until it is disposed; null while another change or a start is under way.</summary>
    public IDisposable? TryChange()
    {
        if (Changing || Starting) return null;
        var change = _change = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return new Turn(() => { _change = null; change.SetResult(); });
    }

    /// <summary>Ends once no change is under way.</summary>
    public async Task SettledAsync(CancellationToken stop = default)
    {
        // Another may have begun before this one's end was heard of.
        while (_change is { } change) await change.Task.WaitAsync(stop);
    }

    /// <summary>The turn of a start, from the end of any change until it is disposed, by when the session runs or did not start. Any number start at once.</summary>
    public async Task<IDisposable> StartAsync(CancellationToken stop = default)
    {
        await SettledAsync(stop);
        Interlocked.Increment(ref _starts);
        return new Turn(() => Interlocked.Decrement(ref _starts));
    }

    private sealed class Turn(Action end) : IDisposable
    {
        private Action? _end = end;
        public void Dispose() { var ends = _end; _end = null; ends?.Invoke(); }
    }
}
