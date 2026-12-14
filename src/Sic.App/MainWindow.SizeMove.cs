namespace Sic.App;

/// <summary>
/// The window held still for Windows' move-or-size loop (a drag by the title bar or an edge). Each move otherwise recorded the
/// placement and restarted the save's quiet timer, re-read the drag areas after the layout passes it caused, and let the
/// presence and blink timers draw tabs mid-drag. While the loop runs none of that happens: the placement is recorded once and
/// the drag areas read once when it ends, and the timers' ticks wait (the presence read after the drag catches up, since it
/// reads the state as it is then). Nothing a person can click is reachable during the loop, which holds the mouse.
/// </summary>
internal sealed partial class MainWindow
{
    private SizeMoveWatch? _sizeMoveWatch;
    private bool _inSizeMove;

    private void TrackSizeMove() => _sizeMoveWatch ??= new SizeMoveWatch(WinRT.Interop.WindowNative.GetWindowHandle(this), EnteredSizeMove, ExitedSizeMove);

    private void EnteredSizeMove() => _inSizeMove = true;

    private void ExitedSizeMove()
    {
        if (!_inSizeMove) return;
        _inSizeMove = false;
        if (_closing) return;
        RecordPlacement();
        QueueDragRegionsUpdate();
    }
}
