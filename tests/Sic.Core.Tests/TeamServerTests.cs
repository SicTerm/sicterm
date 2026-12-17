using System.IO.Pipes;
using System.Text.Json.Nodes;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamServerTests
{
    /// <summary>A host that knows one pane and token, and answers ls with the caller and send with a refusal.</summary>
    private sealed class Host : ITeamHost
    {
        public string ServerName => "SicTerm test";
        public List<(string Method, JsonObject Parameters)> Calls { get; } = [];

        public Task<TeamCaller?> AuthenticateAsync(string pane, string token) =>
            Task.FromResult(pane == "lead" && token == "secret" ? new TeamCaller("lead", "claude", false, true, true) : null);

        public Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            Calls.Add((method, parameters));
            return method switch
            {
                TeamProtocol.List => Task.FromResult<JsonNode?>(new JsonObject { ["pane"] = caller.PaneId }),
                TeamProtocol.Send => throw new TeamRefusal(TeamRefusal.TakenOver, "The user has control."),
                _ => throw new TeamRefusal(TeamRefusal.BadRequest, "No method " + method + ".")
            };
        }
    }

    private static async Task<(NamedPipeServerStream Server, Task Serving, string Name)> ServeAsync(Host host)
    {
        var name = "sicterm-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var serving = Task.Run(async () => { await server.WaitForConnectionAsync(); await TeamServer.ServeAsync(server, host, CancellationToken.None); });
        await Task.Yield();
        return (server, serving, name);
    }

    [Fact]
    public async Task Hello_ThenCalls_OverARealPipe()
    {
        var host = new Host();
        var (server, serving, name) = await ServeAsync(host);
        await using (server)
        {
            await using var client = await TeamClient.ConnectAsync(name, "local:lead", "secret", TimeSpan.FromSeconds(5));
            Assert.Equal(TeamProtocol.Version, client.Hello["protocol"]!.GetValue<int>());
            Assert.Equal("local", client.Hello["host"]!.GetValue<string>());
            Assert.Equal("local:lead", client.Hello["pane"]!.GetValue<string>());
            Assert.Contains("spawn", client.Hello["capabilities"]!.AsArray().Select(item => item!.GetValue<string>()));
            var listed = await client.CallAsync(TeamProtocol.List, null);
            Assert.Equal("lead", listed!["pane"]!.GetValue<string>());
            var refused = await Assert.ThrowsAsync<TeamCallException>(() => client.CallAsync(TeamProtocol.Send, new JsonObject { ["pane"] = "x", ["message"] = "hi" }));
            Assert.Equal(TeamRefusal.TakenOver, refused.Reason);
            Assert.Equal("hi", host.Calls.Single(call => call.Method == TeamProtocol.Send).Parameters["message"]!.GetValue<string>());
        }
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Hello_WithAWrongTokenIsRefused_AndTheConnectionCloses()
    {
        var (server, serving, name) = await ServeAsync(new Host());
        await using (server)
        {
            var refused = await Assert.ThrowsAsync<TeamCallException>(() => TeamClient.ConnectAsync(name, "local:lead", "guess", TimeSpan.FromSeconds(5)));
            Assert.Equal(TeamRefusal.Unauthorized, refused.Reason);
        }
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ACallBeforeHello_IsRefused()
    {
        var host = new Host();
        using var pair = new LoopbackPair();
        var serving = TeamServer.ServeAsync(pair.Server, host, CancellationToken.None);
        await TeamProtocol.WriteLineAsync(pair.Client, TeamProtocol.Request(1, TeamProtocol.List, null), CancellationToken.None);
        var answer = TeamProtocol.Parse((await TeamProtocol.ReadLineAsync(pair.Client, CancellationToken.None))!)!;
        Assert.Equal(TeamRefusal.Unauthorized, answer["error"]!["data"]!["reason"]!.GetValue<string>());
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task Hello_OfAnotherProtocolVersionIsRefused()
    {
        using var pair = new LoopbackPair();
        var serving = TeamServer.ServeAsync(pair.Server, new Host(), CancellationToken.None);
        await TeamProtocol.WriteLineAsync(pair.Client, TeamProtocol.Request(0, TeamProtocol.Hello, new JsonObject { ["protocol"] = 99, ["pane"] = "lead", ["token"] = "secret" }), CancellationToken.None);
        var answer = TeamProtocol.Parse((await TeamProtocol.ReadLineAsync(pair.Client, CancellationToken.None))!)!;
        Assert.Equal(TeamRefusal.ProtocolMismatch, answer["error"]!["data"]!["reason"]!.GetValue<string>());
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Connect_WithNoServer_SaysSicTermIsNotThere()
    {
        var refused = await Assert.ThrowsAsync<TeamCallException>(() => TeamClient.ConnectAsync("sicterm-none-" + Guid.NewGuid().ToString("N"), "local:lead", "secret", TimeSpan.FromMilliseconds(200)));
        Assert.Equal(TeamRefusal.Unavailable, refused.Reason);
    }

    [Fact]
    public void PipeName_DependsOnTheDataFolderAndTheUser()
    {
        var name = TeamPipe.Name(@"C:\Users\a\AppData\Local\SuperIntelligentChat", "S-1-5-21-1");
        Assert.StartsWith("sicterm-", name);
        Assert.Equal(name, TeamPipe.Name(@"c:\users\A\AppData\Local\SuperIntelligentChat\", "S-1-5-21-1"));
        Assert.NotEqual(name, TeamPipe.Name(@"C:\scratch\review", "S-1-5-21-1"));
        Assert.NotEqual(name, TeamPipe.Name(@"C:\Users\a\AppData\Local\SuperIntelligentChat", "S-1-5-21-2"));
    }

    [Fact]
    public void Ids_PanesCarryTheirHost_AndTurnsParse()
    {
        Assert.Equal("local:3fa8", TeamIds.Pane("3fa8"));
        Assert.True(TeamIds.TryParsePane("local:3fa8", out var host, out var pane));
        Assert.Equal(("local", "3fa8"), (host, pane));
        Assert.True(TeamIds.TryParsePane("3fa8", out host, out _));
        Assert.Equal("local", host);
        Assert.False(TeamIds.TryParsePane("local:../x", out _, out _));
        Assert.False(TeamIds.TryParsePane("", out _, out _));
        Assert.True(TeamIds.TryParseTurn("turn_12", out var number));
        Assert.Equal(12, number);
        Assert.False(TeamIds.TryParseTurn("turn_0", out _));
        Assert.False(TeamIds.TryParseTurn("turn_-1", out _));
        Assert.Equal(6, TeamIds.NewNonce().Length);
        Assert.Equal(32, TeamIds.NewToken().Length);
    }

    private static TeamMcpServer Mcp(Func<string, JsonObject, Task<JsonNode?>> call) => new((name, args, _) => call(name, args), "test");

    [Fact]
    public async Task Mcp_InitializeGivesTheRulesAsInstructions_AndListsTheTools()
    {
        var server = Mcp((_, _) => Task.FromResult<JsonNode?>(null));
        var initialized = TeamProtocol.Parse((await server.HandleAsync(JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}")!.AsObject(), CancellationToken.None))!)!;
        Assert.Equal("2025-06-18", initialized["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal(TeamSkill.Text, initialized["result"]!["instructions"]!.GetValue<string>());
        var listed = TeamProtocol.Parse((await server.HandleAsync(JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}")!.AsObject(), CancellationToken.None))!)!;
        var names = listed["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["ls", "spawn", "wait", "send", "read", "close", "search", "show", "limits"], names);
        Assert.Null(await server.HandleAsync(JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}")!.AsObject(), CancellationToken.None));
    }

    [Fact]
    public async Task Mcp_ToolCallsGoThrough_AndRefusalsComeBackAsToolErrors()
    {
        var server = Mcp((name, args) => name == "spawn"
            ? throw new TeamCallException(TeamRefusal.ProfileManualOnly, "Codex · Auto-edit is Manual only in Settings → Agents.")
            : Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = args["pane"]?.DeepClone() }));
        var ok = TeamProtocol.Parse((await server.HandleAsync(JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"wait\",\"arguments\":{\"pane\":\"local:p2\"}}}")!.AsObject(), CancellationToken.None))!)!;
        Assert.False(ok["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("local:p2", ok["result"]!["content"]![0]!["text"]!.GetValue<string>());
        var refused = TeamProtocol.Parse((await server.HandleAsync(JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"spawn\",\"arguments\":{}}}")!.AsObject(), CancellationToken.None))!)!;
        Assert.True(refused["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("profile_manual_only", refused["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Mcp_RunsOverStreams_AndAWaitDoesNotHoldUpAnotherCall()
    {
        var release = new TaskCompletionSource();
        var server = Mcp(async (name, _) => { if (name == "wait") await release.Task; return new JsonObject { ["tool"] = name }; });
        var input = new StringReader(string.Join("\n",
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"wait\",\"arguments\":{}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"ls\",\"arguments\":{}}}") + "\n");
        var output = new StringWriter();
        var running = server.RunAsync(input, output, CancellationToken.None);
        for (var i = 0; i < 100 && !output.ToString().Contains("\"id\":2"); i++) await Task.Delay(20);
        Assert.Contains("\"id\":2", output.ToString());
        Assert.DoesNotContain("\"id\":1", output.ToString());
        release.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("\"id\":1", output.ToString());
    }

    private static SicContext Context(string data, StringWriter output, StringWriter error, string? pipe = null) =>
        new(data, pipe, pipe is null ? null : "lead", pipe is null ? null : "secret", new StringReader(""), output, error);

    [Fact]
    public async Task Command_SearchShowAndLimitsWorkWithSicTermClosed()
    {
        var data = Path.Combine(Path.GetTempPath(), "sic-cli-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(data, "limits"));
        try
        {
            var catalog = new ConversationCatalog(Path.Combine(data, "catalog.db"));
            catalog.Upsert(new Conversation("claude", "11111111-1111-4111-8111-111111111111", "Agent teams plan", @"C:\Repos\sicterm",
                DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, @"C:\x.jsonl", @"C:\claude", "We went through the agent teams plan in depth."));
            Sic.Core.Limits.ClaudeStatusLine.Write(data, new Sic.Core.Limits.LimitReading(new Sic.Core.Limits.LimitWindow(40, DateTimeOffset.UtcNow.AddHours(2), TimeSpan.FromHours(5)), null, DateTimeOffset.UtcNow));
            var output = new StringWriter();
            Assert.Equal(0, await SicCommands.RunAsync(["search", "teams", "plan", "--json"], Context(data, output, new StringWriter()), "test"));
            Assert.Contains("claude:11111111-1111-4111-8111-111111111111", output.ToString());
            output = new StringWriter();
            Assert.Equal(0, await SicCommands.RunAsync(["show", "claude:11111111-1111-4111-8111-111111111111", "--tail", "200"], Context(data, output, new StringWriter()), "test"));
            Assert.Contains("in depth", output.ToString());
            output = new StringWriter();
            Assert.Equal(0, await SicCommands.RunAsync(["limits"], Context(data, output, new StringWriter()), "test"));
            Assert.Contains("claude: 5 h 40% used", output.ToString());
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        finally { try { Directory.Delete(data, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Command_TeamVerbsOutsideAPane_AreRefusedPlainly_AndUsageIsShown()
    {
        var output = new StringWriter();
        Assert.Equal(1, await SicCommands.RunAsync(["ls"], Context(Path.GetTempPath(), output, new StringWriter()), "test"));
        Assert.Contains("unavailable", output.ToString());
        var error = new StringWriter();
        Assert.Equal(2, await SicCommands.RunAsync(["spawn", "--role", "x"], Context(Path.GetTempPath(), new StringWriter(), error, pipe: "nowhere"), "test"));
        Assert.Contains("--profile", error.ToString());
        Assert.Equal(2, await SicCommands.RunAsync([], Context(Path.GetTempPath(), new StringWriter(), new StringWriter()), "test"));
        output = new StringWriter();
        Assert.Equal(0, await SicCommands.RunAsync(["--skill"], Context(Path.GetTempPath(), output, new StringWriter()), "test"));
        Assert.Contains("still_working", output.ToString());
    }

    [Fact]
    public async Task Mcp_FromThePlugin_OffersNothingOutsideAnEquippedPane()
    {
        static async Task<(JsonNode Init, JsonNode List)> Serve(SicContext context)
        {
            var input = new StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}\n{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n");
            var output = new StringWriter();
            Assert.Equal(0, await SicCommands.RunAsync(["mcp", "--plugin"], context with { Input = input, Output = output }, "test"));
            // Requests are answered side by side, so the answers are matched by id rather than by order.
            var answers = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => TeamProtocol.Parse(line)!).ToList();
            return (answers.Single(answer => answer["id"]!.GetValue<int>() == 1), answers.Single(answer => answer["id"]!.GetValue<int>() == 2));
        }
        var outside = await Serve(Context(Path.GetTempPath(), new StringWriter(), new StringWriter()));
        Assert.Null(outside.Init["result"]!["instructions"]);
        Assert.Empty(outside.List["result"]!["tools"]!.AsArray());
        var equipped = await Serve(new SicContext(Path.GetTempPath(), "sicterm-none", "lead", "token", new StringReader(""), new StringWriter(), new StringWriter()));
        Assert.Equal(TeamSkill.Text, equipped.Init["result"]!["instructions"]!.GetValue<string>());
        Assert.Equal(9, equipped.List["result"]!["tools"]!.AsArray().Count);
    }

    [Fact]
    public async Task Command_TheStopHookNeverFailsTheAgent()
    {
        var context = new SicContext(Path.GetTempPath(), "sicterm-none-" + Guid.NewGuid().ToString("N"), "child", "token", new StringReader("{\"last_assistant_message\":\"hi\"}"), new StringWriter(), new StringWriter());
        Assert.Equal(0, await SicCommands.RunAsync(["hook", "stop"], context, "test"));
        Assert.Equal(0, await SicCommands.RunAsync(["hook", "stop"], context with { Input = new StringReader("not json") }, "test"));
    }

    /// <summary>Two connected streams in memory, for the server's own rules without a pipe.</summary>
    private sealed class LoopbackPair : IDisposable
    {
        private readonly AnonymousPipeServerStream _toServer = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _serverIn;
        private readonly AnonymousPipeServerStream _toClient = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _clientIn;

        public LoopbackPair()
        {
            _serverIn = new AnonymousPipeClientStream(PipeDirection.In, _toServer.ClientSafePipeHandle);
            _clientIn = new AnonymousPipeClientStream(PipeDirection.In, _toClient.ClientSafePipeHandle);
            Server = new Duplex(_serverIn, _toClient);
            Client = new Duplex(_clientIn, _toServer);
        }

        public Stream Server { get; }
        public Stream Client { get; }

        public void Dispose() { _toServer.Dispose(); _serverIn.Dispose(); _toClient.Dispose(); _clientIn.Dispose(); }
    }

    private sealed class Duplex(Stream input, Stream output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => output.Flush();
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => input.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => output.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
