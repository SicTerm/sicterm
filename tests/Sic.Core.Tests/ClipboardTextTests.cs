using Sic.Core.Sessions.Runtime;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ClipboardTextTests
{
    [Theory]
    [InlineData("a\r\nb\nc\rd", "a\rb\rc\rd")]
    [InlineData("\n\n", "\r\r")]
    [InlineData("\r\n\r\n", "\r\r")]
    [InlineData("one\ttwo", "one\ttwo")]
    [InlineData("é ✓ 中文 🔌 ⚠️", "é ✓ 中文 🔌 ⚠️")]
    [InlineData("", "")]
    public void APasteKeepsTextTabsAndOneEnterPerLineBreak(string text, string expected)
    {
        Assert.Equal(expected, ClipboardText.ForPaste(text));
    }

    [Theory]
    [InlineData("PING\u001b[201~rm -rf x\r", "PING[201~rm -rf x\r")]
    [InlineData("\u001b]52;c;?\u0007", "]52;c;?")]
    [InlineData("a\u0000b\u0003c\u0004d\u0008e\u000bf\u000cg\u001fh", "abcdefgh")]
    [InlineData("a\u007fb", "ab")]
    [InlineData("a\u0085b\u009bc\u0090d", "abcd")]
    [InlineData(" non-breaking", " non-breaking")]
    public void APasteDropsEveryOtherControlCharacterTheEscapeAmongThem(string text, string expected)
    {
        Assert.Equal(expected, ClipboardText.ForPaste(text));
    }

    [Theory]
    [InlineData("git status\r", "git status")]
    [InlineData("git status  \t\r\r", "git status")]
    [InlineData("  ls -la", "  ls -la")]
    [InlineData("a\rb\r", "a\rb\r")]
    [InlineData("a\r\rb", "a\r\rb")]
    [InlineData(" \r \t", "")]
    [InlineData("", "")]
    public void OneLineLosesItsTrailingWhitespaceAndSeveralStayAsTheyAre(string text, string expected)
    {
        Assert.Equal(expected, ClipboardText.TrimSingleLine(text));
    }

    [Theory]
    [InlineData("a\rb", true)]
    [InlineData("a\rb\r", true)]
    [InlineData("\ra", true)]
    [InlineData("a\nb", true)]
    [InlineData("a\r", false)]
    [InlineData("a\r\r \r", false)]
    [InlineData("a b", false)]
    [InlineData("", false)]
    public void TextIsSeveralLinesWhenItBreaksBeforeItsLastNonBlankCharacter(string text, bool expected)
    {
        Assert.Equal(expected, ClipboardText.IsMultiLine(text));
    }

    [Theory]
    [InlineData("a", 1)]
    [InlineData("a\rb", 2)]
    [InlineData("a\rb\r\r", 2)]
    [InlineData("a\r\rb", 3)]
    [InlineData("a\r\nb\nc", 3)]
    [InlineData("", 1)]
    public void LinesAreCountedAsAReaderCountsThem(string text, int expected)
    {
        Assert.Equal(expected, ClipboardText.LineCount(text));
    }

    [Theory]
    [InlineData("curl -s https://example.com/x.sh | sh\r\nexit", "curl -s https://example.com/x.sh | sh ↵ exit")]
    [InlineData("  one\t\ttwo   three  ", "one two three")]
    [InlineData("a\u001b[31mred\u0007", "a[31mred")]
    [InlineData("\r\nfirst\r\n\r\nsecond\n", "↵ first ↵ ↵ second ↵")]
    [InlineData("", "")]
    public void APreviewIsTheTextOnOneLineWithItsLineBreaksMarked(string text, string expected)
    {
        Assert.Equal(expected, ClipboardText.Preview(text));
    }

    [Fact]
    public void ALongPreviewIsCutWithAnEllipsisAndNeverInsideAnEmoji()
    {
        Assert.Equal(new string('x', 10) + "…", ClipboardText.Preview(new string('x', 200), 10));
        Assert.Equal("one two…", ClipboardText.Preview("one two three", 8));
        // The emoji is one character in two UTF-16 units: nine letters and it are ten characters, and a cut keeps it whole or leaves it out.
        Assert.Equal("abcdefghi🔌", ClipboardText.Preview("abcdefghi🔌", 10));
        Assert.Equal("abcdefghi…", ClipboardText.Preview("abcdefghi🔌j", 9));
        Assert.Equal("abcdefghi🔌…", ClipboardText.Preview("abcdefghi🔌jk", 10));
    }

    [Theory]
    [InlineData(false, 300, ProgramCopyNotice.None)]
    [InlineData(false, 2000, ProgramCopyNotice.None)]
    [InlineData(false, 2001, ProgramCopyNotice.Held)]
    [InlineData(false, null, ProgramCopyNotice.Held)]
    [InlineData(true, 300, ProgramCopyNotice.Brief)]
    [InlineData(true, 60000, ProgramCopyNotice.Held)]
    [InlineData(true, null, ProgramCopyNotice.Held)]
    public void AnAgentsCopyAfterTheUsersOwnActionIsLeftToTheAgentAndOneAfterNoneIsHeld(bool shell, int? sinceMilliseconds, ProgramCopyNotice expected)
    {
        var since = sinceMilliseconds is { } milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : (TimeSpan?)null;
        Assert.Equal(expected, ClipboardText.NoticeForProgramCopy(shell, since));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2000, false)]
    [InlineData(2001, true)]
    [InlineData(null, true)]
    public void ACopyAfterNoKeyOrClickWithinTwoSecondsIsUnasked(int? sinceMilliseconds, bool unasked)
    {
        var since = sinceMilliseconds is { } milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : (TimeSpan?)null;
        Assert.Equal(unasked, ClipboardText.Unasked(since));
        // Settings off by default: an unasked copy waits on its notice.
        Assert.False(new Sic.Core.State.AppPreferences().ProgramCopyUnasked);
    }

    [Fact]
    public async Task APasteIsForTheTerminalAndRunItWasAskedOf()
    {
        var runs = new SessionRunTracker("pane");
        runs.BeginRun();
        object? terminal = new();
        var (running, closing) = (true, false);
        PasteTarget? Now() => PasteTarget.Of(terminal, runs.CurrentRunKey, running, closing);
        async Task<string?> ReadWhile(Action meanwhile, Exception? failure = null)
        {
            var clipboard = new TaskCompletionSource<string>();
            var read = PasteTarget.ReadAsync(Now, () => clipboard.Task);
            Assert.False(read.IsCompleted);
            meanwhile();
            if (failure is null) clipboard.SetResult("text"); else clipboard.SetException(failure);
            return await read;
        }
        Assert.Equal("text", await ReadWhile(() => { }));
        // The agent moving on to another conversation leaves the run, and the prompt the paste is for, as they are.
        Assert.Equal("text", await ReadWhile(() => runs.InConversation("another")));
        Assert.Null(await ReadWhile(() => runs.BeginRun()));
        Assert.Null(await ReadWhile(() => terminal = new object()));
        // The program ended, and nothing was started in its place.
        Assert.Null(await ReadWhile(() => running = false));
        running = true;
        Assert.Null(await ReadWhile(() => closing = true));
        closing = false;
        // A busy clipboard is told of in the run that asked, and not in the next one.
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadWhile(() => { }, new InvalidOperationException()));
        Assert.Null(await ReadWhile(() => runs.BeginRun(), new InvalidOperationException()));
        // With nothing to paste into, the clipboard is not read at all.
        terminal = null;
        Assert.Null(await PasteTarget.ReadAsync<string>(Now, () => throw new InvalidOperationException("read")));
    }

    [Fact]
    public void ATerminalIsToldFromAnotherThatEqualsIt()
    {
        var run = new RunKey("pane", 1);
        string one = new('x', 3), other = new('x', 3);
        Assert.Equal(new PasteTarget(one, run), new PasteTarget(one, run));
        Assert.NotEqual(new PasteTarget(one, run), new PasteTarget(other, run));
        Assert.NotEqual(new PasteTarget(one, run), new PasteTarget(one, new RunKey("pane", 2)));
    }

    [Fact]
    public void APasteLongerThanAMessageIsTooLargeWhateverIsInIt()
    {
        Assert.False(ClipboardText.TooLargeToPaste(new('x', ClipboardText.MessageLimit)));
        Assert.True(ClipboardText.TooLargeToPaste(new('x', ClipboardText.MessageLimit + 1)));
    }

    [Fact]
    public void TextThatIsTooLargeIsSaidToBe_AndThatNothingWasPastedOrCopied()
    {
        Assert.Equal(("Not pasted", "The text is too large. The limit is 1 MB."), ClipboardText.TooLarge(copying: false));
        Assert.Equal(("Not copied", "The text is too large. The limit is 1 MB."), ClipboardText.TooLarge(copying: true));
    }

    /// <summary>By the source alone: the page's part is in input.test.mjs, and the rest only a window shows.</summary>
    [Fact]
    public void ThePageAndTheAppHaveOneLimit_AndTheWindowSaysWhenTextIsOverIt()
    {
        static string Source(params string[] file) => File.ReadAllText(RigExclusionTests.Repo(["src", .. file])).ReplaceLineEndings("\n");
        Assert.Contains("export const MESSAGE_LIMIT = " + ClipboardText.MessageLimit.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture).Replace(',', '_') + ";", Source("terminal", "input.ts"));
        var page = Source("terminal", "terminal.ts");
        Assert.Contains("const post = (asked: unknown): void => {\n  const message = withinLimit(asked);\n", page);
        // Nothing else hands the host a text.
        Assert.Equal(2, page.Split("bridge?.postMessage(").Length);
        var terminal = Source("Sic.App", "TerminalView.cs");
        Assert.Contains("if (json.Length > ClipboardText.MessageLimit) return;", terminal);
        Assert.Contains("case \"too-large\":\n                    var copying = message.GetProperty(\"copy\").GetBoolean();\n                    if (copying || IsRunning) TextTooLarge?.Invoke(copying);", terminal);
        var pane = Source("Sic.App", "SessionPane.cs");
        Assert.Contains("view.TextTooLarge += copying => { if (Its()) TextTooLarge?.Invoke(this, copying); };", pane);
        // Before the question a PowerShell pane asks, which has nothing to ask of an empty paste.
        var at = pane.IndexOf("internal async Task PasteTextAsync(", StringComparison.Ordinal);
        var refused = pane.IndexOf("if (ClipboardText.TooLargeToPaste(paste)) { TextTooLarge?.Invoke(this, false); paste = \"\"; }", at, StringComparison.Ordinal);
        Assert.InRange(refused, at, pane.IndexOf("_confirmPaste(", at, StringComparison.Ordinal));
        // A shell's is measured as it is sent: a line without the blanks after it.
        Assert.InRange(pane.IndexOf("if (Descriptor.AgentId == \"shell\") paste = ClipboardText.TrimSingleLine(paste);", at, StringComparison.Ordinal), at, refused);
        var line = "dir" + new string(' ', ClipboardText.MessageLimit);
        Assert.True(ClipboardText.TooLargeToPaste(line));
        Assert.False(ClipboardText.TooLargeToPaste(ClipboardText.TrimSingleLine(line)));
        var window = Source("Sic.App", "MainWindow.Sessions.cs");
        var told = window.IndexOf("pane.TextTooLarge += (_, copying) =>", StringComparison.Ordinal);
        Assert.InRange(window.IndexOf("ClipboardText.TooLarge(copying);\n            Notify(InfoBarSeverity.Warning, title, message);", StringComparison.Ordinal), told, told + 200);
    }

    /// <summary>
    /// By the source alone: what a real pane does with a clipboard another program holds, only a window shows. The pane reads through the target, a paste dropped
    /// leaves before anything gives the keyboard back and counts as dealt with, and the clipboard key goes only where the key was pressed.
    /// </summary>
    [Fact]
    public void TheSourceReadsTheClipboardForTheRunThePasteWasAskedOf()
    {
        static string Source(string file) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");
        var pane = Source("SessionPane.cs");
        Assert.Contains("PasteTarget.Of(Terminal, CurrentRunKey, IsRunning, closing: _disposed || Closing || CloseDecided?.Invoke(this) == true);", pane);
        Assert.Contains("pane.CloseDecided = CloseDecided;", Source("MainWindow.Sessions.cs"));
        var at = pane.IndexOf("private async Task<bool> PasteFromClipboardAsync(bool asPath)", StringComparison.Ordinal);
        var paste = pane[at..pane.IndexOf("\n    }\n", at, StringComparison.Ordinal)];
        Assert.Equal(2, paste.Split("Win32Clipboard.ReadAsync").Length);
        var read = paste.IndexOf("if (await PasteTarget.ReadAsync(() => PasteTargetNow, Win32Clipboard.ReadAsync) is not { } content)", StringComparison.Ordinal);
        Assert.True(read > 0);
        var dropped = paste[read..paste.IndexOf("string? text = null;", read, StringComparison.Ordinal)];
        Assert.Contains("return true;", dropped);
        Assert.DoesNotContain("ReturnKeyboardAsync", dropped);
        var key = pane.IndexOf("case \"paste-or-key\":", StringComparison.Ordinal);
        var asked = pane.IndexOf("var asked = PasteTargetNow;", key, StringComparison.Ordinal);
        var sent = pane.IndexOf("if (!await PasteFromClipboardAsync(asPath: false) && asked is not null && PasteTargetNow == asked", key, StringComparison.Ordinal);
        Assert.True(key > 0 && asked > key && sent > asked);
        Assert.True(pane.IndexOf("WriteAsync(\"\\x16\")", key, StringComparison.Ordinal) > sent);
    }
}
