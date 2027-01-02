using System.Diagnostics;
using System.Text;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Terminals;

namespace Sic.Core.Teams;

/// <summary>An isolated git worktree SicTerm created for one sub-agent, so parallel editing sub-agents do not collide.</summary>
/// <param name="RepoRoot">The parent repository's top-level folder.</param>
/// <param name="WorktreePath">The created worktree's top-level folder.</param>
/// <param name="WorkingDirectory">The folder the sub-agent starts in (same relative subfolder inside the worktree, if any).</param>
/// <param name="Branch">The branch created for the worktree (<c>sicterm/…</c>).</param>
/// <param name="BaseCommit">The commit hash the worktree was branched from.</param>
public sealed record TeamWorktree(string RepoRoot, string WorktreePath, string WorkingDirectory, string Branch, string BaseCommit)
{
    /// <summary>The name of the record saved of it (<see cref="WorktreeRecord.Id"/>); null for one that has none, as on another host. It is this PC's own and goes to no bridge.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RecordId { get; init; }
}

/// <summary>A worktree the moment git made it, with what only its making can tell of it.</summary>
/// <param name="CommonDir">The folder of git's that all the repository's checkouts share, as it was checked.</param>
/// <param name="GitDir">The folder git keeps for this worktree alone, in <paramref name="CommonDir"/>'s <c>worktrees</c>; null when it could not be told.</param>
/// <param name="SourceBranch">The branch the source checkout was on; null when it was on none, or git did not say.</param>
public sealed record MadeWorktree(TeamWorktree Worktree, string CommonDir, string? GitDir, string? SourceBranch);

/// <summary>What happened when SicTerm tried to clean up a closed sub-agent's worktree.</summary>
/// <param name="Removed">Whether the worktree is gone; its branch may stay all the same (<see cref="BranchKept"/>).</param>
public sealed record WorktreeCleanupResult(bool Removed, string Reason)
{
    /// <summary>Whether the worktree went and its branch did not, which <see cref="Reason"/> says too.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool BranchKept { get; init; }
}

/// <summary>
/// Safe git worktree lifecycle for opt-in <c>spawn(worktree: true)</c>. This PC's worktrees are made in a folder of their own
/// (<see cref="DurableRoot(string)"/>), or in one the user chose (<see cref="CopiesFolder"/>); either outlives a cleanup of %TEMP% and an uninstall, and never dirties the parent repository's status.
/// Those of earlier versions are still under <c>%TEMP%\SicTerm\worktrees</c> (<see cref="Root"/>) and stay there. Every git invocation uses
/// <see cref="ProcessStartInfo.ArgumentList"/> with <c>--</c> separators (never a shell), and cleanup never removes a worktree
/// that has uncommitted changes, commits ahead of its base commit, or ignored files that would be a loss (<see cref="WorktreeIgnored"/>).
/// </summary>
public static class TeamWorktrees
{
    public const string BranchPrefix = "sicterm/";
    /// <summary>What a cleanup's reason begins with when the worktree stays.</summary>
    public const string KeptPrefix = "Kept worktree: ";

    /// <summary>
    /// Git's variables that name a repository, its index or its objects outright. None is passed on to git here, so the folder
    /// alone decides the repository: SicTerm started from a git hook, or a shell with one set, never makes or removes a worktree
    /// in another.
    /// </summary>
    public static readonly IReadOnlyList<string> RepositoryVariables =
        ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES"];
    public const string FolderName = "worktrees";
    /// <summary>The empty folder git is pointed at for its hooks, in SicTerm's own.</summary>
    internal const string HooksFolder = "git-hooks";

    /// <summary>Where a host's worktrees go, and how git is run there.</summary>
    /// <param name="Root">The folder the worktrees are made in.</param>
    /// <param name="DataDirectory">SicTerm's own folder, where the empty hooks folder git is pointed at is.</param>
    public sealed record Place(string Root, string DataDirectory)
    {
        /// <summary>The git that is run: the first on PATH, unless one is named.</summary>
        public string Git { get; init; } = "git";
        /// <summary>Whether the settings git would take from this process's variables (<c>GIT_CONFIG_*</c>) are kept from it as well.</summary>
        public bool WithoutInheritedSettings { get; init; }
        /// <summary>Why git's files are not to be kept at a path, asked of the repository and, with true, of the place a checkout is made in; null when they may.</summary>
        public Func<string, bool, string?>? StorageProblem { get; init; }
        /// <summary>Whether a start is refused when the commit does not have its folder, in place of being given the whole checkout.</summary>
        public bool NeedsFolder { get; init; }
        /// <summary>
        /// Whether the main checkout of a linked worktree is in a folder a sub-agent may work in. A worktree is made in the repository the main
        /// checkout holds, so a folder that is a linked worktree of another is refused unless this says so: with null, when no folders are named here, always.
        /// </summary>
        public Func<string, bool>? Allowed { get; init; }
        /// <summary>The folder below which no folder on the way to <see cref="Root"/> may be a link; null to look at none.</summary>
        public string? LinkFreeFrom { get; init; }
        /// <summary>
        /// The folder all the repository's checkouts share, once it was checked, which git is told outright then. Git would go by a file in the
        /// worktree's own folder of git's otherwise, and that one could be written again to name another repository, with its settings.
        /// </summary>
        internal string? CommonDir { get; init; }

        /// <summary>Whether this is another host's place, asked of by SicTerm's bridge there: no records are kept on one, so a worktree goes without. One of this PC's never does.</summary>
        internal bool OnAnotherHost { get; init; }
        /// <summary>Whether a new worktree's name is shortened to the room its root leaves (<see cref="MostWorktreePath"/>).</summary>
        internal bool Shortens { get; init; }
        /// <summary>Whether git is kept from writing anything by the way, as the index it brings up to date for a status (<c>GIT_OPTIONAL_LOCKS</c>).</summary>
        internal bool ReadsOnly { get; init; }
        /// <summary>The repository's file of settings, where a git that could not open it is asked again (<see cref="RunGit"/>); null where none is.</summary>
        internal string? SettingsFile { get; init; }
        /// <summary>Runs once a git has ended by itself, before what it said is gone through; not for one that was stopped or took too long.</summary>
        internal Action? Ended { get; init; }
        /// <summary>Settings git is given besides SicTerm's own, each as <c>name=value</c>; they win over those of any file.</summary>
        internal IReadOnlyList<string> Settings { get; init; } = [];
        /// <summary>Variables git is given besides its own, as a test's settings in place of the user's.</summary>
        internal IReadOnlyDictionary<string, string>? Variables { get; init; }
        /// <summary>How long one git may take.</summary>
        internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(15);
        /// <summary>Ends a git that runs, and starts none after.</summary>
        internal CancellationToken Stop { get; init; }

        /// <summary>Whether a folder on the way to <paramref name="path"/> is a link, or it is one itself, where this place is to have none.</summary>
        internal bool Linked(string path) => LinkFreeFrom is { } top && FolderLinks.Below(top, path);

        /// <summary>Whether the user chose the folder (<see cref="CopiesFolder"/>). It has to be there and fit at every start, is never made, and may hold files of the user's own.</summary>
        public bool IsChosen { get; init; }
        /// <summary>The account Codex's sandbox reads as, which a worktree in a chosen folder is opened to (<see cref="CodexSandboxReads"/>); null where there is none.</summary>
        internal Func<string?>? Reader { get; init; }

        /// <summary>A folder the user chose for this PC's. Like the durable one, and no folder up to the top of its drive may be a link.</summary>
        public static Place In(string root, string dataDirectory) =>
            new(root, dataDirectory) { LinkFreeFrom = Path.GetPathRoot(root) ?? "", Shortens = true, IsChosen = true, Reader = OperatingSystem.IsWindows() ? CodexSandboxReads.Account : null };

        /// <summary>This PC's, where new worktrees are made unless the user chose another folder (<see cref="DurableRoot(string)"/>). Nothing falls back from it to %TEMP%. No folder up to the top of its drive may be a link.</summary>
        public static Place Durable(string dataDirectory) =>
            new(DurableRoot(dataDirectory), dataDirectory) { LinkFreeFrom = Path.GetPathRoot(Path.GetFullPath(dataDirectory)), Shortens = true };

        /// <summary>Where this PC's worktrees were made before: under %TEMP%. For the ones still there; no new one is made in it.</summary>
        public static Place Local(string tempDirectory, string dataDirectory) =>
            new(TeamWorktrees.Root(tempDirectory), dataDirectory) { LinkFreeFrom = Path.GetPathRoot(Path.GetFullPath(tempDirectory)) };

        /// <summary>The place of a worktree that an earlier version made under what was %TEMP% then, by its path; null for a path that is not as those were.</summary>
        internal static Place? OfEarlierTemp(string worktreePath, string dataDirectory) =>
            Path.GetDirectoryName(worktreePath) is { } root && Path.GetDirectoryName(Path.GetDirectoryName(root)) is { } temp && SamePath(root, TeamWorktrees.Root(temp)) ? Local(temp, dataDirectory) : null;

        /// <summary>The place a worktree of this PC's is in, by its path: the durable one, a folder the user chose that it is right in, or else the one under %TEMP%, which refuses a path that is not its own either.</summary>
        public static Place Of(string worktreePath, WorktreeFolders folders, string dataDirectory) =>
            IsUnderRoot(worktreePath, DurableRoot(dataDirectory)) ? Durable(dataDirectory)
            : folders.Chosen.FirstOrDefault(root => Path.GetDirectoryName(WorktreeRecord.Full(worktreePath)) is { } parent && SamePath(parent, root)) is { } chosen ? In(chosen, dataDirectory) : Local(folders.TempDirectory, dataDirectory);
    }

    /// <summary>The user's own data folder, and the folder beside it that holds the worktrees made with it, both in %LOCALAPPDATA%.</summary>
    private const string OwnDataFolder = "SuperIntelligentChat", OwnWorktreesFolder = "SicTermWorktrees";
    /// <summary>SicTerm's own folders in %LOCALAPPDATA%: those two, and the one it is installed in.</summary>
    internal static readonly IReadOnlyList<string> OwnFolderNames = [OwnDataFolder, OwnWorktreesFolder, "SicTerm"];

    /// <summary>
    /// The folder this PC's worktrees are made in. The user's own data folder is closed to the account Codex runs its sandbox as, which has to
    /// read a worktree, so theirs are beside it, in <c>%LOCALAPPDATA%\SicTermWorktrees</c>; with any other data folder, as a test's, they are in
    /// it. Never the folder SicTerm is installed in (<c>%LOCALAPPDATA%\SicTerm</c>), which an uninstall deletes.
    /// </summary>
    public static string DurableRoot(string dataDirectory) => DurableRoot(dataDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal static string DurableRoot(string dataDirectory, string localAppData) => localAppData.Length > 0 && SamePath(dataDirectory, Path.Combine(localAppData, OwnDataFolder))
        ? Path.Combine(Path.GetFullPath(localAppData), OwnWorktreesFolder) : Path.Combine(Path.GetFullPath(dataDirectory), FolderName);

    /// <summary>The longest path a worktree is given where its name can be shortened to it, so that the repository's own files have room below Windows' 260 characters.</summary>
    internal const int MostWorktreePath = 120;
    /// <summary>The longest path a worktree is made at, its name as short as it gets.</summary>
    internal const int LongestWorktreePath = 200;
    /// <summary>The longest folder Windows makes, or starts a program in, without long paths turned on.</summary>
    internal const int LongestFolder = 247;
    /// <summary>What is left at least of the repository's name and of the role in a shortened name; a topic shorter than it is left out.</summary>
    private const int LeastPart = 4;
    /// <summary>The longest folder the user may choose for worktrees: one where the shortest name of any (<see cref="Leaf"/>) stays within <see cref="MostWorktreePath"/>.</summary>
    internal const int MostRoot = MostWorktreePath - 1 - (2 * LeastPart + 2 + NonceLength);
    /// <summary>The length of <see cref="TeamIds.NewNonce"/>.</summary>
    private const int NonceLength = 6;

    /// <summary>The folder under <paramref name="tempDirectory"/> where SicTerm places sub-agent worktrees.</summary>
    public static string Root(string tempDirectory) => Path.Combine(Path.GetFullPath(tempDirectory), "SicTerm", FolderName);

    /// <summary>
    /// Converts a role or repository name into a safe lowercase ASCII slug (<c>a-z</c>, <c>0-9</c>, <c>-</c>), never starting or
    /// ending with a hyphen and bounded to <paramref name="maxLength"/> characters.
    /// </summary>
    public static string Slug(string? text, string fallback = "task", int maxLength = 24)
    {
        var builder = new StringBuilder(maxLength);
        var lastHyphen = true;
        foreach (var raw in text ?? "")
        {
            if (builder.Length >= maxLength) break;
            var ch = char.ToLowerInvariant(raw);
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(ch);
                lastHyphen = false;
            }
            else if (!lastHyphen && builder.Length > 0)
            {
                builder.Append('-');
                lastHyphen = true;
            }
        }
        var result = builder.ToString().Trim('-');
        return result.Length > 0 ? result : fallback;
    }

    /// <summary>The longest topic slug a branch or worktree folder carries (<see cref="TopicSlug"/>).</summary>
    public const int TopicLength = 20;

    /// <summary>
    /// A short slug of a task's summary for a name (<see cref="Slug"/>'s alphabet), cut at the last whole word within
    /// <paramref name="maxLength"/> where one ends past half of it; empty when the summary has no letters or digits.
    /// </summary>
    public static string TopicSlug(string? summary, int maxLength = TopicLength)
    {
        var full = Slug(summary, "", 400);
        if (full.Length <= maxLength) return full;
        var cut = full.LastIndexOf('-', maxLength);
        return (cut >= maxLength / 2 ? full[..cut] : full[..maxLength]).Trim('-');
    }

    /// <summary>The role slug, then the topic slug when <paramref name="summary"/> gives one, joined by a hyphen.</summary>
    private static string Named(string? role, string? summary, int roleLength) =>
        TopicSlug(summary) is { Length: > 0 } topic ? Slug(role, "task", roleLength) + "-" + topic : Slug(role, "task", roleLength);

    /// <summary>Builds the branch name <c>sicterm/&lt;role-slug&gt;[-&lt;topic-slug&gt;]-&lt;nonce&gt;</c>.</summary>
    public static string BranchName(string? role, string nonce, string? summary = null) => BranchPrefix + Named(role, summary, 24) + "-" + Slug(nonce, "wt", 12);

    /// <summary>Whether <paramref name="branch"/> is a well-formed SicTerm worktree branch name.</summary>
    public static bool IsSafeBranchName(string? branch)
    {
        if (branch is null || !branch.StartsWith(BranchPrefix, StringComparison.Ordinal)) return false;
        var tail = branch[BranchPrefix.Length..];
        if (tail.Length is < 2 or > 64 || tail[0] == '-' || tail[^1] == '-' || tail.Contains("--", StringComparison.Ordinal)) return false;
        return tail.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    }

    /// <summary>Builds the destination directory under <see cref="Root"/> and verifies it stays strictly inside that root.</summary>
    public static string WorktreeDirectory(string tempDirectory, string repoName, string? role, string nonce, string? summary = null) => DirectoryIn(Root(tempDirectory), repoName, role, nonce, summary);

    private static string DirectoryIn(string root, string repoName, string? role, string nonce, string? summary = null, int most = int.MaxValue)
    {
        var leaf = Leaf(repoName, role, nonce, summary, most);
        var full = Path.GetFullPath(Path.Combine(root, leaf));
        if (!IsUnderRoot(full, root)) throw new InvalidOperationException("Resolved worktree path escaped its root.");
        return full;
    }

    /// <summary>
    /// A worktree folder's name: the repository, the role, the topic and the nonce. Over <paramref name="most"/> characters the longest of the
    /// first three gives way, the topic first and to nothing at last; the nonce, which keeps names apart, is always whole.
    /// </summary>
    internal static string Leaf(string repoName, string? role, string nonce, string? summary, int most)
    {
        string[] parts = [Slug(repoName, "repo", 20), Slug(role, "task", 20), TopicSlug(summary)];
        string Name() => string.Join('-', parts.Where(part => part.Length > 0).Append(Slug(nonce, "wt", 12)));
        while (Name().Length > most)
        {
            var longest = -1;
            for (var index = 0; index < parts.Length; index++)
                if (parts[index].Length > (index == 2 ? 0 : LeastPart) && (longest < 0 || parts[index].Length >= parts[longest].Length)) longest = index;
            if (longest < 0) break;
            var shorter = parts[longest][..^1].TrimEnd('-');
            parts[longest] = longest == 2 && shorter.Length < LeastPart ? "" : shorter;
        }
        return Name();
    }

    /// <summary>Whether <paramref name="candidate"/> is a strict child path inside <paramref name="root"/>, both as <paramref name="host"/> writes them (null for this PC's Windows).</summary>
    public static bool IsUnderRoot(string candidate, string root, HostTarget? host = null)
    {
        if (host is { IsLocal: false })
            return HostPath.TryCreate(host, root, out var outer) && HostPath.TryCreate(host, candidate, out var inner) && outer != inner && outer.Holds(inner);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, LocalPaths.Comparison);
    }

    /// <summary>Whether one of <paramref name="panes"/> was opened in <paramref name="worktree"/>, on <paramref name="host"/>, or in a folder of it: its agent, or the conversation it holds, needs the folder.</summary>
    /// <remarks>On this PC by where the folders lead too: a pane opened by a junction, a substituted drive or a short name is in the same folder (<see cref="FolderIdentity.Followed"/>).</remarks>
    /// <param name="known">What is known of a distribution: a pane of its may be in a worktree on a Windows drive, by the path the drive has there.</param>
    /// <param name="follow">Whether the folders may be looked at for where they lead. Without it the paths are compared as they are written, and nothing is looked at on disk.</param>
    public static bool IsOpenIn(TeamWorktree worktree, HostTarget? host, IEnumerable<SavedPane> panes, Func<HostTarget, WslCapabilities?>? known = null, bool follow = true)
    {
        var leadsTo = !follow || host is { IsLocal: false } ? null : FolderIdentity.Followed(worktree.WorktreePath);
        return HostPath.TryCreate(host, worktree.WorktreePath, out var top)
            && panes.Any(pane => HostPath.TryCreate(pane.Host, pane.WorkingDirectory, out var folder) && (top.Holds(folder) || IsMountedIn(pane.Host, pane.WorkingDirectory)) || LeadsInto(pane));

        // A distribution follows the links on a Windows drive as Windows does.
        bool LeadsInto(SavedPane pane) => leadsTo is not null && FolderIdentity.Followed(pane.Host is { IsLocal: false } there ? known?.Invoke(there)?.ToWindows(pane.WorkingDirectory) : pane.WorkingDirectory) is { } folder
            && (SamePath(folder, leadsTo) || IsUnderRoot(folder, leadsTo));

        // Names on a Windows drive are the same in either case there too.
        bool IsMountedIn(HostTarget? there, string folder) => host is not { IsLocal: false } && there is { IsLocal: false } && known?.Invoke(there)?.FromWindows(worktree.WorktreePath) is { } mounted
            && HostPath.TryCreate(there, mounted.ToLowerInvariant(), out var outer) && HostPath.TryCreate(there, folder.ToLowerInvariant(), out var inner) && outer.Holds(inner);
    }

    /// <summary>
    /// Computes the relative subfolder inside <paramref name="repoRoot"/> for <paramref name="folder"/>, or empty when
    /// <paramref name="folder"/> is the repository root itself or outside it. Both are as
    /// <paramref name="host"/> writes them, null for this PC's Windows.
    /// </summary>
    public static string RelativeSubfolder(string repoRoot, string folder, HostTarget? host = null)
    {
        if (host is { IsLocal: false })
            return HostPath.TryCreate(host, repoRoot, out var outer) && HostPath.TryCreate(host, folder, out var inner) ? outer.Under(inner) : "";
        var fullRoot = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullFolder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(fullRoot, fullFolder, LocalPaths.Comparison)) return "";
        if (!fullFolder.StartsWith(fullRoot + Path.DirectorySeparatorChar, LocalPaths.Comparison)) return "";
        var relative = Path.GetRelativePath(fullRoot, fullFolder);
        return relative is "." or "" || relative.StartsWith("..", StringComparison.Ordinal) ? "" : relative;
    }

    /// <summary>
    /// Decides whether a closed sub-agent's worktree is safe to remove automatically: only when <c>git status --porcelain</c>
    /// is empty (no staged, unstaged, or untracked files), the checked-out branch still matches <paramref name="expectedBranch"/>,
    /// and <paramref name="currentHead"/> still equals <paramref name="baseCommit"/> (catching new commits, resets, and rebases).
    /// </summary>
    public static (bool Safe, string Reason) EvaluateCleanup(string porcelainStatus, string? currentBranch, string expectedBranch, string? currentHead, string baseCommit)
    {
        if (!string.IsNullOrWhiteSpace(porcelainStatus)) return (false, "Kept worktree: uncommitted changes remain.");
        if (!string.Equals(currentBranch?.Trim(), expectedBranch, StringComparison.Ordinal))
            return (false, "Kept worktree: checked-out branch changed or HEAD is detached.");
        if (string.IsNullOrWhiteSpace(currentHead) || !string.Equals(currentHead.Trim(), baseCommit, StringComparison.OrdinalIgnoreCase))
            return (false, "Kept worktree: HEAD moved from its base commit.");
        return (true, "Clean worktree at base commit.");
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> is a real directory (not a symlink or junction) whose resolved filesystem target
    /// remains strictly beneath the resolved <paramref name="root"/>.
    /// </summary>
    public static bool IsSafeExistingDirectoryUnderRoot(string candidate, string root)
    {
        if (!IsUnderRoot(candidate, root) || !Directory.Exists(candidate)) return false;
        try
        {
            var rootInfo = new DirectoryInfo(Path.GetFullPath(root));
            var resolvedRoot = (rootInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? rootInfo.FullName);
            var candidateInfo = new DirectoryInfo(Path.GetFullPath(candidate));
            if (candidateInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) || candidateInfo.LinkTarget is not null) return false;
            var resolvedCandidate = candidateInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? candidateInfo.FullName;
            return IsUnderRoot(resolvedCandidate, resolvedRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Creates a new isolated git worktree branched from HEAD of <paramref name="folder"/>'s repository, where earlier versions made them (<see cref="Root"/>): a test's own way to one there.</summary>
    /// <param name="summary">The task's short summary: its topic slug goes into the branch and the folder's name (<see cref="TopicSlug"/>).</param>
    /// <param name="allowed">Whether a folder is one a sub-agent may work in (<see cref="Place.Allowed"/>).</param>
    /// <param name="recorded">Whether its record is saved, without which it is one of an earlier version's.</param>
    internal static TeamWorktree Create(string folder, string role, string tempDirectory, string dataDirectory, string? nonce = null, string? summary = null, Func<string, bool>? allowed = null, bool recorded = true) =>
        Create(folder, role, Place.Local(tempDirectory, dataDirectory) with { Allowed = allowed }, nonce, summary, record: recorded ? made => new WorktreeRecords(dataDirectory).Keep(made, role, DateTimeOffset.UtcNow) : null);

    /// <summary>Creates a new isolated git worktree in <paramref name="place"/>, branched from HEAD of <paramref name="folder"/>'s repository.</summary>
    /// <param name="summary">The task's short summary: its topic slug goes into the branch and the folder's name (<see cref="TopicSlug"/>).</param>
    /// <param name="kept">Told of a worktree that was made and stays although this is refused, with why: nobody else knows of it.</param>
    /// <param name="record">
    /// Saves what is known of the worktree as soon as git has made it, and gives the record's id. Where it cannot be saved the worktree stays,
    /// <paramref name="kept"/> is told, and this is refused.
    /// </param>
    public static TeamWorktree Create(string folder, string role, Place place, string? nonce = null, string? summary = null, Action<TeamWorktree, string>? kept = null, Func<MadeWorktree, string>? record = null)
    {
        if (!Directory.Exists(folder)) throw new TeamRefusal(TeamRefusal.FolderNotAllowed, "The folder does not exist: " + folder);
        if (place.IsChosen && CopiesFolder.Problem(place.Root, place.DataDirectory) is { } unfit) throw new TeamRefusal(TeamRefusal.Unavailable, CopiesFolder.Refusal(place.Root, unfit));
        try { Directory.CreateDirectory(HooksDirectory(place.DataDirectory)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new TeamRefusal(TeamRefusal.Unavailable, HooksUnavailable);
        }
        var top = RunGit(place, folder, "rev-parse", "--show-toplevel");
        if (top.ExitCode != 0 || string.IsNullOrWhiteSpace(top.Stdout))
            throw new TeamRefusal(TeamRefusal.BadRequest, "worktree requires a folder inside a git repository.");
        var repoRoot = Path.GetFullPath(PathOf(top.Stdout));
        // Where git keeps the repository: the checkout's own .git folder, or for a linked worktree the main checkout's, which has to be allowed itself.
        // What git only reads so far, and runs nothing for.
        var (gitDir, commonDir) = GitFolders(place, folder) ?? throw new TeamRefusal(TeamRefusal.Unavailable, "The repository's own folder could not be told.");
        // None is made while another of the repository is made or removed: each writes to the settings the other holds.
        using var turn = RepositoryTurn.Take(commonDir) ?? throw new TeamRefusal(TeamRefusal.Unavailable, "Another worktree of the repository is still being made or removed.");
        // Before anything else of the repository is run, its own settings are read, and none that has git start a command is taken. They are
        // held as they were read until the worktree is made: one written in between would run as its files are checked out.
        using var held = HeldSettings.Hold(commonDir) ?? throw new TeamRefusal(TeamRefusal.Unavailable, SettingsUnread);
        var pinned = place with { CommonDir = commonDir };
        if (SettingsProblem(pinned, folder) is { } unsafeSettings) throw new TeamRefusal(TeamRefusal.Unavailable, unsafeSettings);
        SettingsRead?.Invoke();
        var relative = RelativeSubfolder(repoRoot, folder);
        if (relative.Length == 0 && !SamePath(repoRoot, folder))
            throw new TeamRefusal(TeamRefusal.FolderNotAllowed, "The folder is not in the files of its git repository, so a worktree would not have it: " + folder);
        if (RepositoryProblem(place, repoRoot, gitDir, commonDir) is { } elsewhere) throw new TeamRefusal(TeamRefusal.FolderNotAllowed, elsewhere);
        if (place.StorageProblem is { } check)
        {
            // Every place git reads or writes: the folder, its repository, what the repository shares with its other worktrees, and the new one.
            foreach (var path in new[] { folder, repoRoot, commonDir })
                if (check(path, false) is { } problem) throw new TeamRefusal(TeamRefusal.Unavailable, problem);
            if (check(place.Root, true) is { } unkept) throw new TeamRefusal(TeamRefusal.Unavailable, unkept);
        }
        var head = RunGit(pinned, repoRoot, "rev-parse", "HEAD");
        if (head.ExitCode != 0 || string.IsNullOrWhiteSpace(head.Stdout))
            throw new TeamRefusal(TeamRefusal.BadRequest, "worktree requires a git repository with at least one commit.");
        var baseCommit = head.Stdout.Trim();
        var tag = nonce ?? TeamIds.NewNonce();
        var branch = BranchName(role, tag, summary);
        if (!IsSafeBranchName(branch)) throw new TeamRefusal(TeamRefusal.BadRequest, "Could not build a valid worktree branch name.");
        var repoName = Path.GetFileName(repoRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        // The folder the sub-agent starts in has to fit as well, below the worktree's own.
        var below = relative.Length > 0 ? relative.Length + 1 : 0;
        var worktreePath = DirectoryIn(place.Root, repoName, role, tag, summary, place.Shortens ? Math.Min(MostWorktreePath, LongestFolder - below) - place.Root.Length - 1 : int.MaxValue);
        if (place.Shortens && worktreePath.Length > LongestWorktreePath)
            throw new TeamRefusal(TeamRefusal.Unavailable, "The path of SicTerm's worktrees folder is too long to make a worktree in: " + place.Root);
        if (place.Shortens && worktreePath.Length + below > LongestFolder)
            throw new TeamRefusal(TeamRefusal.Unavailable, "The folder's path would be too long in a worktree: " + folder);
        var sourceBranch = record is null ? default : RunGit(pinned, repoRoot, "symbolic-ref", "--short", "-q", "HEAD");
        // A link anywhere on the way would have git check the files out elsewhere, and so would one where the new folder is to be: looked for
        // before the folders are made, so none is made through one, and again once they are there.
        if (place.Linked(worktreePath)) throw new TeamRefusal(TeamRefusal.Unavailable, "A folder on the way to SicTerm's worktrees is a link, so no worktree is made there: " + place.Root);
        // One the user chose that is gone is not made anew: its drive may hold another by now.
        if (!place.IsChosen) Directory.CreateDirectory(place.Root);
        else if (!Directory.Exists(place.Root)) throw new TeamRefusal(TeamRefusal.Unavailable, CopiesFolder.Refusal(place.Root, CopiesFolder.Gone));
        if (place.Linked(worktreePath)) throw new TeamRefusal(TeamRefusal.Unavailable, "A folder on the way to SicTerm's worktrees is a link, so no worktree is made there: " + place.Root);
        if (Directory.Exists(worktreePath) || File.Exists(worktreePath))
            throw new TeamRefusal(TeamRefusal.Unavailable, "Something is already where the worktree was to be made: " + worktreePath);
        var add = RunGit(pinned, repoRoot, "worktree", "add", "-b", branch, "--", worktreePath, baseCommit);
        // Let go before a worktree that is refused below goes again: removing its branch writes to the settings.
        held.Dispose();
        if (add.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(add.Stderr) ? add.Stdout.Trim() : add.Stderr.Trim();
            // A git that was stopped leaves what it made so far.
            var remains = Directory.Exists(worktreePath) || File.Exists(worktreePath) ? ", and something is left at " + worktreePath : "";
            throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm could not create a git worktree" + remains + ": " + (detail.Length > 240 ? detail[..240] + "…" : detail));
        }
        var found = relative.Length > 0 && Directory.Exists(Path.Combine(worktreePath, relative));
        var made = new TeamWorktree(repoRoot, worktreePath, found ? Path.Combine(worktreePath, relative) : worktreePath, branch, baseCommit);
        if (record is not null)
        {
            try { made = made with { RecordId = record(new(made, commonDir, OwnGitDir(pinned, worktreePath, commonDir), sourceBranch.ExitCode == 0 && PathOf(sourceBranch.Stdout) is { Length: > 0 } on ? on : null)) }; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Text.Json.JsonException or TeamRefusal)
            {
                kept?.Invoke(made, KeptPrefix + "its record could not be saved.");
                throw new TeamRefusal(TeamRefusal.Unavailable, "The record of the new worktree could not be saved, so no sub-agent started. The worktree is at " + worktreePath + ".");
            }
        }
        if (OperatingSystem.IsWindows() && place.Reader?.Invoke() is { } reader && !CodexSandboxReads.Allow(worktreePath, reader, () => IsAsMade(made, place)))
        {
            if (TryRemoveIfClean(made, place) is { Removed: false } shut) kept?.Invoke(made, shut.Reason);
            else new WorktreeRecords(place.DataDirectory).Forget(made);
            throw new TeamRefusal(TeamRefusal.Unavailable, CopiesFolder.Refusal(place.Root, "Codex's sandbox account could not be given read access to the copy."));
        }
        if (found || relative.Length == 0 || !place.NeedsFolder) return made;
        if (TryRemoveIfClean(made, place) is { Removed: false } left) kept?.Invoke(made, left.Reason);
        throw new TeamRefusal(TeamRefusal.FolderNotAllowed, "The folder is not in the repository's last commit, so a worktree does not have it: " + folder);
    }

    /// <summary>Whether the folder at a worktree's path is the one that was made, by its files, its mark and its record. No git is run.</summary>
    private static bool IsAsMade(TeamWorktree made, Place place) => new WorktreeRecords(place.DataDirectory).Find(made.RecordId) is { } record
        && SamePath(record.Path, made.WorktreePath) && WorktreeInventory.Verify(made.WorktreePath, place).Found is { } found && found.IsOf(record);

    /// <summary>The folder git keeps for a linked worktree alone, which names the worktree again; null when it cannot be told.</summary>
    private static string? OwnGitDir(Place place, string worktreePath, string commonDir)
    {
        var own = RunGit(place, worktreePath, "rev-parse", "--absolute-git-dir");
        if (own.ExitCode != 0 || string.IsNullOrWhiteSpace(own.Stdout)) return null;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(PathOf(own.Stdout)));
        return Path.GetDirectoryName(path) is { } parent && SamePath(parent, Path.Combine(commonDir, "worktrees")) && BackPointer(path) is { } back && SamePath(back, Path.Combine(worktreePath, ".git")) ? path : null;
    }

    /// <summary>The folder git keeps for the checkout <paramref name="folder"/> is in, and the one all the repository's checkouts share; null when git does not say.</summary>
    internal static (string GitDir, string CommonDir)? GitFolders(Place place, string folder)
    {
        var common = RunGit(place, folder, "rev-parse", "--path-format=absolute", "--git-common-dir");
        var own = RunGit(place, folder, "rev-parse", "--absolute-git-dir");
        return common.ExitCode != 0 || string.IsNullOrWhiteSpace(common.Stdout) || own.ExitCode != 0 || string.IsNullOrWhiteSpace(own.Stdout) ? null
            : (Path.GetFullPath(PathOf(own.Stdout)), Path.GetFullPath(PathOf(common.Stdout)));
    }

    /// <summary>
    /// A repository's file of settings, open for reading and shared for reading alone, so that on Windows nothing writes, replaces or removes
    /// it between <see cref="SettingsProblem"/> and the git it is asked for. Elsewhere an open file keeps nobody from that, and nothing is held.
    /// It is the only one git reads there: a repository whose checkouts have settings of their own is refused. No file in a worktree's own
    /// folder of git's is ever held, since git could not remove that folder with the worktree then.
    /// </summary>
    internal sealed class HeldSettings(FileStream? file) : IDisposable
    {
        /// <summary>Holds it; null when it cannot be, as while another program writes it, or is a link, whose own place could be given to another file.</summary>
        public static HeldSettings? Hold(string commonDir)
        {
            if (!OperatingSystem.IsWindows()) return new(null);
            try
            {
                var file = new FileInfo(Path.Combine(commonDir, "config"));
                return IsLink(file) ? null : new(new(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        }

        public void Dispose() => file?.Dispose();
    }

    /// <summary>
    /// One repository's turn to have a worktree made or removed, of all that ask in this process: git's own locks keep the repository whole, and
    /// this keeps one's checks from being undone by another's git. The thread that has it may take it again.
    /// </summary>
    internal sealed class RepositoryTurn : IDisposable
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Gates = new(LocalPaths.Comparer);
        /// <summary>How long a turn is waited for: longer than a checkout takes.</summary>
        internal static readonly TimeSpan MostWaited = TimeSpan.FromMinutes(1);
        private readonly object _gate;
        private RepositoryTurn(object gate) => _gate = gate;

        /// <summary>Waits for the turn; null when it did not come in time. It is given back on the same thread.</summary>
        public static RepositoryTurn? Take(string commonDir, TimeSpan? patience = null)
        {
            var gate = Gates.GetOrAdd(Path.TrimEndingDirectorySeparator(Path.GetFullPath(commonDir)), static _ => new object());
            return Monitor.TryEnter(gate, patience ?? MostWaited) ? new(gate) : null;
        }

        public void Dispose() => Monitor.Exit(_gate);
    }

    /// <summary>
    /// Whether another program is writing the repository's settings, by the lock git puts beside them. It is waited for, since git has it for a
    /// moment only, and one that stays is left alone: nothing here can tell whose it is.
    /// </summary>
    internal static bool SettingsLocked(string commonDir)
    {
        for (var looked = 0; IsThere(Path.Combine(commonDir, "config.lock")); looked++)
        {
            if (looked == MostAsked) return true;
            Thread.Sleep(AskedAgainAfter);
        }
        return false;
    }

    /// <summary>Whether a worktree is locked (<c>git worktree lock</c>), by git's own folder for it.</summary>
    internal static bool IsLocked(string gitDir) => IsThere(Path.Combine(gitDir, "locked"));

    /// <summary>Whether something is at a path, or cannot be told not to be.</summary>
    internal static bool IsThere(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// Why a worktree of this PC's is not taken for gone; null when it surely is: nothing is at its path, and the folder it was made in is there and lists nothing by its
    /// name. With that folder or its drive away the worktree may come back with them, so its record is not to be dropped.
    /// </summary>
    /// <param name="madeIn">The folder it was made in (<see cref="WorktreeRecord.MadeIn"/>), where another in its place is to say nothing; null to go by the path alone.</param>
    internal static string? NotGone(string worktreePath, string? madeIn = null)
    {
        if (IsThere(worktreePath)) return "something is at its path, or it could not be looked for.";
        try
        {
            if (Path.GetDirectoryName(WorktreeRecord.Full(worktreePath)) is { } parent)
            {
                if (madeIn is not null && FolderIdentity.IdOf(parent) is { } now && now != madeIn) return "another folder is in the place of the one it was made in.";
                if (!Directory.EnumerateFileSystemEntries(parent).Any(item => SamePath(item, worktreePath))) return null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return "the folder it was made in is not there, or could not be read.";
    }

    /// <summary>Whether two paths name the same folder by their full names.</summary>
    internal static bool SamePath(string one, string other) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(one)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(other)), LocalPaths.Comparison);

    /// <summary>Whether a file or folder is a link (a junction or a symbolic link), or cannot be told not to be one.</summary>
    internal static bool IsLink(FileSystemInfo info)
    {
        try { return info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>The most of a linked worktree's <c>gitdir</c> or <c>HEAD</c> file that is read: a path or a branch, and nothing else.</summary>
    private const int MostGitdirBytes = 4096;

    /// <summary>
    /// Why the repository at <paramref name="repoRoot"/> is not one a worktree is made of; null when it is. A main checkout keeps git's files
    /// in its own <c>.git</c> folder, a real one; a linked worktree has a <c>.git</c> file that its main checkout's <c>worktrees</c> folder names
    /// again, and that main checkout has to be one a sub-agent may work in (<see cref="Place.Allowed"/>). A <c>.git</c> file of any other kind,
    /// or one that leads into another repository, would have git make the branch and the worktree there.
    /// </summary>
    private static string? RepositoryProblem(Place place, string repoRoot, string gitDir, string commonDir)
    {
        var dotGit = Path.Combine(repoRoot, ".git");
        var elsewhere = "The folder's git files are kept elsewhere, outside the folders a sub-agent may work in, so no worktree is made of it: " + repoRoot;
        if (SamePath(gitDir, dotGit))
            return SamePath(commonDir, dotGit) && new DirectoryInfo(dotGit) is { Exists: true } folder && !IsLink(folder) ? null : elsewhere;
        // A linked worktree: <main>/.git/worktrees/<name>, whose gitdir file names this checkout's .git file.
        var file = new FileInfo(dotGit);
        if (!file.Exists || IsLink(file) || Directory.Exists(dotGit)) return elsewhere;
        if (!string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(commonDir)), ".git", StringComparison.Ordinal)
            || new DirectoryInfo(commonDir) is not { Exists: true } shared || IsLink(shared)
            || Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(gitDir)) is not { } parent || !SamePath(parent, Path.Combine(commonDir, "worktrees")))
            return elsewhere;
        if (BackPointer(gitDir) is not { } named || !SamePath(named, dotGit)) return elsewhere;
        var main = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(commonDir));
        if (main is null) return elsewhere;
        // Where no folders are named, as on another host, nothing says that the main checkout is one of them.
        if (place.Allowed is not { } allowed) return "The folder is a linked worktree, and nothing here says whether a sub-agent may work in its main checkout, so no worktree is made of it: " + repoRoot;
        return allowed(main) ? null : elsewhere;
    }

    /// <summary>The checkout's <c>.git</c> file a linked worktree's folder of git's names, as a full path; null when it cannot be read.</summary>
    internal static string? BackPointer(string gitDir)
    {
        try
        {
            var file = new FileInfo(Path.Combine(gitDir, "gitdir"));
            if (!file.Exists || IsLink(file) || file.Length > MostGitdirBytes) return null;
            var text = File.ReadAllText(file.FullName).Split('\n')[0].TrimEnd('\r').Trim();
            // Git may keep it relative to the folder it is in (worktree.useRelativePaths).
            return text.Length == 0 ? null : Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(gitDir, text));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>What <see cref="BranchIn"/> says in a repository that keeps its branches in tables (reftable): git writes this in place of the branch, whichever it is.</summary>
    internal const string BranchInTables = ".invalid";

    /// <summary>The branch a worktree is on, by the <c>HEAD</c> file in its folder of git's; null when it is on none, or the file cannot be read.</summary>
    internal static string? BranchIn(string gitDir)
    {
        const string prefix = "ref: refs/heads/";
        try
        {
            var file = new FileInfo(Path.Combine(gitDir, "HEAD"));
            return file.Exists && !IsLink(file) && file.Length <= MostGitdirBytes && File.ReadAllText(file.FullName).TrimEnd('\r', '\n') is var text && text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..] : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The settings of a repository's own that have git run a command or read files of the repository's choosing, by the keys git lists them
    /// with (section and name in lowercase, any subsection in between): a filter's driver runs as git checks files out and looks at them, and the
    /// others start programs, reach other repositories, ask for a password or move the files git works on. A file of settings that is included
    /// counts whatever is in it: whether git reads it may turn on the branch or the folder, which are others in the worktree than here. So does
    /// letting each checkout have settings of its own: the new worktree's could be written before its files are checked out. Git LFS, which the
    /// user's own settings may have as a filter, takes programs and places from its settings too, so of those only the ones it writes into a
    /// repository by itself are taken: the version of its files, and how a server is signed in to and whether it can lock files.
    /// </summary>
    internal static string? UnsafeSetting(string key)
    {
        var lowered = key.ToLowerInvariant();
        var first = lowered.IndexOf('.');
        var last = lowered.LastIndexOf('.');
        if (first <= 0 || last == lowered.Length - 1) return null;
        var (section, name) = (lowered[..first], lowered[(last + 1)..]);
        // Of a server, by its address, which may be any.
        var named = last > first + 1;
        return (section, name) switch
        {
            ("lfs", "repositoryformatversion") when last == first => null,
            ("lfs", "access" or "locksverify") when named => null,
            ("lfs", _) => "lfs.*",
            ("extensions", "worktreeconfig") => "extensions.worktreeConfig",
            ("filter", "smudge" or "clean" or "process") => "filter.*." + name,
            ("include" or "includeif", _) => section == "include" ? "include.*" : "includeIf.*",
            ("remote", "uploadpack" or "vcs" or "promisor") => "remote.*." + name,
            ("remote", "partialclonefilter") => "remote.*.partialCloneFilter",
            ("protocol", _) => "protocol.*",
            ("credential", _) => "credential.*",
            ("extensions", "partialclone") => "extensions.partialClone",
            ("core", "sshcommand") => "core.sshCommand",
            ("core", "gitproxy") => "core.gitProxy",
            ("core", "askpass") => "core.askPass",
            ("core", "attributesfile") => "core.attributesFile",
            ("core", "worktree") => "core.worktree",
            _ => null
        };
    }

    /// <summary>
    /// The first unsafe setting (<see cref="UnsafeSetting"/>) in what <c>git config --list -z</c> printed; null for none. Each entry is its key, then
    /// a line feed and its value when it has one, and ends in a NUL: a value of many lines cannot stand for a key.
    /// </summary>
    internal static string? UnsafeSettingIn(string listed)
    {
        foreach (var entry in listed.Split('\0'))
        {
            var end = entry.IndexOf('\n');
            if ((end < 0 ? entry : entry[..end]) is { Length: > 0 } key && UnsafeSetting(key) is { } found) return found;
        }
        return null;
    }

    /// <summary>
    /// Why the settings of the repository <paramref name="folder"/> is in are not taken; null when they are. Its own file is read, with what it
    /// includes left out, so that the including itself is listed (<see cref="UnsafeSetting"/>); reading it runs nothing. Settings of the user's
    /// own (global, system) are theirs.
    /// </summary>
    private static string? SettingsProblem(Place place, string folder)
    {
        var local = RunGit(place, folder, "config", "--local", "--no-includes", "--list", "-z");
        if (local.ExitCode != 0) return SettingsUnread;
        return UnsafeSettingIn(local.Stdout) is not { } found ? null : "The repository's own git settings have " + found + ", which may have git run a command or reach elsewhere, so SicTerm makes no worktree of it.";
    }

    private const string SettingsUnread = "SicTerm could not read the git settings of the repository, so no worktree is made of it.";

    /// <summary>A path as git printed it: without the end of its line, and with everything else, since a folder's name may end in a space.</summary>
    internal static string PathOf(string printed)
    {
        var path = printed.EndsWith('\n') ? printed[..^1] : printed;
        // On Linux a name may end in a carriage return too.
        return OperatingSystem.IsWindows() && path.EndsWith('\r') ? path[..^1] : path;
    }

    /// <summary>
    /// Removes <paramref name="worktree"/> and its branch only when it is a real directory inside the root it was made in (<see cref="Place.Of"/>; no symlink
    /// escape), has a clean working tree, is still on <see cref="TeamWorktree.Branch"/>, <c>HEAD</c> still equals
    /// <see cref="TeamWorktree.BaseCommit"/>, and no ignored file in it would be a loss (<see cref="WorktreeIgnored"/>). One made with a record
    /// has to be that very worktree still, by the mark git's own folder for it holds (<see cref="WorktreeRecords.MarkIn"/>): another made since at the same
    /// path is not this one's to remove. One of this PC's has to have its record, and be shown to be that worktree by its files, as the list does it
    /// (<see cref="WorktreeInventory.Verify(string, Place)"/>); only another host's goes without (<see cref="Place.OnAnotherHost"/>). Never uses <c>--force</c> or <c>-D</c>.
    /// </summary>
    /// <remarks>Ignored build leftovers do not keep it, as a sub-agent that built leaves them; the user's own Remove is stricter (<see cref="WorktreeCleanup"/>).</remarks>
    public static WorktreeCleanupResult TryRemoveIfClean(TeamWorktree worktree, WorktreeFolders folders, string dataDirectory) =>
        TryRemoveIfClean(worktree, Place.Of(worktree.WorktreePath, folders, dataDirectory));

    /// <inheritdoc cref="TryRemoveIfClean(TeamWorktree, WorktreeFolders, string)"/>
    public static WorktreeCleanupResult TryRemoveIfClean(TeamWorktree worktree, Place place)
    {
        try { return RemoveIfClean(worktree, place); }
        catch (TeamRefusal refusal) { return new(false, refusal.Message); }
    }

    private static WorktreeCleanupResult RemoveIfClean(TeamWorktree worktree, Place place)
    {
        var root = place.Root;
        const string another = "Kept worktree: it is not the one SicTerm made there, or its mark is gone.";
        if (!IsUnderRoot(worktree.WorktreePath, root) || !IsSafeBranchName(worktree.Branch))
            return new(false, "Kept worktree: path or branch failed safety check.");
        // Looked for on the whole way before anything is, as when it was made: one could lead to another worktree of the same names, or to a share.
        const string linked = "Kept worktree: a folder on the way to it is a link, or it is one itself.";
        if (place.Linked(worktree.WorktreePath)) return new(false, linked);
        // On another host one that is not found is gone: its bridge there looks for it first, in the user's own state folder.
        WorktreeCleanupResult Absent() => !place.OnAnotherHost && NotGone(worktree.WorktreePath, new WorktreeRecords(place.DataDirectory).Find(worktree.RecordId)?.MadeIn) is { } why ? new(false, KeptPrefix + why) : new(true, "Worktree directory was already gone.");
        if (!Directory.Exists(worktree.WorktreePath)) return Absent();
        if (!IsSafeExistingDirectoryUnderRoot(worktree.WorktreePath, root))
            return new(false, "Kept worktree: directory is a link or resolves outside SicTerm's worktree root.");
        var repoCommon = RunGit(place, worktree.RepoRoot, "rev-parse", "--path-format=absolute", "--git-common-dir");
        if (GitFolders(place, worktree.WorktreePath) is not var (_, commonDir) || repoCommon.ExitCode != 0
            || !string.Equals(commonDir, Path.GetFullPath(PathOf(repoCommon.Stdout)), LocalPaths.Comparison))
            return new(false, "Kept worktree: git repository does not match the worktree's parent repository.");
        place = place with { CommonDir = commonDir };
        using var turn = RepositoryTurn.Take(commonDir);
        if (turn is null) return new(false, "Kept worktree: another worktree of its repository is still being made or removed.");
        // The one before may have removed it.
        if (!Directory.Exists(worktree.WorktreePath)) return Absent();
        const string locked = "Kept worktree: it is locked.";
        // Git's own folder for it, as it was last told.
        string? own = null;
        string? Identity()
        {
            if (place.OnAnotherHost)
            {
                own = OwnGitDir(place, worktree.WorktreePath, commonDir);
                // Without the record's name a mark there names a record nobody asked by.
                if (worktree.RecordId is { } asked ? own is null || WorktreeRecords.MarkIn(own) != asked : own is not null && IsThere(Path.Combine(own, WorktreeRecords.MarkName))) return another;
                return own is not null && IsLocked(own) ? locked : null;
            }
            if (worktree.RecordId is not { } id) return "Kept worktree: SicTerm has no record of it.";
            // By its files, with no git run: git is told the repository, and would not say that a file there names another by now.
            var (found, unproven) = WorktreeInventory.Verify(worktree.WorktreePath, place);
            if (found is null) return KeptPrefix + unproven;
            own = found.GitDir;
            if (found.Mark != id) return another;
            if (IsLocked(own)) return locked;
            return new WorktreeRecords(place.DataDirectory).Find(id) is { } record && found.IsOf(record) && SamePath(found.CommonDir, commonDir) && SamePath(record.Path, worktree.WorktreePath)
                && record.Branch == worktree.Branch && string.Equals(record.BaseCommit, worktree.BaseCommit, StringComparison.OrdinalIgnoreCase) ? null : "Kept worktree: SicTerm's record of it is gone, or does not match it.";
        }
        if (Identity() is { } notIt) return new(false, notIt);
        // Git's status may run a filter's driver to compare a file, so the settings are read first here too, and held while it runs.
        using var held = HeldSettings.Hold(commonDir);
        if (Unsettled(held) is { } unsafeSettings) return new(false, unsafeSettings);
        // The branch and HEAD first: the files are what changes last, and they are asked for again right before the worktree goes.
        var branch = RunGit(place, worktree.WorktreePath, "symbolic-ref", "--short", "HEAD");
        var head = RunGit(place, worktree.WorktreePath, "rev-parse", "HEAD");
        if (IndexIn(place, worktree.WorktreePath) is not { } index) return new(false, "Kept worktree: git ls-files failed.");
        // Before git looks at the files: in a submodule's folder that is a repository, that one's settings would count, and its filters run.
        static string? Unlookable(IndexFiles files, string top) => files.Overlooked ? KeptPrefix + Overlooked : WorktreeIgnored.SubmoduleHoldsFiles(files.Submodules, top) ? "Kept worktree: a submodule's folder in it is not empty." : null;
        if (Unlookable(index, worktree.WorktreePath) is { } filled) return new(false, filled);
        // Those git keeps for this worktree alone would go with it, commits and all.
        string? Repositories() => own is not null && WorktreeInventory.HoldsSubmoduleRepositories(own) ? "Kept worktree: git keeps a submodule's repository for it." : null;
        if (Repositories() is { } kept) return new(false, kept);
        var (status, unlisted, _) = StatusOf(worktree.WorktreePath, place);
        if (status is null) return new(false, unlisted!);
        const string ignoredMark = "!! ";
        var entries = status.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToLookup(entry => entry.StartsWith(ignoredMark, StringComparison.Ordinal));
        var (safe, reason) = EvaluateCleanup(string.Join('\n', entries[false]), branch.ExitCode == 0 ? branch.Stdout : null, worktree.Branch, head.ExitCode == 0 ? head.Stdout : null, worktree.BaseCommit);
        if (!safe) return new(false, reason);
        var ignored = entries[true].Select(entry => entry[ignoredMark.Length..]).ToList();
        var work = ignored.Any(WorktreeIgnored.InLeftoverFolder) ? WorktreeIgnored.WorkFolders(index.Paths) : null;
        string? Unseen() => WorktreeIgnored.Problem(ignored, worktree.WorktreePath, worktree.RepoRoot, work: work) is { } loss ? KeptPrefix + loss : null;
        // Going through the ignored files may take a while, and runs no git: the settings are anyone's to write meanwhile, and read again after.
        held?.Dispose();
        if (Unseen() is { } problem) return new(false, problem);
        Checked?.Invoke();
        if (place.Linked(worktree.WorktreePath)) return new(false, linked);
        // Before git is run there again: its files may name another repository by now.
        if (Identity() is { } notItSince) return new(false, notItSince);
        using var heldAgain = HeldSettings.Hold(commonDir);
        if (Unsettled(heldAgain) is { } unsafeNow) return new(false, unsafeNow);
        // An ignored folder is one entry however its files change, so they are gone through again too, and compared again with the main checkout's.
        if (Unseen() is { } since) return new(false, since);
        if (SettingsLocked(commonDir)) return new(false, KeptPrefix + SettingsBusy);
        // A commit or another branch leaves the files as clean as they were.
        var (branchNow, headNow) = HeadOf(place, worktree.WorktreePath);
        var (still, moved) = EvaluateCleanup("", branchNow, worktree.Branch, headNow, worktree.BaseCommit);
        if (!still) return new(false, moved);
        if (Identity() is { } notItNow) return new(false, notItNow);
        // The files at the very last, with nothing between them and the removal: whatever was written while all else was looked at is in this list.
        if (IndexIn(place, worktree.WorktreePath) is not { } indexNow) return new(false, "Kept worktree: git ls-files failed.");
        if (Unlookable(indexNow, worktree.WorktreePath) is { } filledSince) return new(false, filledSince);
        var (again, unlistedNow, _) = StatusOf(worktree.WorktreePath, place);
        if (again != status) return new(false, unlistedNow ?? "Kept worktree: its files changed while they were checked.");
        if ((Unlookable(indexNow, worktree.WorktreePath) ?? Repositories()) is { } filledNow) return new(false, filledNow);
        return TakeAway(place, worktree.RepoRoot, worktree, own, worktree.BaseCommit, force: false, keepBranch: false, heldAgain);

        // Why its settings are not taken as they are held now.
        string? Unsettled(HeldSettings? now) => (now is null ? SettingsUnread : SettingsProblem(place, worktree.WorktreePath)) is { } unsettled ? KeptPrefix + unsettled : null;
    }

    /// <summary>Why nothing is removed while <see cref="SettingsLocked"/>.</summary>
    internal const string SettingsBusy = "another program is writing the repository's git settings, or left its lock on them (config.lock).";

    /// <summary>The branch a worktree is on and the commit it is at, each null when git does not say; no branch too for a detached HEAD.</summary>
    internal static (string? Branch, string? Head) HeadOf(Place place, string worktreePath)
    {
        var branch = RunGit(place, worktreePath, "symbolic-ref", "--short", "-q", "HEAD");
        var head = RunGit(place, worktreePath, "rev-parse", "--verify", "HEAD");
        return (branch.ExitCode == 0 ? PathOf(branch.Stdout) : null, head.ExitCode == 0 ? head.Stdout.Trim() : null);
    }

    /// <summary>How long a git that deletes a worktree's files may take: one that is stopped leaves half of them.</summary>
    private static readonly TimeSpan MostRemoving = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Has git remove a worktree everything was checked of just now, and then its branch, unless that is to stay. With <paramref name="force"/>
    /// git is told so once, which takes changed files along; a locked worktree would need it twice, and stays. The branch goes by <c>-d</c>
    /// alone, which keeps one with commits that are nowhere else, and only from <paramref name="tip"/>.
    /// </summary>
    /// <param name="from">A checkout of the repository that stays, where git is run.</param>
    /// <param name="own">Git's own folder for the worktree, as it was verified. It is not asked for here: nothing comes between the last look at the files and the removal.</param>
    /// <param name="held">The settings as they were checked, let go once the worktree is gone: git writes them anew as it removes a branch.</param>
    internal static WorktreeCleanupResult TakeAway(Place place, string from, TeamWorktree worktree, string? own, string tip, bool force, bool keepBranch, HeldSettings? held)
    {
        // Neither a time limit made for questions nor a stop ends it halfway.
        place = place with { Patience = MostRemoving, Stop = CancellationToken.None, ReadsOnly = false };
        var remove = force ? RunGit(place, from, "worktree", "remove", "--force", "--", worktree.WorktreePath) : RunGit(place, from, "worktree", "remove", "--", worktree.WorktreePath);
        if (remove.ExitCode != 0)
            // Git goes on past a file it cannot delete, and forgets the worktree all the same.
            return new(false, own is null || Directory.Exists(own) ? "Kept worktree: git worktree remove did not succeed."
                : "Kept worktree: git took it out of its repository, but could not delete all of its files. What is left is in its folder, and its branch stays.");
        held?.Dispose();
        var kept = keepBranch ? "stays." : BranchProblem(place, from, worktree.Branch, tip) is { } problem ? "was kept: " + problem : null;
        var words = (force ? "Removed worktree" : "Removed clean worktree") + (kept is null ? " and branch." : ". Its branch " + worktree.Branch + " " + kept);
        // Git for Windows takes no junction away (pnpm's node_modules is full of them) and says it succeeded: what is left is those, and no file.
        if (Directory.Exists(worktree.WorktreePath)) words += " Git left links behind in its folder.";
        return new(true, words) { BranchKept = kept is not null };
    }

    /// <summary>Removes the branch of a worktree that is gone, by <c>-d</c> and from <paramref name="tip"/> alone; why it stays, or null when it is gone. Git keeps one that is checked out elsewhere.</summary>
    private static string? BranchProblem(Place place, string from, string branch, string tip)
    {
        (int ExitCode, string Stdout, string Stderr) Tip() => RunGit(place, from, "rev-parse", "--verify", "--quiet", "refs/heads/" + branch);
        var at = Tip();
        // 1 is git's answer for one that is not there.
        if (at.ExitCode == 1) return null;
        if (at.ExitCode != 0) return "git did not say where it is.";
        if (!string.Equals(at.Stdout.Trim(), tip, StringComparison.OrdinalIgnoreCase)) return "it has moved since.";
        if (place.CommonDir is { } commonDir && SettingsLocked(commonDir)) return SettingsBusy;
        return RunGit(place, from, "branch", "-d", "--", branch).ExitCode == 0 || Tip().ExitCode == 1 ? null : "git branch -d did not delete it.";
    }

    /// <summary>A test's own act once the settings were read for a new worktree, as another program would write to them.</summary>
    internal static Action? SettingsRead { get => s_settingsRead.Value; set => s_settingsRead.Value = value; }
    private static readonly AsyncLocal<Action?> s_settingsRead = new();

    /// <summary>A test's own act between the checks and the removal, as a process still writing there would be.</summary>
    internal static Action? Checked { get => s_checked.Value; set => s_checked.Value = value; }
    private static readonly AsyncLocal<Action?> s_checked = new();

    /// <summary>The files of a worktree that git keeps, by its index.</summary>
    /// <param name="Submodules">Those of <paramref name="Paths"/> that are submodules' folders.</param>
    /// <param name="Overlooked">Whether git is told to take any of them for unchanged without a look, so that no status says what became of it.</param>
    internal sealed record IndexFiles(IReadOnlyList<string> Paths, IReadOnlyList<string> Submodules, bool Overlooked);

    /// <summary>Why a worktree is kept, or its files not compared, where some are <see cref="IndexFiles.Overlooked"/>.</summary>
    internal const string Overlooked = "git is told to overlook changes to files in it (assume-unchanged or skip-worktree).";

    /// <summary>The files git keeps in a worktree; null when it does not say. No file is looked at.</summary>
    internal static IndexFiles? IndexIn(Place place, string worktreePath)
    {
        // Each as "tag mode object stage<tab>path". The tag is lowercase for assume-unchanged and an S for skip-worktree; a submodule's mode is 160000.
        var listed = RunGit(place, worktreePath, "ls-files", "-v", "--stage", "-z");
        if (listed.ExitCode != 0) return null;
        List<string> paths = [], submodules = [];
        var overlooked = false;
        foreach (var item in listed.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (item is not [var tag, ' ', ..] || item.IndexOf('\t') is not (> 0 and var tab)) return null;
            overlooked |= tag == 'S' || char.IsAsciiLetterLower(tag);
            var path = item[(tab + 1)..];
            paths.Add(path);
            if (item.AsSpan(2).StartsWith("160000 ", StringComparison.Ordinal)) submodules.Add(path);
        }
        return new(paths, submodules, overlooked);
    }

    /// <summary>
    /// What git lists of the worktree's changed, untracked and ignored files; without it, why the worktree is kept, and whether git could not open its
    /// settings. It is asked once: it runs the filters of the settings as they are then, which were gone through for this one status alone.
    /// </summary>
    internal static (string? Listed, string? Problem, bool SettingsShut) StatusOf(string worktreePath, Place place)
    {
        // All named outright: a setting of the user's may leave untracked files out. An ignored folder is one entry, whatever is in it. No
        // submodule is entered: its own settings would count there, and one whose folder holds anything keeps the worktree by itself.
        var status = RunGitOnce(place, worktreePath, ["status", "--porcelain", "-z", "--untracked-files=all", "--ignored=matching", "--ignore-submodules=all"]);
        if (status.ExitCode != 0) return (null, "Kept worktree: git status failed.", SettingsShut(status, worktreePath));
        // Git goes on past a folder it may not open, and ends well: what is in it is in no list.
        return status.Stderr.Contains("could not open directory", StringComparison.Ordinal) ? (null, "Kept worktree: git could not open a folder in it.", false) : (status.Stdout, null, false);
    }

    /// <summary>A cleanup's reason for sic.log: how many files, and none of their names, which only Team Comms and the lead are given.</summary>
    public static string LogWords(string reason)
    {
        foreach (var mark in new[] { WorktreeIgnored.LostMark, WorktreeIgnored.RepositoryMark })
            if (reason.IndexOf(mark, StringComparison.Ordinal) is >= 0 and var at) return reason[..(at + mark.Length - 2)] + ".";
        return reason;
    }

    private const string HooksUnavailable = "SicTerm needs a real, empty git-hooks folder in its data directory to manage worktrees.";

    internal static string HooksDirectory(string dataDirectory) => Path.Combine(Path.GetFullPath(dataDirectory), HooksFolder);

    private static string CheckedHooksDirectory(string dataDirectory)
    {
        var hooks = HooksDirectory(dataDirectory);
        try
        {
            if (IsSafeExistingDirectoryUnderRoot(hooks, dataDirectory) && !Directory.EnumerateFileSystemEntries(hooks).Any())
                return hooks;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        throw new TeamRefusal(TeamRefusal.Unavailable, HooksUnavailable);
    }

    private static readonly string[] WorktreeSettings =
    [
        "core.fsmonitor=false", "safe.bareRepository=explicit",
        "hook.post-checkout.enabled=false", "hook.post-index-change.enabled=false",
        "hook.reference-transaction.enabled=false", "hook.pre-auto-gc.enabled=false"
    ];

    /// <summary>What a git that took too long is said to have done.</summary>
    internal const string TimedOut = "git timed out.";

    /// <summary>How often a git that could not open the repository's settings is asked in all, and the milliseconds waited before each time after the first.</summary>
    private const int MostAsked = 10, AskedAgainAfter = 20;

    /// <summary>Whether a git failed since another program had a file of settings for a moment, the repository's or any other. It is then to be asked again.</summary>
    internal static bool SettingsShut((int ExitCode, string Stdout, string Stderr) answer, string workingDirectory) =>
        answer.ExitCode != 0 && answer.Stderr.Contains("error occurred while reading the configuration files", StringComparison.Ordinal) && HeldForAMoment(answer.Stderr, workingDirectory);

    /// <summary>
    /// Whether each file that a git says it could not open is one that another program has open or puts in place just now. Git says the same of a folder where a file should be and of a
    /// file the user may not read, so the files themselves are looked at: those stay as they are, and asking again is no use. False where git names none.
    /// </summary>
    internal static bool HeldForAMoment(string stderr, string workingDirectory) => Unopened(stderr, workingDirectory).Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } files && files.All(IsHeldForAMoment);

    private static bool IsHeldForAMoment(string file)
    {
        const int sharingViolation = 32, lockViolation = 33;
        for (var tries = 1; ; tries++)
            try
            {
                if (Directory.Exists(file)) return false;
                // It opens by now.
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) return true;
            }
            // Gone until the next one is in its place. Git says nothing of a file that was never there.
            catch (FileNotFoundException) { return true; }
            catch (UnauthorizedAccessException)
            {
                // Windows says so too of a file that is being replaced, for an instant.
                if (tries == 3) return false;
                Thread.Sleep(10);
            }
            catch (IOException exception) { return exception is not DirectoryNotFoundException && (exception.HResult & 0xFFFF) is sharingViolation or lockViolation; }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>The files a git says it could not open.</summary>
    private static IEnumerable<string> Unopened(string stderr, string workingDirectory)
    {
        const string before = "unable to access '", after = "': Permission denied";
        foreach (var line in stderr.Split('\n'))
            if (line.IndexOf(before, StringComparison.Ordinal) is >= 0 and var at && line.LastIndexOf(after, StringComparison.Ordinal) is var end && end > at + before.Length)
                yield return Path.Combine(workingDirectory, line[(at + before.Length)..end]);
    }

    /// <summary>Whether a git said that it could not open <paramref name="file"/>.</summary>
    private static bool CouldNotOpen(string file, string stderr, string workingDirectory) => Unopened(stderr, workingDirectory).Any(named => SamePath(named, file));

    /// <summary>
    /// Runs git. On Windows one that starts in the very moment another puts new settings in place may not open that file, and fails: it is asked
    /// again where the place names the file (<see cref="Place.SettingsFile"/>). Not for a status (<see cref="StatusOf"/>).
    /// </summary>
    internal static (int ExitCode, string Stdout, string Stderr) RunGit(Place place, string workingDirectory, params string[] arguments)
    {
        for (var asked = 1; ; asked++)
        {
            var answer = RunGitOnce(place, workingDirectory, arguments);
            if (asked == MostAsked || place.SettingsFile is not { } file || !CouldNotOpen(file, answer.Stderr, workingDirectory) || !SettingsShut(answer, workingDirectory)) return answer;
            if (place.Stop.WaitHandle.WaitOne(AskedAgainAfter)) place.Stop.ThrowIfCancellationRequested();
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunGitOnce(Place place, string workingDirectory, string[] arguments)
    {
        place.Stop.ThrowIfCancellationRequested();
        try
        {
            var start = new ProcessStartInfo(place.Git)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Git writes paths in UTF-8, whatever this PC's console page is.
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            // Command scope overrides repository settings, including for the checkout and cleanup Git runs internally.
            // Git also supports hooks registered in config, independent of hooksPath. Disable the events these calls can fire.
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("core.hooksPath=" + CheckedHooksDirectory(place.DataDirectory));
            foreach (var setting in WorktreeSettings.Concat(place.Settings))
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(setting);
            }
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            // Its warnings are read, so they are in one language. C.UTF-8 is not everywhere, and with -z no path depends on it.
            start.Environment["LC_ALL"] = "C";
            start.Environment.Remove("LANGUAGE");
            // An object that is not here is not fetched for a checkout or a look at the files: a remote's settings could have that run a program.
            start.Environment["GIT_NO_LAZY_FETCH"] = "1";
            if (place.ReadsOnly)
            {
                start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
                // With it a path that asks for the files of a filter would be a file's name, and find none.
                start.Environment.Remove("GIT_LITERAL_PATHSPECS");
            }
            foreach (var name in RepositoryVariables) start.Environment.Remove(name);
            // The git it starts by itself for a new worktree's files has it from this one.
            if (place.CommonDir is { } common) start.Environment["GIT_COMMON_DIR"] = common;
            if (place.WithoutInheritedSettings)
                foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("GIT_CONFIG", StringComparison.Ordinal)).ToArray()) start.Environment.Remove(name);
            foreach (var (name, value) in place.Variables ?? new Dictionary<string, string>()) start.Environment[name] = value;
            using var job = place.ReadsOnly && OperatingSystem.IsWindows() ? ProcessJob.Start(start) : null;
            // The job's own is closed with the job.
            using var unjobbed = job is null ? Process.Start(start) : null;
            var process = job?.Program ?? unjobbed;
            if (process is null) return (-1, "", "git could not be started.");
            using var output = job is null ? process.StandardOutput : null;
            using var errors = job is null ? process.StandardError : null;
            using var reading = new CancellationTokenSource();
            var said = job?.ReadToEndAsync(reading.Token) ?? Both(output!.ReadToEndAsync(reading.Token), errors!.ReadToEndAsync(reading.Token));
            static async Task<(string Output, string Errors)> Both(Task<string> output, Task<string> errors)
            {
                await Task.WhenAll(output, errors).ConfigureAwait(false);
                return (await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
            }
            // All of it, and gone when this returns.
            void End()
            {
                if (job is not null) { job.End(); return; }
                try { process.Kill(entireProcessTree: true); process.WaitForExit(ProcessJob.MostEnding); } catch { }
            }
            // Its output is nobody's any more, and a process that still has it open is not waited for.
            void Leave()
            {
                End();
                reading.Cancel();
                _ = said.ContinueWith(static read => _ = read.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            using var stopping = place.Stop.Register(End);
            var clock = Stopwatch.StartNew();
            if (!process.WaitForExit((int)place.Patience.TotalMilliseconds))
            {
                Leave();
                place.Stop.ThrowIfCancellationRequested();
                return (-1, "", TimedOut);
            }
            // One that was stopped has not ended for sure where this one has: what it started may still be there.
            if (place.Stop.IsCancellationRequested) { Leave(); place.Stop.ThrowIfCancellationRequested(); }
            place.Ended?.Invoke();
            // What it said may still be coming in, or never end, where something it started has its output too.
            var left = place.Patience - clock.Elapsed;
            try
            {
                if (!said.Wait(left > TimeSpan.Zero ? (int)left.TotalMilliseconds : 0, place.Stop)) { Leave(); return (-1, "", TimedOut); }
            }
            catch (OperationCanceledException) { Leave(); throw; }
            // Thrown as it is below.
            catch (AggregateException) { }
            var (stdout, stderr) = said.GetAwaiter().GetResult();
            return (process.ExitCode, stdout, stderr);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return (-1, "", exception.Message);
        }
    }
}
