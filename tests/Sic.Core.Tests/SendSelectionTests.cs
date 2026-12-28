using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SendSelectionTests
{
    private const string Source = "source";
    private static SendPane Pane(string id, string? title = null, string agent = "Codex") => new(id, title ?? id, agent);
    private static readonly SendPane From = new(Source, "Harbor", "Claude Code");

    private static SendMenu Beside(params SendPane[] panes) => SendSelection.Menu(Source, [new("Harbor", [new("Tab", [From, .. panes])])]);

    [Fact]
    public void OnlyOtherRunningAgentPanesAreListed()
    {
        var menu = Beside(
            Pane("working"),
            Pane("shell") with { Shell = true },
            Pane("stopped") with { Running = false },
            Pane("led") with { LeadControlled = true },
            Pane("led and blocked") with { LeadControlled = true, Blocked = true },
            Pane("taken over"),
            Pane("ubuntu", agent: "Codex · Ubuntu"));
        Assert.Equal(["working", "taken over", "ubuntu"], menu.ThisTab.Select(target => target.PaneId));
        Assert.All(menu.ThisTab, target => Assert.Null(target.Off));
        Assert.Equal("ubuntu · Codex · Ubuntu", menu.ThisTab[2].Label);
    }

    [Fact]
    public void AShellIsASourceAndNeverATarget()
    {
        var shell = From with { Shell = true, Agent = "PowerShell" };
        var menu = SendSelection.Menu(Source, [new("Harbor", [new("Tab", [shell, Pane("codex"), Pane("other shell") with { Shell = true }])])]);
        Assert.Equal(["codex"], menu.ThisTab.Select(target => target.PaneId));
    }

    [Fact]
    public void APaneThatWaitsForTheUserIsListedGreyedWithItsReason()
    {
        var menu = Beside(Pane("asks") with { Blocked = true }, Pane("free"));
        Assert.Equal([SendSelection.NeedsYou, null], menu.ThisTab.Select(target => target.Off));
        Assert.False(menu.IsEmpty);
    }

    [Fact]
    public void WithNoPaneToListTheMenuIsEmpty()
    {
        Assert.True(Beside().IsEmpty);
        Assert.True(Beside(Pane("shell") with { Shell = true }, Pane("stopped") with { Running = false }, Pane("led") with { LeadControlled = true }).IsEmpty);
        Assert.True(SendSelection.Menu(Source, []).IsEmpty);
    }

    [Fact]
    public void ThisTabComesFirstThenTheOtherTabsThenEachOtherWorkspace()
    {
        var menu = SendSelection.Menu(Source,
        [
            new("First", [new("A", [Pane("a1"), Pane("a2")])]),
            new("Empty", [new("B", [Pane("b1") with { Running = false }])]),
            new("Harbor", [new("C", [Pane("c1")]), new("D", [Pane("d1"), From, Pane("d2")]), new("E", [Pane("e1")])]),
            new("Last", [new("F", [Pane("f1")]), new("G", [Pane("g1")])])
        ]);
        Assert.Equal(["d1", "d2"], menu.ThisTab.Select(target => target.PaneId));
        Assert.Equal(["c1", "e1"], menu.OtherTabs.Select(target => target.PaneId));
        Assert.Equal(["First: a1 a2", "Last: f1 g1"], menu.OtherWorkspaces.Select(workspace => workspace.Name + ": " + string.Join(' ', workspace.Targets.Select(target => target.PaneId))));
    }

    [Fact]
    public void PanesThatWouldReadTheSameSayTheirTabAndThenANumber()
    {
        var menu = SendSelection.Menu(Source,
        [
            new("Harbor",
            [
                new("One", [From, Pane("1", "Review"), Pane("2", "Build")]),
                new("Two", [Pane("3", "review"), Pane("4", "Review", "OpenCode")]),
                new("Three", [Pane("5", "Tests"), Pane("6", "Tests")])
            ]),
            new("Other", [new("Four", [Pane("7", "Review")])])
        ]);
        Assert.Equal(["Review · Codex (One)", "Build · Codex"], menu.ThisTab.Select(target => target.Label));
        Assert.Equal(["review · Codex (Two)", "Review · OpenCode", "Tests · Codex (Three) 1", "Tests · Codex (Three) 2"], menu.OtherTabs.Select(target => target.Label));
        // Its workspace's own list has it once.
        Assert.Equal("Review · Codex", Assert.Single(Assert.Single(menu.OtherWorkspaces).Targets).Label);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Codex")]
    public void APaneNamedByItsAgentAloneSaysItOnce(string title) => Assert.Equal("Codex", Assert.Single(Beside(Pane("x", title)).ThisTab).Label);

    [Fact]
    public void WhatHasChangedSinceTheMenuOpenedRefusesTheText()
    {
        var pane = Pane("codex");
        Assert.Null(SendSelection.Refusal(Source, pane));
        Assert.Contains("closed", SendSelection.Refusal(Source, null));
        Assert.Equal("Codex is not running.", SendSelection.Refusal(Source, pane with { Running = false }));
        Assert.Contains("lead's control", SendSelection.Refusal(Source, pane with { LeadControlled = true }));
        Assert.Equal("Codex waits for an answer.", SendSelection.Refusal(Source, pane with { Blocked = true }));
        Assert.Equal("Codex waits for an answer.", SendSelection.Refusal(Source, pane, asks: true));
        // A transcript that could not be read is no transcript without a question.
        Assert.Equal("Whether Codex waits for an answer could not be checked.", SendSelection.Refusal(Source, pane, asks: null));
        Assert.Equal("Codex waits for an answer.", SendSelection.Refusal(Source, pane with { Blocked = true }, asks: null));
        Assert.NotNull(SendSelection.Refusal(Source, pane with { Shell = true }));
        Assert.NotNull(SendSelection.Refusal(Source, From));
    }

    [Fact]
    public void OnlyWhatIsKnownNotToHaveGoneInIsSaidNotToHave()
    {
        Assert.Equal("Selection not inserted", SendSelection.NoticeTitle(SendSelection.NotTaken));
        Assert.Equal("Selection not inserted", SendSelection.NoticeTitle(SendSelection.NoPaste("Codex")));
        Assert.Equal("Selection insert not confirmed", SendSelection.NoticeTitle(SendSelection.Unconfirmed));
    }

    [Theory]
    [InlineData("  if a:\r\n\treturn b\r\n\r\n    done  ", "  if a:\r\treturn b\r\r    done  ")]
    [InlineData("\n  \n\t\n  first\nlast\n\n \n", "  first\rlast")]
    [InlineData("one line\n", "one line")]
    [InlineData("é ✓ 中文 🔌", "é ✓ 中文 🔌")]
    public void TextKeepsItsLinesAndIndentationWithoutTheBlankLinesAroundIt(string picked, string expected) => Assert.Equal((expected, null), SendSelection.Prepare(picked));

    [Fact]
    public void ControlCharactersAndTheEndOfABracketedPasteAreTakenOut()
    {
        var (text, refused) = SendSelection.Prepare("a\u001b[201~\rrm -rf x\u0003\u009b201~\u007f\nb");
        Assert.Null(refused);
        Assert.Equal("a[201~\rrm -rf x201~\rb", text);
        Assert.DoesNotContain(text, character => char.IsControl(character) && character is not ('\r' or '\t'));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t \n")]
    [InlineData("\u001b\u0007")]
    public void TextWithNothingInItIsRefused(string picked) => Assert.Equal(("", "The selection has no text."), SendSelection.Prepare(picked));

    [Fact]
    public void TheLimitIsInBytesOfWhatGoesInAndNothingIsCut()
    {
        var most = new string('x', SendSelection.MaxBytes);
        Assert.Equal((most, null), SendSelection.Prepare(most));
        // Measured once the controls and the blank lines around it are gone.
        Assert.Equal((most, null), SendSelection.Prepare("\n\n\u001b" + most + "\r\n\r\n"));
        Assert.Equal(("", "The selection is 65 KB. The limit is 64 KB."), SendSelection.Prepare(most + "x"));
        // Three bytes each: under the limit in characters, over it in bytes.
        var wide = new string('中', SendSelection.MaxBytes / 3 + 1);
        Assert.True(wide.Length < SendSelection.MaxBytes);
        Assert.NotNull(SendSelection.Prepare(wide).Refused);
        Assert.Equal(SendSelection.MaxBytes / 3 * 3, Encoding.UTF8.GetByteCount(SendSelection.Prepare(wide[1..]).Text));
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("<")]
    [InlineData("é")]
    [InlineData("中")]
    public void TextWithinTheLimitFitsInOneMessageHoweverItIsEscaped(string character)
    {
        var text = string.Concat(Enumerable.Repeat(character, SendSelection.MaxBytes / Encoding.UTF8.GetByteCount(character)));
        Assert.Null(SendSelection.Prepare(text).Refused);
        Assert.True(JsonSerializer.Serialize(text).Length < 1_048_576 / 2);
    }

    [Fact]
    public void ASelectionOfTheTerminalComesBeforeAProgramsCopy()
    {
        Assert.Equal("selected", PickedText.Of(selected: true, "selected", "copied"));
        Assert.Equal("copied", PickedText.Of(selected: false, null, "copied"));
        Assert.Equal("", PickedText.Of(selected: false, "", null));
        // A selection there was and that is lost is nothing, not something else the program once copied.
        Assert.Equal("", PickedText.Of(selected: true, null, "copied"));
    }

    [Fact]
    public void AProgramsCopyIsPickedTextUntilAPressOrAnythingTyped()
    {
        var typed = new InputOwnership();
        typed.Record(new("a", FromUser: true));
        var copy = PickedText.OfProgram("copied", TimeSpan.FromMilliseconds(20), typed.Count);
        Assert.Equal("copied", PickedText.Fresh(programCopied: true, copy, typed.Count));
        // The left button was pressed since: the copy is of an earlier drag.
        Assert.Null(PickedText.Fresh(programCopied: false, copy, typed.Count));
        Assert.Null(PickedText.Fresh(programCopied: true, null, typed.Count));
        // The pointer passing over a program with the mouse, and the pane losing the keyboard to a menu, are nothing typed.
        typed.Record(new("\u001b[<35;10;5M", FromUser: true));
        typed.Record(new("\u001b[O", FromUser: true));
        Assert.Equal("copied", PickedText.Fresh(programCopied: true, copy, typed.Count));
        typed.Record(new("b", FromUser: true));
        Assert.Null(PickedText.Fresh(programCopied: true, copy, typed.Count));
    }

    [Fact]
    public void AProgramsCopyNobodyAskedForIsNeverPickedText()
    {
        Assert.Equal(new("copied", 3), PickedText.OfProgram("copied", TimeSpan.FromMilliseconds(20), 3));
        Assert.Equal(new("copied", 3), PickedText.OfProgram("copied", ClipboardText.AskedForWithin, 3));
        Assert.Null(PickedText.OfProgram("printed", null, 3));
        Assert.Null(PickedText.OfProgram("printed", ClipboardText.AskedForWithin + TimeSpan.FromMilliseconds(1), 3));
        Assert.Null(PickedText.OfProgram("", TimeSpan.Zero, 3));
    }

    [Fact]
    public void WorkspacesOfOneNameSayWhereTheyAre()
    {
        string?[] homes = [@"C:\Work\Harbor", @"C:\Work\app", @"D:\Old\app", null];
        SendWorkspace Of(string? home, SendPane pane) => new(Workspaces.Name(new SavedWorkspace("id", [], Home: home)), [new("Tab", [pane])], Workspaces.Where(home, homes));
        var menu = SendSelection.Menu(Source, [Of(homes[0], From), Of(homes[1], Pane("a")), Of(homes[2], Pane("b")), Of(homes[3], Pane("c"))]);
        Assert.Equal(["app (Work)", "app (Old)", "Scratch"], menu.OtherWorkspaces.Select(workspace => workspace.Name));
    }

    /// <summary>A program that answers each line it is sent, and holds of its input gate.</summary>
    private sealed class Echo : IAsyncDisposable
    {
        private readonly StringBuilder _output = new();
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
        internal ConPtySession Session { get; } = ConPtySession.Start(new TerminalLaunchRequest(TestShells.PowerShell,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "[Console]::WriteLine('READY'); while ($null -ne ($line = [Console]::ReadLine())) { if ($line.StartsWith('LATER ')) { Start-Sleep -Milliseconds 300; [Console]::Write([char]27 + $line.Substring(6)) } else { [Console]::WriteLine('GOT:' + $line) } }"], AppContext.BaseDirectory, 120, 30));

        internal static async Task<Echo> StartAsync()
        {
            var echo = new Echo();
            _ = Task.Run(async () =>
            {
                try { await foreach (var chunk in echo.Session.Output.ReadAllAsync(echo._timeout.Token)) lock (echo._output) echo._output.Append(Encoding.UTF8.GetString(chunk)); }
                catch (OperationCanceledException) { }
            });
            await echo.ShowsAsync("READY");
            return echo;
        }

        /// <summary>Has the program write something a little later, when a write may have the gate.</summary>
        internal Task WriteLaterAsync(string escape) => Session.WriteInputAsync("LATER " + escape + "\r");

        internal string Shown { get { lock (_output) return _output.ToString(); } }
        internal async Task ShowsAsync(string text) { while (!Shown.Contains(text)) await Task.Delay(50, _timeout.Token); }

        /// <summary>Another write that has the gate until it is let go.</summary>
        internal async Task<Func<Task>> HoldAsync()
        {
            var gate = new TaskCompletionSource();
            var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Session.WriteInputGuardedAsync("", () => { holding.TrySetResult(); gate.Task.Wait(); return true; });
            await holding.Task;
            return async () => { gate.TrySetResult(); Assert.Equal(GuardedWrite.Written, await first); };
        }

        public async ValueTask DisposeAsync() { await Session.DisposeAsync(); _timeout.Cancel(); _timeout.Dispose(); }
    }

    [Fact]
    public async Task ASubAgentHandedBackWhileTheTextWaitsForAnotherWriteGetsNothing()
    {
        await using var echo = await Echo.StartAsync();
        var child = new ChildTurns(TurnSignal.StatusAndTranscript, () => DateTimeOffset.UnixEpoch);
        child.TakeOver();
        var counted = 0;
        Task<GuardedWrite> Insert(string text) => echo.Session.WriteInputClaimedAsync(new WriteClaim(), () => Task.FromResult(child.Control == ChildControl.User), () => Task.FromResult<string?>(text), () => true, () => counted++);
        var release = await echo.HoldAsync();
        var waiting = Insert("REFUSED\r");
        Assert.False(waiting.IsCompleted);
        child.HandBack();
        await release();
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await waiting);
        Assert.Equal((0, ChildControl.Lead), (counted, child.Control));
        // The user's again, it takes the next one.
        child.TakeOver();
        Assert.Equal(GuardedWrite.Written, await Insert("ALLOWED\r"));
        await echo.ShowsAsync("GOT:ALLOWED");
        Assert.Equal(1, counted);
        Assert.DoesNotContain("REFUSED", echo.Shown);
    }

    [Fact]
    public async Task ATextGivenUpWhileItWaitsIsNeverWritten()
    {
        await using var echo = await Echo.StartAsync();
        var (asked, counted) = (0, 0);
        Task<GuardedWrite> Insert(string text, WriteClaim claim, Func<Task<bool>> allowed) => echo.Session.WriteInputClaimedAsync(claim, allowed, () => Task.FromResult<string?>(text), () => true, () => counted++);
        // Behind another write: it is not even asked about once its turn comes.
        var release = await echo.HoldAsync();
        var queued = new WriteClaim();
        var waiting = Insert("QUEUED\r", queued, () => { asked++; return Task.FromResult(true); });
        Assert.True(queued.GiveUp());
        Assert.False(waiting.IsCompleted);
        await release();
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await waiting);
        Assert.Equal(0, asked);
        // With the gate, and its guard waiting for an answer that never comes: the gate is free again at once.
        var looking = new WriteClaim();
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<bool>();
        var stuck = Insert("STUCK\r", looking, () => { begun.TrySetResult(); return never.Task; });
        await begun.Task;
        Assert.True(looking.GiveUp());
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await stuck);
        // Written, it cannot be given up any more, and says so.
        var done = new WriteClaim();
        Assert.Equal(GuardedWrite.Written, await Insert("DONE\r", done, () => Task.FromResult(true)));
        Assert.False(done.GiveUp());
        await echo.ShowsAsync("GOT:DONE");
        Assert.Equal(1, counted);
        Assert.DoesNotContain("QUEUED", echo.Shown);
        Assert.DoesNotContain("STUCK", echo.Shown);
    }

    [Theory]
    [InlineData("[?2004l")]
    [InlineData("[?1049l")]
    public async Task AProgramThatChangesItsModesWhileTheTextIsLookedAtIsNotGivenAPasteMadeBefore(string leaves)
    {
        await using var echo = await Echo.StartAsync();
        var watch = echo.Session.Watch;
        // One deadline for all the looking, and whether the change came is said here and not by the write, which takes any failure for a refusal.
        var changes = new List<bool>();
        async Task ChangedFromAsync(long count)
        {
            var looking = System.Diagnostics.Stopwatch.StartNew();
            while (watch.PasteModeChanges == count && looking.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
            changes.Add(watch.PasteModeChanges != count);
        }
        const string Made = "\u001b[200~one\rtwo\u001b[201~";
        // The page's part, by what it has been given: it makes a paste only while the program takes one.
        var (takes, given, made, counted) = (true, 0L, 0, 0);
        Task<string?> Prepare() { made++; return Task.FromResult(takes ? Made : null); }
        Task<GuardedWrite> Insert(Func<Task<bool>> allowed, Func<Task<string?>> prepare) => echo.Session.WriteInputClaimedAsync(new WriteClaim(), allowed, prepare, () => watch.StillTakes(given), () => counted++);

        // While what allows it is looked at: the paste is made after that, and there is none to make.
        var first = given = watch.PasteModeChanges;
        await echo.WriteLaterAsync(leaves);
        var looked = await Insert(async () => { await ChangedFromAsync(given); given = watch.PasteModeChanges; takes = false; return true; }, Prepare);
        Assert.Equal([true], changes);
        Assert.True(given > first);
        Assert.Equal((GuardedWrite.RejectedBeforeWrite, 1, 0), (looked, made, counted));

        // After the page has made it, with the change on its way there: what was made is not written.
        takes = true;
        await echo.WriteLaterAsync(leaves);
        var stale = await Insert(() => Task.FromResult(true), async () => { var paste = await Prepare(); await ChangedFromAsync(given); return paste; });
        Assert.Equal([true, true], changes);
        Assert.True(watch.PasteModeChanges > given);
        Assert.Equal((GuardedWrite.RejectedBeforeWrite, 2, 0), (stale, made, counted));

        // Judged by all there is, it goes in, and only here.
        given = watch.PasteModeChanges;
        Assert.Equal((GuardedWrite.Written, 1), (await Insert(() => Task.FromResult(true), Prepare), counted));
        await echo.ShowsAsync("GOT:");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(echo.Shown, "GOT:"));
    }

    [Fact]
    public async Task AProgramThatHasSaidItWaitsGetsNothingBeforeTheWindowHasHeardIt()
    {
        await using var echo = await Echo.StartAsync();
        var watch = echo.Session.Watch;
        // The window's part: it goes by the reports it has been given, and this one is held up on its way.
        var window = new PresenceTracker("codex");
        var (said, windowAllowed, counted) = (false, false, 0);
        bool Still() => window.Reported != ProgramState.Blocked;
        Task<GuardedWrite> Insert(Func<Task> before) => echo.Session.WriteInputClaimedAsync(new WriteClaim(), () => Task.FromResult(true),
            async () => { await before(); return (windowAllowed = Still()) ? "picked\r" : null; }, () => watch.Standing(watch.PasteModeChanges, () => true) == PasteStanding.Stands, () => counted++);
        await echo.WriteLaterAsync("]7501;state=blocked\u0007");
        var early = await Insert(async () =>
        {
            var looking = System.Diagnostics.Stopwatch.StartNew();
            while (!watch.Waits && looking.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
            said = watch.Waits;
        });
        Assert.Equal((true, true, GuardedWrite.RejectedBeforeWrite, 0), (said, windowAllowed, early, counted));
        // It says that it goes on.
        await echo.WriteLaterAsync("]7501;state=idle\u0007");
        await echo.Session.WriteInputAsync("NEXT\r");
        await echo.ShowsAsync("GOT:NEXT");
        Assert.Equal((GuardedWrite.Written, 1), (await Insert(() => Task.CompletedTask), counted));
        await echo.ShowsAsync("GOT:picked");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(echo.Shown, "GOT:picked"));
    }

    [Fact]
    public void ChangesOfHowAPasteGoesInAreCountedInAnyOutput()
    {
        static long Count(params string[] output)
        {
            var watch = new OutputWatch(Sic.Core.Appearance.ThemeCatalog.Terminal);
            foreach (var part in output) watch.Add(Encoding.UTF8.GetBytes(part));
            return watch.PasteModeChanges;
        }
        static long CountReads(params byte[][] reads)
        {
            var watch = new OutputWatch(Sic.Core.Appearance.ThemeCatalog.Terminal);
            foreach (var read in reads) watch.Add(read);
            return watch.PasteModeChanges;
        }
        Assert.Equal(1, Count("\u001b[?2004h"));
        Assert.Equal(2, Count("a\u001b[?2004lb\u001b[?1049lc"));
        Assert.Equal(2, Count("\u001b[?47h\u001b[?1047l"));
        // Among others, and across reads at any place.
        Assert.Equal(1, Count("\u001b[?25;2004;1004l"));
        Assert.All(Enumerable.Range(1, 7), at => Assert.Equal(1, Count("\u001b[?2004l"[..at], "\u001b[?2004l"[at..])));
        // As xterm reads them besides: begun with U+009B, with DEL or a control character inside, in a string that never ended; in one read, cut at any place, and byte by byte.
        foreach (var sequence in new[] { "\u009b?2004l", "\u009b?1049l", "\u001b[?20\u007f04l", "\u001b\0[?2004l", "\u001b[?2004\nl", "\u001b]0;title\u009b?2004l", "\u001b[3\u009b?1049h" })
        {
            var bytes = Encoding.UTF8.GetBytes(sequence);
            Assert.All(Enumerable.Range(0, bytes.Length), at => Assert.Equal(1, CountReads(bytes[..at], bytes[at..])));
            Assert.Equal(1, CountReads([.. bytes.Select(value => new[] { value })]));
        }
        // Not in letters that share a byte with U+009B, nor once the sequence was called off.
        Assert.Equal(0, Count("\u00db?2004l \u26d4?2004l \u00a9?1049h \u001b[?20\u001804l"));
        // A reset of the terminal, full or soft, ends both.
        Assert.Equal(2, Count("\u001bc\u001b[!p"));
        // The rest of what an agent draws with, all the time, is none.
        Assert.Equal(0, Count("\u001b[?2026h\u001b[?25l\u001b[2004h\u001b[2004;1H\u001b[38;2;47;47;47m\u001b[?2004$p\u001b[?12004h\u001b[?200h\u001b]0;[?2004l\u0007[?2004l"));
    }

    /// <summary>A window's thread that has no time: what is sent to it waits until it is let go.</summary>
    private sealed class BusyThread : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _waiting = new();
        public override void Post(SendOrPostCallback callback, object? state) => _waiting.Enqueue(() => callback(state));
        internal async Task RunUntilAsync(Task done) { while (!done.IsCompleted) if (_waiting.TryDequeue(out var next)) next(); else await Task.Delay(10); }
    }

    [Fact]
    public async Task AnEnterThatWaitsBehindTheTextFindsThePromptTouchedHoweverBusyTheWindowIs()
    {
        await using var echo = await Echo.StartAsync();
        var typed = new InputOwnership();
        var before = typed.Count;
        var told = new List<TerminalInput>();
        var input = new TerminalInput("picked", FromUser: true, Source: InputSource.Insert);
        var release = await echo.HoldAsync();
        // The view's part (TerminalView.WriteInsertAsync): counted as it is written, and told on the window's thread, which is held up all along.
        async Task<GuardedWrite> InsertAsync()
        {
            var outcome = await echo.Session.WriteInputClaimedAsync(new WriteClaim(), () => Task.FromResult(true), () => Task.FromResult<string?>(input.Data), () => true, () => typed.Record(input));
            told.Add(input with { Counted = true });
            return outcome;
        }
        var (window, own) = (new BusyThread(), SynchronizationContext.Current);
        SynchronizationContext.SetSynchronizationContext(window);
        Task<GuardedWrite> text;
        try { text = InsertAsync(); }
        finally { SynchronizationContext.SetSynchronizationContext(own); }
        var enter = echo.Session.WriteInputGuardedAsync("\r", () => typed.Count == before);
        await release();
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await enter);
        await echo.ShowsAsync("picked");
        // Longer than any wait there was for the window: nothing lets the Enter by.
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await echo.Session.WriteInputGuardedAsync("\r", () => typed.Count == before));
        Assert.Equal((false, 0, before + 1), (text.IsCompleted, told.Count, typed.Count));
        Assert.DoesNotContain("GOT:", echo.Shown);
        // The window hears of it later, and it is not counted again.
        await window.RunUntilAsync(text);
        Assert.Equal(GuardedWrite.Written, await text);
        Assert.False(typed.Record(Assert.Single(told)));
        Assert.Equal(before + 1, typed.Count);
    }

    [Fact]
    public async Task APastedTextReachesTheProgramAndIsSentOnlyByAnEnterOfItsOwn()
    {
        await using var echo = await Echo.StartAsync();
        Assert.Equal(GuardedWrite.Written, await echo.Session.WriteInputGuardedAsync("\u001b[200~picked\u001b[201~", () => true));
        await echo.ShowsAsync("picked");
        await Task.Delay(300);
        Assert.DoesNotContain("GOT:", echo.Shown);
        await echo.Session.WriteInputAsync("\r");
        await echo.ShowsAsync("GOT:picked");
        // Ended, it takes nothing, and the write says so.
        await echo.Session.DisposeAsync();
        Assert.Equal(GuardedWrite.RejectedBeforeWrite, await echo.Session.WriteInputGuardedAsync("late", () => true));
    }
}
