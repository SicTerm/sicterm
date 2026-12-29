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
    /// <summary>The most ids of one agent: every ls carries them.</summary>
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
