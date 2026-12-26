using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>
/// What an OpenCode start says in the launch's own config layer, <see cref="TeamLaunch.OpenCodeConfigVariable"/>, as its window takes no option for it: the model, and for
/// a sub-agent SicTerm's plugin that sends the first prompt (<c>Assets\opencode-start</c>).
/// </summary>
public static class OpenCodeStart
{
    /// <summary>The plugin's folder under SicTerm's own.</summary>
    public const string PluginFolder = "Assets\\opencode-start";

    /// <summary>
    /// <paramref name="layer"/> with the model <paramref name="arguments"/> name, which is taken out of them: no OpenCode 2 has <c>--model</c> for its window (looked at from
    /// 2.0.0 to 2.6.7), and one started with it ends at once. It is named twice, as OpenCode goes by the agent's own model before the general one, and the layer ranks above
    /// the user's files. Both stay as they are when there is no model, when it is not provider/model, or when the layer cannot be read: OpenCode then says what is wrong.
    /// </summary>
    public static string? WithModel(List<string> arguments, string? layer)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (SpawnEffort.PinOf("opencode", arguments) is not { } pin || !IsReference(pin) || Read(layer) is not { } root) return layer;
        var agent = TeamProfile.OptionValue([.. arguments], "--agent") ?? Text(root["defaultAgent"]) ?? Text(root["default_agent"]) ?? "build";
        var model = SpawnEffort.TakeModel("opencode", arguments);
        if (root["agents"] is not JsonObject agents) root["agents"] = agents = new JsonObject();
        if (agents[agent] is not JsonObject own) agents[agent] = own = new JsonObject();
        root["model"] = model;
        own["model"] = model;
        return root.ToJsonString();
    }

    /// <summary>
    /// <paramref name="layer"/> with the plugin that sends a sub-agent's first prompt. The prompt is in the plugin's options alone: OpenCode's window sends one it is started with
    /// as soon as it has some model, which may be another than the one that is meant, and nothing would stop it where the plugin did not load. The plugin leaves its word in
    /// <paramref name="word"/> (<see cref="HeldAsync"/>).
    /// </summary>
    /// <param name="session">The session the launch begins: the plugin looks at the first prompt of that one alone.</param>
    /// <param name="model">The model SicTerm names for this start; null to go by OpenCode's own configuration.</param>
    /// <param name="word">The file the plugin says in what came of the prompt; not there yet.</param>
    /// <exception cref="ArgumentException">The plugin cannot be given, so there is no start: which model the prompt would go to is not certain.</exception>
    public static string WithFirstPrompt(string? layer, string folder, string session, string? model, string prompt, string word)
    {
        if (PluginFiles.Any(name => !File.Exists(Path.Combine(folder, name)))) throw new ArgumentException("The files of SicTerm's plugin for OpenCode are missing" + NotCertain);
        if (!Agents.OpenCodeSessionIds.IsValid(session)) throw new ArgumentException("An OpenCode sub-agent's first prompt needs the session it begins" + NotCertain);
        if (model is not null && !IsReference(model)) throw new ArgumentException("OpenCode's models are named provider/model, and " + TeamText.OneLine(model, 80) + " is not" + NotCertain);
        if (Read(layer) is not { } root || (root["plugins"] ??= new JsonArray()) is not JsonArray plugins) throw new ArgumentException("The configuration in OPENCODE_CONFIG_CONTENT could not be read" + NotCertain);
        OpenCodeWake.TakeOut(plugins);
        var options = new JsonObject { [OpenCodeWake.Mark] = "start", ["session"] = session, ["prompt"] = prompt, ["word"] = Path.GetFullPath(word) };
        if (model is not null && model.Split('#', 2) is var parts && parts[0].IndexOf('/') is var slash)
        {
            options["model"] = new JsonObject { ["providerID"] = parts[0][..slash], ["id"] = parts[0][(slash + 1)..] };
            if (parts.Length > 1) options["model"]!["variant"] = parts[1];
        }
        plugins.Add(new JsonObject { ["package"] = Path.GetFullPath(folder), ["options"] = options });
        return root.ToJsonString();
    }

    /// <summary>The plugin's files, every one of which it needs.</summary>
    private static readonly string[] PluginFiles = ["package.json", "server.js", "start.js", "tui.js"];

    private const string NotCertain = ", so which model the first prompt would go to is not certain. No sub-agent was started.";

    /// <summary>The name of the file in a sub-agent's brief folder that the plugin leaves its word in.</summary>
    public static string WordName(string nonce) => "opencode-start-" + nonce + ".json";

    /// <summary>How long the plugin may take to send the first prompt or say why not: OpenCode's own start, and the time a provider has to name its models.</summary>
    public static readonly TimeSpan SaysWithin = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Waits for the plugin's word on the first prompt. Null once the prompt is sent, and otherwise why it was not, as a whole sentence. When it gives up it leaves the word itself, which
    /// the plugin looks for last of all: from then on the prompt is not sent.
    /// </summary>
    /// <param name="running">Whether OpenCode still runs.</param>
    /// <exception cref="OperationCanceledException">Given up by <paramref name="stop"/>.</exception>
    public static async Task<string?> HeldAsync(string word, Func<bool> running, CancellationToken stop, TimeSpan? within = null)
    {
        ArgumentNullException.ThrowIfNull(running);
        var since = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (Said(word) is { } said) return said.Sent ? null : Sentence(said.Held, said.About);
            var runs = running();
            if (!runs || stop.IsCancellationRequested || since.Elapsed >= (within ?? SaysWithin))
            {
                // The plugin's own word may be there already and not whole yet: what it says counts, and not the time.
                for (var looks = 0; looks < 20 && !GiveUp(word) && Directory.Exists(Path.GetDirectoryName(word)); looks++)
                {
                    if (Said(word) is { } last) return last.Sent ? null : Sentence(last.Held, last.About);
                    await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                }
                stop.ThrowIfCancellationRequested();
                return Sentence(runs ? "late" : "ended", null);
            }
            try { await Task.Delay(100, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>What the word says; null while there is none, or none that is whole.</summary>
    private static (bool Sent, string? Held, string? About)? Said(string word)
    {
        try
        {
            if (!File.Exists(word) || JsonNode.Parse(File.ReadAllText(word)) is not JsonObject said) return null;
            return (said["sent"] is JsonValue sent && sent.TryGetValue<bool>(out var yes) && yes, Text(said["held"]), Text(said["about"]));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Leaves SicTerm's own word; false when there is one.</summary>
    private static bool GiveUp(string word)
    {
        try
        {
            using var file = new FileStream(word, FileMode.CreateNew, FileAccess.Write);
            file.Write("{\"held\":\"late\"}"u8);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string Sentence(string? held, string? about) => "The sub-agent's first prompt was not sent: " + held switch
    {
        "missing" when about is not null => "OpenCode does not have the model it is set to, " + TeamText.OneLine(about, 120),
        "config" when about is not null => "OpenCode could not read " + TeamText.OneLine(about, 260) + ", so which model it is set to is not certain",
        "value" when about is not null => "the model named in " + TeamText.OneLine(about, 260) + " is not one OpenCode can read, so which one it goes by is not certain",
        "recent" => "the model last picked in OpenCode could not be read, so which one it goes by is not certain",
        "agent" => "OpenCode did not name the agent it starts with, so which model it is set to is not certain",
        "none" => "OpenCode has no model",
        "calls" => "this version of OpenCode lacks what SicTerm needs to make sure of the model",
        "ended" => "OpenCode ended first",
        "late" => "SicTerm's plugin in OpenCode did not answer in time, so which model it would have gone to is not certain",
        _ => "OpenCode did not say which model it would go to"
    } + ". No sub-agent was started.";

    /// <summary>Whether <paramref name="model"/> is provider/model, a <c>#variant</c> after it or not: what OpenCode can look up.</summary>
    public static bool IsReference(string model) => model.Split('#', 2)[0] is var name && name.IndexOf('/') is > 0 and var slash && slash < name.Length - 1;

    private static JsonObject? Read(string? layer) => TeamLaunch.OpenCodeConfig(string.IsNullOrWhiteSpace(layer) ? "{}" : layer);

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;
}
