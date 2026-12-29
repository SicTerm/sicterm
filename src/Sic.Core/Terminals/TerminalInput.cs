namespace Sic.Core.Terminals;

/// <summary>How the user's input came; a click's is its completion, or the arrow keys an Alt+click sends, and an insert's is text they had put in from another pane.</summary>
public enum InputSource { Typing, Paste, Drop, Click, Insert }

/// <summary>Terminal data with its origin, or the completion of a click whose mouse reports have already been sent.</summary>
public readonly record struct TerminalInput(string Data, bool FromUser, bool Wheel = false, bool Enter = false, InputSource Source = InputSource.Typing)
{
    // The click decision comes at release, even for a program that asks for presses alone. No extra write or count.
    public static TerminalInput ProgramClick => new("", FromUser: true, Source: InputSource.Click) { CompletedClick = true };
    private bool CompletedClick { get; init; }

    /// <summary>It is in the pane's count already (<see cref="InputOwnership"/>), which took it as it was written.</summary>
    public bool Counted { get; init; }

    // Presence and pinning keep their original typing rule.
    public bool CountsForPresence => Data.Length > 0 && Data[0] != '\u001b';

    private readonly bool _fromUser = FromUser;

    /// <summary>
    /// Whether the user sent it. Never for xterm's answer to focus reporting (DECSET 1004) as the pane gains or loses the keyboard:
    /// no key sends those bytes, so they are not the user's even from a page that cannot tell input from its own replies.
    /// </summary>
    public bool FromUser { get => _fromUser && Data is not ("\u001b[I" or "\u001b[O"); init => _fromUser = value; }

    /// <summary>Whether the page sent it while it handled a key press; not so for composed or dictated text, which follows its key.</summary>
    public bool FromKey { get; init; }

    /// <summary>
    /// What kind of input it was, for the log: one of a few fixed words, how long it was in three steps, and whether a key press sent it.
    /// Never the input, nor which letter, control key or function key it was.
    /// </summary>
    public string LogKind => $"{KindWord}, {Data.Length switch { <= 1 => "1 character", <= 8 => "2 to 8 characters", _ => "over 8 characters" }}, {(FromKey ? "from a key press" : "not from a key press")}";

    /// <summary>
    /// Whether it is one of the keys a prompt is answered with, by itself: Enter, an arrow, a digit, y or n. It says nothing of there being a prompt: each of them
    /// is typed into an agent at work as well (<see cref="Teams.ChildTurns.UserInput(UserKey, Func{bool})"/>). Escape is none of them: with no prompt it stops the agent's turn.
    /// </summary>
    public bool MayAnswer => FromUser && !Wheel && Source == InputSource.Typing
        && (Data is ['\r'] or [>= '0' and <= '9'] or ['y' or 'Y' or 'n' or 'N'] || Data.Length > 1 && KindWord == "arrow");

    private string KindWord
    {
        get
        {
            if (Data == "\r") return "Enter";
            if (Data == "\u001b") return "Escape";
            if (Data.Length == 1 && char.IsControl(Data[0])) return "control key";
            if (Data.Length == 0 || Data[0] != '\u001b') return "text";
            // ESC O and a letter, or ESC [, numbers and a last character: a tilde's first number, or the letter, says which key.
            if (Data.Length < 3 || Data[1] is not ('[' or 'O') || Data.AsSpan(2, Data.Length - 3).ContainsAnyExcept("0123456789;")) return "other sequence";
            var number = Data.AsSpan(2, Data.Length - 3);
            if (number.IndexOf(';') is >= 0 and var end) number = number[..end];
            return Data[^1] switch
            {
                >= 'A' and <= 'D' => "arrow",
                >= 'P' and <= 'S' => "function key",
                'H' or 'F' => "navigation key",
                '~' when int.TryParse(number, out var key) => key switch { >= 1 and <= 8 => "navigation key", >= 11 and <= 34 => "function key", _ => "other sequence" },
                _ => "other sequence"
            };
        }
    }

    /// <summary>Everything the user sent to the program, motion, drag and wheel-generated arrows included.</summary>
    public bool IsUserInput => FromUser && Data.Length > 0;

    /// <summary>
    /// Input that can change what is typed in the program's input box: keys, pastes and drops, and the arrows a wheel makes for a
    /// program that asked for no mouse reports, which can recall an earlier prompt as the arrow keys do. A mouse report (hovering,
    /// scrolling, selecting, clicking to focus) cannot.
    /// </summary>
    public bool TouchesDraft => IsUserInput && !Data.StartsWith("\u001b[<", StringComparison.Ordinal);

    /// <summary>Keys, pastes, drops and completed program clicks take control (a sub-agent's click only during a send, <see cref="Teams.TeamPolicy.InputCounts"/>). Browsing and selection leave it with the lead.</summary>
    public bool TakesControl => CompletedClick || (TouchesDraft && !Wheel);
}

/// <summary>What is known of a key as it is pressed, all of one moment, for whose it is (<see cref="Teams.ChildTurns.UserInput(UserKey, Func{bool})"/>) and for whether an Enter sent a request.</summary>
/// <param name="MayAnswer">It is one of the keys a prompt is answered with, and nothing else stands in the line it goes to (<see cref="UserSubmissions.MayAnswer"/>).</param>
/// <param name="Prompt">What the program had said of its own state (<see cref="OutputWatch.Prompt"/>); null where that is not known.</param>
/// <param name="Run">The run of the pane it was pressed in.</param>
/// <param name="Session">The conversation the pane was in; null while that is not known.</param>
public readonly record struct UserKey(bool MayAnswer = false, PromptSnapshot? Prompt = null, long Run = 0, string? Session = null)
{
    /// <summary>Whether the program waits for the user, by its own report; null when it has said nothing.</summary>
    public bool? Waits => Prompt is { State: not null } prompt ? prompt.Waits : null;
}

/// <summary>
/// One pane's input that can touch its draft (<see cref="TerminalInput.TouchesDraft"/>), across process restarts. Mouse reports are
/// not counted. Safe from any thread.
/// </summary>
public sealed class InputOwnership
{
    private long _count;
    public long Count => Volatile.Read(ref _count);

    private long _escapeAt;
    /// <summary>When the user last pressed Escape by itself; null when they have not.</summary>
    public DateTimeOffset? EscapeAt => Volatile.Read(ref _escapeAt) is > 0 and var at ? new DateTimeOffset(at, TimeSpan.Zero) : null;

    /// <param name="at">When it was sent; null for now.</param>
    public bool Record(TerminalInput input, DateTimeOffset? at = null)
    {
        if (!input.TouchesDraft || input.Counted) return false;
        if (input.Data == "\u001b") Volatile.Write(ref _escapeAt, (at ?? DateTimeOffset.UtcNow).UtcTicks);
        Interlocked.Increment(ref _count);
        return true;
    }
}
