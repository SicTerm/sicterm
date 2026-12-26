using System.Collections.Concurrent;
using Sic.Core.Hosts;
using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>
/// The names of the separate copies of a repository SicTerm makes for sub-agents (<see cref="TeamWorktrees"/>): the window says
/// "Separate copy of sicterm" where it would otherwise show a long path in a temporary folder, and "Separate copy" alone unless it
/// is sure of the repository. It also knows which repository each was made of, so a session in one is shown with the repository's
/// own (<see cref="ShownFolder"/>).
/// </summary>
public static class SeparateCopies
{
    /// <summary>Each copy's repository, by the key of the copy's folder (<see cref="HostPath.Key"/>); null for one that could not be told, which is not looked for again.</summary>
    private static readonly ConcurrentDictionary<string, string?> Repositories = new(FolderKeyComparer.Instance);

    /// <summary>The top folder of the repository each copy was made of, both as keys: what whoever made the copy said of it, or its saved record.</summary>
    private static readonly ConcurrentDictionary<string, string> Sources = new(FolderKeyComparer.Instance);

    /// <summary>How many copies made of one another are followed to the repository, so that records naming each other end somewhere.</summary>
    private const int MostCopies = 8;

    /// <summary>Takes the repository of a copy just made, on whatever host, so it is not read from the copy.</summary>
    /// <param name="host">The host the copy is on; null for this PC's Windows.</param>
    public static void Remember(TeamWorktree copy, HostTarget? host = null)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (KeyOfCopy(host, copy.WorktreePath) is { } key) Repositories[key] = RepositoryOf(copy);
        KeepSource(host, copy.WorktreePath, copy.RepoRoot);
    }

    /// <summary>The same of a copy made before SicTerm was started, by its sub-agent's saved record. A name that is none says nothing, nor does a folder that is none.</summary>
    /// <param name="host">The host the copy is on; null for this PC's Windows.</param>
    public static void Remember(SavedWorktree? copy, HostTarget? host = null)
    {
        KeepSource(host, copy?.Path, copy?.SourceRoot);
        if (copy is { Repository: { } name } && KeyOfCopy(host, copy.Path) is { } key && !name.Any(letter => char.IsControl(letter) || letter is '/' or '\\') && Named(name) is { } repository) Repositories[key] = repository;
    }

    /// <summary>The key of a copy's top folder; null for a folder in none, and for a path of another host's given as this PC's.</summary>
    private static string? KeyOfCopy(HostTarget? host, string? directory) =>
        HostPath.TryCreate(host, CopyRoot(directory), out var top) && (!top.Host.IsLocal || Path.IsPathFullyQualified(top.Path)) ? top.Key : null;

    private static void KeepSource(HostTarget? host, string? copy, string? source)
    {
        if (!HostPath.TryCreate(host, copy, out var top) || !HostPath.TryCreate(host, source, out var repository) || top.Host.IsLocal && !Path.IsPathFullyQualified(repository.Path)) return;
        // Only a copy's own top folder stands for another, so no record moves the sessions of any other folder.
        if (CopyRoot(top.Path) == top.Path && !top.Holds(repository)) Sources[top.Key] = repository.Key;
    }

    /// <summary>
    /// The folder a session is shown under: for one in a separate copy, the same folder of the repository the copy was made of, whose
    /// workspace the session belongs to; the folder as it was given for any other, and for a copy whose repository is not known. For what is
    /// shown alone: where a session starts, resumes or is opened, what a lead may start in, and what is removed go by the folder itself.
    /// It goes by what is remembered and never looks at a disk, being asked as the window is drawn.
    /// </summary>
    /// <param name="folder">The folder's key (<see cref="HostPath.KeyOf"/>).</param>
    /// <param name="listed">The folders the user chose: a copy, or a folder in one, that is among them is shown as itself.</param>
    public static string? ShownFolder(string? folder, IReadOnlyCollection<string>? listed = null)
    {
        var shown = folder;
        // Asked for every pane and conversation: any folder outside a copy is done at the first look.
        for (var copies = 0; copies < MostCopies; copies++)
        {
            if (CopyRoot(shown) is null || !HostPath.TryParse(shown, out var path) || CopyRoot(path.Path) is not { } root || !HostPath.TryCreate(path.Host, root, out var top)) return shown;
            if (listed?.Any(chosen => CopyRoot(chosen) is not null && FolderMarks.IsUnder(chosen, shown)) == true) return shown;
            var under = top.Under(path);
            // A step up in a Windows path may lead out of the copy.
            if (under.Split('\\', '/').Contains("..")) return shown;
            if (!Sources.TryGetValue(top.Key, out var source) || !HostPath.TryParse(source, out var repository)) return shown;
            var separator = path.Host.IsLocal ? '\\' : '/';
            shown = under.Length == 0 ? source : HostPath.Create(path.Host, repository.Path.TrimEnd(separator) + separator + under).Key;
        }
        return folder;
    }

    /// <summary>The folder name of the repository a copy was made of; null for one at the top of a drive.</summary>
    internal static string? RepositoryOf(TeamWorktree copy) => Named(copy.RepoRoot.TrimEnd('/', '\\').Split('/', '\\')[^1]);

    /// <summary>The words for a folder in a separate copy, "Separate copy of sicterm", or "Separate copy" when its repository is not known; null for any other folder.</summary>
    /// <param name="directory">The folder's key (<see cref="HostPath.KeyOf"/>), or the folder as its host writes it: a distribution's is then named only while every copy known at that path has one name.</param>
    public static string? Label(string? directory)
    {
        if (!HostPath.TrySplit(directory, out var host, out var own) || CopyRoot(own) is not { } root) return null;
        return Repository(host, root) is { } repository ? "Separate copy of " + repository : "Separate copy";
    }

    private static string? Repository(HostTarget? host, string root)
    {
        if (host is null && root.StartsWith('/'))
        {
            var named = Repositories.Where(copy => HostPath.TryParseHostKey(copy.Key, out var there) && there.Path == root).Select(copy => copy.Value).Distinct().Take(2).ToList();
            return named.Count == 1 ? named[0] : null;
        }
        if (KeyOfCopy(host, root) is not { } key) return null;
        // Asked for as rows and headers are drawn, so each copy's file is read once, found or not.
        return host is null ? Repositories.GetOrAdd(key, _ => Repository(root)) : Repositories.GetValueOrDefault(key);
    }

    /// <summary>The copy's own top folder, for a folder that is it or is in it: the one under SicTerm's worktrees folder; null for any other.</summary>
    public static string? CopyRoot(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        var parts = directory.Split('\\', '/');
        for (var index = 0; index + 2 < parts.Length; index++)
            if (parts[index].Equals("SicTerm", StringComparison.OrdinalIgnoreCase) && parts[index + 1].Equals(TeamWorktrees.FolderName, StringComparison.OrdinalIgnoreCase) && parts[index + 2].Length > 0)
                return directory[..(parts.Take(index + 3).Sum(part => part.Length + 1) - 1)];
        return null;
    }

    /// <summary>The folder name of the repository a copy was made of, from the line git keeps in the copy: "gitdir: C:/Repos/sicterm/.git/worktrees/name".</summary>
    internal static string? RepositoryIn(string? gitFile)
    {
        const string prefix = "gitdir:";
        var line = gitFile?.Split('\n')[0].Trim();
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parts = line[prefix.Length..].Trim().Split('/', '\\');
        var git = parts.Length - 3;
        if (git < 0 || parts[git + 1] != "worktrees") return null;
        // A bare repository has no .git folder; its own is named for it. Any other name is of a folder git's files were put in, and says nothing of the repository.
        return parts[git] == ".git" ? git > 0 ? Named(parts[git - 1]) : null : parts[git].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? Named(parts[git][..^4]) : null;
    }

    /// <summary>A folder's name when it is one: not a step of a relative path, nor a drive.</summary>
    private static string? Named(string name) => name is "" or "." or ".." || name.Contains(':') ? null : name;

    /// <summary>The most of a copy's <c>.git</c> file that is read: one line naming a folder, and nothing else.</summary>
    internal const int MostGitFileBytes = 4096;

    private static string? Repository(string root) => LocalRoot(root) is { } local ? RepositoryIn(ReadGitFile(local)) : null;

    /// <summary>
    /// A copy's folder as a full path of this PC's own disk; null for any other. A path of another host, or one on a share however its separators
    /// are written (<c>\/server/share</c> is <c>\\server\share</c> once it is a full path) or on a drive letter that stands for one, could hold
    /// the window; a link, the folder's own or of any above it, could lead anywhere.
    /// </summary>
    internal static string? LocalRoot(string root)
    {
        if (WindowsFolders.IsNetwork(root) || !Path.IsPathFullyQualified(root)) return null;
        try
        {
            var full = Path.GetFullPath(root);
            if (WindowsFolders.IsNetwork(full)) return null;
            return !FolderLinks.OnTheWayTo(full) && Directory.Exists(full) ? full : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The start of the <c>.git</c> file in <paramref name="root"/>, no more than <see cref="MostGitFileBytes"/>; null when it is not a plain file, is longer, or cannot be read.</summary>
    private static string? ReadGitFile(string root)
    {
        try
        {
            var file = new FileInfo(Path.Combine(root, ".git"));
            if (!file.Exists || file.LinkTarget is not null || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > MostGitFileBytes) return null;
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[MostGitFileBytes];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
