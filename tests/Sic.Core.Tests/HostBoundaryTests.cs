using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Where another host ends and this PC's Windows begins: nothing of one is ever read, run, shown or allowed as the other's.</summary>
public sealed class HostBoundaryTests : IDisposable
{
    private const string First = "01234567-89ab-4def-8123-456789abcdef", Second = "11234567-89ab-4def-8123-456789abcdef", Third = "21234567-89ab-4def-8123-456789abcdef";
    private static readonly HostTarget Local = HostTarget.Local, Ubuntu = HostTarget.Wsl("Ubuntu"), Devbox = HostTarget.Ssh("devbox");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-host-boundary-" + Guid.NewGuid().ToString("N"));

    public HostBoundaryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static AgentDefinition Agent(string id, string home, string? tool = null, HostTarget? host = null, bool? enabled = true) =>
        new(id, id + " name", tool ?? id, [], home, enabled, Tool: tool, Host: host);

    // --- malformed keys --------------------------------------------------------------------------------------------------------

    public static TheoryData<string> Malformed => new()
    {
        "wsl:%ZZ:/home/me", "wsl:%5:/home/me", "wsl:%55buntu:/home/me", "wsl:My Distro:/home/me", "wsl::/home/me", "wsl:/home/me", "wsl:Ubuntu", "wsl:Ubuntu:", "wsl:Ubuntu:home/me",
        @"wsl:Ubuntu:C:\Work", @"wsl:%ZZ:\home\me", "WSL:Ubuntu:/home/me", " wsl:Ubuntu:/home/me", "wsl:Ubuntu:/a\nb", "ssh:%ZZ:/srv", "ssh:-oProxy:/srv", "Ssh:devbox:/srv",
        @"local:C:\Work", "local:/home/me", "docker:web:/srv", "ssh+tunnel:devbox:/srv", "https://example.com/app"
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public void MalformedKeys_AreNoFolderAnywhere_ThisPcIncluded(string key)
    {
        Assert.True(HostPath.IsMalformedKey(key));
        Assert.False(HostPath.TryParse(key, out _));
        Assert.False(HostPath.TryCreate(Local, key, out _));
        Assert.False(HostPath.TrySplit(key, out var host, out var path));
        Assert.Equal((null, ""), (host, path));
        Assert.Equal("", HostPath.NormalizeKey(key));
        foreach (var on in new[] { null, Local, Ubuntu, Devbox }) Assert.Equal("", HostPath.KeyOf(on, key));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<HostPath>(JsonSerializer.Serialize(key)));
        Assert.Null(ConversationCatalog.FolderKey(key));
        Assert.Equal("", AutoPins.Key(key));
        Assert.Null(TabConsolidation.Key(key));
        Assert.False(FolderIdentity.Same(Ubuntu, key, key));
        Assert.False(FolderMarks.IsUnder(key, key));
        Assert.False(WindowsFolders.CanOpen(key));
        Assert.Equal(TeamRefusal.FolderNotAllowed, TeamPolicy.CheckFolder(key, [key, _root]).Reason);
    }

    [Theory]
    [InlineData(@"C:\Work")]
    [InlineData("C:/Work")]
    [InlineData("C:")]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\?\C:\Work")]
    [InlineData("/home/me")]
    [InlineData("scratch")]
    [InlineData("")]
    [InlineData(null)]
    public void WindowsPaths_AndBareNames_NameNoHost(string? path)
    {
        Assert.False(HostPath.NamesHost(path));
        Assert.True(HostPath.TrySplit(path, out var host, out var same));
        Assert.Equal((null, path ?? ""), (host, same));
        Assert.Equal(path ?? "", HostPath.KeyOf(null, path));
    }

    [Fact]
    public void MalformedKeys_InSettingsAndLayouts_AreNeverKeptAsWindowsFolders()
    {
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        File.WriteAllText(settings.FilePath, """
            {"Folders":["wsl:%ZZ:/home/me","C:\\Work","docker:web:/srv","wsl:Ubuntu:/home/me"],
             "FolderColor":{"wsl:%ZZ:/home/me":"green","C:\\Work":"green"},"FolderEmoji":{"local:C:\\Work":"🔥","C:\\Other":"🔥"}}
            """);
        var read = settings.Load(() => throw new InvalidOperationException("Not read"));
        Assert.Equal([@"C:\Work", "wsl:Ubuntu:/home/me"], PinnedFolders.Clean(read.Folders));
        Assert.Equal([@"C:\Work"], FolderColors.Clean(read.FolderColor).Keys);
        Assert.Equal([@"C:\Other"], FolderMarks.Clean(read.FolderEmoji).Keys);

        // A pane whose folder is one is a pane of no known folder: in no Windows workspace, and never started there.
        var pane = JsonSerializer.Deserialize<SavedPane>("""{"Id":"p","AgentId":"claude","Title":"T","WorkingDirectory":"wsl:%ZZ:/home/me","HistoryDirectory":""}""")!;
        Assert.Equal(("", null), (pane.FolderKey, pane.FullFolderKey));

        // Nor does one equal a Windows folder, or itself in another case, where folders are looked up.
        var comparer = FolderKeyComparer.Instance;
        Assert.True(comparer.Equals("wsl:%ZZ:/a", "wsl:%ZZ:/a"));
        Assert.False(comparer.Equals("wsl:%ZZ:/a", "wsl:%ZZ:/A"));
        Assert.False(comparer.Equals("root:wsl:%ZZ:/a", "ROOT:wsl:%ZZ:/A"));
    }

    [Fact]
    public void MalformedHomes_AreNotScanned_SoTheirConversationsAreKept()
    {
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var claude = Agent("claude", _root);
        var now = DateTimeOffset.UtcNow;
        var lost = new Conversation("claude", First, "Lost", null, now, now, "wsl:%ZZ:/home/me/.claude/a.jsonl", "wsl:%ZZ:/home/me/.claude", "cobalt") { RemovedAt = now };
        catalog.Upsert(lost);
        Assert.Empty(RemovedConversations.HomesOf([lost], [claude]));
        Assert.False(RemovedConversations.StillGone([claude], catalog)(lost));
        // Even an agent set to that very home has nothing scanned for it.
        Assert.False(RemovedConversations.StillGone([claude with { HistoryDirectory = lost.HistoryDirectory }], catalog)(lost));
        Assert.Empty(RemovedConversations.Remove(catalog, [new(lost.Key, now.UtcTicks)], [claude]).Deleted);
        Assert.NotNull(catalog.Get(lost.Key));
    }

    // --- what is run and detected here -----------------------------------------------------------------------------------------

    [Fact]
    public void OnlyThisPcsAgents_AreDetectedTurnedOnAndRunHere()
    {
        AgentDefinition agy = Agent("agy", @"C:\agy", enabled: null), there = Agent("agyubuntu1", "/home/me/.gemini", "agy", Ubuntu, enabled: null), moved = Agent("codex", "/home/me/.codex", host: Ubuntu, enabled: null);
        Assert.Equal([agy], LocalAgents.Of([there, moved, agy]));
        // Found on this PC's PATH under its id, one on another host stays as it was.
        var decided = BuiltInAgents.Decide([there, moved, agy], _ => true)!;
        Assert.Equal([null, null, true], decided.Select(agent => agent.Enabled));
        Assert.Null(BuiltInAgents.Decide([there, moved], _ => true));
        // The first agy defined and on is the distribution's: never the one whose program is run here.
        Assert.Null(LocalAgents.Of([there with { Enabled = true }]).FirstOrDefault(agent => agent.ToolId == "agy"));
        Assert.Equal(agy, LocalAgents.For([there with { Enabled = true }, agy], "agy"));
    }

    [Fact]
    public void APlansAgent_IsTheOneThatRuns_AndItsHome()
    {
        AgentDefinition builtIn = Agent("codex", @"C:\Users\me\.codex"), work = Agent("codexwork1", @"D:\work\.codex", "codex"), twin = Agent("codextwin1", "c:/users/ME/.codex/", "codex"), there = Agent("codexubuntu1", "/home/me/.codex", "codex", Ubuntu);
        AgentDefinition[] agents = [there, work, builtIn, twin];
        Assert.Equal(builtIn, LocalAgents.For(agents, "codex"));
        Assert.Equal(builtIn, LocalAgents.For(agents, "codex", [Pane("claude", @"C:\Users\me\.claude")]));
        Assert.Equal(work, LocalAgents.For(agents, "codex", [In(work)]));
        Assert.Equal(work, LocalAgents.For(agents, "codex", [In(work), In(twin)]));
        Assert.Equal(builtIn, LocalAgents.For(agents, "codex", [In(work), In(builtIn)]));
        Assert.Equal(builtIn, LocalAgents.For(agents, "codex", [In(there)]));
        Assert.Equal(work, LocalAgents.For([there, work], "codex"));
        Assert.Null(LocalAgents.For([there], "codex", [In(there)]));

        // Resumed from the home it was saved with, a pane is read there, whatever Settings names now.
        var before = In(builtIn) with { HistoryDirectory = @"D:\before\.codex" };
        Assert.Equal(@"D:\before\.codex", LocalAgents.For(agents, "codex", [before])!.HistoryDirectory);
        Assert.Equal(@"D:\before\.codex", LocalAgents.For(agents, "codex", [In(work), before])!.HistoryDirectory);
        Assert.Equal(builtIn, LocalAgents.For(agents, "codex", [before, In(builtIn)]));

        Assert.True(LocalAgents.ShareHome(builtIn, twin));
        Assert.False(LocalAgents.ShareHome(builtIn, work));
        Assert.False(LocalAgents.ShareHome(there, there));
        Assert.False(LocalAgents.ShareHome(builtIn, builtIn with { Id = "claude", Tool = "claude" }));
    }

    private static SavedPane Pane(string agentId, string home, HostTarget? host = null) => new("p", agentId, "T", @"C:\Work", home, First, Host: host);
    private static SavedPane In(AgentDefinition agent) => Pane(agent.Id, agent.HistoryDirectory, agent.Host);

    [Fact]
    public void APane_IsReadThroughItsOwnHome()
    {
        AgentDefinition codex = Agent("codex", @"C:\Users\me\.codex"), there = Agent("codexubuntu1", "/home/me/.codex", "codex", Ubuntu);
        AgentDefinition[] agents = [there, codex];
        Assert.Equal(codex, LocalAgents.InPane(agents, In(codex)));
        Assert.Equal(codex with { HistoryDirectory = @"D:\old\.codex" }, LocalAgents.InPane(agents, Pane("codex", @"D:\old\.codex")));
        Assert.Equal(codex, LocalAgents.InPane(agents, Pane("codex", "")));
        // No home here: on another host by the pane or the agent, malformed, or of an agent that is not defined.
        Assert.Null(LocalAgents.InPane(agents, Pane("codex", @"C:\Users\me\.codex", Ubuntu)));
        Assert.Null(LocalAgents.InPane(agents, Pane("codexubuntu1", @"C:\Users\me\.codex")));
        Assert.Null(LocalAgents.InPane(agents, Pane("codex", "wsl:%ZZ:/home/me/.codex")));
        Assert.Null(LocalAgents.InPane(agents, Pane("codex", "/home/me/.codex")));
        Assert.Null(LocalAgents.InPane(agents, Pane("other", @"C:\Users\me\.codex")));
    }

    [Fact]
    public void OneSessionId_InTwoHomes_IsTwoSessions()
    {
        AgentDefinition codex = Agent("codex", @"C:\Users\me\.codex"), work = Agent("codexwork1", @"D:\work\.codex", "codex");
        Assert.NotEqual(LocalAgents.SessionKey(codex, First), LocalAgents.SessionKey(work, First));
        // One agent resumed from two homes too; and the same home, however it is written, is one.
        Assert.NotEqual(LocalAgents.SessionKey(codex, First), LocalAgents.SessionKey(codex with { HistoryDirectory = @"D:\old\.codex" }, First));
        Assert.NotEqual(LocalAgents.SessionKey(codex, First), LocalAgents.SessionKey(codex, Second));
        Assert.Equal(LocalAgents.SessionKey(codex, First), LocalAgents.SessionKey(work with { HistoryDirectory = "c:/users/ME/.codex/" }, First));
        Assert.NotEqual(LocalAgents.HomeKey(codex), LocalAgents.HomeKey(Agent("opencode", codex.HistoryDirectory)));
    }

    [Theory]
    [InlineData(@"C:\Users\me\.claude", true)]
    [InlineData(@"\\server\share\.claude", true)]
    [InlineData("wsl:%ZZ:/home/me/.claude", false)]
    [InlineData("wsl:Ubuntu:/home/me/.claude", false)]
    [InlineData("ssh:devbox:/home/me/.claude", false)]
    [InlineData(@"local:C:\Users\me\.claude", false)]
    [InlineData("/home/me/.claude", false)]
    [InlineData(".claude", false)]
    [InlineData(@"C:.claude", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAFullPathHere_IsAHome_AndNoAgentStartsWithAnother(string? home, bool valid)
    {
        Assert.Equal(valid, WindowsFolders.IsHome(home));
        if (valid || home is null) return;
        foreach (var tool in new[] { "claude", "codex", "grok", "agy", "opencode" })
        {
            var agent = Agent(tool, home);
            Assert.Throws<InvalidDataException>(() => AgentLaunchBuilder.HistoryVariable(agent));
            Assert.Throws<InvalidDataException>(() => AgentLaunchBuilder.Build("pwsh.exe", agent, _root, newSessionId: tool == "grok" ? First : null));
        }
    }

    [Fact]
    public void AHomeThatIsNoneHere_IsNeverTakenForAMissingSession()
    {
        // The transcript is there to read, under the path the catalog has, so only the home can hold the check back.
        var source = Path.Combine(_root, First + ".jsonl");
        File.WriteAllText(source, JsonSerializer.Serialize(new { type = "user", sessionId = First, message = new { role = "user", content = "cobalt" } }) + "\n");
        Conversation Entry(string tool, string home) => new(tool, First, "Cobalt", _root, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, source, home, "");
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(Agent("claude", _root), Entry("claude", _root), First));
        // Missing would let a new session start in its place, under the same home.
        foreach (var home in new[] { "wsl:%ZZ:/home/me", "wsl:Ubuntu:/home/me", "ssh:devbox:/home/me", "local:C:\\Work", "/home/me/.claude", ".claude", "C:.claude", "" })
            foreach (var tool in new[] { "claude", "codex", "grok", "agy", "opencode" })
            {
                Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Agent(tool, home), null, First));
                Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Agent(tool, home), Entry(tool, _root), First));
                Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Agent(tool, _root), Entry(tool, home), First));
            }
        Assert.Throws<InvalidOperationException>(() => AgentLaunchBuilder.HistoryVariable(Agent("claude", _root, host: Ubuntu)));
    }

    // --- authorization ---------------------------------------------------------------------------------------------------------

    private static TeamCaller On(HostTarget host) => new("lead", "claude", IsChild: false, DirectOn: true) { Host = host };

    private sealed class OneFolder(HostTarget host, string folder) : IHostRuntime
    {
        public HostTarget Host => host;
        public string? FullPath(string? path) => HostPath.NormalizePosix(path);
        public HostFolder Look(string path) => path == folder ? HostFolder.Found : HostFolder.Missing;
        public string? Resolve(string path) => path == folder ? path : null;
        public string UserHome => "/home/me";
        public string TempFolder => "/tmp";
    }

    [Fact]
    public void EveryCallOnASubAgent_NeedsItsHostTurnedOn()
    {
        Func<bool, TeamCaller, ChildFacts?, TeamDecision>[] rules = [TeamPolicy.Send, TeamPolicy.Observe, TeamPolicy.EndTurn, TeamPolicy.Close];
        foreach (var rule in rules)
        {
            var child = new ChildFacts("child", "lead", ChildState.Idle, ChildControl.Lead, Ubuntu);
            Assert.Equal(TeamRefusal.HostNotAllowed, rule(true, On(Local), child).Reason);
            Assert.Equal(TeamRefusal.HostNotAllowed, rule(true, On(Ubuntu), child).Reason);
            Assert.True(rule(true, On(Local), child with { HostOn = true }).Allowed);
            // Turned on or not, one out of reach stays so; and this PC needs no turning on.
            Assert.Equal(TeamRefusal.HostNotAllowed, rule(true, On(Ubuntu), child with { Host = null, HostOn = true }).Reason);
            Assert.True(rule(true, On(Local), child with { Host = null }).Allowed);
        }
    }

    [Fact]
    public void ASubAgentsHost_IsSicTermsRecordOfIt_NeverTheNameGiven()
    {
        ChildFacts? Facts(HostTarget named, HostTarget? runsOn) => ChildFacts.Of(named, runsOn, "child", "lead", ChildState.Idle, ChildControl.Lead, hostOn: true);
        Assert.Equal(new ChildFacts("child", "lead", ChildState.Idle, ChildControl.Lead, Ubuntu, true), Facts(Ubuntu, Ubuntu));
        Assert.NotNull(Facts(Local, Local));
        // No record of the pane, or a record elsewhere: no such pane, on every host it is named with.
        foreach (var named in new[] { Local, Ubuntu, Devbox })
        {
            Assert.Null(Facts(named, null));
            Assert.Equal(TeamRefusal.UnknownPane, TeamPolicy.Close(true, On(named), Facts(named, null)).Reason);
        }
        Assert.Null(Facts(Local, Ubuntu));
        Assert.Null(Facts(Ubuntu, Local));
    }

    [Fact]
    public void ALaunch_IsAskedOfItsHostAgain_AsTheSpawnWas()
    {
        const string folder = "wsl:Ubuntu:/home/me/app";
        var runtime = new OneFolder(Ubuntu, "/home/me/app");
        Assert.True(TeamPolicy.Place(On(Local), Ubuntu, true, runtime, folder, [folder]).Allowed);
        Assert.Equal(TeamRefusal.HostNotAllowed, TeamPolicy.Place(On(Local), Ubuntu, false, runtime, folder, [folder]).Reason);
        Assert.Equal(TeamRefusal.HostNotAllowed, TeamPolicy.Place(On(HostTarget.Wsl("Debian")), Ubuntu, true, runtime, folder, [folder]).Reason);
        Assert.Equal(TeamRefusal.HostNotAllowed, TeamPolicy.Place(On(Local), Devbox, true, new OneFolder(Devbox, "/srv"), "ssh:devbox:/srv", ["ssh:devbox:/srv"]).Reason);
        Assert.Equal(TeamRefusal.Unavailable, TeamPolicy.Place(On(Local), Ubuntu, true, null, folder, [folder]).Reason);
        Assert.Equal(TeamRefusal.Unavailable, TeamPolicy.Place(On(Local), Ubuntu, true, LocalHostRuntime.Instance, folder, [folder]).Reason);
        Assert.Equal(TeamRefusal.FolderNotAllowed, TeamPolicy.Place(On(Local), Ubuntu, true, runtime, _root, [_root]).Reason);
        Assert.True(TeamPolicy.Place(On(Local), null, false, null, _root, [_root]).Allowed);
        Assert.Equal(TeamRefusal.HostNotAllowed, TeamPolicy.Place(On(Ubuntu), null, true, null, _root, [_root]).Reason);
    }

    [Theory]
    [InlineData(" local:abc")]
    [InlineData("local:abc ")]
    [InlineData("abc\n")]
    [InlineData("\tabc")]
    [InlineData("abc\0")]
    [InlineData("local: abc")]
    [InlineData("local :abc")]
    [InlineData("wsl:Ubuntu:abc\r")]
    [InlineData("wsl:Ubuntu\u0001:abc")]
    [InlineData(" ")]
    public void PaneNames_AreTakenAsWritten_NotCleaned(string text)
    {
        Assert.False(TeamIds.TryParsePane(text, out string _, out _));
        Assert.False(TeamIds.TryParsePane(text, Ubuntu, out HostTarget _, out _));
    }

    // --- what a caller is told -------------------------------------------------------------------------------------------------

    [Fact]
    public void PlanNotes_AreForThisPcsCallers_OfThisPcsAgents()
    {
        AgentDefinition here = Agent("claude", @"C:\Users\me\.claude"), there = Agent("claudeubuntu1", "/home/me/.claude", "claude", Ubuntu);
        var scope = new TeamHostScope(Local, [here, there]);
        Assert.True(scope.SeesLimitsOf(here));
        Assert.True(scope.SeesLimitsOf(null));
        Assert.False(scope.SeesLimitsOf(there));
        foreach (var caller in new[] { Ubuntu, Devbox })
            foreach (var agent in new[] { here, there, null }) Assert.False(new TeamHostScope(caller, [here, there]).SeesLimitsOf(agent));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("abc", 0)]
    [InlineData("local:abc", 0)]
    [InlineData("wsl:Ubuntu:abc", 1)]
    [InlineData("ssh:devbox:abc", 1)]
    [InlineData("wsl:%ZZ:abc", 1)]
    [InlineData(" local:abc", 1)]
    public async Task SicsOwnReads_AreForThisPcsPanesAlone(string? pane, int exit)
    {
        foreach (var arguments in new string[][] { ["limits"], ["search", "cobalt"] })
        {
            var output = new StringWriter();
            var context = new SicContext(_root, null, pane, null, TextReader.Null, output, TextWriter.Null);
            Assert.Equal(exit, await SicCommands.RunAsync(arguments, context, "test"));
            Assert.Equal(exit != 0, output.ToString().Contains(TeamRefusal.HostNotAllowed, StringComparison.Ordinal));
            if (exit == 0) continue;
            await using var client = new SicCommands.LazyClient(context);
            Assert.Equal(TeamRefusal.HostNotAllowed, (await Assert.ThrowsAsync<TeamRefusal>(() => SicCommands.CallAsync(client, context, arguments[0], new JsonObject { ["query"] = "cobalt" }, default))).Reason);
        }
    }

    // --- the catalog's query ---------------------------------------------------------------------------------------------------

    private ConversationCatalog Catalog(params (string Agent, string Id, string Folder, string Home)[] items)
    {
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var now = DateTimeOffset.UtcNow;
        // Each newer than the one before it, so the first is the one a limit would lose.
        for (var index = 0; index < items.Length; index++)
            catalog.Upsert(new Conversation(items[index].Agent, items[index].Id, "Cobalt", items[index].Folder, now, now.AddMinutes(index), items[index].Home + "/a" + index, items[index].Home, "cobalt"));
        return catalog;
    }

    [Fact]
    public void Search_FindsADistributionsFolder_HoweverItsNameIsCased()
    {
        var catalog = Catalog(("a", First, "wsl:Ubuntu:/home/me/app", "wsl:Ubuntu:/home/me/.claude"), ("a", Second, "wsl:Ubuntu:/home/me2", "wsl:Ubuntu:/home/me/.claude"), ("a", Third, "wsl:Ubuntu:/home/Me", "wsl:Ubuntu:/home/me/.claude"));
        foreach (var scope in new[] { "wsl:Ubuntu:/home/me", "wsl:ubuntu:/home/me", "wsl:UBUNTU:/home/me/" })
            foreach (var limit in new[] { 1, 10 }) Assert.Equal(First, Assert.Single(catalog.Search("cobalt", limit: limit, folderScope: scope)).SessionId);
        Assert.Equal(3, catalog.Search("cobalt", folderScope: "wsl:ubuntu:/").Count);
        // A name beyond ASCII, which is kept escaped, is one in either case too.
        var (lower, upper) = (HostTarget.Wsl("élan"), HostTarget.Wsl("ÉLAN"));
        catalog.Upsert(new Conversation("b", First, "Beacon", lower + ":/srv/app", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "b", lower + ":/home", "beacon"));
        Assert.Single(catalog.Search("beacon", limit: 1, folderScope: upper + ":/srv"));
        Assert.Single(catalog.Search("beacon", limit: 1, scope: new TeamHostScope(upper, [Agent("b", "/home", "claude", upper)])));
        // A scope that is no folder at all holds nothing, rather than everything.
        Assert.Empty(catalog.Search("cobalt", folderScope: "wsl:%ZZ:/home/me"));
    }

    [Fact]
    public void Search_KeepsSshAliasesApartByCase_UnderALimit()
    {
        var catalog = Catalog(("a", First, "ssh:devbox:/srv/app", "ssh:devbox:/home/me"), ("a", Second, "ssh:DevBox:/srv/app", "ssh:DevBox:/home/me"), ("a", Third, "ssh:devbox:/srv/App", "ssh:DEVBOX:/home/me"));
        // The newer rows of the other aliases take no place in the limit of one.
        var scope = new TeamHostScope(Devbox, [Agent("a", "/home/me", "claude", Devbox)]);
        Assert.Equal(First, Assert.Single(catalog.Search("cobalt", limit: 1, scope: scope)).SessionId);
        Assert.Equal(First, Assert.Single(catalog.Search("cobalt", limit: 1, folderScope: "ssh:devbox:/srv/app")).SessionId);
        Assert.Equal(First, Assert.Single(catalog.Search("cobalt", limit: 1, folderScope: "ssh:devbox:/srv/app", scope: scope)).SessionId);
    }

    [Fact]
    public void Search_CountsAFolderNamesCharactersAsTheDatabaseDoes()
    {
        // One character to the database, two UTF-16 units to .NET.
        var catalog = Catalog(("a", First, @"C:\Work\🚀 launch\app", @"C:\Home"), ("a", Second, "wsl:Ubuntu:/home/🚀 launch/app", "wsl:Ubuntu:/home/me"), ("a", Third, @"C:\Work\🚀 launched", @"C:\Home"));
        Assert.Equal(First, Assert.Single(catalog.Search("cobalt", folderScope: @"c:\work\🚀 LAUNCH")).SessionId);
        Assert.Equal(First, Assert.Single(catalog.Search("cobalt", folderScope: "C:/Work/🚀 launch/app/")).SessionId);
        Assert.Equal(Second, Assert.Single(catalog.Search("cobalt", folderScope: "wsl:Ubuntu:/home/🚀 launch")).SessionId);
    }

    // --- Windows' file calls ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(@"C:\Work", true, true)]
    [InlineData(@"\\server\share\app", true, true)]
    [InlineData(@"\\wsl.localhostess\share", true, true)]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me", true, false)]
    [InlineData(@"\\WSL$\Ubuntu\home\me", true, false)]
    [InlineData("//wsl.localhost/Ubuntu", true, false)]
    [InlineData(@"\\wsl$", true, false)]
    [InlineData(@"\\?\UNC\wsl.localhost\Ubuntu\home", true, false)]
    [InlineData(@"\\.\UNC\wsl$\Ubuntu", true, false)]
    [InlineData("wsl:Ubuntu:/home/me", false, false)]
    [InlineData("ssh:devbox:/srv", false, false)]
    [InlineData("wsl:%ZZ:/home/me", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void Windows_IsAskedOnlyOfItsOwnFolders(string? folder, bool opens, bool probes)
    {
        Assert.Equal(opens, WindowsFolders.CanOpen(folder));
        Assert.Equal(probes, WindowsFolders.CanProbe(folder));
        if (!probes) Assert.False(WindowsFolders.Exists(folder));
    }

    [Fact]
    public void AutoPins_LookAtNoFolderOfAnotherHost()
    {
        Assert.True(WindowsFolders.Exists(_root));
        var now = DateTimeOffset.Now;
        string[] used = [@"\\wsl.localhost\Ubuntu\home\me\app", @"\\wsl$\Ubuntu\home\me\old", "wsl:Ubuntu:/home/me/app", "ssh:devbox:/srv/app", "wsl:%ZZ:/home/me/app", @"C:\Work\app"];
        var looked = new List<string>();
        var ranked = AutoPins.Rank(used.SelectMany(folder => Enumerable.Repeat(((string?)folder, now), AutoPins.MinConversations)), now);
        Assert.Equal([@"C:\Work\app"], AutoPins.Choose(ranked, [], [], @"C:\Users\me", folder => { looked.Add(folder); return true; }));
        Assert.Equal([@"C:\Work\app"], looked);
        // A folder listed there already stays listed.
        Assert.Equal(["wsl:Ubuntu:/home/me/app"], PinnedFolders.Clean(["wsl:Ubuntu:/home/me/app"]));
    }

    [Fact]
    public void Scans_OfAnotherHostsAgent_LookAtNothingHere()
    {
        // The home is there under the same path on this PC, with a transcript in it, so a scan that looked would find it and call it complete.
        var project = Path.Combine(_root, "projects", "p");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, First + ".jsonl"), JsonSerializer.Serialize(new { type = "user", sessionId = First, cwd = _root, message = new { role = "user", content = "cobalt" } }) + "\n");
        var at = DateTimeOffset.UtcNow;
        var day = Path.Combine(_root, "sessions", at.LocalDateTime.ToString("yyyy"), at.LocalDateTime.ToString("MM"), at.LocalDateTime.ToString("dd"));
        Directory.CreateDirectory(day);
        var rollout = Path.Combine(day, "rollout-" + at.LocalDateTime.ToString("yyyy-MM-ddTHH-mm-ss") + "-" + First + ".jsonl");
        File.WriteAllText(rollout, JsonSerializer.Serialize(new { timestamp = at.ToString("o"), type = "session_meta", payload = new { id = First, timestamp = at.ToString("o"), cwd = _root } }) + "\n");
        Directory.CreateDirectory(Path.Combine(_root, "brain"));
        File.WriteAllText(Path.Combine(_root, AgyHistoryReader.HistoryFile), "");

        AgentDefinition Here(string tool) => Agent(tool, _root);
        AgentDefinition There(string tool) => Agent(tool + "ubuntu1", _root, tool, Ubuntu);
        Assert.True(TranscriptScan.Scan(Here("claude")).IsComplete);
        Assert.True(TranscriptScan.Scan(Here("codex")).IsComplete);
        Assert.True(AgyHistoryReader.Scan(Here("agy")).IsComplete);
        Assert.Equal(First, Assert.Single(CodexSessions.FindCreated(Here("codex"), _root, at.AddSeconds(-1), null, out var complete)).SessionId);
        Assert.True(complete);

        foreach (var scan in new[] { TranscriptScan.Scan(There("claude")), TranscriptScan.Scan(There("codex")), AgyHistoryReader.Scan(There("agy")), GrokHistoryReader.Scan(There("grok")), OpenCodeHistoryReader.Scan(There("opencode")) })
        {
            Assert.Equal(ScanCompleteness.Unavailable, scan.Completeness);
            Assert.Contains("wsl:Ubuntu", scan.Reason);
            // Nothing is told gone by it.
            Assert.True(scan.Holds(Second, null));
        }
        Assert.Empty(CodexSessions.FindCreated(There("codex"), _root, at.AddSeconds(-1), null, out complete));
        Assert.False(complete);
        Assert.Null(CodexSessions.ReadHeader(There("codex"), rollout));
        foreach (var (tool, path) in new[] { ("claude", Path.Combine(project, First + ".jsonl")), ("codex", rollout) })
        {
            Assert.Equal(First, TranscriptReader.ReadSessionId(Here(tool), path));
            Assert.NotNull(TranscriptReader.ReadJsonLines(Here(tool), path));
            Assert.NotNull(TranscriptReader.ReadMetadata(Here(tool), path));
            // Held open by another program, or not there at all, it is all one: no file is opened.
            using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            foreach (var asked in new[] { path, path + ".missing" })
            {
                Assert.Null(TranscriptReader.ReadSessionId(There(tool), asked));
                Assert.Null(TranscriptReader.ReadJsonLines(There(tool), asked));
                Assert.Null(TranscriptReader.ReadMetadata(There(tool), asked));
            }
        }
        Assert.Empty(AgyHistoryReader.FindCreated(There("agy"), _root, at.AddSeconds(-1), null, out complete));
        Assert.False(complete);
        Assert.Equal(ResumeVerdict.Unavailable, GrokHistoryReader.Check(There("grok"), First));
        Assert.Contains("wsl:Ubuntu", Assert.Single(GrokHistoryReader.Read(There("grok"), _ => null).Unavailable));
    }

    // --- keys kept as they are -------------------------------------------------------------------------------------------------

    [Fact]
    public void Folds_AndTheListsFolder_KeepAnotherHostsCaseAndSpaces()
    {
        var folds = SectionFolds.Clean([" root:C:\\Work ", "ROOT:c:\\work", "root:wsl:Ubuntu:/a", "root:wsl:Ubuntu:/A", "root:wsl:Ubuntu:/a ", "folder:ssh:devbox:/srv/x "]);
        Assert.Equal(["root:C:\\Work", "root:wsl:Ubuntu:/a", "root:wsl:Ubuntu:/A", "root:wsl:Ubuntu:/a ", "folder:ssh:devbox:/srv/x "], folds);
        var opened = SectionFolds.With(folds, "root:wsl:ubuntu:/a", fold: false);
        Assert.DoesNotContain("root:wsl:Ubuntu:/a", opened);
        Assert.Contains("root:wsl:Ubuntu:/a ", opened);
        Assert.Contains("root:wsl:Ubuntu:/A", opened);

        Assert.Equal("wsl:Ubuntu:/home/me/a ", ConversationCatalog.ScopeFolder("wsl:Ubuntu:/home/me/a "));
        Assert.Equal("wsl:Ubuntu:/home/me/A", ConversationCatalog.ScopeFolder("wsl:Ubuntu:/home/me/A/"));
        Assert.Equal(@"C:\Work", ConversationCatalog.ScopeFolder(@" C:\Work\ "));
        Assert.Null(ConversationCatalog.ScopeFolder("  "));
    }

    [Fact]
    public void AnIcon_IsTheToolsOwnFile_WhateverTheAgentsId()
    {
        const string exe = @"C:\Program Files\Claude\claude.exe";
        var source = AgentIcons.Source(Agent("claude", _root), exe, path => path == exe);
        Assert.Equal(new AgentIconSource(exe), source);
        Assert.Equal(source, AgentIcons.Source(Agent("claudework1", _root, "claude"), exe, path => path == exe));
    }
}
