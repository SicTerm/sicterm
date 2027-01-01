namespace Sic.Core.Shell;

/// <summary>
/// A Path value as a list of folders: finding a program on it, asking whether a folder is on it, and adding one. Folders are
/// compared with their variables expanded, without case, quotes or a trailing backslash; that of a file is taken as it stands (<see cref="Holds"/>).
/// </summary>
public static class PathList
{
    /// <summary>
    /// The first <paramref name="file"/> in the folders of <paramref name="path"/> (the process's Path when null), as a full path; null when none holds it. A folder that is not
    /// given by its full path, such as <c>.</c> or <c>node_modules\.bin</c>, is passed over: it would be one of whatever folder SicTerm runs in, and anything could lie there.
    /// </summary>
    public static string? Find(string file, string? path = null, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        foreach (var folder in Folders(path ?? Environment.GetEnvironmentVariable("PATH")))
        {
            string candidate;
            try
            {
                var full = Environment.ExpandEnvironmentVariables(folder.Trim('"'));
                if (!Path.IsPathFullyQualified(full)) continue;
                candidate = Path.GetFullPath(Path.Combine(full, file));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="file"/>, a full path, lies in a folder that <paramref name="path"/> (the process's Path when null) gives by its full path. One found by way of a folder
    /// that is not, such as <c>.</c>, does not, though whatever found it may have written its path out in full. The variables of the entries alone are expanded: a folder whose very
    /// name is <c>%NAME%</c> is not the one that this stands for.
    /// </summary>
    public static bool Holds(string? path, string file)
    {
        if (Full(file) is not { } whole || Path.GetDirectoryName(whole) is not { } folder) return false;
        var holder = Path.TrimEndingDirectorySeparator(folder);
        return Folders(path ?? Environment.GetEnvironmentVariable("PATH")).Any(entry => Full(Key(entry)) is { } given && holder.Equals(Path.TrimEndingDirectorySeparator(given), StringComparison.OrdinalIgnoreCase));

        // Null for one that is not given in full, and for what is no path at all.
        static string? Full(string given)
        {
            try { return Path.IsPathFullyQualified(given) ? Path.GetFullPath(given) : null; }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        }
    }

    /// <summary>Whether <paramref name="folder"/> is one of the folders of <paramref name="path"/>.</summary>
    public static bool Contains(string? path, string folder)
    {
        var key = Key(folder);
        return Folders(path).Any(entry => Key(entry).Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// <paramref name="path"/> with <paramref name="folder"/> added at its end, where nothing it holds is put behind the new
    /// folder; null when the folder is already there. Every other entry comes back as it was written, variables unexpanded and
    /// empty entries kept, so the value can go back to the registry as it came.
    /// </summary>
    public static string? Append(string? path, string folder)
    {
        if (Contains(path, folder)) return null;
        var current = path ?? "";
        return current.Length == 0 ? folder : current.TrimEnd(';') + ";" + folder;
    }

    private static IEnumerable<string> Folders(string? path) => (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Key(string folder) => Path.TrimEndingDirectorySeparator(Environment.ExpandEnvironmentVariables(folder.Trim().Trim('"')));
}

/// <summary>What a PowerShell pane shows when it is waiting for a command, so text typed for the person lands at its prompt.</summary>
public static class ShellPrompt
{
    /// <summary>
    /// Whether the last line of <paramref name="screen"/> that holds anything is PowerShell's own prompt with nothing typed
    /// after it: "PS C:\Users\name>". A profile's own prompt does not match; the caller then waits for the screen to settle.
    /// </summary>
    public static bool Ready(string? screen)
    {
        var last = (screen ?? "").Split('\n').Select(line => line.TrimEnd()).LastOrDefault(line => line.Length > 0);
        return last is not null && last.StartsWith("PS ", StringComparison.Ordinal) && last.EndsWith('>');
    }
}
