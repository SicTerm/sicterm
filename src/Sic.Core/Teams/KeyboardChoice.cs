namespace Sic.Core.Teams;

/// <summary>
/// Whether the user gave a pane the keyboard, now and as they last left it for another. Only a sub-agent needs it (<see cref="KeyboardGate"/>):
/// going back to one gives it the keyboard only when it was the user's as they left it and it has not been started since.
/// </summary>
public sealed class KeyboardChoice
{
    /// <summary>The user gave the pane the keyboard, and no other pane of its tab has been the active one since.</summary>
    public bool Chosen { get; set; }

    /// <summary>The pane was the user's choice when they last left it (<see cref="Leave"/>).</summary>
    public bool WhenLeft { get; private set; }

    /// <summary>The user goes on to another pane, before that one takes the choice.</summary>
    public void Leave() => WhenLeft = Chosen;

    /// <summary>The keyboard, which never left the pane though another was the active one, goes back to it: it is the user's choice again where it was as they left it.</summary>
    public void Return() => Chosen |= WhenLeft;

    /// <summary>
    /// The pane is started, or started again. What the user had chosen in it before is over, so it is not gone back to as theirs; the choice
    /// itself stands only when the start is the one they asked for in this pane.
    /// </summary>
    public void Start(bool asked)
    {
        WhenLeft = false;
        if (!asked) Chosen = false;
    }
}
