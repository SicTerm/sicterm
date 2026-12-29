using Sic.Core.Markdown;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class CommsSummaryTests
{
    private static CommsSummary Reply(string text) => CommsSummary.Of(CommsKind.Reply, text)!;
    private static CommsSummary Send(string text) => CommsSummary.Of(CommsKind.Message, text)!;

    // ---- Verdicts ----

    [Theory]
    [InlineData("Not approved. The lock is taken twice.", CommsVerdict.BlockedOrFailed, "Not approved")]
    [InlineData("Not yet approved: two findings.", CommsVerdict.BlockedOrFailed, "Not yet approved")]
    [InlineData("**Verdict: Changes requested** — see below.", CommsVerdict.BlockedOrFailed, "Changes requested")]
    [InlineData("Request changes.\n\nThe cache is never pruned.", CommsVerdict.BlockedOrFailed, "Request changes")]
    [InlineData("Status: blocked on credentials.", CommsVerdict.BlockedOrFailed, "blocked")]
    [InlineData("Result: Failed", CommsVerdict.BlockedOrFailed, "Failed")]
    [InlineData("❌ Failed: the app does not build.", CommsVerdict.BlockedOrFailed, "Failed")]
    [InlineData("Failed (3 of 214).", CommsVerdict.BlockedOrFailed, "Failed")]
    [InlineData("Failed because the feed is down.", CommsVerdict.BlockedOrFailed, "Failed")]
    [InlineData("Blocked: no access to the feed.", CommsVerdict.BlockedOrFailed, "Blocked")]
    [InlineData("> Approved.\n\nRequest changes.", CommsVerdict.BlockedOrFailed, "Request changes")]
    [InlineData("> Approved.\nRequest changes.", CommsVerdict.BlockedOrFailed, "Request changes")]
    [InlineData("> Request changes.\n\nApproved. Both findings are fixed.", CommsVerdict.Approved, "Approved")]
    [InlineData("Approved. Fix the race first.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved.\nPlease rename the field.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved. All tests pass. The race must go before the release.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved. The race still needs a fix.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved. Two minor findings below.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved. Request changes.", CommsVerdict.Warning, "Approved")]
    [InlineData("# Approved\n\nIt holds.\n\n- Fix the race first", CommsVerdict.Warning, "Approved")]
    [InlineData("## Verdict\n\nApproved\n\n## Notes\n\n- Fix the race before merging", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved.\n\n## Required changes\n\n- The race", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved.\n\n## Required changes\n\nNone.", CommsVerdict.Approved, "Approved")]
    // The headings below a section's are part of it.
    [InlineData("Approved.\n\n## Required changes\n\n### P1: Race condition\n\nGuard writes with the lock.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved.\n\n## Required changes\n\n### P1\n\n#### Race condition\n\nGuard writes with the lock.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved.\n\n## Required changes\n\n### P1\n\nNone.\n\n### P2\n\nGuard writes with the lock.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved.\n\n## Required changes\n\n### P1: Race condition", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved.\n\n## 2. Changes required (1)\n\n### Race condition\n\n```\nlock\n```", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved.\n\n**Required changes**\n\n### P1: Race condition\n\nGuard writes with the lock.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved.\n\n## Required changes\n\n### P1\n\nNone.\n\n### P2\n\nNone.\n\n## Evidence\n\n- All tests pass", CommsVerdict.Approved, "Approved")]
    [InlineData("Approved.\n\n## Required changes\n\n## Evidence\n\n- All tests pass", CommsVerdict.Approved, "Approved")]
    [InlineData("Approved.\n\n## Required changes (0)\n\n## Evidence\n\n- All tests pass", CommsVerdict.Approved, "Approved")]
    [InlineData("Approved. No changes needed.", CommsVerdict.Approved, "Approved")]
    [InlineData("Approved. All 5 findings are fixed.", CommsVerdict.Approved, "Approved")]
    [InlineData("Approved.\n\n## Evidence\n\n- The check that a lock must be held is there", CommsVerdict.Approved, "Approved")]
    [InlineData("# Blocked\n\nI have no access to the feed.", CommsVerdict.BlockedOrFailed, "Blocked")]
    [InlineData("Approved with two nits.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved with no findings.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved, but fix the race.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved but not tested.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved (once the test passes)", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved — fix the race first.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved for merge after the rebase.", CommsVerdict.Warning, "Approved")]
    [InlineData("Approved. But the smoke was not run.", CommsVerdict.Warning, "Approved")]
    [InlineData("**Approved**\n\nProvided the tests pass.", CommsVerdict.Warning, "Approved")]
    [InlineData("Conditionally approved.", CommsVerdict.Warning, "Conditionally approved")]
    [InlineData("Approved", CommsVerdict.Approved, "Approved")]
    [InlineData("✅ **Approved.** All 214 tests pass.", CommsVerdict.Approved, "Approved")]
    [InlineData("Approved — no nits.", CommsVerdict.Approved, "Approved")]
    [InlineData("Approved for merge.", CommsVerdict.Approved, "Approved")]
    [InlineData("## Verdict\n\nApproved\n\n## Evidence\n\n- All tests pass", CommsVerdict.Approved, "Approved")]
    [InlineData("## Final verdict: Approved", CommsVerdict.Approved, "Approved")]
    [InlineData("# Review of the cache\n\n**Verdict:** Approved.", CommsVerdict.Approved, "Approved")]
    [InlineData("Verdict: Approved\nTests: 120 passed", CommsVerdict.Approved, "Approved")]
    public void Reply_TakesAnExplicitLeadingVerdict(string text, CommsVerdict verdict, string words)
    {
        var brief = Reply(text);
        Assert.Equal((verdict, words), (brief.Verdict, brief.VerdictWords));
        Assert.StartsWith(words, brief.Text);
    }

    [Theory]
    [InlineData("All 214 tests passed, 0 failed.")]
    [InlineData("Failed: 0, passed: 214.")]
    [InlineData("Failed 0 of 214.")]
    [InlineData("Failed (0), passed (214).")]
    [InlineData("Failed - 0, passed - 214.")]
    [InlineData("Failed: zero.")]
    [InlineData("Failed to reproduce the bug.")]
    [InlineData("Result: Failed to reproduce the bug.")]
    [InlineData("Blocked (0).")]
    [InlineData("> Approved.\n\nThat was before the rebase.")]
    [InlineData("> Approved.")]
    [InlineData("- > Approved.\n- It was quoted.")]
    [InlineData("Blocked: none.")]
    [InlineData("I looked at it. Approved.")]
    [InlineData("The change was approved by Chris.")]
    [InlineData("Approved changes are in.")]
    [InlineData("Approved by Chris yesterday.")]
    [InlineData("Approved?")]
    [InlineData("Approved/merged list attached.")]
    [InlineData("Changes requested by the reviewer are in.")]
    [InlineData("No changes requested.")]
    [InlineData("Blocked users can sign in again.")]
    [InlineData("Failed-over nodes are back.")]
    [InlineData("Status: done.")]
    public void Reply_GuessesNoVerdict(string text)
    {
        var brief = Reply(text);
        Assert.Equal((CommsVerdict.None, ""), (brief.Verdict, brief.VerdictWords));
        Assert.NotEmpty(brief.Text);
    }

    // ---- What a reply's summary is made of ----

    [Theory]
    [InlineData("## Verdict\n\nApproved\n\n## Evidence\n\n- All tests pass\n- No warnings", "Approved. All tests pass. No warnings")]
    [InlineData("Verdict: Approved\nTests: 120 passed", "Approved. Tests: 120 passed")]
    [InlineData("## Summary\n\nThree files changed.\n\n## Files\n\n- a.cs", "Three files changed.")]
    [InlineData("---\n\n```\nnoise\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\nThe cache is pruned now.", "The cache is pruned now.")]
    [InlineData("Fixed it.\n\n```cs\nvar a = 1;\n```\n\nMore words.", "Fixed it.")]
    [InlineData("Approved.\n\n## Open\n\n- The live smoke", "Approved.")]
    [InlineData("A line that was wrapped\nby hand goes on.", "A line that was wrapped by hand goes on.")]
    [InlineData("# Notes on the cache", "Notes on the cache")]
    [InlineData("See e.g. the cache. It leaks.", "See e.g. the cache. It leaks.")]
    [InlineData("## Open\n\n- Which feed to use", "Which feed to use")]
    public void Reply_TakesItsFirstPlainSentences(string text, string expected) => Assert.Equal(expected, Reply(text).Text);

    [Fact]
    public void Reply_IsCutAtAWord()
    {
        var brief = Reply("Approved. " + string.Join(' ', Enumerable.Repeat("word", 60)) + ".");
        Assert.Equal(CommsVerdict.Approved, brief.Verdict);
        Assert.InRange(brief.Text.Length, 80, CommsSummary.MaxChars);
        Assert.EndsWith(" word…", brief.Text);
        Assert.True(brief.HasMore);
        // A sentence that says enough is not followed by a part of the next.
        const string whole = "The cache is pruned whenever a pane is closed.";
        Assert.Equal(whole, Reply(whole + " " + new string('x', 90) + ".").Text);
        // No word to cut at, and none of a pair of surrogates left alone.
        var pairs = Reply("a" + string.Concat(Enumerable.Repeat("😀", 80))).Text;
        Assert.InRange(pairs.Length, 2, CommsSummary.MaxChars);
        Assert.False(char.IsHighSurrogate(pairs[^2]));
    }

    [Theory]
    [InlineData("```cs\nvar a = 1;\n```", "Code provided")]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |", "Table provided")]
    public void Reply_OfCodeAlone_SaysSo(string text, string expected) => Assert.Equal((expected, true), (Reply(text).Text, Reply(text).HasMore));

    [Theory]
    [InlineData("")]
    [InlineData("  \n ")]
    [InlineData(null)]
    public void NoText_HasNoSummaryAndNoMore(string? text) => Assert.Equal(new CommsSummary("", false), CommsSummary.Of(CommsKind.Reply, text));

    [Fact]
    public void Reply_QuotingWhatWasOpen_LeavesNothingOpen() => Assert.False(Reply("> ## Open\n>\n> - The race\n\nIt is fixed.").OpenItems);

    [Fact]
    public void Reply_WrappedByHandOverManyLines_IsReadInBoundedMemory()
    {
        // One paragraph of lines that all go on: joined one by one they would take gigabytes.
        var text = "It holds and\n" + string.Concat(Enumerable.Repeat("goes on and\n", 20_000));
        Reply("Warm.\nup and\nwrapped");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var brief = Reply(text);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.StartsWith("It holds and goes on and", brief.Text);
        Assert.True(allocated < 200L * text.Length, allocated + " bytes for " + text.Length + " characters");
    }

    // ---- Paths and commands ----

    [Theory]
    [InlineData(@"Deleted C:\x", @"Deleted C:\x")]
    [InlineData(@"Deleted C:\Users\Someone\repos\project\foo\bar.cs.", "Deleted bar.cs.")]
    [InlineData(@"Deleted `C:\Users\Some One\repos\project\foo\bar.cs`.", "Deleted bar.cs.")]
    [InlineData(@"Deleted C:\Users\Some One\repos\project\bar.cs and more.", "Deleted bar.cs and more.")]
    [InlineData(@"Moved C:\Users\Someone\repos\one.cs to D:\Backups\Someone\repos\two.cs", "Moved one.cs to two.cs")]
    [InlineData(@"The worktree is in C:\Users\Someone\worktrees\sicterm-builder\", "The worktree is in sicterm-builder")]
    [InlineData("Fixed src/Sic.Core/Teams/CommsSummary.cs:120, and it holds.", "Fixed CommsSummary.cs:120, and it holds.")]
    [InlineData("Wrote /home/someone/projects/app/main.py for it.", "Wrote main.py for it.")]
    [InlineData("It is read and/or written. See https://example.com/a/very/long/address/page.html now.", "It is read and/or written. See https://example.com/a/very/long/address/page.html now.")]
    [InlineData(@"Ran `git -C C:\repo status --short` twice.", "Ran git … twice.")]
    [InlineData(@"Ran git -C C:\repo status and it is clean.", "Ran git … status and it is clean.")]
    [InlineData("Ran `dotnet test tests/Sic.Core.Tests -c Release --no-restore`.", "Ran dotnet test ….")]
    [InlineData("Ran `dotnet test`.", "Ran dotnet test.")]
    public void Reply_ShortensLongPathsAndCommands_AndKeepsWhatIsSaidOfThem(string text, string expected)
    {
        var brief = Reply(text);
        Assert.Equal(expected, brief.Text);
        Assert.Equal(expected != text, brief.HasMore);
    }

    // ---- What is open ----

    [Theory]
    [InlineData("Done.\n\n## Open\n\n- Run the live smoke", true)]
    [InlineData("Done.\n\n**Left open:** the live smoke.", true)]
    [InlineData("Done.\n\n**Not done**\n\n- The live smoke", true)]
    [InlineData("Done.\n\nBlocked: the feed is down.", true)]
    [InlineData("Done.\n\n### Open items (2)\n\n1. One\n2. Two", true)]
    [InlineData("Done.\n\n## Open\n\nNone, except the live smoke.", true)]
    [InlineData("Done.\n\n## Open\n\nNo live smoke was run.", true)]
    [InlineData("Done.\n\n## Open\n\n```\ntodo\n```", true)]
    [InlineData("Done.\n\n## Open\n\n### The feed\n\nIt is down.", true)]
    [InlineData("Done.\n\n## Open\n\n### Blockers\n\nNone.", false)]
    [InlineData("Done.\n\n## Open\n\nNone.", false)]
    [InlineData("Done.\n\n## Left open\n\n- none", false)]
    [InlineData("Done.\n\nOpen: nothing.", false)]
    [InlineData("Done.\n\n- **Not done:** n/a", false)]
    [InlineData("Done.\n\nOpen items: 0", false)]
    [InlineData("Done.\n\n## Open questions\n\nNo open questions.", false)]
    [InlineData("Done.\n\n## Open\n\n## Files\n\n- a.cs", false)]
    [InlineData("Done. Open the panel to see it.", false)]
    [InlineData("Done.\n\n```\n## Open\n- a\n```", false)]
    public void Reply_KnowsWhetherAnythingIsLeftOpen(string text, bool open) => Assert.Equal(open, Reply(text).OpenItems);

    [Fact]
    public void WhatIsOpen_IsSeenPastWhatTheLineHolds()
    {
        var log = new TeamCommsLog();
        var entry = log.Add("lead", CommsKind.Reply, "child", "Reviewer", "Approved.\n\n" + string.Concat(Enumerable.Repeat("A finding.\n", 1000)) + "\n## Open\n\n- The live smoke");
        Assert.True(entry.IsCut);
        Assert.DoesNotContain("live smoke", entry.Text);
        Assert.Equal((CommsVerdict.Approved, true, true), (entry.Brief!.Verdict, entry.Brief.OpenItems, entry.Brief.HasMore));
    }

    // ---- More ----

    [Theory]
    [InlineData("Three things.", false)]
    [InlineData("  Three things.\n", false)]
    [InlineData("**Three** things.", true)]
    [InlineData("Uses `Cut`.", true)]
    [InlineData("- Three things.", true)]
    [InlineData("Verdict: Approved.", true)]
    [InlineData("One.\n\nTwo.", true)]
    public void HasMore_WheneverAnythingIsLeftOutOrChanged(string text, bool more) => Assert.Equal(more, Reply(text).HasMore);

    // ---- Tasks and follow-ups ----

    [Fact]
    public void Task_TakesTheLeadsSummary_AndElseItsFirstLine()
    {
        var log = new TeamCommsLog();
        var given = log.Add("lead", CommsKind.Task, "child", "Builder", "# Task\n\nBuild the thing.", summary: "  Build\nthe thing ");
        Assert.Equal(("  Build\nthe thing ", "Build the thing", true), (given.Summary, given.Brief!.Text, given.Brief.HasMore));
        var taken = log.Add("lead", CommsKind.Task, "child", "Builder", "# Task\n\nBuild the thing.");
        Assert.Equal((null, "Build the thing", true), (taken.Summary, taken.Brief!.Text, taken.Brief.HasMore));
        // Only the full stop is gone: there is nothing more to show.
        Assert.False(log.Add("lead", CommsKind.Task, "child", "Builder", "Read README.md.").Brief!.HasMore);
        Assert.Equal("Code provided", log.Add("lead", CommsKind.Task, "child", "Builder", "```\n```").Brief!.Text);
        Assert.InRange(CommsSummary.Of(CommsKind.Task, "x", string.Join(' ', Enumerable.Repeat("word", 60)))!.Text.Length, 80, CommsSummary.MaxChars);
    }

    [Theory]
    [InlineData("Now the tests.", "Now the tests.", false)]
    [InlineData("Thanks for the update.\n\n## Task\n\nPlease fix the race in the cache. Then report.", "Please fix the race in the cache.", true)]
    [InlineData("C:\\Users\\Someone\\briefs\\follow-up.md\n\nRead it and carry on.", "Read it and carry on.", true)]
    [InlineData("Please fix:\n\n- the race\n- the leak", "Please fix: the race", true)]
    [InlineData("OK.", "OK.", false)]
    [InlineData("> The race is open.\n\nFix that one.", "Fix that one.", true)]
    [InlineData("```\ncode\n```", "Code provided", true)]
    public void FollowUp_TakesItsFirstAsk(string text, string expected, bool more) => Assert.Equal((expected, more), (Send(text).Text, Send(text).HasMore));

    [Fact]
    public void FollowUp_HasNoVerdict() => Assert.Equal(CommsVerdict.None, Send("Approved. Go on.").Verdict);

    [Theory]
    [InlineData(CommsKind.Blocked)]
    [InlineData(CommsKind.Quota)]
    [InlineData(CommsKind.TurnEnded)]
    [InlineData(CommsKind.Exited)]
    [InlineData(CommsKind.Wake)]
    [InlineData(CommsKind.Worktree)]
    public void Notes_AreNeverSummarized(CommsKind kind) => Assert.Null(new TeamCommsLog().Add("lead", kind, "child", "Reviewer", "Reviewer's turn failed (server_error).").Brief);

    // ---- The opened card ----

    [Fact]
    public void Document_KeepsLineBreaks_AndLeavesCodeAlone()
    {
        Assert.Equal("One: 1\nTwo: 2\n", SafeMarkdown.ToPlainText(CommsSummary.Document("One: 1\r\nTwo: 2")));
        var code = Assert.IsType<MarkdownCodeBlock>(Assert.Single(CommsSummary.Document("```cs\na\nb\n```").Blocks));
        Assert.Equal("a\nb", code.Text);
        Assert.Collection(CommsSummary.Document("# Title\nText\n---\n| a | b |\n|---|---|\n| 1 | 2 |").Blocks,
            block => Assert.IsType<MarkdownHeading>(block), block => Assert.IsType<MarkdownParagraph>(block), block => Assert.IsType<MarkdownRule>(block), block => Assert.IsType<MarkdownTable>(block));
    }

    [Fact]
    public void AnyText_IsSummarizedInTime()
    {
        foreach (var text in new[] { new string('a', 60_000), new string('/', 60_000), string.Concat(Enumerable.Repeat("a/", 30_000)), string.Concat(Enumerable.Repeat(@"C:\A A ", 9_000)), new string('\\', 60_000),
            string.Concat(Enumerable.Repeat("no ", 20_000)), string.Concat(Enumerable.Repeat("`", 60_000)), string.Concat(Enumerable.Repeat("- Open:\n", 8_000)), string.Concat(Enumerable.Repeat("# Open\n", 8_000)) })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.InRange(Reply(text).Text.Length, 1, CommsSummary.MaxChars);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), text[..8] + ": " + watch.Elapsed);
        }
    }
}
