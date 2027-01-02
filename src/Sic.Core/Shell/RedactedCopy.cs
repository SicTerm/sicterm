using Sic.Core.Markdown;

namespace Sic.Core.Shell;

/// <summary>A text without what <see cref="SecretScanner"/> found in it, looked through again.</summary>
/// <param name="Text">What may be kept and shown.</param>
/// <param name="Count">How many values were hidden.</param>
public sealed record Redacted(string Text, int Count)
{
    // What is around a key is nobody's to log either.
    public override string ToString() => nameof(Redacted) + " { " + Text.Length + ", " + Count + " }";
}

/// <summary>
/// Texts without keys, tokens and passwords. What is made is looked through again before it is given: one that still seems to hold a key, or could not be looked through in time, is
/// <see cref="SecretScanner.HiddenMark"/> alone. Not quick on a long text, so not for the window's thread.
/// </summary>
public static class RedactedCopy
{
    private static readonly Redacted Hidden = new(SecretScanner.HiddenMark, 1);

    /// <summary>
    /// What a Markdown text holds, looked for in it as written and as it reads (<see cref="CleanCopy.Look"/>), and the text without it. A key with a character of it escaped, or with a color or a code mark within
    /// it, is one only in the latter: it cannot be taken out of the text as written, which is given as it reads then. So is one whose start alone is a key as written, since the rest of it would stay.
    /// </summary>
    public static (SecretVerdict Verdict, Redacted Clean) LookAtMarkdown(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var verdict = Look(markdown);
        if (verdict == SecretVerdict.Clear) return (verdict, new(markdown, 0));
        if (verdict == SecretVerdict.Unread) return (verdict, Hidden);
        var written = Without(markdown);
        var document = SafeMarkdown.Parse(TerminalSequences.Strip(markdown));
        // One that is longer than what is read of it would lose its end without a word.
        if (document.Truncated) return (verdict, Hidden);
        var plain = SafeMarkdown.ToPlainText(document);
        var read = Without(plain);
        if (written is null) return (verdict, read ?? Hidden);
        // As written only where nothing is left of what is hidden in it as it reads.
        var left = Words(SafeMarkdown.ToPlainText(SafeMarkdown.Parse(TerminalSequences.Strip(written.Text))));
        if (IsWithin(left, Words(read?.Text ?? plain)) && (read is not null || Look(plain) == SecretVerdict.Clear)) return (verdict, written);
        return (verdict, read is not null && IsWithin(Words(read.Text), left) ? read : Hidden);
    }

    /// <summary>The letters and digits of a text beside what is hidden in it: whatever marks are around them, as those change with what they stand around.</summary>
    private static string Words(string text) => string.Concat(text.Replace(SecretScanner.HiddenMark, "", StringComparison.Ordinal).Where(char.IsLetterOrDigit));

    /// <summary>Whether <paramref name="whole"/> has all of <paramref name="part"/>, in its order.</summary>
    private static bool IsWithin(string part, string whole)
    {
        var at = 0;
        foreach (var letter in whole)
            if (at < part.Length && part[at] == letter) at++;
        return at == part.Length;
    }

    /// <summary><paramref name="text"/> without what is found in it; null when nothing was, or something still is.</summary>
    private static Redacted? Without(string text)
    {
        var (clean, count) = SecretScanner.Hide(text);
        return count > 0 && Look(clean) == SecretVerdict.Clear ? new(clean, count) : null;
    }

    private static SecretVerdict Look(string markdown)
    {
        var written = CleanCopy.Look(markdown);
        if (written != SecretVerdict.Clear) return written;
        var plain = TerminalSequences.Strip(markdown);
        return plain == markdown ? written : CleanCopy.Look(plain);
    }
}
