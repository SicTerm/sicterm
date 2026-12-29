using System.Text;
using Microsoft.Data.Sqlite;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;

namespace Sic.Core.Limits;

/// <summary>
/// The files agents write, as the usage and context readers open them: here, and in a distribution, where the same readers run in its helper
/// (<see cref="UsageRequests"/>). Only a regular file is read (<see cref="PlainFile"/>), and never more of it than a reading needs. These reads
/// are made in the background, so a path into a WSL distribution by its network share (<see cref="WslShares.IsShare"/>) is not looked at: the
/// look alone would start one that is stopped. What cannot be read gives nothing, and so no reading.
/// </summary>
internal static class AgentFiles
{
    /// <summary>The most of a settings file or a small cache.</summary>
    public const int MostText = 1024 * 1024;
    /// <summary>The most of one value in a database. The largest read is the catalog OpenCode keeps in its own.</summary>
    public const int MostValue = 64 * 1024 * 1024;

    private static IPlainFiles Files => OperatingSystem.IsLinux() ? LinuxNative.PlainFiles.Instance : SharedFiles.Instance;

    /// <summary>What <paramref name="read"/> makes of a file, opened once; null when there is none to read.</summary>
    public static T? Read<T>(string path, Func<Stream, T?> read) where T : class
    {
        try
        {
            using var content = Open(path);
            return content is null ? null : read(content);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The first <paramref name="most"/> bytes, or all there are.</summary>
    public static byte[] Start(Stream content, int most)
    {
        content.Position = 0;
        var start = new byte[most];
        var read = content.ReadAtLeast(start, most, throwOnEndOfStream: false);
        return read == most ? start : start[..read];
    }

    /// <summary>The text of the last <paramref name="most"/> bytes, from its first whole line, and whether there is more before it.</summary>
    public static (string Text, bool Cut) Tail(Stream content, int most)
    {
        var from = Math.Max(0, content.Length - most);
        content.Position = from;
        var tail = new byte[most];
        var text = Encoding.UTF8.GetString(tail, 0, content.ReadAtLeast(tail, most, throwOnEndOfStream: false));
        return (from > 0 && text.IndexOf('\n') is var first and >= 0 ? text[(first + 1)..] : text, from > 0);
    }

    /// <summary>All of a file of at most <paramref name="most"/> bytes; null for a longer one.</summary>
    public static string? Whole(string path, int most) => WindowsFolders.CanProbe(path) ? PlainFile.Text(Files, path, most) : null;

    /// <summary>All of a file of at most <paramref name="most"/> bytes; null for one that is not there.</summary>
    /// <exception cref="IOException">Something is there that cannot be read so, or the path is one that is not looked at: what is there is not known.</exception>
    public static string? WholeOrMissing(string path, int most) => !WindowsFolders.CanProbe(path) ? throw new IOException("Not a file that is looked at unasked.")
        : Files.Look(path) == UnixEntryKind.Missing ? null : PlainFile.Text(Files, path, most) ?? throw new IOException("Not a file that can be read whole.");

    /// <summary>The lines of a small file; none when it is longer than <see cref="MostText"/>.</summary>
    public static IReadOnlyList<string> Lines(string path) => Whole(path, MostText) is { } text ? text.ReplaceLineEndings("\n").Split('\n') : [];

    /// <summary>A file to read a little of; null when there is none.</summary>
    public static Stream? Open(string path) => WindowsFolders.CanProbe(path) ? PlainFile.Open(Files, path) : null;

    /// <summary>
    /// A file a session's reader has already decided to look at, opened so that the agent can go on writing it; for one that must be there, so
    /// that what kept it from being read is told. In a distribution anything but a regular file is refused before it is waited for.
    /// </summary>
    /// <param name="files">A test's own; the system's when null.</param>
    /// <exception cref="FileNotFoundException">Nothing is there.</exception>
    /// <exception cref="IOException">It is no regular file, or could not be opened.</exception>
    public static Stream OpenOwn(string path, IPlainFiles? files = null)
    {
        // Windows' own open says best what is wrong, and its folders hold no pipes.
        if (files is null && !OperatingSystem.IsLinux()) return SharedFiles.Instance.Open(path)!.Value.Content;
        files ??= Files;
        if (files.Look(path) == UnixEntryKind.Missing) throw new FileNotFoundException(Path.GetFileName(path) + " is not there.", path);
        return PlainFile.Open(files, path) ?? throw new IOException(Path.GetFileName(path) + " is not a regular file that can be read.");
    }

    /// <summary>
    /// An agent's database, read-only, no value of which is read past <see cref="MostValue"/>; null when there is none. A query under way when
    /// <paramref name="cancellationToken"/> is cancelled ends with an error; one that cannot be is not watched for it.
    /// </summary>
    public static SqliteConnection? OpenDatabase(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!WindowsFolders.CanProbe(path) || Files.Look(path) != UnixEntryKind.File) return null;
        var connection = SqliteHistory.OpenReadOnly(path);
        SQLitePCL.raw.sqlite3_limit(connection.Handle, SQLitePCL.raw.SQLITE_LIMIT_LENGTH, MostValue);
        if (cancellationToken.CanBeCanceled) SQLitePCL.raw.sqlite3_progress_handler(connection.Handle, StepsBetweenLooks, _ => cancellationToken.IsCancellationRequested ? 1 : 0, null);
        return connection;
    }

    /// <summary>How many of SQLite's own steps a query takes between two looks at whether it is still wanted: well under a millisecond's.</summary>
    private const int StepsBetweenLooks = 10_000;

    /// <summary>Windows' own, opened so that the agent can go on writing, moving and deleting them.</summary>
    private sealed class SharedFiles : IPlainFiles
    {
        public static readonly SharedFiles Instance = new();

        public UnixEntryKind Look(string path) => File.Exists(path) ? UnixEntryKind.File : UnixEntryKind.Missing;

        public (Stream Content, UnixEntryKind Kind)? Open(string path) =>
            (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0), UnixEntryKind.File);
    }
}
