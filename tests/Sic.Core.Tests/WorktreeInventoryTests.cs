using System.Diagnostics;
using System.Text.Json.Nodes;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class WorktreeInventoryTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "sic-wi-test-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    private string Data => Path.Combine(_temp, "data");
    private WorktreeRecords Records => new(Data);

    public WorktreeInventoryTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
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

    private string Repo(string name = "site")
    {
        var repo = Directory.CreateDirectory(Path.Combine(_temp, name)).FullName;
        Ok(repo, "init", "-q", "-b", "main");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        File.WriteAllText(Path.Combine(repo, ".gitignore"), "*.log\nlocal/\n");
        foreach (var file in new[] { "a.txt", "b.txt", "src/c.txt" }) File.WriteAllText(Path.Combine(repo, file), string.Concat(Enumerable.Repeat(file + " has some lines\n", 5)));
        Ok(repo, "add", ".");
        Ok(repo, "commit", "-q", "-m", "base");
        return repo;
    }

    private TeamWorktree Make(string folder, string role = "Builder", Action<TeamWorktree, string>? kept = null) =>
        TeamWorktrees.Create(folder, role, TeamWorktrees.Place.Durable(Data), summary: "some work", kept: kept, record: made => Records.Keep(made, role, Now, "lead", "child"));

    private WorktreeListing List() => WorktreeInventory.List(Data, _temp);
    private WorktreeEntry EntryOf(TeamWorktree tree) => List().Entries.Single(entry => entry.Path == tree.WorktreePath);
    private WorktreeStatus Ask(TeamWorktree tree) => WorktreeInventory.Probe(EntryOf(tree), Data, _temp);
    private static string GitDirOf(TeamWorktree tree) => Path.Combine(tree.RepoRoot, ".git", "worktrees", Path.GetFileName(tree.WorktreePath));
    private string FileOf(TeamWorktree tree) => Path.Combine(Records.Folder, tree.RecordId + ".json");

    [Fact]
    public void ANewWorktree_HasItsRecord_AndIsListedByIt()
    {
        var repo = Repo();
        var tree = Make(Path.Combine(repo, "src"));
        var record = Assert.Single(Records.Read().Records);
        Assert.Equal(new(1, tree.RecordId!, "local", tree.WorktreePath, "src", repo, Path.Combine(repo, ".git"), GitDirOf(tree), Git(repo, "rev-parse", "HEAD").Out, tree.Branch, "main", "Builder", Now, "lead", "child"), record);
        Assert.Equal(40, record.BaseCommit.Length);
        // Outside the checkout, which stays clean.
        Assert.False(TeamWorktrees.IsUnderRoot(FileOf(tree), tree.WorktreePath));
        var listing = List();
        Assert.Empty(listing.Notes);
        Assert.Equal(new(tree.WorktreePath, WorktreeLocation.Durable, "site", record), Assert.Single(listing.Entries) with { FolderMade = null });
        var status = Ask(tree);
        Assert.Equal(new(null, tree.Branch, false, new(0, 0, 0), 0), status);
        Assert.Equal(("No changes", "No new commits"), (WorktreeInventory.ChangesWords(status), WorktreeInventory.CommitsWords(EntryOf(tree), status)));
        // One made from no branch says so of its source.
        Ok(repo, "checkout", "-q", "--detach");
        var second = Make(repo, "Second");
        Assert.Null(Records.Read().Records.Single(one => one.Id == second.RecordId).SourceBranch);
    }

    [Fact]
    public void BothRoots_AreListed_AndOneOfAnEarlierVersion_HasNoKnownBase()
    {
        var repo = Repo();
        var durable = Make(repo);
        var legacy = TeamWorktrees.Create(repo, "Reviewer", _temp, Data, recorded: false);
        Assert.Equal((WorktreeLocation.Durable, WorktreeLocation.LegacyTemp), (EntryOf(durable).Location, EntryOf(legacy).Location));
        var entry = EntryOf(legacy);
        Assert.Equal(("site", null, null), (entry.Repository, entry.Record, entry.Note));
        Assert.NotNull(entry.FolderMade);
        File.WriteAllText(Path.Combine(legacy.WorktreePath, "new.txt"), "x");
        var status = Ask(legacy);
        Assert.Equal(new(null, legacy.Branch, false, new(0, 1, 0), null), status);
        Assert.Equal("Commits unknown (no saved base)", WorktreeInventory.CommitsWords(entry, status));
        // Another data folder has its own, and sees none of this one's.
        Assert.Equal([legacy.WorktreePath], WorktreeInventory.List(Path.Combine(_temp, "other"), _temp).Entries.Select(one => one.Path));
        Assert.Empty(WorktreeInventory.List(Path.Combine(_temp, "other"), Path.Combine(_temp, "no-temp")).Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecordThatCannotBeSaved_RefusesTheStart_AndLeavesTheWorktree(bool linked)
    {
        var repo = Repo();
        Directory.CreateDirectory(Data);
        var elsewhere = Directory.CreateDirectory(Path.Combine(_temp, "elsewhere")).FullName;
        if (linked) TeamWorktreesTests.Link(Records.Folder, elsewhere); else File.WriteAllText(Records.Folder, "in the way");
        (TeamWorktree Tree, string Why)? told = null;
        var refusal = Assert.Throws<TeamRefusal>(() => Make(repo, kept: (tree, why) => told = (tree, why)));
        Assert.Equal(TeamRefusal.Unavailable, refusal.Reason);
        Assert.NotNull(told);
        Assert.Contains(told.Value.Tree.WorktreePath, refusal.Message);
        Assert.Equal("Kept worktree: its record could not be saved.", told.Value.Why);
        Assert.True(File.Exists(Path.Combine(told.Value.Tree.WorktreePath, "a.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Null(EntryOf(told.Value.Tree).Record);
        if (linked) Directory.Delete(Records.Folder);
    }

    [Fact]
    public void OfManyWritersOfOneRecord_OneWritesIt()
    {
        Make(Repo());
        var record = Records.Read().Records.Single();
        for (var round = 0; round < 20; round++)
        {
            var one = record with { Id = Guid.NewGuid().ToString("N") };
            var won = new System.Collections.Concurrent.ConcurrentBag<string>();
            using var together = new Barrier(6);
            var writers = Enumerable.Range(0, 6).Select(number => new Thread(() =>
            {
                together.SignalAndWait();
                try { Records.Save(one with { Role = "writer " + number }); won.Add("writer " + number); } catch (IOException) { }
            })).ToList();
            writers.ForEach(writer => writer.Start());
            writers.ForEach(writer => writer.Join());
            Assert.Equal(Assert.Single(won), Records.Read().Records.Single(saved => saved.Id == one.Id).Role);
        }
        Assert.Equal(21, Directory.EnumerateFileSystemEntries(Records.Folder).Count());
    }

    [Fact]
    public void MoreRecordsThanAreRead_AreSaidToBe()
    {
        var repo = Repo();
        Make(repo); Make(repo, "Second");
        Assert.Empty(WorktreeInventory.List(Data, _temp, mostRecords: 2).Notes);
        var listing = WorktreeInventory.List(Data, _temp, mostRecords: 1);
        Assert.Equal("Only 1 worktree records were read; a worktree shown without its record may have one that was not.", Assert.Single(listing.Notes));
        Assert.Single(listing.Entries, entry => entry.Record is null);
    }

    [Fact]
    public void ARecordIsWrittenOnce()
    {
        var tree = Make(Repo());
        var record = Assert.Single(Records.Read().Records);
        Assert.Throws<IOException>(() => Records.Save(record with { Role = "Other" }));
        Assert.Throws<IOException>(() => Records.Save(record with { Id = @"..\escape" }));
        Assert.Equal("Builder", EntryOf(tree).Record!.Role);
        Assert.Single(Directory.EnumerateFiles(Records.Folder));
    }

    public static TheoryData<string> Damages => ["gone", "text", "null", "later", "commit", "branch", "path", "common", "gitdir", "id", "missing", "large", "unmarked", "marked"];

    [Theory]
    [MemberData(nameof(Damages))]
    public void ARecordThatIsGoneDamagedOrAnothers_LeavesTheBaseUnknown(string damage)
    {
        var tree = Make(Repo());
        var file = FileOf(tree);
        var node = JsonNode.Parse(File.ReadAllText(file))!;
        void Change(string name, JsonNode? value) { node[name] = value; File.WriteAllText(file, node.ToJsonString()); }
        switch (damage)
        {
            case "gone": File.Delete(file); break;
            case "text": File.WriteAllText(file, "{ not json"); break;
            case "null": File.WriteAllText(file, "null"); break;
            case "later": Change("Version", 2); break;
            case "commit": Change("BaseCommit", "HEAD"); break;
            case "branch": Change("Branch", "main"); break;
            case "path": Change("Path", @"\\server\share\tree"); break;
            case "common": node["GitDir"] = Path.Combine(_temp, "other", ".git", "worktrees", "x"); Change("CommonDir", Path.Combine(_temp, "other", ".git")); break;
            case "gitdir": Change("GitDir", Path.Combine(_temp, "site", ".git", "worktrees", "x")); break;
            case "id": Change("Id", Guid.NewGuid().ToString("N")); break;
            case "missing": node.AsObject().Remove("Source"); File.WriteAllText(file, node.ToJsonString()); break;
            case "large": File.AppendAllText(file, new string(' ', WorktreeRecords.MostBytes)); break;
            case "unmarked": File.Delete(Path.Combine(GitDirOf(tree), WorktreeRecords.MarkName)); break;
            case "marked": File.WriteAllText(Path.Combine(GitDirOf(tree), WorktreeRecords.MarkName), Guid.NewGuid().ToString("N")); break;
        }
        var entry = EntryOf(tree);
        Assert.Equal((WorktreeLocation.Durable, (WorktreeRecord?)null), (entry.Location, entry.Record));
        var another = damage is "common" or "gitdir" or "unmarked" or "marked";
        Assert.Equal(another ? "The saved record does not match the worktree." : null, entry.Note);
        Assert.Equal(another || damage == "gone" ? 0 : 1, List().Notes.Count);
        // HEAD is at the very base, and that is not said.
        var status = Ask(tree);
        Assert.Equal((null, new(0, 0, 0)), (status.Commits, status.Changes));
        Assert.True(Directory.Exists(tree.WorktreePath));
    }

    [Fact]
    public void ABaseTheRepositoryDoesNotHave_IsUnknown()
    {
        var tree = Make(Repo());
        File.WriteAllText(FileOf(tree), File.ReadAllText(FileOf(tree)).Replace(tree.BaseCommit, new string('a', 40), StringComparison.Ordinal));
        Assert.NotNull(EntryOf(tree).Record);
        var status = Ask(tree);
        Assert.Equal((null, null, false), (status.Problem, status.Commits, status.Diverged));
    }

    [Fact]
    public void AnotherWorktreeAtTheSamePath_HasNothingOfTheFirstOnesRecord()
    {
        var repo = Repo();
        var first = Make(repo);
        var listed = EntryOf(first);
        Assert.NotNull(listed.Record);
        // Made again by hand, of the same repository: the path, git's folder for it and the branch are all as before.
        Ok(repo, "worktree", "remove", "--", first.WorktreePath);
        Ok(repo, "commit", "-q", "--allow-empty", "-m", "since");
        Ok(repo, "worktree", "add", "-q", "-B", first.Branch, "--", first.WorktreePath);
        Assert.True(Directory.Exists(GitDirOf(first)));
        var entry = EntryOf(first);
        Assert.Equal((WorktreeLocation.Durable, null, "The saved record does not match the worktree."), (entry.Location, entry.Record, entry.Note));
        Assert.Equal((null, new(0, 0, 0)), (Ask(first).Commits, Ask(first).Changes));
        // Asked about by the list of before.
        Assert.Equal(new("The worktree was replaced since it was listed."), WorktreeInventory.Probe(listed, Data, _temp));

        // One SicTerm makes there has its own record, and the first's is passed over.
        Ok(repo, "worktree", "remove", "--force", "--", first.WorktreePath);
        Ok(repo, "branch", "-D", first.Branch);
        var nonce = first.WorktreePath[^6..];
        var second = TeamWorktrees.Create(repo, "Builder", TeamWorktrees.Place.Durable(Data), nonce, "some work", record: made => Records.Keep(made, "Builder", Now));
        Assert.Equal((first.WorktreePath, first.Branch), (second.WorktreePath, second.Branch));
        Assert.Equal((second.RecordId, null, 0), (EntryOf(second).Record!.Id, EntryOf(second).Note, Ask(second).Commits));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingASubAgent_LeavesAnotherWorktreeAtItsPath_AndEveryOtherRecord(bool late)
    {
        var repo = Repo();
        var first = Make(repo);
        // The path, the branch and the commit are all as before, and it is as clean.
        void Again()
        {
            Ok(repo, "worktree", "remove", "--", first.WorktreePath);
            Ok(repo, "worktree", "add", "-q", "-B", first.Branch, "--", first.WorktreePath, first.BaseCommit);
        }
        if (!late) Again();
        TeamWorktrees.Checked = late ? Again : null;
        try { Assert.Equal(new(false, "Kept worktree: it is not the one SicTerm made there, or its mark is gone."), TeamWorktrees.TryRemoveIfClean(first, _temp, Data)); }
        finally { TeamWorktrees.Checked = null; }
        Assert.True(File.Exists(Path.Combine(first.WorktreePath, "a.txt")));
        Assert.Contains(first.Branch, Git(repo, "branch", "--list", first.Branch).Out);
        Assert.True(File.Exists(FileOf(first)));

        // Its path, branch and commit alone say nothing: one without a record stays.
        Assert.Equal(new(false, "Kept worktree: SicTerm has no record of it."), TeamWorktrees.TryRemoveIfClean(first with { RecordId = null }, _temp, Data));
        Ok(repo, "worktree", "remove", "--", first.WorktreePath);
        Ok(repo, "branch", "-D", first.Branch);
        var second = TeamWorktrees.Create(repo, "Builder", TeamWorktrees.Place.Durable(Data), first.WorktreePath[^6..], "some work", record: made => Records.Keep(made, "Builder", Now));
        Assert.Equal((first.WorktreePath, first.Branch, first.BaseCommit), (second.WorktreePath, second.Branch, second.BaseCommit));
        Assert.False(TeamWorktrees.TryRemoveIfClean(first, _temp, Data).Removed);
        var removed = TeamWorktrees.TryRemoveIfClean(second, _temp, Data);
        Assert.True(removed.Removed, removed.Reason);
        Assert.False(Directory.Exists(second.WorktreePath));
        // Its own record goes, and not the one of the first at the same path.
        Records.Forget(second);
        Assert.Equal(first.RecordId, Assert.Single(Records.Read().Records).Id);
        Records.Forget(first);
        Assert.Empty(Records.Read().Records);
    }

    [Theory]
    [InlineData("the folder")]
    [InlineData("the data folder")]
    [InlineData("above it")]
    [InlineData("a network")]
    public void RecordsBehindALinkOrOnANetwork_AreNotReadWrittenOrDropped(string what)
    {
        var tree = Make(Repo());
        var record = Records.Read().Records.Single();
        // The very records, by a way that leads through a link.
        var (link, target, data) = what switch
        {
            "the folder" => (Path.Combine(_temp, "other", WorktreeRecords.FolderName), Records.Folder, Path.Combine(_temp, "other")),
            "the data folder" => (Path.Combine(_temp, "other"), Data, Path.Combine(_temp, "other")),
            "above it" => (Path.Combine(_temp, "other"), _temp, Path.Combine(_temp, "other", "data")),
            _ => ("", "", Data)
        };
        if (what == "the folder") Directory.CreateDirectory(data);
        if (link.Length > 0) TeamWorktreesTests.Link(link, target); else WindowsFolders.Drives = _ => DriveType.Network;
        try
        {
            var there = new WorktreeRecords(data);
            Assert.True(File.Exists(Path.Combine(there.Folder, record.Id + ".json")));
            const string refused = "The folder of worktree records is on a network or behind a link.";
            var read = there.Read();
            Assert.Equal((0, 0, false, refused), (read.Records.Count, read.Unreadable, read.More, read.Refused));
            Assert.Contains(refused, WorktreeInventory.List(data, Path.Combine(_temp, "none")).Notes);
            Assert.Equal(refused, Assert.Throws<IOException>(() => there.Save(record with { Id = Guid.NewGuid().ToString("N") })).Message);
            there.Forget(tree with { WorktreePath = Path.Combine(_temp, "gone") });
            Directory.Move(tree.WorktreePath, tree.WorktreePath + "-moved");
            there.Forget(tree);
            Assert.Single(Directory.EnumerateFiles(Records.Folder));
        }
        finally { WindowsFolders.Drives = null; if (link.Length > 0) Directory.Delete(link); }
        // By their own way they are there, and this one may go now.
        Assert.Equal(record, Records.Read().Records.Single());
        Records.Forget(tree);
        Assert.Empty(Records.Read().Records);
    }

    [Fact]
    public void AWorktreeReplacedWhileGitIsAsked_IsNotSpokenFor()
    {
        var tree = Make(Repo());
        var entry = EntryOf(tree);
        var status = WorktreeInventory.Probe(entry, Data, _temp, place => { File.Delete(Path.Combine(GitDirOf(tree), WorktreeRecords.MarkName)); return place; });
        Assert.Equal(new("The worktree was replaced since it was listed."), status);
    }

    [Fact]
    public void ARecordWhoseWorktreeIsGone_IsMissing_AndOneOfAnotherPlaceIsNotLookedAt()
    {
        var repo = Repo();
        var gone = Make(repo);
        Ok(repo, "worktree", "remove", "--", gone.WorktreePath);
        var entry = EntryOf(gone);
        Assert.Equal((WorktreeLocation.Missing, "site", "Builder"), (entry.Location, entry.Repository, entry.Record!.Role));
        Assert.NotNull(WorktreeInventory.Probe(entry, Data, _temp).Problem);

        var outside = Path.Combine(_temp, "site");
        Records.Save(entry.Record with { Id = Guid.NewGuid().ToString("N"), Path = outside });
        var other = List().Entries.Single(one => one.Path == outside);
        Assert.Equal(WorktreeLocation.Unverified, other.Location);
        Assert.NotNull(WorktreeInventory.OpenProblem(outside, Data, _temp, forShell: false));

        // The removed one's record goes when SicTerm removed it, and no other's.
        Records.Forget(gone with { RecordId = null });
        Records.Forget(gone with { RecordId = Path.Combine("..", "x") });
        Assert.Equal(2, List().Entries.Count);
        Records.Forget(gone);
        Assert.Equal([outside], List().Entries.Select(one => one.Path));
        var kept = Make(repo, "Kept");
        Records.Forget(kept);
        Assert.NotNull(EntryOf(kept).Record);
    }

    [Fact]
    public void FoldersThatAreNoWorktrees_AreUnverified_AndGitIsNotRunInThem()
    {
        var repo = Repo();
        var tree = Make(repo);
        var root = TeamWorktrees.DurableRoot(Data);
        string Folder(string name, string? gitFile)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            if (gitFile is not null) File.WriteAllText(Path.Combine(folder, ".git"), gitFile);
            return folder;
        }
        var own = File.ReadAllText(Path.Combine(tree.WorktreePath, ".git"));
        var link = Path.Combine(root, "a-link");
        TeamWorktreesTests.Link(link, repo);
        // A repository of its own, whose settings would be gone by.
        var nested = Folder("nested", null);
        Ok(nested, "init", "-q");
        // One behind a link, whichever repository that is.
        var through = Path.Combine(_temp, "through");
        TeamWorktreesTests.Link(through, repo);
        var behind = own.Replace("/site/", "/through/", StringComparison.Ordinal);
        Assert.NotEqual(own, behind);
        string[] hostile = [link, nested, Folder("plain", null), Folder("copied", own), Folder("share", "gitdir: //server/share/repo/.git/worktrees/x\n"), Folder("unc", @"gitdir: \\server\share\repo\.git\worktrees\x"),
            Folder("nowhere", "gitdir: C:/no/such/.git/worktrees/x\n"), Folder("main", "gitdir: " + repo.Replace('\\', '/') + "/.git\n"), Folder("behind", behind), Folder("words", "hello")];
        try
        {
            var entries = List().Entries;
            Assert.Equal(hostile.Length + 1, entries.Count);
            foreach (var path in hostile)
            {
                var entry = entries.Single(one => one.Path == path);
                Assert.True(entry is { Location: WorktreeLocation.Unverified, Note.Length: > 0, Record: null }, path);
                var ran = false;
                var status = WorktreeInventory.Probe(entry with { Location = WorktreeLocation.Durable, Note = null }, Data, _temp, place => { ran = true; return place; });
                Assert.True(status.Problem is not null && !ran, path);
                Assert.NotNull(WorktreeInventory.OpenProblem(path, Data, _temp, forShell: true));
                // A plain folder may be looked at in File Explorer; a link may not.
                Assert.Equal(path == link, WorktreeInventory.OpenProblem(path, Data, _temp, forShell: false) is not null);
            }
            Assert.Null(WorktreeInventory.OpenProblem(tree.WorktreePath, Data, _temp, forShell: true));
            foreach (var path in new[] { root, Data, repo, Path.Combine(tree.WorktreePath, "src"), @"\\server\share", "relative", Path.Combine(root, "gone") })
                Assert.NotNull(WorktreeInventory.OpenProblem(path, Data, _temp, forShell: false));

            // The repository's own file for the worktree names another: neither is believed.
            var admin = Path.Combine(repo, ".git", "worktrees", Path.GetFileName(tree.WorktreePath));
            File.WriteAllText(Path.Combine(admin, "commondir"), "//server/share/.git\n");
            Assert.Equal(WorktreeLocation.Unverified, EntryOf(tree).Location);
            File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
            Assert.Equal(WorktreeLocation.Durable, EntryOf(tree).Location);
            File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(root, "plain", ".git") + "\n");
            Assert.Equal(WorktreeLocation.Unverified, EntryOf(tree).Location);
        }
        finally { Directory.Delete(link); Directory.Delete(through); }
    }

    [Fact]
    public void ARootThatIsALink_IsNotLookedIn()
    {
        Directory.CreateDirectory(Data);
        var elsewhere = Directory.CreateDirectory(Path.Combine(_temp, "elsewhere")).FullName;
        Directory.CreateDirectory(Path.Combine(elsewhere, "a"));
        var root = TeamWorktrees.DurableRoot(Data);
        TeamWorktreesTests.Link(root, elsewhere);
        try
        {
            var listing = List();
            Assert.Empty(listing.Entries);
            Assert.Contains(root, Assert.Single(listing.Notes));
        }
        finally { Directory.Delete(root); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADataFolderThatIsALink_OrBehindOne_HoldsNoWorktrees(bool above)
    {
        var repo = Repo();
        var real = Directory.CreateDirectory(Path.Combine(_temp, "real")).FullName;
        Directory.CreateDirectory(Path.Combine(real, "inner", "worktrees", "a"));
        var link = Path.Combine(_temp, "linked");
        TeamWorktreesTests.Link(link, above ? real : Path.Combine(real, "inner"));
        var data = above ? Path.Combine(link, "inner") : link;
        try
        {
            // The data folder itself is refused already for the empty folder of hooks in it.
            Assert.Contains(above ? "is a link" : "git-hooks", Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Builder", TeamWorktrees.Place.Durable(data))).Message);
            Assert.True(TeamWorktrees.Place.Durable(data).Linked(TeamWorktrees.DurableRoot(data)));
            Assert.Empty(Git(repo, "branch", "--list", "sicterm/*").Out);
            var listing = WorktreeInventory.List(data, _temp);
            Assert.Empty(listing.Entries);
            Assert.Contains(TeamWorktrees.DurableRoot(data), listing.Notes[0]);
            Assert.Equal("The folder of worktree records is on a network or behind a link.", listing.Notes[1]);
            Assert.NotNull(WorktreeInventory.OpenProblem(Path.Combine(TeamWorktrees.DurableRoot(data), "a"), data, _temp, forShell: false));
            // The same of the folder earlier versions used.
            Directory.CreateDirectory(Path.Combine(real, "inner", "SicTerm", "worktrees", "b"));
            Assert.Empty(WorktreeInventory.List(Data, data).Entries);
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void ASubmodulesFolderThatIsALink_IsNotLookedIn()
    {
        var top = Directory.CreateDirectory(Path.Combine(_temp, "top")).FullName;
        var empty = Directory.CreateDirectory(Path.Combine(_temp, "empty")).FullName;
        Directory.CreateDirectory(Path.Combine(top, "plain"));
        Directory.CreateDirectory(Path.Combine(empty, "inner"));
        TeamWorktreesTests.Link(Path.Combine(top, "lib"), Path.Combine(empty, "inner"));
        TeamWorktreesTests.Link(Path.Combine(top, "way"), empty);
        try
        {
            Assert.False(WorktreeIgnored.SubmoduleHoldsFiles(["plain", "gone"], top));
            // What they lead to is empty, and that is not found out.
            foreach (var path in new[] { "lib", "way/inner", "../empty/inner" }) Assert.True(WorktreeIgnored.SubmoduleHoldsFiles([path], top), path);
        }
        finally { Directory.Delete(Path.Combine(top, "lib")); Directory.Delete(Path.Combine(top, "way")); }
    }

    [Theory]
    [InlineData("clean")]
    [InlineData("process")]
    public void AFilterOfTheUsersOwnSettings_IsNotRun_AndFilesThatHaveItAreNotCompared(string kind)
    {
        var repo = Repo();
        File.WriteAllText(Path.Combine(repo, ".gitattributes"), "*.txt filter=mine\n");
        Ok(repo, "add", "."); Ok(repo, "commit", "-q", "-m", "attributes");
        var tree = Make(repo);
        var (marker, settings, included) = (Path.Combine(_temp, "ran"), Path.Combine(_temp, "global"), Path.Combine(_temp, "included"));
        File.WriteAllText(settings, "[include]\n\tpath = included\n");
        File.WriteAllText(included, "[filter \"mine\"]\n\t" + kind + " = \"echo ran > '" + marker.Replace('\\', '/') + "'; cat\"\n\trequired = true\n");
        TeamWorktrees.Place Mine(TeamWorktrees.Place place) => place with { Variables = new Dictionary<string, string> { ["GIT_CONFIG_GLOBAL"] = settings } };
        // As long as it was, so that git has to read it to know.
        void Touch(string name) { var file = Path.Combine(tree.WorktreePath, name); var text = File.ReadAllText(file); File.WriteAllText(file, "X" + text[1..]); }
        Touch("a.txt");
        // Shown to run on a status that leaves it on.
        var place = Mine(TeamWorktrees.Place.Durable(Data)) with { ReadsOnly = true };
        TeamWorktrees.StatusOf(tree.WorktreePath, place);
        Assert.True(File.Exists(marker));
        File.Delete(marker);

        Touch("b.txt");
        Ok(tree.WorktreePath, "-c", "filter.mine.clean=", "commit", "-q", "--allow-empty", "-m", "one");
        var status = WorktreeInventory.Probe(EntryOf(tree), Data, _temp, Mine);
        Assert.Equal((null, null, "Not compared: files have the git filter mine, which is not run here.", 1), (status.Problem, status.Changes, status.NotCompared, status.Commits));
        Assert.Equal(("Changes unknown", "1 new commit"), (WorktreeInventory.ChangesWords(status), WorktreeInventory.CommitsWords(EntryOf(tree), status)));
        Assert.False(File.Exists(marker));

        // With no file that has it, the comparison is as good as any.
        File.WriteAllText(Path.Combine(tree.WorktreePath, ".gitattributes"), "*.none filter=mine\n");
        status = WorktreeInventory.Probe(EntryOf(tree), Data, _temp, Mine);
        Assert.Equal((new(3, 0, 0), null), (status.Changes, status.NotCompared));
        Assert.False(File.Exists(marker));

        // A name git could not be told to leave out.
        File.WriteAllText(included, "[filter \"a=b\"]\n\tclean = cat\n");
        Assert.Equal((null, "Not compared: git's settings have a filter that cannot be switched off."), (WorktreeInventory.Probe(EntryOf(tree), Data, _temp, Mine) is var other ? other.Changes : null, other.NotCompared));
    }

    /// <summary>A git that takes half a minute over its first status, and says when it began.</summary>
    private (string Git, string Began) Slow()
    {
        var (git, began) = (Path.Combine(_temp, "slow-git.cmd"), Path.Combine(_temp, "began"));
        File.WriteAllText(git, "@echo off\r\nif exist \"" + began + "\" goto run\r\necho %* | findstr /c:\" status \" >nul\r\nif errorlevel 1 goto run\r\necho x>\"" + began + "\"\r\nping -n 30 127.0.0.1 >nul\r\n:run\r\ngit %*\r\n");
        return (git, began);
    }

    private static async Task Until(Func<bool> so)
    {
        for (var wait = 0; wait < 1000 && !so(); wait++) await Task.Delay(10);
        Assert.True(so());
    }

    [Fact]
    public async Task ASettingWrittenWhileGitIsAtWork_IsWritten_AndTheFilesAreComparedAgain()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        var tree = Make(repo);
        File.WriteAllText(Path.Combine(tree.WorktreePath, "new.txt"), "x");
        var (git, began) = Slow();
        var entry = EntryOf(tree);
        var probe = Task.Run(() => WorktreeInventory.Probe(entry, Data, _temp, place => place with { Git = git }));
        await Until(() => File.Exists(began));
        // Held now, by a status that would go on for long.
        Assert.Throws<IOException>(() => File.AppendAllText(Path.Combine(repo, ".git", "config"), "x"));
        Ok(repo, "config", "test.value", "written");
        Assert.Equal("written", Git(repo, "config", "test.value").Out);
        var status = await probe;
        Assert.Equal((null, new(0, 1, 0), null), (status.Problem, status.Changes, status.NotCompared));
    }

    /// <summary>A driver comes into the user's own settings once they were gone through: while the files are compared and that is begun again, or as it ends.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFilterThatComesMeanwhile_IsNotRun_AndTheFilesAreNotCompared(bool asItEnds)
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        File.WriteAllText(Path.Combine(repo, ".gitattributes"), "*.txt filter=mine\n");
        Ok(repo, "add", "."); Ok(repo, "commit", "-q", "-m", "attributes");
        var tree = Make(repo);
        var entry = EntryOf(tree);
        var file = Path.Combine(tree.WorktreePath, "a.txt");
        File.WriteAllText(file, "X" + File.ReadAllText(file)[1..]);
        var (marker, settings, later) = (Path.Combine(_temp, "ran"), Path.Combine(_temp, "global"), Path.Combine(_temp, "later"));
        File.WriteAllText(settings, "");
        File.WriteAllText(later, "[filter \"mine\"]\n\tclean = \"echo ran > '" + marker.Replace('\\', '/') + "'; cat\"\n");
        var (git, began) = Slow();
        if (asItEnds) File.WriteAllText(git, "@echo off\r\ngit %*\r\nif errorlevel 1 exit /b %errorlevel%\r\necho %* | findstr /c:\" status \" >nul\r\nif not errorlevel 1 copy /y \"" + later + "\" \"" + settings + "\" >nul\r\nexit /b 0\r\n");
        TeamWorktrees.Place Mine(TeamWorktrees.Place place) => place with { Git = git, Variables = new Dictionary<string, string> { ["GIT_CONFIG_GLOBAL"] = settings } };
        var probe = Task.Run(() => WorktreeInventory.Probe(entry, Data, _temp, Mine));
        if (!asItEnds)
        {
            await Until(() => File.Exists(began));
            File.Copy(later, settings, overwrite: true);
            Ok(repo, "config", "test.value", "written");
        }
        var status = await probe;
        Assert.Equal((null, null, "Not compared: files have the git filter mine, which is not run here."), (status.Problem, status.Changes, status.NotCompared));
        Assert.False(File.Exists(marker));
        // It would have run.
        TeamWorktrees.StatusOf(tree.WorktreePath, Mine(TeamWorktrees.Place.Durable(Data)) with { ReadsOnly = true });
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task SettingsAreWritten_WhileWorktreesAreAskedAboutOverAndOver()
    {
        var repo = Repo();
        var entries = new[] { Make(repo), Make(repo, "Second"), Make(repo, "Third") }.Select(EntryOf).ToList();
        using var enough = new CancellationTokenSource();
        var asked = 0;
        var probes = entries.Select(entry => Task.Run(() =>
        {
            while (!enough.IsCancellationRequested) { Assert.Null(WorktreeInventory.Probe(entry, Data, _temp).Problem); Interlocked.Increment(ref asked); }
        })).ToList();
        try { for (var number = 0; number < 25; number++) Ok(repo, "config", "test.value", number.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        finally { await enough.CancelAsync(); }
        await Task.WhenAll(probes);
        Assert.Equal("24", Git(repo, "config", "test.value").Out);
        Assert.True(asked >= 3);
    }

    [Fact]
    public void ALockThatWasLeftBehind_KeepsNothingFromBeingCompared()
    {
        var repo = Repo();
        var tree = Make(repo);
        File.WriteAllText(Path.Combine(repo, ".git", "config.lock"), "");
        Assert.Equal((null, new(0, 0, 0)), (Ask(tree).NotCompared, Ask(tree).Changes));
    }

    /// <summary>A lock that is there already when the look begins is no reason to miss the next one.</summary>
    [Fact]
    public async Task ASettingWrittenAfterALockWasLeftBehind_IsWritten()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        var entry = EntryOf(Make(repo));
        var (git, began) = Slow();
        var lockFile = Path.Combine(repo, ".git", "config.lock");
        File.WriteAllText(lockFile, "");
        File.SetLastWriteTimeUtc(lockFile, DateTime.UtcNow.AddMinutes(-5));
        var probe = Task.Run(() => WorktreeInventory.Probe(entry, Data, _temp, place => place with { Git = git }));
        await Until(() => File.Exists(began));
        File.Delete(lockFile);
        Ok(repo, "config", "test.value", "written");
        var status = await probe;
        Assert.Equal((null, new(0, 0, 0), null), (status.Problem, status.Changes, status.NotCompared));
    }

    /// <summary>A git that starts as another puts new settings in place may not open them: it is asked again, and the worktree is not said to be another's.</summary>
    [Theory]
    [InlineData("--absolute-git-dir")]
    [InlineData("--git-common-dir")]
    [InlineData("symbolic-ref")]
    public async Task SettingsThatCannotBeOpenedForAMoment_AreAskedForAgain(string during)
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        var tree = Make(repo);
        var entry = EntryOf(tree);
        var (git, begin, begun, ended) = Waiting(during);
        var probe = Task.Run(() => WorktreeInventory.Probe(entry, Data, _temp, place => place with { Git = git }));
        await Until(() => File.Exists(begun));
        using (new FileStream(Path.Combine(repo, ".git", "config"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            File.WriteAllText(begin, "");
            await Until(() => File.Exists(ended));
        }
        var status = await probe;
        Assert.Equal((null, tree.Branch, new(0, 0, 0), null), (status.Problem, status.Branch, status.Changes, status.NotCompared));
    }

    /// <summary>A git that waits, the first time it is asked <paramref name="during"/>, until it is told to begin; and says when it was asked and when it ended.</summary>
    private (string Git, string Begin, string Begun, string Ended) Waiting(string during)
    {
        var (git, begin, begun, ended) = (Path.Combine(_temp, "waiting-git.cmd"), Path.Combine(_temp, "begin"), Path.Combine(_temp, "begun"), Path.Combine(_temp, "ended"));
        File.WriteAllText(git, "@echo off\r\nif exist \"" + begun + "\" goto run\r\necho %* | findstr /c:\"" + during + "\" >nul\r\nif errorlevel 1 goto run\r\necho x>\"" + begun + "\"\r\n:wait\r\nif not exist \"" + begin + "\" goto wait\r\ngit %*\r\nset code=%errorlevel%\r\necho x>\"" + ended + "\"\r\nexit /b %code%\r\n:run\r\ngit %*\r\n");
        return (git, begin, begun, ended);
    }

    /// <summary>
    /// The user's own settings cannot be opened as git asks for them, and have a filter once they can: a status is not simply run again, and filters that
    /// were asked for meanwhile, which git answers without that file's, are not taken for all there are.
    /// </summary>
    [Theory]
    [InlineData(" status ")]
    [InlineData("--get-regexp")]
    public async Task AFilterThatComesWhileTheUsersSettingsAreShut_IsNotRun(string during)
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        File.WriteAllText(Path.Combine(repo, ".gitattributes"), "*.txt filter=mine\n");
        Ok(repo, "add", "."); Ok(repo, "commit", "-q", "-m", "attributes");
        var tree = Make(repo);
        var entry = EntryOf(tree);
        // As long as it was, so that git has to read it to know.
        var file = Path.Combine(tree.WorktreePath, "a.txt");
        File.WriteAllText(file, "X" + File.ReadAllText(file)[1..]);
        var (marker, settings) = (Path.Combine(_temp, "ran"), Path.Combine(_temp, ".gitconfig"));
        File.WriteAllText(settings, "");
        var (git, begin, begun, ended) = Waiting(during);
        TeamWorktrees.Place Mine(TeamWorktrees.Place place) => place with { Git = git, Variables = new Dictionary<string, string> { ["GIT_CONFIG_GLOBAL"] = settings } };
        var probe = Task.Run(() => WorktreeInventory.Probe(entry, Data, _temp, Mine));
        await Until(() => File.Exists(begun));
        using (var shut = new FileStream(settings, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            File.WriteAllText(begin, "");
            await Until(() => File.Exists(ended));
            shut.Write(System.Text.Encoding.UTF8.GetBytes("[filter \"mine\"]\n\tclean = \"echo ran > '" + marker.Replace('\\', '/') + "'; cat\"\n"));
        }
        var status = await probe;
        Assert.False(File.Exists(marker));
        Assert.Equal((null, null, "Not compared: files have the git filter mine, which is not run here."), (status.Problem, status.Changes, status.NotCompared));
        // It would have run.
        TeamWorktrees.StatusOf(tree.WorktreePath, Mine(TeamWorktrees.Place.Durable(Data)) with { ReadsOnly = true });
        Assert.True(File.Exists(marker));
    }

    /// <summary>What a status said may take long to come in once it has ended, as while another process still has its output: the settings are not held for that.</summary>
    [Fact]
    public async Task OnceTheStatusHasEnded_TheSettingsAreWritten_AndItsAnswerCounts()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        var tree = Make(repo);
        File.WriteAllText(Path.Combine(tree.WorktreePath, "new.txt"), "x");
        var entry = EntryOf(tree);
        var (git, asked, ended) = (Path.Combine(_temp, "open-git.cmd"), Path.Combine(_temp, "asked"), Path.Combine(_temp, "ended"));
        // The ping keeps the end of the errors open for some seconds. What started it is gone, so that it is not stopped with the git.
        File.WriteAllText(git, "@echo off\r\necho %* | findstr /c:\" status \" >nul\r\nif errorlevel 1 goto run\r\necho x>>\"" + asked + "\"\r\ngit %*\r\ncmd /d /c \"start /b ping -n 6 127.0.0.1 >nul\"\r\necho x>\"" + ended + "\"\r\nexit /b 0\r\n:run\r\ngit %*\r\n");
        var probe = Task.Run(() => WorktreeInventory.Probe(entry, Data, _temp, place => place with { Git = git }));
        await Until(() => File.Exists(ended));
        // The command itself is gone a moment after it says so.
        await Task.Delay(500);
        Ok(repo, "config", "test.value", "written");
        Assert.False(probe.IsCompleted);
        var status = await probe;
        Assert.Equal((null, new(0, 1, 0), null), (status.Problem, status.Changes, status.NotCompared));
        Assert.Single(File.ReadAllLines(asked));
    }

    /// <summary>Output that does not end once the status has: the look ends in its time all the same, with the thread that watches the settings, which it waits for.</summary>
    [Fact]
    public async Task OutputThatStaysOpen_IsNotWaitedForPastTheDeadline()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        var tree = Make(repo);
        var entry = EntryOf(tree);
        var (git, ended) = (Path.Combine(_temp, "open-git.cmd"), Path.Combine(_temp, "ended"));
        File.WriteAllText(git, "@echo off\r\necho %* | findstr /c:\" status \" >nul\r\nif errorlevel 1 goto run\r\ngit %*\r\ncmd /d /c \"start /b ping -n 25 127.0.0.1 >nul\"\r\necho x>\"" + ended + "\"\r\nexit /b 0\r\n:run\r\ngit %*\r\n");
        var clock = Stopwatch.StartNew();
        var probe = Task.Run(() => WorktreeInventory.Probe(entry, Data, _temp, place => place with { Git = git }, whole: TimeSpan.FromSeconds(6)));
        await Until(() => File.Exists(ended));
        await Task.Delay(500);
        Ok(repo, "config", "test.value", "written");
        Assert.False(probe.IsCompleted);
        Assert.Equal(new("Git did not answer in time."), await probe);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), clock.Elapsed.ToString());
        // By its own patience, and where what has the output open cannot be ended either.
        foreach (var readsOnly in new[] { true, false })
        {
            clock.Restart();
            Assert.Null(TeamWorktrees.StatusOf(tree.WorktreePath, TeamWorktrees.Place.Durable(Data) with { Git = git, ReadsOnly = readsOnly, Patience = TimeSpan.FromSeconds(4) }).Listed);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
        }
    }

    /// <summary>A program SicTerm starts beside a git may have that one's output open for as long as it runs: every answer is there all the same, and in time.</summary>
    [Fact]
    public void AProgramStartedBesideAGit_DoesNotHoldUpItsAnswer()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tree = Make(Repo());
        File.WriteAllText(Path.Combine(tree.WorktreePath, "new é.txt"), "x");
        var entry = EntryOf(tree);
        var others = new List<Process>();
        try
        {
            Sic.Core.Terminals.ProcessJob.Making = () => others.Add(Process.Start(new ProcessStartInfo("ping", "-n 40 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!);
            var status = WorktreeInventory.Probe(entry, Data, _temp);
            Assert.Equal((null, tree.Branch, new(0, 1, 0), null, 0), (status.Problem, status.Branch, status.Changes, status.NotCompared, status.Commits));
            Assert.True(others.Count > 5);
            Assert.All(others, other => Assert.False(other.HasExited));
        }
        finally
        {
            Sic.Core.Terminals.ProcessJob.Making = null;
            foreach (var other in others) { if (!other.HasExited) other.Kill(); other.Dispose(); }
        }
    }

    /// <summary>What a git said is still made into text when its time is over: that is not waited for.</summary>
    [Fact]
    public void AnAnswerThatIsNotReadyInTime_IsNotWaitedFor()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tree = Make(Repo());
        using ManualResetEventSlim reached = new(), goOn = new();
        try
        {
            Sic.Core.Terminals.ProcessJob.Decoding = () => { reached.Set(); goOn.Wait(TimeSpan.FromSeconds(30)); };
            var clock = Stopwatch.StartNew();
            Assert.Null(TeamWorktrees.StatusOf(tree.WorktreePath, TeamWorktrees.Place.Durable(Data) with { ReadsOnly = true, Patience = TimeSpan.FromSeconds(3) }).Listed);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
            Assert.True(reached.IsSet);
        }
        finally { Sic.Core.Terminals.ProcessJob.Decoding = null; goOn.Set(); }
    }

    /// <summary>A process a status started, whose own parent is gone, is not there any more once the settings are let go: here it would act as soon as they were written.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatAStatusStarted_IsGoneBeforeTheSettingsAreLetGo(bool tooLate)
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        var tree = Make(repo);
        var entry = EntryOf(tree);
        var (git, later) = (Path.Combine(_temp, "parent-git.cmd"), Path.Combine(_temp, "later.cmd"));
        var (began, written, acted) = (Path.Combine(_temp, "began"), Path.Combine(_temp, "written"), Path.Combine(_temp, "acted"));
        // Looks once a second, and for half a minute at most.
        File.WriteAllText(later, "@echo off\r\necho x>\"" + began + "\"\r\nfor /l %%i in (1,1,30) do (\r\nif exist \"" + written + "\" (echo x>\"" + acted + "\"\r\nexit)\r\nping -n 2 127.0.0.1 >nul\r\n)\r\n");
        File.WriteAllText(git, "@echo off\r\nif exist \"" + began + "\" goto run\r\necho %* | findstr /c:\" status \" >nul\r\nif errorlevel 1 goto run\r\ncmd /d /c start /b cmd /d /c \"" + later + "\"\r\nping -n 30 127.0.0.1 >nul\r\n:run\r\ngit %*\r\n");
        if (tooLate)
            Assert.Null(TeamWorktrees.StatusOf(tree.WorktreePath, TeamWorktrees.Place.Durable(Data) with { Git = git, ReadsOnly = true, Patience = TimeSpan.FromSeconds(4) }).Listed);
        else
        {
            var probe = Task.Run(() => WorktreeInventory.Probe(entry, Data, _temp, place => place with { Git = git }));
            await Until(() => File.Exists(began));
            Ok(repo, "config", "test.value", "written");
            Assert.Equal((null, new(0, 0, 0), null), await probe is var status ? (status.Problem, status.Changes, status.NotCompared) : default);
        }
        Assert.True(File.Exists(began));
        File.WriteAllText(written, "");
        await Task.Delay(3000);
        Assert.False(File.Exists(acted));
    }

    [Fact]
    public void TheWholeLook_EndsInItsTime_AndTheSettingsAreLetGo()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        var entry = EntryOf(Make(repo));
        var (git, began) = Slow();
        var clock = Stopwatch.StartNew();
        Assert.Equal(new("Git did not answer in time."), WorktreeInventory.Probe(entry, Data, _temp, place => place with { Git = git }, whole: TimeSpan.FromSeconds(3)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
        Assert.True(File.Exists(began));
        File.AppendAllText(Path.Combine(repo, ".git", "config"), "# free\n");
    }

    [Fact]
    public void SettingsThatRunACommand_AreNotRun_AndTheStatusIsUnknown()
    {
        var repo = Repo();
        var tree = Make(repo);
        var marker = Path.Combine(_temp, "ran");
        File.WriteAllText(Path.Combine(repo, ".git", "info", "attributes"), "* filter=x\n");
        Ok(repo, "config", "filter.x.clean", "echo ran > '" + marker.Replace('\\', '/') + "'; cat");
        File.AppendAllText(Path.Combine(tree.WorktreePath, "a.txt"), "more\n");
        // Shown to run on a plain status.
        Git(tree.WorktreePath, "status", "--porcelain");
        Assert.True(File.Exists(marker));
        File.Delete(marker);
        File.AppendAllText(Path.Combine(tree.WorktreePath, "a.txt"), "and more\n");
        var status = Ask(tree);
        Assert.Contains("filter.*.clean", status.Problem);
        Assert.Null(status.Changes);
        Assert.Equal(("Changes unknown", "Commits unknown"), (WorktreeInventory.ChangesWords(status), WorktreeInventory.CommitsWords(EntryOf(tree), status)));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void ChangedAndUntrackedFiles_AreCountedApart_AndNothingIsWritten()
    {
        var repo = Repo();
        var tree = Make(repo);
        var top = tree.WorktreePath;
        Ok(top, "mv", "a.txt", "renamed é.txt");
        File.AppendAllText(Path.Combine(top, "b.txt"), "changed\n");
        File.Delete(Path.Combine(top, "src", "c.txt"));
        Directory.CreateDirectory(Path.Combine(top, "new folder"));
        foreach (var file in new[] { "new folder/one.txt", "new folder/two - three.txt", "run.log" }) File.WriteAllText(Path.Combine(top, file), "x");
        Directory.CreateDirectory(Path.Combine(top, "local"));
        foreach (var file in new[] { "local/a", "local/b" }) File.WriteAllText(Path.Combine(top, file), "x");
        // Its time alone is another now, which a status would note in the index.
        File.SetLastWriteTimeUtc(Path.Combine(top, ".gitignore"), DateTime.UtcNow.AddMinutes(-5));
        var index = Path.Combine(repo, ".git", "worktrees", Path.GetFileName(top), "index");
        var before = File.ReadAllBytes(index);
        var status = Ask(tree);
        Assert.Equal(new(3, 2, 2), status.Changes);
        Assert.Equal("3 tracked files changed · 2 untracked files · 2 ignored entries", WorktreeInventory.ChangesWords(status));
        Assert.Equal(before, File.ReadAllBytes(index));
    }

    [Theory]
    [InlineData("", 0, 0, 0)]
    [InlineData(" M a\0?? b\0!! c/\0", 1, 1, 1)]
    // The path a rename or copy had is no entry, whatever it looks like.
    [InlineData("R  new\0?? old\0C  x\0y\0 R p\0q\0", 3, 0, 0)]
    [InlineData("RM a\nb\0c d\0MM e\0UU f\0", 3, 0, 0)]
    public void PorcelainIsReadByItsFields(string text, int tracked, int untracked, int ignored) => Assert.Equal(new(tracked, untracked, ignored), WorktreeChanges.Parse(text));

    [Theory]
    [InlineData(" M a")]
    [InlineData("R  new\0")]
    [InlineData("nonsense\0")]
    [InlineData("\0")]
    public void WhatIsNoPorcelain_IsNoCount(string text) => Assert.Null(WorktreeChanges.Parse(text));

    [Fact]
    public void Commits_AreCountedFromTheBase_WithABranchThatChangedAHeadOnNoneAndAHistoryThatParted()
    {
        var repo = Repo();
        File.WriteAllText(Path.Combine(repo, "second.txt"), "x");
        Ok(repo, "add", "."); Ok(repo, "commit", "-q", "-m", "second");
        var tree = Make(repo);
        var top = tree.WorktreePath;
        string Words() => WorktreeInventory.CommitsWords(EntryOf(tree), Ask(tree));
        Ok(top, "commit", "-q", "--allow-empty", "-m", "one");
        Assert.Equal("1 new commit", Words());
        Ok(top, "commit", "-q", "--allow-empty", "-m", "two");
        // What the source does meanwhile is not the worktree's.
        Ok(repo, "commit", "-q", "--allow-empty", "-m", "elsewhere");
        Assert.Equal("2 new commits", Words());
        Ok(top, "checkout", "-q", "-b", "other");
        Assert.Equal("2 new commits · branch changed from " + tree.Branch, Words());
        Ok(top, "checkout", "-q", "--detach");
        var detached = Ask(tree);
        Assert.Equal((null, true, 2), (detached.Branch, detached.Detached, detached.Commits));
        Assert.Equal("2 new commits · detached HEAD", Words());
        Ok(top, "checkout", "-q", tree.Branch);
        Ok(top, "reset", "-q", "--hard", tree.BaseCommit + "~1");
        Assert.Equal("No new commits · diverged from its base", Words());
        Ok(top, "commit", "-q", "--allow-empty", "-m", "apart");
        Assert.Equal("1 new commit · diverged from its base", Words());
    }

    [Fact]
    public void FilesInASubmodulesFolder_AreSaidToBeInNoCount()
    {
        var repo = Repo();
        Ok(repo, "update-index", "--add", "--cacheinfo", "160000," + Git(repo, "rev-parse", "HEAD").Out + ",lib");
        Ok(repo, "commit", "-q", "-m", "lib");
        var tree = Make(repo);
        Assert.False(Ask(tree).SubmoduleFiles);
        File.WriteAllText(Path.Combine(tree.WorktreePath, "lib", "work.txt"), "x");
        var status = Ask(tree);
        Assert.True(status.SubmoduleFiles);
        Assert.EndsWith("submodule files not checked", WorktreeInventory.ChangesWords(status));
    }

    [Fact]
    public void AGitThatIsMissingSlowOrStopped_LeavesTheStatusUnknown()
    {
        var tree = Make(Repo());
        var entry = EntryOf(tree);
        var missing = WorktreeInventory.Probe(entry, Data, _temp, place => place with { Git = "no-such-git-" + Guid.NewGuid().ToString("N") });
        Assert.Equal(new("Git could not be started."), missing);
        var slow = WorktreeInventory.Probe(entry, Data, _temp, place => place with { Patience = TimeSpan.Zero });
        Assert.Equal(new("Git did not answer in time."), slow);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => WorktreeInventory.Probe(entry, Data, _temp, stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => WorktreeInventory.List(Data, _temp, stop.Token));
        Assert.Null(Ask(tree).Problem);
        // Gone since it was listed.
        Directory.Move(tree.WorktreePath, tree.WorktreePath + "-moved");
        Assert.Equal("The folder is no longer there.", WorktreeInventory.Probe(entry, Data, _temp).Problem);
    }

    [Fact]
    public void APaneInAFolderOfADurableWorktree_HasItOpen()
    {
        const string top = @"C:\Users\me\AppData\Local\SicTermWorktrees\site-builder-ab12cd";
        var tree = new TeamWorktree("", top, top, "", "");
        SavedPane In(string folder, HostTarget? host = null) => new("p", "shell", "", folder, "", Host: host);
        var ubuntu = HostTarget.Wsl("Ubuntu");
        WslCapabilities? Known(HostTarget host) => host == ubuntu ? new(1000, "/home/me", Drives: "/mnt") : null;
        foreach (var pane in new[] { In(top), In(top + @"\src\deep"), In("/mnt/c/Users/me/AppData/Local/SicTermWorktrees/site-builder-ab12cd/src", ubuntu) })
            Assert.True(TeamWorktrees.IsOpenIn(tree, null, [In(@"C:\else"), pane], Known), pane.WorkingDirectory);
        Assert.False(TeamWorktrees.IsOpenIn(tree, null, [In(top + "2"), In(Path.GetDirectoryName(top)!), In("/mnt/d/x", ubuntu)], Known));
    }
}
