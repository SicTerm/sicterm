using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// Which conversation a lead on another host is in. An approval holds for one conversation, so what matters is that no other is ever taken
/// for it: whatever is not certain is null, and the user is asked.
/// </summary>
[Collection(RealTimeLimits.Name)]
public sealed class HostLeadTests : IAsyncLifetime
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");
    private const string One = "01234567-89ab-4def-8123-456789abcdef", Two = "11234567-89ab-4def-8123-456789abcdef", Three = "21234567-89ab-4def-8123-456789abcdef";
    private static readonly AgentDefinition Codex = new("wcodex1", "Codex", "/usr/bin/codex", [], "/home/me/.codex", true, Tool: "codex", Host: Ubuntu);
    private const string Repo = "/home/me/repo";

    private readonly string _data = Path.Combine(Path.GetTempPath(), "sic-host-lead-" + Guid.NewGuid().ToString("N"));
    private readonly string _mark = TeamSkill.NewMark();
    /// <summary>When the lead was started; its sessions are timed from it.</summary>
    private readonly DateTimeOffset _from = DateTimeOffset.UtcNow.AddMinutes(-10);
    private FarHost _far = null!;

    public async Task InitializeAsync() => _far = await FarHost.StartAsync(Ubuntu);
    public async Task DisposeAsync()
    {
        await _far.DisposeAsync();
        if (Directory.Exists(_data)) Directory.Delete(_data, true);
    }

    // ---- Codex ----

    private static string World(string rules) => JsonSerializer.Serialize(new { type = "world_state", payload = new { full = true, state = new { agents_md = new { }, tools = new Dictionary<string, string> { ["mcp__sicterm"] = rules } } } });
    private static string Rules(string mark) => World(TeamSkill.Marked(TeamSkill.Text, mark)[..250]);
    private static string Message(string role, string text) => JsonSerializer.Serialize(new { type = "response_item", payload = new { type = "message", role, content = new[] { new { type = "input_text", text } } } });

    /// <summary>A rollout begun and last written so many seconds after the lead's start.</summary>
    private string Rollout(string id, int began, int written, string folder, params string[] lines)
    {
        var at = _from.AddSeconds(began);
        var path = $"/home/me/.codex/sessions/{at.UtcDateTime:yyyy/MM/dd}/rollout-{at.UtcDateTime:yyyy-MM-ddTHH-mm-ss}-{id}.jsonl";
        _far.Write(path, string.Join("\n", lines.Prepend(JsonSerializer.Serialize(new { type = "session_meta", payload = new { id, timestamp = at, cwd = folder } }))) + "\n");
        File.SetLastWriteTimeUtc(_far.File(path), _from.AddSeconds(written).UtcDateTime);
        return path;
    }

    private Task<LeadRollouts> AskAsync(params string[] others) => new HostHistory(_far).FindLeadAsync(Codex, Repo, _from, _mark, others.ToHashSet());

    /// <summary>A host whose clock is this PC's.</summary>
    private static readonly BridgeClockSample SameClock = new(0, 0);

    private static HostLead Lead(string tool, string? resumed = null) => new(tool, 400, "g1", default, resumed);

    private async Task<string?> CodexAsync(string? resumed = null, params string[] others) => LeadSession.OnHost(Lead("codex", resumed), null, await AskAsync(others));

    /// <summary>The same, the user's last line in the pane having been submitted so many seconds after its start.</summary>
    private async Task<string?> CodexAsync(int submitted, string? resumed = null, params string[] others) =>
        LeadSession.OnHost(Lead("codex", resumed) with { Since = _from.AddSeconds(submitted), Clock = SameClock }, null, await AskAsync(others));

    [Fact]
    public async Task Codex_IsInTheSessionThatCarriesItsLaunchsMark()
    {
        // Nothing yet: unknown, and an id SicTerm has does not stand in for it.
        _far.Write("/home/me/.codex/sessions/.keep", "");
        Assert.Null(await CodexAsync());
        Rollout(One, 5, 20, Repo, Rules(_mark));
        Assert.Equal(One, await CodexAsync());
        // Another lead's in the same folder, begun later: it is that pane's.
        Rollout(Two, 8, 15, Repo, Rules(TeamSkill.NewMark()));
        Assert.Equal(One, await CodexAsync());
        // Begun with /new, by its own mark; the one before it is not where the pane is.
        Rollout(Three, 30, 40, Repo, Rules(_mark));
        Assert.Equal(Three, await CodexAsync());
    }

    [Fact]
    public async Task Codex_AnotherPanesMark_IsNeverThisPanes()
    {
        Rollout(One, 5, 20, Repo, Rules(TeamSkill.NewMark()));
        Assert.Null(await CodexAsync());
        // Nor is it with the conversation the pane was started to resume, when it was written last: a /resume may have gone there.
        Rollout(Two, -5000, 10, Repo);
        Assert.Null(await CodexAsync(resumed: Two));
        Assert.Equal(Two, await CodexAsync(9, resumed: Two, others: One));
        Assert.Null(await CodexAsync(resumed: Two, others: One));
        // Nor with the one it was started to resume, while another pane has that too.
        Assert.Null(await CodexAsync(9, resumed: Two, others: [One, Two]));
    }

    [Fact]
    public async Task Codex_AnotherPanesSessionPickedUpInThePane_IsNotTakenForTheOneItLeft()
    {
        Rollout(One, 5, 20, Repo, Rules(_mark));
        // Linked to another pane, from before the start and in another folder, or begun since beside the lead's own.
        foreach (var (began, folder) in new[] { (-90_000, "/home/me/elsewhere"), (8, Repo) })
        {
            var path = Rollout(Two, began, 30, folder, Rules(TeamSkill.NewMark()));
            // The /resume, or the first line after it: nothing went to the lead's own since.
            Assert.Null(await CodexAsync(25, others: Two));
            Assert.Null(await CodexAsync(others: Two));
            // The user's last line went to the lead's own, so the other's words are the other pane's.
            Assert.Equal(One, await CodexAsync(15, others: Two));
            // By a clock that may be off by more than that, it is not certain.
            Assert.Null(LeadSession.OnHost(Lead("codex") with { Since = _from.AddSeconds(15), Clock = new(0, 20_000_000) }, null, await AskAsync(Two)));
            // Not written since the lead's own: no one is there.
            File.SetLastWriteTimeUtc(_far.File(path), _from.AddSeconds(10).UtcDateTime);
            Assert.Equal(One, await CodexAsync(25, others: Two));
            File.Delete(_far.File(path));
        }
        // No pane's own is not excused by it.
        Rollout(Two, -90_000, 30, Repo);
        Assert.Null(await CodexAsync(15));
    }

    [Fact]
    public async Task Codex_AMarkInWords_IsNoEvidence()
    {
        var quoted = "SicTerm team rules [" + _mark + "]. \"type\":\"world_state\"";
        Rollout(One, 5, 20, Repo, Message("user", quoted), Message("developer", quoted), Message("assistant", World(quoted)),
            JsonSerializer.Serialize(new { type = "response_item", payload = new { type = "custom_tool_call_output", output = Rules(_mark) } }));
        var asked = await AskAsync();
        Assert.True(asked.Complete);
        Assert.Equal(SessionEvidence.Unknown, Assert.Single(asked.Sessions).Evidence);
        Assert.Null(await CodexAsync());
        // Quoted in another lead's session, that one stays the other's.
        Rollout(One, 5, 20, Repo, Message("user", quoted), Rules(TeamSkill.NewMark()), Message("user", quoted));
        Assert.Equal(SessionEvidence.NotOurs, Assert.Single((await AskAsync()).Sessions).Evidence);
        // A record that has two, or a part of one, cannot tell.
        foreach (var rules in new[] { "[" + _mark + "] [" + TeamSkill.NewMark() + "]", "[" + _mark })
        {
            Rollout(One, 5, 20, Repo, World(rules));
            Assert.Null(await CodexAsync());
        }
    }

    [Fact]
    public async Task Codex_ANewerSessionThatCannotTell_LeavesItUnknown()
    {
        Rollout(One, 5, 20, Repo, Rules(_mark));
        Rollout(Two, 30, 40, Repo);
        Assert.Null(await CodexAsync());
        // Another pane's, or a sub-agent's, is left out by its id.
        Assert.Equal(One, await CodexAsync(15, others: Two));
        // Two of the lead's own, begun at one moment.
        Rollout(Two, 5, 40, Repo, Rules(_mark));
        Assert.Null(await CodexAsync());
    }

    [Fact]
    public async Task Codex_ASessionPickedUpAgainInThePane_IsNotTakenForTheOneItLeft()
    {
        Rollout(One, 5, 20, Repo, Rules(_mark));
        // Older than the start, in any folder, and written after the lead's own.
        var older = Rollout(Two, -90_000, 30, "/home/me/elsewhere", Rules(TeamSkill.NewMark()));
        Assert.Null(await CodexAsync());
        // Written before it, or not since the start: the lead's own is still the last.
        File.SetLastWriteTimeUtc(_far.File(older), _from.AddSeconds(10).UtcDateTime);
        Assert.Equal(One, await CodexAsync());
        File.SetLastWriteTimeUtc(_far.File(older), _from.AddSeconds(-3000).UtcDateTime);
        Assert.Equal(One, Assert.Single((await AskAsync()).Sessions).SessionId);
        // Back to the first after /new: the newest is the lead's own too, but not where it is.
        Rollout(Three, 25, 27, Repo, Rules(_mark));
        Assert.Equal(Three, await CodexAsync());
        Rollout(One, 5, 50, Repo, Rules(_mark));
        Assert.Null(await CodexAsync());
    }

    [Fact]
    public async Task Codex_AResumedSession_IsConfirmedOnceItIsWritten()
    {
        // As an earlier launch left it, under that launch's mark.
        var resumed = Rollout(One, -5000, -4000, Repo, Rules(TeamSkill.NewMark()));
        Assert.Null(await CodexAsync(resumed: One));
        File.SetLastWriteTimeUtc(_far.File(resumed), _from.AddSeconds(20).UtcDateTime);
        Assert.Equal(One, await CodexAsync(resumed: One));
        // The same trace without its launch having named it is a session someone else may be in.
        Assert.Null(await CodexAsync());
        Rollout(Two, 30, 40, Repo, Rules(_mark));
        Assert.Equal(Two, await CodexAsync(resumed: One));
    }

    [Fact]
    public async Task Codex_AnAnswerThatIsNotWhole_ConfirmsNothing()
    {
        // No history there at all.
        Assert.False((await AskAsync()).Complete);
        Rollout(One, 5, 20, Repo, Rules(_mark));
        Assert.Equal(One, await CodexAsync());
        // A rollout whose first line is still being written, wherever it is.
        foreach (var day in new[] { $"{_from.UtcDateTime:yyyy/MM/dd}", "2020/01/01" })
        {
            var partial = $"/home/me/.codex/sessions/{day}/rollout-{Two}.jsonl";
            _far.Write(partial, "{\"type\":\"session_me");
            Assert.Null(await CodexAsync());
            File.Delete(_far.File(partial));
        }
        Assert.Equal(One, await CodexAsync());
        _far.CutAfter = 60;
        Assert.Null(await CodexAsync());
        _far.CutAfter = null;
        // Answered over a connection since replaced, and none at all.
        _far.Current = false;
        Assert.Null(await CodexAsync());
        (_far.Current, _far.Live) = (true, false);
        Assert.Null(await CodexAsync());
        _far.Live = true;
        Assert.Null(LeadSession.OnHost(Lead("codex") with { Connection = null }, null, await AskAsync()));
        Assert.Null(LeadSession.OnHost(Lead("codex") with { Process = null }, null, await AskAsync()));
        Assert.Null(LeadSession.OnHost(Lead("codex"), null, null));
        // More than an answer holds.
        for (var i = 0; i < 101; i++) Rollout(Guid.NewGuid().ToString("D"), -5000 - i, 1, Repo);
        Assert.Null(await CodexAsync());
    }

    /// <summary>The two ends are of one version, or the bridge refuses; these are what a field one of them does not know comes to.</summary>
    [Fact]
    public async Task Codex_AHelperThatDoesNotKnowMarks_ConfirmsNothing()
    {
        Rollout(One, 5, 20, Repo, Rules(_mark));
        // An older helper reads the request without the mark, and its answer has no others in it.
        var line = BridgeLines.LineOf(new TranscriptRequest(TranscriptRequest.Created, new("wcodex1", "codex", "Codex", "/home/me/.codex"), Folder: Repo, From: _from, Mark: _mark));
        var older = JsonSerializer.Deserialize<TranscriptRequest>(line, JsonSerializerOptions.Web)! with { Mark = null };
        var answer = await new HostHistory(_far).ReadAsync(older, Ubuntu, CancellationToken.None);
        Assert.Equal((true, One, null), (answer.Complete, Assert.Single(answer.Conversations!).Session, answer.Conversations![0].Evidence));
        Assert.Null(answer.Others);
        Assert.False((await new HostHistory(new Saying(answer)).FindLeadAsync(Codex, Repo, _from, _mark)).Complete);
        // Of a newer one, a word unknown here is no evidence, and a session that cannot be kept is not passed over.
        var head = answer.Conversations[0];
        async Task<string?> SaidAsync(HistoryHead said) => LeadSession.OnHost(Lead("codex"), null, await new HostHistory(new Saying(new(Complete: true, Conversations: [said], Others: []))).FindLeadAsync(Codex, Repo, _from, _mark));
        Assert.Equal(One, await SaidAsync(head with { Evidence = "Ours" }));
        Assert.Null(await SaidAsync(head with { Evidence = "Surely" }));
        Assert.Null(await SaidAsync(head with { Evidence = "Ours", Source = "/etc/passwd" }));
        // Without a mark the answer is as it was: when it began, not when it was written.
        Assert.Equal(head.Started, head.Updated);
    }

    /// <summary>A host that gives one answer.</summary>
    private sealed class Saying(TranscriptAnswer answer) : IHostStreams
    {
        public HostStream? TryOpen(HostTarget host, string kind)
        {
            var (near, far) = Bridges.Duplex();
            _ = Task.Run(async () => { await using (far) { using var reader = new TeamLineReader(far); await reader.ReadLineAsync(CancellationToken.None); await BridgeLines.WriteAsync(far, answer, CancellationToken.None); } });
            return new(near, () => { }, () => { }, () => true);
        }
    }

    // ---- Claude Code ----

    private static string Input(string session, int? used = 40) =>
        JsonSerializer.Serialize(new { session_id = session, model = new { display_name = "Test" }, context_window = new { context_window_size = 200000, used_percentage = used, current_usage = (object?)null } });

    private static readonly BridgeOpen UnderAgent = new(BridgeKind.StatusLine, 1000, 420, Above: [410, 400, 300], Agent: 400);

    /// <summary>A pane's status lines as they come, on a clock of the test's.</summary>
    private sealed class Lines(string data)
    {
        public ManualTime Time { get; } = new();
        public HostReadings Readings => _readings ??= new(data, Time);
        private HostReadings? _readings;
        public int Shell = 400;

        /// <summary>The host's clock, by which the test began a day after the epoch.</summary>
        private readonly DateTimeOffset _there = DateTimeOffset.UnixEpoch.AddDays(1);
        private BridgeClockSample? _clock;
        private BridgeClockSample Clock => _clock ??= new((_there - Time.GetUtcNow()).Ticks / TimeSpan.TicksPerMicrosecond, 0);

        /// <summary>One line, said so many seconds after the test began by the host's clock.</summary>
        public HostReading? Say(string input, double at, string connection = "g1", int agent = 400, bool old = false)
        {
            _ = Clock;
            Time.Advance(TimeSpan.FromSeconds(1));
            var report = LinuxStatusLine.Report(input, "claude", "p1", _there.AddSeconds(at));
            return report is null ? null : Readings.Keep(Ubuntu, old ? report with { Session = null } : report, UnderAgent with { Above = [410, agent, Shell, 300], Agent = agent }, _ => Shell, connection);
        }

        public string? In(int process = 400, string? connection = "g1", DateTimeOffset since = default) => LeadSession.OnHost(new("claude", process, connection, since, Clock: Clock), Readings.SessionOf(Ubuntu, "p1"), null);
        public string? WithoutClock() => LeadSession.OnHost(new("claude", 400, "g1", default), Readings.SessionOf(Ubuntu, "p1"), null);
    }

    [Fact]
    public void Claude_ALineFromBeforeClear_HeldUpOnItsWay_ConfirmsNothing()
    {
        var lines = new Lines(_data);
        lines.Say(Input(One), 1);
        var conversation = new TeamConversation(One);
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), lines.In(), allowRest: true);
        // /clear half a second later; the first session's last word was said before it, and comes after it.
        var cleared = lines.Time.GetUtcNow().AddSeconds(0.5);
        lines.Say(Input(One), 1.2);
        Assert.True(lines.Time.GetUtcNow() > cleared);
        Assert.Null(lines.In(since: cleared));
        Assert.False(conversation.Holds(lines.In(since: cleared)));
        // The next session's word tells.
        lines.Say(Input(Two, used: null), 3);
        Assert.Equal(Two, lines.In(since: cleared));
        // How far the host's clock is off is not known.
        Assert.Null(lines.WithoutClock());
    }

    [Fact]
    public void Claude_ALineThatComesAfterALaterOne_DoesNotMoveThePaneBack()
    {
        var lines = new Lines(_data);
        Assert.True(lines.Say(Input(One), 1)!.IsPaneAgent);
        Assert.True(lines.Say(Input(Two), 5)!.IsPaneAgent);
        var late = lines.Say(Input(One, used: 41), 4)!;
        Assert.False(late.IsPaneAgent);
        // Its number is of its own session all the same.
        Assert.Equal((One, 41), (late.Context!.SessionId, lines.Readings.ReadContext(Ubuntu, "claude", One)!.UsedPercent));
        Assert.True(lines.Say(Input(One), 6)!.IsPaneAgent);
        // A clock set back, far or a little, holds the pane where it is for one line.
        Assert.False(lines.Say(Input(Two), -7200)!.IsPaneAgent);
        Assert.True(lines.Say(Input(Two), -7199)!.IsPaneAgent);
    }

    [Fact]
    public void Claude_TwoPanesWhoseLinesCrossed_AreEachToldOfTheirSession()
    {
        var readings = new HostReadings(_data, new ManualTime());
        HostReading? Say(string pane, string session, int? used, double at, int? plan = null)
        {
            var input = Input(session, used);
            if (plan is { } share) input = input[..^1] + ",\"rate_limits\":{\"five_hour\":{\"used_percentage\":" + share + ",\"resets_at\":4000000000}}}";
            return readings.Keep(Ubuntu, LinuxStatusLine.Report(input, "claude", pane, DateTimeOffset.UnixEpoch.AddDays(1).AddSeconds(at))!, UnderAgent, _ => 400, "g1");
        }
        int? Plan() => (int?)readings.ReadLimits(Ubuntu, ClaudeStatusLine.ReadingFile)?.Short?.UsedPercent;
        // /clear in both, neither with a number yet; the first pane's was said first and comes last.
        Assert.Equal(Two, Say("p2", Two, null, 5, plan: 50)!.Session);
        var first = Say("p1", One, null, 4, plan: 40);
        Assert.Equal((One, true, null), (first?.Session, first?.IsPaneAgent, first?.Limits));
        Assert.Equal(50, Plan());
        // With numbers: each window is its own session's, and the plan's is the one said last.
        Assert.Equal(60, Say("p2", Two, 20, 7, plan: 60)!.Limits!.Short!.UsedPercent);
        first = Say("p1", One, 10, 6, plan: 55);
        Assert.Equal((10, true, null), ((int?)first?.Context?.UsedPercent, first?.IsPaneAgent, first?.Limits));
        Assert.Equal(60, Plan());
        // Overtaken by the same pane's own, it has nothing left to tell.
        Assert.Null(Say("p1", One, null, 5, plan: 54));
    }

    [Fact]
    public void Claude_AfterClear_IsInTheNewSession_BeforeItsFirstReply()
    {
        var lines = new Lines(_data);
        Assert.Null(lines.In());
        lines.Say(Input(One), 1);
        Assert.Equal(One, lines.In());
        // What the user approved for the first does not hold for the next.
        var conversation = new TeamConversation(One);
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), lines.In(), allowRest: true);
        Assert.True(conversation.Holds(lines.In()));
        var cleared = lines.Say(Input(Two, used: null), 2)!;
        Assert.Equal((Two, null, null), (cleared.Session, cleared.Context, cleared.Limits));
        Assert.Equal(Two, lines.In());
        Assert.False(conversation.Holds(lines.In()));
        Assert.False(conversation.RestHolds(lines.In()));
        // A session picked up again in the pane.
        lines.Say(Input(One), 3);
        Assert.Equal(One, lines.In());
        // No number is kept of a session that has none.
        Assert.Null(lines.Readings.ReadContext(Ubuntu, "claude", Two));
        Assert.Equal(40, lines.Readings.ReadContext(Ubuntu, "claude", One)!.UsedPercent);
    }

    [Fact]
    public void Claude_OnlyThePanesOwnAgent_InThisLaunch_OnThisConnection()
    {
        var lines = new Lines(_data);
        lines.Say(Input(One), 1);
        // One started by hand under the pane's agent says nothing of the pane.
        lines.Say(Input(Two), 2, agent: 405);
        Assert.Equal(One, lines.In());
        Assert.Null(lines.In(process: 500));
        // A bridge that was lost, and the next: what was said while there was none never came.
        Assert.Null(lines.In(connection: null));
        Assert.Null(lines.In(connection: "g2"));
        lines.Say(Input(Two), 3, connection: "g2");
        Assert.Equal(Two, lines.In(connection: "g2"));
        // Before this launch, or before what was last typed.
        Assert.Null(lines.In(connection: "g2", since: lines.Time.GetUtcNow().AddSeconds(1)));
        Assert.Equal(Two, lines.In(connection: "g2", since: lines.Time.GetUtcNow()));
        // The pane started again: another process, and nothing from it yet.
        lines.Shell = 700;
        Assert.Null(lines.In(process: 700, connection: "g2"));
        lines.Say(Input(Three, used: null), 4, connection: "g2", agent: 700);
        Assert.Equal(Three, lines.In(process: 700, connection: "g2"));
        // SicTerm's own start resumed or named a session: not evidence of where the pane is.
        Assert.Null(LeadSession.OnHost(new("claude", 400, "g1", default, One), null, null));
        Assert.Null(LeadSession.OnHost(new("agy", 400, "g1", default, One), new("agy", One, 400, "g1", DateTimeOffset.MaxValue, DateTimeOffset.MaxValue), null));
        Assert.Null(LeadSession.OnHost(new("claude", 400, "g1", default, Clock: SameClock), new("agy", One, 400, "g1", DateTimeOffset.MaxValue, DateTimeOffset.MaxValue), null));
    }

    [Fact]
    public void Claude_TwoLinesThatCrossed_LeaveItUnknownUntilTheNext()
    {
        var lines = new Lines(_data);
        lines.Say(Input(One), 1);
        lines.Say(Input(Two, used: null), 5);
        // One from before the /clear, held up on its way.
        lines.Say(Input(One), 4);
        Assert.Null(lines.In());
        lines.Say(Input(One), 5);
        Assert.Null(lines.In());
        lines.Say(Input(Two), 6);
        Assert.Equal(Two, lines.In());
        // Of the same session, it changes nothing.
        lines.Say(Input(Two), 5);
        Assert.Equal(Two, lines.In());
        // The host's clock set back, far or a little: unknown for a session that is another, and the next one after it tells.
        lines.Say(Input(Three), -7200);
        Assert.Null(lines.In());
        lines.Say(Input(Three), -7199);
        Assert.Equal(Three, lines.In());
    }

    [Fact]
    public void Claude_AHelperThatNamesNoSession_ConfirmsNothing()
    {
        var lines = new Lines(_data);
        // An older helper: its readings show as they did, and there is nothing in them to rest an approval on.
        var shown = lines.Say(Input(One), 1, old: true)!;
        Assert.Equal((One, null, true), (shown.Context!.SessionId, shown.Session, shown.IsPaneAgent));
        Assert.Null(lines.In());
        lines.Say(Input(One), 2);
        Assert.Equal(One, lines.In());
        lines.Say(Input(One), 3, old: true);
        Assert.Null(lines.In());
        // The other way round, a line of a session alone is one an older SicTerm finds no reading in.
        var alone = LinuxStatusLine.Report(Input(Two, used: null), "claude", "p1", DateTimeOffset.UnixEpoch)!;
        Assert.Equal((Two, null, null), (alone.Session, alone.Context, alone.Limits));
        // One that is no id, that contradicts its own reading, or of an agent that is not asked for it.
        Assert.Null(LinuxStatusLine.Report("""{"session_id":"../x"}""", "claude", "p1", DateTimeOffset.UnixEpoch));
        Assert.Null(LinuxStatusLine.Report("[]", "claude", "p1", DateTimeOffset.UnixEpoch));
        Assert.Null(LinuxStatusLine.Report("{", "claude", "p1", DateTimeOffset.UnixEpoch));
        Assert.Null(LinuxStatusLine.Report("{\"conversation_id\":\"" + One + "\",\"session_id\":\"" + One + "\"}", "agy", "p1", DateTimeOffset.UnixEpoch));
        var both = LinuxStatusLine.Report(Input(One), "claude", "p1", DateTimeOffset.UnixEpoch)!;
        foreach (var session in new[] { "../x", Two }) Assert.Null(lines.Readings.Keep(Ubuntu, both with { Session = session }, UnderAgent, _ => 400, "g1")!.Session);
        Assert.Null(lines.In());
    }

    [Fact]
    public async Task Claude_ALine_IsOfTheConnectionItCameOver()
    {
        var (windows, linux) = await Bridges.ConnectAsync();
        await using var _ = windows;
        await using var __ = linux;
        var readings = new HostReadings(_data);
        await using (var said = linux.Open(UnderAgent))
        {
            await BridgeLines.WriteAsync(said, LinuxStatusLine.Report(Input(One, used: null), "claude", "p1", DateTimeOffset.UtcNow)!, CancellationToken.None);
            said.CompleteWrites();
            await foreach (var stream in windows.AcceptAllAsync())
            {
                await using (stream) Assert.Equal(One, (await readings.ServeAsync(stream, stream.Opened, Ubuntu, _ => 400, CancellationToken.None).WaitAsync(Bridges.Plumbing))!.Session);
                break;
            }
        }
        var last = readings.SessionOf(Ubuntu, "p1")!;
        Assert.Equal((One, 400, windows.Generation), (last.Session, last.Process, last.Connection));
        Assert.Null(readings.SessionOf(HostTarget.Wsl("Debian"), "p1"));
        Assert.Equal(One, LeadSession.OnHost(new("claude", 400, windows.Generation, last.Said.AddSeconds(-1), Clock: SameClock), last, null));
    }
}
