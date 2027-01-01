using Microsoft.Data.Sqlite;

namespace Sic.Core.Sessions;

/// <summary>
/// What an import of an agent's own database produced: the sessions whose messages were read, each with the fingerprint of
/// what was read, and how many were left unread because the fingerprint given for them was the one the database shows now.
/// <see cref="Unlisted"/> holds the ids of the sessions left out because their id is in a form SicTerm does not resume
/// (docs/decisions/unlisted-sessions.md), and <see cref="Failed"/> the files of sessions that could not be read, where each has one of its own.
/// </summary>
public sealed record ImportedSessions(IReadOnlyList<(Conversation Conversation, string Fingerprint)> Imported, int Unchanged, IReadOnlyList<string>? Unlisted = null,
    IReadOnlyList<(string Path, Exception Error)>? Failed = null);

/// <summary>
/// A read of a private copy of an agent's database (<see cref="SqliteHistory.ReadPrivateCopy{T}"/>): its value, or why there is
/// none for now (<see cref="Reason"/>), which is never "missing": a later read may succeed.
/// </summary>
public readonly record struct SqliteCopyRead<T>(T? Value, string? Reason) where T : class
{
    public bool Ok => Reason is null && Value is not null;

    /// <summary>Whether no copy could be made just then (the source changed or was held meanwhile), so that one made again at once may do; false for what was found in a copy, and for its size.</summary>
    internal bool Passing { get; private init; }

    internal static SqliteCopyRead<T> Unavailable(string reason, bool passing = false) => new(null, reason) { Passing = passing };
}

/// <summary>What the SQLite history readers (OpenCode, Grok) share.</summary>
internal static class SqliteHistory
{
    /// <summary>The agent's database, read-only, with a short wait for a lock; the agent may be writing to it.</summary>
    internal static SqliteConnection OpenReadOnly(string path, int timeoutSeconds = 3)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = timeoutSeconds
        }.ToString());
        try { connection.Open(); }
        catch { connection.Dispose(); throw; }
        return connection;
    }

    /// <summary>The Unix milliseconds a <see cref="DateTimeOffset"/> can hold: 0001-01-01 to 9999-12-31, UTC.</summary>
    internal const long MinUnixMilliseconds = -62_135_596_800_000, MaxUnixMilliseconds = 253_402_300_799_999;

    /// <summary>
    /// Unix milliseconds (OpenCode's times) as a time; null outside the range a time can hold, so a malformed row is no time
    /// rather than an error.
    /// </summary>
    internal static DateTimeOffset? FromUnixMilliseconds(long milliseconds) =>
        milliseconds is >= MinUnixMilliseconds and <= MaxUnixMilliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;

    /// <summary>
    /// The folder private copies are made in, one subfolder per read: under %TEMP%, which is the user's alone on Windows. On Linux /tmp is
    /// everyone's, so there it is under the user's own state folder, made for the user alone.
    /// </summary>
    internal static string CopyFolder { get; } = OperatingSystem.IsWindows() ? Path.Combine(Path.GetTempPath(), "SicTerm", CopiesName)
        : Bridges.UnixSocketPaths.State(Home, CopiesName).Path;

    private const string CopiesName = "sqlite-copies";
    private static string Home => Hosts.HostPath.NormalizePosix(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "";

    /// <summary>Makes the folder the copies are in. On Linux it is SicTerm's state folder's, and made as all of those are (<see cref="Bridges.UnixFolders"/>).</summary>
    private static void CreateRoot(string root)
    {
        if (OperatingSystem.IsLinux() && root == CopyFolder) Bridges.LinuxNative.OpenState(Home, CopiesName, create: true).Dispose();
        else Directory.CreateDirectory(root);
    }

    /// <summary>Makes a folder in one that is there: on Linux, for this user alone.</summary>
    private static void CreatePrivate(string folder)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>A new file: on Linux, for this user alone. What SQLite makes beside a database has the database's mode.</summary>
    private static FileStream CreateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new(path, options);
    }

    /// <summary>The most a database and its WAL together may hold for a private copy to be made of them.</summary>
    internal const long CopyLimit = 256L * 1024 * 1024;

    private static int _copiesPruned;

    /// <summary>
    /// Reads an agent's database from a private copy, never from the file the agent writes: the database and its <c>-wal</c> (never
    /// its <c>-shm</c>, which belongs to the processes that have the original open) are copied with read handles that share
    /// reading, writing and deleting, into a folder of this read's own, and only the copy is opened: read-only, private cache, no
    /// pool, a one-second busy wait, <c>PRAGMA query_only</c>, and <paramref name="read"/> run in one deferred transaction. The
    /// copy is deleted afterwards. Opening a WAL database, even read-only, makes its <c>-wal</c> and <c>-shm</c> beside it, so a
    /// direct read would leave them in the agent's history after the agent had removed them (Grok 2.0.25 does on exit); the
    /// copy keeps the agent's folder exactly as the agent left it. Any failure (a file held or gone, a copy torn by a write
    /// under way, SQLite refusing it, <paramref name="read"/> throwing a read failure) is <see cref="SqliteCopyRead{T}.Unavailable"/>
    /// with its reason, never "missing": the caller tries again later and keeps the last answer it had. Grok's reader uses it;
    /// OpenCode and Antigravity still read their databases directly (<see cref="OpenReadOnly"/>), and could move to it.
    /// The copy folder is made and deleted only under a root reached through no junction or link (<see cref="Redirected"/>), and
    /// is named and marked as SicTerm's own (<see cref="CopyPrefix"/>, <see cref="CopyMark"/>), so a later prune touches nothing else.
    /// </summary>
    /// <param name="copyFolder">Where the copy is made; <see cref="CopyFolder"/> when null. A test's own folder in tests.</param>
    /// <param name="files">A test's own files, of which the copy is made; the system's when null.</param>
    /// <param name="same">
    /// Asked once the copy is made: whether the database is still as it was before. If not, the copy is not read: a checkpoint between the two files, with the WAL then deleted, leaves
    /// a copy that is whole and lacks what was in the WAL. When null, that is for the caller's own checks to find.
    /// </param>
    internal static SqliteCopyRead<T> ReadPrivateCopy<T>(string database, Func<SqliteConnection, T> read, string? copyFolder = null, Bridges.IPlainFiles? files = null, Func<bool>? same = null) where T : class
    {
        string folder;
        try
        {
            // The copies are made, and later deleted, only under a folder reached through no link: a junction or symbolic link
            // anywhere on the way could send them, and the deleting, into the agent's own history.
            var root = Path.GetFullPath(copyFolder ?? CopyFolder);
            if (Redirected(root)) return SqliteCopyRead<T>.Unavailable("The copy folder is reached through a link, which SicTerm does not follow.");
            CreateRoot(root);
            if (Redirected(root)) return SqliteCopyRead<T>.Unavailable("The copy folder is reached through a link, which SicTerm does not follow.");
            if (copyFolder is null && Interlocked.Exchange(ref _copiesPruned, 1) == 0) PruneCopies(root, DateTime.UtcNow.AddHours(-1));
            folder = Path.Combine(root, CopyPrefix + Guid.NewGuid().ToString("N"));
            CreatePrivate(folder);
            try { CreateFile(Path.Combine(folder, CopyMark)).Dispose(); }
            catch { try { Directory.Delete(folder, recursive: false); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } throw; }
        }
        catch (Exception exception) when (IsReadFailure(exception)) { return SqliteCopyRead<T>.Unavailable("The copy folder could not be made: " + exception.Message); }
        try
        {
            var copy = Path.Combine(folder, "copy.sqlite");
            try
            {
                var copied = CopyShared(database, copy, CopyLimit, files);
                // The WAL after the database: a commit between the two leaves frames the copy's database does not need yet, which
                // SQLite applies; a checkpoint between them leaves an older but whole state. A torn copy fails below, or fails the caller's checks.
                if (File.Exists(database + "-wal")) CopyShared(database + "-wal", copy + "-wal", CopyLimit - copied, files);
            }
            catch (Exception exception) when (IsReadFailure(exception)) { return SqliteCopyRead<T>.Unavailable(exception.Message, passing: exception is IOException || same?.Invoke() == false); }
            if (same?.Invoke() == false) return SqliteCopyRead<T>.Unavailable("The database was written while it was copied.", passing: true);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = copy, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 1
            }.ToString());
            connection.Open();
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA query_only=1";
                pragma.ExecuteNonQuery();
            }
            using var transaction = connection.BeginTransaction(deferred: true);
            var value = read(connection);
            transaction.Rollback();
            return new(value, null);
        }
        catch (Exception exception) when (IsReadFailure(exception)) { return SqliteCopyRead<T>.Unavailable(exception.Message); }
        finally { DeleteCopy(folder); }
    }

    /// <summary>The failures a read of an agent's files can meet that say nothing for good: retried later, never taken as "missing".</summary>
    internal static bool IsReadFailure(Exception exception) => exception is SqliteException or IOException or UnauthorizedAccessException
        or InvalidDataException or System.Text.Json.JsonException or FormatException or OverflowException or ArgumentException or InvalidOperationException;

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="target"/> through a handle that lets the agent go on reading, writing and
    /// deleting it meanwhile; returns the bytes copied. Above <paramref name="limit"/> bytes, or for anything but a regular file, it stops with an error.
    /// </summary>
    private static long CopyShared(string source, string target, long limit, Bridges.IPlainFiles? files)
    {
        using var input = Limits.AgentFiles.OpenOwn(source, files);
        if (input.Length > limit) throw new InvalidDataException($"{Path.GetFileName(source)} is {input.Length / 1048576.0:N1} MiB, more than a private copy is made of.");
        using var output = CreateFile(target);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > limit) throw new InvalidDataException(Path.GetFileName(source) + " grew past the size a private copy is made of while it was copied.");
            output.Write(buffer, 0, read);
        }
        return total;
    }

    /// <summary>The start of every copy folder's name: <c>sic-copy-</c> and 32 hex digits.</summary>
    internal const string CopyPrefix = "sic-copy-";

    /// <summary>The empty file each copy folder is given as it is made, which marks it as SicTerm's own.</summary>
    internal const string CopyMark = "sicterm-copy";

    /// <summary>
    /// Whether <paramref name="path"/>, or any folder above it, is a junction, symbolic link or other reparse point. The parts that
    /// do not exist yet are passed over: they are made as plain folders.
    /// </summary>
    internal static bool Redirected(string path)
    {
        for (var at = Path.GetFullPath(path); !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at))
        {
            var info = new DirectoryInfo(at);
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="folder"/> is one SicTerm made for a copy: named <see cref="CopyPrefix"/> and 32 hex digits, a plain
    /// folder (no link), holding <see cref="CopyMark"/>.
    /// </summary>
    private static bool OwnCopy(DirectoryInfo folder)
    {
        var name = folder.Name;
        if (!name.StartsWith(CopyPrefix, StringComparison.Ordinal) || name.Length != CopyPrefix.Length + 32
            || !name.AsSpan(CopyPrefix.Length).ToString().All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return File.Exists(Path.Combine(folder.FullName, CopyMark));
    }

    /// <summary>
    /// Deletes a copy folder SicTerm made (<see cref="OwnCopy"/>), trying a few times while SQLite lets go of it: its files one by one,
    /// then the folder, never recursing; a folder that holds a folder is left. One left behind is pruned on a later launch.
    /// </summary>
    private static void DeleteCopy(string folder)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var info = new DirectoryInfo(folder);
                if (!info.Exists || !OwnCopy(info)) return;
                var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
                if (info.EnumerateDirectories("*", options).Any()) return;
                // The mark last, so a folder left half deleted is still known as SicTerm's own.
                foreach (var file in info.EnumerateFiles("*", options).OrderBy(file => file.Name == CopyMark)) file.Delete();
                info.Delete(recursive: false);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Thread.Sleep(20); }
        }
    }

    /// <summary>
    /// Copy folders an earlier run left (a crash midway) last written before <paramref name="cutoff"/>: removed once a run. Only
    /// folders SicTerm made (<see cref="OwnCopy"/>) directly under a root reached through no link, never anything else there.
    /// </summary>
    internal static void PruneCopies(string root, DateTime cutoff)
    {
        try
        {
            if (Redirected(root) || !Directory.Exists(root)) return;
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true, RecurseSubdirectories = false };
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories(CopyPrefix + "*", options))
                if (folder.LastWriteTimeUtc < cutoff && OwnCopy(folder)) DeleteCopy(folder.FullName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The first column of every row <paramref name="sql"/> returns, as text, read to the end: an error part-way throws, so a list
    /// returned is a whole one. Nulls are passed over.
    /// </summary>
    internal static List<string> Ids(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) if (!reader.IsDBNull(0) && Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) is { Length: > 0 } id) ids.Add(id);
        return ids;
    }

    /// <summary>
    /// What <paramref name="name"/> is in the database: "table", "view", "virtual" or "shadow"; null when there is none. A view has columns too (<see cref="Columns"/>), and a
    /// crafted one can go on for ever, so a reader that nobody can stop reads only a table. Asked of the pragma and not of sqlite_master, which calls a virtual table
    /// a table too and has to be asked for the name in the very case it was made in, where a query is not.
    /// </summary>
    internal static string? KindOf(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA main.table_list(" + name + ")";
        using var reader = command.ExecuteReader();
        return reader.Read() ? reader.GetString(2) : null;
    }

    internal static HashSet<string> Columns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(" + table + ")";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) columns.Add(reader.GetString(1));
        return columns;
    }

    /// <summary>
    /// A fingerprint per session of its messages as a whole, from one pass over the messages table: how many there are, the
    /// last one's order, and their total length, so a message added, taken out or changed in place changes it. Sessions with
    /// no messages are absent.
    /// </summary>
    internal static Dictionary<string, string> MessageFingerprints(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            result[reader.GetString(0)] = string.Join(':', Enumerable.Range(1, reader.FieldCount - 1).Select(column => reader.IsDBNull(column) ? "" : reader.GetValue(column).ToString()));
        }
        return result;
    }
}

/// <summary>The title a conversation is listed under, the same for every source.</summary>
public static partial class ConversationTitles
{
    /// <summary>
    /// Whether a request is one a title can be made from: not a slash-command record or tool XML, which start with '/' or '<'
    /// (Claude Code's /clear, say, which is the first message of many a transcript). The readers pass the first such request.
    /// </summary>
    public static bool IsMeaningful(string? text) => text?.TrimStart() is { Length: > 0 } lead && !lead.StartsWith('<') && !lead.StartsWith('/') && !IsAgentPreamble(lead) && !IsTaskPointer(lead);

    /// <summary>
    /// Whether a request is only SicTerm's pointer to a sub-agent's brief (Teams.TaskFiles.Pointer), as its first message or for
    /// a long follow-up: "[From Codex (lead) -> Reviewer] Audit the leader screens - full brief at …; read it and follow its
    /// instructions." (or "Follow-up: … - full message at …"; "→" and "—" in pointers written before they were ASCII), and the
    /// earlier "Read the task file … and follow its instructions.", alone or after its lead's name. It is never a request of its own: a sub-agent's conversation is titled by the agent, else
    /// by the role and ask the pointer carries (<see cref="FromTaskPointer"/>), else by the next real request.
    /// </summary>
    public static bool IsTaskPointer(string? text) => Line(text) is { } line && (LegacyTaskPointer().IsMatch(line) || TaskPointer().IsMatch(line));

    /// <summary>
    /// "&lt;Role&gt;: &lt;Summary&gt;" from a pointer of the "[From … -> …]" form ("Reviewer: Audit the leader screens"), the role
    /// alone when it carries no summary; null for any other text, the earlier "Read the task file …" pointer included.
    /// </summary>
    public static string? FromTaskPointer(string? text)
    {
        if (PointerParts(text) is not { } parts) return null;
        var (role, summary) = parts;
        if (role.Length == 0) return summary.Length > 0 ? summary : null;
        return summary.Length > 0 ? role + ": " + summary : role;
    }

    /// <summary>A request without a terminal's answers about its colors in front.</summary>
    private static string? Line(string? text) => text is null ? null : Terminals.TerminalReplies.WithoutLeadingColors(text.Trim());

    /// <summary>The role and summary a "[From … -> …]" pointer carries (either may be empty); null for any other text.</summary>
    private static (string Role, string Summary)? PointerParts(string? text) =>
        Line(text) is { } line && TaskPointer().Match(line) is { Success: true } match ? (match.Groups["role"].Value.Trim(), match.Groups["summary"].Value.Trim()) : null;

    /// <summary>
    /// Whether a title is one an agent made of the earlier pointer and nothing else: "Task file gvdsxu", "Task file task-k6t4uf".
    /// It names no work, so the conversation is titled as though it had none.
    /// </summary>
    public static bool IsLegacyTaskTitle(string? title) => title is not null && LegacyTaskTitle().IsMatch(title.Trim());

    [System.Text.RegularExpressions.GeneratedRegex(@"^(\[From [^\r\n]{1,200}?\] )?Read the task file [^\r\n]+ and follow its instructions\.$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex LegacyTaskPointer();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\[From [^\r\n]{1,200}? (?:->|→) (?<role>[^\r\n]{1,60}?)\] (?:Follow-up(?:: (?<summary>[^\r\n]+?))? (?:-|—) full message|(?:(?<summary>[^\r\n]+?) (?:-|—) full brief|Full brief)) at [^\r\n]+; read it and follow its instructions\.$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex TaskPointer();

    [System.Text.RegularExpressions.GeneratedRegex(@"^Task file (task-)?[a-z0-9]{4,}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex LegacyTaskTitle();

    /// <summary>
    /// The text a conversation's title is taken from when the agent gave none: the role and ask of a sub-agent's opening pointer
    /// (<see cref="FromTaskPointer"/>) when <paramref name="firstUser"/> is one with a summary, else the first meaningful request,
    /// else the pointer's role alone, else the first request.
    /// </summary>
    public static string? TitleSource(string? firstUser, string? firstMeaningful)
    {
        var parts = PointerParts(firstUser);
        if (parts is { Summary.Length: > 0 }) return FromTaskPointer(firstUser);
        return firstMeaningful ?? FromTaskPointer(firstUser) ?? firstUser;
    }

    /// <summary>
    /// Whether a request is one the agent wrote into the transcript itself, not the person: Codex opens a rollout with its
    /// environment block (&lt;environment_context&gt;) and the folder's AGENTS.md ("# AGENTS.md instructions for C:\repo", then
    /// the file) as user messages, before the first real request. Such a message never titles a conversation, not even as the
    /// last resort a slash-command record is.
    /// </summary>
    public static bool IsAgentPreamble(string? text) => text?.TrimStart() is { } lead
        && (lead.StartsWith("# AGENTS.md instructions for", StringComparison.Ordinal) || lead.StartsWith("<environment_context>", StringComparison.Ordinal));

    /// <summary>
    /// The conversation's own title; else the first line of its first request, a slash-command record reading as the command
    /// itself ("/clear" for a transcript that holds nothing but one); else "Untitled conversation". Bounded to 120 characters.
    /// A title an agent made of the earlier task pointer ("Task file gvdsxu", <see cref="IsLegacyTaskTitle"/>) counts as none.
    /// </summary>
    public static string Resolve(string? title, string? firstUser) => ResolveWithSource(title, firstUser).Title;

    /// <summary>
    /// <see cref="Resolve"/>'s title, and whether it was taken from <paramref name="firstUser"/> rather than given as
    /// <paramref name="title"/> (none, blank or an earlier task-pointer title).
    /// </summary>
    public static (string Title, bool FromPrompt) ResolveWithSource(string? title, string? firstUser)
    {
        if (IsLegacyTaskTitle(title)) title = null;
        var fromPrompt = string.IsNullOrWhiteSpace(title);
        var resolved = fromPrompt
            ? firstUser?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim()
            : title;
        if (resolved is not null && System.Text.RegularExpressions.Regex.Match(resolved, "^<command-name>(.+?)</command-name>") is { Success: true } command) resolved = command.Groups[1].Value.Trim();
        if (string.IsNullOrWhiteSpace(resolved)) resolved = "Untitled conversation";
        return (resolved.Length > 120 ? resolved[..120] + "…" : resolved, fromPrompt);
    }

    /// <summary>
    /// The conversation's title from the agent's own <paramref name="agentTitle"/> (null or blank when it gave none) and its
    /// first requests, as <see cref="Resolve"/> makes it from <see cref="TitleSource"/>, and whether it came from the request:
    /// made from it, or an agent's title that only repeats the request's start (<see cref="IsPromptEcho"/>). The title's text is
    /// the same either way.
    /// </summary>
    public static (string Title, bool FromPrompt) FromSource(string? agentTitle, string? firstUser, string? firstMeaningful)
    {
        var source = TitleSource(firstUser, firstMeaningful);
        var (title, fromPrompt) = ResolveWithSource(agentTitle, source);
        if (!fromPrompt && source is not null && IsPromptEcho(title, Resolve(null, source))) fromPrompt = true;
        return (title, fromPrompt);
    }

    /// <summary>
    /// Whether an agent's title for a conversation only repeats its first request: the same words (case, spacing and closing
    /// punctuation aside), or their start cut with "…" or "...", as Codex names a thread it could not summarize ("What are the
    /// top places to visit in Yellowstone national pa…"). <paramref name="prompt"/> is the title made from the request, which
    /// may itself be its first line or cut at 120 characters; a cut start must keep at least eight characters.
    /// </summary>
    public static bool IsPromptEcho(string? name, string? prompt)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(prompt)) return false;
        var (head, headCut) = Uncut(Collapse(name));
        var (text, textCut) = Uncut(Collapse(prompt));
        if (!headCut && !textCut) return string.Equals(head.TrimEnd('?', '.', '!', ' '), text.TrimEnd('?', '.', '!', ' '), StringComparison.OrdinalIgnoreCase);
        if (head.Length < 8 || text.Length < 8) return false;
        // The name cut shorter than the request, or the request's title cut (or ended at its first line) before the name.
        return headCut && text.StartsWith(head, StringComparison.OrdinalIgnoreCase)
            || head.StartsWith(text, StringComparison.OrdinalIgnoreCase);
    }

    private static string Collapse(string text) => System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s+", " ");

    private static (string Text, bool Cut) Uncut(string text) =>
        text.EndsWith('…') ? (text[..^1].TrimEnd(), true) : text.EndsWith("...", StringComparison.Ordinal) ? (text[..^3].TrimEnd(), true) : (text, false);
}
