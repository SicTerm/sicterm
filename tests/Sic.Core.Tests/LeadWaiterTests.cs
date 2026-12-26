using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// A Claude Code lead's carrier (<see cref="LeadWaiters"/>): which of its hooks waits, when Claude Code would take a wake by it, what became of one, how a turn
/// stands by the transcript (<see cref="TranscriptTail.ClaudeRest"/>), and <c>sic hook lead</c> itself.
/// </summary>
public sealed class LeadWaiterTests : IDisposable
{
    private const string First = "11111111-2222-4333-8444-555555555555", Second = "66666666-7777-4888-9999-000000000000";
    private const int Lead = 4242, Copy = 5151;
    private readonly string _path = Path.Combine(Path.GetTempPath(), "sic-lead-waiter-" + Guid.NewGuid().ToString("N") + ".jsonl");
    private readonly LeadWaiters _hooks;
    /// <summary>Now, in seconds, by the counter hooks are ordered by.</summary>
    private double _now = 1000;

    public LeadWaiterTests() => _hooks = new(First, _ => TranscriptTail.ClaudeRest(new TranscriptSource(_path)), () => Ticks(_now));

    public void Dispose() => File.Delete(_path);

    private static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);

    private LeadReport Report(LeadHook hook, string session = First, int? process = Lead, double? at = null) => new(hook, session, null, Ticks(at ?? _now), process);

    /// <summary>A hook that runs now, a second after what was before.</summary>
    private LeadWaiter? Hook(LeadHook hook, string session = First, int? process = Lead)
    {
        _now++;
        return _hooks.Arrive(Report(hook, session, process));
    }

    /// <summary>What the carrier says once a hook's time to settle has passed.</summary>
    private async Task<WakeHold?> HoldsAsync()
    {
        _now += 10;
        return await _hooks.HoldsAsync(CancellationToken.None);
    }

    private void Write(params string[] records) => File.AppendAllText(_path, string.Concat(records.Select(record => record + "\n")));

    private const string Asked = """{"type":"user","message":{"role":"user","content":"Start two builders."}}""", Said = """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Started."}]}}""",
        Calls = """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"x","input":{}}]}}""", Result = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"ok"}]}}""",
        Hooks = """{"type":"system","subtype":"stop_hook_summary"}""", Over = """{"type":"system","subtype":"turn_duration","durationMs":1200}""", Interrupted = """{"type":"user","message":{"role":"user","content":[{"type":"text","text":"[Request interrupted by user]"}]}}""",
        Failed = """{"type":"assistant","isApiErrorMessage":true,"error":"server_error","message":{"role":"assistant","content":[{"type":"text","text":"API Error: 500"}]}}""",
        Limit = """{"type":"assistant","isApiErrorMessage":true,"error":"rate_limit","message":{"role":"assistant","content":[{"type":"text","text":"You've hit your limit"}]}}""";

    // ---- which hook waits ----

    [Fact]
    public void OnlyTheNewestHookWaits_AndTheOneBeforeEndsUnseen()
    {
        var prompt = Hook(LeadHook.Prompt)!;
        var stop = Hook(LeadHook.Stop)!;
        Assert.Same(stop, _hooks.Current);
        Assert.True(prompt.Answer is { IsCompletedSuccessfully: true, Result: null });
        Assert.False(stop.Answer.IsCompleted);
        // One that was held up on its way changes nothing.
        Assert.Null(_hooks.Arrive(Report(LeadHook.Prompt, at: _now - 0.5)));
        Assert.Same(stop, _hooks.Current);
        // Its connection ends: none waits. The end of one replaced says nothing.
        Assert.False(_hooks.Gone(prompt));
        Assert.True(_hooks.Gone(stop));
        Assert.Null(_hooks.Current);
        var last = Hook(LeadHook.Prompt)!;
        _hooks.End();
        Assert.True(last.Answer is { IsCompletedSuccessfully: true, Result: null });
    }

    [Fact]
    public async Task ALateStop_OfAConversationThePaneHasLeft_ChangesNothing()
    {
        Hook(LeadHook.Stop);
        Assert.Null(Hook(LeadHook.Moved, Second));
        Assert.Null(_hooks.Current);
        var current = Hook(LeadHook.Prompt, Second);
        Assert.NotNull(current);
        Assert.Null(Hook(LeadHook.Stop, First));
        Assert.Same(current, _hooks.Current);
        Assert.False(current.Answer.IsCompleted);
        Write(Asked, Said, Over);
        Assert.Null(await HoldsAsync());
    }

    [Fact]
    public async Task ACopyInTheBackground_NeitherTakesTheHooksPlace_NorEndsIt()
    {
        var own = Hook(LeadHook.Stop);
        Write(Asked, Said, Over);
        // /fork: another process with the pane's variables says it began, was asked and has replied.
        foreach (var hook in new[] { LeadHook.Moved, LeadHook.Prompt, LeadHook.Stop }) Assert.Null(Hook(hook, Second, Copy));
        Assert.Null(Hook(LeadHook.Stop, First, process: null));
        Assert.Same(own, _hooks.Current);
        Assert.Null(await HoldsAsync());
        // /branch moves the pane itself: the same process, so the hook of before ends.
        Hook(LeadHook.Moved, Second);
        Assert.True(own!.Answer is { IsCompletedSuccessfully: true, Result: null });
        Assert.NotNull(Hook(LeadHook.Prompt, Second));
    }

    [Fact]
    public void AKnownChangeOfConversation_EndsTheOldOnesHook_AndLeavesTheNewOnes()
    {
        var old = Hook(LeadHook.Stop)!;
        _hooks.InSession(First);
        Assert.False(old.Answer.IsCompleted);
        _hooks.InSession(Second);
        Assert.True(old.Answer is { IsCompletedSuccessfully: true, Result: null });
        Assert.Null(_hooks.Current);
        Assert.Null(Hook(LeadHook.Stop, First));

        // The hooks were first to tell: what is learned of the pane later is no news, nor is the same said again.
        var hooks = new LeadWaiters(First, _ => LeadRest.Ended, () => Ticks(_now));
        hooks.Arrive(Report(LeadHook.Stop, at: 10));
        hooks.Arrive(Report(LeadHook.Moved, Second, at: 11));
        var current = hooks.Arrive(Report(LeadHook.Prompt, Second, at: 12));
        hooks.InSession(First);
        hooks.InSession(Second);
        Assert.Same(current, hooks.Current);
    }

    [Fact]
    public void AHookDatedAheadOfNow_ShutsNoneOut()
    {
        var own = Hook(LeadHook.Stop);
        Assert.Null(_hooks.Arrive(Report(LeadHook.Prompt, at: _now + 3600)));
        Assert.Same(own, _hooks.Current);
        Assert.NotNull(Hook(LeadHook.Prompt));
        // The counter is the PC's own, whatever its clock is set to.
        var before = Stopwatch.GetTimestamp();
        Assert.InRange(LeadReport.Read(LeadReport.Of($$"""{"session_id":"{{First}}","hook_event_name":"Stop"}""", Stopwatch.GetTimestamp(), Lead)!)!.At, before, Stopwatch.GetTimestamp());
    }

    // ---- when it can be let go ----

    [Fact]
    public async Task ALeadIsWoken_OnceItsTurnIsOver_AndNoSooner()
    {
        Assert.Equal(WakeReason.NoHook, (await HoldsAsync())!.Reason);
        Hook(LeadHook.Prompt);
        Assert.Equal(new WakeHold(WakeReason.TranscriptUnknown), await HoldsAsync());
        Write(Asked, Calls, Result);
        Assert.Equal(new WakeHold(WakeReason.Working), await HoldsAsync());
        Write(Said, Hooks, Over);
        Hook(LeadHook.Stop);
        // Its last records, or a Stop hook that has the turn go on, may still be on their way.
        Assert.Equal(new WakeHold(WakeReason.Working), await _hooks.HoldsAsync(CancellationToken.None));
        Assert.Null(await HoldsAsync());
    }

    [Fact]
    public async Task ATurnAStopHookContinued_IsNotOver_AndEscLeavesItToTheClick()
    {
        Hook(LeadHook.Prompt);
        Write(Asked, Said);
        var stop = Hook(LeadHook.Stop);
        // Another Stop hook of the user's had Claude go on: no hook tells of that.
        Write(Hooks, """{"type":"user","isMeta":true,"message":{"role":"user","content":"Stop hook feedback: run the tests."}}""", Calls, Result);
        Assert.Equal(new WakeHold(WakeReason.Working), await HoldsAsync());
        // Esc: no hook tells of that either, and this one waits on.
        Write(Interrupted);
        Assert.Same(stop, _hooks.Current);
        Assert.Equal(new WakeHold(WakeReason.Stopped, Caution: true), await HoldsAsync());
        // The next message, and its end.
        Hook(LeadHook.Prompt);
        Write(Asked, Said, Hooks, Over);
        Assert.Null(await HoldsAsync());
    }

    [Fact]
    public async Task AFault_HoldsWhileItIsTheLastWord_AndNoOldReadBringsItBack()
    {
        Hook(LeadHook.Prompt);
        Write(Asked, Limit, Over);
        Assert.Equal(new WakeHold(WakeReason.LeadQuota), await HoldsAsync());
        // The next turn ends well while a read from before it is still on its way.
        using var read = new ManualResetEventSlim();
        var stale = new LeadWaiters(First, _ => { read.Wait(TimeSpan.FromSeconds(10)); return LeadRest.Quota; }, () => Ticks(_now));
        stale.Arrive(Report(LeadHook.Prompt, at: _now - 5));
        var asked = stale.HoldsAsync(CancellationToken.None);
        stale.Arrive(Report(LeadHook.Stop));
        read.Set();
        Assert.Equal(new WakeHold(WakeReason.Working), await asked);
        // Nothing of the fault is kept: the transcript as it is now is all that counts.
        Hook(LeadHook.Prompt);
        Write(Asked, Said, Over);
        Hook(LeadHook.Stop);
        Assert.Null(await HoldsAsync());
    }

    [Fact]
    public async Task AConversationTakenUpAgain_NeverWakesByItself_WhereItsLastTurnDidNotEnd()
    {
        Write(Asked, Calls);
        Hook(LeadHook.Resume);
        Assert.Equal(new WakeHold(WakeReason.Stopped, Caution: true), await HoldsAsync());
        Write(Result, Said, Over);
        Assert.Null(await HoldsAsync());
        // One picked in the pane, that is not the pane's own yet, is not waited on.
        _now++;
        Assert.Null(_hooks.Arrive(Report(LeadHook.Resume, Second), waits: false));
        Assert.Null(_hooks.Current);
    }

    public static TheoryData<string[], LeadRest> Rests => new()
    {
        { [], LeadRest.Unknown },
        { [Asked], LeadRest.Working },
        { [Asked, """{"type":"api-request"}"""], LeadRest.Working },
        { [Asked, Said], LeadRest.Working },
        { [Asked, Said, Over], LeadRest.Ended },
        { [Asked, Said, Hooks], LeadRest.Ended },
        // What Claude Code writes at any time, and the user's own commands, begin nothing.
        { [Asked, Said, Hooks, Over, """{"type":"last-prompt"}""", """{"type":"system","subtype":"away_summary"}""", """{"type":"user","message":{"role":"user","content":"<command-name>/cost</command-name>"}}"""], LeadRest.Ended },
        { [Asked, Said, Over, """{"type":"assistant","isSidechain":true,"message":{"role":"assistant","content":[{"type":"text","text":"A subagent's."}]}}"""], LeadRest.Ended },
        { [Asked, Said, Over, Asked], LeadRest.Working },
        { [Asked, Calls, Interrupted, Over], LeadRest.Stopped },
        { [Asked, """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"no"},{"type":"text","text":"[Request interrupted by user for tool use]"}]}}"""], LeadRest.Stopped },
        { [Asked, Failed, Over], LeadRest.Error },
        { [Asked, Limit, Over], LeadRest.Quota },
        { [Asked, Limit, Asked, Said, Over], LeadRest.Ended },
        // A record still being written.
        { [Asked, Said, Over, """{"type":"user","mess"""], LeadRest.Unknown }
    };

    [Theory]
    [MemberData(nameof(Rests))]
    public void HowATurnStands_IsWhatTheConversationsLastRecordsSay(string[] records, LeadRest rest)
    {
        Write(records);
        Assert.Equal(rest, TranscriptTail.ClaudeRest(new TranscriptSource(_path)));
    }

    /// <summary>The order Claude Code writes them in: a Stop hook's feedback, then the summary of the hooks, and the turn goes on.</summary>
    [Fact]
    public void AStopHooksFeedback_HasTheTurnGoOn_ThoughTheHooksSummaryFollows()
    {
        const string feedback = """{"type":"user","isMeta":true,"message":{"role":"user","content":"Stop hook feedback: run the tests."}}""", caveat = """{"type":"user","isMeta":true,"message":{"role":"user","content":"<local-command-caveat>Caveat: a command of the user's.</local-command-caveat>"}}""";
        LeadRest Now(params string[] more) { Write(more); return TranscriptTail.ClaudeRest(new TranscriptSource(_path)); }
        Assert.Equal(LeadRest.Working, Now(Asked, Said, feedback, Hooks));
        Assert.Equal(LeadRest.Working, Now("""{"type":"last-prompt"}"""));
        Assert.Equal(LeadRest.Working, Now(Said));
        Assert.Equal(LeadRest.Ended, Now(Hooks));
        // Its feedback after an end begins one as well; the note beside a command of the user's does not.
        Assert.Equal(LeadRest.Ended, Now(Over, caveat));
        Assert.Equal(LeadRest.Working, Now(feedback));
        Assert.Equal(LeadRest.Stopped, Now(Interrupted, Hooks));
    }

    // ---- the user ----

    private static string Row(double at, string content, string more = "") =>
        $$"""{"type":"user","timestamp":"{{Began.AddSeconds(at):O}}"{{more}},"message":{"role":"user","content":{{System.Text.Json.JsonSerializer.Serialize(content)}}""" + "}}";

    private static readonly DateTimeOffset Began = new(2026, 12, 24, 3, 0, 0, TimeSpan.Zero);
    private const string Human = ""","origin":{"kind":"human"},"promptSource":"typed" """, Scheduled = ""","isMeta":true,"promptSource":"system" """,
        Notice = ""","origin":{"kind":"task-notification"},"promptSource":"system" """, Esc = "[Request interrupted by user]";

    [Fact]
    public void OnlyWhatAPersonWrote_IsTheUsersMessage()
    {
        var log = new ClaudeUserLog();
        LeadUser Now(params string[] more) { Write(more); return log.Of(_path); }
        Assert.Equal(new(null, Began), Now(Row(0, "Start two builders.", Human)));
        Assert.Equal(new(Began.AddSeconds(10), Began), Now(Row(10, Esc)));
        // A scheduled task, a background task's notice, a hook, a wake by itself, a command's output, words nobody is named for, a tool's result: each may begin a turn, and none is theirs.
        Assert.Equal(new(Began.AddSeconds(10), Began), Now(Row(20, "Check the build.", Scheduled), Said, Over, Row(21, "<task-notification>done</task-notification>", Notice), Row(22, "Stop hook feedback: go on.", Scheduled),
            Row(23, LeadWaiters.NoError + new WakeMessage("wake-aaaaaaaaaaaa").Text, Scheduled), Row(24, "<local-command-stdout>x</local-command-stdout>"), Row(25, "Do this."), Result));
        // The rules name how a click's wake begins, and that is no click.
        Assert.Equal(new(Began.AddSeconds(10), Began), Now(Row(26, TeamSkill.WakeRule + " [wake-aaaaaaaaaaaa]", Scheduled)));
        // Read anew after a restart of SicTerm it is the same.
        Assert.Equal(log.Of(_path), new ClaudeUserLog().Of(_path));
        Assert.Equal(new(null, Began.AddSeconds(30)), Now(Row(30, Woken("wake-aaaaaaaaaaaa", pressed: true), Feedback)));
        Assert.Equal(new(Began.AddSeconds(40), Began.AddSeconds(30)), Now(Row(40, Esc)));
        Assert.Equal(new(null, Began.AddSeconds(50)), Now(Row(50, "Go on.", Human)));
        // A record still being written, whole at the next look.
        File.AppendAllText(_path, Row(60, Esc)[..40]);
        Assert.Equal(new(null, Began.AddSeconds(50)), log.Of(_path));
        File.AppendAllText(_path, Row(60, Esc)[40..] + "\n");
        Assert.Equal(Began.AddSeconds(60), log.Of(_path).StoppedAt);
        // Another, shorter file in its place, of a Claude Code that names nobody.
        File.WriteAllText(_path, Row(1, Esc) + "\n" + Row(2, "Go on.") + "\n");
        Assert.Equal(new(null, Began.AddSeconds(2)), log.Of(_path));
    }

    private const string Feedback = ""","origin":{"kind":"task-notification","producer":"session-task"},"promptSource":"system" """;

    /// <summary>What Claude Code 2.1.358 records of a hook that wakes, on December 24, 2026: the same for each event but for its name.</summary>
    private static string Woken(string id, bool pressed, string of = "UserPromptSubmit") => "<task-notification>\n<summary>Stop hook feedback</summary>\n</task-notification>\n<system-reminder>\nStop hook blocking error from command \"" + of + "\": "
        + LeadWaiters.NoError + new WakeMessage(id, pressed).Text + "\n</system-reminder>";

    /// <summary>The click's own wake ends a stop, once. Its words stay in the conversation, where a task or a hook may bring them up again.</summary>
    [Fact]
    public void AClickQuotedLater_IsNoClick()
    {
        const string id = "wake-aaaaaaaaaaaa", other = "wake-bbbbbbbbbbbb", third = "wake-cccccccccccc";
        var (log, at) = (new ClaudeUserLog(), 0);
        bool Ends(string said, string by) { Write(Row(at += 10, Esc), Row(at += 10, said, by)); return log.Of(_path).StoppedAt is null; }
        foreach (var (of, first) in new[] { ("Stop", "wake-dddddddddddd"), ("SessionStart:resume", "wake-eeeeeeeeeeee") }) Assert.True(Ends(Woken(first, true, of), Feedback));
        // One of before, when the button had another name.
        Assert.True(Ends(Woken("wake-ffffffffffff", true).Replace(WakeMessage.Clicked, WakeMessage.ClickedBefore), Feedback));
        Assert.True(Ends(Woken(id, true), Feedback));
        // The very same record again, as from a hook that repeats what it was given.
        Assert.False(Ends(Woken(id, true), Feedback));
        // By itself, and then with a click's words under its id.
        Assert.False(Ends(Woken(other, false), Feedback));
        Assert.False(Ends(Woken(other, true), Feedback));
        // Within other words, in another kind of record.
        Assert.False(Ends("Stop hook feedback: " + LeadWaiters.NoError + new WakeMessage(third, true).Text, Feedback));
        Assert.False(Ends(LeadWaiters.NoError + new WakeMessage(third, true).Text, Scheduled));
        Assert.False(Ends(Woken(third, true) + "\nGo on.", Feedback));
        Assert.False(Ends("Seen earlier:\n" + Woken(third, true), Feedback));
        Assert.False(Ends(Woken(third, true).Replace("[" + third, "seen earlier [" + third), Feedback));
        Write(Row(at += 10, Esc), "{\"type\":\"attachment\",\"timestamp\":\"" + Began.AddSeconds(at += 10).ToString("O") + "\",\"attachment\":{\"type\":\"hook_blocking_error\",\"blockingError\":" + System.Text.Json.JsonSerializer.Serialize(Woken(third, true)) + "}}");
        Assert.NotNull(log.Of(_path).StoppedAt);
        // Read anew it is the same.
        Assert.Equal(log.Of(_path), new ClaudeUserLog().Of(_path));
        Assert.True(Ends(Woken(third, true), Feedback));
    }

    [Fact]
    public async Task AfterEsc_AScheduledTasksTurn_LeavesTheLeadStopped()
    {
        var log = new ClaudeUserLog();
        LeadWaiters New() => new(First, _ => TranscriptTail.ClaudeRest(new TranscriptSource(_path)), () => Ticks(_now), user: _ => log.Of(_path));
        var (hooks, ledger) = (New(), new WakeLedger());
        var facts = new WakeFacts { DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true };
        async Task<string?> Held(LeadHook hook)
        {
            hooks.Arrive(Report(hook, at: ++_now));
            _now += 10;
            var hold = await new LeadWake(ledger).AskAsync(hooks, CancellationToken.None);
            return new LeadWake(ledger).Hold((facts with { Carrier = hold }).In(hooks.Conversation, ledger, [(new("child", 1, "turn_1"), false, First)]), Began)?.Reason;
        }
        Write(Row(0, "Start two builders.", Human), Said, Over);
        Assert.Null(await Held(LeadHook.Stop));
        Write(Row(10, "And a third.", Human), Calls, Row(12, Esc));
        Assert.Equal(WakeReason.Stopped, await Held(LeadHook.Prompt));
        // Both of its hooks came, and its turn ended well.
        Write(Row(20, "Check the build.", Scheduled), Said, Over);
        Assert.Equal(WakeReason.Stopped, await Held(LeadHook.Prompt));
        Assert.Equal(WakeReason.Stopped, await Held(LeadHook.Stop));
        // SicTerm was started again: the transcript still says so.
        (hooks, ledger, log) = (New(), new(), new());
        Assert.Equal(WakeReason.Stopped, await Held(LeadHook.Resume));
        // The user's next message ends it, in its own turn already.
        Write(Row(30, "Go on.", Human));
        Assert.Equal(WakeReason.Working, await Held(LeadHook.Prompt));
        Assert.False(ledger.Stopped(First));
        Write(Said, Over);
        Assert.Null(await Held(LeadHook.Stop));
    }

    [Fact]
    public async Task TheConversation_IsTheNewestHooks_WhateverACopyInTheBackgroundRuns()
    {
        // The one the pane is linked to may be one the user has left.
        Assert.Null(_hooks.Conversation);
        Hook(LeadHook.Prompt);
        Assert.Equal(First, _hooks.Conversation);
        Hook(LeadHook.Moved, Second, Copy);
        Hook(LeadHook.Prompt, Second, Copy);
        Assert.Equal(First, _hooks.Conversation);
        // /clear, before anybody wrote there, and what was known of the user in the one before says nothing of this one.
        var user = new LeadUser(Began, null);
        var hooks = new LeadWaiters(First, _ => LeadRest.Ended, () => Ticks(_now), user: _ => user);
        hooks.Arrive(Report(LeadHook.Stop, at: _now - 5));
        await hooks.HoldsAsync(CancellationToken.None);
        Assert.Equal(user, hooks.User);
        hooks.Arrive(Report(LeadHook.Moved, Second));
        Assert.Equal((Second, default), (hooks.Conversation, hooks.User));
    }

    [Fact]
    public void WhenATurnNamedTheConversation_IsWhenItsHookRan_AndNoOtherHookNamesOneOfATurn()
    {
        var hooks = new LeadWaiters(First, _ => LeadRest.Ended, () => Ticks(_now));
        Assert.Null(hooks.TurnToldAt);
        // It came five seconds late.
        hooks.Arrive(Report(LeadHook.Prompt, at: _now - 5));
        Assert.InRange((DateTimeOffset.UtcNow - hooks.TurnToldAt!.Value).TotalSeconds, 4.9, 60);
        _now += 10;
        hooks.Arrive(Report(LeadHook.Stop));
        Assert.InRange((DateTimeOffset.UtcNow - hooks.TurnToldAt!.Value).TotalSeconds, 0, 4.9);
        hooks.InSession(Second);
        Assert.Equal((Second, null), (hooks.Conversation, hooks.TurnToldAt));
        foreach (var hook in new[] { LeadHook.Moved, LeadHook.Resume })
        {
            hooks.Arrive(Report(LeadHook.Prompt, Second, at: ++_now));
            Assert.NotNull(hooks.TurnToldAt);
            hooks.Arrive(Report(hook, First, at: ++_now));
            Assert.Null(hooks.TurnToldAt);
        }
    }

    // ---- the wake ----

    [Fact]
    public async Task AHookWhoseConnectionIsGone_TakesNoWake_AndAWakeThatWentStays()
    {
        Write(Asked, Said, Over);
        var gone = Hook(LeadHook.Stop)!;
        Assert.Null(await HoldsAsync());
        // The cleanup waits for the window's thread, and a look at the lead comes first.
        gone.Leave();
        Assert.Equal(WakeReason.EvidenceChanged, await _hooks.WakeAsync(new WakeMessage(WakeMessage.NewId()), () => true, _ => { }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gone.Answer);
        Assert.False(gone.Released);
        Assert.Equal(new WakeHold(WakeReason.NoHook), await HoldsAsync());
        Assert.True(_hooks.Gone(gone));
        var there = Hook(LeadHook.Stop)!;
        Assert.Null(await HoldsAsync());
        var wake = new WakeMessage(WakeMessage.NewId());
        Assert.Null(await _hooks.WakeAsync(wake, () => true, _ => { }));
        there.Leave();
        Assert.Same(wake, await there.Answer);
    }

    [Fact]
    public async Task AWake_EndsTheHook_AndTheTurnThatBeginsHasTakenIt()
    {
        Write(Asked, Said, Over);
        var waiter = Hook(LeadHook.Stop)!;
        var became = new List<WakeState>();
        var wake = new WakeMessage(WakeMessage.NewId());
        // Not before the turn was found to be over.
        Assert.Equal(WakeReason.EvidenceChanged, await _hooks.WakeAsync(wake, () => true, became.Add));
        Assert.Null(await HoldsAsync());
        // What it rests on changed at the last moment: nothing goes, and the hook waits on.
        Assert.Equal(WakeReason.EvidenceChanged, await _hooks.WakeAsync(wake, () => false, became.Add));
        Assert.False(waiter.Answer.IsCompleted);
        Assert.Null(await _hooks.WakeAsync(wake, () => true, became.Add));
        Assert.Same(wake, await waiter.Answer);
        // One hook, one wake.
        Assert.Equal(WakeReason.EvidenceChanged, await _hooks.WakeAsync(new WakeMessage(WakeMessage.NewId()), () => true, became.Add));
        Assert.Equal(new WakeHold(WakeReason.NotTaken), await HoldsAsync());
        // The end of its connection is no end of the wake, and a copy's prompt no turn of the lead's.
        Assert.False(_hooks.Gone(waiter));
        Hook(LeadHook.Prompt, Second, Copy);
        Assert.Empty(became);
        Hook(LeadHook.Prompt);
        Assert.Equal([WakeState.Taken], became);
        Hook(LeadHook.Stop);
        Assert.Single(became);
    }

    [Fact]
    public async Task AHookOfATurnBegunMeanwhile_GetsNoWakeMeantForTheOneBefore()
    {
        Write(Asked, Said, Over);
        Hook(LeadHook.Stop);
        Assert.Null(await HoldsAsync());
        Write(Asked);
        var next = Hook(LeadHook.Prompt)!;
        Assert.Equal(WakeReason.EvidenceChanged, await _hooks.WakeAsync(new WakeMessage(WakeMessage.NewId()), () => true, _ => { }));
        Assert.False(next.Answer.IsCompleted);
    }

    // ---- sic hook lead ----

    [Fact]
    public void Report_HoldsNothingOfThePromptOrAReply()
    {
        JsonObject? Of(string name, string more = "") => LeadReport.Of($$"""{"session_id":"{{First}}","hook_event_name":"{{name}}"{{more}}}""", 7, Lead);
        Assert.Equal(new LeadReport(LeadHook.Prompt, First, "C:/x.jsonl", 7, Lead), LeadReport.Read(Of("UserPromptSubmit", ""","transcript_path":"C:/x.jsonl","prompt":"secret words" """)!));
        Assert.DoesNotContain("secret", Of("UserPromptSubmit", ""","prompt":"secret words" """)!.ToJsonString());
        Assert.DoesNotContain("secret", Of("Stop", ""","last_assistant_message":"secret words" """)!.ToJsonString());
        Assert.Equal(LeadHook.Resume, LeadReport.Read(Of("SessionStart", ""","source":"resume" """)!)!.Hook);
        foreach (var source in new[] { "clear", "fork" }) Assert.Equal(LeadHook.Moved, LeadReport.Read(Of("SessionStart", $$""","source":"{{source}}" """)!)!.Hook);
        Assert.Null(Of("PreToolUse"));
        // A subagent's inside the lead is none of the lead's.
        Assert.Null(Of("Stop", ""","agent_id":"a1" """));
        foreach (var bad in new[] { "", "not json", "[]", """{"hook_event_name":"Stop"}""", """{"hook_event_name":"Stop","session_id":"../x"}""" }) Assert.Null(LeadReport.Of(bad, 7, Lead));
        Assert.Null(LeadReport.Read(new JsonObject { ["hook"] = "9", ["session_id"] = First, ["at"] = 7 }));
        Assert.Null(LeadReport.Read(new JsonObject { ["hook"] = "Stop", ["session_id"] = First, ["at"] = "7" }));
    }

    [Fact]
    public void Settings_AddTheHooks_BesideAStatusLineOrWithoutOne()
    {
        const string cli = @"C:\Program Files\SicTerm\cli\sic.exe";
        var bare = JsonNode.Parse(TeamLaunch.ClaudeLeadSettings(null, cli))!.AsObject();
        Assert.Equal(["hooks"], bare.Select(entry => entry.Key));
        var hooks = bare["hooks"]!.AsObject();
        Assert.Equal(["SessionStart", "Stop", "UserPromptSubmit"], hooks.Select(entry => entry.Key).Order());
        foreach (var (_, entries) in hooks)
        {
            var hook = Assert.Single(Assert.Single(entries!.AsArray())!["hooks"]!.AsArray())!;
            Assert.Equal(("command", cli, true), ((string)hook["type"]!, (string)hook["command"]!, (bool)hook["asyncRewake"]!));
            Assert.Equal(["hook", "lead"], hook["args"]!.AsArray().Select(word => (string)word!));
            // Claude Code's own limits are 30 seconds after a prompt and 10 minutes else; its timer takes no more than 2^31 ms.
            Assert.InRange((int)hook["timeout"]!, 24 * 60 * 60, int.MaxValue / 1000);
        }
        Assert.Equal("resume|clear|fork", (string)hooks["SessionStart"]![0]!["matcher"]!);
        Assert.Null(hooks["Stop"]![0]!["matcher"]);
        var both = JsonNode.Parse(TeamLaunch.ClaudeLeadSettings("""{"statusLine":{"type":"command","command":"x"}}""", cli))!;
        Assert.Equal("x", (string)both["statusLine"]!["command"]!);
        Assert.NotNull(both["hooks"]!["Stop"]);
    }

    [Fact]
    public void ALeadWithItsOwnSettings_GetsTheSameHooksAsAPlugin_WrittenOnce()
    {
        const string cli = @"C:\Program Files\SicTerm\cli\sic.exe";
        var folder = Path.Combine(Path.GetTempPath(), "sic-lead-plugin-" + Guid.NewGuid().ToString("N"));
        try
        {
            var arguments = TeamLaunch.ClaudeLeadPlugin(folder, cli);
            Assert.Equal("--plugin-dir", arguments[0]);
            Assert.Equal(2, arguments.Length);
            Assert.False(TeamLaunch.HasSettingsOption(arguments));
            Assert.Equal(folder, Path.GetDirectoryName(arguments[1]));
            var hooks = Path.Combine(arguments[1], "hooks", "hooks.json");
            var written = JsonNode.Parse(File.ReadAllText(hooks))!.AsObject();
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(TeamLaunch.ClaudeLeadSettings(null, cli)), written));
            Assert.Equal("sicterm-wake", (string)JsonNode.Parse(File.ReadAllText(Path.Combine(arguments[1], ".claude-plugin", "plugin.json")))!["name"]!);
            // Under a running lead it is not written again, and another sic.exe is another plugin.
            var at = DateTime.UtcNow.AddDays(-1);
            File.SetLastWriteTimeUtc(hooks, at);
            Assert.Equal(arguments, TeamLaunch.ClaudeLeadPlugin(folder, cli));
            Assert.Equal(at, File.GetLastWriteTimeUtc(hooks));
            Assert.NotEqual(arguments[1], TeamLaunch.ClaudeLeadPlugin(folder, cli + "2")[1]);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    /// <summary>SicTerm's end of the pipe: answers the hook as told, or ends the connection for null.</summary>
    private sealed class Host(Func<CancellationToken, Task<JsonNode?>> answer) : ITeamHost
    {
        public string ServerName => "SicTerm test";
        public JsonObject? Asked { get; private set; }
        public Task<TeamCaller?> AuthenticateAsync(string pane, string token) => Task.FromResult<TeamCaller?>(token == "secret" ? new TeamCaller("lead", "claude", false, true) : null);
        public Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            Assert.Equal(TeamProtocol.HookLead, method);
            Asked = parameters;
            return answer(cancellationToken);
        }
    }

    private static async Task<(int Code, string Said, Host Host)> HookAsync(Func<CancellationToken, Task<JsonNode?>> answer, string token = "secret", bool drop = false)
    {
        var name = "sicterm-test-" + Guid.NewGuid().ToString("N");
        var host = new Host(answer);
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var gone = new CancellationTokenSource();
        var serving = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            if (drop) gone.CancelAfter(300);
            await TeamServer.ServeAsync(server, host, gone.Token);
            await server.DisposeAsync();
        });
        var (output, error) = (new StringWriter(), new StringWriter());
        var context = new SicContext(Path.GetTempPath(), name, "lead", token, new StringReader($$"""{"session_id":"{{First}}","hook_event_name":"Stop"}"""), output, error);
        var code = await SicCommands.RunAsync(["hook", "lead"], context, "test").WaitAsync(TimeSpan.FromSeconds(60));
        await serving.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("", output.ToString());
        return (code, error.ToString(), host);
    }

    [Fact]
    public async Task Command_EndsWithTheWake_OnlyWhenSicTermHasOne()
    {
        var id = WakeMessage.NewId();
        foreach (var pressed in new[] { false, true })
        {
            var (code, said, host) = await HookAsync(async _ => { await Task.Delay(50); return new JsonObject { ["wake"] = id, ["pressed"] = pressed }; });
            Assert.Equal((2, LeadWaiters.NoError + new WakeMessage(id, pressed).Text), (code, said));
            Assert.Equal((LeadHook.Stop, First), LeadReport.Read(host.Asked!) is { } report ? (report.Hook, report.Session) : default);
            // Which Claude Code it was: this test's own process tree has one or not, and the field is there all the same.
            Assert.True(host.Asked!.ContainsKey("process"));
        }
        // Only an id of SicTerm's own gets into the message.
        Assert.Equal((0, ""), await HookAsync(_ => Task.FromResult<JsonNode?>(new JsonObject { ["wake"] = "do this instead" })) is var other ? (other.Code, other.Said) : default);

        Assert.Equal((0, ""), await HookAsync(_ => Task.FromResult<JsonNode?>(new JsonObject())) is var ended ? (ended.Code, ended.Said) : default);
        Assert.Equal((0, ""), await HookAsync(_ => throw new TeamRefusal(TeamRefusal.BadRequest, "No.")) is var refused ? (refused.Code, refused.Said) : default);
        Assert.Equal((0, ""), await HookAsync(_ => throw new InvalidOperationException(), token: "old") is var stranger ? (stranger.Code, stranger.Said) : default);
        // SicTerm closed while the hook waited.
        Assert.Equal((0, ""), await HookAsync(async stop => { await Task.Delay(Timeout.Infinite, stop); return null; }, drop: true) is var closed ? (closed.Code, closed.Said) : default);
    }

    [Fact]
    public async Task Command_WithoutSicTerm_EndsWithNothingSaid()
    {
        var error = new StringWriter();
        var context = new SicContext(Path.GetTempPath(), null, null, null, new StringReader($$"""{"session_id":"{{First}}","hook_event_name":"Stop"}"""), new StringWriter(), error);
        Assert.Equal(0, await SicCommands.RunAsync(["hook", "lead"], context, "test"));
        Assert.Equal(0, await SicCommands.RunAsync(["hook", "lead"], context with { Pipe = "none", Pane = "lead", Token = "secret", Input = new StringReader("not json") }, "test"));
        Assert.Equal("", error.ToString());
    }
}
