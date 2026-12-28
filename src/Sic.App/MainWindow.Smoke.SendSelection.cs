using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sic.Core.Agents;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>The smoke test's check of Insert selection into, with fixtures in place of agents.</summary>
internal sealed partial class MainWindow
{
    /// <summary>
    /// The menu opened by a right-click over nothing picked, a selection, and a program's own copy; the text in the prompt of a pane beside and
    /// of one in a tab never shown, as one paste that reaches the program with no Enter, the keyboard left there and the clipboard alone; what is
    /// greyed, left out or refused; what is no pick of the user's (find's match, a copy gone stale); and a pane started again or handed back meanwhile.
    /// </summary>
    private async Task CheckSendSelectionAsync(string data)
    {
        // A prompt that takes pastes, as every agent's does; the program says so itself, so a terminal that loads late learns it from its output.
        string[] prompt = [.. SmokeShellArguments[..^1], "[Console]::Write([string][char]27 + '[?2004h'); " + SmokeShellArguments[^1]];
        SavedPane Fixture(string agent, string title) => new(Guid.NewGuid().ToString("N"), agent, "Send smoke · " + title, data, "");
        void Must(bool held, string what) { if (!held) throw new InvalidOperationException("Insert selection into: " + what + "."); }
        var shownBefore = SelectedHost;
        List<SavedPane> beside = [Fixture("claude", "source"), Fixture("codex", "target"), Fixture("claude", "led"), Fixture("shell", "shell")];
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Send smoke · beside", beside), select: true);
        var away = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Send smoke · away", [Fixture("codex", "unseen")]), select: false);
        // By their ids: the tab holds its panes in its layout's order, which for four is not the order they were saved in.
        SessionPane Made(SavedPane saved) => host.Panes.Single(pane => pane.Descriptor.Id == saved.Id);
        var (source, target, led, shell, unseen) = (Made(beside[0]), Made(beside[1]), Made(beside[2]), Made(beside[3]), away.Panes[0]);
        var sourceId = source.Descriptor.Id;
        var sent = new List<string>();
        void Sent(TerminalInput input) { if (input.FromUser) sent.Add(input.Data); }
        string SentWords() => string.Join(" | ", sent.Select(Uri.EscapeDataString));

        async Task StartAsync(SessionPane pane)
        {
            await pane.StartAsync(CreateShellRequest(prompt, data), SmokeStart, takeKeyboard: false);
            await WaitForAsync(async () => (await pane.Terminal!.ReadScreenAsync()).Contains("READY"));
        }
        // The pane's own menu, as a right-click in its terminal opens it.
        async Task<(MenuFlyout Menu, MenuFlyoutSubItem Send)> RightClickAsync()
        {
            MenuFlyout? opened = null;
            void Opened(SessionPane _, MenuFlyout menu) => opened = menu;
            source.ExtendingMenu += Opened;
            try
            {
                await source.Terminal!.EvaluateForCheckAsync("document.dispatchEvent(new MouseEvent('contextmenu', { clientX: 20, clientY: 20 }))");
                Must(await EventuallyAsync(() => opened is { IsOpen: true }), "a right-click opened no menu");
            }
            finally { source.ExtendingMenu -= Opened; }
            var at = opened!.Items.ToList().FindIndex(item => item is MenuFlyoutSubItem { Text: "Insert selection into" });
            Must(at == 1 && opened.Items[0] is MenuFlyoutItem copy && copy.Text.StartsWith("Copy", StringComparison.Ordinal) && opened.Items[2] is MenuFlyoutItem { Text: "Paste" }, $"it is not between Copy and Paste ({at})");
            // A menu is open before its items are loaded, and a list opened in between belongs to no menu: neither a choice nor Hide closes it. No user is that soon.
            var send = (MenuFlyoutSubItem)opened.Items[at];
            Must(await EventuallyAsync(() => send.IsLoaded), "its menu did not load");
            return (opened, send);
        }
        // Neither the menu nor its list of panes is left on the screen.
        async Task ShutAsync(string what)
        {
            UIElement[] Left() => [.. VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot!).Select(popup => popup.Child).Where(child => child is not ToolTip)];
            Must(await EventuallyAsync(() => Left().Length == 0), $"{what} left a popup open ({string.Join(", ", Left().Select(child => child?.GetType().Name ?? "empty"))})");
        }
        static IEnumerable<MenuFlyoutItem> Listed(IEnumerable<MenuFlyoutItemBase> items) =>
            items.SelectMany(item => item is MenuFlyoutSubItem more ? Listed(more.Items) : item is MenuFlyoutItem one ? [one] : []);
        static MenuFlyoutItem? Of(MenuFlyoutSubItem send, SessionPane pane) => Listed(send.Items).SingleOrDefault(item => item.Tag as string == pane.Descriptor.Id);
        async Task HideAsync(MenuFlyout menu) { menu.Hide(); Must(await EventuallyAsync(() => !menu.IsOpen), "its menu did not close"); await ShutAsync("closing its menu"); }
        // The pane's item, on the screen as a click needs it.
        async Task<(MenuFlyout Menu, MenuFlyoutItem Item)> OpenOnAsync(SessionPane pane)
        {
            var (menu, send) = await RightClickAsync();
            Must(send.IsEnabled && Of(send, pane) is { IsEnabled: true }, "it does not offer " + pane.Label);
            var item = Of(send, pane)!;
            var opens = FrameworkElementAutomationPeer.CreatePeerForElement(send)?.GetPattern(PatternInterface.ExpandCollapse) as IExpandCollapseProvider;
            Must(opens is not null, "it cannot be opened");
            opens!.Expand();
            Must(await EventuallyAsync(() => item.IsLoaded), "its panes did not show");
            return (menu, item);
        }
        // The choice closes the menu and its list by itself, as a click does.
        async Task PickAsync((MenuFlyout Menu, MenuFlyoutItem Item) open)
        {
            new MenuFlyoutItemAutomationPeer(open.Item).Invoke();
            Must(await EventuallyAsync(() => !open.Menu.IsOpen), "a choice did not close its menu");
            await ShutAsync("a choice");
        }
        async Task ChooseAsync(SessionPane pane) => await PickAsync(await OpenOnAsync(pane));
        async Task BackAsync()
        {
            GoToPane(source);
            await WaitForAsync(() => Task.FromResult(_activePane == source && source.Terminal!.HasFocus));
        }
        // A pane given another size loses its selection. The size has stood for longer than the page waits to take one (40 ms) and find
        // to search again after it (200 ms).
        async Task SettledAsync()
        {
            _notice.IsOpen = false;
            var (size, stood) = (source.Terminal!.Grid, Stopwatch.StartNew());
            await WaitForAsync(() =>
            {
                if (source.Terminal.Grid is var now && now != size) { size = now; stood.Restart(); }
                return Task.FromResult(stood.ElapsedMilliseconds >= 400);
            });
        }
        async Task RefusedAsync(string why, string what)
        {
            Must(await EventuallyAsync(() => LastNotice is { Title: "Selection not inserted" }, 8000), what + ": it was not refused");
            Must(LastNotice!.Value.Message.Contains(why, StringComparison.Ordinal) && sent.Count == 0, $"{what}: it was refused as '{LastNotice.Value.Message}' with this sent: {SentWords()}");
        }
        async Task GreyedAsync(string what)
        {
            Must(await source.PickedTextAsync() == "", what + " is picked text for Consult");
            var (menu, send) = await RightClickAsync();
            Must(!send.IsEnabled && menu.Items[0] is MenuFlyoutItem { IsEnabled: false }, "it or Copy can be chosen with " + what);
            await HideAsync(menu);
        }
        // What a program that has the mouse does with a drag: copies it itself.
        async Task CopiedByProgramAsync(string text, bool asked)
        {
            var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Copied(SessionPane _, string copy, TimeSpan? __, bool ___) { if (copy == text) heard.TrySetResult(); }
            source.ProgramCopied += Copied;
            try
            {
                await source.Terminal!.PressLeftAsync();
                if (!asked) await source.Terminal.ForgetGestureAsync();
                await source.Terminal.RenderAsync("\u001b]52;c;" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "\u0007");
                await heard.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { source.ProgramCopied -= Copied; }
        }
        // One larger than a message carries.
        async Task RefusedCopyAsync()
        {
            var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Refused(SessionPane _, int __) => refused.TrySetResult();
            source.ProgramCopyRefused += Refused;
            try
            {
                await source.Terminal!.RenderAsync("\u001b]52;c;" + new string('A', 2_100_000) + "\u0007");
                await refused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { source.ProgramCopyRefused -= Refused; }
        }
        static async Task<string?> ClipboardAsync() => (await Win32Clipboard.ReadAsync()).Text;
        async Task<bool> HeldByAsync(SessionPane pane)
        {
            if (!await EventuallyAsync(() => _activePane == pane && pane.Terminal!.HasFocus)) return false;
            // The menu gives the keyboard back as it closes: nothing may take it from here afterwards.
            await Task.Delay(300);
            return _activePane == pane && pane.Terminal!.HasFocus;
        }
        const string lines = "  if a:\n\treturn b\n\n    done";
        static string Pasted(string text) => "\u001b[200~" + text.Replace('\n', '\r') + "\u001b[201~";
        // A line the fixture answers once it is sent, and not before.
        var nonce = Guid.NewGuid().ToString("N")[..12];
        var (ping, pong) = ("PING:" + nonce, "PONG:" + nonce);
        try
        {
            _paneTeams[sourceId] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude" };
            AddChild(sourceId, led.Descriptor.Id, "claude", Profiles.First(profile => profile.Agent == "claude"), "Send", DateTimeOffset.UtcNow);
            foreach (var pane in host.Panes) await StartAsync(pane);
            await unseen.StartAsync(CreateShellRequest(prompt, data), SmokeStart, headless: (100, 30));
            await BackAsync();
            await GreyedAsync("nothing picked");

            // A real selection. A pane that asks is greyed, and one its lead directs, a shell and the pane itself are not there.
            await target.Terminal!.WriteAsync("STATUS:state=blocked:kind=question\r");
            Must(await EventuallyAsync(() => target.PresenceState == PaneState.Blocked), "the fixture did not ask");
            // Through the program and not only drawn: once something is typed, the console host clears what it does not know of below that line at each new size.
            await source.Terminal!.WriteAsync(ping + "\r");
            await WaitForAsync(async () => (await source.Terminal.ReadScreenAsync()).Contains(pong));
            await SettledAsync();
            await source.Terminal.SelectAndReleaseAsync(ping, keep: true);
            var (menu, send) = await RightClickAsync();
            Must(send.IsEnabled, "it cannot be chosen with a selection");
            Must(Of(send, target) is { IsEnabled: false, KeyboardAcceleratorTextOverride: SendSelection.NeedsYou }, "a pane that asks is not greyed with its reason");
            Must(Of(send, unseen) is { IsEnabled: true }, "a pane of another tab is not offered");
            Must(Of(send, led) is null && Of(send, source) is null && Of(send, shell) is null, "a led sub-agent, a shell or the pane itself is listed");
            await HideAsync(menu);
            await target.Terminal.WriteAsync("STATUS:state=idle\r");
            Must(await EventuallyAsync(() => target.PresenceState != PaneState.Blocked), "the fixture went on asking");

            target.Terminal.Input += Sent;
            unseen.Terminal!.Input += Sent;
            var clipboard = await ClipboardAsync();
            await ChooseAsync(target);
            Must(await EventuallyAsync(() => sent.Count > 0) && await HeldByAsync(target), "the pane beside did not get the text and the keyboard");
            Must(sent.SequenceEqual([Pasted(ping)]), "the pane beside got something else: " + SentWords());
            await WaitForAsync(async () => (await target.Terminal.ReadScreenAsync()).Contains(ping));
            Must(!(await target.Terminal.ReadScreenAsync()).Contains(pong), "the text was sent");
            Must((await source.Terminal.ReadPickedAsync()).Selection == ping && await ClipboardAsync() == clipboard, "the selection was lost or the clipboard changed");
            // The program has it: an Enter of the user's own sends it.
            await target.Terminal.WriteAsync("\r");
            await WaitForAsync(async () => (await target.Terminal.ReadScreenAsync()).Contains(pong));

            // A program's own copy, its lines kept, into a tab whose terminal loads only now.
            sent.Clear();
            await BackAsync();
            await source.Terminal.ClearSelectionAsync();
            await CopiedByProgramAsync(lines, asked: true);
            await ChooseAsync(unseen);
            Must(await EventuallyAsync(() => sent.Count > 0, 10000) && SelectedHost == away && await HeldByAsync(unseen), "the pane of a tab never shown did not get the text and the keyboard");
            Must(sent.SequenceEqual([Pasted(lines)]), "the pane of a tab never shown got something else: " + SentWords());

            // A prompt that takes no pastes gets no part of several lines.
            sent.Clear();
            clipboard = await ClipboardAsync();
            LastNotice = null;
            await target.Terminal.RenderAsync("\u001b[?2004l");
            await BackAsync();
            await ChooseAsync(target);
            await RefusedAsync("takes no line breaks", "several lines where they would be sent");
            Must(await ClipboardAsync() == clipboard, "a refusal changed the clipboard");

            // The same copy once something is typed; one from before a copy that was refused; and one nobody asked for.
            await BackAsync();
            var typed = source.UserInput.Count;
            await source.Terminal.PressKeyAsync("a");
            Must(await EventuallyAsync(() => source.UserInput.Count > typed), "a key did not count as typed");
            await GreyedAsync("a copy from before something was typed");
            await CopiedByProgramAsync(lines, asked: true);
            Must(await source.PickedTextAsync() == lines, "a program's copy is no picked text for Consult");
            await RefusedCopyAsync();
            await GreyedAsync("a copy from before one that was refused");
            await CopiedByProgramAsync("printed", asked: false);
            await GreyedAsync("a copy nobody asked for");

            // Find's match, as it stands, in a terminal made narrower, and once the query is erased with find left open.
            await SettledAsync();
            await source.Terminal.PressLeftAsync();
            Must(await source.Terminal.FindAsync(ping) && await source.Terminal.EvaluateForCheckAsync("window.sic.selection()") == "\"" + ping + "\"", "find selected no match");
            await GreyedAsync("find's match");
            // Nor does Ctrl+Shift+C take it.
            var (copied, clipboardBefore) = (source.LastCopied, await ClipboardAsync());
            Must(await source.Terminal.PressKeyAsync("C", ctrl: true, shift: true), "Ctrl+Shift+C was not taken");
            await Task.Delay(200);
            Must(source.LastCopied == copied && await ClipboardAsync() == clipboardBefore && await source.Terminal.EvaluateForCheckAsync("window.sic.selection()") == "\"" + ping + "\"", "Ctrl+Shift+C took find's match");
            var columns = source.Terminal.Grid.Columns;
            source.Terminal.Width = source.Terminal.ActualWidth * 0.8;
            Must(await EventuallyAsync(() => source.Terminal.Grid.Columns < columns), "the terminal did not get narrower");
            await GreyedAsync("find's match in a narrower terminal");
            source.Terminal.Width = double.NaN;
            Must(await EventuallyAsync(() => source.Terminal.Grid.Columns == columns), "the terminal did not get its width back");
            await source.Terminal.FindAsync("");
            Must(await source.Terminal.EvaluateForCheckAsync("window.sic.selection()") == "\"\"", "find's match stayed selected with its query erased");
            await GreyedAsync("find's match of a query erased since");
            await source.Terminal.ClearFindAsync();
            await SettledAsync();

            // Started again while the menu is open, the pane is not the one that was chosen.
            await source.Terminal.SelectAndReleaseAsync(ping, keep: true);
            LastNotice = null;
            var before = await OpenOnAsync(target);
            await target.Terminal.StopAsync();
            await WaitForAsync(() => Task.FromResult(!target.IsRunning));
            await StartAsync(target);
            target.Terminal!.Input += Sent;
            await PickAsync(before);
            await RefusedAsync("started again", "a pane started again since the menu opened");
            Must(!(await target.Terminal.ReadScreenAsync()).Contains(nonce), "the program started since got the text");

            // A sub-agent the user has is offered. Back with its lead by the click, or as the text is about to be written, it gets nothing and stays with its lead.
            var turns = _paneTeams[led.Descriptor.Id].Turns!;
            turns.TakeOver();
            led.Terminal!.Input += Sent;
            await BackAsync();
            await SettledAsync();
            await source.Terminal.SelectAndReleaseAsync(ping, keep: true);
            LastNotice = null;
            var taken = await OpenOnAsync(led);
            turns.HandBack();
            await PickAsync(taken);
            await RefusedAsync("lead's control", "a sub-agent handed back since the menu opened");
            var budget = TimeSpan.FromSeconds(5);
            var late = await led.Terminal.InsertExactAsync("late", () => Task.FromResult(turns.Control == ChildControl.User), () => true, () => true, budget);
            Must(late == ExactInsert.Refused && sent.Count == 0 && turns.Control == ChildControl.Lead, $"text for a sub-agent its lead has was not refused as it was to be written: {late}, {turns.Control}, {SentWords()}");
            Must(await led.Terminal.ProbeInsertAsync("probe", budget) == ExactInsert.Ready && sent.Count == 0, "a probe put text in");
            // Handed back while another write holds the terminal, with the text waiting behind it.
            turns.TakeOver();
            using (var hold = new ManualResetEventSlim())
            {
                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var first = led.Terminal.WriteGuardedAsync("", () => { held.TrySetResult(); hold.Wait(TimeSpan.FromSeconds(5)); return true; });
                await held.Task;
                var waiting = led.Terminal.InsertExactAsync("waiting", () => Task.FromResult(turns.Control == ChildControl.User), () => true, () => true, budget);
                await Task.Delay(300);
                Must(!waiting.IsCompleted, "text did not wait for a write before it");
                turns.HandBack();
                hold.Set();
                await first;
                Must(await waiting == ExactInsert.Refused && sent.Count == 0 && turns.Control == ChildControl.Lead, "text that waited went to a sub-agent handed back meanwhile");
            }
            // Handed back while the page makes the paste.
            turns.TakeOver();
            Must(await led.Terminal.InsertExactAsync("between", () => Task.FromResult(true), () => { turns.HandBack(); return turns.Control == ChildControl.User; }, () => true, budget) == ExactInsert.Refused && sent.Count == 0, "text went to a sub-agent handed back as its paste was made");
            Must(await led.Terminal.InsertExactAsync("moved", () => Task.FromResult(true), () => true, () => false, budget) == ExactInsert.Changed && sent.Count == 0, "text went to a pane that was in another run or conversation by the time it was written");
            // The program stops taking pastes, or leaves its own screen, while what allows the text is still looked at: the paste is judged after that, not before.
            foreach (var (mode, onOwnScreen, expected) in new[] { ("\u001b[?2004l", false, ExactInsert.NoPaste), ("\u001b[?1049l", true, ExactInsert.NoScreen) })
            {
                await led.Terminal.RenderAsync("\u001b[?1049h\u001b[?2004h");
                await WaitForAsync(async () => await led.Terminal.ProbeInsertAsync("one\ntwo", budget, onOwnScreen: true) == ExactInsert.Ready);
                var gone = await led.Terminal.InsertExactAsync("one\ntwo", async () => { await led.Terminal.RenderAsync(mode); await Task.Delay(100); return true; }, () => true, () => true, budget, onOwnScreen);
                Must(gone == expected && sent.Count == 0, $"a paste made for a program that takes none any more was not refused: {gone}, {SentWords()}");
            }
            await led.Terminal.RenderAsync("\u001b[?1049l\u001b[?2004l");
            // Its program ended: nothing is written, and that is no success.
            await led.Terminal.StopAsync();
            Must(await led.Terminal.InsertExactAsync("ended", () => Task.FromResult(true), () => true, () => true, budget) == ExactInsert.NotWritten && sent.Count == 0, "text for a program that has ended was said to be in");
        }
        finally
        {
            foreach (var pane in new[] { target, unseen, led }) if (pane.Terminal is { } terminal) terminal.Input -= Sent;
            foreach (var each in new[] { away, host }) if (_open.ContainsKey(each.Item)) await CloseTabAsync(each.Item, decided: true);
            foreach (var id in new[] { sourceId, led.Descriptor.Id }) _paneTeams.Remove(id);
            _comms.Forget(sourceId);
            if (shownBefore is not null && _tabs.TabItems.Contains(shownBefore.Item)) _tabs.SelectedItem = shownBefore.Item;
        }
        await ShutAsync("the check");
    }
}
