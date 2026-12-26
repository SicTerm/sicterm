using System.Text;
using Sic.Core.Bridges;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The bridge's wire: its bytes, what it refuses, and the handshake.</summary>
[Collection(RealTimeLimits.Name)]
public sealed class BridgeProtocolTests
{
    [Fact]
    public void Frames_HaveTheirBytes()
    {
        Assert.Equal("5349434201000000", Convert.ToHexString(BridgeProtocol.Preface));
        Assert.Equal("0200000003000000040000006869", Convert.ToHexString(BridgeProtocol.Encode(BridgeFrameType.Data, 3, "hi"u8)));
        Assert.Equal("000000000201000005000000", Convert.ToHexString(BridgeProtocol.Encode(BridgeFrameType.Fin, 258, [])));
        Assert.Equal("04000000020000000700000000000100", Convert.ToHexString(BridgeProtocol.Encode(BridgeFrameType.Window, 2, [0, 0, 1, 0])));
        Assert.Equal("{\"kind\":\"team\",\"uid\":1000,\"pid\":7}", Encoding.UTF8.GetString(BridgeProtocol.Serialize(new BridgeOpen(BridgeKind.Team, 1000, 7))));
        Span<byte> ping = stackalloc byte[BridgeProtocol.PingSize];
        BridgeClock.WritePing(ping, 1, 2);
        Assert.Equal("010000000200000000000000", Convert.ToHexString(ping));
    }

    [Fact]
    public async Task Frames_AreReadWhateverPiecesTheyComeIn()
    {
        byte[] wire = [.. BridgeProtocol.Encode(BridgeFrameType.Data, 1, "one"u8), .. BridgeProtocol.Encode(BridgeFrameType.Fin, 1, []), .. BridgeProtocol.Encode(BridgeFrameType.Data, 3, Bridges.Bytes(5000))];
        foreach (var pieces in new[] { [wire], wire.Select(one => new[] { one }).ToArray(), wire.Chunk(7).ToArray() })
        {
            var reader = new BridgeFrameReader(new PiecesStream(pieces));
            var first = (await reader.ReadAsync(CancellationToken.None))!.Value;
            Assert.Equal((BridgeFrameType.Data, 1u, "one"), (first.Type, first.StreamId, Encoding.UTF8.GetString(first.Payload.Span)));
            Assert.Equal(BridgeFrameType.Fin, (await reader.ReadAsync(CancellationToken.None))!.Value.Type);
            Assert.Equal(Bridges.Bytes(5000), (await reader.ReadAsync(CancellationToken.None))!.Value.Payload.ToArray());
            Assert.Null(await reader.ReadAsync(CancellationToken.None));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(14)]
    public async Task AFrameCutShort_IsNotAnEnd(int kept)
    {
        var frame = BridgeProtocol.Encode(BridgeFrameType.Data, 1, "one"u8);
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await new BridgeFrameReader(new PiecesStream(frame[..kept])).ReadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("0100010001000000 04 00 0000")] // 65,537 bytes
    [InlineData("FFFFFFFF01000000 04 00 0000")]
    [InlineData("0100000001000000 04 01 0000")] // a flag
    [InlineData("0100000001000000 04 00 0100")] // a reserved byte
    [InlineData("0100000001000000 04 00 0001")]
    [InlineData("0100000001000000 00 00 0000")] // no such type
    [InlineData("0100000001000000 0B 00 0000")]
    [InlineData("0000000001000000 04 00 0000")] // DATA of nothing
    [InlineData("0100000001000000 05 00 0000")] // FIN of something
    [InlineData("0300000001000000 07 00 0000")] // WINDOW of three bytes
    [InlineData("0104000001000000 06 00 0000")] // a reason of 1,025 bytes
    [InlineData("0140000001000000 03 00 0000")] // an OPEN of 16,385 bytes
    [InlineData("0100000000000000 04 00 0000")] // DATA on stream 0
    [InlineData("0C00000001000000 08 00 0000")] // PING on a stream
    [InlineData("0200000002000000 01 00 0000")] // HELLO on a stream
    public void AHeaderVersion1DoesNotHave_IsRefused(string header) =>
        Assert.Throws<BridgeProtocolException>(() => BridgeProtocol.ParseHeader(Convert.FromHexString(header.Replace(" ", ""))));

    [Theory]
    [InlineData("5349434201000000", null)]
    [InlineData("5349434201070000", null)] // a later minor version
    [InlineData("5349434202000000", BridgeReason.Incompatible)]
    [InlineData("5349434201000001", BridgeReason.Incompatible)]
    [InlineData("57656C636F6D6520", BridgeReason.Incompatible)] // a login script's "Welcome "
    [InlineData("53494342", BridgeReason.Disconnected)]
    [InlineData("", BridgeReason.Disconnected)]
    public async Task ThePreface_NamesTheVersion(string bytes, string? reason)
    {
        var read = BridgeProtocol.ReadPrefaceAsync(new MemoryStream(Convert.FromHexString(bytes)), CancellationToken.None);
        if (reason is null) await read;
        else Assert.Equal(reason, (await Assert.ThrowsAsync<BridgeRefusedException>(() => read)).Reason);
    }

    [Fact]
    public void Messages_ComeBackAsTheyWereWritten_AndWhatIsNotOneIsRefusedWithoutRepeatingIt()
    {
        // The same check sic doctor makes of the published file.
        Assert.True(BridgeDoctor.Check("0.9.80") is { Ok: true, Messages: true, Native: true, Sqlite.Length: > 0, Failed.Count: 0 });
        Assert.Equal("team", BridgeProtocol.Deserialize<BridgeOpen>("{\"kind\":\"team\",\"later\":{\"a\":1}}"u8).Kind);
        foreach (var bad in new[] { "", "null", "[]", "{}", "{\"kind\":null}", "{\"kind\":\"team\",\"kind\":\"stat\"}", "{\"kind\":\"team\",\"uid\":\"1000\"}", "{\"kind\":\"team\",\"uid\":-1}", "{\"kind\":\"team\",\"later\":[[[[[[[[[1]]]]]]]]]}" })
            Assert.Throws<BridgeProtocolException>(() => BridgeProtocol.Deserialize<BridgeOpen>(Encoding.UTF8.GetBytes(bad)));
        var secret = TeamIds.NewToken();
        Assert.DoesNotContain(secret, Assert.Throws<BridgeProtocolException>(() => BridgeProtocol.Deserialize<LaunchRequest>(Encoding.UTF8.GetBytes("{\"proof\":\"" + secret + "\", \"" + secret + "\"}"))).ToString());
        Assert.Throws<ArgumentException>(() => BridgeProtocol.Serialize(new BridgeOpen(BridgeKind.Stat, Path: "/" + new string('a', BridgeProtocol.MaxControlJson))));
        Assert.True(BridgeProtocol.SerializeReason(BridgeReason.Busy, new string('\u0001', 5000)).Length <= BridgeProtocol.MaxReason);
    }

    [Fact]
    public void AHello_IsCheckedFieldByField()
    {
        var hello = Bridges.Hello();
        BridgeProtocol.Check(hello);
        foreach (var bad in new[]
        {
            hello with { Generation = "g" }, hello with { Generation = hello.Generation.ToUpperInvariant() + "0" }, hello with { Instance = "../../etc" }, hello with { Product = "" },
            hello with { Window = 0 }, hello with { Window = BridgeProtocol.Window + 1 }, hello with { MaxStreams = 0 }, hello with { MaxStreams = 65 }
        }) Assert.Throws<BridgeProtocolException>(() => BridgeProtocol.Check(bad));
        Assert.Null(BridgeProtocol.Refusal(hello, "0.9.80"));
        Assert.Equal(BridgeReason.Incompatible, BridgeProtocol.Refusal(hello, "0.9.81")!.Reason);
        Assert.Equal(BridgeReason.Incompatible, BridgeProtocol.Refusal(hello with { TeamProtocol = TeamProtocol.Version + 1 }, "0.9.80")!.Reason);
        Assert.Equal(BridgeReason.Unsupported, BridgeProtocol.Refusal(hello with { Required = ["team", "teleport"] }, "0.9.80")!.Reason);
    }

    [Fact]
    public void AReady_IsUsedOnlyFromTheBridgeThatWasAsked()
    {
        var hello = Bridges.Hello();
        var ready = Bridges.Ready(hello);
        Assert.Null(BridgeProtocol.Refusal(hello, ready, 1000));
        Assert.Null(BridgeProtocol.Refusal(hello, ready, null));
        foreach (var other in new[]
        {
            ready with { Generation = BridgeProtocol.NewGeneration() }, ready with { Product = "0.9.79" }, ready with { TeamProtocol = 99 }, ready with { Uid = 0 },
            ready with { Socket = "/tmp/c.sock" }, ready with { Socket = "/run/../run/sicterm/" + Bridges.Instance + "/c.sock" }, ready with { Features = ["team", "run"] }
        }) Assert.Equal(BridgeReason.Incompatible, BridgeProtocol.Refusal(hello, other, 1000)!.Reason);
    }

    [Fact]
    public async Task ARefusedHandshake_SaysWhyAtBothEnds()
    {
        var hello = Bridges.Hello();
        var prepared = false;
        async Task<(BridgeRefusedException Windows, BridgeRefusedException Linux)> RefusedAsync(string product, Func<BridgeHello, CancellationToken, Task<BridgeReady>> prepare)
        {
            var (up, down) = (Bridges.Wire(), Bridges.Wire());
            var linux = BridgeMux.AcceptAsync(up.Read, down.Write, product, prepare);
            var windows = await Assert.ThrowsAsync<BridgeRefusedException>(() => BridgeMux.ConnectAsync(down.Read, up.Write, hello).WaitAsync(Bridges.Plumbing));
            return (windows, await Assert.ThrowsAsync<BridgeRefusedException>(() => linux.WaitAsync(Bridges.Plumbing)));
        }
        var version = await RefusedAsync("0.9.79", (asked, _) => { prepared = true; return Task.FromResult(Bridges.Ready(asked)); });
        Assert.Equal((BridgeReason.Incompatible, BridgeReason.Incompatible), (version.Windows.Reason, version.Linux.Reason));
        Assert.Contains("0.9.79", version.Windows.Message);
        // Nothing is locked or listened at for a SicTerm this sic does not serve.
        Assert.False(prepared);
        var busy = await RefusedAsync("0.9.80", (_, _) => throw new BridgeRefusedException(BridgeReason.InstanceBusy, "Another one runs."));
        Assert.Equal((BridgeReason.InstanceBusy, "Another one runs."), (busy.Windows.Reason, busy.Windows.Message));
    }

    [Fact]
    public async Task AHandshakeThatDoesNotCome_EndsAfterFiveSeconds_AndOneCutShortAtOnce()
    {
        var time = new ManualTime();
        var (up, down) = (Bridges.Wire(), Bridges.Wire());
        var connecting = BridgeMux.ConnectAsync(down.Read, up.Write, Bridges.Hello(), time: time);
        time.Advance(BridgeProtocol.HandshakeTimeout - TimeSpan.FromMilliseconds(1));
        await Task.Delay(20);
        Assert.False(connecting.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(BridgeReason.Disconnected, (await Assert.ThrowsAsync<BridgeRefusedException>(() => connecting.WaitAsync(Bridges.Plumbing))).Reason);

        (up, down) = (Bridges.Wire(), Bridges.Wire());
        connecting = BridgeMux.ConnectAsync(down.Read, up.Write, Bridges.Hello());
        await down.Write.WriteAsync(BridgeProtocol.Preface.ToArray());
        await down.Write.DisposeAsync();
        Assert.Equal(BridgeReason.Disconnected, (await Assert.ThrowsAsync<BridgeRefusedException>(() => connecting.WaitAsync(Bridges.Plumbing))).Reason);
    }

    [Fact]
    public void Diagnostics_KeepTheEndAlone_AndNoSecret()
    {
        var kept = new BridgeDiagnostics();
        var secret = TeamIds.NewToken();
        kept.Append(Encoding.UTF8.GetBytes("proof " + secret[..10]));
        kept.Append(Encoding.UTF8.GetBytes(secret[10..] + " refused\n"));
        Assert.Equal("proof [removed] refused\n", kept.ToString());
        kept.Append(Encoding.UTF8.GetBytes(new string('x', BridgeDiagnostics.Limit)));
        Assert.Equal(BridgeDiagnostics.Limit, kept.ToString().Length);
        // The start of what is kept can be the end of a secret.
        kept.Append(Encoding.UTF8.GetBytes(secret + new string('y', BridgeDiagnostics.Limit - 20)));
        Assert.Equal(new string('y', BridgeDiagnostics.Limit - 20), kept.ToString());
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData("/home/me/a b", true)]
    [InlineData("/home/me/", false)]
    [InlineData("/home/../root", false)]
    [InlineData("home", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AStat_AsksAboutAFullPath(string? path, bool asked) => Assert.Equal(asked, BridgeProtocol.IsStatPath(path));
}
