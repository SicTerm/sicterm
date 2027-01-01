namespace Sic.Core.State;

/// <summary>
/// The keyboard as a close brings it to a pane. After a close the user did not ask for, what they type is still meant for the pane that went, and in
/// a shell it would run as a command: the pane then holds the keyboard itself, where no key reaches a program, until the user enters it.
/// </summary>
public sealed class KeyboardHandover
{
    /// <summary>Whether the pane holds the keyboard it is given until the user enters it.</summary>
    public bool Waits { get; private set; }

    private bool _told;

    /// <param name="byUser">The user asked for the close: the pane has the keyboard at once.</param>
    /// <param name="shell">The pane is a shell with no agent of a team in it.</param>
    public void Brought(bool byUser, bool shell)
    {
        // One close says so more than once, and another may come while the pane holds the keyboard: that is the same wait.
        if (!Waits) _told = false;
        Waits = shell && !byUser;
    }

    /// <summary>A key came to the pane that holds the keyboard. True the first time in a wait: nothing seems to happen, so the window says why.</summary>
    public bool Tell()
    {
        if (!Waits || _told) return false;
        return _told = true;
    }

    /// <summary>The user entered the pane, or another is the active one: the keyboard given to it next goes to its program.</summary>
    public void End() => Waits = false;
}
