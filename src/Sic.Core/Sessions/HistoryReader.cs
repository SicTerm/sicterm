using System.Collections.Concurrent;
using Sic.Core.Agents;

namespace Sic.Core.Sessions;

/// <summary>
/// Where <see cref="HistoryReader"/> puts what it reads, and what it asks of the last read: the catalog on Windows, or the bridge to it on a
/// Linux host. Sources are <c>agent|path</c>, the path as the machine the reader runs on writes it.
/// </summary>
internal interface IHistorySink
{
    /// <summary>What each source looked like when it was last read, with what this read has recorded since.</summary>
    Dictionary<string, string> Fingerprints { get; }

    /// <summary>The conversation each of the agent's sources was read for, by its key, and the source its record now names.</summary>
    IReadOnlyDictionary<string, (string Key, string? SourcePath)> Owners { get; }

    /// <summary>Whether conversations of the agent are marked removed, or were removed from SicTerm and not imported since (<see cref="ConversationCatalog.RemovedOrDeleted"/>).</summary>
    bool Investigating { get; }

    /// <summary>Records a conversation, and the fingerprint of the source it was read from. With <paramref name="commit"/> false nothing is made durable before the next <see cref="Commit"/>.</summary>
    void Write(Conversation conversation, string source, string fingerprint, bool commit = true);

    /// <summary>Records the fingerprint of a source of many conversations, or of none.</summary>
    void Wrote(string source, string fingerprint);

    /// <summary>Whether judging <paramref name="scan"/> would mark or drop a conversation not marked yet (<see cref="ConversationCatalog.Batch.WouldRemove"/>).</summary>
    bool WouldRemove(HistoryScan scan);

    /// <summary>Makes what was written durable and, with a complete <paramref name="scan"/>, judges it in the same step. True when it was judged.</summary>
    bool Commit(HistoryScan? scan = null);

    /// <summary>
    /// A transcript the catalog has a conversation of this home at, inside a WSL distribution the home is not in; null when there is none. It
    /// is not looked for, since that starts the distribution, so no scan can say its conversation is gone.
    /// </summary>
    string? OutOfReach => null;

    /// <summary>The scan did not complete, so nothing is judged by it.</summary>
    void NotJudged(HistoryScan scan);

    void Unchanged(int count);
    void Failed(string source, Exception exception);
    /// <summary>A conversation's file that could not be opened, or is damaged past telling whose it is: a failure that is that file's alone. Damage is a <see cref="DamagedTranscriptException"/>.</summary>
    void Skipped(HistoryFileStamp file, Exception exception) => Failed(file.Path, exception);
    void Warn(string warning);
    void Unlisted(string sessionId);
}

/// <summary>A conversation's file as it was when it could not be read.</summary>
/// <param name="Path">Where it is, as sources are written.</param>
/// <param name="Length">Its size in bytes.</param>
/// <param name="Written">Its last write, in UTC ticks.</param>
public sealed record HistoryFileStamp(string Path, long Length, long Written);

/// <summary>
/// Reads one agent's history home into an <see cref="IHistorySink"/>: the whole of a refresh but for the catalog, so that the same code, with
/// the same checks before anything is found gone, runs on this PC and inside a Linux host.
/// </summary>
internal static class HistoryReader
{
    /// <summary>
    /// Part of every fingerprint. Raise it when what an import writes for an unchanged source changes (a reader reads more, a title
    /// rule changes, the full-text limit moves), so that every source is read again once. 3: Codex's AGENTS.md preamble no longer
    /// titles a conversation (October 24, 2026). 4: OpenCode 2.5's replies are read from session_part (December 16, 2026). 5: a Codex
    /// thread's name in session_index.jsonl titles its conversation, and OpenCode's "New session - <time>" titles none (December 17, 2026).
    /// 6: a sub-agent's conversation is titled by the role and ask of its opening pointer, and an agent's "Task file &lt;nonce&gt;"
    /// title counts as none (December 18, 2026). 7: each title says whether the agent gave it or it was made from the first
    /// request (Conversation.TitleFromPrompt), and Antigravity's own conversation titles are read (December 19, 2026).
    /// </summary>
    internal const int ImportVersion = 7;

    /// <summary>Whether a recorded transcript is in a WSL distribution while the agent's home is not: a look for it would start the distribution, which reading the home does not.</summary>
    internal static bool OutOfReach(AgentDefinition agent, string? recorded) => agent.Host is null && Hosts.WslShares.IsShare(recorded) && !Hosts.WslShares.IsShare(agent.HistoryDirectory);

    /// <summary>
    /// Reads what changed in the agent's home since <see cref="IHistorySink.Fingerprints"/>, then scans the whole of it. A failure of the home as
    /// a whole is thrown (<see cref="IsSourceError"/>); what was written before it stands.
    /// </summary>
    public static void Read(AgentDefinition agent, IHistorySink sink, long fullTextLimit, CancellationToken cancellationToken)
    {
        var fingerprints = sink.Fingerprints;
        // After the agent's import, a scan of its whole home: a conversation of that home it does not hold is marked removed in
        // the agent when pinned or guarded and otherwise dropped from the catalog, and one it holds again has its mark cleared, as the
        // sink commits. A scan that could not finish clean (HistoryScan) changes nothing. A complete one that would mark or drop a
        // conversation not yet marked is made again by <paramref name="confirm"/>, when given, with every transcript's session
        // read from disk now rather than taken from an earlier read, and only that one, complete too, is judged.
        HistoryScan? Settled(HistoryScan scan, Func<HistoryScan>? confirm = null)
        {
            if (scan.IsComplete && sink.OutOfReach is { } unseen) scan = HistoryScan.Incomplete(unseen + " is in a WSL distribution and was not looked for.");
            if (scan.IsComplete && confirm is not null && sink.WouldRemove(scan)) scan = confirm();
            if (scan.IsComplete) return scan;
            sink.NotJudged(scan);
            return null;
        }
        // Antigravity's conversations: its history.jsonl names each one's folder, and its transcript is read again only when
        // the conversation's fingerprint moved (AgyHistoryReader). There is no whole-source fingerprint to skip on, since a
        // reply changes the transcript and not history.jsonl; listing them costs one look at each transcript's size and time.
        if (agent.ToolId == "agy")
        {
            var history = Path.Combine(agent.HistoryDirectory, AgyHistoryReader.HistoryFile);
            if (!File.Exists(history)) { sink.NotJudged(HistoryScan.Unavailable(history + " is not there.")); return; }
            var source = agent.Id + "|" + history;
            var conversations = AgyHistoryReader.Read(agent, id => KnownSession(fingerprints, source, id), fullTextLimit);
            foreach (var (conversation, sessionFingerprint) in conversations.Imported)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sink.Write(conversation, source + "#" + conversation.SessionId, ImportVersion + ":" + sessionFingerprint);
            }
            sink.Unchanged(conversations.Unchanged);
            foreach (var id in conversations.Unlisted ?? []) sink.Unlisted(id);
            // The scan asks whether each transcript is there, not what it holds, so one that could not be read is held all the same.
            foreach (var (path, error) in conversations.Failed ?? []) Fail(sink, path, error);
            sink.Commit(Settled(AgyHistoryReader.Scan(agent)));
            return;
        }
        // Grok keeps each session in a folder of its own, with its own meta.json and database. Each session's fingerprint
        // comes from meta.json alone (its root fixes every turn), so an unchanged session costs one small read; a changed
        // one is read from a private copy of its database and verified (GrokHistoryReader). A session not readable this time
        // (Grok mid-write, a file held) is named in the warnings, not counted a failure, and read again next refresh.
        if (agent.ToolId == "grok")
        {
            var sessions = GrokHistoryReader.SessionsFolder(agent.HistoryDirectory);
            if (!Directory.Exists(sessions)) { sink.NotJudged(HistoryScan.Unavailable(sessions + " is not there.")); return; }
            var source = agent.Id + "|" + sessions;
            var read = GrokHistoryReader.Read(agent, id => KnownSession(fingerprints, source, id), cancellationToken);
            foreach (var (conversation, sessionFingerprint) in read.Sessions.Imported)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sink.Write(conversation, source + "#" + conversation.SessionId, ImportVersion + ":" + sessionFingerprint);
            }
            sink.Unchanged(read.Sessions.Unchanged);
            foreach (var reason in read.Unavailable) sink.Warn(sessions + ": not read this time: " + reason);
            sink.Commit(Settled(GrokHistoryReader.Scan(agent)));
            return;
        }
        if (agent.ToolId == "opencode")
        {
            var database = Path.Combine(agent.HistoryDirectory, OpenCodeHistoryReader.DatabaseName);
            if (!File.Exists(database)) { sink.NotJudged(HistoryScan.Unavailable(database + " is not there.")); return; }
            // The database as a whole first: untouched since the last import, nothing in it is read. Changed, each session is
            // listed with a fingerprint of its row and its messages, and only the
            // sessions whose fingerprint moved have their messages read; the fingerprints are kept per session.
            var fingerprint = Fingerprint(database) + "|" + Fingerprint(database + "-wal");
            var source = agent.Id + "|" + database;
            // Kept apart under the same fingerprint once a scan of the database for the removed-in-agent mark completed: an
            // untouched database whose sessions were already scanned has nothing new to say of any of them.
            var scanned = source + "|scanned";
            if (fingerprints.GetValueOrDefault(source) == fingerprint && fingerprints.GetValueOrDefault(scanned) == fingerprint) { sink.Unchanged(1); return; }
            string? Known(string sessionId) => KnownSession(fingerprints, source, sessionId);
            var sessions = OpenCodeHistoryReader.Read(agent, Known);
            foreach (var (conversation, sessionFingerprint) in sessions.Imported)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sink.Write(conversation, source + "#" + conversation.SessionId, ImportVersion + ":" + sessionFingerprint);
            }
            sink.Unchanged(sessions.Unchanged);
            foreach (var id in sessions.Unlisted ?? []) sink.Unlisted(id);
            sink.Wrote(source, fingerprint);
            var scan = OpenCodeHistoryReader.Scan(agent);
            // Recorded only once the scan was judged and made durable: a scan not judged (the agent switched off meanwhile) is made again.
            if (sink.Commit(Settled(scan))) { sink.Wrote(scanned, fingerprint); sink.Commit(); }
            return;
        }
        // The transcripts are parsed on several threads and written here, on this one, in the order they finish: a refresh
        // that finds several active transcripts changed (the day's sessions, tens of megabytes each) takes about the
        // longest parse instead of their sum. An enumeration that fails part-way still commits what was written before it.
        Exception? stopped = null;
        // The transcripts whose session the import knows now, each with that session as read inside it (read now, or unchanged
        // since it was read for the conversation its fingerprint belongs to), and how many it could not read.
        var established = new Dictionary<string, string>(LocalPaths.Comparer);
        var unread = 0;
        // The lister reads the fingerprints on its own thread while this one records new ones, so it gets a copy as they stand now.
        var knownAtStart = new Dictionary<string, string>(fingerprints, fingerprints.Comparer);
        // Codex's own thread names, read once a refresh: a rename moves the rollout's fingerprint, so it is imported again under it.
        var threadNames = agent.ToolId == "codex" ? CodexSessionIndex.Read(agent.HistoryDirectory) : null;
        // Conversations marked removed, or removed from SicTerm and not imported since: transcripts unchanged by their
        // fingerprint, and archived rollouts, are then read for the session they hold, not taken on trust.
        var investigating = sink.Investigating;
        var parser = new TranscriptParser(agent, fullTextLimit, knownAtStart, sink.Owners, investigating, threadNames, cancellationToken);
        foreach (var result in parser.Results())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (result)
            {
                case TranscriptParser.Unchanged known: sink.Unchanged(1); established[known.Path] = SessionOf(known.Owner); break;
                case TranscriptParser.Failed failedFile: Fail(sink, failedFile.Path, failedFile.Error); unread++; break;
                case TranscriptParser.Stopped stop: stopped = stop.Error; break;
                case TranscriptParser.Parsed parsed:
                    sink.Write(parsed.Conversation, parsed.Source, parsed.Fingerprint);
                    established[parsed.Path] = parsed.Conversation.SessionId;
                    break;
            }
        }
        sink.Commit();
        if (stopped is not null) throw stopped;
        // The session inside each transcript the import read, read from disk now, for the confirmation below; one that differs from
        // the session it was read for is noted (moved), with the session it holds now.
        var moved = new Dictionary<string, string>(LocalPaths.Comparer);
        string? ReadNow(string path)
        {
            if (!established.TryGetValue(path, out var known)) return null;
            var now = SessionNow(agent, path);
            if (now is not null && !string.Equals(now, known, StringComparison.OrdinalIgnoreCase)) moved[path] = now;
            return now;
        }
        // The transcripts Claude Code and Codex keep, listed again in full for the mark: the import's own listing passes over linked
        // and system files. A transcript's session is the id inside it, which its name only suggests, so the mark judges nothing
        // while any transcript is unread: one moved under another name and held by another program would leave its session
        // looking gone. A transcript the scan finds that the import did not read (TranscriptScan) stops it the same way. Before a
        // conversation not yet marked is marked or dropped, every transcript, active and archived, is read again for the session it
        // holds now: one replaced since with another session's, at the same size and write time, is not taken for the one read there before.
        // Held back until the transcripts found moved are settled below; null when the scan, or its confirmation, did not complete, and
        // then nothing found moved is written either (one transcript unread leaves them all unsettled).
        var confirmed = Settled(unread == 0 ? TranscriptScan.Scan(agent, path => established.GetValueOrDefault(path), live: investigating)
            : HistoryScan.Incomplete(unread + " transcript(s) could not be read, so the sessions they hold are not known."),
            confirm: () => TranscriptScan.Scan(agent, ReadNow, live: true));
        // A transcript the confirmation found holding another session than the one it was read for (put there at that size and
        // time) is read again in full, so the conversation inside it is recorded where it is, its source repaired and its
        // fingerprint its own, rather than left pointing at a path it is no longer at. Every one is read before anything is
        // written, and nothing commits on the way (Commit would judge the scan): only when each reads clean, as the session its
        // first line names, are they written and the scan kept to be judged. One that does not (unreadable, or naming another
        // session further in) leaves the sessions on disk unsettled, so the agent has nothing marked or dropped this refresh.
        if (confirmed is not null && moved.Count > 0)
        {
            var repaired = new List<TranscriptParser.Parsed>();
            foreach (var (path, now) in moved)
                switch (parser.ParseOne(path))
                {
                    case TranscriptParser.Parsed parsed when string.Equals(parsed.Conversation.SessionId, now, StringComparison.OrdinalIgnoreCase):
                        repaired.Add(parsed);
                        break;
                    case TranscriptParser.Failed failedFile: sink.Failed(failedFile.Path, failedFile.Error); break;
                    default: sink.Failed(path, new InvalidDataException("The transcript holds another session than its first line names.")); break;
                }
            if (repaired.Count == moved.Count)
            {
                foreach (var parsed in repaired)
                {
                    sink.Write(parsed.Conversation, parsed.Source, parsed.Fingerprint, commit: false);
                    established[parsed.Path] = parsed.Conversation.SessionId;
                }
            }
            else
            {
                sink.NotJudged(HistoryScan.Incomplete((moved.Count - repaired.Count) + " transcript(s) changed as they were read, so the sessions they hold are not known."));
                confirmed = null;
            }
        }
        sink.Commit(confirmed);
    }

    /// <summary>
    /// Lists an agent's transcripts and parses the changed ones on a few threads at once, handing each result to the caller's
    /// thread as it finishes. At most <see cref="Parallelism"/> parses run together, and a parse waits for the writer while
    /// <see cref="BufferedResults"/> results stand unwritten, so a first import of hundreds of transcripts never holds more than a
    /// few of them in memory. Cancelling stops the listing, the parses and the hand-over alike.
    /// </summary>
    private sealed class TranscriptParser(AgentDefinition agent, long fullTextLimit, IReadOnlyDictionary<string, string> known,
        IReadOnlyDictionary<string, (string Key, string? SourcePath)> owners, bool verifyOwners, IReadOnlyDictionary<string, string>? threadNames,
        CancellationToken cancellationToken)
    {
        /// <summary>Parses at once: the cores less one for the rest of the app, and no more than the active transcripts there usually are.</summary>
        internal static readonly int Parallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 6);
        private static readonly int BufferedResults = Parallelism * 2;

        internal abstract record Result;
        /// <summary>A transcript unchanged since it was read for <see cref="Owner"/>, the key of the conversation inside it.</summary>
        internal sealed record Unchanged(string Path, string Owner) : Result;
        internal sealed record Parsed(Conversation Conversation, string Source, string Fingerprint, string Path) : Result;
        internal sealed record Failed(string Path, Exception Error) : Result;
        /// <summary>The listing itself failed (a folder that cannot be read, the 10,000-file limit): what was listed before stands.</summary>
        internal sealed record Stopped(Exception Error) : Result;

        internal IEnumerable<Result> Results()
        {
            using var results = new BlockingCollection<Result>(BufferedResults);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var producer = Task.Run(() => ProduceAsync(results, stop.Token), CancellationToken.None);
            try
            {
                foreach (var result in results.GetConsumingEnumerable(cancellationToken)) yield return result;
            }
            finally
            {
                // The consumer left early (cancelled, or a write failed): the parses still running are let go and waited for, so
                // none is left adding to a collection nobody reads.
                stop.Cancel();
                try { producer.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
            }
        }

        private async Task ProduceAsync(BlockingCollection<Result> results, CancellationToken token)
        {
            using var slots = new SemaphoreSlim(Parallelism);
            var parses = new List<Task>();
            try
            {
                var count = 0;
                foreach (var file in SourceFiles(agent))
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > 10000) throw new InvalidDataException("Indexing stopped at the 10,000-file safety limit for this source.");
                    string fingerprint;
                    var source = agent.Id + "|" + file.FullName;
                    // A file gone or unreadable since it was listed is one failure among the rest, not the end of the listing.
                    try { fingerprint = Fingerprint(file) + ThreadSuffix(file.FullName); }
                    catch (Exception exception) when (IsSourceError(exception)) { results.Add(new Failed(file.FullName, exception), token); continue; }
                    if (known.GetValueOrDefault(source) == fingerprint && Owner(source, file.FullName) is { } owner) { results.Add(new Unchanged(file.FullName, owner), token); continue; }
                    await slots.WaitAsync(token).ConfigureAwait(false);
                    parses.Add(Task.Run(() =>
                    {
                        try { results.Add(Parse(file, source, fingerprint, token), token); }
                        finally { slots.Release(); }
                    }, token));
                }
            }
            catch (Exception exception) when (IsSourceError(exception) && !token.IsCancellationRequested)
            {
                try { results.Add(new Stopped(exception), token); } catch (OperationCanceledException) { }
            }
            finally
            {
                try { await Task.WhenAll(parses).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                results.CompleteAdding();
            }
        }

        /// <summary>Whether the transcript at <paramref name="path"/> holds <paramref name="session"/>; false when it cannot be read, so it is read in full.</summary>
        private bool Holds(string path, string session)
        {
            try { return string.Equals(TranscriptReader.ReadSessionId(agent, path), session, StringComparison.OrdinalIgnoreCase); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { return false; }
        }

        /// <summary>
        /// The conversation <paramref name="source"/> was read for, when its fingerprint can stand for it: null for a source that names
        /// none (read before fingerprints named their conversation, or its conversation deleted), and for one read for a conversation
        /// whose record now points at another transcript that is not there (the transcript moved back to where it was): such a file
        /// is read again, so the record follows it. A record pointing at another transcript that is there (a copy) stands as it is, and so
        /// does one pointing into a WSL distribution, which a look alone would start.
        /// </summary>
        private string? Owner(string source, string path)
        {
            if (!owners.TryGetValue(source, out var owner)) return null;
            if (owner.SourcePath is { } recorded && !string.Equals(recorded, path, LocalPaths.Comparison) && !OutOfReach(agent, recorded) && !File.Exists(recorded)) return null;
            // While the agent has conversations marked removed, or removed from SicTerm and not imported since, the session inside the
            // file is read too: a removed conversation's transcript put at another's path, with that path's size and write time, is
            // read again for the conversation it holds.
            if (verifyOwners && !Holds(path, SessionOf(owner.Key))) return null;
            return owner.Key;
        }

        /// <summary>The transcript at <paramref name="path"/> read now, whatever its fingerprint says: for one found holding another session than it was read for.</summary>
        internal Result ParseOne(string path)
        {
            FileInfo file;
            string fingerprint;
            try { file = new FileInfo(path); fingerprint = Fingerprint(file) + ThreadSuffix(file.FullName); }
            catch (Exception exception) when (IsSourceError(exception)) { return new Failed(path, exception); }
            return Parse(file, agent.Id + "|" + file.FullName, fingerprint, cancellationToken);
        }

        private Result Parse(FileInfo file, string source, string fingerprint, CancellationToken token)
        {
            InvalidDataException NotHere() => new("The history on " + agent.Host + " is not read.");
            try
            {
                token.ThrowIfCancellationRequested();
                if (file.Length > fullTextLimit)
                {
                    var note = $"Transcript is {file.Length / 1048576.0:N1} MiB, above the {fullTextLimit / 1048576.0:N0} MiB full-text limit. Identity, timing and the first message were imported; its text is not searchable.";
                    return new Parsed(Named(TranscriptReader.ReadMetadata(agent, file.FullName, note) ?? throw NotHere()), source, fingerprint, file.FullName);
                }
                return new Parsed(Named(TranscriptReader.ReadJsonLines(agent, file.FullName) ?? throw NotHere()), source, fingerprint, file.FullName);
            }
            catch (Exception exception) when (IsSourceError(exception)) { return new Failed(file.FullName, exception); }
        }

        /// <summary>The thread's name from Codex's session index as part of the rollout's fingerprint, so a rename imports the rollout again.</summary>
        private string ThreadSuffix(string path) =>
            threadNames is not null && CodexSessionIndex.SessionIdOf(path) is { } id && threadNames.TryGetValue(id, out var name) ? "|" + name : "";

        /// <summary>
        /// The conversation under its thread's name from Codex's session index, when Codex named it (a "Task file &lt;nonce&gt;" name
        /// names nothing). A name that only repeats the first request's start, as Codex writes one it could not summarize ("What are
        /// the top places to visit in Yellowstone national pa…"), is no name of Codex's: the title stays the one made from the
        /// request, whole, and still counts as made from it.
        /// </summary>
        private Conversation Named(Conversation conversation)
        {
            if (threadNames is null || !threadNames.TryGetValue(conversation.SessionId, out var name) || ConversationTitles.IsLegacyTaskTitle(name)) return conversation;
            if (conversation.TitleFromPrompt && ConversationTitles.IsPromptEcho(name, conversation.Title)) return conversation;
            return conversation with { Title = ConversationTitles.Resolve(name, null), TitleFromPrompt = false };
        }
    }

    /// <summary>
    /// Tells the sink of a transcript that was not read: skipped, when it could not be opened or is damaged, and a failure like any other when it is
    /// whole but not one SicTerm lists (no conversation ID, or two), or is gone since it was listed.
    /// </summary>
    private static void Fail(IHistorySink sink, string path, Exception error)
    {
        if (error is UnauthorizedAccessException or IOException and not (FileNotFoundException or DirectoryNotFoundException))
        {
            try
            {
                var file = new FileInfo(path);
                if (file.Exists) { sink.Skipped(new(path, file.Length, file.LastWriteTimeUtc.Ticks), error); return; }
            }
            catch (Exception exception) when (IsSourceError(exception)) { }
        }
        sink.Failed(path, error);
    }

    /// <summary>The fingerprint a session of a whole-folder or database source was last imported under, when it was by this <see cref="ImportVersion"/>.</summary>
    private static string? KnownSession(IReadOnlyDictionary<string, string> fingerprints, string source, string sessionId) =>
        fingerprints.GetValueOrDefault(source + "#" + sessionId) is { } kept && kept.StartsWith(ImportVersion + ":", StringComparison.Ordinal) ? kept[(ImportVersion.ToString().Length + 1)..] : null;

    internal static bool IsSourceError(Exception exception) => exception is IOException or InvalidDataException or UnauthorizedAccessException
        or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or ArgumentException or OverflowException;

    /// <summary>The session inside the transcript at <paramref name="path"/>, read from the file now; null when it cannot be read cleanly.</summary>
    private static string? SessionNow(AgentDefinition agent, string path)
    {
        try { return TranscriptReader.ReadSessionId(agent, path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>The session id in a conversation key (<c>agent:session</c>).</summary>
    private static string SessionOf(string key) => key[(key.IndexOf(':') + 1)..];

    /// <summary>
    /// Whether <paramref name="recorded"/>, a transcript's import fingerprint, still describes the file at <paramref name="path"/> as
    /// it is now (its size and write time; Codex's thread name, which follows them, is not looked at). False for a file not there.
    /// </summary>
    public static bool FingerprintMatches(string recorded, string path)
    {
        var now = Fingerprint(path);
        return recorded == now || recorded.StartsWith(now + "|", StringComparison.Ordinal);
    }

    private static string Fingerprint(string path) => Fingerprint(new FileInfo(path));

    private static string Fingerprint(FileInfo file) =>
        ImportVersion + ":" + (file.Exists ? file.Length + ":" + file.LastWriteTimeUtc.Ticks : "missing");

    /// <summary>The agent's transcripts, as the listing describes them: a <see cref="FileInfo"/> from the listing already carries the size and time the fingerprint needs, so no file is asked again.</summary>
    private static IEnumerable<FileInfo> SourceFiles(AgentDefinition agent)
    {
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            IgnoreInaccessible = false, RecurseSubdirectories = agent.ToolId == "codex"
        };
        if (agent.ToolId == "claude")
        {
            var projects = Path.Combine(agent.HistoryDirectory, "projects");
            if (!Directory.Exists(projects)) yield break;
            foreach (var project in new DirectoryInfo(projects).EnumerateDirectories("*", options))
                foreach (var file in project.EnumerateFiles("*.jsonl", options)) yield return file;
        }
        else if (agent.ToolId == "codex")
        {
            var sessions = Path.Combine(agent.HistoryDirectory, "sessions");
            if (!Directory.Exists(sessions)) yield break;
            foreach (var file in new DirectoryInfo(sessions).EnumerateFiles("rollout-*.jsonl", options)) yield return file;
        }
    }
}
