using Sic.Core.Appearance;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What a session's backend promises whatever it runs through, on one made up of nothing else, and that a terminal's fits the writes the panes make now.</summary>
public sealed class SessionBackendTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AProcessIdGivenOutAgainIsAnotherProcess()
    {
        var one = new ProcessKey(Guid.NewGuid(), 4711, At);
        Assert.Equal(one, one with { });
        Assert.NotEqual(one, one with { Instance = Guid.NewGuid() });
        // A connection has no process of this PC's to name, and is told from the next all the same.
        Assert.NotEqual(new ProcessKey(Guid.NewGuid(), null, At), new ProcessKey(Guid.NewGuid(), null, At));
    }

    [Fact]
    public void ABackendIsItsKindItsProcessAndTheConversationItsAgentNames()
    {
        var process = new ProcessKey(Guid.NewGuid(), 4711, At);
        var identity = new BackendIdentity(BackendKind.ConPty, process, null);
        Assert.Equal(identity, new BackendIdentity(BackendKind.ConPty, process, null));
        Assert.NotEqual(identity, identity with { Kind = BackendKind.Codex });
        Assert.NotEqual(identity, identity with { EngineSessionId = "a session" });
        Assert.NotEqual(identity, identity with { Process = process with { Instance = Guid.NewGuid() } });
    }

    [Fact]
    public async Task ARunIsOverBeforeAllItPutOutHasBeenHandedOn()
    {
        await using var session = new FakeTerminal();
        Assert.Null(session.ExitCode);
        ISessionBackend backend = session;
        Assert.True(backend.IsRunning);
        Assert.False(backend.Completion.IsCompleted);
        session.End();
        await backend.Completion;
        Assert.False(backend.IsRunning);
        Assert.Equal(0, session.ExitCode);
        // Its last words are still on their way.
        Assert.False(backend.Drained.IsCompleted);
        session.Drain();
        await backend.Drained;
    }

    [Fact]
    public async Task AnInterruptLeavesItRunningAndAStopDoesNot()
    {
        await using var session = new FakeTerminal();
        await session.InterruptAsync();
        Assert.True(session.IsRunning);
        Assert.Equal(["\u0003"], session.Written);
        await session.StopAsync();
        Assert.False(session.IsRunning);
        await session.Drained;
        // Ended already, it is stopped without a word.
        await session.StopAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AskedToExitItSaysWhetherItDid(bool obeys)
    {
        await using var session = new FakeTerminal { Obeys = obeys };
        Assert.Equal(obeys, await session.TryExitAsync());
        Assert.Equal(!obeys, session.IsRunning);
    }

    [Fact]
    public async Task ACallThatWasGivenUpDoesNothing()
    {
        await using var session = new FakeTerminal();
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.TryExitAsync(gone.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.InterruptAsync(gone.Token));
        Assert.True(session.IsRunning);
        Assert.Empty(session.Written);
    }

    [Fact]
    public async Task NothingIsWrittenToARunThatEnded()
    {
        await using var session = new FakeTerminal();
        Assert.True(await session.WriteAsync("one"));
        await session.StopAsync();
        Assert.False(await session.WriteAsync("two"));
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await session.WriteGuardedAsync("three", () => true));
        Assert.Equal(["one"], session.Written);
    }

    /// <summary>As every write that waited does: the run it was meant for is asked for again right before it goes.</summary>
    [Fact]
    public async Task AWriteMeantForTheRunBeforeIsNotMade()
    {
        var tracker = new SessionRunTracker("pane", "a session");
        await using var session = new FakeTerminal();
        var run = tracker.BeginRun();
        Assert.Equal(GuardedWrite.Written, await session.WriteGuardedAsync("now", () => tracker.IsCurrent(run)));
        tracker.BeginRun();
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await session.WriteGuardedAsync("late", () => tracker.IsCurrent(run)));
        var stamp = tracker.CurrentStamp;
        var counted = 0;
        // The pane goes on to another conversation while the text is made ready.
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await session.WriteClaimedAsync(new(), () => Task.FromResult(true),
            () => { tracker.InConversation("another"); return Task.FromResult<string?>("late"); }, () => tracker.IsCurrent(stamp), () => counted++));
        Assert.Equal(0, counted);
        Assert.Equal(GuardedWrite.Written, await session.WriteClaimedAsync(new(), () => Task.FromResult(true), () => Task.FromResult<string?>("then"),
            () => tracker.IsCurrent(tracker.CurrentStamp), () => counted++));
        Assert.Equal(1, counted);
        Assert.Equal(["now", "then"], session.Written);
    }

    [Fact]
    public async Task ItsSizeIsTheSessionsWhateverShowsIt()
    {
        await using var session = new FakeTerminal();
        session.Resize(132, 43);
        Assert.Equal((132, 43), session.PtySize);
        Assert.NotNull(session.Watch);
    }

    /// <summary>The panes hand a terminal's writes on as they are (<see cref="Agents.AgentExit.SendAsync"/>), so an extra parameter, one with a default too, would not fit.</summary>
    [Fact]
    public async Task ItsWritesFitWhereThePanesHandThemOn()
    {
        await using var session = new FakeTerminal();
        ITerminalSession terminal = session;
        Func<string, Task> write = terminal.WriteAsync;
        Func<string, Func<bool>, Task<GuardedWrite>> guarded = terminal.WriteGuardedAsync;
        Func<WriteClaim, Func<Task<bool>>, Func<Task<string?>>, Func<bool>, Action, Task<GuardedWrite>> claimed = terminal.WriteClaimedAsync;
        await write("one");
        await guarded("two", () => true);
        await claimed(new(), () => Task.FromResult(true), () => Task.FromResult<string?>("three"), () => true, () => { });
        Assert.Equal(["one", "two", "three"], session.Written);
    }

    /// <summary>A terminal with no process: what is written to it is kept, and it ends when it is told to.</summary>
    private sealed class FakeTerminal : ITerminalSession
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously), _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Written { get; } = [];
        public bool Obeys { get; init; } = true;

        public BackendIdentity Identity { get; } = new(BackendKind.ConPty, new(Guid.NewGuid(), 4711, At), null);
        public bool IsRunning => !_ended.Task.IsCompleted;
        public Task Completion => _ended.Task;
        public Task Drained => _drained.Task;
        public int? ExitCode => IsRunning ? null : 0;
        public OutputWatch? Watch { get; } = new(ThemeCatalog.Terminal);
        public (int Columns, int Rows) PtySize { get; private set; } = (80, 24);

        public void End() => _ended.TrySetResult();
        public void Drain() => _drained.TrySetResult();

        public async Task InterruptAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await WriteAsync("\u0003");
        }

        public Task<bool> TryExitAsync(CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<bool>(ct);
            if (Obeys) { End(); Drain(); }
            return Task.FromResult(!IsRunning);
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            End();
            Drain();
            return Task.CompletedTask;
        }

        public Task<bool> WriteAsync(string text)
        {
            if (!IsRunning) return Task.FromResult(false);
            Written.Add(text);
            return Task.FromResult(true);
        }

        public Task<GuardedWrite> WriteGuardedAsync(string text, Func<bool> guard)
        {
            if (!IsRunning || !guard()) return Task.FromResult(GuardedWrite.RejectedBeforeWrite);
            Written.Add(text);
            return Task.FromResult(GuardedWrite.Written);
        }

        public async Task<GuardedWrite> WriteClaimedAsync(WriteClaim claim, Func<Task<bool>> allowed, Func<Task<string?>> prepare, Func<bool> stands, Action written)
        {
            if (!IsRunning || !await allowed() || await prepare() is not { } text || !stands()) return GuardedWrite.RejectedBeforeWrite;
            Written.Add(text);
            written();
            return GuardedWrite.Written;
        }

        public void Resize(int columns, int rows) => PtySize = (columns, rows);

        public async ValueTask DisposeAsync() => await StopAsync();
    }
}
