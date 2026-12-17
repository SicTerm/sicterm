using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sic-team-tests-" + Guid.NewGuid().ToString("N"));

    public TeamFilesTests() => Directory.CreateDirectory(_folder);

    public void Dispose() { try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } }

    [Fact]
    public void TaskFolder_CodexsGoesWhereItsSandboxCanRead()
    {
        Assert.Equal(Path.Combine(@"C:\data", "tasks"), TaskFiles.Folder(AgentAdapters.Of("claude"), @"C:\data", @"C:\temp"));
        Assert.Equal(Path.Combine(@"C:\data", "tasks"), TaskFiles.Folder(AgentAdapters.Of("agy"), @"C:\data", @"C:\temp"));
        Assert.Equal(Path.Combine(@"C:\temp", "SicTerm", "tasks"), TaskFiles.Folder(AgentAdapters.Of("codex"), @"C:\data", @"C:\temp"));
    }

    [Fact]
    public void Task_IsWrittenWithItsNonce_AndPointedAtByOneLine()
    {
        var task = TaskFiles.Write(_folder, "Claude Code (lead)", "Strategy\nReviewer", "Review the plan.\r\nCite files.\u001b[201~\r", nonce: "k3m9xa");
        Assert.Equal(Path.Combine(_folder, "task-k3m9xa.md"), task.Path);
        var text = File.ReadAllText(task.Path);
        Assert.StartsWith("# Brief for Strategy Reviewer\n", text);
        Assert.DoesNotContain("k3m9xa", text);
        Assert.Contains("Your role: Strategy Reviewer", text);
        Assert.Contains("Review the plan.\nCite files.[201~", text);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\r', text);
        Assert.Equal("Read the task file " + task.Path + " and follow its instructions.", task.Pointer);
        Assert.Equal(task.Pointer, TaskFiles.Pointer(task.Path));
        Assert.DoesNotContain('\n', task.Pointer);
    }

    [Fact]
    public void FirstPrompt_IsOneLine_InEachAgentsOwnForm()
    {
        Assert.Equal(["go"], AgentAdapters.FirstPromptArguments("claude", "go")!);
        Assert.Equal(["go"], AgentAdapters.FirstPromptArguments("codex", "go")!);
        Assert.Equal(["--prompt-interactive", "go"], AgentAdapters.FirstPromptArguments("agy", "go")!);
        Assert.Equal(["--prompt", "go"], AgentAdapters.FirstPromptArguments("opencode", "go")!);
        Assert.Equal(["-q", "go"], AgentAdapters.FirstPromptArguments("hermes", "go")!);
        Assert.Null(AgentAdapters.FirstPromptArguments("copilot", "go"));
        Assert.Throws<ArgumentException>(() => AgentAdapters.FirstPromptArguments("claude", "two\nlines"));
    }

    [Fact]
    public void Prune_RemovesOnlyOldTaskFiles()
    {
        var old = TaskFiles.Write(_folder, "a", "b", "old").Path;
        var fresh = TaskFiles.Write(_folder, "a", "b", "fresh").Path;
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - TaskFiles.Keep - TimeSpan.FromHours(1));
        Assert.Equal(1, TaskFiles.Prune(_folder, DateTimeOffset.UtcNow));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void PruneAll_KeepsDataTasksAWeekAndTempTasksADay()
    {
        var data = Path.Combine(_folder, "data");
        var temp = Path.Combine(_folder, "temp");
        var dataTasks = TaskFiles.Folder(AgentAdapters.Of("claude"), data, temp);
        var tempTasks = TaskFiles.Folder(AgentAdapters.Of("codex"), data, temp);
        var twoDays = DateTime.UtcNow - TimeSpan.FromDays(2);
        var dataTask = TaskFiles.Write(dataTasks, "a", "b", "two days old").Path;
        var tempTask = TaskFiles.Write(tempTasks, "a", "b", "two days old").Path;
        var tempFresh = TaskFiles.Write(tempTasks, "a", "b", "fresh").Path;
        File.SetLastWriteTimeUtc(dataTask, twoDays);
        File.SetLastWriteTimeUtc(tempTask, twoDays);
        Assert.Equal(1, TaskFiles.PruneAll(data, temp, DateTimeOffset.UtcNow));
        Assert.True(File.Exists(dataTask));
        Assert.False(File.Exists(tempTask));
        Assert.True(File.Exists(tempFresh));
        Assert.Equal(0, TaskFiles.PruneAll(Path.Combine(_folder, "none"), Path.Combine(_folder, "none"), DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a\u0007b\u0000c", "abc")]
    [InlineData("line\rnext", "line\nnext")]
    [InlineData("tab\there", "tab\there")]
    [InlineData("\u009bcsi", "csi")]
    public void Clean_KeepsOnlyNewlinesAndTabsOfTheControls(string input, string expected) => Assert.Equal(expected, TeamText.Clean(input));

    [Fact]
    public void FollowUp_IsOneMarkedLine()
    {
        Assert.Equal("[From Claude Code (lead)] Agreed? Say so.", TeamText.FollowUp("Claude Code (lead)", "Agreed?\n  Say so."));
        Assert.True(TeamText.FitsInline("short"));
        Assert.False(TeamText.FitsInline("two\nlines"));
        Assert.False(TeamText.FitsInline(new string('x', 601)));
    }

    [Fact]
    public void PathPrepend_PutsTheFolderFirst_Once()
    {
        Assert.Equal(@"C:\SicTerm\cli;C:\Windows;C:\Tools", Sic.Core.Terminals.ConPtySession.PrependPath([@"C:\SicTerm\cli"], @"C:\Windows;c:\sicterm\CLI\;C:\Tools;"));
        Assert.Equal(@"C:\SicTerm\cli", Sic.Core.Terminals.ConPtySession.PrependPath([@"C:\SicTerm\cli"], null));
    }

    [Fact]
    public void Launch_ClaudeGetsTheServerInline()
    {
        var arguments = TeamLaunch.ClaudeMcpArguments(@"C:\Program Files\SicTerm\cli\sic.exe");
        Assert.Equal("--mcp-config", arguments[0]);
        var server = JsonNode.Parse(arguments[1])!["mcpServers"]!["sicterm"]!;
        Assert.Equal(@"C:\Program Files\SicTerm\cli\sic.exe", server["command"]!.GetValue<string>());
        Assert.Equal("mcp", server["args"]![0]!.GetValue<string>());
        Assert.Null(server["env"]);
    }

    [Fact]
    public void Launch_CodexGetsOverridesThatPassThePanesVariables()
    {
        var arguments = TeamLaunch.CodexMcpArguments(@"C:\Users\o'brien\SicTerm\cli\sic.exe");
        Assert.All(arguments.Where((_, index) => index % 2 == 0), option => Assert.Equal("-c", option));
        Assert.Contains("mcp_servers.sicterm.command=\"C:\\\\Users\\\\o'brien\\\\SicTerm\\\\cli\\\\sic.exe\"", arguments);
        Assert.Contains(arguments, item => item.StartsWith("mcp_servers.sicterm.env_vars=[", StringComparison.Ordinal) && item.Contains("\"SICTERM_PANE\"") && item.Contains("\"SICTERM_TOKEN\""));
        Assert.Contains("mcp_servers.sicterm.tool_timeout_sec=600", arguments);
        Assert.DoesNotContain(arguments, item => item.Contains("approval", StringComparison.Ordinal));
        Assert.Equal("mcp_servers.sicterm.command='C:\\SicTerm\\cli\\sic.exe'", TeamLaunch.CodexMcpArguments(@"C:\SicTerm\cli\sic.exe")[1]);
    }

    [Fact]
    public void Launch_ClaudeChildSettingsKeepTheStatusLineAndAddTheStopHook()
    {
        var merged = JsonNode.Parse(TeamLaunch.ClaudeChildSettings("{\"statusLine\":{\"type\":\"command\",\"command\":\"x\",\"padding\":2}}", TeamLaunch.HookCommand(@"C:\Program Files\SicTerm\cli\sic.exe", _ => @"C:\PROGRA~1\SicTerm\cli\sic.exe")))!;
        Assert.Equal(2, merged["statusLine"]!["padding"]!.GetValue<int>());
        var hook = merged["hooks"]!["Stop"]![0]!["hooks"]![0]!;
        Assert.Equal("C:/PROGRA~1/SicTerm/cli/sic.exe hook stop", hook["command"]!.GetValue<string>());
        Assert.NotNull(JsonNode.Parse(TeamLaunch.ClaudeChildSettings(null, "sic hook stop"))!["hooks"]);
    }

    [Fact]
    public void Definition_WithAToolStartsThatTool()
    {
        var fable = new AgentDefinition("fable", "Fable", "claude", [], Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), true, Tool: "claude");
        Assert.Equal("claude", BuiltInAgents.ToolOf(fable));
        var id = Guid.NewGuid().ToString();
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(AgentLaunchBuilder.Build(@"C:\pwsh.exe", fable, Path.GetTempPath(), newSessionId: id).Arguments.Last()));
        Assert.Contains("'--session-id' '" + id + "'", script);
        Assert.Equal("claude", BuiltInAgents.ToolOf(fable with { Tool = null, Id = "claude" }));
    }

    [Fact]
    public void Definition_SavesNoToolForABuiltIn_AndReadsAnOldFile()
    {
        var builtIn = new AgentDefinition("codex", "Codex", "codex", [], @"C:\codex");
        Assert.DoesNotContain("Tool", JsonSerializer.Serialize(builtIn));
        var old = JsonSerializer.Deserialize<AgentDefinition>("{\"Id\":\"codex\",\"Name\":\"Codex\",\"Executable\":\"codex\",\"Arguments\":[],\"HistoryDirectory\":\"C:\\\\codex\",\"Enabled\":true}")!;
        Assert.Null(old.Tool);
        Assert.Equal("codex", old.ToolId);
        Assert.Contains("\"Tool\":\"claude\"", JsonSerializer.Serialize(builtIn with { Id = "fable", Tool = "claude" }));
    }

    private string Lines(string name, params string[] lines)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    [Fact]
    public void Transcript_ClaudeJoinsAMessagesTextBlocks_AndSkipsToolCalls()
    {
        var path = Lines("claude.jsonl",
            "{\"type\":\"user\",\"timestamp\":\"2026-12-16T02:48:51.835Z\",\"message\":{\"role\":\"user\",\"content\":\"Read the task file x. Task k3m9.\"}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-16T02:48:53Z\",\"message\":{\"model\":\"claude-haiku-5-5\",\"id\":\"msg_1\",\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"name\":\"Read\"}]}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-16T02:48:55Z\",\"message\":{\"model\":\"claude-haiku-5-5\",\"id\":\"msg_2\",\"role\":\"assistant\",\"content\":[{\"type\":\"thinking\",\"thinking\":\"\"}]}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-16T02:48:56Z\",\"message\":{\"model\":\"claude-haiku-5-5\",\"id\":\"msg_2\",\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"PROBE3-OK\"}]}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-16T02:48:57Z\",\"message\":{\"model\":\"claude-haiku-5-5\",\"id\":\"msg_2\",\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"k3m9\"}]}}",
            "{\"type\":\"assistant\",\"isSidechain\":true,\"timestamp\":\"2026-12-16T02:48:58Z\",\"message\":{\"id\":\"msg_3\",\"content\":[{\"type\":\"text\",\"text\":\"a subagent's\"}]}}",
            "{\"type\":\"attachment\"}", "{not json");
        var messages = TranscriptTail.Messages("claude", path);
        Assert.Equal(["user", "assistant"], messages.Select(message => message.Role));
        var reply = TranscriptTail.LastReply("claude", path)!;
        Assert.Equal("PROBE3-OK\nk3m9", reply.Text);
        Assert.Equal("claude-haiku-5-5", reply.Model);
        Assert.Null(TranscriptTail.LastReply("claude", path, since: DateTimeOffset.Parse("2026-12-16T03:00:00Z")));
    }

    [Fact]
    public void Transcript_CodexReadsEachTurnsEnd_WithItsModel()
    {
        var path = Lines("rollout.jsonl",
            "{\"timestamp\":\"2026-12-16T02:54:52.699Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-6-luna\"}}",
            "{\"timestamp\":\"2026-12-16T02:54:52.715Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"Read the task file. Task x7q3.\"}}",
            "{\"timestamp\":\"2026-12-16T02:54:53.978Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"I'll read it.\"}]}}",
            "{\"timestamp\":\"2026-12-16T02:55:00.440Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"PROBE3-OK x7q3\"}}");
        var reply = TranscriptTail.LastReply("codex", path)!;
        Assert.Equal("PROBE3-OK x7q3", reply.Text);
        Assert.Equal("gpt-6-luna", reply.Model);
        Assert.Equal(["user", "assistant"], TranscriptTail.Messages("codex", path).Select(message => message.Role));
    }

    [Fact]
    public void Transcript_AgyReadsModelStepsWithWordsAndNoToolCalls()
    {
        var path = Lines("transcript_full.jsonl",
            "{\"step_index\":1,\"source\":\"USER\",\"type\":\"GENERIC\",\"content\":\"Read the task file. Task g5t2.\",\"created_at\":\"2026-12-16T03:00:20Z\"}",
            "{\"step_index\":3,\"source\":\"MODEL\",\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"2026-12-16T03:00:22Z\",\"model\":\"gemini-4-neon-high\",\"tool_calls\":[{\"name\":\"read_file\"}]}",
            "{\"step_index\":9,\"source\":\"MODEL\",\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"2026-12-16T03:00:47Z\",\"model\":\"gemini-4-neon-high\",\"content\":\"PROBE4-OK g5t2\"}");
        var reply = TranscriptTail.LastReply("agy", path)!;
        Assert.Equal("PROBE4-OK g5t2", reply.Text);
        Assert.Equal("gemini-4-neon-high", reply.Model);
    }

    [Fact]
    public void Transcript_FindsTheCodexRolloutThatBeganWithTheNonce()
    {
        var since = DateTimeOffset.Now - TimeSpan.FromMinutes(1);
        var day = Path.Combine(_folder, "sessions", since.LocalDateTime.ToString("yyyy"), since.LocalDateTime.ToString("MM"), since.LocalDateTime.ToString("dd"));
        Directory.CreateDirectory(day);
        // The pointer as the rollout keeps it, JSON-escaped: the nonce is in the task file's name.
        string Started(string nonce) => "{\"payload\":{\"message\":" + JsonSerializer.Serialize(TaskFiles.Pointer(Path.Combine(@"C:\Users\x\AppData\Local\Temp\SicTerm\tasks", "task-" + nonce + ".md"))) + "}}\n";
        File.WriteAllText(Path.Combine(day, "rollout-a.jsonl"), Started("aaaaaa"));
        File.WriteAllText(Path.Combine(day, "rollout-b.jsonl"), Started("bbbbbb"));
        Assert.EndsWith("rollout-b.jsonl", TranscriptTail.FindCodexRollout(_folder, "bbbbbb", since));
        Assert.Null(TranscriptTail.FindCodexRollout(_folder, "cccccc", since));
        Assert.Null(TranscriptTail.FindCodexRollout(_folder, "bbbbbb", DateTimeOffset.Now + TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Transcript_ReadsOnlyTheEndOfALargeFile()
    {
        var path = Path.Combine(_folder, "big.jsonl");
        var filler = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\"}}\n";
        File.WriteAllText(path, string.Concat(Enumerable.Repeat(filler, 30000)) + "{\"timestamp\":\"2026-12-16T02:55:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"end\"}}\n");
        Assert.Equal("end", TranscriptTail.LastReply("codex", path, tailBytes: 4096)!.Text);
        Assert.Empty(TranscriptTail.Messages("codex", Path.Combine(_folder, "missing.jsonl")));
    }
}
