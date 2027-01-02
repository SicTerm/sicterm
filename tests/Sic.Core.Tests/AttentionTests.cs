using System.Text;
using Sic.Core.Agents;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>When an agent calls the user, and which sound that is: <see cref="AttentionWatch"/> and <see cref="AlertGate"/> put together as the window has them.</summary>
public sealed class AttentionTests
{
    private const string Attention = "attention", Ready = "ready";

    /// <summary>The window: its settings, its panes and the sounds it rang.</summary>
    private sealed class Window
    {
        public ManualTime Time { get; } = new();
        public AttentionWatch Watch { get; }
        public AlertGate Gate { get; }
        public List<string> Rang { get; } = [];
        public List<Pane> Panes { get; } = [];
        /// <summary>Each list in Settings on a sound, not on None.</summary>
        public bool ReadyWanted { get; set; } = true;
        public bool Wanted { get; set { field = value; Watch.On = value; } } = true;
        public bool InView { get; set; } = true;
        public Pane? Active { get; set; }
        /// <summary>The PC's clock, which presence goes by, and which may be set back.</summary>
        public DateTimeOffset Clock => Time.GetUtcNow();

        public Window() => (Watch, Gate) = (new(Time), new(Time));

        public Pane Add(string id, bool subAgent = false, string tool = "claude", bool selected = true)
        {
            var pane = new Pane(this, id, subAgent, tool, selected);
            Panes.Add(pane);
            return pane;
        }

        /// <summary>The window's timer, twice a second: attention first, then the turns that ended.</summary>
        public void Wait(double seconds)
        {
            for (var ticks = (int)(seconds * 2); ticks > 0; ticks--)
            {
                Time.Advance(TimeSpan.FromSeconds(0.5));
                foreach (var pane in Panes) pane.Look();
                foreach (var pane in Panes) pane.Turns();
            }
        }

        public void Call() { if (Gate.Attention(Wanted)) Rang.Add(Attention); }
        public void Chime() { if (Gate.Ready(ReadyWanted)) Rang.Add(Ready); }
    }

    private sealed class Pane(Window window, string id, bool subAgent, string tool, bool selected)
    {
        private readonly PresenceTracker _presence = new(tool, selected);
        private OutputWatch _output = new(ThemeCatalog.Terminal);
        private RunInput _input = new(window.Time);
        private long _run = 1;
        private int _turns;
        private bool _running = true;
        private PaneBreaks _broken;

        /// <summary>A sub-agent's latest turn, and the upgrade prompt it waits on now.</summary>
        public string? Turn { get; set; } = subAgent ? "turn_1" : null;
        public long? Upgrade { get; set; }

        private AttentionPane Standing => new(id, _run, subAgent, window.InView && window.Active == this, tool == "shell", _input.At, Turn, Upgrade, _input.EnteredAt);

        /// <summary>The program's own bytes, read as the terminal reads them.</summary>
        public Pane Says(string state)
        {
            _output.Add(Encoding.ASCII.GetBytes("\u001b]7501;state=" + state + "\u0007"));
            _presence.Report(ProgramStatus.Parse("state=" + state)!, window.Clock);
            Look();
            Turns();
            return this;
        }

        public void Look() { if (window.Watch.Look(Standing, _output.Prompt, _running, _broken)) window.Call(); }

        public void Turns()
        {
            var state = _presence.State(window.Clock);
            if (_presence.TurnsEnded == _turns) return;
            _turns = _presence.TurnsEnded;
            if (AlertGate.RingsReady(state, window.Wanted)) window.Chime();
        }

        public void Types(bool enter = false) { _input.Record(enter); _presence.Input(window.Clock); }

        /// <summary>Output alone, by which an agent that reports nothing is seen to work.</summary>
        public void Draws() => _presence.Output(window.Clock);

        public void NewConversation() => window.Watch.NewConversation(Standing);

        public void Exits(int code, bool asked = false)
        {
            _running = false;
            _broken = AttentionWatch.BreaksOf(SessionProcess.Exited, _running, AttentionWatch.FailedExit(code, tool == "shell", asked, _input.Since), outputLost: false, _viewLost);
            Look();
        }

        private bool _viewLost;

        public void LosesItsView()
        {
            _viewLost = true;
            _broken = AttentionWatch.BreaksOf(SessionProcess.Failed, _running, exitFailed: false, outputLost: false, _viewLost);
            Look();
        }

        public void FindsItsView() { (_viewLost, _broken) = (false, PaneBreaks.None); Look(); }

        /// <summary>Its terminal is let go of, and with it the view that was lost.</summary>
        public void FailsToStart()
        {
            (_running, _viewLost) = (false, false);
            _broken = AttentionWatch.BreaksOf(SessionProcess.Failed, _running, exitFailed: false, outputLost: false, _viewLost);
            Look();
        }

        public void StartsAgain() { StartsAgainUnseen(); Look(); }

        public void StartsAgainUnseen() => (_run, _running, _broken, _viewLost, _output, _input) = (_run + 1, true, PaneBreaks.None, false, new(ThemeCatalog.Terminal), new(window.Time));

        /// <summary>What the team record tells of the sub-agent's latest turn.</summary>
        public void Team(CommsKind kind, string? detail = null, long? upgrade = null) =>
            Team(new CommsEntry(1, window.Clock, kind, id, "Reviewer", "", Turn: Turn, Detail: detail) { Upgrade = upgrade });

        public void Team(CommsEntry entry) { if (window.Watch.Team(Standing, entry)) window.Call(); }

        /// <summary>Its upgrade prompt of that number comes up, and the team record tells of it.</summary>
        public void AsksForUpgrade(long number) { Upgrade = number; Team(CommsKind.Blocked, WaitAnswer.QuotaUpgrade, number); }
    }

    private readonly Window _window = new();

    private Pane ActiveLead() => _window.Active = _window.Add("lead").Says("working");

    [Fact]
    public void SubAgentsBlockedTogetherBesideTheirActiveLeadRingOnceAtOnce()
    {
        var lead = ActiveLead();
        var children = new[] { "one", "two", "three" }.Select(id => _window.Add(id, subAgent: true).Says("working")).ToList();
        lead.Types();
        foreach (var child in children) child.Says("blocked:kind=permission");
        Assert.Equal([Attention], _window.Rang);
        // Nor does time alone ring for them again.
        _window.Wait(60);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void ASubAgentBlockedLaterThanTheFirstRingsForItself()
    {
        ActiveLead();
        var (one, two) = (_window.Add("one", subAgent: true).Says("working"), _window.Add("two", subAgent: true).Says("working"));
        one.Says("blocked:kind=permission");
        _window.Wait(3);
        two.Says("blocked:kind=question");
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Theory]
    [InlineData("permission")]
    [InlineData("question")]
    [InlineData("auth")]
    public void ASubAgentBehindTheZoomedLeadRingsAtOnceWhateverItWaitsFor(string kind)
    {
        // The card has the keyboard; the pane behind it is in the selected tab of a window in view all the same.
        ActiveLead().Types();
        _window.Add("behind", subAgent: true).Says("working").Says("blocked:kind=" + kind);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void ASubAgentRingsAtOnceEvenInThePaneInUse()
    {
        _window.Active = _window.Add("child", subAgent: true).Says("working");
        _window.Active.Types();
        _window.Active.Says("blocked:kind=permission");
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void APromptOutsideThePaneInUseRingsAtOnce()
    {
        ActiveLead();
        _window.Add("beside").Says("working").Says("blocked:kind=question");
        Assert.Equal([Attention], _window.Rang);
        _window.Wait(3);
        _window.Add("elsewhere", selected: false).Says("blocked:kind=auth");
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void APromptInThePaneInUseRingsAtOnceWithTheWindowOutOfView()
    {
        var lead = ActiveLead();
        _window.InView = false;
        lead.Says("blocked:kind=permission");
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void APromptInThePaneInUseRingsOnceAfterTenSecondsWithNoAnswer()
    {
        var lead = ActiveLead();
        lead.Says("blocked:kind=permission");
        Assert.True(_window.Watch.Waiting);
        _window.Wait(9.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Attention], _window.Rang);
        Assert.False(_window.Watch.Waiting);
        _window.Wait(60);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void APromptInThePaneInUseThatIsAnsweredNeverRings()
    {
        var lead = ActiveLead();
        lead.Says("blocked:kind=permission");
        _window.Wait(4);
        lead.Types();
        lead.Says("working");
        Assert.False(_window.Watch.Waiting);
        _window.Wait(60);
        Assert.Empty(_window.Rang);
    }

    [Fact]
    public void KeysInThePaneInUseHoldTheRingBackUntilTenSecondsAfterTheLast()
    {
        var lead = ActiveLead();
        lead.Says("blocked:kind=question");
        for (var key = 0; key < 5; key++) { _window.Wait(6); lead.Types(); }
        Assert.Empty(_window.Rang);
        _window.Wait(9.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void LeavingForAnotherDesktopOrPaneDoesNotLoseThePromptThatWaits()
    {
        var lead = ActiveLead();
        lead.Says("blocked:kind=question");
        _window.Wait(3);
        _window.InView = false;
        _window.Active = _window.Add("other");
        _window.Wait(6.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void TheSamePromptSaidAgainIsNoNewsAndAnotherOneIs()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working").Says("blocked:kind=permission");
        _window.Wait(5);
        child.Says("blocked:kind=permission");
        _window.Wait(5);
        Assert.Equal([Attention], _window.Rang);
        // Of another kind, with no work reported between them.
        child.Says("blocked:kind=question");
        Assert.Equal([Attention, Attention], _window.Rang);
        _window.Wait(5);
        // And the same kind once more, after work.
        child.Says("working").Says("blocked:kind=question");
        Assert.Equal([Attention, Attention, Attention], _window.Rang);
    }

    [Fact]
    public void PromptsAreCountedAnewInEachRunOfThePane()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("blocked:kind=auth");
        _window.Wait(5);
        child.StartsAgain();
        child.Says("blocked:kind=auth");
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void AStopOnlyTheTeamRecordTellsOfRingsOncePerTurn()
    {
        ActiveLead();
        // Codex goes on saying that it works.
        var child = _window.Add("child", subAgent: true, tool: "codex").Says("working");
        child.Team(CommsKind.Quota);
        Assert.Equal([Attention], _window.Rang);
        _window.Wait(60);
        child.Team(CommsKind.TurnEnded);
        Assert.Equal([Attention], _window.Rang);
        child.Turn = "turn_2";
        child.Team(CommsKind.Quota);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void AnUpgradePromptRingsOnceAndNotAgainAsItsTurnStopsAtTheLimit()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true, tool: "agy").Says("working");
        child.AsksForUpgrade(1);
        // Whatever the agent goes on saying of itself, its report of that very prompt among it.
        child.Says("working");
        _window.Wait(3);
        child.Says("blocked");
        _window.Wait(30);
        child.Team(CommsKind.Quota);
        Assert.Equal([Attention], _window.Rang);
        // Another such prompt in the same turn is one of its own.
        child.AsksForUpgrade(2);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Theory]
    [InlineData("error", CommsKind.Quota)]
    [InlineData("error", CommsKind.TurnEnded)]
    [InlineData("blocked:kind=question", CommsKind.Quota)]
    public void AStopTheTerminalReportedIsNotToldAgainByTheTeamRecordNorTheOtherWayRoundHoweverLate(string report, CommsKind kind)
    {
        ActiveLead();
        var first = _window.Add("first", subAgent: true).Says("working").Says(report);
        // The last of the looks at the agent's records comes 15.3 s after the report, and later while its lead waits.
        _window.Wait(40);
        first.Team(kind);
        Assert.Equal([Attention], _window.Rang);

        var second = _window.Add("second", subAgent: true).Says("working");
        second.Team(kind);
        _window.Wait(40);
        second.Says(report);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void AStopAfterThePromptBeforeItWasAnsweredIsNews()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("blocked:kind=permission");
        _window.Wait(3);
        child.Says("working");
        _window.Wait(3);
        child.Team(CommsKind.Quota);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Theory]
    [InlineData("blocked:kind=permission")]
    [InlineData("blocked:kind=auth")]
    [InlineData("blocked:kind=question")]
    [InlineData("error")]
    public void WhatTheTerminalTellsRightAfterAnUpgradePromptIsNews(string report)
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true, tool: "agy").Says("working");
        child.AsksForUpgrade(1);
        _window.Wait(3);
        child.Says(report);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void APromptWithoutANameIsTheUpgradePromptOnlyWhileThatIsThere()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true, tool: "agy").Says("working");
        child.AsksForUpgrade(1);
        _window.Wait(3);
        child.Says("blocked");
        Assert.Equal([Attention], _window.Rang);
        child.Says("working");
        child.Upgrade = null;
        child.Says("blocked");
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void AnUpgradePromptTheTerminalToldOfFirstIsNotToldAgainWhileItStands()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true, tool: "agy").Says("working").Says("blocked");
        _window.Wait(20);
        child.AsksForUpgrade(1);
        Assert.Equal([Attention], _window.Rang);
        // The terminal has said nothing new, and this is another prompt all the same.
        child.AsksForUpgrade(2);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void APermissionRightAfterAStopIsNews()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working");
        child.Team(CommsKind.Quota);
        _window.Wait(3);
        child.Says("blocked:kind=permission");
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void AStopOfTheNextTurnIsNewsHoweverSoon()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working").Says("error");
        _window.Wait(3);
        child.Turn = "turn_2";
        child.Team(CommsKind.Quota);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void ATurnOfTheNextRunIsNotTheOneOfTheSameNumberBefore()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working");
        child.AsksForUpgrade(1);
        child.Team(CommsKind.Quota);
        _window.Wait(3);
        // The team record may tell of the new run before the pane is looked at in it.
        child.StartsAgainUnseen();
        child.Team(CommsKind.Quota);
        _window.Wait(3);
        child.AsksForUpgrade(1);
        Assert.Equal([Attention, Attention, Attention], _window.Rang);
    }

    [Theory]
    [InlineData(CommsKind.Reply, null)]
    [InlineData(CommsKind.Exited, null)]
    [InlineData(CommsKind.Closed, null)]
    [InlineData(CommsKind.TakenOver, null)]
    // The terminal tells of these.
    [InlineData(CommsKind.Blocked, "permission")]
    public void RoutineTeamLinesAreQuiet(CommsKind kind, string? detail)
    {
        ActiveLead();
        _window.Add("child", subAgent: true).Says("working").Team(kind, detail: detail);
        Assert.Empty(_window.Rang);
    }

    [Fact]
    public void WhatTheTeamLogMakesOfAnUpgradePromptRings()
    {
        var (turns, log) = (new ChildTurns(TurnSignal.StopHook), new TeamCommsLog());
        var turn = turns.Begin();
        turns.Reported(ProgramState.Working);
        Assert.Empty(log.Observe("lead", "child", "Reviewer", turns));
        Assert.True(turns.UpgradeShown(turn, turns.EndGeneration, 1));
        var entry = Assert.Single(log.Observe("lead", "child", "Reviewer", turns));
        Assert.Equal(1, entry.Upgrade);
        Assert.True(new AttentionWatch().Team(new("child", SubAgent: true), entry));
    }

    [Fact]
    public void AnUpgradePromptThatIsStillThereAfterATakeoverAndAHandBackRingsNoMore()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true, tool: "agy").Says("working");
        var (turns, log) = (new ChildTurns(TurnSignal.StatusAndTranscript), new TeamCommsLog());
        child.Turn = turns.Begin(new TurnExpectation("k3m9ab", 0));
        turns.Reported(ProgramState.Working);
        Assert.True(turns.UpgradeShown(child.Turn, turns.EndGeneration, 1));
        Assert.Equal(1, Observed());
        Assert.Equal([Attention], _window.Rang);

        _window.Wait(30);
        turns.TakeOver();
        Assert.Null(Observed());
        _window.Wait(30);
        turns.HandBack();
        Assert.Null(Observed());
        Assert.True(turns.UpgradeShown(child.Turn, turns.EndGeneration, 1));
        // The team record has a line for it once more, and it is told from another by its number.
        Assert.Equal(1, Observed());
        Assert.Equal([Attention], _window.Rang);

        Assert.True(turns.UpgradeGone(child.Turn));
        Assert.Null(Observed());
        Assert.True(turns.UpgradeShown(child.Turn, turns.EndGeneration, 2));
        Assert.Equal(2, Observed());
        Assert.Equal([Attention, Attention], _window.Rang);

        // As the window hears of each change; the number of the upgrade prompt a line is of.
        long? Observed()
        {
            child.Upgrade = turns.Current is { Status: TurnStatus.Blocked, BlockedKind: WaitAnswer.QuotaUpgrade } turn ? turn.Upgrade : null;
            var entries = log.Observe("lead", "child", "Reviewer", turns);
            foreach (var entry in entries) child.Team(entry);
            return entries.SingleOrDefault(entry => entry.Kind == CommsKind.Blocked)?.Upgrade;
        }
    }

    [Fact]
    public void AnAgentsErrorRingsAndACompletionDoesNot()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working");
        child.Says("done").Says("idle");
        Assert.Empty(_window.Rang);
        child.Says("working").Says("error");
        Assert.Equal([Attention], _window.Rang);
        _window.Wait(5);
        child.Says("error");
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void AnErrorInThePaneInUseWaitsForTheUserAsAPromptDoesAndAKeyThereSettlesIt()
    {
        var lead = ActiveLead();
        lead.Says("error").Says("idle");
        _window.Wait(9.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Attention], _window.Rang);

        lead.Says("working").Says("error");
        _window.Wait(2);
        lead.Types();
        _window.Wait(60);
        Assert.Equal([Attention], _window.Rang);
    }

    [Theory]
    [InlineData(0, false, "claude", false)]
    [InlineData(1, false, "claude", true)]
    [InlineData(unchecked((int)0xC0000005), false, "codex", true)]
    // Asked for by SicTerm, by Ctrl+C on either side, or a shell whose last command failed.
    [InlineData(1, true, "claude", false)]
    [InlineData(130, false, "claude", false)]
    [InlineData(unchecked((int)0xC000013A), false, "claude", false)]
    [InlineData(1, false, "shell", false)]
    public void OnlyAFailedExitNobodyAskedForRings(int code, bool asked, string tool, bool rings)
    {
        ActiveLead();
        _window.Add("child", subAgent: true, tool: tool).Exits(code, asked);
        _window.Wait(60);
        Assert.Equal(rings ? [Attention] : [], _window.Rang);
    }

    [Fact]
    public void AnExitRightAfterTheUsersKeysIsTheirsAndStaysSo()
    {
        var lead = ActiveLead();
        lead.Types();
        _window.Wait(1);
        lead.Exits(1);
        _window.Wait(60);
        Assert.Empty(_window.Rang);
    }

    [Fact]
    public void AnAgentThatBreaksOffWithItsPromptOpenRingsForTheFailureInstead()
    {
        var lead = ActiveLead();
        lead.Says("blocked:kind=permission");
        _window.Wait(5);
        lead.Exits(1);
        _window.Wait(9.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void AnErrorAndTheExitThatFollowsItRingOnce()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working").Says("error");
        _window.Wait(4);
        child.Exits(1);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void AShellsProgramRingsForItsPromptButNotForItsError()
    {
        ActiveLead();
        var shell = _window.Add("shell", tool: "shell").Says("working").Says("error");
        Assert.Empty(_window.Rang);
        shell.Says("working").Says("blocked:kind=question");
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void WithBothOffNothingRingsAndNothingIsMadeUpForLater()
    {
        (_window.ReadyWanted, _window.Wanted) = (false, false);
        var lead = ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("blocked:kind=permission");
        child.Team(CommsKind.Quota);
        lead.Says("blocked:kind=permission");
        _window.Wait(20);
        (_window.ReadyWanted, _window.Wanted) = (true, true);
        _window.Wait(20);
        Assert.Empty(_window.Rang);
        // Nor did the silence count as a sound just rung.
        child.Says("working").Says("blocked:kind=permission");
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void APromptThatCameWhileSilentStaysSilentWhenTheSoundIsTurnedOnBeforeItsTenSecondsAreOver()
    {
        _window.Wanted = false;
        var lead = ActiveLead();
        lead.Says("blocked:kind=permission");
        Assert.False(_window.Watch.Waiting);
        _window.Wait(5);
        _window.Wanted = true;
        _window.Wait(30);
        Assert.Empty(_window.Rang);
        // The next one waits and rings as ever.
        lead.Says("working").Says("blocked:kind=permission");
        _window.Wait(10);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void TurningTheSoundOffEndsWhatWaitedEvenForAMoment()
    {
        ActiveLead().Says("blocked:kind=permission");
        _window.Wait(5);
        // With no look in between.
        _window.Wanted = false;
        _window.Wanted = true;
        Assert.False(_window.Watch.Waiting);
        _window.Wait(30);
        Assert.Empty(_window.Rang);
    }

    [Theory]
    [InlineData(-3600)]
    [InlineData(3600)]
    public void AChangeOfThePcsClockMovesNoneOfTheTimes(double seconds)
    {
        var lead = ActiveLead();
        lead.Says("blocked:kind=question");
        _window.Wait(4);
        _window.Time.SetWall(TimeSpan.FromSeconds(seconds));
        _window.Wait(5.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Attention], _window.Rang);

        // Nor is an exit well after the user's keys taken for theirs, or one right after them not.
        lead.Says("working");
        lead.Types();
        _window.Time.SetWall(TimeSpan.FromSeconds(-seconds));
        _window.Wait(6);
        lead.Exits(1);
        _window.Wait(10);
        Assert.Equal([Attention, Attention], _window.Rang);
        lead.StartsAgain();
        lead.Types();
        _window.Time.SetWall(TimeSpan.FromSeconds(seconds));
        lead.Exits(1);
        _window.Wait(30);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void KeysInARunSayNothingOfTheNext()
    {
        var lead = ActiveLead();
        lead.Types();
        lead.StartsAgain();
        _window.Wait(1);
        lead.Exits(1);
        _window.Wait(10);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void TheUsersInputIsCountedFromTheLastOfItAndNotBeforeTheFirst()
    {
        var time = new ManualTime();
        time.Advance(TimeSpan.FromMinutes(1));
        var input = new RunInput(time);
        Assert.Equal((null, null), (input.At, input.Since));
        input.Record();
        time.Advance(TimeSpan.FromSeconds(3));
        time.SetWall(TimeSpan.FromHours(-1));
        Assert.Equal(TimeSpan.FromSeconds(3), input.Since);
        Assert.Null(input.EnteredAt);
        input.Record(enter: true);
        Assert.Equal((TimeSpan.Zero, input.At), (input.Since, input.EnteredAt));
        time.Advance(TimeSpan.FromSeconds(1));
        input.Record();
        Assert.True(input.At > input.EnteredAt);
    }

    [Fact]
    public void APromptOfAConversationTheUserLeftRingsNoMore()
    {
        // Its agent said nothing of the prompt being put away, nor of the conversation begun anew.
        var lead = ActiveLead();
        lead.Says("blocked:kind=permission");
        _window.Wait(3);
        lead.Types(enter: true);
        _window.Wait(1);
        lead.NewConversation();
        Assert.False(_window.Watch.Waiting);
        _window.Wait(30);
        Assert.Empty(_window.Rang);
    }

    [Fact]
    public void APromptOfTheNewConversationStillRingsThoughThatIsFoundOutAfterIt()
    {
        var lead = ActiveLead();
        lead.Types(enter: true);
        _window.Wait(1);
        lead.Says("blocked:kind=permission");
        // An arrow in its choices, before the conversation is found to be another: it only gives the prompt more time.
        _window.Wait(1);
        lead.Types();
        _window.Wait(1);
        lead.NewConversation();
        Assert.True(_window.Watch.Waiting);
        _window.Wait(8.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Attention], _window.Rang);
    }

    [Theory]
    [InlineData(SessionProcess.Running, true, false, false, false, PaneBreaks.None)]
    // The page reported an error and goes on.
    [InlineData(SessionProcess.Failed, true, false, false, false, PaneBreaks.None)]
    // The page never loaded, or is gone, or the output is: the program goes on where nobody sees it.
    [InlineData(SessionProcess.Failed, true, false, false, true, PaneBreaks.View)]
    [InlineData(SessionProcess.Running, true, false, false, true, PaneBreaks.View)]
    [InlineData(SessionProcess.Failed, true, false, true, false, PaneBreaks.View)]
    // It did not start, or ended.
    [InlineData(SessionProcess.Failed, false, false, false, false, PaneBreaks.Process)]
    [InlineData(SessionProcess.Exited, false, true, false, false, PaneBreaks.Process)]
    [InlineData(SessionProcess.Exited, false, true, false, true, PaneBreaks.Process | PaneBreaks.View)]
    [InlineData(SessionProcess.Exited, false, false, false, false, PaneBreaks.None)]
    public void APaneThatCannotGoOnOrBeSeenIsBroken(SessionProcess process, bool running, bool exitFailed, bool outputLost, bool viewLost, PaneBreaks broken) =>
        Assert.Equal(broken, AttentionWatch.BreaksOf(process, running, exitFailed, outputLost, viewLost));

    [Fact]
    public void ARunningPaneThatCanBeShownNoMoreRingsOnce()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working");
        child.LosesItsView();
        _window.Wait(30);
        Assert.Equal([Attention], _window.Rang);
    }

    [Theory]
    [InlineData("error", false)]
    [InlineData("error", true)]
    [InlineData("blocked:kind=question", false)]
    public void ALostViewRingsWhateverTheAgentToldBefore(string report, bool stopped)
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working").Says(report);
        if (stopped) child.Team(CommsKind.Quota);
        Assert.Equal([Attention], _window.Rang);
        child.Says("idle");
        _window.Wait(3600);
        child.LosesItsView();
        Assert.Equal([Attention, Attention], _window.Rang);
        // Its process ending there, with nobody having come, is the same broken pane; an error the agent tells of is not.
        _window.Wait(60);
        child.Says("error");
        Assert.Equal([Attention, Attention, Attention], _window.Rang);
        _window.Wait(60);
        child.Exits(1);
        Assert.Equal([Attention, Attention, Attention], _window.Rang);
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("work")]
    [InlineData("conversation")]
    [InlineData("turn")]
    public void AnExitAfterTheViewWasLostRingsNoMoreWhateverTheAgentDidBetween(string between)
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working").Says("error");
        _window.Wait(60);
        child.LosesItsView();
        Assert.Equal([Attention, Attention], _window.Rang);
        _window.Wait(60);
        Between(child, between);
        _window.Wait(60);
        child.Exits(1);
        _window.Wait(60);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("work")]
    [InlineData("conversation")]
    public void AnExitAfterTheUserCameToThePaneWithTheLostViewIsNews(string between)
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working");
        child.LosesItsView();
        _window.Wait(60);
        child.Types(enter: true);
        Between(child, between);
        _window.Wait(60);
        child.Exits(1);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void AViewLostInTheRunBeforeOrFoundAgainHidesNoExit()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working");
        child.LosesItsView();
        _window.Wait(60);
        child.StartsAgain();
        child.Exits(1);
        Assert.Equal([Attention, Attention], _window.Rang);

        var other = _window.Add("other", subAgent: true).Says("working");
        _window.Wait(60);
        other.LosesItsView();
        other.FindsItsView();
        _window.Wait(60);
        other.Exits(1);
        Assert.Equal([Attention, Attention, Attention, Attention], _window.Rang);
    }

    private static void Between(Pane child, string what)
    {
        switch (what)
        {
            case "work": child.Says("idle").Says("working"); break;
            case "conversation": child.NewConversation(); break;
            case "turn": child.Turn = "turn_2"; break;
        }
    }

    [Fact]
    public void AStartThatFailsForWantOfItsPageRingsOnce()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true);
        child.LosesItsView();
        _window.Wait(5);
        child.FailsToStart();
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void ALostViewRingsAfterItsProcessFailedAsWell()
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working");
        child.Exits(1);
        _window.Wait(60);
        child.LosesItsView();
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void ALostViewInThePaneInUseWaitsForTheUserAsAFailureDoes()
    {
        var lead = ActiveLead();
        lead.LosesItsView();
        _window.Wait(9.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Attention], _window.Rang);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APromptThatBeginsATurnOfTheSubAgentsOwnIsOfThatTurnWhenItStopsAtTheLimit(bool teamFirst)
    {
        ActiveLead();
        var child = _window.Add("child", subAgent: true).Says("working");
        var (turns, log) = (new ChildTurns(TurnSignal.StatusAndTranscript), new TeamCommsLog());
        var first = turns.Begin(new TurnExpectation("k3m9ab", 0));
        turns.Reported(ProgramState.Working);
        Reports("idle", ProgramState.Idle);
        Assert.True(turns.TryConfirm(first, turns.EndGeneration, "Done."));
        Observe();
        Assert.Empty(_window.Rang);

        _window.Wait(60);
        Reports("blocked:kind=question", ProgramState.Blocked, "question");
        Assert.True(turns.Current is { Self: true } own && own.Id != first);
        Observe();
        _window.Wait(15);
        Assert.True(turns.QuotaHit(new QuotaStop(QuotaSource.Limits, null, null), turns.Current!.Id, QuotaSuspicion.Blocked));
        Observe();
        // The other way round the prompt is taken for the turn before, and the stop for another: what the order in SessionPane is for.
        Assert.Equal(teamFirst ? [Attention] : [Attention, Attention], _window.Rang);

        void Reports(string said, ProgramState state, string? kind = null)
        {
            if (teamFirst) turns.Reported(state, kind);
            child.Turn = turns.Current!.Id;
            child.Says(said);
            if (!teamFirst) turns.Reported(state, kind);
        }

        void Observe() { child.Turn = turns.Current!.Id; foreach (var entry in log.Observe("lead", "child", "Reviewer", turns)) child.Team(entry); }
    }

    /// <summary>The app's part of that, which only its window shows: the tracker has the report, then the team record, and only then does the window look at the pane.</summary>
    [Fact]
    public void TheTeamRecordHasAReportBeforeTheWindowLooksAtThePane()
    {
        var pane = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "SessionPane.cs")).ReplaceLineEndings("\n");
        var from = pane.IndexOf("view.StatusReported += body =>", StringComparison.Ordinal);
        Assert.True(from >= 0);
        var body = pane[from..pane.IndexOf("\n            };", from, StringComparison.Ordinal)];
        var (tracker, team, window) = (body.IndexOf("Presence.Report(status, ", StringComparison.Ordinal), body.IndexOf("ProgramReported?.Invoke(", StringComparison.Ordinal), body.IndexOf("PresenceChanged?.Invoke(", StringComparison.Ordinal));
        Assert.True(tracker >= 0 && tracker < team && team < window, body);
        Assert.DoesNotContain("Feed(", body);
    }

    [Fact]
    public void WithThePreferenceOffAPromptOutOfViewRingsTheReadyChimeAsBeforeAndOneInViewNothing()
    {
        _window.Wanted = false;
        var lead = ActiveLead();
        _window.Add("child", subAgent: true).Says("working").Says("blocked:kind=permission");
        lead.Says("blocked:kind=permission");
        _window.Wait(20);
        Assert.Empty(_window.Rang);
        _window.Add("hidden", selected: false).Says("blocked:kind=permission");
        Assert.Equal([Ready], _window.Rang);
    }

    /// <summary>Ready at None: what needs the user still calls, at once and after the ten seconds, and a turn that is done rings nothing.</summary>
    [Fact]
    public void WithReadyOffWhatNeedsTheUserStillRings_AndACompletionDoesNot()
    {
        _window.ReadyWanted = false;
        var lead = ActiveLead();
        var hidden = _window.Add("hidden", selected: false).Says("working");
        hidden.Types();
        hidden.Says("done");
        _window.Wait(5);
        Assert.Empty(_window.Rang);
        _window.Add("other", selected: false).Says("blocked:kind=permission");
        Assert.Equal([Attention], _window.Rang);
        lead.Says("blocked:kind=question");
        // Turned off and on while the prompt waits, the ready sound leaves it waiting.
        (_window.ReadyWanted, _window.ReadyWanted) = (true, false);
        _window.Wait(9);
        Assert.Equal([Attention], _window.Rang);
        _window.Wait(1);
        Assert.Equal([Attention, Attention], _window.Rang);
    }

    [Fact]
    public void WithThePreferenceOnAPromptOutOfViewRingsAttentionInPlaceOfTheReadyChime()
    {
        _window.Add("hidden", selected: false).Says("blocked:kind=permission");
        _window.Wait(20);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void ReadyCompletionsRingAsBefore()
    {
        var watched = ActiveLead();
        watched.Types();
        watched.Says("done");
        Assert.Empty(_window.Rang);
        var hidden = _window.Add("hidden", selected: false).Says("working");
        hidden.Types();
        hidden.Says("done");
        Assert.Equal([Ready], _window.Rang);
    }

    [Fact]
    public void AttentionSoundsOverAReadyChimeAndTheReadyChimeNeverOverIt()
    {
        var time = new ManualTime();
        var gate = new AlertGate(time);
        Assert.True(gate.Ready(wanted: true));
        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.True(gate.Attention(wanted: true));
        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.False(gate.Ready(wanted: true));
        Assert.False(gate.Attention(wanted: true));
        time.Advance(ReadyChime.Gap - TimeSpan.FromMilliseconds(100));
        Assert.True(gate.Ready(wanted: true));
        Assert.True(gate.Attention(wanted: true));
    }

    [Fact]
    public void AReadyChimeAndAPromptOfOneMomentRingAsAttentionAlone()
    {
        // One tick of the timer finds both, neither having said anything: another tab's agent has been quiet for long enough as the prompt's ten seconds are over. That tab comes
        // first, and rings nothing, as every pane is asked whether it needs the user before any turn's end rings.
        var hidden = _window.Add("hidden", tool: "codex", selected: false);
        var lead = ActiveLead();
        hidden.Types();
        _window.Wait(1);
        lead.Says("blocked:kind=question");
        for (var drawn = 0; drawn < 7; drawn++) { hidden.Draws(); _window.Wait(1); }
        hidden.Draws();
        _window.Wait(2.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Attention], _window.Rang);
        _window.Wait(10);
        Assert.Equal([Attention], _window.Rang);
    }

    [Fact]
    public void ThatTurnRingsReadyAtThatVeryTickWithNoPromptBesideIt()
    {
        var hidden = _window.Add("hidden", tool: "codex", selected: false);
        ActiveLead();
        hidden.Types();
        _window.Wait(1);
        for (var drawn = 0; drawn < 7; drawn++) { hidden.Draws(); _window.Wait(1); }
        hidden.Draws();
        _window.Wait(2.5);
        Assert.Empty(_window.Rang);
        _window.Wait(0.5);
        Assert.Equal([Ready], _window.Rang);
    }

    [Fact]
    public void AClockSetBackHoldsNoSoundUp()
    {
        var time = new ManualTime();
        var gate = new AlertGate(time);
        Assert.True(gate.Attention(wanted: true));
        time.SetWall(TimeSpan.FromHours(-1));
        Assert.False(gate.Attention(wanted: true));
        time.Advance(ReadyChime.Gap);
        Assert.True(gate.Attention(wanted: true));
    }

    [Fact]
    public void AForgottenPaneWaitsForNothing()
    {
        ActiveLead().Says("blocked:kind=question");
        Assert.True(_window.Watch.Waiting);
        _window.Watch.Forget("lead");
        Assert.False(_window.Watch.Waiting);
    }
}
