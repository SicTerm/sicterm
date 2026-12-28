namespace Sic.Core.Sessions.Runtime;

/// <summary>What the end of a run is to its pane (<see cref="RunExits.Ended"/>).</summary>
public enum RunExit
{
    /// <summary>The pane shows a later run by now: it is of nothing there.</summary>
    Stale,
    /// <summary>The pane shows it, but the next start has begun: it is told of only if that start comes to nothing (<see cref="RunExits.TakeUntold"/>).</summary>
    Kept,
    /// <summary>It is the pane's last run, and is told of now.</summary>
    Told
}

public static class RunKeyExits
{
    /// <summary>Whether what was made for <paramref name="run"/> is over once <paramref name="exited"/> has ended: that run is this one or a later one of the same pane. The end of an earlier one says nothing of it.</summary>
    public static bool EndedBy(this RunKey run, RunKey exited) => run.LiveId == exited.LiveId && run.Generation <= exited.Generation;
}

/// <summary>
/// The ends of a pane's runs, each kept with the run it is of. A program's last output, and its exit after it, can take until the pane is being started
/// again to come through, and is then neither the next run's exit nor its exit code. Used on the window's thread.
/// </summary>
public sealed class RunExits
{
    private RunKey _begun, _shown;
    private RunKey? _untold;

    /// <summary>The exit code of the run the pane shows; null while that has not ended.</summary>
    public int? Code { get; private set; }

    /// <summary>Whether no start was begun since <paramref name="run"/> was. One that is only prepared leaves it the last.</summary>
    public bool IsLast(RunKey run) => _begun == run;

    /// <summary>A start begins as <paramref name="run"/>. The terminal of the one before is there until <see cref="Show"/>.</summary>
    public void Begin(RunKey run) => (_begun, _untold) = (run, null);

    /// <summary>The terminal of the run before is gone, and that of the one begun last takes its place: nothing has ended there yet.</summary>
    public void Show() => (_shown, Code) = (_begun, null);

    /// <summary><paramref name="run"/> has ended with <paramref name="code"/>.</summary>
    public RunExit Ended(RunKey run, int code)
    {
        if (run.Generation < _shown.Generation) return RunExit.Stale;
        Code = code;
        if (IsLast(run)) return RunExit.Told;
        _untold = run;
        return RunExit.Kept;
    }

    /// <summary>The start begun last came to nothing: the run whose end was kept for that, once; null for none.</summary>
    public RunKey? TakeUntold()
    {
        var untold = _untold;
        _untold = null;
        return untold;
    }
}
