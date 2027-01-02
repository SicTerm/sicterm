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
            "LeadArguments(pane, definition, out var run");
    }

    /// <summary>
    /// A terminal that was closed has no browser and is ready all the same. By its source alone: what closing a real one brings, only a window shows. What asks the
    /// page something goes through the one place that makes a closed terminal a cancellation, and a change of the settings says nothing of one.
    /// </summary>
    [Fact]
    public void TheSourceAsksAPageForItsBrowserWhereAClosedTerminalIsACancellation()
    {
        static string Source(string file) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");
        var terminal = Source("TerminalView.cs");
        string Method(string signature)
        {
            var at = terminal.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(at >= 0, signature);
            return terminal[at..terminal.IndexOf("\n    }\n", at, StringComparison.Ordinal)];
        }
        Assert.Contains("private CoreWebView2 Browser => _webView.CoreWebView2\n        ?? throw (_disposal is not null ? new OperationCanceledException(", terminal);
        Assert.Contains("await Browser.ExecuteScriptAsync(script)", Method("private async Task<string> ExecuteAsync("));
        foreach (var (signature, asks) in new[] { ("private async Task RemeasureAsync(", "Browser.PostWebMessageAsJson("), ("internal async Task ApplyAppearanceAsync(", "await ExecuteAsync("), ("private async Task<string> ScriptAsync(", "await ExecuteAsync(") })
        {
            Assert.Contains(asks, Method(signature));
            Assert.DoesNotContain("_webView.CoreWebView2", Method(signature));
        }
        Assert.Contains("try { await pane.ApplyAppearanceAsync(); }\n            // Closed meanwhile: there is no terminal left to take them.\n            catch (OperationCanceledException) { }\n", Source("MainWindow.Settings.cs"));
    }

    /// <summary>A terminal whose page is lost is ready still and has no browser, which a null reference told by closing the app. By the source alone: only a window loses a page.</summary>
    [Theory]
    [InlineData("internal void HoldFit(bool held)")]
    [InlineData("private void SendNeighbors()")]
    public void TheSourceTellsALostPageNothing(string signature)
    {
        var terminal = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "TerminalView.cs")).ReplaceLineEndings("\n");
        var at = terminal.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(at >= 0, signature);
        var method = terminal[at..terminal.IndexOf("\n    }\n", at, StringComparison.Ordinal)];
        Assert.Contains("_webView.CoreWebView2?.PostWebMessageAsJson(", method);
        Assert.DoesNotContain("_webView.CoreWebView2.", method);
    }
}
