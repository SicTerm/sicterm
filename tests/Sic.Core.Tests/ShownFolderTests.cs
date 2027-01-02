using System.Text.Json;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Where a session in a sub-agent's separate copy is shown (<see cref="SeparateCopies.ShownFolder"/>). What is known of the copies is the process's, so each test has copies of its own.</summary>
public sealed class ShownFolderTests
{
    private const string Home = @"C:\Users\me", Repo = @"C:\Batch\Repos\sicterm";
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");

    /// <summary>A copy's folder in a home folder that is itself listed, on a disk that has no such folder to read.</summary>
    private static string Copy(string name) => Home + @"\AppData\Local\Temp\SicTerm\worktrees\" + name;

    private static string LinuxCopy(string name) => "/home/me/.local/state/sicterm/worktrees/" + name;

    private static string Key(string path) => HostPath.KeyOf(Ubuntu, path);

    private static SavedWorktree Saved(string path, string? source) => new(path, "sicterm/builder-ab12", "sicterm", source);

    private static SavedPane Pane(string id, string folder, SavedWorktree? copy = null, HostTarget? host = null)
    {
        var pane = new SavedPane(id, "claude", "Pane " + id, folder, @"C:\history", Host: host);
        if (copy is null) return pane;
        var talk = new SavedConversation("claude", null, @"C:\history");
        return pane with
        {
            Team = new(SavedTeam.CurrentVersion, id, "lead", talk, talk, folder, folder, "Builder", new("claude", "claude", "", [], [], ""), "n", DateTimeOffset.UnixEpoch, ChildControl.Lead, 1, Worktree: copy)
        };
    }

    /// <summary>The folder a new session is offered. No copy here is on the disk, so each goes by what is remembered; those that are there are in <see cref="CopiesFolderTests"/>.</summary>
    private static string? Offered(SavedPane? focused, HostTarget? host, IReadOnlyCollection<string> folders) => Workspaces.NewSessionFolder(focused, host, folders, Home + @"\data", Path.GetTempPath());

    [Fact]
    public void ACopyIsShownAsItsRepository_WithTheFolderInIt()
    {
        var copy = Copy("shown-builder-1");
        Assert.Equal(copy, SeparateCopies.ShownFolder(copy));
        SeparateCopies.Remember(new TeamWorktree(Repo + @"\", copy, copy + @"\src", "sicterm/builder", "0"));
        Assert.Equal(Repo, SeparateCopies.ShownFolder(copy));
        Assert.Equal(Repo + @"\src\Sic.App", SeparateCopies.ShownFolder(copy + @"\src\Sic.App"));
        Assert.Equal(Repo + @"\src", SeparateCopies.ShownFolder(copy.ToUpperInvariant().Replace('\\', '/') + "/src/"));
        // Any other folder is as it was given, and so is one that steps out of the copy.
        foreach (var other in new[] { Home, Repo, Copy(""), copy + @"\..\..\notes", "", null }) Assert.Equal(other, SeparateCopies.ShownFolder(other));
    }

    [Fact]
    public void ACopyInADistributionIsShownAsItsRepositoryThere_ItsCaseKept()
    {
        var copy = LinuxCopy("shown-builder-2");
        SeparateCopies.Remember(new TeamWorktree("/home/me/Site", copy, copy, "sicterm/builder", "0"), Ubuntu);
        Assert.Equal("wsl:Ubuntu:/home/me/Site", SeparateCopies.ShownFolder(Key(copy)));
        Assert.Equal("wsl:Ubuntu:/home/me/Site/src/App", SeparateCopies.ShownFolder(Key(copy + "/src/App")));
        // The same path in another case, in another distribution or on this PC is another folder.
        foreach (var other in new[] { Key(LinuxCopy("Shown-builder-2")), HostPath.KeyOf(HostTarget.Wsl("Debian"), copy), copy }) Assert.Equal(other, SeparateCopies.ShownFolder(other));
    }

    [Fact]
    public void ACopyIsNotTakenForOneWhoseNameItBegins()
    {
        SeparateCopies.Remember(Saved(Copy("wt-1"), Repo));
        SeparateCopies.Remember(Saved(LinuxCopy("wt-1"), "/home/me/site"), Ubuntu);
        foreach (var other in new[] { Copy("wt-10"), Copy("wt-10") + @"\src", Key(LinuxCopy("wt-10")), Key(LinuxCopy("wt-10/src")) }) Assert.Equal(other, SeparateCopies.ShownFolder(other));
        Assert.Equal(Repo, SeparateCopies.ShownFolder(Copy("wt-1")));
        Assert.Equal("wsl:Ubuntu:/home/me/site", SeparateCopies.ShownFolder(Key(LinuxCopy("wt-1"))));
    }

    [Fact]
    public void TheRepositoryIsSavedWithTheRecord_AndOneFromBeforeItWasIsReadAsEver()
    {
        var copy = LinuxCopy("shown-builder-3");
        var written = JsonSerializer.Serialize(SavedWorktree.Of(new TeamWorktree("/home/me/garden", copy, copy, "sicterm/builder-ab12", "0")));
        var read = JsonSerializer.Deserialize<SavedWorktree>(written)!;
        Assert.Equal(new(copy, "sicterm/builder-ab12", "garden", "/home/me/garden", "0"), read);

        var before = JsonSerializer.Deserialize<SavedWorktree>(JsonSerializer.Serialize(new { Path = copy, Branch = "sicterm/builder-ab12", Repository = "garden" }))!;
        Assert.Null(before.SourceRoot);
        Assert.DoesNotContain("SourceRoot", JsonSerializer.Serialize(before));
        Assert.Null(JsonSerializer.Deserialize<SavedWorktree>("""{"Path":"/a","Branch":"b","SourceRoot":7}""")!.SourceRoot);
        SeparateCopies.Remember(before, Ubuntu);
        Assert.Equal(Key(copy), SeparateCopies.ShownFolder(Key(copy)));

        SeparateCopies.Remember(read, Ubuntu);
        Assert.Equal("wsl:Ubuntu:/home/me/garden", SeparateCopies.ShownFolder(Key(copy)));
        // An older record takes nothing away.
        SeparateCopies.Remember(before, Ubuntu);
        Assert.Equal("wsl:Ubuntu:/home/me/garden", SeparateCopies.ShownFolder(Key(copy)));
    }

    [Fact]
    public void ARecordStandsForACopyAlone()
    {
        var copy = Copy("shown-builder-4");
        // No folder but a copy's own top one, no repository that is no full path, and none inside the copy.
        foreach (var (path, source) in new[] { (Home, Repo), (copy + @"\src", Repo), (copy, "sicterm"), (copy, @"\sicterm"), (copy, ""), (copy, copy + @"\inner"), (copy, copy) }) SeparateCopies.Remember(Saved(path, source));
        foreach (var folder in new[] { Home, copy, copy + @"\src" }) Assert.Equal(folder, SeparateCopies.ShownFolder(folder));
    }

    [Fact]
    public void ACopyOfACopyIsShownAsTheRepository_AndRecordsNamingEachOtherEnd()
    {
        var (first, second) = (Copy("shown-first-5"), Copy("shown-second-5"));
        SeparateCopies.Remember(Saved(first, Repo));
        SeparateCopies.Remember(Saved(second, first));
        Assert.Equal(Repo + @"\src", SeparateCopies.ShownFolder(second + @"\src"));

        var (one, other) = (Copy("shown-one-5"), Copy("shown-other-5"));
        SeparateCopies.Remember(Saved(one, other));
        SeparateCopies.Remember(Saved(other, one));
        Assert.Equal(one, SeparateCopies.ShownFolder(one));
    }

    [Fact]
    public void ACopyTheUserListedIsShownAsItself()
    {
        var copy = Copy("shown-builder-6");
        SeparateCopies.Remember(Saved(copy, Repo));
        Assert.Equal(copy + @"\src", SeparateCopies.ShownFolder(copy + @"\src", [Home, Repo, copy]));
        Assert.Equal(Repo + @"\src", SeparateCopies.ShownFolder(copy + @"\src", [Home, Repo]));
        Assert.Equal(copy, Workspaces.ShownRootFor([Home, Repo, copy], copy + @"\src"));
    }

    [Fact]
    public void ANewSessionBesideASubAgentsCopy_StartsInTheRepository()
    {
        string copy = Copy("new-session-1"), there = LinuxCopy("new-session-1");
        SeparateCopies.Remember(Saved(copy, Repo));
        SeparateCopies.Remember(Saved(there, "/home/me/Site"), Ubuntu);
        string[] folders = [Home, Repo];
        Assert.Equal(Repo, Offered(Pane("a", copy), null, folders));
        Assert.Equal(Repo + @"\src", Offered(Pane("a", copy + @"\src"), null, folders));
        // In a distribution, as the distribution writes it.
        Assert.Equal("/home/me/Site/src", Offered(Pane("a", there + "/src", host: Ubuntu), Ubuntu, folders));
    }

    [Fact]
    public void ANewSessionBesideAnyOtherPane_StartsInThePanesOwnFolder()
    {
        string listed = Copy("new-session-2"), unknown = Copy("new-session-3");
        SeparateCopies.Remember(Saved(listed, Repo));
        // Exactly as the pane has it. A copy the user listed is a project of its own, and one whose repository is not known has no other folder to give.
        foreach (var folder in new[] { Repo, Repo + @"\src\", "c:/Batch/other", @"C:\", listed, listed + @"\src", unknown }) Assert.Equal(folder, Offered(Pane("a", folder), null, [Repo, listed]));
        Assert.Equal("/home/me/site/", Offered(Pane("a", "/home/me/site/", host: Ubuntu), Ubuntu, [Repo]));
        // None to give: no pane, one on another host, one with no folder, and one that is no Windows path.
        Assert.Null(Offered(null, null, [Repo]));
        Assert.Null(Offered(Pane("a", "/home/me/site", host: Ubuntu), null, [Repo]));
        Assert.Null(Offered(Pane("a", Repo), Ubuntu, [Repo]));
        foreach (var folder in new[] { "", " ", "wsl:Ubuntu:/home/me/site" }) Assert.Null(Offered(Pane("a", folder), null, [Repo]));
    }

    private static readonly TimeSpan Ample = TimeSpan.FromSeconds(30), Brief = TimeSpan.FromMilliseconds(50);

    [Fact]
    public async Task TheLookAtACopy_IsNotOnTheCallersThread_NorWaitedForWithoutEnd()
    {
        var (copy, looks) = (Copy("new-session-4"), new CopyLooks());
        SeparateCopies.Remember(Saved(copy, Repo));
        var caller = Environment.CurrentManagedThreadId;
        var looker = caller;
        Assert.Equal(Repo, await looks.FolderBesideAsync(Pane("a", copy), [Repo], () => { looker = Environment.CurrentManagedThreadId; return Repo; }, Ample));
        Assert.NotEqual(caller, looker);

        // A drive that does not answer: the pane's own folder.
        using var answers = new ManualResetEventSlim();
        try { Assert.Equal(copy, await looks.FolderBesideAsync(Pane("a", copy), [Repo], () => { answers.Wait(Ample); return Repo; }, Brief)); }
        finally { answers.Set(); }

        // Beside any other pane, and a copy the user listed, nothing is looked at and the answer is there at once.
        foreach (var (pane, folders, own) in new (SavedPane?, string[], string?)[] { (Pane("a", Repo + @"\src\"), [Repo], Repo + @"\src\"), (Pane("a", copy), [Repo, copy], copy), (Pane("a", "/home/me/site", host: Ubuntu), [Repo], "/home/me/site"), (Pane("a", ""), [Repo], null), (null, [Repo], null) })
        {
            var offered = looks.FolderBesideAsync(pane, folders, () => throw new InvalidOperationException("Looked."), TimeSpan.Zero);
            Assert.True(offered.IsCompletedSuccessfully);
            Assert.Equal(own, await offered);
        }
    }

    [Fact]
    public async Task AFolderThatDoesNotAnswer_IsLookedAtOnce_HoweverOftenASessionIsAskedFor()
    {
        var (copy, looks, begun) = (Copy("new-session-5"), new CopyLooks(), 0);
        SeparateCopies.Remember(Saved(copy, Repo));
        using var answers = new ManualResetEventSlim();
        string? Silent() { Interlocked.Increment(ref begun); answers.Wait(Ample); return Repo; }
        try
        {
            // However the folder is written.
            foreach (var folder in new[] { copy, copy, copy.ToUpperInvariant(), copy }) Assert.Equal(folder, await looks.FolderBesideAsync(Pane("a", folder), [Repo], Silent, Brief));
            Assert.Equal(1, Volatile.Read(ref begun));
        }
        finally { answers.Set(); }
        // The drive answers again, and so does the next look.
        Assert.Equal(Repo, await looks.FolderBesideAsync(Pane("a", copy), [Repo], () => Repo, Ample));
        Assert.Equal(1, begun);
    }

    [Fact]
    public async Task TheAnswerOfALookBegunBefore_IsNotGivenToASessionAskedForSince()
    {
        var (copy, looks) = (Copy("new-session-6"), new CopyLooks());
        SeparateCopies.Remember(Saved(copy, Repo));
        using var seen = new ManualResetEventSlim();
        using var answers = new ManualResetEventSlim();
        var stands = Repo;
        // It has seen what stands there, and its drive is silent before it is done.
        var first = looks.FolderBesideAsync(Pane("a", copy), [Repo], () => { var found = Volatile.Read(ref stands); seen.Set(); answers.Wait(Ample); return found; }, Ample);
        Task<string?> second;
        try
        {
            Assert.True(seen.Wait(Ample));
            // Another project comes to the copy's path, and a session is asked for again.
            Volatile.Write(ref stands, copy);
            second = looks.FolderBesideAsync(Pane("a", copy), [Repo], () => Volatile.Read(ref stands), Ample);
            Assert.False(second.IsCompleted);
        }
        finally { answers.Set(); }
        Assert.Equal(Repo, await first);
        Assert.Equal(copy, await second);
    }

    [Fact]
    public async Task ALookBegunBeforeThatFails_IsNoFailureOfTheNext()
    {
        var (copy, looks) = (Copy("new-session-8"), new CopyLooks());
        SeparateCopies.Remember(Saved(copy, Repo));
        using var answers = new ManualResetEventSlim();
        var first = looks.FolderBesideAsync(Pane("a", copy), [Repo], () => { answers.Wait(Ample); throw new InvalidOperationException("Failed."); }, Ample);
        var second = looks.FolderBesideAsync(Pane("a", copy), [Repo], () => Repo, Ample);
        answers.Set();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal(Repo, await second);
    }

    [Fact]
    public async Task NoMoreThanAFewLooksAreUnderWay_AndPastThemThePanesOwnFolderIsOfferedAtOnce()
    {
        var looks = new CopyLooks();
        var copies = Enumerable.Range(0, CopyLooks.MostAtOnce + 1).Select(number => Copy("new-session-7-" + number)).ToList();
        foreach (var copy in copies) SeparateCopies.Remember(Saved(copy, Repo));
        using var answers = new ManualResetEventSlim();
        try
        {
            foreach (var copy in copies.SkipLast(1)) Assert.Equal(copy, await looks.FolderBesideAsync(Pane("a", copy), [Repo], () => { answers.Wait(Ample); return Repo; }, Brief));
            var past = looks.FolderBesideAsync(Pane("a", copies[^1]), [Repo], () => throw new InvalidOperationException("Looked."), Ample);
            Assert.True(past.IsCompletedSuccessfully);
            Assert.Equal(copies[^1], await past);
        }
        finally { answers.Set(); }
        // There is room again once one has ended, and one that failed has ended too.
        Assert.Equal(Repo, await looks.FolderBesideAsync(Pane("a", copies[0]), [Repo], () => Repo, Ample));
        await Assert.ThrowsAsync<InvalidOperationException>(() => looks.FolderBesideAsync(Pane("a", copies[0]), [Repo], () => throw new InvalidOperationException("Failed."), Ample));
        Assert.Equal(Repo, await looks.FolderBesideAsync(Pane("a", copies[0]), [Repo], () => Repo, Ample));
    }

    [Fact]
    public void TheFolderOffered_IsTheOneNamedThenTheOneChosen_AndOnlyElseThePanes()
    {
        const string named = @"C:\named", chosen = @"C:\chosen", given = @"C:\given", home = @"C:\home", listed = @"C:\listed";
        var offer = new NewSessionOffer(named, chosen, Pane("a", Repo), home, ["wsl:Ubuntu:/srv", listed], []);
        // With a folder named or chosen nothing of the pane is asked, so nothing is waited for.
        foreach (var (one, folder) in new[] { (offer, named), (offer with { Named = null }, chosen), (offer with { Named = "wsl:Ubuntu:/srv" }, chosen) })
        {
            Assert.False(one.GoesByPane(null));
            Assert.Equal(folder, one.On(null, given));
        }
        var pane = offer with { Named = null, Chosen = null };
        Assert.True(pane.GoesByPane(null));
        Assert.Equal(given, pane.On(null, given));
        // None of the pane's on this PC: the workspace's, the first listed one that is this PC's, the profile.
        Assert.Equal(home, pane.On(null, null));
        foreach (var other in new[] { pane with { Focused = null }, pane with { Focused = Pane("a", "/home/me/site", host: Ubuntu) } })
        {
            Assert.False(other.GoesByPane(null));
            Assert.Equal(home, other.On(null, given));
        }
        Assert.Equal(listed, (pane with { Home = "wsl:Ubuntu:/srv" }).On(null, null));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), (pane with { Home = null, Listed = [] }).On(null, null));
    }

    [Fact]
    public void TheFolderOfferedInADistribution_IsItsOwnNamedOneThenThePanesThere_ThenTheOneNamedOnADriveItHas()
    {
        var ubuntu = new SavedWslHost("Ubuntu", 1000, "/home/me", "1", "", Enabled: true, Drives: "/mnt");
        var offer = new NewSessionOffer("wsl:Ubuntu:/srv", null, Pane("a", "/home/me/copy", host: Ubuntu), null, [], [HostTarget.Local, Ubuntu]);
        Assert.False(offer.GoesByPane(ubuntu));
        Assert.Equal("/srv", offer.On(ubuntu, "/given"));
        // A Windows folder goes after the pane's there.
        var windows = offer with { Named = @"C:\named" };
        Assert.True(windows.GoesByPane(ubuntu));
        Assert.Equal("/given", windows.On(ubuntu, "/given"));
        var elsewhere = windows with { Focused = Pane("a", Repo) };
        Assert.False(elsewhere.GoesByPane(ubuntu));
        Assert.Equal("/mnt/c/named", elsewhere.On(ubuntu, "/given"));
        Assert.Equal("/home/me", (elsewhere with { Named = null }).On(ubuntu, "/given"));
    }

    [Fact]
    public void WhatThePaneGives_IsAskedForWhenAnyHostToChooseGoesByIt_WhicheverIsShownFirst()
    {
        var ubuntu = new SavedWslHost("Ubuntu", 1000, "/home/me", "1", "", Enabled: true, Drives: "/mnt");
        SavedWslHost?[] both = [null, ubuntu];
        var here = new NewSessionOffer(null, null, Pane("a", Repo), null, [], [HostTarget.Local, Ubuntu]);
        var there = here with { Focused = Pane("a", "/home/me/copy", host: Ubuntu) };
        // A folder that goes first on one host leaves the other to the pane there.
        foreach (var offer in new[] { here, here with { Named = "wsl:Ubuntu:/srv" }, there, there with { Named = @"C:\named" } }) Assert.True(offer.MayGoByPane(both));
        foreach (var offer in new[] { here with { Named = @"C:\named" }, here with { Chosen = @"C:\chosen" }, there with { Named = "wsl:Ubuntu:/srv" }, here with { Focused = null } }) Assert.False(offer.MayGoByPane(both));
        // With no distribution on there is Windows alone.
        Assert.True(here.MayGoByPane([]));
        Assert.False(there.MayGoByPane([]));
    }

    [Fact]
    public void ACopyWhoseRepositoryWasNotSaidIsShownAsItself_AndNothingIsReadForIt()
    {
        var temp = Directory.CreateTempSubdirectory("sic-shown-").FullName;
        try
        {
            var copy = Path.Combine(TeamWorktrees.Root(temp), "sicterm-builder-7");
            Directory.CreateDirectory(copy);
            File.WriteAllText(Path.Combine(copy, ".git"), "gitdir: C:/Batch/Repos/sicterm/.git/worktrees/sicterm-builder-7\n");
            // Held shut: a look at the file would fail, and what it says is not gone by either way.
            using (File.Open(Path.Combine(copy, ".git"), FileMode.Open, FileAccess.Read, FileShare.None)) Assert.Equal(copy, SeparateCopies.ShownFolder(copy));
            SeparateCopies.Remember(Saved(copy, null));
            Assert.Equal(Path.Combine(copy, "src"), SeparateCopies.ShownFolder(Path.Combine(copy, "src")));
            Assert.Equal(Home, Workspaces.ShownRootFor([Home, Repo], Copy("shown-unsaid-7")));
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    [Fact]
    public void ATabInACopyIsRestoredInItsRepositorysWorkspace_ItsOwnFolderKept()
    {
        var (copy, there) = (Copy("shown-builder-8"), LinuxCopy("shown-builder-8"));
        SavedTab[] tabs =
        [
            new("here", "Builder", [Pane("p1", copy + @"\src", Saved(copy, Repo))]),
            new("there", "Builder", [Pane("p2", there, Saved(there, "/home/me/site"), Ubuntu)]),
            new("home", "Notes", [Pane("p3", Home)])
        ];
        string[] folders = [Home, Repo, "wsl:Ubuntu:/home/me", "wsl:Ubuntu:/home/me/site"];
        var (workspaces, _) = Workspaces.Regroup([new("saved", [.. tabs])], "saved", folders);
        Assert.Equal([(Home, "home"), (Repo, "here"), ("wsl:Ubuntu:/home/me", ""), ("wsl:Ubuntu:/home/me/site", "there")],
            workspaces.Select(workspace => (workspace.Home!, string.Join(",", workspace.Tabs.Select(tab => tab.Id)))));
        // Shown there alone: the pane works where it did, and the rule a lead's starts go by does not move with it.
        Assert.Equal(copy + @"\src", workspaces[1].Tabs[0].Panes[0].FolderKey);
        Assert.Equal(Home, Workspaces.RootFor(folders, copy));
        Assert.Equal(Repo, Workspaces.ShownRootFor(folders, copy));
    }

    /// <summary>A full workspace takes no more: a file with one over the limit is not read at the next launch.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ATabInACopyIsLeftOutOfAFullWorkspace_AndNoTabIsLost(bool copyFirst, bool homeListed)
    {
        var copy = Copy("shown-builder-11");
        var full = new SavedWorkspace(Repo, [.. Enumerable.Range(0, Workspaces.MaxTabs).Select(index => new SavedTab("r" + index, "Tab", [Pane("r" + index, Repo)]))], Home: Repo);
        var apart = new SavedWorkspace(Workspaces.ScratchId, [new("copy", "Builder", [Pane("copy", copy, Saved(copy, Repo))])], SelectedTabId: "copy");
        string[] folders = homeListed ? [Home, Repo] : [Repo];
        var (workspaces, selected) = Workspaces.Regroup(copyFirst ? [apart, full] : [full, apart], Workspaces.ScratchId, folders);

        var own = homeListed ? Home : Workspaces.ScratchId;
        Assert.Equal(own, selected);
        Assert.Equal("copy", Assert.Single(workspaces.Single(workspace => workspace.Id == own).Tabs).Id);
        Assert.Equal(full.Tabs.Select(tab => tab.Id), workspaces.Single(workspace => workspace.Id == Repo).Tabs.Select(tab => tab.Id));
        var (read, _) = Workspaces.Read(new WorkspaceLayout { Workspaces = workspaces, SelectedWorkspaceId = selected });
        Assert.Equal(65, read.Sum(workspace => workspace.Tabs.Count));

        // With room again it goes to its repository.
        full.Tabs.RemoveAt(0);
        Assert.Equal(64, Workspaces.Regroup([full, apart], Repo, folders).Workspaces.Single(workspace => workspace.Id == Repo).Tabs.Count);
    }

    /// <summary>A tab opened in a copy, its repository's workspace the one showing: the tab is in that strip before it is placed.</summary>
    [Fact]
    public void ATabOpenedInAFullWorkspaceDoesNotStayAsOneTooMany()
    {
        var copy = Copy("shown-builder-12");
        SeparateCopies.Remember(Saved(copy, Repo));
        string[] folders = [Home, Repo, @"D:\notes"];
        Assert.Equal(Repo, Place(copy, (Repo, 63)));
        Assert.Equal(Home, Place(copy, (Repo, 64)));
        Assert.Equal(Workspaces.ScratchId, Place(copy, (Repo, 64), (Home, 64)));
        Assert.Equal(@"D:\notes", Place(copy, (Repo, 64), (Home, 64), (Workspaces.ScratchId, 64)));
        Assert.Null(Place(copy, (Repo, 64), (Home, 64), (Workspaces.ScratchId, 64), (@"D:\notes", 64)));
        // The repository's own tab has no other folder to go by.
        Assert.Equal(Workspaces.ScratchId, Place(Repo, (Repo, 64)));

        string? Place(string folder, params (string Id, int Others)[] held) =>
            Workspaces.PlaceFor(folder, folders, id => held.FirstOrDefault(workspace => workspace.Id == id).Others < Workspaces.MaxTabs);
    }

    [Fact]
    public void ScratchChosenForACopyIsWhereItGoes()
    {
        var copy = Copy("shown-builder-13");
        SeparateCopies.Remember(Saved(copy, Repo));
        // Its own folder is in none that is listed, which is when the choice is offered.
        Assert.Null(Workspaces.RootFor([Repo], copy));
        Assert.Equal(Repo, Workspaces.PlaceFor(copy, [Repo], _ => true));
        Assert.Equal(Workspaces.ScratchId, Workspaces.PlaceFor(copy, [Repo], _ => true, scratch: true));
        // Full, it is not swapped for the workspace that was not chosen.
        Assert.Null(Workspaces.PlaceFor(copy, [Repo], id => id != Workspaces.ScratchId, scratch: true));
        Assert.Equal("Scratch has 64 tabs, the limit. No tab was opened.",
            Assert.Throws<InvalidOperationException>(() => Workspaces.RequirePlace(copy, [Repo], id => id != Workspaces.ScratchId, scratch: true)).Message);
    }

    /// <summary>A start asks for its place before its tab is made: refused, the tabs are as they were and the layout is read at the next launch.</summary>
    [Fact]
    public void AStartWithNoRoomAnywhereIsRefusedBeforeItsTabIsMade()
    {
        List<SavedTab> tabs = [.. Enumerable.Range(0, Workspaces.MaxTabs).Select(index => new SavedTab("s" + index, "Tab", [Pane("s" + index, @"D:\stray")]))];
        var layout = new WorkspaceLayout { Workspaces = [new(Workspaces.ScratchId, tabs)], SelectedWorkspaceId = Workspaces.ScratchId, Tabs = tabs };
        var before = JsonSerializer.Serialize(layout);

        Assert.Equal("Every workspace has 64 tabs, the limit. No tab was opened.", Assert.Throws<InvalidOperationException>(Start).Message);
        Assert.Equal(before, JsonSerializer.Serialize(layout));
        var (read, selected) = Workspaces.Read(JsonSerializer.Deserialize<WorkspaceLayout>(before)!);
        Assert.Equal((64, Workspaces.ScratchId), (Assert.Single(read).Tabs.Count, selected));

        // With one closed there is room for one, and no more.
        tabs.RemoveAt(0);
        Start();
        Assert.Throws<InvalidOperationException>(Start);
        Assert.Equal(64, Assert.Single(Workspaces.Read(layout).Workspaces).Tabs.Count);

        void Start()
        {
            var id = Workspaces.RequirePlace(@"D:\stray", [], id => layout.Workspaces!.Single(workspace => workspace.Id == id).Tabs.Count < Workspaces.MaxTabs);
            layout.Workspaces!.Single(workspace => workspace.Id == id).Tabs.Add(new("new", "Tab", [Pane("new", @"D:\stray")]));
        }
    }

    [Theory]
    [InlineData(63, 2, 1)]
    [InlineData(64, 2, 0)]
    [InlineData(65, 2, 0)]
    [InlineData(10, 2, 2)]
    [InlineData(0, 70, 64)]
    public void AsManyCopiesTabsAsFitMoveWithTheFoldersOwn(int own, int copies, int moved)
    {
        // The copies' tabs first, which take no room from the folder's own.
        var tabs = Enumerable.Range(0, copies).Select(index => "copy" + index).Concat(Enumerable.Range(0, own).Select(index => "own" + index)).ToList();
        Assert.Equal([.. tabs.Take(moved), .. tabs.Skip(copies)], Workspaces.Fitting(tabs, tab => tab.StartsWith("own", StringComparison.Ordinal)));
    }

    [Fact]
    public void TabsPastEveryLimitOfTheirOwnGoWhereThereIsRoom()
    {
        static SavedWorkspace Full(string id, string folder) => new(id, [.. Enumerable.Range(0, Workspaces.MaxTabs).Select(index => new SavedTab(id + index, "Tab", [Pane(id + index, folder)]))]);
        var (workspaces, _) = Workspaces.Regroup([Full("a", Repo), Full("b", Repo), Full("c", Repo)], "a", [Repo, @"D:\notes"]);
        Assert.Equal([(Repo, 64), (@"D:\notes", 64), (Workspaces.ScratchId, 64)], workspaces.Select(workspace => (workspace.Id, workspace.Tabs.Count)));
        Workspaces.Read(new WorkspaceLayout { Workspaces = workspaces });
    }

    [Fact]
    public void AConversationInACopyIsUnderItsRepository_AndNamedAsACopy()
    {
        var (copy, unknown) = (Copy("shown-builder-9"), Copy("shown-unknown-9"));
        SeparateCopies.Remember(Saved(copy, Repo));
        var sections = ConversationGroups.Arrange([In("a", copy + @"\src"), In("b", Repo), In("c", Home), In("d", unknown)], new HashSet<string>(), DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc,
            ConversationListing.ByFolder, roots: [Home, Repo]);
        Assert.Equal([(Home, "c,d"), (Repo, "a,b")], sections.Select(section => (section.Folder!, string.Join(",", section.Conversations.Select(item => item.SessionId).Order()))));

        Assert.Equal("Separate copy of sicterm", ConversationGroups.FolderLine(copy + @"\src", Repo));
        Assert.Equal("Separate copy", ConversationGroups.FolderLine(unknown, Home));
        Assert.Equal("src", ConversationGroups.FolderLine(copy + @"\src", copy));
        Assert.Equal("src", ConversationGroups.FolderLine(Repo + @"\src", Repo));
    }

    [Fact]
    public void AFolderFilterTakesACopyForItsRepository()
    {
        var data = Directory.CreateTempSubdirectory("sic-shown-").FullName;
        try
        {
            var (copy, there) = (Copy("shown-builder-10"), LinuxCopy("shown-builder-10"));
            SeparateCopies.Remember(Saved(copy, Repo));
            SeparateCopies.Remember(Saved(there, "/home/me/site"), Ubuntu);
            var catalog = new ConversationCatalog(Path.Combine(data, "catalog.db"));
            Conversation[] all = [In("a", copy + @"\src"), In("b", Repo), In("c", Home), In("d", Key(there))];
            foreach (var item in all) catalog.Upsert(item);

            Assert.Equal("a,b", Listed(Repo));
            Assert.Equal("c", Listed(Home));
            Assert.Equal("a", Listed(copy));
            Assert.Equal("d", Listed("wsl:Ubuntu:/home/me/site"));
            // An agent's own search goes by the folders as they are.
            Assert.Equal(["b"], catalog.Search("", folderScope: Repo).Select(item => item.SessionId));

            var tab = new SavedTab("t", "Tab", [Pane("p1", copy), Pane("p2", copy)]);
            Assert.True(TabGroups.Shown(tab, null, Repo, []));
            Assert.False(TabGroups.Shown(tab, null, Home, []));

            // A copy that is listed beside its repository is itself, whichever of the two the list is kept to.
            Assert.Equal("b", Listed(Repo, Home, Repo, copy));
            Assert.Equal("a", Listed(copy, Home, Repo, copy));
            Assert.False(TabGroups.Shown(tab, null, Repo, [], [Home, Repo, copy]));
            Assert.True(TabGroups.Shown(tab, null, Repo, [], [Home, Repo]));
            Assert.True(TabGroups.Shown(tab, null, copy, [], [Home, Repo, copy]));

            string Listed(string scope, params string[] folders)
            {
                var searched = string.Join(",", catalog.Search("", folderScope: scope, listed: folders).Select(item => item.SessionId).Order());
                Assert.Equal(searched, string.Join(",", catalog.Find(all.Select(item => item.Key), folderScope: scope, listed: folders).Select(item => item.SessionId).Order()));
                return searched;
            }
        }
        finally { Directory.Delete(data, recursive: true); }
    }

    private static Conversation In(string id, string folder) =>
        new("claude", id, "Title " + id, folder, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, @"C:\history\" + id + ".jsonl", @"C:\history", "");
}
