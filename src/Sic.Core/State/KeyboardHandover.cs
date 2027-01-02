namespace Sic.Core.State;

/// <summary>How a pane comes to be the active one: whether the user chose it, which alone ends a wait kept while another was (<see cref="KeyboardHandover.Reached"/>).</summary>
public enum PaneTurn
{
    /// <summary>SicTerm makes it so, as it opens, moves, zooms or closes panes and tabs.</summary>
    Passed,
    /// <summary>A press on its header, to drag it or for its menu, or the keyboard given to a control of it beside the terminal. What goes into the terminal ends the wait itself (<see cref="KeyboardHandover.End"/>).</summary>
    Pressed,
    /// <summary>SicTerm picked it for something else the user named, as a folder.</summary>
    Picked,
    /// <summary>The user chose the pane, or its tab.</summary>
    Chosen
}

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

    /// <summary>The pane that went is one whose session did not start, and not one its lead closed.</summary>
    public bool StartFailed { get; private set; }

    private bool _told;
    // The wait outlasted another pane being the active one, which only SicTerm's own moves let it.
    private bool _kept;

    /// <summary>What a key typed on the pane while it waits has the window say: what to do, then why.</summary>
    public (string Title, string Words) Notice => ("Click here to type",
        (StartFailed ? "The new session did not start" : "Your lead closed the pane you were in") + ", so SicTerm paused typing to keep it "
        + (ForQuestion ? "from answering this agent's question." : "out of this shell."));

    /// <param name="byUser">The user asked for the close: the pane has the keyboard at once.</param>
    /// <param name="shell">The pane is a shell with no agent of a team in it.</param>
    /// <param name="asks">The pane's agent has a permission question open.</param>
    /// <param name="startFailed">The pane goes because its session did not start.</param>
    /// <param name="keptIt">The pane is a shell that had the keyboard all along (<see cref="KeptByShell"/>): it keeps it.</param>
    public void Brought(bool byUser, bool shell, bool asks = false, bool startFailed = false, bool keptIt = false)
    {
        // One close says so more than once, and another may come while the pane holds the keyboard: that is the same wait.
        if (!Waits) _told = false;
        Waits = (shell ? !keptIt : asks) && !byUser;
        ForQuestion = Waits && !shell;
        StartFailed = startFailed;
        _kept = false;
    }

    /// <summary>
    /// Whether a pane beside one that goes kept the keyboard: the user asked for that one as a split of this pane, it did not start and never had the
    /// keyboard, and they type here still. What they type is meant for this pane then. In any other case it may be meant for the one that goes.
    /// </summary>
    /// <param name="splitFromIt">The pane that goes was to be a split of this one, asked for by the user, and did not start.</param>
    /// <param name="had">The pane that goes had the keyboard, or waited for it.</param>
    /// <param name="hasKeys">The keyboard is in this pane's terminal.</param>
    public static bool KeptByShell(bool splitFromIt, bool had, bool hasKeys) => splitFromIt && !had && hasKeys;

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

    /// <summary>Another pane is the active one. That ends the wait where the user went to that pane, and not where SicTerm showed its tab as it moved tabs.</summary>
    public void Left(bool byUser)
    {
        if (byUser) End();
        else _kept = Waits;
    }

    /// <summary>The pane is the active one again. Where the user chose it, or its tab, that ends a wait kept while another was; in any other case it waits on.</summary>
    /// <param name="movingTabs">SicTerm is moving tabs, or shows a pane it picked: a tab selected meanwhile is none the user chose.</param>
    public void Reached(PaneTurn by, bool movingTabs = false)
    {
        if (by == PaneTurn.Chosen && !movingTabs && _kept) End();
    }

    /// <summary>The user entered the pane, or went to another: the keyboard given to it next goes to its program.</summary>
    public void End() => Waits = ForQuestion = _kept = false;
}
