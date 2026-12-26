using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Sessions;

namespace Sic.App;

/// <summary>
/// What tabs and panes are called, and what their hover cards say. A pane's name follows a ladder (SessionPane.DisplayName):
/// (1) a name given by hand, the conversation's local name or the pane's own; (2) an active sub-agent's role; (3) its
/// conversation's title from its agent's history, adopted onto the pane's saved title by <see cref="SyncAutoTitlesAsync"/>
/// with Settings → Layout → Auto-name sessions on; (4) with it on, the title the agent sets on its terminal, fenced
/// (LiveTitleFence) and held in memory only; and (5) the title SicTerm made, agent and folder. A tab is called by its own
/// name, else by its first pane's. The strip trims names at a word (TabLabels.TruncateWords), the selected tab wider with
/// Expand selected tab on.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The tab's full name: its own, given by hand, or its first pane's by the ladder.</summary>
    private string HostTitle(TabHost host) =>
        host.Saved.CustomTitle is { } own ? own : host.Panes.Count > 0 ? host.Panes[0].DisplayName : DisplayTitle(host.Saved);

    /// <summary>The tab's name without the harness name, which its agent tile says.</summary>
    private string HostLabel(TabHost host) => TabLabels.WithoutAgentName(HostTitle(host));

    /// <summary>
    /// The strip's name for the tab, trimmed at a word: 28 characters for every tab, and with Expand selected tab on 60 for the
    /// selected one (<see cref="TabLabels.TabCharacters"/>), in the width the strip has for them (<see cref="FitTabs"/>).
    /// </summary>
    internal void RefreshTabLabel(TabHost host)
    {
        if (host.Panes.Count == 0) return;
        var selected = ReferenceEquals(_tabs.SelectedItem, host.Item);
        var label = TabLabels.TruncateWords(HostLabel(host), TabLabels.TabCharacters(_preferences.ExpandSelectedTab, selected));
        if (host.Title.Text != label) host.Title.Text = label;
        QueueTabFit();
    }

    /// <summary>
    /// Settings → Layout's switches applied to what shows now: every pane's name and every tab's (Auto-name sessions, Expand
    /// selected tab), the sidebar's rows (Sidebar details, Show agent names, Show subfolder names, Hide inactive workspaces), and the history's titles adopted
    /// again for Auto-name sessions.
    /// </summary>
    private void ApplyLayoutPreferences()
    {
        foreach (var pane in AllPanes) { pane.RefreshName(); pane.RefreshStatusMark(); }
        foreach (var host in _open.Values.ToList()) PaintTabStatus(host);
        RefreshBlink();
        RefreshWorkspacePanel();
        RefreshConversationRows();
        _ = SyncAutoTitlesAsync();
    }

    // ---- Titles from the agents' histories ----

    /// <summary>Whether a title from an agent's history may name a pane: one that says something of the conversation.</summary>
    private static bool WorthAdopting(string? title) => !TabLabels.IsPlaceholderTitle(title) && ConversationTitles.IsMeaningful(title);

    /// <summary>
    /// With Auto-name sessions on, gives each linked pane with no name by hand, not an active sub-agent, its conversation's
    /// title from the catalog, where that title says something (not a placeholder, not a slash command): saved as the pane's
    /// title, so its header, its tab, the strip and the sidebar follow it. A title its agent gave is always taken; one made from
    /// the first request (Conversation.TitleFromPrompt) only over SicTerm's own title or another made so, never over a title its
    /// agent gave, and it is saved marked so a live terminal title still stands over it. Run when a pane is linked to its
    /// conversation, after every history refresh (a Codex thread renamed, an agent naming its session, the refreshes after a
    /// turn, <see cref="ScheduleTitleRefresh"/>), and when the switch is turned on.
    /// </summary>
    internal async Task SyncAutoTitlesAsync()
    {
        if (_closing || !_preferences.AutoNameSessions) return;
        bool Wanted(SessionPane pane) => !pane.Closing && pane.Descriptor.SessionId is not null && !pane.HasCustomName && !IsActiveChild(pane);
        var panes = AllPanes.Where(Wanted).ToList();
        if (panes.Count == 0) return;
        var keys = panes.Select(pane => TabLabels.Key(pane.Descriptor.AgentId, pane.Descriptor.SessionId!)).Distinct(StringComparer.Ordinal).ToList();
        Dictionary<string, (string Title, bool FromPrompt)> titles;
        try { titles = (await Task.Run(() => _catalog.Find(keys))).ToDictionary(conversation => conversation.Key, conversation => (conversation.Title, conversation.TitleFromPrompt), StringComparer.Ordinal); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("auto titles: the catalog could not be read: " + exception.Message); return; }
        if (_closing || !_preferences.AutoNameSessions) return;
        var changed = new List<TabHost>();
        foreach (var pane in panes)
        {
            // Asked again: a rename, a close or a sub-agent's start may have come while the catalog was read.
            if (!Wanted(pane) || pane.Descriptor.SessionId is not { } id) continue;
            if (!titles.TryGetValue(TabLabels.Key(pane.Descriptor.AgentId, id), out var found) || !WorthAdopting(found.Title)) continue;
            var (title, fromPrompt) = found;
            // A title made from the request never stands over a different one its agent gave (the same words only change their mark).
            if (!TabLabels.TakesHistoryTitle(pane.Descriptor, title, fromPrompt)) continue;
            pane.UpdateIdentity(pane.Descriptor with { Title = title, TitleFromPrompt = fromPrompt });
            if (HostOf(pane) is not { } host) continue;
            host.Saved = host.Saved with { Panes = host.Panes.Select(item => item.Descriptor).ToList() };
            host.Item.Tag = host.Saved;
            if (!changed.Contains(host)) changed.Add(host);
        }
        if (changed.Count == 0) return;
        RefreshTabStatus(changed);
        SaveLayout();
    }

    // ---- Refreshes for titles the agents give after a turn ----

    /// <summary>
    /// When a turn's end is followed by history refreshes for a pane still waiting on its agent's title: OpenCode
    /// names a session after its first reply and Antigravity a few seconds after its first request (December 19, 2026), and no
    /// refresh ran between a pane's link and the next close or launch, so their titles never reached a running pane.
    /// </summary>
    internal static readonly TimeSpan[] TurnEndTitleDelays = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(20)];

    /// <summary>When a pane's link is followed by one, for an agent whose turn ends without a signal SicTerm hears.</summary>
    internal static readonly TimeSpan LinkTitleDelay = TimeSpan.FromSeconds(15);

    /// <summary>Due times close together are one refresh: those within this of the earliest are taken with it.</summary>
    private static readonly TimeSpan TitleRefreshSlack = TimeSpan.FromSeconds(1);

    private readonly Dictionary<string, List<DateTimeOffset>> _titleRefreshDue = new(StringComparer.Ordinal);
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _titleRefreshTimer;

    /// <summary>Whether a history refresh may still bring the pane a title from its agent: <see cref="SyncAutoTitlesAsync"/> would take one.</summary>
    private bool WaitsOnAgentTitle(SessionPane pane) => _preferences.AutoNameSessions && !_closing && !pane.Closing && pane.Descriptor.SessionId is not null
        && !pane.HasCustomName && !IsActiveChild(pane) && pane.AwaitsAgentTitle && HostOf(pane) is not null;

    /// <summary>
    /// Asks for history refreshes <paramref name="delays"/> from now for the pane, so a title its agent gives after a turn or a
    /// link names it while it runs. Each pane keeps its due times (a later turn's join those still to come, the latest four
    /// kept), one timer serves every pane, due times close together make one refresh, and a refresh under way is waited for
    /// rather than doubled (<see cref="RefreshHistoryAsync"/>). A pane that has its agent's title, a name by hand, or has closed
    /// by then asks for none; nothing is asked in the smoke, whose own refreshes it counts, or once the window closes.
    /// </summary>
    private void ScheduleTitleRefresh(SessionPane pane, params TimeSpan[] delays)
    {
        if (_closing || _options.SmokeTest || !_preferences.AutoNameSessions || delays.Length == 0) return;
        var now = DateTimeOffset.UtcNow;
        var due = _titleRefreshDue.TryGetValue(pane.Descriptor.Id, out var kept) ? kept : _titleRefreshDue[pane.Descriptor.Id] = [];
        foreach (var delay in delays)
        {
            var at = now + delay;
            if (!due.Any(existing => (existing - at).Duration() < TitleRefreshSlack)) due.Add(at);
        }
        // At most a link's and a turn's few times stand for a pane: the latest few.
        due.Sort();
        if (due.Count > 4) due.RemoveRange(0, due.Count - 4);
        ArmTitleRefreshTimer(now);
    }

    private void ArmTitleRefreshTimer(DateTimeOffset now)
    {
        if (_closing || _titleRefreshDue.Count == 0) { _titleRefreshTimer?.Stop(); return; }
        var next = _titleRefreshDue.Values.SelectMany(times => times).DefaultIfEmpty(now).Min();
        if (_titleRefreshTimer is null)
        {
            _titleRefreshTimer = DispatcherQueue.CreateTimer();
            _titleRefreshTimer.IsRepeating = false;
            _titleRefreshTimer.Tick += (_, _) => TitleRefreshDue();
        }
        _titleRefreshTimer.Stop();
        var wait = next - now;
        _titleRefreshTimer.Interval = wait < TimeSpan.FromMilliseconds(250) ? TimeSpan.FromMilliseconds(250) : wait;
        _titleRefreshTimer.Start();
    }

    /// <summary>The timer's tick: drops the panes that no longer wait, takes the due times reached, and runs one refresh for them.</summary>
    private void TitleRefreshDue()
    {
        if (_closing) { _titleRefreshDue.Clear(); _titleRefreshTimer?.Stop(); return; }
        var now = DateTimeOffset.UtcNow;
        var refresh = false;
        foreach (var (paneId, times) in _titleRefreshDue.ToList())
        {
            if (PaneById(paneId) is not { } pane || !WaitsOnAgentTitle(pane)) { _titleRefreshDue.Remove(paneId); continue; }
            if (times.RemoveAll(at => at <= now + TitleRefreshSlack) > 0) refresh = true;
            if (times.Count == 0) _titleRefreshDue.Remove(paneId);
        }
        // The refresh ends by adopting the titles found (RefreshOnceAsync → SyncAutoTitlesAsync).
        if (refresh) _ = RefreshHistoryAsync();
        ArmTitleRefreshTimer(now);
    }

    // ---- Titles the agents set on their terminals ----

    /// <summary>
    /// Advances each pane's fenced terminal title (RefreshPresence's timer) and keeps the fence off for active sub-agents; true
    /// when a pane's name may have changed, so the tab and the sidebar are drawn again.
    /// </summary>
    private bool AdvanceLiveTitles(TabHost host, DateTimeOffset now)
    {
        var renamed = false;
        foreach (var pane in host.Panes)
        {
            var suppressed = IsActiveChild(pane);
            var changed = pane.LiveTitleSuppressed != suppressed;
            pane.LiveTitleSuppressed = suppressed;
            if (pane.LiveTitle.Advance(now) && _preferences.AutoNameSessions) changed = true;
            if (!changed) continue;
            pane.RefreshName();
            renamed = true;
        }
        return renamed;
    }

    // ---- Agent teams, as names and rows see them ----

    /// <summary>Whether the pane is a sub-agent whose lead is still open.</summary>
    private bool IsActiveChild(SessionPane pane) => _paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { LeadId: { } lead } && PaneById(lead) is not null;

    /// <summary>The open sub-agents a pane leads, in the order it started them.</summary>
    private List<SessionPane> FollowersOf(SessionPane lead) => _paneTeams
        .Where(entry => entry.Value.LeadId == lead.Descriptor.Id)
        .OrderBy(entry => entry.Value.LaunchedAt)
        .Select(entry => PaneById(entry.Key)).OfType<SessionPane>().Where(pane => !pane.Closing).ToList();

    /// <summary>The pane's part in an agent team, said on its hover card. Of a sub-agent not joined to its lead, what its header's tooltip says.</summary>
    private string? TeamNote(SessionPane pane)
    {
        if (pane.NotJoinedTip is { } apart) return apart;
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { LeadId: { } leadId } child && PaneById(leadId) is { } lead)
            return "Sub-agent of " + lead.Label + (child.Role is { Length: > 0 } role ? " · " + role : "");
        var followers = FollowersOf(pane).Count;
        return followers == 0 ? null : "Leads " + (followers == 1 ? "1 sub-agent" : followers + " sub-agents");
    }

    // ---- Hover cards ----

    /// <summary>What a pane is doing, in the words its tab's tooltip uses.</summary>
    private static string PaneStateText(SessionPane pane) => pane.Session.Words;

    /// <summary>The model the pane's header names, when it names one.</summary>
    private static string? ModelOf(SessionPane pane) => pane.ContextModelText is { Length: > 0 } model ? model : null;

    /// <summary>
    /// For a pane named by hand (or a tab, <paramref name="renamed"/>), the title its agent gave it, which the name stands over:
    /// its terminal's, with Auto-name sessions on, or its history's; null when there is none or it is the name shown.
    /// </summary>
    private string? AgentTitleOf(SessionPane pane, string shown, bool renamed)
    {
        if (!renamed) return null;
        var natural = (_preferences.AutoNameSessions ? pane.LiveTitle.Adopted : null)
            ?? (pane.AwaitsAgentTitle ? null : pane.Descriptor.Title);
        return natural is not null && natural != shown ? natural : null;
    }

    /// <summary>
    /// The first request as written, for a pane named from it with its opening trimmed (TabLabels.ShortenPromptTitle) or named
    /// by its live terminal title over it; null when the name shown is the request's own words or another name stands.
    /// </summary>
    private static string? FirstRequestOf(SessionPane pane, string shown) =>
        pane.Descriptor.TitleFromPrompt && !pane.HasCustomName && pane.Descriptor.Title is var request && request != shown ? request : null;

    private HoverFacts PaneFacts(SessionPane pane)
    {
        var shown = pane.DisplayName;
        return new HoverFacts(shown, pane.Descriptor.AgentId, Theme.PaneAgentName(pane.Descriptor, _preferences.Agents), ModelOf(pane), pane.Descriptor.WorkingDirectory, PaneStateText(pane),
            AgentTitleOf(pane, shown, pane.HasCustomName), TeamNote(pane), FirstRequest: FirstRequestOf(pane, shown));
    }

    private HoverFacts HostFacts(TabHost host, string state)
    {
        var first = host.Panes[0];
        var shown = HostTitle(host);
        return new HoverFacts(shown, first.Descriptor.AgentId, Theme.PaneAgentName(first.Descriptor, _preferences.Agents), ModelOf(first), first.Descriptor.WorkingDirectory, state,
            AgentTitleOf(first, shown, host.Saved.CustomTitle is not null || first.HasCustomName), TeamNote(first), host.Panes.Count - 1,
            host.Saved.CustomTitle is null ? FirstRequestOf(first, shown) : null);
    }

    /// <summary>The tab's tooltip, a hover card, made once and brought up to date; its words are kept as text too (<see cref="TabHost.TipText"/>).</summary>
    private void ShowTabCard(TabHost host, string state)
    {
        host.TipText = HostTitle(host) + "\n" + host.Panes[0].Descriptor.WorkingDirectory + "\n" + state;
        if (host.Card is null)
        {
            host.Card = new HoverCard(_theme);
            ToolTipService.SetToolTip(host.Item, host.Card.Tip);
        }
        host.Card.Show(HostFacts(host, state));
    }

    /// <summary>A hover card set as <paramref name="element"/>'s tooltip.</summary>
    private HoverCard HoverCardOn(Microsoft.UI.Xaml.DependencyObject element)
    {
        var card = new HoverCard(_theme);
        ToolTipService.SetToolTip(element, card.Tip);
        return card;
    }
}
