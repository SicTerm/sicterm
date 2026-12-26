using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TerminalInputTests
{
    [Theory]
    [InlineData("h")]
    [InlineData("\r")]
    [InlineData("\u0003")]
    [InlineData("\u0016")] // Ctrl+V without clipboard text
    [InlineData("\u007f")]
    [InlineData("\u001b")]
    [InlineData("\u001b[3~")]
    [InlineData("\u001b[A")]
    [InlineData("\u001bOB")]
    [InlineData("\u001b[1;2R")] // Modified F3 has the same bytes as a cursor report.
    [InlineData("pasted text")]
    [InlineData("\u001b[200~pasted\rtext\u001b[201~")]
    [InlineData("\u001b[200~'dropped file.txt'\u001b[201~")]
    public void KeysPastesAndDropsCountAndTakeControl(string data)
    {
        var input = new TerminalInput(data, FromUser: true);
        Assert.True(input.IsUserInput);
        Assert.True(input.TouchesDraft);
        Assert.True(input.TakesControl);
        var pane = new InputOwnership();
        Assert.True(pane.Record(input));
    }

    [Theory]
    [InlineData("\u001b[I")]
    [InlineData("\u001b[O")]
    [InlineData("\u001b[?1;2c")]
    [InlineData("\u001b[>0;276;0c")]
    [InlineData("\u001b[0n")]
    [InlineData("\u001b[1;2R")]
    [InlineData("\u001b[?12;40R")]
    [InlineData("\u001b]11;rgb:0101/1e1e/2626\u001b\\")]
    [InlineData("\u001b[?2004;1$y")]
    [InlineData("\u001b[8;24;80t")]
    [InlineData("\u001bP1$r0m\u001b\\")]
    [InlineData(TerminalOscScanner.ProgramStatusQueryResponse)]
    public void FocusAndTerminalRepliesNeitherCountNorTakeControl(string data)
    {
        var input = new TerminalInput(data, FromUser: false);
        Assert.False(input.IsUserInput);
        Assert.False(input.TakesControl);
    }

    [Theory]
    [InlineData("\u001b[I")]
    [InlineData("\u001b[O")]
    public void AFocusReportIsNeverTheUsersInput_EvenFromAPageThatSaysItIs(string report)
    {
        var input = new TerminalInput(report, FromUser: true);
        // The origin itself is set right, for whatever else reads it.
        Assert.False(input.FromUser);
        Assert.False((new TerminalInput("a", FromUser: false) with { Data = report, FromUser = true }).FromUser);
        Assert.True((input with { Data = "a" }).FromUser);
        Assert.False(input.IsUserInput);
        Assert.False(input.TakesControl);
        Assert.False(input.CountsForPresence);
        var pane = new InputOwnership();
        Assert.True(pane.Record(new("go", true)));
        Assert.False(pane.Record(input));
        Assert.Equal(1, pane.Count);
    }

    [Theory]
    [InlineData("\u001b[<0;20;7M")] // Down, possibly the start of a selection
    [InlineData("\u001b[<16;20;7m")] // Release
    [InlineData("\u001b[<35;20;7M")] // Motion
    [InlineData("\u001b[<32;20;7M")] // Drag
    [InlineData("\u001b[<64;20;7M")] // Wheel
    [InlineData("\u001b[<81;20;7M")]
    public void ForwardedMouseReportsNeitherTouchTheDraftNorTakeControl(string data)
    {
        var input = new TerminalInput(data, FromUser: true);
        Assert.True(input.IsUserInput);
        Assert.False(input.TouchesDraft);
        Assert.False(input.TakesControl);
        var pane = new InputOwnership();
        Assert.False(pane.Record(input));
    }

    [Theory]
    [InlineData("a", "text, 1 character")]
    [InlineData("dictated words", "text, over 8 characters")]
    [InlineData("\r", "Enter, 1 character")]
    [InlineData("\u001b", "Escape, 1 character")]
    [InlineData("\t", "control key, 1 character")]
    [InlineData("\u0003", "control key, 1 character")]
    [InlineData("\u007f", "control key, 1 character")]
    [InlineData("\u001b[A", "arrow, 2 to 8 characters")]
    [InlineData("\u001bOB", "arrow, 2 to 8 characters")]
    [InlineData("\u001b[1;3D", "arrow, 2 to 8 characters")]
    [InlineData("\u001bOP", "function key, 2 to 8 characters")]
    [InlineData("\u001b[1;2R", "function key, 2 to 8 characters")]
    [InlineData("\u001b[24;5~", "function key, 2 to 8 characters")]
    [InlineData("\u001b[5~", "navigation key, 2 to 8 characters")]
    [InlineData("\u001b[H", "navigation key, 2 to 8 characters")]
    [InlineData("\u001b[1;5F", "navigation key, 2 to 8 characters")]
    [InlineData("\u001b[3;2~", "navigation key, 2 to 8 characters")]
    [InlineData("\u001b[Z", "other sequence, 2 to 8 characters")]
    [InlineData("\u001b[200~", "other sequence, 2 to 8 characters")]
    [InlineData("\u001b[~", "other sequence, 2 to 8 characters")]
    [InlineData("\u001bb", "other sequence, 2 to 8 characters")]
    [InlineData("\u001b[?1;2c", "other sequence, 2 to 8 characters")]
    [InlineData("\u001b[A\u001b[A\u001b[A", "other sequence, over 8 characters")]
    public void TheLogHasTheKindOfAnInputAndNeverTheInput(string data, string kind)
    {
        Assert.Equal(kind + ", not from a key press", new TerminalInput(data, FromUser: true).LogKind);
        Assert.Equal(kind + ", from a key press", (new TerminalInput(data, FromUser: true) with { FromKey = true }).LogKind);
    }

    [Fact]
    public void TheLogTellsNoTwoLettersOrControlKeysApart()
    {
        var letters = Enumerable.Range(' ', 95).Select(letter => new TerminalInput(((char)letter).ToString(), FromUser: true).LogKind);
        var controls = Enumerable.Range(0, 32).Except(['\r', '\u001b']).Select(control => new TerminalInput(((char)control).ToString(), FromUser: true).LogKind);
        Assert.Single(letters.Distinct());
        Assert.Single(controls.Distinct());
    }

    [Fact]
    public void EscapeByItself_HasItsTimeKept()
    {
        var (pane, at) = (new InputOwnership(), new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero));
        pane.Record(new("go", true), at);
        // An arrow, Alt with a key, and what no user sent are none.
        foreach (var other in new TerminalInput[] { new("\u001b[A", true), new("\u001bx", true), new("\u001b", false), new("\u001b[<0;20;7M", true) }) pane.Record(other, at);
        Assert.Null(pane.EscapeAt);
        pane.Record(new("\u001b", true), at);
        pane.Record(new("a", true), at.AddSeconds(5));
        Assert.Equal(at, pane.EscapeAt);
    }

    [Fact]
    public void FinishingAClickTakesControlWithoutTouchingTheDraft()
    {
        var pane = new InputOwnership();
        Assert.False(pane.Record(new("\u001b[<0;20;7M", true)));
        Assert.True(TerminalInput.ProgramClick.TakesControl);
        Assert.False(TerminalInput.ProgramClick.TouchesDraft);
        Assert.False(pane.Record(TerminalInput.ProgramClick));
        Assert.Equal(0, pane.Count);
        Assert.False(new TerminalInput("", true).TakesControl);
    }

    [Theory]
    [InlineData("\u001b[A")]
    [InlineData("\u001b[B")]
    [InlineData("\u001bOA")]
    [InlineData("\u001bOB")]
    public void AnArrowTouchesTheDraftFromKeyOrWheelButOnlyTheKeyTakesControl(string data)
    {
        var arrow = new TerminalInput(data, FromUser: true);
        var wheel = arrow with { Wheel = true };
        Assert.True(arrow.TakesControl);
        Assert.False(wheel.TakesControl);
        var pane = new InputOwnership();
        // Either can recall an earlier prompt into the input box.
        Assert.True(wheel.TouchesDraft);
        Assert.True(pane.Record(wheel));
        Assert.True(pane.Record(arrow));
        Assert.Equal(2, pane.Count);
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("\r", true)]
    [InlineData("pasted text", true)]
    [InlineData("\u001b", false)]
    [InlineData("\u001b[A", false)]
    [InlineData("\u001b[3~", false)]
    [InlineData("\u001b[<0;20;7M", false)]
    [InlineData("\u001b[200~draft\u001b[201~", false)]
    public void OwnershipDoesNotBroadenTypingForPresenceOrPinning(string data, bool typed)
    {
        var input = new TerminalInput(data, FromUser: true);
        Assert.True(input.IsUserInput);
        Assert.Equal(typed, input.CountsForPresence);
    }
}
