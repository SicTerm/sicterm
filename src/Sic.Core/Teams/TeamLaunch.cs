using System.Text;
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
        "- Stay free for the user while sub-agents work. If your harness can run a lightweight background watcher or subagent with MCP access (Antigravity can), call wait there instead of in your main turn, so you answer the user at once and wake as each sub-agent finishes.\n" +
        "- Otherwise call wait in short slices (about 30 s, the default). If the user writes while sub-agents run, answer the user first, then check ls and resume wait.\n" +
        "- taken_over means the user is working with the sub-agent directly. Leave it alone until the user hands it back.\n" +
        "- Write tasks like a message to a teammate: the goal, the files, what to return. State what you need; keep it short.\n" +
        "- Close a sub-agent with close when you no longer need it. Finished ones may stay open for the user to read.\n" +
        "- Never try to get around a permission prompt or a refusal from SicTerm.";

    /// <summary>The longest custom instructions passed on to an agent, in characters.</summary>
    public const int MaxCustom = 4000;

    /// <summary>
    /// The rules as Settings → SicTeams shapes them: <see cref="Text"/>, the protocol, always first and unchanged; then how the lead
    /// works with the user (what it says before spawning, the user's name, its voice), then the user's own instructions. Null is
    /// <see cref="Text"/> alone, the rules a lead gets when SicTerm cannot be asked for its settings.
    /// </summary>
    public static string Build(TeamVoice? voice)
    {
        if (voice is null) return Text;
        var rules = new StringBuilder(Text).Append("\n\nWorking with the user:");
        void Line(string line) => rules.Append("\n- ").Append(line);
        var name = voice.Name;
        var who = name ?? "the user";
        Line(voice.Narration switch
        {
            TeamNarration.AlwaysAsk => "Before each spawn, tell the user what you plan to delegate and which profile would start, and ask; call spawn only once the user agrees. Before a send or a close, say in a line what it does.",
            TeamNarration.NarrateAndGo => "Before each spawn, send or close, say in one line what is being delegated and which profile it goes to, then go ahead without waiting for an answer.",
            _ => "Before each spawn, send or close, tell the user in a line what is being delegated and which profile it goes to, then go ahead. When the work leaves an open question only the user can settle (scope, a choice between approaches, anything destructive), ask first and wait for the answer."
        });
        if (voice.Style != TeamStyle.Minimal)
        {
            if (name is not null) Line("The user's name is " + name + ". Address " + name + " by name, naturally, when speaking to them directly.");
            else Line("The user has not given a name. Once, early on, ask " + (voice.Style == TeamStyle.Human ? "warmly " : "") + "what they would like to be called, and mention that it can be saved in Settings → SicTeams (Your name).");
        }
        switch (voice.Style)
        {
            case TeamStyle.Human:
                Line("Talk like a teammate: plain, warm and natural. Say whose findings are whose (\"the Reviewer found…\"). Keep what you hand to sub-agents (spawn, send) apart from what you say to " + who + " directly.");
                break;
            case TeamStyle.Concise:
                Line("Keep updates to " + who + " brief and factual: a status line or a few bullets, each finding with the sub-agent it came from.");
                break;
        }
        if (Custom(voice.CustomLeadInstructions) is { } custom) rules.Append("\n\nFrom the user, in Settings → SicTeams:\n").Append(custom);
        return rules.ToString();
    }

    /// <summary>The user's own instructions, cleaned and cut at <see cref="MaxCustom"/>; null when there are none.</summary>
    internal static string? Custom(string? text) => TeamText.Clean(text, MaxCustom).Trim() is { Length: > 0 } clean ? clean : null;
}

/// <summary>What a lead does before it starts, follows up with or closes a sub-agent (Settings → SicTeams → Before spawning).</summary>
public static class TeamNarration
{
    public const string AskOnQuestions = "ask_on_questions", AlwaysAsk = "always_ask", NarrateAndGo = "narrate_and_go";
    public static IReadOnlyList<string> Choices { get; } = [AskOnQuestions, AlwaysAsk, NarrateAndGo];
    public static string Normalize(string? word) => word?.Trim().ToLowerInvariant() is { } known && Choices.Contains(known) ? known : AskOnQuestions;
    public static string Label(string word) => Normalize(word) switch { AlwaysAsk => "Always ask before spawning", NarrateAndGo => "Narrate and go", _ => "Narrate, ask on questions" };
}

/// <summary>How a team talks (Settings → SicTeams → Communication style): as human teammates, concisely, or the protocol alone.</summary>
public static class TeamStyle
{
    public const string Human = "human", Concise = "concise", Minimal = "minimal";
    public static IReadOnlyList<string> Choices { get; } = [Human, Concise, Minimal];
    public static string Normalize(string? word) => word?.Trim().ToLowerInvariant() is { } known && Choices.Contains(known) ? known : Human;
    public static string Label(string word) => Normalize(word) switch { Concise => "Concise", Minimal => "Minimal (protocol only)", _ => "Human teammates" };
}

/// <summary>
/// Settings → SicTeams' voice: the user's name, what a lead says before spawning, the team's style, whether a sub-agent opens with
/// a line of acknowledgment, and the user's own instructions for leads and for sub-agents. Read by <see cref="TeamSkill.Build"/>
/// for a lead's rules and by <see cref="TaskFiles.Write"/> for a sub-agent's brief.
/// </summary>
public sealed record TeamVoice(string? UserName = null, string Narration = TeamNarration.AskOnQuestions, string Style = TeamStyle.Human, bool SubAgentGreeting = true,
    string? CustomLeadInstructions = null, string? CustomTeammateInstructions = null)
{
    /// <summary>The longest name passed on, in characters.</summary>
    public const int MaxName = 60;

    public static TeamVoice Default { get; } = new();

    /// <summary>The user's name on one line, or null when none is given.</summary>
    public string? Name => TeamText.OneLine(UserName, MaxName) is { Length: > 0 } name ? name : null;

    /// <summary>The voice the preferences describe, each word normalized.</summary>
    public static TeamVoice From(State.AppPreferences preferences) => new(preferences.TeamUserName, TeamNarration.Normalize(preferences.TeamLeadNarration),
        TeamStyle.Normalize(preferences.TeamStyle), preferences.TeamSubAgentGreeting, preferences.TeamLeadCustomRules, preferences.TeamChildCustomRules);
}

/// <summary>Settings → SicTeams' preferences made sound on load: known words, a name on one line, no blank instructions, limits in range.</summary>
public static class TeamSettings
{
    public static void Normalize(State.AppPreferences preferences)
    {
        preferences.TeamLeadNarration = TeamNarration.Normalize(preferences.TeamLeadNarration);
        preferences.TeamStyle = TeamStyle.Normalize(preferences.TeamStyle);
        preferences.TeamUserName = TeamText.OneLine(preferences.TeamUserName, TeamVoice.MaxName) is { Length: > 0 } name ? name : null;
        preferences.TeamLeadCustomRules = Instructions(preferences.TeamLeadCustomRules);
        preferences.TeamChildCustomRules = Instructions(preferences.TeamChildCustomRules);
        preferences.TeamRunningLimit = TeamLimits.ClampRunning(preferences.TeamRunningLimit);
        preferences.TeamHourlyLimit = TeamLimits.ClampHourly(preferences.TeamHourlyLimit);
    }

    /// <summary>Instructions as typed, cut at <see cref="TeamSkill.MaxCustom"/>; null when blank.</summary>
    public static string? Instructions(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Length > TeamSkill.MaxCustom ? text[..TeamSkill.MaxCustom] : text;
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

    /// <summary>
    /// The longest a single <c>wait</c> holds before answering still_working: well inside the three minutes some agents give an MCP
    /// call before giving up on it (Antigravity), so a wait answers rather than being abandoned.
    /// </summary>
    public const int MaxWaitSeconds = 120;

    /// <summary>
    /// A <c>wait</c>'s hold when the caller names none: inside every agent's tool limit, and short, so a lead blocked on it hears a
    /// message the user sends meanwhile within half a minute.
    /// </summary>
    public const int DefaultWaitSeconds = 30;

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
