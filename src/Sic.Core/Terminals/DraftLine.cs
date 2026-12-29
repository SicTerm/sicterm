using System.Globalization;

namespace Sic.Core.Terminals;

/// <summary>What an Enter submitted, as far as the user's own keys tell (<see cref="DraftLine"/>).</summary>
public enum DraftSubmit
{
    /// <summary>An empty line: no request.</summary>
    Empty,
    /// <summary>A line of text the user typed or pasted: a request.</summary>
    Text,
    /// <summary>
    /// A line whose content the keys do not tell: one recalled from the agent's history (Up or Down), or a command line starting
    /// with "/", which the agent may run itself with no request at all. A request only once the agent shows one (work, or a
    /// message of the user's in its transcript).
    /// </summary>
    Uncertain
}

/// <summary>
/// The shape of the line an agent's input box holds, as the user's own keys tell it, never its text: how many characters (text
/// elements, so an emoji is one), where the cursor stands, which characters are spaces (for Ctrl+W), whether it began with "/",
/// and whether a line was recalled from history. Typing and pasting insert at the cursor; Backspace and Delete remove one;
/// Left, Right, Home and End move; Ctrl+U, Ctrl+K and Ctrl+W delete as readline does, Ctrl+C clears. Clicks, Escape and other
/// keys change nothing. An approximation of the box, never read from the screen. Only for an agent's pane (<see cref="ForTool"/>).
/// </summary>
public sealed class DraftLine
{
    /// <summary>For each character of the line, whether it is a space; its count is the line's length. Nothing of the text is kept.</summary>
    private readonly List<bool> _spaces = [];
    private int _cursor;
    private bool _slash;
    private bool _recalled;
    private bool _pasting;

    /// <summary>A line for an agent's pane; none for a shell's, whose input is never followed.</summary>
    public static DraftLine? ForTool(string tool) => tool == "shell" ? null : new DraftLine();

    /// <summary>The line holds characters the user typed or pasted.</summary>
    public bool HasText => _spaces.Count > 0;

    /// <summary>How many characters it holds.</summary>
    public int Length => _spaces.Count;

    /// <summary>
    /// One input of the user's, as sent to the terminal (<see cref="TerminalInput.Data"/>). With <paramref name="enter"/>, it ends
    /// with the line's submission (a trailing carriage return or line feed is that Enter, not text): what was submitted, and the
    /// line is empty after it. <see cref="DraftSubmit.Empty"/> for any other input.
    /// </summary>
    public DraftSubmit Feed(string data, bool enter = false)
    {
        var text = enter ? data.TrimEnd('\r', '\n') : data;
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (character == '\u001b')
            {
                index = Escape(text, index) + 1;
                continue;
            }
            if (_pasting || !char.IsControl(character) || character == '\t')
            {
                // One text element at a time: a surrogate pair, or a character with its combining marks, is one character.
                var element = StringInfo.GetNextTextElementLength(text, index);
                if (_pasting && char.IsControl(character) && character is not ('\r' or '\n' or '\t')) { index += element; continue; }
                if (_spaces.Count == 0 && character == '/') _slash = true;
                _spaces.Insert(_cursor++, char.IsWhiteSpace(character));
                index += element;
                continue;
            }
            switch (character)
            {
                case '\u007f' or '\b':
                    if (_cursor > 0) _spaces.RemoveAt(--_cursor);
                    break;
                case '\u0015': _spaces.RemoveRange(0, _cursor); _cursor = 0; break;
                case '\u000b': _spaces.RemoveRange(_cursor, _spaces.Count - _cursor); break;
                case '\u0003': _spaces.Clear(); _cursor = 0; _recalled = false; break;
                case '\u0017': DeleteWord(); break;
                case '\u0001': _cursor = 0; break;
                case '\u0005': _cursor = _spaces.Count; break;
            }
            index++;
        }
        if (_spaces.Count == 0) _slash = false;
        if (!enter) return DraftSubmit.Empty;
        var submitted = _slash || (_recalled && _spaces.Count == 0) ? DraftSubmit.Uncertain : _spaces.Count > 0 ? DraftSubmit.Text : DraftSubmit.Empty;
        _spaces.Clear();
        _cursor = 0;
        _slash = _recalled = _pasting = false;
        return submitted;
    }

    /// <summary>Applies one escape sequence from <paramref name="start"/>; the index of its last character.</summary>
    private int Escape(string text, int start)
    {
        if (start + 1 >= text.Length) return start;
        var next = text[start + 1];
        if (next == '[')
        {
            var end = start + 2;
            while (end < text.Length && text[end] is < '\u0040' or > '\u007e') end++;
            if (end >= text.Length) return text.Length - 1;
            Key(text[(start + 2)..end], text[end]);
            return end;
        }
        // SS3 (ESC O x: arrows and Home/End in application mode), and Alt+key (ESC x), one more character.
        if (next == 'O' && start + 2 < text.Length)
        {
            Key("", text[start + 2]);
            return start + 2;
        }
        return start + 1;
    }

    /// <summary>A CSI or SS3 key: its parameters and final character.</summary>
    private void Key(string parameters, char final)
    {
        if (final == '~')
        {
            switch (parameters)
            {
                case "200": _pasting = true; return;
                case "201": _pasting = false; return;
                case "3": if (_cursor < _spaces.Count) _spaces.RemoveAt(_cursor); return;
                case "1" or "7": _cursor = 0; return;
                case "4" or "8": _cursor = _spaces.Count; return;
            }
            return;
        }
        // A modifier (Ctrl+Left, Shift+End) moves by more than a character: to the line's end that way, as near as can be told.
        var modified = parameters.Contains(';');
        switch (final)
        {
            case 'A' or 'B': _recalled = true; break;
            case 'D': _cursor = modified ? 0 : Math.Max(0, _cursor - 1); break;
            case 'C': _cursor = modified ? _spaces.Count : Math.Min(_spaces.Count, _cursor + 1); break;
            case 'H': _cursor = 0; break;
            case 'F': _cursor = _spaces.Count; break;
        }
    }

    private void DeleteWord()
    {
        while (_cursor > 0 && _spaces[_cursor - 1]) _spaces.RemoveAt(--_cursor);
        while (_cursor > 0 && !_spaces[_cursor - 1]) _spaces.RemoveAt(--_cursor);
    }
}
