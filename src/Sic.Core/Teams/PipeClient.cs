using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sic.Core.Teams;

/// <summary>Which process is at the other end of a named pipe's connection, by Windows' word.</summary>
public static class PipeClient
{
    /// <summary>The process that opened the connection; null for another kind of stream, and where Windows does not say.</summary>
    public static int? ProcessOf(Stream stream)
    {
        if (!OperatingSystem.IsWindows() || stream is not NamedPipeServerStream pipe) return null;
        try { return GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var process) && process is > 0 and <= int.MaxValue ? (int)process : null; }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException) { return null; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint process);
}
