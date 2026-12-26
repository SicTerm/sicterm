using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Teams;

namespace Sic.Core.Agents;

/// <summary>
/// How one launch of an agent is told to use its light theme (Settings → Terminal background), for that launch alone: nothing is
/// written to an agent's files. Recorded from Claude Code 2.1.357, Codex 0.180.0, Grok 2.0.25, OpenCode 2.6.3 and Antigravity
/// 1.6.3, December 23, 2026. Codex is told nothing: it asks the terminal for its background and goes by the answer.
/// </summary>
/// <param name="Setting">The key and value that go into the one <c>--settings</c> document SicTerm passes; null for an agent told another way.</param>
/// <param name="Variables">The variables set for the agent, over the ones it would inherit.</param>
public sealed record LightLaunch(KeyValuePair<string, string>? Setting, IReadOnlyDictionary<string, string> Variables)
{
    public const string GrokVariable = "GROK_THEME", GrokRemoteVariable = "LC_GROK_THEME", OpenCodeVariable = "OPENCODE_CLI_CONFIG_CONTENT";
    private const string OpenCodeTheme = "opencode", Unread = "its settings could not be read";
    /// <summary>The most characters of OpenCode's settings that are passed on: Windows takes no variable of 32,767.</summary>
    internal const int MostVariable = 32_000;
    /// <summary>The most bytes of Claude Code's .claude.json that are read, which grows with use to some megabytes.</summary>
    internal const int MostState = 8 * 1024 * 1024;
    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();

    /// <summary>
    /// The light launch of <paramref name="agent"/> in <paramref name="directory"/>, or null with <paramref name="reason"/> when its
    /// terminal stays dark: a light terminal around an agent in its dark theme is worse than a dark one. A theme saved in the agent
    /// gives way; arguments and variables the user has set for it do not. Settings that are too large or cannot be read for sure leave
    /// it dark too: nothing here keeps an agent from starting.
    /// </summary>
    /// <param name="variable">Reads a variable the agent will inherit.</param>
    /// <param name="reason">What keeps it dark, as a fact for the line under the setting.</param>
    /// <param name="profile">For a sub-agent, its profile's options: they count, and of the agent's own only those a sub-agent keeps.</param>
    /// <param name="userHome">The user's home where the agent runs, when that is not this process's own.</param>
    /// <remarks>It reads the files of the machine it runs on: for an agent of another host, it runs there (<see cref="HostLight"/>).</remarks>
    public static LightLaunch? For(AgentDefinition agent, string? directory, Func<string, string?> variable, out string? reason, string? userHome = null, IReadOnlyList<string>? profile = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(variable);
        // JsonNode can throw as late as a property is read, so all of it is in here (as OpenCodeEffort has it).
        try
        {
            if (profile is not null) agent = agent with { Arguments = [.. TeamLaunch.FollowerArguments(agent.ToolId, agent.Arguments, null, profile), .. profile] };
            if ((reason = InArguments(agent)) is not null) return null;
            return Told(agent, directory, variable, out reason, userHome ?? LocalHostRuntime.Instance.UserHome);
        }
        catch (Exception) { reason = Unread; return null; }
    }

    private static LightLaunch? Told(AgentDefinition agent, string? directory, Func<string, string?> variable, out string? reason, string userHome)
    {
        reason = null;
        switch (agent.ToolId)
        {
            case "claude":
                if (ClaudeTheme(agent.HistoryDirectory, directory, userHome) is { } theme) return new(new(SettingKey("claude"), theme), None);
                reason = "its custom theme has a dark base";
                return null;
            case "agy": return new(new(SettingKey("agy"), "light"), None);
            case "codex": return new(null, None);
            case "grok":
                foreach (var name in new[] { GrokVariable, GrokRemoteVariable })
                    if (variable(name) is { Length: > 0 } set && set.Trim().ToLowerInvariant() is not ("grokday" or "grok-day" or "light" or "day")) { reason = "the variable " + name + " sets a theme"; return null; }
                return new(null, OwnVariables("grok")!);
            case "opencode":
                if (OpenCodeSettings(variable(OpenCodeVariable)) is { } settings) return new(null, new Dictionary<string, string> { [OpenCodeVariable] = settings });
                reason = "the variable " + OpenCodeVariable + " sets a theme or cannot be read";
                return null;
            default:
                reason = "its light theme is not known";
                return null;
        }
    }

    /// <summary>The variable of SicTerm's own that tells a tool, with nothing of the user's in it; null for a tool told another way.</summary>
    internal static IReadOnlyDictionary<string, string>? OwnVariables(string tool) => tool switch
    {
        "grok" => new Dictionary<string, string> { [GrokVariable] = "grokday" },
        "opencode" => new Dictionary<string, string> { [OpenCodeVariable] = OpenCodeSettings(null)! },
        _ => null
    };

    /// <summary>What in the agent's own arguments keeps its terminal dark: it can be told on whichever host the agent runs. Null for nothing.</summary>
    public static string? InArguments(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent.ToolId is "claude" or "agy" && TeamLaunch.HasSettingsOption(agent.Arguments) ? "its arguments give --settings"
            : agent.ToolId == "codex" && SetsCodexTheme(agent.Arguments) ? "its arguments set a theme" : null;
    }

    /// <summary>The key of the tool's theme in its settings, for Claude Code and Antigravity.</summary>
    internal static string SettingKey(string tool) => tool == "agy" ? "colorScheme" : "theme";

    /// <summary>
    /// The options with the one <c>--settings</c> document a launch passes, <paramref name="settings"/> as it is but for the light theme added, or a
    /// document of its own where SicTerm passes none; and the light launch that comes of it, null where its theme could not be passed.
    /// </summary>
    /// <param name="write">Keeps a document in a file and gives the options that name it; null for no document, or one that could not be written.</param>
    public static (string[]? Arguments, LightLaunch? Light) Compose(LightLaunch? light, string? settings, Func<string?, string[]?> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (light?.Setting is not { } setting) return (write(settings), light);
        string document;
        try { document = Add(settings, setting.Key, setting.Value); }
        catch (Exception) { return (write(settings), null); }
        return write(document) is { } arguments ? (arguments, light) : (null, null);
    }

    internal static string Add(string? json, string key, string value)
    {
        var document = json is null ? [] : JsonNode.Parse(json)!.AsObject();
        document[key] = value;
        return document.ToJsonString();
    }

    /// <summary>
    /// Claude Code's light theme for the one saved: its -daltonized and -ansi variants keep their kind, and a custom theme on a
    /// light base is kept. Null for a custom theme on a dark base, or one whose base cannot be read.
    /// </summary>
    private static string? ClaudeTheme(string home, string? directory, string userHome)
    {
        // The last of the user's, the project's and the project's local settings that has one, as Claude Code ranks them.
        List<string> files = [Path.Combine(home, "settings.json")];
        if (!string.IsNullOrWhiteSpace(directory)) files.AddRange([Path.Combine(directory, ".claude", "settings.json"), Path.Combine(directory, ".claude", "settings.local.json")]);
        JsonNode? saved = null;
        foreach (var file in files) saved = Read(file)?["theme"] ?? saved;
        // Where versions before theme moved into settings.json kept it: read by later ones still, when no settings file has one.
        saved ??= Read(Path.Combine(IsDefault(home, userHome) ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(home))! : home, ".claude.json"), MostState)?["theme"];
        var theme = Text(saved) ?? "";
        const string Custom = "custom:";
        if (theme.StartsWith(Custom, StringComparison.Ordinal))
        {
            var slug = theme[Custom.Length..];
            // A plugin's theme (custom:plugin:slug) lies in the plugin, and a slug is a file name and nothing else.
            return slug.Length > 0 && slug.IndexOfAny([':', '/', '\\']) < 0 && Text(Read(Path.Combine(home, "themes", slug + ".json"))?["base"])?.StartsWith("light", StringComparison.Ordinal) == true ? theme : null;
        }
        return theme switch
        {
            "dark-daltonized" or "light-daltonized" => "light-daltonized",
            "dark-ansi" or "light-ansi" => "light-ansi",
            _ => "light"
        };
    }

    /// <summary>A settings file's object, comments and trailing commas allowed; null for one that is not there.</summary>
    /// <exception cref="Exception">It is too large, or cannot be read for sure: a property given twice is one of two things.</exception>
    private static JsonObject? Read(string file, int most = AgentFiles.MostText)
    {
        for (var again = true; ; again = false)
            try
            {
                return AgentFiles.WholeOrMissing(file, most) is not { } text ? null
                    : JsonNode.Parse(text, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false })!.AsObject();
            }
            // A Claude Code that runs may be writing it just now.
            catch (Exception exception) when (again && exception is IOException or JsonException) { Thread.Sleep(50); }
    }

    private static bool IsDefault(string home, string userHome) => string.Equals(Path.TrimEndingDirectorySeparator(home), Path.Combine(userHome, ".claude"), LocalPaths.Comparison);

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Whether the arguments set Codex's <c>tui.theme</c>: <c>-c tui.theme=…</c> or <c>--config</c>, in one word or two, or the whole <c>tui</c> table.</summary>
    private static bool SetsCodexTheme(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            var value = argument is "-c" or "--config" ? (i + 1 < arguments.Count ? arguments[++i] : "")
                : argument.StartsWith("--config=", StringComparison.Ordinal) ? argument["--config=".Length..]
                : argument.StartsWith("-c", StringComparison.Ordinal) ? argument[2..].TrimStart('=') : "";
            var key = value.Split('=')[0].Replace(" ", "").Replace("\"", "");
            if (key == "tui.theme" || key == "tui" && value.Contains("theme", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// OpenCode's settings for one launch, which it lays over its cli.json key by key: the user's own from the same variable with the
    /// light theme added. The theme is named too, since the mode alone leaves a theme with no light colors dark, and it is not "system", which goes by
    /// more colors than are answered for a pane started out of sight. Null when the
    /// user's set a theme that is not light, are too large, or cannot be read.
    /// </summary>
    private static string? OpenCodeSettings(string? own)
    {
        JsonObject settings = [];
        if (!string.IsNullOrWhiteSpace(own))
        {
            if (own.Length > MostVariable) return null;
            try { if (JsonNode.Parse(own, documentOptions: new() { AllowDuplicateProperties = false }) is not JsonObject read) return null; settings = read; }
            catch (JsonException) { return null; }
            if (settings["theme"] is JsonObject theme && Text(theme["mode"]) == "light" && Text(theme["name"]) is OpenCodeTheme) return own;
            if (settings.ContainsKey("theme")) return null;
        }
        settings["theme"] = new JsonObject { ["name"] = OpenCodeTheme, ["mode"] = "light" };
        return settings.ToJsonString() is { Length: <= MostVariable } merged ? merged : null;
    }
}
