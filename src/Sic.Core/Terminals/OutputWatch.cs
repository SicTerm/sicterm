using Sic.Core.Agents;
using Sic.Core.Appearance;

namespace Sic.Core.Terminals;

/// <summary>How a paste stands right before it is written (<see cref="OutputWatch.Standing"/>).</summary>
public enum PasteStanding
{
    Stands,
    /// <summary>The program waits for the user.</summary>
    Waits,
    /// <summary>It was made for another run or conversation of the pane, or for the program as it was before.</summary>
    Changed
}

/// <summary>
/// What a program's output says, taken in as it is read from the pseudoconsole and before anything waits for it. The page may hold up the output it is
/// given, and so may the window's thread: whoever presses a key on what the program last said asks here (<see cref="AgentExit"/>), and what the program
/// asks is answered from here, since it soon stops listening (Codex after 250 ms) and takes what comes later for typed text.
/// </summary>
/// <param name="palette">The terminal's colors, which the program is told when it asks.</param>
public sealed class OutputWatch(TerminalPalette palette)
{
    private readonly TerminalOscScanner _scanner = new();
    private readonly PasteModeScanner _pasteModes = new();
    private readonly List<TerminalOscEvent> _found = [];
    private readonly TerminalColors _colors = new(() => palette);
    private volatile DrawnText? _drawn;
    private volatile bool _waits, _held;

    /// <summary>Given all output while it is set.</summary>
    public DrawnText? Drawn { get => _drawn; set => _drawn = value; }

    /// <summary>Whether the program's newest report of its own state (OSC 7501) is that it waits for the user. A report of a part of its work says nothing of that.</summary>
    public bool Waits => _waits;

    /// <summary>Whether there may be output that nothing has read, since what was read before it has no room yet.</summary>
    public bool Held { get => _held; internal set => _held = value; }

    private long _pasteModeChanges;

    /// <summary>
    /// <see cref="PasteModeScanner.Changes"/> of all output read, from any thread. It is up before anyone is handed the output that raised it, so
    /// whoever has counted as many in what it was given has been given every change.
    /// </summary>
    public long PasteModeChanges => Volatile.Read(ref _pasteModeChanges);

    /// <summary>
    /// Whether a paste made for the program as it was after <paramref name="changes"/> of those is still made for it as it is, by all output read and with
    /// none waiting to be. From any thread.
    /// </summary>
    public bool StillTakes(long changes) => !Held && PasteModeChanges == changes;

    /// <summary>Whether a paste made for the program as it was may be written now: the last look, right before the first byte. From any thread.</summary>
    /// <param name="changes">As for <see cref="StillTakes"/>.</param>
    /// <param name="current">Whether the pane is in the run and the conversation still that the paste was allowed for. Asked on this thread, so it reads only what any thread may.</param>
    public PasteStanding Standing(long changes, Func<bool> current) => !current() ? PasteStanding.Changed : Waits ? PasteStanding.Waits : StillTakes(changes) ? PasteStanding.Stands : PasteStanding.Changed;

    /// <summary>Given the answer to each question the output asks of the terminal: whether it reads OSC 7501, and its text and background color. It must not wait.</summary>
    internal Action<string>? Answer { get; set; }

    /// <summary>By one thread, in the order the output came.</summary>
    public void Add(ReadOnlySpan<byte> output)
    {
        _scanner.Scan(output, _found);
        _pasteModes.Scan(output);
        Volatile.Write(ref _pasteModeChanges, _pasteModes.Changes);
        foreach (var item in _found)
            switch (item.Kind)
            {
                case TerminalOscEventKind.ProgramStatusReport when ProgramStatus.Parse(item.Value) is { Id: null } status: _waits = status.State == ProgramState.Blocked; break;
                case TerminalOscEventKind.ProgramStatusQuery: Answer?.Invoke(TerminalOscScanner.ProgramStatusQueryResponse); break;
                case TerminalOscEventKind.Colors: foreach (var answer in _colors.Take(item.Value)) Answer?.Invoke(answer); break;
            }
        _found.Clear();
        _drawn?.Add(output);
    }
}
