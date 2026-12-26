using System.Security.Cryptography;
using System.Text;
using Sic.Core.Bridges;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Many streams over one connection: their numbers, their ends and the connection's.</summary>
[Collection(RealTimeLimits.Name)]
public sealed class BridgeMuxTests
{
    private static readonly BridgeOpen Team = new(BridgeKind.Team, 1000, 42);

    private static async Task<BridgeStream> AcceptAsync(BridgeMux mux) => await mux.AcceptAsync().WaitAsync(Bridges.Plumbing) ?? throw new InvalidOperationException("The connection ended.");

    private static async Task<string> ReasonAsync(Func<Task> action) => (await Assert.ThrowsAsync<BridgeStreamException>(() => action().WaitAsync(Bridges.Plumbing))).Reason;

    [Fact]
    public async Task ManyStreamsAtOnce_EachCarryTheirOwn()
    {
        var (windows, linux) = await Bridges.ConnectAsync();
        await using (windows) await using (linux)
        {
            var echo = Task.Run(async () =>
            {
                var serving = new List<Task>();
                for (var i = 0; i < 24; i++)
                {
                    var stream = await AcceptAsync(windows);
                    serving.Add(Task.Run(async () => { await stream.CopyToAsync(stream); stream.CompleteWrites(); }));
                }
                await Task.WhenAll(serving);
            });
            await Task.WhenAll(Enumerable.Range(0, 24).Select(async i =>
            {
                await using var stream = linux.Open(Team);
                var sent = Bridges.Bytes(300_000 + i * 1000, i);
                var reading = Bridges.ReadToEndAsync(stream);
                foreach (var chunk in sent.Chunk(1 + i * 911)) await stream.WriteAsync(chunk).AsTask().WaitAsync(Bridges.Plumbing);
                stream.CompleteWrites();
                Assert.Equal(SHA256.HashData(sent), SHA256.HashData(await reading));
            }));
            await echo.WaitAsync(Bridges.Plumbing);
            await Bridges.UntilAsync(() => windows.Count == 0 && linux.Count == 0, "The end of every stream");
        }
    }

    [Fact]
    public async Task LinuxOpensEvenStreams_WindowsOdd_EachItsOwnKinds()
    {
        var (windows, linux) = await Bridges.ConnectAsync();
        await using (windows) await using (linux)
        {
            Assert.Equal([2u, 4u], [linux.Open(Team).Id, linux.Open(new(BridgeKind.Redeem, 1000, 1)).Id]);
            Assert.Equal([1u, 3u], [windows.Open(new(BridgeKind.Stat, Path: "/a")).Id, windows.Open(new(BridgeKind.Stat, Path: "/b")).Id]);
            var team = await AcceptAsync(windows);
            Assert.Equal((2u, Team, windows.Generation), (team.Id, team.Opened, team.Generation));
            Assert.Equal("/a", (await AcceptAsync(linux)).Opened.Path);
            Assert.Throws<ArgumentException>(() => windows.Open(Team));
            Assert.Throws<ArgumentException>(() => linux.Open(new(BridgeKind.Stat, Path: "/a")));
        }
    }

    public static TheoryData<string> Violations => ["wrong parity", "opened twice", "out of order", "never opened", "wrong side's kind", "data after the end", "second hello", "unasked pong", "not json"];

    [Theory]
    [MemberData(nameof(Violations))]
    public async Task WhatTheProtocolDoesNotAllow_EndsTheConnection_AndSaysSo(string kind)
    {
        var (windows, far) = await Bridges.WindowsAsync();
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, Team);
            var open = await AcceptAsync(windows);
            switch (kind)
            {
                case "wrong parity": await far.SendAsync(BridgeFrameType.Open, 3, Team); break;
                case "opened twice": await far.SendAsync(BridgeFrameType.Open, 2, Team); break;
                case "out of order": await far.SendAsync(BridgeFrameType.Open, 6, Team); break;
                case "never opened": await far.SendAsync(BridgeFrameType.Data, 4, [1]); break;
                case "wrong side's kind": await far.SendAsync(BridgeFrameType.Open, 4, new BridgeOpen(BridgeKind.Stat, Path: "/a")); break;
                case "data after the end": await far.SendAsync(BridgeFrameType.Fin, 2, []); await far.SendAsync(BridgeFrameType.Data, 2, [1]); break;
                case "second hello": await far.SendAsync(BridgeFrameType.Hello, 0, Bridges.Hello()); break;
                case "unasked pong": await far.SendAsync(BridgeFrameType.Pong, 0, new byte[BridgeProtocol.PongSize]); break;
                case "not json": await far.SendAsync(BridgeFrameType.Open, 4, "{"u8.ToArray()); break;
            }
            Assert.Equal(BridgeReason.ProtocolError, (await windows.Completion.WaitAsync(Bridges.Plumbing)).Reason);
            var said = await far.NextAsync(BridgeFrameType.GoAway);
            Assert.Equal(BridgeReason.ProtocolError, BridgeProtocol.Deserialize<BridgeReasonMessage>(said.Payload).Reason);
            Assert.Equal(BridgeReason.ProtocolError, await ReasonAsync(() => open.WriteAsync(new byte[1]).AsTask()));
            // Nothing follows it, and its owner closing the connection is the end.
            await windows.DisposeAsync();
            Assert.Null(await far.NextAsync());
        }
    }

    /// <summary>A stream that fails, once told to, in a way no stream should.</summary>
    private sealed class OddStream(Stream inner) : Stream
    {
        public volatile bool Odd;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            return Odd ? throw new NotSupportedException("Odd.") : read;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => Odd ? throw new NotSupportedException("Odd.") : inner.WriteAsync(buffer, cancellationToken);
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureOfNoKnownKind_EndsTheConnectionAllTheSame(bool reading)
    {
        var hello = Bridges.Hello();
        var (up, down) = (Bridges.Wire(), Bridges.Wire());
        var (input, output) = (new OddStream(down.Read), new OddStream(up.Write));
        var accepting = BridgeMux.AcceptAsync(up.Read, down.Write, hello.Product, (asked, _) => Task.FromResult(Bridges.Ready(asked)));
        var windows = await BridgeMux.ConnectAsync(input, output, hello, 1000).WaitAsync(Bridges.Plumbing);
        await using var linux = await accepting.WaitAsync(Bridges.Plumbing);
        var open = linux.Open(Team);
        var stream = await AcceptAsync(windows);
        if (reading) { input.Odd = true; await open.WriteAsync(new byte[1]); }
        else { output.Odd = true; await stream.WriteAsync(new byte[1]); }
        Assert.Equal(BridgeReason.ProtocolError, (await windows.Completion.WaitAsync(Bridges.Plumbing)).Reason);
        Assert.Equal(BridgeReason.ProtocolError, await ReasonAsync(() => stream.ReadAsync(new byte[8]).AsTask()));
        await windows.DisposeAsync().AsTask().WaitAsync(Bridges.Plumbing);
        await linux.Completion.WaitAsync(Bridges.Plumbing);
    }

    [Fact]
    public async Task AnEnd_ComesAfterWhatWasWritten_AndLeavesTheOtherDirectionOpen()
    {
        var (windows, linux) = await Bridges.ConnectAsync();
        await using (windows) await using (linux)
        {
            var near = linux.Open(Team);
            var sent = Bridges.Bytes(200_000);
            await near.WriteAsync(sent);
            near.CompleteWrites();
            await Assert.ThrowsAsync<InvalidOperationException>(() => near.WriteAsync(new byte[1]).AsTask());
            var far = await AcceptAsync(windows);
            Assert.Equal(sent, await Bridges.ReadToEndAsync(far));
            await far.WriteAsync("answer"u8.ToArray());
            // Disposed with an answer still to go: the answer goes.
            await far.DisposeAsync();
            Assert.Equal("answer", Encoding.UTF8.GetString(await Bridges.ReadToEndAsync(near)));
            Assert.False(near.Aborted.IsCancellationRequested);
        }
    }

    [Fact]
    public async Task AReset_FailsBothEndsOfItsStreamAlone_AndLateFramesAreDropped()
    {
        var (windows, far) = await Bridges.WindowsAsync();
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, Team);
            await far.SendAsync(BridgeFrameType.Open, 4, Team);
            var (first, second) = (await AcceptAsync(windows), await AcceptAsync(windows));
            var reading = first.ReadAsync(new byte[1]).AsTask();
            first.Abort(BridgeReason.Cancelled, "Enough.");
            Assert.Equal(BridgeReason.Cancelled, await ReasonAsync(() => reading));
            Assert.Equal(BridgeReason.Cancelled, await ReasonAsync(() => first.WriteAsync(new byte[1]).AsTask()));
            await Bridges.UntilAsync(() => first.Aborted.IsCancellationRequested, "The stream's cancellation");
            var reset = await far.NextAsync(BridgeFrameType.Reset);
            Assert.Equal((2u, "Enough."), (reset.Stream, BridgeProtocol.Deserialize<BridgeReasonMessage>(reset.Payload).Message));
            // On their way when it was reset.
            await far.SendAsync(BridgeFrameType.Data, 2, [1, 2, 3]);
            await far.SendAsync(BridgeFrameType.Fin, 2, []);
            await far.SendAsync(BridgeFrameType.Reset, 2, new BridgeReasonMessage(BridgeReason.Closed));
            await far.SendAsync(BridgeFrameType.Data, 4, "still here"u8.ToArray());
            var buffer = new byte[64];
            Assert.Equal("still here", Encoding.UTF8.GetString(buffer, 0, await second.ReadAsync(buffer).AsTask().WaitAsync(Bridges.Plumbing)));
            // The far end's own, with the reason it gives.
            await far.SendAsync(BridgeFrameType.Reset, 4, new BridgeReasonMessage("later_word", "Gone."));
            Assert.Equal("later_word", await ReasonAsync(() => second.ReadAsync(buffer).AsTask()));
            Assert.False(windows.Completion.IsCompleted);
        }
    }

    [Fact]
    public async Task ACancelledRead_TakesNothingFromTheStream()
    {
        var (windows, linux) = await Bridges.ConnectAsync();
        await using (windows) await using (linux)
        {
            var near = linux.Open(Team);
            var far = await AcceptAsync(windows);
            using var stop = new CancellationTokenSource();
            var reading = far.ReadAsync(new byte[8], stop.Token).AsTask();
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(Bridges.Plumbing));
            await near.WriteAsync("whole"u8.ToArray());
            near.CompleteWrites();
            Assert.Equal("whole", Encoding.UTF8.GetString(await Bridges.ReadToEndAsync(far)));
        }
    }

    [Fact]
    public async Task AKindOfALaterVersion_AndAStreamPastTheLimit_AreRefusedAlone()
    {
        var (windows, far) = await Bridges.WindowsAsync(maxStreams: 2);
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, new BridgeOpen("files"));
            await far.SendAsync(BridgeFrameType.Data, 2, [1]);
            Assert.Equal(BridgeReason.Unsupported, BridgeProtocol.Deserialize<BridgeReasonMessage>((await far.NextAsync(BridgeFrameType.Reset)).Payload).Reason);
            for (var id = 4u; id <= 8; id += 2) await far.SendAsync(BridgeFrameType.Open, id, Team);
            var refused = await far.NextAsync(BridgeFrameType.Reset);
            Assert.Equal((8u, BridgeReason.Busy), (refused.Stream, BridgeProtocol.Deserialize<BridgeReasonMessage>(refused.Payload).Reason));
            Assert.Equal(BridgeReason.Busy, Assert.Throws<BridgeStreamException>(() => windows.Open(new(BridgeKind.Stat, Path: "/a"))).Reason);
            Assert.False(windows.Completion.IsCompleted);
        }
    }

    [Fact]
    public async Task GoingAway_TakesNoNewStream_AndLetsTheOpenOnesFinish()
    {
        var (windows, linux) = await Bridges.ConnectAsync();
        await using (windows) await using (linux)
        {
            var near = linux.Open(Team);
            var far = await AcceptAsync(windows);
            var closing = windows.ShutdownAsync(TimeSpan.FromSeconds(30));
            await linux.FarGoingAway.WaitAsync(Bridges.Plumbing);
            Assert.Equal(BridgeReason.GoingAway, Assert.Throws<BridgeStreamException>(() => linux.Open(Team)).Reason);
            Assert.Equal(BridgeReason.GoingAway, Assert.Throws<BridgeStreamException>(() => windows.Open(new(BridgeKind.Stat, Path: "/a"))).Reason);
            Assert.False(closing.IsCompleted);
            await near.WriteAsync("last"u8.ToArray());
            near.CompleteWrites();
            Assert.Equal("last", Encoding.UTF8.GetString(await Bridges.ReadToEndAsync(far)));
            await far.DisposeAsync();
            await closing.WaitAsync(Bridges.Plumbing);
            Assert.Equal(BridgeReason.Closed, (await windows.Completion).Reason);
            Assert.Equal(BridgeReason.Disconnected, (await linux.Completion.WaitAsync(Bridges.Plumbing)).Reason);
        }
    }

    [Fact]
    public async Task ALostConnection_FailsWhatIsOpen_ButNotWhatHadArrivedWhole()
    {
        var (windows, far) = await Bridges.WindowsAsync();
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, Team);
            await far.SendAsync(BridgeFrameType.Data, 2, "whole"u8.ToArray());
            await far.SendAsync(BridgeFrameType.Fin, 2, []);
            await far.SendAsync(BridgeFrameType.Open, 4, Team);
            await far.SendAsync(BridgeFrameType.Data, 4, "par"u8.ToArray());
            var (whole, part) = (await AcceptAsync(windows), await AcceptAsync(windows));
            var ping = windows.PingAsync();
            await far.EndAsync();
            Assert.Equal(BridgeReason.Disconnected, (await windows.Completion.WaitAsync(Bridges.Plumbing)).Reason);
            Assert.Equal("whole", Encoding.UTF8.GetString(await Bridges.ReadToEndAsync(whole)));
            Assert.Equal(BridgeReason.Disconnected, await ReasonAsync(() => part.ReadAsync(new byte[8]).AsTask()));
            Assert.Equal(BridgeReason.Disconnected, await ReasonAsync(() => whole.WriteAsync(new byte[8]).AsTask()));
            Assert.Equal(BridgeReason.Disconnected, await ReasonAsync(() => ping));
            Assert.Throws<BridgeStreamException>(() => windows.Open(new(BridgeKind.Stat, Path: "/a")));
            Assert.Null(await windows.AcceptAsync().WaitAsync(Bridges.Plumbing));
        }
    }

    // ---- a local connection joined to a stream ----

    [Theory]
    [InlineData("team\nrest", "team")]
    [InlineData("redeem\n", "redeem")]
    [InlineData("supervisor\n", "supervisor")]
    [InlineData("stat\n", null)] // Windows' alone to open
    [InlineData("TEAM\n", null)]
    [InlineData("team", null)]
    [InlineData("GET / HTTP/1.1 and so on\n", null)]
    public async Task ALocalConnection_SaysFirstWhatItIsFor(string sent, string? kind)
    {
        var stream = new MemoryStream(Encoding.ASCII.GetBytes(sent));
        Assert.Equal(kind, await BridgeRelay.ReadKindAsync(stream, CancellationToken.None));
        // What follows the line is the far end's to read.
        if (kind == "team") Assert.Equal("rest", new StreamReader(stream).ReadToEnd());
    }

    [Fact]
    public async Task ARelay_PassesEachEndOn_AndBothFailuresToTheOther()
    {
        var (windows, linux) = await Bridges.ConnectAsync();
        await using (windows) await using (linux)
        {
            var (client, local) = Bridges.Duplex();
            var relaying = BridgeRelay.RunAsync(local, local.EndWrites, linux.Open(Team));
            var far = await AcceptAsync(windows);
            await client.WriteAsync("question"u8.ToArray());
            client.EndWrites();
            Assert.Equal("question", Encoding.UTF8.GetString(await Bridges.ReadToEndAsync(far)));
            await far.WriteAsync("answer"u8.ToArray());
            far.CompleteWrites();
            Assert.Equal("answer", Encoding.UTF8.GetString(await Bridges.ReadToEndAsync(client)));
            await relaying.WaitAsync(Bridges.Plumbing);

            (client, local) = Bridges.Duplex();
            relaying = BridgeRelay.RunAsync(local, local.EndWrites, linux.Open(Team));
            far = await AcceptAsync(windows);
            far.Abort();
            Assert.Empty(await Bridges.ReadToEndAsync(client));
            await relaying.WaitAsync(Bridges.Plumbing);
        }
    }
}
