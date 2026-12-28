using Sic.Core.Sessions.Runtime;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The end of a run is that run's alone, however late it comes.</summary>
public sealed class RunExitsTests
{
    private readonly SessionRunTracker _runs = new("pane");
    private readonly RunExits _exits = new();

    private RunKey Start(RunKey? reserved = null)
    {
        var run = _runs.BeginRun(reserved);
        _exits.Begin(run);
        return run;
    }

    /// <summary>What a lead's launch makes ahead of its process: the wake that ends with it, as a pane's team record holds it.</summary>
    private sealed class Lead(RunKey run)
    {
        private readonly CancellationTokenSource _wake = new();
        public bool Wakes => !_wake.IsCancellationRequested;
        public void Exited(RunKey exited) { if (run.EndedBy(exited)) _wake.Cancel(); }
    }

    /// <summary>The program before has ended, and its exit comes through only once the next launch has its record: that launch's wake stays, until its own end.</summary>
    [Fact]
    public void AnExitBetweenTheNextRecordAndItsLaunchLeavesTheNextLeadsWake()
    {
        var first = Start();
        _exits.Show();
        Assert.True(new Lead(first).Wakes);
        // The restart is prepared: its record is there, and its process is not.
        var reserved = _runs.ReserveRun();
        var next = new Lead(reserved);
        // The pane shows the old program still, so its end is shown and told of at once, as the end of the run it is of.
        Assert.True(_exits.IsLast(first));
        Assert.Equal(RunExit.Told, _exits.Ended(first, 1));
        next.Exited(first);
        Assert.True(next.Wakes);
        // The launch is the run its record was made for, and ends it.
        var second = Start(reserved);
        Assert.Equal(reserved, second);
        _exits.Show();
        Assert.Null(_exits.Code);
        Assert.True(next.Wakes);
        Assert.Equal(RunExit.Told, _exits.Ended(second, 0));
        next.Exited(second);
        Assert.False(next.Wakes);
    }

    [Fact]
    public void AnExitOnceTheNextStartHasBegunIsToldOnlyWhenThatComesToNothing()
    {
        var first = Start();
        _exits.Show();
        var second = Start();
        Assert.False(_exits.IsLast(first));
        Assert.Equal(RunExit.Kept, _exits.Ended(first, 5));
        // Its terminal is there still, and shows how it ended.
        Assert.Equal(5, _exits.Code);
        Assert.Equal(first, _exits.TakeUntold());
        Assert.Null(_exits.TakeUntold());
        // One kept for a start that came to something is not told with a later one.
        Assert.Equal(RunExit.Kept, _exits.Ended(first, 5));
        Start();
        Assert.Null(_exits.TakeUntold());
        Assert.True(second.Generation < _runs.CurrentRunKey.Generation);
    }

    [Fact]
    public void AnotherTerminalHasNoExitCodeUntilItsOwnProgramEnds()
    {
        var first = Start();
        _exits.Show();
        _exits.Ended(first, 37);
        var second = Start();
        Assert.Equal(37, _exits.Code);
        _exits.Show();
        Assert.Null(_exits.Code);
        // Come through only now, it is of nothing the pane shows.
        Assert.Equal(RunExit.Stale, _exits.Ended(first, 37));
        Assert.Null(_exits.Code);
        Assert.Null(_exits.TakeUntold());
        Assert.Equal(RunExit.Told, _exits.Ended(second, 0));
        Assert.Equal(0, _exits.Code);
    }

    /// <summary>The app's part, which only its window shows (CheckLaunchThatEndsAsync in the smoke run).</summary>
    [Fact]
    public void TheWindowEndsNothingOfATeamRecordByAnExitOfAnotherRun()
    {
        string Source(string file) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");
        var teams = Source("MainWindow.Teams.cs");
        var arguments = teams[teams.IndexOf("private string[]? LeadArguments(", StringComparison.Ordinal)..];
        Assert.InRange(arguments.IndexOf("run = pane.ReserveRun();", StringComparison.Ordinal), 0, arguments.IndexOf("Leads(pane.Descriptor.Id, team);", StringComparison.Ordinal));
        // Both ways a lead is launched take the run along.
        Assert.Equal(2, Source("MainWindow.Start.cs").Split(" with { Run = run }").Length - 1);
        Assert.Contains("Controller.BeginRun(request.Run);", Source("SessionPane.cs"));
        foreach (var file in Directory.EnumerateFiles(RigExclusionTests.Repo("src", "Sic.App"), "MainWindow*.cs"))
            foreach (var handler in File.ReadAllText(file).ReplaceLineEndings("\n").Split(".ProcessExited += ").Skip(1))
            {
                var body = handler.StartsWith("(source, run) =>\n", StringComparison.Ordinal) || handler.StartsWith("(source, _) =>\n", StringComparison.Ordinal) ? handler[..handler.IndexOf("\n        };", StringComparison.Ordinal)] : handler[..handler.IndexOf('\n')];
                Assert.DoesNotContain("_paneTeams", body);
                Assert.DoesNotContain("CodexSeenOf", body);
            }
    }
}
