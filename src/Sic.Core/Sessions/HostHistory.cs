using System.Text;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.Sessions;

/// <summary>Why a host's answer is not to be used: it was not there, did not come to its end, or was not one.</summary>
internal sealed class HostUnavailableException(string message, bool offline = false) : IOException(message)
{
    /// <summary>There is no connection to the host now, as against one that answered badly.</summary>
    public bool IsOffline { get; } = offline;
}

/// <summary>SicTerm's helper on a host is one of an earlier version, which does not know what it was asked.</summary>
public sealed class OldHelperException(HostTarget host, Exception inner) : IOException(inner.Message, inner)
{
    /// <summary>Why a sub-agent there waits to be joined (<see cref="Sic.Core.Teams.RejoinDecision.Reason"/>).</summary>
    public string Reason { get; } = "SicTerm's helper in " + host.Name + " is an earlier version, which cannot read its transcript for this";
}

/// <summary>
/// What SicTerm asks of the agents on other hosts, over the bridges it has. The readers run there (<see cref="AgentRequests"/>); here their
/// answers are checked, and their paths made keys of the host the connection is to, whatever they say. No answer, half of one, or one from a
/// connection since replaced is <see cref="ScanCompleteness.Incomplete"/> or <see cref="ResumeVerdict.Offline"/>, and never an empty history:
/// nothing SicTerm keeps is marked or dropped by it, and nothing is started in a conversation's place.
/// </summary>
public sealed class HostHistory(IHostStreams hosts)
{
    /// <summary>The longest a host may say nothing, not even that it is still reading (<see cref="AgentRequests.Working"/>).</summary>
    public TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>How long one conversation's answer may take.</summary>
    public TimeSpan AnswerLimit { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How long the look for agents may take, the login shell's profile included.</summary>
    public TimeSpan ProbeLimit { get; init; } = TimeSpan.FromSeconds(45);
    /// <summary>How long a whole history's answer may take. What came before stays, so the next refresh goes on from there.</summary>
    public TimeSpan ScanLimit { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>How many times in a row a host may say only that it is still reading.</summary>
    internal int MostWorking { get; init; } = 60;
    /// <summary>The most lines of an answer.</summary>
    internal int MostRecords { get; init; } = 500_000;
    /// <summary>The most sessions of an answer that are left out for their ids.</summary>
    internal int MostUnlisted { get; init; } = 10_000;
    /// <summary>The most fingerprints kept back until the scan before them is judged; a reader has one.</summary>
    internal int MostDeferred { get; init; } = 100;
    /// <summary>The most characters of an answer's sources, fingerprints and left-out ids together, which stay in memory after it.</summary>
    internal int MostRetained { get; init; } = 32 * 1024 * 1024;
    /// <summary>How long the next line may keep what was written from being made durable: the catalog has other writers.</summary>
    private static readonly TimeSpan CommitAfter = TimeSpan.FromMilliseconds(500);

    private static HostTarget HostOf(AgentDefinition agent) => agent.Host ?? throw new ArgumentException(agent.Name + " runs on this PC.", nameof(agent));

    private HostStream Open(HostTarget host, string kind) => HostExchange.Open(hosts, host, kind);

    // ---- detection ----

    /// <summary>
    /// Looks for the agents of a distribution, in the distribution; null when it is not connected or did not answer, which is no news of any
    /// (<see cref="WslAgentCatalog.Merge"/>).
    /// </summary>
    public async Task<AgentProbeReport?> ProbeAsync(SavedWslHost host, IEnumerable<AgentDefinition> saved, CancellationToken cancellationToken = default)
    {
        var configured = saved.Where(agent => agent.RunsOn == host.Host && agent.Executable.StartsWith('/')).Select(agent => new AgentProbeTool(agent.ToolId, agent.Executable)).ToList();
        try
        {
            var report = await AskAsync<AgentProbeRequest, AgentProbeReport>(host.Host, BridgeKind.Probe, new(host.Drives, configured), ProbeLimit, cancellationToken).ConfigureAwait(false);
            return report.Tools.All(tool => tool is not null) ? report : null;
        }
        catch (HostUnavailableException) { return null; }
    }

    // ---- one conversation ----

    /// <summary><see cref="ResumeSource.Check"/> for an agent on another host, asked of the host. Only its own answer says a conversation is missing.</summary>
    public async Task<ResumeVerdict> CheckAsync(AgentDefinition agent, Conversation? entry, string sessionId, CancellationToken cancellationToken = default)
    {
        if (entry is { RemovedInAgent: true }) return ResumeVerdict.RemovedInAgent;
        var host = HostOf(agent);
        // A record of another host's, or of another home, says nothing of this one.
        if (entry is not null && (entry.AgentId != agent.Id || !FolderKeyComparer.Instance.Equals(entry.HistoryDirectory, agent.HistoryKey))) return ResumeVerdict.Unavailable;
        try
        {
            var answer = await ReadAsync(new(TranscriptRequest.Check, Named(agent), sessionId, entry is null ? null : PathOn(host, entry.SourcePath), Known: entry is not null), host, cancellationToken).ConfigureAwait(false);
            return answer.Verdict switch
            {
                nameof(ResumeVerdict.Ready) => ResumeVerdict.Ready,
                nameof(ResumeVerdict.SourceMissing) => ResumeVerdict.SourceMissing,
                nameof(ResumeVerdict.SessionMissing) => ResumeVerdict.SessionMissing,
                nameof(ResumeVerdict.IdentityChanged) => ResumeVerdict.IdentityChanged,
                _ => ResumeVerdict.Unavailable
            };
        }
        catch (HostUnavailableException exception) { return exception.IsOffline ? ResumeVerdict.Offline : ResumeVerdict.Unavailable; }
    }

    /// <summary>The last messages of a conversation, oldest first; null when they could not be read now.</summary>
    public async Task<IReadOnlyList<TranscriptMessage>?> MessagesAsync(AgentDefinition agent, Conversation entry, CancellationToken cancellationToken = default)
    {
        var host = HostOf(agent);
        try
        {
            var answer = await ReadAsync(new(TranscriptRequest.Messages, Named(agent), entry.SessionId, PathOn(host, entry.SourcePath), Known: true), host, cancellationToken).ConfigureAwait(false);
            return answer.Messages?.Where(message => message is not null).Select(message => message.Message(message.At, message.Model)).ToList();
        }
        catch (HostUnavailableException) { return null; }
    }

    /// <summary>
    /// The newest finished replies of a conversation, read there by <see cref="FinishedReplyReader"/>, over the bridge there is: none is made for it, and a
    /// host that is stopped stays so. Their times are of the host's clock.
    /// </summary>
    public async Task<FinishedReplyResult> FinishedRepliesAsync(AgentDefinition agent, Conversation entry, int count = 1, CancellationToken cancellationToken = default)
    {
        var host = HostOf(agent);
        count = Math.Clamp(count, 1, FinishedReplyReader.Most);
        try
        {
            var answer = await ReadAsync(new(TranscriptRequest.FinishedReplies, Named(agent), entry.SessionId, PathOn(host, entry.SourcePath), Known: true, Count: count), host, cancellationToken).ConfigureAwait(false);
            // Of that conversation, no more than were asked for, each with words, or nothing of it is used.
            return answer.Finished is { Replies: { } replies } found && Enum.IsDefined(found.Status) && (found.Status == FinishedReplyStatus.Ready) == (replies.Count > 0) && replies.Count <= count
                && replies.All(reply => reply is not null && string.Equals(reply.SessionId, entry.SessionId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(reply.Markdown))
                ? found : FinishedReplyResult.Without(FinishedReplyStatus.Unavailable);
        }
        catch (HostUnavailableException exception) { return FinishedReplyResult.Without(exception.IsOffline ? FinishedReplyStatus.Offline : FinishedReplyStatus.Unavailable); }
    }

    /// <summary>
    /// The conversations an agent that names its own began in <paramref name="folder"/>, a folder of its host's, since a time; and whether that
    /// is all of them. An answer that did not come is none, and not all.
    /// </summary>
    public async Task<(IReadOnlyList<Conversation> Found, bool Complete)> FindCreatedAsync(AgentDefinition agent, string folder, DateTimeOffset from, IReadOnlySet<string>? exclude = null, CancellationToken cancellationToken = default)
    {
        var host = HostOf(agent);
        if (PathOn(host, HostPath.KeyOf(host, folder)) is not { } path) return ([], false);
        try
        {
            var answer = await ReadAsync(new(TranscriptRequest.Created, Named(agent), Folder: path, From: from, Exclude: exclude?.Take(2000).ToList()), host, cancellationToken).ConfigureAwait(false);
            // More was to be left out than could be said: those found are checked here as well.
            var found = Found(agent, answer).Where(conversation => exclude?.Contains(conversation.SessionId) != true).ToList();
            return (found, answer.Complete == true);
        }
        catch (HostUnavailableException) { return ([], false); }
    }

    /// <summary>
    /// What a Codex lead's launch mark says of the sessions of its host, for <see cref="LeadSession.OnHost"/>. An answer that did not come, is
    /// not whole, or is of a helper that does not know marks is <see cref="LeadRollouts.Unknown"/>.
    /// </summary>
    /// <param name="from">When the pane was started, by the host's clock.</param>
    /// <param name="mark">The mark of that start (<see cref="TeamSkill.NewMark"/>).</param>
    /// <param name="elsewhere">The sessions of every other pane there, sub-agents included; they are in the answer too (<see cref="LeadRollout.Elsewhere"/>).</param>
    public async Task<LeadRollouts> FindLeadAsync(AgentDefinition agent, string folder, DateTimeOffset from, string mark, IReadOnlySet<string>? elsewhere = null, CancellationToken cancellationToken = default)
    {
        var host = HostOf(agent);
        if (agent.ToolId != "codex" || mark.Length == 0 || PathOn(host, HostPath.KeyOf(host, folder)) is not { } path) return LeadRollouts.Unknown;
        try
        {
            var answer = await ReadAsync(new(TranscriptRequest.Created, Named(agent), Folder: path, From: from, Mark: mark), host, cancellationToken).ConfigureAwait(false);
            if (answer is not { Complete: true, Conversations: { } begun, Others: { } others }) return LeadRollouts.Unknown;
            var found = new List<LeadRollout>();
            foreach (var (head, isBegun) in begun.Select(head => (head, true)).Concat(others.Select(head => (head, false))))
            {
                // One that cannot be kept may be the pane's own, so it is not passed over.
                if (head is null || Of(agent, head, "") is null) return LeadRollouts.Unknown;
                found.Add(new(head.Session, isBegun, !isBegun ? SessionEvidence.Unknown : head.Evidence switch
                {
                    nameof(SessionEvidence.Ours) => SessionEvidence.Ours,
                    nameof(SessionEvidence.NotOurs) => SessionEvidence.NotOurs,
                    _ => SessionEvidence.Unknown
                }, head.Started, head.Updated, elsewhere?.Contains(head.Session) == true));
            }
            return new(found, true);
        }
        catch (HostUnavailableException) { return LeadRollouts.Unknown; }
    }

    /// <summary>Whether a Grok session id may be in use there. Not knowing counts as in use, as it does here.</summary>
    public async Task<bool> IsTakenAsync(AgentDefinition agent, string sessionId, CancellationToken cancellationToken = default)
    {
        try { return (await ReadAsync(new(TranscriptRequest.Taken, Named(agent), sessionId), HostOf(agent), cancellationToken).ConfigureAwait(false)).Taken != false; }
        catch (HostUnavailableException) { return true; }
    }

    private static List<Conversation> Found(AgentDefinition agent, TranscriptAnswer answer) =>
        [.. (answer.Conversations ?? []).Where(head => head is not null).Select(head => Of(agent, head, "")).OfType<Conversation>()];

    internal async Task<TranscriptAnswer> ReadAsync(TranscriptRequest request, HostTarget host, CancellationToken cancellationToken)
    {
        var answer = await AskAsync<TranscriptRequest, TranscriptAnswer>(host, BridgeKind.TranscriptRead, request, AnswerLimit, cancellationToken).ConfigureAwait(false);
        return answer.Problem is { } problem ? throw new HostUnavailableException(HostText.Line(problem, HostText.LogLength)) : answer;
    }

    internal Task<TAnswer> AskAsync<TAsk, TAnswer>(HostTarget host, string kind, TAsk ask, TimeSpan limit, CancellationToken cancellationToken) where TAnswer : class =>
        HostExchange.AskAsync<TAsk, TAnswer>(hosts, host, kind, ask, limit, cancellationToken);

    // ---- a whole history ----

    /// <summary>
    /// Reads what changed of the agent's history on its host into <paramref name="sink"/>, and judges the host's scan of it there only when the
    /// answer came to its end, over a connection that is still the host's. Null when it did and the scan was complete; otherwise why not.
    /// What was imported before an answer broke off stays: each conversation came whole. An answer with anything in it that is not as SicTerm's
    /// helper writes it judges nothing either, whatever it says of itself.
    /// </summary>
    /// <param name="held">The conversations the catalog holds of the home, each with its source as the catalog names it.</param>
    internal string? Import(AgentDefinition agent, IHistorySink sink, IEnumerable<HistoryCandidate> held, long fullTextLimit, CancellationToken cancellationToken)
    {
        try
        {
            var candidates = held.Select(candidate => candidate with { Source = PathOn(HostOf(agent), candidate.Source) }).ToList();
            var request = Request(agent, sink.Fingerprints, sink.Owners, sink.Investigating, fullTextLimit, candidates);
            // The catalog has other writers, which do not wait for a host: nothing is left open while it is asked, or while it thinks.
            sink.Commit();
            var uncommitted = false;
            // The refresh runs on a thread of its own, and the catalog is written from that one alone.
            using var answer = Answer.Open(this, agent, BridgeKind.HistoryScan, request, candidates, cancellationToken);
            answer.Waiting = () => { if (uncommitted) sink.Commit(); uncommitted = false; };
            var after = new List<(string Source, string Fingerprint)>();
            var unlisted = 0;
            while (answer.Next() is { } record)
            {
                switch (record.Type)
                {
                    case HistoryRecord.Conversation:
                        var body = answer.Text(record.Count, fullTextLimit);
                        if (record.Head is not { } head || Of(agent, head, body) is not { } conversation || Key(agent, record.Source) is not { } source || record.Fingerprint is null)
                        {
                            sink.Warn(agent.HistoryKey + ": a conversation was passed over: its path or its id is not one SicTerm keeps.");
                            answer.Doubt("a conversation in it could not be kept");
                            break;
                        }
                        answer.Retain(source.Length + record.Fingerprint.Length);
                        answer.Brought(conversation.SessionId);
                        sink.Write(conversation, source, record.Fingerprint);
                        uncommitted = true;
                        break;
                    case HistoryRecord.Fingerprinted:
                        if (Key(agent, record.Source) is not { } whole || record.Fingerprint is null) { answer.Doubt("it names a source that is not the agent's"); break; }
                        answer.Retain(whole.Length + record.Fingerprint.Length);
                        if (!answer.HasScan) { sink.Wrote(whole, record.Fingerprint); uncommitted = true; }
                        // After a scan, it says that the scan was judged, which only this side can do.
                        else if (after.Count < MostDeferred) after.Add((whole, record.Fingerprint));
                        else answer.Doubt("it names too many sources");
                        break;
                    case HistoryRecord.Failed:
                        var said = HostText.Line(record.Message, HostText.LogLength) ?? "It could not be read.";
                        Exception why = record.Damaged == true ? new DamagedTranscriptException(said) : new InvalidDataException(said);
                        var failed = HostPath.KeyOf(agent.Host, AgentRequests.Cut(record.Source));
                        if (failed.Length > 0 && record is { Length: >= 0 and var length, Written: >= 0 and var written }) sink.Skipped(new(failed, length, written), why);
                        else sink.Failed(failed.Length > 0 ? failed : agent.HistoryKey, why);
                        break;
                    case HistoryRecord.Warning:
                        if (HostText.Line(record.Message, HostText.LogLength) is { } warning) sink.Warn(agent.Host + ": " + warning);
                        else answer.Doubt("a line in it is not whole");
                        break;
                    case HistoryRecord.Unlisted:
                        if (record.Message is not { Length: > 0 and <= AgentRequests.MostSaid } id) answer.Doubt("a line in it is not whole");
                        else if (unlisted++ >= MostUnlisted) answer.Doubt("it leaves too many sessions out");
                        else { answer.Retain(id.Length); sink.Unlisted(id); }
                        break;
                }
            }
            sink.Unchanged(answer.Unchanged);
            // No scan is one the host had no need of: nothing there has changed since the last that was judged, and it says nothing else.
            if (answer.Verdict is not { } scan) { sink.Commit(); return null; }
            if (!scan.IsComplete) { sink.Commit(); sink.NotJudged(scan); return scan.Reason; }
            if (!answer.IsCurrent) { sink.Commit(); return agent.Host + " was disconnected."; }
            if (!sink.Commit(scan)) return null;
            foreach (var (source, fingerprint) in after) sink.Wrote(source, fingerprint);
            sink.Commit();
            return null;
        }
        catch (HostUnavailableException exception)
        {
            sink.Commit();
            sink.NotJudged(HistoryScan.Incomplete(exception.Message));
            return exception.Message;
        }
    }

    /// <summary>
    /// The scan of an agent's history on its host as it is now, for <paramref name="conversations"/> about to be removed from SicTerm
    /// (<see cref="RemovedConversations"/>). It holds whatever the host did not say is gone.
    /// </summary>
    public HistoryScan Verify(AgentDefinition agent, IEnumerable<Conversation> conversations, IReadOnlyDictionary<string, string> fingerprints, CancellationToken cancellationToken = default)
    {
        var candidates = conversations.Where(conversation => conversation.AgentId == agent.Id && FolderKeyComparer.Instance.Equals(conversation.HistoryDirectory, agent.HistoryKey))
            .Select(conversation => new HistoryCandidate(conversation.SessionId, PathOn(HostOf(agent), conversation.SourcePath), conversation.RemovedInAgent)).ToList();
        try
        {
            using var answer = Answer.Open(this, agent, BridgeKind.RemovalVerify, Request(agent, fingerprints, new Dictionary<string, (string, string?)>(), true, HistoryIndexer.DefaultFullTextLimit, candidates), candidates, cancellationToken);
            while (answer.Next() is not null) { }
            return !answer.IsCurrent ? HistoryScan.Incomplete(agent.Host + " was disconnected.") : answer.Verdict ?? HistoryScan.Incomplete(agent.Host + " did not say what it found.");
        }
        catch (HostUnavailableException exception) { return HistoryScan.Incomplete(exception.Message); }
    }

    internal static HistoryAgent Named(AgentDefinition agent) => new(agent.Id, agent.ToolId, agent.Name, HostPath.NormalizePosix(agent.HistoryDirectory) ?? throw new HostUnavailableException(agent.Name + "'s history home is not a full path on " + agent.Host + "."));

    /// <summary>The lines of a scan's request: only what the catalog has of this agent, on this host, under this home.</summary>
    private static List<object> Request(AgentDefinition agent, IReadOnlyDictionary<string, string> fingerprints, IReadOnlyDictionary<string, (string Key, string? SourcePath)> owners, bool investigating, long limit, IReadOnlyList<HistoryCandidate> candidates)
    {
        var (host, home) = (HostOf(agent), HostPath.NormalizePosix(agent.HistoryDirectory));
        var prefix = agent.Id + "|";
        var sources = new List<HistorySource>();
        foreach (var key in fingerprints.Keys.Union(owners.Keys, FolderKeyComparer.Instance))
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || PathOn(host, key[prefix.Length..]) is not { } path || home is null || !path.StartsWith(home + "/", StringComparison.Ordinal)) continue;
            var owner = owners.TryGetValue(key, out var known) ? known : default;
            sources.Add(new(path, fingerprints.GetValueOrDefault(key), owner.Key?[(owner.Key.IndexOf(':') + 1)..], owner.SourcePath is null ? null : PathOn(host, owner.SourcePath)));
        }
        return [new HistoryRequest(Named(agent), investigating, limit, sources.Count, candidates.Count), .. sources, .. candidates];
    }

    /// <summary>The path in a key of <paramref name="host"/>'s; null for any other.</summary>
    internal static string? PathOn(HostTarget host, string? key) => HostPath.TryParseHostKey(key, out var path) && path.Host == host ? path.Path : null;

    /// <summary>A source as the catalog names it; null for one that is not the host's own full path, under the agent's home.</summary>
    private static string? Key(AgentDefinition agent, string? source) => UnderHome(agent, source) ? agent.Id + "|" + HostPath.KeyOf(agent.Host, source) : null;

    private static bool UnderHome(AgentDefinition agent, string? path) => path is not null && HostPath.NormalizePosix(path) == path && path.StartsWith(HostPath.NormalizePosix(agent.HistoryDirectory) + "/", StringComparison.Ordinal);

    /// <summary>The conversation as the catalog keeps it, its paths keys of its host; null for one it cannot be.</summary>
    private static Conversation? Of(AgentDefinition agent, HistoryHead head, string body)
    {
        if (!AgentLaunchBuilder.IsExactSessionId(agent.ToolId, head.Session) || !UnderHome(agent, head.Source)) return null;
        var folder = HostPath.KeyOf(agent.Host, head.Folder) is { Length: > 0 } key ? key : null;
        return new(agent.Id, head.Session, head.Title, folder, head.Started, head.Updated, HostPath.KeyOf(agent.Host, head.Source), agent.HistoryKey, body, head.Indexed, head.Note, head.FromPrompt);
    }

    /// <summary>A scan's answer as it comes, read line by line from the caller's thread.</summary>
    private sealed class Answer : IDisposable
    {
        private readonly HostHistory _owner;
        private readonly AgentDefinition _agent;
        private readonly HostStream _opened;
        private readonly TeamLineReader _reader;
        private readonly CancellationToken _cancellation;
        private readonly CancellationTokenSource _overall = new();
        private readonly bool _verify;
        /// <summary>The conversations asked about; of those, what the host said it lacks, and what it sent.</summary>
        private readonly HashSet<string> _asked, _absent = new(StringComparer.Ordinal), _brought = new(StringComparer.Ordinal);
        private int _read, _working;
        private long _retained;
        /// <summary>A conversation came to be kept; the host has begun to say what it lacks.</summary>
        private bool _any, _lacking;
        private HistoryScan? _scan;
        private string? _doubt;

        /// <summary>The host has said what its scan came to.</summary>
        public bool HasScan => _scan is not null;

        /// <summary>
        /// The host's scan, once its whole answer has been read: a complete one holds every conversation but those the host said it lacks,
        /// and with anything wrong in the answer there is no complete one. Null when the answer was that nothing has changed.
        /// </summary>
        public HistoryScan? Verdict => _scan is { IsComplete: false } ? _scan
            : _doubt is not null ? HistoryScan.Incomplete(_agent.Host + "'s answer is not used: " + _doubt + ".")
            : _scan is null && _read > 0 ? HistoryScan.Incomplete(_agent.Host + " did not say what it found.") : _scan;

        public int Unchanged { get; private set; }
        public bool IsCurrent => _opened.IsCurrent;
        /// <summary>Called when a line has not come after <see cref="CommitAfter"/>, on the thread that waits for it.</summary>
        public Action? Waiting { get; set; }

        private Answer(HostHistory owner, AgentDefinition agent, HostStream opened, bool verify, IEnumerable<HistoryCandidate> asked, CancellationToken cancellation)
        {
            (_owner, _agent, _opened, _verify, _cancellation, _reader) = (owner, agent, opened, verify, cancellation, new(opened.Stream));
            _asked = asked.Select(candidate => candidate.Session).ToHashSet(StringComparer.Ordinal);
            _overall.CancelAfter(owner.ScanLimit);
        }

        /// <summary>Asks, and gives the answer to be read.</summary>
        public static Answer Open(HostHistory owner, AgentDefinition agent, string kind, List<object> request, IEnumerable<HistoryCandidate> asked, CancellationToken cancellationToken)
        {
            var answer = new Answer(owner, agent, owner.Open(HostOf(agent), kind), kind == BridgeKind.RemovalVerify, asked, cancellationToken);
            try
            {
                answer.Try(async stop =>
                {
                    foreach (var line in request)
                        await (line switch
                        {
                            HistoryRequest first => BridgeLines.WriteAsync(answer._opened.Stream, first, stop),
                            HistorySource source => BridgeLines.WriteAsync(answer._opened.Stream, source, stop),
                            HistoryCandidate candidate => BridgeLines.WriteAsync(answer._opened.Stream, candidate, stop),
                            _ => throw new ArgumentException("Not a line of a request.", nameof(request))
                        }).ConfigureAwait(false);
                    return true;
                });
                answer._opened.CompleteWrites();
                return answer;
            }
            catch { answer.Dispose(); throw; }
        }

        /// <summary>Something in the answer is not as it should be, so no conversation is taken for gone by it (<see cref="Verdict"/>). The first is the one told.</summary>
        public void Doubt(string why) => _doubt ??= why;

        /// <summary>Counts what is about to be kept in memory of the answer.</summary>
        /// <exception cref="HostUnavailableException">It is more than an answer may have.</exception>
        public void Retain(int characters)
        {
            if ((_retained += characters) > _owner.MostRetained) throw new HostUnavailableException(_agent.Host + "'s answer is too long.");
        }

        /// <summary>A conversation came, and was one to keep.</summary>
        public void Brought(string session)
        {
            _any = true;
            if (_asked.Contains(session)) _brought.Add(session);
        }

        /// <summary>
        /// The next line that is not the scan's own; null once the last has come and nothing before it was missing. A line of a kind unknown
        /// here, or not in its place, is passed over and held against the answer.
        /// </summary>
        /// <exception cref="HostUnavailableException">The answer broke off, or is not one.</exception>
        public HistoryRecord? Next()
        {
            while (true)
            {
                var record = Line();
                if (record.Type == HistoryRecord.Working) continue;
                if (record.Type == HistoryRecord.Done)
                {
                    if (record.Count != _read) throw new HostUnavailableException(_agent.Host + "'s answer is missing a part.");
                    if (record.Unchanged is >= 0 and var unchanged) Unchanged = unchanged;
                    else if (record.Unchanged is not null) Doubt("a line in it is not whole");
                    // It is whole only when nothing follows, not one byte; and then the stream has ended here too.
                    if (!Read(_reader.IsAtEndAsync)) Doubt("it went on after its end");
                    return null;
                }
                Count();
                switch (record.Type)
                {
                    case HistoryRecord.Absent when _scan is null: _lacking = true; Lacks(record.Sessions); break;
                    case HistoryRecord.Scan: Scanned(record); break;
                    // The host's reader never calls a scan complete that has one of these before it.
                    case HistoryRecord.Failed: Doubt("a part of the history could not be read"); return record;
                    // What was read comes first, then what is lacking, and its scan right after that; a source's fingerprint may follow the scan.
                    case HistoryRecord.Fingerprinted when !_verify && (_scan is not null || !_lacking): return record;
                    case HistoryRecord.Conversation or HistoryRecord.Warning or HistoryRecord.Unlisted when !_verify && _scan is null && !_lacking: return record;
                    default: Doubt("a line in it is unknown, or not in its place"); break;
                }
            }
        }

        /// <summary>What the host lacks, of the conversations it was asked about and no others.</summary>
        private void Lacks(IReadOnlyList<string>? sessions)
        {
            if (sessions is not { Count: > 0 }) { Doubt("a line in it is not whole"); return; }
            foreach (var id in sessions)
            {
                if (id is not null && _asked.Contains(id)) _absent.Add(id);
                else Doubt("it names a conversation it was not asked about");
            }
        }

        private void Scanned(HistoryRecord record)
        {
            HistoryScan scan;
            switch (record.Completeness)
            {
                case nameof(ScanCompleteness.Complete):
                    if (record.Empty is null || record.Message is not null) Doubt("a line in it is not whole");
                    // Nothing there, and yet something; gone, and yet sent; or a second word after the first.
                    if (_scan is not null || record.Empty == true && (_absent.Count != _asked.Count || _any) || _absent.Overlaps(_brought)) Doubt("it contradicts itself");
                    scan = HistoryScan.Complete((id, _) => !_absent.Contains(id), record.Empty == true);
                    break;
                case nameof(ScanCompleteness.Unavailable): scan = HistoryScan.Unavailable(HostText.Line(record.Message, HostText.LogLength) ?? "The history is not there."); break;
                default: scan = HistoryScan.Incomplete(HostText.Line(record.Message, HostText.LogLength) ?? "The history could not be read to its end."); break;
            }
            // One that failed after it was made takes its place: the last word counts, and never a better one than the first.
            if (_scan is not { IsComplete: false }) _scan = scan;
        }

        /// <summary>Counts a line, for the host's own count of them and against the most there may be.</summary>
        private void Count()
        {
            if (++_read > _owner.MostRecords) throw new HostUnavailableException(_agent.Host + "'s answer is too long.");
        }

        /// <summary>The text of the conversation just read, from the <paramref name="parts"/> lines that follow it.</summary>
        public string Text(int? count, long most)
        {
            if (count is not (>= 0 and var parts)) throw new HostUnavailableException(_agent.Host + "'s answer could not be read.");
            var text = new StringBuilder();
            for (var i = 0; i < parts;)
            {
                var record = Line();
                if (record.Type == HistoryRecord.Working) continue;
                if (record.Type != HistoryRecord.Body || record.Text is null || text.Length + record.Text.Length > Math.Max(most, HistoryIndexer.DefaultFullTextLimit)) throw new HostUnavailableException(_agent.Host + "'s answer could not be read.");
                text.Append(record.Text);
                Count();
                i++;
            }
            return text.ToString();
        }

        private T Read<T>(Func<CancellationToken, Task<T>> next)
        {
            // Lines already here are read without a wait, which is where these are looked at otherwise.
            _cancellation.ThrowIfCancellationRequested();
            if (_overall.IsCancellationRequested) throw TooLong();
            return Try(next);
        }

        private HistoryRecord Line()
        {
            var record = Read(stop => BridgeLines.ReadAsync<HistoryRecord>(_reader, stop)) ?? throw new HostUnavailableException(_agent.Host + "'s answer broke off.");
            if (record.Type != HistoryRecord.Working) _working = 0;
            else if (++_working > _owner.MostWorking) throw TooLong();
            return record;
        }

        private HostUnavailableException TooLong() => new(_agent.Host + " took too long to read the history.");

        private T Try<T>(Func<CancellationToken, Task<T>> step)
        {
            using var late = CancellationTokenSource.CreateLinkedTokenSource(_cancellation, _overall.Token);
            late.CancelAfter(_owner.Silence);
            try
            {
                var task = step(late.Token);
                if (Waiting is { } waited && Task.WaitAny([task], CommitAfter) < 0)
                {
                    // Whatever comes of the step, its stream is not read from two places: it ends before this goes on.
                    try { waited(); }
                    catch { late.Cancel(); ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult(); throw; }
                }
                return task.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (!_cancellation.IsCancellationRequested) { throw _overall.IsCancellationRequested ? TooLong() : new HostUnavailableException(_agent.Host + " did not answer in time."); }
            catch (Exception exception) when (exception is IOException and not HostUnavailableException or InvalidDataException or ObjectDisposedException)
            {
                throw new HostUnavailableException(_opened.IsCurrent ? _agent.Host + " did not answer: " + HostText.Line(exception.Message, HostText.LogLength) : _agent.Host + " was disconnected.", offline: !_opened.IsCurrent);
            }
        }

        public void Dispose()
        {
            _opened.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _reader.Dispose();
            _overall.Dispose();
        }
    }
}
