namespace Sic.Core.State;

/// <summary>
/// The keyboard as a close brings it to a pane. After a close the user did not ask for, what they type is still meant for the pane that went, and in
/// a shell it would run as a command: the pane then holds the keyboard itself, where no key reaches a program, until the user enters it. So does an
/// agent's that asks for a permission, which an Enter would give, but only for as long as it asks.
/// </summary>
public sealed class KeyboardHandover
{
    /// <summary>Whether the pane holds the keyboard it is given until the user enters it.</summary>
    public bool Waits { get; private set; }

    /// <summary>It waits for the question of the pane's agent alone: once that is no longer asked, the keyboard is the agent's (<see cref="Answered"/>).</summary>
    public bool ForQuestion { get; private set; }

    private bool _told;

    /// <param name="byUser">The user asked for the close: the pane has the keyboard at once.</param>
    /// <param name="shell">The pane is a shell with no agent of a team in it.</param>
    /// <param name="asks">The pane's agent has a permission question open.</param>
    public void Brought(bool byUser, bool shell, bool asks = false)
    {
        // One close says so more than once, and another may come while the pane holds the keyboard: that is the same wait.
        if (!Waits) _told = false;
        Waits = (shell || asks) && !byUser;
        ForQuestion = Waits && !shell;
    }

    /// <summary>The pane's agent has no permission question open. True when the pane held the keyboard for one: it goes to the agent now.</summary>
    public bool Answered()
    {
        if (!Waits || !ForQuestion) return false;
        End();
        return true;
    }

    /// <summary>A key came to the pane that holds the keyboard. True the first time in a wait: nothing seems to happen, so the window says why.</summary>
    public bool Tell()
    {
        if (!Waits || _told) return false;
        return _told = true;
    }

    /// <summary>The user pressed in the pane, and so entered it, unless a button took the press that is not its program's, as the find bar's and the header's: the wait stays as it was then.</summary>
    /// <param name="taken">A control took the press for itself.</param>
    /// <param name="enters">It was in the terminal or the placeholder.</param>
    public void Pressed(bool taken, bool enters) { if (!taken || enters) End(); }

    /// <summary>The user entered the pane, or another is the active one: the keyboard given to it next goes to its program.</summary>
    public void End() => Waits = ForQuestion = false;
}
