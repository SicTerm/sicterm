using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A distribution's files and login shell, made up.</summary>
internal sealed class FakeLinux : ILinuxMachine
{
    public readonly Dictionary<string, LinuxFile> Files = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> Texts = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> Login = new(StringComparer.Ordinal) { ["PATH"] = "/home/me/.local/bin:/usr/bin:/mnt/c/Users/Me/AppData/Roaming/npm" };
    public readonly List<string> Looked = [];
    public bool LoginFails;
    public TimeSpan LoginTakes;
    public string? StateRefused;
    /// <summary>What happens while the host looks whether it can write.</summary>
    public Action? WhileStateIsLookedAt;
    public string? StateProblem(string name) { WhileStateIsLookedAt?.Invoke(); return StateRefused; }
    public string? Home { get; set; } = "/home/me";
    public IReadOnlyDictionary<string, string> Environment { get; set; } = new Dictionary<string, string> { ["PATH"] = "/usr/bin" };
    public IReadOnlyList<string> WindowsMounts { get; set; } = ["/mnt/c", "/usr/lib/wsl/drivers"];
    public LinuxFile? Look(string path) { Looked.Add(path); return Files.GetValueOrDefault(path); }
    public string? ReadText(string path) => Texts.GetValueOrDefault(path);
    public async Task<(IReadOnlyDictionary<string, string>? Environment, string? Diagnostic)> LoginEnvironmentAsync(CancellationToken cancellationToken)
    {
        if (LoginTakes > TimeSpan.Zero) await Task.Delay(LoginTakes, cancellationToken);
        return LoginFails ? (null, "The login shell did not finish.") : (Login, null);
    }

    public FakeLinux With(string path, string? resolved = null, bool canRun = true, bool windows = false) { Files[path] = new(resolved ?? path, canRun, windows); return this; }
}

/// <summary>Which agents a distribution has: found in it, by its own login shell's PATH, and each under an id that is its own.</summary>
public sealed class WslAgentDetectionTests
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu"), Ubuntu24 = HostTarget.Wsl("Ubuntu-24.04");
    private static readonly string[] FiveTools = ["agy", "claude", "codex", "grok", "opencode"];

    private static async Task<AgentProbeResult> LookAsync(FakeLinux machine, string tool, AgentProbeRequest? request = null) =>
        (await LinuxAgentProbe.RunAsync(machine, request ?? new("/mnt"))).Tools.Single(result => result.ToolId == tool);

    /// <summary>With the drives at the root, only a drive's own folder there is Windows', and not all of the distribution.</summary>
    [Theory]
    [InlineData("/", "/usr/bin/claude", false)]
    [InlineData("/", "/clinux/claude", false)]
    [InlineData("/", "/c/tools/claude", true)]
    [InlineData("/mnt", "/mnt/c/tools/claude", true)]
    [InlineData("/mnt", "/mnt/tools/claude", false)]
    [InlineData(null, "/mnt/c/tools/claude", false)]
    [InlineData(null, "/media/windows/claude", true)]
    [InlineData(null, "/usr/bin/claude.exe", true)]
    public void AWindowsPath_IsADrivesOrAMountsOrAProgramOfWindows(string? drives, string path, bool windows) =>
        Assert.Equal(windows, LinuxAgentProbe.IsWindowsPath(path, ["/", "/media/windows"], drives));

    [Fact]
    public async Task EveryTool_IsFoundOnTheLoginShellsPath_WithItsHistoryHome()
    {
        var machine = new FakeLinux();
        foreach (var tool in FiveTools) machine.With("/home/me/.local/bin/" + tool);
        var report = await LinuxAgentProbe.RunAsync(machine, new("/mnt"));
        Assert.Equal(FiveTools, report.Tools.Select(tool => tool.ToolId));
        Assert.All(report.Tools, tool => { Assert.True(tool.IsFound); Assert.Equal("/home/me/.local/bin/" + tool.ToolId, tool.Executable); });
        Assert.Equal(["/home/me/.gemini/antigravity-cli", "/home/me/.claude", "/home/me/.codex", "/home/me/.grok", "/home/me/.local/share/opencode"], report.Tools.Select(tool => tool.HistoryHome));
    }

    [Fact]
    public async Task TheHistoryHomes_FollowTheUsersVariables_ButNotRelativeOnes()
    {
        var machine = new FakeLinux();
        foreach (var (name, value) in new[] { ("CLAUDE_CONFIG_DIR", "/data/claude"), ("CODEX_HOME", "/data/codex"), ("GROK_HOME", "grok"), ("XDG_DATA_HOME", "/data/xdg") }) machine.Login[name] = value;
        Assert.Equal(["/home/me/.gemini/antigravity-cli", "/data/claude", "/data/codex", "/home/me/.grok", "/data/xdg/opencode"], (await LinuxAgentProbe.RunAsync(machine, new())).Tools.Select(tool => tool.HistoryHome));
    }

    [Fact]
    public async Task AWindowsProgram_IsNeverALinuxAgent_WhicheverWayItIsReached()
    {
        const string onPath = "/home/me/.local/bin/claude";
        // Under the drives' root, in a folder of the PATH that is Windows': not looked for, and so not a tool this distribution has.
        var direct = await LookAsync(new FakeLinux().With("/mnt/c/Users/Me/AppData/Roaming/npm/claude"), "claude");
        Assert.Equal((AgentProbeResult.Missing, null), (direct.Status, direct.Executable));
        // By a link out of the user's own folder.
        Assert.Equal(AgentProbeResult.WindowsOnly, (await LookAsync(new FakeLinux().With(onPath, "/mnt/c/Tools/claude"), "claude")).Status);
        // By its name, and by its first bytes.
        Assert.Equal(AgentProbeResult.WindowsOnly, (await LookAsync(new FakeLinux().With(onPath, "/opt/claude/claude.exe"), "claude")).Status);
        Assert.Equal(AgentProbeResult.WindowsOnly, (await LookAsync(new FakeLinux().With(onPath, windows: true), "claude")).Status);
        // A Linux one further on is found all the same, and what was passed over is said.
        var behind = await LookAsync(new FakeLinux().With(onPath, "/mnt/c/Tools/claude").With("/usr/bin/claude"), "claude");
        Assert.Equal((AgentProbeResult.Found, "/usr/bin/claude"), (behind.Status, behind.Executable));
        Assert.Contains(onPath, behind.Diagnostic);
    }

    [Fact]
    public async Task OpenCode_IsFoundWhereItsOwnInstallerPutsIt_AfterThePath_AndStartsFromThere()
    {
        const string own = "/home/me/.opencode/bin/opencode";
        var found = await LookAsync(new FakeLinux().With(own), "opencode");
        Assert.Equal((AgentProbeResult.Found, own), (found.Status, found.Executable));
        // It is started by its full path, and looked at again as it is.
        Assert.Null(LinuxAgentProbe.Problem(new FakeLinux().With(own), found.Executable!, "/mnt"));
        // One on the PATH wins, and the folder is looked in once when it is on the PATH too.
        Assert.Equal("/usr/bin/opencode", (await LookAsync(new FakeLinux().With(own).With("/usr/bin/opencode"), "opencode")).Executable);
        var listed = new FakeLinux().With(own);
        listed.Login["PATH"] = "/home/me/.opencode/bin:/usr/bin";
        Assert.Equal(own, (await LookAsync(listed, "opencode")).Executable);
        // The same is asked of it there as anywhere.
        Assert.Equal(AgentProbeResult.WindowsOnly, (await LookAsync(new FakeLinux().With(own, "/mnt/c/Tools/opencode"), "opencode")).Status);
        Assert.Equal(AgentProbeResult.WindowsOnly, (await LookAsync(new FakeLinux().With(own, windows: true), "opencode")).Status);
        Assert.False((await LookAsync(new FakeLinux().With(own, canRun: false), "opencode")).IsFound);
        var missing = await LookAsync(new FakeLinux(), "opencode");
        Assert.Equal(AgentProbeResult.Missing, missing.Status);
        Assert.Contains("~/.opencode/bin", missing.Diagnostic);
        // For no other agent.
        var others = new FakeLinux();
        foreach (var tool in FiveTools) others.With("/home/me/.opencode/bin/" + tool);
        Assert.Equal(["opencode"], (await LinuxAgentProbe.RunAsync(others, new("/mnt"))).Tools.Where(tool => tool.IsFound).Select(tool => tool.ToolId));
        Assert.DoesNotContain(others.Looked, path => path.StartsWith("/home/me/.opencode/", StringComparison.Ordinal) && path != own);
    }

    [Theory]
    [InlineData("/windows", "/windows/c/tools")]
    [InlineData("/", "/c/tools")]
    public async Task ACustomMountRoot_IsWindowsToo_DirectlyAndThroughALink(string root, string folder)
    {
        // The drive is not in the list of mounts: SicTerm's own word of the root is enough, and nothing under it is looked at.
        var machine = new FakeLinux { WindowsMounts = [] }.With(folder + "/codex").With("/usr/bin/claude", folder + "/claude");
        machine.Login["PATH"] = folder + ":/usr/bin";
        Assert.Equal(AgentProbeResult.Missing, (await LookAsync(machine, "codex", new(root))).Status);
        Assert.Equal(AgentProbeResult.WindowsOnly, (await LookAsync(machine, "codex", new(root, [new("codex", folder + "/codex")]))).Status);
        Assert.Equal(AgentProbeResult.WindowsOnly, (await LookAsync(machine, "claude", new(root))).Status);
        Assert.DoesNotContain(machine.Looked, path => path.StartsWith(folder, StringComparison.Ordinal));
        // Told nothing of the root, the kernel's mounts say it.
        machine.WindowsMounts = [folder[..^"/tools".Length]];
        Assert.Equal(AgentProbeResult.WindowsOnly, (await LookAsync(machine, "claude", new())).Status);
        // A Linux folder beside the drives is no drive.
        var beside = new FakeLinux { WindowsMounts = [] }.With("/usr/bin/claude", (root == "/" ? "" : root) + "/clinux/claude");
        Assert.True((await LookAsync(beside, "claude", new(root))).IsFound);
    }

    [Fact]
    public void TheKernelsMounts_ThatAreWindows_AreTold()
    {
        const string table = """
            22 1 8:32 / / rw,relatime - ext4 /dev/sdc rw
            80 22 0:50 / /mnt/c rw,noatime - 9p C:\134 rw,aname=drvfs
            81 22 0:51 / /media/my\040drive rw shared:3 - 9p D:\134 rw
            82 22 0:52 / /v rw - virtiofs drvfsE rw
            83 22 0:53 / /proc rw - proc proc rw
            """;
        Assert.Equal(["/mnt/c", "/media/my drive", "/v"], LinuxAgentProbe.WindowsMountsOf(table));
    }

    [Fact]
    public async Task AToolThatCannotRun_OrIsNotThere_IsMissing_AndSaysWhy()
    {
        var plain = await LookAsync(new FakeLinux().With("/usr/bin/codex", canRun: false), "codex");
        Assert.Equal(AgentProbeResult.Missing, plain.Status);
        Assert.Contains("cannot be run", plain.Diagnostic);
        Assert.Equal(AgentProbeResult.Missing, (await LookAsync(new FakeLinux(), "codex")).Status);
        // Without the login shell's PATH the bridge's own is used, and the report says so.
        var report = await LinuxAgentProbe.RunAsync(new FakeLinux { LoginFails = true }.With("/usr/bin/codex"), new());
        Assert.True(report.Tools.Single(tool => tool.ToolId == "codex").IsFound);
        Assert.Contains("bridge's own", report.Diagnostic);
    }

    /// <summary>One path, of the kind said when it is looked at and of the kind said once it is open.</summary>
    private sealed class OneFile(UnixEntryKind looked, UnixEntryKind opened, Stream content) : IPlainFiles
    {
        public int Opens;
        public UnixEntryKind Look(string path) => looked;
        public (Stream, UnixEntryKind)? Open(string path) { Opens++; return (content, opened); }
    }

    /// <summary>A file with no end to it, which counts what is read.</summary>
    private sealed class Endless : MemoryStream
    {
        public long Given;
        public override int Read(Span<byte> buffer) { buffer.Fill((byte)'M'); Given += buffer.Length; return buffer.Length; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    }

    [Theory]
    [InlineData(0x81ED, UnixEntryKind.File)]
    [InlineData(0x41ED, UnixEntryKind.Folder)]
    [InlineData(0xA1FF, UnixEntryKind.Link)]
    [InlineData(0xC180, UnixEntryKind.Socket)]
    [InlineData(0x11ED, UnixEntryKind.Other)] // a pipe with a name
    [InlineData(0x21B6, UnixEntryKind.Other)] // a character device
    [InlineData(0x61B0, UnixEntryKind.Other)] // a block device
    [InlineData(0x01ED, UnixEntryKind.Other)]
    public void OnlyARegularFile_IsAFile(int mode, UnixEntryKind kind) => Assert.Equal(new UnixEntry(kind, 1000, mode & 0xFFF), UnixEntry.Of(mode, 1000));

    [Fact]
    public void APipe_IsNeverOpened_AndNothingIsReadOfOnePutInAFilesPlace()
    {
        foreach (var kind in new[] { UnixEntryKind.Other, UnixEntryKind.Socket, UnixEntryKind.Folder, UnixEntryKind.Missing, UnixEntryKind.Unknown })
        {
            var pipe = new OneFile(kind, kind, new Endless());
            Assert.Null(PlainFile.Text(pipe, "/usr/bin/package.json", 1000));
            Assert.False(PlainFile.IsWindowsProgram(pipe, "/usr/bin/claude"));
            Assert.Equal(0, pipe.Opens);
        }
        var content = new Endless();
        var replaced = new OneFile(UnixEntryKind.File, UnixEntryKind.Other, content);
        Assert.Null(PlainFile.Start(replaced, "/usr/bin/claude", 2));
        Assert.Equal((1, 0L, false), (replaced.Opens, content.Given, content.CanRead));
    }

    [Fact]
    public void AFile_IsReadNoFurtherThanItMayBe()
    {
        var endless = new Endless();
        Assert.Null(PlainFile.Text(new OneFile(UnixEntryKind.File, UnixEntryKind.File, endless), "/x/package.json", 1000));
        Assert.Equal(1001, endless.Given);
        static OneFile Holding(params byte[] bytes) => new(UnixEntryKind.File, UnixEntryKind.File, new MemoryStream(bytes));
        Assert.Equal("{}", PlainFile.Text(Holding(0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}'), "/x", 5));
        Assert.Null(PlainFile.Text(Holding(1, 2, 3), "/x", 2));
        Assert.Equal("", PlainFile.Text(Holding(), "/x", 2));
        Assert.True(PlainFile.IsWindowsProgram(Holding((byte)'M', (byte)'Z', 0), "/x"));
        Assert.False(PlainFile.IsWindowsProgram(Holding((byte)'M'), "/x"));
        Assert.False(PlainFile.IsWindowsProgram(Holding(0x7F, (byte)'E', (byte)'L', (byte)'F'), "/x"));
    }

    [Fact]
    public async Task AConfiguredPath_ComesFirst_AndIsHeldToTheSameRules()
    {
        var machine = new FakeLinux().With("/opt/claude").With("/usr/bin/claude");
        Assert.Equal("/opt/claude", (await LookAsync(machine, "claude", new("/mnt", [new("claude", "/opt/claude")]))).Executable);
        var windows = await LookAsync(machine, "claude", new("/mnt", [new("claude", "/mnt/c/claude")]));
        Assert.Equal("/usr/bin/claude", windows.Executable);
        Assert.Null(windows.ConfiguredMissing);
        Assert.True((await LookAsync(machine, "claude", new("/mnt", [new("claude", "/gone/claude")]))).ConfiguredMissing);
    }

    [Fact]
    public async Task TheVersion_IsReadFromFiles()
    {
        var machine = new FakeLinux().With("/usr/bin/claude", "/home/me/.local/share/claude/versions/2.4.1").With("/usr/bin/opencode", "/usr/lib/node_modules/@opencode/cli/bin/opencode");
        machine.Texts["/usr/lib/node_modules/@opencode/cli/package.json"] = """{"name":"@opencode/cli","version":"2.0.3"}""";
        Assert.Equal(("2.4.1", "/home/me/.local/share/claude/versions/2.4.1"), ((await LookAsync(machine, "claude")).Version, (await LookAsync(machine, "claude")).Resolved));
        Assert.Equal("2.0.3", (await LookAsync(machine, "opencode")).Version);
    }

    // ---- ids ----

    [Fact]
    public void AnId_IsOneToolsOnOneDistribution_AndTheSameEveryTime()
    {
        var ids = new[] { Ubuntu, Ubuntu24, HostTarget.Wsl("Debian") }.SelectMany(host => FiveTools.Select(tool => WslAgentCatalog.IdFor(host, tool))).ToList();
        Assert.Equal(15, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Matches("\\A[a-z0-9]{1,32}\\z", id));
        Assert.All(ids, id => Assert.True(BuiltInAgents.IsWellFormedId(id)));
        // Written down: an id that changed would leave the catalog's rows without their agent.
        Assert.Equal(Expected("Ubuntu", "claude"), WslAgentCatalog.IdFor(Ubuntu, "claude"));
        Assert.Equal(Expected("Ubuntu-24.04", "claude"), WslAgentCatalog.IdFor(Ubuntu24, "claude"));
        Assert.NotEqual(WslAgentCatalog.IdFor(Ubuntu, "claude"), WslAgentCatalog.IdFor(Ubuntu24, "claude"));
        Assert.Throws<ArgumentException>(() => WslAgentCatalog.IdFor(HostTarget.Local, "claude"));
        Assert.Throws<ArgumentException>(() => WslAgentCatalog.IdFor(Ubuntu, "shell"));

        static string Expected(string distribution, string tool) => "w" + tool + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(HostTarget.Wsl(distribution).Identity + "\0" + tool)))[..22];
    }

    [Fact]
    public void AnIdThatIsTaken_IsNotSharedAndNotMoved()
    {
        static string Meets(HostTarget host, string tool, int attempt) => "wsame" + attempt;
        var first = Agent(Ubuntu, "claude", WslAgentCatalog.Allocate(Ubuntu, "claude", [], Meets)) with { Enabled = false };
        Assert.Equal("wsame0", first.Id);
        var second = WslAgentCatalog.Allocate(Ubuntu24, "claude", [first], Meets);
        Assert.Equal("wsame1", second);
        // Saved, each keeps its own, whichever comes first.
        Assert.Equal(second, WslAgentCatalog.Allocate(Ubuntu24, "claude", [Agent(Ubuntu24, "claude", second), first], Meets));
        Assert.Equal("wsame0", WslAgentCatalog.Allocate(Ubuntu, "claude", [Agent(Ubuntu24, "claude", second), first], Meets));
        Assert.Equal(["wx"], WslAgentCatalog.Conflicts([Agent(Ubuntu, "claude", "wx"), Agent(Ubuntu24, "claude", "wx"), first]));
    }

    private static AgentDefinition Agent(HostTarget host, string tool, string id) => new(id, tool, "/usr/bin/" + tool, [], "/home/me/." + tool, true, Tool: tool, Host: host);

    [Fact]
    public async Task ALook_AddsWhatItFound_AndTheNextChangesNothing()
    {
        AgentDefinition windows = new("claude", "Claude Code", "claude", [], @"C:\Users\Me\.claude", true);
        var report = await LinuxAgentProbe.RunAsync(new FakeLinux().With("/usr/bin/claude"), new());
        var agents = WslAgentCatalog.Merge([windows], Ubuntu, report)!;
        Assert.Equal(6, agents.Count);
        Assert.Same(windows, agents[0]);
        var claude = WslAgentCatalog.Find(agents, Ubuntu, "claude")!;
        Assert.Equal((WslAgentCatalog.IdFor(Ubuntu, "claude"), "claude", "/usr/bin/claude", "/home/me/.claude", (bool?)true), (claude.Id, claude.ToolId, claude.Executable, claude.HistoryDirectory, claude.Enabled));
        Assert.Null(WslAgentCatalog.Find(agents, Ubuntu, "codex")!.Enabled);
        Assert.Null(WslAgentCatalog.Merge(agents, Ubuntu, report));
        // The other distribution's are its own.
        var both = WslAgentCatalog.Merge(agents, Ubuntu24, report)!;
        Assert.Equal(11, both.Select(agent => agent.Id).Distinct().Count());
        // Not asked, or not answered: nothing is known, and nothing changes.
        Assert.Null(WslAgentCatalog.Merge(agents, Ubuntu, null));
    }

    [Fact]
    public async Task ALook_LeavesTheUsersChoices()
    {
        var off = Agent(Ubuntu, "claude", "wmine") with { Enabled = false, Executable = "/opt/claude" };
        var gone = await LinuxAgentProbe.RunAsync(new FakeLinux(), new());
        Assert.Equal(off, WslAgentCatalog.Find(WslAgentCatalog.Merge([off], Ubuntu, gone)!, Ubuntu, "claude"));
        var found = await LinuxAgentProbe.RunAsync(new FakeLinux().With("/usr/bin/claude"), new(Configured: [new("claude", "/opt/claude")]));
        var healed = WslAgentCatalog.Find(WslAgentCatalog.Merge([off], Ubuntu, found)!, Ubuntu, "claude")!;
        Assert.Equal(("wmine", "/usr/bin/claude", (bool?)false), (healed.Id, healed.Executable, healed.Enabled));
    }

    [Fact]
    public void APathLongerThanLinuxTakes_IsNotSaved()
    {
        var (longest, over) = ("/" + new string('x', 4094), "/" + new string('x', 4095));
        AgentProbeReport Found(string home, string executable) => new([new("claude", AgentProbeResult.Found, home, executable)]);
        Assert.Equal(longest, Assert.Single(WslAgentCatalog.Merge([], Ubuntu, Found("/home/me/.claude", longest))!).Executable);
        // The tool is there, but not where it can be started from.
        var claude = Assert.Single(WslAgentCatalog.Merge([], Ubuntu, Found("/home/me/.claude", over))!);
        Assert.Equal(("claude", (bool?)null), (claude.Executable, claude.Enabled));
        // Bytes count, not characters.
        Assert.Null(Assert.Single(WslAgentCatalog.Merge([], Ubuntu, Found("/home/me/.claude", "/" + new string((char)0xE9, 2048)))!).Enabled);
        Assert.Null(WslAgentCatalog.Merge([], Ubuntu, Found(over, "/usr/bin/claude")));
        var saved = Agent(Ubuntu, "claude", "wmine") with { Executable = "claude" };
        Assert.Null(WslAgentCatalog.Merge([saved], Ubuntu, Found("/home/me/.claude", over)));
    }

    // ---- over the bridge ----

    [Fact]
    public async Task TheLook_GoesOverALiveBridge_AndWithoutOneNothingIsStarted()
    {
        await using var far = await FarHost.StartAsync(Ubuntu);
        far.Machine.With("/usr/bin/codex").With("/opt/claude");
        var host = new SavedWslHost("Ubuntu", 1000, "/home/me", "0.9.80", new string('a', 64), Enabled: true, Drives: "/mnt");
        var history = new HostHistory(far);
        var report = await history.ProbeAsync(host, [Agent(Ubuntu, "claude", "wmine") with { Executable = "/opt/claude" }, Agent(Ubuntu24, "codex", "wother")]);
        Assert.Equal(["claude", "codex"], report!.Tools.Where(tool => tool.IsFound).Select(tool => tool.ToolId));
        Assert.Equal("/opt/claude", report.Tools.Single(tool => tool.ToolId == "claude").Executable);
        far.Live = false;
        Assert.Null(await history.ProbeAsync(host, []));
        Assert.Equal([BridgeKind.Probe], far.Opened);
        // Another distribution is not this one's to answer for.
        far.Live = true;
        Assert.Null(await history.ProbeAsync(host with { Distribution = "Ubuntu-24.04" }, []));
    }
}
