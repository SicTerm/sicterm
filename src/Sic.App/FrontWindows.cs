using System.Runtime.InteropServices;
using Sic.Core.Alerts;

namespace Sic.App;

/// <summary>Reads the window Windows has in front, and the processes' parents, for <see cref="FrontWindow.KeepsWatched"/>.</summary>
internal static class FrontWindows
{
    /// <summary>The window in front now, and what it is; <see cref="FrontWindow.None"/> with a handle of 0 when there is none.</summary>
    internal static (nint Handle, FrontWindow Window) Read()
    {
        var handle = GetForegroundWindow();
        if (handle == 0) return (0, FrontWindow.None);
        GetWindowThreadProcessId(handle, out var processId);
        var cloaked = DwmGetWindowAttribute(handle, CloakedAttribute, out var value, sizeof(int)) == 0 && value != 0;
        return (handle, new FrontWindow((int)processId, IsWindowVisible(handle), cloaked, IsIconic(handle)));
    }

    /// <summary>Every running process's parent, from one snapshot; empty when Windows gives none.</summary>
    internal static Dictionary<int, int> Parents()
    {
        var parents = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == -1) return parents;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                parents[(int)entry.ProcessId] = (int)entry.ParentProcessId;
        }
        finally { CloseHandle(snapshot); }
        return parents;
    }

    /// <summary>The process's name, for the log; its id when it has gone.</summary>
    internal static string ProcessName(int processId)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById(processId); return process.ProcessName; }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { return "process " + processId; }
    }

    private const uint SnapProcess = 0x2;
    private const int CloakedAttribute = 14;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size, Usage, ProcessId;
        internal nint DefaultHeapId;
        internal uint ModuleId, Threads, ParentProcessId;
        internal int PriorityClassBase;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string ExeFile;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint window);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
}
