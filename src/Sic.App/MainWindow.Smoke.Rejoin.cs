using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

internal sealed partial class MainWindow
{
    /// <summary>The rejoin section: a team after a restart, one whose lead's conversation was not known at first, and the tasks of a lead that moved.</summary>
    private async Task CheckRejoinAsync(string data)
    {
        await CheckTeamRejoinAsync(data);
        await CheckOwnerAfterARestartAsync(data);
        await CheckTasksOfAMovedLeadAsync(data);
    }

    /// <summary>
    /// A Codex lead with tasks and no sub-agent goes on to another conversation in its pane, as with /new, which only the history it leaves tells: the
    /// next call finds it, a spawn for a task of the one before is refused, ls has none of them, and the first task noted there has an id of its own.
    /// </summary>
    private async Task CheckTasksOfAMovedLeadAsync(string data)
    {
        var home = Path.Combine(data, "team-smoke-moved-home");
        var (leadId, mark, shown) = (Guid.NewGuid().ToString("N"), TeamSkill.NewMark(), SelectedHost);
        var sessions = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        // The user submits a line, and Codex begins the conversation with it.
        void Begins(string session)
        {
            var at = DateTimeOffset.UtcNow;
            _submittedAt[leadId] = (at, null);
            var day = Path.Combine(home, "sessions", at.LocalDateTime.ToString("yyyy"), at.LocalDateTime.ToString("MM"), at.LocalDateTime.ToString("dd"));
            Directory.CreateDirectory(day);
            var written = at.UtcDateTime.ToString("o");
            File.WriteAllLines(Path.Combine(day, "rollout-" + at.LocalDateTime.ToString("yyyy-MM-ddTHH-mm-ss") + "-" + session + ".jsonl"),
            [
                new JsonObject { ["timestamp"] = written, ["type"] = "session_meta", ["payload"] = new JsonObject { ["id"] = session, ["cwd"] = data, ["timestamp"] = written } }.ToJsonString(),
                new JsonObject { ["timestamp"] = written, ["type"] = "world_state", ["payload"] = new JsonObject { ["state"] = new JsonObject { ["tools"] = new JsonObject { ["mcp__sicterm"] = TeamSkill.Marked("Smoke", mark) } } } }.ToJsonString()
            ]);
        }
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Moved lead", [new(leadId, "shell", "Moved lead", data, home, sessions[0])]), select: true);
        var lead = host.Panes[0];
        void Must(bool holds, string what) { if (!holds) throw new InvalidOperationException("Tasks of a lead that moved: " + what + " List: " + lead.Descriptor.Tasks); }
        try
        {
            var team = _paneTeams[leadId] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "codex", Equipped = true, LeadMark = mark, LaunchedAt = DateTimeOffset.UtcNow, Conversation = new(sessions[0]), DirectOn = true };
            var environment = TeamEnvironment(leadId, team.Token);
            await StartTerminalAsync(lead, CreateShellRequest(SmokeShellArguments, data), SmokeStart);
            Begins(sessions[0]);
            var noted = await RunSicAsync(environment, null, "tasks", "--set", """[{"title":"Moved one"}]""");
            Must(noted.Exit == 0 && TasksOf(leadId) is { Tasks: [{ Id: "t1" }] } one && one.Session == sessions[0], "the first: " + noted.Output + noted.Error);
            Begins(sessions[1]);
            var spawn = await RunSicAsync(environment, null, "spawn", "--profile", "claude-ask", "--role", "Smoke", "--task", "Nothing: this spawn is refused.", "--task-id", "t1");
            Must(spawn.Exit == 1 && (spawn.Output + spawn.Error).Contains("There is no task t1 on the list.", StringComparison.Ordinal), "a spawn for a task of the conversation before: " + spawn.Output + spawn.Error);
            noted = await RunSicAsync(environment, null, "tasks", "--set", """[{"title":"Moved two"}]""");
            Must(noted.Exit == 0 && TasksOf(leadId) is { Tasks: [{ Id: "t2" }] } two && two.Session == sessions[1], "the second: " + noted.Output + noted.Error);
            Begins(sessions[2]);
            var listed = Json((await RunSicAsync(environment, null, "ls")).Output);
            Must(listed is not null && listed.ContainsKey("tasks") && listed["tasks"] is null, "ls has the tasks of the conversation before: " + listed?["tasks"]?.ToJsonString());
            Begins(sessions[3]);
            noted = await RunSicAsync(environment, null, "tasks", "--set", """[{"title":"Moved three"}]""");
            Must(noted.Exit == 0 && TasksOf(leadId) is { Tasks: [{ Id: "t3" }] } three && three.Session == sessions[3], "the first task of a conversation is noted in the one before: " + noted.Output + noted.Error);
        }
        finally
        {
            if (lead.IsRunning) await lead.Terminal!.StopAsync();
            await ClosePaneAsync(host, lead, decided: true);
            if (shown is not null) ShowHost(shown);
        }
    }

    /// <summary>
    /// A lead and its two sub-agents as they come back after a restart (MainWindow.TeamRejoin.cs): shells and a stand-in under the records and with
    /// the transcripts they would have. The lead alone directs nobody and is told who is not joined and why; a sub-agent alone says that its lead has not been
    /// resumed. Resumed in either order each is joined, with what was open interrupted, what was answered there to be collected and Direct off;
    /// the one the user worked with is theirs, and is not read before it is handed back. A send goes on from there. When the lead goes on to another
    /// conversation both are apart before their records could name it, and are joined again once it is back. One that ends and is resumed in its pane is
    /// joined again, and so is one whose pane was closed, by the user or by its lead, and is opened from Sessions, what was open interrupted; with
    /// the lead in another conversation it is an ordinary one. One left for a new session in its pane has its limits as well, and so has one closed before
    /// its conversation was known, or nothing is started. A wait ends with the join, and a lead that does not say where it is has nobody once it is used.
    /// </summary>
    private async Task CheckTeamRejoinAsync(string data)
    {
        const string agentId = "rejoin-fixture";
        var home = Path.Combine(data, "team-smoke-rejoin-home");
        var standIn = Path.Combine(data, "team-smoke-rejoin.cmd");
        // It reads lines for as long as it runs, as an agent at rest would.
        File.WriteAllText(standIn, "@echo off\r\necho FOLLOWER-END\r\n:more\r\nset /p line=\r\ngoto more\r\n");
        Directory.CreateDirectory(home);
        var agent = new AgentDefinition(agentId, "Rejoin fixture", standIn, [], home, Tool: "grok");
        var profile = new TeamProfile(agentId, "Rejoin fixture", agentId, ["--permission-mode", "default"], "Default", true);
        var (agents, profiles) = (_preferences.Agents, _preferences.TeamProfiles);
        var (leadRules, childRules) = (_preferences.TeamLeadCustomRules, _preferences.TeamChildCustomRules);
        var (leadSession, elsewhere) = (Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        var leadConversation = new SavedConversation("claude", leadSession, data);
        var leadId = Guid.NewGuid().ToString("N");
        // One opened from Sessions is gone to; the checks after this one go on in the tab shown before.
        var shown = SelectedHost;
        var hosts = new List<TabHost>();
        var fixtures = new List<GrokSessionFixture>();
        string[] contexts = [ClaudeStatusLine.ContextFile(_options.DataDirectory, leadSession)!, ClaudeStatusLine.ContextFile(_options.DataDirectory, elsewhere)!];
        // The lead's status line speaks.
        void Says(string session) => File.WriteAllText(contexts[session == leadSession ? 0 : 1], ContextWindow.Serialize(new ContextReading(session, null, null, null, null, DateTimeOffset.UtcNow, leadId, 1)));
        void Must(bool holds, string what)
        {
            if (!holds) throw new InvalidOperationException("Joining a team again: " + what + " Lead's lines: " + string.Join(" | ", _comms.Of(leadId).Select(entry => entry.Kind + " " + entry.Text))
                + "; reasons: " + string.Join(" | ", _notJoined.Values.Select(item => item.Reason)));
        }
        try
        {
            _preferences.Agents = [.. agents, agent];
            _preferences.TeamProfiles = [.. profiles ?? [], profile];
            Directory.CreateDirectory(ClaudeStatusLine.ContextFolder(_options.DataDirectory));

            string Asked(string marker) => "[From Claude Code (lead) -> Fixture] Smoke - full brief at " + Path.Combine(data, "fixture-" + marker + ".md") + "; read it and follow its instructions.";
            (SessionPane Pane, GrokSessionFixture Transcript, GrokFixtureTurn[] Turns) Child(string role, params GrokFixtureTurn[] later)
            {
                var (first, second, session, at) = (TeamIds.NewNonce(), TeamIds.NewNonce(), CanonicalGuid.New(), DateTimeOffset.UtcNow.AddMinutes(-5));
                var saved = new SavedPane(Guid.NewGuid().ToString("N"), agentId, role, data, home, session);
                var record = SavedTeam.AtStart(saved, leadId, leadConversation, agent, profile, SpawnEffort.Resolve(agent, profile, null), data, first, at, TaskFiles.NewChildFolder(AgentAdapters.Of("grok"), _options.DataDirectory, Path.GetTempPath()));
                // Two requests: one answered and not collected, one open as SicTerm closed.
                record = record with { LastTurn = 2, Turns = [new(1, TurnStatus.Done, first, at, EndedAt: at.AddMinutes(1)), new(2, TurnStatus.Working, second, at.AddMinutes(2), Baseline: 1)] };
                GrokFixtureTurn[] turns = [new(Asked(first), role + " smoke reply one."), new(Asked(second), null, null), .. later];
                var transcript = GrokSessionFixture.Create(home, session, turns);
                fixtures.Add(transcript);
                var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), role, [saved with { Team = record }]), select: false);
                hosts.Add(host);
                return (host.Panes[0], transcript, turns);
            }
            var leadHost = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Rejoin lead", [new(leadId, "shell", "Rejoin lead", data, data, leadSession)]), select: true);
            hosts.Add(leadHost);
            var lead = leadHost.Panes[0];
            var (one, oneTranscript, oneTurns) = Child("RejoinOne");
            // The user went on with this one by themselves.
            var (two, _, _) = Child("RejoinTwo", new GrokFixtureTurn("And what is left to do?", "A word for the user alone."));
            var (oneId, twoId) = (one.Descriptor.Id, two.Descriptor.Id);
            var environment = new Dictionary<string, string?>();
            // As the start of a Claude Code lead does (LeadArguments): a team new with the start, Direct off.
            async Task ResumeLeadAsync(bool tells = true)
            {
                var team = _paneTeams[leadId] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude", Equipped = true, StatusLineAtLaunch = tells, InputAtLaunch = lead.UserInput.Count, LaunchedAt = DateTimeOffset.UtcNow, Conversation = new(leadSession) };
                environment = TeamEnvironment(leadId, team.Token);
                await StartTerminalAsync(lead, CreateShellRequest(SmokeShellArguments, data), SmokeStart);
                ShowTeamBadges(lead);
            }
            Task<bool> ResumeChildAsync(SessionPane pane) => ResumePaneAsync(pane, new("the verification's resume of a sub-agent", DateTimeOffset.UtcNow));
            async Task<JsonObject> Ls() => Json((await RunSicAsync(environment, null, "ls")).Output) ?? throw new InvalidOperationException("ls did not answer.");
            JsonObject? In(JsonObject answer, string list, string id) => answer[list]?.AsArray().OfType<JsonObject>().SingleOrDefault(item => Str(item, "pane") == TeamIds.Pane(id));
            async Task<(string? Refused, string Text)> Refused(params string[] arguments) { var run = await RunSicAsync(environment, null, arguments); return (Str(Json(run.Output), "refused"), run.Output + run.Error); }
            bool Joined(string id) => _paneTeams.GetValueOrDefault(id) is { LeadId: { } its } && its == leadId;
            async Task NoteAsync(string updates) { var run = await RunSicAsync(environment, null, "tasks", "--set", updates); Must(run.Exit == 0, "the lead's tasks: " + run.Output + run.Error); }
            int Lines(CommsKind kind, string id) => _comms.Of(leadId).Count(entry => entry.Kind == kind && entry.ChildId == id);

            // The lead alone.
            await ResumeLeadAsync();
            Says(leadSession);
            lead.ClickDirect();
            var alone = await Ls();
            Must(alone["children"] is JsonArray { Count: 0 } && Str(In(alone, "not_joined", oneId), "reason") == "it has not been resumed" && In(alone, "not_joined", twoId) is not null, "a lead alone was not told of its sub-agents: " + alone);
            var refusal = await Refused("send", TeamIds.Pane(oneId), "Carry on.");
            Must(refusal.Refused == TeamRefusal.NotJoined && refusal.Text.Contains("it has not been resumed", StringComparison.Ordinal), "a send to one that is not joined was not refused with the reason: " + refusal.Text);
            await lead.Terminal!.StopAsync();
            Must(await EventuallyAsync(() => !lead.IsRunning), "the lead did not stop.");

            // The sub-agent first, alone, and then its lead, which says which conversation it is in only later.
            Must(await ResumeChildAsync(one), "the first sub-agent was not resumed.");
            Must(await EventuallyAsync(() => one.NotJoinedShown == TeamRejoin.Tip("its lead has not been resumed")) && !Joined(oneId), "a sub-agent alone does not say why: " + one.NotJoinedShown);
            Must(TeamNote(one) == one.NotJoinedShown && RowItems(one, null, null).Contains(TeamRejoin.NotJoined) == InterfaceDensity.TwoLines(_preferences.InterfaceDensity), "its row does not say it: " + string.Join(" · ", RowItems(one, null, null)));
            await ResumeLeadAsync();
            Must(await EventuallyAsync(() => one.NotJoinedShown == TeamRejoin.Tip("which conversation its lead is in is not known yet")) && !Joined(oneId), "a lead that has not said where it is was taken: " + one.NotJoinedShown);
            Says(leadSession);
            Must(await EventuallyAsync(() => Joined(oneId), 12000), "the lead resumed second got no sub-agent.");
            Must(_paneTeams[leadId] is { DirectOn: false } && lead.TeamShown is { DirectOn: false } && one.NotJoinedShown is null && one.SpineShown.Spine == SpineState.Follower && one.TeamShown.Role.Length + one.TeamRoleGiven.Length > 0,
                $"what the headers show: {lead.TeamShown} {one.TeamShown} {one.SpineShown.Spine}");
            Must((await Refused("wait", TeamIds.Pane(oneId), "turn_1", "--timeout", "1")).Refused == TeamRefusal.DirectOff, "Direct was not off.");
            Must(Lines(CommsKind.Joined, oneId) == 1 && _comms.Of(leadId).Count == 1 && _comms.Of(leadId)[0].Text == "RejoinOne was joined to its lead again. Its reply to turn_1 is ready. turn_2 was interrupted when SicTerm closed. Direct is off.", "Team Comms.");

            // The second after its lead.
            Must(await ResumeChildAsync(two), "the second sub-agent was not resumed.");
            Must(await EventuallyAsync(() => Joined(twoId), 12000), "the sub-agent resumed second was not joined.");
            Must(_paneTeams[twoId].Turns is { Control: ChildControl.User, ReadHeld: true } && _comms.Of(leadId)[^1].Text == "RejoinTwo was joined to its lead again, under the user's control. Direct is off.", "one the user worked with is not theirs.");
            lead.ClickDirect();
            var both = await Ls();
            Must(In(both, "children", oneId)?["pending_turns"] is JsonArray { Count: 2 } && Str(In(both, "children", twoId), "control") == "user" && !both.ContainsKey("not_joined"), "ls: " + both);
            var held = await Refused("read", TeamIds.Pane(twoId));
            Must(held.Refused == TeamRefusal.TakenOver && !held.Text.Contains("for the user alone", StringComparison.Ordinal), "what the user did alone was read: " + held.Text);
            two.ClickTeamControl();
            Must(await EventuallyAsync(() => _paneTeams[twoId].Turns!.Control == ChildControl.Lead), "it was not handed back.");
            Must((await RunSicAsync(environment, null, "read", TeamIds.Pane(twoId))).Exit == 0, "it was not read once handed back.");

            // What was left is collected, and a send goes on. An answer whose receipt never comes back keeps its result from other waits for a while and leaves it where it was, and a wait on both then takes the one that ended first alone.
            string Left(string id) => string.Join(" ", _paneTeams[id].Turns!.PendingTurns.Select(turn => turn.Turn.Id));
            var leftOfTwo = Left(twoId);
            var unread = await TeamCallAsync(leadId, TeamProtocol.Wait, new JsonObject { ["pane"] = TeamIds.Pane(oneId), ["turn"] = "turn_1", ["timeout_sec"] = 2, [WaitReceipt.Field] = true }, CancellationToken.None) as JsonObject;
            Must(Str(unread, "status") == WaitAnswer.Done && WaitReceipt.Take(unread) is not null && Left(oneId) == "turn_1 turn_2"
                && _wakeWaits.Contains(new WakeKey(oneId, _paneTeams[oneId].Generation, "turn_1")), "an answer that was not written out took its result: " + Left(oneId) + " " + unread);
            Must(_paneTeams[oneId].Turns!.Reserved("turn_1") && await EventuallyAsync(() => !_paneTeams[oneId].Turns!.Reserved("turn_1"), (int)WaitReceipts.Hold.TotalMilliseconds + 5000), "a result whose receipt did not come back was not kept from other waits, or for good.");
            var answered = Json((await RunSicAsync(environment, null, "wait", TeamIds.Pane(oneId), TeamIds.Pane(twoId), "--timeout", "2")).Output);
            Must(Str(answered, "pane") == TeamIds.Pane(oneId) && Str(answered, "turn") == "turn_1" && !answered!.ContainsKey(WaitReceipt.Field) && Left(oneId) == "turn_2" && Left(twoId) == leftOfTwo, $"a wait on both: {answered} left {Left(oneId)} and {Left(twoId)}");
            var cut = Json((await RunSicAsync(environment, null, "wait", TeamIds.Pane(oneId), "turn_2", "--timeout", "2")).Output);
            Must(Str(answered, "status") == WaitAnswer.Done && Str(answered, "reply") == "RejoinOne smoke reply one." && Str(cut, "status") == WaitAnswer.Interrupted && Str(cut, "kind") == WaitAnswer.SicTermRestarted, $"what was left: {answered} {cut}");
            // It is for a task, and carries the user's instructions, since its record is of a SicTerm that kept none of what it was given.
            await NoteAsync("""[{"title":"Rejoin ready"},{"title":"Rejoin sent"}]""");
            _preferences.TeamChildCustomRules = "Smoke: cite lines.";
            var sent = await RunSicAsync(environment, null, "send", TeamIds.Pane(oneId), "Carry on.", "--task-id", "t2");
            Must(sent.Exit == 0 && Str(Json(sent.Output), "turn") == "turn_3" && _paneTeams[oneId].Turns!.Current is { Expect: not null }, "a send: " + sent.Output + sent.Error);
            Must(TasksOf(leadId).Find("t2") is { State: LeadTaskState.Running, Role: "RejoinOne" } sentFor && sentFor.Pane == oneId, "a send for a task did not put the sub-agent on it: " + lead.Descriptor.Tasks);
            var sentAnswer = Json(sent.Output)!;
            Must(Str(sentAnswer, "next")!.Contains(" has ready: t1. ", StringComparison.Ordinal) && !Str(sentAnswer, "next")!.Contains("Rejoin ready", StringComparison.Ordinal) && !sentAnswer.ContainsKey("rules_note")
                && sentAnswer["ready_tasks"]?.ToJsonString() == new JsonObject { ["note"] = LeadTaskList.Note, ["tasks"] = new JsonArray(new JsonObject { ["id"] = "t1", ["title"] = "Rejoin ready" }) }.ToJsonString(), "what a send answers of the ready tasks: " + sentAnswer);
            var marked = _paneTeams[oneId].Turns!.Current!.Expect!.Marker;
            string Written(string marker) => File.ReadAllText(Directory.GetFiles(_paneTeams[oneId].BriefFolder!, "*" + marker + ".md").Single());
            Must(Written(marked).EndsWith("\n\nCarry on.\n\n" + RulesDelivery.AfterMessage("Smoke: cite lines.", RulesDue.NotGiven) + "\n", StringComparison.Ordinal), "the follow-up as it was written: " + Written(marked));
            Must(one.Descriptor.Rules?.Version == RulesDelivery.VersionOf("Smoke: cite lines."), "what the sub-agent was given is not kept: " + one.Descriptor.Rules);
            // The rules change while the lead waits: that answer tells it, until it called ls.
            var ruled = _paneTeams[oneId];
            var thirdWait = RunSicWithinAsync(TimeSpan.FromSeconds(20), environment, null, "wait", TeamIds.Pane(oneId), "turn_3", "--timeout", "12");
            Must(await EventuallyAsync(() => ruled.Waiters > 0), "the wait for the next reply did not begin.");
            _preferences.TeamLeadCustomRules = "Smoke: changed during a wait.";
            oneTranscript.Publish([.. oneTurns, new(Asked(marked), "RejoinOne smoke reply three.")]);
            var third = Json((await thirdWait).Output);
            Must(Str(third, "status") == WaitAnswer.Done && Str(third, "reply") == "RejoinOne smoke reply three.", "the next reply: " + third);
            Must(Str(third, "rules_note") == RulesDelivery.LeadNote(RulesDue.Changed), "a wait's answer does not tell of rules that changed during it: " + third);
            await Ls();
            var told = Json((await RunSicAsync(environment, null, "wait", TeamIds.Pane(oneId), "turn_3", "--timeout", "2")).Output);
            Must(Str(told, "status") == WaitAnswer.Done && !told!.ContainsKey("rules_note"), "after ls a wait still tells of the rules: " + told);
            _preferences.TeamLeadCustomRules = leadRules;
            await Ls();
            Must(!_comms.Of(leadId).Any(entry => entry.Kind == CommsKind.Wake) && _comms.Of(leadId).Count(entry => entry.Kind == CommsKind.Reply && entry.ChildId == oneId) == 1, "old results were told again.");

            // The user entered a line in one, and nothing says yet whether it is in the same conversation.
            _submittedAt[oneId] = (DateTimeOffset.UtcNow, null);
            refusal = await Refused("send", TeamIds.Pane(oneId), "Carry on.");
            Must(refusal.Refused == TeamRefusal.Unavailable && _paneTeams[oneId].Turns!.LastTurn == 3, "a send to one that may be in another conversation: " + refusal.Text);
            _submittedAt.Remove(oneId);

            // The lead goes on to another conversation, as with /clear, and comes back.
            Must(TasksOf(leadId) is { Tasks.Count: 2 } its3 && its3.Session == leadSession, "the lead's tasks are not of its conversation: " + lead.Descriptor.Tasks);
            FollowSession(lead, elsewhere);
            Must(lead.Descriptor.Tasks is { Tasks.Count: 0, LastId: 2 }, "the lead's tasks went with it to another conversation: " + lead.Descriptor.Tasks);
            await EventuallyAsync(() => !Joined(oneId) && !Joined(twoId));
            Must(!Joined(oneId) && !Joined(twoId) && one.Descriptor.Team!.Lead.SessionId == leadSession && two.Descriptor.Team!.Lead.SessionId == leadSession, "a lead in another conversation kept its sub-agents, or their records.");
            // Its status line's last word is still of the first: the two do not agree, so they are not joined by it.
            Must(await EventuallyAsync(() => one.NotJoinedShown == TeamRejoin.Tip("which conversation its lead is in is not known yet")) && !Joined(oneId), "an old word of the lead's was taken: " + one.NotJoinedShown);
            Says(elsewhere);
            Must(await EventuallyAsync(() => one.NotJoinedShown == TeamRejoin.Tip("its lead is in another conversation"), 12000) && Lines(CommsKind.NotJoined, oneId) == 1, "it does not say so: " + one.NotJoinedShown);
            refusal = await Refused("read", TeamIds.Pane(oneId));
            Must(refusal.Refused == TeamRefusal.OtherConversation && refusal.Text.Contains("in another conversation", StringComparison.Ordinal), "a read from another conversation: " + refusal.Text);
            // Something typed meanwhile and not sent.
            one.UserInput.Record(new("d", FromUser: true));
            FollowSession(lead, leadSession);
            Says(leadSession);
            Must(await EventuallyAsync(() => Joined(oneId) && Joined(twoId), 12000), "back in its conversation, the lead did not get them again.");
            Must(_paneTeams[oneId].Turns is { LastTurn: 3, Control: ChildControl.User, ReadHeld: true } && Lines(CommsKind.NotJoined, oneId) == 1, "the turns after it, or a draft that was typed is not the user's.");

            // Another pane has the lead's conversation too, and is closed again.
            var second = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Rejoin second", [new(Guid.NewGuid().ToString("N"), "claude", "Rejoin second", data, data, leadSession)]), select: false);
            hosts.Add(second);
            refusal = await Refused("read", TeamIds.Pane(oneId));
            Must(refusal.Refused == TeamRefusal.NotJoined && refusal.Text.Contains("is open in another pane too", StringComparison.Ordinal), "with two possible leads: " + refusal.Text);
            Must(await EventuallyAsync(() => !Joined(twoId) && two.NotJoinedShown == TeamRejoin.Tip(TeamRejoin.TwoLeads)), "the other sub-agent kept one of two leads: " + two.NotJoinedShown);
            await ClosePaneAsync(second, second.Panes[0], decided: true);
            hosts.Remove(second);
            Must(await EventuallyAsync(() => Joined(oneId) && Joined(twoId), 12000), "with one lead again they were not joined.");

            // It ends in the middle of a request, and is resumed in its pane.
            List<GrokFixtureTurn> asked = [.. oneTurns, new(Asked(_paneTeams[oneId].Turns!.Current!.Expect!.Marker), "RejoinOne smoke reply three.")];
            async Task AskAsync(SessionPane pane, string turn)
            {
                var id = pane.Descriptor.Id;
                var run = await RunSicAsync(environment, null, "send", TeamIds.Pane(id), "Carry on.");
                Must(run.Exit == 0 && Str(Json(run.Output), "turn") == turn, "a send to one that is back: " + run.Output + run.Error);
                asked.Add(new(Asked(_paneTeams[id].Turns!.Current!.Expect!.Marker), null, null));
                oneTranscript.Publish([.. asked]);
                await pane.Terminal!.StopAsync();
                Must(await EventuallyAsync(() => !pane.IsRunning && _paneTeams[id].Turns!.State == ChildState.Exited), "a sub-agent did not stop.");
            }
            async Task BackAsync(SessionPane pane, string turn)
            {
                var id = pane.Descriptor.Id;
                Must(await EventuallyAsync(() => Joined(id) && _paneTeams[id].Turns!.State != ChildState.Exited, 12000), "one that was resumed was not joined: " + pane.NotJoinedShown);
                Must(_comms.Of(leadId)[^1].Text == "RejoinOne was joined to its lead again. " + turn + " was interrupted when its process ended." && _paneTeams[leadId].DirectOn, "Team Comms once it is back.");
                var was = Json((await RunSicAsync(environment, null, "wait", TeamIds.Pane(id), turn, "--timeout", "2")).Output);
                Must(Str(was, "status") == WaitAnswer.Interrupted && Str(was, "kind") == WaitAnswer.SessionEnded, "the turn that was open: " + was);
            }
            one.ClickTeamControl();
            Must(await EventuallyAsync(() => _paneTeams[oneId].Turns!.Control == ChildControl.Lead), "the first was not handed back.");
            await AskAsync(one, "turn_4");
            Must(await ResumeChildAsync(one), "one that had ended was not resumed.");
            await BackAsync(one, "turn_4");

            // Its pane is closed, by the user and then by its lead, and its conversation opened from Sessions.
            var limits = one.Descriptor.Team!.Start;
            var conversation = _catalog.GetHeader(Sic.Core.Appearance.TabLabels.Key(agentId, one.Descriptor.SessionId!)) ?? throw new InvalidOperationException("The sub-agent's conversation is not in Sessions.");
            async Task<SessionPane> OpenedAsync()
            {
                var pane = await OpenConversationAsync(conversation) ?? throw new InvalidOperationException("The sub-agent's conversation did not open.");
                hosts.Add(HostOf(pane)!);
                return pane;
            }
            await NoteAsync($$"""[{"title":"Rejoin moved","pane":"{{TeamIds.Pane(oneId)}}"}]""");
            await AskAsync(one, "turn_5");
            var given = one.Descriptor.Rules;
            await ClosePaneAsync(HostOf(one)!, one, decided: true);
            var three = await OpenedAsync();
            Must(three != one && three.Descriptor.Id != oneId && await ResumeChildAsync(three), "a closed one was not resumed from Sessions.");
            Must(await EventuallyAsync(() => SelectedHost == HostOf(three) && three.Terminal!.HasFocus), "one resumed alone by the user did not have the keyboard.");
            await BackAsync(three, "turn_5");
            Must(TasksOf(leadId).Tasks is [{ State: LeadTaskState.Running } moved] && moved.Pane == three.Descriptor.Id && three.Descriptor.Team!.FormerPaneId is null, "its task did not go with it to its new pane: " + lead.Descriptor.Tasks);
            Must(given is not null && three.Descriptor.Rules == given, "what it was given of the instructions was not kept: " + three.Descriptor.Rules);
            Must(three.Descriptor.Team!.Start == limits && _paneTeams[three.Descriptor.Id].Profile?.PermissionMode == profile.PermissionMode && In(await Ls(), "children", three.Descriptor.Id) is not null, "it has other limits than it was started with.");
            // Its conversation in one more pane, as from a pinned tab: not started beside it.
            var copy = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Rejoin copy", [three.Descriptor with { Id = Guid.NewGuid().ToString("N"), Team = null }]), select: false);
            hosts.Add(copy);
            string? said = null;
            Must(!await ResumePaneAsync(copy.Panes[0], SmokeStart, text => said = text) && said == "Another pane has this conversation, as a sub-agent. Nothing was started.", "a second pane with its conversation: " + said);
            await ClosePaneAsync(copy, copy.Panes[0], decided: true);
            hosts.Remove(copy);
            await AskAsync(three, "turn_6");
            var closed = await RunSicAsync(environment, null, "close", TeamIds.Pane(three.Descriptor.Id));
            Must(closed.Exit == 0 && PaneById(three.Descriptor.Id) is null, "its lead did not close it: " + closed.Output + closed.Error);

            // Its pane has the keyboard before it has its record, and Resume all starts it: a key reaches no program of its tab.
            var four = await OpenedAsync();
            Must(four.Descriptor.Team is null && SelectedHost == HostOf(four), "its conversation did not open as an ordinary placeholder.");
            four.FocusInput();
            Must(await EventuallyAsync(four.HoldsKeys), "its placeholder did not have the keyboard.");
            var moves = await KeyboardMovesAsync(four, () => StartTogetherAsync(() => ResumePaneAsync(four, SmokeStart with { Together = true })));
            Must(four.IsRunning && four.Descriptor.Team is not null, "one its lead had closed was not resumed from Sessions.");
            Must(four.KeyboardWaits && !four.Terminal!.HasFocus && !moves.Any(move => move.EndsWith("WebView2", StringComparison.Ordinal)), "Resume all gave the keyboard to one that had its record back as it started: " + string.Join(", ", moves));
            await BackAsync(four, "turn_6");

            // Its pane is given a new session of the user's own, and its conversation opened from Sessions beside that.
            await AskAsync(four, "turn_7");
            var kept = await TeamCallAsync(leadId, TeamProtocol.Wait, new JsonObject { ["pane"] = TeamIds.Pane(four.Descriptor.Id), ["turn"] = "turn_7", ["timeout_sec"] = 2, [WaitReceipt.Field] = true }, CancellationToken.None);
            await StartNewHereAsync(four);
            // The receipt of an answer comes back only now: it counts in the record that was kept.
            var late = WaitReceipt.Take(kept) is { } due ? await TeamCallAsync(leadId, TeamProtocol.WaitAck, due, CancellationToken.None) : null;
            Must(late?["collected"]?.GetValue<bool>() == true, "a receipt that came back after its sub-agent was gone: " + kept + " " + late);
            Must(four.IsRunning && four.Descriptor.Team is null && four.Descriptor.SessionId != conversation.SessionId, "a new session in its pane is not an ordinary one.");
            var six = await OpenedAsync();
            Must(six != four && await ResumeChildAsync(six) && six.Descriptor.Team?.Start == limits, "the conversation its pane left has other limits than it was started with.");
            Must(await EventuallyAsync(() => Joined(six.Descriptor.Id), 12000), "the conversation its pane left was not joined: " + six.NotJoinedShown);
            Must(Left(six.Descriptor.Id).Length == 0, "a result the lead had read is told again: " + Left(six.Descriptor.Id));

            // A wait on any of them is on one that is started meanwhile too.
            var last = await RunSicAsync(environment, null, "send", TeamIds.Pane(six.Descriptor.Id), "Carry on.");
            Must(last.Exit == 0 && Str(Json(last.Output), "turn") == "turn_8", "a send before a long wait: " + last.Output + last.Error);
            foreach (var turn in Left(twoId).Split(' ', StringSplitOptions.RemoveEmptyEntries)) await RunSicAsync(environment, null, "wait", TeamIds.Pane(twoId), turn, "--timeout", "2");
            Task<(int Exit, string Output, string Error)> WaitOnAll() => RunSicWithinAsync(TimeSpan.FromSeconds(30), environment, null, "wait", "--timeout", "25");
            var onAll = WaitOnAll();
            Must(await EventuallyAsync(() => _paneTeams[twoId].Waiters > 0), "the wait on all did not begin.");
            var extra = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Rejoin extra", [new(Guid.NewGuid().ToString("N"), "shell", "Rejoin extra", data, data)]), select: false);
            hosts.Add(extra);
            var extraId = extra.Panes[0].Descriptor.Id;
            var added = AddChild(leadId, extraId, "claude", profile, "RejoinExtra", DateTimeOffset.UtcNow);
            var addedTurn = added.Turns!.Begin();
            Must(await EventuallyAsync(() => added.Waiters > 0 && _wakeWaits.Contains(new WakeKey(extraId, added.Generation, addedTurn))), "a wait on all is not on one started meanwhile.");
            added.Turns.StopHookFired(DateTimeOffset.UtcNow);
            added.Turns.TryConfirm(addedTurn, "RejoinExtra smoke reply.");
            Must(await EventuallyAsync(() => onAll.IsCompleted, 12000), "a wait on all did not end with the result of one started meanwhile.");
            var ofExtra = Json((await onAll).Output);
            Must(Str(ofExtra, "pane") == TeamIds.Pane(extraId) && Str(ofExtra, "reply") == "RejoinExtra smoke reply." && added.Turns.PendingTurns.Count == 0, "what a wait on all gave: " + ofExtra);

            // Direct goes off during a wait on all: one that comes then is not taken in, and one taken in before is not told of. Its result stays.
            Must(await EventuallyAsync(() => _anyWaits.Count == 0), "a wait that is over is still counted.");
            onAll = WaitOnAll();
            Must(await EventuallyAsync(() => _anyWaits.Count == 1 && _paneTeams[six.Descriptor.Id].Waiters > 0), "the wait on all did not begin again.");
            lead.ClickDirect();
            added = AddChild(leadId, extraId, "claude", profile, "RejoinLate", DateTimeOffset.UtcNow);
            addedTurn = added.Turns!.Begin();
            added.Turns.StopHookFired(DateTimeOffset.UtcNow);
            added.Turns.TryConfirm(addedTurn, "RejoinLate smoke reply.");
            // By hand, so that a refusal that got out of it is seen here.
            TurnsChanged(extraId);
            Must(added.Waiters == 0 && Left(extraId) == addedTurn && !onAll.IsCompleted, "a wait took in a sub-agent while Direct was off.");
            lead.ClickDirect();
            Must(added.Waiters == 1, "Direct coming on did not have a wait take in a sub-agent it had left out.");
            // Before the wait's answer has its turn on this thread.
            lead.ClickDirect();
            Must(await EventuallyAsync(() => onAll.IsCompleted, 12000), "a wait on all went on with Direct off and a result ready.");
            var refusedLate = Json((await onAll).Output);
            Must(Str(refusedLate, "refused") == TeamRefusal.DirectOff && Left(extraId) == addedTurn, "a wait on all gave a result while Direct was off: " + refusedLate);

            // So does a wait on one turn, of a sub-agent that was never apart from its lead and of one joined again. The receipt of an answer given before counts still.
            Must(await EventuallyAsync(() => _anyWaits.Count == 0), "a wait that is over is still counted.");
            lead.ClickDirect();
            var before = await TeamCallAsync(leadId, TeamProtocol.Wait, new JsonObject { ["pane"] = TeamIds.Pane(extraId), ["turn"] = addedTurn, ["timeout_sec"] = 2, [WaitReceipt.Field] = true }, CancellationToken.None);
            var nextTurn = added.Turns.Begin();
            Must(await EventuallyAsync(() => added.Waiters == 0 && _paneTeams[six.Descriptor.Id].Waiters == 0), "a wait that is over still holds its sub-agent.");
            var onNext = RunSicWithinAsync(TimeSpan.FromSeconds(30), environment, null, "wait", TeamIds.Pane(extraId), nextTurn, "--timeout", "25");
            var onSix = RunSicWithinAsync(TimeSpan.FromSeconds(30), environment, null, "wait", TeamIds.Pane(six.Descriptor.Id), "turn_8", "--timeout", "4");
            Must(await EventuallyAsync(() => added.Waiters > 0 && _paneTeams[six.Descriptor.Id].Waiters > 0), "the waits on one turn did not begin.");
            lead.ClickDirect();
            added.Turns.StopHookFired(DateTimeOffset.UtcNow);
            added.Turns.TryConfirm(nextTurn, "RejoinLate smoke reply two.");
            Must(await EventuallyAsync(() => onNext.IsCompleted && onSix.IsCompleted, 12000), "a wait on one turn did not end.");
            var (ofNext, ofSix) = (Json((await onNext).Output), Json((await onSix).Output));
            Must(Str(ofNext, "refused") == TeamRefusal.DirectOff && Str(ofSix, "refused") == TeamRefusal.DirectOff && Left(extraId) == addedTurn + " " + nextTurn, $"waits on one turn while Direct was off: {ofNext} {ofSix} left {Left(extraId)}");
            var counted = WaitReceipt.Take(before) is { } receipt ? await TeamCallAsync(leadId, TeamProtocol.WaitAck, receipt, CancellationToken.None) : null;
            Must(counted?["collected"]?.GetValue<bool>() == true && Left(extraId) == nextTurn, "a receipt that came back with Direct off: " + before + " " + counted);
            _paneTeams.Remove(extraId);
            lead.ClickDirect();

            // The lead goes on to another conversation while it waits: the waits end, and tell nothing.
            var waited = _paneTeams[six.Descriptor.Id];
            var waiting = RunSicWithinAsync(TimeSpan.FromSeconds(30), environment, null, "wait", TeamIds.Pane(six.Descriptor.Id), "turn_8", "--timeout", "25");
            Must(await EventuallyAsync(() => _anyWaits.Count == 0), "a wait that is over is still counted.");
            onAll = WaitOnAll();
            Must(await EventuallyAsync(() => _anyWaits.Count == 1 && waited.Waiters > 1), "the waits did not begin.");
            FollowSession(lead, elsewhere);
            Must(await EventuallyAsync(() => waiting.IsCompleted, 12000), "a wait outlived the join.");
            var ended = await waiting;
            // Its lead's own word of it comes only with the next turn.
            Must(Str(Json(ended.Output), "refused") is TeamRefusal.OtherConversation or TeamRefusal.NotJoined, "a wait that outlived the join: " + ended.Output + ended.Error);
            Must(await EventuallyAsync(() => onAll.IsCompleted, 12000) && Str(Json((await onAll).Output), "refused") == TeamRefusal.OtherConversation, "a wait on all outlived the join.");

            // With its lead in another conversation it is an ordinary one.
            await six.Terminal!.StopAsync();
            Must(await EventuallyAsync(() => !six.IsRunning), "a sub-agent did not stop.");
            await ClosePaneAsync(HostOf(six)!, six, decided: true);
            // The fixture's history names no folder, which a sub-agent's record does.
            conversation = conversation with { WorkingDirectory = data };
            var five = await OpenedAsync();
            said = null;
            Must(await ResumePaneAsync(five, SmokeStart, text => said = text) && five.Descriptor.Team is null && _paneTeams.GetValueOrDefault(five.Descriptor.Id) is not { LeadId: not null } && five.NotJoinedShown is null && five.TeamRoleGiven.Length == 0, $"with the lead elsewhere its conversation is not an ordinary one: {said} {five.Descriptor.Team?.LeadPaneId} {five.TeamShown} {five.NotJoinedShown}");

            // A lead that does not say which conversation it is in: it has its sub-agent until it is used.
            FollowSession(lead, leadSession);
            await NoteAsync("""[{"title":"Rejoin kept"}]""");
            await lead.Terminal!.StopAsync();
            Must(await EventuallyAsync(() => !lead.IsRunning), "the lead did not stop.");
            await ResumeLeadAsync(tells: false);
            Must(TasksOf(leadId).Tasks is [{ Title: "Rejoin kept" }], "a resume of its conversation cost the lead its tasks: " + lead.Descriptor.Tasks);
            lead.ClickDirect();
            Must(await EventuallyAsync(() => Joined(twoId), 12000), "a lead that does not tell, and was not used, got no sub-agent: " + two.NotJoinedShown);
            lead.UserInput.Record(new("d", FromUser: true));
            refusal = await Refused("read", TeamIds.Pane(twoId));
            Must(refusal.Refused == TeamRefusal.NotJoined && refusal.Text.Contains(TeamRejoin.LeadUsed, StringComparison.Ordinal) && two.Descriptor.Team is not null, "a lead that was used and does not tell kept its sub-agent: " + refusal.Text);

            // Closed before its conversation was known: found by its first request, or nothing is started.
            var codex = new AgentDefinition("rejoin-codex", "Rejoin codex", standIn, [], Path.Combine(home, "codex"), Tool: "codex");
            var its = new TeamProfile(codex.Id, "Rejoin codex", codex.Id, ["--sandbox", "read-only"], "Read-only", true);
            _preferences.Agents = [.. _preferences.Agents, codex];
            var (marker, begun, unknown) = (TeamIds.NewNonce(), DateTimeOffset.UtcNow.AddSeconds(-5), new SavedPane(Guid.NewGuid().ToString("N"), codex.Id, "RejoinCodex", data, codex.HistoryDirectory));
            var briefs = TaskFiles.NewChildFolder(AgentAdapters.Of("codex"), _options.DataDirectory, Path.GetTempPath());
            _closedSubAgents.Keep(SavedTeam.AtStart(unknown, leadId, leadConversation, codex, its, SpawnEffort.Resolve(codex, its, null), data, marker, begun, briefs));
            var found = Guid.NewGuid().ToString("D");
            var opened = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Rejoin codex", [unknown with { Id = Guid.NewGuid().ToString("N"), SessionId = found }]), select: false);
            hosts.Add(opened);
            said = null;
            Must(!await ResumePaneAsync(opened.Panes[0], SmokeStart, text => said = text) && said?.Contains("history could not be read. Nothing was started.", StringComparison.Ordinal) == true, "one that may be a closed sub-agent's was not refused: " + said);
            var day = Path.Combine(codex.HistoryDirectory, "sessions", begun.LocalDateTime.ToString("yyyy"), begun.LocalDateTime.ToString("MM"), begun.LocalDateTime.ToString("dd"));
            Directory.CreateDirectory(day);
            File.WriteAllText(Path.Combine(day, "rollout-" + begun.LocalDateTime.ToString("yyyy-MM-ddTHH-mm-ss") + "-" + found + ".jsonl"), new JsonObject
            {
                ["timestamp"] = begun.UtcDateTime.ToString("o"), ["type"] = "event_msg",
                ["payload"] = new JsonObject { ["type"] = "user_message", ["message"] = TaskFiles.Pointer(Path.Combine(briefs, "fixture-" + marker + ".md"), "Claude Code (lead)", "RejoinCodex", "Smoke") }
            }.ToJsonString() + "\n");
            await FindSubAgentAsync(opened.Panes[0], () => { });
            GiveClosedRecord(opened.Panes[0]);
            Must(opened.Panes[0].Descriptor.Team is { } its2 && its2.Child.SessionId == found && its2.Start?.ProfileId == its.Id, "a sub-agent closed before its conversation was known has no limits.");
        }
        finally
        {
            foreach (var host in hosts.AsEnumerable().Reverse())
                foreach (var pane in host.Panes.ToArray())
                {
                    if (pane.IsRunning) await pane.Terminal!.StopAsync();
                    await ClosePaneAsync(host, pane, decided: true);
                }
            if (shown is not null) ShowHost(shown);
            foreach (var fixture in fixtures) fixture.Dispose();
            foreach (var file in contexts) File.Delete(file);
            (_preferences.Agents, _preferences.TeamProfiles) = (agents, profiles);
            (_preferences.TeamLeadCustomRules, _preferences.TeamChildCustomRules) = (leadRules, childRules);
        }
    }

    /// <summary>A carrier that names the conversation the check gives it, which may be none yet, and wakes nobody.</summary>
    private sealed class NamingCarrier : IWakeCarrier
    {
        public string? Conversation { get; set; }
        /// <summary>What a look finds, a while after it began, as in an agent's own records.</summary>
        public string? Finds { get; set; }
        /// <summary>Run once, while a look is under way: what the user enters just then.</summary>
        public Action? Meanwhile { get; set; }
        public async Task<WakeHold?> HoldsAsync(CancellationToken launch)
        {
            if (Finds is { } found)
            {
                await Task.Delay(300, launch);
                var meanwhile = Meanwhile;
                Meanwhile = null;
                meanwhile?.Invoke();
                Conversation = found;
            }
            return new(WakeReason.Working);
        }
        public Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became) => Task.FromResult<string?>(WakeReason.Working);
    }

    /// <summary>
    /// Two sub-agents started before it is certain which conversation the lead is in, and SicTerm gone without a quit. The one whose turn of the lead's still ran as that
    /// was learned has it in layout.json from then on, and is joined again after the restart; the other, after whose start the user had entered a line, has none there, is not
    /// joined, and ls and a refusal say why. Both are started as a spawn starts them, and what is started again is made from layout.json as it was before anything closed.
    /// Then what comes between a look at the lead and the act that rests on it: the lead in another conversation, another start's answer.
    /// </summary>
    private async Task CheckOwnerAfterARestartAsync(string data)
    {
        const string agentId = "owner-fixture", notKnown = "which conversation its lead was in was not known";
        var home = Path.Combine(data, "team-smoke-owner-home");
        var standIn = Path.Combine(data, "team-smoke-owner.cmd");
        File.WriteAllText(standIn, "@echo off\r\necho FOLLOWER-END\r\n:more\r\nset /p line=\r\ngoto more\r\n");
        Directory.CreateDirectory(home);
        var agent = new AgentDefinition(agentId, "Owner fixture", standIn, [], home, Tool: "grok");
        var profile = new TeamProfile(agentId, "Owner fixture", agentId, ["--permission-mode", "default"], "Default", true);
        var (agents, profiles, shown) = (_preferences.Agents, _preferences.TeamProfiles, SelectedHost);
        var (leadId, session, other, layoutFile) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), Path.Combine(_options.DataDirectory, "layout.json"));
        var context = ClaudeStatusLine.ContextFile(_options.DataDirectory, session)!;
        var environment = new Dictionary<string, string?>();
        var fixtures = new List<GrokSessionFixture>();
        var ids = new List<string> { leadId };
        var steps = new List<string>();
        void Must(bool holds, string step, object? found = null)
        {
            if (!holds) throw new InvalidOperationException($"A sub-agent's owner after a restart: not so: {step}. Found: {found}. Before it: {string.Join("; ", steps)}.");
            steps.Add(step);
        }
        SavedPane OnDisk(string id)
        {
            // As it stands, and without keeping a save from replacing it.
            using var file = new FileStream(layoutFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Workspaces.Read(System.Text.Json.JsonSerializer.Deserialize<WorkspaceLayout>(file)!).Workspaces.SelectMany(workspace => workspace.Tabs).SelectMany(tab => tab.Panes).Single(saved => saved.Id == id);
        }
        async Task StartLeadAsync(SessionPane lead, NamingCarrier carrier)
        {
            var team = _paneTeams[leadId] = new PaneTeam
            {
                Token = TeamIds.NewToken(), Tool = "claude", Equipped = true, StatusLineAtLaunch = true, InputAtLaunch = lead.UserInput.Count, LaunchedAt = DateTimeOffset.UtcNow, Conversation = new(session), Carrier = carrier
            };
            environment = TeamEnvironment(leadId, team.Token);
            await StartTerminalAsync(lead, CreateShellRequest(SmokeShellArguments, data), SmokeStart);
            File.WriteAllText(context, ContextWindow.Serialize(new ContextReading(session, null, null, null, null, DateTimeOffset.UtcNow, leadId, 1)));
            ShowTeamBadges(lead);
            lead.ClickDirect();
        }
        async Task<JsonObject> Ls() => Json((await RunSicAsync(environment, null, "ls")).Output) ?? throw new InvalidOperationException("ls did not answer.");
        JsonObject? In(JsonObject answer, string list, string id) => answer[list]?.AsArray().OfType<JsonObject>().SingleOrDefault(item => Str(item, "pane") == TeamIds.Pane(id));
        async Task CloseAllAsync()
        {
            // The sub-agents first: with their lead's pane goes what was kept of those closed.
            foreach (var pane in ids.AsEnumerable().Reverse().Select(PaneById).OfType<SessionPane>().ToArray())
            {
                if (pane.IsRunning) await pane.Terminal!.StopAsync();
                await ClosePaneAsync(HostOf(pane)!, pane, decided: true);
            }
        }
        try
        {
            _preferences.Agents = [.. agents, agent];
            _preferences.TeamProfiles = [.. profiles ?? [], profile];
            Directory.CreateDirectory(ClaudeStatusLine.ContextFolder(_options.DataDirectory));
            var lead = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Owner lead", [new(leadId, "shell", "Owner lead", data, data, session)]), select: true).Panes[0];
            var carrier = new NamingCarrier();
            await StartLeadAsync(lead, carrier);
            async Task<string> SpawnedAsync(string role)
            {
                var id = Guid.NewGuid().ToString("N");
                ids.Add(id);
                await StartChildAsync(lead, id, profile, agent, role, data, data, "Fixture task.", [], SpawnEffort.Resolve(agent, profile, null), null, "Fixture task", null, () => { }, () => { }, () => true, CancellationToken.None);
                return id;
            }
            var never = await SpawnedAsync("OwnerUnknown");
            _submittedAt[leadId] = (DateTimeOffset.UtcNow, null);
            await Task.Delay(50);
            var later = await SpawnedAsync("OwnerLater");
            Must(new[] { never, later }.All(id => _paneTeams[id].LeadConversation is null && OnDisk(id).Team is { Problem: null, LastTurn: 1, Lead.SessionId: null }), "both start with no owner, in layout.json too",
                string.Join(" | ", new[] { never, later }.Select(id => OnDisk(id).Team)));

            // The lead's own call, in the turn that started the second, is the first to find where it is.
            carrier.Conversation = session;
            var listed = await Ls();
            Must(Str(In(listed, "children", later), "auto_wake") is null && Str(In(listed, "children", never), "auto_wake") == TeamWake.StartedUnknown, "ls knows whose the second is, and not the first", listed);
            Must(await EventuallyAsync(() => OnDisk(later).Team!.Lead.SessionId == session), "the owner learned is saved in layout.json", OnDisk(later).Team);
            Must(OnDisk(never).Team!.Lead.SessionId is null && _paneTeams[never].LeadConversation is null, "the owner not known is not made up there", OnDisk(never).Team);
            // Nor as the lead is started again with SicTeams off, in another conversation.
            var leading = _paneTeams[leadId];
            _paneTeams[leadId] = new PaneTeam { Token = leading.Token, Tool = "claude", LaunchedAt = DateTimeOffset.UtcNow, Conversation = new(other) };
            NoteTeamRecords(leadId);
            _paneTeams[leadId] = leading;
            Must(PaneById(never)!.Descriptor.Team!.Lead.SessionId is null && PaneById(later)!.Descriptor.Team!.Lead.SessionId == session, "a later launch of the lead owns nothing of an earlier one", PaneById(never)!.Descriptor.Team!.Lead);

            // SicTerm is gone, and what it finds as it starts again is that file.
            SavedPane[] saved = [OnDisk(leadId), OnDisk(never), OnDisk(later)];
            await CloseAllAsync();
            _submittedAt.Remove(leadId);
            Must(ids.All(id => PaneById(id) is null && !_paneTeams.ContainsKey(id)), "nothing of them is left open");
            foreach (var child in saved[1..])
                fixtures.Add(GrokSessionFixture.Create(home, child.SessionId!, [new("[From Claude Code (lead) -> Fixture] Smoke - full brief at " + Path.Combine(data, "fixture-" + child.Team!.Turns![0].Marker + ".md") + "; read it and follow its instructions.", null, null)]));
            foreach (var pane in saved) CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), pane.Title, [pane]), select: pane.Id == leadId);
            carrier = new NamingCarrier { Conversation = session };
            await StartLeadAsync(PaneById(leadId)!, carrier);
            foreach (var id in new[] { never, later })
                Must(await ResumePaneAsync(PaneById(id)!, new("the verification's resume of a sub-agent", DateTimeOffset.UtcNow)), PaneById(id)!.Descriptor.Title + " is resumed");
            Must(await EventuallyAsync(() => _paneTeams.GetValueOrDefault(later) is { LeadId: { } its } && its == leadId, 12000), "the one whose owner was learned is joined again", PaneById(later)!.NotJoinedShown);
            Must(_paneTeams[later].LeadConversation == session && PaneById(later)!.NotJoinedShown is null, "it is of that conversation", _paneTeams[later].LeadConversation);
            Must(await EventuallyAsync(() => PaneById(never)!.NotJoinedShown == TeamRejoin.Tip(notKnown)) && !_paneTeams.ContainsKey(never), "the one whose owner stayed unknown is not joined, and its header says why", PaneById(never)!.NotJoinedShown);
            listed = await Ls();
            Must(In(listed, "children", later) is not null && In(listed, "not_joined", later) is null && In(listed, "children", never) is null && Str(In(listed, "not_joined", never), "reason") == notKnown, "ls has the one, and the reason for the other", listed);
            var sent = await RunSicAsync(environment, null, "send", TeamIds.Pane(never), "Carry on.");
            Must(Str(Json(sent.Output), "refused") == TeamRefusal.NotJoined && (sent.Output + sent.Error).Contains(notKnown, StringComparison.Ordinal), "a send to it is refused with the reason", sent.Output + sent.Error);

            var (teamNow, turns, name) = (_paneTeams[leadId], _paneTeams[later].Turns!, TeamIds.Pane(later));
            async Task<string> CalledAsync(string method, JsonObject parameters)
            {
                try { return (await TeamCallAsync(leadId, method, parameters, CancellationToken.None))?.ToJsonString() ?? "nothing"; }
                catch (TeamRefusal refusal) { return refusal.Reason; }
            }
            // Known to be in the one, until a look finds it elsewhere; none is under way still.
            async Task KnownHereAsync(string? finds)
            {
                carrier.Finds = null;
                await EventuallyAsync(() => !teamNow.WakeScanning);
                (carrier.Finds, carrier.Conversation) = (finds, session);
            }
            // The look that finds the lead in another takes a while: the call waits for it.
            await KnownHereAsync(finds: other);
            var end = await CalledAsync(TeamProtocol.EndTurn, new() { ["pane"] = name, ["turn"] = "turn_1" });
            await KnownHereAsync(finds: null);
            Must(end == TeamRefusal.OtherConversation, "a call waits until it is known where the lead is", end);

            // A wait arrives, and the look before it finds the lead in another conversation, where a result is ready. The lead went there after the call, by what was entered in its pane:
            // the one it left is told nothing of that result. With nothing entered it was there already, and the call is its own.
            foreach (var (ended, status) in turns.PendingTurns.ToArray()) if (WaitAny.Ended(status)) turns.Answer(ended.Id);
            turns.Begin(new TurnExpectation("m4n5pq"));
            var theirs = turns.Current!.Id;
            turns.End(theirs, byUser: true);
            _paneTeams[later].LeadConversation = other;
            foreach (var parameters in new JsonObject[] { new() { ["timeout_sec"] = 1 }, new() { ["pane"] = name, ["turn"] = theirs, ["timeout_sec"] = 1 } })
            {
                await KnownHereAsync(finds: other);
                carrier.Meanwhile = () => PaneById(leadId)!.UserInput.Record(new("\r", FromUser: true));
                var told = await CalledAsync(TeamProtocol.Wait, (JsonObject)parameters.DeepClone());
                Must(told == TeamRefusal.OtherConversation && turns.AwaitsCollection(theirs) && _waitCalls.Count == 0, "a wait from the one left collects nothing of the next", told);
            }
            await KnownHereAsync(finds: other);
            var answered = await CalledAsync(TeamProtocol.Wait, new() { ["timeout_sec"] = 1 });
            Must(answered.Contains(theirs, StringComparison.Ordinal) && answered.Contains(WaitAnswer.Interrupted, StringComparison.Ordinal), "a wait from the next, before SicTerm knew of it, is answered", answered);
            await KnownHereAsync(finds: null);
            _paneTeams[later].LeadConversation = session;

            // Two waits on an open turn, called in the one conversation, and the lead goes on to another: neither tells that one anything, nor keeps the result.
            foreach (var (ended, status) in turns.PendingTurns.ToArray()) if (WaitAny.Ended(status)) turns.Answer(ended.Id);
            turns.Begin(new TurnExpectation("m4n5pq"));
            var open = turns.Current!.Id;
            var waits = new[] { CalledAsync(TeamProtocol.Wait, new() { ["pane"] = name, ["turn"] = open, ["timeout_sec"] = 20 }), CalledAsync(TeamProtocol.Wait, new() { ["timeout_sec"] = 20 }) };
            Must(await EventuallyAsync(() => _waitCalls.Count == 2) && turns.Reserved(open), "both wait", string.Join(" | ", waits.Where(wait => wait.IsCompleted).Select(wait => wait.Result)));
            carrier.Conversation = other;
            QueueWakeScan(leadId);
            Must(await EventuallyAsync(() => waits.All(wait => wait.IsCompleted) && _waitCalls.Count == 0, 3000) && waits.All(wait => wait.Result == TeamRefusal.OtherConversation) && !turns.Reserved(open), "both end as the lead goes on",
                string.Join(" | ", waits.Select(wait => wait.IsCompleted ? wait.Result : "waits")));
            carrier.Conversation = session;
            turns.End(open, byUser: true);

            // Two conversations of the pane, each with a sub-agent: this one is of the one before, and the next has one of its own.
            foreach (var (ended, status) in turns.PendingTurns.ToArray()) if (WaitAny.Ended(status)) turns.Answer(ended.Id);
            var nextId = Guid.NewGuid().ToString("N");
            CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Owner next", [new(nextId, "shell", "Owner next", data, data)]), select: false);
            ids.Add(nextId);
            carrier.Conversation = other;
            var next = AddChild(leadId, nextId, "claude", profile, "OwnerNext", DateTimeOffset.UtcNow);
            var (nextTurn, nextName) = (next.Turns!.Begin(), TeamIds.Pane(nextId));

            // A wait on all from the next leaves this one out. Then nothing tells where the pane is, as after /new in Codex, and this one's result comes: it stays with the one before.
            turns.Begin(new TurnExpectation("m4n5pq"));
            var before = turns.Current!.Id;
            var onAll = CalledAsync(TeamProtocol.Wait, new() { ["timeout_sec"] = 3 });
            Must(await EventuallyAsync(() => _anyWaits is [{ Taken: [var only] }] && only.Child == next), "a wait on all is on its own conversation's alone", _anyWaits.Count);
            carrier.Conversation = null;
            turns.End(before, byUser: true);
            var none = await onAll;
            Must(!none.Contains(name, StringComparison.Ordinal) && none.Contains(nextName, StringComparison.Ordinal) && turns.AwaitsCollection(before), "nor does it take in another's once nobody knows where the pane is", none);

            // The pane is in the next, and a turn queued in the one before calls, out of view, which Codex names: it is told of its own, and of nothing of the next's.
            JsonObject Queued(JsonObject parameters)
            {
                parameters[CodexCall.Field] = new JsonObject { ["session"] = session, ["user_turn"] = false };
                return parameters;
            }
            carrier.Conversation = other;
            next.Turns.StopHookFired(DateTimeOffset.UtcNow);
            next.Turns.TryConfirm(nextTurn, "OwnerNext smoke reply.");
            var kept = new List<string>();
            foreach (var (method, parameters) in new (string, JsonObject)[]
            {
                (TeamProtocol.Wait, new() { ["pane"] = nextName, ["turn"] = nextTurn, ["timeout_sec"] = 1 }), (TeamProtocol.Wait, new() { ["panes"] = new JsonArray(nextName), ["timeout_sec"] = 1 }),
                (TeamProtocol.Read, new() { ["pane"] = nextName }), (TeamProtocol.Send, new() { ["pane"] = nextName, ["message"] = "Carry on." }), (TeamProtocol.EndTurn, new() { ["pane"] = nextName, ["turn"] = nextTurn }),
                (TeamProtocol.Tasks, new() { ["set"] = new JsonArray(new JsonObject { ["title"] = "Of the one before" }) })
            })
                kept.Add(await CalledAsync(method, Queued(parameters)));
            Must(kept.All(reply => reply == TeamRefusal.OtherConversation) && next.Turns.AwaitsCollection(nextTurn), "a queued turn's call is kept from what is the next conversation's", string.Join(" | ", kept));
            var given = await CalledAsync(TeamProtocol.Wait, Queued(new() { ["timeout_sec"] = 1 }));
            Must(given.Contains(name, StringComparison.Ordinal) && !turns.AwaitsCollection(before) && next.Turns.AwaitsCollection(nextTurn), "its wait on all gives its own result", given);
            turns.Begin(new TurnExpectation("m4n5pq"));
            var ending = await CalledAsync(TeamProtocol.EndTurn, Queued(new() { ["pane"] = name, ["turn"] = turns.Current!.Id }));
            Must(ending.Contains(WaitAnswer.EndedByLead, StringComparison.Ordinal) && carrier.Conversation == other, "it ends a turn of its own, and moves nothing", ending);

            // What the next has of the pane is its own: its tasks, though the pane is linked to the one before still, its rules, and the wake.
            SavedPane Kept() => PaneById(leadId)!.Descriptor;
            var closedId = Guid.NewGuid().ToString("N");
            CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Owner closed", [new(closedId, "shell", "Owner closed", data, data)]), select: false);
            ids.Add(closedId);
            AddChild(leadId, closedId, "claude", profile, "OwnerClosed", DateTimeOffset.UtcNow);
            var noted = await CalledAsync(TeamProtocol.Tasks, new() { ["set"] = new JsonArray(new JsonObject { ["title"] = "Of the next", ["pane"] = TeamIds.Pane(closedId) }) });
            Must(Kept().SessionId == session && Kept().Tasks is { Session: { } itsList, Tasks: [{ Title: "Of the next", State: LeadTaskState.Running }] } && itsList == other && TasksOf(leadId).Tasks.Count == 1,
                "the tasks noted are of the conversation the carrier names, not of the one linked", noted + " " + Kept().Tasks);
            listed = await Ls();
            Must(Kept().Rules?.Session == other && listed["tasks"] is JsonObject && listed["auto_wake"]?["why_not"]?.GetValue<string>() != WakeReason.Words(WakeReason.OtherConversation), "ls gives them, and the rules, to the next", listed);
            var fromBefore = Json(await CalledAsync(TeamProtocol.List, Queued(new())));
            Must(fromBefore is not null && fromBefore["tasks"] is null && fromBefore["auto_wake"]?["available"]?.GetValue<bool>() == false
                && fromBefore["auto_wake"]?["why_not"]?.GetValue<string>() == WakeReason.Words(WakeReason.OtherConversation) && Kept().Rules?.Session == other, "a queued turn's ls has none of them, and is promised no wake", fromBefore);
            // Nobody says for a while where the pane is, and it is linked to the one before: the list is the next's still, as SicTerm looks at it too.
            carrier.Conversation = null;
            SettleTasks(leadId);
            var meddled = await CalledAsync(TeamProtocol.Tasks, Queued(new() { ["set"] = new JsonArray(new JsonObject { ["title"] = "Of the one before" }) }));
            Must(meddled == TeamRefusal.OtherConversation && Kept().Tasks is { Tasks: [{ Title: "Of the next" }] }, "with the pane's place unknown a queued turn changes no list of another's", meddled + " " + Kept().Tasks);
            carrier.Conversation = other;
            var closed = await CalledAsync(TeamProtocol.Close, Queued(new() { ["pane"] = TeamIds.Pane(closedId) }));
            Must(Json(closed) is { } gone && gone["closed"]?.GetValue<bool>() == true && !gone.ContainsKey("next") && Kept().Tasks is { Tasks: [{ State: LeadTaskState.Running }] }, "its close tells nothing of the next's tasks", closed);
            carrier.Conversation = session;
            await Ls();
            Must(Kept().Tasks is { Tasks.Count: 0 } && Kept().Rules?.Session == session, "back in the one before, they are over", Kept().Tasks);

            // Another start's answer leaves this one out after its last check: no process is made.
            var consent = new TeamConsent(TeamTiers.Auto, [new SpawnChoice(profile, agent)], [agentId]);
            teamNow.Conversation.Approve(consent, session, allowRest: true);
            // Nor is any for a turn queued in a conversation the pane has left, whose approvals these are not.
            carrier.Conversation = other;
            var behind = await CalledAsync(TeamProtocol.Spawn, Queued(new() { ["profile"] = agentId, ["role"] = "Left behind", ["task"] = "Fixture task.", ["folder"] = data }));
            carrier.Conversation = session;
            Must(behind == TeamRefusal.OtherConversation, "a queued turn starts nothing by the approvals of another conversation", behind);
            // The carrier says the pane is in the next, and what the approvals go by finds the one before still, as for a Codex session picked up again: a start from the next is asked.
            carrier.Conversation = other;
            var asking = CalledAsync(TeamProtocol.Spawn, new() { ["profile"] = agentId, ["role"] = "Not approved", ["task"] = "Fixture task.", ["folder"] = data });
            await EventuallyAsync(() => _spawnQuestion is not null || asking.IsCompleted, 12000);
            var question = _spawnQuestion;
            question?.Hide();
            var unapproved = await asking;
            carrier.Conversation = session;
            Must(question is not null && unapproved == TeamRefusal.Busy && teamNow.Conversation.RestHolds(session), "a start is not covered by what was approved in another conversation", unapproved);
            // After /new nothing tells where the pane is, while a start is made ready: the sub-agent is still that of the conversation that called, here and in its record.
            _spawnCommitPause = () => { carrier.Conversation = null; return Task.CompletedTask; };
            string begun;
            try { begun = await CalledAsync(TeamProtocol.Spawn, new() { ["profile"] = agentId, ["role"] = "Owner kept", ["task"] = "Fixture task.", ["folder"] = data }); }
            finally { _spawnCommitPause = null; }
            var (keptId, keptTeam) = _paneTeams.SingleOrDefault(entry => entry.Value.Role == "Owner kept");
            if (keptId is not null) ids.Add(keptId);
            Must(keptTeam?.LeadConversation == session && PaneById(keptId!)?.Descriptor.Team?.Lead.SessionId == session, "a sub-agent is its caller's once nobody knows where the pane is", begun);
            carrier.Conversation = session;
            await PaneById(keptId!)!.Terminal!.StopAsync();
            await ClosePaneAsync(HostOf(PaneById(keptId!)!)!, PaneById(keptId!)!, decided: true);
            FirstLaunch? launch = null;
            _launchBegins = beginning => { launch = beginning; teamNow.Conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), session, allowRest: true); };
            string late;
            try { late = await CalledAsync(TeamProtocol.Spawn, new() { ["profile"] = agentId, ["role"] = "Left out", ["task"] = "Fixture task.", ["folder"] = data }); }
            finally { _launchBegins = null; }
            Must(late == TeamRefusal.SettingsChanged && launch is not null && launch.Hold(), "a start that a later answer leaves out makes no process", late + (launch is null ? ", not begun" : ""));

            // Nor does one whose switch is turned off after its last check on the window's thread: the profile named, the one named that a lower one starts for, and the one that starts in its place.
            var (agentsThen, profilesThen) = (_preferences.Agents, _preferences.TeamProfiles);
            try
            {
                _preferences.Agents = [.. agentsThen.Select(item => item.Id == "grok" ? item with { Executable = standIn, HistoryDirectory = home, Enabled = true } : item)];
                foreach (var (asked, off) in new[] { (agentId, agentId), ("grok-auto", "grok-auto"), ("grok-auto", "grok-default") })
                {
                    _preferences.TeamProfiles = [.. TeamProfiles.Defaults(), profile];
                    teamNow.Conversation.Approve(new TeamConsent(TeamTiers.Ask, SpawnChoice.ForTier(_preferences.Agents, Profiles, TeamTiers.Ask), [agentId]), session, allowRest: true);
                    launch = null;
                    var panesBefore = AllPanes.Count();
                    // On the window's thread, as a click in Settings is, while the worker waits to begin.
                    _launchBegins = beginning =>
                    {
                        launch = beginning;
                        OnUi(() => { _preferences.TeamProfiles = [.. Profiles.Select(item => item.Id == off ? item with { AllowSpawn = false } : item)]; return true; }).Wait(TimeSpan.FromSeconds(10));
                    };
                    string revoked;
                    try { revoked = await CalledAsync(TeamProtocol.Spawn, new() { ["profile"] = asked, ["role"] = "Switched off", ["task"] = "Fixture task.", ["folder"] = data }); }
                    finally { _launchBegins = null; }
                    Must(revoked == TeamRefusal.SettingsChanged && launch is not null && launch.Hold() && AllPanes.Count() == panesBefore, $"{asked} makes no process once {off} is switched off", revoked + (launch is null ? ", not begun" : ""));
                }
            }
            finally { (_preferences.Agents, _preferences.TeamProfiles) = (agentsThen, profilesThen); }

            // A Claude Code lead without SicTerm's status line, typed into since it was resumed: its hooks say where it is, from the first on.
            var hooks = new LeadWaiters(session, _ => LeadRest.Ended);
            var hooked = _paneTeams[leadId] = new PaneTeam { Token = teamNow.Token, Tool = "claude", Equipped = true, DirectOn = true, LaunchedAt = teamNow.LaunchedAt, InputAtLaunch = PaneById(leadId)!.UserInput.Count - 1, Conversation = teamNow.Conversation, Carrier = hooks };
            void Hook(LeadHook hook, string of) => hooks.Arrive(new(hook, of, null, System.Diagnostics.Stopwatch.GetTimestamp(), 1), waits: false);
            var ends = new List<string?> { JoinEnded(later, _paneTeams[later]) };
            Hook(LeadHook.Resume, session);
            ends.Add(JoinEnded(later, _paneTeams[later]));
            var there = await LeadConversationAsync(PaneById(leadId)!, hooked);
            Hook(LeadHook.Moved, other);
            ends.Add(JoinEnded(later, _paneTeams[later]));
            _paneTeams[leadId] = teamNow;
            Must(ends is [TeamRejoin.LeadUsed, null, TeamRejoin.LeadElsewhere] && there == session, "a lead's hooks keep its sub-agents joined, and end that as it moves", string.Join(" | ", ends) + " " + there);

            // Once Direct is turned off in the lead's header, its carrier says that it is in another conversation, or it is followed to another one, each after a start's last check on the window's
            // thread, no process is made either. The last ends the join of its sub-agent too, so it comes after all that rests on that.
            var approvedIn = teamNow.Conversation;
            foreach (var (what, reason, change, back) in new (string, string, Action, Action)[]
            {
                ("Direct is turned off", TeamRefusal.DirectOff, () => PaneById(leadId)!.ClickDirect(), () => { if (!teamNow.DirectOn) PaneById(leadId)!.ClickDirect(); }),
                ("the carrier names another conversation", TeamRefusal.OtherConversation, () => carrier.Conversation = other, () => carrier.Conversation = session),
                ("the lead is followed to another conversation", TeamRefusal.Unauthorized, () => teamNow.Conversation = teamNow.Conversation.Observe(other), () => teamNow.Conversation = approvedIn)
            })
            {
                _preferences.TeamProfiles = [.. TeamProfiles.Defaults(), profile];
                approvedIn.Approve(new TeamConsent(TeamTiers.Ask, SpawnChoice.ForTier(_preferences.Agents, Profiles, TeamTiers.Ask), [agentId]), session, allowRest: true);
                launch = null;
                var panesBefore = AllPanes.Count();
                _launchBegins = beginning => { launch = beginning; OnUi(() => { change(); return true; }).Wait(TimeSpan.FromSeconds(10)); };
                string ended;
                try { ended = await CalledAsync(TeamProtocol.Spawn, new() { ["profile"] = agentId, ["role"] = "Lead changed", ["task"] = "Fixture task.", ["folder"] = data }); }
                finally { _launchBegins = null; back(); }
                Must(ended == reason && launch is not null && launch.Hold() && AllPanes.Count() == panesBefore && teamNow.DirectOn && ReferenceEquals(teamNow.Conversation, approvedIn),
                    "a start makes no process once " + what, ended + (launch is null ? ", not begun" : ""));
            }

            Diagnostics.Log("smoke: a sub-agent's owner after a restart: " + string.Join("; ", steps));
        }
        finally
        {
            await CloseAllAsync();
            if (shown is not null) ShowHost(shown);
            foreach (var fixture in fixtures) fixture.Dispose();
            File.Delete(context);
            (_preferences.Agents, _preferences.TeamProfiles) = (agents, profiles);
        }
    }
}
