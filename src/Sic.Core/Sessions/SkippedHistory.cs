using Sic.Core.Agents;

namespace Sic.Core.Sessions;

/// <summary>
/// What is said of the conversation files a refresh could not read, and which of them it was said of before: each once, whatever number of refreshes
/// and launches meets it again, until the file changes (its size or write time). A refresh runs in the background, so a file nobody repairs would
/// otherwise put the same notice up over the terminals again and again.
/// </summary>
public static class SkippedHistory
{
    /// <summary>The most skipped files a refresh names, and the most kept as told.</summary>
    public const int MostTold = 2000;

    public static string Title(int count) => count == 1 ? "Skipped 1 unreadable conversation file" : "Skipped " + count + " unreadable conversation files";

    /// <summary>
    /// What happened to the files, with their agents named: damage only of those that were read and found damaged, since one that another program holds, or that may not be
    /// opened, is likely whole.
    /// </summary>
    public static string Message(IReadOnlyList<(string Agent, bool Damaged)> files)
    {
        ArgumentOutOfRangeException.ThrowIfZero(files.Count);
        const string often = " damaged or incomplete (often after an unexpected shutdown)", rest = ". Other conversations are unaffected, and no files were changed.";
        var one = files.Count == 1;
        var names = files.Select(file => file.Agent).Distinct(StringComparer.Ordinal).ToList();
        var which = one ? (names[0] is [var first, ..] && "AEIOUaeiou".Contains(first) ? "An " : "A ") + names[0] + " history file"
            : names.Count == 1 ? files.Count + " " + names[0] + " history files"
            : files.Count + " history files from " + string.Join(", ", names.SkipLast(1)) + " and " + names[^1];
        var damaged = files.Count(file => file.Damaged);
        return which + (damaged == 0 ? " could not be read"
            : damaged == files.Count ? (one ? " looks" : " look") + often + " and couldn't be read"
            : " could not be read; " + damaged + (damaged == 1 ? " looks" : " look") + often) + rest;
    }

    /// <summary>The files of <paramref name="skipped"/> not told of as they are now, each once.</summary>
    public static IReadOnlyList<(AgentDefinition Agent, HistoryFileStamp File, bool Damaged)> Untold(IEnumerable<HistoryFileStamp> told, IEnumerable<(AgentDefinition Agent, HistoryFileStamp File, bool Damaged)> skipped)
    {
        var known = told.ToHashSet();
        return skipped.Where(item => known.Add(item.File)).ToList();
    }

    /// <summary>
    /// <paramref name="told"/> with <paramref name="files"/> added, in place of what was kept of the same files as they were. Past
    /// <see cref="MostTold"/> the longest kept go first. One that this refresh did not meet stays: its agent may be switched off for now.
    /// </summary>
    public static List<HistoryFileStamp> Tell(IEnumerable<HistoryFileStamp> told, IReadOnlyCollection<HistoryFileStamp> files)
    {
        var paths = files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        return told.Where(file => !paths.Contains(file.Path)).Concat(files).TakeLast(MostTold).ToList();
    }
}
