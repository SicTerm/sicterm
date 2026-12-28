using Sic.Core.Terminals;

namespace Sic.Core.Sessions.Runtime;

/// <summary>
/// A run in a pseudoconsole: the process, its one output pump and the writes to it. It is made running. Its output waits until <see cref="Open"/>, so
/// whoever started it can first look whether it is still wanted, and set up what shows it.
/// </summary>
public sealed class ConPtyBackend : ITerminalSession
{
    private readonly ConPtySession _session;
    private readonly TerminalOutputPump _pump;
    private readonly Lazy<Task> _ending;
    private int _resizes;

    private ConPtyBackend(ConPtySession session, TerminalOutputPump pump, (int, int) size)
    {
        _session = session;
        _pump = pump;
        _ending = new(EndOnceAsync);
        PtySize = size;
        Identity = new(BackendKind.ConPty, new(Guid.NewGuid(), session.ProcessId, DateTimeOffset.UtcNow), null);
        Drained = pump.RunAsync(session.Output, () => session.TryTakeAnswer(out var answer) ? answer : null, session.Completion);
    }

    /// <summary>
    /// Starts <paramref name="request"/> with <paramref name="sink"/> in place before there is a process, so all it writes and its exit reach the sink, however
    /// soon they come. It blocks for as long as the console host and the process take to make.
    /// </summary>
    public static ConPtyBackend Start(TerminalLaunchRequest request, ITerminalOutputSink sink)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sink);
        var pump = new TerminalOutputPump(sink);
        return new(ConPtySession.Start(request), pump, (request.Columns, request.Rows));
    }

    /// <summary>Lets the output go to the sink, what was written before this first. Until then nothing reaches it, and nothing is lost.</summary>
    public void Open() => _pump.Open();

    /// <summary>
    /// <see cref="Open"/> once <paramref name="prepare"/> has set up what shows the run. When that throws, the run is ended before the error goes on to the
    /// caller, as it came: otherwise its program would be left behind, writing for nobody, with nothing that could end it.
    /// </summary>
    public async Task OpenAsync(Action prepare)
    {
        try { prepare(); }
        catch
        {
            try { await EndAsync().ConfigureAwait(false); }
            catch (Exception ending) when (ending is not OutOfMemoryException) { /* What went wrong first is the one to report. */ }
            throw;
        }
        Open();
    }

    /// <summary>The process, under a name of its own. Which conversation its agent is in is the pane's to know.</summary>
    public BackendIdentity Identity { get; }

    public int ProcessId => _session.ProcessId;

    /// <summary>The console host the pseudoconsole runs in (<see cref="ConPtySession.Host"/>).</summary>
    public string Host => _session.Host;

    public bool IsRunning => !_session.Completion.IsCompleted;

    public Task Completion => _session.Completion;

    /// <summary>Done after <see cref="Completion"/>, once the sink has been told of the exit too. A run stopped before it was opened tells it nothing, and one whose sink failed tells it the exit still.</summary>
    public Task Drained { get; }

    public int? ExitCode => _session.Completion is { IsCompletedSuccessfully: true } ended ? ended.Result : null;

    public OutputWatch? Watch => _session.Watch;

    public (int Columns, int Rows) PtySize { get; private set; }

    /// <summary>Verification: how many times the pseudoconsole was given another size, and how many bytes of output the sink has taken.</summary>
    public int Resizes => Volatile.Read(ref _resizes);
    public long HandedOn => _pump.HandedOn;

    public async Task<bool> WriteAsync(string text)
    {
        if (!IsRunning) return false;
        await _session.WriteInputAsync(text).ConfigureAwait(false);
        return true;
    }

    public Task<GuardedWrite> WriteGuardedAsync(string text, Func<bool> guard) => _session.WriteInputGuardedAsync(text, guard);

    public Task<GuardedWrite> WriteClaimedAsync(WriteClaim claim, Func<Task<bool>> allowed, Func<Task<string?>> prepare, Func<bool> stands, Action written) =>
        _session.WriteInputClaimedAsync(claim, allowed, prepare, stands, written);

    /// <summary>Gives the pseudoconsole another size. The one it has already is none, and draws nothing again; a run that has ended, which can be at any moment, takes none.</summary>
    public void Resize(int columns, int rows)
    {
        if ((columns, rows) == PtySize) return;
        try { _session.Resize(columns, rows); }
        catch (ObjectDisposedException) { return; }
        PtySize = (columns, rows);
        Interlocked.Increment(ref _resizes);
    }

    /// <summary>Ctrl+C, as typed.</summary>
    public async Task InterruptAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (IsRunning) await _session.WriteInputAsync("\u0003", ct).ConfigureAwait(false);
    }

    /// <summary>A pseudoconsole knows no way to ask: what ends an agent is typed into it by its pane (<see cref="Agents.AgentExit"/>). So this only says whether it has ended.</summary>
    public Task<bool> TryExitAsync(CancellationToken ct = default) => ct.IsCancellationRequested ? Task.FromCanceled<bool>(ct) : Task.FromResult(!IsRunning);

    /// <summary>Ends the process and all it started, and waits until the last of its output, and its exit, have been handed on. <paramref name="ct"/> gives up the wait alone.</summary>
    public Task StopAsync(CancellationToken ct = default) => EndAsync().WaitAsync(ct);

    /// <summary>Once, however many ask: each waits for the one end, and has what came of it.</summary>
    private Task EndAsync() => _ending.Value;

    private async Task EndOnceAsync()
    {
        try { await _session.DisposeAsync().ConfigureAwait(false); }
        finally { _pump.Abandon(); }
        await Drained.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await EndAsync().ConfigureAwait(false);
}
