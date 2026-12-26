namespace Sic.Core.Appearance;

/// <summary>
/// How large the window's own text is (Settings → Appearance → Interface text size): the bars, the panels, the tabs, the pane
/// headers and the dialogs, and not the terminals, whose font has a size of its own. Kept as a word, and normalized on load.
/// Windows' text size (Settings → Accessibility) applies on top of it.
/// </summary>
public static class InterfaceText
{
    public const string Small = "small", Default = "default", Large = "large", ExtraLarge = "extra-large";
    public static IReadOnlyList<string> Choices { get; } = [Small, Default, Large, ExtraLarge];

    public static string Normalize(string? size) => size?.Trim().ToLowerInvariant() is { } word && Choices.Contains(word) ? word : Default;

    public static int Percent(string? size) => Normalize(size) switch { Small => 90, Large => 115, ExtraLarge => 130, _ => 100 };

    public static string Label(string? size) => Normalize(size) switch
    {
        Small => "Small", Large => "Large", ExtraLarge => "Extra large", _ => "Default"
    } + " (" + Percent(size) + "%)";
}
