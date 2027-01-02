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
        InOrder(Method("SessionPane.cs", "internal async Task StartAsync("), "var since = KeyboardTakes?.Invoke() ?? 0;", "if (!_keepsForStart && takeKeyboard && HoldsKeys()) HoldKeyboard();", "await view.StartAsync(", "if (KeyboardWaits) FocusInput();",
            "else if (takeKeyboard && shown && IsSubAgent?.Invoke(this) != true && !UserWentElsewhere(since, startedAlone: !origin.Together)) await _views.FocusInputAsync();");
        Assert.Contains("!HoldsKeys() && !KeyboardWaits && KeyboardWait.WentElsewhere(since, KeyboardTakes?.Invoke() ?? 0, IsInAnotherPane?.Invoke(this, startedAlone) == true);", Source("SessionPane.cs"));
        Assert.Contains("pane.IsInAnotherPane = UserIsInAnotherPane;", Source("MainWindow.Sessions.cs"));
        // The row that is given back what it had as its list is built anew is nowhere the user went.
        Assert.Contains("var takes = _keyboardTakes;\n        stop.Row?.Focus(FocusState.Keyboard);\n        _keyboardTakes = takes;", Source("MainWindow.Workspaces.cs"));
        // Only the active pane of the tab shown; one started alone has it also where the button's going moved it on.
        Assert.Contains("host != SelectedHost || _activePane != pane && !(startedAlone && _activePane is { FocusedByStart: true, Chosen: false });", Source("MainWindow.Focus.cs"));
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
        // One dropped on a pane that is not the active one makes it so first.
        InOrder(Method("SessionPane.cs", "internal async Task StartAsync("), "view.Dropped += async dropped =>", "Selected?.Invoke(this, true);", "await PasteTextAsync(dropped, dropped: true);");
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
        InOrder(Method("SessionPane.cs", "internal async Task StartAsync("), "view.BrowserBack += FocusWhenLoaded;", "view.BrowserLeaving += () => { if (!Its()) return; FocusInput(named: true); if (FocusWanted) HoldKeyboard(); };");
        Assert.Contains("_keyboardWait.Ask(waits: !IsLoaded || !_views.InputLoaded, named,", Method("SessionPane.cs", "internal void FocusInput(bool named = false)"));
        Assert.Contains("_activePane?.CancelFocus();", Method("MainWindow.Focus.cs", "private void SetActivePane("));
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
