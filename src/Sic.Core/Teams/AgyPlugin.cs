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
    Elsewhere
}

/// <summary>
/// SicTerm's plugin for Antigravity (agy), the one way an agy pane leads: agy takes no MCP server for one session, only from its
/// plugins and its own config, and its shell runs at Low integrity, which cannot open SicTerm's pipe. A plugin's MCP server runs
/// at Medium integrity, as the user, with the variables of the pane agy started in (probed December 16, 2026, agy 1.5.31), so
/// <c>sic mcp --plugin</c> reaches the pipe as the pane. The plugin is two files, written to a folder of SicTerm's and installed
/// with agy's own <c>agy plugin install</c>, only when the user asks in Settings; <c>agy plugin uninstall</c> removes it. Every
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

    /// <summary>Writes the plugin's files for <paramref name="sicPath"/> into <paramref name="folder"/>, replacing any there.</summary>
    public static void WriteBundle(string folder, string sicPath, string version)
    {
        Directory.CreateDirectory(folder);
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
    }

    /// <summary>The installed plugin's state for <paramref name="sicPath"/>, from the files agy keeps.</summary>
    public static AgyPluginState State(string userProfile, string sicPath)
    {
        var config = Path.Combine(InstalledFolder(userProfile), "mcp_config.json");
        try
        {
            if (!File.Exists(config)) return AgyPluginState.Absent;
            var command = JsonNode.Parse(File.ReadAllText(config))?["mcpServers"]?[Name]?["command"]?.GetValue<string>();
            return command is not null && string.Equals(Path.GetFullPath(command), Path.GetFullPath(sicPath), StringComparison.OrdinalIgnoreCase)
                ? AgyPluginState.Installed : AgyPluginState.Elsewhere;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return AgyPluginState.Elsewhere;
        }
    }

    /// <summary>A version agy reads: the app's own, without a pre-release or build part; 1.0.0 for none.</summary>
    private static string ManifestVersion(string version)
    {
        var core = version.Split('-', '+')[0];
        return core.Split('.').Length == 3 && core.Split('.').All(part => int.TryParse(part, out _)) ? core : "1.0.0";
    }
}
