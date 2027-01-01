namespace Sic.Core.Terminals;

/// <param name="Environment">
/// Variables set in the child on top of this process's own environment; a null value takes that variable out of what the
/// child inherits instead.
/// </param>
/// <param name="PathPrepend">
/// Folders put first on the child's PATH, before the PATH it would otherwise have: SicTerm's own <c>cli</c> folder, so the agents in
/// its panes find <c>sic</c> without the user's PATH changing. Applied when the process starts, after the environment is refreshed.
/// </param>
/// <param name="Tool">
/// The agent tool the request starts (<c>claude</c>, <c>grok</c>, ...), as its definition names it; null for a plain shell. A pane
/// asks that tool to exit, whatever id its definition has.
/// </param>
/// <param name="Light">
/// Whether the terminal is light (<see cref="Appearance.TerminalBackground"/>), as its program is told: everything that shows or
/// says the terminal's colors goes by this for as long as the process runs.
/// </param>
public sealed record TerminalLaunchRequest(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    int Columns = 120,
    int Rows = 30,
    IReadOnlyDictionary<string, string?>? Environment = null,
    IReadOnlyList<string>? PathPrepend = null,
    string? Tool = null,
    bool Light = false)
{
    /// <summary>The run the start was prepared as (<see cref="Sessions.Runtime.SessionRunTracker.ReserveRun"/>), where something was made for it ahead of its process; null when nothing was.</summary>
    public Sessions.Runtime.RunKey? Run { get; init; }

    /// <summary>
    /// Whether this is started only while YOLO mode is on, settled as its arguments were made. The last question before the process (<see cref="Agents.YoloLaunch.Begin"/>) goes by this and never by the
    /// pane, which can be linked to another conversation, and lose its YOLO, while the arguments wait.
    /// </summary>
    public bool NeedsYolo { get; init; }

    /// <summary>The terminal's one palette.</summary>
    public Appearance.TerminalPalette Palette => Light ? Appearance.ThemeCatalog.LightTerminal : Appearance.ThemeCatalog.Terminal;
}
