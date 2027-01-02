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
    [InlineData(4, false, false)]
    [InlineData(5, false, true)]
    [InlineData(4, true, true)]
    [InlineData(6, true, true)]
    public void TheUserWentElsewhereWhereSomethingWasGivenTheKeyboardOrAnotherPaneIsTheActiveOne(long takes, bool inAnotherPane, bool went) =>
        Assert.Equal(went, KeyboardWait.WentElsewhere(since: 4, takes, inAnotherPane));

    /// <summary>The opacity changes, and the keyboard goes back to the terminal that had it once its browser is there, but not out of another pane's the user has entered by then, which is no take.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AKeyboardThatOnlyGoesBackIsLeftInAPaneTheUserEnteredMeanwhile(bool entered)
    {
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: true, takes: 4, returns: true);
        Assert.Equal(entered, wait.GivesWay(takes: 4, heldElsewhere: false, inAnotherPane: entered));
    }

    [Fact]
    public void APaneTheUserGoesToTakesTheKeyboardFromTheOneTheyComeFrom()
    {
        var wait = new KeyboardWait();
        wait.Ask(waits: true, named: true, takes: 4);
        Assert.False(wait.GivesWay(takes: 4, heldElsewhere: false, inAnotherPane: true));
        // Entered another while it was to go back, and came back to this one with Alt+Arrow, which names no pane here.
        wait.Ask(waits: true, named: true, takes: 4, returns: true);
        wait.Ask(waits: true, named: false, takes: 4);
        Assert.False(wait.GivesWay(takes: 4, heldElsewhere: false, inAnotherPane: true));
        // Nothing of a return is left once it was cancelled.
        wait.Ask(waits: true, named: true, takes: 4, returns: true);
        wait.Cancel();
        wait.Ask(waits: true, named: false, takes: 4);
        Assert.False(wait.GivesWay(takes: 4, heldElsewhere: false, inAnotherPane: true));
    }

    /// <summary>By the source alone, as where the focus is only a window shows: it is looked at as the browser is back, in a terminal or a placeholder, or held by the pane itself.</summary>
    [Fact]
    public void TheSourceLooksForTheKeyboardInAnotherPaneBeforeItGoesBack()
    {
        InOrder(Method("SessionPane.cs", "private void FocusWhenLoaded("), "DispatcherQueue.TryEnqueue(", "KeyboardInAnotherPane?.Invoke(this) == true)) { CancelFocus(); return; }", "FocusInput();");
        Assert.Contains("pane.KeyboardInAnotherPane = KeyboardIsInAnotherPane;", Source("MainWindow.Sessions.cs"));
        InOrder(Source("MainWindow.Focus.cs"), "private bool KeyboardIsInAnotherPane(SessionPane pane) =>", "FocusManager.GetFocusedElement(root)", "holder != pane && (ReferenceEquals(holder, focused) || holder.SendsKeysFrom(focused));");
        Assert.Equal(1, Source("SessionPane.cs").Split("returns: true").Length - 1);
    }

    private static string Source(string file) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");

    private static string Method(string file, string signature)
    {
        var source = Source(file);
        var at = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(at >= 0, signature);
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

    /// <summary>By the source alone, as where the keyboard is only a window shows: a pane that has started takes it only from nothing, or where the user still is.</summary>
    [Fact]
    public void TheSourceLeavesTheKeyboardWhereTheUserWentWhileAPaneStarted()
    {
        InOrder(Method("SessionPane.cs", "internal async Task StartAsync("), "if (unasked) AskStart(KeyboardMoves?.Invoke() ?? 0);", "if (!_keepsForStart && takeKeyboard && HoldsKeys()) HoldKeyboard();", "await view.StartAsync(", "if (KeyboardWaits) FocusInput();",
            "else if (takeKeyboard && shown && IsSubAgent?.Invoke(this) != true && !UserWentSinceAsked(startedAlone: !origin.Together))",
            "if (KeyboardInPopup?.Invoke() == true) _ = TakeKeyboardAfterPopupAsync(view,", "else await ReturnKeyboardAsync(view);");
        // One that holds the keyboard since a close, and is started with others, holds it on.
        Assert.DoesNotContain("_views.FocusInputAsync()", Method("SessionPane.cs", "internal async Task StartAsync("));
        Assert.Contains("!HoldsKeys() && !KeyboardWaits && KeyboardWait.WentElsewhere(since, KeyboardTakes?.Invoke() ?? 0, IsInAnotherPane?.Invoke(this, false) == true);", Source("SessionPane.cs"));
        Assert.Contains("pane.IsInAnotherPane = UserIsInAnotherPane;", Source("MainWindow.Sessions.cs"));
        // The row that is given back what it had as its list is built anew is nowhere the user went.
        Assert.Contains("GiveBack(stop.Row, FocusState.Keyboard);", Source("MainWindow.Workspaces.cs"));
        Assert.Contains("GiveBack(chip, wanted.State);", Source("MainWindow.TeamSpine.cs"));
        // Only the active pane of the tab shown; one started alone has it also where the button's going moved it on.
        Assert.Contains("host != SelectedHost || _activePane != pane && !(startedAlone && _activePane is { FocusedByStart: true, Chosen: false });", Source("MainWindow.Focus.cs"));
    }

    /// <summary>
    /// By the source alone, as above: what comes before the terminal starts, as the connection of a distribution, can take seconds, and where the user went in that time counts too.
    /// </summary>
    [Fact]
    public void TheSourceCountsFromWhenAStartWasAskedFor()
    {
        const string now = "AskStart(_keyboardMoves.Count)";
        // Every way to start one pane again comes through one of these, and each notes the count before it waits for anything.
        foreach (var signature in new[] { "private async Task<bool> ResumePaneAsync(", "private async Task StartNewHereAsync(" })
        {
            var body = Method("MainWindow.Start.cs", signature);
            Assert.InRange(body.IndexOf("pane.AskStart(", StringComparison.Ordinal), 0, body.IndexOf("await ", StringComparison.Ordinal));
            Assert.Contains("finally { pane.EndAsk(); }", body);
        }
        Assert.Contains("pane.AskStart(asked ?? _keyboardMoves.Count);", Method("MainWindow.Start.cs", "private async Task<bool> ResumePaneAsync("));
        Assert.Contains("pane." + now, Method("MainWindow.Start.cs", "private async Task StartNewHereAsync("));
        // The count never changes later: only the row of a double-click may take the keyboard once more, as its press ends and for as long as its start is under way.
        Assert.DoesNotContain("SettleAsk", Source("MainWindow.Start.cs") + Source("SessionPane.cs"));
        Assert.Equal(2, Source("MainWindow.Catalog.cs").Split("row.DoubleTapped += async (_, _) => { using var ask = _keyboardMoves.AskedFrom(row); await Resume").Length - 1);
        Assert.Equal(2, Method("MainWindow.Focus.cs", "private void WatchKeyboardUse(").Split("_keyboardMoves.Pressed();").Length - 1);
        // A new session's pane is made only once its folder answered and the plugin's turn came.
        InOrder(Method("MainWindow.Start.cs", "private async Task<SessionPane?> StartNewAsync("), "var asked = _keyboardMoves.Count;", "await FolderFinder.FindAsync(", "await AgyStartTurnAsync(", "pane.AskStart(asked);", "SetActivePane(pane);", "pane.StartAsync(");
        // A split asked for in the tab shown leaves the user in the pane of it they went to meanwhile, and not in the one the keyboard went on to by itself.
        InOrder(Method("MainWindow.Start.cs", "private async Task<SessionPane?> StartNewAsync("), "var from = _activePane;", "await FolderFinder.FindAsync(", "await AgyStartTurnAsync(", "went = WentToAnotherPane(into, from, target.Pane);", "pane = AddPane(", "if (!went) SetActivePane(pane);");
        Assert.Contains("SelectedHost == into && from is not null && into.Panes.Contains(from) && _activePane is { } now && now != from && now != split && now is not { FocusedByStart: true, Chosen: false };", Source("MainWindow.Start.cs"));
        // Of several, each has the count of when all were asked for.
        InOrder(Method("MainWindow.ResumeAll.cs", "private async Task<bool> ResumeAllOnceAsync("), "var asked = _keyboardMoves.Count;", "await ", "ResumePaneAsync(pane, request, failure => failures.Add(Where(host, pane, failure)), asked: asked)");
        // A pane another start was quicker to run is given the keyboard only where the user still is, as is one of several that the user started before its turn came.
        InOrder(Method("MainWindow.Start.cs", "private async Task<bool> StartPaneAsync("), "var ran = pane.IsRunning;", "await AgyStartTurnAsync(", "if (StartTakesKeyboard(pane, request) && (ran && !request.Together || !pane.UserWentSinceAsked(startedAlone: !request.Together))) await ReturnKeyboardToAsync(");
    }

    /// <summary>By the source alone, as above: what SicTerm does with the keyboard meanwhile is no move of the user's (KeyboardMoves), and a menu or a dialog still open at the end keeps it.</summary>
    [Fact]
    public void TheSourceTellsTheUsersMovesFromSicTermsOwnDuringAStart()
    {
        InOrder(Method("MainWindow.Focus.cs", "private void FocusMoving("), "var takes = !_givingBack && TakesKeyboard(", "_keyboardMoves.Moved(", "InPopup(", "takes", "InWindow");
        // A control that is hidden, as a page's button once its session opened, passes it on as one taken out does.
        Assert.Contains("at is not (null or UIElement { Visibility: Visibility.Collapsed })", Method("MainWindow.Focus.cs", "private bool InWindow("));
        Assert.Contains("_keyboardMoves.Used();", Method("MainWindow.Focus.cs", "private void KeyboardUsed("));
        Assert.Contains("!HoldsKeys() && !KeyboardWaits && KeyboardWait.WentElsewhere(asked, KeyboardMoves?.Invoke() ?? 0, IsInAnotherPane?.Invoke(this, startedAlone) == true);", Source("SessionPane.cs"));
        Assert.Contains("pane.KeyboardMoves = () => _keyboardMoves.Count;", Source("MainWindow.Sessions.cs"));
        Assert.Contains("pane.KeyboardInPopup = KeyboardInPopup;", Source("MainWindow.Sessions.cs"));
        InOrder(Method("SessionPane.cs", "private async Task TakeKeyboardAfterPopupAsync("), "while (KeyboardInPopup?.Invoke() == true", "!WentSince(asked, startedAlone)) FocusInput();");
    }

    /// <summary>By the source alone, as above: the text goes to the pane it was asked for, and the keyboard back to it only where the user has not gone elsewhere while the clipboard was read.</summary>
    [Fact]
    public void TheSourceLeavesTheKeyboardWhereTheUserWentDuringAPaste()
    {
        InOrder(Method("SessionPane.cs", "private async Task<bool> PasteFromClipboardAsync("), "var since = KeyboardTakes?.Invoke() ?? 0;", "await PasteTarget.ReadAsync(", "if (!UserWentElsewhere(since)) await ReturnKeyboardAsync(terminal);", "await PasteTextAsync(text, asked: since);");
        var paste = Method("SessionPane.cs", "internal async Task PasteTextAsync(");
        InOrder(paste, "var since = asked ?? KeyboardTakes?.Invoke() ?? 0;", "var went = UserWentElsewhere(since);", "await _confirmPaste(", "if (!went) since = KeyboardTakes?.Invoke() ?? 0;", "await terminal.PasteAsync(paste, dropped);",
            "if (ReferenceEquals(Terminal, terminal) && !UserWentElsewhere(since)) await ReturnKeyboardAsync(terminal);");
        Assert.Equal(1, paste.Split("ReturnKeyboardAsync(").Length - 1);
    }

    /// <summary>By the source alone, as above: a pane that files were dropped on is the active one from the drop on, not from when Windows has handed them over, which can take a while.</summary>
    [Fact]
    public void TheSourceMakesAPaneTheActiveOneAsADropIsMade()
    {
        // The Windows handler, before it asks for anything, and the page's message, before its files' paths are looked at.
        InOrder(Method("TerminalView.cs", "internal async Task OnDropAsync("), "if (_covered) return;", "var asked = DropMade?.Invoke() ?? 0;", "await data.GetStorageItemsAsync()", "await data.GetTextAsync()", ", asked);");
        var message = Source("TerminalView.cs");
        message = message[message.IndexOf("case \"drop\" when IsRunning:", StringComparison.Ordinal)..];
        InOrder(message[..message.IndexOf("break;", StringComparison.Ordinal)], "var asked = DropMade?.Invoke() ?? 0;", "PasteDrop(", "file.Path", ", asked);");
        var start = Method("SessionPane.cs", "internal async Task StartAsync(");
        InOrder(start, "view.DropMade = () =>", "Chosen = true;", "Selected?.Invoke(this, true);", "FocusInput();", "return KeyboardTakes?.Invoke() ?? 0;", "view.Dropped += async (dropped, asked) =>", "await PasteTextAsync(dropped, dropped: true, asked: asked);");
        // Once the files are there, the pane is not made the active one again.
        var handed = start[start.IndexOf("view.Dropped += ", StringComparison.Ordinal)..];
        handed = handed[..handed.IndexOf("};", StringComparison.Ordinal)];
        Assert.DoesNotContain("Selected", handed);
        Assert.DoesNotContain("Chosen", handed);
    }

    /// <summary>
    /// By the source alone, as above: a browser that has the keyboard as it is taken out has it back once it has loaded, as a pane the user named has (KeyboardWait), unless something
    /// was given it or another pane is the active one since.
    /// </summary>
    [Fact]
    public void TheSourceGivesTheBrowserBackTheKeyboardItHadAsItWasTakenOut()
    {
        InOrder(Method("TerminalView.cs", "private void SetBackgroundOpacity("), "_browserAway = true;", "_browserAway = false; BrowserBack?.Invoke(", "if (HasFocus) BrowserLeaving?.Invoke();", "Children.RemoveAt(index);", "Children.Insert(index, _webView);");
        Assert.Contains("PaneLayer.Terminal => Terminal!.InputLoaded,", Source(Path.Combine("Sessions", "PaneViewHost.cs")));
        InOrder(Method("SessionPane.cs", "internal async Task StartAsync("), "view.BrowserBack += FocusWhenLoaded;", "view.BrowserLeaving += () => { if (Its()) KeepForBrowser(); };");
        // It names no pane and asks for none: a hold made just before stands, and a pane that is left or closes waits for nothing.
        var keep = Method("SessionPane.cs", "private void KeepForBrowser()");
        InOrder(keep, "if (CloseDecided?.Invoke(this) == true || KeyboardGoesOn?.Invoke(this) == true) return;", "if (IsInAnotherPane?.Invoke(this, false) == true) { Choice.Return(); _keyboardReturns = true; }", "_keyboardWait.Ask(waits: true, named: true, KeyboardTakes?.Invoke() ?? 0, returns: true);", "HoldKeyboard();");
        Assert.DoesNotContain("FocusInput(", keep);
        Assert.DoesNotContain("Handover", keep);
        Assert.Contains("_keyboardWait.Ask(waits: !IsLoaded || !_views.InputLoaded, named,", Method("SessionPane.cs", "internal void FocusInput(bool named = false)"));
        Assert.Contains("_activePane?.CancelFocus();", Method("MainWindow.Focus.cs", "private void SetActivePane("));
    }

    /// <summary>After a press on another pane's header that pane is the active one, and the keyboard stays where it was: so it does over a change of opacity. The zoom, or a pane that waits for it, takes it along.</summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void ABrowserTakenOutLosesTheKeyboardOnlyToAPaneThatIsGivenIt(bool anotherIsActive, bool onItsWay, bool goesOn) =>
        Assert.Equal(goesOn, KeyboardWait.GoesOn(anotherIsActive, onItsWay));

    /// <summary>By the source alone, as above: the pane hears of the focus later than it was given, and takes that one time for SicTerm's own, so that the pane that was the active one waits on where it did.</summary>
    [Fact]
    public void TheSourceTakesTheKeyboardGivenBackForNoMoveOfTheUsers()
    {
        // Once, and not for a later focus where the pane no longer has this one.
        InOrder(Source("SessionPane.cs"), "GotFocus += (_, _) =>", "var returned = _keyboardReturns;", "_keyboardReturns = false;", "if (!HoldsFocus()) return;", "if (returned) KeyboardReturned?.Invoke(this);", "else Selected?.Invoke(this, !FocusedByStart);");
        Assert.Equal(1, Source("SessionPane.cs").Split("_keyboardReturns = true;").Length - 1);
        Assert.Contains("pane.KeyboardReturned += back => SetActivePane(back, moved: false, own: true);", Source("MainWindow.Sessions.cs"));
        Assert.Contains("left.Handover.Left(byUser: !own && _tabMoves == 0);", Method("MainWindow.Focus.cs", "private void SetActivePane("));
    }

    /// <summary>By the source alone, as above: what tells the zoom, and a pane that waits for the keyboard, from a pane that is only the active one.</summary>
    [Fact]
    public void TheSourceTellsWhereTheKeyboardGoesOnFromABrowserTakenOut()
    {
        Assert.Contains("pane.KeyboardGoesOn = KeyboardGoesOnFrom;", Source("MainWindow.Sessions.cs"));
        InOrder(Source("MainWindow.Focus.cs"), "private bool KeyboardGoesOnFrom(SessionPane pane) => HostOf(pane) is not { } host || host != SelectedHost", "|| KeyboardWait.GoesOn(anotherIsActive: _activePane != pane, onItsWay: _placingZoom || _activePane is { FocusWanted: true });");
        InOrder(Method("MainWindow.Zoom.cs", "private void ApplyZoom("), "_placingZoom = true;", "ApplyTerminalOpacity();", "finally { _placingZoom = false; }");
        // The wheel and the slider place no zoom.
        Assert.DoesNotContain("_placingZoom", Source("MainWindow.Opacity.cs"));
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
