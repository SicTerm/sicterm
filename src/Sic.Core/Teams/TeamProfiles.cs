using Sic.Core.Agents;
using Sic.Core.Hosts;

namespace Sic.Core.Teams;

/// <summary>
/// A named way to start a sub-agent, defined by the user: which agent, the options it starts with (a model, an effort, a
/// permission mode), and whether agents may start it. An agent asks for a profile by its id alone and never passes options
/// itself, so what a sub-agent may do is decided here, in Settings, not by the agent that asks.
/// </summary>
/// <param name="Id">The word an agent names it by: lower-case letters, digits and hyphens.</param>
/// <param name="Name">What Settings and the consent question call it.</param>
/// <param name="Agent">The agent it starts, by id (<see cref="AgentDefinition.Id"/>).</param>
/// <param name="Arguments">The options added to the agent's own when it starts.</param>
/// <param name="PermissionMode">The permission mode in words, as the pane header and the question show it.</param>
/// <param name="AllowSpawn">Whether agents may start it; off means only the user may.</param>
public sealed record TeamProfile(string Id, string Name, string Agent, string[] Arguments, string PermissionMode, bool AllowSpawn)
{
    /// <summary>
    /// The agent it was defined for, where it is shown and started with another host's agent of the same tool in its place
    /// (<see cref="TeamProfiles.On"/>); null otherwise. Never saved.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? DefinedFor { get; init; }

    /// <summary>The agent it was defined for, wherever it is started.</summary>
    internal string OwnAgent => DefinedFor ?? Agent;

    /// <summary>The model its options ask for, or null for the agent's own default.</summary>
    public string? Model => OptionValue(Arguments, "--model", "-m");

    /// <summary>
    /// What Settings calls it: its name, the permission mode unless the name already ends with it (the defaults' names do), and
    /// the model its options ask for, if any.
    /// </summary>
    public string Label => Model is { } model ? NameAndMode + " · " + model : NameAndMode;

    /// <summary>The profile label where the launch model is shown separately.</summary>
    public string NameAndMode => PermissionMode is { Length: > 0 } mode && !Name.TrimEnd().EndsWith(mode, StringComparison.OrdinalIgnoreCase)
        ? Name + " · " + mode : Name;

    internal static string? OptionValue(string[] arguments, params string[] names)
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

    /// <summary>Every value <paramref name="arguments"/> give any of <paramref name="names"/>, in order, as a word after it or after <c>=</c>.</summary>
    internal static List<string> OptionValues(IReadOnlyList<string> arguments, params string[] names)
    {
        var values = new List<string>();
        for (var i = 0; i < arguments.Count; i++)
        {
            foreach (var name in names)
            {
                if (arguments[i] == name && i + 1 < arguments.Count) values.Add(arguments[i + 1]);
                else if (arguments[i].StartsWith(name + "=", StringComparison.Ordinal)) values.Add(arguments[i][(name.Length + 1)..]);
            }
        }
        return values;
    }
}

public static class TeamProfiles
{
    /// <summary>
    /// The profiles SicTerm offers before the user defines any. The ones that ask before each command or edit may be started by
    /// agents; the ones that approve on their own are Manual only until the user turns them on, since a careful lead could
    /// otherwise start a child that approves everything. OpenCode 2.5.1 has no flag that makes it ask
    /// before each edit or command. OpenCode with no options ran a shell command that wrote a file without asking (December 16,
    /// 2026), and <c>--auto</c> approves even what it would ask about. So both are Manual only. Codex's
    /// Ask is <c>--ask-for-approval on-request</c> in the workspace-write sandbox: it edits and runs routine commands inside the
    /// sandbox without asking and asks before leaving it (<see cref="TeamTiers.Unasked"/> says so). Antigravity has no Ask: its
    /// Auto-edit is <c>--mode accept-edits</c> and its Auto <c>--mode auto</c>. Claude Code's Auto-edit is
    /// <c>--permission-mode acceptEdits</c>, which approves file edits and basic file commands and asks before other commands (choices in Claude Code 2.1.351's
    /// --help, December 16, 2026: acceptEdits, auto, bypassPermissions, manual, dontAsk, plan; <c>default</c> is still accepted).
    /// Claude Code's Auto is <c>--permission-mode auto</c>, which approves routine actions after Claude Code's own safety check
    /// and still asks about the rest; never <c>bypassPermissions</c>. Claude Code 2.1.353 offers auto only where it is available
    /// to that session (its Shift+Tab cycle says so, December 18, 2026).
    /// Grok's three run in the permission mode their option names, always given once (a Grok started with none may begin in Auto);
    /// even its default mode runs what Grok's own allow rules, remembered approvals and read-only tools permit without asking, so
    /// all three are Manual only and in no preset (Grok 2.0.25's permissions guide, December 19, 2026).
    /// Codex · Read-only is <c>--sandbox read-only --ask-for-approval never</c>: it reads files and runs read-only commands unasked,
    /// never asks, and its sandbox refuses every write to the workspace, so agents may start it and every preset includes it.
    /// Antigravity · Plan is <c>--mode plan</c>, a planning workflow and not a sandbox: it is Manual only, in no preset, and
    /// counted as Auto (<see cref="TeamTiers.Level"/>), so no lower ceiling ever starts it. Claude Code and OpenCode have
    /// no Read-only profile yet, and Grok none on Windows, where its sandbox is not enforced (Grok 2.0.25's sandbox guide).
    /// </summary>
    public static IReadOnlyList<TeamProfile> Defaults() =>
    [
        new("agy-accept-edits", "Antigravity · Auto-edit", "agy", ["--mode", "accept-edits"], "Auto-edit", false),
        new("agy-auto", "Antigravity · Auto", "agy", ["--mode", "auto"], "Auto", false),
        new("agy-opus", "Antigravity · Opus 5.5 · Auto", "agy", ["--mode", "auto", "--model", "claude-opus-5-5-high"], "Auto", false),
        new("agy-plan", "Antigravity · Plan", "agy", ["--mode", "plan"], "Plan", false),
        new("claude-ask", "Claude Code · Ask", "claude", ["--permission-mode", "default"], "Ask", true),
        new("claude-auto-edit", "Claude Code · Auto-edit", "claude", ["--permission-mode", "acceptEdits"], "Auto-edit", false),
        new("claude-auto", "Claude Code · Auto", "claude", ["--permission-mode", "auto"], "Auto", false),
        new("codex-ask", "Codex · Ask", "codex", ["--ask-for-approval", "on-request", "--sandbox", "workspace-write"], "Ask", true),
        new("codex-auto", "Codex · Auto-edit", "codex", ["--ask-for-approval", "never", "--sandbox", "workspace-write"], "Auto-edit", false),
        new("codex-read-only", "Codex · Read-only", "codex", ["--sandbox", "read-only", "--ask-for-approval", "never"], "Read-only", true),
        new("grok-default", "Grok · Default", "grok", ["--permission-mode", "default"], "Default", false),
        new("grok-auto-edit", "Grok · Auto-edit", "grok", ["--permission-mode", "acceptEdits"], "Auto-edit", false),
        new("grok-auto", "Grok · Auto", "grok", ["--permission-mode", "auto"], "Auto", false),
        new("opencode-default", "OpenCode · Default", "opencode", [], "Default", false),
        new("opencode-auto", "OpenCode · Auto", "opencode", ["--auto"], "Auto", false),
    ];

    /// <summary>
    /// Whether <paramref name="profile"/> is one of <see cref="Defaults"/> with the agent and options SicTerm gives it (the switch
    /// and name aside). With <paramref name="anyModel"/>, a model the user added (<c>--model</c> or <c>-m</c>) is set aside too:
    /// it picks the model, never what the agent may do unasked.
    /// </summary>
    public static bool IsAsDefined(TeamProfile profile, bool anyModel = false)
    {
        if (Defaults().FirstOrDefault(item => item.Id == profile.Id) is not { } known || known.Agent != profile.OwnAgent) return false;
        return anyModel ? WithoutModel(known.Arguments).SequenceEqual(WithoutModel(profile.Arguments)) : known.Arguments.SequenceEqual(profile.Arguments);
    }

    private static List<string> WithoutModel(string[] arguments)
    {
        var kept = new List<string>();
        for (var i = 0; i < arguments.Length; i++)
        {
            if (arguments[i] is "--model" or "-m") { i++; continue; }
            if (arguments[i].StartsWith("--model=", StringComparison.Ordinal) || arguments[i].StartsWith("-m=", StringComparison.Ordinal)) continue;
            kept.Add(arguments[i]);
        }
        return kept;
    }

    /// <summary>
    /// The model <paramref name="profile"/> pins, read as its agent's <paramref name="tool"/> takes it (<see cref="SpawnEffort.PinOf"/>:
    /// Codex's <c>-c model=…</c>, an attached <c>-mX</c>); null for the agent's default. What ls and spawn report.
    /// </summary>
    public static string? ModelOf(TeamProfile profile, string? tool = null) => SpawnEffort.PinOf(tool ?? profile.OwnAgent, profile.Arguments);

    /// <summary>Whether a profile id is a word of lower-case letters, digits and hyphens, at most 40 long.</summary>
    public static bool IsWellFormedId(string? id) =>
        id is { Length: > 0 and <= 40 } && id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') && id[0] != '-';

    /// <summary>The built-in agents in the order of their names: Antigravity, Claude Code, Codex, Grok, OpenCode.</summary>
    private static readonly string[] AgentOrder = ["agy", "claude", "codex", "grok", "opencode"];

    /// <summary>
    /// The profiles as Settings and <c>sic ls</c> show them: by agent, the built-ins in the order of their names and any other agent
    /// after them by its id, each agent's profiles in the order they are kept. Only the showing: the saved list, its order, ids and
    /// switches are left as they are.
    /// </summary>
    public static List<TeamProfile> Presented(IEnumerable<TeamProfile> profiles) => Grouped(profiles).SelectMany(group => group.Profiles).ToList();

    /// <summary>
    /// <see cref="Presented"/>'s order in one group per agent, as Settings → SicTeams lists them under each agent's icon and name
    /// (December 21, 2026).
    /// </summary>
    public static List<(string Agent, List<TeamProfile> Profiles)> Grouped(IEnumerable<TeamProfile> profiles) =>
        Ordered(profiles).GroupBy(profile => profile.Agent, StringComparer.Ordinal).Select(group => (group.Key, group.ToList())).ToList();

    /// <summary>
    /// A profile's <see cref="TeamProfile.Label"/> under its agent's heading: without the agent's name in front ("Claude Code · Ask"
    /// is Ask, "Antigravity · Opus 5.5 · Auto" is Opus 5.5 · Auto). A built-in as SicTerm defines it names its model already, so
    /// the model id is left to the tooltip there; a profile of the user's own keeps it. A label that does not start with the name,
    /// or is nothing but it, is kept whole.
    /// </summary>
    public static string ShortLabel(TeamProfile profile, string agentName)
    {
        var label = IsAsDefined(profile) ? profile.NameAndMode : profile.Label;
        var prefix = agentName + " · ";
        return agentName.Length > 0 && label.Length > prefix.Length && label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? label[prefix.Length..] : label;
    }

    /// <summary>
    /// A profile's name with its agent's in front, as the consent question heads a request: the defaults' names have it already
    /// (Antigravity · Auto-edit), and a profile of the user's own may not.
    /// </summary>
    public static string FullName(TeamProfile profile, string agentName)
    {
        var name = profile.NameAndMode;
        return agentName.Length == 0 || name.StartsWith(agentName + " · ", StringComparison.OrdinalIgnoreCase) ? name : agentName + " · " + name;
    }

    /// <summary>The tools whose agents can be sub-agents on another host.</summary>
    public static IReadOnlyList<string> HostTools { get; } = ["claude", "codex"];

    /// <summary>
    /// The profiles as they are on <paramref name="host"/>. SicTerm's own, and the user's changes to them, are for an agent of this PC's; there
    /// each starts the host's agent of the same tool. A profile the user made names its agent, and is on that agent's host alone. Only what
    /// can be a sub-agent there is left (<see cref="HostTools"/>).
    /// </summary>
    public static List<TeamProfile> On(HostTarget host, IEnumerable<TeamProfile> profiles, IReadOnlyList<AgentDefinition> agents)
    {
        if (host.IsLocal) return [.. profiles.Where(profile => agents.FirstOrDefault(agent => agent.Id == profile.Agent) is not { RunsOn.IsLocal: false })];
        var there = new List<TeamProfile>();
        foreach (var profile in profiles)
        {
            var named = agents.FirstOrDefault(agent => agent.Id == profile.Agent);
            if (named is not null && named.RunsOn == host) { if (HostTools.Contains(named.ToolId)) there.Add(profile); }
            else if (HostTools.Contains(profile.Agent) && Defaults().Any(item => item.Id == profile.Id && item.Agent == profile.Agent)
                && agents.FirstOrDefault(agent => agent.RunsOn == host && agent.ToolId == profile.Agent) is { } own)
                there.Add(profile with { Agent = own.Id, DefinedFor = profile.Agent });
        }
        return there;
    }

    private static IEnumerable<TeamProfile> Ordered(IEnumerable<TeamProfile> profiles) =>
        [.. profiles.OrderBy(profile => Array.IndexOf(AgentOrder, profile.OwnAgent) is var rank and >= 0 ? rank : AgentOrder.Length)
            .ThenBy(profile => AgentOrder.Contains(profile.OwnAgent) ? "" : profile.Agent, StringComparer.Ordinal)];

    /// <summary>
    /// The saved profiles, cleaned (a malformed id, a missing agent, a repeated id or one of <see cref="BuiltInAgents.Removed"/> is dropped), and every default whose id is
    /// then not among them; null saves the defaults alone. A default the user changed keeps the user's version.
    /// A default added to a saved list (one SicTerm shipped after the list was saved, such as codex-read-only) keeps its switch
    /// only where the list, with it added, is still one of the presets (<see cref="TeamModes.Of"/>), so a saved Safe (Ask), Safe
    /// Auto or Auto stays that preset. Anywhere else, a Custom list included, it arrives Manual only: a list the user set by hand
    /// never gains a profile agents may start. The preset is read with <paramref name="toolOf"/>, as Settings reads it, so a list
    /// whose agent id a settings file points at another tool is Custom here too. With nothing saved (null) the defaults keep
    /// their switches, as they always have, except a later default (<see cref="LaterDefaults"/>): where the defaults read as
    /// Custom with <paramref name="toolOf"/> (an agent id pointed at another tool), it arrives Manual only as well.
    /// </summary>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    public static List<TeamProfile> Merge(IEnumerable<TeamProfile>? saved, Func<string, string?>? toolOf = null)
    {
        var result = new List<TeamProfile>();
        foreach (var profile in saved ?? [])
        {
            if (profile is null || !IsWellFormedId(profile.Id) || string.IsNullOrWhiteSpace(profile.Agent) || result.Any(item => item.Id == profile.Id)) continue;
            result.Add(profile with { Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name, Arguments = profile.Arguments ?? [], PermissionMode = profile.PermissionMode ?? "" });
        }
        List<TeamProfile> Missing() => [.. Defaults().Where(profile => !result.Any(item => item.Id == profile.Id))];
        // Read with the removed agent's profiles still in it: a list they made Custom stays one, and gains nothing agents may start.
        var custom = TeamModes.Of([.. result, .. Missing()], toolOf) == TeamModes.Custom;
        result.RemoveAll(profile => profile.Agent == BuiltInAgents.Removed);
        var added = Missing();
        // A saved list may gain any default agents may start; nothing saved, only a later one, the first defaults keeping theirs.
        bool Gained(TeamProfile profile) => profile.AllowSpawn && (saved is not null || LaterDefaults.Contains(profile.Id));
        if (custom)
            added = [.. added.Select(profile => Gained(profile) ? profile with { AllowSpawn = false } : profile)];
        result.AddRange(added);
        return result;
    }

    /// <summary>
    /// Defaults agents may start that SicTerm shipped after the first defaults (Claude Code · Ask and Codex · Ask): a configuration
    /// that reads as Custom never gains them, whether it saved a list of profiles or none.
    /// </summary>
    public static readonly IReadOnlyList<string> LaterDefaults = ["codex-read-only"];
}

/// <summary>
/// Settings → SicTeams → Mode: three presets of which profiles agents may start. Safe (Ask) lets them start only the Ask profiles
/// (Claude Code asks before each edit and command; Codex works unasked only inside its workspace sandbox and asks before leaving
/// it) and Codex · Read-only, whose sandbox refuses every write; Safe Auto adds the vetted ones that edit without asking (Claude Code · Auto-edit, Codex · Auto-edit, Antigravity ·
/// Auto-edit); Auto (walk away) adds Claude Code · Auto, Antigravity · Auto and Antigravity · Opus as well, so routine
/// commands run unasked too. OpenCode, Grok and Antigravity · Plan stay Manual only in every preset. The switches determine the
/// mode, which is Custom when no preset matches. Conversation consent, the permission ceiling and folder limits apply
/// in every mode. Only the user answers prompts a sub-agent shows.
/// </summary>
public static class TeamModes
{
    public const string SafeAsk = "safe-ask";
    public const string SafeAuto = "safe-auto";
    public const string Auto = "auto";
    public const string Custom = "custom";

    /// <summary>The presets a user picks from; Custom is only shown.</summary>
    public static readonly IReadOnlyList<string> Presets = [SafeAsk, SafeAuto, Auto];

    /// <summary>The profiles each preset lets agents start, by id; every other profile is Manual only.</summary>
    public static IReadOnlyList<string> Profiles(string mode) => mode switch
    {
        SafeAsk => ["claude-ask", "codex-ask", "codex-read-only"],
        SafeAuto => ["claude-ask", "codex-ask", "codex-read-only", "claude-auto-edit", "codex-auto", "agy-accept-edits"],
        Auto => ["claude-ask", "codex-ask", "codex-read-only", "claude-auto-edit", "claude-auto", "codex-auto", "agy-accept-edits", "agy-auto", "agy-opus"],
        _ => []
    };

    public static string Label(string mode) => mode switch
    {
        SafeAsk => "Safe (Ask)",
        SafeAuto => "Safe Auto",
        Auto => "Auto (walk away)",
        _ => "Custom"
    };

    /// <summary>
    /// One line on <paramref name="mode"/> alone, under Settings → SicTeams → Mode and beside each choice in the setup guide
    /// (December 21, 2026), short enough for one line in Settings at its default width; the whole account of every mode is
    /// <see cref="Details"/>, behind the (i) beside it.
    /// </summary>
    public static string Caption(string mode) => mode switch
    {
        SafeAsk => "Ask and Read-only profiles only.",
        SafeAuto => "Adds Auto-edit: file edits run unasked.",
        Auto => "Adds Auto: commands run unasked too.",
        _ => "Profiles set one by one."
    };

    /// <summary>Every mode in full, with what holds in all of them: the (i) under the Mode drop list.</summary>
    public const string Details =
        "Safe (Ask)\nAsk profiles and Codex Read-only only. Agents ask before edits or commands (Codex Ask works inside its sandbox and asks to leave it).\n\n" +
        "Safe Auto\nAdds Auto-edit profiles: edits files without asking (Codex Auto-edit stays inside its sandbox).\n\n" +
        "Auto (walk away)\nAlso adds full Auto profiles that run routine commands without asking.\n\n" +
        "In every mode, folders stay scoped and remaining prompts wait for you.";

    /// <summary>
    /// The preset <paramref name="profiles"/> are set to: the one whose profiles alone may be started by agents, each as SicTerm
    /// defines it (a default whose agent or options were changed is not vetted); <see cref="Custom"/> otherwise.
    /// </summary>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    public static string Of(IEnumerable<TeamProfile> profiles, Func<string, string?>? toolOf = null)
    {
        var allowed = profiles.Where(profile => profile.AllowSpawn).ToList();
        foreach (var mode in Presets)
        {
            var ids = Profiles(mode);
            if (allowed.Count == ids.Count && allowed.All(profile => Vetted(profile, ids, toolOf))) return mode;
        }
        return Custom;
    }

    /// <summary>
    /// The profiles with only <paramref name="mode"/>'s allowed to be started by agents; unchanged for Custom. A profile is turned
    /// on by a preset only while it is the built-in it is named after (<see cref="TeamProfiles.IsAsDefined"/>) and its agent still
    /// starts that built-in's tool (<paramref name="toolOf"/>): a saved profile under a preset's id that runs another agent, other
    /// options, or an agent id a settings file points at another tool, is turned off instead, so no preset vouches for it.
    /// </summary>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    public static List<TeamProfile> Apply(IEnumerable<TeamProfile> profiles, string mode, Func<string, string?>? toolOf = null) =>
        Presets.Contains(mode) ? profiles.Select(profile => profile with { AllowSpawn = Vetted(profile, Profiles(mode), toolOf) }).ToList() : profiles.ToList();

    /// <summary>
    /// The profiles as the consent question's Save as default leaves them: the presets' own built-ins set as <paramref name="mode"/> sets
    /// them, and every other profile's switch as it is. Grok, OpenCode, Antigravity · Plan and custom profiles are in no preset, and a
    /// ceiling saved in passing says nothing of them. Picking a mode in Settings is <see cref="Apply"/>, which turns them off.
    /// </summary>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    public static List<TeamProfile> ApplyKeepingOthers(IEnumerable<TeamProfile> profiles, string mode, Func<string, string?>? toolOf = null) =>
        Presets.Contains(mode) ? [.. profiles.Select(profile => InPresets(profile, toolOf) ? profile with { AllowSpawn = Profiles(mode).Contains(profile.Id) } : profile)] : [.. profiles];

    /// <summary>
    /// The preset the presets' own built-ins are set to, whatever other profiles agents may start; <see cref="Custom"/> when they match
    /// none, or none of them is there. <see cref="Of"/> is Custom as soon as one other profile is on.
    /// </summary>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    public static string OfPresetProfiles(IEnumerable<TeamProfile> profiles, Func<string, string?>? toolOf = null)
    {
        var own = profiles.Where(profile => InPresets(profile, toolOf)).ToList();
        return own.Count == 0 ? Custom : Presets.FirstOrDefault(mode => own.All(profile => profile.AllowSpawn == Profiles(mode).Contains(profile.Id))) ?? Custom;
    }

    /// <summary>Whether a preset decides <paramref name="profile"/>'s switch: one of its built-ins, which the consent question does not show as custom.</summary>
    private static bool InPresets(TeamProfile profile, Func<string, string?>? toolOf) =>
        Presets.Any(mode => Profiles(mode).Contains(profile.Id)) && Vouched(profile, toolOf) && TeamTiers.Level(profile) != TeamLevel.Custom;

    /// <summary>Whether <paramref name="profile"/> is one of <paramref name="ids"/>, as SicTerm defines it, on the tool SicTerm gives it.</summary>
    private static bool Vetted(TeamProfile profile, IReadOnlyList<string> ids, Func<string, string?>? toolOf) => ids.Contains(profile.Id) && Vouched(profile, toolOf);

    /// <summary>
    /// Whether SicTerm vouches for <paramref name="profile"/> by its id: it is the built-in it is named after
    /// (<see cref="TeamProfiles.IsAsDefined"/>) and its agent still starts that built-in's tool (<paramref name="toolOf"/>). A preset
    /// and an allow list given by id turn on only such a profile.
    /// </summary>
    public static bool Vouched(TeamProfile profile, Func<string, string?>? toolOf = null) =>
        TeamProfiles.IsAsDefined(profile) && (toolOf is null ? profile.Agent : toolOf(profile.Agent)) == profile.OwnAgent;
}

public enum TeamLevel { ReadOnly, Ask, AutoEdit, Auto, Custom }

/// <summary>The highest built-in level a directing conversation may start. Custom profiles require separate consent.</summary>
public static class TeamTiers
{
    public const string ReadOnly = "read-only", Ask = "ask", AutoEdit = "auto-edit", Auto = "auto";

    public static IReadOnlyList<string> Choices { get; } = [ReadOnly, Ask, AutoEdit, Auto];

    /// <summary>
    /// The ceiling in one sentence, as the consent question shows it under the choice. A ceiling never raises a request
    /// (<see cref="Resolve"/>), and what each profile does without asking is its own line there (<see cref="Unasked"/>). Read-only
    /// starts only a profile whose sandbox refuses every write (today Codex · Read-only); an agent with none refuses.
    /// </summary>
    public static string Label(string tier) => tier switch
    {
        ReadOnly => "Only profiles that cannot change workspace files start.",
        AutoEdit => "File edits run without asking; commands follow each agent's own rules.",
        Auto => "Edits and commands run without asking.",
        _ => "Each agent asks by its own rules; Codex edits inside its sandbox without asking."
    };

    /// <summary>The short name, as a caption says it.</summary>
    public static string ShortLabel(string tier) => tier switch { ReadOnly => "Read-only", AutoEdit => "Auto-edit", Auto => "Auto", _ => "Ask" };

    /// <summary>
    /// The Settings → SicTeams preset a tier is saved as; null for Read-only, which no preset matches (Safe (Ask) would also let
    /// agents start Claude Code · Ask and Codex · Ask), so it is never saved as the default.
    /// </summary>
    public static string? ModeOf(string tier) => tier switch
    {
        ReadOnly => null, AutoEdit => TeamModes.SafeAuto, Auto => TeamModes.Auto, _ => TeamModes.SafeAsk
    };

    /// <summary>
    /// The profiles a first question previews and a start resolves against: <paramref name="profiles"/> as they are, or, when the
    /// ceiling is to be saved as the default (<paramref name="saveAsDefault"/>), as the save will leave them
    /// (<see cref="TeamModes.ApplyKeepingOthers"/>), so what the question shows is what starts once it is saved. A tier with no preset
    /// (Read-only) is never saved, so its list is the profiles as they are.
    /// </summary>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    public static List<TeamProfile> Effective(IEnumerable<TeamProfile> profiles, string tier, bool saveAsDefault, Func<string, string?>? toolOf = null) =>
        saveAsDefault && ModeOf(tier) is { } mode ? TeamModes.ApplyKeepingOthers(profiles, mode, toolOf) : [.. profiles];

    /// <summary>The highest built-in level <paramref name="tier"/> lets start; an unknown word is Ask.</summary>
    public static TeamLevel Ceiling(string tier) => tier switch
    {
        ReadOnly => TeamLevel.ReadOnly, AutoEdit => TeamLevel.AutoEdit, Auto => TeamLevel.Auto, _ => TeamLevel.Ask
    };

    /// <summary>
    /// The tier the question starts on: the mode's, or for Custom the one the requested profile already runs at, so leaving the
    /// choice as it is starts what the lead asked for.
    /// </summary>
    public static string Of(string mode, TeamProfile requested) => mode switch
    {
        TeamModes.Auto => Auto,
        TeamModes.SafeAuto => AutoEdit,
        TeamModes.SafeAsk => Ask,
        _ => Level(requested) switch { TeamLevel.Auto => Auto, TeamLevel.AutoEdit => AutoEdit, TeamLevel.ReadOnly => ReadOnly, _ => Ask }
    };

    /// <summary>
    /// The tier a first question opens on, with no approval that holds: the ceiling the presets' own profiles are set to
    /// (<see cref="TeamModes.OfPresetProfiles"/>), so one saved as the default is the default whatever other profiles are on, and never
    /// below the requested profile's own level, so leaving the choice as it is starts what the lead asked for.
    /// </summary>
    /// <param name="profiles">Every profile, never a host's alone (<see cref="TeamProfiles.On"/>): with Antigravity's left out, a list that turns
    /// them all off would read as Auto.</param>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    public static string Opening(IEnumerable<TeamProfile> profiles, TeamProfile requested, Func<string, string?>? toolOf = null)
    {
        var own = Of(TeamModes.Custom, requested);
        var saved = Of(TeamModes.OfPresetProfiles(profiles, toolOf), requested);
        return Ceiling(saved) > Ceiling(own) ? saved : own;
    }

    /// <summary>
    /// Every switch Save as default would change at <paramref name="tier"/>, by the profiles' names, for the question to say before it is
    /// answered; null when it changes none.
    /// </summary>
    /// <param name="profiles">Every profile, as the save sets them: those of other hosts and of agents the question does not show too.</param>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    public static string? SaveNote(IReadOnlyList<TeamProfile> profiles, string tier, Func<string, string?>? toolOf = null)
    {
        var changed = profiles.Zip(Effective(profiles, tier, saveAsDefault: true, toolOf)).Where(pair => pair.First.AllowSpawn != pair.Second.AllowSpawn).Select(pair => pair.Second).ToList();
        string? Said(string verb, bool on) => changed.Where(profile => profile.AllowSpawn == on).Select(profile => profile.NameAndMode).ToList() is { Count: > 0 } names ? verb + " " + string.Join(", ", names) : null;
        return changed.Count == 0 ? null : "Save as default " + string.Join("; ", new[] { Said("turns on", true), Said("turns off", false) }.OfType<string>()) + ".";
    }

    /// <summary>
    /// Why nothing starts for <paramref name="requested"/> under <paramref name="tier"/>, where <see cref="Resolve"/> gives null: a custom
    /// profile under Read-only, one that nothing stands in for (<see cref="NoStandIn"/>), or an agent with nothing low enough. The first two
    /// hold though the agent has another profile the ceiling covers.
    /// </summary>
    public static string Refusal(TeamProfile requested, string tier, string agentName, string? tool = null)
    {
        var level = Level(requested, tool);
        if (level == TeamLevel.Custom) return $"{TeamProfiles.FullName(requested, agentName)} is a custom profile. {ShortLabel(tier)} starts only built-in profiles.";
        if (NoStandIn.Contains(requested.Id))
            return $"{TeamProfiles.FullName(requested, agentName)} starts only under {LevelLabel(level)}. A profile that edits files is never started in its place.";
        return $"{agentName} has no built-in profile at or below {ShortLabel(tier)}.";
    }

    /// <summary>
    /// What both consent questions say when <paramref name="tier"/> starts <paramref name="starts"/> in place of the profile the lead
    /// asked for; null when it starts as asked.
    /// </summary>
    public static string? Lowered(TeamProfile requested, TeamProfile starts, string agentName, string tier) => requested.Id == starts.Id ? null
        : $"{TeamProfiles.FullName(requested, agentName)} was requested; the {ShortLabel(tier)} ceiling lowers it.";

    private static readonly Dictionary<string, TeamProfile> BuiltIns = TeamProfiles.Defaults().ToDictionary(profile => profile.Id);

    // The switch controls eligibility independently. Even a model change makes a profile custom.
    public static TeamLevel Level(TeamProfile profile, string? tool = null)
    {
        if (tool is not null && tool != profile.OwnAgent) return TeamLevel.Custom;
        if (!BuiltIns.TryGetValue(profile.Id, out var known) || known.Agent != profile.OwnAgent || known.Name != profile.Name || known.PermissionMode != profile.PermissionMode
            || !known.Arguments.SequenceEqual(profile.Arguments)) return TeamLevel.Custom;
        return profile.Id switch
        {
            // Codex's read-only sandbox refuses every write, whatever it is asked to do.
            "codex-read-only" => TeamLevel.ReadOnly,
            "claude-ask" or "codex-ask" or "grok-default" => TeamLevel.Ask,
            "claude-auto-edit" or "codex-auto" or "agy-accept-edits" or "grok-auto-edit" => TeamLevel.AutoEdit,
            // OpenCode's default can run commands without asking. Antigravity's plan mode is a workflow,
            // not a sandbox, so it counts as Auto and no lower ceiling starts it.
            "claude-auto" or "agy-auto" or "agy-opus" or "agy-plan" or "grok-auto" or "opencode-default" or "opencode-auto" => TeamLevel.Auto,
            _ => TeamLevel.Custom
        };
    }

    public static string LevelLabel(TeamLevel level) => level switch
    {
        TeamLevel.ReadOnly => "Read-only", TeamLevel.AutoEdit => "Auto-edit", _ => level.ToString()
    };

    /// <summary>
    /// The profile a request starts as under <paramref name="tier"/>: the request itself when it is at or below the ceiling, or
    /// else the highest built-in of the same agent at or below it that agents may start (<see cref="TeamProfile.AllowSpawn"/>);
    /// null when none fits. A Manual only profile is never put in a request's place, and a request with nothing to put in its
    /// place under the ceiling (Claude Code under Read-only, say) is refused rather than started higher. A profile that does
    /// another kind of work (<see cref="NoStandIn"/>: Antigravity · Plan) is refused below its level rather than replaced by one
    /// that does. A custom profile passes Ask, Auto-edit and Auto, and still needs its own tick in the consent dialog; Read-only
    /// refuses it, since nothing vouches that its options cannot change workspace files.
    /// </summary>
    public static TeamProfile? Resolve(TeamProfile requested, string tier, IReadOnlyList<TeamProfile> profiles, string? tool = null)
    {
        var ceiling = Ceiling(tier);
        var level = Level(requested, tool);
        if (level == TeamLevel.Custom) return ceiling == TeamLevel.ReadOnly ? null : requested;
        if (level <= ceiling) return requested;
        if (NoStandIn.Contains(requested.Id)) return null;
        return profiles.Where(item => item.AllowSpawn && item.Agent == requested.Agent && Level(item, tool) <= ceiling)
            .MaxBy(item => Level(item, tool));
    }

    /// <summary>
    /// Built-ins a ceiling never replaces with a lower profile of their agent: Antigravity · Plan plans, and Antigravity · Auto-edit,
    /// the only lower one, edits, so a planner asked for is refused below Auto rather than started as an editor.
    /// </summary>
    public static readonly IReadOnlyList<string> NoStandIn = ["agy-plan"];

    /// <summary>
    /// What <paramref name="profile"/> does without asking, as one line of the consent question; null for a custom profile of
    /// Claude Code or Antigravity, whose options say more than a level. Codex with <c>on-request</c> (or no approval option) in
    /// the workspace-write sandbox (codex-ask) works without asking inside the sandbox and asks before leaving it. Codex with
    /// <c>--ask-for-approval never</c> (codex-auto) never asks, so anything outside its sandbox fails; in the read-only sandbox
    /// (codex-read-only) it reads and runs read-only commands and cannot change workspace files. Antigravity · Plan is described
    /// as the workflow it is, never as asking.
    /// </summary>
    /// <param name="tool">The tool the profile's agent starts (<see cref="AgentDefinition.ToolId"/>); null takes the agent id as its tool.</param>
    public static string? Unasked(TeamProfile profile, string? tool = null)
    {
        tool ??= profile.OwnAgent;
        if (tool == "opencode") return profile.Arguments.Contains("--auto")
            ? "OpenCode approves edits and commands automatically."
            : "OpenCode can edit files and run commands without asking under its configured permissions.";
        if (tool == "grok") return GrokUnasked(TeamProfile.OptionValue(profile.Arguments, "--permission-mode"));
        var name = tool == "agy" ? "Antigravity" : "Claude Code";
        if (tool == "agy" && Level(profile, tool) != TeamLevel.Custom && TeamProfile.OptionValue(profile.Arguments, "--mode") == "plan")
            return "Antigravity plans before it works. Plan mode is a workflow, not a sandbox, so edits and commands can run without asking.";
        if (tool is "claude" or "agy") return Level(profile, tool) switch
        {
            TeamLevel.Ask => name + " asks before edits and commands.",
            TeamLevel.AutoEdit => name + " edits files and runs basic file commands without asking.",
            TeamLevel.Auto => name + " runs edits and routine commands without asking.",
            _ => null
        };
        if (tool != "codex") return null;
        var approval = TeamProfile.OptionValue(profile.Arguments, "--ask-for-approval", "-a");
        var sandbox = TeamProfile.OptionValue(profile.Arguments, "--sandbox", "-s");
        if (approval is null or "on-request" && sandbox == "workspace-write")
            return "Codex works without asking inside its workspace sandbox and asks before leaving it.";
        if (approval != "never") return null;
        return sandbox switch
        {
            "workspace-write" => "Codex works without asking inside its workspace sandbox and never asks, so anything outside the sandbox fails.",
            "read-only" => "Codex reads files and runs read-only commands without asking, inside its read-only sandbox. It cannot change workspace files.",
            null => "Codex runs edits and commands without asking.",
            _ => "Codex runs edits and commands without asking (sandbox " + sandbox + ")."
        };
    }

    /// <summary>
    /// What Grok does without asking in <paramref name="mode"/>. In every mode it runs what its own allow rules, remembered
    /// approvals and read-only tools permit unasked, so no Grok profile is described as asking before every action.
    /// </summary>
    private static string GrokUnasked(string? mode) => mode switch
    {
        "acceptEdits" => "Grok edits files without asking, and runs whatever its own settings and remembered approvals allow.",
        "auto" => "Grok decides for itself which actions run without asking.",
        "plan" => "Grok plans without editing, and runs whatever its own settings and remembered approvals allow.",
        _ => "Grok runs whatever its own settings, remembered approvals and read-only tools allow without asking, and asks about the rest."
    };
}
