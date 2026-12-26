using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Sic.Rig;

namespace Sic.RigDriver;

/// <summary>
/// The driver's hold on the shared workspace (<c>--workspace</c>), from preparation through teardown (tests\Sic.Core.Tests links
/// this file too). Opening it takes a lease: the workspace folder is held open without delete sharing, so it cannot be renamed,
/// removed or replaced while the run lasts, and <see cref="RigRules.WorkspaceMarker"/> is held open for writing with read sharing
/// alone, so a second driver cannot take the same workspace (SicTerm's own check reads the marker's attributes, which a held file
/// still answers). Clearing and copying never go by path below the workspace: each entry is opened through the handle of the
/// folder it was listed in (NtCreateFile with a root directory), as itself even when it is a junction or link, checked by its
/// handle to be the very entry listed (its file id and kind) and no reparse point, and removed through that handle. Any junction,
/// link or name Windows would read as another (a trailing dot or space, a control character) stops the whole operation before
/// anything is removed; one that appears midway stops it there.
/// </summary>
internal sealed class RigWorkspace : IDisposable
{
    private readonly SafeFileHandle _root;
    private readonly SafeFileHandle _marker;
    private readonly ulong _markerId;

    /// <summary>The workspace's full path, as <see cref="RigRules.ResolveSafePath"/> gave it.</summary>
    public string Path { get; }

    private RigWorkspace(string path, SafeFileHandle root, SafeFileHandle marker, ulong markerId)
    {
        Path = path;
        _root = root;
        _marker = marker;
        _markerId = markerId;
    }

    /// <summary>
    /// Takes the lease on <paramref name="workspace"/>: a folder that does not exist yet is made (no junction or link at or above it,
    /// before or after) and marked; an empty one is marked; one that holds the marker is taken as it is (<see cref="Clear"/> empties
    /// it). A folder that holds anything else and no marker, a marker that is not one plain file of its own, a junction or link at or
    /// above it, or a marker another run holds: refused with an <see cref="InvalidOperationException"/>, nothing touched.
    /// </summary>
    public static RigWorkspace Open(string workspace) => Open(workspace, afterMarkerMade: null);

    /// <summary><see cref="Open(string)"/>, with <paramref name="afterMarkerMade"/> called once a new marker is written (the tests' stand-in for another process).</summary>
    internal static RigWorkspace Open(string workspace, Action? afterMarkerMade)
    {
        // Opened (and made, when missing) one folder at a time from the volume's root, through held handles: no path is parsed
        // twice, and a junction or link anywhere on the way stops it before anything is made beyond it.
        var root = OpenFolder(workspace, create: true, mustBeNew: false, "The workspace");
        try
        {
            var entries = List(root);
            SafeFileHandle? marker = null;
            var made = false;
            try
            {
                if (entries.Count == 0)
                {
                    marker = OpenRelative(root, RigRules.WorkspaceMarker, MarkerAccess, ShareRead, FileCreate, NonDirectoryFile, out var status);
                    ThrowIfFailed(status, "The workspace's marker could not be made");
                    made = true;
                    RandomAccess.Write(marker, "The isolated live test rig's shared workspace (tests\\Sic.RigDriver --workspace). Everything here but this file is removed before and after each run.\r\n"u8, 0);
                    afterMarkerMade?.Invoke();
                    // The folder was empty when it was looked at; anything that arrived since is someone else's, which the marker must
                    // never claim: the folder is refused (and the marker taken back, below).
                    var now = List(root);
                    if (now.Count != 1 || !IsExactMarkerName(now[0].Name))
                        throw new InvalidOperationException("The workspace (" + workspace + ") was empty, but " + string.Join(", ", now.Where(entry => !IsExactMarkerName(entry.Name)).Select(entry => entry.Name))
                            + " arrived while it was being marked; the marker was taken back and nothing else touched.");
                }
                else
                {
                    // A name Windows would read as the marker's (a trailing dot or space) is never taken for it, nor left beside it.
                    if (entries.Any(entry => IsMarkerName(entry.Name) && !IsExactMarkerName(entry.Name)))
                        throw new InvalidOperationException("The workspace (" + workspace + ") holds an entry named like " + RigRules.WorkspaceMarker + " but not it; nothing in it was touched. Remove it by hand.");
                    if (!entries.Any(entry => IsExactMarkerName(entry.Name)))
                        throw new InvalidOperationException("The workspace (" + workspace + ") holds files but no " + RigRules.WorkspaceMarker + ", so the rig did not make it; nothing in it was touched. Name an empty or new folder.");
                    marker = OpenRelative(root, RigRules.WorkspaceMarker, MarkerAccess, ShareRead, FileOpen, NonDirectoryFile, out var status);
                    if (status == StatusSharingViolation) throw new InvalidOperationException("Another run holds the workspace (" + workspace + "); runs that share a workspace go one at a time.");
                    ThrowIfFailed(status, "The workspace's marker could not be opened");
                }
                var info = Info(marker);
                if ((info.Attributes & (ReparsePointAttribute | DirectoryAttribute)) != 0) throw new InvalidOperationException("The workspace's " + RigRules.WorkspaceMarker + " is not a plain file.");
                if (info.Links != 1) throw new InvalidOperationException("The workspace's " + RigRules.WorkspaceMarker + " has other names (hard links); it is not the rig's own marker.");
                // The marker held is the very entry the workspace lists under its name.
                var listed = List(root).Where(entry => IsMarkerName(entry.Name)).ToList();
                if (listed.Count != 1 || !IsExactMarkerName(listed[0].Name)) throw new InvalidOperationException("The workspace holds an entry named like " + RigRules.WorkspaceMarker + " but not it; nothing in it was touched.");
                if (listed.Count != 1 || listed[0].Id != info.Id) throw new InvalidOperationException("The workspace's " + RigRules.WorkspaceMarker + " changed while it was opened.");
                if (made && List(root).Count != 1) throw new InvalidOperationException("The workspace (" + workspace + ") holds more than the marker just made.");
                return new RigWorkspace(workspace, root, marker, info.Id);
            }
            catch (Exception failure)
            {
                // A marker made here never outlives a lease that was not taken, whatever stopped it: it is taken back through the
                // handle that made it, and a marker that cannot be taken back is said, never left unmentioned.
                Exception? rollback = null;
                if (made)
                {
                    try { Delete(marker!, RigRules.WorkspaceMarker); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { rollback = exception; }
                }
                marker?.Dispose();
                if (rollback is not null)
                    throw new InvalidOperationException(failure.Message + " The marker just made could not be taken back either (" + rollback.Message + "); remove " + System.IO.Path.Combine(workspace, RigRules.WorkspaceMarker) + " by hand.", failure);
                throw;
            }
        }
        catch { root.Dispose(); throw; }
    }

    /// <summary>Whether the workspace holds anything but the marker the lease holds.</summary>
    public bool HoldsEntries() => List(_root).Any(entry => !IsHeldMarker(entry));

    /// <summary>
    /// Removes everything in the workspace but the marker, never the folder or the marker. The whole tree is looked through first
    /// (<see cref="Check"/>): when it holds a junction or link or an ambiguous name, nothing is removed. Each entry is then removed
    /// through its own handle (POSIX semantics, read-only ones included without their attributes ever being changed), and the
    /// marker is checked to be the one the lease holds, alone in the folder, at the end.
    /// </summary>
    public void Clear()
    {
        Check();
        foreach (var entry in List(_root))
            if (!IsHeldMarker(entry)) Remove(_root, entry);
        var left = List(_root);
        if (left.Count != 1 || !IsHeldMarker(left[0]))
            throw new IOException("The workspace still holds " + string.Join(", ", left.Where(entry => !IsHeldMarker(entry)).Select(entry => entry.Name)) + " after it was cleared, or its marker changed.");
    }

    /// <summary>
    /// Copies everything in the workspace but the marker into <paramref name="destination"/> (a new folder, made here), read through
    /// the same handles <see cref="Clear"/> uses; the whole tree is looked through first, and a junction or link stops the copy.
    /// </summary>
    public void RetainInto(string destination)
    {
        Check();
        // The folder above it must exist (the run folder); the folder itself must not. Both reached one folder at a time through held
        // handles, never by path, and every folder and file in the copy is made through its own parent's handle.
        using var target = OpenFolder(destination, create: true, mustBeNew: true, "The folder for the kept workspace");
        foreach (var entry in List(_root))
            if (!IsHeldMarker(entry)) Copy(_root, entry, target, entry.Name);
    }

    /// <summary>
    /// Gives the workspace up for good when what is in it could not be kept: the marker is removed (through the handle the lease
    /// holds), so the folder holds files but no marker, and no later run clears it until someone has looked.
    /// </summary>
    public void Abandon() => Delete(_marker, RigRules.WorkspaceMarker);

    /// <summary>
    /// The whole tree, looked through without removing anything: every entry opened through its folder's handle and checked; an
    /// <see cref="InvalidOperationException"/> at the first junction, link, ambiguous name or entry that is not what was listed.
    /// </summary>
    public void Check()
    {
        foreach (var entry in List(_root))
        {
            if (IsHeldMarker(entry)) continue;
            if (IsMarkerName(entry.Name)) throw new InvalidOperationException("The workspace lists " + RigRules.WorkspaceMarker + " as another entry than the marker it holds.");
            Walk(_root, entry, "", (_, _, _) => { });
        }
    }

    public void Dispose()
    {
        _marker.Dispose();
        _root.Dispose();
    }

    private bool IsHeldMarker(Entry entry) => IsExactMarkerName(entry.Name) && entry.Id == _markerId;

    private static bool IsExactMarkerName(string name) => string.Equals(name, RigRules.WorkspaceMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>The marker's name exactly (case aside), or a name Windows would read as it (trailing dots or spaces).</summary>
    private static bool IsMarkerName(string name) => string.Equals(name.TrimEnd('.', ' '), RigRules.WorkspaceMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>Why a name listed in the workspace is refused, or null: never one Windows would read as another, nor one with a control character.</summary>
    internal static string? CheckName(string name)
    {
        if (name.Length == 0) return "an empty name";
        if (name.EndsWith('.') || name.EndsWith(' ')) return "a name ending in a dot or space (" + name + "), which Windows reads as another";
        if (name.Any(character => character < ' ')) return "a name with a control character";
        if (name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0) return "a name with a character Windows names never hold (" + name + ")";
        return null;
    }

    // ---- the walk ----

    /// <summary>
    /// Opens <paramref name="entry"/> through <paramref name="parent"/>, checks it, calls <paramref name="visit"/> (with the open
    /// handle, the entry and its relative path), and for a folder walks its entries first, depth first.
    /// </summary>
    private static void Walk(SafeFileHandle parent, Entry entry, string relative, Action<SafeFileHandle, Entry, string> visit, uint access = ReadAttributes | Synchronize,
        string owner = "The workspace", bool unlink = false)
    {
        var path = relative.Length == 0 ? entry.Name : relative + "\\" + entry.Name;
        using var handle = OpenEntry(parent, entry, path, access, owner, unlink);
        // A junction or link (taken only with unlink) is visited as itself, never walked into.
        if (entry.IsDirectory && (entry.Attributes & ReparsePointAttribute) == 0)
            foreach (var child in List(handle)) Walk(handle, child, path, visit, access, owner, unlink);
        visit(handle, entry, path);
    }

    // ---- the run folder ----

    /// <summary>
    /// Makes the run folder <paramref name="run"/> (new, never one already there) and <paramref name="children"/> in it, each
    /// through the handle of the folder above it (FILE_CREATE, OBJ_DONT_REPARSE; missing folders above made the same way), and
    /// answers its file id read from the very handle that made it.
    /// </summary>
    public static ulong CreateRunFolder(string run, IEnumerable<string> children)
    {
        using var folder = OpenFolder(run, create: true, mustBeNew: true, "The run folder");
        var id = Info(folder).Id;
        foreach (var name in children)
        {
            using var child = OpenRelative(folder, name, ListDirectory | ReadAttributes | Synchronize, ShareRead | ShareWrite, FileCreate, DirectoryFile, out var status, dontReparse: true);
            ThrowIfFailed(status, "The run folder's " + name + " could not be made");
        }
        return id;
    }

    /// <summary>The file id of <paramref name="folder"/>, reached as <see cref="OpenFolder"/> reaches it.</summary>
    public static ulong FolderId(string folder)
    {
        using var handle = OpenFolder(folder, create: false, mustBeNew: false, "The run folder");
        return Info(handle).Id;
    }

    /// <summary>
    /// Removes the run folder <paramref name="run"/> through handles, never by path: reached one folder at a time with
    /// OBJ_DONT_REPARSE (a junction or link on the way stops it), refused unless its file id is <paramref name="id"/> (the folder
    /// the run made), and each entry removed through its parent's handle, a junction or link as itself, never followed.
    /// <paramref name="kept"/>, a name in it, is removed last: with <paramref name="removeKept"/> false, not at all; with it true,
    /// only once the run folder itself is open for deletion, so a folder something holds without delete sharing stops it before
    /// the kept entry is touched. <paramref name="keptTouched"/> says whether its removal began.
    /// </summary>
    public static void RemoveRunFolder(string run, ulong id, string? kept, bool removeKept, out bool keptTouched)
    {
        keptTouched = false;
        using var folder = OpenFolder(run, create: false, mustBeNew: false, "The run folder", removeKept ? Delete_ : 0);
        if (Info(folder).Id != id) throw new InvalidOperationException("The run folder (" + run + ") is not the folder the run made; nothing in it was removed.");
        bool IsKept(Entry entry) => kept is not null && string.Equals(entry.Name, kept, StringComparison.OrdinalIgnoreCase);
        foreach (var entry in List(folder))
            if (!IsKept(entry)) RemoveTree(folder, entry);
        if (!removeKept)
        {
            if (List(folder).Any(entry => !IsKept(entry))) throw new IOException("The run folder (" + run + ") still holds entries after they were removed.");
            return;
        }
        foreach (var entry in List(folder))
        {
            // The kept entry counts as touched only once a deletion in it begins: an entry that cannot even be opened (held without
            // delete sharing) leaves it whole.
            var began = false;
            try { RemoveTree(folder, entry, () => began = true); }
            finally { keptTouched |= began && IsKept(entry); }
        }
        if (List(folder).Count != 0) throw new IOException("The run folder (" + run + ") still holds entries after they were removed.");
        Delete(folder, run);
    }

    private static void RemoveTree(SafeFileHandle parent, Entry entry, Action? beforeDelete = null) =>
        Walk(parent, entry, "", (handle, _, path) => { beforeDelete?.Invoke(); Delete(handle, path); }, Delete_ | ReadAttributes | Synchronize, "The run folder", unlink: true);

    private static void Remove(SafeFileHandle parent, Entry entry) =>
        Walk(parent, entry, "", (handle, _, path) => Delete(handle, path), Delete_ | ReadAttributes | Synchronize);

    /// <summary>
    /// The entry and all beneath it, copied into <paramref name="destination"/> (a held folder handle): each folder and file made
    /// new through its parent's handle (never a path, never over anything there), each file read through its own handle.
    /// </summary>
    private static void Copy(SafeFileHandle parent, Entry entry, SafeFileHandle destination, string path)
    {
        using var source = OpenEntry(parent, entry, path, ReadData | ReadAttributes | Synchronize);
        using var made = OpenRelative(destination, entry.Name, entry.IsDirectory ? ListDirectory | ReadAttributes | Synchronize : WriteData | ReadAttributes | Synchronize,
            ShareRead, FileCreate, entry.IsDirectory ? DirectoryFile : NonDirectoryFile, out var status, dontReparse: true);
        ThrowIfFailed(status, "The kept copy of " + path + " could not be made");
        if (entry.IsDirectory)
        {
            foreach (var child in List(source)) Copy(source, child, made, path + "\\" + child.Name);
            return;
        }
        var buffer = new byte[81920];
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(source, buffer, offset)) > 0) { RandomAccess.Write(made, buffer.AsSpan(0, read), offset); offset += read; }
    }

    /// <summary>
    /// <paramref name="folder"/> (a full drive path) opened one part at a time from its volume's root, each through the handle of
    /// the one above it (NtCreateFile with OBJ_DONT_REPARSE and FILE_OPEN_REPARSE_POINT), each held without delete sharing until the
    /// next is open, so none can be renamed or replaced on the way; a junction, link or other reparse point at any part stops it.
    /// With <paramref name="create"/>, missing folders are made the same way; with <paramref name="mustBeNew"/>, the last must be made
    /// here, never one already there. Only a fixed local drive of its own (never subst or a share) is taken.
    /// </summary>
    private static SafeFileHandle OpenFolder(string folder, bool create, bool mustBeNew, string what, uint lastAccess = 0)
    {
        if (folder.Length < 3 || !char.IsAsciiLetter(folder[0]) || folder[1] != ':' || folder[2] != '\\') throw new InvalidOperationException(what + " (" + folder + ") is not a full drive path.");
        try { RigRules.CheckLocalDrive(folder[..2].ToUpperInvariant(), what, folder); }
        catch (ArgumentException exception) { throw new InvalidOperationException(exception.Message); }
        var parts = folder[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new InvalidOperationException(what + " (" + folder + ") is a drive's root.");
        var current = OpenPath(folder[..3]);
        try
        {
            for (var i = 0; i < parts.Length; i++)
            {
                if (CheckName(parts[i]) is not null || parts[i] is "." or "..") throw new InvalidOperationException(what + " (" + folder + ") has " + (CheckName(parts[i]) ?? "a . or .. part") + ".");
                var last = i == parts.Length - 1;
                var disposition = !create ? FileOpen : last && mustBeNew ? FileCreate : FileOpenIf;
                var next = OpenRelative(current, parts[i], ListDirectory | ReadAttributes | Synchronize | Traverse | (last ? lastAccess : 0), ShareRead | ShareWrite, disposition, DirectoryFile, out var status, dontReparse: true);
                try
                {
                    if (status == StatusReparsePointEncountered) throw new InvalidOperationException(what + " (" + folder + ") is at or under a junction or link, at " + parts[i] + ".");
                    if (status == StatusObjectNameCollision) throw new InvalidOperationException(what + " exists already: " + folder);
                    if (status is StatusNotADirectory) throw new InvalidOperationException(what + " (" + folder + ") runs through a file, not a folder, at " + parts[i] + ".");
                    ThrowIfFailed(status, what + " (" + folder + ") could not be opened at " + parts[i]);
                    var info = Info(next);
                    if ((info.Attributes & ReparsePointAttribute) != 0) throw new InvalidOperationException(what + " (" + folder + ") is at or under a junction or link, at " + parts[i] + ".");
                    if ((info.Attributes & DirectoryAttribute) == 0) throw new InvalidOperationException(what + " (" + folder + ") is not a folder.");
                }
                catch { next.Dispose(); throw; }
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    /// <summary>
    /// The entry opened through its folder's handle, as itself even if it is now a junction or link, with the kind it was listed
    /// as; refused unless its name is plain, it is no reparse point, and its file id is the one listed. Directories are held
    /// without delete sharing, so nothing renames or replaces them while they are walked.
    /// </summary>
    private static SafeFileHandle OpenEntry(SafeFileHandle parent, Entry entry, string path, uint access, string owner = "The workspace", bool unlink = false)
    {
        var listedLink = (entry.Attributes & ReparsePointAttribute) != 0;
        if (CheckName(entry.Name) is { } refused) throw new InvalidOperationException(owner + " holds " + refused + " at " + path + "; nothing in it was changed. Remove it by hand.");
        if (listedLink && !unlink) throw new InvalidOperationException(owner + " holds a junction or link (" + path + "); nothing more in it was changed. Remove it by hand.");
        var handle = OpenRelative(parent, entry.Name, access | (entry.IsDirectory ? ListDirectory : 0), ShareRead | ShareWrite,
            FileOpen, entry.IsDirectory ? DirectoryFile : NonDirectoryFile, out var status);
        try
        {
            if (status is StatusObjectNameNotFound or StatusNotADirectory or StatusFileIsADirectory)
                throw new InvalidOperationException(owner + "'s " + path + " changed while it was cleared; nothing more in it was changed.");
            ThrowIfFailed(status, owner + "'s " + path + " could not be opened");
            var info = Info(handle);
            var isLink = (info.Attributes & ReparsePointAttribute) != 0;
            if (isLink && !unlink) throw new InvalidOperationException(owner + " holds a junction or link (" + path + "); nothing more in it was changed. Remove it by hand.");
            if (info.Id != entry.Id || isLink != listedLink || ((info.Attributes & DirectoryAttribute) != 0) != entry.IsDirectory)
                throw new InvalidOperationException(owner + "'s " + path + " is not the entry that was listed; nothing more in it was changed.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    /// <summary>Removes the entry the handle holds: POSIX semantics, read-only attribute ignored rather than cleared.</summary>
    private static void Delete(SafeFileHandle handle, string path)
    {
        var flags = DispositionDelete | DispositionPosixSemantics | DispositionIgnoreReadOnly;
        if (SetFileInformationByHandle(handle, FileDispositionInfoEx, ref flags, sizeof(uint))) return;
        var error = Marshal.GetLastWin32Error();
        if (error is 87 or 50 or 1)
        {
            // A file system without FileDispositionInfoEx (FAT): the plain delete, which a read-only entry refuses. Its attributes are never changed here.
            byte delete = 1;
            if (SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, 1)) return;
            error = Marshal.GetLastWin32Error();
        }
        throw new IOException("The workspace's " + path + " could not be removed: " + new Win32Exception(error).Message);
    }

    // ---- listing a folder by its handle ----

    private readonly record struct Entry(string Name, uint Attributes, ulong Id)
    {
        public bool IsDirectory => (Attributes & DirectoryAttribute) != 0;
    }

    /// <summary>The folder's entries (FILE_ID_BOTH_DIR_INFO), read from its handle, without . and ..</summary>
    private static List<Entry> List(SafeFileHandle folder)
    {
        var entries = new List<Entry>();
        var buffer = new byte[64 * 1024];
        var restart = true;
        while (true)
        {
            if (!GetFileInformationByHandleEx(folder, restart ? FileIdBothDirectoryRestartInfo : FileIdBothDirectoryInfo, buffer, (uint)buffer.Length))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 18) return entries;   // ERROR_NO_MORE_FILES
                throw new IOException("A workspace folder could not be listed: " + new Win32Exception(error).Message);
            }
            restart = false;
            var offset = 0;
            while (true)
            {
                var next = BitConverter.ToInt32(buffer, offset);
                var attributes = BitConverter.ToUInt32(buffer, offset + 56);
                var nameBytes = BitConverter.ToInt32(buffer, offset + 60);
                var id = BitConverter.ToUInt64(buffer, offset + 96);
                var name = System.Text.Encoding.Unicode.GetString(buffer, offset + 104, nameBytes);
                if (name is not ("." or "..")) entries.Add(new Entry(name, attributes, id));
                if (next == 0) break;
                offset += next;
            }
        }
    }

    // ---- handles ----

    private readonly record struct HandleInfo(uint Attributes, uint Links, ulong Id);

    private static HandleInfo Info(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new IOException("A workspace entry could not be read: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        return new HandleInfo(info.FileAttributes, info.NumberOfLinks, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
    }

    /// <summary>The workspace folder by its path (extended-length, so no name in it is normalized), as itself, held without delete sharing.</summary>
    private static SafeFileHandle OpenPath(string folder)
    {
        var handle = CreateFileW(@"\\?\" + folder, ListDirectory | ReadAttributes | Synchronize, ShareRead | ShareWrite, 0, 3 /* OPEN_EXISTING */,
            0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */ | 0x00200000 /* FILE_FLAG_OPEN_REPARSE_POINT */, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException("The workspace (" + folder + ") could not be opened: " + new Win32Exception(error).Message);
        }
        return handle;
    }

    /// <summary>
    /// <paramref name="name"/> opened through <paramref name="parent"/>'s handle (NtCreateFile with a root directory): no path is
    /// parsed above it, no Win32 name rule applies to it, and a junction or link is opened as itself (FILE_OPEN_REPARSE_POINT).
    /// </summary>
    private static SafeFileHandle OpenRelative(SafeFileHandle parent, string name, uint access, uint share, uint disposition, uint options, out uint status, bool dontReparse = false)
    {
        var added = false;
        var buffer = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            parent.DangerousAddRef(ref added);
            Marshal.StructureToPtr(new UnicodeString { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2), Buffer = buffer }, unicode, false);
            var attributes = new ObjectAttributes
            {
                Length = (uint)Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(), ObjectName = unicode,
                Attributes = 0x40 /* OBJ_CASE_INSENSITIVE */ | (dontReparse ? 0x1000u /* OBJ_DONT_REPARSE */ : 0)
            };
            status = NtCreateFile(out var handle, access, ref attributes, out _, 0, 0x80 /* FILE_ATTRIBUTE_NORMAL */, share, disposition,
                options | 0x00200000 /* FILE_OPEN_REPARSE_POINT */ | 0x20 /* FILE_SYNCHRONOUS_IO_NONALERT */ | 0x4000 /* FILE_OPEN_FOR_BACKUP_INTENT */, 0, 0);
            return new SafeFileHandle(status == 0 ? handle : 0, ownsHandle: true);
        }
        finally
        {
            if (added) parent.DangerousRelease();
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void ThrowIfFailed(uint status, string what)
    {
        if (status == 0) return;
        throw new IOException(what + ": " + new Win32Exception((int)RtlNtStatusToDosError(status)).Message + " (NTSTATUS 0x" + status.ToString("X8") + ").");
    }

    private const uint ReadData = 0x1, ListDirectory = 0x1, WriteData = 0x2, Traverse = 0x20, ReadAttributes = 0x80, Delete_ = 0x10000, Synchronize = 0x100000;
    private const uint MarkerAccess = ReadData | WriteData | ReadAttributes | Delete_ | Synchronize;
    private const uint ShareRead = 0x1, ShareWrite = 0x2;
    private const uint FileOpen = 1, FileCreate = 2, FileOpenIf = 3;
    private const uint DirectoryFile = 0x1, NonDirectoryFile = 0x40;
    private const uint DirectoryAttribute = 0x10, ReparsePointAttribute = 0x400;
    private const uint StatusSharingViolation = 0xC0000043, StatusObjectNameNotFound = 0xC0000034, StatusNotADirectory = 0xC0000103, StatusFileIsADirectory = 0xC00000BA;
    private const uint StatusReparsePointEncountered = 0xC000050B, StatusObjectNameCollision = 0xC0000035;
    private const int FileDispositionInfo = 4, FileIdBothDirectoryInfo = 10, FileIdBothDirectoryRestartInfo = 11, FileDispositionInfoEx = 21;
    private const uint DispositionDelete = 0x1, DispositionPosixSemantics = 0x2, DispositionIgnoreReadOnly = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length; public ushort MaximumLength; public nint Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes { public uint Length; public nint RootDirectory; public nint ObjectName; public uint Attributes; public nint SecurityDescriptor; public nint SecurityQualityOfService; }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public nint Status; public nuint Information; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("ntdll.dll")] private static extern uint NtCreateFile(out nint handle, uint access, ref ObjectAttributes attributes, out IoStatusBlock status, nint allocationSize, uint fileAttributes, uint share, uint disposition, uint options, nint eaBuffer, uint eaLength);
    [DllImport("ntdll.dll")] private static extern uint RtlNtStatusToDosError(uint status);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, byte[] buffer, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref uint information, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref byte information, uint size);
}
