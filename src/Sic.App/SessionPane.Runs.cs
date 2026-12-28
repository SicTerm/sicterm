using Sic.Core.Sessions.Runtime;

namespace Sic.App;

/// <summary>Which run the pane is in, and which conversation: taken before something is waited for, and asked again before what came of it is used.</summary>
internal sealed partial class SessionPane
{
    /// <summary>The pane's session, whatever shows it.</summary>
    internal SessionController Controller { get; }

    /// <summary>The run there is, or was last. Each attempted start is another; one refused because the pane runs already is none.</summary>
    internal RunKey CurrentRunKey => Controller.CurrentRunKey;

    /// <summary>That run in the conversation the pane is linked to.</summary>
    internal SessionStamp CurrentStamp => Controller.CurrentStamp;

    /// <summary>
    /// The run the start now being prepared will be, for what is made ahead of its process: it goes with the start
    /// (<see cref="Sic.Core.Terminals.TerminalLaunchRequest.Run"/>). A pane that runs, or is being started, starts nothing else, and this is the run it is in.
    /// </summary>
    internal RunKey ReserveRun() => IsRunning || _starting ? CurrentRunKey : Controller.ReserveRun();

    /// <summary>The start being prepared as <paramref name="reserved"/> never begins, and the pane is in the run before again. Nothing for a run that has begun.</summary>
    internal bool AbandonRun(RunKey reserved) => Controller.AbandonRun(reserved);

    /// <summary>Whether nothing was started here since <paramref name="run"/> was taken. It may have ended.</summary>
    internal bool IsCurrentRun(RunKey run) => Controller.IsCurrentRun(run);

    /// <summary>The same, and the pane was linked to no other conversation since.</summary>
    internal bool IsCurrentStamp(SessionStamp stamp) => Controller.IsCurrentStamp(stamp);
}
