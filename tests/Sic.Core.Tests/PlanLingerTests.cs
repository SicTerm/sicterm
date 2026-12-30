using Sic.Core.Hosts;
using Sic.Core.Limits;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Which plans the status bar shows once their panes have closed, for how long, and with which reading (<see cref="PlanLinger"/>).</summary>
public sealed class PlanLingerTests
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu"), Debian = HostTarget.Wsl("Debian");
    private static readonly string CodexMark = new('a', 32), OtherMark = new('b', 32);
    private static readonly string UbuntuClaude = HostPlanSource.PlanId(Ubuntu, "claude"), UbuntuGemini = HostPlanSource.PlanId(Ubuntu, "gemini"),
        UbuntuChatGpt = new HostPlanSource(Ubuntu, "codex", CodexMark).PlanId("chatgpt"), UbuntuGrok = new HostPlanSource(Ubuntu, "grok", CodexMark).PlanId("grok"),
        DebianClaude = HostPlanSource.PlanId(Debian, "claude");

    private readonly ManualTime _time = new();
    private readonly PlanLinger _linger;
    private readonly Dictionary<string, LimitReading> _readings = new(StringComparer.Ordinal);
    private bool _on = true;
    private Func<string, bool>? _allowed;

    public PlanLingerTests() => _linger = new(_time);

    private LimitReading Reading(double used = 40) => new(new LimitWindow(used, _time.GetUtcNow().AddHours(3), UsageLimits.FiveHours),
        new LimitWindow(20, _time.GetUtcNow().AddDays(4), UsageLimits.SevenDays), _time.GetUtcNow());

    private static (string Plan, IReadOnlyList<string> Agents) Runs(string plan, params string[] agents) => (plan, agents);

    /// <summary>What the bar shows with these plans in use, each as its plan and marks.</summary>
    private string[] Shown(params (string Plan, IReadOnlyList<string> Agents)[] running) =>
        [.. _linger.Shown(_on, running, id => _readings.GetValueOrDefault(id), _allowed).Select(plan => plan.Plan + "=" + string.Join("+", plan.Agents))];

    private LimitReading? ReadingOf(string plan) => _linger.Reading(plan, id => _readings.GetValueOrDefault(id));

    public static TheoryData<string, string> EveryPlan => new()
    {
        { "claude", "claude" }, { "chatgpt", "codex" }, { "chatgpt", "opencode" }, { "gemini", "agy" }, { "grok", "grok" },
        { UbuntuClaude, "claude" }, { UbuntuGemini, "agy" }, { UbuntuChatGpt, "codex" }, { UbuntuGrok, "grok" }
    };

    [Theory, MemberData(nameof(EveryPlan))]
    public void APlanStaysForAnHourAfterItsLastPaneClosed(string plan, string agent)
    {
        _readings[plan] = Reading();
        string[] bar = [plan + "=" + agent];
        Assert.Equal(bar, Shown(Runs(plan, agent)));
        Assert.False(_linger.Lingers);
        // However long it ran, the hour is counted from the close.
        _time.Advance(TimeSpan.FromMinutes(90));
        Assert.Equal(bar, Shown(Runs(plan, agent)));
        Assert.Equal(bar, Shown());
        Assert.True(_linger.Lingers);
        _time.Advance(new TimeSpan(0, 59, 59));
        Assert.Equal(bar, Shown());
        Assert.True(_linger.Lingers);
        _time.Advance(TimeSpan.FromSeconds(1));
        // Until the bar was drawn without it, it has to be drawn again.
        Assert.True(_linger.Lingers);
        Assert.Empty(Shown());
        Assert.False(_linger.Lingers);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(Shown());
    }

    [Fact]
    public void APaneOpenedWithinTheHourStartsItOverWhenItCloses()
    {
        _readings["claude"] = Reading();
        Shown(Runs("claude", "claude"));
        Shown();
        _time.Advance(TimeSpan.FromMinutes(50));
        Assert.Equal(["claude=claude"], Shown(Runs("claude", "claude")));
        Assert.False(_linger.Lingers);
        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(["claude=claude"], Shown(Runs("claude", "claude")));
        Shown();
        _time.Advance(new TimeSpan(0, 59, 59));
        Assert.Equal(["claude=claude"], Shown());
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(Shown());
    }

    [Fact]
    public void DrawingTheBarAgainDoesNotStartTheHourOver()
    {
        _readings["claude"] = Reading();
        Shown(Runs("claude", "claude"));
        Shown();
        for (var tick = 0; tick < 179; tick++) { _time.Advance(TimeSpan.FromSeconds(20)); Assert.Single(Shown()); }
        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Empty(Shown());
    }

    [Fact]
    public void EachPlanHasAnHourOfItsOwnAndKeepsItsPlace()
    {
        foreach (var plan in new[] { "claude", "chatgpt", "gemini", "grok", UbuntuClaude, UbuntuGemini, UbuntuChatGpt, UbuntuGrok, DebianClaude }) _readings[plan] = Reading();
        (string, IReadOnlyList<string>)[] all = [Runs("claude", "claude"), Runs("chatgpt", "codex", "opencode"), Runs("gemini", "agy"), Runs("grok", "grok"), Runs(DebianClaude, "claude"),
            Runs(UbuntuClaude, "claude"), Runs(UbuntuGemini, "agy"), Runs(UbuntuChatGpt, "codex"), Runs(UbuntuGrok, "grok")];
        var bar = Shown(all);
        Assert.Equal(all.Select(plan => plan.Item1 + "=" + string.Join("+", plan.Item2)), bar);
        // Claude and Ubuntu's Codex close, then the rest: nothing moves.
        Assert.Equal(bar, Shown([.. all.Where(plan => plan.Item1 != "claude" && plan.Item1 != UbuntuChatGpt)]));
        _time.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(bar, Shown());
        _time.Advance(TimeSpan.FromMinutes(40));
        Assert.Equal(bar.Where(plan => plan != "claude=claude" && plan != UbuntuChatGpt + "=codex"), Shown());
        _time.Advance(TimeSpan.FromMinutes(20));
        Assert.Empty(Shown());
    }

    [Fact]
    public void TheMarksAreThoseOfTheAgentsThatDrewOnItLast()
    {
        _readings["chatgpt"] = Reading();
        Assert.Equal(["chatgpt=codex+opencode"], Shown(Runs("chatgpt", "codex", "opencode")));
        Assert.Equal(["chatgpt=codex+opencode"], Shown());
        Assert.Equal(["chatgpt=opencode"], Shown(Runs("chatgpt", "opencode")));
        Assert.Equal(["chatgpt=opencode"], Shown());
    }

    [Fact]
    public void APlanWithoutAReadingShowsWhileItRunsAndNotAfter()
    {
        Assert.Equal(["claude=claude"], Shown(Runs("claude", "claude")));
        Assert.Empty(Shown());
        // One with no window in it is as good as none.
        _readings["claude"] = new(null, null, _time.GetUtcNow());
        Assert.Empty(Shown());
        // The status line's last word may come just after its pane closed.
        _readings["claude"] = Reading();
        Assert.Equal(["claude=claude"], Shown());
    }

    [Fact]
    public void AReadingOfAPlanNoPaneDrewOnShowsNothing()
    {
        _readings["claude"] = Reading();
        Assert.Empty(Shown());
        Assert.False(_linger.Lingers);
    }

    [Fact]
    public void AReadingTheBarSetAsideForItsAccountDoesNotLinger()
    {
        _readings["chatgpt"] = Reading();
        Shown(Runs("chatgpt", "codex"));
        Assert.Single(Shown());
        _readings.Remove("chatgpt");
        Assert.Empty(Shown());
        Assert.Null(ReadingOf("chatgpt"));
    }

    [Fact]
    public void TurnedOffNothingShowsAndNothingThatLingeredComesBack()
    {
        _readings["claude"] = Reading();
        _readings["gemini"] = Reading();
        Shown(Runs("claude", "claude"), Runs("gemini", "agy"));
        Assert.Equal(["claude=claude", "gemini=agy"], Shown(Runs("gemini", "agy")));
        _on = false;
        Assert.Empty(Shown(Runs("gemini", "agy")));
        Assert.False(_linger.Lingers);
        _on = true;
        Assert.Equal(["gemini=agy"], Shown(Runs("gemini", "agy")));
    }

    [Fact]
    public void TheRunningPlansAreTheCallersAndNoneIsAddedToThem()
    {
        _readings["claude"] = Reading();
        _readings["chatgpt"] = Reading();
        Shown(Runs("claude", "claude"), Runs("chatgpt", "codex"));
        // What is polled is this list: a plan that lingers is on the bar and not in it.
        List<(string Plan, IReadOnlyList<string> Agents)> running = [Runs("claude", "claude")];
        var asked = new List<string>();
        var shown = _linger.Shown(true, running, id => { asked.Add(id); return _readings.GetValueOrDefault(id); });
        Assert.Equal(["claude", "chatgpt"], shown.Select(plan => plan.Plan));
        Assert.Equal(["claude"], running.Select(plan => plan.Plan));
        // Only a reading already held is looked at.
        Assert.Equal(["chatgpt"], asked);
    }

    [Theory]
    [InlineData(-30)]
    [InlineData(30)]
    public void SettingTheClockNeitherShortensNorLengthensTheHour(int days)
    {
        _readings["claude"] = Reading();
        Shown(Runs("claude", "claude"));
        Shown();
        _time.Advance(TimeSpan.FromMinutes(30));
        _time.SetWall(TimeSpan.FromDays(days));
        Assert.Single(Shown());
        _time.Advance(new TimeSpan(0, 29, 59));
        Assert.Single(Shown());
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(Shown());
    }

    [Fact]
    public void AWindowThatResetsWithinTheHourLeavesThePlanThere()
    {
        _readings["claude"] = Reading() with { Short = new(90, _time.GetUtcNow().AddMinutes(10), UsageLimits.FiveHours) };
        Shown(Runs("claude", "claude"));
        Shown();
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(["claude=claude"], Shown());
        Assert.Equal(LimitState.Unknown, UsageLimits.State(ReadingOf("claude")!.Short, _time.GetUtcNow()));
    }

    [Fact]
    public void GroksGoesWhenItsPeriodResetsHereAndOnAHost()
    {
        foreach (var plan in new[] { "grok", UbuntuGrok }) _readings[plan] = new(null, new(50, _time.GetUtcNow().AddMinutes(10), TimeSpan.Zero), _time.GetUtcNow());
        Shown(Runs("grok", "grok"), Runs(UbuntuGrok, "grok"));
        _time.Advance(new TimeSpan(0, 9, 59));
        Assert.Equal(2, Shown().Length);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(Shown());
    }

    [Fact]
    public void APlanWhoseAgentOrHostIsOffDoesNotLingerButARunningOneIsTheCallers()
    {
        _readings["grok"] = Reading();
        _readings["claude"] = Reading();
        _allowed = id => id != "grok";
        Assert.Equal(["claude=claude", "grok=grok"], Shown(Runs("claude", "claude"), Runs("grok", "grok")));
        Assert.Equal(["claude=claude"], Shown());
    }

    // ---- a distribution's Codex, whose reading leaves the bar's own as its last pane closes ----

    /// <summary>Closes Ubuntu's Codex as the window does: its reading is dropped from the bar's own and kept to show.</summary>
    private LimitReading CloseUbuntuCodex()
    {
        var reading = _readings[UbuntuChatGpt] = Reading(55);
        Shown(Runs(UbuntuChatGpt, "codex"));
        _readings.Remove(UbuntuChatGpt);
        _linger.Keep(UbuntuChatGpt, reading);
        return reading;
    }

    [Fact]
    public void AHostsCodexLingersWithTheReadingKeptForIt()
    {
        var reading = CloseUbuntuCodex();
        Assert.Equal([UbuntuChatGpt + "=codex"], Shown());
        Assert.Equal(reading, ReadingOf(UbuntuChatGpt));
        Assert.DoesNotContain(UbuntuChatGpt, _readings.Keys);
        _time.Advance(PlanLinger.Kept);
        Assert.Empty(Shown());
        Assert.Null(ReadingOf(UbuntuChatGpt));
    }

    [Fact]
    public void AHostsCodexOpenedAgainShowsItsLastReadingUntilTheHostAnswers()
    {
        CloseUbuntuCodex();
        Shown();
        _time.Advance(TimeSpan.FromMinutes(5));
        // A pane runs, but there is no reading confirmed yet, so its plan is not in use as the bar has it; an ask that did not get there changes nothing.
        _linger.Lost(UbuntuChatGpt, null, new(false), wanted: true);
        Assert.Equal([UbuntuChatGpt + "=codex"], Shown());
        var fresh = _readings[UbuntuChatGpt] = Reading(60);
        Assert.Equal([UbuntuChatGpt + "=codex"], Shown(Runs(UbuntuChatGpt, "codex")));
        Assert.False(_linger.Lingers);
        Assert.Equal(fresh, ReadingOf(UbuntuChatGpt));
        // The earlier one is gone for good.
        _readings.Remove(UbuntuChatGpt);
        Assert.Null(ReadingOf(UbuntuChatGpt));
    }

    [Fact]
    public void AHostsAnswerThatNoReadingCountsEndsTheLinger()
    {
        CloseUbuntuCodex();
        Shown();
        _linger.Lost(UbuntuChatGpt, null, new(true), wanted: true);
        Assert.Empty(Shown());
        Assert.False(_linger.Lingers);
    }

    [Fact]
    public void ARunningCodexWhoseLoginWasNotConfirmedDoesNotLinger()
    {
        var reading = _readings[UbuntuChatGpt] = Reading();
        Shown(Runs(UbuntuChatGpt, "codex"));
        _readings.Remove(UbuntuChatGpt);
        _linger.Lost(UbuntuChatGpt, reading, new(false), wanted: true);
        Assert.Empty(Shown());
    }

    /// <summary>A late answer, and the account the reading shown was kept under: none came, one of the same account, and one after no account was known.</summary>
    [Theory]
    [InlineData(false, "one", null)]
    [InlineData(true, "one", "one")]
    [InlineData(true, null, null)]
    [InlineData(true, null, "one")]
    public void AnAnswerThatComesAfterThePaneClosedLeavesTheLastReadingToLinger(bool answered, string? owner, string? account)
    {
        var reading = _readings[UbuntuChatGpt] = Reading() with { Account = owner };
        var answer = answered ? new HostPlan(true, Reading(70) with { Account = account }) : new HostPlan(false, Problem: "It did not answer.");
        Shown(Runs(UbuntuChatGpt, "codex"));
        _readings.Remove(UbuntuChatGpt);
        _linger.Lost(UbuntuChatGpt, reading, answer, wanted: false);
        Assert.Equal([UbuntuChatGpt + "=codex"], Shown());
        // And a later one, when the bar's own reading has gone already.
        _linger.Lost(UbuntuChatGpt, null, answer, wanted: false);
        Assert.Equal([UbuntuChatGpt + "=codex"], Shown());
        Assert.Equal(reading, ReadingOf(UbuntuChatGpt));
    }

    /// <summary>The account was switched there: no reading counts yet, or the new account's does. The answer may come before the bar's own reading has gone, or after.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ALateAnswerThatTheReadingIsNoLongerTheLoginsEndsTheLinger(bool hasNew, bool dropped)
    {
        var reading = _readings[UbuntuChatGpt] = Reading() with { Account = "one" };
        Shown(Runs(UbuntuChatGpt, "codex"));
        _readings.Remove(UbuntuChatGpt);
        if (dropped)
        {
            _linger.Keep(UbuntuChatGpt, reading);
            Assert.Equal([UbuntuChatGpt + "=codex"], Shown());
        }
        _linger.Lost(UbuntuChatGpt, dropped ? null : reading, new(true, hasNew ? Reading(5) with { Account = "two" } : null), wanted: false);
        Assert.Empty(Shown());
        Assert.False(_linger.Lingers);
        Assert.Null(ReadingOf(UbuntuChatGpt));
    }

    [Fact]
    public void AnotherLoginOfThePlanThereTakesThePlaceOfOneThatLingers()
    {
        var other = new HostPlanSource(Ubuntu, "codex", OtherMark).PlanId("chatgpt");
        _readings[UbuntuChatGpt] = Reading(10);
        _readings[other] = Reading(20);
        _readings["chatgpt"] = Reading(30);
        Shown(Runs("chatgpt", "codex"), Runs(UbuntuChatGpt, "codex"));
        // This PC's own is another place, and stays.
        Assert.Equal(["chatgpt=codex", other + "=codex"], Shown(Runs(other, "codex")));
        _time.Advance(TimeSpan.FromMinutes(1));
        // Of two that linger, the one closed last.
        Assert.Equal(["chatgpt=codex", other + "=codex"], Shown());
    }
}
