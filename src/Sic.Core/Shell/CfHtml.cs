using System.Globalization;
using System.Text;

namespace Sic.Core.Shell;

/// <summary>
/// The bytes of the two clipboard formats a formatted copy is made of: "HTML Format" (CF_HTML) and CF_UNICODETEXT. CF_HTML is UTF-8 without a mark at its
/// start: a header of ASCII lines, each ended by CR LF, that gives where the page and the copied part of it begin and end as byte offsets from the first byte,
/// and then the page. The offsets have ten digits always, so the header's own length does not depend on them. No SourceURL is given: the text comes from no address.
/// </summary>
public static class CfHtml
{
    /// <summary>The name the format is registered under.</summary>
    public const string FormatName = "HTML Format";

    private const string StartMark = "<!--StartFragment-->", EndMark = "<!--EndFragment-->";
    private const string Before = "<html>\r\n<body>\r\n" + StartMark, After = EndMark + "\r\n</body>\r\n</html>";

    /// <summary>The whole format for <paramref name="fragment"/>, HTML of what goes inside a page's body.</summary>
    public static byte[] Build(string fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        // Bytes, never characters: a letter outside ASCII is more than one.
        var body = Encoding.UTF8.GetBytes(fragment);
        var startHtml = Header(0, 0, 0, 0).Length;
        var startFragment = startHtml + Before.Length;
        var endFragment = startFragment + body.Length;
        var endHtml = endFragment + After.Length;
        var whole = new byte[endHtml];
        Encoding.ASCII.GetBytes(Header(startHtml, endHtml, startFragment, endFragment), whole);
        Encoding.ASCII.GetBytes(Before, whole.AsSpan(startHtml));
        body.CopyTo(whole, startFragment);
        Encoding.ASCII.GetBytes(After, whole.AsSpan(endFragment));
        return whole;
    }

    private static string Header(int startHtml, int endHtml, int startFragment, int endFragment) =>
        "Version:1.0\r\nStartHTML:" + Offset(startHtml) + "\r\nEndHTML:" + Offset(endHtml) + "\r\nStartFragment:" + Offset(startFragment) + "\r\nEndFragment:" + Offset(endFragment) + "\r\n";

    private static string Offset(int bytes) => bytes.ToString("D10", CultureInfo.InvariantCulture);

    /// <summary>CF_UNICODETEXT for <paramref name="text"/>: UTF-16, every line ended by CR LF, and a null at the end. A null within would end it early, and is left out.</summary>
    public static byte[] UnicodeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Encoding.Unicode.GetBytes(text.Replace("\0", "", StringComparison.Ordinal).ReplaceLineEndings("\r\n") + "\0");
    }
}
