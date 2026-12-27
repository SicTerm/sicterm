using Sic.Core.State;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class InitialGridEstimatorTests
{
    [Fact]
    public void FallbackCellIsAShareOfTheFont()
    {
        // 14 px font: 8.4 x 16.8 cells.
        Assert.Equal((119, 35), InitialGridEstimator.Estimate(1000, 600, 14));
    }

    [Fact]
    public void MeasuredCellWins()
    {
        Assert.Equal((125, 40), InitialGridEstimator.Estimate(1000, 600, 14, (8, 15)));
    }

    [Fact]
    public void SmallOrBrokenRoomIsClampedToTheMinimum()
    {
        Assert.Equal((InitialGridEstimator.MinColumns, InitialGridEstimator.MinRows), InitialGridEstimator.Estimate(100, 50, 14));
        Assert.Equal((InitialGridEstimator.MinColumns, InitialGridEstimator.MinRows), InitialGridEstimator.Estimate(double.NaN, -1, 14));
        Assert.Equal((InitialGridEstimator.MinColumns, InitialGridEstimator.MinRows), InitialGridEstimator.Estimate(0, 0, 14, (0, double.PositiveInfinity)));
    }

    [Fact]
    public void HugeRoomIsClampedToTheMaximum()
    {
        Assert.Equal((InitialGridEstimator.MaxColumns, InitialGridEstimator.MaxRows), InitialGridEstimator.Estimate(1e7, 1e7, 14));
    }

    [Fact]
    public void BadFontSizeFallsBackOrIsClamped()
    {
        Assert.Equal(InitialGridEstimator.Estimate(1000, 600, 14), InitialGridEstimator.Estimate(1000, 600, double.NaN));
        Assert.Equal(InitialGridEstimator.Estimate(1000, 600, TerminalOptions.MaxFontSize), InitialGridEstimator.Estimate(1000, 600, 500));
    }

    [Fact]
    public void ForPaneTakesItsShareOfTheTabLessChrome()
    {
        var tree = PaneLayout.SplitNode(PaneSplit.Columns, 0.5, PaneLayout.Leaf("a"), PaneLayout.Leaf("b"));
        // 1006 wide, 6 px divider: 500 each; 24 px header off the height.
        var a = InitialGridEstimator.ForPane(tree, "a", 1006, 624, 6, 0, 24, 14, (10, 20));
        var b = InitialGridEstimator.ForPane(tree, "b", 1006, 624, 6, 0, 24, 14, (10, 20));
        Assert.Equal((50, 30), a);
        Assert.Equal((50, 30), b);
    }

    [Fact]
    public void ForPaneIsNullForAPaneNotInTheTreeOrNoArea()
    {
        var tree = PaneLayout.Leaf("a");
        Assert.Null(InitialGridEstimator.ForPane(tree, "z", 1000, 600, 6, 0, 24, 14));
        Assert.Null(InitialGridEstimator.ForPane(tree, "a", 0, 600, 6, 0, 24, 14));
    }
}

public sealed class HeadlessOutputBufferTests
{
    [Fact]
    public void AKeptMessageIsMarkedAsAReplayAndOtherwiseUnchanged()
    {
        using var message = System.Text.Json.JsonDocument.Parse(HeadlessOutputBuffer.AsReplay("{\"type\":\"output\",\"data\":\"aGk=\"}"));
        Assert.Equal(["type", "data", "replay"], message.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal("aGk=", message.RootElement.GetProperty("data").GetString());
        Assert.True(message.RootElement.GetProperty("replay").GetBoolean());
        Assert.Throws<ArgumentException>(() => HeadlessOutputBuffer.AsReplay("aGk="));
    }

    [Fact]
    public void KeepsChunksInOrderAndDrainsEmpty()
    {
        var buffer = new HeadlessOutputBuffer(100);
        buffer.Add("one");
        buffer.Add("");
        buffer.Add("two");
        var (chunks, dropped) = buffer.Drain();
        Assert.Equal(["one", "two"], chunks);
        Assert.Equal(0, dropped);
        Assert.Equal(0, buffer.Length);
        Assert.Empty(buffer.Drain().Chunks);
    }

    [Fact]
    public void DropsOldestWholeChunksPastCapacity()
    {
        var buffer = new HeadlessOutputBuffer(10);
        buffer.Add("aaaa");
        buffer.Add("bbbb");
        Assert.False(buffer.Truncated);
        buffer.Add("cccc");
        Assert.True(buffer.Truncated);
        Assert.Equal(8, buffer.Length);
        var (chunks, dropped) = buffer.Drain();
        Assert.Equal(["bbbb", "cccc"], chunks);
        Assert.Equal(4, dropped);
        Assert.False(buffer.Truncated);
    }

    [Fact]
    public void KeepsTheNewestChunkEvenWhenLargerThanCapacity()
    {
        var buffer = new HeadlessOutputBuffer(4);
        buffer.Add("ab");
        buffer.Add("0123456789");
        var (chunks, dropped) = buffer.Drain();
        Assert.Equal(["0123456789"], chunks);
        Assert.Equal(2, dropped);
    }

    [Fact]
    public void ConcurrentAddsLoseNothingUnderCapacity()
    {
        var buffer = new HeadlessOutputBuffer();
        Parallel.For(0, 1000, index => buffer.Add("x" + index));
        var (chunks, dropped) = buffer.Drain();
        Assert.Equal(1000, chunks.Count);
        Assert.Equal(0, dropped);
        Assert.Equal(1000, chunks.Distinct().Count());
    }

    [Fact]
    public void RejectsABadCapacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeadlessOutputBuffer(0));
    }
}
