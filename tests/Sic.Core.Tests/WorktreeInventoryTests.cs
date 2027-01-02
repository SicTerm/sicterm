using System.Diagnostics;
using System.Text.Json.Nodes;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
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
    /// <summary>
    /// What a look says. It is asked again only where a busy PC used up the time the settings are held before the comparison began: git's own trace of the look has the gits before its status,
    /// and no status. Whatever a look says whose status began is its answer.
    /// </summary>
    private WorktreeStatus Ask(TeamWorktree tree, Func<TeamWorktrees.Place, TeamWorktrees.Place>? with = null)
    {
        for (var tries = 1; ; tries++)
        {
            var trace = Path.Combine(_temp, "trace-" + Guid.NewGuid().ToString("N"));
            var status = WorktreeInventory.Probe(EntryOf(tree), Data, _temp, place =>
            {
                place = with is null ? place : with(place);
                return place with { Variables = new Dictionary<string, string>(place.Variables ?? new Dictionary<string, string>()) { ["GIT_TRACE2_EVENT"] = trace } };
            }, whole: TimeSpan.FromMinutes(5));
            var gits = File.Exists(trace) ? File.ReadAllText(trace) : "";
            var began = gits.Contains("\"status\"", StringComparison.Ordinal);
            // The trace is to be relied on: no changes are known without a status in it.
            Assert.True(began || status.Changes is null, "The trace has no status: " + gits);
            if (status.NotCompared != HeldTooLong || began || gits.Length == 0 || tries == 10) return status;
        }
    }

    /// <summary>Changes a file and leaves it as long as it was, so that git has to read it to know, and runs its filter for that: one of another length is changed by that alone.</summary>
    private static void Touch(string file, char first = 'X') => File.WriteAllText(file, first + File.ReadAllText(file)[1..]);

    private static string GitDirOf(TeamWorktree tree) => Path.Combine(tree.RepoRoot, ".git", "worktrees", Path.GetFileName(tree.WorktreePath));
    private string FileOf(TeamWorktree tree) => Path.Combine(Records.Folder, tree.RecordId + ".json");

    [Fact]
    public void ANewWorktree_HasItsRecord_AndIsListedByIt()
    {
        var repo = Repo();
        var tree = Make(Path.Combine(repo, "src"));
        var record = Assert.Single(Records.Read().Records);
        Assert.Equal(new(1, tree.RecordId!, "local", tree.WorktreePath, "src", repo, Path.Combine(repo, ".git"), GitDirOf(tree), Git(repo, "rev-parse", "HEAD").Out, tree.Branch, "main", "Builder", Now, "lead", "child", FolderIdentity.IdOf(TeamWorktrees.DurableRoot(Data))), record);
        Assert.Equal(40, record.BaseCommit.Length);
        // Outside the checkout, which stays clean.
        Assert.False(TeamWorktrees.IsUnderRoot(FileOf(tree), tree.WorktreePath));
        var listing = List();
        Assert.Empty(listing.Notes);
        Assert.Equal(new(tree.WorktreePath, WorktreeLocation.Durable, "site", record), Assert.Single(listing.Entries) with { FolderMade = null });
        var status = Ask(tree);
        Assert.Equal(new(null, tree.Branch, false, new(0, 0), 0), status);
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
        Assert.Equal(new(null, legacy.Branch, false, new(0, 1), null), status);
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
        Assert.Equal("Only 1 records of copies were read; a copy shown without its record may have one that was not.", Assert.Single(listing.Notes));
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
        Assert.Equal((null, new(0, 0)), (status.Commits, status.Changes));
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
        Assert.Equal((null, new(0, 0)), (Ask(first).Commits, Ask(first).Changes));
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
            const string refused = "The folder with the records of the copies is on a network or behind a link.";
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
    public void AWorktreeThatIsGone_HasNoRow_AndOneOfAnotherPlaceIsNotLookedAt()
    {
        var repo = Repo();
        var (gone, there) = (Make(repo), Make(repo, "There"));
        var (entry, record) = (EntryOf(gone), Records.Find(gone.RecordId)!);
        Ok(repo, "worktree", "remove", "--", gone.WorktreePath);
        var listing = List();
        Assert.Equal(there.WorktreePath, Assert.Single(listing.Entries).Path);
        Assert.Empty(listing.Notes);
        // Its record and its branch are not the list's to take, nor is the record of one that is there.
        Assert.Equal(new[] { gone.RecordId, there.RecordId }.Order(StringComparer.Ordinal), Records.Read().Records.Select(one => one.Id).Order(StringComparer.Ordinal));
        Assert.Equal(0, Git(repo, "rev-parse", "--verify", "--quiet", "refs/heads/" + gone.Branch).Exit);
        // Asked about by the list of before.
        Assert.Equal(new("The folder is no longer there."), WorktreeInventory.Probe(entry, Data, _temp));

        var outside = Path.Combine(_temp, "site");
        Records.Save(record with { Id = Guid.NewGuid().ToString("N"), Path = outside });
        var other = List().Entries.Single(one => one.Path == outside);
        Assert.Equal(WorktreeLocation.Unverified, other.Location);
        Assert.NotNull(WorktreeInventory.OpenProblem(outside, Data, _temp, forShell: false));

        // The removed one's record goes when SicTerm removed it, and no other's.
        Records.Forget(gone with { RecordId = null });
        Records.Forget(gone with { RecordId = Path.Combine("..", "x") });
        Assert.Equal(3, Records.Read().Records.Count);
        Records.Forget(gone);
        Assert.Null(Records.Find(gone.RecordId));
        Records.Forget(there);
        Assert.NotNull(EntryOf(there).Record);
    }

    // ---- what the window says and does ----

    /// <summary>A stand-in for the window's thread: what goes on after a wait has it as its own again.</summary>
    private sealed class WindowsTurn : SynchronizationContext
    {
        public override void Post(SendOrPostCallback go, object? state) => ThreadPool.QueueUserWorkItem(_ => { SetSynchronizationContext(this); go(state); });
    }

    [Fact]
    public async Task ThePanesAreAskedFor_OnceTheListIsThere_OnTheWindowsThread()
    {
        // In a folder the user chose, where a test hears the list being made.
        var chosen = Directory.CreateDirectory(Path.Combine(_temp, "chosen")).FullName;
        var folders = new WorktreeFolders(_temp, [chosen]);
        var repo = Repo();
        TeamWorktree In(string role) => TeamWorktrees.Create(repo, role, TeamWorktrees.Place.In(chosen, Data) with { Reader = null }, record: made => Records.Keep(made, role, Now));
        var (opens, closes) = (In("Opens"), In("Closes"));
        // One more, by its mark alone: only such a folder is looked in.
        File.Delete(FileOf(In("Marked")));
        SavedPane Pane(TeamWorktree tree) => new("p", "shell", "", tree.WorktreePath, "");
        var (window, panes) = (new WindowsTurn(), new List<SavedPane> { Pane(closes) });
        var (listed, listedOnWindow, askedOnWindow) = (false, false, false);
        WorktreeInventory.LookedIn = _ =>
        {
            (listed, listedOnWindow) = (true, SynchronizationContext.Current == window);
            lock (panes) { panes.Clear(); panes.Add(Pane(opens)); }
        };
        try
        {
            var (listing, open) = await Task.Run(() =>
            {
                SynchronizationContext.SetSynchronizationContext(window);
                return WorktreeInventory.ListAsync(Data, folders, () =>
                {
                    askedOnWindow = SynchronizationContext.Current == window;
                    lock (panes) return ([.. panes], _ => null);
                });
            });
            Assert.Equal(3, listing.Entries.Count);
            Assert.Equal(opens.WorktreePath, Assert.Single(open).Path);
            Assert.Equal((true, false, true), (listed, listedOnWindow, askedOnWindow));
        }
        finally { WorktreeInventory.LookedIn = null; }
    }

    [Fact]
    public async Task WhetherPanesAreOpen_IsNotLookedAtFurther_OnceTheLookIsCancelled()
    {
        var repo = Repo();
        string[] copies = [Make(repo).WorktreePath, Make(repo).WorktreePath, Make(repo).WorktreePath];
        using var stop = new CancellationTokenSource();
        var looked = new List<string>();
        FolderIdentity.Looked = path => { if (!copies.Contains(path)) return; looked.Add(path); stop.Cancel(); };
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorktreeInventory.ListAsync(Data, _temp, () => { looked.Clear(); return ([new("p", "shell", "", _temp, "")], _ => null); }, stop.Token));
            Assert.Single(looked);
            // Nor are the panes asked for, when it was cancelled before.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorktreeInventory.ListAsync(Data, _temp, () => throw new InvalidOperationException(), stop.Token));
        }
        finally { FolderIdentity.Looked = null; }
    }

    [Fact]
    public void TheBranchIsSaidToBeTheCurrentOne_OnlyWhereGitNamedIt()
    {
        var tree = Make(Repo());
        var (entry, name) = (EntryOf(tree), Path.GetFileName(tree.WorktreePath));
        var unrecorded = entry with { Record = null };
        string Words(WorktreeStatus? status) => WorktreeInventory.BranchWords(entry, status);
        // While git is asked.
        Assert.Equal(("Made with branch " + tree.Branch, "Folder " + name), (Words(null), WorktreeInventory.BranchWords(unrecorded, null)));
        Assert.Equal(tree.Branch, Words(Ask(tree)));
        Ok(tree.WorktreePath, "checkout", "-q", "-b", "other");
        Assert.Equal("other", Words(Ask(tree)));
        Ok(tree.WorktreePath, "checkout", "-q", "--detach");
        Assert.Equal("On no branch · made with " + tree.Branch, Words(Ask(tree)));
        Assert.Equal("On no branch · folder " + name, WorktreeInventory.BranchWords(unrecorded, Ask(tree)));
        // Git gave no answer, or none about the branch.
        foreach (var status in new[] { Ask(tree, place => place with { Git = "no-such-git-" + Guid.NewGuid().ToString("N") }), new() })
        {
            Assert.Equal("Branch unknown · made with " + tree.Branch, Words(status));
            Assert.Equal("Branch unknown · folder " + name, WorktreeInventory.BranchWords(unrecorded, status));
        }
        // It is not asked about one that is not verified.
        Assert.Equal("Branch unknown · made with " + tree.Branch, WorktreeInventory.BranchWords(entry with { Location = WorktreeLocation.Unverified }, null));
    }

    [Fact]
    public void OnlyCopiesSeenToBeThere_AreCounted_AndTheOthersAreSaidApart()
    {
        var repo = Repo();
        string Words() => WorktreeInventory.CountWords(List().Entries);
        Assert.Equal("No copies on this PC.", Words());
        var first = Make(repo);
        Assert.Equal("1 copy on this PC.", Words());
        var (second, linked) = (Make(repo, "Second"), Make(repo, "Linked"));
        Assert.Equal("3 copies on this PC.", Words());

        // A record of a folder that is nobody's to look at, whether it is there or not.
        var record = Records.Find(first.RecordId)!;
        var outside = Path.Combine(_temp, "outside");
        Records.Save(record with { Id = Guid.NewGuid().ToString("N"), Path = outside });
        Assert.Equal("3 copies on this PC. 1 more was not looked for.", Words());
        // And a link where a copy was.
        var moved = Path.Combine(_temp, "moved");
        Directory.Move(linked.WorktreePath, moved);
        TeamWorktreesTests.Link(linked.WorktreePath, moved);
        try
        {
            Assert.Equal("2 copies on this PC. 2 more were not looked for.", Words());
            // Each keeps its row and its reason.
            var unseen = List().Entries.Where(entry => entry.NotLookedFor).ToDictionary(entry => entry.Path, entry => entry.Note);
            Assert.Equal(("The record names a folder outside SicTerm's worktrees folders.", "The folder is a link, or a folder on the way to it is."), (unseen[outside], unseen[linked.WorktreePath]));
            foreach (var tree in new[] { first, second }) Ok(repo, "worktree", "remove", "--", tree.WorktreePath);
            Assert.Equal("No copies were found on this PC. 2 were not looked for.", Words());
        }
        finally { Directory.Delete(linked.WorktreePath); }
        Assert.Equal("No copies were found on this PC. 1 was not looked for.", Words());
    }

    [Fact]
    public void RecordsBehindALinkedRoot_AreNotCounted()
    {
        var tree = Make(Repo());
        var (root, moved) = (TeamWorktrees.DurableRoot(Data), Path.Combine(_temp, "moved"));
        Directory.Move(root, moved);
        TeamWorktreesTests.Link(root, moved);
        try
        {
            var entry = Assert.Single(List().Entries);
            Assert.Equal((tree.WorktreePath, true), (entry.Path, entry.NotLookedFor));
            Assert.Equal("No copies were found on this PC. 1 was not looked for.", WorktreeInventory.CountWords([entry]));
        }
        finally { Directory.Delete(root); }
    }

    [Fact]
    public async Task OnlyTheLatestClickCounts_AndNoneOnceATerminalWasChosenOrTheListIsClosed()
    {
        var looks = new Dictionary<string, TaskCompletionSource<string?>>();
        CopyClicks Clicks() => new((path, _) => (looks[path] = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task);
        foreach (var forShell in new[] { true, false })
        {
            // The first is looked at longest: whether it is done before the second one's answer or after, it does not count.
            var clicks = Clicks();
            var (first, second) = (clicks.ClickAsync("a", forShell: true), clicks.ClickAsync("b", forShell));
            looks["b"].SetResult(null);
            Assert.Equal((true, null), await second);
            looks["a"].SetResult(null);
            Assert.Equal((false, null), await first);
            clicks = Clicks();
            (first, second) = (clicks.ClickAsync("a", forShell: true), clicks.ClickAsync("b", forShell));
            looks["a"].SetResult("why");
            Assert.Equal((false, null), await first);
            looks["b"].SetResult(null);
            Assert.Equal((true, null), await second);
            // A terminal closes the list; File Explorer does not.
            looks.Clear();
            var next = clicks.ClickAsync("c", forShell: false);
            Assert.Equal(!forShell, looks.ContainsKey("c"));
            if (looks.TryGetValue("c", out var look)) look.SetResult(null);
            Assert.Equal((!forShell, null), await next);
        }

        // A folder that may not be opened leaves the list as it is.
        var refused = Clicks();
        var click = refused.ClickAsync("a", forShell: true);
        looks["a"].SetResult("why");
        Assert.Equal((true, "why"), await click);
        // Closed while a folder is looked at.
        click = refused.ClickAsync("a", forShell: true);
        refused.End();
        looks["a"].SetResult(null);
        Assert.Equal((false, null), await click);
    }

    [Fact]
    public void ACopyOnABranchWithoutACommitYet_HasItsBranchAndFiles_AndUnknownCommits()
    {
        var tree = Make(Repo());
        Ok(tree.WorktreePath, "checkout", "-q", "--orphan", "fresh");
        var (entry, status) = (EntryOf(tree), Ask(tree));
        Assert.Equal(new(null, "fresh", false, new(4, 0)), status);
        Assert.Equal(("fresh", "4 tracked files changed · 0 untracked files", "Commits unknown · branch changed from " + tree.Branch),
            (WorktreeInventory.BranchWords(entry, status), WorktreeInventory.ChangesWords(status), WorktreeInventory.CommitsWords(entry, status)));
    }

    [Fact]
    public void ACopyWhoseBaseCommitIsMissing_HasItsBranchAndFiles_AndUnknownCommits()
    {
        var repo = Repo();
        Ok(repo, "commit", "-q", "--allow-empty", "-m", "second");
        var tree = Make(repo);
        foreach (var checkout in new[] { repo, tree.WorktreePath }) Ok(checkout, "reset", "-q", "--hard", "HEAD~1");
        // As git clears away a commit no branch has any more.
        var commit = Path.Combine(repo, ".git", "objects", tree.BaseCommit[..2], tree.BaseCommit[2..]);
        File.SetAttributes(commit, FileAttributes.Normal);
        File.Delete(commit);
        Assert.NotEqual(0, Git(repo, "cat-file", "-e", tree.BaseCommit).Exit);
        var (entry, status) = (EntryOf(tree), Ask(tree));
        Assert.Equal(tree.BaseCommit, entry.Record?.BaseCommit);
        Assert.Equal(new(null, tree.Branch, false, new(0, 0)), status);
        Assert.Equal((tree.Branch, "No changes", "Commits unknown"), (WorktreeInventory.BranchWords(entry, status), WorktreeInventory.ChangesWords(status), WorktreeInventory.CommitsWords(entry, status)));
    }

    /// <summary>Each git started is most of what a look takes, so a list of many copies is as quick as there are few of them.</summary>
    [Fact]
    public void ALook_AsksGitNoMoreThanIsShown()
    {
        var tree = Make(Repo());
        var (trace, none) = (Path.Combine(_temp, "trace"), Path.Combine(_temp, "no-settings"));
        File.WriteAllText(none, "");
        var status = WorktreeInventory.Probe(EntryOf(tree), Data, _temp, place => place with { Variables = new Dictionary<string, string> { ["GIT_TRACE2_EVENT"] = trace, ["GIT_CONFIG_GLOBAL"] = none, ["GIT_CONFIG_NOSYSTEM"] = "1" } }, whole: TimeSpan.FromMinutes(5));
        Assert.Null(status.Problem);
        var asked = File.ReadLines(trace).Select(line => JsonNode.Parse(line)!).Where(line => (string?)line["event"] == "start").Select(line => string.Join(' ', line["argv"]!.AsArray().Select(word => (string?)word))).ToList();
        string[] wanted = [" rev-parse ", " ls-files -v ", " config --local ", " config -z --name-only ", " status ", " config -z --name-only ", " rev-list "];
        // The settings or the files may have been asked about again on a busy PC.
        Assert.Equal(wanted.Distinct(), wanted.Distinct().Where(words => asked.Any(line => line.Contains(words, StringComparison.Ordinal))));
        Assert.All(asked, line => Assert.Contains(wanted, words => line.Contains(words, StringComparison.Ordinal)));
        Assert.Single(asked, line => line.Contains(" rev-parse ", StringComparison.Ordinal));
        Assert.DoesNotContain(asked, line => line.Contains("--ignored", StringComparison.Ordinal));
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
            Assert.Equal("The folder with the records of the copies is on a network or behind a link.", listing.Notes[1]);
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
        Touch(Path.Combine(tree.WorktreePath, "a.txt"));
        // Shown to run on a status that leaves it on.
        var place = Mine(TeamWorktrees.Place.Durable(Data)) with { ReadsOnly = true };
        TeamWorktrees.StatusOf(tree.WorktreePath, place);
        Assert.True(File.Exists(marker));
        File.Delete(marker);

        Touch(Path.Combine(tree.WorktreePath, "b.txt"));
        Ok(tree.WorktreePath, "-c", "filter.mine.clean=", "commit", "-q", "--allow-empty", "-m", "one");
        var status = Ask(tree, Mine);
        Assert.Equal((null, null, "Not compared: files have the git filter mine, which is not run here.", 1), (status.Problem, status.Changes, status.NotCompared, status.Commits));
        Assert.Equal(("Changes unknown", "1 new commit"), (WorktreeInventory.ChangesWords(status), WorktreeInventory.CommitsWords(EntryOf(tree), status)));
        Assert.False(File.Exists(marker));

        // With no file that has it, the comparison is as good as any.
        File.WriteAllText(Path.Combine(tree.WorktreePath, ".gitattributes"), "*.none filter=mine\n");
        status = Ask(tree, Mine);
        Assert.Equal((new(3, 0), null), (status.Changes, status.NotCompared));
        Assert.False(File.Exists(marker));

        // A name git could not be told to leave out.
        File.WriteAllText(included, "[filter \"a=b\"]\n\tclean = cat\n");
        Assert.Equal((null, "Not compared: git's settings have a filter that cannot be switched off."), (Ask(tree, Mine) is var other ? other.Changes : null, other.NotCompared));
    }

    /// <summary>A git that takes half a minute over its first status, and says when it began.</summary>
    private (string Git, string Began) Slow()
    {
        var (git, began) = (Path.Combine(_temp, "slow-git.cmd"), Path.Combine(_temp, "began"));
        File.WriteAllText(git, "@echo off\r\nif exist \"" + began + "\" goto run\r\n" + Unless(" status ", "goto run") + "echo x>\"" + began + "\"\r\nping -n 30 127.0.0.1 >nul\r\n:run\r\ngit %*\r\n");
        return (git, began);
    }

    /// <summary>
    /// In a script that stands for git: does <paramref name="command"/> unless it was asked <paramref name="words"/>. By cmd itself, as each program more that is started takes of the time the
    /// settings are held. What is asked for is expanded late for the comparison alone: a git that is run after it is given every exclamation mark there is in a path.
    /// </summary>
    private static string Unless(string words, string command) => "set \"asked=%*\"\r\nsetlocal enabledelayedexpansion\r\nif \"!asked:" + words + "=!\"==\"!asked!\" (endlocal & " + command + ")\r\nendlocal\r\n";

    /// <summary>In a script that stands for git: waits for a file. It looks many times at first, since the test makes the file soon and the settings may be held meanwhile, and then once a second.</summary>
    /// <param name="label">Of this wait alone in the script.</param>
    private static string WaitFor(string file, string label) => ":" + label + "\r\nfor /l %%i in (1,1,2000) do if exist \"" + file + "\" goto " + label + "over\r\nping -n 2 127.0.0.1 >nul\r\ngoto " + label + "\r\n:" + label + "over\r\n";

    /// <summary>What a look says that did not get to its end while it may hold the settings (<see cref="WorktreeInventory.MostHeld"/>), and one that did not in its whole time.</summary>
    private const string HeldTooLong = "Git did not compare the files in time.", TooLong = "Git did not answer in time.";

    /// <summary>A look by <paramref name="git"/> on a thread of its own, as the suite may keep the shared ones busy for seconds. Of its times only the one the settings are held for is the app's.</summary>
    /// <param name="goOn">The files its git may be waiting for, which are made when the test is done with the look.</param>
    private RunningLook Looking(WorktreeEntry entry, string git, Func<TeamWorktrees.Place, TeamWorktrees.Place>? with = null, TimeSpan? whole = null, params string[] goOn) => new(
        stop => WorktreeInventory.Probe(entry, Data, _temp, place => (with is null ? place : with(place)) with { Git = git, Patience = TimeSpan.FromMinutes(2) }, stop, whole ?? TimeSpan.FromMinutes(5)), goOn);

    /// <summary>A look that does not outlast its scene, however that ends: it is stopped, with every git of it, and waited for, so that nothing of it runs or has a file open after the test.</summary>
    private sealed class RunningLook : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly string[] _goOn;

        public RunningLook(Func<CancellationToken, WorktreeStatus> look, string[] goOn)
        {
            _goOn = goOn;
            var stop = _stop.Token;
            Said = Task.Factory.StartNew(() => look(stop), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public Task<WorktreeStatus> Said { get; }

        public async ValueTask DisposeAsync()
        {
            try { foreach (var file in _goOn) File.WriteAllText(file, ""); }
            finally
            {
                await _stop.CancelAsync();
                // Not for what it says: the scene has that, or failed before it came.
                await Task.WhenAny(Said);
                _stop.Dispose();
            }
        }
    }

    /// <summary>
    /// What the look of a scene says. A busy PC may take longer than the settings are held to start the few gits of that time: where the look ended by that before what the test is about had begun
    /// (<see cref="Reached"/>), and only there, the scene is set again. From then on the first answer is the one that counts, whatever it is.
    /// </summary>
    /// <param name="scene">Sets all it needs anew; null when what it is about never began.</param>
    private static async Task<WorktreeStatus> InTime(Func<Task<WorktreeStatus?>> scene)
    {
        for (var tries = 0; tries < 10; tries++) if (await scene() is { } status) return status;
        Assert.Fail("No look got there in the time the settings are held.");
        return null!;
    }

    /// <summary>
    /// Waits, on the test's own thread, until the look has left the file <paramref name="said"/>. False when the time the settings are held was over before that, however near it was; any other
    /// end of the look fails the test.
    /// </summary>
    /// <param name="brief">The scene gave the look a whole time so short that this may be over before it began as well.</param>
    private static async Task<bool> Reached(string said, Task<WorktreeStatus> look, bool brief = false)
    {
        Until(() => File.Exists(said) || look.IsCompleted);
        // Nothing of a look that has ended is left to make it later.
        if (File.Exists(said)) return true;
        var status = await look;
        Assert.True(status.NotCompared == HeldTooLong || brief && status == new WorktreeStatus(TooLong), status.ToString());
        return false;
    }

    /// <summary>Waits for the file <paramref name="said"/> of a look that does not hold the settings meanwhile, and so has all the time it needs: one that ends without it fails the test.</summary>
    private static async Task Says(string said, Task<WorktreeStatus> look)
    {
        Until(() => File.Exists(said) || look.IsCompleted);
        if (!File.Exists(said)) Assert.Fail("The look ended first: " + await look);
    }

    private static void Until(Func<bool> so)
    {
        for (var since = Stopwatch.StartNew(); !so() && since.Elapsed < TimeSpan.FromMinutes(2);) Thread.Sleep(5);
        Assert.True(so());
    }

    /// <summary>Whether the repository's settings are not held any more, by which nobody could write them.</summary>
    private static bool LetGo(string repo)
    {
        try { using (new FileStream(Path.Combine(repo, ".git", "config"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) return true; }
        catch (IOException) { return false; }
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
        var status = await InTime(async () =>
        {
            File.Delete(began);
            await using var look = Looking(entry, git);
            var probe = look.Said;
            if (!await Reached(began, probe)) return null;
            // Held now, by a status that would go on for long.
            Assert.False(LetGo(repo));
            Ok(repo, "config", "test.value", "written");
            Assert.Equal("written", Git(repo, "config", "test.value").Out);
            return await probe;
        });
        Assert.Equal((null, new(0, 1), null), (status.Problem, status.Changes, status.NotCompared));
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
        File.WriteAllText(later, "[filter \"mine\"]\n\tclean = \"echo ran > '" + marker.Replace('\\', '/') + "'; cat\"\n");
        var (git, began) = Slow();
        if (asItEnds) File.WriteAllText(git, "@echo off\r\n" + Unless(" status ", "goto run") + "echo x>\"" + began + "\"\r\ngit %*\r\nif errorlevel 1 exit /b %errorlevel%\r\ncopy /y \"" + later + "\" \"" + settings + "\" >nul\r\nexit /b 0\r\n:run\r\ngit %*\r\n");
        TeamWorktrees.Place Mine(TeamWorktrees.Place place) => place with { Git = git, Variables = new Dictionary<string, string> { ["GIT_CONFIG_GLOBAL"] = settings } };
        var status = await InTime(async () =>
        {
            File.Delete(began);
            File.WriteAllText(settings, "");
            await using var look = Looking(entry, git, Mine);
            var probe = look.Said;
            if (!await Reached(began, probe)) return null;
            if (!asItEnds)
            {
                File.Copy(later, settings, overwrite: true);
                Ok(repo, "config", "test.value", "written");
            }
            return await probe;
        });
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
        Assert.Equal((null, new(0, 0)), (Ask(tree).NotCompared, Ask(tree).Changes));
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
        var status = await InTime(async () =>
        {
            File.Delete(began);
            File.WriteAllText(lockFile, "");
            File.SetLastWriteTimeUtc(lockFile, DateTime.UtcNow.AddMinutes(-5));
            await using var look = Looking(entry, git);
            var probe = look.Said;
            if (!await Reached(began, probe)) return null;
            File.Delete(lockFile);
            Ok(repo, "config", "test.value", "written");
            return await probe;
        });
        Assert.Equal((null, new(0, 0), null), (status.Problem, status.Changes, status.NotCompared));
    }

    /// <summary>A git that starts as another puts new settings in place may not open them: it is asked again, and the worktree is not said to be another's.</summary>
    [Theory]
    [InlineData("--git-common-dir")]
    [InlineData("rev-list")]
    public async Task SettingsThatCannotBeOpenedForAMoment_AreAskedForAgain(string during)
    {
        if (!OperatingSystem.IsWindows()) return;
        var repo = Repo();
        var tree = Make(repo);
        var entry = EntryOf(tree);
        var (git, begin, begun, ended, opened, compared) = Waiting(during);
        var status = await InTime(async () =>
        {
            foreach (var said in new[] { begin, begun, ended, opened, compared }) File.Delete(said);
            await using var look = Looking(entry, git, goOn: [begin, opened]);
            var probe = look.Said;
            if (!await Reached(begun, probe)) return null;
            // Asked for after the files are compared, whether or not that was done in time. Where it was not, this git is still waiting, and nothing of what the test is about has been done.
            if (during == "rev-list" && !File.Exists(compared))
            {
                foreach (var goOn in new[] { opened, begin }) File.WriteAllText(goOn, "");
                Assert.Equal(HeldTooLong, (await probe).NotCompared);
                return null;
            }
            using (new FileStream(Path.Combine(repo, ".git", "config"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                File.WriteAllText(begin, "");
                await Says(ended, probe);
            }
            File.WriteAllText(opened, "");
            var answer = await probe;
            if (answer.NotCompared != HeldTooLong) return answer;
            // It was asked again as it should be, and only the comparison, which is not what this is about, took too long.
            Assert.Equal((null, tree.Branch), (answer.Problem, answer.Branch));
            return null;
        });
        Assert.Equal((null, tree.Branch, new(0, 0), null, 0), (status.Problem, status.Branch, status.Changes, status.NotCompared, status.Commits));
    }

    /// <summary>The user's own settings, which git opens also for the repository's alone, cannot be opened for a moment as those are read: they are asked for again, and the files are compared.</summary>
    [Fact]
    public async Task TheUsersSettingsShut_WhileTheRepositorysAreRead_AreAskedForAgain()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tree = Make(Repo());
        var entry = EntryOf(tree);
        File.WriteAllText(Path.Combine(tree.WorktreePath, "new.txt"), "x");
        var settings = Path.Combine(_temp, ".gitconfig");
        File.WriteAllText(settings, "");
        var (git, begin, begun, ended, opened, _) = Waiting(" --local ");
        var status = await InTime(async () =>
        {
            foreach (var said in new[] { begin, begun, ended, opened }) File.Delete(said);
            await using var look = Looking(entry, git, place => place with { Variables = new Dictionary<string, string> { ["GIT_CONFIG_GLOBAL"] = settings } }, goOn: [begin, opened]);
            var probe = look.Said;
            if (!await Reached(begun, probe)) return null;
            using (new FileStream(settings, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                File.WriteAllText(begin, "");
                if (!await Reached(ended, probe)) return null;
            }
            File.WriteAllText(opened, "");
            var answer = await probe;
            return answer.NotCompared == HeldTooLong ? null : answer;
        });
        Assert.Equal((null, new(0, 1), null), (status.Problem, status.Changes, status.NotCompared));
    }

    /// <summary>
    /// Settings that another program has open are asked for a few times, and then said to be unread. Those that will not open the next time either are asked for once: git says the same of a
    /// folder in their place and of a file the user may not read. So is what fails with nothing said of a file.
    /// </summary>
    [Theory]
    [InlineData("held", 5)]
    [InlineData("folder", 1)]
    [InlineData("denied", 1)]
    [InlineData("unsaid", 1)]
    [InlineData("other", 1)]
    public async Task SettingsThatCannotBeRead_AreAskedForAgain_OnlyWhereAnotherProgramHasThem(string why, int times)
    {
        if (!OperatingSystem.IsWindows()) return;
        var entry = EntryOf(Make(Repo()));
        var (git, asked, settings) = (Path.Combine(_temp, "shut-git.cmd"), Path.Combine(_temp, "asked"), Path.Combine(_temp, ".gitconfig"));
        // Git itself says why, but where it is to say something it does not. It has these settings for this question alone: without any it would not take the folder for a worktree.
        var fails = why switch { "unsaid" => "fatal: unknown error occurred while reading the configuration files", "other" => "fatal: something else", _ => null };
        File.WriteAllText(git, "@echo off\r\n" + Unless(" --local ", "goto run") + "echo x>>\"" + asked + "\"\r\nset \"GIT_CONFIG_GLOBAL=" + settings + "\"\r\n" + (fails is null ? "" : "echo " + fails + " 1>&2\r\nexit /b 128\r\n") + ":run\r\ngit %*\r\n");
        if (why == "folder") Directory.CreateDirectory(settings); else File.WriteAllText(settings, "");
        var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!, System.Security.AccessControl.FileSystemRights.ReadData, System.Security.AccessControl.AccessControlType.Deny);
        void Access(Action<System.Security.AccessControl.FileSecurity> change) { var info = new FileInfo(settings); var access = info.GetAccessControl(); change(access); info.SetAccessControl(access); }
        if (why == "denied") Access(access => access.AddAccessRule(deny));
        try
        {
            using var held = why == "held" ? new FileStream(settings, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            var status = await InTime(async () =>
            {
                File.Delete(asked);
                await using var look = Looking(entry, git);
                var answer = await look.Said;
                return answer.NotCompared == HeldTooLong ? null : answer;
            });
            Assert.Equal(("The repository's git settings could not be read.", null, null), (status.Problem, status.Changes, status.NotCompared));
            Assert.Equal(times, File.ReadAllLines(asked).Length);
        }
        finally { if (why == "denied") Access(access => access.RemoveAccessRule(deny)); }
    }

    /// <summary>Filters that could be read before the files were compared, and cannot be after that for a reason that lasts, are asked for no more: nothing is compared again for them.</summary>
    [Theory]
    [InlineData("other")]
    [InlineData("folder")]
    public async Task FiltersThatCannotBeReadAfterwards_AreNotAskedForAgain(string why)
    {
        if (!OperatingSystem.IsWindows()) return;
        var entry = EntryOf(Make(Repo()));
        var (git, asked, once) = (Path.Combine(_temp, "filters-git.cmd"), Path.Combine(_temp, "asked"), Path.Combine(_temp, "once"));
        var fails = why == "folder" ? "warning: unable to access '" + Directory.CreateDirectory(Path.Combine(_temp, "settings-folder")).FullName.Replace('\\', '/') + "': Permission denied" : "fatal: something else";
        File.WriteAllText(git, "@echo off\r\n" + Unless("--get-regexp", "goto run") + "echo x>>\"" + asked + "\"\r\nif not exist \"" + once + "\" (echo x>\"" + once + "\"& goto run)\r\necho " + fails + " 1>&2\r\nexit /b 128\r\n:run\r\ngit %*\r\n");
        var status = await InTime(async () =>
        {
            File.Delete(asked); File.Delete(once);
            await using var look = Looking(entry, git);
            var answer = await look.Said;
            return answer.NotCompared == HeldTooLong ? null : answer;
        });
        Assert.Equal((null, null, "Not compared: the filters in git's settings could not be read."), (status.Problem, status.Changes, status.NotCompared));
        Assert.Equal(2, File.ReadAllLines(asked).Length);
    }

    /// <summary>What git says is told apart by the files it names: one that opens again or is gone was being replaced, and one lasting reason among them is enough.</summary>
    [Fact]
    public void AFileOfSettings_IsHeldForAMoment_ByWhatItIs()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (file, folder) = (Path.Combine(_temp, "settings"), Directory.CreateDirectory(Path.Combine(_temp, "settings-folder")).FullName);
        File.WriteAllText(file, "0123456789");
        static string Said(params string[] files) => string.Join("\n", files.Select(file => "warning: unable to access '" + file.Replace('\\', '/') + "': Permission denied"));
        Assert.True(TeamWorktrees.HeldForAMoment(Said(file), _temp));
        Assert.True(TeamWorktrees.HeldForAMoment(Said("settings"), _temp));
        Assert.True(TeamWorktrees.HeldForAMoment(Said(Path.Combine(_temp, "gone")), _temp));
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.True(TeamWorktrees.HeldForAMoment(Said(file), _temp));
        Assert.False(TeamWorktrees.HeldForAMoment(Said(folder), _temp));
        Assert.False(TeamWorktrees.HeldForAMoment(Said(file, folder), _temp));
        Assert.False(TeamWorktrees.HeldForAMoment(Said(Path.Combine(_temp, "no-folder", "file")), _temp));
        Assert.False(TeamWorktrees.HeldForAMoment("fatal: unknown error occurred while reading the configuration files", _temp));
    }

    /// <summary>
    /// A git that waits, the first time it is asked <paramref name="during"/>, until it is told to begin; and says when it was asked and when it ended. One that is asked the same again waits
    /// until the settings are said to be open again: it is asked a few times only, soon after each other, which may be over before the test has its turn to open them. So does one that is asked
    /// for settings, with which a comparison begins anew. No other waits: what a look asks after a comparison that took too long would wait for a test that waits for the look. A status that
    /// came to its end without waiting for the test to begin says so too.
    /// </summary>
    private (string Git, string Begin, string Begun, string Ended, string Opened, string Compared) Waiting(string during)
    {
        var (git, begin, begun, ended, opened, compared) = (Path.Combine(_temp, "waiting-git.cmd"), Path.Combine(_temp, "begin"), Path.Combine(_temp, "begun"), Path.Combine(_temp, "ended"), Path.Combine(_temp, "opened"), Path.Combine(_temp, "compared"));
        File.WriteAllText(git, "@echo off\r\nif exist \"" + begun + "\" goto next\r\n"
            + Unless(during, "goto run") + "echo x>\"" + begun + "\"\r\n" + WaitFor(begin, "begin") + "git %*\r\nset code=%errorlevel%\r\necho x>\"" + ended + "\"\r\nexit /b %code%\r\n"
            + ":next\r\n" + Unless(during, "goto other") + "goto again\r\n:other\r\n" + Unless(" config ", "goto run") + ":again\r\n" + WaitFor(opened, "open")
            + ":run\r\ngit %*\r\nset code=%errorlevel%\r\n" + Unless(" status ", "exit /b %code%") + "echo x>\"" + compared + "\"\r\nexit /b %code%\r\n");
        return (git, begin, begun, ended, opened, compared);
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
        var (git, begin, begun, ended, opened, _) = Waiting(during);
        TeamWorktrees.Place Mine(TeamWorktrees.Place place) => place with { Git = git, Variables = new Dictionary<string, string> { ["GIT_CONFIG_GLOBAL"] = settings } };
        var status = await InTime(async () =>
        {
            foreach (var said in new[] { begin, begun, ended, opened }) File.Delete(said);
            File.WriteAllText(settings, "");
            await using var look = Looking(entry, git, Mine, goOn: [begin, opened]);
            var probe = look.Said;
            if (!await Reached(begun, probe)) return null;
            using (var shut = new FileStream(settings, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                File.WriteAllText(begin, "");
                // The settings of the repository are held all the while, and that may be over any time.
                if (!await Reached(ended, probe)) return null;
                shut.Write(System.Text.Encoding.UTF8.GetBytes("[filter \"mine\"]\n\tclean = \"echo ran > '" + marker.Replace('\\', '/') + "'; cat\"\n"));
            }
            File.WriteAllText(opened, "");
            var answer = await probe;
            // Not in any look, also of one that took too long to say why.
            Assert.False(File.Exists(marker));
            return answer.NotCompared == HeldTooLong ? null : answer;
        });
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
        var (holds, enough, over, open) = Holding();
        File.WriteAllText(git, "@echo off\r\n" + Unless(" status ", "goto run") + "echo x>>\"" + asked + "\"\r\ngit %*\r\n" + holds + "echo x>\"" + ended + "\"\r\nexit /b 0\r\n:run\r\ngit %*\r\n");
        WorktreeStatus status;
        try
        {
            status = await InTime(async () =>
            {
                foreach (var said in new[] { asked, ended }) File.Delete(said);
                await using var look = Looking(entry, git);
                var probe = look.Said;
                if (!await Reached(ended, probe)) return null;
                // The command itself is gone a moment after it says so.
                Until(() => LetGo(repo));
                Ok(repo, "config", "test.value", "written");
                // Written while the output was still open, and not because that had come to its end.
                Assert.False(probe.IsCompleted || File.Exists(over));
                File.WriteAllText(enough, "");
                return await probe;
            });
        }
        finally { Release(enough, open); }
        Assert.Equal((null, new(0, 1), null), (status.Problem, status.Changes, status.NotCompared));
        Assert.Single(File.ReadAllLines(asked));
    }

    /// <summary>
    /// What a script that stands for git runs to have another process keep the end of its errors open. What started that one is gone, so that it is not stopped with the git. It goes on until
    /// the file <c>Enough</c> is there, and for a minute or so at most, and leaves <c>Over</c> before it ends by itself. As long as it runs it has <c>Open</c> open.
    /// </summary>
    private (string Lines, string Enough, string Over, string Open) Holding()
    {
        var (holds, enough, over, open) = (Path.Combine(_temp, "holds.cmd"), Path.Combine(_temp, "enough"), Path.Combine(_temp, "over"), Path.Combine(_temp, "open"));
        File.WriteAllText(holds, "@echo off\r\nfor /l %%i in (1,1,60) do (\r\nif exist \"" + enough + "\" goto over\r\nping -n 2 127.0.0.1 >nul\r\n)\r\n:over\r\necho x>\"" + over + "\"\r\n");
        return ("cmd /d /c start /b cmd /d /c \"" + holds + "\" >\"" + open + "\"\r\n", enough, over, open);
    }

    /// <summary>Tells the process of <see cref="Holding"/> to end, and waits until it has: nobody has its file open any more.</summary>
    private static void Release(string enough, string open)
    {
        File.WriteAllText(enough, "");
        Until(() =>
        {
            try { using (new FileStream(open, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) return true; }
            catch (IOException) { return false; }
        });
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
        var (holds, enough, _, open) = Holding();
        File.WriteAllText(git, "@echo off\r\n" + Unless(" status ", "goto run") + "git %*\r\n" + holds + "echo x>\"" + ended + "\"\r\nexit /b 0\r\n:run\r\ngit %*\r\n");
        var whole = TimeSpan.FromSeconds(20);
        try
        {
            var status = await InTime(async () =>
            {
                File.Delete(ended);
                var clock = Stopwatch.StartNew();
                await using var look = Looking(entry, git, whole: whole);
                var probe = look.Said;
                var reached = await Reached(ended, probe, brief: true);
                if (reached)
                {
                    Until(() => LetGo(repo));
                    Ok(repo, "config", "test.value", "written");
                    Assert.False(probe.IsCompleted);
                }
                // Of every look, also of one that did not get there.
                var answer = await probe;
                Assert.True(clock.Elapsed < whole + TimeSpan.FromSeconds(6), clock.Elapsed.ToString());
                return reached ? answer : null;
            });
            Assert.Equal(new(TooLong), status);
            // By its own patience, and where what has the output open cannot be ended either.
            foreach (var readsOnly in new[] { true, false })
            {
                var clock = Stopwatch.StartNew();
                Assert.Null(TeamWorktrees.StatusOf(tree.WorktreePath, TeamWorktrees.Place.Durable(Data) with { Git = git, ReadsOnly = readsOnly, Patience = TimeSpan.FromSeconds(4) }).Listed);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
            }
        }
        // The last one is in no job: it would go on after the test.
        finally { Release(enough, open); }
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
            // Once only: that a git's answer is held up is what this is about, from the first one on.
            var status = WorktreeInventory.Probe(entry, Data, _temp, place => place, whole: TimeSpan.FromMinutes(5));
            Assert.Equal((null, tree.Branch, new(0, 1), null, 0), (status.Problem, status.Branch, status.Changes, status.NotCompared, status.Commits));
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
            Assert.Null(TeamWorktrees.StatusOf(tree.WorktreePath, TeamWorktrees.Place.Durable(Data) with { ReadsOnly = true, Patience = TimeSpan.FromSeconds(5) }).Listed);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), clock.Elapsed.ToString());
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
        File.WriteAllText(git, "@echo off\r\nif exist \"" + began + "\" goto run\r\n" + Unless(" status ", "goto run") + "cmd /d /c start /b cmd /d /c \"" + later + "\"\r\nping -n 30 127.0.0.1 >nul\r\n:run\r\ngit %*\r\n");
        if (tooLate)
            Assert.Null(TeamWorktrees.StatusOf(tree.WorktreePath, TeamWorktrees.Place.Durable(Data) with { Git = git, ReadsOnly = true, Patience = TimeSpan.FromSeconds(8) }).Listed);
        else
        {
            var status = await InTime(async () =>
            {
                await using var look = Looking(entry, git);
                var probe = look.Said;
                if (!await Reached(began, probe)) return null;
                Ok(repo, "config", "test.value", "written");
                return await probe;
            });
            Assert.Equal((null, new(0, 0), null), (status.Problem, status.Changes, status.NotCompared));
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
        // Less than the settings are held for, so that this is the time that ends every look. A busy PC may need more of it to get to the status: only then is there another look.
        var whole = TimeSpan.FromSeconds(4);
        for (var tries = 0; tries < 10 && !File.Exists(began); tries++)
        {
            var clock = Stopwatch.StartNew();
            var status = WorktreeInventory.Probe(entry, Data, _temp, place => place with { Git = git }, whole: whole);
            Assert.True(clock.Elapsed < whole + TimeSpan.FromSeconds(7), clock.Elapsed.ToString());
            Assert.Equal(new(TooLong), status);
        }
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
        Touch(Path.Combine(tree.WorktreePath, "a.txt"));
        // Shown to run on a plain status.
        Git(tree.WorktreePath, "status", "--porcelain");
        Assert.True(File.Exists(marker));
        File.Delete(marker);
        Touch(Path.Combine(tree.WorktreePath, "a.txt"), 'Y');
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
        // The ignored ones are in no count.
        Assert.Equal(new(3, 2), status.Changes);
        Assert.Equal("3 tracked files changed · 2 untracked files", WorktreeInventory.ChangesWords(status));
        Assert.Equal(before, File.ReadAllBytes(index));
    }

    [Theory]
    [InlineData("", 0, 0)]
    [InlineData(" M a\0?? b\0", 1, 1)]
    // The path a rename or copy had is no entry, whatever it looks like.
    [InlineData("R  new\0?? old\0C  x\0y\0 R p\0q\0", 3, 0)]
    [InlineData("RM a\nb\0c d\0MM e\0UU f\0", 3, 0)]
    public void PorcelainIsReadByItsFields(string text, int tracked, int untracked) => Assert.Equal(new(tracked, untracked), WorktreeChanges.Parse(text));

    [Theory]
    [InlineData(" M a")]
    [InlineData("R  new\0")]
    [InlineData("nonsense\0")]
    [InlineData("!! c/\0")]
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
