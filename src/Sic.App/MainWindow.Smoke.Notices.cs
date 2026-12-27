using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sic.Core.Appearance;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>The smoke test's check that a notice lies over the terminals: none of them changes size or loses its selection for it.</summary>
internal sealed partial class MainWindow
{
    /// <summary>Waits until no terminal of <paramref name="panes"/> has changed size for longer than its page takes to fit one (40 ms).</summary>
    private static async Task TerminalsAtRestAsync(IReadOnlyList<SessionPane> panes)
    {
        List<(double, double, (int, int), (int, int))> Sizes() => [.. panes.Select(SizeOf)];
        var (sizes, stood) = (Sizes(), Stopwatch.StartNew());
        await WaitForAsync(() =>
        {
            if (Sizes() is var now && !now.SequenceEqual(sizes)) { sizes = now; stood.Restart(); }
            return Task.FromResult(stood.ElapsedMilliseconds >= 400 && panes.All(pane => pane.Terminal!.Grid == pane.Terminal.PtySize));
        });
    }

    /// <summary>The terminal's room in the pane, its page's grid and the one its program was given.</summary>
    private static (double Width, double Height, (int Columns, int Rows) Grid, (int Columns, int Rows) Pty) SizeOf(SessionPane pane) =>
        (pane.Terminal!.ActualWidth, pane.Terminal.ActualHeight, pane.Terminal.Grid, pane.Terminal.PtySize);

    /// <summary>
    /// Selects <paramref name="text"/>, which each terminal has on its screen, and keeps it selected. The function returned says what has
    /// changed since: a selection lost, or a size; empty when nothing has. It waits first, for longer than a page takes to fit a new size.
    /// </summary>
    private static async Task<Func<Task<string>>> WatchTerminalsAsync(IReadOnlyList<SessionPane> panes, string text)
    {
        await TerminalsAtRestAsync(panes);
        foreach (var pane in panes) await pane.Terminal!.SelectAndReleaseAsync(text, keep: true);
        var sizes = panes.Select(SizeOf).ToList();
        async Task<string> ChangedAsync()
        {
            await Task.Delay(250);
            var changes = new List<string>();
            foreach (var (pane, size) in panes.Zip(sizes))
            {
                var picked = (await pane.Terminal!.ReadPickedAsync()).Selection;
                if (picked != text) changes.Add($"{pane.Label} has '{picked}' selected, not '{text}'");
                if (SizeOf(pane) is var now && now != size) changes.Add($"{pane.Label} went from {size} to {now}");
            }
            return string.Join("; ", changes);
        }
        if (await ChangedAsync() is { Length: > 0 } unready) throw new InvalidOperationException("The terminals to watch were not at rest with a selection: " + unready + ".");
        return ChangedAsync;
    }

    /// <summary>What the window's notice covers besides terminals: a header, an open find bar or the tab strip; empty for nothing.</summary>
    private string NoticeCovers()
    {
        Windows.Foundation.Rect Box(FrameworkElement element) => element.TransformToVisual(_root).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
        var notice = Box(_noticeCard);
        bool Covered(FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible || element.ActualHeight <= 0) return false;
            var box = Box(element);
            return Math.Min(box.Right, notice.Right) - Math.Max(box.Left, notice.Left) > 1 && Math.Min(box.Bottom, notice.Bottom) - Math.Max(box.Top, notice.Top) > 1;
        }
        List<string> covered = [];
        foreach (var pane in SelectedPanes)
        {
            if (Covered(pane.Header)) covered.Add(pane.Label + "'s header");
            if (Covered(pane.Find)) covered.Add(pane.Label + "'s find bar");
        }
        if (Covered(_stripBackdrop)) covered.Add("the tab strip");
        return string.Join(", ", covered);
    }

    /// <summary>
    /// A sub-agent beside its lead, which has the keyboard, with a notice over its terminal: a press on the notice's words, on its scroll
    /// bar or on its button, and the button and the notice gone with the keyboard in them, never give the sub-agent the keyboard, choose
    /// it or take it over. A press in its terminal still gives it the keyboard.
    /// </summary>
    private async Task CheckNoticePressAsync(string data)
    {
        SavedPane Fixture(string title) => new(Guid.NewGuid().ToString("N"), "shell", "Notice press smoke · " + title, data, "");
        var shownBefore = SelectedHost;
        List<SavedPane> saved = [Fixture("lead"), Fixture("child")];
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Notice press smoke", saved), select: true);
        var (lead, child) = (host.Panes.Single(pane => pane.Descriptor.Id == saved[0].Id), host.Panes.Single(pane => pane.Descriptor.Id == saved[1].Id));
        var (leadId, childId) = (lead.Descriptor.Id, child.Descriptor.Id);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Must(bool held, string what) { if (!held) throw new InvalidOperationException($"A press on a sub-agent's notice: {what} (active is lead={_activePane == lead}, lead has it={lead.Terminal?.HasFocus}, chosen={child.Chosen}, control={_paneTeams.GetValueOrDefault(childId)?.Turns?.Control})."); }
        try
        {
            _paneTeams[leadId] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude" };
            AddChild(leadId, childId, "claude", Profiles.First(profile => profile.Agent == "claude"), "Notice", DateTimeOffset.UtcNow);
            foreach (var pane in new[] { lead, child })
            {
                await pane.StartAsync(CreateShellRequest(SmokeShellArguments, data), SmokeStart, takeKeyboard: false);
                await WaitForAsync(async () => (await pane.Terminal!.ReadScreenAsync()).Contains("READY"));
            }
            GoToPane(lead);
            Must(await EventuallyAsync(() => _activePane == lead && lead.Terminal!.HasFocus), "the lead did not get the keyboard");
            var typed = child.UserInput.Count;
            bool Untouched() => !child.Chosen && !child.Terminal!.HasFocus && child.UserInput.Count == typed && _paneTeams[childId].Turns!.Control == ChildControl.Lead;
            bool WithLead() => _activePane == lead && lead.Terminal!.HasFocus && Untouched();
            static IEnumerable<DependencyObject> Inside(DependencyObject parent)
            {
                for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
                {
                    var part = VisualTreeHelper.GetChild(parent, index);
                    yield return part;
                    foreach (var deeper in Inside(part)) yield return deeper;
                }
            }
            Button? Reconnect() => Inside(child.NoticeRows).OfType<Button>().FirstOrDefault(item => item.Content is "Reconnect");

            // Words enough to scroll, and a button in use.
            child.ShowHostNotice(string.Join(" ", Enumerable.Repeat("The connection was lost.", 150)), () => reconnected.Task);
            Must(await EventuallyAsync(() => child.NoticeRows.ScrollableHeight > 0), "the notice has nothing to scroll");
            var bar = FindNamed<ScrollBar>(child.NoticeRows, "VerticalScrollBar");
            var words = Inside(child.NoticeRows).OfType<TextBlock>().FirstOrDefault(text => text.Text.StartsWith("The connection", StringComparison.Ordinal));
            var button = Reconnect();
            Must(bar is not null && words is not null && button is not null, "its scroll bar, words or button was not found");
            foreach (var (part, handled, name) in new (DependencyObject, bool, string)[] { (words!, false, "words"), (bar!, true, "scroll bar"), (button!, true, "button") })
            {
                var moves = await KeyboardMovesAsync(lead, () => { child.TakePress(part, handled); return Task.CompletedTask; });
                Must(moves.Count == 0 && WithLead(), $"its {name} moved the keyboard, chose the sub-agent or took it over [{string.Join(", ", moves)}]");
            }

            // The notice goes with the keyboard in it.
            Must(child.NoticeRows.Focus(FocusState.Keyboard) && await EventuallyAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), child.NoticeRows)) && Untouched(), "it did not take the keyboard to be scrolled");
            child.ShowHostNotice(null, null);
            Must(await EventuallyAsync(WithLead), "gone with the keyboard in it, it did not leave that to the lead");

            // One of a line, nothing in it to scroll: a press gives its button no focus, but the Tab key does, and it is off while it reconnects.
            // WinUI then looks for the next control, which the sub-agent's terminal is not to be.
            child.ShowHostNotice("The connection was lost.", () => reconnected.Task);
            Must(await EventuallyAsync(() => Reconnect() is { IsLoaded: true } && !child.NoticeRows.IsTabStop), "a short notice did not show");
            button = Reconnect()!;
            GoToPane(lead);
            Must(await EventuallyAsync(WithLead) && !button.Focus(FocusState.Pointer) && WithLead(), "a press gave its button the focus");
            Must(button.Focus(FocusState.Keyboard) && await EventuallyAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), button)) && Untouched(), "its button did not take the focus alone");
            var fell = await KeyboardMovesAsync(lead, () => { new ButtonAutomationPeer(button).Invoke(); return Task.CompletedTask; });
            Must(!button.IsEnabled && Untouched() && !fell.Contains("another's WebView2"), $"its button, off with the keyboard on it, gave that to the sub-agent [{string.Join(", ", fell)}]");
            child.ShowHostNotice(null, null);
            GoToPane(lead);
            Must(await EventuallyAsync(WithLead), "the lead did not get the keyboard back");

            // The terminal itself is still the user's to press.
            child.TakePress(child.Terminal, handled: true);
            Must(await EventuallyAsync(() => child.Chosen && child.Terminal!.HasFocus), "a press in its terminal did not give it the keyboard");
        }
        finally
        {
            reconnected.TrySetResult();
            if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            foreach (var id in new[] { leadId, childId }) _paneTeams.Remove(id);
            _comms.Forget(leadId);
            if (shownBefore is not null && _tabs.TabItems.Contains(shownBefore.Item)) _tabs.SelectedItem = shownBefore.Item;
        }
    }

    /// <summary>
    /// Three panes, side by side and one over another, each with a selection, with the tabs at the top and at the bottom: the window's
    /// notice shown, replaced by a wrapped one and by one taller than a pane, closed by its X, and closed by itself; a pane's own rows shown,
    /// changed and gone. No terminal changes size or loses its selection, no header, find bar or strip is covered, the button works, and
    /// a press beside the notice reaches the terminal. None takes the keyboard; one with a part out of view can be given it, scrolls, and
    /// hands it back to a terminal as it goes. Windows' own picture of the window has them over the live terminals. A window made smaller
    /// with a notice up still resizes every terminal.
    /// </summary>
    private async Task CheckNoticesAsync(string data)
    {
        const string marked = "READY";
        var (shownBefore, holdBefore, sideBefore) = (SelectedHost, BriefNoticeHold, _preferences.TabBar);
        var where = "";
        void Must(bool held, string what) { if (!held) throw new InvalidOperationException($"A notice over the terminals, {where}: {what}."); }
        var saved = Enumerable.Range(1, 3).Select(number => new SavedPane(Guid.NewGuid().ToString("N"), "shell", "Notice smoke · " + number, data, "")).ToList();
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Notice smoke", saved, Layout: PaneLayout.SplitNode(PaneSplit.Columns, 0.5, PaneLayout.Leaf(saved[0].Id),
            PaneLayout.SplitNode(PaneSplit.Rows, 0.7, PaneLayout.Leaf(saved[1].Id), PaneLayout.Leaf(saved[2].Id)))), select: true);
        var panes = saved.Select(item => host.Panes.Single(pane => pane.Descriptor.Id == item.Id)).ToList();
        var lower = panes[2];
        var tall = string.Join("\n", Enumerable.Range(1, 60).Select(number => "Line " + number));
        async Task KeyboardOnFirstAsync()
        {
            GoToPane(panes[0]);
            Must(await EventuallyAsync(() => _activePane == panes[0] && panes[0].Terminal!.HasFocus), "the first pane did not get the keyboard");
        }
        // A notice with a part out of view: a stop for the Tab key that has not taken the keyboard, and that scrolls once it is given it.
        async Task ScrollsAsync(ScrollViewer view, string what)
        {
            Must(await EventuallyAsync(() => view.ScrollableHeight > 0 && view.IsTabStop), $"{what} cannot be reached from the keyboard (out of view={view.ScrollableHeight}, a stop={view.IsTabStop})");
            Must(panes[0].Terminal!.HasFocus, what + " took the keyboard");
            Must(view.Focus(FocusState.Keyboard) && await EventuallyAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), view)), what + " does not take the keyboard when it is given it");
            new ScrollViewerAutomationPeer(view).Scroll(ScrollAmount.NoAmount, ScrollAmount.LargeIncrement);
            Must(await EventuallyAsync(() => view.VerticalOffset > 0), what + " does not scroll");
        }
        // The window as Windows composes it, the terminals' own pictures included, which a capture of the XAML alone leaves out.
        async Task<(int Width, int Height, byte[] Bgra, int Left, int Top)> ComposedAsync(string name)
        {
            await Task.Delay(250);
            var picture = await CaptureWindowAsync(Path.Combine(data, $"notice-{_preferences.TabBar}-{name}.png"));
            Must(picture is not null, "the window could not be captured");
            return picture!.Value;
        }
        // How many pixels differ between two such pictures in an area of an element.
        int Differing((int Width, int Height, byte[] Bgra, int Left, int Top) one, (int Width, int Height, byte[] Bgra, int Left, int Top) other, FrameworkElement element, Windows.Foundation.Rect area)
        {
            if ((one.Width, one.Height, one.Left, one.Top) != (other.Width, other.Height, other.Left, other.Top)) return -1;
            var scale = _root.XamlRoot!.RasterizationScale;
            var at = _root.XamlRoot.CoordinateConverter.ConvertLocalToScreen(element.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(area.X, area.Y)));
            var count = 0;
            for (var y = Math.Max(0, at.Y - one.Top); y < Math.Min(one.Height, at.Y - one.Top + (int)(area.Height * scale)); y++)
                for (var x = Math.Max(0, at.X - one.Left); x < Math.Min(one.Width, at.X - one.Left + (int)(area.Width * scale)); x++)
                    if (Enumerable.Range((y * one.Width + x) * 4, 3).Any(index => Math.Abs(one.Bgra[index] - other.Bgra[index]) > 6)) count++;
            return count;
        }
        Windows.Foundation.Rect Whole(FrameworkElement element) => new(0, 0, element.ActualWidth, element.ActualHeight);
        async Task UpAsync() => Must(await EventuallyAsync(() => _notice.IsOpen && _noticeMotion is null && _noticeSlide.Y == 0 && _noticeCard.ActualHeight > 40), "it did not come up");
        // The topmost element that takes a press there, as the pointer finds it.
        bool Presses(double x, double y, DependencyObject on)
        {
            var at = VisualTreeHelper.FindElementsInHostCoordinates(_noticeHost.TransformToVisual(_root).TransformPoint(new Windows.Foundation.Point(x, y)), _root).FirstOrDefault() as DependencyObject;
            for (; at is not null; at = VisualTreeHelper.GetParent(at)) if (ReferenceEquals(at, on)) return true;
            return false;
        }
        try
        {
            foreach (var pane in panes)
            {
                await pane.StartAsync(CreateShellRequest(SmokeShellArguments, data), SmokeStart, takeKeyboard: false);
                await WaitForAsync(async () => (await pane.Terminal!.ReadScreenAsync()).Contains(marked));
            }
            foreach (var side in new[] { TabBarSide.Top, TabBarSide.Bottom })
            {
                where = "tabs at the " + side;
                _notice.IsOpen = false;
                SetTabBarSide(side);
                await EventuallyAsync(() => panes.All(pane => pane.HeaderAtBottom == TabsBottom));
                var changed = await WatchTerminalsAsync(panes, marked);
                async Task StillAsync(string step) => Must(await changed() is var changes && changes == "", step + ": " + changes);
                await KeyboardOnFirstAsync();
                var clear = await ComposedAsync("none");

                // Shown with a button, which works.
                var pressed = 0;
                var act = Theme.TextButton("Act");
                act.Click += (_, _) => pressed++;
                Notify(InfoBarSeverity.Warning, "Notice smoke", "One line.", act);
                await UpAsync();
                await StillAsync("shown");
                Must(NoticeCovers() == "", "it covers " + NoticeCovers());
                Must(panes[0].Terminal!.HasFocus && !_noticeScroll.IsTabStop, "it took the keyboard, or is a stop for the Tab key with nothing out of view");
                // Drawn over the terminals, and nothing above it, where the first pane's terminal is empty.
                var up = await ComposedAsync("shown");
                var (drawn, above) = (Differing(clear, up, _noticeCard, Whole(_noticeCard)), Differing(clear, up, _noticeHost, new(20, -40, _noticeHost.ActualWidth / 4, 30)));
                Must(drawn > 200 && above == 0, $"Windows' picture has {drawn} pixels of it, and {above} changed above it");
                new ButtonAutomationPeer(act).Invoke();
                Must(await EventuallyAsync(() => pressed == 1), "its button did nothing");
                // The card's margin, at its right and above the terminals' foot, is the terminal's. At its left the panel's own edge, which is dragged, lies over the first few pixels.
                var middle = _noticeHost.ActualHeight / 2;
                Must(Presses(_noticeHost.ActualWidth / 2, middle, _noticeCard), "a press on it does not reach it");
                Must(Presses(_noticeHost.ActualWidth - 3, middle, lower) && Presses(_noticeHost.ActualWidth / 4, -6, panes[0]) && Presses(_noticeHost.ActualWidth / 4, _noticeHost.ActualHeight - 2, panes[0]), "a press beside it does not reach the terminal");

                // Replaced by a wrapped one, then by one with more lines than the lower pane has room for.
                var line = _noticeCard.ActualHeight;
                Notify(InfoBarSeverity.Informational, "Notice smoke", string.Join(" ", Enumerable.Repeat("A sentence that is long enough to wrap.", 12)));
                Must(await EventuallyAsync(() => _noticeCard.ActualHeight > line + 10), "a long one did not wrap");
                await UpAsync();
                await StillAsync("wrapped");
                Must(NoticeCovers() == "", "a wrapped one covers " + NoticeCovers());
                Notify(InfoBarSeverity.Informational, "Notice smoke", tall);
                await UpAsync();
                await StillAsync("with many lines");
                Must(_noticeCard.ActualHeight <= lower.TerminalArea.ActualHeight && NoticeCovers() == "", $"one with many lines is {_noticeCard.ActualHeight} high over {lower.TerminalArea.ActualHeight}, or covers {NoticeCovers()}");
                await ScrollsAsync(_noticeScroll, "one with many lines");
                await ComposedAsync("scrolled");
                await StillAsync("scrolled");

                // Closed by its X, the keyboard still in it.
                Must(FindNamed<Button>(_notice, "CloseButton") is not null, "it has no X");
                new ButtonAutomationPeer(FindNamed<Button>(_notice, "CloseButton")!).Invoke();
                Must(await EventuallyAsync(() => !_notice.IsOpen && _noticeCard.ActualHeight == 0), "its X did not close it");
                Must(await EventuallyAsync(() => panes[0].Terminal!.HasFocus && !_noticeScroll.IsTabStop), "closed with the keyboard in it, it did not hand that back");
                await StillAsync("closed by its X");

                // A brief one, which closes by itself.
                BriefNoticeHold = TimeSpan.FromSeconds(1);
                NotifyBriefly("Notice smoke", "A brief one.");
                await StillAsync("a brief one shown");
                Must(await EventuallyAsync(() => !_notice.IsOpen, 6000), "a brief one did not close by itself");
                await StillAsync("a brief one closed by itself");
                BriefNoticeHold = holdBefore;

                // A pane's own rows, over its terminal's top.
                var from = "notice-smoke";
                lower.ShowHostNotice("The connection was lost.", () => Task.CompletedTask);
                Must(await EventuallyAsync(() => lower.NoticeRows.ActualHeight > 20), "a pane's row did not show");
                await StillAsync("a pane's row shown");
                var withRow = await ComposedAsync("row");
                Must(Differing(clear, withRow, lower.NoticeRows, Whole(lower.NoticeRows)) is var painted && painted > 200, $"Windows' picture has {painted} pixels of a pane's row");
                var row = lower.NoticeRows.ActualHeight;
                lower.ShowHostNotice(string.Join(" ", Enumerable.Repeat("The connection was lost.", 20)), null);
                Must(await EventuallyAsync(() => lower.NoticeRows.ActualHeight > row + 10), "a pane's long row did not wrap");
                await StillAsync("a pane's row replaced by a wrapped one");
                lower.ShowAnswer(from, "Codex", null, null);
                await StillAsync("a second row");
                Must(lower.NoticeRows.ActualHeight <= NoticeLayout.MostOverPane(lower.TerminalArea.ActualHeight) + 1, $"a pane's rows are {lower.NoticeRows.ActualHeight} high over {lower.TerminalArea.ActualHeight}");
                lower.HideAnswer(from);
                // Its one button off, as while a host reconnects, and more words than there is room for.
                lower.ShowHostNotice(string.Join(" ", Enumerable.Repeat("The connection was lost.", 150)), null);
                await ScrollsAsync(lower.NoticeRows, "a pane's row with many lines");
                await StillAsync("a pane's row scrolled");
                lower.ShowHostNotice(null, null);
                Must(await EventuallyAsync(() => lower.NoticeRows.ActualHeight == 0), "a pane's rows did not go");
                Must(await EventuallyAsync(() => lower.Terminal!.HasFocus && !lower.NoticeRows.IsTabStop), "gone with the keyboard in them, a pane's rows did not hand that back");
                await StillAsync("a pane's rows gone");

                // The find bar takes its rows from the terminal, as before; a notice that is up keeps clear of it.
                Notify(InfoBarSeverity.Informational, "Up while the find bar opens", tall);
                await UpAsync();
                lower.OpenFind();
                await EventuallyAsync(() => lower.Find.IsOpen && lower.Find.ActualHeight > 0);
                await TerminalsAtRestAsync(panes);
                Must(NoticeCovers() == "", "with a find bar open it covers " + NoticeCovers());
                changed = await WatchTerminalsAsync(panes, marked);
                _notice.IsOpen = false;
                await StillAsync("closed beside a find bar");
                lower.Find.Close();
                await EventuallyAsync(() => !lower.Find.IsOpen);
                await TerminalsAtRestAsync(panes);

                // The window's own size still reaches every terminal and its program, a notice up or not.
                Notify(InfoBarSeverity.Informational, "Up while the window is made smaller", tall);
                await UpAsync();
                await TerminalsAtRestAsync(panes);
                var (window, before) = (AppWindow.Size, panes.Select(SizeOf).ToList());
                AppWindow.Resize(new Windows.Graphics.SizeInt32(window.Width, window.Height - 160));
                Must(await EventuallyAsync(() => panes.Zip(before).All(item => SizeOf(item.First) is var now && now.Grid.Rows < item.Second.Grid.Rows && now.Pty == now.Grid)), "a smaller window did not resize every terminal");
                await TerminalsAtRestAsync(panes);
                Must(NoticeCovers() == "", "in a smaller window it covers " + NoticeCovers());
                AppWindow.Resize(window);
                Must(await EventuallyAsync(() => panes.Zip(before).All(item => SizeOf(item.First).Grid == item.Second.Grid && SizeOf(item.First).Pty == item.Second.Grid)), "the terminals did not get their size back with the window's");
                _notice.IsOpen = false;
            }
        }
        finally
        {
            BriefNoticeHold = holdBefore;
            _notice.IsOpen = false;
            if (_preferences.TabBar != sideBefore) SetTabBarSide(sideBefore);
            if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            if (shownBefore is not null && _tabs.TabItems.Contains(shownBefore.Item)) _tabs.SelectedItem = shownBefore.Item;
        }
    }
}
