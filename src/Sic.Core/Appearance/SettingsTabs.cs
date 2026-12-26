namespace Sic.Core.Appearance;

/// <summary>
/// The Settings panel's categories, reached from the strip of icons at the Settings drawer's foot or Settings search.
/// The last category opened is saved, and Settings opens on it; an unknown word opens General.
/// </summary>
public static class SettingsTabs
{
    public const string General = "general", Appearance = "appearance", Layout = "layout", Terminal = "terminal", Alerts = "alerts", Agents = "agents", Teams = "teams", About = "about";
    public static IReadOnlyList<string> Choices { get; } = [General, Appearance, Layout, Terminal, Alerts, Agents, Teams, About];

    public static string Normalize(string? tab) => tab?.Trim().ToLowerInvariant() is { } word && Choices.Contains(word) ? word : General;

    public static string Label(string? tab) => Normalize(tab) switch
    {
        Appearance => "Appearance",
        Layout => "Layout",
        Terminal => "Terminal & Shell",
        Alerts => "Alerts",
        Agents => "Agents",
        Teams => "SicTeams",
        About => "About & Data",
        _ => "General"
    };

    /// <summary>
    /// The Segoe Fluent Icons glyph for each category, on the strip, the top bar and search hits. None is one the window's rail
    /// wears beside the drawer (<see cref="RailGlyphs"/>): General is the sliders, not the rail's Settings gear, and Agents the
    /// developer tools, not the rail's Agent Workspaces robot.
    /// </summary>
    public static string Glyph(string? tab) => Normalize(tab) switch
    {
        Appearance => "\uE790",
        Layout => "\uE8A9",
        Terminal => "\uE756",
        Alerts => "\uEA8F",
        Agents => "\uEC7A",
        Teams => "\uE716",
        About => "\uE946",
        _ => "\uE9E9"
    };

    /// <summary>The glyphs on the window's rail beside the drawer (Settings' gear, Agent Workspaces' robot), which no category reuses.</summary>
    public static IReadOnlyList<string> RailGlyphs { get; } = ["\uE713", "\uE99A"];

    /// <summary>Steps to the sibling category <paramref name="delta"/> away in <see cref="Choices"/>, wrapping around.</summary>
    public static string Step(string? current, int delta)
    {
        var index = 0;
        var normalized = Normalize(current);
        for (var i = 0; i < Choices.Count; i++) if (Choices[i] == normalized) { index = i; break; }
        var next = ((index + delta) % Choices.Count + Choices.Count) % Choices.Count;
        return Choices[next];
    }
}
