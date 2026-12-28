using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Sic.Core.Markdown;

/// <summary>Markdown from the typed nodes, in one form whatever the source's was, every character of text that would be a mark escaped.</summary>
internal sealed class MarkdownSourceWriter
{
    private readonly StringBuilder _text = new();
    private readonly bool _inCell;

    private MarkdownSourceWriter(bool inCell) => _inCell = inCell;

    public static string Write(MarkdownDocument document) => MarkdownLines.Join(Lines(document.Blocks, 0));

    private static List<string> Lines(ImmutableArray<MarkdownBlock> blocks, int depth)
    {
        var lines = new List<string>();
        var otherMark = false;
        for (var i = 0; i < blocks.Length; i++)
        {
            // Two lists after one another are told apart by their marks; a list right under its item's text needs no empty line where it would be read as one.
            otherMark = i > 0 && blocks[i] is MarkdownList next && blocks[i - 1] is MarkdownList before && next.Ordered == before.Ordered && !otherMark;
            var close = i > 0 && depth > 0 && blocks[i - 1] is MarkdownParagraph && blocks[i] is MarkdownList { Items: [{ Content.Length: > 0 }, ..] } under && (!under.Ordered || under.Start == 1);
            if (i > 0 && !close) lines.Add("");
            switch (blocks[i])
            {
                case MarkdownParagraph paragraph: lines.AddRange(Inline(paragraph.Content).Split('\n')); break;
                case MarkdownHeading heading: lines.Add((new string('#', Math.Clamp(heading.Level, 1, 6)) + " " + Inline(heading.Content).Replace('\n', ' ')).TrimEnd(' ')); break;
                // Never a list's own mark, with which it would be one line of the same marks.
                case MarkdownRule: lines.Add("___"); break;
                case MarkdownCodeBlock code:
                    var fence = new string('`', Math.Max(3, LongestRun(code.Text) + 1));
                    lines.Add(fence + MarkdownBlockParser.Language(code.Language));
                    if (code.Text.Length > 0) lines.AddRange(code.Text.Split('\n'));
                    lines.Add(fence);
                    break;
                case MarkdownQuote quote:
                    var quoted = Lines(quote.Content, depth + 1);
                    if (quoted.Count == 0) lines.Add(">");
                    lines.AddRange(quoted.Select(line => line.Length == 0 ? ">" : "> " + line));
                    break;
                case MarkdownList list:
                    var bullet = otherMark ? "+ " : depth % 2 == 0 ? "- " : "* ";
                    for (var item = 0; item < list.Items.Length; item++)
                    {
                        var number = Math.Min((long)list.Start + item, 999_999_999).ToString(CultureInfo.InvariantCulture);
                        MarkdownLines.AddItem(lines, list.Ordered ? number + (otherMark ? ") " : ". ") : bullet, Lines(list.Items[item].Content, depth + 1));
                    }
                    break;
                case MarkdownTable table:
                    lines.Add(Row(table.Header));
                    lines.Add("| " + string.Join(" | ", table.Alignments.Select(side => side switch { MarkdownAlignment.Left => ":--", MarkdownAlignment.Center => ":-:", MarkdownAlignment.Right => "--:", _ => "---" })) + " |");
                    lines.AddRange(table.Rows.Select(Row));
                    break;
            }
        }
        return lines;
    }

    private static string Row(ImmutableArray<MarkdownTableCell> cells) => "| " + string.Join(" | ", cells.Select(cell => Inline(cell.Content, inCell: true))) + " |";

    private static string Inline(ImmutableArray<MarkdownInline> inlines, bool inCell = false)
    {
        var writer = new MarkdownSourceWriter(inCell);
        writer.Append(inlines);
        return writer._text.ToString();
    }

    private void Append(ImmutableArray<MarkdownInline> inlines)
    {
        for (var i = 0; i < inlines.Length; i++)
        {
            switch (inlines[i])
            {
                case MarkdownText text: Text(text.Text, beforeLink: i + 1 < inlines.Length && inlines[i + 1] is MarkdownLink); break;
                case MarkdownCode code: Code(code.Text); break;
                case MarkdownEmphasis emphasis: Mark(1, emphasis.Content); break;
                case MarkdownStrong strong: Mark(2, strong.Content); break;
                case MarkdownStrikethrough strikethrough: _text.Append("~~"); Append(strikethrough.Content); _text.Append("~~"); break;
                case MarkdownLineBreak: _text.Append(_inCell ? " " : "\\\n"); break;
                case MarkdownLink link when SafeLink.Normalize(link.Url) is { } url:
                    _text.Append('[');
                    Append(link.Content);
                    _text.Append(url.AsSpan().IndexOfAny('(', ')') >= 0 ? "](<" + url + ">)" : "](" + url + ")");
                    break;
                case MarkdownLink link: Append(link.Content); break;
            }
        }
    }

    /// <summary>The other character right after a <c>*</c>, so that two marks that touch stay two.</summary>
    private void Mark(int length, ImmutableArray<MarkdownInline> content)
    {
        var mark = new string(_text.Length > 0 && _text[^1] == '*' ? '_' : '*', length);
        _text.Append(mark);
        Append(content);
        _text.Append(mark);
    }

    private void Code(string code)
    {
        // A backslash before a pipe cannot be written as code in a table's cell.
        if (_inCell && code.Contains("\\|", StringComparison.Ordinal)) { Text(code, beforeLink: false); return; }
        var ticks = new string('`', LongestRun(code) + 1);
        var pad = code.Length > 0 && (code[0] == '`' || code[^1] == '`' || code[0] == ' ' && code[^1] == ' ' && code.AsSpan().ContainsAnyExcept(' ')) ? " " : "";
        _text.Append(ticks).Append(pad).Append(_inCell ? code.Replace("|", "\\|", StringComparison.Ordinal) : code).Append(pad).Append(ticks);
    }

    private static int LongestRun(string text)
    {
        int longest = 0, run = 0;
        foreach (var c in text) longest = Math.Max(longest, run = c == '`' ? run + 1 : 0);
        return longest;
    }

    private void Text(string text, bool beforeLink)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            var first = _text.Length == 0 || _text[^1] == '\n';
            var escape = c switch
            {
                '\\' or '`' or '*' or '_' or '~' or '[' or ']' or '|' => true,
                '#' => first || _text[^1] == ' ',
                '+' or '-' or '=' or '>' => first,
                '<' => char.IsAsciiLetter(next) || next is '/' or '!' or '?',
                '&' => text.AsSpan(i, Math.Min(34, text.Length - i)).Contains(';'),
                '!' => beforeLink && i == text.Length - 1,
                // A line that begins with a number and one of these is a list's.
                '.' or ')' => IsNumber(),
                _ => false
            };
            if (escape) _text.Append('\\');
            _text.Append(c);
        }
    }

    /// <summary>Whether the line so far is a list's number.</summary>
    private bool IsNumber()
    {
        var digits = 0;
        for (var i = _text.Length - 1; i >= 0 && _text[i] != '\n'; i--) if (!char.IsAsciiDigit(_text[i]) || ++digits > 9) return false;
        return digits > 0;
    }
}
