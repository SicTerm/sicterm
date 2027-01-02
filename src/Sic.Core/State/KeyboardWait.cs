namespace Sic.Core.State;

/// <summary>
/// The keyboard asked for a pane that has yet to load. A pane the user named has it as it loads unless something was given the keyboard since:
/// told by a count of such moves and not by what has it then, since the keyboard may have gone away and come back to the same control.
/// </summary>
public sealed class KeyboardWait
{
    // The count as the user named the pane; null when they did not.
    private long? _namedAt;

    /// <summary>Whether the keyboard waits for the pane.</summary>
    public bool Wanted { get; private set; }

    /// <param name="waits">False when the pane has loaded and is given the keyboard at once.</param>
    /// <param name="named">The user named the pane. Asked for again without that, a pane named before stays so.</param>
    /// <param name="takes">How many times something in the window has been given the keyboard.</param>
    public void Ask(bool waits, bool named, long takes)
    {
        Wanted = waits;
        if (!waits) _namedAt = null;
        else if (named) _namedAt = takes;
    }

    /// <summary>Whether the pane, now loaded, leaves the keyboard where it is.</summary>
    /// <param name="heldElsewhere">Something outside the panes and the tab strip has the keyboard: enough for a pane the user did not name.</param>
    public bool GivesWay(long takes, bool heldElsewhere) => _namedAt is { } at ? WentElsewhere(at, takes, inAnotherPane: false) : heldElsewhere;

    /// <summary>Whether the user went elsewhere while something they had asked of a pane was under way, at whose end it is given the keyboard: it is left where they are then.</summary>
    /// <param name="since">How many times something had been given the keyboard as it began.</param>
    /// <param name="takes">How many times by now.</param>
    /// <param name="inAnotherPane">Another pane, or another tab, is the active one. The keyboard of a terminal is no such take.</param>
    public static bool WentElsewhere(long since, long takes, bool inAnotherPane) => takes != since || inAnotherPane;

    public void Cancel()
    {
        Wanted = false;
        _namedAt = null;
    }
}
