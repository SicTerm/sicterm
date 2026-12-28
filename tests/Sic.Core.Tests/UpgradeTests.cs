using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What an upgrade shows once, and what it updates before the saved sessions start.</summary>
public sealed class UpgradeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-upgrade-tests-" + Guid.NewGuid().ToString("N"));
    public UpgradeTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- What's new ----

    /// <summary>One launch: the settings as they are on disk, and saved again.</summary>
    private bool Launch(string version, bool shows = true)
    {
        var store = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        var existing = File.Exists(store.FilePath);
        var preferences = store.Load(() => new AppPreferences());
        var due = WhatsNew.DueAtLaunch(preferences, existing, version);
        if (due && shows) WhatsNew.Shown(preferences, version);
        store.Save(preferences);
        return due;
    }

    [Fact]
    public void AFreshInstall_NeverShowsWhatsNew_AndItsFirstUpgradeDoesOnce()
    {
        Assert.False(Launch("0.9.83"));
        Assert.False(Launch("0.9.83"));
        Assert.True(Launch("0.9.84"));
        Assert.False(Launch("0.9.84"));
    }

    [Fact]
    public void AnUpgradeFromBeforeTheVersionWasKept_ShowsItOnce()
    {
        File.WriteAllText(Path.Combine(_root, "settings.json"), "{ \"Version\": 1, \"WelcomeSeen\": 1 }");
        // A launch that had no room for it leaves it for the next.
        Assert.True(Launch("0.9.83", shows: false));
        Assert.True(Launch("0.9.83"));
        Assert.False(Launch("0.9.83"));
    }

    /// <summary>Going back shows nothing and forgets nothing, so coming forward again shows only what was not seen.</summary>
    [Fact]
    public void ADowngrade_ShowsNothing_AndTheUpgradeAfterItOnlyWhatIsNew()
    {
        Assert.False(Launch("0.9.83"));
        Assert.True(Launch("0.9.84"));
        Assert.False(Launch("0.9.83"));
        Assert.False(Launch("0.9.9"));
        Assert.False(Launch("0.9.84"));
        Assert.True(Launch("0.9.85"));
        Assert.False(Launch("0.9.85"));
        var preferences = new AppPreferences { LastSeenVersion = "0.9.85" };
        WhatsNew.Shown(preferences, "0.9.84");
        Assert.Equal("0.9.85", preferences.LastSeenVersion);
    }

    [Theory]
    [InlineData(null, "0.9.83", true)]
    [InlineData("", "0.9.83", true)]
    [InlineData("not a version", "0.9.83", true)]
    [InlineData("0.9.83", "0.9.83", false)]
    [InlineData("0.9.9", "0.9.10", true)]
    [InlineData("0.9.10", "0.9.9", false)]
    [InlineData("0.9.84-beta.1", "0.9.84", true)]
    [InlineData("0.9.84", "0.9.84-beta.1", false)]
    [InlineData("0.9.84", "0.9.84+build.5", false)]
    public void OnlyAnUpgrade_IsDue(string? seen, string current, bool due)
    {
        var preferences = new AppPreferences { LastSeenVersion = seen };
        Assert.Equal(due, WhatsNew.DueAtLaunch(preferences, existing: true, current));
        Assert.Equal(seen, preferences.LastSeenVersion);
        WhatsNew.Shown(preferences, current);
        Assert.Equal(due ? current : seen, preferences.LastSeenVersion);
        Assert.False(WhatsNew.DueAtLaunch(preferences, existing: true, current));
    }

    [Fact]
    public void Versions_AreInTheOrderOfTheirReleases()
    {
        string[] order = ["0.9.82", "0.9.83-1", "0.9.83-2", "0.9.83-10", "0.9.83-alpha", "0.9.83-alpha.1", "0.9.83-beta", "0.9.83", "0.9.100", "0.10.0", "1.0.0"];
        for (var one = 0; one < order.Length; one++)
            for (var other = 0; other < order.Length; other++)
                Assert.Equal(one.CompareTo(other), Math.Sign(ReleaseVersion.Compare(order[one], order[other])!.Value));
        Assert.Equal(0, ReleaseVersion.Compare("1.2.3+a", "1.2.3"));
        foreach (var none in new[] { null, "", "1", "1.2", "1.2.3.4", "1.2.x", "v1.2.3", "1.2.3-", "1.2.3-a..b", "-1.2.3" }) Assert.Null(ReleaseVersion.Compare(none, "1.2.3"));
    }

    [Fact]
    public void TheReleasePage_IsTheVersionsOwn()
    {
        Assert.Equal("What's new in SicTerm 0.9.83", WhatsNew.Title("0.9.83"));
        Assert.Equal("https://github.com/o/r/releases/tag/v0.9.83", WhatsNew.ReleasePage("https://github.com/o/r", "0.9.83"));
        foreach (var none in new[] { null, "", "1/../../x", "1 2" }) Assert.Equal("https://github.com/o/r/releases", WhatsNew.ReleasePage("https://github.com/o/r", none));
    }

    // ---- The gate ----

    private static UpgradeFacts Facts(AgyPluginState plugin) => new(Verification: false, Isolated: false, AllowAgentTeams: true, AgyPluginActionable: true, plugin, AgyPluginEnablement.On);
    private static UpgradeGate Gate() => new(UpgradeGate.Detect(Facts(AgyPluginState.Outdated)));

    [Theory]
    [InlineData(AgyPluginState.Absent)]
    [InlineData(AgyPluginState.Disabled)]
    [InlineData(AgyPluginState.Elsewhere)]
    [InlineData(AgyPluginState.Installed)]
    public async Task APluginThatIsNotAnOlderOneOfOurs_IsNeverTouched(AgyPluginState state)
    {
        var gate = new UpgradeGate(UpgradeGate.Detect(Facts(state)));
        Assert.Empty(gate.Actions);
        Assert.True(await gate.RunAsync(_ => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
        Assert.True(gate.MayResume);
        Assert.Null(await gate.ClickAsync(UpgradeAction.AgyPlugin, _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void AnOutdatedPlugin_IsUpdatedOnlyOnTheInstalledCopyWithSicTeamsAndAntigravityOn()
    {
        var facts = Facts(AgyPluginState.Outdated);
        Assert.Equal(new UpgradeAction(UpgradeAction.AgyPlugin, "Antigravity plugin"), Assert.Single(UpgradeGate.Detect(facts)));
        Assert.Empty(UpgradeGate.Detect(facts with { Isolated = true }));
        Assert.Empty(UpgradeGate.Detect(facts with { Verification = true }));
        Assert.Empty(UpgradeGate.Detect(facts with { AllowAgentTeams = false }));
        Assert.Empty(UpgradeGate.Detect(facts with { AgyPluginActionable = false }));
    }

    /// <summary>Where Antigravity's settings may turn the plugin off and cannot be read, nothing is installed over it but by a click.</summary>
    [Fact]
    public async Task APluginThatMayBeTurnedOff_WaitsForAClick()
    {
        var facts = Facts(AgyPluginState.Outdated) with { AgyPluginEnablement = AgyPluginEnablement.Unknown };
        var gate = new UpgradeGate(UpgradeGate.Detect(facts));
        Assert.True(gate.Paused);
        Assert.False(await gate.RunAsync(_ => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
        var left = Assert.Single(gate.Left);
        Assert.True(left.Unsure);
        Assert.Contains("settings could not be read", UpgradeGate.LeftMessage(left, resumeHeld: true));
        Assert.Equal(UpgradeOutcome.Updated, await gate.ClickAsync(left.Id, _ => Task.FromResult(UpgradeOutcome.Updated)));
        Assert.Empty(gate.Left);
        Assert.False(gate.MayResume);
        Assert.Empty(gate.UpdatedByThemselves);
        // Turned off after all, it is as the user left it; and one that is not out of date is not asked about.
        Assert.Empty(UpgradeGate.Detect(facts with { AgyPluginEnablement = AgyPluginEnablement.Off }));
        Assert.Empty(UpgradeGate.Detect(facts with { AgyPlugin = AgyPluginState.Installed }));
        Assert.Empty(UpgradeGate.Detect(facts with { Isolated = true }));
    }

    // ---- Starts and changes of the plugin ----

    [Fact]
    public async Task AStart_WaitsForAChangeOfThePlugin_AndKeepsTheNextOneOut()
    {
        var turns = new AgyPluginTurns();
        var change = turns.TryChange()!;
        Assert.True(turns.Changing);
        Assert.Null(turns.TryChange());
        var (first, second) = (turns.StartAsync(), turns.StartAsync());
        Assert.False(first.IsCompleted || second.IsCompleted || turns.Starting);
        change.Dispose();
        var one = await first.WaitAsync(TimeSpan.FromSeconds(30));
        var two = await second.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(turns.Starting);
        Assert.Null(turns.TryChange());
        one.Dispose();
        // Ended twice, it is ended once.
        one.Dispose();
        Assert.Null(turns.TryChange());
        two.Dispose();
        Assert.False(turns.Starting);
        using var next = turns.TryChange();
        Assert.NotNull(next);
    }

    [Fact]
    public async Task AStartGivenUp_HoldsNoTurn()
    {
        var turns = new AgyPluginTurns();
        var change = turns.TryChange()!;
        using var stop = new CancellationTokenSource();
        var start = turns.StartAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        change.Dispose();
        await turns.SettledAsync();
        Assert.False(turns.Changing || turns.Starting);
        // With no change under way, a start has its turn at once.
        var at = turns.StartAsync();
        Assert.True(at.IsCompletedSuccessfully);
        (await at).Dispose();
        using var next = turns.TryChange();
        Assert.NotNull(next);
    }

    [Fact]
    public async Task UpdatedByItself_TheSessionsMayResume_OnlyOnceItIsDone()
    {
        var gate = Gate();
        Assert.False(gate.MayResume);
        var done = new TaskCompletionSource<UpgradeOutcome>();
        var run = gate.RunAsync(_ => true, _ => done.Task);
        Assert.Equal(UpgradeActionState.Running, Assert.Single(gate.Actions).State);
        Assert.False(gate.MayResume);
        // A click while it runs starts no second one.
        Assert.Null(await gate.ClickAsync(UpgradeAction.AgyPlugin, _ => throw new InvalidOperationException()));
        done.SetResult(UpgradeOutcome.Updated);
        Assert.True(await run);
        Assert.True(gate.MayResume);
        Assert.False(gate.Paused);
        Assert.Empty(gate.Left);
        Assert.Equal(["Antigravity plugin updated automatically."], gate.UpdatedByThemselves);
        // It runs once a launch.
        Assert.True(await gate.RunAsync(_ => true, _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(UpgradeOutcome.InUse)]
    [InlineData(UpgradeOutcome.Failed)]
    public async Task LeftUndone_TheSessionsWait_AndAClickThatFinishesItStartsNone(UpgradeOutcome outcome)
    {
        var gate = Gate();
        Assert.False(await gate.RunAsync(_ => true, _ => Task.FromResult(outcome)));
        Assert.True(gate.Paused);
        var left = Assert.Single(gate.Left);
        Assert.Equal(outcome == UpgradeOutcome.InUse, left.InUse);
        Assert.Equal("Update Antigravity plugin", left.ButtonText);
        Assert.Empty(gate.UpdatedByThemselves);
        // A click that meets the same leaves it for another.
        Assert.Equal(UpgradeOutcome.InUse, await gate.ClickAsync(left.Id, _ => Task.FromResult(UpgradeOutcome.InUse)));
        Assert.True(Assert.Single(gate.Left).InUse);
        Assert.Equal(UpgradeOutcome.Updated, await gate.ClickAsync(left.Id, _ => Task.FromResult(UpgradeOutcome.Updated)));
        Assert.Empty(gate.Left);
        Assert.True(gate.Paused);
        Assert.False(gate.MayResume);
        Assert.Empty(gate.UpdatedByThemselves);
    }

    [Fact]
    public async Task WithASessionAlreadyStarted_ItIsNotRunByItself()
    {
        var gate = Gate();
        Assert.False(await gate.RunAsync(_ => false, _ => throw new InvalidOperationException()));
        Assert.True(Assert.Single(gate.Left).InUse);
        gate.UpdatedElsewhere(UpgradeAction.AgyPlugin);
        Assert.Empty(gate.Left);
        Assert.False(gate.MayResume);
    }

    [Fact]
    public async Task ARunThatThrows_IsLeftForAClick()
    {
        var gate = Gate();
        Assert.False(await gate.RunAsync(_ => true, _ => throw new TimeoutException()));
        Assert.Single(gate.Left);
        Assert.False(gate.MayResume);
    }

    /// <summary>One that fails holds the sessions and not the others after it.</summary>
    [Fact]
    public async Task EveryActionRuns_WhateverBecameOfTheOneBefore()
    {
        var gate = new UpgradeGate([new("a", "First"), new("b", "Second")]);
        var ran = new List<string>();
        Assert.False(await gate.RunAsync(_ => true, action => { ran.Add(action.Id); return Task.FromResult(action.Id == "a" ? UpgradeOutcome.Failed : UpgradeOutcome.Updated); }));
        Assert.Equal(["a", "b"], ran);
        Assert.Equal(["Second updated automatically."], gate.UpdatedByThemselves);
        Assert.Equal("a", Assert.Single(gate.Left).Id);
    }

    [Fact]
    public void WhatIsSaid_SaysThatResumeIsPausedOnlyWhereItWouldHaveRun()
    {
        var action = new UpgradeAction(UpgradeAction.AgyPlugin, "Antigravity plugin") { State = UpgradeActionState.NeedsClick, InUse = true };
        Assert.Equal("Antigravity plugin needs an update", UpgradeGate.LeftTitle(action));
        Assert.Contains("every open Antigravity session is closed", UpgradeGate.LeftMessage(action, resumeHeld: true));
        Assert.Contains("Resume all on launch is paused", UpgradeGate.LeftMessage(action, resumeHeld: true));
        Assert.DoesNotContain("paused", UpgradeGate.LeftMessage(action, resumeHeld: false));
        Assert.Contains("closed first", UpgradeGate.LeftMessage(action with { InUse = false }, resumeHeld: false));
        Assert.Equal("Antigravity plugin updated", UpgradeGate.ClickedTitle(action));
        Assert.Contains("Automatic resume was paused", UpgradeGate.ClickedMessage(resumeHeld: true));
        Assert.DoesNotContain("paused", UpgradeGate.ClickedMessage(resumeHeld: false));
    }
}
