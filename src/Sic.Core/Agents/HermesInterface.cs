namespace Sic.Core.Agents;

/// <summary>
/// Settings → Agents → Hermes → Interface: which of Hermes's two interfaces a pane starts. <see cref="Tui"/>, the default,
/// adds <c>--tui</c> and <see cref="Classic"/> <c>--cli</c>, to new and resumed sessions alike; <see cref="Config"/> passes no
/// flag, so Hermes's own <c>display.interface</c> decides. The TUI draws the pet as a picture; <c>/pet</c> runs in the classic CLI
/// (Open classic CLI for /pet on the card opens one there without changing the choice). Hermes ranks <c>--cli</c> over <c>--tui</c> over its
/// config (<c>_wants_tui_early</c> in hermes_cli/main.py, Hermes 0.23.5). Both interfaces start where <c>--in</c> points and
/// record that folder, so a pane finds its session either way (<see cref="Sessions.HermesHistoryReader.FindCreated"/>).
/// </summary>
public static class HermesInterface
{
    public const string Config = "config";
    public const string Tui = "tui";
    public const string Classic = "classic";

    /// <summary>The choices in the order Settings lists them.</summary>
    public static IReadOnlyList<string> Choices { get; } = [Tui, Classic, Config];

    /// <summary>A saved choice, or <see cref="Tui"/>, the default, for one that is missing or unknown.</summary>
    public static string Normalize(string? choice) =>
        Choices.FirstOrDefault(known => string.Equals(known, choice?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Tui;

    public static string Label(string choice) => Normalize(choice) switch
    {
        Tui => "TUI",
        Classic => "Classic CLI",
        _ => "Hermes's setting"
    };

    /// <summary>The Hermes card's caption: where the pet is drawn, and where its commands run.</summary>
    public const string PetCaption = "The TUI draws the pet, as a picture with Pet images on. The /pet commands (hatch, list, scale, toggle, off) run in the classic CLI.";

    /// <summary>The flag a pane passes for the choice, or null for <see cref="Config"/>.</summary>
    public static string? Flag(string? choice) => Normalize(choice) switch
    {
        Tui => "--tui",
        Classic => "--cli",
        _ => null
    };

    /// <summary>
    /// What a Hermes pane will draw its pet with, for the Hermes card's pet line: the interface the pane opens (the choice, else
    /// config.yaml's <c>display.interface</c>, classic unless it says <c>tui</c>) and config.yaml's <c>display.pet</c>.
    /// </summary>
    public static PetSetup ReadPetSetup(string hermesHome, string? choice)
    {
        var config = ReadDisplay(hermesHome);
        var tui = Normalize(choice) switch
        {
            Tui => true,
            Classic => false,
            _ => string.Equals(config.GetValueOrDefault("interface"), "tui", StringComparison.OrdinalIgnoreCase)
        };
        var enabled = config.GetValueOrDefault("pet.enabled") is { } on && on.ToLowerInvariant() is "true" or "yes" or "on" or "1";
        var mode = config.GetValueOrDefault("pet.render_mode") is { Length: > 0 } configured ? configured.ToLowerInvariant() : "auto";
        return new(tui, enabled, mode);
    }

    /// <summary>
    /// The Hermes card's line on its pet: what a new Hermes pane will show, from the first of these that stands in the way of a
    /// picture (Hermes's pet off, the classic chat, a render mode other than kitty, Pet images off, Windows' own console host),
    /// or that it shows one.
    /// </summary>
    public static string PetLine(PetSetup setup, bool petImages, bool packagedHost)
    {
        if (!setup.PetEnabled) return "Hermes's pet is off in its config.yaml (display.pet.enabled).";
        if (!setup.Tui) return "The classic CLI draws the pet in blocks; the TUI draws it as a picture.";
        if (setup.RenderMode != "kitty") return "Hermes's render_mode is " + setup.RenderMode + ", so the pet is drawn in blocks; kitty draws it as a picture.";
        if (!petImages) return "Pet images is off, so the pet's space stays blank.";
        if (!packagedHost) return "Windows' own console host is in use (Settings → About), so the pet's space stays blank.";
        return "Hermes draws its pet as a picture.";
    }

    /// <summary>
    /// The values under config.yaml's <c>display:</c> block that the pet line needs, as <c>interface</c>, <c>pet.enabled</c> and
    /// <c>pet.render_mode</c>: the block at the left margin, its keys at the first indent under it, and <c>pet:</c>'s keys at the
    /// next. Quotes and a trailing comment are dropped. A plain reading of those keys, as the model block is read
    /// (<see cref="Limits.AgentContext.ModelConfig"/>), not a YAML parser; missing keys are absent, as is every key when the file
    /// cannot be read.
    /// </summary>
    internal static Dictionary<string, string> ReadDisplay(string hermesHome)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] lines;
        try { lines = File.ReadAllLines(Path.Combine(hermesHome, "config.yaml")); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { return values; }
        var inDisplay = false;
        var inPet = false;
        int? keyIndent = null, petIndent = null;
        foreach (var raw in lines)
        {
            if (raw.Trim().Length == 0 || raw.TrimStart().StartsWith('#')) continue;
            var indent = raw.Length - raw.TrimStart().Length;
            if (indent == 0)
            {
                inDisplay = raw.TrimEnd() == "display:";
                inPet = false;
                continue;
            }
            if (!inDisplay) continue;
            keyIndent ??= indent;
            var line = raw.Trim();
            if (indent == keyIndent)
            {
                inPet = line == "pet:" || line.StartsWith("pet: #", StringComparison.Ordinal);
                petIndent = null;
                if (Value(line, "interface") is { } chosen) values.TryAdd("interface", chosen);
                continue;
            }
            if (!inPet || indent < keyIndent) continue;
            petIndent ??= indent;
            if (indent != petIndent) continue;
            if (Value(line, "enabled") is { } enabled) values.TryAdd("pet.enabled", enabled);
            if (Value(line, "render_mode") is { } mode) values.TryAdd("pet.render_mode", mode);
        }
        return values;

        static string? Value(string line, string key)
        {
            if (!line.StartsWith(key + ":", StringComparison.Ordinal)) return null;
            var value = line[(key.Length + 1)..];
            var comment = value.IndexOf(" #", StringComparison.Ordinal);
            if (comment >= 0) value = value[..comment];
            value = value.Trim().Trim('"', '\'').Trim();
            return value.Length > 0 ? value : null;
        }
    }
}

/// <summary>What <see cref="HermesInterface.ReadPetSetup"/> found: the interface a pane opens and config.yaml's pet settings.</summary>
public sealed record PetSetup(bool Tui, bool PetEnabled, string RenderMode)
{
    /// <summary>Whether Hermes sends its pet as a kitty image: the TUI with <c>render_mode: kitty</c>.</summary>
    public bool SendsImage => Tui && PetEnabled && RenderMode == "kitty";
}
