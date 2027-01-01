using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace Sic.Core.Sessions;

/// <summary>
/// Reads a database that another program writes and leaves its folder as it is. SQLite makes a <c>-wal</c> and a <c>-shm</c> beside a database in WAL mode that has none,
/// though it is opened read-only, and may take them away as it closes it. So how a database is opened here depends on what is beside it:
/// <list type="bullet">
/// <item>In WAL mode with nothing in a WAL, all of it is in its one file, which is read as one that does not change (<c>immutable</c>): SQLite then neither looks for
/// the others nor makes them. That it did not change is checked after the read, and one that did is no read.</item>
/// <item>With a WAL and a <c>-shm</c>, as while the program runs, it is opened as any reader opens it. SQLite's own shared lock is held on the file from before they are
/// looked for until SQLite has them open, since the last to close the database takes them away only while nobody holds it.</item>
/// <item>With a WAL alone, as after a crash, a private copy is read (<see cref="SqliteHistory.ReadPrivateCopy{T}"/>), if the program did not come back while it was made.</item>
/// <item>Not in WAL mode, it is opened as any reader opens it, which makes nothing.</item>
/// </list>
/// Nothing reached through a link is opened. Except on Windows, a process that closes any handle of a file loses every lock it has on it, SQLite's own included. So there a database
/// is read by one at a time (<see cref="Turns"/>), and what was opened beside SQLite is closed only after SQLite has closed the database.
/// </summary>
internal static class SqliteUntouched
{
    /// <summary>Which file a path named: another in its place is another, whatever it holds.</summary>
    internal readonly record struct FileIdentity(uint Volume, ulong Index, long Created);

    /// <summary>How long a command waits for a database that is locked, in seconds, the least there is: 0 is without end.</summary>
    private const int BusySeconds = 1;

    /// <summary>How many of SQLite's own steps are taken between two looks at whether the read is still wanted: well under a millisecond's.</summary>
    private const int StepsBetweenLooks = 10_000;

    /// <summary>SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE: the last to close the database neither writes the WAL into it nor deletes that.</summary>
    private const int NoCheckpointOnClose = 1006;

    /// <summary>The bytes of a database's header, and where it says its journal mode (2 for WAL) and counts its changes.</summary>
    private const int HeaderBytes = 100, WriteVersion = 18, ReadVersion = 19;

    /// <summary>
    /// What <paramref name="read"/> makes of the database, in one transaction. What keeps it from being read is thrown, as one of the failures
    /// <see cref="SqliteHistory.IsReadFailure"/> names, and says nothing for good.
    /// </summary>
    /// <param name="files">A test's own files, of which a private copy is made; the system's when null.</param>
    /// <exception cref="FileNotFoundException">There is no database.</exception>
    /// <exception cref="IOException">The database was opened, closed or written by another just then: read again at once, it may be read.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="stop"/> was cancelled, a query under way included.</exception>
    internal static T Read<T>(string database, Func<SqliteConnection, FileIdentity, T> read, CancellationToken stop, Bridges.IPlainFiles? files = null)
    {
        stop.ThrowIfCancellationRequested();
        foreach (var path in new[] { database, database + "-wal", database + "-shm", database + "-journal" })
            if (Linked(path) is { } linked) throw new InvalidDataException(linked);
        try
        {
            using var turn = OperatingSystem.IsWindows() ? null : InTurn.Take(Path.GetFullPath(database), stop);
            using var guard = new Guard(database);
            var header = guard.Header();
            var identity = guard.Identity();
            // One that is no database at all is SQLite's to say, and is opened with nothing made beside it.
            var wal = !header.AsSpan().StartsWith("SQLite format 3\0"u8) || header.Length < HeaderBytes || header[WriteVersion] == 2 || header[ReadVersion] == 2;
            if (!wal) return Direct(database, identity, guard, read, stop);
            if (Written(database))
            {
                if (File.Exists(database + "-shm")) return Direct(database, identity, guard, read, stop);
                var found = Files(database);
                // Whoever opens the database makes a -shm, which stays while the guard is held: it tells of one who came and went.
                var copy = SqliteHistory.ReadPrivateCopy(database, connection => { Watch(connection, stop); return new StrongBox<T>(read(connection, identity)); }, files: files,
                    same: () => found is { Log: not null, Index: null } && Files(database) == found);
                return copy.Ok ? copy.Value!.Value! : throw (copy.Passing ? new IOException(copy.Reason) : new InvalidDataException(copy.Reason));
            }
            var before = guard.Stamp();
            using var alone = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Immutable(database), Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = BusySeconds }.ToString());
            alone.Open();
            Watch(alone, stop);
            using var transaction = alone.BeginTransaction(deferred: true);
            var value = read(alone, identity);
            if (Written(database) || guard.Stamp() != before || !guard.Header().AsSpan().SequenceEqual(header)) throw new IOException("The database was written while it was read.");
            return value;
        }
        // A query that was cut off says so in SQLite's way.
        catch (Exception exception) when (stop.IsCancellationRequested && SqliteHistory.IsReadFailure(exception)) { throw new OperationCanceledException(stop); }
    }

    /// <summary>Why nothing is read at <paramref name="path"/>: it, or a folder above it, is a link; null when none is.</summary>
    internal static string? Linked(string path) => HistoryScan.RedirectedAt(path) is { } at ? at + " is a link, a junction or a mounted folder, or could not be looked at: SicTerm does not follow it." : null;

    private static T Direct<T>(string database, FileIdentity identity, Guard guard, Func<SqliteConnection, FileIdentity, T> read, CancellationToken stop)
    {
        using var connection = SqliteHistory.OpenReadOnly(database, BusySeconds);
        _ = SQLitePCL.raw.sqlite3_db_config(connection.Handle, NoCheckpointOnClose, 1, out _);
        Watch(connection, stop);
        using var transaction = connection.BeginTransaction(deferred: true);
        // The first read opens the WAL and takes SQLite's own shared lock, which the connection keeps.
        using (var first = connection.CreateCommand())
        {
            first.CommandText = "SELECT COUNT(*) FROM sqlite_master";
            first.ExecuteScalar();
        }
        // Only on Windows: elsewhere it would take the lock SQLite has just got along.
        if (OperatingSystem.IsWindows()) guard.Dispose();
        return read(connection, identity);
    }

    private static void Watch(SqliteConnection connection, CancellationToken stop)
    {
        if (stop.CanBeCanceled) SQLitePCL.raw.sqlite3_progress_handler(connection.Handle, StepsBetweenLooks, _ => stop.IsCancellationRequested ? 1 : 0, null);
    }

    /// <summary>Whether there is a WAL with anything in it.</summary>
    private static bool Written(string database) => new FileInfo(database + "-wal") is { Exists: true, Length: > 0 };

    /// <summary>What there is of a database: each of its files' size and times, null for one that is not there.</summary>
    private static ((long, DateTime, DateTime)? Database, (long, DateTime, DateTime)? Log, (long, DateTime, DateTime)? Index) Files(string database)
    {
        return (Of(""), Of("-wal"), Of("-shm"));

        (long, DateTime, DateTime)? Of(string end) => new FileInfo(database + end) is { Exists: true } file ? (file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : null;
    }

    private static string Immutable(string database) => Immutable(Path.GetFullPath(database), OperatingSystem.IsWindows());

    /// <summary>The URI by which SQLite opens the file at a full path as one that does not change. A backslash parts folders on Windows alone; elsewhere it is a letter of a name.</summary>
    internal static string Immutable(string path, bool windows)
    {
        if (windows) path = path.Replace('\\', '/');
        return "file://" + (path.StartsWith('/') ? "" : "/") + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)).Replace("%3A", ":", StringComparison.Ordinal) + "?immutable=1";
    }

    private static readonly Turns InTurn = new();

    /// <summary>One at a time for each path, in no order.</summary>
    internal sealed class Turns
    {
        // Never taken out: there are as many as there are histories.
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _paths = new(StringComparer.Ordinal);

        /// <summary>Waits until nobody has the turn at <paramref name="path"/>, which is then the caller's until it is disposed. The one who has it must not ask for it again.</summary>
        /// <exception cref="OperationCanceledException"><paramref name="stop"/> was cancelled meanwhile.</exception>
        internal IDisposable Take(string path, CancellationToken stop)
        {
            var one = _paths.GetOrAdd(path, _ => new(1, 1));
            one.Wait(stop);
            return new Turn(one);
        }

        private sealed class Turn(SemaphoreSlim one) : IDisposable
        {
            private SemaphoreSlim? _one = one;
            public void Dispose() => Interlocked.Exchange(ref _one, null)?.Release();
        }
    }

    /// <summary>
    /// The database's file, open with everything allowed to others and, on Windows and Linux, with a shared lock on the bytes SQLite locks for a reader. Whoever closes the database
    /// last needs them for itself alone before it takes the WAL away, and so does whoever changes the journal mode; writing does not in WAL mode.
    /// </summary>
    private sealed class Guard : IDisposable
    {
        private const uint FailImmediately = 1, SharedFirst = 0x40000002, SharedSize = 510;
        private readonly SafeFileHandle _file;

        internal Guard(string database)
        {
            _file = File.OpenHandle(database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try { if (!Lock()) throw new IOException("The database is locked."); }
            catch { _file.Dispose(); throw; }
        }

        private bool Lock()
        {
            if (OperatingSystem.IsLinux()) return Bridges.LinuxNative.TryLockShared(_file, SharedFirst, SharedSize);
            if (!OperatingSystem.IsWindows()) return true;
            var place = new NativeOverlapped { OffsetLow = unchecked((int)SharedFirst) };
            return LockFileEx(_file, FailImmediately, 0, SharedSize, 0, ref place);
        }

        internal byte[] Header()
        {
            var header = new byte[HeaderBytes];
            var read = RandomAccess.Read(_file, header, 0);
            return read == header.Length ? header : header[..read];
        }

        internal (long Length, DateTime Written) Stamp() => (RandomAccess.GetLength(_file), File.GetLastWriteTimeUtc(_file));

        internal FileIdentity Identity() => OperatingSystem.IsWindows() && GetFileInformationByHandle(_file, out var info)
            ? new(info.Volume, (ulong)info.IndexHigh << 32 | info.IndexLow, info.Created) : default;

        // The lock goes with the handle.
        public void Dispose() => _file.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockFileEx(SafeFileHandle file, uint flags, uint reserved, uint low, uint high, ref NativeOverlapped place);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
