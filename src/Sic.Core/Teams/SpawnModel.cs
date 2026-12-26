using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sic.Core.Teams;

/// <summary>
/// The model a lead may ask spawn for. Any model id passes that is a safe single word: letters, digits, dots, underscores and
/// hyphens, in slash-separated parts that each start with a letter or digit, no "..", at most 160 characters. No list of models is
/// kept, so a new model needs no SicTerm release; the id reaches the agent as one argument of its own, never through a shell.
/// OpenCode's <c>#variant</c> is never taken from it: only a validated effort makes one.
/// </summary>
public static class SpawnModel
{
    public const string Rule = "spawn accepts optional model (an id the agent takes, such as claude-opus-5-5, or provider/model for OpenCode). A profile that pins a model refuses a different one.";

    /// <summary>
    /// The longest model id kept as read from a sub-agent's own transcript (ls's verified model): a 160-character id asked for,
    /// with room for an agent's variant or suffix after it.
    /// </summary>
    public const int MaxVerified = 200;

    private static readonly Regex Pattern = new(@"\A(?!.*\.\.)(?=.{1,160}\z)[A-Za-z0-9][A-Za-z0-9._-]*(?:/[A-Za-z0-9][A-Za-z0-9._-]*)*\z",
        RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="model"/> is a model id SicTerm passes on.</summary>
    public static bool IsSafe(string? model) => model is not null && Pattern.IsMatch(model);

    /// <summary>spawn's optional model: null when left out; refused with bad_request when it is not a safe model id.</summary>
    public static string? Read(JsonObject parameters)
    {
        if (parameters["model"] is null) return null;
        if (parameters["model"] is JsonValue value && value.TryGetValue<string>(out var model) && IsSafe(model)) return model;
        throw new TeamRefusal(TeamRefusal.BadRequest,
            "model must be a model id of letters, digits, dots, underscores, hyphens and slashes, starting with a letter or digit, at most 160 characters.");
    }

    /// <summary>
    /// A pinned model without its effort: for OpenCode its <c>#variant</c> alone (<c>provider/model-high#medium</c> is
    /// <c>provider/model-high</c>); for every other agent a trailing level (<c>claude-opus-5-5-high</c> is <c>claude-opus-5-5</c>).
    /// </summary>
    internal static string Base(string tool, string model)
    {
        if (tool == "opencode") return model.Split('#', 2)[0];
        var dash = model.LastIndexOf('-');
        if (dash > 0 && model[(dash + 1)..].ToLowerInvariant() is var level && (SpawnEffort.Levels.Contains(level) || level == "none")) return model[..dash];
        return model;
    }

    /// <summary>Whether a requested model is the profile's pin, or the pin without its effort.</summary>
    internal static bool SameAsPin(string tool, string pin, string requested) =>
        string.Equals(pin, requested, StringComparison.OrdinalIgnoreCase) || string.Equals(Base(tool, pin), requested, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The refusal for a model other than the one <paramref name="profile"/> pins. It names a profile agents may start for the same
    /// agent with no pinned model, from <paramref name="profiles"/> (Settings) first, the same permission mode preferred; else a
    /// built-in of the same agent with none.
    /// </summary>
    internal static TeamRefusal PinConflict(string tool, TeamProfile profile, string pin, IEnumerable<TeamProfile>? profiles = null)
    {
        TeamProfile? Unpinned(IEnumerable<TeamProfile> candidates, Func<TeamProfile, bool> eligible) => candidates
            .Where(item => item.Id != profile.Id && eligible(item) && SpawnEffort.PinOf(tool, item.Arguments) is null)
            .OrderByDescending(item => item.PermissionMode == profile.PermissionMode).FirstOrDefault();
        var unpinned = Unpinned(profiles ?? [], item => item.AllowSpawn && item.Agent == profile.Agent)
            ?? Unpinned(TeamProfiles.Defaults(), item => item.Agent == tool);
        var instead = unpinned is null ? "a profile without a pinned model" : "a profile without a pinned model, such as " + unpinned.Id;
        return new TeamRefusal(TeamRefusal.BadRequest,
            $"Profile {profile.Id} pins the model {pin}. Another model needs {instead}. No sub-agent was started.");
    }
}
