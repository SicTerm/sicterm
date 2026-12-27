using Sic.Core.Sessions;
using Xunit;

namespace Sic.Core.Tests;

public sealed class PaneHistoryTests
{
    /// <summary>The window in small: which pane is in which tab, which tab in which workspace, and the pane each tab gives the keyboard when it is shown.</summary>
    private sealed class Window
    {
        public PaneHistory History { get; } = new();
        /// <summary>Pane to its tab, and tab to its workspace.</summary>
        public Dictionary<string, string> Tabs { get; } = [];
        public Dictionary<string, string> Workspaces { get; } = [];
        /// <summary>The tab a workspace shows when it is switched to, and the pane a tab gives the keyboard.</summary>
        public Dictionary<string, string> ShownTab { get; } = [];
        public Dictionary<string, string> FocusedPane { get; } = [];
        public HashSet<string> Closing { get; } = [];
        public string? Active { get; private set; }

        public Window Add(string workspace, string tab, params string[] panes)
        {
            Workspaces[tab] = workspace;
            foreach (var pane in panes) Tabs[pane] = tab;
            FocusedPane.TryAdd(tab, panes[0]);
            ShownTab.TryAdd(workspace, tab);
            return this;
        }

        /// <summary>SicTerm shows a pane by itself, as a restore does.</summary>
        public Window Put(string? pane) { Active = pane; if (pane is not null) FocusedPane[Tabs[pane]] = pane; return this; }

        private void Activate(string pane) { if (pane != Active) History.Begin(Active); Put(pane); }

        /// <summary>The workspace shown first with the tab it remembers, then the tab with its own pane, then the pane.</summary>
        public Window Go(string pane)
        {
            var tab = Tabs[pane];
            var workspace = Workspaces[tab];
            if (Active is null || Workspaces[Tabs[Active]] != workspace) Activate(FocusedPane[ShownTab[workspace]]);
            if (Tabs[Active!] != tab) Activate(FocusedPane[tab]);
            ShownTab[workspace] = tab;
            Activate(pane);
            History.Settle(Active);
            return this;
        }

        public void Close(string pane, string? next)
        {
            Tabs.Remove(pane);
            History.Remove(pane);
            Put(next);
        }

        public string? Back()
        {
            History.Keep(Tabs.Keys);
            if (History.Previous(Active, id => !Closing.Contains(id)) is not { } id) return null;
            Go(id);
            return Active;
        }
    }

    private static Window ThreeTabs() => new Window().Add("w1", "t1", "a").Add("w1", "t2", "b").Add("w1", "t3", "c");

    [Fact]
    public void BackGoesToAndFroBetweenTheLastTwoPanes()
    {
        var window = ThreeTabs().Go("c").Go("a").Go("b");
        Assert.Equal(["a", "b", "a", "b"], Enumerable.Range(0, 4).Select(_ => window.Back()));
        Assert.Equal(["b", "a", "c"], window.History.Recent);
    }

    [Fact]
    public void ThePaneRestoredAtStartIsGoneBackToAndTheOthersRestoredAreNot()
    {
        var window = ThreeTabs().Put("c").Put("a");
        Assert.Empty(window.History.Recent);
        Assert.Null(window.Back());
        window.Go("b");
        Assert.Equal(["b", "a"], window.History.Recent);
        Assert.Equal("a", window.Back());
    }

    [Fact]
    public void AFocusOnThePaneAlreadyInUseChangesNothing()
    {
        var window = ThreeTabs().Go("a").Go("b").Go("b").Go("b");
        Assert.Equal(["b", "a"], window.History.Recent);
        Assert.Equal("a", window.Back());
        window.History.Settle("c");
        Assert.Equal(["a", "b"], window.History.Recent);
    }

    [Fact]
    public void AClosedPaneIsPassedOverAndNeverComesBack()
    {
        var window = ThreeTabs().Go("a").Go("b").Go("c");
        window.Close("b", "c");
        Assert.Equal("a", window.Back());
        Assert.Equal(["a", "c"], window.History.Recent);
        // Its id seen again is a pane not used yet.
        window.Add("w1", "t2", "b");
        Assert.Equal("c", window.Back());
        // The pane in use closes, and SicTerm shows a neighbor of its own choosing.
        window.Close("c", "b");
        Assert.Equal("a", window.Back());
        Assert.Equal("b", window.Back());
    }

    [Fact]
    public void PanesGoneWithoutNoticeAreDropped()
    {
        var window = ThreeTabs().Go("a").Go("b").Go("c");
        window.Tabs.Remove("b");
        Assert.Equal("a", window.Back());
        Assert.DoesNotContain("b", window.History.Recent);
        var history = new PaneHistory();
        history.Begin("gone");
        history.Keep(["here"]);
        history.Settle("here");
        Assert.Equal(["here"], history.Recent);
        history.Begin("here");
        history.Remove("here");
        history.Settle("there");
        Assert.Equal(["there"], history.Recent);
    }

    [Fact]
    public void APaneWhoseCloseIsCalledOffKeepsItsPlace()
    {
        var window = ThreeTabs().Go("a").Go("b").Go("c");
        window.Closing.Add("b");
        Assert.Equal("b", window.History.Previous("c", _ => true));
        Assert.Equal("a", window.History.Previous("c", id => !window.Closing.Contains(id)));
        window.Closing.Clear();
        Assert.Equal("b", window.Back());
    }

    [Fact]
    public void APaneIsFoundInTheTabAndWorkspaceItHasMovedTo()
    {
        var window = ThreeTabs().Add("w2", "t4", "d").Go("a").Go("b");
        // Into another tab of its workspace, then that tab to another workspace.
        window.Tabs["a"] = "t3";
        Assert.Equal("a", window.Back());
        Assert.Equal("t3", window.Tabs[window.Active!]);
        window.Go("b");
        window.Workspaces["t3"] = "w2";
        Assert.Equal("a", window.Back());
        Assert.Equal("b", window.Back());
        Assert.Equal(["b", "a"], window.History.Recent);
    }

    [Fact]
    public void EachPaneOfASplitTabIsAPlaceOfItsOwn()
    {
        var window = new Window().Add("w1", "t1", "a", "b", "c").Add("w1", "t2", "d").Go("a").Go("c").Go("d");
        Assert.Equal("c", window.Back());
        window.Go("a");
        Assert.Equal(["c", "a", "c"], Enumerable.Range(0, 3).Select(_ => window.Back()));
    }

    [Fact]
    public void AWorkspaceShownOnTheWayLeavesNoTrace()
    {
        // The second workspace remembers t3, and t4 its pane d: both are shown before e.
        var window = new Window().Add("w1", "t1", "a", "b").Add("w2", "t3", "c").Add("w2", "t4", "d", "e").Go("a").Go("e");
        Assert.Equal(["e", "a"], window.History.Recent);
        Assert.Equal("a", window.Back());
        Assert.Equal("e", window.Back());
        Assert.Equal(["e", "a"], window.History.Recent);
        Assert.False(window.History.Moving);
    }

    [Fact]
    public void AnEmptyWorkspaceIsNoPaneAndTheLastOneIsGoneBackTo()
    {
        var history = new PaneHistory();
        history.Begin("a");
        history.Settle(null);
        Assert.Equal(["a"], history.Recent);
        Assert.Equal("a", history.Previous(null, _ => true));
    }

    [Fact]
    public void WithNoPaneOrOneThereIsNothingToGoBackTo()
    {
        Assert.Null(new PaneHistory().Previous(null, _ => true));
        Assert.Null(new PaneHistory().Previous("a", _ => true));
        var window = new Window().Add("w1", "t1", "a").Go("a");
        Assert.Null(window.Back());
        Assert.Equal("a", window.Active);
    }

    [Fact]
    public void PanesSicTermStartsTogetherAreNotRecorded()
    {
        // Each takes the keyboard as it starts, the last of them last.
        var window = new Window().Add("w1", "t1", "a").Add("w1", "t2", "b", "c", "d").Go("a").Go("b");
        window.Put("c").Put("d").Put("c");
        Assert.Equal(["b", "a"], window.History.Recent);
        Assert.Equal("b", window.Back());
        // The one the user leaves counts, since they were in it.
        window.Put("d").Go("a");
        Assert.Equal(["a", "d"], window.History.Recent.Take(2));
    }

    [Fact]
    public void TwoOpenPanesWithOneSavedIdAreTwoPanes()
    {
        // A pinned split tab: its panes moved into another tab, then opened again from the pin with the ids it was saved with.
        var saved = new Dictionary<string, string> { ["one"] = "p1", ["two"] = "p2", ["one again"] = "p1", ["two again"] = "p2" };
        var window = new Window().Add("w1", "t1", "one", "two").Go("one").Go("two");
        window.Tabs["one"] = window.Tabs["two"] = "t2";
        window.Workspaces["t2"] = "w1";
        window.FocusedPane["t2"] = "two";
        window.FocusedPane["t1"] = "one again";
        window.Add("w1", "t1", "one again", "two again").Go("one again");
        Assert.Equal(["one again", "two", "one"], window.History.Recent);
        window.Go("one");
        Assert.Equal(["one again", "one"], Enumerable.Range(0, 2).Select(_ => window.Back()));
        Assert.Equal(saved["one again"], saved["one"]);

        var rows = PaneSwitcher.Ranked(window.Tabs.Keys.Select(id => new PaneChoice(id, saved[id], "w1", "", "PowerShell", "Temp", "Ready", id == window.Active)), window.History.Recent);
        Assert.Equal(["one", "one again", "two", "two again"], rows.Select(row => row.Id));
        window.Close("one again", "one");
        Assert.Equal(["one", "two"], window.History.Recent);
    }

    private static readonly PaneChoice[] Open =
    [
        new("a", "Fix the parser", "sicterm", "", "Claude Code", "sicterm", "Working…"),
        new("b", "Review notes", "sicterm", "Docs", "Codex", "docs", "Needs you"),
        new("c", "PowerShell", "Scratch", "", "PowerShell", "Temp", "Ready", Current: true),
        new("d", "Parser tests", "website", "", "Codex · Ubuntu", "site", "Not running")
    ];

    [Fact]
    public void TheListIsTheCurrentPaneThenTheLatestThenTheRestInOrder()
    {
        Assert.Equal(["c", "d", "a", "b"], PaneSwitcher.Ranked(Open, ["d", "gone"]).Select(choice => choice.Id));
        Assert.Equal(["c", "a", "b", "d"], PaneSwitcher.Ranked(Open, []).Select(choice => choice.Id));
        Assert.Empty(PaneSwitcher.Ranked([], ["a"]));
    }

    [Theory]
    [InlineData("", "abcd")]
    [InlineData("  ", "abcd")]
    [InlineData(null, "abcd")]
    [InlineData("PARSER", "ad")]
    [InlineData("codex parser", "d")]
    [InlineData("needs", "b")]
    [InlineData("scratch", "c")]
    [InlineData("site", "d")]
    [InlineData("docs sicterm", "b")]
    [InlineData("nothing like it", "")]
    public void ASearchFindsEveryWordInAnyPartOfARow(string? query, string expected) =>
        Assert.Equal(expected, string.Concat(PaneSwitcher.Matching(Open, query).Select(choice => choice.Id)));

    [Fact]
    public void TheChoiceStartsPastTheCurrentPaneAndGoesRoundTheEnds()
    {
        Assert.Equal(1, PaneSwitcher.Start(PaneSwitcher.Ranked(Open, [])));
        Assert.Equal(0, PaneSwitcher.Start([Open[2]]));
        Assert.Equal(-1, PaneSwitcher.Start([]));
        Assert.Equal([1, 0, 2, 1], new[] { PaneSwitcher.Step(3, 0, 1), PaneSwitcher.Step(3, 2, 1), PaneSwitcher.Step(3, 0, -1), PaneSwitcher.Step(3, 2, -1) });
        Assert.Equal([0, 2, -1], new[] { PaneSwitcher.Step(3, -1, 1), PaneSwitcher.Step(3, -1, -1), PaneSwitcher.Step(0, -1, 1) });
    }

    [Fact]
    public void ARowSaysWhereItsPaneIsAndAHiddenTitleOnlyItsPlace()
    {
        Assert.Equal("sicterm · Docs · Codex · docs", Open[1].Detail);
        Assert.Equal("sicterm · Claude Code · sicterm", Open[0].Detail);
        Assert.Equal("PowerShell, Scratch, PowerShell, Temp, Ready, current pane", Open[2].Spoken);
        Assert.Equal("Tab 2", PaneSwitcher.Place(2, 1, 1));
        Assert.Equal("Tab 2, pane 3", PaneSwitcher.Place(2, 3, 4));
    }
}
