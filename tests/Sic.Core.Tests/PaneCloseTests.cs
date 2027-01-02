using Xunit;

namespace Sic.Core.Tests;

/// <summary>Which panes a close counts as gone, by the source alone: two closes that overlap, and a question that is open meanwhile, only a window has.</summary>
public sealed class PaneCloseTests
{
    private static string Close()
    {
        var source = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "MainWindow.Close.cs")).ReplaceLineEndings("\n");
        var at = source.IndexOf("private async Task ClosePaneAsync(", StringComparison.Ordinal);
        return source[at..source.IndexOf("\n    }\n", at, StringComparison.Ordinal)];
    }

    private static void InOrder(string body, params string[] parts)
    {
        var at = -1;
        foreach (var part in parts)
        {
            var next = body.IndexOf(part, at + 1, StringComparison.Ordinal);
            Assert.True(next > at, part);
            at = next;
        }
    }

    /// <summary>A pane whose question is open was taken for gone: a lead that closed the other one closed the tab, and stopped the agent the user then kept.</summary>
    [Fact]
    public void TheSourceCountsNoPaneAsGoneWhoseCloseIsNotDecided()
    {
        var close = Close();
        // Only for its own pane, that one close is under way.
        Assert.Equal(1, close.Split("_closingPanes.Contains(").Length - 1);
        Assert.Contains("_closingPanes.Contains(pane)) return;", close);
        InOrder(close, "if (!decided && !host.Panes.Any(other => other != pane && !other.Closing)) { await CloseTabAsync(host.Item); return; }", "await ChooseCloseAsync(", "if (choice == CloseChoice.Cancel) return;", "pane.Closing = true;");
    }

    /// <summary>A pane moved into the tab while the agent exits stays there, and the tab is never left with none.</summary>
    [Fact]
    public void TheSourceLooksAtTheTabAgainAfterEachWait()
    {
        InOrder(Close(), "await ExitPanesAsync([pane]);", "!host.Panes.Contains(pane)) return;",
            "if (!host.Panes.Any(other => other != pane && !_leavingPanes.Contains(other))) { await CloseTabAsync(host.Item, decided: true, byLead: decided, startFailed); return; }", "_leavingPanes.Add(pane);",
            "await pane.DisposeAsync();", "if (host.Closing || !_open.ContainsKey(host.Item)) return;", "if (host.Panes.Count == 1) { await CloseTabAsync(host.Item, decided: true, byLead: decided, startFailed); return; }", "host.Panes.Remove(pane);",
            "finally {", "_leavingPanes.Remove(pane);");
    }
}
