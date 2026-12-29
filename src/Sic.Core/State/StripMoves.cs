namespace Sic.Core.State;

/// <summary>
/// Whether the keyboard came to a tab from the tab strip itself, as the arrow keys bring it, or was put there as the shown tab's content left the
/// window: WinUI then passes it to the strip's first stop and the TabView from there to the new tab, all in one pass of the UI thread. That tab is
/// the selected one by then, so a move along the strip to any other is the user's, whatever else the pass held. Only moves that are told of count,
/// and WinUI tells of none while another window has the input: a tab that has the keyboard after such a move has not come by it from the strip,
/// whatever the move before was.
/// </summary>
public sealed class StripMoves
{
    private bool _open, _began;
    // What was last given the keyboard, null for nothing, and what had it as it went to nothing: a window that loses the input reports that, and
    // that the same control is given it again, from nothing, as the window gets the input back.
    private object? _to, _left;

    /// <summary>The keyboard moves.</summary>
    /// <param name="from">What had the keyboard; null for nothing.</param>
    /// <param name="fromStrip">Whether that is on the tab strip.</param>
    /// <param name="to">What is given it; null for nothing, or for a window that loses the input.</param>
    /// <param name="toOtherTab">Whether that is a tab other than the selected one.</param>
    /// <returns>Whether this is the first move of a pass, which the caller ends (<see cref="EndPass"/>).</returns>
    public bool Moved(object? from, bool fromStrip, object? to, bool toOtherTab)
    {
        var first = !_open;
        _open = true;
        if (to is null)
        {
            // How it came to what has it stands until that has it back, unless it came there by a move that was not told of.
            _began = _began && ReferenceEquals(from, _to ?? _left);
            (_to, _left) = (null, from);
            return first;
        }
        var returned = from is null && ReferenceEquals(to, _left);
        // A move from off the strip decides for the rest of the pass, though the pass began on the strip: a tab gone back to at once is shown in the
        // pass its keyboard left the strip in.
        if (!returned) _began = fromStrip && (toOtherTab || first || _began);
        (_to, _left) = (to, null);
        return first;
    }

    /// <summary>The pass is over: a move after it is one of its own.</summary>
    public void EndPass() => _open = false;

    /// <summary>Whether <paramref name="focused"/>, a tab that has the keyboard, was given it from the strip.</summary>
    public bool Brought(object? focused) => focused is not null && _began && ReferenceEquals(_to, focused);
}
