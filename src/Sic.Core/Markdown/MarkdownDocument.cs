using System.Collections.Immutable;

namespace Sic.Core.Markdown;

/// <summary>
/// A parsed Markdown text (<see cref="SafeMarkdown.Parse"/>): immutable, typed blocks and inlines and nothing else, so whatever renders it
/// never sees the source's own markup. <see cref="Truncated"/> says a cap of <see cref="MarkdownLimits"/> cut something off or left it unformatted.
/// </summary>
public sealed record MarkdownDocument(ImmutableArray<MarkdownBlock> Blocks, bool Truncated = false)
{
    public static readonly MarkdownDocument Empty = new([]);
    public bool IsEmpty => Blocks.IsDefaultOrEmpty;
}

public abstract record MarkdownBlock;
public sealed record MarkdownParagraph(ImmutableArray<MarkdownInline> Content) : MarkdownBlock;
/// <param name="Level">1 to 6.</param>
/// <param name="Content">The heading's text.</param>
public sealed record MarkdownHeading(int Level, ImmutableArray<MarkdownInline> Content) : MarkdownBlock;
/// <param name="Ordered">Numbered, from <paramref name="Start"/>.</param>
/// <param name="Start">The first item's number; 1 for a list that is not ordered.</param>
/// <param name="Items">The items, in order.</param>
public sealed record MarkdownList(bool Ordered, int Start, ImmutableArray<MarkdownListItem> Items) : MarkdownBlock;
public sealed record MarkdownListItem(ImmutableArray<MarkdownBlock> Content);
public sealed record MarkdownQuote(ImmutableArray<MarkdownBlock> Content) : MarkdownBlock;
/// <param name="Language">The fence's language word, or empty; letters, digits and <c>+ - . # _</c> alone.</param>
/// <param name="Text">The code as written, its lines parted by LF, with none at the end.</param>
public sealed record MarkdownCodeBlock(string Language, string Text) : MarkdownBlock;
public sealed record MarkdownRule : MarkdownBlock;
public enum MarkdownAlignment { None, Left, Center, Right }
/// <summary>A table; every row has as many cells as <paramref name="Alignments"/>.</summary>
public sealed record MarkdownTable(ImmutableArray<MarkdownAlignment> Alignments, ImmutableArray<MarkdownTableCell> Header, ImmutableArray<ImmutableArray<MarkdownTableCell>> Rows) : MarkdownBlock;
public sealed record MarkdownTableCell(ImmutableArray<MarkdownInline> Content);

public abstract record MarkdownInline;
public sealed record MarkdownText(string Text) : MarkdownInline;
public sealed record MarkdownCode(string Text) : MarkdownInline;
public sealed record MarkdownEmphasis(ImmutableArray<MarkdownInline> Content) : MarkdownInline;
public sealed record MarkdownStrong(ImmutableArray<MarkdownInline> Content) : MarkdownInline;
public sealed record MarkdownStrikethrough(ImmutableArray<MarkdownInline> Content) : MarkdownInline;
/// <param name="Url">An address <see cref="SafeLink"/> took, as it wrote it; every renderer asks it again.</param>
/// <param name="Content">The link's text.</param>
public sealed record MarkdownLink(string Url, ImmutableArray<MarkdownInline> Content) : MarkdownInline;
public sealed record MarkdownLineBreak : MarkdownInline;

/// <summary>What a text may cost: past any of these the rest is left out or shown as plain text, never an error.</summary>
public static class MarkdownLimits
{
    /// <summary>The characters of the source that are read.</summary>
    public const int Input = 256 * 1024;
    /// <summary>The characters of an output, about: what is open is still closed.</summary>
    public const int Output = 1024 * 1024;
    /// <summary>Blocks, items, cells and inlines together, every one of them, an empty cell too.</summary>
    public const int Nodes = 20_000;
    /// <summary>Quotes and lists inside one another, and marks inside one another.</summary>
    public const int Nesting = 8;
    public const int TableColumns = 24, TableRows = 500;
    public const int Url = 2048;
}
