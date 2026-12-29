using System.Globalization;
using System.Text.RegularExpressions;
using Sic.Core.Terminals;

namespace Sic.Core.Teams;

/// <summary>
/// What Antigravity shows of its usage limit: with <see cref="Menu"/>, its prompt for another plan, credits or another model, which waits on the user;
/// otherwise its message that the limit is reached. <see cref="Words"/> are the words of agy's own it was known by, never anything else on the screen.
/// <see cref="ThirdParty"/>: the message names the pool of the models that are not Google's. <see cref="ResetsIn"/>: how long until the reset, by the message.
/// </summary>
public sealed record AgyQuotaSign(bool Menu, string Words, bool ThirdParty = false, TimeSpan? ResetsIn = null)
{
    /// <summary>All the words of agy's that are there: a record of the conversation that has every one of them shows the same without agy meaning it.</summary>
    public IReadOnlyList<string> Parts { get; init; } = [Words];

    /// <summary>The letters of what stands under it: while they change, something is still being written there, and a sign in the middle of that is the agent's own words.</summary>
    public string Under { get; init; } = "";

    /// <summary>For a prompt, whether one of its choices is marked with a sign. One that is only drawn in another color is not told from the rest.</summary>
    public bool Chosen { get; init; }

    /// <summary>For a prompt, when the newest of its lines was drawn (<see cref="DrawnLine.At"/>): another number is another drawing of it, be it by the same words in the same place.</summary>
    public long Drawn { get; init; }
}

/// <summary>
/// Reads Antigravity's usage limit from its screen, since agy tells it nowhere else: it reports no state for it, and its transcript only stops (two sessions
/// that ended so, December 28, 2026). The words are those in agy 1.5.30's own program. The prompt itself was not seen drawn: its layout, a title with its choices
/// under it, is put together from those words. Nothing is taken from a word alone. A prompt is a line that is a title and nothing else with at
/// least two lines that are choices of agy's and nothing else close under it, at most one of them marked, and little after them; with none marked, as where the chosen one only has
/// another color, the choices also stand together, and <see cref="AgyQuotaSign.Chosen"/> says so to whoever counts the looks. A message is a line, or a few, that is
/// agy's whole sentence with its reset, and nothing else. A sentence about a limit, a list that explains one, or a percentage is neither.
/// </summary>
public static partial class AgyQuotaScreen
{
    /// <summary>How far under its title a prompt's choices are, and how many lines may follow them (its keys, agy's status line).</summary>
    private const int Height = 14, After = 8;
    /// <summary>The most lines a message is broken into.</summary>
    private const int Folds = 5;

    private static readonly HashSet<string> Titles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Quota limit reached", "Usage limit reached", "Out of AI credits", "Upgrade to keep going", "Upgrade Plan", "Upgrade your plan", "Upgrade your plan to continue"
    };

    private static readonly HashSet<string> Choices = new(StringComparer.OrdinalIgnoreCase)
    {
        "Switch model", "Switch model (/model)", "Not now", "Use AI credits", "Upgrade", "Upgrade Plan", "Upgrade your plan"
    };

    /// <summary>The sign on a screen of <paramref name="lines"/>, a prompt before a message; null without one.</summary>
    public static AgyQuotaSign? Read(IReadOnlyList<DrawnLine> lines) => Menu(lines) ?? Message(lines);

    private static AgyQuotaSign? Menu(IReadOnlyList<DrawnLine> lines)
    {
        for (var at = lines.Count - 1; at >= 0; at--)
        {
            if (lines[at].Marked || !Titles.Contains(Title(lines[at].Text))) continue;
            var (choices, marked, last, apart) = (new List<string>(), 0, at, false);
            for (var next = at + 1; next < lines.Count && lines[next].Row - lines[at].Row <= Height; next++)
            {
                if (Choice(lines[next].Text) is not { } choice) continue;
                apart |= choices.Count > 0 && lines[next].Row - lines[last].Row > 2;
                choices.Add(choice);
                if (lines[next].Marked) marked++;
                last = next;
            }
            if (choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2 || marked > 1 || marked == 0 && apart || lines.Count - 1 - last > After) continue;
            var title = Title(lines[at].Text);
            return new(true, title) { Parts = [title, .. choices.Distinct(StringComparer.OrdinalIgnoreCase)], Under = Under(lines, last), Chosen = marked == 1, Drawn = lines.Skip(at).Take(last - at + 1).Max(line => line.At) };
        }
        return null;

        static string Title(string text) => text.TrimEnd(':').TrimEnd();
        static string? Choice(string text) => Number().Replace(text, "") is var choice && Choices.Contains(choice) ? choice : null;
    }

    private static AgyQuotaSign? Message(IReadOnlyList<DrawnLine> lines)
    {
        for (var at = lines.Count - 1; at >= 0; at--)
        {
            // A marked line is something typed, or chosen.
            if (lines[at].Marked) continue;
            var text = lines[at].Text;
            for (var fold = 0; ; fold++)
            {
                if (Message(text) is { } sign) return lines.Count - 1 - at - fold > After ? null : sign with { Under = Under(lines, at + fold) };
                if (fold == Folds - 1 || at + fold + 1 >= lines.Count || lines[at + fold + 1] is not { Marked: false } more || more.Row != lines[at + fold].Row + 1) break;
                text += " " + more.Text;
            }
        }
        return null;
    }

    /// <summary>A clock, a count or a spinner's sign that goes on is no writing.</summary>
    private static string Under(IReadOnlyList<DrawnLine> lines, int last) => string.Concat(lines.Skip(last + 1).SelectMany(line => line.Text.Where(char.IsLetter)));

    /// <summary>The sign when <paramref name="text"/> as a whole is agy's message that a limit is reached, as its screen and its transcript's own error have it; else null.</summary>
    public static AgyQuotaSign? Message(string? text)
    {
        if (text is not { Length: > 0 and <= 600 } || Reached().Match(text.Trim()) is not { Success: true } match) return null;
        var time = TimeSpan.Zero;
        foreach (Capture part in match.Groups["part"].Captures)
        {
            if (!int.TryParse(part.Value.AsSpan(0, part.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var count)) return null;
            time += part.Value[^1] switch { 'd' => TimeSpan.FromDays(count), 'h' => TimeSpan.FromHours(count), 'm' => TimeSpan.FromMinutes(count), _ => TimeSpan.FromSeconds(count) };
        }
        // No window of agy's is longer than a week.
        if (time <= TimeSpan.Zero || time > TimeSpan.FromDays(8)) return null;
        return new(false, match.Groups["what"].Value, match.Groups["what"].Value.Contains("third-party", StringComparison.OrdinalIgnoreCase), time);
    }

    /// <summary>What stands before a choice: a sign that marks it or its place, which is none a list in the agent's own words begins with, and its number.</summary>
    [GeneratedRegex(@"^(?:[^\p{L}\p{N}\s\-*+•·–—""'`]\s+)?(?:\d{1,2}[.)] )?", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    /// <summary>
    /// "5-hour third-party usage limit reached. Switch to Gemini models or wait for your limit to reset. Resets in 4h16m2s.", as agy's own logs have it, with what it may put
    /// before it (a sign, "Error:"), and with one or two sentences of advice, which differ by plan. A quotation mark before it makes it somebody's words about it.
    /// </summary>
    [GeneratedRegex(@"^(?:[^\p{L}\p{N}\s""'`“”‘’«»(\[]{1,2}\s+)?(?:Error:\s+)?(?<what>(?:(?:5-hour|weekly)\s+)?(?:(?:third-party|individual)\s+)?(?:usage\s+limit|quota)\s+reached|You've\s+reached\s+your\s+quota\s+limit)\.(?:\s+(?:Please\s+)?(?:Switch|Upgrade|Wait)\b[^.""]{1,160}\.){0,2}\s+Resets\s+in\s+(?<part>\d{1,4}[dhms])+\.?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reached();
}
