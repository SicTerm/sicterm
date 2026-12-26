using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Sic.RigDriver;

/// <summary>A process with the words it was started with, as it has them itself.</summary>
internal sealed record ProcessWords(int Id, string Name, IReadOnlyList<string> Words);

/// <summary>Command lines on this PC, asked of Windows for one process at a time, and only of those SicTerm's job holds.</summary>
internal static class CommandLines
{
    /// <summary>The words of a process; null for one that has ended or cannot be asked.</summary>
    public static ProcessWords? Of(int id)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(id);
            return LineOf(process.Handle) is { Length: > 0 } line ? new(id, process.ProcessName, Split(line)) : null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception) { return null; }
    }

    private static string? LineOf(IntPtr process)
    {
        const int size = 128 * 1024;
        var buffer = Marshal.AllocHGlobal(size);
        // A UNICODE_STRING, and what it points at behind it.
        try { return NtQueryInformationProcess(process, ProcessCommandLineInformation, buffer, size, out _) != 0 ? null : Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, 8), (ushort)Marshal.ReadInt16(buffer) / 2); }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string[] Split(string line)
    {
        var words = CommandLineToArgvW(line, out var count);
        if (words == IntPtr.Zero) throw new Win32Exception();
        try { return [.. Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(words, i * IntPtr.Size)) ?? "")]; }
        finally { LocalFree(words); }
    }

    private const int ProcessCommandLineInformation = 60;

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int kind, IntPtr information, int length, out int needed);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string line, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
