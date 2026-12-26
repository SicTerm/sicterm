using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>One host's bridge as it is started, shared, lost, made again and let go.</summary>
[Collection(RealTimeLimits.Name)]
public sealed class BridgeRecoveryTests
{
    /// <summary>A host whose bridges are in memory; it keeps the Linux end of each.</summary>
    private sealed class Host
    {
        public readonly ConcurrentQueue<BridgeMux> Far = new();
        public readonly ManualTime Time = new();
        public readonly ConcurrentQueue<(BridgeMux Bridge, BridgeEnd End)> Lost = new();
        public TaskCompletionSource? Gate;
        public Exception? Fails;
        public int Starts;
        public BridgeLink Link { get; }

        public Host()
        {
            Link = new(async (generation, stop) =>
            {
                Interlocked.Increment(ref Starts);
                if (Gate is { } gate) await gate.Task.WaitAsync(stop);
                if (Fails is { } fails) throw fails;
                var (windows, linux) = await Bridges.ConnectAsync(Bridges.Hello() with { Generation = generation });
                Far.Enqueue(linux);
                return windows;
            }, Time);
            Link.Lost += (bridge, end) => Lost.Enqueue((bridge, end));
        }
    }

    private static readonly BridgeOpen Team = new(BridgeKind.Team, 1000, 42);

    [Fact]
    public async Task HoweverManyAskAtOnce_ThereIsOneStart()
    {
        var host = new Host { Gate = new() };
        await using var link = host.Link;
        var asking = Enumerable.Range(0, 32).Select(_ => Task.Run(() => link.AcquireAsync())).ToArray();
        await Bridges.UntilAsync(() => link.Leases == 32, "Every request for the bridge");
        host.Gate.SetResult();
        var leases = await Task.WhenAll(asking).WaitAsync(Bridges.Plumbing);
        Assert.Equal(1, host.Starts);
        Assert.Single(leases.Select(lease => lease.Bridge).Distinct());
        leases[0].Dispose();
        leases[0].Dispose();
        Assert.Equal(31, link.Leases);
    }

    [Fact]
    public async Task AStartThatFails_FailsForAllWhoAsked_AndTheNextTriesAgain()
    {
        var host = new Host { Gate = new(), Fails = new BridgeRefusedException(BridgeReason.Incompatible, "No.") };
        await using var link = host.Link;
        var asking = new[] { link.AcquireAsync(), link.AcquireAsync() };
        host.Gate.SetResult();
        foreach (var one in asking) await Assert.ThrowsAsync<BridgeRefusedException>(() => one.WaitAsync(Bridges.Plumbing));
        Assert.Equal((1, 0), (host.Starts, link.Leases));
        host.Fails = null;
        using var lease = await link.AcquireAsync().WaitAsync(Bridges.Plumbing);
        Assert.Equal(2, host.Starts);
    }

    [Fact]
    public async Task OneWhoGivesUpWaiting_LeavesTheStartToTheOthers()
    {
        var host = new Host { Gate = new() };
        await using var link = host.Link;
        using var stop = new CancellationTokenSource();
        var (leaving, staying) = (link.AcquireAsync(stop.Token), link.AcquireAsync());
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.WaitAsync(Bridges.Plumbing));
        host.Gate.SetResult();
        using var lease = await staying.WaitAsync(Bridges.Plumbing);
        Assert.Equal((1, 1), (host.Starts, link.Leases));
    }

    [Fact]
    public async Task ALostBridge_IsSaidOnce_AndIsNotMadeAgainByItself()
    {
        var host = new Host();
        await using var link = host.Link;
        using var lease = await link.AcquireAsync().WaitAsync(Bridges.Plumbing);
        host.Far.TryDequeue(out var far);
        var stream = far!.Open(Team);
        var served = await lease.Bridge.AcceptAsync().WaitAsync(Bridges.Plumbing);
        await far.DisposeAsync();
        await Bridges.UntilAsync(() => host.Lost.Count == 1, "The news of the lost bridge");
        Assert.Null(link.Current);
        host.Time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(20);
        Assert.Equal((1, 1), (host.Starts, link.Leases));

        // Asked for, it is another connection, and nothing of the old one is in it.
        var again = await link.ReconnectAsync().WaitAsync(Bridges.Plumbing);
        Assert.NotEqual(lease.Bridge.Generation, again.Generation);
        Assert.Same(again, link.Current);
        Assert.Equal(0, again.Count);
        await Assert.ThrowsAsync<BridgeStreamException>(() => served!.WriteAsync(new byte[1]).AsTask());
        await Assert.ThrowsAnyAsync<IOException>(() => stream.WriteAsync(new byte[1]).AsTask());
        // The old one's end, whoever still brings it about, is not the new one's.
        await lease.Bridge.DisposeAsync();
        await Task.Delay(20);
        Assert.Single(host.Lost);
        Assert.Same(again, link.Current);
        Assert.False(again.Completion.IsCompleted);
    }

    [Fact]
    public async Task ABridgeNobodyHolds_IsClosedAfterTenSeconds_UnlessSomeoneAsksAgain()
    {
        var host = new Host();
        await using var link = host.Link;
        var first = await link.AcquireAsync().WaitAsync(Bridges.Plumbing);
        first.Dispose();
        host.Time.Advance(BridgeLink.IdleGrace - TimeSpan.FromMilliseconds(1));
        using (var second = await link.AcquireAsync().WaitAsync(Bridges.Plumbing))
        {
            Assert.Same(first.Bridge, second.Bridge);
            host.Time.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(20);
            Assert.False(second.Bridge.Completion.IsCompleted);
        }
        // The ten seconds are counted from the last to go.
        host.Time.Advance(BridgeLink.IdleGrace - TimeSpan.FromMilliseconds(1));
        Assert.NotNull(link.Current);
        host.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(BridgeReason.Closed, (await first.Bridge.Completion.WaitAsync(Bridges.Plumbing)).Reason);
        Assert.Null(link.Current);
        Assert.Empty(host.Lost);
        Assert.Equal(1, host.Starts);
    }

    [Fact]
    public async Task ALinkThatIsClosedDuringAStart_KeepsNothing()
    {
        var host = new Host { Gate = new() };
        var asking = host.Link.AcquireAsync();
        await Bridges.UntilAsync(() => host.Starts == 1, "The start");
        await host.Link.DisposeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => asking.WaitAsync(Bridges.Plumbing));
        Assert.Null(host.Link.Current);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.Link.AcquireAsync());
    }

    [Fact]
    public async Task ALinkIsClosed_OnlyWhenAStartUnderWayHasClosedWhatItStarted()
    {
        var (cancelled, cleaned) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var link = new BridgeLink(async (_, stop) =>
        {
            try { await Task.Delay(Timeout.Infinite, stop); }
            finally { cancelled.SetResult(); await cleaned.Task; }
            throw new InvalidOperationException();
        });
        var asking = link.AcquireAsync();
        var closing = link.DisposeAsync().AsTask();
        await cancelled.Task.WaitAsync(Bridges.Plumbing);
        // Whoever closes it as well waits for the same.
        var again = link.DisposeAsync().AsTask();
        await Task.Delay(100);
        Assert.False(closing.IsCompleted || again.IsCompleted);
        cleaned.SetResult();
        await Task.WhenAll(closing, again).WaitAsync(Bridges.Plumbing);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(Bridges.Plumbing));
    }

    [Fact]
    public async Task ACallUnderWayWhenTheBridgeIsLost_IsNeverSentAgain()
    {
        var host = new Host();
        await using var link = host.Link;
        using var lease = await link.AcquireAsync().WaitAsync(Bridges.Plumbing);
        host.Far.TryDequeue(out var far);
        // SicTerm's side: it takes the call, and the connection goes before it can answer.
        var calls = new ConcurrentQueue<string>();
        async Task ServeAsync(BridgeMux bridge, bool answers)
        {
            var stream = await bridge.AcceptAsync();
            using var reader = new TeamLineReader(stream!);
            while (await reader.ReadLineAsync(CancellationToken.None) is { } line)
            {
                var request = TeamProtocol.Parse(line)!;
                if (request["method"]!.GetValue<string>() is var method && method != TeamProtocol.Hello)
                {
                    calls.Enqueue(method);
                    if (!answers) { await bridge.DisposeAsync(); return; }
                }
                await TeamProtocol.WriteLineAsync(stream!, TeamProtocol.Result(request["id"], new JsonObject()), CancellationToken.None);
            }
        }
        var serving = ServeAsync(lease.Bridge, answers: false);
        await using var client = await TeamClient.StartAsync(far!.Open(Team), "p", "token").WaitAsync(Bridges.Plumbing);
        Assert.Equal(TeamRefusal.OutcomeUnknown, (await Assert.ThrowsAsync<TeamCallException>(() => client.CallAsync(TeamProtocol.Send, null).WaitAsync(Bridges.Plumbing))).Reason);
        await serving.WaitAsync(Bridges.Plumbing);

        var again = await link.ReconnectAsync().WaitAsync(Bridges.Plumbing);
        host.Far.TryDequeue(out far);
        _ = ServeAsync(again, answers: true);
        await using var next = await TeamClient.StartAsync(far!.Open(Team), "p", "token").WaitAsync(Bridges.Plumbing);
        await next.CallAsync(TeamProtocol.List, null).WaitAsync(Bridges.Plumbing);
        Assert.Equal([TeamProtocol.Send, TeamProtocol.List], calls);
    }

    [Fact]
    public async Task ALostBridge_CancelsNoLaunchOfAnother()
    {
        var registry = new LaunchRegistry(new ManualTime());
        LaunchTicket Register(string generation) => registry.Register(new(HostTarget.Wsl("Ubuntu"), Bridges.Instance, "p", generation, 1), 1000, new("/home/me"));
        var (old, current) = (Register("old"), Register("current"));
        registry.EndGeneration("old");
        Assert.Equal(LaunchState.Lost, (await old.Outcome.WaitAsync(Bridges.Plumbing)).State);
        Assert.False(current.Outcome.IsCompleted);
        Assert.Equal(1, registry.Count);
    }
}
