using System.Text.Json;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class HostPathTests
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu-24.04"), Devbox = HostTarget.Ssh("devbox");

    [Theory]
    [InlineData(@"C:\Work\App", @"C:\Work\App")]
    [InlineData(@"C:/Work/App/", @"C:\Work\App")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"\\server\share\app", @"\\server\share\app")]
    // The network path of a distribution is a Windows path like any other: nothing is read into it.
    [InlineData(@"\\wsl.localhost\Ubuntu\home", @"\\wsl.localhost\Ubuntu\home")]
    public void LocalKeys_ArePlainWindowsPaths(string path, string key)
    {
        Assert.True(HostPath.TryParse(path, out var read));
        Assert.True(read.Host.IsLocal);
        Assert.Equal(key, read.Key);
        Assert.False(HostPath.IsHostKey(path));
        Assert.Equal(path, HostPath.KeyOf(null, path));
        Assert.Equal(path, HostPath.KeyOf(HostTarget.Local, path));
    }

    [Theory]
    [InlineData("/home/me/app", "/home/me/app")]
    [InlineData("/home//me/./app/", "/home/me/app")]
    [InlineData("/home/me/../you", "/home/you")]
    [InlineData("/../..", "/")]
    [InlineData("/", "/")]
    [InlineData("/home/me/a b:c\\d", "/home/me/a b:c\\d")]
    public void OtherHostsKeys_AreTheHostAndItsOwnPath(string path, string normal)
    {
        foreach (var host in new[] { Ubuntu, Devbox, HostTarget.Wsl("a:b c") })
        {
            var made = HostPath.Create(host, path);
            Assert.Equal(host + ":" + normal, made.Key);
            Assert.True(HostPath.TryParse(made.Key, out var read));
            Assert.Equal(made, read);
            Assert.Equal((host, normal), (read.Host, read.Path));
            Assert.True(HostPath.TrySplit(made.Key, out var on, out var own));
            Assert.Equal((host, normal), (on!, own));
            Assert.Equal(made.Key, HostPath.KeyOf(host, path));
            // A key given again stays; one of another host is no path here.
            Assert.Equal(made.Key, HostPath.KeyOf(host, made.Key));
            Assert.Equal("", HostPath.KeyOf(HostTarget.Wsl("Debian"), made.Key));
        }
    }

    [Theory]
    [InlineData("home/me")]
    [InlineData(@"C:\Work")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("/a\nb")]
    [InlineData("/a\0")]
    public void OtherHosts_TakeOnlyAbsolutePaths(string? path)
    {
        Assert.False(HostPath.TryCreate(Ubuntu, path, out _));
        Assert.Equal("", HostPath.KeyOf(Ubuntu, path));
    }

    [Fact]
    public void Comparison_IsEachHostsOwn()
    {
        Assert.Equal(HostPath.Create(null, @"C:\Work\App"), HostPath.Create(null, @"c:\work\app"));
        Assert.NotEqual(HostPath.Create(Ubuntu, "/home/me/App"), HostPath.Create(Ubuntu, "/home/me/app"));
        Assert.NotEqual(HostPath.Create(Ubuntu, "/srv"), HostPath.Create(Devbox, "/srv"));
        Assert.NotEqual(HostPath.Create(Ubuntu, "/srv"), HostPath.Create(HostTarget.Wsl("Debian"), "/srv"));
        Assert.Equal(HostPath.Create(HostTarget.Wsl("ubuntu"), "/srv"), HostPath.Create(HostTarget.Wsl("Ubuntu"), "/srv"));
    }

    [Fact]
    public void Holds_CountsWholeNames_OnOneHost()
    {
        var home = HostPath.Create(Ubuntu, "/home/me");
        Assert.True(home.Holds(home));
        Assert.True(home.Holds(HostPath.Create(Ubuntu, "/home/me/app")));
        Assert.False(home.Holds(HostPath.Create(Ubuntu, "/home/me2")));
        Assert.False(home.Holds(HostPath.Create(Ubuntu, "/home/Me/app")));
        Assert.False(home.Holds(HostPath.Create(Ubuntu, "/home/me/../you")));
        Assert.False(home.Holds(HostPath.Create(Devbox, "/home/me/app")));
        Assert.True(HostPath.Create(Ubuntu, "/").Holds(home));
        Assert.Equal("app/src", home.Under(HostPath.Create(Ubuntu, "/home/me/app/src")));
        Assert.Equal("home/me", HostPath.Create(Ubuntu, "/").Under(home));
        Assert.Equal("app", HostPath.Create(Ubuntu, "/home/me/app").Leaf);
    }

    [Fact]
    public void KeyComparer_FollowsTheHost_AndHashesAlike()
    {
        var comparer = FolderKeyComparer.Instance;
        void Same(string first, string second)
        {
            Assert.True(comparer.Equals(first, second));
            Assert.Equal(comparer.GetHashCode(first), comparer.GetHashCode(second));
            Assert.Equal(0, comparer.Compare(first, second));
        }
        void Differ(string first, string second)
        {
            Assert.False(comparer.Equals(first, second));
            Assert.NotEqual(0, comparer.Compare(first, second));
        }
        Same(@"C:\Work", @"c:\WORK");
        Same("wsl:Ubuntu:/home/me", "wsl:ubuntu:/home/me");
        Same(@"root:C:\Work", @"ROOT:c:\work");
        Same("folder:wsl:Ubuntu:/a", "folder:wsl:ubuntu:/a");
        Differ("wsl:Ubuntu:/home/me", "wsl:Ubuntu:/home/Me");
        Differ("folder:wsl:Ubuntu:/a", "folder:wsl:Ubuntu:/A");
        Differ("claude|wsl:Ubuntu:/a", "codex|wsl:Ubuntu:/a");
        Differ("ssh:dev:/a", "ssh:Dev:/a");
        Differ("wsl:dev:/a", "ssh:dev:/a");
    }

    [Fact]
    public void Json_IsTheKey()
    {
        var path = HostPath.Create(Ubuntu, "/home/me/app");
        Assert.Equal("\"wsl:Ubuntu-24.04:/home/me/app\"", JsonSerializer.Serialize(path));
        Assert.Equal(path, JsonSerializer.Deserialize<HostPath>(JsonSerializer.Serialize(path)));
        Assert.Equal(@"C:\Work", JsonSerializer.Deserialize<HostPath>("\"C:\\\\Work\"")!.Key);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<HostPath>("\"\""));
    }

    [Fact]
    public void WslShares_ConvertBothWays_ForDisplayAndImport()
    {
        var path = HostPath.Create(Ubuntu, "/home/me/my app");
        Assert.Equal(@"\\wsl.localhost\Ubuntu-24.04\home\me\my app", WslShares.ToWindows(path));
        foreach (var share in new[] { @"\\wsl.localhost\Ubuntu-24.04\home\me\my app", @"\\WSL$\Ubuntu-24.04\home\me\my app\", "//wsl.localhost/Ubuntu-24.04/home/me/my app" })
        {
            Assert.True(WslShares.TryFromWindows(share, out var read));
            Assert.Equal(path, read);
        }
        Assert.True(WslShares.TryFromWindows(@"\\wsl$\Ubuntu", out var root));
        Assert.Equal("wsl:Ubuntu:/", root.Key);
        Assert.Null(WslShares.ToWindows(HostPath.Create(Devbox, "/srv")));
        Assert.Null(WslShares.ToWindows(HostPath.Create(Ubuntu, "/a:b")));
        Assert.False(WslShares.TryFromWindows(@"\\server\share", out _));
        Assert.False(WslShares.TryFromWindows(@"C:\Work", out _));
        Assert.False(WslShares.TryFromWindows(@"\\wsl.localhost\", out _));
    }

    [Fact]
    public void FolderLists_KeepLinuxFoldersApartByCase_AndWindowsOnesTogether()
    {
        Assert.True(PinnedFolders.Same(@"C:\Work\App", "c:/work/app/"));
        Assert.True(PinnedFolders.Same("wsl:Ubuntu:/a/b", "wsl:ubuntu:/a/b/"));
        Assert.False(PinnedFolders.Same("wsl:Ubuntu:/a/B", "wsl:Ubuntu:/a/b"));
        Assert.True(FolderIdentity.Same(HostTarget.Wsl("Ubuntu"), "/a/b", "/a//b"));
        Assert.False(FolderIdentity.Same(HostTarget.Wsl("Ubuntu"), "/a/B", "/a/b"));

        string[] listed = [@"C:\Work", "wsl:Ubuntu:/home/me", "wsl:Ubuntu:/home/me/App", "ssh:devbox:/home/me"];
        Assert.Equal(@"C:\Work", Workspaces.RootFor(listed, @"c:\work\deeper"));
        Assert.Equal("wsl:Ubuntu:/home/me/App", Workspaces.RootFor(listed, "wsl:Ubuntu:/home/me/App/src"));
        Assert.Equal("wsl:Ubuntu:/home/me", Workspaces.RootFor(listed, "wsl:Ubuntu:/home/me/app/src"));
        Assert.Equal("ssh:devbox:/home/me", Workspaces.RootFor(listed, "ssh:devbox:/home/me/x"));
        Assert.Null(Workspaces.RootFor(listed, "wsl:Debian:/home/me"));
        Assert.Null(Workspaces.RootFor(listed, "/home/me"));
    }
}
