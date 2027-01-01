using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// An Antigravity lead woken in the real window, with a stand-in for agy: a shell pane, the lead's carrier and <c>sic standby</c> as they are, and a transcript
/// written step by step as agy 1.6.4 writes it.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>A launch prepared for an Antigravity lead that never runs: a start that fails, another launch in the pane, or the pane's close leaves nothing that a command could wait by.</summary>
    private async Task CheckLaunchThatEndsAsync(string data, Action<bool, string> check)
    {
        var agy = _preferences.Agents.Single(agent => agent.Id == "agy");
        var saved = new SavedPane(Guid.NewGuid().ToString("N"), "agy", "SicTeams smoke · no launch", Path.Combine(data, "missing-" + Guid.NewGuid().ToString("N")), agy.HistoryDirectory, null, Unsaved: true);
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams smoke · no launch", [saved]), select: false);
        var pane = host.Panes[0];
        var (sheet, seat) = (StandbyFiles.Sheet(_options.DataDirectory, saved.Id), StandbyFiles.Seat(_options.DataDirectory, saved.Id));
        void Prepare() => Leads(saved.Id, new PaneTeam { Run = pane.ReserveRun(), Token = TeamIds.NewToken(), Tool = "agy", Equipped = true, LaunchedAt = DateTimeOffset.UtcNow, Carrier = WakeCarrierOf(pane, "agy") });
        bool There() => File.Exists(sheet) && File.Exists(seat) && StandbyFiles.Held(StandbyFiles.Host(_options.DataDirectory), saved.Id) == true;
        bool Gone() => !File.Exists(sheet) && !File.Exists(seat) && StandbyFiles.Held(StandbyFiles.Host(_options.DataDirectory), saved.Id) != true;
        try
        {
            var before = pane.CurrentRunKey;
            Prepare();
            check(There(), "a launch is prepared");
            // The exit of the program before, come through only now, is not the end of what was made for the next one (TeamEndedWith).
            check(TeamEndedWith(pane, before) is null && TeamEndedWith(pane, pane.CurrentRunKey)?.Carrier is not null, "an exit ends the launch it is of alone");
            string? told = null;
            check(!await StartPaneAsync(pane, SmokeStart, text => told = text) && told is not null && Gone(), "a start that fails leaves nothing");
            Prepare();
            var again = There();
            LeadArguments(pane, _preferences.Agents.Single(agent => agent.Id == "claude"), out _);
            check(again && Gone(), "another launch in the pane leaves nothing of the one before");
            Prepare();
            again = There();
            await CloseTabAsync(host.Item, decided: true);
            check(again && await EventuallyAsync(Gone, 5000), "a pane that closes before it ran leaves nothing");
        }
        finally { if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true); }
    }

    private async Task<bool> CheckAgyAutoWakeAsync(string data)
    {
        var (autoWake, budgets, commsOpen) = (_preferences.TeamAutoWake, _preferences.TeamBudgets, _preferences.TeamCommsOpen);
        string session = Guid.NewGuid().ToString("D"), other = Guid.NewGuid().ToString("D");
        var home = Path.Combine(data, TeamSmokeRepoPrefix + "agy-" + Guid.NewGuid().ToString("N"));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var steps = new List<string>();
        TabHost? host = null;
        string? leadId = null, childId = null;
        void Check(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException($"An Antigravity lead's auto-wake did not run as expected: {what}. Lead: {(leadId is null ? null : _paneTeams.GetValueOrDefault(leadId))?.CarrierHold}. Before it: {string.Join("; ", steps)}.");
            steps.Add($"{clock.Elapsed.TotalSeconds:0.0} s {what}");
        }
        try
        {
            _preferences.TeamAutoWake = true;
            _preferences.TeamBudgets = new(StringComparer.Ordinal);
            void Step(string conversation, object step)
            {
                var path = TranscriptTail.AgyTranscript(home, conversation);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, JsonSerializer.Serialize(step) + "\n");
            }
            void User(string text, string? conversation = null) => Step(conversation ?? session, new { source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", content = "<USER_REQUEST>\n" + text + "\n</USER_REQUEST>" });
            void Calls(string tool, string? conversation = null) => Step(conversation ?? session, new { source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE", model = "claude-sonnet-5-5-low", content = "", tool_calls = new[] { new { name = tool, args = new { } } } });
            void Reply(string text, string status = "DONE") => Step(session, new { source = "MODEL", type = "PLANNER_RESPONSE", status, model = "claude-sonnet-5-5-low", content = text });
            void Runs(int task) => Step(session, new { source = "MODEL", type = "GENERIC", status = "RUNNING", content = $"Tool is running as a background task with task id: {session}/task-{task}\nTask Description: {StandbyCommand.Line}" });
            void Ended(int task, string output) => Step(session, new { source = "SYSTEM", type = "SYSTEM_MESSAGE", status = "DONE", content = $"[Message] content=Task id \"{session}/task-{task}\" finished with result:\nCommand exited with code 0\nCommand output:\n{output.Trim()}" });
            void In(string conversation) => File.WriteAllText(ClaudeStatusLine.ContextFile(_options.DataDirectory, conversation)!,
                ContextWindow.Serialize(new ContextReading(conversation, null, null, null, null, DateTimeOffset.UtcNow, leadId, 1)));

            SavedPane Fixture(string title, string history) => new(Guid.NewGuid().ToString("N"), "shell", "SicTeams smoke · " + title, data, history, history.Length > 0 ? session : null);
            host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams Antigravity wake smoke", [Fixture("Antigravity lead", home)]), select: true);
            var lead = host.Panes[0];
            var childPane = AddPane(host, Fixture("Antigravity's child", ""), lead, PaneSplit.Columns);
            foreach (var shell in new[] { lead, childPane }) await shell.StartAsync(CreateShellRequest(SmokeShellArguments, data), SmokeStart);
            foreach (var shell in new[] { lead, childPane }) await WaitForAsync(async () => (await shell.Terminal!.ReadScreenAsync()).Contains("READY"));
            (leadId, childId) = (lead.Descriptor.Id, childPane.Descriptor.Id);
            lead.AgentProcess = 1;
            Directory.CreateDirectory(ClaudeStatusLine.ContextFolder(_options.DataDirectory));
            var leadTeam = new PaneTeam
            {
                Token = TeamIds.NewToken(), Tool = "agy", Equipped = true, LaunchedAt = DateTimeOffset.UtcNow.AddMinutes(-1), Carrier = WakeCarrierOf(lead, "agy"),
                InputAtLaunch = lead.UserInput.Count, Tools = new TeamToolsCheck(startsOnFirstTurn: false, grace: TimeSpan.Zero)
            };
            leadTeam.Tools.Hello();
            _paneTeams[leadId] = leadTeam;
            _commsAgents[leadId] = "agy";
            ShowTeamBadges(lead);
            lead.ClickDirect();
            var child = AddChild(leadId, childId, "claude", Profiles.First(profile => profile.Agent == "claude"), "Wake", DateTimeOffset.UtcNow);
            _commsAgents[childId] = "claude";
            TeamChanged(childId);
            var environment = TeamEnvironment(leadId, leadTeam.Token);
            async Task<JsonObject?> Ls() => Json((await RunSicAsync(environment, null, "ls")).Output);
            var sheet = StandbyFiles.Sheet(_options.DataDirectory, leadId);
            var seat = StandbyFiles.Seat(_options.DataDirectory, leadId);
            // The command, as agy starts it: with the conversation in its environment.
            async Task<Task<(int Exit, string Output, string Error)>> Standby(string conversation)
            {
                var run = RunSicWithinAsync(TimeSpan.FromMinutes(2), new Dictionary<string, string?>(environment) { ["ANTIGRAVITY_CONVERSATION_ID"] = conversation, ["ANTIGRAVITY_ROOT_CONVERSATION_ID"] = conversation }, null, StandbyCommand.Verb);
                Check(await EventuallyAsync(() => StandbyFiles.Held(seat, conversation) == true || run.IsCompleted, 8000) && !run.IsCompleted, "a command waits");
                return run;
            }
            async Task<JsonObject?> TurnEnds() => Json((await RunSicWithinAsync(TimeSpan.FromSeconds(40), environment, new JsonObject
            {
                ["conversationId"] = session, ["rootConversationId"] = session, ["transcriptPath"] = TranscriptTail.AgyTranscript(home, session), ["hookEventName"] = "Stop", ["terminationReason"] = "NO_TOOL_CALL", ["continuationActive"] = false
            }.ToJsonString(), "hook", AgyStopHook.Kind)).Output);
            void End(string turn, string reply)
            {
                child.Turns!.StopHookFired(DateTimeOffset.UtcNow);
                if (!child.Turns.TryConfirm(turn, reply)) throw new InvalidOperationException("The Antigravity fixture's sub-agent turn did not end.");
            }
            int Wakes(string detail) => _comms.Of(leadId).Count(entry => entry.Kind == CommsKind.Wake && entry.Detail == detail);

            // Its turn: something is at work and nothing waits, so the answer says what to do, and the hook does when it is not done.
            In(session);
            User("go");
            Calls("ls");
            var first = child.Turns!.Begin();
            await lead.Terminal!.WriteAsync("STATUS:state=working\r");
            var asked = await Ls();
            Check(Str(asked, "wake_note") == AgyStandby.Note && Bool(asked?["auto_wake"] as JsonObject, "available") == true, "ls says that nothing waits");
            Reply("DONE");
            Check(Str(await TurnEnds(), "reason") == AgyStopHook.WaitReason, "the turn does not end with nothing waiting");
            Calls("run_command");
            var command = await Standby(session);
            Runs(1);
            asked = await Ls();
            Check(asked is not null && !asked.ContainsKey("wake_note"), "ls says nothing once it waits");
            Reply("PARKED");
            Check((await TurnEnds())?.Count == 0, "the turn ends");
            // Every surface shows it at rest, and what follows its turns goes by its report as before.
            bool ShownAtWork() => lead.Session.State == PaneState.Working;
            Check(await EventuallyAsync(() => !ShownAtWork() && lead.HeaderMark != StatusMark.Working && host.Shown[0].State == PaneState.Idle, 10000), "with its command waiting it is shown at rest");
            Check(lead.PresenceState == PaneState.Working && lead.Presence.Reported == ProgramState.Working && !command.IsCompleted, "its own report stands");

            // Its result: one wake, in the core's words, and Team Comms has it once agy recorded it. agy reports work all along, as it does without IsDaemon.
            End(first, "Built.");
            Check(await EventuallyAsync(() => command.IsCompleted, 20000), "the command ends with the result");
            var woken = (await command).Output;
            Check(woken.StartsWith(WakeMessage.Ready, StringComparison.Ordinal) && Wakes(WakeDetail.Sent) == 0, "it prints the wake");
            Ended(1, woken);
            Check(await EventuallyAsync(() => Wakes(WakeDetail.Sent) == 1, 5000), "the wake shows as taken");
            Check(await EventuallyAsync(() => ShownAtWork() && host.Shown[0].State == PaneState.Working, 3000), "woken, it is shown at work");
            Calls("wait");
            var given = Json((await RunSicAsync(environment, null, "wait")).Output);
            Check(Str(given, "status") == WaitAnswer.Done && !given!.ContainsKey("wake_note") && await EventuallyAsync(() => child.Turns.Uncollected.Count == 0, 3000), "the result is collected, with nothing left to wait for");
            Reply("COLLECTED");
            Check((await TurnEnds())?.Count == 0, "with nothing open the turn ends with no command");

            // Another program holds the file as the wake goes: given back, and sent as soon as it is let go of.
            User("on");
            var second = child.Turns.Begin();
            command = await Standby(session);
            Runs(2);
            Reply("PARKED");
            await lead.Terminal.WriteAsync("STATUS:state=idle\r");
            var charges = leadTeam.WakeLedger.Charges.Count;
            // What the turn changes is said before that.
            Check(await EventuallyAsync(() => StandbySheet.Read(sheet)?.Work == StandbyWork.Working, 5000), "the file says one is at work");
            using (new FileStream(sheet, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                End(second, "Built again.");
                Check(await SmokeWait.StaysPendingAsync(command, TimeSpan.FromMilliseconds(9000)) && leadTeam.WakeLedger.Charges.Count == charges && leadTeam.Wake.InFlight is null, "with the file held nothing is sent or charged");
            }
            Check(await EventuallyAsync(() => command.IsCompleted, 8000) && leadTeam.WakeLedger.Charges.Count == charges + 1, "let go of, it is sent");
            Ended(2, (await command).Output);
            Check(await EventuallyAsync(() => Wakes(WakeDetail.Sent) == 2, 5000), "and taken");
            Reply("WOKEN");

            // The pane goes on to another conversation: the next answer finds that out by itself, and the old command ends. What is at work is of the first, so nothing is asked of this one.
            command = await Standby(session);
            User("go", other);
            Calls("ls", other);
            var third = child.Turns.Begin();
            In(other);
            asked = await Ls();
            // The sub-agent belongs to the conversation of before: nothing of it is open here, so nothing has to wait.
            Check(asked is not null && !asked.ContainsKey("wake_note") && Str(asked["children"]?[0] as JsonObject, "auto_wake") == TeamWake.StartedElsewhere
                && StandbySheet.Read(sheet) is { Work: StandbyWork.Elsewhere } said && said.Owner == other, "in another conversation ls says whose the sub-agent is, and asks for no command");
            Check(await EventuallyAsync(() => command.IsCompleted, 5000) && (await command).Output.Trim() == new StandbyEnded(StandbyEnd.Replaced).Words, "the command of the one before ends");
            // And back, which it has not said yet as the lead starts it again.
            In(session);
            command = await Standby(session);
            // agy records the start of every command it puts in the background, ahead of its end: without it, what ends here would be another command that quotes a wake.
            Runs(3);
            Reply("PARKED");
            await Ls();
            Check(await SmokeWait.StaysPendingAsync(command, TimeSpan.FromMilliseconds(2000)) && StandbySheet.Read(sheet)?.Work == StandbyWork.Ready, "back in the first its command waits, and the result not collected there is ready again");

            // After Esc agy keeps a wake back: nothing goes, and the note asks for a message.
            User("more");
            Reply("half", "CANCELED");
            End(third, "Built once more.");
            Check(await EventuallyAsync(() => leadTeam.CarrierHold is { Reason: WakeReason.Stopped, Caution: false }, 15000) && await SmokeWait.StaysPendingAsync(command, TimeSpan.FromMilliseconds(5000)) && leadTeam.Wake.InFlight is null, "after Esc nothing goes");
            // Stopped before it wrote anything, its transcript has nothing of it: the Esc in its pane and its own report tell.
            User("and more");
            await lead.Terminal.WriteAsync("STATUS:state=working\r");
            Check(await EventuallyAsync(() => lead.Presence.Reported == Sic.Core.Agents.ProgramState.Working && leadTeam.CarrierHold?.Reason == WakeReason.Working, 15000), "it works again");
            lead.UserInput.Record(new("\u001b", FromUser: true));
            await lead.Terminal.WriteAsync("STATUS:state=idle\r");
            Check(await EventuallyAsync(() => leadTeam.CarrierHold is { Reason: WakeReason.Stopped, Caution: false }, 15000) && leadTeam.Stop.StoppedAt is not null && !command.IsCompleted, "an Esc agy wrote nothing of is a stop");
            Check(StandbySheet.Read(sheet)?.Stops is [var told] && told.Conversation == session, "the hook at a turn's end is told of it");
            // Its own message ends that.
            User("go on");
            Reply("PARKED");
            QueueWakeScan(leadId);
            Check(await EventuallyAsync(() => command.IsCompleted, 20000) && (await command).Output.StartsWith(WakeMessage.Ready, StringComparison.Ordinal), "the user's message ends the stop");
            Check(StandbySheet.Read(sheet) is { Stops.Count: 0 }, "for the hook too");
            // The one Esc above, and no more.
            Check(lead.UserInput.Count == leadTeam.InputAtLaunch + 1 && !(await lead.Terminal.ReadScreenAsync()).Contains("SicTerm host", StringComparison.Ordinal), "nothing is typed");
            Ended(3, (await command).Output);
            Check(await EventuallyAsync(() => Wakes(WakeDetail.Sent) == 3, 5000), "the third is taken");

            // Asked to exit, its command goes on, as its end would begin a turn; the launch ends, and the command with it.
            command = await Standby(session);
            RetireWake(lead);
            Check(await SmokeWait.StaysPendingAsync(command, TimeSpan.FromMilliseconds(1500)), "asked to exit, its command goes on");
            leadTeam.Carrier!.End();
            Check(await EventuallyAsync(() => command.IsCompleted, 5000) && (await command).Output.Trim() == new StandbyEnded(StandbyEnd.Closed).Words, "the command ends with the launch");
            await CheckLaunchThatEndsAsync(data, Check);
            Diagnostics.Log("smoke: Antigravity auto-wake: " + string.Join("; ", steps));
            return true;
        }
        finally
        {
            if (leadId is not null) _paneTeams.GetValueOrDefault(leadId)?.Carrier?.End();
            if (host is not null && _open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            if (leadId is not null) { _paneTeams.Remove(leadId); _comms.Forget(leadId); }
            if (childId is not null) _paneTeams.Remove(childId);
            (_preferences.TeamAutoWake, _preferences.TeamBudgets, _preferences.TeamCommsOpen) = (autoWake, budgets, commsOpen);
            RenderComms();
            try
            {
                foreach (var conversation in new[] { session, other }) File.Delete(ClaudeStatusLine.ContextFile(_options.DataDirectory, conversation)!);
                if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
            }
            catch (IOException) { }
        }
    }
}
