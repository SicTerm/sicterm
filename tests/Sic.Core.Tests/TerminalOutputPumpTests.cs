using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>All of a program's output, in order, and its exit after it, whatever the pane shows meanwhile.</summary>
public sealed class TerminalOutputPumpTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task WhatComesBeforeItIsOpenedWaits_AndTheExitComesLast()
    {
        var (source, sink) = (new Source(), new Sink());
        var pump = new TerminalOutputPump(sink);
        source.Write("first ");
        source.Write("words");
        source.End(3);
        var run = source.RunAsync(pump);
        await Task.Delay(50);
        // Written and over before anybody was ready for it.
        Assert.False(run.IsCompleted);
        Assert.Empty(sink.Told);
        pump.Open();
        await run.WaitAsync(Budget);
        Assert.Equal("first words", sink.Text);
        Assert.Equal(3, sink.ExitCode);
        Assert.Equal("exit", sink.Told[^1]);
        Assert.Equal(11, pump.HandedOn);
    }

    [Fact]
    public async Task OneGivenUpBeforeItWasOpenedSaysNothing()
    {
        var (source, sink) = (new Source(), new Sink());
        var pump = new TerminalOutputPump(sink);
        source.Write("words");
        source.End(0);
        var run = source.RunAsync(pump);
        pump.Abandon();
        await run.WaitAsync(Budget);
        // Too late now.
        pump.Open();
        Assert.Empty(sink.Told);
    }

    [Fact]
    public async Task OneGivenUpOnceItWasOpenedGoesOnToItsEnd()
    {
        var (source, sink) = (new Source(), new Sink());
        var pump = new TerminalOutputPump(sink);
        var run = source.RunAsync(pump);
        pump.Open();
        pump.Abandon();
        source.Write("words");
        source.End(0);
        await run.WaitAsync(Budget);
        Assert.Equal("words", sink.Text);
        Assert.Equal(0, sink.ExitCode);
    }

    [Fact]
    public async Task WhatArrivesWhileOneIsTakenGoesInTheNextUpToTheLimit()
    {
        const int Read = 10_000, Reads = 60;
        var (source, sink) = (new Source(), new Sink { Held = new() });
        var pump = new TerminalOutputPump(sink);
        var run = source.RunAsync(pump);
        pump.Open();
        source.Write(new byte[1]);
        await sink.Asked.Task.WaitAsync(Budget);
        for (var read = 0; read < Reads; read++) source.Write(new byte[Read]);
        source.End(0);
        sink.Held!.SetResult();
        await run.WaitAsync(Budget);
        Assert.Equal(1 + Read * Reads, sink.Sizes.Sum());
        Assert.Equal(1, sink.Sizes[0]);
        // Each is filled to the limit, with the read that reached it whole.
        const int Full = (TerminalOutputPump.BatchLimit + Read - 1) / Read * Read;
        Assert.All(sink.Sizes.Skip(1).SkipLast(1), size => Assert.Equal(Full, size));
        Assert.InRange(sink.Sizes[^1], 1, Full);
    }

    [Fact]
    public async Task WhatIsReadInTheOutputGoesWithIt_AndAQuestionAnsweredAlreadyIsNoEvent()
    {
        var (source, sink) = (new Source(), new Sink());
        var pump = new TerminalOutputPump(sink);
        source.Answers.Enqueue("an answer");
        // Cut in the middle of the title.
        source.Write("one\a\e]0;A ti");
        source.Write("tle\a\e]7501;?\a\e]11;?\a\e]7501;state=working\a\e[?2004h");
        source.End(0);
        var run = source.RunAsync(pump);
        pump.Open();
        await run.WaitAsync(Budget);
        Assert.Equal([TerminalOscEventKind.Bell, TerminalOscEventKind.TitleChanged, TerminalOscEventKind.ProgramStatusReport], sink.Events.Select(item => item.Kind));
        Assert.Equal("A title", sink.Events[1].Value);
        Assert.Equal(["an answer"], sink.Answered);
        Assert.Equal(1, sink.PasteModeChanges);
        // None of it is taken out of the stream.
        Assert.Equal("one\a\e]0;A title\a\e]7501;?\a\e]11;?\a\e]7501;state=working\a\e[?2004h", sink.Text);
    }

    [Fact]
    public async Task AnAnswerWithNoOutputWaitsForNoPage()
    {
        var (source, sink) = (new Source(), new Sink { Held = new() });
        var pump = new TerminalOutputPump(sink);
        source.Answers.Enqueue("an answer");
        source.Write(Array.Empty<byte>());
        // Nothing at all to say.
        source.Write(Array.Empty<byte>());
        source.End(0);
        var run = source.RunAsync(pump);
        pump.Open();
        await run.WaitAsync(Budget);
        Assert.False(sink.Asked.Task.IsCompleted);
        Assert.Equal(["an answer"], sink.Answered);
        Assert.Equal(["take", "exit"], sink.Told);
    }

    [Fact]
    public async Task OutputThatCannotBeTakenIsAFailure_AndTheExitComesAfterIt()
    {
        var (source, sink) = (new Source(), new Sink { Refuses = new InvalidOperationException("no") });
        var pump = new TerminalOutputPump(sink);
        source.Write("words");
        source.End(0);
        var run = source.RunAsync(pump);
        pump.Open();
        await run.WaitAsync(Budget);
        Assert.Same(sink.Refuses, sink.Failure);
        Assert.Equal(["failure", "exit"], sink.Told);
        Assert.Equal(0, sink.ExitCode);
        Assert.Equal(0, pump.HandedOn);
    }

    /// <summary>The program ended all the same, and whoever goes by its end is told of it.</summary>
    [Fact]
    public async Task AnExitWhoseCodeCouldNotBeReadIsToldWithoutOne()
    {
        var (source, sink) = (new Source(), new Sink());
        var run = source.RunAsync(Opened(sink));
        source.Write("words");
        source.Lose(new IOException("gone"));
        await run.WaitAsync(Budget);
        Assert.Equal(["take", "failure", "exit"], sink.Told);
        Assert.IsType<IOException>(sink.Failure);
        Assert.Equal(TerminalOutputPump.NoExitCode, sink.ExitCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheExitIsToldOnce_WhenTellingItIsWhatFailsToo(bool outputFailed)
    {
        var wrong = new InvalidOperationException("no window");
        var (source, sink) = (new Source(), new Sink { Refuses = outputFailed ? new InvalidOperationException("no") : null, ExitFails = wrong });
        source.Write("words");
        source.End(2);
        var run = source.RunAsync(Opened(sink));
        if (outputFailed) Assert.Same(wrong, await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(Budget)));
        else await run.WaitAsync(Budget);
        Assert.Single(sink.Told, "exit");
        Assert.Same(outputFailed ? sink.Refuses : wrong, sink.Failure);
    }

    /// <summary>The program writes on, far more than there is room for: it is not held up, the sink is told of the failure at once and of the exit once it comes, and the pump is done only then.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterASinkFailedTheProgramWritesOnAndThePumpEndsWithIt(bool slow)
    {
        var (source, sink) = (new Source(), new Sink { Refuses = new InvalidOperationException("no"), Hears = slow ? new() : null });
        var pump = new TerminalOutputPump(sink);
        var run = source.RunAsync(pump);
        pump.Open();
        var writing = Task.Run(async () => { for (var chunk = 0; chunk < 2000; chunk++) await source.WriteAsync(new byte[64]); });
        // Before the sink has even taken in that it failed.
        await writing.WaitAsync(Budget);
        sink.Hears?.SetResult();
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        Assert.Equal(["failure"], sink.Told);
        source.End(4);
        await run.WaitAsync(Budget);
        Assert.Same(sink.Refuses, sink.Failure);
        Assert.Equal(["failure", "exit"], sink.Told);
        Assert.Equal(4, sink.ExitCode);
        Assert.Equal(0, pump.HandedOn);
    }

    [Fact]
    public async Task OneGivenUpIsNotOverBeforeItsProgramIs()
    {
        var (source, sink) = (new Source(), new Sink());
        var pump = new TerminalOutputPump(sink);
        var run = source.RunAsync(pump);
        pump.Abandon();
        for (var chunk = 0; chunk < 500; chunk++) await source.WriteAsync(new byte[64]).AsTask().WaitAsync(Budget);
        Assert.False(run.IsCompleted);
        source.End(0);
        await run.WaitAsync(Budget);
        Assert.Empty(sink.Told);
    }

    [Fact]
    public async Task OutputThatBreaksOffIsAFailureOnceWhatCameBeforeWasTaken()
    {
        var (source, sink) = (new Source(), new Sink());
        var pump = new TerminalOutputPump(sink);
        source.Write("words");
        source.Break(new IOException("gone"));
        var run = source.RunAsync(pump);
        pump.Open();
        await run.WaitAsync(Budget);
        Assert.Equal("words", sink.Text);
        Assert.IsType<IOException>(sink.Failure);
        Assert.Equal(["take", "failure", "exit"], sink.Told);
        Assert.Equal(1, sink.ExitCode);
    }

    /// <summary>
    /// A pane whose view changes a hundred times over a program that writes without a pause. The page under the app view is given every byte in order, and
    /// acknowledges it, as it does when it is seen; the view is no part of the run, which stays the one it was.
    /// </summary>
    [Fact]
    public async Task AHundredChangesOfTheViewLoseNoByteAndMakeNoNewRun()
    {
        const int Flips = 100;
        var tracker = new SessionRunTracker("pane", "a session");
        var run = tracker.BeginRun();
        var stamp = tracker.CurrentStamp;
        var (source, page) = (new Source(), new Page());
        var (layers, app) = (new PaneLayers(), new Layer());
        layers.Mount(page);
        layers.Offer(app);
        var pump = new TerminalOutputPump(page);
        var pumping = source.RunAsync(pump);
        pump.Open();
        using var written = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var length = 0L;
        var flipped = 0;
        var writing = Task.Run(async () =>
        {
            var random = new Random(4711);
            while (Volatile.Read(ref flipped) == 0)
            {
                var chunk = new byte[random.Next(1, 8192)];
                random.NextBytes(chunk);
                written.AppendData(chunk);
                length += chunk.Length;
                await source.WriteAsync(chunk);
            }
            source.End(0);
        });
        using var late = new CancellationTokenSource(Budget);
        try
        {
            for (var flip = 1; flip <= Flips; flip++)
            {
                Assert.True(layers.Show(flip % 2 == 1 ? ViewMode.App : ViewMode.Terminal));
                Assert.Equal(flip % 2 == 1, page.Covered);
                Assert.Equal(flip % 2 == 0, app.Covered);
                // Output goes on in each view.
                for (var was = pump.HandedOn; pump.HandedOn == was;) await Task.Delay(1, late.Token);
            }
        }
        finally { Volatile.Write(ref flipped, 1); }
        await writing.WaitAsync(Budget);
        await pumping.WaitAsync(Budget);
        Assert.Equal((length, length), (pump.HandedOn, page.Length));
        Assert.Equal(written.GetHashAndReset(), page.Hash());
        Assert.Null(page.Failure);
        Assert.Equal(0, page.ExitCode);
        Assert.Equal(Flips / 2, page.TimesCovered);
        Assert.True(tracker.IsCurrent(run) && tracker.IsCurrent(stamp));
    }

    private static TerminalOutputPump Opened(ITerminalOutputSink sink)
    {
        var pump = new TerminalOutputPump(sink);
        pump.Open();
        return pump;
    }

    /// <summary>A program made up of what a test has it write, with as much room for it as a pseudoconsole's session has.</summary>
    private sealed class Source
    {
        private readonly Channel<byte[]> _output = Channel.CreateBounded<byte[]>(128);
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Queue<string> Answers { get; } = new();

        public void Write(string text) => Write(Encoding.UTF8.GetBytes(text));
        public void Write(byte[] chunk) => Assert.True(_output.Writer.TryWrite(chunk));
        public ValueTask WriteAsync(byte[] chunk) => _output.Writer.WriteAsync(chunk);
        public void End(int code) { _output.Writer.Complete(); _exit.SetResult(code); }
        public void Lose(Exception exception) { _output.Writer.Complete(); _exit.SetException(exception); }
        public void Break(Exception exception) { _output.Writer.Complete(exception); _exit.SetResult(1); }
        public Task RunAsync(TerminalOutputPump pump) => pump.RunAsync(_output.Reader, () => Answers.TryDequeue(out var answer) ? answer : null, _exit.Task);
    }

    private sealed class Sink : ITerminalOutputSink
    {
        private readonly List<byte> _bytes = [];

        /// <summary>What it was told, in order.</summary>
        public List<string> Told { get; } = [];
        public List<int> Sizes { get; } = [];
        public List<TerminalOscEvent> Events { get; } = [];
        public List<string> Answered { get; } = [];
        public long PasteModeChanges { get; private set; }
        public int? ExitCode { get; private set; }
        public Exception? Failure { get; private set; }
        public Exception? Refuses { get; init; }
        public Exception? ExitFails { get; init; }
        /// <summary>Is not done with hearing of a failure until this is.</summary>
        public TaskCompletionSource? Hears { get; init; }
        /// <summary>Takes nothing until this is done.</summary>
        public TaskCompletionSource? Held { get; init; }
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Text => Encoding.UTF8.GetString([.. _bytes]);

        public Task ReadyAsync()
        {
            Asked.TrySetResult();
            return Held?.Task ?? Task.CompletedTask;
        }

        public Task TakeAsync(OutputBatch batch)
        {
            if (Refuses is { } refusal) return Task.FromException(refusal);
            Told.Add("take");
            _bytes.AddRange(batch.Bytes.ToArray());
            Sizes.Add(batch.Bytes.Length);
            Events.AddRange(batch.Events);
            Answered.AddRange(batch.Answers);
            PasteModeChanges = batch.PasteModeChanges;
            return Task.CompletedTask;
        }

        public Task ExitedAsync(int exitCode) { Told.Add("exit"); ExitCode = exitCode; return ExitFails is { } wrong ? Task.FromException(wrong) : Task.CompletedTask; }
        public Task FailedAsync(Exception exception) { Told.Add("failure"); Failure = exception; return Hears?.Task ?? Task.CompletedTask; }
    }

    private class Layer : IPaneLayer
    {
        public bool Covered { get; private set; }
        public int TimesCovered { get; private set; }

        public void Cover(bool covered)
        {
            if (covered && !Covered) TimesCovered++;
            Covered = covered;
        }
    }

    /// <summary>A terminal's page: each message is parsed a little later, in order, and acknowledged then.</summary>
    private sealed class Page : Layer, ITerminalOutputSink
    {
        private readonly OutputCredits _credits = new();
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private Task _parsing = Task.CompletedTask;

        public long Length { get; private set; }
        public int? ExitCode { get; private set; }
        public Exception? Failure { get; private set; }
        public byte[] Hash() => _hash.GetHashAndReset();

        public Task ReadyAsync() => _credits.TakeAsync(() => true);

        public Task TakeAsync(OutputBatch batch)
        {
            var message = batch.Bytes.ToArray();
            _parsing = ParseAsync(_parsing, message);
            return Task.CompletedTask;
        }

        private async Task ParseAsync(Task before, byte[] message)
        {
            await before.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            _hash.AppendData(message);
            Length += message.Length;
            _credits.Acknowledge();
        }

        public async Task ExitedAsync(int exitCode) { await _parsing; ExitCode = exitCode; }
        public Task FailedAsync(Exception exception) { Failure = exception; return Task.CompletedTask; }
    }
}
