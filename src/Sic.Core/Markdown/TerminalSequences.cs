using System.Text;

namespace Sic.Core.Markdown;

/// <summary>
/// Text without what a terminal would act on: whole escape sequences, with what they carry (CSI; OSC, a link's address or a clipboard's
/// text among them; DCS, SOS, PM and APC, each to its terminator), then every other control character but tab and line feed.
/// Line ends become LF. One pass, whatever the text.
/// </summary>
public static class TerminalSequences
{
    /// <summary>Stands where something was taken out, until <see cref="InAddresses"/> has looked: no text has one by then.</summary>
    private const char Cut = '\0';
    private const char Escape = '\x1b', Bell = '\a', Cancel = '\x18', Substitute = '\x1a', StringEnd = '\x9c';

    public static string Strip(string text) => Strip(text, mark: false);

    /// <summary>
    /// <see cref="Strip(string)"/> for Markdown: where something was taken out of a link's address, U+FFFD stands in its place, which no address may have
    /// (<see cref="SafeLink"/>). An address is never one that its author's text did not have whole.
    /// </summary>
    internal static string StripForLinks(string text) => InAddresses(Strip(text, mark: true));

    private static string Strip(string text, bool mark)
    {
        ArgumentNullException.ThrowIfNull(text);
        var kept = new StringBuilder(text.Length);
        // Set once a control string ran to the text's end: none after it has an end either, so none is looked for again.
        var unended = false;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == Escape)
            {
                Mark();
                i = i + 1 >= text.Length ? i + 1 : text[i + 1] switch
                {
                    '[' => Csi(text, i + 2),
                    ']' or 'P' or 'X' or '^' or '_' => ControlString(text, i + 2, ref unended),
                    // Two characters, or more with intermediates between them (a character set's choice, say).
                    >= ' ' and <= '~' => Short(text, i + 1),
                    _ => i + 1
                };
                continue;
            }
            if (c == '\x9b') { Mark(); i = Csi(text, i + 1); continue; }
            if (c is '\x90' or '\x98' or '\x9d' or '\x9e' or '\x9f') { Mark(); i = ControlString(text, i + 1, ref unended); continue; }
            i++;
            if (c == '\r') { kept.Append('\n'); if (i < text.Length && text[i] == '\n') i++; }
            else if (c is '\n' or '\t') kept.Append(c);
            else if (char.IsControl(c) || IsDirectionOverride(c)) Mark();
            // Half a character is none: the replacement character stands for it.
            else if (char.IsHighSurrogate(c) && i < text.Length && char.IsLowSurrogate(text[i])) kept.Append(c).Append(text[i++]);
            else kept.Append(char.IsSurrogate(c) ? '\uFFFD' : c);
        }
        return kept.ToString();

        void Mark() { if (mark && (kept.Length == 0 || kept[^1] != Cut)) kept.Append(Cut); }
    }

    /// <summary>
    /// U+FFFD for each <see cref="Cut"/> in what may be a link's address, from "](" to where <see cref="MarkdownInlineParser"/> ends one, and nothing for any other. What
    /// only looks like an address counts as one; one inside another is followed with it, by the parentheses open since.
    /// </summary>
    private static string InAddresses(string text)
    {
        if (!text.Contains(Cut)) return text;
        var kept = new StringBuilder(text.Length);
        // True for a parenthesis that begins an address.
        var open = new Stack<bool>();
        var addresses = 0;
        // The newest address has nothing yet but the space, and the quote marks of a next line, that may come before it; and one in angle brackets is open.
        bool unbegun = false, angled = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == Cut)
            {
                if (addresses == 0 && !angled) continue;
                kept.Append('\uFFFD');
                unbegun = false;
                continue;
            }
            kept.Append(c);
            if (c == '(' && kept.Length > 1 && kept[^2] == ']') { open.Push(true); addresses++; unbegun = true; continue; }
            if (addresses == 0 && !angled) continue;
            if (unbegun)
            {
                if (c is ' ' or '\t' or '\n' or '>') continue;
                unbegun = false;
                if (c == '<') { angled = true; continue; }
            }
            if (angled && c is '>' or '<' or '\n') angled = false;
            switch (c)
            {
                case ' ' or '\t' or '\n': open.Clear(); addresses = 0; break;
                case '\\' when i + 1 < text.Length && text[i + 1] is '(' or ')' or '_' or '*': kept.Append(text[++i]); break;
                case '(': open.Push(false); break;
                case ')' when open.TryPop(out var began) && began: addresses--; break;
            }
        }
        return kept.ToString();
    }

    /// <summary>The bidirectional embeddings, overrides and isolates, which make text read as other than it is.</summary>
    private static bool IsDirectionOverride(char c) => c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';

    /// <summary>Where a CSI's end is, from after its introducer; that same place for one that is not whole, whose characters then stay as text.</summary>
    private static int Csi(string text, int from)
    {
        var i = from;
        while (i < text.Length && text[i] is >= '0' and <= '?') i++;
        while (i < text.Length && text[i] is >= ' ' and <= '/') i++;
        return i < text.Length && text[i] is >= '@' and <= '~' ? i + 1 : from;
    }

    private static int Short(string text, int from)
    {
        var i = from;
        while (i < text.Length && text[i] is >= ' ' and <= '/') i++;
        return i < text.Length && text[i] is >= '0' and <= '~' ? i + 1 : from;
    }

    /// <summary>
    /// Where a control string's end is: after BEL or ST, after CAN or SUB, which cancel it, or at any other escape, which does too. One that never
    /// ends loses its introducer alone, so that a stray one does not take the rest of the text with it.
    /// </summary>
    private static int ControlString(string text, int from, ref bool unended)
    {
        if (unended) return from;
        for (var i = from; i < text.Length; i++)
        {
            if (text[i] is Bell or StringEnd or Cancel or Substitute) return i + 1;
            if (text[i] == Escape) return i + 1 < text.Length && text[i + 1] == '\\' ? i + 2 : i;
        }
        unended = true;
        return from;
    }
}
