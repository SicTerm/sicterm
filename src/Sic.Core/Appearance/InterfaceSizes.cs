namespace Sic.Core.Appearance;

/// <summary>
/// The sizes of the sidebar's rows and of the status marks in the sidebar, the tabs and the pane headers, in DIPs, in one place:
/// text, icons, row heights and the room between them. Text sizes are those at the usual interface text size
/// (<see cref="InterfaceText"/>), and heights are minimums, so larger text makes its row taller.
/// </summary>
public sealed record InterfaceSizes
{
    public static InterfaceSizes Default { get; } = new();

    /// <summary>The sizes at a density (<see cref="InterfaceDensity"/>).</summary>
    public static InterfaceSizes For(string? density) => InterfaceDensity.Normalize(density) switch
    {
        InterfaceDensity.Compact => Default with { WorkspaceRowHeight = 28, SessionRowHeight = 26, GroupRowHeight = 24, SessionRowPadding = 1, WorkspaceGap = 4, HeaderHeight = 24 },
        InterfaceDensity.Spacious => Default with { WorkspaceRowHeight = 38, SessionRowHeight = 40, GroupRowHeight = 34, SessionRowPadding = 6, WorkspaceGap = 14, HeaderHeight = 34 },
        _ => Default
    };

    /// <summary>A workspace's name in Agent Workspaces.</summary>
    public double WorkspaceTitle { get; init; } = 14;
    /// <summary>A session's name, the same for a session of its own and one in a split or a team.</summary>
    public double SessionTitle { get; init; } = 13;
    /// <summary>The name over a split's or a team's sessions.</summary>
    public double GroupTitle { get; init; } = 13;
    /// <summary>A row's second line, a folder at its right, and a count.</summary>
    public double Detail { get; init; } = 12;
    /// <summary>An agent's icon in a session's row, and a workspace's own mark.</summary>
    public double RowIcon { get; init; } = 16;
    public double WorkspaceRowHeight { get; init; } = 32;
    public double SessionRowHeight { get; init; } = 32;
    /// <summary>Over and under a session's text, so a row of two lines stands clear of the next.</summary>
    public double SessionRowPadding { get; init; } = 3;
    public double GroupRowHeight { get; init; } = 28;
    /// <summary>The room between one workspace and the next.</summary>
    public double WorkspaceGap { get; init; } = 8;
    /// <summary>From the line under a workspace's chevron to its sessions' icons, so their names start well inside its own, and from a group's own line to its sessions'.</summary>
    public double SessionIndent { get; init; } = 30;
    public double NestedIndent { get; init; } = 12;
    /// <summary>The bar at the leading edge of the selected session.</summary>
    public double SelectionMarker { get; init; } = 3;
    /// <summary>The room kept for a status mark whether or not it shows one, so nothing beside it moves as a state comes and goes.</summary>
    public double StatusSlot { get; init; } = 12;
    public double StatusDot { get; init; } = 7;
    public double StatusRing { get; init; } = 12;
    /// <summary>A pane's header: its height, its title, and the rest of its words.</summary>
    public double HeaderHeight { get; init; } = 28;
    public double HeaderTitle { get; init; } = 12;
    public double HeaderDetail { get; init; } = 11;
    /// <summary>The marks in a pane's header, which is lower than a row.</summary>
    public double HeaderStatusDot { get; init; } = 6;
    public double HeaderStatusRing { get; init; } = 10;
    /// <summary>A sub-agent's mark on its lead's chip.</summary>
    public double PipDot { get; init; } = 5;
    public double PipSlot { get; init; } = 8;
}
