namespace Sic.Core.Terminals;

/// <summary>What a program last put on the clipboard for the user, and the pane's count of input then (<see cref="InputOwnership.Count"/>).</summary>
public sealed record ProgramCopy(string Text, long Input);

/// <summary>
/// The text the user has picked in a terminal, for the menu's Copy, Insert selection into and Consult alike. It is the terminal's own
/// selection, or, after a drag that a program with the mouse took (Claude Code, Codex), what that program copied for it (OSC 52).
/// </summary>
public static class PickedText
{
    /// <summary>
    /// What is kept of a program's copy as picked text: nothing of one that followed no key or click in its pane
    /// (<see cref="ClipboardText.Unasked"/>), whether or not Settings lets it onto the clipboard, since anything a pane prints can make one.
    /// </summary>
    public static ProgramCopy? OfProgram(string text, TimeSpan? sinceAction, long input) => ClipboardText.Unasked(sinceAction) || text.Length == 0 ? null : new(text, input);

    /// <summary>
    /// The program's copy while it is still what the user picked: it has copied since the last press of the left button, and nothing has been typed
    /// since. What it was made of is hardly on the screen after that, and the user has gone on.
    /// </summary>
    /// <param name="programCopied">Whether the program has copied since the last press of the left button.</param>
    /// <param name="input">The pane's count of input now.</param>
    public static string? Fresh(bool programCopied, ProgramCopy? copy, long input) => programCopied && copy is not null && copy.Input == input ? copy.Text : null;

    /// <summary>The picked text; empty when there is none. With a selection it is that or nothing: a program's copy never stands in for one that is lost.</summary>
    /// <param name="selected">Whether the terminal had a selection of the user's, never the one find holds on its match.</param>
    /// <param name="programCopy">The program's copy, if it is <see cref="Fresh"/>.</param>
    public static string Of(bool selected, string? selection, string? programCopy) => selected ? selection ?? "" : programCopy ?? "";
}
