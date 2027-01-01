using System.Text.Json.Nodes;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// What ls tells a lead of its room for sub-agents: its slots (<see cref="SlotCounts"/>) and what is left of each plan (<see cref="PlanHeadroom"/>), from what SicTerm knows
/// already, with no file read on the window's thread; and how many spawn requests may wait.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The slots of the lead that calls; null for a pane that may not direct now, and for a call from another conversation than the pane's, whose starts are refused.</summary>
    private SlotCounts? SlotsFor(LeadCall call)
    {
        var leadId = call.Lead;
        if (LeftBehind(call) || TeamCallerOf(leadId) is not { } caller || !TeamPolicy.Lead(_preferences.AllowAgentTeams, caller).Allowed || PaneById(leadId) is not { } lead || _paneTeams.GetValueOrDefault(leadId) is not { } team) return null;
        SlotChild Child(PaneTeam child) => new(child.Turns?.State, child.Turns?.Control, child.Turns?.Uncollected.Count > 0, IsElsewhere(call, child));
        // The same sub-agents as RunningChildrenOf counts for the limit.
        var own = _paneTeams.Where(entry => entry.Value.LeadId == leadId).ToList();
        return SlotCounts.Of(team.Reserved + own.Count(entry => entry.Value.Launching),
            own.Where(entry => !entry.Value.Launching && PaneById(entry.Key) is { IsRunning: true }).Select(entry => Child(entry.Value)),
            // As SlotOf has them, so that some are free exactly where another may start.
            TeamLimitsNow, TeamLimits.LastHour(team.Spawns, DateTimeOffset.UtcNow), LiveOrStarting(lead) + 1);
    }

    /// <summary>
    /// What is left of each plan, for ls; null for a caller that may not see this PC's plans, one that does not direct, while usage limits are hidden, or with no fresh reading. A reading
    /// that is missing or not of this minute is read again in the background for the next ls, with Codex's present login (<see cref="FreshenSpentPlanAsync"/>): no pane that draws on the plan may be running to do it.
    /// </summary>
    private JsonObject? PlanHeadroomFor(TeamHostScope scope, bool directing)
    {
        if (!directing || !scope.SeesLimits || !_preferences.ShowUsageLimits) return null;
        var now = DateTimeOffset.UtcNow;
        foreach (var tool in PlanHeadroom.ToRefresh(_limitReadings, _preferences.Agents, now)) _ = FreshenSpentPlanAsync(tool);
        return PlanHeadroom.Json(_limitReadings, _preferences.TeamBudgets, _preferences.Agents, _chatGptAccount.Current, now);
    }

    /// <summary>
    /// Spawn requests that may be waiting or asked about, per lead and across the window, for this one to join them (<see cref="TeamLimits.SpawnQueuePerLead"/>): as Settings → SicTeams
    /// and the lead's approvals stand now, more than a few only for one that opens no question.
    /// </summary>
    private (int PerLead, int InWindow) SpawnQueueFor(LeadCall call, JsonObject parameters)
    {
        var perLead = TeamLimits.SpawnQueuePerLead(TeamLimitsNow.RunningChildren, SpawnMayAsk(call, parameters));
        return (perLead, TeamLimits.SpawnQueueInWindow(perLead));
    }

    /// <summary>Whether a spawn may open a question once its turn comes (<see cref="SpawnChoice.MayAsk"/>); also when what it would start cannot be told. Nothing is refused here: SpawnAsync says what is wrong with a request.</summary>
    private bool SpawnMayAsk(LeadCall call, JsonObject parameters)
    {
        if (PaneById(call.Lead) is not { } lead || _paneTeams.GetValueOrDefault(call.Lead) is not { } team) return true;
        try
        {
            var id = Text(parameters, "profile");
            var profiles = ProfilesOn(SpawnTarget.Of(Text(parameters, "host"), id, lead.Descriptor.RunsOn, Profiles, _preferences.Agents));
            if (profiles.FirstOrDefault(profile => profile.Id == id) is not { } named || _preferences.Agents.FirstOrDefault(agent => agent.Id == named.Agent) is not { } agent) return true;
            return new SpawnChoice(named, agent, SpawnEffort.Read(parameters))
                .MayAsk(team.Conversation, profiles, SpawnModel.Read(parameters), call.Confirmed(team.Conversation.SessionId, LeadIsIn(call.Lead)), _preferences);
        }
        catch (TeamRefusal) { return true; }
    }
}
