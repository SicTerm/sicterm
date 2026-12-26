namespace Sic.Core.Alerts;

/// <summary>
/// The window Windows has in front, as read while SicTerm's own window is not the active one.
/// </summary>
/// <param name="ProcessId">The process that owns it; 0 when no window is in front (the desktop locked, or nothing active).</param>
/// <param name="Visible">Whether it is shown (IsWindowVisible).</param>
/// <param name="Cloaked">Whether the desktop's compositor hides it (DWMWA_CLOAKED): another virtual desktop's, or an app not yet shown.</param>
/// <param name="Minimized">Whether it is minimized.</param>
public readonly record struct FrontWindow(int ProcessId, bool Visible, bool Cloaked, bool Minimized)
{
    /// <summary>No window in front.</summary>
    public static readonly FrontWindow None = new(0, false, false, false);

    /// <summary>
    /// Whether the user can still be watching SicTerm's window though Windows has made another the active one: SicTerm's own
    /// (a popup of its own), one nobody can see (hidden, cloaked or minimized), or one of a process SicTerm started, its panes'
    /// programs and their console hosts. A console program can bring its console window forward (SetForegroundWindow or
    /// ShowWindow on GetConsoleWindow); under a pseudoconsole that window is the host's hidden one, so the program's own pane
    /// lost the active window to a window nobody sees, and a turn that ended then asked for attention as if the user had looked
    /// away. Nothing in front (a locked desktop) and any other app's shown window leave SicTerm out of view, as before.
    /// </summary>
    public bool KeepsWatched(int ownProcessId, Func<int, int?> parentOf)
    {
        if (ProcessId == 0) return false;
        if (ProcessId == ownProcessId) return true;
        if (!Visible || Cloaked || Minimized) return true;
        return DescendsFrom(ProcessId, ownProcessId, parentOf);
    }

    /// <summary>Whether <paramref name="processId"/> was started, directly or further down, by <paramref name="ancestorId"/>; a loop or a missing parent ends the walk.</summary>
    public static bool DescendsFrom(int processId, int ancestorId, Func<int, int?> parentOf)
    {
        var seen = new HashSet<int> { processId };
        for (var id = processId; ;)
        {
            if (parentOf(id) is not { } parent || parent == 0) return false;
            if (parent == ancestorId) return true;
            // A process id can be reused, so a parent chain can loop; it is short, and a long one is no pane's.
            if (!seen.Add(parent) || seen.Count > 64) return false;
            id = parent;
        }
    }
}
