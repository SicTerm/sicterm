using System.Collections.Immutable;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Sic.Core.Markdown;

namespace Sic.App.Controls;

/// <summary>
/// A Markdown text (<see cref="SafeMarkdown"/>) in WinUI's own text elements and the theme's colors: no browser, and nothing loaded. Its links open in the
/// default browser, and are asked of <see cref="SafeLink"/> once more here. A compact one is for a narrow panel: smaller and closer together, its tables
/// as wide as they need, which scroll as code does.
/// </summary>
internal sealed class MarkdownView
{
    /// <summary>The most elements one text is drawn with; what is past them is left out, and <see cref="Whole"/> says so.</summary>
    private const int MostElements = 1500;
    /// <summary>The most width a compact table's column takes before its text wraps.</summary>
    private const double CompactColumn = 200;
    private readonly Theme _theme;
    private readonly bool _compact;
    private readonly List<object>? _keep;
    private int _elements;

    internal StackPanel Root { get; }

    /// <summary>Everything in the text is shown.</summary>
    internal bool Whole { get; private set; }

    /// <param name="keep">Takes the elements the view is made of, for an owner that has to hold them until the view is in the window.</param>
    internal MarkdownView(MarkdownDocument document, Theme theme, bool compact = false, List<object>? keep = null)
    {
        (_theme, _compact, _keep) = (theme, compact, keep);
        Whole = !document.Truncated;
        Root = Blocks(document.Blocks, compact ? 6 : 10);
    }

    private double BodySize => _compact ? 12.5 : 14;

    private bool Room()
    {
        if (++_elements <= MostElements) return true;
        Whole = false;
        return false;
    }

    private StackPanel Blocks(ImmutableArray<MarkdownBlock> blocks, double spacing)
    {
        var stack = Kept(new StackPanel { Spacing = spacing });
        foreach (var block in blocks)
        {
            if (!Room()) break;
            stack.Children.Add(Kept(Block(block)));
        }
        return stack;
    }

    private T Kept<T>(T element) where T : class
    {
        _keep?.Add(element);
        return element;
    }

    private FrameworkElement Block(MarkdownBlock block)
    {
        switch (block)
        {
            case MarkdownHeading heading:
                var title = Text(heading.Content, heading.Level switch { 1 => _compact ? 15 : 20, 2 => _compact ? 14 : 16, _ => _compact ? 13 : 14 });
                title.FontFamily = _theme.Display; title.FontWeight = FontWeights.SemiBold;
                title.Margin = new Thickness(0, _compact ? 2 : 6, 0, 0);
                AutomationProperties.SetHeadingLevel(title, heading.Level switch { 1 => AutomationHeadingLevel.Level2, 2 => AutomationHeadingLevel.Level3, _ => AutomationHeadingLevel.Level4 });
                return title;
            case MarkdownParagraph paragraph: return Text(paragraph.Content, BodySize);
            case MarkdownRule: return _theme.Divider();
            case MarkdownCodeBlock code:
                return new Border
                {
                    Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = _compact ? new Thickness(8, 5, 8, 6) : new Thickness(10, 8, 10, 8),
                    Child = Sideways(new TextBlock { Text = code.Text, FontFamily = Theme.Mono, Foreground = _theme.Text, IsTextSelectionEnabled = true }.Sized(_compact ? 11.5 : 12))
                };
            case MarkdownQuote quote:
                return new Border { BorderBrush = _theme.StrokeStrong, BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(_compact ? 8 : 12, 0, 0, 0), Child = Blocks(quote.Content, _compact ? 5 : 8) };
            case MarkdownList list: return List(list);
            case MarkdownTable table: return Table(table);
            default: return new Grid();
        }
    }

    /// <summary>What may be wider than its place, scrolled sideways alone: the wheel goes on to the page around it.</summary>
    private ScrollViewer Sideways(FrameworkElement content) => Kept(new ScrollViewer
    {
        HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Content = Kept(content)
    });

    private StackPanel List(MarkdownList list)
    {
        var stack = new StackPanel { Spacing = _compact ? 3 : 4 };
        for (var index = 0; index < list.Items.Length && Room(); index++)
        {
            var line = Kept(new Grid { ColumnSpacing = _compact ? 6 : 8 });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = _compact ? 12 : 16 });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var mark = new TextBlock { Text = list.Ordered ? ((long)list.Start + index) + "." : "•", FontFamily = Theme.Body, Foreground = _theme.TextSecondary, HorizontalAlignment = HorizontalAlignment.Right }.Sized(BodySize);
            Kept(mark);
            var content = Blocks(list.Items[index].Content, _compact ? 3 : 4);
            Grid.SetColumn(content, 1);
            line.Children.Add(mark); line.Children.Add(content);
            stack.Children.Add(line);
        }
        return stack;
    }

    private Border Table(MarkdownTable table)
    {
        var grid = new Grid();
        for (var column = 0; column < table.Alignments.Length; column++)
        {
            if (_compact) { grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); continue; }
            // Each column's share by its longest text, so that a narrow one of numbers leaves its room to the others.
            var longest = table.Rows.Select(row => row[column]).Prepend(table.Header[column]).Max(cell => SafeMarkdown.ToPlainText(new([new MarkdownParagraph(cell.Content)])).Length);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(longest, 6, 40), GridUnitType.Star) });
        }
        var rows = table.Rows.Insert(0, table.Header);
        for (var row = 0; row < rows.Length; row++)
        {
            if (_elements + table.Alignments.Length > MostElements) { Whole = false; break; }
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < table.Alignments.Length; column++)
            {
                _elements++;
                var text = Text(rows[row][column].Content, _compact ? 12 : 13);
                if (_compact) text.MaxWidth = CompactColumn * TextSizes.Scale;
                if (row == 0) text.FontWeight = FontWeights.SemiBold;
                text.TextAlignment = table.Alignments[column] switch { MarkdownAlignment.Center => TextAlignment.Center, MarkdownAlignment.Right => TextAlignment.Right, _ => TextAlignment.Left };
                var cell = new Border { Child = text, Padding = _compact ? new Thickness(6, 3, 6, 4) : new Thickness(8, 5, 8, 6), BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, row == 0 ? 0 : 1, 0, 0) };
                Kept(cell);
                Grid.SetRow(cell, row); Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
        return new Border { Child = _compact ? Sideways(grid) : grid, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };
    }

    private TextBlock Text(ImmutableArray<MarkdownInline> content, double size)
    {
        var text = Kept(new TextBlock { FontFamily = Theme.Body, Foreground = _theme.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }.Sized(size));
        Add(text.Inlines, content, struck: false);
        return text;
    }

    private void Add(InlineCollection inlines, ImmutableArray<MarkdownInline> content, bool struck)
    {
        var lines = struck ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None;
        foreach (var inline in content)
        {
            if (!Room()) return;
            switch (inline)
            {
                case MarkdownText text: inlines.Add(new Run { Text = text.Text, TextDecorations = lines }); break;
                case MarkdownCode code: inlines.Add(new Run { Text = code.Text, FontFamily = Theme.Mono, TextDecorations = lines }); break;
                case MarkdownLineBreak: inlines.Add(new LineBreak()); break;
                case MarkdownStrikethrough strikethrough: Add(inlines, strikethrough.Content, struck: true); break;
                case MarkdownStrong strong: Within(new Span { FontWeight = FontWeights.SemiBold }, strong.Content); break;
                case MarkdownEmphasis emphasis: Within(new Span { FontStyle = Windows.UI.Text.FontStyle.Italic }, emphasis.Content); break;
                case MarkdownLink link when SafeLink.Normalize(link.Url) is { } url: Within(new Hyperlink { NavigateUri = new Uri(url), Foreground = _theme.Accent }, link.Content); break;
                case MarkdownLink link: Add(inlines, link.Content, struck); break;
            }

            void Within(Span span, ImmutableArray<MarkdownInline> inner)
            {
                Kept(span);
                Add(span.Inlines, inner, struck);
                inlines.Add(span);
            }
        }
    }
}
