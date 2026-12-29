using Sic.Core.Sessions.Live;

namespace Sic.App;

/// <summary>A pane, as far as following its conversation goes. All of it on the window's thread.</summary>
internal interface IAppFeedPane
{
    /// <summary>The conversation the pane is linked to, while its app view is what the user sees of it; null at any other time, as when the terminal has given way to the pane's page.</summary>
    HybridLiveTarget? Seen { get; }

    /// <summary>The pane is in that conversation for certain (<see cref="Sic.Core.Consult.PaneProof.Holds(string?)"/>).</summary>
    bool Holds(string session);

    /// <summary>It was, before the user submitted something (<see cref="Sic.Core.Consult.PaneProof.Names"/>): it is worth reading whether it is still.</summary>
    bool Names(string session);

    /// <summary>Reads the conversation's own messages for whether the pane is in it still, and says whether it is certain now. Fails for nothing that a later look may mend.</summary>
    Task<bool> ProvesAsync(HybridLiveTarget target);

    /// <summary>The agent has exited: nothing more is written.</summary>
    bool Ended { get; }

    /// <summary>What was read last was not shown, and is to be read anew (<see cref="AppFeedBinding.Voided"/>).</summary>
    bool Voided { get; }

    /// <summary>Has the app view show what <paramref name="lease"/> reads; null for nothing more.</summary>
    void Read(HybridFeedLease? lease);

    /// <summary>What is known of the pane's conversation is another: <see cref="AppFeedFollower.Follow"/> is to be asked again.</summary>
    void Refresh();
}

/// <summary>
/// Has a pane's conversation read exactly while its app view is seen and the pane is in it for certain, and finds out about the second where a look at the conversation can
/// tell. Whatever else changes, <see cref="Follow"/> is all there is to call. Knows nothing of the window, so that the tests can run it.
/// </summary>
internal sealed class AppFeedFollower(SessionController session, IAppFeedPane pane, Func<HybridLiveTarget, HybridLiveSource?>? open = null, TimeProvider? time = null)
{
    /// <summary>How often a conversation is looked at once its agent has exited: what these do not prove, nothing written later will.</summary>
    internal const int LooksAfterExit = 3;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private bool _confirming;
    /// <summary>The looks that were had at a conversation after its agent had exited. The target names the run too, so another start has its own.</summary>
    private (HybridLiveTarget? Of, int Looks) _last;

    private HybridLiveTarget? Certain => pane.Seen is { } seen && pane.Holds(seen.Session) ? seen : null;

    /// <summary>Begins, goes on with or ends the reading, as the pane now is. Nothing where nothing has changed.</summary>
    internal void Follow()
    {
        if (Certain is not { } target)
        {
            session.ReleaseFeed();
            pane.Read(null);
            if (pane.Seen is { } linked && pane.Names(linked.Session)) _ = ConfirmAsync(linked);
            return;
        }
        if (session.Feed is not { } feed || feed.Target != target || pane.Voided)
        {
            feed = session.ActivateFeed(target, () => Certain, open, time);
            pane.Read(feed);
            feed.Start();
        }
        // What the agent wrote last is read to its end, and then nothing more is looked for.
        if (pane.Ended) feed.Finish();
    }

    private bool GaveUp(HybridLiveTarget target) => pane.Ended && _last.Of == target && _last.Looks >= LooksAfterExit;

    /// <summary>
    /// Has the conversation's own messages say whether the agent is in it still, after the user submitted something in the terminal: looked at again, ever later, while the
    /// view is seen and the pane is where it was; and a few times more once the agent has exited, then never again.
    /// </summary>
    private async Task ConfirmAsync(HybridLiveTarget target)
    {
        if (_confirming || GaveUp(target)) return;
        _confirming = true;
        try
        {
            // What it comes to is told after the call that asked for it is over.
            await Task.Yield();
            for (var look = 0; pane.Seen == target && pane.Names(target.Session) && !pane.Holds(target.Session) && !GaveUp(target); look++)
            {
                // Asked before the look, so that what was written as the agent exited is in the last ones.
                var ended = pane.Ended;
                if (await pane.ProvesAsync(target)) break;
                if (ended)
                {
                    _last = (target, _last.Of == target ? _last.Looks + 1 : 1);
                    if (GaveUp(target)) break;
                }
                var waits = ended ? _last.Looks - 1 : look;
                await Task.Delay(HybridFeedLease.Waits[Math.Min(waits, HybridFeedLease.Waits.Count - 1)], _time);
            }
        }
        finally { _confirming = false; }
        pane.Refresh();
    }
}
