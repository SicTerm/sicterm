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
    /// What Settings calls it: its name, the permission mode unless the name already ends with it (the defaults' names do, two of them
    /// with the level the mode counts as after it), and the model its options ask for, if any.
    /// </summary>
    public string Label => Model is { } model ? NameAndMode + " · " + model : NameAndMode;

    /// <summary>The profile label where the launch model is shown separately.</summary>
    public string NameAndMode => PermissionMode is { Length: > 0 } mode && !Name.TrimEnd().EndsWith(mode, StringComparison.OrdinalIgnoreCase)
        && !Name.TrimEnd().EndsWith(mode + " (Auto)", StringComparison.OrdinalIgnoreCase) ? Name + " · " + mode : Name;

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
    /// The profiles SicTerm offers before the user defines any. Agents may ask for every one of them (<see cref="TeamProfile.AllowSpawn"/>);
    /// what one may do unasked is its level (<see cref="TeamTiers.Level"/>), and the permission ceiling the user allows in the consent question
    /// decides whether it starts, so none starts above the ceiling the user allowed. Switched off in Settings it is Manual only, refused
    /// before any question. OpenCode 2.5.1 has no flag that makes it ask
    /// before each edit or command. OpenCode with no options ran a shell command that wrote a file without asking (December 16,
    /// 2026), and <c>--auto</c> approves even what it would ask about. So both count as Auto. Codex's
    /// Ask is <c>--ask-for-approval on-request</c> in the workspace-write sandbox: it edits and runs routine commands inside the
    /// sandbox without asking and asks before leaving it (<see cref="TeamTiers.Unasked"/> says so). Antigravity has no Ask: its
    /// Auto-edit is <c>--mode accept-edits</c> and its Auto <c>--mode auto</c>. Claude Code's Auto-edit is
    /// <c>--permission-mode acceptEdits</c>, which approves file edits and basic file commands and asks before other commands (choices in Claude Code 2.1.351's
    /// --help, December 16, 2026: acceptEdits, auto, bypassPermissions, manual, dontAsk, plan; <c>default</c> is still accepted).
    /// Claude Code's Auto is <c>--permission-mode auto</c>, which approves routine actions after Claude Code's own safety check
    /// and still asks about the rest; never <c>bypassPermissions</c>. Claude Code 2.1.353 offers auto only where it is available
    /// to that session (its Shift+Tab cycle says so, December 18, 2026).
    /// Grok's three run in the permission mode their option names, always given once (a Grok started with none may begin in Auto);
    /// even its default mode runs what Grok's own allow rules, remembered approvals and read-only tools permit without asking, which
    /// the consent question says (Grok 2.0.25's permissions guide, December 19, 2026).
    /// Codex · Read-only is <c>--sandbox read-only --ask-for-approval never</c>: it reads files and runs read-only commands unasked,
    /// never asks, and its sandbox refuses every write to the workspace, so it alone starts under Read-only.
    /// Antigravity · Plan is <c>--mode plan</c>, a planning workflow and not a sandbox: it is
    /// counted as Auto (<see cref="TeamTiers.Level"/>), so no lower ceiling ever starts it. Claude Code and OpenCode have
    /// no Read-only profile yet, and Grok none on Windows, where its sandbox is not enforced (Grok 2.0.25's sandbox guide).
    /// A name ends with the profile's level, in the words every setting has for it; the two whose mode is a word of its agent's own, Plan and
    /// Configured, say that word and then the level (<see cref="FormerNames"/> has what they were called before).
    /// </summary>
    public static IReadOnlyList<TeamProfile> Defaults() =>
    [
        new("agy-accept-edits", "Antigravity · Auto-edit", "agy", ["--mode", "accept-edits"], "Auto-edit", true),
        new("agy-auto", "Antigravity · Auto", "agy", ["--mode", "auto"], "Auto", true),
        new("agy-opus", "Antigravity · Opus 5.5 · Auto", "agy", ["--mode", "auto", "--model", "claude-opus-5-5-high"], "Auto", true),
        new("agy-plan", "Antigravity · Plan (Auto)", "agy", ["--mode", "plan"], "Plan", true),
        new("claude-ask", "Claude Code · Ask", "claude", ["--permission-mode", "default"], "Ask", true),
        new("claude-auto-edit", "Claude Code · Auto-edit", "claude", ["--permission-mode", "acceptEdits"], "Auto-edit", true),
        new("claude-auto", "Claude Code · Auto", "claude", ["--permission-mode", "auto"], "Auto", true),
        new("codex-ask", "Codex · Ask", "codex", ["--ask-for-approval", "on-request", "--sandbox", "workspace-write"], "Ask", true),
        new("codex-auto", "Codex · Auto-edit", "codex", ["--ask-for-approval", "never", "--sandbox", "workspace-write"], "Auto-edit", true),
        new("codex-read-only", "Codex · Read-only", "codex", ["--sandbox", "read-only", "--ask-for-approval", "never"], "Read-only", true),
        new("grok-default", "Grok · Ask", "grok", ["--permission-mode", "default"], "Ask", true),
        new("grok-auto-edit", "Grok · Auto-edit", "grok", ["--permission-mode", "acceptEdits"], "Auto-edit", true),
        new("grok-auto", "Grok · Auto", "grok", ["--permission-mode", "auto"], "Auto", true),
        new("opencode-default", "OpenCode · Configured (Auto)", "opencode", [], "Configured", true),
        new("opencode-auto", "OpenCode · Auto", "opencode", ["--auto"], "Auto", true),
    ];

    /// <summary>
    /// The YOLO profiles: each starts its agent with every permission question off and no sandbox (<see cref="YoloLaunch"/>). They are there only while YOLO mode is on in
    /// Settings (<see cref="State.AppPreferences.AllowYoloMode"/>); with it off, <see cref="Merge"/> leaves every one out, and <see cref="TeamPolicy.Spawn"/> refuses it by its id.
    /// OpenCode has none: its Auto is already the widest it has.
    /// </summary>
    public static IReadOnlyList<TeamProfile> Yolo() => [.. new[] { ("agy", "Antigravity"), ("claude", "Claude Code"), ("codex", "Codex"), ("grok", "Grok") }
        .Select(agent => new TeamProfile(agent.Item1 + YoloSuffix, agent.Item2 + " · " + YoloLaunch.Name, agent.Item1, [.. YoloLaunch.Flags(agent.Item1)!], YoloLaunch.Name, true))];

    private const string YoloSuffix = "-yolo";

    private static readonly HashSet<string> YoloIds = new(Yolo().Select(profile => profile.Id), StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="id"/> is that of one of <see cref="Yolo"/>, as SicTerm defines it or changed by the user: with YOLO off no profile of that id is there. Another profile
    /// of the user's is none, whatever its id ends with.
    /// </summary>
    public static bool IsYolo(string? id) => id is not null && YoloIds.Contains(id);

    /// <summary>
    /// Whether <paramref name="profile"/> is one of <see cref="Yolo"/> as SicTerm defines it, its name, permission mode, agent and every option, on <paramref name="tool"/>
    /// (<see cref="TeamLevel.Yolo"/>): what the consent question shows as YOLO, and the only one that is started without a sandbox SicTerm would else insist on. One changed in
    /// any of them is a custom profile, and starts nothing while it keeps an option that turns the questions or the sandbox off (<see cref="TeamLaunch.ChangedYolo"/>).
    /// </summary>
    public static bool StartsYolo(TeamProfile profile, string tool) => TeamTiers.Level(profile, tool) == TeamLevel.Yolo;

    /// <summary>Every profile SicTerm defines: <see cref="Defaults"/> and <see cref="Yolo"/>.</summary>
    internal static IReadOnlyList<TeamProfile> Known { get; } = [.. Defaults(), .. Yolo()];

    /// <summary>The name and permission mode a built-in had before 0.9.82, by its id, where it has others now.</summary>
    private static readonly Dictionary<string, (string Name, string Mode)> FormerNames = new(StringComparer.Ordinal)
    {
        ["agy-plan"] = ("Antigravity · Plan", "Plan"), ["grok-default"] = ("Grok · Default", "Default"), ["opencode-default"] = ("OpenCode · Default", "Default")
    };

    /// <summary>Whether <paramref name="mode"/> is the permission mode of the built-in <paramref name="known"/>, as it is called now or was before.</summary>
    internal static bool HasMode(TeamProfile known, string mode) => known.PermissionMode == mode || FormerNames.TryGetValue(known.Id, out var former) && former.Mode == mode;

    /// <summary>
    /// <paramref name="profile"/> under the name and mode its built-in has now, where it was saved under both of those it had before and is that built-in otherwise, to the
    /// agent and every option: a settings file from an earlier SicTerm has no custom profile only because SicTerm renamed its own. One whose agent, options, name or
    /// mode the user changed is left as it is, and so is one with the name of before and the mode of now, or the other way round, which no SicTerm wrote.
    /// </summary>
    internal static TeamProfile Renamed(TeamProfile profile)
    {
        if (!FormerNames.TryGetValue(profile.Id, out var former) || (profile.Name, profile.PermissionMode) != former || !IsAsDefined(profile)) return profile;
        var known = Defaults().First(item => item.Id == profile.Id);
        return profile with { Name = known.Name, PermissionMode = known.PermissionMode };
    }

    /// <summary>
    /// Whether <paramref name="profile"/> is one of <see cref="Defaults"/> or <see cref="Yolo"/> with the agent and options SicTerm gives it (the switch
    /// and name aside). With <paramref name="anyModel"/>, a model the user added (<c>--model</c> or <c>-m</c>) is set aside too:
    /// it picks the model, never what the agent may do unasked.
    /// </summary>
    public static bool IsAsDefined(TeamProfile profile, bool anyModel = false)
    {
        if (Known.FirstOrDefault(item => item.Id == profile.Id) is not { } known || known.Agent != profile.OwnAgent) return false;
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
            else if (HostTools.Contains(profile.Agent) && Known.Any(item => item.Id == profile.Id && item.Agent == profile.Agent)
                && agents.FirstOrDefault(agent => agent.RunsOn == host && agent.ToolId == profile.Agent) is { } own)
                there.Add(profile with { Agent = own.Id, DefinedFor = profile.Agent });
        }
        return there;
    }

    private static IEnumerable<TeamProfile> Ordered(IEnumerable<TeamProfile> profiles) =>
        [.. profiles.OrderBy(profile => Array.IndexOf(AgentOrder, profile.OwnAgent) is var rank and >= 0 ? rank : AgentOrder.Length)
            .ThenBy(profile => AgentOrder.Contains(profile.OwnAgent) ? "" : profile.Agent, StringComparer.Ordinal)];

    /// <summary>
    /// The profiles on <paramref name="host"/> that can start there as Settings → Agents is now: those whose agent there is on, which one not
    /// found yet is not, and can be a sub-agent. What ls says agents may start goes by it, so a profile of an agent that is not
    /// installed is not offered, and is as soon as its agent is found. Nor is a YOLO profile that starts nothing as the user changed it (<see cref="TeamLaunch.ChangedYolo"/>).
    /// </summary>
    public static HashSet<string> Ready(HostTarget host, IEnumerable<TeamProfile> profiles, IReadOnlyList<AgentDefinition> agents) =>
        On(host, profiles, agents).Where(profile => agents.FirstOrDefault(agent => agent.Id == profile.Agent) is { IsOn: true } agent && AgentAdapters.Of(agent).CanBeChild && TeamLaunch.ChangedYolo(agent.ToolId, profile) is null)
            .Select(profile => profile.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// What ls says of each profile, by id: whether agents may start it, and the hosts it can start on, as <paramref name="caller"/> reaches them
    /// (<see cref="TeamPolicy.Reaches"/>) and its agent on each is on (<see cref="Ready"/>). Off on Windows and on in a distribution, or the other way round, it may be
    /// started, on the one it is on alone. With no distribution on (<paramref name="choices"/> empty) the only host is this PC, and none is named.
    /// </summary>
    public static Dictionary<string, (bool MayStart, IReadOnlyList<HostTarget>? Hosts)> Starts(HostTarget caller, IReadOnlyList<HostTarget> choices, IReadOnlyList<TeamProfile> profiles, IReadOnlyList<AgentDefinition> agents)
    {
        var ready = (choices.Count > 0 ? choices : [HostTarget.Local]).Where(host => TeamPolicy.Reaches(caller, host)).Select(host => (Host: host, Ids: Ready(host, profiles, agents))).ToList();
        return profiles.ToDictionary(profile => profile.Id, profile =>
        {
            List<HostTarget> on = [.. ready.Where(entry => entry.Ids.Contains(profile.Id)).Select(entry => entry.Host)];
            return (profile.AllowSpawn && on.Count > 0, choices.Count > 0 && ready.Count > 0 ? (IReadOnlyList<HostTarget>?)on : null);
        }, StringComparer.Ordinal);
    }

    /// <summary>
    /// <paramref name="profiles"/> as the settings keep them: null while they are the defaults as SicTerm defines them, every one on, and nothing else, so that a file with no
    /// change of the user's has no list. An earlier SicTerm knows no default ceiling and reads a mode from the list: with none it is at Ask, where a list with every
    /// default on would be Auto. Any switch turned off, option or name changed, or profile added keeps the whole list, and so does an agent id that starts
    /// another tool (<paramref name="toolOf"/>), whose profiles null would turn off. The order counts only among one agent's profiles, where it is what
    /// a ceiling picks by. A YOLO profile that is as it would be anyway (<see cref="YoloAsShipped"/>) is never written, so no earlier SicTerm finds one it may start.
    /// </summary>
    public static List<TeamProfile>? ToSave(List<TeamProfile>? profiles, Func<string, string?>? toolOf = null)
    {
        if (profiles is null) return null;
        static bool Same(TeamProfile saved, TeamProfile known) => saved.Arguments.SequenceEqual(known.Arguments) && saved with { Arguments = known.Arguments } == known;
        var shipped = YoloAsShipped(toolOf);
        if (profiles.Any(profile => shipped.Any(item => Same(profile, item)))) profiles = [.. profiles.Where(profile => !shipped.Any(item => Same(profile, item)))];
        var (saved, known) = (Presented(profiles), Presented(Defaults()));
        return saved.Count == known.Count && saved.Zip(known).All(pair => Same(pair.First, pair.Second)) && saved.All(profile => TeamModes.Vouched(profile, toolOf)) ? null : profiles;
    }

    /// <summary>
    /// The saved profiles, cleaned (a malformed id, a missing agent, a repeated id or one of <see cref="BuiltInAgents.Removed"/> is dropped), and every default whose id is
    /// then not among them; null saves the defaults alone. A default the user changed keeps the user's version, and every saved switch is kept.
    /// A default added to a saved list (one SicTerm shipped after the list was saved) arrives Manual only: a list with the user's own
    /// switches never gains a profile agents may start. With nothing saved (null) agents may start every default SicTerm vouches for
    /// (<see cref="TeamModes.Vouched"/>); one whose agent id a settings file points at another tool is Manual only, except the two that
    /// always were on (<see cref="FirstDefaults"/>). A list saved before the default ceiling was a setting is read once by <see cref="Adopt"/>.
    /// </summary>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    /// <param name="yolo">
    /// Whether YOLO mode is on (<see cref="State.AppPreferences.AllowYoloMode"/>). Without it no profile with a YOLO id is there (<see cref="IsYolo"/>). With it, those the list lacks
    /// are on (<see cref="YoloAsShipped"/>): turning YOLO on is the user's word for them. What is to be saved again is read with it whichever way the switch is, so that a switch or a
    /// change of the user's is kept while YOLO is off.
    /// </param>
    public static List<TeamProfile> Merge(IEnumerable<TeamProfile>? saved, Func<string, string?>? toolOf = null, bool yolo = false)
    {
        List<TeamProfile> result;
        if (saved is null) result = [.. Defaults().Select(profile => TeamModes.Vouched(profile, toolOf) || FirstDefaults.Contains(profile.Id) ? profile : profile with { AllowSpawn = false })];
        else
        {
            result = Cleaned(saved);
            result.RemoveAll(profile => profile.Agent == BuiltInAgents.Removed);
            result.AddRange([.. Missing(result).Select(profile => profile with { AllowSpawn = false })]);
        }
        if (!yolo) result.RemoveAll(profile => IsYolo(profile.Id));
        else result.AddRange([.. YoloAsShipped(toolOf).Where(profile => !result.Any(item => item.Id == profile.Id))]);
        return result;
    }

    /// <summary>The YOLO profiles as they are while YOLO mode is on and the user changed none: agents may start each whose agent id starts the tool SicTerm gives it.</summary>
    private static List<TeamProfile> YoloAsShipped(Func<string, string?>? toolOf) => [.. Yolo().Select(profile => profile with { AllowSpawn = TeamModes.Vouched(profile, toolOf) })];

    private static List<TeamProfile> Cleaned(IEnumerable<TeamProfile> saved)
    {
        var result = new List<TeamProfile>();
        foreach (var profile in saved)
        {
            if (profile is null || !IsWellFormedId(profile.Id) || string.IsNullOrWhiteSpace(profile.Agent) || result.Any(item => item.Id == profile.Id)) continue;
            result.Add(Renamed(profile with { Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name, Arguments = profile.Arguments ?? [], PermissionMode = profile.PermissionMode ?? "" }));
        }
        return result;
    }

    private static List<TeamProfile> Missing(List<TeamProfile> profiles) => [.. Defaults().Where(profile => !profiles.Any(item => item.Id == profile.Id))];

    /// <summary>The defaults agents could start from the first: a configuration with nothing saved keeps them on whatever tool their agent id starts.</summary>
    private static readonly IReadOnlyList<string> FirstDefaults = ["claude-ask", "codex-ask"];

    /// <summary>
    /// Takes up settings from before the default ceiling was one of them (0.9.81 and earlier), once: until then the mode was read from the
    /// profiles' switches. A list that is one of the modes, each profile as SicTerm defines it and on its own tool
    /// (<see cref="TeamModes.Of"/>), gives that mode's ceiling, and SicTerm's own profiles are turned on in it, since only the mode had
    /// them off. Any other list is the user's own: every switch stays, and the ceiling is the one its questions opened on
    /// (<see cref="TeamModes.OfPresetProfiles"/>), else Ask. Nothing saved is Ask. From then on
    /// <see cref="State.AppPreferences.TeamDefaultCeiling"/> is there, and no switch is read as a mode or changed here again. A list that is nothing but the
    /// defaults is let go either way (<see cref="ToSave"/>).
    /// </summary>
    /// <returns>Whether saved profiles were taken up or let go, so the settings are to be saved.</returns>
    public static bool Adopt(State.AppPreferences preferences, Func<string, string?>? toolOf = null)
    {
        if (preferences.TeamDefaultCeiling is { } word)
        {
            // A mode's word of before is the level it stood for.
            preferences.TeamDefaultCeiling = TeamTiers.CeilingOf(word, preferences.AllowYoloMode);
            if (preferences.TeamProfiles is not { } kept || ToSave(Merge(kept, toolOf, yolo: true), toolOf) is not null) return false;
            preferences.TeamProfiles = null;
            return true;
        }
        if (preferences.TeamProfiles is not { } saved) { preferences.TeamDefaultCeiling = TeamTiers.Ask; return false; }
        var read = Cleaned(saved);
        // As those versions read it: a removed agent's profiles among them, and a default the list lacked on where it was by default.
        var mode = TeamModes.Of([.. read, .. Missing(read).Select(profile => profile with { AllowSpawn = TeamModes.Profiles(TeamModes.SafeAsk).Contains(profile.Id) })], toolOf);
        if (mode == TeamModes.Custom)
        {
            var own = Merge(saved, toolOf, yolo: true);
            mode = TeamModes.OfPresetProfiles(own, toolOf);
            if (ToSave(own, toolOf) is null) preferences.TeamProfiles = null;
        }
        else preferences.TeamProfiles = ToSave([.. Merge(saved, toolOf, yolo: true).Select(profile => TeamModes.Vouched(profile, toolOf) && TeamTiers.Level(profile) != TeamLevel.Custom ? profile with { AllowSpawn = true } : profile)], toolOf);
        preferences.TeamDefaultCeiling = TeamTiers.CeilingOf(mode);
        return true;
    }
}

/// <summary>
/// The modes of 0.9.81 and earlier, each a set of the profiles' switches: read in settings saved then (<see cref="TeamProfiles.Adopt"/>), and their words
/// still taken where a mode is given by one (<see cref="TeamTiers.CeilingOf"/>). None is shown any more: Settings → SicTeams → Mode is the default access
/// level by the same names as everywhere else (<see cref="TeamTiers"/>).
/// </summary>
public static class TeamModes
{
    public const string SafeAsk = "safe-ask";
    public const string SafeAuto = "safe-auto";
    public const string Auto = "auto";
    /// <summary>Switches that were none of the three.</summary>
    public const string Custom = "custom";

    public static readonly IReadOnlyList<string> Presets = [SafeAsk, SafeAuto, Auto];

    /// <summary>The profiles each mode let agents start until 0.9.81, by id; every other was Manual only.</summary>
    public static IReadOnlyList<string> Profiles(string mode) => mode switch
    {
        SafeAsk => ["claude-ask", "codex-ask", "codex-read-only"],
        SafeAuto => ["claude-ask", "codex-ask", "codex-read-only", "claude-auto-edit", "codex-auto", "agy-accept-edits"],
        Auto => ["claude-ask", "codex-ask", "codex-read-only", "claude-auto-edit", "claude-auto", "codex-auto", "agy-accept-edits", "agy-auto", "agy-opus"],
        _ => []
    };

    /// <summary>
    /// The mode <paramref name="profiles"/> were saved in until 0.9.81: the one whose profiles alone may be started by agents, each as SicTerm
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
    /// The mode the modes' own built-ins were set to until 0.9.81, whatever other profiles agents may start: the ceiling a question opened
    /// on then. <see cref="Custom"/> when they match none, or none of them is there. <see cref="Of"/> is Custom as soon as one other profile is on.
    /// </summary>
    /// <param name="toolOf">The tool an agent id starts (<see cref="AgentDefinition.ToolId"/>); null takes every agent id as its own tool.</param>
    public static string OfPresetProfiles(IEnumerable<TeamProfile> profiles, Func<string, string?>? toolOf = null)
    {
        var own = profiles.Where(profile => InPresets(profile, toolOf)).ToList();
        return own.Count == 0 ? Custom : Presets.FirstOrDefault(mode => own.All(profile => profile.AllowSpawn == Profiles(mode).Contains(profile.Id))) ?? Custom;
    }

    /// <summary>Whether a mode decided <paramref name="profile"/>'s switch: one of its built-ins, which the consent question does not show as custom.</summary>
    private static bool InPresets(TeamProfile profile, Func<string, string?>? toolOf) =>
        Presets.Any(mode => Profiles(mode).Contains(profile.Id)) && Vouched(profile, toolOf) && TeamTiers.Level(profile) != TeamLevel.Custom;

    /// <summary>Whether <paramref name="profile"/> is one of <paramref name="ids"/>, as SicTerm defines it, on the tool SicTerm gives it.</summary>
    private static bool Vetted(TeamProfile profile, IReadOnlyList<string> ids, Func<string, string?>? toolOf) => ids.Contains(profile.Id) && Vouched(profile, toolOf);

    /// <summary>
    /// Whether SicTerm vouches for <paramref name="profile"/> by its id: it is the built-in it is named after
    /// (<see cref="TeamProfiles.IsAsDefined"/>) and its agent still starts that built-in's tool (<paramref name="toolOf"/>). Only such a
    /// profile counted for a mode, is turned on when older settings are taken up (<see cref="TeamProfiles.Adopt"/>), or by an allow list given by id.
    /// </summary>
    public static bool Vouched(TeamProfile profile, Func<string, string?>? toolOf = null) =>
        TeamProfiles.IsAsDefined(profile) && (toolOf is null ? profile.Agent : toolOf(profile.Agent)) == profile.OwnAgent;
}

/// <summary>What a built-in does unasked, each more than the one before it; Custom is no level.</summary>
public enum TeamLevel { ReadOnly, Ask, AutoEdit, Auto, Yolo, Custom }

/// <summary>
/// The access levels, by the same four names wherever one is picked or shown: Settings → SicTeams → Mode and the setup guide, where it is the default
/// (<see cref="State.AppPreferences.TeamDefaultCeiling"/>), and the consent question's ceiling, the highest built-in level a directing conversation may start.
/// Custom profiles require separate consent. A level is no profile's switch: picking one turns none on or off, and a switch turned by hand changes no level.
/// Folder limits apply at every level, and only the user answers prompts a sub-agent shows.
/// A fifth, YOLO, is there only while YOLO mode is on (<see cref="State.AppPreferences.AllowYoloMode"/>): with it off no list shows it and no ceiling is it.
/// </summary>
public static class TeamTiers
{
    public const string ReadOnly = "read-only", Ask = "ask", AutoEdit = "auto-edit", Auto = "auto", Yolo = "yolo";

    public static IReadOnlyList<string> Choices { get; } = [ReadOnly, Ask, AutoEdit, Auto];

    /// <summary>The levels to pick from: <see cref="Choices"/>, and YOLO above them where <paramref name="yolo"/>, YOLO mode, is on.</summary>
    public static IReadOnlyList<string> ChoicesFor(bool yolo) => yolo ? [.. Choices, Yolo] : Choices;

    /// <summary>
    /// One line on <paramref name="tier"/> alone, under Settings → SicTeams → Mode and beside each choice in the setup guide
    /// (December 21, 2026), short enough for one line in Settings at its default width; the whole account of every level is
    /// <see cref="Details"/>, behind the (i) beside it.
    /// </summary>
    public static string Caption(string tier) => tier switch
    {
        ReadOnly => "Read-only ceiling: no workspace changes.",
        AutoEdit => "Auto-edit ceiling: file edits run unasked.",
        Auto => "Auto ceiling: commands run unasked too.",
        Yolo => "YOLO ceiling: no prompts, no sandbox.",
        _ => "Ask ceiling: agents ask by their rules."
    };

    /// <summary><see cref="Details"/>, with YOLO's own part where YOLO mode is on.</summary>
    public static string DetailsFor(bool yolo) => yolo ? Details.Replace("\n\nChanging the mode", "\n\nYOLO\n" + YoloDetails + "\n\nChanging the mode", StringComparison.Ordinal) : Details;

    private const string YoloDetails = "Every command and every file change runs without asking, with no sandbox, wherever the Windows or Linux account can reach.";

    /// <summary>Every level in full, with what holds at all of them: the (i) under the Mode drop list.</summary>
    public const string Details =
        "The mode is the default permission ceiling. The first question in a conversation opens on it, or on the requested profile's own level where that is higher. No built-in profile above the ceiling allowed there starts.\n\n" +
        "Read-only\nOnly profiles that cannot change workspace files start. Codex has one; the other agents have none.\n\n" +
        "Ask\nAgents ask before edits or commands by their own rules (Codex works inside its sandbox and asks to leave it).\n\n" +
        "Auto-edit\nFiles are edited without asking (Codex Auto-edit stays inside its sandbox).\n\n" +
        "Auto\nRoutine commands run without asking too.\n\n" +
        "Changing the mode leaves the Sub-agent profiles switches as they are. In every mode, folders stay scoped and remaining prompts wait for the user.";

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
        Yolo => "Agents run any command and change any file without asking, with no sandbox.",
        _ => "Each agent asks by its own rules; Codex edits inside its sandbox without asking."
    };

    /// <summary>The short name, as a caption says it.</summary>
    public static string ShortLabel(string tier) => tier switch { ReadOnly => "Read-only", AutoEdit => "Auto-edit", Auto => "Auto", Yolo => YoloLaunch.Name, _ => "Ask" };

    /// <summary>The default ceiling <paramref name="mode"/> is, by a level's own word or a mode's of 0.9.81 and earlier (<see cref="TeamModes"/>); Ask for any other.</summary>
    public static string CeilingOf(string mode, bool yolo = false) => mode switch { TeamModes.SafeAsk => Ask, TeamModes.SafeAuto => AutoEdit, _ => DefaultCeiling(mode, yolo) };

    /// <summary>
    /// The default ceiling as <see cref="State.AppPreferences.TeamDefaultCeiling"/> has it, one of <see cref="ChoicesFor"/>. Nothing saved and any other word are Ask, and so is
    /// YOLO while YOLO mode (<paramref name="yolo"/>) is off.
    /// </summary>
    public static string DefaultCeiling(string? saved, bool yolo = false) => saved is ReadOnly or AutoEdit or Auto || saved == Yolo && yolo ? saved : Ask;

    /// <summary>The highest built-in level <paramref name="tier"/> lets start; an unknown word is Ask.</summary>
    public static TeamLevel Ceiling(string tier) => tier switch
    {
        ReadOnly => TeamLevel.ReadOnly, AutoEdit => TeamLevel.AutoEdit, Auto => TeamLevel.Auto, Yolo => TeamLevel.Yolo, _ => TeamLevel.Ask
    };

    /// <summary>
    /// The tier a first question opens on, with no approval that holds: the default ceiling (<paramref name="saved"/>), and never below the
    /// requested profile's own level, so leaving the choice as it is starts what the lead asked for. A custom profile has no level, and
    /// opens on the default, or on Ask where that is Read-only, which starts none. Opening higher saves nothing: the default stays as it is until Save as default is ticked.
    /// </summary>
    /// <param name="saved"><see cref="State.AppPreferences.TeamDefaultCeiling"/>.</param>
    /// <param name="tool">The tool the requested profile's agent starts (<see cref="AgentDefinition.ToolId"/>); null takes the agent id as its tool.</param>
    /// <param name="yolo">YOLO mode is on.</param>
    public static string Opening(string? saved, TeamProfile requested, string? tool = null, bool yolo = false)
    {
        var ceiling = DefaultCeiling(saved, yolo);
        var own = Level(requested, tool) switch { TeamLevel.Yolo when yolo => Yolo, TeamLevel.Auto => Auto, TeamLevel.AutoEdit => AutoEdit, TeamLevel.ReadOnly => ReadOnly, _ => Ask };
        return Ceiling(own) > Ceiling(ceiling) ? own : ceiling;
    }

    /// <summary>
    /// What Save as default would change at <paramref name="tier"/>, for the question to say before it is answered; null when that is the
    /// default already. It changes the default ceiling alone, and no profile's switch.
    /// </summary>
    /// <param name="saved"><see cref="State.AppPreferences.TeamDefaultCeiling"/>.</param>
    /// <param name="yolo">YOLO mode is on.</param>
    public static string? SaveNote(string? saved, string tier, bool yolo = false) => tier == DefaultCeiling(saved, yolo) ? null
        : $"Save as default changes the default permission ceiling from {ShortLabel(DefaultCeiling(saved, yolo))} to {ShortLabel(tier)}.";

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

    private static readonly Dictionary<string, TeamProfile> BuiltIns = TeamProfiles.Known.ToDictionary(profile => profile.Id);

    // The switch controls eligibility independently. Even a model change makes a profile custom.
    public static TeamLevel Level(TeamProfile profile, string? tool = null)
    {
        if (tool is not null && tool != profile.OwnAgent) return TeamLevel.Custom;
        // One kept from before its built-in had another name is that built-in still.
        profile = TeamProfiles.Renamed(profile);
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
            "claude-yolo" or "codex-yolo" or "agy-yolo" or "grok-yolo" => TeamLevel.Yolo,
            _ => TeamLevel.Custom
        };
    }

    public static string LevelLabel(TeamLevel level) => level switch
    {
        TeamLevel.ReadOnly => "Read-only", TeamLevel.AutoEdit => "Auto-edit", TeamLevel.Yolo => YoloLaunch.Name, _ => level.ToString()
    };

    /// <summary>
    /// The profile a request starts as under <paramref name="tier"/>: the request itself when it is at or below the ceiling, or
    /// else the highest built-in of the same agent at or below it that agents may start (<see cref="TeamProfile.AllowSpawn"/>);
    /// null when none fits. A Manual only profile is never put in a request's place, and a request with nothing to put in its
    /// place under the ceiling (Claude Code under Read-only, say) is refused rather than started higher. A profile that does
    /// another kind of work (<see cref="NoStandIn"/>: Antigravity · Plan) is refused below its level rather than replaced by one
    /// that does, and is never put in another's place. A custom profile passes every level from Ask up, and still needs its own tick in the consent dialog; Read-only
    /// refuses it, since nothing vouches that its options cannot change workspace files.
    /// </summary>
    public static TeamProfile? Resolve(TeamProfile requested, string tier, IReadOnlyList<TeamProfile> profiles, string? tool = null)
    {
        var ceiling = Ceiling(tier);
        var level = Level(requested, tool);
        if (level == TeamLevel.Custom) return ceiling == TeamLevel.ReadOnly ? null : requested;
        if (level <= ceiling) return requested;
        if (NoStandIn.Contains(requested.Id)) return null;
        return profiles.Where(item => item.AllowSpawn && item.Agent == requested.Agent && !NoStandIn.Contains(item.Id) && Level(item, tool) <= ceiling)
            .MaxBy(item => Level(item, tool));
    }

    /// <summary>
    /// Built-ins a ceiling never replaces with a lower profile of their agent, nor puts in the place of a higher one: Antigravity · Plan plans, and Antigravity · Auto-edit,
    /// the only lower one, edits, so a planner asked for is refused below Auto rather than started as an editor, and Antigravity · YOLO is never lowered to a planner.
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
        if (Level(profile, tool) == TeamLevel.Yolo)
            return (tool switch { "agy" => "Antigravity", "claude" => "Claude Code", "grok" => "Grok", _ => "Codex" }) + " runs every command and changes any file without asking"
                + (tool == "codex" ? ", with no sandbox." : ".");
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
