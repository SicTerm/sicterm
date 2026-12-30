using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// An Antigravity sub-agent at its usage limit, by its screen. The words are agy 1.5.30's own; how its prompt is laid out is put together from them, as no such
/// prompt was seen drawn.
/// </summary>
public sealed class AgyQuotaWatchTests : IDisposable
{
    private const string Reached = "5-hour third-party usage limit reached. Switch to Gemini models or wait for your limit to reset. Resets in 4h16m2s.";
    private static readonly string[] Upgrade = ["Quota limit reached", "", "You've used all of your quota for this model.", "", "> 1. Switch model (/model)", "  2. Upgrade your plan", "  3. Not now", "", "Enter to select, esc to dismiss"];

    private readonly string _root = Directory.CreateTempSubdirectory("sic-agy-quota-").FullName;
    private readonly string _transcript;
    private DateTimeOffset _now = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);
    private readonly DrawnText _screen = new();
    private readonly ChildTurns _turns;
    private readonly AgyQuotaWatch _watch;

    public AgyQuotaWatchTests()
    {
        _transcript = Path.Combine(_root, "transcript.jsonl");
        File.WriteAllText(_transcript, "");
        _turns = new ChildTurns(TurnSignal.StatusAndTranscript, () => _now);
        _watch = new AgyQuotaWatch(() => _now);
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    private string Begin(string marker = "k3m9ab")
    {
        var turn = _turns.Begin(new TurnExpectation(marker, new FileInfo(_transcript).Length));
        _turns.Reported(ProgramState.Working);
        return turn;
    }

    private void Draw(params string[] lines) => _screen.Add(Encoding.UTF8.GetBytes("\u001b[2J\u001b[H" + string.Join("\r\n", lines)));

    private void Write(string source, string type, string content, string? error = null, DateTimeOffset? at = null) =>
        File.AppendAllText(_transcript, JsonSerializer.Serialize(new { source, type, status = "DONE", created_at = (at ?? _now).UtcDateTime.ToString("o"), content, error }) + "\n");

    /// <summary>A first turn that ends well, so that the next is not the first.</summary>
    private void FirstTurn()
    {
        var turn = Begin("a1b2c3");
        Draw("Working on it.", "", "> ");
        Looks(2);
        _turns.Reported(ProgramState.Idle);
        Assert.True(_turns.TryConfirm(turn, _turns.EndGeneration, "Done."));
    }

    /// <summary>The user presses Enter on a line of their own, as the window tells of it.</summary>
    private void Submit()
    {
        var sent = _watch.Entered(_screen.Lines());
        _turns.UserSubmitted(DraftSubmit.Text);
        sent();
    }

    private string? Look(QuotaPool? pool = null)
    {
        var turn = _turns.Current!;
        return _watch.Look(_turns, turn, _turns.EndGeneration, _screen.Lines(), new AgyQuotaRecords(new(_transcript), turn), pool);
    }

    /// <summary>As the window looks, once a second.</summary>
    private void Looks(int seconds, QuotaPool? pool = null)
    {
        for (var i = 0; i < seconds && _turns.Current is { Status: TurnStatus.Working or TurnStatus.Blocked }; i++) { Look(pool); _now += AgyQuotaWatch.Every; }
    }

    private QuotaPool Pool(string id, double used) => new(id, id, new LimitWindow(used, _now.AddHours(1), UsageLimits.FiveHours), null);

    // ---- its prompt ----

    [Fact]
    public void ThePrompt_BlocksTheTurn_UntilItIsGone_AndEndsNothing()
    {
        var turn = Begin();
        Draw(["Working on it.", .. Upgrade]);
        Looks(2);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        Looks(1);
        Assert.Equal((WaitAnswer.Blocked, WaitAnswer.QuotaUpgrade), (_turns.Answer(turn).Status, _turns.Answer(turn).Kind));
        Assert.Equal(ChildState.Blocked, _turns.State);
        // Whatever agy says of itself meanwhile, and whichever choice is marked.
        _turns.Reported(ProgramState.Idle);
        _turns.Reported(ProgramState.Working);
        Draw([.. Upgrade.Select(line => line.StartsWith("> ", StringComparison.Ordinal) ? "  " + line[2..] : line.Contains("Not now", StringComparison.Ordinal) ? "> " + line[2..] : line)]);
        Looks(5);
        Assert.Equal(ChildState.Blocked, _turns.State);
        Assert.False(_turns.EndPending);
        // Answering it leaves the sub-agent the lead's.
        Assert.Equal(InputOutcome.BlockedAssist, _turns.UserInput());
        Draw("Working on it.");
        Looks(2);
        Assert.Equal((ChildState.Working, WaitAnswer.StillWorking), (_turns.State, _turns.Answer(turn).Status));
        _turns.Reported(ProgramState.Idle);
        Assert.True(_turns.TryConfirm(turn, _turns.EndGeneration, "All done."));
    }

    [Fact]
    public async Task ThePrompt_IsToldOnce_ToAWaitOnTheTurn()
    {
        var turn = Begin();
        var waiting = _turns.WaitAsync(turn, TimeSpan.FromSeconds(30));
        Draw(Upgrade);
        Looks(3);
        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(answer.AsksForUpgrade);
        Assert.Contains("usage limit", TeamProtocol.WaitJson(answer, _turns.Control)["next"]!.GetValue<string>(), StringComparison.Ordinal);
        // The turn is open, and the next wait holds through the prompt as through any other.
        Assert.Equal(turn, Assert.Single(_turns.PendingTurns).Turn.Id);
        Assert.Null(_turns.Attention);
        var again = _turns.WaitAsync(turn, TimeSpan.FromMilliseconds(300));
        await Task.Delay(100);
        Assert.False(again.IsCompleted);
        Assert.Equal(WaitAnswer.Blocked, (await again).Status);
    }

    [Fact]
    public async Task ThePrompt_IsToldByOneAnswer_AndAgainOnlyWhenThatOneDidNotArrive()
    {
        var turn = Begin();
        var waits = new WakeWaits();
        var receipts = new WaitReceipts(waits, _ => { }, TimeSpan.FromSeconds(2));
        var claims = new AttentionHold?[2];
        var waiting = new[] { 0, 1 }.Select(at => _turns.WaitAsync(turn, TimeSpan.FromSeconds(30), collect: false, claim: own => claims[at] = own)).ToArray();
        Draw(Upgrade);
        Looks(3);
        var first = Array.IndexOf(waiting, await Task.WhenAny(waiting).WaitAsync(TimeSpan.FromSeconds(10)));
        var other = 1 - first;
        // As the window answers: the receipt keeps the prompt beyond the wait.
        System.Text.Json.Nodes.JsonObject Give() => receipts.Give(TeamProtocol.WaitJson(_turns.Answer(turn, collect: false) with { Repeats = false }, _turns.Control), "lead", "c1", 7, _turns, tells: _turns.Attention!.Value.Key);
        var lost = WaitReceipt.Take(Give())!;
        claims[first]!.Dispose();
        Assert.Null(claims[other]);
        Assert.False(waiting[other].IsCompleted);
        Assert.True(waits.Contains(new WakeKey("c1", 7, turn)));
        Assert.NotNull(_turns.Attention);
        // A wait whose time is up meanwhile says that it is told already.
        var late = await _turns.WaitAsync(turn, TimeSpan.FromMilliseconds(50), collect: false);
        Assert.True(late is { AsksForUpgrade: true, Repeats: true });
        Assert.Contains("do not tell the user again", TeamProtocol.WaitJson(late, _turns.Control)["next"]!.GetValue<string>(), StringComparison.Ordinal);
        // No receipt came back: the other wait has it now.
        await waiting[other].WaitAsync(TimeSpan.FromSeconds(10));
        var arrived = WaitReceipt.Take(Give())!;
        claims[other]!.Dispose();
        Assert.Null(receipts.Accept("another", arrived));
        Assert.Equal(turn, receipts.Accept("lead", arrived)!.Turn);
        Assert.Null(_turns.Attention);
        Assert.Null(receipts.Accept("lead", lost));
        Assert.True(_turns.Answer(turn).Repeats);
        // The turn itself is open, and nothing of it is given.
        Assert.Equal(turn, Assert.Single(_turns.PendingTurns).Turn.Id);
        Assert.False(waits.Contains(new WakeKey("c1", 7, turn)));
    }

    [Fact]
    public async Task ThePrompt_IsToldOnce_ToAWaitOnSeveral_AndAnOrdinaryOneIsNot()
    {
        var turn = Begin();
        var other = new ChildTurns(TurnSignal.StatusAndTranscript, () => _now);
        other.Begin();
        using var any = new AnyWait(new WakeWaits(), "lead");
        using var second = new AnyWait(new WakeWaits(), "lead");
        any.Add("c0", 7, other); any.Add("c1", 7, _turns); second.Add("c1", 7, _turns);
        other.Reported(ProgramState.Blocked, "permission");
        var waiting = any.NextAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        Draw(Upgrade);
        Looks(3);
        Assert.Equal(("c1", _turns, turn), await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        // Kept for that answer, then told by it.
        Assert.Null(await second.NextAsync(TimeSpan.Zero));
        Assert.True(_turns.TellAttention(turn));
        Assert.False(_turns.TellAttention(turn));
        Assert.Null(await any.NextAsync(TimeSpan.Zero));
        Assert.Null(await second.NextAsync(TimeSpan.Zero));
        Assert.Single(_turns.PendingTurns);
    }

    [Fact]
    public void EachPrompt_WakesTheLeadOnce_AndCollectsNothing()
    {
        var turn = Begin();
        var ledger = new WakeLedger();
        Draw(Upgrade);
        Looks(3);
        var first = _turns.Attention!.Value;
        Assert.Equal((turn, WakesFor(first.Key, ledger)), (first.Turn, 1));
        Looks(20);
        Assert.Equal(first, _turns.Attention);
        Assert.Equal(0, WakesFor(first.Key, ledger));
        Assert.True(_turns.StillOwed(first.Key));
        Assert.False(_turns.AwaitsCollection(turn));
        // Gone, and a new one in the same turn: another key, so another wake.
        Draw("Working on it.");
        Looks(2);
        Assert.False(_turns.StillOwed(first.Key));
        Draw(Upgrade);
        Looks(3);
        var next = _turns.Attention!.Value;
        Assert.NotEqual(first.Key, next.Key);
        Assert.Equal(1, WakesFor(next.Key, ledger));
        // Another launch of the pane is another prompt.
        Assert.Equal(1, WakesFor(next.Key, ledger, launch: 8));
    }

    /// <summary>How many wakes go for <paramref name="key"/> over a minute, as the window evaluates them.</summary>
    private int WakesFor(string key, WakeLedger ledger, long launch = 7)
    {
        var facts = new WakeFacts
        {
            DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true, Ready = new Dictionary<WakeKey, bool> { [new WakeKey("child1", launch, key)] = false }
        };
        var wake = new LeadWake(ledger);
        var count = 0;
        for (var i = 0; i < 60; i++)
            if (wake.Evaluate(facts, _now.AddSeconds(i)).Wake is not null) count++;
        return count;
    }

    [Fact]
    public void ThePrompt_HandedBackAfterATakeover_StandsAgain_AndIsNotToldAgain()
    {
        var turn = Begin();
        Draw(Upgrade);
        Looks(3);
        Assert.True(_turns.TellAttention(turn));
        _turns.TakeOver();
        Assert.Null(_turns.Attention);
        _turns.HandBack();
        Looks(1);
        Assert.Equal((ChildState.Blocked, null), (_turns.State, _turns.Attention));
    }

    [Fact]
    public void ThePrompt_IsNewsInTeamComms_AfterAnotherPromptToo()
    {
        Begin();
        var log = new TeamCommsLog(() => _now);
        log.Observe("lead", "child", "Builder", _turns);
        _turns.Reported(ProgramState.Blocked, "question");
        Assert.Equal("question", Assert.Single(log.Observe("lead", "child", "Builder", _turns)).Detail);
        Draw(Upgrade);
        Looks(3);
        var entry = Assert.Single(log.Observe("lead", "child", "Builder", _turns));
        Assert.Equal((CommsKind.Blocked, WaitAnswer.QuotaUpgrade, "Builder waits on an upgrade prompt at its usage limit."), (entry.Kind, entry.Detail, entry.Text));
        Assert.Empty(log.Observe("lead", "child", "Builder", _turns));
    }

    [Fact]
    public void ThePrompt_CallsTheUserOnce_ThroughATakeoverAndAHandBack_AndTheNextOneAgain()
    {
        var turn = Begin();
        var (log, alerts, calls) = (new TeamCommsLog(() => _now), new Sic.Core.Alerts.AttentionWatch(), 0);
        void Hear() { foreach (var entry in log.Observe("lead", "child", "Builder", _turns)) if (alerts.Team(new("child", SubAgent: true, Turn: turn), entry)) calls++; }
        Hear();
        Draw(Upgrade);
        Looks(3);
        Hear();
        Assert.Equal((ChildState.Blocked, 1), (_turns.State, calls));
        _turns.TakeOver();
        Hear();
        _turns.HandBack();
        Hear();
        Looks(1);
        Hear();
        // It is told of in Team Comms again, with the number it had.
        Assert.Equal(ChildState.Blocked, _turns.State);
        Assert.Equal([1L, 1L], log.Of("lead").Where(entry => entry.Kind == CommsKind.Blocked).Select(entry => entry.Upgrade!.Value));
        Assert.Equal(1, calls);
        Draw("Working on it.");
        Looks(2);
        Hear();
        Draw(Upgrade);
        Looks(5);
        Hear();
        Assert.Equal(2, calls);
    }

    [Fact]
    public void AStaleGeneration_OrAnotherTurn_RaisesNothing()
    {
        var turn = Begin();
        var before = _turns.EndGeneration;
        _turns.Reported(ProgramState.Idle);
        Assert.False(_turns.UpgradeShown(turn, before, 1));
        Assert.False(_turns.UpgradeShown("turn_9", _turns.EndGeneration, 1));
        _turns.TakeOver();
        Assert.False(_turns.UpgradeShown(turn, _turns.EndGeneration, 1));
        Assert.False(_turns.UpgradeGone(turn));
    }

    // ---- its message ----

    [Fact]
    public void TheMessage_WithNothingMoreWritten_EndsTheTurnAtItsLimit_WithPoolAndReset()
    {
        var turn = Begin();
        var seen = _now;
        // Broken by the pane's width.
        Draw("Working on it.", "", "● 5-hour third-party usage limit reached. Switch to Gemini", "  models or wait for your limit to reset. Resets in 4h16m2s.", "", "> ", "claude-opus-5-5-high");
        Looks(9);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        Looks(3);
        var answer = _turns.Answer(turn);
        Assert.Equal((WaitAnswer.Quota, "antigravity:3p", seen + new TimeSpan(4, 16, 2)), (answer.Status, answer.Stop!.Pool, answer.Stop.ResetsAt!.Value));
    }

    [Fact]
    public void TheMessage_WhileTheAgentGoesOn_EndsNothing()
    {
        var turn = Begin();
        Draw(Reached, "", "> ");
        for (var i = 0; i < 5; i++) { Looks(8); Write("MODEL", "GENERIC", "step " + i); }
        // Nor while it writes on the screen what its transcript does not have yet.
        for (var i = 0; i < 5; i++) { Draw(Reached, "and more" + new string('e', i), "> "); Looks(8); }
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
    }

    [Fact]
    public void TheMessage_OfTheTurnBefore_IsNotThisTurns()
    {
        Begin();
        Draw(Reached, "", "> ");
        Looks(12);
        Assert.Equal(TurnStatus.Quota, _turns.Turns[^1].Status);
        _now += TimeSpan.FromHours(5);
        var next = Begin("q2w3e4");
        Looks(30);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(next).Status);
    }

    [Fact]
    public void ALimitReachedBeforeTheFirstLook_IsThisTurns_ByTheScreenBeforeItsMessage()
    {
        FirstTurn();
        Assert.True(_watch.Before(_screen.Lines()));
        var turn = Begin();
        Draw("go on", Reached, "", "> ");
        Looks(12);
        Assert.Equal(WaitAnswer.Quota, _turns.Answer(turn).Status);
    }

    [Fact]
    public void AMessageFromBeforeTheSend_IsNotThisTurns_ButOneWithLessTimeLeftIs()
    {
        FirstTurn();
        Draw(Reached, "", "> ");
        Assert.True(_watch.Before(_screen.Lines()));
        var turn = Begin();
        Looks(20);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        Draw(Reached, "", "go on", "", Reached.Replace("16m2s", "15m40s", StringComparison.Ordinal), "", "> ");
        Looks(12);
        Assert.Equal(WaitAnswer.Quota, _turns.Answer(turn).Status);
    }

    [Fact]
    public void TheTranscriptsOwnError_CountsWhateverStoodOnTheScreen_AndInTheSecondTheTurnBegan()
    {
        FirstTurn();
        _now += TimeSpan.FromMilliseconds(700);
        var second = DateTimeOffset.FromUnixTimeSeconds(_now.ToUnixTimeSeconds());
        // The turn before's, of the same second: written before this one began.
        Write("SYSTEM", "ERROR_MESSAGE", "", Reached, second);
        var turn = Begin();
        Draw(Reached, "", "> ");
        Looks(3);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        Write("SYSTEM", "ERROR_MESSAGE", "again", Reached, second);
        Looks(1);
        // The reset is by when agy wrote it, not by when it was read.
        Assert.Equal((WaitAnswer.Quota, second + new TimeSpan(4, 16, 2)), (_turns.Answer(turn).Status, _turns.Answer(turn).Stop!.ResetsAt!.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AfterAHandBack_ALimitEndsTheTurn_WithTheUsersRequestOutstanding(bool recorded)
    {
        var turn = Begin();
        Draw("Working on it.", "", "> ");
        Looks(1);
        _turns.TakeOver();
        _now += TimeSpan.FromSeconds(1);
        Submit();
        _now += TimeSpan.FromSeconds(1);
        if (recorded) Write("SYSTEM", "ERROR_MESSAGE", "", Reached);
        else Draw("go on", Reached, "", "> ");
        _turns.HandBack();
        Assert.Equal(1, _turns.Outstanding.Count);
        Looks(12);
        Assert.Equal(WaitAnswer.Quota, _turns.Answer(turn).Status);
    }

    [Fact]
    public void AfterAHandBack_AMessageFromBeforeTheUsersRequest_DoesNotEndIt()
    {
        var turn = Begin();
        Draw(Reached, "", "> ");
        Looks(3);
        _turns.TakeOver();
        _turns.UserSubmitted(DraftSubmit.Text);
        _turns.HandBack();
        Looks(30);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMessageThatCameDuringTheTakeover_BeforeTheUsersNewestRequest_DoesNotEndTheTurn_UntilItIsSaidAgain(bool recorded)
    {
        var turn = Begin();
        Draw("Working on it.", "", "> ");
        Looks(2);
        _turns.TakeOver();
        _now += TimeSpan.FromSeconds(1);
        Submit();
        // The limit is reached for the first request, and nobody looks meanwhile. Then the user waits, or buys more, and asks again.
        Draw("try this", Reached, "", "> ");
        _now += TimeSpan.FromSeconds(5);
        Submit();
        Draw("try this", Reached, "", "and this", "", "> ");
        _now += TimeSpan.FromSeconds(1);
        // Whether or not agy has both requests in its transcript already: what stands there is of before.
        if (recorded) foreach (var text in new[] { "try this", "and this" }) Write("USER_EXPLICIT", "USER_INPUT", text);
        _turns.HandBack();
        Assert.Equal(2, _turns.Outstanding.Count);
        Looks(60);
        Assert.Equal((WaitAnswer.StillWorking, ChildState.Working), (_turns.Answer(turn).Status, _turns.State));
        // Said again, with the time there is left by then.
        Draw("and this", Reached.Replace("16m2s", "14m50s", StringComparison.Ordinal), "", "> ");
        Looks(9);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        Looks(3);
        Assert.Equal(WaitAnswer.Quota, _turns.Answer(turn).Status);
    }

    [Fact]
    public void AnEnterThatSentNothing_IsNoRequest_AndAnUnreadScreenCountsAsOlder()
    {
        var turn = Begin();
        Draw("Working on it.", "", "> ");
        Looks(1);
        _turns.TakeOver();
        _now += TimeSpan.FromSeconds(1);
        Submit();
        Draw("go on", Reached, "", "> ");
        // An answer of the user's to something, after the message came: it was still said of the request before.
        _now += TimeSpan.FromSeconds(1);
        _watch.Entered(_screen.Lines())();
        _turns.HandBack();
        Looks(12);
        Assert.Equal(WaitAnswer.Quota, _turns.Answer(turn).Status);

        // In the middle of a frame what is not there may be about to be drawn again, so what the first look finds may be older.
        _now += TimeSpan.FromHours(5);
        Draw("Working on it.", "", "> ");
        var next = Begin("q2w3e4");
        Looks(1);
        _turns.TakeOver();
        _screen.Add("\u001b[?2026h"u8);
        Submit();
        _screen.Add("\u001b[?2026l"u8);
        Draw(Reached, "", "> ");
        _turns.HandBack();
        Looks(60);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(next).Status);
    }

    [Fact]
    public void AnErrorOfTheSecondTheUserAskedIn_MayBeFromBefore()
    {
        var turn = Begin();
        Draw("Working on it.", "", "> ");
        Looks(1);
        _turns.TakeOver();
        _now += TimeSpan.FromMilliseconds(700);
        Write("SYSTEM", "ERROR_MESSAGE", "", Reached, DateTimeOffset.FromUnixTimeSeconds(_now.ToUnixTimeSeconds()));
        Submit();
        _turns.HandBack();
        Looks(30);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        Write("SYSTEM", "ERROR_MESSAGE", "again", Reached);
        Looks(1);
        Assert.Equal(WaitAnswer.Quota, _turns.Answer(turn).Status);
    }

    // ---- an Enter of the lead's ----

    private static OutputWatch Output(DrawnText screen, params string[] lines)
    {
        var output = new OutputWatch(Sic.Core.Appearance.ThemeCatalog.Terminal) { Screen = screen };
        output.Add(Encoding.UTF8.GetBytes("\u001b[2J\u001b[H" + string.Join("\r\n", lines)));
        return output;
    }

    [Fact]
    public void AnUpgradePromptJustDrawn_KeepsBackTheLeadsEnter_AndEveryOneAfterIt_BeforeAnyLookCountsIt()
    {
        var guard = new EnterGuard(Output(_screen, "Working on it.", "", "> "), _watch);
        Assert.True(_watch.Before(_screen.Lines()));
        Assert.True(guard.Free());
        Assert.True(guard.FreeAgain());
        var turn = Begin();
        // The first Enter led to it at once; the turn is not said to wait on it for some looks.
        Draw(Upgrade);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        Assert.Equal((true, false, false), (guard.Asks, guard.Free(), guard.FreeAgain()));
        Looks(1);
        Assert.True(_watch.Showing);
        // Gone from one frame, it may only be drawn anew.
        Draw("Working on it.");
        Assert.Equal((false, false), (guard.Asks, guard.FreeAgain()));
        Looks(1);
        Assert.True(guard.FreeAgain());
    }

    [Fact]
    public void AnEnterPressedAgain_WaitsForAWholeFrame_AndAReportedPromptKeepsBackBoth()
    {
        var output = Output(_screen, "Working on it.", "", "> ");
        var guard = new EnterGuard(output, _watch);
        output.Add("\u001b[?2026h"u8);
        Assert.Equal((true, false), (guard.Free(), guard.FreeAgain()));
        output.Add("\u001b[?2026l"u8);
        Assert.True(guard.FreeAgain());
        output.Add("\u001b]7501;state=blocked:kind=permission\u0007"u8);
        Assert.Equal((true, false, false), (guard.Asks, guard.Free(), guard.FreeAgain()));
        // Once the turns were told of that report, it is theirs to judge.
        guard.Heard(output.Prompt);
        Assert.True(guard.Free());
        output.Held = true;
        Assert.Equal((false, false), (guard.Asks, guard.Free()));
        // With nothing to follow, nothing is known against it.
        Assert.True(new EnterGuard(null).FreeAgain());
    }

    [Fact]
    public void ThePromptsWordsInTheAgentsOwnReply_KeepNoMessageBack()
    {
        var turn = Begin();
        Write("MODEL", "PLANNER_RESPONSE", string.Join("\n", Upgrade));
        Draw(Upgrade);
        _turns.Reported(ProgramState.Idle);
        Assert.True(_turns.TryConfirm(turn, _turns.EndGeneration, "Quoted."));
        var guard = new EnterGuard(new OutputWatch(Sic.Core.Appearance.ThemeCatalog.Terminal) { Screen = _screen }, _watch);
        Assert.False(guard.Free());
        Assert.True(_watch.Before(_screen.Lines(), new AgyQuotaRecords(new(_transcript), _turns.Current!)));
        Assert.True(guard.Free());
        var next = Begin("q2w3e4");
        Looks(20);
        // The message's own Enter went by them. One pressed again does not: what stands there now need not be what stood there then.
        Assert.Equal((true, false, WaitAnswer.StillWorking), (guard.Free(), guard.FreeAgain(), _turns.Answer(next).Status));
        // The prompt itself, after that is gone, is no quotation.
        Draw("Working on it.");
        Looks(1);
        Assert.True(guard.FreeAgain());
        Draw(Upgrade);
        Assert.Equal((false, false), (guard.Free(), guard.FreeAgain()));
    }

    /// <summary>A turn whose reply has the prompt's words, which stand on the screen as the lead's next message is about to be sent.</summary>
    private EnterGuard Quoted()
    {
        var turn = Begin();
        Write("MODEL", "PLANNER_RESPONSE", string.Join("\n", Upgrade));
        Draw(Upgrade);
        Looks(2);
        _turns.Reported(ProgramState.Idle);
        Assert.True(_turns.TryConfirm(turn, _turns.EndGeneration, "Quoted."));
        Assert.True(_watch.Before(_screen.Lines(), new AgyQuotaRecords(new(_transcript), _turns.Current!)));
        return new EnterGuard(new OutputWatch(Sic.Core.Appearance.ThemeCatalog.Terminal) { Screen = _screen }, _watch);
    }

    [Fact]
    public void ThePromptInThePlaceOfItsOwnWords_KeepsBackTheFirstEnterToo()
    {
        var guard = Quoted();
        // The lead's line is typed under them, which draws nothing of them again.
        _screen.Add("\u001b[14;1H> go on"u8);
        Assert.True(guard.Free());
        // The very same letters in the same place, with no look and no other screen in between.
        Draw([.. Upgrade, "", "", "", "> go on"]);
        Assert.Equal((true, false, false), (guard.Asks, guard.Free(), guard.FreeAgain()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePromptInThePlaceOfItsOwnWords_BetweenTwoLooks_TakesNoEnter_AndIsToldOnceNothingGoesOn(bool goesOn)
    {
        var guard = Quoted();
        Assert.True(guard.Free());
        var turn = Begin("q2w3e4");
        Looks(3);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        // Between two looks, with none that saw the words gone.
        Draw(Upgrade);
        Assert.Equal((false, false), (guard.Free(), guard.FreeAgain()));
        for (var i = 0; i < 9; i++)
        {
            Looks(1);
            Assert.Equal((false, false), (guard.Free(), guard.FreeAgain()));
            // A key that answers prompts is for it from the first look on; typing is not, as those may still be the agent's words.
            Assert.Equal((true, true, false), (_watch.Showing, _watch.Takes(Answer), _watch.Takes(Typing)));
        }
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        // An agent that goes on only drew its words again.
        if (goesOn) for (var i = 0; i < 5; i++) { Write("MODEL", "GENERIC", "step " + i); Looks(8); }
        else Looks(1);
        Assert.Equal((!goesOn, !goesOn), (_turns.Answer(turn).AsksForUpgrade, _watch.Takes(Typing)));
        Assert.False(guard.FreeAgain());
    }

    private static readonly UserKey Answer = new(MayAnswer: true, Run: 1), Typing = new(MayAnswer: false, Run: 1);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public void TheUsersAnswer_ToThePromptInThePlaceOfItsOwnWords_KeepsTheLead_BeforeTheLeadIsToldOfIt(int looks)
    {
        Quoted();
        var turn = Begin("q2w3e4");
        Looks(3);
        Draw(Upgrade);
        Looks(looks);
        // The lead is told nothing yet.
        Assert.Equal((WaitAnswer.StillWorking, null), (_turns.Answer(turn).Status, _turns.Attention));
        // Before any look saw it, the key waits, and the next look settles it.
        Assert.Equal(looks == 0 ? InputOutcome.Unsure : InputOutcome.BlockedAssist, _turns.UserInput(Answer, () => _watch.Takes(Answer)));
        if (looks == 0)
        {
            Looks(1);
            Assert.Equal(InputOutcome.BlockedAssist, _turns.SettleUnsure(_watch.Showing, _turns.UnsureSince));
        }
        Draw("Working on it.");
        Looks(1);
        Assert.Equal(InputOutcome.BlockedAssist, _turns.UserInput(Answer, () => _watch.Takes(Answer)));
        _now += ChildTurns.UnsureGrace + ChildTurns.AssistGrace;
        Assert.Null(_turns.SettleUnsure(_watch.Showing));
        Assert.Equal((ChildControl.Lead, WaitAnswer.StillWorking), (_turns.Control, _turns.Answer(turn).Status));
    }

    /// <summary>A key into the sub-agent as the window puts it to the turns, with the screen as it is then.</summary>
    private InputOutcome Press(UserKey key) => _turns.UserInput(key, () => _watch.Takes(key, _screen.Lines(), () => new AgyQuotaRecords(new(_transcript), _turns.Current!)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAnswerThatPutsThePromptAway_BeforeAnyLookSawIt_KeepsTheLead(bool inPlaceOfItsWords)
    {
        if (inPlaceOfItsWords) Quoted();
        var turn = Begin("q2w3e4");
        if (!inPlaceOfItsWords) Draw("Working on it.");
        Looks(3);
        Draw(Upgrade);
        Assert.Equal(InputOutcome.BlockedAssist, Press(Answer));
        // Gone with that key: neither a look nor the transcript ever has it.
        Draw("Working on it.");
        Assert.Null(_turns.UnsureSince);
        Looks(1);
        Assert.False(_watch.Showing);
        _now += ChildTurns.UnsureGrace + ChildTurns.AssistGrace;
        Assert.Null(_turns.SettleUnsure(_watch.Showing));
        Assert.Equal((ChildControl.Lead, WaitAnswer.StillWorking, 0), (_turns.Control, _turns.Answer(turn).Status, _turns.Outstanding.Count));
        // With nothing there any more, the next such key is looked into as any is.
        Assert.Equal(InputOutcome.Unsure, Press(Answer));
    }

    [Fact]
    public void AKeyWhereNoPromptStands_OrOnlyTheAgentsOwnWords_OrTypingAtOneNotSeenYet_IsNoAnswer()
    {
        Begin();
        // Quoted in this very turn, and no look yet.
        Write("MODEL", "PLANNER_RESPONSE", string.Join("\n", Upgrade));
        Draw(Upgrade);
        Assert.False(_watch.Takes(Answer, _screen.Lines(), () => new AgyQuotaRecords(new(_transcript), _turns.Current!)));
        Assert.Equal(InputOutcome.Unsure, Press(Answer));
        Draw("Working on it.");
        Assert.False(_watch.Takes(Answer, _screen.Lines()));
        Assert.False(_watch.Takes(Answer, screen: null));
        Draw(Upgrade);
        Assert.False(_watch.Takes(Typing, _screen.Lines()));
    }

    [Fact]
    public void TheWindow_ReadsTheScreen_AsTheKeyIsPressed()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "src", "Sic.App", "MainWindow.Teams.cs"))) root = root.Parent;
        string Source(string file) => File.ReadAllText(Path.Combine(root.FullName, "src", "Sic.App", file));
        Assert.Contains("child.AgyQuota.Takes(key, source.Terminal?.Watch?.Screen?.Lines(), ", Source("MainWindow.Teams.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void TypingWhereItsOwnWordsMayOnlyHaveBeenDrawnAgain_TakesOver()
    {
        Quoted();
        Begin("q2w3e4");
        Looks(3);
        Draw(Upgrade);
        Looks(2);
        Assert.Equal(InputOutcome.TakeOver, _turns.UserInput(Typing, () => _watch.Takes(Typing)));
        Assert.Equal(ChildControl.User, _turns.Control);
    }

    /// <summary>The app's part, which only its window shows: every Enter of a lead's message goes through the guard, inside the terminal's own gate.</summary>
    [Fact]
    public void EveryEnterOfALeadsMessage_IsGuarded()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "src", "Sic.App", "MainWindow.Teams.cs"))) root = root.Parent;
        var teams = File.ReadAllText(Path.Combine(root.FullName, "src", "Sic.App", "MainWindow.Teams.cs"));
        Assert.Contains("new EnterGuard(output, child.Tool == \"agy\" ? child.AgyQuota : null)", teams, StringComparison.Ordinal);
        Assert.Contains("terminal.WriteGuardedAsync(\"\\r\", guard.Free)", teams, StringComparison.Ordinal);
        Assert.Contains("terminal.WriteGuardedAsync(\"\\r\", guard.FreeAgain)", teams, StringComparison.Ordinal);
        Assert.DoesNotContain("terminal.WriteAsync(\"\\r\")", teams, StringComparison.Ordinal);
    }

    // ---- one prompt in another's place ----

    /// <summary>The prompt there is goes, and another comes in the same turn.</summary>
    private void Replace()
    {
        Draw("Working on it.");
        Looks(2);
        Draw(Upgrade);
        Looks(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APromptKeptForAnAnswer_TellsNothingOfTheOneThatCameInItsPlace(bool receipt)
    {
        var turn = Begin();
        Draw(Upgrade);
        Looks(3);
        var first = _turns.ReserveAttention(turn)!;
        Replace();
        var second = _turns.Attention!.Value.Key;
        Assert.NotEqual(first.Key, second);
        var result = _turns.Answer(turn, collect: false);
        Assert.Null(_turns.TellsPrompt(first, receipt, ref result));
        Assert.True(result is { AsksForUpgrade: true, Repeats: true });
        // Nor does a receipt stand for it, and it is still to be told.
        var receipts = new WaitReceipts(new WakeWaits());
        Assert.Null(WaitReceipt.Take(receipts.Give(TeamProtocol.WaitJson(result, _turns.Control), "lead", "c1", 7, _turns, tells: first.Key)));
        Assert.Equal(second, _turns.Attention!.Value.Key);
        // The answer that keeps that one tells of it, once.
        using var now = _turns.KeepAttention(first, turn)!;
        Assert.Equal(second, now.Key);
        result = _turns.Answer(turn, collect: false);
        Assert.Equal(second, _turns.TellsPrompt(now, receipt, ref result));
        Assert.False(result.Repeats);
        Assert.Equal(receipt, _turns.Attention is not null);
    }

    [Fact]
    public void AnotherAnswersPrompt_IsNotKeptAsWell()
    {
        var turn = Begin();
        Draw(Upgrade);
        Looks(3);
        var first = _turns.ReserveAttention(turn)!;
        Assert.Same(first, _turns.KeepAttention(first, turn));
        Replace();
        using var others = _turns.ReserveAttention(turn)!;
        Assert.Null(_turns.KeepAttention(first, turn));
        var result = _turns.Answer(turn, collect: false);
        Assert.Null(_turns.TellsPrompt(null, receipt: false, ref result));
        Assert.True(result.Repeats);
        Assert.Equal(others.Key, _turns.Attention!.Value.Key);
    }

    [Fact]
    public async Task AWaitOnSeveral_KeepsThePromptItGave_AndThenTheOneInItsPlace()
    {
        var turn = Begin();
        using var any = new AnyWait(new WakeWaits(), "lead");
        any.Add("c1", 7, _turns);
        Draw(Upgrade);
        Looks(3);
        Assert.NotNull(await any.NextAsync(TimeSpan.Zero));
        var first = any.Kept!;
        Replace();
        var result = _turns.Answer(turn, collect: false);
        Assert.Null(_turns.TellsPrompt(first, receipt: false, ref result));
        // So the wait looks again.
        Assert.Equal(("c1", _turns, turn), await any.NextAsync(TimeSpan.Zero));
        Assert.Equal(_turns.Attention!.Value.Key, any.Kept!.Key);
        result = _turns.Answer(turn, collect: false);
        Assert.NotNull(_turns.TellsPrompt(any.Kept, receipt: false, ref result));
        Assert.Null(await any.NextAsync(TimeSpan.Zero));
        Assert.Null(any.Kept);
    }

    [Fact]
    public void TheTranscriptsOwnError_CountsAsItsLastRecordAlone()
    {
        var turn = Begin();
        Write("SYSTEM", "ERROR_MESSAGE", "Error: " + Reached, Reached);
        Write("MODEL", "GENERIC", "went on");
        Looks(3);
        Write("SYSTEM", "ERROR_MESSAGE", "Error: the tool failed", "the tool failed");
        Looks(3);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        Write("SYSTEM", "ERROR_MESSAGE", "Error: " + Reached, Reached);
        Looks(1);
        Assert.Equal((WaitAnswer.Quota, "antigravity:3p"), (_turns.Answer(turn).Status, _turns.Answer(turn).Stop!.Pool));
    }

    [Theory]
    [InlineData("Third-party quota reached. Please switch to Gemini models or upgrade your subscription to increase your limits. Resets in 24h15m14s.", true, "1.00:15:14")]
    [InlineData("Error: 5-hour usage limit reached. Resets in 12m.", false, "00:12:00")]
    [InlineData("You've reached your quota limit. Resets in 2h.", false, "02:00:00")]
    public void Message_IsTheWholeSentence(string text, bool thirdParty, string left)
    {
        var sign = AgyQuotaScreen.Message(text)!;
        Assert.Equal((false, thirdParty, TimeSpan.Parse(left, System.Globalization.CultureInfo.InvariantCulture)), (sign.Menu, sign.ThirdParty, sign.ResetsIn!.Value));
    }

    // ---- what is none ----

    [Theory]
    [InlineData("The build failed with: " + Reached)]
    [InlineData("\"" + Reached + "\"")]
    [InlineData("- `" + Reached + "`")]
    [InlineData(Reached + " So I stopped.")]
    [InlineData("Quota limit reached")]
    [InlineData("Usage limit reached. Upgrade your plan")]
    [InlineData("ERROR")]
    [InlineData("ERROR: RESOURCE_EXHAUSTED (code 429)")]
    [InlineData("Upgrade Plan")]
    [InlineData("3p 100% used, resets in 2h")]
    [InlineData("5-hour usage limit reached. Resets in 900h.")]
    public void WordsAboutALimit_AreNoSign(string line)
    {
        var turn = Begin();
        Draw("Reading the report.", line, "", "> ");
        Assert.Null(AgyQuotaScreen.Read(_screen.Lines().Lines));
        Looks(60);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
    }

    [Fact]
    public void WhatTheAgentReadOrWroteItself_IsNoSign()
    {
        var turn = Begin();
        Write("MODEL", "GENERIC", string.Join("\n", Upgrade));
        Draw(Upgrade);
        Looks(30);
        Write("MODEL", "PLANNER_RESPONSE", "It says:\n\n" + Reached);
        Draw(Reached, "", "> ");
        Looks(60);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
    }

    [Fact]
    public void APromptFoundToBeTheAgentsOwnWords_IsTakenBack()
    {
        Begin();
        Draw(Upgrade);
        Looks(3);
        Assert.Equal(ChildState.Blocked, _turns.State);
        // Its reply is written to the transcript only once it is whole.
        Write("MODEL", "PLANNER_RESPONSE", string.Join("\n", Upgrade));
        Looks(5);
        Assert.Equal((ChildState.Working, null), (_turns.State, _turns.Attention));
    }

    [Fact]
    public void APromptWhoseChoiceIsOnlyAnotherColor_CountsAfterMoreLooks()
    {
        var turn = Begin();
        Draw([.. Upgrade.Select(line => line.StartsWith("> ", StringComparison.Ordinal) ? "\u001b[7m  " + line[2..] + "\u001b[0m" : line)]);
        Assert.True(AgyQuotaScreen.Read(_screen.Lines().Lines) is { Menu: true, Chosen: false });
        Looks(1);
        // A key pressed meanwhile is for it already.
        Assert.True(_watch.Showing);
        Looks(3);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        Looks(1);
        Assert.True(_turns.Answer(turn).AsksForUpgrade);
    }

    [Fact]
    public void APrompt_WithNoTranscriptToAsk_CountsAfterMoreLooks_AndAMessageDoesNot()
    {
        var turn = Begin();
        void LooksWithout(int seconds)
        {
            for (var i = 0; i < seconds; i++) { _watch.Look(_turns, _turns.Current!, _turns.EndGeneration, _screen.Lines(), new AgyQuotaRecords(null, _turns.Current!)); _now += AgyQuotaWatch.Every; }
        }
        Draw(Reached, "", "> ");
        LooksWithout(30);
        Draw(Upgrade);
        LooksWithout(4);
        Assert.Equal(WaitAnswer.StillWorking, _turns.Answer(turn).Status);
        LooksWithout(1);
        Assert.True(_turns.Answer(turn).AsksForUpgrade);
        // One that is there and cannot be read says as little.
        Assert.Null(new AgyQuotaRecords(new(Path.Combine(_root, "none.jsonl")), _turns.Current!).Quotes(Upgrade));
    }

    [Fact]
    public void ChoicesApartWithNoneMarked_OrAPromptFarUpTheScreen_AreNoPrompt()
    {
        Draw("Upgrade Plan", "Upgrade", "This is what the first one does.", "It takes two lines.", "Not now");
        Assert.Null(AgyQuotaScreen.Read(_screen.Lines().Lines));
        Draw([.. Upgrade, .. Enumerable.Range(0, 12).Select(i => "step " + i)]);
        Assert.Null(AgyQuotaScreen.Read(_screen.Lines().Lines));
        // In the middle of a frame nothing is judged.
        _screen.Add("\u001b[?2026h"u8);
        Assert.False(_screen.Lines().Settled);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(99)]
    [InlineData(100)]
    public void APoolAtItsLimit_AloneEndsNothing(double used)
    {
        var turn = Begin();
        Draw("Working on it.", "", "> ");
        Looks(120, Pool("3p", used));
        Assert.Equal((WaitAnswer.StillWorking, ChildState.Working), (_turns.Answer(turn).Status, _turns.State));
    }

    [Fact]
    public void TwoOnTheSpentPoolStop_AndTheOneOnAnotherGoesOn()
    {
        var groups = new AgyQuotaGroups([new("Gemini Models", "Gemini 4 Neon", ["gemini"]), new("Claude and GPT models", "Claude Opus 5.5", ["3p"])], _now);
        var reading = new LimitReading(null, null, _now, [Pool("gemini", 40), Pool("3p", 100)]);
        var statuses = new List<string>();
        foreach (var (model, shows) in new[] { ("claude-opus-5-5-high", true), ("Claude Opus 5.5 (Thinking)", true), ("Gemini 4 Neon (High)", false), ("Gemini 4 Neon (High)", true) })
        {
            var (turns, watch, screen) = (new ChildTurns(TurnSignal.StatusAndTranscript, () => _now), new AgyQuotaWatch(() => _now), new DrawnText());
            var turn = turns.Begin(new TurnExpectation("k3m9ab"));
            turns.Reported(ProgramState.Working);
            screen.Add(Encoding.UTF8.GetBytes("\u001b[H" + (shows ? Reached : "Working on it.") + "\r\n\r\n> "));
            for (var i = 0; i < 15 && turns.Current is { Status: TurnStatus.Working } open; i++)
            {
                watch.Look(turns, open, turns.EndGeneration, screen.Lines(), new AgyQuotaRecords(new(_transcript), open), AgyQuotaWatch.PoolOf(model, reading, groups));
                _now += AgyQuotaWatch.Every;
            }
            statuses.Add(turns.Answer(turn).Status);
        }
        // The last shows a message of a pool its model does not draw on.
        Assert.Equal([WaitAnswer.Quota, WaitAnswer.Quota, WaitAnswer.StillWorking, WaitAnswer.StillWorking], statuses);
        Assert.Null(AgyQuotaWatch.PoolOf("some-other-model", reading, groups));
        // A message that names no pool is of the model's own; with no model known, of none.
        var sign = AgyQuotaScreen.Message("5-hour usage limit reached. Resets in 1h.")!;
        Assert.Equal(new QuotaStop(QuotaSource.Log, "antigravity:gemini", _now.AddHours(1)), AgyQuotaWatch.Stop(sign, _now, Pool("gemini", 100)));
        Assert.Equal(new QuotaStop(QuotaSource.Log, null, _now.AddHours(1)), AgyQuotaWatch.Stop(sign, _now, null));
    }

    [Theory]
    [InlineData("5-hour usage limit reached. Resets in 1h.", 61, 9000, 61)]
    [InlineData("Weekly usage limit reached. Resets in 1h.", 61, 58, 58)]
    [InlineData("You've reached your quota limit. Resets in 1h.", 200, 62, 62)]
    // A reading of another window, or an old one, moves nothing.
    [InlineData("5-hour usage limit reached. Resets in 1h.", 200, 61, 60)]
    [InlineData("5-hour usage limit reached. Resets in 1h.", -10, 9000, 60)]
    // Nor does one of a pool the message is not of.
    [InlineData("5-hour third-party usage limit reached. Resets in 1h.", 61, 61, 60)]
    public void TheReset_IsToTheMomentByTheWindowItIsOf(string text, int shortLeft, int longLeft, int left)
    {
        var pool = new QuotaPool("gemini", "gemini", new LimitWindow(100, _now.AddMinutes(shortLeft), UsageLimits.FiveHours), new LimitWindow(100, _now.AddMinutes(longLeft), TimeSpan.FromDays(7)));
        Assert.Equal(_now.AddMinutes(left), AgyQuotaWatch.Stop(AgyQuotaScreen.Message(text)!, _now, pool).ResetsAt!.Value);
    }
}
