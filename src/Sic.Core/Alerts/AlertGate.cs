using Sic.Core.Agents;

namespace Sic.Core.Alerts;

/// <summary>
/// Which alert may sound now, of the two there are: an agent needs the user (<see cref="AttentionWatch"/>), or one is ready (<see cref="ReadyChime"/>).
/// Those that fall together sound once, and the need for the user goes first: it sounds over a ready chime, which never sounds over it.
/// Each has its own list in Settings → Alerts, whose None turns off that one alone (<see cref="AlertSounds"/>). The time is <paramref name="time"/>'s timestamps, which no change of the PC's clock moves.
/// </summary>
public sealed class AlertGate(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long? _attention, _last;

    /// <summary>Whether an agent's call may sound now; it then counts as having sounded.</summary>
    /// <param name="wanted">Settings → Alerts → Sound when an agent needs input is not None.</param>
    public bool Attention(bool wanted)
    {
        if (!wanted || !ReadyChime.MayRing(Since(_attention))) return false;
        _attention = _last = _time.GetTimestamp();
        return true;
    }

    /// <summary>Whether the ready chime may sound now; it then counts as having sounded.</summary>
    /// <param name="wanted">Settings → Alerts → Sound when an agent is ready is not None.</param>
    public bool Ready(bool wanted)
    {
        if (!wanted || !ReadyChime.MayRing(Since(_last))) return false;
        _last = _time.GetTimestamp();
        return true;
    }

    /// <summary>
    /// Whether a turn that ended out of view rings the ready chime: not where the agent stopped for the user or failed, which calls them by the other
    /// sound. With that one off, such an end rings as any other does.
    /// </summary>
    public static bool RingsReady(PaneState ended, bool attentionWanted) => !attentionWanted || ended is not (PaneState.Blocked or PaneState.Error);

    /// <summary>The next sound rings whatever sounded before it, for verification.</summary>
    public void Reset() => _attention = _last = null;

    private TimeSpan? Since(long? timestamp) => timestamp is { } at ? _time.GetElapsedTime(at) : null;
}
