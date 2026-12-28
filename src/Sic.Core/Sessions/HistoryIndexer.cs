using System.Collections.Concurrent;
using Sic.Core.Agents;
using Sic.Core.Hosts;

namespace Sic.Core.Sessions;

/// <summary>
/// <see cref="MetadataOnly"/> counts transcripts above the full-text limit that were imported as identity plus a bounded excerpt.
/// <see cref="Unlisted"/> names the sessions in an agent's database left out because their id is in a form SicTerm does not
/// resume; the database's other sessions were read (docs/decisions/unlisted-sessions.md). <see cref="MarkedRemoved"/> counts the
/// pinned or guarded conversations a complete scan of their agent's history found gone, kept and marked removed in their agent;
/// <see cref="Dropped"/> names the unpinned ones it found gone, dropped from the
/// catalog (Deleted Sessions, option 1); and <see cref="Restored"/> counts those a scan found back still marked, their mark cleared
/// (<see cref="HistoryScan"/>). One whose source is imported again has its mark cleared as it is written, and is counted imported. <see cref="Incomplete"/> names the agents on
/// another host, or with their history in a WSL distribution, whose history was not read, or not to its end, with why: what the catalog holds of them stands.
/// <see cref="Skipped"/> names, of the failures, the conversations' files that could not be opened or are damaged, the first <see cref="SkippedHistory.MostTold"/> of them, and which of the two it was;
/// <see cref="HomesFailed"/> the agents on this PC whose history as a whole could not be read, or not to its end.
/// </summary>
public sealed record IndexResult(int Imported, int Unchanged, int Failed, IReadOnlyList<string> Warnings, int MetadataOnly = 0,
    IReadOnlyList<(AgentDefinition Agent, string SessionId)>? Unlisted = null, int MarkedRemoved = 0, int Restored = 0, IReadOnlyList<string>? Dropped = null,
    IReadOnlyList<(AgentDefinition Agent, string Reason)>? Incomplete = null, IReadOnlyList<(AgentDefinition Agent, HistoryFileStamp File, bool Damaged)>? Skipped = null,
    IReadOnlyList<(AgentDefinition Agent, string Reason)>? HomesFailed = null);

/// <summary>
/// Imports agent histories into the rebuildable catalog. A transcript above <see cref="DefaultFullTextLimit"/> is not
/// skipped: it is streamed once for identity, folder, title, timing and a first-message excerpt and stored with
/// <see cref="Conversation.TextIndexed"/> = false. Full-text indexing of such files is deferred; see docs/decisions/large-transcripts.md.
/// Each source's fingerprint (size and write time) is kept in the catalog with the conversations it produced, so a launch
/// re-reads only the sources that changed since the catalog last saw them. The transcripts that did change are parsed
/// several at a time (<see cref="HistoryReader"/>) and written one at a time, since parsing is what a refresh spends its
/// time on: on a real history the three largest transcripts, 16 to 35 MB each, parsed in 335 ms one after another and in
/// 104 ms together, while writing their rows took 2 to 16 ms (October 16, 2026).
/// </summary>
public sealed class HistoryIndexer(ConversationCatalog catalog, long fullTextLimit = HistoryIndexer.DefaultFullTextLimit)
{
    /// <summary>Above this size the whole message text is not loaded; the parser and the catalog still hold a transcript's text in memory in one piece.</summary>
    public const long DefaultFullTextLimit = 64L * 1024 * 1024;
    /// <summary>
    /// Writes made durable this many conversations, or this long, apart: a long first import is not lost whole to a quit midway,
    /// and a write from elsewhere (a new session's row, say) waits at most this long for the import's transaction.
    /// </summary>
    private const int CommitEvery = 200;
    private static readonly TimeSpan CommitAfter = TimeSpan.FromMilliseconds(500);
    private readonly ConversationCatalog _catalog = catalog;
    private readonly long _fullTextLimit = fullTextLimit;
    private Dictionary<string, string>? _fingerprints;
    /// <summary>Sources whose fingerprints were deleted from the catalog elsewhere (a Remove from SicTerm), dropped from the copy at the next refresh.</summary>
    private readonly ConcurrentQueue<string> _forgotten = new();

    /// <summary>
    /// Drops <paramref name="sources"/> from this indexer's copy of the fingerprints at its next refresh, as the catalog dropped them
    /// (<see cref="ConversationCatalog.Removal.ForgottenSources"/>): a source put back unchanged is then imported again. Safe from any thread.
    /// </summary>
    public void Forget(IEnumerable<string> sources) { foreach (var source in sources) _forgotten.Enqueue(source); }

    /// <summary>
    /// Whether a conversation (by key) is pinned in Sessions, asked by a complete scan of each conversation it finds gone: a pinned
    /// one is kept and marked removed in its agent. Asked on the
    /// refresh's own thread while it holds <see cref="RemovalGate"/>, right before the scan's decisions are committed, so it must be
    /// safe from any thread and answer the pins as they stand then. Unset, none is pinned.
    /// </summary>
    public Func<string, bool>? Pinned { get; init; }

    /// <summary>
    /// Held by a refresh from the moment it asks <see cref="Pinned"/> and <see cref="AgentEnabled"/> about a scan until that scan's
    /// decisions are committed: whoever changes the pins, or switches an agent off, under the same lock is either seen by the scan or
    /// comes after its commit, never between. Unset, the indexer's own.
    /// </summary>
    public object? RemovalGate { get; init; }

    /// <summary>
    /// Whether the agent (by id) is still switched on, asked under <see cref="RemovalGate"/> right before its scan is judged: one
    /// switched off since the refresh began is not judged, its conversations neither marked nor dropped. Unset, every agent read is.
    /// </summary>
    public Func<string, bool>? AgentEnabled { get; init; }

    /// <summary>
    /// Whether the app has stopped taking removals (its <see cref="Sessions.RemovalGate"/> closed as it shuts down), asked under
    /// <see cref="RemovalGate"/> right before a scan is judged: once it has, no scan is judged, so nothing is marked or dropped after the
    /// close has followed through on the drops told and written its layout. Unset, removals are always taken.
    /// </summary>
    public Func<bool>? RemovalsClosed { get; init; }

    /// <summary>
    /// The conversations a scan dropped from the catalog, told once the commit that dropped them has succeeded, agent by agent, on the
    /// refresh's own thread and while it still holds <see cref="RemovalGate"/>, so a refresh cancelled or failing later still reports
    /// every drop made durable before it. It must only take note of them (it runs under the gate).
    /// </summary>
    public Action<IReadOnlyList<string>>? DroppedCommitted { get; init; }

    /// <summary>For tests: called with the agent's id once its scan is made and before <see cref="RemovalGate"/> is taken to judge it.</summary>
    internal Action<string>? BeforeScanJudged { get; init; }

    /// <summary>For tests: called under <see cref="RemovalGate"/> after a scan was judged in the batch and before the batch commits (an exception there rolls it back).</summary>
    internal Action<string>? BeforeScanCommit { get; init; }

    private readonly object _gate = new();

    /// <summary>
    /// The agents a refresh reads: those switched on in Settings (<see cref="AgentDefinition.IsOn"/>). One switched off, or not yet
    /// settled by detection, is not read and so not scanned: its conversations keep the marks they have, and none is marked or dropped.
    /// </summary>
    public static AgentDefinition[] AgentsToRead(IEnumerable<AgentDefinition> agents) => agents.Where(agent => agent.IsOn).ToArray();

    /// <summary>
    /// Reads the agents that run on another host, where they are, over the host's bridge; one whose bridge is not there now is left as the
    /// catalog has it, and no host is started for it. Unset, no such agent is read.
    /// </summary>
    public HostHistory? Hosts { get; init; }

    /// <summary>Whether a refresh nobody asked for passes over the agent: one of this PC's whose history is in a WSL distribution, which reading it would start.</summary>
    public static bool ReadOnlyWhenAsked(AgentDefinition agent) => agent.Host is null && !WindowsFolders.MayLook(agent.HistoryDirectory);

    /// <param name="asked">The user asked for it, so a history this PC reads in a WSL distribution is read too (<see cref="ReadOnlyWhenAsked"/>), though that starts the distribution.</param>
    public IndexResult Refresh(IEnumerable<AgentDefinition> agents, CancellationToken cancellationToken = default, bool asked = false)
    {
        var fingerprints = _fingerprints ??= new Dictionary<string, string>(_catalog.Fingerprints(), FolderKeyComparer.Instance);
        while (_forgotten.TryDequeue(out var forgotten)) fingerprints.Remove(forgotten);
        var tally = new Tally();
        foreach (var agent in agents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A home on another host is not read, and never looked for among this PC's folders, where it would seem empty: what the
            // catalog holds of the agent stays as it is, but for what the host itself says of it (Hosts).
            if (agent.Host is { } elsewhere && Hosts is null)
            {
                NotRead(agent, "SicTerm does not read history on " + elsewhere + ".");
                continue;
            }
            if (!asked && ReadOnlyWhenAsked(agent))
            {
                NotRead(agent, "It is in a WSL distribution, which only Refresh starts.");
                continue;
            }
            try
            {
                using var sink = new CatalogSink(this, agent, fingerprints, tally);
                if (agent.Host is null) HistoryReader.Read(agent, sink, _fullTextLimit, cancellationToken);
                else if (Hosts!.Import(agent, sink, sink.Candidates(), _fullTextLimit, cancellationToken) is { } reason)
                    NotRead(agent, reason);
            }
            catch (Exception exception) when (HistoryReader.IsSourceError(exception))
            {
                tally.Failed(agent.Host is null ? agent.HistoryDirectory : agent.HistoryKey, exception);
                (agent.Host is null ? tally.HomesFailed : tally.Incomplete).Add((agent, exception.Message));
            }
        }
        return new IndexResult(tally.Imported, tally.Unchanged, tally.FailedCount, tally.Warnings, tally.MetadataOnly, tally.Unlisted, tally.MarkedRemoved, tally.Restored, tally.Dropped, tally.Incomplete, tally.Skipped, tally.HomesFailed);

        // Every host's agent whose history was not read to its end is told the same way, whatever kept it from being.
        void NotRead(AgentDefinition agent, string reason)
        {
            tally.Incomplete.Add((agent, reason));
            tally.Warn(agent.HistoryKey + ": not read this time: " + reason);
        }
    }

    /// <summary>What a refresh has done so far, over all its agents.</summary>
    private sealed class Tally
    {
        public int Imported, Unchanged, FailedCount, MetadataOnly, MarkedRemoved, Restored;
        public readonly List<string> Warnings = [], Dropped = [];
        public readonly List<(AgentDefinition, string)> Unlisted = [], Incomplete = [], HomesFailed = [];
        public readonly List<(AgentDefinition, HistoryFileStamp, bool)> Skipped = [];

        public void Warn(string warning) { if (Warnings.Count < 100) Warnings.Add(warning); }

        public void Failed(string source, Exception exception)
        {
            FailedCount++;
            Warn(source + ": " + exception.Message);
        }
    }

    /// <summary>
    /// One transaction for the agent's sources, committed every <see cref="CommitEvery"/> conversations. A fingerprint reaches the
    /// in-memory copy only with the commit that made it durable, so a refresh cut short reads those sources again.
    /// </summary>
    private sealed class CatalogSink(HistoryIndexer indexer, AgentDefinition agent, Dictionary<string, string> fingerprints, Tally tally) : IHistorySink, IDisposable
    {
        private readonly ConversationCatalog.Batch _batch = indexer._catalog.BeginBatch();
        private readonly List<(string Source, string Fingerprint)> _pending = [];
        private readonly System.Diagnostics.Stopwatch _open = System.Diagnostics.Stopwatch.StartNew();
        private int _written;

        public Dictionary<string, string> Fingerprints => fingerprints;
        public IReadOnlyDictionary<string, (string Key, string? SourcePath)> Owners => indexer._catalog.TranscriptOwners(agent.Id);
        public bool Investigating => indexer._catalog.RemovedOrDeleted(agent.Id);

        public void Write(Conversation conversation, string source, string fingerprint, bool commit = true)
        {
            _batch.Upsert(conversation);
            if (conversation.TextIndexed) tally.Imported++; else tally.MetadataOnly++;
            Record(source, fingerprint, conversation.Key, commit);
        }

        public void Wrote(string source, string fingerprint) => Record(source, fingerprint, null, commit: true);

        private void Record(string source, string fingerprint, string? conversation, bool commit)
        {
            _batch.SetFingerprint(source, fingerprint, conversation);
            _pending.Add((source, fingerprint));
            _written++;
            if (commit && (_written >= CommitEvery || _open.Elapsed >= CommitAfter)) Commit();
        }

        /// <summary>What the catalog holds of the agent's home, for a host to judge its own scan by.</summary>
        public IEnumerable<Bridges.HistoryCandidate> Candidates() => _batch.HeldOf(agent.Id, agent.HistoryKey).Select(row => new Bridges.HistoryCandidate(row.SessionId, row.Source, row.Marked));

        public string? OutOfReach => agent.Host is not null ? null
            : _batch.HeldOf(agent.Id, agent.HistoryKey).Select(row => row.Source).FirstOrDefault(source => HistoryReader.OutOfReach(agent, source));

        public bool WouldRemove(HistoryScan scan) => _batch.WouldRemove(agent.Id, agent.HistoryKey, scan);

        /// <summary>
        /// Makes the batch durable. With a scan, the scan is judged and written in the same step, under the removal gate
        /// (<see cref="RemovalGate"/>): the pins are asked then, so a pin taken before it is honoured; the agent is asked whether it is still
        /// on, and the app whether it still takes removals (<see cref="RemovalsClosed"/>), so an agent switched off meanwhile, or a shutdown
        /// begun, has nothing judged. What the scan changed (the fingerprints it forgot, the conversations it dropped) is acted on
        /// only once the commit has succeeded, and the drops are told (<see cref="DroppedCommitted"/>) before the gate is let go, so whoever
        /// takes the gate after a commit finds them told. True when a scan was judged.
        /// </summary>
        public bool Commit(HistoryScan? scan = null)
        {
            if (scan is null)
            {
                _batch.Commit();
                Committed();
                return false;
            }
            indexer.BeforeScanJudged?.Invoke(agent.Id);
            lock (indexer.RemovalGate ?? indexer._gate)
            {
                var judged = !(indexer.RemovalsClosed?.Invoke() ?? false) && (indexer.AgentEnabled?.Invoke(agent.Id) ?? true);
                var applied = judged ? _batch.ApplyScan(agent.Id, agent.HistoryKey, scan, pinned: indexer.Pinned) : null;
                indexer.BeforeScanCommit?.Invoke(agent.Id);
                _batch.Commit();
                Committed();
                if (applied is null) return false;
                foreach (var source in applied.ForgottenSources) fingerprints.Remove(source);
                tally.MarkedRemoved += applied.Marked.Count;
                tally.Restored += applied.Restored.Count;
                tally.Dropped.AddRange(applied.Dropped);
                if (applied.Dropped.Count > 0) indexer.DroppedCommitted?.Invoke(applied.Dropped);
                return true;
            }
        }

        private void Committed()
        {
            foreach (var (source, fingerprint) in _pending) fingerprints[source] = fingerprint;
            _pending.Clear();
            _written = 0;
            _open.Restart();
        }

        public void NotJudged(HistoryScan scan) { }
        public void Unchanged(int count) => tally.Unchanged += count;
        public void Failed(string source, Exception exception) => tally.Failed(source, exception);
        public void Skipped(HistoryFileStamp file, Exception exception)
        {
            tally.Failed(file.Path, exception);
            if (tally.Skipped.Count < SkippedHistory.MostTold) tally.Skipped.Add((agent, file, exception is DamagedTranscriptException));
        }
        public void Warn(string warning) => tally.Warn(warning);
        public void Unlisted(string sessionId) => tally.Unlisted.Add((agent, sessionId));
        public void Dispose() => _batch.Dispose();
    }

    /// <summary>
    /// Whether <paramref name="recorded"/>, a transcript's import fingerprint, still describes the file at <paramref name="path"/> as
    /// it is now (its size and write time; Codex's thread name, which follows them, is not looked at). False for a file not there.
    /// </summary>
    public static bool FingerprintMatches(string recorded, string path) => HistoryReader.FingerprintMatches(recorded, path);
}
