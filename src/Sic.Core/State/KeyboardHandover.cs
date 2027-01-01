namespace Sic.Core.State;

/// <summary>
/// The keyboard as a close brings it to a pane. After a close the user did not ask for, what they type is still meant for the pane that went, and in
/// a shell it would run as a command: the pane then holds the keyboard itself, where no key reaches a program, until the user enters it.
/// </summary>
public sealed class KeyboardHandover
{
    /// <summary>Whether the pane holds the keyboard it is given until the user enters it.</summary>
    public bool Waits { get; private set; }

    /// <param name="byUser">The user asked for the close: the pane has the keyboard at once.</param>
    /// <param name="shell">The pane is a shell with no agent of a team in it.</param>
    public void Brought(bool byUser, bool shell) => Waits = shell && !byUser;

    /// <summary>The user entered the pane, or another is the active one: the keyboard given to it next goes to its program.</summary>
    public void End() => Waits = false;
}
