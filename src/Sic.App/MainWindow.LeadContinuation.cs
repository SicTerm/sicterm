using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// A lead's work goes on in a fresh conversation of the same agent, in the same pane and folder (<see cref="LeadTransfer"/>): its sub-agents run on, and they and its tasks go over. Only the user begins it, from the pane's menu or from
/// the notice a lead's <c>checkpoint</c> asks for, and after they have seen the very text the fresh lead gets (<see cref="ContinuationBrief"/>). The tool itself opens, closes and starts nothing. No approval goes over,
/// Direct stays as it is, and what the lead has used of its hourly limits stays used. YOLO goes over where the lead has it and Settings allows it, and the question says so (<see cref="ContinuationYolo"/>).
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>One fresh lead on its way: what it is started with, and what is put back when it does not start.</summary>
    /// <param name="Team">The earlier lead's record.</param>
    /// <param name="From">The earlier conversation; null where it is not known.</param>
    /// <param name="Prompt">Its first message; null for an agent that is given none with its launch.</param>
    /// <param name="Folder">The folder of its brief.</param>
    /// <param name="Yolo">What the user was told becomes of YOLO.</param>
    private sealed record FreshLead(PaneTeam Team, string? From, string? Prompt, string Folder, YoloCarry Yolo)
    {
        /// <summary>The pane as it was; null while nothing was changed.</summary>
        public SavedPane? Was { get; set; }
        public LeadTransfer? Transfer { get; set; }
    }

    /// <summary>The leads that are being followed by a fresh one. Their panes are given no other conversation meanwhile (LinkPaneAsync, StartNewHereAsync).</summary>
    private readonly PendingContinuations _continuing = new();

    private const string ContinueText = "Continue in a fresh lead…";

    private void WireLeadContinuation(SessionPane pane) => pane.ExtendingMenu += (source, menu) =>
    {
        if (!source.IsRunning || source.Descriptor.Host is not null || _paneTeams.GetValueOrDefault(source.Descriptor.Id) is not { LeadId: null, Equipped: true } team) return;
        var item = new MenuFlyoutItem { Text = team.Continuation.IsPending(DateTimeOffset.UtcNow) ? ContinueText + " (suggested)" : ContinueText, Icon = new FontIcon { Glyph = "\uE72A", FontFamily = Theme.Icons } };
        ToolTipService.SetToolTip(item, "Ends this conversation and begins a new one here. Its sub-agents run on, and they and its tasks go over. You see what the new one is told first.");
        item.Click += (_, _) => _ = ContinueInFreshLeadAsync(source);
        menu.Items.Add(item);
    };

    // ---- the lead's word ----

    /// <summary><c>checkpoint</c>: keeps the lead's words with its pane's record, and tells the user where it asks for that. It opens, closes and starts nothing, and the user's answer is not waited for.</summary>
    /// <param name="submitted">When the user had last submitted a line in the pane as the call came: a later one may be of another conversation, whose checkpoint this is not.</param>
    private JsonObject CheckpointCall(LeadCall call, JsonObject parameters, DateTimeOffset? submitted)
    {
        var id = call.Lead;
        var lead = TeamPolicy.Lead(_preferences.AllowAgentTeams, TeamCallerOf(id) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running."));
        if (!lead.Allowed) throw lead.ToRefusal();
        if (RecordsHeld) throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm is closing.");
        if (LeftBehind(call)) throw new TeamRefusal(TeamRefusal.OtherConversation, "This pane is in another conversation now. Nothing was kept.");
        if (PaneById(id) is not { Descriptor.Host: null } pane || _paneTeams.GetValueOrDefault(id) is not { } team) throw new TeamRefusal(TeamRefusal.HostNotAllowed, "Only a lead on this PC can be followed by a fresh one. Nothing was kept.");
        if (SubmittedSince(id, DateTimeOffset.MinValue) != submitted)
            throw new TeamRefusal(TeamRefusal.Unavailable, "A line was entered in this pane while the call was under way. Nothing was kept; call checkpoint again.");
        var now = DateTimeOffset.UtcNow;
        var asks = LeadCheckpoint.Requests(parameters);
        team.Checkpoint = LeadCheckpoint.Of(parameters, call.Caller(LeadIsIn(id)), now);
        var answer = new JsonObject { ["kept"] = true, ["shortened"] = team.Checkpoint.Shortened };
        if (!asks) return answer;
        if (team.Continuation.Ask(now)) OfferFreshLead(pane);
        answer["status"] = ContinuationRequest.AwaitingUser;
        return answer;
    }

    /// <summary>Tells the user that a lead suggests a fresh one, in none of the lead's words. The button opens the question, which is what starts anything.</summary>
    private void OfferFreshLead(SessionPane pane)
    {
        var look = new Button { Content = "Look at it…" };
        look.Click += (_, _) => _ = ContinueInFreshLeadAsync(pane);
        Notify(InfoBarSeverity.Informational, "A lead suggests going on in a fresh conversation", $"{TeamAgentName(pane.Descriptor.AgentId)} in {pane.Label} left a checkpoint for it. Nothing happens unless you start it, here or from the pane’s menu.", look);
    }

    // ---- what it is about ----

    private ContinuationGates GatesOf(SessionPane pane)
    {
        var id = pane.Descriptor.Id;
        var team = _paneTeams.GetValueOrDefault(id);
        var children = _paneTeams.Values.Where(child => child.LeadId == id).ToArray();
        return new(_preferences.AllowAgentTeams, IsChild: team?.LeadId is not null || pane.Descriptor.Team is not null, Equipped: team?.Equipped == true, Local: pane.Descriptor.Host is null, DirectOn: team?.DirectOn == true, pane.IsRunning,
            _pendingByLead.GetValueOrDefault(id) + (team?.Reserved ?? 0), children.Any(child => child.Launching), children.Any(child => Volatile.Read(ref child.Sending) != 0 || child.SendingRequest is not null),
            RecordsHeld, Closing: Leaving(pane) || CloseDecided(pane) || pane.IsGone, Unnamed: team?.Transfer is { IsPending: true });
    }

    /// <summary>The lead's sub-agents that go over, joined or not: all but those that another conversation of the pane is known to have started.</summary>
    private List<CarriedAgent> CarriedOf(string leadId, string? from) =>
    [
        .. _paneTeams.Where(entry => entry.Value.LeadId == leadId && PaneById(entry.Key) is not null && !TeamWake.IsElsewhere(entry.Value.LeadConversation, from))
            .Select(entry => new CarriedAgent(entry.Key, entry.Value.LeadConversation, entry.Value.LeadLaunch, entry.Value.Joined, PaneById(entry.Key)!.Descriptor.Team?.Lead)),
        .. UnjoinedPanes(leadId).Where(pane => TeamWake.SameConversation(pane.Descriptor.Team!.Lead.SessionId, from)).Select(pane => new CarriedAgent(pane.Descriptor.Id, null, null, null, pane.Descriptor.Team!.Lead))
    ];

    /// <summary>The lead's tasks, unless they are known to be of another conversation than the one that is followed.</summary>
    private LeadTaskList TasksToCarry(string leadId, string? from) => TasksOf(leadId) is var tasks && TeamWake.IsElsewhere(tasks.Session, from) ? tasks.Cleared(from) : tasks;

    private ContinuationFacts FactsOf(SessionPane pane, string? from)
    {
        var id = pane.Descriptor.Id;
        return new(TeamAgentName(pane.Descriptor.AgentId), pane.Descriptor.WorkingDirectory, TasksToCarry(id, from),
        [
            .. CarriedOf(id, from).Select(agent =>
            {
                var its = PaneById(agent.PaneId)!;
                var (name, tool) = (TeamPaneName(agent.PaneId), TeamAgentName(its.Descriptor.AgentId));
                if (_paneTeams.GetValueOrDefault(agent.PaneId) is { Turns: { } turns } child) return ContinuationAgent.Of(name, tool, child.Role, turns, child.WorktreeShown);
                var record = its.Descriptor.Team!;
                return new ContinuationAgent(name, tool, record.Role, "not joined to its lead, as " + NotJoinedReason(agent.PaneId), record.Control, [], null, record.Worktree);
            })
        ], DateTimeOffset.UtcNow);
    }

    // ---- the user's click ----

    /// <summary>
    /// Goes on in a fresh lead, once the user has seen what it is told and has said yes. Everything is looked at before the question, after it, and once more as the pane changes over. Where the fresh conversation does not start,
    /// all is as it was before, and the earlier one can be resumed.
    /// </summary>
    private async Task ContinueInFreshLeadAsync(SessionPane pane)
    {
        const string not = "The lead was not changed";
        var id = pane.Descriptor.Id;
        if (!_continuing.Begin(id)) return;
        FreshLead? fresh = null;
        string? folder = null;
        var ended = false;
        try
        {
            if (_paneTeams.GetValueOrDefault(id) is not { } team || _dialogsOpen > 0) return;
            void Require(bool over = false, bool unnamed = false)
            {
                var gates = GatesOf(pane);
                if (ContinuationPolicy.Check(unnamed ? gates with { Unnamed = false } : gates, over) is { Allowed: false } no) throw no.ToRefusal();
                if (!ReferenceEquals(_paneTeams.GetValueOrDefault(id), team)) throw new TeamRefusal(TeamRefusal.Unavailable, "The lead was started again meanwhile.");
            }
            // A lead that has only just taken over may have named its conversation since: the look settles that, and only then is it asked for.
            Require(unnamed: true);
            await SeeConversationAsync(id, always: true);
            Require();
            var from = LeadIsIn(id) ?? ConversationOf(pane, team).SessionId;
            string[] Carried() => [.. CarriedOf(id, from).Select(agent => agent.PaneId).Order(StringComparer.Ordinal)];
            // With the facts, which the brief is made of while the team goes on.
            var facts = FactsOf(pane, from);
            var (carried, shownTasks) = (Carried(), pane.Descriptor.Tasks);
            var left = team.Checkpoint;
            var checkpoint = left is not null && !TeamWake.IsElsewhere(left.Session, from) ? left : null;
            var brief = await Task.Run(() => ContinuationBrief.Compose(facts, checkpoint));
            Require();
            if (_dialogsOpen > 0) return;
            var direct = team.DirectOn;
            var yolo = YoloOf(pane, team.Tool);
            var yes = await ConfirmFreshLeadAsync(facts, checkpoint, brief, direct, yolo);
            team.Continuation.Answered();
            if (!yes) return;
            Require();
            // What was agreed to is what was shown.
            void RequireShown()
            {
                if (TeamWake.IsElsewhere(LeadIsIn(id), from)) throw new TeamRefusal(TeamRefusal.OtherConversation, "The pane is in another conversation than the one that was shown. Open it again to see it as it is now.");
                if (!carried.SequenceEqual(Carried()) || !ReferenceEquals(shownTasks, pane.Descriptor.Tasks) || team.DirectOn != direct || !ReferenceEquals(left, team.Checkpoint))
                    throw new TeamRefusal(TeamRefusal.SettingsChanged, "The lead's team, its tasks or its checkpoint changed since the question was shown. Open it again to see it as it is now.");
                if (ContinuationYolo.Refusal(yolo, YoloOf(pane, team.Tool)) is { } no) throw no.ToRefusal();
            }
            RequireShown();
            var tool = team.Tool;
            var briefs = folder = TaskFiles.NewChildFolder(AgentAdapters.Of(tool), _options.DataDirectory, Path.GetTempPath());
            var path = await Task.Run(() => brief.Write(briefs));
            Require();
            RequireShown();
            // OpenCode takes a first message only through a plugin that would stand in for the one its lead is woken by, so it gets the line in its prompt, for the user to send.
            var line = ContinuationBrief.Pointer(path);
            ended = true;
            if (!await EndLeadAsync(pane)) throw new TeamRefusal(TeamRefusal.Unavailable, "The earlier conversation did not end.");
            // A call the lead made last may still be on its way out.
            for (var looks = 0; looks < 50 && ContinuationPolicy.IsUnderWay(GatesOf(pane)); looks++) await Task.Delay(100, _lifetime.Token);
            Require(over: true);
            RequireShown();
            fresh = new(team, from, tool == "opencode" ? null : line, briefs, yolo);
            string? said = null;
            var start = fresh;
            var runs = await pane.ResumeOnceAsync(() => StartPaneAsync(pane, new(ContinueText.TrimEnd('…'), DateTimeOffset.UtcNow), text => said = text, again: true, start));
            if (!runs || fresh.Transfer is null) throw new TeamRefusal(TeamRefusal.Unavailable, said ?? (runs ? "Another start of the pane came first." : "The fresh conversation did not start."));
            Diagnostics.Log($"teams: {id} goes on in a fresh conversation, with {carried.Length} sub-agents and {fresh.Transfer.TasksBefore?.Open.Count() ?? 0} open tasks");
            if (tool == "opencode") await GiveLineAsync(pane, line);
            else NotifyBriefly("The lead goes on in a fresh conversation", "The earlier one is in Sessions.");
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // One whose agent runs has begun, whatever else came of its start.
            if (fresh?.Transfer is not null && pane.IsRunning) { ShowError(exception.Message); return; }
            if (fresh is not null) PutBack(pane, fresh);
            if (folder is { } unread) _ = Task.Run(() => ContinuationBrief.Drop(unread));
            if (_closing || Leaving(pane) || CloseDecided(pane)) return;
            if (!ended || pane.IsRunning) { Notify(InfoBarSeverity.Warning, not, exception.Message); return; }
            var resume = new Button { Content = "Resume the earlier conversation" };
            resume.Click += (_, _) => _ = ResumePaneAsync(pane, new("the notice of a fresh lead that did not start", DateTimeOffset.UtcNow));
            Notify(InfoBarSeverity.Warning, "The fresh lead did not start", exception.Message + " The earlier conversation has ended and is as it was, with its sub-agents and tasks.", resume);
        }
        finally { _continuing.End(id); }
    }

    /// <summary>What becomes of YOLO with the pane and Settings as they are now.</summary>
    private YoloCarry YoloOf(SessionPane pane, string tool) => ContinuationYolo.Of(pane.Descriptor, tool, _preferences.AllowYoloMode);

    /// <summary>The earlier conversation's agent is asked to exit, and stopped when it has not in time, as the question says.</summary>
    private async Task<bool> EndLeadAsync(SessionPane pane)
    {
        await ExitPanesAsync([pane]);
        if (pane.IsRunning && pane.Terminal is { } terminal) await terminal.StopAsync();
        for (var looks = 0; looks < 50 && pane.IsRunning; looks++) await Task.Delay(100, _lifetime.Token);
        return !pane.IsRunning;
    }

    /// <summary>The question: what ends, what goes over and what does not, and the brief exactly as the fresh lead reads it.</summary>
    private async Task<bool> ConfirmFreshLeadAsync(ContinuationFacts facts, LeadCheckpoint? checkpoint, ContinuationBrief brief, bool direct, YoloCarry yolo)
    {
        var agent = facts.Agent;
        var content = new StackPanel { Spacing = 10, MinWidth = 420 };
        void Say(string text, bool warns = false)
        {
            var line = _theme.BodyText(text, 13);
            if (warns) line.Foreground = _theme.WarningInk;
            line.TextWrapping = TextWrapping.Wrap; line.TextTrimming = TextTrimming.None;
            content.Children.Add(line);
        }
        Say($"This conversation ends and stays in Sessions. {agent} begins a new one in this pane, in the same folder, with your options from Settings. If it has not ended after {ExitBudget.TotalSeconds:0} seconds, it is stopped, along with whatever it is doing.");
        var (count, open) = (facts.Agents.Count, facts.Tasks.Open.Count());
        Say((count == 0 ? "No sub-agents go over" : count == 1 ? "1 sub-agent goes over and runs on: " : count + " sub-agents go over and run on: ")
            + string.Join(", ", facts.Agents.Select(item => (item.Role is { Length: > 0 } role ? role : item.Agent) + (item.Control == ChildControl.User ? " (yours, and stays so)" : ""))) + ". " + (open == 1 ? "1 open task goes over." : open + " open tasks go over."));
        Say((direct ? "Direct is on and stays on." : "Direct is off and stays off.") + " Approvals you gave for sub-agents do not go over, and what was used of the hourly limits stays used.");
        if (ContinuationYolo.Words(yolo) is { } words) Say(words, warns: yolo == YoloCarry.Carries);
        Say(checkpoint is null ? "The lead left no checkpoint, so the new one gets SicTerm’s record alone." : "The lead’s checkpoint is from " + TurnTiming.Ago(DateTimeOffset.UtcNow - checkpoint.At) + "."
            + (brief.Shortened ? " Not all of it fits." : "") + (brief.Hidden > 0 ? " " + Sic.Core.Shell.RedactedCopy.Words(brief.Hidden) : ""));
        content.Children.Add(_theme.Eyebrow("What the new lead is given to read"));
        var text = new TextBlock { Text = brief.Body, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = Theme.Mono, Padding = new Thickness(10, 8, 16, 8) }.Sized(12);
        AutomationProperties.SetName(text, "What the new lead is given to read");
        content.Children.Add(new Border
        {
            Child = new ScrollViewer { Content = text, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6)
        });
        var dialog = Dialog("Continue in a fresh lead?", new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, "Start fresh lead");
        // An Enter meant for a terminal is not to end a conversation.
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.Resources["ContentDialogMaxWidth"] = 720.0;
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        // Another dialog was asked for in the same moment.
        catch (Exception exception) when (exception is not OutOfMemoryException) { return false; }
    }

    /// <summary>Puts the line that points at the brief in the prompt of an agent that takes none with its launch. The user sends it.</summary>
    private async Task GiveLineAsync(SessionPane pane, string line)
    {
        const string title = "The lead goes on in a fresh conversation";
        var (run, terminal) = (pane.CurrentRunKey, pane.Terminal);
        string? Off(bool? asks) => _closing || terminal is null || pane.Terminal != terminal || !pane.IsCurrentRun(run) ? "The pane is not running any more." : asks == true ? "Its agent waits for an answer." : null;
        var since = System.Diagnostics.Stopwatch.StartNew();
        string? refused;
        try { refused = terminal is null ? Off(false) : await InsertWhenReadyAsync(pane, terminal, line, Off, () => PromptOfLoading * 3 - since.Elapsed); }
        catch (OperationCanceledException) { return; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { refused = exception.Message; }
        if (refused is null) Notify(InfoBarSeverity.Informational, title, "The line that points at its brief is in its prompt. Press Enter there to send it.");
        else Notify(InfoBarSeverity.Warning, title, refused + " Its brief is not in the prompt. Send it this line: " + line);
    }

    // ---- the change ----

    /// <summary>
    /// The pane goes over to its fresh conversation. Called as the launch is built, with nothing awaited from here until <see cref="HandOver"/>: no call, look or save comes between the two, so none sees the tasks or the
    /// sub-agents under a conversation that is not theirs.
    /// </summary>
    /// <returns>The pane under its new identity: the same agent, folder, host and history, and YOLO only as the user was told.</returns>
    /// <exception cref="TeamRefusal">It may not, or no more. Nothing was changed.</exception>
    private SavedPane TakeOver(SessionPane pane, AgentDefinition definition, FreshLead fresh)
    {
        var id = pane.Descriptor.Id;
        if (ContinuationPolicy.Check(GatesOf(pane), ended: true) is { Allowed: false } no) throw no.ToRefusal();
        if (!ReferenceEquals(_paneTeams.GetValueOrDefault(id), fresh.Team) || !EquipsLead(pane, definition)) throw new TeamRefusal(TeamRefusal.Unavailable, "The pane is not the same lead any more, or its agent no longer gets SicTerm's team tools.");
        var was = pane.Descriptor;
        // Refused here, before anything changes, where YOLO was to go over and may not any more.
        var renewed = ContinuationYolo.Given(FreshStart.Renewed(was, NewTitle(was.AgentId, was.WorkingDirectory), was.HistoryDirectory, DateTimeOffset.UtcNow, definition.ToolId), fresh.Yolo, YoloOf(pane, definition.ToolId));
        var transfer = new LeadTransfer(fresh.From, SavedConversation.Of(renewed, definition.ToolId, renewed.SessionId), CarriedOf(id, fresh.From), was.Tasks is null ? null : TasksToCarry(id, fresh.From));
        (fresh.Was, fresh.Transfer) = (was, transfer);
        // What was said until now stays the earlier conversation's, which was known as the lead still ran.
        if (fresh.From is { } from) _commsJournal.Learn(id, id, Sic.Core.Appearance.TabLabels.Key(was.AgentId, from));
        else NoteCommsConversation(pane, leaves: true);
        // The change of the session is told at once, and a list there by then would be cleared as the earlier conversation's.
        pane.KeepNotes(null, null);
        pane.UpdateIdentity(renewed);
        ShowIdentity(pane, renewed.Title);
        return pane.Descriptor;
    }

    /// <summary>What the earlier conversation had goes to the record of the launch that was just made.</summary>
    private void HandOver(SessionPane pane, FreshLead fresh)
    {
        if (fresh.Transfer is not { } transfer || _paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { LeadId: null } team) return;
        pane.KeepNotes(transfer.Tasks, null);
        team.Transfer = transfer.IsPending ? transfer : null;
        Carry(pane.Descriptor.Id, transfer.After);
        ShowCarried(pane);
    }

    /// <summary>The fresh lead's agent named its conversation, or the user took the pane back to the one before: what waited for that is tied to it, once.</summary>
    /// <returns>False while the word is of the conversation before, which nothing is tied to.</returns>
    private bool BindTransfer(string leadId, PaneTeam team, string now)
    {
        if (team.Transfer is not { } transfer || PaneById(leadId) is not { } pane) return true;
        var back = !team.LinkGuessed && TeamWake.SameConversation(transfer.From, now) && TeamWake.SameConversation(pane.Descriptor.SessionId, now);
        if (!back && !transfer.Bind(now)) return false;
        team.Transfer = null;
        if (!RecordsHeld && pane.Descriptor.Tasks is { } tasks && !TeamWake.IsElsewhere(tasks.Session, transfer.From)) pane.KeepNotes(tasks.HandedTo(now), pane.Descriptor.Rules);
        Carry(leadId, back ? transfer.Before : transfer.After);
        ShowCarried(pane);
        QueueWakeScan(leadId);
        return true;
    }

    /// <summary>The pane goes on in a conversation that is neither the fresh lead's nor the one before it: what waited for the fresh one's name is the earlier one's again, and that one's alone.</summary>
    private void DropTransfer(SessionPane pane)
    {
        var id = pane.Descriptor.Id;
        if (_paneTeams.GetValueOrDefault(id) is not { LeadId: null, Transfer: { } transfer } team) return;
        team.Transfer = null;
        // Without a name, the list would be taken for that of whichever conversation comes next.
        if (!RecordsHeld && pane.Descriptor.Tasks is { Session: null } tasks) pane.KeepNotes(tasks.HandedTo(transfer.From), pane.Descriptor.Rules);
        Carry(id, transfer.Before);
        ShowCarried(pane);
    }

    /// <summary>
    /// The fresh conversation did not start: the pane, the tasks and the sub-agents are as they were under the earlier one. The record of the earlier launch is put back with its Direct switch as the user has it now. Its token was
    /// ended and stays so; what was charged to the hourly limits is one list for both.
    /// </summary>
    private void PutBack(SessionPane pane, FreshLead fresh)
    {
        if (fresh is not { Was: { } was, Transfer: { } transfer } || pane.IsGone) return;
        var id = pane.Descriptor.Id;
        if (_paneTeams.GetValueOrDefault(id) is { } made && !ReferenceEquals(made, fresh.Team))
        {
            made.TokenLifetime.Cancel();
            fresh.Team.DirectOn = made.DirectOn;
        }
        _paneTeams[id] = fresh.Team;
        pane.TeamEnvironment = null;
        pane.KeepNotes(null, null);
        pane.UpdateIdentity(was);
        pane.KeepNotes(transfer.TasksBefore, was.Rules);
        ShowIdentity(pane, was.Title);
        Carry(id, transfer.Before);
        pane.ReturnToPlaceholder();
        if (pane.Terminal is null && pane.ConversationKey is { } key) ShowSavedPreview(pane, key);
        pane.RefreshPreview();
        ShowCarried(pane);
    }

    /// <summary>Ties the sub-agents to a conversation of their lead's. Their processes, tokens, limits, turns and who has them are not touched. One closed since is left out.</summary>
    private void Carry(string leadId, IReadOnlyList<CarriedAgent> agents)
    {
        foreach (var agent in agents)
        {
            if (_paneTeams.GetValueOrDefault(agent.PaneId) is { } child && child.LeadId == leadId) (child.LeadConversation, child.LeadLaunch, child.Joined) = (agent.LeadConversation, agent.LeadLaunch, agent.Joined);
            if (!RecordsHeld && agent.Recorded is { } lead && PaneById(agent.PaneId) is { Descriptor.Team: { } record } pane && record.LeadPaneId == leadId && record.Lead != lead) pane.KeepTeam(record.HandedTo(lead));
        }
    }

    private void ShowCarried(SessionPane pane)
    {
        _ = _saveLayout.SaveNowAsync();
        TeamChanged(pane.Descriptor.Id);
        QueueCommsRefresh();
        QueueTeamNote(pane.Descriptor.Id);
        QueueJoins();
    }

    /// <summary>The tab of a pane whose session was replaced, as it is now.</summary>
    private void ShowIdentity(SessionPane pane, string title)
    {
        if (HostOf(pane) is not { } host) return;
        host.Saved = host.Saved with { Panes = host.Panes.Select(item => item.Descriptor).ToList() };
        if (host.Panes.Count == 1) host.Saved = host.Saved with { Title = title };
        host.Item.Tag = host.Saved;
        RefreshTabStatus(host);
        PaintTab(host);
    }
}
