using System.Text;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Where a Linux bridge's socket goes, from what is found on the way there; no test looks at a real folder.</summary>
public sealed class UnixSocketPathsTests
{
    private const string Instance = Bridges.Instance;
    private const uint Me = 1000;

    /// <summary>Folders by path; what is not named is not there.</summary>
    private static Func<string, UnixEntry> Folders(params (string Path, UnixEntry Entry)[] entries)
    {
        var found = entries.ToDictionary(entry => entry.Path, entry => entry.Entry, StringComparer.Ordinal);
        return path => found.GetValueOrDefault(path, new(UnixEntryKind.Missing));
    }

    private static UnixEntry Folder(string mode = "700", uint uid = Me) => new(UnixEntryKind.Folder, uid, Convert.ToInt32(mode, 8));

    [Fact]
    public void TheRuntimeFolderIsFirst_ThenHome_AndThereIsNoThird()
    {
        var both = Folders(("/run/user/1000", Folder()), ("/home/me", Folder("755")));
        Assert.Equal("/run/user/1000/sicterm/" + Instance + "/c.sock", UnixSocketPaths.Select("/run/user/1000", "/home/me", Instance, Me, both).Socket);
        foreach (var unset in new[] { null, "", "run/user/1000", "/run/user/7" })
            Assert.Equal("/home/me/.local/state/sicterm/" + Instance + "/c.sock", UnixSocketPaths.Select(unset, "/home/me", Instance, Me, both).Socket);
        var refused = Assert.Throws<BridgeRefusedException>(() => UnixSocketPaths.Select(null, null, Instance, Me, _ => Folder()));
        Assert.Equal(BridgeReason.UnsafeSocket, refused.Reason);
        Assert.DoesNotContain(UnixSocketPaths.Candidates("/run/user/1000", "/home/me", Instance), place => place.Socket.StartsWith("/tmp", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => UnixSocketPaths.Candidates("/run/user/1000", null, "../x"));
    }

    [Fact]
    public void APathOf107BytesFits_AndOneOf108DoesNot()
    {
        Assert.True(UnixSocketPaths.Fits("/" + new string('a', 106)));
        Assert.False(UnixSocketPaths.Fits("/" + new string('a', 107)));
        // Bytes, not letters: 53 of two and the slash are 107.
        Assert.True(UnixSocketPaths.Fits("/" + new string('é', 53)));
        Assert.False(UnixSocketPaths.Fits("/" + new string('é', 53) + "a"));

        // The rest of the path is known, so a runtime folder can be made to land on the edge.
        var rest = Encoding.UTF8.GetByteCount("/sicterm/" + Instance + "/c.sock");
        string Runtime(int total) => "/" + new string('r', total - rest - 1);
        var look = (string path) => path.StartsWith("/r", StringComparison.Ordinal) && !path.Contains("sicterm") || path == "/home/me" ? Folder() : new UnixEntry(UnixEntryKind.Missing);
        Assert.Equal(107, UnixSocketPaths.Select(Runtime(107), "/home/me", Instance, Me, look).Socket.Length);
        // Too long is the next place, never the same path cut.
        Assert.StartsWith("/home/me/", UnixSocketPaths.Select(Runtime(108), "/home/me", Instance, Me, look).Socket);
        Assert.Contains("107", Assert.Throws<BridgeRefusedException>(() => UnixSocketPaths.Select(Runtime(108), null, Instance, Me, look)).Message);
    }

    [Theory]
    [InlineData("/run/user/1000", UnixEntryKind.Folder, "755", 1000u)] // the runtime folder is the user's alone
    [InlineData("/run/user/1000", UnixEntryKind.Folder, "700", 0u)]
    [InlineData("/run/user/1000", UnixEntryKind.Link, "777", 1000u)]
    [InlineData("/run/user/1000/sicterm", UnixEntryKind.Link, "777", 1000u)]
    [InlineData("/run/user/1000/sicterm", UnixEntryKind.Folder, "710", 1000u)]
    [InlineData("/run/user/1000/sicterm", UnixEntryKind.Folder, "700", 1001u)]
    [InlineData("/run/user/1000/sicterm", UnixEntryKind.File, "600", 1000u)]
    [InlineData("/run/user/1000/sicterm", UnixEntryKind.Other, "600", 1000u)]
    [InlineData("/run/user/1000/sicterm", UnixEntryKind.Unknown, "0", 0u)]
    [InlineData("/run/user/1000/sicterm/" + Instance, UnixEntryKind.Folder, "701", 1000u)]
    [InlineData("/run/user/1000/sicterm/" + Instance, UnixEntryKind.Socket, "600", 1000u)]
    public void AFolderThatIsNotPrivate_IsPassedOver(string path, UnixEntryKind kind, string mode, uint uid)
    {
        var folders = new Dictionary<string, UnixEntry>
        {
            ["/run/user/1000"] = Folder(), ["/run/user/1000/sicterm"] = Folder(), ["/run/user/1000/sicterm/" + Instance] = Folder(), ["/home/me"] = Folder("755"),
            [path] = new(kind, uid, Convert.ToInt32(mode, 8))
        };
        UnixEntry Look(string at) => folders.GetValueOrDefault(at, new(UnixEntryKind.Missing));
        Assert.StartsWith("/home/me/", UnixSocketPaths.Select("/run/user/1000", "/home/me", Instance, Me, Look).Socket);
        Assert.Contains(path, Assert.Throws<BridgeRefusedException>(() => UnixSocketPaths.Select("/run/user/1000", null, Instance, Me, Look)).Message);
    }

    [Theory]
    [InlineData("/home/me", "755", true)]
    [InlineData("/home/me", "775", false)]
    [InlineData("/home/me/.local", "755", true)]
    [InlineData("/home/me/.local", "777", false)]
    [InlineData("/home/me/.local/state", "775", false)]
    [InlineData("/home/me/.local/state/sicterm", "755", true)] // closed as it is opened (UnixFolders)
    [InlineData("/home/me/.local/state/sicterm", "775", false)]
    [InlineData("/home/me/.local/state/sicterm/" + Instance, "755", false)]
    public void UnderHome_OthersMayReadTheUsersFolders_ButWriteNone_AndNoneOfSicTerms(string path, string mode, bool used)
    {
        var folders = new Dictionary<string, UnixEntry> { ["/home/me"] = Folder("755"), ["/home/me/.local"] = Folder("755"), ["/home/me/.local/state"] = Folder("755"), ["/home/me/.local/state/sicterm"] = Folder(), [path] = Folder(mode) };
        var place = UnixSocketPaths.Candidates(null, "/home/me", Instance).Single();
        Assert.Equal(used, UnixSocketPaths.Problem(place, Me, at => folders.GetValueOrDefault(at, new(UnixEntryKind.Missing))) is null);
    }

    [Fact]
    public void ASocket_IsTrustedWhenItIsTheUsersOwnAndClosedToOthers()
    {
        Assert.Null(UnixSocketPaths.SocketProblem("s", new(UnixEntryKind.Socket, Me, 0x180), Me));
        foreach (var bad in new UnixEntry[] { new(UnixEntryKind.Socket, 0, 0x180), new(UnixEntryKind.Socket, Me, 0x1B6), new(UnixEntryKind.Link, Me, 0x180), new(UnixEntryKind.File, Me, 0x180), new(UnixEntryKind.Other, Me, 0x180), new(UnixEntryKind.Missing) })
            Assert.NotNull(UnixSocketPaths.SocketProblem("s", bad, Me));
    }

    [Fact]
    public void AnInstance_IsTheSameForOneSicTermAndHost_AndAnothersForAnyOther()
    {
        const string data = @"C:\Users\me\AppData\Local\SuperIntelligentChat", sid = "S-1-5-21-1";
        var ubuntu = HostTarget.Wsl("Ubuntu");
        var name = UnixSocketPaths.Instance(data, sid, ubuntu);
        Assert.True(UnixSocketPaths.IsInstance(name));
        Assert.Equal(name, UnixSocketPaths.Instance(data.ToUpperInvariant() + "\\", sid, ubuntu));
        Assert.Equal(4, new[] { name, UnixSocketPaths.Instance(@"C:\scratch\review", sid, ubuntu), UnixSocketPaths.Instance(data, "S-1-5-21-2", ubuntu), UnixSocketPaths.Instance(data, sid, HostTarget.Wsl("Debian")) }.Distinct().Count());
        Assert.True(UnixSocketPaths.IsSocketOf("/run/user/1000/sicterm/" + name + "/c.sock", name));
        Assert.False(UnixSocketPaths.IsSocketOf("/run/user/1000/sicterm/" + Instance + "/c.sock", name));
        Assert.False(UnixSocketPaths.IsSocketOf(null, name));
    }
}
