using System.Runtime.InteropServices;
using Sic.Core.Sessions;
using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A PC without the Microsoft Edge WebView2 Runtime: how it is told from other failures, and what SicTerm says.</summary>
public sealed class WebViewRuntimeTests
{
    private const int FileNotFound = unchecked((int)0x80070002);
    // A limit no check here reaches.
    private static readonly TimeSpan Ample = TimeSpan.FromMinutes(1);

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("131.0.2903.86", false)]
    [InlineData("132.0.2957.11 beta", false)]
    public void NoVersion_IsNoRuntime(string? version, bool missing) => Assert.Equal(missing, WebViewRuntime.IsMissing(() => version));

    /// <summary>The loader's answer with no runtime installed, as either exception .NET makes of its HRESULT.</summary>
    [Fact]
    public void NotFound_IsNoRuntime()
    {
        Assert.True(WebViewRuntime.IsMissing(() => throw new COMException("The system cannot find the file specified.", FileNotFound)));
        Assert.True(WebViewRuntime.IsMissing(() => throw new FileNotFoundException("The system cannot find the file specified.")));
        Assert.True(WebViewRuntime.IsMissing(() => throw Marshal.GetExceptionForHR(FileNotFound)!));
    }

    /// <summary>A runtime that is there but will not answer, and a file of SicTerm's own that is not, are not a missing runtime.</summary>
    [Fact]
    public void AnyOtherFailure_IsNotTakenForIt()
    {
        Assert.False(WebViewRuntime.IsMissing(() => throw new UnauthorizedAccessException()));
        Assert.False(WebViewRuntime.IsMissing(() => throw new COMException("Class not registered", unchecked((int)0x80040154))));
        Assert.False(WebViewRuntime.IsMissing(() => throw new FileNotFoundException("Could not load file or assembly.", "Microsoft.Web.WebView2.Core.Projection")));
    }

    [Fact]
    public void TheDownloadPage_IsMicrosofts_OverHttps()
    {
        Assert.Equal("https://developer.microsoft.com/en-us/microsoft-edge/webview2/", WebViewRuntime.Page.AbsoluteUri);
        Assert.Equal(Uri.UriSchemeHttps, WebViewRuntime.Page.Scheme);
    }

    /// <summary>Notices state facts: what is missing by its full name, never "you", and no exception's words.</summary>
    [Fact]
    public void TheWords_NameTheRuntime_AndNeverAddressTheReader()
    {
        Assert.Equal(WebViewRuntime.Missing, new WebViewRuntimeMissingException().Message);
        foreach (var text in new[] { WebViewRuntime.Missing, WebViewRuntime.StillMissing })
        {
            Assert.Contains("SicTerm requires", text);
            Assert.Contains("Microsoft Edge WebView2 Runtime", text);
        }
        foreach (var text in new[] { WebViewRuntime.Title, WebViewRuntime.Missing, WebViewRuntime.StillMissing, WebViewRuntime.FoundTitle, WebViewRuntime.Found, WebViewRuntime.FailedTitle, WebViewRuntime.BrowserFailed })
        {
            Assert.DoesNotMatch(@"(?i)\b(you|your|please)\b", text);
            Assert.DoesNotMatch("(?i)exception|0x8|HRESULT", text);
        }
    }

    /// <summary>Every wrapping of the error the window makes is still told for the runtime's; any other text is left to its own notice.</summary>
    [Fact]
    public void AWrappedError_IsTheRuntimesNotice()
    {
        var session = "The new PowerShell session did not start: " + new WebViewRuntimeMissingException().Message;
        Assert.Equal(new WebViewRuntimeNotice(WebViewRuntime.Title, session), WebViewRuntime.NoticeFor(session));
        Assert.Equal(WebViewRuntimeNotice.Plain, WebViewRuntime.NoticeFor(WebViewRuntime.Missing));
        Assert.True(WebViewRuntime.Mentions("The terminal did not start: " + WebViewRuntime.Missing));
        foreach (var other in new[] { null, "", "The terminal page failed to load: Unknown", "The page did not open: " + WebViewRuntime.Page.AbsoluteUri,
            // Said of something else, in the middle of a line: a tab can have any name.
            "Claude Code in “" + WebViewRuntime.Missing + "” did not start: its folder no longer exists." })
        {
            Assert.Null(WebViewRuntime.NoticeFor(other));
            Assert.False(WebViewRuntime.Mentions(other));
        }
    }

    /// <summary>Resume all's own message, with two panes stopped by the runtime among other failures: the two become one line and nothing else is lost.</summary>
    [Fact]
    public void ResumeAll_KeepsEveryOtherFailure()
    {
        const string folder = "Codex in “B” did not start: The folder this conversation ran in no longer exists: C:\\gone.";
        const string unreadable = "Grok in “D” did not start: The saved history could not be read.";
        var summary = ResumeAll.Summarize(new(4, 0, ["Claude Code in “A” did not start: " + WebViewRuntime.Missing, folder, "PowerShell in “C” did not start: " + WebViewRuntime.Missing, unreadable],
            0, 1, 2, false, 1, 1), limit: 4);
        var notice = WebViewRuntime.NoticeFor(summary.Message)!;
        Assert.Equal("2 sessions did not start: " + WebViewRuntime.Missing, notice.Line);
        Assert.Equal(new[]
        {
            folder, unreadable, "2 not started: the limit is 4 panes running at once, across all tabs.", "1 not linked to a saved conversation.",
            "1 not started: its agent is off in Settings → Agents.", "1 not started: its conversation was removed in its agent."
        }, notice.Others.Split('\n'));
        Assert.Equal(notice.Line + "\n" + notice.Others, notice.Text);

        // One pane keeps its name, and the others are still there.
        var one = WebViewRuntime.NoticeFor(folder + "\nClaude Code in “A” did not start: " + WebViewRuntime.Missing)!;
        Assert.Equal(("Claude Code in “A” did not start: " + WebViewRuntime.Missing, folder), (one.Line, one.Others));
    }

    /// <summary>The other failures stay under the notice through a Retry that did not help, and one that failed otherwise offers no download.</summary>
    [Fact]
    public void AfterRetry_TheNoticeSaysHowItEnded()
    {
        var notice = WebViewRuntimeNotice.Plain with { Others = "Codex in “B” did not start: no folder." };
        Assert.Null(notice.After(new(WebViewOutcome.Ready)));
        var missing = notice.After(new(WebViewOutcome.Missing))!;
        Assert.Equal((WebViewRuntime.Title, WebViewRuntime.StillMissing, notice.Others, true), (missing.Title, missing.Line, missing.Others, missing.Download));
        var failed = missing.After(new(WebViewOutcome.Failed, "Access is denied."))!;
        Assert.Equal((WebViewRuntime.FailedTitle, "Access is denied.", notice.Others, false), (failed.Title, failed.Line, failed.Others, failed.Download));
        Assert.True(failed.After(new(WebViewOutcome.Missing))!.Download);
    }

    /// <summary>A browser still starting is not one that runs, and a second Retry meanwhile starts nothing.</summary>
    [Fact]
    public async Task Retry_WaitsForTheBrowser_OneAtATime()
    {
        var retry = new WebViewRuntimeRetry();
        var browser = new TaskCompletionSource();
        var first = retry.RunAsync(_ => browser.Task, Ample);
        Assert.True(retry.Checking);
        Assert.False(first.IsCompleted);
        Assert.Null(await retry.RunAsync(_ => throw new InvalidOperationException("A second check started."), Ample));
        Assert.True(retry.Checking);
        browser.SetResult();
        Assert.Equal(new WebViewCheck(WebViewOutcome.Ready), await first);
        Assert.False(retry.Checking);
    }

    /// <summary>Only a browser that started is Ready; any failure, at once or later, says which, and Retry can be tried again after it.</summary>
    [Fact]
    public async Task Retry_NeverTakesAFailureForSuccess()
    {
        var retry = new WebViewRuntimeRetry();
        Assert.Equal(new WebViewCheck(WebViewOutcome.Missing), await retry.RunAsync(_ => Task.FromException(new WebViewRuntimeMissingException()), Ample));
        Assert.Equal(new WebViewCheck(WebViewOutcome.Failed, "Access is denied."), await retry.RunAsync(_ => throw new UnauthorizedAccessException("Access is denied."), Ample));
        var browser = new TaskCompletionSource();
        var later = retry.RunAsync(_ => browser.Task, Ample);
        browser.SetException(new IOException("The disk is full."));
        Assert.Equal(new WebViewCheck(WebViewOutcome.Failed, "The disk is full."), await later);
        browser = new TaskCompletionSource();
        browser.SetCanceled();
        Assert.Equal(WebViewOutcome.Failed, (await retry.RunAsync(_ => browser.Task, Ample))!.Outcome);
        Assert.Equal(WebViewOutcome.Ready, (await retry.RunAsync(_ => Task.CompletedTask, Ample))!.Outcome);
    }

    /// <summary>A start that never ends, heeding its token or not, runs out of time: the check says so, and Retry can be tried again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retry_RunsOutOfTime_AndCanBeTriedAgain(bool heeds)
    {
        var retry = new WebViewRuntimeRetry();
        var never = new TaskCompletionSource();
        var limit = TimeSpan.FromMilliseconds(100);
        var given = CancellationToken.None;
        var check = await retry.RunAsync(ends => { given = ends; return heeds ? never.Task.WaitAsync(ends) : never.Task; }, limit).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(new WebViewCheck(WebViewOutcome.Failed, WebViewRuntime.BrowserTimedOut(limit)), check);
        Assert.True(given.IsCancellationRequested);
        Assert.False(retry.Checking);
        // The notice that follows is one with Retry on it, not a missing runtime's.
        Assert.Equal((WebViewRuntime.FailedTitle, false), (WebViewRuntimeNotice.Plain.After(check!)!.Title, WebViewRuntimeNotice.Plain.After(check!)!.Download));
        Assert.Equal(WebViewOutcome.Ready, (await retry.RunAsync(_ => Task.CompletedTask, Ample))!.Outcome);
    }

    [Theory]
    [InlineData("BrowserProcessExited", true)]
    [InlineData("RenderProcessExited", true)]
    [InlineData("RenderProcessUnresponsive", false)]
    [InlineData("FrameRenderProcessExited", false)]
    [InlineData("GpuProcessExited", false)]
    [InlineData("UtilityProcessExited", false)]
    [InlineData("UnknownProcessExited", false)]
    public void OnlyTheBrowsersOwnProcessAndThePagesTakeAPageWithThem(string failedKind, bool ends) => Assert.Equal(ends, WebViewRuntime.EndsPage(failedKind));

    /// <summary>One limit for all of it: parts that each take less than the limit, and more together, run out of it.</summary>
    [Fact]
    public async Task Retry_HasOneLimit_ForEveryPart()
    {
        var parts = 0;
        var check = await new WebViewRuntimeRetry().RunAsync(async ends =>
        {
            for (; parts < 1000; parts++) await Task.Delay(50, ends);
        }, TimeSpan.FromMilliseconds(300)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(WebViewOutcome.Failed, check!.Outcome);
        Assert.InRange(parts, 0, 999);
    }

    /// <summary>The window's close ends a check whatever it waits for, at once and with nothing to say.</summary>
    [Fact]
    public async Task Retry_EndsWithTheWindow()
    {
        var retry = new WebViewRuntimeRetry();
        using var closing = new CancellationTokenSource();
        var never = new TaskCompletionSource();
        var check = retry.RunAsync(_ => never.Task, Ample, closing.Token);
        Assert.False(check.IsCompleted);
        closing.Cancel();
        Assert.Null(await check.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.False(retry.Checking);
    }
}
