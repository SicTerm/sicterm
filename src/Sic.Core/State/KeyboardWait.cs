namespace Sic.Core.State;

/// <summary>
/// The keyboard asked for a pane that has yet to load. A pane the user named has it as it loads unless something was given the keyboard since:
/// told by a count of such moves and not by what has it then, since the keyboard may have gone away and come back to the same control.
/// </summary>
public sealed class KeyboardWait
{
    // The count as the user named the pane; null when they did not.
    private long? _namedAt;
    // The pane had the keyboard and only gets it back.
    private bool _returns;

    /// <summary>Whether the keyboard waits for the pane.</summary>
    public bool Wanted { get; private set; }

    /// <param name="waits">False when the pane has loaded and is given the keyboard at once.</param>
    /// <param name="named">The user named the pane. Asked for again without that, a pane named before stays so.</param>
    /// <param name="takes">How many times something in the window has been given the keyboard.</param>
    /// <param name="returns">The pane had the keyboard, and only gets it back once it has loaded. Asked for again by anything else, it is no longer so.</param>
    public void Ask(bool waits, bool named, long takes, bool returns = false)
    {
        Wanted = waits;
        _returns = waits && returns;
        if (!waits) _namedAt = null;
        else if (named) _namedAt = takes;
    }

    /// <summary>Whether the pane, now loaded, leaves the keyboard where it is.</summary>
    /// <param name="heldElsewhere">Something outside the panes and the tab strip has the keyboard: enough for a pane the user did not name.</param>
    /// <param name="inAnotherPane">The keyboard is in another pane's terminal, which is no such take: a pane that only gets it back leaves it there. One the user named takes it from there.</param>
    public bool GivesWay(long takes, bool heldElsewhere, bool inAnotherPane = false) => _returns && inAnotherPane || (_namedAt is { } at ? WentElsewhere(at, takes, inAnotherPane: false) : heldElsewhere);

    /// <summary>Whether the user went elsewhere while something they had asked of a pane was under way, at whose end it is given the keyboard: it is left where they are then.</summary>
    /// <param name="since">How many times something had been given the keyboard as it began.</param>
    /// <param name="takes">How many times by now.</param>
    /// <param name="inAnotherPane">Another pane, or another tab, is the active one. The keyboard of a terminal is no such take.</param>
    public static bool WentElsewhere(long since, long takes, bool inAnotherPane) => takes != since || inAnotherPane;

    /// <summary>
    /// Whether the keyboard goes on to another pane as the browser that has it is taken out for a moment; else it goes back to that browser. A pane can be
    /// the active one without it, after a press on its header, and that alone takes it from nowhere.
    /// </summary>
    /// <param name="anotherIsActive">Another pane is the active one.</param>
    /// <param name="onItsWay">That pane is being given the keyboard: the zoom goes on to it, or the keyboard waits for it to load.</param>
    public static bool GoesOn(bool anotherIsActive, bool onItsWay) => anotherIsActive && onItsWay;

    public void Cancel()
    {
        Wanted = _returns = false;
        _namedAt = null;
    }
}
