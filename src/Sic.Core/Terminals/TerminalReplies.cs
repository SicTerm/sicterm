using System.Text.RegularExpressions;

namespace Sic.Core.Terminals;

/// <summary>What a terminal answers a program with, where a program took it for typed text.</summary>
public static partial class TerminalReplies
{
    /// <summary>
    /// <paramref name="text"/> without a terminal's answers about its text and background colors in front of it. Codex keeps those that come once it
    /// has stopped waiting for them in its input, so they stand before the next message, as it records that with their escape characters gone:
    /// "]10;rgb:e3e3/ebeb/f0f0\]11;rgb:0101/1717/2626\[From …". Only whole answers in that form are taken off; anything else in front stays.
    /// </summary>
    public static string WithoutLeadingColors(string text) => text[LeadingColors().Match(text).Length..];

    [GeneratedRegex(@"\A(?:\x1b?\]1[01];rgb:[0-9a-f]{4}/[0-9a-f]{4}/[0-9a-f]{4}\x1b?\\)*", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingColors();
}
