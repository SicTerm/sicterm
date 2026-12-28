using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>
/// Who has one of this PC's worktrees for the moment: a start that has made it and has no pane in it yet, or a removal. Only one may, so a
/// worktree is not removed from under a sub-agent about to begin in it, and no pane starts in one that is going. For any thread.
/// </summary>
public sealed class WorktreeClaims
{
    private readonly Lock _gate = new();
    /// <summary>Each by where its top folder leads, so that another way to it is the same one, with its path as it was given and whether it is being removed.</summary>
    private readonly Dictionary<string, (string Path, bool Removal)> _held = new(LocalPaths.Comparer);

    /// <summary>For a start, until its pane is there or it came to nothing; null while another has the worktree.</summary>
    public IDisposable? Start(string worktreePath) => Take(worktreePath, removal: false);

    /// <summary>For a removal, from before it is asked which panes are open until git has ended; null while another has the worktree.</summary>
    public IDisposable? Remove(string worktreePath) => Take(worktreePath, removal: true);

    /// <summary>Whether <paramref name="pane"/> would start in a worktree that is being removed, or in a folder of one (<see cref="TeamWorktrees.IsOpenIn"/>).</summary>
    public bool IsBeingRemoved(SavedPane pane, Func<HostTarget, WslCapabilities?>? known = null)
    {
        string[] going;
        lock (_gate) going = [.. _held.Values.Where(held => held.Removal).Select(held => held.Path)];
        return going.Any(path => TeamWorktrees.IsOpenIn(new("", path, path, "", ""), null, [pane], known));
    }

    private Claim? Take(string worktreePath, bool removal)
    {
        var path = WorktreeRecord.Full(worktreePath);
        var key = FolderIdentity.Followed(path) ?? path;
        lock (_gate) return _held.TryAdd(key, (path, removal)) ? new(this, key) : null;
    }

    private sealed class Claim(WorktreeClaims claims, string key) : IDisposable
    {
        private bool _over;

        public void Dispose()
        {
            lock (claims._gate)
            {
                if (_over) return;
                _over = true;
                claims._held.Remove(key);
            }
        }
    }
}
