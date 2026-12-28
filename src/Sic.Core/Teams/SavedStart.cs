using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>
/// One option a sub-agent was started with. A switch SicTerm knows is its name alone. A value is kept only where it is one of the option's own
/// words (<see cref="SavedStart"/>); any other may hold anything the user wrote, a password among it, so of that, and of a switch SicTerm does
/// not know, only a mark is kept, by which the same option is known again in Settings.
/// </summary>
/// <param name="Name">The option's name, as given.</param>
/// <param name="Values">The words after it; null for a switch, and for one kept by its mark.</param>
/// <param name="Joined">Whether the value was given in the option's own word, <c>--sandbox=true</c>.</param>
/// <param name="Mark">What tells the option again when its value is not kept.</param>
public sealed record SavedOption(string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Values = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Joined = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mark = null)
{
    /// <summary>The option as it is given to the agent; null for one kept by its mark.</summary>
    internal string[]? Words => Mark is not null ? null : Values is null ? [Name] : Joined ? [Name + "=" + Values[0]] : [Name, .. Values];
}

/// <summary>
/// What a sub-agent was started with: its profile and, of the agent's options in Settings → Agents, those a sub-agent keeps
/// (<see cref="TeamLaunch.CheckFollowerOptions"/>), both as they were then. A resume gives them again (<see cref="TeamResume"/>), so neither a
/// wider option nor a restriction taken out of Settings since changes what the sub-agent may do.
/// </summary>
/// <param name="ProfileId">The profile's id.</param>
/// <param name="ProfileName">Its name.</param>
/// <param name="PermissionMode">Its permission mode in words, as the pane shows it.</param>
/// <param name="Agent">The options kept from Settings → Agents.</param>
/// <param name="Profile">The profile's own options.</param>
/// <param name="Salt">Random, and part of every mark.</param>
/// <param name="Model">The model the lead asked for; null when it named none.</param>
/// <param name="Effort">The effort the lead asked for; null when it named none.</param>
public sealed partial record SavedStart(string ProfileId, string ProfileName, string PermissionMode, IReadOnlyList<SavedOption> Agent, IReadOnlyList<SavedOption> Profile, string Salt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Effort = null)
{
    /// <summary>
    /// The agent the profile was defined for, where another host's agent of the same tool was started in its place (<see cref="TeamProfile.DefinedFor"/>): by it a built-in is told on
    /// a resume from one the user pointed at that agent. Null, and not written, for any other, and in a record from before 0.9.82.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefinedFor { get; init; }

    /// <summary>
    /// The profile as far as it is saved in words, for <paramref name="agentId"/>, under the name and mode its built-in has now (<see cref="TeamProfiles.Renamed"/>). An option kept by its
    /// mark is there by that mark, never by its name, which a built-in's option may have too: a profile with one is so never taken for a built-in, none of which has any.
    /// </summary>
    private TeamProfile AsProfile(string agentId) => TeamProfiles.Renamed(new TeamProfile(ProfileId, ProfileName, agentId, [.. Profile.SelectMany(option => option.Words ?? [option.Mark!])], PermissionMode, false) { DefinedFor = DefinedFor });

    /// <summary>The permission mode as the pane shows it: <see cref="PermissionMode"/>, or what SicTerm calls it now where it is a built-in's that had another name when it was started.</summary>
    public string ModeShown(string agentId) => AsProfile(agentId).PermissionMode;

    /// <summary>Whether it was started under a YOLO profile as SicTerm defines it (<see cref="TeamProfiles.StartsYolo"/>).</summary>
    internal bool StartsYolo(string agentId, string tool) => TeamProfiles.StartsYolo(AsProfile(agentId), tool);

    /// <summary>What <paramref name="agent"/>, as it is in Settings, is started with as a sub-agent under <paramref name="profile"/>.</summary>
    /// <exception cref="TeamRefusal">The two cannot be put together.</exception>
    public static SavedStart Of(AgentDefinition agent, TeamProfile profile, SpawnEffort? effort = null)
    {
        var tool = agent.ToolId;
        var kept = TeamLaunch.CheckFollowerOptions(tool, agent.Arguments, profile.Arguments, host: agent.Host);
        var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        return new(profile.Id, profile.Name, profile.PermissionMode, Kept(tool, kept, salt), Kept(tool, profile.Arguments, salt), salt, effort?.RequestedModel, effort?.RequestedEffort) { DefinedFor = profile.DefinedFor };
    }

    private static SavedOption[] Kept(string tool, IReadOnlyList<string> arguments, string salt) => [.. Split(tool, arguments).Select(option => Kept(tool, option, salt))];

    private static SavedOption Kept(string tool, Option option, string salt)
    {
        var name = NamePattern().IsMatch(option.Name) ? option.Name : Unnamed;
        if (option.Values.Length == 0 && Switches(tool).Contains(name)) return new(name);
        return name != Unnamed && option.Values.Length > 0 && Known(tool, name) is { } known && option.Values.All(known) && (!option.Joined || option.Values.Length == 1)
            ? new(name, option.Values, option.Joined) : new(name, Mark: MarkOf(option.Words, salt));
    }

    /// <summary>
    /// The saved options as words. One kept by its mark is looked for among <paramref name="now"/>, the options Settings has today. One that is
    /// there no more is left out where the sub-agent has no more rights without it, its name put in <paramref name="leftOut"/>; any other may have
    /// been a restriction. One that took it to another folder was none: a sub-agent started before those were refused goes on without it, in the
    /// folder it was allowed, once it is out of Settings.
    /// </summary>
    /// <exception cref="ArgumentException">An option that may have been a restriction is not in Settings any more as it was.</exception>
    internal static string[] Words(string tool, IEnumerable<SavedOption> options, string salt, IReadOnlyList<string> now, ICollection<string> leftOut)
    {
        List<Option>? current = null;
        var words = new List<string>();
        foreach (var option in options)
        {
            if (option.Words is { } known) { words.AddRange(known); continue; }
            current ??= [.. Split(tool, now)];
            if (current.FirstOrDefault(item => MarkOf(item.Words, salt) == option.Mark) is { } same) words.AddRange(same.Words);
            else if (Harmless(tool).Contains(option.Name) || LaunchFolder.Names(tool, option.Name, option.Name == Unnamed)) { if (!leftOut.Contains(option.Name)) leftOut.Add(option.Name); }
            else throw new ArgumentException((option.Name == Unnamed ? "One of its options" : "Its option " + option.Name) + " has changed in Settings since it was started, and may have been a restriction.");
        }
        return [.. words];
    }

    /// <summary>What is wrong with it as it was read; null when nothing is.</summary>
    internal string? Problem(string tool)
    {
        if (!TeamProfiles.IsWellFormedId(ProfileId)) return "its profile has no usable id";
        if (DefinedFor is not null && !TeamProfiles.Known.Any(item => item.Id == ProfileId && item.Agent == DefinedFor && item.Agent == tool)) return "its profile is not one of SicTerm's";
        if (Salt is not { Length: 32 } || !Salt.All(char.IsAsciiHexDigitLower)) return "its options cannot be read";
        if (Model is not null && !SpawnModel.IsSafe(Model)) return "its model is not a model id";
        if (Effort is not null && !SpawnEffort.Levels.Contains(Effort)) return "its effort is not a level";
        foreach (var option in Agent.Concat(Profile))
        {
            if (option is null) return "its options cannot be read";
            var valid = option.Mark is { } mark ? option.Values is null && !option.Joined && mark.Length == 64 && mark.All(char.IsAsciiHexDigitLower) && (option.Name == Unnamed || NamePattern().IsMatch(option.Name))
                : NamePattern().IsMatch(option.Name) && (option.Values is null ? !option.Joined && Switches(tool).Contains(option.Name)
                    : option.Values.Length > 0 && (!option.Joined || option.Values.Length == 1) && Known(tool, option.Name) is { } known && option.Values.All(value => value is not null && known(value)));
            if (!valid) return "one of its options is not one SicTerm saves";
        }
        if (!AreAFollowers(tool)) return "its options are not those a sub-agent is given";
        return FitTheMode(tool) ? null : "its options are not those of its permission mode";
    }

    /// <summary>Whether the agent's options are ones a sub-agent keeps beside the profile's: the start saved no other.</summary>
    private bool AreAFollowers(string tool)
    {
        static string[] Given(IEnumerable<SavedOption> options) => [.. options.SelectMany(option => option.Words ?? [])];
        var own = Given(Agent);
        try { return TeamLaunch.FollowerArguments(tool, own, null, Given(Profile)).SequenceEqual(own); }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// Whether the options, as far as they are saved in words, fit the permission mode. One kept by its mark, and what Claude Code is granted by
    /// name, are looked at once the options are whole again (<see cref="Allows"/>).
    /// </summary>
    private bool FitTheMode(string tool)
    {
        SavedOption[] options = [.. Agent, .. Profile];
        return Fits(tool, LevelOf(tool, [.. options.SelectMany(option => option.Words ?? [])]), options.Any(option => option.Mark is not null && ModeOptions.Contains(option.Name)));
    }

    /// <summary>
    /// Whether <paramref name="words"/>, all the options the sub-agent is to be given again (<see cref="Words"/>), fit its permission mode. A start
    /// takes a profile's options whatever its mode is called; a resume does not give more than the pane says.
    /// </summary>
    internal bool Allows(string tool, IReadOnlyList<string> words) => Fits(tool, new[] { LevelOf(tool, words), GrantedByName(tool, words) }.Max(), unread: false);

    /// <summary>
    /// Whether a sub-agent of this level does no more than the words of its permission mode say, and, where the words are those of one of
    /// SicTerm's own profiles, has a mode named as that profile does. Words of the user's own say nothing that could be compared.
    /// </summary>
    /// <param name="unread">Whether an option that may name a mode is not known yet.</param>
    private bool Fits(string tool, TeamLevel? level, bool unread)
    {
        if (level > Ceiling(tool, PermissionMode)) return false;
        return level is not null || unread
            || TeamProfiles.Known.FirstOrDefault(item => item.Id == ProfileId && item.Agent == tool && TeamProfiles.HasMode(item, PermissionMode)) is not { } own
            || LevelOf(tool, own.Arguments) is null;
    }

    /// <summary>The most a sub-agent does unasked under a mode of these words; null for words that set no limit, or that are the user's own.</summary>
    private static TeamLevel? Ceiling(string tool, string mode) => mode.Trim().ToLowerInvariant() switch
    {
        // Codex alone has a mode that writes nothing. The others' nearest is to ask.
        "read-only" => tool == "codex" ? TeamLevel.ReadOnly : TeamLevel.Ask,
        "ask" or "default" or "plan" or "configured" or "configured approvals" => TeamLevel.Ask,
        "auto-edit" => TeamLevel.AutoEdit,
        _ => null
    };

    private static readonly HashSet<string> ModeOptions = new(StringComparer.Ordinal) { "--permission-mode", "--mode", "--sandbox", "-s", "--config", "-c" };

    /// <summary>What the options let a sub-agent do unasked, the widest of them deciding; null when none names a mode.</summary>
    private static TeamLevel? LevelOf(string tool, IReadOnlyList<string> words)
    {
        Option[] options = [.. Split(tool, words)];
        IEnumerable<string> Given(string setting, params string[] names) => options.SelectMany(option =>
            names.Contains(option.Name) ? option.Values
            : option.Name is "-c" or "--config" ? option.Values.Select(value => value.Split('=', 2)).Where(pair => pair.Length == 2 && pair[0].Trim() == setting).Select(pair => Unquoted(pair[1])) : []);
        var asksNever = Given("approval_policy", "--ask-for-approval", "-a").Contains("never");
        var levels = options.Select(option => option.Name switch
        {
            "--dangerously-skip-permissions" or "--dangerously-bypass-approvals-and-sandbox" or "--yolo" or "--approve-for-me" or "--not-so-yolo" or "--auto" => TeamLevel.Auto,
            "--full-auto" => TeamLevel.AutoEdit,
            _ => (TeamLevel?)null
        }).Concat(Given("", "--permission-mode", "--mode").Select(value => value switch
        {
            "auto" or "bypassPermissions" => TeamLevel.Auto,
            "acceptEdits" or "accept-edits" => TeamLevel.AutoEdit,
            _ => (TeamLevel?)TeamLevel.Ask
        })).Concat(Given("sandbox_mode", "--sandbox", "-s").Select(value => value switch
        {
            "danger-full-access" => TeamLevel.Auto,
            "workspace-write" => asksNever ? TeamLevel.AutoEdit : TeamLevel.Ask,
            "read-only" => TeamLevel.ReadOnly,
            _ => (TeamLevel?)null
        }));
        return levels.Max();
    }

    /// <summary>
    /// What Claude Code is told by name to let its tools do unasked; null for nothing. Reading is what it does unasked in any mode. A grant
    /// narrowed to some commands or folders counts as one of the whole tool.
    /// </summary>
    private static TeamLevel? GrantedByName(string tool, IReadOnlyList<string> words) => tool != "claude" ? null
        : Split(tool, words).Where(option => option.Name is "--allowedTools" or "--allowed-tools").SelectMany(option => option.Values)
            .SelectMany(rules => RulePattern().Replace(rules, "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)).Select(name => name switch
            {
                "Read" or "Glob" or "Grep" => TeamLevel.Ask,
                "Edit" or "MultiEdit" or "Write" or "NotebookEdit" => TeamLevel.AutoEdit,
                _ => (TeamLevel?)TeamLevel.Auto
            }).Max();

    /// <summary>What a tool rule is narrowed to, as <c>(git *)</c> in <c>Bash(git *)</c>.</summary>
    [GeneratedRegex(@"\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex RulePattern();

    private const string Unnamed = "?";

    [GeneratedRegex(@"\A--?[A-Za-z][A-Za-z0-9-]{0,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    private static string MarkOf(IEnumerable<string> words, string salt) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(salt + "\0" + string.Join('\0', words))));

    /// <summary>An option with the words after it that belong to it, and all of it as it was given.</summary>
    private sealed record Option(string Name, string[] Values, bool Joined, string[] Words);

    private static IEnumerable<Option> Split(string tool, IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            // Antigravity's long option with one dash is the same with two (LaunchFolder.LongForm), and is kept and compared so.
            var word = LaunchFolder.LongForm(tool, arguments[i]);
            var equals = word.IndexOf('=');
            if (word.StartsWith("--", StringComparison.Ordinal) && equals > 0) { yield return new(word[..equals], [word[(equals + 1)..]], true, [word]); continue; }
            // A short option takes its value attached. Codex's own parser drops an equals sign between the two.
            if (word is ['-', not '-', _, ..]) { yield return new(word[..2], [word[2..].TrimStart('=')], false, [word]); continue; }
            var from = i;
            if (word.StartsWith('-')) while (i + 1 < arguments.Count && !arguments[i + 1].StartsWith('-')) i++;
            string[] words = [word, .. arguments.Skip(from + 1).Take(i - from)];
            yield return new(word, words[1..], false, words);
        }
    }

    /// <summary>
    /// The tool's options without which a sub-agent may do no more than with them: a grant, a model, a name, a log. Any other counts as a
    /// restriction. A plugin or a file of settings can bring rules and hooks that forbid something, and so can a text the agent is told.
    /// </summary>
    private static HashSet<string> Harmless(string tool) => HarmlessOptions.GetValueOrDefault(tool) ?? [];

    private static readonly Dictionary<string, HashSet<string>> HarmlessOptions = new(StringComparer.Ordinal)
    {
        ["claude"] = ["--allowedTools", "--allowed-tools", "--add-dir", "--model", "--fallback-model", "--name", "-n", "--debug", "-d", "--debug-file"],
        ["codex"] = ["--add-dir", "--model", "-m", "--image", "-i"],
        ["agy"] = ["--add-dir", "--model", "--log-file"],
        ["grok"] = ["--model", "-m"],
        ["opencode"] = ["--model", "-m"]
    };

    /// <summary>The tool's options that take no value and are kept by their names, those that widen what it may do among them: a profile can have one.</summary>
    private static HashSet<string> Switches(string tool) => KnownSwitches.GetValueOrDefault(tool) ?? [];

    private static readonly Dictionary<string, HashSet<string>> KnownSwitches = new(StringComparer.Ordinal)
    {
        ["claude"] = ["--dangerously-skip-permissions", "--allow-dangerously-skip-permissions", "--safe-mode", "--restricted", "--bare", "--strict-mcp-config", "--disable-slash-commands",
            "--chrome", "--no-chrome", "--ide", "--brief", "--verbose", "--debug", "-d", "--ax-screen-reader"],
        ["codex"] = ["--dangerously-bypass-approvals-and-sandbox", "--yolo", "--full-auto", "--approve-for-me", "--not-so-yolo", "--dangerously-bypass-hook-trust", "--strict-config",
            "--search", "--oss", "--no-alt-screen", "--no-daemon"],
        ["agy"] = ["--dangerously-skip-permissions", "--sandbox", "--disable-slash-commands", "--no-server"],
        ["grok"] = [.. GrokLaunch.Allowed.Where(option => option is { TakesValue: false, Follower: true }).SelectMany(option => option.Names)],
        ["opencode"] = ["--auto", "--standalone", "--print-logs"]
    };

    /// <summary>
    /// Whether a value of the option is one of its own words, and so may be kept: a mode, a level, a model's id, a tool's plain name. Null for an
    /// option whose value may be anything. A tool rule with a pattern, as <c>Bash(git *)</c>, is not a plain name.
    /// </summary>
    private static Func<string, bool>? Known(string tool, string name) => (tool, name) switch
    {
        (_, "--model" or "-m") => SpawnModel.IsSafe,
        (_, "--effort" or "--reasoning-effort" or "--reasoning" or "--variant") => IsLevel,
        ("claude" or "grok", "--permission-mode") => value => value is "default" or "manual" or "acceptEdits" or "auto" or "plan" or "dontAsk" or "bypassPermissions",
        ("claude", "--permission-prompts") => value => value is "none" or "host",
        ("claude", "--setting-sources") => value => value.Split(',').All(source => source.Trim() is "user" or "project" or "local"),
        ("claude", "--tools" or "--allowedTools" or "--allowed-tools" or "--disallowedTools" or "--disallowed-tools") => AreNames,
        ("codex", "--sandbox" or "-s") => value => value is "read-only" or "workspace-write" or "danger-full-access",
        ("codex", "--ask-for-approval" or "-a") => value => value is "untrusted" or "on-failure" or "on-request" or "never",
        ("codex", "--config" or "-c") => IsCodexSetting,
        ("grok", "--sandbox") => GrokLaunch.FollowerSandboxes.Contains,
        ("grok", "--tools" or "--disallowed-tools" or "--deny" or "--disallowedTools") => AreNames,
        ("agy", "--mode") => value => value is "accept-edits" or "auto" or "plan",
        ("agy", "--sandbox") => value => value is "true" or "false" or "1" or "0",
        _ => null
    };

    /// <summary>A value of a setting of Codex's without the quotes it may be given in.</summary>
    private static string Unquoted(string value) => value.Trim().Trim('"', '\'');

    private static bool IsLevel(string value) => value.Length is > 0 and <= 16 && value.All(char.IsAsciiLetterLower);

    private static bool AreNames(string value) => value.Length <= 1000 && value.Split([',', ' ']).All(name => name.Length <= 80 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));

    private static bool IsCodexSetting(string value) => value.Split('=', 2) is [var key, var given]
        && key.Trim() is "model" or "model_provider" or "model_reasoning_effort" or "plan_mode_reasoning_effort" or "model_verbosity" or "sandbox_mode" or "approval_policy" or "approvals_reviewer"
        && SpawnModel.IsSafe(Unquoted(given));
}
