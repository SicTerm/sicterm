namespace Sic.Core.Shell;

/// <summary>
/// Waits the live smoke makes for something that must not happen: a command that must stay unanswered for a while, a send that
/// must be held. Each waits out its whole window, as the check needs, but on the task itself rather than by looking at it again and
/// again, and comes back at once when the task ends early, which is the failure the check is for.
/// </summary>
public static class SmokeWait
{
    /// <summary>True when <paramref name="task"/> is still not finished once <paramref name="window"/> has passed; false as soon as it finishes.</summary>
    public static async Task<bool> StaysPendingAsync(Task task, TimeSpan window, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (window < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window), "A window cannot be negative.");
        if (task.IsCompleted) return false;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var deadline = Task.Delay(window, timer.Token);
        var first = await Task.WhenAny(task, deadline).ConfigureAwait(false);
        // The timer is let go of when the task came first, so nothing is left counting down.
        if (first == task) { await timer.CancelAsync().ConfigureAwait(false); return false; }
        cancellationToken.ThrowIfCancellationRequested();
        return !task.IsCompleted;
    }

    /// <summary>
    /// True when <paramref name="task"/> finishes within <paramref name="window"/>; false once the window has passed without it. The
    /// counterpart of <see cref="StaysPendingAsync"/>, for a wait that is meant to end.
    /// </summary>
    public static async Task<bool> FinishesWithinAsync(Task task, TimeSpan window, CancellationToken cancellationToken = default) =>
        !await StaysPendingAsync(task, window, cancellationToken).ConfigureAwait(false);
}
