using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Sic.Core.Hosts;

namespace Sic.Core.Sessions;

/// <summary>
/// Which folder a path names: two paths of another host by their texts, and one of this machine's with junctions, symbolic links
/// and substituted drives followed to the folder they lead to.
/// </summary>
public static class FolderIdentity
{
    /// <summary>
    /// Whether two paths as <paramref name="host"/>, another host, writes them name the same folder: by their texts, compared exactly, since
    /// only that host can follow its links (<see cref="IHostRuntime.Resolve"/>).
    /// </summary>
    public static bool Same(HostTarget host, string? first, string? second) =>
        HostPath.TryCreate(host, first, out var one) && HostPath.TryCreate(host, second, out var other) && one == other;

    /// <summary>The full path without a trailing separator, or the path as given when it is not one.</summary>
    public static string Normalize(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    /// <summary>
    /// The folder's final path, links followed (GetFinalPathNameByHandle), without the
    /// <c>\\?\</c> prefix, or its real path on Linux; null for a folder that cannot be opened.
    /// </summary>
    public static string? Resolved(string path)
    {
        if (OperatingSystem.IsLinux()) return Bridges.LinuxNative.StatPath(path).Resolved;
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var handle = CreateFileW(Normalize(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) return null;
            var buffer = new char[512];
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length >= buffer.Length)
            {
                buffer = new char[length + 1];
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            }
            if (length == 0 || length >= buffer.Length) return null;
            var final = new string(buffer, 0, (int)length);
            if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) final = @"\\" + final[8..];
            else if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final[4..];
            return Path.TrimEndingDirectorySeparator(final);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    private const uint ReadAttributes = 0x80, ShareAll = 0x7, OpenExisting = 3, BackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
}
