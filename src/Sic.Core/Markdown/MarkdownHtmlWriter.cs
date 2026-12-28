using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Sic.Core.Markdown;

/// <summary>
/// HTML from the typed nodes alone. The only tags are those written here, their only attributes <c>href</c> and <c>rel</c> on a link, <c>start</c> on
/// a list, and a <c>class</c> of a fixed word or a language's; no text reaches the output but through <see cref="Text"/>.
/// </summary>
internal sealed class MarkdownHtmlWriter
{
    private readonly StringBuilder _html = new();

    /// <summary>Past the cap nothing more is begun; what is open is still closed.</summary>
    private bool Full => _html.Length >= MarkdownLimits.Output;

    public string Write(MarkdownDocument document)
    {
        Blocks(document.Blocks);
        return _html.ToString();
    }

    private void Blocks(ImmutableArray<MarkdownBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (Full) return;
            switch (block)
            {
                case MarkdownParagraph paragraph: Element("p", paragraph.Content); break;
                case MarkdownHeading heading: Element("h" + Math.Clamp(heading.Level, 1, 6).ToString(CultureInfo.InvariantCulture), heading.Content); break;
                case MarkdownRule: _html.Append("<hr>\n"); break;
                case MarkdownQuote quote:
                    _html.Append("<blockquote>\n");
                    Blocks(quote.Content);
                    _html.Append("</blockquote>\n");
                    break;
                case MarkdownCodeBlock code:
                    _html.Append("<pre><code");
                    if (MarkdownBlockParser.Language(code.Language) is { Length: > 0 } language) { _html.Append(" class=\"language-"); Text(language); _html.Append('"'); }
                    _html.Append('>');
                    Text(code.Text);
                    _html.Append("</code></pre>\n");
                    break;
                case MarkdownList list: List(list); break;
                case MarkdownTable table: Table(table); break;
            }
        }
    }

    private void Element(string tag, ImmutableArray<MarkdownInline> content)
    {
        _html.Append('<').Append(tag).Append('>');
        Inlines(content);
        _html.Append("</").Append(tag).Append(">\n");
    }

    private void List(MarkdownList list)
    {
        var tag = list.Ordered ? "ol" : "ul";
        _html.Append('<').Append(tag);
        if (list.Ordered && list.Start != 1) _html.Append(" start=\"").Append(list.Start.ToString(CultureInfo.InvariantCulture)).Append('"');
        _html.Append(">\n");
        foreach (var item in list.Items)
        {
            if (Full) break;
            _html.Append("<li>");
            // An item that is one line of text has it without a paragraph's space round it.
            var tight = item.Content.All(block => block is MarkdownList) || item.Content[0] is MarkdownParagraph && item.Content.Skip(1).All(block => block is MarkdownList);
            if (tight && item.Content is [MarkdownParagraph first, ..]) { Inlines(first.Content); Blocks(item.Content.RemoveAt(0)); }
            else Blocks(item.Content);
            _html.Append("</li>\n");
        }
        _html.Append("</").Append(tag).Append(">\n");
    }

    private void Table(MarkdownTable table)
    {
        _html.Append("<table>\n<thead>\n");
        Row(table.Header, "th", table.Alignments);
        _html.Append("</thead>\n<tbody>\n");
        foreach (var row in table.Rows)
        {
            if (Full) break;
            Row(row, "td", table.Alignments);
        }
        _html.Append("</tbody>\n</table>\n");
    }

    private void Row(ImmutableArray<MarkdownTableCell> cells, string tag, ImmutableArray<MarkdownAlignment> alignments)
    {
        _html.Append("<tr>");
        for (var column = 0; column < cells.Length; column++)
        {
            _html.Append('<').Append(tag);
            if (column < alignments.Length && alignments[column] switch { MarkdownAlignment.Left => "left", MarkdownAlignment.Center => "center", MarkdownAlignment.Right => "right", _ => null } is { } side)
                _html.Append(" class=\"align-").Append(side).Append('"');
            _html.Append('>');
            Inlines(cells[column].Content);
            _html.Append("</").Append(tag).Append('>');
        }
        _html.Append("</tr>\n");
    }

    private void Inlines(ImmutableArray<MarkdownInline> inlines)
    {
        foreach (var inline in inlines)
        {
            if (Full) return;
            switch (inline)
            {
                case MarkdownText text: Text(text.Text); break;
                case MarkdownCode code: _html.Append("<code>"); Text(code.Text); _html.Append("</code>"); break;
                case MarkdownEmphasis emphasis: Mark("em", emphasis.Content); break;
                case MarkdownStrong strong: Mark("strong", strong.Content); break;
                case MarkdownStrikethrough strikethrough: Mark("del", strikethrough.Content); break;
                case MarkdownLineBreak: _html.Append("<br>\n"); break;
                case MarkdownLink link when SafeLink.Normalize(link.Url) is { } url:
                    _html.Append("<a href=\"");
                    Text(url);
                    _html.Append("\" rel=\"noopener noreferrer\">");
                    Inlines(link.Content);
                    _html.Append("</a>");
                    break;
                case MarkdownLink link: Inlines(link.Content); break;
            }
        }
    }

    private void Mark(string tag, ImmutableArray<MarkdownInline> content)
    {
        _html.Append('<').Append(tag).Append('>');
        Inlines(content);
        _html.Append("</").Append(tag).Append('>');
    }

    private void Text(string text)
    {
        foreach (var c in text)
        {
            if (Full) return;
            switch (c)
            {
                case '&': _html.Append("&amp;"); break;
                case '<': _html.Append("&lt;"); break;
                case '>': _html.Append("&gt;"); break;
                case '"': _html.Append("&quot;"); break;
                case '\'': _html.Append("&#39;"); break;
                default: _html.Append(c); break;
            }
        }
    }
}
