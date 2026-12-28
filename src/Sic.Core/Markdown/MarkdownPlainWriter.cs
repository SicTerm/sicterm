using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Sic.Core.Markdown;

/// <summary>The text of a document without its marks: what a copy to a plain editor, or a screen reader, has of it.</summary>
internal static class MarkdownPlainWriter
{
    public static string Write(MarkdownDocument document) => MarkdownLines.Join(Lines(document.Blocks, inItem: false));

    public static string Write(ImmutableArray<MarkdownInline> inlines)
    {
        var text = new StringBuilder();
        Append(text, inlines);
        return text.ToString();
    }

    private static List<string> Lines(ImmutableArray<MarkdownBlock> blocks, bool inItem)
    {
        var lines = new List<string>();
        for (var i = 0; i < blocks.Length; i++)
        {
            if (i > 0 && !(inItem && blocks[i] is MarkdownList && blocks[i - 1] is MarkdownParagraph)) lines.Add("");
            switch (blocks[i])
            {
                case MarkdownParagraph paragraph: lines.AddRange(Write(paragraph.Content).Split('\n')); break;
                case MarkdownHeading heading: lines.AddRange(Write(heading.Content).Split('\n')); break;
                case MarkdownCodeBlock code: lines.AddRange(code.Text.Split('\n')); break;
                case MarkdownRule: lines.Add("---"); break;
                case MarkdownQuote quote: lines.AddRange(Lines(quote.Content, inItem: false).Select(line => line.Length == 0 ? ">" : "> " + line)); break;
                case MarkdownList list:
                    for (var item = 0; item < list.Items.Length; item++)
                        MarkdownLines.AddItem(lines, list.Ordered ? ((long)list.Start + item).ToString(CultureInfo.InvariantCulture) + ". " : "• ", Lines(list.Items[item].Content, inItem: true));
                    break;
                case MarkdownTable table:
                    foreach (var row in table.Rows.Insert(0, table.Header)) lines.Add(string.Join(" | ", row.Select(cell => Write(cell.Content))));
                    break;
            }
        }
        return lines;
    }

    private static void Append(StringBuilder text, ImmutableArray<MarkdownInline> inlines)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case MarkdownText plain: text.Append(plain.Text); break;
                case MarkdownCode code: text.Append(code.Text); break;
                case MarkdownEmphasis emphasis: Append(text, emphasis.Content); break;
                case MarkdownStrong strong: Append(text, strong.Content); break;
                case MarkdownStrikethrough strikethrough: Append(text, strikethrough.Content); break;
                case MarkdownLineBreak: text.Append('\n'); break;
                case MarkdownLink link:
                    var from = text.Length;
                    Append(text, link.Content);
                    if (SafeLink.Normalize(link.Url) is { } url && text.ToString(from, text.Length - from).TrimEnd('/') != url.TrimEnd('/')) text.Append(" (").Append(url).Append(')');
                    break;
            }
        }
    }
}

/// <summary>What the two writers of lines share.</summary>
internal static class MarkdownLines
{
    /// <summary>An item's lines after its marker, those after the first set in as far as its text is.</summary>
    public static void AddItem(List<string> lines, string marker, List<string> item)
    {
        if (item.Count == 0) { lines.Add(marker.TrimEnd(' ')); return; }
        var indent = new string(' ', marker.Length);
        for (var i = 0; i < item.Count; i++) lines.Add(item[i].Length == 0 ? i == 0 ? marker.TrimEnd(' ') : "" : (i == 0 ? marker : indent) + item[i]);
    }

    /// <summary>The lines as one text, as many whole ones as the cap has room for.</summary>
    public static string Join(List<string> lines)
    {
        var text = new StringBuilder();
        foreach (var line in lines)
        {
            if (text.Length + line.Length + 1 > MarkdownLimits.Output) break;
            text.Append(line).Append('\n');
        }
        return text.ToString();
    }
}
