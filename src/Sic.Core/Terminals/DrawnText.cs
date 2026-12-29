using System.Text;
using System.Text.RegularExpressions;

namespace Sic.Core.Terminals;

/// <summary>A line as it was drawn (<see cref="DrawnText.Lines"/>): its text without its mark and what stands around, whether it is marked as a list's chosen one or an input, and in which row it is.</summary>
public readonly record struct DrawnLine(int Row, string Text, bool Marked)
{
    /// <summary>When its newest letter was drawn, as a count that only grows: the same words drawn again are later.</summary>
    public long At { get; init; }
}

/// <summary>
/// The text a program has drawn since a moment (<see cref="Restart"/>), put together from its output alone. The page's own screen cannot say it: a
/// tab that was never shown has none, and a hidden one is behind by as much as a minute, since the browser holds back its timers. What was on the
/// screen before is not known here, nor needed. Lines moved as a whole and the width of wide characters are passed over: words drawn in one line
/// stand together either way. Safe to use from any thread: the output pump adds and another asks.
/// </summary>
public sealed partial class DrawnText
{
    private enum Part { Text, Escape, Charset, Control, String, StringEscape }

    /// <summary>A place no absolute position reaches: where the cursor was before is not known, and moves from there are told apart from the rest.</summary>
    private const int Elsewhere = 100_000;
    private const int MostCells = 200_000;

    private readonly Lock _gate = new();
    /// <summary>What stands in each cell, and when it was drawn, as a count: which of two is the newer.</summary>
    private readonly SortedDictionary<int, SortedDictionary<int, (char Letter, long At)>> _rows = [];
    private long _drawn;
    private string _command = "";
    /// <summary>The most lines the command was in at once, and what asked for something as it came to stand in the last of them.</summary>
    private int _most;
    private List<string> _asked = [];
    /// <summary>The line the command stands in, and when it came to stand there. Drawn again in the same line it is no newer; on a cleared screen, or in another line, it is.</summary>
    private (int Row, long At)? _stands;
    /// <summary>The program is in the middle of a frame it said it would draw as one (mode 2026).</summary>
    private bool _frame;
    private readonly StringBuilder _control = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private Part _part;
    private int _row = Elsewhere, _column, _cells;
    private (int Row, int Column) _saved = (Elsewhere, 0);

    /// <summary>Forgets what was drawn, and looks for <paramref name="command"/> in what is from now on; the cursor stays where it is.</summary>
    public void Restart(string command) { lock (_gate) { Clear(); (_command, _most, _asked) = (command, 0, []); } }

    /// <summary>
    /// How many lines have the command and nothing else, apart from a prompt's mark before it and a box's border, as an input line has it
    /// once it was typed there: not a list's line that explains it, a sentence that names it, or a choice it was typed into. With it, whether something
    /// that looks like a question came after the last of them, or at all where there is none. A line that says so by its words (one that names Enter or
    /// y/n, asks whether to do or trust something, or to trust this one, or is a chosen numbered or agreeing choice) is one unless it stood there as the command came, however often either is
    /// drawn again since: an agent draws its whole screen anew, the input last. Another line marked as a list's chosen one or as an input with
    /// other text, commands left out, looks as an earlier request does, and is one when it was drawn after the command came to stand where it is: drawing the
    /// command there once more, its mark or the border around it hides none. Settled is false in the middle of a frame.
    /// </summary>
    public (int Lines, bool Asks, bool Settled) Input()
    {
        lock (_gate)
        {
            var (lines, marked) = (0, 0L);
            var asked = new List<string>();
            foreach (var row in _rows.Values)
            {
                var line = Read(row);
                if (line.Text == _command) lines++;
                else if (Asks(line)) asked.Add(line.Text);
                else if (line.Marked && line.Text.Length > 0 && line.Text[0] != '/') marked = Math.Max(marked, line.At);
            }
            foreach (var known in _asked) asked.Remove(known);
            return (lines, asked.Count > 0 || marked > (_stands?.At ?? 0), !_frame);
        }
    }

    /// <summary>
    /// The lines with text in the <paramref name="around"/> rows before the cursor and after it, from the top: where a program that draws in place has its
    /// input and its prompts, while what it wrote before has moved up. Settled is false in the middle of a frame.
    /// </summary>
    public (IReadOnlyList<DrawnLine> Lines, bool Settled) Lines(int around = 60)
    {
        lock (_gate)
        {
            var lines = new List<DrawnLine>();
            foreach (var (at, row) in _rows)
            {
                if (at < _row - around) continue;
                if (at > _row + around) break;
                if (Read(row) is { Text.Length: > 0 } line) lines.Add(new(at, line.Text, line.Marked) { At = line.At });
            }
            return (lines, !_frame);
        }
    }

    private static bool Asks((string Text, bool Marked, long At) line) => AsksByItsWords().IsMatch(line.Text) || line.Marked && Choice().IsMatch(line.Text);

    /// <summary>A row without its mark and what stands around, and when it was last drawn in.</summary>
    private static (string Text, bool Marked, long At) Read(SortedDictionary<int, (char Letter, long At)> row)
    {
        var (line, last, next) = (new StringBuilder(), 0L, 0);
        foreach (var (column, (letter, at)) in row)
        {
            if (column != next) line.Append(' ');
            line.Append(letter);
            if (letter != ' ') last = Math.Max(last, at);
            next = column + 1;
        }
        var (whole, from) = (line.ToString(), 0);
        while (from < whole.Length && Around.Contains(whole[from])) from++;
        var marked = from < whole.Length && Marks.Contains(whole[from]);
        while (from < whole.Length && Marks.Contains(whole[from])) from++;
        while (from < whole.Length && Around.Contains(whole[from])) from++;
        return (whole[from..].TrimEnd(Around), marked, last);
    }

    /// <summary>Whether the command is all a row has (<see cref="Read"/>), told without putting the row together: it is asked at every letter the command has too.</summary>
    private bool HasCommand(SortedDictionary<int, (char Letter, long At)> row)
    {
        if (row.Count < _command.Length) return false;
        var (at, next, mark) = (0, 0, 0);
        foreach (var (column, (letter, _)) in row)
        {
            var gap = column != next;
            next = column + 1;
            if (at == 0)
            {
                // Before it: what stands around, one run of marks, and what stands around again.
                if (gap && mark == 1) mark = 2;
                if (Around.Contains(letter)) { if (mark == 1) mark = 2; continue; }
                if (mark < 2 && Marks.Contains(letter)) { mark = 1; continue; }
            }
            if (at == _command.Length ? !Around.Contains(letter) : at > 0 && gap || letter != _command[at]) return false;
            if (at < _command.Length) at++;
        }
        return at == _command.Length;
    }

    /// <summary>
    /// The row at <paramref name="at"/> changed: with the command in one more line than ever, what asks for something now was there before it. Drawn again in the line it stands in,
    /// the command is no newer than before; moved to another, as an agent moves its input when a list under it grows or shrinks, it is.
    /// </summary>
    private void Changed(int at)
    {
        if (_command.Length == 0 || !_rows.TryGetValue(at, out var row) || !HasCommand(row)) return;
        var count = _rows.Values.Count(HasCommand);
        if (count > _most || _stands is not { } stands || stands.Row != at && !(_rows.TryGetValue(stands.Row, out var other) && HasCommand(other))) _stands = (at, _drawn);
        if (count <= _most) return;
        (_most, _asked) = (count, [.. _rows.Values.Select(Read).Where(Asks).Select(line => line.Text)]);
    }

    /// <summary>What an agent puts before its input and before the chosen line of a list, and what stands around either: blanks, a no-break one among them, and borders.</summary>
    private static readonly char[] Marks = ['❯', '›', '>'], Around = [' ', '\u00a0', '│', '┃', '|', '║'];

    [GeneratedRegex(@"\benter\b|\by/n\b|^(do|would) you (want|like) to\b|^(do|is) .*\byou (\w+ )?trust\b|^trust (this|these|the)\b|^allow\b.*\?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsksByItsWords();

    /// <summary>What a list's chosen line begins with: its number, or that it agrees.</summary>
    [GeneratedRegex(@"^\d{1,2}[.)] |^(yes|allow|approve|accept|proceed|continue|trust)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Choice();

    public void Add(ReadOnlySpan<byte> output)
    {
        lock (_gate)
        {
            var letters = new char[Encoding.UTF8.GetMaxCharCount(output.Length)];
            foreach (var letter in letters.AsSpan(0, _decoder.GetChars(output, letters, flush: false))) Take(letter);
        }
    }

    private void Take(char letter)
    {
        switch (_part)
        {
            case Part.Escape:
                _part = letter switch { '[' => Part.Control, ']' or 'P' or 'X' or '^' or '_' => Part.String, '(' or ')' or '*' or '+' or '#' or '%' or ' ' => Part.Charset, _ => Part.Text };
                if (letter == '[') _control.Clear();
                else if (letter == '7') _saved = (_row, _column);
                else if (letter == '8') (_row, _column) = _saved;
                else if (letter == 'M') _row--;
                else if (letter is 'D' or 'E') { _row++; if (letter == 'E') _column = 0; }
                return;
            case Part.Charset: _part = Part.Text; return;
            case Part.String:
                if (letter == '\x07') _part = Part.Text; else if (letter == '\x1b') _part = Part.StringEscape;
                return;
            case Part.StringEscape: _part = letter == '\\' ? Part.Text : Part.String; return;
            case Part.Control when letter is >= '@' and <= '~': _part = Part.Text; Control(letter); return;
            case Part.Control when letter >= ' ': if (_control.Length < 64) _control.Append(letter); return;
        }
        switch (letter)
        {
            case '\x1b': _part = Part.Escape; break;
            case '\r': _column = 0; break;
            case '\n': _row++; break;
            case '\b': _column = Math.Max(0, _column - 1); break;
            case '\t': _column = _column / 8 * 8 + 8; break;
            case >= ' ' and not '\x7f' when !char.IsLowSurrogate(letter):
                if (!_rows.TryGetValue(_row, out var row)) _rows[_row] = row = [];
                if (!row.ContainsKey(_column)) _cells++;
                row[_column] = (letter, ++_drawn);
                _column++;
                if (_cells > MostCells) Clear();
                else if (_command.Contains(letter)) Changed(_row);
                break;
        }
    }

    private void Control(char final)
    {
        if (final is 'h' or 'l' && _control.ToString() == "?2026") _frame = final == 'h';
        // A private sequence moves nothing (a mode, a report).
        if (_control.Length > 0 && _control[0] is '?' or '>' or '<' or '=') return;
        var numbers = _control.ToString().Split(';');
        int Number(int index, int none = 1) => index < numbers.Length && int.TryParse(numbers[index], out var given) && given is > 0 and < Elsewhere ? given : none;
        switch (final)
        {
            case 'A' or 'F': _row -= Number(0); if (final == 'F') _column = 0; break;
            case 'B' or 'e' or 'E': _row += Number(0); if (final == 'E') _column = 0; break;
            case 'C' or 'a': _column += Number(0); break;
            case 'D': _column = Math.Max(0, _column - Number(0)); break;
            case 'G' or '`': _column = Number(0) - 1; break;
            case 'H' or 'f': (_row, _column) = (Number(0) - 1, Number(1) - 1); break;
            case 'd': _row = Number(0) - 1; break;
            case 's': _saved = (_row, _column); break;
            case 'u': (_row, _column) = _saved; break;
            case 'X': Erase(_row, _column, _column + Number(0)); break;
            case 'K': Line(Number(0, 0)); break;
            case 'J':
                var part = Number(0, 0);
                if (part >= 2) { Clear(); break; }
                Line(part);
                foreach (var row in _rows.Keys.Where(row => part == 0 ? row > _row : row < _row).ToArray()) Erase(row, 0, int.MaxValue);
                if (_rows.Count == 0) _stands = null;
                break;
        }
        void Line(int part) => Erase(_row, part == 0 ? _column : 0, part == 1 ? _column + 1 : int.MaxValue);
    }

    private void Clear() { _rows.Clear(); (_cells, _stands) = (0, null); }

    private void Erase(int at, int from, int to)
    {
        if (!_rows.TryGetValue(at, out var row)) return;
        foreach (var column in row.Keys.Where(column => column >= from && column < to).ToArray()) { row.Remove(column); _cells--; }
        if (row.Count == 0) _rows.Remove(at); else Changed(at);
    }
}
