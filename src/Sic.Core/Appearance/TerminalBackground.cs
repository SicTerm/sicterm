namespace Sic.Core.Appearance;

/// <summary>
/// The background of the terminals started from now on (Settings → Terminal background). "dark" is the default and what every
/// terminal had before the setting. A terminal keeps the one its process started with: an agent chooses its own colors for the
/// background it finds, and one recolored under it is left half unreadable. Kept as a word, as <see cref="ChromeStyle"/> is, and
/// normalized on load so an unknown word leaves the terminals dark.
/// </summary>
public static class TerminalBackground
{
    public const string Dark = "dark", Light = "light";
    public static IReadOnlyList<string> Choices { get; } = [Dark, Light];

    public static string Normalize(string? background) => IsLight(background) ? Light : Dark;

    public static bool IsLight(string? background) => string.Equals(background?.Trim(), Light, StringComparison.OrdinalIgnoreCase);

    public static string Label(string? background) => IsLight(background) ? "Light" : "Dark";
}
