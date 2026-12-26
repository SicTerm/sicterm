using System.Text;
using System.Text.Json.Nodes;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The one reader of a connection's lines, and what a client says when its connection ends under a call.</summary>
public sealed class TeamLineReaderTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public async Task Lines_AreTheSameInOnePieceOrByteByByte()
    {
        var sent = Utf8("one\ntwo\r\n\nthrée €\nlast without an end");
        foreach (var pieces in new[] { [sent], sent.Select(one => new[] { one }).ToArray(), sent.Chunk(5).ToArray() })
        {
            var stream = new PiecesStream(pieces);
            using var reader = new TeamLineReader(stream);
            foreach (var expected in new[] { "one", "two", "", "thrée €", null, null }) Assert.Equal(expected, await reader.ReadLineAsync(CancellationToken.None));
            Assert.False(reader.Broken);
        }
    }

    [Fact]
    public async Task ALine_IsReadInBuffers_NotBytes()
    {
        var stream = new PiecesStream(Utf8(new string('a', 100_000) + "\nnext\n"));
        using var reader = new TeamLineReader(stream);
        Assert.Equal(100_000, (await reader.ReadLineAsync(CancellationToken.None))!.Length);
        Assert.InRange(stream.Reads, 1, 14);
        var reads = stream.Reads;
        Assert.Equal("next", await reader.ReadLineAsync(CancellationToken.None));
        // It came with the end of the line before.
        Assert.Equal(reads, stream.Reads);
    }

    [Theory]
    [InlineData(TeamProtocol.MaxLine, true)]
    [InlineData(TeamProtocol.MaxLine + 1, false)]
    public async Task TheLimit_IsInBytes(int bytes, bool taken)
    {
        // Two bytes a letter, so letters alone would pass twice this.
        var line = new string('é', bytes / 2) + (bytes % 2 == 1 ? "a" : "");
        using var reader = new TeamLineReader(new PiecesStream(Utf8(line + "\n")));
        if (taken) Assert.Equal(line, await reader.ReadLineAsync(CancellationToken.None));
        else await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ALineWithNoEnd_IsRefusedAtTheLimit_NotGathered()
    {
        var chunk = new byte[8192];
        Array.Fill(chunk, (byte)'a');
        var stream = new PiecesStream(Enumerable.Repeat(chunk, 400).ToArray());
        using var reader = new TeamLineReader(stream);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadLineAsync(CancellationToken.None));
        Assert.InRange(stream.Reads, 1, TeamProtocol.MaxLine / 8192 + 2);
    }

    [Fact]
    public async Task AReadStoppedBetweenLines_LosesNothing_AndOnePartwayBreaksTheReader()
    {
        var (near, far) = Bridges.Duplex();
        using var reader = new TeamLineReader(near);
        using (var stop = new CancellationTokenSource())
        {
            var reading = reader.ReadLineAsync(stop.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadLineAsync(CancellationToken.None));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(Bridges.Plumbing));
        }
        Assert.False(reader.Broken);
        await far.WriteAsync(Utf8("whole\npart"));
        Assert.Equal("whole", await reader.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing));
        using (var stop = new CancellationTokenSource(20))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadLineAsync(stop.Token).WaitAsync(Bridges.Plumbing));
        Assert.True(reader.Broken);
        await far.WriteAsync(Utf8(" of it\n"));
        await Assert.ThrowsAsync<IOException>(() => reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ADisposedReader_IsRefused_WhateverItHeld()
    {
        var reader = new TeamLineReader(new PiecesStream(Utf8("one\npart")));
        Assert.Equal("one", await reader.ReadLineAsync(CancellationToken.None));
        reader.Dispose();
        reader.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.ReadLineAsync(CancellationToken.None));
    }

    /// <summary>A server that answers hello and then does as the test says with each call.</summary>
    private static async Task<List<string>> ServeAsync(DuplexStream far, Func<JsonObject, Task<bool>> call)
    {
        var methods = new List<string>();
        using var reader = new TeamLineReader(far);
        while (await reader.ReadLineAsync(CancellationToken.None) is { } line)
        {
            var request = TeamProtocol.Parse(line)!;
            var method = request["method"]!.GetValue<string>();
            if (method != TeamProtocol.Hello)
            {
                methods.Add(method);
                if (!await call(request)) break;
            }
            else await TeamProtocol.WriteLineAsync(far, TeamProtocol.Result(request["id"], new JsonObject()), CancellationToken.None);
        }
        far.EndWrites();
        return methods;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,\"resu")]
    public async Task ACallWhoseConnectionEnds_IsOfUnknownOutcome_AndSentOnce(string? partOfAnAnswer)
    {
        var (near, far) = Bridges.Duplex();
        var serving = ServeAsync(far, async _ => { if (partOfAnAnswer is not null) await far.WriteAsync(Utf8(partOfAnAnswer)); return false; });
        await using var client = await TeamClient.StartAsync(near, "local:p", "token").WaitAsync(Bridges.Plumbing);
        var lost = await Assert.ThrowsAsync<TeamCallException>(() => client.CallAsync(TeamProtocol.Send, new JsonObject { ["message"] = "hi" }).WaitAsync(Bridges.Plumbing));
        Assert.Equal(TeamRefusal.OutcomeUnknown, lost.Reason);
        Assert.Contains("sic ls", lost.Message);
        Assert.True(client.Broken);
        Assert.Equal([TeamProtocol.Send], await serving.WaitAsync(Bridges.Plumbing));
    }

    [Fact]
    public async Task AHelloWhoseConnectionEnds_IsSicTermNotThere()
    {
        var (near, far) = Bridges.Duplex();
        far.EndWrites();
        Assert.Equal(TeamRefusal.Unavailable, (await Assert.ThrowsAsync<TeamCallException>(() => TeamClient.StartAsync(near, "local:p", "token").WaitAsync(Bridges.Plumbing))).Reason);
    }

    // ---- sic on a Linux host ----

    [Fact]
    public async Task ABridgeThatTakesHelloAndNeverAnswers_IsGivenUpInTime()
    {
        var (near, far) = Bridges.Duplex();
        var refused = await Assert.ThrowsAsync<TeamCallException>(() => TeamClient.ConnectUnixAsync(_ => Task.FromResult<Stream>(near), "p", "token", TimeSpan.FromMilliseconds(100), CancellationToken.None, TeamProtocol.CliClient).WaitAsync(Bridges.Plumbing));
        Assert.Equal((TeamRefusal.Unavailable, true), (refused.Reason, refused.Message.Contains("in time", StringComparison.Ordinal)));
        // It was reached and told, and the connection is closed behind the one who gave up.
        Assert.StartsWith("team\n{", Encoding.UTF8.GetString(await Bridges.ReadToEndAsync(far)));

        // The caller's own cancellation is still that, not SicTerm missing.
        (near, _) = Bridges.Duplex();
        using var stop = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TeamClient.ConnectUnixAsync(_ => Task.FromResult<Stream>(near), "p", "token", Bridges.Plumbing, stop.Token, TeamProtocol.CliClient).WaitAsync(Bridges.Plumbing));
    }

    [Fact]
    public async Task AUnixSocket_IsNotTakenForAPipeOnWindows()
    {
        Assert.Equal(Bridges.Socket, TeamPipe.UnixSocket("unix:" + Bridges.Socket));
        Assert.Equal(Bridges.Socket, TeamPipe.UnixSocket(Bridges.Socket));
        Assert.Null(TeamPipe.UnixSocket("sicterm-0123456789"));
        var refused = await Assert.ThrowsAsync<TeamCallException>(() => TeamClient.ConnectAsync("unix:" + Bridges.Socket, "p", "token", TimeSpan.FromSeconds(1)));
        Assert.Equal(TeamRefusal.Unavailable, refused.Reason);
    }

    [Theory]
    [InlineData("abc", true, "local:abc")]
    [InlineData("abc", false, "abc")]
    [InlineData("wsl:Ubuntu:abc", false, "wsl:Ubuntu:abc")]
    [InlineData("wsl:Ubuntu:abc", true, "wsl:Ubuntu:abc")]
    [InlineData("wsl:Ub%zz:abc", false, "wsl:Ub%zz:abc")] // cannot be read: sent as it is, not under this PC's name
    [InlineData("local:wsl:Ubuntu:abc", false, "local:wsl:Ubuntu:abc")]
    public void APanesName_NeverGetsASecondHost(string pane, bool onWindows, string named)
    {
        var context = new SicContext(Path.GetTempPath(), null, pane, "token", TextReader.Null, TextWriter.Null, TextWriter.Null) { OnWindows = onWindows };
        Assert.Equal(named, context.PaneName);
    }

    [Theory]
    [InlineData("search", "anything")]
    [InlineData("show", "claude:abc")]
    [InlineData("limits", null)]
    public async Task OnLinux_ToolsThatReadSicTermsFiles_SayTheyAreNotThere(string command, string? argument)
    {
        // A folder that is not there: a catalog opened in it would say so differently, or make it.
        var data = Path.Combine(Path.GetTempPath(), "sic-none-" + Guid.NewGuid().ToString("N"));
        var error = new StringWriter();
        var context = new SicContext(data, null, "wsl:Ubuntu:p", "token", TextReader.Null, error, error) { OnWindows = false };
        Assert.NotEqual(0, await SicCommands.RunAsync(argument is null ? [command] : [command, argument], context, "test"));
        Assert.Contains("not available on this host", error.ToString());
        Assert.False(Directory.Exists(data));
    }

    [Theory]
    [InlineData("doctor")]
    [InlineData("doctor", "--json")]
    public async Task Doctor_ReportsWhatItChecked(params string[] arguments)
    {
        var output = new StringWriter();
        Assert.Equal(0, await BridgeDoctor.RunAsync(arguments[1..], output, TextWriter.Null, "0.9.80"));
        if (arguments.Length == 1) { Assert.Contains("0.9.80", output.ToString()); return; }
        var report = JsonNode.Parse(output.ToString())!;
        Assert.True(report["ok"]!.GetValue<bool>());
        Assert.Equal((BridgeProtocol.Version, TeamProtocol.Version, "win-x64"), (report["bridgeProtocol"]!.GetValue<int>(), report["teamProtocol"]!.GetValue<int>(), report["platform"]!.GetValue<string>()));
        Assert.Equal(2, await BridgeDoctor.RunAsync(["--yaml"], output, TextWriter.Null, "0.9.80"));
    }

    [Fact]
    public async Task TheLinuxCommands_RefuseToRunOnWindows()
    {
        Assert.Equal(2, await LinuxBridge.RunAsync("0.9.80"));
        Assert.Equal(2, await LinuxRun.RunAsync([.. LaunchVariables.Arguments(Bridges.Instance, TeamIds.NewToken()).Skip(1)]));
    }
}
