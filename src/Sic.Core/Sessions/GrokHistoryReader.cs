using Sic.Core.Agents;

namespace Sic.Core.Sessions;

/// <summary>
/// Reads Grok's history: one folder per session under <c>agent-host\sessions</c> in the Grok home, each with its own
/// <c>meta.json</c> and <c>session.sqlite</c> (<see cref="GrokSessionDecoder"/> for the format). A session is read in one pass:
/// meta.json; then a private copy of the database (<see cref="SqliteHistory.ReadPrivateCopy{T}"/>), never the database Grok
/// writes, whose manifest, root and every blob the root reaches are read in one transaction and checked against their hashes;
/// then meta.json again. It is taken only when the folder's name, both readings of meta.json and the manifest name the same
/// session and root; anything else is <see cref="GrokReadStatus.Unavailable"/>, tried again later, never "missing" and never a
/// partial session. What lies outside the hash chain (the title, the times, the archive flag, the workspace and Grok's
/// sidecar files) is shown, never trusted, and the sidecars are not read at all. A root's turns never change (the root is the
/// hash of what it names), so a verified session is kept by its root, for display alone: an import or a <c>read</c> that finds
/// meta.json still at that root takes the turns from there, with meta.json's display fields as they are now, while a resume's
/// check and a sub-agent's turn verify the database in full every time. Only native Grok TUI sessions (origin
/// <c>host-native</c>) are read; one with no turn yet is no conversation, and is neither listed nor resumed.
/// </summary>
public static class GrokHistoryReader
{
    /// <summary>Part of every session's fingerprint: raise it when what an import writes for an unchanged Grok session changes.</summary>
    internal const string DecoderVersion = "g2";

    /// <summary>The verified sessions by folder, each with the root it was read at.</summary>
    private static readonly Dictionary<string, GrokSession> Verified = new(LocalPaths.Comparer);
    private static readonly object Gate = new();
    private const int VerifiedLimit = 512;

    /// <summary>
    /// Where a private copy is made; null for <see cref="SqliteHistory.CopyFolder"/>. A test points it at a folder of its own, for
    /// its own flow alone (an async local), so tests running beside it keep theirs, and puts the one before back when it ends.
    /// </summary>
    internal static string? CopyFolderOverride { get => CopyFolderOverrideHere.Value; set => CopyFolderOverrideHere.Value = value; }
    private static readonly AsyncLocal<string?> CopyFolderOverrideHere = new();

    /// <summary>The folder that holds a Grok home's sessions.</summary>
    public static string SessionsFolder(string grokHome) => Path.Combine(grokHome, "agent-host", "sessions");

    /// <summary>The database of session <paramref name="sessionId"/> in a Grok home, for a canonical id; null for any other.</summary>
    public static string? DatabasePath(string grokHome, string sessionId) =>
        CanonicalGuid.IsValid(sessionId) ? Path.Combine(SessionsFolder(grokHome), sessionId.ToLowerInvariant(), GrokSessionDecoder.DatabaseFile) : null;

    /// <summary>
    /// Whether <paramref name="sessionId"/> may already have a session folder in the Grok home: Grok refuses <c>--session-id</c> for
    /// such an id, even one with no turn yet, so a new session needs another. Free only when the folder is known absent
    /// (<see cref="KnownAbsent"/>); a home that cannot be listed counts the id as taken, which costs only a new id.
    /// </summary>
    public static bool IdTaken(string grokHome, string? sessionId) =>
        CanonicalGuid.IsValid(sessionId) && !KnownAbsent(Path.Combine(SessionsFolder(grokHome), sessionId!.ToLowerInvariant()));

    /// <summary>Whether <paramref name="path"/> is known not to exist (<see cref="Absent"/>); false when that cannot be told.</summary>
    internal static bool KnownAbsent(string path)
    {
        try { return Absent(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    /// <summary>
    /// Reads session <paramref name="sessionId"/> of a Grok home: verified, verified absent, or not this time. The database is
    /// verified in full on every call unless <paramref name="shown"/> says the turns are only for display (<see cref="ReadFolder"/>).
    /// </summary>
    public static GrokRead Read(string grokHome, string sessionId, CancellationToken cancellationToken = default, bool shown = false)
    {
        if (!CanonicalGuid.IsValid(sessionId)) return GrokRead.Unavailable("The id is not a Grok session id.");
        var sessions = SessionsFolder(grokHome);
        var folder = Path.Combine(sessions, sessionId.ToLowerInvariant());
        try
        {
            if (!Directory.Exists(folder))
            {
                // Absent only when the nearest folder above it that exists can be listed: Directory.Exists answers false as well for
                // a folder it may not see (access denied, an offline share), and a home that cannot be read says nothing.
                if (!Absent(folder)) return GrokRead.Unavailable("The Grok home could not be listed.");
                return Directory.Exists(folder) ? ReadFolder(folder, cancellationToken, shown) : new GrokRead(GrokReadStatus.Missing);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return GrokRead.Unavailable(exception.Message); }
        return ReadFolder(folder, cancellationToken, shown);
    }

    /// <summary>
    /// Whether <paramref name="path"/> is known not to exist: the nearest folder above it that can be found is listed in full, and
    /// holds no entry of the next name down. That listing is the evidence, never an existence check, which answers false as well
    /// for what it may not see (access denied, an offline share). A listing refused throws; a path with no folder above it that
    /// can be found (an unmapped drive) is not known absent.
    /// </summary>
    private static bool Absent(string path)
    {
        for (var child = path; Path.GetDirectoryName(child) is { Length: > 0 } parent; child = parent)
        {
            HashSet<string> names;
            try { names = Listed(parent); }
            catch (DirectoryNotFoundException) { continue; }
            return !names.Contains(Path.GetFileName(child));
        }
        return false;
    }

    /// <summary>
    /// The names of every entry in <paramref name="folder"/> (hidden, system and link entries included), listed in full; throws
    /// when the folder cannot be listed, so a name missing from the answer is evidence that nothing of that name is there.
    /// </summary>
    private static HashSet<string> Listed(string folder) => new(
        new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false })
            .Select(entry => entry.Name), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the session in <paramref name="folder"/>, whose name is its id. The database is verified in full (a private copy, the
    /// manifest, every blob's hash, the ids) on every call, unless <paramref name="shown"/> says the turns are only for display (the
    /// catalog's import, the lead's <c>read</c>): then a session verified before at the root meta.json names now is taken from
    /// memory. Nothing that resumes a session or ends a turn is ever taken from memory: a database changed under an unchanged
    /// meta.json is found by the next full read.
    /// </summary>
    internal static GrokRead ReadFolder(string folder, CancellationToken cancellationToken = default, bool shown = false)
    {
        var id = Path.GetFileName(folder);
        if (!CanonicalGuid.IsValid(id)) return GrokRead.Unavailable("The folder's name is not a session id.");
        var database = Path.Combine(folder, GrokSessionDecoder.DatabaseFile);
        try
        {
            if ((new DirectoryInfo(folder).Attributes & FileAttributes.ReparsePoint) != 0) return GrokRead.Unavailable("The session's folder is a link, which SicTerm does not follow.");
            // A folder listed in full with no database (and no WAL) in it, whose own meta.json names no root, holds no turn: Grok closed
            // before its first message. It is an empty session, so a pane under its id starts again under a new one rather than waiting
            // on it forever. Only proof says so: a file that cannot be seen is never taken for one that is not there, and a folder with
            // no meta.json, a meta.json of another id, or one that names a root (a database gone for now: Grok writing, a sync, a
            // restore) or names it oddly is unavailable, never empty (EmptyOrNot).
            var entries = Listed(folder);
            if (EmptyOrNot(folder, entries) is { } noDatabase) return noDatabase;
            var before = GrokSessionDecoder.ReadMeta(folder);
            if (Identity(id, before) is { } mismatch) return GrokRead.Unavailable(mismatch);
            if (!File.Exists(database)) return GrokRead.Unavailable("The session has no database yet.");
            if (shown)
            {
                lock (Gate)
                {
                    if (Verified.TryGetValue(folder, out var known) && known.Root == before.Root) return new GrokRead(GrokReadStatus.Ready, Shown(known, before));
                }
            }
            var read = SqliteHistory.ReadPrivateCopy(database, connection => GrokSessionDecoder.ReadDatabase(connection, cancellationToken), CopyFolderOverride);
            if (!read.Ok) return GrokRead.Unavailable(read.Reason ?? "The session's database could not be read.");
            var stored = read.Value!;
            if (!string.Equals(stored.SessionId, id, StringComparison.Ordinal)) return GrokRead.Unavailable("The session's manifest names another session.");
            if (stored.Root != before.Root) return GrokRead.Unavailable("meta.json and the manifest name different roots; Grok is writing the session.");
            var after = GrokSessionDecoder.ReadMeta(folder);
            if (Identity(id, after) is { } changed) return GrokRead.Unavailable(changed);
            if (after.Root != stored.Root) return GrokRead.Unavailable("The session changed while it was read.");
            var session = Shown(new GrokSession(id, folder, database, stored.Root, null, false, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, stored.Turns)
                { UsedTokens = stored.UsedTokens, WindowTokens = stored.WindowTokens }, after);
            lock (Gate)
            {
                if (Verified.Count >= VerifiedLimit && !Verified.ContainsKey(folder)) Verified.Clear();
                Verified[folder] = session;
            }
            return new GrokRead(GrokReadStatus.Ready, session);
        }
        catch (OperationCanceledException) { throw; }
        catch (FileNotFoundException) { return GrokRead.Unavailable("The session has no meta.json yet."); }
        catch (Exception exception) when (SqliteHistory.IsReadFailure(exception)) { return GrokRead.Unavailable(exception.Message); }
    }

    /// <summary>The session as it was last verified in this run, for display alone, while a read of it does not verify; null when none was.</summary>
    internal static GrokSession? LastVerified(string grokHome, string sessionId)
    {
        if (!CanonicalGuid.IsValid(sessionId)) return null;
        lock (Gate) return Verified.GetValueOrDefault(Path.Combine(SessionsFolder(grokHome), sessionId.ToLowerInvariant()));
    }

    /// <summary>
    /// For a session folder listed in full (<paramref name="entries"/>) with no database and no WAL: Empty only on proof that the
    /// session has none yet, a meta.json of its own (its sessionId the folder's name) that names no root
    /// (<see cref="GrokSessionDecoder.NoDatabaseYet"/>); Unavailable otherwise: no meta.json, another id, a root named or
    /// malformed, anything unexpected. Null when the database or its WAL is there, for the full read.
    /// </summary>
    private static GrokRead? EmptyOrNot(string folder, HashSet<string> entries)
    {
        if (entries.Contains(GrokSessionDecoder.DatabaseFile) || entries.Contains(GrokSessionDecoder.DatabaseFile + "-wal")) return null;
        if (!entries.Contains(GrokSessionDecoder.MetaFile)) return GrokRead.Unavailable("The session's folder holds no database and no meta.json.");
        return GrokSessionDecoder.NoDatabaseYet(folder, Path.GetFileName(folder)) is { } reason ? GrokRead.Unavailable(reason) : new GrokRead(GrokReadStatus.Empty);
    }

    /// <summary>Why meta.json does not bind to the folder's session; null when it does.</summary>
    private static string? Identity(string id, GrokSessionDecoder.Meta meta)
    {
        if (!string.Equals(meta.SessionId, id, StringComparison.Ordinal)) return "meta.json names another session.";
        if (meta.Origin != GrokSessionDecoder.NativeOrigin) return "The session's origin (" + meta.Origin + ") is not one SicTerm reads yet.";
        return null;
    }

    /// <summary>The verified turns with meta.json's display fields as they are now.</summary>
    private static GrokSession Shown(GrokSession session, GrokSessionDecoder.Meta meta)
    {
        // Shown, never trusted: one workspace is where Grok says the session ran, several name none. It is never a resume folder (ToConversation).
        var workspace = meta.Workspaces.Count == 1 && Path.IsPathFullyQualified(meta.Workspaces[0]) ? Path.GetFullPath(meta.Workspaces[0]) : null;
        var created = (meta.CreatedAtMs is { } c ? SqliteHistory.FromUnixMilliseconds(c) : null) ?? session.Turns.FirstOrDefault()?.UserAt ?? DateTimeOffset.UnixEpoch;
        var lastTurn = session.Turns.LastOrDefault();
        var updated = (meta.UpdatedAtMs is { } u ? SqliteHistory.FromUnixMilliseconds(u) : null)
            ?? lastTurn?.EndedAt ?? lastTurn?.ReplyAt ?? lastTurn?.UserAt ?? created;
        return session with { Title = string.IsNullOrWhiteSpace(meta.Title) ? null : meta.Title, Archived = meta.Archived, Workspace = workspace, CreatedAt = created, UpdatedAt = updated };
    }

    /// <summary>
    /// The fingerprint a session is imported under, from meta.json alone: the decoder's version, the root (which fixes every turn)
    /// and the display fields. An unchanged one costs no database copy.
    /// </summary>
    private static string Fingerprint(GrokSessionDecoder.Meta meta) =>
        string.Join('|', DecoderVersion, meta.Root, meta.Title, meta.Archived, meta.UpdatedAtMs, string.Join(';', meta.Workspaces));

    /// <summary>What an import of a Grok home found: <see cref="ImportedSessions"/>, and the sessions not read this time, with why.</summary>
    public sealed record Imported(ImportedSessions Sessions, IReadOnlyList<string> Unavailable);

    /// <summary>
    /// The sessions whose fingerprint is not what <paramref name="known"/> gives for their id, read and verified, with their
    /// turns; the rest are counted, not read. A session with no turn yet is left out (not a conversation), and one that cannot be
    /// read this time is named in <see cref="Imported.Unavailable"/> and given no fingerprint, so the next import tries it again.
    /// </summary>
    public static Imported Read(AgentDefinition agent, Func<string, string?> known, CancellationToken cancellationToken = default)
    {
        if (HistoryScan.Elsewhere(agent) is { Reason: { } reason }) return new(new ImportedSessions([], 0), [reason]);
        var sessions = SessionsFolder(agent.HistoryDirectory);
        var imported = new List<(Conversation, string)>();
        var unavailable = new List<string>();
        var unchanged = 0;
        if (!Directory.Exists(sessions)) return new(new ImportedSessions(imported, 0), unavailable);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System, IgnoreInaccessible = false, RecurseSubdirectories = false };
        foreach (var folder in new DirectoryInfo(sessions).EnumerateDirectories("*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CanonicalGuid.IsValid(folder.Name) || folder.Name != folder.Name.ToLowerInvariant()) continue;
            string fingerprint;
            try
            {
                // A session shown to have no database yet holds no turn (Grok closed before its first message): not a conversation. One
                // with no such proof (a root named, another id, no meta.json) is not read this time, and is tried again.
                var entries = Listed(folder.FullName);
                if (EmptyOrNot(folder.FullName, entries) is { } noDatabase)
                {
                    if (noDatabase.Status == GrokReadStatus.Unavailable) unavailable.Add(folder.Name + ": " + noDatabase.Reason);
                    continue;
                }
                var meta = GrokSessionDecoder.ReadMeta(folder.FullName);
                fingerprint = Fingerprint(meta);
            }
            catch (Exception exception) when (SqliteHistory.IsReadFailure(exception)) { unavailable.Add(folder.Name + ": " + exception.Message); continue; }
            if (known(folder.Name) == fingerprint) { unchanged++; continue; }
            var read = ReadFolder(folder.FullName, cancellationToken, shown: true);
            if (read.Status == GrokReadStatus.Empty) continue;
            if (read is not { Status: GrokReadStatus.Ready, Session: { } session }) { unavailable.Add(folder.Name + ": " + read.Reason); continue; }
            if (session.Turns.Count == 0) continue;
            // Kept under the fingerprint of the first look: had meta.json moved on by the time the session was verified, the next
            // import finds the fingerprint changed and reads it again, so nothing newer is ever passed over.
            imported.Add((ToConversation(agent, session), fingerprint));
        }
        return new(new ImportedSessions(imported, unchanged), unavailable);
    }

    /// <summary>
    /// What a Grok home holds, for the removed-in-agent mark (<see cref="HistoryScan"/>): every entry of its sessions folder, listed in
    /// full (links, hidden and system entries included), each session held by its folder whatever a read of it would say: a session
    /// that cannot be read this time, or holds no turn yet, is held, never missing. Only a folder absent from a clean listing is
    /// gone. No sessions folder is <see cref="ScanCompleteness.Unavailable"/>; one reached through a link (itself or a folder above it), cannot be listed in full or holds
    /// more than <see cref="HistoryScan.EntryLimit"/> entries is <see cref="ScanCompleteness.Incomplete"/>. No database is opened.
    /// </summary>
    public static HistoryScan Scan(AgentDefinition agent)
    {
        if (HistoryScan.Elsewhere(agent) is { } elsewhere) return elsewhere;
        var sessions = SessionsFolder(agent.HistoryDirectory);
        try
        {
            if (!Directory.Exists(sessions)) return HistoryScan.Unavailable(sessions + " is not there.");
            if (HistoryScan.Redirected(sessions) is { } redirected) return redirected;
            if (HistoryScan.ListUpTo(sessions, HistoryScan.Limit) is not { } entries) return HistoryScan.Incomplete(sessions + " holds more than " + HistoryScan.Limit + " entries.");
            var names = entries.Select(entry => entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Unrelated sidecars and empty directories do not establish that any transcripts remain.
            return HistoryScan.Complete((id, _) => names.Contains(id), !entries.Any(entry => entry is DirectoryInfo
                && CanonicalGuid.IsValid(entry.Name) && File.Exists(Path.Combine(entry.FullName, GrokSessionDecoder.DatabaseFile))));
        }
        catch (Exception exception) when (HistoryScan.IsScanFailure(exception)) { return HistoryScan.Incomplete(exception.Message); }
    }

    /// <summary>
    /// The session as the catalog keeps it: "You" and "Grok" blocks of the requests and visible replies, in order (no reasoning, no
    /// hidden context), titled by Grok's own title unless it only repeats the first request. It records no folder: meta.json's
    /// workspacePaths lie outside the hash chain and are never verified, so the folder a conversation resumes in is the one SicTerm
    /// itself started or linked it in (its folder record, or the pane it is open in), and without one the conversation is linked
    /// to a folder with Link before it can resume.
    /// </summary>
    public static Conversation ToConversation(AgentDefinition agent, GrokSession session)
    {
        var text = new List<string>();
        string? firstUser = null, firstMeaningful = null;
        foreach (var turn in session.Turns)
        {
            if (turn.UserText.Length > 0)
            {
                firstUser ??= turn.UserText;
                if (firstMeaningful is null && ConversationTitles.IsMeaningful(turn.UserText)) firstMeaningful = turn.UserText;
                text.Add("You\n" + turn.UserText);
            }
            if (turn.Reply.Length > 0) text.Add(agent.Name + "\n" + turn.Reply);
        }
        var (title, fromPrompt) = ConversationTitles.FromSource(session.Title, firstUser, firstMeaningful);
        return new Conversation(agent.Id, session.SessionId, title, null, session.CreatedAt, session.UpdatedAt, session.Database,
            agent.HistoryDirectory, string.Join("\n\n", text), TitleFromPrompt: fromPrompt);
    }

    /// <summary>
    /// The check an exact resume makes, from a full read (never from memory): Ready for a verified session with at least one turn;
    /// SessionMissing for a session that is verified absent (its home listed without it) or holds no turn (nothing to resume; Grok
    /// would refuse its id for a new session, <see cref="IdTaken"/>); Unavailable for one that cannot be read this time, which never
    /// starts anything in its place. A conversation the catalog already holds (<paramref name="known"/>, so it had a turn when it was
    /// read) is never answered missing: found with no turn, with no database, or with its folder gone, it is Unavailable, so nothing
    /// replaces its id by itself; the pane offers Start new session here, and the user chooses.
    /// </summary>
    public static ResumeVerdict Check(AgentDefinition agent, string sessionId, bool known = false) => agent.Host is not null ? ResumeVerdict.Unavailable : Read(agent.HistoryDirectory, sessionId) switch
    {
        { Status: GrokReadStatus.Ready, Session.Turns.Count: > 0 } => ResumeVerdict.Ready,
        { Status: GrokReadStatus.Ready or GrokReadStatus.Empty or GrokReadStatus.Missing } => known ? ResumeVerdict.Unavailable : ResumeVerdict.SessionMissing,
        _ => ResumeVerdict.Unavailable
    };

    /// <summary>Forgets every verified session (tests).</summary>
    internal static void ClearCache() { lock (Gate) Verified.Clear(); }

    /// <summary>Forgets the verified sessions under <paramref name="folder"/> alone (tests), so tests reading other homes beside it keep theirs.</summary>
    internal static void ForgetUnder(string folder)
    {
        var prefix = Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        lock (Gate) foreach (var key in Verified.Keys.Where(key => key.StartsWith(prefix, LocalPaths.Comparison)).ToList()) Verified.Remove(key);
    }
}
