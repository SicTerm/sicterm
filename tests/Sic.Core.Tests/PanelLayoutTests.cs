using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class PanelLayoutTests
{
    [Theory]
    [InlineData(320, 1392, 320)]
    [InlineData(240, 1392, 240)]
    [InlineData(560, 1392, 560)]
    public void AWidthInsideEveryBoundIsKept(int requested, double shared, int expected) => Assert.Equal(expected, PanelLayout.ClampWidth(requested, shared));

    [Theory]
    [InlineData(100)]
    [InlineData(0)]
    [InlineData(-50)]
    public void TooNarrowRisesToTheMinimum(int requested) => Assert.Equal(PanelLayout.MinWidth, PanelLayout.ClampWidth(requested, 1392));

    [Theory]
    [InlineData(561)]
    [InlineData(900)]
    [InlineData(int.MaxValue)]
    public void TooWideFallsToTheMaximum(int requested) => Assert.Equal(PanelLayout.MaxWidth, PanelLayout.ClampWidth(requested, 1392));

    [Fact]
    public void TheTerminalAreaKeepsItsFloor()
    {
        // 850 px shared: a 500 px panel would leave 350 px of terminal, so the panel stops at 450.
        Assert.Equal(450, PanelLayout.ClampWidth(500, 850));
        Assert.Equal(450, PanelLayout.ClampWidth(450, 850));
        Assert.Equal(300, PanelLayout.ClampWidth(300, 850));
        Assert.Equal(449, PanelLayout.ClampWidth(560, 849.9));
    }

    [Fact]
    public void AWindowTooNarrowForBothFloorsKeepsThePanelMinimum() => Assert.Equal(PanelLayout.MinWidth, PanelLayout.ClampWidth(400, 500));

    [Fact]
    public void AnUnknownWindowAppliesOnlyThePanelBounds()
    {
        Assert.Equal(PanelLayout.MaxWidth, PanelLayout.ClampWidth(800));
        Assert.Equal(PanelLayout.MinWidth, PanelLayout.ClampWidth(10, double.NaN));
        Assert.Equal(PanelLayout.DefaultWidth, PanelLayout.ClampWidth(PanelLayout.DefaultWidth));
    }

    [Fact]
    public void WithTheRailOnTheLeftTheStripKeepsTheWholeCaptionClear()
    {
        Assert.Equal((138.0, 0.0), PanelLayout.CaptionReserve(right: false, 138, 48, 320));
        Assert.Equal((138.0, 0.0), PanelLayout.CaptionReserve(right: false, 138, 48, 0));
    }

    [Fact]
    public void WithTheRailOnTheRightThePanelHeaderKeepsClearWhatTheRailDoesNotCover()
    {
        // At 100 % the three buttons are 138 DIPs wide; the rail takes 48 of them and the minimize and maximize buttons sit
        // over the last 90 of the panel header.
        Assert.Equal((0.0, 90.0), PanelLayout.CaptionReserve(right: true, 138, 48, 320));
        Assert.Equal((0.0, 90.0), PanelLayout.CaptionReserve(right: true, 138, 48, 90));
    }

    [Fact]
    public void WithTheRailOnTheRightTheStripTakesOverWhatAClosingPanelUncovers()
    {
        Assert.Equal((30.0, 90.0), PanelLayout.CaptionReserve(right: true, 138, 48, 60));
        Assert.Equal((90.0, 90.0), PanelLayout.CaptionReserve(right: true, 138, 48, 0));
    }

    [Theory]
    // Never dragged: the room but for the strip above, whatever the window's size.
    [InlineData(800, 620)]
    [InlineData(900, 720)]
    [InlineData(1200, 1020)]
    // A large room: its share at most, which leaves more than the strip.
    [InlineData(2000, 1700)]
    // A small room: three quarters of it, and never under the drawer's least.
    [InlineData(580, 435)]
    [InlineData(400, 300)]
    [InlineData(150, PanelLayout.MinSettingsHeight)]
    public void OpenSettingsHeight_NeverDragged_TakesTheRoomButForAStrip(double room, int expected) =>
        Assert.Equal(expected, PanelLayout.OpenSettingsHeight(room, null));

    [Theory]
    [InlineData(1200, 1.5, 930)]
    // A larger text never takes the drawer under three quarters.
    [InlineData(600, 2.25, 450)]
    public void OpenSettingsHeight_LeavesAStripThatFollowsTheTextSize(double room, double textScale, int expected) =>
        Assert.Equal(expected, PanelLayout.OpenSettingsHeight(room, null, textScale));

    [Theory]
    [InlineData(1000, 700, 700)]
    // Shorter than the height it opens at when never dragged, and as long as the old default: kept all the same.
    [InlineData(1000, 260, 260)]
    [InlineData(1000, PanelLayout.DefaultSettingsHeight, PanelLayout.DefaultSettingsHeight)]
    // Dragged in a taller window: fitted to this one.
    [InlineData(600, 900, 510)]
    [InlineData(300, 900, 255)]
    [InlineData(1000, 10, PanelLayout.MinSettingsHeight)]
    [InlineData(double.PositiveInfinity, 700, 700)]
    public void OpenSettingsHeight_KeepsADraggedHeight(double room, int dragged, int expected) =>
        Assert.Equal(expected, PanelLayout.OpenSettingsHeight(room, dragged));

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    [InlineData(0)]
    public void OpenSettingsHeight_WithTheRoomUnknown_IsTheDefault(double room) =>
        Assert.Equal(PanelLayout.DefaultSettingsHeight, PanelLayout.OpenSettingsHeight(room, null));

    [Theory]
    // 900 saved, fitted to 510 of a 600 room. A click or a slip sideways, and a pull up against the most: nothing was chosen.
    [InlineData(600, 900, 0, null)]
    [InlineData(600, 900, 0.4, null)]
    [InlineData(600, 900, 120, null)]
    // A pull down against the least.
    [InlineData(600, 200, -50, null)]
    // Really made shorter in the small window: chosen, over the taller one saved.
    [InlineData(600, 900, -30, 480)]
    // Never dragged: a slip leaves it following the window, a drag chooses.
    [InlineData(920, null, 0, null)]
    [InlineData(920, null, -150, 590)]
    public void HeightDraggedTo_IsAHeightOnlyWhereTheDragChangedIt(double room, int? saved, double pulledUp, int? expected)
    {
        double from = PanelLayout.OpenSettingsHeight(room, saved);
        // As the edge's drag sets it: what is asked for, fitted.
        double to = PanelLayout.ClampSettingsHeight((int)Math.Round(from + pulledUp), room);
        Assert.Equal(expected, PanelLayout.HeightDraggedTo(from, to));
    }

    [Fact]
    public void NoCaptionButtonsReserveNothing()
    {
        Assert.Equal((0.0, 0.0), PanelLayout.CaptionReserve(right: true, 0, 48, 0));
        Assert.Equal((0.0, 0.0), PanelLayout.CaptionReserve(right: true, 40, 48, 0));
        Assert.Equal((0.0, 0.0), PanelLayout.CaptionReserve(right: false, double.NaN, 48, 0));
        Assert.Equal((90.0, 90.0), PanelLayout.CaptionReserve(right: true, 138, 48, double.NaN));
    }
}
