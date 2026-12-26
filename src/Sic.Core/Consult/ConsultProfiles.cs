using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.Consult;

/// <summary>How an agent is started for a second opinion: the options that keep it closest to only reading, and what they really hold it to.</summary>
/// <param name="Tool">The tool (<see cref="AgentDefinition.ToolId"/>).</param>
/// <param name="ProfileId">The built-in profile the options are those of (<see cref="TeamProfiles.Defaults"/>), as SicTerm ships it.</param>
/// <param name="Badge">What the picker and the pane's header say of it, in a word or two: how it is started, which all but Codex's sandbox may change later.</param>
/// <param name="Tip">The same in a sentence.</param>
/// <param name="Reads">Whether the agent itself is held to reading. Only Codex's sandbox is that; no other badge may claim it.</param>
public sealed record ConsultProfile(string Tool, string ProfileId, string Badge, string Tip, bool Reads)
{
    /// <summary>The profile's options, those of the shipped profile whatever the saved one was changed to.</summary>
    public string[] Arguments => [.. TeamProfiles.Defaults().Single(profile => profile.Id == ProfileId).Arguments];
}

/// <summary>An agent could not be started for a second opinion; the message is for the user as it is.</summary>
public sealed class ConsultRefusal(string message, Exception? inner = null) : InvalidOperationException(message, inner);

/// <summary>
/// Which agents can be asked for a second opinion, in which order they are offered, and the options each is started with, the first time and on
/// every later start of its pane (<see cref="SavedConsult"/>).
/// </summary>
public static class ConsultProfiles
{
    private static readonly ConsultProfile[] All =
    [
        new("codex", "codex-read-only", "Read-only", "Codex's sandbox keeps it from changing files.", Reads: true),
        new("claude", "claude-ask", "Ask mode", "Started in Ask mode — asks before edits or unapproved commands unless permissions change during the session.", Reads: false),
        new("agy", "agy-plan", "Plan mode", "Started in Plan mode — plans before it acts unless the mode changes during the session. This is not a sandbox.", Reads: false),
        new("grok", "grok-default", "Default", "Started in Default mode — runs what its settings and remembered approvals allow and asks about the rest, unless permissions change during the session.", Reads: false),
        new("opencode", "opencode-default", "Can edit", "Started with its own settings — by default it edits files and runs commands without asking. Permissions can change during the session.", Reads: false)
    ];

    /// <summary>The profile <paramref name="tool"/> is started with; null for a shell, or a tool that cannot be asked.</summary>
    public static ConsultProfile? Of(string? tool) => All.FirstOrDefault(profile => profile.Tool == tool);

    /// <summary>
    /// The agents that can be asked beside a pane of <paramref name="asker"/> on <paramref name="host"/>: every other one on that very host, the one
    /// asked last there first, then Codex, whose sandbox holds it to reading, then as Settings lists them.
    /// </summary>
    /// <param name="usable">Whether an agent is there and turned on.</param>
    /// <param name="last">The agent asked last on this host (<see cref="State.AppPreferences.ConsultLast"/>).</param>
    public static List<AgentDefinition> Offered(IEnumerable<AgentDefinition> agents, string asker, HostTarget host, Func<AgentDefinition, bool> usable, string? last) =>
        [.. agents.Where(agent => agent.Id != asker && agent.RunsOn == host && Of(agent.ToolId) is not null && usable(agent))
            .OrderBy(agent => agent.Id == last ? 0 : agent.ToolId == "codex" ? 1 : 2)];

    /// <summary>
    /// <paramref name="agent"/> as it is started for a second opinion: of its own options from Settings, those that grant it nothing
    /// (<see cref="TeamLaunch.CheckFollowerOptions"/>), and after them its profile's, with what holds a sub-agent of Codex's or Grok's to its own on every
    /// start. Everything that starts the pane builds from this definition.
    /// </summary>
    /// <param name="read">What lets it read the question's file (<see cref="ConsultFiles.ReadOptions"/>), for its first start.</param>
    /// <param name="ignored">Takes the names of the options left out.</param>
    /// <exception cref="ConsultRefusal">It cannot be asked, or its options cannot be put together with the profile's.</exception>
    public static AgentDefinition Limited(AgentDefinition agent, ICollection<string>? ignored = null, IReadOnlyList<string>? read = null)
    {
        if (Of(agent.ToolId) is not { } profile) throw new ConsultRefusal(agent.Name + " cannot be asked for a second opinion.");
        if (LeavesModel(agent)) ignored?.Add("--model");
        agent = WithoutLayer(agent);
        string[] arguments;
        try { arguments = [.. TeamLaunch.CheckFollowerOptions(agent.ToolId, agent.Arguments, profile.Arguments, ignored, agent.Host), .. read ?? [], .. profile.Arguments]; }
        catch (TeamRefusal refusal) { throw new ConsultRefusal(Plain(refusal.Message), refusal); }
        return agent with
        {
            Arguments = agent.ToolId switch
            {
                "codex" => [.. arguments, .. CodexConfinement.FollowerOptions(arguments, restoring: true)],
                "grok" => [.. arguments, .. GrokLaunch.FollowerFlags.Except(arguments)],
                _ => arguments
            }
        };
    }

    /// <summary>
    /// Whether the model <paramref name="agent"/> has in Settings is left out of a second opinion. OpenCode takes one in OPENCODE_CONFIG_CONTENT alone, and on another host that
    /// would replace what the user's profile there sets in it, their permission rules among it, which SicTerm does not see.
    /// </summary>
    public static bool LeavesModel(AgentDefinition agent) => HidesLayer(agent) && SpawnEffort.PinOf(agent.ToolId, agent.Arguments) is not null;

    /// <summary>Whether <paramref name="agent"/> can be given a model at all, with one in Settings or without: OpenCode on another host cannot (<see cref="LeavesModel"/>).</summary>
    public static bool TakesModel(AgentDefinition agent) => !HidesLayer(agent);

    private static bool HidesLayer(AgentDefinition agent) => agent.ToolId == "opencode" && agent.Host is not null;

    /// <summary><paramref name="agent"/> without a model that would have to go in a layer SicTerm does not see (<see cref="LeavesModel"/>).</summary>
    private static AgentDefinition WithoutLayer(AgentDefinition agent)
    {
        if (!LeavesModel(agent)) return agent;
        List<string> arguments = [.. agent.Arguments];
        SpawnEffort.TakeModel(agent.ToolId, arguments);
        return agent with { Arguments = [.. arguments] };
    }

    /// <summary>
    /// The effort and model chosen for a second opinion of <paramref name="agent"/>, resolved as a sub-agent's are and given to the launch beside
    /// <see cref="Limited"/>; null when neither was chosen, which leaves the launch as it is.
    /// </summary>
    /// <param name="agent">The agent as Settings has it.</param>
    /// <param name="effort">One of <see cref="SpawnEffort.Levels"/>; null for the agent's default.</param>
    /// <param name="model">A model id, for OpenCode provider/model; null for the agent's default.</param>
    /// <exception cref="ConsultRefusal">It is not a model id the agent can be given, or the agent cannot be asked.</exception>
    public static SpawnEffort? Chosen(AgentDefinition agent, string? effort, string? model)
    {
        if (Of(agent.ToolId) is not { } profile) throw new ConsultRefusal(agent.Name + " cannot be asked for a second opinion.");
        if (effort is null && model is null) return null;
        if (effort is not null && !SpawnEffort.Levels.Contains(effort)) throw new ConsultRefusal("The effort is not one SicTerm knows. Nothing was started.");
        if (model is not null && !SpawnModel.IsSafe(model))
            throw new ConsultRefusal("The model is not a model ID: letters, digits, dots, underscores, hyphens and slashes, starting with a letter or digit, at most 160 characters. Nothing was started.");
        if (model is not null && HidesLayer(agent))
            throw new ConsultRefusal("OpenCode in " + agent.Host!.Name + " cannot be given a model without replacing the configuration, permission rules included, that its profile there may set. Nothing was started.");
        agent = WithoutLayer(agent);
        var shipped = TeamProfiles.Defaults().Single(item => item.Id == profile.ProfileId);
        // This PC's variables say nothing of an agent on another host.
        Func<string, string?> inherited = agent.Host is null ? System.Environment.GetEnvironmentVariable : _ => null;
        try { return SpawnEffort.Resolve(agent, shipped, effort, inherited, model); }
        catch (TeamRefusal refusal) { throw new ConsultRefusal(Plain(refusal.Message), refusal); }
    }

    /// <summary>The same for a later start of the pane <paramref name="record"/> is kept with. A model OpenCode cannot look up, or be given on its host, is of a damaged record, and is left out.</summary>
    public static SpawnEffort? Chosen(AgentDefinition agent, SavedConsult record) =>
        Chosen(agent, record.Effort, agent.ToolId == "opencode" && record.Model is { } model && (HidesLayer(agent) || !OpenCodeStart.IsReference(model)) ? null : record.Model);

    /// <summary>What a level of effort is called.</summary>
    public static string EffortName(string level) => level.Length == 0 ? level : level == "xhigh" ? "Extra high" : char.ToUpperInvariant(level[0]) + level[1..];

    /// <summary>What the picker's Options button says is chosen while its options are shut, short enough for its line; null for the agent's defaults.</summary>
    public static string? Summary(string? effort, string? model) => (effort, model) switch
    {
        (null, null) => null,
        ({ } level, null) => EffortName(level),
        (null, { Length: <= 24 } named) => named,
        (null, { } named) => named[..23] + "…",
        ({ } level, _) => EffortName(level) + " + model"
    };

    /// <summary>What a consulted agent's pane says of the effort and model it is started with, for its row and in full; null when neither was chosen, or it cannot be started with them.</summary>
    public static (string Short, string Full)? Describe(AgentDefinition agent, SavedConsult record)
    {
        SpawnEffort? chosen;
        try { chosen = Chosen(agent, record); }
        catch (ConsultRefusal) { return null; }
        if (chosen is null) return null;
        var (words, lines) = (new List<string>(), new List<string>());
        if (chosen.RequestedEffort is { } asked)
        {
            var name = chosen.GivenEffort is { } given ? EffortName(given) : EffortName(asked) + " unavailable";
            words.Add(name);
            lines.Add("Effort: " + name + (chosen.GivenEffort is { } lower && lower != asked ? " in place of " + EffortName(asked) : ""));
        }
        // OpenCode's has the effort after it.
        if (chosen.ModelLabel?.Split('#')[0] is { } model)
        {
            words.Add(model);
            lines.Add("Model: " + model);
        }
        return (string.Join(" · ", words), string.Join("\n", lines));
    }

    /// <summary>
    /// What a consulted agent's environment has of SicTerm's team variables: none of what SicTerm itself was started with, and for an agent whose status line SicTerm
    /// reads, the pane's id alone, by which that is known.
    /// </summary>
    public static Dictionary<string, string?> Environment(string pane, string tool)
    {
        var variables = Teams.TeamVariables.Inherited.Concat(GrokLaunch.LegacyTeamVariables).Distinct().ToDictionary(name => name, _ => (string?)null);
        if (tool is "claude" or "agy") variables[Teams.TeamVariables.Pane] = pane;
        return variables;
    }

    /// <summary>A message of the checks a consultation shares with sub-agents, in the words of a consultation.</summary>
    public static string Plain(string message) => message
        .Replace("No sub-agent was started", "Nothing was started", StringComparison.Ordinal).Replace("no sub-agent was started", "nothing was started", StringComparison.Ordinal)
        .Replace("a sub-agent profile", "a consultation", StringComparison.Ordinal)
        .Replace("sub-agent", "consulted agent", StringComparison.Ordinal);
}
