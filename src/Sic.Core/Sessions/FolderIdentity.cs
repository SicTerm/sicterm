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
        Looked?.Invoke(path);
        if (OperatingSystem.IsLinux()) return Bridges.LinuxNative.StatPath(path).Resolved;
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var handle = CreateFileW(Normalize(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            return handle.IsInvalid ? null : FinalPath(handle);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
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

    /// <summary>
    /// Whether the file that is open stands at <paramref name="below"/> in <paramref name="folder"/> itself: reached there by no link, whatever the path it was opened by
    /// leads to since, and under no second name (a hard link), of which nothing tells which is its own. The way to the folder may be a link. Windows only; false elsewhere.
    /// </summary>
    internal static bool StandsIn(SafeFileHandle file, string folder, string below) => OperatingSystem.IsWindows()
        && Resolved(folder) is { } root && FinalPath(file) is { } at && string.Equals(at, Path.Join(root, below), StringComparison.OrdinalIgnoreCase)
        && GetFileInformationByHandle(file, out var known) && known.Links == 1;

    /// <summary>Whether the file that is open has a second name (a hard link), so that a change to it is one to another's file; so too where that cannot be told. Windows only; false elsewhere.</summary>
    internal static bool HasOtherNames(SafeFileHandle file) => OperatingSystem.IsWindows() && !(GetFileInformationByHandle(file, out var known) && known.Links == 1);

    /// <summary>The same of the file at <paramref name="path"/>, whoever holds it. False for one that is not there, or that cannot be looked at: nor can it be opened then.</summary>
    internal static bool HasOtherNames(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var handle = CreateFileW(Normalize(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        return !handle.IsInvalid && HasOtherNames(handle);
    }

    /// <summary>
    /// Opens the folder at <paramref name="path"/> itself, for its access rules to be read and, where the user may, written, so that nobody renames, replaces or removes it, or
    /// a folder on the way to it, until it is let go. Null where that cannot be had, and where a link or no folder is there, or a folder on the way is a link. Windows only.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static SafeFileHandle? HoldForAccess(string path)
    {
        // The right to list it is asked for since Windows goes by what is shared only where one to read, write or delete is.
        SafeFileHandle Open(uint access) => CreateFileW(Normalize(path), ListFolder | ReadAttributes | access, ShareReadWrite, IntPtr.Zero, OpenExisting, BackupSemantics | OpenLinkItself, IntPtr.Zero);
        var folder = Open(ReadRules | WriteRules);
        if (folder.IsInvalid) { folder.Dispose(); folder = Open(ReadRules); }
        try
        {
            if (!folder.IsInvalid && File.GetAttributes(folder) is var kind && kind.HasFlag(FileAttributes.Directory) && !kind.HasFlag(FileAttributes.ReparsePoint)
                && string.Equals(FinalPath(folder), Normalize(path), StringComparison.OrdinalIgnoreCase)) return folder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        folder.Dispose();
        return null;
    }

    /// <summary>Whether the drive a folder that is open is on keeps access rules, as NTFS and ReFS do and FAT32 and exFAT do not. So too where Windows does not say.</summary>
    internal static bool KeepsAccessRules(SafeFileHandle folder) => s_keepsRules.Value is { } told ? told()
        : !OperatingSystem.IsWindows() || !GetVolumeInformationByHandleW(folder, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var features, IntPtr.Zero, 0) || (features & PersistentAccessRules) != 0;

    /// <summary>A test's own answer in place of the drive's (<see cref="KeepsAccessRules"/>).</summary>
    internal static Func<bool>? KeepsRules { get => s_keepsRules.Value; set => s_keepsRules.Value = value; }
    private static readonly AsyncLocal<Func<bool>?> s_keepsRules = new();

    /// <summary>
    /// The folder at <paramref name="path"/> itself as its drive knows it, by the volume's serial number and the folder's id there: one that is renamed, or whose drive is away for a while,
    /// keeps them, and another in its place has others. Null where they cannot be read or no folder is there, and on a drive whose ids do not last, as on FAT32 and exFAT. Windows only.
    /// </summary>
    internal static string? IdOf(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var folder = CreateFileW(Normalize(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | OpenLinkItself, IntPtr.Zero);
        return !folder.IsInvalid && GetFileInformationByHandle(folder, out var known) && (known.Attributes & (uint)FileAttributes.Directory) != 0 && KeepsIds(folder)
            && GetFileInformationByHandleEx(folder, FileIdInfo, out var id, (uint)Marshal.SizeOf<FileId>()) ? $"{id.Volume:x16}-{id.Second:x16}{id.First:x16}" : null;
    }

    private static bool KeepsIds(SafeFileHandle folder) => s_lastingIds.Value is { } told ? told()
        : GetVolumeInformationByHandleW(folder, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var features, IntPtr.Zero, 0) && (features & OpensByFileId) != 0;

    /// <summary>A test's own answer in place of the drive's, whether its ids last (<see cref="IdOf"/>).</summary>
    internal static Func<bool>? LastingIds { get => s_lastingIds.Value; set => s_lastingIds.Value = value; }
    private static readonly AsyncLocal<Func<bool>?> s_lastingIds = new();

    /// <summary>A test's own ear for each path that is looked at on disk (<see cref="Resolved"/>).</summary>
    internal static Action<string>? Looked { get => s_looked.Value; set => s_looked.Value = value; }
    private static readonly AsyncLocal<Action<string>?> s_looked = new();

    /// <summary>
    /// Where a folder of this machine's leads (<see cref="Resolved"/>), one that is not there told by the nearest folder above it that is, and by where
    /// a link to nothing pointed. Null for a path that is no full one, and for one on a network or in a distribution, which is not looked at: that could hold the caller, or start it.
    /// </summary>
    internal static string? Followed(string? path) => Followed(path, 0);

    private static string? Followed(string? path, int links)
    {
        // Windows' own way to write a path of a drive outright (\\?\C:\).
        if (path is ['\\' or '/', '\\' or '/', '?' or '.', '\\' or '/', var letter, ':', '\\' or '/', ..] && char.IsAsciiLetter(letter)) path = path[4..];
        if (links > MostLinks || !WindowsFolders.CanProbe(path) || WindowsFolders.IsNetwork(path) || !Path.IsPathFullyQualified(path)) return null;
        var rest = "";
        for (var at = Normalize(path); at is not null; at = Path.GetDirectoryName(at))
        {
            if (Resolved(at) is { } found) return Path.Join(found, rest).TrimEnd(Path.DirectorySeparatorChar) is var whole && whole.EndsWith(':') ? whole + Path.DirectorySeparatorChar : whole;
            try { if (new DirectoryInfo(at).LinkTarget is { } target && Path.GetDirectoryName(at) is { } parent) return Followed(Path.Join(Path.Combine(parent, target), rest), links + 1); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            rest = Path.Join(Path.GetFileName(at), rest);
        }
        return null;
    }

    /// <summary>How many links to nothing are gone after, one leading to the next.</summary>
    private const int MostLinks = 8;

    private const uint ReadAttributes = 0x80, ShareAll = 0x7, OpenExisting = 3, BackupSemantics = 0x02000000;
    private const uint ListFolder = 0x1, ReadRules = 0x20000, WriteRules = 0x40000, ShareReadWrite = 0x3, OpenLinkItself = 0x00200000, PersistentAccessRules = 0x8, OpensByFileId = 0x01000000;
    private const int FileIdInfo = 18;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    /// <summary>BY_HANDLE_FILE_INFORMATION, of which only the kind and the count of names are used.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    /// <summary>FILE_ID_INFO: the volume's serial number, and the file's id there in its two halves.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FileId
    {
        public ulong Volume, First, Second;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out FileId information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr name, uint nameLength, IntPtr serial, IntPtr longestPart, out uint features, IntPtr system, uint systemLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
}
