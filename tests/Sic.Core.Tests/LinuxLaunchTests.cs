using System.Text;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>How a pane's shell is started on a Linux host: who may redeem the launch, once, and what the shell then begins with.</summary>
public sealed class LinuxLaunchTests
{
    private const uint Me = 1000;
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");
    private static readonly string Generation = BridgeProtocol.NewGeneration();
    private static readonly LaunchBinding Binding = new(Ubuntu, Bridges.Instance, "p1", Generation, 1);
    private static readonly LaunchDescriptor Shell = new("/home/me/a project", Team: new("wsl:Ubuntu:p1", TeamIds.NewToken()));

    private static LaunchRequest Request(LaunchTicket ticket) => new(ticket.Id, Bridges.Instance, ticket.Proof);

    [Fact]
    public async Task OfManyThatRedeemALaunchAtOnce_OneHasIt()
    {
        var registry = new LaunchRegistry(new ManualTime());
        for (var round = 0; round < 50; round++)
        {
            var ticket = registry.Register(Binding, Me, Shell);
            using var start = new Barrier(8);
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                return (Refusal: registry.Redeem(Ubuntu, Generation, Me, Request(ticket), out var descriptor), descriptor);
            }, TaskCreationOptions.LongRunning)));
            Assert.Same(Shell, results.Single(result => result.Refusal == LaunchRefusal.None).descriptor);
            Assert.All(results.Where(result => result.Refusal != LaunchRefusal.None), result => { Assert.Equal(LaunchRefusal.Used, result.Refusal); Assert.Null(result.descriptor); });
        }
    }

    [Fact]
    public void ALaunch_IsRedeemedOnlyAsItWasRegistered_AndARefusalDoesNotUseItUp()
    {
        var registry = new LaunchRegistry(new ManualTime());
        var ticket = registry.Register(Binding, Me, Shell);
        var request = Request(ticket);
        LaunchRefusal Redeem(HostTarget? host = null, string? generation = null, uint uid = Me, LaunchRequest? asked = null) => registry.Redeem(host ?? Ubuntu, generation ?? Generation, uid, asked ?? request, out _);
        Assert.Equal(LaunchRefusal.WrongHost, Redeem(host: HostTarget.Wsl("Debian")));
        Assert.Equal(LaunchRefusal.WrongHost, Redeem(host: HostTarget.Local));
        Assert.Equal(LaunchRefusal.WrongGeneration, Redeem(generation: BridgeProtocol.NewGeneration()));
        Assert.Equal(LaunchRefusal.WrongUser, Redeem(uid: 0));
        Assert.Equal(LaunchRefusal.WrongInstance, Redeem(asked: request with { Instance = "ffffffffffffffffffff" }));
        Assert.Equal(LaunchRefusal.WrongProof, Redeem(asked: request with { Proof = ticket.Proof[..^1] + (ticket.Proof[^1] == '0' ? '1' : '0') }));
        Assert.Equal(LaunchRefusal.WrongProof, Redeem(asked: request with { Proof = "" }));
        Assert.Equal(LaunchRefusal.Unknown, Redeem(asked: request with { Launch = TeamIds.NewToken() }));
        Assert.Equal(LaunchRefusal.None, Redeem());
        Assert.Equal(LaunchRefusal.Used, Redeem());
        Assert.Throws<ArgumentException>(() => registry.Register(Binding with { Host = HostTarget.Local }, Me, Shell));
        Assert.Throws<ArgumentException>(() => registry.Register(Binding, Me, Shell with { Folder = "relative" }));
    }

    [Fact]
    public async Task ALaunch_LastsThirtySeconds_ByTheClockNobodySets()
    {
        var time = new ManualTime();
        var registry = new LaunchRegistry(time);
        var (first, second) = (registry.Register(Binding, Me, Shell), registry.Register(Binding, Me, Shell));
        // Setting the PC's clock back does not lengthen it.
        time.SetWall(TimeSpan.FromHours(-5));
        time.Advance(LaunchRegistry.Lifetime - TimeSpan.FromMilliseconds(1));
        Assert.Equal(LaunchRefusal.None, registry.Redeem(Ubuntu, Generation, Me, Request(first), out _));
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.NotEqual(LaunchRefusal.None, registry.Redeem(Ubuntu, Generation, Me, Request(second), out _));
        Assert.Equal(LaunchState.Expired, (await second.Outcome.WaitAsync(Bridges.Plumbing)).State);
        // One redeemed in time is not expired while its shell starts.
        Assert.False(first.Outcome.IsCompleted);
    }

    [Fact]
    public async Task APaneClosedBeforeItsShellStarts_CancelsTheLaunch()
    {
        var registry = new LaunchRegistry(new ManualTime());
        var ticket = registry.Register(Binding, Me, Shell);
        registry.Cancel(ticket.Id);
        registry.Cancel(ticket.Id);
        Assert.Equal(LaunchState.Cancelled, (await ticket.Outcome.WaitAsync(Bridges.Plumbing)).State);
        Assert.Equal(LaunchRefusal.Unknown, registry.Redeem(Ubuntu, Generation, Me, Request(ticket), out _));
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public void TheCommandLine_HoldsNoSecret_AndNothingPrintsOne()
    {
        var registry = new LaunchRegistry(new ManualTime());
        var ticket = registry.Register(Binding, Me, Shell);
        Assert.Equal(["run", "--instance", Bridges.Instance, "--launch", ticket.Id], ticket.Arguments);
        var printed = string.Join(' ', [.. ticket.Arguments, ticket.ToString(), Shell.ToString(), Shell.Team!.ToString(), Request(ticket).ToString(),
            new LaunchAnswer(Shell, ticket.Proof).ToString(), new SupervisorMessage(SupervisorMessage.Attached, ticket.Id, Mac: ticket.Proof).ToString()]);
        Assert.DoesNotContain(ticket.Proof, printed);
        Assert.DoesNotContain(Shell.Team!.Token, printed);
        Assert.Equal((32, 64), (ticket.Id.Length, ticket.Proof.Length));

        Assert.True(LaunchVariables.TryParse([.. ticket.Arguments.Skip(1)], out var instance, out var launch));
        Assert.Equal((Bridges.Instance, ticket.Id), (instance, launch));
        foreach (var bad in new string[][] { [], ["--launch", ticket.Id], ["--instance", Bridges.Instance, "--launch", ticket.Id, "--proof", "x"], ["--instance", "../x", "--launch", ticket.Id], ["--instance", Bridges.Instance, "--launch", "x"], ["--instance", Bridges.Instance, "--instance", Bridges.Instance] })
            Assert.False(LaunchVariables.TryParse(bad, out _, out _));
    }

    // ---- the exchange over a stream ----

    /// <summary>Serves one redemption and gives the other end of its stream.</summary>
    private static (Task<LaunchRefusal> Serving, DuplexStream Client, TeamLineReader Reader) Serve(LaunchRegistry registry, uint uid = Me)
    {
        var (near, far) = Bridges.Duplex();
        return (registry.ServeAsync(far, Ubuntu, Generation, uid), near, new(near));
    }

    [Fact]
    public async Task WhatAFailedStartSays_IsOneLine_AndNotTooLong()
    {
        var registry = new LaunchRegistry(new ManualTime());
        var ticket = registry.Register(Binding, Me, Shell);
        var (serving, client, reader) = Serve(registry);
        await BridgeLines.WriteAsync(client, Request(ticket), CancellationToken.None);
        await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing);
        await BridgeLines.WriteAsync(client, new LaunchResult(Exit: 126, Message: "No\r\nshell\x1b[0m: " + new string('x', 5000)), CancellationToken.None);
        var outcome = await ticket.Outcome.WaitAsync(Bridges.Plumbing);
        await serving.WaitAsync(Bridges.Plumbing);
        Assert.Equal((LaunchState.Failed, 126, HostText.NoticeLength), (outcome.State, outcome.Exit!.Value, outcome.Message!.Length));
        Assert.StartsWith("No shell[0m: xxx", outcome.Message);
    }

    [Fact]
    public async Task ALaunchTooLongToSend_IsNeverRegistered_AndOneFoundSoLater_IsOver()
    {
        var desk = new SupervisorDesk(new ManualTime());
        var registry = new LaunchRegistry(new ManualTime(), desk);
        LaunchDescriptor With(string value) => Shell with { Environment = new Dictionary<string, string> { ["LONG"] = value } };
        Assert.Throws<ArgumentException>(() => registry.Register(Binding, Me, With(new('x', TeamProtocol.MaxLine))));
        // What counts is its length as it is sent: each of these characters is six there.
        Assert.Throws<ArgumentException>(() => registry.Register(Binding, Me, With(new('\u0001', TeamProtocol.MaxLine / 5))));
        Assert.Equal(0, registry.Count);

        // The longest there is still goes, the supervisor's key with it.
        var room = TeamProtocol.MaxLine - 1 - BridgeLines.LineOf(new LaunchAnswer(With(""), SupervisorDesk.NewKey())).Length;
        Assert.Throws<ArgumentException>(() => registry.Register(Binding, Me, With(new('x', room + 1))));
        var longest = registry.Register(Binding, Me, With(new('x', room)));
        var (serving, client, reader) = Serve(registry);
        await BridgeLines.WriteAsync(client, Request(longest), CancellationToken.None);
        Assert.Equal(room, (await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!.Launch!.Environment!["LONG"].Length);
        await BridgeLines.WriteAsync(client, new LaunchResult(4242), CancellationToken.None);
        Assert.Equal(LaunchState.Started, (await longest.Outcome.WaitAsync(Bridges.Plumbing)).State);
        await serving.WaitAsync(Bridges.Plumbing);

        // One that grew after it was registered: used up, and over at once, with no supervisor waited for.
        var environment = new Dictionary<string, string>();
        var ticket = registry.Register(Binding, Me, Shell with { Environment = environment });
        environment["LONG"] = new('x', TeamProtocol.MaxLine);
        (serving, client, reader) = Serve(registry);
        await BridgeLines.WriteAsync(client, Request(ticket), CancellationToken.None);
        Assert.Equal(LaunchRegistry.RefusedText, (await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!.Refused);
        Assert.Equal(LaunchRefusal.Unsendable, await serving.WaitAsync(Bridges.Plumbing));
        var outcome = await ticket.Outcome.WaitAsync(Bridges.Plumbing);
        Assert.Equal((LaunchState.Failed, true), (outcome.State, outcome.Message is not null));
        Assert.Null(desk.Find(ticket.Id));
        Assert.Equal(0, registry.Count);
    }

    [Theory]
    [InlineData(4242, null, LaunchState.Started)]
    [InlineData(null, 127, LaunchState.Failed)]
    public async Task ARedemption_GivesTheLaunch_AndHearsWhatCameOfIt(int? shell, int? exit, LaunchState state)
    {
        var (registry, desk) = (default(LaunchRegistry)!, new SupervisorDesk(new ManualTime()));
        registry = new(new ManualTime(), desk);
        var ticket = registry.Register(Binding, Me, Shell);
        var (serving, client, reader) = Serve(registry);
        await BridgeLines.WriteAsync(client, Request(ticket), CancellationToken.None);
        var answer = (await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!;
        Assert.Equal((Shell.Folder, Shell.Team, (string?)null), (answer.Launch!.Folder, answer.Launch.Team, answer.Refused));
        Assert.Equal(desk.Find(ticket.Id)!.Key, answer.SupervisorKey);
        Assert.False(ticket.Outcome.IsCompleted);
        await BridgeLines.WriteAsync(client, new LaunchResult(shell, exit, exit is null ? null : "No shell."), CancellationToken.None);
        var outcome = await ticket.Outcome.WaitAsync(Bridges.Plumbing);
        Assert.Equal((state, shell, exit), (outcome.State, outcome.Shell, outcome.Exit));
        Assert.Equal(LaunchRefusal.None, await serving.WaitAsync(Bridges.Plumbing));
        // A shell that did not start has no supervisor to wait for.
        Assert.Equal(shell is not null, desk.Find(ticket.Id) is not null);
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task ARefusedRedemption_IsNotToldWhy()
    {
        var registry = new LaunchRegistry(new ManualTime());
        var ticket = registry.Register(Binding, Me, Shell);
        foreach (var (request, uid, why) in new[] { (Request(ticket) with { Proof = new string('0', 64) }, Me, LaunchRefusal.WrongProof), (Request(ticket), 1001u, LaunchRefusal.WrongUser), (Request(ticket) with { Launch = TeamIds.NewToken() }, Me, LaunchRefusal.Unknown) })
        {
            var (serving, client, reader) = Serve(registry, uid);
            await BridgeLines.WriteAsync(client, request, CancellationToken.None);
            var answer = (await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!;
            Assert.Equal((null, null, LaunchRegistry.RefusedText), (answer.Launch, answer.SupervisorKey, answer.Refused));
            Assert.Equal(why, await serving.WaitAsync(Bridges.Plumbing));
        }
        Assert.False(ticket.Outcome.IsCompleted);
    }

    /// <summary>A stream that says one thing and takes nothing.</summary>
    private sealed class Deaf(byte[] says) : MemoryStream(says)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("Gone.");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new IOException("Gone.");
    }

    [Fact]
    public async Task ARefusalThatCannotBeSent_LeavesTheLaunchToTheOneItIsFor()
    {
        var registry = new LaunchRegistry(new ManualTime());
        var ticket = registry.Register(Binding, Me, Shell);
        Task<LaunchRefusal> Refused(LaunchRequest request) => registry.ServeAsync(new Deaf(Encoding.UTF8.GetBytes(BridgeLines.LineOf(request) + "\n")), Ubuntu, Generation, Me).WaitAsync(Bridges.Plumbing);
        // Before it is redeemed, and while the one that redeemed it starts its shell.
        Assert.Equal(LaunchRefusal.WrongProof, await Refused(Request(ticket) with { Proof = new string('0', 64) }));
        Assert.False(ticket.Outcome.IsCompleted);
        var (serving, client, reader) = Serve(registry);
        await BridgeLines.WriteAsync(client, Request(ticket), CancellationToken.None);
        Assert.NotNull((await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!.Launch);
        Assert.Equal(LaunchRefusal.Used, await Refused(Request(ticket)));
        Assert.False(ticket.Outcome.IsCompleted);
        await BridgeLines.WriteAsync(client, new LaunchResult(4242), CancellationToken.None);
        Assert.Equal((LaunchState.Started, 4242), await ticket.Outcome.WaitAsync(Bridges.Plumbing) is var outcome ? (outcome.State, outcome.Shell!.Value) : default);
        await serving.WaitAsync(Bridges.Plumbing);
    }

    [Fact]
    public async Task AConnectionLostAfterTheLaunchWasGiven_LeavesItLost_AndNotToBeHadAgain()
    {
        var registry = new LaunchRegistry(new ManualTime());
        var ticket = registry.Register(Binding, Me, Shell);
        var (serving, client, reader) = Serve(registry);
        await BridgeLines.WriteAsync(client, Request(ticket), CancellationToken.None);
        await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing);
        client.Dispose();
        Assert.Equal(LaunchState.Lost, (await ticket.Outcome.WaitAsync(Bridges.Plumbing)).State);
        await serving.WaitAsync(Bridges.Plumbing);
        Assert.Equal(LaunchRefusal.Unknown, registry.Redeem(Ubuntu, Generation, Me, Request(ticket), out _));
    }

    [Theory]
    [InlineData(null)] // the connection ended
    [InlineData("{}\n")] // an answer that says neither
    public async Task AShellWhoseStartWasLost_CanStillBeReachedByItsSupervisor(string? last)
    {
        var desk = new SupervisorDesk(new ManualTime());
        var registry = new LaunchRegistry(new ManualTime(), desk);
        var ticket = registry.Register(Binding, Me, Shell);
        var (serving, client, reader) = Serve(registry);
        await BridgeLines.WriteAsync(client, Request(ticket), CancellationToken.None);
        var key = (await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!.SupervisorKey!;
        if (last is not null) await client.WriteAsync(Encoding.UTF8.GetBytes(last));
        client.EndWrites();
        Assert.Equal(LaunchState.Lost, (await ticket.Outcome.WaitAsync(Bridges.Plumbing)).State);
        await serving.WaitAsync(Bridges.Plumbing);

        // Its shell did run, and the supervisor comes back over the next bridge.
        var (near, far) = Bridges.Duplex();
        var attached = desk.ServeAsync(far, Ubuntu, Bridges.Instance, Me);
        using var again = new TeamLineReader(near);
        Assert.True(await SupervisorChannel.AttachAsync(near, again, ticket.Id, key, 4242, CancellationToken.None).WaitAsync(Bridges.Plumbing));
        await Bridges.UntilAsync(() => desk.Find(ticket.Id)!.IsAttached, "The supervisor's return");
        Assert.Equal(4242, desk.Find(ticket.Id)!.Shell);
        near.Dispose();
        await attached.WaitAsync(Bridges.Plumbing);
    }

    [Fact]
    public async Task CancellingALaunch_ForgetsItsSupervisor_ButNotOnceItsShellRuns()
    {
        var desk = new SupervisorDesk(new ManualTime());
        var registry = new LaunchRegistry(new ManualTime(), desk);
        foreach (var runs in new[] { false, true })
        {
            var ticket = registry.Register(Binding, Me, Shell);
            var (serving, client, reader) = Serve(registry);
            await BridgeLines.WriteAsync(client, Request(ticket), CancellationToken.None);
            await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing);
            if (runs)
            {
                await BridgeLines.WriteAsync(client, new LaunchResult(4242), CancellationToken.None);
                await ticket.Outcome.WaitAsync(Bridges.Plumbing);
            }
            registry.Cancel(ticket.Id);
            Assert.Equal(runs, desk.Find(ticket.Id) is not null);
            client.EndWrites();
            await serving.WaitAsync(Bridges.Plumbing);
        }
    }

    [Theory]
    [InlineData("wsl:Ubuntu:p1", true)]
    [InlineData("p1", true)] // bare is on the host it is started on
    [InlineData("wsl:Ubuntu:p2", false)]
    [InlineData("p2", false)]
    [InlineData("wsl:Debian:p1", false)]
    [InlineData("local:p1", false)]
    [InlineData("local:wsl:Ubuntu:p1", false)]
    [InlineData("wsl:Ubuntu: p1", false)]
    [InlineData("", false)]
    public void APane_IsStartedWithItsOwnRightsAlone(string named, bool taken)
    {
        var registry = new LaunchRegistry(new ManualTime());
        var descriptor = Shell with { Team = new(named, TeamIds.NewToken()) };
        if (taken) Assert.NotNull(registry.Register(Binding, Me, descriptor));
        else
        {
            Assert.DoesNotContain(descriptor.Team.Token, Assert.Throws<ArgumentException>(() => registry.Register(Binding, Me, descriptor)).ToString());
            Assert.Equal(0, registry.Count);
        }
        // Nor by the side door.
        Assert.Throws<ArgumentException>(() => registry.Register(Binding, Me, new("/home/me", Environment: new Dictionary<string, string> { [TeamVariables.Pane] = named })));
    }

    // ---- the gate the shell's process waits at ----

    /// <summary>A shell's process that says what a test has it say; at the end of that its pipe closes, or stays open and silent.</summary>
    private sealed class Pipes(ManualTime time, byte[] says, bool closes = true, bool alive = true, int fails = 0, TimeSpan delay = default) : IGatePipes
    {
        private int _at;
        public int Released { get; private set; }
        public int Read(Span<byte> buffer, TimeSpan wait, out int error)
        {
            error = 0;
            if (_at == says.Length)
            {
                if (fails != 0) { error = fails; return -1; }
                time.Advance(delay);
                if (closes) return 0;
                time.Advance(TimeSpan.FromSeconds(1) < wait ? TimeSpan.FromSeconds(1) : wait);
                return -1;
            }
            // A byte at a time, as a pipe may give them.
            buffer[0] = says[_at++];
            return 1;
        }
        public bool Release() { Released++; return alive; }
    }

    private static byte[] Says(params (GateFrame Frame, int Error)[] frames) => [.. frames.SelectMany(frame => LaunchGate.Encode(frame.Frame, frame.Error))];

    private static (GateResult Result, int Released, TimeSpan Took) Start(byte[] says, bool closes = true, bool alive = true)
    {
        var time = new ManualTime();
        var pipes = new Pipes(time, says, closes, alive);
        var gate = new LaunchGate(pipes, time);
        var result = gate.WaitReady() ?? gate.Release();
        return (result, pipes.Released, TimeSpan.FromTicks(time.GetTimestamp()));
    }

    [Fact]
    public void AShellHasStarted_OnlyWhenItsPipeClosesAfterItsLastStep()
    {
        var (waiting, starting) = ((GateFrame.Waiting, 0), (GateFrame.Starting, 0));
        Assert.Equal((new GateResult(GateState.Started), 1), Start(Says(waiting, starting)) is var good ? (good.Result, good.Released) : default);
        // Gone before it was at the gate: it is not let go on, and no shell is said to run.
        Assert.Equal((new GateResult(GateState.Broken), 0), Start([]) is var early ? (early.Result, early.Released) : default);
        // Gone after it, before it was to become the shell.
        Assert.Equal(GateState.Broken, Start(Says(waiting)).Result.State);
        Assert.Equal(GateState.Broken, Start(Says(waiting, starting), alive: false).Result.State);
        // Steps out of order, or that are none.
        foreach (var says in new[] { Says(starting), Says(waiting, waiting), Says(waiting, starting, starting), [99], [.. Says(waiting), 99] }) Assert.Equal(GateState.Broken, Start(says).Result.State);
    }

    [Theory]
    [InlineData(2, 127)] // ENOENT
    [InlineData(13, 126)] // EACCES
    [InlineData(8, 126)] // ENOEXEC
    public void AShellThatCannotRun_IsToldByItsErrno(int error, int code)
    {
        var says = Says((GateFrame.Waiting, 0), (GateFrame.Starting, 0), (GateFrame.Failed, error));
        var result = Start(says).Result;
        Assert.Equal((new GateResult(GateState.NotRun, error), code), (result, result.ExitCode));
        // Cut off in the middle of saying so, it is still not a start.
        for (var kept = says.Length - 1; kept > 2; kept--) Assert.Equal((GateState.Broken, 125), Start(says[..kept]).Result is var cut ? (cut.State, cut.ExitCode) : default);
    }

    [Fact]
    public void AStartThatHangs_IsGivenUpAtOneDeadline_WhereverItHangs()
    {
        foreach (var says in new[] { [], Says((GateFrame.Waiting, 0)), Says((GateFrame.Waiting, 0), (GateFrame.Starting, 0)), Says((GateFrame.Waiting, 0), (GateFrame.Starting, 0), (GateFrame.Failed, 2))[..4] })
        {
            var (result, _, took) = Start(says, closes: false);
            Assert.NotEqual(GateState.Started, result.State);
            Assert.Equal((125, LaunchGate.Limit), (result.ExitCode, took));
        }
    }

    [Fact]
    public void AStartThatIsLate_IsNotLetGo_NorTakenForStarted()
    {
        var says = Says((GateFrame.Waiting, 0), (GateFrame.Starting, 0));
        // The supervisor itself was held up between the process being ready and its release: to the tick, and well past.
        foreach (var (held, state, released) in new[] { (LaunchGate.Limit - TimeSpan.FromTicks(1), GateState.Started, 1), (LaunchGate.Limit, GateState.Late, 0), (LaunchGate.Limit * 6, GateState.Late, 0) })
        {
            var time = new ManualTime();
            var pipes = new Pipes(time, says);
            var gate = new LaunchGate(pipes, time);
            Assert.Null(gate.WaitReady());
            time.Advance(held);
            Assert.Equal((new GateResult(state), released), (gate.Release(), pipes.Released));
        }
        // The pipe closed, but was heard to only after the deadline.
        var late = new ManualTime();
        var slow = new LaunchGate(new Pipes(late, says, delay: LaunchGate.Limit), late);
        Assert.Null(slow.WaitReady());
        Assert.Equal((GateState.Late, 125), slow.Release() is var result ? (result.State, result.ExitCode) : default);
    }

    [Fact]
    public void AStatusPipeThatCannotBeRead_IsNotOneThatClosed()
    {
        const int failed = 5; // EIO
        foreach (var says in new[] { [], Says((GateFrame.Waiting, 0)), Says((GateFrame.Waiting, 0), (GateFrame.Starting, 0)), Says((GateFrame.Waiting, 0), (GateFrame.Starting, 0), (GateFrame.Failed, 2))[..4] })
        {
            var time = new ManualTime();
            var gate = new LaunchGate(new Pipes(time, says, fails: failed), time);
            var result = gate.WaitReady() ?? gate.Release();
            Assert.Equal((new GateResult(GateState.Unheard, failed), 125), (result, result.ExitCode));
            // Known at once, not at the deadline.
            Assert.Equal(0, time.GetTimestamp());
        }
    }

    [Fact]
    public void DescriptorsThatCannotBeClosedOff_StopTheStart()
    {
        const int status = 199, noSuchCall = 38, notOpen = 9, refused = 1;
        var set = new List<int>();
        int Protect(int range, Func<int, int> answer) { set.Clear(); return LaunchGate.Protect(() => range, () => [0, 1, 2, 5, 198, status, 7], one => { set.Add(one); return answer(one); }, status); }
        // All at once where the kernel can, and the one that matters by itself besides.
        Assert.Equal(0, Protect(0, _ => 0));
        Assert.Equal([status], set);
        // One by one where it cannot, but for the terminal's.
        foreach (var range in new[] { noSuchCall, 22, refused })
        {
            Assert.Equal(0, Protect(range, one => one == 7 ? notOpen : 0));
            Assert.Equal([5, 198, status, 7, status], set);
        }
        Assert.Equal(refused, Protect(noSuchCall, one => one == 5 ? refused : 0));
        // A status pipe that is not there is no pipe that is safe.
        Assert.Equal(notOpen, Protect(0, _ => notOpen));
        Assert.Equal(notOpen, Protect(noSuchCall, one => one == status ? notOpen : 0));
        var stopped = Start(Says((GateFrame.Unprotected, refused)));
        Assert.Equal((new GateResult(GateState.Unprotected, refused), 125, 0), (stopped.Result, stopped.Result.ExitCode, stopped.Released));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}\n")]
    [InlineData("not json\n")]
    [InlineData("{\"launch\":\"a\"}\n")]
    public async Task WhatIsNoRequest_IsDropped(string sent)
    {
        var (serving, client, _) = Serve(new LaunchRegistry(new ManualTime()));
        await client.WriteAsync(Encoding.UTF8.GetBytes(sent));
        client.EndWrites();
        Assert.Equal(LaunchRefusal.Unknown, await serving.WaitAsync(Bridges.Plumbing));
    }

    // ---- the shell's environment ----

    private static string[] Text(IReadOnlyList<byte[]> environment) => [.. environment.Select(entry => Encoding.UTF8.GetString(entry))];

    [Fact]
    public void ThePanesEnvironment_IsTheUsersOwn_WithTheTerminals()
    {
        var set = UnixEnvironment.ForPane(Shell with { Environment = new Dictionary<string, string> { ["EDITOR"] = "vi", ["TERM"] = "dumb", [LaunchVariables.Proof] = "x" } }, Bridges.Socket);
        Assert.Equal(("xterm-256color", "truecolor", "SIC", Shell.Folder, "vi"), (set["TERM"], set["COLORTERM"], set["TERM_PROGRAM"], set["TERMINAL_CWD"], set["EDITOR"]));
        Assert.Equal((Shell.Team!.Pane, Bridges.Socket, Shell.Team.Token), (set[TeamVariables.Pane], set[TeamVariables.Pipe], set[TeamVariables.Token]));
        Assert.False(set.ContainsKey(LaunchVariables.Proof));
        // A pane without tools has none of another's.
        Assert.False(UnixEnvironment.ForPane(new("/"), Bridges.Socket).ContainsKey(TeamVariables.Token));

        var block = Encoding.UTF8.GetBytes("HOME=/home/me\0TERM=linux\0PATH=/usr/bin:/bin\0" + LaunchVariables.Proof + "=\0\0\0\0" + TeamVariables.Token + "=old\0" + LaunchVariables.ExtractFolder + "=/x\0EMPTY=\0odd\0LAST=a=b\0");
        var environment = Text(UnixEnvironment.Compose(block, LaunchVariables.Bootstrap, UnixEnvironment.ForPane(new("/srv"), Bridges.Socket), ["/opt/sicterm"]));
        Assert.Contains("HOME=/home/me", environment);
        Assert.Contains("EMPTY=", environment);
        Assert.Contains("LAST=a=b", environment);
        Assert.Contains("PATH=/opt/sicterm:/usr/bin:/bin", environment);
        Assert.Equal(["TERM=xterm-256color"], environment.Where(entry => entry.StartsWith("TERM=", StringComparison.Ordinal)));
        Assert.DoesNotContain(environment, entry => entry.StartsWith(LaunchVariables.Proof, StringComparison.Ordinal) || entry.StartsWith(TeamVariables.Token, StringComparison.Ordinal) || entry.StartsWith(LaunchVariables.ExtractFolder, StringComparison.Ordinal));
    }

    [Fact]
    public void AVariableThatIsNotUtf8_IsPassedOnByteForByte_AndPathIsNeverLost()
    {
        byte[] odd = [.. "ODD="u8, 0xFF, 0xFE, 0x80];
        Assert.Contains(UnixEnvironment.Compose([.. odd, 0], []), entry => entry.SequenceEqual(odd));
        Assert.Equal(["PATH=/a:/b"], Text(UnixEnvironment.Compose([], [], path: ["/a", "/b"])));
        Assert.Equal(["PATH=/a"], Text(UnixEnvironment.Compose("PATH="u8, [], path: ["/a"])));
        Assert.Equal(["PATH=/a:/x"], Text(UnixEnvironment.Compose("PATH=/usr/bin\0"u8, [], new Dictionary<string, string> { ["PATH"] = "/x" }, ["/a"])));
        Assert.Throws<ArgumentException>(() => UnixEnvironment.Compose([], [], new Dictionary<string, string> { ["A=B"] = "x" }));
        Assert.Throws<ArgumentException>(() => UnixEnvironment.Compose([], [], new Dictionary<string, string> { ["A"] = "x\0B=y" }));
    }

    [Fact]
    public void ASupervisorsSocket_IsNamedForItsLaunch()
    {
        var name = LinuxBridge.SupervisorSocket(TeamIds.NewToken());
        Assert.True(LinuxBridge.IsSupervisorSocket(name));
        foreach (var other in new[] { UnixSocketPaths.SocketName, UnixSocketPaths.LockName, "r../../../../x.sock", name + "x", null }) Assert.False(LinuxBridge.IsSupervisorSocket(other));
    }
}
