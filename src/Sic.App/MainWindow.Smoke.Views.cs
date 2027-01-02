using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;

namespace Sic.App;

/// <summary>The smoke test's check that a pane's view can change over a terminal that writes all the while, and nothing of the session with it.</summary>
internal sealed partial class MainWindow
{
    /// <summary>An app view with nothing in it but a box to type in. For the smoke alone: no pane is given one otherwise.</summary>
    private sealed class SmokeAppSurface : IPaneAppSurface
    {
        private readonly Grid _surface;

        internal SmokeAppSurface(Microsoft.UI.Xaml.Media.Brush background)
        {
            _surface = new Grid { Background = background, AllowDrop = false };
            _surface.Children.Add(Box);
        }

        internal TextBox Box { get; } = new() { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12) };
        internal bool Covered { get; private set; } = true;

        public FrameworkElement Element => _surface;
        public UIElement? KeyboardStop => Box;

        public Task FocusInputAsync()
        {
            Box.Focus(FocusState.Programmatic);
            return Task.CompletedTask;
        }

        public void Cover(bool covered)
        {
            Covered = covered;
            AutomationProperties.SetAccessibilityView(Box, covered ? AccessibilityView.Raw : AccessibilityView.Content);
        }
    }

    /// <summary>
    /// One pane whose program writes without a pause, its view changed a hundred times. Under the app view the terminal takes no press, drop, Tab or
    /// keyboard, and stays loaded, visible and at its size, its page still parsing what it is given. Afterwards it is the same terminal with the same
    /// process, in the same run, its pseudoconsole was never resized, no output was lost, and all the program wrote last is on its screen.
    /// </summary>
    private async Task CheckViewFlipsAsync(string data)
    {
        const int Flips = 100;
        var shownBefore = SelectedHost;
        var stop = Path.Combine(data, "views-stop-" + Guid.NewGuid().ToString("N"));
        // It counts its lines, and says how many there were once it is told to stop.
        var script = "$n = 0; [Console]::WriteLine('READY'); while (-not (Test-Path -LiteralPath '" + stop.Replace("'", "''") + "')) { foreach ($i in 1..40) { $n++; [Console]::WriteLine('line ' + $n) }; Start-Sleep -Milliseconds 5 }; "
            + "[Console]::WriteLine('ENDED after ' + $n); [Console]::ReadLine()";
        var saved = new SavedPane(Guid.NewGuid().ToString("N"), "shell", "View smoke", data, "");
        var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "View smoke", [saved]), select: true);
        var pane = host.Panes[0];
        void Must(bool held, string what) { if (!held) throw new InvalidOperationException($"A pane's view changed over a writing terminal: {what} (view={pane.Views.Mode}, terminal has the keyboard={pane.Terminal?.HasFocus})."); }
        try
        {
            Must(pane.Views is { IsPreview: true, Terminal: null }, "a pane that was not started does not show its page");
            await pane.StartAsync(CreateShellRequest(["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script], data), SmokeStart);
            var (views, terminal) = (pane.Views, pane.Terminal!);
            Must(views is { IsPreview: false } && ReferenceEquals(views.Terminal, terminal), "its terminal did not take the place of its page");
            await TerminalsAtRestAsync([pane]);
            GoToPane(pane);
            Must(await EventuallyAsync(() => _activePane == pane && terminal.HasFocus), "the terminal did not get the keyboard");

            // Asked for with no app view to show, and by a shell, it is a terminal still.
            pane.ShowAs(ViewMode.App);
            Must(pane.Descriptor.ViewMode == ViewMode.Terminal && views.Mode == ViewMode.Terminal, "a shell was given an app view");
            views.Show(ViewMode.App);
            Must(views.Mode == ViewMode.Terminal && terminal.IsHitTestVisible && terminal.HasFocus, "an app view was shown where there is none");
            views.Show(ViewMode.Terminal);

            var surface = new SmokeAppSurface(_theme.Terminal);
            views.UseAppSurface(surface);
            Must(surface.Covered && terminal.IsHitTestVisible && await EventuallyAsync(() => surface.Element.IsLoaded), "an app view there is was shown unasked");
            var run = terminal.Run!;
            var before = (Run: pane.CurrentStamp, run.Identity, run.Resizes, views.Mounts, Size: SizeOf(pane));
            var (acks, written) = (terminal.OutputAcks, run.HandedOn);
            void Covered(bool covered)
            {
                var target = terminal.FocusTarget;
                Must((terminal.IsHitTestVisible, terminal.AllowDrop, target.IsTabStop) == (!covered, !covered, !covered), covered ? "the covered terminal takes a press, a drop or the Tab key" : "the terminal shown takes no press, drop or Tab key");
                Must((AutomationProperties.GetAccessibilityView(target) == AccessibilityView.Raw) == covered && surface.Covered == !covered, "a screen reader finds the view that is covered, or not the one shown");
                Must(terminal.Visibility == Visibility.Visible && target.Visibility == Visibility.Visible && terminal.IsLoaded && target.IsLoaded && target.CoreWebView2 is not null, "the terminal was hidden or taken out of the window");
            }
            for (var flip = 1; flip <= Flips; flip++)
            {
                var app = flip % 2 == 1;
                views.Show(app ? ViewMode.App : ViewMode.Terminal);
                Must(views.Mode == (app ? ViewMode.App : ViewMode.Terminal), "it did not change");
                Covered(app);
                if (flip <= 2) Must(await EventuallyAsync(() => surface.Box.FocusState != FocusState.Unfocused == app && terminal.HasFocus != app), "the keyboard did not go with the view");
                await Task.Delay(flip % 10 == 0 ? 60 : 5);
                Must(SizeOf(pane) == before.Size, $"the terminal went from {before.Size} to {SizeOf(pane)}");
            }
            // Covered for longer than a page is waited for, it is given its output and parses it all the same.
            views.Show(ViewMode.App);
            var (acksCovered, writtenCovered) = (terminal.OutputAcks, run.HandedOn);
            Must(await EventuallyAsync(() => terminal.OutputAcks > acksCovered + 3 && run.HandedOn > writtenCovered), "the covered terminal's page stopped");
            // Nothing the user did reaches the program there, in whatever way it was still on its way. What the terminal answers does.
            int typed = 0, replies = 0, drops = 0;
            terminal.Input += input => { if (input.IsUserInput) typed++; else if (input.Data.EndsWith('R')) replies++; };
            terminal.Dropped += (_, _) => drops++;
            var dropped = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dropped.SetText("dropped");
            await terminal.SendFromRendererAsync("typed");
            await terminal.PasteAsync("pasted");
            await terminal.OnDropAsync(dropped.GetView());
            var patience = TimeSpan.FromSeconds(5);
            Must(!await terminal.InsertAsync("inserted") && await terminal.ProbeInsertAsync("inserted", patience) == ExactInsert.NotWritten
                && await terminal.InsertExactAsync("inserted", () => Task.FromResult(true), () => true, () => true, patience) == ExactInsert.NotWritten, "text was put in a prompt that is covered");
            await terminal.RenderAsync("\e[6n");
            Must(await EventuallyAsync(() => replies > 0) && (typed, drops) == (0, 0), $"the covered terminal took {typed} inputs and {drops} drops, and gave {replies} answers");
            await File.WriteAllTextAsync(stop, "");
            await WaitForAsync(async () => (await terminal.ReadScreenAsync()).Contains("ENDED after"));
            views.Show(ViewMode.Terminal);
            Covered(false);
            Must(await EventuallyAsync(() => terminal.HasFocus), "the terminal did not get the keyboard back");
            var screen = await terminal.ReadScreenAsync();
            var count = System.Text.RegularExpressions.Regex.Match(screen, @"ENDED after (\d+)") is { Success: true } ended ? int.Parse(ended.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
            Must(count > 0 && Enumerable.Range(count - 4, 5).All(line => screen.Contains("line " + line, StringComparison.Ordinal)), "the program's last lines are not on the screen: " + screen);
            Must(terminal.LostOutputs == 0 && terminal.LostOutputBytes == 0 && !terminal.Headless, $"{terminal.LostOutputBytes} bytes of output were lost");
            Must(terminal.OutputAcks > acks && run.HandedOn > written, "the page took no output meanwhile");
            Must(ReferenceEquals(pane.Terminal, terminal) && ReferenceEquals(views.Terminal, terminal) && views.Mounts == before.Mounts, "it has another terminal");
            Must(ReferenceEquals(terminal.Run, run) && run.IsRunning && run.Identity == before.Identity && pane.CurrentStamp == before.Run, "it is in another run");
            Must(run.Resizes == before.Resizes && SizeOf(pane) == before.Size, $"its pseudoconsole was resized {run.Resizes - before.Resizes} times");
            // Shown again, it takes what the user does as before.
            await terminal.SendFromRendererAsync("x");
            Must(await EventuallyAsync(() => typed == 1), "the terminal shown again takes no input");
            // The app view goes, and another comes, while one is to be shown: the keyboard goes along as when the view is changed.
            Must(await terminal.InsertExactAsync("y", () => Task.FromResult(true), () => true, () => true, patience) == ExactInsert.Inserted, "text did not go in the prompt of the terminal shown again");
            // Covered once the page has made the paste, and before it is written.
            var typedBefore = typed;
            Must(await terminal.InsertExactAsync("z", () => Task.FromResult(true), () => { views.Show(ViewMode.App); return true; }, () => true, patience) == ExactInsert.Changed && typed == typedBefore, "text went to a terminal that was covered before it was written");
            Must(await EventuallyAsync(() => surface.Box.FocusState != FocusState.Unfocused), "the app view did not get the keyboard");
            views.UseAppSurface(null);
            Must(surface.Covered && terminal.IsHitTestVisible && await EventuallyAsync(() => terminal.HasFocus), "the terminal did not get the keyboard of an app view that went");
            var next = new SmokeAppSurface(_theme.Terminal);
            views.UseAppSurface(next);
            Must(views.Mode == ViewMode.App && !next.Covered && !terminal.IsHitTestVisible && await EventuallyAsync(() => next.Box.FocusState != FocusState.Unfocused && !terminal.HasFocus), "an app view that came while it was wanted did not get the keyboard");
            views.UseAppSurface(null);
            Must(await EventuallyAsync(() => terminal.HasFocus), "the terminal did not get the keyboard back at the end");
        }
        finally
        {
            if (_open.ContainsKey(host.Item)) await CloseTabAsync(host.Item, decided: true);
            if (shownBefore is not null && _tabs.TabItems.Contains(shownBefore.Item)) _tabs.SelectedItem = shownBefore.Item;
            try { File.Delete(stop); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
