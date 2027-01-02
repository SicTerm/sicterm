using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class KeyboardMovesTests
{
    private readonly KeyboardMoves _moves = new();
    private readonly HashSet<object> _gone = [];
    private readonly object _row = new(), _search = new(), _dialog = new(), _menu = new(), _terminal = new();

    private void Move(object? from, object? to, bool inPopup = false, bool takes = true) => _moves.Moved(from, to, inPopup, takes, control => !_gone.Contains(control));

    [Fact]
    public void AMoveToAControlThatKeepsTheKeyboardIsOneOfTheUsers()
    {
        Move(null, _row);
        Move(_row, _search);
        Assert.Equal(2, _moves.Count);
        // A terminal is a pane's, and which pane is the active one says enough.
        Move(_search, _terminal, takes: false);
        Assert.Equal(2, _moves.Count);
        // Back again is another.
        Move(_terminal, _search);
        Assert.Equal(3, _moves.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMenuOrADialogThatGivesTheKeyboardBackIsNoMove(bool throughNothing)
    {
        Move(null, _row);
        var asked = _moves.Count;
        Move(_row, _menu, inPopup: true);
        Move(_menu, _dialog, inPopup: true);
        if (throughNothing) Move(_dialog, null);
        Move(throughNothing ? null : _dialog, _row);
        Assert.Equal(asked, _moves.Count);
    }

    [Fact]
    public void AMenuThatLeadsToAnotherControlIsAMove()
    {
        Move(null, _row);
        var asked = _moves.Count;
        Move(_row, _menu, inPopup: true);
        // Rename tab, on the tab's menu, opens a name box.
        Move(_menu, _search);
        Assert.Equal(asked + 1, _moves.Count);
    }

    [Fact]
    public void ADialogWhoseControlIsGoneGivesTheKeyboardToAnotherAndThatIsNoMove()
    {
        Move(null, _row);
        var asked = _moves.Count;
        Move(_row, _dialog, inPopup: true);
        _gone.Add(_row);
        Move(_dialog, _search);
        Assert.Equal(asked, _moves.Count);
        // From there the user goes on as ever.
        Move(_search, _terminal, takes: false);
        Move(_terminal, _search);
        Assert.Equal(asked + 1, _moves.Count);
    }

    [Fact]
    public void AControlThatGoesPassesTheKeyboardOnAndThatIsNoMove()
    {
        Move(null, _row);
        var asked = _moves.Count;
        _gone.Add(_row);
        Move(_row, _search);
        Assert.Equal(asked, _moves.Count);
    }

    [Fact]
    public void AWindowThatGetsTheInputBackGivesItToWhatHadItAndThatIsNoMove()
    {
        Move(null, _row);
        var asked = _moves.Count;
        Move(_row, null);
        Move(null, _row);
        Assert.Equal(asked, _moves.Count);
        // A press on another control brings the window the input too.
        Move(_row, null);
        Move(null, _search);
        Assert.Equal(asked + 1, _moves.Count);
    }

    /// <summary>A double-click in a list: the pane's tab takes the keyboard as it opens, and the row once more as the press ends.</summary>
    [Fact]
    public void TheRowAStartWasAskedFromMayTakeTheKeyboardOnceMore()
    {
        Move(null, _row);
        var asked = _moves.Count;
        using var ask = _moves.AskedFrom(_row);
        Move(_row, _terminal, takes: false);
        Move(_terminal, _row);
        Assert.Equal(asked, _moves.Count);
        // Once, and nothing else.
        Move(_row, _terminal, takes: false);
        Move(_terminal, _row);
        Assert.Equal(asked + 1, _moves.Count);
    }

    [Fact]
    public void WhereTheUserGoesRightAfterAskingCounts()
    {
        Move(null, _row);
        var asked = _moves.Count;
        using var ask = _moves.AskedFrom(_row);
        // With the press that asked still down, too.
        Move(_row, _search);
        Assert.Equal(asked + 1, _moves.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnotherPressOrTheEndOfTheStartEndsWhatTheRowMayDo(bool pressed)
    {
        Move(null, _row);
        var asked = _moves.Count;
        var ask = _moves.AskedFrom(_row);
        Move(_row, _terminal, takes: false);
        if (pressed) _moves.Pressed(); else ask.Dispose();
        Move(_terminal, _row);
        Assert.Equal(asked + 1, _moves.Count);
    }

    [Fact]
    public void AStartThatIsOverLeavesTheNextOneAlone()
    {
        Move(null, _search);
        var first = _moves.AskedFrom(_search);
        Move(_search, _row);
        var asked = _moves.Count;
        using var next = _moves.AskedFrom(_row);
        first.Dispose();
        Move(_row, _terminal, takes: false);
        Move(_terminal, _row);
        Assert.Equal(asked, _moves.Count);
    }

    [Fact]
    public void AControlUsedWhereTheKeyboardFellCounts()
    {
        _moves.Used();
        Assert.Equal(1, _moves.Count);
    }
}
