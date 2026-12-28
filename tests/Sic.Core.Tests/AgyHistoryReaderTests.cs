using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Antigravity's history as agy 1.5.30 writes it (December 13, 2026): history.jsonl in its home, a transcript per conversation under brain.</summary>
public sealed class AgyHistoryReaderTests : IDisposable
{
    private const string First = "3eeb1467-edc4-4b22-a29d-c4e4ae8f5809", Second = "0a8c2462-b22b-46ad-aa88-d3ca871ba680";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-agy-history-tests-" + Guid.NewGuid().ToString("N"));
    private readonly AgentDefinition _agent;
    private readonly string _folder;
    private readonly DateTimeOffset _start = new(2026, 12, 13, 23, 22, 10, TimeSpan.Zero);

    public AgyHistoryReaderTests()
    {
        _agent = new AgentDefinition("agy", "Antigravity", "agy", [], _root);
        _folder = Path.Combine(_root, "work", "agytest");
        Directory.CreateDirectory(_folder);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Line(string display, DateTimeOffset at, string workspace, string? id, bool slash = false) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["display"] = display, ["timestamp"] = at.ToUnixTimeMilliseconds(), ["workspace"] = workspace,
            ["conversationId"] = id, ["type"] = slash ? "slash_command" : null
        }.Where(pair => pair.Value is not null).ToDictionary());

    private void WriteHistory(params string[] lines) => File.WriteAllText(Path.Combine(_root, AgyHistoryReader.HistoryFile), string.Join("\n", lines) + "\n");

    private string WriteTranscript(string id, params object[] records)
    {
        var path = AgyHistoryReader.TranscriptPath(_agent, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\n", records.Select(record => JsonSerializer.Serialize(record))) + "\n");
        return path;
    }

    private static object User(int step, string request, DateTimeOffset at) => new
    {
        step_index = step, source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", created_at = at.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        content = "<USER_REQUEST>\n" + request + "\n</USER_REQUEST>\n<ADDITIONAL_METADATA>\nThe current local time is: 2026-12-13T17:22:10-06:00.\n</ADDITIONAL_METADATA>"
    };

    private static object Reply(int step, string? text, DateTimeOffset at) => new
    {
        step_index = step, source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE", created_at = at.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        model = "gemini-4-hydrogen-low", input_tokens = 10960, cache_read_tokens = 0, output_tokens = 24, content = text, thinking = "hidden reasoning",
        tool_calls = text is null ? new[] { new { name = "run_command", args = new { CommandLine = "Remove-Item junk.txt" } } } : null
    };

    [Fact]
    public void AConversationIsReadFromItsHistoryLinesAndItsTranscript()
    {
        WriteHistory(
            Line("Reply with only the word ALPHA.", _start, _folder, null),
            Line("Reply with only the word ALPHA.", _start, _folder, First),
            Line("Now reply with only the word BRAVO.", _start.AddMinutes(1), _folder, First),
            Line("/exit", _start.AddMinutes(4), _folder, First, slash: true));
        WriteTranscript(First,
            User(0, "Reply with only the word ALPHA.", _start),
            Reply(1, "ALPHA", _start),
            User(2, "Now reply with only the word BRAVO.", _start.AddMinutes(1)),
            Reply(3, null, _start.AddMinutes(1)),
            new { step_index = 4, source = "MODEL", type = "GENERIC", status = "DONE", created_at = _start.AddMinutes(2).ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "Command exited with code 0." },
            Reply(5, "BRAVO", _start.AddMinutes(2)));
        var result = AgyHistoryReader.Read(_agent, _ => null);
        var (conversation, fingerprint) = Assert.Single(result.Imported);
        Assert.Equal("agy", conversation.AgentId);
        Assert.Equal(First, conversation.SessionId);
        Assert.Equal(_folder, conversation.WorkingDirectory);
        Assert.Equal("Reply with only the word ALPHA.", conversation.Title);
        Assert.Equal(_start, conversation.StartedAt);
        Assert.Equal(_start.AddMinutes(4), conversation.UpdatedAt);
        // The request without agy's metadata, the replies' text alone: no thinking, no tool calls, no tool output.
        Assert.Equal("You\nReply with only the word ALPHA.\n\nAntigravity\nALPHA\n\nYou\nNow reply with only the word BRAVO.\n\nAntigravity\nBRAVO", conversation.Body);
        Assert.True(conversation.TextIndexed);
        Assert.Equal(AgyHistoryReader.TranscriptPath(_agent, First), conversation.SourcePath);
        // Unchanged, it is not read again.
        var again = AgyHistoryReader.Read(_agent, id => id == First ? fingerprint : null);
        Assert.Empty(again.Imported);
        Assert.Equal(1, again.Unchanged);
    }

    [Fact]
    public void AReplyMovesTheFingerprint()
    {
        WriteHistory(Line("ALPHA please", _start, _folder, First));
        WriteTranscript(First, User(0, "ALPHA please", _start));
        var fingerprint = Assert.Single(AgyHistoryReader.Read(_agent, _ => null).Imported).Fingerprint;
        WriteTranscript(First, User(0, "ALPHA please", _start), Reply(1, "ALPHA", _start.AddSeconds(2)));
        var reread = Assert.Single(AgyHistoryReader.Read(_agent, id => fingerprint).Imported);
        Assert.Contains("Antigravity\nALPHA", reread.Conversation.Body);
    }

    [Fact]
    public void AConversationWithoutItsTranscriptOrWithAnotherKindOfIdIsNotListed()
    {
        WriteHistory(
            Line("cleaned away", _start, _folder, Second),
            Line("not agy's", _start, _folder, "not-a-guid"),
            "{ broken",
            Line("kept", _start.AddMinutes(1), _folder, First));
        WriteTranscript(First, User(0, "kept", _start.AddMinutes(1)));
        var result = AgyHistoryReader.Read(_agent, _ => null);
        Assert.Equal(First, Assert.Single(result.Imported).Conversation.SessionId);
        Assert.Equal(["not-a-guid"], result.Unlisted!);
        Assert.False(AgyHistoryReader.Exists(_agent, Second));
        Assert.True(AgyHistoryReader.Exists(_agent, First));
    }

    /// <summary>A damaged line costs itself, and a transcript that is nothing but damage costs only its own conversation, never the agent's others.</summary>
    [Fact]
    public void DamagedTranscripts_CostNoOtherConversation()
    {
        WriteHistory("\0\0\0\0", Line("kept", _start, _folder, First), Line("lost", _start, _folder, Second));
        var kept = WriteTranscript(First, User(0, "kept", _start), Reply(1, "ANSWER", _start));
        var lines = File.ReadAllLines(kept);
        File.WriteAllText(kept, lines[0] + "\n\0\0\0\0\n{\"cut\n" + lines[1] + "\n");
        var lost = WriteTranscript(Second, User(0, "lost", _start));
        File.WriteAllText(lost, new string('\0', 512));
        var result = AgyHistoryReader.Read(_agent, _ => null);
        Assert.Equal("You\nkept\n\nAntigravity\nANSWER", Assert.Single(result.Imported).Conversation.Body);
        var (path, error) = Assert.Single(result.Failed!);
        Assert.Equal(lost, path);
        Assert.IsType<DamagedTranscriptException>(error);
        // A conversation just begun, its transcript still empty, is listed.
        File.WriteAllText(lost, "");
        Assert.Equal(2, AgyHistoryReader.Read(_agent, _ => null).Imported.Count);
    }

    [Fact]
    public void AboveTheFullTextLimitOnlyTheFirstRequestIsKept()
    {
        WriteHistory(Line("first ask", _start, _folder, First));
        WriteTranscript(First, User(0, "first ask", _start), Reply(1, new string('x', 400), _start));
        var conversation = Assert.Single(AgyHistoryReader.Read(_agent, _ => null, fullTextLimit: 100).Imported).Conversation;
        Assert.False(conversation.TextIndexed);
        Assert.Equal("You\nfirst ask", conversation.Body);
        Assert.NotNull(conversation.TextNote);
    }

    [Fact]
    public void ATranscriptWithoutItsRequestYetIsTitledFromTheLineAsTyped()
    {
        WriteHistory(Line("/model", _start, _folder, First, slash: true), Line("Explain the build", _start.AddSeconds(5), _folder, First));
        WriteTranscript(First, new { step_index = 0, type = "GENERIC", created_at = _start.ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "setup" });
        Assert.Equal("Explain the build", Assert.Single(AgyHistoryReader.Read(_agent, _ => null).Imported).Conversation.Title);
    }

    [Fact]
    public void TheRequestIsWhatItsTagsHold()
    {
        Assert.Equal("Do it", AgyHistoryReader.Request("<USER_REQUEST>\nDo it\n</USER_REQUEST>\n<USER_SETTINGS_CHANGE>\nModel\n</USER_SETTINGS_CHANGE>"));
        Assert.Equal("untagged", AgyHistoryReader.Request(" untagged "));
        Assert.Equal("cut short", AgyHistoryReader.Request("<USER_REQUEST>cut short"));
    }

    [Fact]
    public void FindCreated_TakesAConversationBegunInTheFolderSinceTheLaunch()
    {
        var launchedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        var other = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(other);
        // An older conversation resumed here since the launch: its brain folder is older than the launch.
        WriteTranscript(Second, User(0, "old", launchedAt.AddDays(-1)));
        Directory.SetCreationTimeUtc(Path.Combine(_root, "brain", Second), launchedAt.AddDays(-1).UtcDateTime);
        WriteTranscript(First, User(0, "new", launchedAt));
        WriteHistory(
            Line("old", launchedAt.AddDays(-1), _folder, Second),
            Line("new", launchedAt.AddSeconds(1), _folder, null),
            Line("new", launchedAt.AddSeconds(1), _folder.ToUpperInvariant() + Path.DirectorySeparatorChar, First),
            Line("again", launchedAt.AddSeconds(2), _folder, Second),
            Line("elsewhere", launchedAt.AddSeconds(2), other, "27a66cca-90d8-47db-8327-de20928f9980"));
        Assert.Equal([First], AgyHistoryReader.FindCreated(_agent, _folder, launchedAt));
        Assert.Empty(AgyHistoryReader.FindCreated(_agent, _folder, launchedAt, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { First }));
        Assert.Empty(AgyHistoryReader.FindCreated(_agent, _folder, launchedAt.AddMinutes(1)));
    }

    [Fact]
    public void FindCreated_WithNoHistoryYetFindsNothing() => Assert.Empty(AgyHistoryReader.FindCreated(_agent, _folder, DateTimeOffset.UtcNow));

    [Fact]
    public void ResumeChecksTheTranscriptByTheId()
    {
        Assert.Equal(ResumeVerdict.SessionMissing, ResumeSource.Check(_agent, null, First));
        WriteTranscript(First, User(0, "x", _start));
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(_agent, null, First));
    }

    [Fact]
    public void TheIndexerImportsAntigravitysConversations()
    {
        WriteHistory(Line("index me", _start, _folder, First));
        WriteTranscript(First, User(0, "index me", _start), Reply(1, "indexed", _start));
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var indexer = new HistoryIndexer(catalog);
        var result = indexer.Refresh([_agent]);
        Assert.Equal(1, result.Imported);
        Assert.Equal(First, catalog.GetHeader("agy:" + First)?.SessionId);
        Assert.Equal(1, indexer.Refresh([_agent]).Unchanged);
    }

    /// <summary>A SicTerm tool call and its output as agy's full transcript records them: the call, then the output as a model step.</summary>
    private void WriteFullTranscript(string id, string? leadMark, string typed = "")
    {
        var path = Path.Combine(_root, "brain", id, ".system_generated", "logs", "transcript_full.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, new[]
        {
            JsonSerializer.Serialize(new { step_index = 0, source = "USER_EXPLICIT", type = "USER_INPUT", content = "List the panes. " + typed }),
            JsonSerializer.Serialize(new { step_index = 1, source = "MODEL", type = "PLANNER_RESPONSE", tool_calls = new[] { new { name = "call_mcp_tool", args = new { ServerName = "sicterm_sicterm", ToolName = "ls" } } } }),
            JsonSerializer.Serialize(new { step_index = 2, source = "MODEL", type = "GENERIC", content = LsOutput(leadMark) })
        });
    }

    /// <summary>The lead pane the transcripts' ls answers name.</summary>
    private const string LeadPane = "3073b9809a3a46feaf2889b2d9767d4d";

    /// <summary>ls's answer as agy records a tool's output: its header lines, then the tool's JSON.</summary>
    private static string LsOutput(string? leadMark, string pane = LeadPane) => "Created At: 2026-12-20T10:00:00Z\r\nCompleted At: 2026-12-20T10:00:01Z\r\n"
        + JsonSerializer.Serialize(new Dictionary<string, object?> { ["pane"] = "local:" + pane, ["direct"] = true, [AgyHistoryReader.LeadMarkKey] = leadMark });

    [Fact]
    public void LeadEvidence_OnlyTheOutputOfAnActualLsCallCounts()
    {
        const string mark = "sic-abcdefghjkmn", forged = "sic-pqrstuvwxyz2";
        const string id = "8d3f2e5a-4b6c-4d7e-9f80-3c4d5e6f7081";
        var path = Path.Combine(_root, "brain", id, ".system_generated", "logs", "transcript_full.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, new[]
        {
            // SicTerm's ls first, beside a command: the outputs come in the calls' order.
            JsonSerializer.Serialize(new { step_index = 0, source = "MODEL", type = "PLANNER_RESPONSE", tool_calls = new object[]
            {
                new { name = "call_mcp_tool", args = new { ServerName = "sicterm_sicterm", ToolName = "ls" } },
                new { name = "run_command", args = new { CommandLine = "type copied.json" } }
            } }),
            JsonSerializer.Serialize(new { step_index = 1, source = "MODEL", type = "GENERIC", content = LsOutput(mark) }),
            // A command that prints a copy of ls's answer, and a step with no call before it, are no evidence.
            JsonSerializer.Serialize(new { step_index = 2, source = "MODEL", type = "GENERIC", content = LsOutput(forged) }),
            JsonSerializer.Serialize(new { step_index = 3, source = "MODEL", type = "GENERIC", content = LsOutput(forged) }),
            // Another server's tool named ls is not SicTerm's.
            JsonSerializer.Serialize(new { step_index = 4, source = "MODEL", type = "PLANNER_RESPONSE", tool_calls = new[] { new { name = "call_mcp_tool", args = new { ServerName = "files", ToolName = "ls" } } } }),
            JsonSerializer.Serialize(new { step_index = 5, source = "MODEL", type = "GENERIC", content = LsOutput(forged) }),
            // Nor is a server that merely has SicTerm in its name.
            JsonSerializer.Serialize(new { step_index = 6, source = "MODEL", type = "PLANNER_RESPONSE", tool_calls = new[] { new { name = "call_mcp_tool", args = new { ServerName = "not_sicterm_sicterm", ToolName = "ls" } } } }),
            JsonSerializer.Serialize(new { step_index = 7, source = "MODEL", type = "GENERIC", content = LsOutput(forged) })
        });
        Assert.Equal(SessionEvidence.Ours, AgyHistoryReader.LeadEvidenceOf(_agent, id, mark, LeadPane));
    }

    [Fact]
    public void LeadEvidence_TheMarkCountsOnlyFromAnLsThatNamesThisPane()
    {
        const string mark = "sic-abcdefghjkmn";
        WriteFullTranscript(First, mark);
        // The same mark, read by ls for another pane, is not this pane's.
        Assert.Equal(SessionEvidence.NotOurs, AgyHistoryReader.LeadEvidenceOf(_agent, First, mark, "9f0e1d2c3b4a49588776655443322110"));
        Assert.Equal(SessionEvidence.NotOurs, AgyHistoryReader.LeadEvidenceOf(_agent, First, mark, null));
        Assert.Equal(SessionEvidence.Ours, AgyHistoryReader.LeadEvidenceOf(_agent, First, mark, LeadPane.ToUpperInvariant()));
    }

    [Fact]
    public void LeadEvidence_TwoLeadsInOneFolder_EachConversationNamesItsOwnPane()
    {
        const string mark = "sic-abcdefghjkmn", otherMark = "sic-pqrstuvwxyz2";
        WriteFullTranscript(First, mark);
        WriteFullTranscript(Second, otherMark);
        Assert.Equal(SessionEvidence.Ours, AgyHistoryReader.LeadEvidenceOf(_agent, First, mark, LeadPane));
        Assert.Equal(SessionEvidence.NotOurs, AgyHistoryReader.LeadEvidenceOf(_agent, Second, mark, LeadPane));
        Assert.Equal(SessionEvidence.Ours, AgyHistoryReader.LeadEvidenceOf(_agent, Second, otherMark, LeadPane));
        // Before the conversation has called ls, or with no transcript, it cannot tell; a mark typed by the user is no evidence.
        const string third = "6b1f0c3e-2f4a-4d5b-9c7e-1a2b3c4d5e6f";
        WriteFullTranscript(third, null, typed: "{\"" + AgyHistoryReader.LeadMarkKey + "\":\"" + mark + "\"}");
        Assert.Equal(SessionEvidence.Unknown, AgyHistoryReader.LeadEvidenceOf(_agent, third, mark, LeadPane));
        Assert.Equal(SessionEvidence.Unknown, AgyHistoryReader.LeadEvidenceOf(_agent, "7c2e1d4f-3a5b-4c6d-8e9f-2b3c4d5e6f70", mark, LeadPane));
        Assert.Equal(SessionEvidence.Unknown, AgyHistoryReader.LeadEvidenceOf(_agent, "not-an-id", mark, LeadPane));
    }

    /// <summary>
    /// A directing lead's whole ls answer, as sic mcp hands it to agy (indented JSON, non-ASCII escaped), with the live rules
    /// carrying the longest custom orchestrator instructions Settings keeps, in a mix of scripts.
    /// </summary>
    private static string FullLsOutput(string mark)
    {
        var custom = string.Concat(Enumerable.Repeat("Prüfe jede Änderung — 変更を確認 ✓ Ελέγχος. ", 200))[..TeamSkill.MaxCustom];
        var rules = TeamSkill.Build(new TeamVoice("Chris", CustomLeadInstructions: custom));
        var answer = new JsonObject
        {
            ["pane"] = "local:" + LeadPane, ["direct"] = true, ["may_direct"] = true, ["why_not"] = null,
            ["posture"] = TeamSkill.Posture(true), [AgyHistoryReader.LeadMarkKey] = mark,
            ["children"] = new JsonArray(new JsonObject { ["pane"] = "local:9f0e1d2c3b4a49588776655443322110", ["role"] = "Builder", ["state"] = "working", ["pending_turns"] = new JsonArray() }),
            ["profiles"] = new JsonArray(new JsonObject { ["id"] = "claude-ask", ["name"] = "Claude (ask)", ["agent"] = "claude" }),
            ["rules"] = rules
        };
        return "Created At: 2026-12-20T10:00:00Z\r\nCompleted At: 2026-12-20T10:00:01Z\r\nDuration: 1s\r\n"
            + answer.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private void WriteLsSteps(string id, params string[] outputs)
    {
        var path = Path.Combine(_root, "brain", id, ".system_generated", "logs", "transcript_full.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var step = 0;
        File.WriteAllLines(path, outputs.SelectMany(output => new[]
        {
            JsonSerializer.Serialize(new { step_index = step++, source = "MODEL", type = "PLANNER_RESPONSE", tool_calls = new[] { new { name = "call_mcp_tool", args = new { ServerName = "sicterm_sicterm", ToolName = "ls" } } } }),
            JsonSerializer.Serialize(new { step_index = step++, source = "MODEL", type = "GENERIC", content = output })
        }));
    }

    [Fact]
    public void LeadEvidence_HoldsWithTheFullRulesInLs_AndATruncatedLsIsNoEvidence()
    {
        const string mark = "sic-abcdefghjkmn";
        var full = FullLsOutput(mark);
        // The protocol and all 4,000 characters of the instructions are in the answer, the non-ASCII ones escaped as sic mcp sends them.
        var carried = JsonNode.Parse(full[full.IndexOf('{')..])!["rules"]!.GetValue<string>();
        Assert.StartsWith(TeamSkill.Essentials, carried);
        Assert.EndsWith(TeamSkill.Protocol, carried);
        Assert.True(carried.Length >= TeamSkill.Text.Length + TeamSkill.MaxCustom, $"rules were {carried.Length} characters");
        Assert.Contains("\\u", full);
        // The longest custom instructions in the rules leave the mark readable.
        WriteLsSteps(First, full);
        Assert.Equal(SessionEvidence.Ours, AgyHistoryReader.LeadEvidenceOf(_agent, First, mark, LeadPane));
        // An answer cut short is not JSON, so it says nothing: alone it leaves the conversation unknown ...
        var cut = full[..(full.Length / 2)];
        WriteLsSteps(Second, cut);
        Assert.Equal(SessionEvidence.Unknown, AgyHistoryReader.LeadEvidenceOf(_agent, Second, mark, LeadPane));
        // ... and after a whole answer it leaves that answer's mark standing, even one cut short with another pane's mark.
        const string third = "6b1f0c3e-2f4a-4d5b-9c7e-1a2b3c4d5e6f";
        var forged = FullLsOutput("sic-pqrstuvwxyz2");
        WriteLsSteps(third, full, forged[..(forged.Length - 10)]);
        Assert.Equal(SessionEvidence.Ours, AgyHistoryReader.LeadEvidenceOf(_agent, third, mark, LeadPane));
    }
}
