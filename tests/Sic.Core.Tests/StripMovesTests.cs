using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class StripMovesTests
{
    private readonly object _firstStop = new(), _tab = new(), _other = new(), _terminal = new();
    private readonly StripMoves _moves = new();

    // To the selected tab, or to what is no tab; and along the strip to another tab, as only the user moves it.
    private bool FromPane(object? to) => _moves.Moved(_terminal, fromStrip: false, to, toOtherTab: false);
    private bool FromNothing(object to, bool toOtherTab = false) => _moves.Moved(null, fromStrip: false, to, toOtherTab);
    private bool FromStrip(object from, object? to, bool toOtherTab = false) => _moves.Moved(from, fromStrip: true, to, toOtherTab);

    [Fact]
    public void AnArrowKeyOnTheStripBringsItToTheTab()
    {
        Assert.True(FromStrip(_other, _tab, toOtherTab: true));
        _moves.EndPass();
        Assert.True(_moves.Brought(_tab));
        Assert.False(_moves.Brought(_other));
        Assert.False(_moves.Brought(null));
    }

    [Fact]
    public void ThePassInWhichThePaneLeftPutItThere()
    {
        Assert.True(FromPane(null));
        Assert.False(FromNothing(_firstStop));
        Assert.False(FromStrip(_firstStop, _tab));
        Assert.False(_moves.Brought(_tab));
        _moves.EndPass();
        Assert.False(_moves.Brought(_tab));
    }

    // The strip's first stop may be a tab too, and not the selected one.
    [Fact]
    public void ATabTheKeyboardFellOnWasNotBroughtItFromTheStrip()
    {
        FromPane(null);
        FromNothing(_other, toOtherTab: true);
        Assert.False(_moves.Brought(_other));
        FromStrip(_other, _tab);
        Assert.False(_moves.Brought(_tab));
    }

    [Fact]
    public void AnArrowKeyAfterThatPassIsAMoveOfItsOwn()
    {
        FromPane(_firstStop);
        FromStrip(_firstStop, _tab);
        _moves.EndPass();
        Assert.True(FromStrip(_tab, _other, toOtherTab: true));
        Assert.True(_moves.Brought(_other));
    }

    // Tab onto the strip, Right to the next tab before that pass is over, and Space there.
    [Fact]
    public void AnArrowKeyInThePassThatReachedTheStripBringsItToTheTab()
    {
        Assert.True(FromPane(_tab));
        Assert.False(FromStrip(_tab, _other, toOtherTab: true));
        Assert.True(_moves.Brought(_other));
        _moves.EndPass();
        Assert.True(_moves.Brought(_other));
    }

    // The tab gone back to before the pass is over in which the keyboard went from the strip into the first one.
    [Fact]
    public void ATabGoneBackToInTheSamePassWasNotBroughtItFromTheStrip()
    {
        FromStrip(_other, _terminal);
        FromPane(null);
        FromNothing(_firstStop);
        FromStrip(_firstStop, _tab);
        Assert.False(_moves.Brought(_tab));
    }

    // Another window has the input: the tab has the keyboard, and no move was told of since it left the strip for a pane.
    [Fact]
    public void ATabGivenItByAMoveNobodyWasToldOfWasNotBroughtItFromTheStrip()
    {
        FromStrip(_other, _terminal);
        _moves.EndPass();
        Assert.False(_moves.Brought(_tab));
        // Nor as the window gets the input back.
        FromStrip(_tab, null);
        FromNothing(_tab);
        Assert.False(_moves.Brought(_tab));
    }

    // An arrow key reached a tab that is not selected; the window loses the input and gets it back; and Space there.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWindowThatGetsTheInputBackLeavesItAsItWasBrought(bool inOnePass)
    {
        FromStrip(_tab, _other, toOtherTab: true);
        if (!inOnePass) _moves.EndPass();
        FromStrip(_other, null);
        Assert.False(_moves.Brought(_other));
        if (!inOnePass) _moves.EndPass();
        FromNothing(_other, toOtherTab: true);
        Assert.True(_moves.Brought(_other));
    }

    [Fact]
    public void AWindowThatGetsTheInputBackBringsNothingFromTheStripByItself()
    {
        FromPane(_tab);
        _moves.EndPass();
        FromStrip(_tab, null);
        _moves.EndPass();
        FromNothing(_tab);
        Assert.False(_moves.Brought(_tab));
        // Back on another control than the one that had it.
        FromStrip(_tab, _other, toOtherTab: true);
        FromStrip(_other, null);
        FromNothing(_tab);
        Assert.False(_moves.Brought(_tab));
    }
}
