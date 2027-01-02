using System.Buffers;
using System.Numerics;
using System.Text;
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
/// Finds what is plainly a key, a token or a password: the forms the well-known services give theirs, a private key's block, what the clouds and their
/// tools write by a name of their own (Azure, AWS, Vault, Kubernetes, Terraform), and a value set by such a name. It cannot find every one. A
/// second opinion's packet leaves them out (<see cref="Consult.ConsultPacket"/>); a copied reply that holds one is not kept among the recent copies
/// (<see cref="RecentCopies"/>).
/// </summary>
public static partial class SecretScanner
{
    /// <summary>What stands in the place of each one <see cref="Redact"/> hides.</summary>
    public const string HiddenMark = "[hidden by SicTerm]";

    /// <summary>
    /// <paramref name="text"/> with <see cref="HiddenMark"/> in the place of each key, token and password found in it, and how many there were. The name one is
    /// set by stays (<c>AccountKey=[hidden by SicTerm]</c>), as does everything around it. A text that could not be looked through in time comes back as the
    /// mark alone, counted as one.
    /// </summary>
    public static (string Text, int Count) Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Hide(text);
    }

    /// <summary>
    /// <paramref name="text"/> without what is found in it, and how many there were. One that could not be looked through is hidden whole. All of them are looked for in the same text before any is
    /// hidden: a key within a password is a value of its own, and once it is hidden nothing would show what is around it for the rest of one.
    /// </summary>
    internal static (string Text, int Count) Hide(string text) => Hide(text, static whole =>
    {
        var count = 0;
        // Again, for what was read as a part of another: none takes the mark for a value, so that there is soon no more.
        for (var pass = 0; pass < Looks.Length; pass++)
        {
            var places = All(whole).ToList();
            if (places.Count == 0) break;
            (whole, var more) = TextSpans.Replace(whole, places, HiddenMark);
            count += more;
        }
        return (whole, count);
    });

    /// <summary>Where each value that any look finds in a text stands. They may share characters.</summary>
    private static IEnumerable<(int Start, int End)> All(string text) => Looks.SelectMany(look => look(text));

    /// <summary><see cref="Hide(string)"/> by another search, which may run out of time.</summary>
    internal static (string Text, int Count) Hide(string text, Func<string, (string Text, int Count)> hide)
    {
        try { return hide(text); }
        // Not looked through is not shared.
        catch (RegexMatchTimeoutException) { return (HiddenMark, 1); }
    }

    /// <summary>Whether <paramref name="text"/> has one. The text itself is never changed.</summary>
    public static SecretVerdict Look(string text) => Look(text, static whole => Looks.Any(look => look(whole).Any()));

    /// <summary>The same by another search, which may run out of time.</summary>
    internal static SecretVerdict Look(string text, Func<string, bool> holds)
    {
        ArgumentNullException.ThrowIfNull(text);
        try { return holds(text) ? SecretVerdict.Found : SecretVerdict.Clear; }
        catch (RegexMatchTimeoutException) { return SecretVerdict.Unread; }
    }

    /// <summary>The looks a text is given, in their order: each says where every value it finds stands, one after another.</summary>
    private static readonly Func<string, IEnumerable<(int Start, int End)>>[] Looks =
        [text => Values(text, Known()), text => Values(text, PgpBlocks()), text => Values(text, Cloud()), ConnectionValues, PasswordValues, text => Values(text, BarePasswords()), NamedValues, BasicValues];

    /// <summary>What a pattern matches, without the name before it.</summary>
    private static IEnumerable<(int Start, int End)> Values(string text, Regex pattern)
    {
        for (var match = pattern.Match(text); match.Success; match = match.NextMatch())
        {
            var start = match.Index + match.Groups["name"].Length;
            yield return (start, BeforeQuoteInXml(text, start, match.Index + match.Length));
        }
    }

    /// <summary>A value's end, before the quote that ends it where that is written as XML has it, which a pattern takes for a part of the value up to its semicolon. One that would be too short to be told by is left whole.</summary>
    private static int BeforeQuoteInXml(string text, int start, int end) =>
        end < text.Length && text[end] == ';' && text.AsSpan(start, end - start).EndsWith("&quot", StringComparison.Ordinal) && end - start >= 8 + "&quot".Length ? end - "&quot".Length : end;

    /// <summary>
    /// Passwords in the quotes of a connection string. Those are read by its own rules, before any of code's: the value may begin with a semicolon or a space, only the same
    /// quote ends it, one that is doubled is a character of it, and a backslash is a character as any. What does not end so is left to the other looks.
    /// </summary>
    private static IEnumerable<(int Start, int End)> ConnectionValues(string text)
    {
        var next = 0;
        var (read, open) = (0, '\0');
        while (QuotedInConnection().Match(text, next) is { Success: true } match)
        {
            var start = next = match.Index + match.Length;
            // The quote the text up to here has open on its line. Read on from the last one, so that all of them together are one time through the text.
            for (var quoteAt = start - 1; read < quoteAt; read++)
            {
                if (text[read] is '\r' or '\n') open = '\0';
                else if (text[read] == '\\' && open != '\0') { if (read + 1 < quoteAt && text[read + 1] is not ('\r' or '\n')) read++; }
                else if (text[read] == open) open = '\0';
                // An apostrophe in a word begins nothing.
                else if (open == '\0' && (text[read] == '"' || text[read] == '\'' && !(read > 0 && char.IsAsciiLetterOrDigit(text[read - 1])))) open = text[read];
            }
            var (end, after) = EndOfQuotedInConnection(text, start, match.Groups["q"].ValueSpan[0], match.Groups["e"].Length);
            if (end <= start) continue;
            // Nothing but the string's own end, or what the text it is in goes on with, comes after the quote.
            if (after < text.Length && !(char.IsWhiteSpace(text[after]) || text[after] is ';' or '"' or '\'' or '`' or '\\' or '<' or '&' or ')' or ']' or '}' or ',')) continue;
            if (!match.Groups["part"].Success && !PartAfter().IsMatch(text.AsSpan(after))) continue;
            var value = text.AsSpan(start, end - start);
            // Code only where one of its texts has the string so far in it, and ends here: by this quote, or by another right after it. Anywhere else a value may look like code.
            var ends = match.Groups["e"].Length == 0 && open != '\0' && (match.Groups["q"].ValueSpan[0] == open || value[0] == open);
            if (ends && IsBetweenTexts(value) || !IsPasswordInConnection(value, odbc: false)) continue;
            yield return (start, next = end);
        }
    }

    /// <summary>
    /// Where a value in a connection string's quotes ends, and where what follows its closing quote begins; no end (-1) when the line, or the text the string is in, ends first.
    /// Within another text its quotes have <paramref name="backslashes"/> before each, and a backslash of its own is written as more of them (<see cref="EndOfQuoted"/>).
    /// </summary>
    private static (int End, int After) EndOfQuotedInConnection(string text, int start, char quote, int backslashes)
    {
        var run = 0;
        for (var i = start; i < text.Length; i++)
        {
            var character = text[i];
            if (character is '\r' or '\n') break;
            if (character == '\\') { run++; continue; }
            var before = run;
            run = 0;
            if (character != quote) continue;
            if (before < backslashes || (before + 1) % (backslashes + 1) != 0) break;
            var after = i + 1;
            var slashes = 0;
            while (slashes < backslashes && after + slashes < text.Length && text[after + slashes] == '\\') slashes++;
            if (slashes == backslashes && after + slashes < text.Length && text[after + slashes] == quote) { i = after + slashes; continue; }
            return (i - backslashes, after);
        }
        return (-1, start);
    }

    /// <summary>Whether what is between two quotes is the code between two texts, that puts them together: <c>" + name1 + "</c>, <c>).Append(name1).Append(</c>.</summary>
    private static bool IsBetweenTexts(ReadOnlySpan<char> value)
    {
        if (value is ['"' or '\'', _, ..]) value = value[1..];
        if (value is [.., _, '"' or '\'']) value = value[..^1];
        var code = value.Trim();
        if (code is ['+' or '&' or '.' or ',' or '|' or ')', .., '+' or '&' or '.' or ',' or '|' or '(']) return true;
        // Only put beside them.
        return code.Length > 0 && char.IsWhiteSpace(value[0]) && char.IsWhiteSpace(value[^1]) && (char.IsAsciiLetter(code[0]) || code[0] is '_' or '$') && code.IndexOfAnyExcept(Name) < 0;
    }

    private static readonly SearchValues<char> Name = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_$.");

    /// <summary>
    /// Passwords in quotes, in an address or in a connection string. Only where one begins is a pattern's to find: its end, and whether it is one, is read here a character at a
    /// time, once, since a pattern that weighs each way a run of backslashes and quotes may be read takes twice as long for every one more.
    /// </summary>
    private static IEnumerable<(int Start, int End)> PasswordValues(string text)
    {
        var next = 0;
        var bare = new BareInConnection(text);
        while (PasswordStarts().Match(text, next) is { Success: true } match)
        {
            var start = next = match.Index + match.Length;
            int end;
            var variables = true;
            if (match.Groups["q"] is { Success: true } quote)
            {
                (end, var closed) = EndOfQuoted(text, start, quote.ValueSpan[0], match.Groups["e"].Length);
                // After a name the quote may be the end of a text in code ("password:", name), which no value begins like.
                // A name after $ is a variable's only where the quotes let one in: not in single ones, nor in Bicep or Terraform, which write ${…}.
                variables = quote.ValueSpan[0] == '"' && match.Groups["p"].Success;
                if (!closed || match.Groups["p"].Success && (char.IsWhiteSpace(text[start]) || text[start] is '"' or '\'' or '+' or ',' or ';' or ')' or ']' or '}')) continue;
            }
            else if (match.Groups["address"].Success)
            {
                // What is within a parameter's value is no other's.
                end = next = EndInAddress(text, start);
            }
            else
            {
                // Told by another part of the string on either side; without one, BarePasswords takes it for any other.
                var odbc = match.Groups["odbc"].Success;
                bool password;
                if (match.Groups["part"].Success) (end, password) = bare.At(start, odbc);
                else
                {
                    end = EndInConnection(text, start, Math.Min(text.Length, start + MostUntold));
                    password = PartAfter().IsMatch(text.AsSpan(end)) && IsPasswordInConnection(text.AsSpan(start, end - start), odbc);
                }
                if (password) yield return (start, next = end);
                continue;
            }
            if (!IsPassword(text.AsSpan(start, end - start), variables)) continue;
            yield return (start, next = end);
        }
    }

    /// <summary>
    /// Values by a name. One in quotes goes to their end, or to the line's where that is missing, and one in an address to its parameter's: the first word
    /// alone, which is what tells it, would leave the rest to be read.
    /// </summary>
    private static IEnumerable<(int Start, int End)> NamedValues(string text)
    {
        var next = 0;
        while (Named().Match(text, next) is { Success: true } match)
        {
            var start = match.Index + match.Groups["name"].Length;
            next = match.Groups["q"] is { Success: true } quote ? EndOfQuoted(text, start, quote.ValueSpan[0], match.Groups["e"].Length).End
                : match.Groups["address"].Success ? EndInAddress(text, start) : match.Index + match.Length;
            if (next > start) yield return (start, BeforeQuoteInXml(text, start, next));
        }
    }

    /// <summary>What an <c>Authorization: Basic</c> header gives: a name and a password in Base64, or a service's own key in their place.</summary>
    private static IEnumerable<(int Start, int End)> BasicValues(string text)
    {
        var next = 0;
        while (BasicStarts().Match(text, next) is { Success: true } match)
        {
            // What is no value may be the name of another header.
            var start = next = match.Index + match.Groups["name"].Length;
            // Those at its end are a sentence's, or say that it goes on.
            var end = start + text.AsSpan(start, match.Index + match.Length - start).TrimEnd('.').Length;
            var comma = IsBehindComma(match.Groups["name"].ValueSpan);
            var (within, before) = WithinMarks(text, start, end);
            if (IsBasic(text, within, before, comma)) yield return (within, next = before);
            // What looks like marks may be its own.
            else if (within != start && IsBasic(text, start, end, comma)) yield return (start, next = end);
        }
    }

    private static bool IsBasic(string text, int start, int end, bool comma)
    {
        // Read without JSON's escapes, whose digits are none of its own.
        var value = Escapes().Replace(text[start..end], static escape => escape.ValueSpan[^1] switch { 'B' or 'b' => "+", 'D' or 'd' => "=", _ => "/" }).AsSpan();
        // A mark on one side only is another's, or its own.
        if (IsNameAndPassword(value) || IsNameAndPassword(value.Trim("_~"))) return true;
        // A key is told as any value by a name is, by a digit, unless it is a call or an index in code, stands for one, or is a word with a number behind a sentence's comma.
        return value.Length >= 8 && value.ContainsAnyInRange('0', '9') && !(end < text.Length && text[end] is '(' or '[') && !StandsForBasic().IsMatch(value) && !(comma && AreWords(value, numbers: true));
    }

    /// <summary>A value without Markdown's marks of underscores and tildes: only where as many stand on both its sides.</summary>
    private static (int Start, int End) WithinMarks(string text, int start, int end)
    {
        var value = text.AsSpan(start, end - start);
        var marks = value.Length - value.TrimStart("_~").Length;
        if (marks == 0 || marks == value.Length) return (start, end);
        // Behind Base64's equals signs they are no part of what was matched.
        if (end < text.Length && text[end] is '_' or '~') return (start + marks, end);
        return value.Length - value.TrimEnd("_~").Length >= marks ? (start + marks, end - marks) : (start, end);
    }

    /// <summary>Whether what sets a value is a comma that a sentence may have: with a space behind it, and no quotes, which a call has.</summary>
    private static bool IsBehindComma(ReadOnlySpan<char> name) => name.Contains(',') && !name.ContainsAny('"', '\'') && !name.Contains(",basic", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a value is the Base64 of a name, a colon and a password. One that is cut off is read as far as it goes: before the colon there is no password in it. Many a word gives a
    /// colon too, as those with a capital O. It is taken for one only where it is written as words are, and either gives what is no text in any usual encoding or is a known one.
    /// </summary>
    private static bool IsNameAndPassword(ReadOnlySpan<char> value)
    {
        var base64 = (value.IndexOfAny('.', '~') is >= 0 and var other ? value[..other] : value).TrimEnd('=');
        // A single character past the last four is not yet a byte.
        if (base64.Length % 4 == 1) base64 = base64[..^1];
        var whole = new char[(base64.Length + 3) / 4 * 4];
        whole.AsSpan(base64.Length).Fill('=');
        // The two an address has in the place of + and /.
        for (var i = 0; i < base64.Length; i++) whole[i] = base64[i] switch { '-' => '+', '_' => '/', var same => same };
        var bytes = new byte[whole.Length / 4 * 3];
        if (!Convert.TryFromBase64Chars(whole, bytes, out var length)) return false;
        var read = bytes.AsSpan(0, length);
        if (!read.Contains((byte)':') || read.ContainsAnyInRange((byte)0, (byte)0x1F) || read.Contains((byte)0x7F)) return false;
        var words = value.Trim("_~");
        if (StandsForBasic().IsMatch(words) && AreWords(words, numbers: true)) return false;
        if (!AreWords(words, numbers: false)) return true;
        return IsText(read) && !KnownWords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(words.IndexOfAny('.', '~') is >= 0 and var next ? words[..next] : words);
    }

    /// <summary>The words that give a colon and what may be text, as nearly all such words begin with a capital O. In their place a password without a name would have just these letters.</summary>
    private static readonly HashSet<string> KnownWords = new("""
        Oh Ohm Oil Oils Oily Ok Okay Okta Old Older Oldest Olive Olives Olympic Omega Omen Omit Omits Omitted Omitting Omission Omni On On/Off On-prem On-premises Onboard
        Onboarding One One-time Ones Oneself Ongoing Onion Online Onlooker Only OnPrem OnPremises Onshore Onsite Onto Onus Onyx Oops Opal Opcode Opponent Opportunities
        Opportunity Oppose Opposed Opposite Opt Opt-in Opt-out Opted Optic OptIn Opting Optimistic Option Optional Optionally Options OptOut Opts Or Or/And Oral Orb Orbit
        Orchestrate Orchestration Orchestrator Order Ordered Ordering Orderly Orders Ordinal Ordinary Ore Oregon Org Orient Oriented Origin Original Originally Originate
        Originated Originates Originating Originator Origins Orphan Orphaned Orphans Oslo Other Others Ottawa Ought Ounce Our Ours Ourselves Oust Out Outage Outages Outbound
        Outbox Outcome Outcomes Outdated Outdoor Outer Outermost Outgoing Outlet Outlets Outline Outlined Outlines Outpost Output Outputs Outrun Outsource Outsourced Outstanding
        Outward Oval Oven Over Overall Overdue Overflow Overflowed Overflowing Overflows Overnight Overridable Overridden Override Overrides Overriding Overrun Overruns Oversight
        Oversized Overtime Overtype Overview Overwrite Overwrites Overwriting Overwritten
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    // Š, Ž and the like stand among them, and the euro sign.
    private static readonly SearchValues<byte> NoLetterInWindows = SearchValues.Create([0x81, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8B, 0x90, 0x91, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9B]);

    // Past the accented letters from 0x80 to 0xA5 only ß is one that a keyboard has.
    private static readonly SearchValues<byte> NoLetterInConsoles = SearchValues.Create([.. Enumerable.Range(0xA6, 0x100 - 0xA6).Where(value => value != 0xE1).Select(value => (byte)value)]);

    /// <summary>
    /// Whether these may be text: in an encoding of one byte for each letter, as Latin-1, Windows' and a Windows console's, or in UTF-8 but for a last character that is cut off. What a word gives
    /// seldom is: it has some byte of 0x81 to 0x9F, where the first two have hardly a letter, and some above 0xA5, where a console has hardly one.
    /// </summary>
    private static bool IsText(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.ContainsAny(NoLetterInWindows) || !bytes.ContainsAny(NoLetterInConsoles)) return true;
        while (bytes.Length > 0)
        {
            var status = Rune.DecodeFromUtf8(bytes, out _, out var used);
            if (status != OperationStatus.Done) return status == OperationStatus.NeedMoreData;
            bytes = bytes[used..];
        }
        return true;
    }

    /// <summary>
    /// Whether a value is written as words and names in code are: <c>optional</c>, <c>OpenID</c>, <c>your_Token</c>, <c>Options.Auth</c>. Base64 soon has a digit, a capital that stands alone among small letters, or letters with no vowel.
    /// </summary>
    /// <param name="numbers">Whether each may have a number behind it, or be one: <c>RFC-7617</c>.</param>
    private static bool AreWords(ReadOnlySpan<char> value, bool numbers)
    {
        for (var i = 0; i < value.Length;)
        {
            var from = i;
            while (i < value.Length && char.IsAsciiLetterUpper(value[i])) i++;
            var capitals = i - from;
            while (i < value.Length && char.IsAsciiLetterLower(value[i])) i++;
            var small = i - from - capitals;
            // The last capital begins the word behind it, so that a single one before it stands alone.
            var word = capitals switch { 0 => small >= 2, 1 => small >= 1, 2 => small == 0, _ => true };
            if (small > 0) word &= value[(i - small - Math.Min(capitals, 1))..i].ContainsAny("aeiouyAEIOUY");
            var digits = i;
            while (numbers && i < value.Length && char.IsAsciiDigit(value[i])) i++;
            if (!word && !(capitals + small == 0 && i > digits)) return false;
            if (i == value.Length || i == digits && char.IsAsciiLetterUpper(value[i])) continue;
            if (value[i] is not ('-' or '_' or '/' or '.' or '~')) return false;
            i++;
        }
        return true;
    }

    /// <summary>
    /// Where a value in quotes ends, and whether by its own quote rather than the line's end or that of the text the quotes are in. Told by the backslashes
    /// before each quote. Written once within another text, as JSON in JSON is, every backslash is two and every quote has one more; so the quotes of
    /// a text that is <c>d</c> deep have <c>2^d - 1</c>, one of its own characters more by a multiple of <c>2^d</c>, and one of a text it is in fewer.
    /// </summary>
    /// <param name="backslashes">How many are before the quote that begins it.</param>
    internal static (int End, bool Closed) EndOfQuoted(string text, int start, char quote, int backslashes)
    {
        var deep = 1 << BitOperations.TrailingZeroCount(backslashes + 1);
        var run = 0;
        for (var i = start; i < text.Length; i++)
        {
            var character = text[i];
            if (character is '\r' or '\n') return (i, false);
            if (character == '\\') { run++; continue; }
            var before = run;
            run = 0;
            if (character != quote) continue;
            if ((before + 1) % deep != 0) return (i - before, false);
            if ((before + 1) / deep % 2 == 0) continue;
            if (deep == 1 && before == 0)
            {
                // Doubled, as in YAML, SQL and PowerShell, or after PowerShell's own escape.
                if (i + 1 < text.Length && text[i + 1] == quote) { i++; continue; }
                if (i > start && text[i - 1] == '`') continue;
            }
            return (i - (deep - 1), true);
        }
        return (text.Length, false);
    }

    /// <summary>
    /// Where a parameter's value in an address ends: at the next parameter, or with the address. A bracket is a character of it as any, but for those that
    /// close one opened on the line before it, as a Markdown link's does, and what follows them.
    /// </summary>
    internal static int EndInAddress(string text, int start)
    {
        var end = start;
        for (; end < text.Length; end++)
        {
            var character = text[end];
            if (char.IsWhiteSpace(character) || character is '"' or '<' or '>' or '&' or '#' or '`') break;
            if (character == '\'' && !(end + 1 < text.Length && char.IsAsciiLetterOrDigit(text[end + 1]))) break;
            if (character != '\\') continue;
            // The whole run at once: what it is before is the same for each of them.
            var after = AfterBackslashes(text, end);
            if (after < text.Length && text[after] is '"' or '\'') break;
            end = after - 1;
            if (text.AsSpan(end).StartsWith(@"\u0026", StringComparison.OrdinalIgnoreCase)) break;
        }
        var open = 0;
        var line = Math.Max(0, start - 2000);
        if (text.AsSpan(line, start - line).LastIndexOfAny('\r', '\n') is >= 0 and var before) line += before + 1;
        for (; line < start; line++)
            if (text[line] == '(') open++;
            else if (text[line] == ')' && open > 0) open--;
        if (open == 0) return end;
        // Another link right after this one.
        if (text.IndexOf("](", start, end - start, StringComparison.Ordinal) is > 0 and var link && text.LastIndexOf('[', link, link - start) is > 0 and var other) end = other;
        for (; open > 0; open--)
        {
            var rest = text.AsSpan(start, end - start).TrimEnd(".,;:!?*_|]}");
            if (rest is not [.., ')']) break;
            end = start + rest.Length - 1;
        }
        return end;
    }

    private static int AfterBackslashes(string text, int at)
    {
        while (at < text.Length && text[at] == '\\') at++;
        return at;
    }

    /// <summary>How far a value is read for the semicolon that may show it to be in a connection string, or for the brace that ends it.</summary>
    private const int MostUntold = 1000;

    /// <summary>
    /// Where a bare password in a connection string ends: at the semicolon, spaces and all, or with the line or the text in quotes the string is in. ODBC's
    /// in braces ends with the brace that is not doubled, and may have a semicolon in it.
    /// </summary>
    internal static int EndInConnection(string text, int start, int limit) =>
        EndInBraces(text, start, limit) ?? WithoutSpaces(text, start, StopInConnection(text, start, limit));

    /// <summary>The end of one in braces; null for any other.</summary>
    private static int? EndInBraces(string text, int start, int limit)
    {
        if (start < limit && text[start] == '{')
            for (var i = start + 1; i < Math.Min(limit, start + MostUntold) && text[i] is not ('\r' or '\n'); i++)
            {
                if (text[i] != '}') continue;
                if (i + 1 < text.Length && text[i + 1] == '}') { i++; continue; }
                // With more after it, it is a part of the value and not around it.
                var rest = text.AsSpan(i + 1).TrimStart(" \t");
                if (rest is [] or [';' or '\r' or '\n' or '"' or '\'' or '\\', ..]) return i + 1;
                break;
            }
        return null;
    }

    /// <summary>Where any other stops, the spaces at its end and all. That is the same for each that begins right after an equals sign, and the spaces behind it, on the way there.</summary>
    private static int StopInConnection(string text, int start, int limit)
    {
        var end = start;
        for (; end < limit; end++)
        {
            var character = text[end];
            if (character is '\r' or '\n') break;
            // XML's own way to write a character has a semicolon too; the one for a quote ends the string.
            if (character == ';' && !InXml().IsMatch(text.AsSpan(start, end - start + 1)[^Math.Min(8, end - start + 1)..])) break;
            if (character == '&' && text.AsSpan(end).StartsWith("&quot;", StringComparison.Ordinal)) break;
            // Within a word it ends nothing.
            if (character is '"' or '\'' && !(end + 1 < text.Length && char.IsAsciiLetterOrDigit(text[end + 1]))) break;
            if (character != '\\') continue;
            var after = AfterBackslashes(text, end);
            if (after < text.Length && text[after] is '"' or '\'') break;
            end = Math.Min(after, limit) - 1;
        }
        return end;
    }

    private static int WithoutSpaces(string text, int start, int end)
    {
        while (end > start && text[end - 1] is ' ' or '\t') end--;
        return end;
    }

    /// <summary>
    /// The bare values in a text's connection strings, with another part of the string before them, asked for one after another. Behind one that is no password the look goes on right after its name, and
    /// each that begins within it ends where it does. So how far they go, and what is in them, is read once for all of them: read for each, a long line of such names took the square of its length.
    /// </summary>
    private sealed class BareInConnection(string text)
    {
        /// <summary>Where the last one read stops, and where it ends but for its spaces.</summary>
        private int _stop = -1, _end;
        private Contents _whole;
        /// <summary>The same up to the brace that is its last character.</summary>
        private Contents? _inBraces;

        /// <summary>Where the value at <paramref name="start"/> ends, which is after every one asked for before, and whether it is a password.</summary>
        public (int End, bool Password) At(int start, bool odbc)
        {
            // No more than MostUntold of it was read.
            if (EndInBraces(text, start, text.Length) is { } braced) return (braced, IsPasswordInConnection(text.AsSpan(start, braced - start), odbc));
            if (start > _stop)
            {
                _stop = StopInConnection(text, start, text.Length);
                _end = WithoutSpaces(text, start, _stop);
                (_whole, _inBraces) = (Contents.Of(text, start, _end), null);
            }
            var end = Math.Max(start, _end);
            var value = text.AsSpan(start, end - start);
            return (end, odbc && IsInBraces(value) ? (_inBraces ??= Contents.Of(text, start, end - 1)).IsStrongFrom(start + 1) : _whole.IsStrongFrom(start) && !IsReferenceInConnection(value));
        }
    }

    /// <summary>
    /// <see cref="IsPassword"/> for a value in a connection string, where nothing but a whole one is a reference: what only begins as one does is a password
    /// as any. A name alone in braces is a value put in by code, unless the string is ODBC's, whose braces are its own.
    /// </summary>
    private static bool IsPasswordInConnection(ReadOnlySpan<char> value, bool odbc) =>
        odbc && IsInBraces(value) ? IsStrong(value[1..^1]) : !IsReferenceInConnection(value) && IsStrong(value);

    private static bool IsInBraces(ReadOnlySpan<char> value) => value is ['{', not '{', .., '}'];

    /// <summary>Two are told by how they begin and end, whatever is between: a template's <c>{{…}}</c>, also behind $, and a shell's <c>$(…)</c>.</summary>
    private static bool IsReferenceInConnection(ReadOnlySpan<char> value) =>
        value is ['{', '{', .., '}', '}'] or ['$', '{', '{', .., '}', '}'] or ['$', '(', .., ')'] || ConnectionReference().IsMatch(value);

    /// <summary>
    /// Whether a value in the place of a password is one: not a reference to one, nor what stands for one yet to be given, and strong (<see cref="IsStrong"/>).
    /// </summary>
    private static bool IsPassword(ReadOnlySpan<char> value, bool variables) =>
        !Reference().IsMatch(value) && !(variables && Variables().IsMatch(value)) && IsStrong(value);

    /// <summary>
    /// Whether a value has what a word or a sentence has not: a digit, letters of both cases with a mark (and then more than one capital where it has
    /// spaces), or the end of Base64.
    /// </summary>
    private static bool IsStrong(ReadOnlySpan<char> value) => Contents.Of(value, 0, value.Length).IsStrongFrom(0);

    /// <summary>What tells whether a value is strong (<see cref="IsStrong"/>): where in a text each of it stands last, up to where the value ends. So it is known at once of every value that ends there.</summary>
    /// <param name="Capital">The last one, and <paramref name="CapitalBefore"/> the one before it.</param>
    /// <param name="At">The last @, which is no mark where it begins the value: before a name it is a parameter's in SQL.</param>
    /// <param name="Padding">Where the equals signs at the end begin.</param>
    /// <param name="NotBase64">The last character before them that Base64 has not.</param>
    private readonly record struct Contents(int End, int Digit, int Small, int Capital, int CapitalBefore, int Mark, int At, int Space, int Padding, int NotBase64)
    {
        /// <param name="from">Where the first of the values begins.</param>
        public static Contents Of(ReadOnlySpan<char> text, int from, int end)
        {
            var (digit, small, capital, capitalBefore, mark, at, space) = (-1, -1, -1, -1, -1, -1, -1);
            for (var i = from; i < end; i++)
            {
                var character = text[i];
                if (char.IsAsciiDigit(character)) digit = i;
                else if (char.IsAsciiLetterLower(character)) small = i;
                else if (char.IsAsciiLetterUpper(character)) (capitalBefore, capital) = (capital, i);
                else if (char.IsWhiteSpace(character)) space = i;
                else if (character == '@') at = i;
                else if (character is '!' or '#' or '%' or '^' or '*' or '~') mark = i;
            }
            var base64 = end > from ? text[from..end].TrimEnd('=') : default;
            return new(end, digit, small, capital, capitalBefore, mark, at, space, from + base64.Length, base64.LastIndexOfAnyExcept(Base64) is >= 0 and var other ? from + other : -1);
        }

        /// <summary>Whether the value that begins at <paramref name="start"/>, no earlier than the first, is strong.</summary>
        public bool IsStrongFrom(int start) => End - start >= 8
            && (Digit >= start && (Small >= start || Capital >= start)
                || Small >= start && (Mark >= start || At > start) && (Space >= start ? CapitalBefore : Capital) >= start
                || End - Padding is 1 or 2 && NotBase64 < start);
    }

    private static readonly SearchValues<char> Base64 = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/");

    /// <summary>Begins an expression of Azure's or a template's: <c>@Microsoft.KeyVault(…)</c>, <c>@{…}</c>.</summary>
    private const string Expression = """@(?:[A-Za-z_][\w.]{0,100})?[({\[]""";

    /// <summary>Begins a word that stands for a password yet to be given.</summary>
    private const string ToBeGiven = """(?i:your|change[-_\ ]?(?:me|this|it)|example|placeholder|redacted|dummy|todo|xxx)""";

    // An expression of a shell, a template, Azure ("@Microsoft.KeyVault(…)", "[parameters('…')]") or a format, a pattern, and a path. What
    // only begins with the same character is a password as any.
    [GeneratedRegex($$"""
        \A(?:\$[({]|{{Expression}}|%\w+%|%[sdv]|\{[^{}]*\}|\{\{|<[^<>]*>|\[.*\]\z|\^.*\$\z|\^\(|(?:~|\.{0,2})/[\w.-]+/|[A-Za-z]:[\\/]|https?://|{{ToBeGiven}})
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Reference();

    [GeneratedRegex("""\A(?:\$[A-Za-z_][\w:.]*)+\z""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Variables();

    // But for what IsReferenceInConnection tells by itself. Whole: names in braces or behind $, %NAME%, <what is meant> and [it], any number of them. As it begins: one of Azure's, which may
    // have a semicolon of its own, a call or an index in code, the end of a text that code goes on after, and a word for a password yet to be given.
    [GeneratedRegex($$"""
        \A(?:
            (?:\{(?:[0-9]+|[A-Za-z_][\w.]*(?:[(\[][^{}]*[)\]]|\?[?.][^{}]*)?)\ *(?::[\w.]+)?\}|\$\{[^{}]*\}|\$[A-Za-z_][\w:.]*|%\w+%|%\(\w+\)[sd]|\#\{[^{}]*\}\#?|<[^<>]*>|\[[^\[\]]*\])+\z
            |{{Expression}}|[A-Za-z_][\w.]*[(\[]["']|\{["'](?:[\s+&.,)]|\z)|{{ToBeGiven}})
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ConnectionReference();

    [GeneratedRegex("""&(?:amp|lt|gt|apos|#[0-9]{1,5}|#x[0-9A-Fa-f]{1,4});\z""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex InXml();

    [GeneratedRegex($$"""\A[\ \t]*;[\ \t]*{{ConnectionPart}}""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PartAfter();

    /// <summary>The forms the well-known services give their keys, and a private key's block, to the text's end where its own is missing.</summary>
    private const string KnownForms = """
        -----BEGIN[ A-Z]*PRIVATE\ KEY-----[\s\S]*?(?:-----END[ A-Z]*PRIVATE\ KEY-----|\z)
        | \b(?:sk|pk|rk)[-_](?:ant-|proj-|live[-_]|test[-_])?[A-Za-z0-9_-]{20,}
        | \b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}|glpat-[A-Za-z0-9_-]{20,}|npm_[A-Za-z0-9]{30,})
        | \bxox[abeoprs]-[A-Za-z0-9-]{10,}
        | \b(?:AKIA|ASIA)[0-9A-Z]{16}\b
        | \bAIza[0-9A-Za-z_-]{35}
        | \beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}
        | \bhv[sbr]\.[A-Za-z0-9_-]{20,}

        # A client secret of an Entra application, which is told by its fourth to sixth characters.
        | (?<![A-Za-z0-9_.~-])[A-Za-z0-9_.~-]{3}[0-9]Q~[A-Za-z0-9_.~-]{31,34}(?![A-Za-z0-9_~-])

        # Azure's own mark within the keys of a storage or Cosmos DB account, and of Service Bus or Event Hubs: also where no name is beside them, as in what "az storage account keys list" writes.
        | (?<![A-Za-z0-9+/])[A-Za-z0-9+/]{76}(?:\+ASt|ACDb)[A-Za-z0-9+/]{5}[AQgw]==
        | (?<![A-Za-z0-9+/])[A-Za-z0-9+/]{33}\+(?:ASb|AEh)[A-Za-z0-9+/]{5}[A-Za-z0-9+/]=(?!=)
        """;

    [GeneratedRegex(KnownForms, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Known();

    // PGP's block of a private key, in the same way. A look of its own: a line of the other kind within a block neither ends it nor is passed over with it.
    [GeneratedRegex("""-----BEGIN[ A-Z]*PRIVATE KEY BLOCK-----[\s\S]*?(?:-----END[ A-Z]*PRIVATE KEY BLOCK-----|\z)""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PgpBlocks();

    /// <summary>A quote, with the backslashes before it that it has within other texts.</summary>
    private const string Quote = """\\{0,7}["']""";

    /// <summary>Between a name and its value: the quote that ends the name and what sets it, all on one line.</summary>
    private const string Set = $$"""(?:{{Quote}})?[\ \t]*[=:][\ \t]*""";

    /// <summary><see cref="Set"/> and the quote that begins the value, for one that no quote can be in.</summary>
    private const string Is = $$"""{{Set}}(?:{{Quote}})?""";

    /// <summary>The quote that begins a value, kept as <c>q</c>, and the backslashes before it as <c>e</c> (<see cref="EndOfQuoted"/>).</summary>
    private const string Open = """(?<e>\\{0,7})(?<q>["'])""";

    /// <summary>Begins what is no password where it stands bare: a variable, a call, a placeholder, a path, which PWD is set to in every shell, or an operator.</summary>
    private const string NoPassword = $$"""(?![$%{<\[~/.=>^]|\#\{|{{Expression}}|[A-Za-z]:[\\/]|{{ToBeGiven}})""";

    /// <summary>Ends the name of what is told of a secret rather than the secret itself.</summary>
    private const string NotOfOne = """(?<!(?i:name|id|arn|ur[il]|path|version|type|sku|size|length|algorithm|ttl|expiry|group|location|region))""";

    /// <summary>The name of a secret within a longer one, up to its last word: a key only with the word that makes it one, since many are public, or are none (<c>monkey</c>).</summary>
    private const string SecretName = """
        (?![\w-]{0,80}(?i:public_?key))[\w-]{0,80}(?i:secret|passw(?:or)?d|passphrase|pwd|token(?!iz)
            |(?:api|access|account|storage|private|signing|master|encryption|shared|symmetric|primary|secondary|security|client|admin|auth|sas|function|host|service|license|subscription)[_-]?key(?!_?vault))[\w-]{0,80}
        """;

    /// <summary>What an ADO, ODBC or JDBC connection string says beside its password.</summary>
    private const string ConnectionPart = """(?i:\b(?:server|data\ source|host(?:name)?|addr(?:ess)?|user(?:\ ?id|name)?|uid|database|initial\ catalog|port|driver|provider|dsn|encrypt|integrated\ security|persist\ security\ info|trusted_connection|trustservercertificate|multipleactiveresultsets|application\ name|connect(?:ion)?\ ?timeout|pooling|ssl\ ?mode)[\ \t]*=)""";

    /// <summary>One parameter of an Azure shared access signature beside its <c>sig</c>, which without any is a parameter of something else.</summary>
    private const string SasParameter = """(?:(?<![A-Za-z0-9_])|(?<=\\u0026))(?:sv|se|sp|sr|ss)=""";

    /// <summary>Whether a value just begun is a parameter's in an address, where <c>&amp;</c> and <c>#</c> end it.</summary>
    private const string InAddress = """(?:[?&]|&amp;|\\u0026|[^\s\#]\#)[\w.\[\]-]{0,60}=""";

    /// <summary>The lines of a Terraform block until the one that closes it, which is as far in as the one that opened it (<c>i</c>).</summary>
    private const string TerraformLines = """\{[^\r\n}]{0,500}\r?\n(?:(?!\k<i>\})[^\r\n]{0,1000}\r?\n){0,60}?[\ \t]*""";

    // Each value has what code that only names a type or another variable has not: a digit, or the marks of Base64 or of a password. No look around a value
    // goes further than a number of characters, so that a long text of nothing but names takes no longer for each of them.
    [GeneratedRegex($$"""
        # AWS's secret key, which is always as long; also as "aws configure set" is given it.
        (?<name>(?i:secret_?access_?key)(?:{{Is}}|[\ \t]+["']?))[A-Za-z0-9+/]{40}(?![A-Za-z0-9+/=(\[]|\.[A-Za-z_])
        | (?<name>(?i:aws_session_token)[\ \t]+["']?)(?=[A-Za-z0-9+/]{0,200}[0-9+/])[A-Za-z0-9+/]{40,}={0,2}

        # Base64 by a key's name: Azure's connection strings and variables, the private key in a kubeconfig.
        | (?<name>(?i:(?:account|access|storage)[_-]?key|client-key-data){{Is}})
            (?=[A-Za-z0-9+/%]{0,200}[0-9+=])(?>[A-Za-z0-9+/%]{20,}={0,2})(?!\(|\[|\.[A-Za-z_])

        # The same key, or a token, in a YAML block: every line as far in as its first (b), and the blank ones between them.
        | (?<name>(?m:^)[\ \t-]*(?:client-key-data|(?:(?:id|access|refresh)-)?token)[\ \t]*:[\ \t]*[|>][0-9+-]{0,2}[\ \t]*(?:\#[^\r\n]*)?\r?\n(?>(?:[\ \t]*\r?\n)*)(?<b>[\ \t]+))
            (?=[A-Za-z0-9+/._~-]{16,}={0,2}[\ \t]*(?:[\r\n]|\z))(?>[^\s]+(?:[\ \t]*\r?\n(?>(?:[\ \t]*\r?\n)*)\k<b>(?=[\ \t]*[^\s])[^\r\n]+)*)

        # A token of letters alone, alone on its line in YAML or in quotes in JSON: longer than a name in code, less so under a kubeconfig's user.
        | (?<name>(?m:^)[\ \t-]*["']?(?:(?:id|access|refresh)-)?token["']?[\ \t]*:[\ \t]+["']?|["']token["'][\ \t]*:[\ \t]*["'])
            (?>[A-Za-z]{16,})(?:(?<=[A-Za-z]{24})|(?<=\buser:[\ \t]*\r?\n(?:[^\r\n]{0,300}\r?\n){0,4}[^\r\n]{0,300}))(?=["']|[\ \t]*(?:[\r\n]|\z)|[\ \t]+\#)

        # A shared access signature's, in an address, a connection string or a header.
        | (?<name>(?:(?<![A-Za-z0-9_])|(?<=\\u0026))sig=)(?=[A-Za-z0-9%+/_-]{20})
            (?:(?<={{SasParameter}}[^\s"'<>]{0,300}sig=)|(?=[^\s"'<>]{0,300}{{SasParameter}}))[A-Za-z0-9%+/_-]{20,}={0,2}

        # Vault's older tokens, which are only told by what is around them.
        | (?<name>(?i:vault[_-]?token){{Is}}|(?i:vault\ login)[\ \t]+)s\.[A-Za-z0-9]{24}(?![A-Za-z0-9])
        | (?<![\w.])s\.(?=[A-Za-z]{0,23}[0-9])[A-Za-z0-9]{24}(?![A-Za-z0-9])(?<=(?i:vault)[^\r\n]{0,130})

        | (?<name>\b(?i:bearer)[\ \t]+)(?=[A-Za-z0-9._~+/-]{0,200}[0-9])[A-Za-z0-9._~+/-]{20,}={0,2}
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Cloud();

    /// <summary>A password's name, or that of a Terraform variable for a secret in the environment.</summary>
    private const string PasswordName = $$"""
        (?:(?i:pass(?:word|wd|phrase)|pwd|client[_-]?secret)
            |(?i:(?<![A-Z0-9_])TF_VAR_(?=[A-Z0-9_]{0,80}(?:secret|passw(?:or)?d|token))[A-Z0-9_]{1,80}){{NotOfOne}})
        """;

    // Where a password in a connection string's quotes begins, with another part of the string before it (part) or not.
    [GeneratedRegex($$"""
        # Looked for behind it only where there is a quote.
        (?<![\w.$-])(?i:passw(?:or)?d|pwd)(?>[\ \t]*=[\ \t]*)(?={{Quote}})
            (?:(?<=(?<part>{{ConnectionPart}})[^\r\n]{0,300};[\ \t]*(?i:passw(?:or)?d|pwd)[\ \t]*=[\ \t]*))?{{Open}}
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex QuotedInConnection();

    // Where a password begins that PasswordValues reads: after its quote, as a parameter in an address, or in what may be a connection string.
    [GeneratedRegex($$"""
        # In quotes: by its name (p), as a Bicep parameter's default, and as a Terraform variable's that is marked or named as a secret.
        (?:(?<p>{{PasswordName}}{{Set}})
            |\bparam[\ \t]+(?=\w)(?>{{SecretName}}){{NotOfOne}}[\ \t]+string\??[\ \t]*=[\ \t]*
            |(?m:^)(?<i>[\ \t]*)variable[\ \t]+
                (?:"(?>{{SecretName}}){{NotOfOne}}"|"[^"\r\n]{0,80}"(?=[\ \t]*{{TerraformLines}}sensitive[\ \t]*=[\ \t]*true\b))
                [\ \t]*(?:{{TerraformLines}}|\{[^\r\n}]{0,500}?\b)default[\ \t]*=[\ \t]*)
        {{Open}}

        | (?<address>{{PasswordName}}=(?<={{InAddress}}))

        # With another part of a connection string before it (part), or it may be with one after it; ODBC's names its driver.
        | (?i:passw(?:or)?d|pwd)(?>[\ \t]*=[\ \t]*)(?!{{Quote}})
            (?:(?<=(?<part>{{ConnectionPart}})[^\r\n]{0,300};[\ \t]*(?i:passw(?:or)?d|pwd)[\ \t]*=[\ \t]*))?
            (?:(?<=(?<odbc>\b(?i:driver|dsn)[\ \t]*=)[^\r\n]{0,300}))?
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PasswordStarts();

    [GeneratedRegex($$"""
        (?<name>{{PasswordName}}{{Set}})(?<!{{InAddress}}){{NoPassword}}
            (?:
            # After a semicolon or a quote, which may be a connection string's: to the semicolon, but no further than a space.
            (?<=[;"']\ ?(?i:password|pwd)\ ?=\ ?)
                (?:(?=[^\s"';]{0,200}[0-9])(?=[^\s"';]{0,200}[A-Za-z])|(?=[^\s"';]{0,200}[A-Z])(?=[^\s"';]{0,200}[a-z])(?=(?>@?)[^\s"';]{0,200}[!\#%^*~@]))
                [^\s"';]{8,}

            # Any other, unless it is a call or an index in code.
            | (?![A-Za-z_][\w.]{0,100}[(\[])
                (?:(?=[^\s"';,(){}<>]{0,200}[0-9])(?=[^\s"';,(){}<>]{0,200}[A-Za-z])
                |(?=[^\s"';,(){}<>]{0,200}[A-Z])(?=[^\s"';,(){}<>]{0,200}[a-z])(?=.[^\s"';,(){}<>]{0,200}(?:[\#%^*~@]|![^\s.=,;)])|(?<=[A-Za-z_]=)!)
                |(?=[A-Za-z0-9+/]{6,200}={1,2}(?:\s|\z)))
                [^\s"';,(){}<>]{8,})
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex BarePasswords();

    // A value with a digit in it, so that code which only names a type or another variable is left as it is. NamedValues reads on where one is in quotes or
    // in an address.
    [GeneratedRegex($$"""
        (?<name>\b(?i:[A-Z0-9_-]{0,40}(?:api[_-]?key|secret|passw(?:or)?d|token|authorization)(?:{{Quote}})?\s*(?:=|:)\s*(?:bearer\s+)?)(?:{{Open}})?)(?!{{Expression}})(?=[^\s"',;]{0,200}[0-9])
            (?:(?<address>(?<={{InAddress}}))[^\s"'<>&\#]{8,}|(?<!{{InAddress}})[^\s"',;(){}<>]{8,})
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Named();

    /// <summary>Markdown's marks for bold, italic, struck out and code, which a text that is looked through as it is written still has.</summary>
    private const string Marks = "[*_`~]{0,5}";

    /// <summary>The end of a line that a shell reads on from: Bash's, PowerShell's or cmd's.</summary>
    private const string GoesOn = """[\\`^]\r?\n""";

    // The header's name, what sets it in a header, in JSON or in code (":", "=", "=>", ","), and the characters such a value may have, in JSON also as an escape. On a line below the
    // name or in a list only in quotes, as JSON has it: a heading may have a sentence below it. Which are one is BasicValues' to tell,
    // and whether underscores and tildes before it are marks (WithinMarks).
    [GeneratedRegex($$"""
        (?<name>(?i:authorization){{Marks}}(?:{{Quote}})?{{Marks}}\]?(?>\s*)(?:=>|[=:,]){{Marks}}
            (?:(?>[\ \t]*){{Marks}}(?:{{Quote}})?|(?>\s*)(?:\[(?>\s*))?{{Quote}})(?i:basic){{Marks}}(?>[\ \t]+(?:{{GoesOn}}[\ \t]*)?|{{GoesOn}}[\ \t]+)
            (?:{{Marks}}(?<=[*`]))?)
            (?:[A-Za-z0-9+/._~-]|\\{1,7}(?:/|u002[BbFf]))+(?:=|\\{1,7}u003[Dd]){0,2}
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex BasicStarts();

    /// <summary>JSON's escapes for a plus, a slash and an equals sign, with the backslashes they have within other texts.</summary>
    [GeneratedRegex("""\\{1,7}(?:/|u002[BbFf]|u003[Dd])""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Escapes();

    [GeneratedRegex($$"""\A(?:(?i:base-?64)|{{ToBeGiven}})""", RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 2000)]
    private static partial Regex StandsForBasic();
}
