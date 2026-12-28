using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>Whether SicTerm's Antigravity plugin is installed, and for which sic.exe.</summary>
public enum AgyPluginState
{
    /// <summary>Not installed.</summary>
    Absent,
    /// <summary>Installed, starting this SicTerm's sic.exe.</summary>
    Installed,
    /// <summary>Installed, but starting another sic.exe (another copy of SicTerm, or one since moved): installing again points it here.</summary>
    Elsewhere,
    /// <summary>
    /// Installed, starting this SicTerm's sic.exe, but its rules or its hook are missing or differ from this SicTerm's (an older plugin):
    /// it still leads, and installing again updates it.
    /// </summary>
    Outdated,
    /// <summary>
    /// Installed, starting this SicTerm's sic.exe, but turned off in Antigravity (<c>agy plugin disable sicterm</c>): Antigravity
    /// loads none of it, so a pane does not lead until <c>agy plugin enable sicterm</c> turns it back on.
    /// </summary>
    Disabled
}

/// <summary>Whether Antigravity loads an installed plugin, as its files say it.</summary>
public enum AgyPluginEnablement
{
    On,
    Off,
    /// <summary>A file that may turn it off cannot be read.</summary>
    Unknown
}

/// <summary>
/// SicTerm's plugin for Antigravity (agy), the one way an agy pane leads: agy takes no MCP server for one session, only from its
/// plugins and its own config, and its shell runs at Low integrity, which cannot open SicTerm's pipe. A plugin's MCP server runs
/// at Medium integrity, as the user, with the variables of the pane agy started in (probed December 16, 2026, agy 1.5.31), so
/// <c>sic mcp --plugin</c> reaches the pipe as the pane. The plugin is a few files, written to a folder of SicTerm's and installed
/// with agy's own <c>agy plugin install</c>, when the user asks in Settings, and by itself only to update an older SicTerm's (<see cref="Shell.UpgradeGate"/>); <c>agy plugin uninstall</c> removes it. Every
/// agy session loads it, so outside a pane SicTerm equipped, <c>--plugin</c> offers no tools (<see cref="TeamMcpServer"/>).
/// </summary>
public static class AgyPlugin
{
    /// <summary>The plugin's name, as agy lists it, and its MCP server's.</summary>
    public const string Name = "sicterm";

    /// <summary>Where agy keeps an installed plugin: <c>~/.gemini/config/plugins/sicterm</c>.</summary>
    public static string InstalledFolder(string userProfile) => Path.Combine(userProfile, ".gemini", "config", "plugins", Name);

    /// <summary>Where SicTerm writes the plugin before agy installs it: the data folder's <c>agy-plugin\sicterm</c>.</summary>
    public static string BundleFolder(string dataDirectory) => Path.Combine(dataDirectory, "agy-plugin", Name);

    /// <summary>The plugin's rules file, under its folder: agy adds a plugin's <c>rules</c> to every session's rules.</summary>
    public static string RulesPath(string folder) => Path.Combine(folder, "rules", "AGENTS.md");

    /// <summary>
    /// The plugin's rules. agy 1.5.31 lists an MCP server's instructions without reading them into the model's context (reported
    /// by an Antigravity lead, December 18, 2026), so a lead never saw SicTerm's team rules until it went looking; a plugin's rules
    /// are read into every session. Every agy session loads the plugin, so the rules apply only where the sicterm server offers
    /// tools (outside a directing SicTerm pane it offers none) and point at ls, whose answer is live and carries the whole team
    /// rules while Direct is on (<see cref="TeamSkill.LsRules"/>), rather than repeat them. A change here makes an installed
    /// plugin <see cref="AgyPluginState.Outdated"/> until it is installed again.
    /// </summary>
    public const string Rules =
        "# SicTerm panes\n\n" +
        "Only when the sicterm MCP server offers an ls tool in this session; otherwise ignore this file.\n\n" +
        "- Call sicterm's ls before starting any task that will change files. Direct can change at any time, and only a fresh ls tells you its current state.\n" +
        "- While ls returns direct: true, follow its posture: plan, delegate changes with spawn, and review what comes back. Make a change yourself only when it is smaller than its brief or the user asks.\n" +
        "- While Direct is on, ls also returns rules: SicTerm's team rules as the user's settings shape them now. Read them before your first spawn and follow the latest ls's rules.\n" +
        "- " + AgyStandby.Rule + "\n" +
        "- " + SpawnEffort.Rule + " " + SpawnModel.Rule + "\n";

    /// <summary>The plugin's hooks, under its folder: agy runs them beside the user's own, each by its name.</summary>
    public static string HooksPath(string folder) => Path.Combine(folder, "hooks.json");

    /// <summary>
    /// The plugin's one hook (<see cref="AgyStopHook"/>), at the end of each turn of every agy session: only a pane of SicTerm's starts sic, by its full
    /// path, as the MCP server is. agy hands the line to cmd as it stands, and cmd takes a program of the folder it runs in before any on PATH.
    /// </summary>
    internal static JsonObject Hooks(string sicPath) => new()
    {
        ["sicterm-standby"] = new JsonObject
        {
            ["Stop"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "if defined " + TeamVariables.Pane + " (\"" + sicPath + "\" hook " + AgyStopHook.Kind + ") else (echo {})", ["timeout"] = AgyStopHook.TimeoutSeconds })
        }
    };

    /// <summary>Writes the plugin's files for <paramref name="sicPath"/> into <paramref name="folder"/>, replacing any there.</summary>
    public static void WriteBundle(string folder, string sicPath, string version)
    {
        Directory.CreateDirectory(folder);
        var rules = RulesPath(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(rules)!);
        File.WriteAllText(rules, Rules);
        var options = new JsonSerializerOptions { WriteIndented = true };
        var manifest = new JsonObject
        {
            ["name"] = Name, ["version"] = ManifestVersion(version),
            ["description"] = "SicTerm's tools for an Antigravity pane in SicTerm that directs sub-agents: spawn, wait, send, read and close, and search of saved conversations. Nothing outside such a pane."
        };
        var servers = new JsonObject
        {
            ["mcpServers"] = new JsonObject { [Name] = new JsonObject { ["command"] = sicPath, ["args"] = new JsonArray("mcp", "--plugin") } }
        };
        File.WriteAllText(Path.Combine(folder, "plugin.json"), manifest.ToJsonString(options));
        File.WriteAllText(Path.Combine(folder, "mcp_config.json"), servers.ToJsonString(options));
        File.WriteAllText(HooksPath(folder), Hooks(sicPath).ToJsonString(options));
    }

    /// <summary>
    /// The installed plugin's state for <paramref name="sicPath"/>, from the files agy keeps: Disabled when it starts this sic.exe
    /// but agy has it turned off (<see cref="Enablement"/>); Outdated when it starts this sic.exe but its rules are missing or
    /// not <see cref="Rules"/> (line endings aside), or its hooks are missing or not <see cref="Hooks"/>.
    /// </summary>
    public static AgyPluginState State(string userProfile, string sicPath)
    {
        var folder = InstalledFolder(userProfile);
        var config = Path.Combine(folder, "mcp_config.json");
        try
        {
            if (!File.Exists(config)) return AgyPluginState.Absent;
            var command = JsonNode.Parse(File.ReadAllText(config))?["mcpServers"]?[Name]?["command"]?.GetValue<string>();
            if (command is null || !string.Equals(Path.GetFullPath(command), Path.GetFullPath(sicPath), StringComparison.OrdinalIgnoreCase)) return AgyPluginState.Elsewhere;
            if (Enablement(userProfile) == AgyPluginEnablement.Off) return AgyPluginState.Disabled;
            var rules = RulesPath(folder);
            return File.Exists(rules) && File.ReadAllText(rules).ReplaceLineEndings("\n") == Rules && JsonNode.DeepEquals(ReadJson(HooksPath(folder)), Hooks(command)) ? AgyPluginState.Installed : AgyPluginState.Outdated;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return AgyPluginState.Elsewhere;
        }
    }

    /// <summary>
    /// Whether agy has the installed plugin turned on or off (<c>agy plugin disable sicterm</c>): agy's own config,
    /// <c>~/.gemini/config/config.json</c>, decides when it sets <c>plugins.sicterm.enabled</c> to a boolean; without one there,
    /// the plugin's own <c>plugin.json</c> with <c>"disabled": true</c> does. A file that is not there says nothing. One that is there but cannot be read, or
    /// says it in a way not known here, may have it turned off: unless the other settles it, that is <see cref="AgyPluginEnablement.Unknown"/>, which
    /// <see cref="State"/> takes for on, and an update nobody asked for (<see cref="Shell.UpgradeGate"/>) does not.
    /// </summary>
    public static AgyPluginEnablement Enablement(string userProfile)
    {
        var byConfig = Switch(Path.Combine(userProfile, ".gemini", "config", "config.json"), ["plugins", Name], "enabled", on: true);
        if (byConfig is AgyPluginEnablement.On or AgyPluginEnablement.Off) return byConfig.Value;
        var byManifest = Switch(Path.Combine(InstalledFolder(userProfile), "plugin.json"), [], "disabled", on: false);
        return byManifest == AgyPluginEnablement.Off ? AgyPluginEnablement.Off
            : byConfig is AgyPluginEnablement.Unknown || byManifest is AgyPluginEnablement.Unknown ? AgyPluginEnablement.Unknown : AgyPluginEnablement.On;
    }

    /// <summary>What the boolean <paramref name="key"/>, inside <paramref name="path"/> of a JSON file, says, <paramref name="on"/> being its value for on; null when the file or the key is not there.</summary>
    private static AgyPluginEnablement? Switch(string file, string[] path, string key, bool on)
    {
        try
        {
            // Opened without asking whether it is there, which is "no" for a file that may not be looked at too.
            var node = JsonNode.Parse(File.ReadAllText(file));
            foreach (var step in path)
            {
                if (node is not JsonObject inner) return AgyPluginEnablement.Unknown;
                if (inner[step] is not { } next) return null;
                node = next;
            }
            if (node is not JsonObject last) return AgyPluginEnablement.Unknown;
            return last[key]?.GetValueKind() switch
            {
                null => null,
                JsonValueKind.True => on ? AgyPluginEnablement.On : AgyPluginEnablement.Off,
                JsonValueKind.False => on ? AgyPluginEnablement.Off : AgyPluginEnablement.On,
                _ => AgyPluginEnablement.Unknown
            };
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException) { return AgyPluginEnablement.Unknown; }
    }

    /// <summary>A JSON file's contents; null when it is missing, cannot be read or is not JSON.</summary>
    private static JsonNode? ReadJson(string path)
    {
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// Whether <c>agy plugin install</c> or <c>uninstall</c> failed because the installed plugin's folder is held open: a running
    /// agy session (an Antigravity pane, or agy started elsewhere) keeps it, and agy cannot move it aside or delete it. Seen
    /// December 16, 2026 with agy 1.5.31: "moving the installed plugin … aside: rename … The process cannot access the file
    /// because it is being used by another process." Windows' sharing-violation words decide, and so does agy's own "moving
    /// the installed plugin … aside", which is still English where Windows' message is not; colors are left out first.
    /// </summary>
    public static bool FailedInUse(string output)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(output, @"\x1b\[[0-9;?]*[A-Za-z]", "");
        return text.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || text.Contains("moving the installed plugin", StringComparison.OrdinalIgnoreCase) && text.Contains("aside", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The notice for an install or removal an open agy session kept from taking (<see cref="FailedInUse"/>).</summary>
    public static string InUseMessage(bool installing) => installing
        ? "Antigravity plugin not installed: an open Antigravity session holds the installed plugin's folder. Install works once every Antigravity pane, and any other agy session, is closed; the panes can be reopened after."
        : "Antigravity plugin not removed: an open Antigravity session holds the installed plugin's folder. Remove works once every Antigravity pane, and any other agy session, is closed; the panes can be reopened after.";

    /// <summary>A version agy reads: the app's own, without a pre-release or build part; 1.0.0 for none.</summary>
    private static string ManifestVersion(string version)
    {
        var core = version.Split('-', '+')[0];
        return core.Split('.').Length == 3 && core.Split('.').All(part => int.TryParse(part, out _)) ? core : "1.0.0";
    }
}
