namespace Sic.Core.Terminals;

/// <summary>Output a program wrote, handed on in one piece with what was read in it.</summary>
/// <param name="Bytes">The output as it came; empty when only the rest has something to say. It is the pump's own memory, to be used only until the hand-over is done.</param>
/// <param name="Answers">What the program was answered to the questions in its output (<see cref="ConPtySession.TryTakeAnswer"/>).</param>
/// <param name="Events">The bell, the titles and the program's reports of itself, in the order they came.</param>
/// <param name="PasteModeChanges">How many changes of the paste mode or the screen all the output up to here held (<see cref="PasteModeScanner.Changes"/>).</param>
public readonly record struct OutputBatch(ReadOnlyMemory<byte> Bytes, IReadOnlyList<string> Answers, IReadOnlyList<TerminalOscEvent> Events, long PasteModeChanges);

/// <summary>
/// What takes a terminal's output from its one <see cref="TerminalOutputPump"/>. It is asked one thing at a time, each only once the one before is done, on
/// no thread in particular; whoever shows the output goes to the window's thread itself.
/// </summary>
public interface ITerminalOutputSink
{
    /// <summary>Done once it can take more output. The program is held up meanwhile, so it must not wait for a page nobody sees. Asked before output, not before word of anything else.</summary>
    Task ReadyAsync();

    Task TakeAsync(OutputBatch batch);

    /// <summary>
    /// The program ended, and all it wrote has been taken, or was let go after <see cref="FailedAsync"/>. Once for each run that was opened, and the last there is.
    /// </summary>
    /// <param name="exitCode"><see cref="TerminalOutputPump.NoExitCode"/> when none could be read.</param>
    Task ExitedAsync(int exitCode);

    /// <summary>The output could not be read on, or be taken. No more output comes; the program may run on, its output read for nobody, and its exit comes still, unless telling of that is what failed.</summary>
    Task FailedAsync(Exception exception);
}
