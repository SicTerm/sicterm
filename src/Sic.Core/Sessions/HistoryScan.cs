using Sic.Core.Agents;

namespace Sic.Core.Sessions;

/// <summary>How much a look at an agent's own history can vouch for.</summary>
public enum ScanCompleteness
{
    /// <summary>The whole history was listed with no error, no cap reached and nothing passed over: what it lacks is gone.</summary>
    Complete,
    /// <summary>The listing began but did not finish clean (a folder or file refused, a link not followed, the cap reached, a database error).</summary>
    Incomplete,
    /// <summary>There was nothing to list: the agent's history folder or database is not there, or could not be opened.</summary>
    Unavailable
}

/// <summary>
/// What a look at one agent's history home found, for the removed-in-agent mark (<see cref="ConversationCatalog.ApplyScan(string, string, HistoryScan, DateTimeOffset?, Func{string, bool}?)"/>). Only a
/// <see cref="ScanCompleteness.Complete"/> scan says anything of a conversation it does not hold; any other says nothing, and the
/// marks stand as they were. A conversation is held when its session id or its source file was listed: the scan errs toward holding,
/// so a doubt never marks anything. Each reader makes its own (<see cref="TranscriptScan"/> for Claude Code and Codex,
/// <see cref="AgyHistoryReader.Scan"/>, <see cref="OpenCodeHistoryReader.Scan"/>, <see cref="GrokHistoryReader.Scan"/>), and none of them writes anything.
/// </summary>
public sealed class HistoryScan
{
    private readonly Func<string, string?, bool>? _holds;

    private HistoryScan(ScanCompleteness completeness, string? reason, Func<string, string?, bool>? holds)
    {
        Completeness = completeness;
        Reason = reason;
        _holds = holds;
    }

    public ScanCompleteness Completeness { get; }

    /// <summary>Why the scan is not complete; null when it is.</summary>
    public string? Reason { get; }

    /// <summary>True only when a complete listing found no transcripts, including any outside the catalog.</summary>
    public bool IsEmpty { get; private init; }

    public bool IsComplete => Completeness == ScanCompleteness.Complete;

    /// <summary>A complete scan; <paramref name="holds"/> answers for a session id and its source path (either may be absent).</summary>
    public static HistoryScan Complete(Func<string, string?, bool> holds, bool isEmpty = false) => new(ScanCompleteness.Complete, null, holds) { IsEmpty = isEmpty };

    /// <summary>A complete scan that holds exactly <paramref name="sessions"/> (compared without case: more held is the safe side).</summary>
    public static HistoryScan Complete(IEnumerable<string> sessions)
    {
        var held = new HashSet<string>(sessions, StringComparer.OrdinalIgnoreCase);
        return Complete((id, _) => held.Contains(id), held.Count == 0);
    }

    public static HistoryScan Incomplete(string reason) => new(ScanCompleteness.Incomplete, reason, null);

    public static HistoryScan Unavailable(string reason) => new(ScanCompleteness.Unavailable, reason, null);

    /// <summary>
    /// The scan of an agent whose home is on another host, which nothing here reads; null for one on this PC. Every reader's scan asks this
    /// before it makes a path of the home, so the scan says nothing and nothing of the agent's is marked or dropped.
    /// </summary>
    internal static HistoryScan? Elsewhere(AgentDefinition agent) => agent.Host is { } host ? Unavailable("The history on " + host + " is not read.") : null;

    /// <summary>Whether the history holds the conversation. Asked of a scan that is not complete, it holds everything.</summary>
    public bool Holds(string sessionId, string? sourcePath) => _holds is null || _holds(sessionId, sourcePath);

    /// <summary>The most entries a scan lists before it stops as incomplete: the import's own limit for a folder of transcripts.</summary>
    public const int EntryLimit = 10000;

    /// <summary>The limit in force: <see cref="EntryLimit"/>, or a test's own for its flow alone (an async local).</summary>
    internal static int Limit => LimitOverride.Value ?? EntryLimit;
    internal static readonly AsyncLocal<int?> LimitOverride = new();

    /// <summary>
    /// The entries of <paramref name="folder"/>, hidden, system and link entries included, read as they are listed; throws when the
    /// folder cannot be listed, so a name missing from the answer is evidence that nothing of that name is there.
    /// </summary>
    internal static IEnumerable<FileSystemInfo> Enumerate(string folder) =>
        new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false });

    /// <summary>
    /// Every entry of <paramref name="folder"/> (<see cref="Enumerate"/>), or null as soon as there are more than <paramref name="limit"/>:
    /// the listing stops there, so a folder of millions of entries costs no more than the limit.
    /// </summary>
    internal static List<FileSystemInfo>? ListUpTo(string folder, int limit)
    {
        var entries = new List<FileSystemInfo>();
        foreach (var entry in Enumerate(folder))
        {
            if (entries.Count == limit) return null;
            entries.Add(entry);
        }
        return entries;
    }

    /// <summary>
    /// The first entry along <paramref name="path"/>, itself or any folder above it up to the drive, that is a link, a junction or
    /// a mounted folder (a reparse point), or that could not be looked at; null when there is none. A history reached through one
    /// is not judged: retargeted, it would keep the same path and show none of the conversations, which would read as all removed.
    /// What is not there is passed over, so a path not made yet is answered by the folders above it.
    /// </summary>
    internal static string? RedirectedAt(string path)
    {
        string? current;
        try { current = Path.GetFullPath(path); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
        for (; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return current; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) return current;
        }
        return null;
    }

    /// <summary>An incomplete scan when <paramref name="path"/> is reached through a link (<see cref="RedirectedAt"/>); null otherwise.</summary>
    internal static HistoryScan? Redirected(string path) => RedirectedAt(path) is { } at
        ? Incomplete(at + " is a link, a junction or a mounted folder, or could not be looked at: SicTerm does not judge a history reached through one.")
        : null;

    /// <summary>The failures a scan can meet: any of them makes it incomplete, never a reason to mark a conversation removed.</summary>
    internal static bool IsScanFailure(Exception exception) => exception is IOException or UnauthorizedAccessException or System.Security.SecurityException
        || SqliteHistory.IsReadFailure(exception);
}


/// <summary>
/// The scan of a folder of transcripts, Claude Code's (<c>projects\&lt;project&gt;\&lt;session&gt;.jsonl</c>) and Codex's
/// (<c>sessions\yyyy\mm\dd\rollout-…-&lt;session&gt;.jsonl</c>). A transcript's name only suggests its session: the import reads the
/// id inside it, and a transcript renamed or moved holds a session its name does not give. So the scan is complete only when every
/// transcript it lists in the folders the import reads has its session known as read inside it (<c>identityOf</c>), which it then
/// holds: one whose session is not known (held by another program, damaged, a link or system file the import passes over, new
/// since it listed, changed since it was read) leaves the scan saying nothing. A linked folder, or a history reached through one, is not followed: the scan is then incomplete too. Codex moves
/// a thread it archives to <c>archived_sessions</c>, which is listed too when it is there: an archived thread is held, never taken
/// for removed, by its name and by the session read inside it (the import does not read the archive); one whose session cannot be
/// read leaves the scan incomplete.
/// </summary>
public static class TranscriptScan
{
    /// <param name="agent">Claude Code or Codex; any other is <see cref="ScanCompleteness.Unavailable"/>.</param>
    /// <param name="identityOf">
    /// The session inside the transcript at a full path, as the import read it (or the confirmation reads it again), or null when it
    /// is not known, which leaves the scan incomplete. Null when no import is at hand (a test of the listing alone): each transcript
    /// is then held by its name and path only.
    /// </param>
    /// <param name="live">
    /// Every archived Codex rollout is read from disk now, none taken from what an earlier scan read: for the confirmation before a
    /// delete, and for a refresh while conversations are marked removed or were removed from SicTerm.
    /// </param>
    public static HistoryScan Scan(AgentDefinition agent, Func<string, string?>? identityOf = null, bool live = false) => HistoryScan.Elsewhere(agent) ?? agent.ToolId switch
    {
        "claude" => Scan([Path.Combine(agent.HistoryDirectory, "projects")], [], recurse: false, depth: 1,
            file => file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase), file => Path.GetFileNameWithoutExtension(file.Name), identityOf, null),
        "codex" => Scan([Path.Combine(agent.HistoryDirectory, "sessions")], [Path.Combine(agent.HistoryDirectory, "archived_sessions")], recurse: true, depth: int.MaxValue,
            file => file.Name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) && file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase),
            file => CodexSessionIndex.SessionIdOf(file.Name), identityOf, identityOf is null ? null : path => ArchivedIdentity(agent, path, live)),
        _ => HistoryScan.Unavailable("Not a folder of transcripts.")
    };

    /// <summary>
    /// The session inside an archived Codex rollout, read from the file itself, since the import does not read <c>archived_sessions</c>
    /// and a rollout's name only suggests its session; null when it cannot be read cleanly, which leaves the scan incomplete. Archived
    /// rollouts do not change, so each is read once for its size and write time (<see cref="ArchivedIds"/>), unless <paramref name="live"/>
    /// asks for it to be read now: a rollout replaced with the same size and write time, or no longer readable, is then found.
    /// </summary>
    private static string? ArchivedIdentity(AgentDefinition agent, string path, bool live)
    {
        try
        {
            var file = new FileInfo(path);
            var stamp = (file.Length, file.LastWriteTimeUtc.Ticks);
            if (!live && ArchivedIds.TryGetValue(path, out var known) && known.Stamp == stamp) return known.Id;
            ArchivedIds.TryRemove(path, out _);
            if (TranscriptReader.ReadSessionId(agent, path) is not { } id) return null;
            ArchivedIds[path] = (stamp, id);
            return id;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>The sessions read inside archived rollouts, by full path, with the size and write time they were read at.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ((long, long) Stamp, string Id)> ArchivedIds = new(LocalPaths.Comparer);


    /// <summary>
    /// Lists every root in <paramref name="imported"/>, the folders the import reads, each of which must be there, and each in
    /// <paramref name="optional"/> that is: the transcripts in its folders <paramref name="depth"/> levels down (Claude Code: one, the
    /// project folders), or in every folder below it with <paramref name="recurse"/> (Codex). Every listing must finish clean, and
    /// every transcript in an imported root must have its session known (<paramref name="identityOf"/>), and every one in an optional
    /// root too (<paramref name="optionalIdentityOf"/>, when given), for the scan to be complete.
    /// </summary>
    private static HistoryScan Scan(string[] imported, string[] optional, bool recurse, int depth, Func<FileSystemInfo, bool> transcript,
        Func<FileSystemInfo, string?> sessionOf, Func<string, string?>? identityOf, Func<string, string?>? optionalIdentityOf)
    {
        try
        {
            foreach (var root in imported) if (!Directory.Exists(root)) return HistoryScan.Unavailable(root + " is not there.");
            var sources = new HashSet<string>(LocalPaths.Comparer);
            var sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var count = 0;
            foreach (var (root, read) in imported.Select(root => (root, true)).Concat(optional.Select(root => (root, false))))
            {
                if (!read && !Directory.Exists(root))
                {
                    // An optional folder that does not show is held to be absent only when its parent lists without it.
                    if (!GrokHistoryReader.KnownAbsent(root)) return HistoryScan.Incomplete(root + " could not be told absent.");
                    continue;
                }
                if (HistoryScan.Redirected(root) is { } redirected) return redirected;
                if (List(root, recurse, depth, transcript, sessionOf, read ? identityOf : optionalIdentityOf, sources, sessions, ref count) is { } stopped) return stopped;
            }
            return HistoryScan.Complete((id, source) => sessions.Contains(id) || source is not null && (FullPathOr(source) is not { } full || sources.Contains(full)), sources.Count == 0);
        }
        catch (Exception exception) when (HistoryScan.IsScanFailure(exception)) { return HistoryScan.Incomplete(exception.Message); }
    }

    /// <summary>
    /// Lists one root into <paramref name="sources"/> and <paramref name="sessions"/>, entry by entry, stopping at the first that
    /// leaves the scan incomplete or past the limit; the scan that stops it, or null when it finished clean.
    /// </summary>
    private static HistoryScan? List(string root, bool recurse, int depth, Func<FileSystemInfo, bool> transcript, Func<FileSystemInfo, string?> sessionOf,
        Func<string, string?>? identityOf, HashSet<string> sources, HashSet<string> sessions, ref int count)
    {
        var limit = HistoryScan.Limit;
        var folders = new Stack<(string Path, int Level)>();
        folders.Push((root, 0));
        while (folders.Count > 0)
        {
            var (folder, level) = folders.Pop();
            foreach (var entry in HistoryScan.Enumerate(folder))
            {
                if (++count > limit) return HistoryScan.Incomplete(root + " holds more than " + limit + " entries.");
                var linked = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                if (entry is DirectoryInfo child)
                {
                    if (!recurse && level >= depth) continue;
                    if (linked) return HistoryScan.Incomplete(child.FullName + " is a link, which SicTerm does not follow.");
                    folders.Push((child.FullName, level + 1));
                    continue;
                }
                if ((!recurse && level != depth) || !transcript(entry)) continue;
                if (linked) return HistoryScan.Incomplete(entry.FullName + " is a link, which SicTerm does not follow.");
                var full = Path.GetFullPath(entry.FullName);
                if (identityOf is not null)
                {
                    if (identityOf(full) is not { Length: > 0 } identity) return HistoryScan.Incomplete(full + " was not read, so the session it holds is not known.");
                    sessions.Add(identity);
                }
                sources.Add(full);
                if (sessionOf(entry) is { Length: > 0 } id) sessions.Add(id);
            }
        }
        return null;
    }

    /// <summary>The full form of a recorded path; null for a malformed one, which is then held, since nothing says it is gone.</summary>
    private static string? FullPathOr(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
}

