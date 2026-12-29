namespace Sic.Core.State;

/// <summary>
/// Where the keyboard fell by itself. When the window gets the input back while nothing in it has the keyboard, WinUI gives it to the window's
/// first stop, or its last with Shift held: a control nobody chose, from which a pane still loading takes it. A tab shown in the same pass as it
/// was made leaves such a gap until its panes load, since its place on the strip cannot take the keyboard yet either. It falls too as the button
/// that has it leaves the window with its tab: WinUI passes it to the next stop, outside the tabs when a tab closes.
/// </summary>
public sealed class KeyboardFall
{
    // Where the keyboard fell, and what had it as it went to nothing: a window that loses the input reports that, though its control keeps the
    // keyboard and is reported given it again, from nothing, as the window gets the input back.
    private object? _on, _left;
    // What was last given the keyboard, and the pane it was in then.
    private object? _given, _pane;

    /// <summary>
    /// Notes the pane that what is given the keyboard is in. It must be known beforehand: as a tab's content leaves the window, the button in it
    /// that has the keyboard is cut off from its pane before WinUI passes the keyboard on.
    /// </summary>
    /// <param name="pane">Null for a control in no pane.</param>
    public void Given(object control, object? pane) => (_given, _pane) = (control, pane);

    /// <summary>The pane <paramref name="control"/> was in as it was given the keyboard; null when it was in none, or something else was given it last.</summary>
    public object? PaneOf(object? control) => control is not null && ReferenceEquals(_given, control) ? _pane : null;

    /// <summary>
    /// Whether what has the keyboard, in a pane of <paramref name="tab"/>, is leaving the window with that tab. A tab that closes is no longer
    /// listed, and none is selected as its content goes: both are null then, which is not the pane's tab being the one shown.
    /// </summary>
    /// <param name="tab">The tab the pane is in; null for one in no tab any more.</param>
    /// <param name="shown">The tab selected; null for none.</param>
    public static bool Leaves(object? tab, object? shown) => tab is null || !ReferenceEquals(tab, shown);

    /// <summary>The keyboard moves. It falls from what leaves the window with its tab, or from nothing, by no key or press, to an end of the window's stops.</summary>
    /// <param name="from">What had the keyboard; null for nothing.</param>
    /// <param name="to">What is given it; null for nothing, or for a window that loses the input.</param>
    /// <param name="programmatic">Neither a key nor a press moved it.</param>
    /// <param name="isEndStop">Whether a control is the window's first stop or its last; asked only when the rest holds.</param>
    /// <param name="leaving">What had the keyboard leaves the window with its tab (<see cref="Leaves"/>). WinUI passes it on in the state it was had in, Keyboard after a key, and to any stop, so neither counts.</param>
    public void Moved(object? from, object? to, bool programmatic, Func<object, bool> isEndStop, bool leaving = false)
    {
        // It is no move to another control, so where it fell stands; with nothing focused in truth, IsOn has nothing to match.
        if (to is null) { _left = from; return; }
        var returned = from is null && ReferenceEquals(to, _left);
        _left = null;
        if (returned && programmatic) return;
        _on = leaving || from is null && programmatic && isEndStop(to) ? to : null;
    }

    /// <summary>Whether the keyboard fell on <paramref name="focused"/> and has not moved since, nor been used there.</summary>
    public bool IsOn(object? focused) => focused is not null && ReferenceEquals(_on, focused);

    /// <summary>
    /// The user pressed <paramref name="focused"/>, or a key it acts on: from now on it has the keyboard on purpose. No move tells of it, since
    /// it had the keyboard already.
    /// </summary>
    /// <returns>Whether that gave it the keyboard: false when it was not where the keyboard fell.</returns>
    public bool Used(object? focused)
    {
        if (!IsOn(focused)) return false;
        _on = null;
        return true;
    }
}
