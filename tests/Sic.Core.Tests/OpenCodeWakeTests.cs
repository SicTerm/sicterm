using System.IO.Pipes;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// An OpenCode lead's wake by SicTerm's plugin (<see cref="OpenCodeWake"/>, <see cref="OpenCodeLink"/>): the config layer that names it, what holds a
/// wake, what becomes of one, and that nothing of it reads as the user's. The plugin itself is tested in tests/opencode/server.test.mjs.
/// </summary>
public sealed class OpenCodeWakeTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);
    private const int Pid = 4242;
    private const string First = "ses_d7f933f01ffex2a4FLV4XmTJn9", Second = "ses_d7f933f01ffex2a4FLV4XmTJn0", Link = "0123456789abcdef", Other = "fedcba9876543210";

    private readonly string _root = Directory.CreateTempSubdirectory("sic-opencode-wake-").FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_root, recursive: true); }

    private static OpenCodeReport Report(OpenCodeTurn turn = OpenCodeTurn.Idle, string link = Link, string? session = First, bool asking = false, OpenCodeSupport support = OpenCodeSupport.Ok,
        string? error = null, (string, OpenCodeOutcome)? wake = null, int process = Pid) => new(link, process, support, session, turn, error, asking, wake);

    /// <summary>When a link gives a wake up here, for what comes of that. A test that has more to do before it than the PC may get to in time has its link do so <see cref="Late"/>, or <see cref="Never"/>.</summary>
    private static readonly TimeSpan Within = TimeSpan.FromMilliseconds(150), Late = TimeSpan.FromSeconds(3), Never = Timeout.InfiniteTimeSpan;
    /// <summary>How long what has to come is waited for. Only a failure takes it.</summary>
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(60);
    private DateTimeOffset _now = T0;

    /// <summary>The link of a launch, with both processes the pane's own.</summary>
    private OpenCodeLink Launched(Func<string, string?>? provider = null, TimeSpan? within = null)
    {
        var link = new OpenCodeLink(T0, provider, () => _now, within ?? Within);
        foreach (var own in new[] { Link, Other }) link.Prove(own, Pid, true);
        return link;
    }

    /// <summary>A lead's plugin that is connected and at rest.</summary>
    private (OpenCodeLink Link, OpenCodeWaiter Waiter) Rested(TimeSpan? within = null)
    {
        var link = Launched(within: within);
        Assert.True(link.Report(Report()));
        return (link, link.Wait(Link, Pid)!);
    }

    private static (Task<string?> Sent, List<WakeState> Told) Send(OpenCodeLink link)
    {
        var told = new List<WakeState>();
        return (link.WakeAsync(new(WakeMessage.NewId()), () => true, told.Add), told);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var since = System.Diagnostics.Stopwatch.StartNew(); !done() && since.Elapsed < Soon;) await Task.Delay(10);
        Assert.True(done());
    }

    private static async Task<OpenCodeNotice?> Given(OpenCodeWaiter waiter) => await waiter.Answer.WaitAsync(Soon);

    private static string PluginSource([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "Sic.App", "Assets", "opencode"));

    // ---- Whose sub-agent it is after a restart ----

    /// <summary>A lead that was resumed as the window sees it: its sub-agent's record names <see cref="First"/>, and the user sent it a line at T0 + 10 s.</summary>
    private RejoinDecision AfterTheUsersLine(OpenCodeLink link, string? resumed = First)
    {
        var record = SavedTeamTests.Record(new("codex", "codex", "codex", [], @"C:\h\codex"), TeamProfiles.Defaults().First(item => item.Agent == "codex"), @"C:\work");
        var team = record with
        {
            Lead = new("opencode", First, @"C:\h\opencode"), Child = record.Child with { SessionId = SavedTeamTests.Session }, LastTurn = 1, Turns = [new(1, TurnStatus.Working, "m4n5pq", T0)]
        };
        var lead = new RejoinPane(team.LeadPaneId, team.Lead with { SessionId = resumed }, Running: true, link.Tells, link.Tells ? link.SessionSince(T0.AddSeconds(10)) : null, Typed: true);
        return TeamRejoin.Conversations(team, new(team.PaneId, team.Child, Running: true, Tells: false), [lead]);
    }

    [Fact]
    public void TheUsersFirstMessageAfterARestart_KeepsTheSubAgent()
    {
        var link = Launched();
        _now = T0.AddSeconds(3);
        // Before its plugin has connected, and before the message has come to it, it is not known, which is no reason to part.
        Assert.Equal(RejoinVerdict.Wait, AfterTheUsersLine(link).Verdict);
        Assert.True(link.Report(Report()));
        Assert.True(link.Tells);
        Assert.Equal(RejoinVerdict.Wait, AfterTheUsersLine(link).Verdict);
        _now = T0.AddSeconds(10.1);
        Assert.True(link.Report(Report(OpenCodeTurn.Working)));
        Assert.Equal(RejoinVerdict.Join, AfterTheUsersLine(link).Verdict);
    }

    [Fact]
    public void AMessageInAnotherSession_EndsIt()
    {
        var link = Launched();
        Assert.True(link.Report(Report()));
        _now = T0.AddSeconds(10.1);
        Assert.True(link.Report(Report(OpenCodeTurn.Working, session: Second)));
        Assert.Equal((RejoinVerdict.Not, "its lead is in another conversation"), (AfterTheUsersLine(link).Verdict, AfterTheUsersLine(link).Reason));
        // Nor does its word join a sub-agent of a conversation that the pane is not linked to.
        Assert.True(link.Report(Report(OpenCodeTurn.Working)));
        Assert.Equal(RejoinVerdict.Wait, AfterTheUsersLine(link, resumed: Second).Verdict);
    }

    /// <summary>The user went from <see cref="First"/>, which the pane is linked to, to <see cref="Second"/>, and started a sub-agent there: its record names the session its results wake.</summary>
    [Fact]
    public void TheRecordNamesTheSessionThePluginTold_AndNotTheOneThePaneWasStartedWith()
    {
        var linked = new SavedConversation("opencode", First, @"C:\h\opencode");
        var link = Launched();
        Assert.True(link.Report(Report(OpenCodeTurn.Working, session: Second)));
        var owner = linked.Told(link, link.Conversation);
        Assert.Equal(linked with { SessionId = Second }, owner);
        // After a restart with the first one resumed, it is not joined to that; in its own it is.
        var agent = new AgentDefinition("codex", "codex", "codex", [], @"C:\h\codex");
        var record = SavedTeamTests.Record(agent, TeamProfiles.Defaults().First(item => item.Agent == "codex"), @"C:\work");
        RejoinVerdict In(SavedConversation of, string now)
        {
            var team = record with { Lead = of, Child = record.Child with { SessionId = SavedTeamTests.Session }, LastTurn = 1, Turns = [new(1, TurnStatus.Working, "m4n5pq", T0)] };
            return TeamRejoin.Conversations(team, new(team.PaneId, team.Child, Running: true, Tells: false), [new(team.LeadPaneId, linked with { SessionId = now }, Running: true, Tells: true, now)]).Verdict;
        }
        Assert.Equal(RejoinVerdict.Not, In(owner, First));
        Assert.Equal(RejoinVerdict.Join, In(owner, Second));
        // Not known, as before its plugin has named one and after it has gone, it is saved as that, and joined to none.
        var unknown = linked.Told(Launched(), Launched().Conversation);
        Assert.Null(unknown.SessionId);
        Assert.Equal(RejoinVerdict.Not, In(unknown, First));
        Assert.Null(linked.Told(link, "not a session").SessionId);
        // A lead without the plugin has its pane's link alone, and so has one of another agent.
        var without = Launched();
        without.Without = OpenCodeWake.FilesMissing;
        Assert.Equal(linked, linked.Told(without, null));
        Assert.Equal(linked, linked.Told(null, Second));
    }

    [Fact]
    public void AnOpenCodeThatIsNotThePanesOwn_JoinsNothing()
    {
        var link = new OpenCodeLink(T0, null, () => _now, Within);
        link.Prove(Link, Pid, false);
        _now = T0.AddSeconds(10.1);
        Assert.False(link.Report(Report(OpenCodeTurn.Working)));
        Assert.Null(link.Session);
        Assert.Equal(RejoinVerdict.Wait, AfterTheUsersLine(link).Verdict);
        // One nothing was found of yet is none either.
        Assert.False(link.Report(Report(OpenCodeTurn.Working, Other)));
        Assert.Null(link.SessionSince(null));
    }

    [Fact]
    public void WithoutThePluginsWord_WhatWasTypedCounts()
    {
        var never = Launched();
        _now = T0 + OpenCodeWake.ConnectsWithin;
        var without = Launched();
        without.Without = OpenCodeWake.FilesMissing;
        var old = Launched();
        Assert.True(old.Report(Report(support: OpenCodeSupport.Unsupported)));
        foreach (var link in new[] { never, without, old })
        {
            Assert.False(link.Tells);
            Assert.Equal((RejoinVerdict.Not, TeamRejoin.LeadUsed), (AfterTheUsersLine(link).Verdict, AfterTheUsersLine(link).Reason));
        }
    }

    /// <summary>A lead whose plugin named its session, with the user's line at T0 + 10 s in it, and then went.</summary>
    [Fact]
    public void AfterThePluginHasGone_TheLeadsConversationIsNotKnown_UntilItIsNamedAgain()
    {
        var link = Launched();
        _now = T0.AddSeconds(11);
        Assert.True(link.Report(Report()));
        var waiter = link.Wait(Link, Pid)!;
        Assert.Equal(RejoinVerdict.Join, AfterTheUsersLine(link).Verdict);
        Assert.True(link.Gone(waiter));
        // However long: neither the session it was in, nor what was typed, says where it is now.
        foreach (var later in new[] { TimeSpan.Zero, OpenCodeWake.ConnectsWithin, TimeSpan.FromHours(1) })
        {
            _now += later;
            Assert.True(link.Tells);
            Assert.Null(link.SessionSince(T0.AddSeconds(10)));
            Assert.Null(link.SessionSince(null));
            Assert.Equal(RejoinVerdict.Wait, AfterTheUsersLine(link).Verdict);
        }
        // Back with no session, or as one that hears nothing, it names none.
        Assert.True(link.Report(Report(session: null)));
        Assert.Equal((true, null), (link.Tells, link.SessionSince(null)));
        Assert.True(link.Report(Report(support: OpenCodeSupport.Unsupported)));
        Assert.Equal((true, null), (link.Tells, link.SessionSince(null)));
        Assert.True(link.Report(Report()));
        Assert.Equal(First, link.SessionSince(T0.AddSeconds(10)));
        Assert.Equal(RejoinVerdict.Join, AfterTheUsersLine(link).Verdict);
        // A new line of the user's: not known again, until it is named after that.
        Assert.Null(link.SessionSince(_now.AddSeconds(1)));
        _now = _now.AddSeconds(2);
        Assert.True(link.Report(Report(session: Second)));
        Assert.Equal(RejoinVerdict.Not, AfterTheUsersLine(link).Verdict);
    }

    [Fact]
    public async Task ThePluginThatGoesRightAfterAWake_LeavesTheConversationUnknownToo()
    {
        var (link, waiter) = Rested();
        _ = Send(link);
        await Given(waiter);
        // Between a wake and the plugin's next call it is still there.
        Assert.Equal(First, link.SessionSince(null));
        _now = _now.AddMinutes(1);
        Assert.Null(link.SessionSince(null));
        Assert.NotNull(link.Wait(Link, Pid));
        Assert.Equal(First, link.SessionSince(null));
    }

    /// <summary>What ls says of the lead: why it cannot be woken once its turn is over, or null.</summary>
    private static string? Ls(OpenCodeLink link, WakeHold? hold) => TeamWake.HoldsAfterTurn(new WakeFacts
    {
        DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true, Carrier = hold
    }.In(link.Conversation, new(), []), new(), T0)?.Reason;

    [Fact]
    public async Task InAnOrdinaryTurn_LsPromisesTheWake_FromTheUsersMessageOn()
    {
        var (link, _) = Rested();
        // The user's line, of which SicTerm hears before the plugin does; a line that is no prompt, of which the plugin never tells, is the same.
        _now = T0.AddSeconds(20);
        var submitted = _now;
        Assert.Null(link.SessionSince(submitted));
        Assert.Equal((First, null), (link.Conversation, Ls(link, await link.HoldsAsync(default))));
        _now = T0.AddSeconds(21);
        link.Report(Report(OpenCodeTurn.Working));
        Assert.Equal((First, null), (link.Conversation, Ls(link, await link.HoldsAsync(default))));
        // A subagent of OpenCode's own, whose prompt is looked up just as ls comes: the answer waits for that.
        link.Report(Report(OpenCodeTurn.Working, session: null) with { Looking = true });
        Assert.Null(link.Conversation);
        var asked = link.HoldsAsync(default);
        // On this thread: the look is waited for 2 seconds, and a turn on the shared ones may take as long to come.
        Thread.Sleep(120);
        Assert.False(asked.IsCompleted);
        link.Report(Report(OpenCodeTurn.Working));
        Assert.Equal(WakeReason.Working, (await asked.WaitAsync(Soon))?.Reason);
        Assert.Equal((First, null), (link.Conversation, Ls(link, await asked)));
    }

    [Fact]
    public async Task ALookThatDoesNotEnd_IsNotWaitedForWithoutEnd_AndLsSaysThatTheSessionIsNotKnown()
    {
        var (link, _) = Rested();
        link.Report(Report(OpenCodeTurn.Working, session: null) with { Looking = true });
        Assert.Equal(WakeReason.UnverifiedSession, Ls(link, await link.HoldsAsync(default).WaitAsync(Soon)));
    }

    [Fact]
    public void WhatIsStartedWhileThePluginIsGone_BelongsToTheSessionItNamesNext_AndNotToTheOneBefore()
    {
        var (link, waiter) = Rested();
        link.Report(Report(OpenCodeTurn.Working));
        Assert.True(link.Gone(waiter));
        Assert.Null(link.Conversation);
        var startedIn = link.Conversation;
        link.Report(Report(OpenCodeTurn.Working, session: Second));
        link.Wait(Link, Pid);
        startedIn = TeamWake.StartedIn(startedIn, link.Conversation, T0, sameLaunch: true, rests: false, overAt: null, submittedAt: null);
        Assert.Equal(Second, startedIn);
        // Nor does one that hears nothing any more tell where the lead is.
        link.Report(Report(support: OpenCodeSupport.Unsupported));
        Assert.Null(link.Conversation);
    }

    // ---- The launch ----

    [Fact]
    public void WithPlugin_AddsItLast_AndKeepsWhatTheUserHas()
    {
        var layer = TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe", """{"theme":{"name":"aura"},"plugins":["mine","-theirs",{"package":"C:/x","options":{"a":1}}]}""");
        var content = JsonNode.Parse(OpenCodeWake.WithPlugin(layer, PluginSource()).Content)!;
        var plugins = content["plugins"]!.AsArray();
        Assert.Equal(["mine", "-theirs"], plugins.Take(2).Select(item => (string?)item));
        Assert.Equal("C:/x", (string?)plugins[2]!["package"]);
        Assert.Equal(PluginSource(), (string?)plugins[3]!["package"]);
        Assert.Equal(4, plugins.Count);
        Assert.Equal("aura", (string?)content["theme"]!["name"]);
        Assert.NotNull(content["mcp"]!["servers"]![TeamLaunch.ServerName]);
        // A layer inherited from another lead's pane has SicTerm's entry: OpenCode refuses one plugin twice.
        var again = JsonNode.Parse(OpenCodeWake.WithPlugin(content.ToJsonString().Replace(System.Text.Json.JsonEncodedText.Encode(PluginSource()).ToString(), "C:/old/opencode"), PluginSource()).Content)!;
        Assert.True(JsonNode.DeepEquals(content, again));
        // Neither the pane's token nor its pipe is in it.
        Assert.DoesNotContain(TeamVariables.Token, plugins[3]!.ToJsonString());
    }

    [Fact]
    public void WithPlugin_WithNoPluginThere_LeavesTheLaunchAsItWas()
    {
        var layer = TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe");
        Assert.Equal(new(layer, OpenCodeWake.FilesMissing), OpenCodeWake.WithPlugin(layer, Path.Combine(_root, "missing")));
        // What cannot be read stays the user's, and the wakes say why there are none.
        foreach (var odd in new[] { "not json", """{"plugins":"mine"}""", """{"theme":{file:theme.json}}""" })
        {
            var without = OpenCodeWake.WithPlugin(TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe", odd), PluginSource());
            Assert.Equal(OpenCodeWake.LayerUnread, without.Without);
            var (link, _) = Rested();
            link.Without = without.Without;
            Assert.Equal(new(OpenCodeWake.LayerUnread), link.Holds());
        }
        Assert.Null(OpenCodeWake.WithPlugin(layer, PluginSource()).Without);
    }

    [Fact]
    public void WithPlugin_KeepsTheFolderLoaded_UnlessTheUserSaysForHowLong()
    {
        JsonNode? Timeout(string? existing, bool set = false) =>
            JsonNode.Parse(OpenCodeWake.WithPlugin(TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe", existing), PluginSource(), idleTimeoutSet: set).Content)!["experimental"]?["location_idle_timeout"];
        Assert.Equal(false, (bool?)Timeout(null));
        Assert.Equal(false, (bool?)Timeout("""{"experimental":{"todo":true}}"""));
        Assert.Equal("2 hours", (string?)Timeout("""{"experimental":{"location_idle_timeout":"2 hours"}}"""));
        Assert.Null(Timeout(null, set: true));
        // For a lead alone.
        Assert.DoesNotContain("experimental", TeamLaunch.OpenCodeConfigContent(@"C:\sic.exe"));
    }

    [Theory]
    [InlineData("config/opencode/opencode.jsonc", """{ "experimental": { /* x */ "location_idle_timeout": "2 hours", } }""", true)]
    [InlineData("config/opencode/opencode.json", """{"experimental":{"todo":true}} // location_idle_timeout""", false)]
    [InlineData("config/opencode/opencode.json", """{"experimental":{"location_idle_timeout":{file:x}}}""", true)]
    [InlineData("named.json", """{"experimental":{"location_idle_timeout":false}}""", true)]
    [InlineData("work/opencode.json", """{"experimental":{"location_idle_timeout":"4 hours"}}""", true)]
    [InlineData("work/deep/.opencode/opencode.jsonc", """{"experimental":{"location_idle_timeout":"4 hours"}}""", true)]
    [InlineData("other/opencode.json", """{"experimental":{"location_idle_timeout":"4 hours"}}""", false)]
    public void IdleTimeoutSet_LooksInEveryFileOpenCodeReads(string file, string text, bool set)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "work", "deep")).FullName;
        string? Variable(string name) => name switch { "XDG_CONFIG_HOME" => Path.Combine(_root, "config"), "OPENCODE_CONFIG" => Path.Combine(_root, "named.json"), _ => null };
        Assert.False(OpenCodeWake.IdleTimeoutSet(folder, Variable, _root));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, file))!);
        File.WriteAllText(Path.Combine(_root, file), text);
        Assert.Equal(set, OpenCodeWake.IdleTimeoutSet(folder, Variable, _root));
    }

    [Fact]
    public void WithPlugin_NamesTheSessionTheLeadIsStartedWith()
    {
        JsonNode Options(string? session) => JsonNode.Parse(OpenCodeWake.WithPlugin("{}", PluginSource(), session).Content)!["plugins"]![0]!["options"]!;
        Assert.Equal(First, (string?)Options(First)["session"]);
        Assert.Null(Options(null)["session"]);
        Assert.Null(Options("the newest one")["session"]);
    }

    [Fact]
    public void ThePluginSpeaksWhatSicTermDoes()
    {
        var source = File.ReadAllText(Path.Combine(PluginSource(), "server.js"));
        foreach (var word in new[] { OpenCodeWake.State, OpenCodeWake.Wait, OpenCodeWake.Send, TeamVariables.Pipe, TeamVariables.Pane, TeamVariables.Token, "protocol: " + TeamProtocol.Version }) Assert.Contains(word, source);
        // The words are those every agent's lead is woken with.
        foreach (var pressed in new[] { false, true })
        {
            var text = new WakeMessage("|", pressed).Text;
            var start = pressed ? WakeMessage.Clicked : WakeMessage.Ready;
            Assert.StartsWith(start, text);
            Assert.Contains('"' + start + '"', source);
            foreach (var sentence in text[start.Length..^2].Split(". ", StringSplitOptions.RemoveEmptyEntries)) Assert.Contains(sentence.Trim(), source);
        }
        Assert.Contains("[abcdefghjkmnpqrstuvwxyz23456789]{12}", source);
        Assert.DoesNotMatch(@"console\.|process\.env\[|writeFile", source);
    }

    // ---- What the plugin says ----

    [Fact]
    public void Read_TakesOnlyWhatThePluginReports()
    {
        JsonObject Said(string turn = "idle", string? session = First, string link = Link) =>
            new() { ["link"] = link, ["support"] = "ok", ["session"] = session, ["turn"] = turn, ["error"] = null, ["asking"] = false };
        Assert.Equal(Report(), OpenCodeWake.Read(Said(), Pid));
        Assert.Equal(OpenCodeTurn.Stopped, OpenCodeWake.Read(Said("stopped"), Pid)!.Turn);
        Assert.Null(OpenCodeWake.Read(Said(session: "the newest one"), Pid)!.Session);
        Assert.Null(OpenCodeWake.Read(Said(session: null), Pid)!.Session);
        Assert.Null(OpenCodeWake.Read(Said("resting"), Pid));
        Assert.Null(OpenCodeWake.Read(Said("7"), Pid));
        Assert.Null(OpenCodeWake.Read(Said(link: "me"), Pid));
        Assert.Null(OpenCodeWake.Read([], Pid));
        // Whose it is, Windows says and not the plugin.
        Assert.False(OpenCodeWake.Read(Said(), Pid)!.Looking);
        var looks = Said(session: null);
        looks["looking"] = true;
        Assert.True(OpenCodeWake.Read(looks, Pid)!.Looking);
        var claimed = Said();
        claimed["process"] = 1;
        Assert.Equal(Pid, OpenCodeWake.Read(claimed, Pid)!.Process);
        var id = WakeMessage.NewId();
        var taken = Said();
        taken["wake"] = new JsonObject { ["id"] = id, ["outcome"] = "taken" };
        Assert.Equal((id, OpenCodeOutcome.Taken), OpenCodeWake.Read(taken, Pid)!.Wake);
        taken["wake"]!["id"] = "msg_mine";
        Assert.Null(OpenCodeWake.Read(taken, Pid)!.Wake);
        var failed = Said("error");
        failed["error"] = "words with spaces";
        Assert.Null(OpenCodeWake.Read(failed, Pid)!.Error);
        failed["support"] = "unsupported";
        Assert.Equal(OpenCodeSupport.Unsupported, OpenCodeWake.Read(failed, Pid)!.Support);
        failed["support"] = "unloaded";
        Assert.Equal(OpenCodeSupport.Unloaded, OpenCodeWake.Read(failed, Pid)!.Support);
    }

    [Theory]
    [InlineData(OpenCodeTurn.Working, WakeReason.Working)]
    [InlineData(OpenCodeTurn.Stopped, WakeReason.Stopped)]
    [InlineData(OpenCodeTurn.Undone, OpenCodeWake.Undone)]
    [InlineData(OpenCodeTurn.Error, WakeReason.LeadError)]
    [InlineData(OpenCodeTurn.Unknown, OpenCodeWake.TurnUnknown)]
    [InlineData(OpenCodeTurn.Idle, null)]
    public async Task Holds_UnlessTheLastTurnEndedByItself_AndTheUsersClickGoesOverAStopAlone(OpenCodeTurn turn, string? reason)
    {
        foreach (var pressed in new[] { false, true })
        {
            var (link, waiter) = Rested();
            link.Report(Report(turn));
            var hold = await link.HoldsAsync(default);
            Assert.Equal(reason, hold?.Reason);
            Assert.Equal(turn == OpenCodeTurn.Stopped, hold?.Caution == true);
            var goes = reason is null || pressed && turn == OpenCodeTurn.Stopped;
            var sent = link.WakeAsync(new(WakeMessage.NewId(), pressed), () => true, _ => { });
            Assert.Equal(goes, waiter.Answer.IsCompleted);
            if (goes) Assert.Equal(pressed, (await Given(waiter))!.Pressed);
            else Assert.Equal(WakeReason.EvidenceChanged, await sent);
        }
    }

    [Fact]
    public void Holds_WhileAsked_AtAUsageLimit_WithNoPromptYet_AndWhereOpenCodeLacksTheCall()
    {
        var (link, _) = Rested();
        string? After(OpenCodeReport report) { link.Report(report); return link.Holds()?.Reason; }
        Assert.Equal(WakeReason.Blocked, After(Report(asking: true)));
        Assert.Equal(WakeReason.LeadQuota, After(Report(OpenCodeTurn.Error, error: "provider.quota")));
        // Not for sure any more is not the same as none yet.
        Assert.Equal(WakeReason.UnverifiedSession, After(Report(session: null)));
        var fresh = Launched();
        fresh.Report(Report(session: null));
        fresh.Wait(Link, Pid);
        Assert.Equal(OpenCodeWake.NoPrompt, fresh.Holds()?.Reason);
        // What lasts comes before what the lead, asking in its own turn, leaves aside.
        Assert.Equal(OpenCodeWake.Unsupported, After(Report(OpenCodeTurn.Working, support: OpenCodeSupport.Unsupported)));
        Assert.Null(After(Report()));
        foreach (var reason in new[] { OpenCodeWake.NoPrompt, OpenCodeWake.Unsupported, OpenCodeWake.PluginMissing, OpenCodeWake.PluginPending, OpenCodeWake.Unloaded, OpenCodeWake.LayerUnread, OpenCodeWake.FilesMissing,
            OpenCodeWake.Undone, OpenCodeWake.TurnUnknown, OpenCodeWake.Unanswered })
        {
            Assert.Equal(reason, WakeReason.Words(reason));
            Assert.DoesNotMatch(@"(?i)\byou(r)?\b", reason);
        }
    }

    [Fact]
    public async Task Holds_WithNoPluginConnected_FirstAsPending()
    {
        var link = Launched();
        string? At(DateTimeOffset now) { _now = now; return link.Holds()?.Reason; }
        Assert.Equal(OpenCodeWake.PluginPending, At(T0.AddSeconds(5)));
        Assert.Equal(OpenCodeWake.PluginMissing, At(T0.AddMinutes(2)));
        Assert.Equal(WakeReason.EvidenceChanged, await link.WakeAsync(new(WakeMessage.NewId(), true), () => true, _ => { }));
        // A call without a report before it has no link.
        Assert.Null(link.Wait(Link, Pid));
        link.Report(Report());
        Assert.Equal(OpenCodeWake.PluginMissing, link.Holds()?.Reason);
        var waiter = link.Wait(Link, Pid)!;
        Assert.Null(link.Holds());
        // OpenCode crashed, or its connection ended: pending again, then missing.
        _now = T0.AddMinutes(3);
        Assert.True(link.Gone(waiter));
        Assert.False(link.Gone(waiter));
        Assert.Equal(OpenCodeWake.PluginPending, At(T0.AddMinutes(3).AddSeconds(1)));
        Assert.Equal(OpenCodeWake.PluginMissing, At(T0.AddMinutes(5)));
    }

    [Fact]
    public void WhenOpenCodeHasUnloadedTheFolder_TheHoldSaysSo_UntilItIsLoadedAgain()
    {
        var (link, waiter) = Rested();
        link.Report(Report(support: OpenCodeSupport.Unloaded));
        Assert.Equal(OpenCodeWake.Unloaded, link.Holds()?.Reason);
        link.Gone(waiter);
        _now = T0.AddHours(3);
        Assert.Equal(OpenCodeWake.Unloaded, link.Holds()?.Reason);
        link.Report(Report());
        link.Wait(Link, Pid);
        Assert.Null(link.Holds());
        // Exited since, there is nothing to load it.
        link.Report(Report(support: OpenCodeSupport.Unloaded));
        link.End();
        Assert.Equal(OpenCodeWake.PluginMissing, link.Holds()?.Reason);
    }

    [Fact]
    public void AnOpenCodeThePaneDoesNotRunItself_NeverHasTheLink()
    {
        var link = new OpenCodeLink(T0);
        // Not looked at yet, or shown to be started by a command of the lead's, though it is the first to come.
        Assert.False(link.Report(Report()));
        link.Prove(Link, Pid, false);
        Assert.False(link.Report(Report()));
        Assert.Null(link.Wait(Link, Pid));
        link.Prove(Other, Pid, true);
        Assert.True(link.Report(Report(link: Other)));
        var waiter = link.Wait(Other, Pid)!;
        // Nor while the lead's own is away for a moment, as right after a wake.
        link.Gone(waiter);
        Assert.False(link.Report(Report(session: Second)));
        Assert.Equal(First, link.Session);
    }

    /// <summary>Another process that says it is the lead's plugin, in the same words, is not: neither its reports nor its open call.</summary>
    [Fact]
    public async Task TheLinkIsOfOneProcess_WhateverAnotherSays()
    {
        var (link, waiter) = Rested();
        Assert.Null(link.Owns(Link, 999));
        Assert.False(link.Report(Report(session: Second, process: 999)));
        Assert.Null(link.Wait(Link, 999));
        Assert.False(waiter.Answer.IsCompleted);
        // Nor when it is one the pane runs as well, while the lead's is connected.
        link.Prove(Link, 999, true);
        Assert.False(link.Report(Report(session: Second, process: 999)));
        Assert.Null(link.Wait(Link, 999));
        Assert.Equal(First, link.Session);
        _ = Send(link);
        Assert.Equal(First, (await Given(waiter))!.Session);
    }

    [Theory]
    // pwsh 10 > opencode 20 > its server 21 > pwsh 30, a command's shell > opencode 40 > its server 41.
    [InlineData(20, true)]
    [InlineData(21, true)]
    [InlineData(40, false)]
    [InlineData(41, false)]
    // Of another pane, not running, and one whose parent has gone.
    [InlineData(60, false)]
    [InlineData(99, false)]
    [InlineData(70, false)]
    // By npm's script.
    [InlineData(81, true)]
    public void OnlyAProcessOfTheProgramThePaneRuns_IsItsOwn(int process, bool own)
    {
        var running = new Dictionary<int, (int, string)>
        {
            [1] = (0, "SicTerm.exe"), [10] = (1, "pwsh.exe"), [20] = (10, "opencode.exe"), [21] = (20, "opencode.exe"), [30] = (21, "pwsh.exe"), [40] = (30, "opencode.exe"), [41] = (40, "opencode.exe"),
            [50] = (1, "pwsh.exe"), [60] = (50, "opencode.exe"), [70] = (71, "opencode.exe"), [80] = (10, "cmd.exe"), [81] = (80, "opencode.exe")
        };
        Assert.Equal(own, PaneOrigin.RunsIn(10, process, id => running.TryGetValue(id, out var entry) ? entry : null));
        Assert.True(PaneOrigin.RunsIn(PaneParent(), Environment.ProcessId));
    }

    [Fact]
    public void WhenTheUserStoppedAndWrote_IsTakenInMilliseconds_AndNothingElse()
    {
        static LeadUser Of(JsonNode? stopped, JsonNode? wrote) => OpenCodeWake.Read(new()
        {
            ["link"] = Link, ["support"] = "ok", ["session"] = First, ["turn"] = "idle", ["asking"] = false, ["stopped"] = stopped, ["wrote"] = wrote
        }, Pid)!.User;
        Assert.Equal(new LeadUser(T0, T0.AddSeconds(-1)), Of(T0.ToUnixTimeMilliseconds(), T0.AddSeconds(-1).ToUnixTimeMilliseconds()));
        Assert.Equal(default, Of(null, "yesterday"));
        Assert.Equal(default, Of(-5, long.MaxValue));
    }

    /// <summary>The process that started this one.</summary>
    private static int PaneParent() => PaneOrigin.Snapshot()[Environment.ProcessId].Parent;

    [Fact]
    public async Task AfterNew_WithNothingWritten_TheSessionLeftIsNotWoken()
    {
        var (link, _) = Rested();
        // A session with no name yet, and then its name.
        link.Titled("OpenCode");
        Assert.Equal(First, link.Conversation);
        link.Titled("OC | Review the parser");
        Assert.Equal(First, link.Conversation);
        link.Titled("OpenCode");
        Assert.Null(link.Conversation);
        Assert.Equal(WakeReason.EvidenceChanged, await link.WakeAsync(new(WakeMessage.NewId()), () => true, _ => { }));
        // Back in it.
        link.Titled("OC | Review the parser");
        Assert.Equal(First, link.Conversation);
        link.Titled("OpenCode");
        // Written in the new one, which has no name yet.
        link.Report(Report(session: Second));
        Assert.Equal(Second, link.Conversation);
        // Another name may be a new one of the same session: no sign for sure.
        link.Titled("OC | Something else");
        Assert.Equal(Second, link.Conversation);
        link.End();
        Assert.Null(link.Conversation);
    }

    [Fact]
    public async Task TheConnectedProcessKeepsTheLink_UntilItsConnectionEnds()
    {
        var (link, waiter) = Rested();
        Assert.False(link.Report(Report(link: Other, session: Second)));
        Assert.Null(link.Wait(Other, Pid));
        Assert.False(waiter.Answer.IsCompleted);
        link.Gone(waiter);
        Assert.True(link.Report(Report(link: Other, session: Second)));
        Assert.Null(link.Wait(Link, Pid));
        var next = link.Wait(Other, Pid)!;
        _ = Send(link);
        Assert.Equal(Second, (await Given(next))!.Session);
        // Closed, or exited.
        var (closing, open) = Rested();
        closing.End();
        Assert.Null(await Given(open));
        _now = T0.AddHours(1);
        Assert.Equal(OpenCodeWake.PluginMissing, closing.Holds()?.Reason);
    }

    [Fact]
    public async Task ThePlanIsThatOfTheSessionsProvider_ReadForAWakeThatMayGo()
    {
        var (provider, asked) = ((string?)"anthropic", new List<string>());
        var link = Launched(session => { asked.Add(session); return provider; });
        link.Report(Report(OpenCodeTurn.Working));
        link.Wait(Link, Pid);
        // ls asks in a turn, whether one may go after it.
        Assert.Equal(WakeReason.Working, (await link.HoldsAsync(default))?.Reason);
        Assert.Equal([First], asked);
        Assert.Equal("anthropic", TeamBudget.ModelProvider(link.Model));
        link.Report(Report());
        Assert.Null(await link.HoldsAsync(default));
        Assert.Equal([First, First], asked);
        Assert.Equal("anthropic", TeamBudget.ModelProvider(link.Model));
        provider = null;
        Assert.Null(await link.HoldsAsync(default));
        Assert.Null(link.Model);
        // A turn that began as it was read.
        var moved = Launched(_ => { return "openai"; });
        moved.Report(Report());
        moved.Wait(Link, Pid);
        var asking = moved.HoldsAsync(default);
        moved.Report(Report(OpenCodeTurn.Working));
        Assert.Contains((await asking)?.Reason, new[] { null, WakeReason.Working });
        Assert.Equal(WakeReason.Working, moved.Holds()?.Reason);
    }

    /// <summary>What ls says in the first turn of another session: of that one's plan alone, and that it is not known where it is not.</summary>
    [Fact]
    public async Task InAnotherSession_ThePlanOfTheOneBeforePromisesNoWake()
    {
        var providers = new Dictionary<string, string?> { [First] = "openrouter", [Second] = null };
        var link = Launched(providers.GetValueOrDefault);
        var lead = new LeadWake(new WakeLedger());
        // Both plans here are at their budget or have no reading; that of the first session is neither.
        var readings = new Dictionary<string, LimitReading> { ["claude"] = new(new LimitWindow(90, T0.AddHours(2), TimeSpan.FromHours(5)), null, T0) };
        Task<WakeBudget> Read() => Task.FromResult(TeamBudget.Evaluate("opencode", link.Model, new Dictionary<string, int> { ["claude"] = 80, ["chatgpt"] = 80 }, readings, null, T0));
        link.Report(Report());
        link.Wait(Link, Pid);
        Assert.Null(await lead.AskAsync(link, default, Read));
        Assert.Equal(WakeBudget.Ok, lead.Budget);
        // At once, before anything is read of the new one.
        link.Report(Report(OpenCodeTurn.Working, session: Second));
        Assert.Null(link.Model);
        Assert.Equal(WakeReason.Working, (await lead.AskAsync(link, default, Read))?.Reason);
        Assert.Equal(WakeBudget.Unknown, lead.Budget);
        providers[Second] = "anthropic";
        await lead.AskAsync(link, default, Read);
        Assert.Equal(WakeBudget.Reached, lead.Budget);
        // Back in the first one, that one's again; and none while no session is named.
        link.Report(Report(OpenCodeTurn.Working));
        await lead.AskAsync(link, default, Read);
        Assert.Equal(WakeBudget.Ok, lead.Budget);
        link.Report(Report(OpenCodeTurn.Working, session: null));
        await lead.AskAsync(link, default, Read);
        Assert.Equal(WakeBudget.Unknown, lead.Budget);
    }

    [Theory]
    [InlineData("anthropic/", WakeBudget.Reached)]
    // Neither budget is of these: they hold no wake, though one is reached and the other's plan has no reading.
    [InlineData("opencode/", WakeBudget.Ok)]
    [InlineData("openrouter/", WakeBudget.Ok)]
    [InlineData("openai/", WakeBudget.Unknown)]
    [InlineData(null, WakeBudget.Unknown)]
    public void ABudgetHoldsOnlyTheSessionsThatDrawOnItsPlan(string? model, WakeBudget budget)
    {
        var readings = new Dictionary<string, LimitReading> { ["claude"] = new(new LimitWindow(90, T0.AddHours(2), TimeSpan.FromHours(5)), null, T0) };
        Assert.Equal(budget, TeamBudget.Evaluate("opencode", model, new Dictionary<string, int> { ["claude"] = 80, ["chatgpt"] = 80 }, readings, null, T0));
    }

    /// <summary>ls, in the lead's turn: with a budget set and a provider that is not known it promises no wake and says why. Without a budget nothing depends on the provider.</summary>
    [Theory]
    [InlineData(null, 80, "the lead's plan budget could not be read")]
    [InlineData(null, 0, null)]
    [InlineData("anthropic", 80, "the lead's plan is at its budget")]
    [InlineData("openrouter", 80, null)]
    public async Task InLs_AProviderThatIsNotKnown_HoldsOnlyALeadWithABudget(string? provider, int budget, string? whyNot)
    {
        var link = Launched(_ => provider);
        var lead = new LeadWake(new());
        var readings = new Dictionary<string, LimitReading> { ["claude"] = new(new LimitWindow(90, T0.AddHours(2), TimeSpan.FromHours(5)), null, T0) };
        link.Report(Report(OpenCodeTurn.Working));
        link.Wait(Link, Pid);
        var hold = await lead.AskAsync(link, default, () => Task.FromResult(TeamBudget.Evaluate("opencode", link.Model, TeamBudget.Clean(new Dictionary<string, int> { ["claude"] = budget }), readings, null, T0)));
        Assert.Equal(WakeReason.Working, hold?.Reason);
        var facts = new WakeFacts { DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true, Carrier = hold, Budget = lead.Budget }.In(link.Conversation, lead.Ledger, []);
        var said = new WakeStatus(true, TeamWake.HoldsAfterTurn(facts, lead.Ledger, T0)?.Words, 40).Json();
        Assert.Equal((whyNot is null, whyNot), ((bool)said["available"]!, (string?)said["why_not"]));
    }

    // ---- The wake ----

    [Fact]
    public async Task AWake_IsGivenToTheSessionOfTheLastPrompt_WithTheIdAndNoWords()
    {
        var (link, waiter) = Rested();
        link.Report(Report(session: Second));
        var wake = new WakeMessage(WakeMessage.NewId());
        _ = link.WakeAsync(wake, () => true, _ => { });
        var notice = (await Given(waiter))!;
        Assert.Equal(new(Second, wake.Id, false), notice);
        Assert.Equal(["session", "id", "pressed"], OpenCodeWake.Answer(notice)["wake"]!.AsObject().Select(pair => pair.Key));
        Assert.Empty(OpenCodeWake.Answer(null));
    }

    [Fact]
    public async Task AWake_ThatNoLongerRestsOnWhatItWasDecidedFrom_IsNotSent()
    {
        var (link, waiter) = Rested();
        Assert.Equal(WakeReason.EvidenceChanged, await link.WakeAsync(new(WakeMessage.NewId()), () => false, _ => Assert.Fail("told of")));
        Assert.False(waiter.Answer.IsCompleted);
        Assert.Null(link.Holds());
    }

    /// <summary>The plugin asks right before it adds the notice. What the wake was decided from may have changed since it was handed over.</summary>
    [Fact]
    public async Task ThePluginMaySend_OnlyWhileTheWakeStands()
    {
        // No time ends these: each is ended here, whatever became of it.
        var handed = new List<(OpenCodeLink Link, string Id, Task<string?> Sent)>();
        async Task<(OpenCodeLink Link, string Id, Task<string?> Sent, List<WakeState> Told)> Handed(Func<bool> still)
        {
            var (link, waiter) = Rested(Never);
            var told = new List<WakeState>();
            var id = WakeMessage.NewId();
            var sent = link.WakeAsync(new(id), still, told.Add);
            handed.Add((link, id, sent));
            Assert.Equal(id, (await Given(waiter))!.Id);
            Assert.True(link.Report(Report(wake: (id, OpenCodeOutcome.Received))));
            Assert.NotNull(link.Wait(Link, Pid));
            return (link, id, sent, told);
        }
        try
        {
            var direct = true;
            var (link, id, sent, told) = await Handed(() => direct);
            Assert.True(link.MaySend(Link, Pid, id));
            // Another process, another link or another wake has no say in it.
            Assert.False(link.MaySend(Link, Pid + 1, id));
            Assert.False(link.MaySend(Other, Pid, id));
            Assert.False(link.MaySend(Link, Pid, WakeMessage.NewId()));
            // Direct is turned off.
            direct = false;
            Assert.False(link.MaySend(Link, Pid, id));
            link.Report(Report(wake: (id, OpenCodeOutcome.Refused)));
            Assert.Equal(WakeReason.EvidenceChanged, await sent.WaitAsync(Soon));
            Assert.Empty(told);
            direct = true;
            Assert.False(link.MaySend(Link, Pid, id));
            // The user went on to another session, by its prompt or by the title of the pane alone.
            (link, id, _, _) = await Handed(() => true);
            link.Report(Report(session: Second, wake: (id, OpenCodeOutcome.Received)));
            Assert.False(link.MaySend(Link, Pid, id));
            (link, id, _, _) = await Handed(() => true);
            link.Titled("OC | Work");
            Assert.True(link.MaySend(Link, Pid, id));
            link.Titled("OpenCode");
            Assert.False(link.MaySend(Link, Pid, id));
        }
        finally
        {
            foreach (var (left, wake, _) in handed) left.Report(Report(wake: (wake, OpenCodeOutcome.Refused)));
            await Task.WhenAll(handed.Select(one => one.Sent)).WaitAsync(Soon);
        }
    }

    /// <summary>Direct goes off while the plugin looks at the session: the results are free at once, and not only by its answer. Told that it may, it has it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TakenBack_AWakeThePluginDidNotAskFor_IsFreeAtOnce(bool asked)
    {
        // By its time it would be free as well: that never comes here, so what frees it is the taking back alone.
        var (link, waiter) = Rested(Never);
        var told = new List<WakeState>();
        var sent = link.WakeAsync(new(WakeMessage.NewId()), () => true, told.Add);
        var id = (await Given(waiter))!.Id;
        link.Report(Report(wake: (id, OpenCodeOutcome.Received)));
        if (asked) Assert.True(link.MaySend(Link, Pid, id));
        link.TakeBack();
        // On again at once, it is still no for that one.
        Assert.Equal(asked, link.MaySend(Link, Pid, id));
        if (!asked) Assert.Equal(WakeReason.EvidenceChanged, await sent.WaitAsync(Soon));
        else
        {
            await Task.Delay(50);
            Assert.False(sent.IsCompleted);
            link.Report(Report(OpenCodeTurn.Working, wake: (id, OpenCodeOutcome.Taken)));
            Assert.Null(await sent.WaitAsync(Soon));
        }
        Assert.Equal(asked ? [WakeState.Taken] : [], told);
        // With nothing on its way there is nothing to take back.
        link.TakeBack();
        Launched().TakeBack();
    }

    [Fact]
    public async Task ATurnThatTakesTheWake_IsToldOnce()
    {
        var (link, waiter) = Rested(Late);
        var (sent, told) = Send(link);
        var id = (await Given(waiter))!.Id;
        link.Wait(Link, Pid);
        link.Report(Report(wake: (id, OpenCodeOutcome.Sent)));
        Assert.Null(await sent);
        // The word for another id says nothing of it.
        link.Report(Report(OpenCodeTurn.Working, wake: (WakeMessage.NewId(), OpenCodeOutcome.Taken)));
        Assert.Empty(told);
        link.Report(Report(OpenCodeTurn.Working, wake: (id, OpenCodeOutcome.Taken)));
        // Every later report says it again.
        link.Report(Report(wake: (id, OpenCodeOutcome.Taken)));
        // Past the time it would be given up at.
        await Task.Delay(Late + Within);
        Assert.Equal([WakeState.Taken], told);
        Assert.Null(link.Holds());
    }

    /// <summary>The plugin says at once that it has a wake. However long its look at the session takes then, no other is sent meanwhile.</summary>
    [Fact]
    public async Task AWakeThePluginStillLooksAt_IsNotTakenForLost()
    {
        foreach (var (outcome, unsent) in new[] { (OpenCodeOutcome.Sent, null), (OpenCodeOutcome.Refused, WakeReason.EvidenceChanged) })
        {
            var (link, waiter) = Rested();
            var (sent, told) = Send(link);
            var id = (await Given(waiter))!.Id;
            link.Wait(Link, Pid);
            link.Report(Report(wake: (id, OpenCodeOutcome.Received)));
            await Task.Delay(Within * 4);
            Assert.False(sent.IsCompleted);
            Assert.Empty(told);
            link.Report(Report(wake: (id, outcome)));
            Assert.Equal(unsent, await sent);
        }
        // Gone while it looked, it may have given it to OpenCode only where it had asked first.
        foreach (var asked in new[] { true, false })
        {
            var (left, open) = Rested();
            var (last, became) = Send(left);
            var lastId = (await Given(open))!.Id;
            left.Report(Report(wake: (lastId, OpenCodeOutcome.Received)));
            if (asked) Assert.True(left.MaySend(Link, Pid, lastId));
            Assert.Equal(asked ? null : WakeReason.EvidenceChanged, await last.WaitAsync(Soon));
            Assert.Equal(asked ? [WakeState.NotTaken] : [], became);
            Assert.False(left.MaySend(Link, Pid, lastId));
        }
    }

    /// <summary>Gives a wake that OpenCode takes in and begins no turn with, until its time is over.</summary>
    private static async Task<(string Id, List<WakeState> Told)> Untaken(OpenCodeLink link)
    {
        var waiter = link.Wait(Link, Pid)!;
        var (sent, told) = Send(link);
        var id = (await Given(waiter))!.Id;
        link.Report(Report(wake: (id, OpenCodeOutcome.Sent)));
        Assert.Null(await sent);
        await Until(() => told.Count > 0);
        Assert.Equal([WakeState.NotTaken], told);
        link.Wait(Link, Pid);
        return (id, told);
    }

    [Fact]
    public async Task AfterAWakeNotTaken_OneMoreMayGo_AndNoThirdUntilATurnRuns()
    {
        var (link, _) = Rested();
        await Untaken(link);
        Assert.Null(link.Holds());
        var (second, told) = await Untaken(link);
        Assert.Equal(new(WakeReason.NotTaken), link.Holds());
        link.Report(Report(OpenCodeTurn.Working, wake: (second, OpenCodeOutcome.Sent)));
        // Late, it is taken all the same.
        link.Report(Report(OpenCodeTurn.Working, wake: (second, OpenCodeOutcome.Taken)));
        Assert.Equal([WakeState.NotTaken, WakeState.Taken], told);
        link.Report(Report(wake: (second, OpenCodeOutcome.Taken)));
        Assert.Null(link.Holds());
        // Taken out of the queue by the user, it is not there either.
        await Untaken(link);
        var (last, _) = await Untaken(link);
        Assert.Equal(WakeReason.NotTaken, link.Holds()?.Reason);
        link.Report(Report(wake: (last, OpenCodeOutcome.Failed)));
        Assert.Null(link.Holds());
    }

    [Fact]
    public async Task AWakeQueuedBehindATurnTheUserStops_IsKeptBack()
    {
        var (link, waiter) = Rested();
        var (sent, told) = Send(link);
        var id = (await Given(waiter))!.Id;
        link.Wait(Link, Pid);
        link.Report(Report(OpenCodeTurn.Working, wake: (id, OpenCodeOutcome.Sent)));
        Assert.Empty(told);
        link.Report(Report(OpenCodeTurn.Stopped, wake: (id, OpenCodeOutcome.Sent)));
        Assert.Null(await sent);
        Assert.Equal([WakeState.Stopped], told);
        await Task.Delay(Within * 2);
        link.Report(Report(OpenCodeTurn.Working, wake: (id, OpenCodeOutcome.Taken)));
        Assert.Equal([WakeState.Stopped, WakeState.Taken], told);
        // One the user clicked for after a stop goes into a stopped session: that is no news of it.
        var (stopped, open) = Rested();
        stopped.Report(Report(OpenCodeTurn.Stopped));
        var clicked = new List<WakeState>();
        _ = stopped.WakeAsync(new(WakeMessage.NewId(), true), () => true, clicked.Add);
        id = (await Given(open))!.Id;
        stopped.Report(Report(OpenCodeTurn.Stopped, wake: (id, OpenCodeOutcome.Sent)));
        Assert.Empty(clicked);
    }

    [Fact]
    public async Task AWakeThatNeverArrived_WasNotSent()
    {
        var (link, waiter) = Rested();
        var (sent, told) = Send(link);
        await Given(waiter);
        // The connection broke as it was answered: the plugin is there again and knows nothing of it.
        link.Report(Report());
        link.Wait(Link, Pid);
        Assert.Equal(WakeReason.EvidenceChanged, await sent);
        Assert.Empty(told);
        Assert.Null(link.Holds());
        // Gone altogether before it asked whether it may send it, it did not, and may not from here on.
        waiter = link.Wait(Link, Pid)!;
        (sent, told) = Send(link);
        var id = (await Given(waiter))!.Id;
        Assert.Equal(WakeReason.EvidenceChanged, await sent);
        Assert.Empty(told);
        Assert.False(link.MaySend(Link, Pid, id));
        // Gone after it was told that it may, it may have.
        waiter = link.Wait(Link, Pid)!;
        (sent, told) = Send(link);
        Assert.True(link.MaySend(Link, Pid, (await Given(waiter))!.Id));
        Assert.Null(await sent);
        Assert.Equal([WakeState.NotTaken], told);
    }

    [Fact]
    public async Task AWakeThePluginDidNotGiveToOpenCode_WasNotSent_AndOneOpenCodeDidNotTakeWas()
    {
        async Task<(string? Unsent, List<WakeState> Told)> After(Func<string, OpenCodeReport> report)
        {
            var (link, waiter) = Rested();
            var (sent, told) = Send(link);
            link.Report(report((await Given(waiter))!.Id));
            var unsent = await sent;
            await Task.Delay(Within * 2);
            return (unsent, told);
        }
        foreach (var refused in new Func<string, OpenCodeReport>[]
        {
            id => Report(OpenCodeTurn.Working, wake: (id, OpenCodeOutcome.Refused)), id => Report(asking: true, wake: (id, OpenCodeOutcome.Refused)), id => Report(session: Second, wake: (id, OpenCodeOutcome.Refused)),
            // At rest again by its report, it was refused all the same.
            id => Report(wake: (id, OpenCodeOutcome.Refused))
        })
        {
            var (unsent, told) = await After(refused);
            Assert.Equal(WakeReason.EvidenceChanged, unsent);
            Assert.Empty(told);
        }
        var unanswered = await After(id => Report(wake: (id, OpenCodeOutcome.Unanswered)));
        Assert.Equal(OpenCodeWake.Unanswered, unanswered.Unsent);
        Assert.Empty(unanswered.Told);
        var failed = await After(id => Report(wake: (id, OpenCodeOutcome.Failed)));
        Assert.Null(failed.Unsent);
        Assert.Equal([WakeState.NotTaken], failed.Told);
    }

    // ---- OpenCode's history ----

    /// <summary>The same session as OpenCode 2.6.3 keeps it, with a wake and its turn after the user's or without.</summary>
    private AgentDefinition History(string name, bool woken)
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, name, "opencode")).FullName;
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(home, OpenCodeHistoryReader.DatabaseName));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $$$"""
            CREATE TABLE session_v2(id TEXT PRIMARY KEY,parent_id TEXT,directory TEXT NOT NULL,title TEXT,model TEXT,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,time_idle INTEGER,idle_outcome TEXT);
            CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,data TEXT NOT NULL);
            CREATE TABLE session_part(message_id TEXT NOT NULL,session_id TEXT NOT NULL,ordinal INTEGER NOT NULL,type TEXT NOT NULL,call_id TEXT,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,data TEXT NOT NULL,PRIMARY KEY(message_id,ordinal));
            INSERT INTO session_v2 VALUES('{{{First}}}',NULL,'C:/Work','Greeting','{"id":"gpt-6.1-sol","providerID":"openai"}',1797450940810,1797450945153,1797450945153,'succeeded');
            INSERT INTO session_message VALUES('msg_u1','{{{First}}}','user',1,1797450940957,1797450940957,'{"time":{"created":1797450940957},"text":"Have it reviewed."}');
            INSERT INTO session_message VALUES('msg_a1','{{{First}}}','assistant',2,1797450941006,1797450941006,'{"model":{"id":"gpt-6.1-sol","providerID":"openai"},"content":[],"finish":"stop"}');
            INSERT INTO session_part VALUES('msg_a1','{{{First}}}',0,'text',NULL,0,0,'{"type":"text","text":"A reviewer works on it."}');
            """ + (woken ? $$$"""
            INSERT INTO session_message VALUES('msg_sictermabcdefghjkmn','{{{First}}}','synthetic',3,1797450943006,1797450943006,'{"time":{"created":1797450943006},"text":"SicTerm host notification","description":"SicTerm: results of sub-agents are ready","metadata":{"source":"sicterm"}}');
            INSERT INTO session_message VALUES('msg_a2','{{{First}}}','assistant',4,1797450944006,1797450944006,'{"model":{"id":"gpt-6.1-sol","providerID":"openai"},"content":[],"finish":"stop"}');
            INSERT INTO session_part VALUES('msg_a2','{{{First}}}',0,'text',NULL,0,0,'{"type":"text","text":"The review found nothing."}');
            """ : "");
        command.ExecuteNonQuery();
        return new AgentDefinition("opencode", "OpenCode", "opencode", [], home);
    }

    [Fact]
    public void TheNoticeIsNoMessageOfTheUsers_InAnyReaderOfOpenCodesHistory()
    {
        var agent = History("woken", woken: true);
        var messages = TranscriptTail.Messages("opencode", new TranscriptSource(Path.Combine(agent.HistoryDirectory, OpenCodeHistoryReader.DatabaseName), First));
        Assert.Equal([("user", "Have it reviewed."), ("assistant", "A reviewer works on it."), ("assistant", "The review found nothing.")], messages.Select(message => (message.Role, message.Text)));
        Assert.Single(messages, message => message.StartsTurn);
        // Nor does it name the conversation, or stand among its words.
        var conversation = Assert.Single(OpenCodeHistoryReader.Read(agent));
        Assert.Contains("The review found nothing.", conversation.Body);
        Assert.DoesNotContain("notification", conversation.Body + conversation.Title);
        Assert.Equal(Assert.Single(OpenCodeHistoryReader.Read(History("alone", woken: false))).Title, conversation.Title);
    }
}
