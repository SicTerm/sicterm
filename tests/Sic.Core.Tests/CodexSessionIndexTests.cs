using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Xunit;

namespace Sic.Core.Tests;

public sealed class CodexSessionIndexTests : IDisposable
{
    private const string First = "01a10eb9-ccd1-79e3-bf9c-2a884dcec37b";
    private const string Second = "01a14526-de57-7fa0-9c16-259122354299";
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "sic-codex-index-tests-" + Guid.NewGuid().ToString("N"));
    public CodexSessionIndexTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private string IndexPath => Path.Combine(_root, CodexSessionIndex.FileName);

    private static string Line(string id, string? name) => JsonSerializer.Serialize(new { id, thread_name = name, updated_at = "2026-12-17T09:00:00Z" });

    [Fact]
    public void AMissingIndexNamesNothing() => Assert.Empty(CodexSessionIndex.Read(_root));

    [Fact]
    public void TheLastNonEmptyNameOfEachThreadStands_AndBadLinesArePassedOver()
    {
        File.WriteAllLines(IndexPath,
        [
            Line(First, "Respond to greeting"),
            "{broken",
            "",
            "[1,2,3]",
            JsonSerializer.Serialize(new { id = Second }),
            JsonSerializer.Serialize(new { thread_name = "No id" }),
            Line(Second, "Greet user"),
            Line(First, "Review pane layout tests"),
            Line(First, ""),
            Line(Second, "  "),
        ]);
        var names = CodexSessionIndex.Read(_root);
        Assert.Equal(2, names.Count);
        Assert.Equal("Review pane layout tests", names[First]);
        Assert.Equal("Greet user", names[Second]);
    }

    [Fact]
    public void TheIndexIsReadWhileCodexHoldsItOpenForWriting()
    {
        File.WriteAllText(IndexPath, Line(First, "Clear temporary files") + "\n");
        using var held = new FileStream(IndexPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal("Clear temporary files", CodexSessionIndex.Read(_root)[First]);
    }

    [Theory]
    [InlineData(@"C:\x\sessions\2026\12\17\rollout-2026-12-17T09-00-00-01a10eb9-ccd1-79e3-bf9c-2a884dcec37b.jsonl", First)]
    [InlineData(@"C:\x\rollout-short.jsonl", null)]
    [InlineData(@"C:\x\rollout-2026-12-17T09-00-00-not-a-guid-at-all-not-a-guid-at-all-xx.jsonl", null)]
    public void ARolloutNamesItsSessionAtTheEndOfItsFileName(string path, string? expected) => Assert.Equal(expected, CodexSessionIndex.SessionIdOf(path));

    [Fact]
    public void TheIndexerTitlesACodexConversationByItsThreadName_AndARenameImportsItAgain()
    {
        var day = Path.Combine(_root, "sessions", "2026", "12", "17");
        Directory.CreateDirectory(day);
        var rollout = Path.Combine(day, "rollout-2026-12-17T09-00-00-" + First + ".jsonl");
        File.WriteAllLines(rollout, new object[]
        {
            new { type = "session_meta", timestamp = "2026-12-17T09:00:00Z", payload = new { id = First, cwd = _root, timestamp = "2026-12-17T09:00:00Z" } },
            new { type = "response_item", timestamp = "2026-12-17T09:00:01Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text = "Find the cobalt lighthouse" } } } }
        }.Select(row => JsonSerializer.Serialize(row)));
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var indexer = new HistoryIndexer(catalog);
        AgentDefinition[] agents = [new("codex", "Codex", "codex", [], _root)];

        // No index yet: the first request titles it.
        Assert.Equal(1, indexer.Refresh(agents).Imported);
        Assert.Equal("Find the cobalt lighthouse", catalog.GetHeader("codex:" + First)!.Title);

        // Codex names the thread: the rollout itself is unchanged, but it is read again under the name.
        File.WriteAllText(IndexPath, Line(First, "Cobalt lighthouse search") + "\n");
        Assert.Equal(1, indexer.Refresh(agents).Imported);
        Assert.Equal("Cobalt lighthouse search", catalog.GetHeader("codex:" + First)!.Title);

        // Nothing moved: nothing is read.
        var again = indexer.Refresh(agents);
        Assert.Equal(0, again.Imported);
        Assert.Equal(1, again.Unchanged);

        // A rename is the last line for the thread.
        File.AppendAllText(IndexPath, Line(First, "Lighthouse, renamed") + "\n");
        Assert.Equal(1, indexer.Refresh(agents).Imported);
        Assert.Equal("Lighthouse, renamed", catalog.GetHeader("codex:" + First)!.Title);
    }
}
