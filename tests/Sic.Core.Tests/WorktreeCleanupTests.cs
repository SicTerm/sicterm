using System.Diagnostics;
using System.Text.Json;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class WorktreeCleanupTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "sic-wc-test-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

    private string Data => Path.Combine(_temp, "data");
    private WorktreeRecords Records => new(Data);

    public WorktreeCleanupTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        TeamWorktrees.Checked = null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_temp, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static (int Exit, string Out) Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var word in (string[])["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", .. arguments]) start.ArgumentList.Add(word);
        foreach (var name in TeamWorktrees.RepositoryVariables) start.Environment.Remove(name);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        error.GetAwaiter().GetResult();
        return (process.ExitCode, text.Trim());
    }

    private static void Ok(string folder, params string[] arguments) => Assert.Equal(0, Git(folder, arguments).Exit);

    /// <summary>A repository of two commits, so that there is one before the base.</summary>
    private string Repo(string name = "site")
    {
        var repo = Directory.CreateDirectory(Path.Combine(_temp, name)).FullName;
        Ok(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, ".gitignore"), "*.log\nbin/\n");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        Ok(repo, "add", ".");
        Ok(repo, "commit", "-q", "-m", "first");
        Ok(repo, "commit", "-q", "--allow-empty", "-m", "base");
        return repo;
    }

    private TeamWorktree Make(string repo, string role = "Builder") =>
        TeamWorktrees.Create(repo, role, TeamWorktrees.Place.Durable(Data), summary: "some work", record: made => Records.Keep(made, role, Now, "lead", "child"));

    private WorktreeEntry EntryOf(TeamWorktree tree) => WorktreeInventory.List(Data, _temp).Entries.Single(entry => entry.Path == tree.WorktreePath);
    private static string GitDirOf(TeamWorktree tree) => Path.Combine(tree.RepoRoot, ".git", "worktrees", Path.GetFileName(tree.WorktreePath));
    private static bool HasBranch(string repo, string branch) => Git(repo, "rev-parse", "--verify", "--quiet", "refs/heads/" + branch).Exit == 0;
    private static void Write(TeamWorktree tree, string file, string text = "x")
    {
        var path = Path.Combine(tree.WorktreePath, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void IsKept(TeamWorktree tree, WorktreeCleanupResult result, string? reason = null)
    {
        Assert.False(result.Removed, result.Reason);
        Assert.StartsWith(TeamWorktrees.KeptPrefix, result.Reason);
        if (reason is not null) Assert.Contains(reason, result.Reason);
        Assert.True(File.Exists(Path.Combine(tree.WorktreePath, "a.txt")));
        Assert.True(Directory.Exists(GitDirOf(tree)));
        Assert.True(HasBranch(tree.RepoRoot, tree.Branch));
    }

    /// <summary>A git that writes down what it is asked.</summary>
    private (Func<TeamWorktrees.Place, TeamWorktrees.Place> With, Func<string[]> Asked) Recording()
    {
        var (git, seen) = (Path.Combine(_temp, "git-seen.cmd"), Path.Combine(_temp, "seen.txt"));
        File.WriteAllText(git, "@echo off\r\n>>\"" + seen + "\" echo %*\r\ngit %*\r\n");
        return (place => place with { Git = git }, () => File.ReadAllLines(seen));
    }

    private const string Branch = "sicterm/builder-ab12cd", Top = @"C:\data\worktrees\site-builder-ab12cd";
    private static readonly WorktreeRecord Record = new(1, new('1', 32), "local", Top, "", @"C:\site", @"C:\site\.git", @"C:\site\.git\worktrees\site-builder-ab12cd", new('a', 40), Branch, "main", "Builder", Now);
    private static readonly WorktreeEntry Listed = new(Top, WorktreeLocation.Durable, "site", Record);

    [Fact]
    public void ABranchGitDoesNotDelete_IsSaidToStay()
    {
        var repo = Repo();
        var tree = Make(repo);
        // The base is in no other branch any more.
        Ok(repo, "reset", "-q", "--hard", "HEAD~1");
        var result = TeamWorktrees.TryRemoveIfClean(tree, _temp, Data);
        Assert.True(result.Removed, result.Reason);
        Assert.False(Directory.Exists(tree.WorktreePath));
        Assert.True(result.BranchKept);
        Assert.Equal("Removed clean worktree. Its branch " + tree.Branch + " was kept: git branch -d did not delete it.", result.Reason);
        Assert.Equal(tree.BaseCommit, Git(repo, "rev-parse", "refs/heads/" + tree.Branch).Out);
    }

    // ---- what changes meanwhile ----

    /// <summary>Changes a worktree as another program would; each leaves its files as they were.</summary>
    private void Drift(TeamWorktree tree, string what)
    {
        switch (what)
        {
            case "commit": Ok(tree.WorktreePath, "commit", "-q", "--allow-empty", "-m", "since"); break;
            case "branch": Ok(tree.WorktreePath, "checkout", "-q", "-b", tree.Branch + "-other"); break;
            case "detached": Ok(tree.WorktreePath, "checkout", "-q", "--detach"); break;
            case "lock": Ok(tree.RepoRoot, "worktree", "lock", "--", tree.WorktreePath); break;
            case "mark": File.Delete(Path.Combine(GitDirOf(tree), WorktreeRecords.MarkName)); break;
            case "record": File.Delete(Path.Combine(Records.Folder, tree.RecordId + ".json")); break;
            case "gitdir": File.WriteAllText(Path.Combine(GitDirOf(tree), "gitdir"), Path.Combine(_temp, "elsewhere", ".git") + "\n"); break;
            case "commondir": File.WriteAllText(Path.Combine(GitDirOf(tree), "commondir"), Directory.CreateDirectory(Path.Combine(_temp, "elsewhere")).FullName + "\n"); break;
            case "settings lock": File.WriteAllText(Path.Combine(tree.RepoRoot, ".git", "config.lock"), ""); break;
            default: throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
    }

    /// <summary>No other git is run between the last list of the files and the removal.</summary>
    [Fact]
    public void TheFilesAreListedRightBeforeTheRemoval()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tree = Make(Repo());
        var (with, seen) = Recording();
        var result = TeamWorktrees.TryRemoveIfClean(tree, with(TeamWorktrees.Place.Durable(Data)));
        Assert.True(result.Removed, result.Reason);
        Assert.False(Directory.Exists(tree.WorktreePath));
        Assert.False(Directory.Exists(GitDirOf(tree)));
        var lines = seen();
        var removal = Array.FindIndex(lines, line => line.Contains(" worktree remove ", StringComparison.Ordinal));
        Assert.True(removal > 0);
        Assert.Contains(" status --porcelain ", lines[removal - 1]);
        Assert.DoesNotContain(lines, line => line.Contains("--force", StringComparison.Ordinal) || line.Contains("unlock", StringComparison.Ordinal) || line.Contains(" -D ", StringComparison.Ordinal) || line.Contains(" -f ", StringComparison.Ordinal));
    }

    /// <summary>Git's status says nothing of a change to such a file, so nothing is known to be clean.</summary>
    [Theory]
    [InlineData("--assume-unchanged")]
    [InlineData("--skip-worktree")]
    public void AFileGitIsToldToOverlook_KeepsTheWorktree(string flag)
    {
        var tree = Make(Repo());
        void Hide()
        {
            Ok(tree.WorktreePath, "update-index", flag, "a.txt");
            Write(tree, "a.txt", "hidden\n");
            Assert.Equal("", Git(tree.WorktreePath, "status", "--porcelain").Out);
        }
        void IsStillThere()
        {
            IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree, _temp, Data), "assume-unchanged or skip-worktree");
            Assert.Equal("hidden\n", File.ReadAllText(Path.Combine(tree.WorktreePath, "a.txt")));
        }
        // Once everything else was looked at, and from the start.
        TeamWorktrees.Checked = Hide;
        IsStillThere();
        TeamWorktrees.Checked = null;
        IsStillThere();
        var status = WorktreeInventory.Probe(EntryOf(tree), Data, _temp);
        Assert.Equal("Changes unknown", WorktreeInventory.ChangesWords(status));
        Assert.Contains("assume-unchanged or skip-worktree", status.NotCompared);

        Ok(tree.WorktreePath, "update-index", flag.Replace("--", "--no-", StringComparison.Ordinal), "a.txt");
        Ok(tree.WorktreePath, "checkout", "-q", "--", "a.txt");
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, Data).Removed);
    }

    [Fact]
    public void ALockedWorktree_IsNeitherRemovedNorUnlocked()
    {
        var tree = Make(Repo());
        Drift(tree, "lock");
        Assert.Equal(new(false, "Kept worktree: it is locked."), TeamWorktrees.TryRemoveIfClean(tree, _temp, Data));
        Assert.True(File.Exists(Path.Combine(GitDirOf(tree), "locked")));
    }

    [Fact]
    public void ARepositoryOfASubmoduleKeptForTheWorktree_KeepsIt()
    {
        var tree = Make(Repo());
        Directory.CreateDirectory(Path.Combine(GitDirOf(tree), "modules", "lib"));
        IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree, _temp, Data), "git keeps a submodule's repository for it");
        Directory.Delete(Path.Combine(GitDirOf(tree), "modules"), recursive: true);
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, Data).Removed);
    }

    /// <summary>Git says nothing of it in a status.</summary>
    [Fact]
    public void ARepositoryOfASubmoduleMadeAtTheLast_KeepsTheWorktree()
    {
        var tree = Make(Repo());
        var lib = Path.Combine(GitDirOf(tree), "modules", "lib");
        TeamWorktrees.Checked = () => Ok(Directory.CreateDirectory(lib).FullName, "init", "-q", "--bare");
        IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree, _temp, Data), "git keeps a submodule's repository for it");
        Assert.True(File.Exists(Path.Combine(lib, "HEAD")));
    }

    /// <summary>One that is not verified may be a link, or a path anyone wrote in a file: it is not looked at to tell whether a pane is open in it.</summary>
    [Fact]
    public void WhetherAPaneIsOpen_IsLookedAtOnDisk_ForAVerifiedWorktreeAlone()
    {
        if (!OperatingSystem.IsWindows()) return;
        SavedPane In(string folder, HostTarget? host = null) => new("p", "shell", "", folder, "", Host: host);
        var ubuntu = HostTarget.Wsl("Ubuntu");
        var drives = new WslCapabilities(1000, "/home/me", Drives: "/mnt");
        var (top, alias) = (Directory.CreateDirectory(Path.Combine(_temp, "tree")).FullName, Path.Combine(_temp, "to-tree"));
        TeamWorktreesTests.Link(alias, top);
        var looked = new List<string>();
        FolderIdentity.Looked = looked.Add;
        try
        {
            foreach (var location in Enum.GetValues<WorktreeLocation>())
            {
                looked.Clear();
                var entry = Listed with { Path = top, Location = location };
                // By the path as it is written, whatever is known of it.
                foreach (var pane in new[] { In(top), In(top + @"\src"), In(drives.FromWindows(top)!, ubuntu) }) Assert.True(WorktreeInventory.IsOpenIn(entry, [pane], _ => drives), location + ": " + pane.WorkingDirectory);
                Assert.False(WorktreeInventory.IsOpenIn(entry, [In(_temp)], _ => drives));
                // By where it leads.
                foreach (var pane in new[] { In(alias), In(drives.FromWindows(alias)!, ubuntu) }) Assert.Equal(entry.IsVerified, WorktreeInventory.IsOpenIn(entry, [pane], _ => drives));
                Assert.Equal(entry.IsVerified, looked.Count > 0);
            }
        }
        finally { FolderIdentity.Looked = null; Directory.Delete(alias); }
    }

    // ---- a closed sub-agent's own ----

    [Theory]
    [InlineData("commit", "Kept worktree: HEAD moved from its base commit.")]
    [InlineData("branch", "Kept worktree: checked-out branch changed or HEAD is detached.")]
    [InlineData("detached", "Kept worktree: checked-out branch changed or HEAD is detached.")]
    [InlineData("lock", "Kept worktree: it is locked.")]
    [InlineData("mark", "Kept worktree: it is not the one SicTerm made there, or its mark is gone.")]
    [InlineData("gitdir", "Kept worktree: Its repository does not name this folder as its worktree.")]
    [InlineData("commondir", "Kept worktree: Its repository does not name this folder as its worktree.")]
    [InlineData("record", "Kept worktree: SicTerm's record of it is gone, or does not match it.")]
    [InlineData("settings lock", "Kept worktree: another program is writing the repository's git settings, or left its lock on them (config.lock).")]
    public void AClosedSubAgentsWorktree_ThatChangesOnceItsFilesWereChecked_Stays(string what, string reason)
    {
        var tree = Make(Repo());
        TeamWorktrees.Checked = () => Drift(tree, what);
        IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree, _temp, Data), reason);
    }

    [Fact]
    public void AClosedSubAgentsWorktree_WithoutItsRecordsName_Stays()
    {
        var tree = Make(Repo());
        IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree with { RecordId = null }, _temp, Data), "SicTerm has no record of it.");
        // However it is asked for: no place of this PC's goes without.
        foreach (var place in new[] { TeamWorktrees.Place.Durable(Data), new TeamWorktrees.Place(TeamWorktrees.DurableRoot(Data), Data) })
            IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree with { RecordId = null }, place), "SicTerm has no record of it.");
        // Another host keeps no records, and still does not take one that has a mark for one that has none.
        IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree with { RecordId = null }, TeamWorktrees.Place.Durable(Data) with { OnAnotherHost = true }), "it is not the one SicTerm made there");
        // Nor one whose record is of another branch.
        IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree with { Branch = "sicterm/other-ab12cd" }, _temp, Data), "does not match it");
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, _temp, Data).Removed);
    }

    // ---- records of what is gone ----

    [Fact]
    public void Forget_DropsTheRecordOfAMissingWorktree_AndNothingElse()
    {
        var repo = Repo();
        var (tree, other) = (Make(repo), Make(repo, "Second"));
        var record = Records.Find(tree.RecordId)!;
        Assert.False(WorktreeCleanup.Forget(record, Data, _temp).Forgotten);
        Assert.NotNull(Records.Find(tree.RecordId));

        var moved = tree.WorktreePath + "-moved";
        Directory.Move(tree.WorktreePath, moved);
        // Something is there again since: a file is not nothing.
        File.WriteAllText(tree.WorktreePath, "x");
        Assert.False(WorktreeCleanup.Forget(record, Data, _temp).Forgotten);
        File.Delete(tree.WorktreePath);
        Assert.False(WorktreeCleanup.Forget(record with { Role = "Other" }, Data, _temp).Forgotten);
        Assert.NotNull(Records.Find(tree.RecordId));

        var (forgotten, words) = WorktreeCleanup.Forget(record, Data, _temp);
        Assert.True(forgotten, words);
        Assert.Contains(tree.Branch, words);
        Assert.Equal(other.RecordId, Assert.Single(Records.Read().Records).Id);
        Assert.True(HasBranch(repo, tree.Branch));
        Assert.True(Directory.Exists(GitDirOf(tree)));
        Assert.True(File.Exists(Path.Combine(moved, "a.txt")));
        Assert.False(WorktreeCleanup.Forget(record, Data, _temp).Forgotten);
    }

    [Fact]
    public void Forget_KeepsARecordOfAFolderOutsideTheRoots()
    {
        var tree = Make(Repo());
        var record = Records.Find(tree.RecordId)! with { Id = Guid.NewGuid().ToString("N"), Path = Path.Combine(_temp, "nowhere") };
        Records.Save(record);
        Assert.Equal(WorktreeLocation.Unverified, WorktreeInventory.List(Data, _temp).Entries.Single(one => one.Path == record.Path).Location);
        Assert.False(WorktreeCleanup.Forget(record, Data, _temp).Forgotten);
        Assert.NotNull(Records.Find(record.Id));
    }

    // ---- one at a time ----

    [Fact]
    public void WhileAnotherHasTheRepository_ItsTurnIsNotGiven()
    {
        var shared = Path.Combine(_temp, "site", ".git");
        using ManualResetEventSlim taken = new(), over = new();
        var other = new Thread(() =>
        {
            using var turn = TeamWorktrees.RepositoryTurn.Take(shared);
            taken.Set();
            over.Wait(TimeSpan.FromSeconds(30));
        });
        other.Start();
        try
        {
            Assert.True(taken.Wait(TimeSpan.FromSeconds(10)));
            Assert.Null(TeamWorktrees.RepositoryTurn.Take(shared, TimeSpan.FromMilliseconds(50)));
            // Another repository's turn is its own.
            using var free = TeamWorktrees.RepositoryTurn.Take(Path.Combine(_temp, "other", ".git"), TimeSpan.Zero);
            Assert.NotNull(free);
        }
        finally { over.Set(); other.Join(); }
        using var mine = TeamWorktrees.RepositoryTurn.Take(shared, TimeSpan.Zero);
        Assert.NotNull(mine);
    }

    [Fact]
    public async Task ManyRemovalsAtOnce_TakeTurns_AndOneWorktreeGoesOnce()
    {
        var repo = Repo();
        var trees = new[] { Make(repo), Make(repo, "Second"), Make(repo, "Third") };
        var removals = trees.Concat(trees).Select(one => Task.Run(() => (Path: one.WorktreePath, Result: TeamWorktrees.TryRemoveIfClean(one, _temp, Data)))).ToList();
        var made = Task.Run(() => Make(repo, "Fourth"));
        var results = await Task.WhenAll(removals);
        foreach (var tree in trees)
        {
            Assert.Single(results, result => result.Path == tree.WorktreePath && result.Result.Reason == "Removed clean worktree and branch.");
            Assert.False(HasBranch(repo, tree.Branch));
        }
        Assert.True(File.Exists(Path.Combine((await made).WorktreePath, "a.txt")));
    }

    [Fact]
    public void AStartAndARemoval_NeverHaveAWorktreeTogether()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string path = @"C:\Users\me\AppData\Local\SicTermWorktrees\site-builder-ab12cd";
        var ubuntu = HostTarget.Wsl("Ubuntu");
        WslCapabilities? Known(HostTarget host) => host == ubuntu ? new(1000, "/home/me", Drives: "/mnt") : null;
        SavedPane In(string folder, HostTarget? host = null) => new("p", "shell", "", folder, "", Host: host);
        var claims = new WorktreeClaims();
        var start = claims.Start(path);
        Assert.NotNull(start);
        Assert.Null(claims.Remove(path.ToUpperInvariant() + @"\"));
        // A start keeps no pane out.
        Assert.False(claims.IsBeingRemoved(In(path), Known));
        start.Dispose();
        var removal = claims.Remove(path);
        Assert.NotNull(removal);
        // Given back once: a second time takes nothing from whoever has it now.
        start.Dispose();
        Assert.Null(claims.Start(path));
        Assert.Null(claims.Remove(path));
        foreach (var pane in new[] { In(path), In(path + @"\src"), In("/mnt/c/Users/me/AppData/Local/SicTermWorktrees/site-builder-ab12cd/src", ubuntu) }) Assert.True(claims.IsBeingRemoved(pane, Known), pane.WorkingDirectory);
        foreach (var pane in new[] { In(path + "2"), In(Path.GetDirectoryName(path)!), In("/home/me", ubuntu) }) Assert.False(claims.IsBeingRemoved(pane, Known), pane.WorkingDirectory);
        removal.Dispose();
        Assert.False(claims.IsBeingRemoved(In(path), Known));
        Assert.NotNull(claims.Start(path));
    }

    /// <summary>A junction to a worktree, or into it, is another way to the same one.</summary>
    [Fact]
    public void AWorktreeThatIsBeingRemoved_IsKnownByAnotherPath_AlsoOnceItIsGone()
    {
        if (!OperatingSystem.IsWindows()) return;
        SavedPane In(string folder, HostTarget? host = null) => new("p", "shell", "", folder, "", Host: host);
        var ubuntu = HostTarget.Wsl("Ubuntu");
        var drives = new WslCapabilities(1000, "/home/me", Drives: "/mnt");
        var (top, whole, part) = (Path.Combine(_temp, "tree"), Path.Combine(_temp, "to-tree"), Path.Combine(_temp, "to-src"));
        Directory.CreateDirectory(Path.Combine(top, "src"));
        TeamWorktreesTests.Link(whole, top);
        TeamWorktreesTests.Link(part, Path.Combine(top, "src"));
        try
        {
            var claims = new WorktreeClaims();
            using var removal = claims.Remove(top);
            Assert.NotNull(removal);
            Assert.Null(claims.Start(whole));
            Assert.Null(claims.Remove(whole));
            SavedPane[] panes = [In(whole), In(whole + @"\src"), In(part), In(drives.FromWindows(part)!, ubuntu)];
            foreach (var pane in panes) Assert.True(claims.IsBeingRemoved(pane, _ => drives), pane.WorkingDirectory);
            Assert.False(claims.IsBeingRemoved(In(_temp), _ => drives));
            // Git has deleted the files, and is not done yet.
            Directory.Delete(top, recursive: true);
            foreach (var pane in panes) Assert.True(claims.IsBeingRemoved(pane, _ => drives), pane.WorkingDirectory);
            Assert.Null(claims.Start(whole));
        }
        finally { Directory.Delete(whole); Directory.Delete(part); }
    }

    [Fact]
    public void ABranchThatWent_IsNotInWhatABridgeSays()
    {
        Assert.DoesNotContain("BranchKept", JsonSerializer.Serialize(new WorktreeCleanupResult(true, "x")), StringComparison.Ordinal);
        Assert.True(JsonSerializer.Deserialize<WorktreeCleanupResult>(JsonSerializer.Serialize(new WorktreeCleanupResult(true, "x") { BranchKept = true }))!.BranchKept);
    }
}
