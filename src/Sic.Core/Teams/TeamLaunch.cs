using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>
/// The short rules an agent that may direct panes gets, as its MCP server's instructions (Claude Code and Codex hand those to
/// the model) and from <c>sic --skill</c>. The tool list itself says what can be done, so the rules say only how to behave.
/// </summary>
public static class TeamSkill
{
    public const string Text =
        "SicTerm team rules. You can start sub-agents in visible panes beside yours and work with them.\n" +
        "- Start one with spawn: a profile from Settings (ls lists them), a short role, and the task. Ask for a profile only by its id.\n" +
        "- To work with, review with or hand work to another coding agent (Claude Code, Codex, Antigravity, OpenCode, Hermes), always start it with spawn; never run that agent's own command in a shell.\n" +
        "- spawn and send return a turn id. Call wait with it; still_working is a normal answer, so call wait again.\n" +
        "- wait returns the sub-agent's reply when its turn ends. Read it, check it, and follow up with send if needed.\n" +
        "- blocked means the sub-agent waits on the user (a permission or a question). Only the user answers it, and SicTerm shows them the prompt. wait holds through it and returns the reply when the turn ends; if it answers blocked at its limit, call wait again with the same turn rather than ending your turn.\n" +
        "- taken_over means the user is working with the sub-agent directly. Leave it alone until the user hands it back.\n" +
        "- Write tasks like a message to a teammate: the goal, the files, what to return. State what you need; keep it short.\n" +
        "- Close a sub-agent with close when you no longer need it. Finished ones may stay open for the user to read.\n" +
        "- Never try to get around a permission prompt or a refusal from SicTerm.";
}

/// <summary>
/// The launch options that give a pane SicTerm's tools or report a sub-agent's turns, built here so they are tested and the same
/// everywhere. Nothing is written into an agent's own configuration: each is an option for that session alone.
/// </summary>
public static class TeamLaunch
{
    /// <summary>The MCP server's name in every agent.</summary>
    public const string ServerName = "sicterm";

    /// <summary>
    /// How long Codex lets one of SicTerm's tools run before giving up on it: longer than the longest <c>wait</c> (Codex's default
    /// is 60 s, which a wait for a working sub-agent would overrun).
    /// </summary>
    public const int CodexToolTimeoutSeconds = 600;

    /// <summary>The longest a single <c>wait</c> holds before answering still_working.</summary>
    public const int MaxWaitSeconds = 540;

    /// <summary>A <c>wait</c>'s hold when the caller names none: inside every agent's tool limit.</summary>
    public const int DefaultWaitSeconds = 50;

    /// <summary>
    /// Claude Code's <c>--mcp-config</c> value: the server, inline, so no file holds it. Claude Code passes its own environment
    /// to the server, the pane's variables included (seen December 15, 2026).
    /// </summary>
    public static string[] ClaudeMcpArguments(string cliPath) =>
        ["--mcp-config", new JsonObject
        {
            ["mcpServers"] = new JsonObject { [ServerName] = new JsonObject { ["type"] = "stdio", ["command"] = cliPath, ["args"] = new JsonArray("mcp") } }
        }.ToJsonString()];

    /// <summary>
    /// Codex's <c>-c</c> overrides for the server. Codex passes an MCP server only the variables named in <c>env_vars</c>
    /// (probed December 15, 2026: the pane's id did not arrive without it). No approval mode is given, so Codex asks the user
    /// before each call, as it does for any MCP tool: the lead's own prompt stays a second gate.
    /// </summary>
    public static string[] CodexMcpArguments(string cliPath) =>
    [
        "-c", $"mcp_servers.{ServerName}.command={TomlLiteral(cliPath)}",
        "-c", $"mcp_servers.{ServerName}.args=[\"mcp\"]",
        "-c", $"mcp_servers.{ServerName}.env_vars=[{string.Join(",", TeamVariables.ForMcp.Select(name => "\"" + name + "\""))}]",
        "-c", $"mcp_servers.{ServerName}.tool_timeout_sec={CodexToolTimeoutSeconds}"
    ];

    /// <summary>The variable OpenCode reads a config layer from, for one launch, beside the user's own config files.</summary>
    public const string OpenCodeConfigVariable = "OPENCODE_CONFIG_CONTENT";

    /// <summary>
    /// The config layer an OpenCode lead starts with, in <see cref="OpenCodeConfigVariable"/>: SicTerm's server as a local MCP
    /// server, given the pane's variables by OpenCode's <c>{env:NAME}</c> substitution (<c>$NAME</c> is not substituted), as
    /// Codex is given them by name. OpenCode 2.5.1 lists the layer beside ~/.config/opencode, which is never written (probed
    /// December 16, 2026). A layer the user already passes in the variable is kept, with the server added to it; one that is not
    /// a JSON object is replaced, since OpenCode would refuse it anyway.
    /// </summary>
    public static string OpenCodeConfigContent(string cliPath, string? existing = null)
    {
        JsonObject root;
        try { root = existing is { Length: > 0 } && JsonNode.Parse(existing) is JsonObject parsed ? parsed : new JsonObject(); }
        catch (System.Text.Json.JsonException) { root = new JsonObject(); }
        if (root["mcp"] is not JsonObject mcp) root["mcp"] = mcp = new JsonObject();
        if (mcp["servers"] is not JsonObject servers) mcp["servers"] = servers = new JsonObject();
        var environment = new JsonObject();
        foreach (var name in TeamVariables.ForMcp) environment[name] = "{env:" + name + "}";
        servers[ServerName] = new JsonObject { ["type"] = "local", ["command"] = new JsonArray(cliPath, "mcp"), ["environment"] = environment };
        return root.ToJsonString();
    }

    /// <summary>
    /// The settings file Claude Code is started with for a sub-agent: the status line's settings, if any, with a <c>Stop</c>
    /// hook that reports each turn's end to SicTerm. Hooks given with <c>--settings</c> run beside the user's own (probed
    /// December 15, 2026), so nothing of the user's is replaced; only one <c>--settings</c> is passed, so both go in it.
    /// </summary>
    public static string ClaudeChildSettings(string? statusLineSettingsJson, string hookCommand)
    {
        var settings = statusLineSettingsJson is { Length: > 0 } && JsonNode.Parse(statusLineSettingsJson) is JsonObject parsed ? parsed : new JsonObject();
        settings["hooks"] = new JsonObject
        {
            ["Stop"] = new JsonArray(new JsonObject
            {
                ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = hookCommand, ["timeout"] = 10 })
            })
        };
        return settings.ToJsonString();
    }

    /// <summary>
    /// The command a Claude Code sub-agent's Stop hook runs, <c>sic hook stop</c>, written as the status line's command is
    /// (<see cref="Limits.ClaudeStatusLine.Command"/>): forward slashes, and the short form of a path with a space, so Git Bash and
    /// PowerShell both take it unquoted.
    /// </summary>
    public static string HookCommand(string cliPath, Func<string, string>? shortPath = null) => Limits.ClaudeStatusLine.Command(cliPath, null, shortPath) + " hook stop";

    /// <summary>A TOML literal string; one holding a single quote becomes a basic string with escapes.</summary>
    private static string TomlLiteral(string text) => text.Contains('\'')
        ? "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
        : "'" + text + "'";
}
