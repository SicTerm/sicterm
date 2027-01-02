using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Settings → SicTeams → Folder for agents' copies: what is taken for one, where worktrees go then, and that nothing else in it is ever removed.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class CopiesFolderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly string _temp;

    public CopiesFolderTests()
    {
        var made = Directory.CreateTempSubdirectory("sic-cf-").FullName;
        // Without short names, as the folder a picker gives.
        _temp = FolderIdentity.Followed(made) ?? made;
    }

    public void Dispose()
    {
        WindowsFolders.Drives = null;
        FolderIdentity.KeepsRules = null;
        FolderIdentity.LastingIds = null;
        WorktreeInventory.LookedIn = null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_temp, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private string Data => Path.Combine(_temp, "data");
    private WorktreeRecords Records => new(Data);
    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_temp, name)).FullName;

    private static (int Exit, string Out) Run(string program, string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var word in arguments) start.ArgumentList.Add(word);
        foreach (var name in TeamWorktrees.RepositoryVariables) start.Environment.Remove(name);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        error.GetAwaiter().GetResult();
        return (process.ExitCode, text.Trim());
    }

    private static string Git(string folder, params string[] arguments)
    {
        var (exit, text) = Run("git", folder, ["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", .. arguments]);
        Assert.Equal(0, exit);
        return text;
    }

    private string Repo(string name = "site")
    {
        var repo = Folder(name);
        Git(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        Git(repo, "add", ".");
        Git(repo, "commit", "-q", "-m", "first");
        return repo;
    }

    private static void Junction(string link, string target) => Assert.Equal(0, Run("cmd.exe", Path.GetTempPath(), "/c", "mklink", "/J", link, target).Exit);

    private WorktreeFolders All(AppPreferences preferences) => CopiesFolder.All(preferences, _temp);

    private TeamWorktree Make(string repo, AppPreferences preferences, string role = "Builder", Func<string?>? reader = null)
    {
        var place = CopiesFolder.PlaceOf(preferences, Data);
        return TeamWorktrees.Create(repo, role, place.IsChosen ? place with { Reader = reader } : place, record: made => Records.Keep(made, role, Now, "lead", "child"));
    }

    private static AppPreferences Chosen(string folder) => new() { WorktreeFolder = folder };

    private static string[] Everything(string folder) => [.. Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];

    // ---- the words ----

    [Fact]
    public void TheSettingSaysNothingOfGit_ButItsInfoDoesOnce_AndTheSearchKnowsTheWords()
    {
        foreach (var word in new[] { "git", "worktree", "branch", "repositor" })
            Assert.DoesNotContain(word, CopiesFolder.Heading + CopiesFolder.Caption + CopiesFolder.View, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, CopiesFolder.Details.Split("worktree").Length);
        var entry = new SettingsEntry(SettingsTabs.Teams, CopiesFolder.Heading, CopiesFolder.Caption, CopiesFolder.Keywords);
        foreach (var word in new[] { "worktree", "worktrees", "git", "branch", "copies", "folder" }) Assert.Equal([entry], SettingsSearch.Match([entry], word));
    }

    // ---- the settings ----

    [Fact]
    public void EveryFolderEverChosenIsRemembered_AndResetTakesNoneAway()
    {
        var (first, second) = (Path.Combine(_temp, "first"), Path.Combine(_temp, "second"));
        var preferences = new AppPreferences();
        Assert.False(CopiesFolder.PlaceOf(preferences, Data).IsChosen);
        Assert.DoesNotContain("Worktree", JsonSerializer.Serialize(preferences));

        CopiesFolder.Use(preferences, first + Path.DirectorySeparatorChar, Data);
        Assert.Equal((first, true), (CopiesFolder.PlaceOf(preferences, Data).Root, CopiesFolder.PlaceOf(preferences, Data).IsChosen));
        CopiesFolder.Use(preferences, second, Data);
        CopiesFolder.Use(preferences, first.ToUpperInvariant(), Data);
        CopiesFolder.Use(preferences, null, Data);
        preferences = JsonSerializer.Deserialize<AppPreferences>(JsonSerializer.Serialize(preferences))!;
        Assert.Null(preferences.WorktreeFolder);
        Assert.Equal(TeamWorktrees.DurableRoot(Data), CopiesFolder.PlaceOf(preferences, Data).Root);
        Assert.Equal([first, second], All(preferences).Chosen);

        // The default one, picked by hand, is no choice of another.
        CopiesFolder.Use(preferences, TeamWorktrees.DurableRoot(Data), Data);
        Assert.Null(preferences.WorktreeFolder);
        Assert.Equal([first, second], All(preferences).Chosen);
    }

    [Fact]
    public void AFolderWrittenByHand_IsRemembered_AndWhatIsNoneIsLeftOut()
    {
        var (third, fourth) = (Path.Combine(_temp, "third"), Path.Combine(_temp, "fourth"));
        var preferences = Chosen(third);
        Assert.True(CopiesFolder.KeepUsed(preferences));
        Assert.False(CopiesFolder.KeepUsed(preferences));
        preferences.WorktreeFolder = fourth;
        Assert.Equal([fourth, third], All(preferences).Chosen);
        CopiesFolder.Use(preferences, null, Data);
        Assert.Equal([third, fourth], All(preferences).Chosen);

        preferences = JsonSerializer.Deserialize<AppPreferences>("""{"WorktreeFolder":" ","WorktreeFoldersUsed":[null,"","copies","C:\\","C:copies","\\\\server\\share\\copies","\\\\?\\C:\\copies","C:\\copies\u0000","C:\\Copies\\"]}""")!;
        Assert.Equal([@"C:\Copies"], All(preferences).Chosen);
        Assert.False(CopiesFolder.PlaceOf(preferences, Data).IsChosen);
    }

    [Fact]
    public async Task TheLastChoiceCounts_WhicheverFolderIsLookedAtLongest()
    {
        using var first = new ManualResetEventSlim();
        var choice = new CopiesFolderChoice(folder => { if (folder == "first") first.Wait(TimeSpan.FromSeconds(30)); return (folder, folder == "bad" ? "why" : null); });
        // The default, chosen while a folder is still looked at.
        var slow = choice.PickAsync("first");
        choice.Reset();
        first.Set();
        Assert.Null(await slow);
        // Another folder, which is done first.
        first.Reset();
        slow = choice.PickAsync("first");
        Assert.Equal(("bad", "why"), await choice.PickAsync("bad"));
        first.Set();
        Assert.Null(await slow);
        Assert.Equal(("first", null), await choice.PickAsync("first"));
    }

    // ---- what is refused ----

    [Fact]
    public void AnyPlainFolderIsTaken_WithFilesInItToo_AndNothingIsLeftThere()
    {
        var folder = Folder("mine");
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
        // A project beside the copies is nothing against it.
        Repo("mine\\site");
        var before = Everything(folder);
        Assert.Equal((folder, null), CopiesFolder.Look(folder + Path.DirectorySeparatorChar, Data));
        Assert.Equal(before, Everything(folder));
        Assert.Equal((TeamWorktrees.DurableRoot(Data), null), CopiesFolder.Look(TeamWorktrees.DurableRoot(Data), Data));
    }

    [Fact]
    public void AFolderThatCannotHoldWorktrees_IsRefusedForWhatItIs()
    {
        void Refused(string why, string folder)
        {
            Assert.Equal(why, CopiesFolder.Look(folder, Data).Problem);
            Assert.Equal(why, CopiesFolder.Problem(folder, Data));
        }
        Refused(CopiesFolder.NotFull, "copies");
        Refused(CopiesFolder.NotFull, @"\\?\" + Folder("plain"));
        Refused(CopiesFolder.WholeDrive, Path.GetPathRoot(_temp)!);
        Refused(CopiesFolder.Gone, Path.Combine(_temp, "gone"));
        Refused(CopiesFolder.Network, @"\\server\share\copies");

        var link = Path.Combine(_temp, "link");
        Junction(link, Folder("target"));
        Folder("target\\below");
        Refused(CopiesFolder.Link, link);
        Refused(CopiesFolder.Link, Path.Combine(link, "below"));

        var repo = Repo();
        Refused(CopiesFolder.InProject, repo);
        Refused(CopiesFolder.InProject, Folder("site\\docs\\copies"));
        Refused(CopiesFolder.InProject, Path.Combine(repo, ".git", "objects"));
        Git(Folder("bare"), "init", "-q", "--bare");
        Refused(CopiesFolder.InProject, Folder("bare\\copies"));
        var tree = Make(repo, new());
        Refused(CopiesFolder.Own, tree.WorktreePath);

        Refused(CopiesFolder.Own, Data);
        Refused(CopiesFolder.Own, Folder("data\\copies"));
        Refused(CopiesFolder.Own, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));

        var room = TeamWorktrees.MostRoot - _temp.Length - 1;
        Assert.Equal((Folder(new('a', room)), null), CopiesFolder.Look(Folder(new('a', room)), Data));
        Refused(CopiesFolder.TooLong(TeamWorktrees.MostRoot + 1), Folder(new('b', room + 1)));
    }

    [Fact]
    public void ADriveThatIsNotThisPcsOwnIsRefused()
    {
        var folder = Folder("drive");
        foreach (var (kind, why) in new[] { (DriveType.Network, CopiesFolder.Network), (DriveType.Removable, CopiesFolder.Removable), (DriveType.CDRom, CopiesFolder.NotFixed), (DriveType.Ram, CopiesFolder.NotFixed), (DriveType.NoRootDirectory, CopiesFolder.Gone) })
        {
            WindowsFolders.Drives = _ => kind;
            Assert.Equal(why, CopiesFolder.Problem(folder, Data));
            Assert.Equal(why, CopiesFolder.Look(folder, Data).Problem);
        }
    }

    [Fact]
    public void AFolderSicTermCannotWriteToIsRefused()
    {
        var folder = new DirectoryInfo(Folder("shut"));
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.CreateDirectories, AccessControlType.Deny);
        void Access(Action<DirectorySecurity> change) { var access = folder.GetAccessControl(); change(access); folder.SetAccessControl(access); }
        Access(access => access.AddAccessRule(deny));
        try { Assert.Equal(CopiesFolder.NotWritable, CopiesFolder.Look(folder.FullName, Data).Problem); }
        finally { Access(access => access.RemoveAccessRule(deny)); }
        Assert.Null(CopiesFolder.Look(folder.FullName, Data).Problem);
    }

    [Fact]
    public void TheShortestNameOfAWorktreeFitsInTheLongestFolder()
    {
        var shortest = TeamWorktrees.Leaf(new('r', 30), new('x', 30), TeamIds.NewNonce(), "some words", 0);
        Assert.Equal(TeamWorktrees.MostWorktreePath, TeamWorktrees.MostRoot + 1 + shortest.Length);
    }

    // ---- where worktrees go ----

    [Fact]
    public void OnlyNewOnesGoToTheFolderChosen_AndThoseBeforeAreListedOpenedAndRemovedAsTheyWere()
    {
        var (repo, preferences) = (Repo(), new AppPreferences());
        var trees = new List<TeamWorktree> { Make(repo, preferences) };
        foreach (var name in new[] { "one", "two" })
        {
            CopiesFolder.Use(preferences, Folder(name), Data);
            trees.Add(Make(repo, preferences));
            trees.Add(Make(repo, preferences, "Reviewer"));
        }
        CopiesFolder.Use(preferences, null, Data);
        trees.Add(Make(repo, preferences));
        string[] roots = [TeamWorktrees.DurableRoot(Data), Path.Combine(_temp, "one"), Path.Combine(_temp, "one"), Path.Combine(_temp, "two"), Path.Combine(_temp, "two"), TeamWorktrees.DurableRoot(Data)];
        Assert.Equal(roots, trees.Select(tree => Path.GetDirectoryName(tree.WorktreePath)!));

        var folders = All(preferences);
        var listing = WorktreeInventory.List(Data, folders);
        Assert.Empty(listing.Notes);
        Assert.Equal(trees.Select(tree => tree.WorktreePath).Order(StringComparer.Ordinal), listing.Entries.Select(entry => entry.Path).Order(StringComparer.Ordinal));
        foreach (var tree in trees)
        {
            var entry = listing.Entries.Single(one => one.Path == tree.WorktreePath);
            Assert.Equal((WorktreeLocation.Durable, tree.RecordId), (entry.Location, entry.Record?.Id));
            Assert.Null(WorktreeInventory.OpenProblem(tree.WorktreePath, Data, folders, forShell: true));
            Assert.Equal(new(true, "Removed clean worktree and branch."), TeamWorktrees.TryRemoveIfClean(tree, folders, Data));
            Assert.False(Directory.Exists(tree.WorktreePath));
        }
        // The folders themselves stay.
        Assert.All(roots, root => Assert.True(Directory.Exists(root)));
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("link")]
    [InlineData("relative")]
    public void AFolderThatCannotBeUsedAtAStart_MakesNoWorktreeAnywhere(string how)
    {
        var repo = Repo();
        var folder = Path.Combine(_temp, "chosen");
        if (how == "link") Junction(folder, Folder("target"));
        var preferences = Chosen(how == "relative" ? "chosen" : folder);
        var refusal = Assert.Throws<TeamRefusal>(() => Make(repo, preferences));
        Assert.Equal(TeamRefusal.Unavailable, refusal.Reason);
        Assert.True(CopiesFolder.IsRefusal(refusal));
        Assert.Contains(how switch { "gone" => CopiesFolder.Gone, "link" => CopiesFolder.Link, _ => CopiesFolder.NotFull }, refusal.Message);
        Assert.Contains(preferences.WorktreeFolder!, refusal.Message);
        // Neither there, nor in the default folder, nor in git.
        Assert.Equal(how == "link", Directory.Exists(folder));
        if (how == "link") Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_temp, "target")));
        Assert.False(Directory.Exists(TeamWorktrees.DurableRoot(Data)));
        Assert.Single(Git(repo, "worktree", "list").Split('\n'));
        Assert.Equal("main", Git(repo, "branch", "--format=%(refname:short)"));
    }

    [Fact]
    public void AFolderThatIsGoneIsSaidInTheList_AndItsWorktreesKeepTheirRecords()
    {
        var folder = Folder("drive");
        var preferences = Chosen(folder);
        var tree = Make(Repo(), preferences);
        Directory.Move(folder, folder + "-away");
        var listing = WorktreeInventory.List(Data, All(preferences));
        Assert.Equal(["The folder is not there: " + folder], listing.Notes);
        Assert.Empty(listing.Entries);
        Assert.NotNull(Records.Find(tree.RecordId));
        Directory.Move(folder + "-away", folder);
        Assert.Equal(WorktreeLocation.Durable, WorktreeInventory.List(Data, All(preferences)).Entries.Single().Location);
    }

    private const string Away = "the folder it was made in is not there, or could not be read.", AtItsPath = "something is at its path, or it could not be looked for.";

    private void IsKeptWithItsRecord(TeamWorktree tree, WorktreeFolders folders, string why)
    {
        Assert.Equal(new(false, "Kept worktree: " + why), TeamWorktrees.TryRemoveIfClean(tree, folders, Data));
        Assert.False(Records.Forget(tree));
        Assert.DoesNotContain(WorktreeInventory.List(Data, folders).Entries, one => one.Path == tree.WorktreePath);
        Assert.NotNull(Records.Find(tree.RecordId));
    }

    [Fact]
    public void AWorktreeWhoseFolderIsAway_IsNotGone_AndIsKnownAgainOnceItIsBack()
    {
        var folder = Folder("drive");
        var preferences = Chosen(folder);
        var folders = All(preferences);
        var tree = Make(Repo(), preferences);
        Directory.Move(folder, folder + "-away");
        IsKeptWithItsRecord(tree, folders, Away);
        // A file there is no folder that could be read.
        File.WriteAllText(folder, "x");
        IsKeptWithItsRecord(tree, folders, Away);
        File.Delete(folder);
        Directory.Move(folder + "-away", folder);
        Assert.Equal(tree.RecordId, WorktreeInventory.List(Data, folders).Entries.Single().Record?.Id);
        Assert.Equal(new(true, "Removed clean worktree and branch."), TeamWorktrees.TryRemoveIfClean(tree, folders, Data));
        Assert.True(Records.Forget(tree));
    }

    [Fact]
    public void AWorktreeOnADriveThatIsAway_IsNotGone()
    {
        var letter = Enumerable.Range('D', 'Z' - 'D' + 1).Select(code => (char)code).First(letter => !Directory.GetLogicalDrives().Contains(letter + @":\", StringComparer.OrdinalIgnoreCase));
        var (root, path) = (letter + @":\copies", letter + @":\copies\site-builder-ab12cd");
        var repo = Path.Combine(_temp, "site");
        var record = new WorktreeRecord(1, Guid.NewGuid().ToString("N"), HostTarget.Local.ToString(), path, "", repo, Path.Combine(repo, ".git"), Path.Combine(repo, ".git", "worktrees", "x"), new('a', 40), "sicterm/x-ab12cd", "main", "Builder", Now);
        Records.Save(record);
        IsKeptWithItsRecord(new(repo, path, path, record.Branch, record.BaseCommit) { RecordId = record.Id }, All(Chosen(root)), Away);
    }

    [Fact]
    public void AWorktreeInAFolderThatCannotBeRead_IsNotGone()
    {
        var folder = Folder("shut");
        var preferences = Chosen(folder);
        var tree = Make(Repo(), preferences);
        Directory.Move(tree.WorktreePath, Path.Combine(_temp, "moved"));
        var shut = new DirectoryInfo(folder);
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        void Access(Action<DirectorySecurity> change) { var access = shut.GetAccessControl(); change(access); shut.SetAccessControl(access); }
        Access(access => access.AddAccessRule(deny));
        try
        {
            Assert.Equal(new(false, "Kept worktree: " + Away), TeamWorktrees.TryRemoveIfClean(tree, All(preferences), Data));
            Assert.False(Records.Forget(tree));
        }
        finally { Access(access => access.RemoveAccessRule(deny)); }
        Assert.NotNull(Records.Find(tree.RecordId));
    }

    [Fact]
    public void AWorktreeIsGone_WhereItsFolderIsThereWithoutIt_AndNotWhereAFileIsInItsPlace()
    {
        var preferences = Chosen(Folder("mine"));
        var folders = All(preferences);
        var tree = Make(Repo(), preferences);
        Directory.Move(tree.WorktreePath, Path.Combine(_temp, "moved"));
        File.WriteAllText(tree.WorktreePath, "x");
        IsKeptWithItsRecord(tree, folders, AtItsPath);
        File.Delete(tree.WorktreePath);
        Assert.Equal(new(true, "Worktree directory was already gone."), TeamWorktrees.TryRemoveIfClean(tree, folders, Data));
        Assert.True(Records.Forget(tree));
        Assert.Null(Records.Find(tree.RecordId));
    }

    [Fact]
    public void AFolderThatGoesAwayDuringTheChecks_LeavesItsWorktreeKept_AndOneOfAnotherHostCountsAsGoneAsBefore()
    {
        var folder = Folder("drive");
        var preferences = Chosen(folder);
        var tree = Make(Repo(), preferences);
        foreach (var elsewhere in new[] { false, true })
        {
            var asked = 0;
            // Once the repository is known, by the third git, and before the turn for it is had.
            var place = CopiesFolder.PlaceOf(preferences, Data) with { OnAnotherHost = elsewhere, Ended = () => { if (++asked == 3) Directory.Move(folder, folder + "-away"); } };
            var result = TeamWorktrees.TryRemoveIfClean(tree, place);
            Assert.Equal(3, asked);
            Assert.Equal(elsewhere ? new(true, "Worktree directory was already gone.") : new(false, "Kept worktree: " + Away), result);
            Directory.Move(folder + "-away", folder);
        }
        Assert.NotNull(Records.Find(tree.RecordId));
    }

    private const string Another = "another folder is in the place of the one it was made in.";

    [Fact]
    public void AnotherFolderInThePlaceOfTheFirst_LeavesTheWorktreeKept_UntilTheFirstIsBack()
    {
        var folder = Folder("drive");
        var preferences = Chosen(folder);
        var folders = All(preferences);
        var tree = Make(Repo(), preferences);
        // As another drive with the letter of the first, and an empty folder of the same name.
        Directory.Move(folder, folder + "-away");
        Folder("drive");
        Assert.Equal(new(false, "Kept worktree: " + Another), TeamWorktrees.TryRemoveIfClean(tree, folders, Data));
        Assert.Empty(WorktreeInventory.List(Data, folders).Entries);
        Assert.NotNull(Records.Find(tree.RecordId));
        Directory.Delete(folder);
        Directory.Move(folder + "-away", folder);
        Assert.Equal(tree.RecordId, WorktreeInventory.List(Data, folders).Entries.Single().Record?.Id);
        Assert.Equal(new(true, "Removed clean worktree and branch."), TeamWorktrees.TryRemoveIfClean(tree, folders, Data));
        Assert.True(Records.Forget(tree));
    }

    [Theory]
    [InlineData("an older record")]
    [InlineData("no lasting ids when it was made")]
    [InlineData("no lasting ids now")]
    public void WhereTheFolderCannotBeToldFromAnother_ItsPathCountsAlone(string why)
    {
        var folder = Folder("drive");
        var preferences = Chosen(folder);
        if (why == "no lasting ids when it was made") FolderIdentity.LastingIds = () => false;
        var tree = Make(Repo(), preferences);
        FolderIdentity.LastingIds = why == "no lasting ids now" ? () => false : null;
        var file = Path.Combine(Records.Folder, tree.RecordId + ".json");
        var saved = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.Equal(why == "no lasting ids when it was made", saved[nameof(WorktreeRecord.MadeIn)] is null);
        if (why == "an older record")
        {
            Assert.True(saved.Remove(nameof(WorktreeRecord.MadeIn)));
            // What a version does not know is no hindrance to it.
            saved["OfALaterVersion"] = "x";
            File.WriteAllText(file, saved.ToJsonString());
        }
        Assert.NotNull(Records.Find(tree.RecordId));
        Directory.Move(folder, folder + "-away");
        Folder("drive");
        Assert.Equal(new(true, "Worktree directory was already gone."), TeamWorktrees.TryRemoveIfClean(tree, All(preferences), Data));
        Assert.True(Records.Forget(tree));
    }

    // ---- a start that fails halfway ----

    /// <summary>A git whose <c>worktree add</c> fails, once it has made the worktree or before.</summary>
    private string FailingGit(bool makes)
    {
        var git = Path.Combine(_temp, "failing-git.cmd");
        File.WriteAllText(git, "@echo off\r\nset \"asked=%*\"\r\nsetlocal enabledelayedexpansion\r\nif \"!asked: worktree add =!\"==\"!asked!\" (endlocal & goto run)\r\nendlocal\r\n" + (makes ? "git %* >nul 2>nul\r\n" : "") + "echo no luck 1>&2\r\nexit /b 1\r\n:run\r\ngit %*\r\n");
        return git;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AWorktreeGitDidNotFinish_IsSaidWhereItIs_AndListedToBeLookedAt(bool makes, bool chosen)
    {
        var preferences = chosen ? Chosen(Folder("mine")) : new();
        var (repo, place) = (Repo(), CopiesFolder.PlaceOf(preferences, Data) with { Git = FailingGit(makes), Reader = null });
        var refusal = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Builder", place, record: made => Records.Keep(made, "Builder", Now)));
        var left = Directory.GetDirectories(place.Root);
        Assert.Equal(makes ? "SicTerm could not create a git worktree, and something is left at " + Assert.Single(left) + ": no luck" : "SicTerm could not create a git worktree: no luck", refusal.Message);
        var entries = WorktreeInventory.List(Data, All(preferences)).Entries;
        Assert.Equal(left, entries.Select(entry => entry.Path));
        if (makes) IsToBeLookedAtOnly(entries.Single(), chosen, All(preferences));
    }

    private void IsToBeLookedAtOnly(WorktreeEntry entry, bool chosen, WorktreeFolders folders)
    {
        Assert.Equal((chosen ? WorktreeLocation.Unverified : WorktreeLocation.Durable, "site", null), (entry.Location, entry.Repository, entry.Record));
        Assert.Equal(chosen ? "SicTerm has no record of making it." : null, entry.Note);
        Assert.True(Directory.Exists(entry.Path));
    }

    [Fact]
    public void AWorktreeThatCouldNotBeMarked_IsListedToBeLookedAt()
    {
        var preferences = Chosen(Folder("mine"));
        var place = CopiesFolder.PlaceOf(preferences, Data) with { Reader = null };
        string? path = null;
        Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(Repo(), "Builder", place, record: made =>
        {
            path = made.Worktree.WorktreePath;
            // Something is where the mark is to be.
            Directory.CreateDirectory(Path.Combine(made.GitDir!, WorktreeRecords.MarkName));
            return Records.Keep(made, "Builder", Now);
        }));
        var entry = Assert.Single(WorktreeInventory.List(Data, All(preferences)).Entries);
        Assert.Equal(path, entry.Path);
        IsToBeLookedAtOnly(entry, chosen: true, All(preferences));
    }

    [Fact]
    public void AnotherWorktreeAtThePathOfTheOneJustMade_IsNotMarked()
    {
        var (repo, preferences) = (Repo(), Chosen(Folder("mine")));
        var place = CopiesFolder.PlaceOf(preferences, Data) with { Reader = null };
        var kept = new List<string>();
        MadeWorktree? first = null;
        var refusal = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Builder", place, kept: (_, why) => kept.Add(why), record: made =>
        {
            first = made;
            Git(repo, "worktree", "remove", made.Worktree.WorktreePath);
            Git(repo, "worktree", "add", "-q", "-b", "feature", made.Worktree.WorktreePath);
            return Records.Keep(made, "Builder", Now);
        }));
        var path = first!.Worktree.WorktreePath;
        Assert.Equal("The record of the new worktree could not be saved, so no sub-agent started. The worktree is at " + path + ".", refusal.Message);
        Assert.Equal(["Kept worktree: its record could not be saved."], kept);
        // Git keeps the other one's files in a folder of the same name.
        Assert.Equal("feature", TeamWorktrees.BranchIn(first.GitDir!));
        Assert.False(Path.Exists(Path.Combine(first.GitDir!, WorktreeRecords.MarkName)));
        Assert.Empty(Records.Read().Records);
        Assert.Empty(WorktreeInventory.List(Data, All(preferences)).Entries);
    }

    [Fact]
    public void ARepositoryWithItsBranchesInTables_HasWorktreesAsBefore()
    {
        var repo = Folder("tables");
        // Not every git knows them.
        if (Run("git", repo, "init", "-q", "--ref-format=reftable").Exit != 0) return;
        Git(repo, "commit", "-q", "--allow-empty", "-m", "first");
        var preferences = Chosen(Folder("mine"));
        var tree = Make(repo, preferences);
        var entry = Assert.Single(WorktreeInventory.List(Data, All(preferences)).Entries);
        Assert.Equal(tree.RecordId, entry.Record?.Id);
        // Git's own file does not name the branch there.
        Assert.Equal((tree.Branch, 0), (WorktreeInventory.Probe(entry, Data, All(preferences)).Branch, WorktreeInventory.Probe(entry, Data, All(preferences)).Commits));
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, All(preferences), Data).Removed);
    }

    // ---- nothing else is ever removed ----

    [Fact]
    public void WhatIsTheUsersOwnInTheFolder_IsNeverRemoved_NorListedUnlessItsBranchIsNamedAsSicTermsAre_WhateverTheSettingsSay()
    {
        var mine = Folder("mine");
        File.WriteAllText(Path.Combine(mine, "notes.txt"), "mine");
        File.WriteAllText(Path.Combine(Folder("mine\\pictures"), "one.png"), "mine");
        var project = Repo("mine\\project");
        // A worktree of the user's own, and one with a branch named as SicTerm names them.
        Git(project, "worktree", "add", "-q", "-b", "feature", Path.Combine(mine, "feature"));
        Git(project, "worktree", "add", "-q", "-b", "sicterm/mine-ab12cd", Path.Combine(mine, "project-mine-ab12cd"));
        Git(project, "worktree", "add", "-q", "--detach", Path.Combine(mine, "detached"));
        // A clone on such a branch is no worktree.
        Git(mine, "clone", "-q", "-b", "sicterm/mine-ab12cd", project, Path.Combine(mine, "clone"));
        var before = Everything(mine);

        // As if written into the settings by hand.
        var preferences = Chosen(mine);
        preferences.WorktreeFoldersUsed = [_temp, mine];
        var folders = All(preferences);
        var named = Assert.Single(WorktreeInventory.List(Data, folders).Entries);
        Assert.Equal((Path.Combine(mine, "project-mine-ab12cd"), WorktreeLocation.Unverified, null), (named.Path, named.Location, named.Record));
        Assert.Equal("SicTerm has no record of making it.", named.Note);

        var head = Git(project, "rev-parse", "HEAD");
        foreach (var (name, branch) in new[] { ("notes.txt", "sicterm/x-ab12cd"), ("pictures", "sicterm/x-ab12cd"), ("project", "main"), ("project", "sicterm/x-ab12cd"), ("feature", "feature"), ("project-mine-ab12cd", "sicterm/mine-ab12cd") })
        {
            var path = Path.Combine(mine, name);
            var gitDir = Path.Combine(project, ".git", "worktrees", name);
            // With no record, and with one written by hand that fits in all it says.
            var record = new WorktreeRecord(1, Guid.NewGuid().ToString("N"), HostTarget.Local.ToString(), path, "", project, Path.Combine(project, ".git"), gitDir, head, branch.StartsWith("sicterm/", StringComparison.Ordinal) ? branch : "sicterm/x-ab12cd", "main", "Builder", Now);
            Records.Save(record);
            foreach (var id in new[] { null, record.Id })
            {
                // A file is no folder that could be removed, and not nothing either.
                Assert.False(TeamWorktrees.TryRemoveIfClean(new(project, path, path, record.Branch, head) { RecordId = id }, folders, Data).Removed);
            }
            Assert.Equal(Directory.Exists(path), WorktreeInventory.List(Data, folders).Entries.Any(one => one.Path == path));
            Assert.NotNull(Records.Find(record.Id));
        }
        Assert.Equal(before, Everything(mine));
        Assert.Equal(4, Git(project, "worktree", "list").Split('\n').Length);
    }

    [Fact]
    public void RemovingAWorktreeLeavesAllElseInTheFolder_AndOneWithoutItsMarkOrRecordStays()
    {
        var mine = Folder("mine");
        File.WriteAllText(Path.Combine(mine, "notes.txt"), "mine");
        File.WriteAllText(Path.Combine(Folder("mine\\site-builder"), "draft.txt"), "mine");
        var before = Everything(mine);
        var (repo, preferences) = (Repo(), Chosen(mine));
        var folders = All(preferences);
        var (gone, unmarked, unrecorded, deeper) = (Make(repo, preferences), Make(repo, preferences), Make(repo, preferences), Make(repo, preferences));

        Assert.True(TeamWorktrees.TryRemoveIfClean(gone, folders, Data).Removed);
        File.Delete(Path.Combine(repo, ".git", "worktrees", Path.GetFileName(unmarked.WorktreePath), WorktreeRecords.MarkName));
        Assert.Equal("Kept worktree: it is not the one SicTerm made there, or its mark is gone.", TeamWorktrees.TryRemoveIfClean(unmarked, folders, Data).Reason);
        File.Delete(Path.Combine(Records.Folder, unrecorded.RecordId + ".json"));
        Assert.Equal("Kept worktree: SicTerm's record of it is gone, or does not match it.", TeamWorktrees.TryRemoveIfClean(unrecorded, folders, Data).Reason);
        // Listed still, by its mark alone.
        Assert.Null(WorktreeInventory.List(Data, folders).Entries.Single(one => one.Path == unrecorded.WorktreePath).Record);

        // By a folder above the one it is right in, or none at all, it is nobody's here.
        foreach (var other in new WorktreeFolders[] { new(_temp, [_temp]), _temp }) Assert.False(TeamWorktrees.TryRemoveIfClean(deeper, other, Data).Removed);
        Assert.True(TeamWorktrees.TryRemoveIfClean(deeper, folders, Data).Removed);
        Assert.Equal(before, Everything(mine).Where(path => !path.StartsWith(unmarked.WorktreePath, StringComparison.Ordinal) && !path.StartsWith(unrecorded.WorktreePath, StringComparison.Ordinal)));
    }

    [Fact]
    public void TheUsersFoldersDoNotCrowdTheListOut()
    {
        var mine = Folder("mine");
        for (var index = 0; index <= WorktreeInventory.MostListed; index++) Directory.CreateDirectory(Path.Combine(mine, "a" + index));
        var preferences = Chosen(mine);
        var tree = Make(Repo(), preferences);
        var listing = WorktreeInventory.List(Data, All(preferences));
        Assert.Equal(tree.WorktreePath, Assert.Single(listing.Entries).Path);
        Assert.Empty(listing.Notes);
    }

    [Fact]
    public void ALinkInTheFolder_IsNotGoneThrough_AndOneWhereARecordedWorktreeWasIsNotVerified()
    {
        var mine = Folder("mine");
        var preferences = Chosen(mine);
        var repo = Repo();
        var (tree, replaced) = (Make(repo, preferences), Make(repo, preferences));
        var (plain, elsewhere, link) = (Folder("mine\\plain"), Path.Combine(_temp, "elsewhere"), Path.Combine(mine, "link"));
        Directory.Move(replaced.WorktreePath, elsewhere);
        Junction(replaced.WorktreePath, elsewhere);
        Junction(link, elsewhere);
        // One of no record, by its mark alone.
        File.Delete(Path.Combine(Records.Folder, tree.RecordId + ".json"));
        var lookedIn = new List<string>();
        WorktreeInventory.LookedIn = lookedIn.Add;
        var listing = WorktreeInventory.List(Data, All(preferences));
        Assert.Equal([plain, tree.WorktreePath], lookedIn.Order(StringComparer.Ordinal));
        Assert.Empty(listing.Notes);
        Assert.Equal(new[] { tree.WorktreePath, replaced.WorktreePath }.Order(StringComparer.Ordinal), listing.Entries.Select(entry => entry.Path).Order(StringComparer.Ordinal));
        var entry = listing.Entries.Single(one => one.Path == replaced.WorktreePath);
        Assert.Equal((WorktreeLocation.Unverified, "The folder is a link, or a folder on the way to it is."), (entry.Location, entry.Note));
    }

    [Fact]
    public void ACopyRemovedWhileTheListIsMade_HasNoRow_AndKeepsItsRecord()
    {
        var mine = Folder("mine");
        var preferences = Chosen(mine);
        var repo = Repo();
        var (there, recorded, marked) = (Make(repo, preferences), Make(repo, preferences), Make(repo, preferences));
        // One of no record, by its mark alone.
        File.Delete(Path.Combine(Records.Folder, marked.RecordId + ".json"));
        // The last folder of all: the copies are found by then, and none is verified yet.
        var last = Folder("mine\\zz-last");
        var removed = false;
        WorktreeInventory.LookedIn = path =>
        {
            if (path != last) return;
            foreach (var tree in new[] { recorded, marked }) Git(repo, "worktree", "remove", "--", tree.WorktreePath);
            removed = true;
        };
        var listing = WorktreeInventory.List(Data, All(preferences));
        Assert.True(removed);
        Assert.False(Directory.Exists(recorded.WorktreePath) || Directory.Exists(marked.WorktreePath));
        Assert.Equal(there.WorktreePath, Assert.Single(listing.Entries).Path);
        Assert.Equal("1 copy on this PC.", WorktreeInventory.CountWords(listing.Entries));
        Assert.Empty(listing.Notes);
        Assert.NotNull(Records.Find(recorded.RecordId));
    }

    // ---- Codex's sandbox ----

    [Fact]
    public void AWorktreeIsOpenedToTheSandboxAccount_WhereItsFolderIsNot_AndNothingElseIs()
    {
        // Any group no rule here has stands for it.
        var account = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null).Value;
        var mine = new DirectoryInfo(Folder("mine"));
        var notes = Path.Combine(mine.FullName, "notes.txt");
        File.WriteAllText(notes, "mine");
        // As a folder in the user's profile: for the user alone.
        var own = new DirectorySecurity();
        own.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        own.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        mine.SetAccessControl(own);
        static string Rules(FileSystemSecurity access) => access.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var before = (Rules(mine.GetAccessControl()), Rules(new FileInfo(notes).GetAccessControl()));
        Assert.False(CodexSandboxReads.Reads(mine.GetAccessControl(), account));

        var (repo, preferences) = (Repo(), Chosen(mine.FullName));
        var tree = Make(repo, preferences, reader: () => account);
        Assert.True(CodexSandboxReads.Reads(new DirectoryInfo(tree.WorktreePath).GetAccessControl(), account));
        var file = new FileInfo(Path.Combine(tree.WorktreePath, "a.txt")).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Single(rule => rule.IdentityReference.Value == account);
        Assert.Equal((AccessControlType.Allow, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize), (file.AccessControlType, file.FileSystemRights));
        Assert.Equal(before, (Rules(mine.GetAccessControl()), Rules(new FileInfo(notes).GetAccessControl())));
        Assert.True(TeamWorktrees.TryRemoveIfClean(tree, All(preferences), Data).Removed);

        // Without one on this PC, and where all its users may read, nothing is changed.
        Assert.False(CodexSandboxReads.Reads(new DirectoryInfo(Make(repo, preferences, reader: () => null).WorktreePath).GetAccessControl(), account));
        var open = mine.GetAccessControl();
        open.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        mine.SetAccessControl(open);
        Assert.DoesNotContain(new DirectoryInfo(Make(repo, preferences, reader: () => account).WorktreePath).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(), rule => rule.IdentityReference.Value == account);
    }

    private static string Rules(FileSystemInfo item) => (item is DirectoryInfo folder ? (FileSystemSecurity)folder.GetAccessControl() : ((FileInfo)item).GetAccessControl()).GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    /// <summary>Any group no rule here has stands for the account.</summary>
    private static readonly string Account = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null).Value;

    [Theory]
    [InlineData("folder")]
    [InlineData("link")]
    [InlineData("another worktree")]
    [InlineData("mark")]
    [InlineData("record")]
    public void WhatIsNotTheWorktreeJustMade_IsOpenedToNobody_AndStays(string what)
    {
        var (repo, mine, preferences) = (Repo(), Folder("mine"), Chosen(Path.Combine(_temp, "mine")));
        var other = what == "another worktree" ? Make(repo, preferences, "Other").WorktreePath : Folder("other");
        var file = Path.Combine(other, "notes.txt");
        File.WriteAllText(file, "mine");
        TeamWorktree? made = null;
        string[] before = [];
        string[] Found() => [Rules(new DirectoryInfo(mine)), .. new DirectoryInfo(made!.WorktreePath).EnumerateFileSystemInfos("*", SearchOption.AllDirectories).Prepend(new DirectoryInfo(made.WorktreePath)).Select(item => item.FullName + Rules(item)),
            Rules(new DirectoryInfo(Directory.Exists(other) ? other : made.WorktreePath))];
        var place = CopiesFolder.PlaceOf(preferences, Data) with
        {
            // Asked for once the worktree is made and its record saved.
            Reader = () =>
            {
                var path = made!.WorktreePath;
                var gitDir = Path.Combine(repo, ".git", "worktrees", Path.GetFileName(path));
                if (what == "mark") File.Delete(Path.Combine(gitDir, WorktreeRecords.MarkName));
                else if (what == "record") File.Delete(Path.Combine(Records.Folder, Assert.Single(Records.Read().Records).Id + ".json"));
                else
                {
                    Directory.Move(path, Path.Combine(_temp, "moved"));
                    if (what == "link") Junction(path, other); else Directory.Move(other, path);
                }
                before = Found();
                return Account;
            }
        };
        var kept = new List<string>();
        var refusal = Assert.Throws<TeamRefusal>(() => TeamWorktrees.Create(repo, "Builder", place, kept: (tree, why) => kept.Add(tree.WorktreePath + why),
            record: tree => { made = tree.Worktree; return Records.Keep(tree, "Builder", Now, "lead", "child"); }));
        Assert.Equal(CopiesFolder.Refusal(mine, "Codex's sandbox account could not be given read access to the copy."), refusal.Message);
        Assert.Equal(before, Found());
        Assert.StartsWith(made!.WorktreePath + "Kept worktree: ", Assert.Single(kept));
        Assert.Equal("mine", File.ReadAllText(what is "mark" or "record" or "link" ? file : Path.Combine(made.WorktreePath, "notes.txt")));
        Assert.Equal("a\n", File.ReadAllText(Path.Combine(what is "mark" or "record" ? made.WorktreePath : Path.Combine(_temp, "moved"), "a.txt")).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void WhileTheSandboxAccountIsLetIn_TheWorktreeCannotBeMovedOrReplaced()
    {
        var (top, mine) = (Folder("top"), Folder("top\\mine"));
        var tree = Make(Repo(), Chosen(mine)).WorktreePath;
        var asked = 0;
        Assert.True(CodexSandboxReads.Allow(tree, Account, () =>
        {
            asked++;
            foreach (var folder in new[] { tree, mine, top })
            {
                Assert.ThrowsAny<IOException>(() => Directory.Move(folder, folder + "-moved"));
                Assert.True(Directory.Exists(folder));
            }
            return true;
        }));
        Assert.Equal(1, asked);
        Assert.True(CodexSandboxReads.Reads(new DirectoryInfo(tree).GetAccessControl(), Account));
        // Let go again.
        Directory.Move(tree, tree + "-moved");
    }

    [Fact]
    public void WhereTheAccountCanReadAlready_TheRightToChangeTheRulesIsNotNeeded()
    {
        var mine = new DirectoryInfo(Folder("mine"));
        var rules = new DirectorySecurity();
        rules.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        // The owner of a folder may change its rules unless a rule for the owner says otherwise.
        foreach (var (who, rights) in new[] { (WindowsIdentity.GetCurrent().User!, FileSystemRights.Modify), (new SecurityIdentifier("S-1-3-4"), FileSystemRights.Modify), (new(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute) })
            rules.AddAccessRule(new(who, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        mine.SetAccessControl(rules);
        var tree = new DirectoryInfo(Make(Repo(), Chosen(mine.FullName), reader: () => Account).WorktreePath);
        var changed = tree.GetAccessControl();
        changed.AddAccessRule(new(new SecurityIdentifier(Account), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        Assert.Throws<UnauthorizedAccessException>(() => tree.SetAccessControl(changed));
    }

    [Fact]
    public void OnADriveThatKeepsNoRules_NothingIsToBeOpened_AndOnOneThatDoesAFailedGrantRefuses()
    {
        var mine = new DirectoryInfo(Folder("mine"));
        var rules = new DirectorySecurity();
        rules.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        // Closed to the account, and the owner may not change that.
        foreach (var who in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier("S-1-3-4") })
            rules.AddAccessRule(new(who, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        mine.SetAccessControl(rules);
        var (repo, preferences) = (Repo(), Chosen(mine.FullName));
        var refusal = Assert.Throws<TeamRefusal>(() => Make(repo, preferences, reader: () => Account));
        Assert.Equal(CopiesFolder.Refusal(mine.FullName, "Codex's sandbox account could not be given read access to the copy."), refusal.Message);
        Assert.Empty(mine.EnumerateFileSystemInfos());

        FolderIdentity.KeepsRules = () => false;
        var tree = Make(repo, preferences, reader: () => Account);
        Assert.NotNull(Records.Find(tree.RecordId));
        Assert.False(CodexSandboxReads.Reads(new DirectoryInfo(tree.WorktreePath).GetAccessControl(), Account));
        // It has to be the worktree just made there too.
        Assert.False(CodexSandboxReads.Allow(tree.WorktreePath, Account, () => false));

        // What Windows says of the drive this is on, whose rules were just kept.
        FolderIdentity.KeepsRules = null;
        using var held = FolderIdentity.HoldForAccess(tree.WorktreePath);
        Assert.True(FolderIdentity.KeepsAccessRules(held!));
    }

    [Fact]
    public void ALinkInTheWorktree_LeadsTheAccessNowhereElse()
    {
        var other = Folder("other");
        var file = Path.Combine(other, "notes.txt");
        File.WriteAllText(file, "mine");
        var tree = Make(Repo(), Chosen(Folder("mine"))).WorktreePath;
        Junction(Path.Combine(tree, "link"), other);
        var before = (Rules(new DirectoryInfo(other)), Rules(new FileInfo(file)));
        Assert.True(CodexSandboxReads.Allow(tree, Account, () => true));
        Assert.Contains(Account, new FileInfo(Path.Combine(tree, "a.txt")).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(rule => rule.IdentityReference.Value));
        Assert.Equal(before, (Rules(new DirectoryInfo(other)), Rules(new FileInfo(file))));
        // Nor does one on the way, or the folder itself being one.
        Junction(Path.Combine(_temp, "way"), _temp);
        foreach (var path in new[] { Path.Combine(tree, "link"), Path.Combine(_temp, "way", "other"), file, Path.Combine(_temp, "nothing") }) Assert.False(CodexSandboxReads.Allow(path, Account, () => true));
        Assert.Equal(before, (Rules(new DirectoryInfo(other)), Rules(new FileInfo(file))));
    }

    [Fact]
    public void AFolderTheUserChose_AsksForTheSandboxAccount_AndTheDefaultOneDoesNot()
    {
        Assert.NotNull(CopiesFolder.PlaceOf(Chosen(Folder("mine")), Data).Reader);
        Assert.Null(CopiesFolder.PlaceOf(new(), Data).Reader);
    }

    // ---- what the window calls a copy ----

    [Fact]
    public void InAFolderTheUserChose_OnlyTheCopiesAreCopies()
    {
        var (repo, mine) = (Repo(), Folder("mine"));
        var preferences = Chosen(mine);
        var tree = Make(repo, preferences);
        Assert.Null(SeparateCopies.Label(tree.WorktreePath));
        SeparateCopies.UseChosen(All(new()), Data);
        Assert.Null(SeparateCopies.Label(tree.WorktreePath));
        SeparateCopies.UseChosen(All(preferences), Data);
        Assert.Equal("Separate copy of site", SeparateCopies.Label(Path.Combine(tree.WorktreePath, "src")));
        Assert.Equal(tree.WorktreePath, SeparateCopies.CopyRoot(tree.WorktreePath + @"\src\deep"));
        Assert.Equal(tree.WorktreePath.Replace('\\', '/'), SeparateCopies.CopyRoot(tree.WorktreePath.Replace('\\', '/') + "/src"));
        Assert.Equal(Path.Combine(repo, "src"), SeparateCopies.ShownFolder(Path.Combine(tree.WorktreePath, "src")));
        foreach (var other in new[] { mine, Path.Combine(mine, "project"), tree.WorktreePath + "2", Path.Combine(mine, "project", "src") })
            Assert.Equal((null, other), (SeparateCopies.Label(other), SeparateCopies.ShownFolder(other)));

        // One just made, said by whoever made it.
        var next = Make(repo, preferences);
        SeparateCopies.Remember(next);
        Assert.Equal("Separate copy of site", SeparateCopies.Label(next.WorktreePath));
    }

    /// <summary>At a start the records are all that says which project a copy in a folder the user chose was made of, whether it is still there or not: without its record the conversations of one that is gone are in no project.</summary>
    [Fact]
    public void TheConversationsOfACopyThatIsGone_AreShownWithTheirProject_ByItsRecordAlone()
    {
        var (repo, preferences) = (Repo(), Chosen(Folder("mine")));
        var tree = Make(repo, preferences);
        var conversation = Path.Combine(tree.WorktreePath, "src");
        Git(repo, "worktree", "remove", tree.WorktreePath);
        Assert.Empty(WorktreeInventory.List(Data, All(preferences)).Entries);
        // As after a start that found no record of it.
        Assert.Equal((null, conversation, null), (SeparateCopies.Label(conversation), SeparateCopies.ShownFolder(conversation), Workspaces.ShownRootFor([repo], conversation)));
        // As after one that did: looking at the list took nothing away.
        SeparateCopies.UseChosen(All(preferences), Data);
        Assert.Equal(("Separate copy of site", Path.Combine(repo, "src"), repo), (SeparateCopies.Label(conversation), SeparateCopies.ShownFolder(conversation), Workspaces.ShownRootFor([repo], conversation)));
    }

    // ---- the folder a new session is offered beside a copy ----

    private string? Offered(string folder, AppPreferences preferences) =>
        Workspaces.NewSessionFolder(new("a", "claude", "Pane", folder, _temp), null, [], Data, All(preferences));

    /// <summary>What a start of SicTerm takes of a copy: its record's in a chosen folder, and its sub-agent's saved session.</summary>
    private void Remember(TeamWorktree tree, AppPreferences preferences)
    {
        SeparateCopies.UseRoot(TeamWorktrees.DurableRoot(Data));
        SeparateCopies.UseChosen(All(preferences), Data);
        SeparateCopies.Remember(SavedWorktree.Of(tree));
    }

    /// <summary>A copy as an earlier version made it: with no record and no mark.</summary>
    private TeamWorktree MakeUnrecorded(string repo, AppPreferences preferences) => TeamWorktrees.Create(repo, "Builder", CopiesFolder.PlaceOf(preferences, Data) with { Reader = null });

    private static void RemoveOutside(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(folder, recursive: true);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ANewSessionBesideACopy_IsOfferedItsProject_UntilAnotherProjectIsAtItsPath(bool chosen, bool recorded)
    {
        var repo = Repo();
        var preferences = chosen ? Chosen(Folder("mine")) : new();
        var tree = recorded ? Make(repo, preferences) : MakeUnrecorded(repo, preferences);
        Assert.Equal(recorded, tree.RecordId is not null);
        // In a folder the user chose, one without a record is known only from whoever made it.
        if (chosen && !recorded) SeparateCopies.Remember(tree);
        Remember(tree, preferences);
        Assert.Equal(Path.Combine(repo, "src"), Offered(Path.Combine(tree.WorktreePath, "src"), preferences));
        // The branch an agent went on to is no part of it.
        Git(tree.WorktreePath, "switch", "-q", "-c", "other");
        Assert.Equal(repo, Offered(tree.WorktreePath, preferences));

        // Gone altogether: nothing else is there, and what is remembered is gone by.
        RemoveOutside(tree.WorktreePath);
        Assert.Equal(repo, Offered(tree.WorktreePath, preferences));

        // A plain folder, and then a project of its own.
        Directory.CreateDirectory(tree.WorktreePath);
        Assert.Equal(tree.WorktreePath, Offered(tree.WorktreePath, preferences));
        Git(tree.WorktreePath, "init", "-q", "-b", "main");
        foreach (var folder in new[] { tree.WorktreePath, Path.Combine(tree.WorktreePath, "src") }) Assert.Equal(folder, Offered(folder, preferences));
        // What is shown goes by the record still, and looks at nothing.
        Assert.Equal(repo, SeparateCopies.ShownFolder(tree.WorktreePath));
    }

    [Fact]
    public void ACopyOfAnEarlierVersion_IsKnownAfterTempChanged_WhileItIsWhatStandsThere()
    {
        var (repo, preferences) = (Repo(), new AppPreferences());
        var tree = TeamWorktrees.Create(repo, "Builder", TeamWorktrees.Place.Local(Folder("earlier"), Data));
        SeparateCopies.Remember(SavedWorktree.Of(tree));
        Assert.Equal(repo, Offered(tree.WorktreePath, preferences));
        // One with a record was never made there.
        SeparateCopies.Remember(SavedWorktree.Of(tree with { RecordId = "another" }));
        Assert.Equal(tree.WorktreePath, Offered(tree.WorktreePath, preferences));
        SeparateCopies.Remember(SavedWorktree.Of(tree));

        RemoveOutside(tree.WorktreePath);
        Git(Directory.CreateDirectory(tree.WorktreePath).FullName, "init", "-q", "-b", "main");
        Assert.Equal(tree.WorktreePath, Offered(tree.WorktreePath, preferences));
    }

    [Fact]
    public void AWorktreeOfAnotherMaking_AtACopysPath_IsNotTheCopy()
    {
        var (repo, other, preferences) = (Repo(), Repo("other"), Chosen(Folder("mine")));
        var tree = Make(repo, preferences);
        Remember(tree, preferences);
        foreach (var source in new[] { other, repo })
        {
            RemoveOutside(tree.WorktreePath);
            Git(source, "worktree", "prune");
            Git(source, "worktree", "add", "-q", "--detach", tree.WorktreePath);
            Assert.Equal(tree.WorktreePath, Offered(tree.WorktreePath, preferences));
        }
    }

    [Fact]
    public void ACopyOfACopy_IsFollowedToTheProject_WhileEachOnTheWayIsWhatItWas()
    {
        var (repo, preferences) = (Repo(), Chosen(Folder("mine")));
        var first = Make(repo, preferences, "First");
        var place = CopiesFolder.PlaceOf(preferences, Data) with { Reader = null, Allowed = _ => true };
        var second = TeamWorktrees.Create(first.WorktreePath, "Second", place, record: made => Records.Keep(made, "Second", Now));
        Remember(first, preferences);
        Remember(second, preferences);
        Assert.Equal(first.WorktreePath, second.RepoRoot);
        Assert.Equal(repo, Offered(second.WorktreePath, preferences));

        RemoveOutside(first.WorktreePath);
        Assert.Equal(repo, Offered(second.WorktreePath, preferences));
        // Another project where the first was: neither that one nor the project behind the first is offered.
        Git(Directory.CreateDirectory(first.WorktreePath).FullName, "init", "-q", "-b", "main");
        foreach (var copy in new[] { first, second }) Assert.Equal(copy.WorktreePath, Offered(copy.WorktreePath, preferences));
    }

    [Fact]
    public void AnotherProjectWhereTheCopysOwnWas_IsNotOffered()
    {
        var (repo, preferences) = (Repo(), Chosen(Folder("mine")));
        var tree = Make(repo, preferences);
        Remember(tree, preferences);
        // The project was moved, and its copy told so.
        var moved = Path.Combine(_temp, "moved");
        Directory.Move(repo, moved);
        Git(moved, "worktree", "repair", tree.WorktreePath);
        Assert.Equal(tree.WorktreePath, Offered(tree.WorktreePath, preferences));
        Repo();
        Assert.Equal(tree.WorktreePath, Offered(tree.WorktreePath, preferences));
    }

    [Fact]
    public void ACopyMadeOfAWorktreeOfTheUsers_IsOfferedThatWorktree()
    {
        var (repo, preferences) = (Repo(), Chosen(Folder("mine")));
        var own = Path.Combine(_temp, "own");
        Git(repo, "worktree", "add", "-q", "-b", "own", own);
        var tree = TeamWorktrees.Create(own, "Builder", CopiesFolder.PlaceOf(preferences, Data) with { Reader = null, Allowed = _ => true }, record: made => Records.Keep(made, "Builder", Now));
        Remember(tree, preferences);
        Assert.Equal(own, Offered(tree.WorktreePath, preferences));
        // Another project took that worktree's place.
        RemoveOutside(own);
        Repo("own");
        Assert.Equal(tree.WorktreePath, Offered(tree.WorktreePath, preferences));
    }

    [Fact]
    public void ACopyOnADriveThatIsAwayOrOnANetwork_IsNotTakenForGone()
    {
        var away = Enumerable.Range('D', 23).Select(letter => (char)letter).First(letter => !Directory.Exists(letter + @":\"));
        var copy = away + @":\SicTerm\worktrees\away-" + Guid.NewGuid().ToString("N");
        SeparateCopies.Remember(new SavedWorktree(copy, "sicterm/builder", "site", @"C:\Batch\site"));
        Assert.Equal(@"C:\Batch\site", SeparateCopies.ShownFolder(copy));
        Assert.Equal(copy, Offered(copy, new()));
        WindowsFolders.Drives = letter => letter == away ? DriveType.Network : DriveType.Fixed;
        Assert.Equal(copy, Offered(copy, new()));
    }
}
