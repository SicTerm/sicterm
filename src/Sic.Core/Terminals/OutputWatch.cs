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
/// What the program last said of its own state (OSC 7501), as one value that never changes: a key is judged by the one there was as it was pressed. Each
/// report has a number, and each prompt one of its own, so two looks tell whether it is the same prompt still.
/// </summary>
/// <param name="Version">How many reports of its own state there were, this one included; 0 before the first.</param>
/// <param name="Prompt">How many times it began to wait for the user: with <see cref="Waits"/>, the number of the prompt it waits on.</param>
/// <param name="State">Null before the first report.</param>
/// <param name="Kind">What it waits for, when it said so.</param>
public sealed record PromptSnapshot(long Version = 0, long Prompt = 0, ProgramState? State = null, string? Kind = null)
{
    public static PromptSnapshot None { get; } = new();

    /// <summary>Whether it waits for the user.</summary>
    public bool Waits => State == ProgramState.Blocked;

    /// <summary>Whether it waits for a permission, or does not say for what: an Enter may allow something then.</summary>
    public bool AsksPermission => Waits && Kind is null or "permission";

    /// <summary>After one more report. A prompt said again is the same one; one of another kind is not.</summary>
    public PromptSnapshot After(ProgramStatus status) => new(Version + 1,
        status.State == ProgramState.Blocked && !(Waits && Kind == status.Kind) ? Prompt + 1 : Prompt, status.State, status.State == ProgramState.Blocked ? status.Kind : null);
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
    private volatile DrawnText? _drawn, _screen;
    private volatile bool _held;
    private volatile PromptSnapshot _prompt = PromptSnapshot.None;

    /// <summary>Given all output while it is set.</summary>
    public DrawnText? Drawn { get => _drawn; set => _drawn = value; }

    /// <summary>The same for whoever follows the program's screen for as long as it runs (<see cref="Teams.AgyQuotaWatch"/>): an exit has <see cref="Drawn"/> to itself.</summary>
    public DrawnText? Screen { get => _screen; set => _screen = value; }

    /// <summary>
    /// The program's newest report of its own state, from any thread. It is up before the output that held the report is handed on, so it is never behind what
    /// the window was told, and is ahead of it while the window's thread is busy. A report of a part of its work says nothing of that.
    /// </summary>
    public PromptSnapshot Prompt => _prompt;

    /// <summary>Whether the program's newest report of its own state (OSC 7501) is that it waits for the user.</summary>
    public bool Waits => _prompt.Waits;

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
                case TerminalOscEventKind.ProgramStatusReport when ProgramStatus.Parse(item.Value) is { Id: null } status: _prompt = _prompt.After(status); break;
                case TerminalOscEventKind.ProgramStatusQuery: Answer?.Invoke(TerminalOscScanner.ProgramStatusQueryResponse); break;
                case TerminalOscEventKind.Colors: foreach (var answer in _colors.Take(item.Value)) Answer?.Invoke(answer); break;
            }
        _found.Clear();
        _drawn?.Add(output);
        _screen?.Add(output);
    }
}
