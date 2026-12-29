using System.Text.RegularExpressions;

namespace Sic.Core.Shell;

/// <summary>What a look for keys, tokens and passwords in a text came to (<see cref="SecretScanner.Look(string)"/>).</summary>
public enum SecretVerdict
{
    /// <summary>Nothing in it is plainly one.</summary>
    Clear,
    /// <summary>Something in it is.</summary>
    Found,
    /// <summary>It could not be looked through in time, so it is treated as one that has something.</summary>
    Unread
}

/// <summary>
/// Finds what is plainly a key, a token or a password: the forms the well-known services give theirs, a private key's block, and a value set by such a
/// name. It cannot find every one. A second opinion's packet leaves them out (<see cref="Consult.ConsultPacket"/>); a copied reply that holds one is not kept
/// among the recent copies (<see cref="RecentCopies"/>).
/// </summary>
public static partial class SecretScanner
{
    internal const string HiddenMark = "[hidden by SicTerm]";

    /// <summary><paramref name="text"/> without what is found in it, and how many there were. One that could not be looked through is hidden whole.</summary>
    internal static (string Text, int Count) Hide(string text)
    {
        var count = 0;
        try
        {
            text = Known().Replace(text, _ => { count++; return HiddenMark; });
            return (Named().Replace(text, match => { count++; return match.Groups["name"].Value + HiddenMark; }), count);
        }
        // Not looked through is not shared.
        catch (RegexMatchTimeoutException) { return (HiddenMark, 1); }
    }

    /// <summary>Whether <paramref name="text"/> has one. The text itself is never changed.</summary>
    public static SecretVerdict Look(string text) => Look(text, static whole => Known().IsMatch(whole) || Named().IsMatch(whole));

    /// <summary>The same by another search, which may run out of time.</summary>
    internal static SecretVerdict Look(string text, Func<string, bool> holds)
    {
        ArgumentNullException.ThrowIfNull(text);
        try { return holds(text) ? SecretVerdict.Found : SecretVerdict.Clear; }
        catch (RegexMatchTimeoutException) { return SecretVerdict.Unread; }
    }

    [GeneratedRegex("""
        -----BEGIN[ A-Z]*PRIVATE\ KEY-----[\s\S]*?(?:-----END[ A-Z]*PRIVATE\ KEY-----|\z)
        | \b(?:sk|pk|rk)[-_](?:ant-|proj-|live[-_]|test[-_])?[A-Za-z0-9_-]{20,}
        | \b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}|glpat-[A-Za-z0-9_-]{20,}|npm_[A-Za-z0-9]{30,})
        | \bxox[abeoprs]-[A-Za-z0-9-]{10,}
        | \b(?:AKIA|ASIA)[0-9A-Z]{16}\b
        | \bAIza[0-9A-Za-z_-]{35}
        | \beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Known();

    // A value with a digit in it, so that code which only names a type or another variable is left as it is.
    [GeneratedRegex("""(?<name>\b[A-Za-z0-9_-]{0,40}(?:api[_-]?key|secret|passw(?:or)?d|token|authorization)["']?\s*(?:=|:)\s*(?:bearer\s+)?["']?)(?=[^\s"',;]{0,200}[0-9])[^\s"',;(){}<>]{8,}""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Named();
}
