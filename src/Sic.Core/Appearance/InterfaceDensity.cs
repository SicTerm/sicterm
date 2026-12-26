namespace Sic.Core.Appearance;

/// <summary>
/// How closely the sidebar's rows and the pane headers are set (Settings → Layout → Interface density). "compact" gives a session
/// one line, "comfortable", the default, a quieter second one, and "spacious" more room round both. Kept as a word, and normalized
/// on load. It replaced the switch Two-line sidebar rows, whose off is "compact" (<see cref="FromSwitch"/>).
/// </summary>
public static class InterfaceDensity
{
    public const string Compact = "compact", Comfortable = "comfortable", Spacious = "spacious";
    public static IReadOnlyList<string> Choices { get; } = [Compact, Comfortable, Spacious];

    public static string Normalize(string? density) => density?.Trim().ToLowerInvariant() is { } word && Choices.Contains(word) ? word : Comfortable;

    /// <summary>The density an earlier settings file's switch stands for.</summary>
    public static string FromSwitch(bool twoLines) => twoLines ? Comfortable : Compact;

    /// <summary>Whether a session's row has a second line for its details.</summary>
    public static bool TwoLines(string? density) => Normalize(density) != Compact;

    public static string Label(string? density) => Normalize(density) switch { Compact => "Compact", Spacious => "Spacious", _ => "Comfortable" };
}
