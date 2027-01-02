using Sic.Core.Hosts;

namespace Sic.Core.Teams;

/// <summary>What becomes of the record of a worktree (<see cref="WorktreeRecords"/>) once the worktree is gone. Nothing here removes a worktree: only a closed sub-agent's own is, and only while nothing in it would be lost (<see cref="TeamWorktrees.TryRemoveIfClean(TeamWorktree, WorktreeFolders, string)"/>).</summary>
public static class WorktreeCleanup
{
    internal const string NoRecord = "SicTerm has no record of making it.";

    /// <summary>
    /// Drops the record of a worktree that is no longer there, and nothing else: its branch, and what git still keeps of it, stay. One whose
    /// folder is there after all, or is not surely gone (<see cref="TeamWorktrees.NotGone"/>), keeps its record.
    /// </summary>
    /// <returns>Whether the record is gone, and the words for it.</returns>
    public static (bool Forgotten, string Words) Forget(WorktreeRecord record, string dataDirectory, WorktreeFolders folders)
    {
        try
        {
            if (WorktreeInventory.PlaceOf(record.Path, dataDirectory, folders) is not { } own || WindowsFolders.IsNetwork(record.Path) || own.Place.Linked(record.Path))
                return (false, "Kept record: its folder is outside SicTerm's worktrees folders, or behind a link.");
            if (TeamWorktrees.NotGone(record.Path) is { } why) return (false, "Kept record: " + why);
            var records = new WorktreeRecords(dataDirectory);
            if (records.Find(record.Id) != record) return (false, "Kept record: it is gone or changed since it was shown.");
            return records.Forget(new(record.Source, record.Path, record.Path, record.Branch, record.BaseCommit) { RecordId = record.Id })
                ? (true, "Forgot the record. The branch " + record.Branch + ", if it is still there, stays.") : (false, "Kept record: it could not be deleted.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return (false, "Kept record: it could not be deleted."); }
    }
}
