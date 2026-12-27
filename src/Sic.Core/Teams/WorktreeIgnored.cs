using Sic.Core.Hosts;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>
/// What of a worktree's ignored files would be lost with it: <c>git worktree remove</c> deletes them without a word. Build leftovers do not
/// count, nor does a file the main checkout has just the same. Whatever cannot be told keeps the worktree. Nothing is deleted here.
/// </summary>
internal static class WorktreeIgnored
{
    /// <summary>
    /// Folders that hold only what a build, a package manager or a tool's cache makes again. Names that also hold real work are left out on
    /// purpose: artifacts, build, out, logs, coverage, TestResults.
    /// </summary>
    private static readonly HashSet<string> LeftoverFolders = new(LocalPaths.Comparer)
    {
        "bin", "obj", "node_modules", "dist", "target", "__pycache__", ".venv", "venv", ".vs", ".gradle", ".next", ".nuxt", ".turbo", ".tox",
        ".cache", ".parcel-cache", ".pytest_cache", ".mypy_cache", ".ruff_cache"
    };

    /// <summary>Files a system leaves by itself, wherever they are.</summary>
    private static readonly HashSet<string> LeftoverFiles = new(LocalPaths.Comparer) { ".DS_Store", "Thumbs.db" };

    /// <summary>The most files and folders gone through; a worktree with more is kept.</summary>
    internal const int MostLooked = 20_000;
    /// <summary>The most bytes read to compare files with the main checkout's; a file past it counts as its own.</summary>
    private const long MostCompared = 64L << 20;
    private const int MostNamed = 3, NameLength = 60;

    /// <summary>What comes before the names in a reason: the log has the reason without them (<see cref="TeamWorktrees.LogWords"/>).</summary>
    internal const string LostMark = " would be lost: ", RepositoryMark = " holds a git repository: ";

    /// <summary>Whether an entry lies in a folder of a leftover's name, so that it matters whether the repository keeps files of its own there (<see cref="WorkFolders"/>).</summary>
    public static bool InLeftoverFolder(string entry) => entry.TrimEnd('/').Split('/')[..^1].Any(LeftoverFolders.Contains);

    /// <summary>The folders of a leftover's name that hold one of the <paramref name="tracked"/> files, from the worktree's top: what is ignored in those is no build's leftover by the folder's name alone.</summary>
    public static IReadOnlySet<string> WorkFolders(IEnumerable<string> tracked)
    {
        var folders = new HashSet<string>(LocalPaths.Comparer);
        foreach (var path in tracked)
            for (int start = 0, end; (end = path.IndexOf('/', start)) >= 0; start = end + 1)
                if (LeftoverFolders.Contains(path[start..end])) folders.Add(path[..end]);
        return folders;
    }

    /// <summary>
    /// Whether one of the submodules' folders, from the worktree's top, holds anything or cannot be read. Git makes an empty folder for a submodule
    /// that was not fetched, and says nothing of what is put there. One that is a link, or behind one, is not looked in and counts as holding something.
    /// </summary>
    public static bool SubmoduleHoldsFiles(IEnumerable<string> submodules, string worktree)
    {
        foreach (var path in submodules)
            try { if (Path.Combine(worktree, path) is var folder && (FolderLinks.Below(worktree, folder) || Directory.EnumerateFileSystemEntries(folder).Any())) return true; }
            catch (DirectoryNotFoundException) { }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { return true; }
        return false;
    }

    /// <summary>Why the worktree has to stay for its ignored files, naming a few; null when none would be a loss.</summary>
    /// <param name="ignored">The entries as <c>git status --ignored=matching</c> has them: from the worktree's top, a folder's ending in a slash.</param>
    /// <param name="main">The main checkout's top-level folder.</param>
    /// <param name="work">The folders of a leftover's name that are the repository's own (<see cref="WorkFolders"/>).</param>
    public static string? Problem(IEnumerable<string> ignored, string worktree, string main, int most = MostLooked, IReadOnlySet<string>? work = null)
    {
        // The first of each entry is named before a second of any, so that a full folder does not hide the one report beside it.
        List<string> firsts = [], others = [];
        var (count, looked, compared) = (0, 0, 0L);
        try
        {
            foreach (var entry in ignored)
            {
                var first = true;
                foreach (var (file, isRepository) in FilesOf(entry, worktree, work))
                {
                    if (isRepository) return "a folder of build leftovers" + RepositoryMark + Short(file!) + ".";
                    if (++looked > most)
                        return count == 0 ? "it has too many ignored files to go through." : "ignored files" + LostMark + string.Join(", ", Named()) + " and more.";
                    if (file is null || IsSame(file, worktree, main, ref compared)) continue;
                    count++;
                    var names = first ? firsts : others;
                    if (names.Count < MostNamed) names.Add(file);
                    first = false;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return "its ignored files could not be read.";
        }
        if (count == 0) return null;
        var named = Named();
        return (count == 1 ? "an ignored file" : count + " ignored files") + LostMark + string.Join(", ", named) + (count > named.Count ? " and " + (count - named.Count) + " more." : ".");

        List<string> Named() => [.. firsts.Concat(others).Take(MostNamed).Select(Short)];
    }

    /// <summary>
    /// The files of one entry that are no leftovers, from the worktree's top; null for each folder found and each leftover, which are looked at too.
    /// A folder passed over as a leftover that is itself a repository is given as one: a clone may hold commits that are nowhere else. No further look
    /// is taken inside. No link is followed: it is a file of its own.
    /// </summary>
    private static IEnumerable<(string? Path, bool IsRepository)> FilesOf(string entry, string worktree, IReadOnlySet<string>? work)
    {
        bool IsRepository(string folder) => IsThere(Path.Combine(worktree, folder, ".git"));
        var path = entry.TrimEnd('/');
        var parts = path.Split('/');
        var isFolder = entry.EndsWith('/');
        for (var depth = 1; depth < parts.Length; depth++)
            if (LeftoverFolders.Contains(parts[depth - 1]) && string.Join('/', parts[..depth]) is var passed && work?.Contains(passed) != true)
            {
                if (IsRepository(passed)) yield return (passed, true);
                else if (isFolder && IsRepository(path)) yield return (path, true);
                else yield return (null, false);
                yield break;
            }
        var info = isFolder ? new DirectoryInfo(Path.Combine(worktree, path)) : (FileSystemInfo)new FileInfo(Path.Combine(worktree, path));
        if (IsLeftover(parts[^1], isFolder, IsLink(info)))
        {
            yield return isFolder && !IsLink(info) && IsRepository(path) ? (path, true) : (null, false);
            yield break;
        }
        if (!isFolder || IsLink(info)) { yield return (path, false); yield break; }

        var folders = new Queue<(DirectoryInfo Folder, string Path)>([((DirectoryInfo)info, path)]);
        var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        yield return (null, false);
        while (folders.TryDequeue(out var next))
            foreach (var inner in next.Folder.EnumerateFileSystemInfos("*", all))
            {
                var (link, name) = (IsLink(inner), next.Path + "/" + inner.Name);
                if (IsLeftover(inner.Name, inner is DirectoryInfo, link)) yield return inner is DirectoryInfo && !link && IsRepository(name) ? (name, true) : (null, false);
                else if (inner is DirectoryInfo folder && !link)
                {
                    // Counted as it is found, so that no more are ever held than may be looked at.
                    folders.Enqueue((folder, name));
                    yield return (null, false);
                }
                else yield return (name, false);
            }
    }

    /// <summary>Whether something is there; one that cannot be told fails it.</summary>
    private static bool IsThere(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static bool IsLeftover(string name, bool isFolder, bool isLink) => isFolder || isLink
        ? LeftoverFolders.Contains(name)
        : LeftoverFiles.Contains(name) || name.EndsWith(".pyc", LocalPaths.Comparison);

    // One that is not there has every attribute, and is then no folder to go into.
    private static bool IsLink(FileSystemInfo info) => info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>Whether the main checkout has the same file with the same content, reached through no link, so that nothing is lost with this one.</summary>
    private static bool IsSame(string path, string worktree, string main, ref long compared)
    {
        try
        {
            FileInfo here = new(Path.Combine(worktree, path)), there = new(Path.Combine(main, path));
            if (IsLink(here) || !there.Exists || here.Length != there.Length || compared + here.Length > MostCompared) return false;
            for (var at = path.Length; at > 0; at = path.LastIndexOf('/', at - 1))
                if (IsLink(new FileInfo(Path.Combine(main, path[..at])))) return false;
            // Nothing to read, and a pipe, which has no length either, is never opened.
            if (here.Length == 0) return true;
            compared += here.Length;
            using var one = Open(here);
            using var other = Open(there);
            var (left, right) = (new byte[64 * 1024], new byte[64 * 1024]);
            while (true)
            {
                var read = one.ReadAtLeast(left, left.Length, throwOnEndOfStream: false);
                if (read != other.ReadAtLeast(right, right.Length, throwOnEndOfStream: false) || !left.AsSpan(0, read).SequenceEqual(right.AsSpan(0, read))) return false;
                if (read < left.Length) return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }

        static FileStream Open(FileInfo file) => new(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    /// <summary>A path for a line of text: its end, where the file's name is, when it is long.</summary>
    private static string Short(string path)
    {
        var line = HostText.Line(path, HostText.LogLength);
        if (line.Length <= NameLength) return line;
        var end = line[^(NameLength - 1)..];
        return "…" + (char.IsLowSurrogate(end[0]) ? end[1..] : end);
    }
}
