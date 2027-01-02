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

    /// <summary>The top folder of the repository each copy was made of, both as keys, and the id of the copy's own record, null for one without: what whoever made the copy said of it, or its saved record.</summary>
    private static readonly ConcurrentDictionary<string, (string Repository, string? RecordId)> Sources = new(FolderKeyComparer.Instance);

    /// <summary>The folders SicTerm makes worktrees in besides the ones known by their names, each as a full path without a separator at its end (<see cref="UseRoot"/>).</summary>
    private static readonly ConcurrentDictionary<string, byte> Roots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes the folder this SicTerm makes its worktrees in (<see cref="TeamWorktrees.DurableRoot(string)"/>): what is in that very folder is a separate copy from
    /// then on. Its name says nothing by itself, so a folder named worktrees anywhere else is none.
    /// </summary>
    public static void UseRoot(string root) => Roots.TryAdd(HostPath.NormalizeLocal(Path.GetFullPath(root)), 0);

    /// <summary>
    /// The copies known one by one, by their folders' full paths: in a folder the user chose (<see cref="CopiesFolder"/>) only these are copies, and every other
    /// folder there is the user's own.
    /// </summary>
    private static readonly ConcurrentDictionary<string, byte> Known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Takes the copies in the folders the user chose, by their saved records (<see cref="WorktreeRecords"/>). None is looked at.</summary>
    public static void UseChosen(WorktreeFolders folders, string dataDirectory)
    {
        if (folders.Chosen.Count == 0) return;
        foreach (var record in new WorktreeRecords(dataDirectory).Read().Records)
            if (Path.GetDirectoryName(record.Path) is { } parent && folders.Chosen.Any(root => TeamWorktrees.SamePath(parent, root)))
                Remember(new TeamWorktree(record.Source, record.Path, record.Path, record.Branch, record.BaseCommit) { RecordId = record.Id });
    }

    /// <summary>What is known of each distribution, for where it has this PC's drives. Replaced, never changed.</summary>
    private static volatile IReadOnlyDictionary<HostTarget, WslCapabilities> s_drives = new Dictionary<HostTarget, WslCapabilities>();

    /// <summary>Takes where the distributions have this PC's drives, in place of what was taken before: a copy on one is the same copy by the path it has there.</summary>
    public static void UseDrives(IEnumerable<(HostTarget Host, WslCapabilities Known)> distributions) =>
        s_drives = distributions.Where(one => one.Known.Drives is not null).DistinctBy(one => one.Host).ToDictionary(one => one.Host, one => one.Known);

    /// <summary>
    /// The folder on this PC's own drives that a distribution's path is, and what is known of the distribution; null for any other path. A path
    /// that comes without its host is one only while every distribution that has it on a drive has the same folder there.
    /// </summary>
    private static (string Windows, WslCapabilities There)? OnDrive(HostTarget? host, string path)
    {
        var drives = s_drives;
        if (drives.Count == 0 || !path.StartsWith('/')) return null;
        if (host is not null) return drives.TryGetValue(host, out var there) && there.ToWindows(path) is { } folder ? (folder, there) : null;
        var found = drives.Values.Select(known => (Windows: known.ToWindows(path), There: known)).Where(one => one.Windows is not null).DistinctBy(one => one.Windows).Take(2).ToList();
        return found is [var only] ? (only.Windows!, only.There) : null;
    }

    /// <summary>How many copies made of one another are followed to the repository, so that records naming each other end somewhere.</summary>
    private const int MostCopies = 8;

    /// <summary>Takes the repository of a copy just made, on whatever host, so it is not read from the copy.</summary>
    /// <param name="host">The host the copy is on; null for this PC's Windows.</param>
    public static void Remember(TeamWorktree copy, HostTarget? host = null)
    {
        ArgumentNullException.ThrowIfNull(copy);
        // It may be in a folder of the user's choosing, which says nothing of what is in it.
        if (host is null or { IsLocal: true } && HostPath.NormalizeLocal(copy.WorktreePath) is { Length: > 0 } made && Path.IsPathFullyQualified(made)) Known.TryAdd(made, 0);
        if (KeyOfCopy(host, copy.WorktreePath) is { } key) Repositories[key] = RepositoryOf(copy);
        KeepSource(host, copy.WorktreePath, copy.RepoRoot, copy.RecordId);
    }

    /// <summary>The same of a copy made before SicTerm was started, by its sub-agent's saved record. A name that is none says nothing, nor does a folder that is none.</summary>
    /// <param name="host">The host the copy is on; null for this PC's Windows.</param>
    public static void Remember(SavedWorktree? copy, HostTarget? host = null)
    {
        KeepSource(host, copy?.Path, copy?.SourceRoot, copy?.RecordId);
        if (copy is { Repository: { } name } && KeyOfCopy(host, copy.Path) is { } key && !name.Any(letter => char.IsControl(letter) || letter is '/' or '\\') && Named(name) is { } repository) Repositories[key] = repository;
    }

    /// <summary>The key of a copy's top folder; null for a folder in none, and for a path of another host's given as this PC's.</summary>
    private static string? KeyOfCopy(HostTarget? host, string? directory) => directory is not null && OnDrive(host, directory) is var (windows, _) ? KeyOfCopy(null, windows) :
        HostPath.TryCreate(host, CopyRoot(directory, host), out var top) && (!top.Host.IsLocal || Path.IsPathFullyQualified(top.Path)) ? top.Key : null;

    private static void KeepSource(HostTarget? host, string? copy, string? source, string? recordId)
    {
        if (!HostPath.TryCreate(host, copy, out var top) || !HostPath.TryCreate(host, source, out var repository) || top.Host.IsLocal && !Path.IsPathFullyQualified(repository.Path)) return;
        // Only a copy's own top folder stands for another, so no record moves the sessions of any other folder.
        if (CopyRoot(top.Path, top.Host) == top.Path && !top.Holds(repository)) Sources[top.Key] = (repository.Key, recordId);
    }

    /// <summary>A copy and the repository it was made of.</summary>
    /// <param name="Repository">The repository's top folder, as the copy's own host writes it.</param>
    /// <param name="Here">The copy's top folder, its repository's and the id of its record, for one of this PC's Windows; null for one on another host, which is not looked at from here.</param>
    private sealed record Source(HostPath Repository, (string Copy, string Repository, string? RecordId)? Here);

    /// <summary>What is remembered of a copy; null when its repository is not known, or the copy's host does not have it.</summary>
    private static Source? SourceOf(HostPath top)
    {
        if (Sources.TryGetValue(top.Key, out var source)) return HostPath.TryParse(source.Repository, out var repository) ? new(repository, top.Host.IsLocal ? (top.Path, repository.Path, source.RecordId) : null) : null;
        // Made on this PC, and worked in from a distribution: the repository is on a drive there too.
        return OnDrive(top.Host, top.Path) is var (windows, there) && Sources.TryGetValue(HostPath.NormalizeLocal(windows), out var own) && HostPath.TryCreate(top.Host, there.FromWindows(own.Repository), out var mounted)
            ? new(mounted, (windows, own.Repository, own.RecordId)) : null;
    }

    /// <summary>
    /// The folder a session is shown under: for one in a separate copy, the same folder of the repository the copy was made of, whose
    /// workspace the session belongs to; the folder as it was given for any other, and for a copy whose repository is not known. For what is
    /// shown, and nothing else: the folder a new session is offered takes a look at the copy as well (<see cref="ProjectFolder"/>), and where a session resumes or is opened, what a lead may start in, and what is removed go by the folder itself.
    /// It goes by what is remembered and never looks at a disk, being asked as the window is drawn.
    /// </summary>
    /// <param name="folder">The folder's key (<see cref="HostPath.KeyOf"/>).</param>
    /// <param name="listed">The folders the user chose: a copy, or a folder in one, that is among them is shown as itself.</param>
    public static string? ShownFolder(string? folder, IReadOnlyCollection<string>? listed = null) => Follow(folder, listed, null);

    /// <summary>
    /// The folder of the repository a new session is offered beside a session in one of its copies: <see cref="ShownFolder"/>, but only while what stands at each copy's path now is that
    /// copy, by its files (<see cref="WorktreeInventory.Verify(string, TeamWorktrees.Place?)"/>), and what stands at the repository's is the repository it belongs to. Otherwise the
    /// folder as it was given: the record of a copy that was removed outside SicTerm stays, and another project may have come to its path. A copy whose folder is gone
    /// is followed by what is remembered, as nothing else is there. No git is run, and nothing on another host is looked at. Not on the window's thread: a drive may be slow to answer.
    /// </summary>
    /// <inheritdoc cref="ShownFolder"/>
    /// <param name="copies">The folders this PC's copies may be in besides the default one.</param>
    internal static string? ProjectFolder(string? folder, IReadOnlyCollection<string>? listed, string dataDirectory, WorktreeFolders copies)
    {
        // Git's folder that all checkouts of the repository share, by the first copy that was looked at: one made of another copy has the same.
        string? shared = null, repository = null;
        try
        {
            var project = Follow(folder, listed, one =>
            {
                repository = one.Repository;
                if (IsGone(one.Copy)) return true;
                // One of an earlier version is under the %TEMP% of its time, which may be another by now.
                var place = WorktreeInventory.PlaceOf(one.Copy, dataDirectory, copies)?.Place ?? (one.RecordId is null ? TeamWorktrees.Place.OfEarlierTemp(one.Copy, dataDirectory) : null);
                if (WorktreeInventory.Verify(one.Copy, place).Found is not { } found) return false;
                // The mark in git's own folder for the copy goes with it. One of an earlier version has none, and no record.
                if (found.Mark != one.RecordId || shared is not null && !TeamWorktrees.SamePath(shared, found.CommonDir)) return false;
                shared = found.CommonDir;
                return true;
            });
            return shared is null || repository is not null && WorktreeInventory.IsCheckoutOf(repository, shared) ? project : folder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return folder; }
    }

    /// <summary>Whether nothing is at a copy's path while its drive is there: with the drive away, anything may be.</summary>
    private static bool IsGone(string copy) => !WindowsFolders.IsNetwork(copy) && !TeamWorktrees.IsThere(copy) && Directory.Exists(Path.GetPathRoot(copy));

    /// <param name="proven">Asked of each copy of this PC's on the way; with false the folder stays as it was given. Null to ask nothing.</param>
    private static string? Follow(string? folder, IReadOnlyCollection<string>? listed, Func<(string Copy, string Repository, string? RecordId), bool>? proven)
    {
        var shown = folder;
        // Asked for every pane and conversation: any folder outside a copy is done at the first look.
        for (var copies = 0; copies < MostCopies; copies++)
        {
            if (CopyRoot(shown) is null || !HostPath.TryParse(shown, out var path) || CopyRoot(path.Path, path.Host) is not { } root || !HostPath.TryCreate(path.Host, root, out var top)) return shown;
            if (listed?.Any(chosen => CopyRoot(chosen) is not null && FolderMarks.IsUnder(chosen, shown)) == true) return shown;
            var under = top.Under(path);
            // A step up in a Windows path may lead out of the copy.
            if (under.Split('\\', '/').Contains("..")) return shown;
            if (SourceOf(top) is not var (repository, here)) return shown;
            if (proven is not null && here is { } copy && !proven(copy)) return folder;
            var separator = path.Host.IsLocal ? '\\' : '/';
            shown = under.Length == 0 ? repository.Key : HostPath.Create(path.Host, repository.Path.TrimEnd(separator) + separator + under).Key;
        }
        return folder;
    }

    /// <summary>The folder name of the repository a copy was made of; null for one at the top of a drive.</summary>
    internal static string? RepositoryOf(TeamWorktree copy) => Named(copy.RepoRoot.TrimEnd('/', '\\').Split('/', '\\')[^1]);

    /// <summary>The words for a folder in a separate copy, "Separate copy of sicterm", or "Separate copy" when its repository is not known; null for any other folder.</summary>
    /// <param name="directory">The folder's key (<see cref="HostPath.KeyOf"/>), or the folder as its host writes it: a distribution's is then named only while every copy known at that path has one name.</param>
    public static string? Label(string? directory)
    {
        if (!HostPath.TrySplit(directory, out var host, out var own) || CopyRoot(own, host) is not { } root) return null;
        return Repository(host, root) is { } repository ? "Separate copy of " + repository : "Separate copy";
    }

    private static string? Repository(HostTarget? host, string root)
    {
        if (OnDrive(host, root) is var (windows, _)) return Repository(null, windows);
        if (host is null && root.StartsWith('/'))
        {
            var named = Repositories.Where(copy => HostPath.TryParseHostKey(copy.Key, out var there) && there.Path == root).Select(copy => copy.Value).Distinct().Take(2).ToList();
            return named.Count == 1 ? named[0] : null;
        }
        if (KeyOfCopy(host, root) is not { } key) return null;
        // Asked for as rows and headers are drawn, so each copy's file is read once, found or not.
        return host is null ? Repositories.GetOrAdd(key, _ => Repository(root)) : Repositories.GetValueOrDefault(key);
    }

    /// <summary>The copy's own top folder, for a folder that is it or is in it: the one under a worktrees folder of SicTerm's; null for any other.</summary>
    /// <param name="directory">The folder's key, or the folder as its host writes it.</param>
    public static string? CopyRoot(string? directory) => CopyRoot(directory, null);

    /// <param name="host">The host of a <paramref name="directory"/> that is no key, where it is known.</param>
    private static string? CopyRoot(string? directory, HostTarget? host)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        if (s_drives.Count > 0 && directory.Contains('/'))
        {
            var key = HostPath.TryParseHostKey(directory, out var elsewhere) ? elsewhere : null;
            if (OnDrive(key?.Host ?? (host is { IsLocal: false } ? host : null), key?.Path ?? directory) is var (windows, there))
                return there.FromWindows(CopyRoot(windows)) is not { } top ? null : key is null ? top : HostPath.Create(key.Host, top).Key;
        }
        if (!Known.IsEmpty)
        {
            var copies = Known.GetAlternateLookup<ReadOnlySpan<char>>();
            var written = directory.Contains('/') ? directory.Replace('/', '\\') : directory;
            for (var end = written.Length; end > 0; end = written.LastIndexOf('\\', end - 1))
                if (copies.ContainsKey(written.AsSpan(0, end))) return directory[..end];
        }
        // The folder this SicTerm was told of first: it may lie in a copy itself, as that of a build tried out in one does.
        foreach (var root in Roots.Keys)
        {
            if (directory.Length <= root.Length + 1 || directory[root.Length] is not ('\\' or '/') || !directory.Replace('/', '\\').StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            var end = directory.IndexOfAny(['\\', '/'], root.Length + 1);
            var name = end < 0 ? directory[(root.Length + 1)..] : directory[(root.Length + 1)..end];
            if (name is not ("" or "." or "..")) return end < 0 ? directory : directory[..end];
        }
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
    internal static string? ReadGitFile(string root)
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
