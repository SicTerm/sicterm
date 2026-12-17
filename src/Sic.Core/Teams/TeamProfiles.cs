using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>
/// A named way to start a sub-agent, defined by the user: which agent, the options it starts with (a model, an effort, a
/// permission mode), and whether agents may start it. An agent asks for a profile by its id alone and never passes options
/// itself, so what a sub-agent may do is decided here, in Settings, not by the agent that asks.
/// </summary>
/// <param name="Id">The word an agent names it by: lower-case letters, digits and hyphens.</param>
/// <param name="Name">What Settings and the first-spawn question call it.</param>
/// <param name="Agent">The agent it starts, by id (<see cref="AgentDefinition.Id"/>).</param>
/// <param name="Arguments">The options added to the agent's own when it starts.</param>
/// <param name="PermissionMode">The permission mode in words, as the pane header and the question show it.</param>
/// <param name="AllowSpawn">Whether agents may start it; off means only the user may.</param>
public sealed record TeamProfile(string Id, string Name, string Agent, string[] Arguments, string PermissionMode, bool AllowSpawn)
{
    /// <summary>The model its options ask for, or null for the agent's own default.</summary>
    public string? Model => OptionValue(Arguments, "--model", "-m");

    /// <summary>
    /// What Settings calls it: its name, the permission mode unless the name already ends with it (the defaults' names do), and
    /// the model its options ask for, if any.
    /// </summary>
    public string Label
    {
        get
        {
            var label = Name;
            if (PermissionMode is { Length: > 0 } mode && !Name.TrimEnd().EndsWith(mode, StringComparison.OrdinalIgnoreCase)) label += " · " + mode;
            return Model is { } model ? label + " · " + model : label;
        }
    }

    private static string? OptionValue(string[] arguments, params string[] names)
    {
        for (var i = 0; i < arguments.Length; i++)
        {
            foreach (var name in names)
            {
                if (arguments[i] == name && i + 1 < arguments.Length) return arguments[i + 1];
                if (arguments[i].StartsWith(name + "=", StringComparison.Ordinal)) return arguments[i][(name.Length + 1)..];
            }
        }
        return null;
    }
}

public static class TeamProfiles
{
    /// <summary>
    /// The profiles SicTerm offers before the user defines any. The ones that ask before each command or edit may be started by
    /// agents; the ones that approve on their own are Manual only until the user turns them on, since a careful lead could
    /// otherwise start a child that approves everything. Neither OpenCode 2.5.1 nor Hermes 1.0.5 has a flag that makes it ask
    /// before each edit or command. OpenCode with no options ran a shell command that wrote a file without asking (December 16,
    /// 2026), and <c>--auto</c> approves even what it would ask about. Hermes's default, smart approvals, lets a model pass
    /// commands it judges safe and asks only about the rest. So all three are Manual only. Claude Code's Auto-edit is
    /// <c>--permission-mode acceptEdits</c>, which approves file edits and asks before commands (choices in Claude Code 2.1.351's
    /// --help, December 16, 2026: acceptEdits, auto, bypassPermissions, manual, dontAsk, plan; <c>default</c> is still accepted).
    /// </summary>
    public static IReadOnlyList<TeamProfile> Defaults() =>
    [
        new("claude-ask", "Claude Code · Ask", "claude", ["--permission-mode", "default"], "Ask", true),
        new("claude-auto-edit", "Claude Code · Auto-edit", "claude", ["--permission-mode", "acceptEdits"], "Auto-edit", false),
        new("codex-ask", "Codex · Ask", "codex", ["--ask-for-approval", "on-request", "--sandbox", "workspace-write"], "Ask", true),
        new("codex-auto", "Codex · Auto-edit", "codex", ["--ask-for-approval", "never", "--sandbox", "workspace-write"], "Auto-edit", false),
        new("agy-auto", "Antigravity · Auto", "agy", ["--mode", "auto"], "Auto", false),
        new("opencode-default", "OpenCode · Default", "opencode", [], "Default", false),
        new("opencode-auto", "OpenCode · Auto", "opencode", ["--auto"], "Auto", false),
        new("hermes-smart", "Hermes · Smart approvals", "hermes", [], "Smart approvals", false)
    ];

    /// <summary>Whether a profile id is a word of lower-case letters, digits and hyphens, at most 40 long.</summary>
    public static bool IsWellFormedId(string? id) =>
        id is { Length: > 0 and <= 40 } && id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') && id[0] != '-';

    /// <summary>
    /// The saved profiles, cleaned (a malformed id, a missing agent or a repeated id is dropped), and every default whose id is
    /// not among them; null saves the defaults alone. A default the user changed keeps the user's version.
    /// </summary>
    public static List<TeamProfile> Merge(IEnumerable<TeamProfile>? saved)
    {
        var result = new List<TeamProfile>();
        foreach (var profile in saved ?? [])
        {
            if (profile is null || !IsWellFormedId(profile.Id) || string.IsNullOrWhiteSpace(profile.Agent) || result.Any(item => item.Id == profile.Id)) continue;
            result.Add(profile with { Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name, Arguments = profile.Arguments ?? [], PermissionMode = profile.PermissionMode ?? "" });
        }
        foreach (var profile in Defaults()) if (!result.Any(item => item.Id == profile.Id)) result.Add(profile);
        return result;
    }
}

/// <summary>
/// Settings → SicTeams → Mode: two presets of which profiles agents may start. Safe (Ask) lets them start only the profiles that
/// ask before each edit and command; Safe Auto adds the vetted ones that edit without asking (Claude Code's and Codex's
/// Auto-edit, Antigravity's Auto). The mode is not saved: it is read from the profiles' switches, and is Custom whenever they
/// match neither preset, so a change made profile by profile is never undone. Every other guardrail holds in either mode: the
/// folder boundary, profiles by id with no options of an agent's own, the first spawn a pane makes asked of the user, and the
/// prompts a sub-agent still shows answered by the user alone.
/// </summary>
public static class TeamModes
{
    public const string SafeAsk = "safe-ask";
    public const string SafeAuto = "safe-auto";
    public const string Custom = "custom";

    /// <summary>The presets a user picks from; Custom is only shown.</summary>
    public static readonly IReadOnlyList<string> Presets = [SafeAsk, SafeAuto];

    /// <summary>The profiles each preset lets agents start, by id; every other profile is Manual only.</summary>
    public static IReadOnlyList<string> Profiles(string mode) => mode switch
    {
        SafeAsk => ["claude-ask", "codex-ask"],
        SafeAuto => ["claude-ask", "codex-ask", "claude-auto-edit", "codex-auto", "agy-auto"],
        _ => []
    };

    public static string Label(string mode) => mode switch
    {
        SafeAsk => "Safe (Ask)",
        SafeAuto => "Safe Auto",
        _ => "Custom"
    };

    /// <summary>
    /// The preset <paramref name="profiles"/> are set to: the one whose profiles alone may be started by agents, each as SicTerm
    /// defines it (a default whose agent or options were changed is not vetted); <see cref="Custom"/> otherwise.
    /// </summary>
    public static string Of(IEnumerable<TeamProfile> profiles)
    {
        var list = profiles.ToList();
        var defaults = TeamProfiles.Defaults();
        bool AsDefined(TeamProfile profile) =>
            defaults.FirstOrDefault(item => item.Id == profile.Id) is { } known && known.Agent == profile.Agent && known.Arguments.SequenceEqual(profile.Arguments);
        var allowed = list.Where(profile => profile.AllowSpawn).ToList();
        foreach (var mode in Presets)
        {
            var ids = Profiles(mode);
            if (allowed.Count == ids.Count && allowed.All(profile => ids.Contains(profile.Id) && AsDefined(profile))) return mode;
        }
        return Custom;
    }

    /// <summary>The profiles with only <paramref name="mode"/>'s allowed to be started by agents; unchanged for Custom.</summary>
    public static List<TeamProfile> Apply(IEnumerable<TeamProfile> profiles, string mode) =>
        Presets.Contains(mode) ? profiles.Select(profile => profile with { AllowSpawn = Profiles(mode).Contains(profile.Id) }).ToList() : profiles.ToList();
}
