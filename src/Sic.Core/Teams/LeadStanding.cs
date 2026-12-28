namespace Sic.Core.Teams;

/// <summary>
/// What of a lead its sub-agents' starts rest on: its Direct switch, the conversation it is in, and whether this launch of it is still the pane's. All of it changes on the
/// window's thread, and a start begins on the worker that makes its process (<see cref="TryBegin"/>); whichever comes first here is what the other goes by.
/// </summary>
public sealed class LeadStanding
{
    private readonly Lock _gate = new();
    private bool _ended;

    /// <summary>The Direct switch in the pane's header.</summary>
    public bool DirectOn { get; set { lock (_gate) field = value; } }

    /// <summary>The conversation the lead is in, with the approvals given in it. Another takes its place as the lead goes on to one.</summary>
    public TeamConversation Conversation { get; set { lock (_gate) field = value; } } = new();

    /// <summary>The lead was launched again, closed, or made part of no team: nothing begins by this launch of it any more.</summary>
    public void End() { lock (_gate) _ended = true; }

    /// <summary>Whether this launch of the lead is in <paramref name="conversation"/> still.</summary>
    public bool IsIn(TeamConversation conversation) { lock (_gate) return !_ended && ReferenceEquals(Conversation, conversation); }

    /// <summary>
    /// Begins <paramref name="launch"/> of a start approved in <paramref name="conversation"/>, unless the lead has left it, was ended, or has Direct off, or unless
    /// <paramref name="allows"/> says no (<see cref="TeamConversation.TryBegin"/>): none of it changes between that look and the beginning.
    /// </summary>
    /// <returns>Null when it may not start, and nothing of it has begun.</returns>
    public bool? TryBegin(TeamConversation conversation, FirstLaunch launch, Func<bool> allows)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        lock (_gate) return !_ended && DirectOn && ReferenceEquals(Conversation, conversation) ? conversation.TryBegin(launch, allows) : null;
    }
}
