using System.IO.Pipes;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Path = System.IO.Path;

namespace Sic.App;

/// <summary>
/// Agent teams: a lead pane's agent starts sub-agents in panes beside it and works with them, over SicTerm's control pipe
/// (Sic.Core.Teams). Claude Code, Codex and OpenCode panes started while Settings → Agents → Let agents direct other panes is
/// on get SicTerm's tools as an MCP server for that session alone (Antigravity through SicTerm's plugin), and the pane variables the server needs; a pane directs only once
/// its header's Direct switch is on and the user has said yes to its first sub-agent. A sub-agent opens beside its lead, or in
/// a tab of its own past a tab's room, and stays open when it finishes; its lead's close leaves it an ordinary pane. Typing into
/// a sub-agent waiting on a prompt answers the prompt and leaves its lead in control; typing into one otherwise, or Take over,
/// hands it to the user until Hand back. Every rule is TeamPolicy's; this file gathers the facts and carries out the answer.
/// Nothing of a team is saved: when SicTerm quits, the panes are ordinary ones when they come back.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>What SicTerm knows of one pane's part in agent teams.</summary>
    private sealed class PaneTeam
    {
        public required string Token { get; init; }
        public required string Tool { get; init; }
        /// <summary>Started with SicTerm's tools, so it may direct sub-agents once Direct is on.</summary>
        public bool Equipped { get; init; }
        public bool DirectOn { get; set; }
        /// <summary>The user said yes to this pane's first sub-agent.</summary>
        public bool Confirmed { get; set; }
        /// <summary>For a sub-agent, the pane that started it; null once that pane is gone.</summary>
        public string? LeadId { get; set; }
        public TeamProfile? Profile { get; init; }
        public string? Role { get; init; }
        public ChildTurns? Turns { get; init; }
        public string? Nonce { get; set; }
        public DateTimeOffset LaunchedAt { get; init; }
        /// <summary>
        /// The sub-agent's own transcript, once known: a Stop hook names it, OpenCode's is its session in opencode.db, and the others
        /// are found by the task's nonce.
        /// </summary>
        public TranscriptSource? Transcript { get; set; }
        /// <summary>When this pane started each of its sub-agents, for the hourly cap.</summary>
        public List<DateTimeOffset> Spawns { get; } = [];
        public int Checking;
    }

    private readonly Dictionary<string, PaneTeam> _paneTeams = new(StringComparer.Ordinal);
    private readonly TeamLimits _teamLimits = new();
    private string? _teamPipe;

    private static readonly string TeamVersion = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    /// <summary>sic.exe in its own folder beside SicTerm.exe, the folder put first on the PATH of SicTerm's panes.</summary>
    private static string CliFolder => Path.Combine(AppContext.BaseDirectory, "cli");
    private static string CliPath => Path.Combine(CliFolder, "sic.exe");

    private List<TeamProfile> Profiles => TeamProfiles.Merge(_preferences.TeamProfiles);

    /// <summary>Opens the control pipe for this data folder; it closes with the window. A pipe already held (another copy) is logged and left.</summary>
    private void StartTeamServer()
    {
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        _teamPipe = TeamPipe.Name(_options.DataDirectory, sid);
        var host = new TeamBridge(this);
        _ = Task.Run(() => ServeTeamPipeAsync(_teamPipe, host, _lifetime.Token));
        _ = Task.Run(() => PruneTaskFilesAsync(_options.DataDirectory, _lifetime.Token));
        _comms.Added += OnCommsAdded;
    }

    /// <summary>Old task files go at start and every hour after (TaskFiles.PruneAll): a week in the data folder, a day under %TEMP%.</summary>
    private static async Task PruneTaskFilesAsync(string dataDirectory, CancellationToken stop)
    {
        using var hourly = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                if (TaskFiles.PruneAll(dataDirectory, Path.GetTempPath(), DateTimeOffset.UtcNow) is > 0 and var removed)
                    Diagnostics.Log($"teams: {removed} old task files removed");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        while (await NextTick(hourly, stop).ConfigureAwait(false));

        static async Task<bool> NextTick(PeriodicTimer timer, CancellationToken stop)
        {
            try { return await timer.WaitForNextTickAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
    }

    private static async Task ServeTeamPipeAsync(string name, ITeamHost host, CancellationToken stop)
    {
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Diagnostics.Log("teams: the control pipe could not be opened: " + exception.Message);
                return;
            }
            first = false;
            try { await server.WaitForConnectionAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { await server.DisposeAsync().ConfigureAwait(false); return; }
            catch (IOException) { await server.DisposeAsync().ConfigureAwait(false); continue; }
            _ = Task.Run(async () =>
            {
                await using (server)
                {
                    try { await TeamServer.ServeAsync(server, host, stop).ConfigureAwait(false); }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
                }
            });
        }
    }

    /// <summary>The pipe's calls, carried to the UI thread, where SicTerm's panes are.</summary>
    private sealed class TeamBridge(MainWindow window) : ITeamHost
    {
        public string ServerName => "SicTerm " + TeamVersion;
        public Task<TeamCaller?> AuthenticateAsync(string pane, string token) => window.OnUi(() => window.TeamCallerOf(pane, token));
        public Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken) =>
            window.TeamCallAsync(caller.PaneId, method, parameters, cancellationToken);
    }

    private Task<T> OnUi<T>(Func<T> work) => OnUi(() => Task.FromResult(work()));

    private Task<T> OnUi<T>(Func<Task<T>> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try { done.SetResult(await work()); }
                catch (Exception exception) { done.SetException(exception); }
            }))
            done.SetException(new TeamRefusal(TeamRefusal.Unavailable, "SicTerm is closing."));
        return done.Task;
    }

    private SessionPane? PaneById(string id) => AllPanes.FirstOrDefault(pane => pane.Descriptor.Id == id);

    /// <summary>The caller a pane and token stand for, its Direct and its first-spawn answer as they are now; null for no such pane.</summary>
    private TeamCaller? TeamCallerOf(string paneId, string? token = null)
    {
        if (!_paneTeams.TryGetValue(paneId, out var team) || (token is not null && !string.Equals(team.Token, token, StringComparison.Ordinal))) return null;
        if (PaneById(paneId) is not { IsRunning: true }) return null;
        return new TeamCaller(paneId, team.Tool, IsChild: team.LeadId is not null, DirectOn: team.DirectOn && team.Equipped, Confirmed: team.Confirmed);
    }

    private async Task<JsonNode?> TeamCallAsync(string paneId, string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        if (method == TeamProtocol.Wait)
        {
            // The checks on the UI thread; the wait itself off it, so a long wait holds nothing up.
            var (turns, turn, seconds) = await OnUi(() =>
            {
                var (_, _, child) = OwnChild(paneId, Text(parameters, "pane"), TeamPolicy.Observe);
                var id = Text(parameters, "turn") ?? throw new TeamRefusal(TeamRefusal.BadRequest, "wait needs the turn spawn or send returned.");
                var hold = parameters["timeout_sec"] is JsonValue value && value.TryGetValue<int>(out var asked) ? asked : TeamLaunch.DefaultWaitSeconds;
                return (child.Turns!, id, Math.Clamp(hold, 1, TeamLaunch.MaxWaitSeconds));
            });
            var answer = await turns.WaitAsync(turn, TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
            return WaitJson(answer, turns.Control);
        }
        if (method == TeamProtocol.Read)
        {
            var (tool, transcript, count) = await OnUi(() =>
            {
                var (_, childId, child) = OwnChild(paneId, Text(parameters, "pane"), TeamPolicy.Observe);
                var turns = parameters["turns"] is JsonValue value && value.TryGetValue<int>(out var asked) ? asked : 4;
                return (child.Tool, child.Transcript ?? FindTranscript(childId, child), Math.Clamp(turns, 1, 20));
            });
            if (transcript is null) return new JsonObject { ["messages"] = new JsonArray(), ["note"] = "The sub-agent has not written its transcript yet." };
            var messages = await Task.Run(() => TranscriptTail.Messages(tool, transcript), cancellationToken).ConfigureAwait(false);
            return new JsonObject
            {
                ["messages"] = new JsonArray([.. messages.TakeLast(count).Select(message => (JsonNode)new JsonObject
                {
                    ["role"] = message.Role, ["text"] = message.Text, ["at"] = message.At?.ToString("o"), ["model"] = message.Model
                })])
            };
        }
        return await OnUi(async () => method switch
        {
            TeamProtocol.List => List(paneId),
            TeamProtocol.Spawn => await SpawnAsync(paneId, parameters),
            TeamProtocol.Send => await SendAsync(paneId, parameters),
            TeamProtocol.Close => await CloseChildAsync(paneId, parameters),
            TeamProtocol.HookStop => HookStop(paneId, parameters),
            _ => throw new TeamRefusal(TeamRefusal.BadRequest, "No method " + method + ".")
        });
    }

    private static string? Text(JsonObject parameters, string name) =>
        parameters[name]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? parameters[name]!.GetValue<string>() : null;

    /// <summary>The caller and the sub-agent it names, once <paramref name="rule"/> allows; refused otherwise.</summary>
    private (TeamCaller Caller, string ChildId, PaneTeam Child) OwnChild(string paneId, string? target, Func<bool, TeamCaller, ChildFacts?, TeamDecision> rule)
    {
        var caller = TeamCallerOf(paneId) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running.");
        if (!TeamIds.TryParsePane(target, out _, out var childId)) throw new TeamRefusal(TeamRefusal.BadRequest, "Name the sub-agent's pane, as spawn or ls gave it.");
        var child = _paneTeams.GetValueOrDefault(childId);
        DetachIfLeadGone(childId, child);
        var facts = child?.Turns is { } turns ? new ChildFacts(childId, child.LeadId, turns.State, turns.Control) : null;
        var decision = rule(_preferences.AllowAgentTeams, caller, facts);
        if (!decision.Allowed) throw decision.ToRefusal();
        return (caller, childId, child!);
    }

    private JsonNode List(string paneId)
    {
        var caller = TeamCallerOf(paneId) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running.");
        var lead = TeamPolicy.Lead(_preferences.AllowAgentTeams, caller);
        var children = _paneTeams.Where(entry => entry.Value.LeadId == paneId && PaneById(entry.Key) is not null).Select(entry =>
        {
            var (id, child) = entry;
            var pane = PaneById(id)!;
            return (JsonNode)new JsonObject
            {
                ["pane"] = TeamIds.Pane(id), ["role"] = child.Role, ["profile"] = child.Profile?.Id, ["agent"] = pane.Descriptor.AgentId,
                ["state"] = child.Turns!.State.ToString().ToLowerInvariant(), ["control"] = child.Turns.Control == ChildControl.User ? "user" : "lead",
                ["model"] = child.Turns.Model ?? child.Profile?.Model, ["model_verified"] = child.Turns.Model is not null,
                ["turns"] = child.Turns.Turns.Count, ["folder"] = pane.Descriptor.WorkingDirectory
            };
        });
        return new JsonObject
        {
            ["pane"] = TeamIds.Pane(paneId), ["direct"] = caller.DirectOn, ["may_direct"] = lead.Allowed, ["why_not"] = lead.Allowed ? null : lead.Message,
            ["children"] = new JsonArray([.. children]),
            ["profiles"] = new JsonArray([.. Profiles.Select(profile => (JsonNode)new JsonObject
            {
                ["id"] = profile.Id, ["name"] = profile.Name, ["agent"] = profile.Agent, ["permission_mode"] = profile.PermissionMode,
                ["model"] = profile.Model ?? "the agent's default", ["agents_may_start"] = profile.AllowSpawn
            })])
        };
    }

    private async Task<JsonNode?> SpawnAsync(string paneId, JsonObject parameters)
    {
        var lead = PaneById(paneId) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running.");
        var team = _paneTeams[paneId];
        var role = TeamText.OneLine(Text(parameters, "role"), 60);
        var task = TeamText.Clean(Text(parameters, "task"));
        if (role.Length == 0 || task.Trim().Length == 0) throw new TeamRefusal(TeamRefusal.BadRequest, "spawn needs a role and a task.");
        var profileId = Text(parameters, "profile");
        var folder = Text(parameters, "folder") is { Length: > 0 } asked ? asked : lead.Descriptor.WorkingDirectory;
        // The rules are asked as things stand; asked again after the first-spawn question, since Direct, the setting, the profile
        // or the count of running sub-agents may have changed while it was up.
        (TeamProfile? Profile, AgentDefinition? Definition, TeamDecision Decision) Decide()
        {
            var caller = TeamCallerOf(paneId) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running.");
            var named = Profiles.FirstOrDefault(item => item.Id == profileId);
            var agent = named is null ? null : _preferences.Agents.FirstOrDefault(item => item.Id == named.Agent);
            var allowed = new List<string> { lead.Descriptor.WorkingDirectory };
            if (RootFor(lead.Descriptor.WorkingDirectory) is { } root) allowed.Add(root);
            var at = DateTimeOffset.UtcNow;
            var running = _paneTeams.Count(entry => entry.Value.LeadId == paneId && PaneById(entry.Key) is { IsRunning: true } && entry.Value.Turns?.State != ChildState.Exited);
            var facts = new SpawnFacts(named, agent is not null && AgentOn(agent.Id), folder, allowed, running,
                team.Spawns.Count(spawned => at - spawned < TimeSpan.FromHours(1)), LiveOrStarting(lead), agent?.ToolId);
            var decision = TeamPolicy.Spawn(_preferences.AllowAgentTeams, _teamLimits, caller, facts);
            if (!decision.Allowed) throw decision.ToRefusal();
            return (named, agent, decision);
        }
        var (profile, definition, decision) = Decide();
        if (!Directory.Exists(folder)) throw new TeamRefusal(TeamRefusal.FolderNotAllowed, "The folder does not exist: " + folder);
        if (decision.NeedsConfirmation)
        {
            var answer = await ConfirmFirstSpawnAsync(lead, profile!, definition!, role, folder, task);
            if (answer is null) throw new TeamRefusal(TeamRefusal.Busy, "SicTerm's question closed before the user answered it; nothing started. Ask again.");
            if (answer == false) throw new TeamRefusal(TeamRefusal.Declined, "The user said no to this pane starting sub-agents. Ask the user before trying again.");
            if (PaneById(paneId) is not { IsRunning: true }) throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running.");
            team.Confirmed = true;
            (profile, definition, _) = Decide();
        }
        var now = DateTimeOffset.UtcNow;
        team.Spawns.Add(now);
        var (pane, turn) = await StartChildAsync(lead, profile!, definition!, role, folder, task);
        Diagnostics.Log($"teams: {lead.Descriptor.Id} started {pane.Descriptor.Id} ({profile!.Id}, {role})");
        _commsAgents[paneId] = lead.Descriptor.AgentId;
        _commsAgents[pane.Descriptor.Id] = definition!.Id;
        _comms.Add(paneId, CommsKind.Task, pane.Descriptor.Id, role, task, profile: profile.Id, turn: turn, via: "task file");
        return new JsonObject
        {
            ["pane"] = TeamIds.Pane(pane.Descriptor.Id), ["turn"] = turn, ["profile"] = profile.Id, ["agent"] = definition!.Id, ["role"] = role,
            ["permission_mode"] = profile.PermissionMode, ["model"] = profile.Model ?? "the agent's default", ["folder"] = folder
        };
    }

    /// <summary>
    /// The question before a pane's first sub-agent: what will start, as what, where, and with what task; Allow or Deny. Asked once
    /// per pane; its later sub-agents follow Settings. With another dialog up, SicTerm cannot ask, and the spawn is refused. Null when
    /// the question closed without Allow or Deny (seen once, December 15, 2026, while a second lead in the window was working; the cause was
    /// not found): the lead hears to ask again, not that the user said no.
    /// </summary>
    private async Task<bool?> ConfirmFirstSpawnAsync(SessionPane lead, TeamProfile profile, AgentDefinition definition, string role, string folder, string task)
    {
        if (_dialogsOpen > 0) throw new TeamRefusal(TeamRefusal.Busy, "SicTerm is showing another question; ask again in a moment.");
        var content = new StackPanel { Spacing = 10, MinWidth = 420, MaxWidth = 520 };
        var intro = _theme.Caption(TeamAgentName(lead.Descriptor.AgentId) + " in “" + lead.Label + "” asks to start a sub-agent beside it. SicTerm asks once for each directing pane; later sub-agents follow Settings → Agents.");
        intro.TextWrapping = TextWrapping.Wrap; intro.TextTrimming = TextTrimming.None;
        content.Children.Add(intro);
        var rows = new Grid { ColumnSpacing = 12, RowSpacing = 6 };
        rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Row(string label, string value, bool mono = false)
        {
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = _theme.Tertiary(label); Grid.SetRow(name, rows.RowDefinitions.Count - 1); rows.Children.Add(name);
            var text = mono ? _theme.MonoText(value) : _theme.BodyText(value, 13);
            text.TextWrapping = TextWrapping.Wrap; text.TextTrimming = TextTrimming.None;
            Grid.SetRow(text, rows.RowDefinitions.Count - 1); Grid.SetColumn(text, 1); rows.Children.Add(text);
        }
        Row("Profile", profile.Name + " (" + definition.Name + ")");
        Row("Model", profile.Model ?? "The agent's default; the pane header shows the model the session reports");
        Row("Role", role);
        Row("Permission mode", profile.PermissionMode + " · its prompts are answered by the user only");
        Row("Folder", folder, mono: true);
        content.Children.Add(rows);
        var preview = _theme.MonoText(task.Length > 1200 ? task[..1200] + "…" : task);
        preview.TextWrapping = TextWrapping.Wrap; preview.TextTrimming = TextTrimming.None;
        content.Children.Add(new ScrollViewer { Content = preview, MaxHeight = 200, Padding = new Thickness(0, 0, 12, 0) });
        var dialog = Dialog("Let " + TeamAgentName(lead.Descriptor.AgentId) + " start " + profile.Name + "?", content, "Allow");
        dialog.CloseButtonText = "Deny";
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.Resources["ContentDialogMaxWidth"] = 640.0;
        var denied = false;
        dialog.CloseButtonClick += (_, _) => denied = true;
        var asked = DateTimeOffset.UtcNow;
        var result = await dialog.ShowAsync();
        Diagnostics.Log($"teams: first-spawn question for {lead.Descriptor.Id} answered {result} after {(DateTimeOffset.UtcNow - asked).TotalSeconds:0.0} s");
        return result == ContentDialogResult.Primary ? true : denied ? false : null;
    }

    /// <summary>
    /// Opens the sub-agent in its lead's tab while the tab holds fewer than <see cref="PaneLayout.MaxPanes"/> panes and one has
    /// the room: the first to the lead's right, each later one in the roomiest of the lead's sub-agents, split along its longer
    /// side, so they tile rather than halve the last one again and again (<see cref="PaneLayout.SubAgentSplit"/>); else in a tab
    /// of its own. Room is judged on the tab's tree laid out at the content area's size, as a tab not showing, and a pane just
    /// added, are not laid out yet. The task goes in a file the agent can read, and the agent starts with one line pointing at
    /// it, its profile's options, and, for Claude Code, a Stop hook that reports each turn's end.
    /// </summary>
    private async Task<(SessionPane Pane, string Turn)> StartChildAsync(SessionPane lead, TeamProfile profile, AgentDefinition definition, string role, string folder, string task)
    {
        var tool = definition.ToolId;
        var adapter = AgentAdapters.Of(tool);
        var now = DateTimeOffset.UtcNow;
        var (sessionId, creationName) = FreshStart.NewIdentity(tool, now);
        var saved = new SavedPane(Guid.NewGuid().ToString("N"), definition.Id, role, folder, definition.HistoryDirectory, sessionId, creationName, Unsaved: true);
        var host = HostOf(lead) ?? throw new TeamRefusal(TeamRefusal.Unavailable, "The directing pane's tab has closed.");
        var siblings = host.Panes.Where(pane => _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadId == lead.Descriptor.Id).Select(pane => pane.Descriptor.Id).ToList();
        var (width, height) = TabContentArea();
        var spot = host.Closing ? null : PaneLayout.SubAgentSplit(PaneLayout.Arrange(host.Content.Tree, width, height, PaneSplitter.GrabSize), lead.Descriptor.Id, siblings, PaneSplitter.GrabSize);
        SessionPane pane;
        if (spot is { Pane: var targetId, Direction: var direction } && host.Panes.FirstOrDefault(each => each.Descriptor.Id == targetId) is { } target) pane = AddPane(host, saved, target, direction);
        else
        {
            var made = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), role, [saved]), select: false);
            pane = made.Panes[0];
            PlaceTab(made, follow: false);
        }
        SaveLayout();
        var turns = new ChildTurns(adapter.TurnSignal);
        var child = new PaneTeam { Token = TeamIds.NewToken(), Tool = tool, LeadId = lead.Descriptor.Id, Profile = profile, Role = role, Turns = turns, LaunchedAt = now };
        _paneTeams[saved.Id] = child;
        turns.Changed += () => DispatcherQueue.TryEnqueue(() => TurnsChanged(saved.Id));
        var turn = turns.Begin();
        try
        {
            var file = TaskFiles.Write(TaskFiles.Folder(adapter, _options.DataDirectory, Path.GetTempPath()), TeamAgentName(lead.Descriptor.AgentId) + " (lead)", role, task);
            child.Nonce = file.Nonce;
            var arguments = new List<string>(profile.Arguments);
            if (tool == "claude") arguments.AddRange(await Task.Run(() => ClaudeChildArguments(definition, folder, Path.GetDirectoryName(file.Path)!)));
            else if (tool == "agy" && await Task.Run(() => LimitArguments(definition, folder)) is { } agyArguments) arguments.AddRange(agyArguments);
            arguments.AddRange(AgentAdapters.FirstPromptArguments(tool, file.Pointer) ?? throw new TeamRefusal(TeamRefusal.ToolUnsupported, definition.Name + " takes no first message at launch."));
            var request = AgentLaunchBuilder.Build(AgentDetection.PowerShellPath, definition, folder, newSessionId: adapter.AssignsSessionId ? sessionId : null, extraArguments: arguments,
                hermesInterface: _preferences.HermesInterface);
            // The pipe and token only for a sub-agent whose Stop hook reports with them (Claude Code): an Antigravity sub-agent loads
            // SicTerm's plugin too, which offers its tools wherever both are set, and a sub-agent directs nothing.
            pane.TeamEnvironment = TeamEnvironment(saved.Id, child.Token, withPipe: adapter.TurnSignal == TurnSignal.StopHook);
            pane.PathPrepend = File.Exists(CliPath) ? [CliFolder] : null;
            ShowTeamBadges(pane);
            await pane.StartAsync(request, new("a sub-agent started by " + lead.Label, now), () => !CloseDecided(pane), takeSpare: () => _terminalPool?.Take());
            BindCreated(pane, definition, now);
            return (pane, turn);
        }
        catch (Exception exception) when (exception is not TeamRefusal && !pane.IsRunning)
        {
            _paneTeams.Remove(saved.Id);
            if (HostOf(pane) is { } failed) await ClosePaneAsync(failed, pane, decided: true);
            throw new TeamRefusal(TeamRefusal.Unavailable, definition.Name + " did not start: " + exception.Message);
        }
    }

    /// <summary>The settings file for a Claude Code sub-agent: the status line, when on, and the Stop hook that reports each turn's end.</summary>
    /// <remarks>
    /// The task file is read without a question by a Read rule for SicTerm's tasks folder alone: its full path, forward slashed, as
    /// the file is read (a short path's 8.3 names match nothing; a space is fine inside the parentheses). An added directory
    /// (--add-dir) made Claude Code ask whether to trust it instead, answering No, exit by default (December 15, 2026). The rule goes
    /// before --settings, since --allowedTools takes every word up to the next option and would take the first message too.
    /// </remarks>
    private string[] ClaudeChildArguments(AgentDefinition agent, string directory, string taskFolder)
    {
        if (agent.Arguments.Contains("--settings"))
        {
            Diagnostics.Log("teams: Claude Code's own arguments give --settings, so its sub-agent has no Stop hook and its turns cannot be told to end");
            return [];
        }
        string? statusLine = null;
        var helper = Path.Combine(AppContext.BaseDirectory, ClaudeStatusLine.ExecutableName);
        if (_preferences.ShowUsageLimits && File.Exists(helper))
            statusLine = ClaudeStatusLine.SettingsJson(ClaudeStatusLine.Command(helper, _options.Isolated ? _options.DataDirectory : null, ShortPath), ClaudeStatusLine.UserStatusLine(agent.HistoryDirectory, directory));
        var settings = TeamLaunch.ClaudeChildSettings(statusLine, TeamLaunch.HookCommand(CliPath, ShortPath));
        var readTasks = "Read(" + Path.GetFullPath(taskFolder).Replace('\\', '/').TrimEnd('/') + "/**)";
        return ["--allowedTools", readTasks, "--settings", ClaudeStatusLine.WriteSettings(_options.DataDirectory, settings, "claude-team-settings-")];
    }

    /// <summary>The variables a pane needs to use SicTerm's tools: its id, the pipe and its token (unless <paramref name="withPipe"/> is off), and the data folder.</summary>
    private Dictionary<string, string?> TeamEnvironment(string paneId, string token, bool withPipe = true) => new()
    {
        [TeamVariables.Pane] = paneId, [TeamVariables.Pipe] = withPipe ? _teamPipe : null, [TeamVariables.Token] = withPipe ? token : null, [TeamVariables.Data] = _options.DataDirectory
    };

    /// <summary>
    /// The options and variables that give a lead its tools, for a pane of an agent that can lead started while the setting is on; none
    /// otherwise, and none for a sub-agent, which directs nothing. Called as the pane's launch is built.
    /// </summary>
    private string[]? LeadArguments(SessionPane? pane, AgentDefinition definition)
    {
        if (pane is null || !_preferences.AllowAgentTeams || _teamPipe is null || !File.Exists(CliPath)) return null;
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { LeadId: not null }) return null;
        var adapter = AgentAdapters.Of(definition);
        if (!adapter.CanLead) return null;
        // Antigravity leads only through SicTerm's plugin, installed for this copy's sic.exe (Settings → Agents).
        if (adapter.LeadChannel == LeadChannel.Plugin && AgyPluginHere != AgyPluginState.Installed) return null;
        var existing = _paneTeams.GetValueOrDefault(pane.Descriptor.Id);
        var team = new PaneTeam { Token = TeamIds.NewToken(), Tool = definition.ToolId, Equipped = true, DirectOn = existing?.DirectOn ?? false, Confirmed = existing?.Confirmed ?? false };
        _paneTeams[pane.Descriptor.Id] = team;
        var environment = TeamEnvironment(pane.Descriptor.Id, team.Token);
        // OpenCode's server comes in a config layer in this pane's environment alone, beside any the user passes there.
        if (adapter.LeadChannel == LeadChannel.EnvConfig)
            environment[TeamLaunch.OpenCodeConfigVariable] = TeamLaunch.OpenCodeConfigContent(CliPath, Environment.GetEnvironmentVariable(TeamLaunch.OpenCodeConfigVariable));
        pane.TeamEnvironment = environment;
        pane.PathPrepend = [CliFolder];
        ShowTeamBadges(pane);
        return adapter.LeadChannel switch
        {
            LeadChannel.McpConfigFile => TeamLaunch.ClaudeMcpArguments(CliPath),
            LeadChannel.McpOverrides => TeamLaunch.CodexMcpArguments(CliPath),
            // The plugin's server is already in every agy session, and OpenCode's is in its environment: the pane's variables are all.
            _ => []
        };
    }

    /// <summary>Every pane SicTerm starts gets the cli folder first on its PATH, so <c>sic search</c> and the rest work in it.</summary>
    private void GiveCliPath(SessionPane pane) { if (File.Exists(CliPath)) pane.PathPrepend = [CliFolder]; }

    private async Task<JsonNode?> SendAsync(string paneId, JsonObject parameters)
    {
        var (_, childId, child) = OwnChild(paneId, Text(parameters, "pane"), TeamPolicy.Send);
        var pane = PaneById(childId)!;
        var message = TeamText.Clean(Text(parameters, "message"));
        if (message.Trim().Length == 0) throw new TeamRefusal(TeamRefusal.BadRequest, "send needs a message.");
        var lead = PaneById(paneId)!;
        var from = TeamAgentName(lead.Descriptor.AgentId) + " (lead)";
        string line;
        if (TeamText.FitsInline(message)) line = TeamText.FollowUp(from, message);
        else
        {
            var file = TaskFiles.Write(TaskFiles.Folder(AgentAdapters.Of(child.Tool), _options.DataDirectory, Path.GetTempPath()), from, child.Role ?? "", message);
            line = TeamText.FollowUp(from, file.Pointer);
        }
        if (pane.Terminal is not { } terminal) throw new TeamRefusal(TeamRefusal.Exited, "This sub-agent has exited.");
        // The line first, typed as plain text on one line (an escape would interrupt an agent that has not turned on bracketed paste),
        // then the state checked again, then Enter on its own after a pause, as AgentExit sends its command: a prompt that appeared
        // meanwhile is never answered by it, and an Enter close behind typed text is not read as a newline. Refused, the line is cleared.
        await terminal.WriteAsync(line);
        await Task.Delay(AgentExit.EnterPause);
        if (child.Turns!.State is not ChildState.Idle || child.Turns.Control != ChildControl.Lead || !pane.IsRunning)
        {
            if (pane.IsRunning) await terminal.WriteAsync(AgentExit.For(child.Tool)?.ClearLine ?? "\u0005\u0015");
            throw new TeamRefusal(child.Turns.Control == ChildControl.User ? TeamRefusal.TakenOver : child.Turns.State == ChildState.Blocked ? TeamRefusal.Blocked : TeamRefusal.Busy,
                "The sub-agent's state changed before the message was sent; it was not sent.");
        }
        var turn = child.Turns.Begin();
        await terminal.WriteAsync("\r");
        // An agent that reports its state says when the turn begins; one still idle after a while took the Enter as a newline, so it
        // is pressed once more (AgentExit.EnterRetry).
        if (AgentAdapters.Of(child.Tool).TurnSignal == TurnSignal.StatusAndTranscript)
        {
            await Task.Delay(AgentExit.EnterRetry);
            if (child.Turns.State == ChildState.Starting && child.Turns.Control == ChildControl.Lead && pane.IsRunning) await terminal.WriteAsync("\r");
        }
        Diagnostics.Log($"teams: {paneId} sent {childId} {turn} ({message.Length} characters)");
        _comms.Add(paneId, CommsKind.Message, childId, child.Role ?? "", message, profile: child.Profile?.Id, turn: turn, via: TeamText.FitsInline(message) ? "typed line" : "task file");
        return new JsonObject { ["pane"] = TeamIds.Pane(childId), ["turn"] = turn };
    }

    private async Task<JsonNode?> CloseChildAsync(string paneId, JsonObject parameters)
    {
        var (_, childId, closing) = OwnChild(paneId, Text(parameters, "pane"), TeamPolicy.Close);
        _comms.Add(paneId, CommsKind.Closed, childId, closing.Role ?? "", (closing.Role ?? "The sub-agent") + " closed by its lead.", profile: closing.Profile?.Id);
        if (PaneById(childId) is { } pane && HostOf(pane) is { } host) await ClosePaneAsync(host, pane, decided: true);
        Diagnostics.Log($"teams: {paneId} closed {childId}");
        return new JsonObject { ["pane"] = TeamIds.Pane(childId), ["closed"] = PaneById(childId) is null };
    }

    /// <summary>A Claude Code sub-agent's Stop hook: its turn ended, with its reply and the model it runs. Only the pane itself may say so.</summary>
    private JsonNode? HookStop(string paneId, JsonObject parameters)
    {
        if (_paneTeams.GetValueOrDefault(paneId) is not { Turns: { } turns } child) return new JsonObject { ["noted"] = false };
        if (Text(parameters, "transcript_path") is { Length: > 0 } transcript && Path.IsPathFullyQualified(transcript)) child.Transcript = new(transcript);
        turns.StopHook(Text(parameters, "reply"), Text(parameters, "model"));
        return new JsonObject { ["noted"] = true };
    }

    private static JsonObject WaitJson(WaitAnswer answer, ChildControl control) => new()
    {
        ["status"] = answer.Status, ["turn"] = answer.Turn, ["reply"] = answer.Reply, ["kind"] = answer.Kind, ["model"] = answer.Model,
        ["control"] = control == ChildControl.User ? "user" : "lead",
        ["next"] = answer.Status switch
        {
            WaitAnswer.StillWorking => "Call wait again with the same turn.",
            WaitAnswer.Blocked => "The sub-agent waits on the user, who alone answers it; SicTerm shows the prompt in its pane and in Team Comms. Call wait again with the same turn.",
            WaitAnswer.TakenOver => "The user is working with the sub-agent. Leave it until the user hands it back.",
            _ => null
        }
    };

    /// <summary>
    /// The sub-agent's transcript, in the history folder of the agent its pane runs (two agents of one tool may keep their
    /// histories apart): OpenCode's is the session SicTerm named at launch, in opencode.db; Codex's, Antigravity's and Hermes's are
    /// found by the task's nonce in a session begun since its launch. A Hermes sub-agent's pane is linked to the session found, as a
    /// new Hermes pane is once Hermes has written it.
    /// </summary>
    private TranscriptSource? FindTranscript(string childId, PaneTeam child)
    {
        if (child.Transcript is { } known) return known;
        if (child.Nonce is not { } nonce || PaneById(childId) is not { } pane) return null;
        if (pane.Descriptor.HistoryDirectory is not { Length: > 0 } home) return null;
        switch (child.Tool)
        {
            case "codex": return child.Transcript = TranscriptTail.FindCodexRollout(home, nonce, child.LaunchedAt) is { } rollout ? new(rollout) : null;
            case "agy": return child.Transcript = TranscriptTail.FindAgyTranscript(home, nonce, child.LaunchedAt) is { } found ? new(found) : null;
            case "opencode": return child.Transcript = pane.Descriptor.SessionId is { } session ? new(Path.Combine(home, OpenCodeHistoryReader.DatabaseName), session) : null;
            case "hermes":
                if (TranscriptTail.FindHermesSession(home, nonce, child.LaunchedAt) is not { } id) return null;
                if (pane.Descriptor.SessionId is null && !AllPanes.Any(other => other.Descriptor.SessionId == id))
                {
                    pane.UpdateIdentity(pane.Descriptor with { SessionId = id });
                    if (HostOf(pane) is { } host) AdoptIdentity(host, pane, Sic.Core.Appearance.TabLabels.Key(pane.Descriptor.AgentId, id));
                    SaveLayout();
                }
                return child.Transcript = new(Path.Combine(home, "state.db"), id);
            default: return null;
        }
    }

    /// <summary>
    /// A status report ended a turn of an agent whose turns end so: the transcript is read for a reply written since the turn
    /// began, a few times over a few seconds while the agent finishes writing it. Nothing found leaves the turn open.
    /// </summary>
    private void ConfirmTurnEnd(string paneId, PaneTeam child)
    {
        if (child.Turns is not { EndPending: true } turns || turns.Current is not { } turn || Interlocked.Exchange(ref child.Checking, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var delay in new[] { 300, 1000, 2000, 4000, 8000 })
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    if (!turns.EndPending || turns.Current?.Id != turn.Id) return;
                    var transcript = await OnUi(() => FindTranscript(paneId, child)).ConfigureAwait(false);
                    if (transcript is null) continue;
                    if (TranscriptTail.LastReply(child.Tool, transcript, since: turn.StartedAt) is { } reply) { turns.Confirmed(reply.Text, reply.Model); return; }
                }
                Diagnostics.Log($"teams: {paneId} reported the end of {turn.Id}, but no reply was found in its transcript");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TeamRefusal) { }
            finally { Interlocked.Exchange(ref child.Checking, 0); }
        });
    }

    /// <summary>
    /// A sub-agent's turns changed: its header's badges follow, and Team Comms reads what happened (a reply, a prompt, a
    /// takeover); a prompt only the user answers is also a notification while SicTerm is not in front.
    /// </summary>
    private void TurnsChanged(string childId)
    {
        if (PaneById(childId) is { } shown) ShowTeamBadges(shown);
        if (_paneTeams.GetValueOrDefault(childId) is not { LeadId: { } lead, Turns: { } turns } child) return;
        foreach (var entry in _comms.Observe(lead, childId, child.Role ?? "", turns))
            if (entry.Kind == CommsKind.Blocked) NotifyBlocked(childId, entry);
        QueueCommsRefresh();
    }

    /// <summary>The team events of a pane, wired once as it is made.</summary>
    private void WireTeam(SessionPane pane)
    {
        pane.ProgramReported += (source, status) =>
        {
            if (status.Id is not null || _paneTeams.GetValueOrDefault(source.Descriptor.Id) is not { Turns: { } turns } child) return;
            turns.Reported(status.State, status.Kind);
            ConfirmTurnEnd(source.Descriptor.Id, child);
        };
        pane.UserTyped += source =>
        {
            if (_paneTeams.GetValueOrDefault(source.Descriptor.Id) is not { Turns: { } turns }) return;
            if (turns.UserInput() == InputOutcome.TakeOver) Diagnostics.Log($"teams: the user took over {source.Descriptor.Id} by typing");
        };
        pane.ProcessExited += source => 
        {
            if (_paneTeams.GetValueOrDefault(source.Descriptor.Id) is not { Turns: { } turns } child) return;
            turns.Exited();
            // A sub-agent its lead closed has its line already.
            if (child.LeadId is { } lead && !CloseDecided(source)) _comms.ObserveExit(lead, source.Descriptor.Id, child.Role ?? "");
        };
        pane.TeamControlRequested += source =>
        {
            if (_paneTeams.GetValueOrDefault(source.Descriptor.Id) is not { Turns: { } turns }) return;
            if (turns.Control == ChildControl.User) turns.HandBack(); else turns.TakeOver();
            ShowTeamBadges(source);
        };
        pane.DirectToggled += (source, on) =>
        {
            if (_paneTeams.GetValueOrDefault(source.Descriptor.Id) is { Equipped: true } team) team.DirectOn = on;
            ShowTeamBadges(source);
            QueueCommsRefresh();
        };
        pane.Disposed += source =>
        {
            var id = source.Descriptor.Id;
            // A lead's comms go with it.
            if (_paneTeams.GetValueOrDefault(id) is { LeadId: null }) _comms.Forget(id, [.. _paneTeams.Where(entry => entry.Value.LeadId == id).Select(entry => entry.Key)]);
            _commsUnseen.Remove(id);
            _paneTeams.Remove(id);
            QueueCommsRefresh();
            // Its sub-agents become ordinary panes: nothing directs them now.
            foreach (var (childId, child) in _paneTeams.Where(entry => entry.Value.LeadId == id).ToArray()) DetachIfLeadGone(childId, child);
        };
    }

    /// <summary>A sub-agent whose lead is gone is an ordinary pane from then on.</summary>
    private void DetachIfLeadGone(string childId, PaneTeam? child)
    {
        if (child?.LeadId is not { } leadId || PaneById(leadId) is not null) return;
        _paneTeams.Remove(childId);
        if (PaneById(childId) is { } pane) pane.ShowTeam(null);
    }

    /// <summary>The header's team parts for <paramref name="pane"/>: a lead's Direct switch, or a sub-agent's badges and control.</summary>
    private void ShowTeamBadges(SessionPane pane)
    {
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { } team) { pane.ShowTeam(null); return; }
        if (team.Turns is { } turns)
            pane.ShowTeam(new SessionPane.TeamBadges(false, false, team.Role, team.Profile?.PermissionMode, turns.Model ?? team.Profile?.Model, turns.Model is not null, turns.Control == ChildControl.User));
        else pane.ShowTeam(team.Equipped && _preferences.AllowAgentTeams ? new SessionPane.TeamBadges(true, team.DirectOn, null, null, null, false, null) : null);
    }

    /// <summary>Settings → Agents → Let agents direct other panes: takes effect for panes started from now on; the Direct switches follow.</summary>
    private void SetAllowAgentTeams(bool on)
    {
        _preferences.AllowAgentTeams = on;
        SavePreferences();
        foreach (var pane in AllPanes) ShowTeamBadges(pane);
        QueueCommsRefresh();
    }

    /// <summary>A profile's Agents may start it switch.</summary>
    private void SetProfileSpawn(string id, bool on)
    {
        _preferences.TeamProfiles = Profiles.Select(profile => profile.Id == id ? profile with { AllowSpawn = on } : profile).ToList();
        SavePreferences();
    }

    /// <summary>Settings → Agents → Agent teams: the window's switch, and each profile's switch.</summary>
    private void BuildTeamsSection(StackPanel page)
    {
        page.Children.Add(Section("Agent teams"));
        var allow = new ToggleSwitch { Header = "Let agents direct other panes", IsOn = _preferences.AllowAgentTeams };
        allow.Toggled += (_, _) => SetAllowAgentTeams(allow.IsOn);
        Explain(allow, "Claude Code, Codex and OpenCode panes started from now on get SicTerm's tools, and Antigravity panes with its plugin installed (below). A pane directs sub-agents once the Direct switch in its header is on and the first one is allowed.");
        page.Children.Add(allow);
        var notify = new ToggleSwitch { Header = "Notify when a sub-agent waits", IsOn = _preferences.TeamNotifications };
        notify.Toggled += (_, _) => { _preferences.TeamNotifications = notify.IsOn; SavePreferences(); };
        Explain(notify, "A Windows notification when a sub-agent waits on a prompt only the user answers while SicTerm is not in front; a click goes to its pane. Windows' Do not disturb holds it back.");
        page.Children.Add(notify);
        var note = _theme.Caption("Agents start sub-agents only from these profiles, by name, and never pass options of their own. A sub-agent's permission prompts are answered by the user only.");
        note.TextWrapping = TextWrapping.Wrap; note.TextTrimming = TextTrimming.None;
        page.Children.Add(note);
        foreach (var profile in Profiles)
        {
            var toggle = new ToggleSwitch
            {
                Header = profile.Label,
                OnContent = "Agents may start it", OffContent = "Manual only", IsOn = profile.AllowSpawn
            };
            var id = profile.Id;
            toggle.Toggled += (_, _) => SetProfileSpawn(id, toggle.IsOn);
            ToolTipService.SetToolTip(toggle, "Profile " + profile.Id + ": " + string.Join(' ', profile.Arguments));
            page.Children.Add(toggle);
        }
        var copy = Theme.TextButton("Copy the agent rules (sic --skill)", "The short rules SicTerm gives agents that direct sub-agents, for an agent that prefers them in a file of its own");
        copy.Click += (_, _) =>
        {
            try { ClipboardWrite.SetText(TeamSkill.Text); NotifyBriefly("Copied to the clipboard", "The agent rules, as sic --skill prints them."); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError("Not copied: " + exception.Message); }
        };
        page.Children.Add(copy);
        BuildAgyPluginRow(page);
    }

    private static string UserProfile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>SicTerm's Antigravity plugin, for this copy's sic.exe.</summary>
    private static AgyPluginState AgyPluginHere => AgyPlugin.State(UserProfile, CliPath);

    /// <summary>
    /// Settings → Agents → Agent teams: the Antigravity plugin's state, and Install or Remove. Installed only when the user clicks,
    /// by agy's own <c>agy plugin install</c>; nothing of agy's is written otherwise.
    /// </summary>
    private void BuildAgyPluginRow(StackPanel page)
    {
        var row = new StackPanel { Spacing = 6, Margin = new Thickness(0, 12, 0, 0) };
        var heading = _theme.BodyText("Antigravity plugin", 13, 600);
        row.Children.Add(heading);
        var status = _theme.Caption("");
        status.TextWrapping = TextWrapping.Wrap; status.TextTrimming = TextTrimming.None;
        row.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var install = Theme.TextButton("Install Antigravity plugin", "Write SicTerm's plugin and install it with agy plugin install");
        var remove = Theme.TextButton("Remove Antigravity plugin", "Uninstall it with agy plugin uninstall " + AgyPlugin.Name);
        buttons.Children.Add(install); buttons.Children.Add(remove);
        row.Children.Add(buttons);
        void Refresh()
        {
            var agy = _preferences.Agents.FirstOrDefault(agent => agent.ToolId == "agy" && AgentOn(agent.Id));
            var state = AgyPluginHere;
            status.Text = state switch
            {
                AgyPluginState.Installed => "Installed. Antigravity panes started from now on, while Let agents direct other panes is on, show Direct and may lead sub-agents. Antigravity loads it in every session; outside such a pane it offers nothing.",
                AgyPluginState.Elsewhere => "Installed for another copy of SicTerm, or for one since moved. Install points it at this copy.",
                _ => agy is null ? "Antigravity is not detected." : "Not installed. Antigravity takes SicTerm's tools only through a plugin, which Antigravity loads in every session; outside a directing SicTerm pane it offers nothing."
            };
            install.Content = state == AgyPluginState.Elsewhere ? "Install for this copy" : "Install Antigravity plugin";
            install.Visibility = state == AgyPluginState.Installed ? Visibility.Collapsed : Visibility.Visible;
            remove.Visibility = state == AgyPluginState.Absent ? Visibility.Collapsed : Visibility.Visible;
            install.IsEnabled = remove.IsEnabled = agy is not null && File.Exists(CliPath);
        }
        async Task Run(bool installing)
        {
            if (_preferences.Agents.FirstOrDefault(agent => agent.ToolId == "agy" && AgentOn(agent.Id)) is not { } agy) return;
            install.IsEnabled = remove.IsEnabled = false;
            try
            {
                var bundle = AgyPlugin.BundleFolder(_options.DataDirectory);
                if (installing) await Task.Run(() => AgyPlugin.WriteBundle(bundle, CliPath, TeamVersion));
                var (exit, output) = await RunAgyAsync(agy.Executable, installing ? ["plugin", "install", bundle] : ["plugin", "uninstall", AgyPlugin.Name]);
                Diagnostics.Log($"teams: agy plugin {(installing ? "install" : "uninstall")} exited {exit}: {output.ReplaceLineEndings(" ").Trim()}");
                var state = AgyPluginHere;
                if (installing ? state == AgyPluginState.Installed : state == AgyPluginState.Absent)
                    NotifyBriefly(installing ? "Antigravity plugin installed" : "Antigravity plugin removed", installing ? "Antigravity panes started from now on may lead." : "Antigravity panes no longer lead.");
                else ShowError("agy plugin " + (installing ? "install" : "uninstall") + " did not take (exit code " + exit + "): " + output.Trim());
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                ShowError("agy plugin " + (installing ? "install" : "uninstall") + " failed: " + exception.Message);
            }
            finally { Refresh(); }
        }
        install.Click += async (_, _) => await Run(installing: true);
        remove.Click += async (_, _) => await Run(installing: false);
        Refresh();
        page.Children.Add(row);
    }

    /// <summary>Runs agy with <paramref name="arguments"/> in PowerShell, as detection finds it (the user's profile loaded), hidden; its exit code and output.</summary>
    private static async Task<(int Exit, string Output)> RunAgyAsync(string executable, string[] arguments)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var script = "[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding $false; & " + Quote(executable) + " " + string.Join(' ', arguments.Select(Quote)) + " 2>&1; exit $LASTEXITCODE";
        var start = new System.Diagnostics.ProcessStartInfo(AgentDetection.PowerShellPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)));
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("PowerShell did not start.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw new TimeoutException("agy did not finish within 60 seconds."); }
        return (process.ExitCode, await output + await errors);
    }
}
