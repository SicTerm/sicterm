using System.Diagnostics;
using System.Runtime.InteropServices;
using Sic.Core.Agents;
using Sic.Core.Appearance;

namespace Sic.App;

/// <summary>
/// Trial only (December 3, 2026), removed before the release: how smoothly the window drags. Windows runs a drag of the
/// window, or a resize, in a modal loop on the UI thread, so whatever else runs there turns the drag into jumps. Each drag
/// writes one line to sic.log: how often the window moved and the longest waits between moves, how long Windows and
/// WinUI took over each move, the UI work SicTerm did meanwhile by kind (<see cref="DragTrace.Time"/>), and the setup it
/// happened in. Measurement only: nothing here changes what the window does.
/// </summary>
internal sealed partial class MainWindow
{
    private SubclassProcedure? _dragProcedure;
    private const nuint DragSubclassId = 0x5D7A;

    /// <summary>Installed last of the window's subclasses, so the time it measures around the rest covers them and WinUI's own handling.</summary>
    private void WatchDrags()
    {
        _dragProcedure = DragProcedure;
        if (!SetWindowSubclass(WinRT.Interop.WindowNative.GetWindowHandle(this), _dragProcedure, DragSubclassId, 0))
            Diagnostics.Log("drag trace: the window could not be watched");
    }

    private nint DragProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint reference)
    {
        switch (message)
        {
            case 0x0231: DragTrace.Enter(); break; // WM_ENTERSIZEMOVE
            case 0x0216: DragTrace.Move(sizing: false); break; // WM_MOVING
            case 0x0214: DragTrace.Move(sizing: true); break; // WM_SIZING
            case 0x0232: // WM_EXITSIZEMOVE
                if (DragTrace.Exit() is { } summary)
                {
                    try { Diagnostics.Log(summary + " | " + DragContext(window)); }
                    catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log(summary + " | context failed: " + exception.Message); }
                }
                TraceSeeThrough("after a drag");
                break;
            case 0x0046 or 0x0047 when DragTrace.Active: // WM_WINDOWPOSCHANGING, WM_WINDOWPOSCHANGED: Windows' and WinUI's handling of a move, timed
                var started = Stopwatch.GetTimestamp();
                var result = DefSubclassProc(window, message, wParam, lParam);
                DragTrace.Add(message == 0x0047 ? "window moved (WinUI and Windows)" : "window moving (WinUI and Windows)", started);
                return result;
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    /// <summary>What the drag happened in: the panes, the transparency, whether the window is layered, the display.</summary>
    private string DragContext(nint window)
    {
        var shown = SelectedHost?.Panes.Count ?? 0;
        var running = AllPanes.Count(pane => pane.IsRunning);
        var working = AllPanes.Count(pane => pane.IsRunning && pane.PresenceState == PaneState.Working);
        var layered = (GetWindowLongPtr(window, -20) & 0x80000) != 0;
        var dragFull = 0;
        SystemParametersInfo(0x0026, 0, ref dragFull, 0);
        var size = AppWindow.Size;
        var state = AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter ? presenter.State.ToString().ToLowerInvariant() : "other";
        return $"{shown} panes shown, {running} running, {working} working, {DragTrace.Streaming} streamed during it; chrome {_preferences.Chrome}, "
            + $"terminal opacity {TerminalOpacity.Effective(_preferences.Chrome, _preferences.TerminalOpacity)}, bar opacity {_preferences.BarOpacity}, "
            + $"backdrop {_backdrop.Style}{(_backdrop.ClearDrawn ? " (alpha composed)" : "")}, layered {(layered ? "yes" : "no")}; "
            + $"window {size.Width}x{size.Height} {state}, scale {GetDpiForWindow(window) * 100 / 96}%, display {RefreshRate(window)} Hz, "
            + $"contents while dragging {(dragFull != 0 ? "on" : "off")}";
    }

    /// <summary>The refresh rate of the display the window is on, or 0 when Windows does not say.</summary>
    private static uint RefreshRate(nint window)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(window, 2), ref info)) return 0;
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettings(info.Device, -1, ref mode) ? mode.DisplayFrequency : 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        internal uint Size;
        internal int Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string DeviceName;
        internal ushort SpecVersion, DriverVersion, Size, DriverExtra;
        internal uint Fields;
        internal int PositionX, PositionY;
        internal uint DisplayOrientation, DisplayFixedOutput;
        internal short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string FormName;
        internal ushort LogPixels;
        internal uint BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        internal uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    private delegate nint SubclassProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint reference);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowSubclass(nint window, SubclassProcedure procedure, nuint id, nuint reference);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumDisplaySettings(string device, int mode, ref DevMode devMode);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SystemParametersInfo(uint action, uint parameter, ref int value, uint winIni);
}

/// <summary>
/// Trial only, with MainWindow.DragTrace.cs: one drag's moves and the UI work timed during it. Everything here runs on the UI
/// thread (the window's messages and the work timed both do), so nothing is locked.
/// </summary>
internal static class DragTrace
{
    internal static bool Active { get; private set; }
    private static bool _sizing;
    private static long _started, _lastMove;
    private static readonly List<double> Gaps = [];
    private static readonly Dictionary<string, (int Count, double Total, double Longest)> Work = new(StringComparer.Ordinal);
    private static readonly HashSet<object> Streamed = [];

    /// <summary>The terminals that drew output during the drag.</summary>
    internal static int Streaming => Streamed.Count;

    internal static void Enter()
    {
        Active = true; _sizing = false;
        _started = _lastMove = Stopwatch.GetTimestamp();
        Gaps.Clear(); Work.Clear(); Streamed.Clear();
    }

    internal static void Move(bool sizing)
    {
        if (!Active) return;
        _sizing |= sizing;
        var now = Stopwatch.GetTimestamp();
        Gaps.Add(Stopwatch.GetElapsedTime(_lastMove, now).TotalMilliseconds);
        _lastMove = now;
    }

    /// <summary>Times a piece of UI work while a drag is on; outside a drag it costs a check.</summary>
    internal static Timing Time(string kind, object? streaming = null)
    {
        if (!Active) return default;
        if (streaming is not null) Streamed.Add(streaming);
        return new Timing(kind, Stopwatch.GetTimestamp());
    }

    internal static void Add(string kind, long started)
    {
        if (!Active) return;
        var took = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Work.TryGetValue(kind, out var sum);
        Work[kind] = (sum.Count + 1, sum.Total + took, Math.Max(sum.Longest, took));
    }

    /// <summary>The drag's line for sic.log; null for a click on the title bar, which enters the loop without moving.</summary>
    internal static string? Exit()
    {
        if (!Active) return null;
        Active = false;
        // The first gap is the wait from the press to the first move, not a move's; the rest are the drag's rhythm.
        var gaps = Gaps.Skip(1).Order().ToArray();
        if (gaps.Length < 5) return null;
        var seconds = Stopwatch.GetElapsedTime(_started, _lastMove).TotalSeconds;
        double At(double share) => gaps[Math.Min(gaps.Length - 1, (int)(gaps.Length * share))];
        var work = string.Join(", ", Work.OrderByDescending(item => item.Value.Total)
            .Select(item => $"{item.Key} {item.Value.Count}x {item.Value.Total:0} ms (longest {item.Value.Longest:0.0})"));
        return $"drag ({(_sizing ? "resize" : "move")}): {seconds:0.00} s, {gaps.Length + 1} moves, {(gaps.Length + 1) / Math.Max(seconds, 0.001):0}/s, "
            + $"gap median {At(0.5):0.0} ms, 95th {At(0.95):0.0} ms, longest {gaps[^1]:0.0} ms, over 16 ms {gaps.Count(gap => gap > 16)}, over 33 ms {gaps.Count(gap => gap > 33)}; "
            + $"UI work: {(work.Length > 0 ? work : "none timed")}";
    }

    internal readonly struct Timing(string? kind, long started) : IDisposable
    {
        public void Dispose() { if (kind is not null) Add(kind, started); }
    }
}
