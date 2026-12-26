namespace Sic.Core.Shell;

/// <summary>
/// Whether a data folder may be used by a check that turns things on and off for real, as the WSL check does: only one with nothing in it,
/// so that no settings anyone uses, whatever folder they are kept in, can be what it changes.
/// </summary>
public static class ScratchData
{
    /// <summary>Why <paramref name="directory"/> may not be used; null when it may.</summary>
    /// <param name="own">The folders SicTerm itself uses, which are refused even when they are empty, with all that is in them or that they are in.</param>
    public static string? Problem(string directory, IEnumerable<string> own)
    {
        if (!Path.IsPathFullyQualified(directory)) return "it is not a full path";
        var full = Within(directory);
        if (own.Select(Within).Any(folder => full.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(full, StringComparison.OrdinalIgnoreCase))) return "it is SicTerm's own";
        try
        {
            if (File.Exists(directory)) return "it is a file";
            // Where a link leads is not where it is said to be.
            for (var at = new DirectoryInfo(Path.TrimEndingDirectorySeparator(full)); at is not null; at = at.Parent)
                if (at.Exists && at.LinkTarget is not null) return "it is reached through a link";
            return Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any() ? "it is not empty" : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return "it cannot be read"; }

        static string Within(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
    }
}
