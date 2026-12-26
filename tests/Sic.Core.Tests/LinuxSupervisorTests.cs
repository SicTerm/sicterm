using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>How a pane's supervisor ends all its shell started, against a table of processes in memory, and how it and SicTerm know each other.</summary>
public sealed class LinuxSupervisorTests
{
    private const int Self = 100, Shell = 200;

    /// <summary>
    /// Processes that behave as Linux' do under a subreaper: one that ends leaves its children to the supervisor, a parent that lives takes
    /// its own ended children, and an ended child of the supervisor waits to be taken.
    /// </summary>
    private sealed class FakeSystem : ISupervisorSystem
    {
        public sealed class Entry
        {
            public required UnixProcess Process;
            public UnixSignal[] Ignores = [];
            public int Status;
            public Action? OnSignal;
        }

        public readonly Dictionary<int, Entry> Table = [];
        public readonly List<(TimeSpan At, int Pid, UnixSignal Signal)> Sent = [];
        /// <summary>What happens at a moment, once.</summary>
        public readonly List<(TimeSpan At, Action What)> Later = [];
        public int GroupKills;
        public Action? OnGroupKill;
        public bool Group;
        /// <summary>A kernel with no process descriptors, where only the supervisor's own children can be signalled.</summary>
        public bool NoDescriptors;
        private ulong _started = 1000;

        public FakeSystem()
        {
            Add(1, 0);
            Add(Self, 1);
            Add(Shell, Self);
        }

        public Entry Add(int pid, int parent, params UnixSignal[] ignores) => Table[pid] = new() { Process = new(pid, parent, pid, Self, 'S', _started++), Ignores = ignores };

        public void End(int pid, int status = 0)
        {
            var entry = Table[pid];
            entry.Status = status;
            foreach (var child in Table.Values.Where(child => child.Process.Parent == pid)) child.Process = child.Process with { Parent = Self };
            if (entry.Process.Parent == Self) entry.Process = entry.Process with { State = 'Z' };
            else Table.Remove(pid);
        }

        int ISupervisorSystem.Self => Self;
        public IReadOnlyCollection<UnixProcess> Processes() => [.. Table.Values.Select(entry => entry.Process)];

        public bool Signal(int pid, Func<UnixProcess, bool> still, UnixSignal signal)
        {
            if (!Table.TryGetValue(pid, out var entry) || !still(entry.Process) || NoDescriptors && entry.Process.Parent != Self) return false;
            Sent.Add((Now, pid, signal));
            entry.OnSignal?.Invoke();
            if (signal != UnixSignal.Continue && !entry.Ignores.Contains(signal) && !entry.Process.IsZombie) End(pid, (int)signal);
            return true;
        }

        public UnixReap Reap()
        {
            var children = Table.Values.Where(entry => entry.Process.Parent == Self).ToArray();
            if (children.FirstOrDefault(entry => entry.Process.IsZombie) is not { } ended) return new(children.Length > 0 ? UnixReapKind.Running : UnixReapKind.NoChildren);
            Table.Remove(ended.Process.Pid);
            return new(UnixReapKind.Ended, ended.Process.Pid, ended.Status);
        }

        public void KillGroup() { GroupKills++; OnGroupKill?.Invoke(); }
        public bool GroupIsEmpty => !Group;
        public TimeSpan Now { get; private set; }

        public Task WaitAsync(TimeSpan time)
        {
            Now += time;
            foreach (var due in Later.Where(due => due.At <= Now).ToArray()) { Later.Remove(due); due.What(); }
            return Task.CompletedTask;
        }

        public IEnumerable<(int Pid, UnixSignal Signal)> Signals => Sent.Select(sent => (sent.Pid, sent.Signal));
    }

    private static readonly UnixSignal[] Hardened = [UnixSignal.Hangup, UnixSignal.Terminate];

    [Fact]
    public async Task AShellThatExitedAlone_LeavesNothingToSignal()
    {
        var system = new FakeSystem();
        system.End(Shell, 37 << 8);
        var ending = new SupervisorShutdown(system, Shell);
        Assert.False(ending.Reap());
        Assert.True(await ending.RunAsync());
        Assert.Equal((37, 0), (ending.ExitCode, system.Sent.Count));
        Assert.Equal([1, Self], system.Table.Keys);
    }

    [Fact]
    public async Task AClosedPane_IsHungUpFirst_WithAStoppedJobWokenToHearIt()
    {
        var system = new FakeSystem();
        system.Add(201, Shell);
        var ending = new SupervisorShutdown(system, Shell);
        Assert.True(await ending.RunAsync());
        foreach (var pid in new[] { Shell, 201 })
            Assert.Equal(UnixSignal.Hangup, system.Sent.First(sent => sent.Pid == pid).Signal);
        Assert.DoesNotContain(system.Signals, sent => sent.Signal is UnixSignal.Terminate or UnixSignal.Kill);
        Assert.Equal(128 + 1, ending.ExitCode);
        Assert.Equal(0, system.GroupKills);
        // The supervisor and what is not its own were never touched.
        Assert.DoesNotContain(system.Signals, sent => sent.Pid is 1 or Self);
    }

    [Fact]
    public async Task WhatIgnoresTheHangup_IsTerminatedAfterTwoSeconds_AndKilledAfterOneMore()
    {
        var system = new FakeSystem();
        system.Add(201, Shell, UnixSignal.Hangup);
        system.Add(202, Shell, Hardened);
        Assert.True(await new SupervisorShutdown(system, Shell).RunAsync());
        TimeSpan At(int pid, UnixSignal signal) => system.Sent.First(sent => sent.Pid == pid && sent.Signal == signal).At;
        Assert.Equal(TimeSpan.Zero, At(201, UnixSignal.Hangup));
        Assert.Equal(SupervisorShutdown.HangupGrace, At(201, UnixSignal.Terminate));
        Assert.Equal(SupervisorShutdown.HangupGrace + SupervisorShutdown.TerminateGrace, At(202, UnixSignal.Kill));
        Assert.DoesNotContain((201, UnixSignal.Kill), system.Signals);
        Assert.Equal([1, Self], system.Table.Keys);
    }

    [Fact]
    public async Task ADetachedDescendant_IsFoundWhereverItWent_AndAnUnrelatedProcessIsNot()
    {
        var system = new FakeSystem();
        // Started through a parent that has gone already, in a session of its own: it is the supervisor's child now.
        system.Add(300, Shell);
        system.Add(301, 300, Hardened);
        system.Table[301].Process = system.Table[301].Process with { Session = 301, Group = 301 };
        system.Add(302, 301, Hardened);
        system.End(300);
        Assert.Equal(Self, system.Table.GetValueOrDefault(301)?.Process.Parent);
        // Another login's shell and its job, in the same session number the pane once had.
        system.Add(900, 1);
        system.Add(901, 900);
        Assert.True(await new SupervisorShutdown(system, Shell).RunAsync());
        Assert.Equal([1, Self, 900, 901], system.Table.Keys.Order());
        Assert.DoesNotContain(system.Signals, sent => sent.Pid >= 900);
    }

    [Fact]
    public async Task APidUsedAgain_IsNotSignalledForTheOneThatHadIt()
    {
        var system = new FakeSystem();
        system.Add(201, Shell, UnixSignal.Hangup);
        // The shell's end is when 201 goes too and its number is given to someone else's process.
        system.Table[Shell].OnSignal = () => { system.Table.Remove(201); system.Add(201, 1); };
        var stale = system.Table[201].Process;
        Assert.True(await new SupervisorShutdown(system, Shell).RunAsync());
        Assert.NotEqual(stale.Started, system.Table[201].Process.Started);
        Assert.DoesNotContain(system.Signals, sent => sent.Pid == 201);
    }

    [Fact]
    public async Task WhatStartsMoreAsItIsEnded_IsFollowedToTheLast()
    {
        var system = new FakeSystem();
        var next = 400;
        void Breed(int pid)
        {
            // A child of one that has just been killed is the supervisor's.
            system.Add(pid, system.Table.ContainsKey(Shell) ? Shell : Self, Hardened);
            system.Table[pid].OnSignal = () => { if (next < 410 && system.Sent[^1].Signal == UnixSignal.Kill) Breed(next++); };
        }
        Breed(next++);
        Assert.True(await new SupervisorShutdown(system, Shell).RunAsync());
        Assert.Equal(410, next);
        Assert.Equal([1, Self], system.Table.Keys.Order());
    }

    [Fact]
    public async Task AForcedClose_KillsAtOnce_AlsoInTheMiddleOfAnOrderlyOne()
    {
        var system = new FakeSystem();
        system.Add(201, Shell, Hardened);
        var ending = new SupervisorShutdown(system, Shell);
        ending.Hurry();
        Assert.True(await ending.RunAsync());
        Assert.All(system.Signals, sent => Assert.Equal(UnixSignal.Kill, sent.Signal));
        Assert.True(system.Now < TimeSpan.FromMilliseconds(100));

        system = new FakeSystem();
        system.Add(201, Shell, Hardened);
        ending = new SupervisorShutdown(system, Shell);
        system.Later.Add((TimeSpan.FromMilliseconds(500), ending.Hurry));
        Assert.True(await ending.RunAsync());
        Assert.InRange(system.Now, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(600));
        Assert.DoesNotContain(system.Signals, sent => sent.Signal == UnixSignal.Terminate);
    }

    [Fact]
    public async Task WhatCannotBeEnded_IsReportedAtEightSeconds_AndLeftAtThirty()
    {
        var system = new FakeSystem();
        system.Add(201, Shell, UnixSignal.Hangup, UnixSignal.Terminate, UnixSignal.Kill);
        var late = new List<TimeSpan>();
        Assert.False(await new SupervisorShutdown(system, Shell).RunAsync(() => late.Add(system.Now)));
        Assert.InRange(Assert.Single(late), SupervisorShutdown.Budget, SupervisorShutdown.Budget + TimeSpan.FromMilliseconds(100));
        Assert.InRange(system.Now, SupervisorShutdown.GiveUp, SupervisorShutdown.GiveUp + TimeSpan.FromMilliseconds(100));

        // One that goes in between is a whole end, only a late one.
        system = new FakeSystem();
        system.Add(201, Shell, UnixSignal.Hangup, UnixSignal.Terminate, UnixSignal.Kill);
        system.Later.Add((TimeSpan.FromSeconds(12), () => system.End(201)));
        late.Clear();
        Assert.True(await new SupervisorShutdown(system, Shell).RunAsync(() => late.Add(system.Now)));
        Assert.Single(late);
    }

    [Fact]
    public async Task AControlGroup_IsKilledWhole_AndMustBeEmptyToBeDone()
    {
        var system = new FakeSystem { Group = true };
        system.OnGroupKill = () => { if (system.GroupKills == 3) system.Group = false; };
        Assert.True(await new SupervisorShutdown(system, Shell).RunAsync());
        Assert.Equal(3, system.GroupKills);
    }

    [Theory]
    [InlineData(null)] // the pane has none, and gets none
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("")]
    public void TheProcessAtTheGate_KeepsNoDiagnosticsFiles_AndTheShellHasThePanesOwnSwitch(string? own)
    {
        const string name = "DOTNET_EnableDiagnostics";
        static string[] Text(IEnumerable<byte[]> entries) => [.. entries.Select(Encoding.UTF8.GetString).Order(StringComparer.Ordinal)];
        byte[] odd = [.. "ODD="u8, 0xFF, 0xFE];
        IReadOnlyList<byte[]> pane = [odd, .. new[] { "PATH=/bin", name + "_IPC=1", "HOME=/home/me" }.Concat(own is null ? [] : [name + "=" + own]).Select(Encoding.UTF8.GetBytes)];
        var gate = UnixEnvironment.ForGate(pane, out var kept);
        Assert.Equal(own, kept);
        Assert.Equal([name + "=0"], Text(gate).Where(entry => entry.StartsWith(name + "=", StringComparison.Ordinal)));
        // As the kernel gives it, with where the helper was unpacked.
        byte[] block = [.. gate.Append(Encoding.UTF8.GetBytes(LaunchVariables.ExtractFolder + "=/x")).SelectMany(entry => entry.Append((byte)0))];
        var shell = UnixEnvironment.FromGate(block, kept);
        Assert.Equal(Text(pane), Text(shell));
        Assert.Contains(shell, entry => entry.AsSpan().SequenceEqual(odd));
    }

    // ---- one process, and no other ----

    /// <summary>Process 201 as a kernel has it, with what was sent to it by its descriptor or by its number.</summary>
    private sealed class Calls : IProcessCalls
    {
        public int Descriptor = -1;
        public UnixProcess? Now;
        public readonly List<string> Made = [];
        public int Open(int pid) { Made.Add("open"); return Descriptor; }
        public void Close(int descriptor) => Made.Add("close");
        public UnixProcess? Look(int pid) { Made.Add("look"); return Now; }
        public bool SendTo(int descriptor, UnixSignal signal) { Made.Add("descriptor"); return true; }
        public bool Send(int pid, UnixSignal signal) { Made.Add("number"); return true; }
    }

    [Fact]
    public void WithoutAProcessDescriptor_OnlyAChildIsSignalledByNumber()
    {
        static (bool Sent, string Made) Send(int descriptor, int parent, ulong started = 5, int pid = 201)
        {
            var calls = new Calls { Descriptor = descriptor, Now = new(pid, parent, pid, Self, 'S', started) };
            return (SafeSignal.Send(calls, Self, pid, now => now.Started == 5, UnixSignal.Kill), string.Join(' ', calls.Made));
        }
        // The descriptor is taken before the look, so that they are of one process.
        Assert.Equal((true, "open look descriptor close"), Send(7, Shell));
        Assert.Equal((false, "open look close"), Send(7, Shell, started: 6));
        // A grandchild's number can be another's by the time it is used: left alone. A child's cannot, until its end is taken.
        Assert.Equal((false, "open look"), Send(-1, Shell));
        Assert.Equal((true, "open look number"), Send(-1, Self));
        Assert.Equal((false, "open look"), Send(-1, Self, started: 6));
        foreach (var never in new[] { -1, 0, 1, Self }) Assert.Equal((false, ""), Send(7, Self, pid: never));
        Assert.False(SafeSignal.Send(new Calls { Descriptor = 7 }, Self, 201, _ => true, UnixSignal.Kill));
    }

    [Fact]
    public async Task WithoutProcessDescriptors_ATreeIsEndedFromTheTop_AsEachBecomesAChild()
    {
        var system = new FakeSystem { NoDescriptors = true };
        for (var pid = 201; pid < 206; pid++) system.Add(pid, pid - 1, Hardened);
        Assert.True(await new SupervisorShutdown(system, Shell).RunAsync());
        Assert.Equal([1, Self], system.Table.Keys);
        Assert.True(system.Now < SupervisorShutdown.Budget);
    }

    // ---- the launch's control group ----

    /// <summary>A cgroup hierarchy in memory. Folders are known by the number they are opened as, so a name given to another folder shows.</summary>
    private sealed class Groups : IGroupFiles
    {
        public sealed class Node { public uint Uid = 1000; public int Mode = 0x1C0; public ulong Inode; public UnixEntryKind Kind = UnixEntryKind.Folder; public Dictionary<string, string> Files = new() { ["cgroup.kill"] = "", ["cgroup.procs"] = "", ["cgroup.events"] = "populated 0\nfrozen 0\n" }; }
        public readonly Dictionary<string, Node> Children = [];
        private readonly List<Node?> _open = [null];
        public readonly List<string> Writes = [];
        public readonly List<string> Removed = [];
        public Action<Node>? Made;
        private ulong _inode = 10;
        public Node Add(string name) => Children[name] = new() { Inode = _inode++ };
        private SafeHandle Open(Node? node) { _open.Add(node); return new SafeFileHandle(_open.Count - 1, ownsHandle: false); }
        private Node? At(SafeHandle folder) => _open[(int)folder.DangerousGetHandle()];
        public SafeHandle? OpenFolder(string path) => path == "/own" ? Open(null) : null;
        public SafeHandle? OpenFolder(SafeHandle parent, string name) => Children.TryGetValue(name, out var node) && node.Kind == UnixEntryKind.Folder ? Open(node) : null;
        public bool MakeFolder(SafeHandle parent, string name) { if (Children.ContainsKey(name)) return false; var made = Add(name); Made?.Invoke(made); return true; }
        public (UnixEntry Entry, ulong Inode) Look(SafeHandle folder, string? name = null)
        {
            var node = name is null ? At(folder) : At(folder) is { } within ? within.Files.ContainsKey(name) ? new Node { Kind = UnixEntryKind.File } : null : Children.GetValueOrDefault(name);
            return node is null ? (new(UnixEntryKind.Missing), 0) : (new(node.Kind, node.Uid, node.Mode), node.Inode);
        }
        public bool Write(SafeHandle folder, string file, string text) { Writes.Add(At(folder)!.Inode + "/" + file + "=" + text); return true; }
        public string? Read(SafeHandle folder, string file) => At(folder)!.Files.GetValueOrDefault(file);
        public void RemoveFolder(SafeHandle parent, string name) { Children.Remove(name); Removed.Add(name); }
    }

    [Fact]
    public void AControlGroupThatIsThereAlready_IsNeverTaken()
    {
        var launch = TeamIds.NewToken();
        var name = LaunchGroup.NameOf(launch);
        foreach (var kind in new[] { UnixEntryKind.Folder, UnixEntryKind.Link })
        {
            var files = new Groups();
            files.Add(name).Kind = kind;
            Assert.Null(LaunchGroup.TryCreate(files, "/own", launch, 1000));
            // Nothing was written to it, and it was not removed.
            Assert.Empty(files.Writes);
            Assert.Empty(files.Removed);
            Assert.Single(files.Children);
        }
        Assert.Null(LaunchGroup.TryCreate(new Groups(), "/elsewhere", launch, 1000));
    }

    [Fact]
    public void AControlGroup_IsUsedThroughTheFolderThatWasMade_WhateverItsNameSaysLater()
    {
        var files = new Groups();
        var launch = TeamIds.NewToken();
        var name = LaunchGroup.NameOf(launch);
        using var group = LaunchGroup.TryCreate(files, "/own", launch, 1000)!;
        var made = files.Children[name];
        Assert.True(group.TryAdd(201));
        made.Files["cgroup.events"] = "populated 1\nfrozen 0\n";
        Assert.False(group.IsEmpty);
        // The name is another group's now.
        files.Children.Remove(name);
        var other = files.Add(name);
        group.Kill();
        group.Remove();
        Assert.Equal([made.Inode + "/cgroup.procs=201", made.Inode + "/cgroup.kill=1"], files.Writes);
        Assert.Same(other, files.Children[name]);
        // Its own is removed when it still has the name.
        files.Children[name] = made;
        group.Remove();
        Assert.Equal([name], files.Removed);
        // Unreadable is not known to be empty; gone is.
        made.Files["cgroup.events"] = "";
        Assert.False(group.IsEmpty);
        made.Files.Remove("cgroup.events");
        Assert.True(group.IsEmpty);
    }

    [Fact]
    public void AControlGroupThatIsNotWhatWasAskedFor_IsNotUsed()
    {
        foreach (var (spoil, removed) in new (Action<Groups.Node>, bool)[] { (node => node.Uid = 0, false), (node => node.Mode = 0x1FF, false), (node => node.Files.Remove("cgroup.kill"), true), (node => node.Files.Remove("cgroup.events"), true) })
        {
            var files = new Groups { Made = spoil };
            Assert.Null(LaunchGroup.TryCreate(files, "/own", TeamIds.NewToken(), 1000));
            Assert.Empty(files.Writes);
            Assert.Equal(removed ? 1 : 0, files.Removed.Count);
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(37 << 8, 37)]
    [InlineData(255 << 8, 255)]
    [InlineData(2, 130)]
    [InlineData(9, 137)]
    [InlineData(11 | 0x80, 139)] // with a core dump
    public void AWaitStatus_IsTheShellsExitCode(int status, int code) => Assert.Equal(code, SupervisorShutdown.CodeOf(status));

    [Fact]
    public void AStatLine_IsReadPastWhateverAProgramCallsItself()
    {
        const string rest = " S 100 200 150 34816 200 4194304 1 2 3 4 5 6 7 8 20 0 1 0 987654321 1000000 200";
        foreach (var name in new[] { "bash", "a b", "x) S 1 1 1 (y", "" })
        {
            Assert.True(UnixProcess.TryParse("200 (" + name + ")" + rest + "\n", out var process));
            Assert.Equal(new(200, 100, 200, 150, 'S', 987654321), process);
        }
        foreach (var bad in new[] { null, "", "200", "200 (bash)", "200 (bash) S 100 200", "x (bash)" + rest, "200 bash" + rest }) Assert.False(UnixProcess.TryParse(bad, out _));
        Assert.True(new UnixProcess(1, 1, 1, 1, 'Z', 1).IsZombie);
        // A table read while it changes can have a loop in it.
        Assert.Equal([2, 3], UnixProcess.Descendants([new(2, 1, 0, 0, 'S', 1), new(3, 2, 0, 0, 'S', 1), new(1, 3, 0, 0, 'S', 1), new(9, 8, 0, 0, 'S', 1)], 1).Select(process => process.Pid));
    }

    // ---- who is at the other end ----

    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");
    private static readonly LaunchBinding Binding = new(Ubuntu, Bridges.Instance, "p1", BridgeProtocol.NewGeneration(), 1);

    private static (Task<bool> Serving, DuplexStream Near, TeamLineReader Reader) Attach(SupervisorDesk desk, HostTarget? host = null, string instance = Bridges.Instance, uint uid = 1000)
    {
        var (near, far) = Bridges.Duplex();
        return (desk.ServeAsync(far, host ?? Ubuntu, instance, uid), near, new(near));
    }

    [Fact]
    public async Task ASupervisor_AttachesAgainOverTheNextBridge_AndIsAskedAndHeardThere()
    {
        var desk = new SupervisorDesk(new ManualTime());
        var launch = TeamIds.NewToken();
        var key = desk.Expect(launch, Binding, 1000);
        var pane = desk.Find(launch)!;
        Assert.False(await pane.EndAsync(now: false));

        var (serving, near, reader) = Attach(desk);
        Assert.True(await SupervisorChannel.AttachAsync(near, reader, launch, key, 4242, CancellationToken.None).WaitAsync(Bridges.Plumbing));
        await Bridges.UntilAsync(() => pane.IsAttached, "The attachment");
        Assert.Equal(4242, pane.Shell);
        // The bridge goes; the shell does not.
        near.Dispose();
        await serving.WaitAsync(Bridges.Plumbing);
        await Bridges.UntilAsync(() => !pane.IsAttached, "The end of the attachment");
        Assert.False(pane.Exited.IsCompleted);

        (serving, near, reader) = Attach(desk);
        Assert.True(await SupervisorChannel.AttachAsync(near, reader, launch, key, 4242, CancellationToken.None).WaitAsync(Bridges.Plumbing));
        await Bridges.UntilAsync(() => pane.IsAttached, "The second attachment");
        Assert.True(await pane.EndAsync(now: false).WaitAsync(Bridges.Plumbing));
        Assert.True(await pane.EndAsync(now: true).WaitAsync(Bridges.Plumbing));
        foreach (var expected in new[] { SupervisorMessage.Close, SupervisorMessage.Kill })
            Assert.Equal(expected, (await BridgeLines.ReadAsync<SupervisorMessage>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!.Type);
        await BridgeLines.WriteAsync(near, new SupervisorMessage(SupervisorMessage.Exited, launch, Code: 129, Clean: true), CancellationToken.None);
        Assert.Equal(new SupervisorExit(129, true), await pane.Exited.WaitAsync(Bridges.Plumbing));
        Assert.True(await serving.WaitAsync(Bridges.Plumbing));
    }

    [Fact]
    public async Task OneWithoutTheKey_IsNotAttached_NorIsOneOfAnotherHostInstanceOrUser()
    {
        var desk = new SupervisorDesk(new ManualTime());
        var launch = TeamIds.NewToken();
        var key = desk.Expect(launch, Binding, 1000);
        async Task RefusedAsync((Task<bool> Serving, DuplexStream Near, TeamLineReader Reader) end, string with, string asked)
        {
            var attaching = SupervisorChannel.AttachAsync(end.Near, end.Reader, asked, with, 1, CancellationToken.None);
            // Refused on whichever side sees it first; a supervisor stops when SicTerm's proof is not of its key.
            var attached = false;
            try { attached = await attaching.WaitAsync(Bridges.Plumbing); } catch (IOException) { }
            Assert.False(attached);
            end.Near.Dispose();
            Assert.False(await end.Serving.WaitAsync(Bridges.Plumbing));
            Assert.False(desk.Find(launch)!.IsAttached);
        }
        await RefusedAsync(Attach(desk), SupervisorDesk.NewKey(), launch);
        desk.Forget("never known");
        foreach (var other in new[] { Attach(desk, host: HostTarget.Wsl("Debian")), Attach(desk, instance: "ffffffffffffffffffff"), Attach(desk, uid: 0) })
        {
            await BridgeLines.WriteAsync(other.Near, new SupervisorMessage(SupervisorMessage.Attach, launch, TeamIds.NewToken()), CancellationToken.None);
            Assert.False(await other.Serving.WaitAsync(Bridges.Plumbing));
        }
        // The key itself still serves the one that has it.
        var good = Attach(desk);
        Assert.True(await SupervisorChannel.AttachAsync(good.Near, good.Reader, launch, key, 1, CancellationToken.None).WaitAsync(Bridges.Plumbing));
    }

    [Fact]
    public async Task AProofHeardOnce_IsGoodForNoOtherConnection()
    {
        var desk = new SupervisorDesk(new ManualTime());
        var launch = TeamIds.NewToken();
        var key = desk.Expect(launch, Binding, 1000);
        // What a supervisor said, as someone listening to it has it.
        var heard = new List<string>();
        var (first, near, reader) = Attach(desk);
        var (toSupervisor, supervisorSide) = Bridges.Duplex();
        using var supervisorReader = new TeamLineReader(supervisorSide);
        using var relayReader = new TeamLineReader(toSupervisor);
        var attaching = SupervisorChannel.AttachAsync(supervisorSide, supervisorReader, launch, key, 1, CancellationToken.None);
        async Task PassAsync(TeamLineReader from, Stream to, bool keep)
        {
            var line = (await from.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing))!;
            if (keep) heard.Add(line);
            await TeamProtocol.WriteLineAsync(to, line, CancellationToken.None);
        }
        await PassAsync(relayReader, near, keep: true);
        await PassAsync(reader, toSupervisor, keep: false);
        await PassAsync(relayReader, near, keep: true);
        Assert.True(await attaching.WaitAsync(Bridges.Plumbing));
        Assert.DoesNotContain(heard, line => line.Contains(key, StringComparison.Ordinal));

        var (serving, replay, _) = Attach(desk);
        foreach (var line in heard) await replay.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        Assert.False(await serving.WaitAsync(Bridges.Plumbing));
        Assert.False(first.IsCompleted);
    }
}
