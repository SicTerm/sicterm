using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Xunit;

namespace Sic.Core.Tests;

public sealed class HistoryIndexerTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "command-central-index-tests-" + Guid.NewGuid().ToString("N"));
    public HistoryIndexerTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Refresh_DiscoversExternalHistoryUpdatesSearchAndReportsUnreadableRecords()
    {
        var project = Path.Combine(_root, "projects", "fixture-project");
        Directory.CreateDirectory(project);
        var path = Path.Combine(project, "01234567-89ab-4def-8123-456789abcdef.jsonl");
        File.WriteAllText(path, JsonSerializer.Serialize(new { type = "user", sessionId = "01234567-89ab-4def-8123-456789abcdef", cwd = project, message = new { role = "user", content = "cobalt lighthouse" } }) + "\n");
        File.WriteAllText(Path.Combine(project, "invalid.jsonl"), "{broken\n");
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var indexer = new HistoryIndexer(catalog);
        AgentDefinition[] agents = [new("claude", "Claude", "claude", [], _root)];
        var first = indexer.Refresh(agents);
        Assert.Equal(1, first.Imported);
        Assert.Equal(1, first.Failed);
        Assert.Equal(0, first.MetadataOnly);
        Assert.Single(first.Warnings);
        var skipped = Assert.Single(first.Skipped!);
        Assert.Equal(("claude", Path.Combine(project, "invalid.jsonl"), 8L), (skipped.Agent.Id, skipped.File.Path, skipped.File.Length));
        Assert.True(skipped.Damaged);
        Assert.Single(catalog.Search("cobalt"));
        var second = indexer.Refresh(agents);
        Assert.Equal(0, second.Imported);
        Assert.Equal(1, second.Unchanged);
        File.AppendAllText(path, JsonSerializer.Serialize(new { type = "assistant", sessionId = "01234567-89ab-4def-8123-456789abcdef", message = new { role = "assistant", content = "new sapphire text" } }) + "\n");
        Assert.Equal(1, indexer.Refresh(agents).Imported);
        Assert.Single(catalog.Search("sapphire"));
    }

    /// <summary>
    /// A home in a WSL distribution is not looked at by a refresh nobody asked for, since that would start the distribution. What the catalog
    /// has of it stands, and the other agents are read. The distribution named here is none, and nothing asks for it.
    /// </summary>
    [Theory]
    [InlineData(@"\\wsl.localhost\sicterm-no-such\home\me\.claude")]
    [InlineData(@"\\WSL$\sicterm-no-such\home\me\.claude")]
    [InlineData("//wsl.localhost/sicterm-no-such/home/me/.claude")]
    public void Refresh_Unasked_LeavesAHomeInADistributionAsTheCatalogHasIt(string home)
    {
        const string id = "01234567-89ab-4def-8123-456789abcdef";
        AgentDefinition there = new("claude", "Claude", "claude", [], home), here = new("claudehere", "Claude", "claude", [], _root, Tool: "claude");
        var project = Path.Combine(_root, "projects", "fixture-project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, id + ".jsonl"), JsonSerializer.Serialize(new { type = "user", sessionId = id, cwd = project, message = new { role = "user", content = "cobalt lighthouse" } }) + "\n");
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        catalog.Upsert(new Conversation(there.Id, id, "There", @"C:\Work", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, home + "/projects/p/" + id + ".jsonl", home, "sapphire"));
        Assert.True(HistoryIndexer.ReadOnlyWhenAsked(there));
        Assert.False(HistoryIndexer.ReadOnlyWhenAsked(here));
        var result = new HistoryIndexer(catalog).Refresh([there, here]);
        Assert.Equal(there, Assert.Single(result.Incomplete!).Agent);
        Assert.Equal((1, 0, 0), (result.Imported, result.Failed, result.MarkedRemoved));
        Assert.Empty(result.Dropped!);
        Assert.False(catalog.Get("claude:" + id)!.RemovedInAgent);
    }

    /// <summary>A transcript read before, whose record now points into a distribution, is not read again, as it is for one that is gone.</summary>
    [Fact]
    public void Refresh_DoesNotLookForARecordedTranscriptInADistribution()
    {
        const string id = "01234567-89ab-4def-8123-456789abcdef";
        var project = Path.Combine(_root, "projects", "fixture-project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, id + ".jsonl"), JsonSerializer.Serialize(new { type = "user", sessionId = id, cwd = project, message = new { role = "user", content = "cobalt lighthouse" } }) + "\n");
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        AgentDefinition agent = new("claude", "Claude", "claude", [], _root);
        Assert.Equal(1, new HistoryIndexer(catalog).Refresh([agent]).Imported);
        IndexResult WithRecordAt(string source)
        {
            catalog.Upsert(catalog.Get("claude:" + id)! with { SourcePath = source });
            return new HistoryIndexer(catalog).Refresh([agent]);
        }
        Assert.Equal((0, 1), WithRecordAt(@"\\wsl.localhost\sicterm-no-such\home\me\.claude\projects\p\" + id + ".jsonl") is var share ? (share.Imported, share.Unchanged) : default);
        Assert.Equal((1, 0), WithRecordAt(Path.Combine(_root, "gone", id + ".jsonl")) is var gone ? (gone.Imported, gone.Unchanged) : default);
    }

    /// <summary>
    /// The same record with no copy here, beside another transcript that is: nothing says the one in the distribution is gone, so the scan
    /// judges nothing, and every row stays as it is until the record leads elsewhere.
    /// </summary>
    [Theory]
    [InlineData(@"\\wsl.localhost\sicterm-no-such\home\me\.claude\projects\p\")]
    [InlineData("//wsl$/sicterm-no-such/home/me/.claude/projects/p/")]
    public void Refresh_KeepsARecordInADistribution_WithNoCopyHere(string there)
    {
        const string kept = "01234567-89ab-4def-8123-456789abcdef", gone = "11234567-89ab-4def-8123-456789abcdef", present = "ec293be8-e3af-4365-8862-633825531a60";
        var project = Path.Combine(_root, "projects", "fixture-project");
        Directory.CreateDirectory(project);
        string PathOf(string id) => Path.Combine(project, id + ".jsonl");
        foreach (var id in (string[])[kept, gone, present])
            File.WriteAllText(PathOf(id), JsonSerializer.Serialize(new { type = "user", sessionId = id, cwd = project, message = new { role = "user", content = "cobalt lighthouse" } }) + "\n");
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        AgentDefinition agent = new("claude", "Claude", "claude", [], _root);
        Assert.Equal(3, new HistoryIndexer(catalog).Refresh([agent]).Imported);
        catalog.Upsert(catalog.Get("claude:" + kept)! with { SourcePath = there + kept + ".jsonl" });
        File.Delete(PathOf(kept));
        File.Delete(PathOf(gone));
        var result = new HistoryIndexer(catalog).Refresh([agent]);
        Assert.Equal((0, 1, 0), (result.Imported, result.Unchanged, result.MarkedRemoved));
        Assert.Empty(result.Dropped!);
        foreach (var id in (string[])[kept, gone, present]) Assert.False(catalog.Get("claude:" + id)!.RemovedInAgent);
        // The same two with no copy anywhere, once the record no longer leads there: the scan is judged again.
        catalog.Upsert(catalog.Get("claude:" + kept)! with { SourcePath = PathOf(kept) });
        Assert.Equal(["claude:" + kept, "claude:" + gone], new HistoryIndexer(catalog).Refresh([agent]).Dropped!.Order(StringComparer.Ordinal));
        Assert.NotNull(catalog.Get("claude:" + present));
    }

    /// <summary>Of a home in the distribution itself, which is read only when asked for, its own transcripts are looked for as ever.</summary>
    [Fact]
    public void OnlyARecordOutsideItsHome_IsOutOfReach()
    {
        const string there = @"\\wsl.localhost\Ubuntu\home\me\.claude", transcript = there + @"\projects\p\one.jsonl";
        AgentDefinition here = new("claude", "Claude", "claude", [], _root);
        Assert.True(HistoryReader.OutOfReach(here, transcript));
        Assert.False(HistoryReader.OutOfReach(here with { HistoryDirectory = there }, transcript));
        Assert.False(HistoryReader.OutOfReach(here, Path.Combine(_root, "one.jsonl")));
        Assert.False(HistoryReader.OutOfReach(here, "/home/me/.claude/projects/p/one.jsonl"));
        Assert.False(HistoryReader.OutOfReach(here, null));
    }

    [Fact]
    public void Refresh_ImportsOversizedTranscriptsAsMetadataInsteadOfSkippingThem()
    {
        const string smallId = "01234567-89ab-4def-8123-456789abcdef";
        const string largeId = "ec293be8-e3af-4365-8862-633825531a60";
        var project = Path.Combine(_root, "projects", "fixture-project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, smallId + ".jsonl"),
            JsonSerializer.Serialize(new { type = "user", sessionId = smallId, cwd = project, message = new { role = "user", content = "cobalt lighthouse" } }) + "\n");
        var large = Path.Combine(project, largeId + ".jsonl");
        File.WriteAllLines(large, new object[]
        {
            new { type = "user", sessionId = largeId, cwd = project, timestamp = "2026-09-26T16:30:00Z", message = new { role = "user", content = "amber beacon question" } },
            new { type = "assistant", sessionId = largeId, cwd = project, timestamp = "2026-09-26T16:31:00Z", message = new { role = "assistant", content = new string('z', 4096) + " hiddenneedle" } }
        }.Select(row => JsonSerializer.Serialize(row)));
        var original = File.ReadAllBytes(large);
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var indexer = new HistoryIndexer(catalog, fullTextLimit: 2048);
        AgentDefinition[] agents = [new("claude", "Claude", "claude", [], _root)];
        var result = indexer.Refresh(agents);
        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.MetadataOnly);
        Assert.Equal(0, result.Failed);
        Assert.Empty(result.Warnings);
        var entry = catalog.Get("claude:" + largeId)!;
        Assert.False(entry.TextIndexed);
        Assert.Contains("MiB", entry.TextNote);
        Assert.Equal(project, entry.WorkingDirectory);
        Assert.Equal(DateTimeOffset.Parse("2026-09-26T16:31:00Z"), entry.UpdatedAt);
        Assert.StartsWith("You\namber beacon question", entry.Body);
        Assert.Single(catalog.Search("amber beacon"));
        Assert.Empty(catalog.Search("hiddenneedle"));
        Assert.True(catalog.Get("claude:" + smallId)!.TextIndexed);
        Assert.Equal(2, indexer.Refresh(agents).Unchanged);
        Assert.Equal(original, File.ReadAllBytes(large));
    }

    /// <summary>
    /// Many transcripts, parsed several at a time and written one at a time: every one lands once, the bad ones are reported by
    /// path, a second refresh reads none again, and a change to one is picked up on its own.
    /// </summary>
    [Fact]
    public void Refresh_ParsesManyTranscriptsTogetherAndWritesEveryOneOnce()
    {
        var project = Path.Combine(_root, "projects", "fixture-project");
        Directory.CreateDirectory(project);
        var ids = Enumerable.Range(0, 60).Select(index => $"{index:x8}-89ab-4def-8123-456789abcdef").ToArray();
        foreach (var (id, index) in ids.Select((id, index) => (id, index)))
            File.WriteAllText(Path.Combine(project, id + ".jsonl"),
                JsonSerializer.Serialize(new { type = "user", sessionId = id, cwd = project, message = new { role = "user", content = "needle" + index + " " + new string('z', 20_000) } }) + "\n");
        File.WriteAllText(Path.Combine(project, "broken-one.jsonl"), "{broken\n");
        File.WriteAllText(Path.Combine(project, "broken-two.jsonl"), "{broken\n");
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var indexer = new HistoryIndexer(catalog);
        AgentDefinition[] agents = [new("claude", "Claude", "claude", [], _root)];
        var first = indexer.Refresh(agents);
        Assert.Equal((60, 0, 2), (first.Imported, first.Unchanged, first.Failed));
        Assert.Equal(2, first.Warnings.Count);
        Assert.All(first.Warnings, warning => Assert.StartsWith(Path.Combine(project, "broken-"), warning));
        Assert.Equal(60, catalog.Search("", limit: 500).Count);
        Assert.Single(catalog.Search("needle42"));
        Assert.Equal(60, catalog.Fingerprints().Count);
        var second = indexer.Refresh(agents);
        Assert.Equal((0, 60, 2), (second.Imported, second.Unchanged, second.Failed));
        var changed = Path.Combine(project, ids[7] + ".jsonl");
        File.AppendAllText(changed, JsonSerializer.Serialize(new { type = "assistant", sessionId = ids[7], message = new { role = "assistant", content = "sapphire reply" } }) + "\n");
        File.SetLastWriteTimeUtc(changed, File.GetLastWriteTimeUtc(changed).AddSeconds(2));
        var third = indexer.Refresh(agents);
        Assert.Equal((1, 59, 2), (third.Imported, third.Unchanged, third.Failed));
        Assert.Equal(ids[7], Assert.Single(catalog.Search("sapphire")).SessionId);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => indexer.Refresh(agents, cancelled.Token));
    }

    [Fact]
    public void Refresh_KeepsItsFingerprintsInTheCatalogSoANewIndexerReadsOnlyChangedSources()
    {
        const string id = "01234567-89ab-4def-8123-456789abcdef";
        var project = Path.Combine(_root, "projects", "fixture-project");
        Directory.CreateDirectory(project);
        var path = Path.Combine(project, id + ".jsonl");
        File.WriteAllText(path, JsonSerializer.Serialize(new { type = "user", sessionId = id, cwd = project, message = new { role = "user", content = "cobalt lighthouse" } }) + "\n");
        var databasePath = Path.Combine(_root, "catalog.db");
        AgentDefinition[] agents = [new("claude", "Claude", "claude", [], _root)];
        var first = new HistoryIndexer(new ConversationCatalog(databasePath)).Refresh(agents);
        Assert.Equal(1, first.Imported);
        // A new launch: a new catalog object over the same file, and a new indexer with nothing in memory.
        var catalog = new ConversationCatalog(databasePath);
        var indexer = new HistoryIndexer(catalog);
        var second = indexer.Refresh(agents);
        Assert.Equal(0, second.Imported);
        Assert.Equal(1, second.Unchanged);
        Assert.Single(catalog.Search("cobalt"));
        File.AppendAllText(path, JsonSerializer.Serialize(new { type = "assistant", sessionId = id, message = new { role = "assistant", content = "new sapphire text" } }) + "\n");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));
        var third = indexer.Refresh(agents);
        Assert.Equal(1, third.Imported);
        Assert.Equal(0, third.Unchanged);
        Assert.Single(catalog.Search("sapphire"));
        Assert.Equal(1, new HistoryIndexer(new ConversationCatalog(databasePath)).Refresh(agents).Unchanged);
    }
}
