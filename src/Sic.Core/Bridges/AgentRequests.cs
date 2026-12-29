using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

// The messages of the streams Windows opens to ask a Linux host of its agents, one JSON object a line. Every path in them is one of the
// host's own, as the host writes it; which host that is, only the connection says. Windows says all it has to, and ends its side; the host
// answers, and an answer without its last line is none.

/// <summary>The agent a request is of: the names its conversations are kept under, which tool it is, and where it keeps its history.</summary>
public sealed record HistoryAgent(string Id, string Tool, string Name, string Home);

/// <summary>The first line of a <see cref="BridgeKind.HistoryScan"/> or <see cref="BridgeKind.RemovalVerify"/>, and how many lines of each kind follow.</summary>
/// <param name="Investigating"><see cref="IHistorySink.Investigating"/>.</param>
/// <param name="Limit">The size above which a transcript's text is not read.</param>
public sealed record HistoryRequest(HistoryAgent Agent, bool Investigating, long Limit, int Sources, int Candidates);

/// <summary>A source as the catalog last saw it, and the conversation it was read for, where it was one's alone.</summary>
/// <param name="Source">Its path, with what follows one for a session of a source of many.</param>
/// <param name="Recorded">The source that conversation's record names now.</param>
public sealed record HistorySource(string Source, string? Fingerprint = null, string? Session = null, string? Recorded = null);

/// <summary>A conversation the catalog holds of the home: what a scan may find gone.</summary>
/// <param name="Marked">It is marked removed already.</param>
public sealed record HistoryCandidate(string Session, string? Source = null, bool? Marked = null);

/// <summary>A conversation without its text.</summary>
/// <param name="Evidence">For a <see cref="TranscriptRequest.Mark"/>, whose the conversation is, a name of <see cref="SessionEvidence"/>.</param>
public sealed record HistoryHead(string Session, string Title, DateTimeOffset Started, DateTimeOffset Updated, string Source, bool Indexed, bool FromPrompt, string? Folder = null, string? Note = null, string? Evidence = null);

/// <summary>One line of the answer.</summary>
public sealed record HistoryRecord(string Type)
{
    /// <summary>A conversation, its source and fingerprint, and how many <see cref="Text"/> lines of its text follow.</summary>
    public const string Conversation = "conversation";
    public const string Body = "text";
    /// <summary>The fingerprint of a source of many conversations.</summary>
    public const string Fingerprinted = "source";
    public const string Failed = "failed", Warning = "warning", Unlisted = "unlisted";
    /// <summary>Candidates the scan that follows found gone.</summary>
    public const string Absent = "absent";
    /// <summary>What the scan can vouch for.</summary>
    public const string Scan = "scan";
    /// <summary>Nothing yet, but the host is still reading.</summary>
    public const string Working = "working";
    /// <summary>The last line, with how many came before it.</summary>
    public const string Done = "done";

    public HistoryHead? Head { get; init; }
    public string? Text { get; init; }
    public string? Source { get; init; }
    public string? Fingerprint { get; init; }
    public int? Count { get; init; }
    public int? Unchanged { get; init; }
    public string? Message { get; init; }
    /// <summary>With <see cref="Written"/>, of a <see cref="Failed"/> that is one conversation's file: its size, and its last write in UTC ticks.</summary>
    public long? Length { get; init; }
    public long? Written { get; init; }
    /// <summary>With <see cref="Length"/>: the file was read and is damaged, rather than not readable now.</summary>
    public bool? Damaged { get; init; }
    public string? Completeness { get; init; }
    public bool? Empty { get; init; }
    public IReadOnlyList<string>? Sessions { get; init; }

    // A conversation's text is nobody's to log.
    public override string ToString() => nameof(HistoryRecord) + " { " + Type + " }";
}

/// <summary>The one line of a <see cref="BridgeKind.TranscriptRead"/> request.</summary>
/// <param name="Source">Where the catalog says the conversation is, for a tool that keeps each in a file of its own; it must lie where that tool keeps them.</param>
/// <param name="Known">The catalog holds the conversation.</param>
/// <param name="Mark">For <see cref="Created"/> of a Codex lead, the mark of its launch (<see cref="TeamSkill.NewMark"/>): the answer then says whose each one is, and which others were written since (<see cref="TranscriptAnswer.Others"/>).</param>
/// <param name="Count">For <see cref="FinishedReplies"/>, how many are asked for.</param>
public sealed record TranscriptRequest(string Operation, HistoryAgent Agent, string? Session = null, string? Source = null, bool Known = false, string? Folder = null,
    DateTimeOffset? From = null, IReadOnlyList<string>? Exclude = null, string? Mark = null, int? Count = null)
{
    /// <summary>Whether exactly this conversation can be resumed (<see cref="ResumeSource"/>).</summary>
    public const string Check = "check";
    /// <summary>The end of a conversation, as its messages.</summary>
    public const string Messages = "messages";
    /// <summary>The conversations begun in a folder since a time, for a tool that names its own.</summary>
    public const string Created = "created";
    /// <summary>Whether a Grok session id is in use.</summary>
    public const string Taken = "taken";
    /// <summary>The newest replies a conversation's agent finished, each whole (<see cref="FinishedReplyReader"/>).</summary>
    public const string FinishedReplies = "finished-replies";
}

/// <summary>What a transcript's record says of a message beside its words (<see cref="TranscriptMessage"/>).</summary>
[Flags]
public enum TranscriptMarks { None = 0, UserPrompt = 1, Submitted = 2, StartsTurn = 4, EndsTurn = 8, Aborts = 16, UsesTool = 32, Final = 64 }

/// <param name="Marks">Null from a helper that does not know them: nothing is then taken for a request of the user's, or for a last word, on its account.</param>
/// <param name="Failure">What the turn that ends here failed on.</param>
public sealed record TranscriptLine(string Role, string Text, DateTimeOffset? At = null, string? Model = null, TranscriptMarks? Marks = null, string? Failure = null)
{
    internal static TranscriptLine Of(TranscriptMessage message, string text) => new(message.Role, text, message.At, message.Model,
        (message.IsUserPrompt ? TranscriptMarks.UserPrompt : 0) | (message.Submitted ? TranscriptMarks.Submitted : 0) | (message.StartsTurn ? TranscriptMarks.StartsTurn : 0) | (message.EndsTurn ? TranscriptMarks.EndsTurn : 0)
        | (message.Aborts ? TranscriptMarks.Aborts : 0) | (message.UsesTool ? TranscriptMarks.UsesTool : 0) | (message.Final ? TranscriptMarks.Final : 0), message.Failure);

    /// <summary>The message as it was read there.</summary>
    /// <param name="at">Its time by this PC's clock.</param>
    internal TranscriptMessage Message(DateTimeOffset? at, string? model) => Marks is not { } marks ? new(Role, Text, at, model) { Unmarked = true } : new(Role, Text, at, model)
    {
        IsUserPrompt = marks.HasFlag(TranscriptMarks.UserPrompt), Submitted = marks.HasFlag(TranscriptMarks.Submitted), StartsTurn = marks.HasFlag(TranscriptMarks.StartsTurn), EndsTurn = marks.HasFlag(TranscriptMarks.EndsTurn),
        Aborts = marks.HasFlag(TranscriptMarks.Aborts), UsesTool = marks.HasFlag(TranscriptMarks.UsesTool), Final = marks.HasFlag(TranscriptMarks.Final), Failure = QuotaSignals.ClaudeError(Failure)
    };
}

/// <summary>The one line of its answer.</summary>
/// <param name="Problem">It could not be read this time, and why; nothing else is said then.</param>
/// <param name="Complete">For <see cref="TranscriptRequest.Created"/>: the list is not missing any.</param>
/// <param name="Others">For a <see cref="TranscriptRequest.Mark"/>, the conversations written since that did not begin there since; null from a helper that does not know marks.</param>
/// <param name="Finished">For <see cref="TranscriptRequest.FinishedReplies"/>.</param>
public sealed record TranscriptAnswer(string? Problem = null, string? Verdict = null, bool? Complete = null, bool? Taken = null, IReadOnlyList<HistoryHead>? Conversations = null, IReadOnlyList<TranscriptLine>? Messages = null,
    IReadOnlyList<HistoryHead>? Others = null, FinishedReplyResult? Finished = null)
{
    public override string ToString() => nameof(TranscriptAnswer) + " { " + (Problem ?? Verdict) + " }";
}

/// <summary>
/// The host's paths as this machine opens them. They are the same on Linux, where the readers run; a test puts the host's files under a folder
/// of its own, on whatever system it runs.
/// </summary>
internal sealed class HostFiles(string? root = null)
{
    public static HostFiles Own { get; } = new();

    public string Local(string path) => root is null ? path : root + path.Replace('/', Path.DirectorySeparatorChar);

    public string Host(string path) => root is null || !path.StartsWith(root, LocalPaths.Comparison) ? path : path[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
}

/// <summary>
/// The host's side of what Windows asks of its agents: which there are, what their histories hold, and whether a conversation is there. It
/// runs SicTerm's own readers, here, where the files are: a database is opened by the system its writer runs on, and never over a network share.
/// Everything asked for is of one agent's history home and in that tool's own form; there is no way to ask for a file as such.
/// </summary>
internal static class AgentRequests
{
    /// <summary>How long Windows may take over its side.</summary>
    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(60);
    /// <summary>Between two words that the reading goes on.</summary>
    internal static readonly TimeSpan Working = TimeSpan.FromSeconds(10);
    /// <summary>The most characters of a conversation in one line, however they are escaped.</summary>
    internal const int TextPart = 160_000;
    /// <summary>The most of each kind a request may name.</summary>
    internal const int MostNamed = 400_000;
    /// <summary>The most characters of a message, or of an id that is not one SicTerm keeps.</summary>
    internal const int MostSaid = 2000;
    private const int MostMessages = 200, MostMessageText = 100_000;

    public static bool Serves(string kind) => kind is BridgeKind.Probe or BridgeKind.HistoryScan or BridgeKind.RemovalVerify or BridgeKind.TranscriptRead or BridgeKind.UsageRead;

    /// <summary>Answers one stream. It ends with its last line written, or early, which the far end takes for no answer.</summary>
    public static async Task ServeAsync(Stream stream, string kind, ILinuxMachine machine, HostFiles files, CancellationToken cancellationToken)
    {
        using var reader = new TeamLineReader(stream);
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        late.CancelAfter(AskLimit);
        switch (kind)
        {
            case BridgeKind.Probe:
                if (await BridgeLines.ReadAsync<AgentProbeRequest>(reader, late.Token).ConfigureAwait(false) is not { } probe) return;
                await BridgeLines.WriteAsync(stream, await LinuxAgentProbe.RunAsync(machine, probe, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                break;
            case BridgeKind.TranscriptRead:
                if (await BridgeLines.ReadAsync<TranscriptRequest>(reader, late.Token).ConfigureAwait(false) is not { } read) return;
                await BridgeLines.WriteAsync(stream, await Task.Run(() => Answer(read, files), cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                break;
            case BridgeKind.UsageRead:
                if (await BridgeLines.ReadAsync<UsageRequest>(reader, late.Token).ConfigureAwait(false) is not { } usage) return;
                await BridgeLines.WriteAsync(stream, await UsageRequests.AnswerAsync(usage, machine, files, UsageCommand.RunAsync, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                break;
            case BridgeKind.HistoryScan or BridgeKind.RemovalVerify:
                if (await Asked.ReadAsync(reader, files, late.Token).ConfigureAwait(false) is not { } asked) return;
                await Task.Run(() => Scan(stream, asked, files, verify: kind == BridgeKind.RemovalVerify, cancellationToken), cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>The agent as the readers take one of the machine they run on.</summary>
    /// <exception cref="InvalidDataException">It is none SicTerm reads.</exception>
    internal static AgentDefinition Definition(HistoryAgent agent, HostFiles files)
    {
        if (!BuiltInAgents.IsWellFormedId(agent.Id) || !WslAgentCatalog.Tools.Contains(agent.Tool) || agent.Name is not { Length: > 0 and <= 200 } || HostPath.NormalizePosix(agent.Home) != agent.Home || agent.Home == "/")
            throw new InvalidDataException("Not an agent whose history SicTerm reads.");
        return new(agent.Id, agent.Name, agent.Tool, [], files.Local(agent.Home), Tool: agent.Tool);
    }

    // ---- history ----

    /// <summary>A scan's request, whole.</summary>
    private sealed record Asked(AgentDefinition Agent, bool Investigating, long Limit, Dictionary<string, string> Fingerprints, Dictionary<string, (string Key, string? SourcePath)> Owners, IReadOnlyList<HistoryCandidate> Candidates)
    {
        public static async Task<Asked?> ReadAsync(TeamLineReader reader, HostFiles files, CancellationToken cancellationToken)
        {
            if (await BridgeLines.ReadAsync<HistoryRequest>(reader, cancellationToken).ConfigureAwait(false) is not { } request) return null;
            if (request.Sources is < 0 or > MostNamed || request.Candidates is < 0 or > MostNamed || request.Limit < 0) throw new InvalidDataException("Not a request SicTerm makes.");
            var agent = Definition(request.Agent, files);
            var fingerprints = new Dictionary<string, string>(LocalPaths.Comparer);
            var owners = new Dictionary<string, (string, string?)>(LocalPaths.Comparer);
            for (var i = 0; i < request.Sources; i++)
            {
                if (await BridgeLines.ReadAsync<HistorySource>(reader, cancellationToken).ConfigureAwait(false) is not { } source) return null;
                var key = agent.Id + "|" + files.Local(source.Source);
                if (source.Fingerprint is not null) fingerprints[key] = source.Fingerprint;
                if (source.Session is not null) owners[key] = (agent.Id + ":" + source.Session, source.Recorded is null ? null : files.Local(source.Recorded));
            }
            var candidates = new List<HistoryCandidate>();
            for (var i = 0; i < request.Candidates; i++)
            {
                if (await BridgeLines.ReadAsync<HistoryCandidate>(reader, cancellationToken).ConfigureAwait(false) is not { } candidate) return null;
                candidates.Add(candidate with { Source = candidate.Source is null ? null : files.Local(candidate.Source) });
            }
            return new(agent, request.Investigating, request.Limit, fingerprints, owners, candidates);
        }
    }

    private static void Scan(Stream stream, Asked asked, HostFiles files, bool verify, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stream is BridgeStream { Aborted: var aborted } ? aborted : default);
        using var sink = new WireSink(stream, asked, files, stop.Token);
        try
        {
            if (!verify) HistoryReader.Read(asked.Agent, sink, asked.Limit, stop.Token);
            else if (RemovedConversations.ScanOf(asked.Agent, asked.Fingerprints) is var scan && scan.IsComplete) sink.Commit(scan);
            else sink.NotJudged(scan);
        }
        catch (Exception exception) when (HistoryReader.IsSourceError(exception) && !sink.IsBroken)
        {
            sink.Failed(asked.Agent.HistoryDirectory, exception);
            sink.NotJudged(HistoryScan.Incomplete(exception.Message));
        }
        sink.Done();
    }

    /// <summary>What a reader finds, as lines to Windows, which writes them in its catalog and judges the scan only once it has the last.</summary>
    private sealed class WireSink : IHistorySink, IDisposable
    {
        private readonly Lock _lock = new();
        private readonly Stream _stream;
        private readonly Asked _asked;
        private readonly HostFiles _files;
        private readonly CancellationToken _stop;
        private readonly Timer _working;
        private int _sent, _unchanged;
        private bool _ended;

        public WireSink(Stream stream, Asked asked, HostFiles files, CancellationToken stop)
        {
            (_stream, _asked, _files, _stop) = (stream, asked, files, stop);
            _working = new(_ => Working(), null, AgentRequests.Working, AgentRequests.Working);
        }

        /// <summary>The connection failed under a line: nothing more can be said.</summary>
        public bool IsBroken { get; private set; }

        public Dictionary<string, string> Fingerprints => _asked.Fingerprints;
        public IReadOnlyDictionary<string, (string Key, string? SourcePath)> Owners => _asked.Owners;
        public bool Investigating => _asked.Investigating;

        public void Write(Conversation conversation, string source, string fingerprint, bool commit = true)
        {
            Fingerprints[source] = fingerprint;
            var parts = Parts(conversation.Body);
            lock (_lock)
            {
                Send(new(HistoryRecord.Conversation) { Head = Head(conversation, _files), Source = Wire(source), Fingerprint = fingerprint, Count = parts.Count });
                foreach (var (start, length) in parts) Send(new(HistoryRecord.Body) { Text = conversation.Body.Substring(start, length) });
            }
        }

        public void Wrote(string source, string fingerprint)
        {
            Fingerprints[source] = fingerprint;
            Send(new(HistoryRecord.Fingerprinted) { Source = Wire(source), Fingerprint = fingerprint });
        }

        public bool WouldRemove(HistoryScan scan) => scan.IsComplete && _asked.Candidates.Any(candidate => candidate.Marked != true && !scan.Holds(candidate.Session, candidate.Source));

        /// <summary>Sends the scan. What is recorded after it counts for Windows only when it has judged by it, so here it always has.</summary>
        public bool Commit(HistoryScan? scan = null)
        {
            if (scan is null) return false;
            foreach (var gone in _asked.Candidates.Where(candidate => !scan.Holds(candidate.Session, candidate.Source)).Select(candidate => candidate.Session).Chunk(500)) Send(new(HistoryRecord.Absent) { Sessions = gone });
            Said(scan);
            return true;
        }

        public void NotJudged(HistoryScan scan) => Said(scan);

        private void Said(HistoryScan scan) => Send(new(HistoryRecord.Scan) { Completeness = scan.Completeness.ToString(), Message = Cut(scan.Reason), Empty = scan.IsEmpty });

        public void Unchanged(int count) => _unchanged += count;
        public void Failed(string source, Exception exception) => Send(new(HistoryRecord.Failed) { Source = _files.Host(source), Message = Cut(exception.Message) });
        public void Skipped(HistoryFileStamp file, Exception exception) => Send(new(HistoryRecord.Failed) { Source = _files.Host(file.Path), Message = Cut(exception.Message), Length = file.Length, Written = file.Written, Damaged = exception is DamagedTranscriptException ? true : null });
        public void Warn(string warning) => Send(new(HistoryRecord.Warning) { Message = Cut(warning) });
        public void Unlisted(string sessionId) => Send(new(HistoryRecord.Unlisted) { Message = Cut(sessionId) });

        public void Done()
        {
            lock (_lock)
            {
                Send(new(HistoryRecord.Done) { Count = _sent, Unchanged = _unchanged });
                _ended = true;
            }
        }

        private void Working()
        {
            // Not while a line is on its way: that says as much.
            if (!_lock.TryEnter()) return;
            try { if (!_ended && !IsBroken) { Send(new(HistoryRecord.Working)); _sent--; } }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException) { }
            finally { _lock.Exit(); }
        }

        private void Send(HistoryRecord record)
        {
            lock (_lock)
            {
                try { BridgeLines.WriteAsync(_stream, record, _stop).GetAwaiter().GetResult(); }
                catch { IsBroken = true; throw; }
                _sent++;
            }
        }

        /// <summary>A source's key without the agent it starts with.</summary>
        private string Wire(string source) => _files.Host(source[(source.IndexOf('|') + 1)..]);

        public void Dispose() { lock (_lock) _ended = true; _working.Dispose(); }
    }

    internal static string? Cut(string? text) => text is { Length: > MostSaid } ? text[..MostSaid] : text;

    private static HistoryHead Head(Conversation conversation, HostFiles files) => new(conversation.SessionId, conversation.Title, conversation.StartedAt, conversation.UpdatedAt,
        files.Host(conversation.SourcePath), conversation.TextIndexed, conversation.TitleFromPrompt, conversation.WorkingDirectory, conversation.TextNote);

    /// <summary>A text in pieces a line can hold, none ending inside a character of two.</summary>
    internal static List<(int Start, int Length)> Parts(string text)
    {
        var parts = new List<(int, int)>();
        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(TextPart, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1])) length--;
            parts.Add((start, length));
            start += length;
        }
        return parts;
    }

    // ---- one conversation ----

    private static TranscriptAnswer Answer(TranscriptRequest request, HostFiles files)
    {
        try
        {
            var agent = Definition(request.Agent, files);
            switch (request.Operation)
            {
                case TranscriptRequest.Check when request.Session is { } session:
                    return new(Verdict: Check(agent, session, SourceOf(agent, request.Source, files), request.Known).ToString());
                case TranscriptRequest.Messages when request.Session is { } session && AgentLaunchBuilder.IsExactSessionId(agent.ToolId, session):
                    return new(Messages: Messages(agent, session, SourceOf(agent, request.Source, files)));
                case TranscriptRequest.Created when request is { Mark.Length: > 0, Folder: { } folder, From: { } from } && agent.ToolId == "codex":
                    return Marked(agent, folder, from, request.Mark, files);
                case TranscriptRequest.Created when request.Folder is { } folder && request.From is { } from:
                    return Created(agent, folder, from, request.Exclude?.ToHashSet(StringComparer.OrdinalIgnoreCase), files);
                case TranscriptRequest.Taken when agent.ToolId == "grok" && request.Session is { } session:
                    return new(Taken: GrokHistoryReader.IdTaken(agent.HistoryDirectory, session));
                case TranscriptRequest.FinishedReplies when request.Session is { } session && AgentLaunchBuilder.IsExactSessionId(agent.ToolId, session):
                    return new(Finished: Fitting(FinishedReplyReader.Read(agent.ToolId, agent.HistoryDirectory, session, SourceOf(agent, request.Source, files), request.Count ?? 1)));
                default: return new(Problem: "Not something SicTerm asks.");
            }
        }
        catch (Exception exception) when (HistoryReader.IsSourceError(exception)) { return new(Problem: Cut(exception.Message)); }
    }

    /// <summary>
    /// As many of the replies as one line of an answer holds, the newest first. A reply is given whole or not at all: the oldest are left out, and when not even
    /// the newest fits, the answer says so and has none.
    /// </summary>
    internal static FinishedReplyResult Fitting(FinishedReplyResult found)
    {
        while (true)
        {
            try { _ = BridgeLines.LineOf(new TranscriptAnswer(Finished: found)); return found; }
            catch (ArgumentException) when (found.Replies.Count > 0)
            {
                found = found.Replies.Count > 1 ? found with { Replies = [.. found.Replies.SkipLast(1)], HasEarlier = true }
                    : new(FinishedReplyStatus.TooLong, [], found.NewerWorkInProgress, found.HasEarlier);
            }
        }
    }

    /// <summary><see cref="ResumeSource.Check"/>, with the catalog's record made of what was sent of it.</summary>
    private static ResumeVerdict Check(AgentDefinition agent, string session, string? source, bool known) =>
        // A source that is not where the agent keeps them is not looked at, which says nothing of whether the conversation is there.
        !AgentLaunchBuilder.IsExactSessionId(agent.ToolId, session) || known && source is null && agent.ToolId is ("claude" or "codex") ? ResumeVerdict.Unavailable
        : ResumeSource.Check(agent, known ? new(agent.Id, session, "", null, default, default, source ?? "", agent.HistoryDirectory, "") : null, session);

    /// <summary>
    /// The file a conversation is said to be in, when it lies where the agent keeps such files; null otherwise. For the tools that keep all
    /// their conversations in one database it is that database, whatever was said.
    /// </summary>
    internal static string? SourceOf(AgentDefinition agent, string? source, HostFiles files)
    {
        switch (agent.ToolId)
        {
            case "opencode": return Path.Combine(agent.HistoryDirectory, OpenCodeHistoryReader.DatabaseName);
            case "claude" or "codex":
                if (source is null || HostPath.NormalizePosix(source) != source || !source.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return null;
                var folder = files.Host(Path.Combine(agent.HistoryDirectory, agent.ToolId == "claude" ? "projects" : "sessions")) + "/";
                return source.StartsWith(folder, StringComparison.Ordinal) ? files.Local(source) : null;
            default: return null;
        }
    }

    private static IReadOnlyList<TranscriptLine> Messages(AgentDefinition agent, string session, string? source)
    {
        var path = agent.ToolId switch
        {
            "agy" => TranscriptTail.AgyTranscript(agent.HistoryDirectory, session),
            "grok" => GrokHistoryReader.DatabasePath(agent.HistoryDirectory, session),
            _ => source
        };
        // The file is the conversation's by the session it holds, not by its name.
        if (path is null || !File.Exists(path) || agent.ToolId is ("claude" or "codex") && TranscriptReader.ReadSessionId(agent, path) != session) throw new InvalidDataException("The conversation was not found.");
        return Newest(TranscriptTail.Messages(agent.ToolId, new TranscriptSource(path, session)));
    }

    /// <summary>The last of a conversation's messages, as many as an answer holds, oldest first.</summary>
    internal static IReadOnlyList<TranscriptLine> Newest(IEnumerable<TranscriptMessage> messages)
    {
        var lines = new List<TranscriptLine>();
        var left = MostMessageText;
        foreach (var message in messages.Reverse())
        {
            if (lines.Count == MostMessages || left <= 0) break;
            var text = message.Text.Length <= left ? message.Text : "…" + message.Text[^left..];
            left -= text.Length;
            lines.Add(TranscriptLine.Of(message, text));
        }
        lines.Reverse();
        return lines;
    }

    private static TranscriptAnswer Created(AgentDefinition agent, string folder, DateTimeOffset from, IReadOnlySet<string>? exclude, HostFiles files)
    {
        if (HostPath.NormalizePosix(folder) != folder) return new(Problem: "Not a full path.");
        bool complete;
        IEnumerable<HistoryHead> found;
        switch (agent.ToolId)
        {
            case "codex":
                found = CodexSessions.FindCreated(agent, folder, from, exclude, out complete).Select(rollout => new HistoryHead(rollout.SessionId, "", rollout.StartedAt, rollout.StartedAt, files.Host(rollout.Path), false, false, rollout.WorkingDirectory));
                break;
            case "agy":
                found = AgyHistoryReader.FindCreated(agent, folder, from, exclude, out complete).Select(id => new HistoryHead(id, "", from, from, files.Host(TranscriptTail.AgyTranscript(agent.HistoryDirectory, id)), false, false, folder));
                break;
            default: return new(Problem: "This agent's conversations are named as they start.");
        }
        var list = found.Take(101).ToList();
        return new(Conversations: [.. list.Take(100)], Complete: complete && list.Count <= 100);
    }

    /// <summary>Codex's rollouts, in their folders by year, month and day. One that cannot be looked in fails the look.</summary>
    private static readonly EnumerationOptions Rollouts = new() { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = false, AttributesToSkip = 0 };

    /// <summary>
    /// What a Codex home shows of the lead whose launch mark is <paramref name="mark"/>: the sessions begun in its folder since its start, each
    /// with whose it is by the rules Codex itself wrote down (<see cref="CodexSessions.StrictLeadEvidenceOf"/>: a mark in a message or in what a
    /// tool printed is not looked at), and every other session written since, in any folder. One of those may be where a <c>/resume</c> in the
    /// pane went, which leaves no other trace. Each has the time it was last written. None is left out for being another pane's: the lead may be in it now.
    /// </summary>
    private static TranscriptAnswer Marked(AgentDefinition agent, string folder, DateTimeOffset from, string mark, HostFiles files)
    {
        if (HostPath.NormalizePosix(folder) != folder) return new(Problem: "Not a full path.");
        var created = CodexSessions.FindCreated(agent, folder, from, null, out var complete).ToDictionary(rollout => rollout.Path, LocalPaths.Comparer);
        var (begun, others) = (new List<HistoryHead>(), new List<HistoryHead>());
        foreach (var file in new DirectoryInfo(Path.Combine(agent.HistoryDirectory, "sessions")).EnumerateFiles("rollout-*.jsonl", Rollouts))
        {
            // The same two seconds a session may have begun before its start.
            var written = file.LastWriteTimeUtc;
            if (written < from.UtcDateTime.AddSeconds(-2)) continue;
            if (created.Remove(file.FullName, out var rollout)) begun.Add(Of(rollout) with { Evidence = CodexSessions.StrictLeadEvidenceOf(rollout.Path, mark).ToString() });
            else if (CodexSessions.ReadHeader(agent, file.FullName) is not { } other) complete = false;
            else others.Add(Of(other));

            HistoryHead Of(CodexRollout found) => new(found.SessionId, "", found.StartedAt, new(written), files.Host(found.Path), false, false, found.WorkingDirectory);
        }
        // One of them went, or was not there to be listed.
        if (created.Count > 0 || begun.Count > 100 || others.Count > 100) complete = false;
        return new(Conversations: [.. begun.Take(100)], Complete: complete, Others: [.. others.Take(100)]);
    }
}
