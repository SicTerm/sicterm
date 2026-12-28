using Sic.Core.Terminals;

namespace Sic.Core.Sessions.Runtime;

/// <summary>
/// A run that has a terminal. Its size and its writes are the session's, not a view's: they go on while no page shows it. The members are as the
/// panes call them now, so that each can be handed on as it is (<see cref="Agents.AgentExit.SendAsync"/>).
/// </summary>
public interface ITerminalSession : ISessionBackend
{
    /// <summary>What the program's output says as soon as it is read, before any view is given it; null before it starts.</summary>
    OutputWatch? Watch { get; }

    /// <summary>The program's exit code; null while it runs, and when none could be read. There by the time <see cref="ISessionBackend.Completion"/> is done.</summary>
    int? ExitCode { get; }

    /// <summary>The grid the pseudoconsole was last given.</summary>
    (int Columns, int Rows) PtySize { get; }

    /// <summary>Writes straight to the program. False when nothing was written, the run having ended or never begun.</summary>
    Task<bool> WriteAsync(string text);

    /// <summary>Writes only if <paramref name="guard"/> still holds once no other write can come before it (<see cref="ConPtySession.WriteInputGuardedAsync"/>).</summary>
    Task<GuardedWrite> WriteGuardedAsync(string text, Func<bool> guard);

    /// <summary>
    /// Writes what is made once no other write can come before it, unless it is given up first (<see cref="ConPtySession.WriteInputClaimedAsync"/>).
    /// </summary>
    /// <param name="allowed">Asked first; it may take its time.</param>
    /// <param name="prepare">Makes the text; null for none.</param>
    /// <param name="stands">Asked right before the first byte.</param>
    /// <param name="written">Called once it is written, before the next write may go.</param>
    Task<GuardedWrite> WriteClaimedAsync(WriteClaim claim, Func<Task<bool>> allowed, Func<Task<string?>> prepare, Func<bool> stands, Action written);

    void Resize(int columns, int rows);
}
