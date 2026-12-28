namespace Sic.Core.Markdown;

/// <summary>
/// Markdown from outside SicTerm (a release's notes), read into typed nodes and written from them: paragraphs, ATX headings,
/// lists, quotes, fenced code, rules, simple pipe tables, code, emphasis, strong, strikethrough and explicit links. Everything else is text as it
/// stands, HTML among it, and so is what is malformed. An image is its description alone, so nothing is ever loaded. No text throws, takes more
/// than time in proportion to its length, or passes the caps in <see cref="MarkdownLimits"/>.
/// </summary>
public static class SafeMarkdown
{
    /// <summary>Reads <paramref name="source"/>, once terminal sequences and control characters are out of it (<see cref="TerminalSequences"/>). A link whose address had one is its text alone.</summary>
    public static MarkdownDocument Parse(string? source)
    {
        if (string.IsNullOrEmpty(source)) return MarkdownDocument.Empty;
        var cut = source.Length > MarkdownLimits.Input;
        var text = TerminalSequences.StripForLinks(cut ? source[..MarkdownLimits.Input] : source);
        if (text.StartsWith('\uFEFF')) text = text[1..];
        var budget = new MarkdownBudget();
        budget.Take(MarkdownBlockParser.RestCost);
        var blocks = new MarkdownBlockParser(budget).Parse(text.Split('\n'), 0);
        return new(blocks, cut || budget.Exceeded);
    }

    /// <summary>
    /// HTML of a fixed set of tags, every text and attribute encoded: no scripts, styles, handlers, forms, frames or embedded content, and no
    /// address but one <see cref="SafeLink"/> takes.
    /// </summary>
    public static string ToHtmlFragment(MarkdownDocument document) => new MarkdownHtmlWriter().Write(document);

    /// <summary>The text alone, a link's address after its text where the two differ.</summary>
    public static string ToPlainText(MarkdownDocument document) => MarkdownPlainWriter.Write(document);

    /// <summary>Markdown that reads as the same document.</summary>
    public static string ToMarkdown(MarkdownDocument document) => MarkdownSourceWriter.Write(document);
}

/// <summary>
/// The nodes a parse may still make, over all its levels. Each is paid for before it is made, and so is the plain text that takes the rest of a level
/// once there is room for nothing else, which is given back where it was not needed: no document has more than <see cref="MarkdownLimits.Nodes"/>.
/// </summary>
internal sealed class MarkdownBudget
{
    private int _nodes;

    /// <summary>The nodes paid for and not given back.</summary>
    public int Spent => _nodes;

    /// <summary>Something was left out or left unformatted for a cap.</summary>
    public bool Exceeded { get; set; }

    /// <summary>Pays for <paramref name="count"/> nodes, or for none of them.</summary>
    public bool Take(int count = 1)
    {
        if (_nodes + count <= MarkdownLimits.Nodes) { _nodes += count; return true; }
        Exceeded = true;
        return false;
    }

    /// <summary>Gives back what was paid for and not made.</summary>
    public void Give(int count = 1) => _nodes -= count;
}
