using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The notice of conversation files that could not be read: what it says, and that it says it once.</summary>
public sealed class SkippedHistoryTests : IDisposable
{
    private const string Id = "01234567-89ab-4def-8123-456789abcdef";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-skipped-history-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly AgentDefinition _claude;

    public SkippedHistoryTests()
    {
        _project = Path.Combine(_root, "projects", "p");
        Directory.CreateDirectory(_project);
        _claude = new("claude", "Claude Code", "claude", [], _root);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TheNotice_NamesTheAgentInPlainWords()
    {
        const string damaged = " damaged or incomplete (often after an unexpected shutdown) and couldn't be read. Other conversations are unaffected, and no files were changed.";
        static string Message(params string[] agents) => SkippedHistory.Message([.. agents.Select(agent => (agent, true))]);
        Assert.Equal("Skipped 1 unreadable conversation file", SkippedHistory.Title(1));
        Assert.Equal("Skipped 3 unreadable conversation files", SkippedHistory.Title(3));
        Assert.Equal("A Claude Code history file looks" + damaged, Message("Claude Code"));
        Assert.Equal("An Antigravity history file looks" + damaged, Message("Antigravity"));
        Assert.Equal("2 Codex history files look" + damaged, Message("Codex", "Codex"));
        Assert.Equal("4 history files from Claude Code, Codex and Antigravity look" + damaged, Message("Claude Code", "Codex", "Claude Code", "Antigravity"));
    }

    /// <summary>A file that only could not be opened is not said to be damaged, alone or among others that are.</summary>
    [Fact]
    public void TheNotice_SaysDamageOnlyOfDamagedFiles()
    {
        const string rest = " Other conversations are unaffected, and no files were changed.";
        Assert.Equal("A Claude Code history file could not be read." + rest, SkippedHistory.Message([("Claude Code", false)]));
        Assert.Equal("2 Codex history files could not be read." + rest, SkippedHistory.Message([("Codex", false), ("Codex", false)]));
        Assert.Equal("3 history files from Codex and Claude Code could not be read; 1 looks damaged or incomplete (often after an unexpected shutdown)." + rest,
            SkippedHistory.Message([("Codex", false), ("Claude Code", true), ("Codex", false)]));
        Assert.Equal("3 Codex history files could not be read; 2 look damaged or incomplete (often after an unexpected shutdown)." + rest,
            SkippedHistory.Message([("Codex", true), ("Codex", true), ("Codex", false)]));
    }

    /// <summary>Over refreshes, and over launches with the settings saved between them, a file is told of once, and again when it changed.</summary>
    [Fact]
    public void AFile_IsToldOfOnce_UntilItChanges()
    {
        var damaged = Path.Combine(_project, "damaged.jsonl");
        File.WriteAllText(damaged, "\0\0\0\0\n");
        File.WriteAllText(Path.Combine(_project, Id + ".jsonl"), JsonSerializer.Serialize(new { type = "user", sessionId = Id, message = new { role = "user", content = "cobalt" } }) + "\n\0\0\n");
        var store = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        store.Save(new AppPreferences());
        Assert.Null(store.Load(() => throw new InvalidOperationException()).SkippedHistoryTold);
        IReadOnlyList<(AgentDefinition Agent, HistoryFileStamp File, bool Damaged)> Launch()
        {
            var preferences = store.Load(() => throw new InvalidOperationException());
            var indexer = new HistoryIndexer(new ConversationCatalog(Path.Combine(_root, "catalog.db")));
            var untold = SkippedHistory.Untold(preferences.SkippedHistoryTold ?? [], indexer.Refresh([_claude]).Skipped!);
            if (untold.Count == 0) return untold;
            preferences.SkippedHistoryTold = SkippedHistory.Tell(preferences.SkippedHistoryTold ?? [], [.. untold.Select(item => item.File)]);
            Assert.Empty(SkippedHistory.Untold(preferences.SkippedHistoryTold, indexer.Refresh([_claude]).Skipped!));
            store.Save(preferences);
            return untold;
        }
        // The valid conversation beside it, with a damaged line of its own, is no part of it.
        var (agent, file, isDamaged) = Assert.Single(Launch());
        Assert.True(isDamaged);
        Assert.Equal(("Claude Code", damaged, 5L, File.GetLastWriteTimeUtc(damaged).Ticks), (agent.Name, file.Path, file.Length, file.Written));
        Assert.Empty(Launch());
        File.SetLastWriteTimeUtc(damaged, File.GetLastWriteTimeUtc(damaged).AddSeconds(3));
        Assert.Single(Launch());
        Assert.Empty(Launch());
        File.AppendAllText(damaged, "\0");
        Assert.Single(Launch());
        Assert.Empty(Launch());
        Assert.Single(store.Load(() => throw new InvalidOperationException()).SkippedHistoryTold!);
    }

    [Fact]
    public void AFileHeldByAnotherProgram_IsSkipped_AndOneThatIsWholeButNotListed_IsNot()
    {
        var held = Path.Combine(_project, "held.jsonl");
        File.WriteAllText(held, "{}\n");
        File.WriteAllText(Path.Combine(_project, "summary-only.jsonl"), "{\"type\":\"summary\"}\n");
        using var hold = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = new HistoryIndexer(new ConversationCatalog(Path.Combine(_root, "catalog.db"))).Refresh([_claude]);
        // Both are failures of the refresh, so nothing is judged gone; only the held one is told of.
        Assert.Equal(2, result.Failed);
        if (!OperatingSystem.IsWindows()) return;
        var skipped = Assert.Single(result.Skipped!);
        Assert.Equal((held, false), (skipped.File.Path, skipped.Damaged));
    }

    /// <summary>An agent whose history as a whole cannot be read is told apart from a conversation's file.</summary>
    [Fact]
    public void AHomeThatCannotBeRead_IsNoSkippedFile()
    {
        File.WriteAllText(Path.Combine(_root, OpenCodeHistoryReader.DatabaseName), "not a database, but as long as the header of one: " + new string('x', 200));
        var result = new HistoryIndexer(new ConversationCatalog(Path.Combine(_root, "catalog.db"))).Refresh([new("opencode", "OpenCode", "opencode", [], _root)]);
        Assert.Equal(1, result.Failed);
        Assert.Empty(result.Skipped!);
        Assert.Equal("opencode", Assert.Single(result.HomesFailed!).Agent.Id);
    }

    [Fact]
    public void WhatWasTold_IsKeptWithinBounds_TheLatestLast()
    {
        var many = Enumerable.Range(0, SkippedHistory.MostTold).Select(index => new HistoryFileStamp("f" + index, 1, 1)).ToList();
        var told = SkippedHistory.Tell(many, [new("f5", 2, 2), new("new", 1, 1)]);
        Assert.Equal(SkippedHistory.MostTold, told.Count);
        Assert.DoesNotContain(new("f0", 1, 1), told);
        Assert.DoesNotContain(new("f5", 1, 1), told);
        Assert.Equal(new HistoryFileStamp[] { new("f5", 2, 2), new("new", 1, 1) }, told.TakeLast(2));
        // The same file read for two agents of one home is told of once.
        Assert.Single(SkippedHistory.Untold([], [(_claude, new("x", 1, 1), true), (_claude with { Id = "other" }, new("x", 1, 1), true)]));
    }
}
