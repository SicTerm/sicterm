using Microsoft.Win32.SafeHandles;
using Sic.Core.Bridges;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>How SicTerm's own folders on a Linux host are made and opened, on folders kept in memory that have modes, owners and a process's mask as Linux has them.</summary>
public sealed class UnixFoldersTests
{
    private const uint Me = 1000;
    private const string Home = "/home/me", State = Home + "/.local/state/sicterm";
    private static readonly int Closed = Convert.ToInt32("700", 8);

    private sealed class Linux : IFolderCalls
    {
        public sealed class Node { public UnixEntryKind Kind = UnixEntryKind.Folder; public uint Uid = Me; public int Mode = Closed; }
        public readonly Dictionary<string, Node> Folders = new(StringComparer.Ordinal) { [Home] = new() { Mode = Convert.ToInt32("750", 8) } };
        public readonly List<string> ClosedNow = [];
        private readonly List<string> _open = [""];
        public int Mask;
        public bool CannotClose;

        public Node Add(string path, string mode = "700", uint uid = Me, UnixEntryKind kind = UnixEntryKind.Folder) => Folders[path] = new() { Kind = kind, Uid = uid, Mode = Convert.ToInt32(mode, 8) };
        public string Mode(string path) => Convert.ToString(Folders[path].Mode, 8);
        private string At(SafeFileHandle folder) => _open[(int)folder.DangerousGetHandle()];

        public (SafeFileHandle? Folder, int Error) Open(SafeFileHandle? parent, string name)
        {
            var path = parent is null ? name : name == "." ? At(parent) : At(parent) + "/" + name;
            if (!Folders.TryGetValue(path, out var node)) return (null, 2);
            if (node.Kind != UnixEntryKind.Folder) return (null, node.Kind == UnixEntryKind.Link ? 40 : 20);
            if (node.Uid == Me && (node.Mode & 0x140) != 0x140) return (null, 13);
            _open.Add(path);
            return (new(_open.Count - 1, ownsHandle: false), 0);
        }
        public int Make(SafeFileHandle parent, string name)
        {
            var path = At(parent) + "/" + name;
            if (Folders.ContainsKey(path)) return 17;
            Folders[path] = new() { Mode = Closed & ~Mask };
            return 0;
        }
        public UnixEntry Look(SafeFileHandle folder) => Look(At(folder));
        public UnixEntry Look(string path) => Folders.TryGetValue(path, out var node) ? new(node.Kind, node.Uid, node.Mode, Me, NoAccessList: true) : new(UnixEntryKind.Missing);
        public bool Close(SafeFileHandle folder)
        {
            if (CannotClose) return false;
            Folders[At(folder)].Mode = Closed;
            ClosedNow.Add(At(folder));
            return true;
        }

        public (SafeFileHandle? Folder, int Error) Hold(SafeFileHandle parent, string name)
        {
            var path = At(parent) + "/" + name;
            if (!Folders.TryGetValue(path, out var node)) return (null, 2);
            if (node.Kind != UnixEntryKind.Folder) return (null, 20);
            _open.Add(path);
            return (new(_open.Count - 1, ownsHandle: false), 0);
        }
        public bool Unlock(SafeFileHandle held) => Close(held);

        /// <summary>As .NET makes a folder with those above it: the mode is the last one's alone, and the rest have what the mask leaves of 777.</summary>
        public void AsOnceMade(string path, bool closed)
        {
            foreach (var at in path.Split('/').Select((_, index) => string.Join('/', path.Split('/')[..(index + 1)])).Where(at => at.Length > Home.Length && !Folders.ContainsKey(at)))
                Folders[at] = new() { Mode = closed && at == path ? Closed : Convert.ToInt32("777", 8) & ~Mask };
        }

        public void Open(string name, bool create = true) => UnixFolders.Open(this, UnixSocketPaths.State(Home, name), create, Me, new Lazy<uint?>(() => Me)).Dispose();
        public string Refused(string name) => Assert.Throws<BridgeRefusedException>(() => Open(name)).Message;
        public string? Problem() => UnixSocketPaths.Problem(UnixSocketPaths.State(Home, Bridges.Instance), Me, Look, new Lazy<uint?>(() => Me));
    }

    [Theory]
    [InlineData("002")]
    [InlineData("022")]
    [InlineData("077")]
    [InlineData("000")]
    public void WhicheverFolderIsAskedForFirst_AllAreTheUsersAlone(string mask)
    {
        string[] names = ["sqlite-copies", "limits", "briefs", "tasks", "worktrees", "git-hooks", Bridges.Instance];
        foreach (var first in names)
        {
            var linux = new Linux { Mask = Convert.ToInt32(mask, 8) };
            foreach (var name in names.Where(name => name != first).Prepend(first)) linux.Open(name);
            Assert.Equal(names.Length + 4, linux.Folders.Count);
            foreach (var path in linux.Folders.Keys.Where(path => path != Home)) Assert.Equal((first, path, "700"), (first, path, linux.Mode(path)));
            // They were made so: nothing had to be closed afterwards.
            Assert.Empty(linux.ClosedNow);
        }
    }

    [Theory]
    [InlineData("sqlite-copies", true)] // a history read first
    [InlineData("limits", false)] // an agent's settings first
    public void AStateFolderLeftReadable_IsClosedAndUsed_AndOneOthersCouldWriteInIsNot(string first, bool closed)
    {
        var linux = new Linux { Mask = 0x12 /* 022 */ };
        linux.AsOnceMade(State + "/" + first, closed);
        linux.AsOnceMade(State + "/git-hooks", closed: false);
        Assert.Equal(("755", closed ? "700" : "755", "755"), (linux.Mode(State), linux.Mode(State + "/" + first), linux.Mode(State + "/git-hooks")));
        // Only looked at, it is no reason to refuse, and stays as it is.
        Assert.Null(linux.Problem());
        Assert.Empty(linux.ClosedNow);
        linux.Open("briefs");
        foreach (var path in linux.Folders.Keys.Where(path => path.StartsWith(State, StringComparison.Ordinal))) Assert.Equal((path, "700"), (path, linux.Mode(path)));
        // The user's own folders above it are theirs to have as they like.
        Assert.Equal(("755", "755", "750"), (linux.Mode(Home + "/.local"), linux.Mode(Home + "/.local/state"), linux.Mode(Home)));
        Assert.DoesNotContain(linux.ClosedNow, path => !path.StartsWith(State, StringComparison.Ordinal));

        linux = new Linux { Mask = 0x02 /* 002 */ };
        linux.AsOnceMade(State + "/" + first, closed);
        Assert.Equal("775", linux.Mode(State));
        const string said = State + " is open to other users (chmod 700 closes it).";
        Assert.Equal((said, said), (linux.Problem(), linux.Refused("briefs")));
        Assert.Equal("775", linux.Mode(State));
        Assert.Empty(linux.ClosedNow);
    }

    [Fact]
    public void OnlyARealFolderOfTheUsers_ThatNobodyElseCouldWriteIn_IsClosed()
    {
        foreach (var (mode, closes) in new[] { ("755", true), ("750", true), ("711", true), ("705", true), ("2755", true), ("775", false), ("770", false), ("757", false), ("702", false), ("720", false), ("777", false), ("700", false) })
            Assert.Equal((mode, closes), (mode, UnixSocketPaths.CanClose(new(UnixEntryKind.Folder, Me, Convert.ToInt32(mode, 8)), Me)));
        Assert.False(UnixSocketPaths.CanClose(new(UnixEntryKind.Folder, 0, 0x1ED), Me));
        foreach (var kind in Enum.GetValues<UnixEntryKind>().Where(kind => kind != UnixEntryKind.Folder)) Assert.False(UnixSocketPaths.CanClose(new(kind, Me, 0x1ED), Me));
    }

    [Fact]
    public void ALinkOrAnothersFolder_IsRefusedAndLeftAsItIs()
    {
        foreach (var at in new[] { State, State + "/briefs" })
            foreach (var (kind, uid, said) in new[] { (UnixEntryKind.Link, Me, "is a link"), (UnixEntryKind.File, Me, "not a folder"), (UnixEntryKind.Folder, 0u, "belongs to user 0") })
            {
                var linux = new Linux();
                foreach (var path in new[] { Home + "/.local", Home + "/.local/state", State }) linux.Add(path);
                linux.Add(at, "755", uid, kind);
                Assert.Contains(said, linux.Refused("briefs"));
                Assert.Equal("755", linux.Mode(at));
                Assert.Empty(linux.ClosedNow);
            }
    }

    [Fact]
    public void InTheStateFolder_OnlyWhatWasOnceLeftOpenIsClosed_AndWhatCannotBeStopsNoOther()
    {
        Linux With(string name, string mode, UnixEntryKind kind = UnixEntryKind.Folder)
        {
            var linux = new Linux();
            foreach (var path in new[] { Home + "/.local", Home + "/.local/state", State }) linux.Add(path);
            linux.Add(State + "/" + name, mode, kind: kind);
            return linux;
        }
        // The briefs never were: one that is open is not SicTerm's doing.
        var briefs = With("briefs", "755");
        Assert.Contains("/briefs is open to other users", briefs.Refused("briefs"));
        Assert.Equal("755", briefs.Mode(State + "/briefs"));
        foreach (var limits in new[] { With("limits", "775"), With("limits", "777", UnixEntryKind.Link) })
        {
            var before = limits.Mode(State + "/limits");
            limits.Open("briefs");
            Assert.Equal(before, limits.Mode(State + "/limits"));
            limits.Refused("limits");
        }
        // Where a mode cannot be changed, it is refused as before.
        var stuck = With("limits", "700");
        stuck.CannotClose = true;
        stuck.Folders[State].Mode = Convert.ToInt32("755", 8);
        Assert.Contains("/sicterm is open to other users", stuck.Refused("briefs"));
        // Looked for alone, nothing is made.
        var none = new Linux();
        Assert.Throws<BridgeRefusedException>(() => none.Open("briefs", create: false));
        Assert.Single(none.Folders);
    }

    [Theory]
    [InlineData("700", "700")]
    [InlineData("755", "755")] // the folder it is in keeps others out
    [InlineData("777", "777")]
    [InlineData("0", "700")]
    [InlineData("500", "700")]
    [InlineData("77", "700")]
    public void AFolderASubAgentMayWriteIn_IsEnteredWhateverItsMode(string mode, string after)
    {
        var linux = new Linux();
        linux.Add(Home + "/p", mode);
        var home = linux.Open(null, Home).Folder!;
        UnixFolders.Enter(linux, home, "p", Home + "/p", Me).Dispose();
        Assert.Equal(after, linux.Mode(Home + "/p"));
        // As one of SicTerm's own it is taken only where it is closed to others and can be read.
        linux.Folders[Home + "/p"].Mode = Convert.ToInt32(mode, 8);
        if (mode is "700" or "500") UnixFolders.Step(linux, home, "p", Home + "/p", own: true, Me).Dispose();
        else Assert.Throws<BridgeRefusedException>(() => UnixFolders.Step(linux, home, "p", Home + "/p", own: true, Me));
    }

    [Fact]
    public void ALinkAFileOrAnothersFolder_IsNotEntered_NorItsModeChanged()
    {
        foreach (var (kind, uid, said) in new[] { (UnixEntryKind.Link, Me, "is a link, or not a folder"), (UnixEntryKind.File, Me, "is a link, or not a folder"), (UnixEntryKind.Folder, 0u, "belongs to user 0") })
        {
            var linux = new Linux();
            linux.Add(Home + "/p", "0", uid, kind);
            Assert.Contains(said, Assert.Throws<BridgeRefusedException>(() => UnixFolders.Enter(linux, linux.Open(null, Home).Folder!, "p", Home + "/p", Me)).Message);
            Assert.Equal("0", linux.Mode(Home + "/p"));
        }
        var stuck = new Linux { CannotClose = true };
        stuck.Add(Home + "/p", "0");
        Assert.Contains("closed to its own user", Assert.Throws<BridgeRefusedException>(() => UnixFolders.Enter(stuck, stuck.Open(null, Home).Folder!, "p", Home + "/p", Me)).Message);
        Assert.Throws<BridgeRefusedException>(() => UnixFolders.Enter(stuck, stuck.Open(null, Home).Folder!, "none", Home + "/none", Me));
    }

    [Fact]
    public void ASettingsFile_StaysOnlyWhereNobodyElseCouldWriteIt()
    {
        bool Keeps(string mode, uint uid = Me, UnixEntryKind kind = UnixEntryKind.File) => UnixSocketPaths.CanKeep(new(kind, uid, Convert.ToInt32(mode, 8)), Me);
        foreach (var mode in new[] { "600", "400", "644", "640", "604", "755" }) Assert.True(Keeps(mode), mode);
        foreach (var mode in new[] { "660", "620", "602", "606", "664", "666", "777" }) Assert.False(Keeps(mode), mode);
        Assert.False(Keeps("600", uid: 0));
        foreach (var kind in Enum.GetValues<UnixEntryKind>().Where(kind => kind != UnixEntryKind.File)) Assert.False(Keeps("600", kind: kind), kind.ToString());
    }

    [Fact]
    public void WithoutARuntimeFolder_TheSocketGoesInAStateFolderLeftReadable_AndTheRuntimeFoldersOwnAreHeldAsTheyWere()
    {
        var linux = new Linux { Mask = 0x12 };
        linux.AsOnceMade(State + "/sqlite-copies", closed: true);
        var place = UnixSocketPaths.Select(null, Home, Bridges.Instance, Me, linux.Look);
        Assert.Equal(State + "/" + Bridges.Instance, place.Path);
        UnixFolders.Open(linux, place, create: true, Me, null).Dispose();
        Assert.Equal(("700", "700"), (linux.Mode(State), linux.Mode(place.Path)));

        linux.Add("/run/user/1000");
        linux.Add("/run/user/1000/sicterm", "755");
        var runtime = UnixSocketPaths.Candidates("/run/user/1000", null, Bridges.Instance).Single();
        Assert.NotNull(UnixSocketPaths.Problem(runtime, Me, linux.Look));
        Assert.Throws<BridgeRefusedException>(() => UnixFolders.Open(linux, runtime, create: true, Me, null));
        Assert.Equal("755", linux.Mode("/run/user/1000/sicterm"));
    }
}
