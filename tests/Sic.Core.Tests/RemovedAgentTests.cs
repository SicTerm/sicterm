using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Files SicTerm wrote while Hermes was a built-in agent: they load, everything else in them stays, and nothing of Hermes's is taken for another agent's.</summary>
public sealed class RemovedAgentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sic-removed-agent-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void DataThatNamesHermes_Loads_KeepsEverythingElse_AndIsNoOtherAgents()
    {
        // Settings: the built-in, an agent of the user's own that runs it, one in a distribution, its profiles and its two switches.
        var settings = Path.Combine(_root, "settings.json");
        File.WriteAllText(settings, """
            {"Version":1,"Theme":"sic-dark","PreferredAgent":"hermes","AgentFilter":"hermes","HermesInterface":"tui","PetImages":false,"FontSize":15,
             "Agents":[{"Id":"hermes","Name":"Hermes","Executable":"hermes","Arguments":["--yolo"],"HistoryDirectory":"C:\\h\\hermes","Enabled":true},
              {"Id":"claude","Name":"Claude Code","Executable":"claude-custom","Arguments":[],"HistoryDirectory":"C:\\h\\claude","Enabled":true},
              {"Id":"nightly","Name":"Nightly","Executable":"hermes","Arguments":[],"HistoryDirectory":"C:\\h\\nightly","Enabled":true,"Tool":"hermes"},
              {"Id":"whermes1","Name":"Hermes","Executable":"/usr/bin/hermes","Arguments":[],"HistoryDirectory":"/home/me/.hermes","Enabled":true,"Tool":"hermes","Host":"wsl:Ubuntu"},
              {"Id":"copilot","Name":"Copilot","Executable":"copilot","Arguments":[],"HistoryDirectory":"C:\\h\\copilot","Enabled":true}],
             "TeamProfiles":[{"Id":"hermes-smart","Name":"Hermes · Configured approvals","Agent":"hermes","Arguments":[],"PermissionMode":"Configured approvals","AllowSpawn":true},
              {"Id":"hermes-mine","Name":"Mine","Agent":"hermes","Arguments":["--yolo"],"PermissionMode":"Ask","AllowSpawn":true},
              {"Id":"claude-mine","Name":"Reviewer","Agent":"claude","Arguments":[],"PermissionMode":"Ask","AllowSpawn":true}],
             "ConversationNames":{"hermes:20261006_134457_62b6bf":"Docs","claude:s1":"Blue Maple"},"PinnedConversations":["hermes:20261006_134457_62b6bf","claude:s1"]}
            """);
        var preferences = new JsonStateStore<AppPreferences>(settings).Load(() => throw new InvalidOperationException("Missing preferences"));
        var agents = BuiltInAgents.Merge(preferences.Agents, BuiltInAgents.Create(@"C:\Users\someone"));
        Assert.Equal(["agy", "claude", "codex", "grok", "opencode", "copilot"], agents.Select(agent => agent.Id));
        Assert.Equal("claude-custom", agents[1].Executable);
        Assert.Equal((2, 2), (preferences.ConversationNames.Count, preferences.PinnedConversations.Count));
        var profiles = TeamProfiles.Merge(preferences.TeamProfiles);
        Assert.DoesNotContain(profiles, profile => profile.Agent == "hermes" || profile.Id.StartsWith("hermes", StringComparison.Ordinal));
        Assert.Equal("Reviewer", profiles.Single(profile => profile.Id == "claude-mine").Name);

        // The layout: its pane, one of its sub-agents', and another agent's.
        var layout = Path.Combine(_root, "layout.json");
        var team = JsonNode.Parse(JsonSerializer.Serialize(SavedTeamTests.Record(new("claude", "Claude Code", "claude", [], @"C:\h\claude"), TeamProfiles.Defaults().Single(profile => profile.Id == "claude-ask"), @"C:\work")))!;
        team["Child"]!["Tool"] = "hermes";
        var written = new WorkspaceLayout
        {
            SelectedTabId = "tab",
            Tabs = [new("tab", "Work", [new("p1", "hermes", "Hermes · docs", @"C:\work", @"C:\h\hermes"), new("p2", "claude", "Claude Code · docs", @"C:\work", @"C:\h\claude", SavedTeamTests.Session), new(SavedTeamTests.Pane, "hermes", "Builder", @"C:\work", @"C:\h\hermes", "20261222_090000_abcdef")])]
        };
        var node = JsonNode.Parse(JsonSerializer.Serialize(written))!;
        node["Tabs"]![0]!["Panes"]![0]!["CreationName"] = "SIC-0123456789abcdef0123456789abcdef";
        node["Tabs"]![0]!["Panes"]![2]!["Team"] = team.DeepClone();
        File.WriteAllText(layout, node.ToJsonString());
        var store = new JsonStateStore<WorkspaceLayout>(layout);
        var restored = store.Load(() => throw new InvalidOperationException("Missing layout"));
        var panes = Assert.Single(restored.Tabs).Panes;
        Assert.Equal(["hermes", "claude", "hermes"], panes.Select(pane => pane.AgentId));
        Assert.Equal(("Hermes · docs", @"C:\work", @"C:\h\hermes"), (panes[0].Title, panes[0].WorkingDirectory, panes[0].HistoryDirectory));
        Assert.Equal(SavedTeamTests.Session, panes[1].SessionId);
        Assert.All(new[] { panes[0], panes[2] }, pane => Assert.Null(LocalAgents.InPane(agents, pane)));
        // The sub-agent's record is not gone by, and is written back as it was.
        Assert.NotNull(panes[2].Team!.Problem);
        store.Save(restored);
        Assert.True(JsonNode.DeepEquals(team, JsonNode.Parse(File.ReadAllText(layout))!["Tabs"]![0]!["Panes"]![2]!["Team"]));

        // The catalog: its conversation stays, and is in no list.
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        foreach (var agent in new[] { "hermes", "claude" })
            catalog.Upsert(new(agent, "s1", "Blue Maple", @"C:\work", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, @"C:\h\" + agent, @"C:\h\" + agent, "cobalt"));
        var hidden = BuiltInAgents.Hidden(agents.Select(agent => agent with { Enabled = true }));
        Assert.Equal("claude:s1", Assert.Single(catalog.Search("cobalt", hiddenAgents: hidden)).Key);
        Assert.Equal("claude:s1", Assert.Single(catalog.Newest(hidden)).Key);
        Assert.Equal(1, catalog.Count(hidden));
        Assert.NotNull(catalog.Get("hermes:s1"));

        // A reading kept of its plan in a distribution is not read as Codex's there.
        var reading = new LimitReading(new(90, DateTimeOffset.UtcNow.AddHours(2), UsageLimits.FiveHours), null, DateTimeOffset.UtcNow);
        AgentDefinition There(string tool) => new("w" + tool + "1", tool, "/usr/bin/" + tool, [], "/home/me/." + tool, true, Tool: tool, Host: HostTarget.Wsl("Ubuntu"));
        var readings = new HostReadings(_root);
        Assert.True(readings.WriteLimits(HostPlanSource.Of(There("hermes"))!, ChatGptPlan.ReadingFile, reading));
        Assert.Null(readings.ReadKept(HostPlanSource.Of(There("codex"))!, ChatGptPlan.ReadingFile));
        Assert.Null(readings.ReadLimits(HostTarget.Wsl("Ubuntu"), ChatGptPlan.ReadingFile));
        Assert.Null(TeamBudget.PlanOf("hermes"));
    }

    private const string Own = "20260926_140330_dbff4d", Guid1 = "0b8f6a52-6f0e-4c0e-9d4e-2f1f5f0a7c11";
    private static readonly string InDistribution = WslAgentCatalog.IdOf(HostTarget.Wsl("Ubuntu"), "hermes");
    private static readonly string[] Defined = ["agy", "claude", "codex", "grok", "opencode", "nightly"];

    /// <summary>A stored conversation: its agent and session, the source it was read from and that agent's history home.</summary>
    private sealed record Row(string Agent, string Session, string Source, string Home) { public string Key => Agent + ":" + Session; }

    /// <summary>What the removed reader wrote: here, under an older id of its own, and in a distribution, whose name's case is no part of it.</summary>
    private static readonly Row[] Gone =
    [
        new("hermes", Own, @"C:\h\hermes\state.db", @"C:\h\hermes"),
        new("hermes", Guid1, @"D:\old\state.db", @"D:\old\"),
        new(InDistribution, Own, "wsl:ubuntu:/home/me/.hermes/state.db", "wsl:ubuntu:/home/me/.hermes")
    ];

    /// <summary>What only looks like it: other agents, other tools once saved under its ids, and ids in the form of one in a distribution that are not that distribution's.</summary>
    private static readonly Row[] Kept =
    [
        new("claude", "s1", @"C:\h\claude\a.jsonl", @"C:\h\claude"),
        new("nightly", Own, @"C:\h\nightly\state.db", @"C:\h\nightly"),
        new("hermes2", Own, @"C:\h\hermes\state.db", @"C:\h\hermes"),
        new("hermes", "7c9e6679-7425-40de-944b-e07fc1f90ae7", @"C:\h\mine\projects\7c9e6679-7425-40de-944b-e07fc1f90ae7.jsonl", @"C:\h\mine"),
        new("hermes", "ses_1", @"C:\h\mine\opencode.db", @"C:\h\mine"),
        new("hermes", "20260926_140330_abcd12", @"C:\h\mine\deep\state.db", @"C:\h\mine"),
        new("hermes", "notes", @"C:\h\notes\state.db", @"C:\h\notes"),
        new("hermes", "20260926_140330_abcd13", "wsl:Ubuntu:/home/me/.hermes/state.db", "wsl:Ubuntu:/home/me/.hermes"),
        new(InDistribution, "7c9e6679-7425-40de-944b-e07fc1f90ae8", "wsl:Ubuntu:/home/me/.claude/projects/a.jsonl", "wsl:Ubuntu:/home/me/.claude"),
        new(InDistribution, "20260926_140330_abcd14", "wsl:Debian:/home/me/.hermes/state.db", "wsl:Debian:/home/me/.hermes"),
        new(InDistribution, "20260926_140330_abcd15", @"C:\h\hermes\state.db", @"C:\h\hermes"),
        new("whermes0123456789abcdef012345", Own, "wsl:Ubuntu:/home/me/.hermes/state.db", "wsl:Ubuntu:/home/me/.hermes"),
        new("whermes1", Own, "wsl:Ubuntu:/home/me/.hermes/state.db", "wsl:Ubuntu:/home/me/.hermes")
    ];
    /// <summary>Records of deleted conversations: the removed agent's by their ids, and those that could be another's.</summary>
    private static readonly string[] GoneRecords = ["hermes:20260926_150330_abcd12", "hermes:local-" + new string('a', 64), InDistribution + ":20260926_150330_abcd12"],
        KeptRecords = ["claude:s2", "hermes:7c9e6679-7425-40de-944b-e07fc1f90ae9", "whermes0123456789abcdef012345:20260926_150330_abcd12"];

    private static Conversation Said(Row row, string text) => new(row.Agent, row.Session, "Blue Maple " + text, @"C:\work", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, row.Source, row.Home, "cobalt " + text);

    /// <summary>Every fingerprint a row has: a database's own, with its scan and one for each session, as the reader kept them.</summary>
    private static string[] SourcesOf(Row row) => row.Source.EndsWith(".db", StringComparison.Ordinal)
        ? [row.Agent + "|" + row.Source, row.Agent + "|" + row.Source + "|scanned", row.Agent + "|" + row.Source + "#" + row.Session] : [row.Agent + "|" + row.Source];

    /// <summary>
    /// A fingerprint names no home, so one of a state.db of the right host under the right id is the removed reader's, whatever row stands
    /// beside it; one with text after the # that is no session id of its is not ("notes").
    /// </summary>
    private static readonly string[] KeptSources = [.. Kept.SelectMany(row => row switch
    {
        { Agent: "hermes", Session: "20260926_140330_abcd12" } => [],
        { Agent: "hermes", Session: "notes" } => [row.Agent + "|" + row.Source + "#notes"],
        _ => SourcesOf(row)
    }).Distinct(StringComparer.Ordinal)];

    /// <summary>What the catalog keeps of a cleanup that left records in doubt, so that they begin no other.</summary>
    private const string Mark = "hermes|clearing";

    /// <summary>A catalog with <see cref="Gone"/> and <see cref="Kept"/>, one of each marked removed as a pinned one is, every one with its fingerprints and rewritten so that free pages hold old text.</summary>
    private ConversationCatalog Filled(out string path)
    {
        path = Path.Combine(_root, "catalog.db");
        var catalog = new ConversationCatalog(path);
        for (var round = 0; round < 3; round++)
            foreach (var row in Gone.Concat(Kept))
            {
                using var batch = catalog.BeginBatch();
                var word = Gone.Contains(row) ? "vermilion" : "teal";
                batch.Upsert(Said(row, string.Join(' ', Enumerable.Range(0, 3000 - round * 900).Select(index => word + index + "r" + round))));
                foreach (var source in SourcesOf(row)) batch.SetFingerprint(source, "1", source.Contains('#') ? row.Key : null);
                batch.Commit();
            }
        Sql(path, "UPDATE conversations SET removed=5 WHERE key IN ('hermes:" + Own + "','claude:s1');"
            + string.Concat(GoneRecords.Concat(KeptRecords).Select(key => "INSERT INTO deleted_conversations VALUES('" + key + "','" + key.Split(':')[0] + "');")));
        return catalog;
    }

    private static object? Sql(string path, string sql)
    {
        using var connection = new SqliteConnection("Data Source=" + path + ";Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static bool Holds(string path, string text) => File.ReadAllBytes(path).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(text)) >= 0;

    private static void AssertCleared(ConversationCatalog catalog, string path)
    {
        Assert.All(Gone, row => Assert.Null(catalog.Get(row.Key)));
        Assert.Empty(catalog.Search("vermilion"));
        Assert.Equal(Kept.Select(row => row.Key).Order(StringComparer.Ordinal), catalog.Search("cobalt teal").Select(item => item.Key).Order(StringComparer.Ordinal));
        Assert.True(catalog.Get("claude:s1")!.RemovedInAgent);
        Assert.Equal(KeptSources.Append(Mark).Order(StringComparer.Ordinal), catalog.Fingerprints().Keys.Order(StringComparer.Ordinal));
        Assert.Equal(KeptRecords.Order(StringComparer.Ordinal), catalog.DeletedKeys([.. GoneRecords, .. KeptRecords]).Order(StringComparer.Ordinal));
        // Nothing of the text is left in the file, neither in the search index nor in a free page; the index is whole.
        Assert.False(Holds(path, "vermilion"));
        Assert.True(Holds(path, "teal"));
        Sql(path, "INSERT INTO conversation_search(conversation_search,rank) VALUES('integrity-check',1);");
        Assert.Equal("ok", Sql(path, "PRAGMA integrity_check;"));
        Assert.Equal(5L, Sql(path, "PRAGMA user_version;"));
        Assert.False(catalog.HoldsRemovedAgent(Defined));
    }

    [Fact]
    public void ClearRemovedAgent_TakesItsRowsAndText_LeavesEveryOther_AndRunsOnce()
    {
        var catalog = Filled(out var path);
        Assert.True(Holds(path, "vermilion"));
        const string shape = "SELECT group_concat(sql,char(10)) || (SELECT group_concat(k||v) FROM conversation_search_config) FROM (SELECT sql FROM sqlite_master ORDER BY name);";
        var asMade = Sql(path, shape);
        Assert.True(catalog.HoldsRemovedAgent(Defined));
        Assert.True(catalog.ClearRemovedAgent(Defined));
        AssertCleared(catalog, path);
        // An older SicTerm opens it as before: the same tables, and an index in the same format.
        Assert.Equal(asMade, Sql(path, shape));
        var before = File.ReadAllBytes(path);
        Assert.False(new ConversationCatalog(path).ClearRemovedAgent(Defined));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void ClearRemovedAgent_LeavesAnIdThatIsAnAgentsInSettings()
    {
        var catalog = Filled(out _);
        Assert.True(catalog.ClearRemovedAgent([.. Defined, "hermes"]));
        Assert.All(Gone, row => Assert.Equal(row.Agent == "hermes", catalog.Get(row.Key) is not null));
        Assert.False(catalog.HoldsRemovedAgent([.. Defined, "hermes"]));
    }

    [Fact]
    public void ClearRemovedAgent_NeverTakesARowInDoubt_WhateverSettingsSay()
    {
        var path = Path.Combine(_root, "catalog.db");
        var catalog = new ConversationCatalog(path);
        // Only those with no fingerprint that is the removed reader's for certain: no row here goes, with settings that name no agent.
        foreach (var row in Kept)
        {
            catalog.Upsert(Said(row, "teal"));
            using var batch = catalog.BeginBatch();
            foreach (var source in SourcesOf(row).Where(KeptSources.Contains)) batch.SetFingerprint(source, "1");
            batch.Commit();
        }
        // The rows and fingerprints alone begin nothing; the records in doubt have the file compacted once.
        Assert.False(catalog.HoldsRemovedAgent([]));
        Assert.False(catalog.ClearRemovedAgent([]));
        Sql(path, string.Concat(KeptRecords.Select(key => "INSERT INTO deleted_conversations VALUES('" + key + "','" + key.Split(':')[0] + "');")));
        Assert.True(catalog.ClearRemovedAgent([]));
        Assert.False(catalog.HoldsRemovedAgent([]));
        Assert.All(Kept, row => Assert.NotNull(catalog.Get(row.Key)));
        Assert.Equal(KeptSources.Append(Mark).Order(StringComparer.Ordinal), catalog.Fingerprints().Keys.Order(StringComparer.Ordinal));
        Assert.Equal(KeptRecords.Length, catalog.DeletedKeys(KeptRecords).Count);
    }

    [Theory]
    [InlineData("whermes0123456789abcdef012345", Own)]
    [InlineData("hermes", Guid1)]
    public void ClearRemovedAgent_WithOnlyARecordInDoubt_KeepsIt_AndTakesTheDeletedWordsOnce(string agent, string session)
    {
        var path = Path.Combine(_root, "catalog.db");
        var (catalog, key) = (new ConversationCatalog(path), agent + ":" + session);
        catalog.Upsert(Said(Kept[0], "teal"));
        catalog.Upsert(Said(new(agent, session, @"C:\h\hermes\state.db", @"C:\h\hermes"), "vermilion"));
        Sql(path, "DELETE FROM conversations WHERE key='" + key + "';INSERT INTO deleted_conversations VALUES('" + key + "','" + agent + "');");
        Assert.True(Holds(path, "vermilion"));
        // Cut off before the file is compacted, it goes on at the next start, and only then is it done.
        catalog.BeforeClearStep = at => { if (at == "compact") throw new IOException("cut off"); };
        Assert.Throws<IOException>(() => catalog.ClearRemovedAgent(Defined));
        catalog = new(path);
        Assert.True(catalog.HoldsRemovedAgent(Defined));
        Assert.True(catalog.ClearRemovedAgent(Defined));
        Assert.False(Holds(path, "vermilion"));
        Assert.Equal([key], catalog.DeletedKeys([key]));
        Assert.Single(catalog.Search("teal"));
        // Not again at the next start, though the record is still there.
        var before = File.ReadAllBytes(path);
        catalog = new(path);
        Assert.False(catalog.HoldsRemovedAgent(Defined));
        Assert.False(catalog.ClearRemovedAgent(Defined));
        Assert.Equal(before, File.ReadAllBytes(path));
        // A row that is the removed agent's for certain still has it run.
        catalog.Upsert(Said(Gone[0], "vermilion"));
        Assert.True(catalog.ClearRemovedAgent(Defined));
        Assert.Null(catalog.Get(Gone[0].Key));
        Assert.False(catalog.HoldsRemovedAgent(Defined));
    }

    [Theory]
    [InlineData("INSERT INTO deleted_conversations VALUES('hermes:20260926_140330_dbff4d','hermes');")]
    [InlineData(@"INSERT INTO sources(source,fingerprint) VALUES('hermes|C:\h\hermes\state.db','1');")]
    public void ClearRemovedAgent_WithOneRecordLeft_TakesTheWordsOfWhatWasDeletedBefore(string left)
    {
        var path = Path.Combine(_root, "catalog.db");
        var catalog = new ConversationCatalog(path);
        catalog.Upsert(Said(Kept[0], "teal"));
        catalog.Upsert(Said(Gone[0], "vermilion"));
        // Deleted by the user before: the row is gone, its words are still in the search index's older segment.
        Sql(path, "DELETE FROM conversations WHERE agent='hermes';" + left);
        Assert.True(Holds(path, "vermilion"));
        Assert.True(catalog.ClearRemovedAgent(Defined));
        Assert.False(Holds(path, "vermilion"));
        Assert.Empty(catalog.Fingerprints());
        Assert.Empty(catalog.DeletedKeys(["hermes:" + Own]));
        Assert.Single(catalog.Search("teal"));
        Assert.False(catalog.HoldsRemovedAgent(Defined));
    }

    private sealed class SetClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ClearRemovedAgent_WithAReaderOnTheOldFile_KeepsItsMark_AndGoesOnADayLater()
    {
        var catalog = Filled(out var path);
        var clock = new SetClock();
        catalog.Clock = clock;
        using (var other = new SqliteConnection("Data Source=" + path + ";Pooling=False"))
        {
            other.Open();
            using var reading = other.BeginTransaction(deferred: true);
            using var command = other.CreateCommand();
            command.CommandText = "SELECT count(*) FROM conversations;";
            command.ExecuteScalar();
            Assert.True(catalog.ClearRemovedAgent(Defined));
            // The rows are gone for every new look, and the file still has their text under the reader.
            Assert.All(Gone, row => Assert.Null(catalog.Get(row.Key)));
            Assert.Contains(Mark, catalog.Fingerprints().Keys);
        }
        Assert.False(catalog.HoldsRemovedAgent(Defined));
        clock.Now += TimeSpan.FromDays(1);
        Assert.True(catalog.HoldsRemovedAgent(Defined));
        Assert.True(catalog.ClearRemovedAgent(Defined));
        AssertCleared(catalog, path);
    }

    [Fact]
    public void ClearRemovedAgent_WithoutRoom_BeginsNothing()
    {
        var catalog = Filled(out var path);
        var before = File.ReadAllBytes(path);
        catalog.FreeSpace = _ => new FileInfo(path).Length;
        Assert.Throws<IOException>(() => catalog.ClearRemovedAgent(Defined));
        Assert.Equal(before, File.ReadAllBytes(path));
        // Room again, or a drive that does not say: no day is waited for what was never begun.
        catalog.FreeSpace = _ => null;
        Assert.True(catalog.ClearRemovedAgent(Defined));
        AssertCleared(catalog, path);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("compact")]
    public void ClearRemovedAgent_ThatFailed_IsTriedAgainNoMoreThanOnceADay(string step)
    {
        var catalog = Filled(out var path);
        var clock = new SetClock();
        catalog.Clock = clock;
        var tries = 0;
        catalog.BeforeClearStep = at => { if (at == step) { tries++; throw new SqliteException("database or disk is full", 13); } };
        Assert.Throws<SqliteException>(() => catalog.ClearRemovedAgent(Defined));
        clock.Now += TimeSpan.FromHours(23);
        Assert.False(catalog.HoldsRemovedAgent(Defined));
        Assert.False(catalog.ClearRemovedAgent(Defined));
        Assert.Equal(1, tries);
        clock.Now += TimeSpan.FromHours(1);
        Assert.Throws<SqliteException>(() => catalog.ClearRemovedAgent(Defined));
        Assert.Equal(2, tries);
        catalog.BeforeClearStep = null;
        // A clock set back does not put it off.
        clock.Now -= TimeSpan.FromDays(30);
        Assert.True(catalog.ClearRemovedAgent(Defined));
        AssertCleared(catalog, path);
    }

    [Fact]
    public async Task ClearRemovedAgent_UnderWay_TheUsersRemovalWaitsItsTurn()
    {
        var catalog = Filled(out var path);
        using var reached = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        catalog.BeforeClearStep = at => { if (at == "commit") { reached.Set(); goOn.Wait(TimeSpan.FromSeconds(30)); } };
        // A thread of its own: the tests beside it can keep the pool busy for longer than the wait.
        var clearing = Task.Factory.StartNew(() => catalog.ClearRemovedAgent(Defined), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(reached.Wait(TimeSpan.FromSeconds(30)), $"The clearing did not reach its commit: {clearing.Status} {clearing.Exception?.InnerException?.Message}");
        var removal = Task.Run(() => catalog.DeleteRemoved([new("claude:s1", 5)]));
        // Longer than the five seconds a writer waits for the catalog's lock.
        await Task.Delay(TimeSpan.FromSeconds(6.5));
        Assert.False(removal.IsCompleted);
        goOn.Set();
        Assert.True(await clearing);
        Assert.Equal(["claude:s1"], (await removal).Deleted);
        Assert.False(catalog.HoldsRemovedAgent(Defined));
    }

    [Fact]
    public void ASavedPanesPage_WithNoConversation_SaysNothingOfALinkForAnAgentThatIsGone()
    {
        AgentDefinition[] agents = [new("claude", "Claude Code", "claude", [], @"C:\h\claude", Enabled: false)];
        var pane = new SavedPane("p1", "hermes", "Docs", @"C:\work", @"C:\h\hermes");
        Assert.Equal("", RemovedConversations.NoTranscriptText(pane, historyMissing: false, agents));
        // An agent that is only off can be turned on, and its pane linked.
        Assert.Contains("linked", RemovedConversations.NoTranscriptText(pane with { AgentId = "claude" }, historyMissing: false, agents));
        Assert.Equal("", RemovedConversations.NoTranscriptText(pane with { AgentId = "claude" }, historyMissing: true, agents));
        Assert.Equal("", RemovedConversations.NoTranscriptText(pane with { AgentId = "claude", Unsaved = true }, historyMissing: false, agents));
        Assert.Equal("", RemovedConversations.NoTranscriptText(pane with { AgentId = "shell" }, historyMissing: false, agents));
    }

    [Theory]
    [InlineData("commit", true)]
    [InlineData("compact", false)]
    public void ClearRemovedAgent_CutOff_GoesOnAtTheNextStart(string step, bool rowsKept)
    {
        var catalog = Filled(out var path);
        catalog.BeforeClearStep = at => { if (at == step) throw new IOException("cut off"); };
        Assert.Throws<IOException>(() => catalog.ClearRemovedAgent(Defined));
        var next = new ConversationCatalog(path);
        Assert.All(Gone, row => Assert.Equal(rowsKept, next.Get(row.Key) is not null));
        Assert.All(Kept, row => Assert.NotNull(next.Get(row.Key)));
        Assert.True(next.HoldsRemovedAgent(Defined));
        Assert.True(next.ClearRemovedAgent(Defined));
        AssertCleared(next, path);
    }

    [Fact]
    public void ClearRemovedAgent_LockedCatalog_IsLeftWhole_AndClearedOnceFree()
    {
        var catalog = Filled(out var path);
        using (var other = new SqliteConnection("Data Source=" + path + ";Pooling=False"))
        {
            other.Open();
            using var writing = other.BeginTransaction();
            Assert.Throws<SqliteException>(() => catalog.ClearRemovedAgent(Defined));
            Assert.All(Gone.Concat(Kept), row => Assert.NotNull(catalog.Get(row.Key)));
        }
        Assert.True(catalog.ClearRemovedAgent(Defined));
        AssertCleared(catalog, path);
    }

    [Fact]
    public void ClearRemovedAgent_DamagedCatalog_ThrowsAndTakesNothing()
    {
        var catalog = Filled(out var path);
        // Every segment of the search index overwritten: the rows are whole, and taking their words out fails.
        Sql(path, "UPDATE conversation_search_data SET block=zeroblob(7) WHERE id>10;");
        Assert.Throws<SqliteException>(() => catalog.ClearRemovedAgent(Defined));
        Assert.All(Gone.Concat(Kept), row => Assert.NotNull(catalog.Get(row.Key)));
        // Not tried again at every start.
        Assert.False(catalog.HoldsRemovedAgent(Defined));
        catalog.Clock = new SetClock { Now = DateTimeOffset.UtcNow.AddDays(1) };
        Assert.True(catalog.HoldsRemovedAgent(Defined));
    }

    [Fact]
    public void ASavedPaneOfTheRemovedAgent_StaysAsItWas_OnceItsConversationIsCleared()
    {
        var catalog = Filled(out _);
        var layout = Path.Combine(_root, "layout.json");
        var store = new JsonStateStore<WorkspaceLayout>(layout);
        store.Save(new() { SelectedTabId = "tab", Tabs = [new("tab", "Work", [new("p1", "hermes", "Docs", @"C:\work", @"C:\h\hermes", Own)])] });
        var written = File.ReadAllText(layout);
        System.Text.Json.Nodes.JsonNode Show(string key) => SicCommands.Local(SicCommands.Show, new JsonObject { ["key"] = key }, _root);
        Assert.Contains("vermilion", Show("hermes:" + Own)["end"]!.GetValue<string>());
        Assert.True(catalog.ClearRemovedAgent(Defined));

        var pane = Assert.Single(Assert.Single(store.Load(() => throw new InvalidOperationException("Missing layout")).Tabs).Panes);
        Assert.Equal(("hermes", Own, "Docs", false, false), (pane.AgentId, pane.SessionId, pane.Title, pane.RemovedFromSicTerm, pane.Unsaved));
        store.Save(store.Load(() => new()));
        Assert.Equal(written, File.ReadAllText(layout));
        // What the pane's page, its pin and a pinned tab ask the catalog: no record and no text, and not one removed by the user.
        Assert.Null(catalog.GetHeader("hermes:" + Own));
        Assert.Null(catalog.GetBodyStart("hermes:" + Own, 10));
        Assert.Empty(catalog.Find(["hermes:" + Own]));
        Assert.Empty(catalog.DeletedKeys(["hermes:" + Own]));
        Assert.DoesNotContain(RecentWork.Choose(catalog.Newest(), []), item => item.Key == "hermes:" + Own);
        // A new session is not begun under its id, and sic show says what it says of a key that never was.
        Assert.False(FreshStart.BeginsAgain(pane));
        var refusal = Assert.Throws<TeamRefusal>(() => Show("hermes:" + Own));
        var never = Assert.Throws<TeamRefusal>(() => Show("hermes:20260926_140330_dbff49"));
        Assert.Equal((never.Reason, never.Message.Replace("20260926_140330_dbff49", Own)), (refusal.Reason, refusal.Message));
    }
}
