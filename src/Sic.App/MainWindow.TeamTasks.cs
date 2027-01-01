using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// A lead's task list (<see cref="LeadTaskList"/>): kept with the lead's pane, changed only by the lead's own <c>tasks</c> call and
/// by a spawn or send that names a task, and shown in Team Comms under the status bar. It types into no pane and starts nothing.
/// Beside it, whether an agent still has the rules it was given (<see cref="RulesDelivery"/>): a lead is told in the answers of
/// spawn, send and wait when to call ls again, and a sub-agent gets the user's instructions with the next message from its lead.
/// </summary>
internal sealed partial class MainWindow
{
    // ---- the list ----

    /// <summary>The lead's tasks, in the conversation they were noted in alone: once its pane is known to be in another, they are gone (<see cref="LeadTaskList.InConversation"/>).</summary>
    private LeadTaskList TasksOf(string leadId) => TasksIn(leadId).Shown;

    /// <summary>The same as they are shown, and as they stay saved: what is changed in them is changed in those (<see cref="LeadTaskList.InPane"/>).</summary>
    private (LeadTaskList Shown, LeadTaskList Saved) TasksIn(string leadId)
    {
        if (PaneById(leadId) is not { Descriptor.Tasks: { } saved } pane) return (LeadTaskList.Empty, LeadTaskList.Empty);
        var tasks = saved.InPane(LeadIsIn(leadId), LinkedTo(pane), _paneTeams.GetValueOrDefault(leadId)?.Carrier is { TellsConversation: true });
        if (ReferenceEquals(tasks.Saved, saved) || RecordsHeld) return tasks;
        pane.KeepNotes(tasks.Saved, pane.Descriptor.Rules);
        SaveLayout();
        return tasks;
    }

    /// <summary>The conversation a lead's pane is linked to, where its carrier does not say which one it is in; null where that says nothing: an OpenCode pane stays linked to the one it was started in.</summary>
    private string? LinkedTo(SessionPane pane) => _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.OpenCode is { TellsConversation: true } ? null : AsItIs(pane).Conversation.SessionId;

    /// <summary>The tasks <paramref name="call"/> may know of: none of a list that is another conversation's (<see cref="LeadTaskList.SeenBy"/>).</summary>
    private LeadTaskList TasksFor(LeadCall call) => TasksSeenBy(call) ?? LeadTaskList.Empty;

    /// <summary>The same; null when the list is another conversation's, so that the call can note nothing either.</summary>
    private LeadTaskList? TasksSeenBy(LeadCall call) => PaneById(call.Lead) is { } pane ? (pane.Descriptor.Tasks ?? LeadTaskList.Empty).SeenBy(call, LeadIsIn(call.Lead), LinkedTo(pane)) : null;

    /// <summary>The conversation of a pane changed, or came to be known: tasks of another one go.</summary>
    private void SettleTasks(string paneId)
    {
        if (PaneById(paneId)?.Descriptor.Tasks is not { } before || ReferenceEquals(TasksOf(paneId), before)) return;
        QueueCommsRefresh();
    }

    /// <summary><c>tasks</c>: the lead's updates, all or none, and its open tasks as they are then.</summary>
    /// <param name="submitted">When the user had last submitted a line in the pane as the call came: a later one may be of another conversation, whose list these updates are not for.</param>
    private JsonObject TasksCall(LeadCall call, JsonObject parameters, DateTimeOffset? submitted)
    {
        var paneId = call.Lead;
        var lead = TeamPolicy.Lead(_preferences.AllowAgentTeams, TeamCallerOf(paneId) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running."));
        if (!lead.Allowed) throw lead.ToRefusal();
        var tasks = TasksSeenBy(call) ?? throw new TeamRefusal(TeamRefusal.OtherConversation, "The task list is that of another conversation of this pane. Nothing was noted.");
        IReadOnlyList<string> unblocked = [];
        if (parameters["set"] is { } given)
        {
            if (given is not JsonArray updates) throw new TeamRefusal(TeamRefusal.BadRequest, "set is a list of updates.");
            if (SubmittedSince(paneId, DateTimeOffset.MinValue) != submitted)
                throw new TeamRefusal(TeamRefusal.Unavailable, "A line was entered in this pane while the call was under way. Nothing was noted; call tasks again.");
            var changed = tasks.Apply(updates, named =>
            {
                var (_, id, child) = OwnChild(call, named, TeamPolicy.Observe);
                return (id, child.Role);
            });
            KeepTasks(paneId, changed, call);
            unblocked = changed.NewlyUnblocked(tasks);
        }
        var answer = TasksJson(call) ?? new JsonObject { ["open"] = new JsonArray(), ["done"] = 0 };
        // Told, and nothing more: they are blocked until the lead says otherwise.
        if (unblocked.Count > 0) answer["newly_unblocked"] = LeadTaskList.Names(unblocked);
        answer["parallel"] = ParallelNoteOf(call);
        return answer;
    }

    private JsonObject? TasksJson(LeadCall call) => TasksFor(call).Json(pane => TaskAgentAt(call.Lead, pane), TeamPaneName);

    /// <summary>Keeps the list, which is of the conversation it names; one that names none yet is of the one <paramref name="call"/> came from, or else of the pane's.</summary>
    private void KeepTasks(string leadId, LeadTaskList tasks, LeadCall? call = null)
    {
        // As every record of a team's: nothing of it changes on disk once SicTerm is to quit.
        if (RecordsHeld) throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm is closing.");
        if (PaneById(leadId) is not { } pane) return;
        var now = LeadIsIn(leadId);
        tasks = tasks.InConversation(tasks.Session ?? (call is null ? now : call.Caller(now)) ?? LinkedTo(pane));
        if (ReferenceEquals(pane.Descriptor.Tasks, tasks)) return;
        pane.KeepNotes(tasks, pane.Descriptor.Rules);
        SaveLayout();
        QueueCommsRefresh();
    }

    /// <summary>The task a spawn or send names (<c>task_id</c>), checked before anything is started or typed; null when it names none.</summary>
    private string? TaskNamed(LeadCall call, JsonObject parameters) => Text(parameters, "task_id") is { } id ? TasksFor(call).ToGive(id).Id : null;

    /// <summary>
    /// A spawn or send that named a task went: its sub-agent is on it. A task the lead took off the list meanwhile stays off, and a done one that the list has no room for any more stays done, which
    /// <paramref name="answer"/> then says: the sub-agent has its work by now, so that is no refusal.
    /// </summary>
    private void PutOnTask(LeadCall call, string? task, string childId, string? role, JsonObject answer)
    {
        if (task is null || RecordsHeld || TasksFor(call) is not { } tasks || tasks.Tasks.FirstOrDefault(item => item.Id == task) is not { } named) return;
        if (tasks.HasRoomFor(named)) KeepTasks(call.Lead, tasks.Given(task, childId, role), call);
        else answer["task_note"] = LeadTaskList.NotReopened(task);
    }

    /// <summary>A sub-agent was joined to its lead again: one that is in another pane than before has its tasks there from now on.</summary>
    private void TasksFollow(SessionPane pane, string leadId)
    {
        if (RecordsHeld || pane.Descriptor.Team is not { FormerPaneId: { } former } team) return;
        pane.KeepTeam(team with { FormerPaneId = null });
        KeepTasks(leadId, TasksIn(leadId).Saved.Moved(former, pane.Descriptor.Id));
        SaveLayout();
    }

    /// <summary>Where the sub-agent of <paramref name="paneId"/> stands for the task it is on.</summary>
    private TaskAgent TaskAgentAt(string leadId, string paneId)
    {
        if (PaneById(paneId) is null) return TaskAgent.Closed;
        if (_paneTeams.GetValueOrDefault(paneId) is not { Turns: { } turns } child || child.LeadId != leadId) return TaskAgent.NotJoined;
        return turns.State switch
        {
            ChildState.Exited => TaskAgent.Exited,
            ChildState.Quota => TaskAgent.AtLimit,
            ChildState.Idle when TeamSpine.Failed(turns) => TaskAgent.Failed,
            _ => TaskAgent.OnIt
        };
    }

    /// <summary>Whether the count limits leave room for one more sub-agent of <paramref name="leadId"/>'s now; a refusal too for a pane that may not direct.</summary>
    private TeamDecision SlotOf(string leadId)
    {
        if (TeamCallerOf(leadId) is not { } caller || PaneById(leadId) is not { } lead || _paneTeams.GetValueOrDefault(leadId) is not { } team)
            return TeamDecision.Refuse(TeamRefusal.Unavailable, "This pane is no longer running.");
        var allowed = TeamPolicy.Lead(_preferences.AllowAgentTeams, caller);
        return !allowed.Allowed ? allowed : TeamPolicy.Room(TeamLimitsNow, RunningChildrenOf(leadId, team), TeamLimits.LastHour(team.Spawns, DateTimeOffset.UtcNow), LiveOrStarting(lead) + 1);
    }

    // ---- the rules an agent has ----

    private RulesDelivery RulesOf(SessionPane pane, PaneTeam team) => team.Rules ??= new(pane.Descriptor.Rules, team.Resumed);

    private static string TeammateVersion(TeamVoice voice) => RulesDelivery.VersionOf(TeamSkill.Custom(voice.CustomTeammateInstructions));

    /// <summary>The line that has a directing lead call ls again, with an answer of spawn, send or wait; null while it has the rules.</summary>
    /// <param name="told">The conversation that is told; the pane's own when that is not known.</param>
    private string? RulesNoteOf(string leadId, string? told = null)
    {
        if (TeamCallerOf(leadId) is not { } caller || !TeamPolicy.Lead(_preferences.AllowAgentTeams, caller).Allowed
            || PaneById(leadId) is not { } pane || _paneTeams.GetValueOrDefault(leadId) is not { } team) return null;
        return RulesDelivery.LeadNote(RulesOf(pane, team).Due(RulesDelivery.VersionOf(TeamSkill.Build(TeamVoiceNow)), told ?? RulesSession(pane)));
    }

    /// <summary>The same with the answer to <paramref name="call"/>. What SicTerm knows is which rules the pane's own conversation has: nothing is said to another. Not known where the pane is, it goes by the caller's.</summary>
    private string? RulesNoteOf(LeadCall call) => LeftBehind(call) ? null : RulesNoteOf(call.Lead, call.Caller(LeadIsIn(call.Lead)));

    /// <summary>
    /// ls's <paramref name="answer"/> with the posture and the rules, or without them, and the profiles and models, for a lead known to have them still (<see cref="RulesDelivery.Tell"/>). They are
    /// given to the pane's own conversation, and not to one known to call from out of view, once the answer was written out: it goes with a receipt for that. A caller
    /// that sends none back, as <c>sic ls</c> in a shell, whose output may go anywhere, always gets them whole and has them count at once, for the <c>rules_note</c> alone.
    /// </summary>
    private JsonObject LeadRules(LeadCall call, JsonObject answer, string? posture, string? rules, JsonObject parameters)
    {
        if (rules is null || LeftBehind(call) || PaneById(call.Lead) is not { } pane || _paneTeams.GetValueOrDefault(call.Lead) is not { } team)
        {
            // Its lists are given all the same, as while Direct is off. A sub-agent is told of no models, and its rules are not ls's.
            if (PaneById(call.Lead) is { } told && _paneTeams.GetValueOrDefault(call.Lead) is { LeadId: null } own)
                RulesOf(told, own).Listed(answer, rules is null ? null : RulesDelivery.VersionOf(rules), call.Caller(LeadIsIn(call.Lead)), DateTimeOffset.UtcNow);
            return RulesDelivery.PutIn(answer, posture, rules, leftOut: false);
        }
        var given = RulesOf(pane, team);
        // Only where the caller or the lead's carrier says which conversation it is: the one the pane is linked to may be one it has left.
        var caller = call.Caller(LeadIsIn(call.Lead));
        if (WaitReceipt.Asked(parameters)) return given.Tell(answer, posture, rules, caller, DateTimeOffset.UtcNow, RulesDelivery.AsksForAll(parameters), RulesSession(pane));
        given.Listed(answer, RulesDelivery.VersionOf(rules), caller, DateTimeOffset.UtcNow);
        KeepRules(pane, team, RulesDelivery.VersionOf(rules), caller);
        return RulesDelivery.PutIn(answer, posture, rules, leftOut: false);
    }

    /// <summary>The receipt of an answer of ls that had the rules, or a list that changed, came back: it was written out, and the lead has them.</summary>
    private JsonObject RulesWritten(string leadId, string id)
    {
        if (PaneById(leadId) is not { } pane || _paneTeams.GetValueOrDefault(leadId) is not { } team || !RulesOf(pane, team).Accept(id)) return new() { ["collected"] = false };
        SaveRules(pane, RulesOf(pane, team));
        return new() { ["collected"] = true };
    }

    /// <summary>A reading of a pane's context window came in: whether its agent still has its rules, and, for a lead, what its header says after many compactions.</summary>
    private void SeeContext(SessionPane pane, PaneTeam team, Sic.Core.Limits.ContextReading? reading)
    {
        var rules = RulesOf(pane, team);
        var before = rules.Compactions;
        rules.Read(reading);
        if (rules.Compactions != before) SaveRules(pane, rules);
        pane.ContextNote = team is { LeadId: null, DirectOn: true } ? RulesDelivery.HeaderNote(rules.Compactions) : null;
    }

    /// <summary>The conversation an agent was given its rules in: a lead's by its carrier's word, and otherwise the one its pane is linked to.</summary>
    private string? RulesSession(SessionPane pane) => LeadIsIn(pane.Descriptor.Id) ?? LinkedTo(pane);

    /// <summary>A sub-agent was given the user's teammate instructions as <paramref name="voice"/> has them, in its brief or with a message.</summary>
    private void ChildHasRules(string childId, PaneTeam child, TeamVoice voice)
    {
        if (PaneById(childId) is { } pane) KeepRules(pane, child, TeammateVersion(voice));
    }

    /// <param name="told">The conversation that was given them; the pane's own when that is not known.</param>
    private void KeepRules(SessionPane pane, PaneTeam team, string version, string? told = null)
    {
        var rules = RulesOf(pane, team);
        rules.Given(version, told ?? RulesSession(pane));
        SaveRules(pane, rules);
    }

    private void SaveRules(SessionPane pane, RulesDelivery rules)
    {
        if (RecordsHeld || pane.Descriptor.Rules == rules.Saved) return;
        pane.KeepNotes(pane.Descriptor.Tasks, rules.Saved);
        SaveLayout();
    }

    /// <summary>Whether a sub-agent is due the user's teammate instructions, as <paramref name="voice"/> has them, with the next message, and why.</summary>
    private RulesDue TeammateRulesDue(SessionPane pane, PaneTeam child, TeamVoice voice) => RulesOf(pane, child).Due(TeammateVersion(voice), ConversationOf(pane, child).SessionId);

    // ---- Team Comms ----

    private Border _commsTasksBar = null!;
    private Grid _commsTasksHead = null!;
    private TextBlock _commsTasksCounts = null!;
    private Border _commsTasksMark = null!;
    private Button _commsTasksFold = null!;
    private readonly StackPanel _commsTasks = new() { Spacing = 1, Padding = new Thickness(10, 0, 8, 5) };
    private ScrollViewer _commsTasksScroll = null!;
    /// <summary>The list is folded to its line of counts, and the done ones are shown; both until SicTerm closes.</summary>
    private bool _commsTasksFolded, _commsTasksDone;
    /// <summary>The list gave way to the messages while one sub-agent's lines alone are shown (<see cref="CommsLayout.FilterRoom"/>): its line of counts stays.</summary>
    private bool _commsTasksSqueezed;
    /// <summary>The height the list takes unless it gave way, before its cap; 0 while it is folded or there is none.</summary>
    private double _commsTasksWanted;

    /// <summary>What marks a ready task that nothing has started although a sub-agent slot is free.</summary>
    internal const string ReadySlotFree = "Ready, slot free";

    /// <summary>The lead's task list, under the status bar and the pinned prompts: a line with the counts, and the tasks; filled by <see cref="RenderCommsTasks"/>.</summary>
    private FrameworkElement BuildCommsTasks()
    {
        _commsTasksHead = new Grid { Padding = new Thickness(10, 1, 4, 1), MinHeight = 24, ColumnSpacing = 8, Background = _theme.Transparent };
        for (var column = 0; column < 4; column++) _commsTasksHead.ColumnDefinitions.Add(new ColumnDefinition { Width = column == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var title = _theme.BodyText("Tasks", 11, 600);
        title.VerticalAlignment = VerticalAlignment.Center;
        _commsTasksHead.Children.Add(title);
        _commsTasksCounts = _theme.Caption("").Sized(11);
        Grid.SetColumn(_commsTasksCounts, 1); _commsTasksHead.Children.Add(_commsTasksCounts);
        var mark = _theme.BodyText(ReadySlotFree, 11, 600);
        mark.VerticalAlignment = VerticalAlignment.Center;
        _commsTasksMark = new Border
        {
            Child = mark, Padding = new Thickness(7, 0, 7, 1), CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), BorderBrush = _theme.PanelAccent,
            Background = Tint(_theme.PanelAccent, 0.14), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
        };
        ToolTipService.SetToolTip(_commsTasksMark, "A task is ready, a sub-agent slot is free, and the lead has not started it.");
        Grid.SetColumn(_commsTasksMark, 2); _commsTasksHead.Children.Add(_commsTasksMark);
        _commsTasksFold = _theme.IconButton(FoldGlyph(open: true), "Hide the tasks", 22, 10);
        _commsTasksFold.Click += (_, _) => { _commsTasksFolded = !_commsTasksFolded; RenderComms(); };
        Grid.SetColumn(_commsTasksFold, 3); _commsTasksHead.Children.Add(_commsTasksFold);
        _commsTasksScroll = new ScrollViewer { Content = _commsTasks, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var stack = new StackPanel();
        stack.Children.Add(_commsTasksHead); stack.Children.Add(_commsTasksScroll);
        _commsTasksBar = new Border { Child = stack, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(0, 0, 0, 1), Visibility = Visibility.Collapsed };
        _commsTasksBar.SizeChanged += (_, _) => FitCommsPinned();
        AutomationProperties.SetName(_commsTasksBar, "The lead's tasks");
        return _commsTasksBar;
    }

    private static string FoldGlyph(bool open) => char.ToString((char)(open ? 0xE70E : 0xE70D));

    /// <summary>
    /// The list of <paramref name="leadId"/>: what needs the lead first, then ready, running and blocked, the done ones behind a line
    /// of their own. A panel too short for it shows the counts alone, with the tasks in their tooltip.
    /// </summary>
    private void RenderCommsTasks(string? leadId)
    {
        _commsTasks.Children.Clear();
        _commsTasksWanted = 0;
        var list = leadId is null ? LeadTaskList.Empty : TasksOf(leadId);
        _commsTasksBar.Visibility = list.Tasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (leadId is null || list.Tasks.Count == 0) return;
        var open = list.Open.Select(task => (Task: task, Need: LeadTaskList.NeedOf(task, pane => TaskAgentAt(leadId, pane)))).OrderBy(item => item.Need is null).ThenBy(item => item.Task.State).ToList();
        _commsTasksCounts.Text = list.Counts(open.Count(item => item.Need is not null));
        _commsTasksMark.Visibility = list.Ready.Count > 0 && SlotOf(leadId).Allowed ? Visibility.Visible : Visibility.Collapsed;
        // A row is 20 and the gap after it, and the list's edge 5 (TaskRow, _commsTasks); larger text takes more.
        var rows = open.Count + (list.DoneCount == 0 ? 0 : _commsTasksDone ? list.DoneCount + 1 : 1);
        if (!_commsShort && !_commsTasksFolded) _commsTasksWanted = rows * 21 * Math.Max(1, TextSizes.Scale) + 5;
        var shown = !_commsShort && !_commsTasksFolded && !_commsTasksSqueezed;
        _commsTasksScroll.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        _commsTasksFold.Visibility = _commsShort || _commsTasksSqueezed ? Visibility.Collapsed : Visibility.Visible;
        _commsTasksFold.Content = Theme.Icon(FoldGlyph(shown), 10, _theme.TextSecondary);
        var fold = shown ? "Hide the tasks" : "Show the tasks";
        ToolTipService.SetToolTip(_commsTasksFold, fold);
        AutomationProperties.SetName(_commsTasksFold, fold);
        ToolTipService.SetToolTip(_commsTasksCounts, shown ? null : string.Join("\n", open.Select(item => item.Task.Title + " · " + TaskWords(list, item.Task, item.Need))));
        if (!shown) return;
        foreach (var (task, need) in open) _commsTasks.Children.Add(TaskRow(list, task, need, LeadTaskList.NeedWords(task, pane => TaskAgentAt(leadId, pane))));
        if (list.DoneCount == 0) return;
        var done = new HyperlinkButton { Content = _commsTasksDone ? "Hide done" : list.DoneCount + " done", Padding = new Thickness(0, 1, 6, 1), MinHeight = 0 }.Sized(11);
        done.Click += (_, _) => { _commsTasksDone = !_commsTasksDone; RenderComms(); };
        _commsTasks.Children.Add(done);
        if (_commsTasksDone) foreach (var task in list.In(LeadTaskState.Done).Reverse()) _commsTasks.Children.Add(TaskRow(list, task, null));
    }

    /// <summary>A task's state in words, with who is on it or what it waits for.</summary>
    private static string TaskWords(LeadTaskList list, LeadTask task, string? need) => need is not null ? "Needs the lead: " + need : task.State switch
    {
        LeadTaskState.Running => "Running" + (task.Role is { } role ? " · " + role : ""),
        LeadTaskState.Blocked => "Blocked" + (list.WaitWords(task) is { } waits ? " · " + waits : ""),
        LeadTaskState.Done => "Done",
        _ => "Ready"
    };

    /// <summary>One task on one line: a dot, its title, and its state in words, both cut where they do not fit and whole in the tooltip.</summary>
    private FrameworkElement TaskRow(LeadTaskList list, LeadTask task, string? need, string? needWords = null)
    {
        var row = new Grid { ColumnSpacing = 6, MinHeight = 20, Background = _theme.Transparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        row.Children.Add(Theme.Dot(need is not null ? _theme.PanelWarning : task.State switch
        {
            LeadTaskState.Ready => _theme.PanelAccent, LeadTaskState.Running => _theme.PanelSuccess, _ => _theme.Neutral
        }, 6));
        var title = _theme.BodyText(task.Title, 11);
        title.TextTrimming = TextTrimming.CharacterEllipsis; title.VerticalAlignment = VerticalAlignment.Center;
        if (task.State == LeadTaskState.Done) title.Foreground = _theme.TextSecondary;
        Grid.SetColumn(title, 1); row.Children.Add(title);
        var words = TaskWords(list, task, need);
        var state = _theme.Caption(needWords ?? words).Sized(11);
        if (need is not null) state.Foreground = _theme.Text;
        state.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(state, 2); row.Children.Add(state);
        ToolTipService.SetToolTip(row, task.Id + " · " + task.Title + "\n" + words);
        AutomationProperties.SetName(row, task.Title + ", " + words);
        return row;
    }
}
