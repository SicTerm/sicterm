using Sic.Core.Markdown;

namespace Sic.Core.Shell;

/// <summary>What a copy of a finished reply puts on the clipboard.</summary>
public enum CleanCopyFormat
{
    /// <summary>HTML, for an editor with formatting, with the plain text beside it.</summary>
    Formatted,
    /// <summary>The Markdown the agent wrote.</summary>
    Markdown,
    /// <summary>The text without Markdown's marks.</summary>
    Plain
}

/// <summary>One copy as it goes on the clipboard: its text, and its HTML fragment where it has one.</summary>
/// <param name="Format">What it is, which for a long reply may not be what was asked for (<see cref="CleanCopy.Of"/>).</param>
public sealed record CleanCopyContent(string Text, string? Html, CleanCopyFormat Format)
{
    // A conversation's text is nobody's to log.
    public override string ToString() => nameof(CleanCopyContent) + " { " + Text.Length + " }";
}

/// <summary>A finished reply as it is copied, made each time from its Markdown.</summary>
public static class CleanCopy
{
    /// <summary>
    /// The Markdown as the agent wrote it, less terminal sequences and control characters, with LF between lines and no empty line at either end. A link's address that
    /// had one keeps U+FFFD in its place, as <see cref="SafeMarkdown.Parse"/> has it: taken out without a trace it would leave an address the agent did not write, and
    /// a link in this copy and every later one made from it.
    /// </summary>
    public static string Normalize(string markdown) => TerminalSequences.StripForLinks(markdown).Trim('\n');

    /// <summary>
    /// <paramref name="markdown"/> (<see cref="Normalize"/>) in a format. A reply longer than <see cref="MarkdownLimits"/> lets be read is copied as its Markdown
    /// whichever was asked for: whole, rather than formatted and cut. One whose HTML alone would be too long is copied as plain text.
    /// </summary>
    public static CleanCopyContent Of(string markdown, CleanCopyFormat format)
    {
        if (format == CleanCopyFormat.Markdown) return new(markdown, null, CleanCopyFormat.Markdown);
        var document = SafeMarkdown.Parse(markdown);
        var plain = SafeMarkdown.ToPlainText(document);
        if (document.Truncated || plain.Length >= MarkdownLimits.Output) return new(markdown, null, CleanCopyFormat.Markdown);
        // Its last line has an end of its own, which a terminal would take for Enter.
        plain = plain.TrimEnd('\n');
        if (format == CleanCopyFormat.Plain) return new(plain, null, CleanCopyFormat.Plain);
        var html = SafeMarkdown.ToHtmlFragment(document);
        return html.Length >= MarkdownLimits.Output ? new(plain, null, CleanCopyFormat.Plain) : new(plain, html, CleanCopyFormat.Formatted);
    }

    /// <summary>
    /// Whether a reply holds what is plainly a key, looked for in it as written and as it reads: Markdown may escape a character within one.
    /// </summary>
    public static SecretVerdict Look(string markdown)
    {
        var written = SecretScanner.Look(markdown);
        return written != SecretVerdict.Clear ? written : SecretScanner.Look(SafeMarkdown.ToPlainText(SafeMarkdown.Parse(markdown)));
    }

    /// <summary>The start of a reply on one line, for a list of them.</summary>
    public static string Preview(string markdown, int most = 60)
    {
        var line = string.Join(' ', SafeMarkdown.ToPlainText(SafeMarkdown.Parse(markdown.Length > 2000 ? markdown[..2000] : markdown)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= most) return line;
        var end = char.IsHighSurrogate(line[most - 2]) ? most - 2 : most - 1;
        return line[..end].TrimEnd() + "…";
    }
}
