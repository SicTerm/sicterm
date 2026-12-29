using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Sic.Core.Markdown;

namespace Sic.Core.Teams;

/// <summary>What a reply says of the work in its very first words; <see cref="None"/> unless it says so outright.</summary>
public enum CommsVerdict { None, Approved, Warning, BlockedOrFailed }

/// <summary>
/// A message between agents in a line or two, for its card in Team Comms: worked out once, as the line is added (<see cref="TeamCommsLog.Add"/>).
/// </summary>
/// <param name="Text">The summary, at most about <see cref="MaxChars"/> characters; empty for a message without text.</param>
/// <param name="HasMore">Something of the message is left out of <paramref name="Text"/> or shortened in it, its formatting included.</param>
/// <param name="VerdictWords">The words at the start of <paramref name="Text"/> that give the <paramref name="Verdict"/>; empty without one.</param>
/// <param name="OpenItems">The reply has a section of what is open, blocked or not done, and it is not "none".</param>
public sealed partial record CommsSummary(string Text, bool HasMore, CommsVerdict Verdict = CommsVerdict.None, string VerdictWords = "", bool OpenItems = false)
{
    public const int MaxChars = 100;

    /// <summary>A summary shorter than this takes the start of the sentence after it, too, where all of that does not fit.</summary>
    private const int ShortText = 40;

    /// <summary>The longest path left as it is.</summary>
    private const int LongPath = 24;

    /// <summary>The longest command left as it is.</summary>
    private const int LongCommand = 32;

    /// <summary>The most of one line that is looked at for the summary.</summary>
    private const int MostOfALine = 2000;

    // Around a code span in a line's text. The parser lets no control character through, so no message has them.
    private const char CodeStart = '\u0001', CodeEnd = '\u0002';

    /// <summary>The summary of a task, a follow-up or a reply; null for any other line, which is always shown as it is.</summary>
    /// <param name="summary">The lead's own summary of a task.</param>
    public static CommsSummary? Of(CommsKind kind, string? text, string? summary = null) => kind switch
    {
        CommsKind.Task => OfTask((text ?? "").Trim(), summary),
        CommsKind.Message => OfFollowUp((text ?? "").Trim()),
        CommsKind.Reply => OfReply((text ?? "").Trim()),
        _ => null
    };

    /// <summary>
    /// <paramref name="text"/> as Markdown with its line breaks kept: an agent's status lines stand one under the other without the two
    /// spaces Markdown asks for. Code is left as it is.
    /// </summary>
    public static MarkdownDocument Document(string? text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var fence = "";
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimStart();
            var mark = line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal) ? line[..(line.Length - line.TrimStart(line[0]).Length)] : "";
            if (fence.Length > 0)
            {
                if (mark.StartsWith(fence, StringComparison.Ordinal) && line.Trim() == mark) fence = "";
                continue;
            }
            if (mark.Length > 0) { fence = mark; continue; }
            if (line.Length > 0 && i + 1 < lines.Length && lines[i + 1].Trim().Length > 0) lines[i] += "  ";
        }
        return SafeMarkdown.Parse(string.Join('\n', lines));
    }

    /// <summary>The first sentence of <paramref name="text"/>, looked for from <paramref name="from"/> on (past a name that may have a full stop in it), and the rest.</summary>
    public static (string First, string Others) FirstSentence(string text, int from = 0)
    {
        var end = SentenceEnd(text, Math.Clamp(from, 0, text.Length));
        return (text[..end].Trim(), text[end..].Trim());
    }

    // ---- The three kinds ----

    private static CommsSummary OfTask(string full, string? summary)
    {
        if (TeamText.OneLine(summary) is { Length: > 0 } given) return Made(full, Cut(given));
        return Made(full, TaskFiles.SummaryOf(null, full, MaxChars) is { Length: > 0 } taken ? taken : Fallback(full, Lines(full)));
    }

    private static CommsSummary OfFollowUp(string full)
    {
        if (full.Length == 0) return new("", false);
        var lines = Lines(full);
        // What it quotes is there to be answered; the ask is in its own words.
        if (Own(lines) is { Count: > 0 } own) lines = own;
        var sentences = lines.Where(line => line.Kind == LineKind.Body && !IsLabel(line.Plain)).SelectMany(line => Sentences(line.Condensed)).Take(12).ToList();
        // Thanks, a greeting or a bare path is no ask; it is shown where there is nothing else.
        var at = sentences.FindIndex(sentence => !Pleasantry().IsMatch(sentence) && !IsPath(sentence));
        if (at < 0) at = 0;
        if (sentences.Count == 0) return Made(full, Fallback(full, lines));
        var ask = sentences[at];
        // "Please fix:" says nothing without what follows it.
        if (ask.EndsWith(':') && ask.Length < ShortText && at + 1 < sentences.Count) ask += " " + sentences[at + 1];
        return Made(full, Cut(ask));
    }

    private static CommsSummary OfReply(string full)
    {
        if (full.Length == 0) return new("", false);
        var lines = Lines(full);
        // What it quotes is another's: neither its verdict nor what it leaves open.
        var own = Own(lines);
        var open = HasOpenItems(own);
        var (sentences, first) = LeadSentences(own);
        if (sentences.Count == 0) return Made(full, Fallback(full, own.Count > 0 ? own : lines)) with { OpenItems = open };
        var (verdict, words) = VerdictOf(sentences[0]);
        if (verdict == CommsVerdict.Approved && IsQualifiedLater(own, first)) verdict = CommsVerdict.Warning;
        var text = sentences[0];
        foreach (var next in sentences.Skip(1))
        {
            var joined = text + (text[^1] is '.' or '!' or '?' or ':' or ';' or '…' ? " " : ". ") + next;
            if (joined.Length > MaxChars && text.Length >= ShortText) break;
            text = joined;
            if (joined.Length > MaxChars) break;
        }
        return Made(full, Cut(text)) with { Verdict = verdict, VerdictWords = words, OpenItems = open };
    }

    private static List<Line> Own(List<Line> lines) => [.. lines.Where(line => !line.Quoted)];

    private static CommsSummary Made(string full, string text) => new(text, text != full && text + "." != full);

    /// <summary>For a message with no sentence of its own: its first heading, what it consists of, or its start.</summary>
    private static string Fallback(string full, List<Line> lines) =>
        lines.FirstOrDefault(line => line.Kind == LineKind.Heading && !IsLabel(line.Plain) && !OpenLabel().IsMatch(line.Plain)) is { } title ? Cut(title.Condensed)
        : (lines.FirstOrDefault(line => line.Kind == LineKind.Body && !IsLabel(line.Plain)) ?? lines.FirstOrDefault(line => line.Plain.Length > 0)) is { } words ? Cut(words.Condensed)
        : lines.Any(line => line.Kind == LineKind.Code) ? "Code provided"
        : lines.Any(line => line.Kind == LineKind.Table) ? "Table provided"
        : Cut(TeamText.OneLine(full, MostOfALine));

    /// <summary>
    /// The sentences a reply opens with, as many as a summary may need: a verdict, from its heading or its line, and what follows it. It
    /// ends at the next heading, code or table once it says more than a verdict, and at a section of what is open. With them the line they begin on.
    /// </summary>
    private static (List<string> Sentences, int First) LeadSentences(List<Line> lines)
    {
        var sentences = new List<string>();
        var first = 0;
        bool OnlyVerdict() => sentences.Count == 1 && VerdictOf(sentences[0]) is { Verdict: not CommsVerdict.None } said && sentences[0].TrimEnd('.', '!', ':', ' ').Length == said.Words.Length;
        for (var i = 0; i < lines.Count && sentences.Sum(sentence => sentence.Length + 1) <= MaxChars; i++)
        {
            var line = lines[i];
            if (line.Kind is LineKind.Code or LineKind.Table)
            {
                if (sentences.Count > 0 && !OnlyVerdict()) break;
                continue;
            }
            if (OpenSection(lines, i) is { } section)
            {
                if (sentences.Count > 0) break;
                // "Blocked" that opens the reply is its verdict; any other section of what is open is not what it says first.
                if (!section.Open || VerdictOf(Opening(line.Condensed)).Verdict != CommsVerdict.BlockedOrFailed) { i = section.Last; continue; }
            }
            var text = sentences.Count == 0 ? Opening(line.Condensed) : line.Condensed;
            if (IsLabel(text)) { if (line.Kind == LineKind.Heading && sentences.Count > 0 && !OnlyVerdict()) break; continue; }
            if (line.Kind == LineKind.Heading)
            {
                if (sentences.Count > 0 && !OnlyVerdict()) break;
                if (sentences.Count > 0 || VerdictOf(text).Verdict == CommsVerdict.None) continue;
            }
            if (sentences.Count == 0) first = i;
            sentences.AddRange(Sentences(text));
        }
        return (sentences, first);
    }

    // ---- Verdicts ----

    /// <summary>
    /// The verdict <paramref name="sentence"/> opens with, and the words that give it. The negatives are looked for first, and an approval
    /// with anything attached to it is a warning, as is one that is qualified further on (<see cref="IsQualifiedLater"/>).
    /// </summary>
    private static (CommsVerdict Verdict, string Words) VerdictOf(string sentence)
    {
        if (Negative().Match(sentence) is { Success: true } negative) return (CommsVerdict.BlockedOrFailed, negative.Value);
        if (PartlyApproved().Match(sentence) is { Success: true } partly) return (CommsVerdict.Warning, partly.Value);
        if (Approved().Match(sentence) is not { Success: true } approved) return NoVerdict;
        var rest = sentence[approved.Length..];
        var qualified = Qualifier().IsMatch(NothingAttached().Replace(rest, ""));
        if (rest.Trim(' ', '.', '!').Length == 0) return (CommsVerdict.Approved, approved.Value);
        if (rest[0] == ' ' && char.IsLetterOrDigit(rest.TrimStart()[0]))
        {
            if (QualifierFirst().IsMatch(rest.TrimStart())) return (CommsVerdict.Warning, approved.Value);
            // "Approved for merge" is one; "Approved changes are in" and "Approved by Chris" are about another.
            if (!ApprovedFor().IsMatch(rest)) return NoVerdict;
        }
        else if (rest.TrimStart()[0] is not (',' or ';' or ':' or '.' or '!' or '(' or '-' or '–' or '—')) return NoVerdict;
        return (qualified ? CommsVerdict.Warning : CommsVerdict.Approved, approved.Value);
    }

    /// <summary>
    /// Whether what follows an approval on line <paramref name="first"/> takes some of it back. Up to the next heading that is anything asked
    /// for, or said against it; past that, where the evidence is, only what has to be done before it stands.
    /// </summary>
    private static bool IsQualifiedLater(List<Line> lines, int first)
    {
        var near = true;
        for (var i = first; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Kind is LineKind.Code or LineKind.Table) continue;
            if (i > first && line.Kind == LineKind.Heading) near = false;
            if (i > first && ConditionLabel().Match(line.Plain) is { Success: true } label)
            {
                var said = line.Plain[label.Length..].Trim();
                if (said.Length > 0 ? !SaysNone(said) : !label.Groups["none"].Success && SaysAnything(lines, i + 1, line.Kind == LineKind.Heading ? SectionEnd(lines, i) : lines.Count - 1)) return true;
                continue;
            }
            foreach (var sentence in Sentences(line.Plain).Skip(i == first ? 1 : 0))
                if (Condition().IsMatch(sentence) || near && IsQualification(sentence)) return true;
        }
        return false;
    }

    private static bool IsQualification(string sentence)
    {
        if (QualifierFirst().IsMatch(sentence) || Request().IsMatch(sentence) || Negative().IsMatch(sentence)) return true;
        // "No changes needed", "Nothing must be fixed".
        if (NothingFound().IsMatch(sentence) && !Exception().IsMatch(sentence)) return false;
        return Reservation().IsMatch(sentence) || Findings().IsMatch(sentence) && !Resolved().IsMatch(sentence);
    }

    private static readonly (CommsVerdict, string) NoVerdict = (CommsVerdict.None, "");

    private const string Ends = @"(?=\s*(?:$|[.:;,!(–—]|-\s)";

    [GeneratedRegex(@"^(?:not (?:yet )?approved\b"
        + @"|changes requested" + Ends + @"|\s+before\b)"
        + @"|request(?:ing)? changes" + Ends + @"|\s+(?:to|before|on|because|until)\b)"
        // "Failed: 0" and "Blocked (none)" are counts, and "Failed to reproduce it" may be good news: only the word on its own, or with its reason, is a verdict.
        + @"|(?:blocked|failed)(?!\s*[:=(\[–—-]*\s*(?:(?:0|zero|none|nothing|nil|n/a)\b|no\s*(?:$|[.,;)\]])|no (?:failures?|regressions?|blockers?)\b))"
        + @"(?:" + Ends + @"|\s+(?:because|due to)\b)|(?<=^blocked)(?=\s+(?:on|by|until|waiting)\b)))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Negative();

    [GeneratedRegex(@"^(?:conditionally|provisionally|partially|partly|mostly) approved\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartlyApproved();

    [GeneratedRegex(@"^approved(?![\w/]|-\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Approved();

    [GeneratedRegex(@"^\s+(?:for|to|as|and)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApprovedFor();

    [GeneratedRegex(@"\b(?:with|but|however|except|provided|subject|pending|conditional(?:ly)?|conditions?|once|if|unless|until|after|before|although|though|assuming|only|not|must|needs?|first|fix(?:es)?|required?|nits?|caveats?|minor|follow-?ups?|remaining)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Qualifier();

    [GeneratedRegex(@"^(?:with|but|however|except|provided|subject|pending|conditional(?:ly)?|once|if|unless|until|after|although|though|assuming|only|in principle|overall|mostly|partly|partially)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QualifierFirst();

    /// <summary>A sentence that asks for something.</summary>
    [GeneratedRegex(@"^(?:(?:please|then|also|just|now|first|next)[, ]+)*(?:fix|address|resolve|correct|change|update|add|remove|delete|drop|rename|replace|revert|restore|move|make|ensure|handle|rework|rewrite|rebase|run|rerun|re-run|retest|test|verify|check|confirm|wait|hold|consider|do not|don['’]t|merge (?:only|after|once|when)|you (?:must|should|need))\b(?!:)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Request();

    /// <summary>Words that hold something against what was approved.</summary>
    [GeneratedRegex(@"\b(?:but|however|except|unless|until|provided that|must|should|needs?|needed|required?|(?:has|have) to|remains?|remaining|before (?:the |it |this |you |we )?(?:merg|ship|land|releas)\w*|first[.!]?$|not (?:yet )?(?:tested|run|verified|checked|covered|fixed|done))(?!\w)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reservation();

    /// <summary>"Two findings below".</summary>
    [GeneratedRegex(@"\b(?:one|two|three|four|five|some|several|minor|[1-9][0-9]*)(?: \w+)? (?:nits?|findings?|issues?|concerns?|caveats?|blockers?|comments?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Findings();

    [GeneratedRegex(@"\b(?:fixed|resolved|addressed|closed|cleared|gone)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Resolved();

    [GeneratedRegex(@"^(?:nothing\b|none\b|(?:no|zero|0)(?: \w+)? (?:changes?|fix(?:es)?|findings?|issues?|nits?|caveats?|conditions?|concerns?|comments?|blockers?|regressions?|follow-?ups?|work)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NothingFound();

    /// <summary>What has to be done before an approval stands, wherever it is said.</summary>
    [GeneratedRegex(@"^(?:please )?(?:fix|address|resolve)\b(?!:)|\bmust[- ]fix\b(?!:)|(?<!nothing )\b(?:must|has to|have to|needs? to) be (?:fixed|addressed|resolved)\b|\b(?:fix|address|resolve)\b[^.!?]{0,80}\b(?:first|before)\b|\b(?:before|until) (?:the |it |this |you |we )?(?:merg|ship|land|releas)\w*|\b(?:do not|don['’]t) (?:merge|ship)\b|^not (?:yet )?approved\b|^request changes\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Condition();

    /// <summary>The label of a section, or a line, of such conditions.</summary>
    [GeneratedRegex(@"^(?:\d+[.)]\s+)?(?:(?:required|requested|needed|remaining|blocking|must[- ]fix) (?:changes?|fix(?:es)?|findings?|issues?|items?|work)|(?:changes?|fix(?:es)?) (?:required|requested|needed)|must[- ]fix|fix first|before (?:merg|ship|land|releas)\w*|conditions?|caveats?)(?:\s*\((?:(?<none>0|none)|\d+)\))?\s*(?::|–|—|-\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConditionLabel();

    /// <summary>"no nits", "without changes": nothing is attached.</summary>
    [GeneratedRegex(@"\b(?:no|zero|0|without)(?: \w+)? (?:fix(?:es)?|nits?|caveats?|conditions?|follow-?ups?|changes)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NothingAttached();

    /// <summary>A reply's first line without what stands before its words: an icon, and the label of its verdict.</summary>
    private static string Opening(string line)
    {
        var at = 0;
        while (at < line.Length && (char.IsSurrogate(line[at]) || char.IsWhiteSpace(line[at]) || line[at] is '\u200D' or '\uFE0F'
            || char.GetUnicodeCategory(line[at]) == System.Globalization.UnicodeCategory.OtherSymbol)) at++;
        // An icon alone is all it says.
        var text = at < line.Length ? line[at..] : line;
        while (VerdictLabel().Match(text) is { Success: true } label && label.Length < text.Length) text = text[label.Length..];
        return text;
    }

    [GeneratedRegex(@"^(?:(?:final|overall|review) )?(?:verdict|status|result)\s*(?::|–|—|-\s)\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VerdictLabel();

    /// <summary>A heading, or a line, that only says what comes next.</summary>
    private static bool IsLabel(string line)
    {
        var words = line.Trim().TrimEnd(':', ' ');
        return words.Length == 0 || TaskFiles.IsBoilerplate(words) || VerdictLabel().Match(words + ":") is { Success: true } label && label.Length == words.Length + 1
            || words.Equals("tl;dr", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^(?:(?:hi|hello|hey)(?: [\w-]+){0,3}|(?:thanks|thank you)(?: [\w-]+){0,5}|(?:great|good|nice|excellent) (?:work|job|catch|stuff)|ok|okay|perfect|great|understood|got it|noted)[.!,]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pleasantry();

    // ---- What is open ----

    private static bool HasOpenItems(List<Line> lines)
    {
        for (var i = 0; i < lines.Count; i++) if (OpenSection(lines, i) is { Open: true }) return true;
        return false;
    }

    /// <summary>The section of what is open that begins at line <paramref name="at"/>: whether anything is, and its last line. Null where none begins.</summary>
    private static (bool Open, int Last)? OpenSection(List<Line> lines, int at)
    {
        var line = lines[at];
        if (line.Kind is LineKind.Code or LineKind.Table || OpenLabel().Match(line.Plain) is not { Success: true } label) return null;
        var last = line.Kind == LineKind.Heading ? SectionEnd(lines, at) : at;
        if (line.Plain[label.Length..].Trim() is { Length: > 0 } said) return (!SaysNone(said), last);
        if (label.Groups["none"].Success) return (false, last);
        if (line.Kind == LineKind.Heading) return (SaysAnything(lines, at + 1, last), last);
        // A line of its own, in bold as a rule: what follows it, up to a heading, is what it is about.
        return at + 1 < lines.Count && lines[at + 1].Kind != LineKind.Heading ? (SaysAnything(lines, at + 1, at + 1), at + 1) : null;
    }

    /// <summary>The last line of the section under the heading at <paramref name="at"/>: the headings below its level are part of it.</summary>
    private static int SectionEnd(List<Line> lines, int at)
    {
        var last = at;
        while (last + 1 < lines.Count && !(lines[last + 1].Kind == LineKind.Heading && lines[last + 1].Level <= lines[at].Level)) last++;
        return last;
    }

    /// <summary>
    /// Whether the lines from <paramref name="from"/> to <paramref name="last"/> name anything: their first says so, or, where that is a
    /// heading, any heading among them that has not "none" alone under it.
    /// </summary>
    private static bool SaysAnything(List<Line> lines, int from, int last)
    {
        if (from > last) return false;
        if (lines[from].Kind != LineKind.Heading) return Says(lines[from]);
        for (var i = from; i <= last; i++)
        {
            if (lines[i].Kind != LineKind.Heading) continue;
            // One over deeper ones is named by them; one with nothing under it is what it says itself.
            if (i < last && lines[i + 1].Kind == LineKind.Heading && lines[i + 1].Level > lines[i].Level) continue;
            if (i == last || lines[i + 1].Kind == LineKind.Heading ? !SaysNone(lines[i].Plain) : Says(lines[i + 1])) return true;
        }
        return false;

        static bool Says(Line line) => line.Kind != LineKind.Body || !SaysNone(line.Plain);
    }

    private static bool SaysNone(string text) => NoneSaid().IsMatch(text.Trim(' ', '(', '*', '_')) && !Exception().IsMatch(text);

    [GeneratedRegex(@"^(?:\d+[.)]\s+)?(?:(?:still |left |(?:anything|what(?:['’]s| is)?) (?:still |left )?)?open(?: (?:items?|questions?|issues?|points?))?|blocked(?: on)?|blockers?|not (?:yet )?done)(?:\s*\((?:(?<none>0|none)|\d+)\))?(?:\s*(?::|–|—|-\s)\s*|\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OpenLabel();

    [GeneratedRegex(@"^(?:$|[-–—]+$|(?:none|nothing|nil|n/?a|0)(?!\w)|no\s*(?:$|[.,;!])|no(?: (?:known|open|remaining|outstanding|further|other))*(?: (?:items?|questions?|issues?|points?|blockers?))\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoneSaid();

    [GeneratedRegex(@"\b(?:but|except|besides|however|other than|apart from|although|though)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Exception();

    // ---- Lines and sentences ----

    private enum LineKind { Body, Heading, Code, Table }

    /// <param name="Marked">The line's text, its code spans between <see cref="CodeStart"/> and <see cref="CodeEnd"/>.</param>
    /// <param name="Quoted">It stands in a quote.</param>
    private sealed record Line(LineKind Kind, string Marked = "", int Level = 0, bool Quoted = false)
    {
        public string Plain { get; } = Marked.Replace(CodeStart.ToString(), "").Replace(CodeEnd.ToString(), "").Trim();

        /// <summary>With long paths and commands shortened.</summary>
        public string Condensed => _condensed ??= Condense(Marked);
        private string? _condensed;
    }

    private static List<Line> Lines(string text)
    {
        var lines = new List<Line>();
        Add(Document(text).Blocks, quoted: false);
        return lines;

        void Add(ImmutableArray<MarkdownBlock> blocks, bool quoted)
        {
            foreach (var block in blocks)
                switch (block)
                {
                    case MarkdownHeading heading: Put(new(LineKind.Heading, Bounded(Marked(heading.Content).Replace('\n', ' ')), heading.Level, quoted)); break;
                    case MarkdownParagraph paragraph: foreach (var line in Unwrapped(Marked(paragraph.Content).Split('\n'))) Put(new(LineKind.Body, line, Quoted: quoted)); break;
                    case MarkdownList list: foreach (var item in list.Items) Add(item.Content, quoted); break;
                    case MarkdownQuote quote: Add(quote.Content, quoted: true); break;
                    case MarkdownCodeBlock: lines.Add(new(LineKind.Code, Quoted: quoted)); break;
                    case MarkdownTable: lines.Add(new(LineKind.Table, Quoted: quoted)); break;
                }
        }

        void Put(Line line) { if (line.Plain.Length > 0) lines.Add(line); }
    }

    private static string Bounded(string line) => line.Length <= MostOfALine ? line : line[..MostOfALine];

    /// <summary>A paragraph's lines, those of a text wrapped by hand put together again; of each no more than is looked at.</summary>
    private static List<string> Unwrapped(string[] lines)
    {
        var whole = new List<string>();
        var joined = new StringBuilder();
        var last = "";
        foreach (var line in lines.Select(line => line.Trim()).Where(line => line.Length > 0))
        {
            var wrapped = last.Length > 0 && last[^1] is not ('.' or '!' or '?' or ':' or ';') && (char.IsLower(line[0]) || last.Length >= 60 && !StatusLine().IsMatch(line));
            if (!wrapped) End();
            // Past its bound a line only goes on; nothing more of it is kept.
            if (joined.Length > 0 && joined.Length < MostOfALine) joined.Append(' ');
            if (joined.Length < MostOfALine) joined.Append(line, 0, Math.Min(line.Length, MostOfALine - joined.Length));
            last = line;
        }
        End();
        return whole;

        void End()
        {
            if (joined.Length > 0) whole.Add(joined.ToString());
            joined.Clear();
        }
    }

    /// <summary>"Tests: 120 passed".</summary>
    [GeneratedRegex(@"^[\w -]{1,30}:(?:\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex StatusLine();

    private static string Marked(ImmutableArray<MarkdownInline> inlines)
    {
        var text = new StringBuilder();
        Append(inlines);
        return text.ToString();

        void Append(ImmutableArray<MarkdownInline> content)
        {
            foreach (var inline in content)
                switch (inline)
                {
                    case MarkdownText plain: text.Append(plain.Text); break;
                    case MarkdownCode code: text.Append(CodeStart).Append(code.Text.Replace('\n', ' ')).Append(CodeEnd); break;
                    case MarkdownEmphasis emphasis: Append(emphasis.Content); break;
                    case MarkdownStrong strong: Append(strong.Content); break;
                    case MarkdownStrikethrough strikethrough: Append(strikethrough.Content); break;
                    case MarkdownLink link: Append(link.Content); break;
                    case MarkdownLineBreak: text.Append('\n'); break;
                }
        }
    }

    private static IEnumerable<string> Sentences(string line)
    {
        for (var at = 0; at < line.Length;)
        {
            var end = SentenceEnd(line, at);
            if (line[at..end].Trim() is { Length: > 0 } sentence) yield return sentence;
            at = end;
        }
    }

    /// <summary>Where the sentence at <paramref name="from"/> ends: past its mark and what closes it, before a space. "e.g." and "1." end none.</summary>
    private static int SentenceEnd(string text, int from)
    {
        for (var i = from; i < text.Length; i++)
        {
            if (text[i] is not ('.' or '!' or '?')) continue;
            var end = i + 1;
            while (end < text.Length && text[end] is '.' or '!' or '?' or ')' or '"' or '\'' or '”' or '’') end++;
            if (end < text.Length && !char.IsWhiteSpace(text[end])) { i = end - 1; continue; }
            if (text[i] == '.')
            {
                var start = i;
                while (start > from && !char.IsWhiteSpace(text[start - 1])) start--;
                var word = text[start..i].TrimStart('(', '"', '\'');
                if (word.Length > 0 && word.All(char.IsAsciiDigit) && start == from || word.ToLowerInvariant() is "e.g" or "i.e" or "etc" or "vs" or "approx" or "cf") { i = end - 1; continue; }
            }
            return end;
        }
        return text.Length;
    }

    /// <summary>At most <see cref="MaxChars"/> characters of <paramref name="text"/>, ended at a word, with an ellipsis where it was cut.</summary>
    private static string Cut(string text)
    {
        if (text.Length <= MaxChars) return text;
        var cut = text.LastIndexOf(' ', MaxChars - 1);
        if (cut < MaxChars / 2) cut = char.IsHighSurrogate(text[MaxChars - 2]) ? MaxChars - 2 : MaxChars - 1;
        return text[..cut].TrimEnd(',', ';', ':', ' ', '-', '–', '—', '(', '[', '.') + "…";
    }

    // ---- Paths and commands ----

    /// <summary>A line with its long paths cut to their last part and its long commands to their name, so that what is said of them stays.</summary>
    private static string Condense(string marked)
    {
        if (marked.Length > MostOfALine) marked = marked[..MostOfALine];
        var text = new StringBuilder();
        foreach (var (part, index) in marked.Split(CodeStart).Select((part, index) => (part, index)))
        {
            var end = index == 0 ? -1 : part.IndexOf(CodeEnd);
            if (index > 0) text.Append(CondenseCode(end < 0 ? part : part[..end]));
            if (index == 0 || end >= 0) text.Append(CondensePlain(part[(end + 1)..]));
        }
        return TeamText.OneLine(text.ToString());
    }

    private static string CondenseCode(string code)
    {
        code = code.Trim();
        if (!code.Contains(" -", StringComparison.Ordinal) && FullPath().IsMatch(code)) return ShortPath(code);
        var words = code.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1 && Commands.Contains(words[0]) && (code.Length > LongCommand || words[0] == "git" && words[1] == "-C"))
            return words[0] + (Subcommand().IsMatch(words[1]) ? " " + words[1] : "") + " …";
        return CondensePlain(code);
    }

    private static string CondensePlain(string text) => Paths().Replace(GitOptions().Replace(text, "git …"), found =>
    {
        if (found.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return found.Value;
        var path = found.Value.TrimEnd('.', ',', ';', ':', ')', '\'');
        return ShortPath(path) + found.Value[path.Length..];
    });

    /// <summary>A long path's last part, with the line number that follows it; any other as it is.</summary>
    private static string ShortPath(string path)
    {
        if (path.Length <= LongPath) return path;
        var trimmed = path.TrimEnd('\\', '/');
        return trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..] is { Length: > 0 } leaf ? leaf : path;
    }

    private static bool IsPath(string sentence) => sentence.TrimEnd('.') is var path && !path.Contains(' ') && (FullPath().IsMatch(path) || FileName().IsMatch(path));

    private static readonly HashSet<string> Commands = new(StringComparer.Ordinal)
    {
        "git", "gh", "dotnet", "npm", "npx", "pnpm", "yarn", "node", "bun", "deno", "python", "python3", "py", "pip", "uv", "pwsh", "powershell", "cmd", "bash", "sh", "wsl",
        "cargo", "go", "make", "cmake", "msbuild", "docker", "kubectl", "az", "aws", "curl", "rg", "grep", "find", "sed", "winget", "sic"
    };

    [GeneratedRegex(@"^[a-z][\w-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Subcommand();

    [GeneratedRegex(@"^(?:[A-Za-z]:[\\/]|\\\\|~[\\/]|/[\w.@+-]+/)", RegexOptions.CultureInvariant)]
    private static partial Regex FullPath();

    [GeneratedRegex(@"^[\w.@+-]+\.[A-Za-z]\w{0,7}(?::\d[\d:,-]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex FileName();

    [GeneratedRegex(@"\bgit(?:\s+-[Cc]\s+(?:""[^""]*""|\S*[^\s.,;:)]))+", RegexOptions.CultureInvariant)]
    private static partial Regex GitOptions();

    // An address, kept whole; a Windows path, whose folders may be several words when each begins with a capital; one of Linux's; and one
    // within a repository, by its file's extension, so that "and/or" is none.
    private const string Part = @"[^\\/:*?""<>|\s]", LineNumber = @"(?::\d[\d:,-]*)?";

    [GeneratedRegex(@"https?://\S+"
        + @"|(?:(?<!\w)[A-Za-z]:[\\/]|(?<![\\\w])\\\\)(?:" + Part + @"*[^\\/:*?""<>|\s.,;](?: [A-Z(\-]" + Part + @"*)*[\\/])*" + Part + "*" + LineNumber
        + @"|(?<![\w:/.~\\])~?/(?:[\w.@+-]+/)+[\w.@+-]*" + LineNumber
        + @"|(?<![\w:/.@+\\-])(?:\.{1,2}[\\/])?(?:[\w.@+-]+[\\/])+[\w.@+-]*\.[A-Za-z]\w{0,7}" + LineNumber, RegexOptions.CultureInvariant)]
    private static partial Regex Paths();
}
