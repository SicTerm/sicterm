using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>OpenCode 2.5.1 and Hermes Agent 1.0.5 in agent teams, against what they were seen to do on December 16, 2026.</summary>
public sealed class TeamOpenCodeHermesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sic-team-oc-hermes-").FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_root, recursive: true); }

    private DateTimeOffset _now = new(2026, 12, 16, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Adapters_OpenCodeAndHermesAreSubAgents_OnlyOpenCodeLeads()
    {
        var opencode = AgentAdapters.Of("opencode");
        var hermes = AgentAdapters.Of("hermes");
        Assert.True(opencode.CanBeChild);
        Assert.True(hermes.CanBeChild);
        Assert.Equal(TurnSignal.StatusAndTranscript, opencode.TurnSignal);
        Assert.Equal(TurnSignal.StatusAndTranscript, hermes.TurnSignal);
        Assert.Equal((true, LeadChannel.EnvConfig), (opencode.CanLead, opencode.LeadChannel));
        // Hermes takes MCP servers from its config.yaml alone, which SicTerm does not edit.
        Assert.False(hermes.CanLead);
    }

    [Fact]
    public void Build_OpenCodeSubAgentTakesItsPromptThenItsSessionAndRunsStandalone()
    {
        var agent = new AgentDefinition("opencode", "OpenCode", "opencode", [], Path.Combine(_root, "opencode"));
        var session = "ses_d7f933f01ffex2a4FLV4XmTJn9";
        var request = AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, _root, newSessionId: session,
            extraArguments: ["--auto", .. AgentAdapters.FirstPromptArguments("opencode", "Read the task file. Task n1.")!]);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
        Assert.Contains("& 'opencode' '--auto' '--prompt' 'Read the task file. Task n1.' '--session' '" + session + "' '--standalone';", script);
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
        // One OpenCode would refuse anyway is replaced.
        Assert.NotNull(JsonNode.Parse(TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe", "not json"))!["mcp"]!["servers"]![TeamLaunch.ServerName]);
    }

    [Fact]
    public void Skill_TellsLeadsToSpawnOtherAgentsRatherThanRunTheirCommands()
    {
        Assert.Contains("always start it with spawn; never run that agent's own command in a shell", TeamSkill.Text);
        foreach (var name in new[] { "Claude Code", "Codex", "Antigravity", "OpenCode", "Hermes" }) Assert.Contains(name, TeamSkill.Text);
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
        Assert.Equal(ChildState.Working, child.State);
        // Typed while it comes up, before work: an answer to its start, not a takeover.
        Assert.Equal(InputOutcome.BlockedAssist, child.UserInput());
        _now = _now.AddSeconds(5);
        child.Reported(ProgramState.Working);
        Assert.False(child.EndPending);
        child.Reported(ProgramState.Idle);
        Assert.True(child.EndPending);
        child.Confirmed("hello", "gpt-6.1-sol");
        Assert.Equal(new WaitAnswer(WaitAnswer.Done, turn, "hello", Model: "gpt-6.1-sol"), child.Answer(turn));
        Assert.Equal(ChildControl.Lead, child.Control);
    }

    // Hermes 1.0.5: idle about 8 s after launch, then working and done; blocked with its kind between.
    [Fact]
    public void ChildTurns_HermesIdleWorkingDone_AndItsPromptsReadAsBlocked()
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
        child.Confirmed("hello", "grok-4.7");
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

    private string HermesDatabase()
    {
        var path = Path.Combine(_root, "state.db");
        Run(path, """
            CREATE TABLE sessions(id TEXT PRIMARY KEY,source TEXT,created_source TEXT,model TEXT,started_at REAL,ended_at REAL,cwd TEXT,title TEXT);
            CREATE TABLE messages(id INTEGER PRIMARY KEY AUTOINCREMENT,session_id TEXT,role TEXT,content TEXT,tool_calls TEXT,tool_name TEXT,timestamp REAL,finish_reason TEXT,active INTEGER);
            INSERT INTO sessions VALUES('local-6205','local','cli','grok-4.7',1797451245.960263,NULL,'C:\Work','Reply with only hello');
            INSERT INTO sessions VALUES('local-older','local','cli','grok-4.7',1797440000.0,NULL,'C:\Work',NULL);
            INSERT INTO sessions VALUES('local-other','local','tui','grok-4.7',1797451246.5,NULL,'C:\Work',NULL);
            INSERT INTO messages(session_id,role,content,timestamp,finish_reason,active) VALUES('local-6205','user','Read the task file C:\t\task-n1.md and follow its instructions.',1797451250.205976,NULL,1);
            INSERT INTO messages(session_id,role,content,tool_calls,timestamp,finish_reason,active) VALUES('local-6205','assistant','','[{"id":"c1"}]',1797451252.0,'tool_calls',1);
            INSERT INTO messages(session_id,role,content,tool_name,timestamp,active) VALUES('local-6205','tool','file text','read_file',1797451253.0,1);
            INSERT INTO messages(session_id,role,content,timestamp,finish_reason,active) VALUES('local-6205','assistant','hello',1797451254.2503803,'stop',1);
            INSERT INTO messages(session_id,role,content,timestamp,active) VALUES('local-older','user','Read the task file C:\t\task-n1.md before the launch',1797440001.0,1);
            INSERT INTO messages(session_id,role,content,timestamp,active) VALUES('local-other','user','Read the task file C:\t\task-n2.md and follow its instructions.',1797451247.0,1);
            """);
        return path;
    }

    [Fact]
    public void TranscriptTail_FindsAHermesSubAgentsSessionByItsNonce()
    {
        HermesDatabase();
        var launched = DateTimeOffset.FromUnixTimeMilliseconds(1797451245000);
        Assert.Equal("local-6205", TranscriptTail.FindHermesSession(_root, "n1", launched));
        Assert.Equal("local-other", TranscriptTail.FindHermesSession(_root, "n2", launched));
        Assert.Null(TranscriptTail.FindHermesSession(_root, "n3", launched));
        Assert.Null(TranscriptTail.FindHermesSession(Path.Combine(_root, "nowhere"), "n1", launched));
    }

    [Fact]
    public void TranscriptTail_ReadsAHermesSessionsRequestAndReply()
    {
        var source = new TranscriptSource(HermesDatabase(), "local-6205");
        var messages = TranscriptTail.Messages("hermes", source);
        Assert.Equal(["user", "assistant"], messages.Select(message => message.Role));
        Assert.Equal(("hello", "grok-4.7"), (messages[1].Text, messages[1].Model));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797451254250), messages[1].At);
        Assert.Equal("hello", TranscriptTail.LastReply("hermes", source, since: DateTimeOffset.FromUnixTimeMilliseconds(1797451250000))!.Text);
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
