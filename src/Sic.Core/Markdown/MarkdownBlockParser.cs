using System.Collections.Immutable;

namespace Sic.Core.Markdown;

/// <summary>
/// The blocks of a text, line by line. A quote's or an item's lines are read again without their marks, one level down, and no further than
/// <see cref="MarkdownLimits.Nesting"/>: there the marks are text.
/// </summary>
internal sealed class MarkdownBlockParser(MarkdownBudget budget)
{
    /// <summary>The paragraph and its text that take what is left of a level once the nodes are spent.</summary>
    internal const int RestCost = 2;
    /// <summary>A block, an item or a cell with the one text its content has at the least; and one whose content is blocks.</summary>
    private const int TextCost = 2, HolderCost = 1 + RestCost;
    private readonly MarkdownInlineParser _inlines = new(budget);

    /// <summary>The blocks of <paramref name="lines"/>; the caller has paid <see cref="RestCost"/> for them.</summary>
    public ImmutableArray<MarkdownBlock> Parse(IReadOnlyList<string> lines, int depth)
    {
        var blocks = ImmutableArray.CreateBuilder<MarkdownBlock>();
        var i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            if (IsBlank(line)) { i++; continue; }
            if (Fence(line) is { } fence)
            {
                if (!budget.Take()) return Rest();
                blocks.Add(Code(lines, ref i, fence));
                continue;
            }
            if (Heading(line) is var (level, title))
            {
                if (!budget.Take(TextCost)) return Rest();
                blocks.Add(new MarkdownHeading(level, _inlines.Parse(title)));
                i++;
                continue;
            }
            if (IsRule(line))
            {
                if (!budget.Take()) return Rest();
                blocks.Add(new MarkdownRule());
                i++;
                continue;
            }
            if (depth < MarkdownLimits.Nesting)
            {
                if (Quoted(line) is not null)
                {
                    if (!budget.Take(HolderCost)) return Rest();
                    var inner = new List<string>();
                    while (i < lines.Count && Quoted(lines[i]) is { } rest) { inner.Add(rest); i++; }
                    blocks.Add(new MarkdownQuote(Parse(inner, depth + 1)));
                    continue;
                }
                if (Marker(line) is { } marker)
                {
                    // The list and its first item together, so that none is empty.
                    if (!budget.Take(1 + HolderCost)) return Rest();
                    blocks.Add(List(lines, ref i, marker, depth));
                    continue;
                }
            }
            else if (Quoted(line) is not null || Marker(line) is not null) budget.Exceeded = true;
            if (TableAt(lines, i) is { } columns)
            {
                if (!budget.Take(1 + columns.Length * TextCost)) return Rest();
                blocks.Add(Table(lines, ref i, columns, depth));
                continue;
            }
            if (!budget.Take(TextCost)) return Rest();
            var text = new List<string> { line.TrimStart(' ', '\t') };
            for (i++; i < lines.Count && !IsBlank(lines[i]) && !Interrupts(lines, i, depth); i++) text.Add(lines[i].TrimStart(' ', '\t'));
            blocks.Add(new MarkdownParagraph(_inlines.Parse(string.Join('\n', text).TrimEnd(' ', '\t'))));
        }
        budget.Give(RestCost);
        return blocks.ToImmutable();

        // What is left is shown, as plain text.
        ImmutableArray<MarkdownBlock> Rest()
        {
            blocks.Add(new MarkdownParagraph([new MarkdownText(string.Join(' ', lines.Skip(i).Select(rest => rest.Trim(' ', '\t')).Where(rest => rest.Length > 0)))]));
            return blocks.ToImmutable();
        }
    }

    /// <summary>Whether a line ends the paragraph over it. A number other than 1 does not, so a sentence that wraps before a year stays one.</summary>
    private static bool Interrupts(IReadOnlyList<string> lines, int i, int depth)
    {
        var line = lines[i];
        return Fence(line) is not null || Heading(line) is not null || IsRule(line)
            || depth < MarkdownLimits.Nesting && (Quoted(line) is not null || Marker(line) is { Rest.Length: > 0 } marker && (!marker.Ordered || marker.Number == 1))
            || TableAt(lines, i) is not null;
    }

    internal static bool IsBlank(string line) => line.AsSpan().Trim(" \t").IsEmpty;

    /// <summary>How many columns a line begins with, a tab reaching to the next fourth one, and the first character after them.</summary>
    private static (int Columns, int Index) Indent(string line)
    {
        int columns = 0, i = 0;
        for (; i < line.Length && line[i] is ' ' or '\t'; i++) columns += line[i] == '\t' ? 4 - columns % 4 : 1;
        return (columns, i);
    }

    /// <summary>The line without its first <paramref name="columns"/> columns of indent; what is left of a tab cut in two is spaces.</summary>
    private static string Outdent(string line, int columns)
    {
        int at = 0, i = 0;
        for (; i < line.Length && at < columns && line[i] is ' ' or '\t'; i++) at += line[i] == '\t' ? 4 - at % 4 : 1;
        return at > columns ? new string(' ', at - columns) + line[i..] : line[i..];
    }

    // ---- Fenced code ----

    private sealed record FenceMark(char Mark, int Length, int Columns, string Language);

    private static FenceMark? Fence(string line)
    {
        var (columns, i) = Indent(line);
        if (columns > 3 || i >= line.Length || line[i] is not ('`' or '~')) return null;
        var mark = line[i];
        var start = i;
        while (i < line.Length && line[i] == mark) i++;
        if (i - start < 3) return null;
        var info = line.AsSpan(i).Trim(" \t");
        if (mark == '`' && info.Contains('`')) return null;
        var word = info.IndexOfAny(' ', '\t') is var space and >= 0 ? info[..space] : info;
        return new(mark, i - start, columns, Language(word));
    }

    /// <summary>A language word of letters, digits and the few marks one has; none for anything else.</summary>
    internal static string Language(ReadOnlySpan<char> word)
    {
        if (word.Length > 32) return "";
        foreach (var c in word) if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.' or '#' or '_')) return "";
        return word.ToString();
    }

    private static MarkdownCodeBlock Code(IReadOnlyList<string> lines, ref int i, FenceMark fence)
    {
        var code = new List<string>();
        for (i++; i < lines.Count; i++)
        {
            var (columns, at) = Indent(lines[i]);
            var rest = lines[i].AsSpan(at).TrimEnd(" \t");
            if (columns <= 3 && rest.Length >= fence.Length && !rest.ContainsAnyExcept(fence.Mark)) { i++; break; }
            code.Add(Outdent(lines[i], fence.Columns));
        }
        return new(fence.Language, string.Join('\n', code));
    }

    // ---- Headings, rules, quotes ----

    private static (int Level, string Text)? Heading(string line)
    {
        var (columns, i) = Indent(line);
        if (columns > 3) return null;
        var start = i;
        while (i < line.Length && line[i] == '#') i++;
        var level = i - start;
        if (level is 0 or > 6 || i < line.Length && line[i] is not (' ' or '\t')) return null;
        var text = line.AsSpan(i).Trim(" \t");
        // A closing run of # goes, where a space or nothing is before it.
        var bare = text.TrimEnd('#');
        if (bare.IsEmpty || bare[^1] is ' ' or '\t') text = bare.TrimEnd(" \t");
        return (level, text.ToString());
    }

    private static bool IsRule(string line)
    {
        var (columns, i) = Indent(line);
        if (columns > 3 || i >= line.Length || line[i] is not ('-' or '*' or '_')) return false;
        var (mark, count) = (line[i], 0);
        for (; i < line.Length; i++)
        {
            if (line[i] == mark) count++;
            else if (line[i] is not (' ' or '\t')) return false;
        }
        return count >= 3;
    }

    private static string? Quoted(string line)
    {
        var (columns, i) = Indent(line);
        if (columns > 3 || i >= line.Length || line[i] != '>') return null;
        return i + 1 < line.Length && line[i + 1] == ' ' ? line[(i + 2)..] : line[(i + 1)..];
    }

    // ---- Lists ----

    /// <param name="Ordered">Numbered.</param>
    /// <param name="Mark">The bullet, or what follows the number.</param>
    /// <param name="Number">The number.</param>
    /// <param name="Column">Where the item's own text begins, and the lines that belong to it.</param>
    /// <param name="Rest">The text after the marker.</param>
    private sealed record ListMarker(bool Ordered, char Mark, int Number, int Column, string Rest);

    private static ListMarker? Marker(string line)
    {
        var (columns, i) = Indent(line);
        if (columns > 3 || i >= line.Length) return null;
        var start = i;
        var ordered = char.IsAsciiDigit(line[i]);
        var number = 1;
        if (ordered)
        {
            while (i < line.Length && char.IsAsciiDigit(line[i]) && i - start < 9) i++;
            number = int.Parse(line.AsSpan(start, i - start), System.Globalization.CultureInfo.InvariantCulture);
            if (i >= line.Length || line[i] is not ('.' or ')')) return null;
        }
        else if (line[i] is not ('-' or '*' or '+')) return null;
        var mark = line[i++];
        if (i < line.Length && line[i] is not (' ' or '\t')) return null;
        var after = columns + i - start;
        var at = after;
        var text = i;
        for (; text < line.Length && line[text] is ' ' or '\t'; text++) at += line[text] == '\t' ? 4 - at % 4 : 1;
        if (text >= line.Length) return new(ordered, mark, number, after + 1, "");
        // More than four columns in is one in, and the rest the text's own.
        return at - after <= 4 ? new(ordered, mark, number, at, line[text..]) : new(ordered, mark, number, after + 1, new string(' ', at - after - 1) + line[text..]);
    }

    private MarkdownList List(IReadOnlyList<string> lines, ref int i, ListMarker first, int depth)
    {
        var items = ImmutableArray.CreateBuilder<MarkdownListItem>();
        while (i < lines.Count && Marker(lines[i]) is { } marker && marker.Ordered == first.Ordered && marker.Mark == first.Mark && !IsRule(lines[i]))
        {
            // The first is paid for with the list.
            if (items.Count > 0 && !budget.Take(HolderCost)) break;
            var inner = new List<string> { marker.Rest };
            var blank = false;
            for (i++; i < lines.Count; i++)
            {
                var line = lines[i];
                if (IsBlank(line)) { inner.Add(""); blank = true; continue; }
                if (Indent(line).Columns >= marker.Column) { inner.Add(Outdent(line, marker.Column)); blank = false; continue; }
                // A paragraph goes on at the margin, but not past an empty line or into another block.
                if (blank || Marker(line) is not null || Interrupts(lines, i, depth)) break;
                inner.Add(line.TrimStart(' ', '\t'));
            }
            items.Add(new(Parse(inner, depth + 1)));
        }
        return new(first.Ordered, first.Number, items.ToImmutable());
    }

    // ---- Tables ----

    /// <summary>The columns of the table that begins at a line: one with a pipe over a row of dashes with as many cells. Null for none, or for more than the cap.</summary>
    private static ImmutableArray<MarkdownAlignment>? TableAt(IReadOnlyList<string> lines, int i)
    {
        if (i + 1 >= lines.Count || !lines[i].Contains('|') || !lines[i + 1].Contains('|') || !lines[i + 1].Contains('-')) return null;
        foreach (var c in lines[i + 1]) if (c is not ('|' or '-' or ':' or ' ' or '\t')) return null;
        if (Cells(lines[i + 1]) is not { } dashes) return null;
        var columns = ImmutableArray.CreateBuilder<MarkdownAlignment>(dashes.Count);
        foreach (var cell in dashes)
        {
            var (left, right) = (cell.StartsWith(':'), cell.EndsWith(':'));
            var bare = cell.AsSpan(left ? 1 : 0);
            if (right && bare.Length > 0) bare = bare[..^1];
            if (bare.IsEmpty || bare.ContainsAnyExcept('-')) return null;
            columns.Add(left && right ? MarkdownAlignment.Center : left ? MarkdownAlignment.Left : right ? MarkdownAlignment.Right : MarkdownAlignment.None);
        }
        return Cells(lines[i])?.Count == dashes.Count ? columns.ToImmutable() : null;
    }

    /// <summary>A row's cells, trimmed, an escaped pipe being one of the text's; null for more than the cap.</summary>
    private static List<string>? Cells(string line)
    {
        var row = line.AsSpan().Trim(" \t");
        if (row.StartsWith("|")) row = row[1..];
        var cells = new List<string>();
        var cell = new System.Text.StringBuilder();
        for (var i = 0; i < row.Length; i++)
        {
            if (row[i] == '\\' && i + 1 < row.Length && row[i + 1] is '|' or '\\')
            {
                if (row[i + 1] == '\\') cell.Append('\\');
                cell.Append(row[++i]);
            }
            else if (row[i] != '|') cell.Append(row[i]);
            else
            {
                if (cells.Count == MarkdownLimits.TableColumns) return null;
                cells.Add(cell.ToString().Trim(' ', '\t'));
                cell.Clear();
                if (i == row.Length - 1) return cells;
            }
        }
        cells.Add(cell.ToString().Trim(' ', '\t'));
        return cells.Count > MarkdownLimits.TableColumns ? null : cells;
    }

    private MarkdownTable Table(IReadOnlyList<string> lines, ref int i, ImmutableArray<MarkdownAlignment> columns, int depth)
    {
        var header = Row(Cells(lines[i])!, columns.Length);
        var rows = ImmutableArray.CreateBuilder<ImmutableArray<MarkdownTableCell>>();
        for (i += 2; i < lines.Count && !IsBlank(lines[i]) && lines[i].Contains('|') && !Interrupts(lines, i, depth); i++)
        {
            if (rows.Count == MarkdownLimits.TableRows) { budget.Exceeded = true; break; }
            if (Cells(lines[i]) is not { } cells || !budget.Take(columns.Length * TextCost)) break;
            rows.Add(Row(cells, columns.Length));
        }
        return new(columns, header, rows.ToImmutable());
    }

    /// <summary>A row of exactly as many cells as the table has columns: those over are left out, those missing are empty. Each is paid for, with its text.</summary>
    private ImmutableArray<MarkdownTableCell> Row(List<string> cells, int columns)
    {
        var row = ImmutableArray.CreateBuilder<MarkdownTableCell>(columns);
        for (var column = 0; column < columns; column++) row.Add(new(_inlines.Parse(column < cells.Count ? cells[column] : "")));
        return row.MoveToImmutable();
    }
}
