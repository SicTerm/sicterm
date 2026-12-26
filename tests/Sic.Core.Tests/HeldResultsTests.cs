using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class HeldResultsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly WakeKey One = new("child", 1, "turn_1"), Two = new("child", 1, "turn_2");

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    [Fact]
    public void Results_ShowAfterAMinuteAtRest_AndGoOnceCollected()
    {
        var held = new HeldResults();
        Assert.False(held.Look([One], busy: false, T0));
        Assert.False(held.Look([One], busy: false, At(59)));
        Assert.True(held.Look([One], busy: false, At(60)));
        // Another joins, the first is collected: the time runs from the one left.
        Assert.True(held.Look([One, Two], busy: false, At(90)));
        Assert.False(held.Look([Two], busy: false, At(100)));
        Assert.True(held.Look([Two], busy: false, At(150)));
        Assert.False(held.Look([], busy: false, At(151)));
        Assert.False(held.Look([Two], busy: false, At(152)));
    }

    [Fact]
    public void ALeadInATurn_ShowsNothing_AndHasAMinuteAfterIt()
    {
        var held = new HeldResults();
        held.Look([One], busy: true, T0);
        Assert.False(held.Look([One], busy: true, At(600)));
        Assert.False(held.Look([One], busy: false, At(601)));
        Assert.False(held.Look([One], busy: false, At(660)));
        Assert.True(held.Look([One], busy: false, At(661)));
        // A background task's report of work is no turn: the notice is back as soon as the lead is known to rest.
        Assert.False(held.Look([One], busy: true, At(700)));
        Assert.True(held.Look([One], busy: false, At(710)));
    }

    /// <summary>A lead at rest that its carrier can wake, with results ready.</summary>
    private static WakeFacts Rest(int ready = 1) => new()
    {
        DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true,
        Ready = Enumerable.Range(1, ready).ToDictionary(turn => new WakeKey("child", 1, "turn_" + turn), _ => false)
    };

    public static TheoryData<string, Func<WakeFacts, WakeFacts>, bool> Reasons => new()
    {
        { "the lead has not begun a turn", facts => facts, true },
        { "auto-wake is off", facts => facts with { AutoWakeOn = false }, true },
        { "the lead's last turn was stopped before its end", facts => facts with { Carrier = new(WakeReason.Stopped, Caution: true) }, true },
        { "the lead's plan is at its budget", facts => facts with { Budget = WakeBudget.Reached }, true },
        { "results from before their sub-agent was joined again wake no lead", facts => facts with { Ready = new Dictionary<WakeKey, bool> { [One] = true } }, true },
        // What no click changes, and no message either: the lead's own pane has no button, and Team Comms' goes there.
        { "the lead waits on a prompt or question", facts => facts with { Blocked = true }, false },
        { "Direct is off", facts => facts with { Directs = false }, false },
        { "the lead's SicTerm tools did not connect", facts => facts with { Tools = ToolsVerdict.Missing }, false },
        { "the lead stopped at its usage limit", facts => facts with { Carrier = new(WakeReason.LeadQuota) }, false },
        { "the lead is working", facts => facts with { Carrier = new(WakeReason.Working), Says = LeadSays.Works }, false }
    };

    [Theory]
    [MemberData(nameof(Reasons))]
    public void WhateverHoldsThem_IsSaid_WithTheOneButtonThatHelps(string reason, Func<WakeFacts, WakeFacts> change, bool wakes)
    {
        var notice = HeldNotice.Of(new LeadWake(new WakeLedger()), change(Rest()), TimeSpan.FromSeconds(75), T0);
        Assert.Equal((reason, wakes ? "Resume lead" : "Show lead", wakes ? "Resume lead" : null, wakes, false), (notice.Reason, notice.Button, notice.PaneButton, notice.CanWake, notice.Message));
        Assert.Equal("1 result of a sub-agent ready for 1 min, not collected · " + reason, notice.Text);
        Assert.DoesNotContain("you", notice.Text + notice.Title + notice.Tip, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What keeps a click from the lead, what its agent says of itself, and whether a message to it is asked for.</summary>
    public static TheoryData<string, LeadSays, bool> Clickless => new()
    {
        // Codex and Antigravity after Esc.
        { CodexWakeReason.QueueHeld, LeadSays.Rests, true },
        { WakeReason.Stopped, LeadSays.Rests, true },
        // Just come to rest, or an agent that reports nothing.
        { WakeReason.Stopped, LeadSays.Nothing, true },
        { WakeReason.LeadError, LeadSays.Nothing, true },
        { AgyStandby.NotWaiting, LeadSays.Rests, true },
        { WakeReason.NoHook, LeadSays.Rests, true },
        { WakeReason.AttendedOnly, LeadSays.Nothing, true },
        { OpenCodeWake.PluginMissing, LeadSays.Rests, true },
        // At work after all, whatever else holds a wake.
        { WakeReason.NoHook, LeadSays.Works, false },
        // It waits for another answer, cannot collect, or may not be the one they are for.
        { WakeReason.Blocked, LeadSays.Rests, false },
        { WakeReason.NotDirect, LeadSays.Rests, false },
        { WakeReason.ToolsMissing, LeadSays.Rests, false },
        { WakeReason.LeadQuota, LeadSays.Rests, false },
        { WakeReason.OtherConversation, LeadSays.Rests, false },
        { WakeReason.UnverifiedSession, LeadSays.Rests, false },
        { OpenCodeWake.Undone, LeadSays.Rests, false }
    };

    [Theory]
    [MemberData(nameof(Clickless))]
    public void WhereNoClickHelps_TheNoteAsksForAMessage_OnlyWhereThatDoes(string holds, LeadSays says, bool message)
    {
        foreach (var results in new[] { 1, 2 })
        {
            var notice = HeldNotice.Of(new LeadWake(new WakeLedger()), Rest(results) with { Carrier = new(holds), Says = says }, TimeSpan.FromSeconds(75), T0);
            Assert.Equal((message, "Show lead", null), (notice.Message, notice.Button, notice.PaneButton));
            if (!message) Assert.EndsWith("ready for 1 min, not collected · " + WakeReason.Words(holds), notice.Text);
            else Assert.Equal(results == 1 ? "Sub-agent result ready. Send the lead a message to continue." : "2 sub-agent results ready. Send the lead a message to continue.", notice.Text);
            Assert.Equal(message ? notice.Text : "Ready for 1 min · " + notice.Reason, notice.Detail);
        }
    }

    /// <summary>A turn with no end in the transcript is one at work only by the agent's own word: one stopped before it wrote anything looks the same there.</summary>
    [Theory]
    [InlineData(LeadSays.Works, "1 result of a sub-agent ready for 1 min, not collected · the lead is working")]
    [InlineData(LeadSays.Rests, "Sub-agent result ready. Send the lead a message to continue.")]
    [InlineData(LeadSays.Nothing, "Sub-agent result ready.")]
    public void ALeadIsSaidToWork_OnlyWhereItsAgentSaysSo(LeadSays says, string text)
    {
        var notice = HeldNotice.Of(new LeadWake(new WakeLedger()), Rest() with { Carrier = new(WakeReason.Working), Says = says }, TimeSpan.FromSeconds(75), T0);
        Assert.Equal((text, "Show lead", null), (notice.Text, notice.Button, notice.PaneButton));
        Assert.DoesNotContain("working", says == LeadSays.Works ? "" : notice.Text + notice.Detail);
    }

    [Fact]
    public void ResultsOfAnEarlierConversation_AreSaidToBe_AndNoClickIsOffered()
    {
        WakeKey old = new("child", 1, "turn_1"), own = new("child", 1, "turn_2");
        var (held, ledger) = (new HeldResults(), new WakeLedger());
        held.Look([old], busy: false, T0);
        held.Look([old, own], busy: false, At(70));
        // The conversation's own result came only now, and may still wake it.
        var facts = Rest().In("b", ledger, [(old, false, "a"), (own, false, "b")]);
        var notice = HeldNotice.Of(new LeadWake(ledger), held.Shown(facts, At(70)), TimeSpan.FromSeconds(70), At(70));
        Assert.Equal(("1 result of a sub-agent ready for 1 min, not collected · the results belong to an earlier conversation of the lead", "Show lead", null), (notice.Text, notice.Button, notice.PaneButton));
        // Once it is held for as long, it is what a click can wake for.
        Assert.Equal(("1 result of a sub-agent ready for 1 min, not collected · the lead has not begun a turn", "Resume lead"),
            HeldNotice.Of(new LeadWake(ledger), held.Shown(facts, At(140)), TimeSpan.FromSeconds(70), At(140)) is var later ? (later.Text, later.Button) : default);
    }

    [Fact]
    public void AWakeNoTurnTook_IsSaid_AndTheClickSendsAnother()
    {
        var wake = new LeadWake(new WakeLedger());
        var first = wake.Evaluate(Rest(2), T0, pressed: true).Wake!;
        wake.Became(first, WakeState.NotTaken);
        var notice = HeldNotice.Of(wake, Rest(2), TimeSpan.FromMinutes(15), At(900));
        Assert.Equal(("2 results of sub-agents ready for 15 min, not collected · a wake was sent and the lead began no turn", true), (notice.Text, notice.CanWake));
    }

    [Fact]
    public void TeamComms_SaysWhatTheHeaderSays_OrWhatARestingLeadWaitsFor()
    {
        ChildPending[] pending = [ChildPending.Working, ChildPending.None, ChildPending.Ready, ChildPending.Working, ChildPending.Restored, ChildPending.Quota];
        var notice = HeldNotice.Of(new LeadWake(new WakeLedger()), Rest(), TimeSpan.FromMinutes(4), T0);
        // At a prompt too, where the bar otherwise says nothing.
        Assert.Equal(new WatchBar(notice.Text, notice), WatchBar.Of(notice, rests: false, wakes: false, pending));
        Assert.Equal(new WatchBar("Auto-wake on · 2 working · 1 ready · 1 at limit · 1 awaiting collection"), WatchBar.Of(null, rests: true, wakes: true, pending));
        Assert.Equal(new WatchBar("1 blocked"), WatchBar.Of(null, rests: true, wakes: false, [ChildPending.Blocked]));
        Assert.False(WatchBar.Of(null, rests: false, wakes: true, pending).Shown);
        Assert.False(WatchBar.Of(null, rests: true, wakes: true, [ChildPending.None]).Shown);
    }

    [Theory]
    [InlineData(0.5, "1 min")]
    [InlineData(59.9, "59 min")]
    [InlineData(60, "1 h")]
    [InlineData(47 * 60, "47 h")]
    [InlineData(72 * 60, "3 days")]
    public void TheAge_IsNeverRoundedUp(double minutes, string words) => Assert.Equal(words, HeldNotice.AgeWords(TimeSpan.FromMinutes(minutes)));
}
