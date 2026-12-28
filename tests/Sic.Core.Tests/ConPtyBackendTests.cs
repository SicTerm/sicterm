using System.Text;
using Sic.Core.Agents;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A run in a real pseudoconsole, by what every backend promises (<see cref="SessionBackendTests"/>).</summary>
public sealed class ConPtyBackendTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private static ConPtyBackend Start(string script, ITerminalOutputSink sink) =>
        ConPtyBackend.Start(new TerminalLaunchRequest(TestShells.PowerShell, ["-NoLogo", "-NoProfile", "-Command", script], AppContext.BaseDirectory, 100, 30), sink);

    [Fact]
    public async Task ARunThatIsOverBeforeAnyoneIsReadyIsToldWhole()
    {
        var sink = new Sink();
        await using var backend = Start("[Console]::WriteLine('first words'); exit 7", sink);
        Assert.Equal((BackendKind.ConPty, (string?)null, (int?)backend.ProcessId), (backend.Identity.Kind, backend.Identity.EngineSessionId, backend.Identity.Process.Pid));
        await backend.Completion.WaitAsync(Budget);
        Assert.False(backend.IsRunning);
        Assert.Equal(7, backend.ExitCode);
        // Its last words are still on their way, and its exit with them.
        Assert.False(backend.Drained.IsCompleted);
        Assert.Equal(("", (int?)null), (sink.Text, sink.ExitCode));
        backend.Open();
        await backend.Drained.WaitAsync(Budget);
        Assert.Contains("first words", sink.Text);
        Assert.Equal(((int?)7, false), (sink.ExitCode, sink.TookAfterExit));
    }

    [Fact]
    public async Task StoppedBeforeItWasOpenedItTellsNothing()
    {
        var sink = new Sink();
        await using var backend = Start("while ($true) { [Console]::WriteLine('words') }", sink);
        Assert.True(backend.IsRunning);
        Assert.Null(backend.ExitCode);
        // It writes, and more than there is room for: a shell stopped while it is still starting can take ten seconds to go.
        using var late = new CancellationTokenSource(Budget);
        while (!backend.Watch!.Held) await Task.Delay(20, late.Token);
        await backend.StopAsync().WaitAsync(Budget);
        Assert.True(backend.Drained.IsCompletedSuccessfully);
        Assert.Equal(("", (int?)null, 0L), (sink.Text, sink.ExitCode, backend.HandedOn));
        // Ended already, it is stopped without a word.
        await backend.StopAsync().WaitAsync(Budget);
        Assert.True(await backend.TryExitAsync());
    }

    [Fact]
    public async Task ItTakesWritesWhileItRunsAndNoneAfter()
    {
        var sink = new Sink();
        await using var backend = Start("[Console]::TreatControlCAsInput = $true; [Console]::WriteLine('READY'); $k = [Console]::ReadKey($true); [Console]::WriteLine('KEY ' + [int]$k.KeyChar); "
            + "foreach ($i in 1..2) { [Console]::WriteLine('GOT ' + [Console]::ReadKey($true).KeyChar) }", sink);
        backend.Open();
        await sink.ShowsAsync("READY");
        await backend.InterruptAsync();
        await sink.ShowsAsync("KEY 3");
        Assert.False(await backend.TryExitAsync());
        // As the panes hand them on to what ends an agent (AgentExit.SendAsync).
        Func<string, Task> write = backend.WriteAsync;
        Func<string, Func<bool>, Task<GuardedWrite>> guarded = backend.WriteGuardedAsync;
        await write("a");
        await sink.ShowsAsync("GOT a");
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await guarded("x", () => false));
        var counted = 0;
        Assert.Equal(GuardedWrite.Written, await backend.WriteClaimedAsync(new(), () => Task.FromResult(true), () => Task.FromResult<string?>("b"), () => true, () => counted++));
        Assert.Equal(1, counted);
        await backend.Drained.WaitAsync(Budget);
        Assert.Contains("GOT b", sink.Text);
        Assert.Equal(((int?)0, (int?)0), (backend.ExitCode, sink.ExitCode));
        Assert.False(await backend.WriteAsync("late"));
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await guarded("late", () => true));
    }

    [Fact]
    public async Task ACallThatWasGivenUpDoesNothing()
    {
        var sink = new Sink();
        await using var backend = Start("[Console]::WriteLine('READY'); [Console]::ReadLine()", sink);
        backend.Open();
        await sink.ShowsAsync("READY");
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.InterruptAsync(gone.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.TryExitAsync(gone.Token));
        Assert.True(backend.IsRunning);
    }

    [Fact]
    public async Task TheSizeItHasAlreadyIsNoResize()
    {
        var sink = new Sink();
        await using var backend = Start("[Console]::WriteLine('READY'); [Console]::ReadLine()", sink);
        backend.Open();
        await sink.ShowsAsync("READY");
        Assert.Equal((100, 30), backend.PtySize);
        backend.Resize(100, 30);
        Assert.Equal(0, backend.Resizes);
        backend.Resize(90, 25);
        backend.Resize(90, 25);
        Assert.Equal(((90, 25), 1), (backend.PtySize, backend.Resizes));
    }

    /// <summary>Its page is lost while the program writes on: the program is not held up, and the output is done with only after the program is.</summary>
    [Fact]
    public async Task WithASinkThatFailedTheProgramRunsToItsEndAndNothingIsDrainedBefore()
    {
        var sink = new Sink { Refuses = new InvalidOperationException("no page") };
        await using var backend = Start("[Console]::ReadLine(); $line = 'x' * 90; foreach ($n in 1..20000) { [Console]::WriteLine($line) }; exit 6", sink);
        backend.Open();
        await sink.Failed.Task.WaitAsync(Budget);
        Assert.Equal((true, false, false), (backend.IsRunning, backend.Completion.IsCompleted, backend.Drained.IsCompleted));
        var endedFirst = backend.Drained.ContinueWith(_ => backend.Completion.IsCompleted, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Assert.True(await backend.WriteAsync("\r"));
        await backend.Completion.WaitAsync(Budget);
        Assert.True(await endedFirst.WaitAsync(Budget));
        await backend.Drained.WaitAsync(Budget);
        Assert.Equal(((int?)6, (int?)6, 0L), (backend.ExitCode, sink.ExitCode, backend.HandedOn));
    }

    /// <summary>
    /// A sub-agent, and a lead, whose page is lost: the end of the program is still the end of its turns and of its wake, once, under its own run, and the pane has
    /// its exit code. A record made for the next launch meanwhile is left alone.
    /// </summary>
    [Fact]
    public async Task AfterASinkFailedTheExitStillEndsWhatThePaneMadeForThatRun()
    {
        var (tracker, exits, turns, wake, nextWake) = (new SessionRunTracker("pane"), new RunExits(), new ChildTurns(TurnSignal.StopHook), new CancellationTokenSource(), new CancellationTokenSource());
        var run = tracker.BeginRun();
        exits.Begin(run);
        exits.Show();
        RunKey? next = null;
        var told = new List<RunKey>();
        // As the pane tells its window, and the window ends what its record made for that run holds.
        void Exited(int code)
        {
            if (exits.Ended(run, code) != RunExit.Told) return;
            told.Add(run);
            if (run.EndedBy(run)) { turns.Exited(); wake.Cancel(); }
            if (next is { } later && later.EndedBy(run)) nextWake.Cancel();
        }
        var sink = new Sink { Refuses = new InvalidOperationException("no page"), OnExit = Exited };
        await using var backend = Start("[Console]::ReadLine(); foreach ($n in 1..2000) { [Console]::WriteLine('words') }; exit 9", sink);
        backend.Open();
        await sink.Failed.Task.WaitAsync(Budget);
        // It runs on, and nothing of it is over yet.
        Assert.True(backend.IsRunning);
        Assert.Empty(told);
        Assert.Null(exits.Code);
        Assert.NotEqual(ChildState.Exited, turns.State);
        next = tracker.ReserveRun();
        Assert.True(await backend.WriteAsync("\r"));
        await backend.Drained.WaitAsync(Budget);
        Assert.Equal([run], told);
        Assert.Equal((9, ChildState.Exited, true, false), (exits.Code, turns.State, wake.IsCancellationRequested, nextWake.IsCancellationRequested));
        await backend.StopAsync().WaitAsync(Budget);
        Assert.Single(told);
    }

    /// <summary>What shows the run could not be set up: the run is ended, not left behind with nobody to end it, and the error is the one there was.</summary>
    [Fact]
    public async Task ARunWhoseSetUpFailsIsEndedAndTheErrorGoesOn()
    {
        var sink = new Sink();
        var backend = Start("while ($true) { [Console]::WriteLine('words') }", sink);
        using var late = new CancellationTokenSource(Budget);
        while (!backend.Watch!.Held) await Task.Delay(20, late.Token);
        var wrong = new InvalidOperationException("no page");
        Assert.Same(wrong, await Assert.ThrowsAsync<InvalidOperationException>(() => backend.OpenAsync(() => throw wrong)).WaitAsync(Budget));
        Assert.Equal((false, true, true), (backend.IsRunning, backend.Completion.IsCompleted, backend.Drained.IsCompletedSuccessfully));
        Assert.Equal(("", (int?)null), (sink.Text, sink.ExitCode));
        // A size it cannot have is one such error.
        await using var another = Start("while ($true) { [Console]::WriteLine('words') }", sink);
        while (!another.Watch!.Held) await Task.Delay(20, late.Token);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => another.OpenAsync(() => another.Resize(0, 0))).WaitAsync(Budget);
        Assert.False(another.IsRunning);
    }

    /// <summary>The app's part: neither way a terminal starts opens its run by itself, or keeps one whose set-up failed.</summary>
    [Fact]
    public void BothWaysATerminalStartsGoThroughTheOneThatEndsARunThatFails()
    {
        var terminal = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "TerminalView.cs")).ReplaceLineEndings("\n");
        Assert.Equal(2, terminal.Split("await OpenAsync(run, () =>\n").Length - 1);
        Assert.DoesNotContain("run.Open()", terminal);
        Assert.Contains("if (ReferenceEquals(_run, run)) (_run, _headless) = (null, null);\n            throw;", terminal);
    }

    [Fact]
    public async Task SetUpItsOutputComes_AndOnceEndedItTakesNoSize()
    {
        var sink = new Sink();
        await using var backend = Start("[Console]::WriteLine('words')", sink);
        await backend.Completion.WaitAsync(Budget);
        // It ended while it was being set up: the size it no longer takes is no reason to fail, and hide what it said.
        await backend.OpenAsync(() => backend.Resize(90, 25));
        await backend.Drained.WaitAsync(Budget);
        Assert.Contains("words", sink.Text);
        Assert.Equal(((int?)0, (100, 30), 0), (sink.ExitCode, backend.PtySize, backend.Resizes));
    }

    /// <summary>The pane is started again, or found in another conversation, after the last look on the window's thread and before the first byte.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APasteForAnotherRunOrConversationIsStoppedRightBeforeItIsWritten(bool restarted)
    {
        var sink = new Sink();
        await using var backend = Start("[Console]::WriteLine('READY'); [Console]::WriteLine('GOT ' + [Console]::ReadLine())", sink);
        backend.Open();
        await sink.ShowsAsync("READY");
        var tracker = new SessionRunTracker("pane", "a session");
        tracker.BeginRun();
        var asked = tracker.CurrentStamp;
        var (standing, counted) = (new List<PasteStanding>(), 0);
        Task<GuardedWrite> PasteAsync(string text, Action meanwhile) => backend.WriteClaimedAsync(new(), () => Task.FromResult(true),
            () => { meanwhile(); return Task.FromResult<string?>(text); },
            () => { standing.Add(backend.Watch!.Standing(backend.Watch.PasteModeChanges, () => tracker.IsCurrent(asked))); return standing[^1] == PasteStanding.Stands; }, () => counted++);
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await PasteAsync("wrong", () => { if (restarted) tracker.BeginRun(); else tracker.InConversation("another"); }));
        Assert.Equal(0, counted);
        asked = tracker.CurrentStamp;
        Assert.Equal(GuardedWrite.Written, await PasteAsync("right\r", () => { }));
        await sink.ShowsAsync("GOT right");
        Assert.Equal([PasteStanding.Changed, PasteStanding.Stands], standing);
        Assert.Equal(1, counted);
    }

    /// <summary>A pane's view changed a hundred times over a program that writes on: the same process at the same size, in the same run, and all it wrote.</summary>
    [Fact]
    public async Task ChangesOfTheViewLeaveTheProcessItsSizeAndItsOutputAlone()
    {
        const int Flips = 100;
        var tracker = new SessionRunTracker("pane");
        var run = tracker.BeginRun();
        var (sink, app) = (new Sink(), new Sink());
        await using var backend = Start("$n = 0; while (-not [Console]::KeyAvailable) { $n++; [Console]::WriteLine('line ' + $n) }; [Console]::WriteLine('ENDED after ' + $n)", sink);
        var layers = new PaneLayers();
        layers.Mount(sink);
        layers.Offer(app);
        var identity = backend.Identity;
        backend.Open();
        await sink.ShowsAsync("line 1");
        using var late = new CancellationTokenSource(Budget);
        for (var flip = 1; flip <= Flips; flip++)
        {
            Assert.True(layers.Show(flip % 2 == 1 ? ViewMode.App : ViewMode.Terminal));
            for (var was = backend.HandedOn; backend.HandedOn == was;) await Task.Delay(1, late.Token);
        }
        Assert.True(await backend.WriteAsync("q"));
        await backend.Drained.WaitAsync(Budget);
        Assert.Contains("ENDED after ", sink.Text);
        Assert.Equal(backend.HandedOn, sink.Bytes);
        Assert.Equal(((100, 30), 0, identity, (int?)0), (backend.PtySize, backend.Resizes, backend.Identity, backend.ExitCode));
        Assert.Equal((0L, true), (app.Bytes, tracker.IsCurrent(run)));
    }

    private sealed class Sink : ITerminalOutputSink, IPaneLayer
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _text = new();
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private long _bytes;

        public string Text { get { lock (_gate) return _text.ToString(); } }
        public long Bytes => Interlocked.Read(ref _bytes);
        public int? ExitCode { get; private set; }
        public bool TookAfterExit { get; private set; }
        public Exception? Refuses { get; init; }
        public Action<int>? OnExit { get; init; }
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ShowsAsync(string text)
        {
            using var late = new CancellationTokenSource(Budget);
            while (!Text.Contains(text, StringComparison.Ordinal)) await Task.Delay(20, late.Token);
        }

        public Task ReadyAsync() => Task.CompletedTask;

        public Task TakeAsync(OutputBatch batch)
        {
            if (Refuses is { } refusal) return Task.FromException(refusal);
            if (ExitCode is not null) TookAfterExit = true;
            var characters = new char[batch.Bytes.Length + 1];
            lock (_gate) _text.Append(characters, 0, _decoder.GetChars(batch.Bytes.Span, characters, flush: false));
            Interlocked.Add(ref _bytes, batch.Bytes.Length);
            return Task.CompletedTask;
        }

        public Task ExitedAsync(int exitCode) { ExitCode = exitCode; OnExit?.Invoke(exitCode); return Task.CompletedTask; }

        public Task FailedAsync(Exception exception)
        {
            Failed.TrySetResult();
            return ReferenceEquals(exception, Refuses) ? Task.CompletedTask : Task.FromException(exception);
        }

        public void Cover(bool covered) { }
    }
}
