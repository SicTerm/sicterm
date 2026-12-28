namespace Sic.Core.Sessions.Runtime;

/// <summary>
/// One run of an agent, whatever shows it: it belongs to its pane's session and to no view, so a view that comes or goes neither ends it nor starts
/// it again. A restart makes another.
/// </summary>
public interface ISessionBackend : IAsyncDisposable
{
    BackendIdentity Identity { get; }

    bool IsRunning { get; }

    /// <summary>Done once the run has ended. Its last output may still be on its way (<see cref="Drained"/>).</summary>
    Task Completion { get; }

    /// <summary>Done once the run has ended and all it put out has been handed on, or could not be: nothing of it comes after this. Never done before <see cref="Completion"/>.</summary>
    Task Drained { get; }

    /// <summary>Interrupts what the agent is doing, as the user would; it runs on.</summary>
    Task InterruptAsync(CancellationToken ct = default);

    /// <summary>Asks the agent to end in its own way. False when it still runs afterwards, or has no such way.</summary>
    Task<bool> TryExitAsync(CancellationToken ct = default);

    /// <summary>Ends the run now.</summary>
    Task StopAsync(CancellationToken ct = default);
}
