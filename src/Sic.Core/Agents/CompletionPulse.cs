using Sic.Core.Appearance;

namespace Sic.Core.Agents;

/// <summary>
/// The one small pulse of a session's mark as its turn ends: the ring settles into a dot, and the dot swells once and is still. It is the
/// mark alone that moves, never an agent's icon nor anything that holds one.
/// </summary>
public static class CompletionPulse
{
    /// <summary>How long it takes, and the most it swells: a dot of 7 in a slot of 12 stays inside its slot.</summary>
    public static readonly TimeSpan Length = TimeSpan.FromMilliseconds(520);
    public const double Swell = 1.6;

    /// <summary>
    /// Whether to pulse. <paramref name="turnEnded"/> is a turn the user started that ended out of view (<see cref="PresenceTracker.TurnsEnded"/>):
    /// never one being watched, nor a launch or a resume settling. A session that stopped on a question or an error has a mark of its own
    /// for that and does not pulse, and nothing does while Windows' animations or SicTerm's are off.
    /// </summary>
    public static bool Wanted(bool turnEnded, PaneState now, string? motion, bool windowsAnimates) =>
        turnEnded && now is (PaneState.Done or PaneState.Attention) && windowsAnimates && MotionSetting.Resolve(motion);
}
