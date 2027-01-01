using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SmokeSectionsTests
{
    [Fact]
    public void OneSectionIsChosenByItsName()
    {
        Assert.Equal(["teams"], SmokeSections.Parse("teams"));
    }

    [Fact]
    public void SeveralAreKeptInTheFullSuitesOrderEachOnceWhateverTheirCaseAndSpaces()
    {
        Assert.Equal(["exit", "notices", "teams"], SmokeSections.Parse(" Teams ,exit,NOTICES, teams ,"));
    }

    [Theory]
    [InlineData("tems", "'tems'")]
    [InlineData("teams,bogus,exit", "'bogus'")]
    [InlineData("one,two", "'one', 'two'")]
    public void AnUnknownNameIsRefusedWithEveryValidName(string text, string named)
    {
        var refused = Assert.Throws<ArgumentException>(() => SmokeSections.Parse(text));
        Assert.Contains(named, refused.Message, StringComparison.Ordinal);
        Assert.Contains("Valid sections: " + string.Join(", ", SmokeSections.All) + ".", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ,")]
    public void NoNameAtAllIsRefused(string? text)
    {
        var refused = Assert.Throws<ArgumentException>(() => SmokeSections.Parse(text));
        Assert.Contains("at least one section", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Valid sections: ", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EverySectionIsAKebabCaseNameOnce()
    {
        Assert.Equal(SmokeSections.All.Count, SmokeSections.All.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(SmokeSections.All, name => Assert.Matches("^[a-z]+(-[a-z]+)*$", name));
        // Every name the list gives back is taken as it is.
        Assert.Equal(SmokeSections.All, SmokeSections.Parse(SmokeSections.Valid));
    }

    [Theory]
    [InlineData("rejoin,exit,agy-standby", "exit,agy-standby,rejoin")]
    [InlineData("rejoin,teams", "teams")]
    [InlineData("notices,agy-standby,rejoin,teams", "notices,teams")]
    public void OnlyWhatIsChosenIsStartedAndAPartOfAnotherChosenIsNotStartedTwice(string text, string started)
    {
        Assert.Equal(started.Split(','), SmokeSections.ToStart(SmokeSections.Parse(text)));
    }

    [Fact]
    public void EveryPartIsOfASectionThatIsStartedByItself()
    {
        Assert.All(SmokeSections.All.Select(SmokeSections.PartOf).OfType<string>(), whole =>
        {
            Assert.Contains(whole, SmokeSections.All);
            Assert.Null(SmokeSections.PartOf(whole));
        });
    }

    [Fact]
    public void TheSmokeRunsEverySectionByItselfAndInTheFullSuite()
    {
        static string Source(string name) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", name));
        var alone = System.Text.RegularExpressions.Regex.Matches(Source("MainWindow.Smoke.Sections.cs"), "case \"([a-z-]+)\": return").Select(match => match.Groups[1].Value);
        Assert.Equal(SmokeSections.All, alone);
        var suite = string.Concat(new[] { "MainWindow.Smoke.cs", "MainWindow.Smoke.Teams.cs" }.Select(Source));
        Assert.All(SmokeSections.All, name => Assert.Contains("_smokeTimings.SectionAsync(\"" + name + "\", ", suite, StringComparison.Ordinal));
    }

    [Fact]
    public void TheScriptsReadTheNamesFromTheListItself()
    {
        // They refuse a wrong name before anything is built or started, by the names they find between All's brackets.
        var source = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.Core", "Shell", "SmokeSections.cs"));
        var list = System.Text.RegularExpressions.Regex.Match(source, @"(?s)\bAll =\s*\[(.*?)\]").Groups[1].Value;
        Assert.Equal(SmokeSections.All, System.Text.RegularExpressions.Regex.Matches(list, "\"([a-z-]+)\"").Select(match => match.Groups[1].Value));
        Assert.Contains(@"(?s)\bAll =\s*\[(.*?)\]", File.ReadAllText(RigExclusionTests.Repo("scripts", "SmokeSections.ps1")), StringComparison.Ordinal);
    }
}

public sealed class SmokeTimingsTests
{
    [Fact]
    public async Task TopLevelSectionsAndTheStepsBetweenThemAddUpToTheRun()
    {
        long now = 1000;
        var timings = new SmokeTimings(() => now);
        now += 50;
        timings.Mark("startup");
        now += 20;
        await timings.SectionAsync("exit", () => { now += 300; return Task.CompletedTask; });
        await timings.SectionAsync("teams", () => { now += 700; return Task.CompletedTask; });
        now += 30;
        timings.Mark("report");
        Assert.Equal(
        [
            new SmokePhase("startup", SmokeTimings.Steps, 50, true), new SmokePhase("before exit", SmokeTimings.Steps, 20, true), new SmokePhase("exit", SmokeTimings.Section, 300, true),
            new SmokePhase("teams", SmokeTimings.Section, 700, true), new SmokePhase("report", SmokeTimings.Steps, 30, true)
        ], timings.Phases);
        Assert.Equal(1100, timings.TotalMilliseconds);
        Assert.Equal(timings.TotalMilliseconds, timings.Phases.Where(phase => phase.Kind != SmokeTimings.Part).Sum(phase => phase.Milliseconds));
    }

    [Fact]
    public async Task ASectionInsideAnotherIsAPartOfItAndLeavesTheTimelineAlone()
    {
        long now = 0;
        var timings = new SmokeTimings(() => now);
        var result = await timings.SectionAsync("teams", async () =>
        {
            now += 100;
            timings.Mark("ignored inside a section");
            await timings.SectionAsync("rejoin", () => { now += 40; return Task.CompletedTask; });
            now += 10;
            return 7;
        });
        Assert.Equal(7, result);
        Assert.Equal([new SmokePhase("teams/rejoin", SmokeTimings.Part, 40, true), new SmokePhase("teams", SmokeTimings.Section, 150, true)], timings.Phases);
    }

    [Fact]
    public async Task ASectionThatThrowsIsKeptAsFailedAndTheExceptionGoesOn()
    {
        long now = 0;
        var timings = new SmokeTimings(() => now);
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => timings.SectionAsync("notices", () => { now += 25; throw new InvalidOperationException("broken"); }));
        Assert.Equal("broken", thrown.Message);
        Assert.Equal([new SmokePhase("notices", SmokeTimings.Section, 25, false)], timings.Phases);
        // The next section still starts a timeline of its own.
        await timings.SectionAsync("exit", () => { now += 5; return Task.CompletedTask; });
        Assert.Equal(new SmokePhase("exit", SmokeTimings.Section, 5, true), timings.Phases[^1]);
    }

    [Fact]
    public async Task ACheckThatReturnsWhatItFoundIsKeptAsFailedWhenThatDidNotHold()
    {
        var timings = new SmokeTimings(() => 0);
        Assert.Equal("the line is empty", await timings.SectionAsync("calm", () => Task.FromResult<string?>("the line is empty"), wrong => wrong is null));
        Assert.Null(await timings.SectionAsync("calm", () => Task.FromResult<string?>(null), wrong => wrong is null));
        Assert.Equal([false, true], timings.Phases.Select(phase => phase.Passed));
        // One bad check of a section's several is enough.
        Assert.False(timings.Outcomes(["calm"])["calm"]);
    }

    [Fact]
    public async Task APartHasTheOutcomeOfItsOwnChecksNotOfTheSectionAroundIt()
    {
        var timings = new SmokeTimings(() => 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => timings.SectionAsync("teams", async () =>
        {
            await timings.SectionAsync("rejoin", () => Task.CompletedTask);
            Assert.Equal([new("rejoin", true)], timings.Outcomes(["teams", "agy-standby", "rejoin"]));
            await timings.SectionAsync("agy-standby", () => Task.FromResult(false), held => held);
            throw new InvalidOperationException("after both");
        }));
        Assert.Equal([new("teams", false), new("agy-standby", false), new("rejoin", true)], timings.Outcomes(["teams", "agy-standby", "rejoin", "exit"]));
    }

    [Fact]
    public void TheSmokeJudgesEveryCheckThatReturnsWhatItFoundAsItsSectionEnds()
    {
        static string Source(string name) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", name));
        var (suite, teams, alone) = (Source("MainWindow.Smoke.cs"), Source("MainWindow.Smoke.Teams.cs"), Source("MainWindow.Smoke.Sections.cs"));
        Assert.Contains("SectionAsync(\"calm\", () => WrongLaunchLineAsync(data), wrong => wrong is null)", suite, StringComparison.Ordinal);
        Assert.Contains("SectionAsync(\"removed-sessions\", () => CheckRemovedSessionsAsync(data), held => held)", suite, StringComparison.Ordinal);
        Assert.Contains("SectionAsync(\"teams\", () => RunTeamSmokeAsync(data), result => result.Held)", suite, StringComparison.Ordinal);
        Assert.Contains("SectionAsync(\"agy-standby\", () => CheckAgyAutoWakeAsync(data), held => held)", teams, StringComparison.Ordinal);
        // By itself there is no full report to carry the answer: it fails the section.
        Assert.Contains("\"removed-sessions\": return HeldAsync(", alone, StringComparison.Ordinal);
        Assert.Contains("\"teams\": return HeldAsync(", alone, StringComparison.Ordinal);
        Assert.Contains("\"agy-standby\": return WithTeamsAsync(data, () => HeldAsync(", alone, StringComparison.Ordinal);
        Assert.Contains("_smokeTimings.Outcomes(chosen)", alone, StringComparison.Ordinal);
        // The late reply waits on the watch's own retries: the smoke asks for none.
        Assert.Contains("grokFollower.Looks.Retries >= 3", teams, StringComparison.Ordinal);
        Assert.DoesNotContain("Looks.Ask()", teams, StringComparison.Ordinal);
    }

    /// <summary>A start that the running limit is to refuse opens a question while there is room, and the smoke then waits for an answer nobody gives: the check sets the limit itself, and puts it back.</summary>
    [Fact]
    public void TheCheckOfAFullTeamSetsTheRunningLimitItself()
    {
        var source = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "MainWindow.Smoke.Teams.cs"));
        var start = source.IndexOf("// ---- teamGrokLeadershipRefused ----", StringComparison.Ordinal);
        var check = source[start..source.IndexOf("// ---- teamGrokFollowerIsolation ----", start, StringComparison.Ordinal)];
        var set = check.IndexOf("_preferences.TeamRunningLimit = 4;", StringComparison.Ordinal);
        Assert.True(set > 0 && set < check.IndexOf("grokSwitchedOn = await Refused(", StringComparison.Ordinal));
        Assert.Contains("finally { (_preferences.TeamProfiles, _preferences.TeamRunningLimit) = (profilesBeforeGrok, runningBeforeGrok); }", check, StringComparison.Ordinal);
        // The sub-agents that fill it.
        var made = source[..start];
        Assert.Equal(4, made.Split("Team = Child(").Length - 1);
    }

    /// <summary>The transcript the Antigravity checks write by hand has the start of each waiting command ahead of its end, as agy's own do: a wake that ends one with no start on record is taken for a quoted one.</summary>
    [Fact]
    public void TheAntigravityChecksRecordTheStartOfEachCommandThatEnds()
    {
        var source = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "MainWindow.Smoke.AgyStandby.cs"));
        var ends = System.Text.RegularExpressions.Regex.Matches(source, @"(?<!void )\bEnded\((\d+),");
        Assert.Equal(["1", "2", "3"], ends.Select(end => end.Groups[1].Value));
        Assert.All(ends, end => Assert.InRange(source.IndexOf("Runs(" + end.Groups[1].Value + ");", StringComparison.Ordinal), 0, end.Index));
    }

    [Fact]
    public void StepsThatTookNoTimeAreNotKept()
    {
        var timings = new SmokeTimings(() => 42);
        timings.Mark("nothing");
        Assert.Empty(timings.Phases);
    }
}

public sealed class SmokeWaitTests
{
    [Fact]
    public async Task ATaskThatNeverEndsStaysPendingForTheWholeWindow()
    {
        var never = new TaskCompletionSource();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await SmokeWait.StaysPendingAsync(never.Task, TimeSpan.FromMilliseconds(200)));
        // The whole window is waited out: a negative check is only worth the time it watched.
        Assert.True(clock.ElapsedMilliseconds >= 180, $"waited {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ATaskThatEndsInTheWindowIsSeenAtOnce()
    {
        var soon = Task.Delay(50);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(await SmokeWait.StaysPendingAsync(soon, TimeSpan.FromSeconds(30)));
        Assert.True(clock.ElapsedMilliseconds < 10_000, $"waited {clock.ElapsedMilliseconds} ms");
        Assert.True(await SmokeWait.FinishesWithinAsync(Task.CompletedTask, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task ATaskAlreadyDoneOrFailedIsNotPending()
    {
        Assert.False(await SmokeWait.StaysPendingAsync(Task.CompletedTask, TimeSpan.FromSeconds(5)));
        Assert.False(await SmokeWait.StaysPendingAsync(Task.FromException(new InvalidOperationException()), TimeSpan.FromSeconds(5)));
        Assert.False(await SmokeWait.FinishesWithinAsync(new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(30)));
    }

    [Fact]
    public async Task ANegativeWindowOrNoTaskIsAMistake()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => SmokeWait.StaysPendingAsync(Task.CompletedTask, TimeSpan.FromMilliseconds(-1)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => SmokeWait.StaysPendingAsync(null!, TimeSpan.Zero));
    }

    [Fact]
    public async Task ACancelledWaitSaysSo()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SmokeWait.StaysPendingAsync(new TaskCompletionSource().Task, TimeSpan.FromSeconds(30), cancel.Token));
    }
}
