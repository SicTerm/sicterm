namespace Sic.Core.Shell;

/// <summary>
/// The sections of the live smoke that a dev-loop run may choose (<c>SicTerm.exe --terminal-smoke-test --smoke-section a,b</c>;
/// Publish-App.ps1 and Test-AppSmoke.ps1 <c>-SmokeSection</c>). Each one sets up what it needs in a fresh smoke window and puts
/// back what it changes, so any one of them, or any few, run alone as they run in the full suite. Without the option the full
/// suite runs, every section in its place and the restore check after it.
/// </summary>
public static class SmokeSections
{
    /// <summary>Every section, in the order the full suite runs them; a scoped run keeps this order whatever order it was given.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        "yolo", "exit", "light", "calm", "pane-switcher", "removed-sessions", "settings-info", "interface", "send-selection", "notices", "views", "setup-guide",
        "teams", "agy-standby", "rejoin"
    ];

    /// <summary>
    /// The sections a command line names, comma-separated, in <see cref="All"/>'s order, each once, whatever their case and the
    /// spaces around them. A name that is not a section, or none at all, is refused with the list of the valid ones.
    /// </summary>
    public static IReadOnlyList<string> Parse(string? text)
    {
        var named = (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (named.Length == 0) throw new ArgumentException("--smoke-section needs at least one section name. Valid sections: " + Valid + ".");
        var unknown = named.Where(name => !All.Contains(name, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (unknown.Count > 0)
            throw new ArgumentException($"Unknown smoke section{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown.Select(name => "'" + name + "'"))}. Valid sections: {Valid}.");
        return [.. All.Where(section => named.Contains(section, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>The section that runs <paramref name="section"/> as a part of its own, or null: teams makes the checks of agy-standby and rejoin too.</summary>
    public static string? PartOf(string section) => section is "agy-standby" or "rejoin" ? "teams" : null;

    /// <summary>What a scoped run starts for the sections chosen: each of them, but for a part of another that is chosen as well, so nothing runs twice.</summary>
    public static IReadOnlyList<string> ToStart(IReadOnlyList<string> chosen) => [.. chosen.Where(section => PartOf(section) is not { } whole || !chosen.Contains(whole, StringComparer.Ordinal))];

    /// <summary>The valid names, as the refusals list them.</summary>
    public static string Valid => string.Join(", ", All);
}
