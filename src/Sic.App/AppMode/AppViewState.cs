namespace Sic.App;

/// <summary>What an app view has to show, or why it has nothing.</summary>
internal enum AppViewState
{
    /// <summary>The conversation, as it goes on.</summary>
    Live,
    /// <summary>It is being looked for, or read for the first time.</summary>
    Connecting,
    /// <summary>The pane's agent has yet to say which conversation it is in.</summary>
    WaitingForId,
    /// <summary>The pane is linked to a conversation, and nothing tells for certain that its agent is in that one still.</summary>
    Unconfirmed,
    /// <summary>Nothing has been said in it.</summary>
    Empty,
    /// <summary>Its record is not there, or cannot be read, and nothing of it is shown.</summary>
    Unavailable,
    /// <summary>Its record cannot be read for now. What is shown stands.</summary>
    Reconnecting,
    /// <summary>The agent has exited. What is shown is all there was.</summary>
    Exited,
    /// <summary>The agent has exited, and nothing was said.</summary>
    ExitedEmpty,
    /// <summary>An app view does not show this agent's conversations yet.</summary>
    NotRead
}

/// <summary>What the pane knows of its conversation, for its app view.</summary>
/// <param name="Reads">The agent's conversations can be shown (<see cref="Sic.Core.Sessions.Live.HybridLiveSourceFactory.Reads"/>).</param>
/// <param name="Linked">The pane has a conversation's id.</param>
/// <param name="Confirmed">The agent is in that conversation for certain (<see cref="Sic.Core.Consult.PaneProof"/>).</param>
/// <param name="IsNew">It was begun here, and nothing has been asked in it: that there is no record says nothing.</param>
/// <param name="Exited">The agent has exited.</param>
internal readonly record struct AppSituation(bool Reads, bool Linked, bool Confirmed, bool IsNew, bool Exited);

internal static class AppViewStates
{
    /// <param name="phase">How far the reading is; null while there is none.</param>
    /// <param name="misses">How many looks in a row found no record.</param>
    /// <param name="unavailable">The source has said that it cannot be read.</param>
    /// <param name="rows">There is something of the conversation to show.</param>
    /// <param name="settled">What a reading begins with has had the time to come.</param>
    /// <param name="drained">The reading has ended and all it gave is shown (<see cref="AppFeedBinding.Drained"/>): that there are no rows is final.</param>
    internal static AppViewState Of(AppSituation pane, FeedPhase? phase, int misses, bool unavailable, bool rows, bool settled, bool drained) => pane switch
    {
        { Reads: false } => AppViewState.NotRead,
        // What is shown is never of a conversation that is only guessed, whatever there is to show.
        { Linked: false } => AppViewState.WaitingForId,
        { Confirmed: false } => AppViewState.Unconfirmed,
        _ when rows => unavailable && phase != FeedPhase.Finished ? AppViewState.Reconnecting : pane.Exited ? AppViewState.Exited : AppViewState.Live,
        // What was read of it may be on its way to the rows still.
        _ when phase == FeedPhase.Finished && !drained => AppViewState.Connecting,
        _ when phase == FeedPhase.Finished => misses > 0 && !pane.IsNew || unavailable ? AppViewState.Unavailable : AppViewState.ExitedEmpty,
        _ when unavailable || phase == FeedPhase.Waiting && !pane.IsNew && misses >= HybridFeedLease.MissesTold => AppViewState.Unavailable,
        _ when phase == FeedPhase.Waiting && pane.IsNew || phase == FeedPhase.Reading && settled => AppViewState.Empty,
        _ => AppViewState.Connecting
    };

    /// <summary>Whether the transcript is shown; a page that says what there is instead takes its place otherwise.</summary>
    internal static bool ShowsTranscript(this AppViewState state) => state is AppViewState.Live or AppViewState.Reconnecting or AppViewState.Exited;
}
