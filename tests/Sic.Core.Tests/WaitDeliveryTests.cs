using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A sub-agent's result counts as given only once <c>sic</c> has written it out, and a wait on several gives the first that is ready.</summary>
[Collection(RealTimeLimits.Name)]
public sealed class WaitDeliveryTests
{
    private static readonly TimeSpan Plumbing = TimeSpan.FromSeconds(30);
    private DateTimeOffset _now = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    private ChildTurns Child() => new(TurnSignal.StopHook, () => _now);

    /// <summary>Ends <paramref name="child"/>'s open turn with <paramref name="reply"/>, a second after whatever came before.</summary>
    private string Finish(ChildTurns child, string reply)
    {
        _now += TimeSpan.FromSeconds(1);
        child.StopHookFired(_now);
        var turn = child.Current!.Id;
        Assert.True(child.TryConfirm(turn, reply, "claude-fable-5-2"));
        return turn;
    }

    private static string[] Pending(ChildTurns child) => [.. child.PendingTurns.Select(pending => pending.Turn.Id)];

    /// <summary>
    /// SicTerm's end over a real pipe, with real turns behind it. What counts as given, and what a wait on several gives, is decided by what the app uses
    /// (<see cref="WaitReceipts"/>, <see cref="AnyWait"/>). <paramref name="knowsReceipts"/> off is a SicTerm from before there were any.
    /// </summary>
    private sealed class Host(Dictionary<string, ChildTurns> children, bool knowsReceipts = true) : ITeamHost, IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _serving = [];
        public string Pipe { get; } = "sicterm-test-" + Guid.NewGuid().ToString("N");
        public ConcurrentQueue<string> Calls { get; } = new();
        public WakeWaits Waits { get; } = new();
        private WaitReceipts? _receipts;
        private WaitReceipts Receipts => LazyInitializer.EnsureInitialized(ref _receipts, () => new(Waits));
        /// <summary>SicTerm goes as the acknowledgement comes: nothing answers it, and it counts nothing.</summary>
        public bool GoneBeforeAck { get; init; }
        public string ServerName => "SicTerm test";
        /// <summary>What the lead has of the rules, for <c>ls</c>, with a reading of its context window.</summary>
        public RulesDelivery Rules { get; } = new();
        /// <summary>The limit of the one profile ls lists; null while it is not reached.</summary>
        public string? Quota { get; set; }
        private JsonObject Listing() => new() { ["direct"] = true, ["profiles"] = new JsonArray(new JsonObject { ["id"] = "codex-ask", ["quota"] = Quota }), ["models"] = new JsonObject { ["codex"] = new JsonArray(new JsonObject { ["id"] = "gpt" }) } };
        /// <summary>What ls answers one that sends the receipt back.</summary>
        public JsonObject Tell(bool all = false) => Rules.Tell(Listing(), "Lead.", "The rules.", "s1", DateTimeOffset.UtcNow, all);

        public Host Start()
        {
            // As many ends as a test opens connections; each serves one after another.
            for (var i = 0; i < 4; i++)
                _serving.Add(Task.Run(async () =>
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        await using var server = new NamedPipeServerStream(Pipe, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        try { await server.WaitForConnectionAsync(_stop.Token); await TeamServer.ServeAsync(server, this, _stop.Token); }
                        catch (Exception exception) when (exception is OperationCanceledException or IOException) { }
                    }
                }));
            return this;
        }

        public Task<TeamCaller?> AuthenticateAsync(string pane, string token) =>
            Task.FromResult(pane == "lead" && token == "secret" ? new TeamCaller("lead", "claude", false, true) : null);

        public async Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            Calls.Enqueue(method);
            if (method == TeamProtocol.WaitAck)
            {
                if (GoneBeforeAck) { _stop.Cancel(); await Task.Delay(Timeout.Infinite, cancellationToken); }
                return new JsonObject { ["collected"] = (string?)parameters["rules"] is { } id ? Rules.Accept(id) : Receipts.Accept(caller.PaneId, parameters) is not null };
            }
            if (method == TeamProtocol.List)
            {
                return WaitReceipt.Asked(parameters) ? Tell(RulesDelivery.AsksForAll(parameters)) : RulesDelivery.PutIn(Listing(), "Lead.", "The rules.", leftOut: false);
            }
            Assert.Equal(TeamProtocol.Wait, method);
            var receipt = knowsReceipts && WaitReceipt.Asked(parameters);
            var time = TimeSpan.FromSeconds(parameters["timeout_sec"] is JsonValue value && value.TryGetValue<int>(out var asked) ? asked : 30);
            string Id(string named) => named[(named.LastIndexOf(':') + 1)..];
            if (WaitAny.Asked(parameters, out var panes))
            {
                var waited = children.Where(child => panes.Count == 0 || panes.Any(pane => Id(pane) == child.Key)).ToList();
                using var any = new AnyWait(Waits, caller.PaneId);
                foreach (var child in waited) any.Add(child.Key, 7, child.Value);
                if (await any.NextAsync(time, cancellationToken) is not { } ready)
                    return TeamProtocol.NoneReadyJson([.. waited.SelectMany(child => child.Value.PendingTurns.Select(pending => (child.Key, pending.Turn.Id, pending.Status)))]);
                var first = TeamProtocol.WaitJson(ready.Child.Answer(ready.Turn, collect: !receipt), ready.Child.Control);
                first["pane"] = "local:" + ready.Id;
                return receipt ? Receipts.Give(first, caller.PaneId, ready.Id, 7, ready.Child) : first;
            }
            var one = Id(parameters["pane"]!.GetValue<string>());
            var answer = TeamProtocol.WaitJson(await children[one].WaitAsync(parameters["turn"]!.GetValue<string>(), time, cancellationToken, collect: !receipt), children[one].Control);
            return receipt ? Receipts.Give(answer, caller.PaneId, one, 7, children[one]) : answer;
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await Task.WhenAll(_serving).WaitAsync(Plumbing);
            _stop.Dispose();
        }
    }

    private sealed class LineFeed : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
        public void Send(string line) => _lines.Writer.TryWrite(line);
        public void Complete() => _lines.Writer.TryComplete();
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.WaitToReadAsync(cancellationToken) && _lines.Reader.TryRead(out var line) ? line : null;
    }

    /// <summary>Standard output that can stand still or be gone as a line is written.</summary>
    private sealed class Sink(Func<string, Task>? writing = null) : TextWriter
    {
        private readonly ConcurrentQueue<string> _lines = new();
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public string Text => string.Join("\n", _lines);
        public override async Task WriteLineAsync(string? value)
        {
            if (writing is not null) await writing(value ?? "");
            _lines.Enqueue(value ?? "");
        }
        public override Task FlushAsync() => Task.CompletedTask;
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (var until = DateTime.UtcNow + Plumbing; !condition();)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException(what + " did not happen.");
            await Task.Delay(10);
        }
    }

    private static SicContext Context(string pipe, TextReader input, TextWriter output) => new(Path.GetTempPath(), pipe, "lead", "secret", input, output, new StringWriter());

    private static string ToolCall(int id, string arguments, string tool = "wait") =>
        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + arguments + "}}";

    /// <summary>The JSON an MCP tool call was answered with, as its agent reads it.</summary>
    private static JsonObject Told(Sink output, int id) => JsonNode.Parse(output.Text.Split('\n').Select(line => JsonNode.Parse(line)!.AsObject())
        .Single(line => line["id"]?.GetValue<int>() == id)["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    // ---- a result counts as given once it was written out ----

    [Fact]
    public void Collect_CountsAnEndedTurnOnce_AndNoOther()
    {
        var child = Child();
        var turn = child.Begin(new TurnExpectation("k3m9ab"));
        Assert.False(child.Collect(turn));
        Finish(child, "First.");
        Assert.Equal(WaitAnswer.Done, child.Answer(turn, collect: false).Status);
        Assert.True(child.AwaitsCollection(turn) && child.Uncollected.Any(item => item.Id == turn));
        Assert.Equal([turn], Pending(child));
        var version = child.WakeVersion;
        Assert.True(child.Collect(turn));
        Assert.False(child.Collect(turn));
        Assert.Equal(version + 1, child.WakeVersion);
        Assert.Empty(child.PendingTurns);
        Assert.False(child.Collect("turn_9"));
        // One the user cut off is theirs until the hand-back.
        var second = child.Begin(new TurnExpectation("p7q2cd"));
        child.TakeOver();
        Assert.False(child.Collect(second));
        Assert.Equal([second], Pending(child));
    }

    [Fact]
    public void Receipt_GoesWithEveryAnswerThatEndsATurn_AndWithNoOther()
    {
        var receipts = new WaitReceipts(new WakeWaits());
        JsonObject Give(ChildTurns child, WaitAnswer answer) => receipts.Give(TeamProtocol.WaitJson(answer, child.Control), "lead", "p1", 7, child);
        var (error, quota, ended, open) = (Child(), Child(), Child(), Child());
        foreach (var child in new[] { error, quota, ended, open }) child.Begin(new TurnExpectation("k3m9ab"));
        Assert.True(error.ErrorFired("server_error", _now));
        Assert.True(quota.QuotaHit(new QuotaStop(QuotaSource.Hook, null, null), "turn_1"));
        Assert.Equal(TurnEndResult.Ended, ended.End("turn_1", byUser: false));
        foreach (var (child, status) in new[] { (error, WaitAnswer.Error), (quota, WaitAnswer.Quota), (ended, WaitAnswer.Interrupted) })
        {
            var answer = Give(child, child.Answer("turn_1", collect: false));
            Assert.Equal(status, (string?)answer["status"]);
            // The agent sees the answer it always did, a quota stop's closed fields among them.
            var receipt = WaitReceipt.Take(answer);
            Assert.True(JsonNode.DeepEquals(TeamProtocol.WaitJson(child.Answer("turn_1", collect: false), child.Control), answer));
            var given = receipts.Accept("lead", receipt!);
            Assert.Equal(("lead", "p1", child, "turn_1"), (given!.Lead, given.Pane, given.Turns, given.Turn));
            Assert.False(child.AwaitsCollection("turn_1"));
            // Asked again, it answers the same, with nothing left to count.
            Assert.Null(WaitReceipt.Take(Give(child, child.Answer("turn_1", collect: false))));
        }
        // Told as working, blocked or taken over, and ended a moment after: the lead has not heard that end.
        var working = open.Answer("turn_1", collect: false);
        open.Reported(ProgramState.Blocked, "permission");
        var blocked = open.Answer("turn_1", collect: false);
        open.Reported(ProgramState.Working);
        Finish(open, "Late.");
        foreach (var told in new[] { working, blocked, new WaitAnswer(WaitAnswer.TakenOver, "turn_1") }) Assert.Null(WaitReceipt.Take(Give(open, told)));
        Assert.True(open.AwaitsCollection("turn_1"));
    }

    [Fact]
    public void Receipt_CountsOnlyAsItWasGiven_ToThatLead_Once()
    {
        var receipts = new WaitReceipts(new WakeWaits());
        var (child, again) = (Child(), Child());
        JsonObject Receipt(ChildTurns of, long launch) => WaitReceipt.Take(receipts.Give(TeamProtocol.WaitJson(of.Answer("turn_1", collect: false), of.Control), "lead", "p1", launch, of))!;
        child.Begin(); again.Begin();
        Finish(child, "One."); Finish(again, "After a new start.");
        var (first, second) = (Receipt(child, 7), Receipt(child, 7));
        // Nothing of the turn is in it, and no two are alike.
        Assert.Equal(["id"], first.Select(field => field.Key));
        Assert.Matches("^[0-9a-f]{32}$", (string?)first["id"]);
        Assert.NotEqual((string?)first["id"], (string?)second["id"]);
        foreach (var made in new[] { "{}", "{\"pane\":\"p1\",\"turn\":\"turn_1\",\"launch\":7}", "{\"id\":1}", "{\"id\":null}", "{\"id\":\"00000000000000000000000000000000\"}" })
            Assert.Null(receipts.Accept("lead", JsonNode.Parse(made)!.AsObject()));
        Assert.Null(receipts.Accept("another", first));
        Assert.Equal(["turn_1"], Pending(child));
        Assert.NotNull(receipts.Accept("lead", first));
        Assert.Null(receipts.Accept("lead", first));
        // The other answer of the same turn has nothing left to count, and a later launch in the pane counts its own.
        Assert.Null(receipts.Accept("lead", second));
        Assert.Empty(child.PendingTurns);
        Assert.Equal(["turn_1"], Pending(again));
        Assert.Same(again, receipts.Accept("lead", Receipt(again, 8))!.Turns);
    }

    [Fact]
    public async Task Receipt_HoldsTheResultFromAWake_UntilItIsBack_OrTheTimeIsUp()
    {
        var waits = new WakeWaits();
        var (back, lost) = (Child(), Child());
        back.Begin(); lost.Begin();
        Finish(back, "One."); Finish(lost, "Two.");
        var (backKey, lostKey) = (new WakeKey("p1", 7, "turn_1"), new WakeKey("p2", 7, "turn_1"));
        var kept = new WaitReceipts(waits);
        var receipt = WaitReceipt.Take(kept.Give(TeamProtocol.WaitJson(back.Answer("turn_1", collect: false), back.Control), "lead", "p1", 7, back))!;
        Assert.True(waits.Contains(backKey));
        Assert.NotNull(kept.Accept("lead", receipt));
        Assert.False(waits.Contains(backKey) || back.Uncollected.Any(item => item.Id == "turn_1"));
        var released = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var brief = new WaitReceipts(waits, lead => released.TrySetResult(lead + (waits.Contains(lostKey) ? " held" : "")), TimeSpan.FromMilliseconds(200));
        receipt = WaitReceipt.Take(brief.Give(TeamProtocol.WaitJson(lost.Answer("turn_1", collect: false), lost.Control), "lead", "p2", 7, lost))!;
        Assert.True(waits.Contains(lostKey));
        Assert.Equal("lead", await released.Task.WaitAsync(Plumbing));
        Assert.Contains(lost.Uncollected, item => item.Id == "turn_1");
        // One that was only slow counts still.
        Assert.NotNull(brief.Accept("lead", receipt));
        Assert.InRange(WaitReceipts.Hold, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Mcp_AResultCountsAsGivenAfterItWasWritten_AndItsReceiptIsNotShown()
    {
        var child = Child();
        var turn = child.Begin();
        Finish(child, "Verdict: build it.");
        string[]? asWritten = null;
        var output = new Sink(line => { if (line.Contains("Verdict", StringComparison.Ordinal)) asWritten = Pending(child); return Task.CompletedTask; });
        await using var host = new Host(new() { ["p1"] = child }).Start();
        var input = new LineFeed();
        var serving = SicCommands.RunAsync(["mcp"], Context(host.Pipe, input, output), "test");
        input.Send(ToolCall(1, "{\"pane\":\"local:p1\",\"turn\":\"" + turn + "\"}"));
        await Eventually(() => child.PendingTurns.Count == 0, "The result's collection");
        Assert.Equal([turn], asWritten!);
        Assert.Equal("Verdict: build it.", (string?)Told(output, 1)["reply"]);
        Assert.False(Told(output, 1).ContainsKey(WaitReceipt.Field));
        input.Complete();
        Assert.Equal(0, await serving.WaitAsync(Plumbing));
        Assert.Equal([TeamProtocol.Wait, TeamProtocol.WaitAck], host.Calls);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("broken")]
    [InlineData("ended")]
    public async Task Mcp_AResultThatMayNotHaveBeenRead_StaysPending(string how)
    {
        var child = Child();
        var turn = child.Begin();
        Finish(child, "Verdict: build it.");
        var next = Child();
        var later = next.Begin();
        Finish(next, "Later.");
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new Sink(async line =>
        {
            if (!line.Contains("Verdict", StringComparison.Ordinal)) return;
            writing.TrySetResult();
            await go.Task;
            if (how == "broken") throw new IOException("The pipe has been ended.");
        });
        await using var host = new Host(new() { ["p1"] = child, ["p2"] = next }).Start();
        var input = new LineFeed();
        var serving = SicCommands.RunAsync(["mcp"], Context(host.Pipe, input, output), "test");
        input.Send(ToolCall(1, "{\"pane\":\"local:p1\",\"turn\":\"" + turn + "\"}"));
        await writing.Task.WaitAsync(Plumbing);
        if (how == "cancelled")
        {
            input.Send("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":1}}");
        }
        if (how == "ended") input.Complete();
        // Time for what was sent to be read.
        await Task.Delay(300);
        go.SetResult();
        if (how == "cancelled")
        {
            // The client goes on: a later result is counted, and the one it gave up on is not.
            input.Send(ToolCall(2, "{\"pane\":\"local:p2\",\"turn\":\"" + later + "\"}"));
            await Eventually(() => next.PendingTurns.Count == 0, "The later result's collection");
            Assert.Contains("Verdict: build it.", output.Text);
        }
        input.Complete();
        var failure = await Record.ExceptionAsync(() => serving.WaitAsync(Plumbing));
        Assert.Equal(how == "broken", failure is IOException);
        Assert.Equal(how == "cancelled" ? [TeamProtocol.Wait, TeamProtocol.Wait, TeamProtocol.WaitAck] : [TeamProtocol.Wait], host.Calls);
        Assert.Equal([turn], Pending(child));
        Assert.Contains(child.Uncollected, item => item.Id == turn);
    }

    private static Sic.Core.Limits.ContextReading InUse(long tokens) => new("s1", null, 200_000, tokens, null, DateTimeOffset.UtcNow) { UsedAt = DateTimeOffset.UtcNow };

    [Fact]
    public async Task Mcp_LsLeavesTheRulesOut_OnceAnAnswerWithThemWasWritten_UnlessAskedForAll()
    {
        await using var host = new Host([]).Start();
        host.Rules.Read(InUse(60_000));
        var (input, output) = (new LineFeed(), new Sink());
        var serving = SicCommands.RunAsync(["mcp"], Context(host.Pipe, input, output), "test");
        async Task<JsonObject> Ls(int id, string arguments, int calls)
        {
            input.Send(ToolCall(id, arguments, TeamProtocol.List));
            await Eventually(() => host.Calls.Count == calls && output.Text.Contains("\"id\":" + id + ",", StringComparison.Ordinal), "The answer to " + id);
            return Told(output, id);
        }
        var first = await Ls(1, "{}", calls: 2);
        Assert.Equal(("Lead.", "The rules.", false), ((string?)first["posture"], (string?)first["rules"], first.ContainsKey(WaitReceipt.Field)));
        Assert.True(first.ContainsKey("profiles") && first.ContainsKey("models"));
        await Eventually(() => host.Rules.Due(RulesDelivery.VersionOf("The rules."), "s1") == RulesDue.None, "The receipt");
        // The response that calls again.
        host.Rules.Read(InUse(61_000));
        var second = await Ls(2, "{}", calls: 3);
        Assert.Equal((true, null, RulesDelivery.Unchanged), ((bool?)second["direct"], (string?)second["rules"], (string?)second["rules_state"]));
        Assert.Equal((false, RulesDelivery.Unchanged, false, RulesDelivery.Unchanged), (second.ContainsKey("profiles"), (string?)second["profiles_state"], second.ContainsKey("models"), (string?)second["models_state"]));
        // A limit reached is told at once, by the profiles alone, and that answer has a receipt of its own.
        host.Quota = "reached";
        host.Rules.Read(InUse(62_000));
        var third = await Ls(3, "{}", calls: 5);
        Assert.Equal(("reached", null, RulesDelivery.Unchanged, RulesDelivery.Unchanged, false),
            ((string?)third["profiles"]![0]!["quota"], (string?)third["rules"], (string?)third["rules_state"], (string?)third["models_state"], third.ContainsKey(WaitReceipt.Field)));
        var all = await Ls(4, "{\"full\":true}", calls: 7);
        Assert.True((string?)all["rules"] == "The rules." && all.ContainsKey("profiles") && all.ContainsKey("models"));
        input.Complete();
        Assert.Equal(0, await serving.WaitAsync(Plumbing));
        Assert.Equal([TeamProtocol.List, TeamProtocol.WaitAck, TeamProtocol.List, TeamProtocol.List, TeamProtocol.WaitAck, TeamProtocol.List, TeamProtocol.WaitAck], host.Calls);
        // In a shell they come each time, and count for nothing here.
        var shell = new Sink();
        Assert.Equal(0, await SicCommands.RunAsync(["ls"], Context(host.Pipe, new StringReader(""), shell), "test"));
        Assert.Contains("The rules.", shell.Text);
        Assert.Contains("\"profiles\"", shell.Text);
        Assert.Contains("\"models\"", shell.Text);
        Assert.DoesNotContain("receipt", shell.Text);
        Assert.Equal(8, host.Calls.Count);
    }

    /// <summary>
    /// The output of <c>sic mcp</c> as it is, over a pipe of Windows' own (<see cref="StandardOutput"/>): once nothing reads it, an answer that .NET's console
    /// would take for written is not acknowledged, though standard input is still open.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Mcp_WithNobodyAtTheOtherEndOfItsOutput_AcknowledgesNothing(bool reads)
    {
        var child = Child();
        var turn = child.Begin();
        Finish(child, "Verdict: build it.");
        await using var host = new Host(new() { ["p1"] = child }).Start();
        host.Rules.Read(InUse(60_000));
        var client = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        // An end of the server's own, which stays open as its client goes.
        Assert.True(DuplicateHandle(GetCurrentProcess(), client.ClientSafePipeHandle.DangerousGetHandle(), GetCurrentProcess(), out var end, 0, false, 2));
        client.DisposeLocalCopyOfClientHandle();
        using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(end, ownsHandle: true);
        var output = StandardOutput.Over(handle);
        var input = new LineFeed();
        var serving = SicCommands.RunAsync(["mcp"], Context(host.Pipe, input, output), "test");
        var lines = new StreamReader(client);
        // Before its client goes, it is answered.
        input.Send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}");
        Assert.Contains("\"id\":1", await lines.ReadLineAsync().WaitAsync(Plumbing));
        if (!reads) client.Dispose();
        input.Send(ToolCall(2, "{}", TeamProtocol.List));
        await Eventually(() => host.Calls.Contains(TeamProtocol.List), "The call of ls");
        input.Send(ToolCall(3, "{\"pane\":\"local:p1\",\"turn\":\"" + turn + "\"}"));
        await Eventually(() => host.Calls.Contains(TeamProtocol.Wait), "The wait");
        if (reads)
        {
            await Eventually(() => host.Calls.Count(call => call == TeamProtocol.WaitAck) == 2, "The receipts");
            Assert.Contains("The rules.", await lines.ReadLineAsync().WaitAsync(Plumbing) + await lines.ReadLineAsync().WaitAsync(Plumbing));
        }
        // Time for one that must not come.
        else await Task.Delay(500);
        Assert.Equal((reads ? 2 : 0, reads ? RulesDue.None : RulesDue.NotGiven, reads ? 0 : 1),
            (host.Calls.Count(call => call == TeamProtocol.WaitAck), host.Rules.Due(RulesDelivery.VersionOf("The rules."), "s1"), child.PendingTurns.Count));
        input.Complete();
        var failure = await Record.ExceptionAsync(() => serving.WaitAsync(Plumbing));
        if (reads) Assert.Null(failure);
        // ERROR_BROKEN_PIPE or ERROR_NO_DATA: the pipe's other end is gone, and not that the handle was no good.
        else Assert.Contains(Assert.IsType<IOException>(failure).HResult & 0xFFFF, new[] { 109, 232 });
        client.Dispose();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void StandardOutput_ThatIsNotThere_IsAnError(int handle) => Assert.Throws<IOException>(() => StandardOutput.Over((nint)handle));

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool DuplicateHandle(nint from, nint handle, nint to, out nint copy, uint access, bool inherit, uint options);

    [Fact]
    public async Task Mcp_RulesThatCouldNotBeWritten_AreNotLeftOutOfTheNextLs()
    {
        await using var host = new Host([]).Start();
        host.Rules.Read(InUse(60_000));
        var input = new LineFeed();
        var serving = SicCommands.RunAsync(["mcp"], Context(host.Pipe, input, new Sink(_ => throw new IOException("The pipe has been ended."))), "test");
        input.Send(ToolCall(1, "{}", TeamProtocol.List));
        await Eventually(() => !host.Calls.IsEmpty, "The call");
        input.Complete();
        await Assert.ThrowsAsync<IOException>(() => serving.WaitAsync(Plumbing));
        Assert.Equal([TeamProtocol.List], host.Calls);
        host.Rules.Read(InUse(61_000));
        var next = host.Tell();
        Assert.True((string?)next["rules"] == "The rules." && next.ContainsKey("profiles") && next.ContainsKey("models"));
        Assert.Equal(RulesDue.NotGiven, host.Rules.Due(RulesDelivery.VersionOf("The rules."), "s1"));
    }

    [Fact]
    public async Task Command_WaitCountsTheResultAsGivenOnceItIsWritten_AndNotWhenItCouldNotBe()
    {
        var child = Child();
        var turn = child.Begin();
        Finish(child, "Verdict: build it.");
        await using var host = new Host(new() { ["p1"] = child }).Start();
        await Assert.ThrowsAsync<IOException>(() => SicCommands.RunAsync(["wait", "p1", turn], Context(host.Pipe, new StringReader(""), new Sink(_ => throw new IOException("Gone."))), "test"));
        Assert.Equal([turn], Pending(child));
        var output = new Sink();
        Assert.Equal(0, await SicCommands.RunAsync(["wait", "p1", turn], Context(host.Pipe, new StringReader(""), output), "test"));
        Assert.Equal("Verdict: build it.", (string?)JsonNode.Parse(output.Text)!["reply"]);
        Assert.DoesNotContain("receipt", output.Text);
        // Its acknowledgement was answered before the command ended.
        Assert.Empty(child.PendingTurns);
    }

    [Fact]
    public async Task Command_SicTermGoneBeforeTheAcknowledgement_LeavesTheResultPending_AndTheAnswerStands()
    {
        var child = Child();
        var turn = child.Begin();
        Finish(child, "Verdict: build it.");
        await using var host = new Host(new() { ["p1"] = child }) { GoneBeforeAck = true }.Start();
        var output = new Sink();
        Assert.Equal(0, await SicCommands.RunAsync(["wait", "p1", turn], Context(host.Pipe, new StringReader(""), output), "test").WaitAsync(Plumbing));
        Assert.Contains("Verdict: build it.", output.Text);
        // One was sent, and nothing answered it.
        Assert.Equal([TeamProtocol.Wait, TeamProtocol.WaitAck], host.Calls);
        Assert.Equal([turn], Pending(child));
    }

    [Fact]
    public async Task AnOlderSic_HasItsAnswerCountedAtOnce_AndAnOlderSicTermIsNeverAcknowledged()
    {
        var (first, second) = (Child(), Child());
        first.Begin(); second.Begin();
        Finish(first, "One."); Finish(second, "Two.");
        await using (var host = new Host(new() { ["p1"] = first }).Start())
        {
            // What a sic from before receipts sends.
            await using var client = await TeamClient.ConnectAsync(host.Pipe, "local:lead", "secret", Plumbing);
            var answer = (await client.CallAsync(TeamProtocol.Wait, new JsonObject { ["pane"] = "local:p1", ["turn"] = "turn_1" }))!.AsObject();
            Assert.Equal("One.", (string?)answer["reply"]);
            Assert.False(answer.ContainsKey(WaitReceipt.Field));
            Assert.Empty(first.PendingTurns);
        }
        await using (var host = new Host(new() { ["p1"] = second }, knowsReceipts: false).Start())
        {
            Assert.Equal(0, await SicCommands.RunAsync(["wait", "p1", "turn_1"], Context(host.Pipe, new StringReader(""), new Sink()), "test"));
            Assert.Equal([TeamProtocol.Wait], host.Calls);
            Assert.Empty(second.PendingTurns);
        }
    }

    [Fact]
    public async Task TwoWaitsOnOneTurn_BothAnswer_AndItCountsOnce()
    {
        var child = Child();
        var turn = child.Begin();
        await using var host = new Host(new() { ["p1"] = child }).Start();
        var (input, output) = (new LineFeed(), new Sink());
        var serving = SicCommands.RunAsync(["mcp"], Context(host.Pipe, input, output), "test");
        foreach (var id in new[] { 1, 2 }) input.Send(ToolCall(id, "{\"pane\":\"local:p1\",\"turn\":\"" + turn + "\"}"));
        await Eventually(() => host.Calls.Count == 2, "Both waits");
        var version = child.WakeVersion;
        Finish(child, "Once.");
        await Eventually(() => child.PendingTurns.Count == 0 && output.Text.Contains("\"id\":1", StringComparison.Ordinal) && output.Text.Contains("\"id\":2", StringComparison.Ordinal), "Both answers");
        input.Complete();
        Assert.Equal(0, await serving.WaitAsync(Plumbing));
        Assert.Equal(["Once.", "Once."], new[] { 1, 2 }.Select(id => (string?)Told(output, id)["reply"]));
        Assert.Equal(version + 1, child.WakeVersion);
    }

    // ---- a wait on any of several ----

    /// <summary>A wait on <paramref name="children"/>, named c0, c1 and so on.</summary>
    private static AnyWait On(WakeWaits waits, params ChildTurns[] children)
    {
        var any = new AnyWait(waits, "lead");
        for (var i = 0; i < children.Length; i++) any.Add("c" + i, 7, children[i]);
        return any;
    }

    [Fact]
    public async Task Any_GivesTheTurnThatEndedFirst_AtOnce_ThenTheNext()
    {
        var (one, two) = (Child(), Child());
        one.Begin(); two.Begin();
        Finish(two, "Two."); Finish(one, "One.");
        using var any = On(new(), one, two);
        // Ready already: no time is needed.
        Assert.Equal(("c1", two, "turn_1"), await any.NextAsync(TimeSpan.Zero));
        Assert.True(two.Collect("turn_1"));
        Assert.Equal(("c0", one, "turn_1"), await any.NextAsync(TimeSpan.Zero));
        Assert.True(one.Collect("turn_1"));
        Assert.Null(await any.NextAsync(TimeSpan.Zero));
    }

    /// <summary>The lead's pane goes on to another conversation while a wait of the one before has a result: that is free at once, for a wait or a wake of the conversation it is for.</summary>
    [Fact]
    public async Task Any_OnceItsLeadIsInAnotherConversation_Ends_AndKeepsNoResult()
    {
        var waits = new WakeWaits();
        var child = Child();
        child.Begin();
        var call = new LeadCall("lead", "one");
        call.Settle("one", mayHaveMoved: false);
        var any = On(waits, child);
        call.Left.Register(() => any.End(LeadCall.Refusal));
        Finish(child, "One.");
        Assert.NotNull(await any.NextAsync(TimeSpan.Zero));
        // Where it was called, or not known: it goes on.
        call.See("ONE");
        call.See(null);
        call.ThrowIfLeft();
        any.ThrowIfEnded();
        Assert.True(child.Reserved("turn_1"));
        call.See("two");
        Assert.False(child.Reserved("turn_1"));
        Assert.Equal(TeamRefusal.OtherConversation, Assert.Throws<TeamRefusal>(any.ThrowIfEnded).Reason);
        Assert.Equal(TeamRefusal.OtherConversation, (await Assert.ThrowsAsync<TeamRefusal>(() => any.NextAsync(TimeSpan.FromSeconds(5)))).Reason);
        // Back in the first, whoever called it is gone all the same.
        call.See("one");
        Assert.Equal(TeamRefusal.OtherConversation, Assert.Throws<TeamRefusal>(call.ThrowIfLeft).Reason);
        using var next = On(waits, child);
        Assert.NotNull(await next.NextAsync(TimeSpan.Zero));
        any.Dispose();
    }

    /// <summary>Two waits at the same time: each has a result of its own, and the second waits on while there is no other.</summary>
    [Fact]
    public async Task Any_BesideAnother_GivesTheNextResult_NotTheSame()
    {
        var waits = new WakeWaits();
        var (one, two, three) = (Child(), Child(), Child());
        foreach (var child in new[] { one, two, three }) child.Begin();
        Finish(one, "One."); Finish(two, "Two.");
        var receipts = new WaitReceipts(waits);
        var first = On(waits, one, two, three);
        using var second = On(waits, one, two, three);
        Assert.Equal(("c0", one, "turn_1"), await first.NextAsync(TimeSpan.Zero));
        Assert.Equal(("c1", two, "turn_1"), await second.NextAsync(TimeSpan.Zero));
        // Its answer goes out with a receipt, which keeps it once the wait is over.
        var receipt = WaitReceipt.Take(receipts.Give(TeamProtocol.WaitJson(one.Answer("turn_1", collect: false), one.Control), "lead", "c0", 7, one))!;
        first.Dispose();
        Assert.True(two.Collect("turn_1"));
        using var third = On(waits, one, two, three);
        var waiting = third.NextAsync(Plumbing);
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);
        Finish(three, "Three.");
        Assert.Equal(("c2", three, "turn_1"), await waiting.WaitAsync(Plumbing));
        Assert.NotNull(receipts.Accept("lead", receipt));
        Assert.Empty(one.PendingTurns);
    }

    /// <summary>A result reserved is never lost: cut off, or without its receipt, it is there again, and a wait that goes on has it at once.</summary>
    [Theory]
    [InlineData("cut off")]
    [InlineData("no receipt")]
    public async Task Any_AResultThatDidNotArrive_IsNewAgain_ForTheWaitThatGoesOn(string how)
    {
        var waits = new WakeWaits();
        var child = Child();
        child.Begin();
        Finish(child, "One.");
        var receipts = new WaitReceipts(waits, _ => { }, TimeSpan.FromMilliseconds(500));
        var first = On(waits, child);
        using var second = On(waits, child);
        Assert.NotNull(await first.NextAsync(TimeSpan.Zero));
        // Its own time does not come: it is told.
        var waiting = second.NextAsync(Timeout.InfiniteTimeSpan);
        if (how == "no receipt") receipts.Give(TeamProtocol.WaitJson(child.Answer("turn_1", collect: false), child.Control), "lead", "c0", 7, child);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        first.Dispose();
        Assert.Equal(("c0", child, "turn_1"), await waiting.WaitAsync(Plumbing));
        Assert.Equal(["turn_1"], Pending(child));
        // It counts as given once, with its own receipt.
        Assert.True(child.Collect("turn_1"));
    }

    /// <summary>A wait on the turn by its name has it from its beginning; cut off, it leaves it to the wait on any beside it.</summary>
    [Fact]
    public async Task Any_LeavesATurnToTheWaitThatNamesIt_UntilThatIsOver()
    {
        var (named, other) = (Child(), Child());
        named.Begin(); other.Begin();
        var kept = named.Reserve("turn_1");
        using var any = On(new(), named, other);
        var waiting = any.NextAsync(Plumbing);
        Finish(named, "One.");
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);
        Finish(other, "Two.");
        Assert.Equal(("c1", other, "turn_1"), await waiting.WaitAsync(Plumbing));
        Assert.True(other.Collect("turn_1"));
        waiting = any.NextAsync(Timeout.InfiniteTimeSpan);
        kept!.Dispose();
        Assert.Equal(("c0", named, "turn_1"), await waiting.WaitAsync(Plumbing));
    }

    [Fact]
    public async Task Any_ManyAtOnce_NeverHaveTheSameResult()
    {
        var waits = new WakeWaits();
        var children = Enumerable.Range(0, 8).Select(_ => Child()).ToArray();
        foreach (var child in children) child.Begin();
        var all = children.Select(_ => On(waits, children)).ToArray();
        var waiting = all.Select(any => Task.Run(() => any.NextAsync(Plumbing))).ToArray();
        foreach (var child in children) Finish(child, "Done.");
        var found = await Task.WhenAll(waiting).WaitAsync(Plumbing);
        Assert.Equal(children.Length, found.Select(ready => ready!.Value.Id).Distinct().Count());
        // However close together they look: one alone has it.
        Assert.All(children, child => Assert.Null(child.Reserve("turn_1", alone: true)));
        foreach (var any in all) any.Dispose();
        using (children[0].Reserve("turn_1", alone: true)) Assert.Null(children[0].Reserve("turn_1", alone: true));
        Assert.True(children[0].Collect("turn_1"));
        Assert.Null(children[0].Reserve("turn_1", alone: true));
        Assert.DoesNotContain(children, child => child.Reserved("turn_1"));
        Assert.Empty(waits.Snapshot());
    }

    [Fact]
    public async Task Any_EndsOnAResultAlone_NotOnAPromptOrATakeover()
    {
        var (one, two, three) = (Child(), Child(), Child());
        foreach (var child in new[] { one, two, three }) child.Begin(new TurnExpectation("k3m9ab"));
        using var any = On(new(), one, two, three);
        var waiting = any.NextAsync(Plumbing);
        one.Reported(ProgramState.Blocked, "permission");
        two.TakeOver();
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);
        Finish(three, "Three.");
        Assert.Equal(("c2", three, "turn_1"), await waiting.WaitAsync(Plumbing));
        using var cancel = new CancellationTokenSource();
        using var others = On(new(), one, two);
        var cancelled = others.NextAsync(Plumbing, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
    }

    [Fact]
    public async Task Any_IsOnASubAgentThatComesDuringIt_InTheTimeItHad_AndHoldsEachNewTurn()
    {
        var waits = new WakeWaits();
        var (one, started) = (Child(), Child());
        var turn = one.Begin();
        using (var any = On(waits, one))
        {
            var waiting = any.NextAsync(Plumbing);
            started.Begin();
            any.Add("new", 9, started);
            Assert.True(waits.Contains(new WakeKey("c0", 7, turn)) && waits.Contains(new WakeKey("new", 9, "turn_1")));
            Assert.False(waiting.IsCompleted);
            Finish(started, "Started meanwhile.");
            Assert.Equal(("new", started, "turn_1"), await waiting.WaitAsync(Plumbing));
            // Its next turn is held as it begins, before it could end.
            Assert.True(started.Collect("turn_1"));
            var next = started.Begin();
            Assert.True(waits.Contains(new WakeKey("new", 9, next)));
            // One let go of is held no more, and ends nothing.
            any.Remove(started);
            Assert.False(waits.Contains(new WakeKey("new", 9, next)));
            Finish(started, "Not the lead's.");
            Assert.Null(await any.NextAsync(TimeSpan.Zero));
        }
        Assert.Empty(waits.Snapshot());
        // The deadline does not move with one that comes: here they come until it is over, well within its length of each other.
        using var brief = On(waits, one);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var none = brief.NextAsync(TimeSpan.FromMilliseconds(600));
        for (var i = 0; i < 100 && !none.IsCompleted; i++) { await Task.Delay(100); var idle = Child(); idle.Begin(); brief.Add("idle" + i, 1, idle); }
        Assert.True(none.IsCompleted, "The wait went on for as long as more came.");
        Assert.Null(await none);
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(500), "The wait ended before its time.");
    }

    [Fact]
    public async Task Any_EndedByItsLeadsMove_TellsNothing_WhateverIsReady()
    {
        var one = Child();
        one.Begin();
        using var any = On(new(), one);
        var waiting = any.NextAsync(Plumbing);
        any.End(TeamRejoin.Refusal("Reviewer", TeamRejoin.LeadElsewhere));
        Assert.Equal(TeamRefusal.OtherConversation, (await Assert.ThrowsAsync<TeamRefusal>(() => waiting.WaitAsync(Plumbing))).Reason);
        Finish(one, "Too late.");
        await Assert.ThrowsAsync<TeamRefusal>(() => any.NextAsync(TimeSpan.Zero));
        Assert.Throws<TeamRefusal>(any.ThrowIfEnded);
        Assert.Equal(["turn_1"], Pending(one));
    }

    [Fact]
    public void Any_NoneReady_SaysWhatEachOpenTurnDoes()
    {
        var mixed = TeamProtocol.NoneReadyJson([("local:p1", "turn_1", WaitAnswer.Blocked), ("local:p2", "turn_3", WaitAnswer.StillWorking)], "Other work.");
        Assert.Equal(WaitAnswer.StillWorking, (string?)mixed["status"]);
        Assert.Equal("Other work. No result is ready yet. While ls shows auto_wake.available: true, end your turn; otherwise call wait again the same way.", (string?)mixed["next"]);
        Assert.Equal("[{\"pane\":\"local:p1\",\"turn\":\"turn_1\",\"status\":\"blocked\"},{\"pane\":\"local:p2\",\"turn\":\"turn_3\",\"status\":\"still_working\"}]", mixed["waiting_on"]!.ToJsonString());
        var blocked = TeamProtocol.NoneReadyJson([("local:p1", "turn_1", WaitAnswer.Blocked), ("local:p2", "turn_3", WaitAnswer.TakenOver)]);
        Assert.Equal(WaitAnswer.Blocked, (string?)blocked["status"]);
        Assert.EndsWith(" While ls shows auto_wake.available: true, end your turn; otherwise call wait again the same way.", (string?)blocked["next"]);
        var taken = TeamProtocol.NoneReadyJson([("local:p2", "turn_3", WaitAnswer.TakenOver)]);
        Assert.Equal(WaitAnswer.TakenOver, (string?)taken["status"]);
        Assert.Equal("The user is working with every sub-agent that has an open turn. Leave them alone until the user hands them back.", (string?)taken["next"]);
        // Nothing open any more: as when there was nothing from the start.
        Assert.Equal(TeamRefusal.UnknownTurn, Assert.Throws<TeamRefusal>(() => TeamProtocol.NoneReadyJson([])).Reason);
        // Nothing but a result another wait's answer has.
        Assert.Equal(TeamRefusal.Busy, Assert.Throws<TeamRefusal>(() => TeamProtocol.NoneReadyJson([], given: true)).Reason);
    }

    [Fact]
    public void Any_IsAskedForWithoutAPane_OrWithPanes_AndAPaneOrATurnAloneIsNot()
    {
        static bool Asked(string json, out IReadOnlyList<string> panes) => WaitAny.Asked(JsonNode.Parse(json)!.AsObject(), out panes);
        Assert.True(Asked("{}", out var none) && none.Count == 0);
        Assert.True(Asked("{\"panes\":null}", out none) && none.Count == 0);
        Assert.True(Asked("{\"panes\":[\"local:a\",\"local:b\",\"local:a\"]}", out var two));
        Assert.Equal(["local:a", "local:b"], two);
        Assert.False(Asked("{\"pane\":\"local:a\",\"turn\":\"turn_1\",\"panes\":[]}", out _));
        Assert.False(Asked("{\"pane\":\"local:a\"}", out _));
        Assert.False(Asked("{\"turn\":\"turn_1\"}", out _));
        foreach (var wrong in new[] { "{\"panes\":\"local:a\"}", "{\"panes\":[1]}", "{\"pane\":\"local:a\",\"turn\":\"turn_1\",\"panes\":[\"local:b\"]}" })
            Assert.Equal(TeamRefusal.BadRequest, Assert.Throws<TeamRefusal>(() => Asked(wrong, out _)).Reason);
    }

    [Fact]
    public async Task Mcp_AWaitOnAny_NamesThePaneAndTurn_AndCollectsThatOneAlone()
    {
        var (one, two, three) = (Child(), Child(), Child());
        foreach (var child in new[] { one, two, three }) child.Begin();
        await using var host = new Host(new() { ["p1"] = one, ["p2"] = two, ["p3"] = three }).Start();
        var (input, output) = (new LineFeed(), new Sink());
        var serving = SicCommands.RunAsync(["mcp"], Context(host.Pipe, input, output), "test");
        input.Send(ToolCall(1, "{}"));
        await Eventually(() => !host.Calls.IsEmpty, "The wait");
        Finish(two, "Two.");
        await Eventually(() => two.PendingTurns.Count == 0, "The first result's collection");
        Assert.Equal(("local:p2", "turn_1", "Two."), ((string?)Told(output, 1)["pane"], (string?)Told(output, 1)["turn"], (string?)Told(output, 1)["reply"]));
        Finish(one, "One."); Finish(three, "Three.");
        // Two are ready, and the panes named hold the later one.
        input.Send(ToolCall(2, "{\"panes\":[\"local:p2\",\"local:p3\"]}"));
        await Eventually(() => three.PendingTurns.Count == 0, "The second result's collection");
        Assert.Equal("local:p3", (string?)Told(output, 2)["pane"]);
        Assert.Equal(["turn_1"], Pending(one));
        input.Complete();
        Assert.Equal(0, await serving.WaitAsync(Plumbing));
    }

    [Fact]
    public async Task Command_WaitWithoutAPane_OrWithSeveral_WaitsOnAny_AndWithATurnOnThatOne()
    {
        var (one, two) = (Child(), Child());
        one.Begin(); two.Begin();
        Finish(two, "Two."); Finish(one, "One.");
        await using var host = new Host(new() { ["p1"] = one, ["p2"] = two }).Start();
        async Task<JsonObject> Sic(params string[] words)
        {
            var output = new Sink();
            Assert.Equal(0, await SicCommands.RunAsync(words, Context(host.Pipe, new StringReader(""), output), "test").WaitAsync(Plumbing));
            return JsonNode.Parse(output.Text)!.AsObject();
        }
        Assert.Equal("Two.", (string?)(await Sic("wait"))["reply"]);
        Assert.Equal("One.", (string?)(await Sic("wait", "p1", "p2"))["reply"]);
        Assert.Empty(one.PendingTurns.Concat(two.PendingTurns));
        var named = await Sic("wait", "p2", "turn_1");
        Assert.Equal("Two.", (string?)named["reply"]);
        // A wait on one turn answers as it always has.
        Assert.False(named.ContainsKey("pane"));
        Assert.Equal(2, await SicCommands.RunAsync(["wait", "p1"], Context(host.Pipe, new StringReader(""), new Sink()), "test"));
    }
}
