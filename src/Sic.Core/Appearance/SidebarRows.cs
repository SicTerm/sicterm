using Sic.Core.State;

namespace Sic.Core.Appearance;

/// <summary>
/// What the Agent Workspaces panel's rows say beyond a session's name: its second line, the subfolder it works in, and which
/// workspaces are listed at all (Settings → Layout → Interface density, Show subfolder names, Hide inactive workspaces).
/// </summary>
public static class SidebarRows
{
    /// <summary>What a pane's state reads as on a row's second line: nothing for one that is running and ready, which needs nobody; its hover card and accessibility name say so.</summary>
    public const string Ready = "Ready";

    /// <summary>What a pane that is not running reads as: left out of a row's second line too, so a restored placeholder with no model or subfolder is a one-line row.</summary>
    public const string NotRunning = "Not running";

    /// <summary>The non-empty parts joined by " · ": the model, the state, the subfolder; empty when there are none.</summary>
    public static string Line(params string?[] parts) => string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()));

    /// <summary>The state as a row's second line shows it: <see cref="Ready"/> and <see cref="NotRunning"/> left out, any other word kept.</summary>
    public static string? State(string? state) => state is Ready or NotRunning ? null : state;

    /// <summary>
    /// The leaf of the folder a session works in, for a row that names it: null when <paramref name="show"/> is off, when there is
    /// no folder, or when it is its workspace's own folder (<paramref name="home"/>), which the workspace's row already names.
    /// A workspace with no folder (Scratch) names every session's.
    /// </summary>
    public static string? Subfolder(string? home, string? directory, bool show)
    {
        if (!show || string.IsNullOrWhiteSpace(directory)) return null;
        if (home is not null && PinnedFolders.Same(home, directory)) return null;
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory.Trim()));
        return leaf.Length > 0 ? leaf : directory.Trim();
    }

    /// <summary>
    /// The width a badge beside a name has: what the name leaves of <paramref name="room"/>, up to the badge's own; 0, for no badge,
    /// when that is less than <see cref="BadgeLeast"/>. The name is never cut for it.
    /// </summary>
    public static double BadgeRoom(double room, double name, double badge, double gap)
    {
        var left = room - name - gap;
        return badge > 0 && left >= Math.Min(badge, BadgeLeast) ? Math.Min(badge, left) : 0;
    }

    /// <summary>The least room a badge is shown in, about four letters.</summary>
    public const double BadgeLeast = 36;

    /// <summary>
    /// Which workspaces the panel lists, given each one's open tabs and whether it is the one shown: every one while
    /// <paramref name="hideInactive"/> is off; otherwise those with a tab open and the one shown, unless none has a tab, when every
    /// one is, so the panel is never empty. <c>Hidden</c> counts those left out.
    /// </summary>
    public static (bool[] Listed, int Hidden) Listed(IReadOnlyList<(int Tabs, bool Current)> workspaces, bool hideInactive)
    {
        var listed = new bool[workspaces.Count];
        var anyActive = workspaces.Any(workspace => workspace.Tabs > 0);
        for (var index = 0; index < workspaces.Count; index++)
            listed[index] = !hideInactive || !anyActive || workspaces[index].Tabs > 0 || workspaces[index].Current;
        return (listed, listed.Count(shown => !shown));
    }
}
