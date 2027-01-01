using System.Text.Json;
using System.Text.Json.Serialization;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>A pane's conversation, by all that tells it from another: the tool, its history folder and host, and its id there.</summary>
/// <param name="SessionId">Null while the agent has not named one.</param>
public sealed record SavedConversation(string Tool, string? SessionId, string HistoryDirectory,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HostTarget? Host = null)
{
    [JsonIgnore] public HostTarget RunsOn => Host ?? HostTarget.Local;

    /// <summary>The conversation of <paramref name="pane"/>, whose agent starts <paramref name="tool"/>.</summary>
    /// <param name="sessionId">Its id as far as it is known. One that was only guessed is to be given as null; one the tool does not take is saved as none.</param>
    public static SavedConversation Of(SavedPane pane, string tool, string? sessionId) =>
        new(tool, sessionId is not null && AgentLaunchBuilder.IsExactSessionId(tool, sessionId) ? sessionId : null, pane.HistoryDirectory, pane.Host);

    /// <summary>Whether the two are one conversation. One without an id is the same as none.</summary>
    public bool Is(SavedConversation other) => SessionId is not null && SessionId == other.SessionId && Tool == other.Tool && RunsOn == other.RunsOn && SavedTeam.SameFolder(Host, HistoryDirectory, other.HistoryDirectory);

    /// <summary>
    /// For a lead's: <paramref name="session"/>, which its carrier told of, in place of the one its pane is linked to. The link may stay where the pane was started while the user goes on to
    /// another conversation. What the carrier has not told is not known, so none is named then. As it is for a lead with none, or with one that nothing tells of any
    /// (<see cref="IWakeCarrier.TellsConversation"/>).
    /// </summary>
    /// <param name="ofLaunch">Whether it is asked of what this launch of the lead started. Of anything from before, the link says nothing: the pane may have been started again in another.</param>
    public SavedConversation Told(IWakeCarrier? lead, string? session, bool ofLaunch = true) => ofLaunch && (lead is null || session is null && !lead.TellsConversation) ? this
        : this with { SessionId = session is not null && AgentLaunchBuilder.IsExactSessionId(Tool, session) ? session : null };

    internal string? Problem() => !SavedTeam.Tools.Contains(Tool) ? "an agent in it is not one SicTerm knows"
        : RunsOn.Kind == HostKind.Ssh ? "an agent in it is on a host that has no sub-agents"
        : !SavedTeam.IsFullPath(Host, HistoryDirectory) ? "a history folder in it is not a full path"
        : SessionId is not null && !AgentLaunchBuilder.IsExactSessionId(Tool, SessionId) ? "a conversation in it has no usable id"
        : null;
}

/// <summary>One of the lead's requests to a sub-agent, as it is saved: where it stands and where it is found in the transcript, and nothing of what was said.</summary>
/// <param name="Number">Its number among the sub-agent's turns (<see cref="TeamIds.Turn"/>).</param>
/// <param name="Marker">What the request carries (<see cref="TurnExpectation.Marker"/>).</param>
/// <param name="Baseline">Where the transcript stood before it (<see cref="TurnExpectation.Baseline"/>).</param>
/// <param name="Stamp">When that transcript was made (<see cref="TurnExpectation.Stamp"/>).</param>
/// <param name="Collected">Whether the lead has read its reply.</param>
/// <param name="ReplyEnd">Where the transcript stood with its reply in it: what is written after that is later work. Null when there is no reply, or that place is not known.</param>
/// <param name="Takeover">What the user did to it before handing it back, <see cref="TurnTakeover.Assisted"/> or <see cref="TurnTakeover.Redirected"/>.</param>
/// <param name="Quota">The limit it stopped at, of one that did.</param>
/// <param name="Error">The kind of error it failed on, of one that did (<see cref="QuotaSignals.ClaudeErrors"/>).</param>
/// <param name="Interrupted">Why it was interrupted, of one that was (<see cref="TurnRecord.EndedBy"/>).</param>
/// <param name="ReplyMark">What a redirected reply is known again by (<see cref="MarkOf"/>): it follows the user's own requests, so its place alone could be another reply's.</param>
public sealed record SavedTurn(int Number, TurnStatus Status, string Marker, DateTimeOffset StartedAt, long Baseline = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Stamp = null, bool Collected = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EndedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SavedPosition? ReplyEnd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Takeover = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SavedQuota? Quota = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Interrupted = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReplyMark = null)
{
    /// <summary>A short digest of <paramref name="reply"/> to the request <paramref name="marker"/>. None of its words can be read from it.</summary>
    internal static string MarkOf(string marker, string reply) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(marker + "\n" + reply.Trim())).AsSpan(0, 8));

    /// <summary>The <see cref="Interrupted"/> of a turn the user holds.</summary>
    public const string TakenOver = "taken_over";

    /// <summary>
    /// What is saved of <paramref name="turn"/>, without a word of its reply or of the user's. Null for one that is no request of the lead's
    /// that could be found again: work the sub-agent began by itself, or a turn without a marker.
    /// </summary>
    public static SavedTurn? Of(TurnRecord turn, bool collected)
    {
        if (turn.Self || turn.Status == TurnStatus.Void || turn.Expect is not { } expect || !SavedTeam.IsMarker(expect.Marker) || !TeamIds.TryParseTurn(turn.Id, out var number)) return null;
        return new(number, turn.Status, expect.Marker, turn.StartedAt, expect.Baseline, expect.Stamp, collected, turn.EndedAt,
            // One before the request it answers is of a transcript that was cut since: no place in it says anything.
            turn is { Status: TurnStatus.Done, ReplyEnd: { Position: { } at, Stamp: var stamp } } && at >= (stamp == expect.Stamp ? expect.Baseline : 0) ? new(at, stamp) : null,
            turn.Takeover,
            turn.Status != TurnStatus.Quota ? null : turn.Quota?.Sanitized() is { } stop ? new(stop.Source, stop.Pool, stop.ResetsAt) : null,
            turn.Status == TurnStatus.Error ? QuotaSignals.ClaudeError(turn.Error) ?? "unknown" : null,
            turn.Status != TurnStatus.Interrupted ? null : IsReason(turn.EndedBy) ? turn.EndedBy : WaitAnswer.NoReply,
            turn is { Status: TurnStatus.Done, Takeover: TurnTakeover.Redirected, Reply: { } reply } ? MarkOf(expect.Marker, reply) : null);
    }

    /// <summary>Whether no end of it was saved: it was under way, or the user held it, as SicTerm closed or the sub-agent's process ended.</summary>
    internal bool IsOpen => Status is TurnStatus.Working or TurnStatus.Blocked or TurnStatus.Exited || Interrupted == TakenOver;

    /// <summary>
    /// The turn as it goes on after its sub-agent is joined again. It is done with its own reply alone; one that was open and is not shown to have
    /// ended was interrupted, and one whose reply is not found again has none. So was one that waited on the user, or whose agent's process ended first,
    /// whatever is found: what became of it after that was not its lead's any more. Any other end stays as it was saved.
    /// </summary>
    /// <param name="found">What the transcript says of it.</param>
    /// <param name="evidence">What ends this agent's turns (<see cref="TurnRecord.EndedBy"/>).</param>
    internal TurnRecord Restored(FoundTurn? found, string evidence, DateTimeOffset now)
    {
        var turn = new TurnRecord(TeamIds.Turn(Number), Status, StartedAt, EndedAt ?? now) { Expect = new(Marker, Baseline, Stamp), Takeover = Takeover, Restored = true };
        if (Status != TurnStatus.Done && !IsOpen)
            return turn with { Quota = Quota?.Stop, Error = Error, EndedBy = Status switch { TurnStatus.Quota => "quota_" + Quota!.Stop.SourceWord, TurnStatus.Error => "stop_failure", _ => Interrupted } };
        if (Status is TurnStatus.Blocked or TurnStatus.Exited) found = null;
        if (found?.Reply is { } reply)
            return turn with
            {
                Status = TurnStatus.Done, Reply = reply, Model = found.Model, EndedBy = evidence, ReplyEnd = found.End is { } end ? new(end.At, end.Stamp) : null,
                Takeover = Interrupted == TakenOver ? TurnTakeover.Assisted : Takeover
            };
        return turn with
        {
            Status = TurnStatus.Interrupted, Takeover = null,
            EndedBy = Status == TurnStatus.Done ? WaitAnswer.ReplyUnavailable : found?.Ended == true ? WaitAnswer.NoReply : Status == TurnStatus.Exited ? WaitAnswer.SessionEnded : WaitAnswer.SicTermRestarted
        };
    }

    /// <summary>A request that is about to be sent, as its turn will be saved.</summary>
    public static SavedTurn Sending(int number, TurnExpectation expect, DateTimeOffset now) => new(number, TurnStatus.Working, expect.Marker, now, expect.Baseline, expect.Stamp);

    private static bool IsReason(string? word) => word == TakenOver || WaitAnswer.IsInterruptKind(word);

    /// <summary>Whether what it says of its end is of the closed words, and goes with its status.</summary>
    internal bool IsWhole => Status != TurnStatus.Void
        && (Status == TurnStatus.Quota) == Quota is not null && (Quota?.Pool is not { } pool || QuotaPools.Valid(pool) is not null)
        && (Status == TurnStatus.Error) == Error is not null && (Error is null || QuotaSignals.ClaudeError(Error) is not null)
        && (Status == TurnStatus.Interrupted) == Interrupted is not null && (Interrupted is null || IsReason(Interrupted))
        && (Takeover is null || Takeover is TurnTakeover.Assisted or TurnTakeover.Redirected && Status is not (TurnStatus.Working or TurnStatus.Blocked))
        && (ReplyMark is null || Status == TurnStatus.Done && ReplyMark.Length == 16 && ReplyMark.All(char.IsAsciiHexDigitLower))
        && (ReplyEnd is null || Status == TurnStatus.Done && ReplyEnd.At >= (ReplyEnd.Stamp == Stamp ? Baseline : 0));
}

/// <summary>A place in a transcript, as <see cref="TurnExpectation"/> counts it.</summary>
/// <param name="Stamp">When that transcript was made; a place in another says nothing of it.</param>
public sealed record SavedPosition(long At, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Stamp = null);

/// <summary>A stop at a usage limit (<see cref="QuotaStop"/>), as it is saved.</summary>
public sealed record SavedQuota(QuotaSource Source, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Pool = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ResetsAt = null)
{
    [JsonIgnore] public QuotaStop Stop => new(Source, Pool, ResetsAt);
}

/// <summary>Where the worktree made for a sub-agent is: enough to show it, and not to remove it.</summary>
/// <param name="Repository">The name of the repository's folder, for the window's words (<see cref="SeparateCopies"/>): a copy on another host is not read for it.</param>
/// <param name="SourceRoot">The repository's top folder as its host writes it, for the workspace the sub-agent is shown in (<see cref="SeparateCopies.ShownFolder"/>) and nothing else; null in a record from before it was saved.</param>
/// <param name="BaseCommit">The commit it was made from; null in a record from before it was saved. Nothing is removed by it.</param>
/// <param name="RecordId">The worktree's own record (<see cref="WorktreeRecord.Id"/>), which outlives the pane's; null where it has none.</param>
public sealed record SavedWorktree(string Path, string Branch, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(SavedWorktree.LabelConverter))] string? Repository = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(SavedWorktree.LabelConverter))] string? SourceRoot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(SavedWorktree.LabelConverter))] string? BaseCommit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(SavedWorktree.LabelConverter))] string? RecordId = null)
{
    /// <summary>A label nothing goes by: one that is no text is none, and the record it is in is read as ever.</summary>
    internal sealed class LabelConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String) { reader.Skip(); return null; }
            // Text whose escapes are half a character.
            try { return reader.GetString(); }
            catch (InvalidOperationException) { return null; }
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }

    public static SavedWorktree? Of(TeamWorktree? made) => made is null ? null : new(made.WorktreePath, made.Branch, SeparateCopies.RepositoryOf(made), made.RepoRoot, made.BaseCommit, made.RecordId);
}

/// <summary>When a session that began again ran, its first request not in it (<see cref="ChildLink.BeganAgain"/>).</summary>
/// <param name="Until">When its process ended; null while it runs, and when that was not seen.</param>
public sealed record SavedSpan(DateTimeOffset From, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? Until = null);

/// <summary>
/// What is saved of a sub-agent with its pane (<see cref="SavedPane.Team"/>): whose it is, what it was started with, and which of its lead's
/// requests are open. A pane without one is an ordinary pane. It holds no token, no task, reply or other text of a conversation, no option
/// whose value could be anything (<see cref="SavedOption"/>), and of the folder of its briefs the random name alone.
/// </summary>
/// <param name="PaneId">The pane it was saved with. A record found on another pane is not that pane's.</param>
/// <param name="LeadPaneId">The pane of its lead.</param>
/// <param name="Lead">The lead's conversation.</param>
/// <param name="Child">The sub-agent's conversation.</param>
/// <param name="WorkingDirectory">The folder it was started in, as its host writes it.</param>
/// <param name="ResolvedDirectory">Where that folder led then, every link followed (<see cref="IHostRuntime.Resolve"/>): a resume starts nothing once it leads elsewhere.</param>
/// <param name="Role">What the lead calls it.</param>
/// <param name="Start">What it was started with.</param>
/// <param name="Nonce">What its first request carries.</param>
/// <param name="Control">Who drives it.</param>
/// <param name="LastTurn">The number of its last turn, its own among them, so none is given twice.</param>
/// <param name="BriefFolder">The name of its folder of briefs on this PC (<see cref="TaskFiles.ChildFolder"/>); null for one on another host, whose folder goes by the pane.</param>
/// <param name="Worktree">The worktree made for it.</param>
/// <param name="Turns">The lead's last request and every one whose reply it has not read, by their numbers.</param>
/// <param name="Again">For one whose session began again, when that one ran.</param>
/// <param name="FormerPaneId">For one opened in another pane and not joined there yet, the pane its lead's tasks name (<see cref="LeadTaskList.Moved"/>).</param>
public sealed record SavedTeam(int Version, string PaneId, string LeadPaneId, SavedConversation Lead, SavedConversation Child, string WorkingDirectory, string ResolvedDirectory, string Role,
    SavedStart Start, string Nonce, DateTimeOffset StartedAt, ChildControl Control, int LastTurn,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BriefFolder = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SavedWorktree? Worktree = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SavedTurn>? Turns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SavedSpan? Again = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FormerPaneId = null)
{
    public const int CurrentVersion = 1;

    internal static readonly string[] Tools = ["agy", "claude", "codex", "grok", "opencode"];

    /// <summary>
    /// Why the record cannot be gone by; null when it can. Its pane is then neither resumed nor joined to a lead: what it was limited to is not
    /// known. It is written back as it was read, so it does not become an ordinary pane by being saved again.
    /// </summary>
    [JsonIgnore] public string? Problem { get; private init; }

    private JsonElement? Raw { get; init; }

    /// <summary>The record of a sub-agent about to be started in <paramref name="pane"/>, its first request already in it.</summary>
    /// <param name="leadsTo">Where the pane's folder leads.</param>
    /// <param name="nonce">What the first request will carry.</param>
    /// <param name="briefFolder">Its folder of briefs on this PC (<see cref="TaskFiles.NewChildFolder"/>); null for one on another host.</param>
    /// <exception cref="TeamRefusal">The agent and the profile cannot be put together.</exception>
    public static SavedTeam AtStart(SavedPane pane, string leadPaneId, SavedConversation lead, AgentDefinition agent, TeamProfile profile, SpawnEffort? effort, string leadsTo, string nonce,
        DateTimeOffset now, string? briefFolder = null, TeamWorktree? worktree = null) =>
        new(CurrentVersion, pane.Id, leadPaneId, lead, SavedConversation.Of(pane, agent.ToolId, pane.SessionId), pane.WorkingDirectory, leadsTo, pane.Title, SavedStart.Of(agent, profile, effort), nonce, now,
            ChildControl.Lead, 1, briefFolder is null ? null : Path.GetFileName(briefFolder), SavedWorktree.Of(worktree), [SavedTurn.Sending(1, new(nonce), now)]);

    /// <summary>
    /// The record as things stand now; this one when it says the same. A conversation it names stays the one it names: either pane may go on to another, which
    /// is not the one the sub-agent was asked in, nor the one its requests are in. One that was not known is taken once it is.
    /// </summary>
    /// <param name="lead">The lead's conversation; null while its pane is gone.</param>
    /// <param name="child">The sub-agent's.</param>
    /// <param name="sending">A request about to be sent, which <paramref name="turns"/> does not have yet.</param>
    public SavedTeam Now(SavedConversation? lead, SavedConversation child, ChildTurns turns, SavedTurn? sending = null)
    {
        if (Problem is not null) return this;
        var (control, last, requests) = turns.ToSave();
        if (sending is not null && sending.Number > last) (last, requests) = (sending.Number, [.. requests.Where(turn => !turn.Collected), sending]);
        var now = this with { Lead = Lead.SessionId is null && lead is not null ? lead : Lead, Child = Child.SessionId is null ? child : Child, Control = control, LastTurn = last };
        return now == this && requests.SequenceEqual(Turns ?? []) ? this : now with { Turns = requests };
    }

    /// <summary>
    /// The record of a sub-agent whose lead is gone, once a request that was about to be sent to it was not sent after all: as its turns stand,
    /// without that request. Nothing else of it follows any more.
    /// </summary>
    public SavedTeam NotSent(ChildTurns turns) => Now(lead: null, Child, turns);

    /// <summary>
    /// The record once the sub-agent's process is over, its pane closed or about to start it again: a request that was open then was interrupted, one the
    /// user had taken over as well, whatever the transcript says of it.
    /// </summary>
    public SavedTeam Ended() => Turns is { } turns && turns.Any(turn => turn is { IsOpen: true, Status: not TurnStatus.Exited })
        ? this with { Turns = [.. turns.Select(turn => turn.IsOpen ? turn with { Status = TurnStatus.Exited, Interrupted = null } : turn)] } : this;

    /// <summary>The record once the lead has read the reply to the request <paramref name="marker"/>, its answer written out only after the sub-agent was let go of (<see cref="WaitReceipts"/>).</summary>
    public SavedTeam Read(string marker) => Problem is null && Turns?.Any(turn => turn.Marker == marker && !turn.Collected) == true
        ? this with { Turns = [.. Turns.Select(turn => turn.Marker == marker ? turn with { Collected = true } : turn)] } : this;

    /// <summary>The record once the session that began again is over.</summary>
    public SavedTeam AgainUntil(DateTimeOffset at) => Again is { Until: null } again ? this with { Again = again with { Until = at } } : this;

    /// <summary>The record with <paramref name="session"/> as the sub-agent's conversation, when it names none yet; this one otherwise.</summary>
    public SavedTeam Naming(string session) => Problem is null && Child.SessionId is null ? this with { Child = Child with { SessionId = session } } : this;

    /// <summary>
    /// The record with <paramref name="lead"/> as the conversation the sub-agent is of, which the user has take over from the one that is named (<see cref="LeadContinuation"/>). Its limits, its turns and
    /// who has it stay as they are, and it is joined again under that conversation alone. Nothing else changes a conversation that is named already (<see cref="Now"/>).
    /// </summary>
    public SavedTeam HandedTo(SavedConversation lead) => Problem is null ? this with { Lead = lead } : this;

    /// <summary>
    /// Whether a save of the records was on disk within <paramref name="limit"/>. Nothing that goes by a record, a sub-agent's start or a request to
    /// it, is done before it is: a SicTerm that ended then would leave a conversation whose limits nobody knows.
    /// </summary>
    /// <param name="save">The save, false when it could not be written.</param>
    public static async Task<bool> OnDiskAsync(Task<bool> save, TimeSpan limit, CancellationToken cancellationToken = default)
    {
        try { return await save.WaitAsync(limit, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { return false; }
    }

    /// <summary>The same for a sub-agent's start, which does not go on without it.</summary>
    /// <exception cref="TeamRefusal">The record is not on disk.</exception>
    public static async Task RequireOnDiskAsync(Task<bool> save, TimeSpan limit, CancellationToken cancellationToken = default)
    {
        if (!await OnDiskAsync(save, limit, cancellationToken).ConfigureAwait(false))
            throw new TeamRefusal(TeamRefusal.Unavailable, "The sub-agent's limits could not be saved, so it was not started.");
    }

    /// <summary>
    /// <paramref name="next"/>, the new state of a pane that is <paramref name="current"/> now, with the record as it is now. A state made from an
    /// older one brings back neither what the record said then nor a record the pane has lost; it can only take the record away. The lead's tasks and
    /// the rules last given are always as they are now: only the pane's own notes change them (SessionPane.KeepNotes). A consultation's record goes the team record's way.
    /// </summary>
    public static SavedPane Kept(SavedPane current, SavedPane next) =>
        next with { Team = next.Team is null ? null : current.Team, Consult = next.Consult is null ? null : current.Consult, Tasks = current.Tasks, Rules = current.Rules };

    /// <summary>
    /// <see cref="Problem"/>, the same of a record made since the layout was read, and what only shows beside the pane: a record of another
    /// pane, a pane id that two panes have, or a consultation's record on the same pane.
    /// </summary>
    /// <param name="layout">All that is open, every workspace of it, the pane among it.</param>
    public static string? ProblemOf(SavedPane pane, WorkspaceLayout layout)
    {
        if (pane.Team is not { } team) return null;
        // SicTerm makes no such pane. The sub-agent's limits could be wider than those a second opinion's pane says it has.
        if (pane.Consult is not null) return "The pane is saved as a sub-agent's and as a second opinion's, so which limits it has is not certain.";
        if ((team.Problem ?? (team.Check() is { } wrong ? Damaged(wrong) : null)) is { } problem) return problem;
        if (team.PaneId != pane.Id) return Damaged("it is another pane's");
        // The current workspace's tabs are in a layout twice, so they are not counted from its own list.
        return Workspaces.Read(layout).Workspaces.SelectMany(workspace => workspace.Tabs).SelectMany(tab => tab?.Panes ?? []).Count(other => other?.Id == pane.Id) switch
        {
            0 => "The pane is not in the saved layout.",
            1 => null,
            _ => Damaged("another pane has the same id")
        };
    }

    private static string Damaged(string what) => "The saved team record is damaged: " + what + ".";

    /// <summary>What is wrong with the record by itself; null when nothing is.</summary>
    private string? Check()
    {
        if (!IsPaneId(PaneId) || !IsPaneId(LeadPaneId) || FormerPaneId is not null && !IsPaneId(FormerPaneId)) return "a pane in it has no usable id";
        if (PaneId == LeadPaneId) return "it names the pane as its own lead";
        if ((Lead.Problem() ?? Child.Problem()) is { } conversation) return conversation;
        if (!AgentAdapters.Of(Lead.Tool).CanLead) return "its lead's agent cannot lead";
        if (!TeamPolicy.Reaches(Lead.RunsOn, Child.RunsOn)) return "its lead cannot direct a sub-agent on its host";
        if (!Child.RunsOn.IsLocal && !TeamProfiles.HostTools.Contains(Child.Tool)) return "its agent cannot be a sub-agent on its host";
        if (!IsFullPath(Child.Host, WorkingDirectory) || !IsFullPath(Child.Host, ResolvedDirectory)) return "its folder is not a full path";
        if (Role.Any(char.IsControl)) return "its name cannot be read";
        if (Start.Problem(Child.Tool) is { } start) return start;
        if (!IsMarker(Nonce)) return "its first request has no usable marker";
        if (BriefFolder is not null && !TaskFiles.IsChildFolderName(BriefFolder)) return "its folder of briefs has no usable name";
        if (Worktree is { } worktree && (!TeamWorktrees.IsSafeBranchName(worktree.Branch) || !IsFullPath(Child.Host, worktree.Path))) return "its worktree cannot be read";
        if (LastTurn < 0) return "its turns are not numbered";
        var last = 0;
        var markers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in Turns ?? [])
        {
            if (turn is null || turn.Number <= last || turn.Number > LastTurn) return "its turns are not numbered in order";
            if (!IsMarker(turn.Marker) || !markers.Add(turn.Marker) || turn.Baseline < 0) return "a turn in it cannot be told from another";
            if (!turn.IsWhole) return "the end of a turn in it cannot be read";
            last = turn.Number;
        }
        return null;
    }

    private static bool IsPaneId(string id) => TeamIds.TryParsePane(id, HostTarget.Local, out _, out var parsed) && parsed == id;

    internal static bool IsMarker(string text) => text.Length == 6 && text.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c));

    internal static bool IsFullPath(HostTarget? host, string path) => host is null or { IsLocal: true }
        ? !HostPath.NamesHost(path) && Path.IsPathFullyQualified(path) && !path.Any(char.IsControl) : HostPath.NormalizePosix(path) is not null;

    internal static bool SameFolder(HostTarget? host, string one, string other) => HostPath.TryCreate(host, one, out var first) && HostPath.TryCreate(host, other, out var second) && first == second;

    /// <summary>
    /// The record in the layout's file. One that cannot be read becomes a record that says so, for its own pane: the rest of the file is read as ever.
    /// </summary>
    public sealed class Converter : JsonConverter<SavedTeam>
    {
        /// <summary>A null in the file is a record that was lost, and is read as one. A pane that has none has no such property.</summary>
        public override bool HandleNull => true;

        private static readonly JsonSerializerOptions Options = new()
        {
            PropertyNameCaseInsensitive = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
        };

        public override SavedTeam Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var saved = document.RootElement;
            try
            {
                if (saved.ValueKind == JsonValueKind.Object && saved.EnumerateObject().FirstOrDefault(item => item.Name.Equals(nameof(Version), StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.Number } number
                    && number.TryGetInt32(out var version) && version != CurrentVersion)
                    return Unread(saved, version > CurrentVersion ? "The team record was saved by a later version of SicTerm." : Damaged("it has no version"));
                if (saved.Deserialize<SavedTeam>(Options) is not { } team) return Unread(saved, Damaged("it is empty"));
                return team.Check() is { } wrong ? Unread(saved, Damaged(wrong)) : team;
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                return Unread(saved, Damaged("it cannot be read"));
            }
        }

        public override void Write(Utf8JsonWriter writer, SavedTeam value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue();
            else if (value.Raw is { } raw) raw.WriteTo(writer);
            else JsonSerializer.Serialize(writer, value, Options);
        }

        private static SavedTeam Unread(JsonElement saved, string problem)
        {
            var nothing = new SavedConversation("", null, "");
            return new(0, "", "", nothing, nothing, "", "", "", new("", "", "", [], [], ""), "", default, default, 0) { Problem = problem, Raw = saved.Clone() };
        }
    }
}
