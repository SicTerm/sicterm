using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class RecentWorkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
    private static Conversation Saved(string id, int hoursAgo, string agent = "claude") =>
        new(agent, id, "About " + id, @"C:\Demo", Now.AddDays(-9), Now.AddHours(-hoursAgo), @"C:\Demo\" + id, @"C:\Demo\home", "");

    [Fact]
    public void TheLastThreeAreListed_AndNoMoreAreReadThanThatTakes()
    {
        static IEnumerable<Conversation> Newest()
        {
            foreach (var id in new[] { "a", "a", "b", "c" }) yield return Saved(id, 1);
            throw new InvalidOperationException("One more was read.");
        }
        Assert.Equal(["a", "b", "c"], RecentWork.Choose(Newest(), []).Select(item => item.SessionId));
    }

    [Fact]
    public void ManyRemovedOnesHideNoOlderOneThatIsThere()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-recent-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var catalog = new ConversationCatalog(Path.Combine(root, "catalog.db"));
            var gone = Enumerable.Range(0, 120).Select(at => Saved("gone" + at, 1)).ToList();
            foreach (var item in gone.Append(Saved("x", 20)).Append(Saved("off", 21, "grok")).Append(Saved("y", 30)).Append(Saved("z", 40)).Append(Saved("late", 50))) catalog.Upsert(item);
            // Pinned ones, which stay in the catalog, marked as gone from their agent.
            catalog.ApplyScan("claude", @"C:\Demo\home", HistoryScan.Complete((id, _) => !id.Contains("gone", StringComparison.Ordinal)), Now, key => key.Contains("gone", StringComparison.Ordinal));
            Assert.Equal(120, catalog.Search("", limit: 500).Count(item => item.RemovedInAgent));
            var chosen = RecentWork.Choose(catalog.Newest(["grok"], new Dictionary<string, string> { ["claude:x"] = "Named" }), []);
            Assert.Equal(["x", "y", "z"], chosen.Select(item => item.SessionId));
            Assert.Equal("Named", chosen[0].Title);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ASessionWhoseHostIsOffOrWhoseFolderIsGoneGivesItsPlaceToTheNext()
    {
        var (ubuntu, debian) = (HostTarget.Wsl("Ubuntu"), HostTarget.Wsl("Debian"));
        var there = Saved("there", 1) with { HistoryDirectory = HostPath.KeyOf(ubuntu, "/home/ann/.claude"), WorkingDirectory = HostPath.KeyOf(ubuntu, "/home/ann/app") };
        var off = there with { SessionId = "off", HistoryDirectory = HostPath.KeyOf(debian, "/home/ann/.claude") };
        Assert.True(RecentWork.HostIsOn(there, [ubuntu]));
        Assert.True(RecentWork.HostIsOn(Saved("local", 1), []));
        Assert.False(RecentWork.HostIsOn(off, [ubuntu]));
        Assert.False(RecentWork.HostIsOn(there, []));
        Assert.False(RecentWork.HostIsOn(there with { HistoryDirectory = "wsl:" }, [ubuntu]));
        Assert.Equal(["there", "a"], RecentWork.Choose([off, there, Saved("a", 3)], [], opens: item => RecentWork.HostIsOn(item, [ubuntu])).Select(item => item.SessionId));

        var finder = new FolderFinder(path => path == @"C:\Here");
        async Task<bool> Gone(string? folder) => await RecentWork.FolderGoneAsync(folder, finder, TimeSpan.FromSeconds(10));
        Assert.True(await Gone(@"C:\Gone"));
        // Not known, elsewhere, and not answering: none of them is known to be gone.
        foreach (var folder in new[] { @"C:\Here", null, "", there.WorkingDirectory }) Assert.False(await Gone(folder));
        using var never = new ManualResetEventSlim();
        Assert.False(await RecentWork.FolderGoneAsync(@"\\gone\share", new FolderFinder(_ => never.Wait(TimeSpan.FromSeconds(5))), TimeSpan.FromMilliseconds(50)));
        never.Set();
    }

    [Theory]
    [InlineData(@"\\server\share\repo")]
    [InlineData(@"\/server/share/repo")]
    [InlineData(@"//server/share/repo")]
    [InlineData(@"/\server\share\repo")]
    [InlineData(@"\\?\UNC\server\share\repo")]
    [InlineData(@"\\.\pipe\repo")]
    public async Task AFolderOnAShare_IsNeverLookedAt(string folder)
    {
        var asked = new List<string>();
        var finder = new FolderFinder(path => { lock (asked) asked.Add(path); return false; });
        Assert.False(RecentWork.CanProbe(folder));
        Assert.False(await RecentWork.FolderGoneAsync(folder, finder, TimeSpan.FromSeconds(10)));
        Assert.Empty(asked);
        // A folder of this PC's own is looked at as before.
        Assert.True(RecentWork.CanProbe(@"C:\Projects\Demo"));
        Assert.True(await RecentWork.FolderGoneAsync(@"C:\Projects\Demo", finder, TimeSpan.FromSeconds(10)));
        Assert.Single(asked);
    }

    /// <summary>A link on this PC may lead to a share or into a distribution, which looking at the folder would reach.</summary>
    [Fact]
    public async Task AFolderBehindALink_IsNeverLookedAt_AndItsSessionStaysListed()
    {
        var root = Directory.CreateTempSubdirectory("sic-recent-").FullName;
        var link = Path.Combine(root, "link");
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(root, "real", "repo")).FullName;
            TeamWorktreesTests.Link(link, Path.Combine(root, "real"));
            var asked = new List<string>();
            var finder = new FolderFinder(path => { lock (asked) asked.Add(path); return Directory.Exists(path); });
            foreach (var folder in new[] { link, Path.Combine(link, "repo"), Path.Combine(link, "gone"), Path.Combine(link, "gone").Replace('\\', '/') })
                Assert.False(await RecentWork.FolderGoneAsync(folder, finder, TimeSpan.FromSeconds(10)));
            Assert.Empty(asked);
            // The same folders by a way without one are.
            Assert.False(await RecentWork.FolderGoneAsync(real, finder, TimeSpan.FromSeconds(10)));
            Assert.True(await RecentWork.FolderGoneAsync(Path.Combine(root, "real", "gone"), finder, TimeSpan.FromSeconds(10)));
            Assert.Equal([real, Path.Combine(root, "real", "gone")], asked);
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task AFolderOnADriveLetterThatStandsForAShare_IsNeverLookedAt()
    {
        var asked = new List<string>();
        var finder = new FolderFinder(path => { lock (asked) asked.Add(path); return false; });
        try
        {
            WindowsFolders.Drives = letter => letter == 'X' ? DriveType.Network : DriveType.Fixed;
            foreach (var folder in new[] { @"X:\repo", "x:/repo", @"x:\" })
            {
                Assert.True(WindowsFolders.IsNetwork(folder));
                Assert.False(RecentWork.CanProbe(folder));
                Assert.False(await RecentWork.FolderGoneAsync(folder, finder, TimeSpan.FromSeconds(10)));
            }
            Assert.Empty(asked);
            Assert.False(WindowsFolders.IsNetwork(@"C:\repo"));
            Assert.True(RecentWork.CanProbe(@"C:\repo"));
            // No drive's: a path of another system, a relative one, another host's.
            foreach (var other in new[] { "/x/repo", "x", "wsl:Ubuntu:/x", "" }) Assert.False(WindowsFolders.IsNetwork(other));
        }
        finally { WindowsFolders.Drives = null; }
    }

    [Fact]
    public void OneOpenOneRemovedAndOneOfAnAgentThatIsOffGiveTheirPlaceToTheNext()
    {
        var saved = new[] { Saved("open", 1), Saved("removed", 2) with { RemovedAt = Now }, Saved("off", 3, "grok"), Saved("x", 4), Saved("y", 5), Saved("z", 6), Saved("late", 7) };
        Assert.Equal(["x", "y", "z"], RecentWork.Choose(saved, ["claude:open"], ["grok"]).Select(item => item.SessionId));
        Assert.Empty(RecentWork.Choose([], []));
    }

    [Fact]
    public void ASessionThatMovedSinceItWasListedOpensWhereItIsNow()
    {
        var listed = Saved("a", 2) with { Title = "Named here" };
        var saved = Saved("a", 1) with { WorkingDirectory = @"D:\Moved\Demo", TitleFromPrompt = true };
        var opened = RecentWork.AsSaved(listed, saved)!;
        Assert.Equal((@"D:\Moved\Demo", "Named here", false), (opened.WorkingDirectory, opened.Title, opened.TitleFromPrompt));
        Assert.Null(RecentWork.AsSaved(listed, null));
        Assert.Null(RecentWork.AsSaved(listed, saved with { RemovedAt = Now }));
    }

    [Fact]
    public void HiddenTitlesSayNoMoreThanWhoseSessionItIs()
    {
        Assert.Equal("Fix the login page", RecentWork.Title("Fix the login page", "Codex", hidden: false));
        Assert.Equal("Codex session", RecentWork.Title("Fix the login page", "Codex", hidden: true));
        Assert.Equal("Codex session", RecentWork.Title(" ", "Codex", hidden: false));
    }

    [Fact]
    public void TheListIsOnWithItsTitles_AndDotsBlink_UntilToldOtherwise()
    {
        var usual = new AppPreferences();
        Assert.True(usual.ShowRecentWork);
        Assert.False(usual.HideRecentTitles);
        Assert.False(usual.SteadyDots);
    }
}
