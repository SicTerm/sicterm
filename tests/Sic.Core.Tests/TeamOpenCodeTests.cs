using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>OpenCode 2.5.1 in agent teams, against what it was seen to do on December 16, 2026.</summary>
public sealed class TeamOpenCodeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sic-team-opencode-").FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_root, recursive: true); }

    private DateTimeOffset _now = new(2026, 12, 16, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Adapters_OpenCodeIsASubAgentAndLeads()
    {
        var opencode = AgentAdapters.Of("opencode");
        Assert.True(opencode.CanBeChild);
        Assert.Equal(TurnSignal.StatusAndTranscript, opencode.TurnSignal);
        Assert.Equal((true, LeadChannel.EnvConfig), (opencode.CanLead, opencode.LeadChannel));
    }

    [Fact]
    public void Build_OpenCodeSubAgentTakesItsSessionAndRunsStandalone_ItsPromptOnNoCommandLine()
    {
        var agent = new AgentDefinition("opencode", "OpenCode", "opencode", [], Path.Combine(_root, "opencode"));
        var session = "ses_d7f933f01ffex2a4FLV4XmTJn9";
        var request = AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, _root, newSessionId: session,
            extraArguments: ["--auto"], firstPrompt: "Read the task file. Task n1.", follower: true, startWord: Path.Combine(_root, "word.json"));
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
        Assert.Contains("& 'opencode' '--auto' '--session' '" + session + "' '--standalone';", script);
        Assert.DoesNotContain("Task n1", script);
    }

    [Fact]
    public void OpenCodeConfigContent_GivesTheServerThePanesVariablesByName()
    {
        var content = JsonNode.Parse(TeamLaunch.OpenCodeConfigContent(@"C:\Program Files\SicTerm\cli\sic.exe"))!;
        var server = content["mcp"]!["servers"]![TeamLaunch.ServerName]!;
        Assert.Equal("local", (string?)server["type"]);
        Assert.Equal([@"C:\Program Files\SicTerm\cli\sic.exe", "mcp"], server["command"]!.AsArray().Select(item => (string?)item));
        var environment = server["environment"]!.AsObject();
        Assert.Equal(TeamVariables.ForMcp, environment.Select(pair => pair.Key));
        Assert.All(environment, pair => Assert.Equal("{env:" + pair.Key + "}", (string?)pair.Value));
    }

    [Fact]
    public void OpenCodeConfigContent_KeepsALayerTheUserAlreadyPasses()
    {
        var existing = """{"theme":{"name":"aura"},"mcp":{"servers":{"mine":{"type":"local","command":["x"]}}}}""";
        var content = JsonNode.Parse(TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe", existing))!;
        Assert.Equal("aura", (string?)content["theme"]!["name"]);
        Assert.NotNull(content["mcp"]!["servers"]!["mine"]);
        Assert.NotNull(content["mcp"]!["servers"]![TeamLaunch.ServerName]);
    }

    [Theory]
    [InlineData("""{ // mine\n "theme": {"name": "aura",}, /* and */ "plugins": ["mine",], }""")]
    [InlineData("""{"theme":{"name":"aura"},"plugins":["mine"]}""")]
    public void OpenCodeConfigContent_ReadsALayerAsOpenCodeDoes_WithCommentsAndCommasAtAnEnd(string existing)
    {
        var content = JsonNode.Parse(TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe", existing.Replace("\\n", "\n")))!;
        Assert.Equal("aura", (string?)content["theme"]!["name"]);
        Assert.Equal("mine", (string?)content["plugins"]![0]);
        Assert.NotNull(content["mcp"]!["servers"]![TeamLaunch.ServerName]);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1]")]
    [InlineData("""{"theme":{file:theme.json}}""")]
    [InlineData("""{"mcp":{},"mcp":{}}""")]
    public void OpenCodeConfigContent_LeavesALayerItCannotRead_AsItIs(string existing) => Assert.Equal(existing, TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe", existing));

    [Fact]
    public void OpenCodeConfigContent_WithNothingInTheVariable_IsSicTermsAlone()
    {
        foreach (var nothing in new[] { null, "", " " }) Assert.NotNull(JsonNode.Parse(TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe", nothing))!["mcp"]!["servers"]![TeamLaunch.ServerName]);
    }

    [Fact]
    public void Skill_TellsLeadsToSpawnOtherAgentsRatherThanRunTheirCommands()
    {
        Assert.Contains("always start it with spawn; never run that agent's own command in a shell", TeamSkill.Text);
        foreach (var name in new[] { "Claude Code", "Codex", "Antigravity", "OpenCode", "Grok" }) Assert.Contains(name, TeamSkill.Text);
    }

    [Fact]
    public void Skill_PrefersSpawnToHiddenSubagents_OnlyWhileDirectIsOn()
    {
        var text = TeamSkill.Text;
        // Agents the user asks for go in visible panes, not in a harness's own hidden subagents.
        Assert.Contains("always use spawn, never your harness's built-in hidden subagent tool (Claude Code's Agent or Task tool, invoke_subagent", text);
        Assert.Contains("run, launch, start or delegate work to agents", text);
        // Built-in subagents stay for small helpers, never in place of requested agents.
        Assert.Contains("Built-in subagents stay for small internal helpers alone;", text);
        Assert.Contains("never in place of agents the user asked for", text);
        // Direct decides: a fresh ls says, and spawn is never called while it is off.
        Assert.Contains("Call ls before starting any task that will change files", text);
        Assert.Contains("Direct can change at any time, and only a fresh ls tells you its current state", text);
        Assert.Contains("While it is off, never call spawn", text);
        // The rules come before the protocol's details, and the lead's whole rules still start with them.
        Assert.True(text.IndexOf("Call ls before", StringComparison.Ordinal) < text.IndexOf("Start one with spawn", StringComparison.Ordinal));
        Assert.StartsWith(TeamSkill.Essentials, TeamSkill.Build(TeamVoice.Default));
    }

    [Fact]
    public void Skill_DirectOnMeansPlanAndDelegate_InTheRulesAndInLs()
    {
        var text = TeamSkill.Text;
        // The posture is in the protocol itself, so it holds offline and in the Minimal style too.
        Assert.Contains("While ls shows direct: true, follow its posture. " + TeamSkill.LeadPosture, text);
        Assert.StartsWith(TeamSkill.Essentials, TeamSkill.Build(new TeamVoice(Style: TeamStyle.Minimal)));
        Assert.Contains("delegate changes with spawn", TeamSkill.LeadPosture);
        Assert.Contains("only when it is smaller than its brief or the user asks", TeamSkill.LeadPosture);
        Assert.Contains("keep doing so for the rest of the conversation", TeamSkill.LeadPosture);
        Assert.Contains("Never edit files a running sub-agent is working in", TeamSkill.LeadPosture);
        Assert.Contains("Custom orchestrator instructions from Settings take precedence", TeamSkill.LeadPosture);
        // Changes, not code: the posture fits a notes or research folder as well.
        Assert.DoesNotContain("code", TeamSkill.LeadPosture, StringComparison.OrdinalIgnoreCase);
        // ls's posture follows Direct.
        Assert.Equal(TeamSkill.LeadPosture, TeamSkill.Posture(true));
        Assert.Null(TeamSkill.Posture(false));
        // ls's own description, sent with every request, says when to call it.
        var ls = TeamMcpServer.Tools().Select(node => node!.AsObject()).Single(tool => tool["name"]!.GetValue<string>() == TeamProtocol.List);
        Assert.Contains("Call it before any task that will change files", ls["description"]!.GetValue<string>());
    }

    [Fact]
    public void LsRules_AreTheLiveLeadRules_OnlyWhileThePaneDirects()
    {
        // As ls decides it: Direct on and allowed to direct.
        static string? Ls(bool allow, TeamCaller caller, TeamVoice voice) => TeamSkill.LsRules(caller.DirectOn && TeamPolicy.Lead(allow, caller).Allowed, voice);
        var lead = new TeamCaller("lead", "agy", IsChild: false, DirectOn: true);
        var voice = new TeamVoice("Chris", TeamNarration.AlwaysAsk, TeamStyle.Concise, CustomLeadInstructions: "Always run the reviewer on Codex.");
        var rules = Ls(true, lead, voice);
        // The whole rules as Settings → SicTeams shapes them: the essentials, the user's own instructions, the voice, then the protocol.
        Assert.Equal(TeamSkill.Build(voice), rules);
        Assert.StartsWith(TeamSkill.Essentials + "\n\n" + TeamSkill.LeadHeading + "\nAlways run the reviewer on Codex.\n\n", rules);
        Assert.EndsWith(TeamSkill.Protocol, rules);
        Assert.Contains("The user's name is Chris.", rules);
        Assert.Contains("tell the user what you plan to delegate and which profile would start, and ask", rules);
        Assert.Contains("Keep updates to Chris brief and factual", rules);
        // Read live: a change in Settings is in the next ls, with no restart.
        var changed = voice with { Narration = TeamNarration.NarrateAndGo, Style = TeamStyle.Human, CustomLeadInstructions = "Prefer worktrees for every builder." };
        var after = Ls(true, lead, changed);
        Assert.Contains("then go ahead without waiting for an answer", after);
        Assert.Contains("Talk like a teammate", after);
        Assert.Contains(TeamSkill.LeadHeading + "\nPrefer worktrees for every builder.\n", after);
        Assert.DoesNotContain("Always run the reviewer on Codex.", after);
        // No launch mark: Codex's evidence is the rules it recorded at the start, Antigravity's is ls's lead_mark, so neither changes.
        Assert.DoesNotContain("[sic-", rules);
        // Direct off, direction off in Settings, or a sub-agent with Direct on: no lead rules at all, as with posture.
        Assert.Null(Ls(true, lead with { DirectOn = false }, voice));
        Assert.Null(Ls(false, lead, voice));
        Assert.Null(Ls(true, new TeamCaller("child", "claude", IsChild: true, DirectOn: true), voice));
        Assert.Null(TeamSkill.LsRules(false, voice));
        // ls's description says it carries them.
        var ls = TeamMcpServer.Tools().Select(node => node!.AsObject()).Single(tool => tool["name"]!.GetValue<string>() == TeamProtocol.List);
        Assert.Contains("the full live team rules (rules)", ls["description"]!.GetValue<string>());
        Assert.Contains("these rules as they stand now (rules)", TeamSkill.Text);
    }

    [Fact]
    public void Skill_RunsSafeWorkInParallel_WithOneWriterPerFolder()
    {
        var text = TeamSkill.Text;
        Assert.Contains("- " + TeamSkill.ParallelRule + "\n", text);
        Assert.Contains("- " + TeamSkill.SecondWriterRule + "\n", text);
        Assert.Contains("a read-only researcher or reviewer beside a builder", TeamSkill.ParallelRule);
        Assert.Contains("editing sub-agents each with worktree: true", TeamSkill.ParallelRule);
        Assert.Contains("Check limits first", TeamSkill.ParallelRule);
        // The fields ls has for it are in its description.
        var tools = TeamMcpServer.Tools().ToDictionary(tool => (string)tool!["name"]!, tool => (string)tool!["description"]!);
        foreach (var field in new[] { "slots", "plan_headroom" })
            Assert.Contains("(" + field + ")", tools[TeamProtocol.List]);
        Assert.Contains("(headroom)", tools[SicCommands.Limits]);
        // Two writers, the lead itself among them.
        Assert.Contains("Never let two writers edit files in the same folder at the same time", TeamSkill.SecondWriterRule);
        Assert.Contains("sub-agents or you beside an editing sub-agent", TeamSkill.SecondWriterRule);
        Assert.Contains("give each parallel writer worktree: true", TeamSkill.SecondWriterRule);
        Assert.Contains("look at git status and git diff", TeamSkill.SecondWriterRule);
        // The end of the turn, with SicTerm's wake, replaced the background watcher.
        Assert.DoesNotContain("background watcher", text);
        Assert.Contains(TeamSkill.WakeRule, text);
        // Next to spawn's own rules, before the protocol's details.
        Assert.True(text.IndexOf("Start one with spawn", StringComparison.Ordinal) < text.IndexOf(TeamSkill.ParallelRule, StringComparison.Ordinal));
        Assert.True(text.IndexOf(TeamSkill.SecondWriterRule, StringComparison.Ordinal) < text.IndexOf("spawn and send return a turn id", StringComparison.Ordinal));
    }

    [Fact]
    public void Skill_SaysWhereSubAgentsMayRun_AsThePolicyHasIt()
    {
        Assert.Contains("- " + TeamSkill.HostRule + "\n", TeamSkill.Text);
        var (windows, ubuntu, debian) = (HostTarget.Local, HostTarget.Wsl("Ubuntu"), HostTarget.Wsl("Debian"));
        Assert.Contains("A lead on Windows starts sub-agents on Windows or, with host, in a WSL distribution ls lists in hosts, in or under a folder it lists there.", TeamSkill.HostRule);
        Assert.True(TeamPolicy.Reaches(windows, windows) && TeamPolicy.Reaches(windows, ubuntu));
        Assert.Contains("A lead in WSL starts them only in its own distribution.", TeamSkill.HostRule);
        Assert.True(TeamPolicy.Reaches(ubuntu, ubuntu));
        Assert.False(TeamPolicy.Reaches(ubuntu, windows) || TeamPolicy.Reaches(ubuntu, debian));
    }

    [Fact]
    public void SpawnDescription_PrefersVisiblePanes_OnlyWhileDirectIsOn()
    {
        var spawn = TeamMcpServer.Tools().Select(node => node!.AsObject()).Single(tool => tool["name"]!.GetValue<string>() == TeamProtocol.Spawn);
        var description = spawn["description"]!.GetValue<string>();
        Assert.Equal(TeamMcpServer.SpawnDescription, description);
        Assert.Contains("visible pane", description);
        Assert.Contains("never a built-in hidden subagent tool (Agent, Task, invoke_subagent)", description);
        Assert.Contains("While Direct is on (ls)", description);
        Assert.Contains("while it is off, do not call it", description);
        Assert.Contains("call wait with them", description);
    }

    // OpenCode 2.5.1 as seen in SicTerm's pane: idle as it comes up, working with its title, a sub-record of its session that
    // reports working and then clears (dropped by the host, MainWindow.Teams.cs), and idle at the turn's end. No done.
    [Fact]
    public void ChildTurns_OpenCodesIdleWorkingIdle_EndsTheTurnOnlyAfterWork()
    {
        var child = new ChildTurns(TurnSignal.StatusAndTranscript, () => _now);
        var turn = child.Begin();
        child.Reported(ProgramState.Idle);
        Assert.False(child.EndPending);
        // Idle as it comes up is still the start of the turn, not work.
        Assert.Equal(ChildState.Starting, child.State);
        // Typed while it comes up, before work: an answer to its start, not a takeover.
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput());
        _now = _now.AddSeconds(5);
        child.Reported(ProgramState.Working);
        Assert.False(child.EndPending);
        child.Reported(ProgramState.Idle);
        Assert.True(child.EndPending);
        Assert.True(child.TryConfirm(turn, "hello", "gpt-6.1-sol"));
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, turn, "hello", Model: "gpt-6.1-sol"), child.Answer(turn));
        Assert.Equal(ChildControl.Lead, child.Control);
    }

    [Fact]
    public void ChildTurns_IdleWorkingDone_AndAPromptReadsAsBlocked()
    {
        var child = new ChildTurns(TurnSignal.StatusAndTranscript, () => _now);
        var turn = child.Begin();
        child.Reported(ProgramState.Idle);
        Assert.False(child.EndPending);
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Blocked, "permission");
        Assert.Equal(new WaitAnswer(WaitAnswer.Blocked, turn, Kind: "permission"), child.Answer(turn));
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput());
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Done);
        Assert.True(child.EndPending);
        Assert.True(child.TryConfirm(turn, "hello", "grok-4.7"));
        Assert.Equal(WaitAnswer.Done, child.Answer(turn).Status);
        // Idle after the first turn's work is idle: typing then takes it over.
        child.Reported(ProgramState.Idle);
        _now = _now.AddSeconds(10);
        Assert.Equal(InputOutcome.TakeOver, child.UserInput());
    }

    private string OpenCodeDatabase()
    {
        var path = Path.Combine(_root, "opencode.db");
        Run(path, """
            CREATE TABLE session_v2(id TEXT PRIMARY KEY,parent_id TEXT,directory TEXT NOT NULL,title TEXT,model TEXT,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,time_idle INTEGER,idle_outcome TEXT);
            CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,data TEXT NOT NULL);
            CREATE TABLE session_part(message_id TEXT NOT NULL,session_id TEXT NOT NULL,ordinal INTEGER NOT NULL,type TEXT NOT NULL,call_id TEXT,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,data TEXT NOT NULL,PRIMARY KEY(message_id,ordinal));
            INSERT INTO session_v2 VALUES('ses_a','', 'C:/Work','Greeting','{"id":"gpt-6.1-sol","providerID":"openai"}',1797450940810,1797450945153,1797450945153,'succeeded');
            INSERT INTO session_message VALUES('msg_u1','ses_a','user',4,1797450940957,1797450940957,'{"time":{"created":1797450940957},"text":"Read the task file C:\\t\\task-n1.md and follow its instructions.","files":[],"agents":[]}');
            INSERT INTO session_message VALUES('msg_a1','ses_a','assistant',5,1797450941006,1797450941006,'{"agent":"build","model":{"id":"gpt-6.1-sol","providerID":"openai","variant":"default"},"content":[],"finish":"tool-calls"}');
            INSERT INTO session_part VALUES('msg_a1','ses_a',0,'reasoning',NULL,0,0,'{"type":"reasoning","text":"PRIVATE"}');
            INSERT INTO session_part VALUES('msg_a1','ses_a',1,'tool','call_1',0,0,'{"type":"tool","name":"read","state":{"status":"completed"}}');
            INSERT INTO session_message VALUES('msg_a2','ses_a','assistant',7,1797450945006,1797450945006,'{"agent":"build","model":{"id":"gpt-6.1-sol","providerID":"openai","variant":"default"},"content":[],"finish":"stop"}');
            INSERT INTO session_part VALUES('msg_a2','ses_a',0,'text',NULL,0,0,'{"type":"text","text":"hello","native":{"phase":"final_answer"}}');
            INSERT INTO session_message VALUES('msg_i1','ses_a','idle',13,1797450945153,1797450945153,'{"time":{"created":1797450945153},"outcome":"succeeded"}');
            INSERT INTO session_message VALUES('msg_b1','ses_b','user',4,1797450940000,0,'{"text":"another session"}');
            """);
        return path;
    }

    [Fact]
    public void TranscriptTail_ReadsAnOpenCodeSessionsWordsFromItsTextParts()
    {
        var source = new TranscriptSource(OpenCodeDatabase(), "ses_a");
        var messages = TranscriptTail.Messages("opencode", source);
        Assert.Equal(["user", "assistant"], messages.Select(message => message.Role));
        Assert.Equal("hello", messages[1].Text);
        Assert.Equal("gpt-6.1-sol", messages[1].Model);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797450945006), messages[1].At);
        Assert.Equal("hello", TranscriptTail.LastReply("opencode", source, since: DateTimeOffset.FromUnixTimeMilliseconds(1797450940000))!.Text);
        Assert.Null(TranscriptTail.LastReply("opencode", source, since: DateTimeOffset.FromUnixTimeMilliseconds(1797450946000)));
        Assert.Empty(TranscriptTail.Messages("opencode", source with { SessionId = null }));
        Assert.Empty(TranscriptTail.Messages("opencode", new TranscriptSource(Path.Combine(_root, "missing.db"), "ses_a")));
    }

    [Fact]
    public void TranscriptTail_ReadsAnOpenCode20AssistantsInlineContent()
    {
        var path = OpenCodeDatabase();
        Run(path, """
            INSERT INTO session_message VALUES('msg_old','ses_c','assistant',5,1797450941006,0,'{"model":{"id":"gpt-5.6-luna"},"content":[{"type":"reasoning","text":"PRIVATE"},{"type":"text","text":"From 2.0."}],"finish":"stop"}');
            """);
        var reply = TranscriptTail.LastReply("opencode", new TranscriptSource(path, "ses_c"));
        Assert.Equal(("From 2.0.", "gpt-5.6-luna"), (reply!.Text, reply.Model));
    }

    // As OpenCode 2.3.0, 2.6.3 and 2.6.7 end the first turn of a session whose model they do not have: no reply, and no other word of it.
    [Theory]
    [InlineData("""{"outcome":"failed","error":{"type":"provider.no-route","message":"Model unavailable: a/b"}}""", "model_not_found")]
    [InlineData("""{"outcome":"failed","error":{"type":"provider.other","message":"PRIVATE"}}""", "unknown")]
    [InlineData("""{"outcome":"failed"}""", "unknown")]
    // A stop at a limit is read apart, and the others say nothing here.
    [InlineData("""{"outcome":"failed","error":{"type":"provider.quota"}}""", null)]
    [InlineData("""{"outcome":"interrupted"}""", null)]
    [InlineData("""{"outcome":"succeeded"}""", null)]
    public async Task ATurnThatOpenCodeEndedOnAnError_EndsForItsLead(string idle, string? failure)
    {
        var path = OpenCodeDatabase();
        Run(path, $$"""
            INSERT INTO session_message VALUES('msg_f0','ses_f','model-switched',1,1797450940900,0,'{}');
            INSERT INTO session_message VALUES('msg_f1','ses_f','user',5,1797450940957,0,'{"text":"[From Codex (lead) #q7r8st] Check the files."}');
            INSERT INTO session_message VALUES('msg_f2','ses_f','idle',6,1797450941006,0,'{{idle}}');
            """);
        var source = new TranscriptSource(path, "ses_f");
        var turns = new ChildTurns(TurnSignal.StatusAndTranscript, () => _now);
        var turn = turns.Begin(new TurnExpectation("q7r8st"));
        turns.Reported(ProgramState.Working);
        turns.Reported(ProgramState.Idle);
        var answer = TranscriptTail.MarkedReply("opencode", source, new TurnExpectation("q7r8st"))!;
        Assert.Equal((failure, failure is not null, (string?)null), (answer.Failure, answer.Closed, answer.Reply));
        if (failure is null) return;
        Assert.Equal(new ChildStand(6, null), answer.End);
        Assert.True(await TurnFailure.EndAsync(new LocalChildReads("opencode", source), turns, turns.Current!, turns.EndGeneration, failure));
        Assert.Equal(WaitAnswer.Error, turns.Answer(turn).Status);
        // The words of the session stay as they were.
        Assert.Equal(["user"], TranscriptTail.Messages("opencode", source).Select(message => message.Role));
    }

    [Fact]
    public void MarkedReply_OpenCode_WordsInAMessageThatFinishedToCallToolsAreProgress()
    {
        // OpenCode writes the words it says before a tool call as an assistant message of their own, "finish":"tool-calls".
        var path = OpenCodeDatabase();
        Run(path, """
            INSERT INTO session_message VALUES('msg_e1','ses_e','user',1,1797450940957,0,'{"text":"[From Codex (lead) #q7r8st] Check the files."}');
            INSERT INTO session_message VALUES('msg_e2','ses_e','assistant',2,1797450941006,0,'{"model":{"id":"gpt-6.1-sol"},"content":[],"finish":"tool-calls"}');
            INSERT INTO session_part VALUES('msg_e2','ses_e',0,'text',NULL,0,0,'{"type":"text","text":"Let me look at the files."}');
            INSERT INTO session_part VALUES('msg_e2','ses_e',1,'tool','call_e1',0,0,'{"type":"tool","name":"read","state":{"status":"completed"}}');
            INSERT INTO session_message VALUES('msg_e3','ses_e','assistant',3,1797450942006,0,'{"model":{"id":"gpt-6.1-sol"},"content":[],"finish":"tool-calls"}');
            INSERT INTO session_part VALUES('msg_e3','ses_e',0,'tool','call_e2',0,0,'{"type":"tool","name":"read","state":{"status":"completed"}}');
            """);
        var source = new TranscriptSource(path, "ses_e");
        var expect = new TurnExpectation("q7r8st");
        Assert.Equal(new MarkedTurn(null, null, null, Closed: false), TranscriptTail.MarkedReply("opencode", source, expect)! with { End = null });
        Run(path, """
            INSERT INTO session_message VALUES('msg_e4','ses_e','assistant',4,1797450943006,0,'{"model":{"id":"gpt-6.1-sol"},"content":[],"finish":"stop"}');
            INSERT INTO session_part VALUES('msg_e4','ses_e',0,'text',NULL,0,0,'{"type":"text","text":"Two files differ."}');
            """);
        var answer = TranscriptTail.MarkedReply("opencode", source, expect)!;
        Assert.Equal(new ChildStand(4, null), answer.End);
        Assert.Equal(("Two files differ.", "gpt-6.1-sol"), (answer.Reply, answer.Model));
        // Words before the tool call still read as the session's words.
        Assert.Contains(TranscriptTail.Messages("opencode", source), message => message.Text == "Let me look at the files.");
    }

    [Fact]
    public void UnixTimes_AreBounded_SoAMalformedRowIsNoTimeRatherThanAnError()
    {
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797451254250), Sic.Core.Sessions.SqliteHistory.FromUnixMilliseconds(1797451254250));
        Assert.Equal(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(), Sic.Core.Sessions.SqliteHistory.FromUnixMilliseconds(Sic.Core.Sessions.SqliteHistory.MaxUnixMilliseconds)!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(DateTimeOffset.MinValue, Sic.Core.Sessions.SqliteHistory.FromUnixMilliseconds(Sic.Core.Sessions.SqliteHistory.MinUnixMilliseconds));
        Assert.Null(Sic.Core.Sessions.SqliteHistory.FromUnixMilliseconds(long.MaxValue));
        Assert.Null(Sic.Core.Sessions.SqliteHistory.FromUnixMilliseconds(long.MinValue));
        Assert.Null(Sic.Core.Sessions.SqliteHistory.FromUnixMilliseconds(Sic.Core.Sessions.SqliteHistory.MaxUnixMilliseconds + 1));
        // QuotaSignals reads OpenCode's idle rows through the same bounds.
        Assert.Null(QuotaSignals.FromUnixMilliseconds(long.MaxValue));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797450945153), QuotaSignals.FromUnixMilliseconds(1797450945153));
    }

    [Fact]
    public void TranscriptTail_AnOpenCodeMessageWithATimeOutOfRangeKeepsItsWords()
    {
        var path = OpenCodeDatabase();
        Run(path, """
            INSERT INTO session_message VALUES('msg_far','ses_d','user',4,9223372036854775807,0,'{"text":"from far ahead"}');
            INSERT INTO session_message VALUES('msg_far2','ses_d','assistant',5,1797450941006,0,'{"model":{"id":"gpt-5.6-luna"},"content":[{"type":"text","text":"answered"}],"finish":"stop"}');
            """);
        var messages = TranscriptTail.Messages("opencode", new TranscriptSource(path, "ses_d"));
        Assert.Equal(["from far ahead", "answered"], messages.Select(message => message.Text));
        Assert.Null(messages[0].At);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797450941006), messages[1].At);
    }

    private static void Run(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
