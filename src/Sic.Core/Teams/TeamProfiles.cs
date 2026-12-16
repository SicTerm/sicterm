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
    /// commands it judges safe and asks only about the rest. So all three are Manual only.
    /// </summary>
    public static IReadOnlyList<TeamProfile> Defaults() =>
    [
        new("claude-ask", "Claude Code · Ask", "claude", ["--permission-mode", "default"], "Ask", true),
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
