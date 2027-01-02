using System.Text.Json;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>
/// What was so of a worktree when SicTerm made it, saved outside its checkout and never written again. What it does not say is unknown, and a
/// worktree without one is never removed. It is no leave to remove one by itself: that is told from the worktree as it is (<see cref="TeamWorktrees.TryRemoveIfClean(TeamWorktree, TeamWorktrees.Place)"/>).
/// </summary>
/// <param name="Id">The record's own name, and its file's.</param>
/// <param name="Host">The host the worktree is on (<see cref="HostTarget"/>).</param>
/// <param name="Path">The worktree's top folder, as a full path.</param>
/// <param name="Subfolder">The folder the sub-agent began in, from the worktree's top; empty for the top itself.</param>
/// <param name="Source">The top folder of the checkout it was made from.</param>
/// <param name="CommonDir">The folder of git's that all the repository's checkouts share, as it was checked.</param>
/// <param name="GitDir">The folder git keeps for the worktree alone. SicTerm puts the record's <paramref name="Id"/> in a file there (<see cref="WorktreeRecords.MarkName"/>), which goes with the
/// worktree: another made at the same path, of the same repository, has a folder of the same name and not the file.</param>
/// <param name="BaseCommit">The full hash of the commit it was made from.</param>
/// <param name="Branch">The branch made for it.</param>
/// <param name="SourceBranch">The branch the source checkout was on; null when it was on none, or git did not say.</param>
/// <param name="MadeIn">The folder the worktree was made in, as its drive knows it (<see cref="FolderIdentity.IdOf"/>); null where the drive did not say, and in a record of an earlier version.</param>
public sealed record WorktreeRecord(int Version, string Id, string Host, string Path, string Subfolder, string Source, string CommonDir, string GitDir, string BaseCommit, string Branch, string? SourceBranch,
    string Role, DateTimeOffset CreatedAt, string? LeadId = null, string? ChildId = null, string? MadeIn = null)
{
    public const int CurrentVersion = 1;

    /// <summary>The record of a worktree of this PC's that git has just made.</summary>
    /// <exception cref="IOException">Its folder of git's could not be told.</exception>
    public static WorktreeRecord Of(MadeWorktree made, string role, DateTimeOffset now, string? leadId = null, string? childId = null)
    {
        var tree = made.Worktree;
        return new(CurrentVersion, Guid.NewGuid().ToString("N"), HostTarget.Local.ToString(), Full(tree.WorktreePath), TeamWorktrees.RelativeSubfolder(tree.WorktreePath, tree.WorkingDirectory),
            Full(tree.RepoRoot), Full(made.CommonDir), Full(made.GitDir ?? throw new IOException("The new worktree's own git folder could not be told.")), tree.BaseCommit, tree.Branch, made.SourceBranch, role, now.ToUniversalTime(), leadId, childId,
            System.IO.Path.GetDirectoryName(Full(tree.WorktreePath)) is { } folder ? FolderIdentity.IdOf(folder) : null);
    }

    /// <summary>Whether everything it has to say is there and could be so. A file may have been written by anyone, or by a later version.</summary>
    internal bool IsSound(string id) => Version == CurrentVersion && Id == id && Guid.TryParseExact(id, "N", out _) && Host == HostTarget.Local.ToString()
        && IsFull(Path) && IsFull(Source) && IsFull(CommonDir) && IsFull(GitDir)
        && System.IO.Path.GetDirectoryName(GitDir) is { } parent && TeamWorktrees.SamePath(parent, System.IO.Path.Combine(CommonDir, "worktrees")) && Subfolder is not null && Role is not null && TeamWorktrees.IsSafeBranchName(Branch)
        && (BridgeProtocol.IsHex(BaseCommit, 40) || BridgeProtocol.IsHex(BaseCommit, 64)) && CreatedAt != default;

    /// <summary>A full path of this PC's, on no network, in the one way it is written here.</summary>
    private static bool IsFull(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || WindowsFolders.IsNetwork(path) || !System.IO.Path.IsPathFullyQualified(path)) return false;
        try { return string.Equals(Full(path), path, LocalPaths.Comparison); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    internal static string Full(string path) => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
}

/// <summary>The records of this PC's worktrees, a file each in SicTerm's data folder.</summary>
public sealed class WorktreeRecords(string dataDirectory)
{
    public const string FolderName = "worktree-records";
    /// <summary>The file with the record's id in the folder git keeps for the worktree. Git takes it away with that folder.</summary>
    internal const string MarkName = "sicterm-record";
    /// <summary>The most of a record's file that is read, and the most files that are.</summary>
    internal const int MostBytes = 64 * 1024, MostRecords = 5000;

    private readonly string _data = Path.GetFullPath(dataDirectory);
    internal string Folder => Path.Combine(_data, FolderName);
    /// <summary>The most files that are read.</summary>
    internal int Most { get; init; } = MostRecords;

    /// <summary>
    /// Whether the folder of records is on a network, or it or any folder above it up to the top of its drive is a link: nothing is read, written or
    /// removed there then, nor is it looked at further.
    /// </summary>
    private bool IsElsewhere => WindowsFolders.IsNetwork(_data) || FolderLinks.OnTheWayTo(Folder);
    private const string Elsewhere = "The folder with the records of the copies is on a network or behind a link.";

    /// <summary>Marks a worktree git has just made as this record's, and saves the record. Another that came to its path since, which is on another branch, is not marked.</summary>
    /// <returns>Its id.</returns>
    /// <inheritdoc cref="Save" path="/exception"/>
    public string Keep(MadeWorktree made, string role, DateTimeOffset now, string? leadId = null, string? childId = null)
    {
        if (IsElsewhere) throw new IOException(Elsewhere);
        var record = WorktreeRecord.Of(made, role, now, leadId, childId);
        // Where git keeps its branches in tables this file does not say which it is, and the worktree is taken as git told it.
        if (TeamWorktrees.BranchIn(record.GitDir) is not { } on || on != record.Branch && on != TeamWorktrees.BranchInTables) throw new IOException("The worktree at the path is not on the branch just made.");
        using (var mark = new FileStream(Path.Combine(record.GitDir, MarkName), FileMode.CreateNew, FileAccess.Write, FileShare.None)) mark.Write(System.Text.Encoding.ASCII.GetBytes(record.Id));
        return Save(record);
    }

    /// <summary>The id of the record a worktree was marked with, from its folder of git's; null for none.</summary>
    internal static string? MarkIn(string gitDir)
    {
        try
        {
            var file = new FileInfo(Path.Combine(gitDir, MarkName));
            return !file.Exists || TeamWorktrees.IsLink(file) || file.Length != 32 ? null : File.ReadAllText(file.FullName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Writes a new record, whole or not at all. One that is there is never written over.</summary>
    /// <returns>Its id.</returns>
    /// <exception cref="IOException">It is not on disk.</exception>
    /// <exception cref="UnauthorizedAccessException">It is not on disk.</exception>
    public string Save(WorktreeRecord record)
    {
        if (IsElsewhere) throw new IOException(Elsewhere);
        if (!record.IsSound(record.Id)) throw new IOException("Not a worktree's record.");
        new JsonStateStore<WorktreeRecord>(Path.Combine(Folder, record.Id + ".json")).SaveNew(record);
        return record.Id;
    }

    /// <summary>The records that can be gone by, how many files hold none, whether there are more files than are read, and why none was looked for; null when they were.</summary>
    public (IReadOnlyList<WorktreeRecord> Records, int Unreadable, bool More, string? Refused) Read(CancellationToken stop = default)
    {
        var records = new List<WorktreeRecord>();
        var (unreadable, seen) = (0, 0);
        try
        {
            if (IsElsewhere) return ([], 0, false, Elsewhere);
            if (!Directory.Exists(Folder)) return ([], 0, false, null);
            foreach (var file in new DirectoryInfo(Folder).EnumerateFiles("*.json"))
            {
                if (++seen > Most) break;
                stop.ThrowIfCancellationRequested();
                if (ReadOne(file) is { } record) records.Add(record); else unreadable++;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { unreadable++; }
        return (records, unreadable, seen > Most, null);
    }

    /// <summary>The record of this id as it is saved now; null when there is none that can be gone by.</summary>
    internal WorktreeRecord? Find(string? id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        try { return !IsElsewhere && new FileInfo(Path.Combine(Folder, id + ".json")) is { Exists: true } file ? ReadOne(file) : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static WorktreeRecord? ReadOne(FileInfo file)
    {
        try
        {
            if (TeamWorktrees.IsLink(file) || file.Length > MostBytes) return null;
            var record = new JsonStateStore<WorktreeRecord>(file.FullName).Load(() => throw new FileNotFoundException());
            return record.IsSound(Path.GetFileNameWithoutExtension(file.Name)) ? record : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// Drops the record of a worktree SicTerm has just removed, by its id: one of another worktree that was or is at the same path stays. So does
    /// this one while the folder is still there or is not surely gone (<see cref="TeamWorktrees.NotGone"/>), or when it cannot be dropped. Whether another folder is in the
    /// place of the one it was made in is for <see cref="TeamWorktrees.TryRemoveIfClean(TeamWorktree, TeamWorktrees.Place)"/> to have asked.
    /// </summary>
    /// <returns>Whether it was dropped.</returns>
    public bool Forget(TeamWorktree worktree)
    {
        if (!Guid.TryParseExact(worktree.RecordId, "N", out _)) return false;
        try
        {
            if (IsElsewhere || TeamWorktrees.NotGone(worktree.WorktreePath) is not null) return false;
            var file = new FileInfo(Path.Combine(Folder, worktree.RecordId + ".json"));
            if (!file.Exists || ReadOne(file) is not { } record || !TeamWorktrees.SamePath(record.Path, worktree.WorktreePath)) return false;
            file.Delete();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
}

/// <summary>Where a worktree of the list is: in a root of SicTerm's and what it says it is, or not shown to be a worktree of SicTerm's, in which case no git is run in it.</summary>
public enum WorktreeLocation { Durable, LegacyTemp, Unverified }

/// <summary>One worktree of the list.</summary>
/// <param name="Repository">The name of the repository it was made of; null when it is not known.</param>
/// <param name="Record">What was saved of it; null when nothing was, or what was does not fit it: its base is unknown then.</param>
/// <param name="Note">Why it is not verified, or why its record is not gone by; null when there is nothing to say.</param>
/// <param name="FolderMade">When its folder was made, for one without a record.</param>
/// <param name="NotLookedFor">Whether nothing is known of its being there: its path is outside SicTerm's folders or behind a link, and is never looked at.</param>
public sealed record WorktreeEntry(string Path, WorktreeLocation Location, string? Repository, WorktreeRecord? Record, string? Note = null, DateTimeOffset? FolderMade = null, bool NotLookedFor = false)
{
    /// <summary>Whether git may be asked about it.</summary>
    public bool IsVerified => Location is WorktreeLocation.Durable or WorktreeLocation.LegacyTemp;
}

/// <param name="Notes">What the list leaves out, and why.</param>
public sealed record WorktreeListing(IReadOnlyList<WorktreeEntry> Entries, IReadOnlyList<string> Notes);

/// <summary>
/// The clicks on Open in Explorer and Open terminal in the list of copies, each of which has its folder looked at first: the last click counts, and an answer about an earlier one
/// does not. None counts once the list begins to close or a terminal was chosen. For one thread, the window's.
/// </summary>
/// <param name="look">Why a folder may not be opened, for a shell or not; null when it may (<see cref="WorktreeInventory.OpenProblem"/>). Called on that thread, and looks off it.</param>
public sealed class CopyClicks(Func<string, bool, Task<string?>> look)
{
    private int _clicks;
    private bool _over;

    /// <summary>The list begins to close.</summary>
    public void End() => _over = true;

    /// <summary>Whether the click still counts once its folder was looked at, and why the folder may not be opened; null when it may.</summary>
    public async Task<(bool Counts, string? Problem)> ClickAsync(string path, bool forShell)
    {
        if (_over) return (false, null);
        var mine = ++_clicks;
        var problem = await look(path, forShell);
        if (_over || mine != _clicks) return (false, null);
        // The terminal is chosen, and the list closes for it.
        if (forShell && problem is null) _over = true;
        return (true, problem);
    }
}

/// <summary>What git said of one worktree. Each part is null where it did not say.</summary>
/// <param name="Problem">Why git was not asked, or gave no answer; null when it did.</param>
/// <param name="Branch">The branch it is on; null with <paramref name="Detached"/>, or when that is unknown.</param>
/// <param name="Changes">Its changed files; null when unknown.</param>
/// <param name="Commits">How many commits it has that its base has not; null when unknown, as without a record.</param>
/// <param name="Diverged">Whether its base is no longer behind it, as after a reset or a rebase.</param>
/// <param name="SubmoduleFiles">Whether a submodule's folder holds files, or is a link; what is in one is in no count.</param>
/// <param name="NotCompared">Why the changed files alone are unknown; null when they are known, or <paramref name="Problem"/> says it.</param>
public sealed record WorktreeStatus(string? Problem = null, string? Branch = null, bool Detached = false, WorktreeChanges? Changes = null, int? Commits = null, bool Diverged = false, bool SubmoduleFiles = false, string? NotCompared = null);

/// <param name="Tracked">Files git keeps that were changed, added, deleted or renamed, staged or not.</param>
/// <param name="Untracked">Files git does not know.</param>
public sealed record WorktreeChanges(int Tracked, int Untracked)
{
    /// <summary>Counts what <c>git status --porcelain -z</c> printed: each entry is two letters, a space and a path, and ends in a NUL; a rename's or copy's is followed by the path it had.</summary>
    /// <returns>Null for a text that is not that.</returns>
    public static WorktreeChanges? Parse(string porcelain)
    {
        var (tracked, untracked) = (0, 0);
        if (porcelain.Length > 0 && porcelain[^1] != '\0') return null;
        var fields = porcelain.Split('\0');
        // The last is what follows the last NUL: nothing.
        for (var index = 0; index < fields.Length - 1; index++)
        {
            if (fields[index] is not [var staged, var work, ' ', _, ..]) return null;
            if ((staged, work) == ('?', '?')) untracked++;
            // An ignored one, which is never asked for.
            else if (staged == '!') return null;
            else
            {
                tracked++;
                if ((staged is 'R' or 'C' || work is 'R' or 'C') && ++index >= fields.Length - 1) return null;
            }
        }
        return new(tracked, untracked);
    }
}

/// <summary>
/// The worktrees SicTerm has made on this PC, for looking at only: what is in its own two roots and, of a folder the user chose, what is its own there, set beside what was saved of each
/// (<see cref="WorktreeRecords"/>), and what git says of it. Nothing here removes, moves or writes anything in a worktree or its repository.
/// A folder is shown to be a worktree by its files before git is run in it, since git does what it finds there.
/// </summary>
public static class WorktreeInventory
{
    /// <summary>The most folders of one root that are listed.</summary>
    public const int MostListed = 500;
    /// <summary>How long one git may take here.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    /// <summary>How long the whole look at one worktree may take, and how long of that the repository's settings are held at one time (<see cref="Compare"/>).</summary>
    internal static readonly TimeSpan Whole = TimeSpan.FromSeconds(15), MostHeld = TimeSpan.FromSeconds(5);
    /// <summary>How often the settings are let go for another program that writes them before the files are given up on.</summary>
    private const int MostTries = 5;
    /// <summary>The age at which a lock on the settings is taken for one a git that ended early left behind; git holds one for a moment.</summary>
    private static readonly TimeSpan LockAge = TimeSpan.FromSeconds(2);

    private const string IsLinked = "The folder is a link, or a folder on the way to it is.", Mismatch = "The saved record does not match the worktree.", NoRecord = "SicTerm has no record of making it.",
        Late = "Git did not answer in time.", Replaced = "The worktree was replaced since it was listed.", SettingsUnread = "The repository's git settings could not be read.";

    private static (TeamWorktrees.Place Place, WorktreeLocation Location)[] Places(string dataDirectory, WorktreeFolders folders) =>
        [(TeamWorktrees.Place.Durable(dataDirectory), WorktreeLocation.Durable),
            .. folders.Chosen.Where(root => !TeamWorktrees.SamePath(root, TeamWorktrees.DurableRoot(dataDirectory)) && !TeamWorktrees.SamePath(root, TeamWorktrees.Root(folders.TempDirectory))).Select(root => (TeamWorktrees.Place.In(root, dataDirectory), WorktreeLocation.Durable)),
            (TeamWorktrees.Place.Local(folders.TempDirectory, dataDirectory), WorktreeLocation.LegacyTemp)];

    /// <summary>
    /// Whether a folder in one the user chose is to be listed: a record names it, or it is a worktree with SicTerm's mark or on a branch named as SicTerm names them, which a start that
    /// failed halfway leaves. Any other there is the user's own, a worktree of theirs included. In SicTerm's own folders everything is listed. A link is not gone through: it may lead to a share that does not answer, or start a distribution.
    /// </summary>
    private static bool IsListed(string path, TeamWorktrees.Place place, ILookup<string, WorktreeRecord> saved) =>
        !place.IsChosen || saved.Contains(path) || !TeamWorktrees.IsLink(new DirectoryInfo(path)) && HasGitFile(path) && Verify(path, place).Found is { } found
            && (found.Mark is not null || TeamWorktrees.IsSafeBranchName(TeamWorktrees.BranchIn(found.GitDir)));

    private static bool HasGitFile(string folder)
    {
        LookedIn?.Invoke(folder);
        return File.Exists(Path.Combine(folder, ".git"));
    }

    /// <summary>A test's own ear for each folder in one the user chose that is looked in to tell whether it is listed.</summary>
    internal static Action<string>? LookedIn { get => s_lookedIn.Value; set => s_lookedIn.Value = value; }
    private static readonly AsyncLocal<Action<string>?> s_lookedIn = new();

    /// <summary>
    /// Every folder in the roots, and every record of a folder that is not looked at, the newest first. A worktree that is not there is not listed, and its record stays as it is:
    /// by it the conversations of a copy in a folder the user chose are shown with their project (<see cref="SeparateCopies.UseChosen"/>). No git is run.
    /// </summary>
    public static WorktreeListing List(string dataDirectory, WorktreeFolders folders, CancellationToken stop = default) => List(dataDirectory, folders, WorktreeRecords.MostRecords, stop);

    /// <summary>
    /// The list, and which of it a pane is open in (<see cref="IsOpenIn"/>). Both are looked at off the caller's thread, the window's; the panes are asked for on it, once the
    /// list is there: one that opened or closed meanwhile is told as it is.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="stop"/> ended it, between two worktrees at the latest.</exception>
    public static async Task<(WorktreeListing Listing, IReadOnlySet<WorktreeEntry> Open)> ListAsync(string dataDirectory, WorktreeFolders folders,
        Func<(IReadOnlyList<SavedPane> Panes, Func<HostTarget, WslCapabilities?> Known)> panesNow, CancellationToken stop = default)
    {
        var listing = await Task.Run(() => List(dataDirectory, folders, stop), stop);
        stop.ThrowIfCancellationRequested();
        var (panes, known) = panesNow();
        return (listing, await Task.Run(() =>
        {
            var open = new HashSet<WorktreeEntry>();
            foreach (var entry in listing.Entries)
            {
                stop.ThrowIfCancellationRequested();
                if (IsOpenIn(entry, panes, known)) open.Add(entry);
            }
            return open;
        }, stop));
    }

    internal static WorktreeListing List(string dataDirectory, WorktreeFolders folders, int mostRecords, CancellationToken stop = default)
    {
        var (records, unreadable, more, refused) = new WorktreeRecords(dataDirectory) { Most = mostRecords }.Read(stop);
        var saved = records.ToLookup(record => record.Path, LocalPaths.Comparer);
        var entries = new List<WorktreeEntry>();
        var notes = new List<string>();
        var listed = new HashSet<string>(LocalPaths.Comparer);
        foreach (var (place, location) in Places(dataDirectory, folders))
        {
            try
            {
                if (WindowsFolders.IsNetwork(place.Root) || place.Linked(place.Root)) { notes.Add("Not looked in, being a link or on a network: " + place.Root); continue; }
                if (!Directory.Exists(place.Root))
                {
                    if (place.IsChosen && records.Any(record => TeamWorktrees.IsUnderRoot(record.Path, place.Root))) notes.Add("The folder is not there: " + place.Root);
                    continue;
                }
                var found = new List<string>();
                foreach (var folder in Directory.EnumerateDirectories(place.Root))
                {
                    stop.ThrowIfCancellationRequested();
                    if (IsListed(WorktreeRecord.Full(folder), place, saved)) found.Add(folder);
                    if (found.Count > MostListed) break;
                }
                if (found.Count > MostListed) notes.Add("Only the first " + MostListed + " folders are listed of " + place.Root);
                foreach (var folder in found.Take(MostListed))
                {
                    stop.ThrowIfCancellationRequested();
                    var path = WorktreeRecord.Full(folder);
                    listed.Add(path);
                    var entry = Entry(path, location, [.. saved[path]], dataDirectory, folders);
                    // Removed since the root was gone through, whatever it was taken for meanwhile: it has no row, by its record neither.
                    if (Directory.Exists(path)) entries.Add(entry);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { notes.Add("Not read: " + place.Root); }
        }
        foreach (var record in records.Where(record => !listed.Contains(record.Path)).DistinctBy(record => record.Path, LocalPaths.Comparer))
        {
            stop.ThrowIfCancellationRequested();
            // A path outside the roots is anyone's to write in a file, and is not looked at.
            var unseen = PlaceOf(record.Path, dataDirectory, folders) is not { } own ? "The record names a folder outside SicTerm's worktrees folders."
                : own.Place.Linked(record.Path) ? IsLinked : null;
            var unfit = unseen ?? (Directory.Exists(record.Path) ? "The folder was not listed." : null);
            if (unfit is not null) entries.Add(new(record.Path, WorktreeLocation.Unverified, Path.GetFileName(record.Source), record, unfit, NotLookedFor: unseen is not null));
        }
        if (refused is not null) notes.Add(refused);
        if (more) notes.Add("Only " + mostRecords + " records of copies were read; a copy shown without its record may have one that was not.");
        if (unreadable > 0) notes.Add(unreadable == 1 ? "1 record of a copy could not be read." : unreadable + " records of copies could not be read.");
        return new([.. entries.OrderByDescending(entry => entry.Record?.CreatedAt ?? entry.FolderMade ?? default).ThenBy(entry => entry.Path, LocalPaths.Comparer)], notes);
    }

    private static WorktreeEntry Entry(string path, WorktreeLocation location, IReadOnlyList<WorktreeRecord> saved, string dataDirectory, WorktreeFolders folders)
    {
        var (found, problem) = Verify(path, dataDirectory, folders);
        // Only said, never gone by: a folder's own time is no proof of when the worktree was made.
        DateTimeOffset? made = null;
        try { made = Directory.GetCreationTimeUtc(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        if (found is null) return new(path, WorktreeLocation.Unverified, null, null, problem, made, NotLookedFor: problem == IsLinked);
        // In a folder the user chose its branch's name alone does not show whose it is.
        if (found.Place.IsChosen && found.Mark is null && saved.Count == 0) return new(path, WorktreeLocation.Unverified, found.Repository, null, NoRecord, made);
        // One of an earlier worktree at the same path is not this one's, whatever else is the same.
        var record = saved.FirstOrDefault(found.IsOf);
        return new(path, location, found.Repository, record, saved.Count > 0 && record is null ? Mismatch : null, made);
    }

    /// <summary>
    /// Whether one of this PC's panes, or of a distribution's, is open in a worktree of the list or in a folder of it (<see cref="TeamWorktrees.IsOpenIn"/>).
    /// Where the folders lead is looked at for a verified one alone: any other may be a link, or a path anyone wrote in a file, and is compared as it is written.
    /// </summary>
    public static bool IsOpenIn(WorktreeEntry entry, IEnumerable<SavedPane> panes, Func<HostTarget, WslCapabilities?>? known = null) =>
        TeamWorktrees.IsOpenIn(new(entry.Record?.Source ?? "", entry.Path, entry.Path, entry.Record?.Branch ?? "", entry.Record?.BaseCommit ?? ""), null, panes, known, follow: entry.IsVerified);

    /// <summary>The place whose root <paramref name="path"/> lies in, right in it; null for any other path, as for one that is no full path or is on a network.</summary>
    internal static (TeamWorktrees.Place Place, WorktreeLocation Location)? PlaceOf(string path, string dataDirectory, WorktreeFolders folders)
    {
        if (WindowsFolders.IsNetwork(path) || !Path.IsPathFullyQualified(path)) return null;
        foreach (var own in Places(dataDirectory, folders))
            if (Path.GetDirectoryName(path) is { } parent && TeamWorktrees.SamePath(parent, own.Place.Root)) return own;
        return null;
    }

    /// <param name="Mark">The id of the record the worktree was made with (<see cref="WorktreeRecords.MarkIn"/>); null for one without.</param>
    internal sealed record Verified(TeamWorktrees.Place Place, string GitDir, string CommonDir, string? Repository, string? Mark)
    {
        /// <summary>Whether a record is of this very worktree. The branch it is on, or none, is no part of that.</summary>
        public bool IsOf(WorktreeRecord record) => Mark == record.Id && TeamWorktrees.SamePath(record.GitDir, GitDir) && TeamWorktrees.SamePath(record.CommonDir, CommonDir);
    }

    /// <summary>Why a folder may not be opened: it is no plain folder right in one of SicTerm's worktrees folders; null when it is.</summary>
    private static string? FolderProblem(string path, TeamWorktrees.Place? place)
    {
        if (place is null || WindowsFolders.IsNetwork(path) || !Path.IsPathFullyQualified(path) || Path.GetDirectoryName(WorktreeRecord.Full(path)) is not { } parent || !TeamWorktrees.SamePath(parent, place.Root)) return "The folder is not in one of SicTerm's worktrees folders.";
        if (place.Linked(path)) return IsLinked;
        return !Directory.Exists(path) ? "The folder is no longer there." : TeamWorktrees.IsSafeExistingDirectoryUnderRoot(path, place.Root) ? null : IsLinked;
    }

    /// <summary>
    /// Shows by its files alone, with no git run, that a folder is a linked worktree: its <c>.git</c> file names a folder of git's on this PC,
    /// in a repository's <c>worktrees</c>, which names that very file again and belongs to that repository.
    /// </summary>
    internal static (Verified? Found, string? Problem) Verify(string path, string dataDirectory, WorktreeFolders folders) => Verify(path, PlaceOf(path, dataDirectory, folders)?.Place);

    /// <inheritdoc cref="Verify(string, string, WorktreeFolders)"/>
    /// <param name="place">The place the folder has to be right in; null for none, which shows nothing.</param>
    internal static (Verified? Found, string? Problem) Verify(string path, TeamWorktrees.Place? place)
    {
        var unfit = FolderProblem(path, place);
        if (unfit is not null || place is null) return (null, unfit);
        return LinkedTo(path) is var (folders, problem) && folders is var (gitDir, commonDir)
            ? (new(place, gitDir, commonDir, SeparateCopies.RepositoryIn("gitdir: " + gitDir), WorktreeRecords.MarkIn(gitDir)), null) : (null, problem);
    }

    /// <summary>Whether a folder is, by its files, a checkout of the repository whose checkouts share <paramref name="commonDir"/>, a folder that was verified: its main one, or a linked worktree.</summary>
    internal static bool IsCheckoutOf(string folder, string commonDir) => TeamWorktrees.SamePath(Path.Combine(folder, ".git"), commonDir)
        || SeparateCopies.LocalRoot(folder) is { } root && LinkedTo(root).Folders is { } its && TeamWorktrees.SamePath(its.CommonDir, commonDir);

    /// <summary>The folder git keeps for a linked worktree alone and the one its repository's checkouts share, where they name each other; else why it is not shown to be one.</summary>
    /// <param name="path">A plain folder of this PC's, behind no link.</param>
    private static ((string GitDir, string CommonDir)? Folders, string? Problem) LinkedTo(string path)
    {
        const string gitDirPrefix = "gitdir:", notOne = "The folder is not a git worktree.", elsewhere = "Its repository is on a network, behind a link, or gone.", unproven = "Its repository does not name this folder as its worktree.";
        try
        {
            var dotGit = Path.Combine(path, ".git");
            if (SeparateCopies.ReadGitFile(path) is not { } text || !text.StartsWith(gitDirPrefix, StringComparison.Ordinal)) return (null, notOne);
            var named = text.Split('\n')[0][gitDirPrefix.Length..].Trim();
            // Git may keep it relative to the folder it is in (worktree.useRelativePaths).
            if (named.Length == 0 || SeparateCopies.LocalRoot(Path.IsPathRooted(named) ? named : Path.Combine(path, named)) is not { } gitDir) return (null, elsewhere);
            gitDir = WorktreeRecord.Full(gitDir);
            if (Path.GetDirectoryName(gitDir) is not { } parent || !string.Equals(Path.GetFileName(parent), "worktrees", LocalPaths.Comparison) || Path.GetDirectoryName(parent) is not { } commonDir) return (null, unproven);
            if (TeamWorktrees.BackPointer(gitDir) is not { } back || !TeamWorktrees.SamePath(back, dotGit)) return (null, unproven);
            // Git goes by this file for the repository's own folder, so it has to lead where the names do.
            var common = new FileInfo(Path.Combine(gitDir, "commondir"));
            if (!common.Exists || TeamWorktrees.IsLink(common) || common.Length > SeparateCopies.MostGitFileBytes) return (null, unproven);
            var shared = File.ReadAllText(common.FullName).Split('\n')[0].Trim();
            if (shared.Length == 0 || !TeamWorktrees.SamePath(Path.IsPathRooted(shared) ? shared : Path.Combine(gitDir, shared), commonDir)) return (null, unproven);
            return ((gitDir, commonDir), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return (null, notOne); }
    }

    /// <summary>
    /// Why an entry's folder may not be opened now, looked at anew; null when it may. File Explorer may open any plain folder in the roots; a shell,
    /// whose prompt may run git by itself, only a worktree that is shown to be one.
    /// </summary>
    public static string? OpenProblem(string path, string dataDirectory, WorktreeFolders folders, bool forShell) =>
        forShell ? Verify(path, dataDirectory, folders).Problem : FolderProblem(path, PlaceOf(path, dataDirectory, folders)?.Place);

    /// <summary>Asks git about one worktree of the list, for <see cref="Patience"/> each time, <see cref="Whole"/> in all, and no longer than <paramref name="stop"/> lets it.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="stop"/> ended it.</exception>
    public static WorktreeStatus Probe(WorktreeEntry entry, string dataDirectory, WorktreeFolders folders, CancellationToken stop = default) => Probe(entry, dataDirectory, folders, place => place, stop);

    private static WorktreeStatus Unknown(string? problem) => new(problem);

    internal static WorktreeStatus Probe(WorktreeEntry entry, string dataDirectory, WorktreeFolders folders, Func<TeamWorktrees.Place, TeamWorktrees.Place> with, CancellationToken stop = default, TimeSpan? whole = null)
    {
        if (!entry.IsVerified) return Unknown(entry.Note ?? "The folder is not shown to be a worktree of SicTerm's.");
        // The list may be older than what is there now.
        var (found, problem) = Verify(entry.Path, dataDirectory, folders);
        if (found is null) return Unknown(problem);
        if (entry.Record is { } record && !found.IsOf(record)) return Unknown(Replaced);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(whole ?? Whole);
        try
        {
            Directory.CreateDirectory(TeamWorktrees.HooksDirectory(dataDirectory));
            var status = Ask(entry, found, with(found.Place with { ReadsOnly = true, SettingsFile = Path.Combine(found.CommonDir, "config"), Patience = Patience, Stop = limit.Token }));
            // What git said is of the worktree that was looked at first only if that one is still there.
            var (still, _) = Verify(entry.Path, dataDirectory, folders);
            return still is not null && still.Mark == found.Mark && TeamWorktrees.SamePath(still.GitDir, found.GitDir) ? status : Unknown(Replaced);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { return Unknown(Late); }
        catch (TeamRefusal refusal) { return Unknown(refusal.Message); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return Unknown("The worktree could not be read."); }
    }

    private static WorktreeStatus Ask(WorktreeEntry entry, Verified found, TeamWorktrees.Place place)
    {
        var path = entry.Path;
        // Git's own word on the repository, against what its files say: the folder it keeps for the worktree, and the one the repository's checkouts share.
        var folders = TeamWorktrees.RunGit(place, path, "rev-parse", "--path-format=absolute", "--git-dir", "--git-common-dir");
        if (folders.ExitCode != 0) return Unknown(folders.ExitCode != -1 ? "Git does not take the folder for a worktree." : folders.Stderr == TeamWorktrees.TimedOut ? Late : "Git could not be started.");
        // No answer is not another repository's.
        if (folders.Stdout.Split('\n') is not [{ Length: > 0 } own, { Length: > 0 } common, ""]) return Unknown("Git did not report which repository this folder belongs to.");
        var (gitDir, commonDir) = (Path.GetFullPath(TeamWorktrees.PathOf(own)), Path.GetFullPath(TeamWorktrees.PathOf(common)));
        if (!TeamWorktrees.SamePath(gitDir, found.GitDir) || !TeamWorktrees.SamePath(commonDir, found.CommonDir)) return Unknown("Git takes the folder for another repository's.");
        place = place with { CommonDir = commonDir };
        // Status looks into no submodule.
        var kept = TeamWorktrees.IndexIn(place, path);
        var filled = kept is not null && WorktreeIgnored.SubmoduleHoldsFiles(kept.Submodules, path);
        var (listed, notCompared, problem) = Compare(path, commonDir, place);
        if (problem is not null) return Unknown(problem);
        // A status says nothing of a change to a file git is told not to look at, so none is taken for the whole.
        if (kept is { Overlooked: true }) (listed, notCompared) = (null, "Not compared: " + TeamWorktrees.Overlooked);
        var changes = listed is null ? null : WorktreeChanges.Parse(listed);
        // Neither looks at a file of the worktree or runs anything a setting names, so the settings are nobody's to wait for.
        var (branch, detached) = BranchOf(gitDir, path, place);
        var (commits, diverged) = CommitsSince(entry.Record?.BaseCommit, path, place);
        return new(null, branch, detached, kept is not null ? changes : null, commits, diverged, filled, notCompared);
    }

    /// <summary>The branch a worktree is on, or whether it is on none. Git's own file says it, and git is asked only where that does not name one.</summary>
    private static (string? Branch, bool Detached) BranchOf(string gitDir, string path, TeamWorktrees.Place place)
    {
        if (TeamWorktrees.BranchIn(gitDir) is { } named && named != TeamWorktrees.BranchInTables) return (named, false);
        var on = TeamWorktrees.RunGit(place, path, "symbolic-ref", "--short", "-q", "HEAD");
        // 1 is git's answer for a HEAD that is on no branch; anything else is none.
        return (on.ExitCode == 0 ? TeamWorktrees.PathOf(on.Stdout) : null, on.ExitCode == 1);
    }

    /// <summary>The settings that switch filter drivers off.</summary>
    private static IReadOnlyList<string> Without(IReadOnlyList<string> drivers) => [.. drivers.SelectMany(name => new[] { "filter." + name + ".clean=", "filter." + name + ".process=", "filter." + name + ".required=false" })];

    /// <summary>Whether git keeps repositories of submodules in its own folder for a worktree, which go with it, or that cannot be told.</summary>
    internal static bool HoldsSubmoduleRepositories(string gitDir) => HoldsAny(Path.Combine(gitDir, "modules"));

    /// <summary>Whether a folder has anything in it, or cannot be read.</summary>
    private static bool HoldsAny(string folder)
    {
        try { return Directory.EnumerateFileSystemEntries(folder).Any(); }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// The worktree's changed files. Git compares a file with a filter by running the filter's driver, and drivers may come from the user's own
    /// settings or the system's, as Git LFS's do: every one is switched off for this git, and where a file has one of them its comparison would
    /// say nothing, so the changes are unknown. Those files are nobody's to hold, so they are gone through anew at each try, right before the files
    /// are compared, and once more after: an answer they changed under is none. The repository's own settings may have no driver at all. They are held as they were read while
    /// git runs, since one written in between would count, and are let go at once when another program is about to write them (<see cref="SettingsWatch"/>).
    /// </summary>
    /// <returns>The changes as git listed them; else why they alone are unknown, or why nothing is asked of the worktree.</returns>
    private static (string? Listed, string? NotCompared, string? Problem) Compare(string path, string commonDir, TeamWorktrees.Place place)
    {
        var lockFile = Path.Combine(commonDir, "config.lock");
        var (read, shut) = (false, false);
        for (var tries = 0; tries < MostTries; tries++)
        {
            // The user's own settings were being written, most likely: everything is begun again, the filters above all.
            if (shut) Pause();
            // One that stays was left behind: no git writes the settings while it is there.
            DateTime left;
            while (DateTime.UtcNow - (left = SettingsWatch.Written(lockFile)) < LockAge) Pause();
            using var turn = CancellationTokenSource.CreateLinkedTokenSource(place.Stop);
            IReadOnlyList<string> drivers;
            string? listed;
            using (var held = TeamWorktrees.HeldSettings.Hold(commonDir))
            {
                // Being written in this very moment, or not to be read at all.
                if (held is null) { Pause(); continue; }
                read = true;
                turn.CancelAfter(MostHeld);
                using var watch = new SettingsWatch(held, lockFile, left, turn);
                try
                {
                    var brief = place with { Stop = turn.Token };
                    var settings = TeamWorktrees.RunGit(brief, path, "config", "--local", "--no-includes", "--list", "-z");
                    // What was read as they were let go is of no settings in particular.
                    if (watch.Wanted) continue;
                    // Git opens the user's own settings for this too, and fails where those are being written: they are not the ones held here, nor asked for again by RunGit.
                    shut = TeamWorktrees.SettingsShut(settings, path);
                    if (shut && tries < MostTries - 1) continue;
                    if (settings.ExitCode != 0) return (null, null, SettingsUnread);
                    if (TeamWorktrees.UnsafeSettingIn(settings.Stdout) is { } setting) return (null, null, "Not checked: the repository's git settings have " + setting + ", which may run a command.");
                    (drivers, var filtered, shut) = Filters(path, brief);
                    if (watch.Wanted || shut) continue;
                    if (filtered is not null) return (null, filtered, null);
                    var quiet = brief with { Settings = Without(drivers), Ended = watch.EndStatus };
                    if (!watch.BeginStatus()) continue;
                    (listed, shut) = StatusOf(path, quiet);
                    if (shut) continue;
                    if (listed is null) return (null, "Git did not list the changed files.", null);
                }
                catch (OperationCanceledException) when (!place.Stop.IsCancellationRequested) { if (!watch.Wanted) return (null, "Git did not compare the files in time.", null); continue; }
            }
            (var since, var filteredSince, shut) = Filters(path, place);
            if (shut) continue;
            // They will not be read the next time either.
            if (filteredSince == FiltersUnread) return (null, filteredSince, null);
            if (filteredSince is null && since.SequenceEqual(drivers)) return (listed, null, null);
        }
        return read ? (null, "Not compared: git's settings were being written.", null) : (null, null, SettingsUnread);

        void Pause() { if (place.Stop.WaitHandle.WaitOne(20)) place.Stop.ThrowIfCancellationRequested(); }
    }

    /// <summary>
    /// What git lists of the changed and untracked files, null when it does not, and whether it could not open its settings. Ignored files are not asked for, which git would have to
    /// look for. It is asked once: it runs the filters of the settings as they are then, which were gone through for this one status alone.
    /// </summary>
    private static (string? Listed, bool SettingsShut) StatusOf(string path, TeamWorktrees.Place place)
    {
        // Named outright: a setting of the user's may leave untracked files out. No submodule is entered: its own settings would count there.
        var status = TeamWorktrees.RunGit(place with { SettingsFile = null }, path, "status", "--porcelain", "-z", "--untracked-files=all", "--ignore-submodules=all");
        if (status.ExitCode != 0) return (null, TeamWorktrees.SettingsShut(status, path));
        // Git goes on past a folder it may not open, and ends well: what is in it is in no list.
        return (status.Stderr.Contains("could not open directory", StringComparison.Ordinal) ? null : status.Stdout, false);
    }

    /// <summary>
    /// Looks out for another program that is about to write the settings that are held, and has them let go: git makes a <c>config.lock</c> beside the
    /// file first, then tries for about a tenth of a second to put it in place, and fails with it after that. A thread of its own looks, since a
    /// timer's turn comes too late for that while others wait for their gits on the shared ones. Only <c>git status</c> could run what a setting
    /// written now names: until it begins the settings are let go right here, and once it has begun, when it has ended or was stopped.
    /// </summary>
    private sealed class SettingsWatch : IDisposable
    {
        /// <summary>What a file that is not there is said to be written at.</summary>
        private static readonly DateTime Missing = DateTime.FromFileTimeUtc(0);
        private readonly Lock _gate = new();
        private readonly ManualResetEventSlim _done = new();
        private readonly Thread _thread;
        private readonly TeamWorktrees.HeldSettings _held;
        private readonly CancellationTokenSource _turn;
        private bool _wanted, _status, _ended;

        /// <param name="left">When a lock that was left behind was written, which nobody waits by; that of any other time is a new one.</param>
        public SettingsWatch(TeamWorktrees.HeldSettings held, string lockFile, DateTime left, CancellationTokenSource turn)
        {
            (_held, _turn) = (held, turn);
            _thread = new Thread(() =>
            {
                do
                {
                    var written = Written(lockFile);
                    if (written == Missing || written == left) continue;
                    lock (_gate)
                    {
                        if (_ended) return;
                        _wanted = true;
                        if (!_status) held.Dispose();
                    }
                    // Ends the git that runs, here, before this returns.
                    turn.Cancel();
                    return;
                }
                while (!_done.Wait(5));
            }) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Settings watch" };
            _thread.Start();
        }

        /// <summary>When the lock was written; now for one that will not say, which is taken for one at work.</summary>
        public static DateTime Written(string lockFile)
        {
            try { return File.GetLastWriteTimeUtc(lockFile); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return DateTime.UtcNow; }
        }

        /// <summary>Whether another program wants to write the settings.</summary>
        public bool Wanted { get { lock (_gate) return _wanted; } }

        /// <summary>From here on the settings stay held until <see cref="EndStatus"/>, or until this is disposed of; false when they were let go already, and no status may run by them.</summary>
        public bool BeginStatus() { lock (_gate) return _status = !_wanted; }

        /// <summary>The status has ended by itself: the settings are let go, however long what it said takes to go through, and whoever writes them now ends nothing any more.</summary>
        public void EndStatus()
        {
            lock (_gate) { _ended = true; _held.Dispose(); }
            _done.Set();
            _turn.CancelAfter(Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            _done.Set();
            _thread.Join();
            _done.Dispose();
        }
    }

    private const string FiltersUnread = "Not compared: the filters in git's settings could not be read.";

    /// <summary>The filter drivers in all of git's settings, whoever's; and why the files cannot be compared without them, null when none of them has one; and whether another program had a file of settings for a moment, so that neither is known yet.</summary>
    private static (IReadOnlyList<string> Drivers, string? Filtered, bool Shut) Filters(string path, TeamWorktrees.Place place)
    {
        const string first = "filter.", unread = FiltersUnread;
        var keys = TeamWorktrees.RunGit(place, path, "config", "-z", "--name-only", "--get-regexp", @"^filter\.");
        // It goes on past a file it could not open, and ends well without the filters in that one. It opens no other files than those of settings.
        if (keys.Stderr.Contains("unable to access '", StringComparison.Ordinal)) return ([], unread, TeamWorktrees.HeldForAMoment(keys.Stderr, path));
        // 1 is git's answer when there is none.
        if (keys.ExitCode == 1) return ([], null, false);
        if (keys.ExitCode != 0) return ([], unread, false);
        var drivers = keys.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(key => key.EndsWith(".clean", StringComparison.Ordinal) || key.EndsWith(".process", StringComparison.Ordinal)).Select(key => key.LastIndexOf('.') is var end && end > first.Length ? key[first.Length..end] : "").Distinct().ToList();
        // Any other name could neither be switched off nor asked for: a setting given to git ends at its first equals sign.
        if (drivers.Any(name => name.Length == 0 || !name.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_'))) return ([], "Not compared: git's settings have a filter that cannot be switched off.", false);
        foreach (var name in drivers)
        {
            var files = TeamWorktrees.RunGit(place, path, "ls-files", "-z", "--", ":(attr:filter=" + name + ")");
            if (files.ExitCode != 0) return (drivers, unread, TeamWorktrees.SettingsShut(files, path));
            if (files.Stdout.Length > 0) return (drivers, "Not compared: files have the git filter " + name + ", which is not run here.", false);
        }
        return (drivers, null, false);
    }

    /// <summary>The commits HEAD has and the base has not, and whether the base is no longer behind HEAD; unknown without a base this repository has.</summary>
    private static (int? Count, bool Diverged) CommitsSince(string? baseCommit, string path, TeamWorktrees.Place place)
    {
        if (baseCommit is null) return (null, false);
        // Those of the base alone, a tab, and those of HEAD alone: the base is behind HEAD while it has none.
        var counted = TeamWorktrees.RunGit(place, path, "rev-list", "--left-right", "--count", baseCommit + "...HEAD", "--");
        return counted.ExitCode == 0 && counted.Stdout.Trim().Split('\t') is [var left, var right] && int.TryParse(left, out var behind) && int.TryParse(right, out var commits) ? (commits, behind > 0) : (null, false);
    }

    // ---- the words ----

    public static string LocationWords(WorktreeLocation location) => location switch
    {
        WorktreeLocation.Durable => "Durable", WorktreeLocation.LegacyTemp => "Legacy TEMP", _ => "Unverified"
    };

    /// <summary>How many copies were seen to be there, and apart from them how many were not looked for.</summary>
    public static string CountWords(IReadOnlyCollection<WorktreeEntry> entries)
    {
        var unseen = entries.Count(entry => entry.NotLookedFor);
        var seen = entries.Count - unseen;
        if (seen == 0) return unseen == 0 ? "No copies on this PC." : "No copies were found on this PC. " + unseen + (unseen == 1 ? " was" : " were") + " not looked for.";
        var words = seen + (seen == 1 ? " copy" : " copies") + " on this PC.";
        return unseen == 0 ? words : words + " " + unseen + " more " + (unseen == 1 ? "was" : "were") + " not looked for.";
    }

    /// <summary>The branch a worktree is on, where git named it; else that it is on none or that it is unknown, beside the branch it was made with, or its folder's name without a record.</summary>
    /// <param name="status">What git said; null while it is still asked.</param>
    public static string BranchWords(WorktreeEntry entry, WorktreeStatus? status)
    {
        if (status is { Problem: null, Branch: { } on }) return on;
        var madeWith = entry.Record?.Branch;
        if (status is null && entry.IsVerified) return madeWith is null ? "Folder " + Path.GetFileName(entry.Path) : "Made with branch " + madeWith;
        return (status is { Problem: null, Detached: true } ? "On no branch · " : "Branch unknown · ") + (madeWith is null ? "folder " + Path.GetFileName(entry.Path) : "made with " + madeWith);
    }

    /// <summary>The changed files of both kinds, each by its own count.</summary>
    public static string ChangesWords(WorktreeStatus status)
    {
        if (status.Problem is not null || status.Changes is not { } changes) return "Changes unknown";
        var words = changes is { Tracked: 0, Untracked: 0 } ? "No changes" : Count(changes.Tracked, "tracked file") + " changed · " + Count(changes.Untracked, "untracked file");
        return status.SubmoduleFiles ? words + " · submodule files not checked" : words;
    }

    /// <summary>The commits since the worktree was made, and what about its branch is no longer as it was.</summary>
    public static string CommitsWords(WorktreeEntry entry, WorktreeStatus status)
    {
        if (status.Problem is not null) return "Commits unknown";
        List<string> words = [status.Commits is { } count ? count == 0 ? "No new commits" : Count(count, "new commit") : entry.Record is null ? "Commits unknown (no saved base)" : "Commits unknown"];
        if (status.Diverged) words.Add("diverged from its base");
        if (status.Detached) words.Add("detached HEAD");
        else if (status.Branch is { } on && entry.Record is { } record && on != record.Branch) words.Add("branch changed from " + record.Branch);
        return string.Join(" · ", words);
    }

    private static string Count(int count, string one) => count + " " + one + (count == 1 ? "" : "s");
}
