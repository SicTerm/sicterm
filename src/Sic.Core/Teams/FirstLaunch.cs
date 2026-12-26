namespace Sic.Core.Teams;

/// <summary>
/// The first launch of a sub-agent, and whether its process was begun: only from then on may its first request have run. The records are held on the
/// window's thread as SicTerm is to quit, and the process is made on a worker; whichever comes first here is what the other goes by.
/// </summary>
public sealed class FirstLaunch
{
    private const int Waiting = 0, Held = 1, Begun = 2;
    private int _state;

    /// <summary>Asked right before the process is made: false while it is held, and none is made then.</summary>
    public bool TryBegin() => Interlocked.CompareExchange(ref _state, Begun, Waiting) != Held;

    /// <summary>Holds it. True when its process was not begun, whatever its pane shows: its first request has not run, and will not while this holds.</summary>
    public bool Hold() => Interlocked.CompareExchange(ref _state, Held, Waiting) != Begun;

    /// <summary>SicTerm stays open: a launch that was held and has not been refused since may go on.</summary>
    public void Release() => Interlocked.CompareExchange(ref _state, Waiting, Held);
}
