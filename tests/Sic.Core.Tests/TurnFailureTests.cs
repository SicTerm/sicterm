using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A Codex turn that failed: its rollout's task_complete alone says so, and Codex reports no rest after it.</summary>
public sealed class TurnFailureTests : IDisposable
{
    private const string Nonce = "a1b2c3", UsageLimit = "usage_limit_exceeded";
    private readonly string _root = Directory.CreateTempSubdirectory("sic-failure-").FullName;
    private readonly string _rollout;
    private DateTimeOffset _now = new(2026, 12, 23, 3, 0, 0, TimeSpan.Zero);
    private readonly ChildTurns _turns;

    public TurnFailureTests()
    {
        _rollout = Path.Combine(_root, "rollout.jsonl");
        _turns = new ChildTurns(TurnSignal.StatusAndTranscript, () => _now);
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    // ---- a made-up rollout in the shape of Codex 0.179.0's ----

    private void Write(params string[] lines) => File.AppendAllText(_rollout, string.Join("\n", lines) + "\n");
    private string Event(object payload) => JsonSerializer.Serialize(new { timestamp = _now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), type = "event_msg", payload });
    private string Started(string id = "t") => Event(new { type = "task_started", turn_id = id });
    private string Asked(string text) => Event(new { type = "user_message", message = text });
    private static string Request(string nonce = Nonce) => "[From Claude Code (lead) #" + nonce + "] Review it.";
    private string Windows(double five, DateTimeOffset fiveResets, double week = 15, string limit = "codex") => Event(new { type = "token_count", rate_limits = new { limit_id = limit,
        primary = new { used_percent = five, window_minutes = 300, resets_at = fiveResets.ToUnixTimeSeconds() }, secondary = new { used_percent = week, window_minutes = 10080, resets_at = _now.AddDays(4).ToUnixTimeSeconds() } } });
    /// <summary>What Codex writes between the plan's last reading and the end at a limit: a reading with no windows.</summary>
    private string NoWindows() => Event(new { type = "token_count", rate_limits = new { limit_id = "premium", primary = (object?)null, secondary = (object?)null } });
    private string Ended(object? error, string? last = null) => Event(new { type = "task_complete", root_turn_id = "t", turn_id = "t", last_agent_message = last, error, started_at = 1, completed_at = 2, duration_ms = 1, time_to_first_token_ms = 1 });
    private static object Error(object? info, string message = "It stopped.") => new { message, codex_error_info = info };

    private string Begin(string nonce = Nonce)
    {
        var turn = _turns.Begin(new TurnExpectation(nonce, File.Exists(_rollout) ? new FileInfo(_rollout).Length : 0));
        _turns.Reported(ProgramState.Working);
        return turn;
    }

    /// <summary>
    /// Codex was interrupted, and answers of the terminal's about its colors stood in its input when the lead's next message came: the message as Codex
    /// 0.179.0 recorded it, its escape characters gone. The turn is found and ended all the same; anything else in front is no lead's line.
    /// </summary>
    [Theory]
    [InlineData(@"]10;rgb:e3e3/ebeb/f0f0\]11;rgb:0101/1717/2626\", true)]
    [InlineData("\x1b]10;rgb:e3e3/ebeb/f0f0\x1b\\\x1b]11;rgb:0101/1717/2626\x1b\\", true)]
    [InlineData(@"]11;rgb:0101/1717/2626\", true)]
    [InlineData(@"x]11;rgb:0101/1717/2626\", false)]
    [InlineData(@"]11;rgb:0101/1717/2626\ x", false)]
    [InlineData(@"]11;rgb:0101/1717\", false)]
    [InlineData(@"]11;rgb:0101/1717/2626", false)]
    [InlineData(@"]12;rgb:0101/1717/2626\", false)]
    [InlineData(@"]11;#011726\", false)]
    [InlineData("Quoted: ", false)]
    public async Task AMessageBehindTheTerminalsColors_IsTheLeads(string before, bool its)
    {
        Assert.Equal(its, TranscriptTail.Requests(before + Request(), Nonce));
        var pointer = "[From Claude Code (lead) -> Reviewer] Follow-up: Go on - full message at C:\\briefs\\reviewer-followup-" + Nonce + ".md; read it and follow its instructions.";
        Assert.Equal(its, TranscriptTail.Requests(before + pointer, Nonce));
        Assert.Equal(its, Sic.Core.Sessions.ConversationTitles.IsTaskPointer(before + pointer));
        Assert.Equal(its ? "Reviewer: Go on" : null, Sic.Core.Sessions.ConversationTitles.FromTaskPointer(before + pointer));
        Begin();
        Write(Started(), Asked(before + Request()), NoWindows(), Ended(Error(UsageLimit)));
        Assert.Equal(its ? "rate_limit" : null, await Look());
    }

    private Task<string?> Look() => TurnFailure.TakeAsync(new LocalChildReads("codex", new(_rollout)), _turns, _turns.Current!, _turns.EndGeneration);

    // ---- the usage limit ----

    [Fact]
    public async Task AUsageLimit_EndsTheTurnWithNoReport_AndASendWorksAfterTheReset()
    {
        var resets = _now.AddMinutes(40);
        var turn = Begin();
        Write(Started(), Asked(Request()), Windows(99, resets), Event(new { type = "agent_message", message = "Looking." }));
        Assert.Null(await Look());
        Assert.Equal((ChildState.Working, false), (_turns.State, _turns.Settling));
        // Not the file's last line, either: Codex may note its settings after it.
        Write(Windows(100, resets), NoWindows(), Ended(Error(UsageLimit)), Event(new { type = "thread_settings_applied" }));
        Assert.Equal("rate_limit", await Look());
        Assert.Equal((TurnStatus.Quota, new QuotaStop(QuotaSource.Log, "chatgpt:all", resets)), (_turns.Current!.Status, _turns.Current.Quota));
        // The lead is woken for it as for any ended turn.
        Assert.Equal((ChildControl.Lead, turn), (_turns.Control, Assert.Single(_turns.Uncollected).Id));
        Assert.Equal((WaitAnswer.Quota, ChildState.Quota), (_turns.Answer(turn).Status, _turns.State));

        Assert.Equal(TeamRefusal.QuotaStopped, Send().Reason);
        _now = resets.AddSeconds(-1);
        Assert.Equal(ChildState.Quota, _turns.State);
        _now = resets;
        Assert.True(Send().Allowed);
        // The earlier end is not the next turn's.
        Begin("d4e5f6");
        Assert.Null(await Look());
        Write(Started(), Asked(Request("d4e5f6")), Ended(null, "Fine."));
        Assert.Null(await Look());
        Assert.Equal(TurnStatus.Working, _turns.Current!.Status);

        TeamDecision Send() => TeamPolicy.Send(true, new TeamCaller("lead", "claude", IsChild: false, DirectOn: true), new ChildFacts("c", "lead", _turns.State, _turns.Control));
    }

    [Fact]
    public async Task AUsageLimitWithNoResetKnown_StaysUntilTheUserTakesOver()
    {
        Begin();
        Write(Started(), Asked(Request()), NoWindows(), Ended(Error(UsageLimit)));
        Assert.Equal("rate_limit", await Look());
        Assert.Equal(new QuotaStop(QuotaSource.Log, null, null), _turns.Current!.Quota);
        _now = _now.AddDays(30);
        Assert.Equal(ChildState.Quota, _turns.State);
        _turns.TakeOver();
        _turns.HandBack();
        Assert.Equal(ChildState.Idle, _turns.State);
    }

    /// <summary>A request the user made again after taking over: the earlier one, of the same turn of the sub-agent's, read another window near its limit.</summary>
    [Fact]
    public void WhichWindow_IsReadFromTheFailedRequestAlone()
    {
        var soon = _now.AddHours(1);
        var (known, unknown) = (new QuotaStop(QuotaSource.Log, "chatgpt:all", soon), new QuotaStop(QuotaSource.Log, null, null));
        string[] earlier = [Started("first"), Windows(96, soon), Event(new { type = "task_complete", turn_id = "first" })], failed = [NoWindows(), Ended(Error(UsageLimit))];
        QuotaStop Of(params string[] lines) { File.WriteAllLines(_rollout, lines); return QuotaSignals.FromCodexFailure(_rollout, _now); }
        Assert.Equal(unknown, Of([.. earlier, Started(), .. failed]));
        Assert.Equal(known, Of([.. earlier, Started(), Windows(97, soon), .. failed]));
        Assert.Equal(unknown, Of([.. earlier, .. failed]));
        // A long one, whose start is further back than is read; and one where another's is all there is.
        var work = Event(new { type = "agent_message", message = new string('x', 300 * 1024) });
        Assert.Equal(known, Of([Started(), work, Windows(97, soon), .. failed]));
        Assert.Equal(unknown, Of([Started(), work, .. earlier, .. failed]));
    }

    [Fact]
    public void WhichWindow_IsSaidOnlyWhenOneAloneWasNearItsLimit_AsTheTurnFailed()
    {
        var (soon, week) = (_now.AddHours(1), _now.AddDays(4));
        var (began, unknown) = (_now, new QuotaStop(QuotaSource.Log, null, null));
        QuotaStop At(DateTimeOffset resets) => new(QuotaSource.Log, "chatgpt:all", resets);
        QuotaStop Of(params string[] lines) { File.WriteAllLines(_rollout, [Started(), .. lines, NoWindows(), Ended(Error(UsageLimit))]); return QuotaSignals.FromCodexFailure(_rollout, began); }
        Assert.Equal(At(week), Of(Windows(40, soon, 100)));
        // Codex stops by its own count: the reading before may still be short of 100.
        Assert.Equal(At(soon), Of(Windows(95, soon)));
        // Two of them, none, or another model's: which it was is not known.
        Assert.Equal(unknown, Of(Windows(100, soon, 95)));
        Assert.Equal(unknown, Of(Windows(100, soon, 100)));
        Assert.Equal(unknown, Of(Windows(60, soon)));
        Assert.Equal(unknown, Of(Windows(100, soon, limit: "codex_other_model")));
        Assert.Equal(unknown, Of());
        // A reading of work after the end is not the turn's.
        File.AppendAllLines(_rollout, [Windows(95, soon)]);
        Assert.Equal(unknown, QuotaSignals.FromCodexFailure(_rollout, began));

        // A turn that went on past a window's reset: that window is not what stopped it, and nothing says whether the week's was.
        foreach (var reading in new[] { Windows(100, soon), Windows(40, soon, 92) })
        {
            _now = soon.AddMinutes(1);
            Assert.Equal(unknown, Of(reading));
            _now = began;
        }
        // One made in an earlier turn: others have used the plan since.
        var earlier = Windows(40, soon, 95);
        began = _now = _now.AddMinutes(20);
        Assert.Equal(unknown, Of(earlier));
    }

    [Fact]
    public async Task APromptStillReported_TakesNoSendAfterTheReset_UntilTheAgentRestsOrTheUserStepsIn()
    {
        var resets = _now.AddMinutes(40);
        foreach (var user in new[] { false, true })
        {
            var turn = Begin();
            Write(Started(), Asked(Request()), Windows(100, resets));
            _turns.Reported(ProgramState.Blocked, "question");
            Write(NoWindows(), Ended(Error(UsageLimit)));
            Assert.Equal("rate_limit", await Look());
            Assert.Equal((WaitAnswer.Quota, ChildState.Quota), (_turns.Answer(turn).Status, _turns.State));
            _now = resets.AddSeconds(1);
            Assert.Equal(ChildState.Blocked, _turns.State);
            if (user) { _turns.TakeOver(); _turns.HandBack(); } else _turns.Reported(ProgramState.Idle);
            Assert.Equal(ChildState.Idle, _turns.State);
            File.Delete(_rollout);
            resets = _now.AddMinutes(40);
        }
        // One the agent reports while the user has it is a new one.
        Begin();
        Write(Started(), Asked(Request()), Ended(Error(UsageLimit)));
        Assert.NotNull(await Look());
        _turns.TakeOver();
        _turns.Reported(ProgramState.Blocked, "question");
        _turns.HandBack();
        Assert.Equal(ChildState.Blocked, _turns.State);
    }

    [Fact]
    public void ALeadIsTold_ThatASendIsAllowedOnceLsShowsTheSubAgentIdle()
    {
        var wait = TeamMcpServer.Tools().Single(tool => tool!["name"]!.GetValue<string>() == TeamProtocol.Wait)!["description"]!.GetValue<string>();
        Assert.All(new[] { QuotaAnswer.Next, TeamSkill.Text, wait }, words => Assert.Contains("until ls shows it idle, after the reset", words));
    }

    // ---- the plan's own reading ----

    [Fact]
    public async Task ThePlansOwnReading_LetsTheSubAgentGoOn_OnlyOnceTheLimitHasReset()
    {
        var stopped = _now;
        LimitWindow Five(double used, DateTimeOffset resets) => new(used, resets, UsageLimits.FiveHours);
        LimitWindow Week(double used, DateTimeOffset resets) => new(used, resets, UsageLimits.SevenDays);
        bool Reset(LimitWindow? five, LimitWindow? week, DateTimeOffset now) => QuotaSignals.ResetSince(new(five, week, now), stopped, now);
        var (soon, later) = (stopped.AddMinutes(40), stopped.AddMinutes(41));
        var days = stopped.AddDays(4);
        // As it was read before the stop: over when what was near its limit has run out.
        Assert.False(Reset(Five(99, soon), Week(34, days), stopped.AddMinutes(39)));
        Assert.True(Reset(Five(99, soon), Week(34, days), later));
        Assert.False(Reset(Five(99, soon), Week(95, days), later));
        // One that had run out before the stop is not what stopped it.
        Assert.False(Reset(Five(99, stopped.AddMinutes(-1)), Week(34, days), later));
        // An old reading written again, with nothing near its limit.
        Assert.False(Reset(Five(40, soon), Week(15, days), stopped.AddMinutes(20)));
        Assert.False(Reset(Five(40, soon), Week(15, days), later));
        // A limit reset early, and by its time: a window that began since. Not while another still holds.
        Assert.True(Reset(Five(1, stopped.AddMinutes(2).AddHours(5)), Week(0, stopped.AddMinutes(2).AddDays(7)), stopped.AddMinutes(3)));
        Assert.True(Reset(Five(4, later.AddHours(5)), Week(34, days), later.AddMinutes(1)));
        Assert.False(Reset(Five(4, later.AddHours(5)), Week(100, days), later.AddMinutes(1)));
        // A window, or a reading, that is yet to come tells of no reset; one that begins as it is read does.
        var soonAfter = stopped.AddMinutes(3);
        Assert.False(Reset(Five(0, soonAfter.AddMinutes(1).AddHours(5)), Week(15, days), soonAfter));
        Assert.True(Reset(Five(0, soonAfter.AddHours(5)), Week(15, days), soonAfter));
        Assert.False(QuotaSignals.ResetSince(new(Five(0, soonAfter.AddHours(5)), null, soonAfter.AddMinutes(1)), stopped, soonAfter));
        // The same of a window that has run out: a reading dated later than now shows nothing.
        Assert.True(QuotaSignals.ResetSince(new(Five(99, soon), Week(34, days), later), stopped, later));
        Assert.False(QuotaSignals.ResetSince(new(Five(99, soon), Week(34, days), later.AddSeconds(1)), stopped, later));
        // Nor one that began as the turn stopped.
        Assert.False(Reset(Five(0, stopped.AddHours(5)), Week(15, days), soonAfter));
        // Windows with no length tell of no beginning.
        Assert.False(Reset(new(4, later.AddHours(5), TimeSpan.Zero), null, later.AddMinutes(1)));

        var turn = Begin();
        Assert.Equal(LimitLook.None, QuotaSignals.LookAt(shown: false, _turns.State, TimeSpan.MaxValue));
        Assert.False(_turns.QuotaReset(turn));
        Write(Started(), Asked(Request()), NoWindows(), Ended(Error(UsageLimit)));
        Assert.NotNull(await Look());
        Assert.False(_turns.QuotaReset("another"));
        Assert.Equal(ChildState.Quota, _turns.State);
        // Held with no reset known: the plan is looked at now and then, and what it shows takes Limit reached off.
        Assert.Equal(LimitLook.ReadPlan, QuotaSignals.LookAt(shown: true, _turns.State, QuotaSignals.PlanLookEvery));
        Assert.Equal(LimitLook.None, QuotaSignals.LookAt(shown: true, _turns.State, TimeSpan.FromSeconds(1)));
        Assert.True(_turns.QuotaReset(turn));
        Assert.Equal(LimitLook.TakeOff, QuotaSignals.LookAt(shown: true, _turns.State, TimeSpan.Zero));
        // The turn stays what it was; the next stops for itself.
        Assert.Equal((ChildState.Idle, WaitAnswer.Quota), (_turns.State, _turns.Answer(turn).Status));
        Assert.False(_turns.QuotaReset(turn));
        Begin("d4e5f6");
        Write(Started(), Asked(Request("d4e5f6")), NoWindows(), Ended(Error(UsageLimit)));
        Assert.NotNull(await Look());
        Assert.Equal(ChildState.Quota, _turns.State);
    }

    /// <summary>The app's part, which no test here runs: Limit reached is looked at with the presence timer.</summary>
    [Fact]
    public void TheApp_LooksAtLimitsByItself_AndByCodexsReadingAlone()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "src", "Sic.App", "MainWindow.Teams.cs"))) root = root.Parent;
        string Source(string file) => File.ReadAllText(Path.Combine(root.FullName, "src", "Sic.App", file));
        // Only Codex's reading says whose it is: Claude Code's may be another account's, and frees no stop.
        var teams = Source("MainWindow.Teams.cs");
        var reset = teams[teams.IndexOf("private void TakeQuotaReset(", StringComparison.Ordinal)..];
        reset = reset[..reset.IndexOf("turns.QuotaReset(turn.Id)", StringComparison.Ordinal)];
        Assert.Contains("child is not { Tool: \"codex\", Turns:", reset);
        Assert.DoesNotContain("ClaudePlan", reset);
        var tick = Source("MainWindow.cs");
        Assert.Contains("RefreshLimitsReached();", tick[tick.IndexOf("_presenceTimer.Tick +=", StringComparison.Ordinal)..tick.IndexOf("_presenceTimer.Stop();", StringComparison.Ordinal)]);
    }

    [Fact]
    public async Task TheMessagesWords_AreNeverRead()
    {
        Begin();
        Write(Started(), Asked(Request()), Windows(100, _now.AddHours(1)), Ended(Error("server_overloaded", "usage_limit_exceeded: You've hit your usage limit.")));
        Assert.Equal("unknown", await Look());
        Assert.Equal((TurnStatus.Error, "unknown"), (_turns.Current!.Status, _turns.Current.Error));
        Assert.DoesNotContain("usage", JsonSerializer.Serialize(_turns.Answer(_turns.Current.Id)));
    }

    // ---- any other error ----

    [Theory]
    [InlineData("\"unauthorized\"", "authentication_failed")]
    [InlineData("\"context_window_exceeded\"", "unknown")]
    [InlineData("{\"http_connection_failed\":{\"http_status_code\":502}}", "unknown")]
    [InlineData("null", "unknown")]
    public async Task AnotherErrorWithNoLastMessage_EndsTheTurnAsError_AndASendWorks(string info, string error)
    {
        var turn = Begin();
        Write(Started(), Asked(Request()), Event(new { type = "agent_message", message = "Looking." }), Ended(Error(JsonDocument.Parse(info).RootElement)));
        Assert.Equal(error, await Look());
        Assert.Equal((TurnStatus.Error, error, (QuotaStop?)null), (_turns.Current!.Status, _turns.Current.Error, _turns.Current.Quota));
        Assert.Contains(_turns.Uncollected, item => item.Id == turn);
        Assert.Equal((WaitAnswer.Error, ChildState.Idle), (_turns.Answer(turn).Status, _turns.State));
    }

    [Fact]
    public async Task AnErrorWithALastMessage_IsAnAnswer_ButAUsageLimitNever()
    {
        Begin();
        Write(Started(), Asked(Request()), Ended(Error("unauthorized"), "Two findings."));
        Assert.Null(await Look());
        var marked = TranscriptTail.MarkedReply("codex", new(_rollout), new(Nonce))!;
        Assert.Equal(("Two findings.", true, (string?)null), (marked.Reply, marked.Closed, marked.Failure));
        File.Delete(_rollout);
        Write(Started(), Asked(Request()), Ended(Error(UsageLimit), "Half of it."));
        Assert.Equal("rate_limit", await Look());
        Assert.Equal(TurnStatus.Quota, _turns.Current!.Status);
    }

    [Fact]
    public async Task AFailureFollowedByMoreWork_EndsNothing()
    {
        Begin();
        Write(Started(), Asked(Request()), Ended(Error(UsageLimit)), Started());
        Assert.Null(await Look());
        Assert.Equal(TurnStatus.Working, _turns.Current!.Status);
    }

    // ---- held by the user, and the sub-agent's own ----

    [Theory]
    [InlineData(UsageLimit, TurnStatus.Quota)]
    [InlineData("unauthorized", TurnStatus.Error)]
    public async Task ATurnTheUserHolds_IsLeftAlone_AndEndsAtTheHandBack(string info, TurnStatus status)
    {
        var turn = Begin();
        Write(Started(), Asked(Request()));
        _turns.TakeOver();
        Write(Windows(100, _now.AddHours(1)), Ended(Error(info)));
        Assert.Null(await Look());
        Assert.Equal("taken_over", _turns.Answer(turn).Status);
        Assert.Empty(_turns.Uncollected);
        _turns.HandBack();
        Assert.NotNull(await Look());
        // As with a hook's report, only an error says that the user helped.
        Assert.Equal((turn, status, status == TurnStatus.Error ? TurnTakeover.Assisted : null), (_turns.Current!.Id, _turns.Current.Status, _turns.Current.Takeover));
    }

    [Fact]
    public async Task AfterAHandBack_TheUsersNewestRequestDecides_OnceItIsThere()
    {
        Begin();
        Write(Started(), Asked(Request()), Ended(Error("unauthorized")));
        _turns.TakeOver();
        _now = _now.AddSeconds(5);
        _turns.UserSubmitted();
        _turns.HandBack();
        // The transcript has not the user's request yet, so the failure before it settles nothing.
        Assert.Null(await Look());
        Write(Started(), Asked("Try again."));
        Assert.Null(await Look());
        Write(Windows(100, _now.AddHours(1)), Ended(Error(UsageLimit)));
        Assert.Equal("rate_limit", await Look());
        Assert.Equal(TurnStatus.Quota, _turns.Current!.Status);
    }

    [Fact]
    public async Task ATurnOfItsOwn_EndsByWhatItWroteSinceItBegan_AndAfterAPlaceReadLateOnlyWithItsStart()
    {
        Begin();
        Write(Started(), Asked(Request()), Ended(null, "Done."));
        _turns.Reported(ProgramState.Idle);
        Assert.True(_turns.TranscriptAt(new FileInfo(_rollout).Length, TranscriptTail.Stamp("codex", new(_rollout)), _turns.EndGeneration));
        Assert.True(_turns.TryConfirm(_turns.Current!.Id, _turns.EndGeneration, "Done."));
        _now = _now.AddMinutes(1);
        _turns.Reported(ProgramState.Working);
        Assert.True(_turns.Current!.Self);
        Assert.Null(await Look());
        var before = new FileInfo(_rollout).Length;
        Write(Started(), Windows(100, _now.AddHours(1)));
        var within = new FileInfo(_rollout).Length;
        Write(Ended(Error(UsageLimit)));
        Assert.Equal("rate_limit", await Look());
        Assert.Equal((true, TurnStatus.Quota), (_turns.Current!.Self, _turns.Current.Status));

        // Begun with no place known, and one read later: a failure alone may be of a turn before, one that began after that place too is not.
        Assert.Equal((TurnStatus.Working, null), await LateAsync(within));
        Assert.Equal((TurnStatus.Quota, "rate_limit"), await LateAsync(before));
        // The start of an earlier turn that ended is not that of the one that failed.
        Write(Started(), Ended(null, "Fine."), Ended(Error(UsageLimit)));
        Assert.Equal((TurnStatus.Working, null), await LateAsync(before));

        async Task<(TurnStatus, string?)> LateAsync(long place)
        {
            var other = new ChildTurns(TurnSignal.StatusAndTranscript, () => _now);
            other.End(other.Begin(), byUser: false);
            other.Reported(ProgramState.Idle);
            other.Reported(ProgramState.Working);
            Assert.True(other.Current is { Self: true, SelfStart: null });
            Assert.True(other.SelfStarted(other.Current!.Id, place, TranscriptTail.Stamp("codex", new(_rollout))));
            var failure = await TurnFailure.TakeAsync(new LocalChildReads("codex", new(_rollout)), other, other.Current, other.EndGeneration);
            return (other.Current.Status, failure);
        }
    }

    [Fact]
    public async Task ARead_ThatFoundTheFailureTooFarBackForTheRegularLook_EndsTheTurnByIt()
    {
        var turn = Begin();
        Write(Started(), Asked(Request()), Ended(Error(UsageLimit), "Half of it."), Event(new { type = "thread_settings_applied", note = new string('x', 80 * 1024) }));
        Assert.Null(await Look());
        IChildReads reads = new LocalChildReads("codex", new(_rollout));
        var answer = (await reads.MarkedAsync(new(Nonce)))!;
        Assert.Equal(("Half of it.", "rate_limit"), (answer.Reply, answer.Failure));
        Assert.False(await TurnFailure.EndAsync(reads, _turns, _turns.Current!, _turns.EndGeneration - 1, answer.Failure!));
        Assert.True(await TurnFailure.EndAsync(reads, _turns, _turns.Current!, _turns.EndGeneration, answer.Failure!));
        Assert.Equal(WaitAnswer.Quota, _turns.Answer(turn).Status);
    }

    [Fact]
    public async Task WorkOfItsOwnAfterAFailedTurn_IsNotEndedByThatFailure()
    {
        Begin();
        Write(Started(), Asked(Request()), Ended(Error("unauthorized")));
        Assert.NotNull(await Look());
        // Reported before its first record is written.
        _now = _now.AddMinutes(1);
        _turns.Reported(ProgramState.Working);
        Assert.True(_turns.Current!.Self);
        Assert.Null(await Look());
        Write(Started(), Ended(Error("unauthorized")));
        Assert.NotNull(await Look());
        Assert.Equal((true, TurnStatus.Error), (_turns.Current!.Self, _turns.Current.Status));
    }

    [Fact]
    public async Task ALookOvertakenByAChange_EndsNothing()
    {
        Begin();
        Write(Started(), Asked(Request()), Ended(Error("unauthorized")));
        var before = _turns.EndGeneration;
        _turns.TakeOver();
        _turns.HandBack();
        Assert.Null(await TurnFailure.TakeAsync(new LocalChildReads("codex", new(_rollout)), _turns, _turns.Current!, before));
        Assert.Equal(TurnStatus.Working, _turns.Current!.Status);
    }
}
