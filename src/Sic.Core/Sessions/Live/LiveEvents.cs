using Sic.Core.Sessions.Runtime;

namespace Sic.Core.Sessions.Live;

/// <summary>How a turn ended, by the agent's own record of it. It says nothing of whether what the turn ran succeeded.</summary>
public enum TurnOutcome
{
    /// <summary>The agent ended the turn itself.</summary>
    Completed,
    /// <summary>The agent reports the turn as cancelled.</summary>
    Cancelled,
    /// <summary>The turn was cut off before its end: by the user, or at a limit on its length.</summary>
    Interrupted,
    /// <summary>The turn ended on an error or a refusal.</summary>
    Failed,
    /// <summary>The turn is over, and nothing says how.</summary>
    Unknown
}

public enum BlockKind { UserText, AssistantText, Thinking, ToolCall, ToolResult, Activity, Notice }

/// <summary>What a <see cref="BlockChanged"/> does to its block's text.</summary>
public enum BlockChange
{
    /// <summary>The block begins, with its first text if it has any.</summary>
    Start,
    /// <summary>The text is added at the end.</summary>
    Append,
    /// <summary>The text takes the place of all there was; null leaves it, for a change to the block's other fields alone.</summary>
    Replace,
    /// <summary>The block is done. A text given is the whole of it, in place of what there was; null leaves it.</summary>
    Finish
}

public enum ApprovalState
{
    Pending,
    Accepted,
    Rejected,
    /// <summary>The request can no longer be answered, and nothing says that it was accepted or rejected.</summary>
    Expired
}

public enum UsageScope { Turn, ContextWindow, AccountPlan }

/// <summary>
/// One thing that happened in an agent's session. A source numbers its events from 1, in order, over one read; <see cref="LiveSessionFeed"/>
/// numbers them again as it takes them, and those are the numbers a subscriber sees. <see cref="TurnId"/>: the turn it is of, when known.
/// <see cref="At"/>: when the agent says it happened, when it does.
/// </summary>
public sealed record LiveEvent(SessionStamp Session, long Sequence, string? TurnId, DateTimeOffset? At, LivePayload Payload);

/// <summary>What a <see cref="LiveEvent"/> says. Immutable.</summary>
public abstract record LivePayload
{
    private protected LivePayload() { }
}

/// <summary>A turn began. Said again of the same turn, it only gives the model, once that is known.</summary>
public sealed record TurnStarted(string? Model) : LivePayload;

/// <summary>
/// A block of the conversation changed. <paramref name="BlockId"/> is unique in the session. <paramref name="CallId"/> links a tool's call and its
/// result. <paramref name="IsError"/>: whether a tool failed, by the agent's own record; null when that says nothing.
/// </summary>
public sealed record BlockChanged(string BlockId, BlockKind Kind, BlockChange Change, string? Text, string? ToolName = null, string? CallId = null,
    bool? IsError = null) : LivePayload;

/// <summary>
/// A request for the user's approval was made or settled. <paramref name="RequestId"/> is the id the request came with, for a JSON-RPC request
/// as it stands in the JSON (a text in its quotes), so it can be answered under the same one. <paramref name="Actionable"/>: whether an answer is still taken.
/// </summary>
public sealed record ApprovalChanged(string RequestId, ApprovalState State, string? CallId, string? Summary, bool Actionable) : LivePayload;

/// <summary>
/// A turn ended. How it ended and whether an approval was rejected in it are two facts, neither taken from the other: after a rejection
/// Antigravity still ends the turn itself, while OpenCode and Grok report it cancelled.
/// </summary>
public sealed record TurnEnded(TurnOutcome Outcome, string? ProviderReason, bool ApprovalRejected) : LivePayload;

/// <summary>
/// What was used. With <paramref name="IsDelta"/> the token counts are added to those there; otherwise each one given takes their place.
/// A null says nothing. <paramref name="Input"/> includes what was read from a cache.
/// </summary>
public sealed record UsageChanged(UsageScope Scope, bool IsDelta, long? Input, long? Output, long? ContextUsed, long? ContextLimit,
    double? RemainingPercent, DateTimeOffset? ResetsAt) : LivePayload;

/// <summary>What the source held is no longer what was read of it: everything shown is void, and what follows is read anew.</summary>
public sealed record SourceReset(string Reason) : LivePayload;

/// <summary>The source cannot be read for now. What was shown stands, and the session is neither empty nor over. Any later event ends this.</summary>
public sealed record SourceUnavailable(string Reason) : LivePayload;

/// <summary>An agent's session as it goes on.</summary>
public interface ILiveEventSource : IAsyncDisposable
{
    /// <summary>
    /// What the session holds now, bounded, and then each change as it comes, until the source ends. One read at a time. It ends without an
    /// exception once <paramref name="stop"/> is cancelled, and a read after that goes on with the event after the last one given: none is lost
    /// or given twice.
    /// </summary>
    IAsyncEnumerable<LiveEvent> ReadAsync(CancellationToken stop);
}

/// <summary>What an agent's session held before what a live read began with, a page at a time from the newest.</summary>
public interface ILiveHistorySource
{
    Task<LivePage> ReadPageAsync(LivePageRequest request, CancellationToken stop);
}

/// <summary>A page to read: the newest when <paramref name="Cursor"/> is null, otherwise the one before the page that gave it.</summary>
public sealed record LivePageRequest(string? Cursor, int MaxEvents, int MaxBytes);

/// <summary>A page of a session's history, oldest event first, with where the page before it ends.</summary>
public sealed record LivePage(IReadOnlyList<LiveEvent> Events, string? OlderCursor, bool HasOlder);
