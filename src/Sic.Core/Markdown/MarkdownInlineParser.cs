using System.Collections.Immutable;
using System.Text;

namespace Sic.Core.Markdown;

/// <summary>
/// The code, marks and links in a block's text. Each level is read in passes that never go back: code spans, escapes and brackets first, then the
/// links, then the marks, whose closers are looked for forward and never again once there is none. What stands inside a mark or a link is read
/// again one level down, and no further than <see cref="MarkdownLimits.Nesting"/>.
/// </summary>
internal sealed class MarkdownInlineParser(MarkdownBudget budget)
{
    /// <summary>The longest a link's address and its title are looked through, over what a link may have, so that one too long is still known for one.</summary>
    private const int LongestAddress = 4 * MarkdownLimits.Url, LongestTitle = 1024;

    private enum Kind { Escape, Break, Newline, Code, Link, Image, Mark }

    /// <summary>What a stretch of the text is; for a link or an image, <paramref name="Inner"/> to <paramref name="InnerEnd"/> is its text.</summary>
    private readonly record struct Piece(Kind Kind, int Start, int End, int Inner = 0, int InnerEnd = 0, string? Url = null);

    /// <summary>
    /// The nodes of <paramref name="text"/>. The caller has paid for one, as for each level below: the text that takes the rest where there is room for no more,
    /// given back when there is none to make.
    /// </summary>
    public ImmutableArray<MarkdownInline> Parse(string text) => Parse(text, 0, links: true);

    private ImmutableArray<MarkdownInline> Parse(string text, int depth, bool links)
    {
        if (text.Length == 0) { budget.Give(); return []; }
        if (depth > MarkdownLimits.Nesting) { budget.Exceeded = true; return [new MarkdownText(text.Replace('\n', ' '))]; }
        var pieces = Pieces(text, links);
        var nodes = ImmutableArray.CreateBuilder<MarkdownInline>();
        var literal = new StringBuilder();
        // The marks with no closer from here on, by character and length: there is none further on either.
        var unclosed = new HashSet<(char, int)>();
        var at = 0;
        for (var p = 0; p < pieces.Count; p++)
        {
            var piece = pieces[p];
            if (piece.Start < at) continue;
            literal.Append(text, at, piece.Start - at);
            at = piece.End;
            switch (piece.Kind)
            {
                case Kind.Escape: literal.Append(text[piece.Start + 1]); continue;
                case Kind.Newline when !EndsInTwoSpaces(literal):
                    TrimEnd(literal);
                    if (literal.Length > 0 || nodes.Count > 0) literal.Append(' ');
                    continue;
                case Kind.Image:
                    // Nothing is loaded: the description stands in its place.
                    if (!budget.Take()) { at = piece.Start; return Finish(); }
                    literal.Append(MarkdownPlainWriter.Write(Parse(text[piece.Inner..piece.InnerEnd], depth + 1, links: false)));
                    continue;
                case Kind.Mark when Close(text, pieces, p, unclosed) is var (length, closer):
                    // The mark, the second of three characters, and its content's text.
                    if (!Node(length == 3 ? 3 : 2)) return Finish();
                    var content = Parse(text[(piece.Start + length)..(closer.End - length)], depth + 1, links);
                    nodes.Add(text[piece.Start] == '~' ? new MarkdownStrikethrough(content) : length switch
                    {
                        1 => new MarkdownEmphasis(content),
                        2 => new MarkdownStrong(content),
                        _ => new MarkdownEmphasis([new MarkdownStrong(content)])
                    });
                    at = closer.End;
                    continue;
                case Kind.Mark: literal.Append(text, piece.Start, piece.End - piece.Start); continue;
            }
            if (piece.Kind == Kind.Link && piece.Url is null)
            {
                // Its text stays, as text. What is before it may become a node of its own.
                if (!budget.Take(literal.Length > 0 ? 2 : 1)) { at = piece.Start; return Finish(); }
                foreach (var inert in Parse(text[piece.Inner..piece.InnerEnd], depth + 1, links: false))
                {
                    if (inert is MarkdownText { Text: var words }) literal.Append(words);
                    else { Flush(); nodes.Add(inert); }
                }
                continue;
            }
            if (!Node(piece.Kind == Kind.Link ? 2 : 1)) return Finish();
            if (piece.Kind == Kind.Code) nodes.Add(new MarkdownCode(CodeText(text[piece.Inner..piece.InnerEnd])));
            else if (piece.Kind == Kind.Link)
            {
                // A link nobody can see is shown by its address. With no label but space, that is the text paid for with the link, and the label is not read.
                var inner = text[piece.Inner..piece.InnerEnd];
                var blank = string.IsNullOrWhiteSpace(inner);
                ImmutableArray<MarkdownInline> label = blank ? [] : Parse(inner, depth + 1, links: false);
                if (!blank && string.IsNullOrWhiteSpace(MarkdownPlainWriter.Write(label)))
                {
                    // One that shows nothing once read (a code span of a space) has been paid for as it was made, and the address is one more.
                    if (!budget.Take()) { at = piece.Start; return Finish(); }
                    blank = true;
                }
                nodes.Add(new MarkdownLink(piece.Url!, blank ? [new MarkdownText(piece.Url!)] : label));
            }
            else nodes.Add(new MarkdownLineBreak());

            // Pays for the piece, and for the text before it, which is then a node. Out of nodes, the piece and all after it is text.
            bool Node(int cost)
            {
                if (piece.Kind is Kind.Break or Kind.Newline) TrimEnd(literal);
                if (!budget.Take(literal.Length > 0 ? cost + 1 : cost)) { at = piece.Start; return false; }
                Flush();
                return true;
            }
        }
        return Finish();

        void Flush()
        {
            if (literal.Length == 0) return;
            nodes.Add(new MarkdownText(literal.ToString()));
            literal.Clear();
        }

        ImmutableArray<MarkdownInline> Finish()
        {
            literal.Append(text[at..].Replace('\n', ' '));
            if (literal.Length == 0) budget.Give();
            Flush();
            return nodes.ToImmutable();
        }
    }

    private static bool EndsInTwoSpaces(StringBuilder text) => text.Length >= 2 && text[^1] == ' ' && text[^2] == ' ';
    private static void TrimEnd(StringBuilder text) { while (text.Length > 0 && text[^1] is ' ' or '\t') text.Length--; }

    private static string CodeText(string code)
    {
        code = code.Replace('\n', ' ');
        return code.Length > 2 && code[0] == ' ' && code[^1] == ' ' && code.AsSpan().ContainsAnyExcept(' ') ? code[1..^1] : code;
    }

    // ---- Marks ----

    /// <summary>
    /// What the mark at <paramref name="p"/> opens: how many of its characters, and the mark that closes it; null when it is text. Three open emphasis and strong together,
    /// or the one of the two that closes last, with the other inside it.
    /// </summary>
    private static (int Length, Piece Closer)? Close(string text, List<Piece> pieces, int p, HashSet<(char, int)> unclosed)
    {
        var (start, end) = (pieces[p].Start, pieces[p].End);
        var (mark, length) = (text[start], end - start);
        if (length > 3 || mark == '~' && length != 2) return null;
        if (end >= text.Length || char.IsWhiteSpace(text[end]) || mark == '_' && start > 0 && char.IsLetterOrDigit(text[start - 1])) return null;
        if (Find(length) is { } whole) return (length, whole);
        if (length < 3) return null;
        var (one, two) = (Find(1), Find(2));
        if (one is null && two is null) return null;
        return two is null || one is not null && one.Value.Start > two.Value.Start ? (1, one!.Value) : (2, two.Value);

        Piece? Find(int wanted)
        {
            if (unclosed.Contains((mark, wanted))) return null;
            for (var next = p + 1; next < pieces.Count; next++)
            {
                var piece = pieces[next];
                if (piece.Kind != Kind.Mark || text[piece.Start] != mark) continue;
                var run = piece.End - piece.Start;
                if (run != wanted && (run != 3 || mark == '~')) continue;
                if (char.IsWhiteSpace(text[piece.Start - 1]) || mark == '_' && piece.End < text.Length && char.IsLetterOrDigit(text[piece.End])) continue;
                return piece;
            }
            unclosed.Add((mark, wanted));
            return null;
        }
    }

    // ---- Code spans, escapes, links ----

    private static List<Piece> Pieces(string text, bool links)
    {
        // Every run of backticks by its length, so that a span's end is found without looking.
        var ticks = new Dictionary<int, Queue<int>>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '`') continue;
            var length = Run(text, i);
            if (!ticks.TryGetValue(length, out var runs)) ticks[length] = runs = new();
            runs.Enqueue(i);
            i += length - 1;
        }
        var pieces = new List<Piece>();
        var opened = new Stack<int>();
        // Where each bracket opens and closes, in the order they open.
        var brackets = new SortedDictionary<int, int>();
        var escaped = -1;
        var images = new HashSet<int>();
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && (char.IsAsciiLetterOrDigit(text[i + 1]) || text[i + 1] > '~' || text[i + 1] is ' ' or '\t') is false)
            {
                pieces.Add(new(text[i + 1] == '\n' ? Kind.Break : Kind.Escape, i, i + 2));
                escaped = i + 1;
                i += 2;
                continue;
            }
            if (c == '`')
            {
                var length = Run(text, i);
                var end = -1;
                if (ticks.TryGetValue(length, out var runs))
                {
                    while (runs.Count > 0 && runs.Peek() <= i) runs.Dequeue();
                    if (runs.Count > 0) end = runs.Dequeue();
                }
                if (end >= 0) pieces.Add(new(Kind.Code, i, end + length, i + length, end));
                i = end >= 0 ? end + length : i + length;
                continue;
            }
            if (c is '*' or '_' or '~')
            {
                var length = Run(text, i);
                pieces.Add(new(Kind.Mark, i, i + length));
                i += length;
                continue;
            }
            if (c == '\n') pieces.Add(new(Kind.Newline, i, i + 1));
            else if (c == '[') { opened.Push(i); if (i > 0 && text[i - 1] == '!' && escaped != i - 1) images.Add(i); }
            else if (c == ']' && opened.TryPop(out var open)) brackets[open] = i;
            i++;
        }
        return brackets.Count == 0 ? pieces : WithLinks(text, pieces, brackets, images, links);
    }

    private static int Run(string text, int from)
    {
        var i = from;
        while (i < text.Length && text[i] == text[from]) i++;
        return i - from;
    }

    /// <summary>The pieces with the links and images among them in place of what lies inside them; the outermost of those inside one another is the one.</summary>
    private static List<Piece> WithLinks(string text, List<Piece> pieces, SortedDictionary<int, int> brackets, HashSet<int> images, bool links)
    {
        var found = new List<Piece>();
        var last = 0;
        var code = pieces.Where(piece => piece.Kind == Kind.Code).ToList();
        var nextCode = 0;
        foreach (var (open, close) in brackets)
        {
            var image = images.Contains(open);
            var start = image ? open - 1 : open;
            if (start < last || Address(text, close + 1) is not var (end, address)) continue;
            // A code span that begins inside the address and ends after it is the stronger of the two.
            while (nextCode < code.Count && code[nextCode].End <= close) nextCode++;
            var overlapped = false;
            for (var span = nextCode; span < code.Count && code[span].Start < end; span++) overlapped |= code[span].End > end;
            if (overlapped) continue;
            found.Add(new(image ? Kind.Image : Kind.Link, start, end, open + 1, close, !image && links ? SafeLink.Normalize(address) : null));
            last = end;
        }
        if (found.Count == 0) return pieces;
        var merged = new List<Piece>(pieces.Count + found.Count);
        var link = 0;
        foreach (var piece in pieces)
        {
            while (link < found.Count && found[link].End <= piece.Start) merged.Add(found[link++]);
            if (link < found.Count && piece.Start >= found[link].Start) continue;
            merged.Add(piece);
        }
        merged.AddRange(found.Skip(link));
        return merged;
    }

    /// <summary>The address in the parentheses at <paramref name="from"/>, and where they end; a title is passed over. Null when they are no link's.</summary>
    private static (int End, string Address)? Address(string text, int from)
    {
        if (from >= text.Length || text[from] != '(') return null;
        var i = Space(from + 1);
        var address = new StringBuilder();
        var limit = Math.Min(text.Length, i + LongestAddress);
        if (i < text.Length && text[i] == '<')
        {
            for (i++; i < limit && text[i] is not ('>' or '<' or '\n'); i++) address.Append(text[i]);
            if (i >= limit || text[i] != '>') return null;
            i++;
        }
        else
        {
            var depth = 0;
            for (; i < limit && text[i] is not (' ' or '\t' or '\n'); i++)
            {
                if (text[i] == ')' && depth-- == 0) break;
                if (text[i] == '(' && ++depth > MarkdownLimits.Nesting) return null;
                if (text[i] == '\\' && i + 1 < limit && text[i + 1] is '(' or ')' or '_' or '*') i++;
                address.Append(text[i]);
            }
            if (i >= limit) return null;
        }
        var after = Space(i);
        if (after > i && after < text.Length && text[after] is '"' or '\'')
        {
            var close = text.IndexOf(text[after], after + 1, Math.Min(LongestTitle, text.Length - after - 1));
            if (close < 0) return null;
            after = Space(close + 1);
        }
        return after < text.Length && text[after] == ')' ? (after + 1, address.ToString()) : null;

        int Space(int at) { while (at < text.Length && text[at] is ' ' or '\t' or '\n') at++; return at; }
    }
}
