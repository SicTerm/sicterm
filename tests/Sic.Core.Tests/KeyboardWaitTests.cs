using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class KeyboardWaitTests
{
    [Fact]
    public void APaneNamedTakesTheKeyboardFromWhatHadItThen()
    {
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: true, takes: 4);
        Assert.True(wait.Wanted);
        Assert.False(wait.GivesWay(takes: 4, heldElsewhere: true));
    }

    [Fact]
    public void APaneNamedGivesWayOnceTheKeyboardHasGoneAwayAndComeBack()
    {
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: true, takes: 4);
        // The control it was named from has the keyboard again, as when it was named.
        Assert.True(wait.GivesWay(takes: 6, heldElsewhere: true));
    }

    [Fact]
    public void APaneNamedGivesWayToAFindBoxOrANoticeInAPane()
    {
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: true, takes: 4);
        // Either is in a pane, so nothing outside the panes has the keyboard.
        Assert.True(wait.GivesWay(takes: 5, heldElsewhere: false));
    }

    [Fact]
    public void AskedForAgainAPaneNamedStillGivesWayToWhatCameBetween()
    {
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: true, takes: 4);
        wait.Ask(waits: true, named: false, takes: 5);
        Assert.True(wait.GivesWay(takes: 5, heldElsewhere: false));
        // Named again, it is the latest the user did.
        wait.Ask(waits: true, named: true, takes: 5);
        Assert.False(wait.GivesWay(takes: 5, heldElsewhere: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APaneNotNamedGivesWayToWhatHasTheKeyboardOutsideThePanes(bool heldElsewhere)
    {
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: false, takes: 4);
        Assert.Equal(heldElsewhere, wait.GivesWay(takes: 4, heldElsewhere));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GivenOrCancelledNothingOfTheWaitIsLeft(bool cancelled)
    {
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: true, takes: 4);
        if (cancelled) wait.Cancel(); else wait.Ask(waits: false, named: false, takes: 4);
        Assert.False(wait.Wanted);
        wait.Ask(waits: true, named: false, takes: 4);
        Assert.True(wait.GivesWay(takes: 4, heldElsewhere: true));
    }
}
