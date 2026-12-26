using System.Text.Json.Serialization;

namespace Sic.Core.Sessions;

/// <summary>
/// One saved agent conversation as the catalog knows it. <see cref="TextIndexed"/> is false when only identity, folder,
/// timing and a bounded first-message excerpt were imported (see docs/decisions/large-transcripts.md); such a
/// conversation still previews and resumes exactly, but its message text is not searchable. <see cref="TitleFromPrompt"/> is
/// true when <see cref="Title"/> is taken from the first request (no title of the agent's own, or one that only repeats the
/// request's start), false when the agent gave it: a pane goes by an agent's title over its live terminal title, and by its
/// live terminal title over one made from the request (MainWindow.AutoTitles.cs). A record stored before the flag reads false.
/// <see cref="WorkingDirectory"/> and <see cref="HistoryDirectory"/> of a conversation held on another host are kept as keys that name it
/// (<see cref="Hosts.HostPath.Key"/>), since a record stands apart from its agent's settings; on this PC they are plain paths, as always.
/// </summary>
public sealed record Conversation(string AgentId, string SessionId, string Title, string? WorkingDirectory,
    DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, string SourcePath, string HistoryDirectory, string Body,
    bool TextIndexed = true, string? TextNote = null, bool TitleFromPrompt = false)
{
    public string Key => AgentId + ":" + SessionId;

    /// <summary>
    /// When a complete scan of the agent's history first found the conversation gone (<see cref="ConversationCatalog.ApplyScan(string, string, HistoryScan, DateTimeOffset?, Func{string, bool}?)"/>);
    /// null while the agent holds it. Only a pinned conversation is kept so (an unpinned one is dropped); it keeps its text in SicTerm, where it can still be read
    /// and searched, but it cannot be resumed. Kept in the catalog's own column, never in the stored record.
    /// </summary>
    [JsonIgnore]
    public DateTimeOffset? RemovedAt { get; init; }

    /// <summary>Whether the conversation was removed in its agent (<see cref="RemovedAt"/>).</summary>
    [JsonIgnore]
    public bool RemovedInAgent => RemovedAt is not null;
}
