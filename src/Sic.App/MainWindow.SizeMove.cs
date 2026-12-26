using Sic.App.Controls;

namespace Sic.App;

/// <summary>
/// The window held still for Windows' move-or-size loop (a drag by the title bar or an edge). Each move otherwise recorded the
/// placement and restarted the save's quiet timer, re-read the drag areas after the layout passes it caused, and let the
/// presence and blink timers draw tabs mid-drag. While the loop runs none of that happens: the placement is recorded once and
/// the drag areas read once when it ends, and the timers' ticks wait (the presence read after the drag catches up, since it
/// reads the state as it is then). Nothing a person can click is reachable during the loop, which holds the mouse. The shown
/// tab's terminals refit once, when the loop ends, not at every pause of a drag by an edge: each refit resizes the
/// pseudoconsole, and an agent that draws inline (agy) prints its whole conversation again at each new width.
/// </summary>
internal sealed partial class MainWindow
{
    private SizeMoveWatch? _sizeMoveWatch;
    private bool _inSizeMove;
    // The tab whose terminals the loop holds, so the same ones are let go should another be selected meanwhile.
    private PaneCanvas? _sizeMoveHeld;

    private void TrackSizeMove() => _sizeMoveWatch ??= new SizeMoveWatch(WinRT.Interop.WindowNative.GetWindowHandle(this), EnteredSizeMove, ExitedSizeMove);

    private void EnteredSizeMove()
    {
        _inSizeMove = true;
        _sizeMoveHeld = SelectedHost?.Content;
        _sizeMoveHeld?.HoldPaneFits(true);
    }

    private void ExitedSizeMove()
    {
        _sizeMoveHeld?.HoldPaneFits(false);
        _sizeMoveHeld = null;
        if (!_inSizeMove) return;
        _inSizeMove = false;
        if (_closing) return;
        RecordPlacement();
        QueueDragRegionsUpdate();
    }

    // The tab whose terminals a drag by the panel's or Team Comms' edge holds.
    private PaneCanvas? _edgeHeld;

    /// <summary>
    /// The shown tab's terminals refit once, when a drag by <paramref name="edge"/> ends, as for a pane divider or the window's
    /// edge: the side panel's edge and Team Comms' resize the terminal area at every step, and agy clears its scrollback and
    /// prints its whole conversation again at each pseudoconsole resize (ESC[2J ESC[3J and the transcript, probed December 16,
    /// 2026). Wired after the edge's own Released handlers, so the refit takes the size they leave.
    /// </summary>
    private void HoldFitsWhileDragged(PaneSplitter edge)
    {
        edge.DragStarted += () =>
        {
            _edgeHeld?.HoldPaneFits(false);
            _edgeHeld = SelectedHost?.Content;
            _edgeHeld?.HoldPaneFits(true);
        };
        edge.Released += () =>
        {
            _edgeHeld?.HoldPaneFits(false);
            _edgeHeld = null;
        };
    }
}
