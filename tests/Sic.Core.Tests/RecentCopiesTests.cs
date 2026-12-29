using System.Text.RegularExpressions;
using Sic.Core.Agents;
using Sic.Core.Consult;
using Sic.Core.Markdown;
using Sic.Core.Shell;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class RecentCopiesTests : IDisposable
{
    private readonly ManualTime _time = new();
    private readonly RecentCopies _copies;
    public RecentCopiesTests() => _copies = new(_time);
    public void Dispose() => _copies.Dispose();

    private RecentCopyOutcome Record(string markdown, string source = "claude:one", SecretVerdict verdict = SecretVerdict.Clear) => _copies.Record(source, "Claude Code", markdown, verdict);
    private IEnumerable<string> Kept => _copies.Entries.Select(copy => copy.Markdown);

    [Fact]
    public void TheNewestFiveAreKept_NewestFirst()
    {
        for (var i = 1; i <= 10; i++) Assert.Equal(RecentCopyOutcome.Kept, Record("reply " + i));
        Assert.Equal(Enumerable.Range(6, 5).Reverse().Select(i => "reply " + i), Kept);
    }

    [Fact]
    public void OneMayHave128KiB_CountedInBytes()
    {
        Assert.Equal(RecentCopyOutcome.Kept, Record(new string('a', RecentCopies.MostBytesEach)));
        Assert.Equal(RecentCopyOutcome.TooLong, Record(new string('a', RecentCopies.MostBytesEach + 1)));
        Assert.Equal(RecentCopyOutcome.TooLong, Record(new string('é', RecentCopies.MostBytesEach / 2 + 1)));
        Assert.Single(_copies.Entries);
    }

    [Fact]
    public void AllMayHave512KiB_AndTheOldestGo()
    {
        for (var i = 0; i < 4; i++) Record((char)('a' + i) + new string('x', RecentCopies.MostBytesEach - 1));
        Assert.Equal("dcba", string.Concat(Kept.Select(text => text[0])));
        Record("small");
        Assert.Equal("sdcb", string.Concat(Kept.Select(text => text[0])));
    }

    [Fact]
    public void EachGoesAfterThirtyMinutes_OutOfMemoryToo()
    {
        Record("first");
        _time.Advance(TimeSpan.FromMinutes(20));
        Record("second");
        _time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.Equal(["second", "first"], Kept);
        // Nobody looks: its time alone takes it away.
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, _copies.InMemory);
        Assert.Equal(["second"], Kept);
        _time.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(0, _copies.InMemory);
    }

    [Fact]
    public void TheSameTextAgain_IsTheSameEntryMovedToTheFront()
    {
        Record("one");
        var id = _copies.Entries[0].Id;
        Record("two");
        _time.Advance(TimeSpan.FromMinutes(29));
        Record("one", "codex:two");
        Assert.Equal(["one", "two"], Kept);
        Assert.Equal((id, "codex:two"), (_copies.Entries[0].Id, _copies.Entries[0].Source));
        // Its half hour begins again.
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(["one"], Kept);
        Record("One");
        Assert.Equal(["One", "one"], Kept);
    }

    [Fact]
    public void ClearAll_LeavesNone_AndTheNextIsKept()
    {
        Record("one");
        var id = _copies.Entries[0].Id;
        _copies.Clear();
        Assert.Equal(0, _copies.InMemory);
        Assert.Null(_copies.Find(id));
        Assert.Equal(RecentCopyOutcome.Kept, Record("two"));
    }

    [Fact]
    public void Disabled_DropsWhatThereIs_AndKeepsNothing()
    {
        Record("one");
        _copies.Enabled = false;
        Assert.Equal(0, _copies.InMemory);
        Assert.Equal(RecentCopyOutcome.Off, Record("two"));
        _copies.Enabled = true;
        Assert.Empty(_copies.Entries);
        Assert.Equal(RecentCopyOutcome.Kept, Record("three"));
    }

    [Fact]
    public void ADeletedConversationsGo_AndSoDoesEverythingAtTheEnd()
    {
        Record("one", "claude:one");
        Record("two", "codex:two");
        _copies.Forget(["claude:one"]);
        Assert.Equal(["two"], Kept);
        _copies.Dispose();
        Assert.Equal(0, _copies.InMemory);
        Assert.Equal(RecentCopyOutcome.Off, Record("three"));
    }

    [Theory]
    [InlineData(SecretVerdict.Found)]
    [InlineData(SecretVerdict.Unread)]
    public void WhatHoldsAKey_OrCouldNotBeLookedThrough_IsNotKept(SecretVerdict verdict)
    {
        Record("before");
        Assert.Equal(RecentCopyOutcome.Secret, Record("secret", verdict: verdict));
        Assert.Equal(["before"], Kept);
    }

    [Fact]
    public void ACopyOfAConversationThatIsNotKnown_IsNotKept()
    {
        Assert.Equal(RecentCopyOutcome.NoSource, _copies.Record(null, "Claude Code", "one", SecretVerdict.Clear));
        Assert.Equal(0, _copies.InMemory);
    }

    [Fact]
    public void ACopyUnderWayAsItsConversationIsDeleted_DoesNotBringItBack()
    {
        Record("one");
        _copies.Forget(["claude:one"]);
        Assert.True(_copies.IsDeleted("claude:one"));
        // Copied again from what still shows, or finished only now.
        Assert.Equal(RecentCopyOutcome.Deleted, Record("one"));
        Assert.Equal(0, _copies.InMemory);
        Assert.Equal(RecentCopyOutcome.Kept, Record("two", "codex:two"));
        // Found in its agent's history again.
        _copies.Returned("claude:one");
        Assert.Equal((false, RecentCopyOutcome.Kept), (_copies.IsDeleted("claude:one"), Record("one")));
    }

    // ---- the look for keys ----

    [Theory]
    [InlineData("export OPENAI_API_KEY=sk-proj-abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("push with ghp_0123456789abcdefghijABCDEFGHIJ012345")]
    [InlineData("push with `ghp_0123456789abcdefghijABCDEFGHIJ012345`")]
    // Escaped as Markdown allows, it is a key all the same once it is read.
    [InlineData(@"push with ghp\_0123456789abcdefghijABCDEFGHIJ012345")]
    [InlineData("\"password\": \"hunter2hunter2\"")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIEabc\n-----END RSA PRIVATE KEY-----")]
    public void AKeyIsFound_AndTheTextIsNotChanged(string text)
    {
        Assert.Equal(SecretVerdict.Found, CleanCopy.Look(text));
        Assert.Equal(text, CleanCopy.Of(CleanCopy.Normalize(text), CleanCopyFormat.Markdown).Text);
    }

    [Theory]
    [InlineData("var token = ReadToken(input);")]
    [InlineData("the password: ask the user for it")]
    public void ProseAndCodeAreClear(string text) => Assert.Equal(SecretVerdict.Clear, CleanCopy.Look(text));

    [Fact]
    public void ALookThatRunsOutOfTime_IsNotClear() =>
        Assert.Equal(SecretVerdict.Unread, SecretScanner.Look("text", _ => throw new RegexMatchTimeoutException()));

    [Fact]
    public void APacketHidesWhatTheScannerFinds()
    {
        const string text = "use ghp_0123456789abcdefghijABCDEFGHIJ012345 now";
        Assert.Equal(("use " + SecretScanner.HiddenMark + " now", 1), ConsultPacket.Hide(text));
        Assert.Equal(SecretScanner.Hide(text), ConsultPacket.Hide(text));
    }

    // ---- the formats ----

    [Fact]
    public void EachFormatIsMadeFromTheMarkdown()
    {
        var markdown = CleanCopy.Normalize("\r\n# Title\r\n\r\nSome **bold** <b>text</b>\u001b[31m.\r\n");
        Assert.Equal("# Title\n\nSome **bold** <b>text</b>.", markdown);
        Assert.Equal(new CleanCopyContent(markdown, null, CleanCopyFormat.Markdown), CleanCopy.Of(markdown, CleanCopyFormat.Markdown));
        var plain = CleanCopy.Of(markdown, CleanCopyFormat.Plain);
        Assert.Equal("Title\n\nSome bold <b>text</b>.", plain.Text);
        Assert.Equal((null, CleanCopyFormat.Plain), (plain.Html, plain.Format));
        var formatted = CleanCopy.Of(markdown, CleanCopyFormat.Formatted);
        Assert.Equal((plain.Text, CleanCopyFormat.Formatted), (formatted.Text, formatted.Format));
        Assert.Contains("<strong>bold</strong>", formatted.Html);
        Assert.DoesNotContain("<b>", formatted.Html);
    }

    /// <summary>An address that had a control character in it is no link: not in the first copy, nor in one made again from what was kept of it.</summary>
    [Theory]
    [InlineData("[x](htt\0ps://example.com)")]
    [InlineData("[x](https://exam\u001b[31mple.com/)")]
    [InlineData("[x](\0https://example.com/)")]
    [InlineData("[x](https://example.com/\u202Egnp)")]
    [InlineData("[x](<https://exam\0ple.com/>)")]
    public void AnAddressThatHadAControlCharacter_IsNoLink_NowOrFromRecentCopies(string reply)
    {
        Check(reply);
        Record(CleanCopy.Normalize(reply));
        // As the window does it: what was kept is made ready as any other.
        Check(Assert.Single(_copies.Entries).Markdown);

        static void Check(string text)
        {
            var markdown = CleanCopy.Normalize(text);
            Assert.Equal(markdown, CleanCopy.Normalize(markdown));
            var formatted = CleanCopy.Of(markdown, CleanCopyFormat.Formatted);
            Assert.DoesNotContain("<a ", formatted.Html);
            Assert.Contains("x", formatted.Html);
            // Nor does the Markdown have the address whole, wherever it is pasted and read.
            var written = CleanCopy.Of(markdown, CleanCopyFormat.Markdown).Text;
            Assert.DoesNotContain("](https://example.com/)", written);
            Assert.DoesNotContain("](https://example.com)", written);
            Assert.DoesNotContain("<a ", SafeMarkdown.ToHtmlFragment(SafeMarkdown.Parse(written)));
            Assert.DoesNotContain(written, character => char.IsControl(character) && character != '\n');
        }
    }

    [Fact]
    public void ALinkBesideAControlCharacter_StaysOne()
    {
        var markdown = CleanCopy.Normalize("[x](https://example.com/)\u001b[0m b");
        Assert.Equal("[x](https://example.com/) b", markdown);
        Assert.Contains("<a href=\"https://example.com/\"", CleanCopy.Of(markdown, CleanCopyFormat.Formatted).Html);
    }

    [Fact]
    public void AReplyTooLongToFormat_IsCopiedWholeAsItsMarkdown_AndSaysSo()
    {
        var markdown = string.Concat(Enumerable.Repeat("word ", MarkdownLimits.Input / 5 + 10)) + "end";
        foreach (var format in Enum.GetValues<CleanCopyFormat>()) Assert.Equal(new CleanCopyContent(markdown, null, CleanCopyFormat.Markdown), CleanCopy.Of(markdown, format));
    }

    [Fact]
    public void AReplyWhoseHtmlAloneIsTooLong_IsCopiedAsPlainText_AndSaysSo()
    {
        // Each quote is one character as text and six in HTML.
        var markdown = new string('"', MarkdownLimits.Output / 5);
        Assert.Equal(new CleanCopyContent(markdown, null, CleanCopyFormat.Plain), CleanCopy.Of(markdown, CleanCopyFormat.Formatted));
    }

    [Fact]
    public void APreviewIsOneShortLine()
    {
        Assert.Equal("Title Some bold text", CleanCopy.Preview("# Title\n\nSome **bold** text"));
        var cut = CleanCopy.Preview(string.Concat(Enumerable.Repeat("\U0001F600", 100)), 20);
        Assert.True(cut.Length <= 20);
        Assert.EndsWith("…", cut);
        Assert.False(char.IsHighSurrogate(cut[^2]));
    }

    // ---- a reply in Team Comms ----

    private static readonly string LongReply = string.Concat(Enumerable.Repeat("0123456789", 1200));

    private static TurnRecord Turn(string id, string text, TurnStatus status = TurnStatus.Done) => new(id, status, DateTimeOffset.UnixEpoch, Reply: text);

    /// <summary>A reply's line as the log makes it.</summary>
    private static CommsEntry Card(string reply, string? conversation = "claude:one", string turn = "t1") =>
        new TeamCommsLog().Add("lead", CommsKind.Reply, "child", "Builder", reply, turn: turn, origin: ReplyOrigin.Of(reply, conversation));

    [Fact]
    public void ACommsReply_IsTakenWholeFromItsTurn_OrNotAtAll()
    {
        var card = Card(LongReply);
        Assert.True(card.Text.Length < LongReply.Length);
        Assert.Equal(LongReply, CommsReply.Whole(card, [Turn("t1", LongReply), Turn("t2", "Other")]));
        Assert.Null(CommsReply.Whole(card, null));
        Assert.Null(CommsReply.Whole(card, [Turn("t2", LongReply)]));
        Assert.Null(CommsReply.Whole(card, [Turn("t1", LongReply, TurnStatus.Interrupted)]));
        // Cut on its way from another host.
        Assert.Null(CommsReply.Whole(Card(LongReply + CommsReply.CutMark), [Turn("t1", LongReply + CommsReply.CutMark)]));
        // A card that holds all of it needs no turn.
        Assert.Equal("Done.", CommsReply.Whole(Card("Done."), null));
        Assert.Null(CommsReply.Whole(new TeamCommsLog().Add("lead", CommsKind.Task, "child", "Builder", "Do it."), null));
    }

    [Fact]
    public void ATurnOfTheSameNumberThatBeginsAlike_IsNotTakenForTheCards()
    {
        var card = Card(LongReply);
        // The sub-agent was begun anew, and its first turn has the same 8,000 characters and another end.
        Assert.Null(CommsReply.Whole(card, [Turn("t1", LongReply + " And more.")]));
        Assert.Null(CommsReply.Whole(card, [Turn("t1", LongReply[..^1] + "!")]));
        // With nothing noted of it, it cannot be told.
        Assert.Null(CommsReply.Whole(card with { Origin = null }, [Turn("t1", LongReply)]));
    }

    [Fact]
    public void TheLogNotesWhichReplyALineIsOf_AndItsConversationThen()
    {
        var conversation = "claude:one";
        var log = new TeamCommsLog { ConversationOf = child => child == "child" ? conversation : null };
        var (turns, first) = Answered(LongReply);
        var card = Assert.Single(log.Observe("lead", "child", "Builder", turns), entry => entry.Kind == CommsKind.Reply);
        // The pane goes to another conversation: the line stays what it was.
        conversation = "claude:two";
        Assert.Equal((first, "claude:one", true, false), (card.Turn, card.Origin!.Conversation, card.Origin.Is(LongReply), card.Origin.Is(LongReply[..TeamCommsLog.MaxText])));
        Assert.Equal(LongReply, CommsReply.Whole(card, turns.Turns));
        Assert.DoesNotContain("0123456789", card.Origin.ToString());
        // Begun anew in the same pane, its turns are counted from the first again.
        var (anew, again) = Answered(LongReply + " And more.");
        Assert.Equal(first, again);
        Assert.Null(CommsReply.Whole(card, anew.Turns));
        // One whose conversation is not known, and a line that is no reply.
        Assert.Null(Assert.Single(log.Observe("lead", "other", "Builder", anew), entry => entry.Kind == CommsKind.Reply).Origin!.Conversation);
        Assert.Null(log.Add("lead", CommsKind.Task, "child", "Builder", "Do it.").Origin);

        static (ChildTurns Turns, string Turn) Answered(string reply)
        {
            var made = new ChildTurns(TurnSignal.StatusAndTranscript);
            var turn = made.Begin();
            made.Reported(ProgramState.Working);
            made.Reported(ProgramState.Idle);
            Assert.True(made.TryConfirm(turn, reply));
            return (made, turn);
        }
    }
}
