using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Sic.Core.Teams;

/// <summary>Where a lead says one of its tasks stands.</summary>
public enum LeadTaskState { Ready, Running, Blocked, Done }

/// <summary>Where the sub-agent on a running task stands, as far as it changes what the lead has to do.</summary>
public enum TaskAgent { OnIt, Closed, NotJoined, Exited, AtLimit, Failed }

/// <summary>One task a lead noted (<see cref="LeadTaskList"/>).</summary>
/// <param name="Id">Its name in the list, "t1"; never given twice in one pane, whatever conversation it is in.</param>
/// <param name="WaitsFor">What a blocked task waits for.</param>
/// <param name="BlockedBy">The ids of the tasks a blocked one waits on; never empty. One that is no longer on the list was done (<see cref="LeadTaskList.IsDone"/>).</param>
/// <param name="Pane">The id of the pane whose sub-agent is on it, and <paramref name="Role"/> that sub-agent's role, kept for when the pane is gone.</param>
public sealed record LeadTask(string Id, string Title, LeadTaskState State = LeadTaskState.Ready,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WaitsFor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Pane = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Role = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? BlockedBy = null);

/// <summary>
/// The tasks a lead has open, as it noted them itself with <c>tasks</c>: what is ready, running, blocked and done. A note for the
/// lead and the user, never an approval, and SicTerm starts nothing for it. It belongs to the lead's pane and is saved with it
/// (<see cref="State.SavedPane.Tasks"/>), bounded in number and length. A change gives a new list. A state is only ever what the
/// lead said: a task whose sub-agent is gone or stopped needs the lead (<see cref="NeedOf"/>), and is not done by that.
/// </summary>
public sealed record LeadTaskList(IReadOnlyList<LeadTask> Tasks, int LastId = 0)
{
    public const int MaxOpen = 30, MaxDone = 10, MaxTitle = 120, MaxWaitsFor = 160, MaxUpdates = 40;

    /// <summary>The most ready tasks the reminder names.</summary>
    public const int MaxNamed = 3;

    /// <summary>What goes with the titles wherever an agent gets them: they are the lead's words, and never part of a sentence of SicTerm's.</summary>
    public const string Note = "The lead's own notes. They approve nothing.";

    /// <summary>The state that takes a task off the list.</summary>
    public const string Remove = "remove";

    public static LeadTaskList Empty { get; } = new([]);

    /// <summary>The conversation the tasks were noted in; null while the agent has not named it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Session { get; init; }

    /// <summary>
    /// The list as it is in the conversation <paramref name="session"/>, null while that is not known: this one there, taking its name once it
    /// has one, and <see cref="Cleared"/> in another. A compaction and a resume leave a conversation the same.
    /// </summary>
    public LeadTaskList InConversation(string? session) => session is null || string.Equals(Session, session, StringComparison.OrdinalIgnoreCase) ? this : Session is null ? this with { Session = session } : Cleared(session);

    /// <summary>
    /// The list as it is shown with its pane in <paramref name="now"/>, and as it stays saved. They differ only while an agent that names its conversation itself does not: the one the pane is linked to
    /// may be one it has left, so a list of another is not shown, and is not given up for that. What is noted of a sub-agent meanwhile goes into the saved one.
    /// </summary>
    /// <param name="linked">The conversation the pane is linked to; null when that says nothing.</param>
    /// <param name="tells">The agent names its conversation itself (<see cref="IWakeCarrier.TellsConversation"/>).</param>
    public (LeadTaskList Shown, LeadTaskList Saved) InPane(string? now, string? linked, bool tells)
    {
        var shown = InConversation(now ?? linked);
        return (shown, now is null && Session is not null && tells ? this : shown);
    }

    /// <summary>
    /// The list as <paramref name="call"/> may have it, with the pane in <paramref name="now"/>: null when it is another conversation's, which a call from out of view neither reads nor
    /// changes. Not known where the pane is, the caller has its own list or none: one of another conversation is only over when the caller's is the newest turn the user began (<see cref="LeadCall.ByUser"/>) and the pane is linked to its conversation.
    /// </summary>
    /// <param name="linked">The conversation the pane is linked to, which may be one it has left; null when that says nothing.</param>
    public LeadTaskList? SeenBy(LeadCall call, string? now, string? linked)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.LeftBehind(now)) return null;
        if (now is not null || call.Caller(null) is not { } caller) return InConversation(now ?? linked);
        return TeamWake.IsElsewhere(Session, caller) && !(call.ByUser && TeamWake.SameConversation(linked, caller)) ? null : InConversation(caller);
    }

    /// <summary>
    /// No tasks, for the conversation <paramref name="session"/> that the pane goes on to. The numbering goes on: a spawn or send still under way for a
    /// task of the conversation before holds only its id, which is then never another task's.
    /// </summary>
    public LeadTaskList Cleared(string? session) => new([], LastId) { Session = session };

    /// <summary>The list with the tasks of the sub-agent that was in the pane <paramref name="from"/> on the pane <paramref name="to"/>, where it was joined again.</summary>
    public LeadTaskList Moved(string from, string to) => Tasks.All(task => task.Pane != from) ? this : this with { Tasks = [.. Tasks.Select(task => task.Pane == from ? task with { Pane = to } : task)] };

    [JsonIgnore] public IEnumerable<LeadTask> Open => Tasks.Where(task => task.State != LeadTaskState.Done);
    [JsonIgnore] public IReadOnlyList<LeadTask> Ready => [.. In(LeadTaskState.Ready)];
    [JsonIgnore] public int DoneCount => In(LeadTaskState.Done).Count();
    public IEnumerable<LeadTask> In(LeadTaskState state) => Tasks.Where(task => task.State == state);

    // ---- what a task is blocked_by: told to the lead and the user, and never a change of a state ----

    /// <summary>
    /// Whether the task <paramref name="id"/> that another is blocked_by is done. One that was noted and is no longer on the list was: only the oldest done ones
    /// go by themselves, and an open one cannot be taken off while another is blocked_by it (<see cref="Apply(JsonArray, Func{string, ValueTuple{string, string}})"/>).
    /// </summary>
    public bool IsDone(string id) => Tasks.FirstOrDefault(task => task.Id == id) is { } task ? task.State == LeadTaskState.Done : Number(id) is { } number && number <= LastId;

    /// <summary>The tasks <paramref name="task"/> is blocked_by that are not done.</summary>
    public IReadOnlyList<string> OpenPrerequisites(LeadTask task) => [.. (task.BlockedBy ?? []).Where(id => !IsDone(id))];

    /// <summary>The blocked tasks whose <see cref="LeadTask.BlockedBy"/> are all done. Each stays blocked until the lead says otherwise.</summary>
    [JsonIgnore] public IReadOnlyList<LeadTask> Unblocked => [.. Tasks.Where(task => task.BlockedBy is not null && OpenPrerequisites(task).Count == 0)];

    /// <summary>The blocked tasks with one or more of their <see cref="LeadTask.BlockedBy"/> still open.</summary>
    [JsonIgnore] public IReadOnlyList<LeadTask> Waiting => [.. Tasks.Where(task => OpenPrerequisites(task).Count > 0)];

    /// <summary>The <see cref="Unblocked"/> tasks the last of whose prerequisites were done since the list was <paramref name="before"/>.</summary>
    public IReadOnlyList<string> NewlyUnblocked(LeadTaskList before) => [.. Unblocked.Where(task => task.BlockedBy!.Any(id => !before.IsDone(id))).Select(task => task.Id)];

    /// <summary>What waits on the open tasks of the sub-agent whose turn is over, by ids alone: "t4 and t5 wait on t2."; null when nothing does.</summary>
    /// <param name="its">Whether a pane is that sub-agent's.</param>
    public string? DependentsNote(Func<string, bool> its)
    {
        var lines = new List<string>();
        foreach (var task in Open.Where(task => task.Pane is { } pane && its(pane)))
            if (Tasks.Where(other => other.BlockedBy?.Contains(task.Id) == true).Select(other => other.Id).ToList() is { Count: > 0 } waiting)
                lines.Add(And(waiting) + (waiting.Count == 1 ? " waits on " : " wait on ") + task.Id + ".");
        return lines.Count == 0 ? null : string.Join(" ", lines) + " A task is done only once you set it so with tasks.";
    }

    private static string And(List<string> ids) => ids.Count == 1 ? ids[0]
        : ids.Count > MaxNamed ? string.Join(", ", ids.Take(MaxNamed)) + " and " + (ids.Count - MaxNamed) + " more"
        : string.Join(", ", ids.Take(ids.Count - 1)) + " and " + ids[^1];

    /// <summary>What a blocked task waits for, for the user: the lead's words and the titles of its open prerequisites; null when it says nothing.</summary>
    public string? WaitWords(LeadTask task)
    {
        var titles = OpenPrerequisites(task).Select(id => Tasks.FirstOrDefault(other => other.Id == id)?.Title ?? id);
        var waits = string.Join(", ", task.WaitsFor is { } words ? titles.Prepend(words) : titles);
        return waits.Length > 0 ? "waits for " + waits : task.BlockedBy is null ? null : "prerequisites done";
    }

    /// <summary>The number of an id as SicTerm gives them: "t1", and never "t01", which would be another id of the same number.</summary>
    private static int? Number(string? id) => id is ['t', .. var digits] && digits is not ['0', ..] && int.TryParse(digits, System.Globalization.NumberStyles.None, null, out var number) && number > 0 ? number : null;

    /// <summary>The open or done task named <paramref name="id"/>.</summary>
    /// <exception cref="TeamRefusal">There is none.</exception>
    public LeadTask Find(string id) => Tasks.FirstOrDefault(task => string.Equals(task.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw Bad("There is no task " + TeamText.OneLine(id, 40) + " on the list.");

    /// <summary>
    /// Whether a sub-agent can be put on <paramref name="task"/>: one that is done opens again by that, which takes a place among the <see cref="MaxOpen"/>. One more would be left out as the list
    /// is read from its file, and pass for done (<see cref="IsDone"/>).
    /// </summary>
    public bool HasRoomFor(LeadTask task) => task.State != LeadTaskState.Done || Open.Count() < MaxOpen;

    /// <summary>The task a spawn or send names, asked before anything is started or sent.</summary>
    /// <exception cref="TeamRefusal">There is none, or it is done and the list has no room for one more open task.</exception>
    public LeadTask ToGive(string id) => Find(id) is var task && HasRoomFor(task) ? task
        : throw Bad($"{task.Id} is done, and opening it again would make more than the {MaxOpen} open tasks the list holds. Nothing was started or sent. Set a task to done or remove one with tasks first, or leave task_id out.");

    /// <summary>What a lead is told whose list filled up while its spawn or send for the done task <paramref name="id"/> was under way.</summary>
    public static string NotReopened(string id) => $"The sub-agent has its work, but {id} stays done on the task list: it holds {MaxOpen} open tasks by now, and no more fit. Nothing that waits on {id} should start for that. Make room with tasks, then set {id} to running with this pane.";

    /// <summary>The list with the sub-agent of <paramref name="pane"/> on the task, which runs from then on.</summary>
    /// <exception cref="TeamRefusal">As for <see cref="ToGive"/>.</exception>
    public LeadTaskList Given(string id, string pane, string? role) =>
        With(ToGive(id) with { State = LeadTaskState.Running, WaitsFor = null, BlockedBy = null, Pane = pane, Role = Words(role, MaxTitle) });

    /// <summary>
    /// The list after <paramref name="updates"/>, all of them or, when one cannot be taken, none. An item with <c>id</c> changes that task
    /// by the fields it has; one without adds a task, or changes the open one of the same title. With no <c>state</c>, a
    /// <c>waits_for</c> or <c>blocked_by</c> says blocked, a <c>pane</c> alone running, and a new task is ready. What is blocked_by what is looked at once all
    /// are made, so a task may name one that the same call adds or changes, before or after it.
    /// </summary>
    /// <param name="agentOf">The lead's own sub-agent a pane named on the wire stands for; it refuses any other.</param>
    /// <exception cref="TeamRefusal">An update cannot be taken; it says which and why.</exception>
    public LeadTaskList Apply(JsonArray updates, Func<string, (string Pane, string? Role)> agentOf)
    {
        if (updates.Count > MaxUpdates) throw Bad($"At most {MaxUpdates} updates go in one call.");
        var list = this;
        // The update that last said what a task is blocked_by, and the one that took a task off that was not done.
        var (told, dropped) = (new Dictionary<string, int>(), new Dictionary<string, int>());
        TeamRefusal At(int index, TeamRefusal refusal) => new(refusal.Reason, $"Update {index + 1}: {refusal.Message} The list is unchanged.");
        for (var index = 0; index < updates.Count; index++)
        {
            var before = list;
            try { list = list.Apply(updates[index] as JsonObject ?? throw Bad("an update is an object with id, title, state, waits_for, blocked_by or pane."), agentOf); }
            catch (TeamRefusal refusal) { throw At(index, refusal); }
            foreach (var task in list.Tasks.Where(task => task.BlockedBy is not null && before.Tasks.All(other => !ReferenceEquals(other.BlockedBy, task.BlockedBy)))) told[task.Id] = index;
            foreach (var task in before.Open.Where(task => list.Tasks.All(other => other.Id != task.Id))) dropped[task.Id] = index;
        }
        foreach (var (id, index) in told.OrderBy(entry => entry.Value))
            if (list.Tasks.FirstOrDefault(task => task.Id == id) is { BlockedBy: not null } task && list.WrongIn(task, Tasks.FirstOrDefault(other => other.Id == id)?.BlockedBy) is { } wrong) throw At(index, Bad(wrong));
        foreach (var (id, index) in dropped)
            if (list.Tasks.FirstOrDefault(task => task.BlockedBy?.Contains(id) == true) is { } left) throw At(index, Bad($"{id} is not done and {left.Id} is blocked_by it; change {left.Id} in the same call."));
        if (list.Open.Count() > MaxOpen) throw Bad($"The list holds at most {MaxOpen} open tasks. The list is unchanged.");
        return list.Trimmed();
    }

    /// <summary>What is wrong with what <paramref name="task"/> is blocked_by; null for nothing.</summary>
    /// <param name="before">What it was blocked_by before the call: one of those may be off the list since, done.</param>
    private string? WrongIn(LeadTask task, IReadOnlyList<string>? before)
    {
        foreach (var id in task.BlockedBy!)
            if (Tasks.All(other => other.Id != id) && before?.Contains(id) != true) return $"{task.Id} is blocked_by {id}, and there is no such task on the list.";
        // The way from the task back to itself, if there is one.
        var (seen, way) = (new HashSet<string>(), new List<string> { task.Id });
        bool Back(LeadTask from)
        {
            foreach (var id in from.BlockedBy ?? [])
            {
                way.Add(id);
                if (id == task.Id || seen.Add(id) && Tasks.FirstOrDefault(other => other.Id == id) is { } next && Back(next)) return true;
                way.RemoveAt(way.Count - 1);
            }
            return false;
        }
        return Back(task) ? "blocked_by goes in a circle: " + string.Join(" waits on ", way) + "." : null;
    }

    private LeadTaskList Apply(JsonObject update, Func<string, (string Pane, string? Role)> agentOf)
    {
        if (update.Select(field => field.Key).FirstOrDefault(key => key is not ("id" or "title" or "state" or "waits_for" or "blocked_by" or "pane")) is { } unknown)
            throw Bad("there is no field " + TeamText.OneLine(unknown, 40) + ".");
        var (id, title, word) = (Text(update, "id"), Words(Text(update, "title"), MaxTitle), Text(update, "state")?.Trim().ToLowerInvariant());
        var (waits, prerequisites, pane) = (Words(Text(update, "waits_for"), MaxWaitsFor), Ids(update, "blocked_by"), Text(update, "pane"));
        var known = id is not null ? Find(id) : title is null ? throw Bad("a new task needs a title.")
            : Open.FirstOrDefault(task => string.Equals(task.Title, title, StringComparison.OrdinalIgnoreCase));
        if (word == Remove && prerequisites is { Count: > 0 }) throw Bad("blocked_by does not go with state " + Remove + ".");
        if (word == Remove) return known is null ? this : this with { Tasks = [.. Tasks.Where(task => task != known)] };
        LeadTaskState? asked = word switch
        {
            null => waits is not null || prerequisites is { Count: > 0 } ? LeadTaskState.Blocked : pane is not null ? LeadTaskState.Running : null,
            "ready" => LeadTaskState.Ready, "running" => LeadTaskState.Running, "blocked" => LeadTaskState.Blocked, "done" => LeadTaskState.Done,
            _ => throw Bad("state is ready, running, blocked, done or " + Remove + ".")
        };
        // Words that go with another state are dropped; what other tasks are to be told by is not, without a word.
        if (prerequisites is { Count: > 0 } && asked != LeadTaskState.Blocked) throw Bad("blocked_by goes with state blocked, or with no state.");
        var next = known is null ? new LeadTask("t" + (LastId + 1), title!) : id is null || title is null ? known : known with { Title = title };
        if (prerequisites?.Contains(next.Id) == true) throw Bad(next.Id + " cannot be blocked_by itself.");
        next = next with { State = asked ?? next.State };
        if (pane is not null)
        {
            var (its, role) = agentOf(pane);
            next = next with { Pane = its, Role = Words(role, MaxTitle) };
        }
        // What a task waits for is a blocked one's, and a sub-agent is on one that runs, or waits half done.
        next = next.State != LeadTaskState.Blocked ? next with { WaitsFor = null, BlockedBy = null }
            : next with { WaitsFor = waits ?? next.WaitsFor, BlockedBy = prerequisites is null ? next.BlockedBy : prerequisites.Count == 0 ? null : prerequisites };
        if (next.State is LeadTaskState.Ready or LeadTaskState.Done) next = next with { Pane = null, Role = null };
        return known is null ? this with { Tasks = [.. Tasks, next], LastId = LastId + 1 } : With(next);
    }

    private LeadTaskList With(LeadTask task) => task.State == LeadTaskState.Done
        // The newest done one is last, so the oldest go first.
        ? this with { Tasks = [.. Tasks.Where(other => other.Id != task.Id), task] } : this with { Tasks = [.. Tasks.Select(other => other.Id == task.Id ? task : other)] };

    private LeadTaskList Trimmed()
    {
        var over = DoneCount - MaxDone;
        return over <= 0 ? this : this with { Tasks = [.. Tasks.Where(task => task.State != LeadTaskState.Done || over-- <= 0)] };
    }

    /// <summary>What <paramref name="task"/> needs its lead for, though the lead has it as running; null when it needs nothing. The state stays the lead's word.</summary>
    /// <param name="agentAt">Where the sub-agent of a pane stands now.</param>
    public static string? NeedOf(LeadTask task, Func<string, TaskAgent> agentAt) => task is not { State: LeadTaskState.Running, Pane: { } pane } ? null : agentAt(pane) switch
    {
        TaskAgent.Closed => "its sub-agent was closed",
        TaskAgent.NotJoined => "its sub-agent is not joined to the lead",
        TaskAgent.Exited => "its sub-agent exited",
        TaskAgent.AtLimit => "its sub-agent stopped at its usage limit",
        TaskAgent.Failed => "its sub-agent's last turn failed",
        _ => null
    };

    /// <summary><see cref="NeedOf"/> in the few words a row of Team Comms has room for.</summary>
    public static string? NeedWords(LeadTask task, Func<string, TaskAgent> agentAt) => NeedOf(task, agentAt) is null ? null : "Needs lead · " + agentAt(task.Pane!) switch
    {
        TaskAgent.Closed => "closed", TaskAgent.NotJoined => "not joined", TaskAgent.Exited => "exited", TaskAgent.AtLimit => "usage limit", _ => "failed"
    };

    /// <summary>
    /// The open tasks as <c>ls</c> and <c>tasks</c> give them, each with only the fields it has, and how many are done; null for a list with nothing in it. One with
    /// <c>blocked_by</c> has <c>open_prerequisites</c> too, those of them not done, which is empty once all are.
    /// </summary>
    /// <param name="paneName">A pane as it is named on the wire.</param>
    public JsonObject? Json(Func<string, TaskAgent> agentAt, Func<string, string> paneName)
    {
        if (Tasks.Count == 0) return null;
        return new JsonObject
        {
            ["note"] = Note,
            ["open"] = new JsonArray([.. Open.Select(task =>
            {
                var item = new JsonObject { ["id"] = task.Id, ["title"] = task.Title, ["state"] = Word(task.State) };
                if (task.WaitsFor is { } waits) item["waits_for"] = waits;
                if (task.BlockedBy is { } ids) (item["blocked_by"], item["open_prerequisites"]) = (Names(ids), Names(OpenPrerequisites(task)));
                if (task.Pane is { } pane) item["pane"] = paneName(pane);
                if (NeedOf(task, agentAt) is { } need) item["needs_lead"] = need;
                return (JsonNode)item;
            })]),
            ["done"] = DoneCount
        };
    }

    /// <summary>Ids as a list on the wire.</summary>
    public static JsonArray Names(IReadOnlyList<string> ids) => new([.. ids.Select(id => (JsonNode)id)]);

    public static string Word(LeadTaskState state) => state.ToString().ToLowerInvariant();

    /// <summary>The counts in a line: "2 ready · 1 running · 1 blocked · 3 done"; the ones that need the lead, by <paramref name="needing"/>, are counted apart from the running.</summary>
    public string Counts(int needing)
    {
        var parts = new List<string>();
        void Part(int count, string word) { if (count > 0) parts.Add(count + " " + word); }
        Part(needing, needing == 1 ? "needs the lead" : "need the lead");
        Part(In(LeadTaskState.Ready).Count(), "ready");
        Part(In(LeadTaskState.Running).Count() - needing, "running");
        Part(In(LeadTaskState.Blocked).Count(), "blocked");
        Part(DoneCount, "done");
        return string.Join(" · ", parts);
    }

    /// <summary>The ready tasks for the reminder, by their ids alone: the first <see cref="MaxNamed"/> and how many more. A title is text of any kind, and could end a quotation.</summary>
    public static string Named(IReadOnlyList<LeadTask> ready) =>
        string.Join(", ", ready.Take(MaxNamed).Select(task => task.Id)) + (ready.Count > MaxNamed ? " and " + (ready.Count - MaxNamed) + " more" : "");

    /// <summary><paramref name="answer"/> with the titles of the tasks its reminder names, in a field of their own (<c>ready_tasks</c>); as it is without a <paramref name="reminder"/>, or when that names none.</summary>
    public static JsonObject WithTitles(JsonObject answer, string? reminder, IReadOnlyList<LeadTask> ready)
    {
        if (reminder is not null && ready.Count > 0)
            answer["ready_tasks"] = new JsonObject { ["note"] = Note, ["tasks"] = new JsonArray([.. ready.Take(MaxNamed).Select(task => (JsonNode)new JsonObject { ["id"] = task.Id, ["title"] = task.Title })]) };
        return answer;
    }

    private static string? Text(JsonObject update, string name) => update[name] is not { } node ? null
        : node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() is { } text && text.Trim().Length > 0 ? text : null : throw Bad(name + " is text.");

    /// <summary>The ids in a field, each once; null only when the field is not there. One that is there as null is refused, as it says neither which ids nor none.</summary>
    private static IReadOnlyList<string>? Ids(JsonObject update, string name)
    {
        if (!update.TryGetPropertyValue(name, out var node)) return null;
        if (node is not JsonArray given || given.Any(id => id?.GetValueKind() != JsonValueKind.String)) throw Bad(name + " is a list of task ids, such as [\"t1\", \"t2\"]; [] is none.");
        List<string> ids = [.. given.Select(id => TeamText.OneLine(id!.GetValue<string>(), 40).ToLowerInvariant()).Distinct()];
        return ids.Contains("") ? throw Bad(name + " has an empty task id.") : ids;
    }

    private static string? Words(string? text, int max) => TeamText.OneLine(text) is { Length: > 0 } line ? TeamText.Shorten(line, max) : null;

    private static TeamRefusal Bad(string message) => new(TeamRefusal.BadRequest, message);

    /// <summary>A list from a file, within the bounds and with no id twice; null when it is not one.</summary>
    internal static LeadTaskList? Read(LeadTaskList? saved)
    {
        if (saved?.Tasks is null) return null;
        var (kept, ids, last) = (new List<LeadTask>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
        foreach (var task in saved.Tasks)
        {
            if (task is null || !Enum.IsDefined(task.State) || Number(task.Id) is not { } number
                || Words(task.Title, MaxTitle) is not { } title || !ids.Add(task.Id)) continue;
            last = Math.Max(last, number);
            if (task.State != LeadTaskState.Done && kept.Count(other => other.State != LeadTaskState.Done) >= MaxOpen) continue;
            kept.Add(task with { Title = title, WaitsFor = Words(task.WaitsFor, MaxWaitsFor), Role = Words(task.Role, MaxTitle) });
        }
        last = Math.Max(last, saved.LastId);
        for (var index = 0; index < kept.Count; index++)
            if (kept[index] is { BlockedBy: { } named } task)
                kept[index] = task with { BlockedBy = task.State == LeadTaskState.Blocked && named.Where(id => Number(id) <= last && id != task.Id).Distinct().ToList() is { Count: > 0 } known ? known : null };
        return new LeadTaskList(kept, last) { Session = saved.Session }.Trimmed();
    }
}

/// <summary>
/// Reads a note saved with a pane (its tasks, the rules it was last given): one that cannot be read is no note, and never costs the
/// layout the pane.
/// </summary>
public sealed class PaneNoteConverter<T> : JsonConverter<T> where T : class
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, RespectNullableAnnotations = true, Converters = { new JsonStringEnumConverter() } };

    public override T? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        try
        {
            var read = document.RootElement.Deserialize<T>(Options);
            return read is LeadTaskList list ? LeadTaskList.Read(list) as T : read;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException or InvalidOperationException) { return null; }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, value, Options);
}
