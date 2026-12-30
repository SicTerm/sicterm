using System.Globalization;
using Sic.Core.Terminals;

namespace Sic.Core.Shell;

/// <summary>A terminal, or the welcome, that could not open because this PC has no WebView2 Runtime. Its message is the one a notice shows.</summary>
public sealed class WebViewRuntimeMissingException() : InvalidOperationException(WebViewRuntime.Missing);

/// <summary>
/// The Microsoft Edge WebView2 Runtime, which draws every terminal and the welcome. Windows 11 comes with it; Windows Sandbox,
/// some Server and LTSC installs and a PC it was removed from do not have it. Whether it is missing, and what SicTerm says then.
/// The wording states facts and never addresses the reader.
/// </summary>
public static class WebViewRuntime
{
    /// <summary>Microsoft's own download page for it, the one address the Download button opens.</summary>
    public static readonly Uri Page = new("https://developer.microsoft.com/en-us/microsoft-edge/webview2/");

    public const string Title = "WebView2 Runtime not found";
    public const string Missing = "SicTerm requires the Microsoft Edge WebView2 Runtime to show terminals, and this PC does not have it.";
    /// <summary>The notice after a Retry that found nothing new.</summary>
    public const string StillMissing = "The Microsoft Edge WebView2 Runtime is still not installed on this PC. SicTerm requires it to show terminals.";
    public const string DownloadButton = "Download from Microsoft";
    public const string RetryButton = "Retry";
    public const string CheckingButton = "Checking…";
    /// <summary>The runtime is there and its browser did not start; the error follows.</summary>
    public const string FailedTitle = "WebView2 did not start";
    /// <summary>A browser that did not come up and gave no error: WinUI's control swallows it and is left without one.</summary>
    public const string BrowserFailed = "The WebView2 Runtime is installed, but its browser did not start.";
    /// <summary>A browser that neither came up nor failed in the time a Retry gives it.</summary>
    public static string BrowserTimedOut(TimeSpan limit) => "The WebView2 Runtime is installed, but its browser did not start within " + StartConflict.Elapsed(limit) + ".";
    /// <summary>The browser drew a terminal, and the process of it that did is gone.</summary>
    public const string PageGone = "The WebView2 process that shows this terminal ended.";
    /// <summary>
    /// Whether a page is gone for good with the process that failed, by the name of its CoreWebView2ProcessFailedKind: the browser's own, or the one that drew the page, which nothing loads again.
    /// One that does not answer may yet, and the browser starts its helpers (graphics, network) again by itself.
    /// </summary>
    public static bool EndsPage(string failedKind) => failedKind is "BrowserProcessExited" or "RenderProcessExited";
    public const string FoundTitle = "WebView2 Runtime found";
    public const string Found = "Terminals can start now.";

    // HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND): what the loader answers when no runtime is installed. The WinRT library WinUI
    // uses has no exception type of its own for it (WebView2RuntimeNotFoundException is the Win32 .NET library's).
    private const int NotFound = unchecked((int)0x80070002);

    /// <summary>
    /// Whether the runtime is missing, by <paramref name="version"/>, the loader's own lookup of the installed version: no version,
    /// or not found. Any other failure says nothing of the runtime and is not taken for it: the browser is started then, and its
    /// own error is the one reported. A file not found that names a file is a file of SicTerm's, not the runtime.
    /// </summary>
    public static bool IsMissing(Func<string?> version)
    {
        try { return string.IsNullOrWhiteSpace(version()); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return exception.HResult == NotFound && exception is not FileNotFoundException { FileName.Length: > 0 };
        }
    }

    // An error reaches a notice as text, its callers putting the session's name before it, so the runtime's is told by its whole
    // sentence at the end of a line, never by a word in the middle of one.
    private static bool IsRuntimeLine(string line) => line.TrimEnd().EndsWith(Missing, StringComparison.Ordinal);

    /// <summary>Whether an error's text has a line that ends in <see cref="WebViewRuntimeMissingException"/>'s message.</summary>
    public static bool Mentions(string? text) => text?.Split('\n').Any(IsRuntimeLine) == true;

    /// <summary>
    /// The runtime's notice for an error's text, null when no line of it is the runtime's. One such line is kept as it is, since it
    /// names the session; several (Resume all lists every pane) become one that counts them. Every other line is kept, in order.
    /// </summary>
    public static WebViewRuntimeNotice? NoticeFor(string? text)
    {
        var lines = (text ?? "").Split('\n');
        var runtime = lines.Where(IsRuntimeLine).ToList();
        if (runtime.Count == 0) return null;
        return new(Title, runtime.Count == 1 ? runtime[0].TrimEnd() : runtime.Count.ToString(CultureInfo.InvariantCulture) + " sessions did not start: " + Missing,
            string.Join('\n', lines.Where(line => !IsRuntimeLine(line))));
    }
}

/// <summary>What the runtime's notice says: its own line, and under it the <paramref name="Others"/>, lines about anything else that failed with it.</summary>
/// <param name="Download">Whether the notice offers Microsoft's page: not where the runtime is there and its browser failed.</param>
public sealed record WebViewRuntimeNotice(string Title, string Line, string Others = "", bool Download = true)
{
    /// <summary>The notice for a missing runtime and nothing else.</summary>
    public static readonly WebViewRuntimeNotice Plain = new(WebViewRuntime.Title, WebViewRuntime.Missing);

    public string Text => Others.Length == 0 ? Line : Line + "\n" + Others;

    /// <summary>The notice after a Retry, the other failures still under it; null once the browser runs.</summary>
    public WebViewRuntimeNotice? After(WebViewCheck check) => check.Outcome switch
    {
        WebViewOutcome.Ready => null,
        WebViewOutcome.Missing => this with { Title = WebViewRuntime.Title, Line = WebViewRuntime.StillMissing, Download = true },
        _ => this with { Title = WebViewRuntime.FailedTitle, Line = check.Error ?? "", Download = false }
    };
}

/// <summary>How a Retry ended: the browser runs, there is still no runtime, or the runtime is there and the browser did not start.</summary>
public enum WebViewOutcome { Ready, Missing, Failed }

/// <summary>A Retry's end, with the browser's own error where it failed.</summary>
public sealed record WebViewCheck(WebViewOutcome Outcome, string? Error = null);

/// <summary>
/// Retry: one check at a time, over when the browser's start has ended one way or the other or its time has run out, whatever part of
/// it stalled. Used on the window's thread.
/// </summary>
public sealed class WebViewRuntimeRetry
{
    public bool Checking { get; private set; }

    /// <summary>
    /// Waits up to <paramref name="limit"/> for the whole of <paramref name="start"/>, the browser's start, and says how it ended. Its token
    /// ends with the limit or with <paramref name="closing"/>, the window's close; one that does not heed it is not waited for. Null when
    /// there is nothing to say: a check was under way already, and nothing was started, or the window closed.
    /// </summary>
    public async Task<WebViewCheck?> RunAsync(Func<CancellationToken, Task> start, TimeSpan limit, CancellationToken closing = default)
    {
        if (Checking) return null;
        Checking = true;
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(closing);
        ends.CancelAfter(limit);
        try { await start(ends.Token).WaitAsync(ends.Token); return new(WebViewOutcome.Ready); }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { return null; }
        // A terminal's own limit for its page can be the one that runs out first.
        catch (Exception exception) when (exception is TimeoutException || exception is OperationCanceledException && ends.IsCancellationRequested)
        {
            return new(WebViewOutcome.Failed, WebViewRuntime.BrowserTimedOut(limit));
        }
        catch (WebViewRuntimeMissingException) { return new(WebViewOutcome.Missing); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return new(WebViewOutcome.Failed, exception.Message); }
        finally { Checking = false; }
    }
}
