using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class KeyboardHandoverTests
{
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public void OnlyAShellWaitsAndOnlyAfterACloseTheUserDidNotAskFor(bool byUser, bool shell, bool waits)
    {
        var handover = new KeyboardHandover();
        Assert.False(handover.Waits);
        handover.Brought(byUser, shell);
        Assert.Equal(waits, handover.Waits);
    }

    /// <summary>An Enter meant for the pane that went would allow what the agent asks; any other agent has the keyboard at once, as has one whose close the user asked for.</summary>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void AnAgentWaitsOnlyWhileItAsksForAPermission(bool byUser, bool asks, bool waits)
    {
        var handover = new KeyboardHandover();
        handover.Brought(byUser, shell: false, asks);
        Assert.Equal((waits, waits), (handover.Waits, handover.ForQuestion));
        Assert.Equal(waits, handover.Tell());
        Assert.Equal(waits, handover.Answered());
        Assert.Equal((false, false), (handover.Waits, handover.ForQuestion));
        Assert.False(handover.Answered());
    }

    [Fact]
    public void AShellWaitsOnWhateverIsAnswered()
    {
        var handover = new KeyboardHandover();
        handover.Brought(byUser: false, shell: true, asks: true);
        Assert.False(handover.ForQuestion);
        Assert.False(handover.Answered());
        Assert.True(handover.Waits);
    }

    [Theory]
    [InlineData("state=blocked:kind=permission", true)]
    [InlineData("state=blocked", true)]
    [InlineData("state=blocked:kind=question", false)]
    [InlineData("state=blocked:kind=auth", false)]
    [InlineData("state=working", false)]
    public void APermissionIsAskedForWhereTheAgentSaysSoOrDoesNotSayWhat(string report, bool asks)
    {
        var said = Sic.Core.Agents.ProgramStatus.Parse(report);
        Assert.NotNull(said);
        Assert.Equal(asks, Sic.Core.Terminals.PromptSnapshot.None.After(said).AsksPermission);
    }

    /// <summary>By the source alone, as below: what the agent asks is looked at as the keyboard comes and at each of its reports after, and the notice names what it is.</summary>
    [Fact]
    public void TheSourceHoldsTheKeyboardForAnAgentsQuestionAndPassesItOnAfterIt()
    {
        var focus = Source("MainWindow.Focus.cs");
        Assert.Contains("asks: AsksPermission(pane), startFailed, keptIt);", focus);
        Assert.Contains("pane.IsRunning && pane.Terminal?.Watch?.Prompt is { AsksPermission: true };", focus);
        Assert.Contains("if (pane.Handover.ForQuestion && !AsksPermission(pane) && pane.Handover.Answered() && pane.KeyboardWaits) pane.FocusInput();", focus);
        Assert.Contains("pane.PresenceChanged += PassKeyboardOnceAnswered;", Source("MainWindow.Sessions.cs"));
    }

    [Fact]
    public void ItLastsUntilTheUserEntersThePaneOrClosesOneThemselves()
    {
        var handover = new KeyboardHandover();
        handover.Brought(byUser: false, shell: true);
        handover.End();
        Assert.False(handover.Waits);
        handover.Brought(byUser: false, shell: true);
        handover.Brought(byUser: true, shell: true);
        Assert.False(handover.Waits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ItLastsWhereSicTermShowsAnotherTabAndEndsWhereTheUserGoesToOne(bool byUser)
    {
        var handover = new KeyboardHandover();
        handover.Brought(byUser: false, shell: true);
        Assert.True(handover.Tell());
        handover.Left(byUser);
        Assert.Equal(!byUser, handover.Waits);
        // It is the same wait, told of already.
        Assert.False(handover.Tell());
    }

    /// <summary>A wait kept over SicTerm's own moves is never one the user cannot end: choosing the pane or its tab does. One that a close has just brought is no kept one.</summary>
    [Theory]
    [InlineData(true, PaneTurn.Chosen, false)]
    [InlineData(true, PaneTurn.Passed, true)]
    [InlineData(true, PaneTurn.Pressed, true)]
    [InlineData(true, PaneTurn.Picked, true)]
    [InlineData(false, PaneTurn.Chosen, true)]
    public void AWaitKeptOverAMoveEndsWhereTheUserChoosesThePaneAgain(bool kept, PaneTurn by, bool waits)
    {
        var handover = new KeyboardHandover();
        handover.Brought(byUser: false, shell: true);
        handover.Left(byUser: false);
        if (!kept) handover.Brought(byUser: false, shell: true);
        // Shown again by SicTerm first, as a consolidation does, and left again.
        else { handover.Reached(PaneTurn.Passed); Assert.True(handover.Waits); handover.Left(byUser: false); }
        handover.Reached(by);
        Assert.Equal(waits, handover.Waits);
    }

    [Fact]
    public void AWaitThatEndedLeavesNothingKeptForTheNext()
    {
        var handover = new KeyboardHandover();
        handover.Brought(byUser: false, shell: true);
        handover.Left(byUser: false);
        handover.End();
        handover.Left(byUser: false);
        handover.Brought(byUser: false, shell: true);
        handover.Reached(PaneTurn.Chosen);
        Assert.True(handover.Waits);
    }

    /// <summary>
    /// A shell waits, and another tab is consolidated into its tab. A press on the shell's header makes it the active pane, and it is dragged out, or moved with its menu, into a tab of its own:
    /// it is given the keyboard there, and holds it, until the user enters it or leaves it and chooses it again.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWaitKeptOutlastsAPressOnTheHeaderAndTheMoveAfterIt(bool entered)
    {
        var handover = new KeyboardHandover();
        handover.Brought(byUser: false, shell: true);
        handover.Left(byUser: false);
        handover.Reached(PaneTurn.Pressed);
        Assert.True(handover.Waits);
        // The new tab is selected as tabs move, which the user did not choose, and the pane is made its active one.
        handover.Left(byUser: false);
        handover.Reached(PaneTurn.Chosen, movingTabs: true);
        handover.Reached(PaneTurn.Passed);
        Assert.True(handover.Waits);
        if (entered) handover.End();
        else { handover.Left(byUser: false); handover.Reached(PaneTurn.Chosen); }
        Assert.False(handover.Waits);
    }

    /// <summary>A folder's badge shows a tab, and with it the pane that was the active one there, before the one picked: neither was chosen. The tab chosen by name after that ends the wait.</summary>
    [Fact]
    public void AWaitKeptOutlastsAPaneThatSicTermPicksForAFolder()
    {
        var (shown, picked) = (new KeyboardHandover(), new KeyboardHandover());
        foreach (var handover in new[] { shown, picked }) { handover.Brought(byUser: false, shell: true); handover.Left(byUser: false); }
        shown.Reached(PaneTurn.Chosen, movingTabs: true);
        shown.Left(byUser: false);
        picked.Reached(PaneTurn.Picked, movingTabs: true);
        Assert.True(shown.Waits && picked.Waits);
        picked.Left(byUser: false);
        picked.Reached(PaneTurn.Chosen);
        Assert.False(picked.Waits);
    }

    /// <summary>By the source alone: a menu that shows the tab, or the workspace, and then consolidates is one move from its beginning.</summary>
    [Fact]
    public void TheSourceEndsNoWaitAsAMenuShowsATabToConsolidate()
    {
        Assert.Contains("{ using var moving = MovingTabs(); ShowHost(host); ConsolidateTabsFromUser(); }", Source("MainWindow.Sessions.cs"));
        Assert.Contains("{ using var moving = MovingTabs(); SwitchWorkspace(workspace); ConsolidateTabsFromUser(); }", Source("MainWindow.Workspaces.cs"));
        // Every way to the pane but SicTerm's own ends what was kept, before it is given the keyboard.
        InOrder(Method("MainWindow.Focus.cs", "private void SetActivePane("), "if (_activePane == pane) return;", "pane?.Handover.Reached(by, movingTabs: _tabMoves > 0);", "FollowZoom(pane, focusZoomed);");
        InOrder(Method("MainWindow.Focus.cs", "private void OnTabSelected()"), "SetActivePane(pane", "pane.FocusInput();");
    }

    /// <summary>By the source alone: of all that makes a pane the active one, only a tab selected, a tab entered, a pinned tab's own and a pane the user named are chosen. Anything new is not, unless it says so.</summary>
    [Fact]
    public void TheSourceTakesAPaneForChosenOnlyWhereTheUserChoseItOrItsTab()
    {
        Assert.Contains("bool own = false, PaneTurn by = PaneTurn.Passed)", Source("MainWindow.Focus.cs"));
        Assert.Contains("by: PaneTurn.Chosen);", Method("MainWindow.Focus.cs", "private void OnTabSelected()"));
        InOrder(Method("MainWindow.Focus.cs", "private void ChoosePane("), "pane.Chosen = true;", "SetActivePane(pane, by: PaneTurn.Chosen);");
        // Not where the keyboard only goes back after the tab's menu.
        Assert.Contains("SetActivePane(pane, by: enters ? PaneTurn.Chosen : PaneTurn.Passed);", Method("MainWindow.Focus.cs", "private bool EnterTab("));
        Assert.Contains("{ ShowHost(open); SetActivePane(FocusedPane(open), by: PaneTurn.Chosen); return open; }", Method("MainWindow.Groups.cs", "private TabHost? OpenGroup("));
        var app = Directory.EnumerateFiles(RigExclusionTests.Repo("src", "Sic.App"), "*.cs").Select(File.ReadAllText).ToList();
        Assert.Equal(4, app.Sum(text => text.Split("PaneTurn.Chosen").Length - 1));
        // A press on the header, or the keyboard in one of its controls, comes this way; one in the terminal has ended the wait before.
        InOrder(Source("MainWindow.Sessions.cs"), "pane.Selected += (selected, byUser) =>", "SetActivePane(selected, moved: byUser, by: PaneTurn.Pressed);");
        InOrder(Method("SessionPane.cs", "internal void TakePress("), "if (on is not null && SendsKeysFrom(on)) { Handover.End(); TakeKeyboardAfterPress(); }", "if (!handled) Selected?.Invoke(this, true);");
        InOrder(Source("SessionPane.cs"), "if (HoldsKeys()) Handover.End();", "else Selected?.Invoke(this, !FocusedByStart);");
        // The tab it is shown with is not chosen either.
        InOrder(Method("MainWindow.TeamComms.cs", "private void ShowPickedPane("), "using var moving = MovingTabs();", "ShowHost(host);", "SetActivePane(KeyboardFor(pane).Pane, by: PaneTurn.Picked);");
    }

    /// <summary>By the source alone: a tab that goes to another workspace, with its folder or as its pane gets a tab of its own, selects others on the way, the last of them perhaps in a pass after it.</summary>
    [Fact]
    public void TheSourceEndsNoWaitAsATabGoesToAnotherWorkspace()
    {
        InOrder(Method("MainWindow.Workspaces.cs", "private void MoveTabToWorkspace("), "using var moving = MovingTabs(settles: true);", "RemoveTabItem(host.Item);", "_tabs.SelectedItem = host.Item;", "SwitchWorkspace(target);");
        InOrder(Method("MainWindow.Workspaces.cs", "internal void RemoveFolder("), "using var moving = MovingTabs();", "MoveTabToWorkspace(", "SwitchWorkspace(");
        InOrder(Method("MainWindow.PaneMoves.cs", "internal TabHost? MovePaneToNewTab("), "using var moving = MovingTabs();", "TakePaneOut(host, pane);", "CreateTab(", "PlaceTab(moved);", "SetActivePane(pane);");
        Assert.Contains("if (!_settles || !_window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _window._tabMoves--)) _window._tabMoves--;", Source("MainWindow.Focus.cs"));
        // A workspace the user goes to is no such move.
        Assert.DoesNotContain("MovingTabs", Method("MainWindow.Workspaces.cs", "internal void SwitchWorkspace("));
    }

    /// <summary>By the source alone: every tab that SicTerm selects as it moves tabs, or for a drag and back, is selected within the move; what the user selects is not.</summary>
    [Fact]
    public void TheSourceEndsNoWaitAsItMovesTabs()
    {
        InOrder(Method("MainWindow.PaneMoves.cs", "internal void MoveTabInto("), "using var moving = MovingTabs();", "_tabs.SelectedItem = target.Item;", "SetActivePane(focus);", "focus.FocusInput();");
        InOrder(Method("MainWindow.Consolidate.cs", "internal ConsolidationResult ConsolidateTabs("), "using var moving = MovingTabs();", "MoveTabInto(", "_tabs.SelectedItem = showing.Item;", "_tabs.SelectedItem = joined.Item;");
        Assert.Contains("using (MovingTabs()) _tabs.SelectedItem = shown;", Method("MainWindow.TabDrops.cs", "private void ShowHovered("));
        Assert.Contains("using (MovingTabs()) ShowHost(dragged);", Method("MainWindow.TabDrops.cs", "private void FinishTabDrag("));
        Assert.DoesNotContain("MovingTabs", Method("MainWindow.Focus.cs", "private void OnTabSelected()") + Method("MainWindow.Workspaces.cs", "internal void ShowHost(") + Method("MainWindow.Focus.cs", "private void ChoosePane("));
        // No other move ends a wait but what goes into the pane.
        Assert.DoesNotContain("Handover.End", Source("MainWindow.PaneMoves.cs") + Source("MainWindow.Consolidate.cs") + Source("MainWindow.TabDrops.cs"));
    }

    [Fact]
    public void ThatItWaitsIsToldOnceForEachWait()
    {
        var handover = new KeyboardHandover();
        Assert.False(handover.Tell());
        handover.Brought(byUser: false, shell: true);
        Assert.True(handover.Tell());
        Assert.False(handover.Tell());
        // The same close says so again, or another comes meanwhile.
        handover.Brought(byUser: false, shell: true);
        Assert.False(handover.Tell());
        handover.End();
        Assert.False(handover.Tell());
        handover.Brought(byUser: false, shell: true);
        Assert.True(handover.Tell());
        handover.Brought(byUser: true, shell: true);
        Assert.False(handover.Tell());
    }

    /// <summary>By the source alone: that a key gets there, and what is shown and said then, only a window shows.</summary>
    [Fact]
    public void TheSourceTellsOfTheWaitAtTheFirstKeyTyped()
    {
        Assert.Contains("pane.KeyDown += (_, args) => TellKeyboardWaits(pane, args.Key);", Source("MainWindow.Sessions.cs"));
        InOrder(Method("MainWindow.Focus.cs", "private void TellKeyboardWaits("), "if (!pane.KeyboardWaits || !pane.Handover.Tell()) return;", "var (title, words) = pane.Handover.Notice;", "NotifyBriefly(title, words);", "RaiseNotificationEvent(");
    }

    /// <summary>A split that did not start and never had the keyboard leaves it in the shell it was asked from, where the user types still. Any part of that missing, the shell waits.</summary>
    [Theory]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, true, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, false, true)]
    public void AShellKeepsTheKeyboardItHadAllAlongAsItsSplitDoesNotStart(bool splitFromIt, bool had, bool hasKeys, bool waits)
    {
        var handover = new KeyboardHandover();
        handover.Brought(byUser: false, shell: true, startFailed: true, keptIt: KeyboardHandover.KeptByShell(splitFromIt, had, hasKeys));
        Assert.Equal(waits, handover.Waits);
        Assert.Equal(waits, handover.Tell());
    }

    [Fact]
    public void AnAgentThatAsksForAPermissionWaitsAlsoWhereItKeptTheKeyboard()
    {
        var handover = new KeyboardHandover();
        handover.Brought(byUser: false, shell: false, asks: true, startFailed: true, keptIt: true);
        Assert.True(handover.Waits && handover.ForQuestion);
    }

    /// <summary>First what to do, then why, and why as it is: a lead's close, or a session that did not start, in a shell or an agent's pane.</summary>
    [Theory]
    [InlineData(true, false, "Your lead closed the pane you were in, so SicTerm paused typing to keep it out of this shell.")]
    [InlineData(true, true, "The new session did not start, so SicTerm paused typing to keep it out of this shell.")]
    [InlineData(false, false, "Your lead closed the pane you were in, so SicTerm paused typing to keep it from answering this agent's question.")]
    [InlineData(false, true, "The new session did not start, so SicTerm paused typing to keep it from answering this agent's question.")]
    public void TheNoticeSaysWhatToDoAndThenTheTrueReason(bool shell, bool startFailed, string words)
    {
        var handover = new KeyboardHandover();
        // The close before this one was of the other kind.
        handover.Brought(byUser: false, shell, asks: !shell, startFailed: !startFailed);
        handover.End();
        handover.Brought(byUser: false, shell, asks: !shell, startFailed);
        Assert.Equal(("Click here to type", words), handover.Notice);
    }

    /// <summary>By the source alone: each close after a failed start says so, a lead's does not, and a tab that goes with its last pane passes it on.</summary>
    [Fact]
    public void TheSourceSaysWhichCloseIsOfASessionThatDidNotStart()
    {
        const string failed = "decided: true, startFailed: true);";
        // The user's own split names the pane it was asked for, which may keep the keyboard; no other failed start does.
        Assert.Contains("await ClosePaneAsync(failed, pane, decided: true, startFailed: true, splitOf: target?.Pane);", Method("MainWindow.Start.cs", "private async Task<SessionPane?> StartNewAsync("));
        Assert.Contains("await ClosePaneAsync(its, pane, " + failed, Source("MainWindow.Consult.cs"));
        Assert.Contains("await ClosePaneAsync(host, pane, " + failed, Method("MainWindow.Teams.cs", "private async Task TakeStartBackAsync("));
        Assert.Contains("await ClosePaneAsync(host, pane, decided: true);", Method("MainWindow.Teams.cs", "private async Task<JsonNode?> CloseChildAsync("));
        InOrder(Method("MainWindow.Close.cs", "private async Task CloseTabAsync("), "_tabClosedByLead = true;", "_closedTabUnstarted = startFailed;", "RemoveTabItem(tab);");
        Assert.Contains("asks: AsksPermission(pane), startFailed, keptIt);", Source("MainWindow.Focus.cs"));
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

    /// <summary>By the source alone: where the keyboard really is after a close, only a window shows. Each of the three ways a close gives it on says so before it gives it.</summary>
    [Fact]
    public void TheSourceMarksThePaneBeforeACloseGivesItTheKeyboard()
    {
        InOrder(Method("MainWindow.Focus.cs", "private void PassKeyboardOn("), "var had = !decided || pane.HoldsFocus() || pane.FocusWanted;", "BringKeyboard(next, byUser: !decided, startFailed, KeyboardHandover.KeptByShell(next == splitOf, had, next.HoldsKeys()));", "SetActivePane(next", "next.FocusInput();");
        InOrder(Method("MainWindow.Close.cs", "private async Task ClosePaneAsync("), "PassKeyboardOn(host, pane, decided, startFailed, splitOf);", "await pane.DisposeAsync();", "BringKeyboard(next, byUser: !decided, startFailed);", "SetActivePane(next", "next.FocusInput();");
        InOrder(Method("MainWindow.Focus.cs", "private void OnTabSelected()"), "if (_tabClosedByLead && pane is not null) BringKeyboard(pane, byUser: false, _closedTabUnstarted);", "ShowZoom(host, pane);", "SetActivePane(pane", "pane.FocusInput();");
        // Also where a menu, a dialog or a search box has it then, which gives it back later: only the giving asks where it is.
        Assert.Contains("        if (SelectedHost == host) BringKeyboard(next, byUser: !decided, startFailed, ", Method("MainWindow.Focus.cs", "private void PassKeyboardOn("));
        Assert.Contains("        if (had && SelectedHost == host) next.FocusInput();", Method("MainWindow.Focus.cs", "private void PassKeyboardOn("));
        // Whoever gives the keyboard asks there.
        Assert.Contains("return (pane, pane.Handover.Waits);", Method("MainWindow.Focus.cs", "KeyboardFor(SessionPane pane)"));
        Assert.Contains("hold || to.Handover.Waits", Method("MainWindow.Focus.cs", "KeyboardFor(SessionPane pane)"));
    }

    /// <summary>By the source alone, as above: the ways the user has into a pane that holds the keyboard.</summary>
    [Fact]
    public void TheSourceEndsTheWaitWhereTheUserEntersThePane()
    {
        // A press in the terminal or the placeholder, whoever took it, and a key or a command that names the pane. One on the header, for its menu or a new name, leaves the wait.
        InOrder(Method("SessionPane.cs", "internal void TakePress("), "Choice.Chosen = true;", "if (on is not null && SendsKeysFrom(on)) { Handover.End(); TakeKeyboardAfterPress(); }");
        Assert.Equal(1, Method("SessionPane.cs", "internal void TakePress(").Split("Handover.End();").Length - 1);
        Assert.DoesNotContain("\n        Chosen = true;", Method("SessionPane.cs", "internal void TakePress("));
        Assert.Contains("set { Choice.Chosen = value; if (value) Handover.End(); }", Source("SessionPane.cs"));
        Assert.Contains("if (held && !handled && KeyboardWaits) FocusInput();", Method("SessionPane.cs", "internal void TakePress("));
        InOrder(Method("MainWindow.TeamComms.cs", "private void GoToPane("), "ChoosePane(pane);", "pane.FocusInput(named: true);");
        // The keyboard moved into it by Tab or a screen reader.
        Assert.Contains("if (HoldsKeys()) Handover.End();", Source("SessionPane.cs"));
        // Another pane or tab chosen.
        Assert.Contains("left.Handover.Left(byUser: !own && _tabMoves == 0);", Method("MainWindow.Focus.cs", "private void SetActivePane("));
        // Alt+Arrow where no pane lies that way, also in a tab of one pane, and the tab strip's keys, but for an Enter that is held while the pane loads.
        Assert.Contains("MovePaneFocus(direction) || _activePane is { Handover.Waits: true }", Source("MainWindow.Focus.cs"));
        InOrder(Method("MainWindow.Focus.cs", "private bool EnterTab("), "if (enters && !pane.FocusWanted) pane.Handover.End();", "pane.FocusInput();");
        InOrder(Method("MainWindow.Workspaces.cs", "private void OpenRow("), "pane?.Handover.End();", "pane?.FocusInput();");
    }

    /// <summary>By the source alone, as above: a folder, a pinned tab and the way back to a sub-agent name no pane, and the one that is given the keyboard for them holds it on. What goes to a pane the user named chooses it first.</summary>
    [Fact]
    public void TheSourceEndsNoWaitWhereSicTermPickedThePane()
    {
        Assert.DoesNotContain("Handover.End", Method("SessionPane.cs", "internal void FocusInput(bool named = false)"));
        Assert.DoesNotContain("ChoosePane", Method("MainWindow.TeamComms.cs", "private void ShowPickedPane("));
    }

    /// <summary>By the source alone, as above: the zoom, a move, the other view and Take over make a sub-agent the user's choice, as its header's buttons do, but enter no pane.</summary>
    [Fact]
    public void TheSourceEndsNoWaitWhereACommandIsForThePaneAndNotIntoIt()
    {
        Assert.Contains("if (on) { pane.Choice.Chosen = true; SetZoomed(host, pane); return; }", Source("MainWindow.Zoom.cs"));
        Assert.Equal(2, Source("MainWindow.PaneMoves.cs").Split("pane.Choice.Chosen = true;").Length - 1);
        Assert.DoesNotContain("pane.Chosen = true;", Source("MainWindow.PaneMoves.cs"));
        Assert.Contains("        Choice.Chosen = true;\n", Method("SessionPane.AppMode.cs", "private void ChooseView("));
        InOrder(Source("MainWindow.Teams.cs"), "source.Choice.Chosen = true;", "turns.TakeOver();");
        // A press on a pane the zoom has dimmed goes to that pane.
        Assert.Contains("        pane.Chosen = true;\n", Method("MainWindow.Zoom.cs", "private void ZoomPressed("));
    }

    /// <summary>By the source alone, as above: a button that goes as it is pressed, as the find bar's X, has WinUI pass the keyboard on to the next control, which may be the terminal. What the user moves there, from a control that stays, goes in.</summary>
    [Fact]
    public void TheSourceKeepsWhatWinUiPassesOnFromAPaneThatHoldsTheKeyboard()
    {
        InOrder(Method("MainWindow.Focus.cs", "private void KeepFromSubAgents("), "var passed = pane.Handover.Waits && PassedOn(args.OldFocusedElement) && !PressedOn(pane);", "if (!passed && (pane.Chosen || LeadIdOf(pane) is null)) return;", "Tabbed(args.Direction)", "KeyboardFor(pane)", "args.TrySetNewFocusedElement(stop)");
        Assert.Contains("private bool PassedOn(DependencyObject? from) => from is null or Control { IsEnabled: false } || !InWindow(from);", Source("MainWindow.Focus.cs"));
    }

    /// <summary>By the source alone, as above: a menu, a bar or a name box that closes gives the keyboard back to the pane as it was, held or not.</summary>
    [Fact]
    public void TheSourceLeavesTheWaitAsItWasWhereAMenuOrABarCloses()
    {
        // The tab's menu, opened with Ctrl+Shift+M. Only what the user does to go into the tab enters its pane.
        Assert.Contains("EnterTab(host.Item, enters: false);", Method("MainWindow.Focus.cs", "private void TabMenuClosed("));
        Assert.Contains("private bool EnterTab(TabViewItem tab, bool enters = true)", Source("MainWindow.Focus.cs"));
        Assert.Equal(1, Source("MainWindow.Focus.cs").Split("enters: false").Length - 1);
        // The find bar and the header's name box are in the pane, but no key typed there reaches its program.
        Assert.DoesNotContain("if (!KeyboardWaits) Handover.End();", Source("SessionPane.cs"));
        Assert.Contains("await terminal.ClearFindAsync(); await ReturnKeyboardAsync(terminal);", Source("SessionPane.cs"));
        Assert.Contains("_ = ReturnKeyboardAsync(terminal);", Method("SessionPane.cs", "internal async Task EndRenameAsync("));
        // What gives it back asks whether the pane holds it, and names no pane.
        InOrder(Method("SessionPane.cs", "internal Task ReturnKeyboardAsync("), "(KeyboardFor?.Invoke(this) ?? (this, false)) == (this, false)", "FocusInput();");
        Assert.Contains("NoticeScroll.Around(_notices, () => FocusInput());", Source("SessionPane.cs"));
        Assert.Contains("NoticeScroll.Around(_notice, () => _activePane?.FocusInput());", Source("MainWindow.Notices.cs"));
    }
}
