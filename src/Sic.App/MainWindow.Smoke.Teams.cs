using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// SicTeams in the smoke: a lead and its sub-agents as fixture PowerShell panes, made a team as a real spawn makes one
/// (<see cref="AddChild"/>), and driven over this window's own control pipe by the published <c>cli\sic.exe</c>, as a lead calls
/// it and as a Claude Code sub-agent's hooks do. No agent starts and no model is asked: each turn ends by a signal SicTerm reads,
/// written here (OSC 7501 from the fixture, a Stop or StopFailure hook through sic.exe, an OpenCode database row, a Codex
/// rollout's windows). What it opens it closes, and the settings it changes it puts back, before the rest of the smoke goes on.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The team checks' results, and how long they took with their teardown.</summary>
    private sealed record TeamSmokeResult(bool PipeAndMcp, bool PolicyRefusals, bool QuotaEndToEnd, bool LifecycleAndWorktree, bool AgyFollowerIsolation, bool GrokLeadershipRefused, bool GrokFollowerIsolation, bool GrokFollowerTurn, long Milliseconds, bool HostAutoWake = false, bool RecordKept = false)
    {
        /// <summary>Whether every one of its checks held.</summary>
        public bool Held => PipeAndMcp && PolicyRefusals && QuotaEndToEnd && LifecycleAndWorktree && AgyFollowerIsolation && GrokLeadershipRefused && GrokFollowerIsolation && GrokFollowerTurn && HostAutoWake && RecordKept;
    }

    /// <summary>Words a hook's input carries that must never reach the lead, Team Comms or a header.</summary>
    private const string TeamSmokeInjected = "INJECTED_PROSE_DO_NOT_LEAK";

    private static readonly string[] TeamSmokeTools = ["close", "end_turn", "limits", "ls", "read", "search", "send", "show", "spawn", "tasks", "wait"];
    private static readonly string[] TeamSmokeReadOnlyTools = ["limits", "ls", "wait"];

    private const string TeamSmokeMcpStart =
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}\n" +
        "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n";

    private async Task<TeamSmokeResult> RunTeamSmokeAsync(string data)
    {
        var clock = Stopwatch.StartNew();
        if (!File.Exists(CliPath)) throw new InvalidOperationException("cli\\sic.exe was not published beside the exe: " + CliPath + ".");
        if (_teamPipe is null) throw new InvalidOperationException("The window opened no control pipe for agent teams.");
        var allowTeams = _preferences.AllowAgentTeams;
        var savedProfiles = _preferences.TeamProfiles;
        var savedAgents = _preferences.Agents;
        var selected = _tabs.SelectedItem;
        // A folder of this run's own in the data folder, deleted below only if this run made it.
        var repo = Path.Combine(data, TeamSmokeRepoPrefix + Guid.NewGuid().ToString("N"));
        var repoMadeHere = false;
        Exception? failed = null;
        var worktrees = new List<TeamWorktree>();
        TabHost? teamHost = null, worktreeHost = null;
        string? leadId = null;
        try
        {
            // Teams on; claude-ask may be started by agents with its agent on, and claude-auto-edit is Manual only, whatever the
            // Mode checks before left. Put back below.
            _preferences.AllowAgentTeams = true;
            _preferences.TeamProfiles = [.. Profiles.Select(profile => profile.Id switch
            {
                "claude-ask" => profile with { AllowSpawn = true }, "claude-auto-edit" => profile with { AllowSpawn = false }, _ => profile
            })];
            var claude = savedAgents.FirstOrDefault(agent => agent.Id == "claude") ?? new AgentDefinition("claude", "Claude Code", "claude", [], "");
            _preferences.Agents = [.. savedAgents.Where(agent => agent.Id != "claude"), claude with { Enabled = true }];

            // The lead, four sub-agents and a Grok pane, six fixture shells in one tab: a Claude Code sub-agent for the StopFailure
            // hook, OpenCode and Codex ones for their own records, a Claude Code one for a turn's life, and Grok, which tries to lead.
            SavedPane Fixture(string title, string? session = null) => new(Guid.NewGuid().ToString("N"), "shell", "SicTeams smoke · " + title, data, "", session);
            teamHost = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams smoke", [Fixture("lead")]), select: true);
            var lead = teamHost.Panes[0];
            var quotaSession = Guid.NewGuid().ToString("D");
            var lifeSession = Guid.NewGuid().ToString("D");
            var quotaPane = AddPane(teamHost, Fixture("quota", quotaSession), lead, PaneSplit.Columns);
            var openCodePane = AddPane(teamHost, Fixture("opencode"), quotaPane, PaneSplit.Rows);
            var lifePane = AddPane(teamHost, Fixture("lifecycle", lifeSession), lead, PaneSplit.Rows);
            var codexPane = AddPane(teamHost, Fixture("codex"), openCodePane, PaneSplit.Rows);
            var grokPane = AddPane(teamHost, Fixture("grok"), lifePane, PaneSplit.Rows);
            SessionPane[] shells = [lead, quotaPane, openCodePane, lifePane, codexPane, grokPane];
            foreach (var shell in shells) await shell.StartAsync(CreateShellRequest(SmokeShellArguments, data), SmokeStart);
            foreach (var shell in shells) await WaitForAsync(async () => (await shell.Terminal!.ReadScreenAsync()).Contains("READY"));

            // The same user-opened pane before it joins a team and later as a lead forwards the focusing click.
            await CheckTeamPointerAsync(lifePane.Terminal!, lead, null);
            leadId = lead.Descriptor.Id;
            // The tools check with no grace, so it is judged the moment the fixture is called ready below.
            var leadTeam = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude", Equipped = true, Tools = new TeamToolsCheck(startsOnFirstTurn: false, grace: TimeSpan.Zero) };
            _paneTeams[leadId] = leadTeam;
            _commsAgents[leadId] = "claude";
            ShowTeamBadges(lead);
            var now = DateTimeOffset.UtcNow;
            PaneTeam Child(SessionPane pane, string tool, string role, TeamWorktree? worktree = null)
            {
                var child = AddChild(leadId, pane.Descriptor.Id, tool, Profiles.First(profile => profile.Agent == tool), role, now, worktree);
                _commsAgents[pane.Descriptor.Id] = tool;
                TeamChanged(pane.Descriptor.Id);
                return child;
            }
            var quotaTeam = Child(quotaPane, "claude", "Quota");
            var openCodeTeam = Child(openCodePane, "opencode", "OpenCode quota");
            var lifeTeam = Child(lifePane, "claude", "Lifecycle");
            var codexTeam = Child(codexPane, "codex", "Codex quota");
            var leadEnvironment = TeamEnvironment(leadId, leadTeam.Token);
            Dictionary<string, string?> EnvironmentOf(SessionPane pane, PaneTeam team) => TeamEnvironment(pane.Descriptor.Id, team.Token);
            string PaneName(SessionPane pane) => TeamIds.Pane(pane.Descriptor.Id);
            async Task<string> Refused(Dictionary<string, string?> environment, params string[] arguments)
            {
                var run = await RunSicAsync(environment, null, arguments);
                return run.Exit == 1 && Str(Json(run.Output), "refused") is { } reason ? reason : $"exit {run.Exit}: {run.Output.Trim()} {run.Error.Trim()}";
            }
            string[] Spawn(params string[] more) => ["spawn", "--profile", "claude-ask", "--role", "Smoke", "--task", "Nothing: this spawn is refused.", .. more];

            // ---- teamPipeAndMcp and teamPolicyRefusals ----
            // ls with Direct off says so, with no posture and no rules; a spawn is refused for it. Direct on, from the header: may
            // direct, the posture to follow, the live rules, the profiles and the four sub-agents. sic mcp answers initialize with the rules and lists the eleven tools,
            // three of them read-only.
            var lsOff = Json((await RunSicAsync(leadEnvironment, null, "ls")).Output);
            var offShown = lsOff is not null && Bool(lsOff, "direct") == false && Bool(lsOff, "may_direct") == false && lsOff.ContainsKey("posture") && lsOff["posture"] is null
                && lsOff.ContainsKey("rules") && lsOff["rules"] is null;
            var directOff = await Refused(leadEnvironment, Spawn());
            lead.ClickDirect();
            var directClicked = leadTeam.DirectOn && lead.TeamShown is { DirectShown: true, DirectOn: true };
            var lsOn = Json((await RunSicAsync(leadEnvironment, null, "ls")).Output);
            var onShown = lsOn is not null && Bool(lsOn, "direct") == true && Bool(lsOn, "may_direct") == true && Str(lsOn, "posture") is { Length: > 0 }
                && Str(lsOn, "rules") == TeamSkill.Build(TeamVoiceNow)
                && lsOn["profiles"] is JsonArray { Count: > 0 } && lsOn["children"] is JsonArray { Count: 4 };
            // Of the profiles switched on, agents may start those whose agent is on, on Windows or in a distribution the lead reaches: an agent not found has none.
            var listed = HostChoices;
            onShown = onShown && lsOn!["profiles"]!.AsArray().OfType<JsonObject>().All(profile => Profiles.Single(item => item.Id == Str(profile, "id")) is var item
                && (listed.Count > 0 ? listed : [HostTarget.Local]).Where(host => ProfilesOn(host).Any(there => there.Id == item.Id && _preferences.Agents.Any(agent => agent.Id == there.Agent && agent.IsOn)))
                    .Select(host => host.ToString()).ToArray() is var hosts
                && Bool(profile, "agents_may_start") == (item.AllowSpawn && hosts.Length > 0)
                && (listed.Count > 0 ? profile["hosts"] is JsonArray named && named.Select(host => host!.GetValue<string>()).SequenceEqual(hosts) : !profile.ContainsKey("hosts")));
            var hostStates = LsHostStates(leadId);
            if (hostStates.Length > 0) throw new InvalidOperationException("ls did not say where a profile's agent is on: " + hostStates);
            // ls's rules follow Settings → SicTeams at once, Custom orchestrator instructions included; a sub-agent's ls has none.
            const string smokeLeadRule = "Smoke: a custom orchestrator line.";
            var leadRulesBefore = _preferences.TeamLeadCustomRules;
            _preferences.TeamLeadCustomRules = smokeLeadRule;
            JsonObject? lsCustom;
            try { lsCustom = Json((await RunSicAsync(leadEnvironment, null, "ls")).Output); }
            finally { _preferences.TeamLeadCustomRules = leadRulesBefore; }
            // The lead has the rules as they are again: no later answer has a line about them.
            await RunSicAsync(leadEnvironment, null, "ls");
            var lsChild = Json((await RunSicAsync(EnvironmentOf(lifePane, lifeTeam), null, "ls")).Output);
            onShown = onShown && Str(lsCustom, "rules") is { } liveRules && liveRules.Contains(TeamSkill.LeadHeading + "\n" + smokeLeadRule + "\n", StringComparison.Ordinal)
                && lsChild is not null && lsChild.ContainsKey("rules") && lsChild["rules"] is null && lsChild["posture"] is null;
            // The tools check: sic ls's hellos are a shell's, not the server's, so the lead ready with no sic mcp yet is missing its
            // tools, shown on its Direct switch and once in Team Comms; sic mcp's hello below clears both.
            var shellHellosIgnored = leadTeam.Tools!.Verdict != ToolsVerdict.Connected;
            leadTeam.Tools.Reported(ProgramState.Idle, TeamToolsCheck.Clock);
            EvaluateTools(leadId, leadTeam);
            bool ToolsLine(string detail) => _comms.Of(leadId).Any(entry => entry.Kind == CommsKind.Tools && entry.ChildId == leadId && entry.Detail == detail);
            var toolsMissing = shellHellosIgnored && leadTeam.Tools.Verdict == ToolsVerdict.Missing && lead.DirectToolsWarningShown && ToolsLine(TeamToolsCheck.MissingDetail);
            var mcp = await RunSicAsync(leadEnvironment, TeamSmokeMcpStart, "mcp");
            var toolsCleared = await EventuallyAsync(() => leadTeam.Tools.Verdict == ToolsVerdict.Connected && !lead.DirectToolsWarningShown && ToolsLine(TeamToolsCheck.ConnectedDetail));
            var (instructions, tools) = McpAnswers(mcp.Output);
            var toolNames = tools?.Select(tool => Str(tool as JsonObject, "name") ?? "").Order(StringComparer.Ordinal).ToArray() ?? [];
            var readOnly = tools?.OfType<JsonObject>().Where(tool => tool["annotations"] is JsonObject annotations && Bool(annotations, "readOnlyHint") == true)
                .Select(tool => Str(tool, "name") ?? "").Order(StringComparer.Ordinal).ToArray() ?? [];
            var unannotated = tools?.OfType<JsonObject>().Count(tool => !tool.ContainsKey("annotations")) ?? 0;
            var mcpListed = mcp.Exit == 0 && instructions is { Length: > 0 } && toolNames.SequenceEqual(TeamSmokeTools) && readOnly.SequenceEqual(TeamSmokeReadOnlyTools) && unannotated == 8;
            var teamPipeAndMcp = offShown && directClicked && onShown && mcpListed && toolsMissing && toolsCleared;
            if (!teamPipeAndMcp)
                throw new InvalidOperationException($"sic ls and sic mcp did not answer over the control pipe as expected: off={offShown} ({lsOff?.ToJsonString()}) clicked={directClicked} on={onShown} (custom rule carried={Str(lsCustom, "rules")?.Contains(smokeLeadRule, StringComparison.Ordinal) ?? false} child rules={(lsChild?["rules"] is { } childRules ? "present, " + childRules.ToJsonString().Length + " chars" : "absent")}) "
                    + $"tools missing={toolsMissing} (shell hellos ignored={shellHellosIgnored} verdict now={leadTeam.Tools.Verdict}) tools cleared={toolsCleared} "
                    + $"mcp={mcpListed} (exit={mcp.Exit} instructions={instructions?.Length} tools=[{string.Join(", ", toolNames)}] readOnly=[{string.Join(", ", readOnly)}] unannotated={unannotated} error='{mcp.Error.Trim()}').");
            // A profile that is Manual only, a folder outside the lead's, and a sub-agent trying to lead are refused, each
            // with its own reason, before anything starts. Were the folder let through, the four running sub-agents are at the running
            // limit, and the consent question would wait for the user, who is not here: nothing would start either way.
            var manualOnly = await Refused(leadEnvironment, ["spawn", "--profile", "claude-auto-edit", "--role", "Smoke", "--task", "Nothing: this spawn is refused."]);
            var folderOutside = await Refused(leadEnvironment, Spawn("--folder", Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
            var childLeads = await Refused(EnvironmentOf(lifePane, lifeTeam), Spawn());
            var teamPolicyRefusals = directOff == TeamRefusal.DirectOff && manualOnly == TeamRefusal.ProfileManualOnly && folderOutside == TeamRefusal.FolderNotAllowed
                && childLeads == TeamRefusal.NotALead && _dialogsOpen == 0;
            if (!teamPolicyRefusals)
                throw new InvalidOperationException($"The control pipe did not refuse as the team rules say: direct off='{directOff}' manual only='{manualOnly}' folder='{folderOutside}' sub-agent='{childLeads}' dialogs={_dialogsOpen}.");

            // ---- teamGrokLeadershipRefused ----
            // A Grok pane at the top level, not a sub-agent, with a token, Direct on and consent given: its agent
            // has no way to lead, so it is refused before anything else. With grok-default switched off by hand a Grok sub-agent is refused; on, as it is
            // by default, one may start like any other, and is refused here only by the four sub-agents already running (or by Grok being off). A Stop hook from a sub-agent whose agent sends none
            // (OpenCode here) is ignored, its transcript path with it.
            var grokConversation = new TeamConversation();
            grokConversation.Approve(new TeamConsent(TeamTiers.Ask, [], []), null, allowRest: false);
            var grokTeam = new PaneTeam { Token = TeamIds.NewToken(), Tool = "grok", Equipped = true, DirectOn = true, Conversation = grokConversation };
            _paneTeams[grokPane.Descriptor.Id] = grokTeam;
            var grokTopLevel = TeamCallerOf(grokPane.Descriptor.Id, grokTeam.Token) is { IsChild: false, DirectOn: true };
            var grokLeads = await Refused(EnvironmentOf(grokPane, grokTeam), Spawn());
            string[] GrokSpawn() => ["spawn", "--profile", "grok-default", "--role", "Smoke", "--task", "Nothing: this spawn is refused."];
            var profilesBeforeGrok = _preferences.TeamProfiles;
            void SwitchGrok(bool on) => _preferences.TeamProfiles = [.. Profiles.Select(profile => profile.Id == "grok-default" ? profile with { AllowSpawn = on } : profile)];
            string grokManualOnly, grokSwitchedOn;
            var runningBeforeGrok = _preferences.TeamRunningLimit;
            try
            {
                SwitchGrok(false);
                grokManualOnly = await Refused(leadEnvironment, GrokSpawn());
                SwitchGrok(true);
                // As many as run now, whatever the default is: with room for one more, the start is asked about, and waits for an answer.
                _preferences.TeamRunningLimit = 4;
                grokSwitchedOn = await Refused(leadEnvironment, GrokSpawn());
            }
            finally { (_preferences.TeamProfiles, _preferences.TeamRunningLimit) = (profilesBeforeGrok, runningBeforeGrok); }
            var foreignStop = await RunSicAsync(EnvironmentOf(openCodePane, openCodeTeam), new JsonObject
            {
                ["session_id"] = Guid.NewGuid().ToString("D"), ["hook_event_name"] = "Stop", ["last_assistant_message"] = TeamSmokeInjected,
                ["transcript_path"] = Path.Combine(data, "team-smoke-foreign.jsonl")
            }.ToJsonString(), "hook", "stop");
            var foreignStopIgnored = foreignStop.Exit == 0 && openCodeTeam.Transcript is null && openCodeTeam.Turns!.Current is null;
            var teamGrokLeadershipRefused = grokTopLevel && grokLeads == TeamRefusal.NotALead && grokManualOnly == TeamRefusal.ProfileManualOnly
                && grokSwitchedOn is TeamRefusal.RunningLimit or TeamRefusal.AgentOff && foreignStopIgnored && _dialogsOpen == 0;
            if (!teamGrokLeadershipRefused)
                throw new InvalidOperationException($"Grok was not kept from leading, or its sub-agents from starting: top level={grokTopLevel} leads='{grokLeads}' manual only='{grokManualOnly}' "
                    + $"switched on='{grokSwitchedOn}' foreign stop ignored={foreignStopIgnored} (exit {foreignStop.Exit}, transcript {openCodeTeam.Transcript?.Path}) dialogs={_dialogsOpen}.");

            // ---- teamGrokFollowerIsolation ----
            // A Grok sub-agent as a real spawn builds it, run in the same fixture pane (no seventh split) with a stand-in for Grok
            // that prints what it was started with and what it sees from inside its own process, then ends on Grok's own quit keys. SicTerm's own process carries the
            // legacy SIC_PIPE and SIC_TOKEN, and the process starts with Grok's variables changed, as a PowerShell profile might
            // leave them: inside, no team variable of either name is left, Grok's discovery of other harnesses is off, there is no
            // shared agent host, and the brief is the last word. No repeated Enter, and no line clear that could quit Grok.
            var grokChildEnvironment = ChildEnvironment("team-smoke-grok", TeamIds.NewToken(), "grok");
            var grokStandIn = Path.Combine(data, "team-smoke-grok.cmd");
            var leakNames = TeamVariables.Inherited.Concat(GrokLaunch.LegacyTeamVariables).ToArray();
            File.WriteAllText(grokStandIn, "@echo off\r\necho FOLLOWER %*\r\n" + string.Concat(leakNames.Select(name => "if defined " + name + " echo LEAK-" + name + "\r\n"))
                + "echo SHARED=%GROK_SHARED_DAEMON% CUT=%GROK_RESUME_CUT_OFF_TURN% CODEX=%GROK_CODEX_SESSIONS_ENABLED% SKILLS=%GROK_CLAUDE_SKILLS_ENABLED%\r\n" + KeysUntilQuit(data, "team-smoke-grok", "FOLLOWER-END"));
            var grokDefinition = _preferences.Agents.Single(agent => agent.Id == "grok") with { Executable = grokStandIn };
            var grokProfile = Profiles.Single(profile => profile.Id == "grok-default");
            var grokSession = Sic.Core.Agents.CanonicalGuid.New();
            TerminalLaunchRequest GrokRequest(string session, string effort) =>
                AgentLaunchBuilder.Build(AgentDetection.PowerShellPath, grokDefinition, data, newSessionId: session, extraArguments: grokProfile.Arguments,
                    firstPrompt: "Read the task file. Task n1.", follower: true, effort: SpawnEffort.Resolve(grokDefinition, grokProfile, effort));
            var grokRequest = GrokRequest(grokSession, "low");
            var highRequest = GrokRequest(CanonicalGuid.New(), "high");
            var grokBuilt = TeamVariables.Inherited.All(name => grokChildEnvironment.ContainsKey(name) && grokChildEnvironment[name] is null)
                && leakNames.All(name => grokRequest.Environment!.ContainsKey(name) && grokRequest.Environment[name] is null)
                && GrokLaunch.FollowerDiscoveryVariables.All(name => grokRequest.Environment!.GetValueOrDefault(name) == "false")
                && grokRequest.Tool == "grok" && AgentInput.ClearDraft("grok") is null;
            // What the process starts with before the script runs, as a profile or a parent could leave it: Grok's variables changed,
            // and every team variable set, current and legacy. The spawn's own TeamEnvironment is left off for this run, so only the
            // launch script, which runs after the profile, can take them away.
            var profileLeft = new Dictionary<string, string?>(grokRequest.Environment!) { ["GROK_SHARED_DAEMON"] = "true", ["GROK_CODEX_SESSIONS_ENABLED"] = "true", ["GROK_CLAUDE_SKILLS_ENABLED"] = "true" };
            foreach (var name in leakNames) profileLeft[name] = "team-smoke-leak";
            string grokFollowerScreen = "";
            var legacyBefore = GrokLaunch.LegacyTeamVariables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
            try
            {
                Environment.SetEnvironmentVariable("SIC_PIPE", @"\\.\pipe\team-smoke-legacy");
                Environment.SetEnvironmentVariable("SIC_TOKEN", "team-smoke-legacy-token");
                await grokPane.Terminal!.StopAsync();
                await EventuallyAsync(() => !grokPane.IsRunning);
                grokPane.TeamEnvironment = null;
                // Run both prepared launches through the stand-in and check what each process received.
                async Task<string> FollowerScreen(TerminalLaunchRequest launch)
                {
                    await grokPane.StartAsync(launch, SmokeStart);
                    await WaitForAsync(async () => grokPane.Terminal is { } shown && (await shown.ReadScreenAsync()).Contains("FOLLOWER-END"));
                    var screen = string.Concat((await grokPane.Terminal!.ReadScreenAsync()).Where(character => !char.IsWhiteSpace(character)));
                    await grokPane.Terminal.StopAsync();
                    await EventuallyAsync(() => !grokPane.IsRunning);
                    return screen;
                }
                grokFollowerScreen = await FollowerScreen(grokRequest with { Environment = profileLeft });
                var highScreen = await FollowerScreen(highRequest);
                if (!highScreen.Contains("--reasoning-efforthigh--no-subagents", StringComparison.Ordinal) || highScreen.Contains("--reasoning-effortlow", StringComparison.Ordinal))
                    throw new InvalidOperationException($"The second Grok sub-agent did not get its own effort: {highScreen}");
            }
            finally
            {
                foreach (var (name, value) in legacyBefore) Environment.SetEnvironmentVariable(name, value);
                grokPane.TeamEnvironment = null;
            }
            var teamGrokFollowerIsolation = grokBuilt && !grokFollowerScreen.Contains("LEAK-", StringComparison.Ordinal)
                && grokFollowerScreen.Contains("FOLLOWER--cwd.--permission-modedefault--reasoning-effortlow--no-subagents--no-memory--session-id" + grokSession, StringComparison.Ordinal)
                && (grokFollowerScreen.Contains(grokSession + "\"Readthetaskfile.Taskn1.\"", StringComparison.Ordinal) || grokFollowerScreen.Contains(grokSession + "Readthetaskfile.Taskn1.", StringComparison.Ordinal))
                && grokFollowerScreen.Contains("SHARED=falseCUT=falseCODEX=falseSKILLS=falseFOLLOWER-END", StringComparison.Ordinal);
            if (!teamGrokFollowerIsolation)
                throw new InvalidOperationException($"A Grok sub-agent was not isolated from inside its process: built={grokBuilt} screen='{grokFollowerScreen}' environment={string.Join(", ", grokRequest.Environment!.Select(pair => pair.Key + "=" + pair.Value))}.");

            // A scratch repository in the lead's folder, for a worktree launch here and the worktree checks below. It is made, and
            // found to be its folder's own, before any worktree comes from it: a step that fails stops the checks here, so no git
            // command ever reaches another repository.
            if (Directory.Exists(repo)) throw new InvalidOperationException("The fixture repository's folder already exists: " + repo + ".");
            Directory.CreateDirectory(repo);
            repoMadeHere = true;
            await File.WriteAllTextAsync(Path.Combine(repo, "README.txt"), "SicTeams smoke fixture\n");
            var repoMade = (await TeamSmokeGitRunAsync(repo, "init", "-q")).Ok && (await TeamSmokeGitRunAsync(repo, "add", "README.txt")).Ok
                && (await TeamSmokeGitRunAsync(repo, "-c", "user.name=SicTerm smoke", "-c", "user.email=smoke@sicterm.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "--no-verify", "-m", "Fixture")).Ok;
            var gitDirectory = await TeamSmokeGitRunAsync(repo, "rev-parse", "--git-dir");
            if (!repoMade || !gitDirectory.Ok || gitDirectory.Output.Trim() != ".git")
                throw new InvalidOperationException($"The fixture repository could not be made in its own folder: made={repoMade} git dir='{gitDirectory.Output.Trim()}' ({repo}).");

            // ---- teamRecordKept ---- (with a spawn of its own, CheckTeamRecordAsync)
            await CheckStartsTogetherAsync(data);
            await CheckStartsKeepKeyboardAsync(data);
            await CheckKeyboardStaysAsync(data);
            var teamRecordKept = await CheckSpawnEffortAsync(leadId, leadTeam, leadEnvironment, grokStandIn, data, repo);

            // ---- teamGrokFollowerTurn ----
            // The same pane as a Grok sub-agent of the lead, its transcript a synthetic Grok session in the data folder (GrokSessionFixture):
            // its first turn's request carries the brief's nonce. With the reply written but the turn's record not yet ended (Grok writes
            // them so, a moment apart), the status report of the turn's end confirms nothing; once the record ends it, wait answers the
            // reply. A follow-up sent with sic send waits for a turn after those the session held, so the same words answered earlier
            // are not its reply; the new turn's reply is. No reasoning or hidden context reaches the lead.
            await grokPane.StartAsync(CreateShellRequest(SmokeShellArguments, data), SmokeStart);
            await WaitForAsync(async () => grokPane.Terminal is { } restarted && (await restarted.ReadScreenAsync()).Contains("READY"));
            var grokFollower = Child(grokPane, "grok", "Grok follower");
            var grokFollowerId = CanonicalGuid.New();
            var grokFollowerHome = Path.Combine(data, "team-smoke-grok-home");
            var grokFollowerNonce = TeamIds.NewNonce();
            var grokPointer = "[From Claude Code (lead) -> Grok follower] Smoke - full brief at " + Path.Combine(data, "grok-follower-" + grokFollowerNonce + ".md") + "; read it and follow its instructions.";
            GrokFixtureTurn GrokFirst(int? state) => new(grokPointer, "Grok smoke reply one.", state);
            using var grokFixture = GrokSessionFixture.Create(grokFollowerHome, grokFollowerId, [GrokFirst(null)]);
            grokFollower.Nonce = grokFollowerNonce;
            grokFollower.Transcript = new TranscriptSource(grokFixture.Database, grokFollowerId);
            var grokFirstTurn = grokFollower.Turns!.Begin(new TurnExpectation(grokFollowerNonce));
            await grokPane.Terminal!.WriteAsync("STATUS:state=working\r");
            var grokWorked = await EventuallyAsync(() => grokFollower.Turns.State == ChildState.Working);
            await grokPane.Terminal.WriteAsync("STATUS:state=idle\r");
            await Task.Delay(1700);
            var grokReplyBeforeEnd = grokFollower.Turns.Current is { Status: TurnStatus.Working } early && early.Id == grokFirstTurn;
            grokFixture.Publish([GrokFirst(GrokTurn.Done)]);
            var grokFirstDone = await EventuallyAsync(() => grokFollower.Turns.Current is { Status: TurnStatus.Done, Reply: "Grok smoke reply one." } done && done.Id == grokFirstTurn, 9000);
            var grokFirstAnswer = Json((await RunSicAsync(leadEnvironment, null, "wait", PaneName(grokPane), grokFirstTurn, "--timeout", "5")).Output);
            var grokFirstWaited = Str(grokFirstAnswer, "status") == WaitAnswer.Done && Str(grokFirstAnswer, "reply") == "Grok smoke reply one." && Str(grokFirstAnswer, "model") == "grok-fixture";
            // The follow-up's words were already answered once, in a turn the session holds before it is sent.
            var grokLine = TeamText.FollowUp(TeamAgentName(lead.Descriptor.AgentId) + " (lead)", "Carry on.");
            grokFixture.Publish([GrokFirst(GrokTurn.Done), new(grokLine, "An earlier answer to the same words.")]);
            // A session that cannot be read just then sends nothing: no baseline is guessed.
            grokFollower.Transcript = new TranscriptSource(Path.Combine(data, "team-smoke-grok-nowhere", grokFollowerId, GrokSessionDecoder.DatabaseFile), grokFollowerId);
            var grokTurnsBefore = grokFollower.Turns.Turns.Count;
            var grokUnreadRefused = await Refused(leadEnvironment, "send", PaneName(grokPane), "Carry on.") == TeamRefusal.Unavailable && grokFollower.Turns.Turns.Count == grokTurnsBefore;
            grokFollower.Transcript = new TranscriptSource(grokFixture.Database, grokFollowerId);
            // Every message to Grok goes as a task file with a nonce of its own, so the earlier request in the same words is no answer.
            // Its record is held back from the disk meanwhile: the line is typed and rests, and its Enter, which begins the turn, waits for the save.
            var (grokAsSet, grokAgent) = (grokPane.Descriptor, _preferences.Agents.First(agent => agent.ToolId == "grok"));
            grokPane.KeepTeam(SavedTeam.AtStart(grokAsSet with { SessionId = grokFollowerId }, leadId, new("claude", null, data), grokAgent, Profiles.First(profile => profile.Agent == "grok"), null, data, grokFollowerNonce, now));
            // What the program in the terminal was given with an Enter says which message arrived, and when.
            async Task<bool> Received(string marked) => string.Concat((await grokPane.Terminal!.ReadScreenAsync()).Where(character => !char.IsWhiteSpace(character))).Contains("ASKED:" + marked, StringComparison.Ordinal);
            bool Recorded(string marked) => File.ReadAllText(Path.Combine(_options.DataDirectory, "layout.json")).Contains(marked, StringComparison.Ordinal);
            async Task<(string Marker, bool Waited, Task<(int Exit, string Output, string Error)> Sending)> HeldSend(Task until)
            {
                _saveLayout.Held = until;
                var sending = RunSicAsync(leadEnvironment, null, "send", PaneName(grokPane), "Carry on.");
                var recording = await EventuallyAsync(() => grokFollower.SendingRequest is not null, 9000);
                await Task.Delay(AgentExit.EnterPause + TimeSpan.FromSeconds(1));
                var marked = grokFollower.SendingRequest?.Marker ?? "none";
                return (marked, recording && !sending.IsCompleted && grokFollower.Turns.Turns.Count == grokTurnsBefore && !Recorded(marked) && !await Received(marked), sending);
            }
            // SicTerm is told to quit meanwhile: the request goes from the record, and no Enter follows, also when it stays open after all.
            bool grokCalledOff;
            var quitGate = new TaskCompletionSource();
            try
            {
                var (marked, waited, sending) = await HeldSend(quitGate.Task);
                _saveLayout.Held = Task.CompletedTask;
                // The quit waits for the layout on this thread, and the held write is before its own.
                _ = Task.Run(async () => { await Task.Delay(300); quitGate.TrySetResult(); });
                FreezeTeamRecords();
                var gone = grokFollower.SendingRequest is null && !Recorded(marked);
                ThawTeamRecords();
                var answer = await sending;
                await Task.Delay(500);
                grokCalledOff = waited && gone && answer.Exit != 0 && (answer.Output + answer.Error).Contains("SicTerm is closing; the message was not sent.", StringComparison.Ordinal)
                    && grokFollower.Turns.Turns.Count == grokTurnsBefore && !Recorded(marked) && !await Received(marked);
                // The line itself is still typed there; an Enter shows it.
                await grokPane.Terminal!.WriteAsync("\r");
                grokCalledOff &= await WaitUntilAsync(() => Received(marked));
            }
            finally { quitGate.TrySetResult(); _saveLayout.Held = Task.CompletedTask; }
            var gate = new TaskCompletionSource();
            JsonObject? grokSent;
            bool grokEnterWaited;
            try
            {
                var (marked, waited, sending) = await HeldSend(gate.Task);
                gate.SetResult();
                grokSent = Json((await sending).Output);
                grokEnterWaited = waited && Recorded(marked) && await WaitUntilAsync(() => Received(marked)) && grokFollower.Turns.Turns.Count == grokTurnsBefore + 1;
            }
            finally { gate.TrySetResult(); _saveLayout.Held = Task.CompletedTask; }
            // An ordinary pane again, for the checks after this one.
            grokPane.UpdateIdentity(grokPane.Descriptor with { Team = null });
            var grokSecondTurn = Str(grokSent, "turn");
            var grokSecondExpect = grokFollower.Turns.Current is { } sentTurn && sentTurn.Id == grokSecondTurn ? sentTurn.Expect : null;
            var grokSecondMarker = grokSecondExpect?.Marker ?? "";
            var grokBaselineTaken = grokSecondExpect is { Baseline: 2 } && grokSecondMarker.Length > 0
                && grokSecondMarker != grokFollowerNonce && !grokLine.Contains(grokSecondMarker, StringComparison.Ordinal);
            var grokSecondRequest = "[From Claude Code (lead) -> Grok follower] Follow-up - full message at " + Path.Combine(data, "grok-follower-followup-" + grokSecondMarker + ".md") + "; read it and follow its instructions.";
            await grokPane.Terminal.WriteAsync("STATUS:state=working\r");
            var grokSecondWorked = await EventuallyAsync(() => grokFollower.Turns.State == ChildState.Working);
            // Its end reported, a wait begun, and the reply written only once the watch (TranscriptWatch) has gone back to the silent session three times by itself, 2, 4 and
            // 8 s apart: the reads go on while the wait is in flight, so the late reply still ends the turn. Nothing here asks for one; the wait does once, as it begins.
            await grokPane.Terminal.WriteAsync("STATUS:state=idle\r");
            var grokSecondWait = grokSecondTurn is null ? null : RunSicWithinAsync(TimeSpan.FromSeconds(60), leadEnvironment, null, "wait", PaneName(grokPane), grokSecondTurn, "--timeout", "45");
            var grokWaitedOn = await EventuallyAsync(() => grokPane.Presence.Reported == ProgramState.Idle && grokFollower.Waiters > 0, 10_000);
            // The time too, so that retries from before the wait's own read do not count for these.
            var grokSilence = Stopwatch.StartNew();
            var grokRetried = grokWaitedOn && await EventuallyAsync(() => grokSilence.Elapsed >= TimeSpan.FromSeconds(14) && grokFollower.Looks.Retries >= 3, 30_000);
            var grokOldNotTaken = grokRetried && grokFollower.Turns.Current is { Status: TurnStatus.Working } open && open.Id == grokSecondTurn;
            // The rules change while it waits: the answer says so, though it counts as given before that is asked.
            JsonObject? grokSecondAnswer;
            _preferences.TeamLeadCustomRules = smokeLeadRule;
            try
            {
                grokFixture.Publish([GrokFirst(GrokTurn.Done), new(grokLine, "An earlier answer to the same words."), new(grokSecondRequest, "Grok smoke reply two.")]);
                grokSecondAnswer = grokSecondWait is null ? null : Json((await grokSecondWait).Output);
            }
            finally { _preferences.TeamLeadCustomRules = leadRulesBefore; }
            var grokSecondWaited = Str(grokSecondAnswer, "status") == WaitAnswer.Done && Str(grokSecondAnswer, "reply") == "Grok smoke reply two."
                && Str(grokSecondAnswer, "rules_note") == RulesDelivery.LeadNote(RulesDue.Changed);
            var grokNothingHidden = !(grokFirstAnswer?.ToJsonString() + grokSecondAnswer?.ToJsonString()).Contains("FIXTURE-HIDDEN", StringComparison.Ordinal);
            var teamGrokFollowerTurn = grokWorked && grokReplyBeforeEnd && grokFirstDone && grokFirstWaited && grokUnreadRefused && grokBaselineTaken && grokEnterWaited && grokCalledOff && grokSecondWorked && grokOldNotTaken
                && grokSecondWaited && grokNothingHidden;
            if (!teamGrokFollowerTurn)
                throw new InvalidOperationException($"A Grok sub-agent's turns did not end on its session's own record: worked={grokWorked} held before its end={grokReplyBeforeEnd} first done={grokFirstDone} "
                    + $"('{grokFirstAnswer?.ToJsonString()}') unreadable send refused={grokUnreadRefused} baseline={grokBaselineTaken} ({grokSecondExpect}) enter waited for the save={grokEnterWaited} called off by a quit={grokCalledOff} second worked={grokSecondWorked} "
                    + $"old not taken={grokOldNotTaken} (waited on={grokWaitedOn} retries by itself={grokFollower.Looks.Retries} after {grokSilence.Elapsed.TotalSeconds:0.0} s) second='{grokSecondAnswer?.ToJsonString()}' sent='{grokSent?.ToJsonString()}' nothing hidden={grokNothingHidden}.");

            // ---- teamQuotaEndToEnd ----
            // Claude Code: sic hook stop-failure, as the sub-agent's hook runs it, with a rate_limit and its session, and prose in every
            // other field. The turn ends at the limit; wait answers at once in the closed schema with no reply and none of the prose;
            // a send is refused; Team Comms has its line and the header its badge; and a keystroke in the pane is the user's rescue.
            var quotaTurn = quotaTeam.Turns!.Begin();
            var stopFailure = new JsonObject
            {
                ["session_id"] = quotaSession, ["hook_event_name"] = "StopFailure", ["error"] = "rate_limit", ["error_details"] = TeamSmokeInjected,
                ["last_assistant_message"] = TeamSmokeInjected, ["transcript_path"] = Path.Combine(data, "team-smoke-none.jsonl")
            }.ToJsonString();
            var hook = await RunSicAsync(EnvironmentOf(quotaPane, quotaTeam), stopFailure, "hook", "stop-failure");
            var claudeStopped = hook.Exit == 0 && await EventuallyAsync(() => quotaTeam.Turns.Current is { Status: TurnStatus.Quota } turn && turn.Id == quotaTurn);
            // Its fields are the same few while the lead is due its rules: the next answer tells it.
            _preferences.TeamLeadCustomRules = smokeLeadRule;
            (int Exit, string Output, string Error) quotaWait;
            string? quotaRulesDue;
            try
            {
                quotaRulesDue = RulesNoteOf(leadId);
                quotaWait = await RunSicAsync(leadEnvironment, null, "wait", PaneName(quotaPane), quotaTurn, "--timeout", "5");
            }
            finally { _preferences.TeamLeadCustomRules = leadRulesBefore; }
            var quotaAnswer = Json(quotaWait.Output);
            var claudeAnswered = quotaRulesDue is not null && quotaAnswer is not null && Str(quotaAnswer, "status") == WaitAnswer.Quota && Str(quotaAnswer, "turn") == quotaTurn && Str(quotaAnswer, "source") == "hook"
                && quotaAnswer.ContainsKey("reply") && quotaAnswer["reply"] is null && quotaAnswer.Select(field => field.Key).Order(StringComparer.Ordinal).SequenceEqual(QuotaAnswer.Fields.Order(StringComparer.Ordinal))
                && !quotaWait.Output.Contains(TeamSmokeInjected, StringComparison.Ordinal);
            var quotaSendRefused = await Refused(leadEnvironment, "send", PaneName(quotaPane), "Carry on.");
            var quotaNoted = await EventuallyAsync(() => _comms.Of(leadId).Any(entry => entry.Kind == CommsKind.Quota && entry.ChildId == quotaPane.Descriptor.Id && entry.Turn == quotaTurn)
                && !_comms.Of(leadId).Any(entry => entry.Text.Contains(TeamSmokeInjected, StringComparison.Ordinal)));
            // The header's badge, and the same state wherever else the pane shows: its tab, its row, its folder's badge, the status bar's count.
            var quotaBadge = await EventuallyAsync(() => quotaPane.TeamShown.Waiting == QuotaSignals.HeaderBadge && quotaPane.HeaderMark == StatusMark.NeedsYou && quotaPane.StatusText == QuotaSignals.HeaderBadge)
                && PaneStateText(quotaPane) == QuotaSignals.HeaderBadge && MarkOf([quotaPane]) == StatusMark.NeedsYou && HostOf(quotaPane) is { } quotaHost && quotaHost.Presence == PaneState.Blocked
                && quotaHost.Status.Shown == StatusMark.NeedsYou && TabStateWord(quotaHost) == QuotaSignals.HeaderBadge && _statusText.Text.Contains(" waiting", StringComparison.Ordinal);
            await quotaPane.Terminal!.SendFromRendererAsync("\r");
            var quotaRescued = await EventuallyAsync(() => quotaTeam.Turns.Control == ChildControl.User) && await Refused(leadEnvironment, "send", PaneName(quotaPane), "Carry on.") == TeamRefusal.TakenOver;
            var claudeQuota = claudeStopped && claudeAnswered && quotaSendRefused == TeamRefusal.QuotaStopped && quotaNoted && quotaBadge && quotaRescued;
            // OpenCode: its newest idle row says the run failed at provider.quota; the idle it reports ends the turn at the limit.
            var openCodeDatabase = Path.Combine(data, "team-smoke-opencode.db");
            TeamSmokeSql(openCodeDatabase, "CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,data TEXT NOT NULL);");
            openCodeTeam.Transcript = new TranscriptSource(openCodeDatabase, "ses_teamsmoke");
            var openCodeTurn = openCodeTeam.Turns!.Begin();
            await openCodePane.Terminal!.WriteAsync("STATUS:state=working\r");
            var openCodeWorked = await EventuallyAsync(() => openCodeTeam.Turns.State == ChildState.Working);
            var failedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1;
            var idle = new JsonObject { ["time"] = new JsonObject { ["created"] = failedAt }, ["outcome"] = "failed", ["error"] = new JsonObject { ["type"] = "provider.quota", ["message"] = TeamSmokeInjected } };
            TeamSmokeSql(openCodeDatabase, $"INSERT INTO session_message VALUES('msg_1','ses_teamsmoke','idle',1,{failedAt},{failedAt},'{idle.ToJsonString().Replace("'", "''")}');");
            await openCodePane.Terminal.WriteAsync("STATUS:state=idle\r");
            var openCodeStopped = openCodeWorked && await EventuallyAsync(() => openCodeTeam.Turns.Current is { Status: TurnStatus.Quota } turn && turn.Id == openCodeTurn, 6000);
            var openCodeWait = await RunSicAsync(leadEnvironment, null, "wait", PaneName(openCodePane), openCodeTurn, "--timeout", "5");
            var openCodeQuota = openCodeStopped && Json(openCodeWait.Output) is { } openCodeAnswer && Str(openCodeAnswer, "status") == WaitAnswer.Quota && Str(openCodeAnswer, "source") == "log"
                && !openCodeWait.Output.Contains(TeamSmokeInjected, StringComparison.Ordinal);
            // Codex: its session's rollout reads its 5-hour window at 100 % until later today; the error it reports ends the turn at
            // the limit, with the pool and the time it resets.
            var rollout = Path.Combine(data, "team-smoke-rollout.jsonl");
            codexTeam.Transcript = new TranscriptSource(rollout);
            var codexTurn = codexTeam.Turns!.Begin();
            await codexPane.Terminal!.WriteAsync("STATUS:state=working\r");
            var codexWorked = await EventuallyAsync(() => codexTeam.Turns.State == ChildState.Working);
            var resets = DateTimeOffset.UtcNow.AddHours(2);
            await File.WriteAllLinesAsync(rollout, [TeamSmokeTokenCount(DateTimeOffset.UtcNow, resets)]);
            await codexPane.Terminal.WriteAsync("STATUS:state=error\r");
            var codexStopped = codexWorked && await EventuallyAsync(() => codexTeam.Turns.Current is { Status: TurnStatus.Quota } turn && turn.Id == codexTurn, 6000);
            var codexAnswer = Json((await RunSicAsync(leadEnvironment, null, "wait", PaneName(codexPane), codexTurn, "--timeout", "5")).Output);
            var codexQuota = codexStopped && codexAnswer is not null && Str(codexAnswer, "status") == WaitAnswer.Quota && Str(codexAnswer, "source") == "limits"
                && Str(codexAnswer, "pool") == QuotaPools.Of(QuotaPools.ChatGpt, "all") && Str(codexAnswer, "resets_at") == QuotaAnswer.Iso(resets);
            // And a turn whose rollout alone says that it failed at the limit, while the last report is still of work.
            const string recordedNonce = "9f8e7d";
            var recordedTurn = codexTeam.Turns.Begin(new TurnExpectation(recordedNonce, new FileInfo(rollout).Length));
            await codexPane.Terminal.WriteAsync("STATUS:state=working\r");
            var recordedWorked = await EventuallyAsync(() => codexTeam.Turns.State == ChildState.Working);
            string RolloutEvent(JsonObject payload) => new JsonObject { ["timestamp"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture), ["type"] = "event_msg", ["payload"] = payload }.ToJsonString();
            await File.AppendAllLinesAsync(rollout, [RolloutEvent(new() { ["type"] = "task_started" }), RolloutEvent(new() { ["type"] = "user_message", ["message"] = "[From Claude Code (lead) #" + recordedNonce + "] Go on." }),
                TeamSmokeTokenCount(DateTimeOffset.UtcNow, resets), RolloutEvent(new() { ["type"] = "task_complete", ["last_agent_message"] = null, ["error"] = new JsonObject { ["message"] = TeamSmokeInjected, ["codex_error_info"] = "usage_limit_exceeded" } })]);
            var recordedStopped = recordedWorked && await EventuallyAsync(() => codexTeam.Turns.Current is { Status: TurnStatus.Quota } turn && turn.Id == recordedTurn, 6000);
            var recordedAnswer = Json((await RunSicAsync(leadEnvironment, null, "wait", PaneName(codexPane), recordedTurn, "--timeout", "5")).Output);
            codexQuota &= recordedStopped && recordedAnswer is not null && Str(recordedAnswer, "status") == WaitAnswer.Quota && Str(recordedAnswer, "source") == "log" && Str(recordedAnswer, "resets_at") == QuotaAnswer.Iso(resets)
                && !recordedAnswer.ToJsonString().Contains(TeamSmokeInjected, StringComparison.Ordinal);
            // A turn that rests after a reply cut off by the limit, its end too far back for the regular look at the rollout's end: the read that finds
            // the reply finds the failure too. And the plan's own reading, of a window begun since, lets the sub-agent take a send again.
            const string settledNonce = "5a4b3c";
            var settledTurn = codexTeam.Turns.Begin(new TurnExpectation(settledNonce, new FileInfo(rollout).Length));
            await codexPane.Terminal.WriteAsync("STATUS:state=working\r");
            var settledWorked = await EventuallyAsync(() => codexTeam.Turns.State == ChildState.Working);
            await File.AppendAllLinesAsync(rollout, [RolloutEvent(new() { ["type"] = "task_started" }), RolloutEvent(new() { ["type"] = "user_message", ["message"] = "[From Claude Code (lead) #" + settledNonce + "] Go on." }),
                RolloutEvent(new() { ["type"] = "task_complete", ["last_agent_message"] = "Half of it.", ["error"] = new JsonObject { ["message"] = TeamSmokeInjected, ["codex_error_info"] = "usage_limit_exceeded" } }),
                RolloutEvent(new() { ["type"] = "thread_settings_applied", ["note"] = new string('x', 80 * 1024) })]);
            await codexPane.Terminal.WriteAsync("STATUS:state=idle\r");
            var settledStopped = settledWorked && await EventuallyAsync(() => codexTeam.Turns.Current is { Status: TurnStatus.Quota, Quota: { Pool: null, ResetsAt: null } } turn && turn.Id == settledTurn, 6000);
            var stoppedState = codexTeam.Turns.State;
            var keptPlan = _limitReadings.GetValueOrDefault(ChatGptPlanId);
            var resetSeen = false;
            // The plan is that of the Codex the pane runs.
            var fixturePane = codexPane.Descriptor;
            codexPane.UpdateIdentity(fixturePane with { AgentId = "codex" });
            for (var ask = 0; ask < 5 && !resetSeen; ask++)
            {
                var begun = DateTimeOffset.UtcNow;
                _limitReadings[ChatGptPlanId] = new LimitReading(new LimitWindow(4, begun.AddHours(5), TimeSpan.FromHours(5)), null, begun);
                resetSeen = (await RunSicAsync(leadEnvironment, null, "ls")).Exit == 0 && codexTeam.Turns.State == ChildState.Idle;
            }
            codexPane.UpdateIdentity(fixturePane);
            if (keptPlan is null) _limitReadings.Remove(ChatGptPlanId); else _limitReadings[ChatGptPlanId] = keptPlan;
            codexQuota &= settledStopped && stoppedState == ChildState.Quota && resetSeen;
            var teamQuotaEndToEnd = claudeQuota && openCodeQuota && codexQuota;
            if (!teamQuotaEndToEnd)
                throw new InvalidOperationException($"A stop at the usage limit did not end its turn end to end: claude={claudeQuota} (hook exit={hook.Exit} stopped={claudeStopped} answered={claudeAnswered} '{quotaWait.Output.Trim()}' "
                    + $"send='{quotaSendRefused}' comms={quotaNoted} badge={quotaBadge} ('{quotaPane.TeamShown.Waiting}') rescued={quotaRescued}) opencode={openCodeQuota} (worked={openCodeWorked} stopped={openCodeStopped} "
                    + $"'{openCodeWait.Output.Trim()}') codex={codexQuota} (worked={codexWorked} stopped={codexStopped} '{codexAnswer?.ToJsonString()}' by its record: worked={recordedWorked} stopped={recordedStopped} '{recordedAnswer?.ToJsonString()}' at rest: worked={settledWorked} stopped={settledStopped} state={stoppedState} reset seen={resetSeen}).");

            // ---- teamLifecycleAndWorktree ----
            // A turn's round trip: wait returns the transcript reply even if the hook reports different words. A follow-up through sic send; a question the user answers
            // in the pane leaves the lead in control; Take over in the header: send refused, wait answers taken_over; Hand back.
            var lifeEnvironment = EnvironmentOf(lifePane, lifeTeam);
            var claudeHome = Path.Combine(data, "smoke-claude-home");
            var lifeTranscript = Path.Combine(claudeHome, "projects", "smoke", lifeSession + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(lifeTranscript)!);
            lifePane.UpdateIdentity(lifePane.Descriptor with { HistoryDirectory = claudeHome });
            var firstNonce = TeamIds.NewNonce();
            var firstTurn = lifeTeam.Turns!.Begin(new TurnExpectation(firstNonce));
            await lifePane.Terminal!.WriteAsync("STATUS:state=working\r");
            var lifeWorked = await EventuallyAsync(() => lifeTeam.Turns.State == ChildState.Working);
            File.WriteAllLines(lifeTranscript,
            [
                ClaudeTyped(TeamText.FollowUp("Claude Code (lead)", "First fixture task.", firstNonce)).TrimEnd(),
                new JsonObject
                {
                    ["type"] = "assistant",
                    ["message"] = new JsonObject { ["id"] = "msg_first", ["role"] = "assistant", ["model"] = "claude-fixture", ["stop_reason"] = "end_turn", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Fixture reply one." }) }
                }.ToJsonString()
            ]);
            var stop = await RunSicAsync(lifeEnvironment, new JsonObject
            {
                ["session_id"] = lifeSession, ["hook_event_name"] = "Stop", ["transcript_path"] = lifeTranscript, ["last_assistant_message"] = TeamSmokeInjected
            }.ToJsonString(), "hook", "stop");
            var firstAnswer = Json((await RunSicAsync(leadEnvironment, null, "wait", PaneName(lifePane), firstTurn, "--timeout", "5")).Output);
            var roundTrip = lifeWorked && stop.Exit == 0 && firstAnswer is not null && Str(firstAnswer, "status") == WaitAnswer.Done && Str(firstAnswer, "reply") == "Fixture reply one."
                && Str(firstAnswer, "model") == "claude-fixture";
            await CheckTeamControlMenuAsync(lead, null);
            await CheckTeamControlMenuAsync(lifePane, lifeTeam.Turns);
            // Navigation takes control without making an untouched pane pinnable. Hand-back alone submits nothing.
            await lifePane.Terminal.PressKeyAsync("ArrowUp");
            var arrow = await EventuallyAsync(() => lifePane.UserInput.Count == 1 && lifeTeam.Turns.Control == ChildControl.User) && !lifePane.TypedInto;
            await lifePane.Terminal.PressKeyAsync("Escape");
            var escape = await EventuallyAsync(() => lifePane.UserInput.Count == 2) && !lifePane.TypedInto;
            await lifePane.Terminal.PressKeyAsync("a");
            var letter = await EventuallyAsync(() => lifePane.UserInput.Count == 3 && lifePane.TypedInto);
            await lifePane.Terminal.WriteAsync("\r");
            lifePane.ClickTeamControl();
            if (!arrow || !escape || !letter || !await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.Lead))
                throw new InvalidOperationException($"Key input or hand-back failed: arrow={arrow} escape={escape} letter={letter} count={lifePane.UserInput.Count}.");
            // A click while a message rests before its Enter takes the sub-agent over, and the message is not sent.
            await lifePane.Terminal.RenderAsync("\u001b[?1002h\u001b[?1006h");
            // The first click after another terminal had the keyboard is for focus alone, and holds nothing. This one has it first, so that it loses it.
            lifePane.Chosen = true;
            await lifePane.Terminal.FocusInputAsync();
            await WaitForAsync(async () => lifePane.Terminal.HasFocus && (await lifePane.Terminal.ReadCursorAsync()).Focused);
            await lead.Terminal!.FocusInputAsync();
            await WaitForAsync(async () => !lifePane.Terminal.HasFocus && !(await lifePane.Terminal.ReadCursorAsync()).Focused);
            await lifePane.Terminal.PointerAsync("click");
            await WaitForAsync(async () => lifePane.Terminal.HasFocus && (await lifePane.Terminal.ReadCursorAsync()).Focused);
            await Task.Delay(300);
            var focusHeld = lifeTeam.ClickedAt is not null;
            _sendEnterPause = async () =>
            {
                await lifePane.Terminal!.PointerAsync("click");
                await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.User);
            };
            string clickedSend;
            try { clickedSend = await Refused(leadEnvironment, "send", PaneName(lifePane), "Clicked meanwhile."); }
            finally { _sendEnterPause = null; }
            var clickTook = clickedSend == TeamRefusal.TakenOver && lifeTeam.Turns.Control == ChildControl.User;
            await lifePane.Terminal.WriteAsync("\r");
            lifePane.ClickTeamControl();
            clickTook &= await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.Lead);
            // A click in the idle sub-agent leaves it with its lead, and the next message waits until the clicks have rested.
            lifeTeam.ClickedAt = null;
            lifePane.Chosen = true;
            await lifePane.Terminal.FocusInputAsync();
            await lifePane.Terminal.PointerAsync("click");
            await lifePane.Terminal.PointerAsync("click");
            var clickLeft = await EventuallyAsync(() => lifeTeam.ClickedAt is not null) && lifeTeam.Turns.Control == ChildControl.Lead;
            var turnsBefore = lifeTeam.Turns.Turns.Count;
            var waiting = RunSicWithinAsync(TeamPolicy.LongestClickWait + TimeSpan.FromSeconds(10), leadEnvironment, null, "send", PaneName(lifePane), "A second fixture task.");
            var sendHeld = await SmokeWait.StaysPendingAsync(waiting, TimeSpan.FromSeconds(3)) && lifeTeam.Sending == 1 && lifeTeam.SendStep == SendStep.None && lifeTeam.Turns.Turns.Count == turnsBefore;
            var sent = Json((await waiting).Output);
            await lifePane.Terminal.RenderAsync("\u001b[?1002l\u001b[?1006l");
            if (focusHeld || !clickTook || !clickLeft || !sendHeld)
                throw new InvalidOperationException($"A click did not take over during a send, or hold one, as expected: focusing click held={focusHeld} during={clickTook} ('{clickedSend}') idle={clickLeft} held={sendHeld} control={lifeTeam.Turns.Control}.");
            var secondTurn = Str(sent, "turn");
            await lifePane.Terminal.WriteAsync("STATUS:state=working\r");
            await lifePane.Terminal.WriteAsync("STATUS:state=blocked:kind=question\r");
            var asked = secondTurn is not null && await EventuallyAsync(() => lifeTeam.Turns.State == ChildState.Blocked && lifePane.TeamShown.Waiting == TeamCommsLog.WaitingLabel(_preferences.TeamUserName));
            var typed = 0;
            void Typed(SessionPane _, InputSource __, string ___, UserKey ____) => typed++;
            lifePane.UserTyped += Typed;
            await lifePane.Terminal.PressKeyAsync("Enter");
            var assisted = await EventuallyAsync(() => typed > 0) && lifeTeam.Turns.Control == ChildControl.Lead && lifeTeam.Turns.Current?.Id == secondTurn;
            lifePane.UserTyped -= Typed;
            await lifePane.Terminal.WriteAsync("STATUS:state=working\r");
            assisted &= await EventuallyAsync(() => lifeTeam.Turns.State == ChildState.Working);
            lifePane.ClickTeamControl();
            var takenOver = await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.User && lifePane.TeamShown.Control == "Hand back");
            var takenSend = await Refused(leadEnvironment, "send", PaneName(lifePane), "Carry on.");
            var takenWait = secondTurn is null ? null : Json((await RunSicAsync(leadEnvironment, null, "wait", PaneName(lifePane), secondTurn, "--timeout", "2")).Output);
            lifePane.ClickTeamControl();
            var handedBack = await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.Lead && lifePane.TeamShown.Control == "Take over");
            // A cursor reply proves xterm has parsed the bracketed paste switch. Only the unsent draft takes control.
            var beforePaste = lifePane.UserInput.Count;
            var cursorReply = false;
            var focusReport = false;
            var bracketed = false;
            void ObserveInput(TerminalInput input)
            {
                if (input.Data.EndsWith('R')) cursorReply = true;
                if (input.Data is "\u001b[I" or "\u001b[O") focusReport = true;
                if (input.Data == "\u001b[200~unsent draft\u001b[201~") bracketed = true;
            }
            lifePane.Terminal.Input += ObserveInput;
            lifePane.Chosen = true;
            await lifePane.Terminal.FocusInputAsync();
            await lifePane.Terminal.RenderAsync("\u001b[?1004h\u001b[?2004h\u001b[6n");
            var replyIgnored = await EventuallyAsync(() => cursorReply && focusReport) && lifePane.UserInput.Count == beforePaste && lifeTeam.Turns.Control == ChildControl.Lead;
            await lifePane.PasteTextAsync("unsent draft");
            var pasteTookOver = await EventuallyAsync(() => bracketed && lifePane.UserInput.Count == beforePaste + 1 && lifeTeam.Turns.Control == ChildControl.User);
            lifePane.Terminal.Input -= ObserveInput;
            var read = await RunSicAsync(leadEnvironment, null, "read", PaneName(lifePane));
            var readAgain = await RunSicAsync(leadEnvironment, null, "read", PaneName(lifePane));
            var readNoted = read.Exit == 0 && readAgain.Exit == 0 && _comms.Of(leadId).Count(entry => entry.Kind == CommsKind.Read && entry.ChildId == lifePane.Descriptor.Id) == 1;
            lifePane.ClickTeamControl();
            if (!await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.Lead))
                throw new InvalidOperationException("The pasted pane did not return to its lead.");
            var fileDrop = new Windows.ApplicationModel.DataTransfer.DataPackage();
            fileDrop.SetStorageItems([await Windows.Storage.StorageFile.GetFileFromPathAsync(Environment.ProcessPath!)]);
            await lifePane.Terminal.OnDropAsync(fileDrop.GetView());
            if (!await EventuallyAsync(() => lifePane.UserInput.Count == beforePaste + 2 && lifeTeam.Turns.Control == ChildControl.User))
                throw new InvalidOperationException("A Windows file drop did not count once and take control.");
            lifePane.ClickTeamControl();
            if (!await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.Lead))
                throw new InvalidOperationException("The dropped pane did not return to its lead.");
            await CheckTeamPointerAsync(lifePane.Terminal!, lead, null);
            await CheckTeamPointerAsync(lead.Terminal!, lifePane, lifeTeam.Turns);
            // A marked turn of Claude Code's: taken over before its reply, finished while the user has it, handed back; the reply to
            // its own request, read from its transcript (a fixture in the pane's history folder), still reaches the lead.
            var markedNonce = TeamIds.NewNonce();
            File.WriteAllText(lifeTranscript, new JsonObject { ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = TeamText.FollowUp("Claude Code (lead)", "A marked fixture task.", markedNonce) } }.ToJsonString() + "\n");
            var markedTurn = lifeTeam.Turns.Begin(new TurnExpectation(markedNonce));
            await lifePane.Terminal.WriteAsync("STATUS:state=working\r");
            await EventuallyAsync(() => lifeTeam.Turns.State == ChildState.Working);
            lifePane.ClickTeamControl();
            var markedTaken = await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.User);
            File.AppendAllText(lifeTranscript, new JsonObject
            {
                ["type"] = "assistant",
                ["message"] = new JsonObject { ["id"] = "msg_marked", ["role"] = "assistant", ["model"] = "claude-fixture", ["stop_reason"] = "end_turn", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Marked fixture reply." }) }
            }.ToJsonString() + "\n");
            // No keyboard submission during this takeover. An extra transcript prompt must not be attributed to the user.
            File.AppendAllText(lifeTranscript, new JsonObject
            {
                ["type"] = "user", ["timestamp"] = DateTimeOffset.UtcNow,
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = TeamSmokeInjected }
            }.ToJsonString() + "\n");
            var markedStop = await RunSicAsync(lifeEnvironment, new JsonObject { ["session_id"] = lifeSession, ["hook_event_name"] = "Stop", ["transcript_path"] = lifeTranscript, ["last_assistant_message"] = "Marked fixture reply." }.ToJsonString(), "hook", "stop");
            lifePane.ClickTeamControl();
            var markedBack = Json((await RunSicAsync(leadEnvironment, null, "wait", PaneName(lifePane), markedTurn, "--timeout", "5")).Output);
            if (!markedTaken || markedStop.Exit != 0 || Str(markedBack, "status") != WaitAnswer.Done || Str(markedBack, "reply") != "Marked fixture reply."
                || Str(markedBack, "takeover") != TurnTakeover.Assisted || markedBack?["user_messages"] is not null)
                throw new InvalidOperationException($"A marked Claude Code turn's reply did not reach the lead after a hand-back: taken={markedTaken} stop={markedStop.Exit} '{markedBack?.ToJsonString()}'.");
            // Taken over, interrupted with Escape mid-tool, handed back: no Stop fires, and the transcript's interrupt alone ends it.
            string ClaudeTyped(string text) => new JsonObject { ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = text } }.ToJsonString() + "\n";
            var cutNonce = TeamIds.NewNonce();
            File.AppendAllText(lifeTranscript, ClaudeTyped(TeamText.FollowUp("Claude Code (lead)", "A task cut off mid-tool.", cutNonce)));
            var cutTurn = lifeTeam.Turns.Begin(new TurnExpectation(cutNonce));
            await lifePane.Terminal.WriteAsync("STATUS:state=working\r");
            await EventuallyAsync(() => lifeTeam.Turns.State == ChildState.Working);
            lifePane.ClickTeamControl();
            var cutTaken = await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.User);
            File.AppendAllText(lifeTranscript, new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = "toolu_cut" }, new JsonObject { ["type"] = "text", ["text"] = "[Request interrupted by user for tool use]" }) }
            }.ToJsonString() + "\n");
            lifePane.ClickTeamControl();
            var cutBack = Json((await RunSicAsync(leadEnvironment, null, "wait", PaneName(lifePane), cutTurn, "--timeout", "5")).Output);
            if (!cutTaken || Str(cutBack, "status") != WaitAnswer.Interrupted)
                throw new InvalidOperationException($"A marked turn interrupted while taken over, with no Stop, did not end after the hand-back: taken={cutTaken} '{cutBack?.ToJsonString()}'.");
            // Answered while taken over, then a request of the user's own stopped at the usage limit, with no times in the transcript:
            // a stop at the limit during a takeover is final, so the turn ends at quota, and the sub-agent stays stopped (no Stop
            // after the limit shows it got past it), so a send is refused.
            var limitNonce = TeamIds.NewNonce();
            File.AppendAllText(lifeTranscript, ClaudeTyped(TeamText.FollowUp("Claude Code (lead)", "A task answered before the limit.", limitNonce)));
            var limitTurn = lifeTeam.Turns.Begin(new TurnExpectation(limitNonce));
            await lifePane.Terminal.WriteAsync("STATUS:state=working\r");
            await EventuallyAsync(() => lifeTeam.Turns.State == ChildState.Working);
            lifePane.ClickTeamControl();
            var limitTaken = await EventuallyAsync(() => lifeTeam.Turns.Control == ChildControl.User);
            File.AppendAllText(lifeTranscript, new JsonObject
            {
                ["type"] = "assistant",
                ["message"] = new JsonObject { ["id"] = "msg_before_limit", ["role"] = "assistant", ["model"] = "claude-fixture", ["stop_reason"] = "end_turn", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Answered before the limit." }) }
            }.ToJsonString() + "\n" + ClaudeTyped("A request of the user's own."));
            var limitHook = await RunSicAsync(lifeEnvironment, new JsonObject { ["session_id"] = lifeSession, ["hook_event_name"] = "StopFailure", ["error"] = "rate_limit" }.ToJsonString(), "hook", "stop-failure");
            lifePane.ClickTeamControl();
            var limitBack = Json((await RunSicAsync(leadEnvironment, null, "wait", PaneName(lifePane), limitTurn, "--timeout", "5")).Output);
            var limitSend = await Refused(leadEnvironment, "send", PaneName(lifePane), "After the limit.");
            if (!limitTaken || limitHook.Exit != 0 || Str(limitBack, "status") != WaitAnswer.Quota || lifeTeam.Turns.State != ChildState.Quota || limitSend != TeamRefusal.QuotaStopped)
                throw new InvalidOperationException($"A usage-limit stop during a takeover did not end the turn at quota and hold the sub-agent: send={limitSend} taken={limitTaken} hook={limitHook.Exit} '{limitBack?.ToJsonString()}'.");
            var lifecycle = roundTrip && asked && assisted && takenOver && takenSend == TeamRefusal.TakenOver && Str(takenWait, "status") == WaitAnswer.TakenOver
                && handedBack && replyIgnored && pasteTookOver && readNoted;
            // Worktrees in the scratch repository made above: closing a sub-agent whose worktree is clean removes it and its branch;
            // a dirty one is kept.
            // Made as a spawn makes them: in the data folder, each with its record.
            Task<TeamWorktree> MakeTree(string role, string summary) => Task.Run(() => MakeWorktree(TeamWorktrees.Place.Durable(_options.DataDirectory), repo, role, summary, leadId!, Guid.NewGuid().ToString("N"), _ => false));
            List<WorktreeEntry> Inventory() => [.. WorktreeInventory.List(_options.DataDirectory, Path.GetTempPath()).Entries];
            var cleanTree = await MakeTree("Clean worker", "smoke clean");
            worktrees.Add(cleanTree);
            var dirtyTree = await MakeTree("Dirty worker", "smoke dirty");
            worktrees.Add(dirtyTree);
            var treesListed = await Task.Run(() => new[] { cleanTree, dirtyTree }.All(tree => TeamWorktrees.IsUnderRoot(tree.WorktreePath, TeamWorktrees.DurableRoot(_options.DataDirectory))
                && Inventory().Any(entry => entry.Path == tree.WorktreePath && entry.Location == WorktreeLocation.Durable && entry.Record?.BaseCommit == tree.BaseCommit)));
            worktreeHost = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams smoke · worktrees", [Fixture("clean worktree")]), select: false);
            var cleanPane = worktreeHost.Panes[0];
            var dirtyPane = AddPane(worktreeHost, Fixture("dirty worktree"), cleanPane, PaneSplit.Columns);
            Child(cleanPane, "claude", "Clean worker", cleanTree);
            Child(dirtyPane, "claude", "Dirty worker", dirtyTree);
            await File.WriteAllTextAsync(Path.Combine(dirtyTree.WorktreePath, "work.txt"), "Not committed.\n");
            var cleanClosed = Json((await RunSicAsync(leadEnvironment, null, "close", PaneName(cleanPane))).Output);
            var dirtyClosed = Json((await RunSicAsync(leadEnvironment, null, "close", PaneName(dirtyPane))).Output);
            var treesLeft = await Task.Run(Inventory);
            var dirtyEntry = treesLeft.FirstOrDefault(entry => entry.Path == dirtyTree.WorktreePath);
            var dirtyStatus = dirtyEntry is null ? null : await Task.Run(() => WorktreeInventory.Probe(dirtyEntry, _options.DataDirectory, Path.GetTempPath()));
            // The removed one's record went with it; the kept one is listed with its file.
            var treesTold = treesListed && treesLeft.All(entry => entry.Path != cleanTree.WorktreePath) && dirtyStatus is { Changes: { Tracked: 0, Untracked: 1 }, Commits: 0 };
            var worktreesTornDown = repoMade && treesTold && Bool(cleanClosed, "closed") == true && Bool(cleanClosed, "worktree_removed") == true && !Directory.Exists(cleanTree.WorktreePath)
                && Bool(dirtyClosed, "closed") == true && Bool(dirtyClosed, "worktree_removed") == false && File.Exists(Path.Combine(dirtyTree.WorktreePath, "work.txt"))
                && _comms.Of(leadId).All(entry => entry.Kind != CommsKind.Worktree || entry.Detail != cleanTree.WorktreePath) && _comms.Of(leadId).Any(entry => entry.Kind == CommsKind.Worktree && entry.Detail == dirtyTree.WorktreePath);
            // Rebuild the lead launch for a new session in the same fixture pane.
            if (!leadTeam.Confirmed || !leadTeam.Conversation.AllowRest) throw new InvalidOperationException("The fixture lost consent before relaunch.");
            LeadArguments(lead, claude, out _);
            if (_paneTeams[leadId] is not { Confirmed: false, ApprovedTier: null, Conversation.AllowRest: false }
                || !leadTeam.TokenLifetime.IsCancellationRequested || TeamCallerOf(leadId, leadTeam.Token) is not null)
                throw new InvalidOperationException("A new conversation kept consent or accepted its previous token.");
            // The lead closes: its sub-agents are orphans, their roles muted in their headers, and the team's lines stay while they are
            // open; they go with the last of its panes.
            var lifeId = lifePane.Descriptor.Id;
            await ClosePaneAsync(teamHost, lead, decided: true);
            var orphaned = await EventuallyAsync(() => PaneById(leadId) is null && _orphans.ContainsKey(lifeId) && !_paneTeams.ContainsKey(lifeId)
                && lifePane.TeamRoleGiven == "Lifecycle" && lifePane.TeamShown.Role.EndsWith(TeamRejoin.NotJoined, StringComparison.Ordinal) && lifePane.SpineShown.Spine == SpineState.Orphaned) && _comms.Has(leadId);
            var orphanDetail = $"lead gone={PaneById(leadId) is null} orphan={_orphans.ContainsKey(lifeId)} detached={!_paneTeams.ContainsKey(lifeId)} role='{lifePane.TeamShown.Role}' "
                + $"spine={lifePane.SpineShown.Spine} lines kept={_comms.Has(leadId)}";
            await CloseTabAsync(teamHost.Item, decided: true);
            var commsForgotten = await EventuallyAsync(() => !_open.ContainsKey(teamHost.Item) && !_comms.Has(leadId) && !_orphans.ContainsKey(lifeId));
            var teamLifecycleAndWorktree = lifecycle && worktreesTornDown && orphaned && commsForgotten;
            if (!teamLifecycleAndWorktree)
                throw new InvalidOperationException($"A sub-agent's life did not run as expected: round trip={roundTrip} ('{firstAnswer?.ToJsonString()}') asked={asked} assisted={assisted} taken over={takenOver} "
                    + $"send='{takenSend}' wait='{takenWait?.ToJsonString()}' handed back={handedBack} reply ignored={replyIgnored} bracketed={bracketed} paste takeover={pasteTookOver} read noted={readNoted} worktrees={worktreesTornDown} (repo={repoMade} listed={treesListed} told={treesTold} status={dirtyStatus} clean='{cleanClosed?.ToJsonString()}' dirty='{dirtyClosed?.ToJsonString()}') "
                    + $"orphaned={orphaned} ({orphanDetail}) forgotten={commsForgotten}.");

            // ---- teamAgyFollowerIsolation ----
            // An Antigravity sub-agent starts with its pane's id and the data folder but no pipe or token, while a Claude Code one has
            // both for its hooks; sic mcp --plugin, as Antigravity's plugin runs it there, offers no tools, gives no rules and refuses a call.
            var agyEnvironment = ChildEnvironment("team-smoke-agy", TeamIds.NewToken(), "agy");
            var claudeEnvironment = ChildEnvironment("team-smoke-claude", TeamIds.NewToken(), "claude");
            var agyVariables = agyEnvironment.GetValueOrDefault(TeamVariables.Pipe) is null && agyEnvironment.GetValueOrDefault(TeamVariables.Token) is null
                && agyEnvironment.GetValueOrDefault(TeamVariables.Pane) == "team-smoke-agy" && claudeEnvironment.GetValueOrDefault(TeamVariables.Pipe) == _teamPipe
                && claudeEnvironment.GetValueOrDefault(TeamVariables.Token) is { Length: > 0 };
            var plugin = await RunSicAsync(agyEnvironment, TeamSmokeMcpStart + "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"ls\",\"arguments\":{}}}\n", "mcp", "--plugin");
            var (pluginInstructions, pluginTools) = McpAnswers(plugin.Output);
            var pluginCall = McpReply(plugin.Output, 3);
            var pluginEmpty = plugin.Exit == 0 && pluginInstructions is null && pluginTools is { Count: 0 } && Bool(pluginCall?["result"] as JsonObject, "isError") == true;
            var teamAgyFollowerIsolation = agyVariables && pluginEmpty;
            if (!teamAgyFollowerIsolation)
                throw new InvalidOperationException($"An Antigravity sub-agent was not kept from the team's tools: variables={agyVariables} plugin={pluginEmpty} ('{plugin.Output.Trim()}' '{plugin.Error.Trim()}').");
            // ---- teamHostAutoWake ----
            var teamHostAutoWake = await CheckHostAutoWakeAsync(data) && await _smokeTimings.SectionAsync("agy-standby", () => CheckAgyAutoWakeAsync(data), held => held);
            return new TeamSmokeResult(teamPipeAndMcp, teamPolicyRefusals, teamQuotaEndToEnd, teamLifecycleAndWorktree, teamAgyFollowerIsolation, teamGrokLeadershipRefused, teamGrokFollowerIsolation, teamGrokFollowerTurn, clock.ElapsedMilliseconds, teamHostAutoWake, teamRecordKept);
        }
        catch (Exception exception) when (Record(exception)) { throw; }
        finally
        {
            try
            {
                // Teardown, every step of it required: a worktree, branch or fixture folder left behind fails the checks (unless they
                // failed already, whose error is kept and the leftovers logged).
                var problems = new List<string>();
                foreach (var host in new[] { worktreeHost, teamHost })
                    if (host is not null && _open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
                if (leadId is not null) { _paneTeams.Remove(leadId); _comms.Forget(leadId); }
                foreach (var worktree in worktrees)
                {
                    if (Directory.Exists(worktree.WorktreePath)) await TeamSmokeGitRunAsync(repo, "worktree", "remove", "--force", "--", worktree.WorktreePath);
                    if (Directory.Exists(worktree.WorktreePath)) problems.Add("worktree " + worktree.WorktreePath + " was not removed");
                    if ((await TeamSmokeGitRunAsync(repo, "rev-parse", "--verify", "--quiet", "refs/heads/" + worktree.Branch)).Ok)
                    {
                        await TeamSmokeGitRunAsync(repo, "branch", "-D", "--", worktree.Branch);
                        if ((await TeamSmokeGitRunAsync(repo, "rev-parse", "--verify", "--quiet", "refs/heads/" + worktree.Branch)).Ok) problems.Add("branch " + worktree.Branch + " was not deleted");
                    }
                }
                if (repoMadeHere && TeamSmokeDelete(repo, data) is { } leftover) problems.Add(leftover);
                if (problems.Count > 0)
                {
                    Diagnostics.Log("smoke: the SicTeams checks left " + string.Join("; ", problems));
                    if (failed is null) throw new InvalidOperationException("The SicTeams checks did not clean up after themselves: " + string.Join("; ", problems) + ".");
                }
            }
            finally
            {
                // Put back whatever the teardown did.
                _preferences.AllowAgentTeams = allowTeams;
                _preferences.TeamProfiles = savedProfiles;
                _preferences.Agents = savedAgents;
                if (selected is not null && _tabs.TabItems.Contains(selected)) _tabs.SelectedItem = selected;
                QueueCommsRefresh();
                Diagnostics.Log($"smoke: SicTeams checks took {clock.ElapsedMilliseconds} ms");
            }
        }

        bool Record(Exception exception)
        {
            failed = exception;
            return false;
        }
    }

    // A Claude Code lead in a fixture shell, with a transcript of its own and a sub-agent result it has not collected, its hooks run as Claude Code
    // runs them (sic hook lead). Off, the hook waits and ls says why. On, it ends with 2 and the message, once for that result, and the hook of the
    // turn that begins has Team Comms say it was taken. After Esc nothing wakes the lead but the user's click. Nothing is ever typed.
    private async Task<bool> CheckHostAutoWakeAsync(string data)
    {
        var (autoWake, wakeLimit) = (_preferences.TeamAutoWake, _preferences.TeamWakeLimit);
        var budgets = _preferences.TeamBudgets;
        var commsOpen = _preferences.TeamCommsOpen;
        var session = Guid.NewGuid().ToString("D");
        var home = Path.Combine(data, TeamSmokeRepoPrefix + "wake-" + Guid.NewGuid().ToString("N"));
        TabHost? host = null;
        string? leadId = null, childId = null;
        try
        {
            // The limit as it is set, not the default: ls counts from it.
            const int limit = 7;
            (_preferences.TeamAutoWake, _preferences.TeamWakeLimit) = (false, limit);
            _preferences.TeamBudgets = new(StringComparer.Ordinal);
            var transcript = Path.Combine(home, "projects", "C--wake-smoke", session + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
            void Turn(bool stopped = false) => File.AppendAllText(transcript, "{\"type\":\"user\",\"origin\":{\"kind\":\"human\"},\"timestamp\":\"" + DateTimeOffset.UtcNow.ToString("O") + "\",\"message\":{\"role\":\"user\",\"content\":\"Start the builder.\"}}\n"
                + "{\"type\":\"assistant\",\"message\":{\"id\":\"msg_wake\",\"model\":\"claude-opus-5-5\",\"role\":\"assistant\",\"stop_reason\":\"end_turn\",\"content\":[{\"type\":\"text\",\"text\":\"Started.\"}]}}\n"
                + (stopped ? "{\"type\":\"user\",\"timestamp\":\"" + DateTimeOffset.UtcNow.AddMilliseconds(5).ToString("O") + "\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"[Request interrupted by user]\"}]}}\n" : "{\"type\":\"system\",\"subtype\":\"turn_duration\",\"durationMs\":1200}\n"));

            SavedPane Fixture(string title, string history) => new(Guid.NewGuid().ToString("N"), "shell", "SicTeams smoke · " + title, data, history, title == "wake lead" ? session : null);
            host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams wake smoke", [Fixture("wake lead", home)]), select: true);
            var lead = host.Panes[0];
            var childPane = AddPane(host, Fixture("wake child", ""), lead, PaneSplit.Columns);
            foreach (var shell in new[] { lead, childPane }) await shell.StartAsync(CreateShellRequest(SmokeShellArguments, data), SmokeStart);
            foreach (var shell in new[] { lead, childPane }) await WaitForAsync(async () => (await shell.Terminal!.ReadScreenAsync()).Contains("READY"));
            leadId = lead.Descriptor.Id;
            childId = childPane.Descriptor.Id;
            var leadTeam = new PaneTeam
            {
                Token = TeamIds.NewToken(), Tool = "claude", Equipped = true, LaunchedAt = DateTimeOffset.UtcNow.AddMinutes(-1), Carrier = WakeCarrierOf(lead, "claude"),
                InputAtLaunch = lead.UserInput.Count, Tools = new TeamToolsCheck(startsOnFirstTurn: false, grace: TimeSpan.Zero)
            };
            leadTeam.Tools.Hello();
            _paneTeams[leadId] = leadTeam;
            _commsAgents[leadId] = "claude";
            ShowTeamBadges(lead);
            // Direct by its switch, as the user turns it on.
            lead.ClickDirect();
            var leadEnvironment = TeamEnvironment(leadId, leadTeam.Token);
            async Task<JsonObject?> AutoWake() => Json((await RunSicAsync(leadEnvironment, null, "ls")).Output)?["auto_wake"] as JsonObject;
            var hooks = leadTeam.Hooks!;
            // One hook, run until it ends, once SicTerm holds it.
            async Task<Task<(int Exit, string Output, string Error)>> Hook(string name, string? other = null)
            {
                var before = hooks.Current;
                var run = RunSicWithinAsync(TimeSpan.FromMinutes(2), leadEnvironment, new JsonObject { ["hook_event_name"] = name, ["session_id"] = other ?? session, ["transcript_path"] = other is null ? transcript : null }.ToJsonString(), "hook", "lead");
                if (!await EventuallyAsync(() => hooks.Current is not null && hooks.Current != before, 8000)) throw new InvalidOperationException($"The lead's {name} hook did not reach SicTerm.");
                return run;
            }
            // The turn that starts it, by which its results are this conversation's.
            var asked = await Hook("UserPromptSubmit");
            var child = AddChild(leadId, childId, "claude", Profiles.First(profile => profile.Agent == "claude"), "Wake", DateTimeOffset.UtcNow);
            _commsAgents[childId] = "claude";
            TeamChanged(childId);
            string End(string turn, string reply)
            {
                child.Turns!.StopHookFired(DateTimeOffset.UtcNow);
                if (!child.Turns.TryConfirm(turn, reply)) throw new InvalidOperationException("The wake fixture's sub-agent turn did not end.");
                return turn;
            }
            int Wakes(string detail) => _comms.Of(leadId).Count(entry => entry.Kind == CommsKind.Wake && entry.Detail == detail);
            async Task<bool> Untouched() => lead.UserInput.Count == leadTeam.InputAtLaunch && !(await lead.Terminal!.ReadScreenAsync()).Contains("SicTerm host", StringComparison.Ordinal);

            // Off: the hook waits, and ls says why.
            Turn();
            End(child.Turns!.Begin(), "Built.");
            await lead.Terminal!.WriteAsync("STATUS:state=idle\r");
            var first = await Hook("Stop");
            var quietWhileOff = await SmokeWait.StaysPendingAsync(first, TimeSpan.FromMilliseconds(3500));
            var lsOff = await AutoWake();
            var offSaid = lsOff is not null && Bool(lsOff, "on") == false && Bool(lsOff, "available") == false && Str(lsOff, "why_not") == WakeReason.Words(WakeReason.Disabled)
                && lsOff["per_hour"]?.GetValue<int>() == limit && lsOff["left_this_hour"]?.GetValue<int>() == limit;

            // On: one wake, taken as the next turn begins, and never another for the same result, which it did not collect.
            _preferences.TeamAutoWake = true;
            WakeSwitchesChanged();
            var woken = await EventuallyAsync(() => first.IsCompleted, 12000) ? await first : default;
            var sent = woken is { Exit: 2 } && woken.Error.StartsWith(LeadWaiters.NoError + WakeMessage.Ready, StringComparison.Ordinal);
            var second = await Hook("UserPromptSubmit");
            var taken = await EventuallyAsync(() => Wakes(WakeDetail.Sent) == 1, 3000);
            Turn();
            var lsOn = await AutoWake();
            var onSaid = lsOn is not null && Bool(lsOn, "available") == true && lsOn["why_not"] is null && lsOn["left_this_hour"]?.GetValue<int>() == limit - 1;
            var noRepeat = await SmokeWait.StaysPendingAsync(second, TimeSpan.FromMilliseconds(3500)) && child.Turns.Uncollected.Count == 1 && leadTeam.WakeLedger.Charges.Count == 1;

            // The status bar, the drawer open on this lead's tab, the lead at rest and its sub-agent at work again: a quiet line, with no button.
            _tabs.SelectedItem = host.Item;
            _preferences.TeamCommsOpen = true;
            var working = child.Turns.Begin();
            RenderComms();
            static bool Shown(Microsoft.UI.Xaml.UIElement element) => element.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
            bool Says(string text) { UpdateWatchBar(); return Shown(_commsDrawer) && ShownLead() == leadId && Shown(_watchRow!) && _watchText.Text == text && !Shown(_watchButton); }
            var quietBar = await EventuallyAsync(() => Says("Auto-wake on · 1 working · 1 ready"));
            var quietSaid = _watchText.Text;
            _preferences.TeamAutoWake = false;
            var offBar = Says("1 working · 1 ready");
            _preferences.TeamAutoWake = true;

            // After Esc: a new result, and nothing by itself.
            Turn(stopped: true);
            End(working, "Built again.");
            var stopped = await SmokeWait.StaysPendingAsync(second, TimeSpan.FromMilliseconds(3500)) && leadTeam.CarrierHold is { Reason: WakeReason.Stopped, Caution: true };
            await CheckHeldResultsAsync(lead, leadTeam, second);
            var third = await Hook("UserPromptSubmit");
            var untouched = await Untouched() && Wakes(WakeDetail.NotTaken) == 0;

            // A budget is set, and no reading of the plan was kept, or the usage check's before this one, which is past it: ls promises no wake. Read anew each time, so without it the next ls does.
            Turn();
            _preferences.TeamBudgets["claude"] = 50;
            var lsBudget = await AutoWake();
            _preferences.TeamBudgets.Remove("claude");
            var lsAgain = await AutoWake();
            var budgetSaid = lsBudget is not null && Bool(lsBudget, "available") == false && Str(lsBudget, "why_not") == WakeReason.Words(ClaudeStatusLine.Read(data) is null ? WakeReason.BudgetUnknown : WakeReason.Budget) && lsAgain is not null && Bool(lsAgain, "available") == true;

            // The pane goes on to another conversation: the results wait for the one that started the sub-agent.
            await CheckOtherConversationAsync(lead, leadTeam, childId, () => Hook("UserPromptSubmit", Guid.NewGuid().ToString()));
            third = await Hook("UserPromptSubmit");
            // Back in the first, the results are its own again: each wait has one.
            var left = ReadyResultsOf(leadId).Count;
            var given = (JsonObject?)await TeamCallAsync(leadId, TeamProtocol.Wait, new JsonObject { ["timeout_sec"] = 2 }, CancellationToken.None);
            var back = Str(given, "status") == WaitAnswer.Done && ReadyResultsOf(leadId).Count == left - 1 && WakeFactsOf(leadId, leadTeam, lead) is { Ready.Count: > 0, Elsewhere: null };
            CheckDirectOff(lead, leadTeam);
            await CheckCommsFollowAsync(leadId, childId);

            // A pane that closes ends its hook unseen.
            RetireWake(lead);
            var ended = await EventuallyAsync(() => third.IsCompleted, 5000) && (await third) is { Exit: 0, Error: "" };
            var ok = quietWhileOff && offSaid && sent && taken && onSaid && noRepeat && quietBar && offBar && stopped && untouched && budgetSaid && back && asked.IsCompleted && ended;
            if (!ok)
                throw new InvalidOperationException($"Host auto-wake did not run as expected: quiet while off={quietWhileOff} off said={offSaid} ({lsOff?.ToJsonString()}) sent={sent} ({woken}) taken={taken} "
                    + $"on said={onSaid} ({lsOn?.ToJsonString()}) no repeat={noRepeat} (charges={leadTeam.WakeLedger.Charges.Count}) quiet bar={quietBar} ('{quietSaid}') off bar={offBar} stopped={stopped} ({leadTeam.CarrierHold}) "
                    + $"untouched={untouched} budget={budgetSaid} ({lsBudget?.ToJsonString()} {lsAgain?.ToJsonString()}) back={back} ended={ended} comms=[{string.Join(" | ", _comms.Of(leadId).Where(entry => entry.Kind == CommsKind.Wake).Select(entry => entry.Text))}].");
            await CheckCommsFilterAsync(data, leadId, childId);
            return ok;
        }
        finally
        {
            if (host is not null && _open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            if (leadId is not null) { _paneTeams.Remove(leadId); _comms.Forget(leadId); }
            if (childId is not null) _paneTeams.Remove(childId);
            (_preferences.TeamAutoWake, _preferences.TeamWakeLimit) = (autoWake, wakeLimit);
            _preferences.TeamBudgets = budgets;
            _preferences.TeamCommsOpen = commsOpen;
            RenderComms();
            try { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Results nobody collects for a minute, the lead stopped by Esc: a row over its terminal, its tab and Team Comms say so with one button. With Direct off
    /// the row has none, and that of Team Comms goes to the lead; else the click ends <paramref name="hook"/> with the message, and all of it goes.
    /// </summary>
    private async Task CheckHeldResultsAsync(SessionPane lead, PaneTeam team, Task<(int Exit, string Output, string Error)> hook)
    {
        var id = lead.Descriptor.Id;
        var now = DateTimeOffset.UtcNow;
        // The row comes, changes and goes over both terminals' own sizes and selections.
        SessionPane[] watched = [lead, HostOf(lead)!.Panes.First(pane => pane != lead)];
        var changed = await WatchTerminalsAsync(watched, "READY");
        // As if the lead had worked until three minutes ago, with the results ready then.
        team.Held.Look([], busy: true, now.AddMinutes(-5));
        team.Held.Look([], busy: true, now.AddMinutes(-4));
        team.Held.Look(ReadyResultsOf(id).Keys, busy: false, now.AddMinutes(-3));
        LookAtHeldResults(id);
        RenderComms();
        var words = ReadyResultsOf(id).Count + " results of sub-agents ready for 1 min, not collected · ";
        var why = words + WakeReason.Words(WakeReason.Stopped);
        var said = (lead.HeldRow, lead.Session.Words, _watchText.Text, _watchButton.Content as string);
        var shown = said == ((why, HeldNotice.ResumeLead), SessionState.ResultsWaiting, why, HeldNotice.ResumeLead) && HostOf(lead) is { } host && MarkOf([.. host.Panes]) == StatusMark.NeedsYou;
        var changes = await changed();
        var rowOver = lead.NoticeRows.ActualHeight > 20;
        lead.ClickDirect();
        LookAtHeldResults(id);
        var (off, inComms) = (lead.HeldRow, _watchButton.Content as string);
        // From the sub-agent beside it, which has the keyboard: Show lead brings the lead's pane up and gives it that, and wakes nobody.
        var beside = HostOf(lead)!.Panes.First(pane => pane != lead);
        GoToPane(beside);
        var away = await EventuallyAsync(() => _activePane == beside && beside.HoldsFocus() && !lead.Terminal!.HasFocus) && ShownLead() == id && _watchButton.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
        new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(_watchButton).Invoke();
        var went = await EventuallyAsync(() => SelectedHost == HostOf(lead) && _activePane == lead && lead.Terminal!.HasFocus);
        var toLead = await SmokeWait.StaysPendingAsync(hook, TimeSpan.FromMilliseconds(700)) && off == (words + "Direct is off", (string?)null) && inComms == HeldNotice.ShowLead && away && went;
        lead.ClickDirect();
        LookAtHeldResults(id);
        lead.ClickHeld();
        var woken = await EventuallyAsync(() => hook.IsCompleted, 6000) ? await hook : default;
        var clicked = woken is { Exit: 2 } && woken.Error.StartsWith(LeadWaiters.NoError + WakeMessage.Clicked, StringComparison.Ordinal);
        LookAtHeldResults(id);
        var gone = lead.HeldRow is null && lead.Session.Words != SessionState.ResultsWaiting && _watchButton.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed;
        changes += await changed();
        var still = changes == "" && rowOver && lead.NoticeRows.ActualHeight == 0;
        foreach (var pane in watched) await pane.Terminal!.ClearSelectionAsync();
        if (!shown || !toLead || !clicked || !gone || !still)
            throw new InvalidOperationException($"Results not collected were not shown as expected: terminals as they were={still} (row over the lead={rowOver} {changes}) shown={shown} ({said}) Direct off={toLead} ({off}, {inComms}, sub-agent had the keyboard={away}, Show lead went there={went}) clicked={clicked} ({woken}) gone={gone} (row={lead.HeldRow} words='{lead.Session.Words}' hold={team.CarrierHold}).");
    }

    /// <summary>A carrier that counts what it is told, for a check of when it is.</summary>
    private sealed class CountingCarrier : IWakeCarrier
    {
        public int TakenBack { get; private set; }
        public string? Conversation => null;
        public LeadUser User => default;
        public Task<WakeHold?> HoldsAsync(CancellationToken launch) => Task.FromResult<WakeHold?>(new(WakeReason.AttendedOnly));
        public Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became) => Task.FromResult<string?>(WakeReason.AttendedOnly);
        public void TakeBack() => TakenBack++;
    }

    /// <summary>Direct off in the lead's pane, and for all in Settings, takes back what is on its way to a lead of any agent; no other switch does.</summary>
    private void CheckDirectOff(SessionPane lead, PaneTeam team)
    {
        var (id, allowed, carrier) = (lead.Descriptor.Id, _preferences.AllowAgentTeams, new CountingCarrier());
        var counted = new List<int>();
        try
        {
            _paneTeams[id] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "codex", Equipped = true, DirectOn = true, Carrier = carrier };
            WakeSwitchesChanged();
            counted.Add(carrier.TakenBack);
            lead.ClickDirect();
            counted.Add(carrier.TakenBack);
            lead.ClickDirect();
            counted.Add(carrier.TakenBack);
            _preferences.AllowAgentTeams = false;
            WakeSwitchesChanged();
            counted.Add(carrier.TakenBack);
        }
        finally
        {
            _preferences.AllowAgentTeams = allowed;
            _paneTeams[id] = team;
        }
        if (!counted.SequenceEqual([0, 1, 1, 2]) || !team.DirectOn) throw new InvalidOperationException($"Direct off did not take back what was on its way: {string.Join(", ", counted)}, Direct is on={team.DirectOn}.");
    }

    /// <summary>
    /// After /clear, by <paramref name="prompt"/>'s hook in the new conversation: its results are said to be of an earlier one in a row with no button, wake nobody, and stay. That
    /// conversation is given nothing of the sub-agent either, by any call; it may close it.
    /// </summary>
    private async Task CheckOtherConversationAsync(SessionPane lead, PaneTeam team, string childId, Func<Task<Task<(int Exit, string Output, string Error)>>> prompt)
    {
        var id = lead.Descriptor.Id;
        var ready = ReadyResultsOf(id).Count;
        var hook = await prompt();
        var now = DateTimeOffset.UtcNow;
        team.Held.Look([], busy: true, now.AddMinutes(-5));
        team.Held.Look([], busy: true, now.AddMinutes(-4));
        team.Held.Look(ReadyResultsOf(id).Keys, busy: false, now.AddMinutes(-3));
        LookAtHeldResults(id);
        var row = lead.HeldRow;
        var quiet = await SmokeWait.StaysPendingAsync(hook, TimeSpan.FromMilliseconds(1500)) && ReadyResultsOf(id).Count == ready;
        if (ready == 0 || !quiet || row is not { } shown || !shown.Item1.EndsWith(WakeReason.Words(WakeReason.OtherConversation), StringComparison.Ordinal) || shown.Item2 is not null)
            throw new InvalidOperationException($"Results of an earlier conversation were not held as expected: ready={ready} quiet={quiet} row={row} hold={team.CarrierHold}.");
        var pane = TeamPaneName(childId);
        var turn = _paneTeams[childId].Turns!.PendingTurns[0].Turn.Id;
        var answers = new List<string>();
        foreach (var (method, parameters) in new (string, JsonObject)[]
        {
            (TeamProtocol.Wait, new() { ["timeout_sec"] = 1 }), (TeamProtocol.Wait, new() { ["panes"] = new JsonArray(pane), ["timeout_sec"] = 1 }), (TeamProtocol.Wait, new() { ["pane"] = pane, ["turn"] = turn, ["timeout_sec"] = 1 }),
            (TeamProtocol.Read, new() { ["pane"] = pane }), (TeamProtocol.Send, new() { ["pane"] = pane, ["message"] = "Carry on.", ["text"] = "Carry on." }), (TeamProtocol.EndTurn, new() { ["pane"] = pane, ["turn"] = turn })
        })
            try { answers.Add(method + ": " + (await TeamCallAsync(id, method, parameters, CancellationToken.None))?.ToJsonString()); }
            catch (TeamRefusal refusal) { if (refusal.Reason != TeamRefusal.OtherConversation) answers.Add(method + ": " + refusal.Reason); }
        var said = Str((List(Arrived(id))["children"] as JsonArray)?.OfType<JsonObject>().SingleOrDefault(child => Str(child, "pane") == pane), "auto_wake");
        if (answers.Count > 0 || said != TeamWake.StartedElsewhere || ReadyResultsOf(id).Count != ready || OwnChild(Arrived(id), pane, TeamPolicy.Close).ChildId != childId)
            throw new InvalidOperationException($"Another conversation was not kept from a sub-agent of the one before: {string.Join("; ", answers)} ls={said} ready={ReadyResultsOf(id).Count} of {ready}.");
    }

    // Team Comms with more lines than fit: opened, and after Show details, it stands at the newest; scrolled up, a new line leaves
    // the view where it is and Jump to latest counts it; the button goes back to the end, which the next line keeps. A scroll
    // up while the newest line is still being brought into view stands. The cards are CheckCommsCards'; Jump to latest has a row of its own, or the header in a short panel. It starts docked at the
    // side, full height, whatever the layout before. At the bottom dock's least height and its default,
    // with prompts pinned and opened, the messages keep their room.
    private async Task CheckCommsFollowAsync(string leadId, string childId)
    {
        var details = _preferences.TeamCommsDetails;
        var (dock, height) = (_preferences.TeamCommsDock, _preferences.TeamCommsHeight);
        void Say(string text) => _comms.Add(leadId, CommsKind.Message, childId, "Wake", text, turn: "turn_smoke", via: "typed line");
        bool AtEnd() => _commsScroll.ScrollableHeight > 200 && _commsScroll.ScrollableHeight - _commsScroll.VerticalOffset <= 1
            && _commsJump.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed;
        try
        {
            _preferences.TeamCommsOpen = false;
            _preferences.TeamCommsDock = "right";
            RenderComms();
            for (var line = 1; line <= 40; line++) Say("Fixture line " + line + ".");
            _preferences.TeamCommsOpen = true;
            RenderComms();
            var opened = await EventuallyAsync(AtEnd);
            _preferences.TeamCommsDetails = !details;
            RenderComms();
            var toggled = await EventuallyAsync(AtEnd);
            CheckCommsCards(leadId, childId);
            _preferences.TeamCommsDetails = !details;
            RenderComms();
            JumpToLatest();
            var branded = await EventuallyAsync(AtEnd);
            // Looks for the newest line are under way as the view goes up: they end, and it stays up past the time they would take.
            FollowCommsEnd();
            var placing = _commsSettle?.IsRunning == true;
            _commsScroll.ChangeView(null, 0, null, disableAnimation: true);
            var left = await EventuallyAsync(() => !_commsFollow.Following && _commsJump.Visibility == Microsoft.UI.Xaml.Visibility.Visible && _commsScroll.VerticalOffset <= 1);
            await Task.Delay(TimeSpan.FromMilliseconds(30 * CommsSettleTries + 150));
            left &= placing && _commsScroll.VerticalOffset <= 1 && _commsSettle?.IsRunning != true && _commsSettleView is null;
            bool Apart(bool isShort) => _commsShort == isShort && Microsoft.UI.Xaml.Controls.Grid.GetRow(_commsScroll) == CommsLinesRow
                && (isShort ? _commsHeader.Children.Contains(_commsJump) : _commsDrawer.Children.Contains(_commsJump) && Microsoft.UI.Xaml.Controls.Grid.GetRow(_commsJump) == CommsJumpRow);
            var apart = Apart(isShort: false);
            Say("Fixture line while reading.");
            var counted = await EventuallyAsync(() => _commsJump.Content as string == "↓ Jump to latest · 1 new") && _commsScroll.VerticalOffset <= 1;
            new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(_commsJump).Invoke();
            var jumped = await EventuallyAsync(AtEnd) && _commsFollow is { Following: true, Unseen: 0 };
            var extent = _commsScroll.ScrollableHeight;
            Say("Fixture line while following.");
            var followed = await EventuallyAsync(() => _commsScroll.ScrollableHeight > extent && AtEnd());
            // Three prompts pinned and opened, drawn straight from one that waits, at the bottom.
            var turns = _paneTeams[childId].Turns!;
            turns.Begin();
            turns.Reported(ProgramState.Blocked, "permission");
            _preferences.TeamCommsDock = "bottom";
            var feeds = new List<string>();
            var roomy = true;
            foreach (var size in new[] { CommsMinHeight, CommsDefaultHeight })
            {
                _preferences.TeamCommsHeight = size;
                RenderComms();
                roomy &= await EventuallyAsync(() =>
                {
                    if (_comms.Of(leadId).LastOrDefault(entry => entry.Kind == CommsKind.Blocked) is not { } prompt) return false;
                    _commsPinnedAll = true;
                    RenderCommsPinned([prompt, prompt, prompt]);
                    _commsDrawer.UpdateLayout();
                    return Math.Abs(_commsDrawer.ActualHeight - size) < 1 && _commsPinnedBar.ActualHeight >= 28 && _commsScroll.ViewportHeight >= 48;
                });
                apart &= Apart(isShort: size == CommsMinHeight);
                feeds.Add($"{size}: panel={_commsDrawer.ActualHeight:0} pinned={_commsPinnedBar.ActualHeight:0} messages={_commsScroll.ViewportHeight:0}");
            }
            if (!(opened && toggled && branded && left && apart && counted && jumped && followed && roomy))
                throw new InvalidOperationException($"Team Comms did not follow its newest line as expected: opened={opened} toggled={toggled} branded={branded} left={left} (placing={placing}) apart={apart} counted={counted} "
                    + $"jumped={jumped} followed={followed} roomy={roomy} ({string.Join("; ", feeds)}) (offset={_commsScroll.VerticalOffset:0} of {_commsScroll.ScrollableHeight:0}, view={_commsScroll.ViewportHeight:0}, jump='{_commsJump.Content}').");
        }
        finally
        {
            _preferences.TeamCommsDetails = details;
            (_preferences.TeamCommsDock, _preferences.TeamCommsHeight) = (dock, height);
            RenderComms();
        }
    }

    // Team Comms' cards. The lead's icon is at the left and the arrow says which way a message went; without Show details a card is its
    // header and its summary, a reply's verdict in its ink, and a wake the lead took is neither shown nor news. Show more opens the whole
    // message as Markdown with the sub-agent's agent, model and effort under it. Show details puts these and the route on every card, and
    // opens none. A kept worktree is one line without its folder, which Copy path has.
    private void CheckCommsCards(string leadId, string childId)
    {
        var step = "";
        void Must(bool held, string what) { if (!held) throw new InvalidOperationException("A card of Team Comms is not as expected at " + step + ": " + what + "."); }
        Grid Last() => _commsList.Children.OfType<Grid>().Last();
        static UIElementCollection Route(Grid card) => ((Grid)card.Children[0]).Children.OfType<RouteRow>().Single().Children;
        static StackPanel Body(Grid card) => card.Children.OfType<StackPanel>().Single();
        static StackPanel Foot(Grid card) => (StackPanel)Body(card).Children[^1];
        static void Click(Grid card) => new Microsoft.UI.Xaml.Automation.Peers.HyperlinkButtonAutomationPeer((HyperlinkButton)Foot(card).Children[0]).Invoke();
        static string Named(UIElement element) => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(element);
        var agent = TeamAgentName("claude");

        step = "a follow-up";
        _preferences.TeamCommsDetails = false;
        RenderComms();
        var card = Last();
        Must(Route(card) is [Border { Opacity: 1 }, TextBlock { Text: "→" }, Border { Opacity: 1 }, TextBlock { Text: "Wake" }], "its route is not the lead's icon, an arrow, the sub-agent's icon and its role");
        Must(card.Children.Count == 2 && Body(card).Children is [TextBlock { Text: "Fixture line 40." }], "it is more than its header and its text");
        Must(ReferenceEquals(card.Background, _theme.Transparent) && Named(card).Contains(" sent a message to Wake, ", StringComparison.Ordinal), "it is filled, or its name does not say who wrote to whom");
        var sent = _comms.Of(leadId).Where(entry => entry is { Kind: CommsKind.Wake, Detail: WakeDetail.Sent }).Select(entry => entry.Id).ToHashSet();
        bool WakesDrawn() => _commsList.Children.OfType<FrameworkElement>().Any(line => line.Tag is long id && sent.Contains(id));
        Must(!WakesDrawn(), "a wake that was taken is shown");

        step = "a reply";
        _comms.Add(leadId, CommsKind.Reply, childId, "Wake", "**Approved.** It holds.\n\n```\ncode\n```\n\n## Open\n\n- The live smoke", turn: "turn_smoke", via: "transcript");
        RenderComms();
        card = Last();
        Must(Route(card) is [Border, TextBlock { Text: "←" } arrow, Border, TextBlock { Text: "Wake", FontWeight.Weight: 600 }] && ReferenceEquals(arrow.Foreground, _theme.PanelAccent) && ReferenceEquals(card.Background, _theme.Layer),
            "its arrow does not point at the lead, or it is not filled");
        Must(Named(card).StartsWith("Wake replied to ", StringComparison.Ordinal), "its name does not say who replied");
        Must(card.Children.Count == 2 && Body(card).Children[0] is TextBlock brief && brief.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().ToList() is [{ Text: "Approved" } verdict, { Text: ". It holds." }] && ReferenceEquals(verdict.Foreground, _theme.SuccessInk),
            "its summary or its verdict's ink is another");
        Must(Foot(card).Children is [HyperlinkButton { Content: "Show more" }, TextBlock { Text: "· open items" }], "it offers no more, or does not say that something is open");

        step = "Show more";
        Click(card);
        card = Last();
        Must(Body(card).Children is [StackPanel { Children.Count: 4 }, TextBlock about, StackPanel] && about.Text.StartsWith(agent, StringComparison.Ordinal), "it is not the whole reply with its agent under it");
        Must(Foot(card).Children is [HyperlinkButton { Content: "Show less" }], "it cannot be closed");
        Click(card);
        Must(Foot(Last()).Children.Count == 2, "it did not close");

        // Fewer characters than a line holds, and more parts than a view draws.
        step = "a message of very many parts";
        var many = new CommsEntry(-1, DateTimeOffset.UtcNow, CommsKind.Reply, childId, "Wake", string.Concat(Enumerable.Repeat("- a\n", 1600))) { Brief = new CommsSummary("a", true) };
        _commsOpened.Toggle(many.Id);
        var parts = Body(MessageCard(many, "claude", "", null)).Children;
        _commsOpened.Toggle(many.Id);
        Must(!many.IsCut && parts is [StackPanel, TextBlock { Text: "Only part of it is shown. Copy has all of it." }, StackPanel], "it does not say that only part of it is shown");

        step = "Show details";
        _preferences.TeamCommsDetails = true;
        RenderComms();
        card = Last();
        Must(card.Children.Count == 4 && card.Children.OfType<TextBlock>().ToList() is [var model, var tags] && model.Text.StartsWith(agent, StringComparison.Ordinal) && tags.Text.Contains("turn_smoke · transcript", StringComparison.Ordinal),
            "the agent or the route is missing");
        Must(Body(card).Children[0] is TextBlock, "it opened the message");
        Must(sent.Count == 0 || WakesDrawn(), "a wake that was taken is not shown");

        step = "a wake that was taken";
        _preferences.TeamCommsDetails = false;
        var (unseen, dot) = (_commsUnseen.ToArray(), _commsUnreadDot.Visibility);
        _commsUnseen.Clear(); _commsUnreadDot.Visibility = Visibility.Collapsed;
        OnCommsAdded("another lead", new CommsEntry(0, DateTimeOffset.UtcNow, CommsKind.Wake, "another lead", "", "Wake sent · 1 result", Detail: WakeDetail.Sent));
        Must(_commsUnseen.Count == 0 && _commsUnreadDot.Visibility == Visibility.Collapsed, "it lit the dot");
        OnCommsAdded("another lead", new CommsEntry(0, DateTimeOffset.UtcNow, CommsKind.Wake, "another lead", "", "Results wait.", Detail: WakeDetail.Held));
        Must(_commsUnseen.Contains("another lead") && _commsUnreadDot.Visibility == Visibility.Visible, "one that is held did not");
        _commsUnseen.Clear(); _commsUnseen.UnionWith(unseen); _commsUnreadDot.Visibility = dot;

        step = "a kept worktree";
        const string folder = @"C:\worktrees\wake";
        var kept = (Grid)NoteCard(new CommsEntry(0, DateTimeOffset.UtcNow, CommsKind.Worktree, childId, "Wake", TeamCommsLog.WorktreeKeptWords("Wake", "uncommitted changes remain", folder), Detail: folder), latest: false);
        Must(kept.Children.OfType<TextBlock>().First() is { Text: "Wake's worktree kept · uncommitted changes remain", TextWrapping: TextWrapping.NoWrap } && kept.Children.OfType<Button>().Single() is var copy && Named(copy) == "Copy path",
            "it is not one line with Copy path");
    }

    // Team Comms' roster and its filter, on a narrow side panel with more sub-agents than fit, one of them failed and one waiting on a
    // prompt: those two stay on the roster and "+N" opens it in place. A chip's click shows its sub-agent's lines alone, the newest in
    // view, with the other's prompt still pinned; the chip is filled, keeps the keyboard and never goes behind "+N". The bar under the
    // roster keeps both its buttons in a narrow panel, goes to the header of a short one, where they stay whole beside Jump to latest
    // however narrow it is, and ✕ shows every line again. The sub-agent's pane closing does so too. Opened in a low panel, the roster
    // scrolls, with Show less and the messages in view, a prompt too; without the room it is a menu, as in a short one. A low
    // panel full of strips has the filter's bar in its header and the tasks folded, for the messages' sake.
    private async Task CheckCommsFilterAsync(string data, string leadId, string blockedId)
    {
        var (dock, width, height) = (_preferences.TeamCommsDock, _preferences.TeamCommsWidth, _preferences.TeamCommsHeight);
        var selected = SelectedHost?.Item;
        TabHost? extra = null;
        var ids = new List<string>();
        var step = "";
        void Must(bool held, string what) { if (!held) throw new InvalidOperationException("Team Comms' roster or filter failed at " + step + ": " + what + "."); }
        Button Chip(string id) => (Button)_commsRosterChips.Single(item => item.Id == id).Chip;
        bool OnRoster(string id) => Chip(id).Visibility == Visibility.Visible;
        static void Click(Button button) => new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).Invoke();
        bool On(UIElement element) => ReferenceEquals(CommsFocus(), element);
        Button BarButton(int index) => ((Grid)_commsFilterBar.Child).Children.OfType<Button>().ElementAt(index);
        // Whole within the drawer, and not under what stands at its right.
        bool InDrawer(FrameworkElement part)
        {
            var at = part.TransformToVisual(_commsDrawer).TransformPoint(default);
            return part.ActualWidth > 0 && at.X >= 0 && at.Y >= 0 && at.X + part.ActualWidth <= _commsDrawer.ActualWidth + 0.5 && at.Y + part.ActualHeight <= _commsDrawer.ActualHeight + 0.5;
        }
        static double LeftOf(FrameworkElement part, UIElement within) => part.TransformToVisual(within).TransformPoint(default).X;
        bool Pinned() => _commsPinnedBar.Visibility == Visibility.Visible && _commsPinned.Children.Count > 0;
        List<string> Drawn() { var all = _comms.Of(leadId).ToDictionary(entry => entry.Id, entry => entry.ChildId); return [.. _commsList.Children.OfType<FrameworkElement>().Select(card => card.Tag).OfType<long>().Select(id => all[id])]; }
        bool AtEnd() => _commsScroll.ScrollableHeight - _commsScroll.VerticalOffset <= 1 && _commsJump.Visibility == Visibility.Collapsed;
        try
        {
            SavedPane Pane(int number) => new(Guid.NewGuid().ToString("N"), "shell", "SicTeams smoke · roster " + number, data, "", null);
            extra = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams roster smoke", [Pane(1)]), select: false);
            for (var number = 2; number <= 6; number++) AddPane(extra, Pane(number), extra.Panes[^1], PaneSplit.Columns);
            foreach (var (pane, number) in extra.Panes.Select((pane, index) => (pane, index + 1)))
            {
                var id = pane.Descriptor.Id;
                ids.Add(id);
                var turns = AddChild(leadId, id, "claude", Profiles.First(profile => profile.Agent == "claude"), "Roster agent " + number, DateTimeOffset.UtcNow).Turns!;
                _commsAgents[id] = "claude";
                turns.Begin();
                turns.Reported(ProgramState.Working);
                if (number == 6) turns.ErrorFired("server_error", DateTimeOffset.UtcNow);
                for (var line = 1; line <= 12; line++) _comms.Add(leadId, CommsKind.Message, id, "Roster agent " + number, "Roster line " + line + ".");
            }
            var (chosen, failed) = (ids[3], ids[5]);
            _preferences.TeamCommsOpen = true;
            (_preferences.TeamCommsDock, _preferences.TeamCommsWidth) = ("right", CommsMinWidth);
            RenderComms();

            step = "the roster";
            Must(await EventuallyAsync(() => _commsRosterMore is not null && _commsRosterRoom.Rows > 0 && _commsDrawer.ActualWidth <= CommsMinWidth + 1), "it has no +N");
            Must(_commsRosterRoom.Rows == 1 || OnRoster(failed) && OnRoster(blockedId), "the failed or the waiting sub-agent is behind +N");
            Must(_commsRosterChips.Single(item => item.Id == failed) is { Troubled: true, Words: "Roster agent 6 · Failed" }, "the failed one is not said to be");
            Must(((StackPanel)Chip(failed).Content).Children[^1] is Microsoft.UI.Xaml.Shapes.Ellipse dot && ReferenceEquals(dot.Fill, _theme.PanelDanger), "the failed one has no danger dot");
            Must(((StackPanel)Chip(leadId).Content).Children[^1] is FontIcon { Glyph: GoGlyph }, "the lead's chip has no arrow");
            Must(_commsRosterChips.All(item => item.Chip.ContextFlyout is MenuFlyout { Items: [MenuFlyoutItem { Text: "Go to pane" }] }), "a chip's menu does not go to its pane");
            Must(PaneById(leadId)!.SpineShown.Spine == SpineState.Lead && FollowerWords(_paneTeams[failed]) == "Failed", "the lead's own roster does not say it failed");

            step = "+N";
            _commsRosterMore!.Focus(FocusState.Keyboard);
            Must(_commsRosterMore.Flyout is null, "it opens a menu");
            Click(_commsRosterMore);
            Must(await EventuallyAsync(() => _commsRosterChips.All(item => item.Chip.Visibility == Visibility.Visible) && _commsRosterMore is { } less && Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(less) == "Show less" && On(less)),
                "the roster did not open in place with the keyboard on Show less");

            step = "a chip's click";
            Chip(chosen).Focus(FocusState.Keyboard);
            var before = Chip(chosen);
            Click(before);
            Must(await EventuallyAsync(() => !ReferenceEquals(before, Chip(chosen)) && On(Chip(chosen)) && AtEnd()), "the keyboard or the newest line was lost");
            Must(ReferenceEquals(Chip(chosen).Background, _theme.AccentSoft) && _commsFilterBar.Visibility == Visibility.Visible && _commsFilterName.Text == "Roster agent 4", "the chip or the bar does not show the filter");
            Must(Drawn() is { Count: 12 } drawn && drawn.All(id => id == chosen), "lines of others are shown, or its own are not");
            Must(Pinned() && _comms.Of(leadId).Any(entry => entry.ChildId == blockedId && StillBlocked(entry, true)), "the other's waiting prompt is not pinned");
            Must(_commsStrips.Children.Contains(_commsFilterBar) && BarButton(1).TransformToVisual(_commsDrawer).TransformPoint(default).X + BarButton(1).ActualWidth <= _commsDrawer.ActualWidth, "the bar's buttons do not fit");
            _comms.Add(leadId, CommsKind.Message, ids[0], "Roster agent 1", "Another's line.");
            _comms.Add(leadId, CommsKind.Message, chosen, "Roster agent 4", "Its line.");
            Must(await EventuallyAsync(() => Drawn().Count == 13 && On(Chip(chosen)) && AtEnd()), "a new line of its own, and of another, was not taken as it should");

            step = "Show less";
            Click(_commsRosterMore!);
            Must(await EventuallyAsync(() => _commsRosterChips.Any(item => item.Chip.Visibility == Visibility.Collapsed)) && OnRoster(chosen), "the filtered sub-agent is behind +N");

            step = "a short panel";
            (_preferences.TeamCommsDock, _preferences.TeamCommsHeight) = ("bottom", CommsMinHeight);
            RenderComms();
            Must(await EventuallyAsync(() => _commsShort && _commsHeader.Children.Contains(_commsFilterBar) && _commsWhoRow.Visibility == Visibility.Collapsed && BarButton(1).ActualWidth > 0
                && Pinned() && _commsScroll.ViewportHeight >= 48), $"the bar is not in the header, or the messages lost their room ({_commsScroll.ViewportHeight:0})");

            step = "a narrow, short panel's header";
            foreach (var narrow in new[] { 560d, 400, 320, 260 })
            {
                _commsDrawer.MaxWidth = narrow;
                await EventuallyAsync(() => _commsDrawer.ActualWidth <= narrow);
                _commsScroll.ChangeView(null, 0, null, disableAnimation: true);
                Must(await EventuallyAsync(() => _commsJump.Visibility == Visibility.Visible && _commsJump.ActualWidth > 0 && InDrawer(BarButton(0)) && InDrawer(BarButton(1)) && InDrawer(_commsJump)
                    && LeftOf(BarButton(0), _commsHeader) + BarButton(0).ActualWidth <= LeftOf(BarButton(1), _commsHeader) + 0.5 && LeftOf(BarButton(1), _commsHeader) + BarButton(1).ActualWidth <= LeftOf(_commsJump, _commsHeader) + 0.5
                    && LeftOf(_commsJump, _commsHeader) + _commsJump.ActualWidth <= LeftOf(_commsDetails, _commsHeader) + 0.5),
                    $"at {narrow} Go to pane, ✕ or Jump to latest is cut (go {LeftOf(BarButton(0), _commsHeader):0}+{BarButton(0).ActualWidth:0}, ✕ {LeftOf(BarButton(1), _commsHeader):0}+{BarButton(1).ActualWidth:0}, "
                    + $"jump {LeftOf(_commsJump, _commsHeader):0}+{_commsJump.ActualWidth:0} '{_commsJump.Content}', buttons from {LeftOf(_commsDetails, _commsHeader):0})");
                JumpToLatest();
            }

            step = "a low panel full of strips";
            _commsDrawer.ClearValue(FrameworkElement.MaxWidthProperty);
            var tasksBefore = TasksOf(leadId);
            KeepTasks(leadId, new([new("t1", "Smoke one"), new("t2", "Smoke two")], 2));
            _preferences.TeamCommsHeight = 220;
            RenderComms();
            // The filter's bar and Jump to latest are in the header, the tasks folded to their counts, and the messages have room, at the end and away from it.
            bool Roomy() => !_commsShort && Math.Abs(_commsDrawer.ActualHeight - 220) < 1 && _watchRow!.Visibility == Visibility.Visible && Pinned() && _commsRosterBar.Visibility == Visibility.Visible
                && _commsTasksBar.Visibility == Visibility.Visible && _commsTasksScroll.Visibility == Visibility.Collapsed && _commsHeader.Children.Contains(_commsFilterBar) && InDrawer(BarButton(0)) && InDrawer(BarButton(1))
                && _commsScroll.ViewportHeight >= 48 && InDrawer(_commsScroll);
            string Strips() => $"drawer {_commsDrawer.ActualHeight:0}, roster {_commsRosterBar.ActualHeight:0}, status {_watchRow!.ActualHeight:0}, pinned {_commsPinnedBar.ActualHeight:0}, tasks {_commsTasksBar.ActualHeight:0}, messages {_commsScroll.ViewportHeight:0}";
            Must(await EventuallyAsync(Roomy), "the messages have no room (" + Strips() + ")");
            _commsScroll.ChangeView(null, 0, null, disableAnimation: true);
            Must(await EventuallyAsync(() => _commsJump.Visibility == Visibility.Visible && _commsHeader.Children.Contains(_commsJump) && InDrawer(_commsJump) && Roomy()), "Jump to latest takes the messages' room (" + Strips() + ")");
            JumpToLatest();
            KeepTasks(leadId, tasksBefore);

            // At the side, held to a height that a window has room for at any display scale: the dock at the bottom is capped by the window's.
            step = "a low panel";
            _preferences.TeamCommsDock = "right";
            // Low with a prompt waiting: no room to open in, so "+N" is a menu.
            _commsDrawer.MaxHeight = 260;
            RenderComms();
            Must(await EventuallyAsync(() => !_commsShort && Math.Abs(_commsDrawer.ActualHeight - 260) < 1 && Pinned() && _commsRosterMore?.Flyout is MenuFlyout), "+N is not a menu beside a prompt (" + Strips() + ")");
            // Higher: it opens, and scrolls.
            _commsDrawer.MaxHeight = 350;
            RenderComms();
            Must(await EventuallyAsync(() => Math.Abs(_commsDrawer.ActualHeight - 350) < 1 && _commsRosterMore is { Flyout: null }), "+N does not open the roster (" + Strips() + ")");
            Click(_commsRosterMore!);
            Must(await EventuallyAsync(() => _commsRosterChips.All(item => item.Chip.Visibility == Visibility.Visible) && _commsRosterScroll.ScrollableHeight > 0 && _commsRosterMore is { } less && InDrawer(less)
                && Pinned() && _commsPinnedBar.ActualHeight >= 44 && InDrawer(_commsPinnedBar) && _commsScroll.ViewportHeight >= 48 && InDrawer(_commsScroll)),
                $"the opened roster takes the panel (scrolls {_commsRosterScroll.ScrollableHeight:0}, {Strips()})");
            Click(_commsRosterMore!);
            _commsDrawer.ClearValue(FrameworkElement.MaxHeightProperty);
            _commsDrawer.MaxWidth = 260;
            _preferences.TeamCommsDock = "bottom";

            step = "a short panel with nobody waiting";
            _paneTeams[blockedId].Turns!.Reported(ProgramState.Working);
            _preferences.TeamCommsHeight = CommsMinHeight;
            RenderComms();
            Must(await EventuallyAsync(() => _commsShort && !Pinned() && _commsRosterBar.Visibility == Visibility.Visible && _commsRosterMore is { Flyout: MenuFlyout { Items.Count: > 0 } } more && InDrawer(more) && OnRoster(chosen)),
                "the roster has no menu for the rest, or left out the filtered sub-agent");
            _paneTeams[blockedId].Turns!.Reported(ProgramState.Blocked, "permission");
            _commsDrawer.ClearValue(FrameworkElement.MaxWidthProperty);
            _preferences.TeamCommsDock = "right";
            RenderComms();

            step = "✕";
            Must(await EventuallyAsync(() => _commsStrips.Children.Contains(_commsFilterBar) && BarButton(1).Focus(FocusState.Keyboard)), "the bar did not go back under the roster");
            Click(BarButton(1));
            Must(await EventuallyAsync(() => _commsFilter is null && _commsFilterBar.Visibility == Visibility.Collapsed && Drawn().Distinct().Count() >= 6 && AtEnd()), "lines are still left out");
            Must(await EventuallyAsync(() => On(Chip(chosen)) || On(_commsRosterMore!)), "the keyboard did not go on to the roster");

            step = "the pane's close";
            ToggleCommsFilter(leadId, chosen);
            Must(_commsFilter == (leadId, chosen) && Drawn().Count == 13, "the filter did not come back");
            await CloseTabAsync(extra.Item, decided: true);
            Must(await EventuallyAsync(() => _commsFilter is null && _commsFilterBar.Visibility == Visibility.Collapsed && _commsRosterChips.Count == 2 && Drawn().Distinct().Count() >= 6), "the filter stayed");
        }
        finally
        {
            if (extra is not null && _open.ContainsKey(extra.Item)) await CloseTabAsync(extra.Item, decided: true);
            foreach (var id in ids) _paneTeams.Remove(id);
            _commsDrawer.ClearValue(FrameworkElement.MaxWidthProperty); _commsDrawer.ClearValue(FrameworkElement.MaxHeightProperty);
            (_preferences.TeamCommsDock, _preferences.TeamCommsWidth, _preferences.TeamCommsHeight) = (dock, width, height);
            if (selected is not null && _tabs.TabItems.Contains(selected)) _tabs.SelectedItem = selected;
            RenderComms();
        }
    }

    // Exercise the published command, spawn response, ls and the Team Comms caption together. The fixture's
    // private profile can only start the stand-in, even when the smoke runs on a machine with Grok installed.
    private async Task<bool> CheckSpawnEffortAsync(string leadId, PaneTeam lead, Dictionary<string, string?> environment, string standIn, string data, string repo)
    {
        const string id = "effort-fixture";
        var agents = _preferences.Agents;
        var profiles = _preferences.TeamProfiles;
        var defaultCeiling = _preferences.TeamDefaultCeiling;
        var running = _preferences.TeamRunningLimit;
        var asks = _preferences.TeamSpawnPrompt;
        var hourly = _preferences.TeamHourlyLimit;
        var session = Guid.NewGuid().ToString("D");
        var contextFile = ClaudeStatusLine.ContextFile(_options.DataDirectory, session)!;
        var leadPane = PaneById(leadId)!;
        var process = leadPane.AgentProcess;
        try
        {
            // The lead is a shell. A Claude Code lead's process is known from the first word of its status line, on the session it was started
            // with; without it no report is known to be the lead's, and no approval outlives its own start (LeadSession.Current).
            leadPane.AgentProcess = 1;
            Directory.CreateDirectory(ClaudeStatusLine.ContextFolder(_options.DataDirectory));
            File.WriteAllText(contextFile, ContextWindow.Serialize(new ContextReading(session, null, null, null, null, DateTimeOffset.UtcNow, leadId, 1)));
            _preferences.TeamHourlyLimit = TeamLimits.MaxHourly;
            _preferences.Agents = [new AgentDefinition(id, "Effort fixture", standIn, [], data, Tool: "grok"),
                .. agents.Select(agent => agent.Id == "grok" ? agent with { Executable = standIn, Enabled = true, Arguments = [], HistoryDirectory = data } : agent)];
            _preferences.TeamProfiles = [new TeamProfile(id, "Effort fixture", id, ["--permission-mode", "default"], "Default", true),
                .. TeamProfiles.Defaults().Select(item => item with { AllowSpawn = item.Id is "grok-auto" or "grok-default" or "claude-ask" })];
            _preferences.TeamDefaultCeiling = TeamTiers.Ask;
            _preferences.TeamRunningLimit = TeamLimits.MaxRunning;
            _preferences.TeamSpawnPrompt = SpawnPrompts.Every;
            await CheckSpawnConsentAsync(leadId, lead, id, repo);
            // For a task of the lead's, while its rules changed since its last ls.
            await RunSicAsync(environment, null, "tasks", "--set", """[{"title":"Smoke spawned"}]""");
            var leadRules = _preferences.TeamLeadCustomRules;
            _preferences.TeamLeadCustomRules = "Smoke: changed before the spawn.";
            SetActivePane(leadPane);
            leadPane.FocusInput();
            await WaitForAsync(() => Task.FromResult(_activePane == leadPane && leadPane.Terminal!.HasFocus));
            (int Exit, string Output, string Error) run = default;
            List<string> moves;
            try { moves = await KeyboardMovesAsync(leadPane, async () => run = await RunSicAsync(environment, null, "spawn", "--profile", id, "--role", "Effort", "--task", "Fixture task.", "--effort", "high", "--model", "grok-fixture-5", "--task-id", "t1")); }
            finally { _preferences.TeamLeadCustomRules = leadRules; }
            var response = Json(run.Output);
            if (run.Exit != 0 || Str(response, "pane") is not { } pane)
                throw new InvalidOperationException($"The effort fixture did not start. {run.Output} {run.Error}");
            try
            {
                // Started beside its lead, it leaves the keyboard there all along: the next key would otherwise take it over, or be lost.
                var started = AllPanes.Single(item => TeamIds.Pane(item.Descriptor.Id) == pane);
                if (moves.Count > 0 || !started.IsRunning || HostOf(started) != SelectedHost || HostOf(started) != HostOf(leadPane) || _activePane != leadPane || !leadPane.Terminal!.HasFocus || started.Terminal!.HasFocus)
                    throw new InvalidOperationException($"A sub-agent's start beside its lead did not leave the keyboard with the lead: running={started.IsRunning} same tab={HostOf(started) == HostOf(leadPane)} shown={HostOf(started) == SelectedHost} "
                        + $"active is lead={_activePane == leadPane} lead has it={leadPane.Terminal!.HasFocus} sub-agent has it={started.Terminal?.HasFocus} moves=[{string.Join(", ", moves)}].");
                var listed = Json((await RunSicAsync(environment, null, "ls")).Output);
                var child = listed?["children"]?.AsArray().OfType<JsonObject>().SingleOrDefault(item => Str(item, "pane") == pane);
                var entry = _comms.Of(leadId).Single(item => item.Kind == CommsKind.Task && TeamIds.Pane(item.ChildId) == pane);
                if (response?["effort"] is not JsonObject effort || Str(effort, "requested") != "high" || Str(effort, "status") != "requested"
                    || !effort.ContainsKey("applied") || effort["applied"] is not null || Str(effort, "note") is null
                    || !JsonNode.DeepEquals(effort, child?["effort"]) || entry.TaskCaption != " · task · model grok-fixture-5 · effort high requested"
                    || Str(response, "model") != "grok-fixture-5" || Str(child, "model") != "grok-fixture-5"
                    || response?["model_request"] is not JsonObject model || Str(model, "requested") != "grok-fixture-5" || Str(model, "applied") != "grok-fixture-5"
                    || !JsonNode.DeepEquals(model, child?["model_request"]))
                    throw new InvalidOperationException($"Model or effort differed between spawn, ls and Team Comms. {response} {child} {entry.TaskCaption}");
                if (listed?["tasks"]?["open"] is not JsonArray { Count: 1 } spawnedFor || Str(spawnedFor[0] as JsonObject, "state") != "running" || Str(spawnedFor[0] as JsonObject, "pane") != pane
                    || Str(response, "rules_note") != RulesDelivery.LeadNote(RulesDue.Changed))
                    throw new InvalidOperationException($"A spawn for a task did not put its sub-agent on it, or did not tell of the changed rules: {response} {listed?["tasks"]?.ToJsonString()}.");
                CheckParallelReminder(leadId, lead, response, listed);
                CheckRulesLeftOut(leadId, lead);
                await CheckLeadTasksAsync(leadId, lead, environment, pane);
            }
            finally { await RunSicAsync(environment, null, "close", pane); }
            await CheckTaskOfAClosedAgentAsync(leadId, environment);
            var kept = await CheckTeamRecordAsync(leadId, environment, id, data);
            await _smokeTimings.SectionAsync("rejoin", () => CheckRejoinAsync(data));
            return kept;
        }
        finally
        {
            _preferences.TeamSpawnPrompt = asks;
            _preferences.TeamHourlyLimit = hourly;
            _preferences.TeamRunningLimit = running;
            File.Delete(contextFile);
            leadPane.AgentProcess = process;
            _preferences.TeamProfiles = profiles;
            _preferences.TeamDefaultCeiling = defaultCeiling;
            _preferences.Agents = agents;
        }
    }

    /// <summary>
    /// The reminder of other approved work, with a sub-agent just started: in spawn's answer and ls while Direct is on, and in the
    /// turn's first still_working answer that may carry it, once. Direct off gives none and leaves that first one to come. The wait's
    /// answer is made as the tool call makes it, without holding for its time limit.
    /// </summary>
    private void CheckParallelReminder(string leadId, PaneTeam lead, JsonObject spawned, JsonObject? listed)
    {
        const string reminder = " running. Other work the user has already approved can start now ", again = "While ls shows auto_wake.available: true, end your turn; otherwise call wait again with the same turn.";
        static bool Reminds(string? next, string rest) => next is not null && next.Contains(reminder, StringComparison.Ordinal) && next.EndsWith(" " + rest, StringComparison.Ordinal);
        if (!TeamIds.TryParsePane(Str(spawned, "pane"), out _, out var childId)) throw new InvalidOperationException("The spawn answer named no pane.");
        var (child, turn) = (_paneTeams[childId], Str(spawned, "turn")!);
        JsonObject Wait() => WaitReply(Arrived(leadId), child, child.Turns!.Answer(turn));
        JsonObject off;
        JsonObject offListed;
        lead.DirectOn = false;
        try { (off, offListed) = (Wait(), List(Arrived(leadId)).AsObject()); }
        finally { lead.DirectOn = true; }
        var (first, second) = (Wait(), Wait());
        var slots = SlotsFor(Arrived(leadId));
        if (slots is not { Working: > 0 } now || now.Active != RunningChildrenOf(leadId, lead) || now.Free != Math.Clamp(Math.Min(TeamLimitsNow.SpawnsPerHour - TeamLimits.LastHour(lead.Spawns, DateTimeOffset.UtcNow), TeamLimitsNow.PanesRunning - LiveOrStarting(PaneById(leadId)) - 1), 0, now.Max - now.Active)
            || !JsonNode.DeepEquals(listed?["slots"], now.Json()))
            throw new InvalidOperationException($"The slots were not told as expected: now={slots} ls={listed?["slots"]?.ToJsonString()}.");
        if (!Reminds(Str(spawned, "next"), TeamProtocol.StartedNext) || Str(listed, "parallel")?.Contains(reminder, StringComparison.Ordinal) != true
            || new[] { off, first, second }.Any(answer => Str(answer, "status") != WaitAnswer.StillWorking)
            || offListed["parallel"] is not null || offListed["slots"] is not null || offListed.ContainsKey("plan_headroom") || Str(off, "next") != again || !Reminds(Str(first, "next"), again) || Str(second, "next") != again)
            throw new InvalidOperationException($"The reminder of other approved work was not given as expected: spawn='{Str(spawned, "next")}' ls='{Str(listed, "parallel")}' "
                + $"Direct off: ls='{offListed["parallel"]}' slots='{offListed["slots"]?.ToJsonString()}' plan_headroom='{offListed["plan_headroom"]?.ToJsonString()}' wait={off.ToJsonString()} first wait={first.ToJsonString()} second={second.ToJsonString()}.");
    }

    /// <summary>
    /// The lead's task list, over the pipe: several updates in one call, in ls, in the reminder and in Team Comms with its mark; none
    /// for a sub-agent. The line that has a lead call ls again comes with a change of the rules in Settings and goes with that ls, and
    /// a sub-agent is due the changed instructions (sent for real in CheckTeamRejoinAsync). The list is left with one task on the sub-agent.
    /// </summary>
    private async Task CheckLeadTasksAsync(string leadId, PaneTeam lead, Dictionary<string, string?> environment, string pane)
    {
        if (!TeamIds.TryParsePane(pane, out _, out var childId)) throw new InvalidOperationException("The spawn answer named no pane.");
        var (leadPane, childPane, child) = (PaneById(leadId)!, PaneById(childId)!, _paneTeams[childId]);
        var set = await RunSicAsync(environment, null, "tasks", "--set", $$"""[{"id":"t1","state":"remove"},{"title":"Smoke ready"},{"title":"Smoke blocked","waits_for":"Smoke running"},{"title":"Smoke running","pane":"{{pane}}"},{"title":"Smoke done","state":"done"}]""");
        var answered = Json(set.Output);
        var listed = Json((await RunSicAsync(environment, null, "ls")).Output);
        var states = string.Join(" ", listed?["tasks"]?["open"]?.AsArray().OfType<JsonObject>().Select(task => Str(task, "state")) ?? []);
        var carried = answered?["open"] is JsonArray { Count: 3 } && JsonNode.DeepEquals(answered["open"], listed?["tasks"]?["open"]) && states == "ready blocked running"
            && Str(listed, "parallel") is { } reminder && reminder.Contains(" has ready: t2. ", StringComparison.Ordinal) && !reminder.Contains("Smoke", StringComparison.Ordinal)
            && listed?["slots"] is JsonObject && Str(listed?["tasks"] as JsonObject, "note") == LeadTaskList.Note && leadPane.Descriptor.Tasks is { DoneCount: 1 };
        var foreign = await RunSicAsync(TeamEnvironment(childId, child.Token), null, "tasks");
        var foreignList = Json((await RunSicAsync(TeamEnvironment(childId, child.Token), null, "ls")).Output);
        var kept = foreign.Exit == 1 && foreignList is not null && foreignList.ContainsKey("tasks") && foreignList["tasks"] is null;
        RenderCommsTasks(leadId);
        // Three open ones and the line of the done; the mark while a slot is free, and gone with Direct off.
        var shown = _commsTasksBar.Visibility == Visibility.Visible && _commsTasksCounts.Text == "1 ready · 1 running · 1 blocked · 1 done"
            && (_commsShort || _commsTasksFolded || _commsTasks.Children.Count == 4) && _commsTasksMark.Visibility == Visibility.Visible;
        lead.DirectOn = false;
        try { RenderCommsTasks(leadId); shown &= _commsTasksMark.Visibility == Visibility.Collapsed; }
        finally { lead.DirectOn = true; }
        var (leadRules, childRules) = (_preferences.TeamLeadCustomRules, _preferences.TeamChildCustomRules);
        string? before, changed, after;
        RulesDue childBefore, childChanged;
        try
        {
            before = RulesNoteOf(leadId);
            childBefore = TeammateRulesDue(childPane, child, TeamVoiceNow);
            (_preferences.TeamLeadCustomRules, _preferences.TeamChildCustomRules) = ("Smoke: a changed line.", "Smoke: cite lines.");
            changed = RulesNoteOf(leadId);
            childChanged = TeammateRulesDue(childPane, child, TeamVoiceNow);
            await RunSicAsync(environment, null, "ls");
            after = RulesNoteOf(leadId);
        }
        finally { (_preferences.TeamLeadCustomRules, _preferences.TeamChildCustomRules) = (leadRules, childRules); }
        // And has the rules as they are again.
        await RunSicAsync(environment, null, "ls");
        var told = before is null && changed == RulesDelivery.LeadNote(RulesDue.Changed) && after is null && childBefore == RulesDue.None && childChanged == RulesDue.Changed && RulesNoteOf(leadId) is null;
        if (!(carried && kept && shown && told))
            throw new InvalidOperationException($"The lead's task list or its rules did not go as expected: carried={carried} (exit={set.Exit} answer={set.Output} {set.Error} ls={listed?["tasks"]?.ToJsonString()} parallel='{Str(listed, "parallel")}') "
                + $"kept from the sub-agent={kept} ({foreign.Output}) shown={shown} (counts='{_commsTasksCounts.Text}' rows={_commsTasks.Children.Count}) told={told} (before='{before}' changed='{changed}' after='{after}' sub-agent before={childBefore} changed={childChanged}).");
    }

    /// <summary>
    /// ls as an agent's tool calls it gives the posture and rules first, with the profiles and models, leaves them out of the next once that answer was written out, and gives them
    /// again when asked for all or after a compaction; models that changed or are gone come by themselves; the lead's header tells of three. All at once, so that no reading of the pane's own falls in between.
    /// </summary>
    private void CheckRulesLeftOut(string leadId, PaneTeam lead)
    {
        var pane = PaneById(leadId)!;
        var (delivery, saved, context, note) = (lead.Rules, pane.Descriptor.Rules, pane.Context, pane.ContextNote);
        var session = LeadIsIn(leadId) ?? Guid.NewGuid().ToString("D");
        var used = 0L;
        JsonObject? late = null;
        void InUse(long tokens)
        {
            var now = DateTimeOffset.UtcNow;
            pane.ShowContext(new ContextReading(session, null, 200_000, used = tokens, "Smoke", now) { UsedAt = now });
        }
        string Ls(bool full = false, bool written = true, string? model = "smoke-1")
        {
            // The response that calls.
            InUse(used + 500);
            var parameters = new JsonObject { [WaitReceipt.Field] = true };
            if (full) parameters["full"] = true;
            var models = model is null ? null : new JsonObject { ["codex"] = new JsonArray(new JsonObject { ["id"] = model }) };
            var answer = (JsonObject)List(new LeadCall(leadId, session, session), parameters, models);
            var receipt = WaitReceipt.Take(answer);
            if (receipt is not null && written) WaitWritten(leadId, receipt);
            // One that was not back in time comes after the next answer's: it gives nothing, and takes nothing where the two say the same.
            if (written && late is not null) WaitWritten(leadId, late);
            late = written ? null : receipt;
            // Each list is there or said to be unchanged, never both or neither.
            var (profilesOut, modelsOut) = (Str(answer, RulesDelivery.ProfilesState) == RulesDelivery.Unchanged, Str(answer, RulesDelivery.ModelsState) == RulesDelivery.Unchanged);
            var listed = profilesOut ? !answer.ContainsKey(RulesDelivery.ProfilesField) : answer[RulesDelivery.ProfilesField] is JsonArray { Count: > 0 };
            listed &= modelsOut ? !answer.ContainsKey(SpawnModels.Field) : answer[SpawnModels.Field] is JsonObject given && (model is null ? given.Count == 0 : given.Count == 1 && given["codex"] is JsonArray { Count: 1 } ids && Str(ids[0] as JsonObject, "id") == model);
            var live = listed && Bool(answer, "direct") == true && Bool(answer, "may_direct") == true && answer["children"] is JsonArray { Count: > 0 } && answer.ContainsKey("auto_wake") && answer.ContainsKey("hosts");
            return !live ? "not live" : Str(answer, "rules") == TeamSkill.Build(TeamVoiceNow) && Str(answer, "posture") == TeamSkill.LeadPosture && !answer.ContainsKey("rules_state") && !profilesOut && !modelsOut ? "whole"
                : answer["rules"] is null && answer["posture"] is null && Str(answer, "rules_state") == RulesDelivery.Unchanged && profilesOut ? modelsOut ? "left out" : "models" : "neither";
        }
        try
        {
            lead.Rules = new();
            InUse(150_000);
            var told = new List<string> { Ls(written: false), Ls(), Ls(), Ls(full: true), Ls() };
            InUse(30_000);
            told.AddRange([Ls(), Ls(), Ls(model: "smoke-2", written: false), Ls(model: "smoke-2"), Ls(model: "smoke-2"), Ls(model: null), Ls(model: null)]);
            for (var i = 0; i < 2; i++) { InUse(150_000); InUse(30_000); }
            var words = string.Join(", ", told);
            if (words != "whole, whole, left out, whole, left out, whole, left out, models, models, left out, models, left out" || pane.ContextWords?.EndsWith("\n" + RulesDelivery.HeaderNote(3), StringComparison.Ordinal) != true)
                throw new InvalidOperationException($"ls did not give or leave out the rules, profiles and models as expected: {words}; header '{pane.ContextWords}'.");
        }
        finally
        {
            lead.Rules = delivery;
            pane.KeepNotes(pane.Descriptor.Tasks, saved);
            pane.ContextNote = note;
            pane.ShowContext(context, sample: true);
        }
    }

    /// <summary>
    /// The same by the way a lead's own readings come: a running Claude Code pane is a lead for a moment, its status line's lines are kept in the session's file, and ls reads that
    /// file itself. The rules are left out after a line with more in use, and given where the file has nothing newer, or a line that knows no use, as after /compact.
    /// </summary>
    private async Task CheckRulesByTheStatusLineAsync(SessionPane pane, string session, string data)
    {
        var id = pane.Descriptor.Id;
        var (allowed, saved) = (_preferences.AllowAgentTeams, pane.Descriptor.Rules);
        void Line(long? used) => ClaudeStatusLine.Handle(new JsonObject
        {
            ["session_id"] = session, ["model"] = new JsonObject { ["display_name"] = "Opus 4.5" },
            ["context_window"] = used is null ? null : new JsonObject { ["context_window_size"] = 200_000, ["used_percentage"] = used / 2_000.0, ["current_usage"] = new JsonObject { ["input_tokens"] = used } }
        }.ToJsonString(), data, DateTimeOffset.UtcNow, (_, _) => null);
        async Task<string> Ls()
        {
            var answer = (JsonObject)await ListAsync(new LeadCall(id, session, session), new JsonObject { [WaitReceipt.Field] = true }, _lifetime.Token);
            if (WaitReceipt.Take(answer) is { } receipt) WaitWritten(id, receipt);
            return answer["rules"] is not null ? "whole" : Str(answer, "rules_state") ?? "none";
        }
        try
        {
            _preferences.AllowAgentTeams = true;
            _paneTeams[id] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude", Equipped = true, DirectOn = true };
            var told = new List<string>();
            foreach (var used in new long?[] { 150_000, 151_000 }) { Line(used); told.Add(await Ls()); }
            told.Add(await Ls());
            Line(152_000);
            told.Add(await Ls());
            Line(null);
            told.Add(await Ls());
            var words = string.Join(", ", told);
            if (words != "whole, unchanged, whole, unchanged, whole") throw new InvalidOperationException("ls did not go by the status line's own readings: " + words + ".");
        }
        finally
        {
            _paneTeams.Remove(id);
            _preferences.AllowAgentTeams = allowed;
            pane.KeepNotes(pane.Descriptor.Tasks, saved);
        }
    }

    /// <summary>A running task whose sub-agent was closed needs the lead and still says running; then the list is emptied.</summary>
    private async Task CheckTaskOfAClosedAgentAsync(string leadId, Dictionary<string, string?> environment)
    {
        var listed = Json((await RunSicAsync(environment, null, "tasks")).Output);
        var task = listed?["open"]?.AsArray().OfType<JsonObject>().SingleOrDefault(item => Str(item, "title") == "Smoke running");
        PaneById(leadId)!.KeepNotes(null, PaneById(leadId)!.Descriptor.Rules);
        SaveLayout();
        RenderComms();
        if (Str(task, "state") != "running" || Str(task, "needs_lead") != "its sub-agent was closed")
            throw new InvalidOperationException($"A task whose sub-agent was closed was not left for its lead: {listed?.ToJsonString()}.");
    }

    /// <summary>
    /// A sub-agent's record, from a real spawn of the stand-in: in layout.json once it runs, without which it does not start, a request's marker there
    /// before its Enter and gone again when it was not sent, and still on the pane when its lead is gone. A pinned tab that has the sub-agent goes to
    /// its pane and makes no second one, and its own session takes the place of a guess. In a pane made from the saved file, the agent has the limits of its first start and none of the options Settings gives it by
    /// then, and no way to lead. Where they cannot be given it is not started, the pane says why, and Start new session here makes it an ordinary one.
    /// </summary>
    private async Task<bool> CheckTeamRecordAsync(string leadId, Dictionary<string, string?> environment, string agentId, string data)
    {
        const string marker = "smk3n4", unsent = "smk5n6", wide = "--permission-modeauto";
        static string Squashed(string text) => string.Concat(text.Where(character => !char.IsWhiteSpace(character)));
        static IEnumerable<DependencyObject> Within(DependencyObject parent)
        {
            for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index);
                yield return child;
                foreach (var inner in Within(child)) yield return inner;
            }
        }
        var leadPane = PaneById(leadId)!;
        var leadAsSet = leadPane.Descriptor;
        SessionPane? pane = null;
        SavedPane? PaneOnDisk()
        {
            using var file = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(_options.DataDirectory, "layout.json")));
            var layout = System.Text.Json.JsonSerializer.Deserialize<WorkspaceLayout>(file)!;
            return Workspaces.Read(layout).Workspaces.SelectMany(workspace => workspace.Tabs).SelectMany(tab => tab.Panes).SingleOrDefault(saved => saved.Id == pane!.Descriptor.Id);
        }
        SavedTeam? OnDisk() => PaneOnDisk()?.Team;
        async Task<string> Screen()
        {
            await WaitForAsync(async () => pane!.Terminal is { } shown && (await shown.ReadScreenAsync()).Contains("FOLLOWER-END"));
            return Squashed(await pane!.Terminal!.ReadScreenAsync());
        }
        async Task<bool> Stopped() { await pane!.Terminal!.StopAsync(); return await EventuallyAsync(() => !pane.IsRunning); }
        try
        {
            // The fixture's lead is a shell, which has no history folder; a lead's is a full path.
            leadPane.UpdateIdentity(leadAsSet with { HistoryDirectory = data });
            // No sub-agent starts whose limits could not be saved, and nothing is left of it.
            var (panesBefore, teamsBefore) = (AllPanes.Count(), _paneTeams.Count);
            _saveLayout.Held = Task.FromException(new IOException("The verification holds this save back."));
            (int Exit, string Output, string Error) unsaved;
            try { unsaved = await RunSicAsync(environment, null, "spawn", "--profile", agentId, "--role", "Unsaved", "--task", "Fixture task."); }
            finally { _saveLayout.Held = Task.CompletedTask; }
            var notStarted = unsaved.Exit != 0 && (unsaved.Output + unsaved.Error).Contains("could not be saved, so it was not started", StringComparison.Ordinal) && AllPanes.Count() == panesBefore && _paneTeams.Count == teamsBefore;
            _notice.IsOpen = false;

            // While its first save is under way, a start by hand joins that start, and Resume all leaves the pane alone.
            var startGate = new TaskCompletionSource();
            _saveLayout.Held = startGate.Task;
            var spawning = RunSicAsync(environment, null, "spawn", "--profile", agentId, "--role", "Record", "--task", "Fixture task.");
            Task<bool>? byHand = null;
            var oneStart = false;
            try
            {
                if (await EventuallyAsync(() => AllPanes.Any(item => item.Descriptor.Team is { Role: "Record" }), 9000))
                {
                    var starting = AllPanes.Single(item => item.Descriptor.Team is { Role: "Record" });
                    byHand = ResumePaneAsync(starting, new("the verification's start of a sub-agent that is being started", DateTimeOffset.UtcNow));
                    await Task.Delay(1500);
                    oneStart = !starting.IsRunning && starting.Terminal is null && !byHand.IsCompleted && StateOf(HostOf(starting)!, starting) == PaneStartState.Running;
                    // A quit just then: its first request was never sent, and its record has none. Everything is there again when SicTerm stays open.
                    _saveLayout.Held = Task.CompletedTask;
                    _ = Task.Run(async () => { await Task.Delay(300); startGate.TrySetResult(); });
                    FreezeTeamRecords();
                    pane = starting;
                    oneStart &= OnDisk() is { Problem: null, LastTurn: 0, Turns: null } && !_paneTeams[starting.Descriptor.Id].FirstLaunch.TryBegin();
                    ThawTeamRecords();
                }
            }
            finally { startGate.TrySetResult(); _saveLayout.Held = Task.CompletedTask; }
            var run = await spawning;
            oneStart &= byHand is not null && await byHand;
            if (run.Exit != 0 || Str(Json(run.Output), "pane") is not { } name) throw new InvalidOperationException($"The record fixture did not start. {run.Output} {run.Error}");
            pane = AllPanes.Single(item => TeamIds.Pane(item.Descriptor.Id) == name);
            var id = pane.Descriptor.Id;
            var first = OnDisk();
            var saved = first is { Problem: null, LastTurn: 1, Role: "Record" } && first.LeadPaneId == leadId && first.Start.PermissionMode == "Default" && first.Turns is [{ Number: 1, Status: TurnStatus.Working }]
                && !File.ReadAllText(Path.Combine(_options.DataDirectory, "layout.json")).Contains("Fixture task.", StringComparison.Ordinal);

            // As a send does between its line and its Enter, and then when it is not sent after all.
            var child = _paneTeams[id];
            var recorded = await RecordRequestAsync(id, child, new TurnExpectation(marker, 0, 1));
            var sending = OnDisk()?.Turns?.Any(turn => turn.Marker == marker && turn.Number == 2) == true;
            NoteNotSent(id, child);
            await _saveLayout.SaveNowAsync();
            var taken = OnDisk()?.Turns?.Any(turn => turn.Marker == marker) == false;

            // Of an agent that may ask the user something that its transcript alone shows, and whose transcript is not found, the lead ends nothing. Any other's turn it does.
            var asked = "";
            var notEnded = true;
            foreach (var asker in new[] { "codex", "claude", "agy", "opencode" })
            {
                var asks = new PaneTeam { Token = TeamIds.NewToken(), Tool = asker, LeadId = leadId, Turns = new ChildTurns(AgentAdapters.Of(asker).TurnSignal), Nonce = marker, LaunchedAt = DateTimeOffset.UtcNow, BriefFolder = child.BriefFolder };
                var asking = asks.Turns.Begin(new TurnExpectation(marker));
                var reply = "";
                _paneTeams[id] = asks;
                try { await EndTurnAsync(Arrived(leadId), new JsonObject { ["pane"] = TeamIds.Pane(id), ["turn"] = asking }, CancellationToken.None); }
                catch (TeamRefusal exception) { reply = exception.Reason + " " + exception.Message; }
                finally { _paneTeams[id] = child; }
                asked += asker + ": " + reply + " ";
                notEnded &= asker == "opencode" ? reply.Length == 0 && asks.Turns.Current is not { Status: TurnStatus.Working }
                    : reply.StartsWith(TeamRefusal.Unavailable + " ", StringComparison.Ordinal) && reply.Contains("it may be waiting on the user; nothing was ended", StringComparison.Ordinal) && asks.Turns.Current is { Status: TurnStatus.Working };
            }

            // A pinned tab that holds it, opened while its pane is in another: that tab is shown, and no copy is made. The user named the pinned
            // tab, not the sub-agent, which gets no key.
            var panesOpen = AllPanes.Count();
            var pinned = new SavedTab("smoke-pinned", "Pinned", [pane.Descriptor with { Team = null }, new("smoke-pinned-shell", "shell", "Shell", data, "", null)]);
            pane.Chosen = false;
            var (pinnedTo, pinnedHold) = KeyboardFor(pane);
            var pinnedOpened = OpenGroup(pinned);
            await Task.Delay(300);
            var wentTo = pinnedOpened is null && AllPanes.Count() == panesOpen && SelectedHost == HostOf(pane) && _activePane == pinnedTo && HostOfGroup(pinned) is null
                && !pane.Chosen && pane.Terminal is not { HasFocus: true } && (pinnedHold ? pane.KeyboardWaits : pinnedTo != pane && pinnedTo.HoldsFocus());

            // By its session alone too, unless that is of another history folder.
            SavedTab Copied(string home) => pinned with { Panes = [pinned.Panes[0] with { Id = "smoke-pinned-copy", HistoryDirectory = home }, pinned.Panes[1]] };
            var another = CanonicalGuid.New();
            SavedPane[] descriptors = [.. AllPanes.Select(item => item.Descriptor)];
            wentTo &= TabGroups.OpenSubAgent(Copied(pane.Descriptor.HistoryDirectory), descriptors, ToolOfAgent) == pane.Descriptor && TabGroups.OpenSubAgent(Copied(data + "-other"), descriptors, ToolOfAgent) is null;

            // Its own session, found by its first request, takes the place of a link that was a guess.
            var session = pane.Descriptor.SessionId!;
            pane.UpdateIdentity(pane.Descriptor with { SessionId = another });
            LinkVerified(id, child, session);
            var linkedRight = pane.Descriptor.SessionId == session && child.KnownSession == session;
            // One the user or its agent went on to from there is none, and stays.
            pane.UpdateIdentity(pane.Descriptor with { SessionId = another });
            LinkVerified(id, child, session);
            linkedRight &= pane.Descriptor.SessionId == another;
            pane.UpdateIdentity(pane.Descriptor with { SessionId = session });
            child.Conversation = new(session);
            await Task.Delay(50);

            // Its lead is gone while a request waits for its Enter, which is then not sent: the record lets go of it at once. The record and the role stay, and nothing directs it.
            recorded &= await RecordRequestAsync(id, child, new TurnExpectation(unsent, 0, 1));
            taken &= OnDisk()?.Turns?.Any(turn => turn.Marker == unsent) == true;
            DetachIfLeadGone(id, child, leadId);
            await _saveLayout.SaveNowAsync();
            taken &= OnDisk() is { LastTurn: 1 } after && after.Turns?.Any(turn => turn.Marker == unsent) == false;
            // On a pane with the room for it: beside others the header may have none (HeaderFit).
            if (MovePaneToNewTab(pane) is null) GoToPane(pane);
            var kept = await EventuallyAsync(() => pane.TeamRoleGiven == "Record" && pane.TeamShown.Role.EndsWith(TeamRejoin.NotJoined, StringComparison.Ordinal)) && pane.Descriptor.Team is { Problem: null } && !_paneTeams.ContainsKey(id)
                && pane is { TeamShown: { Shown: true, DirectShown: false }, SpineShown.Spine: SpineState.Orphaned };
            var keptDetail = $"role given='{pane.TeamRoleGiven}' shown={pane.TeamShown} spine={pane.SpineShown.Spine} width={pane.ActualWidth:0} record={pane.Descriptor.Team?.Problem ?? "sound"} in a team={_paneTeams.ContainsKey(id)}";
            var stopped = await Stopped();

            // Its pane made again from the file, as after a restart, and resumed, with its agent let do more in Settings by now.
            FlushState();
            var fromFile = PaneOnDisk()!;
            await ClosePaneAsync(HostOf(pane)!, pane, decided: true);
            pane = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Record", [fromFile])).Panes[0];
            var rebuilt = pane.Descriptor.Id == id && pane.Descriptor.Team is { Problem: null, Start.PermissionMode: "Default" } && fromFile.SessionId == session;
            _preferences.Agents = _preferences.Agents.Select(agent => agent.Id == agentId ? agent with { Arguments = ["--permission-mode", "auto"] } : agent).ToList();
            var failure = "";
            var resumed = await ResumePaneAsync(pane, new("the verification's resume of a sub-agent", DateTimeOffset.UtcNow), text => failure = text);
            var resumedScreen = resumed ? await Screen() : "";
            var limited = rebuilt && resumed && resumedScreen.Contains("--permission-modedefault", StringComparison.Ordinal) && resumedScreen.Contains("--no-subagents", StringComparison.Ordinal)
                && !resumedScreen.Contains(wide, StringComparison.Ordinal) && !resumedScreen.Contains("LEAK-", StringComparison.Ordinal);
            var noLead = !_paneTeams.ContainsKey(id) && pane.TeamRoleGiven == "Record" && !pane.TeamShown.DirectShown && pane.Descriptor.Team is not null;
            stopped = resumed && stopped && await Stopped();

            // Its folder led elsewhere when it was first started.
            var record = pane.Descriptor.Team!;
            pane.KeepTeam(record with { ResolvedDirectory = Path.Combine(data, "elsewhere") });
            var refusal = "";
            var refused = !await ResumePaneAsync(pane, new("the verification's resume that is refused", DateTimeOffset.UtcNow), text => refusal = text) && !pane.IsRunning && pane.Terminal is null
                && refusal.StartsWith("Record was not resumed: its permission mode (Default) could not be applied.", StringComparison.Ordinal);
            var said = await EventuallyAsync(() => Within(pane).OfType<TextBlock>().Any(block => block.Text.Contains(refusal, StringComparison.Ordinal))
                && Within(pane).OfType<Button>().Any(button => button.Content as string == "Start new session here"));

            // Linked to no conversation any more, it can still be resumed, from its pane and by Resume all: its own is looked for then.
            var asRefused = pane.Descriptor;
            pane.UpdateIdentity(asRefused with { SessionId = null, Unsaved = false });
            pane.RefreshPreview();
            var tried = StateOf(HostOf(pane)!, pane) == PaneStartState.Resumable
                && await EventuallyAsync(() => Within(pane).OfType<Button>().Any(button => button.Content as string == "Resume conversation" && button.IsEnabled));
            pane.UpdateIdentity(asRefused);

            // An ordinary session from here on, with the agent's own options.
            await StartNewHereAsync(pane);
            var ownScreen = pane.IsRunning ? await Screen() : "";
            var ordinary = ownScreen.Contains(wide, StringComparison.Ordinal) && pane.Descriptor.Team is null && pane.LimitsRefused is null && !_orphans.ContainsKey(id) && !pane.TeamShown.Shown && pane.TeamRoleGiven == "";
            FlushState();
            ordinary = ordinary && OnDisk() is null;
            if (!(notStarted && notEnded && oneStart && wentTo && linkedRight && saved && recorded && sending && taken && kept && stopped && limited && noLead && refused && said && tried && ordinary))
                throw new InvalidOperationException($"A sub-agent's record or its limits were not kept: unsaved not started={notStarted} not ended unasked={notEnded} ('{asked}') ('{unsaved.Output}{unsaved.Error}') one start={oneStart} pinned tab went to it={wentTo} linked right={linkedRight} rebuilt={rebuilt} saved={saved} recorded={recorded} sending={sending} taken back={taken} kept={kept} ({keptDetail}) stopped={stopped} limited={limited} "
                    + $"no lead={noLead} refused={refused} said={said} tried again={tried} ordinary={ordinary} (team={pane.Descriptor.Team is not null} refused='{pane.LimitsRefused}' shown={pane.TeamShown}) failure='{failure}' refusal='{refusal}' resumed='{resumedScreen}' own='{ownScreen}'.");
            _notice.IsOpen = false;
            return true;
        }
        finally
        {
            if (pane is not null && HostOf(pane) is { } host)
            {
                if (pane.IsRunning) await pane.Terminal!.StopAsync();
                await ClosePaneAsync(host, pane, decided: true);
            }
            leadPane.UpdateIdentity(leadAsSet);
        }
    }

    /// <summary>
    /// ls with Codex on or off on Windows and in a distribution, each way round: a built-in may be started wherever its agent is on, its hosts are those alone, and one switched off by
    /// hand may be started on none. The distribution is a stand-in in the settings for as long as ls takes, which waits for nothing, so nobody looks for it. Empty when each is so.
    /// </summary>
    private string LsHostStates(string leadId)
    {
        var (agents, profiles, wsl) = (_preferences.Agents, _preferences.TeamProfiles, _preferences.WslHosts);
        const string distribution = "SmokeNotThere";
        var there = HostTarget.Wsl(distribution);
        var wrong = new List<string>();
        try
        {
            _preferences.WslHosts = [new SavedWslHost(distribution, 1000, "/home/smoke", TeamVersion, new string('a', 64), Enabled: true)];
            foreach (var (here, inWsl, allowed) in new[] { (false, true, true), (true, false, true), (true, true, true), (false, false, true), (false, true, false) })
            {
                _preferences.Agents = [.. agents.Where(agent => agent.RunsOn.IsLocal).Select(agent => agent.ToolId == "codex" ? agent with { Enabled = here } : agent),
                    new("smoke-wsl-codex", "Codex", "codex", [], "/home/smoke/.codex") { Tool = "codex", Host = there, Enabled = inWsl }];
                _preferences.TeamProfiles = [.. TeamProfiles.Defaults().Select(profile => profile with { AllowSpawn = allowed })];
                var codex = List(Arrived(leadId))["profiles"]!.AsArray().OfType<JsonObject>().Single(profile => Str(profile, "id") == "codex-ask");
                string[] expected = [.. here ? new[] { HostTarget.Local.ToString() } : [], .. inWsl ? new[] { there.ToString() } : []];
                if (Bool(codex, "agents_may_start") != (allowed && expected.Length > 0) || codex["hosts"] is not JsonArray hosts || !hosts.Select(host => host!.GetValue<string>()).SequenceEqual(expected))
                    wrong.Add($"Windows={here} WSL={inWsl} switch={allowed}: {codex.ToJsonString()}");
            }
        }
        finally { (_preferences.Agents, _preferences.TeamProfiles, _preferences.WslHosts) = (agents, profiles, wsl); }
        return string.Join("; ", wrong);
    }

    private async Task CheckSpawnConsentAsync(string leadId, PaneTeam lead, string customId, string repo)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lead.TokenLifetime.Token);
        Task<JsonNode?> Spawn(string profile, string role) => QueuedSpawnAsync(Arrived(leadId), new JsonObject
        {
            ["profile"] = profile, ["role"] = role, ["task"] = "Fixture task in full.", ["effort"] = "high"
        }, stop.Token);
        async Task<ContentDialog> Question(ContentDialog? previous = null)
        {
            await WaitForAsync(() => Task.FromResult(_spawnQuestion is not null && _spawnQuestion != previous && _dialogsOpen == 1));
            return _spawnQuestion!;
        }
        static SpawnView View(ContentDialog question) => (SpawnView)question.Tag;
        // Every line of text under an element, the hidden tab's too. An agent's tile (Theme.AgentTile tags its own) is
        // passed over: with no icon of the agent's on this PC it draws a letter, which is no text of the question's.
        static IEnumerable<string> Words(object? element) => element switch
        {
            TextBlock line => [line.Text],
            Panel panel => panel.Children.SelectMany(Words),
            Border { Tag: not null } => [],
            Border border => Words(border.Child),
            ScrollViewer scroll => Words(scroll.Content),
            SelectorBar bar => bar.Items.Select(item => item.Text),
            CheckBox check => Words(check.Content),
            ContentControl control => control.Content is string text ? [text] : [],
            _ => []
        };
        // The agents' icons are drawn as they are: full strength, on no other element's opacity, nothing over them.
        static bool PlainIcons(object? element) => element is not UIElement { Opacity: not 1 } && element switch
        {
            Panel panel => panel.Children.All(PlainIcons),
            Border border => border.Child is null || PlainIcons(border.Child),
            ScrollViewer scroll => PlainIcons(scroll.Content),
            CheckBox check => PlainIcons(check.Content),
            _ => true
        };
        static void Press(Button button) => new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).Invoke();
        async Task Close(JsonNode? result)
        {
            if (result?["pane"] is not { } pane) throw new InvalidOperationException("The fixture did not start.");
            await CloseChildAsync(Arrived(leadId), new JsonObject { ["pane"] = pane.GetValue<string>() });
        }

        try
        {
            // Retire a fixture token with one question open and three waiting. The live fixture resumes afterwards.
            var temporary = new PaneTeam { Token = TeamIds.NewToken(), Tool = lead.Tool, Equipped = true, DirectOn = true };
            _paneTeams[leadId] = temporary;
            try
            {
                JsonObject Request(string profile) => new() { ["profile"] = profile, ["role"] = "Cancelled", ["task"] = "Cancelled fixture." };
                Task<JsonNode?> Pending() => QueuedSpawnAsync(Arrived(leadId), Request(customId), temporary.TokenLifetime.Token);
                // While a start may be asked about, a lead may have four waiting, whatever it may run; otherwise as many as it may run.
                var (perLead, inWindow) = SpawnQueueFor(Arrived(leadId), Request(customId));
                if ((perLead, inWindow) != (4, 16)) throw new InvalidOperationException($"With a question for each start the queue holds {perLead} and {inWindow}.");
                var asks = _preferences.TeamSpawnPrompt;
                try
                {
                    // Nothing is approved in this fixture, and a custom profile is asked about with Never too: only a built-in with Never opens no question.
                    var most = Math.Max(4, TeamLimitsNow.RunningChildren);
                    foreach (var (word, profile, holds) in new[] { (SpawnPrompts.Once, "grok-auto", 4), (SpawnPrompts.Once, customId, 4), (SpawnPrompts.Never, customId, 4), (SpawnPrompts.Never, "grok-auto", most) })
                    {
                        _preferences.TeamSpawnPrompt = word;
                        if (SpawnQueueFor(Arrived(leadId), Request(profile)) is var queue && queue != (holds, holds * 4)) throw new InvalidOperationException($"With {word} the queue holds {queue} for {profile}, for {most} running.");
                    }
                }
                finally { _preferences.TeamSpawnPrompt = asks; }
                var requests = Enumerable.Range(0, perLead).Select(_ => Pending()).ToList();
                var open = await Question();
                try { await Pending(); throw new InvalidOperationException("The per-lead queue accepted a fifth request."); }
                catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.Busy) { }
                // The window holds 16 requests across its leads: three more leads' four each fill it, and a seventeenth, from a lead
                // with none queued, is refused. Cancelled while they wait, they leave the queue as they found it.
                using (var others = new CancellationTokenSource())
                {
                    Task<JsonNode?> Queued(string from) => QueuedSpawnAsync(Arrived(from), new JsonObject
                    {
                        ["profile"] = customId, ["role"] = "Queued", ["task"] = "Queued fixture."
                    }, others.Token);
                    var queued = Enumerable.Range(0, 3).SelectMany(number => Enumerable.Range(0, perLead).Select(_ => Queued("window-cap-" + number))).ToList();
                    if (_pendingSpawns != inWindow) throw new InvalidOperationException($"The window queued {_pendingSpawns} requests, not {inWindow}.");
                    try { await Queued("window-cap-extra"); throw new InvalidOperationException("The window accepted a seventeenth request."); }
                    catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.Busy) { }
                    others.Cancel();
                    foreach (var request in queued)
                    {
                        try { await request; throw new InvalidOperationException("A cancelled queued request was answered."); }
                        catch (OperationCanceledException) { }
                    }
                    if (_pendingSpawns != perLead || _pendingByLead.Keys.Any(key => key.StartsWith("window-cap-", StringComparison.Ordinal)))
                        throw new InvalidOperationException("Cancelled queued requests stayed in the window.");
                }
                temporary.TokenLifetime.Cancel();
                foreach (var request in requests)
                {
                    try { await request; throw new InvalidOperationException("A retired request was answered."); }
                    catch (OperationCanceledException) { }
                }
                if (_spawnQuestion == open || _dialogsOpen != 0 || _pendingSpawns != 0 || temporary.Confirmed)
                    throw new InvalidOperationException("A retired token left an active or queued question.");
            }
            finally
            {
                temporary.TokenLifetime.Cancel();
                _paneTeams[leadId] = lead;
            }

            var first = Spawn("grok-auto", "Ceiling");
            var dialog = await Question();
            var view = View(dialog);
            var box = view.Ceiling!;
            // Each level's row: its label, then its agents as their icons are named. An icon of the agent's own stands alone; a letter has the name beside it.
            string Level(Grid row) => Words(row.Children[0]).Single() + ": " + string.Join(", ", ((Panel)row.Children[1]).Children.Select(mark => AutomationProperties.GetName(mark)));
            string[] Agents() => [.. view.Agents!.Children.Select(row => row is Grid level ? Level(level) : string.Join(" ", Words(row)))];
            bool Named() => view.Agents!.Children.OfType<Grid>().SelectMany(row => ((Panel)row.Children[1]).Children).All(mark =>
                AutomationProperties.GetName(mark) is var name && ToolTipService.GetToolTip(mark) as string == name
                && Words(mark).SequenceEqual(_theme.HasAgentImage(name.StartsWith("Grok", StringComparison.Ordinal) ? "grok" : "claude", 20) ? [] : [name[..name.IndexOf(" · ", StringComparison.Ordinal)]]));
            string[] Lines() => [.. Words(view.Profiles)];
            string Covered() => view.CoveredTab!.Text;
            if (!Lines().Any(line => line.StartsWith("Auto · ", StringComparison.Ordinal) && line.EndsWith("Profile grok-auto", StringComparison.Ordinal))
                || !Agents().SequenceEqual(["Up to Auto: Grok · up to Auto · 2 profiles", "Up to Ask: Claude Code · up to Ask · 1 profile"]) || !Named()
                || Covered() != "Covered profiles (3)" || view.Profiles!.Children.Count != 3
                || Words(view.NotCovered).FirstOrDefault() != "Not covered" || !Words(view.NotCovered).Any(line => line.EndsWith("Profile " + customId, StringComparison.Ordinal))
                || !Words(view.CoveredPane).Contains("Manage profiles in Settings → SicTeams"))
                throw new InvalidOperationException("The Auto ceiling's agents or profiles were wrong: " + string.Join(" | ", [.. Agents(), Covered(), .. Lines()]));
            // Headed by the profile's name, never its id. The full task is the tab shown, in the height left; it alone scrolls, unless that is too little.
            var heading = Words(view.Request).ToList();
            bool Shows(bool task) => view.TaskPane.Visibility == (task ? Visibility.Visible : Visibility.Collapsed) && view.CoveredPane.Visibility == (task ? Visibility.Collapsed : Visibility.Visible);
            var taskShown = view.TaskTab!.IsSelected && Shows(task: true);
            // One scroll bar: the reader's where it has room, or else (a short window, large text) the whole question's.
            bool Placed()
            {
                var whole = view.Scroll.ActualHeight - view.Head.ActualHeight - ReaderGap < LeastReader;
                return view.TaskPane.ActualHeight > 0 && view.Scroll.VerticalScrollMode == (whole ? ScrollMode.Auto : ScrollMode.Disabled) && view.TaskPane.VerticalScrollMode == (whole ? ScrollMode.Disabled : ScrollMode.Auto)
                    && (whole || (view.Scroll.ScrollableHeight < 1 && view.TaskPane.ActualHeight >= LeastReader - 4));
            }
            var fits = await EventuallyAsync(Placed);
            view.Tabs!.SelectedItem = view.CoveredTab;
            var turned = await EventuallyAsync(() => Shows(task: false));
            view.Tabs.SelectedItem = view.TaskTab;
            turned &= await EventuallyAsync(() => Shows(task: true));
            // Deny is what Enter presses, and where the keyboard is as the question opens.
            var denies = dialog.DefaultButton == ContentDialogButton.Close && await EventuallyAsync(() =>
                Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(_root.XamlRoot) is Button { Name: "CloseButton" });
            // Allow for the rest is under what scrolls, never in it.
            var pinned = view.Rest is { } pinnedRest && view.Shell.Children.Contains(pinnedRest);
            if (view.Target.Text != "Grok · Auto" || heading.Any(line => line.Contains("grok-auto")) || !heading.Contains("Effort: high requested")
                || !heading.Contains("Ceiling") || heading.Contains("Task") || view.Brief.Text != "Fixture task in full." || !taskShown || !turned || !denies || !pinned
                || !PlainIcons(view.Shell) || !fits)
                throw new InvalidOperationException($"The question was not headed or laid out as it should be: task shown={taskShown} tabs turn={turned} Deny has the keyboard={denies} rest pinned={pinned} whole scrolls={view.Scroll.VerticalScrollMode} by {view.Scroll.ScrollableHeight} of {view.Scroll.ActualHeight} reader={view.TaskPane.ActualHeight} head={view.Head.ActualHeight} in {_root.ActualHeight}: " + string.Join(" | ", heading));
            var copy = Words(view.Shell).Append(dialog.Title as string ?? "").ToList();
            if (copy.FirstOrDefault(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"\byou(r|rs)?\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) is { } addressed)
                throw new InvalidOperationException("The question addresses its reader: " + addressed);
            void Ceiling(string tier) => box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == tier);
            // Read-only: Grok has no Read-only profile, so grok-auto is refused rather than started at Ask (grok-default, which agents
            // may start here, is never put in its place), and Allow stays off. The ceiling can be saved as the default as any other can.
            Ceiling(TeamTiers.ReadOnly);
            var save = view.Save!;
            save.IsChecked = true;
            var readOnlySaves = view.SaveNote!.Text;
            save.IsChecked = false;
            if (dialog.IsPrimaryButtonEnabled || !save.IsEnabled || !readOnlySaves.StartsWith("Save as default changes the default permission ceiling from Ask to Read-only.", StringComparison.Ordinal) || Lines().Length > 0 || view.Custom!.Visibility != Visibility.Collapsed
                || view.Notice.Text != "Grok has no built-in profile at or below Read-only." || Covered() != "Covered profiles (0)"
                || !Agents().Any(line => line.StartsWith("No profile at or below Read-only · ", StringComparison.Ordinal) && line.Contains("Grok")))
                throw new InvalidOperationException("The Read-only ceiling did not refuse Grok: " + string.Join(" | ", [view.Notice.Text, .. Agents(), .. Lines()]));
            Ceiling(TeamTiers.Ask);
            if (Agents().Any(line => line.StartsWith("No profile", StringComparison.Ordinal))) throw new InvalidOperationException("The Ask ceiling kept the Read-only state.");
            var lines = Lines();
            // The custom profile's tick is in view beside its options, above the tabs.
            var tick = view.Custom!.Children.OfType<CheckBox>().Single();
            if (tick.IsChecked != false || view.Custom.Visibility != Visibility.Visible || !view.Head.Children.Contains(view.Custom) || !Words(view.Custom).Any(line => line.StartsWith("Custom options · --permission-mode default", StringComparison.Ordinal))
                || !lines.Any(line => line.StartsWith("Ask · ", StringComparison.Ordinal) && line.EndsWith("Profile grok-default", StringComparison.Ordinal))
                || !lines.Any(line => line.StartsWith("Ask · ", StringComparison.Ordinal) && line.EndsWith("Profile claude-ask", StringComparison.Ordinal))
                || lines.Any(line => line.Contains("Profile grok-auto")) || view.CeilingText!.Text != TeamTiers.Label(TeamTiers.Ask)
                || view.Target.Text != "Grok · Ask" || !view.Notice.Text.StartsWith("Grok · Auto was requested; the Ask ceiling lowers it.", StringComparison.Ordinal)
                || !Agents().SequenceEqual(["Up to Ask: Claude Code · up to Ask · 1 profile, Grok · up to Ask · 1 profile"]) || !Named() || Covered() != "Covered profiles (2)"
                || dialog.Title as string != "Allow sub-agents in this conversation?")
                throw new InvalidOperationException("The question did not follow the selected ceiling: " + string.Join(" | ", [view.Target.Text, view.Notice.Text, .. Agents(), Covered(), .. lines]));
            tick.IsChecked = true;
            if (Covered() != "Covered profiles (3)" || view.Profiles!.Children.Count != 3 || !Lines().Any(line => line.EndsWith("Profile " + customId, StringComparison.Ordinal))
                || view.NotCovered!.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("A selected custom profile was not counted and listed as covered: " + string.Join(" | ", [Covered(), .. Lines()]));
            // It stays selected through every ceiling and Save as default, and cleared once cleared. Saving changes the default ceiling and no profile.
            CheckBox Tick() => view.Custom!.Children.OfType<CheckBox>().Single();
            var kept = true;
            foreach (var tier in new[] { TeamTiers.Auto, TeamTiers.ReadOnly, TeamTiers.Ask }) { Ceiling(tier); kept &= tier == TeamTiers.ReadOnly || Tick().IsChecked == true; }
            save.IsChecked = true;
            kept &= Tick().IsChecked == true && view.Target.Text == "Grok · Ask" && Agents().Any(line => line.Contains("Grok · up to Ask · 1 profile"));
            Tick().IsChecked = false;
            save.IsChecked = false;
            kept &= Tick().IsChecked == false;
            Tick().IsChecked = true;
            if (!kept || !dialog.IsPrimaryButtonEnabled) throw new InvalidOperationException("A custom profile's tick or Grok's profiles did not hold through the ceiling and Save as default: " + string.Join(" | ", [view.Target.Text, .. Agents(), Covered()]));
            Press(FindNamed<Button>(dialog, "PrimaryButton")!);
            var lowered = await first;
            await Close(lowered);
            if (lowered?["profile"]?.GetValue<string>() != "grok-default" || lowered["requested_profile"]?.GetValue<string>() != "grok-auto"
                || lowered["substitution"]?.GetValue<string>().Contains("grok-default") != true)
                throw new InvalidOperationException("The spawn response did not name the lower profile.");

            // Save as default, answered with Allow: said before it is done, on disk after it with every switch as it was, and the ceiling
            // the next conversation's first question opens on. Its approvals are of conversations of their own, put aside again after.
            var (askedIn, savedCeiling) = (lead.Conversation, _preferences.TeamDefaultCeiling);
            try
            {
                static string Switches(IEnumerable<TeamProfile> list) => string.Join(" ", list.Where(item => item.AllowSpawn).Select(item => item.Id));
                var switches = Switches(Profiles);
                lead.Conversation = new(askedIn.SessionId);
                var saving = Spawn("grok-default", "Saved");
                var saveDialog = await Question(dialog);
                var saveView = View(saveDialog);
                var openedAt = (string)((ComboBoxItem)saveView.Ceiling!.SelectedItem).Tag;
                saveView.Ceiling.SelectedItem = saveView.Ceiling.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == TeamTiers.AutoEdit);
                saveView.Save!.IsChecked = true;
                var saveSaid = saveView.SaveNote!.Text;
                Press(FindNamed<Button>(saveDialog, "PrimaryButton")!);
                await Close(await saving);
                var onDisk = SavedPreferences(() => new AppPreferences());
                var stored = Switches(TeamProfiles.Merge(onDisk.TeamProfiles, ToolOfAgent));
                lead.Conversation = new(askedIn.SessionId);
                var reopening = Spawn("grok-default", "Reopened");
                var reopened = await Question(saveDialog);
                var reopenedAt = (string)((ComboBoxItem)View(reopened).Ceiling!.SelectedItem).Tag;
                var grokNamed = View(reopened).Agents!.Children.OfType<Grid>().SelectMany(row => ((Panel)row.Children[1]).Children).Any(mark => AutomationProperties.GetName(mark).StartsWith("Grok · ", StringComparison.Ordinal));
                Press(FindNamed<Button>(reopened, "CloseButton")!);
                try { await reopening; throw new InvalidOperationException("Deny started a sub-agent after a save."); }
                catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.Declined) { }
                if (openedAt != TeamTiers.Ask || reopenedAt != TeamTiers.AutoEdit || !grokNamed || onDisk.TeamDefaultCeiling != TeamTiers.AutoEdit || TeamModeNow != TeamTiers.AutoEdit
                    || !saveSaid.StartsWith("Save as default changes the default permission ceiling from Ask to Auto-edit.", StringComparison.Ordinal) || stored != switches || Switches(Profiles) != switches)
                    throw new InvalidOperationException($"Save as default was not said, kept or opened on: opened at {openedAt} then {reopenedAt}, Grok covered={grokNamed}, said '{saveSaid}', on disk {onDisk.TeamDefaultCeiling} with {stored} on, before {switches}.");
            }
            finally { (lead.Conversation, _preferences.TeamDefaultCeiling) = (askedIn, savedCeiling); SavePreferences(); }

            // A start that arrives while another dialog is open (the setup guide, say) is asked by the settings as that dialog leaves them: the default ceiling it was
            // finished with, and no question at all for a profile switched off in it.
            var (askedBefore, ceilingBefore, profilesBefore, spawnsBefore) = (lead.Conversation, _preferences.TeamDefaultCeiling, _preferences.TeamProfiles, lead.Spawns.ToArray());
            async Task<Task<JsonNode?>> BehindDialogAsync(string role, Action finishes)
            {
                _dialogsOpen++;
                Task<JsonNode?> waiting;
                try
                {
                    waiting = Spawn("grok-default", role);
                    if (!await EventuallyAsync(() => _spawnAwaitsDialog || waiting.IsCompleted) || waiting.IsCompleted || _spawnQuestion is not null)
                        throw new InvalidOperationException("A start did not wait for the dialog that was open.");
                    finishes();
                }
                finally { _dialogsOpen--; }
                return waiting;
            }
            try
            {
                lead.Conversation = new(askedBefore.SessionId);
                _preferences.TeamDefaultCeiling = TeamTiers.Auto;
                var behind = await BehindDialogAsync("Behind a dialog", () => _preferences.TeamDefaultCeiling = TeamTiers.Ask);
                var after = await Question(dialog);
                var openedOn = (string)((ComboBoxItem)View(after).Ceiling!.SelectedItem).Tag;
                Press(FindNamed<Button>(after, "CloseButton")!);
                try { await behind; throw new InvalidOperationException("Deny started a sub-agent that had waited for a dialog."); }
                catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.Declined) { }
                if (openedOn != TeamTiers.Ask) throw new InvalidOperationException("A question that waited for a dialog opened on the default ceiling from before it: " + openedOn + ".");
                var switchedOff = await BehindDialogAsync("Switched off behind a dialog",
                    () => _preferences.TeamProfiles = [.. Profiles.Select(item => item.Id == "grok-default" ? item with { AllowSpawn = false } : item)]);
                try { await switchedOff; throw new InvalidOperationException("A profile switched off while its start waited for a dialog was started."); }
                catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.ProfileManualOnly) { }
                if (_spawnQuestion is not null || _dialogsOpen != 0) throw new InvalidOperationException("A profile switched off while its start waited for a dialog was asked about.");
            }
            finally
            {
                (lead.Conversation, _preferences.TeamDefaultCeiling, _preferences.TeamProfiles) = (askedBefore, ceilingBefore, profilesBefore);
                lead.Spawns.Clear();
                lead.Spawns.AddRange(spawnsBefore);
            }

            // Never (while Direct is on): a built-in starts with no question and no approval, lowered to the default level where it is higher and refused where nothing fits, and a
            // custom profile is asked about still. Every time chosen while a start is prepared, or a lower level, takes it back.
            var (askedAt, levelBefore, approvedBefore, chargedBefore) = (_preferences.TeamSpawnPrompt, _preferences.TeamDefaultCeiling, lead.Conversation, lead.Spawns.ToArray());
            try
            {
                lead.Conversation = new(approvedBefore.SessionId);
                (_preferences.TeamSpawnPrompt, _preferences.TeamDefaultCeiling) = (SpawnPrompts.Never, TeamTiers.Ask);
                var unasked = await Spawn("grok-auto", "Unasked").WaitAsync(TimeSpan.FromSeconds(60));
                await Close(unasked);
                if (_spawnQuestion is not null || unasked?["profile"]?.GetValue<string>() != "grok-default" || unasked["requested_profile"]?.GetValue<string>() != "grok-auto" || lead.Conversation.Consent is not null)
                    throw new InvalidOperationException("Never did not start a built-in unasked at the default level: " + unasked?.ToJsonString() + ".");
                _preferences.TeamDefaultCeiling = TeamTiers.ReadOnly;
                try { await Spawn("grok-default", "Nothing fits").WaitAsync(TimeSpan.FromSeconds(60)); throw new InvalidOperationException("Never started a profile above the default level."); }
                catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.Unavailable) { }
                _preferences.TeamDefaultCeiling = TeamTiers.Ask;
                var stillAsked = Spawn(customId, "Custom under Never");
                var customQuestion = await Question(dialog);
                var customTick = View(customQuestion).Custom!.Children.OfType<CheckBox>().Single();
                var needsTick = customTick.IsChecked == false && !customQuestion.IsPrimaryButtonEnabled;
                var offersRest = View(customQuestion).Rest is not null;
                Press(FindNamed<Button>(customQuestion, "CloseButton")!);
                try { await stillAsked; throw new InvalidOperationException("Deny started a custom profile under Never."); }
                catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.Declined) { }
                if (!needsTick || offersRest) throw new InvalidOperationException($"A custom profile under Never is asked about at every start: needs its own tick={needsTick}, Allow for the rest offered={offersRest}.");
                foreach (var change in new Action[] { () => _preferences.TeamSpawnPrompt = SpawnPrompts.Every, () => _preferences.TeamDefaultCeiling = TeamTiers.ReadOnly })
                {
                    (_preferences.TeamSpawnPrompt, _preferences.TeamDefaultCeiling) = (SpawnPrompts.Never, TeamTiers.Ask);
                    _launchBegins = _ => change();
                    try { await Spawn("grok-default", "Taken back").WaitAsync(TimeSpan.FromSeconds(60)); throw new InvalidOperationException("A start Never allowed went on after that was taken back."); }
                    catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.SettingsChanged) { }
                    finally { _launchBegins = null; }
                }
                if (_spawnQuestion is not null || lead.Reserved != 0 || _pendingSpawns != 0) throw new InvalidOperationException($"Never left something behind: reserved={lead.Reserved} queued={_pendingSpawns}.");
            }
            finally
            {
                (_preferences.TeamSpawnPrompt, _preferences.TeamDefaultCeiling, lead.Conversation) = (askedAt, levelBefore, approvedBefore);
                lead.Spawns.Clear();
                lead.Spawns.AddRange(chargedBefore);
            }
            await _smokeTimings.SectionAsync("yolo", () => CheckYoloSubAgentAsync(lead, Spawn, () => Question(dialog), Close));

            var changing = Spawn(customId, "Settings change");
            var updating = await Question(dialog);
            var original = _preferences.TeamProfiles;
            try
            {
                _preferences.TeamProfiles = [.. Profiles.Select(item => item.Id == customId ? item with { Arguments = ["--permission-mode", "auto"] } : item)];
                Press(FindNamed<Button>(updating, "PrimaryButton")!);
                try { await changing; throw new InvalidOperationException("A changed profile started without consent."); }
                catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.SettingsChanged) { }
            }
            finally { _preferences.TeamProfiles = original; }
            // A later start the held ceiling lowers says so too, in its own question.
            var lowering = Spawn("grok-auto", "Lowered");
            var lowers = await Question(updating);
            var (lowerView, said) = (View(lowers), Words(View(lowers).Request).ToList());
            Press(FindNamed<Button>(lowers, "CloseButton")!);
            try { await lowering; throw new InvalidOperationException("Deny started a lowered sub-agent."); }
            catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.Declined) { }
            if (lowerView.Target.Text != "Grok · Ask" || !lowerView.Notice.Text.StartsWith("Grok · Auto was requested; the Ask ceiling lowers it.", StringComparison.Ordinal)
                || lowerView.Ceiling is not null || lowerView.Tabs is not null || !said.Any(line => line.EndsWith("Profile grok-default", StringComparison.Ordinal)))
                throw new InvalidOperationException("A later start's question did not say that the ceiling lowers it: " + string.Join(" | ", said));
            var charged = lead.Spawns.Count;
            var denied = Spawn(customId, "Denied");
            var later = Spawn(customId, "Allowed");
            var next = await Question(dialog);
            if (later.IsCompleted || _pendingSpawns != 2 || View(next) is not { Brief.Text: "Fixture task in full.", TaskPane.Visibility: Visibility.Visible })
                throw new InvalidOperationException("The questions did not queue with the full task.");
            Press(FindNamed<Button>(next, "CloseButton")!);
            try { await denied; throw new InvalidOperationException("Deny started a sub-agent."); }
            catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.Declined) { }
            var last = await Question(next);
            if (lead.Spawns.Count != charged + 2) throw new InvalidOperationException("A denied question did not count toward the hourly limit.");
            Press(View(last).Rest!);
            await Close(await later);
            if (!lead.Conversation.AllowRest || _pendingSpawns != 0) throw new InvalidOperationException("The conversation did not keep Allow for the rest.");

            // A worktree launch whose approval is replaced after its worktree is made, before its pane: refused, and the worktree, its
            // branch, the reservation and the queue all go, with no pane added.
            var approval = lead.Conversation.Consent!;
            var (grantedFor, restFor) = (lead.Conversation.GrantedFor, lead.Conversation.RestFor);
            if (grantedFor is null || restFor != grantedFor) throw new InvalidOperationException("The approval and Allow for the rest were not granted for the lead's conversation.");
            var paneCount = AllPanes.Count();
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _spawnCommitPause = async () => { paused.TrySetResult(); await resume.Task; };
            try
            {
                var replaced = QueuedSpawnAsync(Arrived(leadId), new JsonObject
                {
                    ["profile"] = customId, ["role"] = "Replaced", ["task"] = "Fixture task in full.", ["folder"] = repo, ["worktree"] = true
                }, stop.Token);
                await Task.WhenAny(paused.Task, replaced).WaitAsync(TimeSpan.FromSeconds(30));
                if (!paused.Task.IsCompleted) throw new InvalidOperationException("The worktree launch ended before its pane: " + (replaced.Exception?.InnerException?.Message ?? "no error") + ".");
                if (lead.Reserved != 1 || await TeamSmokeWorktreeCountAsync(repo) != 2)
                    throw new InvalidOperationException($"The worktree launch did not hold its slot and worktree: reserved={lead.Reserved}.");
                lead.Conversation.Approve(new TeamConsent(approval.Tier, [], []), grantedFor, allowRest: true);
                resume.SetResult();
                try { await replaced; throw new InvalidOperationException("A launch whose approval was replaced started."); }
                catch (TeamRefusal refusal) when (refusal.Reason == TeamRefusal.SettingsChanged) { }
            }
            finally
            {
                _spawnCommitPause = null;
                resume.TrySetResult();
                lead.Conversation.Approve(approval, grantedFor, allowRest: true);
            }
            var worktreeGone = false;
            for (var attempt = 0; attempt < 50 && !worktreeGone; attempt++)
            {
                worktreeGone = await TeamSmokeWorktreeCountAsync(repo) == 1;
                if (!worktreeGone) await Task.Delay(200);
            }
            var branches = (await TeamSmokeGitRunAsync(repo, "branch", "--format=%(refname:short)")).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!worktreeGone || branches.Length != 1 || lead.Reserved != 0 || _pendingSpawns != 0 || AllPanes.Count() != paneCount)
                throw new InvalidOperationException($"A refused worktree launch left something behind: worktree gone={worktreeGone} branches={string.Join(" ", branches)} reserved={lead.Reserved} queued={_pendingSpawns} panes {paneCount}→{AllPanes.Count()}.");

            // SicTerm is to quit while a launch with a worktree is prepared: refused, with nothing left of it, and so is one asked for from then on.
            var quitPauses = 0;
            _spawnCommitPause = () => { quitPauses++; FreezeTeamRecords(); return Task.CompletedTask; };
            try
            {
                for (var asked = 0; asked < 2; asked++)
                {
                    try
                    {
                        await QueuedSpawnAsync(Arrived(leadId), new JsonObject { ["profile"] = customId, ["role"] = "Late", ["task"] = "Fixture task in full.", ["folder"] = repo, ["worktree"] = true }, stop.Token);
                        throw new InvalidOperationException("A sub-agent started though SicTerm was to quit.");
                    }
                    catch (TeamRefusal refusal) when (refusal.Message == QuittingText) { }
                }
            }
            finally { _spawnCommitPause = null; ThawTeamRecords(); }
            var lateGone = false;
            for (var attempt = 0; attempt < 50 && !lateGone; attempt++)
            {
                lateGone = await TeamSmokeWorktreeCountAsync(repo) == 1;
                if (!lateGone) await Task.Delay(200);
            }
            if (!lateGone || quitPauses != 1 || lead.Reserved != 0 || _pendingSpawns != 0 || AllPanes.Count() != paneCount)
                throw new InvalidOperationException($"A launch refused since SicTerm was to quit left something behind: worktree gone={lateGone} prepared={quitPauses} reserved={lead.Reserved} queued={_pendingSpawns} panes {paneCount}→{AllPanes.Count()}.");

            // A sub-agent of a lead whose tab is not showing starts headless, without its tab ever being selected, and gives back its slot.
            var leadPane = PaneById(leadId)!;
            var shownBefore = SelectedHost;
            var elsewhere = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams smoke · elsewhere",
                [new SavedPane(Guid.NewGuid().ToString("N"), "shell", "SicTeams smoke · elsewhere", leadPane.Descriptor.WorkingDirectory, "")]), select: true);
            try
            {
                var hidden = await Spawn(customId, "Hidden").WaitAsync(TimeSpan.FromSeconds(60));
                var childId = TeamIds.TryParsePane(hidden?["pane"]?.GetValue<string>() ?? "", out _, out var parsed) ? parsed : null;
                var child = childId is null ? null : PaneById(childId);
                var started = child is { IsRunning: true } && ReferenceEquals(SelectedHost, elsewhere) && !ReferenceEquals(HostOf(child), elsewhere)
                    && lead.Reserved == 0 && _paneTeams.GetValueOrDefault(childId!)?.Launching == false;
                await Close(hidden);
                if (!started) throw new InvalidOperationException($"A sub-agent in a tab not showing did not start on its own: pane={childId} running={child?.IsRunning} reserved={lead.Reserved}.");
            }
            finally
            {
                if (_open.ContainsKey(elsewhere.Item)) await CloseTabAsync(elsewhere.Item, decided: true);
                if (shownBefore is not null && _tabs.TabItems.Contains(shownBefore.Item)) _tabs.SelectedItem = shownBefore.Item;
            }
        }
        finally
        {
            stop.Cancel();
            _spawnQuestion?.Hide();
        }
    }

    /// <summary>The worktrees git lists for <paramref name="repo"/>, its own included.</summary>
    private static async Task<int> TeamSmokeWorktreeCountAsync(string repo) =>
        (await TeamSmokeGitRunAsync(repo, "worktree", "list", "--porcelain")).Output.Split('\n').Count(line => line.StartsWith("worktree ", StringComparison.Ordinal));

    private static async Task CheckTeamControlMenuAsync(SessionPane pane, ChildTurns? turns)
    {
        var count = pane.UserInput.Count;
        foreach (var (before, label, after, nextLabel) in new[]
        {
            (ChildControl.Lead, "Take over", ChildControl.User, "Hand back"),
            (ChildControl.User, "Hand back", ChildControl.Lead, "Take over")
        })
        {
            var menu = pane.ShowContextMenu(new(10, 10, false))!;
            var closed = false;
            menu.Closed += (_, _) => closed = true;
            try
            {
                if (!await EventuallyAsync(() => menu.IsOpen)) throw new InvalidOperationException("The team pane menu did not open.");
                var item = menu.Items.OfType<Microsoft.UI.Xaml.Controls.MenuFlyoutItem>().SingleOrDefault(entry => entry.Text is "Take over" or "Hand back");
                if (turns is null)
                {
                    if (item is not null) throw new InvalidOperationException("A pane without a lead offered a team control.");
                }
                else
                {
                    if (item?.Text != label || !await EventuallyAsync(() => item.IsLoaded) || turns.Control != before || pane.UserInput.Count != count)
                        throw new InvalidOperationException($"Opening the menu should offer {label} without changing control or counting input.");
                    new Microsoft.UI.Xaml.Automation.Peers.MenuFlyoutItemAutomationPeer(item).Invoke();
                    if (!await EventuallyAsync(() => turns.Control == after && pane.TeamShown.Control == nextLabel))
                        throw new InvalidOperationException($"The menu's {label} did not update control and the pane header.");
                }
            }
            finally { menu.Hide(); }
            if (!await EventuallyAsync(() => closed) || pane.UserInput.Count != count)
                throw new InvalidOperationException("The team menu did not close without sending input.");
            if (turns is null) break;
        }
    }

    /// <summary>
    /// Several panes resumed at once never give a sub-agent the keyboard: one that had it, waiting, gives it to its lead, and a lead that
    /// has it keeps it all along, so whatever is typed meanwhile arrives there. Its page says so itself, by the terminal's focus reports.
    /// </summary>
    private async Task CheckStartsTogetherAsync(string data)
    {
        SavedPane Fixture(string title) => new(Guid.NewGuid().ToString("N"), "shell", "SicTeams smoke · together " + title, data, "");
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams smoke · together", [Fixture("lead"), Fixture("first"), Fixture("second")]), select: true);
        var lead = host.Panes[0];
        SessionPane[] children = [host.Panes[1], host.Panes[2]];
        var leadId = lead.Descriptor.Id;
        async Task ResumeAsync(string step, bool keeps)
        {
            var taken = await KeyboardMovesAsync(lead, () => ResumeGroupAsync(host.Saved, SmokeStart));
            if (!host.Panes.All(pane => pane.IsRunning) || _activePane != lead || !lead.Terminal!.HasFocus || taken.Any(move => keeps || move.StartsWith("another", StringComparison.Ordinal)))
                throw new InvalidOperationException($"Panes resumed together did not leave the keyboard with the lead, {step}: running={host.Panes.Count(pane => pane.IsRunning)} active is lead={_activePane == lead} "
                    + $"lead has it={lead.Terminal?.HasFocus} moves=[{string.Join(", ", taken)}].");
        }
        try
        {
            _paneTeams[leadId] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude" };
            foreach (var child in children) AddChild(leadId, child.Descriptor.Id, "claude", Profiles.First(profile => profile.Agent == "claude"), "Together", DateTimeOffset.UtcNow);
            ChoosePane(children[1]);
            children[1].FocusInput();
            await WaitForAsync(() => Task.FromResult(_activePane == children[1] && children[1].HoldsFocus()));
            await ResumeAsync("a waiting sub-agent having it", keeps: false);

            foreach (var child in children) await child.Terminal!.StopAsync();
            await WaitForAsync(() => Task.FromResult(children.All(child => !child.IsRunning)));
            await WaitForAsync(async () => (await lead.Terminal!.ReadScreenAsync()).Contains("READY") && (await lead.Terminal.ReadCursorAsync()).Focused);
            await ResumeAsync("the lead having it", keeps: true);
        }
        finally
        {
            if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            foreach (var pane in host.Panes.Prepend(lead).Concat(children)) _paneTeams.Remove(pane.Descriptor.Id);
            _comms.Forget(leadId);
        }
    }

    /// <summary>
    /// Several panes resumed at once leave the keyboard where the user has it or puts it meanwhile: on the tab strip, or in a pane's name
    /// box. Given to a pane, from the rail's Resume all or from nowhere, it goes to one that is no sub-agent, and in a tab of sub-agents
    /// alone, their lead in another, it is held where no key reaches a program.
    /// </summary>
    private async Task CheckStartsKeepKeyboardAsync(string data)
    {
        SavedPane Fixture(string title) => new(Guid.NewGuid().ToString("N"), "shell", "SicTeams smoke · resumed " + title, data, "");
        TabHost Tab(string title, bool select, params string[] panes) =>
            CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams smoke · resumed " + title, [.. panes.Select(Fixture)]), select: select);
        async Task TogetherAsync(TabHost host)
        {
            await StartTogetherAsync(() => Task.WhenAll(host.Panes.Select(pane => ResumePaneAsync(pane, SmokeStart with { Together = true }))));
            if (!host.Panes.All(pane => pane.IsRunning)) throw new InvalidOperationException("The panes resumed together did not all start.");
        }
        async Task StopAsync(TabHost host)
        {
            foreach (var pane in host.Panes) await pane.Terminal!.StopAsync();
            await WaitForAsync(() => Task.FromResult(host.Panes.All(pane => !pane.IsRunning)));
        }
        object? Focused() => Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(_root.XamlRoot);
        async Task FocusAsync(Control control)
        {
            await WaitForAsync(() => Task.FromResult(SelectedHost!.Panes.All(pane => pane.IsLoaded) && control.IsLoaded && control.IsEnabled && control.Focus(FocusState.Programmatic) && ReferenceEquals(Focused(), control)));
        }
        static bool ToTerminal(string move) => move.EndsWith("WebView2", StringComparison.Ordinal);
        var misses = new List<string>();
        void Expect(string step, bool kept, List<string> moves)
        {
            if (!kept) misses.Add($"{step} (moves=[{string.Join(", ", moves)}] now on {Focused()?.GetType().Name ?? "nothing"})");
        }
        var hosts = new List<TabHost>();
        var members = new List<string>();
        var nowhere = new ScrollViewer { IsTabStop = true, Width = 1, Height = 1 };
        try
        {
            var away = Tab("lead", false, "lead");
            hosts.Add(away);
            var leadId = away.Panes[0].Descriptor.Id;
            members.Add(leadId);
            _paneTeams[leadId] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude" };
            void Child(SessionPane pane)
            {
                members.Add(pane.Descriptor.Id);
                AddChild(leadId, pane.Descriptor.Id, "claude", Profiles.First(profile => profile.Agent == "claude"), "Resumed", DateTimeOffset.UtcNow);
            }

            // Sub-agents alone, from the rail's button and then with the keyboard nowhere.
            var apart = Tab("apart", true, "first", "second");
            hosts.Add(apart);
            foreach (var pane in apart.Panes) Child(pane);
            _root.Children.Add(nowhere);
            UpdateStatus();
            foreach (var (from, control) in new (string, Control)[] { ("the rail's button", _railItems["resume"].Button), ("nowhere", nowhere) })
            {
                await FocusAsync(control);
                var given = await KeyboardMovesAsync(apart.Panes[0], () => TogetherAsync(apart));
                Expect("sub-agents alone, the keyboard from " + from, FocusedPane(apart).KeyboardWaits && !given.Any(ToTerminal), given);
                await StopAsync(apart);
            }

            // One the user chose runs on while the rail's button starts the other: it is still theirs, and has the keyboard back.
            var first = apart.Panes[0];
            await TogetherAsync(apart);
            ChoosePane(first);
            first.FocusInput();
            await WaitForAsync(() => Task.FromResult(first.Terminal!.HasFocus));
            await apart.Panes[1].Terminal!.StopAsync();
            await WaitForAsync(() => Task.FromResult(!apart.Panes[1].IsRunning));
            UpdateStatus();
            await FocusAsync(_railItems["resume"].Button);
            var other = await KeyboardMovesAsync(first, () => StartTogetherAsync(() => ResumePaneAsync(apart.Panes[1], SmokeStart with { Together = true })));
            Expect("a chosen sub-agent that runs on, the keyboard from the rail's button", apart.Panes[1].IsRunning && _activePane == first && first.Chosen && first.Terminal!.HasFocus && !apart.Panes[1].Chosen, other);
            await StopAsync(apart);

            // Resume all from the menu of their tab, opened from the keyboard: as the menu closes, the keyboard goes back to the tab.
            foreach (var chosen in new[] { false, true })
            {
                if (chosen) ChoosePane(first);
                var menu = (MenuFlyout)apart.Item.ContextFlyout;
                ShowTabMenu();
                await WaitForAsync(() => Task.FromResult(menu.IsOpen));
                var resumed = await KeyboardMovesAsync(first, async () =>
                {
                    var starts = TogetherAsync(apart);
                    menu.Hide();
                    await starts;
                });
                Expect("sub-agents alone, their tab's menu closing, one chosen before: " + chosen, FocusedPane(apart).KeyboardWaits && !resumed.Any(ToTerminal), resumed);
                await StopAsync(apart);
            }

            // A pane becomes a sub-agent as it is started, the keyboard in its placeholder.
            var late = Tab("late", true, "late", "sixth");
            hosts.Add(late);
            Child(late.Panes[1]);
            await WaitForAsync(() => Task.FromResult(late.Panes[0].HoldsKeys()));
            var joined = await KeyboardMovesAsync(late.Panes[0], () => StartTogetherAsync(async () =>
            {
                Child(late.Panes[0]);
                return await Task.WhenAll(late.Panes.Select(pane => ResumePaneAsync(pane, SmokeStart with { Together = true })));
            }));
            Expect("a pane that becomes a sub-agent as it starts", late.Panes.All(pane => pane.IsRunning) && FocusedPane(late).KeyboardWaits && !joined.Any(ToTerminal), joined);

            // The strip has the keyboard, and the zoom is on a sub-agent that waits to start.
            var zoomWas = _zoomOn;
            await StopAsync(late);
            ShowHost(late);
            SetZoomOn(true, late, late.Panes[0]);
            late.Item.Focus(FocusState.Keyboard);
            joined = await KeyboardMovesAsync(late.Panes[0], () => TogetherAsync(late));
            Expect("the tab strip, the zoom on a sub-agent", KeyboardOnStrip() && joined.Count == 0, joined);
            SetZoomOn(false, late, late.Panes[0]);
            if (zoomWas) SetZoomOn(true, late, late.Panes[0]);

            // A sub-agent beside a pane that is none.
            var beside = Tab("beside", true, "third", "plain");
            hosts.Add(beside);
            var (child, plain) = (beside.Panes[0], beside.Panes[1]);
            Child(child);
            SetActivePane(child);
            UpdateStatus();
            await FocusAsync(_railItems["resume"].Button);
            var moves = await KeyboardMovesAsync(plain, () => TogetherAsync(beside));
            Expect("a sub-agent beside another pane, the keyboard from the rail's button",
                _activePane == plain && plain.Terminal!.HasFocus && !moves.Any(move => move.StartsWith("another", StringComparison.Ordinal)), moves);

            // The user goes to the tab strip while they start.
            await StopAsync(beside);
            SetActivePane(plain);
            plain.FocusInput();
            await WaitForAsync(() => Task.FromResult(plain.HoldsFocus()));
            moves = await KeyboardMovesAsync(plain, async () =>
            {
                var starts = TogetherAsync(beside);
                beside.Item.Focus(FocusState.Keyboard);
                await starts;
            });
            Expect("the tab strip, gone to meanwhile", KeyboardOnStrip() && !moves.Any(ToTerminal), moves);

            // A pane is being renamed as they start, and one that had the keyboard is renamed while it starts.
            foreach (var pane in new[] { plain, child })
            {
                await StopAsync(beside);
                SetActivePane(pane);
                pane.BeginRename();
                var editor = pane.Editor!;
                await WaitForAsync(() => Task.FromResult(ReferenceEquals(Focused(), editor)));
                moves = await KeyboardMovesAsync(pane, () => TogetherAsync(beside));
                Expect("the name box of " + (pane == child ? "a sub-agent" : "a pane"), pane.Editor == editor && ReferenceEquals(Focused(), editor) && moves.Count == 0, moves);
                await pane.EndRenameAsync(commit: false, refocus: false);
            }
            await StopAsync(beside);
            SetActivePane(plain);
            plain.FocusInput();
            await WaitForAsync(() => Task.FromResult(plain.HoldsFocus()));
            TextBox? opened = null;
            void Rename(object sender, RoutedEventArgs args)
            {
                if (opened is not null || !plain.KeyboardWaits) return;
                plain.BeginRename();
                opened = plain.Editor;
            }
            plain.GotFocus += Rename;
            try { moves = await KeyboardMovesAsync(plain, () => TogetherAsync(beside)); }
            finally { plain.GotFocus -= Rename; }
            Expect("the name box, opened meanwhile", opened is not null && plain.Editor == opened && ReferenceEquals(Focused(), opened) && !moves.Any(ToTerminal), moves);
            await plain.EndRenameAsync(commit: false, refocus: false);

            if (misses.Count > 0) throw new InvalidOperationException("Panes resumed together did not leave the keyboard where it belongs: " + string.Join("; ", misses) + ".");
        }
        finally
        {
            _root.Children.Remove(nowhere);
            foreach (var host in hosts.Where(host => _open.ContainsKey(host.Item)).Reverse()) await CloseTabAsync(host.Item, decided: true);
            foreach (var id in members) { _paneTeams.Remove(id); _comms.Forget(id); }
        }
    }

    /// <summary>
    /// Has the page of <paramref name="terminal"/> report its focus from now on, and returns once it is ready for that to be watched: the page's focus is as the
    /// window has it, and the report it sends of itself as it is asked for them has come.
    /// </summary>
    private static async Task FocusReportsOnAsync(TerminalView terminal)
    {
        // A focus or blur still on its way to the page would be taken for one that came of what is watched. Where the two do not agree, as in a window that is not in front, it has had its time.
        for (var waited = 0; waited < 200 && (await terminal.ReadCursorAsync()).Focused != terminal.HasFocus; waited += 20) await Task.Delay(20);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void First(TerminalInput input) { if (input.Data is "\u001b[I" or "\u001b[O") reported.TrySetResult(); }
        terminal.Input += First;
        try
        {
            await terminal.RenderToEndAsync("\u001b[?1004h");
            if (!await SmokeWait.FinishesWithinAsync(reported.Task, TimeSpan.FromSeconds(3))) throw new InvalidOperationException("A terminal's page did not report its focus when it was asked to.");
        }
        finally { terminal.Input -= First; }
    }

    /// <summary>
    /// Every move of the keyboard while <paramref name="act"/> runs and a little after it, and every focus and blur the page of
    /// <paramref name="pane"/> reports meanwhile: none, when each key typed in it arrives there. One taken and given back is seen too.
    /// </summary>
    private static async Task<List<string>> KeyboardMovesAsync(SessionPane pane, Func<Task> act)
    {
        var moves = new List<string>();
        void Moving(object? _, Microsoft.UI.Xaml.Input.GettingFocusEventArgs args)
        {
            for (var element = args.NewFocusedElement; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
                if (element is SessionPane to) { moves.Add((to == pane ? "its own " : "another's ") + args.NewFocusedElement!.GetType().Name); return; }
            moves.Add("elsewhere, " + (args.NewFocusedElement?.GetType().Name ?? "nothing"));
        }
        void Report(TerminalInput input) { if (input.Data is "\u001b[I" or "\u001b[O") moves.Add(input.Data == "\u001b[I" ? "its page has the focus" : "its page lost the focus"); }
        var terminal = pane.Terminal is { IsRunning: true } running ? running : null;
        if (terminal is not null)
        {
            await FocusReportsOnAsync(terminal);
            terminal.Input += Report;
        }
        Microsoft.UI.Xaml.Input.FocusManager.GettingFocus += Moving;
        try { await act(); await Task.Delay(300); }
        finally
        {
            Microsoft.UI.Xaml.Input.FocusManager.GettingFocus -= Moving;
            if (terminal is not null) terminal.Input -= Report;
        }
        return moves;
    }

    /// <summary>
    /// The other ways the keyboard could leave the lead or come to a sub-agent the user had not gone to: a sub-agent joining the tab of a
    /// zoomed lead, one opened in a workspace not shown, and one closed by its lead, with the lead beside it, without it, and with its tab;
    /// a tab gone back to, a menu that closes, a control that goes with the keyboard on it, and a team record that comes to a running pane.
    /// The user's own ways to a sub-agent all give it the keyboard, and a tab gives it back to the one they chose until that is started again.
    /// </summary>
    private async Task CheckKeyboardStaysAsync(string data)
    {
        SavedPane Fixture(string title, string? folder = null) => new(Guid.NewGuid().ToString("N"), "shell", "SicTeams smoke · keyboard " + title, folder ?? data, "");
        TabHost Tab(string title, bool select, params SavedPane[] panes) => CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "SicTeams smoke · keyboard " + title, [.. panes]), select: select);
        async Task StartAsync(SessionPane pane)
        {
            await pane.StartAsync(CreateShellRequest(SmokeShellArguments, data), SmokeStart, takeKeyboard: false);
            await WaitForAsync(async () => (await pane.Terminal!.ReadScreenAsync()).Contains("READY"));
        }
        async Task GoToAsync(SessionPane pane)
        {
            GoToPane(pane);
            await WaitForAsync(async () => _activePane == pane && pane.Terminal!.HasFocus && (await pane.Terminal.ReadCursorAsync()).Focused);
        }
        var hosts = new List<TabHost>();
        var members = new List<string>();
        var zoomWas = _zoomOn;
        try
        {
            // The lead alone in its tab and zoomed, then a first sub-agent and a second.
            var host = Tab("lead", true, Fixture("lead"));
            hosts.Add(host);
            var lead = host.Panes[0];
            members.Add(lead.Descriptor.Id);
            _paneTeams[lead.Descriptor.Id] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude" };
            void Child(SessionPane pane)
            {
                members.Add(pane.Descriptor.Id);
                AddChild(lead.Descriptor.Id, pane.Descriptor.Id, "claude", Profiles.First(profile => profile.Agent == "claude"), "Keyboard", DateTimeOffset.UtcNow);
            }
            await StartAsync(lead);
            SetZoomOn(true, host, lead);
            await GoToAsync(lead);
            var children = new List<SessionPane>();
            foreach (var title in new[] { "first", "second" })
            {
                var moves = await KeyboardMovesAsync(lead, async () =>
                {
                    var child = AddPane(host, Fixture(title), children.LastOrDefault() ?? lead, children.Count == 0 ? PaneSplit.Columns : PaneSplit.Rows);
                    children.Add(child);
                    Child(child);
                    await StartAsync(child);
                });
                if (moves.Count > 0 || _activePane != lead || !lead.Terminal!.HasFocus || host.Content.Zoomed != lead.Descriptor.Id || host.Content.Panes.Last() != lead)
                    throw new InvalidOperationException($"A zoomed lead did not keep the keyboard as its {title} sub-agent joined its tab: moves=[{string.Join(", ", moves)}] active is lead={_activePane == lead} "
                        + $"lead has it={lead.Terminal!.HasFocus} lead zoomed={host.Content.Zoomed == lead.Descriptor.Id} lead drawn last={host.Content.Panes.Last() == lead}.");
                // Zoomed and put back, each once, before the next joins: only then do the terminals no longer follow their layers (PaneCanvas.KeepZoomedLast).
                foreach (var pane in new[] { children[^1], lead }) { SetZoomOn(false, host, lead); SetZoomOn(true, host, pane); await GoToAsync(pane); }
            }
            SetZoomOn(false, host, lead);

            // The lead closes the one with the keyboard, focused after the other sub-agent.
            await GoToAsync(children[0]);
            await GoToAsync(children[1]);
            var closed = await KeyboardMovesAsync(lead, () => ClosePaneAsync(host, children[1], decided: true));
            if (host.Panes.Contains(children[1]) || _activePane != lead || !lead.Terminal!.HasFocus || closed.Any(move => !move.StartsWith("its ", StringComparison.Ordinal)))
                throw new InvalidOperationException($"A sub-agent its lead closed did not leave the keyboard to the lead: moves=[{string.Join(", ", closed)}] active is lead={_activePane == lead} lead has it={lead.Terminal!.HasFocus}.");

            // Two in a tab of their own: the other takes no key; nor does the tab shown once the last has gone with its tab.
            var apart = Tab("apart", true, Fixture("third"), Fixture("fourth"));
            hosts.Add(apart);
            var (third, fourth) = (apart.Panes[0], apart.Panes[1]);
            foreach (var pane in new[] { third, fourth }) { Child(pane); await StartAsync(pane); }
            var misses = new List<string>();
            bool Held() => SelectedHost == apart && FocusedPane(apart).KeyboardWaits;
            static bool ToTerminal(string move) => move.EndsWith("WebView2", StringComparison.Ordinal);
            void Must(bool holds, string what, List<string>? moves = null)
            {
                if (!holds) misses.Add($"{what} (moves=[{string.Join(", ", moves ?? [])}] now on {Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(_root.XamlRoot)?.GetType().Name ?? "nothing"} "
                    + $"active is third={_activePane == third} fourth={_activePane == fourth} lead={_activePane == lead} shown={SelectedHost?.Saved.Title}).");
            }
            async Task<List<string>> AwayAndBackAsync(TabHost to)
            {
                _tabs.SelectedItem = host.Item;
                await WaitForAsync(() => Task.FromResult(lead.IsLoaded && lead.Terminal!.HasFocus));
                return await KeyboardMovesAsync(lead, () => { _tabs.SelectedItem = to.Item; return Task.CompletedTask; });
            }

            // Their tab gone back to: held, unless the user had chosen one, and held again once that one is started again by anything else.
            var back = await AwayAndBackAsync(apart);
            Must(Held() && !back.Any(ToTerminal), "a tab gone back to gave it to one nobody chose", back);
            await GoToAsync(third);
            back = await AwayAndBackAsync(apart);
            Must(_activePane == third && third.Terminal!.HasFocus, "a tab gone back to did not give it back to the one the user had chosen", back);
            await third.Terminal!.StopAsync();
            await WaitForAsync(() => Task.FromResult(!third.IsRunning));
            back = await KeyboardMovesAsync(lead, () => StartAsync(third));
            Must(Held() && !back.Any(ToTerminal), "one started again by its lead kept it", back);
            back = await AwayAndBackAsync(apart);
            Must(Held() && !back.Any(ToTerminal), "a tab gone back to gave it to one started again since it was chosen", back);
            // A sub-agent beside its lead, the last the user looked at there.
            await GoToAsync(children[0]);
            children[0].Chosen = false;
            _tabs.SelectedItem = apart.Item;
            Must(await EventuallyAsync(Held), "their tab, shown from beside the lead, did not hold it");
            back = await KeyboardMovesAsync(lead, () => { _tabs.SelectedItem = host.Item; return Task.CompletedTask; });
            Must(_activePane == lead && lead.Terminal!.HasFocus && !back.Any(move => move.StartsWith("another", StringComparison.Ordinal)), "the tab of the lead did not give it to the lead", back);

            // What had it goes, and WinUI looks for the next control: from the keyboard, by the pointer, and by itself.
            foreach (var state in new[] { FocusState.Keyboard, FocusState.Pointer, FocusState.Programmatic })
                foreach (var disabled in new[] { true, false })
                {
                    _tabs.SelectedItem = apart.Item;
                    Must(await EventuallyAsync(Held), "their tab, shown again (1), did not hold it");
                    var passing = new Button { Content = "Fixture", Width = 40, Height = 20, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                    // The first control there, so that the terminal is the next.
                    third.BodyForCheck.Children.Insert(0, passing);
                    await WaitForAsync(() => Task.FromResult(passing.IsLoaded));
                    third.Chosen = true;
                    passing.Focus(state);
                    third.Chosen = false;
                    var fell = await KeyboardMovesAsync(lead, () => { if (disabled) passing.IsEnabled = false; else third.BodyForCheck.Children.Remove(passing); return Task.CompletedTask; });
                    third.BodyForCheck.Children.Remove(passing);
                    Must(!fell.Any(ToTerminal) && !third.Terminal!.HasFocus && !fourth.Terminal!.HasFocus, $"it fell from a control that went ({state}, disabled={disabled})", fell);
                    _tabs.SelectedItem = host.Item;
                    await WaitForAsync(() => Task.FromResult(lead.IsLoaded && lead.Terminal!.HasFocus));
                }
            // Any other move to its terminal that nobody asked for.
            _tabs.SelectedItem = apart.Item;
            Must(await EventuallyAsync(Held), "their tab, shown again (2), did not hold it");
            foreach (var state in new[] { FocusState.Programmatic, FocusState.Keyboard, FocusState.Pointer })
            {
                back = await KeyboardMovesAsync(lead, () => { third.Terminal!.FocusTarget.Focus(state); return Task.CompletedTask; });
                Must(!back.Any(ToTerminal) && !third.Terminal!.HasFocus && !third.Chosen && Held(), $"a move of the focus to its terminal was let through ({state})", back);
            }
            // A WebView2 told that it is getting the focus passes it on to its page some 200 ms after it was hidden, when it is shown again by then, and
            // the page has the keys while the pane holds the focus (KeepFromSubAgents). So right after a move is turned away its tab goes and comes back
            // in less than that, and its page is watched until that time is well over. A PC that is too busy for that has a few tries.
            var web = third.Terminal!.FocusTarget;
            var inTime = false;
            var away = new Stopwatch();
            for (var tries = 0; !inTime && tries < 5; tries++)
            {
                back = await KeyboardMovesAsync(third, async () =>
                {
                    var hidden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    // Its own handlers, which begin and end that time, were added first and have run.
                    void Hidden(object _, RoutedEventArgs __) { away.Restart(); hidden.TrySetResult(); }
                    void Shown(object _, RoutedEventArgs __) { away.Stop(); shown.TrySetResult(); }
                    web.Unloaded += Hidden;
                    web.Loaded += Shown;
                    try
                    {
                        web.Focus(FocusState.Programmatic);
                        _tabs.SelectedItem = host.Item;
                        var went = await SmokeWait.FinishesWithinAsync(hidden.Task, TimeSpan.FromSeconds(3));
                        _tabs.SelectedItem = apart.Item;
                        inTime = went && await SmokeWait.FinishesWithinAsync(shown.Task, TimeSpan.FromSeconds(3)) && away.ElapsedMilliseconds < 150;
                    }
                    finally { web.Unloaded -= Hidden; web.Loaded -= Shown; }
                    await Task.Delay(300);
                });
                Must(await EventuallyAsync(Held) && !third.Terminal!.HasFocus && !third.Chosen && !back.Any(move => move is "its own WebView2" or "its page has the focus") && !(await third.Terminal.ReadCursorAsync()).Focused,
                    $"its page took the keys after a move to its terminal was turned away, its tab gone for {away.ElapsedMilliseconds} ms", back);
            }
            Must(inTime, $"its tab could not be hidden and shown again in less than 150 ms, the last time in {away.ElapsedMilliseconds} ms, so that its page was not tried");

            // The terminal's menu closes over one nobody chose.
            _tabs.SelectedItem = host.Item;
            _tabs.SelectedItem = apart.Item;
            Must(await EventuallyAsync(Held), "their tab, shown again (3), did not hold it");
            var shownMenu = third.ShowContextMenu(new TerminalContextMenuRequest(10, 10, false, false, false))!;
            await WaitForAsync(() => Task.FromResult(shownMenu.IsOpen));
            back = await KeyboardMovesAsync(lead, () => { shownMenu.Hide(); return Task.CompletedTask; });
            Must(!back.Any(ToTerminal) && !third.Terminal!.HasFocus, "a menu that closed gave it to a sub-agent", back);

            // The user's own ways: a key toward it, the zoom, a press in its terminal, a resume of it alone.
            await GoToAsync(fourth);
            Must(MovePaneFocus(PaneDirection.Left) || MovePaneFocus(PaneDirection.Up), "no pane beside the fourth");
            Must(await EventuallyAsync(() => _activePane == third && third.Terminal!.HasFocus), "Alt+Arrow did not give it to the sub-agent beside");
            async Task UnchosenAsync() { await AwayAndBackAsync(apart); foreach (var pane in apart.Panes) pane.Chosen = false; await AwayAndBackAsync(apart); Must(Held(), "it was not held"); }
            await UnchosenAsync();
            await third.Terminal!.PointerAsync("click");
            Must(await EventuallyAsync(() => _activePane == third && third.Terminal!.HasFocus), "a press in its terminal did not give it to the sub-agent");
            await UnchosenAsync();
            var zoomedByUser = FocusedPane(apart);
            ToggleZoom();
            Must(await EventuallyAsync(() => _activePane == zoomedByUser && zoomedByUser.Terminal!.HasFocus), "a zoom of the sub-agent did not give it the keyboard");
            ToggleZoom();
            await third.Terminal!.StopAsync();
            await WaitForAsync(() => Task.FromResult(!third.IsRunning));
            await UnchosenAsync();
            Must(await ResumePaneAsync(third, SmokeStart) && await EventuallyAsync(() => third.Terminal!.HasFocus), "a resume of it alone did not give it the keyboard");

            // A folder's count shows the first session in the folder: one nobody chose gets no key, tiled or zoomed, and one the user chose keeps it.
            foreach (var zoomed in new[] { false, true })
            {
                var with = zoomed ? ", zoomed" : "";
                foreach (var pane in apart.Panes.Append(children[0])) pane.Chosen = false;
                if (zoomed) SetZoomOn(true, host, lead);
                await AwayAndBackAsync(host);
                back = await KeyboardMovesAsync(lead, () => { ShowFirstSession([fourth, third]); return Task.CompletedTask; });
                Must(Held() && _activePane == fourth && !fourth.Chosen && !back.Any(ToTerminal), "a folder's count gave it to its first session" + with, back);
                back = await KeyboardMovesAsync(third, () => { ShowFirstSession([children[0]]); return Task.CompletedTask; });
                Must(_activePane == lead && lead.Terminal!.HasFocus && !children[0].Chosen && !children[0].Terminal!.HasFocus && (!zoomed || host.Saved.Zoomed == lead.Descriptor.Id), "a folder's count did not give it to the lead of its first session" + with, back);
                if (zoomed) { SetZoomOn(false, host, lead); break; }
                await GoToAsync(third);
                await AwayAndBackAsync(host);
                back = await KeyboardMovesAsync(lead, () => { ShowFirstSession([third]); return Task.CompletedTask; });
                Must(_activePane == third && third.Terminal!.HasFocus, "a folder's count took it from the sub-agent the user had chosen", back);
            }

            // Out to a tab of its own from the tab's menu, which names the tab: held; from the pane's menu, which names the pane: given.
            foreach (var named in new[] { false, true })
            {
                // One never shown has no page, and its start would wait for that.
                _tabs.SelectedItem = apart.Item;
                var moving = AddPane(apart, Fixture("moving " + named), fourth, PaneSplit.Rows);
                Child(moving);
                await StartAsync(moving);
                var movedTo = MovePaneToNewTab(moving, named: named)!;
                hosts.Add(movedTo);
                await Task.Delay(300);
                Must(_activePane == moving && (named ? moving.Terminal!.HasFocus : moving.KeyboardWaits), "a sub-agent moved to a tab of its own, named=" + named);
                await CloseTabAsync(movedTo.Item, decided: true);
            }

            // A running pane that has it, not by the user's choice, becomes a sub-agent.
            var plain = Tab("plain", true, Fixture("plain"));
            hosts.Add(plain);
            await StartAsync(plain.Panes[0]);
            plain.Panes[0].FocusInput();
            await WaitForAsync(() => Task.FromResult(plain.Panes[0].Terminal!.HasFocus));
            back = await KeyboardMovesAsync(lead, () => { Child(plain.Panes[0]); return Task.CompletedTask; });
            Must(plain.Panes[0].KeyboardWaits && !back.Any(ToTerminal), "a pane that became a sub-agent kept it", back);
            await CloseTabAsync(plain.Item, decided: true);

            // The zoomed one is closed by its lead while the tab strip has the keyboard: the zoom goes to the other, the keyboard does not.
            var fifth = AddPane(apart, Fixture("fifth"), fourth, PaneSplit.Rows);
            Child(fifth);
            await StartAsync(fifth);
            SetZoomOn(true, apart, fifth);
            await GoToAsync(fifth);
            apart.Item.Focus(FocusState.Keyboard);
            await WaitForAsync(() => Task.FromResult(KeyboardOnStrip()));
            back = await KeyboardMovesAsync(third, () => ClosePaneAsync(apart, fifth, decided: true));
            Must(!apart.Panes.Contains(fifth) && KeyboardOnStrip() && !back.Any(ToTerminal) && apart.Saved.Zoomed == _activePane?.Descriptor.Id, "a zoomed sub-agent closed by its lead took it from the tab strip", back);
            SetZoomOn(false, apart, third);

            // A start taken back while its program runs, as an OpenCode's whose first prompt was not sent: by its record alone it is a sub-agent then, and gets no key for as long as it is there.
            var keyed = Profiles.First(profile => profile.Agent == "claude");
            foreach (var into in new[] { apart, host })
            {
                _tabs.SelectedItem = into.Item;
                var bare = Fixture("taken back");
                bare = bare with { Team = SavedTeam.AtStart(bare, lead.Descriptor.Id, new("claude", null, data), _preferences.Agents.First(agent => agent.Id == "claude"), keyed, null, data, TeamIds.NewNonce(), DateTimeOffset.UtcNow) };
                var taken = AddPane(into, bare, into.Panes[^1], PaneSplit.Rows);
                Child(taken);
                await StartAsync(taken);
                SetActivePane(taken);
                bool Kept() => into == apart ? Held() : _activePane == lead && lead.Terminal!.HasFocus;
                taken.FocusInput();
                Must(await EventuallyAsync(() => into == apart ? taken.KeyboardWaits : Kept()), "one that had just started had it");
                var asked = false;
                back = await KeyboardMovesAsync(into == apart ? third : lead, async () =>
                {
                    var gone = TakeStartBackAsync(taken);
                    asked = taken.IsRunning && !_paneTeams.ContainsKey(taken.Descriptor.Id);
                    SetActivePane(taken);
                    taken.FocusInput();
                    await gone;
                });
                Must(asked && !into.Panes.Contains(taken) && await EventuallyAsync(Kept) && !back.Any(into == apart ? ToTerminal : move => move.StartsWith("another", StringComparison.Ordinal)),
                    "a start taken back gave it to a sub-agent, beside its lead=" + (into == host), back);
            }
            if (misses.Count > 0) throw new InvalidOperationException("The keyboard did not stay from sub-agents nobody chose: " + string.Join("; ", misses) + ".");

            await GoToAsync(third);
            await GoToAsync(fourth);
            closed = await KeyboardMovesAsync(third, () => ClosePaneAsync(apart, fourth, decided: true));
            if (apart.Panes.Contains(fourth) || _activePane != third || third.Terminal!.HasFocus || !third.HoldsFocus() || closed.Any(move => move.EndsWith("WebView2", StringComparison.Ordinal)))
                throw new InvalidOperationException($"A sub-agent closed by its lead in another tab passed the keyboard to the next sub-agent: moves=[{string.Join(", ", closed)}] third has it={third.Terminal!.HasFocus} third holds it={third.HoldsFocus()}.");
            await GoToAsync(third);
            closed = await KeyboardMovesAsync(lead, () => ClosePaneAsync(apart, third, decided: true));
            // The tab shown next gives it to a pane that is no sub-agent.
            if (_open.ContainsKey(apart.Item) || AllPanes.Any(pane => pane.Terminal is { HasFocus: true } && LeadIdOf(pane) is not null) || SelectedHost is not { } next || LeadIdOf(FocusedPane(next)) is not null || !FocusedPane(next).HoldsFocus())
                throw new InvalidOperationException($"A sub-agent closed by its lead with its tab did not pass the keyboard to a pane that is none: moves=[{string.Join(", ", closed)}] shown={SelectedHost?.Saved.Title}.");

            // Opened in a workspace not shown, a tab does not become the one that workspace shows next.
            var stray = Path.GetPathRoot(data)!;
            var kept = Tab("kept", false, Fixture("kept", stray));
            hosts.Add(kept);
            var workspace = PlaceTab(kept, follow: false);
            if (ReferenceEquals(workspace, _workspace)) throw new InvalidOperationException("The keyboard fixture's workspace is the one shown.");
            workspace.SelectedTabId = kept.Saved.Id;
            var behind = Tab("behind", false, Fixture("behind", stray));
            hosts.Add(behind);
            PlaceTab(behind, follow: false);
            if (!ReferenceEquals(WorkspaceOf(behind), workspace) || workspace.SelectedTabId != kept.Saved.Id)
                throw new InvalidOperationException("A tab opened in the background became the one its workspace shows next.");
        }
        finally
        {
            if (_zoomOn != zoomWas && SelectedHost is { Panes.Count: > 0 } shown) SetZoomOn(zoomWas, shown, FocusedPane(shown));
            foreach (var open in hosts.Where(open => _open.ContainsKey(open.Item))) await CloseTabAsync(open.Item, decided: true);
            foreach (var id in members) _paneTeams.Remove(id);
            if (members.Count > 0) _comms.Forget(members[0]);
        }
    }

    /// <summary>Mouse input through xterm. The other terminal takes focus between clicks.</summary>
    private async Task CheckTeamPointerAsync(TerminalView other, SessionPane pane, ChildTurns? turns)
    {
        var terminal = pane.Terminal!;
        var replies = 0;
        var reports = 0;
        var wheelArrows = 0;
        void Observe(TerminalInput input)
        {
            if (input.Data.EndsWith('R')) replies++;
            if (input.Data.StartsWith("\u001b[<", StringComparison.Ordinal)) reports++;
            if (input.Wheel && input.Data is "\u001b[A" or "\u001bOA") wheelArrows++;
        }

        // A cursor reply places the check after the preceding mouse reports and any mode changes.
        async Task FlushAsync(string modes = "")
        {
            var before = replies;
            await terminal.RenderAsync(modes + "\u001b[6n");
            if (!await EventuallyAsync(() => replies > before)) throw new InvalidOperationException("No cursor reply after the mouse check.");
        }

        async Task FocusingClickAsync(bool forwarded, bool focusFromHost = false, string action = "click")
        {
            await other.FocusInputAsync();
            await WaitForAsync(async () => !terminal.HasFocus && !(await terminal.ReadCursorAsync()).Focused);
            if (focusFromHost)
            {
                pane.Chosen = true;
                await terminal.FocusInputAsync();
                await WaitForAsync(async () => terminal.HasFocus && (await terminal.ReadCursorAsync()).Focused);
            }
            var count = pane.UserInput.Count;
            var sent = reports;
            var control = turns?.Control;
            await terminal.PointerAsync(action);
            await WaitForAsync(async () => terminal.HasFocus && (await terminal.ReadCursorAsync()).Focused);
            await FlushAsync();
            // Sent to the program or not, a click never counts as touching the draft.
            var expected = forwarded ? 2 : 0;
            if (reports - sent != expected || pane.UserInput.Count != count || turns?.Control != control)
                throw new InvalidOperationException($"Focusing {action} failed: host focus={focusFromHost} expected={expected} reports={reports - sent} count={pane.UserInput.Count - count} control={control} to {turns?.Control}.");
        }

        terminal.Input += Observe;
        try
        {
            await FlushAsync("\u001b[?1004l\u001b[?1002h\u001b[?1006h");
            if (turns is null)
            {
                await FocusingClickAsync(forwarded: true);
                await FlushAsync("\u001b[?1002l\u001b[?1006l");
                return;
            }
            await FocusingClickAsync(forwarded: false, focusFromHost: true);
            await FocusingClickAsync(forwarded: false, action: "drag");
            await FocusingClickAsync(forwarded: false);
            var before = pane.UserInput.Count;
            await terminal.PointerAsync("click");
            await FlushAsync();
            // It reaches the program and leaves the sub-agent with its lead.
            if (reports != 2 || pane.UserInput.Count != before || turns.Control != ChildControl.Lead)
                throw new InvalidOperationException($"The focused click failed: reports={reports} count={pane.UserInput.Count - before} control={turns.Control}.");
            turns.TakeOver();
            await FocusingClickAsync(forwarded: true);
            turns.HandBack();
            await FocusingClickAsync(forwarded: false);

            var beforeDrag = reports;
            before = pane.UserInput.Count;
            await terminal.PointerAsync("drag");
            await FlushAsync();
            if (reports - beforeDrag < 3 || turns.Control != ChildControl.Lead) throw new InvalidOperationException("A program drag failed to select without takeover.");
            await terminal.PointerAsync("wheel");
            await FlushAsync();
            if (pane.UserInput.Count != before || turns.Control != ChildControl.Lead)
                throw new InvalidOperationException("A drag or a wheel report counted as input or took control.");

            await FlushAsync("\u001b[?1002l\u001b[?1006l\u001b[?1049h");
            before = pane.UserInput.Count;
            await terminal.PointerAsync("wheel");
            await FlushAsync("\u001b[?1049l");
            // It can recall an earlier prompt, so it counts, and still leaves the pane with its lead.
            if (wheelArrows != 1 || pane.UserInput.Count != before + 1 || turns.Control != ChildControl.Lead)
                throw new InvalidOperationException("An alternate-screen wheel arrow failed to count without takeover.");
        }
        finally { terminal.Input -= Observe; }
    }

    /// <summary>Runs the published sic.exe with only the team variables given (none this process has), standard input written and closed.</summary>
    private Task<(int Exit, string Output, string Error)> RunSicAsync(IReadOnlyDictionary<string, string?> environment, string? input, params string[] arguments) =>
        RunSicWithinAsync(TimeSpan.FromSeconds(15), environment, input, arguments);

    /// <summary>Runs sic.exe as the smoke's other calls do, given <paramref name="budget"/> to exit in (a long <c>wait</c>).</summary>
    private async Task<(int Exit, string Output, string Error)> RunSicWithinAsync(TimeSpan budget, IReadOnlyDictionary<string, string?> environment, string? input, params string[] arguments)
    {
        var start = new ProcessStartInfo(CliPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = _options.DataDirectory
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var name in new[] { TeamVariables.Pane, TeamVariables.Pipe, TeamVariables.Token, TeamVariables.Data }) start.Environment.Remove(name);
        foreach (var (name, value) in environment) if (value is not null) start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("sic.exe did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (input is not null) await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(budget);
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw new InvalidOperationException("sic " + string.Join(' ', arguments) + " did not exit within " + budget.TotalSeconds + " seconds.");
        }
        return (process.ExitCode, await output, await error);
    }

    /// <summary>initialize's instructions and tools/list's tools, from sic mcp's output (ids 1 and 2).</summary>
    private static (string? Instructions, JsonArray? Tools) McpAnswers(string output) =>
        (Str(McpReply(output, 1)?["result"] as JsonObject, "instructions"), McpReply(output, 2)?["result"]?["tools"] as JsonArray);

    private static JsonObject? McpReply(string output, int id) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Json)
            .FirstOrDefault(reply => reply?["id"] is JsonValue value && value.TryGetValue<int>(out var number) && number == id);

    private static JsonObject? Json(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static string? Str(JsonObject? node, string name) => node?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool? Bool(JsonObject? node, string name) => node?[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    /// <summary>A Codex rollout's token_count line: the 5-hour window at 100 % until <paramref name="resets"/>, the weekly one at 10 %.</summary>
    private static string TeamSmokeTokenCount(DateTimeOffset at, DateTimeOffset resets) => new JsonObject
    {
        ["timestamp"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
        ["type"] = "event_msg",
        ["payload"] = new JsonObject
        {
            ["type"] = "token_count", ["info"] = null,
            ["rate_limits"] = new JsonObject
            {
                ["limit_id"] = "codex",
                ["primary"] = new JsonObject { ["used_percent"] = 100.0, ["window_minutes"] = 300, ["resets_at"] = resets.ToUnixTimeSeconds() },
                ["secondary"] = new JsonObject { ["used_percent"] = 10.0, ["window_minutes"] = 10080, ["resets_at"] = resets.AddDays(3).ToUnixTimeSeconds() }
            }
        }
    }.ToJsonString();

    private static void TeamSmokeSql(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>The fixture repository's folder name, before its GUID.</summary>
    private const string TeamSmokeRepoPrefix = "team-smoke-repo-";

    /// <summary>
    /// Runs git in <paramref name="folder"/>, none of git's repository variables this process may have (<see cref="TeamWorktrees.RepositoryVariables"/>)
    /// passed on, so the folder alone decides the repository: whether it exited with 0 within 20 seconds, and what it wrote.
    /// </summary>
    private static async Task<(bool Ok, string Output)> TeamSmokeGitRunAsync(string folder, params string[] arguments)
    {
        if (!Directory.Exists(folder)) return (false, "");
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var name in TeamWorktrees.RepositoryVariables) start.Environment.Remove(name);
        try
        {
            using var process = Process.Start(start);
            if (process is null) return (false, "");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await process.WaitForExitAsync(budget.Token); }
            catch (OperationCanceledException) { process.Kill(true); return (false, ""); }
            await error;
            return (process.ExitCode == 0, await output);
        }
        catch (System.ComponentModel.Win32Exception) { return (false, ""); }
    }

    /// <summary>
    /// Deletes the fixture repository, git's read-only files in it too, once it is plainly this run's: a folder named
    /// <see cref="TeamSmokeRepoPrefix"/> and a GUID directly in the data folder. Null when it is gone; else what was left and why.
    /// </summary>
    private static string? TeamSmokeDelete(string folder, string data)
    {
        var full = Path.GetFullPath(folder);
        var name = Path.GetFileName(full);
        if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(data).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            || !name.StartsWith(TeamSmokeRepoPrefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[TeamSmokeRepoPrefix.Length..], "N", out _))
            return "the fixture folder " + full + " is not the run's own, so it was not deleted";
        if (!Directory.Exists(full)) return null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(full, recursive: true);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return "the fixture folder " + full + " could not be deleted: " + exception.Message; }
    }
}
