using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// Where a pane's title comes from (December 19, 2026): a title the agent gave, its live terminal title, or one made from the
/// first request, and how each source is read and shown.
/// </summary>
public sealed class AutoTitleSourceTests : IDisposable
{
    private const string Session = "3eeb1467-edc4-4b22-a29d-c4e4ae8f5809", Other = "0a8c2462-b22b-46ad-aa88-d3ca871ba680";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-auto-title-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly IReadOnlyDictionary<string, string> NoNames = new Dictionary<string, string>();

    public AutoTitleSourceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static SavedPane Pane(string title, bool fromPrompt = false, string? custom = null) =>
        new("p1", "codex", title, @"C:\repo", @"C:\home", Session, CustomTitle: custom, TitleFromPrompt: fromPrompt);

    // ---- The title ladder ----

    [Fact]
    public void ANameGivenByHandStandsOverEveryOtherTitle()
    {
        Assert.Equal("Mine", TabLabels.PaneName(Pane("Codex · repo", custom: "Mine"), NoNames, "Live title"));
        Assert.Equal("Local", TabLabels.PaneName(Pane("Agent title"), new Dictionary<string, string> { ["codex:" + Session] = "Local" }, "Live title"));
    }

    [Fact]
    public void AnAgentsTitleStandsOverTheLiveTitle() =>
        Assert.Equal("Cobalt lighthouse search", TabLabels.PaneName(Pane("Cobalt lighthouse search"), NoNames, "Live title"));

    [Fact]
    public void TheLiveTitleStandsOverATitleMadeFromTheRequest_AndOverSicTermsOwn()
    {
        Assert.Equal("Top places in Yellowstone", TabLabels.PaneName(Pane("What are the top places to visit in Yellowstone?", fromPrompt: true), NoNames, "Top places in Yellowstone"));
        Assert.Equal("Top places in Yellowstone", TabLabels.PaneName(Pane("Codex · repo"), NoNames, "Top places in Yellowstone"));
    }

    [Fact]
    public void WithoutALiveTitleARequestsTitleShowsTrimmed_AndSicTermsOwnAfterIt()
    {
        Assert.Equal("Top places to visit in Yellowstone", TabLabels.PaneName(Pane("What are the top places to visit in Yellowstone?", fromPrompt: true), NoNames, null));
        Assert.Equal("Codex · repo", TabLabels.PaneName(Pane("Codex · repo"), NoNames, null));
        // The same words given by the agent are its own and stay as written.
        Assert.Equal("What are the top places to visit in Yellowstone?", TabLabels.PaneName(Pane("What are the top places to visit in Yellowstone?"), NoNames, null));
    }

    [Fact]
    public void AnAgentsTitleIsTakenOverARequestsTitle_ButARequestsTitleNeverOverAnAgents()
    {
        Assert.True(TabLabels.TakesHistoryTitle(Pane("What are the top places?", fromPrompt: true), "Top places in Yellowstone", fromPrompt: false));
        Assert.True(TabLabels.TakesHistoryTitle(Pane("Codex · repo"), "What are the top places?", fromPrompt: true));
        Assert.True(TabLabels.TakesHistoryTitle(Pane("Fix the build", fromPrompt: true), "Fix the build, then test", fromPrompt: true));
        Assert.False(TabLabels.TakesHistoryTitle(Pane("Top places in Yellowstone"), "What are the top places?", fromPrompt: true));
        // The same words only change their mark; nothing changes when words and mark agree.
        Assert.True(TabLabels.TakesHistoryTitle(Pane("What are the top places?"), "What are the top places?", fromPrompt: true));
        Assert.False(TabLabels.TakesHistoryTitle(Pane("Top places in Yellowstone"), "Top places in Yellowstone", fromPrompt: false));
    }

    [Fact]
    public void ThePaneMarkIsWrittenOnlyWhenSet_AndReadFalseFromAnOlderLayout()
    {
        Assert.DoesNotContain("TitleFromPrompt", JsonSerializer.Serialize(Pane("Agent title")));
        var marked = JsonSerializer.Serialize(Pane("A request", fromPrompt: true));
        Assert.Contains("\"TitleFromPrompt\":true", marked);
        Assert.True(JsonSerializer.Deserialize<SavedPane>(marked)!.TitleFromPrompt);
        var older = """{"Id":"p1","AgentId":"codex","Title":"A request","WorkingDirectory":"C:\\repo","HistoryDirectory":"C:\\home"}""";
        Assert.False(JsonSerializer.Deserialize<SavedPane>(older)!.TitleFromPrompt);
    }

    [Fact]
    public void ACatalogRecordKeepsItsMark_AndOneStoredBeforeItReadsFalse()
    {
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        catalog.Upsert(new Conversation("codex", Session, "What are the top places?", _root, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "", _root, "", TitleFromPrompt: true));
        Assert.True(catalog.GetHeader("codex:" + Session)!.TitleFromPrompt);
        Assert.False(JsonSerializer.Deserialize<Conversation>("""{"AgentId":"codex","SessionId":"x","Title":"t","StartedAt":"2026-12-19T00:00:00Z","UpdatedAt":"2026-12-19T00:00:00Z","SourcePath":"","HistoryDirectory":"","Body":""}""")!.TitleFromPrompt);
        // A local name is given by hand, never made from the request.
        var named = Assert.Single(catalog.Find(["codex:" + Session], aliases: new Dictionary<string, string> { ["codex:" + Session] = "Yellowstone trip" }));
        Assert.Equal("Yellowstone trip", named.Title);
        Assert.False(named.TitleFromPrompt);
    }

    // ---- Titles that only repeat the request ----

    [Theory]
    [InlineData("What are the top places to visit in Yellowstone national pa…", "What are the top places to visit in Yellowstone national park?", true)]
    [InlineData("What are the top places to visit in Yellowstone national pa...", "What are the top places to visit in Yellowstone national park?", true)]
    [InlineData("Reply with only hello", "Reply with only hello.", true)]
    [InlineData("reply  with ONLY hello?", "Reply with only hello", true)]
    [InlineData("Top Yellowstone attractions", "What are the top places to visit in Yellowstone national park?", false)]
    [InlineData("Greet user", "hi", false)]
    [InlineData("Fix…", "Fix the build", false)]
    [InlineData("Fix the build in CI", "Fix the build", false)]
    [InlineData(null, "Fix the build", false)]
    public void ATitleThatOnlyRepeatsTheRequestIsKnown(string? name, string prompt, bool echo) => Assert.Equal(echo, ConversationTitles.IsPromptEcho(name, prompt));

    [Fact]
    public void AResolvedTitleSaysWhetherItCameFromTheRequest()
    {
        Assert.Equal(("Cobalt lighthouse search", false), ConversationTitles.FromSource("Cobalt lighthouse search", "Find the cobalt lighthouse", "Find the cobalt lighthouse"));
        Assert.Equal(("Find the cobalt lighthouse", true), ConversationTitles.FromSource(null, "Find the cobalt lighthouse", "Find the cobalt lighthouse"));
        Assert.Equal(("Find the cobalt lighthouse", true), ConversationTitles.FromSource("Task file gvdsxu", "Find the cobalt lighthouse", "Find the cobalt lighthouse"));
        // An agent's title that is the request's start, cut, keeps its words and counts as the request's.
        Assert.Equal(("Find the cobalt lighthou…", true), ConversationTitles.FromSource("Find the cobalt lighthou…", "Find the cobalt lighthouse", "Find the cobalt lighthouse"));
    }

    private string WriteRollout(string id, string request)
    {
        var day = Path.Combine(_root, "sessions", "2026", "12", "19");
        Directory.CreateDirectory(day);
        var rollout = Path.Combine(day, "rollout-2026-12-19T09-00-00-" + id + ".jsonl");
        File.WriteAllLines(rollout, new object[]
        {
            new { type = "session_meta", timestamp = "2026-12-19T09:00:00Z", payload = new { id, cwd = _root, timestamp = "2026-12-19T09:00:00Z" } },
            new { type = "response_item", timestamp = "2026-12-19T09:00:01Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text = request } } } }
        }.Select(row => JsonSerializer.Serialize(row)));
        return rollout;
    }

    [Fact]
    public void CodexsCutRequestIsNoNameOfItsOwn_ButASummaryIs()
    {
        const string codexSession = "01a28eee-c2a0-7cd1-8350-e2d7cf916cad", named = "01a1b990-b615-7a30-aad7-d04882e7d430";
        WriteRollout(codexSession, "What are the top places to visit in Yellowstone national park?");
        WriteRollout(named, "Please clear the temporary files in this folder");
        File.WriteAllLines(Path.Combine(_root, CodexSessionIndex.FileName),
        [
            JsonSerializer.Serialize(new { id = codexSession, thread_name = "What are the top places to visit in Yellowstone national pa…", updated_at = "2026-12-19T15:32:32Z" }),
            JsonSerializer.Serialize(new { id = named, thread_name = "Clear temporary files", updated_at = "2026-12-19T15:32:32Z" })
        ]);
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        new HistoryIndexer(catalog).Refresh([new AgentDefinition("codex", "Codex", "codex", [], _root)]);

        var cut = catalog.GetHeader("codex:" + codexSession)!;
        Assert.Equal("What are the top places to visit in Yellowstone national park?", cut.Title);
        Assert.True(cut.TitleFromPrompt);
        Assert.Equal("Top places to visit in Yellowstone national park", TabLabels.ShortenPromptTitle(cut.Title));

        var summary = catalog.GetHeader("codex:" + named)!;
        Assert.Equal("Clear temporary files", summary.Title);
        Assert.False(summary.TitleFromPrompt);
    }

    // ---- Antigravity's own titles ----

    private AgentDefinition Agy => new("agy", "Antigravity", "agy", [], _root);

    private void WriteAgyConversation(string id, string request)
    {
        var at = new DateTimeOffset(2026, 12, 19, 15, 31, 39, TimeSpan.Zero);
        File.AppendAllText(Path.Combine(_root, AgyHistoryReader.HistoryFile), JsonSerializer.Serialize(new
        {
            display = request, timestamp = at.ToUnixTimeMilliseconds(), workspace = _root, conversationId = id
        }) + "\n");
        var transcript = AgyHistoryReader.TranscriptPath(Agy, id);
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllText(transcript, JsonSerializer.Serialize(new
        {
            step_index = 0, type = "USER_INPUT", created_at = at.ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "<USER_REQUEST>\n" + request + "\n</USER_REQUEST>"
        }) + "\n");
    }

    private void WriteSummaries(params (string Id, string Title)[] rows)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_root, AgyHistoryReader.SummariesFile), Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS conversation_summaries (conversation_id text, title text NOT NULL DEFAULT "", preview text NOT NULL DEFAULT "",
                step_count integer NOT NULL DEFAULT 0, last_modified_time datetime NOT NULL DEFAULT 0, workspace_uris text NOT NULL DEFAULT "",
                agent_name text, nesting_depth integer, PRIMARY KEY (conversation_id));
            """;
        command.ExecuteNonQuery();
        foreach (var (id, title) in rows)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO conversation_summaries(conversation_id,title) VALUES($id,$title) ON CONFLICT(conversation_id) DO UPDATE SET title=excluded.title";
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$title", title);
            insert.ExecuteNonQuery();
        }
    }

    private void WriteAnnotation(string id, string record)
    {
        Directory.CreateDirectory(Path.Combine(_root, "annotations"));
        File.WriteAllText(Path.Combine(_root, "annotations", id + ".pbtxt"), record);
    }

    [Fact]
    public void AgyIsTitledFromItsSummaries_AndATitleGivenLaterImportsItAgain()
    {
        WriteAgyConversation(Session, "What are the top places to visit in Yellowstone national park?");
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var indexer = new HistoryIndexer(catalog);

        // Not titled yet: the request titles it, marked as the request's.
        Assert.Equal(1, indexer.Refresh([Agy]).Imported);
        var before = catalog.GetHeader("agy:" + Session)!;
        Assert.Equal("What are the top places to visit in Yellowstone national park?", before.Title);
        Assert.True(before.TitleFromPrompt);

        // agy titles it: nothing else moved, but the title is in the fingerprint, so it is read again under it, in agy's own case.
        WriteSummaries((Session, "Top Places In Yellowstone"), (Other, ""));
        Assert.Equal(1, indexer.Refresh([Agy]).Imported);
        var after = catalog.GetHeader("agy:" + Session)!;
        Assert.Equal("Top Places In Yellowstone", after.Title);
        Assert.False(after.TitleFromPrompt);

        Assert.Equal(1, indexer.Refresh([Agy]).Unchanged);
    }

    [Fact]
    public void AgysAnnotationTitlesAConversationTheSummariesLack()
    {
        WriteAgyConversation(Session, "Plan the release");
        WriteSummaries((Other, "Something else"));
        WriteAnnotation(Session, "title:\"SicTerm v0.9.66 Build Spec\" last_user_view_time:{seconds:1797694549 nanos:661903800} marked_as_unread:false");
        var conversation = Assert.Single(AgyHistoryReader.Read(Agy, _ => null).Imported).Conversation;
        Assert.Equal("SicTerm v0.9.66 Build Spec", conversation.Title);
        Assert.False(conversation.TitleFromPrompt);
    }

    [Fact]
    public void AMissingCorruptOrOtherShapedSummariesDatabaseFallsBackToTheRequest()
    {
        WriteAgyConversation(Session, "Plan the release");
        Assert.Empty(AgyHistoryReader.ReadSummaryTitles(Agy));

        File.WriteAllText(Path.Combine(_root, AgyHistoryReader.SummariesFile), "this is not a database");
        Assert.Empty(AgyHistoryReader.ReadSummaryTitles(Agy));
        var conversation = Assert.Single(AgyHistoryReader.Read(Agy, _ => null).Imported).Conversation;
        Assert.Equal("Plan the release", conversation.Title);
        Assert.True(conversation.TitleFromPrompt);

        File.Delete(Path.Combine(_root, AgyHistoryReader.SummariesFile));
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_root, AgyHistoryReader.SummariesFile), Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE conversation_summaries (id text, name text); INSERT INTO conversation_summaries VALUES('" + Session + "','Renamed columns');";
            command.ExecuteNonQuery();
        }
        Assert.Empty(AgyHistoryReader.ReadSummaryTitles(Agy));
    }

    [Fact]
    public void TheSummariesAreReadWhileAgyHoldsThemOpen()
    {
        WriteSummaries((Session, "Top Places In Yellowstone"));
        using var held = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_root, AgyHistoryReader.SummariesFile), Pooling = false }.ToString());
        held.Open();
        Assert.Equal("Top Places In Yellowstone", AgyHistoryReader.ReadSummaryTitles(Agy)[Session]);
    }

    [Theory]
    [InlineData("title:\"Top Places In Yellowstone\" marked_as_unread:false", "Top Places In Yellowstone")]
    [InlineData("marked_as_unread:false\ntitle: \"Quote \\\" and \\\\ slash\"", "Quote \" and \\ slash")]
    [InlineData("title:\"Caf\\303\\251 plan\"", "Café plan")]
    [InlineData("title:\"Caf\\xc3\\xa9 plan\"", "Café plan")]
    [InlineData("title:\"Café plan\"", "Café plan")]
    [InlineData("subtitle:\"Not this\"", null)]
    [InlineData("title:\"  \"", null)]
    [InlineData("marked_as_unread:false", null)]
    public void AnAnnotationsTitleIsReadWithItsEscapes(string record, string? expected) => Assert.Equal(expected, AgyHistoryReader.AnnotationTitle(record));

    // ---- Live titles, agent by agent ----

    [Theory]
    [InlineData("OC | Top Yellowstone attractions", "Top Yellowstone attractions")]
    [InlineData("⠋ OC | Top Yellowstone attractions", "Top Yellowstone attractions")]
    [InlineData("OC | New session - 2026-12-19T15:32:00.000Z", null)]
    [InlineData("OC | OpenCode", null)]
    [InlineData("oc | lower case is a title", "oc | lower case is a title")]
    [InlineData("Plan A | Plan B", "Plan A | Plan B")]
    public void OpenCodesMarkIsTakenOff(string raw, string? expected) => Assert.Equal(expected, LiveTitleFence.Clean(raw, "opencode"));

    [Fact]
    public void OtherAgentsTitlesKeepTheirMarks()
    {
        Assert.Equal("OC | Top Yellowstone attractions", LiveTitleFence.Clean("OC | Top Yellowstone attractions", "claude"));
    }

    [Fact]
    public void TheFenceCleansByItsOwnAgent()
    {
        var start = new DateTimeOffset(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);
        var fence = new LiveTitleFence("opencode");
        fence.Offer("OC | OpenCode", start);
        Assert.Null(fence.Candidate);
        fence.Offer("OC | Top places in Yellowstone", start);
        Assert.True(fence.Advance(start + LiveTitleFence.StabilityDelay));
        Assert.Equal("Top places in Yellowstone", fence.Adopted);
    }

    // ---- A request's opening, trimmed for display ----

    [Theory]
    [InlineData("What are the top places to visit in Yellowstone National Park?", "Top places to visit in Yellowstone National Park")]
    [InlineData("Can you please fix the build?", "Fix the build")]
    [InlineData("Could you check why the tests fail?", "Check why the tests fail")]
    [InlineData("Hey, can you please help me write a cover letter?", "Write a cover letter")]
    [InlineData("Hi can you review this diff", "Review this diff")]
    [InlineData("Hello, why does the build crash?", "Why does the build crash?")]
    [InlineData("Please rebase onto main", "Rebase onto main")]
    [InlineData("I'd like you to add a test", "Add a test")]
    [InlineData("I need you to update the README.", "Update the README.")]
    [InlineData("Why does X crash?", "Why does X crash?")]
    [InlineData("What is wrong with X?", "What is wrong with X?")]
    [InlineData("What does this error mean?", "What does this error mean?")]
    [InlineData("How do I rebase?", "How do I rebase?")]
    [InlineData("Hidden files are shown", "Hidden files are shown")]
    [InlineData("Pleased with the result", "Pleased with the result")]
    [InlineData("Can you go?", "Can you go?")]
    [InlineData("Peux-tu corriger le build ?", "Peux-tu corriger le build ?")]
    [InlineData("ビルドを直してください", "ビルドを直してください")]
    public void ARequestsPoliteOpeningIsTrimmedForDisplay(string title, string expected) => Assert.Equal(expected, TabLabels.ShortenPromptTitle(title));

    [Fact]
    public void OnlyATitleMadeFromTheRequestIsTrimmed()
    {
        Assert.Equal("Fix the build", TabLabels.PaneTitle(Pane("Can you please fix the build?", fromPrompt: true), NoNames));
        Assert.Equal("Can you please fix the build?", TabLabels.PaneTitle(Pane("Can you please fix the build?"), NoNames));
        Assert.Equal("Can you please fix the build?", TabLabels.PaneTitle(Pane("Codex · repo", fromPrompt: true, custom: "Can you please fix the build?"), NoNames));
    }
}
