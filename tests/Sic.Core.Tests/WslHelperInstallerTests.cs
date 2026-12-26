using System.Security.Cryptography;
using System.Text;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// The Linux helper as it goes into a distribution and comes out. The distribution is a model of what the installer's scripts keep there:
/// the scripts themselves run only in a real one (scripts\Test-WslBridge.ps1).
/// </summary>
public sealed class WslHelperInstallerTests : IDisposable
{
    private const string Mine = "0123456789abcdef0123", Other = "aaaaaaaaaaaaaaaaaaaa", Version = "0.9.80";
    private static readonly WslDistribution Ubuntu = new("Ubuntu", 2, false);
    private readonly string _folder = Directory.CreateTempSubdirectory("sic-wsl-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // ---- the package ----

    private static byte[] Elf(int seed = 1)
    {
        var program = Bridges.Bytes(300_000, seed);
        new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0x3E, 0 }.CopyTo(program, 0);
        return program;
    }

    private string Published(byte[] program, string? digest = null)
    {
        File.WriteAllBytes(Path.Combine(_folder, "sic"), program);
        File.WriteAllText(Path.Combine(_folder, "sic.sha256"), digest ?? Convert.ToHexStringLower(SHA256.HashData(program)));
        return _folder;
    }

    private WslHelperPackage Package(string version = Version, int seed = 1) => WslHelperPackage.Load(Published(Elf(seed)), version);

    [Fact]
    public void APackage_IsCheckedBeforeAnythingIsSent()
    {
        var program = Elf();
        var package = WslHelperPackage.Load(Published(program), Version);
        Assert.Equal((Version, Convert.ToHexStringLower(SHA256.HashData(program)), (long)program.Length), (package.Version, package.Digest, package.Size));

        Assert.Contains("does not match its checksum", Refused(program, new string('0', 64)));
        Assert.Contains("checksum file is damaged", Refused(program, "not a digest"));
        // The right program, damaged on the way here.
        var damaged = program.ToArray();
        damaged[^1] ^= 1;
        Assert.Contains("does not match its checksum", Refused(damaged, package.Digest));
        // Whole, and not for x86-64 Linux: a Windows program, an ARM one, a 32-bit one, and hardly anything.
        foreach (var (at, value) in new[] { (0, (byte)'M'), (18, (byte)0xB7), (4, (byte)1) })
        {
            var another = program.ToArray();
            another[at] = value;
            Assert.Contains("not an x86-64 Linux program", Refused(another));
        }
        Assert.Contains("not an x86-64 Linux program", Refused([0x7F, (byte)'E']));
        File.Delete(Path.Combine(_folder, "sic"));
        Assert.Contains("missing", Assert.Throws<WslException>(() => WslHelperPackage.Load(_folder, Version)).Message);

        string Refused(byte[] bytes, string? digest = null) => Assert.Throws<WslException>(() => WslHelperPackage.Load(Published(bytes, digest), Version)).Message;
    }

    [Theory]
    [InlineData("0.9.80", true)]
    [InlineData("0.9.80-trial.1", true)]
    [InlineData("1.0.0-rc-2", true)]
    [InlineData("0.9", false)]
    [InlineData("0.9.80+abc", false)]
    [InlineData("0.9.80-", false)]
    [InlineData("0.9.80-..", false)]
    [InlineData("0.9.80/..", false)]
    [InlineData("0.9.80\n", false)]
    [InlineData("../0.9.80", false)]
    [InlineData("$(id)", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AVersion_IsAPlainFolderName_OrNone(string? version, bool taken) => Assert.Equal(taken, WslHelperPackage.IsVersion(version));

    // ---- the distribution ----

    /// <summary>What the scripts keep in a distribution, and the ways a test has it go wrong.</summary>
    private sealed class Distribution
    {
        public sealed class Folder { public string Digest = ""; public bool Owned = true; public int Leases; }

        public readonly Dictionary<string, Folder> Versions = [];
        public readonly Dictionary<string, string> Owners = [];
        public readonly Dictionary<string, string> Stages = [];
        public readonly List<string> Steps = [];
        public string Uid = "1000", Home = "/home/me";
        public bool StuckFiles;
        /// <summary>How much of the program arrives before the connection is cut.</summary>
        public int? CutAt;
        public Func<string, string>? Product;
        public Func<DoctorReport, DoctorReport>? Doctor;
        public Exception? FailsAtCommit;
        public FakeWsl Commands { get; }

        public Distribution() => Commands = new(RunAsync);

        public WslHelperInstaller Installer => new(new(Commands));

        private async Task<WslCommandResult> RunAsync(WslCommand command)
        {
            Assert.Equal(["-d", "Ubuntu", "--exec", "/bin/sh", "-c"], command.Arguments.Take(5));
            var script = command.Arguments[5];
            if (script == WslProbe.Script) { Steps.Add("probe"); return new(0, FakeWsl.Probe(uid: Uid, home: Home), ""); }
            Assert.Equal("sicterm", command.Arguments[6]);
            var arguments = command.Arguments.Skip(7).ToArray();
            if (arguments[0] != Uid || arguments[1] != Home) return new(30, [], "");
            var (instance, rest) = (arguments[2], arguments[3..]);
            if (script == WslHelperScripts.Check)
            {
                Steps.Add("check");
                return Said(!Versions.TryGetValue(rest[0], out var there) ? "absent" : there.Owned && there.Digest == rest[1] ? "whole" : "other", Owners.GetValueOrDefault(instance, ""));
            }
            if (script == WslHelperScripts.Stage)
            {
                Steps.Add("stage");
                var sent = new Cut(CutAt);
                try { await command.Input!(sent, CancellationToken.None); }
                catch (IOException) { }
                var bytes = sent.ToArray();
                var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (bytes.Length.ToString() != rest[2] || digest != rest[1]) return new(24, [], "");
                var name = ".staging-" + Stages.Count.ToString("D6");
                Stages[name] = digest;
                var report = new DoctorReport(true, rest[0], BridgeProtocol.Version, TeamProtocol.Version, "linux-x64", uint.Parse(Uid), "3.50.4", true, true, []);
                return Said(name, Product?.Invoke(rest[0]) ?? "sic " + rest[0], Encoding.UTF8.GetString(BridgeProtocol.Serialize(Doctor?.Invoke(report) ?? report)) + "\n");
            }
            if (script == WslHelperScripts.Discard) { Steps.Add("discard"); Stages.Remove(rest[0]); return Said("discarded"); }
            if (script == WslHelperScripts.Commit)
            {
                Steps.Add("commit");
                if (FailsAtCommit is { } fails) throw fails;
                var staged = rest[2].Length > 0 && Stages.Remove(rest[2], out var digest) ? digest : null;
                if (!(Versions.TryGetValue(rest[0], out var there) && there.Owned && there.Digest == rest[1]))
                {
                    if (staged is null) return new(24, [], "");
                    if (there is { Owned: false }) return new(26, [], Home + "/.local/share/sicterm/" + rest[0] + "\n");
                    if (there is { Leases: > 0 }) return new(27, [], "");
                    Versions[rest[0]] = new() { Digest = staged };
                }
                Owners[instance] = rest[0];
                Prune();
                return Said("installed");
            }
            Assert.Equal(WslHelperScripts.Remove, script);
            Steps.Add("remove");
            if (StuckFiles) return new(28, [], "");
            Owners.Remove(instance);
            return Prune() ? Said("removed") : new(27, [], "");
        }

        private bool Prune()
        {
            foreach (var version in Versions.Where(item => item.Value is { Owned: true, Leases: 0 } && !Owners.ContainsValue(item.Key)).Select(item => item.Key).ToList()) Versions.Remove(version);
            return !Versions.Any(item => item.Value.Owned && !Owners.ContainsValue(item.Key));
        }

        private static WslCommandResult Said(params string[] fields) => new(0, Encoding.UTF8.GetBytes(string.Concat(fields.Select(field => field + "\0"))), "");

        private sealed class Cut(int? at) : MemoryStream
        {
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (at is { } limit && Length + buffer.Length > limit) { Write(buffer.Span[..(int)(limit - Length)]); throw new IOException("The pipe has been ended."); }
                Write(buffer.Span);
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task AnInstall_LooksThenStagesThenCommits_AndGivesWhereItIs()
    {
        var there = new Distribution();
        var package = Package();
        var installed = await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, package, Mine);
        Assert.Equal(["probe", "check", "stage", "commit"], there.Steps);
        Assert.Equal((package.Digest, Version), (there.Versions[Version].Digest, there.Owners[Mine]));
        Assert.Empty(there.Stages);
        Assert.Equal("/home/me/.local/share/sicterm/0.9.80/sic", installed.Helper);
        Assert.Equal("/home/me/.local/share/sicterm/0.9.80/extract", installed.ExtractFolder);
        Assert.True(await there.Installer.VerifyAsync(installed, Mine, WslAccessReason.StartTerminal));
    }

    [Fact]
    public async Task AnInstallThatIsThere_IsLeftAsItIs()
    {
        var there = new Distribution();
        var package = Package();
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, package, Mine);
        there.Steps.Clear();
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Repair, package, Mine);
        Assert.Equal(["probe", "check"], there.Steps);
        // Another SicTerm finds it there, and only says that it uses it too.
        there.Steps.Clear();
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, package, Other);
        Assert.Equal(["probe", "check", "commit"], there.Steps);
        Assert.Equal(2, there.Owners.Count);
    }

    [Fact]
    public async Task AProgramCutShort_IsNotInstalled_AndTheVersionThatWorksStays()
    {
        var there = new Distribution();
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, Package("0.9.79"), Mine);
        there.CutAt = 100_000;
        var failed = await Assert.ThrowsAsync<WslException>(() => there.Installer.InstallAsync(Ubuntu, WslAccessReason.StartTerminal, Package(seed: 2), Mine));
        Assert.Contains("did not arrive whole", failed.Message);
        Assert.Equal(["0.9.79"], there.Versions.Keys);
        Assert.Equal("0.9.79", there.Owners[Mine]);
        there.CutAt = null;
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Repair, Package(seed: 2), Mine);
        Assert.Equal([Version], there.Versions.Keys);
    }

    [Fact]
    public async Task AProgramThatChangedSinceItWasChecked_IsRefusedWhereItArrives()
    {
        var there = new Distribution();
        var package = Package();
        // The file is replaced between the check and the sending, by one as long.
        Published(Elf(9));
        await Assert.ThrowsAsync<WslException>(() => there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, package, Mine));
        Assert.Empty(there.Versions);
        Assert.Empty(there.Owners);
    }

    [Theory]
    [InlineData("another version")]
    [InlineData("a failed check")]
    [InlineData("no SQLite")]
    [InlineData("another protocol")]
    [InlineData("another platform")]
    [InlineData("another user")]
    public async Task AProgramThatDoesNotWorkThere_IsTakenOutAgain(string what)
    {
        var there = new Distribution();
        switch (what)
        {
            case "another version": there.Product = _ => "sic 0.9.79"; break;
            case "a failed check": there.Doctor = report => report with { Ok = false, Failed = ["System: this system's structures are not the ones sic was built for."] }; break;
            // Its field is not written then, so the report is not one by its shape.
            case "no SQLite": there.Doctor = report => report with { Ok = false, Sqlite = null, Failed = ["SQLite: the library could not be loaded."] }; break;
            case "another protocol": there.Doctor = report => report with { BridgeProtocol = 2 }; break;
            case "another platform": there.Doctor = report => report with { Platform = "linux-arm64" }; break;
            default: there.Doctor = report => report with { Uid = 0 }; break;
        }
        var failed = await Assert.ThrowsAsync<WslException>(() => there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, Package(), Mine));
        if (what == "no SQLite") Assert.Contains("the library could not be loaded", failed.Message);
        Assert.Equal(["probe", "check", "stage", "discard"], there.Steps);
        Assert.Empty(there.Stages);
        Assert.Empty(there.Versions);
        Assert.Empty(there.Owners);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Segmentation fault")]
    [InlineData("{}")]
    [InlineData("{\"failed\":7}")]
    public void AReportThatIsNone_IsRefused(string report) => Assert.Equal("The Linux helper's check could not be read.", WslHelperInstaller.Problem("sic " + Version + "\n", report, Version, 1000));

    [Fact]
    public async Task AConnectionLostAtTheEnd_IsAFailure_AndTheNextInstallFindsWhatThereIs()
    {
        var there = new Distribution { FailsAtCommit = new TimeoutException() };
        var package = Package();
        Assert.Equal("Ubuntu did not answer in time.", (await Assert.ThrowsAsync<WslException>(() => there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, package, Mine))).Message);
        Assert.Empty(there.Owners);
        there.FailsAtCommit = null;
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, package, Mine);
        Assert.Equal(Version, there.Owners[Mine]);
    }

    [Fact]
    public async Task AnUpgrade_LeavesTheOldVersionToWhoeverStillHasIt()
    {
        var there = new Distribution();
        var (old, next) = (Package("0.9.79", 1), (WslHelperPackage?)null);
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, old, Mine);
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, old, Other);
        next = Package(Version, 2);
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.StartTerminal, next, Mine);
        Assert.Equal(["0.9.79", Version], there.Versions.Keys.Order());
        // The other moves on too, while a pane of its own still runs from the old one.
        there.Versions["0.9.79"].Leases = 1;
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.StartTerminal, next, Other);
        Assert.Contains("0.9.79", there.Versions.Keys);
        there.Versions["0.9.79"].Leases = 0;
        there.Owners.Remove(Mine);
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.StartTerminal, next, Mine);
        Assert.Equal([Version], there.Versions.Keys);
    }

    [Fact]
    public async Task ADamagedVersion_IsReplaced_UnlessItRuns_OrIsNotSicTerms()
    {
        var there = new Distribution();
        var package = Package();
        there.Versions[Version] = new() { Digest = "damaged", Leases = 1 };
        Assert.Contains("still running", (await Assert.ThrowsAsync<WslException>(() => there.Installer.InstallAsync(Ubuntu, WslAccessReason.Repair, package, Mine))).Message);
        there.Versions[Version] = new() { Digest = "damaged", Owned = false };
        var foreign = await Assert.ThrowsAsync<WslException>(() => there.Installer.InstallAsync(Ubuntu, WslAccessReason.Repair, package, Mine));
        Assert.Contains("not SicTerm's is in the Linux helper's place: /home/me/.local/share/sicterm/0.9.80.", foreign.Message);
        Assert.Equal("damaged", there.Versions[Version].Digest);
        there.Versions[Version] = new() { Digest = "damaged" };
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Repair, package, Mine);
        Assert.Equal(package.Digest, there.Versions[Version].Digest);
    }

    [Fact]
    public async Task AChangedUser_IsNotTakenForTheOneBefore()
    {
        var there = new Distribution();
        var installed = await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, Package(), Mine);
        there.Uid = "1001";
        var changed = await Assert.ThrowsAsync<WslException>(() => there.Installer.VerifyAsync(installed, Mine, WslAccessReason.StartTerminal));
        Assert.Contains("default user has changed", changed.Message);
    }

    [Fact]
    public async Task Removal_LeavesWhatAnotherSicTermUses_AndTakesTheRest()
    {
        var there = new Distribution();
        var package = Package();
        var installed = await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, package, Mine);
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, package, Other);
        await there.Installer.RemoveAsync("Ubuntu", installed.User, Mine, WslAccessReason.Remove);
        Assert.Equal((1, Version), (there.Owners.Count, there.Versions.Keys.Single()));
        await there.Installer.RemoveAsync("Ubuntu", installed.User, Other, WslAccessReason.Remove);
        Assert.Empty(there.Versions);
        // Asked again, there is nothing left to do.
        await there.Installer.RemoveAsync("Ubuntu", installed.User, Other, WslAccessReason.Remove);
    }

    [Fact]
    public async Task RemovalThatDoesNotFinish_IsPending_AndCanBeAskedForAgain()
    {
        var there = new Distribution();
        var installed = await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, Package(), Mine);
        there.StuckFiles = true;
        await Assert.ThrowsAsync<WslRemovalPendingException>(() => there.Installer.RemoveAsync("Ubuntu", installed.User, Mine, WslAccessReason.Remove));
        there.StuckFiles = false;
        there.Versions[Version].Leases = 1;
        Assert.Contains("still running", (await Assert.ThrowsAsync<WslRemovalPendingException>(() => there.Installer.RemoveAsync("Ubuntu", installed.User, Mine, WslAccessReason.Remove))).Message);
        Assert.Contains(Version, there.Versions.Keys);
        there.Versions[Version].Leases = 0;
        await there.Installer.RemoveAsync("Ubuntu", installed.User, Mine, WslAccessReason.Remove);
        Assert.Empty(there.Versions);
    }

    [Fact]
    public void Removal_KnowsWhatSicKeepsInTheStateFolder_ByTheNamesItIsGiven()
    {
        // The names are the code's own: one that changes there has to change in the script.
        foreach (var (path, name) in new[] { (Limits.ClaudeStatusLine.WriteSettings(_folder, "{}"), "claude-settings-"), (Limits.AgyStatusLine.WriteSettings(_folder, "{}"), "agy-settings-") })
        {
            Assert.Matches("^" + name + @"[0-9a-f]{16}\.json$", Path.GetFileName(path));
            Assert.Equal("limits", Path.GetFileName(Path.GetDirectoryName(path)));
            Assert.Contains("\"$state\"/limits/" + name + "$hex.json ", WslHelperScripts.Remove);
        }
        // A sub-agent's settings, with its hooks, are kept under the same name.
        var claude = new Sic.Core.Agents.AgentDefinition("wclaude1", "Claude Code", "/usr/bin/claude", [], Path.Combine(_folder, "claude"), true, Tool: "claude", Host: HostTarget.Wsl("Ubuntu"));
        var plan = Sic.Core.Agents.LinuxLaunchPlan.Create(claude with { HistoryDirectory = "/home/me/.claude" }, new("Ubuntu", 1000, "/home/me", "0.9.80", new string('a', 64), Enabled: true), "/home/me/repo",
            newSessionId: Guid.NewGuid().ToString(), firstPrompt: "Read the brief.", briefs: "/home/me/.local/state/sicterm/briefs/" + new string('a', 32) + "/in", follower: true);
        var side = new FakeSide(_folder);
        var team = Limits.LinuxStatusLine.WriteSettings(plan with { HistoryDirectory = claude.HistoryDirectory }, side, "/opt/sic", out _)!;
        Assert.Contains("hook stop", File.ReadAllText(side.File(team)));
        Assert.Matches(@"^claude-settings-[0-9a-f]{16}\.json$", Path.GetFileName(team));
        Assert.Equal(["limits"], Directory.GetFileSystemEntries(side.File("/home/me/.local/state/sicterm")).Select(Path.GetFileName));
        Assert.Contains("\"$state\"/sqlite-copies/" + Sessions.SqliteHistory.CopyPrefix + "$hex$hex;", WslHelperScripts.Remove);
        Assert.Contains("\"$place/" + Sessions.SqliteHistory.CopyMark + "\"", WslHelperScripts.Remove);
        Assert.Contains("for place in \"$state\"/tasks/$hex$hex \"$state\"/tasks/$hex$hex.$hex$hex.tmp; do\n      [ ! -L \"$place\" ] || rm -f -- \"$place\"\n", WslHelperScripts.Remove);
        // Only once no SicTerm is recorded there, and never a whole folder with whatever is in it.
        Assert.Contains("there \"$root/owners\" || kept\n", WslHelperScripts.Remove);
        // Called there alone, after the lock was taken: with no owners to look at, another SicTerm may be using the folders.
        Assert.Equal(1, WslHelperScripts.Remove.Split('\n').Count(line => line.EndsWith(" kept", StringComparison.Ordinal)));
        Assert.InRange(WslHelperScripts.Remove.IndexOf("|| kept\n", StringComparison.Ordinal), WslHelperScripts.Remove.IndexOf("\n  lock\n", StringComparison.Ordinal), int.MaxValue);
        foreach (var word in new[] { "rm -r", "briefs", "worktrees" }) Assert.DoesNotContain(word, WslHelperScripts.Remove);
        // What is left there never stops the removal, whatever is wrong with it: a folder its group can write to, a link, a file that does not go.
        var from = WslHelperScripts.Remove.IndexOf("kept() {\n", StringComparison.Ordinal);
        var kept = WslHelperScripts.Remove[from..WslHelperScripts.Remove.IndexOf("\n}\n", from, StringComparison.Ordinal)];
        Assert.Contains("sqlite-copies", kept);
        foreach (var word in new[] { "fail", "exit" }) Assert.DoesNotContain(word, kept);
    }

    [Fact]
    public async Task NothingIsInstalledOrRemoved_ForAReasonThatMayNotStartTheDistribution()
    {
        var there = new Distribution();
        await Assert.ThrowsAsync<WslAsleepException>(() => there.Installer.InstallAsync(Ubuntu, WslAccessReason.Maintenance, Package(), Mine));
        await Assert.ThrowsAsync<WslAsleepException>(() => there.Installer.RemoveAsync("Ubuntu", new(1000, "/home/me"), Mine, WslAccessReason.Maintenance));
        Assert.Empty(there.Commands.Asked);
    }

    [Fact]
    public async Task WhatVaries_IsAnArgument_AndNeverInAScript()
    {
        var there = new Distribution { Home = "/home/a b$(id)'\"" };
        await there.Installer.InstallAsync(Ubuntu, WslAccessReason.Enable, Package(), Mine);
        string[] scripts = [WslProbe.Script, WslHelperScripts.Check, WslHelperScripts.Stage, WslHelperScripts.Discard, WslHelperScripts.Commit, WslHelperScripts.Remove];
        Assert.All(there.Commands.Asked, command => Assert.Contains(command.Arguments[5], scripts));
        Assert.All(scripts, script =>
        {
            Assert.DoesNotContain('\r', script);
            foreach (var word in new[] { "sudo", "bash", ".profile", ".bashrc", "/mnt/c", "eval", Version, Mine }) Assert.DoesNotContain(word, script);
        });
    }

    [Fact]
    public void EveryRefusal_IsASentenceWithoutYou()
    {
        Assert.Equal("The Linux helper does not run in this distribution. bad [31mthing", WslHelperScripts.Describe(25, "first\nbad\r\x1b[31mthing\n"));
        foreach (var code in Enumerable.Range(20, 12).Append(127).Append(-1))
        {
            var said = WslHelperScripts.Describe(code, "sicterm: 1: warning\n/home/me/.local\n");
            Assert.EndsWith(".", said.Contains("exit code") || code == 25 ? "." : said);
            Assert.DoesNotContain("you", said, StringComparison.OrdinalIgnoreCase);
        }
    }
}
