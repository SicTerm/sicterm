using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Consult;
using Sic.Core.Hosts;

namespace Sic.Core.Teams;

/// <summary>
/// ls's <c>models</c>: for each agent a lead may start on this PC, by the id its profiles name it with, the ids SicTerm knows spawn's model can name, so a lead asked for
/// a model by its name need not look the id up. They are what the agent's own files name (<see cref="ConsultModels.DiscoverAsync"/>), never what the user typed or set in
/// Settings, which no lead is told. They are suggestions alone: spawn takes any safe id (<see cref="SpawnModel"/>), listed or not.
/// </summary>
public static class SpawnModels
{
    /// <summary>The field of ls's answer.</summary>
    public const string Field = "models";
    /// <summary>The most ids of one agent.</summary>
    public const int MostPerAgent = 16;
    /// <summary>How long ls waits for the agents' files. After that it goes by what is known without them.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The agents of this PC whose models <paramref name="caller"/> is told: those with a profile agents may start here (<see cref="TeamProfiles.Ready"/>) that pins no
    /// model, as a profile that pins one refuses every other. None for a caller on another host, which starts nothing here.
    /// </summary>
    public static IReadOnlyList<AgentDefinition> Agents(HostTarget caller, IReadOnlyList<TeamProfile> profiles, IReadOnlyList<AgentDefinition> agents)
    {
        if (!TeamPolicy.Reaches(caller, HostTarget.Local)) return [];
        var ready = TeamProfiles.Ready(HostTarget.Local, profiles, agents);
        return [.. LocalAgents.Of(agents).Where(agent => profiles.Any(profile => profile.Agent == agent.Id && profile.AllowSpawn && ready.Contains(profile.Id)
            && SpawnEffort.PinOf(agent.ToolId, profile.Arguments) is null))];
    }

    /// <summary>
    /// What ls lists for <paramref name="agents"/>, read off the caller's thread and all at once; null when there is nothing to list. An agent whose files take longer than
    /// <see cref="Patience"/> is listed by what is known without them, and the next ls joins its read or has what it found.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled: the answer is not wanted any more.</exception>
    public static async Task<JsonObject?> ReadAsync(IReadOnlyList<AgentDefinition> agents, ConsultModels models, CancellationToken cancellationToken = default)
    {
        // Never a distribution: a look at its files could start it.
        var found = await Task.WhenAll(LocalAgents.Of(agents).Select(async agent =>
            (agent, await models.DiscoverAsync(agent, Patience, cancellationToken).ConfigureAwait(false)))).ConfigureAwait(false);
        return Json(found);
    }

    /// <summary>
    /// What <paramref name="reading"/>, a read of <paramref name="asked"/>, found, as of the agents a lead may start by now: Settings may have changed while the files were read, or
    /// while ls waited for something else. Then those there are now are read, and of a change during that read only what is still so is listed; the next ls has the rest.
    /// </summary>
    /// <param name="eligible">The agents as they are now (<see cref="Agents"/>), looked up where the caller is, in the app the UI thread.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled: the answer is not wanted any more.</exception>
    public static async Task<JsonObject?> CurrentAsync(Task<JsonObject?> reading, IReadOnlyList<AgentDefinition> asked, Func<IReadOnlyList<AgentDefinition>> eligible, ConsultModels models,
        CancellationToken cancellationToken = default)
    {
        var known = await reading;
        var now = eligible();
        if (now.Select(HomeOf).SequenceEqual(asked.Select(HomeOf))) return known;
        known = await ReadAsync(now, models, cancellationToken);
        if (known is null) return null;
        var still = eligible().Select(HomeOf).ToHashSet();
        foreach (var gone in now.Where(agent => !still.Contains(HomeOf(agent)))) known.Remove(gone.Id);
        return known.Count > 0 ? known : null;
    }

    /// <summary>What an agent's models are read by. Anything else of it may change without another read.</summary>
    private static (string Id, string Tool, string Home) HomeOf(AgentDefinition agent) => (agent.Id, agent.ToolId, agent.HistoryKey);

    /// <summary>
    /// <paramref name="found"/> by the agent's id, each model as its id and, where it has another one, its name. Agents of one tool may be of different accounts, so each has
    /// an entry of its own. Only what spawn takes is listed (<see cref="ConsultModels.IsOffered"/>), each id once, and no agent without any; null for none at all.
    /// </summary>
    public static JsonObject? Json(IEnumerable<(AgentDefinition Agent, IReadOnlyList<ConsultModel> Models)> found)
    {
        var answer = new JsonObject();
        foreach (var (agent, known) in found)
        {
            JsonNode[] models = [.. known.Where(model => ConsultModels.IsOffered(agent.ToolId, model.Id))
                .DistinctBy(model => model.Id, StringComparer.Ordinal).Take(MostPerAgent).Select(model =>
                {
                    var item = new JsonObject { ["id"] = model.Id };
                    if (!string.IsNullOrWhiteSpace(model.Name) && !model.Name.Equals(model.Id, StringComparison.OrdinalIgnoreCase)) item["name"] = model.Name;
                    return item;
                })];
            if (models.Length > 0) answer[agent.Id] = new JsonArray(models);
        }
        return answer.Count > 0 ? answer : null;
    }
}
