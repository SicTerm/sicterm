using System.Diagnostics.CodeAnalysis;
using Sic.Core.Teams;

namespace Sic.Core.Hosts;

/// <summary>Text another host sent, made fit for a notice or the log: it can say anything, and is never SicTerm's own words.</summary>
public static class HostText
{
    /// <summary>The most of it a notice shows, and the most the log keeps, in characters.</summary>
    public const int NoticeLength = 300, LogLength = 2000;

    /// <summary>The text on one line without control characters, cut to <paramref name="max"/>.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? Line(string? text, int max = NoticeLength)
    {
        if (text is null) return null;
        var line = TeamText.OneLine(text, max + 1);
        var cut = line.Length > max;
        if (cut) line = line[..(max - 1)];
        // Never half of a character that takes two, whichever of the cuts went through it.
        if (line.Length > 0 && char.IsHighSurrogate(line[^1])) line = line[..^1];
        return cut ? line + "…" : line;
    }

    /// <summary>A message as the log keeps it. Its own line breaks stay, each line after the first set in, so that none can pass for an entry.</summary>
    public static string LogEntry(string message) => TeamText.Clean(message, int.MaxValue).Replace("\n", Environment.NewLine + "    ", StringComparison.Ordinal);
}
