using System.IO.Pipelines;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Which host a team call comes from, and what a caller on each host may do and see.</summary>
[Collection(RealTimeLimits.Name)]
public sealed class TeamHostTests : IDisposable
{
    private static readonly HostTarget Local = HostTarget.Local, Ubuntu = HostTarget.Wsl("Ubuntu-24.04"), Debian = HostTarget.Wsl("Debian"), Devbox = HostTarget.Ssh("devbox");
    private static readonly TeamLimits Limits = new(RunningChildren: 4, SpawnsPerHour: 12, PanesRunning: 32);
    private static readonly TeamProfile Ask = new("claude-ask", "Claude Code · Ask", "claude", ["--permission-mode", "default"], "Ask", true);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-team-hosts-" + Guid.NewGuid().ToString("N"));

    public TeamHostTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A host of folders alone, with links from one to another.</summary>
    private sealed class FakeRuntime(HostTarget host, params string[] folders) : IHostRuntime
    {
        public Dictionary<string, string> Links { get; } = new(StringComparer.Ordinal);
        public HostTarget Host => host;
        public string? FullPath(string? path) => HostPath.NormalizePosix(path);
        public HostFolder Look(string path) => path == "/" || Links.ContainsKey(path) || folders.Contains(path) ? HostFolder.Found : HostFolder.Missing;
        public string? Resolve(string path) => Links.GetValueOrDefault(path) ?? (Look(path) == HostFolder.Found ? path : null);
        public string UserHome => "/home/me";
        public string TempFolder => "/tmp";
    }

    private static TeamCaller On(HostTarget host) => new("lead", "claude", IsChild: false, DirectOn: true) { Host = host };

    // --- names -----------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("local:abc", "local", "abc")]
    [InlineData("abc", "local", "abc")]
    [InlineData("wsl:Ubuntu-24.04:abc", "wsl:Ubuntu-24.04", "abc")]
    [InlineData("wsl:My%20Distro:abc", "wsl:My%20Distro", "abc")]
    [InlineData("ssh:devbox:abc", "ssh:devbox", "abc")]
    public void PaneNames_CarryTheirHost(string text, string host, string id)
    {
        Assert.True(TeamIds.TryParsePane(text, out string written, out var paneId));
        Assert.Equal((host, id), (written, paneId));
        Assert.True(TeamIds.TryParsePane(text, Local, out HostTarget target, out paneId));
        Assert.Equal(host + ":" + id, TeamIds.Pane(paneId, target));
    }

    [Fact]
    public void PaneNames_BareIsTheCallersHost_AndLocalStaysAsItWas()
    {
        Assert.Equal("local:abc", TeamIds.Pane("abc"));
        Assert.True(TeamIds.TryParsePane("abc", Ubuntu, out HostTarget host, out _));
        Assert.Equal(Ubuntu, host);
        Assert.True(TeamIds.TryParsePane("local:abc", Ubuntu, out host, out _));
        Assert.Equal(Local, host);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(":abc")]
    [InlineData("local:")]
    [InlineData("wsl:abc")]
    [InlineData("wsl::abc")]
    [InlineData("wsl:Ubuntu:")]
    [InlineData("wsl:My Distro:abc")]
    [InlineData("wsl:%55buntu:abc")]
    [InlineData("local:wsl:Ubuntu:abc")]
    [InlineData("wsl:Ubuntu:local:abc")]
    [InlineData("docker:web:abc")]
    [InlineData("local:a/b")]
    public void PaneNames_MalformedOrForged_AreRefused(string? text)
    {
        Assert.False(TeamIds.TryParsePane(text, out string _, out _));
        Assert.False(TeamIds.TryParsePane(text, Ubuntu, out HostTarget _, out _));
    }

    // --- who may direct whom ---------------------------------------------------------------------------------------------------

    public static TheoryData<string, string, bool> Pairs => new()
    {
        { "local", "local", true }, { "local", "wsl:Ubuntu-24.04", true }, { "local", "wsl:Debian", true }, { "local", "ssh:devbox", false },
        { "wsl:Ubuntu-24.04", "wsl:Ubuntu-24.04", true }, { "wsl:Ubuntu-24.04", "local", false }, { "wsl:Ubuntu-24.04", "wsl:Debian", false }, { "wsl:Ubuntu-24.04", "ssh:devbox", false },
        { "ssh:devbox", "ssh:devbox", true }, { "ssh:devbox", "local", false }, { "ssh:devbox", "ssh:other", false }, { "ssh:devbox", "wsl:Ubuntu-24.04", false }
    };

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Policy_KeepsEachHostInItsPlace(string from, string to, bool allowed)
    {
        var (caller, target) = (On(HostTarget.Parse(from)), HostTarget.Parse(to));
        var folder = target.IsLocal ? _root : HostPath.KeyOf(target, "/home/me/app");
        IHostRuntime runtime = target.IsLocal ? LocalHostRuntime.Instance : new FakeRuntime(target, "/home/me/app");
        var spawn = TeamPolicy.Spawn(true, Limits, caller, new SpawnFacts(Ask, true, folder, [folder], 0, 0, 1, Host: target, HostOn: true, Runtime: runtime));
        Assert.Equal(allowed ? null : TeamRefusal.HostNotAllowed, spawn.Reason);

        // Every operation on a sub-agent asks the same, though the caller is its recorded lead.
        var child = new ChildFacts("child", caller.PaneId, ChildState.Idle, ChildControl.Lead, target, HostOn: true);
        foreach (var rule in new Func<bool, TeamCaller, ChildFacts?, TeamDecision>[] { TeamPolicy.Send, TeamPolicy.Observe, TeamPolicy.EndTurn, TeamPolicy.Close })
            Assert.Equal(allowed ? null : TeamRefusal.HostNotAllowed, rule(true, caller, child).Reason);
    }

    [Fact]
    public void Spawn_OnADistribution_NeedsItTurnedOnAndWithinReach()
    {
        const string folder = "wsl:Ubuntu-24.04:/home/me/app";
        var facts = new SpawnFacts(Ask, true, folder, [folder], 0, 0, 1, Host: Ubuntu, HostOn: true, Runtime: new FakeRuntime(Ubuntu, "/home/me/app"));
        Assert.True(TeamPolicy.Spawn(true, Limits, On(Local), facts).Allowed);
        Assert.Equal(TeamRefusal.HostNotAllowed, TeamPolicy.Spawn(true, Limits, On(Local), facts with { HostOn = false }).Reason);
        Assert.Equal(TeamRefusal.Unavailable, TeamPolicy.Spawn(true, Limits, On(Local), facts with { Runtime = null }).Reason);
        // Another host's folders never answer for this one's.
        Assert.Equal(TeamRefusal.Unavailable, TeamPolicy.Spawn(true, Limits, On(Local), facts with { Runtime = LocalHostRuntime.Instance }).Reason);
        Assert.Equal(TeamRefusal.Unavailable, TeamPolicy.Spawn(true, Limits, On(Local), facts with { Runtime = new FakeRuntime(Debian, "/home/me/app") }).Reason);
    }

    [Fact]
    public void Folders_OnADistribution_AreItsOwn_ByCaseAndByLink()
    {
        var runtime = new FakeRuntime(Ubuntu, "/home/me/app", "/home/me/app/src", "/home/me/App", "/etc") { Links = { ["/home/me/app/out"] = "/etc" } };
        string[] roots = ["wsl:Ubuntu-24.04:/home/me/app"];
        string? Reason(string folder) => TeamPolicy.CheckFolder(folder, roots, runtime).Reason;
        Assert.Null(Reason("wsl:Ubuntu-24.04:/home/me/app"));
        Assert.Null(Reason("wsl:Ubuntu-24.04:/home/me/app/src"));
        Assert.Equal(TeamRefusal.FolderNotAllowed, Reason("wsl:Ubuntu-24.04:/home/me/App"));
        Assert.Equal(TeamRefusal.FolderNotAllowed, Reason("wsl:Ubuntu-24.04:/home/me/app/../other"));
        Assert.Equal(TeamRefusal.FolderNotAllowed, Reason("wsl:Ubuntu-24.04:/home/me/app/out"));
        Assert.Equal(TeamRefusal.FolderNotAllowed, Reason("wsl:Debian:/home/me/app"));
        // A path without its host is one of this PC's, and nothing there.
        Assert.Equal(TeamRefusal.FolderNotAllowed, Reason("/home/me/app"));
        Assert.Contains("does not exist", TeamPolicy.CheckFolder("wsl:Ubuntu-24.04:/home/me/app/none", roots, runtime).Message);
        // And a distribution's folder is never one of this PC's.
        Assert.False(TeamPolicy.FolderAllowed(roots[0], [roots[0], _root]));
        Assert.True(TeamPolicy.FolderAllowed(_root, [roots[0], _root]));
    }

    [Fact]
    public void WorktreeContainment_FollowsTheHost()
    {
        Assert.True(TeamWorktrees.IsUnderRoot("/tmp/wt/a", "/tmp/wt", Ubuntu));
        Assert.False(TeamWorktrees.IsUnderRoot("/tmp/wt", "/tmp/wt", Ubuntu));
        Assert.False(TeamWorktrees.IsUnderRoot("/tmp/WT/a", "/tmp/wt", Ubuntu));
        Assert.False(TeamWorktrees.IsUnderRoot("/tmp/wt/../b", "/tmp/wt", Ubuntu));
        Assert.True(TeamWorktrees.IsUnderRoot(@"C:\Temp\WT\a", @"c:\temp\wt"));
        Assert.Equal("src/core", TeamWorktrees.RelativeSubfolder("/repo", "/repo/src/core", Ubuntu));
        Assert.Equal("", TeamWorktrees.RelativeSubfolder("/repo", "/Repo/src", Ubuntu));
    }

    // --- the connection's host -------------------------------------------------------------------------------------------------

    /// <summary>SicTerm with one pane, on <paramref name="paneHost"/>.</summary>
    private sealed class OnePane(HostTarget paneHost) : ITeamHost
    {
        public int Asked;
        /// <summary>The window's thread takes nothing.</summary>
        public bool Stalled;
        public string ServerName => "SicTerm test";
        public Task<TeamCaller?> AuthenticateAsync(string pane, string token)
        {
            Asked++;
            if (Stalled) return new TaskCompletionSource<TeamCaller?>().Task;
            return Task.FromResult(pane == "lead" && token == "secret" ? On(paneHost) : null);
        }
        public Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken) =>
            Task.FromResult<JsonNode?>(new JsonObject { ["host"] = caller.Host.ToString() });
    }

    private sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override Task FlushAsync(CancellationToken stop) => write.FlushAsync(stop);
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default) => read.ReadAsync(buffer, stop);
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken stop = default) => write.WriteAsync(buffer, stop);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { read.Dispose(); write.Dispose(); } base.Dispose(disposing); }
    }

    /// <summary>Says hello over a connection from <paramref name="transport"/>, with anything else the caller claims, and returns the answer.</summary>
    private static async Task<JsonObject> HelloAsync(OnePane host, HostTarget? transport, string pane, params (string Name, string Value)[] claims)
    {
        var (up, down) = (new Pipe(), new Pipe());
        await using var client = new Duplex(down.Reader.AsStream(), up.Writer.AsStream());
        await using var server = new Duplex(up.Reader.AsStream(), down.Writer.AsStream());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = TeamServer.ServeAsync(server, host, stop.Token, transport);
        var parameters = new JsonObject { ["protocol"] = TeamProtocol.Version, ["pane"] = pane, ["token"] = "secret" };
        foreach (var (name, value) in claims) parameters[name] = value;
        var line = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = TeamProtocol.Hello, ["params"] = parameters }.ToJsonString() + "\n";
        await client.WriteAsync(System.Text.Encoding.UTF8.GetBytes(line), stop.Token);
        await client.FlushAsync(stop.Token);
        using var reader = new StreamReader(client, leaveOpen: true);
        var answer = JsonNode.Parse((await reader.ReadLineAsync(stop.Token))!)!.AsObject();
        stop.Cancel();
        try { await serving; } catch (Exception exception) when (exception is OperationCanceledException or IOException) { }
        return answer;
    }

    [Fact]
    public async Task Hello_OverABridge_IsTheBridgesHost()
    {
        foreach (var name in new[] { "lead", "wsl:Ubuntu-24.04:lead" })
        {
            var answer = await HelloAsync(new OnePane(Ubuntu), Ubuntu, name);
            Assert.Null(answer["error"]);
            Assert.Equal("wsl:Ubuntu-24.04", (string?)answer["result"]!["host"]);
            Assert.Equal("wsl:Ubuntu-24.04:lead", (string?)answer["result"]!["pane"]);
        }
        var local = await HelloAsync(new OnePane(Local), null, "local:lead");
        Assert.Equal(("local", "local:lead"), ((string?)local["result"]!["host"], (string?)local["result"]!["pane"]));
    }

    [Fact]
    public async Task Hello_NamingAnotherHost_IsRefusedBeforeItsTokenIsLookedAt()
    {
        foreach (var (transport, forged) in new[] { (Ubuntu, "local:lead"), (Ubuntu, "wsl:Debian:lead"), (Devbox, "local:lead"), (Local, "wsl:Ubuntu-24.04:lead") })
        {
            var host = new OnePane(Local);
            Assert.NotNull((await HelloAsync(host, transport, forged))["error"]);
            Assert.Equal(0, host.Asked);
        }
    }

    [Fact]
    public async Task Hello_WithATokenOfAPaneOnAnotherHost_IsRefused()
    {
        // The right pane and token, over the wrong connection: a Windows pane's token read inside a distribution, and the reverse.
        Assert.NotNull((await HelloAsync(new OnePane(Local), Ubuntu, "lead"))["error"]);
        Assert.NotNull((await HelloAsync(new OnePane(Ubuntu), null, "lead"))["error"]);
        // What the caller says of its host beside the pane's name counts for nothing.
        Assert.NotNull((await HelloAsync(new OnePane(Local), Ubuntu, "lead", ("host", "local")))["error"]);
        var answer = await HelloAsync(new OnePane(Ubuntu), Ubuntu, "lead", ("host", "local"));
        Assert.Equal("wsl:Ubuntu-24.04", (string?)answer["result"]!["host"]);
    }

    [Fact]
    public async Task AConnectionOverABridge_ThatNeverSaysHello_IsEnded_AndAnyOtherStays()
    {
        var time = new ManualTime();
        (DuplexStream Client, Task Serving) Serve(HostTarget? transport)
        {
            var (near, far) = Bridges.Duplex();
            return (near, TeamServer.ServeAsync(far, new OnePane(transport ?? Local), CancellationToken.None, transport, time));
        }
        static Task SayAsync(Stream client, string line) => client.WriteAsync(System.Text.Encoding.UTF8.GetBytes(line + "\n")).AsTask();
        static string Hello(HostTarget host) => TeamProtocol.Request(0, TeamProtocol.Hello, new JsonObject { ["protocol"] = TeamProtocol.Version, ["pane"] = TeamIds.Pane("lead", host), ["token"] = "secret" });

        var (silent, chatty, greeted, local) = (Serve(Ubuntu), Serve(Ubuntu), Serve(Ubuntu), Serve(null));
        // Lines that are no request are answered, and are no hello.
        await SayAsync(chatty.Client, "?");
        using var said = new TeamLineReader(chatty.Client);
        Assert.NotNull(await said.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing));
        await SayAsync(greeted.Client, Hello(Ubuntu));
        using var answers = new TeamLineReader(greeted.Client);
        Assert.Contains("wsl:Ubuntu-24.04:lead", await answers.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing));

        time.Advance(TeamServer.HelloLimit - TimeSpan.FromSeconds(1));
        Assert.False(silent.Serving.IsCompleted || chatty.Serving.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        await Task.WhenAll(silent.Serving, chatty.Serving).WaitAsync(Bridges.Plumbing);
        time.Advance(TimeSpan.FromHours(1));
        await SayAsync(greeted.Client, TeamProtocol.Request(1, TeamProtocol.List, new JsonObject()));
        Assert.Contains("wsl:Ubuntu-24.04", await answers.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing));
        // This PC's own pipe waits as long as it takes.
        await SayAsync(local.Client, Hello(Local));
        using var there = new TeamLineReader(local.Client);
        Assert.Contains("local:lead", await there.ReadLineAsync(CancellationToken.None).WaitAsync(Bridges.Plumbing));
        greeted.Client.Dispose();
        local.Client.Dispose();
        await Task.WhenAll(greeted.Serving, local.Serving).WaitAsync(Bridges.Plumbing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStreamOfABridge_EndedForItsHello_GivesItsPlaceBack_ThoughTheFarEndNeverCloses(bool stalled)
    {
        var time = new ManualTime();
        var (windows, far) = await Bridges.WindowsAsync(maxStreams: 1);
        await using (windows)
        {
            await far.SendAsync(BridgeFrameType.Open, 2, new BridgeOpen(BridgeKind.Team, 1000, 42));
            var host = new OnePane(Ubuntu) { Stalled = stalled };
            await using (var stream = await windows.AcceptAsync().WaitAsync(Bridges.Plumbing))
            {
                var serving = TeamServer.ServeAsync(stream!, host, CancellationToken.None, Ubuntu, time);
                if (stalled)
                {
                    // A right hello, which nobody gets to look at.
                    var hello = TeamProtocol.Request(0, TeamProtocol.Hello, new JsonObject { ["protocol"] = TeamProtocol.Version, ["pane"] = "lead", ["token"] = "secret" });
                    await far.SendAsync(BridgeFrameType.Data, 2, System.Text.Encoding.UTF8.GetBytes(hello + "\n"));
                    await Bridges.UntilAsync(() => Volatile.Read(ref host.Asked) == 1, "The look at the hello");
                }
                time.Advance(TeamServer.HelloLimit);
                await serving.WaitAsync(Bridges.Plumbing);
            }
            Assert.Equal(2u, (await far.NextAsync(BridgeFrameType.Reset)).Stream);
            Assert.Equal(0, windows.Held);
            await far.SendAsync(BridgeFrameType.Open, 4, new BridgeOpen(BridgeKind.Team, 1000, 42));
            Assert.Equal(4u, (await windows.AcceptAsync().WaitAsync(Bridges.Plumbing))!.Id);
        }
    }

    // --- consent ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Consent_EndsWhenTheAgentMovesToAnotherHost()
    {
        var claude = BuiltInAgents.Create(_root).Single(agent => agent.Id == "claude") with { Enabled = true };
        var moved = claude with { Host = Ubuntu };
        var conversation = new TeamConversation("session");
        conversation.Approve(new TeamConsent(TeamTiers.Ask, [new SpawnChoice(Ask, claude)], []), "session", allowRest: true);
        Assert.Equal(SpawnQuestion.None, conversation.QuestionFor(Ask, claude, null, "session", askEverySpawn: false));
        Assert.Equal(SpawnQuestion.First, conversation.QuestionFor(Ask, moved, null, "session", askEverySpawn: false));

        var there = new TeamConsent(TeamTiers.Ask, [new SpawnChoice(Ask, moved)], []);
        Assert.True(there.Covers(Ask, moved, null));
        Assert.True(there.Covers(Ask, claude with { Host = HostTarget.Wsl("ubuntu-24.04") }, null));
        foreach (var elsewhere in new HostTarget?[] { null, Debian, Devbox }) Assert.False(there.Covers(Ask, claude with { Host = elsewhere }, null));
        // An explicit local host is this PC, as none is.
        Assert.True(conversation.Consent!.Covers(Ask, claude with { Host = Local }, null));
    }

    // --- search, show and limits -----------------------------------------------------------------------------------------------

    [Fact]
    public void SearchShowAndLimits_StayOnTheCallersHost()
    {
        AgentDefinition claude = new("claude", "Claude Code", "claude", [], @"C:\Users\me\.claude"),
            ubuntu = new("claudeubuntu1", "Claude Code · Ubuntu", "claude", [], "/home/me/.claude", Tool: "claude", Host: Ubuntu),
            debian = new("claudedebian1", "Claude Code · Debian", "claude", [], "/home/me/.claude", Tool: "claude", Host: Debian);
        new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json")).Save(new AppPreferences { Agents = [claude, ubuntu, debian] });
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var now = DateTimeOffset.UtcNow;
        Conversation Item(AgentDefinition agent, string id, string folder, int minutes) => new(agent.Id, id, "Cobalt " + agent.Name, HostPath.KeyOf(agent.Host, folder), now, now.AddMinutes(minutes),
            HostPath.KeyOf(agent.Host, agent.Host is null ? agent.HistoryDirectory + @"\a.jsonl" : agent.HistoryDirectory + "/a.jsonl"), agent.HistoryKey, "cobalt lighthouse");
        const string id = "01234567-89ab-4def-8123-456789abcdef", other = "11234567-89ab-4def-8123-456789abcdef";
        // The oldest is the Ubuntu one, so the others would take its place under a limit if they were counted.
        catalog.Upsert(Item(ubuntu, id, "/home/me/App", 1));
        catalog.Upsert(Item(claude, id, @"C:\Work\App", 2));
        catalog.Upsert(Item(debian, id, "/home/me/App", 3));
        // Left from before the agent was moved to Ubuntu: read on this PC, so not Ubuntu's to see.
        catalog.Upsert(Item(claude, other, @"C:\Work\App", 4) with { AgentId = ubuntu.Id });

        string[] Found(HostTarget? caller, string? folder = null, int limit = 20) => [.. SicCommands.Local(SicCommands.Search, new JsonObject { ["query"] = "cobalt", ["folder"] = folder, ["limit"] = limit }, _root, caller)["results"]!
            .AsArray().Select(row => (string)row!["key"]!).Order(StringComparer.Ordinal)];
        Assert.Equal(4, Found(null).Length);
        Assert.Equal(["claudeubuntu1:" + id], Found(Ubuntu));
        Assert.Equal(["claudeubuntu1:" + id], Found(Ubuntu, limit: 1));
        Assert.Equal(["claudeubuntu1:" + id], Found(Ubuntu, "/home/me/App"));
        Assert.Empty(Found(Ubuntu, "/home/me/app"));
        Assert.Equal(["claudedebian1:" + id], Found(Debian));
        Assert.Empty(Found(Devbox));

        JsonNode Show(string key, HostTarget? caller) => SicCommands.Local(SicCommands.Show, new JsonObject { ["key"] = key }, _root, caller);
        Assert.NotNull(Show("claudeubuntu1:" + id, Ubuntu));
        Assert.NotNull(Show("claudeubuntu1:" + id, null));
        foreach (var hidden in new[] { "claude:" + id, "claudedebian1:" + id, "claudeubuntu1:" + other })
            Assert.Equal(TeamRefusal.UnknownPane, Assert.Throws<TeamRefusal>(() => Show(hidden, Ubuntu)).Reason);

        Assert.True(new TeamHostScope(Local, []).SeesLimits);
        Assert.False(new TeamHostScope(Ubuntu, [ubuntu]).SeesLimits);
    }
}
