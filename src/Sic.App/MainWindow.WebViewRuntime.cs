using Sic.Core.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

/// <summary>
/// A PC without the WebView2 Runtime (<see cref="WebViewRuntime"/>), such as a fresh Windows Sandbox: SicTerm opens, and one notice
/// says what is missing, with Microsoft's download page and Retry. It comes at launch and in place of the error of anything that
/// failed for want of the runtime, and stays, coming back after any notice that takes its place, until its X or until Retry finds
/// the runtime. A pane that did not start says so on its own page too, with the same download button.
/// </summary>
internal sealed partial class MainWindow
{
    private string BrowserDirectory => Path.Combine(_options.DataDirectory, "WebView2");
    private int _runtimeNoticeGeneration = -1;
    /// <summary>The runtime's notice, until its X or until the browser runs; null when there is none to show.</summary>
    private WebViewRuntimeNotice? _runtimeNotice;
    private readonly WebViewRuntimeRetry _runtimeRetry = new();
    /// <summary>The welcome was due or asked for while the runtime was missing; Retry opens it once there is one.</summary>
    private bool _welcomeWaitsForRuntime;

    /// <summary>Whether the window's notice is the runtime's now; for verification.</summary>
    internal bool RuntimeNoticeShown => _notice.IsOpen && _noticeGeneration == _runtimeNoticeGeneration;

    /// <summary>
    /// Brings up the browser every terminal runs in, at launch, so the first session does not wait for it, and shows the notice
    /// when there is none to bring up.
    /// </summary>
    private void StartBrowser()
    {
        _notice.CloseButtonClick += (_, _) => { if (_noticeGeneration == _runtimeNoticeGeneration) _runtimeNotice = null; };
        _notice.Closed += (_, _) =>
        {
            if (_runtimeNotice is not null) DispatcherQueue.TryEnqueue(() => { if (_runtimeNotice is { } waiting && !_notice.IsOpen) ShowRuntimeNotice(waiting); });
        };
        if (!TerminalView.WarmUp(BrowserDirectory)) ShowRuntimeNotice(WebViewRuntimeNotice.Plain);
    }

    private void ShowRuntimeNotice(WebViewRuntimeNotice notice)
    {
        if (_closing) return;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 12) };
        if (notice.Download)
        {
            var download = Theme.TextButton(WebViewRuntime.DownloadButton, WebViewRuntime.Page.AbsoluteUri);
            download.Click += (_, _) => OpenWebPage(WebViewRuntime.Page);
            actions.Children.Add(download);
        }
        // A notice that comes up while a check is under way shows it too.
        var retry = Theme.TextButton(_runtimeRetry.Checking ? WebViewRuntime.CheckingButton : WebViewRuntime.RetryButton);
        retry.IsEnabled = !_runtimeRetry.Checking;
        retry.Click += async (_, _) =>
        {
            retry.IsEnabled = false; retry.Content = WebViewRuntime.CheckingButton;
            await RetryRuntimeAsync();
        };
        actions.Children.Add(retry);
        ShowNotice(InfoBarSeverity.Error, notice.Title, notice.Text, null, brief: false, content: actions);
        _runtimeNotice = notice;
        _runtimeNoticeGeneration = _noticeGeneration;
    }

    /// <summary>
    /// Retry: looks for the runtime again and waits until its browser is up, with no restart needed. Only then do the panes that did
    /// not start lose their warning, and a welcome that waited open. Still missing, or a browser that fails for another reason, is
    /// said in the notice, unless its X was clicked meanwhile. A second Retry while one checks does nothing.
    /// </summary>
    internal async Task RetryRuntimeAsync()
    {
        if (_closing || await _runtimeRetry.RunAsync(TryBrowserAsync, TerminalView.LoadBudget, _runtimeRetryEnd.Token) is not { } check) return;
        Diagnostics.Log("webview2 runtime: Retry: " + check.Outcome + (check.Error is { } error ? ": " + error : ""));
        // The window can have closed while the browser started.
        if (_closing) return;
        if (check.Outcome != WebViewOutcome.Ready)
        {
            // Another notice that came up meanwhile is left alone; this one follows when it goes.
            if (_runtimeNotice?.After(check) is { } still) { if (RuntimeNoticeShown || !_notice.IsOpen) ShowRuntimeNotice(still); else _runtimeNotice = still; }
            return;
        }
        SettleRuntime();
        if (!_welcomeWaitsForRuntime) return;
        _welcomeWaitsForRuntime = false;
        _ = ShowWelcomeAsync();
    }

    // Ends a Retry under way as the window closes.
    private readonly CancellationTokenSource _runtimeRetryEnd = new();
    // The terminal a Retry loads out of sight, while it does.
    private TerminalView? _runtimeProbe;

    /// <summary>
    /// Loads a terminal's page in a collapsed corner of the window, as TerminalViewPool does, and lets it go: the browser's environment
    /// is made without starting the browser, so one that cannot start (its folder blocked, December 26, 2026) is found only by a
    /// page that does not come. <paramref name="ends"/> covers all of it, a terminal's own time for its page in all: the environment, the
    /// view joining the window and the page.
    /// </summary>
    private async Task TryBrowserAsync(CancellationToken ends)
    {
        try { await TerminalView.EnvironmentAsync(BrowserDirectory).WaitAsync(ends); }
        catch (OperationCanceledException) { TerminalView.ForgetStalledEnvironment(BrowserDirectory); throw; }
        ends.ThrowIfCancellationRequested();
        var view = _runtimeProbe = new TerminalView(BrowserDirectory);
        var corner = new Grid { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        corner.Children.Add(view);
        _root.Children.Add(corner);
        try { await view.WaitForPageAsync(ends); }
        finally
        {
            // A Retry after this one's time ran out may have its own by now.
            if (ReferenceEquals(_runtimeProbe, view)) _runtimeProbe = null;
            // Closed meanwhile, the window is not touched again.
            if (!_closing) { _root.Children.Remove(corner); corner.Children.Clear(); }
            try { await view.DisposeAsync(); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("webview2 runtime: the page tried did not close: " + exception.Message); }
        }
    }

    /// <summary>The window is closing: a Retry under way ends, whatever it waits for, and its terminal goes while the window is still there.</summary>
    private void EndRuntimeRetry()
    {
        _runtimeRetryEnd.Cancel();
        if (_runtimeProbe is { } probe) _ = probe.DisposeAsync();
    }

    /// <summary>A terminal runs while the notice is still wanted: the runtime was installed, and Start clicked rather than Retry.</summary>
    private void SettleRuntimeIfRunning(SessionPane pane)
    {
        if (_runtimeNotice is not null && !_closing && pane is { IsRunning: true, Terminal.Ready.IsCompletedSuccessfully: true }) SettleRuntime();
    }

    /// <summary>The browser is up: the notice says so, briefly unless other failures were listed under it, and the panes' warnings go.</summary>
    private void SettleRuntime()
    {
        var others = _runtimeNotice?.Others ?? "";
        _runtimeNotice = null;
        if (others.Length > 0) ShowNotice(InfoBarSeverity.Warning, WebViewRuntime.FoundTitle, WebViewRuntime.Found + "\n" + others, null, brief: false);
        else if (RuntimeNoticeShown || !_notice.IsOpen) NotifyBriefly(WebViewRuntime.FoundTitle, WebViewRuntime.Found);
        _terminalPool?.Invalidate();
        foreach (var pane in AllPanes.ToList()) pane.ForgetRuntimeWarning();
    }

    /// <summary>Opens one of SicTerm's own https pages in the default browser.</summary>
    private void OpenWebPage(Uri page)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Diagnostics.Log("page " + page + ": " + exception.Message);
            ShowError("The page did not open: " + page.AbsoluteUri);
        }
    }
}
