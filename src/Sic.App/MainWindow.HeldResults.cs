using Sic.Core.Agents;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// Results of a lead's sub-agents that the lead does not take up (<see cref="HeldResults"/>): said over its terminal, by its state on every surface
/// that shows one, in Team Comms, and in a Windows notification while SicTerm is not in front. Read with the panes' states, so it goes by itself.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The results <paramref name="leadId"/> has not collected and does not wait on, those from before their sub-agent was joined again among them.</summary>
    private Dictionary<WakeKey, TurnRecord> ReadyResultsOf(string leadId)
    {
        var ready = new Dictionary<WakeKey, TurnRecord>();
        foreach (var (id, child) in _paneTeams)
        {
            if (child.LeadId != leadId || child.Turns is not { } turns || child.Safety.Retired || PaneById(id) is not { Closing: false }) continue;
            foreach (var turn in turns.Uncollected)
                if (new WakeKey(id, child.Generation, turn.Id) is var key && !_wakeWaits.Contains(key)) ready[key] = turn;
        }
        return ready;
    }

    /// <summary>Shows what <paramref name="leadId"/> does not take up, or takes that away. A lead in a turn, waiting on other results or being woken shows nothing.</summary>
    private void LookAtHeldResults(string leadId)
    {
        if (_closing || _paneTeams.GetValueOrDefault(leadId) is not { LeadId: null, Equipped: true } team || PaneById(leadId) is not { } lead) return;
        var now = DateTimeOffset.UtcNow;
        var ready = _preferences.AllowAgentTeams && lead.IsRunning && !lead.Closing && !team.Safety.Retired ? ReadyResultsOf(leadId) : [];
        var busy = LeadBusy(team, lead) || _leadWaits.GetValueOrDefault(leadId) > 0 || team.Wake.InFlight is not null;
        HeldNotice? notice = null;
        if (team.Held.Look(ready.Keys, busy, now))
        {
            var facts = team.Held.Shown(WakeFactsOf(leadId, team, lead, prompts: false), now);
            notice = HeldNotice.Of(team.Wake, facts, now - ready.Where(result => facts.Ready.Count == 0 || facts.Ready.ContainsKey(result.Key)).Min(result => result.Value.EndedAt ?? now), now);
        }
        if (notice == team.HeldShown) return;
        var first = team.HeldShown is null;
        team.HeldShown = notice;
        ShowTeamBadges(lead);
        UpdateWatchBar();
        if (notice is null || !first) return;
        _comms.Add(leadId, CommsKind.Wake, leadId, "", notice.Text, via: "host auto-wake", detail: WakeDetail.Held);
        Diagnostics.Log($"teams: {ready.Count} results for {leadId} not collected: {notice.Reason ?? "what holds them is not certain"}");
        NotifyHeld(leadId, lead, notice);
    }

    /// <summary>The Windows notification for results a lead does not take up, once for each time they begin to show; a click goes to the lead's pane.</summary>
    private void NotifyHeld(string leadId, SessionPane lead, HeldNotice notice)
    {
        if (!_preferences.TeamNotifications || WindowInView || _tray is null) return;
        var shown = _tray.Notify(notice.Title, TeamAgentName(lead.Descriptor.AgentId) + " in “" + lead.Label + "”" + "\n" + notice.Detail, () => DispatcherQueue.TryEnqueue(() =>
        {
            ShowFromTray();
            if (PaneById(leadId) is { } target) GoToPane(target);
        }));
        Diagnostics.Log($"teams: notification for {leadId} with results not collected: {(shown ? "shown" : "not taken")}");
    }

    /// <summary>The button beside such a notice: resumes the lead, or shows its pane where a click cannot.</summary>
    private async void AnswerHeld(string leadId)
    {
        if (_paneTeams.GetValueOrDefault(leadId)?.HeldShown is not { } notice || PaneById(leadId) is not { } lead) return;
        GoToPane(lead);
        if (notice.CanWake) await ScanWakeAsync(leadId, pressed: true);
    }
}
