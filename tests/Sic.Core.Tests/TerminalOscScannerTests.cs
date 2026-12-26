using System.Text;
using Sic.Core.Agents;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TerminalOscScannerTests
{
    private const string Esc = "\u001b";
    private const string St = "\u001b\\";
    private const string Bel = "\u0007";
    private const string Can = "\u0018";
    private const string Sub = "\u001a";

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static List<TerminalOscEvent> ScanAll(params byte[][] chunks)
    {
        var scanner = new TerminalOscScanner();
        var events = new List<TerminalOscEvent>();
        foreach (var chunk in chunks) scanner.Scan(chunk, events);
        return events;
    }

    private static List<TerminalOscEvent> ScanByteByByte(byte[] stream)
    {
        var scanner = new TerminalOscScanner();
        var events = new List<TerminalOscEvent>();
        foreach (var value in stream) scanner.Scan([value], events);
        return events;
    }

    [Fact]
    public void PlainTextAndEmptyChunksEmitNothing()
    {
        var scanner = new TerminalOscScanner();
        var events = new List<TerminalOscEvent>();
        scanner.Scan([], events);
        scanner.Scan(Bytes("plain text " + Esc + "[31mred" + Esc + "[0m " + Esc + "(B ◐ ✳ ⏳ ✓\r\n"), events);
        Assert.Empty(events);
        Assert.True(scanner.Idle);
    }

    [Fact]
    public void Osc7501QueryAndReportAndTitlesWorkWithBelAndStEvenOneByteAtATime()
    {
        var stream = Bytes(
            "before" +
            Esc + "]7501;?" + St +
            Esc + "]7501;?" + Bel +
            Esc + "]7501;state=working:app=claude:progress=42" + St +
            Esc + "]7501;state=blocked:kind=permission" + Bel +
            Esc + "]0;Claude Code" + Bel +
            Esc + "]2;Codex — done" + St +
            Esc + "]0;" + Bel +
            "after");

        TerminalOscEvent[] expected =
        [
            TerminalOscEvent.ProgramStatusQuery,
            TerminalOscEvent.ProgramStatusQuery,
            TerminalOscEvent.ProgramStatusReport("state=working:app=claude:progress=42"),
            TerminalOscEvent.ProgramStatusReport("state=blocked:kind=permission"),
            TerminalOscEvent.TitleChanged("Claude Code"),
            TerminalOscEvent.TitleChanged("Codex — done"),
            TerminalOscEvent.TitleChanged("")
        ];

        Assert.Equal(expected, ScanAll(stream));
        Assert.Equal(expected, ScanByteByByte(stream));

        for (var cut = 0; cut <= stream.Length; cut++)
            Assert.Equal(expected, ScanAll(stream[..cut], stream[cut..]));
    }

    [Fact]
    public void MultiByteUtf8SpinnerGlyphsSplitAcrossChunksDecodeCleanly()
    {
        string[] titles =
        [
            "◐ Claude Code",
            "✳ Ready",
            "⏳ Working",
            "✓ Done",
            "⠋ Codex thinking",
            "🚀 Ship 0.9.66"
        ];
        var builder = new StringBuilder();
        foreach (var title in titles) builder.Append(Esc + "]0;" + title + St);
        var stream = Bytes(builder.ToString());
        var expected = titles.Select(TerminalOscEvent.TitleChanged).ToArray();

        Assert.Equal(expected, ScanAll(stream));
        Assert.Equal(expected, ScanByteByByte(stream));

        for (var cut = 0; cut <= stream.Length; cut++)
            Assert.Equal(expected, ScanAll(stream[..cut], stream[cut..]));
    }

    [Fact]
    public void Osc7501BodyAtTheLimitIsEmittedAndOverTheLimitIsDroppedCleanly()
    {
        var exact = "state=working:title=" + new string('A', ProgramStatus.BodyLimit - "state=working:title=".Length);
        Assert.Equal(ProgramStatus.BodyLimit, exact.Length);
        var tooLong = exact + "B";
        var huge = new string('X', 32_768);

        var stream = Bytes(
            Esc + "]7501;" + exact + St +
            Esc + "]7501;" + tooLong + St +
            Esc + "]7501;" + huge + Bel +
            Esc + "]7501;" + St +
            Esc + "]7501;state=done" + St);

        TerminalOscEvent[] expected =
        [
            TerminalOscEvent.ProgramStatusReport(exact),
            TerminalOscEvent.ProgramStatusReport("state=done")
        ];

        Assert.Equal(expected, ScanAll(stream));
        Assert.Equal(expected, ScanByteByByte(stream));
    }

    [Fact]
    public void TitlesOverTheLimitAreTruncatedWithoutUnboundedBufferingAndNextOscStillParses()
    {
        var longAscii = new string('a', TerminalOscScanner.TitleLimit + 500);
        var longUtf8 = string.Concat(Enumerable.Repeat("◐", TerminalOscScanner.TitleLimit + 50));
        var boundarySurrogate = new string('z', TerminalOscScanner.TitleLimit - 1) + "🚀tail";

        var stream = Bytes(
            Esc + "]0;" + longAscii + Bel +
            Esc + "]2;" + longUtf8 + St +
            Esc + "]0;" + boundarySurrogate + Bel +
            Esc + "]7501;state=idle" + St);

        var events = ScanByteByByte(stream);
        Assert.Equal(4, events.Count);
        Assert.Equal(TerminalOscEvent.TitleChanged(new string('a', TerminalOscScanner.TitleLimit)), events[0]);
        Assert.Equal(TerminalOscEvent.TitleChanged(new string('◐', TerminalOscScanner.TitleLimit)), events[1]);
        Assert.Equal(TerminalOscEventKind.TitleChanged, events[2].Kind);
        Assert.Equal(TerminalOscScanner.TitleLimit, events[2].Value.Length);
        Assert.Equal(TerminalOscEvent.ProgramStatusReport("state=idle"), events[3]);
    }

    [Fact]
    public void StandaloneBelFiresOnlyOutsideOscAndOtherControlSequences()
    {
        var stream = Bytes(
            "hi" + Bel +
            Esc + "]0;title" + Bel +
            Bel +
            Esc + "]52;c;SGVsbG8=" + Bel +
            Esc + "]8;;https://example.com" + Bel +
            Esc + "]7501;state=done" + Bel +
            Esc + "]0" + Bel +
            Esc + "[1;" + Bel + "31m" +
            Esc + "P1$r" + Bel + St +
            Esc + "_Ga=T,i=1;" + Bel + "AAAA" + St +
            Esc + "^pm" + Bel + St +
            Esc + "Xsos" + Bel + St +
            "end" + Bel);

        TerminalOscEvent[] expected =
        [
            TerminalOscEvent.Bell,
            TerminalOscEvent.TitleChanged("title"),
            TerminalOscEvent.Bell,
            TerminalOscEvent.ProgramStatusReport("state=done"),
            TerminalOscEvent.Bell
        ];

        Assert.Equal(expected, ScanAll(stream));
        Assert.Equal(expected, ScanByteByByte(stream));
    }

    [Fact]
    public void InterleavedKittyApcDoesNotConfuseTheScanner()
    {
        var fakeOscInsideApc = Esc + "_Ga=T,U=1,i=7,c=8,r=4,f=100,q=2;iVBORw0KGgo" + "]0;fake" + Bel + "AAAA" + St;
        var stream = Bytes(
            Esc + "]0;before" + Bel +
            fakeOscInsideApc +
            Esc + "]7501;state=working" + St +
            Esc + "_Ga=d,d=i,i=7,q=2" + St +
            Esc + "]2;after" + St);

        TerminalOscEvent[] expected =
        [
            TerminalOscEvent.TitleChanged("before"),
            TerminalOscEvent.ProgramStatusReport("state=working"),
            TerminalOscEvent.TitleChanged("after")
        ];

        Assert.Equal(expected, ScanAll(stream));
        Assert.Equal(expected, ScanByteByByte(stream));
    }

    [Fact]
    public void CanSubAndUnexpectedEscapeAbortInProgressOscAndRecoverCleanly()
    {
        var stream = Bytes(
            // CAN aborts an OSC 0; following BEL is a standalone bell.
            Esc + "]0;aborted-by-can" + Can + Bel +
            // SUB aborts an OSC 7501; next OSC still parses.
            Esc + "]7501;state=working" + Sub +
            Esc + "]7501;state=done" + St +
            // Unexpected ESC mid-title aborts and restarts OSC 2.
            Esc + "]0;partial-title" + Esc + "]2;recovered-title" + Bel +
            // Double ESC mid-status aborts and restarts OSC 7501.
            Esc + "]7501;state=blocked" + Esc + Esc + "]7501;?" + St +
            // Unexpected ESC followed by CSI aborts OSC cleanly.
            Esc + "]0;cut-by-csi" + Esc + "[0m" +
            Esc + "]2;final" + St);

        TerminalOscEvent[] expected =
        [
            TerminalOscEvent.Bell,
            TerminalOscEvent.ProgramStatusReport("state=done"),
            TerminalOscEvent.TitleChanged("recovered-title"),
            TerminalOscEvent.ProgramStatusQuery,
            TerminalOscEvent.TitleChanged("final")
        ];

        Assert.Equal(expected, ScanAll(stream));
        Assert.Equal(expected, ScanByteByByte(stream));
    }

    [Fact]
    public void UnrelatedAndMalformedOscCodesAreIgnored()
    {
        var stream = Bytes(
            Esc + "]1;icon-only" + Bel +
            Esc + "]75010;state=done" + St +
            Esc + "]99999999999999999;huge" + Bel +
            Esc + "];missing-code" + Bel +
            Esc + "]abc;letters" + St +
            Esc + "]02;leading-zero" + Bel);

        Assert.Equal([TerminalOscEvent.TitleChanged("leading-zero")], ScanByteByByte(stream));
    }

    /// <summary>What a program sets, asks and takes back of the text and background color, whole; the rest of the colors are the page's.</summary>
    [Fact]
    public void TextAndBackgroundColorsAreReportedAsTheyCome()
    {
        var stream = Bytes("a" + Esc + "]10;?" + St + Esc + "]11;?;?" + Bel + Esc + "]11;#203040" + St + Esc + "]110" + St + Esc + "]111" + Bel + Esc + "]111;" + St
            + Esc + "]12;?" + St + Esc + "]4;1;?" + St + Esc + "]112" + St + Esc + "]11;?" + (char)0x18 + Esc + "]111" + (char)0x18 + "b");
        var expected = new[] { "10;?", "11;?;?", "11;#203040", "110;", "111;", "111;" }.Select(value => new TerminalOscEvent(TerminalOscEventKind.Colors, value)).ToArray();
        Assert.Equal(expected, ScanAll(stream));
        Assert.Equal(expected, ScanByteByByte(stream));
    }

    [Fact]
    public void IdleReflectsInProgressStateAndResetDiscardsPartialOsc()
    {
        var scanner = new TerminalOscScanner();
        var events = new List<TerminalOscEvent>();
        Assert.True(scanner.Idle);

        scanner.Scan(Bytes(Esc + "]0;half"), events);
        Assert.False(scanner.Idle);
        Assert.Empty(events);

        scanner.Reset();
        Assert.True(scanner.Idle);

        scanner.Scan(Bytes("way" + Bel), events);
        Assert.Equal([TerminalOscEvent.Bell], events);
        Assert.True(scanner.Idle);
    }
}
