using Sic.Core.Terminals;

namespace Sic.Core.Teams;

/// <summary>
/// Whether the Enter of a lead's message may go to a sub-agent: by what its program has written, looked at right before the byte and from any thread, so a prompt that the window has not
/// been told of yet, or that only the screen shows (<see cref="AgyQuotaWatch"/>), is never answered by it.
/// </summary>
/// <param name="output">What the pane's program writes; null where nothing follows it.</param>
/// <param name="quota">For Antigravity, what tells its upgrade prompt on the screen.</param>
public sealed class EnterGuard(OutputWatch? output, AgyQuotaWatch? quota = null)
{
    private long _heard;

    /// <summary>The newest report the turns have been told of: that one, and those before, are theirs to judge (<see cref="ChildTurns.State"/>).</summary>
    public void Heard(PromptSnapshot newest) => Volatile.Write(ref _heard, newest.Version);

    /// <summary>A prompt waits there: one reported since, or an upgrade prompt on the screen as it is now.</summary>
    public bool Asks => output?.Prompt is { Waits: true } newest && newest.Version > Volatile.Read(ref _heard) || quota is not null && output?.Screen is { } drawn && quota.Asks(drawn.Lines());

    /// <summary>For the message's own Enter: no prompt waits, and there is no output left that nothing has read.</summary>
    public bool Free() => output is not { Held: true } && !Asks;

    /// <summary>
    /// For an Enter pressed again, which may find what the first one led to: nor did the last look see what may be an upgrade prompt (<see cref="AgyQuotaWatch.Showing"/>), nor is a frame
    /// half drawn that may become one. What looks like that prompt keeps this one back even where it was the agent's own words before: the prompt itself may have come in their place.
    /// </summary>
    public bool FreeAgain() => Free() && (quota is null || !quota.Showing
        && (output?.Screen?.Lines() is not { } drawn || drawn.Settled && AgyQuotaScreen.Read(drawn.Lines) is not { Menu: true }));
}
