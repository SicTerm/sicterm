using System.Text.Json.Nodes;
using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>
/// The model and effort chosen for one child, resolved once, model first: a profile's pinned model, else spawn's model, else the
/// model in Settings → Agents, else the agent's default. That one model is what the launch, the budget, consent's preview, the
/// spawn result and Team Comms all name. Only the report goes to the lead, never arbitrary option values or config.
/// </summary>
public sealed class SpawnEffort
{
    public static readonly IReadOnlyList<string> Levels = ["low", "medium", "high", "xhigh", "max"];
    public const string Rule = "spawn accepts optional effort (low, medium, high, xhigh or max) and reports what was applied or only requested.";
    internal const string ClaudeVariable = "CLAUDE_CODE_EFFORT_LEVEL";
    private const string OpusHigh = "claude-opus-5-5-high";
    private const string Opus = "claude-opus-5-5";

    private readonly string _tool;
    private readonly string? _requested;
    private readonly string? _level;
    private readonly string _status;
    private readonly string? _note;
    private readonly bool _opus;
    private readonly OpenCodeEffort? _openCode;
    /// <summary>The model spawn asked for, as asked; null when it named none.</summary>
    private readonly string? _requestedModel;
    /// <summary>The <c>--model</c> the launch gives in place of every model option; null to leave the model options as they are.</summary>
    private readonly string? _modelArgument;
    private readonly string? _modelNote;
    /// <summary>The same launch without spawn's model, for consent: a model asked for grants no permission, as effort grants none.</summary>
    private readonly SpawnEffort? _withoutModel;

    public string? Model { get; }
    public string? LaunchModel { get; }
    /// <summary>The model spawn asked for; null when it named none.</summary>
    public string? RequestedModel => _requestedModel;
    /// <summary>The effort spawn asked for; null when it named none.</summary>
    public string? RequestedEffort => _requested;
    /// <summary>The level the launch gives for the effort asked for, which may be a lower one; null when none was asked for, or the model takes none.</summary>
    internal string? GivenEffort => _requested is null ? null : _level;
    /// <summary>
    /// The launch model without OpenCode's effort variant (<c>provider/model#high</c> is <c>provider/model</c>), and without
    /// spawn's own model: what consent compares, since neither effort nor a model asked for grants a permission. A different model
    /// from Settings or the profile, Antigravity's Opus for its high variant included, is still a different launch.
    /// </summary>
    public string? ConsentModel => _withoutModel is not null ? _withoutModel.ConsentModel : LaunchBase;
    private string? LaunchBase => _openCode is not null && LaunchModel is { } launch ? launch.Split('#', 2)[0] : LaunchModel;
    /// <summary>
    /// The model a plan's budget is checked for: the one the child is launched with, spawn's model or an explicit --model in
    /// Settings → Agents included (<see cref="Model"/> shows only the profile's or spawn's), else the profile's; null when none
    /// names one.
    /// </summary>
    public string? BudgetModel => LaunchBase ?? Model;
    public string Display => Label ?? _level ?? "Agent default";
    public string? Label => _requested is null ? null : _status switch
    {
        "unavailable" => $"{_requested} unavailable",
        "requested" => _level == _requested ? $"{_level} requested" : $"{_requested} → {_level} requested",
        "substituted" => $"{_requested} → {_level}",
        _ => _level ?? "default"
    };

    public JsonObject Report() => new()
    {
        ["requested"] = _requested, ["applied"] = _status == "requested" ? null : _level ?? "default",
        ["status"] = _status, ["note"] = _note
    };

    /// <summary>spawn's model as asked and as launched, with a note when they differ or Settings' model was replaced; null when none was asked for.</summary>
    public JsonObject? ModelReport() => _requestedModel is null ? null : new()
    {
        ["requested"] = _requestedModel, ["applied"] = Model, ["note"] = _modelNote
    };

    /// <summary>What Team Comms shows of the model: spawn's model as launched, only when one was asked for.</summary>
    public string? ModelLabel => _requestedModel is null ? null : Model;

    public static string? Read(JsonObject parameters)
    {
        if (parameters["effort"] is null) return null;
        if (parameters["effort"] is JsonValue value && value.TryGetValue<string>(out var level) && Levels.Contains(level)) return level;
        throw new TeamRefusal(TeamRefusal.BadRequest, "effort must be low, medium, high, xhigh or max.");
    }

    // Preview for consent and resolve again against the approved profile before launch.
    public static SpawnEffort Resolve(AgentDefinition agent, TeamProfile profile, string? requested, string? model = null, IEnumerable<TeamProfile>? profiles = null) =>
        Resolve(agent, profile, requested, Environment.GetEnvironmentVariable, model, profiles);

    /// <summary>
    /// The launch of <paramref name="starts"/>, the profile a ceiling resolved <paramref name="named"/> to: the pin of the profile
    /// the lead named is checked first, so a ceiling that substitutes an unpinned profile never lets a conflicting model through;
    /// then the starting profile's own pin, and the model, effort and budget are resolved against it.
    /// </summary>
    public static SpawnEffort ForStart(AgentDefinition agent, TeamProfile named, TeamProfile starts, string? requested, string? model, IEnumerable<TeamProfile>? profiles = null)
    {
        CheckPin(agent.ToolId, named, model, profiles);
        return Resolve(agent, starts, requested, model, profiles);
    }

    /// <summary>
    /// The model <paramref name="arguments"/> pin, in any spelling the agent takes (<c>--model</c>, <c>--model=</c>, <c>-m</c>,
    /// <c>-mX</c>, Codex's <c>-c model=…</c>); the last one given, or null.
    /// </summary>
    public static string? PinOf(string tool, IReadOnlyList<string> arguments) => Options(tool, arguments).LastOrDefault(option => option.Name == "--model")?.Value;

    /// <summary>Takes the model options out of <paramref name="arguments"/>, OpenCode's <c>--variant</c> with them, and gives the model they named, that variant in it unless it has its own; null for none.</summary>
    internal static string? TakeModel(string tool, List<string> arguments)
    {
        var options = Options(tool, arguments).Where(option => option.Name is "--model" or "--variant").ToArray();
        if (options.LastOrDefault(option => option.Name == "--model")?.Value is not { } model) return null;
        foreach (var option in options.Reverse()) arguments.RemoveRange(option.Index, option.Count);
        return !model.Contains('#') && options.LastOrDefault(option => option.Name == "--variant")?.Value is { Length: > 0 } variant ? model + "#" + variant : model;
    }

    /// <summary>Refuses <paramref name="model"/> when <paramref name="profile"/> pins another one (<see cref="SpawnModel.SameAsPin"/>).</summary>
    public static void CheckPin(string tool, TeamProfile profile, string? model, IEnumerable<TeamProfile>? profiles = null)
    {
        if (model is not null && PinOf(tool, profile.Arguments) is { } pin && !SpawnModel.SameAsPin(tool, pin, model))
            throw SpawnModel.PinConflict(tool, profile, pin, profiles);
    }

    /// <summary>
    /// Refuses a model that is not a safe id (<see cref="SpawnModel.IsSafe"/>), and on a profile that pins a model, any model but
    /// that pin or the pin without its effort (<see cref="SpawnModel.SameAsPin"/>).
    /// </summary>
    internal static SpawnEffort Resolve(AgentDefinition agent, TeamProfile profile, string? requested, Func<string, string?> inherited, string? model = null,
        IEnumerable<TeamProfile>? profiles = null)
    {
        if (model is not null && !SpawnModel.IsSafe(model)) throw new TeamRefusal(TeamRefusal.BadRequest, "model is not a model id SicTerm passes on.");
        if (agent.ToolId == "opencode" && model is not null && !OpenCodeStart.IsReference(model)) throw new TeamRefusal(TeamRefusal.BadRequest, "OpenCode takes a model as provider/model. No sub-agent was started.");
        CheckPin(agent.ToolId, profile, model, profiles);
        var settings = TeamLaunch.CheckFollowerOptions(agent.ToolId, agent.Arguments, profile.Arguments, host: agent.Host);
        var withoutModel = model is null ? null : new SpawnEffort(agent.ToolId, settings, profile, requested, null, null, inherited);
        return new SpawnEffort(agent.ToolId, settings, profile, requested, model, withoutModel, inherited);
    }

    private SpawnEffort(string tool, string[] settings, TeamProfile profile, string? requested, string? requestedModel, SpawnEffort? withoutModel,
        Func<string, string?> inherited)
    {
        if (requested is not null && !Levels.Contains(requested)) throw new ArgumentOutOfRangeException(nameof(requested));
        _tool = tool;
        _requested = requested;
        _requestedModel = requestedModel;
        _withoutModel = withoutModel;
        var own = Options(tool, settings).ToArray();
        var extra = Options(tool, profile.Arguments).ToArray();
        var options = own.Concat(extra);
        // The model, before anything else: the profile's pin, else spawn's, else Settings', else the agent's own default. The pin
        // is read in every spelling, the same one for the check above, the report and the launch.
        var pin = extra.LastOrDefault(option => option.Name == "--model")?.Value;
        string? chosen = null;
        if (requestedModel is not null)
        {
            // A model asked for that matches the pin launches as the pin, as the one --model, so no Settings model competes with it
            // and the choice follows a resume. CheckPin has refused any other.
            chosen = pin ?? requestedModel;
            var modelNotes = new List<string>();
            if (pin is not null && !string.Equals(pin, requestedModel, StringComparison.Ordinal)) modelNotes.Add($"Profile {profile.Id} pins {pin}.");
            if (own.Any(option => option.Name == "--model")) modelNotes.Add("Overrode the model in Settings → Agents.");
            _modelNote = modelNotes.Count == 0 ? null : string.Join(" ", modelNotes);
        }
        var model = chosen ?? options.LastOrDefault(option => option.Name == "--model")?.Value;
        // Antigravity's Opus for its high variant takes an effort only as plain Opus: agy-opus's pin, or the same id asked for.
        _opus = tool == "agy" && model == OpusHigh && (profile.Id == "agy-opus" || chosen is not null);
        var notes = new List<string>();
        if (tool == "opencode")
        {
            var agent = TeamProfile.OptionValue(profile.Arguments, "--agent") ?? TeamProfile.OptionValue(settings, "--agent");
            var existing = inherited(TeamLaunch.OpenCodeConfigVariable);
            _openCode = OpenCodeEffort.For(model, agent, requested, existing);
        }
        // Only the profile's model, or spawn's, is public. Settings can also inform the mapping without exposing other arguments.
        Model = _opus && requested is not null ? Opus : chosen ?? pin;
        if (Model is not null && _openCode?.Argument is { } reference) Model = reference;

        LaunchModel = _openCode?.Model ?? (_opus && requested is not null ? Opus : model);
        // One --model in place of every model option: Opus for its effort, OpenCode's model with its variant, or spawn's model.
        _modelArgument = _opus && requested is not null ? Opus : _openCode?.Argument ?? chosen;

        if (requested is null)
        {
            var pinned = options.LastOrDefault(option => option.Name is not ("--model" or "plan_mode_reasoning_effort"))?.Value;
            _level = _opus ? "high" : _openCode?.Variant ?? pinned;
            if (!Levels.Contains(_level)) _level = null;
            _status = _level is null ? "default" : "configured";
            return;
        }

        foreach (var (source, args) in new[] { ("Settings", own), ("profile", extra) })
            foreach (var option in args.Where(option => option.Name != "--model").DistinctBy(option => option.Name))
            {
                var level = Levels.Contains(option.Value) ? " " + option.Value : "";
                notes.Add($"Overrode {source} {option.Name}{level}.");
            }
        if (_opus) notes.Add($"Overrode {(chosen is null ? "the profile's" : "the requested")} {OpusHigh} with {Opus}.");
        if (_openCode?.Overridden == true) notes.Add("Overrode the configured OpenCode model variant.");
        if (tool == "claude" && inherited(ClaudeVariable) is not null) notes.Add($"Cleared {ClaudeVariable} for this child.");
        if (tool == "opencode") notes.Add("SicTerm cannot see the default agent or model in opencode.json.");

        var supported = Supported(tool, _opus ? Opus : model);
        _level = _openCode is { Available: false } ? null : supported is null ? requested : AtOrBelow(requested, supported);
        if (_level is null)
        {
            _status = "unavailable";
            notes.Add(_openCode switch
            {
                null => "Effort unavailable for this model. Using the default.",
                { Invalid: true } => "Effort unavailable. SicTerm could not read OPENCODE_CONFIG_CONTENT and left it unchanged.",
                _ => "Effort unavailable without a known OpenCode provider and model. Using the default."
            });
        }
        else
        {
            if (_level != requested) notes.Add($"Substituted {_level} for {requested}.");
            if (tool == "claude" || supported is null)
            {
                _status = "requested";
                notes.Add(tool == "claude" ? $"Requested {_level} at launch. Claude Code's own settings can override it."
                    : "Requested at launch. Model support is unconfirmed.");
            }
            else _status = _level == requested ? "applied" : "substituted";
        }
        _note = notes.Count == 0 ? null : string.Join(" ", notes);
    }

    internal static string? AtOrBelow(string requested, IReadOnlyList<string> supported) =>
        Levels.TakeWhile(level => level != requested).Append(requested).LastOrDefault(supported.Contains);

    // Unknown catalogs are left to the agent. Matching a family here never rewrites its model id.
    private static IReadOnlyList<string>? Supported(string tool, string? model)
    {
        var id = model?.ToLowerInvariant().Replace('.', '-') ?? "";
        var parts = id.Split('-');
        if (tool == "agy")
        {
            if (Levels.Contains(parts[^1]) || parts[^1] == "none") return null;
            if (parts.Contains("orchestrator")) return [];
            if (parts[0] == "gemini")
                return parts.Intersect(["neon", "helium", "hydrogen"]).Any()
                    ? ["low", "medium", "high", "xhigh"] : ["low", "medium", "high"];
        }
        if (tool is "claude" or "agy")
        {
            if (id.StartsWith("claude-", StringComparison.Ordinal)) id = id["claude-".Length..];
            if (id is "opus-4-6" or "sonnet-4-6") return ["low", "medium", "high", "max"];
            if (id is "opus-5-5" or "sonnet-5-5") return tool == "agy" ? ["low", "medium", "high", "max"] : Levels;
        }
        if (tool == "codex" && id is "gpt-6-3-astra" or "gpt-reserve") return Levels;
        return null;
    }

    private sealed record Option(int Index, int Count, string Name, string Value);

    // Match whole options. In particular, -C is unrelated to -c, and only the two effort keys are replaced.
    private static IEnumerable<Option> Options(string tool, IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var word = args[i];
            var split = word.IndexOf('=');
            var name = split < 0 ? word : word[..split];
            string? value = split < 0 ? null : word[(split + 1)..];
            if (word.Length > 2 && (word.StartsWith("-m", StringComparison.Ordinal) || tool == "codex" && word.StartsWith("-c", StringComparison.Ordinal)))
            {
                name = word[..2];
                value = word[2..].TrimStart('=');
            }
            if (name is "-m" or "--model") name = "--model";
            else if ((tool, name) is not (("claude" or "agy", "--effort") or ("grok", "--effort" or "--reasoning-effort")
                or ("codex", "-c" or "--config") or ("opencode", "--variant"))) continue;
            var index = i;
            if (value is null && i + 1 < args.Count && !args[i + 1].StartsWith('-')) value = args[++i];
            // Codex's -c model=… is a model option like --model; model_provider and other keys stay as they are.
            if (name is "-c" or "--config")
            {
                var pair = value?.Split('=', 2);
                var key = pair?[0].Trim();
                if (key is not ("model" or "model_reasoning_effort" or "plan_mode_reasoning_effort")) continue;
                name = key == "model" ? "--model" : key;
                value = pair!.ElementAtOrDefault(1)?.Trim().Trim('"', '\'');
            }
            yield return new Option(index, i - index + 1, name, value ?? "");
        }
    }

    internal void Apply(string tool, List<string> arguments, Dictionary<string, string?> environment)
    {
        if (tool != _tool) throw new ArgumentException("The sub-agent's tool changed.");
        // The config layer says the model (OpenCodeStart): the one read when this was resolved, or its absence, goes with the child, so a variable
        // changed before the launch cannot start another model than the one shown.
        if (_openCode is not null) environment[TeamLaunch.OpenCodeConfigVariable] = _openCode.Config;
        // A user resume leaves profile pins behind. Only an explicit request, an effort or a model, follows the child.
        if (_requested is null && _modelArgument is null) return;
        if (_requested is not null && tool == "claude") environment[ClaudeVariable] = null;
        // Every spelling of a model option goes when one model replaces them (--model, -m, Codex's -c model=…); effort options
        // go only for an effort. Provider, permission and other options stay.
        foreach (var option in Options(tool, arguments).Reverse())
        {
            if (option.Name == "--model" ? _modelArgument is null : _requested is null) continue;
            arguments.RemoveRange(option.Index, option.Count);
        }
        if (_modelArgument is not null) arguments.AddRange(["--model", _modelArgument]);
        if (_requested is null || _level is null) return;
        switch (tool)
        {
            case "opencode": break;
            case "codex":
                arguments.AddRange(["-c", $"model_reasoning_effort=\"{_level}\"", "-c", $"plan_mode_reasoning_effort=\"{_level}\""]);
                break;
            case "grok": arguments.AddRange(["--reasoning-effort", _level]); break;
            default: arguments.AddRange(["--effort", _level]); break;
        }
    }
}
