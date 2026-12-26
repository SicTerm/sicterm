using Sic.Core.Bridges;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What a bridge does when one end does not read: it waits, in bounded memory, and holds up nobody else.</summary>
[Collection(RealTimeLimits.Name)]
public sealed class BridgeBackpressureTests
{
    private static readonly BridgeOpen Team = new(BridgeKind.Team, 1000, 42);
    private const int Window = BridgeProtocol.Window;

    private static async Task<BridgeStream> AcceptAsync(BridgeMux mux) => await mux.AcceptAsync().WaitAsync(Bridges.Plumbing) ?? throw new InvalidOperationException("The connection ended.");

    private static byte[] Credit(int bytes) => BitConverter.GetBytes(bytes);

    [Fact]
    public async Task AConsumerThatStops_HoldsItsOwnWriterAlone()
    {
        var (windows, linux) = await Bridges.ConnectAsync();
        await using (windows) await using (linux)
        {
            var (stalled, busy) = (linux.Open(Team), linux.Open(Team));
            var (farStalled, farBusy) = (await AcceptAsync(windows), await AcceptAsync(windows));
            var sent = Bridges.Bytes(Window * 2);
            var writing = stalled.WriteAsync(sent).AsTask();
            // Another stream carries many windows while the first is full.
            var passed = Task.Run(async () => { await busy.WriteAsync(sent); await busy.WriteAsync(sent); busy.CompleteWrites(); });
            Assert.Equal(sent.Length * 2, (await Bridges.ReadToEndAsync(farBusy)).Length);
            await passed.WaitAsync(Bridges.Plumbing);
            Assert.False(writing.IsCompleted);
            Assert.Equal(Window, windows.Retained.Incoming);
            // Read, it goes on from where it was.
            var reading = Bridges.ReadToEndAsync(farStalled);
            await writing.WaitAsync(Bridges.Plumbing);
            stalled.CompleteWrites();
            Assert.Equal(sent, await reading);
        }
    }

    [Fact]
    public async Task Credit_IsSpentToTheByte_AndGivenBackAsItIsRead()
    {
        var (windows, far) = await Bridges.WindowsAsync();
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, Team);
            var stream = await AcceptAsync(windows);
            // Outgoing: no more than the window, however much there is.
            var writing = stream.WriteAsync(new byte[Window + 5]).AsTask();
            for (var got = 0; got < Window;) got += (await far.NextAsync(BridgeFrameType.Data)).Payload.Length;
            await windows.PingAfterAsync(far);
            Assert.False(writing.IsCompleted);
            await far.SendAsync(BridgeFrameType.Window, 2, Credit(3));
            Assert.Equal(3, (await far.NextAsync(BridgeFrameType.Data)).Payload.Length);
            Assert.False(writing.IsCompleted);
            await far.SendAsync(BridgeFrameType.Window, 2, Credit(100));
            Assert.Equal(2, (await far.NextAsync(BridgeFrameType.Data)).Payload.Length);
            await writing.WaitAsync(Bridges.Plumbing);

            // Incoming: a quarter of the window read is given back, and not a byte before.
            await far.SendAsync(BridgeFrameType.Data, 2, new byte[BridgeProtocol.MaxPayload]);
            await stream.ReadExactlyAsync(new byte[BridgeProtocol.WindowReturn - 1]).AsTask().WaitAsync(Bridges.Plumbing);
            await windows.PingAfterAsync(far);
            await stream.ReadExactlyAsync(new byte[1]).AsTask().WaitAsync(Bridges.Plumbing);
            Assert.Equal(Credit(BridgeProtocol.WindowReturn), (await far.NextAsync(BridgeFrameType.Window)).Payload);
        }
    }

    [Theory]
    [InlineData("data past the credit")]
    [InlineData("credit past the window")]
    [InlineData("credit that wraps")]
    [InlineData("credit of nothing")]
    public async Task ASenderThatIgnoresTheWindow_EndsTheConnection(string kind)
    {
        var (windows, far) = await Bridges.WindowsAsync();
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, Team);
            await AcceptAsync(windows);
            switch (kind)
            {
                case "data past the credit":
                    for (var i = 0; i < Window / BridgeProtocol.MaxPayload; i++) await far.SendAsync(BridgeFrameType.Data, 2, new byte[BridgeProtocol.MaxPayload]);
                    await windows.PingAfterAsync(far);
                    Assert.False(windows.Completion.IsCompleted);
                    await far.SendAsync(BridgeFrameType.Data, 2, [1]);
                    break;
                case "credit past the window": await far.SendAsync(BridgeFrameType.Window, 2, Credit(1)); break;
                case "credit that wraps": await far.SendAsync(BridgeFrameType.Window, 2, Credit(-1)); break;
                case "credit of nothing": await far.SendAsync(BridgeFrameType.Window, 2, Credit(0)); break;
            }
            Assert.Equal(BridgeReason.ProtocolError, (await windows.Completion.WaitAsync(Bridges.Plumbing)).Reason);
        }
    }

    [Fact]
    public async Task ASmallerWindow_IsTheCreditItGives_ToTheByte()
    {
        // Windows says it takes in 64 KiB a stream: that is what Linux may send, and one byte more ends the connection.
        const int small = BridgeProtocol.MaxPayload;
        var (windows, far) = await Bridges.WindowsAsync(window: small);
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, Team);
            var stream = await AcceptAsync(windows);
            await far.SendAsync(BridgeFrameType.Data, 2, new byte[small]);
            await windows.PingAfterAsync(far);
            Assert.False(windows.Completion.IsCompleted);
            await stream.ReadExactlyAsync(new byte[1000]).AsTask().WaitAsync(Bridges.Plumbing);
            Assert.Equal(Credit(1000), (await far.NextAsync(BridgeFrameType.Window)).Payload);
            // What Windows sends is by Linux' own window, which is version 1's.
            await stream.WriteAsync(new byte[Window]).AsTask().WaitAsync(Bridges.Plumbing);
            await far.SendAsync(BridgeFrameType.Data, 2, new byte[1001]);
            Assert.Equal(BridgeReason.ProtocolError, (await windows.Completion.WaitAsync(Bridges.Plumbing)).Reason);
        }
        // Both proper ends pass any amount through it.
        var (near, linux) = await Bridges.ConnectAsync(Bridges.Hello() with { Window = small });
        await using (near) await using (linux)
        {
            var (sent, opened) = (Bridges.Bytes(Window * 2), linux.Open(Team));
            var writing = Task.Run(async () => { await opened.WriteAsync(sent); opened.CompleteWrites(); });
            Assert.Equal(sent, await Bridges.ReadToEndAsync(await AcceptAsync(near)));
            await writing.WaitAsync(Bridges.Plumbing);
        }
    }

    [Fact]
    public async Task StreamsNobodyAccepts_CountUntilSomeoneDoes_HoweverManyWereReset()
    {
        var (windows, far) = await Bridges.WindowsAsync(maxStreams: 4);
        await using (windows)
        {
            var id = 2u;
            var refused = 0;
            for (var i = 0; i < 500; i++, id += 2)
            {
                await far.SendAsync(BridgeFrameType.Open, id, Team);
                await far.SendAsync(BridgeFrameType.Reset, id, new BridgeReasonMessage(BridgeReason.Cancelled));
                if (i < 4) continue;
                var reset = await far.NextAsync(BridgeFrameType.Reset);
                Assert.Equal((id, BridgeReason.Busy), (reset.Stream, BridgeProtocol.Deserialize<BridgeReasonMessage>(reset.Payload).Reason));
                refused++;
            }
            Assert.Equal((496, 4, 0), (refused, windows.Held, windows.Count));
            Assert.Equal(BridgeReason.Busy, Assert.Throws<BridgeStreamException>(() => windows.Open(new(BridgeKind.Stat, Path: "/a"))).Reason);
            // Accepting passes over those that are gone, which makes room again.
            var accepting = AcceptAsync(windows);
            await Bridges.UntilAsync(() => windows.Held == 0, "Passing over the streams that were reset");
            await far.SendAsync(BridgeFrameType.Open, id, Team);
            Assert.Equal(id, (await accepting).Id);
            Assert.Equal((1, 1), (windows.Held, windows.Count));
            // One accepted and then reset is counted no longer.
            await far.SendAsync(BridgeFrameType.Reset, id, new BridgeReasonMessage(BridgeReason.Cancelled));
            await Bridges.UntilAsync(() => windows.Held == 0, "The reset of an accepted stream");
        }
    }

    [Fact]
    public async Task StreamsTakeTurns_AndControlIsNotHeldUpByData()
    {
        // A wire that takes next to nothing, so that all of it is queued before any is read.
        var (windows, far) = await Bridges.WindowsAsync(holds: 1);
        await using (windows)
        {
            for (var id = 2u; id <= 6; id += 2) await far.SendAsync(BridgeFrameType.Open, id, Team);
            var streams = new[] { await AcceptAsync(windows), await AcceptAsync(windows), await AcceptAsync(windows) };
            foreach (var stream in streams) await stream.WriteAsync(new byte[Window]).AsTask().WaitAsync(Bridges.Plumbing);
            await far.SendAsync(BridgeFrameType.Ping, 0, new byte[BridgeProtocol.PingSize]);
            await Task.Delay(20);
            var order = new List<uint>();
            var pong = -1;
            while (order.Count < 3 * Window / BridgeProtocol.MaxPayload)
            {
                var frame = (await far.NextAsync())!.Value;
                if (frame.Type == BridgeFrameType.Pong) pong = order.Count;
                else if (frame.Type == BridgeFrameType.Data) { Assert.Equal(BridgeProtocol.MaxPayload, frame.Payload.Length); order.Add(frame.Stream); }
            }
            // The first write may leave before the others are there; after it, no stream has two turns while another waits.
            Assert.All(order.Skip(1).SkipLast(1).Chunk(3).Where(turn => turn.Length == 3), turn => Assert.Equal(3, turn.Distinct().Count()));
            Assert.InRange(pong, 0, 3);
        }
    }

    [Fact]
    public async Task ControlFrames_DoNotShutDataOut()
    {
        var (windows, far) = await Bridges.WindowsAsync(holds: 1);
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, Team);
            var stream = await AcceptAsync(windows);
            for (var i = 0; i < 200; i++) await far.SendAsync(BridgeFrameType.Ping, 0, new byte[BridgeProtocol.PingSize]);
            await stream.WriteAsync(new byte[1]);
            var before = 0;
            while ((await far.NextAsync())!.Value.Type != BridgeFrameType.Data) before++;
            // Some were on the wire already; the rest had to let it through.
            Assert.InRange(before, 0, 199);
        }
    }

    [Fact]
    public async Task EveryStreamFull_IsAllTheMemoryThereIs()
    {
        var (windows, linux) = await Bridges.ConnectAsync();
        await using (windows) await using (linux)
        {
            var writing = Enumerable.Range(0, BridgeProtocol.MaxStreams).Select(_ => linux.Open(Team).WriteAsync(new byte[Window * 2]).AsTask()).ToArray();
            Assert.Equal(BridgeReason.Busy, Assert.Throws<BridgeStreamException>(() => linux.Open(Team)).Reason);
            await Bridges.UntilAsync(() => windows.Retained.Incoming == BridgeProtocol.MaxQueued && linux.Retained.Outgoing == 0, "Every stream's filling");
            Assert.All(writing, task => Assert.False(task.IsCompleted));
            await linux.DisposeAsync();
            foreach (var task in writing) await Assert.ThrowsAsync<BridgeStreamException>(() => task.WaitAsync(Bridges.Plumbing));
        }
    }

    [Fact]
    public async Task ManySmallFrames_TakeNoMoreThanTheirBytes_AndAnIdleStreamNothing()
    {
        var (windows, far) = await Bridges.WindowsAsync();
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, Team);
            var stream = await AcceptAsync(windows);
            for (var i = 0; i < 1000; i++) await far.SendAsync(BridgeFrameType.Data, 2, [(byte)i]);
            await windows.PingAfterAsync(far);
            Assert.Equal(1024, windows.Retained.Incoming);
            var read = new byte[1000];
            await stream.ReadExactlyAsync(read).AsTask().WaitAsync(Bridges.Plumbing);
            Assert.Equal(Enumerable.Range(0, 1000).Select(i => (byte)i), read);
            Assert.Equal(0, windows.Retained.Incoming);
        }
    }

    [Fact]
    public async Task AFarEndThatAsksAndNeverReads_IsCutOff()
    {
        var (windows, far) = await Bridges.WindowsAsync(holds: 1);
        await using (windows)
        {
            for (var i = 0; i < 4000 && !windows.Completion.IsCompleted; i++) await far.SendAsync(BridgeFrameType.Ping, 0, new byte[BridgeProtocol.PingSize]);
            Assert.Equal(BridgeReason.ProtocolError, (await windows.Completion.WaitAsync(Bridges.Plumbing)).Reason);
        }
    }

    [Fact]
    public void TheQueue_KeepsItsOrderAsItWrapsAndGrows()
    {
        var (queue, expected, random) = (new BridgeQueue(), new Queue<byte>(), new Random(7));
        for (var i = 0; i < 3000; i++)
        {
            var bytes = Bridges.Bytes(random.Next(1, 900), i);
            if (queue.Count + bytes.Length <= Window) { queue.Append(bytes); foreach (var one in bytes) expected.Enqueue(one); }
            var taken = new byte[random.Next(0, 850)];
            var count = queue.Take(taken);
            for (var j = 0; j < count; j++) Assert.Equal(expected.Dequeue(), taken[j]);
        }
        Assert.Equal(expected.Count, queue.Count);
        Assert.Throws<InvalidOperationException>(() => queue.Append(new byte[Window + 1]));
    }
}

internal static class BridgeTestExtensions
{
    /// <summary>
    /// Lets the connection finish what it was sent: a ping sent now is answered after all that came before it was taken in. Fails when a
    /// data or window frame comes first, which the test calling this says there is not.
    /// </summary>
    public static async Task PingAfterAsync(this BridgeMux mux, RawEnd far)
    {
        await far.SendAsync(BridgeFrameType.Ping, 0, new byte[BridgeProtocol.PingSize]);
        var next = await far.NextAsync();
        if (mux.Completion.IsCompleted) return;
        Assert.Equal(BridgeFrameType.Pong, next!.Value.Type);
    }
}
