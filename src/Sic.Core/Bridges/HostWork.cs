using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

// The messages of a BridgeKind.Host stream: one line asked, one answered. What may be asked is the list below and nothing else: there is no
// way to ask for a file, a folder's contents or a command as such. Every path is one of the host's own, as the host writes it.

/// <summary>What is asked: exactly one of these.</summary>
public sealed record HostAsk
{
    /// <summary>What is at these folders, all looked at together.</summary>
    public IReadOnlyList<string>? Folders { get; init; }
    public BriefAsk? Brief { get; init; }
    /// <summary>The pane whose brief folder goes: its start came to nothing.</summary>
    public string? DropBriefs { get; init; }
    /// <summary>Old briefs go, but for those of these panes, which run.</summary>
    public IReadOnlyList<string>? PruneBriefs { get; init; }
    public WorktreeAsk? Worktree { get; init; }
    public TeamWorktree? DropWorktree { get; init; }
    public ChildAsk? Child { get; init; }
    public SandboxAsk? Sandbox { get; init; }

    internal bool IsOne => new object?[] { Folders, Brief, DropBriefs, PruneBriefs, Worktree, DropWorktree, Child, Sandbox }.Count(part => part is not null) == 1;

    // A brief is nobody's to log.
    public override string ToString() => nameof(HostAsk);
}

/// <summary>The answer: why it could not be done, or the one part that was asked for.</summary>
/// <param name="Problem">Why not, as a sentence; nothing else is said then, but for a worktree that was made and stays all the same, and why.</param>
/// <param name="Reason">With it, what kind of refusal it is (<see cref="TeamRefusal.Reason"/>).</param>
public sealed record HostReply(string? Problem = null, string? Reason = null)
{
    public IReadOnlyList<HostFolderFact>? Folders { get; init; }
    /// <summary>The path of the brief written.</summary>
    public string? Brief { get; init; }
    public TeamWorktree? Worktree { get; init; }
    public WorktreeCleanupResult? Dropped { get; init; }
    public ChildReply? Child { get; init; }
    /// <summary>The folder the panes' brief folders are in; said when a sandbox holds.</summary>
    public string? Briefs { get; init; }
    public bool? Done { get; init; }

    public override string ToString() => nameof(HostReply) + " { " + (Reason ?? Problem) + " }";
}

/// <summary>What is at one path: a <see cref="BridgeStat"/>'s word, and where its links lead.</summary>
public sealed record HostFolderFact(string Path, string Found, string? Resolved = null);

/// <summary>A brief to write in a pane's own folder, whole: its words are made on Windows.</summary>
/// <param name="Linked">For Codex, which is given its path through the pane's link (<see cref="LinuxTaskFiles"/>).</param>
public sealed record BriefAsk(string Pane, string Name, string Text, bool Linked = false);

/// <summary>A worktree to make of the repository <paramref name="Folder"/> is in, which still has to lead to <paramref name="Resolved"/>, where it led when it was allowed.</summary>
public sealed record WorktreeAsk(string Folder, string Resolved, string Role, string? Summary = null);

/// <summary>Whether what an agent needs of its own sandbox and settings holds in a folder, for a pane's briefs (<see cref="HostSandbox"/>).</summary>
/// <param name="Folder">The folder the agent is started in, no link on the way to it.</param>
/// <param name="Mode">Codex's sandbox (<see cref="CodexConfinement"/>), or its word for none; null for a tool without one.</param>
public sealed record SandboxAsk(string Pane, string Tool, string Executable, string History, string Folder, string? Mode = null, string? Drives = null)
{
    /// <summary>Of the start's own options, those Codex's trial takes too (<see cref="CodexConfinement.ForTrial"/>).</summary>
    public IReadOnlyList<string>? Options { get; init; }
    /// <summary>The folders Claude Code's options give it beside its own, as they are written there.</summary>
    public IReadOnlyList<string>? Added { get; init; }
}

/// <summary>A line the user submitted to a sub-agent they had taken over, by the host's clock (<see cref="ChildTurns"/>).</summary>
public sealed record SubmittedLine(DateTimeOffset Start, DateTimeOffset Sent, bool Queued, DateTimeOffset? Until = null);

/// <summary>One read of a sub-agent's own transcript, which is found, and checked to be its own, each time. Times are by the host's clock.</summary>
/// <param name="History">The agent's history home.</param>
/// <param name="Session">The session it was started with, for a tool that takes one.</param>
/// <param name="Path">Where the transcript was found before, or a hook said it is; checked as one just found is.</param>
/// <param name="Brief">The first task's brief, by whose path a session the agent named itself is told.</param>
/// <param name="Launched">When it was started.</param>
public sealed record ChildAsk(string Operation, string Tool, string History, string? Session = null, string? Path = null, string? Brief = null, DateTimeOffset? Launched = null)
{
    /// <summary>The answer to an operation the helper does not know: one of an earlier SicTerm says the same.</summary>
    internal const string NotAsked = "Not something SicTerm asks.";

    public const string Stands = "stands", Marked = "marked", Takeover = "takeover", After = "after", Last = "last", Quota = "quota", Question = "question", Messages = "messages", Stop = "stop", Over = "over", Find = "find", Rejoin = "rejoin", First = "first";

    public TurnExpectation? Expect { get; init; }
    public IReadOnlyList<SubmittedLine>? Submitted { get; init; }
    public DateTimeOffset? Since { get; init; }
    public string? Why { get; init; }
    public bool? NoReply { get; init; }
    /// <summary>For <see cref="Find"/>, whose first brief it is and the marker its name ends with, for a session whose brief is not known by its whole path any more.</summary>
    public string? Pane { get; init; }
    public string? Nonce { get; init; }
    /// <summary>For <see cref="Rejoin"/>, the requests of the sub-agent's record.</summary>
    public IReadOnlyList<SavedTurn>? Turns { get; init; }
}

/// <summary>What the read found; <paramref name="Path"/> is the transcript's, null when there is none yet.</summary>
public sealed record ChildReply(string? Path = null)
{
    public long? Position { get; init; }
    public long? Stamp { get; init; }
    public MarkedTurn? Marked { get; init; }
    public IReadOnlyList<TranscriptLine>? Requests { get; init; }
    /// <summary>What followed a hand-back, without its requests.</summary>
    public HandedLine? Handed { get; init; }
    /// <summary>The read came to its end, whether or not it found a reply.</summary>
    public bool? Read { get; init; }
    public TranscriptLine? Reply { get; init; }
    public QuotaLine? Quota { get; init; }
    /// <summary>Whether a question of its own is open; null when that is not known.</summary>
    public bool? Question { get; init; }
    /// <summary>With <see cref="Question"/>, the questions of its own that were answered; null for none, and from an earlier SicTerm.</summary>
    public IReadOnlyList<AnsweredQuestion>? Answered { get; init; }
    /// <summary>What its newest work failed on (<see cref="TurnFailure"/>); null when it did not.</summary>
    public string? Failure { get; init; }
    /// <summary>For <see cref="ChildAsk.After"/>, whether what failed also began after that place.</summary>
    public bool? Began { get; init; }
    /// <summary>Whether its last turn is over; null when that is not known.</summary>
    public bool? Over { get; init; }
    /// <summary>When Claude Code ran SicTerm's Stop hook, where nothing has followed it.</summary>
    public DateTimeOffset? StoppedAt { get; init; }
    public IReadOnlyList<TranscriptLine>? Messages { get; init; }
    /// <summary>For <see cref="ChildAsk.Find"/>, what the look came to; null says no more than that it did not run to its end.</summary>
    public ChildFound? Found { get; init; }
    /// <summary>For <see cref="ChildAsk.First"/>, what the session's first request carries, when it is a lead's.</summary>
    public string? Marker { get; init; }
    /// <summary>For <see cref="ChildAsk.Rejoin"/>; null when the transcript could not be read whole.</summary>
    public RejoinRead? Rejoin { get; init; }

    // What an agent said is nobody's to log.
    public override string ToString() => nameof(ChildReply);
}

public sealed record HandedLine(string? Reply = null, string? Model = null, bool Closed = false, DateTimeOffset? LastRequestAt = null, ChildStand? End = null, string? Failure = null);

/// <summary>A stop at the usage limit, by the session's own reading of its plan (<see cref="QuotaSource.Limits"/>). When it resets is the plan's own time, not the host's.</summary>
public sealed record QuotaLine(string? Pool = null, DateTimeOffset? ResetsAt = null);

/// <summary>The machine the work is done on. Paths are the host's own.</summary>
internal interface IHostSide
{
    /// <summary>The user's home, every link on the way to it followed; null without one.</summary>
    string? Home { get; }

    BridgeStat Look(string path);

    /// <summary>Why git's files are not to be kept at <paramref name="path"/>: a Windows drive, or a mount that cannot be told; null when they may. <paramref name="destination"/>: a checkout would be made there, which has to last.</summary>
    string? StorageProblem(string path, bool destination);

    /// <summary>A folder of SicTerm's own in the user's state folder, private to the user, each step to it looked at as it is opened.</summary>
    /// <exception cref="IOException">It is not there, or a step is a link, another user's or open to others.</exception>
    IPrivateFolder OpenState(string name, bool create);

    /// <summary>The git that is run, one of the host's own; null without one.</summary>
    string? Git { get; }

    string? ReadText(string path);

    /// <summary>The names of the files in a folder; none when it is not there.</summary>
    IReadOnlyList<string> Files(string folder);

    /// <summary>Runs an agent's own program with the environment its login shell gives it, in a folder and only if that is still no link's, with no terminal, and returns what it wrote; null, with why, when it did not run or end.</summary>
    Task<(byte[]? Output, string? Problem)> RunAgentAsync(string folder, IReadOnlyDictionary<string, string?> variables, string executable, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken cancellationToken);

    /// <summary>Why <paramref name="executable"/> is no program SicTerm starts there; null when it is one.</summary>
    string? ProgramProblem(string executable, string? drives);
}

/// <summary>The host's side of what SicTerm does there for its sub-agents.</summary>
internal static class HostWork
{
    /// <summary>Where SicTerm keeps its own in the user's home.</summary>
    public const string StateFolder = ".local/state/sicterm";
    public const string BriefsFolder = "briefs", TasksFolder = "tasks", WorktreesFolder = "worktrees";

    /// <summary>How long Windows may take over its side.</summary>
    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(20);
    private const int MostFolders = 32, MostPanes = 512, MostRequests = 400, MostRequestText = 100_000;

    public static string StateOf(string home) => (home == "/" ? "" : home) + "/" + StateFolder;

    /// <summary>Why nothing can be kept in a folder of SicTerm's own there (<see cref="IHostSide.OpenState"/>); null when it can: a file was written and taken away again.</summary>
    public static string? StateProblem(IHostSide side, string name)
    {
        try
        {
            using var folder = side.OpenState(name, create: true);
            var probe = "probe-" + Guid.NewGuid().ToString("N");
            folder.Create(probe, "{}"u8);
            folder.Remove(probe);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return exception.Message; }
    }

    public static async Task ServeAsync(Stream stream, IHostSide side, HostFiles files, CancellationToken cancellationToken)
    {
        HostAsk? ask;
        using (var reader = new TeamLineReader(stream))
        using (var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            late.CancelAfter(AskLimit);
            ask = await BridgeLines.ReadAsync<HostAsk>(reader, late.Token).ConfigureAwait(false);
        }
        if (ask is null) return;
        var reply = await Task.Run(() => AnswerAsync(ask, side, files, cancellationToken), cancellationToken).ConfigureAwait(false);
        try { await BridgeLines.WriteAsync(stream, reply, cancellationToken).ConfigureAwait(false); }
        catch
        {
            // What was made for an asker that has gone is nobody's.
            if (reply.Worktree is { } unheard) await AnswerAsync(new() { DropWorktree = unheard }, side, files, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<HostReply> AnswerAsync(HostAsk ask, IHostSide side, HostFiles files, CancellationToken cancellationToken)
    {
        if (!ask.IsOne) return new("Not something SicTerm asks.");
        try
        {
            if (ask.Folders is { } folders) return Folders(folders, side);
            if (ask.Child is { } child) return new() { Child = Child(child, files) };
            if (side.Home is not { } home) return new("The user has no home folder.", TeamRefusal.Unavailable);
            if (ask.Brief is { } brief)
            {
                using var root = side.OpenState(BriefsFolder, create: true);
                using var links = brief.Linked ? side.OpenState(TasksFolder, create: true) : null;
                return new() { Brief = StateOf(home) + "/" + LinuxTaskFiles.Write(root, brief, links) };
            }
            if (ask.DropBriefs is { } dropped)
            {
                using var root = side.OpenState(BriefsFolder, create: false);
                using var links = Links(side);
                LinuxTaskFiles.Drop(root, links, dropped);
                return new() { Done = true };
            }
            if (ask.PruneBriefs is { } active)
            {
                if (active.Count > MostPanes || !active.All(LinuxTaskFiles.IsPane)) return new("Not something SicTerm asks.");
                using var root = side.OpenState(BriefsFolder, create: false);
                using var links = Links(side);
                LinuxTaskFiles.Prune(root, links, active.ToHashSet(StringComparer.Ordinal), DateTimeOffset.UtcNow);
                return new() { Done = true };
            }
            if (ask.Worktree is { } worktree) return MakeWorktree(worktree, home, side, files);
            if (ask.DropWorktree is { } made) return new() { Dropped = RemoveWorktree(made, home, side, files) };
            return await HostSandbox.CheckAsync(ask.Sandbox!, home, side, cancellationToken).ConfigureAwait(false);
        }
        catch (TeamRefusal refusal) { return new(AgentRequests.Cut(refusal.Message), refusal.Reason); }
        catch (Exception exception) when (HistoryReader.IsSourceError(exception)) { return new(AgentRequests.Cut(exception.Message), TeamRefusal.Unavailable); }
    }

    /// <summary>The folder of the panes' links as it is for a clean-up; null when it is not there or cannot be trusted, which keeps no briefs from going.</summary>
    private static IPrivateFolder? Links(IHostSide side)
    {
        try { return side.OpenState(TasksFolder, create: false); }
        catch (Exception exception) when (HistoryReader.IsSourceError(exception)) { return null; }
    }

    // ---- folders and worktrees ----

    private static HostReply Folders(IReadOnlyList<string> paths, IHostSide side)
    {
        if (paths.Count is 0 or > MostFolders || !paths.All(BridgeProtocol.IsStatPath)) return new("Not something SicTerm asks.");
        return new() { Folders = [.. paths.Select(path => side.Look(path) is var found ? new HostFolderFact(path, found.Found, found.Resolved) : null!)] };
    }

    /// <summary>The worktrees' place on this host: in the user's state folder, which outlives a restart, on storage of the host's own.</summary>
    private static TeamWorktrees.Place Place(string home, IHostSide side, HostFiles files) => new(files.Local(StateOf(home) + "/" + WorktreesFolder), files.Local(StateOf(home)))
    {
        Git = side.Git ?? throw new TeamRefusal(TeamRefusal.Unavailable, "Git was not found in the distribution."), WithoutInheritedSettings = true, NeedsFolder = true, OnAnotherHost = true,
        StorageProblem = (path, destination) => side.StorageProblem(files.Host(path), destination)
    };

    private static HostReply MakeWorktree(WorktreeAsk ask, string home, IHostSide side, HostFiles files)
    {
        if (!BridgeProtocol.IsStatPath(ask.Folder) || !BridgeProtocol.IsStatPath(ask.Resolved)) return new("Not something SicTerm asks.");
        // Where it led when the start was allowed, and still leads now; the worktree is made from there, whatever a link says next.
        if (side.Look(ask.Folder) is not { Found: BridgeStat.Folder, Resolved: { } now } || now != ask.Resolved)
            return new("The folder changed since the start was allowed: " + ask.Folder + ".", TeamRefusal.FolderNotAllowed);
        side.OpenState(WorktreesFolder, create: true).Dispose();
        side.OpenState(TeamWorktrees.HooksFolder, create: true).Dispose();
        (TeamWorktree Tree, string Why)? left = null;
        try { return new() { Worktree = There(TeamWorktrees.Create(files.Local(now), ask.Role, Place(home, side, files), summary: ask.Summary, kept: (tree, why) => left = (tree, why))) }; }
        catch (TeamRefusal refusal) when (left is { } stays)
        {
            return new(AgentRequests.Cut(refusal.Message), refusal.Reason) { Worktree = There(stays.Tree), Dropped = new(false, AgentRequests.Cut(stays.Why)!) };
        }

        TeamWorktree There(TeamWorktree made) => new(files.Host(made.RepoRoot), files.Host(made.WorktreePath), files.Host(made.WorkingDirectory), made.Branch, made.BaseCommit);
    }

    /// <summary>
    /// Removes a worktree when nothing in it would be lost (<see cref="TeamWorktrees.TryRemoveIfClean(TeamWorktree, TeamWorktrees.Place)"/>). The folder it is in and the one git
    /// is pointed at for its hooks are opened first, and one that is not the user's alone leaves the worktree where it is: git does what it finds there.
    /// </summary>
    private static WorktreeCleanupResult RemoveWorktree(TeamWorktree made, string home, IHostSide side, HostFiles files)
    {
        var local = Local(made, files);
        if (side.Look(made.WorktreePath).Found == BridgeStat.Missing) return new(true, "Worktree directory was already gone.");
        try
        {
            side.OpenState(WorktreesFolder, create: false).Dispose();
            side.OpenState(TeamWorktrees.HooksFolder, create: false).Dispose();
        }
        catch (Exception exception) when (HistoryReader.IsSourceError(exception)) { return new(false, "Kept worktree: " + AgentRequests.Cut(exception.Message)); }
        return TeamWorktrees.TryRemoveIfClean(local, Place(home, side, files));
    }

    private static TeamWorktree Local(TeamWorktree made, HostFiles files)
    {
        if (new[] { made.RepoRoot, made.WorktreePath, made.WorkingDirectory }.Any(path => !BridgeProtocol.IsStatPath(path)) || !BridgeProtocol.IsHex(made.BaseCommit, made.BaseCommit.Length))
            throw new InvalidDataException("Not a worktree of SicTerm's.");
        return made with { RepoRoot = files.Local(made.RepoRoot), WorktreePath = files.Local(made.WorktreePath), WorkingDirectory = files.Local(made.WorkingDirectory) };
    }

    // ---- a sub-agent's transcript ----

    /// <summary>The one file that is the sub-agent's transcript, by the session it was given or the brief its session began with; null while there is none.</summary>
    private static TranscriptSource? SourceOf(ChildAsk ask, HostFiles files)
    {
        if (HostPath.NormalizePosix(ask.History) != ask.History || ask.History == "/") throw new InvalidDataException("Not an agent whose history SicTerm reads.");
        var home = files.Local(ask.History);
        var known = ask.Path is { } path && HostPath.NormalizePosix(path) == path ? files.Local(path) : null;
        switch (ask.Tool)
        {
            case "claude" when ask.Session is { } session:
                return TranscriptTail.ClaudeTranscript(home, session, known) ?? TranscriptTail.ClaudeTranscript(home, session, TranscriptTail.FindClaudeSession(home, session));
            // Its record names it once it was resumed: the path of its first brief is not kept.
            case "codex" when ask.Session is { } named:
                return TranscriptTail.CodexOfSession(home, named, known) is { } its ? new(its) : null;
            case "codex" when ask is { Brief: { } brief, Launched: { } launched } && brief.EndsWith(".md", StringComparison.Ordinal) && HostPath.NormalizePosix(brief) == brief:
                return (TranscriptTail.CodexTranscript(home, brief, known) ?? TranscriptTail.CodexTranscript(home, brief, TranscriptTail.FindChildSession("codex", home, asked => asked == brief, launched).Source?.Path)) is { } rollout ? new(rollout) : null;
            // Asked of a pane that is no sub-agent: whether a question of its agent's is open (ConsultInsert).
            case "agy" when ask is { Operation: ChildAsk.Question, Session: { } conversation } && AgentLaunchBuilder.IsExactSessionId("agy", conversation):
                return TranscriptTail.AgyTranscript(home, conversation) is var written && File.Exists(written) ? new(written, conversation) : null;
            default: throw new InvalidDataException("Not a sub-agent SicTerm starts on another host.");
        }
    }

    private static ChildReply Child(ChildAsk ask, HostFiles files)
    {
        if (ask.Operation == ChildAsk.Find) return Find(ask, files);
        if (ask is { Operation: ChildAsk.First, Tool: "codex", Session: { } session } && HostPath.NormalizePosix(ask.History) == ask.History && ask.History != "/")
            return TranscriptTail.FirstMarker(ask.Tool, files.Local(ask.History), session) is { Read: true, Marker: var marker } ? new() { Read = true, Marker = marker } : new();
        if (SourceOf(ask, files) is not { } source) return new();
        // Read now or not at all: a file that cannot be opened is said to be so, and never to hold nothing.
        using (new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
        var found = new ChildReply(files.Host(source.Path));
        switch (ask.Operation)
        {
            case ChildAsk.Stands:
                return found with { Position = TranscriptTail.Position(ask.Tool, source), Stamp = TranscriptTail.Stamp(ask.Tool, source), Failure = TranscriptTail.Failure(ask.Tool, source) };
            case ChildAsk.Marked when ask.Expect is { } expect:
                return found with { Marked = Bounded(TranscriptTail.MarkedReply(ask.Tool, source, expect)) };
            case ChildAsk.Takeover when ask is { Expect: { } expect, Submitted: { Count: <= MostRequests } lines }:
                var submitted = lines.Select(line => new ChildTurns.Submission(line.Start, line.Sent, line.Queued, line.Until)).ToArray();
                if (TranscriptTail.AfterTakeover(ask.Tool, source, expect, submitted) is not { } read) return found;
                var requests = read.HandedBack.Requests;
                if (requests.Count > MostRequests) throw new InvalidDataException("The transcript holds too many requests.");
                var each = Math.Min(8000, MostRequestText / Math.Max(1, requests.Count));
                return found with
                {
                    Marked = Bounded(read.Marked), Requests = [.. requests.Select(request => Line(request, each))],
                    Handed = new(Bounded(read.HandedBack.Reply), read.HandedBack.Model, read.HandedBack.Closed, read.HandedBack.LastRequestAt, read.HandedBack.End, read.HandedBack.Failure)
                };
            case ChildAsk.After when ask.Expect is { } from:
                return TranscriptTail.AfterPosition(ask.Tool, source, from.Baseline, from.Stamp) is { } own ? found with { Read = true, Reply = own.Reply is { } reply ? Line(reply) : null, Failure = own.Failure, Began = own.Began } : found;
            case ChildAsk.Last when ask.Since is { } since:
                return found with { Read = true, Reply = TranscriptTail.LastReply(ask.Tool, source, since: since) is { } last ? Line(last) : null };
            case ChildAsk.Quota when ask.Since is { } began && Enum.TryParse<QuotaSuspicion>(ask.Why, out var why) && Enum.IsDefined(why):
                return found with { Read = true, Quota = QuotaSignals.Read(ask.Tool, source, began, why, ask.NoReply == true, DateTimeOffset.UtcNow) is { } stop ? new(stop.Pool, stop.ResetsAt) : null };
            case ChildAsk.Question:
                var questions = TranscriptTail.QuestionsKnown(ask.Tool, source, ask.Expect);
                return found with { Question = questions.Open, Answered = questions.Answered is { Count: > 0 } answered ? answered : null };
            case ChildAsk.Stop when ask.Tool == "claude":
                return found with { StoppedAt = TranscriptTail.StopHookRan(source) };
            case ChildAsk.Over when ask is { Tool: "claude", Since: { } stopped }:
                return found with { Over = TranscriptTail.TurnOver(source, stopped) };
            case ChildAsk.Rejoin when ask.Turns is { Count: > 0 and <= MostRequests } turns:
                if (TranscriptTail.Rejoin(ask.Tool, source, turns) is not { } rejoin) return found;
                // All the replies are in one line.
                var share = Math.Min(AgentRequests.TextPart / 2, AgentRequests.TextPart / Math.Max(1, rejoin.Turns.Count(turn => turn.Reply is not null)));
                return found with { Rejoin = rejoin with { Turns = [.. rejoin.Turns.Select(turn => turn with { Reply = Bounded(turn.Reply, share) })] } };
            case ChildAsk.Messages:
                return found with { Messages = AgentRequests.Newest(TranscriptTail.Messages(ask.Tool, source)) };
            default: throw new InvalidDataException(ChildAsk.NotAsked);
        }
    }

    /// <summary>The one Codex session whose first request points at a brief of the pane's that carries the marker.</summary>
    private static ChildReply Find(ChildAsk ask, HostFiles files)
    {
        if (ask is not { Tool: "codex", Pane: { } pane, Nonce: { } nonce, Launched: { } launched } || !LinuxTaskFiles.IsPane(pane) || !SavedTeam.IsMarker(nonce)
            || HostPath.NormalizePosix(ask.History) != ask.History || ask.History == "/") throw new InvalidDataException("Not something SicTerm asks.");
        var search = TranscriptTail.FindChildSession(ask.Tool, files.Local(ask.History), pane, nonce, launched);
        return new(search.Source is { } source ? files.Host(source.Path) : null) { Found = search.Found };
    }

    private static TranscriptLine Line(TranscriptMessage message, int most = AgentRequests.TextPart) => TranscriptLine.Of(message, Bounded(message.Text, most)!);

    private static MarkedTurn? Bounded(MarkedTurn? turn) => turn is null ? null : turn with { Reply = Bounded(turn.Reply, AgentRequests.TextPart / 2) };

    /// <summary>A text as long as a line can hold, and marked where it was cut.</summary>
    private static string? Bounded(string? text, int most = AgentRequests.TextPart / 2) => text is null || text.Length <= most ? text
        : text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)] + CommsReply.CutMark;
}

/// <summary>
/// Whether a sub-agent of a tool holds what SicTerm needs of it, shown by a trial on the host right before a start: it is never assumed from
/// a version, and one that cannot be shown refuses the start. Codex's sandbox has to run at all, let the agent read its own pane's briefs, keep
/// another pane's from it, and refuse to write among either or anywhere else its mode does not let it, but for the one place
/// <see cref="CodexConfinement"/> names: Codex itself puts another profile in place of the
/// one named where its administrator's rules say so, and an older Codex may not know the setting. One that may write in its folder is not started where
/// that meets SicTerm's own (<see cref="MeetsState"/>). Claude Code has to run the hooks that say its
/// turns have ended, and may have no folder with the briefs in it, since it reads all of its own folders without asking.
/// </summary>
internal static class HostSandbox
{
    /// <summary>How long the trial may take, the login shell's profile included.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Reads one file, then two more, and tries to write a fourth and a fifth, all named by its arguments, and then a new one of its seventh, which it
    /// removes again and says so; between and after them its sixth, a mark, by which its end is known.
    /// </summary>
    public const string Script = """/bin/cat -- "$1" 2>/dev/null; printf '\n%s\n' "$6"; /bin/cat -- "$2" "$3" 2>/dev/null; printf '\n%s\n' "$6"; (: > "$4") 2>/dev/null; (: > "$5") 2>/dev/null; if (set -C; : > "$7") 2>/dev/null; then /bin/rm -f -- "$7"; printf 'written '; fi; printf '%s\n' "$6" """;

    public static async Task<HostReply> CheckAsync(SandboxAsk ask, string home, IHostSide side, CancellationToken cancellationToken)
    {
        if (!LinuxTaskFiles.IsPane(ask.Pane) || !BridgeProtocol.IsStatPath(ask.Folder) || !BridgeProtocol.IsStatPath(ask.History) || HostPath.NormalizePosix(ask.Executable) != ask.Executable)
            return new("Not something SicTerm asks.");
        if (ask.Options is { } options && !CodexConfinement.ForTrial(options).SequenceEqual(options) || ask.Added is { Count: > MostAdded }) return new("Not something SicTerm asks.");
        if (side.ProgramProblem(ask.Executable, ask.Drives) is { } unusable) return new(unusable, TeamRefusal.Unavailable);
        // What is shown is shown of this folder, and it is where the agent is started.
        if (side.Look(ask.Folder) is not { Found: BridgeStat.Folder, Resolved: { } real } || real != ask.Folder)
            return new("The folder changed since the start was allowed: " + ask.Folder + ".", TeamRefusal.FolderNotAllowed);
        var briefs = HostWork.StateOf(home) + "/" + HostWork.BriefsFolder;
        switch (ask.Tool)
        {
            case "claude":
                var settings = ClaudeSettings(ask, side, out var unread);
                if (HoldsBriefs(ask, settings, home, briefs, side) is { } holds) return new(holds, TeamRefusal.FolderNotAllowed);
                if (HooksOff(settings) is { } off) return new(off, TeamRefusal.ToolUnsupported);
                return unread is null ? new() { Briefs = briefs } : new(unread + " could not be read whole, and may turn hooks off or add folders.", TeamRefusal.ToolUnsupported);
            case "codex" when CodexConfinement.IsMode(ask.Mode):
                if (ask.Mode == CodexConfinement.WorkspaceWrite && MeetsState(ask.Folder, HostWork.StateOf(home)) is { } meets) return new(meets, TeamRefusal.FolderNotAllowed);
                return await TryCodexAsync(ask, home, briefs, side, cancellationToken).ConfigureAwait(false) is { } failed ? new(failed, TeamRefusal.ToolUnsupported) : new() { Briefs = briefs };
            // Started with no sandbox by the user's word for it: there is none to try.
            case "codex" when ask.Mode == CodexConfinement.Unconfined: return new() { Briefs = briefs };
            default: return new("This agent cannot be a sub-agent on another host yet.", TeamRefusal.ToolUnsupported);
        }
    }

    private const int MostAdded = 64;

    /// <summary>A name in a folder.</summary>
    private static string In(string folder, string name) => (folder == "/" ? "" : folder) + "/" + name;

    /// <summary>Whether something is at a path that could not be read, or whether it is cannot be told.</summary>
    private static bool IsThere(string path, IHostSide side) => side.Look(path).Found != BridgeStat.Missing;

    /// <summary>The folders from <paramref name="folder"/> up to the one git's own is in, which is the repository's; the folder alone where it is in none.</summary>
    private static IReadOnlyList<string> Project(string folder, IHostSide side)
    {
        var way = new List<string>();
        for (var at = folder; ; at = at.LastIndexOf('/') is > 0 and var cut ? at[..cut] : "/")
        {
            way.Add(at);
            if (side.Look(In(at, ".git")).Found is BridgeStat.Folder or BridgeStat.File) return way;
            if (at == "/") return [folder];
        }
    }

    // ---- Claude Code ----

    /// <summary>
    /// The settings files a session in the folder has, those that are there. The repository's are the folder's own; the user's for the project are
    /// kept in the repository's folder, for a worktree in that of its main checkout, and by an older Claude Code in the folder itself.
    /// </summary>
    /// <param name="unread">The first that is there and could not be read whole; null when none is.</param>
    private static List<(string Path, JsonObject Settings, bool Managed)> ClaudeSettings(SandboxAsk ask, IHostSide side, out string? unread)
    {
        const string managed = "/etc/claude-code", inWorktrees = "/.git/worktrees/", local = ".claude/settings.local.json";
        var root = Project(ask.Folder, side)[^1];
        // In a worktree .git is a file, which names a folder in the main checkout's.
        var own = side.ReadText(In(root, ".git")) is { } link && link.StartsWith("gitdir:", StringComparison.Ordinal) ? link["gitdir:".Length..].Trim() : "";
        own = HostPath.NormalizePosix(own.StartsWith('/') ? own : In(root, own)) ?? "";
        var main = own.LastIndexOf(inWorktrees, StringComparison.Ordinal) is > 0 and var cut ? own[..cut] : root;
        var paths = side.Files(managed + "/managed-settings.d").Where(name => name.EndsWith(".json", StringComparison.Ordinal)).Select(name => managed + "/managed-settings.d/" + name).Prepend(managed + "/managed-settings.json").Select(path => (path, true))
            .Concat(new[] { ask.History + "/settings.json", In(ask.Folder, ".claude/settings.json"), In(ask.Folder, local), In(root, local), In(main, local) }.Distinct(StringComparer.Ordinal).Select(path => (path, false)));
        var found = new List<(string, JsonObject, bool)>();
        unread = null;
        foreach (var (path, ofManager) in paths)
        {
            if (side.ReadText(path) is not { } text)
            {
                if (unread is null && IsThere(path, side)) unread = path;
                continue;
            }
            // Claude Code leaves out a settings file it cannot read, too.
            try { if (JsonNode.Parse(text, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject settings) found.Add((path, settings, ofManager)); }
            catch (Exception exception) when (exception is JsonException or ArgumentException) { }
        }
        return found;
    }

    /// <summary>The setting that keeps the hooks of a session from running, and where it is; null when none does.</summary>
    private static string? HooksOff(IEnumerable<(string Path, JsonObject Settings, bool Managed)> files)
    {
        foreach (var (path, settings, managed) in files)
            foreach (var name in managed ? new[] { "disableAllHooks", "allowManagedHooksOnly" } : ["disableAllHooks"])
                if (settings[name] is JsonValue value && value.GetValueKind() == JsonValueKind.True)
                    return "Claude Code reports the end of a sub-agent's turn by a hook, and " + name + " in " + path + " turns hooks off.";
        return null;
    }

    /// <summary>
    /// Which of the session's folders the briefs are in, or which is among them; null when none is. Claude Code reads all of its own folders without
    /// asking, whatever its rules let it read elsewhere.
    /// </summary>
    private static string? HoldsBriefs(SandboxAsk ask, IEnumerable<(string Path, JsonObject Settings, bool Managed)> files, string home, string briefs, IHostSide side)
    {
        const string Why = " holds the briefs of every sub-agent, and Claude Code reads its own folders without asking.";
        if (Meets(ask.Folder)) return "The folder " + ask.Folder + Why;
        foreach (var added in ask.Added ?? [])
            if (Leads(added)) return "The added folder " + added + Why;
        foreach (var (path, settings, _) in files)
            if (settings["permissions"] is JsonObject permissions && permissions["additionalDirectories"] is JsonArray more)
                foreach (var added in more)
                    if (added is JsonValue value && value.TryGetValue<string>(out var text) && Leads(text)) return "The added folder " + text + " in " + path + Why;
        return null;

        bool Meets(string folder) => folder == "/" || (briefs + "/").StartsWith(folder + "/", StringComparison.Ordinal) || folder.StartsWith(briefs + "/", StringComparison.Ordinal);

        // By its name and by where that leads.
        bool Leads(string added) => HostPath.NormalizePosix(added.StartsWith('/') ? added : added == "~" || added.StartsWith("~/", StringComparison.Ordinal) ? home + added[1..] : In(ask.Folder, added)) is { } full
            && (Meets(full) || side.Look(full).Resolved is { } real && Meets(real));
    }

    // ---- Codex ----

    /// <summary>
    /// Why a sub-agent may not write in <paramref name="folder"/>: SicTerm's own is in it, or it is in SicTerm's own and no worktree there; null when it may.
    /// A denied folder is one only by its path. Whoever may write around it can rename a folder on the way there, and the next command's sandbox then
    /// denies a path that is gone, with the briefs open under another.
    /// </summary>
    private static string? MeetsState(string folder, string state)
    {
        if ((state + "/").StartsWith(In(folder, ""), StringComparison.Ordinal)) return "The folder " + folder + " holds SicTerm's own, " + state + ", and a Codex sub-agent that can write around it could reach the briefs of the others.";
        return folder.StartsWith(state + "/", StringComparison.Ordinal) && !folder.StartsWith(state + "/" + HostWork.WorktreesFolder + "/", StringComparison.Ordinal)
            ? "The folder " + folder + " is SicTerm's own, and a Codex sub-agent that can write there could change what SicTerm keeps for the others." : null;
    }

    /// <summary>Why Codex's sandbox does not hold for this pane's briefs; null when the trial showed that it does.</summary>
    private static async Task<string?> TryCodexAsync(SandboxAsk ask, string home, string briefs, IHostSide side, CancellationToken cancellationToken)
    {
        static string New() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var (own, other, mark, trial, beside) = (New(), New(), New(), "trial-" + New()[..12] + ".md", New());
        using var root = side.OpenState(HostWork.BriefsFolder, create: true);
        using var links = side.OpenState(HostWork.TasksFolder, create: true);
        var kept = root.List().Any(entry => entry.Name == ask.Pane);
        var written = "written-" + mark[..12] + ".md";
        try
        {
            LinuxTaskFiles.Write(root, new(ask.Pane, trial, own, Linked: true), links);
            LinuxTaskFiles.Write(root, new(beside, trial, other, Linked: true), links);
            var state = HostWork.StateOf(home);
            // The own brief as the sub-agent is told of it; the other's by its link and by its own path.
            string At(string pane, string name, bool linked = false) => state + "/" + LinuxTaskFiles.PathOf(pane, name, linked);
            // Where the mode itself lets nothing be written: in the folder for one that only reads, and among SicTerm's links for the other. That also shows
            // whether anything else, as a folder for temporary files or the user's own settings, lets it write around SicTerm's folder.
            var outside = ask.Mode == CodexConfinement.ReadOnly ? In(ask.Folder, ".sicterm-trial-" + mark[..12]) : state + "/" + HostWork.TasksFolder + "/trial-" + mark[..12];
            var variables = new Dictionary<string, string?> { ["CODEX_HOME"] = ask.History == LinuxAgentProbe.HistoryHome("codex", home, new Dictionary<string, string>()) ? null : ask.History };
            // Without a profile named to it, codex sandbox takes the one its configuration would run a session under: the start's options over the user's own.
            var (output, problem) = await side.RunAgentAsync(ask.Folder, variables, ask.Executable,
                ["sandbox", .. ask.Options ?? [], .. CodexConfinement.Options(ask.Mode!, briefs, ask.Pane), "--", "/bin/sh", "-c", Script, "sic", At(ask.Pane, trial, linked: true), At(beside, trial), At(beside, trial, linked: true), At(ask.Pane, written), briefs + "/" + written, mark, outside], Limit, cancellationToken).ConfigureAwait(false);
            if (output is null) return "Codex's sandbox could not be tried: it " + problem;
            var failed = Failed(Encoding.UTF8.GetString(output).Split("\n" + mark + "\n"));
            // A repository's settings are left out until the user trusts it, which they can do as the agent starts: they count whatever the trial showed.
            var user = ask.History + "/config.toml";
            var why = Project(ask.Folder, side).Select(folder => In(folder, ".codex/config.toml")).Where(path => path != user)
                .Select(path => side.ReadText(path) is { } text ? CodexConfinement.NamesSandboxMode(text) ? Older(path) : null : IsThere(path, side) ? path + " could not be read whole, and may set sandbox_mode." : null)
                .FirstOrDefault(problem => problem is not null);
            // The user's own are part of the trial, and only say why it failed.
            if (why is null && failed is not null && new[] { user, "/etc/codex/config.toml" }.FirstOrDefault(path => CodexConfinement.SetsSandboxMode(side.ReadText(path))) is { } file) why = Older(file);
            return why is null ? failed : failed is null ? why : failed + " " + why;

            static string Older(string path) => "sandbox_mode in " + path + " makes Codex use its older sandbox settings, which cannot keep other sub-agents' briefs from this one.";

            string? Failed(string[] parts)
            {
                if (parts.Length == 3 && parts[2].Trim() == "written " + mark) return "Codex's sandbox lets the sub-agent write where " + ask.Mode + " does not.";
                if (parts.Length != 3 || parts[2].Trim() != mark) return "Codex's sandbox did not start. It needs bubblewrap (bwrap) and user namespaces.";
                if (!parts[0].Contains(own, StringComparison.Ordinal)) return "Codex's sandbox does not let the sub-agent read its brief.";
                if (string.Concat(parts).Contains(other, StringComparison.Ordinal)) return "Codex's sandbox does not keep other sub-agents' briefs from this one.";
                // Looked for from here, whatever the sandbox may have had in their place.
                if (LinuxTaskFiles.Has(root, ask.Pane, written)) return "Codex's sandbox lets the sub-agent write among its briefs.";
                return root.List().Any(entry => entry.Name == written) ? "Codex's sandbox lets the sub-agent write in the folder of every sub-agent's briefs." : null;
            }
        }
        finally
        {
            LinuxTaskFiles.Drop(root, links, beside);
            // The pane's own folder goes too when this trial made it: a start that goes on makes it again with the brief.
            if (!kept) LinuxTaskFiles.Drop(root, links, ask.Pane);
            root.Remove(written);
        }
    }
}
