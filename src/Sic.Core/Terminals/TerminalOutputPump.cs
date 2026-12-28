using System.Buffers;
using System.Threading.Channels;

namespace Sic.Core.Terminals;

/// <summary>
/// Hands a program's output on, in order and all of it, and its exit after the last of it. There is one for each run, with the sink it is made with before
/// there is a process, so neither the first output nor an exit at once is missed. Which view the pane shows is nothing it knows of.
/// </summary>
public sealed class TerminalOutputPump(ITerminalOutputSink sink)
{
    /// <summary>
    /// The most output one hand-over carries, give or take the last read. An agent redrawing its whole screen writes hundreds of kilobytes a
    /// second; each hand-over is a trip through the UI thread and the browser's message channel, so what arrives while the
    /// page takes one goes in the next as a single message, up to this much, rather than a message per pipe read.
    /// </summary>
    public const int BatchLimit = 128 * 1024;

    /// <summary>The exit code told for a program that has ended when none could be read.</summary>
    public const int NoExitCode = -1;

    private readonly TaskCompletionSource<bool> _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _handedOn;

    /// <summary>How many bytes of output the sink has taken.</summary>
    public long HandedOn => Interlocked.Read(ref _handedOn);

    /// <summary>The sink is ready for the first of it. Until then the output waits, and past what there is room for the program does too; nothing is lost.</summary>
    public void Open() => _open.TrySetResult(true);

    /// <summary>The run is given up. One never opened then ends without a word to the sink; one that was opened goes on to its end.</summary>
    public void Abandon() => _open.TrySetResult(false);

    /// <summary>
    /// Runs until the program has ended and its exit has been told, once, whatever became of the output: more than the page goes by it. After a failure, which is
    /// told at once, or for a run given up, which is told of nothing, the output is read on and let go, so a program that still writes is not held up for
    /// good, and this is never done before the program is. Called once.
    /// </summary>
    /// <param name="takeAnswer">The next answer the program was given; null when there is none.</param>
    /// <param name="exit">The exit code, known once the output has ended.</param>
    public async Task RunAsync(ChannelReader<byte[]> output, Func<string?> takeAnswer, Task<int> exit)
    {
        if (!await _open.Task.ConfigureAwait(false))
        {
            await LetGoAsync(output, takeAnswer, exit).ConfigureAwait(false);
            return;
        }
        var text = new ArrayBufferWriter<byte>(16384);
        // Read without changing the stream; the page reports none of it.
        var scanner = new TerminalOscScanner();
        var pasteModes = new PasteModeScanner();
        var found = new List<TerminalOscEvent>();
        var told = false;
        try
        {
            while (await output.WaitToReadAsync().ConfigureAwait(false))
            {
                while (text.WrittenCount < BatchLimit && output.TryRead(out var chunk))
                {
                    scanner.Scan(chunk, found);
                    pasteModes.Scan(chunk);
                    text.Write(chunk);
                }
                // A program asking whether the terminal reads OSC 7501 (Claude Code, Antigravity) reports only once answered, and Codex asks
                // for the terminal's colors as it starts. The session answered as it read the question (OutputWatch), without waiting for
                // the window or a page that may be hidden or not loaded; what it answered is only told of here.
                List<string> answers = [];
                while (takeAnswer() is { } answer) answers.Add(answer);
                TerminalOscEvent[] events = found.Count == 0 ? []
                    : [.. found.Where(item => item.Kind is not (TerminalOscEventKind.ProgramStatusQuery or TerminalOscEventKind.Colors))];
                found.Clear();
                if (text.WrittenCount == 0 && events.Length == 0 && answers.Count == 0) continue;
                if (text.WrittenCount > 0) await sink.ReadyAsync().ConfigureAwait(false);
                await sink.TakeAsync(new(text.WrittenMemory, answers, events, pasteModes.Changes)).ConfigureAwait(false);
                Interlocked.Add(ref _handedOn, text.WrittenCount);
                text.ResetWrittenCount();
            }
            var code = await exit.ConfigureAwait(false);
            told = true;
            await sink.ExitedAsync(code).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // At once, not after: the sink may take its time, and the program waits for room as soon as nobody reads.
            var rest = LetGoAsync(output, takeAnswer, exit);
            try { await sink.FailedAsync(exception).ConfigureAwait(false); }
            finally
            {
                await rest.ConfigureAwait(false);
                // Not a second time when that was what failed.
                if (!told) await sink.ExitedAsync(exit.IsCompletedSuccessfully ? exit.Result : NoExitCode).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Reads what is left for nobody, until the program has ended.</summary>
    private static async Task LetGoAsync(ChannelReader<byte[]> output, Func<string?> takeAnswer, Task<int> exit)
    {
        try
        {
            while (await output.WaitToReadAsync().ConfigureAwait(false))
            {
                while (output.TryRead(out _)) { }
                while (takeAnswer() is not null) { }
            }
        }
        // It broke off: there is no more of it.
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
        await ((Task)exit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
