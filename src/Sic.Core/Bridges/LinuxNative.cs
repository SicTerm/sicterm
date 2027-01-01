using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Sic.Core.Hosts;

namespace Sic.Core.Bridges;

/// <summary>
/// The calls to glibc that <c>sic bridge</c> and <c>sic run</c> need and .NET has none of, for x86-64 alone, whose structures these are.
/// Nothing here is reached on Windows: every way in is behind <see cref="OperatingSystem.IsLinux"/>.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class LinuxNative
{
    // By the name glibc's own soname has: a plain libc.so, where there is one, is a linker's script.
    private const string Libc = "libc.so.6";

    private const int CurrentFolder = -100, NoFollowAt = 0x100, EmptyPath = 0x1000;
    private const int ReadOnly = 0, ReadWrite = 2, Create = 0x40, NoWait = 0x800, Folder = 0x10000, NoFollow = 0x20000, CloseOnExec = 0x80000;
    private const int HoldOnly = 0x200000; // O_PATH
    private const int LockShared = 1, LockExclusive = 2, LockNoWait = 4;
    private const int NoEntry = 2, Interrupted = 4, NoChild = 10, NoData = 61, NotSupported = 95;
    private const int SignalMaskSize = 128;

    public static uint UserId { get; } = geteuid();

    // ---- files ----

    /// <summary>What is at <paramref name="path"/> itself, a link not followed.</summary>
    public static unsafe UnixEntry Look(string path)
    {
        var entry = Stat(CurrentFolder, path, NoFollowAt);
        return entry.GroupWrites ? entry with { NoAccessList = IsAbsent(lgetxattr(path, AccessList, null, 0)) } : entry;
    }

    /// <summary>What an open folder is. Its access list is looked for only where the group's bits let it say more than they do: without writing among them, nobody it names may write.</summary>
    private static unsafe UnixEntry LookAt(int opened)
    {
        var entry = Stat(opened, "", EmptyPath);
        return entry.GroupWrites ? entry with { NoAccessList = IsAbsent(fgetxattr(opened, AccessList, null, 0)) } : entry;
    }

    private const string AccessList = "system.posix_acl_access";

    /// <summary>Whether the system said that there is no such attribute, or that the file system has none; anything else that went wrong does not say so.</summary>
    private static bool IsAbsent(nint length) => length < 0 && Marshal.GetLastPInvokeError() is NoData or NotSupported;

    /// <summary>This user's own group, for one use (<see cref="UnixUserGroup"/>).</summary>
    public static Lazy<uint?> PrivateGroup() => UnixUserGroup.Find(PlainFiles.Instance, UserId);

    private static UnixEntry Stat(int folder, string path, int flags) => Stat(folder, path, flags, out _);

    private static unsafe UnixEntry Stat(int folder, string path, int flags, out ulong inode)
    {
        // struct statx: links at 16, uid at 20, gid at 24, mode (16 bits) at 28, inode at 32.
        inode = 0;
        var buffer = stackalloc byte[256];
        if (statx(folder, path, flags, 0x7FF, buffer) != 0) return new(Marshal.GetLastPInvokeError() is NoEntry or 20 ? UnixEntryKind.Missing : UnixEntryKind.Unknown);
        inode = *(ulong*)(buffer + 32);
        var mode = *(ushort*)(buffer + 28);
        return UnixEntry.Of(mode, *(uint*)(buffer + 20), *(uint*)(buffer + 24));
    }

    /// <summary>The system's side of <see cref="PlainFile"/>.</summary>
    public sealed class PlainFiles : IPlainFiles
    {
        public static readonly PlainFiles Instance = new();

        public UnixEntryKind Look(string path) => Stat(CurrentFolder, path, 0).Kind;

        public (Stream Content, UnixEntryKind Kind)? Open(string path)
        {
            var opened = open(path, ReadOnly | NoWait | CloseOnExec, 0);
            if (opened < 0) return null;
            var handle = new SafeFileHandle(opened, ownsHandle: true);
            var kind = Stat(opened, "", EmptyPath).Kind;
            if (kind == UnixEntryKind.File) return (new FileStream(handle, FileAccess.Read, bufferSize: 0), kind);
            handle.Dispose();
            return (Stream.Null, kind);
        }
    }

    /// <summary>A stat for SicTerm, links followed: what is there, and its path with every link along it resolved.</summary>
    public static BridgeStat StatPath(string path)
    {
        var entry = Stat(CurrentFolder, path, 0);
        if (entry.Kind == UnixEntryKind.Missing) return new(BridgeStat.Missing);
        if (entry.Kind == UnixEntryKind.Unknown) return new(BridgeStat.Unavailable);
        var resolved = realpath(path, IntPtr.Zero);
        if (resolved == IntPtr.Zero) return new(BridgeStat.Unavailable);
        try { return new(entry.Kind == UnixEntryKind.Folder ? BridgeStat.Folder : BridgeStat.File, Marshal.PtrToStringUTF8(resolved)); }
        finally { free(resolved); }
    }

    /// <summary>The system's side of <see cref="UnixFolders"/>.</summary>
    private sealed class FolderCalls : IFolderCalls
    {
        public static readonly FolderCalls Instance = new();

        public (SafeFileHandle? Folder, int Error) Open(SafeFileHandle? parent, string name)
        {
            const int flags = ReadOnly | LinuxNative.Folder | NoFollow | CloseOnExec;
            var opened = parent is null ? open(name, flags, 0) : openat(parent, name, flags, 0);
            return opened < 0 ? (null, Marshal.GetLastPInvokeError()) : (new(opened, ownsHandle: true), 0);
        }

        public int Make(SafeFileHandle parent, string name) => mkdirat(parent, name, 0x1C0 /* 0700 */) == 0 ? 0 : Marshal.GetLastPInvokeError();
        public UnixEntry Look(SafeFileHandle folder) => LookAt((int)folder.DangerousGetHandle());
        public bool Close(SafeFileHandle folder) => fchmod(folder, 0x1C0 /* 0700 */) == 0;

        public (SafeFileHandle? Folder, int Error) Hold(SafeFileHandle parent, string name)
        {
            var held = openat(parent, name, HoldOnly | LinuxNative.Folder | NoFollow | CloseOnExec, 0);
            return held < 0 ? (null, Marshal.GetLastPInvokeError()) : (new(held, ownsHandle: true), 0);
        }

        // fchmod does not take a descriptor that only holds, and a name could be another folder's by now: this names the one held.
        public bool Unlock(SafeFileHandle held) => chmod("/proc/self/fd/" + (int)held.DangerousGetHandle(), 0x1C0 /* 0700 */) == 0;
    }

    /// <summary>Opens a folder of SicTerm's own (<see cref="UnixFolders.Open"/>).</summary>
    /// <param name="create">Makes what is missing below the base, for this user alone.</param>
    /// <exception cref="BridgeRefusedException">A step is not there, or not private to the user.</exception>
    public static SafeFileHandle OpenFolder(UnixSocketFolder place, bool create) => UnixFolders.Open(FolderCalls.Instance, place, create, UserId, PrivateGroup());

    /// <summary>Opens a folder of SicTerm's own in the user's state folder: the one way to any of them.</summary>
    /// <param name="home">The user's home, no link itself.</param>
    /// <exception cref="BridgeRefusedException">It is not there, or not private to the user.</exception>
    public static PrivateFolder OpenState(string home, string name, bool create)
    {
        var place = UnixSocketPaths.State(home, name);
        return new(OpenFolder(place, create), place.Path);
    }

    /// <summary>Opens the folder of a socket named by its full path, checking the folder itself: its owner, and that it is closed to others.</summary>
    public static SafeFileHandle OpenFolderOf(string socket)
    {
        var folder = socket[..Math.Max(1, socket.LastIndexOf('/'))];
        return UnixFolders.Step(FolderCalls.Instance, null, folder, folder, own: true, UserId);
    }

    private static BridgeRefusedException Failed(string what, int error) => UnixFolders.Failed(what, error);

    public static UnixEntry LookIn(SafeFileHandle folder, string name) => Stat((int)folder.DangerousGetHandle(), name, NoFollowAt);

    /// <summary>Takes the folder's lock, which goes with the process that holds it; null while another has it.</summary>
    public static SafeFileHandle? TryLock(SafeFileHandle folder, string name)
    {
        var opened = openat(folder, name, ReadWrite | Create | NoFollow | CloseOnExec, 0x180 /* 0600 */);
        if (opened < 0) throw Failed("open " + name, Marshal.GetLastPInvokeError());
        var handle = new SafeFileHandle(opened, ownsHandle: true);
        if (flock(handle, LockExclusive | LockNoWait) == 0) return handle;
        handle.Dispose();
        return null;
    }

    /// <summary>
    /// Takes a shared lock on part of an open file, one that whoever locks the file with <c>fcntl</c> meets, as SQLite does; false while another has it for itself. It is the
    /// open file's and not the process's (<c>F_OFD_SETLK</c>): it goes when this handle is closed, and no other handle of the file takes it along. Closing any handle of the file,
    /// this one too, does take the locks that are the process's, which are SQLite's own.
    /// </summary>
    /// <exception cref="IOException">The file cannot be locked so.</exception>
    public static unsafe bool TryLockShared(SafeFileHandle file, long first, long length)
    {
        // struct flock: F_RDLCK and SEEK_SET, both 0, then the start, the length and no process.
        var place = stackalloc long[4] { 0, first, length, 0 };
        int error;
        do error = fcntl((int)file.DangerousGetHandle(), 37 /* F_OFD_SETLK */, (nint)place) == 0 ? 0 : Marshal.GetLastPInvokeError(); while (error == Interrupted);
        GC.KeepAlive(file);
        return error is 0 || (error is 11 /* EAGAIN */ or 13 /* EACCES */ ? false : throw new IOException("The file cannot be locked (error " + error + ")."));
    }

    /// <summary>
    /// Holds the installed version this process runs from, by a shared lock on the mark its installer left beside it, so that no upgrade
    /// or removal takes it away meanwhile (<see cref="VersionHold"/>).
    /// </summary>
    public static VersionHold HoldVersion() => VersionHold.Take(Environment.ProcessPath, new VersionMark());

    private sealed class VersionMark : IVersionMark
    {
        public (SafeHandle? Mark, bool Absent) Open(string path)
        {
            var opened = open(path, ReadOnly | NoFollow | CloseOnExec, 0);
            return opened < 0 ? (null, Marshal.GetLastPInvokeError() == NoEntry) : (new SafeFileHandle(opened, ownsHandle: true), false);
        }

        public bool TryShare(SafeHandle mark)
        {
            int error;
            do error = flock((SafeFileHandle)mark, LockShared | LockNoWait) == 0 ? 0 : Marshal.GetLastPInvokeError(); while (error == Interrupted);
            return error == 0;
        }

        public bool IsAt(SafeHandle mark, string path) =>
            Stat((int)mark.DangerousGetHandle(), "", EmptyPath, out var held) is { Kind: UnixEntryKind.File } && Stat(CurrentFolder, path, NoFollowAt, out var there) is { Kind: UnixEntryKind.File } && held == there;

        public bool Exists(string path) => LinuxNative.Look(path).Kind != UnixEntryKind.Missing;
    }

    // ---- what a sub-agent's work needs ----

    /// <summary>
    /// A number that is another for a file put in the place of the one there was: from when it was made and its inode. .NET has no time of making
    /// for a file on Linux and gives the time of its last change instead.
    /// </summary>
    public static unsafe long? FileStamp(string path)
    {
        // struct statx: its mask at 0, the inode at 32, the time of making at 80 (seconds, then nanoseconds in 32 bits).
        var buffer = stackalloc byte[256];
        if (statx(CurrentFolder, path, 0, 0x7FF | 0x800, buffer) != 0) return null;
        var made = (*(uint*)buffer & 0x800) != 0 ? *(long*)(buffer + 80) * 1_000_000_000 + *(uint*)(buffer + 88) : 0;
        return unchecked(made ^ (long)(*(ulong*)(buffer + 32) * 0x9E3779B97F4A7C15));
    }

    /// <summary>The number the kernel's mount table has for the mount <paramref name="path"/> is on; null when it does not say, as before Linux 5.8.</summary>
    public static unsafe ulong? MountOf(string path)
    {
        var buffer = stackalloc byte[256];
        return statx(CurrentFolder, path, 0, 0x1000, buffer) == 0 && (*(uint*)buffer & 0x1000) != 0 ? *(ulong*)(buffer + 144) : null;
    }

    /// <summary>A folder of SicTerm's own, held open (<see cref="IPrivateFolder"/>).</summary>
    public sealed class PrivateFolder(SafeFileHandle folder, string path) : IPrivateFolder
    {
        private const int WriteOnly = 1, OnlyNew = 0x80, RemoveFolderFlag = 0x200;

        public IPrivateFolder Open(string name, bool create)
        {
            var at = path + "/" + name;
            if (create) UnixFolders.Make(FolderCalls.Instance, folder, name, at);
            return new PrivateFolder(UnixFolders.Step(FolderCalls.Instance, folder, name, at, own: true, UserId), at);
        }

        private SafeFileHandle Handle => folder;

        public IPrivateFolder Enter(string name, bool create)
        {
            var at = path + "/" + name;
            if (create) UnixFolders.Make(FolderCalls.Instance, folder, name, at);
            return new PrivateFolder(UnixFolders.Enter(FolderCalls.Instance, folder, name, at, UserId), at);
        }

        public void MoveTo(IPrivateFolder to, string name, string newName)
        {
            if (renameat(folder, name, ((PrivateFolder)to).Handle, newName) != 0) throw Failed("move " + path + "/" + name, Marshal.GetLastPInvokeError());
        }

        public void Create(string name, ReadOnlySpan<byte> content)
        {
            var opened = openat(folder, name, WriteOnly | LinuxNative.Create | OnlyNew | NoFollow | CloseOnExec, 0x180 /* 0600 */);
            if (opened < 0) throw Failed("make " + path + "/" + name, Marshal.GetLastPInvokeError());
            using var file = new SafeFileHandle(opened, ownsHandle: true);
            if (LinuxNative.Write(opened, content)) return;
            var error = Marshal.GetLastPInvokeError();
            _ = unlinkat(folder, name, 0);
            throw Failed("write " + path + "/" + name, error);
        }

        public void Keep(string name, ReadOnlySpan<byte> content)
        {
            if (Holds(name, content)) return;
            var written = name + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Create(written, content);
            if (renameat(folder, written, folder, name) == 0) return;
            var error = Marshal.GetLastPInvokeError();
            _ = unlinkat(folder, written, 0);
            throw Failed("write " + path + "/" + name, error);
        }

        /// <summary>Whether a file that may stay (<see cref="UnixSocketPaths.CanKeep"/>) has this content, and is closed to others now if it was not.</summary>
        private bool Holds(string name, ReadOnlySpan<byte> content)
        {
            var opened = openat(folder, name, ReadOnly | NoWait | NoFollow | CloseOnExec, 0);
            if (opened < 0) return false;
            using var file = new SafeFileHandle(opened, ownsHandle: true);
            var entry = Stat(opened, "", EmptyPath);
            if (!UnixSocketPaths.CanKeep(entry, UserId)) return false;
            var there = new byte[content.Length + 1];
            if (LinuxNative.Read(opened, there) != content.Length || !content.SequenceEqual(there.AsSpan(0, content.Length))) return false;
            return (entry.Mode & 0x3F) == 0 || fchmod(file, 0x180 /* 0600 */) == 0;
        }

        public void Link(string name, string target)
        {
            if (LeadsTo(name, target)) return;
            var made = name + "." + Guid.NewGuid().ToString("N") + ".tmp";
            if (symlinkat(target, folder, made) != 0) throw Failed("make " + path + "/" + made, Marshal.GetLastPInvokeError());
            // An empty folder there does not give way by itself. One with something in it stays, and the link is not made.
            RemoveFolder(name);
            if (renameat(folder, made, folder, name) == 0) return;
            var error = Marshal.GetLastPInvokeError();
            _ = unlinkat(folder, made, 0);
            throw Failed("make " + path + "/" + name, error);
        }

        private unsafe bool LeadsTo(string name, string target)
        {
            const int size = 512;
            var buffer = stackalloc byte[size];
            var length = readlinkat(folder, name, buffer, size);
            return length is >= 0 and < size && Encoding.UTF8.GetString(buffer, (int)length) == target;
        }

        public unsafe IReadOnlyList<PrivateEntry> List()
        {
            var entries = new List<PrivateEntry>();
            var buffer = stackalloc byte[256];
            // Through the open folder, so that what is listed is in it.
            foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd/" + (int)folder.DangerousGetHandle() + "/"))
            {
                var name = Path.GetFileName(entry);
                if (statx((int)folder.DangerousGetHandle(), name, NoFollowAt, 0x7FF, buffer) != 0) continue;
                // The last change's seconds are at 112.
                var written = Math.Clamp(*(long*)(buffer + 112), 0, 253402300799);
                var kind = UnixEntry.Of(*(ushort*)(buffer + 28), 0).Kind;
                entries.Add(new(name, DateTimeOffset.FromUnixTimeSeconds(written), kind == UnixEntryKind.Folder, kind == UnixEntryKind.Link));
            }
            return entries;
        }

        public void Remove(string name) { if (unlinkat(folder, name, 0) != 0 && Marshal.GetLastPInvokeError() is not NoEntry and var error) throw Failed("remove " + path + "/" + name, error); }

        public void RemoveFolder(string name) => _ = unlinkat(folder, name, RemoveFolderFlag);

        public void Dispose() => folder.Dispose();
    }

    // ---- sockets ----

    /// <summary>A socket's address through its open folder, so that it names what was checked. The folder must stay open while it is used.</summary>
    private static UnixDomainSocketEndPoint EndPoint(SafeFileHandle folder, string name) => new("/proc/self/fd/" + (int)folder.DangerousGetHandle() + "/" + name);

    /// <summary>Listens at <paramref name="name"/> in a folder of SicTerm's own, for this user alone. What was left there by a process that is gone is removed; anything else is not.</summary>
    public static async Task<Socket> ListenAsync(SafeFileHandle folder, string name, CancellationToken cancellationToken)
    {
        await RemoveStaleAsync(folder, name, cancellationToken).ConfigureAwait(false);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            // The mask is the process's: put back at once, since what a pane's shell inherits is the user's own.
            var mask = umask(0x3F /* 077 */);
            try { socket.Bind(EndPoint(folder, name)); }
            finally { umask(mask); }
            if (fchmodat(folder, name, 0x180 /* 0600 */, 0) != 0) throw Failed("close " + name + " to others", Marshal.GetLastPInvokeError());
            socket.Listen(64);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    /// <summary>Removes a socket nobody listens at. The caller holds the folder's lock, or the name is its own.</summary>
    public static async Task RemoveStaleAsync(SafeFileHandle folder, string name, CancellationToken cancellationToken)
    {
        var entry = LookIn(folder, name);
        if (entry.Kind == UnixEntryKind.Missing) return;
        if (entry.Kind != UnixEntryKind.Socket || entry.Uid != UserId) throw new BridgeRefusedException(BridgeReason.UnsafeSocket, name + " is not a socket of this user's.");
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await probe.ConnectAsync(EndPoint(folder, name), cancellationToken).ConfigureAwait(false);
            throw new BridgeRefusedException(BridgeReason.InstanceBusy, "Another process answers at " + name + ".");
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionRefused) { }
        Remove(folder, name);
    }

    public static void Remove(SafeFileHandle folder, string name) => _ = unlinkat(folder, name, 0);

    /// <summary>Connects to a socket in an open folder of the user's own, once the socket and whoever listens there are the user's too.</summary>
    public static async Task<NetworkStream> ConnectAsync(SafeFileHandle folder, string name, CancellationToken cancellationToken)
    {
        if (UnixSocketPaths.SocketProblem(name, LookIn(folder, name), UserId) is { } wrong) throw new BridgeRefusedException(BridgeReason.UnsafeSocket, wrong);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(EndPoint(folder, name), cancellationToken).ConfigureAwait(false);
            var peer = PeerOf(socket);
            if (peer.Uid != UserId) throw new BridgeRefusedException(BridgeReason.UnsafeSocket, name + " is answered by user " + peer.Uid + ".");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    /// <summary>As <see cref="ConnectAsync(SafeFileHandle, string, CancellationToken)"/>, for a socket named by its full path.</summary>
    public static async Task<NetworkStream> ConnectAsync(string path, CancellationToken cancellationToken)
    {
        if (HostPath.NormalizePosix(path) != path || !UnixSocketPaths.Fits(path)) throw new BridgeRefusedException(BridgeReason.UnsafeSocket, "Not a socket's full path.");
        using var folder = OpenFolderOf(path);
        return await ConnectAsync(folder, path[(path.LastIndexOf('/') + 1)..], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Who is at the other end, as the kernel recorded it when they connected (SO_PEERCRED).</summary>
    public static (int Pid, uint Uid) PeerOf(Socket socket)
    {
        Span<byte> credentials = stackalloc byte[12];
        if (socket.GetRawSocketOption(1, 17, credentials) != credentials.Length) throw new BridgeRefusedException(BridgeReason.UnsafeSocket, "The other end's user is not known.");
        return (MemoryMarshal.Read<int>(credentials), MemoryMarshal.Read<uint>(credentials[4..]));
    }

    // ---- processes ----

    /// <summary>The user's login shell, from the account database; null without one.</summary>
    public static unsafe string? LoginShell()
    {
        // struct passwd: the shell is the last of its pointers, at 40.
        var entry = stackalloc byte[48];
        var buffer = new byte[16 * 1024];
        fixed (byte* text = buffer)
        {
            if (getpwuid_r(getuid(), entry, text, (nuint)buffer.Length, out var found) != 0 || found == IntPtr.Zero) return null;
            return Marshal.PtrToStringUTF8(*(IntPtr*)(entry + 40)) is { Length: > 0 } shell ? shell : null;
        }
    }

    /// <summary>Whether this user may run a path, and a regular file is there: whatever else may be run, nothing SicTerm starts is.</summary>
    public static bool CanRun(string path) => access(path, 1) == 0 && Stat(CurrentFolder, path, 0) is { Kind: UnixEntryKind.File };

    /// <summary>
    /// Takes a variable out of the environment and returns it, blanking the memory it stood in: <c>/proc/&lt;pid&gt;/environ</c> shows that
    /// memory for as long as the process lives, whatever has been unset since.
    /// </summary>
    public static unsafe string? TakeVariable(string name)
    {
        var value = (byte*)getenv(name);
        if (value is null) return null;
        var text = Marshal.PtrToStringUTF8((IntPtr)value);
        for (; *value != 0; value++) *value = 0;
        _ = unsetenv(name);
        Environment.SetEnvironmentVariable(name, null);
        return text;
    }

    /// <summary>Makes this process the one its descendants' orphans come to.</summary>
    public static bool BecomeSubreaper() => prctl(36, 1, 0, 0, 0) == 0;

    public static bool ChangeFolder(string path) => chdir(path) == 0;

    /// <summary>Whether standard input, output and error are the terminal this process is controlled by.</summary>
    public static bool HasTerminal => isatty(0) == 1 && isatty(1) == 1 && isatty(2) == 1 && tcgetpgrp(0) >= 0;

    public static int OwnGroup => getpgrp();

    /// <summary>Puts a process group in the terminal's foreground. SIGTTOU, which stops a background process that tries, is held off this thread meanwhile.</summary>
    public static unsafe bool SetForeground(int group)
    {
        byte* blocked = stackalloc byte[SignalMaskSize], before = stackalloc byte[SignalMaskSize];
        new Span<byte>(blocked, SignalMaskSize).Clear();
        *(ulong*)blocked = 1UL << (22 - 1);
        if (pthread_sigmask(0, blocked, before) != 0) return false;
        try { return tcsetpgrp(0, group) == 0; }
        finally { _ = pthread_sigmask(2, before, null); }
    }

    /// <summary>Waits this long for the terminal's end: true when its other side has gone.</summary>
    public static unsafe bool TerminalHungUp(int milliseconds)
    {
        // struct pollfd: the descriptor, what is asked (nothing) and what is so; a hangup, an error or a closed descriptor.
        var poll = stackalloc byte[8];
        *(ulong*)poll = 0;
        return LinuxNative.poll(poll, 1, milliseconds) > 0 && (*(short*)(poll + 6) & 0x38) != 0;
    }

    /// <summary>
    /// Starts <paramref name="path"/> in a new process group of this session and terminal, with every signal as it is by default and none
    /// held off, and with the two pipes at the descriptors given. Nothing managed runs between the fork and the start.
    /// </summary>
    public static unsafe int Spawn(string path, IReadOnlyList<byte[]> arguments, IReadOnlyList<byte[]> environment, params (SafeFileHandle Handle, int As)[] descriptors)
    {
        // Both structures are smaller than this on glibc: 80 and 336 bytes.
        byte* actions = stackalloc byte[512], attributes = stackalloc byte[512], none = stackalloc byte[SignalMaskSize], all = stackalloc byte[SignalMaskSize];
        Check(posix_spawn_file_actions_init(actions));
        try
        {
            Check(posix_spawnattr_init(attributes));
            try
            {
                foreach (var (handle, number) in descriptors) Check(posix_spawn_file_actions_adddup2(actions, (int)handle.DangerousGetHandle(), number));
                new Span<byte>(none, SignalMaskSize).Clear();
                new Span<byte>(all, SignalMaskSize).Clear();
                // Signals 1 to 31 but SIGKILL and SIGSTOP, which have no other.
                *(ulong*)all = 0x7FFFFFFFUL & ~(1UL << 8) & ~(1UL << 18);
                Check(posix_spawnattr_setpgroup(attributes, 0));
                Check(posix_spawnattr_setsigmask(attributes, none));
                Check(posix_spawnattr_setsigdefault(attributes, all));
                Check(posix_spawnattr_setflags(attributes, 0x02 | 0x04 | 0x08));
                using var argv = new Strings(arguments);
                using var envp = new Strings(environment);
                Check(posix_spawn(out var pid, path, actions, attributes, argv.Pointer, envp.Pointer));
                return pid;
            }
            finally { _ = posix_spawnattr_destroy(attributes); }
        }
        finally { _ = posix_spawn_file_actions_destroy(actions); }

        static void Check(int error) { if (error != 0) throw new Win32Exception(error, Marshal.GetPInvokeErrorMessage(error)); }
    }

    /// <summary>
    /// Becomes <paramref name="path"/>, with the signals .NET took back to their defaults (one ignored stays ignored in what follows, and
    /// .NET ignores SIGPIPE). Its descriptors are <see cref="ProtectDescriptors"/>'s to have seen to. Returns only when it cannot, with why.
    /// </summary>
    public static unsafe int Become(string path, IReadOnlyList<byte[]> arguments, IReadOnlyList<byte[]> environment)
    {
        using var argv = new Strings(arguments);
        using var envp = new Strings(environment);
        for (var number = 1; number < 32; number++)
            if (number is not (9 or 19)) _ = signal(number, IntPtr.Zero);
        var none = stackalloc byte[SignalMaskSize];
        new Span<byte>(none, SignalMaskSize).Clear();
        _ = pthread_sigmask(2, none, null);
        _ = execve(path, argv.Pointer, envp.Pointer);
        return Marshal.GetLastPInvokeError();
    }

    /// <summary>Has all but the terminal's descriptors close when this process becomes another program, <paramref name="needed"/> for certain; 0, or the errno (<see cref="LaunchGate.Protect"/>).</summary>
    public static int ProtectDescriptors(int needed) => LaunchGate.Protect(
        () => syscall(436, 3, unchecked((nint)uint.MaxValue), 4 /* CLOSE_RANGE_CLOEXEC */, 0) == 0 ? 0 : Marshal.GetLastPInvokeError(),
        () => [.. Directory.EnumerateFileSystemEntries("/proc/self/fd").Select(path => int.Parse(Path.GetFileName(path), System.Globalization.CultureInfo.InvariantCulture))],
        descriptor => fcntl(descriptor, 2 /* F_SETFD */, 1 /* FD_CLOEXEC */) == 0 ? 0 : Marshal.GetLastPInvokeError(), needed);

    /// <summary>A pipe whose ends close when another program is started, unless they are handed to it.</summary>
    public static unsafe (SafeFileHandle Read, SafeFileHandle Write) Pipe()
    {
        var ends = stackalloc int[2];
        if (pipe2(ends, CloseOnExec) != 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return (new(ends[0], ownsHandle: true), new(ends[1], ownsHandle: true));
    }

    /// <summary>Reads a descriptor until <paramref name="buffer"/> is full or it ends; the bytes read.</summary>
    public static unsafe int Read(int descriptor, Span<byte> buffer)
    {
        var total = 0;
        fixed (byte* start = buffer)
            while (total < buffer.Length)
            {
                var got = read(descriptor, start + total, (nuint)(buffer.Length - total));
                if (got > 0) total += (int)got;
                else if (got == 0 || Marshal.GetLastPInvokeError() != Interrupted) break;
            }
        return total;
    }

    /// <summary>Reads what a pipe has, waiting up to <paramref name="wait"/> (<see cref="IGatePipes.Read"/>). A wait cut short by a signal is one in which nothing came.</summary>
    public static unsafe int Read(int descriptor, Span<byte> buffer, TimeSpan wait, out int error)
    {
        error = 0;
        var poll = stackalloc byte[8];
        (*(int*)poll, *(short*)(poll + 4), *(short*)(poll + 6)) = (descriptor, 1 /* POLLIN */, 0);
        var ready = LinuxNative.poll(poll, 1, (int)Math.Clamp(Math.Ceiling(wait.TotalMilliseconds), 0, int.MaxValue));
        if (ready == 0) return -1;
        if (ready > 0)
            fixed (byte* start = buffer)
                if (read(descriptor, start, (nuint)buffer.Length) is >= 0 and var got) return (int)got;
        if (Marshal.GetLastPInvokeError() is not Interrupted and var failed) error = failed;
        return -1;
    }

    public static unsafe bool Write(int descriptor, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* start = bytes)
            for (var sent = 0; sent < bytes.Length;)
            {
                var wrote = write(descriptor, start + sent, (nuint)(bytes.Length - sent));
                if (wrote > 0) sent += (int)wrote;
                else if (Marshal.GetLastPInvokeError() != Interrupted) return false;
            }
        return true;
    }

    // ---- control groups ----

    /// <summary>A control group for <paramref name="launch"/> below the one this process is in; null where there can be none.</summary>
    public static LaunchGroup? CreateGroup(string launch)
    {
        const string root = "/sys/fs/cgroup";
        try
        {
            if (!File.Exists(root + "/cgroup.controllers")) return null;
            var own = File.ReadLines("/proc/self/cgroup").FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal));
            return own is null || own.Contains("/..", StringComparison.Ordinal) ? null : LaunchGroup.TryCreate(new GroupFiles(), root + own[3..].TrimEnd('/'), launch, UserId);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private sealed class GroupFiles : IGroupFiles
    {
        private const int WriteOnly = 1, RemoveFolderFlag = 0x200;
        private static SafeFileHandle? Handle(int opened) => opened < 0 ? null : new(opened, ownsHandle: true);

        public SafeHandle? OpenFolder(string path) => Handle(open(path, ReadOnly | Folder | NoFollow | CloseOnExec, 0));
        public SafeHandle? OpenFolder(SafeHandle parent, string name) => Handle(openat((SafeFileHandle)parent, name, ReadOnly | Folder | NoFollow | CloseOnExec, 0));
        public bool MakeFolder(SafeHandle parent, string name) => mkdirat((SafeFileHandle)parent, name, 0x1C0 /* 0700 */) == 0;
        public void RemoveFolder(SafeHandle parent, string name) => _ = unlinkat((SafeFileHandle)parent, name, RemoveFolderFlag);

        public (UnixEntry Entry, ulong Inode) Look(SafeHandle folder, string? name = null)
        {
            var entry = Stat((int)folder.DangerousGetHandle(), name ?? "", name is null ? EmptyPath : NoFollowAt, out var inode);
            return (entry, inode);
        }

        public bool Write(SafeHandle folder, string file, string text)
        {
            using var opened = Handle(openat((SafeFileHandle)folder, file, WriteOnly | NoFollow | CloseOnExec, 0));
            return opened is not null && LinuxNative.Write((int)opened.DangerousGetHandle(), Encoding.ASCII.GetBytes(text));
        }

        public string? Read(SafeHandle folder, string file)
        {
            using var opened = Handle(openat((SafeFileHandle)folder, file, ReadOnly | NoFollow | CloseOnExec, 0));
            // ENODEV is a group removed while its folder was held open.
            if (opened is null) return Marshal.GetLastPInvokeError() is NoEntry or 19 ? null : "";
            var buffer = new byte[4096];
            return Encoding.ASCII.GetString(buffer, 0, LinuxNative.Read((int)opened.DangerousGetHandle(), buffer));
        }
    }

    /// <summary>A line on standard error, past .NET's console, which would set the terminal up for itself.</summary>
    public static void Say(string text) => Write(2, Encoding.UTF8.GetBytes(text + "\r\n"));

    /// <summary>One ended child, without waiting (waitpid, WNOHANG).</summary>
    public static UnixReap Reap()
    {
        while (true)
        {
            var pid = waitpid(-1, out var status, 1);
            if (pid > 0) return new(UnixReapKind.Ended, pid, status);
            if (pid == 0) return new(UnixReapKind.Running);
            if (Marshal.GetLastPInvokeError() is var error && error == Interrupted) continue;
            return new(error == NoChild ? UnixReapKind.NoChildren : UnixReapKind.Running);
        }
    }

    public static UnixProcess? ProcessOf(int pid)
    {
        try { return UnixProcess.TryParse(File.ReadAllText("/proc/" + pid + "/stat"), out var process) ? process : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The system's side of <see cref="SafeSignal"/>.</summary>
    public sealed class ProcessCalls : IProcessCalls
    {
        public static readonly ProcessCalls Instance = new();
        public int Open(int pid) => (int)syscall(434, pid, 0, 0, 0);
        public void Close(int descriptor) => _ = LinuxNative.close(descriptor);
        public UnixProcess? Look(int pid) => ProcessOf(pid);
        public bool SendTo(int descriptor, UnixSignal signal) => syscall(424, descriptor, (int)signal, 0, 0) == 0;
        public bool Send(int pid, UnixSignal signal) => kill(pid, (int)signal) == 0;
    }

    /// <summary>
    /// Whether the structures above are this system's: the user's own entry in <c>/proc</c> and in the account database. For
    /// <c>sic doctor</c>, before a helper is put to use.
    /// </summary>
    public static bool Fits() => Stat(CurrentFolder, "/proc/self", 0) is { Kind: UnixEntryKind.Folder } self && self.Uid == UserId && ProcessOf(Environment.ProcessId) is { } process && process.Pid == Environment.ProcessId;

    /// <summary>Strings as C has a list of them: pointers with a null one last.</summary>
    private sealed unsafe class Strings : IDisposable
    {
        private readonly IntPtr _block;

        public Strings(IReadOnlyList<byte[]> strings)
        {
            var table = (strings.Count + 1) * sizeof(IntPtr);
            _block = Marshal.AllocHGlobal(table + strings.Sum(text => text.Length + 1));
            var pointers = (IntPtr*)_block;
            var next = (byte*)_block + table;
            for (var i = 0; i < strings.Count; i++)
            {
                pointers[i] = (IntPtr)next;
                strings[i].CopyTo(new Span<byte>(next, strings[i].Length));
                next[strings[i].Length] = 0;
                next += strings[i].Length + 1;
            }
            pointers[strings.Count] = IntPtr.Zero;
        }

        public IntPtr Pointer => _block;
        public void Dispose() => Marshal.FreeHGlobal(_block);
    }

    [DllImport(Libc)] private static extern uint geteuid();
    [DllImport(Libc)] private static extern uint getuid();
    [DllImport(Libc)] private static extern int getpgrp();
    [DllImport(Libc)] private static extern uint umask(uint mask);
    [DllImport(Libc, SetLastError = true)] private static extern unsafe int statx(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte* buffer);
    [DllImport(Libc, SetLastError = true)] private static extern unsafe nint lgetxattr([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte* value, nuint size);
    [DllImport(Libc, SetLastError = true)] private static extern unsafe nint fgetxattr(int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte* value, nuint size);
    [DllImport(Libc, SetLastError = true)] private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);
    [DllImport(Libc)] private static extern void free(IntPtr memory);
    [DllImport(Libc, SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
    [DllImport(Libc, SetLastError = true)] private static extern int openat(SafeFileHandle folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags, uint mode);
    [DllImport(Libc, SetLastError = true)] private static extern int mkdirat(SafeFileHandle folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint mode);
    [DllImport(Libc, SetLastError = true)] private static extern int unlinkat(SafeFileHandle folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [DllImport(Libc, SetLastError = true)] private static extern int fchmodat(SafeFileHandle folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint mode, int flags);
    [DllImport(Libc, SetLastError = true)] private static extern int chmod([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    [DllImport(Libc, SetLastError = true)] private static extern int fchmod(SafeFileHandle file, uint mode);
    [DllImport(Libc, SetLastError = true)] private static extern int renameat(SafeFileHandle from, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, SafeFileHandle to, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName);
    [DllImport(Libc, SetLastError = true)] private static extern int symlinkat([MarshalAs(UnmanagedType.LPUTF8Str)] string target, SafeFileHandle folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Libc, SetLastError = true)] private static extern unsafe nint readlinkat(SafeFileHandle folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte* buffer, nuint size);
    [DllImport(Libc, SetLastError = true)] private static extern int flock(SafeFileHandle file, int operation);
    [DllImport(Libc, SetLastError = true)] private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
    [DllImport(Libc, SetLastError = true)] private static extern int chdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Libc)] private static extern IntPtr getenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Libc)] private static extern int unsetenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Libc)] private static extern unsafe int getpwuid_r(uint user, byte* entry, byte* buffer, nuint size, out IntPtr found);
    [DllImport(Libc, SetLastError = true)] private static extern int prctl(int option, nuint first, nuint second, nuint third, nuint fourth);
    [DllImport(Libc, SetLastError = true)] private static extern int isatty(int descriptor);
    [DllImport(Libc, SetLastError = true)] private static extern int tcgetpgrp(int descriptor);
    [DllImport(Libc, SetLastError = true)] private static extern int tcsetpgrp(int descriptor, int group);
    [DllImport(Libc)] private static extern unsafe int pthread_sigmask(int how, byte* set, byte* before);
    [DllImport(Libc)] private static extern IntPtr signal(int number, IntPtr handler);
    [DllImport(Libc, SetLastError = true)] private static extern unsafe int poll(byte* descriptors, nuint count, int milliseconds);
    [DllImport(Libc, SetLastError = true)] private static extern unsafe int pipe2(int* ends, int flags);
    [DllImport(Libc, SetLastError = true)] private static extern unsafe nint read(int descriptor, byte* buffer, nuint count);
    [DllImport(Libc, SetLastError = true)] private static extern unsafe nint write(int descriptor, byte* buffer, nuint count);
    [DllImport(Libc, SetLastError = true)] private static extern int waitpid(int pid, out int status, int options);
    [DllImport(Libc)] private static extern int close(int descriptor);
    [DllImport(Libc, SetLastError = true)] private static extern int kill(int pid, int signal);
    // Four arguments always, those a call does not take being zero: one it does take and was not given would be whatever the register held.
    [DllImport(Libc, SetLastError = true)] private static extern nint syscall(nint number, nint first, nint second, nint third, nint fourth);
    [DllImport(Libc, SetLastError = true)] private static extern int fcntl(int descriptor, int command, nint argument);
    [DllImport(Libc, SetLastError = true)] private static extern int execve([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr arguments, IntPtr environment);
    [DllImport(Libc)] private static extern unsafe int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* actions, byte* attributes, IntPtr arguments, IntPtr environment);
    [DllImport(Libc)] private static extern unsafe int posix_spawn_file_actions_init(byte* actions);
    [DllImport(Libc)] private static extern unsafe int posix_spawn_file_actions_destroy(byte* actions);
    [DllImport(Libc)] private static extern unsafe int posix_spawn_file_actions_adddup2(byte* actions, int descriptor, int number);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_init(byte* attributes);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_destroy(byte* attributes);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_setflags(byte* attributes, short flags);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_setpgroup(byte* attributes, int group);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_setsigmask(byte* attributes, byte* set);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_setsigdefault(byte* attributes, byte* set);
}

/// <summary>This Linux, as a pane's supervisor uses it.</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxSystem(LaunchGroup? group) : ISupervisorSystem, IDisposable
{
    private readonly SemaphoreSlim _childEnded = new(0, 1);
    private readonly long _began = TimeProvider.System.GetTimestamp();
    private PosixSignalRegistration? _watch;

    /// <summary>Hears of ended children (SIGCHLD), so that none is waited for longer than it takes.</summary>
    public void Watch() => _watch ??= PosixSignalRegistration.Create(PosixSignal.SIGCHLD, _ => Wake());

    /// <summary>Ends a <see cref="WaitAsync"/>.</summary>
    public void Wake()
    {
        try { _childEnded.Release(); }
        catch (Exception exception) when (exception is SemaphoreFullException or ObjectDisposedException) { }
    }

    public int Self => Environment.ProcessId;

    public IReadOnlyCollection<UnixProcess> Processes()
    {
        var found = new List<UnixProcess>();
        foreach (var folder in Directory.EnumerateDirectories("/proc"))
            if (int.TryParse(Path.GetFileName(folder), out var pid) && LinuxNative.ProcessOf(pid) is { } process) found.Add(process);
        return found;
    }

    public bool Signal(int pid, Func<UnixProcess, bool> still, UnixSignal signal) => SafeSignal.Send(LinuxNative.ProcessCalls.Instance, Self, pid, still, signal);

    public UnixReap Reap() => LinuxNative.Reap();

    public void KillGroup() => group?.Kill();

    public bool GroupIsEmpty => group?.IsEmpty ?? true;

    public TimeSpan Now => TimeProvider.System.GetElapsedTime(_began);

    public async Task WaitAsync(TimeSpan time) => await _childEnded.WaitAsync(time).ConfigureAwait(false);

    public void Dispose() => _watch?.Dispose();
}
