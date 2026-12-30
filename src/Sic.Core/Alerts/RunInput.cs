namespace Sic.Core.Alerts;

/// <summary>
/// When the user last sent anything to one run of a pane: a key, a paste, a click or the mouse moving over a program that follows it. Made anew with each run, so that
/// what they did in the one before says nothing of the next. By <paramref name="time"/>'s timestamps, which no change of the PC's clock moves. Used on one thread.
/// </summary>
public sealed class RunInput(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The timestamp of the last; null for never.</summary>
    public long? At { get; private set; }

    /// <summary>How long ago the last was; null for never.</summary>
    public TimeSpan? Since => At is { } at ? _time.GetElapsedTime(at) : null;

    /// <summary>The timestamp of the last Enter; null for never.</summary>
    public long? EnteredAt { get; private set; }

    /// <param name="enter">Whether it was an Enter (<see cref="Terminals.TerminalInput.Enter"/>).</param>
    public void Record(bool enter = false)
    {
        At = _time.GetTimestamp();
        if (enter) EnteredAt = At;
    }
}
