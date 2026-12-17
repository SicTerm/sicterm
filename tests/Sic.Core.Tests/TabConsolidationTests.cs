using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TabConsolidationTests
{
    [Fact]
    public void TabsGroupByTheirFolderIgnoringCaseAndTrailingSeparators()
    {
        var tabs = new[] { ("a", @"C:\Repos\sic"), ("b", @"C:\Repos\docs"), ("c", @"c:\repos\SIC\"), ("d", ""), ("e", @"C:\Repos\docs"), ("f", @"C:\Repos\alone"), ("g", @"C:\Repos\sic") };
        var groups = TabConsolidation.Groups(tabs, tab => tab.Item2);
        Assert.Equal(2, groups.Count);
        Assert.Equal(["a", "c", "g"], groups[0].Select(tab => tab.Item1));
        Assert.Equal(["b", "e"], groups[1].Select(tab => tab.Item1));
    }

    [Fact]
    public void AFolderThatIsNoFullPathJoinsNoGroup()
    {
        Assert.Null(TabConsolidation.Key(""));
        Assert.Null(TabConsolidation.Key("   "));
        Assert.Null(TabConsolidation.Key(@"relative\folder"));
        Assert.Null(TabConsolidation.Key(null));
        Assert.Equal(@"C:\REPOS\SIC", TabConsolidation.Key(@"c:\Repos\..\Repos\sic\"));
        Assert.Empty(TabConsolidation.Groups(new[] { "x", "x" }, _ => "x"));
        Assert.Empty(TabConsolidation.Groups(new[] { @"C:\one", @"C:\two" }, folder => folder));
    }

    [Fact]
    public void TheLargestPaneIsWhereAConsolidatedTabGoesAndItSplitsAlongTheSideWithRoom()
    {
        var tree = PaneLayout.SplitNode(PaneSplit.Columns, 0.7, PaneLayout.Leaf("wide"), PaneLayout.SplitNode(PaneSplit.Rows, 0.5, PaneLayout.Leaf("b"), PaneLayout.Leaf("c")));
        var arrangement = PaneLayout.Arrange(tree, 1000, 600, 8);
        Assert.Equal("wide", PaneLayout.Largest(arrangement).Pane);
        // Equal panes: the first in the tree's order.
        Assert.Equal("a", PaneLayout.Largest(PaneLayout.Arrange(PaneLayout.SplitNode(PaneSplit.Columns, 0.5, PaneLayout.Leaf("a"), PaneLayout.Leaf("b")), 1000, 600, 8)).Pane);
        Assert.Equal(PaneSplit.Columns, PaneLayout.SplitThatFits(1000, 600, 8));
        Assert.Equal(PaneSplit.Rows, PaneLayout.SplitThatFits(300, 600, 8));
        // Wider than tall, but too narrow for two columns: rows, which have the room.
        Assert.Equal(PaneSplit.Rows, PaneLayout.SplitThatFits(300, 260, 8));
        Assert.Null(PaneLayout.SplitThatFits(300, 240, 8));
    }

    [Fact]
    public void SubAgentsTileBesideTheirLeadRatherThanHalvingTheLastOne()
    {
        var tree = PaneLayout.Leaf("lead");
        var children = new List<string>();
        (string Pane, PaneSplit Direction)? Next() => PaneLayout.SubAgentSplit(PaneLayout.Arrange(tree, 1600, 900, 8), "lead", children, 8);
        void Add((string Pane, PaneSplit Direction) spot) { var id = "c" + children.Count; tree = PaneLayout.Split(tree, spot.Pane, spot.Direction, id); children.Add(id); }

        Assert.Equal(("lead", PaneSplit.Columns), Next());
        Add(Next()!.Value);
        // The second halves the first along its longer side; the third and fourth halve the roomiest, the first in the tree's order among equals.
        Assert.Equal(("c0", PaneSplit.Rows), Next());
        Add(Next()!.Value);
        Assert.Equal(("c0", PaneSplit.Columns), Next());
        Add(Next()!.Value);
        Assert.Equal(("c1", PaneSplit.Columns), Next());
        Add(Next()!.Value);
        var areas = PaneLayout.Arrange(tree, 1600, 900, 8).Panes.Where(placement => children.Contains(placement.Pane)).Select(placement => placement.Rect.Width * placement.Rect.Height).Distinct();
        Assert.Single(areas);

        // On until nothing has the room: never past the tab's limit, never a pane under the minimum.
        while (Next() is { } spot) Add(spot);
        var final = PaneLayout.Arrange(tree, 1600, 900, 8).Panes;
        Assert.InRange(final.Count, 9, PaneLayout.MaxPanes);
        Assert.All(final, placement => Assert.True(placement.Rect.Width >= PaneLayout.MinPaneWidth && placement.Rect.Height >= PaneLayout.MinPaneHeight));
    }

    [Fact]
    public void ASubAgentGoesIntoTheLeadWhenNoSubAgentHasRoomAndNowhereWhenTheTabIsFull()
    {
        var cramped = PaneLayout.SplitNode(PaneSplit.Columns, 0.9, PaneLayout.Leaf("lead"), PaneLayout.Leaf("c0"));
        Assert.Equal(("lead", PaneSplit.Columns), PaneLayout.SubAgentSplit(PaneLayout.Arrange(cramped, 1000, 200, 8), "lead", ["c0"], 8));
        Assert.Null(PaneLayout.SubAgentSplit(PaneLayout.Arrange(PaneLayout.Leaf("lead"), 300, 200, 8), "lead", [], 8));
        // A tab not laid out yet has no room to judge.
        Assert.Null(PaneLayout.SubAgentSplit(PaneLayout.Arrange(PaneLayout.Leaf("lead"), 0, 0, 8), "lead", [], 8));

        var tree = PaneLayout.Leaf("lead");
        var children = new List<string>();
        while (PaneLayout.SubAgentSplit(PaneLayout.Arrange(tree, 20000, 20000, 8), "lead", children, 8) is { } spot)
        {
            var id = "c" + children.Count;
            tree = PaneLayout.Split(tree, spot.Pane, spot.Direction, id);
            children.Add(id);
        }
        Assert.Equal(PaneLayout.MaxPanes, PaneLayout.Leaves(tree).Count);
    }
}
