namespace Sic.Core.Appearance;

/// <summary>
/// What of the sidebar is put away in the window until the pointer reaches its edge (Settings → Autohide sidebar). "off", the
/// default, keeps the rail and an open panel docked in their columns; "rail" puts the rail away while the panel is shut, and an
/// open panel docks both; "all" puts the rail and an open panel away together, and both come out over the terminals. Full screen
/// puts both away whatever this says. Kept as a word, as <see cref="SidebarSide"/> is, and normalized on load so an unknown word
/// leaves the sidebar docked. Until December 21, 2026 it was a switch, whose on is "rail" (<see cref="FromSwitch"/>).
/// </summary>
public static class SidebarAutoHideMode
{
    public const string Off = "off", Rail = "rail", All = "all";
    public static IReadOnlyList<string> Choices { get; } = [Off, Rail, All];

    public static string Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        Rail => Rail,
        All => All,
        _ => Off
    };

    /// <summary>The mode an earlier settings file's switch stands for.</summary>
    public static string FromSwitch(bool on) => on ? Rail : Off;

    /// <summary>Whether the sidebar lies over the terminals, in the window, rather than docked beside them.</summary>
    public static bool Overlays(string? mode, bool panelOpen) => Normalize(mode) switch
    {
        All => true,
        Rail => !panelOpen,
        _ => false
    };

    public static string Label(string? mode) => Normalize(mode) switch
    {
        Rail => "Rail only",
        All => "Rail & open panel",
        _ => "Off"
    };

    /// <summary>The mode's part of the Layout summary line; empty while off.</summary>
    public static string Summary(string? mode) => Normalize(mode) switch
    {
        Rail => "rail autohides",
        All => "sidebar & panel autohide",
        _ => ""
    };
}
