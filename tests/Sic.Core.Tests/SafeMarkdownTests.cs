using System.Diagnostics;
using System.Text.RegularExpressions;
using Sic.Core.Markdown;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SafeMarkdownTests
{
    private static string Html(string source) => SafeMarkdown.ToHtmlFragment(SafeMarkdown.Parse(source));
    private static string Plain(string source) => SafeMarkdown.ToPlainText(SafeMarkdown.Parse(source));
    private static string Source(string source) => SafeMarkdown.ToMarkdown(SafeMarkdown.Parse(source));

    private const string Notes = """
        # SicTerm 1.2.3

        A *small* release with **big** fixes, ~~none~~ `code` and [notes](https://example.com/a?b=1&c=2).
        It wraps.

        - One
        - Two
          - Inner
          1. First
        - Three

        3. Third
        4. Fourth

        > Quoted
        > text

        ```csharp
        var x = "<b>";
        ```

        ---

        | Name | Count |
        | :--- | ---: |
        | a \| b | 1 |
        | `c` | 2 |
        """;

    [Fact]
    public void ReleaseNotes_AsHtml()
    {
        Assert.Equal("""
            <h1>SicTerm 1.2.3</h1>
            <p>A <em>small</em> release with <strong>big</strong> fixes, <del>none</del> <code>code</code> and <a href="https://example.com/a?b=1&amp;c=2" rel="noopener noreferrer">notes</a>. It wraps.</p>
            <ul>
            <li>One</li>
            <li>Two<ul>
            <li>Inner</li>
            </ul>
            <ol>
            <li>First</li>
            </ol>
            </li>
            <li>Three</li>
            </ul>
            <ol start="3">
            <li>Third</li>
            <li>Fourth</li>
            </ol>
            <blockquote>
            <p>Quoted text</p>
            </blockquote>
            <pre><code class="language-csharp">var x = &quot;&lt;b&gt;&quot;;</code></pre>
            <hr>
            <table>
            <thead>
            <tr><th class="align-left">Name</th><th class="align-right">Count</th></tr>
            </thead>
            <tbody>
            <tr><td class="align-left">a | b</td><td class="align-right">1</td></tr>
            <tr><td class="align-left"><code>c</code></td><td class="align-right">2</td></tr>
            </tbody>
            </table>

            """.ReplaceLineEndings("\n"), Html(Notes));
    }

    [Fact]
    public void ReleaseNotes_AsPlainText()
    {
        Assert.Equal("""
            SicTerm 1.2.3

            A small release with big fixes, none code and notes (https://example.com/a?b=1&c=2). It wraps.

            • One
            • Two
              • Inner

              1. First
            • Three

            3. Third
            4. Fourth

            > Quoted text

            var x = "<b>";

            ---

            Name | Count
            a | b | 1
            c | 2

            """.ReplaceLineEndings("\n"), Plain(Notes));
    }

    [Fact]
    public void ReleaseNotes_AsMarkdown()
    {
        Assert.Equal("""
            # SicTerm 1.2.3

            A *small* release with **big** fixes, ~~none~~ `code` and [notes](https://example.com/a?b=1&c=2). It wraps.

            - One
            - Two
              * Inner

              1. First
            - Three

            3. Third
            4. Fourth

            > Quoted text

            ```csharp
            var x = "<b>";
            ```

            ___

            | Name | Count |
            | :-- | --: |
            | a \| b | 1 |
            | `c` | 2 |

            """.ReplaceLineEndings("\n"), Source(Notes));
    }

    /// <summary>Written as Markdown and read again, a document is the same one: no text turns into a mark on the way.</summary>
    [Theory]
    [InlineData(Notes)]
    [InlineData("1\\. not a list\\\n\\- nor this\\\n\\# nor this\n\n2020. A year")]
    [InlineData("a \\* b \\_ c \\` d \\[e](https://example.com) \\![f](https://example.com/)")]
    [InlineData("***both*** and **strong *with emphasis*** and *emphasis **with strong*** *a*_b_")]
    [InlineData("`` a ` b `` and ` `` ` and `  `")]
    [InlineData("- a\n\n+ b\n\n1. c\n\n1) d\n- ***\n- \n- - -x")]
    [InlineData("- text\n\n  more\n\n      deep\n- ```\n  code\n\n  more\n  ```\n- > quote\n  > - in it")]
    [InlineData("# C# #\n## a \\#\n#\n###### six ######")]
    [InlineData("| a |\n|---|\n| `x\\|y` \\\\ |\n| too | many |")]
    [InlineData("````\n```\n````\n\n~~~x-y\n\n\n~~~")]
    [InlineData("&lt;b&gt; <b>x</b> a < b & c R&D; <!-- no --> \\")]
    [InlineData("[a (b) `]`](https://example.com/x_(y)) [ ](https://example.com/)")]
    public void WrittenAsMarkdown_ReadsAsTheSameDocument(string source)
    {
        var document = SafeMarkdown.Parse(source);
        var again = SafeMarkdown.Parse(SafeMarkdown.ToMarkdown(document));
        Assert.Equal(SafeMarkdown.ToHtmlFragment(document), SafeMarkdown.ToHtmlFragment(again));
        Assert.Equal(SafeMarkdown.ToMarkdown(document), SafeMarkdown.ToMarkdown(again));
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("a <svg onload=alert(1)> b")]
    [InlineData("<iframe src=\"https://example.com\"></iframe>")]
    [InlineData("<form action=x><input></form>")]
    [InlineData("<p style=\"position:fixed\">x</p>")]
    [InlineData("**<b onclick='x'>**")]
    [InlineData("`<script>`")]
    [InlineData("```\n</code></pre><script>\n```")]
    [InlineData("```\"><script>\nx\n```")]
    [InlineData("| <script> | b |\n|---|---|\n| </table><script> | x |")]
    [InlineData("[<img src=x>](https://example.com/\"onmouseover=\"x)")]
    [InlineData("[x](https://example.com/'><script>)")]
    [InlineData("![<script>](https://example.com/x.png)")]
    [InlineData("<https://example.com/><script>")]
    public void Html_NeverComesFromTheSource(string source) => AssertOnlyOurTags(Html(source));

    /// <summary>Every tag is one of ours with nothing but our attributes, and no other angle bracket or quote stands outside one.</summary>
    private static void AssertOnlyOurTags(string html)
    {
        var rest = Regex.Replace(html, "</?(p|h[1-6]|ul|li|blockquote|pre|code|em|strong|del|table|thead|tbody|tr|th|td|ol|a)>|<(hr|br)>"
            + "|<ol start=\"\\d+\">|<code class=\"language-[A-Za-z0-9+.#_-]+\">|<t[hd] class=\"align-(left|center|right)\">|<a href=\"https?://[^\"<>\\s]+\" rel=\"noopener noreferrer\">", "");
        Assert.DoesNotContain('<', rest);
        Assert.DoesNotContain('>', rest);
        Assert.DoesNotContain('"', rest);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("file:///C:/Windows/system32/calc.exe")]
    [InlineData("ms-settings:about")]
    [InlineData("//example.com/x")]
    [InlineData("/x")]
    [InlineData("x.html")]
    [InlineData("#x")]
    [InlineData("https:example.com")]
    [InlineData("https:///x")]
    [InlineData("https://")]
    [InlineData("https://user@example.com/")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("https://@example.com/")]
    [InlineData("https://example.com\\@evil.example/")]
    [InlineData("ftp://example.com/")]
    [InlineData("")]
    public void ALinkToAnythingElse_IsItsTextAlone(string address)
    {
        Assert.Null(SafeLink.Normalize(address));
        Assert.Equal("<p>see this <strong>text</strong> now</p>\n", Html("see [this **text**](" + address + ") now"));
    }

    [Fact]
    public void SafeLink_TakesOnlyWholeWebAddresses()
    {
        Assert.Equal("https://example.com/a?b=c#d", SafeLink.Normalize("https://example.com/a?b=c#d"));
        Assert.Equal("http://example.com/", SafeLink.Normalize("HTTP://EXAMPLE.com"));
        Assert.Equal("https://example.com/@name", SafeLink.Normalize("https://example.com/@name"));
        Assert.Null(SafeLink.Normalize(null));
        Assert.Null(SafeLink.Normalize("https://example.com/a b"));
        Assert.Null(SafeLink.Normalize("https://example.com/\u0001"));
        Assert.Null(SafeLink.Normalize("https://example.com/\u202Egnp"));
        Assert.Null(SafeLink.Normalize(" https://example.com/"));
        const string start = "https://example.com/";
        Assert.NotNull(SafeLink.Normalize(start + new string('a', MarkdownLimits.Url - start.Length)));
        Assert.Null(SafeLink.Normalize(start + new string('a', MarkdownLimits.Url - start.Length + 1)));
        // One whose written form is longer than it was.
        Assert.Null(SafeLink.Normalize(start + new string('é', 1000)));
    }

    [Fact]
    public void ARendererChecksALinkMadeElsewhereAgain()
    {
        var document = new MarkdownDocument([new MarkdownParagraph([new MarkdownLink("javascript:alert(1)", [new MarkdownText("x")])])]);
        Assert.Equal("<p>x</p>\n", SafeMarkdown.ToHtmlFragment(document));
        Assert.Equal("x\n", SafeMarkdown.ToPlainText(document));
        Assert.Equal("x\n", SafeMarkdown.ToMarkdown(document));
    }

    [Theory]
    [InlineData("![a *cat*](https://example.com/cat.png)", "<p>a cat</p>\n")]
    [InlineData("x ![](file:///C:/x.png) y", "<p>x  y</p>\n")]
    [InlineData("[![badge](https://example.com/b.svg)](https://example.com/)", "<p><a href=\"https://example.com/\" rel=\"noopener noreferrer\">badge</a></p>\n")]
    public void AnImage_IsItsDescription(string source, string html) => Assert.Equal(html, Html(source));

    [Theory]
    [InlineData("a\u001b[31mred\u001b[0m b", "ared b")]
    [InlineData("\u001b]8;;https://evil.example/\u001b\\click\u001b]8;;\u001b\\ me", "click me")]
    [InlineData("a\u001b]52;c;ZXZpbA==\ab", "ab")]
    [InlineData("a\u001bP1$r0m\u001b\\b\u001b_x\u001b\\c\u001b^y\u001b\\d\u001bXz\u001b\\e", "abcde")]
    [InlineData("a\u009b1mb\u009d0;title\u009cc\u0090q\u009cd", "abcd")]
    [InlineData("a\u001b(Bb\u001b7c\u001b", "abc")]
    [InlineData("a\0b\bc\u007fd\u0085e", "abcde")]
    [InlineData("tab\there", "tab\there")]
    [InlineData("a\u202Eb\u2066c", "abc")]
    [InlineData("a\r\nb\rc\nd", "a\nb\nc\nd")]
    // One that never ends loses its introducer, not the text after it.
    [InlineData("a\u001b]0;rest\nof it", "a0;rest\nof it")]
    [InlineData("a\u001b[12\nb", "a12\nb")]
    // An escape inside one ends it.
    [InlineData("a\u001b]0;t\u001b[31mred", "ared")]
    public void TerminalSequencesAndControls_AreTakenOutWhole(string source, string kept) => Assert.Equal(kept, TerminalSequences.Strip(source));

    [Fact]
    public void HalfACharacter_IsReplaced() => Assert.Equal("\ud83d\ude00 \uFFFD\uFFFD", TerminalSequences.Strip("\ud83d\ude00 \ud83d\0\ude00"));

    /// <summary>An address that had anything taken out of it is no link, wherever in it that was; the link's text stays.</summary>
    [Theory]
    [InlineData("[x](htt\0ps://example.com)")]
    [InlineData("[x](https://exam\u001b[31mple.com/)")]
    [InlineData("[x](https://exam\u009b1mple.com/)")]
    [InlineData("[x](https://example.com/\u001b]0;t\a)")]
    [InlineData("[x](https://example.com/\u202Egnp)")]
    [InlineData("[x](\0https://example.com/)")]
    [InlineData("[x]( \0https://example.com/)")]
    [InlineData("[x](https://example.com/\0)")]
    [InlineData("[x](<https://exam\0ple.com/>)")]
    [InlineData("> [x](\n> htt\0ps://example.com/)")]
    [InlineData("[y](a[x](htt\0ps://example.com/)")]
    [InlineData("[x](https://example.com/(a)\0b)")]
    [InlineData("[x](https://example.com/\\)\0b)")]
    [InlineData("a | b\n--|--\n[x](htt\0ps://example.com/) | c")]
    public void AnAddressThatHadAControlCharacter_IsNoLink(string source)
    {
        var html = Html(source);
        Assert.DoesNotContain("<a ", html);
        Assert.DoesNotContain('\0', html);
        Assert.Contains("x", html);
    }

    /// <summary>What is taken out beside an address leaves the link, and no mark of itself.</summary>
    [Theory]
    [InlineData("[x](https://example.com/)\u001b[0m b", " b")]
    [InlineData("\0[\0x\0]\0(https://example.com/) b\0", " b")]
    [InlineData("[x](https://example.com/ \"ti\0tle\") b", " b")]
    [InlineData("[x](https://example.com/), (a\0) b", ", (a) b")]
    public void AControlCharacterBesideAnAddress_LeavesTheLink(string source, string after) =>
        Assert.Equal("<p><a href=\"https://example.com/\" rel=\"noopener noreferrer\">x</a>" + after + "</p>\n", Html(source));

    [Fact]
    public void SafeLink_TakesWholeCharactersAlone()
    {
        const string start = "https://example.com/";
        Assert.NotNull(SafeLink.Normalize(start + "\ud83d\ude00\ud83d\ude00"));
        foreach (var half in new[] { "\ud83d", "\ude00", "\ude00\ud83d", "\ud83d\ude00\ud83d", "\ud83dx\ude00", "\uFFFD" }) Assert.Null(SafeLink.Normalize(start + half));
        // An invisible one that takes two halves (a tag letter).
        Assert.Null(SafeLink.Normalize(start + "\udb40\udc41"));
    }

    /// <summary>Taking a sequence out never makes the marks round it into one that was not there to be checked.</summary>
    [Fact]
    public void ASequenceInsideALink_IsGoneBeforeTheLinkIsRead()
    {
        Assert.Equal("<p>x</p>\n", Html("[x](java\u001b[0mscript:alert(1))"));
        Assert.Equal("<p>&lt;script&gt;</p>\n", Html("<scr\0ipt>"));
    }

    [Theory]
    [InlineData("*open and **more", "<p>*open and **more</p>\n")]
    [InlineData("a * b * c", "<p>a * b * c</p>\n")]
    [InlineData("snake_case_name", "<p>snake_case_name</p>\n")]
    [InlineData("`open", "<p>`open</p>\n")]
    [InlineData("[text](https://example.com", "<p>[text](https://example.com</p>\n")]
    [InlineData("[text] (x) ]", "<p>[text] (x) ]</p>\n")]
    [InlineData("####### seven", "<p>####### seven</p>\n")]
    [InlineData("#none", "<p>#none</p>\n")]
    [InlineData("| a | b |\n| --- |", "<p>| a | b | | --- |</p>\n")]
    [InlineData("~one~ ~~~~", "<p>~one~ ~~~~</p>\n")]
    [InlineData("in\n1999. A year", "<p>in 1999. A year</p>\n")]
    [InlineData("```\nnever closed", "<pre><code>never closed</code></pre>\n")]
    public void MalformedMarkdown_StaysReadable(string source, string html) => Assert.Equal(html, Html(source));

    [Fact]
    public void NothingIsAnEmptyDocument()
    {
        foreach (var source in new[] { null, "", " \r\n\t\n", "\0\u001b[0m" })
        {
            var document = SafeMarkdown.Parse(source);
            Assert.True(document.IsEmpty);
            Assert.Equal("", SafeMarkdown.ToHtmlFragment(document));
            Assert.Equal("", SafeMarkdown.ToPlainText(document));
        }
    }

    [Fact]
    public void ARow_HasAsManyCellsAsTheTable()
    {
        var table = Assert.IsType<MarkdownTable>(Assert.Single(SafeMarkdown.Parse("a | b\n--|:-:\n1\\|\n1 | 2 | 3\n| 4 |").Blocks));
        Assert.Equal(new[] { MarkdownAlignment.None, MarkdownAlignment.Center }, table.Alignments.ToArray());
        Assert.Equal(3, table.Rows.Length);
        Assert.All(table.Rows, row => Assert.Equal(2, row.Length));
    }

    [Fact]
    public void ATable_IsCapped()
    {
        static string Row(int columns, string cell) => string.Concat(Enumerable.Repeat("|" + cell, columns)) + "|\n";
        Assert.IsType<MarkdownTable>(Assert.Single(SafeMarkdown.Parse(Row(MarkdownLimits.TableColumns, "a") + Row(MarkdownLimits.TableColumns, "-")).Blocks));
        Assert.IsType<MarkdownParagraph>(Assert.Single(SafeMarkdown.Parse(Row(MarkdownLimits.TableColumns + 1, "a") + Row(MarkdownLimits.TableColumns + 1, "-")).Blocks));
        var document = SafeMarkdown.Parse("|a|\n|-|\n" + string.Concat(Enumerable.Range(0, MarkdownLimits.TableRows + 5).Select(row => "|r" + row + "|\n")));
        Assert.Equal(MarkdownLimits.TableRows, Assert.IsType<MarkdownTable>(document.Blocks[0]).Rows.Length);
        Assert.True(document.Truncated);
        // The rows past the cap are still there to read.
        Assert.Contains("r" + (MarkdownLimits.TableRows + 4), SafeMarkdown.ToPlainText(document));
    }

    [Fact]
    public void Nesting_IsCapped()
    {
        var document = SafeMarkdown.Parse(string.Concat(Enumerable.Repeat("> ", 100)) + "deep");
        var levels = 0;
        for (var blocks = document.Blocks; blocks[0] is MarkdownQuote quote; blocks = quote.Content) levels++;
        Assert.Equal(MarkdownLimits.Nesting, levels);
        Assert.True(document.Truncated);
        Assert.Contains("deep", SafeMarkdown.ToPlainText(document));
        var marks = SafeMarkdown.Parse(string.Concat(Enumerable.Repeat("*a **b ", 50)) + "x" + string.Concat(Enumerable.Repeat("** *", 50)));
        Assert.Contains("x", SafeMarkdown.ToPlainText(marks));
    }

    [Fact]
    public void InputNodesAndOutput_AreCapped()
    {
        var input = SafeMarkdown.Parse(new string('a', MarkdownLimits.Input + 10));
        Assert.True(input.Truncated);
        Assert.Equal(MarkdownLimits.Input + 1, SafeMarkdown.ToPlainText(input).Length);
        var nodes = SafeMarkdown.Parse(string.Concat(Enumerable.Repeat("- a\n", MarkdownLimits.Nodes)) + "\nlast words");
        Assert.True(nodes.Truncated);
        Assert.Contains("last words", SafeMarkdown.ToPlainText(nodes));
        // Six times as long once encoded, and still whole tags.
        var html = SafeMarkdown.ToHtmlFragment(SafeMarkdown.Parse("**" + new string('"', MarkdownLimits.Input - 10) + "**"));
        Assert.InRange(html.Length, MarkdownLimits.Output, MarkdownLimits.Output + 100);
        Assert.EndsWith("</strong></p>\n", html);
        Assert.False(SafeMarkdown.Parse(Notes).Truncated);
    }

    private static int Nodes(MarkdownDocument document) => document.Blocks.Sum(block => Nodes(block));
    private static int Nodes(MarkdownBlock block) => 1 + block switch
    {
        MarkdownParagraph paragraph => paragraph.Content.Sum(inline => Nodes(inline)),
        MarkdownHeading heading => heading.Content.Sum(inline => Nodes(inline)),
        MarkdownQuote quote => quote.Content.Sum(inner => Nodes(inner)),
        MarkdownList list => list.Items.Sum(item => 1 + item.Content.Sum(inner => Nodes(inner))),
        MarkdownTable table => table.Rows.Prepend(table.Header).Sum(row => row.Sum(cell => 1 + cell.Content.Sum(inline => Nodes(inline)))),
        MarkdownCodeBlock or MarkdownRule => 0,
        _ => throw new InvalidOperationException(block.GetType().Name)
    };
    private static int Nodes(MarkdownInline inline) => 1 + inline switch
    {
        MarkdownEmphasis emphasis => emphasis.Content.Sum(inner => Nodes(inner)),
        MarkdownStrong strong => strong.Content.Sum(inner => Nodes(inner)),
        MarkdownStrikethrough struck => struck.Content.Sum(inner => Nodes(inner)),
        MarkdownLink link => link.Content.Sum(inner => Nodes(inner)),
        MarkdownText or MarkdownCode or MarkdownLineBreak => 0,
        _ => throw new InvalidOperationException(inline.GetType().Name)
    };

    private const string DenseInlines = "*a* `b` [c](https://e.com/) ***d*** ~~e~~ ![f *g*](x) [h *i* j](y:z) [](https://e.com/) **k *l* m**  \n";

    /// <summary>Every node counts against the cap, a table's cells, empty ones too, and each text in a mark; and what is past it is still there to read.</summary>
    [Theory]
    [InlineData("full tables", MarkdownLimits.Nodes - 200)]
    [InlineData("tables of empty cells", MarkdownLimits.Nodes / 2)]
    [InlineData("tables of dense cells", MarkdownLimits.Nodes / 2)]
    [InlineData("dense paragraphs", MarkdownLimits.Nodes / 2)]
    [InlineData("one dense paragraph", MarkdownLimits.Nodes / 2)]
    [InlineData("deep blocks", MarkdownLimits.Nodes / 2)]
    [InlineData("a list", MarkdownLimits.Nodes - 200)]
    [InlineData("small blocks", MarkdownLimits.Nodes - 200)]
    public void NoDocument_HasMoreNodesThanTheCap(string what, int least)
    {
        static string Many(string part, int count) => string.Concat(Enumerable.Repeat(part, count));
        const int columns = MarkdownLimits.TableColumns;
        static string Table(string rows) => Many("|a", columns) + "|\n" + Many("|-", columns) + "|\n" + rows + "\n";
        var source = what switch
        {
            "full tables" => Many(Table(Many(Many("|a", columns) + "|\n", 400)), 8),
            "tables of empty cells" => Many(Table(Many("|a\n", 400)), 20),
            "tables of dense cells" => Many(Table(Many(Many("|*a*`b`", columns) + "|\n", 100)), 8),
            "dense paragraphs" => Many(DenseInlines + "\n", 2200),
            "one dense paragraph" => Many(DenseInlines, 2200),
            "deep blocks" => Many("> - 1. > *a*\n\n", 15000),
            "a list" => Many("- a\n", 60000),
            _ => Many("# a\n---\n```\n```\n", 14000)
        } + "\n\nomega";
        Assert.InRange(source.Length, 1, MarkdownLimits.Input);
        var document = SafeMarkdown.Parse(source);
        Assert.InRange(Nodes(document), least, MarkdownLimits.Nodes);
        Assert.True(document.Truncated);
        Assert.Contains("omega", SafeMarkdown.ToPlainText(document));
    }

    /// <summary>
    /// A link with nothing to see in its label is shown by its address, and pays for every node made for it, one that is then not kept too: <paramref name="made"/> for each link.
    /// </summary>
    [Theory]
    [InlineData("[](https://example.com)", 2)]
    [InlineData("[ ](https://example.com)", 2)]
    [InlineData("[ \t ](https://example.com)", 2)]
    [InlineData("[` `](https://example.com)", 3)]
    public void ALinkWithABlankLabel_PaysForAllItsNodes(string link, int made)
    {
        const string shown = "<a href=\"https://example.com/\" rel=\"noopener noreferrer\">https://example.com/</a>";
        Assert.Equal("<p>" + shown + shown + "</p>\n", Html(link + link));
        const int few = 1000;
        var budget = new MarkdownBudget();
        Assert.True(budget.Take(MarkdownBlockParser.RestCost));
        var blocks = new MarkdownBlockParser(budget).Parse([string.Concat(Enumerable.Repeat(link, few))], 0);
        // The paragraph, and the links with nothing between them.
        Assert.Equal(1 + 2 * few, Nodes(new MarkdownDocument(blocks)));
        Assert.Equal(1 + made * few, budget.Spent);
        // As many as the text has room for, over 9,000 of each.
        var count = (MarkdownLimits.Input - 10) / link.Length;
        Assert.True(count > 9000);
        var document = SafeMarkdown.Parse(string.Concat(Enumerable.Repeat(link, count)) + "\n\nomega");
        Assert.InRange(Nodes(document), MarkdownLimits.Nodes / 2, MarkdownLimits.Nodes);
        Assert.True(document.Truncated);
        Assert.Contains("omega", SafeMarkdown.ToPlainText(document));
    }

    [Fact]
    public void RandomMarks_StayWithinTheCap()
    {
        var random = new Random(983);
        string[] parts = ["*a", "* ", "**b", "** ", "~~", "`c`", "[d", "](https://e.com/) ", "](x) ", "![", "|", "|a|b|\n|-|-|\n", "\n", "\n\n", "- ", "1. ", "> ", "# ", "  \n", "\\", "word "];
        for (var round = 0; round < 12; round++)
        {
            var document = SafeMarkdown.Parse(string.Concat(Enumerable.Range(0, 60_000).Select(_ => parts[random.Next(parts.Length)])));
            Assert.InRange(Nodes(document), 1, MarkdownLimits.Nodes);
        }
    }

    /// <summary>Texts made to be slow: each is read and written in time with its length, not its square.</summary>
    [Theory]
    [InlineData("*a ")]
    [InlineData("**a *b _c ")]
    [InlineData("[")]
    [InlineData("[a](")]
    [InlineData("[a](<b ")]
    [InlineData("![[")]
    [InlineData("`a``b```")]
    [InlineData("\\")]
    [InlineData("> ")]
    [InlineData("- ")]
    [InlineData("- a\n")]
    [InlineData("a|")]
    [InlineData("|a\n|-\n")]
    [InlineData("\u001b]")]
    [InlineData("\u001b[1")]
    [InlineData("](\0")]
    [InlineData("](<\0(")]
    [InlineData("<!--")]
    [InlineData("*a*_b_")]
    [InlineData("***a** b* ")]
    public void NoText_TakesLong(string part)
    {
        var watch = Stopwatch.StartNew();
        var document = SafeMarkdown.Parse(string.Concat(Enumerable.Repeat(part, MarkdownLimits.Input / part.Length)));
        AssertOnlyOurTags(SafeMarkdown.ToHtmlFragment(document));
        _ = SafeMarkdown.ToPlainText(document);
        _ = SafeMarkdown.ToMarkdown(document);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), part + " took " + watch.Elapsed);
    }

    /// <summary>Marks thrown together at random never throw, and never make a tag of their own, written as Markdown and read again either.</summary>
    [Fact]
    public void RandomMarks_NeverThrowOrMakeATag()
    {
        var random = new Random(20261228);
        string[] parts = ["*", "**", "_", "~~", "`", "```", "[", "]", "(", ")", "](https://example.com/)", "](javascript:x)", "!", "<", ">", "\"", "'", "&", "|", "|---|\n", "\n", "\n\n", "- ", "1. ", "# ", "    ", "\t", "\\", "a", "word ", "\u001b[1m", "\u001b]", "\0", "\ud83d", "---"];
        for (var round = 0; round < 3000; round++)
        {
            var source = string.Concat(Enumerable.Range(0, random.Next(1, 40)).Select(_ => parts[random.Next(parts.Length)]));
            var document = SafeMarkdown.Parse(source);
            AssertOnlyOurTags(SafeMarkdown.ToHtmlFragment(document));
            _ = SafeMarkdown.ToPlainText(document);
            AssertOnlyOurTags(Html(SafeMarkdown.ToMarkdown(document)));
        }
    }
}
