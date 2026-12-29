using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Appearance;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;

namespace Sic.App;

/// <summary>The smoke test's check of a pane's app view: a session's conversation over its terminal, and the way from one to the other.</summary>
internal sealed partial class MainWindow
{
    /// <summary>With the gate off first, as the smoke starts and as users have it; the rest with it on.</summary>
    private async Task CheckPaneViewsAsync(string data)
    {
        await CheckAppModeOffAsync(data);
        using (AppModeGate.Hold(true))
        {
            CheckDefaultPaneViewOffered();
            await CheckViewFlipsAsync(data);
            await CheckAppViewAsync(data);
        }
        // A pane that other checks left open may have been given the button meanwhile.
        foreach (var pane in AllPanes.ToList()) pane.RefreshPresence(DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// With the gate off nothing tells of the app view: no choice in Settings nor in its search, no button in a header and no items in a pane's menu. A pane of Claude Code's
    /// that was saved as an app is its terminal, with its conversation there to be read and nothing reading it, and keeps what was saved: with the gate on it is an app
    /// again, and with it off once more the view is gone, and the reading with it.
    /// </summary>
    private async Task CheckAppModeOffAsync(string data)
    {
        var shownBefore = SelectedHost;
        var home = Path.Combine(data, "app-mode-off-home-" + Guid.NewGuid().ToString("N"));
        var session = Guid.NewGuid().ToString();
        var transcript = Path.Combine(home, "projects", "smoke", session + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllText(transcript, new JsonObject
        {
            ["type"] = "user", ["uuid"] = "smoke-1", ["sessionId"] = session, ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"), ["message"] = new JsonObject { ["role"] = "user", ["content"] = "Question" }
        }.ToJsonString() + "\n");
        var saved = new SavedPane(Guid.NewGuid().ToString("N"), "claude", "App Mode off smoke", data, home, session) { ViewMode = ViewMode.App };
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "App Mode off smoke", [saved]), select: true);
        var pane = host.Panes[0];
        void Must(bool held, string what)
        {
            if (!held) throw new InvalidOperationException($"App Mode's gate: {what} (on={AppModeGate.IsOn}, view={pane.Views.Mode}, saved={pane.Descriptor.ViewMode}, button={pane.ViewButton?.Visibility}, app view={pane.AppView is not null}, feed={pane.Controller.Feed?.Phase}).");
        }
        int MenuItems()
        {
            var menu = new MenuFlyout();
            pane.AddViewItems(menu);
            return menu.Items.Count;
        }
        bool TerminalAlone() => pane.Views.Mode == ViewMode.Terminal && !pane.AppShown && pane.AppView is null && pane.Controller.Feed is null && pane.ViewButton is { Visibility: Visibility.Collapsed }
            && MenuItems() == 0 && pane.Descriptor.ViewMode == ViewMode.App;
        try
        {
            Must(!AppModeGate.IsOn, "it is on though nothing asked for it");
            Must(!_choiceBoxes.ContainsKey(DefaultPaneViewSetting) && DefaultPaneViewInfo(_settingsPages[SettingsTabs.Terminal]) is null
                && _settingsEntries.All(entry => entry.Entry.Header != DefaultPaneViewSetting) && SettingsSearchHits(DefaultPaneViewSetting).All(hit => hit.Header != DefaultPaneViewSetting), "Settings offers the default view");
            Must(TerminalAlone(), "a pane saved as an app is not its page alone before it starts");
            await pane.StartAsync(CreateShellRequest(["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "[Console]::WriteLine('READY'); [void][Console]::ReadLine()"], data) with { Tool = "claude" }, SmokeStart);
            var terminal = pane.Terminal!;
            await WaitForAsync(async () => (await terminal.ReadScreenAsync()).Contains("READY"));
            await TerminalsAtRestAsync([pane]);
            GoToPane(pane);
            Must(await EventuallyAsync(() => terminal.HasFocus) && terminal.IsHitTestVisible, "a pane saved as an app does not have its terminal and the keyboard in it");
            // For longer than a reading waits before it looks again.
            for (var look = 0; look < 10; look++)
            {
                Must(TerminalAlone(), "a running pane saved as an app is not its terminal alone");
                await Task.Delay(100);
            }
            pane.OpenFind();
            Must(await EventuallyAsync(() => pane.Find is { IsOpen: true, HasKeyboard: true }) && !pane.FindCovered, "its find bar does not open");
            pane.Find.Close();
            Must(AllPanes.All(each => each.ViewButton is { Visibility: Visibility.Collapsed }), "another pane offers the view");

            using (AppModeGate.Hold(true))
            {
                pane.RefreshPresence(DateTimeOffset.UtcNow);
                Must(pane.AppView is not null && pane.Views.Mode == ViewMode.App && pane.ViewButton is { Visibility: Visibility.Visible } && MenuItems() > 0, "turned on, it does not bring back the view that was saved");
            }
            pane.RefreshPresence(DateTimeOffset.UtcNow);
            Must(TerminalAlone() && ReferenceEquals(pane.Terminal, terminal) && terminal.IsHitTestVisible, "turned off, it leaves something of the view");
        }
        finally
        {
            if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            if (shownBefore is not null && _tabs.TabItems.Contains(shownBefore.Item)) _tabs.SelectedItem = shownBefore.Item;
            try { Directory.Delete(home, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>What the (i) of the choice on <paramref name="page"/> says; null when the page does not have the choice.</summary>
    private static InfoHelp? DefaultPaneViewInfo(StackPanel page) =>
        page.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<Button>()).Select(button => button.Tag).OfType<InfoHelp>().FirstOrDefault(help => help.Subject == DefaultPaneViewSetting);

    /// <summary>With the gate on Settings has the choice, with its (i) and its place in the search. Made on a page of its own, since Settings' was made with the gate off, and taken back.</summary>
    private void CheckDefaultPaneViewOffered()
    {
        var page = new StackPanel();
        AddDefaultPaneView(page);
        try
        {
            if (page.Children.Count != 1 || !_choiceBoxes.TryGetValue(DefaultPaneViewSetting, out var choice) || choice.Box.Items.Count != 2 || !SettingsSearchHits(DefaultPaneViewSetting).Contains((SettingsTabs.Terminal, DefaultPaneViewSetting))
                || DefaultPaneViewInfo(page)?.Details().Contains("newly opened agent sessions", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("App Mode's gate: turned on, Settings does not offer the default view.");
        }
        finally
        {
            _choiceBoxes.Remove(DefaultPaneViewSetting);
            _settingsEntries.RemoveAll(entry => entry.Entry.Header == DefaultPaneViewSetting);
        }
    }

    /// <summary>
    /// A pane of Claude Code's, its program a fixture and its transcript written here. Its header's button shows the conversation over the terminal, opaque and with no
    /// browser of its own; the rows follow the transcript, the list its end, until the user scrolls up. While the terminal shows, or another tab, nothing is read. After
    /// it all the terminal, its size, its pseudoconsole and the run are what they were, with the find bar open or not, and what was written as the program exited is shown.
    /// A start that fails then leaves the pane's page, with no reading of anything behind it.
    /// </summary>
    private async Task CheckAppViewAsync(string data)
    {
        const int Turns = 150, Flips = 40;
        var shownBefore = SelectedHost;
        var home = Path.Combine(data, "app-view-home-" + Guid.NewGuid().ToString("N"));
        var session = Guid.NewGuid().ToString();
        var transcript = Path.Combine(home, "projects", "smoke", session + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        var records = 0;
        string Record(string type, JsonObject message) =>
            new JsonObject { ["type"] = type, ["uuid"] = "smoke-" + ++records, ["sessionId"] = session, ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"), ["message"] = message }.ToJsonString() + "\n";
        string Asks(string text) => Record("user", new JsonObject { ["role"] = "user", ["content"] = text });
        string Answers(JsonObject block, string? stop) =>
            Record("assistant", new JsonObject { ["id"] = "message-" + records, ["role"] = "assistant", ["model"] = "claude-fixture", ["stop_reason"] = stop, ["content"] = new JsonArray(block) });
        string Says(string text) => Answers(new JsonObject { ["type"] = "text", ["text"] = text }, "end_turn");
        File.WriteAllText(transcript, string.Concat(Enumerable.Range(1, Turns).Select(turn => Asks("Question " + turn) + Says("**Answer** " + turn + "\n\n- one\n- two")))
            + Asks("Run it") + Answers(new JsonObject { ["type"] = "tool_use", ["id"] = "smoke-call", ["name"] = "Bash", ["input"] = new JsonObject { ["command"] = "echo smoke" } }, "tool_use")
            + Record("user", new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = "smoke-call", ["content"] = "smoke" }) }) + Says("It ran."));

        var saved = new SavedPane(Guid.NewGuid().ToString("N"), "claude", "App view smoke", data, home, session);
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "App view smoke", [saved]), select: true);
        var pane = host.Panes[0];
        void Must(bool held, string what)
        {
            if (!held) throw new InvalidOperationException($"A pane's app view: {what} (view={pane.Views.Mode}, state={pane.AppView?.State}, rows={pane.AppView?.Transcript.Rows.Count}, feed={pane.Controller.Feed?.Phase}, "
                + $"pinned={pane.AppView?.List.Pinned}, unread={pane.AppView?.List.Unread}).");
        }
        bool Shows(string text) => pane.AppView?.Transcript.Rows.OfType<AppRow>().Any(row => row.Text.Contains(text, StringComparison.Ordinal)) == true;
        // The sides are added up of others, so they may be off by what a sum of fractions is; what the program was given may not.
        bool Stands((double Width, double Height, (int, int) Grid, (int, int) Pty) size) => SizeOf(pane) is var now && Math.Abs(now.Width - size.Width) < 0.1 && Math.Abs(now.Height - size.Height) < 0.1 && now.Grid == size.Grid && now.Pty == size.Pty;
        int Browsers() => Descendants(pane).OfType<WebView2>().Count();
        try
        {
            Must(pane.ViewButton is { Visibility: Visibility.Collapsed }, "a pane with no session offers one");
            await pane.StartAsync(CreateShellRequest(["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "[Console]::WriteLine('READY'); [void][Console]::ReadLine()"], data) with { Tool = "claude" }, SmokeStart);
            var (views, terminal) = (pane.Views, pane.Terminal!);
            await WaitForAsync(async () => (await terminal.ReadScreenAsync()).Contains("READY"));
            await TerminalsAtRestAsync([pane]);
            GoToPane(pane);
            Must(await EventuallyAsync(() => terminal.HasFocus), "the terminal did not get the keyboard");
            var button = pane.ViewButton!;
            Must(button is { Visibility: Visibility.Visible, IsEnabled: true } && AutomationProperties.GetName(button) == SessionPane.ToAppWords && pane.AppView is null && pane.Controller.Feed is null, "its button is not there, or something was made or read before it was pressed");
            Must(AllPanes.Where(each => each.Descriptor.AgentId == "shell").All(each => each.ViewButton is { Visibility: Visibility.Collapsed } && each.AppView is null), "a shell's pane offers one");
            var run = terminal.Run!;
            // The find bar is open and has its room, which the terminal has given up for it already.
            pane.OpenFind();
            Must(await EventuallyAsync(() => pane.Find is { IsOpen: true, ActualHeight: > 0, HasKeyboard: true }), "the find bar did not open");
            await TerminalsAtRestAsync([pane]);
            var before = (Run: pane.CurrentStamp, run.Identity, run.Resizes, views.Mounts, Size: SizeOf(pane), Browsers: Browsers());

            // The button shows the conversation, with the keyboard in it.
            new ButtonAutomationPeer(button).Invoke();
            Must(await EventuallyAsync(() => pane.AppView is { State: AppViewState.Live, Transcript.Rows.Count: > 0 }, 10_000), "the conversation did not come");
            var app = pane.AppView!;
            Must(views.Mode == ViewMode.App && pane.Descriptor.ViewMode == ViewMode.App && !app.Covered && !terminal.IsHitTestVisible && pane.Find.IsOpen && pane.FindCovered && AutomationProperties.GetName(button) == SessionPane.ToTerminalWords, "it does not lie over the terminal and the find bar");
            Must(await EventuallyAsync(() => app.KeyboardStop is Control { FocusState: not FocusState.Unfocused } && !terminal.HasFocus && !pane.Find.HasKeyboard), "it did not get the keyboard");
            pane.OpenFind();
            Must(pane.FindCovered && !pane.Find.HasKeyboard, "the covered find bar was opened over it");
            // For longer than a page takes to fit another size.
            await Task.Delay(300);
            Must(Stands(before.Size) && run.Resizes == before.Resizes, $"with the find bar open the terminal went from {before.Size} to {SizeOf(pane)}");
            Must(await EventuallyAsync(() => Shows("It ran.")) && app.Transcript.Rows.OfType<AppRow>().Single(row => row.ToolName == "Bash").Result is { Text: "smoke" }, "its last rows are not the transcript's");
            Must(_theme.AppCanvas.Color.A == 255 && app.Element is Grid { Background: Microsoft.UI.Xaml.Media.SolidColorBrush canvas } && ReferenceEquals(canvas, _theme.AppCanvas)
                && Math.Abs(app.Element.ActualWidth - terminal.ActualWidth) < 1 && Math.Abs(app.Element.ActualHeight - terminal.ActualHeight - pane.Find.ActualHeight) < 1, "it is not opaque from edge to edge");
            Must(Browsers() == before.Browsers, "it has a browser of its own");
            Must(await EventuallyAsync(() => app.List.Realized > 0) && app.List.Realized < app.Transcript.Rows.Count / 2, $"{app.List.Realized} rows have controls");

            // At the end the list follows it; scrolled up it stays, and says what has come.
            Must(await EventuallyAsync(() => app.List.Pinned && !app.List.LatestShown), "it does not begin at the end");
            File.AppendAllText(transcript, Asks("Another") + Says("Followed."));
            Must(await EventuallyAsync(() => Shows("Followed.")) && app.List is { Pinned: true, Unread: 0 }, "a row that came was not followed");
            await Task.Delay(300);
            app.List.Page(-3);
            Must(await EventuallyAsync(() => !app.List.Pinned && app.List.LatestShown), "scrolled up, it offers no way back");
            await Task.Delay(500);
            File.AppendAllText(transcript, Says("Unread."));
            Must(await EventuallyAsync(() => Shows("Unread.") && app.List.Unread == 1) && !app.List.Pinned, "a row that came took the user away from what they read, or was not counted");
            app.List.JumpToLatest();
            Must(await EventuallyAsync(() => app.List is { Pinned: true, Unread: 0, LatestShown: false }), "the button does not lead to the end");

            // Changed many times over, nothing of the session changes; and nothing is read while the terminal shows.
            for (var flip = 1; flip <= Flips; flip++)
            {
                var shown = flip % 2 == 0;
                pane.ShowAs(shown ? ViewMode.App : ViewMode.Terminal);
                Must(views.Mode == (shown ? ViewMode.App : ViewMode.Terminal) && app.Covered == !shown && app.ContentShown == shown && terminal.IsHitTestVisible == !shown, "it did not change");
                Must(shown || pane.Controller.Feed is null && !app.Reading, "the transcript is read though it is covered");
                await Task.Delay(flip % 10 == 0 ? 120 : 5);
                Must(Stands(before.Size) && pane.FindCovered == shown, $"the terminal went from {before.Size} to {SizeOf(pane)}");
            }
            pane.ShowAs(ViewMode.Terminal);
            File.AppendAllText(transcript, Says("Written meanwhile."));
            await Task.Delay(700);
            Must(!Shows("Written meanwhile.") && pane.Controller.Feed is null, "a covered view took in a row");
            pane.ShowAs(ViewMode.App);
            Must(await EventuallyAsync(() => Shows("Written meanwhile."), 10_000), "what was written while it was covered did not come");
            Must(ReferenceEquals(pane.AppView, app) && Browsers() == before.Browsers, "it was made anew");

            // Out of sight behind another tab, it reads nothing either.
            if (shownBefore is not null && _tabs.TabItems.Contains(shownBefore.Item))
            {
                _tabs.SelectedItem = shownBefore.Item;
                Must(await EventuallyAsync(() => pane.Controller.Feed is null && !app.Reading), "a view in a tab that is not shown is read");
                _tabs.SelectedItem = host.Item;
                Must(await EventuallyAsync(() => pane.Controller.Feed is not null && app.Reading), "a view shown again is not read");
            }
            Must(ReferenceEquals(pane.Terminal, terminal) && views.Mounts == before.Mounts && ReferenceEquals(terminal.Run, run) && run.IsRunning && run.Identity == before.Identity && pane.CurrentStamp == before.Run, "it has another terminal, or is in another run");
            Must(run.Resizes == before.Resizes && Stands(before.Size), $"its pseudoconsole was resized {run.Resizes - before.Resizes} times");

            // The find bar is there again with its terminal. Closed, it gives its room back, once; and with none open nothing changes size either.
            pane.ShowAs(ViewMode.Terminal);
            await Task.Delay(300);
            Must(pane.Find.IsOpen && !pane.FindCovered && run.Resizes == before.Resizes && Stands(before.Size), "the find bar did not come back as it was");
            pane.Find.Close();
            Must(await EventuallyAsync(() => terminal.ActualHeight > before.Size.Height), "the find bar kept its room");
            await TerminalsAtRestAsync([pane]);
            var (alone, resizes) = (SizeOf(pane), run.Resizes);
            for (var flip = 1; flip <= 5; flip++)
            {
                pane.ShowAs(flip % 2 == 1 ? ViewMode.App : ViewMode.Terminal);
                await Task.Delay(100);
                Must(!pane.FindCovered && Stands(alone) && run.Resizes == resizes, $"without the find bar the terminal went from {alone} to {SizeOf(pane)}");
            }

            // What is written as the program exits is shown, and the reading ends by itself.
            File.AppendAllText(transcript, Says("Last words."));
            await terminal.WriteAsync("\r");
            Must(await EventuallyAsync(() => Shows("Last words.") && app.State == AppViewState.Exited && pane.Controller.Feed is { Phase: FeedPhase.Finished }, 10_000), "the end of an exited session is not shown");
            // A start that fails puts the pane's page in the terminal's place: no button to an app view of nothing, and no reading that goes on unseen.
            var failed = false;
            try { await pane.StartAsync(CreateShellRequest([], data) with { Tool = "claude", Executable = Path.Combine(data, "no-such-program.exe") }, SmokeStart); }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException)) { failed = true; }
            Must(failed && views is { IsPreview: true, Terminal: null } && pane.Controller.Feed is null && !app.Reading && button.Visibility == Visibility.Collapsed, "a start that failed left a reading, or the button");
            pane.ShowAs(ViewMode.Terminal);
            Must(pane.Descriptor.ViewMode == ViewMode.Terminal && views.Mode == ViewMode.Terminal, "the terminal is not shown at the end");
        }
        finally
        {
            if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            if (shownBefore is not null && _tabs.TabItems.Contains(shownBefore.Item)) _tabs.SelectedItem = shownBefore.Item;
            try { Directory.Delete(home, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
