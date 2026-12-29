using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class KeyboardFallTests
{
    private readonly object _first = new(), _search = new();

    private KeyboardFall After(object? from, object? to, bool programmatic = true)
    {
        var fall = new KeyboardFall();
        fall.Moved(from, to, programmatic, stop => ReferenceEquals(stop, _first));
        return fall;
    }

    [Fact]
    public void FromNothingToAnEndStopItFell() => Assert.True(After(null, _first).IsOn(_first));

    [Fact]
    public void AKeyOrAPressPutItThere() => Assert.False(After(null, _first, programmatic: false).IsOn(_first));

    [Fact]
    public void FromAnotherControlItWasGiven() => Assert.False(After(_search, _first).IsOn(_first));

    [Fact]
    public void AnyOtherControlWasGivenIt() => Assert.False(After(null, _search).IsOn(_search));

    [Fact]
    public void GoneAwayAndGivenBackItIsNoLongerWhereItFell()
    {
        var fall = After(null, _first);
        fall.Moved(_first, _search, programmatic: true, _ => false);
        Assert.False(fall.IsOn(_first));
        fall.Moved(_search, _first, programmatic: true, _ => true);
        Assert.False(fall.IsOn(_first));
    }

    [Fact]
    public void NothingFocusedIsNoFall()
    {
        var fall = After(null, null);
        Assert.False(fall.IsOn(null));
        fall.Moved(null, _first, programmatic: true, _ => true);
        fall.Moved(_first, null, programmatic: true, _ => true);
        // What it fell on may keep it, as the window loses the input; nothing focused is still no fall.
        Assert.False(fall.IsOn(null));
    }

    [Fact]
    public void ATabThatClosesTakesItsPanesAwayThoughNoneIsShown()
    {
        object tab = new(), other = new();
        // The closing tab is no longer listed and none is selected yet: null and null, which is no tab shown.
        Assert.True(KeyboardFall.Leaves(null, null));
        Assert.True(KeyboardFall.Leaves(null, other));
        Assert.True(KeyboardFall.Leaves(tab, null));
        Assert.True(KeyboardFall.Leaves(tab, other));
        Assert.False(KeyboardFall.Leaves(tab, tab));
    }

    // The button no longer leads up to its pane as its tab leaves the window.
    [Fact]
    public void ThePaneOfWhatHasTheKeyboardIsKnownFromWhenItWasGivenIt()
    {
        object button = new(), pane = new();
        var fall = new KeyboardFall();
        Assert.Null(fall.PaneOf(button));
        fall.Given(button, pane);
        // The window losing the input gives it to nothing, so the button is still what has it.
        fall.Moved(button, null, programmatic: false, _ => false);
        Assert.Same(pane, fall.PaneOf(button));
        Assert.Null(fall.PaneOf(_search));
        Assert.Null(fall.PaneOf(null));
        fall.Given(_search, null);
        Assert.Null(fall.PaneOf(button));
        Assert.Null(fall.PaneOf(_search));
    }

    // A placeholder's button had the keyboard, given it as by a key, as its tab closed: WinUI passes it on in that state, to the next stop
    // (the status bar's, say) and not an end of the window's.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PassedOnFromAButtonLeavingWithItsTabItFell(bool programmatic)
    {
        var button = new object();
        var fall = new KeyboardFall();
        fall.Moved(button, _search, programmatic, _ => false, leaving: true);
        Assert.True(fall.IsOn(_search));
        // The running terminal of the tab shown next, still loading, has the keyboard as it loads.
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: false, takes: 4);
        Assert.False(wait.GivesWay(takes: 4, heldElsewhere: !fall.IsOn(_search)));
    }

    [Fact]
    public void PassedOnThroughAnotherButtonOfTheTabItFellOnTheLast()
    {
        object start = new(), read = new();
        var fall = new KeyboardFall();
        fall.Moved(start, read, programmatic: false, _ => false, leaving: true);
        fall.Moved(read, _first, programmatic: false, _ => true, leaving: true);
        Assert.False(fall.IsOn(read));
        Assert.True(fall.IsOn(_first));
    }

    [Fact]
    public void MovedOrPressedAfterATabClosedItIsNoLongerWhereItFell()
    {
        var fall = new KeyboardFall();
        fall.Moved(new object(), _search, programmatic: false, _ => false, leaving: true);
        fall.Moved(_search, _first, programmatic: false, _ => true);
        Assert.False(fall.IsOn(_search));
        Assert.False(fall.IsOn(_first));

        fall.Moved(new object(), _search, programmatic: false, _ => false, leaving: true);
        Assert.True(fall.Used(_search));
        Assert.False(fall.IsOn(_search));
    }

    [Fact]
    public void FromAButtonOfTheTabShownItWasGiven()
    {
        var fall = new KeyboardFall();
        fall.Moved(new object(), _search, programmatic: true, _ => true, leaving: false);
        Assert.False(fall.IsOn(_search));
    }

    // As MainWindow.Focus.cs puts the two together for a pane that waits to load while the keyboard is on the window's first stop.
    private bool GivesWay(KeyboardWait wait, KeyboardFall fall, long takes) => wait.GivesWay(takes, heldElsewhere: !fall.IsOn(_first));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PressedWhereItFellItIsKeptFromAPaneStillLoading(bool named)
    {
        var takes = 4L;
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named, takes);
        var fall = After(null, _first);
        Assert.False(GivesWay(wait, fall, takes));
        // The same control has it before and after, so no move is reported: the press alone tells.
        if (fall.Used(_first)) takes++;
        Assert.False(fall.IsOn(_first));
        Assert.True(GivesWay(wait, fall, takes));
    }

    [Fact]
    public void OnlyTheFirstUseWhereItFellCounts()
    {
        var fall = After(null, _first);
        Assert.False(fall.Used(_search));
        Assert.False(fall.Used(null));
        Assert.True(fall.IsOn(_first));
        Assert.True(fall.Used(_first));
        Assert.False(fall.Used(_first));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheWindowLosingTheInputLeavesItWhereItFell(bool back)
    {
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: false, takes: 4);
        var fall = After(null, _first);
        // Reported as a move to nothing, though the control keeps the keyboard; then, as the window comes back, as one from nothing.
        fall.Moved(_first, null, programmatic: false, _ => false);
        if (back) fall.Moved(null, _first, programmatic: true, _ => true);
        Assert.True(fall.IsOn(_first));
        Assert.False(GivesWay(wait, fall, takes: 4));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GivenOnPurposeItIsNoFallAsTheWindowComesBack(bool used)
    {
        var fall = After(used ? null : _search, _first);
        if (used) fall.Used(_first);
        fall.Moved(_first, null, programmatic: false, _ => false);
        fall.Moved(null, _first, programmatic: true, _ => true);
        Assert.False(fall.IsOn(_first));
    }

    [Fact]
    public void PressedAsTheWindowComesBackItIsNoLongerWhereItFell()
    {
        var fall = After(null, _first);
        fall.Moved(_first, null, programmatic: false, _ => false);
        fall.Moved(null, _first, programmatic: false, _ => true);
        Assert.False(fall.IsOn(_first));
    }

    [Fact]
    public void MovedOnWhileTheWindowIsAwayItIsNoLongerWhereItFell()
    {
        var fall = After(null, _first);
        fall.Moved(_first, null, programmatic: false, _ => false);
        fall.Moved(_first, _search, programmatic: true, _ => false);
        Assert.False(fall.IsOn(_first));
        Assert.False(fall.IsOn(_search));
    }
}
