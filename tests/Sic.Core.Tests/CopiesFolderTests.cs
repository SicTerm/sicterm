using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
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
            Assert.DoesNotContain(word, CopiesFolder.Heading + CopiesFolder.Caption + CopiesFolder.Manage, StringComparison.OrdinalIgnoreCase);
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
            // By its lead's close, and by the user.
            if (trees.IndexOf(tree) % 2 == 0) Assert.Equal(new(true, "Removed clean worktree and branch."), TeamWorktrees.TryRemoveIfClean(tree, folders, Data));
            else Assert.Equal(new(true, "Removed clean worktree and branch."), WorktreeCleanup.Remove(new(entry, WorktreeInventory.Look(entry, Data, folders), WorktreeAction.Remove), Data, folders, () => false));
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
        Assert.Equal((tree.WorktreePath, WorktreeLocation.Missing), (listing.Entries.Single().Path, listing.Entries.Single().Location));
        Directory.Move(folder + "-away", folder);
        Assert.Equal(WorktreeLocation.Durable, WorktreeInventory.List(Data, All(preferences)).Entries.Single().Location);
    }

    // ---- nothing else is ever removed ----

    [Fact]
    public void WhatIsTheUsersOwnInTheFolder_IsNeitherListedNorRemoved_WhateverTheSettingsSay()
    {
        var mine = Folder("mine");
        File.WriteAllText(Path.Combine(mine, "notes.txt"), "mine");
        File.WriteAllText(Path.Combine(Folder("mine\\pictures"), "one.png"), "mine");
        var project = Repo("mine\\project");
        // A worktree of the user's own, and one with a branch named as SicTerm names them.
        Git(project, "worktree", "add", "-q", "-b", "feature", Path.Combine(mine, "feature"));
        Git(project, "worktree", "add", "-q", "-b", "sicterm/mine-ab12cd", Path.Combine(mine, "project-mine-ab12cd"));
        var before = Everything(mine);

        // As if written into the settings by hand.
        var preferences = Chosen(mine);
        preferences.WorktreeFoldersUsed = [_temp, mine];
        var folders = All(preferences);
        Assert.Empty(WorktreeInventory.List(Data, folders).Entries);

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
                // A file is no folder that could be removed, and counts as gone.
                var result = TeamWorktrees.TryRemoveIfClean(new(project, path, path, record.Branch, head) { RecordId = id }, folders, Data);
                Assert.Equal(!Directory.Exists(path), result.Removed);
            }
            var entry = new WorktreeEntry(path, WorktreeLocation.Durable, "project", record);
            var look = new WorktreeLook(new(null, record.Branch, false, new(0, 0, 0), 0), head, false) { Listed = "" };
            Assert.Equal(WorktreeAction.Remove, WorktreeCleanup.Offer(entry, look, open: false).Action);
            Assert.False(WorktreeCleanup.Remove(new(entry, look, WorktreeAction.Remove), Data, folders, () => false).Removed);
            // At most the record of what is no folder may be dropped, which touches nothing else.
            Assert.All(WorktreeInventory.List(Data, folders).Entries, one => Assert.Equal(Directory.Exists(one.Path) ? WorktreeAction.None : WorktreeAction.Forget, WorktreeCleanup.Offer(one, null, open: false).Action));
        }
        Assert.Equal(before, Everything(mine));
        Assert.Equal(3, Git(project, "worktree", "list").Split('\n').Length);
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
        // Listed still, by its mark alone, and not to be removed.
        var entry = WorktreeInventory.List(Data, folders).Entries.Single(one => one.Path == unrecorded.WorktreePath);
        Assert.Equal(WorktreeAction.None, WorktreeCleanup.Offer(entry, WorktreeInventory.Look(entry, Data, folders), open: false).Action);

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
}
