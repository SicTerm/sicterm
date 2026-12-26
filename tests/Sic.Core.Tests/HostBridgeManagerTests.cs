using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The bridges SicTerm keeps to its hosts: shared, watched, lost and made again. The far ends are in memory, and so is the time.</summary>
public sealed class HostBridgeManagerTests
{
    private const uint Me = 1000;
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu"), Debian = HostTarget.Wsl("Debian");

    /// <summary>One started bridge as its process would be: two pipes, an end, and what it said to standard error.</summary>
    private sealed class Transport(Stream input, Stream output) : IBridgeTransport
    {
        public readonly TaskCompletionSource<int?> Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposed;
        public Stream Input => input;
        public Stream Output => output;
        public string Diagnostics { get; set; } = "";
        public Task<int?> Completion => Ended.Task;
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposed);
            output.Dispose();
            Ended.TrySetResult(0);
            return ValueTask.CompletedTask;
        }
    }

    private sealed record Far(HostBridgeRequest Request, Transport Transport, BridgeMux? Mux);

    /// <summary>SicTerm's panes for a team call: the one named, on the host named.</summary>
    private sealed class Team(HostTarget paneHost) : ITeamHost
    {
        public int Asked;
        public readonly TaskCompletionSource Hold = new();
        public int Calls;
        /// <summary>What the next question of who a pane is comes to grief with.</summary>
        public Exception? Fails;
        public string ServerName => "SicTerm test";
        public Task<TeamCaller?> AuthenticateAsync(string pane, string token)
        {
            Interlocked.Increment(ref Asked);
            if (Interlocked.Exchange(ref Fails, null) is { } failure) throw failure;
            return Task.FromResult(pane == "lead" && token == "secret" ? new TeamCaller("lead", "claude", IsChild: false, DirectOn: true) { Host = paneHost } : null);
        }
        public async Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (method == TeamProtocol.Spawn) await Hold.Task.WaitAsync(cancellationToken);
            return new JsonObject { ["host"] = caller.Host.ToString() };
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public readonly ManualTime Time = new();
        /// <summary>The distribution's clock, three minutes fast.</summary>
        public readonly ManualTime FarTime = new();
        public readonly ConcurrentQueue<HostBridgeRequest> Asked = new();
        public readonly BlockingCollection<Far> Made = [];
        public readonly ConcurrentQueue<(HostTarget Host, HostBridgeState State)> States = new();
        public readonly ConcurrentQueue<string> Said = new();
        public readonly Team Team;
        public TaskCompletionSource? Gate;
        /// <summary>What the next far ends refuse with, one each.</summary>
        public readonly ConcurrentQueue<BridgeRefusedException> Refuses = new();
        /// <summary>The far end takes what comes and never answers.</summary>
        public bool Silent;
        public bool? Running = true;
        public int RunningAsked;
        public HostBridgeManager Manager { get; }

        public Rig(HostTarget? paneHost = null, string data = @"C:\data")
        {
            Team = new(paneHost ?? Ubuntu);
            FarTime.SetWall(TimeSpan.FromMinutes(3));
            Manager = new(data, "S-1-5-21-1", "0.9.80", Team, ConnectAsync, running: (_, _) => { Interlocked.Increment(ref RunningAsked); return Task.FromResult(Running); }, time: Time, log: Said.Enqueue);
            Manager.StateChanged += (host, state) => States.Enqueue((host, state));
        }

        private async Task<IBridgeTransport> ConnectAsync(HostBridgeRequest request, CancellationToken stop)
        {
            Asked.Enqueue(request);
            if (Gate is { } gate) await gate.Task.WaitAsync(stop);
            var (up, down) = (Bridges.Wire(), Bridges.Wire());
            var transport = new Transport(down.Read, up.Write);
            if (Silent) _ = Task.Run(() => IgnoreAsync(request, transport, up.Read, down.Write));
            else _ = Task.Run(async () =>
            {
                try
                {
                    var mux = await BridgeMux.AcceptAsync(up.Read, down.Write, "0.9.80", (hello, _) => Refuses.TryDequeue(out var refuses) ? throw refuses : Task.FromResult(Ready(hello)), FarTime);
                    Made.Add(new(request, transport, mux));
                }
                catch (IOException) { down.Write.Dispose(); }
            });
            return transport;
        }

        private async Task IgnoreAsync(HostBridgeRequest request, Transport transport, Stream read, Stream write)
        {
            await BridgeProtocol.ReadPrefaceAsync(read, CancellationToken.None);
            await write.WriteAsync(BridgeProtocol.Preface.ToArray());
            var raw = new RawEnd(read, write);
            var hello = BridgeProtocol.Deserialize<BridgeHello>((await raw.NextAsync(BridgeFrameType.Hello)).Payload);
            await raw.SendAsync(BridgeFrameType.Ready, 0, Ready(hello));
            Made.Add(new(request, transport, null));
            try { while (await new BridgeFrameReader(read).ReadAsync(CancellationToken.None) is not null) { } }
            catch (IOException) { }
        }

        /// <summary>The far end made next.</summary>
        public Far Next() => Made.TryTake(out var far, Bridges.Plumbing) ? far : throw new TimeoutException("No bridge was started.");

        public Task<HostBridgeLease> AcquireAsync(HostTarget? host = null) => Manager.AcquireAsync(host ?? Ubuntu, Me, WslAccessReason.StartTerminal).WaitAsync(Bridges.Plumbing);

        public Task ReachAsync(HostBridgeState state, HostTarget? host = null) => Bridges.UntilAsync(() => Manager.StateOf(host ?? Ubuntu) == state, "The bridge's " + state);

        /// <summary>Lets the timers that are due be set, then moves the clock; by a beat, once the manager waits for one, however busy this PC is.</summary>
        public async Task BeatAsync(TimeSpan by)
        {
            if (by == HostBridgeManager.Beat) await Bridges.UntilAsync(() => Time.IsWaiting(by), "The wait for a beat");
            await Task.Delay(50);
            Time.Advance(by);
        }

        /// <summary>
        /// Moves the clock on, a step at a time, until <paramref name="task"/> is done; what it waits for is on this clock. It stands still during
        /// a handshake, whose far end answers in this PC's own time: moved then, it would be the far end's time that ran out.
        /// </summary>
        public async Task RunAsync(Task task, TimeSpan step)
        {
            for (var began = Environment.TickCount64; !task.IsCompleted; await Task.WhenAny(task, Task.Delay(20)))
            {
                if (Environment.TickCount64 - began > Bridges.Plumbing.TotalMilliseconds) throw new TimeoutException("Still not done.");
                Time.Advance(step, unless: BridgeProtocol.HandshakeTimeout);
            }
        }

        // A stream still open holds the goodbye for its two seconds.
        public async ValueTask DisposeAsync() { var closing = Manager.DisposeAsync().AsTask(); await RunAsync(closing, TimeSpan.FromSeconds(1)); await closing; }
    }

    /// <summary>The bridge's answer, with the socket of whoever asks.</summary>
    private static BridgeReady Ready(BridgeHello hello) => Bridges.Ready(hello) with { Socket = "/run/user/1000/sicterm/" + hello.Instance + "/c.sock" };

    private static readonly LaunchDescriptor Shell = new("/home/me/my project");

    // ---- starting and sharing ----

    [Fact]
    public async Task PanesStartedTogether_ShareOneBridge()
    {
        await using var rig = new Rig { Gate = new() };
        var asking = Enumerable.Range(0, 12).Select(_ => rig.AcquireAsync()).ToArray();
        await rig.ReachAsync(HostBridgeState.Starting);
        rig.Gate.SetResult();
        var leases = await Task.WhenAll(asking);
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        var asked = Assert.Single(rig.Asked);
        Assert.Equal((Ubuntu, Me, WslAccessReason.StartTerminal), (asked.Host, asked.Uid, asked.Reason));
        Assert.Equal(UnixSocketPaths.Instance(@"C:\data", "S-1-5-21-1", Ubuntu), asked.Instance);
        foreach (var lease in leases) lease.Dispose();
    }

    [Fact]
    public async Task EachHostAndUser_HasABridgeOfItsOwn()
    {
        await using var rig = new Rig();
        using var ubuntu = await rig.AcquireAsync();
        using var debian = await rig.AcquireAsync(Debian);
        Assert.Equal(2, rig.Asked.Count);
        Assert.Equal(2, rig.Asked.Select(asked => asked.Instance).Distinct().Count());
        // The far ends all say they run as 1000, which is not who this one was made for.
        await Assert.ThrowsAsync<WslException>(() => rig.Manager.AcquireAsync(Ubuntu, 1001, WslAccessReason.StartTerminal).WaitAsync(Bridges.Plumbing));
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Manager.AcquireAsync(HostTarget.Local, Me, WslAccessReason.StartTerminal));
    }

    [Fact]
    public async Task WhatTheUserDidNotAskFor_UsesTheBridgeThereIs_AndMakesNone()
    {
        await using var rig = new Rig();
        foreach (var reason in new[] { WslAccessReason.PlaceholderRestore, WslAccessReason.BridgeRecovery, WslAccessReason.HistoryRefresh })
            await Assert.ThrowsAsync<WslAsleepException>(() => rig.Manager.AcquireAsync(Ubuntu, Me, reason));
        Assert.Empty(rig.Asked);
        using var lease = await rig.AcquireAsync();
        using var second = await rig.Manager.AcquireAsync(Ubuntu, Me, WslAccessReason.PlaceholderRestore).WaitAsync(Bridges.Plumbing);
        Assert.Single(rig.Asked);
        rig.Next().Mux!.GoAway();
        await rig.Manager.CloseAsync(Ubuntu).WaitAsync(Bridges.Plumbing);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => rig.Manager.EnsureAsync(second, WslAccessReason.BridgeRecovery));
        Assert.Single(rig.Asked);
    }

    [Fact]
    public async Task ABridgeStillHeldByTheOneBefore_IsAskedForAgain_ButNotForEver()
    {
        await using var rig = new Rig();
        rig.Refuses.Enqueue(new(BridgeReason.InstanceBusy, "Another bridge."));
        var first = rig.Manager.AcquireAsync(Ubuntu, Me, WslAccessReason.StartTerminal);
        await Bridges.UntilAsync(() => rig.Refuses.IsEmpty, "The refusal");
        await rig.RunAsync(first, TimeSpan.FromSeconds(2));
        using var lease = await first;
        Assert.Equal(2, rig.Asked.Count);

        for (var i = 0; i < 10; i++) rig.Refuses.Enqueue(new(BridgeReason.InstanceBusy, "Another bridge."));
        var never = rig.Manager.AcquireAsync(Debian, Me, WslAccessReason.StartTerminal);
        await rig.RunAsync(never, TimeSpan.FromSeconds(5));
        Assert.Contains("Another bridge.", (await Assert.ThrowsAsync<WslException>(() => never)).Message);
        Assert.Equal(4, rig.Asked.Count(asked => asked.Host == Debian));
        Assert.Equal(HostBridgeState.Dormant, rig.Manager.StateOf(Debian));
    }

    [Fact]
    public async Task ABridgeStillHeld_IsNotAskedForAgain_OnceEveryoneGaveUp()
    {
        await using var rig = new Rig();
        for (var i = 0; i < 2; i++) rig.Refuses.Enqueue(new(BridgeReason.InstanceBusy, "Another bridge."));
        using var stop = new CancellationTokenSource();
        var given = rig.Manager.AcquireAsync(Ubuntu, Me, WslAccessReason.StartTerminal, stop.Token);
        await Bridges.UntilAsync(() => rig.Refuses.Count == 1, "The refusal");
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given.WaitAsync(Bridges.Plumbing));
        await Bridges.UntilAsync(() => { rig.Time.Advance(TimeSpan.FromSeconds(1)); return rig.Manager.StateOf(Ubuntu) == HostBridgeState.Dormant; }, "The end of the start");
        Assert.Single(rig.Asked);

        // Another who asks as the first gives up has the next try made for them, and for their own reason.
        using var second = new CancellationTokenSource();
        var first = rig.Manager.AcquireAsync(Debian, Me, WslAccessReason.StartTerminal, second.Token);
        await Bridges.UntilAsync(() => rig.Refuses.IsEmpty, "The second refusal");
        var other = rig.Manager.AcquireAsync(Debian, Me, WslAccessReason.StartTerminal);
        await second.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Bridges.Plumbing));
        await rig.RunAsync(other, TimeSpan.FromSeconds(2));
        using var lease = await other;
        Assert.Equal(2, rig.Asked.Count(asked => asked.Host == Debian));
    }

    [Fact]
    public async Task WhatAFailedStartWasFor_StartsNothingLater_AndARetryAskedForMeanwhileDoes()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        rig.Refuses.Enqueue(new(BridgeReason.UnsafeSocket, "No."));
        // Lost, and the reconnect the user asked for fails: nothing is left that a start could be made for.
        await rig.Next().Mux!.DisposeAsync();
        await rig.ReachAsync(HostBridgeState.Disconnected);
        await Assert.ThrowsAsync<WslException>(() => rig.Manager.ReconnectAsync(Ubuntu).WaitAsync(Bridges.Plumbing));
        Assert.Null(lease.Entry.Reason);
        Assert.Equal(2, rig.Asked.Count);
        await Assert.ThrowsAsync<WslAsleepException>(() => lease.Entry.Link.ReconnectAsync().WaitAsync(Bridges.Plumbing));
        Assert.Equal(2, rig.Asked.Count);

        // Given up by the one who asked, it is over with as well.
        rig.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var first = rig.Manager.ReconnectAsync(Ubuntu, stop.Token);
        await Bridges.UntilAsync(() => rig.Asked.Count == 3, "The start");
        // Another asks meanwhile, and the first gives up: what it was for stands for the other.
        var second = rig.Manager.EnsureAsync(lease, WslAccessReason.StartTerminal);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Bridges.Plumbing));
        Assert.Equal(WslAccessReason.StartTerminal, lease.Entry.Reason);
        rig.Refuses.Enqueue(new(BridgeReason.UnsafeSocket, "No."));
        // The retry comes as the start that is under way fails.
        var retry = second.ContinueWith(_ => rig.Manager.ReconnectAsync(Ubuntu), TaskScheduler.Default).Unwrap();
        rig.Gate.SetResult();
        await Assert.ThrowsAsync<WslException>(() => second.WaitAsync(Bridges.Plumbing));
        await retry.WaitAsync(Bridges.Plumbing);
        Assert.Equal((HostBridgeState.Ready, null), (rig.Manager.StateOf(Ubuntu), lease.Entry.Reason));
        Assert.Equal(4, rig.Asked.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABridgeClosedWhileItStarts_IsClosed_OnlyWhenItsProcessIsGone(bool whole)
    {
        var (asked, stopped, gone) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        // Its process is being made, and ends only some time after it is given up.
        var manager = new HostBridgeManager(@"C:\data", "S-1-5-21-1", "0.9.80", new Team(Ubuntu), async (_, stop) =>
        {
            asked.SetResult();
            try { await Task.Delay(Timeout.Infinite, stop); }
            finally { stopped.SetResult(); await gone.Task; }
            throw new InvalidOperationException();
        });
        var start = manager.AcquireAsync(Ubuntu, Me, WslAccessReason.StartTerminal);
        await asked.Task.WaitAsync(Bridges.Plumbing);
        var closing = whole ? manager.DisposeAsync().AsTask() : manager.CloseAsync(Ubuntu);
        await stopped.Task.WaitAsync(Bridges.Plumbing);
        // Asked again meanwhile, one way or the other, it is not done sooner: a helper is removed on the word of either.
        Task[] all = [closing, manager.CloseAsync(Ubuntu), manager.DisposeAsync().AsTask()];
        await Task.Delay(100);
        Assert.DoesNotContain(all, task => task.IsCompleted);
        gone.SetResult();
        await Task.WhenAll(all).WaitAsync(Bridges.Plumbing);
        await Assert.ThrowsAnyAsync<Exception>(() => start.WaitAsync(Bridges.Plumbing));
    }

    [Fact]
    public async Task AHelperOfAnotherVersion_IsForRepair_AndNotTriedAgain()
    {
        await using var rig = new Rig();
        rig.Refuses.Enqueue(new(BridgeReason.Incompatible, "Another version."));
        Assert.Contains("Repair is required", (await Assert.ThrowsAsync<WslException>(() => rig.AcquireAsync())).Message);
        Assert.Single(rig.Asked);
    }

    [Fact]
    public void Retries_WaitLonger_UpToFifteenSeconds()
    {
        Assert.Equal([1, 2, 4, 8, 15, 15], Enumerable.Range(0, 6).Select(attempt => HostBridgeManager.RetryAfter(attempt, 0.5).TotalSeconds));
        Assert.Equal((0.8, 1.2), (HostBridgeManager.RetryAfter(0, 0).TotalSeconds, Math.Round(HostBridgeManager.RetryAfter(0, 1).TotalSeconds, 6)));
        Assert.Equal(15, HostBridgeManager.RetryAfter(100, 1).TotalSeconds);
    }

    // ---- letting go ----

    [Fact]
    public async Task AfterTheLastPane_TheBridgeRestsTenSeconds_SaysGoodbye_AndItsProcessEnds()
    {
        await using var rig = new Rig();
        var (first, second) = (await rig.AcquireAsync(), await rig.AcquireAsync());
        var far = rig.Next();
        first.Dispose();
        first.Dispose();
        rig.Time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        second.Dispose();
        rig.Time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        // A pane started meanwhile keeps it.
        var third = await rig.AcquireAsync();
        rig.Time.Advance(TimeSpan.FromSeconds(9));
        Assert.Single(rig.Asked);
        third.Dispose();
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await far.Mux!.FarGoingAway.WaitAsync(Bridges.Plumbing);
        await rig.ReachAsync(HostBridgeState.Dormant);
        await Bridges.UntilAsync(() => far.Transport.Disposed > 0, "The end of the process");
        Assert.Contains((Ubuntu, HostBridgeState.Draining), rig.States);
        Assert.DoesNotContain(rig.States, change => change.State is HostBridgeState.Disconnected or HostBridgeState.Offline);
        Assert.Equal(0, rig.RunningAsked);
    }

    [Fact]
    public async Task ClosingAHost_EndsItsBridgeAtOnce_AndWaitsForItsProcess_WhateverHoldsIt()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        using var other = await rig.AcquireAsync(Debian);
        var far = rig.Next();
        await rig.Manager.CloseAsync(Ubuntu).WaitAsync(Bridges.Plumbing);
        Assert.True(far.Transport.Disposed > 0);
        Assert.Equal((HostBridgeState.Dormant, HostBridgeState.Ready), (rig.Manager.StateOf(Ubuntu), rig.Manager.StateOf(Debian)));
    }

    // ---- losing one ----

    [Fact]
    public async Task WhatAHostSays_IsOneLineOfTheLog_AndOfTheNotice()
    {
        const string forged = "gone\n2026-12-22 10:00:00.000 +00:00 [1] exit 0\x1b[2K";
        await using var rig = new Rig();
        rig.Refuses.Enqueue(new(BridgeReason.UnsafeSocket, forged));
        var refused = await Assert.ThrowsAsync<WslException>(() => rig.AcquireAsync());
        Assert.Equal("The bridge to Ubuntu did not start: gone 2026-12-22 10:00:00.000 +00:00 [1] exit 0[2K", refused.Message);
        using var lease = await rig.AcquireAsync();
        var far = rig.Next();
        far.Transport.Diagnostics = forged;
        await far.Mux!.DisposeAsync();
        await Bridges.UntilAsync(() => rig.Said.Any(line => line.Contains("ended: ")), "The log");
        Assert.EndsWith("; gone 2026-12-22 10:00:00.000 +00:00 [1] exit 0[2K", rig.Said.Single(line => line.Contains("ended: ")));
        Assert.All(rig.Said, line => Assert.DoesNotContain(line, char.IsControl));
    }

    [Fact]
    public async Task ALostBridge_IsSaidToBe_AndNothingStartsUntilTheUserAsks()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var far = rig.Next();
        await far.Mux!.DisposeAsync();
        await rig.ReachAsync(HostBridgeState.Disconnected);
        for (var i = 0; i < 20; i++) rig.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(rig.Asked);
        // It asked whether the distribution runs, which starts nothing, and it does.
        await Bridges.UntilAsync(() => rig.RunningAsked == 1, "The question");
        await rig.Manager.ReconnectAsync(Ubuntu).WaitAsync(Bridges.Plumbing);
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        Assert.Contains((Ubuntu, HostBridgeState.Reconnecting), rig.States);
        Assert.Equal([WslAccessReason.StartTerminal, WslAccessReason.Reconnect], rig.Asked.Select(asked => asked.Reason));
        Assert.Equal(2, rig.Asked.Select(asked => asked.Generation).Distinct().Count());
        // Asked again with the bridge there, there is nothing to do.
        await rig.Manager.ReconnectAsync(Ubuntu).WaitAsync(Bridges.Plumbing);
        Assert.Equal(2, rig.Asked.Count);
    }

    [Fact]
    public async Task ADistributionThatStopped_IsOffline_AndAFailedReconnectLeavesItSo()
    {
        await using var rig = new Rig { Running = false };
        using var lease = await rig.AcquireAsync();
        rig.Next().Transport.Ended.SetResult(-1);
        // The process is gone and its pipes are open still: two seconds, and the connection is given up.
        for (var i = 0; i < 20 && rig.Manager.StateOf(Ubuntu) == HostBridgeState.Ready; i++) await rig.BeatAsync(TimeSpan.FromSeconds(1));
        await rig.ReachAsync(HostBridgeState.Offline);
        rig.Refuses.Enqueue(new(BridgeReason.UnsafeSocket, "No."));
        await Assert.ThrowsAsync<WslException>(() => rig.Manager.ReconnectAsync(Ubuntu).WaitAsync(Bridges.Plumbing));
        Assert.Equal(HostBridgeState.Offline, rig.Manager.StateOf(Ubuntu));
        await rig.Manager.ReconnectAsync(Ubuntu).WaitAsync(Bridges.Plumbing);
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
    }

    [Fact]
    public async Task TheEndOfAReplacedConnection_ChangesNothing()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var first = rig.Next();
        await first.Mux!.DisposeAsync();
        await rig.ReachAsync(HostBridgeState.Disconnected);
        await rig.Manager.ReconnectAsync(Ubuntu).WaitAsync(Bridges.Plumbing);
        var ticket = await rig.Manager.RegisterAsync(lease, "p1", Shell, WslAccessReason.StartTerminal);
        rig.States.Clear();
        // The first one's process is heard of only now.
        first.Transport.Ended.TrySetResult(-1);
        await rig.BeatAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(50);
        Assert.Empty(rig.States);
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        Assert.False(ticket.Outcome.IsCompleted);
    }

    // ---- the heartbeat ----

    [Fact]
    public async Task ABridgeThatAnswersNothing_IsGivenUpAfterThreeBeats()
    {
        await using var rig = new Rig { Silent = true };
        using var lease = await rig.AcquireAsync();
        for (var beat = 1; beat < HostBridgeManager.MissedBeats; beat++)
        {
            await rig.BeatAsync(HostBridgeManager.Beat);
            await Task.Delay(50);
            Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        }
        await rig.BeatAsync(HostBridgeManager.Beat);
        await rig.ReachAsync(HostBridgeState.Disconnected);
        Assert.Single(rig.Asked);
    }

    [Fact]
    public async Task ABridgeThatAnswers_StaysHoweverLongItIsIdle_AndItsClockIsKnown()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        for (var beat = 0; beat < 8; beat++)
        {
            // The answer comes in this PC's own time, which the next beat is not to be ahead of.
            await Bridges.UntilAsync(() => rig.Time.IsWaiting(HostBridgeManager.Beat) && lease.Entry.Link.Current?.Unanswered == 0, "The answer to a beat");
            await rig.BeatAsync(HostBridgeManager.Beat);
        }
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        await Bridges.UntilAsync(() => rig.Manager.ClockOf(Ubuntu)?.Best is not null, "A look at the clock");
        // Three minutes ahead when it was looked at, at the start.
        Assert.Equal(TimeSpan.FromMinutes(3).TotalMicroseconds, rig.Manager.ClockOf(Ubuntu)!.Best!.Value.Offset);
    }

    [Fact]
    public async Task TheClocksDifference_IsAskedOverTheBridgeThereIs_AndMakesNone()
    {
        await using var rig = new Rig();
        Assert.Null(await rig.Manager.ClockSampleAsync(Ubuntu).WaitAsync(Bridges.Plumbing));
        Assert.Empty(rig.Asked);
        Assert.Equal(0, rig.RunningAsked);
        using var lease = await rig.AcquireAsync();
        await rig.ReachAsync(HostBridgeState.Ready);
        Assert.Equal(TimeSpan.FromMinutes(3).TotalMicroseconds, (await rig.Manager.ClockSampleAsync(Ubuntu).WaitAsync(Bridges.Plumbing))!.Value.Offset);
        Assert.Null(await rig.Manager.ClockSampleAsync(HostTarget.Wsl("Debian")).WaitAsync(Bridges.Plumbing));
        Assert.Single(rig.Asked);
    }

    [Theory]
    [InlineData(true)]  // the monotonic clock went on over the sleep
    [InlineData(false)] // it did not, and only the wall clock tells
    public async Task TimeAsleep_IsNotSilence(bool monotonic)
    {
        await using var rig = new Rig { Silent = true };
        using var lease = await rig.AcquireAsync();
        await rig.BeatAsync(HostBridgeManager.Beat);
        await rig.BeatAsync(HostBridgeManager.Beat);
        // Two unanswered; then the lid is closed for an hour.
        await Bridges.UntilAsync(() => rig.Time.IsWaiting(HostBridgeManager.Beat), "The wait for a beat");
        if (!monotonic) rig.Time.SetWall(TimeSpan.FromHours(1));
        rig.Time.Advance(monotonic ? TimeSpan.FromHours(1) : HostBridgeManager.Beat);
        await Task.Delay(50);
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        // It is judged anew from there, by three beats of its own.
        for (var beat = 0; beat < 2; beat++) await rig.BeatAsync(HostBridgeManager.Beat);
        await Task.Delay(50);
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        await rig.BeatAsync(HostBridgeManager.Beat);
        await rig.ReachAsync(HostBridgeState.Disconnected);
    }

    // ---- a pane's launch and its supervisor ----

    /// <summary>What <c>sic run</c> does with a launch, over a stream of <paramref name="far"/>: its answer, and the shell it says runs.</summary>
    private static async Task<LaunchAnswer> RedeemAsync(BridgeMux far, LaunchTicket ticket, int? shell = 4242, uint uid = Me)
    {
        await using var stream = far.Open(new(BridgeKind.Redeem, uid, 7));
        using var reader = new TeamLineReader(stream);
        await BridgeLines.WriteAsync(stream, new LaunchRequest(ticket.Id, ticket.Binding.Instance, ticket.Proof), CancellationToken.None);
        var answer = (await BridgeLines.ReadAsync<LaunchAnswer>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!;
        if (answer.Launch is not null && shell is not null) await BridgeLines.WriteAsync(stream, new LaunchResult(shell), CancellationToken.None);
        return answer;
    }

    private static async Task<(BridgeStream Stream, TeamLineReader Reader)> AttachAsync(BridgeMux far, string launch, string key)
    {
        var stream = far.Open(new(BridgeKind.Supervisor, Me, 7));
        var reader = new TeamLineReader(stream);
        Assert.True(await SupervisorChannel.AttachAsync(stream, reader, launch, key, 4242, CancellationToken.None).WaitAsync(Bridges.Plumbing));
        return (stream, reader);
    }

    [Fact]
    public async Task ALaunch_IsRedeemedOverItsBridge_Once()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var far = rig.Next().Mux!;
        var ticket = await rig.Manager.RegisterAsync(lease, "p1", Shell, WslAccessReason.StartTerminal);
        Assert.Equal((Ubuntu, "p1", far.Generation), (ticket.Binding.Host, ticket.Binding.Pane, ticket.Binding.Generation));
        Assert.Equal(["run", "--instance", ticket.Binding.Instance, "--launch", ticket.Id], ticket.Arguments);
        Assert.DoesNotContain(ticket.Proof, string.Join(' ', ticket.Arguments));
        Assert.Equal(Shell.Folder, (await RedeemAsync(far, ticket)).Launch!.Folder);
        Assert.Equal((LaunchState.Started, 4242), (await ticket.Outcome.WaitAsync(Bridges.Plumbing)) is var outcome ? (outcome.State, outcome.Shell!.Value) : default);
        Assert.Null((await RedeemAsync(far, ticket)).Launch);
    }

    [Fact]
    public async Task ALaunchWhoseBridgeIsLost_IsLostWithIt_AndNotGoodOverTheNext()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var ticket = await rig.Manager.RegisterAsync(lease, "p1", Shell, WslAccessReason.StartTerminal);
        await rig.Next().Mux!.DisposeAsync();
        Assert.Equal(LaunchState.Lost, (await ticket.Outcome.WaitAsync(Bridges.Plumbing)).State);
        await rig.ReachAsync(HostBridgeState.Disconnected);
        // Starting the pane again makes the bridge again, on the lease it has, and a launch of its own.
        var again = await rig.Manager.RegisterAsync(lease, "p1", Shell, WslAccessReason.StartTerminal).WaitAsync(Bridges.Plumbing);
        var far = rig.Next().Mux!;
        Assert.NotEqual(ticket.Id, again.Id);
        Assert.True(again.Binding.Attempt > ticket.Binding.Attempt);
        Assert.Null((await RedeemAsync(far, ticket)).Launch);
        Assert.NotNull((await RedeemAsync(far, again)).Launch);
    }

    [Fact]
    public async Task ASupervisor_ComesBackOverTheNextBridge_AndEndsItsShellWhenAsked()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var first = rig.Next().Mux!;
        var ticket = await rig.Manager.RegisterAsync(lease, "p1", Shell, WslAccessReason.StartTerminal);
        var key = (await RedeemAsync(first, ticket)).SupervisorKey!;
        await ticket.Outcome.WaitAsync(Bridges.Plumbing);
        var supervisor = rig.Manager.Supervisors.Find(ticket.Id)!;
        await AttachAsync(first, ticket.Id, key);
        await Bridges.UntilAsync(() => supervisor.IsAttached, "The attachment");
        await first.DisposeAsync();
        await rig.ReachAsync(HostBridgeState.Disconnected);
        await Bridges.UntilAsync(() => !supervisor.IsAttached, "The end of the attachment");
        // Nobody to ask: the caller goes on to close the terminal, which asks for the same.
        Assert.False(await rig.Manager.EndAsync(ticket.Id, now: true, TimeSpan.FromSeconds(1)));

        await rig.Manager.ReconnectAsync(Ubuntu).WaitAsync(Bridges.Plumbing);
        var (stream, reader) = await AttachAsync(rig.Next().Mux!, ticket.Id, key);
        await Bridges.UntilAsync(() => supervisor.IsAttached, "The return");
        var ending = rig.Manager.EndAsync(ticket.Id, now: false, TimeSpan.FromSeconds(8));
        Assert.Equal(SupervisorMessage.Close, (await BridgeLines.ReadAsync<SupervisorMessage>(reader, CancellationToken.None).WaitAsync(Bridges.Plumbing))!.Type);
        Assert.False(ending.IsCompleted);
        await BridgeLines.WriteAsync(stream, new SupervisorMessage(SupervisorMessage.Exited, Code: 0, Clean: true), CancellationToken.None);
        Assert.True(await ending.WaitAsync(Bridges.Plumbing));
        // Asked again, it has ended already.
        Assert.True(await rig.Manager.EndAsync(ticket.Id, now: true, TimeSpan.FromSeconds(8)).WaitAsync(Bridges.Plumbing));
        rig.Manager.Forget(ticket.Id);
        Assert.Null(rig.Manager.Supervisors.Find(ticket.Id));
        // The pane's own shell was never started again.
        Assert.Equal(2, rig.Asked.Count);
    }

    [Fact]
    public async Task ASupervisorThatDoesNotFinish_IsNotWaitedForPastTheBudget()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var far = rig.Next().Mux!;
        var ticket = await rig.Manager.RegisterAsync(lease, "p1", Shell, WslAccessReason.StartTerminal);
        var key = (await RedeemAsync(far, ticket)).SupervisorKey!;
        await AttachAsync(far, ticket.Id, key);
        await Bridges.UntilAsync(() => rig.Manager.Supervisors.Find(ticket.Id)!.IsAttached, "The attachment");
        var ending = rig.Manager.EndAsync(ticket.Id, now: false, TimeSpan.FromSeconds(8));
        await rig.RunAsync(ending, TimeSpan.FromSeconds(4));
        Assert.False(await ending);
    }

    [Fact]
    public async Task AStatusLinesReading_IsTakenOnlyFromUnderThePanesOwnShell_OnItsOwnHost()
    {
        const string session = "01234567-89ab-4def-8123-456789abcdef";
        var data = Path.Combine(Path.GetTempPath(), "sic-rig-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var rig = new Rig(data: data);
            var kept = new ConcurrentQueue<(HostTarget Host, HostReading Reading)>();
            rig.Manager.ReadingKept += (host, reading) => kept.Enqueue((host, reading));
            using var lease = await rig.AcquireAsync();
            var far = rig.Next().Mux!;
            var ticket = await rig.Manager.RegisterAsync(lease, "p1", Shell, WslAccessReason.StartTerminal);
            await AttachAsync(far, ticket.Id, (await RedeemAsync(far, ticket)).SupervisorKey!);
            await Bridges.UntilAsync(() => rig.Manager.Supervisors.Find(ticket.Id)!.IsAttached, "The attachment");
            var shell = rig.Manager.Supervisors.Find(ticket.Id)!.Shell!.Value;
            async Task TellAsync(string pane, int? parent, uint uid = Me)
            {
                await using var stream = far.Open(new(BridgeKind.StatusLine, uid, 7, Above: parent is { } above ? [above + 1, above] : null, Agent: parent));
                try
                {
                    await BridgeLines.WriteAsync(stream, new StatusLineReport("claude", pane, DateTimeOffset.UnixEpoch, Context: ContextWindow.Serialize(new(session, 40, 200000, null, "m", DateTimeOffset.UnixEpoch))), CancellationToken.None);
                    stream.CompleteWrites();
                    await Bridges.ReadToEndAsync(stream);
                }
                // Another user's is cut off.
                catch (IOException) when (uid != Me) { }
            }
            await TellAsync("p2", shell);
            await TellAsync("p1", shell + 100);
            await TellAsync("p1", null);
            await TellAsync("p1", shell, uid: 1001);
            Assert.Empty(kept);
            await TellAsync("p1", shell);
            await Bridges.UntilAsync(() => !kept.IsEmpty, "The reading");
            var (from, reading) = Assert.Single(kept);
            Assert.Equal((Ubuntu, "p1", true, session), (from, reading.Pane, reading.IsPaneAgent, reading.Context!.SessionId));
            Assert.NotNull(rig.Manager.Readings.ReadContext(Ubuntu, "claude", session));
            Assert.Null(rig.Manager.Readings.ReadContext(Debian, "claude", session));
        }
        finally { if (Directory.Exists(data)) Directory.Delete(data, true); }
    }

    // ---- who a stream is from ----

    private static async Task<JsonObject> HelloAsync(BridgeMux far, string pane, uint uid = Me)
    {
        await using var stream = far.Open(new(BridgeKind.Team, uid, 7));
        await stream.WriteAsync(Line(1, TeamProtocol.Hello, new() { ["protocol"] = TeamProtocol.Version, ["pane"] = pane, ["token"] = "secret", ["host"] = "local" }));
        using var reader = new TeamLineReader(stream);
        return JsonNode.Parse((await reader.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing))!)!.AsObject();
    }

    private static byte[] Line(int id, string method, JsonObject parameters) =>
        Encoding.UTF8.GetBytes(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString() + "\n");

    [Fact]
    public async Task ATeamCall_IsFromTheHostItsBridgeWasMadeTo_WhateverItSays()
    {
        await using var rig = new Rig(paneHost: Ubuntu);
        using var ubuntu = await rig.AcquireAsync();
        var far = rig.Next().Mux!;
        Assert.Equal("wsl:Ubuntu", (string?)(await HelloAsync(far, "lead"))["result"]!["host"]);
        Assert.Equal(1, rig.Team.Asked);
        // Another host's pane by name is refused before its token is looked at.
        foreach (var forged in new[] { "local:lead", "wsl:Debian:lead", "ssh:build:lead" }) Assert.NotNull((await HelloAsync(far, forged))["error"]);
        Assert.Equal(1, rig.Team.Asked);
        // And the right pane and token over another distribution's bridge are not that pane.
        using var debian = await rig.AcquireAsync(Debian);
        Assert.NotNull((await HelloAsync(rig.Next().Mux!, "lead"))["error"]);
    }

    [Fact]
    public async Task AStreamOfAnotherUser_IsNotServed()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var far = rig.Next().Mux!;
        var ticket = await rig.Manager.RegisterAsync(lease, "p1", Shell, WslAccessReason.StartTerminal);
        await Assert.ThrowsAnyAsync<IOException>(() => RedeemAsync(far, ticket, uid: 1001));
        await Assert.ThrowsAnyAsync<IOException>(() => HelloAsync(far, "lead", uid: 1001));
        Assert.Equal(0, rig.Team.Asked);
        Assert.False(ticket.Outcome.IsCompleted);
    }

    [Fact]
    public async Task AStreamThatFails_EndsAlone_AndIsLogged()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var host = rig.Next();
        var beside = host.Mux!.Open(new(BridgeKind.Team, Me, 7));
        await beside.WriteAsync(Line(1, TeamProtocol.Hello, new() { ["protocol"] = TeamProtocol.Version, ["pane"] = "lead", ["token"] = "secret" }));
        using var reader = new TeamLineReader(beside);
        await reader.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing);
        foreach (var failure in new Exception[] { new NullReferenceException("Nothing there."), new InvalidOperationException("Not now."), new FormatException("Not a number.\r\n2026-12-22 10:00:00.000 +00:00 [1] exit 0\x1b[2K") })
        {
            rig.Team.Fails = failure;
            await Assert.ThrowsAnyAsync<IOException>(() => HelloAsync(host.Mux!, "lead"));
            await Bridges.UntilAsync(() => rig.Said.Any(line => line.Contains(failure.GetType().Name, StringComparison.Ordinal)), "The word of it");
            var said = Assert.Single(rig.Said, line => line.Contains(failure.GetType().Name, StringComparison.Ordinal));
            Assert.Contains("wsl:Ubuntu", said);
            Assert.Contains(BridgeKind.Team, said);
            Assert.DoesNotContain(said, char.IsControl);
        }
        // The one beside them goes on, so does the next, and the connection is the same.
        await beside.WriteAsync(Line(2, TeamProtocol.List, []));
        Assert.Contains("wsl:Ubuntu", await reader.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing));
        Assert.Equal("wsl:Ubuntu", (string?)(await HelloAsync(host.Mux!, "lead"))["result"]!["host"]);
        Assert.Equal(HostBridgeState.Ready, rig.Manager.StateOf(Ubuntu));
        Assert.Single(rig.Asked);
        // And its end is seen to in full.
        var closing = rig.Manager.CloseAsync(Ubuntu);
        await rig.RunAsync(closing, BridgeLink.Drain);
        await closing;
        Assert.Equal(1, host.Transport.Disposed);
        Assert.Contains(rig.Said, line => line.Contains(" ended: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACallUnderWayWhenTheBridgeIsLost_FailsOnce_AndIsNotMadeAgain()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var far = rig.Next().Mux!;
        var stream = far.Open(new(BridgeKind.Team, Me, 7));
        await stream.WriteAsync(Line(1, TeamProtocol.Hello, new() { ["protocol"] = TeamProtocol.Version, ["pane"] = "lead", ["token"] = "secret" }));
        using var reader = new TeamLineReader(stream);
        await reader.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing);
        await stream.WriteAsync(Line(2, TeamProtocol.Spawn, []));
        await Bridges.UntilAsync(() => rig.Team.Calls == 1, "The call");
        await far.DisposeAsync();
        await Assert.ThrowsAnyAsync<IOException>(() => reader.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing));
        await rig.ReachAsync(HostBridgeState.Disconnected);
        await rig.Manager.ReconnectAsync(Ubuntu).WaitAsync(Bridges.Plumbing);
        rig.Next();
        rig.Team.Hold.SetResult();
        await rig.BeatAsync(HostBridgeManager.Beat);
        await Task.Delay(50);
        Assert.Equal(1, rig.Team.Calls);
    }

    [Theory]
    [InlineData("/home/me", BridgeStat.Folder)]
    [InlineData("/home/me/none", BridgeStat.Missing)]
    [InlineData("C:\\Users", BridgeStat.Unavailable)]
    public async Task AFolder_IsLookedForWhereItIs(string path, string found)
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var far = rig.Next().Mux!;
        _ = Task.Run(async () =>
        {
            await foreach (var stream in far.AcceptAllAsync())
            {
                await stream.WriteAsync(BridgeProtocol.Serialize(new BridgeStat(stream.Opened.Path == "/home/me" ? BridgeStat.Folder : BridgeStat.Missing)));
                await stream.DisposeAsync();
            }
        });
        Assert.Equal(found, await rig.Manager.LookAsync(lease, path).WaitAsync(Bridges.Plumbing));
    }

    [Fact]
    public async Task WhatIsLogged_HoldsNoSecret()
    {
        await using var rig = new Rig();
        using var lease = await rig.AcquireAsync();
        var far = rig.Next().Mux!;
        var ticket = await rig.Manager.RegisterAsync(lease, "p1", Shell, WslAccessReason.StartTerminal);
        var answer = await RedeemAsync(far, ticket);
        await RedeemAsync(far, ticket);
        await far.DisposeAsync();
        await rig.ReachAsync(HostBridgeState.Disconnected);
        await Bridges.UntilAsync(() => rig.Said.Any(line => line.Contains("lost")), "The log");
        Assert.DoesNotContain(rig.Said, line => line.Contains(ticket.Proof) || line.Contains(answer.SupervisorKey!));
    }
}
