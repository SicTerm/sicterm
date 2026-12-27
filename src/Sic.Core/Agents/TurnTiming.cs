namespace Sic.Core.Agents;

/// <summary>How a turn is known to be going.</summary>
public enum TurnEvidence
{
    /// <summary>The agent says so itself (OSC 7501 <c>working</c>), so the turn's start is known.</summary>
    Reported,
    /// <summary>Its titles or its output say so; when the turn really began is not known, only since when it has been seen.</summary>
    Inferred
}

/// <summary>
/// How long an agent has been at the turn it is in, and when it last gave a sign of it, as <see cref="PresenceTracker.Timing"/>
/// last read them. Facts to show and nothing more: no state, chime or wake follows from them, and a long silence is not called
/// a hang, since agents are silent through long commands.
/// </summary>
/// <param name="WorkingSince">When the turn started, or with <see cref="TurnEvidence.Inferred"/>, when activity was first seen.</param>
/// <param name="LastActivityAt">When the latest output, telling title or status report came.</param>
public sealed record TurnTiming(DateTimeOffset WorkingSince, DateTimeOffset LastActivityAt, TurnEvidence Evidence)
{
    /// <summary>Activity this recent is "just now": an agent that streams would otherwise flicker between a second and none.</summary>
    public static readonly TimeSpan JustNow = TimeSpan.FromSeconds(5);

    /// <summary>"Working for 4m 12s · Last activity 38s ago", or "Activity observed for …" where the turn's start is not known.</summary>
    public string Words(DateTimeOffset now) =>
        (Evidence == TurnEvidence.Reported ? "Working for " : "Activity observed for ") + Elapsed(now - WorkingSince) + " · Last activity " + Ago(now - LastActivityAt);

    /// <summary>A length of time in its two largest units, in whole seconds passed: "42s", "4m 12s", "1h 5m". A clock set back reads as none.</summary>
    public static string Elapsed(TimeSpan time)
    {
        var seconds = Math.Max(0, (long)time.TotalSeconds);
        return seconds < 60 ? $"{seconds}s" : seconds < 3600 ? $"{seconds / 60}m {seconds % 60}s" : $"{seconds / 3600}h {seconds / 60 % 60}m";
    }

    /// <summary>How long ago something was: "just now", "38s ago", "2m 5s ago".</summary>
    public static string Ago(TimeSpan time) => time < JustNow ? "just now" : Elapsed(time) + " ago";
}
