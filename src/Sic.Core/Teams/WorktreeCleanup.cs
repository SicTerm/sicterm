using Sic.Core.Hosts;

namespace Sic.Core.Teams;

/// <summary>What the user may do about a worktree of the list besides opening it.</summary>
public enum WorktreeAction
{
    /// <summary>Nothing: it is there to be looked at.</summary>
    None,
    /// <summary>Remove it at one click: nothing in it would be lost.</summary>
    Remove,
    /// <summary>Remove it with its changes, once its branch's name was typed.</summary>
    ForceRemove,
    /// <summary>Drop the record of one that is no longer there.</summary>
    Forget
}

/// <param name="Why">For <see cref="WorktreeAction.None"/>, why not, as a sentence.</param>
public sealed record WorktreeOffer(WorktreeAction Action, string? Why = null);

/// <summary>A removal the user asked for, with what they were shown: it is done to that and to nothing else.</summary>
/// <param name="Typed">The branch's name as the user typed it, for <see cref="WorktreeAction.ForceRemove"/>.</param>
public sealed record WorktreeRemoval(WorktreeEntry Entry, WorktreeLook Look, WorktreeAction Action, string? Typed = null);

/// <summary>
/// The user's own removal of worktrees from the list (<see cref="WorktreeInventory"/>). That a folder is shown to be a worktree is never enough: it has to be the
/// very one SicTerm made, by its record and the mark git's folder for it holds, still on its branch, unlocked, with no pane open in it, and all
/// that is in it known. Everything is looked at anew right before git is run, and whatever is no longer as the user saw it ends the removal.
/// </summary>
public static class WorktreeCleanup
{
    private const string Open = "A pane is open in it.", NoRecord = "SicTerm has no record of making it.", Locked = "It is locked (git worktree lock).",
        Another = "It is not the one SicTerm made there, or its mark is gone.", Changed = "It changed since it was shown. Nothing was removed; look at it again.",
        RecordChanged = "SicTerm's record of it is gone or changed.";

    /// <summary>What may be done about a worktree, by what is known of it.</summary>
    /// <param name="look">What git said of it; null while it was not asked.</param>
    /// <param name="open">Whether a pane is open in it or in a folder of it (<see cref="TeamWorktrees.IsOpenIn"/>).</param>
    public static WorktreeOffer Offer(WorktreeEntry entry, WorktreeLook? look, bool open)
    {
        static WorktreeOffer Not(string why) => new(WorktreeAction.None, why);
        if (entry.Location == WorktreeLocation.Missing) return entry.Record is null ? Not(NoRecord) : new(WorktreeAction.Forget);
        if (!entry.IsVerified) return Not(entry.Note ?? "The folder is not shown to be a worktree of SicTerm's.");
        if (entry.Record is not { } record) return Not(entry.Note ?? NoRecord);
        if (open) return Not(Open);
        if (look is null) return Not("It was not checked yet.");
        var status = look.Status;
        if (status.Problem is { } problem) return Not(problem);
        if (look.Locked is not false) return Not(look.Locked is null ? "Whether it is locked is unknown." : Locked);
        if (status.Detached) return Not("It is on no branch (detached HEAD).");
        if (status.Branch is not { } branch) return Not("The branch it is on is unknown.");
        if (branch != record.Branch) return Not("It is on another branch than the one it was made with.");
        if (status.SubmoduleFiles || look.SubmoduleRepositories) return Not("It has a submodule with files or a repository of its own.");
        if (status.Changes is not { } changes) return Not(status.NotCompared ?? "Its changed files are unknown.");
        if (status.Diverged) return Not("Its history has parted from the commit it was made from.");
        if (status.Commits is not { } commits || look.Head is not { } head) return Not("Its commits are unknown.");
        // The very commit: no commits of its own is also what one says that was set back behind its base.
        var atBase = string.Equals(head, record.BaseCommit, StringComparison.OrdinalIgnoreCase);
        if (atBase != (commits == 0)) return Not("Its commits are unknown.");
        return new(atBase && changes is { Tracked: 0, Untracked: 0, Ignored: 0 } ? WorktreeAction.Remove : WorktreeAction.ForceRemove);
    }

    /// <summary>Whether <paramref name="typed"/> is the very name of the worktree's branch.</summary>
    public static bool IsConfirmed(WorktreeEntry entry, string? typed) => entry.Record is { } record && string.Equals(typed, record.Branch, StringComparison.Ordinal);

    /// <summary>What a forced removal takes and what it leaves, for the question before it: the files, the commits, and the branch.</summary>
    public static IReadOnlyList<string> ForceWords(WorktreeRemoval asked)
    {
        var (branch, commits) = (asked.Entry.Record?.Branch ?? "", asked.Look.Status.Commits ?? 0);
        return
        [
            asked.Look.Status.Changes is { Tracked: 0, Untracked: 0, Ignored: 0 } ? "No changed, untracked or ignored files." : "Deleted for good: " + ChangesOf(asked.Look.Status.Changes) + ".",
            commits == 0 ? "No new commits." : commits == 1 ? "1 new commit." : commits + " new commits.",
            commits == 0 ? "The branch " + branch + " has no commits of its own, and goes with the worktree. Git keeps it if the commit it is at is not merged (git branch -d)."
                : "The branch " + branch + " stays in the repository, with " + (commits == 1 ? "its commit." : "its " + commits + " commits.")
        ];

        static string ChangesOf(WorktreeChanges? changes) => changes is null ? "changes that are unknown"
            : Count(changes.Tracked, "changed tracked file", "changed tracked files") + ", " + Count(changes.Untracked, "untracked file", "untracked files") + ", " + Count(changes.Ignored, "ignored entry", "ignored entries");
        static string Count(int count, string one, string many) => count + " " + (count == 1 ? one : many);
    }

    /// <summary>Removes a worktree as the user asked, or keeps it and says why. A <see cref="WorktreeAction.Remove"/> that finds changes is never made a forced one. Its record goes with it.</summary>
    /// <param name="isOpen">Whether a pane is open in it now; asked before anything else and again right before git is run.</param>
    /// <param name="stop">Ends the checks. Once git removes the worktree nothing does.</param>
    public static WorktreeCleanupResult Remove(WorktreeRemoval asked, string dataDirectory, string tempDirectory, Func<bool> isOpen, CancellationToken stop = default) =>
        Remove(asked, dataDirectory, tempDirectory, isOpen, place => place, stop);

    internal static WorktreeCleanupResult Remove(WorktreeRemoval asked, string dataDirectory, string tempDirectory, Func<bool> isOpen, Func<TeamWorktrees.Place, TeamWorktrees.Place> with, CancellationToken stop = default, TimeSpan? patience = null)
    {
        try { return Checked(asked, dataDirectory, tempDirectory, isOpen, with, stop, patience); }
        catch (OperationCanceledException) { return Kept("The checks were stopped."); }
        catch (TeamRefusal refusal) { return Kept(refusal.Message); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return Kept("It could not be read."); }
    }

    private static WorktreeCleanupResult Kept(string why) => new(false, TeamWorktrees.KeptPrefix + why);

    private static WorktreeCleanupResult Checked(WorktreeRemoval asked, string dataDirectory, string tempDirectory, Func<bool> isOpen, Func<TeamWorktrees.Place, TeamWorktrees.Place> with, CancellationToken stop, TimeSpan? patience)
    {
        var entry = asked.Entry;
        if (asked.Action is not (WorktreeAction.Remove or WorktreeAction.ForceRemove) || entry.Record is not { } record) return Kept(NoRecord);
        // By what the user was shown, so that nobody asks for more than was offered.
        var offered = Offer(entry, asked.Look, open: false);
        if (offered.Action != asked.Action) return Kept(offered.Why ?? "It has changes, so it is not removed as a clean one.");
        if (asked.Action == WorktreeAction.ForceRemove && !IsConfirmed(entry, asked.Typed)) return Kept("The name of its branch was not typed.");
        if (isOpen()) return Kept(Open);
        var records = new WorktreeRecords(dataDirectory);
        var (found, unfit) = WorktreeInventory.Verify(entry.Path, dataDirectory, tempDirectory);
        if (found is null) return Kept(unfit ?? Another);
        if (!found.IsOf(record)) return Kept(Another);

        var commonDir = found.CommonDir;
        using var turn = TeamWorktrees.RepositoryTurn.Take(commonDir, patience);
        if (turn is null) return Kept("Another worktree of its repository is still being made or removed.");
        TeamWorktrees.Checked?.Invoke();
        // Before git is run at all: the one before may have removed this one, or its files may lead elsewhere by now.
        if (Drift() is { } drifted) return Kept(drifted);
        // Held from here until the worktree is gone, so that nothing git would run comes into the settings that are checked.
        if (TeamWorktrees.SettingsLocked(commonDir)) return Kept(TeamWorktrees.SettingsBusy);
        using var held = TeamWorktrees.HeldSettings.Hold(commonDir);
        if (held is null) return Kept("The repository's git settings could not be read, or another program is writing them.");
        var place = with(found.Place with { CommonDir = commonDir, ReadsOnly = true, SettingsFile = Path.Combine(commonDir, "config"), Patience = WorktreeInventory.Patience, Stop = stop });
        if (From() is not { } from) return Kept("No other checkout of its repository was found to remove it from.");
        // Its files, commits, branch and all: another count, or another file of the same count, is not what the user agreed to.
        var now = WorktreeInventory.Look(entry, dataDirectory, tempDirectory, with, stop);
        if (now != asked.Look) return Kept(now.Status.Problem ?? Changed);
        if (isOpen()) return Kept(Open);
        // The panes may have been long in answering. What a look at the files alone would not show comes first.
        if (TeamWorktrees.SettingsLocked(commonDir)) return Kept(TeamWorktrees.SettingsBusy);
        var (branch, head) = TeamWorktrees.HeadOf(place, entry.Path);
        if (branch != record.Branch || head != now.Head) return Kept(Changed);
        if (TeamWorktrees.IsLocked(found.GitDir)) return Kept(Locked);
        if (Drift() is { } last) return Kept(last);
        var tree = new TeamWorktree(record.Source, entry.Path, entry.Path, record.Branch, record.BaseCommit) { RecordId = record.Id };
        // The files at the very last, with nothing between them and the removal: whatever was written while all else was looked at is in this list.
        if (!WorktreeInventory.AreFilesAsFound(entry.Path, found.GitDir, now, place)) return Kept(Changed);
        stop.ThrowIfCancellationRequested();
        var result = TeamWorktrees.TakeAway(place, from, tree, found.GitDir, now.Head!, force: asked.Action == WorktreeAction.ForceRemove, keepBranch: now.Status.Commits > 0, held);
        if (result.Removed) records.Forget(tree);
        return result;

        // Whether the record, the mark and the files that make it that worktree are all as they were.
        string? Drift()
        {
            if (records.Find(record.Id) != record) return RecordChanged;
            var (still, why) = WorktreeInventory.Verify(entry.Path, dataDirectory, tempDirectory);
            return still is null ? why ?? Another : still.IsOf(record) ? null : Another;
        }

        // The checkout it was made from, or else the repository's main one, whichever is there and of this very repository.
        string? From()
        {
            foreach (var folder in new[] { record.Source, Path.GetFileName(commonDir) == ".git" ? Path.GetDirectoryName(commonDir) : null })
                if (folder is not null && !WindowsFolders.IsNetwork(folder) && Directory.Exists(folder) && !TeamWorktrees.SamePath(folder, entry.Path)
                    && TeamWorktrees.GitFolders(place with { CommonDir = null }, folder) is var (_, common) && TeamWorktrees.SamePath(common, commonDir)) return folder;
            return null;
        }
    }

    /// <summary>
    /// Drops the record of a worktree that is no longer there, and nothing else: its branch, and what git still keeps of it, stay. One whose
    /// folder is there after all, or whose drive is not, keeps its record.
    /// </summary>
    /// <returns>Whether the record is gone, and the words for it.</returns>
    public static (bool Forgotten, string Words) Forget(WorktreeEntry entry, string dataDirectory, string tempDirectory)
    {
        if (Offer(entry, null, open: false).Action != WorktreeAction.Forget || entry.Record is not { } record) return (false, "Kept record: the worktree is not missing.");
        try
        {
            if (WorktreeInventory.PlaceOf(record.Path, dataDirectory, tempDirectory) is not { } own || WindowsFolders.IsNetwork(record.Path) || own.Place.Linked(record.Path))
                return (false, "Kept record: its folder is outside SicTerm's worktrees folders, or behind a link.");
            if (!IsGone(record.Path)) return (false, "Kept record: the worktree's folder is there, or could not be looked for.");
            var records = new WorktreeRecords(dataDirectory);
            if (records.Find(record.Id) != record) return (false, "Kept record: it is gone or changed since it was shown.");
            return records.Forget(new(record.Source, record.Path, record.Path, record.Branch, record.BaseCommit) { RecordId = record.Id })
                ? (true, "Forgot the record. The branch " + record.Branch + ", if it is still there, stays.") : (false, "Kept record: it could not be deleted.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return (false, "Kept record: it could not be deleted."); }
    }

    /// <summary>Whether nothing is at a path, on a drive that is there: one that cannot be looked at is not gone.</summary>
    private static bool IsGone(string path)
    {
        try { File.GetAttributes(path); return false; }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return Path.GetPathRoot(path) is { Length: > 0 } root && Directory.Exists(root); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}
