namespace Sic.Core.Sessions;

/// <summary>
/// The Removes from SicTerm under way (<see cref="RemovedConversations"/>), for the close: each answered question is admitted, runs in
/// its turn (one at a time, so two never scan and delete over each other), and is kept until it finishes. <see cref="CloseAsync"/>
/// shuts admission before it takes the ones to wait for, in one step, so a question answered while the close waits deletes nothing
/// rather than running past the last save of the preferences.
/// </summary>
public sealed class RemovalGate
{
    private readonly object _lock = new();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly HashSet<Task<int>> _admitted = [];
    private bool _closed;

    /// <summary>Whether the gate is shut (<see cref="CloseAsync"/> was called).</summary>
    public bool Closed { get { lock (_lock) return _closed; } }

    /// <summary>
    /// Starts <paramref name="removal"/> in its turn, after any admitted before it, and returns it; null, with nothing started, once
    /// the gate is shut.
    /// </summary>
    public Task<int>? Admit(Func<Task<int>> removal)
    {
        lock (_lock)
        {
            if (_closed) return null;
            var task = InTurnAsync(removal);
            _admitted.Add(task);
            _ = task.ContinueWith(done => { lock (_lock) _admitted.Remove(done); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    private async Task<int> InTurnAsync(Func<Task<int>> removal)
    {
        await _turn.WaitAsync();
        try { return await removal(); }
        finally { _turn.Release(); }
    }

    /// <summary>
    /// Shuts the gate, then waits for every removal admitted before it, together, up to <paramref name="deadline"/>. True when all
    /// finished (a removal that failed has finished; its own caller reports it), false when the deadline came first.
    /// </summary>
    public async Task<bool> CloseAsync(TimeSpan deadline)
    {
        Task[] pending;
        lock (_lock)
        {
            _closed = true;
            pending = _admitted.Where(task => !task.IsCompleted).Select(task => (Task)task.ContinueWith(_ => { }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)).ToArray();
        }
        if (pending.Length == 0) return true;
        try { await Task.WhenAll(pending).WaitAsync(deadline); return true; }
        catch (TimeoutException) { return false; }
    }
}
