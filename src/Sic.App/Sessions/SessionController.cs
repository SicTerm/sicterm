using Sic.Core.Sessions.Runtime;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// A pane's session, apart from the terminal that shows it: made with the pane and kept for as long as it is open, through moves between tabs and
/// through restarts. It says which run the pane is in, and holds what belongs to the pane rather than to one run. What belongs to a run (its
/// terminal, presence, title and the user's line) is made anew by <see cref="SessionPane.StartAsync"/>.
/// </summary>
internal sealed class SessionController(string? conversation)
{
    private readonly SessionRunTracker _runs = new(Guid.NewGuid().ToString("N"), conversation);

    internal string LiveId => _runs.LiveId;

    /// <summary>Safe from any thread, as all that is asked of the run is.</summary>
    internal RunKey CurrentRunKey => _runs.CurrentRunKey;
    internal SessionStamp CurrentStamp => _runs.CurrentStamp;
    internal bool IsCurrentRun(RunKey run) => _runs.IsCurrent(run);
    internal bool IsCurrentStamp(SessionStamp stamp) => _runs.IsCurrent(stamp);

    /// <summary>The user's input across every run of the pane: a count taken before a restart is still behind one taken after it.</summary>
    internal InputOwnership UserInput { get; } = new();

    /// <summary>How each run of the pane ended. On the window's thread.</summary>
    internal RunExits Exits { get; } = new();

    /// <summary>A start of the pane is being prepared (<see cref="SessionRunTracker.ReserveRun"/>).</summary>
    internal RunKey ReserveRun() => _runs.ReserveRun();

    /// <summary>That start never begins (<see cref="SessionRunTracker.AbandonRun"/>). <see cref="Exits"/> knows only of runs that were begun.</summary>
    internal bool AbandonRun(RunKey reserved) => _runs.AbandonRun(reserved);

    /// <summary>A start of the pane is attempted, as the run it was prepared as when it was (<see cref="SessionRunTracker.BeginRun"/>).</summary>
    internal RunKey BeginRun(RunKey? reserved)
    {
        var run = _runs.BeginRun(reserved);
        Exits.Begin(run);
        return run;
    }

    /// <summary>The pane is linked to <paramref name="session"/>, or to none (<see cref="SessionRunTracker.InConversation"/>).</summary>
    internal bool InConversation(string? session) => _runs.InConversation(session);
}
