using System.Runtime.InteropServices;

namespace Sic.App;

/// <summary>
/// Tells when Windows' move-or-size loop starts and ends for the window (WM_ENTERSIZEMOVE, WM_EXITSIZEMOVE): a drag by the
/// title bar or an edge, or the window menu's Move and Size. A subclass of its own, so it holds whatever else is subclassed.
/// </summary>
internal sealed class SizeMoveWatch : IDisposable
{
    private const uint EnterSizeMove = 0x0231, ExitSizeMove = 0x0232;
    private const nuint SubclassId = 0x51C8;
    private readonly nint _window;
    private readonly Action _entered, _exited;
    private readonly SubclassProcedure _procedure;
    private bool _attached;

    internal SizeMoveWatch(nint window, Action entered, Action exited)
    {
        _window = window; _entered = entered; _exited = exited; _procedure = Procedure;
        _attached = SetWindowSubclass(window, _procedure, SubclassId, 0);
        if (!_attached) Diagnostics.Log("size-move watch: the window could not be subclassed");
    }

    private nint Procedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint reference)
    {
        try
        {
            if (message == EnterSizeMove) _entered();
            else if (message == ExitSizeMove) _exited();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("size-move watch: " + exception.Message); }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (!_attached) return;
        _attached = false;
        RemoveWindowSubclass(_window, _procedure, SubclassId);
    }

    private delegate nint SubclassProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint reference);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowSubclass(nint window, SubclassProcedure procedure, nuint id, nuint reference);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RemoveWindowSubclass(nint window, SubclassProcedure procedure, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
