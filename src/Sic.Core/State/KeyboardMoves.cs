namespace Sic.Core.State;

/// <summary>
/// How often the user went to another control, told from every move of the keyboard. A start counts from when it is asked for, which may be long before
/// its pane runs, and in that time the keyboard also moves with no one going anywhere: into a menu or a dialog and back out of it, back to where it was as
/// the window gets the input again, and on from a control that is gone.
/// </summary>
public sealed class KeyboardMoves
{
    // What had the keyboard last, in no menu and no dialog; whether one of those has had it since.
    private object? _at;
    private bool _away;
    private Ask? _ask;

    public long Count { get; private set; }

    /// <param name="from">What had the keyboard; null for nothing.</param>
    /// <param name="to">What is given it; null for nothing, or for a window that loses the input.</param>
    /// <param name="inPopup">It is in a menu, a dialog or a flyout: the user comes back out of it, and it is no place they went to until they do.</param>
    /// <param name="takes">It is a control that keeps the keyboard from a pane, given it on purpose.</param>
    /// <param name="stands">Whether a control is still shown in the window.</param>
    public void Moved(object? from, object? to, bool inPopup, bool takes, Func<object, bool> stands)
    {
        if (to is null) return;
        if (inPopup) { _away = true; return; }
        var (at, away) = (_at, _away);
        (_at, _away) = (to, false);
        if (!takes || ReferenceEquals(to, at)) return;
        if (_ask is { } ask && ReferenceEquals(to, ask.Row)) { _ask = null; return; }
        // Passed on by WinUI: a menu or a dialog gives it back where it can, and to another control when the one it came from is gone.
        if (away ? at is null || !stands(at) : from is not null && !stands(from)) return;
        Count++;
    }

    /// <summary>
    /// A start was asked for with a press on <paramref name="row"/> that may not be over, as a double-click is not before its second release: the row may take
    /// the keyboard once more as it ends, which is part of asking. That holds for this one start, until it is disposed of, and no longer than the press.
    /// </summary>
    public IDisposable AskedFrom(object row) => _ask = new Ask(this, row);

    /// <summary>Another press or key begins: what comes of it is the user's.</summary>
    public void Pressed() => _ask = null;

    private sealed class Ask(KeyboardMoves moves, object row) : IDisposable
    {
        public object Row => row;
        public void Dispose() { if (ReferenceEquals(moves._ask, this)) moves._ask = null; }
    }

    /// <summary>The user used a control that the keyboard had only fallen on (<see cref="KeyboardFall.Used"/>).</summary>
    public void Used() => Count++;
}
