using System.Text;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Which group is one user's alone, by the account files, and what it may do. The installer's shell is asked the same of the same files (<see cref="WslHelperGroupTests"/>).</summary>
public sealed class UnixUserGroupTests
{
    private const uint Me = 1000;
    private const string Root = "root:x:0:0:root:/root:/bin/bash\n", Own = "me:x:{me}:5000:Me,,,:/home/me:/bin/bash\n", Another = "bob:x:1001:1001::/home/bob:/bin/sh\n";
    private const string Sets = "root:x:0:\nadm:x:4:syslog,me\n", Mine = "me:x:5000:\n", Bobs = "bob:x:1001:me\n";

    /// <summary>What is particular, <c>/etc/passwd</c> and <c>/etc/group</c> (null for one that is not there), and whether 5000 is the user's own group.</summary>
    internal static readonly (string What, string? Accounts, string? Groups, bool Is)[] Cases =
    [
        ("a private group", Root + Own + Another, Sets + Mine + Bobs, true),
        ("the user listed in it", Root + Own + Another, Sets + "me:x:5000:me\n" + Bobs, true),
        ("remarks, empty lines and no last line end", "# accounts\n\n" + Root + Own.TrimEnd(), "# groups\n\n" + Sets + Mine.TrimEnd(), true),
        ("another member", Root + Own + Another, Sets + "me:x:5000:bob\n" + Bobs, false),
        ("another member beside the user", Root + Own + Another, Sets + "me:x:5000:me,bob\n" + Bobs, false),
        ("a list that is not one", Root + Own, Sets + "me:x:5000:me,\n", false),
        ("another account with the same primary group", Root + Own + "bob:x:1001:5000::/home/bob:/bin/sh\n", Sets + Mine, false),
        ("the same, listed first", "bob:x:1001:5000::/home/bob:/bin/sh\n" + Root + Own, Sets + Mine, false),
        ("a second account of the same number", Root + Own + "alias:x:{me}:5000::/home/me:/bin/sh\n", Sets + Mine, false),
        ("a group by another name", Root + Own, Sets + "users:x:5000:\n", false),
        ("a name that only begins the same", Root + Own, Sets + "me2:x:5000:\n", false),
        ("a second name for the group", Root + Own, Sets + Mine + "staff:x:5000:bob\n", false),
        ("another primary group", Root + "me:x:{me}:100::/home/me:/bin/sh\n", Sets + "users:x:100:\n" + Mine, false),
        ("a group that is not there", Root + Own, Sets, false),
        ("a user who is not there", Root + Another, Sets + Mine + Bobs, false),
        ("no accounts", null, Sets + Mine, false),
        ("no groups", Root + Own, null, false),
        ("empty accounts", "", Sets + Mine, false),
        ("empty groups", Root + Own, "", false),
        ("an account with a field too few", Root + Own + "bob:x:1001:5000:/home/bob:/bin/sh\n", Sets + Mine, false),
        ("an account with a field too many", Root + Own + "bob:x:1001:1001:::/home/bob:/bin/sh\n", Sets + Mine, false),
        ("an account without a number", Root + Own + "bob:x:1001:::/home/bob:/bin/sh\n", Sets + Mine, false),
        ("a number written another way", Root + Own + "bob:x:1001:05000::/home/bob:/bin/sh\n", Sets + Mine, false),
        ("accounts kept elsewhere too", Root + Own + "+::::::\n", Sets + Mine, false),
        ("groups kept elsewhere too", Root + Own, Sets + Mine + "+:::\n", false),
        ("a group with a field too few", Root + Own, Sets + Mine + "staff:x\n", false),
        ("a group with a field too many", Root + Own, Sets + "me:x:5000::\n", false),
        ("line ends of Windows'", Root + Own, Sets + "me:x:5000:\r\n", false)
    ];

    private static string? For(string? text) => text?.Replace("{me}", Me.ToString(), StringComparison.Ordinal);

    [Fact]
    public void AGroupIsTheUsersOwn_OnlyWhenTheAccountFilesSaySoForCertain()
    {
        foreach (var (what, accounts, groups, own) in Cases) Assert.Equal((what, own ? 5000u : null), (what, UnixUserGroup.Of(For(accounts), For(groups), Me)));
    }

    private sealed class Files(string? accounts, string? groups) : IPlainFiles
    {
        public List<string> Read { get; } = [];
        private string? Of(string path) => path == "/etc/passwd" ? accounts : path == "/etc/group" ? groups : null;
        public UnixEntryKind Look(string path) => Of(path) is null ? UnixEntryKind.Missing : UnixEntryKind.File;
        public (Stream Content, UnixEntryKind Kind)? Open(string path) { Read.Add(path); return (new MemoryStream(Encoding.UTF8.GetBytes(Of(path)!)), UnixEntryKind.File); }
    }

    private static Files Private() => new(For(Root + Own + Another), Sets + Mine + Bobs);
    private static UnixEntry Folder(string mode, uint uid = Me, uint? gid = 5000, bool plain = true) => new(UnixEntryKind.Folder, uid, Convert.ToInt32(mode, 8), gid, plain);

    [Theory]
    [InlineData("775", true)]
    [InlineData("2775", true)]
    [InlineData("770", true)]
    [InlineData("720", true)]
    [InlineData("777", false)]
    [InlineData("757", false)]
    [InlineData("772", false)]
    public void TheUsersOwnGroupMayWriteInAFolderAboveSicTerms_AndEveryoneNever(string mode, bool used) =>
        Assert.Equal(used, UnixSocketPaths.Unsafe("/home/me", Folder(mode), Me, own: false, required: true, UnixUserGroup.Find(Private(), Me)) is null);

    [Fact]
    public void GroupWriteStaysRefused_ForAnyOtherFolder()
    {
        string? Problem(UnixEntry entry, bool own = false, Files? files = null) => UnixSocketPaths.Unsafe("/home/me/.local", entry, Me, own, required: true, UnixUserGroup.Find(files ?? Private(), Me));
        Assert.Null(Problem(Folder("775")));
        const string said = "/home/me/.local can be written by other users (chmod go-w stops that).";
        Assert.Equal(said, Problem(Folder("775", gid: 1001)));
        Assert.Equal(said, Problem(Folder("775", gid: null)));
        // With an access list, or one that could not be looked for, the group's bits may be somebody else's.
        Assert.Equal(said, Problem(Folder("775", plain: false)));
        Assert.Null(Problem(Folder("755", plain: false)));
        Assert.Equal(said, Problem(Folder("775"), files: new(null, null)));
        Assert.Equal(said, UnixSocketPaths.Unsafe("/home/me/.local", Folder("775"), Me, own: false, required: true, privateGroup: null));
        // SicTerm's own are closed to the group too, whosever it is; and another's folder or a link is what it was.
        foreach (var mode in new[] { "770", "750", "710", "775" }) Assert.Contains("chmod 700", Problem(Folder(mode), own: true));
        Assert.Contains("belongs to user 0", Problem(Folder("775", uid: 0)));
        Assert.Contains("is a link", Problem(new(UnixEntryKind.Link, Me, 0x1FF, 5000, true)));
        // A socket is as it was: the user's alone.
        Assert.NotNull(UnixSocketPaths.SocketProblem("s", new(UnixEntryKind.Socket, Me, 0x1B0, 5000, true), Me));
    }

    [Fact]
    public void TheAccountFilesAreReadOnce_HoweverManyFoldersThereAre_AndOnlyWhenOneNeedsThem()
    {
        const string instance = Bridges.Instance;
        foreach (var (mode, read) in new[] { ("775", 2), ("755", 0) })
        {
            var folders = new Dictionary<string, UnixEntry> { ["/home/me"] = Folder(mode), ["/home/me/.local"] = Folder(mode), ["/home/me/.local/state"] = Folder(mode), ["/home/me/.local/state/sicterm"] = Folder("700") };
            var files = Private();
            var place = UnixSocketPaths.Select(null, "/home/me", instance, Me, path => folders.GetValueOrDefault(path, new(UnixEntryKind.Missing)), UnixUserGroup.Find(files, Me));
            Assert.Equal("/home/me/.local/state/sicterm/" + instance, place.Path);
            Assert.Equal(read, files.Read.Count);
        }
        // The runtime folder is no shared one: the system makes it for the user alone.
        var refused = Assert.Throws<BridgeRefusedException>(() => UnixSocketPaths.Select("/run/user/1000", null, instance, Me, _ => Folder("770"), UnixUserGroup.Find(Private(), Me)));
        Assert.Contains("chmod 700", refused.Message);
    }

    [Fact]
    public void AnAccountFileTooLongToBeOne_IsNotRead() =>
        Assert.Null(UnixUserGroup.Find(new Files(For(Root + Own), Sets + Mine + new string('\n', 4 * 1024 * 1024)), Me).Value);
}

/// <summary>The installer's own form of the same rule, run by a shell.</summary>
public sealed class WslHelperGroupTests
{
    private sealed class Rig : WslHelperScriptRig
    {
        public Rig(string? accounts = null, string? groups = null)
        {
            var user = Look("id -u");
            if (accounts is not null) WriteAsIs("passwd", accounts.Replace("{me}", user, StringComparison.Ordinal));
            if (groups is not null) WriteAsIs("group", groups);
            Setup("echo 5000 >gid");
        }

        public (int Code, string Error) Checked(string modes) { Setup(": >modes; " + modes); var done = Check(); return (done.Code, done.Error.Split('\n')[^1]); }

        public void InstalledAndRemoved()
        {
            Setup("mkdir -p home/.local/share home/.local/state; for f in home home/.local home/.local/share home/.local/state; do echo \"775 $PWD/$f\"; done >modes");
            Install();
            Assert.Equal(["whole", Version], Check().Fields);
            var at = "home/.local/state/sicterm";
            Setup($"mkdir -p {at}/{Mine} {at}/limits; : >{at}/{Mine}/lock; : >{at}/limits/claude-settings-0123456789abcdef.json");
            // SicTerm's own folder there is held to more.
            Setup($"echo \"770 $PWD/{at}\" >>modes");
            var refused = Remove();
            Assert.Equal(31, refused.Code);
            Assert.EndsWith("/sicterm", refused.Error);
            Setup($"grep -v ' .*{at}$' modes >modes.new; mv modes.new modes");
            Assert.Equal(0, Remove().Code);
            Assert.Equal("", Look("ls -A home/.local/share home/.local/state | grep -v : || :"));
            // The runtime folder is the user's alone, whosever its group is.
            Setup($"mkdir -p run/sicterm/{Mine}; echo \"770 $PWD/run\" >>modes");
            Assert.Equal(31, Remove().Code);
        }
    }

    private static readonly (string Accounts, string Groups) Private = (UnixUserGroupTests.Cases[0].Accounts!, UnixUserGroupTests.Cases[0].Groups!);

    [GitShellFact]
    public void TheShellSaysTheSameOfEveryAccountFile()
    {
        var cases = UnixUserGroupTests.Cases;
        var codes = new int[cases.Length];
        WslHelperScriptRig.SideBySide(cases.Length, at => { using var rig = new Rig(cases[at].Accounts, cases[at].Groups); codes[at] = rig.Checked("echo \"775 $PWD/home\" >modes").Code; });
        for (var at = 0; at < cases.Length; at++) Assert.Equal((cases[at].What, cases[at].Is ? 0 : 21), (cases[at].What, codes[at]));
    }

    [GitShellFact]
    public void TheUsersOwnGroupMayWriteInAFolderAboveSicTerms_AndNobodyElse()
    {
        using var rig = new Rig(Private.Accounts, Private.Groups);
        foreach (var (mode, code) in new[] { ("775", 0), ("2775", 0), ("720", 0), ("777", 21), ("757", 21), ("772", 21) })
            Assert.Equal((mode, code), (mode, rig.Checked($"echo \"{mode} $PWD/home\" >modes").Code));
        // The mark ls has for an access list; the one for a security label alone is none.
        Assert.Equal(21, rig.Checked("echo \"775 $PWD/home\" >modes; echo + >list").Code);
        Assert.Equal(0, rig.Checked("echo \"775 $PWD/home\" >modes; echo . >list").Code);
        Assert.Equal(0, rig.Checked("echo \"755 $PWD/home\" >modes; echo + >list").Code);
        var other = rig.Checked("rm list; echo 1001 >gid; echo \"775 $PWD/home\" >modes");
        Assert.Equal(21, other.Code);
        Assert.EndsWith("/home", other.Error);
    }

    [GitShellFact]
    public void UnderFoldersTheUsersGroupCanWrite_TheHelperGoesInAndComesOut()
    {
        using var rig = new Rig(Private.Accounts, Private.Groups);
        rig.InstalledAndRemoved();
    }

    [Fact]
    public void EachFolderAboveSicTerms_IsHeldToTheSharedRuleInEveryScript()
    {
        foreach (var script in new[] { WslHelperScripts.Check, WslHelperScripts.Stage, WslHelperScripts.Discard, WslHelperScripts.Commit, WslHelperScripts.Remove })
            foreach (var line in script.Split('\n').Where(line => line.Contains("mine \"$home", StringComparison.Ordinal) || line.Contains("shared \"$root", StringComparison.Ordinal))) Assert.Fail(line);
    }
}
