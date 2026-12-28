namespace Sic.Core.Markdown;

/// <summary>
/// The addresses a text may link to: absolute <c>https://</c> and <c>http://</c> ones with a host, no user name or password, no space, backslash,
/// control or invisible character, none that stands for one that was taken out (U+FFFD), and at most <see cref="MarkdownLimits.Url"/> characters. Every other link is shown as its text alone.
/// </summary>
public static class SafeLink
{
    /// <summary>The address as it was read, so that what is opened is what was checked; null for one that is not taken.</summary>
    public static string? Normalize(string? address)
    {
        if (address is null || address.Length is 0 or > MarkdownLimits.Url) return null;
        if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return null;
        for (var i = 0; i < address.Length; i++)
        {
            var c = address[i];
            // Of the pair, for the first half of one.
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(address, i) == System.Globalization.UnicodeCategory.Format) return null;
            if (char.IsHighSurrogate(c) && i + 1 < address.Length && char.IsLowSurrogate(address[i + 1])) { i++; continue; }
            if (char.IsControl(c) || char.IsWhiteSpace(c) || char.IsSurrogate(c) || c is '\\' or '\uFFFD') return null;
        }
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return null;
        if (uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic) return null;
        // An empty user name leaves UserInfo empty.
        var authority = address.AsSpan(address.IndexOf("//", StringComparison.Ordinal) + 2);
        if (authority.IndexOfAny('/', '?', '#') is var end and >= 0) authority = authority[..end];
        if (authority.Contains('@')) return null;
        var written = uri.AbsoluteUri;
        return written.Length <= MarkdownLimits.Url ? written : null;
    }
}
