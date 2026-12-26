namespace Sic.Core.Agents;

/// <summary>
/// What the workspace indicator at the head of the tab strip shows of the workspaces other than the current one, in rising
/// order of urgency: nothing, the working ring, the yellow dot (Your turn) or the red dot (Needs you).
/// </summary>
public enum OtherWorkspacesState
{
    None,
    Working,
    YourTurn,
    NeedsYou
}

/// <summary>
/// The mark on the workspace indicator while the Agent Workspaces list is not on screen (the sidebar shut, slid away or showing
/// another panel): the most urgent state among the tabs of every workspace but the current one, whose tabs are on the strip
/// beside it. It speaks the rows' and the tabs' language: red for Needs you or Failed, yellow for Your turn or Done, the ring
/// for Working, and nothing else; a tab that is only running shows nothing here.
/// </summary>
public static class OtherWorkspaces
{
    /// <summary>The indicator's state for one tab's state.</summary>
    public static OtherWorkspacesState Of(PaneState state) => state switch
    {
        PaneState.Blocked or PaneState.Error => OtherWorkspacesState.NeedsYou,
        PaneState.Attention or PaneState.Done => OtherWorkspacesState.YourTurn,
        PaneState.Working => OtherWorkspacesState.Working,
        _ => OtherWorkspacesState.None
    };

    /// <summary>
    /// The indicator's state for <paramref name="workspaces"/>, each the states of its tabs' panes, one by one rather than each
    /// tab's most urgent (PaneState ranks Attention above Error, the reverse of the colors), with the one at <paramref name="current"/>
    /// left out (-1 for none): <see cref="OtherWorkspacesState.None"/> while <paramref name="listShown"/>, since the Agent
    /// Workspaces list then shows every workspace's state itself; otherwise the most urgent among the rest.
    /// </summary>
    public static OtherWorkspacesState Mark(IReadOnlyList<IEnumerable<PaneState>> workspaces, int current, bool listShown)
    {
        ArgumentNullException.ThrowIfNull(workspaces);
        if (listShown) return OtherWorkspacesState.None;
        var mark = OtherWorkspacesState.None;
        for (var index = 0; index < workspaces.Count; index++)
        {
            if (index == current) continue;
            foreach (var state in workspaces[index])
            {
                var each = Of(state);
                if (each <= mark) continue;
                mark = each;
                if (mark == OtherWorkspacesState.NeedsYou) return mark;
            }
        }
        return mark;
    }
}
