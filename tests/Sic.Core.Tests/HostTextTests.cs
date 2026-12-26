using Sic.Core.Hosts;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What another host says, as a notice and the log show it.</summary>
public sealed class HostTextTests
{
    [Fact]
    public void TextOfAnotherHost_IsOneLine_WithoutControlCharacters_AndNotTooLong()
    {
        Assert.Null(HostText.Line(null));
        Assert.Equal("", HostText.Line("\r\n\x1b\0"));
        Assert.Equal("no such file", HostText.Line("no such file\n"));
        Assert.Equal("one two [31mred three", HostText.Line(" one\r\ntwo\t\x1b[31mred\a\n\n" + (char)0x2028 + "three\x7f" + (char)0x85));
        Assert.Equal(new string('x', HostText.NoticeLength), HostText.Line(new string('x', HostText.NoticeLength)));
        Assert.Equal(new string('x', HostText.NoticeLength - 1) + "…", HostText.Line(new string('x', 100_000)));
        Assert.Equal(HostText.LogLength, HostText.Line(new string('x', 100_000), HostText.LogLength).Length);
        // A character of two halves goes whole.
        Assert.Equal("xx…", HostText.Line("xx" + char.ConvertFromUtf32(0x1F600) + "xx", 4));
        // Also when the text is cut inside one and is short enough once its spaces have gone.
        Assert.Equal("a b", HostText.Line("a    b" + char.ConvertFromUtf32(0x1F600), 6));
        Assert.Equal("", HostText.Line("   " + char.ConvertFromUtf32(0x1F600), 3));
    }

    [Fact]
    public void AnEntryOfTheLog_KeepsItsLines_AndNoneOfThemPassesForAnother()
    {
        Assert.Equal("launch: C:\\a\tb", HostText.LogEntry("launch: C:\\a\tb"));
        var lines = HostText.LogEntry("fatal: broken\r\n   at One()\n2026-12-22 10:00:00.000 +00:00 [1] exit 0\r\x1b[2Klast").Split(Environment.NewLine);
        Assert.Equal(["fatal: broken", "       at One()", "    2026-12-22 10:00:00.000 +00:00 [1] exit 0", "    [2Klast"], lines);
    }
}
