using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// When a lead is woken, whichever its agent (<see cref="TeamWake"/>, <see cref="LeadWake"/>): what holds a wake and what a click goes over, the one reservation
/// for a set of results, the ledger across relaunches, and the lead's own budget. What a carrier says is given here as it would say it.
/// </summary>
public sealed class TeamWakeTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private const string LeadPane = "3073b9809a3a46feaf2889b2d9767d4d";
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "sic-wake-tests-" + Guid.NewGuid().ToString("N"));

    public TeamWakeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static WakeKey Key(string turn = "turn_1", string child = "child1", long gen = 7) => new(child, gen, turn);

    /// <summary>A lead at rest that its carrier can wake, with these results ready.</summary>
    private static WakeFacts Ready(params WakeKey[] keys) => new()
    {
        DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true,
        Ready = (keys.Length > 0 ? keys : [Key()]).ToDictionary(key => key, _ => false)
    };

    /// <summary>A wake that went, once its moment for further results had passed.</summary>
    private static (LeadWake Wake, WakeBatch Batch) Sent(WakeFacts facts, WakeLedger? ledger = null)
    {
        var wake = new LeadWake(ledger ?? new WakeLedger());
        Assert.Equal(T0 + TeamWake.Coalesce, wake.Evaluate(facts, T0).DueAt);
        return (wake, wake.Evaluate(facts, T0 + TeamWake.Coalesce).Wake!);
    }

    // ---- whose results they are ----

    /// <summary>An agent whose conversation is certain only once it has recorded an answer of SicTerm's.</summary>
    [Fact]
    public void ASubAgentStartedBeforeTheConversationWasKnown_BelongsToTheOneOfThatTurn_AndToNoneAfterIt()
    {
        string? Of(string? known, string? conversation, bool sameLaunch = true, bool rests = false, double? over = null, double? submitted = null, double? told = null) =>
            TeamWake.StartedIn(known, conversation, T0, sameLaunch, rests, over is { } ended ? T0.AddSeconds(ended) : null, submitted is { } line ? T0.AddSeconds(line) : null, told is { } said ? T0.AddSeconds(said) : null);
        Assert.Equal("one", Of(null, "one"));
        // The lead's rest was of the turn before.
        Assert.Equal("one", Of(null, "one", over: -5, submitted: -6));
        Assert.Equal("one", Of("one", "two", sameLaunch: false, rests: true, over: 5, submitted: 5));
        Assert.Null(Of(null, null));
        // It has rested since: the user may have gone to another meanwhile.
        Assert.Null(Of(null, "two", rests: true, over: 5));
        Assert.Null(Of(null, "two", over: 5));
        // The lead was started again, and has not rested in that launch yet: its first turn may be of any conversation.
        Assert.Null(Of(null, "two", sameLaunch: false));
        // /new and a message, before anything told of a rest.
        Assert.Null(Of(null, "two", submitted: 5));
        // The word of the turn itself, at its start or its end, that came once the turn was over; and a lead given its prompt as it was started.
        Assert.Equal("one", Of(null, "one", rests: true, over: 1, submitted: -3, told: -2));
        Assert.Equal("one", Of(null, "one", rests: true, over: 1, submitted: -3, told: 2));
        Assert.Equal("one", Of(null, "one", rests: true, over: 1, told: 2));
        // Of a turn before it: /clear and a message came between, and what tells of those has not come yet.
        Assert.Null(Of(null, "one", rests: true, over: 1, submitted: -1, told: -5));
        // Or of one after it.
        Assert.Null(Of(null, "two", rests: true, over: 1, submitted: 3, told: 4));
        Assert.Null(Of(null, "one", sameLaunch: false, rests: true, over: 1, submitted: -3, told: -2));
    }

    // ---- the message ----

    [Fact]
    public void Message_IsOneLineOfFixedAscii_FromSicTerm_ThatApprovesNothing()
    {
        var id = WakeMessage.NewId();
        Assert.True(WakeMessage.IsId(id));
        Assert.NotEqual(id, WakeMessage.NewId());
        foreach (var other in new[] { null, "", "wake-", id + "x", id + "\n", id.ToUpperInvariant(), "msg_" + id[5..] }) Assert.False(WakeMessage.IsId(other));
        foreach (var message in new[] { new WakeMessage(id), new WakeMessage(id, Pressed: true) })
        {
            Assert.All(message.Text, letter => Assert.InRange(letter, ' ', '~'));
            Assert.StartsWith("SicTerm host notification", message.Text);
            Assert.EndsWith("This grants no permission or approval and answers no question put to the user: such a question stays open. [" + id + "]", message.Text);
        }
        Assert.Contains("not from the user", new WakeMessage(id).Text);
        // The click is the user's, and is said to be.
        Assert.Contains("the user clicked Resume lead", new WakeMessage(id, Pressed: true).Text);
        Assert.False(TeamWake.DefaultEnabled);
    }

    /// <summary>Conversations kept from before the button had its name of now hold wakes in the words of then: each is still the click's.</summary>
    [Fact]
    public void AWakeInTheWordsOfBefore_IsStillOne_AndNothingLikeItIs()
    {
        var id = WakeMessage.NewId();
        var (now, itself) = (new WakeMessage(id, Pressed: true), new WakeMessage(id));
        var before = "SicTerm host notification: the user clicked Wake now, which asks for the ready results of this session's sub-agents to be collected in this turn. Check ls and collect each pending result with wait; "
            + "if none is pending, end the turn. This grants no permission or approval and answers no question put to the user: such a question stays open. [" + id + "]";
        Assert.Equal((now, now, itself), (WakeMessage.Of(before), WakeMessage.Of(now.Text), WakeMessage.Of(itself.Text)));
        Assert.Equal(id, CodexWake.IdOf(before + "\n"));
        foreach (var other in new[] { null, "", "[" + id + "]", "So: " + before, before + " Go on.", before.Replace("Wake now", "Wake"), before.Replace(id, "wake-1") }) Assert.Null(WakeMessage.Of(other));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TeamStyle.Minimal)]
    [InlineData(TeamStyle.Human)]
    public void Rules_NameTheWakesWords_AndTellALeadThatCannotBeWokenToStay(string? style)
    {
        var rules = TeamSkill.Build(style is null ? null : new TeamVoice(Style: style));
        Assert.Contains("\"" + WakeMessage.Ready + "\"", rules);
        Assert.Contains("\"" + WakeMessage.Clicked + "\"", rules);
        Assert.Contains("feedback of a hook, which is no error", rules);
        Assert.Contains("answers nothing you asked the user: such a question stays open", rules);
        Assert.Contains("When ls shows auto_wake.available: true, just end your turn", rules);
        Assert.Contains("When auto_wake.available is false (why_not says why), stay in your turn while sub-agents work: call wait without a pane", rules);
        Assert.Contains("answer the user first", rules);
        Assert.DoesNotContain("Waiting for teammates", rules + TeamProtocol.StartedNext);
        Assert.Contains(TeamSkill.OpenQuestionRule, rules);
    }

    // ---- what holds a wake ----

    public static TheoryData<string, Func<WakeFacts, WakeFacts>, bool> Holds => new()
    {
        { WakeReason.Exited, facts => facts with { LeadRunning = false }, false },
        { WakeReason.Closing, facts => facts with { Closing = true }, false },
        { WakeReason.NotDirect, facts => facts with { DirectionOn = false }, false },
        { WakeReason.NotDirect, facts => facts with { Directs = false }, false },
        { WakeReason.ToolsPending, facts => facts with { Tools = ToolsVerdict.Pending }, false },
        { WakeReason.ToolsMissing, facts => facts with { Tools = ToolsVerdict.Missing }, false },
        { WakeReason.Blocked, facts => facts with { Blocked = true, Carrier = new(WakeReason.Working) }, false },
        { WakeReason.AttendedOnly, facts => facts with { Carrier = new(WakeReason.AttendedOnly) }, false },
        { WakeReason.LeadError, facts => facts with { Failed = true }, false },
        { WakeReason.Collected, facts => facts with { Ready = new Dictionary<WakeKey, bool>() }, false },
        { WakeReason.Stopped, facts => facts with { Carrier = new(WakeReason.Stopped, Caution: true) }, true },
        { WakeReason.Restored, facts => facts with { Ready = new Dictionary<WakeKey, bool> { [Key()] = true } }, true },
        { WakeReason.Disabled, facts => facts with { AutoWakeOn = false }, true },
        { WakeReason.Budget, facts => facts with { Budget = WakeBudget.Reached }, true },
        { WakeReason.BudgetUnknown, facts => facts with { Budget = WakeBudget.Unknown }, true }
    };

    [Theory]
    [MemberData(nameof(Holds))]
    public void WhatHoldsAWake_IsNamed_AndTheUsersClickGoesOverCautionAlone(string reason, Func<WakeFacts, WakeFacts> change, bool caution)
    {
        var facts = change(Ready());
        var wake = new LeadWake(new WakeLedger());
        Assert.Equal(new WakeHold(reason, caution), wake.Evaluate(facts, T0).Hold);
        Assert.Null(wake.Evaluate(facts, T0 + TimeSpan.FromMinutes(1)).Wake);
        Assert.Empty(wake.Ledger.Charges);
        var clicked = wake.Evaluate(facts, T0 + TimeSpan.FromMinutes(1), pressed: true);
        Assert.Equal(caution, clicked.Wake is not null);
        Assert.Equal(caution ? null : reason, clicked.Hold?.Reason);
        // Said as a fact, and never as the constant itself.
        Assert.NotEqual(reason, WakeReason.Words(reason));
        Assert.DoesNotContain("you", WakeReason.Words(reason), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ACarriersOwnReason_IsShownAsItIs() =>
        Assert.Equal("Codex 0.150 has no queue", new LeadWake(new WakeLedger()).Hold(Ready() with { Carrier = new("Codex 0.150 has no queue") }, T0)!.Words);

    [Fact]
    public void Ls_SaysWhetherTheLeadCanBeWokenOnceItsTurnIsOver()
    {
        // In its own turn, with nothing ready yet or a result tried already: neither says anything of the time after.
        var asked = Ready() with { Ready = new Dictionary<WakeKey, bool>(), Carrier = new(WakeReason.Working) };
        Assert.Null(TeamWake.HoldsAfterTurn(asked, new WakeLedger(), T0));
        Assert.Null(TeamWake.HoldsAfterTurn(asked with { Blocked = true }, new WakeLedger(), T0));
        Assert.Equal(WakeReason.NoHook, TeamWake.HoldsAfterTurn(asked with { Carrier = new(WakeReason.NoHook) }, new WakeLedger(), T0)!.Reason);
        Assert.Equal(WakeReason.Disabled, TeamWake.HoldsAfterTurn(asked with { AutoWakeOn = false }, new WakeLedger(), T0)!.Reason);
        Assert.Equal(WakeReason.Budget, TeamWake.HoldsAfterTurn(asked with { Budget = WakeBudget.Reached }, new WakeLedger(), T0)!.Reason);

        Assert.Equal("""{"on":true,"available":true,"why_not":null,"per_hour":120,"left_this_hour":12}""", new WakeStatus(true, null, 12).Json().ToJsonString());
        Assert.Equal("""{"on":true,"available":false,"why_not":"SicTerm cannot wake this agent","per_hour":3,"left_this_hour":0}""", new WakeStatus(true, WakeReason.Words(WakeReason.AttendedOnly), -1, 3).Json().ToJsonString());
    }

    // ---- whose results they are ----

    private const string Here = "11111111-2222-4333-8444-555555555555", There = "66666666-7777-4888-9999-000000000000";

    [Fact]
    public void Results_WakeOnlyTheConversationThatStartedTheirSubAgent_AndAgainOnceItIsBack()
    {
        var ledger = new WakeLedger();
        var wake = new LeadWake(ledger);
        (WakeKey, bool, string?)[] results = [(Key("turn_1"), false, Here), (Key("turn_2"), false, Here)];
        WakeFacts In(string? conversation) => Ready().In(conversation, ledger, results);
        // After /clear, /new or a resume of something else: not by itself, not on a click, and nothing is used up.
        foreach (var pressed in new[] { false, true })
        {
            Assert.Equal(new(WakeReason.OtherConversation), wake.Evaluate(In(There), T0, pressed).Hold);
            Assert.Equal(new(WakeReason.OtherConversation), wake.Evaluate(In(There), T0.AddMinutes(1), pressed).Hold);
        }
        Assert.Empty(ledger.AttemptedKeys);
        Assert.Empty(ledger.Charges);
        // The reason comes before what would pass by itself, as the lead at work or no hook yet in a conversation nobody wrote in.
        Assert.Equal(WakeReason.OtherConversation, wake.Hold(In(There) with { Carrier = new(WakeReason.NoHook) }, T0)!.Reason);
        // A conversation that cannot be told, on either side, is no match.
        Assert.Equal(new(WakeReason.UnverifiedSession), wake.Hold(In(null), T0, pressed: true));
        Assert.Equal(new(WakeReason.UnverifiedSession), wake.Hold(Ready().In(Here, ledger, [(Key(), false, null)]), T0, pressed: true));
        // One of the conversation's own goes alone.
        results = [.. results, (Key("turn_3"), false, There)];
        wake.Evaluate(In(There), T0.AddMinutes(2));
        var batch = wake.Evaluate(In(There), T0.AddMinutes(3)).Wake!;
        Assert.Equal((There, "turn_3"), (batch.Conversation, Assert.Single(batch.Keys).TurnId));
        wake.Became(batch, WakeState.Taken);
        // Back in the first, the id in other letters too.
        wake.Evaluate(In(Here.ToUpperInvariant()), T0.AddMinutes(4));
        Assert.Equal([Key("turn_1"), Key("turn_2")], wake.Evaluate(In(Here.ToUpperInvariant()), T0.AddMinutes(5)).Wake!.Keys);
    }

    [Fact]
    public void Ls_InAnotherConversation_SpeaksOfThatOnesOwnSubAgents()
    {
        var ledger = new WakeLedger();
        Assert.Null(TeamWake.HoldsAfterTurn(Ready().In(There, ledger, [(Key(), false, Here)]), ledger, T0));
        // Where the lead is cannot be told: no wake is promised.
        Assert.Equal(WakeReason.UnverifiedSession, TeamWake.HoldsAfterTurn(Ready().In(null, ledger, []) with { Carrier = new(WakeReason.Working) }, ledger, T0)!.Reason);
    }

    // ---- a stop ----

    /// <summary>A carrier that says what it is told to.</summary>
    private sealed class Carrier : IWakeCarrier
    {
        public WakeHold? Hold { get; set; }
        public string? Conversation { get; set; } = Here;
        public LeadUser User { get; set; }
        public Task<WakeHold?> HoldsAsync(CancellationToken launch) => Task.FromResult(Hold);
        public Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became) => Task.FromResult<string?>(null);
    }

    /// <summary>With a time of the carrier's own, and from one that only says that the last turn was stopped.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterEsc_NoTurnThatBeginsByItself_WakesALeadAgain_ButTheUsersMessageOrTheirClick(bool timed)
    {
        var (carrier, ledger, now) = (new Carrier { Hold = new(WakeReason.Stopped, Caution: true), User = new(timed ? T0 : null, T0.AddMinutes(-5)) }, new WakeLedger(), T0.AddSeconds(1));
        var wake = new LeadWake(ledger);
        async Task<WakeHold?> Held(LeadWake? of = null)
        {
            var hold = await (of ?? wake).AskAsync(carrier, CancellationToken.None, clock: () => now);
            return (of ?? wake).Hold((Ready() with { Carrier = hold }).In(carrier.Conversation, ledger, [(Key(), false, carrier.Conversation)]), now);
        }
        var stopped = new WakeHold(WakeReason.Stopped, Caution: true);
        Assert.Equal(stopped, await Held());
        // A scheduled task ran and ended well: the carrier has nothing against a wake any more.
        (carrier.Hold, now) = (null, T0.AddMinutes(10));
        Assert.Equal(stopped, await Held());
        // Nor would there be one after its turn, for ls.
        Assert.Equal(stopped, TeamWake.HoldsAfterTurn(Ready().In(Here, ledger, []), ledger, now));
        // A relaunch of the pane changes nothing, another conversation has no part in it.
        Assert.Equal(stopped, await Held(new LeadWake(ledger)));
        carrier.Conversation = There;
        carrier.User = default;
        Assert.Null(await Held());
        carrier.Conversation = Here;
        Assert.Equal(stopped, await Held());

        var facts = Ready().In(Here, ledger, [(Key(), false, Here)]);
        // Nothing went on the click: it changed nothing.
        wake.GiveBack(wake.Evaluate(facts, now, pressed: true).Wake!);
        Assert.Equal(stopped, await Held());
        wake.Became(wake.Evaluate(facts, now, pressed: true).Wake!, WakeState.Taken);
        now = now.AddMinutes(1);
        Assert.Equal(WakeReason.AlreadyAttempted, (await Held())!.Reason);
        // The next Esc counts again, until a message.
        carrier.User = new(now, null);
        Assert.Equal(stopped, (await Held()));
        carrier.User = new(now, now.AddSeconds(1));
        Assert.Equal(WakeReason.AlreadyAttempted, (await Held())!.Reason);
    }

    // ---- the budget before an answer ----

    [Fact]
    public async Task TheBudget_IsReadBeforeAnAnswer_AndNotKnownUntilThen()
    {
        var (wake, carrier, order) = (new LeadWake(new WakeLedger()), new Carrier(), new List<string>());
        WakeHold? Ls() => TeamWake.HoldsAfterTurn(Ready() with { Budget = wake.Budget }, wake.Ledger, T0);
        Assert.Equal(WakeReason.BudgetUnknown, Ls()!.Reason);
        Task<WakeBudget> Read(WakeBudget budget) { order.Add(budget.ToString()); return Task.FromResult(budget); }
        await wake.AskAsync(carrier, CancellationToken.None, () => Read(WakeBudget.Ok));
        Assert.Null(Ls());
        // Between ls and the turn's end: the next look reads it anew, and the notice has the reason.
        await wake.AskAsync(carrier, CancellationToken.None, () => Read(WakeBudget.Reached));
        Assert.Equal((WakeReason.Words(WakeReason.Budget), true), HeldNotice.Of(wake, Ready() with { Budget = wake.Budget }, TimeSpan.FromMinutes(1), T0) is var notice ? (notice.Reason, notice.CanWake) : default);
        await Assert.ThrowsAsync<IOException>(() => wake.AskAsync(carrier, CancellationToken.None, () => throw new IOException()));
        Assert.Equal(WakeReason.BudgetUnknown, Ls()!.Reason);
        Assert.Equal(["Ok", "Reached"], order);
    }

    // ---- one reservation per set of results ----

    [Fact]
    public void OneWake_CarriesWhatIsReady_AndIsTheOnlyOneForIt()
    {
        var facts = Ready(Key("turn_1"), Key("turn_2"));
        var (wake, batch) = Sent(facts);
        Assert.Equal([Key("turn_1"), Key("turn_2")], batch.Keys);
        Assert.Same(batch, wake.InFlight);
        // While it is under way nothing else goes: not for these, not for a new one, not on a click.
        Assert.Equal(WakeReason.InFlight, wake.Evaluate(Ready(Key("turn_1"), Key("turn_3")), T0.AddMinutes(1)).Hold!.Reason);
        Assert.Equal(WakeReason.InFlight, wake.Evaluate(facts, T0.AddMinutes(1), pressed: true).Hold!.Reason);
        Assert.True(wake.Became(batch, WakeState.Taken));
        Assert.False(wake.Became(batch, WakeState.Taken));
        // Taken, and nothing collected: never a second one by itself.
        Assert.Equal(new WakeHold(WakeReason.AlreadyAttempted, true), wake.Evaluate(facts, T0.AddMinutes(2)).Hold);
        Assert.Single(wake.Ledger.Charges);
        // Another result is another wake, for that one alone.
        var more = Ready(Key("turn_1"), Key("turn_3"));
        Assert.NotNull(wake.Evaluate(more, T0.AddMinutes(3)).DueAt);
        // One new result wakes it, and the lead collects them all.
        Assert.Equal([Key("turn_1"), Key("turn_3")], wake.Evaluate(more, T0.AddMinutes(4)).Wake!.Keys);
        Assert.Equal(2, wake.Ledger.Charges.Count);
    }

    [Fact]
    public void LaterResults_NeverMoveTheMomentWaitedFor_AndOneThatIsGoneEndsIt()
    {
        var wake = new LeadWake(new WakeLedger());
        Assert.Equal(T0 + TeamWake.Coalesce, wake.Evaluate(Ready(Key("turn_1")), T0).DueAt);
        Assert.Equal(T0 + TeamWake.Coalesce, wake.Evaluate(Ready(Key("turn_1"), Key("turn_2")), T0.AddMilliseconds(500)).DueAt);
        Assert.Equal(WakeReason.Collected, wake.Evaluate(Ready() with { Ready = new Dictionary<WakeKey, bool>() }, T0.AddMilliseconds(600)).Hold!.Reason);
        Assert.Equal(T0.AddSeconds(1) + TeamWake.Coalesce, wake.Evaluate(Ready(Key("turn_3")), T0.AddSeconds(1)).DueAt);
    }

    [Fact]
    public void NothingSent_GivesTheReservationBack()
    {
        var facts = Ready();
        var (wake, batch) = Sent(facts);
        wake.GiveBack(batch);
        Assert.Null(wake.InFlight);
        Assert.Empty(wake.Ledger.Charges);
        Assert.Empty(wake.Ledger.AttemptedKeys);
        wake.Evaluate(facts, T0.AddSeconds(5));
        var again = wake.Evaluate(facts, T0.AddSeconds(6)).Wake!;
        // One given back is over: what is said of it later touches nothing.
        wake.GiveBack(batch);
        Assert.False(wake.Became(batch, WakeState.Taken));
        Assert.Same(again, wake.InFlight);
    }

    [Theory]
    [InlineData(WakeState.NotTaken, WakeReason.NotTaken)]
    [InlineData(WakeState.Stopped, WakeReason.Stopped)]
    public void AWakeNoTurnTook_IsNotSentAgain_AndMayStillBeTakenLater(WakeState state, string reason)
    {
        var facts = Ready();
        var (wake, batch) = Sent(facts);
        Assert.True(wake.Became(batch, state));
        Assert.False(wake.Became(batch, state));
        Assert.Equal(new WakeHold(reason, true), wake.Evaluate(facts, T0.AddMinutes(1)).Hold);
        Assert.Single(wake.Ledger.Charges);
        Assert.True(wake.Became(batch, WakeState.Taken));
        Assert.Equal(WakeReason.AlreadyAttempted, wake.Hold(facts, T0.AddMinutes(1))!.Reason);
        Assert.False(wake.Became(batch, WakeState.NotTaken));
    }

    /// <summary>A wake taken back reached nobody. Its results wake the lead again, unless the one that took its place went and is for them too.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWakeTakenBack_FreesItsResults_ButForThoseOfTheOneInItsPlace(bool went)
    {
        var (wake, first) = Sent(Ready(Key("turn_1")));
        wake.Became(first, WakeState.NotTaken);
        var both = Ready(Key("turn_1"), Key("turn_2"));
        wake.Evaluate(both, T0.AddMinutes(1));
        var second = wake.Evaluate(both, T0.AddMinutes(2)).Wake!;
        if (went)
        {
            // Heard of the first while the second is under way, or once it is over.
            wake.Became(second, WakeState.NotTaken);
            Assert.False(wake.Became(first, WakeState.Withdrawn));
            Assert.Equal(WakeReason.NotTaken, wake.Evaluate(both, T0.AddMinutes(3)).Hold!.Reason);
            Assert.Equal([second.At], wake.Ledger.Charges);
            // And that one taken back as well, both are free.
            wake.Became(second, WakeState.Withdrawn);
        }
        else
        {
            // The second result was collected meanwhile, so the second wake never went.
            wake.GiveBack(second);
            Assert.Equal(WakeReason.NotTaken, wake.Evaluate(Ready(Key("turn_1")), T0.AddMinutes(3)).Hold!.Reason);
            Assert.False(wake.Became(first, WakeState.Withdrawn));
        }
        Assert.Empty(wake.Ledger.Charges);
        Assert.NotNull(wake.Evaluate(Ready(Key("turn_1")), T0.AddMinutes(4)).DueAt);
        Assert.Equal([Key("turn_1")], wake.Evaluate(Ready(Key("turn_1")), T0.AddMinutes(5)).Wake!.Keys);
    }

    /// <summary>ls promises a wake as a whole: what comes with none is said beside it.</summary>
    [Fact]
    public void ASubAgentWhoseResultsWakeNobodyHere_IsSaidToTheLead()
    {
        Assert.Null(TeamWake.NotHere("one", "ONE"));
        Assert.Equal(TeamWake.StartedElsewhere, TeamWake.NotHere("one", "two"));
        Assert.Equal(TeamWake.StartedUnknown, TeamWake.NotHere(null, "two"));
        // Nothing wakes a lead whose own conversation is not certain, and ls says that of the whole.
        Assert.Null(TeamWake.NotHere(null, null));
        Assert.Null(TeamWake.NotHere("one", null));
        Assert.Contains("wait on it before the turn ends", TeamWake.StartedUnknown);
        Assert.Contains("not for a sub-agent whose own auto_wake says so", TeamSkill.WakeRule);
        // Such a result holds only itself: another one's goes.
        var ledger = new WakeLedger();
        Assert.Equal([Key("turn_2")], Ready().In("two", ledger, [(Key("turn_1"), false, null), (Key("turn_2"), false, "two")]).Ready.Keys);
    }

    [Fact]
    public void AClick_IsForEverythingReady_AtOnce_AndIsNotCharged()
    {
        var facts = Ready() with { AutoWakeOn = false, Ready = new Dictionary<WakeKey, bool> { [Key("turn_1")] = true, [Key("turn_2")] = false, [Key("turn_3")] = false } };
        var ledger = new WakeLedger();
        ledger.Claim(Key("turn_2"), "wake-before");
        var wake = new LeadWake(ledger);
        var batch = wake.Evaluate(facts, T0, pressed: true).Wake!;
        Assert.True(batch.Message.Pressed);
        Assert.Equal(3, batch.Keys.Count);
        Assert.Empty(ledger.Charges);
        // Given back, what an earlier wake was for stays used.
        wake.GiveBack(batch);
        Assert.Equal([Key("turn_2")], ledger.AttemptedKeys);
    }

    [Fact]
    public void TheDefaultWakesAnHour_OutliveARelaunch_AndTheClickGoesOverThem()
    {
        var ledger = new WakeLedger();
        // One from before the hour counts for nothing; the rest are not in their order.
        ledger.Charges.Add(T0 - TimeSpan.FromMinutes(70));
        for (var i = 1; i < TeamLimits.DefaultWakes; i++) ledger.Charges.Add(T0 - TimeSpan.FromSeconds(15 * i));
        Assert.Null(TeamWake.LimitEndsAt(ledger, T0, TeamLimits.DefaultWakes));
        ledger.Charges.Add(T0 - TimeSpan.FromMinutes(45));
        var ends = TeamWake.LimitEndsAt(ledger, T0, TeamLimits.DefaultWakes)!.Value;
        Assert.Equal(T0 + TimeSpan.FromMinutes(15), ends);
        var wake = new LeadWake(ledger);
        Assert.Equal(new WakeHold(WakeReason.WakeLimit, true) { Limit = 120 }, wake.Hold(Ready(), ends - TimeSpan.FromSeconds(1)));
        Assert.Null(wake.Hold(Ready(), ends));
        Assert.Null(wake.Hold(Ready(), T0, pressed: true));
        Assert.EndsWith("the limit of 120 wakes an hour was reached · goes on at " + CommsLayout.FormatTime(ends), HeldNotice.Of(wake, Ready(), TimeSpan.FromMinutes(2), T0).Text);
    }

    [Theory]
    [InlineData(1, 5, "the limit of 1 wake an hour was reached")]
    [InlineData(3, 15, "the limit of 3 wakes an hour was reached")]
    public void TheLimitSet_IsTheOneThatHolds_AndTheOneSaid(int limit, int oldest, string words)
    {
        var ledger = new WakeLedger();
        // Charged 5, 10 and 15 minutes ago: the hour has room again as the oldest of the last so many goes out of it.
        foreach (var minutes in new[] { 5, 10, 15 }) ledger.Charges.Add(T0 - TimeSpan.FromMinutes(minutes));
        var ends = T0 + TimeSpan.FromMinutes(60 - oldest);
        var facts = Ready() with { WakesPerHour = limit };
        var held = new WakeHold(WakeReason.WakeLimit, true) { Limit = limit };
        Assert.Equal(ends, TeamWake.LimitEndsAt(ledger, T0, limit));
        Assert.Equal(held, TeamWake.Hold(facts, ledger, T0));
        Assert.Equal(held, TeamWake.HoldsAfterTurn(facts, ledger, T0));
        Assert.Null(TeamWake.Hold(facts, ledger, ends));
        Assert.Equal(words, held.Words);
        Assert.Contains(words + " · goes on at " + CommsLayout.FormatTime(ends), HeldNotice.Of(new LeadWake(ledger), facts, TimeSpan.FromMinutes(2), T0).Text);
        // As ls says it.
        Assert.Equal($$"""{"on":true,"available":false,"why_not":"{{words}}","per_hour":{{limit}},"left_this_hour":0}""", new WakeStatus(true, held.Words, limit - ledger.Charges.Count, limit).Json().ToJsonString());

        // With a limit above what was charged, the default among them, the same hour holds nothing.
        foreach (var more in new[] { 4, TeamLimits.DefaultWakes, TeamLimits.MaxWakes })
        {
            Assert.Null(TeamWake.LimitEndsAt(ledger, T0, more));
            Assert.Null(TeamWake.Hold(facts with { WakesPerHour = more }, ledger, T0));
            Assert.Null(TeamWake.HoldsAfterTurn(facts with { WakesPerHour = more }, ledger, T0));
        }
        Assert.Null(TeamWake.Hold(Ready(), ledger, T0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TeamWake.LimitEndsAt(ledger, T0, 0));
    }

    [Fact]
    public void WhatAWakeRestsOn_HoldsOnlyWhileNothingMoved()
    {
        var (safety, waits) = (new WakeSafety(), new WakeWaits());
        var child = new ChildTurns(TurnSignal.StopHook, () => T0);
        var turn = child.Begin();
        child.StopHookFired(T0);
        Assert.True(child.TryConfirm(turn, "built"));
        (string, ChildTurns)[] children = [("child1", child)];
        bool Stands(Action change)
        {
            var stamp = WakeStamp.Take(safety, waits, children, "lead");
            Assert.True(stamp.Holds(safety, waits, children));
            change();
            return stamp.Holds(safety, waits, children);
        }
        Assert.False(Stands(safety.Bump));
        Assert.False(Stands(() => waits.Hold(new WakeKey("another", 1, "turn_1"), "lead").Dispose()));
        Assert.False(Stands(() => child.Answer(turn)));
        Assert.False(Stands(child.TakeOver));
        Assert.True(Stands(() => { }));
        safety.Retire();
        Assert.True(safety.Retired);
    }

    private string AgyHome => Path.Combine(_root, "agy");
    private string Data => Path.Combine(_root, "data");

    private static object AgyReply(int step, string text) => new { step_index = step, source = "MODEL", type = "PLANNER_RESPONSE", model = "gemini-4", content = text };

    private string WriteAgyConversation(string id, DateTimeOffset at, params object[] steps)
    {
        Directory.CreateDirectory(AgyHome);
        var history = Path.Combine(AgyHome, AgyHistoryReader.HistoryFile);
        File.AppendAllText(history, JsonSerializer.Serialize(new { display = "go", timestamp = at.ToUnixTimeMilliseconds(), workspace = Path.Combine(_root, "work"), conversationId = id }) + "\n");
        var path = TranscriptTail.AgyTranscript(AgyHome, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\n", steps.Select(step => JsonSerializer.Serialize(step))) + "\n");
        return path;
    }

    [Fact]
    public void Uncollected_IsEveryResultNoWaitHasGiven()
    {
        var child = new ChildTurns(TurnSignal.StopHook, () => T0);
        var done = child.Begin();
        child.StopHookFired(T0);
        Assert.True(child.TryConfirm(done, "built"));
        var failed = child.Begin();
        Assert.True(child.ErrorFired("server_error", T0));
        var quota = child.Begin();
        Assert.True(child.QuotaHit(new QuotaStop(QuotaSource.Hook, null, null), quota));
        var uncollected = child.Uncollected;
        Assert.Equal(3, uncollected.Count);
        Assert.Contains(uncollected, turn => turn.Id == done && turn.Status == TurnStatus.Done);
        Assert.Contains(uncollected, turn => turn.Id == failed && turn.Status == TurnStatus.Error);
        Assert.Contains(uncollected, turn => turn.Id == quota && turn.Status == TurnStatus.Quota);
    }

    [Fact]
    public void Uncollected_ExcludesVoidInterruptedExitedWorkingCollectedAndUserControlled()
    {
        var child = new ChildTurns(TurnSignal.StopHook, () => T0);
        var collected = child.Begin();
        child.StopHookFired(T0);
        Assert.True(child.TryConfirm(collected, "one"));
        Assert.Equal(WaitAnswer.Done, child.Answer(collected).Status);
        child.Begin();
        Assert.Empty(child.Uncollected);
        child.Exited();
        Assert.Empty(child.Uncollected);

        var taken = new ChildTurns(TurnSignal.StopHook, () => T0);
        var reply = taken.Begin();
        taken.StopHookFired(T0);
        Assert.True(taken.TryConfirm(reply, "done"));
        taken.TakeOver();
        Assert.Empty(taken.Uncollected);
    }

    [Fact]
    public void Uncollected_KeepsAnOlderResult_BehindANewerSelfTurn()
    {
        var child = new ChildTurns(TurnSignal.StatusAndTranscript, () => T0);
        var lead = child.Begin(new TurnExpectation("nonce1"));
        child.Reported(ProgramState.Working);
        child.Reported(ProgramState.Idle);
        Assert.True(child.TryConfirm(lead, child.EndGeneration, "result one"));
        // The sub-agent starts work of its own: the newest turn is its own, still working.
        child.Reported(ProgramState.Working);
        Assert.True(child.Current!.Self);
        Assert.Equal(lead, Assert.Single(child.Uncollected).Id);
    }

    [Theory]
    [InlineData("\u001b[I", false)]
    [InlineData("\u001b[O", false)]
    [InlineData("a", true)]
    public void Input_AFocusReportTakesNoSubAgentOver(string data, bool takes)
    {
        // Claimed by the page to be the user's, as when it cannot tell its own replies from input.
        var input = new TerminalInput(data, FromUser: true);
        // As the window takes it for a sub-agent at work: only input that takes control reaches the turns.
        var child = new ChildTurns(TurnSignal.StatusAndTranscript, () => T0);
        child.Begin(new TurnExpectation("nonce1"));
        child.Reported(ProgramState.Working);
        if (input.TakesControl) child.UserInput();
        Assert.Equal(takes ? ChildControl.User : ChildControl.Lead, child.Control);
    }

    [Fact]
    public async Task GuardedWrite_ChecksTheGuardInsideTheInputGate_AndNeverWritesWhenItFails()
    {
        await using var session = ConPtySession.Start(new TerminalLaunchRequest(TestShells.PowerShell,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "while ($null -ne ($line = [Console]::ReadLine())) { [Console]::WriteLine('GOT:' + $line) }"], AppContext.BaseDirectory, 120, 30));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var output = new StringBuilder();
        var reader = Task.Run(async () =>
        {
            try { await foreach (var chunk in session.Output.ReadAllAsync(timeout.Token)) lock (output) output.Append(Encoding.UTF8.GetString(chunk)); }
            catch (OperationCanceledException) { }
        });
        var guardRan = 0;
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await session.WriteInputGuardedAsync("REFUSED\r", () => { guardRan++; return false; }));
        Assert.Equal(1, guardRan);
        // A guard that throws refuses too.
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await session.WriteInputGuardedAsync("THROWN\r", () => throw new InvalidOperationException()));
        Assert.Equal(GuardedWrite.Written, await session.WriteInputGuardedAsync("ALLOWED\r", () => true));
        while (!timeout.IsCancellationRequested)
        {
            lock (output) if (output.ToString().Contains("GOT:ALLOWED")) break;
            await Task.Delay(50);
        }
        lock (output)
        {
            Assert.Contains("GOT:ALLOWED", output.ToString());
            Assert.DoesNotContain("REFUSED", output.ToString());
            Assert.DoesNotContain("THROWN", output.ToString());
        }
        // The caller goes on while the guard looks, the gate free: on a window's thread, a key pressed meanwhile is heard and refuses the write.
        var typed = 0;
        using (var heard = new ManualResetEventSlim())
        {
            var looking = session.WriteInputGuardedAsync("HEARD\r", () => { heard.Wait(TimeSpan.FromSeconds(3)); return Volatile.Read(ref typed) == 0; });
            Assert.False(looking.IsCompleted);
            Interlocked.Increment(ref typed);
            heard.Set();
            Assert.Equal(GuardedWrite.RejectedBeforeWrite, await looking);
        }
        // A writer queued behind one holding the gate, and only then the count changes: the queued guard is read inside the gate.
        var count = 0;
        var gate = new TaskCompletionSource();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => session.WriteInputGuardedAsync("", () => { holding.TrySetResult(); gate.Task.Wait(); return true; }));
        await holding.Task;
        var second = session.WriteInputGuardedAsync("LATE\r", () => Volatile.Read(ref count) == 0);
        Assert.False(second.IsCompleted);
        Interlocked.Increment(ref count);
        gate.SetResult();
        Assert.Equal(GuardedWrite.Written, await first);
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await second);
        await session.WriteInputAsync("exit\r");
        timeout.Cancel();
        await reader;
    }

    private static LimitReading Reading(double used, DateTimeOffset readAt, DateTimeOffset resets) =>
        new(new LimitWindow(used, resets, TimeSpan.FromHours(5)), null, readAt);

    [Fact]
    public void HiddenUsageRequiresAReadingFromAtLeastTheTurnsEnd()
    {
        var thresholds = new Dictionary<string, int> { ["claude"] = 80 };
        WakeBudget Evaluate(DateTimeOffset read, DateTimeOffset? rested, bool visible = false, int used = 20) =>
            TeamBudget.Evaluate("claude", null, thresholds,
                new Dictionary<string, LimitReading> { ["claude"] = Reading(used, read, T0.AddHours(2)) },
                null, T0, showUsageLimits: visible, restedAt: rested);
        Assert.Equal(WakeBudget.Unknown, Evaluate(T0.AddHours(-2), T0));
        Assert.Equal(WakeBudget.Unknown, Evaluate(T0, null));
        Assert.Equal(WakeBudget.Ok, Evaluate(T0, T0));
        Assert.Equal(WakeBudget.Ok, Evaluate(T0, T0.AddMinutes(-1)));
        Assert.Equal(WakeBudget.Reached, Evaluate(T0, T0, used: 80));
        Assert.Equal(WakeBudget.Ok, Evaluate(T0.AddSeconds(-2), T0, visible: true));
    }

    private static object AgyPrompt(int step, string source = "USER") => new
    {
        step_index = step, source, type = "USER_INPUT", content = "same text", created_at = "2026-12-20T12:00:00Z"
    };

    [Fact]
    public void AgyPromptInEnterSecond_ShowsTheConversationIsTheSame_ByItsPlace()
    {
        var path = WriteAgyConversation(Guid.NewGuid().ToString(), T0, AgyPrompt(0), AgyReply(1, "prior reply"));
        var transcript = new TranscriptSource(path);
        var entered = T0.AddMilliseconds(600);
        var submissions = new UserSubmissions("agy", () => transcript);
        submissions.Feed(new TerminalInput("same text", true));
        Assert.NotEqual(DraftSubmit.Empty, submissions.Feed(new TerminalInput("\r", true, Enter: true)));
        string? After() => LeadSession.AfterSubmit([.. TranscriptTail.Messages("agy", transcript), .. TranscriptTail.AgyPrompts(transcript)], "own", entered, submissions.EnteredFrom);
        // The prompt before it, dated the same second.
        Assert.Null(After());
        File.AppendAllText(path, JsonSerializer.Serialize(AgyPrompt(2)) + "\n");
        Assert.Equal("own", After());
        // By the time alone it would never be known.
        Assert.Null(LeadSession.AfterSubmit(TranscriptTail.Messages("agy", transcript), "own", entered));
    }

    [Fact]
    public void LeadBudget_ReachedOrUnreadable_HoldsClosed()
    {
        var now = DateTimeOffset.UtcNow;
        var thresholds = new Dictionary<string, int> { ["claude"] = 80 };
        var none = new Dictionary<string, LimitReading>();
        // No budget set: OK.
        Assert.Equal(WakeBudget.Ok, TeamBudget.Evaluate("claude", null, new Dictionary<string, int>(), none, null, now));
        // Set, no reading: unknown.
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("claude", null, thresholds, none, null, now));
        // A stale reading (its window has reset since): unknown.
        var stale = new Dictionary<string, LimitReading> { ["claude"] = Reading(10, now.AddHours(-6), now.AddHours(-1)) };
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("claude", null, thresholds, stale, null, now));
        // Fresh and below: OK; at or above: reached.
        Assert.Equal(WakeBudget.Ok, TeamBudget.Evaluate("claude", null, thresholds, new Dictionary<string, LimitReading> { ["claude"] = Reading(40, now.AddMinutes(-5), now.AddHours(2)) }, null, now));
        Assert.Equal(WakeBudget.Reached, TeamBudget.Evaluate("claude", null, thresholds, new Dictionary<string, LimitReading> { ["claude"] = Reading(85, now.AddMinutes(-5), now.AddHours(2)) }, null, now));
        // A child's plan free does not free the lead's: only the lead's own plan is read.
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("claude", null, thresholds, new Dictionary<string, LimitReading> { ["chatgpt"] = Reading(1, now.AddMinutes(-5), now.AddHours(2)) }, null, now));
        Assert.Equal(WakeBudget.Ok, TeamBudget.Evaluate("codex", null, thresholds, none, null, now));
    }

    [Fact]
    public async Task WakeWaits_CountEachKey_AcrossConcurrentWaits_Cancellations_AndTimeouts()
    {
        var waits = new WakeWaits();
        var key = Key();
        var child = new ChildTurns(TurnSignal.StopHook, () => T0);
        var turn = child.Begin();
        async Task Waiter(int index)
        {
            using var hold = waits.Hold(key);
            using var cancel = new CancellationTokenSource(index % 3 == 0 ? TimeSpan.FromMilliseconds(20) : Timeout.InfiniteTimeSpan);
            try { await child.WaitAsync(turn, TimeSpan.FromMilliseconds(index % 3 == 1 ? 30 : 400), cancel.Token); }
            catch (OperationCanceledException) { }
        }
        var tasks = Enumerable.Range(0, 24).Select(index => Task.Run(() => Waiter(index))).ToList();
        Assert.True(SpinWait.SpinUntil(() => waits.CountOf(key) > 0, 2000));
        Assert.True(waits.Contains(key));
        await Task.WhenAll(tasks);
        Assert.Equal(0, waits.CountOf(key));
        Assert.False(waits.Contains(key));
        Assert.Empty(waits.Snapshot());
        // A hold disposed twice ends once.
        var a = waits.Hold(key);
        var b = waits.Hold(key);
        a.Dispose();
        a.Dispose();
        Assert.Equal(1, waits.CountOf(key));
        b.Dispose();
        Assert.Equal(0, waits.CountOf(key));
    }

    [Fact]
    public void AllPending_CountsAnOlderResult_BehindANewerTurn()
    {
        var child = new ChildTurns(TurnSignal.StopHook, () => T0);
        var first = child.Begin();
        child.StopHookFired(T0);
        Assert.True(child.TryConfirm(first, "one"));
        child.Begin();
        Assert.Equal(ChildPending.Working, child.Pending);
        Assert.Equal([ChildPending.Working, ChildPending.Ready], child.AllPending());
        child.TakeOver();
        Assert.Empty(child.AllPending());
    }

    [Fact]
    public void CodexEvidence_NeedsAWorldStateRootRecord_AndAWholeMark()
    {
        var mark = TeamSkill.NewMark();
        string Rollout(params object[] records)
        {
            var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".jsonl");
            File.WriteAllText(path, string.Join("\n", records.Select(record => record is string text ? text : JsonSerializer.Serialize(record))) + "\n");
            return path;
        }
        object World(string rules) => new { type = "world_state", payload = new { state = new { tools = new Dictionary<string, string> { ["mcp__sicterm"] = rules } } } };
        Assert.Equal(SessionEvidence.Ours, CodexSessions.StrictLeadEvidenceOf(Rollout(World("Rules [" + mark + "] here")), mark));
        Assert.Equal(SessionEvidence.NotOurs, CodexSessions.StrictLeadEvidenceOf(Rollout(World("Rules [" + TeamSkill.NewMark() + "] here")), mark));
        // A fragment of a mark is no mark: unknown, not another pane's.
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.StrictLeadEvidenceOf(Rollout(World("Rules [sic- cut")), mark));
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.StrictLeadEvidenceOf(Rollout(World("Rules [sic-abc]")), mark));
        // Two marks cannot tell.
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.StrictLeadEvidenceOf(Rollout(World("[" + mark + "] [" + TeamSkill.NewMark() + "]")), mark));
        // A record that only names world_state is not one; a world_state line that does not parse is unknown.
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.StrictLeadEvidenceOf(Rollout(new { type = "event_msg", payload = new { note = "world_state [" + mark + "]" } }), mark));
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.StrictLeadEvidenceOf(Rollout("{\"type\":\"world_state\",\"payload\":", World("[" + mark + "]")), mark));
    }

    [Fact]
    public void LeadBudget_Antigravity_JudgesTheMatchedPoolAlone()
    {
        var now = DateTimeOffset.UtcNow;
        var thresholds = new Dictionary<string, int> { ["gemini"] = 80 };
        var groups = new AgyQuotaGroups([new AgyQuotaGroup("Gemini", "gemini-4-pro", ["gemini"]), new AgyQuotaGroup("Other", "claude-opus-5-5", ["other"])], now.AddMinutes(-5));
        LimitWindow Window(double used, DateTimeOffset readAt, bool fresh) => new(used, fresh ? now.AddHours(2) : readAt.AddMinutes(1), TimeSpan.FromHours(5));
        LimitReading Pools(bool geminiFresh, bool otherFresh, double geminiUsed = 10, double otherUsed = 10)
        {
            var readAt = now.AddHours(-1);
            return new(null, null, readAt, [new QuotaPool("gemini", "Gemini", Window(geminiUsed, readAt, geminiFresh), null), new QuotaPool("other", "Other", Window(otherUsed, readAt, otherFresh), null)]);
        }
        Dictionary<string, LimitReading> Of(LimitReading reading) => new() { ["gemini"] = reading };
        // The matched pool stale while another is fresh: unknown, never the other's freshness standing in.
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("agy", "gemini-4-pro", thresholds, Of(Pools(geminiFresh: false, otherFresh: true)), groups, now));
        // The matched pool fresh and below while another is stale or full: OK.
        Assert.Equal(WakeBudget.Ok, TeamBudget.Evaluate("agy", "gemini-4-pro", thresholds, Of(Pools(geminiFresh: true, otherFresh: false, otherUsed: 99)), groups, now));
        // The matched pool at its budget: reached.
        Assert.Equal(WakeBudget.Reached, TeamBudget.Evaluate("agy", "gemini-4-pro", thresholds, Of(Pools(true, true, geminiUsed: 90)), groups, now));
        // No model, a model no group maps, no groups or stale groups: unknown.
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("agy", null, thresholds, Of(Pools(true, true)), groups, now));
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("agy", "mystery-model", thresholds, Of(Pools(true, true)), groups, now));
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("agy", "gemini-4-pro", thresholds, Of(Pools(true, true)), null, now));
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("agy", "gemini-4-pro", thresholds, Of(Pools(true, true)), groups with { ReadAt = now.AddDays(-3) }, now));
        // A plan whose windows are partly stale: unknown.
        var mixed = new LimitReading(new LimitWindow(10, now.AddHours(2), TimeSpan.FromHours(5)), new LimitWindow(10, now.AddMinutes(-1), TimeSpan.FromDays(7)), now.AddDays(-1));
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("claude", null, new Dictionary<string, int> { ["claude"] = 80 }, new Dictionary<string, LimitReading> { ["claude"] = mixed }, null, now));
        // OpenCode with no provider told and a budget on a plan it may draw on: unknown.
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("opencode", null, new Dictionary<string, int> { ["claude"] = 80 }, new Dictionary<string, LimitReading>(), null, now));
    }

    [Fact]
    public async Task WakeWaits_MoveTheirSubAgentsVersion_OnEveryBeginAndEnd_HoweverEachEnds()
    {
        var waits = new WakeWaits();
        var key = Key();
        var child = new ChildTurns(TurnSignal.StopHook, () => T0);
        var turn = child.Begin();
        var before = waits.VersionOf(key.ChildPaneId);
        async Task Waiter(int index)
        {
            using var hold = waits.Hold(key);
            using var cancel = new CancellationTokenSource(index % 2 == 0 ? TimeSpan.FromMilliseconds(15) : Timeout.InfiniteTimeSpan);
            try { await child.WaitAsync(turn, TimeSpan.FromMilliseconds(index % 2 == 1 ? 25 : 500), cancel.Token); }
            catch (OperationCanceledException) { }
        }
        await Task.WhenAll(Enumerable.Range(0, 16).Select(index => Task.Run(() => Waiter(index))));
        Assert.Equal(0, waits.CountOf(key));
        // Sixteen began and sixteen ended, by timeout or cancellation alike: each moved the version once.
        Assert.Equal(before + 32, waits.VersionOf(key.ChildPaneId));
        Assert.Equal(0, waits.VersionOf("another"));
    }

    [Fact]
    public void LeadBudget_ASinglePoolReading_KeepsItsPool_AndAnotherModelsPoolNeverStandsIn()
    {
        var now = DateTimeOffset.UtcNow;
        var thresholds = new Dictionary<string, int> { ["gemini"] = 80 };
        var groups = new AgyQuotaGroups([new AgyQuotaGroup("Gemini", "Gemini 4 Pro", ["gemini"]), new AgyQuotaGroup("Other", "Claude Opus 5.5", ["3p"])], now.AddMinutes(-5));
        LimitReading? Parsed(string pool, double remaining) => UsageLimits.FromAgyStatusLine(
            "{\"model\":{\"display_name\":\"Gemini 4 Pro\"},\"quota\":{\"" + pool + "-5h\":{\"remaining_fraction\":" + remaining.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"reset_in_seconds\":3600}}}", now, groups);
        var gemini = Parsed("gemini", 0.9)!;
        Assert.Null(gemini.Pools);
        Assert.Equal("gemini", gemini.PoolId);
        Assert.Equal(WakeBudget.Ok, TeamBudget.Evaluate("agy", "Gemini 4 Pro", thresholds, new Dictionary<string, LimitReading> { ["gemini"] = gemini }, groups, now));
        Assert.Equal(WakeBudget.Reached, TeamBudget.Evaluate("agy", "Gemini 4 Pro", thresholds, new Dictionary<string, LimitReading> { ["gemini"] = Parsed("gemini", 0.1)! }, groups, now));
        // A partial reading holding only another model's healthy pool: unknown, never OK.
        var other = Parsed("3p", 0.95)!;
        Assert.Equal("3p", other.PoolId);
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("agy", "Gemini 4 Pro", thresholds, new Dictionary<string, LimitReading> { ["gemini"] = other }, groups, now));
        // A reading that names no pool, and a model no group maps: unknown.
        var unnamed = gemini with { PoolId = null };
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("agy", "Gemini 4 Pro", thresholds, new Dictionary<string, LimitReading> { ["gemini"] = unnamed }, groups, now));
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("agy", "Mystery 1", thresholds, new Dictionary<string, LimitReading> { ["gemini"] = gemini }, groups, now));
        // The pool survives being kept and read back.
        Assert.Equal("gemini", UsageLimits.Deserialize(UsageLimits.Serialize(gemini))!.PoolId);
    }

    [Fact]
    public void LeadBudget_ChatGpt_NeedsTheLoginReadNow_AndNeverTheLastAccountsReading()
    {
        var now = DateTimeOffset.UtcNow;
        var window = new LimitWindow(10, now.AddHours(2), TimeSpan.FromHours(5));
        var older = new LimitReading(window, null, now.AddMinutes(-30));
        var newer = new LimitReading(window with { UsedPercent = 90 }, null, now.AddMinutes(-1));
        var known = new PlanAccount("aaaa", DateTimeOffset.MinValue);
        // The login file could not be read: the kept account cannot stand in for it.
        Assert.Null(TeamBudget.ChatGptReading(null, known, known, KeptRead.Valid, older, newer, "aaaa"));
        Assert.Null(TeamBudget.ChatGptReading("aaaa", PlanAccount.Unreadable, known, KeptRead.Valid, older, newer, "aaaa"));
        Assert.Null(TeamBudget.ChatGptReading("bbbb", known, known, KeptRead.Valid, older, newer, "aaaa"));
        // The same account: the newer of the two.
        Assert.Same(newer, TeamBudget.ChatGptReading("aaaa", known, known, KeptRead.Valid, older, newer, "aaaa"));
        // A new account, counting from when it was first seen: the held reading (the last account's) is not taken, and a kept
        // one from before the change does not count.
        var changed = new PlanAccount("bbbb", now.AddMinutes(-10));
        Assert.Null(TeamBudget.ChatGptReading("bbbb", changed, known, KeptRead.Valid, older, newer, "aaaa"));
        var since = new LimitReading(window, null, now.AddMinutes(-2));
        Assert.Same(since, TeamBudget.ChatGptReading("bbbb", changed, known, KeptRead.Valid, since, newer, "aaaa"));
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("codex", null, new Dictionary<string, int> { ["chatgpt"] = 80 }, new Dictionary<string, LimitReading>(), null, now));
    }

    [Fact]
    public void CodexDiscovery_CoversEveryLocalAndUtcDate_AndRefusesASpanItCannot()
    {
        var root = Path.Combine(_root, "days");
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        for (var day = now.AddDays(-45); day <= now.AddDays(1); day = day.AddDays(1))
            Directory.CreateDirectory(Path.Combine(root, day.ToString("yyyy"), day.ToString("MM"), day.ToString("dd")));
        var thirty = CodexSessions.DayFolders(root, now.AddDays(-30), now, out var spanned);
        Assert.True(spanned);
        Assert.Contains(thirty, folder => folder.EndsWith(Path.Combine("2026", "12", "20"), StringComparison.Ordinal));
        Assert.Contains(thirty, folder => folder.EndsWith(Path.Combine("2026", "11", "20"), StringComparison.Ordinal));
        var forty = CodexSessions.DayFolders(root, now.AddDays(-40), now, out var whole);
        Assert.False(whole);
        // The newest dates are the ones looked through.
        Assert.Contains(forty, folder => folder.EndsWith(Path.Combine("2026", "12", "20"), StringComparison.Ordinal));
        Assert.True(forty.Count <= CodexSessions.MaxDayFolders);
    }

    [Fact]
    public void KeptReadings_ThatAreMissingUnreadableOrMalformed_NeverLetAHeldReadingStandIn()
    {
        var now = DateTimeOffset.UtcNow;
        var healthy = new LimitReading(new LimitWindow(10, now.AddHours(2), TimeSpan.FromHours(5)), null, now.AddMinutes(-1));
        var thresholds = new Dictionary<string, int> { ["claude"] = 80 };
        WakeBudget Judge(KeptRead read, LimitReading? disk)
        {
            var latest = TeamBudget.Refreshed(read, disk, healthy);
            return TeamBudget.Evaluate("claude", null, thresholds, latest is null ? new Dictionary<string, LimitReading>() : new() { ["claude"] = latest }, null, now);
        }
        var folder = ClaudeStatusLine.LimitsFolder(Data);
        Directory.CreateDirectory(folder);
        var claude = Path.Combine(folder, ClaudeStatusLine.ReadingFile);
        // Missing.
        Assert.Equal(KeptRead.Missing, ClaudeStatusLine.TryRead(Data, out var missing));
        Assert.Equal(WakeBudget.Unknown, Judge(KeptRead.Missing, missing));
        // Malformed: not JSON, and JSON holding no window.
        File.WriteAllText(claude, "{ not json");
        Assert.Equal(KeptRead.Malformed, ClaudeStatusLine.TryRead(Data, out var broken));
        Assert.Equal(WakeBudget.Unknown, Judge(KeptRead.Malformed, broken));
        File.WriteAllText(claude, "{}");
        Assert.Equal(KeptRead.Malformed, ClaudeStatusLine.TryRead(Data, out _));
        // Inaccessible: held open with no sharing.
        File.WriteAllText(claude, UsageLimits.Serialize(healthy));
        using (new FileStream(claude, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(KeptRead.Unreadable, ClaudeStatusLine.TryRead(Data, out var locked));
            Assert.Equal(WakeBudget.Unknown, Judge(KeptRead.Unreadable, locked));
        }
        // Read: the newer of it and the held one.
        Assert.Equal(KeptRead.Valid, ClaudeStatusLine.TryRead(Data, out var good));
        Assert.Equal(WakeBudget.Ok, Judge(KeptRead.Valid, good));
        // The ChatGPT and Antigravity files alike; a ChatGPT read that failed leaves no reading for the current account either.
        File.WriteAllText(Path.Combine(folder, ChatGptPlan.ReadingFile), "[]");
        Assert.Equal(KeptRead.Malformed, ChatGptPlan.TryRead(Data, out _));
        var account = new PlanAccount("aaaa", DateTimeOffset.MinValue);
        Assert.Null(TeamBudget.ChatGptReading("aaaa", account, account, KeptRead.Malformed, null, healthy, "aaaa"));
        Assert.Null(TeamBudget.ChatGptReading("aaaa", account, account, KeptRead.Unreadable, null, healthy, "aaaa"));
        File.WriteAllText(Path.Combine(folder, AgyStatusLine.ReadingFile), "{\"groups\":[]}");
        Assert.Equal(KeptRead.Malformed, AgyStatusLine.TryRead(Data, out _));
        Assert.Equal(KeptRead.Missing, AgyStatusLine.TryRead(Path.Combine(_root, "nowhere"), out _));
    }

    [Fact]
    public void KeptReading_MissingAnyWindowField_IsMalformed_AndTheHeldReadingNeverStandsIn()
    {
        var now = DateTimeOffset.UtcNow;
        var window = new LimitWindow(30, now.AddHours(2), TimeSpan.FromHours(5));
        var healthy = new LimitReading(window, null, now.AddMinutes(-1));
        var pooled = new LimitReading(window, null, now, [new QuotaPool("gemini", "Gemini", window, null), new QuotaPool("3p", "Other", null, window)]);
        Assert.Equal(KeptRead.Valid, UsageLimits.Parsed(UsageLimits.Serialize(healthy), out _));
        Assert.Equal(KeptRead.Valid, UsageLimits.Parsed(UsageLimits.Serialize(pooled), out _));
        string Without(LimitReading reading, Action<System.Text.Json.Nodes.JsonObject> change)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(UsageLimits.Serialize(reading))!.AsObject();
            change(node);
            return node.ToJsonString();
        }
        var broken = new Dictionary<string, string>
        {
            ["no share used"] = Without(healthy, root => root["Short"]!.AsObject().Remove("UsedPercent")),
            ["empty window"] = Without(healthy, root => root["Short"] = new System.Text.Json.Nodes.JsonObject()),
            ["no reset"] = Without(healthy, root => root["Short"]!.AsObject().Remove("ResetsAt")),
            ["no length"] = Without(healthy, root => root["Short"]!.AsObject().Remove("Length")),
            ["zero length"] = Without(healthy, root => root["Short"]!["Length"] = "00:00:00"),
            ["share as text"] = Without(healthy, root => root["Short"]!["UsedPercent"] = "30"),
            ["negative share"] = Without(healthy, root => root["Short"]!["UsedPercent"] = -5),
            ["no time read"] = Without(healthy, root => root.Remove("ReadAt")),
            ["pool with no id"] = Without(pooled, root => root["Pools"]![0]!.AsObject().Remove("Id")),
            ["pool with no window"] = Without(pooled, root => { root["Pools"]![1]!.AsObject().Remove("Long"); }),
            ["pool window with no share"] = Without(pooled, root => root["Pools"]![0]!["Short"]!.AsObject().Remove("UsedPercent")),
            ["pools not a list"] = Without(pooled, root => root["Pools"] = new System.Text.Json.Nodes.JsonObject()),
        };
        var thresholds = new Dictionary<string, int> { ["claude"] = 80 };
        foreach (var (name, json) in broken)
        {
            Assert.True(KeptRead.Malformed == UsageLimits.Parsed(json, out var reading), name);
            Assert.Null(reading);
            var latest = TeamBudget.Refreshed(KeptRead.Malformed, reading, healthy);
            Assert.Null(latest);
            Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("claude", null, thresholds, new Dictionary<string, LimitReading>(), null, now));
        }
        // The same through the file a wake reads.
        var folder = ClaudeStatusLine.LimitsFolder(Data);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ClaudeStatusLine.ReadingFile), broken["no share used"]);
        Assert.Equal(KeptRead.Malformed, ClaudeStatusLine.TryRead(Data, out _));
        File.WriteAllText(Path.Combine(folder, ChatGptPlan.ReadingFile), broken["empty window"]);
        Assert.Equal(KeptRead.Malformed, ChatGptPlan.TryRead(Data, out _));
        File.WriteAllText(Path.Combine(folder, AgyStatusLine.ReadingFile), broken["pool with no id"]);
        Assert.Equal(KeptRead.Malformed, AgyStatusLine.TryRead(Data, out _));
    }

    [Fact]
    public void ChatGptHeldReading_OfThePreviousAccount_NeverReturns_OnTheNextRefresh_EvenDatedAheadOfTheChange()
    {
        var now = DateTimeOffset.UtcNow;
        var window = new LimitWindow(20, now.AddHours(2), TimeSpan.FromHours(5));
        var first = new PlanAccount("aaaa", DateTimeOffset.MinValue);
        var second = new PlanAccount("bbbb", now.AddMinutes(-1));
        var held = new HeldAccountReading();
        held.Kept(first);
        // The first account's reading, its time a few seconds past the second's start (a clock running ahead); the file on disk
        // predates the change.
        var skewed = new LimitReading(window with { UsedPercent = 95 }, null, second.Since.AddSeconds(3));
        var disk = new LimitReading(window, null, second.Since.AddMinutes(-5));
        // The refresh that publishes the change: set aside.
        Assert.False(held.Stands(second));
        Assert.Null(TeamBudget.ChatGptReading("bbbb", second, first, KeptRead.Valid, disk, skewed, held.Owner));
        // The next refresh, the second account now the known one: still set aside, though its date counts from the change.
        Assert.Null(TeamBudget.ChatGptReading("bbbb", second, second, KeptRead.Valid, disk, skewed, held.Owner));
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("codex", null, new Dictionary<string, int> { ["chatgpt"] = 80 }, new Dictionary<string, LimitReading>(), null, now));
        // A reading kept under the second account stands.
        var own = new LimitReading(window, null, now);
        held.Kept(second);
        Assert.True(held.Stands(second));
        Assert.Same(own, TeamBudget.ChatGptReading("bbbb", second, second, KeptRead.Valid, disk, own, held.Owner));
        Assert.True(held.Stands(null));
    }

    [Fact]
    public async Task ChatGptKeptReading_OfThePreviousAccount_OnDiskOrHeld_NeverCounts_AndTheNewAccountsOwnDoes()
    {
        var now = DateTimeOffset.UtcNow;
        var window = new LimitWindow(20, now.AddHours(2), TimeSpan.FromHours(5));
        var first = new PlanAccount("aaaa", DateTimeOffset.MinValue);
        var second = new PlanAccount("bbbb", now.AddMinutes(-1));
        var thresholds = new Dictionary<string, int> { ["chatgpt"] = 80 };
        // The first account's reading, below the budget, its time 3 s past the second's start (a clock running ahead): kept under
        // the first account, and as a file from before readings named their account.
        var skewed = first.Own(new LimitReading(window, null, second.Since.AddSeconds(3)))!;
        Assert.Equal("aaaa", skewed.Account);
        var untagged = skewed with { Account = null };
        var store = new ChatGptStore(Data);
        foreach (var previous in new[] { skewed, untagged })
        {
            ChatGptPlan.Write(Data, previous);
            Assert.Equal(KeptRead.Valid, ChatGptPlan.TryRead(Data, out var disk));
            Assert.Equal(previous.Account, disk!.Account);
            // Two refreshes across the change, the reading on disk and held alike: the change's own, then the next.
            Assert.Null(TeamBudget.ChatGptReading("bbbb", second, first, KeptRead.Valid, disk, previous, previous.Account));
            Assert.Null(TeamBudget.ChatGptReading("bbbb", second, second, KeptRead.Valid, disk, previous, previous.Account));
            Assert.Null(TeamBudget.ChatGptReading("bbbb", second, second, KeptRead.Valid, disk, null, null));
            Assert.Null(second.Owned(previous));
        }
        Assert.Equal(WakeBudget.Unknown, TeamBudget.Evaluate("codex", null, thresholds, new Dictionary<string, LimitReading>(), null, now));
        // A reading kept under the second account counts at once, its time just past the change.
        Assert.NotNull(second.Owned(new LimitReading(window, null, second.Since.AddSeconds(1)) { Account = "bbbb" }));
        // A fresh reading of the second account (from Codex's logs, naming no account) is kept under it, and replaces the first
        // account's file though that one's time reads later.
        ChatGptPlan.Write(Data, skewed with { ReadAt = second.Since.AddSeconds(30) });
        Assert.Null(second.Own(new LimitReading(window, null, second.Since.AddSeconds(1))));
        var own = second.Own(new LimitReading(window with { UsedPercent = 40 }, null, second.Since.AddSeconds(10)));
        Assert.NotNull(own);
        Assert.True(await store.KeepAsync(second, own));
        Assert.Null(second.Owned(skewed with { ReadAt = second.Since.AddSeconds(30) }));
        Assert.Equal(KeptRead.Valid, ChatGptPlan.TryRead(Data, out var kept));
        Assert.Equal("bbbb", kept!.Account);
        Assert.Equal(own, kept);
        var reading = TeamBudget.ChatGptReading("bbbb", second, second, KeptRead.Valid, kept, null, null);
        Assert.Equal(own, reading);
        Assert.Equal(WakeBudget.Ok, TeamBudget.Evaluate("codex", null, thresholds, new Dictionary<string, LimitReading> { ["chatgpt"] = reading! }, null, now));
        // One that names no account counts once clear of the change's clock skew, and under the first account ever seen.
        Assert.NotNull(second.Owned(untagged with { ReadAt = second.Since + PlanAccount.OwnerSkew }));
        Assert.NotNull(first.Owned(untagged));
        // A kept account that is no string is no reading.
        Assert.Equal(KeptRead.Malformed, UsageLimits.Parsed(UsageLimits.Serialize(own).Replace("\"bbbb\"", "42"), out _));
    }
}
