using Sic.Core.Hosts;

namespace Sic.Core.Teams;

/// <summary>
/// The worktrees each team leaves behind, for the one notice as its last pane closes. Team Comms' lines hold only a team's newest, so an early one
/// could be missing there. Used on the window's thread.
/// </summary>
public sealed class KeptWorktrees
{
    private const int MostShown = 3;
    private readonly Dictionary<string, List<(HostTarget Host, string Path, string Words)>> _teams = new(StringComparer.Ordinal);

    /// <summary>A worktree stays; said again of the same one, the newer <paramref name="words"/> count.</summary>
    /// <param name="words">The whole line, for a team with one alone (<see cref="TeamCommsLog.WorktreeKeptWords"/>).</param>
    public void Add(string leadId, HostTarget host, string path, string words)
    {
        if (!_teams.TryGetValue(leadId, out var kept)) _teams[leadId] = kept = [];
        var at = kept.FindIndex(item => item.Host.Equals(host) && item.Path == path);
        if (at < 0) kept.Add((host, path, words)); else kept[at] = (host, path, words);
    }

    /// <summary>The team's notice, its list then forgotten; null when it leaves none.</summary>
    /// <param name="isThere">Whether a folder of this PC's is still there. A distribution's cannot be looked at from here.</param>
    public (string Title, string Text)? Take(string leadId, Func<string, bool> isThere)
    {
        if (!_teams.Remove(leadId, out var all)) return null;
        var kept = all.Where(item => !item.Host.IsLocal || isThere(item.Path)).ToList();
        return kept.Count switch
        {
            0 => null,
            1 => ("Worktree kept", kept[0].Words),
            _ => (kept.Count + " worktrees kept", string.Join("\n", kept.Take(MostShown).Select(item => (item.Host.IsLocal ? "" : item.Host.Name + ": ") + item.Path))
                + (kept.Count > MostShown ? "\nand " + (kept.Count - MostShown) + " more" : ""))
        };
    }
}
