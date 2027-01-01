using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SessionCompactionsTests : IDisposable
{
    private const string One = "01234567-89ab-4def-8123-456789abcdef", Two = "11234567-89ab-4def-8123-456789abcdef";
    private const string OpenCode1 = "ses_0123456789abABCDEFGHIJKLMN", OpenCode2 = "ses_1123456789abABCDEFGHIJKLMN";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-compactions-" + Guid.NewGuid().ToString("N"));
    private readonly CompactionTracker _tracker = new();

    public SessionCompactionsTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private AgentDefinition Agent(string tool) => new(tool, tool, tool, [], Path.Combine(_root, tool));
    private int Count(string tool, string session = One)
    {
        var reading = _tracker.Read(Agent(tool), session);
        Assert.True(reading is { Supported: true }, reading?.ToString() ?? "not read");
        return reading!.Count;
    }

    private static string Json(object record) => JsonSerializer.Serialize(record);
    private static string Written(string path, params string[] lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Concat(lines.Select(line => line + "\n")));
        return path;
    }
    private static void Add(string path, params string[] lines) => File.AppendAllText(path, string.Concat(lines.Select(line => line + "\n")));

    // ---- Claude Code ----

    private string ClaudeFile(string session = One, string project = "C--repo") => Path.Combine(Agent("claude").HistoryDirectory, "projects", project, session + ".jsonl");
    private static string Boundary(string subtype = "compact_boundary", bool side = false, string? session = One) =>
        Json(new { parentUuid = (string?)null, isSidechain = side, type = "system", subtype, content = "Conversation compacted", uuid = Guid.NewGuid(), sessionId = session });
    private static string Summary(string session = One) => Json(new { type = "user", isCompactSummary = true, isSidechain = false, message = new { role = "user", content = "This session is being continued" }, sessionId = session });
    private static string Said(string text = "Hello", string session = One) => Json(new { type = "user", isSidechain = false, message = new { role = "user", content = text }, uuid = Guid.NewGuid(), sessionId = session });

    [Fact]
    public void Claude_CountsEachBoundaryOnce_AndNotItsSummary()
    {
        var path = Written(ClaudeFile(), Said());
        Assert.Equal(0, Count("claude"));
        Add(path, Boundary(), Summary(), Said());
        Assert.Equal(1, Count("claude"));
        Add(path, Boundary(), Summary());
        Assert.Equal(2, Count("claude"));
        Assert.Equal(2, Count("claude"));
    }

    [Fact]
    public void Claude_LeavesOutMicrocompactions_SubAgents_OtherSessions_AndTalkOfThem()
    {
        Written(ClaudeFile(), Boundary("microcompact_boundary"), Boundary(side: true), Boundary(session: Two), Said("{\"type\":\"system\",\"subtype\":\"compact_boundary\"}"),
            Json(new { type = "assistant", subtype = "compact_boundary", sessionId = One }), "{\"type\":\"system\",\"subtype\":\"compact_boundary\"", "not a record \"compact_boundary\"");
        Assert.Equal(0, Count("claude"));
        Add(ClaudeFile(), Boundary());
        Assert.Equal(1, Count("claude"));
    }

    [Fact]
    public void Claude_ReadsTheFileTheCatalogNames_WhenTwoProjectsHaveTheSession()
    {
        var path = Written(ClaudeFile(), Boundary());
        Written(ClaudeFile(project: "C--other"), Boundary(), Boundary());
        Assert.Equal(new CompactionReading(1, true), _tracker.Read(Agent("claude"), One, () => path));
    }

    // ---- Codex ----

    private string CodexFile(string session = One) => Path.Combine(Agent("codex").HistoryDirectory, "sessions", "2026", "12", "20", "rollout-2026-12-20T10-00-00-" + session + ".jsonl");
    private static string Meta(string id = One) => Json(new { timestamp = "2026-12-20T10:00:00Z", type = "session_meta", payload = new { id, cwd = "C:/repo" } });
    private static string Event(string type) => Json(new { type = "event_msg", payload = new { type } });
    private static string Item(string type, string? thread = One) => Json(new { type = "event_msg", payload = new { type = "item_completed", thread_id = thread, item = new { type, id = "i1" } } });
    private static string Response(string type) => Json(new { type = "response_item", payload = new { type } });
    private static string Record(string type) => Json(new { type, payload = new { message = "" } });
    /// <summary>What Codex writes between the two records of one compaction, as its logs of December 2026 have it.</summary>
    private static readonly string[] Between = [Record("world_state"), Record("turn_context"), Event("thread_settings_applied"), Event("token_count")];
    private static readonly string[] Burst = [Record("token_usage_record"), Record("compacted"), .. Between, Item("ContextCompaction")];

    [Fact]
    public void Codex_CountsABurstOfRecordsAsOne()
    {
        var path = Written(CodexFile(), [Meta(), Response("message"), .. Burst, Response("custom_tool_call"), Record("token_usage_record")]);
        Assert.Equal(1, Count("codex"));
        Add(path, [.. Burst, Event("context_compacted"), Response("message")]);
        Assert.Equal(2, Count("codex"));
    }

    [Theory]
    [InlineData("compacted")]
    [InlineData("context_compacted")]
    [InlineData("ContextCompaction")]
    public void Codex_CountsEachFormAlone(string form)
    {
        Written(CodexFile(), Meta(), Response("message"), form == "compacted" ? Record(form) : form == "context_compacted" ? Event(form) : Item(form));
        Assert.Equal(1, Count("codex"));
    }

    [Fact]
    public void Codex_ABurstReadInPieces_IsStillOne()
    {
        var path = Written(CodexFile(), Meta(), Response("message"));
        Assert.Equal(0, Count("codex"));
        foreach (var line in Burst)
        {
            Add(path, line);
            Assert.Equal(line == Burst[0] ? 0 : 1, Count("codex"));
        }
        // What is said next ends it, and may be read by itself too.
        Add(path, Response("message"));
        Assert.Equal(1, Count("codex"));
        Add(path, Burst);
        Assert.Equal(2, Count("codex"));
    }

    [Theory]
    [InlineData("AgentMessage", 2)]
    [InlineData("CommandExecution", 2)]
    [InlineData("ContextCompaction", 1)]
    public void Codex_OnlyAMessageOrAToolEndsABurst(string item, int expected)
    {
        Written(CodexFile(), Meta(), Record("compacted"), Item(item), Event("context_compacted"));
        Assert.Equal(expected, Count("codex"));
    }

    [Theory]
    [InlineData("task_complete")]
    [InlineData("task_started")]
    [InlineData("task_complete", "task_started")]
    public void Codex_TwoTurnsWithNothingSaidBetween_AreTwoCompactions(params string[] between)
    {
        string[] first = [Meta(), Event("task_started"), .. Burst], second = [.. between.Select(Event), .. Burst, Event("task_complete")];
        // Read whole.
        Written(CodexFile(), [.. first, .. second]);
        Assert.Equal(2, Count("codex"));
        // And as it is written, line by line.
        var path = Written(CodexFile(Two), [Meta(Two), Event("task_started"), Record("compacted"), .. Between]);
        Assert.Equal(1, Count("codex", Two));
        foreach (var line in between.Select(Event))
        {
            Add(path, line);
            Assert.Equal(1, Count("codex", Two));
        }
        Add(path, Record("compacted"));
        Assert.Equal(2, Count("codex", Two));
        Add(path, Event("context_compacted"), Event("task_complete"));
        Assert.Equal(2, Count("codex", Two));
    }

    /// <summary>The files as they are, but for one that is a pipe: when it is looked at, or only once it is opened.</summary>
    private sealed class PipeAt(string pipe, bool onlyOnceOpened) : IPlainFiles
    {
        public List<string> Opened { get; } = [];
        public UnixEntryKind Look(string path) => path == pipe && !onlyOnceOpened ? UnixEntryKind.Other : File.Exists(path) ? UnixEntryKind.File : UnixEntryKind.Missing;
        public (Stream Content, UnixEntryKind Kind)? Open(string path)
        {
            Opened.Add(path);
            return path == pipe ? (Stream.Null, UnixEntryKind.Other) : (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), UnixEntryKind.File);
        }
    }

    /// <summary>In a distribution a pipe named as the session's log would have its reader wait for ever: it is never opened as a file, whether it is found or the catalog names it.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Codex_APipeInALogsPlace_IsRefused(bool onlyOnceOpened, bool named)
    {
        var path = Written(CodexFile(), [Meta(), .. Burst]);
        var files = new PipeAt(path, onlyOnceOpened);
        Assert.Null(TranscriptTail.CodexOfSession(Agent("codex").HistoryDirectory, One, named ? path : null, files));
        Assert.Equal(0, new CompactionTracker { Files = files }.Read(Agent("codex"), One, () => named ? path : null)!.Count);
        Assert.Equal(onlyOnceOpened, files.Opened.Contains(path));
        // Every file of it is opened so, and a regular one is read as ever.
        var plain = new PipeAt("", onlyOnceOpened);
        Assert.Equal(1, new CompactionTracker { Files = plain }.Read(Agent("codex"), One, () => named ? path : null)!.Count);
        Assert.Equal([path, path], plain.Opened);
    }

    [Fact]
    public void Codex_TheLookForALog_FollowsNoLink_AndHasAnEnd()
    {
        var path = Written(CodexFile(), [Meta(), .. Burst]);
        var (home, sessions) = (Agent("codex").HistoryDirectory, Path.Combine(Agent("codex").HistoryDirectory, "sessions"));
        Assert.Equal([path], TranscriptTail.RolloutsNamed(sessions, One, 4, default));
        // Three folders and the file.
        Assert.Throws<IOException>(() => TranscriptTail.RolloutsNamed(sessions, One, 3, default));
        Assert.Throws<OperationCanceledException>(() => TranscriptTail.CodexOfSession(home, One, null, stop: new CancellationToken(canceled: true)));
        Assert.Empty(TranscriptTail.RolloutsNamed(sessions, Two, 4, default));
        Assert.Null(TranscriptTail.CodexOfSession(Path.Combine(_root, "none"), One, null));
        if (!OperatingSystem.IsWindows()) return;
        var link = Path.Combine(sessions, "2027");
        Link("/J", link, Path.Combine(sessions, "2026"));
        Assert.Equal([path], TranscriptTail.RolloutsNamed(sessions, One, 4, default));
        Assert.Null(TranscriptTail.CodexOfSession(home, Two, Path.Combine(link, "12", "20", Path.GetFileName(CodexFile(Two)))));
        Directory.Delete(link);
    }

    [Fact]
    public void Codex_CountsALogLongerThanItsTail_FromItsBeginning_AndOnlyReadsWhatIsAdded()
    {
        var path = CodexFile();
        var filler = Json(new { type = "response_item", payload = new { type = "function_call_output", output = new string('x', 100_000) } });
        // One line longer than what is read at a time, too.
        var large = Json(new { type = "compacted", payload = new { message = new string('y', 900_000) } });
        Written(path, [Meta(), .. Burst, .. Enumerable.Repeat(filler, 30), large, .. Between, Item("ContextCompaction"), .. Enumerable.Repeat(filler, 30), .. Burst, filler]);
        var length = new FileInfo(path).Length;
        Assert.True(length > 6 * 1024 * 1024);
        Assert.Equal(3, Count("codex"));
        Assert.Equal(length, _tracker.BytesRead);
        Assert.Equal(3, Count("codex"));
        Assert.Equal(length, _tracker.BytesRead);
        Add(path, Burst);
        Assert.Equal(4, Count("codex"));
        Assert.Equal(new FileInfo(path).Length, _tracker.BytesRead);
    }

    [Fact]
    public void Codex_LeavesOutAnotherSessionsLog_AndAnotherThreadsRecords()
    {
        Written(CodexFile(), [Meta(Two), .. Burst]);
        Assert.Equal(0, Count("codex"));
        Written(CodexFile(Two), Meta(Two), Item("ContextCompaction", One), Item("ContextCompaction", Two), Item("AgentMessage", One), Event("context_compacted"));
        Assert.Equal(1, Count("codex", Two));
    }

    [Fact]
    public void Codex_WordsThatQuoteARecord_AreNone()
    {
        Written(CodexFile(), Meta(), Json(new { type = "response_item", payload = new { type = "message", content = "{\"type\":\"compacted\"}" } }), Json(new { type = "event_msg", payload = new { type = "agent_message", message = "compacted" } }));
        Assert.Equal(0, Count("codex"));
    }

    // ---- Antigravity ----

    private string AgyFile(string session = One) => TranscriptTail.AgyTranscript(Agent("agy").HistoryDirectory, session);
    private static string Step(int? step, string? status = "DONE", string type = "CHECKPOINT", string source = "SYSTEM") => Json(new { step_index = step, source, type, status, content = "" });

    [Fact]
    public void Agy_CountsCheckpointsThatAreDone()
    {
        var path = Written(AgyFile(), Step(1, type: "USER_INPUT", source: "USER_EXPLICIT"), Step(5, "RUNNING"), Step(6, "CANCELED"), Step(7, "ERROR"), Step(8, source: "MODEL"), Step(9, type: "PLANNER_RESPONSE"));
        Assert.Equal(0, Count("agy"));
        Add(path, Step(10), Step(20, status: null), "{\"step_index\":30,\"source\":\"SYSTEM\",\"type\":\"CHECKPOINT\"}");
        Assert.Equal(3, Count("agy"));
    }

    [Fact]
    public void Agy_AStepWrittenAgain_IsTheSameOne()
    {
        var path = Written(AgyFile(), Step(5, "RUNNING"), Step(5), Step(5));
        Assert.Equal(1, Count("agy"));
        Add(path, Step(5));
        Assert.Equal(1, Count("agy"));
        Add(path, Step(12));
        Assert.Equal(2, Count("agy"));
        // Nor is one that comes again after another, read by itself or with the rest.
        Add(path, Step(5));
        Assert.Equal(2, Count("agy"));
        Add(path, Step(12), Step(5), Step(20));
        Assert.Equal(3, Count("agy"));
        Written(AgyFile(Two), Step(5), Step(12), Step(5));
        Assert.Equal(2, Count("agy", Two));
    }

    [Fact]
    public void Agy_OnlySoManyStepsAreKnownAgain_TheLatestAmongThem()
    {
        var path = Written(AgyFile(), [.. Enumerable.Range(1, CompactionTracker.MostSteps + 1).Select(step => Step(step))]);
        Assert.Equal(CompactionTracker.MostSteps + 1, Count("agy"));
        Add(path, Step(CompactionTracker.MostSteps + 1), Step(2));
        Assert.Equal(CompactionTracker.MostSteps + 1, Count("agy"));
    }

    [Theory]
    [InlineData("/J")]
    [InlineData("/H")]
    public void Agy_ATranscriptReachedThroughALink_IsNotRead(string kind)
    {
        if (!OperatingSystem.IsWindows()) return;
        Written(AgyFile(Two), Step(5));
        Assert.Equal(1, Count("agy", Two));
        var brain = Path.Combine(Agent("agy").HistoryDirectory, "brain");
        if (kind == "/J") Link(kind, Path.Combine(brain, One), Path.Combine(brain, Two));
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AgyFile())!);
            Link(kind, AgyFile(), AgyFile(Two));
        }
        Assert.Null(_tracker.Read(Agent("agy"), One));
        if (kind == "/J") Directory.Delete(Path.Combine(brain, One));
    }

    /// <summary>Makes a junction (/J) or a second name of a file (/H): neither needs a right that a test may lack.</summary>
    private static void Link(string kind, string at, string to)
    {
        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", kind, at, to]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }

    // ---- OpenCode ----

    private void Database(string sql)
    {
        Directory.CreateDirectory(Agent("opencode").HistoryDirectory);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(Agent("opencode").HistoryDirectory, "opencode.db"), Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void OpenCode_CountsTheSessionsCompletedCompactions()
    {
        Assert.Equal(0, Count("opencode", OpenCode1));
        Database($$"""
            CREATE TABLE session_message(id TEXT PRIMARY KEY, session_id TEXT COLLATE NOCASE, type TEXT COLLATE NOCASE, seq INTEGER, data TEXT);
            INSERT INTO session_message VALUES('m1','{{OpenCode1}}','user',1,'{}');
            INSERT INTO session_message VALUES('m2','{{OpenCode1}}','compaction',2,'{"status":"completed"}');
            INSERT INTO session_message VALUES('m3','{{OpenCode1}}','compaction',3,'{"status":"running"}');
            INSERT INTO session_message VALUES('m4','{{OpenCode1}}','compaction',4,'{}');
            INSERT INTO session_message VALUES('m5','{{OpenCode1}}','assistant',5,'{"status":"completed"}');
            INSERT INTO session_message VALUES('m6','{{OpenCode1}}','COMPACTION',6,'{"status":"completed"}');
            INSERT INTO session_message VALUES('m7','{{OpenCode1.ToUpperInvariant()}}','compaction',7,'{"status":"completed"}');
            INSERT INTO session_message VALUES('m8','{{OpenCode2}}','compaction',8,'{"status":"completed"}');
            """);
        Assert.Equal(1, Count("opencode", OpenCode1));
        Database($$"""INSERT INTO session_message VALUES('m9','{{OpenCode1}}','compaction',9,'{"status":"completed"}');""");
        Assert.Equal(2, Count("opencode", OpenCode1));
    }

    [Fact]
    public void OpenCode_ARecordThatIsNoJson_LeavesTheOthersCounted()
    {
        Database($$"""
            CREATE TABLE session_message(id TEXT PRIMARY KEY, session_id TEXT, type TEXT, seq INTEGER, data TEXT);
            INSERT INTO session_message VALUES('m1','{{OpenCode1}}','compaction',1,'{"status":"compl');
            INSERT INTO session_message VALUES('m2','{{OpenCode1}}','compaction',2,'{"status":"completed"}');
            INSERT INTO session_message VALUES('m3','{{OpenCode1}}','compaction',3,'');
            INSERT INTO session_message VALUES('m4','{{OpenCode1}}','compaction',4,NULL);
            """);
        Assert.Equal(1, Count("opencode", OpenCode1));
    }

    [Fact]
    public void OpenCode_AnotherSchema_SaysNothing()
    {
        Database("CREATE VIEW session_message AS SELECT 'x' AS session_id, 'compaction' AS type, '{}' AS data");
        Assert.Equal(CompactionReading.Unsupported, _tracker.Read(Agent("opencode"), OpenCode1));
        File.Delete(Path.Combine(Agent("opencode").HistoryDirectory, "opencode.db"));
        Directory.CreateDirectory(Agent("opencode").HistoryDirectory);
        File.WriteAllText(Path.Combine(Agent("opencode").HistoryDirectory, "opencode.db"), new string('x', 5000));
        Assert.Null(_tracker.Read(Agent("opencode"), OpenCode1));
    }

    // ---- those that are not counted ----

    [Fact]
    public void Grok_AShell_AnotherHostsAgent_AndANamelessSession_AreNotCounted()
    {
        Written(ClaudeFile(), Boundary());
        Assert.Equal(new CompactionReading(0, Supported: false), _tracker.Read(Agent("grok"), One));
        Assert.Equal(CompactionReading.Unsupported, _tracker.Read(Agent("shell"), One));
        Assert.Equal(CompactionReading.Unsupported, _tracker.Read(Agent("claude") with { Host = HostTarget.Wsl("Ubuntu") }, One));
        Assert.Equal(CompactionReading.Unsupported, _tracker.Read(Agent("claude"), "..\\" + One));
        Assert.Equal(0, _tracker.Kept);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void AnAgentWithoutAHistoryHome_IsNotCounted_NorLookedForWhereSicTermRuns(string home)
    {
        // OpenCode's database would be found by its name alone.
        var here = Path.GetFullPath(OpenCodeHistoryReader.DatabaseName);
        Assert.False(File.Exists(here));
        try
        {
            Database($$"""
                CREATE TABLE session_message(id TEXT PRIMARY KEY, session_id TEXT, type TEXT, seq INTEGER, data TEXT);
                INSERT INTO session_message VALUES('m1','{{OpenCode1}}','compaction',1,'{"status":"completed"}');
                """);
            Assert.Equal(1, Count("opencode", OpenCode1));
            File.Copy(Path.Combine(Agent("opencode").HistoryDirectory, OpenCodeHistoryReader.DatabaseName), here);
            var tracker = new CompactionTracker();
            foreach (var tool in new[] { "claude", "codex", "agy", "opencode" })
                Assert.Equal(CompactionReading.Unsupported, tracker.Read(Agent(tool) with { HistoryDirectory = home }, tool == "opencode" ? OpenCode1 : One, () => throw new InvalidOperationException("The catalog was asked.")));
            Assert.Equal((0, 0L), (tracker.Kept, tracker.BytesRead));
        }
        finally { File.Delete(here); }
    }

    // ---- where a file was read to ----

    [Fact]
    public void ALineStillBeingWritten_CountsOnceItHasItsEnd()
    {
        var path = Written(ClaudeFile(), Said());
        var line = Boundary();
        File.AppendAllText(path, line[..40]);
        Assert.Equal(0, Count("claude"));
        File.AppendAllText(path, line[40..]);
        Assert.Equal(0, Count("claude"));
        File.AppendAllText(path, "\n");
        Assert.Equal(1, Count("claude"));
        Assert.Equal(1, Count("claude"));
    }

    [Fact]
    public void AFileCutShort_Replaced_OrGone_IsCountedAnew()
    {
        var path = Written(ClaudeFile(), Said(), Boundary(), Said(), Boundary(), Boundary());
        Assert.Equal(3, Count("claude"));
        var two = File.ReadLines(path).Take(2).Sum(line => line.Length + 1);
        using (var file = new FileStream(path, FileMode.Open)) file.SetLength(two);
        Assert.Equal(1, Count("claude"));
        // Another in its place, longer than what was read of it.
        Written(path, [Said("Another"), Boundary(), Boundary(), .. Enumerable.Repeat(Said(new string('z', 300)), 20)]);
        Assert.Equal(2, Count("claude"));
        File.Delete(path);
        Assert.Equal(0, Count("claude"));
        Written(path, Said("A third"), Boundary());
        Assert.Equal(1, Count("claude"));
    }

    /// <summary>A file written anew in its place, no longer than it was, has its beginning and its creation time still: its last write tells, or what stands where it was read to.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AFileWrittenAnewAtTheSameLength_IsCountedAnew(bool laterWrite, bool atItsEnd)
    {
        var (head, boundary, filler) = (Said(new string('a', 2 * CompactionTracker.HeadBytes)), Boundary(), Said(new string('b', 2 * CompactionTracker.TailBytes)));
        var other = boundary.Replace("compact_boundary", "compact_boundarx", StringComparison.Ordinal);
        string[] Lines(string line) => atItsEnd ? [head, line] : [head, line, filler];
        var path = Written(ClaudeFile(), Lines(boundary));
        Assert.Equal(1, Count("claude"));
        var before = new FileInfo(path);
        var (length, created, written) = (before.Length, before.CreationTimeUtc, before.LastWriteTimeUtc);
        Written(path, Lines(other));
        File.SetCreationTimeUtc(path, created);
        File.SetLastWriteTimeUtc(path, laterWrite ? written.AddSeconds(1) : written);
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Equal(0, Count("claude"));
        // And it is read on from there.
        Add(path, Boundary());
        Assert.Equal(1, Count("claude"));
    }

    [Fact]
    public void AFileWrittenAnewAndLonger_IsCountedAnew_WhereItsEndIsAnother()
    {
        var head = Said(new string('a', 2 * CompactionTracker.HeadBytes));
        var boundary = Boundary();
        var path = Written(ClaudeFile(), head, boundary);
        Assert.Equal(1, Count("claude"));
        Written(path, head, boundary.Replace("compact_boundary", "compact_boundarx", StringComparison.Ordinal), Said());
        Assert.Equal(0, Count("claude"));
    }

    [Fact]
    public void AFileThatCannotBeOpened_SaysNothing_AndGoesOnFromWhereItWas()
    {
        var path = Written(ClaudeFile(), Boundary());
        Assert.Equal(1, Count("claude"));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.Null(_tracker.Read(Agent("claude"), One));
        Add(path, Boundary());
        Assert.Equal(2, Count("claude"));
        Assert.Equal(new FileInfo(path).Length, _tracker.BytesRead);
    }

    [Fact]
    public void AReadNoLongerWanted_Ends()
    {
        Written(ClaudeFile(), Boundary());
        Assert.Throws<OperationCanceledException>(() => _tracker.Read(Agent("claude"), One, stop: new CancellationToken(canceled: true)));
        Assert.Equal(1, Count("claude"));
    }

    [Fact]
    public void OnlySoManyPlacesAreKept_TheOneAskedForLastAmongThem()
    {
        Written(AgyFile(), Step(5));
        for (var index = 0; index < CompactionTracker.MostKept + 20; index++)
        {
            Assert.Equal(0, Count("agy", Guid.NewGuid().ToString()));
            Assert.Equal(1, Count("agy"));
        }
        Assert.Equal(CompactionTracker.MostKept, _tracker.Kept);
        Assert.Equal(new FileInfo(AgyFile()).Length, _tracker.BytesRead);
    }

    // ---- what the header says ----

    [Fact]
    public void FromThreeOnItIsAWarning()
    {
        Assert.Equal(3, CompactionFormat.WarningThreshold);
        Assert.Equal([false, false, true, true], new[] { 1, 2, 3, 12 }.Select(CompactionFormat.IsWarning));
        Assert.Equal("Context compacted once", CompactionFormat.Tooltip(1));
        Assert.Equal("Context compacted 2 times", CompactionFormat.Tooltip(2));
        Assert.StartsWith("Context compacted 3 times\n", CompactionFormat.Tooltip(3), StringComparison.Ordinal);
        Assert.Equal("Context compacted 2 times", CompactionFormat.AccessibleName(2));
        Assert.StartsWith("Context compacted 3 times, ", CompactionFormat.AccessibleName(3), StringComparison.Ordinal);
    }
}
