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

    /// <summary>What the list would offer now, as the removal it would ask for; a forced one with its branch's name typed.</summary>
    private WorktreeRemoval Ask(TeamWorktree tree)
    {
        var entry = EntryOf(tree);
        var look = WorktreeInventory.Look(entry, Data, _temp);
        var action = WorktreeCleanup.Offer(entry, look, open: false).Action;
        return new(entry, look, action, action == WorktreeAction.ForceRemove ? tree.Branch : null);
    }

    private WorktreeOffer Offer(TeamWorktree tree)
    {
        var entry = EntryOf(tree);
        return WorktreeCleanup.Offer(entry, WorktreeInventory.Look(entry, Data, _temp), open: false);
    }

    private WorktreeCleanupResult Remove(WorktreeRemoval asked, Func<bool>? isOpen = null) => WorktreeCleanup.Remove(asked, Data, _temp, isOpen ?? (() => false));

    private void IsKept(TeamWorktree tree, WorktreeCleanupResult result, string? reason = null)
    {
        Assert.False(result.Removed, result.Reason);
        Assert.StartsWith(TeamWorktrees.KeptPrefix, result.Reason);
        if (reason is not null) Assert.Contains(reason, result.Reason);
        Assert.True(File.Exists(Path.Combine(tree.WorktreePath, "a.txt")));
        Assert.True(Directory.Exists(GitDirOf(tree)));
        Assert.True(HasBranch(tree.RepoRoot, tree.Branch));
    }

    private void IsGone(TeamWorktree tree, WorktreeCleanupResult result)
    {
        Assert.True(result.Removed, result.Reason);
        Assert.False(Directory.Exists(tree.WorktreePath));
        Assert.False(Directory.Exists(GitDirOf(tree)));
        Assert.Null(Records.Find(tree.RecordId));
    }

    /// <summary>A git that writes down what it is asked.</summary>
    private (Func<TeamWorktrees.Place, TeamWorktrees.Place> With, Func<string[]> Asked) Recording()
    {
        var (git, seen) = (Path.Combine(_temp, "git-seen.cmd"), Path.Combine(_temp, "seen.txt"));
        File.WriteAllText(git, "@echo off\r\n>>\"" + seen + "\" echo %*\r\ngit %*\r\n");
        return (place => place with { Git = git }, () => File.ReadAllLines(seen));
    }

    // ---- what is offered ----

    private const string Branch = "sicterm/builder-ab12cd", Top = @"C:\data\worktrees\site-builder-ab12cd";
    private static readonly string Base = new('a', 40), Other = new('b', 40);
    private static readonly WorktreeRecord Record = new(1, new('1', 32), "local", Top, "", @"C:\site", @"C:\site\.git", @"C:\site\.git\worktrees\site-builder-ab12cd", Base, Branch, "main", "Builder", Now);
    private static readonly WorktreeEntry Listed = new(Top, WorktreeLocation.Durable, "site", Record);
    private static readonly WorktreeStatus Clean = new(null, Branch, false, new(0, 0, 0), 0);

    [Fact]
    public void Remove_IsOfferedForACleanWorktreeAtItsVeryBase()
    {
        var look = new WorktreeLook(Clean, Base, false);
        Assert.Equal(new(WorktreeAction.Remove), WorktreeCleanup.Offer(Listed, look, open: false));
        Assert.Equal(new(WorktreeAction.Remove), WorktreeCleanup.Offer(Listed with { Location = WorktreeLocation.LegacyTemp }, look, open: false));
    }

    [Theory]
    [InlineData(1, 0, 0, 0)]
    [InlineData(0, 1, 0, 0)]
    [InlineData(0, 0, 1, 0)]
    [InlineData(0, 0, 0, 1)]
    [InlineData(2, 3, 4, 5)]
    public void ForceRemove_IsOfferedForChangesOfAnyKind_AndForCommits(int tracked, int untracked, int ignored, int commits)
    {
        var look = new WorktreeLook(Clean with { Changes = new(tracked, untracked, ignored), Commits = commits }, commits == 0 ? Base : Other, false);
        Assert.Equal(new(WorktreeAction.ForceRemove), WorktreeCleanup.Offer(Listed, look, open: false));
    }

    public static TheoryData<string> Reasons =>
        ["verified alone", "mismatched", "unverified", "open", "not asked", "problem", "locked", "lock unknown", "detached", "no branch", "another branch", "submodule", "submodule repository", "changes unknown", "diverged", "commits unknown", "no head", "none ahead elsewhere", "ahead at base"];

    private static (WorktreeEntry Entry, WorktreeLook? Seen, bool Open, string Why) Of(WorktreeEntry entry, WorktreeLook? seen, bool open, string why) => (entry, seen, open, why);

    /// <summary>Whether it is clean or not, neither removal is offered, and why is said.</summary>
    [Theory]
    [MemberData(nameof(Reasons))]
    public void AWorktreeThatIsNotKnownThrough_IsForLookingAtOnly(string reason)
    {
        foreach (var changes in new WorktreeChanges[] { new(0, 0, 0), new(1, 1, 1) })
        {
            var status = Clean with { Changes = changes };
            var look = new WorktreeLook(status, Base, false);
            var (entry, seen, open, why) = reason switch
            {
                "verified alone" => Of(Listed with { Record = null }, look, false, "no record"),
                "mismatched" => Of(Listed with { Record = null, Note = "The saved record does not match the worktree." }, look, false, "does not match"),
                "unverified" => Of(Listed with { Location = WorktreeLocation.Unverified, Note = "The folder is not a git worktree." }, look, false, "not a git worktree"),
                "open" => Of(Listed, look, true, "pane is open"),
                "not asked" => Of(Listed, null, false, "not checked"),
                "problem" => Of(Listed, new(new("Git did not answer in time.")), false, "in time"),
                "locked" => Of(Listed, look with { Locked = true }, false, "locked"),
                "lock unknown" => Of(Listed, look with { Locked = null }, false, "locked is unknown"),
                "detached" => Of(Listed, look with { Status = status with { Branch = null, Detached = true } }, false, "detached"),
                "no branch" => Of(Listed, look with { Status = status with { Branch = null } }, false, "branch it is on is unknown"),
                "another branch" => Of(Listed, look with { Status = status with { Branch = "sicterm/other-ab12cd" } }, false, "another branch"),
                "submodule" => Of(Listed, look with { Status = status with { SubmoduleFiles = true } }, false, "submodule"),
                "submodule repository" => Of(Listed, look with { SubmoduleRepositories = true }, false, "submodule"),
                "changes unknown" => Of(Listed, look with { Status = status with { Changes = null, NotCompared = "Not compared: a filter." } }, false, "a filter"),
                "diverged" => Of(Listed, look with { Status = status with { Diverged = true, Commits = 1 }, Head = Other }, false, "parted"),
                "commits unknown" => Of(Listed, look with { Status = status with { Commits = null } }, false, "commits are unknown"),
                "no head" => Of(Listed, look with { Head = null }, false, "commits are unknown"),
                // No commits ahead is not the same as being at the base.
                "none ahead elsewhere" => Of(Listed, look with { Head = Other }, false, "commits are unknown"),
                _ => Of(Listed, look with { Status = status with { Commits = 1 } }, false, "commits are unknown")
            };
            var offer = WorktreeCleanup.Offer(entry, seen, open);
            Assert.Equal(WorktreeAction.None, offer.Action);
            Assert.Contains(why, offer.Why);
            if (seen is null) continue;
            // Nor is it done when it is asked for all the same.
            foreach (var action in new[] { WorktreeAction.Remove, WorktreeAction.ForceRemove })
                Assert.False(Remove(new(entry, seen, action, Branch), () => open).Removed);
        }
    }

    [Fact]
    public void Forget_IsOfferedForARecordWhoseWorktreeIsGone_AndNothingElseIs()
    {
        var gone = Listed with { Location = WorktreeLocation.Missing };
        Assert.Equal(new(WorktreeAction.Forget), WorktreeCleanup.Offer(gone, null, open: false));
        Assert.Equal(WorktreeAction.None, WorktreeCleanup.Offer(gone with { Record = null }, null, open: false).Action);
        foreach (var action in Enum.GetValues<WorktreeAction>()) Assert.False(Remove(new(gone, new(Clean, Base, false), action, Branch)).Removed);
    }

    [Fact]
    public void TheQuestion_SaysWhatGoes_AndThatTheBranchStays()
    {
        var asked = new WorktreeRemoval(Listed, new(Clean with { Changes = new(1, 2, 3), Commits = 4 }, Other, false), WorktreeAction.ForceRemove);
        Assert.Equal(["Deleted for good: 1 changed tracked file, 2 untracked files, 3 ignored entries.", "4 new commits.", "The branch " + Branch + " stays in the repository, with its 4 commits."], WorktreeCleanup.ForceWords(asked));
        var words = WorktreeCleanup.ForceWords(asked with { Look = new(Clean with { Changes = new(0, 0, 1) }, Base, false) });
        Assert.Equal(["Deleted for good: 0 changed tracked files, 0 untracked files, 1 ignored entry.", "No new commits."], words.Take(2));
        Assert.Contains("git branch -d", words[2]);
        Assert.True(WorktreeCleanup.IsConfirmed(Listed, Branch));
        foreach (var typed in new[] { null, "", Branch.ToUpperInvariant(), Branch + " ", "builder-ab12cd" }) Assert.False(WorktreeCleanup.IsConfirmed(Listed, typed));
    }

    // ---- the removals ----

    [Fact]
    public void Remove_TakesTheWorktreeItsBranchAndItsRecord_AndIsNeverForced()
    {
        var repo = Repo();
        var tree = Make(repo);
        var asked = Ask(tree);
        Assert.Equal(WorktreeAction.Remove, asked.Action);
        if (!OperatingSystem.IsWindows()) { IsGone(tree, Remove(asked)); return; }
        var (with, seen) = Recording();
        var result = WorktreeCleanup.Remove(asked, Data, _temp, () => false, with);
        IsGone(tree, result);
        Assert.Equal((false, "Removed clean worktree and branch."), (result.BranchKept, result.Reason));
        Assert.False(HasBranch(repo, tree.Branch));
        Assert.Single(seen(), line => line.Contains("worktree remove -- ", StringComparison.Ordinal));
        Assert.Single(seen(), line => line.Contains("branch -d -- " + tree.Branch, StringComparison.Ordinal));
        Assert.DoesNotContain(seen(), line => line.Contains("--force", StringComparison.Ordinal) || line.Contains("unlock", StringComparison.Ordinal) || line.Contains(" -D ", StringComparison.Ordinal) || line.Contains(" -f ", StringComparison.Ordinal));
    }

    [Fact]
    public void WorktreesOfBothRoots_AreRemovedByTheSameRules_AndOneWithoutARecordStays()
    {
        var repo = Repo();
        var legacy = TeamWorktrees.Create(repo, "Builder", _temp, Data);
        Assert.Equal(WorktreeLocation.LegacyTemp, EntryOf(legacy).Location);
        IsGone(legacy, Remove(Ask(legacy)));

        var unrecorded = TeamWorktrees.Create(repo, "Reviewer", _temp, Data, recorded: false);
        var asked = Ask(unrecorded);
        Assert.True(asked.Entry.IsVerified);
        Assert.Equal(WorktreeAction.None, asked.Action);
        Assert.Equal(new(0, 0, 0), asked.Look.Status.Changes);
        foreach (var action in new[] { WorktreeAction.Remove, WorktreeAction.ForceRemove }) IsKept(unrecorded, Remove(asked with { Action = action, Typed = unrecorded.Branch }), "no record");
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("new.txt")]
    [InlineData("run.log")]
    // A build's leftovers do not keep a closed sub-agent's worktree, and are changes all the same here.
    [InlineData("bin/a.dll")]
    public void AnyChange_NeedsAForcedRemoval_AndACleanOneIsNeverMadeOne(string file)
    {
        var tree = Make(Repo());
        var clean = Ask(tree);
        Assert.Equal(WorktreeAction.Remove, clean.Action);
        Write(tree, file, "changed\n");
        // Asked for by what was shown before, and by what is there now.
        IsKept(tree, Remove(clean), "It changed since it was shown");
        var asked = Ask(tree);
        Assert.Equal(WorktreeAction.ForceRemove, asked.Action);
        IsKept(tree, Remove(asked with { Action = WorktreeAction.Remove }), "not removed as a clean one");
        Assert.Equal("changed\n", File.ReadAllText(Path.Combine(tree.WorktreePath, file)));
        foreach (var typed in new[] { null, "", tree.Branch.ToUpperInvariant(), tree.Branch + " " }) IsKept(tree, Remove(asked with { Typed = typed }), "was not typed");
        IsGone(tree, Remove(asked));
        // With no commits of its own the branch goes too.
        Assert.False(HasBranch(tree.RepoRoot, tree.Branch));
    }

    [Fact]
    public void ForceRemove_IsForcedOnce_AndLeavesTheBranchWithItsCommits()
    {
        var repo = Repo();
        var tree = Make(repo);
        Write(tree, "work.txt");
        Ok(tree.WorktreePath, "add", ".");
        Ok(tree.WorktreePath, "commit", "-q", "-m", "work");
        Write(tree, "loose.txt");
        var tip = Git(tree.WorktreePath, "rev-parse", "HEAD").Out;
        // Merged or not: -d would take a branch that is.
        Ok(repo, "merge", "-q", "--ff-only", tree.Branch);
        var asked = Ask(tree);
        Assert.Equal(WorktreeAction.ForceRemove, asked.Action);
        Assert.Equal(1, asked.Look.Status.Commits);
        WorktreeCleanupResult result;
        if (OperatingSystem.IsWindows())
        {
            var (with, seen) = Recording();
            result = WorktreeCleanup.Remove(asked, Data, _temp, () => false, with);
            var line = Assert.Single(seen(), one => one.Contains("worktree remove", StringComparison.Ordinal));
            Assert.Equal(2, line.Split("--force").Length);
            Assert.DoesNotContain(seen(), other => other.Contains("unlock", StringComparison.Ordinal) || other.Contains(" branch ", StringComparison.Ordinal));
        }
        else result = Remove(asked);
        IsGone(tree, result);
        Assert.True(result.BranchKept);
        Assert.Equal("Removed worktree. Its branch " + tree.Branch + " stays.", result.Reason);
        Assert.Equal(tip, Git(repo, "rev-parse", "refs/heads/" + tree.Branch).Out);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABranchGitDoesNotDelete_IsSaidToStay(bool byItsLead)
    {
        var repo = Repo();
        var tree = Make(repo);
        var asked = Ask(tree);
        // The base is in no other branch any more.
        Ok(repo, "reset", "-q", "--hard", "HEAD~1");
        var result = byItsLead ? TeamWorktrees.TryRemoveIfClean(tree, _temp, Data) : Remove(asked);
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
            case "reset": Ok(tree.WorktreePath, "reset", "-q", "--hard", "HEAD~1"); break;
            case "lock": Ok(tree.RepoRoot, "worktree", "lock", "--", tree.WorktreePath); break;
            case "mark": File.Delete(Path.Combine(GitDirOf(tree), WorktreeRecords.MarkName)); break;
            case "short mark": File.WriteAllText(Path.Combine(GitDirOf(tree), WorktreeRecords.MarkName), tree.RecordId![..31]); break;
            case "record": File.Delete(Path.Combine(Records.Folder, tree.RecordId + ".json")); break;
            case "other record":
                var file = Path.Combine(Records.Folder, tree.RecordId + ".json");
                File.WriteAllText(file, File.ReadAllText(file).Replace("\"Builder\"", "\"Other\"", StringComparison.Ordinal));
                break;
            case "gitdir": File.WriteAllText(Path.Combine(GitDirOf(tree), "gitdir"), Path.Combine(_temp, "elsewhere", ".git") + "\n"); break;
            case "commondir": File.WriteAllText(Path.Combine(GitDirOf(tree), "commondir"), Directory.CreateDirectory(Path.Combine(_temp, "elsewhere")).FullName + "\n"); break;
            case "settings lock": File.WriteAllText(Path.Combine(tree.RepoRoot, ".git", "config.lock"), ""); break;
            default: throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
    }

    public static TheoryData<string, string> Drifts => new()
    {
        { "commit", "It changed since" }, { "branch", "It changed since" }, { "detached", "It changed since" }, { "reset", "It changed since" }, { "lock", "It" }, { "mark", "its mark is gone" }, { "short mark", "its mark is gone" },
        { "record", "record of it is gone or changed" }, { "other record", "record of it is gone or changed" }, { "gitdir", "does not name this folder" }, { "commondir", "" }, { "settings lock", "config.lock" }
    };

    /// <summary>Between the list and the click, once the turn has come, and at the last moment before git is run: nothing is removed, clean or forced.</summary>
    [Theory]
    [MemberData(nameof(Drifts))]
    public void WhateverChangedSinceItWasShown_KeepsTheWorktree(string what, string reason)
    {
        var repo = Repo();
        foreach (var dirty in new[] { false, true })
            foreach (var when in new[] { "before", "waiting", "last" })
            {
                var tree = Make(repo);
                if (dirty) Write(tree, "work.txt");
                var asked = Ask(tree);
                Assert.Equal(dirty ? WorktreeAction.ForceRemove : WorktreeAction.Remove, asked.Action);
                if (when == "before") Drift(tree, what);
                TeamWorktrees.Checked = when == "waiting" ? () => Drift(tree, what) : null;
                var looks = 0;
                var result = Remove(asked, () => { if (++looks == 2 && when == "last") Drift(tree, what); return false; });
                TeamWorktrees.Checked = null;
                Assert.False(result.Removed, when + ": " + result.Reason);
                Assert.Contains(reason, result.Reason);
                Assert.True(File.Exists(Path.Combine(tree.WorktreePath, "a.txt")));
                Assert.Equal(dirty, File.Exists(Path.Combine(tree.WorktreePath, "work.txt")));
                Assert.True(HasBranch(repo, tree.Branch));
                if (what == "lock") Assert.True(File.Exists(Path.Combine(GitDirOf(tree), "locked")));
                if (what != "settings lock") continue;
                // It is another program's, and stays.
                var left = Path.Combine(repo, ".git", "config.lock");
                Assert.True(File.Exists(left));
                File.Delete(left);
            }
    }

    /// <summary>The panes are asked on the window's thread, which may take long: what is written meanwhile, or while anything else is looked at, stays.</summary>
    [Theory]
    [InlineData("a.txt")]
    [InlineData("late.txt")]
    [InlineData("late.log")]
    [InlineData("bin/late.dll")]
    public void AFileWrittenWhileThePanesAreAsked_IsNotDeleted(string file)
    {
        var repo = Repo();
        foreach (var forced in new[] { false, true })
        {
            var tree = Make(repo);
            if (forced) Write(tree, "work.txt");
            var asked = Ask(tree);
            Assert.Equal(forced ? WorktreeAction.ForceRemove : WorktreeAction.Remove, asked.Action);
            var looks = 0;
            IsKept(tree, Remove(asked, () => { if (++looks == 2) Write(tree, file, "late\n"); return false; }), "It changed since");
            Assert.Equal(2, looks);
            Assert.Equal("late\n", File.ReadAllText(Path.Combine(tree.WorktreePath, file)));
        }
    }

    /// <summary>No other git is run between the last list of the files and the removal, the user's or a closed sub-agent's.</summary>
    [Theory]
    [InlineData("clean")]
    [InlineData("forced")]
    [InlineData("closed")]
    public void TheFilesAreListedRightBeforeTheRemoval(string how)
    {
        if (!OperatingSystem.IsWindows()) return;
        var tree = Make(Repo());
        if (how == "forced") Write(tree, "work.txt");
        var asked = Ask(tree);
        var (with, seen) = Recording();
        IsGone(tree, how == "closed" ? Closed(tree, with(TeamWorktrees.Place.Durable(Data))) : WorktreeCleanup.Remove(asked, Data, _temp, () => false, with));
        var lines = seen();
        var removal = Array.FindIndex(lines, line => line.Contains(" worktree remove ", StringComparison.Ordinal));
        Assert.True(removal > 0);
        Assert.Contains(" status --porcelain ", lines[removal - 1]);

        WorktreeCleanupResult Closed(TeamWorktree made, TeamWorktrees.Place place)
        {
            var result = TeamWorktrees.TryRemoveIfClean(made, place);
            Records.Forget(made);
            return result;
        }
    }

    /// <summary>Git's status says nothing of a change to such a file, so nothing is known to be clean.</summary>
    [Theory]
    [InlineData("--assume-unchanged")]
    [InlineData("--skip-worktree")]
    public void AFileGitIsToldToOverlook_KeepsTheWorktree(string flag)
    {
        var tree = Make(Repo());
        var clean = Ask(tree);
        Assert.Equal(WorktreeAction.Remove, clean.Action);
        void Hide()
        {
            Ok(tree.WorktreePath, "update-index", flag, "a.txt");
            Write(tree, "a.txt", "hidden\n");
            Assert.Equal("", Git(tree.WorktreePath, "status", "--porcelain").Out);
        }
        void IsStillThere(WorktreeCleanupResult result, string reason)
        {
            IsKept(tree, result, reason);
            Assert.Equal("hidden\n", File.ReadAllText(Path.Combine(tree.WorktreePath, "a.txt")));
        }
        void Show()
        {
            Ok(tree.WorktreePath, "update-index", flag.Replace("--", "--no-", StringComparison.Ordinal), "a.txt");
            Ok(tree.WorktreePath, "checkout", "-q", "--", "a.txt");
        }

        // Once everything else was looked at.
        var looks = 0;
        IsStillThere(Remove(clean, () => { if (++looks == 2) Hide(); return false; }), "It changed since");
        Show();
        TeamWorktrees.Checked = Hide;
        IsStillThere(TeamWorktrees.TryRemoveIfClean(tree, _temp, Data), "assume-unchanged or skip-worktree");
        TeamWorktrees.Checked = null;

        // From the start.
        IsStillThere(TeamWorktrees.TryRemoveIfClean(tree, _temp, Data), "assume-unchanged or skip-worktree");
        var asked = Ask(tree);
        Assert.Equal((WorktreeAction.None, "Changes unknown"), (asked.Action, WorktreeInventory.ChangesWords(asked.Look.Status)));
        Assert.Contains("assume-unchanged or skip-worktree", Offer(tree).Why);
        foreach (var action in new[] { WorktreeAction.Remove, WorktreeAction.ForceRemove }) IsStillThere(Remove(asked with { Action = action, Typed = tree.Branch }), "assume-unchanged or skip-worktree");
        IsStillThere(Remove(clean), "It changed since");
        Show();
        IsGone(tree, Remove(Ask(tree)));
    }

    [Fact]
    public void AnotherFileOfTheSameCount_IsNotWhatWasConfirmed()
    {
        var tree = Make(Repo());
        Write(tree, "one.txt");
        var asked = Ask(tree);
        File.Move(Path.Combine(tree.WorktreePath, "one.txt"), Path.Combine(tree.WorktreePath, "two.txt"));
        IsKept(tree, Remove(asked), "It changed since");
        Assert.True(File.Exists(Path.Combine(tree.WorktreePath, "two.txt")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void APaneOpenedMeanwhile_KeepsTheWorktree(int look)
    {
        var tree = Make(Repo());
        var looks = 0;
        IsKept(tree, Remove(Ask(tree), () => ++looks == look), "A pane is open in it");
        Assert.Equal(look, looks);
    }

    [Fact]
    public void ALockedWorktree_IsNeitherRemovedNorUnlocked()
    {
        var tree = Make(Repo());
        Drift(tree, "lock");
        var asked = Ask(tree);
        Assert.Equal(WorktreeAction.None, asked.Action);
        Assert.True(asked.Look.Locked);
        // As though it had not been seen.
        foreach (var action in new[] { WorktreeAction.Remove, WorktreeAction.ForceRemove }) IsKept(tree, Remove(asked with { Look = asked.Look with { Locked = false }, Action = action, Typed = tree.Branch }));
        Assert.Equal(new(false, "Kept worktree: it is locked."), TeamWorktrees.TryRemoveIfClean(tree, _temp, Data));
        Assert.True(File.Exists(Path.Combine(GitDirOf(tree), "locked")));
    }

    [Fact]
    public void ARepositoryOfASubmoduleKeptForTheWorktree_KeepsIt()
    {
        var tree = Make(Repo());
        Directory.CreateDirectory(Path.Combine(GitDirOf(tree), "modules", "lib"));
        Assert.Contains("submodule", Offer(tree).Why);
        IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree, _temp, Data), "git keeps a submodule's repository for it");
        Directory.Delete(Path.Combine(GitDirOf(tree), "modules", "lib"));
        Assert.Equal(WorktreeAction.Remove, Offer(tree).Action);
    }

    /// <summary>Git itself refuses such a worktree only where it is not forced, and says nothing of it in a status.</summary>
    [Theory]
    [InlineData("clean")]
    [InlineData("forced")]
    [InlineData("closed")]
    public void ARepositoryOfASubmoduleMadeAtTheLast_KeepsTheWorktree(string how)
    {
        var tree = Make(Repo());
        if (how == "forced") Write(tree, "work.txt");
        var asked = Ask(tree);
        Assert.Equal(how == "forced" ? WorktreeAction.ForceRemove : WorktreeAction.Remove, asked.Action);
        var lib = Path.Combine(GitDirOf(tree), "modules", "lib");
        void Add() => Ok(Directory.CreateDirectory(lib).FullName, "init", "-q", "--bare");
        if (how == "closed")
        {
            TeamWorktrees.Checked = Add;
            IsKept(tree, TeamWorktrees.TryRemoveIfClean(tree, _temp, Data), "git keeps a submodule's repository for it");
        }
        else
        {
            var looks = 0;
            IsKept(tree, Remove(asked, () => { if (++looks == 2) Add(); return false; }), "It changed since");
            Assert.Equal(2, looks);
        }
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

    [Fact]
    public void AWorktreeSetBackBehindItsBase_HasNoCommitsAhead_AndIsForLookingAtOnly()
    {
        var tree = Make(Repo());
        Drift(tree, "reset");
        var asked = Ask(tree);
        Assert.Equal(0, asked.Look.Status.Commits);
        Assert.Equal(WorktreeAction.None, asked.Action);
        Assert.Contains("parted", Offer(tree).Why);
    }

    [Fact]
    public void SettingsThatRunACommand_KeepTheWorktree()
    {
        var tree = Make(Repo());
        var asked = Ask(tree);
        Ok(tree.RepoRoot, "config", "filter.x.clean", "cat");
        IsKept(tree, Remove(asked), "filter.*.clean");
        Assert.Contains("filter.*.clean", Offer(tree).Why);
    }

    [Fact]
    public void SettingsAnotherProgramHasOpen_KeepTheWorktree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tree = Make(Repo());
        var asked = Ask(tree);
        using (new FileStream(Path.Combine(tree.RepoRoot, ".git", "config"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            IsKept(tree, Remove(asked), "git settings could not be read");
        IsGone(tree, Remove(asked));
    }

    [Fact]
    public void AWorktreeOfACheckoutThatIsGone_IsRemovedFromTheMainOne()
    {
        var repo = Repo();
        var linked = Path.Combine(_temp, "linked");
        Ok(repo, "worktree", "add", "-q", "-b", "linked", "--", linked);
        var tree = TeamWorktrees.Create(linked, "Builder", TeamWorktrees.Place.Durable(Data) with { Allowed = _ => true }, record: made => Records.Keep(made, "Builder", Now));
        Ok(repo, "worktree", "remove", "--", linked);
        var result = Remove(Ask(tree));
        Assert.True(result.Removed, result.Reason);
        Assert.False(HasBranch(repo, tree.Branch));
        Assert.Null(Records.Find(tree.RecordId));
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
        var there = EntryOf(tree);
        Assert.False(WorktreeCleanup.Forget(there, Data, _temp).Forgotten);
        // Not by a list that is wrong, either.
        Assert.False(WorktreeCleanup.Forget(there with { Location = WorktreeLocation.Missing }, Data, _temp).Forgotten);
        Assert.NotNull(Records.Find(tree.RecordId));

        var moved = tree.WorktreePath + "-moved";
        Directory.Move(tree.WorktreePath, moved);
        var entry = EntryOf(tree);
        Assert.Equal((WorktreeLocation.Missing, WorktreeAction.Forget), (entry.Location, WorktreeCleanup.Offer(entry, null, open: false).Action));
        // Something is there again since: a file is not nothing.
        File.WriteAllText(tree.WorktreePath, "x");
        Assert.False(WorktreeCleanup.Forget(entry, Data, _temp).Forgotten);
        File.Delete(tree.WorktreePath);
        Assert.False(WorktreeCleanup.Forget(entry with { Record = entry.Record! with { Role = "Other" } }, Data, _temp).Forgotten);
        Assert.NotNull(Records.Find(tree.RecordId));

        var (forgotten, words) = WorktreeCleanup.Forget(entry, Data, _temp);
        Assert.True(forgotten, words);
        Assert.Contains(tree.Branch, words);
        Assert.Equal(other.RecordId, Assert.Single(Records.Read().Records).Id);
        Assert.True(HasBranch(repo, tree.Branch));
        Assert.True(Directory.Exists(GitDirOf(tree)));
        Assert.True(File.Exists(Path.Combine(moved, "a.txt")));
        Assert.False(WorktreeCleanup.Forget(entry, Data, _temp).Forgotten);
    }

    [Fact]
    public void Forget_KeepsARecordOfAFolderOutsideTheRoots()
    {
        var tree = Make(Repo());
        var record = Records.Find(tree.RecordId)! with { Id = Guid.NewGuid().ToString("N"), Path = Path.Combine(_temp, "nowhere") };
        Records.Save(record);
        var entry = WorktreeInventory.List(Data, _temp).Entries.Single(one => one.Path == record.Path);
        Assert.Equal((WorktreeLocation.Unverified, WorktreeAction.None), (entry.Location, WorktreeCleanup.Offer(entry, null, open: false).Action));
        Assert.False(WorktreeCleanup.Forget(entry with { Location = WorktreeLocation.Missing }, Data, _temp).Forgotten);
        Assert.NotNull(Records.Find(record.Id));
    }

    // ---- one at a time ----

    [Fact]
    public void WhileAnotherHasTheRepository_NothingIsRemoved()
    {
        var repo = Repo();
        var tree = Make(repo);
        var asked = Ask(tree);
        using ManualResetEventSlim taken = new(), over = new();
        var other = new Thread(() =>
        {
            using var turn = TeamWorktrees.RepositoryTurn.Take(Path.Combine(repo, ".git"));
            taken.Set();
            over.Wait(TimeSpan.FromSeconds(30));
        });
        other.Start();
        try
        {
            Assert.True(taken.Wait(TimeSpan.FromSeconds(10)));
            IsKept(tree, WorktreeCleanup.Remove(asked, Data, _temp, () => false, place => place, patience: TimeSpan.FromMilliseconds(50)), "still being made or removed");
            // Another repository's turn is its own.
            using var free = TeamWorktrees.RepositoryTurn.Take(Path.Combine(_temp, "other", ".git"), TimeSpan.Zero);
            Assert.NotNull(free);
        }
        finally { over.Set(); other.Join(); }
        IsGone(tree, Remove(asked));
    }

    [Fact]
    public async Task ManyRemovalsAtOnce_TakeTurns_AndOneWorktreeGoesOnce()
    {
        var repo = Repo();
        var trees = new[] { Make(repo), Make(repo, "Second"), Make(repo, "Third") };
        var asked = trees.Select(Ask).ToList();
        var removals = asked.Concat(asked).Select(one => Task.Run(() => (one.Entry.Path, Result: Remove(one)))).ToList();
        var made = Task.Run(() => Make(repo, "Fourth"));
        var results = await Task.WhenAll(removals);
        foreach (var tree in trees)
        {
            var done = Assert.Single(results, result => result.Path == tree.WorktreePath && result.Result.Removed);
            Assert.Equal("Removed clean worktree and branch.", done.Result.Reason);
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
