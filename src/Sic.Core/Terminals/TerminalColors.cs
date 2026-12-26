using System.Globalization;
using System.Text.RegularExpressions;
using Sic.Core.Appearance;

namespace Sic.Core.Terminals;

/// <summary>
/// One terminal's text and background color, as the page shows them: the theme's until the program sets its own (OSC 10 and 11) and again once
/// it takes that back (OSC 110 and 111). Kept from the output in its order, so a question is answered with the color that holds where it was asked.
/// A color in a spelling xterm does not read changes nothing there, so it changes nothing here. Not thread-safe.
/// </summary>
public sealed partial class TerminalColors(Func<TerminalPalette> theme)
{
    /// <summary>The program's own text and background color, rrggbb; null for the theme's.</summary>
    private readonly string?[] _own = new string?[2];

    /// <summary>
    /// Takes one <see cref="TerminalOscEventKind.Colors"/> report, and gives the answer to each question in it, in xterm's words. A 10 may go on with
    /// the background's part after its own; a third part is the cursor's, which the page answers.
    /// </summary>
    public IReadOnlyList<string> Take(string report)
    {
        var parts = report.Split(';');
        if (parts[0] is "110" or "111") { _own[parts[0] == "110" ? 0 : 1] = null; return []; }
        var answers = new List<string>();
        for (var (color, part) = (parts[0] == "10" ? 0 : 1, 1); color < 2 && part < parts.Length; color++, part++)
            if (parts[part] == "?") answers.Add(Answer(color));
            else if (Read(parts[part]) is { } set) _own[color] = set;
        return answers;
    }

    private string Answer(int color)
    {
        var shown = (_own[color] ?? (color == 0 ? theme().Foreground : theme().Background)).ToLowerInvariant();
        string Part(int at) => string.Concat(shown.AsSpan(at, 2), shown.AsSpan(at, 2));
        return "\u001b]" + (color == 0 ? "10" : "11") + ";rgb:" + Part(0) + "/" + Part(2) + "/" + Part(4) + "\u001b\\";
    }

    /// <summary>A color as xterm reads it, in eight bits a part: <c>rgb:</c> with one to four digits a part, scaled, or <c>#</c> with as many, cut.</summary>
    private static string? Read(string color)
    {
        if (Spelling().Match(color) is not { Success: true } match) return null;
        var scaled = color[0] != '#';
        var parts = scaled ? match.Groups["part"].Captures.Select(part => part.Value).ToArray() : [.. match.Groups["all"].Value.Chunk(match.Groups["all"].Length / 3).Select(part => new string(part))];
        if (parts.Any(part => part.Length != parts[0].Length)) return null;
        return string.Concat(parts.Select(part =>
        {
            var value = int.Parse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var most = (1 << 4 * part.Length) - 1;
            return (scaled ? (value * 255 * 2 + most) / (2 * most) : part.Length == 1 ? value << 4 : value >> 4 * (part.Length - 2)).ToString("x2", CultureInfo.InvariantCulture);
        }));
    }

    [GeneratedRegex(@"\A(?:rgb:(?<part>[0-9a-f]{1,4})/(?<part>[0-9a-f]{1,4})/(?<part>[0-9a-f]{1,4})|#(?<all>(?:[0-9a-f]{3}){1,4}))\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Spelling();
}
