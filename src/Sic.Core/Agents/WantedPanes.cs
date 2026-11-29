namespace Sic.Core.Agents;

/// <summary>
/// Which pane Ctrl+Shift+J goes to: the next one that wants the user (Blocked, Error, Attention or Done, the states a tab shows
/// in bold), in the order the Workspaces panel lists them, workspaces, then tabs, then panes.
/// </summary>
public static class WantedPanes
{
    /// <summary>Whether a pane in <paramref name="state"/> wants the user: it waits for them, failed, or holds a result unseen.</summary>
    public static bool IsWanted(PaneState state) => state is PaneState.Blocked or PaneState.Error or PaneState.Attention or PaneState.Done;

    /// <summary>
    /// The index of the next wanted pane after <paramref name="current"/> (the pane with the keyboard, or -1 for none) in
    /// <paramref name="panes"/>, wrapping round, so the current pane comes last and is chosen only when it alone is wanted.
    /// While any pane is Blocked only the Blocked ones count, since they cannot go on until the user acts. Null when nothing is
    /// wanted.
    /// </summary>
    public static int? Next(IReadOnlyList<PaneState> panes, int current)
    {
        ArgumentNullException.ThrowIfNull(panes);
        if (panes.Count == 0) return null;
        var blocked = panes.Any(state => state == PaneState.Blocked);
        var start = current >= 0 && current < panes.Count ? current : -1;
        for (var step = 1; step <= panes.Count; step++)
        {
            var index = ((start + step) % panes.Count + panes.Count) % panes.Count;
            var state = panes[index];
            if (blocked ? state == PaneState.Blocked : IsWanted(state)) return index;
        }
        return null;
    }
}
