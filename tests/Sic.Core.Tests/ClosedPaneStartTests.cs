using Sic.App;
using Sic.Core.Sessions.Runtime;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A pane that closed while its start was being prepared (src\Sic.App\Sessions\SessionController.cs, compiled in here): the start ends, and the run it was prepared as goes.</summary>
public sealed class ClosedPaneStartTests
{
    private readonly SessionController _pane = new(null);

    [Fact]
    public void AStartOfAClosedPaneIsACancellationThatGivesUpItsRun()
    {
        var ran = _pane.BeginRun(null);
        _pane.Exits.Show();
        var before = _pane.CurrentStamp;
        var prepared = _pane.ReserveRun();
        Assert.Throws<OperationCanceledException>(() => _pane.RequireOpen(false, prepared));
        Assert.Equal(before, _pane.CurrentStamp);
        Assert.False(_pane.AbandonRun(prepared));
        // The program before is the pane's last still, and its end is told of as that.
        Assert.Equal(RunExit.Told, _pane.Exits.Ended(ran, 0));
        // No later start is taken for the one that was refused.
        Assert.NotEqual(prepared, _pane.BeginRun(null));
    }

    [Fact]
    public void AStartThatWasPreparedAsNoRunIsACancellationToo()
    {
        var before = _pane.CurrentStamp;
        Assert.Throws<OperationCanceledException>(() => _pane.RequireOpen(false, null));
        Assert.Equal(before, _pane.CurrentStamp);
    }

    [Fact]
    public void AStartOfAnOpenPaneBeginsAsTheRunItWasPreparedAs()
    {
        var prepared = _pane.ReserveRun();
        _pane.RequireOpen(true, prepared);
        Assert.Equal(prepared, _pane.BeginRun(prepared));
    }

    /// <summary>Where the app asks, by its source alone: that no terminal is made for a closed pane, and that Resume all goes on, only a window shows.</summary>
    [Fact]
    public void TheSourceAsksBeforeAnythingIsMadeForTheStart()
    {
        static void InOrder(string file, string signature, params string[] parts)
        {
            var source = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");
            var at = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(at >= 0, signature);
            var body = source[at..source.IndexOf("\n    }\n", at, StringComparison.Ordinal)];
            at = -1;
            foreach (var part in parts)
            {
                var next = body.IndexOf(part, at + 1, StringComparison.Ordinal);
                Assert.True(next > at, part);
                at = next;
            }
        }
        InOrder("SessionPane.cs", "internal async Task StartAsync(TerminalLaunchRequest request", "Controller.RequireOpen(!_disposed && !Closing && mayStart?.Invoke() != false, request.Run);",
            "FolderProblem?.Invoke(Descriptor)", "_starting = true;", "Controller.BeginRun(request.Run);", "takeSpare?.Invoke()", "new TerminalView(");
        InOrder("MainWindow.Start.cs", "private async Task<bool> StartPaneAsync(", "LaunchSettings(definition, saved.WorkingDirectory, lead)", "if (pane.IsGone || CloseDecided(pane)) return false;", "LeadArguments(pane, definition, out var run");
        InOrder("MainWindow.Start.cs", "private async Task<TerminalLaunchRequest> NewSessionLaunchAsync(", "LaunchSettings(definition, saved.WorkingDirectory, lead)", "(pane.IsGone || CloseDecided(pane))) throw new OperationCanceledException(",
            "TakeOver(pane!, definition, fresh)", "LeadArguments(pane, definition, out var run");
    }
}
