using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

public sealed class CfHtmlTests
{
    private const string Start = "<!--StartFragment-->", End = "<!--EndFragment-->";

    private static Dictionary<string, string> Header(byte[] whole)
    {
        var text = Encoding.ASCII.GetString(whole, 0, whole.AsSpan().IndexOf("<html>"u8));
        Assert.EndsWith("\r\n", text);
        // Every line ends with CR LF, and there is no bare LF or CR.
        Assert.Equal(text, text.ReplaceLineEndings("\r\n"));
        return text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).ToDictionary(line => line[..line.IndexOf(':')], line => line[(line.IndexOf(':') + 1)..]);
    }

    private static string Between(byte[] whole, string from, string to)
    {
        var header = Header(whole);
        var (start, end) = (int.Parse(header[from], CultureInfo.InvariantCulture), int.Parse(header[to], CultureInfo.InvariantCulture));
        return Encoding.UTF8.GetString(whole, start, end - start);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<p>Plain</p>")]
    [InlineData("<p>é ü ñ — “quoted”</p>")]
    [InlineData("<p>日本語のテキスト</p>")]
    [InlineData("<p>\U0001F600 and \U0001F468\u200D\U0001F469\u200D\U0001F467</p>\n<p>after</p>")]
    public void TheOffsetsAreOfBytes(string fragment)
    {
        var whole = CfHtml.Build(fragment);
        Assert.Equal(fragment, Between(whole, "StartFragment", "EndFragment"));
        var page = Between(whole, "StartHTML", "EndHTML");
        Assert.StartsWith("<html>", page);
        Assert.EndsWith("</html>", page);
        Assert.Contains(Start + fragment + End, page);
        Assert.Equal(whole.Length, int.Parse(Header(whole)["EndHTML"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TheHeaderIsAsciiWithTenDigitOffsets_AndNamesNoSource()
    {
        var whole = CfHtml.Build("<p>é</p>");
        // No mark of the encoding at the start.
        Assert.True(whole.AsSpan().StartsWith("Version:1.0\r\n"u8));
        var header = Header(whole);
        Assert.Equal(["Version", "StartHTML", "EndHTML", "StartFragment", "EndFragment"], header.Keys);
        Assert.All(header.Where(line => line.Key != "Version"), line => Assert.Matches(new Regex(@"\A[0-9]{10}\z"), line.Value));
        Assert.DoesNotContain("SourceURL", Encoding.UTF8.GetString(whole));
    }

    [Fact]
    public void TheHeaderIsAsLongWhateverTheFragment() =>
        Assert.Equal(Header(CfHtml.Build(""))["StartHTML"], Header(CfHtml.Build(new string('é', 200_000)))["StartHTML"]);

    [Fact]
    public void HalfACharacter_LeavesTheOffsetsRight()
    {
        var whole = CfHtml.Build("a\uD83Db");
        Assert.Equal("a\uFFFDb", Between(whole, "StartFragment", "EndFragment"));
    }

    [Theory]
    [InlineData("one\ntwo", "one\r\ntwo\0")]
    [InlineData("one\r\ntwo\n", "one\r\ntwo\r\n\0")]
    [InlineData("\U0001F600", "\U0001F600\0")]
    [InlineData("a\0b", "ab\0")]
    [InlineData("", "\0")]
    public void TheTextIsUtf16WithCrLfAndANull(string text, string expected) => Assert.Equal(Encoding.Unicode.GetBytes(expected), CfHtml.UnicodeText(text));
}
