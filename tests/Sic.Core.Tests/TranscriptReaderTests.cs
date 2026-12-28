using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TranscriptReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "command-central-history-tests-" + Guid.NewGuid().ToString("N"));
    private const string Id = "01234567-89ab-4def-8123-456789abcdef";

    public TranscriptReaderTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ReadJsonLines_UsesSavedTitleAndExcludesInternalMetadataMessages()
    {
        var path = Path.Combine(_root, "metadata.jsonl");
        File.WriteAllLines(path, new object[]
        {
            new { type = "user", sessionId = Id, cwd = _root, isMeta = true, message = new { role = "user", content = "INTERNAL-ONLY" } },
            new { type = "user", sessionId = Id, cwd = _root, message = new { role = "user", content = "Actual question" } },
            new { type = "ai-title", sessionId = Id, aiTitle = "Saved conversation title" }
        }.Select(row => JsonSerializer.Serialize(row)));
        var result = TranscriptReader.ReadJsonLines(new("claude", "Claude", "claude", [], _root), path)!;
        Assert.Equal("Saved conversation title", result.Title);
        Assert.DoesNotContain("INTERNAL-ONLY", result.Body);
        Assert.True(result.TextIndexed);
        Assert.Null(result.TextNote);
    }

    [Fact]
    public void ReadJsonLines_IgnoresAnIncompleteTrailingWriteButRejectsConflictingIdentity()
    {
        var path = Path.Combine(_root, "partial.jsonl");
        var header = JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = Id, cwd = _root } });
        File.WriteAllText(path, header + "\n{\"type\":");
        var agent = new AgentDefinition("codex", "Codex", "codex", [], _root);
        Assert.Equal(Id, TranscriptReader.ReadJsonLines(agent, path)!.SessionId);
        File.AppendAllText(path, "\"session_meta\",\"payload\":{\"id\":\"abcdef01-2345-4678-9012-3456789abcde\"}}\n");
        Assert.Throws<InvalidDataException>(() => TranscriptReader.ReadJsonLines(agent, path));
        Assert.Throws<InvalidDataException>(() => TranscriptReader.ReadMetadata(agent, path));
    }

    [Fact]
    public void ReadJsonLines_RejectsAnUntrustedIdentityAndNeverInventsAFolder()
    {
        var path = Path.Combine(_root, "identity.jsonl");
        var agent = new AgentDefinition("codex", "Codex", "codex", [], _root);
        File.WriteAllText(path, JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = "--last" } }));
        Assert.Throws<InvalidDataException>(() => TranscriptReader.ReadJsonLines(agent, path));
        Assert.Throws<InvalidDataException>(() => TranscriptReader.ReadMetadata(agent, path));
        File.WriteAllText(path, JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = Id } }));
        Assert.Null(TranscriptReader.ReadJsonLines(agent, path)!.WorkingDirectory);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void ReadJsonLines_PreservesAuthoritativeIdentityFolderAndText(string agentId)
    {
        var path = Path.Combine(_root, "conversation.jsonl");
        object[] rows = agentId == "claude"
            ? [new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:30:00Z", message = new { role = "user", content = "Find the cobalt lighthouse" } },
                new { type = "assistant", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:31:00Z", message = new { role = "assistant", content = new[] { new { type = "text", text = "The lighthouse is ready." } } } }]
            : [new { type = "session_meta", timestamp = "2026-09-26T16:30:00Z", payload = new { id = Id, cwd = _root, timestamp = "2026-09-26T16:30:00Z" } },
                new { type = "response_item", timestamp = "2026-09-26T16:30:01Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text = "Find the cobalt lighthouse" } } } },
                new { type = "response_item", timestamp = "2026-09-26T16:31:00Z", payload = new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "The lighthouse is ready." } } } }];
        File.WriteAllLines(path, rows.Select(row => JsonSerializer.Serialize(row)));
        var original = File.ReadAllBytes(path);
        var result = TranscriptReader.ReadJsonLines(new AgentDefinition(agentId, agentId, agentId, [], _root), path)!;
        Assert.Equal(Id, result.SessionId);
        Assert.Equal(_root, result.WorkingDirectory);
        Assert.Equal("Find the cobalt lighthouse", result.Title);
        Assert.Contains("The lighthouse is ready.", result.Body);
        Assert.Equal(DateTimeOffset.Parse("2026-09-26T16:30:00Z"), result.StartedAt);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void ReadJsonLines_SkipsCodexsAgentsPreambleForTheTitleAndTheExcerpt()
    {
        // Codex opens a rollout with its environment block and the folder's AGENTS.md as user messages, before the first request.
        var path = Path.Combine(_root, "preamble.jsonl");
        object[] rows =
        [
            new { type = "session_meta", timestamp = "2026-10-20T16:30:00Z", payload = new { id = Id, cwd = _root } },
            new { type = "response_item", timestamp = "2026-10-20T16:30:01Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text = "<environment_context>\n  <cwd>" + _root + "</cwd>\n</environment_context>" } } } },
            new { type = "response_item", timestamp = "2026-10-20T16:30:01Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text = "# AGENTS.md instructions for " + _root + "\n\n<INSTRUCTIONS>\nAlways tidy up.\n</INSTRUCTIONS>" } } } },
            new { type = "response_item", timestamp = "2026-10-20T16:30:02Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text = "Find the cobalt lighthouse" } } } }
        ];
        File.WriteAllLines(path, rows.Select(row => JsonSerializer.Serialize(row)));
        var agent = new AgentDefinition("codex", "Codex", "codex", [], _root);
        Assert.Equal("Find the cobalt lighthouse", TranscriptReader.ReadJsonLines(agent, path)!.Title);
        var metadata = TranscriptReader.ReadMetadata(agent, path)!;
        Assert.Equal("Find the cobalt lighthouse", metadata.Title);
        Assert.StartsWith("You\nFind the cobalt lighthouse", metadata.Body);
        // A rollout holding the preamble alone has no request to be titled after.
        File.WriteAllLines(path, rows.Take(3).Select(row => JsonSerializer.Serialize(row)));
        Assert.Equal("Untitled conversation", TranscriptReader.ReadJsonLines(agent, path)!.Title);
    }

    [Fact]
    public void ReadSessionId_StopsAtTheFirstRecordThatNamesTheSessionAndSkipsWhatTheImportSkips()
    {
        var path = Path.Combine(_root, "identity-first.jsonl");
        var claude = new AgentDefinition("claude", "Claude", "claude", [], _root);
        File.WriteAllLines(path, new object[]
        {
            new { type = "summary", summary = "A continued session" },
            new { type = "user", sessionId = "ffffffff-ffff-4fff-8fff-ffffffffffff", isSidechain = true, message = new { role = "user", content = "a subagent's record" } },
            new { type = "user", sessionId = Id, cwd = _root, message = new { role = "user", content = "Actual question" } },
            new { type = "assistant", sessionId = "abcdef01-2345-4678-9012-3456789abcde", message = new { role = "assistant", content = "a later record naming another session" } }
        }.Select(row => JsonSerializer.Serialize(row)));
        Assert.Equal(Id, TranscriptReader.ReadSessionId(claude, path));
        // The import's scan still refuses the conflict the fast read does not look for.
        Assert.Throws<InvalidDataException>(() => TranscriptReader.ReadMetadata(claude, path));
        var codex = new AgentDefinition("codex", "Codex", "codex", [], _root);
        var rollout = Path.Combine(_root, "rollout.jsonl");
        File.WriteAllText(rollout, JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = Id, cwd = _root } }) + "\n{\"type\":");
        Assert.Equal(Id, TranscriptReader.ReadSessionId(codex, rollout));
        File.WriteAllText(rollout, JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = "--last" } }));
        Assert.Throws<InvalidDataException>(() => TranscriptReader.ReadSessionId(codex, rollout));
        File.WriteAllText(path, JsonSerializer.Serialize(new { type = "summary", summary = "nothing else" }) + "\n");
        Assert.Throws<InvalidDataException>(() => TranscriptReader.ReadSessionId(claude, path));
        File.WriteAllText(path, "{broken\n" + JsonSerializer.Serialize(new { type = "user", sessionId = Id }) + "\n");
        Assert.Equal(Id, TranscriptReader.ReadSessionId(claude, path));
    }

    /// <summary>
    /// What a PC that stopped while an agent wrote leaves in a transcript: null characters for a line, or round one, and lines cut short. The records
    /// between them are read as ever, and by both reads.
    /// </summary>
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void DamagedLines_ArePassedOver_AndTheRestRead(string tool)
    {
        var agent = new AgentDefinition(tool, "Agent", tool, [], _root);
        var path = Path.Combine(_root, "damaged.jsonl");
        string Message(string role, string text) => tool == "claude"
            ? JsonSerializer.Serialize(new { type = role, sessionId = Id, cwd = _root, timestamp = "2026-12-28T10:00:00Z", message = new { role, content = text } })
            : JsonSerializer.Serialize(new { type = "response_item", timestamp = "2026-12-28T10:00:00Z", payload = new { type = "message", role, content = new[] { new { type = "input_text", text } } } });
        var nulls = new string('\0', 4096);
        string[] lines = [nulls, .. tool == "codex" ? [JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = Id, cwd = _root } })] : Array.Empty<string>(),
            Message("user", "first question"), nulls, "{\"type\":\"user\",\"sess", "not json", "[1]", nulls + Message("assistant", "an answer") + nulls, "{\"a\":\"\0\"}", Message("user", "last question")];
        File.WriteAllText(path, string.Join("\n", lines) + "\n" + nulls);
        var conversation = TranscriptReader.ReadJsonLines(agent, path)!;
        Assert.Equal(Id, conversation.SessionId);
        Assert.Equal("You\nfirst question\n\nAgent\nan answer\n\nYou\nlast question", conversation.Body);
        Assert.Equal(Id, TranscriptReader.ReadMetadata(agent, path)!.SessionId);
        Assert.Equal(Id, TranscriptReader.ReadSessionId(agent, path));
    }

    /// <summary>Damage does not hide that a transcript names two conversations.</summary>
    [Fact]
    public void DamagedLines_LeaveAConflictRefused()
    {
        var path = Path.Combine(_root, "conflict.jsonl");
        static string Row(string id) => JsonSerializer.Serialize(new { type = "user", sessionId = id, message = new { role = "user", content = "x" } });
        File.WriteAllText(path, Row(Id) + "\n\0\0\0\n" + Row("abcdef01-2345-4678-9012-3456789abcde") + "\n");
        var refused = Assert.Throws<InvalidDataException>(() => TranscriptReader.ReadJsonLines(new("claude", "Claude", "claude", [], _root), path));
        Assert.Contains("conflicting", refused.Message);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("\0\0\0\0", true)]
    [InlineData("\0\0\n{\"half\":", true)]
    [InlineData("{\"half\":", true)]
    [InlineData("\0\0\n{\"type\":\"summary\"}\n", true)]
    // Whole, but none of SicTerm's to list, and one whose last line is being written.
    [InlineData("{\"type\":\"summary\"}\n", false)]
    [InlineData("{\"type\":\"summary\"}\n{\"half\":", false)]
    public void WithoutAnId_ATranscriptIsDamagedOnlyWhereItLostSomething(string text, bool damaged)
    {
        var path = Path.Combine(_root, "none.jsonl");
        File.WriteAllText(path, text);
        var claude = new AgentDefinition("claude", "Claude", "claude", [], _root);
        foreach (var read in new Action[] { () => TranscriptReader.ReadJsonLines(claude, path), () => TranscriptReader.ReadSessionId(claude, path) })
            Assert.Equal(damaged, Record.Exception(read) is DamagedTranscriptException);
    }

    /// <summary>A text cut through the middle of a character by the agent itself is that text's loss alone.</summary>
    [Fact]
    public void ATextThatIsNoText_IsPassedOver()
    {
        var path = Path.Combine(_root, "half.jsonl");
        File.WriteAllText(path, "{\"type\":\"user\",\"sessionId\":\"" + Id + "\",\"message\":{\"role\":\"user\",\"content\":\"cut \\ud83d\"}}\n"
            + JsonSerializer.Serialize(new { type = "user", sessionId = Id, message = new { role = "user", content = "whole" } }) + "\n");
        Assert.Equal("You\nwhole", TranscriptReader.ReadJsonLines(new("claude", "Claude", "claude", [], _root), path)!.Body);
    }

    [Fact]
    public void ReadMetadata_KeepsIdentityTimingAndABoundedExcerptWithoutTheFullText()
    {
        var path = Path.Combine(_root, "large.jsonl");
        var padding = new string('x', 50_000);
        File.WriteAllLines(path, new object[]
        {
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:30:00Z", message = new { role = "user", content = "<command-name>/clear</command-name>" } },
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:31:00Z", message = new { role = "user", content = "Find the cobalt lighthouse " + padding } },
            new { type = "assistant", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:32:00Z", message = new { role = "assistant", content = "The lighthouse is ready." } },
            new { type = "custom-title", sessionId = Id, customTitle = "Lighthouse work" }
        }.Select(row => JsonSerializer.Serialize(row)));
        var agent = new AgentDefinition("claude", "Claude", "claude", [], _root);
        var full = TranscriptReader.ReadJsonLines(agent, path)!;
        var metadata = TranscriptReader.ReadMetadata(agent, path, "too large")!;
        Assert.Equal((full.SessionId, full.WorkingDirectory, full.Title, full.StartedAt, full.UpdatedAt),
            (metadata.SessionId, metadata.WorkingDirectory, metadata.Title, metadata.StartedAt, metadata.UpdatedAt));
        Assert.Equal("Lighthouse work", metadata.Title);
        Assert.True(full.TextIndexed);
        Assert.False(metadata.TextIndexed);
        Assert.Equal("too large", metadata.TextNote);
        Assert.StartsWith("You\nFind the cobalt lighthouse", metadata.Body);
        Assert.True(metadata.Body.Length <= TranscriptReader.ExcerptLength + 8, "the excerpt must stay bounded");
        Assert.DoesNotContain("The lighthouse is ready.", metadata.Body);
        Assert.DoesNotContain("<command-name>", metadata.Body);
        Assert.Contains("The lighthouse is ready.", full.Body);
    }

    [Fact]
    public void ATranscriptThatOpensWithACommandIsTitledAfterTheFirstRealRequest()
    {
        var path = Path.Combine(_root, "cleared.jsonl");
        File.WriteAllLines(path, new object[]
        {
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:30:00Z", message = new { role = "user", content = "<command-name>/clear</command-name>\n<command-message>clear</command-message>" } },
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:31:00Z", message = new { role = "user", content = "Sessions pane grouping and layout\nSecond line." } },
            new { type = "assistant", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:32:00Z", message = new { role = "assistant", content = "Looking." } }
        }.Select(row => JsonSerializer.Serialize(row)));
        var agent = new AgentDefinition("claude", "Claude", "claude", [], _root);
        Assert.Equal("Sessions pane grouping and layout", TranscriptReader.ReadJsonLines(agent, path)!.Title);
        Assert.Equal("Sessions pane grouping and layout", TranscriptReader.ReadMetadata(agent, path, "too large")!.Title);
        // A transcript of commands alone is titled after the command itself rather than its record or nothing.
        var only = Path.Combine(_root, "only-commands.jsonl");
        File.WriteAllLines(only, new object[]
        {
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:30:00Z", message = new { role = "user", content = "<command-name>/clear</command-name>\n<command-message>clear</command-message>" } },
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-09-26T16:31:00Z", message = new { role = "user", content = "/help" } }
        }.Select(row => JsonSerializer.Serialize(row)));
        Assert.Equal("/clear", TranscriptReader.ReadJsonLines(agent, only)!.Title);
        Assert.Equal("/help", ConversationTitles.Resolve(null, "/help\nmore"));
        Assert.False(ConversationTitles.IsMeaningful("  <local-command-stdout>x</local-command-stdout>"));
        Assert.True(ConversationTitles.IsMeaningful("Find the lighthouse"));
    }

    [Fact]
    public void ASubAgentsTaskFilePointer_TitlesNothing()
    {
        var pointer = TaskFiles.Pointer(@"C:\Users\me\AppData\Local\SuperIntelligentChat\team-briefs\teammate-7ds3k3.md", "Antigravity (lead)");
        var followUp = TaskFiles.Pointer(@"C:\Users\me\AppData\Local\Temp\SicTerm\team-briefs\teammate-followup-h22jrc.md", "Antigravity (lead)", followUp: true);
        Assert.True(ConversationTitles.IsTaskPointer(pointer));
        Assert.True(ConversationTitles.IsTaskPointer("  " + pointer + "\r\n"));
        Assert.True(ConversationTitles.IsTaskPointer(followUp));
        Assert.True(ConversationTitles.IsTaskPointer(TaskFiles.Pointer(@"C:\Program Files\SicTerm data\team-briefs\x-a1b2c3.md", "Claude [work] (lead)", "QA", "Check it")));
        // The earlier pointers, alone and after a lead's name, are still known.
        Assert.True(ConversationTitles.IsTaskPointer(@"Read the task file C:\Users\me\AppData\Local\SuperIntelligentChat\tasks\task-7ds3k3.md and follow its instructions."));
        Assert.True(ConversationTitles.IsTaskPointer(@"[From Claude [work] (lead)] Read the task file C:\t\task-a1b2c3.md and follow its instructions."));
        Assert.False(ConversationTitles.IsMeaningful(pointer));
        Assert.False(ConversationTitles.IsMeaningful(followUp));
        // A real request that mentions a task file, an inline follow-up, and a pointer with more after it are all requests.
        Assert.False(ConversationTitles.IsTaskPointer("Read the task file notes.md and tell me what it asks."));
        Assert.False(ConversationTitles.IsTaskPointer(TeamText.FollowUp("Codex (lead)", "Run the tests again and report the failures.")));
        Assert.False(ConversationTitles.IsTaskPointer(pointer + "\nThen also check the build."));
        Assert.True(ConversationTitles.IsMeaningful("[From Codex (lead)] Run the tests again and report the failures."));

        // A sub-agent's transcript is titled after its first real request, not the pointer it opens with.
        var path = Path.Combine(_root, "sub-agent.jsonl");
        File.WriteAllLines(path, new object[]
        {
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-12-17T01:00:00Z", message = new { role = "user", content = pointer } },
            new { type = "assistant", sessionId = Id, cwd = _root, timestamp = "2026-12-17T01:01:00Z", message = new { role = "assistant", content = "On it." } },
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-12-17T01:02:00Z", message = new { role = "user", content = followUp } },
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-12-17T01:03:00Z", message = new { role = "user", content = "[From Antigravity (lead)] Reply with the line number." } }
        }.Select(row => JsonSerializer.Serialize(row)));
        var agent = new AgentDefinition("claude", "Claude", "claude", [], _root);
        Assert.Equal("[From Antigravity (lead)] Reply with the line number.", TranscriptReader.ReadJsonLines(agent, path)!.Title);
    }

    [Fact]
    public void ASubAgentsPointer_TitlesItByRoleAndAsk_AndAnAgentsTaskFileTitleCountsAsNone()
    {
        var pointer = TaskFiles.Pointer(@"C:\d\team-briefs\reviewer-audit-the-leader-screens-gvdsxu.md", "Codex (lead)", "Reviewer", "Audit the leader screens");
        Assert.Equal("Reviewer: Audit the leader screens", ConversationTitles.FromTaskPointer(pointer));
        Assert.Equal("Reviewer: Also check contrast", ConversationTitles.FromTaskPointer(TaskFiles.Pointer(@"C:\x.md", "a", "Reviewer", "Also check contrast", followUp: true)));
        Assert.Equal("Reviewer", ConversationTitles.FromTaskPointer(TaskFiles.Pointer(@"C:\x.md", "a", "Reviewer")));
        Assert.Null(ConversationTitles.FromTaskPointer(@"Read the task file C:\t\task-gvdsxu.md and follow its instructions."));
        // Pointers written with "→" and "—", before the line was plain ASCII, still read the same.
        const string unicode = @"[From Codex (lead) → Reviewer] Audit the leader screens — full brief at C:\d\x-gvdsxu.md; read it and follow its instructions.";
        Assert.True(ConversationTitles.IsTaskPointer(unicode));
        Assert.Equal("Reviewer: Audit the leader screens", ConversationTitles.FromTaskPointer(unicode));
        Assert.Equal("Reviewer: More", ConversationTitles.FromTaskPointer(@"[From a → Reviewer] Follow-up: More — full message at C:\x.md; read it and follow its instructions."));
        Assert.Equal("Reviewer", ConversationTitles.FromTaskPointer(@"[From a → Reviewer] Follow-up — full message at C:\x.md; read it and follow its instructions."));
        Assert.Equal("Reviewer: Fix the A - B split", ConversationTitles.FromTaskPointer(@"[From a -> Reviewer] Fix the A - B split - full brief at C:\x.md; read it and follow its instructions."));
        Assert.False(ConversationTitles.IsTaskPointer(@"[From a -> Reviewer] Audit it - full brief at C:\x.md; read it and follow its instructions. Then more."));
        Assert.Null(ConversationTitles.FromTaskPointer("Audit the leader screens"));
        Assert.Null(ConversationTitles.FromTaskPointer(null));

        Assert.True(ConversationTitles.IsLegacyTaskTitle("Task file gvdsxu"));
        Assert.True(ConversationTitles.IsLegacyTaskTitle("  task file Task-K6T4UF "));
        Assert.False(ConversationTitles.IsLegacyTaskTitle("Task file cleanup for the build"));
        Assert.False(ConversationTitles.IsLegacyTaskTitle("Task file abc"));
        Assert.Equal("Fix it", ConversationTitles.Resolve("Task file gvdsxu", "Fix it"));

        // The agent's own title wins; "Task file <nonce>" is none, so the pointer's role and ask title it, ahead of later requests.
        var path = Path.Combine(_root, "sub-agent-titled.jsonl");
        object[] Rows(string? aiTitle) =>
        [
            .. aiTitle is null ? Array.Empty<object>() : [new { type = "ai-title", sessionId = Id, aiTitle }],
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-12-17T01:00:00Z", message = new { role = "user", content = pointer } },
            new { type = "assistant", sessionId = Id, cwd = _root, timestamp = "2026-12-17T01:01:00Z", message = new { role = "assistant", content = "Received from Codex (lead)." } },
            new { type = "user", sessionId = Id, cwd = _root, timestamp = "2026-12-17T01:03:00Z", message = new { role = "user", content = "[From Codex (lead)] Reply with the line number." } }
        ];
        var agent = new AgentDefinition("claude", "Claude", "claude", [], _root);
        File.WriteAllLines(path, Rows("Task file gvdsxu").Select(row => JsonSerializer.Serialize(row)));
        Assert.Equal("Reviewer: Audit the leader screens", TranscriptReader.ReadJsonLines(agent, path)!.Title);
        File.WriteAllLines(path, Rows(null).Select(row => JsonSerializer.Serialize(row)));
        Assert.Equal("Reviewer: Audit the leader screens", TranscriptReader.ReadJsonLines(agent, path)!.Title);
        File.WriteAllLines(path, Rows("Leader screen audit").Select(row => JsonSerializer.Serialize(row)));
        Assert.Equal("Leader screen audit", TranscriptReader.ReadJsonLines(agent, path)!.Title);
    }
}
