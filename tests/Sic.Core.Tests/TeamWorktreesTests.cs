using System.Diagnostics;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamWorktreesTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "sic-wt-test-" + Guid.NewGuid().ToString("N")[..8]);

    private string DataDirectory => Path.Combine(_temp, "app data");

    public void Dispose()
    {
        if (!Directory.Exists(_temp)) return;
        try
        {
            // Git's objects are read-only, which Directory.Delete refuses. Links are not followed: one may lead nowhere by now.
            foreach (var file in Directory.EnumerateFiles(_temp, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("Docs Checker", "docs-checker")]
    [InlineData("--force / ..\\escape", "force-escape")]
    [InlineData("   !!!   ", "task")]
    [InlineData(null, "task")]
    [InlineData("A---B___C", "a-b-c")]
    public void Slug_SanitizesToSafeLowercaseAscii(string? input, string expected) =>
        Assert.Equal(expected, TeamWorktrees.Slug(input));

    [Fact]
    public void BranchName_AndSafetyCheck_RejectUnsafeRefs()
    {
        var branch = TeamWorktrees.BranchName("Pass B Builder", "ab12cd");
        Assert.Equal("sicterm/pass-b-builder-ab12cd", branch);
        Assert.True(TeamWorktrees.IsSafeBranchName(branch));
        Assert.False(TeamWorktrees.IsSafeBranchName("main"));
        Assert.False(TeamWorktrees.IsSafeBranchName("sicterm/"));
        Assert.False(TeamWorktrees.IsSafeBranchName("sicterm/-bad"));
        Assert.False(TeamWorktrees.IsSafeBranchName("sicterm/bad-"));
        Assert.False(TeamWorktrees.IsSafeBranchName("sicterm/a..b"));
        Assert.False(TeamWorktrees.IsSafeBranchName("sicterm/a b"));
        Assert.False(TeamWorktrees.IsSafeBranchName("sicterm/a--b"));
        Assert.True(TeamWorktrees.IsSafeBranchName("sicterm/" + new string('a', 64)));
        Assert.False(TeamWorktrees.IsSafeBranchName("sicterm/" + new string('a', 65)));
    }

    [Theory]
    [InlineData("Audit the leader screens", "audit-the-leader")]
    [InlineData("Fix it", "fix-it")]
    [InlineData("Supercalifragilisticexpialidocious words", "supercalifragilistic")]
    [InlineData("  !!! ", "")]
    [InlineData(null, "")]
    public void TopicSlug_IsShortAndCutAtAWord(string? summary, string expected) => Assert.Equal(expected, TeamWorktrees.TopicSlug(summary));

    [Fact]
    public void BranchAndFolder_CarryTheTopic_WithinTheSafeBounds()
    {
        Assert.Equal("sicterm/reviewer-audit-the-leader-gvdsxu", TeamWorktrees.BranchName("Reviewer", "gvdsxu", "Audit the leader screens"));
        Assert.Equal("sicterm/reviewer-gvdsxu", TeamWorktrees.BranchName("Reviewer", "gvdsxu", "  "));
        var longest = TeamWorktrees.BranchName(new string('r', 40), new string('n', 20), "Implement readable sub-agent brief folders and worktree topic slugs");
        Assert.True(TeamWorktrees.IsSafeBranchName(longest), longest);
        Assert.Equal(Path.Combine(TeamWorktrees.Root(_temp), "sicterm-reviewer-audit-the-leader-gvdsxu"), TeamWorktrees.WorktreeDirectory(_temp, "SicTerm", "Reviewer", "gvdsxu", "Audit the leader screens"));
        Assert.True(TeamWorktrees.IsUnderRoot(TeamWorktrees.WorktreeDirectory(_temp, "x", "y", "z", "../../escape ..\\"), TeamWorktrees.Root(_temp)));
    }

    [Fact]
    public void WorktreeDirectory_AndIsUnderRoot_PreventEscapeAndPrefixCollisions()
    {
        var root = TeamWorktrees.Root(_temp);
        var dir = TeamWorktrees.WorktreeDirectory(_temp, "sicterm", "../evil --flag", "ab12cd");
        Assert.True(TeamWorktrees.IsUnderRoot(dir, root));
        Assert.False(TeamWorktrees.IsUnderRoot(root, root));
        Assert.False(TeamWorktrees.IsUnderRoot(root + "-sibling\\child", root));
        Assert.False(TeamWorktrees.IsUnderRoot(Path.Combine(root, "..", "outside"), root));
    }

    [Fact]
    public void RelativeSubfolder_PreservesNestedPathsAndIgnoresOutsidePaths()
    {
        var repo = Path.Combine(_temp, "repo");
        Assert.Equal("", TeamWorktrees.RelativeSubfolder(repo, repo));
        Assert.Equal(Path.Combine("src", "Sic.Core"), TeamWorktrees.RelativeSubfolder(repo, Path.Combine(repo, "src", "Sic.Core")));
        Assert.Equal("", TeamWorktrees.RelativeSubfolder(repo, Path.Combine(_temp, "other")));
    }

    [Fact]
    public void EvaluateCleanup_RequiresCleanTreeExpectedBranchAndExactBaseCommit()
    {
        const string branch = "sicterm/editor-aa11bb";
        const string baseCommit = "1111111111111111111111111111111111111111";
        Assert.True(TeamWorktrees.EvaluateCleanup("", branch, branch, baseCommit, baseCommit).Safe);
        Assert.True(TeamWorktrees.EvaluateCleanup("   \r\n", branch + "\n", branch, baseCommit + "\n", baseCommit).Safe);
        Assert.False(TeamWorktrees.EvaluateCleanup(" M src/File.cs\n", branch, branch, baseCommit, baseCommit).Safe);
        Assert.False(TeamWorktrees.EvaluateCleanup("?? untracked.txt\n", branch, branch, baseCommit, baseCommit).Safe);
        Assert.False(TeamWorktrees.EvaluateCleanup("", "other-branch", branch, baseCommit, baseCommit).Safe);
        Assert.False(TeamWorktrees.EvaluateCleanup("", null, branch, baseCommit, baseCommit).Safe);
        Assert.False(TeamWorktrees.EvaluateCleanup("", branch, branch, "2222222222222222222222222222222222222222", baseCommit).Safe);
        Assert.False(TeamWorktrees.EvaluateCleanup("", branch, branch, null, baseCommit).Safe);
    }

    [Fact]
    public void TryRemoveIfClean_RefusesUnsafePathOrBranch()
    {
        var badPath = new TeamWorktree(_temp, Path.Combine(_temp, "not-under-worktrees"), _temp, "sicterm/ok-ab12cd", "deadbeef");
        Assert.False(TeamWorktrees.TryRemoveIfClean(badPath, _temp, DataDirectory).Removed);

        var badBranch = new TeamWorktree(_temp, TeamWorktrees.WorktreeDirectory(_temp, "repo", "role", "ab12cd"), _temp, "main", "deadbeef");
        Assert.False(TeamWorktrees.TryRemoveIfClean(badBranch, _temp, DataDirectory).Removed);
    }

    [Fact]
    public void SpawnSchema_AdvertisesOptionalWorktreeBoolean()
    {
        var spawn = TeamMcpServer.Tools().Select(node => node!.AsObject()).Single(tool => tool["name"]!.GetValue<string>() == TeamProtocol.Spawn);
        var properties = spawn["inputSchema"]!["properties"]!.AsObject();
        Assert.Equal("boolean", properties["worktree"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Create_AndTryRemoveIfClean_WorkEndToEndOnTemporaryGitRepo()
    {
        var repo = Path.Combine(_temp, "repo");
        var sub = Path.Combine(repo, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "hello.txt"), "initial\n");
        Assert.Equal(0, Git(repo, "init", "-b", "main"));
        Assert.Equal(0, Git(repo, "config", "user.email", "test@example.com"));
        Assert.Equal(0, Git(repo, "config", "user.name", "Test User"));
        Assert.Equal(0, Git(repo, "add", "."));
        Assert.Equal(0, Git(repo, "commit", "-m", "initial"));

        // 1. Clean worktree created from nested subfolder is preserved and cleaned up automatically.
        var clean = TeamWorktrees.Create(sub, "Clean Reviewer", _temp, DataDirectory, nonce: "aa11bb", summary: "Audit leader screens");
        Assert.True(Directory.Exists(clean.WorkingDirectory));
        Assert.EndsWith(Path.DirectorySeparatorChar + "sub", clean.WorkingDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("sicterm/clean-reviewer-audit-leader-screens-aa11bb", clean.Branch);
        Assert.EndsWith("repo-clean-reviewer-audit-leader-screens-aa11bb", clean.WorktreePath);
        var removed = TeamWorktrees.TryRemoveIfClean(clean, _temp, DataDirectory);
        Assert.True(removed.Removed, removed.Reason);
        Assert.False(Directory.Exists(clean.WorktreePath));

        // 2. Dirty worktree is kept intact so uncommitted edits are never lost.
        var dirty = TeamWorktrees.Create(repo, "Dirty Editor", _temp, DataDirectory, nonce: "cc22dd");
        File.WriteAllText(Path.Combine(dirty.WorktreePath, "uncommitted.txt"), "keep me\n");
        var keptDirty = TeamWorktrees.TryRemoveIfClean(dirty, _temp, DataDirectory);
        Assert.False(keptDirty.Removed);
        Assert.True(Directory.Exists(dirty.WorktreePath));
        Assert.Contains("uncommitted", keptDirty.Reason, StringComparison.OrdinalIgnoreCase);

        // 3. Committed worktree (HEAD moved from base) is also kept intact for review/merge.
        var ahead = TeamWorktrees.Create(repo, "Committed Editor", _temp, DataDirectory, nonce: "ee33ff");
        File.WriteAllText(Path.Combine(ahead.WorktreePath, "committed.txt"), "new work\n");
        Assert.Equal(0, Git(ahead.WorktreePath, "add", "."));
        Assert.Equal(0, Git(ahead.WorktreePath, "commit", "-m", "worktree commit"));
        var keptAhead = TeamWorktrees.TryRemoveIfClean(ahead, _temp, DataDirectory);
        Assert.False(keptAhead.Removed);
        Assert.True(Directory.Exists(ahead.WorktreePath));
        Assert.Contains("HEAD moved", keptAhead.Reason, StringComparison.OrdinalIgnoreCase);

        // 4. Reset/rebased worktree (HEAD moved backwards to a parent commit, 0 commits ahead of base) is ALSO kept intact!
        File.WriteAllText(Path.Combine(sub, "second.txt"), "second\n");
        Assert.Equal(0, Git(repo, "add", "."));
        Assert.Equal(0, Git(repo, "commit", "-m", "second"));
        var reset = TeamWorktrees.Create(repo, "Reset Editor", _temp, DataDirectory, nonce: "112233");
        Assert.Equal(0, Git(reset.WorktreePath, "reset", "--hard", "HEAD~1"));
        var keptReset = TeamWorktrees.TryRemoveIfClean(reset, _temp, DataDirectory);
        Assert.False(keptReset.Removed);
        Assert.True(Directory.Exists(reset.WorktreePath));
        Assert.Contains("HEAD moved", keptReset.Reason, StringComparison.OrdinalIgnoreCase);

        // 5. Mismatched RepoRoot is refused cleanly before any git removal runs.
        var otherRepo = Path.Combine(_temp, "other-repo");
        Directory.CreateDirectory(otherRepo);
        File.WriteAllText(Path.Combine(otherRepo, "other.txt"), "other\n");
        Assert.Equal(0, Git(otherRepo, "init", "-b", "main"));
        Assert.Equal(0, Git(otherRepo, "config", "user.email", "test@example.com"));
        Assert.Equal(0, Git(otherRepo, "config", "user.name", "Test User"));
        Assert.Equal(0, Git(otherRepo, "add", "."));
        Assert.Equal(0, Git(otherRepo, "commit", "-m", "other"));
        var wrongRepo = dirty with { RepoRoot = otherRepo };
        var refusedRepo = TeamWorktrees.TryRemoveIfClean(wrongRepo, _temp, DataDirectory);
        Assert.False(refusedRepo.Removed);
        Assert.Contains("does not match", refusedRepo.Reason, StringComparison.OrdinalIgnoreCase);

        // Tear down kept test worktrees cleanly before temp cleanup.
        Git(repo, "worktree", "remove", "--force", "--", dirty.WorktreePath);
        Git(repo, "worktree", "remove", "--force", "--", ahead.WorktreePath);
        Git(repo, "worktree", "remove", "--force", "--", reset.WorktreePath);
    }

    /// <summary>A repository with these ignore rules, and a worktree of it.</summary>
    private (string Repo, TeamWorktree Tree) Ignoring(params string[] rules) => Ignoring(rules, "src/a.txt");

    /// <summary>One that also keeps these files.</summary>
    private (string Repo, TeamWorktree Tree) Ignoring(string[] rules, params string[] tracked)
    {
        var repo = Directory.CreateDirectory(Path.Combine(_temp, "ignoring")).FullName;
        Assert.Equal(0, Git(repo, "init", "-b", "main"));
        Put(repo, ".gitignore", string.Join('\n', rules) + "\n");
        foreach (var path in tracked.Append("src/a.txt")) Put(repo, path, "a\n");
        Assert.Equal(0, Git(repo, "add", "."));
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "base"));
        return (repo, TeamWorktrees.Create(repo, "Builder", _temp, DataDirectory));
    }

    private static void Put(string root, string path, string text = "x")
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private string Kept(TeamWorktree tree)
    {
        var kept = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
        Assert.False(kept.Removed, kept.Reason);
        Assert.True(File.Exists(Path.Combine(tree.WorktreePath, "src", "a.txt")));
        Assert.Equal(0, Git(tree.RepoRoot, "rev-parse", "--verify", tree.Branch));
        return kept.Reason;
    }

    private void Goes(TeamWorktree tree)
    {
        var removed = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
        Assert.True(removed.Removed, removed.Reason);
        Assert.False(Directory.Exists(tree.WorktreePath));
        Assert.NotEqual(0, Git(tree.RepoRoot, "rev-parse", "--verify", tree.Branch));
    }

    [Theory]
    [InlineData(".env", ".env")]
    [InlineData("reports/", "reports/deep/find ings é ü 日本.md")]
    [InlineData("*.log", "src/run.log")]
    // Names that hold build output and real work alike.
    [InlineData("artifacts/", "artifacts/review/report.md")]
    [InlineData("build/", "build/notes.md")]
    // A file, not a folder, of a leftover's name.
    [InlineData("target", "target")]
    public void AnIgnoredFileWorthKeeping_KeepsTheWorktree_AndIsNamed(string rule, string file)
    {
        var (_, tree) = Ignoring(rule);
        Put(tree.WorktreePath, file);
        Assert.Equal("Kept worktree: an ignored file would be lost: " + file + ".", Kept(tree));
        Assert.True(File.Exists(Path.Combine(tree.WorktreePath, file)));
        File.Delete(Path.Combine(tree.WorktreePath, file));
        Goes(tree);
    }

    [Fact]
    public void BuildLeftovers_DoNotKeepTheWorktree()
    {
        var (_, tree) = Ignoring("bin/", "obj/", "node_modules/*", "dist/", "target/", "__pycache__/", ".venv/", "artifacts/", "empty/", "*.pyc", ".DS_Store");
        foreach (var file in new[] { "src/bin/Debug/a.dll", "src/obj/a.json", "node_modules/left-pad/index.js", "node_modules/.package-lock.json", "dist/a.js", "target/debug/a", "src/__pycache__/a.pyc",
            ".venv/lib/a.py", "artifacts/bin/a.dll", "artifacts/obj/deep/a.txt", "src/loose.pyc", ".DS_Store" }) Put(tree.WorktreePath, file);
        Directory.CreateDirectory(Path.Combine(tree.WorktreePath, "empty", "inner"));
        Goes(tree);
    }

    [Fact]
    public void AnIgnoredFileInATrackedFolderOfALeftoversName_KeepsTheWorktree()
    {
        // The repository's own scripts are in bin, and what is built goes to a bin of another folder.
        var (_, tree) = Ignoring([".env", "src/bin/", "node_modules/*"], "bin/run.sh", "tools/bin/run.sh");
        foreach (var file in new[] { "src/bin/a.dll", "src/bin/.env", "node_modules/a/bin/.env", "bin/obj/.env" }) Put(tree.WorktreePath, file);
        foreach (var file in new[] { "bin/.env", "tools/bin/deep/.env" })
        {
            Put(tree.WorktreePath, file);
            Assert.Equal("Kept worktree: an ignored file would be lost: " + file + ".", Kept(tree));
            Assert.True(File.Exists(Path.Combine(tree.WorktreePath, file)));
            File.Delete(Path.Combine(tree.WorktreePath, file));
        }
        Goes(tree);
    }

    [Fact]
    public void AWorktreeAnotherPaneIsOpenIn_IsKnown()
    {
        SavedPane In(string folder, HostTarget? host = null) => new("p2", "claude", "", folder, "", Host: host);
        const string top = @"C:\Temp\SicTerm\worktrees\repo-builder-ab12cd";
        var tree = new TeamWorktree(@"C:\repo", top, top + @"\src", "sicterm/builder-ab12cd", "abc");
        Assert.False(TeamWorktrees.IsOpenIn(tree, null, []));
        foreach (var folder in new[] { top, top.ToUpperInvariant() + @"\", top + @"\src", top + @"\src\deep" }) Assert.True(TeamWorktrees.IsOpenIn(tree, HostTarget.Local, [In(@"C:\repo"), In(folder)]), folder);
        Assert.False(TeamWorktrees.IsOpenIn(tree, null, [In(@"C:\repo"), In(top + "2"), In(@"C:\Temp\SicTerm\worktrees"), In("")]));
        // In a distribution, by its own paths, and no other's.
        HostTarget ubuntu = HostTarget.Wsl("Ubuntu"), debian = HostTarget.Wsl("Debian");
        var there = new TeamWorktree("/home/me/repo", "/home/me/w/a", "/home/me/w/a/src", "sicterm/builder-ab12cd", "abc");
        Assert.True(TeamWorktrees.IsOpenIn(there, ubuntu, [In("/home/me/w/a/src", ubuntu)]));
        Assert.False(TeamWorktrees.IsOpenIn(there, ubuntu, [In("/home/me/w/a/src", debian), In("/home/me/w/A", ubuntu), In("/home/me/w", ubuntu), In(top)]));
        // A distribution's pane in a worktree of this PC's, by the path its drive has there.
        WslCapabilities? Known(HostTarget host) => host == ubuntu ? new(1000, "/home/me", Drives: "/mnt") : host == debian ? new(1000, "/home/me", Drives: "/win/drives") : null;
        const string mounted = "/c/Temp/SicTerm/worktrees/repo-builder-ab12cd";
        foreach (var pane in new[] { In("/mnt" + mounted, ubuntu), In("/mnt" + mounted + "/src", ubuntu), In("/mnt" + mounted.ToLowerInvariant(), ubuntu), In("/win/drives" + mounted, debian) })
            Assert.True(TeamWorktrees.IsOpenIn(tree, null, [pane], Known), pane.WorkingDirectory);
        Assert.False(TeamWorktrees.IsOpenIn(tree, HostTarget.Local, [In("/mnt" + mounted + "2", ubuntu), In("/mnt/d/Temp", ubuntu), In("/mnt" + mounted, debian), In("/mnt" + mounted, HostTarget.Wsl("Other")), In("/home/me", ubuntu)], Known));
    }

    /// <summary>By where the folders lead: another way to the worktree, to a folder of it, or to one it is in below.</summary>
    [Fact]
    public void AWorktreeAnotherPaneIsOpenIn_ByAnotherPath_IsKnown()
    {
        if (!OperatingSystem.IsWindows()) return;
        SavedPane In(string folder, HostTarget? host = null) => new("p2", "claude", "", folder, "", Host: host);
        var root = Directory.CreateDirectory(Path.Combine(_temp, "alias-root")).FullName;
        var top = Path.Combine(root, "tree");
        Directory.CreateDirectory(Path.Combine(top, "src", "deep"));
        Directory.CreateDirectory(Path.Combine(root, "tree2"));
        var tree = new TeamWorktree(@"C:\repo", top, top, "sicterm/builder-ab12cd", "abc");
        var links = new[] { "to-tree", "to-src", "to-root", "to-other" }.Select(name => Path.Combine(_temp, name)).ToArray();
        foreach (var (link, target) in links.Zip([top, Path.Combine(top, "src"), root, Path.Combine(root, "tree2")])) Link(link, target);
        var ubuntu = HostTarget.Wsl("Ubuntu");
        var drives = new WslCapabilities(1000, "/home/me", Drives: "/mnt");
        WslCapabilities? Known(HostTarget host) => host == ubuntu ? drives : null;
        try
        {
            string[] inside = [links[0], links[0] + @"\src\deep", links[0] + @"\not-there\yet", links[1], links[1] + @"\deep", links[2] + @"\tree", links[2] + @"\TREE\src", @"\\?\" + top, @"\\?\" + links[1]];
            string[] outside = [links[2], links[3], links[2] + @"\tree2", links[2] + @"\tree3", _temp];
            foreach (var folder in inside) Assert.True(TeamWorktrees.IsOpenIn(tree, null, [In(folder)]), folder);
            foreach (var folder in outside) Assert.False(TeamWorktrees.IsOpenIn(tree, null, [In(folder)]), folder);
            // A distribution's pane goes by the same links, on the drives it has.
            foreach (var folder in inside[..7]) Assert.True(TeamWorktrees.IsOpenIn(tree, HostTarget.Local, [In(drives.FromWindows(folder)!, ubuntu)], Known), folder);
            foreach (var folder in outside) Assert.False(TeamWorktrees.IsOpenIn(tree, null, [In(drives.FromWindows(folder)!, ubuntu)], Known), folder);
            // The worktree itself may be the one that is named another way.
            Assert.True(TeamWorktrees.IsOpenIn(tree with { WorktreePath = links[2] + @"\tree" }, null, [In(top)]));
            // Nothing is looked at on a network or in a distribution's own files.
            Assert.False(TeamWorktrees.IsOpenIn(tree, null, [In(@"\\wsl.localhost\Ubuntu\home\me"), In(@"\\no-such-server\share"), In("")]));
        }
        finally { foreach (var link in links) Directory.Delete(link); }
    }

    [Theory]
    [InlineData("artifacts/new.md", "new", "Kept worktree: an ignored file would be lost: artifacts/new.md.")]
    [InlineData("artifacts/same.md", "changed", "Kept worktree: an ignored file would be lost: artifacts/same.md.")]
    [InlineData("artifacts/bin/out.o", "leftover", null)]
    public void AnIgnoredFileWrittenAfterItsFolderWasLookedAt_KeepsTheWorktree(string file, string content, string? reason)
    {
        var (repo, tree) = Ignoring("artifacts/");
        // Git's status is the same before and after: one entry, the folder.
        foreach (var top in new[] { repo, tree.WorktreePath }) Put(top, "artifacts/same.md");
        try
        {
            TeamWorktrees.Checked = () => Put(tree.WorktreePath, file, content);
            if (reason is null) Goes(tree); else Assert.Equal(reason, Kept(tree));
        }
        finally { TeamWorktrees.Checked = null; }
    }

    [Fact]
    public void TheReason_NamesOneOfEachPlaceFirst_AndCountsTheRest()
    {
        var (_, tree) = Ignoring("artifacts/", "reports/", ".env", "bin/");
        for (var i = 0; i < 10; i++) Put(tree.WorktreePath, "artifacts/f" + i + ".txt");
        Put(tree.WorktreePath, "reports/a.md");
        Put(tree.WorktreePath, ".env");
        Put(tree.WorktreePath, "bin/a.dll");
        var reason = Kept(tree);
        Assert.Matches(@"^Kept worktree: 12 ignored files would be lost: \.env, artifacts/f\d\.txt, reports/a\.md and 9 more\.$", reason);
        Assert.Equal("Builder's worktree was kept: " + reason["Kept worktree: ".Length..] + " Folder: " + tree.WorktreePath, TeamCommsLog.WorktreeKeptWords("Builder", reason, tree.WorktreePath));
    }

    [Fact]
    public void AFileTheMainCheckoutHasJustTheSame_DoesNotKeepTheWorktree_AndAChangedOneDoes()
    {
        var (repo, tree) = Ignoring(".env", "local/", "empty.txt");
        var large = new string('x', 200_000);
        foreach (var root in new[] { repo, tree.WorktreePath })
        {
            Put(root, ".env", "KEY=1");
            Put(root, "local/large.txt", large + "1");
            Put(root, "empty.txt", "");
        }
        // The same length, and another end.
        Put(tree.WorktreePath, "local/large.txt", large + "2");
        Assert.Equal("Kept worktree: an ignored file would be lost: local/large.txt.", Kept(tree));
        Put(tree.WorktreePath, "local/large.txt", large + "1");
        Goes(tree);
        Assert.Equal("KEY=1", File.ReadAllText(Path.Combine(repo, ".env")));
    }

    /// <summary>A link to a folder: a junction on Windows, which needs no right of its own.</summary>
    internal static void Link(string path, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(path, target); return; }
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var word in new[] { "/c", "mklink", "/J", path, target }) start.ArgumentList.Add(word);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    [Fact]
    public void ALinkInAnIgnoredFolder_IsNotFollowed_AndOneInTheMainCheckoutProvesNothing()
    {
        var (repo, tree) = Ignoring("local/", "node_modules");
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        Put(outside, "a.md");
        Directory.CreateDirectory(Path.Combine(tree.WorktreePath, "local"));
        Link(Path.Combine(tree.WorktreePath, "local", "link"), outside);
        Assert.Equal("Kept worktree: an ignored file would be lost: local/link.", Kept(tree));
        Directory.Delete(Path.Combine(tree.WorktreePath, "local", "link"));
        // The main checkout's folder leads into the worktree itself: the one file there is both.
        Put(tree.WorktreePath, "local/a.md");
        Link(Path.Combine(repo, "local"), Path.Combine(tree.WorktreePath, "local"));
        Assert.Equal("Kept worktree: an ignored file would be lost: local/a.md.", Kept(tree));
        File.Delete(Path.Combine(tree.WorktreePath, "local", "a.md"));
        Link(Path.Combine(tree.WorktreePath, "node_modules"), outside);
        // Git leaves a junction where it is, and its folder with it; what it leads to is untouched either way.
        var removed = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
        Assert.True(removed.Removed, removed.Reason);
        Assert.Equal(Directory.Exists(tree.WorktreePath), removed.Reason.EndsWith("Git left links behind in its folder.", StringComparison.Ordinal));
        Assert.Empty(Directory.Exists(tree.WorktreePath) ? Directory.GetFiles(tree.WorktreePath) : []);
        Assert.True(File.Exists(Path.Combine(outside, "a.md")));
        // Directory.Delete removes a junction it comes to but then gives up on the folder that held it, so Dispose finds none.
        foreach (var link in new[] { Path.Combine(repo, "local"), Path.Combine(tree.WorktreePath, "node_modules") }) if (Directory.Exists(link)) Directory.Delete(link);
    }

    [Fact]
    public void MoreIgnoredFilesThanAreGoneThrough_KeepTheWorktree()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "many")).FullName;
        for (var i = 0; i < 6; i++) Put(root, "local/f" + i);
        for (var i = 0; i < 50; i++) Put(root, "node_modules/f" + i);
        Assert.Matches(@"^6 ignored files would be lost: local/f\d, local/f\d, local/f\d and 3 more\.$", WorktreeIgnored.Problem(["local/", "node_modules/"], root, _temp, most: 8));
        Assert.Matches(@"^ignored files would be lost: local/f\d, local/f\d, local/f\d and more\.$", WorktreeIgnored.Problem(["local/", "node_modules/"], root, _temp, most: 5));
        Assert.Equal("it has too many ignored files to go through.", WorktreeIgnored.Problem(["local/"], root, root, most: 5));
        // What is not there, or cannot be told, is not taken for nothing.
        Assert.Equal("an ignored file would be lost: gone.", WorktreeIgnored.Problem(["gone/"], root, _temp));
        var name = "local/" + new string('a', 80) + "/report.md";
        Assert.EndsWith("a/report.md.", WorktreeIgnored.Problem([name], root, _temp));
        Assert.DoesNotContain("local/", WorktreeIgnored.Problem([name], root, _temp));
    }

    [Fact]
    public void Folders_CountAsTheyAreFound()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "wide")).FullName;
        for (var i = 0; i < 6; i++) Directory.CreateDirectory(Path.Combine(root, "local", "a" + i));
        Put(root, "local/z.md");
        // NTFS lists by name: the folders come before the file, and use up what may be looked at.
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal("it has too many ignored files to go through.", WorktreeIgnored.Problem(["local/"], root, _temp, most: 5));
        Assert.Equal("an ignored file would be lost: local/z.md.", WorktreeIgnored.Problem(["local/"], root, _temp, most: 8));
        // Leftovers listed one by one count as well.
        Put(root, "a.pyc");
        string[] listed = ["bin/", "obj/", "a.pyc", "bin/b.dll"];
        Assert.Null(WorktreeIgnored.Problem(listed, root, _temp, most: 4));
        Assert.Equal("it has too many ignored files to go through.", WorktreeIgnored.Problem(listed, root, _temp, most: 3));
    }

    [Theory]
    [InlineData("dist/", "dist", true)]
    [InlineData("local/", "local/dist", true)]
    [InlineData("local/", "local/dist", false)]
    [InlineData("dist/*", "dist/sub", true)]
    public void ARepositoryInAFolderOfLeftovers_KeepsTheWorktree(string rule, string clone, bool asFolder)
    {
        var (_, tree) = Ignoring(rule);
        var at = Directory.CreateDirectory(Path.Combine(tree.WorktreePath, clone)).FullName;
        Put(tree.WorktreePath, clone + "/a.js");
        if (asFolder) Assert.Equal(0, Git(at, "init", "-b", "main"));
        else File.WriteAllText(Path.Combine(at, ".git"), "gitdir: " + Path.Combine(_temp, "elsewhere"));
        var reason = Kept(tree);
        Assert.Equal("Kept worktree: a folder of build leftovers holds a git repository: " + clone + ".", reason);
        Assert.Equal("Kept worktree: a folder of build leftovers holds a git repository.", TeamWorktrees.LogWords(reason));
        foreach (var file in Directory.EnumerateFiles(at, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        // One further in is not looked for.
        Directory.CreateDirectory(Path.Combine(at, "deep"));
        if (asFolder) Directory.Move(Path.Combine(at, ".git"), Path.Combine(at, "deep", ".git")); else File.Move(Path.Combine(at, ".git"), Path.Combine(at, "deep", ".git"));
        if (rule != "dist/*") Goes(tree);
    }

    [Fact]
    public void FilesInTheFolderOfASubmoduleNotFetched_KeepTheWorktree()
    {
        var (repo, _) = Ignoring("bin/");
        using (var git = new Process { StartInfo = new("git") { WorkingDirectory = repo, UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true } })
        {
            foreach (var word in new[] { "rev-parse", "HEAD" }) git.StartInfo.ArgumentList.Add(word);
            git.Start();
            var commit = git.StandardOutput.ReadToEnd().Trim();
            git.WaitForExit();
            Assert.Equal(0, Git(repo, "update-index", "--add", "--cacheinfo", "160000," + commit + ",libs/part é"));
        }
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "submodule"));
        var tree = TeamWorktrees.Create(repo, "Builder", _temp, DataDirectory);
        Assert.True(Directory.Exists(Path.Combine(tree.WorktreePath, "libs", "part é")));
        Put(tree.WorktreePath, "libs/part é/notes.md");
        Assert.Equal("Kept worktree: a submodule's folder in it is not empty.", Kept(tree));
        File.Delete(Path.Combine(tree.WorktreePath, "libs", "part é", "notes.md"));
        Goes(tree);
    }

    [Theory]
    [InlineData("late.md", "Kept worktree: its files changed while they were checked.")]
    [InlineData("late.log", "Kept worktree: its files changed while they were checked.")]
    public void AFileWrittenWhileTheRestWasChecked_KeepsTheWorktree(string file, string reason)
    {
        var (_, tree) = Ignoring("*.log");
        try
        {
            TeamWorktrees.Checked = () => Put(tree.WorktreePath, file);
            Assert.Equal(reason, Kept(tree));
        }
        finally { TeamWorktrees.Checked = null; }
        File.Delete(Path.Combine(tree.WorktreePath, file));
        Goes(tree);
    }

    [Fact]
    public void AFolderGitCannotOpen_KeepsTheWorktree_AndItsOtherWarningsDoNot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (repo, tree) = Ignoring("bin/");
        // A warning of another kind, on every status.
        Assert.Equal(0, Git(repo, "config", "core.autocrlf", "true"));
        var shut = Directory.CreateDirectory(Path.Combine(tree.WorktreePath, "shut"));
        Put(shut.FullName, "work.md");
        var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        void Access(Action<System.Security.AccessControl.DirectorySecurity> change) { var access = shut.GetAccessControl(); change(access); shut.SetAccessControl(access); }
        Access(access => access.AddAccessRule(deny));
        try { Assert.Equal("Kept worktree: git could not open a folder in it.", Kept(tree)); }
        finally { Access(access => access.RemoveAccessRule(deny)); }
        shut.Delete(recursive: true);
        Goes(tree);
    }

    [Fact]
    public void TheLogHasACountOfTheFiles_AndNoName()
    {
        Assert.Equal("Kept worktree: 12 ignored files would be lost.", TeamWorktrees.LogWords("Kept worktree: 12 ignored files would be lost: .env, a would be lost: b.txt, c and 9 more."));
        Assert.Equal("Kept worktree: an ignored file would be lost.", TeamWorktrees.LogWords("Kept worktree: an ignored file would be lost: private.md."));
        foreach (var reason in new[] { "Kept worktree: uncommitted changes remain.", "The host said: no." }) Assert.Equal(reason, TeamWorktrees.LogWords(reason));
    }

    [Fact]
    public void ATeamsKeptWorktrees_AreAllNamedInItsNotice_ByTheHostTheyAreOn()
    {
        var ubuntu = HostTarget.Wsl("Ubuntu");
        var kept = new KeptWorktrees();
        Assert.Null(kept.Take("lead", _ => true));
        kept.Add("lead", HostTarget.Local, @"C:\w\a", "first");
        kept.Add("lead", HostTarget.Local, @"C:\w\a", "again");
        kept.Add("other", HostTarget.Local, @"C:\w\z", "other");
        Assert.Equal(("Worktree kept", "again"), kept.Take("lead", _ => true));
        Assert.Null(kept.Take("lead", _ => true));
        // More of them than Team Comms has lines for, the same path in two distributions, and one that has gone since.
        for (var i = 0; i < 400; i++) kept.Add("lead", ubuntu, "/w/" + i, "line");
        kept.Add("lead", HostTarget.Wsl("Debian"), "/w/0", "line");
        kept.Add("lead", HostTarget.Local, @"C:\w\gone", "line");
        Assert.Equal(("401 worktrees kept", "Ubuntu: /w/0\nUbuntu: /w/1\nUbuntu: /w/2\nand 398 more"), kept.Take("lead", _ => false));
        Assert.Equal(("Worktree kept", "other"), kept.Take("other", _ => true));
    }

    [Fact]
    public void UntrackedWork_KeepsTheWorktree_WhateverTheRepositorysSettingsShow()
    {
        var (repo, tree) = Ignoring("bin/");
        Assert.Equal(0, Git(repo, "config", "status.showUntrackedFiles", "no"));
        Put(tree.WorktreePath, "new.md");
        Assert.Contains("uncommitted", Kept(tree));
    }

    [Theory]
    [InlineData("Builder", "Kept worktree: uncommitted changes remain.", null, "Builder's worktree was kept: uncommitted changes remain. Folder: /w/a")]
    [InlineData(" ", "its lead's pane is closed", "Ubuntu", "The sub-agent's worktree was kept: its lead's pane is closed. Folder in Ubuntu: /w/a")]
    public void AKeptWorktree_IsSaidWithWhyAndWhere(string role, string reason, string? distribution, string words) =>
        Assert.Equal(words, TeamCommsLog.WorktreeKeptWords(role, reason, "/w/a", distribution));

    [Fact]
    public void Create_RefusesImplicitRepositoryEvenWhenItsConfigNamesAWorktree()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_temp, "nested")).FullName;
        Assert.Equal(0, Git(repo, "init", "--bare", "-b", "main"));
        Assert.Equal(0, Git(repo, "--git-dir=.", "config", "core.bare", "false"));
        Assert.Equal(0, Git(repo, "--git-dir=.", "config", "core.worktree", _temp));
        Assert.Equal(0, Git(repo, "--git-dir=.", "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "--allow-empty", "-m", "base"));
        Assert.Equal(0, Git(repo, "-c", "safe.bareRepository=all", "rev-parse", "--show-toplevel"));
        var refusal = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory));
        Assert.Contains("inside a git repository", refusal.Message);
    }

    [Fact]
    public void WorktreeCreationAndRemoval_SkipCheckoutHooksAndFsmonitor()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_temp, "hooks-repo")).FullName;
        Assert.Equal(0, Git(repo, "init", "-b", "main"));
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "--allow-empty", "-m", "base"));
        var hooks = Directory.CreateDirectory(Path.Combine(repo, ".git", "hooks")).FullName;
        var hook = Path.Combine(hooks, "post-checkout");
        var marker = Path.Combine(hooks, "ran");
        File.WriteAllText(hook, "#!/bin/sh\necho ran > \"$(dirname \"$0\")/ran\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.Equal(0, Git(repo, "config", "core.hooksPath", hooks));
        // Newer Git versions also support registering commands outside the hooks directory.
        Assert.Equal(0, Git(repo, "config", "hook.fixture.command", "'" + hook.Replace('\\', '/').Replace("'", "'\\''") + "'"));
        Assert.Equal(0, Git(repo, "config", "hook.fixture.event", "post-checkout"));
        Assert.Equal(0, Git(repo, "checkout", "main"));
        Assert.True(File.Exists(marker));
        File.Delete(marker);
        Assert.Equal(0, Git(repo, "config", "core.fsmonitor", hook.Replace('\\', '/')));

        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        Assert.False(File.Exists(marker));
        var removed = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
        Assert.True(removed.Removed, removed.Reason);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Worktrees_SuppressConfiguredHooksEvenOutsideTheHooksDirectory()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_temp, "config-repo")).FullName;
        Assert.Equal(0, Git(repo, "init", "-b", "main"));
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "--allow-empty", "-m", "base"));
        var marker = Path.Combine(repo, ".git", "configured-hook-ran");
        Assert.Equal(0, Git(repo, "config", "hook.audit.command", "echo ran > \"$(git rev-parse --git-common-dir)/configured-hook-ran\""));
        foreach (var name in new[] { "reference-transaction", "post-index-change", "post-merge" })
            Assert.Equal(0, Git(repo, "config", "--add", "hook.audit.event", name));

        // Older Git has no configured hooks. Where supported, prove the fixture fires on an ordinary ref update.
        if (Git(repo, "hook", "list", "reference-transaction") == 0)
        {
            Assert.Equal(0, Git(repo, "branch", "control"));
            Assert.True(File.Exists(marker));
            File.Delete(marker);
        }
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        Assert.False(File.Exists(marker));
        var removed = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
        Assert.True(removed.Removed, removed.Reason);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Worktrees_RequireAnEmptyRealHooksDirectoryOnCreateAndCleanup()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_temp, "guard-repo")).FullName;
        Assert.Equal(0, Git(repo, "init", "-b", "main"));
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "--allow-empty", "-m", "base"));
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        var hooks = Path.Combine(DataDirectory, "git-hooks");
        Assert.Empty(Directory.EnumerateFileSystemEntries(hooks));
        var foreign = Path.Combine(hooks, "other");
        File.WriteAllText(foreign, "keep");
        var refusal = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Another", _temp, DataDirectory));
        Assert.Contains("git-hooks", refusal.Message);
        Assert.False(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
        Assert.True(Directory.Exists(tree.WorktreePath));
        Assert.Equal("keep", File.ReadAllText(foreign));
        File.Delete(foreign);
        Directory.Delete(hooks);
        Assert.False(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
        Directory.CreateDirectory(hooks);
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);

        Directory.Delete(hooks);
        var target = Directory.CreateDirectory(Path.Combine(_temp, "other")).FullName;
        try { Directory.CreateSymbolicLink(hooks, target); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { return; }
        Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory));
    }

    // ---- a repository's own settings, and where its git files are ----

    /// <summary>A repository with one commit of a file a filter named x is set for, so that a checkout of it would run x's driver.</summary>
    private string Filtered(string name)
    {
        var repo = Directory.CreateDirectory(Path.Combine(_temp, name)).FullName;
        Assert.Equal(0, Git(repo, "init", "-b", "main"));
        Put(repo, ".gitattributes", "*.txt filter=x\n");
        Put(repo, "a.txt", "a\n");
        Assert.Equal(0, Git(repo, "add", "."));
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "base"));
        return repo;
    }

    /// <summary>A command for git's shell that leaves a mark when it runs, and passes what it is given on.</summary>
    private static string Marking(string marker) => "touch '" + marker.Replace('\\', '/') + "'; cat";

    private static string Heads(string repo) => GitOut(repo, "for-each-ref", "--format=%(refname)", "refs/heads").Trim().ReplaceLineEndings("\n");

    private string[] MadeWorktrees() => Directory.Exists(TeamWorktrees.Root(_temp)) ? Directory.GetDirectories(TeamWorktrees.Root(_temp)) : [];

    [Theory]
    [InlineData("filter.x.smudge", "{marker}", "filter.*.smudge")]
    [InlineData("filter.x.clean", "{marker}", "filter.*.clean")]
    [InlineData("filter.x.process", "{marker}", "filter.*.process")]
    [InlineData("Filter.X.Smudge", "{marker}", "filter.*.smudge")]
    [InlineData("core.sshCommand", "{marker}", "core.sshCommand")]
    [InlineData("core.attributesFile", "{repo}/attributes", "core.attributesFile")]
    [InlineData("core.worktree", "{repo}", "core.worktree")]
    [InlineData("extensions.partialClone", "origin", "extensions.partialClone")]
    [InlineData("remote.origin.uploadpack", "{marker}", "remote.*.uploadpack")]
    [InlineData("remote.origin.vcs", "x", "remote.*.vcs")]
    [InlineData("protocol.allow", "always", "protocol.*")]
    [InlineData("protocol.file.allow", "always", "protocol.*")]
    [InlineData("remote.x.promisor", "true", "remote.*.promisor")]
    [InlineData("remote.x.partialclonefilter", "blob:none", "remote.*.partialCloneFilter")]
    [InlineData("core.gitProxy", "{marker}", "core.gitProxy")]
    [InlineData("core.askPass", "{marker}", "core.askPass")]
    [InlineData("credential.helper", "!{marker}", "credential.*")]
    [InlineData("credential.https://example.com.helper", "!{marker}", "credential.*")]
    [InlineData("include.path", "not-there.config", "include.*")]
    [InlineData("extensions.worktreeConfig", "true", "extensions.worktreeConfig")]
    [InlineData("Extensions.WORKTREECONFIG", "false", "extensions.worktreeConfig")]
    [InlineData("lfs.extension.x.smudge", "{marker}", "lfs.*")]
    [InlineData("lfs.standaloneTransferAgent", "x", "lfs.*")]
    [InlineData("lfs.customTransfer.x.path", "{marker}", "lfs.*")]
    public void Create_RefusesARepositoryWhoseOwnSettingsRunCommands_AndRunsNone(string key, string value, string named)
    {
        var repo = Filtered("settings-repo");
        var marker = Path.Combine(_temp, "ran");
        Assert.Equal(0, Git(repo, "config", key, value.Replace("{marker}", Marking(marker)).Replace("{repo}", repo.Replace('\\', '/'))));
        var refusal = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory));
        Assert.Equal(TeamRefusal.Unavailable, refusal.Reason);
        Assert.Contains(named, refusal.Message);
        Assert.False(File.Exists(marker));
        Assert.Empty(MadeWorktrees());
        Assert.Equal("refs/heads/main", Heads(repo));
    }

    [Fact]
    public void Create_RefusesAFilterDriver_ThatWouldRunAsTheWorktreeIsCheckedOut()
    {
        var repo = Filtered("smudge-repo");
        var marker = Path.Combine(_temp, "smudged");
        Assert.Equal(0, Git(repo, "config", "filter.x.smudge", Marking(marker)));
        // Shown to run on a checkout of the file, as it would for the worktree's.
        File.Delete(Path.Combine(repo, "a.txt"));
        Assert.Equal(0, Git(repo, "checkout", "--", "a.txt"));
        Assert.True(File.Exists(marker));
        File.Delete(marker);
        Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory));
        Assert.False(File.Exists(marker));
        Assert.Empty(MadeWorktrees());
        Assert.Equal(1, GitOut(repo, "worktree", "list", "--porcelain").Split('\n').Count(line => line.StartsWith("worktree ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Create_RefusesAnUnsafeSetting_InAnIncludedFileAndInAWorktreesOwnSettings()
    {
        var repo = Filtered("included-repo");
        var marker = Path.Combine(_temp, "included-ran");
        File.WriteAllText(Path.Combine(repo, ".git", "extra.config"), "[filter \"x\"]\n\tclean = " + Marking(marker) + "\n");
        Assert.Equal(0, Git(repo, "config", "include.path", "extra.config"));
        Assert.Contains("include.*", Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory)).Message);
        Assert.Equal(0, Git(repo, "config", "--unset", "include.path"));
        Assert.Equal(0, Git(repo, "config", "core.repositoryFormatVersion", "1"));
        Assert.Equal(0, Git(repo, "config", "extensions.worktreeConfig", "true"));
        Assert.Equal(0, Git(repo, "config", "--worktree", "filter.x.process", Marking(marker)));
        // Whatever is in them, and with none there: the new worktree's could be written before its files are checked out.
        Assert.Contains("extensions.worktreeConfig", Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory)).Message);
        File.Delete(Path.Combine(repo, ".git", "config.worktree"));
        Assert.Contains("extensions.worktreeConfig", Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory)).Message);
        Assert.False(File.Exists(marker));
        Assert.Empty(MadeWorktrees());
    }

    [Theory]
    [InlineData("lfs.repositoryformatversion", true)]
    [InlineData("LFS.RepositoryFormatVersion", true)]
    [InlineData("lfs.https://example.com/me/repo.git/info/lfs.access", true)]
    [InlineData("lfs.https://example.com/me/repo.git/info/lfs.locksverify", true)]
    [InlineData("Lfs.https://Example.com/Me.LocksVerify", true)]
    [InlineData("lfs.access", false)]
    [InlineData("lfs.locksverify", false)]
    [InlineData("lfs..access", false)]
    [InlineData("lfs.x.repositoryformatversion", false)]
    [InlineData("lfs.extension.x.smudge", false)]
    [InlineData("lfs.extension.x.clean", false)]
    [InlineData("LFS.Extension.X.Smudge", false)]
    [InlineData("lfs.standalonetransferagent", false)]
    [InlineData("lfs.https://example.com/.standalonetransferagent", false)]
    [InlineData("lfs.customtransfer.x.path", false)]
    [InlineData("lfs.customtransfer.x.args", false)]
    [InlineData("lfs.url", false)]
    [InlineData("lfs.pushurl", false)]
    [InlineData("lfs.storage", false)]
    [InlineData("lfs.https://example.com/.accessx", false)]
    [InlineData("lfsx.extension.x.smudge", true)]
    public void OfGitLfsSettings_OnlyTheOnesItWritesByItself_AreTaken(string key, bool taken) =>
        Assert.Equal(taken ? null : "lfs.*", TeamWorktrees.UnsafeSetting(key));

    /// <summary>Git LFS as the user has it set up, whose filter runs what the repository's settings say an extension is.</summary>
    [Fact]
    public void Create_RefusesAGitLfsExtension_AndTakesTheSettingsLfsWritesByItself()
    {
        string[] lfs = ["-c", "filter.lfs.clean=git-lfs clean -- %f", "-c", "filter.lfs.smudge=git-lfs smudge -- %f", "-c", "filter.lfs.required=true"];
        var marker = Path.Combine(_temp, "lfs-ran");
        var repo = Directory.CreateDirectory(Path.Combine(_temp, "lfs-repo")).FullName;
        // Git for Windows brings it; a Linux may not have it.
        if (Git(repo, "lfs", "version") != 0) return;
        Assert.Equal(0, Git(repo, "init", "-b", "main"));
        Put(repo, ".gitattributes", "*.bin filter=lfs -text\n");
        Put(repo, "a.bin", "data\n");
        // It is named in the file git keeps only when it changes what it is given.
        Assert.Equal(0, Git(repo, "config", "lfs.extension.x.clean", "tr a-z A-Z"));
        // Lfs parts its command at every space and knows no quotes.
        var script = Path.Combine(_temp, "smudge.sh");
        File.WriteAllText(script, "touch '" + marker.Replace('\\', '/') + "'\ntr A-Z a-z\n");
        Assert.Equal(0, Git(repo, "config", "lfs.extension.x.smudge", "sh " + script.Replace('\\', '/')));
        Assert.Equal(0, Git(repo, "config", "lfs.extension.x.priority", "0"));
        Assert.Equal(0, Git(repo, [.. lfs, "add", "."]));
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "base"));
        Assert.Contains("ext-0-x", GitOut(repo, "show", "HEAD:a.bin"));
        Assert.False(File.Exists(marker));

        Assert.Contains("lfs.*", Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory)).Message);
        Assert.False(File.Exists(marker));
        Assert.Empty(MadeWorktrees());
        Assert.Equal("refs/heads/main", Heads(repo));
        // Shown to run in a worktree that git makes by itself.
        Assert.Equal(0, Git(repo, [.. lfs, "worktree", "add", "-b", "sicterm/control", "--", Path.Combine(_temp, "lfs-control")]));
        Assert.True(File.Exists(marker));

        Assert.Equal(0, Git(repo, "config", "--remove-section", "lfs.extension.x"));
        Assert.Equal(0, Git(repo, "config", "lfs.repositoryformatversion", "0"));
        Assert.Equal(0, Git(repo, "config", "lfs.https://example.com/me/repo.git/info/lfs.access", "basic"));
        Assert.Equal(0, Git(repo, "config", "lfs.https://example.com/me/repo.git/info/lfs.locksverify", "false"));
        Put(repo, ".gitattributes", "");
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-am", "no filter"));
        Assert.True(TeamWorktrees.TryRemoveIfClean(TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory), _temp, DataDirectory).Removed);
    }

    /// <summary>What saves a new worktree's record, without which nothing removes it.</summary>
    private static Func<MadeWorktree, string> Recorded(string data) => made => new WorktreeRecords(data).Keep(made, "Reviewer", DateTimeOffset.UtcNow);

    /// <summary>The folder git keeps for a worktree in its repository.</summary>
    private static string Kept(string repo, TeamWorktree tree) => Path.Combine(repo, ".git", "worktrees", Path.GetFileName(tree.WorktreePath));

    [Fact]
    public void Cleanup_LeavesNothingOfTheWorktree_NorOfWhatGitKeptForIt()
    {
        var repo = Filtered("whole-repo");
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        Assert.True(Directory.Exists(Kept(repo, tree)));
        Assert.Equal(0, Git(tree.WorktreePath, "status", "--porcelain"));
        // A file of settings of the worktree's own, which git does not read and removes with the rest: held open, it would keep the folder.
        File.WriteAllText(Path.Combine(Kept(repo, tree), "config.worktree"), "[user]\n\tnote = x\n");
        Assert.Equal(new(true, "Removed clean worktree and branch."), TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory));
        Assert.False(Directory.Exists(tree.WorktreePath));
        Assert.False(Directory.Exists(Kept(repo, tree)));
        Assert.Equal("refs/heads/main", Heads(repo));
        Assert.DoesNotContain("sicterm/", GitOut(repo, "worktree", "list", "--porcelain"));
    }

    [Fact]
    public void Cleanup_KeepsAWorktree_WhoseRepositoryGaveItsCheckoutsSettingsOfTheirOwn()
    {
        var repo = Filtered("own-settings-repo");
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        var marker = Path.Combine(_temp, "own-settings-ran");
        Assert.Equal(0, Git(repo, "config", "extensions.worktreeConfig", "true"));
        Assert.Equal(0, Git(tree.WorktreePath, "config", "--worktree", "filter.x.clean", Marking(marker)));
        File.SetLastWriteTimeUtc(Path.Combine(tree.WorktreePath, "a.txt"), DateTime.UtcNow.AddMinutes(-5));
        var kept = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
        Assert.False(kept.Removed);
        Assert.Contains("extensions.worktreeConfig", kept.Reason);
        Assert.False(File.Exists(marker));
        Assert.True(File.Exists(Path.Combine(tree.WorktreePath, "a.txt")));
        Assert.True(File.Exists(Path.Combine(Kept(repo, tree), "HEAD")));
        Assert.Contains(tree.Branch, Heads(repo));
    }

    /// <summary>Git goes by a file in the worktree's own folder for what its repository is: one that names another keeps the worktree, and none of that one's filters runs.</summary>
    [Fact]
    public void Cleanup_KeepsAWorktree_WhoseFilesNameAnotherRepository_AndRunsNothingOfThatOnes()
    {
        var (repo, other) = (Filtered("told-repo"), Filtered("other-repo"));
        var marker = Path.Combine(_temp, "other-ran");
        Assert.Equal(0, Git(other, "config", "filter.x.clean", Marking(marker)));
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        Assert.Equal(0, Git(other, "fetch", "--quiet", repo, "+refs/heads/*:refs/heads/*", "--update-head-ok"));
        try
        {
            TeamWorktrees.Checked = () =>
            {
                File.WriteAllText(Path.Combine(Kept(repo, tree), "commondir"), Path.Combine(other, ".git").Replace('\\', '/') + "\n");
                File.SetLastWriteTimeUtc(Path.Combine(tree.WorktreePath, "a.txt"), DateTime.UtcNow.AddMinutes(-5));
                // Shown to run in a git that is not told.
                Assert.Equal(0, Git(tree.WorktreePath, "status", "--porcelain"));
                Assert.True(File.Exists(marker));
                File.Delete(marker);
                File.SetLastWriteTimeUtc(Path.Combine(tree.WorktreePath, "a.txt"), DateTime.UtcNow.AddMinutes(-9));
            };
            Assert.Equal(new(false, "Kept worktree: Its repository does not name this folder as its worktree."), TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory));
        }
        finally { TeamWorktrees.Checked = null; }
        Assert.False(File.Exists(marker));
        // So it is when they did before anything was asked.
        Assert.False(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
        Assert.False(File.Exists(marker));
        Assert.True(File.Exists(Path.Combine(tree.WorktreePath, "a.txt")));
        Assert.True(Directory.Exists(Kept(repo, tree)));
        foreach (var one in new[] { repo, other }) Assert.Contains(tree.Branch, Heads(one));
    }

    [Fact]
    public void HeadAndWorktreeAdd_AreGivenTheRepositoryThatWasChecked()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Filtered("given-repo");
        var (seen, git) = (Path.Combine(_temp, "given.txt"), Path.Combine(_temp, "git-given.cmd"));
        File.WriteAllText(git, "@>>\"" + seen + "\" echo %GIT_COMMON_DIR%^|%*\r\n@git %*\r\n");
        var place = TeamWorktrees.Place.Local(_temp, DataDirectory) with { Git = git };
        var tree = TeamWorktrees.Create(repo, "Reviewer", place, record: Recorded(DataDirectory));
        // The commit the worktree is made of, and the making of it.
        foreach (var asked in new[] { " rev-parse HEAD", " worktree add " })
        {
            var line = Assert.Single(File.ReadAllLines(seen), line => (line.TrimEnd() + " ").Contains(asked.TrimEnd() + " ", StringComparison.Ordinal));
            Assert.Equal(Path.Combine(repo, ".git"), line[..line.IndexOf('|')], ignoreCase: true);
        }
        Assert.Equal("a\n", File.ReadAllText(Path.Combine(tree.WorktreePath, "a.txt")).ReplaceLineEndings("\n"));
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, place).Removed);
    }

    /// <summary>The folder itself is a plain one, and SicTerm's own on the way to it is the link.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cleanup_KeepsAWorktree_BehindALinkOnTheWay(bool late)
    {
        var repo = Filtered("behind-repo");
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        var (sicterm, moved) = (Path.Combine(_temp, "SicTerm"), Path.Combine(_temp, "moved"));
        void Relink() { Directory.Move(sicterm, moved); Link(sicterm, moved); }
        try
        {
            if (late) TeamWorktrees.Checked = Relink; else Relink();
            Assert.Equal(new(false, "Kept worktree: a folder on the way to it is a link, or it is one itself."), TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory));
            Assert.True(File.Exists(Path.Combine(tree.WorktreePath, "a.txt")));
            Assert.Contains(tree.Branch, Heads(repo));
        }
        finally { TeamWorktrees.Checked = null; Directory.Delete(sicterm); Directory.Move(moved, sicterm); }
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
    }

    /// <summary>An include whose condition does not hold where the settings are read, and does in the worktree as its files are checked out.</summary>
    [Theory]
    [InlineData("onbranch:sicterm/**")]
    [InlineData("gitdir:**/worktrees/**")]
    public void Create_RefusesAnIncludeThatWouldHoldOnlyInTheWorktree_AndRunsNothingOfIt(string condition)
    {
        var repo = Filtered("conditional-repo");
        var marker = Path.Combine(_temp, "conditional-ran");
        File.WriteAllText(Path.Combine(repo, ".git", "extra.config"), "[filter \"x\"]\n\tsmudge = \"" + Marking(marker) + "\"\n");
        File.AppendAllText(Path.Combine(repo, ".git", "config"), "[includeIf \"" + condition + "\"]\n\tpath = extra.config\n");
        // What it includes is not among the settings here.
        Assert.DoesNotContain("filter.x.smudge", GitOut(repo, "config", "--local", "--includes", "--list"));
        var refusal = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory));
        Assert.Equal(TeamRefusal.Unavailable, refusal.Reason);
        Assert.Contains("includeIf.*", refusal.Message);
        Assert.False(File.Exists(marker));
        Assert.Empty(MadeWorktrees());
        Assert.Equal("refs/heads/main", Heads(repo));
        // Shown to run in a worktree that git makes by itself.
        Assert.Equal(0, Git(repo, "worktree", "add", "-b", "sicterm/control", "--", Path.Combine(_temp, "control")));
        Assert.True(File.Exists(marker));
    }

    /// <summary>Settings written once they were read, before git checks the files out: on Windows they cannot be.</summary>
    [Fact]
    public void Create_HoldsTheSettingsAsTheyWereRead_UntilTheWorktreeIsMade()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Filtered("held-repo");
        var (marker, config) = (Path.Combine(_temp, "held-ran"), Path.Combine(repo, ".git", "config"));
        var before = File.ReadAllText(config);
        var tried = 0;
        try
        {
            TeamWorktrees.SettingsRead = () =>
            {
                tried++;
                Assert.NotEqual(0, Git(repo, "config", "filter.x.smudge", Marking(marker)));
                Assert.ThrowsAny<IOException>(() => File.AppendAllText(config, "[filter \"x\"]\n\tsmudge = x\n"));
                Assert.ThrowsAny<IOException>(() => File.Move(config, config + ".old"));
            };
            var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
            Assert.Equal(1, tried);
            Assert.Equal(before, File.ReadAllText(config));
            Assert.False(File.Exists(marker));
            // Let go again: the branch goes with the worktree, and the settings can be written.
            Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
            Assert.Equal("refs/heads/main", Heads(repo));
            Assert.Equal(0, Git(repo, "config", "user.note", "written"));
        }
        finally { TeamWorktrees.SettingsRead = null; }
    }

    [Fact]
    public void SettingsAnotherProgramIsWriting_AreNotTaken()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Filtered("written-repo");
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        using (new FileStream(Path.Combine(repo, ".git", "config"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.Contains("could not read the git settings", Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Builder", _temp, DataDirectory)).Message);
            var kept = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
            Assert.False(kept.Removed);
            Assert.Contains("could not read the git settings", kept.Reason);
        }
        Assert.Equal([tree.WorktreePath], MadeWorktrees());
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
    }

    [Fact]
    public void Cleanup_ReadsTheSettingsAgain_AfterTheFilesWereChecked()
    {
        var repo = Filtered("late-repo");
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        var marker = Path.Combine(_temp, "late-ran");
        try
        {
            TeamWorktrees.Checked = () =>
            {
                Assert.Equal(0, Git(repo, "config", "filter.x.clean", Marking(marker)));
                // Of another time, so that git has to compare the file, for which it would run the filter.
                File.SetLastWriteTimeUtc(Path.Combine(tree.WorktreePath, "a.txt"), DateTime.UtcNow.AddMinutes(-5));
            };
            var kept = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
            Assert.False(kept.Removed);
            Assert.Contains("filter.*.clean", kept.Reason);
        }
        finally { TeamWorktrees.Checked = null; }
        Assert.False(File.Exists(marker));
        Assert.True(Directory.Exists(tree.WorktreePath));
        Assert.Equal(0, Git(tree.WorktreePath, "status", "--porcelain"));
        Assert.True(File.Exists(marker));
        Assert.Equal(0, Git(repo, "config", "--unset", "filter.x.clean"));
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
    }

    /// <summary>A repository in a submodule's folder has settings of its own, which a look at the files from the worktree's top would go by.</summary>
    [Fact]
    public void Cleanup_NeverHasGitLookIntoASubmodule()
    {
        var part = Filtered("part-repo");
        var repo = Filtered("super-repo");
        Assert.Equal(0, Git(repo, "update-index", "--add", "--cacheinfo", "160000," + GitOut(part, "rev-parse", "HEAD").Trim() + ",part"));
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "submodule"));
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        var inside = Path.Combine(tree.WorktreePath, "part");
        Assert.Equal(0, Git(_temp, "clone", "--quiet", part, inside));
        var marker = Path.Combine(_temp, "submodule-ran");
        Assert.Equal(0, Git(inside, "config", "filter.x.clean", Marking(marker)));
        File.SetLastWriteTimeUtc(Path.Combine(inside, "a.txt"), DateTime.UtcNow.AddMinutes(-5));
        var kept = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
        Assert.Equal(new(false, "Kept worktree: a submodule's folder in it is not empty."), kept);
        Assert.False(File.Exists(marker));
        // Shown to run in a look at the worktree's files that goes into it.
        Assert.Equal(0, Git(tree.WorktreePath, "status", "--porcelain"));
        Assert.True(File.Exists(marker));
    }

    /// <summary>No object that is missing here is fetched for what is asked of git, whatever the user's own settings say of a remote.</summary>
    [Fact]
    public void Git_IsToldToFetchNoMissingObject()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Filtered("lazy-repo");
        var (seen, git) = (Path.Combine(_temp, "seen.txt"), Path.Combine(_temp, "git-seen.cmd"));
        File.WriteAllText(git, "@>>\"" + seen + "\" echo %GIT_NO_LAZY_FETCH%\r\n@git %*\r\n");
        var place = TeamWorktrees.Place.Local(_temp, DataDirectory) with { Git = git };
        var tree = TeamWorktrees.Create(repo, "Reviewer", place, record: Recorded(DataDirectory));
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, place).Removed);
        Assert.Equal(["1"], File.ReadAllLines(seen).Select(line => line.Trim()).Distinct());
    }

    [Fact]
    public void AValueOfManyLines_CannotPassForAnUnsafeKey()
    {
        var repo = Filtered("lines-repo");
        Assert.Equal(0, Git(repo, "config", "core.note", "first\nfilter.x.smudge=touch nothing\nprotocol.allow=always"));
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
        Assert.Null(TeamWorktrees.UnsafeSettingIn("core.note\nfirst\nfilter.x.smudge=y\0user.name\nA\0core.bare\0"));
        Assert.Equal("filter.*.smudge", TeamWorktrees.UnsafeSettingIn("user.name\nA\0Filter.Some Name.SMUDGE\ncmd\0"));
        Assert.Equal("core.worktree", TeamWorktrees.UnsafeSettingIn("core.worktree\0"));
        Assert.Equal("protocol.*", TeamWorktrees.UnsafeSettingIn("protocol.ext.allow\nalways\0"));
        Assert.Null(TeamWorktrees.UnsafeSettingIn("filterx.a.smudge\ny\0remote.origin.url\nhttps://example.com\0core.fsmonitor\nfalse\0"));
    }

    [Fact]
    public void Cleanup_KeepsAWorktree_WhoseRepositoryHasAFilterDriverSinceItWasMade()
    {
        var repo = Filtered("cleanup-repo");
        var tree = TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory);
        var marker = Path.Combine(_temp, "cleaned");
        Assert.Equal(0, Git(repo, "config", "filter.x.clean", Marking(marker)));
        var kept = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
        Assert.False(kept.Removed);
        Assert.StartsWith(TeamWorktrees.KeptPrefix, kept.Reason);
        Assert.Contains("filter.*.clean", kept.Reason);
        Assert.True(Directory.Exists(tree.WorktreePath));
        Assert.False(File.Exists(marker));
        Assert.Equal(0, Git(repo, "config", "--unset", "filter.x.clean"));
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
    }

    /// <summary>Whether a folder is <paramref name="root"/> or in it.</summary>
    private static Func<string, bool> Within(string root) => path =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase) || TeamWorktrees.IsUnderRoot(path, root);

    private string Committed(string path)
    {
        var repo = Directory.CreateDirectory(path).FullName;
        Assert.Equal(0, Git(repo, "init", "-b", "main"));
        Put(repo, "a.txt", "a\n");
        Assert.Equal(0, Git(repo, "add", "."));
        Assert.Equal(0, Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "base"));
        return repo;
    }

    [Fact]
    public void AGitFileInAnAllowedFolder_ThatLeadsToAnotherRepository_IsRefused_AndNothingIsMadeThere()
    {
        var allowed = Directory.CreateDirectory(Path.Combine(_temp, "allowed")).FullName;
        var outside = Committed(Path.Combine(_temp, "outside-repo"));
        var sub = Directory.CreateDirectory(Path.Combine(allowed, "sub")).FullName;
        File.WriteAllText(Path.Combine(sub, ".git"), "gitdir: " + outside.Replace('\\', '/') + "/.git\n");
        // Git itself takes the folder for a checkout of the other repository.
        Assert.Equal(0, Git(sub, "rev-parse", "HEAD"));
        foreach (var allows in new[] { Within(allowed), null })
        {
            var refusal = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(sub, "Reviewer", _temp, DataDirectory, allowed: allows));
            Assert.Equal(TeamRefusal.FolderNotAllowed, refusal.Reason);
        }
        Assert.Equal("refs/heads/main", Heads(outside));
        Assert.Equal(1, GitOut(outside, "worktree", "list", "--porcelain").Split('\n').Count(line => line.StartsWith("worktree ", StringComparison.Ordinal)));
        Assert.Empty(MadeWorktrees());
    }

    [Fact]
    public void AGitFileThatNamesAnotherRepositorysWorktree_IsRefused()
    {
        var allowed = Directory.CreateDirectory(Path.Combine(_temp, "allowed")).FullName;
        var outside = Committed(Path.Combine(_temp, "outside-repo"));
        var theirs = Path.Combine(_temp, "outside-wt");
        Assert.Equal(0, Git(outside, "worktree", "add", "-b", "theirs", "--", theirs));
        var heads = Heads(outside);
        var sub = Directory.CreateDirectory(Path.Combine(allowed, "sub")).FullName;
        File.WriteAllText(Path.Combine(sub, ".git"), "gitdir: " + outside.Replace('\\', '/') + "/.git/worktrees/outside-wt\n");
        foreach (var allows in new[] { Within(allowed), null })
            Assert.Equal(TeamRefusal.FolderNotAllowed, Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(sub, "Reviewer", _temp, DataDirectory, allowed: allows)).Reason);
        Assert.Equal(heads, Heads(outside));
        Assert.Empty(MadeWorktrees());
    }

    [Fact]
    public void ALinkedWorktree_IsMadeFrom_OnlyWhenItsMainCheckoutIsAllowedToo()
    {
        var allowed = Directory.CreateDirectory(Path.Combine(_temp, "allowed")).FullName;
        var main = Committed(Path.Combine(allowed, "main-repo"));
        var linked = Path.Combine(allowed, "linked");
        Assert.Equal(0, Git(main, "worktree", "add", "-b", "linked", "--", linked));
        var tree = TeamWorktrees.Create(linked, "Reviewer", _temp, DataDirectory, allowed: Within(allowed));
        Assert.True(File.Exists(Path.Combine(tree.WorktreePath, "a.txt")));
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
        // The linked checkout alone is allowed, and its repository is not.
        Assert.Equal(TeamRefusal.FolderNotAllowed, Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(linked, "Reviewer", _temp, DataDirectory, allowed: Within(linked))).Reason);
        // Nor when nobody says which folders are.
        var unsaid = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(linked, "Reviewer", _temp, DataDirectory));
        Assert.Equal(TeamRefusal.FolderNotAllowed, unsaid.Reason);
        Assert.Contains("linked worktree", unsaid.Message);
        Assert.Empty(MadeWorktrees());
        Assert.Equal("refs/heads/linked\nrefs/heads/main", Heads(main));
    }

    [Fact]
    public void ALinkOnTheWayToTheWorktrees_IsRefused()
    {
        var repo = Committed(Path.Combine(_temp, "link-repo"));
        var elsewhere = Directory.CreateDirectory(Path.Combine(_temp, "elsewhere")).FullName;
        var sicterm = Path.Combine(_temp, "SicTerm");
        Link(sicterm, elsewhere);
        try
        {
            var refusal = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory));
            Assert.Contains("link", refusal.Message);
            Assert.Equal("refs/heads/main", Heads(repo));
            Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        }
        finally { Directory.Delete(sicterm); }
        Assert.True(TeamWorktrees.TryRemoveIfClean(TeamWorktrees.Create(repo, "Reviewer", _temp, DataDirectory), _temp, DataDirectory).Removed);
    }

    [Fact]
    public void FolderLinks_AreFoundBelowTheRootAlone()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "root")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_temp, "target")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        Assert.False(FolderLinks.Below(root, Path.Combine(root, "a", "b")));
        Assert.False(FolderLinks.Below(root, Path.Combine(root, "a", "not-yet", "c")));
        Assert.True(FolderLinks.Below(root, Path.Combine(_temp, "rootx", "a")));
        Assert.True(FolderLinks.Below(root, root));
        Link(Path.Combine(root, "link"), target);
        Assert.True(FolderLinks.Below(root, Path.Combine(root, "link")));
        Assert.True(FolderLinks.Below(root, Path.Combine(root, "link", "deeper")));
        // Root itself may be one.
        Assert.False(FolderLinks.Below(Path.Combine(root, "link"), Path.Combine(root, "link", "deeper")));
        // From the top of the drive down.
        Assert.True(FolderLinks.OnTheWayTo(Path.Combine(root, "link", "deeper")));
        Assert.False(FolderLinks.OnTheWayTo(Path.Combine(root, "a", "b")));
        Assert.False(FolderLinks.OnTheWayTo(Path.GetPathRoot(root)!));
        Directory.Delete(Path.Combine(root, "link"));
    }

    private static string GitOut(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = workingDirectory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit(15_000);
        return output;
    }

    [Fact]
    public void DurableWorktrees_AreInTheDataFolder_AndEachIsRemovedFromTheRootItIsIn()
    {
        var repo = Committed(Path.Combine(_temp, "two-roots"));
        var place = TeamWorktrees.Place.Durable(DataDirectory);
        Assert.Equal((Path.Combine(DataDirectory, "worktrees"), Path.GetPathRoot(DataDirectory)), (place.Root, place.LinkFreeFrom));
        var durable = TeamWorktrees.Create(repo, "Builder", place, nonce: "aa11bb", summary: "Audit leader screens", record: made => new WorktreeRecords(DataDirectory).Keep(made, "Builder", DateTimeOffset.UtcNow));
        var legacy = TeamWorktrees.Create(repo, "Builder", _temp, DataDirectory, nonce: "cc22dd");
        Assert.True(TeamWorktrees.IsUnderRoot(durable.WorktreePath, TeamWorktrees.DurableRoot(DataDirectory)));
        Assert.True(TeamWorktrees.IsUnderRoot(legacy.WorktreePath, TeamWorktrees.Root(_temp)));
        Assert.EndsWith("-aa11bb", durable.WorktreePath);
        // The place of the one does not hold the other.
        Assert.False(TeamWorktrees.TryRemoveIfClean(durable, TeamWorktrees.Place.Local(_temp, DataDirectory)).Removed);
        Assert.False(TeamWorktrees.TryRemoveIfClean(legacy, place).Removed);
        // Work in either keeps it.
        foreach (var tree in new[] { durable, legacy })
        {
            var file = Path.Combine(tree.WorktreePath, "work.txt");
            File.WriteAllText(file, "x");
            Assert.False(TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory).Removed);
            File.Delete(file);
            var removed = TeamWorktrees.TryRemoveIfClean(tree, _temp, DataDirectory);
            Assert.True(removed.Removed, removed.Reason);
            Assert.False(Directory.Exists(tree.WorktreePath));
        }
        Assert.Equal("refs/heads/main", Heads(repo));
    }

    [Fact]
    public void TheUsersOwnWorktrees_AreBesideTheDataFolder_AndATestsAreInIts()
    {
        // The data folder is closed to the account Codex runs its sandbox as, and an uninstall deletes SicTerm's own folder there.
        var local = Path.Combine(_temp, "Local");
        var own = Path.Combine(local, "SicTermWorktrees");
        foreach (var data in new[] { "SuperIntelligentChat", "superintelligentchat", "SuperIntelligentChat" + Path.DirectorySeparatorChar }) Assert.Equal(own, TeamWorktrees.DurableRoot(Path.Combine(local, data), local), ignoreCase: true);
        foreach (var data in new[] { DataDirectory, Path.Combine(local, "SuperIntelligentChat", "copy"), Path.Combine(local, "SuperIntelligentChat2"), local })
            Assert.Equal(Path.Combine(data, "worktrees"), TeamWorktrees.DurableRoot(data, local));
        Assert.Equal(Path.Combine(DataDirectory, "worktrees"), TeamWorktrees.DurableRoot(DataDirectory, ""));
        Assert.False(TeamWorktrees.IsUnderRoot(own, Path.Combine(local, "SicTerm")));
        Assert.False(TeamWorktrees.IsUnderRoot(own, Path.Combine(local, "SuperIntelligentChat")));
    }

    [Fact]
    public void ALinkedDataFolderOfWorktrees_IsRefused_AndNothingFallsBackToTemp()
    {
        var repo = Committed(Path.Combine(_temp, "no-fallback"));
        var elsewhere = Directory.CreateDirectory(Path.Combine(_temp, "elsewhere")).FullName;
        Directory.CreateDirectory(DataDirectory);
        var root = TeamWorktrees.DurableRoot(DataDirectory);
        Link(root, elsewhere);
        try
        {
            Assert.Contains("link", Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Builder", TeamWorktrees.Place.Durable(DataDirectory))).Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
            Assert.False(Directory.Exists(TeamWorktrees.Root(_temp)));
            Assert.Equal("refs/heads/main", Heads(repo));
        }
        finally { Directory.Delete(root); }
    }

    [Theory]
    [InlineData(int.MaxValue, "super-intelligent-ch-worktrees-builder-op-implement-readable-ab12cd")]
    [InlineData(50, "super-intellig-worktrees-buil-implement-rea-ab12cd")]
    [InlineData(20, "supe-work-ab12cd")]
    [InlineData(-5, "supe-work-ab12cd")]
    public void AWorktreesName_GivesWayToItsRoom_AndKeepsItsNonce(int most, string name)
    {
        var leaf = TeamWorktrees.Leaf("Super Intelligent Chat", "Worktrees Builder Opus", "ab12cd", "Implement readable names", most);
        Assert.Equal(name, leaf);
    }

    [Fact]
    public void ALongDataFolder_ShortensTheName_AndATooLongOneIsRefused()
    {
        var repo = Committed(Path.Combine(_temp, "r"));
        string Data(int root) => Path.Combine(_temp, new string('d', root - _temp.Length - 2 - TeamWorktrees.FolderName.Length));
        var tight = TeamWorktrees.Place.Durable(Data(TeamWorktrees.MostWorktreePath - 30));
        var made = TeamWorktrees.Create(repo, "Worktrees Builder", tight, nonce: "ab12cd", summary: "Implement readable names", record: Recorded(tight.DataDirectory));
        Assert.True(made.WorktreePath.Length <= TeamWorktrees.MostWorktreePath, made.WorktreePath);
        Assert.EndsWith("-ab12cd", made.WorktreePath);
        // The branch is no path, and keeps its words.
        Assert.Equal("sicterm/worktrees-builder-implement-readable-ab12cd", made.Branch);
        Assert.True(TeamWorktrees.TryRemoveIfClean(made, tight).Removed);

        var long_ = TeamWorktrees.Place.Durable(Data(TeamWorktrees.LongestWorktreePath - 5));
        Assert.Contains("too long", Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Builder", long_)).Message);
        Assert.False(Directory.Exists(long_.Root));

        // A folder deep in the repository has to fit in the worktree too.
        var place = TeamWorktrees.Place.Durable(DataDirectory);
        var deep = Directory.CreateDirectory(Path.Combine(repo, new string('x', TeamWorktrees.LongestFolder - place.Root.Length - 10))).FullName;
        Assert.Contains("too long in a worktree", Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(deep, "Builder", place)).Message);
        Assert.Equal("refs/heads/main", Heads(repo));
    }

    private static int Git(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit(15_000);
        return process.ExitCode;
    }
}
