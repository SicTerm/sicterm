namespace Sic.Core.Terminals;

/// <param name="Environment">
/// Variables set in the child on top of this process's own environment; a null value takes that variable out of what the
/// child inherits instead.
/// </param>
/// <param name="PathPrepend">
/// Folders put first on the child's PATH, before the PATH it would otherwise have: SicTerm's own <c>cli</c> folder, so the agents in
/// its panes find <c>sic</c> without the user's PATH changing. Applied when the process starts, after the environment is refreshed.
/// </param>
public sealed record TerminalLaunchRequest(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    int Columns = 120,
    int Rows = 30,
    IReadOnlyDictionary<string, string?>? Environment = null,
    IReadOnlyList<string>? PathPrepend = null);
