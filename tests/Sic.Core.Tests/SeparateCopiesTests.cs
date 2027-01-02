using Sic.Core.Hosts;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SeparateCopiesTests
{
    [Fact]
    public void ACopyIsNamedForItsRepository()
    {
        var temp = Directory.CreateTempSubdirectory("sic-copies-").FullName;
        try
        {
            var copy = Path.Combine(TeamWorktrees.Root(temp), "sicterm-reviewer-ab12");
            Directory.CreateDirectory(Path.Combine(copy, "src", "App"));
            File.WriteAllText(Path.Combine(copy, ".git"), "gitdir: C:/Repos/SicTerm/.git/worktrees/sicterm-reviewer-ab12\n");
            Assert.Equal("Separate copy of SicTerm", SeparateCopies.Label(copy));
            Assert.Equal("Separate copy of SicTerm", SeparateCopies.Label(Path.Combine(copy, "src", "App") + Path.DirectorySeparatorChar));
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    [Fact]
    public void ACopyThatSaysNothingIsLookedAtOnce_AndTheOneThatMadeItIsBelieved()
    {
        var temp = Directory.CreateTempSubdirectory("sic-copies-").FullName;
        try
        {
            var copy = Path.Combine(TeamWorktrees.Root(temp), "sicterm-reviewer-cd34");
            Directory.CreateDirectory(copy);
            Assert.Equal("Separate copy", SeparateCopies.Label(copy));
            File.WriteAllText(Path.Combine(copy, ".git"), "gitdir: C:/Repos/Other/.git/worktrees/sicterm-reviewer-cd34\n");
            Assert.Equal("Separate copy", SeparateCopies.Label(copy));
            SeparateCopies.Remember(new TeamWorktree(@"C:\Repos\SicTerm\", copy, copy, "sicterm/reviewer", "0"));
            Assert.Equal("Separate copy of SicTerm", SeparateCopies.Label(copy));
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    [Fact]
    public void ACopyInADistributionIsNamedByWhoMadeIt_ByItsPathAndByItsKey()
    {
        const string copy = "/tmp/SicTerm/worktrees/site-tester-ef56";
        var key = Sic.Core.Hosts.HostPath.KeyOf(Sic.Core.Hosts.HostTarget.Wsl("Ubuntu"), copy + "/src");
        Assert.Equal("Separate copy", SeparateCopies.Label(key));
        SeparateCopies.Remember(new TeamWorktree("/home/me/site", copy, copy + "/src", "sicterm/tester", "0"), Sic.Core.Hosts.HostTarget.Wsl("Ubuntu"));
        Assert.Equal("Separate copy of site", SeparateCopies.Label(copy + "/src"));
        Assert.Equal("Separate copy of site", SeparateCopies.Label(key));
        Assert.Equal("Separate copy", SeparateCopies.Label(key.Replace("tester-ef56", "Tester-ef56", StringComparison.Ordinal)));

        // The same path in another distribution is another copy; by the path alone it is then not known which.
        var elsewhere = Sic.Core.Hosts.HostTarget.Wsl("Debian");
        Assert.Equal("Separate copy", SeparateCopies.Label(Sic.Core.Hosts.HostPath.KeyOf(elsewhere, copy)));
        SeparateCopies.Remember(new TeamWorktree("/home/me/other", copy, copy, "sicterm/tester", "0"), elsewhere);
        Assert.Equal("Separate copy of other", SeparateCopies.Label(Sic.Core.Hosts.HostPath.KeyOf(elsewhere, copy)));
        Assert.Equal("Separate copy of site", SeparateCopies.Label(key));
        Assert.Equal("Separate copy", SeparateCopies.Label(copy));
    }

    [Fact]
    public void ACopyInADistributionKeepsItsNameAfterARestart_ByItsSavedRecord()
    {
        const string copy = "/tmp/SicTerm/worktrees/garden-tester-gh78";
        var saved = System.Text.Json.JsonSerializer.Serialize(SavedWorktree.Of(new TeamWorktree("/home/me/garden", copy, copy + "/src", "sicterm/tester", "0")));
        // The window may have asked before the record was read.
        Assert.Equal("Separate copy", SeparateCopies.Label(copy));
        var host = Sic.Core.Hosts.HostTarget.Wsl("Ubuntu");
        SeparateCopies.Remember(System.Text.Json.JsonSerializer.Deserialize<SavedWorktree>(saved), host);
        Assert.Equal("Separate copy of garden", SeparateCopies.Label(copy + "/src"));
        // A record from before the name was saved, one with a name that is none, and none at all take nothing away.
        foreach (var other in new[] { new SavedWorktree(copy, "sicterm/tester"), new(copy, "sicterm/tester", ".."), new(copy, "sicterm/tester", "a/b"), new(copy, "sicterm/tester", "a\nb"), null }) SeparateCopies.Remember(other, host);
        Assert.Equal("Separate copy of garden", SeparateCopies.Label(copy));
    }

    [Theory]
    [InlineData(@"C:\Repos\SicTerm", null)]
    [InlineData(@"C:\Temp\SicTerm\worktrees", null)]
    [InlineData(@"C:\Temp\SicTerm\worktrees\", null)]
    [InlineData(@"C:\Temp\SicTerm\worktrees\a-b\src", @"C:\Temp\SicTerm\worktrees\a-b")]
    [InlineData("/tmp/SicTerm/worktrees/a-b/src", "/tmp/SicTerm/worktrees/a-b")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlyAFolderInACopyIsOne(string? directory, string? root) => Assert.Equal(root, SeparateCopies.CopyRoot(directory));

    [Fact]
    public void OnlyTheVeryFolderSicTermWasToldOf_HoldsCopies()
    {
        // Under a copy of the kind known by its name: the nearer one counts.
        const string data = @"C:\Temp\SicTerm\worktrees\dev-build-ab12\out\data", root = data + @"\worktrees";
        Assert.Equal(@"C:\Temp\SicTerm\worktrees\dev-build-ab12", SeparateCopies.CopyRoot(root + @"\site-tester-cd34\src"));
        SeparateCopies.UseRoot(root + @"\");
        Assert.Equal(root + @"\site-tester-cd34", SeparateCopies.CopyRoot(root + @"\site-tester-cd34\src\deep"));
        Assert.Equal(root + @"\site-tester-cd34", SeparateCopies.CopyRoot(root + @"\site-tester-cd34"));
        Assert.Equal(root.ToUpperInvariant() + @"\A-B", SeparateCopies.CopyRoot(root.ToUpperInvariant() + @"\A-B\"));
        Assert.Equal(root.Replace('\\', '/') + "/a-b", SeparateCopies.CopyRoot(root.Replace('\\', '/') + "/a-b/src"));

        SeparateCopies.UseRoot(@"C:\Data\Mine\worktrees");
        foreach (var other in new[] { @"C:\Data\Mine\worktrees", @"C:\Data\Mine\worktrees\", @"C:\Data\Mine\worktrees\..\x", @"C:\Data\Mine\worktrees2\a-b", @"C:\Data\Other\worktrees\a-b", @"D:\Data\Mine\worktrees\a-b", @"C:\Repos\site\.git\worktrees\a-b" })
            Assert.Null(SeparateCopies.CopyRoot(other));

        // A session in one is shown with the repository's own.
        const string copy = @"C:\Data\Mine\worktrees\site-tester-ef56";
        SeparateCopies.Remember(new TeamWorktree(@"C:\Repos\site", copy, copy, "sicterm/tester", "0"));
        Assert.Equal("Separate copy of site", SeparateCopies.Label(copy + @"\src"));
        Assert.Equal(@"C:\Repos\site\src", SeparateCopies.ShownFolder(copy + @"\src"));
    }

    [Fact]
    public void ACopyOnAWindowsDrive_IsTheSameCopyInADistribution()
    {
        const string root = @"C:\Users\Me\AppData\Local\MountedWorktrees", copy = root + @"\garden-tester-gh78";
        var (usual, custom, without) = (HostTarget.Wsl("MountUsual"), HostTarget.Wsl("MountCustom"), HostTarget.Wsl("MountNone"));
        const string there = "/mnt/c/Users/Me/AppData/Local/MountedWorktrees/garden-tester-gh78", far = "/win/c/Users/Me/AppData/Local/MountedWorktrees/garden-tester-gh78";
        SeparateCopies.UseRoot(root);
        SeparateCopies.Remember(new TeamWorktree(@"C:\Repos\garden", copy, copy, "sicterm/tester", "0"));
        try
        {
            Assert.Null(SeparateCopies.Label(HostPath.KeyOf(usual, there)));
            SeparateCopies.UseDrives([(usual, new(1000, "/home/me", Drives: "/mnt")), (custom, new(1000, "/home/me", Drives: "/win")), (without, new(1000, "/home/me"))]);
            foreach (var (host, path, repository) in new[] { (usual, there, "/mnt/c/Repos/garden"), (custom, far, "/win/c/Repos/garden") })
            {
                var key = HostPath.KeyOf(host, path + "/src/deep");
                Assert.Equal(HostPath.KeyOf(host, path), SeparateCopies.CopyRoot(key));
                // By its key, by its path alone, and in another case, as on the drive.
                foreach (var folder in new[] { key, path + "/src", HostPath.KeyOf(host, path.Replace("Users/Me", "users/me", StringComparison.Ordinal)) }) Assert.Equal("Separate copy of garden", SeparateCopies.Label(folder));
                // Shown where a session in the repository itself, in that distribution, is.
                Assert.Equal(HostPath.KeyOf(host, repository + "/src/deep"), SeparateCopies.ShownFolder(key));
                Assert.Equal(HostPath.KeyOf(host, repository), Sic.Core.State.Workspaces.ShownRootFor([@"C:\Repos\garden", HostPath.KeyOf(host, repository)], key));
            }
            // One has its drives elsewhere, or none; and the folder of worktrees is no copy itself.
            foreach (var folder in new[] { HostPath.KeyOf(usual, far), HostPath.KeyOf(custom, there), HostPath.KeyOf(without, there), HostPath.KeyOf(usual, "/mnt/c/Users/Me/AppData/Local/MountedWorktrees"), HostPath.KeyOf(usual, "/mnt/c/Repos/garden"), HostPath.KeyOf(usual, "/home/me") })
                Assert.Equal((null, null, folder), (SeparateCopies.CopyRoot(folder), SeparateCopies.Label(folder), SeparateCopies.ShownFolder(folder)));
            // One the distribution made is remembered there by either name.
            SeparateCopies.Remember(new TeamWorktree("/mnt/c/Repos/pond", there[..^4] + "ij90", there[..^4] + "ij90", "sicterm/tester", "0"), usual);
            Assert.Equal("Separate copy of pond", SeparateCopies.Label(copy[..^4] + "ij90"));
            Assert.Equal(HostPath.KeyOf(usual, "/mnt/c/Repos/pond"), SeparateCopies.ShownFolder(HostPath.KeyOf(usual, there[..^4] + "ij90")));
        }
        finally { SeparateCopies.UseDrives([]); }
    }

    [Fact]
    public void ANewSessionInADistribution_BesideACopyOfThisPCs_LooksAtTheCopyToo()
    {
        var temp = Directory.CreateTempSubdirectory("sic-mount-").FullName;
        var host = HostTarget.Wsl("MountNew");
        string There(string folder) => "/mnt/" + char.ToLowerInvariant(folder[0]) + folder[2..].Replace('\\', '/');
        try
        {
            var (repo, copy) = (Path.Combine(temp, "garden"), Path.Combine(TeamWorktrees.Root(temp), "garden-tester-kl12"));
            SeparateCopies.Remember(new TeamWorktree(repo, copy, copy, "sicterm/tester", "0"));
            SeparateCopies.UseDrives([(host, new(1000, "/home/me", Drives: "/mnt"))]);
            string? Offered() => Sic.Core.State.Workspaces.NewSessionFolder(new("a", "claude", "Pane", There(copy), "/home/me/.claude", Host: host), host, [], Path.Combine(temp, "data"), temp);
            Assert.Equal(There(repo), Offered());
            // Another folder is at its path now.
            Directory.CreateDirectory(copy);
            Assert.Equal(There(copy), Offered());
        }
        finally { SeparateCopies.UseDrives([]); Directory.Delete(temp, recursive: true); }
    }

    [Theory]
    [InlineData("gitdir: C:/Repos/sicterm/.git/worktrees/x", "sicterm")]
    [InlineData("gitdir: /home/me/site/.git/worktrees/x\n", "site")]
    [InlineData("gitdir: C:/Repos/tools.git/worktrees/x", "tools")]
    [InlineData("gitdir: C:/Repos/sicterm/.git", null)]
    [InlineData("gitdir: ../../../Repos/sicterm/.git/worktrees/x", "sicterm")]
    [InlineData("gitdir: ../.git/worktrees/x", null)]
    [InlineData("gitdir: C:/.git/worktrees/x", null)]
    [InlineData("gitdir: D:/Private/git-store/worktrees/x", null)]
    [InlineData("something else", null)]
    [InlineData("", null)]
    public void TheRepositoryIsReadFromTheCopy(string file, string? expected) => Assert.Equal(expected, SeparateCopies.RepositoryIn(file));

    [Fact]
    public void ACopyOnAnotherHostIsNotReadFor() => Assert.Equal("Separate copy", SeparateCopies.Label("/tmp/SicTerm/worktrees/a-b"));

    [Theory]
    [InlineData(@"\/server/share/SicTerm/worktrees/x")]
    [InlineData(@"//server/share/SicTerm/worktrees/x")]
    [InlineData(@"\\server\share\SicTerm\worktrees\x")]
    [InlineData(@"/\server\share\SicTerm\worktrees\x")]
    [InlineData(@"\\?\UNC\server\share\SicTerm\worktrees\x")]
    public void ACopyOnAShare_IsNeverReadFor_HoweverItsSeparatorsAreWritten(string copy)
    {
        Assert.Null(SeparateCopies.LocalRoot(copy));
        Assert.Equal("Separate copy", SeparateCopies.Label(copy));
    }

    [Fact]
    public void ACopyOnADriveLetterThatStandsForAShare_IsNeverReadFor()
    {
        var temp = Directory.CreateTempSubdirectory("sic-copies-").FullName;
        var asked = new List<char>();
        try
        {
            var copy = Path.Combine(TeamWorktrees.Root(temp), "mapped-reviewer-kl12");
            Directory.CreateDirectory(copy);
            File.WriteAllText(Path.Combine(copy, ".git"), "gitdir: C:/Repos/Mapped/.git/worktrees/x\n");
            WindowsFolders.Drives = letter => { asked.Add(letter); return DriveType.Network; };
            Assert.Null(SeparateCopies.LocalRoot(copy));
            Assert.Equal("Separate copy", SeparateCopies.Label(copy));
            Assert.Equal(char.ToUpperInvariant(temp[0]), asked[0]);
            WindowsFolders.Drives = null;
            Assert.Equal(copy, SeparateCopies.LocalRoot(copy));
        }
        finally { WindowsFolders.Drives = null; Directory.Delete(temp, recursive: true); }
    }

    [Fact]
    public void ACopyBehindALink_OrWhoseGitFileIsOne_IsNotReadFor()
    {
        var temp = Directory.CreateTempSubdirectory("sic-copies-").FullName;
        var link = Path.Combine(temp, "link");
        try
        {
            // The link is above SicTerm's own folder, and the copy itself a plain one.
            var real = Directory.CreateDirectory(Path.Combine(temp, "real")).FullName;
            var behind = Directory.CreateDirectory(Path.Combine(TeamWorktrees.Root(real), "behind-reviewer-mn34")).FullName;
            File.WriteAllText(Path.Combine(behind, ".git"), "gitdir: C:/Repos/Behind/.git/worktrees/x\n");
            TeamWorktreesTests.Link(link, real);
            var through = Path.Combine(TeamWorktrees.Root(link), "behind-reviewer-mn34");
            Assert.True(File.Exists(Path.Combine(through, ".git")));
            Assert.Null(SeparateCopies.LocalRoot(through));
            Assert.Equal("Separate copy", SeparateCopies.Label(through));
            Assert.Equal("Separate copy of Behind", SeparateCopies.Label(behind));

            var linked = Directory.CreateDirectory(Path.Combine(TeamWorktrees.Root(temp), "file-reviewer-op56")).FullName;
            // A link to a file takes a right a test may not have.
            try { File.CreateSymbolicLink(Path.Combine(linked, ".git"), Path.Combine(behind, ".git")); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException) { return; }
            Assert.StartsWith("gitdir:", File.ReadAllText(Path.Combine(linked, ".git")));
            Assert.Equal(linked, SeparateCopies.LocalRoot(linked));
            Assert.Equal("Separate copy", SeparateCopies.Label(linked));
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); Directory.Delete(temp, recursive: true); }
    }

    [Fact]
    public void ACopyThatIsALink_OrWhoseGitFileIsTooLong_IsNotReadFor()
    {
        var temp = Directory.CreateTempSubdirectory("sic-copies-").FullName;
        try
        {
            var real = Path.Combine(temp, "real");
            Directory.CreateDirectory(real);
            File.WriteAllText(Path.Combine(real, ".git"), "gitdir: C:/Repos/Linked/.git/worktrees/x\n");
            var copy = Path.Combine(TeamWorktrees.Root(temp), "linked-reviewer-ef56");
            Directory.CreateDirectory(TeamWorktrees.Root(temp));
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (var word in new[] { "/c", "mklink", "/J", copy, real }) start.ArgumentList.Add(word);
            using (var process = System.Diagnostics.Process.Start(start)!) { process.StandardOutput.ReadToEnd(); process.WaitForExit(); }
            Assert.Null(SeparateCopies.LocalRoot(copy));
            Assert.Equal("Separate copy", SeparateCopies.Label(copy));
            Directory.Delete(copy);

            var long_ = Path.Combine(TeamWorktrees.Root(temp), "long-reviewer-gh78");
            Directory.CreateDirectory(long_);
            File.WriteAllText(Path.Combine(long_, ".git"), "gitdir: C:/Repos/Long/.git/worktrees/x\n" + new string(' ', SeparateCopies.MostGitFileBytes));
            Assert.Equal(long_, SeparateCopies.LocalRoot(long_));
            Assert.Equal("Separate copy", SeparateCopies.Label(long_));
            var short_ = Path.Combine(TeamWorktrees.Root(temp), "short-reviewer-ij90");
            Directory.CreateDirectory(short_);
            File.WriteAllText(Path.Combine(short_, ".git"), "gitdir: C:/Repos/Short/.git/worktrees/x\n");
            Assert.Equal("Separate copy of Short", SeparateCopies.Label(short_));
        }
        finally { Directory.Delete(temp, recursive: true); }
    }
}
