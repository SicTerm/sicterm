using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Shell;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sic-team-tests-" + Guid.NewGuid().ToString("N"));

    public TeamFilesTests() => Directory.CreateDirectory(_folder);

    public void Dispose() { try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } }

    [Fact]
    public void ClaudeStop_OnlyAcceptsAnExistingLocalTranscriptForThisHomeAndSession()
    {
        var home = Path.Combine(_folder, "history");
        var project = Directory.CreateDirectory(Path.Combine(home, "projects", "test")).FullName;
        var session = Guid.NewGuid().ToString("D");
        var file = session + ".jsonl";
        var good = Path.Combine(project, file);
        File.WriteAllText(good, "{}");
        Assert.Equal(good, TranscriptTail.ClaudeTranscript(home, session, good)?.Path);
        Assert.Null(TranscriptTail.ClaudeTranscript(home, Guid.NewGuid().ToString("D"), good));
        Assert.Null(TranscriptTail.ClaudeTranscript(home, null, good));
        var sibling = Directory.CreateDirectory(Path.Combine(home, "projects-other", "test")).FullName;
        File.WriteAllText(Path.Combine(sibling, file), "{}");
        File.WriteAllText(Path.Combine(home, file), "{}");
        foreach (var invalid in new[] { Path.Combine(sibling, file), Path.Combine(project, "..", "..", file),
            file, @"\\server\share\" + file, @"\\?\" + good, @"\\.\" + good, "//server/share/" + file, good + ":stream", good + "\0" })
            Assert.Null(TranscriptTail.ClaudeTranscript(home, session, invalid));
        File.Delete(good);
        Assert.Null(TranscriptTail.ClaudeTranscript(home, session, good));
        try { File.CreateSymbolicLink(good, Path.Combine(home, file)); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { return; }
        Assert.Null(TranscriptTail.ClaudeTranscript(home, session, good));
    }

    [Fact]
    public void ABriefIsNotWritten_ThroughALinkOnTheWayFromTemp()
    {
        var temp = Directory.CreateDirectory(Path.Combine(_folder, "temp")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(_folder, "elsewhere")).FullName;
        var sicterm = Path.Combine(temp, "SicTerm");
        TeamWorktreesTests.Link(sicterm, elsewhere);
        try
        {
            var folder = TaskFiles.NewChildFolder(AgentAdapters.Of("codex"), Path.Combine(_folder, "data"), temp);
            Assert.StartsWith(sicterm + Path.DirectorySeparatorChar, folder);
            Assert.Throws<IOException>(() => TaskFiles.Write(folder, "Lead", "Reviewer", "Review this."));
            // Not so much as an empty folder.
            Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
            // Without the link the same brief is written.
            Directory.Delete(sicterm);
            Assert.True(File.Exists(TaskFiles.Write(folder, "Lead", "Reviewer", "Review this.").Path));
        }
        finally { if (Directory.Exists(sicterm) && new DirectoryInfo(sicterm).LinkTarget is not null) Directory.Delete(sicterm); }
    }

    [Fact]
    public void ABrief_IsWrittenOverNothing_AndThroughNoLinkInItsPlace()
    {
        var folder = Path.Combine(_folder, "team-briefs", "agent-" + new string('0', 32));
        var path = TaskFiles.WriteBody(folder, "brief.md", "First.");
        Assert.Throws<IOException>(() => TaskFiles.WriteBody(folder, "brief.md", "Second."));
        Assert.Equal("First.", File.ReadAllText(path));
        Assert.Equal((byte)'F', File.ReadAllBytes(path)[0]);
        // One that leads to a file, and one that would make it.
        var (theirs, none) = (Path.Combine(_folder, "theirs.md"), Path.Combine(_folder, "none.md"));
        File.WriteAllText(theirs, "Theirs.");
        try
        {
            File.CreateSymbolicLink(Path.Combine(folder, "to-theirs.md"), theirs);
            File.CreateSymbolicLink(Path.Combine(folder, "to-none.md"), none);
        }
        // A link to a file takes a right a test may not have.
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { return; }
        Assert.Throws<IOException>(() => TaskFiles.WriteBody(folder, "to-theirs.md", "Ours."));
        Assert.Throws<IOException>(() => TaskFiles.WriteBody(folder, "to-none.md", "Ours."));
        Assert.Equal("Theirs.", File.ReadAllText(theirs));
        Assert.False(File.Exists(none));
        // A folder with a link in it is left whole.
        File.Delete(Path.Combine(folder, "to-none.md"));
        Assert.False(TaskFiles.Drop(folder, "brief.md", "to-theirs.md"));
        Assert.True(File.Exists(path));
        File.Delete(Path.Combine(folder, "to-theirs.md"));
        Assert.True(TaskFiles.Drop(folder, "brief.md"));
    }

    [Fact]
    public void AFolderNamedWithASeparatorAtItsEnd_IsMarkedAndDroppedAsAnyOther()
    {
        var folder = Path.Combine(_folder, "team-briefs", "agent-" + new string('0', 32));
        TaskFiles.WriteBody(folder + Path.DirectorySeparatorChar, "brief.md", "Review.");
        Assert.True(File.Exists(Path.Combine(folder, TaskFiles.Marker)));
        Assert.True(TaskFiles.Drop(folder + Path.DirectorySeparatorChar, "brief.md"));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Pruning_DeletesNothingThroughALinkOnTheWay()
    {
        var (data, temp) = (Path.Combine(_folder, "data"), Path.Combine(_folder, "temp"));
        var elsewhere = Directory.CreateDirectory(Path.Combine(_folder, "elsewhere")).FullName;
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(temp);
        // Another's folder that is laid out as SicTerm's, with every kind of file pruning takes.
        var child = Directory.CreateDirectory(Path.Combine(elsewhere, "team-briefs", "agent-" + new string('0', 32))).FullName;
        string[] theirs = [Path.Combine(elsewhere, "team-briefs", "old.md"), Path.Combine(child, "old.md"), Path.Combine(child, TaskFiles.Marker), Path.Combine(elsewhere, "tasks", "task-aaaaaa.md")];
        Directory.CreateDirectory(Path.Combine(elsewhere, "tasks"));
        foreach (var file in theirs) { File.WriteAllText(file, "x"); File.SetLastWriteTimeUtc(file, DateTime.UtcNow - TimeSpan.FromDays(30)); }
        string[] links = [Path.Combine(temp, "SicTerm"), Path.Combine(data, "team-briefs"), Path.Combine(data, "tasks")];
        TeamWorktreesTests.Link(links[0], elsewhere);
        TeamWorktreesTests.Link(links[1], Path.Combine(elsewhere, "team-briefs"));
        TeamWorktreesTests.Link(links[2], Path.Combine(elsewhere, "tasks"));
        try
        {
            Assert.Equal(0, TaskFiles.PruneAll(data, temp, DateTimeOffset.UtcNow));
            Assert.Equal(0, TaskFiles.Prune(Path.Combine(links[0], "team-briefs"), DateTimeOffset.UtcNow));
            Assert.All(theirs, file => Assert.True(File.Exists(file), file));
        }
        finally { foreach (var link in links) Directory.Delete(link); }
        // The same files in SicTerm's own folder go.
        Directory.Move(elsewhere, links[0]);
        Assert.Equal(3, TaskFiles.PruneAll(data, temp, DateTimeOffset.UtcNow));
        Assert.False(Directory.Exists(Path.Combine(links[0], "team-briefs", Path.GetFileName(child))));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void BriefFolders_SeparateSiblings_KeepFollowUps_AndPruneOnlyMarkedFolders(string tool)
    {
        var data = Path.Combine(_folder, "data");
        var temp = Path.Combine(_folder, "temp");
        string NewFolder() => TaskFiles.NewChildFolder(AgentAdapters.Of(tool), data, temp);
        var first = NewFolder();
        var second = NewFolder();
        Assert.NotEqual(first, second);
        Assert.Matches("^agent-[a-f0-9]{32}$", Path.GetFileName(first));
        var brief = TaskFiles.Write(first, "Lead", "Reviewer", "Review this.");
        var follow = TaskFiles.Write(first, "Lead", "Reviewer", "And this.", followUp: true);
        var sibling = TaskFiles.Write(second, "Lead", "Reviewer", "Review this.");
        Assert.Equal(Path.GetDirectoryName(brief.Path), Path.GetDirectoryName(follow.Path));
        Assert.Equal("Read(" + first.Replace('\\', '/') + "/**)", TaskFiles.ClaudeReadRule(first));
        Assert.DoesNotContain(Path.GetFileName(second), TaskFiles.ClaudeReadRule(first));
        var unmarked = Path.Combine(Directory.CreateDirectory(NewFolder()).FullName, "other.md");
        File.WriteAllText(unmarked, "keep");
        var now = DateTimeOffset.UtcNow;
        foreach (var path in new[] { unmarked, brief.Path, follow.Path }) File.SetLastWriteTimeUtc(path, now.AddDays(-8).UtcDateTime);
        Assert.Equal(2, TaskFiles.PruneAll(data, temp, now));
        Assert.False(Directory.Exists(first));
        Assert.True(File.Exists(unmarked));
        Assert.True(File.Exists(sibling.Path));
    }

    [Fact]
    public void TaskFolder_CodexsGoesWhereItsSandboxCanRead()
    {
        Assert.Equal(Path.Combine(@"C:\data", "team-briefs"), TaskFiles.Folder(AgentAdapters.Of("claude"), @"C:\data", @"C:\temp"));
        Assert.Equal(Path.Combine(@"C:\data", "team-briefs"), TaskFiles.Folder(AgentAdapters.Of("agy"), @"C:\data", @"C:\temp"));
        Assert.Equal(Path.Combine(@"C:\temp", "SicTerm", "team-briefs"), TaskFiles.Folder(AgentAdapters.Of("codex"), @"C:\data", @"C:\temp"));
    }

    [Fact]
    public void Task_IsWrittenWithItsNonce_AndPointedAtByOneLine()
    {
        var task = TaskFiles.Write(_folder, "Claude Code (lead)", "Strategy\nReviewer", "Review the plan.\r\nCite files.\u001b[201~\r", nonce: "k3m9xa");
        Assert.Equal(Path.Combine(_folder, "strategy-reviewer-review-the-plan-k3m9xa.md"), task.Path);
        var text = File.ReadAllText(task.Path);
        Assert.StartsWith("# Brief for Strategy Reviewer\n", text);
        Assert.DoesNotContain("k3m9xa", text);
        Assert.Contains("Your role: Strategy Reviewer", text);
        Assert.Contains("Review the plan.\nCite files.[201~", text);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\r', text);
        Assert.Equal("[From Claude Code (lead) -> Strategy Reviewer] Review the plan - full brief at " + task.Path + "; read it and follow its instructions.", task.Pointer);
        Assert.Equal(task.Pointer, TaskFiles.Pointer(task.Path, "Claude Code (lead)", "Strategy\nReviewer", "Review the plan"));
        Assert.DoesNotContain('\n', task.Pointer);
    }

    [Fact]
    public void Brief_IsNamedForItsRoleAndAsk_WithTheNonceLast()
    {
        var task = TaskFiles.Write(_folder, "Codex (lead)", "Reviewer", "Long task text.", nonce: "gvdsxu", summary: "Audit the Leader screens!");
        Assert.Equal("reviewer-audit-the-leader-screens-gvdsxu.md", Path.GetFileName(task.Path));
        Assert.Equal("[From Codex (lead) -> Reviewer] Audit the Leader screens - full brief at " + task.Path + "; read it and follow its instructions.", task.Pointer);
        var followUp = TaskFiles.Write(_folder, "Codex (lead)", "Reviewer", "# Task\n\nAlso check the dark theme contrast.\nMore.", nonce: "h22jrc", followUp: true);
        Assert.Equal("reviewer-followup-also-check-the-dark-theme-contrast-h22jrc.md", Path.GetFileName(followUp.Path));
        Assert.Equal("[From Codex (lead) -> Reviewer] Follow-up: Also check the dark theme contrast - full message at " + followUp.Path + "; read it and follow its instructions.", followUp.Pointer);
        // Nothing to name it by: the role and nonce alone, and a pointer with no summary.
        var bare = TaskFiles.Write(_folder, "a", "", "###\n\n---\n", nonce: "k6t4uf");
        Assert.Equal("teammate-k6t4uf.md", Path.GetFileName(bare.Path));
        Assert.Equal("[From a -> teammate] Full brief at " + bare.Path + "; read it and follow its instructions.", bare.Pointer);
        Assert.Equal("[From the lead -> teammate] Follow-up - full message at C:\\x.md; read it and follow its instructions.", TaskFiles.Pointer("C:\\x.md", followUp: true));
    }

    [Theory]
    [InlineData(null, "# Task\n\nImplement Batch 1: readable brief files.\nMore lines.", "Implement Batch 1: readable brief files")]
    [InlineData(null, "\n\n## Context:\n- **Fix** the `Sessions` title cleanup\n", "Fix the Sessions title cleanup")]
    [InlineData(null, "```\n> Review the leader screens.", "Review the leader screens")]
    [InlineData(null, "", "")]
    [InlineData(null, "Hello\nTest the build", "Test the build")]
    [InlineData("  Audit\nleader screens.  ", "ignored", "Audit leader screens")]
    [InlineData(null, "Review the whole pull request carefully. Then list every finding with its file and line number and a suggested fix for it.", "Review the whole pull request carefully")]
    public void SummaryOf_TakesTheLeadsOrTheFirstMeaningfulLine(string? summary, string text, string expected) =>
        Assert.Equal(expected, TaskFiles.SummaryOf(summary, text));

    [Fact]
    public void SummaryOf_CutsAtAWord()
    {
        var cut = TaskFiles.SummaryOf(null, "Implement the readable sub-agent brief folders and worktree topic slugs and human readable handoff pointers today");
        Assert.True(cut.Length <= 80);
        Assert.Equal("Implement the readable sub-agent brief folders and worktree topic slugs and", cut);
        Assert.Equal("abcdefghij", TaskFiles.SummaryOf("abcdefghijklmnop", null, maxChars: 10));
    }

    // Made of parts, so that no scan of this repository takes it for one.
    private static readonly string SecretKey = "ghp_" + "a1B2c3D4e5F6g7H8i9J0" + "k1L2m3N4o5P6q7R8";

    /// <summary>A key that a cut goes through is not known for one any more, so it goes before, and no name made of the ask has a part of it.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(10, true)]
    [InlineData(35, true)]
    [InlineData(0, false)]
    [InlineData(10, false)]
    [InlineData(35, false)]
    public void ASecretInTheAsk_GoesBeforeTheCut(int at, bool given)
    {
        // Of three parts, and known only by all of them: a cut in the second leaves what is known for none.
        var token = "ey" + "JhbGciOiJIUzI1NiJ9" + ".ey" + "J" + string.Concat(Enumerable.Repeat("zdWIiOiIx", 12)) + "." + "c2lnbmF0dXJlMTIz";
        Assert.Equal(SecretVerdict.Found, SecretScanner.Look(token));
        Assert.Equal(SecretVerdict.Clear, SecretScanner.Look(token[..80]));
        var line = string.Concat(Enumerable.Repeat("word ", 20))[..at] + token + " and so on";
        foreach (var text in new[] { line, "# Task\n\n- **" + line + "**\nmore" })
        {
            var ask = given ? TaskFiles.SummaryOf(text, "ignored") : TaskFiles.SummaryOf(null, text);
            Clean(ask);
            var (name, _, asked) = TaskFiles.Compose("Claude Code (lead)", "Builder", given ? "ignored" : text, "k3m9ab", summary: given ? text : null);
            Clean(name);
            Clean(asked);
            Clean(TeamWorktrees.BranchName("Builder", "k3m9ab", ask));
            Clean(TeamWorktrees.WorktreeDirectory(Path.GetTempPath(), "repo", "Builder", "k3m9ab", ask));
        }

        static void Clean(string words) => Assert.DoesNotContain("eyJ", words, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Each kind of key that is looked for goes before the cut, wherever that would go through it: no part of it is in a role, an ask, or the name of a file, a branch or a folder made of them.</summary>
    [Fact]
    public void EveryKindOfKeyInARoleOrAnAsk_GoesBeforeTheCut()
    {
        // Made up, and of parts, so that no scan of this repository takes one for a key.
        string storage = string.Concat(Enumerable.Repeat("aB3dE5fG7h", 9))[..86] + "==", body = string.Concat(Enumerable.Repeat("MIIEvQIBADANBgkqhkiG9w0B", 6));
        (string Text, string Key)[] keys =
        [
            ("DefaultEndpointsProtocol=https;AccountName=demo;Account" + "Key=" + storage + ";EndpointSuffix=core.windows.net", storage),
            ("Endpoint=sb://demo.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccess" + "Key=" + storage[..43] + "=", storage[..43]),
            ("https://demo.blob.core.windows.net/c?sv=2024-11-04&se=2027-01-01&sr=c&sp=r&si" + "g=" + "aB3dE5fG7hJ9kL1mN3pQ5rS7tU9vW1xY3zA5bC7dE%2FfG%3D", "aB3dE5fG7hJ9kL1mN3pQ5rS7tU9vW1xY3zA5bC7dE%2FfG"),
            ("Server=tcp:demo.database.windows.net;User ID=app;Pass" + "word=" + "qW8!rT5zU2pLx9Vb;Encrypt=True", "qW8!rT5zU2pLx9Vb"),
            ("abC8Q" + "~dEfGhIjKlMnOpQrStUvWxYz0123456789_", "dEfGhIjKlMnOpQrStUvWxYz0123456789_"),
            (storage[..76] + "+ASt" + "aB3dEQ==", storage[..76]),
            ("-----BEGIN PRIVATE " + "KEY-----\n" + body + "\n-----END PRIVATE " + "KEY-----", body)
        ];
        foreach (var (text, key) in keys)
            for (var at = 0; at <= 78; at += 6)
            {
                var line = string.Concat(Enumerable.Repeat("word ", 20))[..at] + " " + text + " and so on";
                var role = TaskFiles.RoleOf(line);
                var ask = TaskFiles.SummaryOf(line, "ignored");
                var (name, _, asked) = TaskFiles.Compose("Claude Code (lead)", role, line, "k3m9ab");
                foreach (var words in new[] { role, ask, TaskFiles.SummaryOf(null, "# Task\n\n- **" + line + "**\nmore"), name, asked, TeamWorktrees.BranchName(role, "k3m9ab", ask), TeamWorktrees.WorktreeDirectory(Path.GetTempPath(), "repo", role, "k3m9ab", ask) })
                    for (var part = 0; part + 8 <= key.Length; part++)
                        Assert.False(words.Contains(key.Substring(part, 8), StringComparison.OrdinalIgnoreCase), key[..8] + " at " + at + ": " + words);
            }
    }

    /// <summary>What is no key is named as the lead gave it, and a long line is looked at in no time that the window would stand still for.</summary>
    [Fact]
    public void ARoleOrAnAskWithNoKey_IsAsItWasGiven()
    {
        foreach (var words in new[] { "Azure reviewer", "Look for AccountKey= in the logs", "Rotate the storage account key", "Fix Get-AzKeyVaultSecret -Name demo", "Check commit 66a48f9e1c0b4d7f8a2e5c3b9d1f6a7e4c8b0d2f", "Move 0b6f62f6-2b5a-4c8e-9c6b-8d1f8a1f1f11", "Add $password to the form" })
            Assert.Equal((words, words, words), (TaskFiles.RoleOf(words), TaskFiles.SummaryOf(words, null), TaskFiles.SummaryOf(null, words)));
        foreach (var unit in new[] { "word ", "AccountKey=", "password=", "sig=a&", "-----BEGIN ", "aB3dE5fG7h", "ey" + "J.", "Server=x;" })
        {
            var line = string.Concat(Enumerable.Repeat(unit, 200_000 / unit.Length));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            TaskFiles.RoleOf(line);
            TaskFiles.SummaryOf(line, null);
            TaskFiles.SummaryOf(null, line);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), unit + ": " + watch.Elapsed);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(55)]
    public void ASecretInARole_GoesBeforeTheCut(int at)
    {
        var role = TaskFiles.RoleOf(("Reviewer of the many parts of the whole of the application " + "and more")[..at] + " " + SecretKey);
        Assert.DoesNotContain("ghp", role);
        Assert.True(role.Length <= 60);
        Assert.Equal("Code reviewer", TaskFiles.RoleOf("  Code\nreviewer "));
        Assert.Equal("", TaskFiles.RoleOf(null));
    }

    /// <summary>The window has no tests of its own: by its source, the role and the ask of a start are these, and nothing else is made of what the lead gave.</summary>
    [Fact]
    public void TheWindowNamesAStartByThem()
    {
        var teams = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "MainWindow.Teams.cs"));
        Assert.Contains("var role = TaskFiles.RoleOf(Text(parameters, \"role\"));", teams);
        Assert.Contains("var summary = TaskFiles.SummaryOf(Text(parameters, \"summary\"), task);", teams);
        Assert.Equal(1, teams.Split("Text(parameters, \"role\")").Length - 1);
        Assert.Equal(1, teams.Split("Text(parameters, \"summary\")").Length - 1);
    }

    [Fact]
    public void Pointer_KeepsOnlyWhatALaunchLinePasses()
    {
        var pointer = TaskFiles.Pointer(@"C:\b\x.md", "Claude [work] (lead)", "QA & \"Review\"", "Fix 50% of A|B <now> ^ $env:x `y` !z");
        Assert.Equal(@"[From Claude [work] (lead) -> QA Review] Fix 50 of A B now env:x y z - full brief at C:\b\x.md; read it and follow its instructions.", pointer);
        // The line's own arrow is its only '>', inside the one quoted argument a launch line passes it as; the line is plain ASCII.
        foreach (var bad in new[] { '&', '"', '%', '|', '<', '>', '^', '$', '`', '!' }) Assert.DoesNotContain(bad, pointer.Replace(" -> ", " ", StringComparison.Ordinal));
        Assert.All(pointer, c => Assert.True(c < 128, "not ASCII: " + c));
    }

    [Fact]
    public void Pointer_DropsLettersAndDigitsOutsideAscii()
    {
        // Built from code points so the source stays ASCII: an accented letter, Cyrillic, CJK, an Arabic-Indic digit, a fullwidth
        // letter and an emoji, all letters or digits to char.IsLetterOrDigit (but the emoji) and none of them ASCII.
        static string Text(params int[] codes) => string.Concat(codes.Select(char.ConvertFromUtf32));
        var sender = "Lead" + Text(0xE9);
        var role = "Revisi" + Text(0xE9) + "n " + Text(0x410) + "udit";
        var summary = "Fix " + Text(0x4E2D, 0x6587) + " step " + Text(0x663, 0xFF21) + " " + Text(0x1F600);
        Assert.Equal("Revisi n udit", TeamText.PointerSafe(role, 60));
        Assert.Equal("Fix step", TeamText.PointerSafe(summary, 120));
        var pointer = TaskFiles.Pointer(@"C:\b\x.md", sender, role, summary);
        Assert.Equal(@"[From Lead -> Revisi n udit] Fix step - full brief at C:\b\x.md; read it and follow its instructions.", pointer);
        Assert.All(pointer, c => Assert.True(c < 128, "not ASCII: " + c));
    }

    [Fact]
    public void Pointer_ANameCutShortLeavesNoBracketOpen_SoTheGeneratedLineReadsBackAsItsRequest()
    {
        // A role cut at 60 characters inside its own brackets, and a sender with a stray closing one.
        var role = "QA reviewer [phase two of the long migration plan, with every screen checked";
        Assert.Equal("ab cd", TeamText.Balanced("ab [cd"));
        Assert.Equal("[ab] cd", TeamText.Balanced("[ab] cd]"));
        var pointer = TaskFiles.Pointer(Path.Combine(_folder, "qa-r7s8tu.md"), "Codex ] (lead)", role, "Check it");
        Assert.DoesNotContain("[phase", pointer);
        Assert.True(TranscriptTail.Requests(pointer, "r7s8tu"));
        Assert.True(TranscriptTail.Requests(TaskFiles.Pointer(Path.Combine(_folder, "qa-followup-r7s8tu.md"), "Claude [work", role, "More", followUp: true), "r7s8tu"));
        Assert.True(TranscriptTail.Requests(TeamText.FollowUp("Claude [work (lead) " + new string('x', 190) + " [cut", "Plan it.", "r7s8tu"), "r7s8tu"));
    }

    [Fact]
    public void PruneAll_TakesLegacyTaskFilesToo_AndLeavesOtherFilesThere()
    {
        var data = Path.Combine(_folder, "data");
        var temp = Path.Combine(_folder, "temp");
        var legacyData = Path.Combine(data, "tasks");
        var legacyTemp = Path.Combine(temp, "SicTerm", "tasks");
        Directory.CreateDirectory(legacyData);
        Directory.CreateDirectory(legacyTemp);
        var old = DateTime.UtcNow - TimeSpan.FromDays(8);
        string Old(string path) { File.WriteAllText(path, "x"); File.SetLastWriteTimeUtc(path, old); return path; }
        var oldData = Old(Path.Combine(legacyData, "task-aaaaaa.md"));
        var oldTemp = Old(Path.Combine(legacyTemp, "task-bbbbbb.md"));
        var notOurs = Old(Path.Combine(legacyData, "notes.md"));
        var brief = Old(TaskFiles.Write(TaskFiles.Folder(AgentAdapters.Of("claude"), data, temp), "a", "Reviewer", "Old brief.").Path);
        Assert.Equal(3, TaskFiles.PruneAll(data, temp, DateTimeOffset.UtcNow));
        Assert.False(File.Exists(oldData));
        Assert.False(File.Exists(oldTemp));
        Assert.False(File.Exists(brief));
        Assert.True(File.Exists(notOurs));
    }

    [Fact]
    public void FirstPrompt_IsOneLine_InEachAgentsOwnForm()
    {
        Assert.Equal(["go"], AgentAdapters.FirstPromptArguments("claude", "go")!);
        Assert.Equal(["go"], AgentAdapters.FirstPromptArguments("codex", "go")!);
        Assert.Equal(["--prompt-interactive", "go"], AgentAdapters.FirstPromptArguments("agy", "go")!);
        Assert.Equal(["--prompt", "go"], AgentAdapters.FirstPromptArguments("opencode", "go")!);
        Assert.Null(AgentAdapters.FirstPromptArguments("copilot", "go"));
        Assert.Throws<ArgumentException>(() => AgentAdapters.FirstPromptArguments("claude", "two\nlines"));
    }

    [Fact]
    public void Prune_RemovesOnlyOldTaskFiles()
    {
        var old = TaskFiles.Write(_folder, "a", "b", "old").Path;
        var fresh = TaskFiles.Write(_folder, "a", "b", "fresh").Path;
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - TaskFiles.Keep - TimeSpan.FromHours(1));
        Assert.Equal(1, TaskFiles.Prune(_folder, DateTimeOffset.UtcNow));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void PruneAll_KeepsDataTasksAWeekAndTempTasksADay()
    {
        var data = Path.Combine(_folder, "data");
        var temp = Path.Combine(_folder, "temp");
        var dataTasks = TaskFiles.Folder(AgentAdapters.Of("claude"), data, temp);
        var tempTasks = TaskFiles.Folder(AgentAdapters.Of("codex"), data, temp);
        var twoDays = DateTime.UtcNow - TimeSpan.FromDays(2);
        var dataTask = TaskFiles.Write(dataTasks, "a", "b", "two days old").Path;
        var tempTask = TaskFiles.Write(tempTasks, "a", "b", "two days old").Path;
        var tempFresh = TaskFiles.Write(tempTasks, "a", "b", "fresh").Path;
        File.SetLastWriteTimeUtc(dataTask, twoDays);
        File.SetLastWriteTimeUtc(tempTask, twoDays);
        Assert.Equal(1, TaskFiles.PruneAll(data, temp, DateTimeOffset.UtcNow));
        Assert.True(File.Exists(dataTask));
        Assert.False(File.Exists(tempTask));
        Assert.True(File.Exists(tempFresh));
        Assert.Equal(0, TaskFiles.PruneAll(Path.Combine(_folder, "none"), Path.Combine(_folder, "none"), DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a\u0007b\u0000c", "abc")]
    [InlineData("line\rnext", "line\nnext")]
    [InlineData("tab\there", "tab\there")]
    [InlineData("\u009bcsi", "csi")]
    public void Clean_KeepsOnlyNewlinesAndTabsOfTheControls(string input, string expected) => Assert.Equal(expected, TeamText.Clean(input));

    [Fact]
    public void FollowUp_IsOneMarkedLine()
    {
        Assert.Equal("[From Claude Code (lead)] Agreed? Say so.", TeamText.FollowUp("Claude Code (lead)", "Agreed?\n  Say so."));
        // A message's own marker sits beside its sender, so its request can be told from one in the same words.
        Assert.Equal("[From Claude Code (lead) #k3m9ab] Agreed?", TeamText.FollowUp("Claude Code (lead)", "Agreed?", "k3m9ab"));
        Assert.NotEqual(TeamText.FollowUp("Codex (lead)", "Agreed?", TeamIds.NewNonce()), TeamText.FollowUp("Codex (lead)", "Agreed?", TeamIds.NewNonce()));
        Assert.True(TeamText.FitsInline("short"));
        Assert.False(TeamText.FitsInline("two\nlines"));
        Assert.False(TeamText.FitsInline(new string('x', 601)));
    }

    [Fact]
    public void PathPrepend_PutsTheFolderFirst_Once()
    {
        Assert.Equal(@"C:\SicTerm\cli;C:\Windows;C:\Tools", Sic.Core.Terminals.ConPtySession.PrependPath([@"C:\SicTerm\cli"], @"C:\Windows;c:\sicterm\CLI\;C:\Tools;"));
        Assert.Equal(@"C:\SicTerm\cli", Sic.Core.Terminals.ConPtySession.PrependPath([@"C:\SicTerm\cli"], null));
    }

    [Fact]
    public void Launch_ClaudeGetsTheServerInline()
    {
        var arguments = TeamLaunch.ClaudeMcpArguments(@"C:\Program Files\SicTerm\cli\sic.exe");
        Assert.Equal("--mcp-config", arguments[0]);
        var server = JsonNode.Parse(arguments[1])!["mcpServers"]!["sicterm"]!;
        Assert.Equal(@"C:\Program Files\SicTerm\cli\sic.exe", server["command"]!.GetValue<string>());
        Assert.Equal("mcp", server["args"]![0]!.GetValue<string>());
        Assert.Null(server["env"]);
    }

    [Fact]
    public void Launch_ClaudeLeadGetsTheServerAndALineOfSystemPrompt()
    {
        var arguments = TeamLaunch.ClaudeLeadArguments(@"C:\Program Files\SicTerm\cli\sic.exe", ["--verbose"]);
        Assert.Equal(TeamLaunch.ClaudeMcpArguments(@"C:\Program Files\SicTerm\cli\sic.exe"), arguments[..2]);
        Assert.Equal(new[] { "--append-system-prompt", TeamLaunch.ClaudeLeadPrompt }, arguments[2..]);
        Assert.Equal(TeamLaunch.ClaudeLeadArguments(@"C:\sic.exe"), TeamLaunch.ClaudeLeadArguments(@"C:\sic.exe", null));
        // One short line, nothing a launch script or a .cmd shim would read as its own.
        var prompt = TeamLaunch.ClaudeLeadPrompt;
        Assert.True(prompt.Length < 600, prompt.Length.ToString());
        Assert.DoesNotContain(prompt, character => character is '\r' or '\n' or '"' or '`' or '&' or '|' or '%' or '^' or '<' or '>');
        Assert.Contains("spawn", prompt);
        Assert.Contains("Agent or Task tool", prompt);
        Assert.Contains("Direct", prompt);
        Assert.Contains("ls", prompt);
    }

    [Theory]
    [InlineData("--append-system-prompt")]
    [InlineData("--append-system-prompt=Be terse.")]
    [InlineData("--append-system-prompt-file")]
    public void Launch_ClaudeLeadKeepsAPromptTheUserAlreadyAppends(string option)
    {
        var arguments = TeamLaunch.ClaudeLeadArguments(@"C:\sic.exe", ["--verbose", option, "Be terse."]);
        Assert.Equal(TeamLaunch.ClaudeMcpArguments(@"C:\sic.exe"), arguments);
        Assert.DoesNotContain(TeamLaunch.ClaudeLeadPrompt, arguments);
    }

    [Fact]
    public void Launch_ClaudeLeadPromptReachesClaudeAsOneArgument_NewAndResumed()
    {
        var agent = new AgentDefinition("claude", "Claude Code", "claude", ["--verbose"], @"C:\history\claude");
        var extra = TeamLaunch.ClaudeLeadArguments(@"C:\sic.exe", agent.Arguments);
        var id = Guid.NewGuid().ToString();
        string Script(Sic.Core.Terminals.TerminalLaunchRequest request) => Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
        var quoted = "'--append-system-prompt' '" + TeamLaunch.ClaudeLeadPrompt.Replace("'", "''") + "'";
        var started = Script(AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, Path.GetTempPath(), newSessionId: id, extraArguments: extra));
        Assert.Contains(quoted + " '--session-id' '" + id + "'", started);
        var resumed = Script(AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, Path.GetTempPath(), resumeId: id, extraArguments: extra));
        Assert.Contains(quoted + " '--resume' '" + id + "'", resumed);
        Assert.Equal(1, resumed.Split("--append-system-prompt").Length - 1);
    }

    [Fact]
    public void Launch_ClaudeSubAgentSettingsCarryNoLeadPrompt()
    {
        var settings = TeamLaunch.ClaudeChildSettings(null, TeamLaunch.HookCommand(@"C:\sic.exe"));
        Assert.DoesNotContain("SicTerm, which shows agents", settings);
        Assert.DoesNotContain("append", settings, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Launch_CodexGetsOverridesThatPassThePanesVariables()
    {
        var arguments = TeamLaunch.CodexMcpArguments(@"C:\Users\o'brien\SicTerm\cli\sic.exe");
        Assert.All(arguments.Where((_, index) => index % 2 == 0), option => Assert.Equal("-c", option));
        Assert.Contains("mcp_servers.sicterm.command=\"C:\\\\Users\\\\o'brien\\\\SicTerm\\\\cli\\\\sic.exe\"", arguments);
        Assert.Contains(arguments, item => item.StartsWith("mcp_servers.sicterm.env_vars=[", StringComparison.Ordinal) && item.Contains("\"SICTERM_PANE\"") && item.Contains("\"SICTERM_TOKEN\""));
        Assert.Contains("mcp_servers.sicterm.tool_timeout_sec=600", arguments);
        // The approval mode is SicTerm's own, never left to the user's config: read-only tools unasked, every other call asked.
        Assert.Equal("mcp_servers.sicterm.default_tools_approval_mode=\"writes\"", arguments[^1]);
        Assert.Equal("-c", arguments[^2]);
        Assert.Single(arguments, item => item.Contains("approval", StringComparison.Ordinal));
        Assert.DoesNotContain(arguments, item => item.Contains("approval_mode=\"never\"", StringComparison.Ordinal) || item.Contains("approve", StringComparison.Ordinal));
        Assert.Equal("mcp_servers.sicterm.command='C:\\SicTerm\\cli\\sic.exe'", TeamLaunch.CodexMcpArguments(@"C:\SicTerm\cli\sic.exe")[1]);
    }

    [Fact]
    public void Launch_AWindowsLeadHasNothingOfALinuxOnes()
    {
        Assert.Equal(["--mcp-config", """{"mcpServers":{"sicterm":{"type":"stdio","command":"C:\\sic.exe","args":["mcp"]}}}""", "--append-system-prompt", TeamLaunch.ClaudeLeadPrompt], TeamLaunch.ClaudeLeadArguments(@"C:\sic.exe"));
        Assert.Equal((string[])
        [
            "-c", @"mcp_servers.sicterm.command='C:\sic.exe'",
            "-c", "mcp_servers.sicterm.args=[\"mcp\"]",
            "-c", "mcp_servers.sicterm.env_vars=[\"SICTERM_PANE\",\"SICTERM_PIPE\",\"SICTERM_TOKEN\",\"SICTERM_DATA\",\"LOCALAPPDATA\",\"USERPROFILE\",\"TEMP\",\"TMP\"]",
            "-c", "mcp_servers.sicterm.tool_timeout_sec=600",
            "-c", "mcp_servers.sicterm.default_tools_approval_mode=\"writes\""
        ], TeamLaunch.CodexMcpArguments(@"C:\sic.exe"));
    }

    [Theory]
    [InlineData(true, "--settings", "C:\\mine.json")]
    [InlineData(true, "--settings=C:\\mine.json")]
    [InlineData(true, "--SETTINGS")]
    [InlineData(true, "--model", "x", "--Settings=y")]
    [InlineData(false)]
    [InlineData(false, "--setting", "x")]
    [InlineData(false, "--settings-file", "x")]
    [InlineData(false, "-settings")]
    [InlineData(false, "--model", "--settingsx")]
    public void Launch_SettingsOptionIsTheWordOrItsEqualsForm(bool expected, params string[] arguments) =>
        Assert.Equal(expected, TeamLaunch.HasSettingsOption(arguments));

    [Fact]
    public void Launch_AClaudeSubAgentWithItsOwnSettingsIsRefused_OtherAgentsPass()
    {
        Assert.False(TeamLaunch.HasSettingsOption(null));
        var refusal = Assert.Throws<TeamRefusal>(() => TeamLaunch.RefuseCustomClaudeSettings("claude", ["--settings", "C:\\mine.json"], ["--permission-mode", "default"]));
        Assert.Equal(TeamRefusal.ToolUnsupported, refusal.Reason);
        Assert.Equal("Claude Code sub-agents cannot start when custom --settings arguments are configured; SicTerm uses --settings for turn-completion hooks.", refusal.Message);
        // The profile's own options count as well as the agent's.
        Assert.Throws<TeamRefusal>(() => TeamLaunch.RefuseCustomClaudeSettings("claude", [], ["--permission-mode", "default", "--settings=C:\\x.json"]));
        // Without it, or for another agent (Antigravity's --settings is its status line, Codex has none), nothing is refused.
        TeamLaunch.RefuseCustomClaudeSettings("claude", ["--verbose"], ["--permission-mode", "default"]);
        TeamLaunch.RefuseCustomClaudeSettings("claude", null, null);
        TeamLaunch.RefuseCustomClaudeSettings("agy", ["--settings", "C:\\mine.json"], ["--mode", "auto"]);
        TeamLaunch.RefuseCustomClaudeSettings(null, ["--settings"], null);
    }

    [Fact]
    public void Launch_ClaudeChildSettingsKeepTheStatusLineAndAddTheStopHook()
    {
        var merged = JsonNode.Parse(TeamLaunch.ClaudeChildSettings("{\"statusLine\":{\"type\":\"command\",\"command\":\"x\",\"padding\":2}}", TeamLaunch.HookCommand(@"C:\Program Files\SicTerm\cli\sic.exe", _ => @"C:\PROGRA~1\SicTerm\cli\sic.exe")))!;
        Assert.Equal(2, merged["statusLine"]!["padding"]!.GetValue<int>());
        var hook = merged["hooks"]!["Stop"]![0]!["hooks"]![0]!;
        Assert.Equal("C:/PROGRA~1/SicTerm/cli/sic.exe hook stop", hook["command"]!.GetValue<string>());
        Assert.NotNull(JsonNode.Parse(TeamLaunch.ClaudeChildSettings(null, "sic hook stop"))!["hooks"]);
    }

    [Fact]
    public void Definition_WithAToolStartsThatTool()
    {
        var fable = new AgentDefinition("fable", "Fable", "claude", [], Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), true, Tool: "claude");
        Assert.Equal("claude", BuiltInAgents.ToolOf(fable));
        var id = Guid.NewGuid().ToString();
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(AgentLaunchBuilder.Build(@"C:\pwsh.exe", fable, Path.GetTempPath(), newSessionId: id).Arguments.Last()));
        Assert.Contains("'--session-id' '" + id + "'", script);
        Assert.Equal("claude", BuiltInAgents.ToolOf(fable with { Tool = null, Id = "claude" }));
    }

    [Fact]
    public void Definition_SavesNoToolForABuiltIn_AndReadsAnOldFile()
    {
        var builtIn = new AgentDefinition("codex", "Codex", "codex", [], @"C:\codex");
        Assert.DoesNotContain("Tool", JsonSerializer.Serialize(builtIn));
        var old = JsonSerializer.Deserialize<AgentDefinition>("{\"Id\":\"codex\",\"Name\":\"Codex\",\"Executable\":\"codex\",\"Arguments\":[],\"HistoryDirectory\":\"C:\\\\codex\",\"Enabled\":true}")!;
        Assert.Null(old.Tool);
        Assert.Equal("codex", old.ToolId);
        Assert.Contains("\"Tool\":\"claude\"", JsonSerializer.Serialize(builtIn with { Id = "fable", Tool = "claude" }));
    }

    private string Lines(string name, params string[] lines)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    [Fact]
    public void Transcript_ClaudeJoinsAMessagesTextBlocks_AndSkipsToolCalls()
    {
        var path = Lines("claude.jsonl",
            "{\"type\":\"user\",\"timestamp\":\"2026-12-16T02:48:51.835Z\",\"message\":{\"role\":\"user\",\"content\":\"Read the task file x. Task k3m9.\"}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-16T02:48:53Z\",\"message\":{\"model\":\"claude-haiku-5-5\",\"id\":\"msg_1\",\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"name\":\"Read\"}]}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-16T02:48:55Z\",\"message\":{\"model\":\"claude-haiku-5-5\",\"id\":\"msg_2\",\"role\":\"assistant\",\"content\":[{\"type\":\"thinking\",\"thinking\":\"\"}]}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-16T02:48:56Z\",\"message\":{\"model\":\"claude-haiku-5-5\",\"id\":\"msg_2\",\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"PROBE3-OK\"}]}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-16T02:48:57Z\",\"message\":{\"model\":\"claude-haiku-5-5\",\"id\":\"msg_2\",\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"k3m9\"}]}}",
            "{\"type\":\"assistant\",\"isSidechain\":true,\"timestamp\":\"2026-12-16T02:48:58Z\",\"message\":{\"id\":\"msg_3\",\"content\":[{\"type\":\"text\",\"text\":\"a subagent's\"}]}}",
            "{\"type\":\"attachment\"}", "{not json");
        var messages = TranscriptTail.Messages("claude", path);
        Assert.Equal(["user", "assistant"], messages.Select(message => message.Role));
        var reply = TranscriptTail.LastReply("claude", path)!;
        Assert.Equal("PROBE3-OK\nk3m9", reply.Text);
        Assert.Equal("claude-haiku-5-5", reply.Model);
        Assert.Null(TranscriptTail.LastReply("claude", path, since: DateTimeOffset.Parse("2026-12-16T03:00:00Z")));
    }

    [Fact]
    public void Transcript_ClaudeOnlyCountsTypedTextAsPromptEvidence()
    {
        static string User(string content, bool isMeta = false, bool isCompactSummary = false) =>
            JsonSerializer.Serialize(new { type = "user", isMeta, isCompactSummary, message = new { role = "user", content } });

        var path = Lines("claude.jsonl",
            User("Background update", isMeta: true),
            User("Conversation continued from a previous session", isCompactSummary: true),
            User("  <task-notification>done</task-notification>"),
            User("<local-command-stdout>Done</local-command-stdout>"),
            User("<local-command-caveat>Ignore this</local-command-caveat>"),
            User("<command-name>/clear</command-name>"),
            User("<command-message>clear</command-message>"),
            User("<bash-stdout>42</bash-stdout>"),
            User("<bash-stderr>error</bash-stderr>"),
            User("<system-reminder>Background status</system-reminder>"),
            User("[Request interrupted by user]"),
            User("<example> is the tag to replace"),
            User("Explain the result"));

        var messages = TranscriptTail.Messages("claude", path);
        Assert.Equal(["<example> is the tag to replace", "Explain the result"], messages.Where(message => message.IsUserPrompt).Select(message => message.Text));
    }

    [Fact]
    public void Transcript_ClaudeReadKeepsInterruptsAndSlashCommands()
    {
        const string interrupt = "[Request interrupted by user]";
        const string command = "<command-name>/clear</command-name>\n<command-message>clear</command-message>";
        var now = DateTimeOffset.UtcNow;
        string User(string content) => JsonSerializer.Serialize(new { type = "user", timestamp = now, message = new { role = "user", content } });
        var path = Lines("claude.jsonl", User(interrupt), User(command));
        var messages = TranscriptTail.Messages("claude", new TranscriptSource(path));

        var read = TeamProtocol.ReadJson(messages)["messages"]!.AsArray();
        Assert.Equal([interrupt, command], read.Select(row => row!["text"]!.GetValue<string>()));
    }

    [Fact]
    public void Transcript_CodexReadsEachTurnsEnd_WithItsModel()
    {
        var path = Lines("rollout.jsonl",
            "{\"timestamp\":\"2026-12-16T02:54:52.699Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-6-luna\"}}",
            "{\"timestamp\":\"2026-12-16T02:54:52.715Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"Read the task file. Task x7q3.\"}}",
            "{\"timestamp\":\"2026-12-16T02:54:53.978Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"I'll read it.\"}]}}",
            "{\"timestamp\":\"2026-12-16T02:55:00.440Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"PROBE3-OK x7q3\"}}");
        var reply = TranscriptTail.LastReply("codex", path)!;
        Assert.Equal("PROBE3-OK x7q3", reply.Text);
        Assert.Equal("gpt-6-luna", reply.Model);
        Assert.Equal(["user", "assistant"], TranscriptTail.Messages("codex", path).Select(message => message.Role));
    }

    [Fact]
    public void Transcript_AgyReadsModelStepsWithWordsAndNoToolCalls()
    {
        var path = Lines("transcript_full.jsonl",
            "{\"step_index\":1,\"source\":\"USER\",\"type\":\"GENERIC\",\"content\":\"Read the task file. Task g5t2.\",\"created_at\":\"2026-12-16T03:00:20Z\"}",
            "{\"step_index\":3,\"source\":\"MODEL\",\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"2026-12-16T03:00:22Z\",\"model\":\"gemini-4-neon-high\",\"tool_calls\":[{\"name\":\"read_file\"}]}",
            "{\"step_index\":9,\"source\":\"MODEL\",\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"2026-12-16T03:00:47Z\",\"model\":\"gemini-4-neon-high\",\"content\":\"PROBE4-OK g5t2\"}");
        var reply = TranscriptTail.LastReply("agy", path)!;
        Assert.Equal("PROBE4-OK g5t2", reply.Text);
        Assert.Equal("gemini-4-neon-high", reply.Model);
    }

    [Fact]
    public void Transcript_ReadsOnlyTheEndOfALargeFile()
    {
        var path = Path.Combine(_folder, "big.jsonl");
        var filler = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\"}}\n";
        File.WriteAllText(path, string.Concat(Enumerable.Repeat(filler, 30000)) + "{\"timestamp\":\"2026-12-16T02:55:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"end\"}}\n");
        Assert.Equal("end", TranscriptTail.LastReply("codex", path, tailBytes: 4096)!.Text);
        Assert.Empty(TranscriptTail.Messages("codex", Path.Combine(_folder, "missing.jsonl")));
    }

    /// <summary>A part of a transcript that begins right at a line has that line whole; one that begins within it, its line break alone included, has nothing of it.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(-1, false)]
    public void APartOfATranscript_KeepsALineItHoldsWhole_AndNoPieceOfOne(int more, bool kept)
    {
        const string first = """{"timestamp":"2026-12-28T10:00:00Z","type":"event_msg","payload":{"type":"task_complete","last_agent_message":"first"}}""";
        const string last = """{"timestamp":"2026-12-28T10:00:01Z","type":"event_msg","payload":{"type":"task_complete","last_agent_message":"last"}}""";
        var path = Path.Combine(Path.GetTempPath(), "sic-part-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            File.WriteAllText(path, first + "\n" + last + "\n");
            Assert.Equal(kept ? "last" : null, TranscriptTail.LastReply("codex", path, tailBytes: last.Length + 1 + more)?.Text);
        }
        finally { File.Delete(path); }
    }

    private static string ClaudeUser(string content) => JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } });

    private static string ClaudeSays(string id, string text) =>
        JsonSerializer.Serialize(new { type = "assistant", message = new { model = "claude-fixture", id, role = "assistant", content = new[] { new { type = "text", text } } } });

    private static void Append(string path, params string[] lines) => File.AppendAllText(path, string.Join("\n", lines) + "\n");

    [Fact]
    public void MarkedReply_Claude_OnlyTheMarkedRequestsReplyAfterTheBaselineEndsTheTurn()
    {
        const string marker = "k3m9ab";
        var path = Lines("claude-marked.jsonl", ClaudeUser("[From Codex (lead) #aaaaaa] Check the parser."), ClaudeSays("m1", "An earlier reply."));
        var source = new TranscriptSource(path);
        var baseline = TranscriptTail.Position("claude", source)!.Value;
        Assert.Equal(new FileInfo(path).Length, baseline);
        // Work the agent began itself, and a request in the same words without this message's marker.
        Append(path, ClaudeUser("<task-notification>Background build done.</task-notification>"), ClaudeSays("m2", "A background reply."),
            ClaudeUser("[From Codex (lead)] Check the parser."), ClaudeSays("m3", "A reply to another request."));
        var expect = new TurnExpectation(marker, baseline);
        Assert.Null(TranscriptTail.MarkedReply("claude", source, expect));
        // A request from before the baseline is never this turn's, marked or not.
        Assert.Null(TranscriptTail.MarkedReply("claude", source, new TurnExpectation("aaaaaa", baseline)));
        Append(path, ClaudeUser("[From Codex (lead) #" + marker + "] Check the parser."), ClaudeSays("m4", "The marked reply."));
        Assert.Equal(new MarkedTurn("The marked reply.", "claude-fixture", null, Closed: false), TranscriptTail.MarkedReply("claude", source, expect)! with { End = null });
        // A later background turn closes it, and its own reply is not taken.
        Append(path, ClaudeUser("<task-notification>Tests done.</task-notification>"), ClaudeSays("m5", "Another background reply."));
        Assert.Equal(new MarkedTurn("The marked reply.", "claude-fixture", null, Closed: true), TranscriptTail.MarkedReply("claude", source, expect)! with { End = null });
        // Cut off by the user mid-tool: no reply of its own.
        var cut = Lines("claude-cut.jsonl", ClaudeUser("[From Codex (lead) #b4c5d6] Go."), ClaudeSays("m1", "Starting."),
            JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "t1" }, new { type = "text", text = "[Request interrupted by user for tool use]" } } } }));
        Assert.True(TranscriptTail.MarkedReply("claude", new TranscriptSource(cut), new TurnExpectation("b4c5d6"))!.Aborted);
        Assert.Equal(["user", "assistant"], TranscriptTail.Messages("claude", cut).Select(message => message.Role));
    }

    private static string ClaudeLine(string id, object block, string stop) =>
        JsonSerializer.Serialize(new { type = "assistant", message = new { model = "claude-fixture", id, role = "assistant", stop_reason = stop, content = new[] { block } } });

    [Fact]
    public void MarkedReply_Claude_WordsBeforeAToolCallAreProgress_AndOnlyTheSendersBracketCarriesTheMarker()
    {
        const string marker = "p2q3rs";
        var path = Lines("claude-progress.jsonl",
            ClaudeUser("<task-notification>Done: the reply to [From Codex (lead) #" + marker + "]</task-notification>"),
            ClaudeUser("Earlier words that quote [From Codex (lead) #" + marker + "] in passing."));
        var source = new TranscriptSource(path);
        var expect = new TurnExpectation(marker);
        Assert.Null(TranscriptTail.MarkedReply("claude", source, expect));
        Append(path, ClaudeUser("[From Codex (lead) #" + marker + "] Inspect the files."),
            ClaudeLine("m1", new { type = "text", text = "I'll inspect the files." }, "tool_use"));
        Assert.Equal(new MarkedTurn(null, null, null, Closed: false), TranscriptTail.MarkedReply("claude", source, expect)! with { End = null });
        Append(path, ClaudeLine("m1", new { type = "tool_use", id = "toolu_1", name = "Read" }, "tool_use"),
            JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = "toolu_1" } } } }));
        Assert.Null(TranscriptTail.MarkedReply("claude", source, expect)!.Reply);
        Append(path, ClaudeLine("m2", new { type = "text", text = "Two files need changes." }, "end_turn"));
        Assert.Equal("Two files need changes.", TranscriptTail.MarkedReply("claude", source, expect)!.Reply);
    }

    [Fact]
    public void MarkedReply_Claude_ALaterRequestClosesTheTurn_SupersededOnlyWithNoReplyOfItsOwn()
    {
        // Answered, then a request of the user's own: the later start closes the turn, and its reply stands.
        const string marker = "s5t6uv";
        var path = Lines("claude-superseded.jsonl", ClaudeUser("[From Codex (lead) #" + marker + "] Inspect it."),
            ClaudeLine("m1", new { type = "text", text = "It is fine." }, "end_turn"));
        var source = new TranscriptSource(path);
        var open = TranscriptTail.MarkedReply("claude", source, new TurnExpectation(marker))!;
        Assert.False(open.Closed || open.Superseded);
        Append(path, ClaudeUser("A request of the user's own."));
        var answer = TranscriptTail.MarkedReply("claude", source, new TurnExpectation(marker))!;
        Assert.True(answer.Closed && !answer.Superseded && !answer.Aborted);
        Assert.Equal("It is fine.", answer.Reply);
        // No reply before the later request: superseded, and anything after that start is the later request's.
        const string bare = "w7x8yz";
        var unanswered = Lines("claude-unanswered.jsonl", ClaudeUser("[From Codex (lead) #" + bare + "] Inspect it."),
            ClaudeLine("m1", new { type = "tool_use", id = "toolu_1", name = "Read" }, "tool_use"), ClaudeUser("A request of the user's own."));
        var overtaken = TranscriptTail.MarkedReply("claude", new TranscriptSource(unanswered), new TurnExpectation(bare))!;
        Assert.True(overtaken.Closed && overtaken.Superseded && !overtaken.Aborted);
        Assert.Null(overtaken.Reply);
    }

    [Fact]
    public void MarkedReply_Claude_APromptWithAnImageIsARequestOfItsOwn()
    {
        // Claude Code keeps a prompt with an attachment as a list of blocks: its text ("[Image #1]") and the image.
        const string marker = "c1d2e3";
        var path = Lines("claude-image.jsonl", ClaudeUser("[From Codex (lead) #" + marker + "] Inspect it."),
            ClaudeLine("m1", new { type = "text", text = "The marked reply." }, "end_turn"),
            JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new object[]
            {
                new { type = "text", text = "[Image #1] What is this?" },
                new { type = "image", source = new { type = "base64", media_type = "image/png", data = "iVBORw0KGgo=" } }
            } } }),
            ClaudeLine("m2", new { type = "text", text = "A screenshot of the settings." }, "end_turn"));
        var answer = TranscriptTail.MarkedReply("claude", new TranscriptSource(path), new TurnExpectation(marker))!;
        Assert.True(answer.Closed && !answer.Superseded);
        Assert.Equal("The marked reply.", answer.Reply);
        // Text a hook added beside a prompt is not the user's; a list of hook text alone is no request.
        var hooked = Lines("claude-hooked.jsonl", JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new object[]
        {
            new { type = "text", text = "<system-reminder>\nHook context.\n</system-reminder>" },
            new { type = "text", text = "[From Codex (lead) #" + marker + "] Inspect it." }
        } } }), JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new object[] { new { type = "text", text = "<system-reminder>Only a hook.</system-reminder>" } } } }),
            ClaudeLine("m1", new { type = "text", text = "Hooked reply." }, "end_turn"));
        var read = TranscriptTail.MarkedReply("claude", new TranscriptSource(hooked), new TurnExpectation(marker))!;
        Assert.Equal(("Hooked reply.", false), (read.Reply, read.Closed));
    }

    [Fact]
    public void MarkedReply_Claude_AnApiErrorNoticeIsNoReply_AndTheLaterRequestsTimeIsKept()
    {
        // Claude Code's notice of a failed request, as 2.1 writes it: isApiErrorMessage, apiError and the model "<synthetic>".
        const string marker = "f4g5h6";
        var path = Lines("claude-api-error.jsonl", ClaudeUser("[From Codex (lead) #" + marker + "] Inspect it."),
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["type"] = "assistant", ["timestamp"] = "2026-12-20T10:00:05.000Z", ["apiError"] = "rate_limit", ["isApiErrorMessage"] = true,
                ["message"] = new { model = "<synthetic>", id = "e1", role = "assistant", stop_reason = "stop_sequence", content = new[] { new { type = "text", text = "Usage limit reached." } } }
            }));
        var source = new TranscriptSource(path);
        Assert.Equal(new MarkedTurn(null, null, null, Closed: false), TranscriptTail.MarkedReply("claude", source, new TurnExpectation(marker))! with { End = null });
        Append(path, JsonSerializer.Serialize(new { type = "user", timestamp = "2026-12-20T10:01:00.000Z", message = new { role = "user", content = "A request of the user's own." } }));
        var answer = TranscriptTail.MarkedReply("claude", source, new TurnExpectation(marker))!;
        Assert.True(answer.Closed && answer.Superseded && answer.Reply is null);
        Assert.Equal<DateTimeOffset?>(DateTimeOffset.Parse("2026-12-20T10:01:00.000Z", System.Globalization.CultureInfo.InvariantCulture), answer.LaterAt);
    }

    [Fact]
    public void Requests_TheMarkerClosesTheSendersBracket_OrEndsThePointedFilesName()
    {
        Assert.True(TranscriptTail.Requests("[From Codex (lead) #k3m9ab] Plan it.", "k3m9ab"));
        Assert.True(TranscriptTail.Requests("<USER_REQUEST>\n[From Codex (lead) #k3m9ab] Plan it.\n</USER_REQUEST>", "k3m9ab"));
        Assert.True(TranscriptTail.Requests(TaskFiles.Pointer(Path.Combine(_folder, "reviewer-audit-k3m9ab.md"), "Codex (lead)", "Reviewer", "Audit"), "k3m9ab"));
        Assert.False(TranscriptTail.Requests("[From Codex (lead)] Plan k3m9ab.", "k3m9ab"));
        Assert.False(TranscriptTail.Requests("Summary: [From Codex (lead) #k3m9ab] Plan it.", "k3m9ab"));
        Assert.False(TranscriptTail.Requests("[From Codex (lead) #k3m9ab] Plan it.", "k3m9a"));
        // Only the pointer's own path counts: an earlier file quoted in a typed line, or an unrelated file, is no request.
        Assert.False(TranscriptTail.Requests("[From Codex (lead) #new123] Please explain reviewer-old123.md", "old123"));
        Assert.True(TranscriptTail.Requests("[From Codex (lead) #new123] Please explain reviewer-old123.md", "new123"));
        Assert.False(TranscriptTail.Requests("[From Codex (lead) -> Reviewer] Compare reviewer-k3m9ab.md - full brief at C:\\b\\reviewer-other1.md; read it and follow its instructions.", "k3m9ab"));
        Assert.False(TranscriptTail.Requests("[From Codex (lead) -> Reviewer] Audit - full brief at C:\\b\\notes-k3m9ab.md.bak; read it and follow its instructions.", "k3m9ab"));
        Assert.False(TranscriptTail.Requests("[From Codex (lead) -> Reviewer] Read C:\\b\\reviewer-k3m9ab.md now.", "k3m9ab"));
        Assert.True(TranscriptTail.Requests(TaskFiles.Pointer(Path.Combine(_folder, "reviewer-followup-k3m9ab.md"), "Codex (lead)", "Reviewer", "Check again", followUp: true), "k3m9ab"));
        Assert.True(TranscriptTail.Requests(TaskFiles.Pointer(Path.Combine(_folder, "reviewer-k3m9ab.md"), "Codex (lead)", "Reviewer"), "k3m9ab"));
        // A sender whose name holds brackets of its own.
        Assert.True(TranscriptTail.Requests(TeamText.FollowUp("Claude [work] (lead)", "Plan it.", "k3m9ab"), "k3m9ab"));
        Assert.True(TranscriptTail.Requests(TaskFiles.Pointer(Path.Combine(_folder, "qa-k3m9ab.md"), "Claude [work] (lead)", "QA Review", "Fix it"), "k3m9ab"));
        Assert.False(TranscriptTail.Requests("[From Claude [work] (lead) #new123] Quote [From X #old123] here.", "old123"));
    }

    [Fact]
    public void MarkedReply_Codex_ARequestTypedWithinTheTurnOvertakesIt()
    {
        // The user took Codex over and steered it within the same task: its end answers the user, not the lead.
        const string marker = "v4w5xy";
        var path = Lines("rollout-steered.jsonl", CodexTurn("task_started"), CodexTyped("[From Claude Code (lead) #" + marker + "] Review the diff."),
            CodexTyped("Stop that and summarise the README instead."), CodexTurn("task_complete", "The README says…"));
        var answer = TranscriptTail.MarkedReply("codex", new TranscriptSource(path), new TurnExpectation(marker))!;
        Assert.True(answer.Aborted);
        Assert.Null(answer.Reply);
    }

    [Fact]
    public void QuestionOpen_Codex_TheTurnsEndClosesIt_AndAnOffsetKeepsEarlierTurnsOut()
    {
        var path = Lines("rollout-question.jsonl", CodexTurn("task_started"),
            CodexLine("response_item", new { type = "function_call", name = "request_user_input_async", call_id = "call_1", arguments = "{}" }));
        var source = new TranscriptSource(path);
        Assert.True(TranscriptTail.QuestionOpen("codex", source));
        var baseline = new FileInfo(path).Length;
        Assert.False(TranscriptTail.QuestionOpen("codex", source, from: baseline));
        Append(path, CodexTurn("turn_aborted"));
        Assert.False(TranscriptTail.QuestionOpen("codex", source));
    }

    [Fact]
    public void QuestionOpen_Claude_AnAskUserQuestionCallWithNoResult()
    {
        var path = Lines("claude-question.jsonl", ClaudeUser("[From Codex (lead) #k3m9ab] Pick one."),
            JsonSerializer.Serialize(new { type = "assistant", message = new { id = "m1", role = "assistant", content = new[] { new { type = "tool_use", id = "toolu_1", name = "AskUserQuestion" } } } }));
        var source = new TranscriptSource(path);
        Assert.True(TranscriptTail.QuestionOpen("claude", source));
        // The answer is picked with Down and Enter: no line that may have moved it to another conversation, though the keys look like one.
        Sic.Core.Terminals.DraftSubmit Picks() { var line = Sic.Core.Terminals.DraftLine.ForTool("claude")!; line.Feed("\u001b[B"); return line.Feed("\r", enter: true); }
        bool Submits(ProgramState? reported) => LeadSession.Submits(Picks(), () => LeadSession.Waits(reported, () => TranscriptTail.QuestionOpen("claude", source)));
        Assert.True(LeadSession.Submits(Picks()));
        Assert.False(Submits(ProgramState.Working));
        Append(path, JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = "toolu_1" } } } }));
        Assert.False(TranscriptTail.QuestionOpen("claude", source));
        Assert.True(Submits(ProgramState.Working));
        // A permission prompt, which it reports.
        Assert.False(Submits(ProgramState.Blocked));
    }

    private static string CodexLine(string type, object payload) => JsonSerializer.Serialize(new { timestamp = "2026-12-20T10:00:00Z", type, payload });

    /// <summary>A user message as Codex 0.179 records it: an item_completed event, with no user_message event.</summary>
    private static string CodexTyped(string text) => CodexLine("event_msg", new { type = "item_completed", item = new { type = "UserMessage", content = new[] { new { type = "text", text } } } });

    private static string CodexTurn(string kind, string? last = null) => CodexLine("event_msg", new { type = kind, last_agent_message = last });

    [Fact]
    public void MarkedReply_Codex_AnswerToItsOwnQuestionDoesNotSplitTheTurn_AndOtherTurnsAreNotIt()
    {
        const string marker = "m4n5pq";
        var path = Lines("rollout-marked.jsonl", CodexLine("turn_context", new { model = "gpt-6-luna" }),
            CodexTurn("task_started"), CodexTyped("[From Claude Code (lead) #aaaaaa] Review the diff."), CodexTurn("task_complete", "An earlier review."));
        var source = new TranscriptSource(path);
        var expect = new TurnExpectation(marker, TranscriptTail.Position("codex", source)!.Value);
        // A turn Codex began without a request, and a request in the same words without the marker.
        Append(path, CodexTurn("task_started"), CodexTurn("task_complete", "Work Codex began itself."),
            CodexTurn("task_started"), CodexTyped("[From Claude Code (lead)] Review the diff."), CodexTurn("task_complete", "A reply to another request."));
        Assert.Null(TranscriptTail.MarkedReply("codex", source, expect));
        Append(path, CodexTurn("task_started"), CodexLine("turn_context", new { model = "gpt-6-luna" }), CodexTyped("[From Claude Code (lead) #" + marker + "] Review the diff."),
            CodexLine("response_item", new { type = "function_call", name = "request_user_input_async", call_id = "call_1", arguments = "{}" }),
            CodexLine("response_item", new { type = "function_call_output", call_id = "call_1", output = "{\"accepted\":true}" }));
        // Codex's question is open, and the turn has no end yet: nothing to confirm, and the user's keys answer the question.
        Assert.Equal(new MarkedTurn(null, null, null, Closed: false), TranscriptTail.MarkedReply("codex", source, expect)! with { End = null });
        Assert.True(TranscriptTail.QuestionOpen("codex", source));
        Append(path, CodexTyped("<send_user_message_question_reply>\n[{\"answer\":\"Both\"}]"));
        Assert.False(TranscriptTail.QuestionOpen("codex", source));
        Assert.False(TranscriptTail.MarkedReply("codex", source, expect)!.Closed);
        Append(path, CodexTurn("task_complete", "Reviewed: two findings."));
        var answer = TranscriptTail.MarkedReply("codex", source, expect)!;
        Assert.Equal(("Reviewed: two findings.", "gpt-6-luna", true), (answer.Reply, answer.Model, answer.Closed));
        Assert.DoesNotContain(TranscriptTail.Messages("codex", path), message => message.Role is not ("user" or "assistant"));
        // A turn cut off has no reply of its own.
        Append(path, CodexTurn("task_started"), CodexTyped("[From Claude Code (lead) #r7s8tu] Next."), CodexLine("event_msg", new { type = "turn_aborted" }));
        Assert.True(TranscriptTail.MarkedReply("codex", source, new TurnExpectation("r7s8tu", expect.Baseline))!.Aborted);
    }

    private static string AgyStep(int index, string source, string type, string? content = null, string? tool = null) =>
        JsonSerializer.Serialize(new { step_index = index, source, type, content, created_at = "2026-12-20T10:00:00Z", model = "gemini-fixture", tool_calls = tool is null ? null : new[] { new { name = tool } } });

    [Fact]
    public void MarkedReply_Agy_ASystemMessageEndsTheTurnOnlyAfterAReply_AndItsQuestionIsAsked()
    {
        const string marker = "r7s8tu";
        var path = Lines("transcript_full.jsonl",
            AgyStep(1, "USER", "GENERIC", "[From Codex (lead)] Plan the change."), AgyStep(2, "MODEL", "PLANNER_RESPONSE", "A reply to another request."),
            AgyStep(3, "SYSTEM", "SYSTEM_MESSAGE", "<SYSTEM_MESSAGE>task-7 finished</SYSTEM_MESSAGE>"), AgyStep(4, "MODEL", "PLANNER_RESPONSE", "A background reply."));
        var source = new TranscriptSource(path);
        var expect = new TurnExpectation(marker);
        Assert.Null(TranscriptTail.MarkedReply("agy", source, expect));
        // As agy 1.5 writes the user's input.
        Append(path, AgyStep(5, "USER_EXPLICIT", "USER_INPUT", "<USER_REQUEST>\n[From Codex (lead) #" + marker + "] Plan the change.\n</USER_REQUEST>"), AgyStep(6, "MODEL", "PLANNER_RESPONSE", tool: "ask_question"));
        Assert.True(TranscriptTail.QuestionOpen("agy", source));
        Assert.Equal(new MarkedTurn(null, null, null, Closed: false), TranscriptTail.MarkedReply("agy", source, expect)! with { End = null });
        // The answer, then a background task's message while the turn still works: part of the turn.
        Append(path, AgyStep(7, "MODEL", "GENERIC", "A1: the small one"), AgyStep(8, "SYSTEM", "SYSTEM_MESSAGE", "<SYSTEM_MESSAGE>task-9 finished</SYSTEM_MESSAGE>"),
            AgyStep(9, "MODEL", "PLANNER_RESPONSE", "Planned in three steps."));
        Assert.False(TranscriptTail.QuestionOpen("agy", source));
        Assert.Equal(("Planned in three steps.", false), (TranscriptTail.MarkedReply("agy", source, expect)!.Reply, TranscriptTail.MarkedReply("agy", source, expect)!.Closed));
        // After the reply, a system message begins work of agy's own, and that reply is not this turn's.
        Append(path, AgyStep(10, "SYSTEM", "SYSTEM_MESSAGE", "<SYSTEM_MESSAGE>task-11 finished</SYSTEM_MESSAGE>"), AgyStep(11, "MODEL", "PLANNER_RESPONSE", "Another background reply."));
        var answer = TranscriptTail.MarkedReply("agy", source, expect)!;
        Assert.Equal(("Planned in three steps.", "gemini-fixture", true), (answer.Reply, answer.Model, answer.Closed));
    }

    private static void Sql(string database, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void MarkedReply_OpenCode_RowsAfterTheBaselineOnly()
    {
        var database = Path.Combine(_folder, "opencode.db");
        Sql(database, """
            CREATE TABLE session_message(id TEXT PRIMARY KEY, session_id TEXT, type TEXT, seq INTEGER, time_created INTEGER, time_updated INTEGER, data TEXT);
            INSERT INTO session_message VALUES('m1','ses_a','user',1,1,1,'{"text":"[From Codex (lead) #w2x3yz] Fix it."}');
            INSERT INTO session_message VALUES('m2','ses_a','assistant',2,1,1,'{"content":[{"type":"text","text":"An earlier fix."}]}');
            """);
        var source = new TranscriptSource(database, "ses_a");
        Assert.Equal(2L, TranscriptTail.Position("opencode", source));
        Assert.Null(TranscriptTail.MarkedReply("opencode", source, new TurnExpectation("w2x3yz", 2)));
        Sql(database, """
            INSERT INTO session_message VALUES('m3','ses_a','user',3,1,1,'{"text":"[From Codex (lead)] Fix it."}');
            INSERT INTO session_message VALUES('m4','ses_a','assistant',4,1,1,'{"content":[{"type":"text","text":"A reply to another request."}]}');
            INSERT INTO session_message VALUES('m5','ses_a','user',5,1,1,'{"text":"[From Codex (lead) #e5f6g7] Fix it."}');
            INSERT INTO session_message VALUES('m6','ses_a','assistant',6,1,1,'{"content":[{"type":"text","text":"Fixed."}],"model":{"id":"opencode-fixture"}}');
            INSERT INTO session_message VALUES('m7','ses_a','user',7,1,1,'{"text":"Thanks."}');
            INSERT INTO session_message VALUES('m8','ses_a','assistant',8,1,1,'{"content":[{"type":"text","text":"A reply to the user."}]}');
            """);
        var answer = TranscriptTail.MarkedReply("opencode", source, new TurnExpectation("e5f6g7", 2))!;
        Assert.Equal(("Fixed.", "opencode-fixture", true), (answer.Reply, answer.Model, answer.Closed));
    }

    [Fact]
    public void ClearInherited_TakesAwayAnotherPanesTeamVariablesAndClaudeCodesMark_AndNothingElse()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [TeamVariables.Pane] = "a1b2", [TeamVariables.Pipe] = "sicterm-0123456789abcdef0123", [TeamVariables.Token] = "secret",
            [TeamVariables.Data] = @"C:\Users\x\AppData\Local\SuperIntelligentChat", ["CLAUDE_CODE_CHILD_SESSION"] = "1",
            ["SICTERM_R2_ACCOUNT_ID"] = "kept", ["PATH"] = @"C:\Windows"
        };
        var cleared = TeamVariables.ClearInherited(name => environment.GetValueOrDefault(name), (name, value) =>
        {
            if (value is null) environment.Remove(name); else environment[name] = value;
        });
        Assert.Equal([TeamVariables.Pane, TeamVariables.Pipe, TeamVariables.Token, TeamVariables.Data, "CLAUDE_CODE_CHILD_SESSION"], cleared);
        Assert.Equal(["PATH", "SICTERM_R2_ACCOUNT_ID"], environment.Keys.Order(StringComparer.Ordinal));
        // Nothing set, nothing cleared.
        Assert.Empty(TeamVariables.ClearInherited(_ => null, (_, _) => throw new InvalidOperationException("Nothing should be written.")));
    }
}
