using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>Links on the way to a folder SicTerm writes in: a junction or a symbolic link there would take what it writes somewhere else.</summary>
internal static class FolderLinks
{
    /// <summary>
    /// Whether a folder below <paramref name="root"/>, down to <paramref name="path"/> itself, is a link, or cannot be told not to be one. A path
    /// that is not under <paramref name="root"/> counts as one: nothing says where it leads. A folder that is not there yet is none, nor is any
    /// below it. <paramref name="root"/> itself is not looked at.
    /// </summary>
    internal static bool Below(string root, string path)
    {
        string top, full;
        try
        {
            top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
        // A drive's root keeps its separator.
        var under = Path.EndsInDirectorySeparator(top) ? top : top + Path.DirectorySeparatorChar;
        if (!full.StartsWith(under, LocalPaths.Comparison) || full.Length == under.Length) return true;
        var at = top;
        foreach (var part in full[under.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            at = Path.Combine(at, part);
            try
            {
                var folder = new DirectoryInfo(at);
                // A link that leads nowhere is not there either, but it is a link.
                if (folder.LinkTarget is not null) return true;
                if (!folder.Exists) return false;
                if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="path"/>, a full one, or any folder above it up to the top of its drive is a link (<see cref="Below"/>); the top
    /// itself is none. What a link leads to is not looked at.
    /// </summary>
    internal static bool OnTheWayTo(string path) => Path.GetPathRoot(path) is not { Length: > 0 } root || path.Length > root.Length && Below(root, path);
}
