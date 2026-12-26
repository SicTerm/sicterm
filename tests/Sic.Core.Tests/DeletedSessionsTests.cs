using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// Ordinary losses drop cleanly. Pinned and guarded conversations stay marked until restored or
/// removed from SicTerm; a scan that is not complete (no home, a folder or database that cannot be read in full, a disabled agent,
/// another home, a junction) drops and marks nothing, pinned or not; a conversation found back is unmarked, or imported again; and
/// Remove from SicTerm deletes only marked conversations, with their text and search entries. The tests of the mark itself pin every
/// conversation (<see cref="Pinning"/>). Synthetic histories in a folder of the test's own, for all five built-in agents.
/// </summary>
public sealed class DeletedSessionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-deleted-sessions-" + Guid.NewGuid().ToString("N"));
    private readonly List<GrokSessionFixture> _grok = [];
    private readonly List<Action> _cleanup = [];
    private readonly string? _copiesBefore;

    public DeletedSessionsTests()
    {
        Directory.CreateDirectory(_root);
        _copiesBefore = GrokHistoryReader.CopyFolderOverride;
        GrokHistoryReader.CopyFolderOverride = Path.Combine(_root, "copies");
    }

    public void Dispose()
    {
        foreach (var action in _cleanup) { try { action(); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } }
        GrokHistoryReader.CopyFolderOverride = _copiesBefore;
        GrokHistoryReader.ForgetUnder(_root);
        foreach (var fixture in _grok) fixture.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    public static TheoryData<string> Agents => new() { "claude", "codex", "agy", "opencode", "grok" };

    /// <summary>
    /// One agent's synthetic home with two conversations: <see cref="Kept"/>, which stays, and <see cref="Gone"/>, which
    /// <see cref="Delete"/> takes out of the agent's history and <see cref="Restore"/> puts back as it was. <see cref="MakeUnavailable"/>
    /// takes the home's history away whole; <see cref="MakeUnreadable"/> leaves it there but unreadable in full (a folder its listing
    /// is refused, a damaged database).
    /// </summary>
    private sealed record Fixture(AgentDefinition Agent, string Kept, string Gone, string GoneWord, Action Delete, Action Restore,
        Action MakeUnavailable, Action MakeUnreadable, Func<HistoryScan> Scan)
    {
        public string KeptKey => Agent.Id + ":" + Kept;
        public string GoneKey => Agent.Id + ":" + Gone;
    }

    private ConversationCatalog Catalog() => new(Path.Combine(_root, "catalog-" + Guid.NewGuid().ToString("N") + ".db"));

    private Fixture Make(string agent) => agent switch
    {
        "claude" => ClaudeFixture(),
        "codex" => CodexFixture(),
        "agy" => AgyFixture(),
        "opencode" => OpenCodeFixture(),
        "grok" => GrokFixture(),
        _ => throw new ArgumentOutOfRangeException(nameof(agent))
    };

    private string Home(string agent) => Directory.CreateDirectory(Path.Combine(_root, agent + "-home-" + Guid.NewGuid().ToString("N")[..6])).FullName;

    private static Action Move(string from, string to) => () =>
    {
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
    };

    private Fixture ClaudeFixture()
    {
        var home = Home("claude");
        var project = Directory.CreateDirectory(Path.Combine(home, "projects", "fixture-project")).FullName;
        string Write(string id, string word)
        {
            var path = Path.Combine(project, id + ".jsonl");
            File.WriteAllText(path, JsonSerializer.Serialize(new { type = "user", sessionId = id, cwd = project, message = new { role = "user", content = "Ask about " + word } }) + "\n");
            return path;
        }
        var kept = Guid.NewGuid().ToString();
        var gone = Guid.NewGuid().ToString();
        Write(kept, "anchorkept");
        var path = Write(gone, "zephyrgone");
        var aside = Path.Combine(_root, "aside-" + gone + ".jsonl");
        var agent = new AgentDefinition("claude", "Claude Code", "claude", [], home);
        return new(agent, kept, gone, "zephyrgone", Move(path, aside), Move(aside, path),
            Move(Path.Combine(home, "projects"), Path.Combine(home, "projects-away")), () => DenyListing(project), () => TranscriptScan.Scan(agent));
    }

    private Fixture CodexFixture()
    {
        var home = Home("codex");
        var day = Directory.CreateDirectory(Path.Combine(home, "sessions", "2026", "12", "21")).FullName;
        string Write(string id, string word)
        {
            var path = Path.Combine(day, "rollout-2026-12-21T09-00-00-" + id + ".jsonl");
            File.WriteAllLines(path, new object[]
            {
                new { type = "session_meta", timestamp = "2026-12-21T09:00:00Z", payload = new { id, cwd = home, timestamp = "2026-12-21T09:00:00Z" } },
                new { type = "response_item", timestamp = "2026-12-21T09:00:01Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text = "Ask about " + word } } } }
            }.Select(row => JsonSerializer.Serialize(row)));
            return path;
        }
        const string kept = "01a28eee-c2a0-7cd1-8350-e2d7cf916cad", gone = "01a1b990-b615-7a30-aad7-d04882e7d430";
        Write(kept, "anchorkept");
        var path = Write(gone, "zephyrgone");
        var aside = Path.Combine(_root, "aside-" + gone + ".jsonl");
        var agent = new AgentDefinition("codex", "Codex", "codex", [], home);
        return new(agent, kept, gone, "zephyrgone", Move(path, aside), Move(aside, path),
            Move(Path.Combine(home, "sessions"), Path.Combine(home, "sessions-away")), () => DenyListing(day), () => TranscriptScan.Scan(agent));
    }

    private Fixture AgyFixture()
    {
        var home = Home("agy");
        var agent = new AgentDefinition("agy", "Antigravity", "agy", [], home);
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var kept = Guid.NewGuid().ToString();
        var gone = Guid.NewGuid().ToString();
        var lines = new List<string>();
        foreach (var (id, word) in new[] { (kept, "anchorkept"), (gone, "zephyrgone") })
        {
            lines.Add(JsonSerializer.Serialize(new { display = "Ask about " + word, timestamp = at.ToUnixTimeMilliseconds(), workspace = home, conversationId = id }));
            var transcript = AgyHistoryReader.TranscriptPath(agent, id);
            Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
            File.WriteAllLines(transcript, [
                JsonSerializer.Serialize(new { step_index = 0, source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", created_at = at.ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "<USER_REQUEST>\nAsk about " + word + "\n</USER_REQUEST>" }),
                JsonSerializer.Serialize(new { step_index = 1, source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE", created_at = at.ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "Reply on " + word })]);
        }
        File.WriteAllLines(Path.Combine(home, AgyHistoryReader.HistoryFile), lines);
        var brain = Path.Combine(home, "brain");
        var folder = Path.Combine(brain, gone);
        var aside = Path.Combine(_root, "aside-" + gone);
        return new(agent, kept, gone, "zephyrgone", Move(folder, aside), Move(aside, folder),
            Move(brain, Path.Combine(home, "brain-away")), () => DenyListing(brain), () => AgyHistoryReader.Scan(agent));
    }

    private const string OpenCodeKept = "ses_ef18561f8ffeGZqmbqg6IknrnW", OpenCodeGone = "ses_ef18561f8ff0AAAAbbbbCCCCdd";

    private Fixture OpenCodeFixture()
    {
        var home = Home("opencode");
        var database = Path.Combine(home, OpenCodeHistoryReader.DatabaseName);
        Sql(database, """
            CREATE TABLE session_v2(id TEXT PRIMARY KEY,project_id TEXT,parent_id TEXT,slug TEXT,directory TEXT NOT NULL,title TEXT,
              version TEXT,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,time_archived INTEGER);
            CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,
              time_created INTEGER,time_updated INTEGER,data TEXT NOT NULL);
            INSERT INTO session_v2 VALUES('ses_ef18561f8ffeGZqmbqg6IknrnW','p',NULL,'a','C:/Work/cobalt','Kept session','2.0.23',1791244279311,1791244281533,NULL);
            INSERT INTO session_message VALUES('m1','ses_ef18561f8ffeGZqmbqg6IknrnW','user',4,0,0,'{"text":"Ask about anchorkept"}');
            """ + OpenCodeGoneRows);
        var agent = new AgentDefinition("opencode", "OpenCode", "opencode", [], home);
        return new(agent, OpenCodeKept, OpenCodeGone, "zephyrgone",
            () => Sql(database, "DELETE FROM session_message WHERE session_id='ses_ef18561f8ff0AAAAbbbbCCCCdd'; DELETE FROM session_v2 WHERE id='ses_ef18561f8ff0AAAAbbbbCCCCdd';"),
            () => Sql(database, OpenCodeGoneRows), Move(database, database + ".away"), () => Damage(database), () => OpenCodeHistoryReader.Scan(agent));
    }

    private const string OpenCodeGoneRows = """
        INSERT INTO session_v2 VALUES('ses_ef18561f8ff0AAAAbbbbCCCCdd','p',NULL,'b','C:/Work/cobalt','Gone session','2.0.23',1791244279000,1791244279100,NULL);
        INSERT INTO session_message VALUES('m2','ses_ef18561f8ff0AAAAbbbbCCCCdd','user',4,0,0,'{"text":"Ask about zephyrgone"}');
        """;


    private Fixture GrokFixture()
    {
        var home = Home("grok");
        var kept = GrokSessionFixture.Create(home, CanonicalGuid.New(), [new GrokFixtureTurn("Ask about anchorkept", "Kept reply.")], workspace: home);
        var gone = GrokSessionFixture.Create(home, CanonicalGuid.New(), [new GrokFixtureTurn("Ask about zephyrgone", "Gone reply.")], workspace: home);
        _grok.Add(kept); _grok.Add(gone);
        var agent = new AgentDefinition("grok", "Grok", "grok", [], home);
        var sessions = GrokHistoryReader.SessionsFolder(home);
        var aside = Path.Combine(_root, "aside-" + gone.SessionId);
        return new(agent, kept.SessionId, gone.SessionId, "zephyrgone", Move(gone.Folder, aside), Move(aside, gone.Folder),
            Move(sessions, sessions + "-away"), () => DenyListing(sessions), () => GrokHistoryReader.Scan(agent));
    }

    private static void Sql(string database, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>A database file that is no longer one: SQLite refuses it as it would a damaged or partly written file.</summary>
    private static void Damage(string database) => File.WriteAllBytes(database, System.Text.Encoding.ASCII.GetBytes(new string('x', 4096)));

    /// <summary>Refuses the current user a listing of <paramref name="folder"/> until the test ends, as a folder of another account would.</summary>
    private void DenyListing(string folder)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var rule = Deny(folder);
        _cleanup.Insert(0, () => { if (OperatingSystem.IsWindows()) Allow(folder, rule); });
    }

    [SupportedOSPlatform("windows")]
    private static FileSystemAccessRule Deny(string folder)
    {
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl();
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        security.AddAccessRule(rule);
        info.SetAccessControl(security);
        return rule;
    }

    [SupportedOSPlatform("windows")]
    private static void Allow(string folder, FileSystemAccessRule rule)
    {
        var info = new DirectoryInfo(folder);
        if (!info.Exists) return;
        var security = info.GetAccessControl();
        security.RemoveAccessRule(rule);
        info.SetAccessControl(security);
    }

    /// <summary>Every conversation pinned, so a complete scan keeps and marks each it finds gone (option 1's pinned path).</summary>
    private static bool AllPinned(string key) => true;

    /// <summary>The indexer with every conversation pinned: the tests of the removed-in-agent mark itself.</summary>
    private static HistoryIndexer Pinning(ConversationCatalog catalog) => new(catalog) { Pinned = AllPinned };

    private static IReadOnlyList<string> RemovedKeys(ConversationCatalog catalog) => catalog.RemovedEntries().Select(entry => entry.Key).ToList();

    /// <summary>Deletes <paramref name="keys"/> as Remove from SicTerm would, each with its mark as it stands now (an unmarked one with a mark it does not carry).</summary>
    private static IReadOnlyList<string> Delete(ConversationCatalog catalog, params string[] keys) =>
        catalog.DeleteRemoved(keys.Select(key => ConversationCatalog.RemovedEntry.Of(catalog.GetHeader(key)) ?? new(key, 1)).ToList()).Deleted;

    private static void Imported(ConversationCatalog catalog, Fixture fixture)
    {
        Assert.False(Assert.IsType<Conversation>(catalog.GetHeader(fixture.KeptKey)).RemovedInAgent);
        Assert.False(Assert.IsType<Conversation>(catalog.GetHeader(fixture.GoneKey)).RemovedInAgent);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void CompleteScan_KeepsAPinnedGoneConversationMarked_WithItsTextSearchAndPreview(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        Assert.Equal(0, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        Imported(catalog, fixture);
        Assert.True(fixture.Scan().IsComplete);
        Assert.True(fixture.Scan().Holds(fixture.Gone, catalog.GetHeader(fixture.GoneKey)!.SourcePath));

        fixture.Delete();
        var scan = fixture.Scan();
        Assert.Equal(ScanCompleteness.Complete, scan.Completeness);
        Assert.False(scan.Holds(fixture.Gone, catalog.GetHeader(fixture.GoneKey)!.SourcePath));
        var result = indexer.Refresh([fixture.Agent]);
        Assert.Equal(1, result.MarkedRemoved);
        var gone = Assert.IsType<Conversation>(catalog.Get(fixture.GoneKey));
        Assert.True(gone.RemovedInAgent);
        Assert.Contains(fixture.GoneWord, gone.Body);
        Assert.Contains(fixture.GoneWord, catalog.GetBodyStart(fixture.GoneKey, 4096)!.Text);
        Assert.False(catalog.GetHeader(fixture.KeptKey)!.RemovedInAgent);
        Assert.Contains(catalog.Search(fixture.GoneWord), item => item.Key == fixture.GoneKey && item.RemovedInAgent);
        Assert.Contains(catalog.Find([fixture.GoneKey]), item => item.RemovedInAgent);
        Assert.Equal([fixture.GoneKey], RemovedKeys(catalog));
        Assert.Single(catalog.RemovedEntries());
        Assert.Empty(catalog.RemovedEntries([fixture.Agent.Id]));
        // Not resumable, and nothing started in its place by itself.
        Assert.Equal(ResumeVerdict.RemovedInAgent, ResumeSource.Check(fixture.Agent, gone, fixture.Gone));
        Assert.Equal(ResumeSource.RemovedInAgentText, ResumeSource.Describe(ResumeVerdict.RemovedInAgent));
        // The mark stands: a later refresh, and one by a new indexer with nothing in memory, mark nothing more and clear nothing.
        Assert.Equal(0, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        var fresh = Pinning(catalog).Refresh([fixture.Agent]);
        Assert.Equal(0, fresh.MarkedRemoved);
        Assert.Equal(0, fresh.Restored);
        Assert.True(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
    }

    public static TheoryData<string, bool> AgentsPinnedOrNot
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var agent in new[] { "claude", "codex", "agy", "opencode", "grok" }) { data.Add(agent, false); data.Add(agent, true); }
            return data;
        }
    }

    /// <summary>Import fingerprints still kept for the fixture's gone conversation: written for it, or naming its session or transcript.</summary>
    private static long Residue(ConversationCatalog catalog, Fixture fixture) =>
        Rows(catalog, "SELECT count(*) FROM sources WHERE conversation='" + fixture.GoneKey + "' OR instr(source,'" + fixture.Gone + "')>0");

    /// <summary>The search index agrees with its table to the row (FTS5's integrity check throws otherwise).</summary>
    private static void AssertSearchIndexIntact(ConversationCatalog catalog)
    {
        using var connection = Open(catalog);
        using var check = connection.CreateCommand();
        check.CommandText = "INSERT INTO conversation_search(conversation_search, rank) VALUES('integrity-check', 1);";
        check.ExecuteNonQuery();
    }

    /// <summary>The fixture's gone conversation is out of the catalog with nothing of it left, and recorded as deleted; the kept one is as it was.</summary>
    private static void AssertDropped(ConversationCatalog catalog, Fixture fixture)
    {
        Assert.Null(catalog.Get(fixture.GoneKey));
        Assert.Empty(catalog.Find([fixture.GoneKey]));
        Assert.Empty(catalog.Search(fixture.GoneWord));
        Assert.Equal(0, SearchRows(catalog, fixture.GoneWord));
        Assert.Equal(0, Residue(catalog, fixture));
        Assert.Equal(fixture.GoneKey, Assert.Single(catalog.DeletedKeys([fixture.GoneKey, fixture.KeptKey])));
        Assert.Empty(RemovedKeys(catalog));
        Assert.False(Assert.IsType<Conversation>(catalog.GetHeader(fixture.KeptKey)).RemovedInAgent);
        Assert.Equal(1, Rows(catalog, "SELECT count(*) FROM conversations"));
        AssertSearchIndexIntact(catalog);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void CompleteScan_DropsAnUnpinnedGoneConversation_WithNoResidue_AndItsReturnImportsItAgain(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        Assert.Empty(indexer.Refresh([fixture.Agent]).Dropped ?? []);
        Imported(catalog, fixture);
        Assert.True(Residue(catalog, fixture) > 0, "The gone conversation's import fingerprint was not recorded.");

        fixture.Delete();
        var result = indexer.Refresh([fixture.Agent]);
        Assert.Equal(0, result.MarkedRemoved);
        Assert.Equal(fixture.GoneKey, Assert.Single(result.Dropped ?? []));
        AssertDropped(catalog, fixture);
        // Dropped once: a later refresh, and one by a new indexer with nothing in memory, drop and mark nothing more.
        Assert.Empty(indexer.Refresh([fixture.Agent]).Dropped ?? []);
        var fresh = new HistoryIndexer(catalog).Refresh([fixture.Agent]);
        Assert.Empty(fresh.Dropped ?? []);
        Assert.Equal(0, fresh.MarkedRemoved);
        AssertDropped(catalog, fixture);

        // Back in its agent: imported again, no longer recorded as deleted, and resumable.
        fixture.Restore();
        var back = indexer.Refresh([fixture.Agent]);
        Assert.True(back.Imported >= 1, "The returned source was passed over as already known.");
        var entry = Assert.IsType<Conversation>(catalog.Get(fixture.GoneKey));
        Assert.False(entry.RemovedInAgent);
        Assert.Contains(fixture.GoneWord, entry.Body);
        Assert.Empty(catalog.DeletedKeys([fixture.GoneKey]));
        Assert.Equal(1, SearchRows(catalog, fixture.GoneWord));
        Assert.NotEqual(ResumeVerdict.RemovedInAgent, ResumeSource.Check(fixture.Agent, entry, fixture.Gone));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void APinnedGoneConversation_StaysMarkedUntilExplicitRemoval(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var pins = new HashSet<string>(StringComparer.Ordinal) { fixture.GoneKey };
        var indexer = new HistoryIndexer(catalog) { Pinned = pins.Contains };
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        var marked = indexer.Refresh([fixture.Agent]);
        Assert.Equal(1, marked.MarkedRemoved);
        Assert.Empty(marked.Dropped ?? []);
        Assert.True(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
        Assert.Contains(catalog.Search(fixture.GoneWord), item => item.Key == fixture.GoneKey && item.RemovedInAgent);
        Assert.Equal(ResumeVerdict.RemovedInAgent, ResumeSource.Check(fixture.Agent, catalog.GetHeader(fixture.GoneKey), fixture.Gone));
        // Pinned, it stays through every complete scan.
        Assert.Empty(indexer.Refresh([fixture.Agent]).Dropped ?? []);
        Assert.True(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
        // Losing the pin alone never authorizes deletion. A confirmed removal uses the current mark.
        pins.Clear();
        Assert.Empty(indexer.Refresh([fixture.Agent]).Dropped ?? []);
        Assert.False(Assert.Single(catalog.RemovedEntries()).NeedsReview);
        var removal = RemovedConversations.Remove(catalog, catalog.RemovedEntries(), [fixture.Agent], pins.Contains);
        Assert.Equal(fixture.GoneKey, Assert.Single(removal.Deleted));
        indexer.Forget(removal.ForgottenSources);
        AssertDropped(catalog, fixture);
        // Back in its agent: imported again.
        fixture.Restore();
        Assert.True(indexer.Refresh([fixture.Agent]).Imported >= 1, "The returned source was passed over as already known.");
        Assert.False(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
        Assert.Empty(catalog.DeletedKeys([fixture.GoneKey]));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void PinnedTabAloneProtectsConversationEvenAfterRestart(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var pane = new SavedPane("p", agentId, "Saved", _root, fixture.Agent.HistoryDirectory, SessionId: fixture.Gone);
        var group = new SavedTab("g", "Pinned", [pane, new SavedPane("s", "shell", "Shell", _root, "")]);
        var pins = RemovedConversations.ProtectedKeys([], [group]);
        var indexer = new HistoryIndexer(catalog) { Pinned = pins.Contains };
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        Assert.False(Assert.Single(catalog.RemovedEntries()).NeedsReview);
        Assert.Empty(RemovedConversations.Remove(catalog, catalog.RemovedEntries(), [fixture.Agent], pins.Contains).Deleted);
        // A layout edit alone cannot silently discard the mark either.
        Assert.Empty(new HistoryIndexer(new ConversationCatalog(catalog.DatabasePath)).Refresh([fixture.Agent]).Dropped ?? []);
        Assert.True(Assert.Single(catalog.Search(fixture.GoneWord)).RemovedInAgent);
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(5, 4, false)]
    [InlineData(10, 5, false)]
    [InlineData(9, 5, true)]
    [InlineData(10, 6, true)]
    public void GuardCountsOnlyLiveUnpinnedRowsOfThisHome(int count, int missing, bool guarded)
    {
        var catalog = Catalog();
        var home = Home("claude");
        Conversation Row(int id) => new("claude", id.ToString(), "Session", _root, DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, Path.Combine(home, id + ".jsonl"), home, "savedtext");
        foreach (var id in Enumerable.Range(0, count + 2)) catalog.Upsert(Row(id));
        catalog.Upsert(Row(99) with { HistoryDirectory = Home("other") });
        // One old mark and a live pin are both outside the denominator.
        catalog.ApplyScan("claude", home, HistoryScan.Complete(Enumerable.Range(0, count + 1).Select(i => i.ToString())), pinned: AllPinned);
        var live = Enumerable.Range(missing, count - missing).Select(i => i.ToString()).ToList();
        if (count > 1) live.Add(count.ToString());
        var applied = catalog.ApplyScan("claude", home, HistoryScan.Complete(live), pinned: key => key == Row(count).Key);
        var notice = RemovedConversations.PendingReview(catalog.RemovedEntries(), new HashSet<string>());
        Assert.Equal(guarded ? missing : 0, notice.Count);
        Assert.Equal(guarded ? 0 : missing, applied.Dropped.Count);
        Assert.False(catalog.GetHeader(Row(99).Key)!.RemovedInAgent);
        AssertSearchIndexIntact(catalog);
    }

    [Fact]
    public void EmptyHomeKeepPersistsAndDoesNotSilenceALaterLoss()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        File.Delete(TranscriptOf(fixture.Agent, fixture.Kept));
        Assert.Equal(2, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        var first = catalog.RemovedEntries();
        Assert.All(first, entry => Assert.True(entry.NeedsReview));
        catalog.KeepRemoved(first);
        catalog = new ConversationCatalog(catalog.DatabasePath);
        indexer = new HistoryIndexer(catalog);
        Assert.Empty(indexer.Refresh([fixture.Agent]).Dropped ?? []);
        Assert.Equal(2, catalog.RemovedEntries().Count);
        Assert.All(catalog.RemovedEntries(), entry => Assert.False(entry.NeedsReview));
        Assert.True(Assert.Single(catalog.Search(fixture.GoneWord)).RemovedInAgent);
        fixture.Restore();
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        indexer.Refresh([fixture.Agent]);
        catalog.KeepRemoved(first);
        var review = RemovedConversations.PendingReview(catalog.RemovedEntries(), new HashSet<string>());
        Assert.Equal(fixture.GoneKey, Assert.Single(review).Key);
        Assert.Equal([fixture.GoneKey], RemovedConversations.Remove(catalog, review, [fixture.Agent]).Deleted);
        Assert.Equal(fixture.KeptKey, Assert.Single(catalog.RemovedEntries()).Key);
    }

    [Fact]
    public void RemoveAllRechecksPinsTakenAfterTheNotice()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        File.Delete(TranscriptOf(fixture.Agent, fixture.Kept));
        indexer.Refresh([fixture.Agent]);
        var shown = catalog.RemovedEntries();
        var group = new SavedTab("g", "Pinned", [new SavedPane("p", "claude", "Saved", _root, _root, SessionId: fixture.Kept)]);
        var pins = RemovedConversations.ProtectedKeys([fixture.GoneKey], [group]);
        Assert.Empty(RemovedConversations.PendingReview(shown, pins));
        Assert.Empty(RemovedConversations.Remove(catalog, shown, [fixture.Agent], pins.Contains).Deleted);
        pins = RemovedConversations.ProtectedKeys([], [group]);
        var result = RemovedConversations.Remove(catalog, shown, [fixture.Agent], pins.Contains);
        Assert.Equal([fixture.GoneKey], result.Deleted);
        Assert.Equal([fixture.KeptKey], result.Kept);
        Assert.True(catalog.GetHeader(fixture.KeptKey)!.RemovedInAgent);
    }

    [Theory]
    [MemberData(nameof(AgentsPinnedOrNot))]
    public void AScanThatIsNotComplete_NeitherDropsNorMarks_PinnedOrNot(string agentId, bool pinned)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog) { Pinned = _ => pinned };
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        void NothingChanged(IndexResult result)
        {
            Assert.Equal(0, result.MarkedRemoved);
            Assert.Empty(result.Dropped ?? []);
            Imported(catalog, fixture);
            Assert.Empty(catalog.DeletedKeys([fixture.GoneKey, fixture.KeptKey]));
            Assert.Equal(1, SearchRows(catalog, fixture.GoneWord));
        }
        // Switched off (or undecided), the agent is not read.
        NothingChanged(indexer.Refresh([]));
        // Its history away whole.
        fixture.MakeUnavailable();
        Assert.Equal(ScanCompleteness.Unavailable, fixture.Scan().Completeness);
        NothingChanged(indexer.Refresh([fixture.Agent]));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void HistoryThatIsNotThere_MarksNothing(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        fixture.MakeUnavailable();
        Assert.Equal(ScanCompleteness.Unavailable, fixture.Scan().Completeness);
        Assert.True(fixture.Scan().Holds(fixture.Gone, null));
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Imported(catalog, fixture);
        Assert.Empty(RemovedKeys(catalog));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void HistoryThatCannotBeReadInFull_MarksNothing(string agentId)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        fixture.MakeUnreadable();
        Assert.Equal(ScanCompleteness.Incomplete, fixture.Scan().Completeness);
        Assert.NotNull(fixture.Scan().Reason);
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Imported(catalog, fixture);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnAgentNotRead_MarksNothing(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        // Switched off (or undecided) in Settings, an agent is not handed to the refresh; another agent's refresh says nothing of it.
        var other = new AgentDefinition("claude", "Claude Code", "claude", [], Home("other"));
        AssertNothingJudged(indexer.Refresh(fixture.Agent.Id == "claude" ? [] : [other]), catalog, fixture);
        Imported(catalog, fixture);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AConversationFoundBack_IsUnmarkedAndResumableAgain(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        fixture.Restore();
        var back = indexer.Refresh([fixture.Agent]);
        // Its fingerprint went with the mark, so the source is read again even though it came back exactly as it was.
        Assert.True(back.Imported >= 1, "The restored source was passed over as already known.");
        var entry = Assert.IsType<Conversation>(catalog.Get(fixture.GoneKey));
        Assert.False(entry.RemovedInAgent);
        Assert.Contains(fixture.GoneWord, entry.Body);
        Assert.Empty(RemovedKeys(catalog));
        Assert.NotEqual(ResumeVerdict.RemovedInAgent, ResumeSource.Check(fixture.Agent, entry, fixture.Gone));
    }

    [Fact]
    public void ALockedDatabase_IsAnIncompleteScan()
    {
        var fixture = OpenCodeFixture();
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        var database = Path.Combine(fixture.Agent.HistoryDirectory, OpenCodeHistoryReader.DatabaseName);
        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        writer.Open();
        using (var begin = writer.CreateCommand()) { begin.CommandText = "BEGIN EXCLUSIVE;"; begin.ExecuteNonQuery(); }
        Assert.Equal(ScanCompleteness.Incomplete, fixture.Scan().Completeness);
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Imported(catalog, fixture);
    }

    [Fact]
    public void GrokSessionThatCannotBeReadThisTime_IsHeld_NeverMarked()
    {
        var fixture = GrokFixture();
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        // The session's folder is there with its database damaged: Grok's own read says Unavailable, which is never missing.
        var database = GrokHistoryReader.DatabasePath(fixture.Agent.HistoryDirectory, fixture.Gone)!;
        foreach (var file in new[] { database, database + "-wal", database + "-shm" }) if (File.Exists(file)) File.Delete(file);
        Damage(database);
        GrokHistoryReader.ForgetUnder(fixture.Agent.HistoryDirectory);
        Assert.Equal(GrokReadStatus.Unavailable, GrokHistoryReader.Read(fixture.Agent.HistoryDirectory, fixture.Gone).Status);
        var scan = GrokHistoryReader.Scan(fixture.Agent);
        Assert.True(scan.IsComplete);
        Assert.True(scan.Holds(fixture.Gone, null));
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Imported(catalog, fixture);
        // A catalog-held Grok session is still answered Unavailable, not missing, by the resume check.
        Assert.Equal(ResumeVerdict.Unavailable, GrokHistoryReader.Check(fixture.Agent, fixture.Gone, known: true));
    }

    [Fact]
    public void AgyConversationWhoseTranscriptAloneIsGone_IsMarked()
    {
        var fixture = AgyFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        File.Delete(AgyHistoryReader.TranscriptPath(fixture.Agent, fixture.Gone));
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        Assert.True(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
        Assert.False(catalog.GetHeader(fixture.KeptKey)!.RemovedInAgent);
    }

    [Fact]
    public void ACodexThreadArchived_IsHeld_NeverMarked()
    {
        var fixture = CodexFixture();
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        // Codex moves an archived thread's rollout from sessions to archived_sessions.
        var rollout = catalog.GetHeader(fixture.GoneKey)!.SourcePath;
        var archived = Directory.CreateDirectory(Path.Combine(fixture.Agent.HistoryDirectory, "archived_sessions", "2026", "12", "21")).FullName;
        File.Move(rollout, Path.Combine(archived, Path.GetFileName(rollout)));
        Assert.True(fixture.Scan().IsComplete);
        Assert.True(fixture.Scan().Holds(fixture.Gone, rollout));
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Imported(catalog, fixture);
        // Unreadable, the archive makes the scan incomplete rather than leave its threads to be taken for removed.
        if (!OperatingSystem.IsWindows()) return;
        DenyListing(archived);
        Assert.Equal(ScanCompleteness.Incomplete, fixture.Scan().Completeness);
    }

    [Fact]
    public void ACompleteScan_JudgesOnlyItsOwnHome()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        Pinning(catalog).Refresh([fixture.Agent]);
        // The same agent with another home (a profile, a fixture) holds neither conversation: they are not its to judge.
        var elsewhere = fixture.Agent with { HistoryDirectory = Home("claude-elsewhere") };
        Directory.CreateDirectory(Path.Combine(elsewhere.HistoryDirectory, "projects"));
        Assert.True(TranscriptScan.Scan(elsewhere).IsComplete);
        // Nothing pinned, so a conversation it judged gone would be dropped: none is.
        var elsewhereRefresh = new HistoryIndexer(catalog).Refresh([elsewhere]);
        Assert.Equal(0, elsewhereRefresh.MarkedRemoved);
        Assert.Empty(elsewhereRefresh.Dropped ?? []);
        Assert.Same(ConversationCatalog.ScanApplied.None, catalog.ApplyScan("claude", elsewhere.HistoryDirectory, HistoryScan.Complete([])));
        // Nor is another agent's catalog entry, whatever its home.
        Assert.Same(ConversationCatalog.ScanApplied.None, catalog.ApplyScan("codex", fixture.Agent.HistoryDirectory, HistoryScan.Complete([])));
        Imported(catalog, fixture);
    }

    [Fact]
    public void AScanThatIsNotComplete_ChangesNoMarkEitherWay()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        Pinning(catalog).Refresh([fixture.Agent]);
        var home = fixture.Agent.HistoryDirectory;
        Assert.Same(ConversationCatalog.ScanApplied.None, catalog.ApplyScan("claude", home, HistoryScan.Incomplete("a folder was refused")));
        Assert.Same(ConversationCatalog.ScanApplied.None, catalog.ApplyScan("claude", home, HistoryScan.Unavailable("no home")));
        Imported(catalog, fixture);
        Assert.Equal([fixture.GoneKey], catalog.ApplyScan("claude", home, HistoryScan.Complete([fixture.Kept]), pinned: AllPinned).Marked);
        // An incomplete scan does not clear the mark either: only a complete one that holds the conversation does.
        Assert.Same(ConversationCatalog.ScanApplied.None, catalog.ApplyScan("claude", home, HistoryScan.Incomplete("a folder was refused")));
        Assert.True(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
        Assert.Equal([fixture.GoneKey], catalog.ApplyScan("claude", home, HistoryScan.Complete([fixture.Kept, fixture.Gone]), pinned: AllPinned).Restored);
        Assert.False(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
    }

    [Fact]
    public void ASingleConversationWritten_ClearsItsOwnMarkAndNoOther()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        Pinning(catalog).Refresh([fixture.Agent]);
        catalog.ApplyScan("claude", fixture.Agent.HistoryDirectory, HistoryScan.Complete([]), pinned: AllPinned);
        Assert.Equal(2, RemovedKeys(catalog).Count);
        // A scoped import (one session written, as a new pane's is) says nothing of the others.
        catalog.Upsert(catalog.Get(fixture.KeptKey)!);
        Assert.False(catalog.GetHeader(fixture.KeptKey)!.RemovedInAgent);
        Assert.True(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
    }

    [Fact]
    public void RemoveFromSicTerm_DeletesTheMarkedConversationWithItsTextAndSearchEntries_AndNothingElse()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        // A conversation its agent still holds is never deleted.
        Assert.Empty(Delete(catalog, fixture.KeptKey, fixture.GoneKey));
        fixture.Delete();
        indexer.Refresh([fixture.Agent]);
        Assert.Equal(1, SearchRows(catalog, fixture.GoneWord));
        Assert.Equal([fixture.GoneKey], Delete(catalog, fixture.GoneKey, fixture.KeptKey, "claude:not-there"));
        Assert.Null(catalog.Get(fixture.GoneKey));
        Assert.Empty(catalog.Search(fixture.GoneWord));
        Assert.Equal(0, SearchRows(catalog, fixture.GoneWord));
        Assert.Equal(0, Rows(catalog, "SELECT count(*) FROM conversations WHERE body LIKE '%zephyrgone%'"));
        Assert.Equal(0, Rows(catalog, "SELECT count(*) FROM sources WHERE source LIKE '%" + fixture.Gone + "%'"));
        Assert.Single(catalog.Search("anchorkept"));
        Assert.Equal(1, SearchRows(catalog, "anchorkept"));
        Assert.False(catalog.GetHeader(fixture.KeptKey)!.RemovedInAgent);
        Assert.Empty(RemovedKeys(catalog));
        // Gone from its agent and from SicTerm: a refresh does not bring it back.
        Assert.Equal(0, indexer.Refresh([fixture.Agent]).Imported);
        Assert.Null(catalog.GetHeader(fixture.GoneKey));
        // Should its agent hold it again, it is imported again as any new conversation.
        fixture.Restore();
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).Imported);
        Assert.False(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
    }

    [Fact]
    public void RemoveFromSicTerm_OfSeveral_DeletesOnlyTheMarkedConversations()
    {
        var claude = ClaudeFixture();
        var openCode = OpenCodeFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([claude.Agent, openCode.Agent]);
        claude.Delete();
        openCode.Delete();
        Assert.Equal(2, indexer.Refresh([claude.Agent, openCode.Agent]).MarkedRemoved);
        var marked = RemovedKeys(catalog);
        Assert.Equal(2, marked.Count);
        Assert.Equal(2, catalog.RemovedEntries().Count);
        Assert.Equal(2, SearchRows(catalog, "zephyrgone"));
        Assert.Equal(marked.Order(), Delete(catalog, [.. marked]).Order());
        Assert.Empty(catalog.RemovedEntries());
        Assert.Equal(0, SearchRows(catalog, "zephyrgone"));
        Assert.Empty(catalog.Search("zephyrgone"));
        Assert.Equal(2, catalog.Count());
        Assert.Equal(2, catalog.Search("anchorkept").Count);
        Assert.Equal(2, SearchRows(catalog, "anchorkept"));
        Assert.Equal(0, Rows(catalog, "SELECT count(*) FROM conversations WHERE removed <> 0"));
        // The FTS index agrees with its table to the row.
        using var connection = Open(catalog);
        using var check = connection.CreateCommand();
        check.CommandText = "INSERT INTO conversation_search(conversation_search, rank) VALUES('integrity-check', 1);";
        check.ExecuteNonQuery();
    }

    /// <summary>The catalog as its first version made it: no removed column, an update trigger on every column, sources without owners.</summary>
    private const string Version1Schema = """
            CREATE TABLE conversations (
                id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE, agent TEXT NOT NULL, title TEXT NOT NULL,
                folder TEXT NOT NULL, updated INTEGER NOT NULL, data TEXT NOT NULL, body TEXT NOT NULL);
            CREATE INDEX conversations_updated ON conversations(updated DESC, key);
            CREATE INDEX conversations_agent_updated ON conversations(agent, updated DESC, key);
            CREATE VIRTUAL TABLE conversation_search USING fts5(title, body, folder, content='conversations', content_rowid='id');
            CREATE TRIGGER conversations_search_insert AFTER INSERT ON conversations BEGIN
                INSERT INTO conversation_search(rowid,title,body,folder) VALUES (new.id,new.title,new.body,new.folder);
            END;
            CREATE TRIGGER conversations_search_delete AFTER DELETE ON conversations BEGIN
                INSERT INTO conversation_search(conversation_search,rowid,title,body,folder) VALUES ('delete',old.id,old.title,old.body,old.folder);
            END;
            CREATE TRIGGER conversations_search_update AFTER UPDATE ON conversations BEGIN
                INSERT INTO conversation_search(conversation_search,rowid,title,body,folder) VALUES ('delete',old.id,old.title,old.body,old.folder);
                INSERT INTO conversation_search(rowid,title,body,folder) VALUES (new.id,new.title,new.body,new.folder);
            END;
            CREATE TABLE sources (source TEXT PRIMARY KEY, fingerprint TEXT NOT NULL);
            PRAGMA user_version=1;
            """;

    [Fact]
    public void ASecondCatalogBuild_UpgradesAVersion1CatalogInPlace()
    {
        var path = Path.Combine(_root, "v1.db");
        Sql(path, Version1Schema);
        var home = Path.Combine(_root, "v1-home");
        var stored = new Conversation("claude", "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11", "Old conversation", @"C:\Work", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            Path.Combine(home, "projects", "p", "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11.jsonl"), home, "");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO conversations(key,agent,title,folder,updated,data,body) VALUES($key,'claude','Old conversation','C:\\Work',0,$data,'You\nAsk about lanternold');" +
                "INSERT INTO sources VALUES('claude|' || $source, '7:1:1');";
            insert.Parameters.AddWithValue("$key", stored.Key);
            insert.Parameters.AddWithValue("$data", JsonSerializer.Serialize(stored));
            insert.Parameters.AddWithValue("$source", stored.SourcePath);
            insert.ExecuteNonQuery();
        }
        var catalog = new ConversationCatalog(path);
        Assert.Equal(5, Rows(catalog, "PRAGMA user_version"));
        // Its transcript's fingerprint is owned by the conversation whose source it is.
        Assert.Equal(1, Rows(catalog, "SELECT count(*) FROM sources WHERE conversation='" + stored.Key + "'"));
        Assert.Equal(1, Rows(catalog, "SELECT count(*) FROM pragma_table_info('conversations') WHERE name='removed'"));
        Assert.Equal(1, Rows(catalog, "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='conversations_search_update' AND sql LIKE '%UPDATE OF title,body,folder%'"));
        var kept = Assert.IsType<Conversation>(catalog.Get(stored.Key));
        Assert.False(kept.RemovedInAgent);
        Assert.Equal("You\nAsk about lanternold", kept.Body);
        Assert.Single(catalog.Search("lanternold"));
        Assert.Single(catalog.Fingerprints());
        // A partial scan and restart do not spend the upgrade guard. A single loss in a nonempty home is held.
        catalog.ApplyScan("claude", home, HistoryScan.Incomplete("busy"));
        catalog = new ConversationCatalog(path);
        var applied = catalog.ApplyScan("claude", home, HistoryScan.Complete(["another"]));
        Assert.True(Assert.Single(catalog.RemovedEntries()).NeedsReview);
        Assert.Equal([stored.Key], applied.Marked);
        Assert.Equal(["claude|" + stored.SourcePath], applied.ForgottenSources);
        Assert.Empty(catalog.Fingerprints());
        Assert.True(Assert.Single(catalog.Search("lanternold")).RemovedInAgent);
        Assert.Equal([stored.Key], Delete(catalog, stored.Key));
        Assert.Equal(0, SearchRows(catalog, "lanternold"));
        catalog.Upsert(stored);
        Assert.Equal([stored.Key], catalog.ApplyScan("claude", home, HistoryScan.Complete(["another"])).Dropped);
        // Opened again, a version-5 catalog is left as it is, its table of deleted conversations there.
        Assert.Equal(5, Rows(new ConversationCatalog(path), "PRAGMA user_version"));
        Assert.Equal(1, Rows(catalog, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='deleted_conversations'"));
    }

    [Fact]
    public void MarkingARow_DoesNotIndexItsTextAgain()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        Pinning(catalog).Refresh([fixture.Agent]);
        var before = Rows(catalog, "SELECT count(*) FROM conversation_search_data");
        catalog.ApplyScan("claude", fixture.Agent.HistoryDirectory, HistoryScan.Complete([fixture.Kept]), pinned: AllPinned);
        Assert.Equal(before, Rows(catalog, "SELECT count(*) FROM conversation_search_data"));
        Assert.Equal(1, SearchRows(catalog, fixture.GoneWord));
    }

    [Fact]
    public void AMarkedConversation_IsNeverResumedNorReplacedByItself()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        Pinning(catalog).Refresh([fixture.Agent]);
        catalog.ApplyScan("claude", fixture.Agent.HistoryDirectory, HistoryScan.Complete([fixture.Kept]), pinned: AllPinned);
        var entry = catalog.GetHeader(fixture.GoneKey)!;
        // Its transcript is still there (the scan is what decides): the mark alone keeps it from resuming.
        Assert.Equal(ResumeVerdict.RemovedInAgent, ResumeSource.Check(fixture.Agent, entry, fixture.Gone));
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(fixture.Agent, catalog.GetHeader(fixture.KeptKey), fixture.Kept));
        var pane = new SavedPane("p", "claude", "Gone", fixture.Agent.HistoryDirectory, fixture.Agent.HistoryDirectory, fixture.Gone);
        Assert.False(FreshStart.Replaces(pane, ResumeVerdict.RemovedInAgent));
        Assert.False(FreshStart.Replaces(pane with { Unsaved = true }, ResumeVerdict.RemovedInAgent));
        // Its placeholder offers Start new session here, as for any history that is missing.
        Assert.True(FreshStart.Offered(pane, historyMissing: true));
    }

    [Fact]
    public void SicSearchAndShow_ReadAMarkedConversation_AndNothingAfterItIsRemoved()
    {
        var data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        var catalog = new ConversationCatalog(Path.Combine(data, "catalog.db"));
        var fixture = ClaudeFixture();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        indexer.Refresh([fixture.Agent]);
        var found = SicCommands.Local(SicCommands.Search, new JsonObject { ["query"] = fixture.GoneWord }, data)["results"]!.AsArray();
        var hit = Assert.Single(found)!.AsObject();
        Assert.Equal(fixture.GoneKey, hit["key"]!.GetValue<string>());
        Assert.True(hit["removed_in_agent"]!.GetValue<bool>());
        var shown = SicCommands.Local(SicCommands.Show, new JsonObject { ["key"] = fixture.GoneKey }, data).AsObject();
        Assert.True(shown["removed_in_agent"]!.GetValue<bool>());
        Assert.Contains(fixture.GoneWord, shown["end"]!.GetValue<string>());
        var kept = SicCommands.Local(SicCommands.Show, new JsonObject { ["key"] = fixture.KeptKey }, data).AsObject();
        Assert.False(kept["removed_in_agent"]!.GetValue<bool>());

        Assert.Single(Delete(catalog, [.. RemovedKeys(catalog)]));
        Assert.Empty(SicCommands.Local(SicCommands.Search, new JsonObject { ["query"] = fixture.GoneWord }, data)["results"]!.AsArray());
        Assert.Throws<TeamRefusal>(() => SicCommands.Local(SicCommands.Show, new JsonObject { ["key"] = fixture.GoneKey }, data));
        Assert.Single(SicCommands.Local(SicCommands.Search, new JsonObject { ["query"] = "anchorkept" }, data)["results"]!.AsArray());
    }

    [Fact]
    public void ForgettingARemovedConversation_DropsItsPin_AndItsNameColorAndFolderUnlessAPaneCarriesIt()
    {
        var preferences = new AppPreferences();
        foreach (var key in new[] { "claude:a", "claude:b", "claude:c" })
        {
            preferences.PinnedConversations.Add(key);
            preferences.ConversationNames[key] = "Name " + key;
            preferences.ConversationColors[key] = "123456";
            preferences.ConversationFolders[key] = @"C:\Work";
        }
        Assert.True(RemovedConversations.ForgetMetadata(preferences, ["claude:a", "claude:b"], new HashSet<string>(["claude:b"], StringComparer.Ordinal)));
        Assert.Equal(["claude:c"], preferences.PinnedConversations);
        Assert.Equal(["claude:b", "claude:c"], preferences.ConversationNames.Keys.Order());
        Assert.Equal(["claude:b", "claude:c"], preferences.ConversationColors.Keys.Order());
        Assert.Equal(["claude:b", "claude:c"], preferences.ConversationFolders.Keys.Order());
        Assert.False(RemovedConversations.ForgetMetadata(preferences, ["claude:a"], new HashSet<string>(StringComparer.Ordinal)));
        Assert.Equal("Removed in Grok", RemovedConversations.Label("Grok"));
        Assert.Contains("3 saved conversations", RemovedConversations.ConfirmText(3));
        Assert.Contains("the saved conversation", RemovedConversations.ConfirmText(1));
    }

    // Round 2 (December 21, 2026): a transcript's identity, links along the way, the answer's own mark, every source of a
    // conversation, Resume all's room, the listing cap and the agents a refresh reads.

    private static string Renamed(string agentId, string path) => Path.Combine(Path.GetDirectoryName(path)!,
        agentId == "claude" ? Guid.NewGuid() + ".jsonl" : "rollout-2026-12-21T10-00-00-01a1b990-0000-7000-8000-000000000001.jsonl");

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void ATranscriptMovedUnderAnotherNameAndHeldByAnotherProgram_MarksNothing(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        var original = catalog.GetHeader(fixture.GoneKey)!.SourcePath;
        var moved = Renamed(agentId, original);
        File.Move(original, moved);
        // Held: the import cannot read the id inside it, so the session its old name gave looks gone; nothing is marked.
        using (new FileStream(moved, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var held = indexer.Refresh([fixture.Agent]);
            Assert.True(held.Failed >= 1);
            AssertNothingJudged(held, catalog, fixture);
            Imported(catalog, fixture);
        }
        // Readable again, it is imported as the session inside it, from where it is now, and still nothing is marked.
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Assert.Equal(moved, catalog.GetHeader(fixture.GoneKey)!.SourcePath, ignoreCase: true);
        Imported(catalog, fixture);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void ATranscriptMovedUnderAnotherNameAndDamaged_MarksNothing(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        var original = catalog.GetHeader(fixture.GoneKey)!.SourcePath;
        var moved = Renamed(agentId, original);
        File.Move(original, moved);
        File.WriteAllText(moved, "not a transcript\n{\"half\":");
        var damaged = indexer.Refresh([fixture.Agent]);
        Assert.True(damaged.Failed >= 1);
        AssertNothingJudged(damaged, catalog, fixture);
        Imported(catalog, fixture);
    }

    [Fact]
    public void ATranscriptTheImportPassesOver_MarksNothing()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        var original = catalog.GetHeader(fixture.GoneKey)!.SourcePath;
        var moved = Renamed("claude", original);
        File.Move(original, moved);
        // A system file is passed over by the import, so the session inside it is not known: the scan says nothing.
        File.SetAttributes(moved, FileAttributes.System);
        _cleanup.Add(() => File.SetAttributes(moved, FileAttributes.Normal));
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Imported(catalog, fixture);
        Assert.Equal(ScanCompleteness.Incomplete, TranscriptScan.Scan(fixture.Agent, _ => null).Completeness);
    }

    /// <summary>
    /// Makes <paramref name="link"/> a junction to <paramref name="target"/>, as mklink /J does (no privilege is needed), and takes it
    /// away again (rmdir, which leaves the target alone) before the test's folder is deleted.
    /// </summary>
    private void Junction(string link, string target)
    {
        Cmd("mklink", "/J", link, target);
        _cleanup.Insert(0, () => { if (Directory.Exists(link)) Cmd("rmdir", link); });
    }

    private static void Cmd(params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments.Prepend("/c")) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AHistoryReachedThroughAJunction_IsNeverJudged(string agentId)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        // The home becomes a junction to where its files now are: the same path, reached through a link.
        SqliteConnection.ClearAllPools();
        var home = fixture.Agent.HistoryDirectory;
        var real = home + "-real";
        Directory.Move(home, real);
        Junction(home, real);
        Assert.Equal(ScanCompleteness.Incomplete, fixture.Scan().Completeness);
        Assert.Equal(home, HistoryScan.RedirectedAt(Path.Combine(home, "a", "b.jsonl")), ignoreCase: true);
        // Retargeted (here: its conversation deleted through it), a home reached through a link marks nothing.
        fixture.Delete();
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Imported(catalog, fixture);
    }

    [Fact]
    public void AHomeWhoseFolderAboveIsAJunction_IsNeverJudged()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        // The same home reached through a junction to the folder above it: every folder along the way is looked at.
        var above = Path.Combine(_root, "above-" + Guid.NewGuid().ToString("N")[..6]);
        Junction(above, _root);
        var agent = fixture.Agent with { HistoryDirectory = Path.Combine(above, Path.GetFileName(fixture.Agent.HistoryDirectory)) };
        indexer.Refresh([agent]);
        Assert.Equal(above, HistoryScan.RedirectedAt(agent.HistoryDirectory), ignoreCase: true);
        Assert.Null(HistoryScan.RedirectedAt(fixture.Agent.HistoryDirectory));
        fixture.Delete();
        Assert.Equal(ScanCompleteness.Incomplete, TranscriptScan.Scan(agent).Completeness);
        AssertNothingJudged(indexer.Refresh([agent]), catalog, fixture);
    }

    [Fact]
    public void AnAgyConversationFolderThatIsAJunction_IsHeld()
    {
        var fixture = AgyFixture();
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        // Its folder retargeted to an empty one: the transcript is not seen, but the way to it passes through a link.
        var folder = Path.Combine(fixture.Agent.HistoryDirectory, "brain", fixture.Gone);
        fixture.Delete();
        Junction(folder, Directory.CreateDirectory(Path.Combine(_root, "empty-" + Guid.NewGuid().ToString("N")[..6])).FullName);
        var scan = fixture.Scan();
        Assert.True(scan.IsComplete);
        Assert.True(scan.Holds(fixture.Gone, null));
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Imported(catalog, fixture);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    [InlineData("grok")]
    public void AHistoryPastTheEntryLimit_IsIncomplete(string agentId)
    {
        var fixture = Make(agentId);
        // None allowed: every one of these homes lists at least one entry, the kept conversation, before and after the delete.
        HistoryScan.LimitOverride.Value = 0;
        try
        {
            Assert.Equal(ScanCompleteness.Incomplete, fixture.Scan().Completeness);
            var catalog = Catalog();
            var indexer = new HistoryIndexer(catalog);
            indexer.Refresh([fixture.Agent]);
            fixture.Delete();
            AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        }
        finally { HistoryScan.LimitOverride.Value = null; }
        Assert.True(fixture.Scan().IsComplete);
    }

    [Fact]
    public void TheListing_StopsAtTheLimit()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "many")).FullName;
        for (var index = 0; index < 5; index++) File.WriteAllText(Path.Combine(folder, index + ".txt"), "");
        Assert.Null(HistoryScan.ListUpTo(folder, 3));
        Assert.Null(HistoryScan.ListUpTo(folder, 4));
        Assert.Equal(5, HistoryScan.ListUpTo(folder, 5)!.Count);
    }

    [Fact]
    public void AnAnswerToAnEarlierMark_DeletesNothing()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        indexer.Refresh([fixture.Agent]);
        // The question is asked of the conversation as marked now.
        var asked = catalog.RemovedEntries();
        Assert.Equal([fixture.GoneKey], asked.Select(entry => entry.Key));
        // While it is open the conversation comes back with newer text, and goes again: marked anew, it is not the one asked about.
        fixture.Restore();
        File.AppendAllText(catalog.GetHeader(fixture.GoneKey)!.SourcePath, JsonSerializer.Serialize(new { type = "user", sessionId = fixture.Gone, message = new { role = "user", content = "Newer words" } }) + "\n");
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).Imported);
        fixture.Delete();
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        Assert.NotEqual(asked[0].RemovedTicks, ConversationCatalog.RemovedEntry.Of(catalog.GetHeader(fixture.GoneKey))!.RemovedTicks);
        var removal = RemovedConversations.Remove(catalog, asked, [fixture.Agent]);
        Assert.Empty(removal.Deleted);
        Assert.Equal([fixture.GoneKey], removal.Kept);
        Assert.Contains("Newer words", catalog.Get(fixture.GoneKey)!.Body);
        // An agent not defined is not scanned, so its conversation is kept; asked again as it stands, with its agent, it goes.
        Assert.Empty(RemovedConversations.Remove(catalog, catalog.RemovedEntries(), []).Deleted);
        Assert.Equal([fixture.GoneKey], RemovedConversations.Remove(catalog, catalog.RemovedEntries(), [fixture.Agent]).Deleted);
        Assert.Null(catalog.GetHeader(fixture.GoneKey));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AConversationBackOnDiskBeforeTheAnswer_IsKept(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        var asked = catalog.RemovedEntries();
        // Put back with no refresh between the question and the answer: the scan made right before the delete finds it.
        fixture.Restore();
        var removal = RemovedConversations.Remove(catalog, asked, [fixture.Agent]);
        Assert.Empty(removal.Deleted);
        Assert.Equal([fixture.GoneKey], removal.Kept);
        Assert.NotNull(catalog.GetHeader(fixture.GoneKey));
        Assert.Equal(1, SearchRows(catalog, fixture.GoneWord));
        Assert.Contains("came back", RemovedConversations.KeptText(1));
        indexer.Refresh([fixture.Agent]);
        Imported(catalog, fixture);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATranscriptPutBackWhereItWasBeforeItMoved_IsImportedFromThere(bool deletedFromSicTerm)
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        // Read at A, then moved to B and read there; then gone from B, and marked.
        var at = catalog.GetHeader(fixture.GoneKey)!.SourcePath;
        var bytes = File.ReadAllBytes(at);
        var written = File.GetLastWriteTimeUtc(at);
        var moved = Renamed("claude", at);
        File.Move(at, moved);
        indexer.Refresh([fixture.Agent]);
        Assert.Equal(moved, catalog.GetHeader(fixture.GoneKey)!.SourcePath, ignoreCase: true);
        File.Delete(moved);
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        // Every source it was read from was forgotten with the mark, A included.
        Assert.Equal(0, Rows(catalog, "SELECT count(*) FROM sources WHERE conversation='" + fixture.GoneKey + "'"));
        if (deletedFromSicTerm)
        {
            var removal = RemovedConversations.Remove(catalog, catalog.RemovedEntries(), [fixture.Agent]);
            Assert.Equal([fixture.GoneKey], removal.Deleted);
            indexer.Forget(removal.ForgottenSources);
        }
        // Put back at A exactly as it was there: imported again, from A, and resumable.
        File.WriteAllBytes(at, bytes);
        File.SetLastWriteTimeUtc(at, written);
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).Imported);
        var back = catalog.GetHeader(fixture.GoneKey)!;
        Assert.False(back.RemovedInAgent);
        Assert.Equal(at, back.SourcePath, ignoreCase: true);
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(fixture.Agent, back, fixture.Gone));
    }

    [Fact]
    public void ResumeAll_GivesNoRoomToAConversationRemovedInItsAgent()
    {
        // Two slots left: the panes that can resume take them, the removed ones are counted and not tried.
        var plan = ResumeAll.Plan([[PaneStartState.NotResumable, PaneStartState.NotResumable, PaneStartState.Resumable], [PaneStartState.NotResumable, PaneStartState.Resumable]],
            selectedTab: 0, live: ResumeAll.LiveLimit - 2);
        Assert.Equal(2, plan.Requested);
        Assert.Equal(0, plan.LeftOver);
        Assert.Equal(3, plan.NotResumable);
        Assert.Equal([2], plan.Steps[0].Panes);
        Assert.Equal([1], plan.Steps[1].Panes);
        // With one slot, the removed ones still take none of it.
        var tight = ResumeAll.Plan([[PaneStartState.NotResumable, PaneStartState.Resumable, PaneStartState.Resumable]], selectedTab: 0, live: ResumeAll.LiveLimit - 1);
        Assert.Equal([1], Assert.Single(tight.Steps).Panes);
        Assert.Equal(1, tight.LeftOver);
        var (title, message, trouble) = ResumeAll.Summarize(new(2, 2, [], 0, 0, 0, false, NotResumable: 3));
        Assert.False(trouble);
        Assert.Equal("Resumed 2 sessions", title);
        Assert.Contains("3 not started: their conversations were removed in their agents.", message);
        Assert.Contains("1 not started: its conversation was removed in its agent.", ResumeAll.Summarize(new(0, 0, [], 0, 0, 0, false, NotResumable: 1)).Message);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnAgentSwitchedOff_IsNotScanned_AndOnAgainItIs(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh(HistoryIndexer.AgentsToRead([fixture.Agent]));
        fixture.Delete();
        // Off, or not yet settled by detection: not among the agents a refresh reads, so nothing of it is marked.
        foreach (var off in new[] { fixture.Agent with { Enabled = false }, fixture.Agent with { Enabled = null } })
        {
            Assert.Empty(HistoryIndexer.AgentsToRead([off]));
            Assert.Equal(0, indexer.Refresh(HistoryIndexer.AgentsToRead([off])).MarkedRemoved);
            Imported(catalog, fixture);
        }
        Assert.Equal(1, indexer.Refresh(HistoryIndexer.AgentsToRead([fixture.Agent with { Enabled = true }])).MarkedRemoved);
    }

    private static SqliteConnection Open(ConversationCatalog catalog)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = catalog.DatabasePath, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static long Rows(ConversationCatalog catalog, string sql)
    {
        using var connection = Open(catalog);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The rows the full-text index itself matches for a word, apart from the conversations table.</summary>
    private static long SearchRows(ConversationCatalog catalog, string word) =>
        Rows(catalog, "SELECT count(*) FROM conversation_search WHERE conversation_search MATCH '\"" + word + "\"'");

    // Round 3 (December 21, 2026): what a fingerprint stands for (the file as it is now, and the conversation it was read for), the
    // catalogs upgraded with fingerprints of paths a conversation moved from, and the deleted state of a pane kept in a layout.

    /// <summary>The transcript of <paramref name="session"/> in <paramref name="agent"/>'s home, before anything has read it.</summary>
    private static string TranscriptOf(AgentDefinition agent, string session) =>
        Directory.EnumerateFiles(agent.HistoryDirectory, "*" + session + ".jsonl", SearchOption.AllDirectories).Single();

    /// <summary>Another name for a transcript in its folder, which does not give its session (<paramref name="variant"/> tells two apart).</summary>
    private static string Elsewhere(string agentId, string path, int variant) => Path.Combine(Path.GetDirectoryName(path)!,
        agentId == "claude" ? Guid.NewGuid() + ".jsonl" : $"rollout-2026-12-21T1{variant}-00-00-01a1b990-0000-7000-8000-00000000010{variant}.jsonl");

    [Theory]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    [InlineData("codex", false)]
    [InlineData("codex", true)]
    public void AnotherTranscriptPutAtAReadPathBeforeTheAnswer_KeepsTheConversation(string agentId, bool sameFingerprint)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        var gonePath = catalog.GetHeader(fixture.GoneKey)!.SourcePath!;
        var keptPath = catalog.GetHeader(fixture.KeptKey)!.SourcePath!;
        var goneBytes = File.ReadAllBytes(gonePath);
        var keptWritten = File.GetLastWriteTimeUtc(keptPath);
        fixture.Delete();
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        var entries = catalog.RemovedEntries();
        // While the question is open, the removed conversation's transcript comes back at the other conversation's path, which the
        // catalog read: the same size (the fixtures' ids and words are), and with the same write time too, it matches that
        // path's fingerprint, so only the session read inside it tells them apart.
        Assert.Equal(new FileInfo(keptPath).Length, goneBytes.Length);
        File.WriteAllBytes(keptPath, goneBytes);
        if (sameFingerprint) File.SetLastWriteTimeUtc(keptPath, keptWritten);
        var removal = RemovedConversations.Remove(catalog, entries, [fixture.Agent]);
        Assert.Empty(removal.Deleted);
        Assert.Equal([fixture.GoneKey], removal.Kept);
        Assert.NotNull(catalog.Get(fixture.GoneKey));
        // The next refresh reads the session inside that path again, fingerprint matching or not: the removed conversation follows
        // its transcript there, its mark cleared, and resumes from it.
        var refreshed = indexer.Refresh([fixture.Agent]);
        Assert.True(refreshed.Imported >= 1);
        var back = catalog.GetHeader(fixture.GoneKey)!;
        Assert.False(back.RemovedInAgent);
        Assert.Equal(keptPath, back.SourcePath, ignoreCase: true);
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(fixture.Agent, back, fixture.Gone));
        Assert.DoesNotContain(fixture.GoneKey, RemovedKeys(catalog));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void AReadTranscriptChangedBeforeTheAnswer_LeavesTheScanIncomplete(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        var keptPath = catalog.GetHeader(fixture.KeptKey)!.SourcePath!;
        fixture.Delete();
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        var entries = catalog.RemovedEntries();
        // Written to since it was read: what it holds now is not known, so nothing is deleted.
        File.AppendAllText(keptPath, "\n");
        Assert.Empty(RemovedConversations.Remove(catalog, entries, [fixture.Agent]).Deleted);
        Assert.NotNull(catalog.Get(fixture.GoneKey));
        // Read again, it is known once more, and the answer asked again deletes.
        indexer.Refresh([fixture.Agent]);
        Assert.Equal([fixture.GoneKey], RemovedConversations.Remove(catalog, catalog.RemovedEntries(), [fixture.Agent]).Deleted);
    }

    [Theory]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    [InlineData("codex", false)]
    [InlineData("codex", true)]
    public void ATranscriptMovedAwayAndBackUnchanged_IsReadAgainWhereItIs_AndNotMarked(string agentId, bool canonical)
    {
        var fixture = Make(agentId);
        var a = TranscriptOf(fixture.Agent, fixture.Gone);
        if (!canonical) { var renamed = Elsewhere(agentId, a, 1); File.Move(a, renamed); a = renamed; }
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        Assert.Equal(a, catalog.GetHeader(fixture.GoneKey)!.SourcePath, ignoreCase: true);
        // A to B, read there; then back to A as it was (a move keeps the write time), so A's fingerprint matches again.
        var b = Elsewhere(agentId, a, 2);
        File.Move(a, b);
        indexer.Refresh([fixture.Agent]);
        Assert.Equal(b, catalog.GetHeader(fixture.GoneKey)!.SourcePath, ignoreCase: true);
        File.Move(b, a);
        var back = indexer.Refresh([fixture.Agent]);
        Assert.Equal(0, back.MarkedRemoved);
        Assert.Equal(1, back.Imported);
        var header = catalog.GetHeader(fixture.GoneKey)!;
        Assert.False(header.RemovedInAgent);
        Assert.Equal(a, header.SourcePath, ignoreCase: true);
        // Settled: the next refresh finds it unchanged, still not marked.
        var again = indexer.Refresh([fixture.Agent]);
        Assert.Equal(0, again.MarkedRemoved);
        Assert.Equal(0, again.Imported);
        Assert.False(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
    }

    [Fact]
    public void ACopyOfATranscript_LeavesItsConversationWhereItIs()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        var at = catalog.GetHeader(fixture.GoneKey)!.SourcePath!;
        // A copy elsewhere is read, and the record stays with whichever path is there; neither path is taken for removed.
        File.Copy(at, Elsewhere("claude", at, 1));
        indexer.Refresh([fixture.Agent]);
        var second = indexer.Refresh([fixture.Agent]);
        Assert.Equal(0, second.MarkedRemoved);
        Assert.Empty(RemovedKeys(catalog));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void AVersion1Catalog_DropsTheFingerprintOfAPathItsConversationMovedFrom(string agentId)
    {
        // Built as a version-1 catalog would hold it: the removed conversation read at A, then moved to B and read there, so A's
        // fingerprint stayed behind without an owner; the other conversation read where it still is.
        var fixture = Make(agentId);
        var a = TranscriptOf(fixture.Agent, fixture.Gone);
        var keptPath = TranscriptOf(fixture.Agent, fixture.Kept);
        var scratch = Catalog();
        var scratchIndexer = Pinning(scratch);
        scratchIndexer.Refresh([fixture.Agent]);
        var atA = scratch.Fingerprints()[agentId + "|" + a];
        var b = Elsewhere(agentId, a, 2);
        File.Move(a, b);
        scratchIndexer.Refresh([fixture.Agent]);
        var fingerprints = scratch.Fingerprints();
        var path = Path.Combine(_root, "v1-moved-" + agentId + ".db");
        Sql(path, Version1Schema);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            foreach (var key in new[] { fixture.KeptKey, fixture.GoneKey })
            {
                var stored = scratch.Get(key)!;
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO conversations(key,agent,title,folder,updated,data,body) VALUES($key,$agent,$title,$folder,0,$data,$body);";
                insert.Parameters.AddWithValue("$key", key);
                insert.Parameters.AddWithValue("$agent", agentId);
                insert.Parameters.AddWithValue("$title", stored.Title);
                insert.Parameters.AddWithValue("$folder", stored.WorkingDirectory);
                insert.Parameters.AddWithValue("$data", JsonSerializer.Serialize(stored with { Body = "" }));
                insert.Parameters.AddWithValue("$body", stored.Body);
                insert.ExecuteNonQuery();
            }
            foreach (var (source, fingerprint) in new[] { (agentId + "|" + a, atA), (agentId + "|" + b, fingerprints[agentId + "|" + b]), (agentId + "|" + keptPath, fingerprints[agentId + "|" + keptPath]) })
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO sources VALUES($source,$fingerprint);";
                insert.Parameters.AddWithValue("$source", source);
                insert.Parameters.AddWithValue("$fingerprint", fingerprint);
                insert.ExecuteNonQuery();
            }
        }
        // Then moved back to A unchanged before the upgrade.
        File.Move(b, a);
        var catalog = new ConversationCatalog(path);
        Assert.Equal(5, Rows(catalog, "PRAGMA user_version"));
        // The current paths keep their fingerprints, now owned; A's, owned by none, is gone.
        Assert.Equal(0, Rows(catalog, "SELECT count(*) FROM sources WHERE conversation IS NULL"));
        Assert.False(catalog.Fingerprints().ContainsKey(agentId + "|" + a));
        Assert.Equal(1, Rows(catalog, "SELECT count(*) FROM sources WHERE conversation='" + fixture.KeptKey + "'"));
        Assert.Equal(1, Rows(catalog, "SELECT count(*) FROM sources WHERE conversation='" + fixture.GoneKey + "'"));
        // So A is read again: the conversation follows it there and is not taken for removed; the other is left as it was.
        var refreshed = Pinning(catalog).Refresh([fixture.Agent]);
        Assert.Equal(0, refreshed.MarkedRemoved);
        Assert.Equal(1, refreshed.Imported);
        Assert.Equal(a, catalog.GetHeader(fixture.GoneKey)!.SourcePath, ignoreCase: true);
        Assert.Equal(keptPath, catalog.GetHeader(fixture.KeptKey)!.SourcePath, ignoreCase: true);
        Assert.Empty(RemovedKeys(catalog));
    }

    [Fact]
    public void APaneDeletedFromSicTerm_KeepsThatInTheSavedLayout_AndInPinnedTabs()
    {
        var pane = new SavedPane("p1", "claude", "Gone", @"C:\Work", @"C:\Home", SessionId: "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11");
        var other = new SavedPane("p2", "claude", "Kept", @"C:\Work", @"C:\Home", SessionId: "1b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11");
        var shell = new SavedPane("p3", "shell", "Shell", @"C:\Work", "", SessionId: "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11");
        // Not written while false, so a layout without deleted panes reads as before.
        Assert.DoesNotContain("RemovedFromSicTerm", JsonSerializer.Serialize(pane));
        var store = new JsonStateStore<WorkspaceLayout>(Path.Combine(_root, "layout.json"));
        store.Save(new WorkspaceLayout { Tabs = [new SavedTab("t1", "Tab", [pane with { RemovedFromSicTerm = true }, other])] });
        // As after a restart: read back deleted, and only that pane.
        var read = store.Load(() => new WorkspaceLayout());
        Assert.True(read.Tabs[0].Panes[0].RemovedFromSicTerm);
        Assert.False(read.Tabs[0].Panes[1].RemovedFromSicTerm);
        // A pinned tab holding it is marked when it is deleted, its other panes and shells left as they are; marking twice changes nothing.
        List<SavedTab> pinned = [new SavedTab("g1", "Pinned", [pane, other, shell])];
        var deleted = new HashSet<string>(StringComparer.Ordinal) { "claude:" + pane.SessionId };
        Assert.True(RemovedConversations.MarkDeletedInLayouts(pinned, deleted));
        Assert.Equal([true, false, false], pinned[0].Panes.Select(saved => saved.RemovedFromSicTerm));
        Assert.False(RemovedConversations.MarkDeletedInLayouts(pinned, deleted));
        // Opened again with no room under the limit to spare, it takes none of it.
        var plan = ResumeAll.Plan([[PaneStartState.NotResumable, PaneStartState.Resumable]], selectedTab: 0, live: ResumeAll.LiveLimit - 1);
        Assert.Equal(1, plan.Requested);
        Assert.Equal(1, plan.NotResumable);
        Assert.Equal([1], plan.Steps[0].Panes);
    }

    // Round 4 (December 21, 2026): a pane pinned before its first message, panes showing a terminal, archived Codex rollouts named
    // for another session, and removals answered while SicTerm closes.

    [Fact]
    public void AnUnsavedPaneInAPinnedSplitTab_DeletedFromSicTerm_NeverStartsANewSessionUnderItsId()
    {
        const string id = "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11";
        var unsaved = new SavedPane("p1", "claude", "New session", @"C:\Work", @"C:\Home", SessionId: id, Unsaved: true);
        var beside = new SavedPane("p2", "shell", "Shell", @"C:\Work", "");
        // As it stands, unsaved, a resume that finds no history starts it again under its id.
        Assert.True(FreshStart.Replaces(unsaved, ResumeVerdict.SourceMissing));
        var preferences = new AppPreferences { TabGroups = [new SavedTab("g1", "Split", [unsaved, beside])] };
        Assert.True(RemovedConversations.MarkDeletedInLayouts(preferences.TabGroups, new HashSet<string>(StringComparer.Ordinal) { "claude:" + id }));
        // Recorded as deleted, and no longer unsaved; the shell beside it is left as it was.
        Assert.Equal(RemovedConversations.Deleted(unsaved), preferences.TabGroups[0].Panes[0]);
        Assert.Equal(beside, preferences.TabGroups[0].Panes[1]);
        // As after a restart, the pinned tab opened again: nothing starts under the id, whatever the resume finds.
        var store = new JsonStateStore<AppPreferences>(Path.Combine(_root, "preferences.json"));
        store.Save(preferences);
        var reopened = store.Load(() => new AppPreferences()).TabGroups[0].Panes[0];
        Assert.True(reopened.RemovedFromSicTerm);
        Assert.False(reopened.Unsaved);
        foreach (var verdict in new ResumeVerdict?[] { null, ResumeVerdict.SourceMissing, ResumeVerdict.SessionMissing })
        {
            Assert.False(FreshStart.Replaces(reopened, verdict));
            // A descriptor an earlier build saved with both marks is refused the same way, and marked again it loses the unsaved one.
            Assert.False(FreshStart.Replaces(unsaved with { RemovedFromSicTerm = true }, verdict));
        }
        List<SavedTab> older = [new SavedTab("g2", "Split", [unsaved with { RemovedFromSicTerm = true }, beside])];
        Assert.True(RemovedConversations.MarkDeletedInLayouts(older, new HashSet<string>(StringComparer.Ordinal) { "claude:" + id }));
        Assert.False(older[0].Panes[0].Unsaved);
        // Resume all, with one slot to spare, gives it none of it.
        var plan = ResumeAll.Plan([[PaneStartState.NotResumable, PaneStartState.Resumable]], selectedTab: 0, live: ResumeAll.LiveLimit - 1);
        Assert.Equal(1, plan.NotResumable);
        Assert.Equal([1], plan.Steps[0].Panes);
    }

    [Fact]
    public void APaneDeletedWhileRunning_KeepsTheRecordThroughExitLayoutSaveGroupSyncAndRestart()
    {
        const string id = "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11";
        var running = new SavedPane("p1", "claude", "Running", @"C:\Work", @"C:\Home", SessionId: id);
        var beside = new SavedPane("p2", "claude", "Beside", @"C:\Work", @"C:\Home", SessionId: "1b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11");
        var preferences = new AppPreferences { TabGroups = [new SavedTab("g1", "Pinned split", [running, beside])] };
        // Deleted while its terminal runs: the pinned group is marked, and the open pane's descriptor too (the terminal is not touched).
        var deleted = new HashSet<string>(StringComparer.Ordinal) { "claude:" + id };
        Assert.True(RemovedConversations.MarkDeletedInLayouts(preferences.TabGroups, deleted));
        var descriptor = RemovedConversations.Deleted(running);
        // The process exits; the layout is saved with the pane as it stands, and the group synced from the open tab agrees with it.
        var open = new SavedTab("g1", "Pinned split", [descriptor, beside]);
        Assert.True(TabGroups.Same(preferences.TabGroups[0], open));
        preferences.TabGroups = TabGroups.Put(preferences.TabGroups, open);
        var layouts = new JsonStateStore<WorkspaceLayout>(Path.Combine(_root, "layout-running.json"));
        layouts.Save(new WorkspaceLayout { Tabs = [open] });
        var store = new JsonStateStore<AppPreferences>(Path.Combine(_root, "preferences-running.json"));
        store.Save(preferences);
        // Restarted: both the layout and the pinned group still hold it as deleted.
        Assert.True(layouts.Load(() => new WorkspaceLayout()).Tabs[0].Panes[0].RemovedFromSicTerm);
        Assert.True(store.Load(() => new AppPreferences()).TabGroups[0].Panes[0].RemovedFromSicTerm);
        // Synced from a pane that did not record it (as before this round), the group would lose it: the descriptors differ.
        Assert.False(TabGroups.Same(preferences.TabGroups[0], new SavedTab("g1", "Pinned split", [running, beside])));
    }

    [Fact]
    public void ACodexRolloutArchivedUnderAnotherSessionsName_IsHeldByTheSessionInsideIt()
    {
        var fixture = CodexFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        var at = catalog.GetHeader(fixture.GoneKey)!.SourcePath!;
        var archive = Directory.CreateDirectory(Path.Combine(fixture.Agent.HistoryDirectory, "archived_sessions")).FullName;
        // Archived under a name that gives another session: the refresh reads the session inside it, and holds it.
        var archived = Path.Combine(archive, "rollout-2026-12-21T12-00-00-01a1b990-0000-7000-8000-000000000109.jsonl");
        File.Move(at, archived);
        Assert.Equal(0, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        Assert.Empty(RemovedKeys(catalog));
        // Gone from the archive too: marked. Back in the archive under that name before the answer: the confirmation holds it.
        var aside = Path.Combine(_root, "archived-aside.jsonl");
        File.Move(archived, aside);
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        var entries = catalog.RemovedEntries();
        File.Move(aside, archived);
        var removal = RemovedConversations.Remove(catalog, entries, [fixture.Agent]);
        Assert.Empty(removal.Deleted);
        Assert.Equal([fixture.GoneKey], removal.Kept);
        // And the next refresh finds it there, its mark cleared.
        indexer.Refresh([fixture.Agent]);
        Assert.Empty(RemovedKeys(catalog));
    }

    [Fact]
    public void AnArchivedCodexRolloutWhoseSessionCannotBeRead_LeavesBothScansIncomplete()
    {
        var fixture = CodexFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        var archive = Directory.CreateDirectory(Path.Combine(fixture.Agent.HistoryDirectory, "archived_sessions")).FullName;
        var damaged = Path.Combine(archive, "rollout-2026-12-21T12-00-00-01a1b990-0000-7000-8000-000000000110.jsonl");
        File.WriteAllText(damaged, "not a transcript\n");
        // The refresh cannot tell what the damaged rollout holds, so it marks nothing.
        fixture.Delete();
        Assert.Equal(0, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        Assert.NotEqual(ScanCompleteness.Complete, TranscriptScan.Scan(fixture.Agent, _ => fixture.Kept).Completeness);
        // Marked once the archive reads clean; damaged again before the answer, nothing is deleted.
        File.Delete(damaged);
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        var entries = catalog.RemovedEntries();
        File.WriteAllText(damaged, "not a transcript\n");
        Assert.Empty(RemovedConversations.Remove(catalog, entries, [fixture.Agent]).Deleted);
        Assert.NotNull(catalog.Get(fixture.GoneKey));
    }

    [Fact]
    public async Task ARemovalAnsweredWhileTheCloseWaits_IsNotAdmitted_AndTheOneUnderWayIsWaitedFor()
    {
        var gate = new RemovalGate();
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = gate.Admit(() => first.Task) ?? throw new InvalidOperationException("The first removal was not admitted.");
        // A second question is still open as the close begins.
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRan = false;
        var second = Task.Run(async () => await answer.Task ? gate.Admit(() => { secondRan = true; return Task.FromResult(2); }) : null);
        var closing = gate.CloseAsync(TimeSpan.FromSeconds(10));
        Assert.True(gate.Closed);
        Assert.False(closing.IsCompleted);
        // Answered Remove while the close waits for the first: not admitted, nothing run.
        answer.SetResult(true);
        Assert.Null(await second);
        Assert.False(secondRan);
        Assert.False(closing.IsCompleted);
        // The first finishes; the close, which waited for it, is done.
        first.SetResult(1);
        Assert.True(await closing);
        Assert.Equal(1, await admitted);
    }

    [Fact]
    public async Task RemovalsRunOneAtATime_AndTheCloseWaitsForAllOfThemUpToItsDeadline()
    {
        var gate = new RemovalGate();
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = false;
        var one = gate.Admit(() => first.Task)!;
        var two = gate.Admit(() => { secondStarted = true; return Task.FromResult(2); })!;
        Assert.False(secondStarted);
        // A close with nothing under way is done at once; one whose deadline comes first says so, and leaves both under way.
        Assert.True(await new RemovalGate().CloseAsync(TimeSpan.Zero));
        var closing = gate.CloseAsync(TimeSpan.FromMilliseconds(50));
        Assert.False(await closing);
        Assert.False(secondStarted);
        first.SetResult(1);
        Assert.Equal(1, await one);
        Assert.Equal(2, await two);
        Assert.True(secondStarted);
        // Shut, it admits nothing more; a removal that failed still counts as finished.
        Assert.Null(gate.Admit(() => Task.FromResult(3)));
        var failing = new RemovalGate();
        _ = failing.Admit(() => Task.FromException<int>(new IOException("failed")));
        Assert.True(await failing.CloseAsync(TimeSpan.FromSeconds(1)));
    }

    // Round 5 (December 21, 2026): archived rollouts read live when it counts, a removal that lands while a resume waits, the
    // import's check after a conversation is removed from SicTerm, and a pinned group taken before its tab closed.

    [Theory]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    [InlineData("codex", false)]
    [InlineData("codex", true)]
    public void ATranscriptPutAtAReadPathAfterItsConversationWasRemovedFromSicTerm_IsImportedAgain(string agentId, bool freshIndexer)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        var keptPath = catalog.GetHeader(fixture.KeptKey)!.SourcePath!;
        var goneBytes = File.ReadAllBytes(catalog.GetHeader(fixture.GoneKey)!.SourcePath!);
        var keptWritten = File.GetLastWriteTimeUtc(keptPath);
        fixture.Delete();
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        // Removed from SicTerm: nothing is marked any more, but the catalog remembers the deletion, and the agent stays checked.
        var removal = RemovedConversations.Remove(catalog, catalog.RemovedEntries(), [fixture.Agent]);
        Assert.Equal([fixture.GoneKey], removal.Deleted);
        indexer.Forget(removal.ForgottenSources);
        Assert.Empty(RemovedKeys(catalog));
        Assert.Equal([fixture.GoneKey], catalog.DeletedKeys([fixture.GoneKey, fixture.KeptKey]));
        Assert.True(catalog.RemovedOrDeleted(agentId));
        // Then put back at the other conversation's path with its size and write time: the next refresh (by a SicTerm started since,
        // too) reads the session inside it and imports the removed conversation again from there.
        File.WriteAllBytes(keptPath, goneBytes);
        File.SetLastWriteTimeUtc(keptPath, keptWritten);
        var reader = freshIndexer ? Pinning(catalog) : indexer;
        Assert.True(reader.Refresh([fixture.Agent]).Imported >= 1);
        var back = catalog.GetHeader(fixture.GoneKey) ?? throw new InvalidOperationException("The removed conversation was not imported again.");
        Assert.False(back.RemovedInAgent);
        Assert.Equal(keptPath, back.SourcePath, ignoreCase: true);
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(fixture.Agent, back, fixture.Gone));
        // Imported again, it is no longer remembered as deleted.
        Assert.Empty(catalog.DeletedKeys([fixture.GoneKey]));
    }

    /// <summary>
    /// A Codex fixture with its kept rollout archived and read by a refresh (so its session is cached), then its other conversation
    /// deleted and marked; returns the entries the question would carry and the archived rollout's path.
    /// </summary>
    private (Fixture Fixture, ConversationCatalog Catalog, HistoryIndexer Indexer, IReadOnlyList<ConversationCatalog.RemovedEntry> Entries, string Archived, byte[] GoneBytes) ArchivedAndMarked()
    {
        var fixture = CodexFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        var keptAt = catalog.GetHeader(fixture.KeptKey)!.SourcePath!;
        var goneBytes = File.ReadAllBytes(catalog.GetHeader(fixture.GoneKey)!.SourcePath!);
        var archive = Directory.CreateDirectory(Path.Combine(fixture.Agent.HistoryDirectory, "archived_sessions")).FullName;
        var archived = Path.Combine(archive, Path.GetFileName(keptAt));
        File.Move(keptAt, archived);
        Assert.Equal(0, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        fixture.Delete();
        Assert.Equal(1, indexer.Refresh([fixture.Agent]).MarkedRemoved);
        return (fixture, catalog, indexer, catalog.RemovedEntries(), archived, goneBytes);
    }

    [Fact]
    public void AnArchivedRolloutReplacedWithTheSameSizeAndTime_IsReadAgainByTheConfirmationAndTheRefresh()
    {
        var (fixture, catalog, indexer, entries, archived, goneBytes) = ArchivedAndMarked();
        // Before the answer, the removed conversation's rollout is written over the archived one, same size, same write time.
        var written = File.GetLastWriteTimeUtc(archived);
        Assert.Equal(new FileInfo(archived).Length, goneBytes.Length);
        File.WriteAllBytes(archived, goneBytes);
        File.SetLastWriteTimeUtc(archived, written);
        // The confirmation reads it from disk, not from what the earlier refresh read: it holds the removed conversation, kept.
        var removal = RemovedConversations.Remove(catalog, entries, [fixture.Agent]);
        Assert.Empty(removal.Deleted);
        Assert.Equal([fixture.GoneKey], removal.Kept);
        // And the refresh, while a conversation is marked, reads it from disk too: the mark is cleared.
        indexer.Refresh([fixture.Agent]);
        Assert.Empty(RemovedKeys(catalog));
    }

    [Fact]
    public void AnArchivedRolloutReadEarlierAndLockedBeforeTheAnswer_DeletesNothing()
    {
        var (fixture, catalog, _, entries, archived, _) = ArchivedAndMarked();
        using (new FileStream(archived, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Held by another program now: what it holds is not known, whatever an earlier scan read, so nothing is deleted.
            Assert.Empty(RemovedConversations.Remove(catalog, entries, [fixture.Agent]).Deleted);
            Assert.NotNull(catalog.Get(fixture.GoneKey));
        }
        // Readable again, it is read, and the conversation still gone is deleted.
        Assert.Equal([fixture.GoneKey], RemovedConversations.Remove(catalog, entries, [fixture.Agent]).Deleted);
    }

    [Fact]
    public void ARemovalThatLandsWhileAResumeWaits_StartsNoNewSessionUnderTheRemovedId()
    {
        const string id = "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11";
        // The pane as the resume found it: unsaved, so a resume that finds no history would start it again under its id.
        var live = new SavedPane("p1", "claude", "New session", @"C:\Work", @"C:\Home", SessionId: id, Unsaved: true);
        var found = live;
        Assert.True(FreshStart.Replaces(found, ResumeVerdict.SourceMissing));
        Assert.Null(FreshStart.Refusal(live));
        // The removal lands while the resume's refresh runs, and records itself on the pane.
        live = RemovedConversations.Deleted(live);
        // The copy the resume took would still start one; the pane as it is now does not, at the decision or at the last question.
        Assert.True(FreshStart.Replaces(found, ResumeVerdict.SourceMissing));
        foreach (var verdict in new ResumeVerdict?[] { null, ResumeVerdict.SourceMissing, ResumeVerdict.SessionMissing })
            Assert.False(FreshStart.Replaces(live, verdict));
        Assert.Equal(ResumeSource.RemovedFromSicTermText, FreshStart.Refusal(live));
        // Start new session here gives a new identity, which no longer records the removal and is not refused.
        var renewed = FreshStart.Renewed(live, "New session", @"C:\Home", DateTimeOffset.UtcNow);
        Assert.False(renewed.RemovedFromSicTerm);
        Assert.NotEqual(id, renewed.SessionId);
        Assert.Null(FreshStart.Refusal(renewed));
        // A shell has no conversation to remove.
        Assert.Null(FreshStart.Refusal(new SavedPane("p2", "shell", "Shell", @"C:\Work", "") with { RemovedFromSicTerm = true }));
    }

    [Fact]
    public void APinnedGroupTakenBeforeItsTabClosed_KeepsTheRemovalsRecordedWhileItClosed()
    {
        const string first = "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11", second = "1b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11";
        var unsaved = new SavedPane("p1", "claude", "New session", @"C:\Work", @"C:\Home", SessionId: first, Unsaved: true);
        var closing = new SavedPane("p2", "claude", "Closing", @"C:\Work", @"C:\Home", SessionId: second);
        var shell = new SavedPane("p3", "shell", "Shell", @"C:\Work", "");
        // Taken as the tab stood before its close.
        var group = new SavedTab("g1", "Split", [unsaved, closing, shell], Color: "teal");
        // While the tab closed: the first pane's removal recorded on its descriptor; the second's conversation deleted after its pane
        // had left, so only the catalog knows.
        var now = new[] { RemovedConversations.Deleted(unsaved), closing, shell };
        var deleted = new HashSet<string>(StringComparer.Ordinal) { "claude:" + second };
        var kept = RemovedConversations.KeepDeletions(group, now, deleted);
        Assert.Equal([RemovedConversations.Deleted(unsaved), RemovedConversations.Deleted(closing), shell], kept.Panes);
        Assert.False(kept.Panes[0].Unsaved);
        Assert.Equal(group with { Panes = kept.Panes }, kept);
        // The group taken first is left as it was; with nothing recorded meanwhile, the group comes back the same.
        Assert.Equal([unsaved, closing, shell], group.Panes);
        Assert.True(TabGroups.Same(group, RemovedConversations.KeepDeletions(group, [unsaved, closing, shell], new HashSet<string>())));
    }

    // Round 6 (December 21, 2026): a Sessions row holding a pinned group from before a removal, and the archive read live by a
    // refresh on its own.

    [Fact]
    public void AStaleRowForAPinnedGroup_OpensItWithTheRemovalRecorded_AndTheCatalogRefusesTheRemovedId()
    {
        var fixture = ClaudeFixture();
        var catalog = Catalog();
        var indexer = Pinning(catalog);
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        indexer.Refresh([fixture.Agent]);
        Assert.Equal([fixture.GoneKey], RemovedConversations.Remove(catalog, catalog.RemovedEntries(), [fixture.Agent]).Deleted);
        // A row taken before the removal: its pane started and pinned before the first message, still unsaved and undeleted.
        var shell = new SavedPane("p2", "shell", "Shell", @"C:\Work", "");
        var stale = new SavedTab("g1", "Split", [new SavedPane("p1", "claude", "New session", @"C:\Work", fixture.Agent.HistoryDirectory, SessionId: fixture.Gone, Unsaved: true), shell]);
        var recorded = stale with { Panes = [RemovedConversations.Deleted(stale.Panes[0]), shell] };
        // The list's signature tells the two apart, so an otherwise unchanged list rebuilds the row.
        var names = new Dictionary<string, string>();
        Assert.NotEqual(TabGroups.Signature(stale, names), TabGroups.Signature(recorded, names));
        // Opened from the stale row: the preferences' group is opened, and with the preferences still holding the stale group (a
        // save cut short), the catalog's record marks it all the same; the shell is left as it was.
        foreach (var held in new[] { recorded, stale })
        {
            var opened = RemovedConversations.GroupToOpen([held], stale, catalog.DeletedKeys);
            Assert.True(opened.Panes[0].RemovedFromSicTerm);
            Assert.False(opened.Panes[0].Unsaved);
            Assert.Equal(shell, opened.Panes[1]);
            Assert.False(FreshStart.Replaces(opened.Panes[0], ResumeVerdict.SourceMissing));
        }
        // The stale descriptor itself, by its marks alone, would start a new session; the catalog's record refuses it.
        bool Deleted(string key) => catalog.DeletedKeys([key]).Count > 0;
        Assert.Null(FreshStart.Refusal(stale.Panes[0]));
        Assert.Equal(ResumeSource.RemovedFromSicTermText, FreshStart.Refusal(stale.Panes[0], Deleted));
        Assert.Null(FreshStart.Refusal(stale.Panes[0] with { SessionId = fixture.Kept }, Deleted));
        // Imported again, it is no longer refused, and the group opens as the row holds it.
        fixture.Restore();
        indexer.Refresh([fixture.Agent]);
        Assert.Null(FreshStart.Refusal(stale.Panes[0], Deleted));
        Assert.Equal(stale.Panes, RemovedConversations.GroupToOpen([], stale, catalog.DeletedKeys).Panes);
    }

    [Fact]
    public void AnArchivedRolloutReplacedWithTheSameSizeAndTime_IsReadAgainByARefreshOnItsOwn()
    {
        // No confirmation is asked: the refresh alone, while a conversation is marked, reads the archive from disk.
        var (fixture, catalog, indexer, _, archived, goneBytes) = ArchivedAndMarked();
        var written = File.GetLastWriteTimeUtc(archived);
        Assert.Equal(new FileInfo(archived).Length, goneBytes.Length);
        File.WriteAllBytes(archived, goneBytes);
        File.SetLastWriteTimeUtc(archived, written);
        var refreshed = indexer.Refresh([fixture.Agent]);
        Assert.Equal(0, refreshed.MarkedRemoved);
        Assert.Empty(RemovedKeys(catalog));
        Assert.False(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
    }

    // Round 2 of option 1 (December 21, 2026): a drop is judged on sessions read from disk now, under the pins and switches as they
    // stand at the commit, and told only once its commit has succeeded.

    /// <summary>
    /// A refresh that judged nothing: no conversation marked or dropped, both of the fixture's still in the catalog, and neither
    /// recorded as deleted.
    /// </summary>
    private static void AssertNothingJudged(IndexResult result, ConversationCatalog catalog, Fixture fixture)
    {
        Assert.Equal(0, result.MarkedRemoved);
        Assert.Empty(result.Dropped ?? []);
        Assert.NotNull(catalog.GetHeader(fixture.KeptKey));
        Assert.NotNull(catalog.GetHeader(fixture.GoneKey));
        Assert.Empty(catalog.DeletedKeys([fixture.KeptKey, fixture.GoneKey]));
    }

    /// <summary>Writes <paramref name="bytes"/> over <paramref name="path"/> at the size and write time it has now (they must be the same length).</summary>
    private static void ReplaceAtSameSizeAndTime(string path, byte[] bytes)
    {
        var written = File.GetLastWriteTimeUtc(path);
        Assert.Equal(new FileInfo(path).Length, bytes.Length);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, written);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void AFirstRemoval_ReadsTheActiveTranscriptsAgain_SoOneReplacedAtTheSameSizeAndTimeIsNotDropped(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        var keptAt = catalog.GetHeader(fixture.KeptKey)!.SourcePath!;
        var goneAt = catalog.GetHeader(fixture.GoneKey)!.SourcePath!;
        // Nothing marked or deleted yet: the import trusts each unchanged transcript's fingerprint for the session read there before.
        Assert.Empty(RemovedKeys(catalog));
        Assert.Empty(catalog.DeletedKeys([fixture.KeptKey, fixture.GoneKey]));
        Assert.False(catalog.RemovedOrDeleted(agentId));
        // The second conversation's transcript put at the first one's path, at that path's size and write time, and gone from its own:
        // by the fingerprint the path still holds the first; read now, it holds the second, which is still there.
        ReplaceAtSameSizeAndTime(keptAt, File.ReadAllBytes(goneAt));
        File.Delete(goneAt);
        var result = indexer.Refresh([fixture.Agent]);
        AssertNothingJudged(result, catalog, fixture);
        Assert.Equal(1, SearchRows(catalog, fixture.GoneWord));
        // Read again where it is now: its source repaired, resumable from there, and its fingerprint its own.
        void Repaired()
        {
            var moved = Assert.IsType<Conversation>(catalog.GetHeader(fixture.GoneKey));
            Assert.False(moved.RemovedInAgent);
            Assert.Equal(keptAt, moved.SourcePath, ignoreCase: true);
            Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(fixture.Agent, moved, fixture.Gone));
            // The fingerprint at that path is its own now, no longer the first conversation's.
            Assert.Equal(1, Rows(catalog, "SELECT count(*) FROM sources WHERE lower(source)=lower('" + agentId + "|" + keptAt.Replace("'", "''") + "') AND conversation='" + fixture.GoneKey + "'"));
            Assert.Equal(0, Rows(catalog, "SELECT count(*) FROM sources WHERE conversation='" + fixture.KeptKey + "'"));
        }
        Repaired();
        // And so it stays: another refresh, and one by a new indexer with nothing in memory, read it where it is and judge nothing.
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Repaired();
        AssertNothingJudged(new HistoryIndexer(catalog).Refresh([fixture.Agent]), catalog, fixture);
        Repaired();
    }

    [Fact]
    public void AFirstRemoval_ReadsTheArchivedRolloutsAgain_SoOneReplacedAtTheSameSizeAndTimeIsNotDropped()
    {
        var fixture = CodexFixture();
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        var keptAt = catalog.GetHeader(fixture.KeptKey)!.SourcePath!;
        var goneAt = catalog.GetHeader(fixture.GoneKey)!.SourcePath!;
        // The first thread archived and its rollout read by a refresh, which keeps the session it found there for its size and time.
        var archive = Directory.CreateDirectory(Path.Combine(fixture.Agent.HistoryDirectory, "archived_sessions")).FullName;
        var archived = Path.Combine(archive, Path.GetFileName(keptAt));
        File.Move(keptAt, archived);
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Assert.Empty(RemovedKeys(catalog));
        Assert.False(catalog.RemovedOrDeleted("codex"));
        // The second thread's rollout put over the archived one at its size and time, and gone from sessions: by what was read before
        // the archive holds the first; read now, it holds the second, which is still there.
        ReplaceAtSameSizeAndTime(archived, File.ReadAllBytes(goneAt));
        File.Delete(goneAt);
        var result = indexer.Refresh([fixture.Agent]);
        AssertNothingJudged(result, catalog, fixture);
        Assert.False(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
    }

    [Fact]
    public void ARefreshCancelledBetweenAgents_StillTellsTheDropsItCommitted()
    {
        var claude = ClaudeFixture();
        var openCode = OpenCodeFixture();
        var catalog = Catalog();
        using var cancel = new CancellationTokenSource();
        var told = new List<string>();
        var indexer = new HistoryIndexer(catalog)
        {
            // Cancelled as soon as the first agent's drop is told, before the second agent is read.
            DroppedCommitted = keys => { told.AddRange(keys); cancel.Cancel(); }
        };
        indexer.Refresh([claude.Agent, openCode.Agent]);
        claude.Delete();
        openCode.Delete();
        Assert.Throws<OperationCanceledException>(() => indexer.Refresh([claude.Agent, openCode.Agent], cancel.Token));
        // The first agent's drop was committed and told; the second agent was never judged.
        Assert.Equal([claude.GoneKey], told);
        // (Both fixtures ask about the same word, so the drop is checked by key.)
        Assert.Null(catalog.Get(claude.GoneKey));
        Assert.Equal(0, Residue(catalog, claude));
        Assert.Equal(3, Rows(catalog, "SELECT count(*) FROM conversations"));
        AssertSearchIndexIntact(catalog);
        Assert.NotNull(catalog.GetHeader(openCode.GoneKey));
        Assert.Empty(catalog.DeletedKeys([openCode.GoneKey]));
        // What is recorded as deleted is what a window reconciles its panes and pinned layouts against.
        Assert.Equal(claude.GoneKey, Assert.Single(catalog.DeletedKeys([claude.GoneKey, claude.KeptKey, openCode.GoneKey, openCode.KeptKey])));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public async Task APinTakenWhileTheScanWaitsForTheGate_KeepsTheConversationMarked(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var gate = new object();
        var pins = new HashSet<string>(StringComparer.Ordinal);
        using var waiting = new ManualResetEventSlim();
        var told = new List<string>();
        var indexer = new HistoryIndexer(catalog)
        {
            RemovalGate = gate,
            Pinned = key => { lock (gate) return pins.Contains(key); },
            BeforeScanJudged = _ => waiting.Set(),
            DroppedCommitted = told.AddRange
        };
        indexer.Refresh([fixture.Agent]);
        waiting.Reset();
        fixture.Delete();
        IndexResult result;
        Task<IndexResult> refreshing;
        // The gate held as the person pins: the refresh has made its scan and waits for the gate; the pin is taken under it.
        lock (gate)
        {
            refreshing = Task.Run(() => indexer.Refresh([fixture.Agent]));
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(30)), "The refresh never came to judge its scan.");
            pins.Add(fixture.GoneKey);
        }
        result = await refreshing;
        Assert.Equal(1, result.MarkedRemoved);
        Assert.Empty(result.Dropped ?? []);
        Assert.Empty(told);
        Assert.True(catalog.GetHeader(fixture.GoneKey)!.RemovedInAgent);
        Assert.Equal(1, SearchRows(catalog, fixture.GoneWord));
    }

    [Fact]
    public void APinTakenAfterADropWasCommitted_IsKept_WithTheConversationsOtherRecords()
    {
        var preferences = new AppPreferences();
        preferences.PinnedConversations.Add("claude:a");
        preferences.ConversationNames["claude:a"] = "Pinned since";
        preferences.ConversationNames["claude:b"] = "Not pinned";
        // A drop (forgetPins: false): the pin taken since stays, and so does that conversation's name; the other's name goes.
        Assert.True(RemovedConversations.ForgetMetadata(preferences, ["claude:a", "claude:b"], new HashSet<string>(StringComparer.Ordinal), forgetPins: false));
        Assert.Equal(["claude:a"], preferences.PinnedConversations);
        Assert.Equal(["claude:a"], preferences.ConversationNames.Keys);
        // Remove from SicTerm, asked of a pinned conversation, takes its pin.
        Assert.True(RemovedConversations.ForgetMetadata(preferences, ["claude:a"], new HashSet<string>(StringComparer.Ordinal)));
        Assert.Empty(preferences.PinnedConversations);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ACommitThatFails_DropsNothing_TellsNothing_AndTheNextRefreshJudgesAgain(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var fail = false;
        var told = new List<string>();
        var indexer = new HistoryIndexer(catalog)
        {
            BeforeScanCommit = _ => { if (fail) { fail = false; throw new SqliteException("The commit failed (test).", 1); } },
            DroppedCommitted = told.AddRange
        };
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        fail = true;
        var failed = indexer.Refresh([fixture.Agent]);
        Assert.True(failed.Failed >= 1);
        AssertNothingJudged(failed, catalog, fixture);
        Assert.Empty(told);
        Assert.Equal(1, SearchRows(catalog, fixture.GoneWord));
        // Nothing of the rolled-back drop reached the indexer's memory: the next refresh judges the same and commits it.
        var next = indexer.Refresh([fixture.Agent]);
        Assert.Equal(fixture.GoneKey, Assert.Single(next.Dropped ?? []));
        Assert.Equal([fixture.GoneKey], told);
        AssertDropped(catalog, fixture);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnAgentSwitchedOffWhileItsScanWaits_IsNotJudged_AndOnAgainItIs(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var on = true;
        var switchOff = false;
        var indexer = new HistoryIndexer(catalog)
        {
            AgentEnabled = _ => on,
            BeforeScanJudged = _ => { if (switchOff) { switchOff = false; on = false; } }
        };
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        // Read while on, switched off before its scan is judged: nothing is marked or dropped.
        switchOff = true;
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        // On again (OpenCode's database unchanged since): the next refresh judges it.
        on = true;
        var judged = indexer.Refresh([fixture.Agent]);
        Assert.Equal(fixture.GoneKey, Assert.Single(judged.Dropped ?? []));
        AssertDropped(catalog, fixture);
    }

    [Fact]
    public void AClosedPinnedTab_HealsWhenItsConversationIsImportedAgain()
    {
        var gone = new SavedPane("p1", "claude", "Gone", @"C:\Work", @"C:\Home", SessionId: "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11", RemovedFromSicTerm: true);
        var still = new SavedPane("p2", "claude", "Still gone", @"C:\Work", @"C:\Home", SessionId: "1b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11", RemovedFromSicTerm: true);
        var shell = new SavedPane("p3", "shell", "Shell", @"C:\Work", "", SessionId: "0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11", RemovedFromSicTerm: true);
        List<SavedTab> pinned = [new SavedTab("g1", "Pinned", [gone, still, shell])];
        Assert.Equal(["claude:" + gone.SessionId, "claude:" + still.SessionId], RemovedConversations.HeldBy(pinned).Order());
        var present = new HashSet<string>(StringComparer.Ordinal) { "claude:" + gone.SessionId };
        Assert.True(RemovedConversations.RestoreInLayouts(pinned, present));
        Assert.False(pinned[0].Panes[0].RemovedFromSicTerm);
        Assert.True(pinned[0].Panes[1].RemovedFromSicTerm);
        Assert.True(pinned[0].Panes[2].RemovedFromSicTerm);
        Assert.Equal(gone.Id, pinned[0].Panes[0].Id);
        // Healed once, it changes nothing more.
        Assert.False(RemovedConversations.RestoreInLayouts(pinned, present));
        // Deleted again, it is recorded again.
        Assert.True(RemovedConversations.MarkDeletedInLayouts(pinned, present));
        Assert.True(pinned[0].Panes[0].RemovedFromSicTerm);
    }

    // Round 3 of option 1 (December 21, 2026): no drop after the shutdown's last look, and a commit that is durable is never undone by
    // what the next transaction meets.

    [Theory]
    [MemberData(nameof(Agents))]
    public async Task AShutdownThatClosesRemovalsWhileTheScanWaitsForTheGate_LetsNothingBeJudged(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var gate = new object();
        var removals = new RemovalGate();
        using var waiting = new ManualResetEventSlim();
        var told = new List<string>();
        var indexer = new HistoryIndexer(catalog)
        {
            RemovalGate = gate,
            RemovalsClosed = () => removals.Closed,
            BeforeScanJudged = _ => waiting.Set(),
            DroppedCommitted = told.AddRange
        };
        indexer.Refresh([fixture.Agent]);
        waiting.Reset();
        fixture.Delete();
        Task<IndexResult> refreshing;
        Task<bool> closing;
        // The window closing as a refresh comes to judge its scan: removals are shut under the gate the refresh waits on.
        lock (gate)
        {
            refreshing = Task.Run(() => indexer.Refresh([fixture.Agent]));
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(30)), "The refresh never came to judge its scan.");
            closing = removals.CloseAsync(TimeSpan.FromSeconds(10));
        }
        Assert.True(await closing);
        AssertNothingJudged(await refreshing, catalog, fixture);
        Assert.Empty(told);
        // The next launch, removals open again, judges it.
        var next = new HistoryIndexer(catalog).Refresh([fixture.Agent]);
        Assert.Equal(fixture.GoneKey, Assert.Single(next.Dropped ?? []));
        AssertDropped(catalog, fixture);
    }

    [Fact]
    public void ABatchCommit_ReturnsOnceDurable_AndTheNextTransactionStartsWithTheNextWrite()
    {
        var catalog = Catalog();
        var failNext = false;
        catalog.BeforeBatchTransaction = () => { if (failNext) throw new SqliteException("The next transaction could not start (test).", 5); };
        var at = DateTimeOffset.UtcNow;
        var first = new Conversation("claude", Guid.NewGuid().ToString(), "First", @"C:\Work", at, at, "", "", "Ask about lanternfirst");
        using (var batch = catalog.BeginBatch())
        {
            batch.Upsert(first);
            failNext = true;
            // Committed: durable, and nothing more started, so nothing more can fail here.
            batch.Commit();
            Assert.NotNull(new ConversationCatalog(catalog.DatabasePath).GetHeader(first.Key));
            // The next write starts the next transaction, and meets what starting it meets.
            var second = first with { SessionId = Guid.NewGuid().ToString(), Title = "Second" };
            Assert.Throws<SqliteException>(() => batch.Upsert(second));
            Assert.Null(catalog.GetHeader(second.Key));
            failNext = false;
            batch.Upsert(second);
            // Disposed uncommitted: the second goes, the first stays.
        }
        Assert.NotNull(catalog.GetHeader(first.Key));
        Assert.Equal(1, catalog.Count());
    }

    [Fact]
    public void AWriteFailingAfterTheScansCommit_LeavesItsDropDurableAndTold()
    {
        var fixture = OpenCodeFixture();
        var catalog = Catalog();
        var told = new List<string>();
        var indexer = new HistoryIndexer(catalog) { DroppedCommitted = told.AddRange };
        indexer.Refresh([fixture.Agent]);
        fixture.Delete();
        // The scan's commit is durable; the write after it (the database's scanned mark) starts a transaction, and that fails.
        var failNext = true;
        catalog.BeforeBatchTransaction = () => { if (failNext) { failNext = false; throw new SqliteException("The next transaction could not start (test).", 5); } };
        var result = indexer.Refresh([fixture.Agent]);
        Assert.True(result.Failed >= 1);
        Assert.Equal(fixture.GoneKey, Assert.Single(result.Dropped ?? []));
        Assert.Equal([fixture.GoneKey], told);
        AssertDropped(catalog, fixture);
        // Nothing was left half done: the next refresh finds nothing more to judge, and fails nothing.
        var next = indexer.Refresh([fixture.Agent]);
        Assert.Equal(0, next.Failed);
        Assert.Empty(next.Dropped ?? []);
        Assert.Equal([fixture.GoneKey], told);
        AssertDropped(catalog, fixture);
    }

    // Round 4 of option 1 (December 21, 2026): a transcript found holding another session is read again in full before anything is
    // judged, and one that does not read clean leaves its agent with nothing marked or dropped.

    /// <summary>A transcript line of <paramref name="agentId"/>'s (Claude Code or Codex) for session <paramref name="id"/>, asking <paramref name="text"/>.</summary>
    private static string[] TranscriptLines(string agentId, string id, string folder, string text) => agentId == "claude"
        ? [JsonSerializer.Serialize(new { type = "user", sessionId = id, cwd = folder, message = new { role = "user", content = text } })]
        : [JsonSerializer.Serialize(new { type = "session_meta", timestamp = "2026-12-21T09:00:00Z", payload = new { id, cwd = folder, timestamp = "2026-12-21T09:00:00Z" } }),
           JsonSerializer.Serialize(new { type = "response_item", timestamp = "2026-12-21T09:00:01Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text } } } })];

    /// <summary>The transcript of <paramref name="lines"/>'s file, as written (LF line ends).</summary>
    private static byte[] TranscriptBytes(IEnumerable<string> lines) => System.Text.Encoding.UTF8.GetBytes(string.Concat(lines.Select(line => line + "\n")));

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void ATranscriptFoundHoldingAnotherSession_ThatNamesAThirdFurtherIn_LeavesItsAgentWithNothingJudged(string agentId)
    {
        var fixture = Make(agentId);
        var keptPath = Directory.EnumerateFiles(fixture.Agent.HistoryDirectory, "*" + fixture.Kept + ".jsonl", SearchOption.AllDirectories).Single();
        var folder = agentId == "claude" ? Path.GetDirectoryName(keptPath)! : fixture.Agent.HistoryDirectory;
        // The first conversation's transcript made longer, so another session's can be put in its place at its size; and a third
        // conversation, which will be gone for good.
        File.WriteAllBytes(keptPath, TranscriptBytes(TranscriptLines(agentId, fixture.Kept, folder, "Ask about anchorkept")
            .Concat(TranscriptLines(agentId, fixture.Kept, folder, "More about anchorkept " + new string('x', 400)))));
        var third = Guid.NewGuid().ToString();
        var thirdPath = Path.Combine(Path.GetDirectoryName(keptPath)!, (agentId == "claude" ? "" : "rollout-2026-12-21T09-00-00-") + third + ".jsonl");
        File.WriteAllBytes(thirdPath, TranscriptBytes(TranscriptLines(agentId, third, folder, "Ask about quillthird")));
        var thirdKey = agentId + ":" + third;
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        indexer.Refresh([fixture.Agent]);
        Assert.NotNull(catalog.GetHeader(thirdKey));
        Assert.Equal(keptPath, catalog.GetHeader(fixture.KeptKey)!.SourcePath, ignoreCase: true);
        // At the first one's path, at its size and time: a transcript whose first line names the second session and a later one
        // another session again, which the full read refuses. The second's own transcript and the third's are gone.
        var other = Guid.NewGuid().ToString();
        var head = TranscriptLines(agentId, fixture.Gone, folder, "Ask about " + fixture.GoneWord);
        var unpadded = TranscriptBytes(head.Concat(TranscriptLines(agentId, other, folder, "")));
        var pad = (int)new FileInfo(keptPath).Length - unpadded.Length;
        Assert.True(pad >= 0);
        ReplaceAtSameSizeAndTime(keptPath, TranscriptBytes(head.Concat(TranscriptLines(agentId, other, folder, new string('y', pad)))));
        fixture.Delete();
        File.Delete(thirdPath);
        void NothingJudged(IndexResult result)
        {
            Assert.True(result.Failed >= 1);
            Assert.Contains(result.Warnings, warning => warning.Contains("conflicting", StringComparison.OrdinalIgnoreCase));
            AssertNothingJudged(result, catalog, fixture);
            Assert.NotNull(catalog.GetHeader(thirdKey));
            Assert.False(catalog.GetHeader(thirdKey)!.RemovedInAgent);
            Assert.Empty(catalog.DeletedKeys([thirdKey]));
            Assert.Empty(RemovedKeys(catalog));
            // Nothing of the refused transcript written either: the first conversation is still recorded at its path.
            Assert.Equal(keptPath, catalog.GetHeader(fixture.KeptKey)!.SourcePath, ignoreCase: true);
        }
        NothingJudged(indexer.Refresh([fixture.Agent]));
        // Pinned or not, and refresh after refresh while it stands so.
        NothingJudged(new HistoryIndexer(catalog) { Pinned = AllPinned }.Refresh([fixture.Agent]));
        NothingJudged(indexer.Refresh([fixture.Agent]));
        // Once the refused transcript is gone too, the sessions on disk are settled again: the empty home holds all three for review.
        File.Delete(keptPath);
        var settled = indexer.Refresh([fixture.Agent]);
        Assert.Empty(settled.Dropped ?? []);
        Assert.Equal(new[] { fixture.GoneKey, fixture.KeptKey, thirdKey }.Order(StringComparer.Ordinal), RemovedKeys(catalog).Order(StringComparer.Ordinal));
        Assert.All(catalog.RemovedEntries(), entry => Assert.True(entry.NeedsReview));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void ATranscriptFoundMoved_WhileAnotherCannotBeReadNow_IsNotRepaired_AndNothingIsJudged(string agentId)
    {
        var fixture = Make(agentId);
        var catalog = Catalog();
        var indexer = new HistoryIndexer(catalog);
        // A third transcript beside the two, read by the first refresh.
        var keptAt = Directory.EnumerateFiles(fixture.Agent.HistoryDirectory, "*" + fixture.Kept + ".jsonl", SearchOption.AllDirectories).Single();
        var folder = agentId == "claude" ? Path.GetDirectoryName(keptAt)! : fixture.Agent.HistoryDirectory;
        var third = Guid.NewGuid().ToString();
        var thirdAt = Path.Combine(Path.GetDirectoryName(keptAt)!, (agentId == "claude" ? "" : "rollout-2026-12-21T09-00-00-") + third + ".jsonl");
        File.WriteAllBytes(thirdAt, TranscriptBytes(TranscriptLines(agentId, third, folder, "Ask about quillthird")));
        indexer.Refresh([fixture.Agent]);
        var goneAt = catalog.GetHeader(fixture.GoneKey)!.SourcePath!;
        Assert.Equal(keptAt, catalog.GetHeader(fixture.KeptKey)!.SourcePath, ignoreCase: true);
        // The second conversation's transcript put at the first one's path at its size and time, and gone from its own; the third
        // transcript, unchanged, held open by another program so it cannot be read now.
        ReplaceAtSameSizeAndTime(keptAt, File.ReadAllBytes(goneAt));
        File.Delete(goneAt);
        string Owner(string path) => catalog.Fingerprints().ContainsKey(agentId + "|" + path)
            ? Rows(catalog, "SELECT count(*) FROM sources WHERE lower(source)=lower('" + (agentId + "|" + path).Replace("'", "''") + "') AND conversation='" + fixture.KeptKey + "'") == 1 ? "kept" : "other"
            : "none";
        using (new FileStream(thirdAt, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = indexer.Refresh([fixture.Agent]);
            AssertNothingJudged(result, catalog, fixture);
            Assert.NotNull(catalog.GetHeader(agentId + ":" + third));
            Assert.Empty(RemovedKeys(catalog));
            // Nothing written of the moved one: each conversation is still recorded where it was read, and the fingerprint at the
            // first one's path is still the first one's.
            Assert.Equal(goneAt, catalog.GetHeader(fixture.GoneKey)!.SourcePath, ignoreCase: true);
            Assert.Equal(keptAt, catalog.GetHeader(fixture.KeptKey)!.SourcePath, ignoreCase: true);
            Assert.Equal("kept", Owner(keptAt));
        }
        // Readable again: the confirmation completes, and the moved conversation is recorded where it is now.
        AssertNothingJudged(indexer.Refresh([fixture.Agent]), catalog, fixture);
        Assert.Equal(keptAt, catalog.GetHeader(fixture.GoneKey)!.SourcePath, ignoreCase: true);
        Assert.Equal("other", Owner(keptAt));
    }
}
