using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using System.Text.Json.Nodes;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// The usage and context windows of a distribution's Codex, Grok and OpenCode: read there, checked here, kept as that host's own. What
/// cannot be read gives no reading, and nothing asked here starts a distribution.
/// </summary>
public sealed class HostUsageTests : IAsyncLifetime
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu"), Debian = HostTarget.Wsl("Debian");
    private const string One = "01234567-89ab-4def-8123-456789abcdef", Two = "11234567-89ab-4def-8123-456789abcdef";
    private const string OpenCode1 = "ses_0123456789abABCDEFGHIJKLMN";
    private const string Home = "/home/me";

    private static AgentDefinition Agent(string tool, HostTarget? host = null, string? home = null) =>
        new("w" + tool, tool, "/usr/bin/" + tool, [], home ?? Home + (tool == "opencode" ? "/.local/share/opencode" : "/." + tool), true, Tool: tool, Host: host ?? Ubuntu);
    private static HistoryAgent Named(string tool) => new("w" + tool, tool, tool, Agent(tool).HistoryDirectory);

    private readonly string _data = Path.Combine(Path.GetTempPath(), "sic-host-usage-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTime _time = new();
    private FarHost _far = null!;
    private HostReadings _readings = null!;
    private HostUsage _usage = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_data);
        _far = await FarHost.StartAsync(Ubuntu);
        _readings = new(_data, _time);
        _usage = new(_far, _readings, _time);
    }

    public async Task DisposeAsync()
    {
        await _far.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_data, true); } catch (IOException) { }
    }

    // ---- made-up files ----

    private static string Meta(string id) => JsonSerializer.Serialize(new { timestamp = "2026-12-20T10:00:00Z", type = "session_meta", payload = new { id, cwd = "/home/me/repo" } });
    private static string Turn(string model, string? effort = null) => JsonSerializer.Serialize(new { type = "turn_context", payload = new { model, effort } });
    private static string Tokens(long total, DateTimeOffset at, double? used = null) => JsonSerializer.Serialize(new
    {
        timestamp = at.ToString("o"), type = "event_msg",
        payload = new
        {
            type = "token_count", info = new { last_token_usage = new { total_tokens = total }, model_context_window = 212_000 },
            rate_limits = used is null ? null : new { limit_id = "codex", primary = new { used_percent = used, window_minutes = 300, resets_at = at.AddHours(2).ToUnixTimeSeconds() }, secondary = new { used_percent = 5.0, window_minutes = 10080, resets_at = at.AddDays(3).ToUnixTimeSeconds() } }
        }
    });

    /// <summary>A log in the folder of <paramref name="day"/>, by its path on the host.</summary>
    private static string Log(string session, DateTime? day = null) =>
        Agent("codex").HistoryDirectory + "/sessions/" + (day ?? DateTime.Now).ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture) + "/rollout-2026-12-20T10-00-00-" + session + ".jsonl";
    private void Rollout(string path, params string[] lines) => _far.Write(path, string.Join('\n', lines) + "\n");
    private static string Key(string path, HostTarget? host = null) => HostPath.KeyOf(host ?? Ubuntu, path);
    private void Login(string account) => _far.Write(Home + "/.codex/auth.json", JsonSerializer.Serialize(new { tokens = new { access_token = "not-a-real-token", account_id = account } }));

    private void Database(string path, string sql, params (string Name, object Value)[] values)
    {
        var file = _far.File(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var connection = new SqliteConnection("Data Source=" + file + ";Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private void OpenCodeDatabase(string provider = "openai", string? variant = null, string catalog = """{"body":"{\"openai\":{\"models\":{\"gpt-x\":{\"limit\":{\"context\":100000}}}}}"}""") =>
        Database(Agent("opencode").HistoryDirectory + "/opencode.db", """
            CREATE TABLE session_v2(id TEXT PRIMARY KEY, parent_id TEXT, directory TEXT, title TEXT, model TEXT, time_created INTEGER, time_updated INTEGER);
            CREATE TABLE session_message(id TEXT PRIMARY KEY, session_id TEXT, type TEXT, seq INTEGER, time_created INTEGER, time_updated INTEGER, data TEXT);
            CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT, time_created INTEGER, time_updated INTEGER);
            INSERT INTO session_v2 VALUES($id, NULL, '/home/me/repo', 'A session', json_object('id','gpt-x','providerID',$provider,'variant',$variant), 1, 2);
            INSERT INTO session_message VALUES('m1',$id,'assistant',1,1,1,'{"tokens":{"input":20000,"output":4000,"reasoning":1000,"cache":{"read":0,"write":0}}}');
            INSERT INTO kv VALUES('models-dev:catalog', $catalog, 1, 7);
            """, ("$id", OpenCode1), ("$provider", provider), ("$variant", variant ?? (object)DBNull.Value), ("$catalog", catalog));

    // ---- each agent's context window ----

    [Fact]
    public async Task Codex_ShowsTheContextOfTheLogTheCatalogNames_OnThisPcsClock()
    {
        var log = Log(One, new DateTime(2026, 1, 2));
        Rollout(log, Meta(One), Turn("gpt-x"), Tokens(112_000, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5)));
        var answer = await _usage.ContextAsync(Agent("codex"), One, Key(log));
        // And when it was written there, five minutes before it was asked for, never later than it was.
        Assert.InRange(_time.GetUtcNow() - answer!.Reading!.UsedAt!.Value, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(6));
        Assert.Equal(new ContextReading(One, 50, 212_000, 112_000, "gpt-x", _time.GetUtcNow()), answer.Reading with { UsedAt = null });
        // One dated ahead of its host says nothing of when.
        Rollout(log, Meta(One), Turn("gpt-x"), Tokens(113_000, DateTimeOffset.UtcNow.AddHours(1)));
        var ahead = (await _usage.ContextAsync(Agent("codex"), One, Key(log)))!.Reading!;
        Assert.Equal((113_000L, null), (ahead.UsedTokens, ahead.UsedAt));
        Assert.Null(answer.Provider);
    }

    [Fact]
    public async Task Codex_ANewSessionsLog_IsFoundAmongTheNewest_AndAnothersIsNeverTaken()
    {
        Rollout(Log(One), Meta(One), Turn("gpt-x"), Tokens(30_000, DateTimeOffset.UtcNow));
        Assert.Equal(30_000, (await _usage.ContextAsync(Agent("codex"), One, null))!.Reading!.UsedTokens);
        // One named for a session it is not of, and a source that is another session's.
        Rollout(Log(Two), Meta(One), Turn("gpt-x"), Tokens(30_000, DateTimeOffset.UtcNow));
        Assert.Null((await _usage.ContextAsync(Agent("codex"), Two, Key(Log(One))))!.Reading);
    }

    [Theory]
    [InlineData("/home/me/secret.jsonl")]
    [InlineData("/home/me/.codex/auth.json")]
    [InlineData("/home/me/.codex/sessions/../secret.jsonl")]
    public async Task ASourceOutsideTheAgentsLogs_IsNotRead(string source)
    {
        _far.Write("/home/me/secret.jsonl", Meta(One) + "\n" + Turn("gpt-x") + "\n");
        var answer = await UsageRequests.AnswerAsync(new(UsageRequest.Context, Named("codex"), One, [source]), _far.Machine, new HostFiles(_far.Root), NoCommand, default);
        Assert.Equal((null, null), (answer.Context, answer.Problem));
    }

    [Fact]
    public async Task OpenCode_ShowsItsContextAndProvider()
    {
        OpenCodeDatabase();
        var answer = await _usage.ContextAsync(Agent("opencode"), OpenCode1, null);
        Assert.Equal((25d, 100_000L, 25_000L, "gpt-x"), (answer!.Reading!.UsedPercent, answer.Reading.WindowTokens, answer.Reading.UsedTokens, answer.Reading.Model));
        Assert.Equal(ChatGptPlan.OpenCodeProvider, answer.Provider);
    }

    [Fact]
    public async Task CompactionsAreCountedWhereTheFilesAre()
    {
        var log = Log(One, new DateTime(2026, 1, 2));
        const string Compacted = """{"type":"compacted","payload":{"message":""}}""", Said = """{"type":"response_item","payload":{"type":"message"}}""";
        Rollout(log, Meta(One), Turn("gpt-x"), Compacted, Said, Compacted, Said);
        Assert.Equal(2, (await _usage.ContextAsync(Agent("codex"), One, Key(log)))!.Compactions);
        OpenCodeDatabase();
        Assert.Equal(0, (await _usage.ContextAsync(Agent("opencode"), OpenCode1, null))!.Compactions);
        Database(Agent("opencode").HistoryDirectory + "/opencode.db", """INSERT INTO session_message VALUES('m2',$id,'compaction',2,1,1,'{"status":"completed"}')""", ("$id", OpenCode1));
        Assert.Equal(1, (await _usage.ContextAsync(Agent("opencode"), OpenCode1, null))!.Compactions);
        // Grok writes none down.
        Assert.Null((await UsageRequests.AnswerAsync(new(UsageRequest.Context, Named("grok"), One), _far.Machine, new HostFiles(_far.Root), NoCommand, default)).Compactions);
    }

    [Fact]
    public async Task OpenCode_ARecordThatIsNoJson_LeavesTheContextAndTheCount()
    {
        OpenCodeDatabase();
        Database(Agent("opencode").HistoryDirectory + "/opencode.db", """
            INSERT INTO session_message VALUES('m0',$id,'compaction',0,1,1,'{"status":"completed"}');
            INSERT INTO session_message VALUES('m2',$id,'compaction',2,1,1,'{"status":"compl');
            INSERT INTO session_message VALUES('m3',$id,'assistant',3,1,1,'{"tokens":{"inp');
            """, ("$id", OpenCode1));
        var answer = await _usage.ContextAsync(Agent("opencode"), OpenCode1, null);
        Assert.Equal((25_000L, 25d, 1), (answer!.Reading!.UsedTokens, answer.Reading.UsedPercent, answer.Compactions));
    }

    [Fact]
    public void OnlyAgentsThatWriteTheirCompactionsDown_AreAskedForThemAlone()
    {
        string[] tools = ["agy", "claude", "codex", "grok", "opencode", "shell"];
        Assert.Equal(["codex", "opencode"], tools.Where(HostUsage.CountsCompactions));
        // Grok's context is still asked for.
        Assert.Equal(["codex", "grok", "opencode"], tools.Where(HostUsage.ReadsContext));
    }

    [Fact]
    public async Task AHelperThatSaysNothingOfCompactions_OrNoCount_LeavesThemUnknown()
    {
        var now = DateTimeOffset.UtcNow;
        async Task<int?> Of(int? said) => (await Told(_ => new(now, Compactions: said)).ContextAsync(Agent("codex"), One, null))!.Compactions;
        Assert.Equal((null, null, 0, 4), (await Of(null), await Of(-1), await Of(0), await Of(4)));
    }

    [Fact]
    public async Task AProviderWhosePlanIsNotShown_IsNotNamed()
    {
        OpenCodeDatabase(provider: "someones-own-server");
        var answer = await UsageRequests.AnswerAsync(new(UsageRequest.Context, Named("opencode"), OpenCode1), _far.Machine, new HostFiles(_far.Root), NoCommand, default);
        Assert.NotNull(answer.Context);
        Assert.Null(answer.Provider);
    }

    [Fact]
    public async Task Grok_ShowsItsModelEffortAndWindow_AsItsOwnStoreHasThem()
    {
        using var fixture = GrokSessionFixture.Create(_far.File(Agent("grok").HistoryDirectory), One, [new("Hidden request", "Hidden reply", Model: "grok-4.7", Effort: "high")], context: (64_000, 256_000));
        var answer = await _usage.ContextAsync(Agent("grok"), One, null);
        // Grok does not say when it counted the tokens, and nor does the reading.
        Assert.Equal(new ContextReading(One, 25, 256_000, 64_000, "grok-4.7", _time.GetUtcNow(), Effort: "high"), answer!.Reading);
        Assert.Null(answer.Provider);
        // The numbers alone are sent, nothing of the conversation; a session Grok has not is no reading, and no failure.
        var sent = BridgeLines.LineOf(await UsageRequests.AnswerAsync(new(UsageRequest.Context, Named("grok"), One), _far.Machine, new HostFiles(_far.Root), NoCommand, default));
        Assert.DoesNotContain("Hidden", sent);
        var none = await UsageRequests.AnswerAsync(new(UsageRequest.Context, Named("grok"), Two), _far.Machine, new HostFiles(_far.Root), NoCommand, default);
        Assert.Equal((null, null), (none.Context, none.Problem));
    }

    /// <summary>The same files read on this PC and in a distribution are named the same.</summary>
    [Fact]
    public async Task TheLabel_IsTheSameHereAndThere()
    {
        async Task Same(string tool, string session, string expected, ContextReading? here)
        {
            Assert.Equal(expected, ContextWindow.Label(here!));
            Assert.Equal(expected, ContextWindow.Label((await _usage.ContextAsync(Agent(tool), session, null))!.Reading!));
        }
        string Local(string tool) => _far.File(Agent(tool).HistoryDirectory);
        Rollout(Log(One), Meta(One), Turn("gpt-6.3-astra", "xhigh"));
        await Same("codex", One, "gpt-6.3-astra (Extra high)", CodexContext.ReadSession(One, Local("codex"), [], DateTimeOffset.UtcNow));
        OpenCodeDatabase(variant: "high");
        await Same("opencode", OpenCode1, "gpt-x (High)", OpenCodeContext.Read(Agent("opencode") with { Host = null, HistoryDirectory = Local("opencode") }, OpenCode1, DateTimeOffset.UtcNow));
        using var fixture = GrokSessionFixture.Create(Local("grok"), Two, [new("One", "Two", Model: "grok-4.7", Effort: "low")]);
        await Same("grok", Two, "grok-4.7 (Low)", GrokContext.Read(Two, Local("grok"), DateTimeOffset.UtcNow));
    }

    // ---- malformed and oversized files ----

    [Fact]
    public async Task FilesThatAreNotWhatTheyShouldBe_GiveNoReading()
    {
        _far.Write(Log(One), "{not json\n\0\0\n");
        _far.Write(Agent("opencode").HistoryDirectory + "/opencode.db", "not a database, however long it goes on");
        Assert.Null((await _usage.ContextAsync(Agent("codex"), One, Key(Log(One))))!.Reading);
        Assert.Null((await _usage.ContextAsync(Agent("opencode"), OpenCode1, null))?.Reading);
        _far.Write(Agent("opencode").HistoryDirectory + "/opencode.db", "");
        Assert.Null((await _usage.ContextAsync(Agent("opencode"), OpenCode1, null))?.Reading);
        Assert.Equal(new HostPlan(true), await _usage.CodexPlanAsync(Agent("codex"), [Key(Log(One))]));
        // Nor do files that are not there.
        Assert.Null((await _usage.ContextAsync(Agent("codex"), Two, null))!.Reading);
        Assert.Null(Kept("codex", ChatGptPlan.ReadingFile));
    }

    /// <summary>What is kept of one agent there, from its own file.</summary>
    private LimitReading? Kept(string tool, string file, HostTarget? host = null, string? home = null) => new HostReadings(_data).ReadKept(HostPlanSource.Of(Agent(tool, host, home))!, file);

    [Fact]
    public async Task AFolderWhereAFileShouldBe_GivesNoReading()
    {
        Directory.CreateDirectory(_far.File(Log(One)));
        Directory.CreateDirectory(_far.File(Agent("opencode").HistoryDirectory + "/opencode.db"));
        Assert.Null((await _usage.ContextAsync(Agent("codex"), One, Key(Log(One))))!.Reading);
        Assert.Null((await _usage.ContextAsync(Agent("opencode"), OpenCode1, null))!.Reading);
    }

    [Fact]
    public async Task ATokenCountWithoutItsNumbers_IsNotZero()
    {
        Rollout(Log(One), Meta(One), Turn("gpt-x"), """{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{}}}}""");
        var reading = (await _usage.ContextAsync(Agent("codex"), One, null))!.Reading!;
        Assert.Equal((null, null, "gpt-x"), (reading.UsedPercent, reading.UsedTokens, reading.Model));
    }

    /// <summary>A first record longer than any names no session, and settings longer than any set nothing; a long log is read from its end.</summary>
    [Fact]
    public async Task AnOversizedFile_IsReadNoFurtherThanAReadingNeeds()
    {
        Rollout(Log(One), Meta(One), Turn("gpt-x"), new string('x', 3 * 1024 * 1024), Tokens(112_000, DateTimeOffset.UtcNow));
        Assert.Equal((50d, "gpt-x"), (await _usage.ContextAsync(Agent("codex"), One, null))!.Reading is { } read ? (read.UsedPercent!.Value, read.Model) : default);
        Rollout(Log(Two), new string(' ', 2 * 1024 * 1024) + Meta(Two), Turn("gpt-x"));
        Assert.Null((await _usage.ContextAsync(Agent("codex"), Two, null))!.Reading);
    }

    [Fact]
    public void ADatabasesValue_IsReadUpToALimit()
    {
        var path = Path.Combine(_data, "long.db");
        using (var made = new SqliteConnection("Data Source=" + path + ";Pooling=False")) { made.Open(); }
        using var connection = AgentFiles.OpenDatabase(path)!;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT length(zeroblob($size))";
        var size = command.Parameters.AddWithValue("$size", AgentFiles.MostValue + 1L);
        Assert.Throws<SqliteException>(() => command.ExecuteScalar());
        size.Value = 1000L;
        Assert.Equal(1000L, command.ExecuteScalar());
        Assert.Null(AgentFiles.OpenDatabase(path + ".none"));
    }

    private sealed class Files(UnixEntryKind looked, UnixEntryKind opened, byte[] content) : IPlainFiles
    {
        public int Opens;
        public UnixEntryKind Look(string path) => looked;
        public (Stream, UnixEntryKind)? Open(string path) { Opens++; return (new MemoryStream(content), opened); }
    }

    [Fact]
    public void AFilesEnd_IsReadOfARegularFileAlone()
    {
        var bytes = "one\ntwo\nthree\n"u8.ToArray();
        using var file = PlainFile.Open(new Files(UnixEntryKind.File, UnixEntryKind.File, bytes), "/x")!;
        Assert.Equal(("three\n", true), AgentFiles.Tail(file, 8));
        Assert.Equal(("one\ntwo\nthree\n", false), AgentFiles.Tail(file, 100));
        Assert.Equal("one", Encoding.UTF8.GetString(AgentFiles.Start(file, 3)));
        var pipe = new Files(UnixEntryKind.Other, UnixEntryKind.Other, bytes);
        Assert.Null(PlainFile.Open(pipe, "/x"));
        Assert.Equal(0, pipe.Opens);
        Assert.Null(PlainFile.Open(new Files(UnixEntryKind.File, UnixEntryKind.Other, bytes), "/x"));
    }

    // ---- plans ----

    [Fact]
    public async Task CodexsPlan_IsTheNewestLogs_KeptAsTheHostsOwn_ByThisPcsClock()
    {
        Login("made-up-account");
        // The PC's clock is far from the host's, which is this machine's here: five minutes ago there is five minutes ago here.
        var at = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5);
        Rollout(Log(One), Meta(One), Tokens(20_000, at, used: 40));
        ChatGptPlan.Write(_data, new(new(7, _time.GetUtcNow().AddHours(1), UsageLimits.FiveHours), null, _time.GetUtcNow()));
        var plan = await _usage.CodexPlanAsync(Agent("codex"), [null, Key(Log(One)), Key(Log(One), Debian), @"C:\Users\me\.codex\sessions\x.jsonl"]);
        Assert.True(plan.Answered);
        Assert.Equal((40d, 5d), (plan.Reading!.Short!.UsedPercent, plan.Reading.Long!.UsedPercent));
        Assert.InRange(_time.GetUtcNow() - plan.Reading.ReadAt, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(6));
        Assert.Equal(CodexAccount.Key("made-up-account"), plan.Reading.Account);
        // Kept as Ubuntu's: Debian has none, and this PC's own stays as it was.
        Assert.Equal(40, Kept("codex", ChatGptPlan.ReadingFile)!.Short!.UsedPercent);
        Assert.Null(Kept("codex", ChatGptPlan.ReadingFile, Debian));
        Assert.Equal(7, ChatGptPlan.Read(_data)!.Short!.UsedPercent);
        Assert.Null(CodexAccount.ReadKept(_data));
    }

    [Fact]
    public async Task WhatCodexsPlanSends_NamesNoAccountAndNoToken()
    {
        Login("made-up-account");
        Rollout(Log(One), Meta(One), Tokens(20_000, DateTimeOffset.UtcNow, used: 40));
        var sent = BridgeLines.LineOf(await UsageRequests.AnswerAsync(new(UsageRequest.Plan, Named("codex")), _far.Machine, new HostFiles(_far.Root), NoCommand, default));
        Assert.Contains(CodexAccount.Key("made-up-account"), sent);
        Assert.DoesNotContain("made-up-account", sent);
        Assert.DoesNotContain("not-a-real-token", sent);
        Assert.DoesNotContain("/home/me", sent);
    }

    [Fact]
    public async Task AnotherLoginThere_SetsTheEarlierAccountsReadingAside()
    {
        Login("first");
        Rollout(Log(One), Meta(One), Tokens(20_000, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1), used: 100));
        Assert.Equal(100, (await _usage.CodexPlanAsync(Agent("codex"), [])).Reading!.Short!.UsedPercent);
        _time.Advance(TimeSpan.FromMinutes(1));
        Login("second");
        // The log is still the first account's; answered, and nothing counts.
        Assert.Equal(new HostPlan(true), await _usage.CodexPlanAsync(Agent("codex"), []));
        Assert.Null(Kept("codex", ChatGptPlan.ReadingFile));
        // A login that cannot be read says nothing of whose it is.
        File.Delete(_far.File(Home + "/.codex/auth.json"));
        Assert.Null((await _usage.CodexPlanAsync(Agent("codex"), [])).Reading);
        _time.Advance(TimeSpan.FromMinutes(1));
        Login("second");
        Rollout(Log(Two), Meta(Two), Tokens(20_000, DateTimeOffset.UtcNow, used: 3));
        Assert.Equal((3d, CodexAccount.Key("second")), (await _usage.CodexPlanAsync(Agent("codex"), [])).Reading is { } now ? (now.Short!.UsedPercent, now.Account) : default);
    }

    private static Task<(string?, string?)> NoCommand(IReadOnlyDictionary<string, string> variables, string executable, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No command is run for this.");

    private static string GrokReport(string period = "weekly") =>
        JsonSerializer.Serialize(new { status = "ok", plan = "Premium", period, usedPercent = 12.5, resetsAt = DateTimeOffset.UtcNow.AddDays(3).ToString("yyyy-MM-ddTHH:mm:ssZ"), payAsYouGo = new { mode = "disabled" }, partialFailure = (object?)null });

    /// <summary>A host that answers usage requests with the helper's own code and a made-up agent, or with whatever a test gives.</summary>
    private sealed class Answering(HostTarget host, Func<UsageRequest, Task<UsageAnswer>> answer) : IHostStreams
    {
        public HostStream? TryOpen(HostTarget asked, string kind)
        {
            if (asked != host || kind != BridgeKind.UsageRead) return null;
            var (up, down) = (Bridges.Wire(), Bridges.Wire());
            _ = Task.Run(async () =>
            {
                using var reader = new TeamLineReader(up.Read);
                await BridgeLines.WriteAsync(down.Write, await answer((await BridgeLines.ReadAsync<UsageRequest>(reader, default))!), default);
                down.Write.Dispose();
            });
            return new(new DuplexStream(down.Read, up.Write), up.Write.Dispose, () => { }, () => true);
        }
    }

    private HostUsage Told(Func<UsageRequest, UsageAnswer> answer, HostTarget? host = null) => new(new Answering(host ?? Ubuntu, request => Task.FromResult(answer(request))), _readings, _time);

    private HostUsage Running(FakeLinux machine, RunUsageCommand run) => new(new Answering(Ubuntu, request => UsageRequests.AnswerAsync(request, machine, new HostFiles(_far.Root), run, default)), _readings, _time);

    [Theory]
    [InlineData("weekly", 7)]
    [InlineData("monthly", 0)]
    public async Task GroksPlan_IsItsOwnReport_WithItsOwnHome(string period, int days)
    {
        List<string> ran = [];
        var usage = Running(new FakeLinux().With("/usr/bin/grok"), (variables, executable, arguments, _, _) =>
        {
            ran.AddRange(UsageCommand.Words("mark", variables, executable, arguments));
            return Task.FromResult<(string?, string?)>((GrokReport(period), null));
        });
        var plan = await usage.GrokPlanAsync(Agent("grok"), "/mnt");
        Assert.Equal((12.5, TimeSpan.FromDays(days)), (plan.Reading!.Long!.UsedPercent, plan.Reading.Long.Length));
        Assert.Equal(plan.Reading, Kept("grok", GrokUsage.ReadingFile));
        Assert.Null(GrokUsage.Read(_data, DateTimeOffset.UtcNow));
        Assert.Equal(["mark", "/usr/bin/env", "GROK_HOME=/home/me/.grok"], ran.Where(word => !GrokLaunch.Always.Keys.Any(name => word.StartsWith(name + "=", StringComparison.Ordinal))).Take(3));
        Assert.Equal(["/usr/bin/grok", "usage", "--json"], ran[^3..]);
    }

    [Fact]
    public async Task AUsageCommandThatFails_ChangesNothing()
    {
        var output = GrokReport();
        var usage = Running(new FakeLinux().With("/usr/bin/grok"), (_, _, _, _, _) => Task.FromResult<(string?, string?)>(output is null ? (null, "did not answer in 30 seconds.") : (output, null)));
        var first = (await usage.GrokPlanAsync(Agent("grok"), "/mnt")).Reading;
        foreach (var bad in new[] { null, "", "{}", "Try /usage", """{"status":"ok"}""" })
        {
            _time.Advance(usage.CommandRest);
            output = bad;
            var plan = await usage.GrokPlanAsync(Agent("grok"), "/mnt");
            Assert.Equal((false, null), (plan.Answered, plan.Reading));
            Assert.NotNull(plan.Problem);
        }
        Assert.Equal(first, Kept("grok", GrokUsage.ReadingFile));
    }

    [Fact]
    public async Task OnlyALinuxAgentsOwnProgram_IsRun_AndOnlyForWhatItIsAskedOf()
    {
        var machine = new FakeLinux().With("/mnt/c/tools/grok").With("/usr/bin/grok", canRun: false).With("/usr/bin/windows", windows: true).With("/usr/bin/codex");
        Task<UsageAnswer> Ask(UsageRequest request) => UsageRequests.AnswerAsync(request, machine, new HostFiles(_far.Root), NoCommand, default);
        foreach (var program in new[] { "/mnt/c/tools/grok", "/usr/bin/grok", "/usr/bin/windows", "/usr/bin/none", "grok", "/usr/bin/../bin/codex", null })
            Assert.NotNull((await Ask(new(UsageRequest.Plan, Named("grok"), Executable: program, Drives: "/mnt"))).Problem);
        Assert.NotNull((await Ask(new(UsageRequest.Plan, Named("opencode"), Executable: "/usr/bin/codex"))).Problem);
        Assert.NotNull((await Ask(new("run", Named("codex"), Executable: "/usr/bin/codex"))).Problem);
        Assert.NotNull((await Ask(new(UsageRequest.Context, Named("claude"), One))).Problem);
        Assert.NotNull((await Ask(new(UsageRequest.Context, Named("codex") with { Home = "/home/me/../you" }, One))).Problem);
        Assert.NotNull((await Ask(new(UsageRequest.Plan, Named("codex"), Sources: [.. Enumerable.Repeat("/x.jsonl", UsageRequests.MostSources + 1)]))).Problem);
    }

    [Fact]
    public void ACommandsOutput_IsWhatIsBetweenTheMarks_WhenItEndedWell()
    {
        static string? Between(string text) => UsageCommand.Between(Encoding.UTF8.GetBytes(text), "abc");
        Assert.Equal("{}", Between("Welcome!\n\nabc\n{}\n\nabc\nBye\n"));
        Assert.Equal("{}", Between("\nabc\n{}\nabc\n"));
        Assert.Equal("", Between("\nabc\n\nabc\n"));
        Assert.Null(Between("\nabc\n{}\n"));
        Assert.Null(Between("{}"));
        Assert.Null(Between("\nabc\n" + new string('x', UsageCommand.MostOutput + 1) + "\nabc\n"));
    }

    // ---- what a host may say ----

    [Fact]
    public async Task AnAnswerThatIsNotWhole_OrIsOfAnother_GivesNoReading()
    {
        var now = DateTimeOffset.UtcNow;
        async Task<ContextReading?> Context(string? context) => (await Told(_ => new(now, Context: context)).ContextAsync(Agent("codex"), One, null))?.Reading;
        Assert.NotNull(await Context(ContextWindow.Serialize(new(One, 40, 200_000, 80_000, "m", now))));
        foreach (var bad in new ContextReading[] { new(Two, 40, null, null, "m", now), new(One, 140, null, null, "m", now), new(One, -1, null, null, "m", now), new(One, 4, 0, null, "m", now), new(One, null, null, 5, null, now), new(One, 4, null, null, new string('m', 201), now), new(One, 4, null, null, "m", now, Effort: new string('e', 41)) })
            Assert.Null(await Context(ContextWindow.Serialize(bad)));
        Assert.Null(await Context("{"));
        Assert.Null(await Told(_ => new(now, "Could not be read.", ContextWindow.Serialize(new(One, 40, null, null, "m", now)))).ContextAsync(Agent("codex"), One, null));
        Assert.Null((await Told(_ => new(now, Provider: "elsewhere")).ContextAsync(Agent("opencode"), OpenCode1, null))!.Provider);

        foreach (var bad in new[] { "{", "{}", """{"ReadAt":"2026-12-20T10:00:00Z","Short":{"ResetsAt":"2026-12-20T12:00:00Z","Length":"05:00:00"}}""", UsageLimits.Serialize(new(new(1, now, TimeSpan.Zero), null, now)) })
            Assert.False((await Told(_ => new(now, Limits: bad)).CodexPlanAsync(Agent("codex"), [])).Answered);
        Assert.Null(Kept("codex", ChatGptPlan.ReadingFile));
    }

    /// <summary>What a distribution says goes to the log and the window as one line without control characters, whatever it sent.</summary>
    [Fact]
    public async Task WhatADistributionSays_IsOneLine()
    {
        const string forged = "gone\r\n2026-12-22 10:00:00.000 +00:00 [1] exit 0\x1b[2K", line = "gone 2026-12-22 10:00:00.000 +00:00 [1] exit 0[2K";
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(line, (await Told(_ => new(now, forged)).CodexPlanAsync(Agent("codex"), [])).Problem);
        Assert.Equal(HostText.LogLength, (await Told(_ => new(now, new string('x', 5000))).GrokPlanAsync(Agent("grok"), "/mnt")).Problem!.Length);
        Assert.Equal(line, (await Told(_ => new(now, Context: ContextWindow.Serialize(new(One, 40, 100, 40, forged, now)))).ContextAsync(Agent("codex"), One, null))!.Reading!.Model);
        Assert.Equal("high est", (await Told(_ => new(now, Context: ContextWindow.Serialize(new(One, 40, 100, 40, "m", now, Effort: "high\r\nest\x1b")))).ContextAsync(Agent("codex"), One, null))!.Reading!.Effort);
        var window = new LimitWindow(7, now.AddHours(2), UsageLimits.FiveHours);
        var pools = (await Told(_ => new(now, Limits: UsageLimits.Serialize(new(window, null, now, [new("a", forged, window, null, forged), new("b", null!, window, null)]))))
            .GrokPlanAsync(Agent("grok"), "/mnt")).Reading!.Pools!;
        Assert.Equal([(line, line), ("b", null)], pools.Select(pool => (pool.DisplayName, pool.Models)));
    }

    // ---- two logins, two homes ----

    private static UsageAnswer Plan(double used, DateTimeOffset at, DateTimeOffset now, string? account = null) =>
        new(now, Limits: UsageLimits.Serialize(new(new(used, now.AddHours(2), UsageLimits.FiveHours), null, at)), Account: account is null ? null : CodexAccount.Key(account));

    [Fact]
    public async Task ALogWithNoLoginBesideIt_IsNotTheAccountsKnownBefore()
    {
        var now = DateTimeOffset.UtcNow;
        await Told(_ => Plan(40, now.AddMinutes(-1), now, "first")).CodexPlanAsync(Agent("codex"), []);
        _time.Advance(TimeSpan.FromMinutes(1));
        // Nor is what is kept of that account shown while no login says it is still the one.
        Assert.Equal(new HostPlan(true), await Told(_ => Plan(80, now, now)).CodexPlanAsync(Agent("codex"), []));
        Assert.Equal(40, Kept("codex", ChatGptPlan.ReadingFile)!.Short!.UsedPercent);
        Assert.Equal(40, (await Told(_ => new(now, Account: CodexAccount.Key("first"))).CodexPlanAsync(Agent("codex"), [])).Reading!.Short!.UsedPercent);
    }

    /// <summary>What was kept of Codex before SicTerm closed is shown once the host has named the login it is of, and never of a login since left.</summary>
    [Theory]
    [InlineData("first", 40d)]
    [InlineData("second", null)]
    [InlineData(null, null)]
    public async Task AfterARestart_CodexsKeptReading_WaitsForItsLogin(string? login, double? shown)
    {
        var now = DateTimeOffset.UtcNow;
        var codex = HostPlanSource.Of(Agent("codex"))!;
        await Told(_ => Plan(40, now.AddMinutes(-1), now, "first")).CodexPlanAsync(Agent("codex"), []);
        _time.Advance(TimeSpan.FromHours(1));
        var after = new HostReadings(_data, _time);
        Assert.Null(after.ReadLimits(codex, ChatGptPlan.ReadingFile));
        // The bridge is not there, then the read fails: nothing to show, and what is kept is kept.
        var live = false;
        UsageAnswer answer = new(now, "Could not be read.");
        var answering = new Answering(Ubuntu, _ => Task.FromResult(answer));
        var usage = new HostUsage(new Switched(() => live ? answering : null), after, _time);
        Assert.Null((await usage.CodexPlanAsync(Agent("codex"), [])).After("codex", null));
        live = true;
        Assert.Null((await usage.CodexPlanAsync(Agent("codex"), [])).After("codex", null));
        Assert.Equal(40, Kept("codex", ChatGptPlan.ReadingFile)!.Short!.UsedPercent);
        // The logs hold the earlier login's record still, or none.
        foreach (var limits in new[] { null, Plan(40, now.AddMinutes(-1), now).Limits })
        {
            answer = new(now.AddHours(1), Limits: limits, Account: login is null ? null : CodexAccount.Key(login));
            Assert.Equal(shown, (await usage.CodexPlanAsync(Agent("codex"), [])).After("codex", null)?.Short!.UsedPercent);
        }
    }

    /// <summary>A Codex there that stopped at its limit is let go by a new window of the account it ran on alone, not of one it was logged in to since.</summary>
    [Fact]
    public async Task ANewWindow_SpeaksForAStop_OnlyOnTheSameLogin()
    {
        var codex = HostPlanSource.Of(Agent("codex"))!;
        async Task<LimitReading?> Told(string? login)
        {
            var now = _time.GetUtcNow();
            return (await this.Told(_ => Plan(4, now, now, login)).CodexPlanAsync(Agent("codex"), [])).Reading;
        }
        // With no login ever named, no change can be seen.
        var unnamed = await Told(null);
        Assert.Equal(4, _readings.ForStop(codex, unnamed, _time.GetUtcNow())!.Short!.UsedPercent);
        await Told("first");
        _time.Advance(TimeSpan.FromMinutes(1));
        var stopped = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(1));
        var same = await Told("first");
        Assert.Equal(4, _readings.ForStop(codex, same, stopped)!.Short!.UsedPercent);
        Assert.Null(_readings.ForStop(codex, null, stopped));
        Assert.Null(_readings.ForStop(codex, unnamed, stopped));
        _time.Advance(TimeSpan.FromMinutes(1));
        // A reading as old as the change could still be the earlier login's.
        Assert.Null(await Told("second"));
        _time.Advance(TimeSpan.FromMinutes(1));
        var other = await Told("second");
        Assert.Equal(CodexAccount.Key("second"), other!.Account);
        Assert.Null(_readings.ForStop(codex, other, stopped));
        Assert.Null(_readings.ForStop(codex, same, stopped));
        // What runs on that login from then on is let go by its windows.
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(4, _readings.ForStop(codex, await Told("second"), _time.GetUtcNow())!.Short!.UsedPercent);
    }

    /// <summary>With no login ever named, a reading shows as it comes and is not kept; and one kept with no owner is nobody's, whoever logs in later.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("first")]
    public async Task AReadingWithNoLogin_ShowsFresh_AndNeverAsKept(string? login)
    {
        var now = DateTimeOffset.UtcNow;
        var codex = HostPlanSource.Of(Agent("codex"))!;
        Assert.Equal((40d, null), (await Told(_ => Plan(40, now, now)).CodexPlanAsync(Agent("codex"), [])).Reading is { } fresh ? (fresh.Short!.UsedPercent, fresh.Account) : default);
        Assert.Null(Kept("codex", ChatGptPlan.ReadingFile));
        // One that is there all the same, from before.
        _readings.WriteLimits(codex, ChatGptPlan.ReadingFile, UsageLimits.Deserialize(Plan(40, now, now).Limits)!);
        Assert.NotNull(Kept("codex", ChatGptPlan.ReadingFile));
        _time.Advance(TimeSpan.FromHours(1));
        var after = new HostReadings(_data, _time);
        Assert.Null(after.ReadLimits(codex, ChatGptPlan.ReadingFile));
        var account = login is null ? null : CodexAccount.Key(login);
        Assert.Null(after.KeepChatGpt(codex, account, null));
        Assert.Equal((70d, account), after.KeepChatGpt(codex, account, UsageLimits.Deserialize(Plan(70, now.AddMinutes(1), now).Limits)) is { } next ? (next.Short!.UsedPercent, next.Account) : default);
    }

    /// <summary>Codex's reading stands only while its login is confirmed: not past an ask that came to nothing, nor from an answer that comes once its panes have closed.</summary>
    [Fact]
    public void WhatShowsAfterAnAsk_IsForCodexOnlyWhatWasAnsweredWhileAPaneRuns()
    {
        var reading = new LimitReading(new(40, DateTimeOffset.UtcNow, UsageLimits.FiveHours), null, DateTimeOffset.UtcNow);
        var owned = reading with { Account = CodexAccount.Key("first") };
        foreach (var failed in new HostPlan[] { new(false), new(false, Problem: "Could not be read.") })
        {
            Assert.Null(failed.After("codex", owned));
            Assert.Null(failed.After("codex", reading));
            Assert.Equal(reading, failed.After("grok", reading));
            Assert.Null(failed.After("grok", null));
        }
        foreach (var tool in new[] { "codex", "grok" })
        {
            Assert.Null(new HostPlan(true).After(tool, reading));
            Assert.Equal(owned, new HostPlan(true, owned).After(tool, reading));
        }
        foreach (var late in new[] { owned, reading }) Assert.Null(new HostPlan(true, late).After("codex", null, wanted: false));
    }

    /// <summary>
    /// A late answer of a Codex whose pane has closed: of the same login it leaves the bar the last reading for its hour, and of another it takes
    /// it away, whether or not there is a reading of the new one yet.
    /// </summary>
    [Theory]
    [InlineData("first", -1, true)]
    [InlineData("second", -1, false)]
    [InlineData("second", 1, false)]
    public async Task ALateAnswer_EndsALingeringPlan_OnlyWhenTheLoginChanged(string login, int minutes, bool lingers)
    {
        var id = HostPlanSource.Of(Agent("codex"))!.PlanId("chatgpt");
        var now = _time.GetUtcNow();
        var shown = (await Told(_ => Plan(40, now.AddMinutes(-1), now, "first")).CodexPlanAsync(Agent("codex"), [])).Reading!;
        var linger = new PlanLinger(_time);
        Assert.Single(linger.Shown(true, [(id, ["codex"])], _ => shown));
        linger.Keep(id, shown);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(linger.Shown(true, [], _ => null));
        // The login moved; then the logs hold the earlier record still, or one of the new login's.
        await Told(_ => Plan(40, now.AddMinutes(-1), _time.GetUtcNow(), login)).CodexPlanAsync(Agent("codex"), []);
        _time.Advance(TimeSpan.FromMinutes(5));
        var late = await Told(_ => Plan(5, now.AddMinutes(1 + minutes), _time.GetUtcNow(), login)).CodexPlanAsync(Agent("codex"), []);
        Assert.True(late.Answered);
        linger.Lost(id, null, late, wanted: false);
        Assert.Equal(lingers, linger.Shown(true, [], _ => null).Count == 1);
    }

    /// <summary>A plan whose last pane closes while another's answer is waited for is not asked for when its turn comes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlan_IsAskedForInItsTurn_OnlyWhileAPaneRunsThen(bool closes)
    {
        var running = new HashSet<string> { "codex", "grok" };
        var asked = new List<string>();
        var codex = new TaskCompletionSource();
        var sweep = HostUsage.AskInTurnAsync(["codex", "grok"], running.Contains, plan => { asked.Add(plan); return plan == "codex" ? codex.Task : Task.CompletedTask; });
        Assert.Equal(["codex"], asked);
        if (closes) running.Remove("grok");
        codex.SetResult();
        await sweep;
        Assert.Equal(closes ? ["codex"] : ["codex", "grok"], asked);
    }

    /// <summary>A kept file is held to the same rule as an answer: a share or a length left out is no reading, not a zero.</summary>
    [Theory]
    [InlineData("opencode", ",\"UsedPercent\":7", "05:00:00", 7d)]
    [InlineData("opencode", "", "05:00:00", null)]
    [InlineData("opencode", ",\"UsedPercent\":7", "00:00:00", null)]
    [InlineData("grok", ",\"UsedPercent\":7", "00:00:00", 7d)]
    [InlineData("grok", "", "00:00:00", null)]
    [InlineData("codex", "", "05:00:00", null)]
    public async Task AKeptFileThatIsNotWhole_IsNoReading(string tool, string used, string length, double? read)
    {
        var (source, file) = (HostPlanSource.Of(Agent(tool))!, tool == "grok" ? GrokUsage.ReadingFile : ChatGptPlan.ReadingFile);
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(HostReadings.FolderOf(_data, Ubuntu), "homes", source.Tool + "-" + source.Mark, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""{"Short":{"ResetsAt":"{{now.AddHours(2):O}}","Length":"{{length}}"{{used}}},"ReadAt":"{{now:O}}"}""");
        Assert.Equal(read, Kept(tool, file)?.Short!.UsedPercent);
        if (tool != "codex") Assert.Equal(read, _readings.ReadLimits(source, file)?.Short!.UsedPercent);
        else Assert.Equal(new HostPlan(true), await Told(_ => new(now, Account: CodexAccount.Key("first"))).CodexPlanAsync(Agent("codex"), []));
    }

    /// <summary>Another home is another login: it is asked at once, and never shown what the first said, though that answer comes last.</summary>
    [Fact]
    public async Task AnotherHome_WithinTheTimeBetweenTwoCommands_IsAskedForItself()
    {
        var now = DateTimeOffset.UtcNow;
        var slow = new TaskCompletionSource();
        List<string> asked = [];
        var usage = new HostUsage(new Answering(Ubuntu, async request =>
        {
            lock (asked) asked.Add(request.Agent.Home);
            if (request.Agent.Home == "/home/me/a") { await slow.Task; return Plan(10, now, now); }
            return Plan(70, now, now);
        }), _readings, _time);
        Task<HostPlan> Ask(string home) => usage.GrokPlanAsync(Agent("grok", home: home), "/mnt");
        var first = Ask("/home/me/a");
        Assert.Null(Kept("grok", GrokUsage.ReadingFile, home: "/home/me/b"));
        Assert.Equal(70, (await Ask("/home/me/b")).Reading!.Short!.UsedPercent);
        slow.SetResult();
        Assert.Equal(10, (await first).Reading!.Short!.UsedPercent);
        Assert.Equal((10d, 70d), (Kept("grok", GrokUsage.ReadingFile, home: "/home/me/a")!.Short!.UsedPercent, Kept("grok", GrokUsage.ReadingFile, home: "/home/me/b")!.Short!.UsedPercent));
        // Each has its own turn: not again before the interval, and then again.
        _time.Advance(usage.CommandInterval - TimeSpan.FromSeconds(1));
        Assert.Equal((new HostPlan(false), new HostPlan(false)), (await Ask("/home/me/a"), await Ask("/home/me/b")));
        Assert.Equal(["/home/me/a", "/home/me/b"], asked.Order(StringComparer.Ordinal));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await Ask("/home/me/b")).Answered);
        Assert.Equal(3, asked.Count);
    }

    [Fact]
    public async Task AnotherCodexHome_IsAnotherLogin()
    {
        var now = DateTimeOffset.UtcNow;
        var usage = Told(request => request.Agent.Home == "/home/me/a" ? Plan(10, now, now, "first") : Plan(70, now, now, "second"));
        foreach (var _ in new int[2])
        {
            Assert.Equal(10, (await usage.CodexPlanAsync(Agent("codex", home: "/home/me/a"), [])).Reading!.Short!.UsedPercent);
            Assert.Equal(70, (await usage.CodexPlanAsync(Agent("codex", home: "/home/me/b"), [])).Reading!.Short!.UsedPercent);
            _time.Advance(TimeSpan.FromSeconds(20));
        }
        Assert.Throws<ArgumentException>(() => _readings.KeepChatGpt(HostPlanSource.Of(Agent("grok"))!, null, null));
    }

    [Fact]
    public async Task ACommandThatFailsThreeTimes_RestsLonger_AndAHostNotThere_LosesNoTurn()
    {
        var now = DateTimeOffset.UtcNow;
        var (asked, live) = (0, false);
        var answering = new Answering(Ubuntu, _ => { asked++; return Task.FromResult(new UsageAnswer(now, "Could not be read.")); });
        var usage = new HostUsage(new Switched(() => live ? answering : null), _readings, _time);
        Task<HostPlan> Ask() => usage.GrokPlanAsync(Agent("grok"), "/mnt");
        Assert.Null((await Ask()).Problem);
        live = true;
        for (var i = 1; i <= HostUsage.FailuresToRest; i++)
        {
            Assert.NotNull((await Ask()).Problem);
            Assert.Equal(i, asked);
            _time.Advance(usage.CommandInterval);
        }
        Assert.Null((await Ask()).Problem);
        Assert.Equal(HostUsage.FailuresToRest, asked);
        _time.Advance(usage.CommandRest);
        Assert.NotNull((await Ask()).Problem);
    }

    private sealed class Switched(Func<IHostStreams?> now) : IHostStreams { public HostStream? TryOpen(HostTarget host, string kind) => now()?.TryOpen(host, kind); }

    [Theory]
    [InlineData("Ubuntu")]
    [InlineData("My|Ubuntu")]
    [InlineData("Ubuntu|codex:mine")]
    public void APlansId_SaysWhoseItIs(string distribution)
    {
        var host = HostTarget.Wsl(distribution);
        Assert.Equal((host, "codex", "chatgpt"), HostPlanSource.Parse(HostPlanSource.Of(Agent("codex", host))!.PlanId("chatgpt")));
        Assert.Equal((host, null, "claude"), HostPlanSource.Parse(HostPlanSource.PlanId(host, "claude")));
        Assert.Equal((null, null, "claude"), HostPlanSource.Parse("claude"));
        Assert.Null(HostPlanSource.Of(Agent("codex") with { Host = null }));
        Assert.Null(HostPlanSource.Of(Agent("codex", home: "~/.codex")));
    }

    // ---- times ----

    /// <summary>
    /// After another login, polled again and again: the earlier account's record keeps its time, however slow an answer and however the host's
    /// clock is set, so it never comes to be the new account's; and the new one's own record counts.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(60)]
    public async Task AfterAnotherLogin_TheEarlierRecord_CountsAtNoPoll(int ahead)
    {
        // The host's clock is a day behind this PC's.
        var there = _time.GetUtcNow().AddDays(-1);
        var (record, account, delay, used) = (there.AddSeconds(ahead), "first", TimeSpan.Zero, 100d);
        var usage = Told(_ => { _time.Advance(delay / 2); there += delay / 2; var answer = Plan(used, record, there, account); _time.Advance(delay / 2); there += delay / 2; return answer; });
        void Pass(TimeSpan time) { _time.Advance(time); there += time; }

        var before = (await usage.CodexPlanAsync(Agent("codex"), [])).Reading;
        Assert.Equal(ahead < 5, before is not null);
        Pass(TimeSpan.FromSeconds(1));
        account = "second";
        foreach (var seconds in new[] { 0, 14, 2, 0, 8, 14, 0 })
        {
            delay = TimeSpan.FromSeconds(seconds);
            Assert.Equal(new HostPlan(true), await usage.CodexPlanAsync(Agent("codex"), []));
            Pass(TimeSpan.FromSeconds(20));
        }
        Assert.True(there > record);
        // Again as after a restart, with nothing remembered but the files.
        if (ahead < 5) Assert.Null((await Told(_ => Plan(used, record, there, account)).CodexPlanAsync(Agent("codex"), [])).Reading);
        (record, used, delay) = (there, 3, TimeSpan.Zero);
        Assert.Equal((3d, CodexAccount.Key("second")), (await usage.CodexPlanAsync(Agent("codex"), [])).Reading is { } now ? (now.Short!.UsedPercent, now.Account) : default);
    }

    [Fact]
    public async Task ARecordsTime_IsTheSameAtEveryPoll()
    {
        var there = _time.GetUtcNow().AddHours(3);
        var record = there.AddSeconds(3);
        var usage = Told(_ => Plan(9, record, there));
        var first = (await usage.CodexPlanAsync(Agent("codex"), [])).Reading!.ReadAt;
        foreach (var seconds in new[] { 1, 20, 20 })
        {
            // The host's clock is set back by a second at each.
            _time.Advance(TimeSpan.FromSeconds(seconds)); there = there.AddSeconds(seconds - 1);
            Assert.Equal(first, (await usage.CodexPlanAsync(Agent("codex"), [])).Reading!.ReadAt);
        }
    }

    [Fact]
    public async Task ALogDatedAhead_HidesNoOther()
    {
        Login("made-up-account");
        Rollout(Log(One), Meta(One), Tokens(20_000, DateTimeOffset.UtcNow.AddMinutes(-1), used: 40));
        Rollout(Log(Two), Meta(Two), Tokens(20_000, DateTimeOffset.UtcNow.AddHours(5), used: 1));
        Assert.Equal(40, (await _usage.CodexPlanAsync(Agent("codex"), [])).Reading!.Short!.UsedPercent);
        // The helper names the one it left out, which is left out here too once the host's clock has passed it.
        var answer = await UsageRequests.AnswerAsync(new(UsageRequest.Plan, Named("codex")), _far.Machine, new HostFiles(_far.Root), NoCommand, default);
        var left = Assert.Single(answer.Ahead!);
        var later = Told(_ => answer);
        Assert.Equal(40, (await later.CodexPlanAsync(Agent("codex"), [])).Reading!.Short!.UsedPercent);
        answer = new(left.AddMinutes(1), Limits: UsageLimits.Serialize(new(new(1, left.AddHours(1), UsageLimits.FiveHours), null, left)), Account: answer.Account);
        Assert.Equal(40, (await later.CodexPlanAsync(Agent("codex"), [])).Reading!.Short!.UsedPercent);
        var ahead = Told(_ => Plan(5, DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow));
        Assert.False((await ahead.GrokPlanAsync(Agent("grok"), "/mnt")).Answered);
        Assert.Null(Kept("grok", GrokUsage.ReadingFile));
    }

    // ---- providers ----

    [Fact]
    public void AProviderAnsweredForAsNone_IsNone()
    {
        var (providers, openCode) = (new HostProviders(), Agent("opencode"));
        // Not asked about yet.
        Assert.Null(providers.Of(openCode, OpenCode1));
        Assert.True(providers.Keep(openCode, OpenCode1, ChatGptPlan.OpenCodeProvider));
        Assert.False(providers.Keep(openCode, OpenCode1, ChatGptPlan.OpenCodeProvider));
        Assert.Equal(ChatGptPlan.OpenCodeProvider, providers.Of(openCode, OpenCode1));
        // Another session, home or host is not that one.
        Assert.Null(providers.Of(openCode, null));
        Assert.Null(providers.Of(Agent("opencode", home: "/home/me/other/opencode"), OpenCode1));
        Assert.Null(providers.Of(Agent("opencode", Debian), OpenCode1));
        // Asked about again, and on none whose plan is shown.
        Assert.True(providers.Keep(openCode, OpenCode1, null));
        Assert.False(providers.Keep(openCode, OpenCode1, null));
        Assert.Null(providers.Of(openCode, OpenCode1));
    }

    // ---- counts ----

    [Theory]
    [InlineData("{}", null, null)]
    [InlineData("""{"cache":{}}""", null, null)]
    [InlineData("""{"input":"many","output":null}""", null, null)]
    [InlineData("""{"input":-5}""", null, null)]
    [InlineData("""{"input":0,"output":0,"reasoning":0,"cache":{"read":0,"write":0}}""", 0L, 0d)]
    [InlineData("""{"input":25000}""", 25_000L, 25d)]
    public async Task OpenCodesUsage_IsWhatItCounted_AndNoCountIsNotZero(string tokens, long? used, double? percent)
    {
        OpenCodeDatabase();
        Database(Agent("opencode").HistoryDirectory + "/opencode.db", "UPDATE session_message SET data=$data", ("$data", "{\"tokens\":" + tokens + "}"));
        var reading = (await _usage.ContextAsync(Agent("opencode"), OpenCode1, null))!.Reading!;
        Assert.Equal((used, percent, "gpt-x"), (reading.UsedTokens, reading.UsedPercent, reading.Model));
        // The same reader is this PC's.
        var here = OpenCodeContext.Read(Agent("opencode") with { Host = null, HistoryDirectory = _far.File(Agent("opencode").HistoryDirectory) }, OpenCode1, DateTimeOffset.UtcNow)!;
        Assert.Equal((used, percent), (here.UsedTokens, here.UsedPercent));
    }

    // ---- requests nobody waits for ----

    [Fact]
    public async Task AQueryUnderWay_EndsWhenNobodyWaitsForIt()
    {
        var path = Path.Combine(_data, "slow.db");
        using (var made = new SqliteConnection("Data Source=" + path + ";Pooling=False")) { made.Open(); }
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        using var connection = AgentFiles.OpenDatabase(path, stop.Token)!;
        using var command = connection.CreateCommand();
        command.CommandText = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n) SELECT MAX(i) FROM n";
        await Assert.ThrowsAsync<SqliteException>(() => Task.Run(command.ExecuteScalar).WaitAsync(Bridges.Plumbing));
        Assert.Throws<OperationCanceledException>(() => AgentFiles.OpenDatabase(path, stop.Token));
    }

    /// <summary>A database that is held, which a read waits for longer than it is waited for here: the reading is given up, and its turn there comes back.</summary>
    [Fact]
    public async Task ARequestGivenUp_GivesItsTurnBack()
    {
        if (OperatingSystem.IsMacOS()) return;
        OpenCodeDatabase();
        using var writer = new PendingWriter(_far.File(Agent("opencode").HistoryDirectory + "/opencode.db"));
        var usage = new HostUsage(_far, _readings) { ReadLimit = TimeSpan.FromMilliseconds(500) };
        var waited = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await usage.ContextAsync(Agent("opencode"), OpenCode1, null).WaitAsync(Bridges.Plumbing));
        // Given up, not refused at once.
        Assert.True(waited.Elapsed > TimeSpan.FromMilliseconds(400), "It ended after " + waited.Elapsed);
        await Bridges.UntilAsync(() => _far.Turns.CurrentCount == LinuxBridge.RequestsAtOnce, "The turn");
        Assert.Single(_far.Opened);
        writer.Dispose();
        Assert.NotNull((await _usage.ContextAsync(Agent("opencode"), OpenCode1, null))!.Reading);
    }

    /// <summary>
    /// Holds the byte SQLite locks for a writer about to write (PENDING), as another program would, until it is disposed: no reader may begin meanwhile. On Linux the lock is the
    /// open file's (<c>F_OFD_SETLK</c>). The one <see cref="FileStream.Lock"/> takes there is the process's, and so SQLite's own too, which reads in this process and would not wait for it.
    /// </summary>
    private sealed class PendingWriter : IDisposable
    {
        private const long Pending = 0x40000000;
        private readonly FileStream _file;

        public PendingWriter(string database)
        {
            _file = new(database, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                if (!OperatingSystem.IsLinux()) { if (!OperatingSystem.IsMacOS()) _file.Lock(Pending, 1); return; }
                var place = new Place { Type = 1 /* F_WRLCK */, Start = Pending, Length = 1 };
                if (fcntl(_file.SafeFileHandle, 37 /* F_OFD_SETLK */, ref place) != 0) throw new IOException("The database cannot be held (error " + Marshal.GetLastPInvokeError() + ").");
            }
            catch { _file.Dispose(); throw; }
        }

        /// <summary>Closing the file gives the lock back.</summary>
        public void Dispose() => _file.Dispose();

        /// <summary><c>struct flock</c>, on 64-bit Linux. The process must be 0 for an open file's lock.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct Place { public short Type, Whence; public long Start, Length; public int Process; }

        [DllImport("libc", SetLastError = true)] private static extern int fcntl(SafeFileHandle file, int command, ref Place place);
    }

    [Fact]
    public async Task WhatIsAlreadyGivenUp_ReadsNothing()
    {
        Rollout(Log(One), Meta(One), Tokens(20_000, DateTimeOffset.UtcNow, used: 40));
        var stop = new CancellationToken(true);
        var home = _far.File(Home + "/.codex");
        Assert.Throws<OperationCanceledException>(() => UsageLimits.RecentCodexRollouts(home, DateTime.Now, cancellationToken: stop));
        Assert.Throws<OperationCanceledException>(() => UsageLimits.FromCodexRollouts([_far.File(Log(One))], cancellationToken: stop));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UsageRequests.AnswerAsync(new(UsageRequest.Plan, Named("codex")), _far.Machine, new HostFiles(_far.Root), NoCommand, stop));
    }

    /// <summary>A distribution's lists are looked through up to a number: past it the window is not known, rather than the catalog's in place of a plugin's. This PC's are all looked through.</summary>
    [Theory]
    [InlineData(UsageRequests.MostPluginLists - 1, "gpt-x", 50_000L, 50_000L)]
    [InlineData(UsageRequests.MostPluginLists - 1, "another", 100_000L, 100_000L)]
    [InlineData(UsageRequests.MostPluginLists, "gpt-x", null, 50_000L)]
    [InlineData(UsageRequests.MostPluginLists, "another", null, 100_000L)]
    public async Task OpenCodesPluginLists_AreLookedThroughUpToANumber_InADistributionAlone(int before, string slug, long? window, long here)
    {
        OpenCodeDatabase();
        Database(Agent("opencode").HistoryDirectory + "/opencode.db", """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<$before) INSERT INTO kv SELECT printf('plugin:a:models:%04d', i), '[]', 1, 1 FROM n;
            INSERT INTO kv VALUES('plugin:b:models:last', '[{"slug":"' || $slug || '","context_window":50000}]', 1, 1);
            """, ("$before", before), ("$slug", slug));
        var reading = (await _usage.ContextAsync(Agent("opencode"), OpenCode1, null))!.Reading!;
        Assert.Equal((window, window is null), (reading.WindowTokens, reading.UsedPercent is null));
        Assert.NotNull(reading.UsedTokens);
        var local = Agent("opencode") with { Host = null, HistoryDirectory = _far.File(Agent("opencode").HistoryDirectory) };
        Assert.Equal(here, OpenCodeContext.Read(local, OpenCode1, DateTimeOffset.UtcNow)!.WindowTokens);
    }

    [Fact]
    public void ADaysLogs_AreAllListed_UnlessANumberIsGiven()
    {
        foreach (var session in new[] { One, Two }) Rollout(Log(session), Meta(session));
        var home = _far.File(Home + "/.codex");
        Assert.Equal(2, UsageLimits.RecentCodexRollouts(home, DateTime.Now).Count);
        Assert.Single(UsageLimits.RecentCodexRollouts(home, DateTime.Now, mostADay: 1));
    }

    [Fact]
    public async Task TwoHostsWithTheSameSessionAndHome_KeepTheirReadingsApart()
    {
        var now = DateTimeOffset.UtcNow;
        UsageAnswer Says(double used) => new(now, Limits: UsageLimits.Serialize(new(new(used, now.AddHours(1), UsageLimits.FiveHours), null, now)), Account: CodexAccount.Key("account" + used));
        await Told(_ => Says(10)).CodexPlanAsync(Agent("codex"), []);
        _time.Advance(TimeSpan.FromMinutes(1));
        await Told(_ => Says(90), Debian).CodexPlanAsync(Agent("codex", Debian), []);
        Assert.Equal((10d, 90d), (Kept("codex", ChatGptPlan.ReadingFile)!.Short!.UsedPercent, Kept("codex", ChatGptPlan.ReadingFile, Debian)!.Short!.UsedPercent));
        Assert.Null(ChatGptPlan.Read(_data));
        // Each host is asked for its own agents alone, and this PC's are none's.
        Assert.False((await Told(_ => Says(50)).CodexPlanAsync(Agent("codex", Debian), [])).Answered);
        Assert.Null(await _usage.ContextAsync(Agent("codex", Debian), One, null));
        var local = Agent("codex") with { Host = null };
        Assert.Equal(new HostPlan(false), await _usage.CodexPlanAsync(local, []));
        Assert.Null(await _usage.ContextAsync(local, One, null));
        Assert.Empty(_far.Opened);
    }

    // ---- never starting a distribution ----

    private sealed class NoTeam : ITeamHost
    {
        public string ServerName => "SicTerm test";
        public Task<TeamCaller?> AuthenticateAsync(string pane, string token) => Task.FromResult<TeamCaller?>(null);
        public Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ADistributionThatIsNotConnected_IsNeverStarted_NorLookedAt()
    {
        var (started, looked) = (0, 0);
        await using var bridges = new HostBridgeManager(_data, "S-1-5-21-1", "0.9.80", new NoTeam(), (_, _) => { started++; throw new IOException("Started."); }, running: (_, _) => { looked++; return Task.FromResult<bool?>(true); });
        var usage = new HostUsage(bridges, bridges.Readings);
        foreach (var tool in new[] { ("codex", One), ("opencode", OpenCode1) }) Assert.Null(await usage.ContextAsync(Agent(tool.Item1), tool.Item2, null));
        Assert.Equal(new HostPlan(false), await usage.CodexPlanAsync(Agent("codex"), []));
        Assert.Equal(new HostPlan(false), await usage.GrokPlanAsync(Agent("grok"), "/mnt"));
        Assert.Equal((0, 0), (started, looked));
    }

    [Fact]
    public async Task AnAnswerCutShort_OrOverABridgeSinceReplaced_IsNone()
    {
        Rollout(Log(One), Meta(One), Turn("gpt-x"), Tokens(20_000, DateTimeOffset.UtcNow, used: 40));
        _far.Current = false;
        Assert.Null(await _usage.ContextAsync(Agent("codex"), One, null));
        Assert.False((await _usage.CodexPlanAsync(Agent("codex"), [])).Answered);
        (_far.Current, _far.CutAfter) = (true, 40);
        Assert.Null(await _usage.ContextAsync(Agent("codex"), One, null));
        Assert.False((await _usage.CodexPlanAsync(Agent("codex"), [])).Answered);
        Assert.Null(Kept("codex", ChatGptPlan.ReadingFile));
    }

    /// <summary>Codex's home on Windows set by hand to a distribution's network path: no background read looks there.</summary>
    [Theory]
    [InlineData(@"\\wsl.localhost\SicTerm-Test-None\home\me\.codex")]
    [InlineData(@"\\wsl$\SicTerm-Test-None\home\me\.codex")]
    [InlineData(@"\\?\UNC\wsl.localhost\SicTerm-Test-None\home\me\.codex")]
    [InlineData("//WSL.LOCALHOST/SicTerm-Test-None/home/me/.codex")]
    [InlineData("wsl:SicTerm-Test-None:/home/me/.codex")]
    public void AHomeOnADistributionsShare_IsNotLookedAtInTheBackground(string home)
    {
        var looks = 0;
        Assert.Null(UsageLimits.CodexFolderToWatch(home, DateTime.Now, _ => { looks++; return true; }));
        Assert.Equal(0, looks);
        Assert.Empty(UsageLimits.RecentCodexRollouts(home, DateTime.Now));
        var log = home + @"\sessions\2026\12\20\rollout-x.jsonl";
        Assert.Null(UsageLimits.FromCodexRollouts([log]));
        Assert.Null(CodexContext.Read(One, log, DateTimeOffset.UtcNow));
        Assert.Null(CodexAccount.ReadKey(home));
        Assert.Null(AgentFiles.OpenDatabase(home + @"\opencode.db"));
    }

    /// <summary>The same readers run on Linux, whose paths are not Windows'.</summary>
    [Theory]
    [InlineData("/home/me/.codex", "/home/me/.codex")]
    [InlineData(@"C:\Users\me\.codex", @"C:\Users\me\.codex")]
    [InlineData(@"\\server\share\.codex", @"\\server\share\.codex")]
    public void AnyOtherHome_IsWatchedOnceItsFolderIsThere(string home, string under)
    {
        var day = new DateTime(2026, 12, 20);
        Assert.Equal(UsageLimits.CodexDayFolder(under, day), UsageLimits.CodexFolderToWatch(home, day, _ => true));
        Assert.Null(UsageLimits.CodexFolderToWatch(home, day, _ => false));
    }
}
