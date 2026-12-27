using System.Security.AccessControl;
using System.Security.Principal;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// A Claude Code pane on this PC after /clear, whose status line names the new session before there is any number of it; and a Codex one after
/// /resume, which leaves no trace but in the session it went to.
/// </summary>
public sealed class LeadClearTests : IDisposable
{
    private const string One = "11111111-1111-4111-8111-111111111111", Two = "22222222-2222-4222-8222-222222222222", Three = "33333333-3333-4333-8333-333333333333", Four = "44444444-4444-4444-8444-444444444444";
    private static readonly DateTimeOffset Launched = DateTimeOffset.UtcNow.AddMinutes(-1);
    private readonly string _data = Path.Combine(Path.GetTempPath(), "sic-lead-clear-tests-" + Guid.NewGuid().ToString("N"));
    public LeadClearTests() => Directory.CreateDirectory(_data);
    public void Dispose() => Directory.Delete(_data, recursive: true);

    private static DateTimeOffset At(double seconds) => Launched.AddSeconds(seconds);

    private static string Input(string session, int? used) =>
        $$$"""{"session_id":"{{{session}}}","model":{"display_name":"Opus"},"context_window":{"context_window_size":200000,"current_usage":null,"used_percentage":{{{used?.ToString() ?? "null"}}}}}""";

    /// <summary>A status line's word, so many seconds after the launch.</summary>
    private void Say(string session, int? used, double at, string pane = "p1", int process = 10) => ClaudeStatusLine.Handle(Input(session, used), _data, At(at), (_, _) => null, (pane, process));

    private string? In(double? submitted = null, string pane = "p1", int? process = 10) =>
        LeadSession.Current(new SavedPane(pane, "claude", "", _data, _data, One), "claude", _data, Launched, process, new HashSet<string>(), submittedAt: submitted is { } at ? At(at) : null);

    [Fact]
    public void AfterClear_AnApprovalGivenBeforeIt_DoesNotHold()
    {
        Say(One, 40, 1);
        var conversation = new TeamConversation(One);
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), In(), allowRest: true);
        Assert.True(conversation.Holds(In()));
        // A line sent, and the reply's report after it: still this one.
        Say(One, 41, 5);
        Assert.True(conversation.Holds(In(submitted: 4)));
        // /clear, whose report has not come: not known, so asked. By the launch alone it would pass for the old one.
        Assert.Equal(One, In());
        Assert.Null(In(submitted: 6));
        Assert.False(conversation.Holds(In(submitted: 6)));
        Assert.False(conversation.RestHolds(In(submitted: 6)));
        // Its report, before any reply: the new one, with the submission known or not.
        Say(Two, null, 7);
        Assert.Equal((Two, Two), (In(), In(submitted: 6)));
        Assert.False(conversation.Holds(In(submitted: 6)));
        Assert.False(conversation.RestHolds(In(submitted: 6)));
        Assert.Null(conversation.Observe(In()!).Consent);
        // The pane follows its process there at once.
        Assert.True(PaneOrigin.Moves(One, 10, ClaudeStatusLine.ReadContext(_data, Two)!));
        // The first session picked up again, before a reply: its approval is for it.
        Say(One, null, 9);
        Assert.Equal(One, In(submitted: 8));
    }

    [Fact]
    public void ASessionWithANumber_ThenALineWithout_KeepsTheNumber_AndANewOneShowsNone()
    {
        Say(One, 73, 1);
        var before = ClaudeStatusLine.ReadContext(_data, One)!;
        // As after /compact, and from another pane that has the session now.
        Say(One, null, 2, pane: "p2", process: 20);
        Assert.Equal(before with { ReadAt = At(2), UsedAt = null, Pane = "p2", AgentProcess = 20 }, ClaudeStatusLine.ReadContext(_data, One));
        Assert.Equal((73, "Opus", 200_000, At(1)), (before.UsedPercent, before.Model, before.WindowTokens, before.UsedAt));
        // One with no number yet: no 0 %, nothing for the header, and no other session's number.
        Say(Two, null, 3);
        var none = ClaudeStatusLine.ReadContext(_data, Two)!;
        Assert.Equal(new ContextReading(Two, null, null, null, null, At(3), "p1", 10), none);
        Assert.False(none.HasContent);
        Assert.Null(none.State);
        Assert.Equal("", ContextWindow.Share(none));
        Say(Two, null, 4);
        Assert.Null(ClaudeStatusLine.ReadContext(_data, Two)!.UsedPercent);
        // A real 0 % is one, and is kept as one.
        Say(Two, 0, 5);
        Say(Two, null, 6);
        Assert.Equal(0, ClaudeStatusLine.ReadContext(_data, Two)!.UsedPercent);
        // A slower line of before the last takes nothing back.
        Say(Two, 12, 8);
        Say(Two, null, 7);
        Assert.Equal((12, At(8)), (ClaudeStatusLine.ReadContext(_data, Two)!.UsedPercent, ClaudeStatusLine.ReadContext(_data, Two)!.ReadAt));
        // No plan's window was in any of them, so none is kept.
        Assert.Null(ClaudeStatusLine.Read(_data));
    }

    [Fact]
    public void APlansLastReading_IsKept_WhenALineHasNone()
    {
        ClaudeStatusLine.Handle($$$$"""{"session_id":"{{{{One}}}}","rate_limits":{"five_hour":{"used_percentage":31,"resets_at":1791900000}}}""", _data, At(1), (_, _) => null);
        Say(Two, null, 2);
        ClaudeStatusLine.Handle($$$$"""{"session_id":"{{{{Two}}}}","rate_limits":{"five_hour":{"used_percentage":null,"resets_at":1791900000}}}""", _data, At(3), (_, _) => null);
        Assert.Equal((31, At(1)), (ClaudeStatusLine.Read(_data)!.Short!.UsedPercent, ClaudeStatusLine.Read(_data)!.ReadAt));
    }

    [Fact]
    public void AKeptFileThatCannotBeRead_IsNotReplacedByOneWithoutItsNumber()
    {
        Say(One, 73, 1);
        var file = ClaudeStatusLine.ContextFile(_data, One)!;
        // It may not be read, and may be replaced: a lock would refuse both.
        if (!OperatingSystem.IsWindows()) return;
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        void Access(Action<FileSecurity> change) { var info = new FileInfo(file); var access = info.GetAccessControl(); change(access); info.SetAccessControl(access); }
        Access(access => access.AddAccessRule(deny));
        Say(One, null, 2);
        Assert.Null(ClaudeStatusLine.ReadContext(_data, One));
        Access(access => access.RemoveAccessRule(deny));
        Assert.Equal((73, At(1)), (ClaudeStatusLine.ReadContext(_data, One)!.UsedPercent, ClaudeStatusLine.ReadContext(_data, One)!.ReadAt));
        // One cut short holds nothing to keep.
        File.WriteAllText(file, "{\"SessionId\":");
        Say(One, null, 3);
        Assert.Equal(new ContextReading(One, null, null, null, null, At(3), "p1", 10), ClaudeStatusLine.ReadContext(_data, One));
    }

    [Fact]
    public void TwoPanes_EachFollowsItsOwnClear()
    {
        Say(One, 40, 1);
        Say(Two, 50, 1, pane: "p2", process: 20);
        Assert.Equal((One, Two), (In(), In(pane: "p2", process: 20)));
        // /clear in the first alone.
        Say(Three, null, 3);
        Assert.Equal((Three, Two), (In(submitted: 2), In(pane: "p2", process: 20)));
        // The second's word does not answer for the first, nor does another Claude Code started inside it.
        Say(Two, 51, 6, pane: "p2", process: 20);
        Say(Four, null, 7, process: 30);
        Assert.Null(In(submitted: 5));
        Assert.Equal((Three, Two), (In(), In(submitted: 5, pane: "p2", process: 20)));
    }

    [Fact]
    public void AfterARestart_NoReportCounts_UntilTheLeadsOwnProcessIsKnown()
    {
        Say(One, 40, 1);
        var conversation = new TeamConversation(One);
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), In(), allowRest: true);
        // A Claude Code started inside the pane, or its own first report: which it is cannot be told.
        Assert.Null(In(process: null));
        Assert.False(conversation.Holds(In(process: null)));
        Say(Two, 5, 2, process: 30);
        Assert.Null(In(process: null));
        Assert.Equal(One, In());
    }

    [Fact]
    public void ThePaneMoves_OnlyByAReportOfThisLaunch_NewerThanTheLast()
    {
        Say(Two, null, 5);
        var reading = ClaudeStatusLine.ReadContext(_data, Two)!;
        // /clear and /resume, and the first report after a restart.
        Assert.True(PaneOrigin.Moves(One, 10, reading, Launched, At(4)));
        Assert.True(PaneOrigin.Moves(One, null, reading, Launched, DateTimeOffset.MinValue));
        Assert.True(PaneOrigin.Moves(One, null, reading, At(5)));
        // One of the launch before, whoever's; and one older than what the pane was last told by.
        Assert.False(PaneOrigin.Moves(One, null, reading, At(6)));
        Assert.False(PaneOrigin.Moves(One, 10, reading, At(6)));
        Assert.False(PaneOrigin.Moves(One, 10, reading, Launched, At(5)));
    }

    /// <summary>A lead's pane as the watcher of the kept files leaves it, told of one file at a time and in any order.</summary>
    private sealed class Watched(string data)
    {
        public string Session = One;
        public int? Process;
        public DateTimeOffset ReadAt;

        public void Written(string session)
        {
            var reading = ClaudeStatusLine.ReadContext(data, session)!;
            if (session == Session)
            {
                if (PaneOrigin.Tells("p1", Session, reading, Launched, ReadAt)) (Process, ReadAt) = (reading.AgentProcess, reading.ReadAt);
                return;
            }
            (Process, ReadAt, var moves) = PaneOrigin.LeadMoves("p1", Session, Process, reading, ClaudeStatusLine.ReadContext(data, Session), Launched, ReadAt);
            if (moves) Session = session;
        }
    }

    [Fact]
    public void AfterARestart_AClaudeCodeInsideThePane_ThatReportsFirst_DoesNotTakeThePane()
    {
        var pane = new Watched(_data);
        // What the launch before left says nothing of this one's process.
        Say(One, 40, -30, process: 5);
        Say(Two, 5, 1, process: 30);
        pane.Written(Two);
        Assert.Equal((One, null), (pane.Session, pane.Process));
        Assert.Null(In(process: pane.Process));
        // The lead's own word, and the other's again: still the lead's, whose approval is for it.
        Say(One, 40, 2);
        pane.Written(One);
        Say(Two, 6, 3, process: 30);
        pane.Written(Two);
        Assert.Equal((One, 10, One), (pane.Session, pane.Process, In(process: pane.Process)));
        // Its own /clear is followed, and /resume back.
        Say(Three, null, 4);
        pane.Written(Three);
        Assert.Equal((Three, 10), (pane.Session, pane.Process));
        Say(One, 40, 5);
        pane.Written(One);
        Assert.Equal((One, One), (pane.Session, In(process: pane.Process)));
    }

    [Fact]
    public void ARestart_FollowedAtOnceByClear_IsFollowed_ThoughTheClearIsLookedAtFirst()
    {
        var pane = new Watched(_data);
        Say(One, 40, 1);
        Say(Two, null, 1.4);
        pane.Written(Two);
        Assert.Equal((Two, 10, At(1.4)), (pane.Session, pane.Process, pane.ReadAt));
        // The first word's turn comes after: it moves nothing back.
        pane.Written(One);
        Assert.Equal((Two, Two), (pane.Session, In(process: pane.Process)));
        // An ordinary restart: known at its first word, so nothing is asked.
        var plain = new Watched(_data);
        Say(One, 41, 2);
        plain.Written(One);
        Assert.Equal((One, 10, One), (plain.Session, plain.Process, In(process: plain.Process)));
    }

    [Fact]
    public void AnApproval_CoversTheNextStart_OnceTheLeadsOwnReadingCame_AndNotBefore()
    {
        var agent = new AgentDefinition("claude", "Claude Code", "claude", [], _data);
        var custom = new TeamProfile("mine", "Mine", "claude", ["--permission-mode", "default"], "Default", true);
        var model = SpawnEffort.ForStart(agent, custom, custom, null, null, [custom]).ConsentModel;
        // As a start does: which conversation the pane is in as its question opens and again as it is answered, and then the next start's.
        SpawnQuestion NextStart(Watched pane)
        {
            var conversation = new TeamConversation(One);
            conversation.Approve(new TeamConsent(TeamTiers.Ask, [new SpawnChoice(custom, agent, null)], ["mine"]), TeamConversation.Confirmed(In(process: pane.Process), In(process: pane.Process)), allowRest: false);
            return conversation.QuestionFor(custom, agent, model, In(process: pane.Process), askEverySpawn: false);
        }
        // A reading of another session alone, whatever process it names, tells of no lead.
        var pane = new Watched(_data);
        Say(Two, null, 1, process: 30);
        pane.Written(Two);
        Assert.Equal(SpawnQuestion.First, NextStart(pane));
        // What every Claude Code started with the status line says as it starts: its own session, with no number yet.
        Say(One, null, 2);
        pane.Written(One);
        Assert.Equal(SpawnQuestion.None, NextStart(pane));
        // And so it stays, whatever is said after.
        Say(One, 12, 3);
        pane.Written(One);
        Say(Two, 5, 4, process: 30);
        pane.Written(Two);
        Assert.Equal(SpawnQuestion.None, NextStart(pane));
    }

    [Fact]
    public void ALineWithoutANumber_DoesNotTakeAnotherSessionsReading()
    {
        Say(Two, 80, 1);
        var other = File.ReadAllText(ClaudeStatusLine.ContextFile(_data, Two)!);
        File.WriteAllText(ClaudeStatusLine.ContextFile(_data, One)!, other);
        Say(One, null, 2);
        Assert.Equal(other, File.ReadAllText(ClaudeStatusLine.ContextFile(_data, One)!));
        Assert.Equal(other, File.ReadAllText(ClaudeStatusLine.ContextFile(_data, Two)!));
        // One with a number puts it right.
        Say(One, 3, 3);
        Assert.Equal((One, 3), (ClaudeStatusLine.ReadContext(_data, One)!.SessionId, ClaudeStatusLine.ReadContext(_data, One)!.UsedPercent));
    }

    [Fact]
    public void AWordCountsFromTheLaterOfTheLaunchAndTheLastSubmission()
    {
        Assert.Equal(Launched, LeadSession.Since(Launched, null));
        Assert.Equal(Launched, LeadSession.Since(Launched, At(-5)));
        Assert.Equal(At(5), LeadSession.Since(Launched, At(5)));
        // /clear as the keys tell it, and an Enter that answers a question.
        DraftSubmit Typed(string text) { var line = DraftLine.ForTool("claude")!; line.Feed(text); return line.Feed("\r", enter: true); }
        Assert.True(LeadSession.Submits(Typed("/clear")));
        Assert.True(LeadSession.Submits(Typed("go on")));
        Assert.True(LeadSession.Submits(Typed("\u001b[A")));
        Assert.False(LeadSession.Submits(Typed("")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Codex_ASessionPickedUpInThePane_IsNotTakenForTheOneItLeft(bool linkedElsewhere)
    {
        var mark = TeamSkill.NewMark();
        string Line(object line) => System.Text.Json.JsonSerializer.Serialize(line);
        string Rollout(string id, double began, params string[] lines)
        {
            var path = Path.Combine(_data, "sessions", At(began).ToString("yyyy"), At(began).ToString("MM"), At(began).ToString("dd"), "rollout-" + id + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, lines.Prepend(Line(new { timestamp = At(began), type = "session_meta", payload = new { id, timestamp = At(began), cwd = _data } })));
            return path;
        }
        string Said(double at) => Line(new { timestamp = At(at), type = "event_msg", payload = new { type = "user_message" } });
        var elsewhere = new HashSet<string>(linkedElsewhere ? [Two] : []);
        string? Lead(double? submitted, string? linked = null) => LeadSession.Current(new SavedPane("p1", "codex", "", _data, _data, linked), "codex", _data, Launched, null, elsewhere, mark, submitted is { } at ? At(at) : null);
        var own = Rollout(One, 1, Line(new { type = "world_state", payload = new { state = new { tools = new Dictionary<string, string> { ["mcp__sicterm"] = TeamSkill.Marked(TeamSkill.Text, mark)[..250] } } } }), Said(4));
        var other = Rollout(Two, -100_000, Said(-99_000));
        // The user's last line went to the lead's own.
        Assert.Equal(One, Lead(3));
        var conversation = new TeamConversation(One);
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), Lead(3), allowRest: true);
        // /resume, and a line in the session picked: nothing went to the lead's own since.
        File.AppendAllLines(other, [Said(9)]);
        Assert.Null(Lead(8));
        Assert.False(conversation.Holds(Lead(8)));
        // Back in its own, a record half written after the last.
        File.AppendAllLines(own, [Said(12)]);
        File.AppendAllText(own, "{\"timestamp\":");
        Assert.Equal(One, Lead(11));
        // Nothing submitted, or not known: by the launch alone.
        Assert.Equal(One, Lead(null));
        // One the pane was started to resume, by the same rule.
        File.Delete(own);
        elsewhere.Clear();
        Assert.Equal(Two, Lead(8, linked: Two));
        Assert.Null(Lead(10, linked: Two));
        Assert.Null(Lead(8, linked: Three));
    }

    [Fact]
    public void AnotherAgentsReport_IsJudgedByTheLaunchAlone()
    {
        Directory.CreateDirectory(ClaudeStatusLine.ContextFolder(_data));
        File.WriteAllText(ClaudeStatusLine.ContextFile(_data, One)!, ContextWindow.Serialize(new(One, null, null, null, "Model", At(1), "p1", 10)));
        Assert.Equal(One, LeadSession.Current(new SavedPane("p1", "agy", "", _data, _data, Two), "agy", _data, Launched, 10, new HashSet<string>(), submittedAt: At(5)));
    }

    [Fact]
    public void InADistribution_ALineWithoutANumber_LeavesTheLastOne()
    {
        var host = HostTarget.Wsl("Ubuntu");
        var readings = new HostReadings(_data, new ManualTime());
        HostReading? Told(string session, int? used, int at) => readings.Keep(host, LinuxStatusLine.Report(Input(session, used), "claude", "p1", At(at))!, new BridgeOpen(BridgeKind.StatusLine, 1000, 420, Above: [410, 400, 300], Agent: 400), _ => 400);
        Assert.Equal(73, Told(One, 73, 1)!.Context!.UsedPercent);
        // It carries no reading for the header, and the one kept stays.
        Assert.Null(Told(One, null, 2)!.Context);
        Assert.Equal(73, readings.ReadContext(host, "claude", One)!.UsedPercent);
        Assert.Null(Told(Two, null, 3)!.Context);
        Assert.Null(readings.ReadContext(host, "claude", Two));
    }
}
