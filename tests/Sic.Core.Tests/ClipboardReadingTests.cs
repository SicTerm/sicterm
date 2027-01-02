using System.Collections.Concurrent;
using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A clipboard this process owns is read on the window's own thread: on another, Windows can free the text while it is read.</summary>
public sealed class ClipboardReadingTests
{
    private const string Text = "C:\\Users\\demo\\Projects\\my-app\\docs\\   \r\n      design-notes.md";

    /// <summary>A thread that runs what is posted to it in turn, as a window's does.</summary>
    private static T OnWindow<T>(Func<Task<T>> work)
    {
        var queue = new BlockingCollection<(SendOrPostCallback Run, object? State)>();
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new Posting(queue));
            _ = RunAsync();
            foreach (var (run, state) in queue.GetConsumingEnumerable()) run(state);
            async Task RunAsync()
            {
                try { result.SetResult(await work()); }
                catch (Exception exception) { result.SetException(exception); }
                finally { queue.CompleteAdding(); }
            }
        }) { IsBackground = true };
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
    }

    private sealed class Posting(BlockingCollection<(SendOrPostCallback, object?)> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.Add((d, state));

        /// <summary>A message loop within a call, as the one Windows runs while a text is made good: runs what is posted until <paramref name="done"/>.</summary>
        internal void PumpUntil(Func<bool> done)
        {
            while (!done())
            {
                if (!queue.TryTake(out var next, TimeSpan.FromSeconds(10))) throw new TimeoutException("Nothing was posted to the window's thread.");
                next.Item1(next.Item2);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NothingIsAskedOrReadWithinTheKeyPressThatAskedForIt(bool ours)
    {
        var (asked, tries, within) = (0, 0, (Asked: -1, Tries: -1, Done: true));
        var read = OnWindow(() =>
        {
            var reading = ClipboardReading.RunAsync(() => { asked++; return ours; }, _ => { Interlocked.Increment(ref tries); return Text; });
            within = (asked, Volatile.Read(ref tries), reading.IsCompleted);
            return reading;
        });
        Assert.Equal((0, 0, false), within);
        Assert.Equal(Text, read);
        Assert.Equal((1, 1), (asked, tries));
    }

    [Fact]
    public void WhatThisProcessCopiedIsReadOnTheWindowsThread()
    {
        var (window, reader, told) = (0, 0, false);
        var read = OnWindow(() =>
        {
            window = Environment.CurrentManagedThreadId;
            return ClipboardReading.RunAsync(() => true, ours => { (reader, told) = (Environment.CurrentManagedThreadId, ours); return Text; });
        });
        Assert.Equal(Text, read);
        Assert.Equal(window, reader);
        Assert.True(told);
    }

    [Fact]
    public void WhatAnotherProgramCopiedIsReadOffTheWindowsThread()
    {
        var (window, reader, told) = (0, 0, true);
        var read = OnWindow(() =>
        {
            window = Environment.CurrentManagedThreadId;
            return ClipboardReading.RunAsync(() => false, ours => { (reader, told) = (Environment.CurrentManagedThreadId, ours); return Text; });
        });
        Assert.Equal(Text, read);
        Assert.NotEqual(window, reader);
        Assert.False(told);
    }

    [Fact]
    public void AnOwnerThatChangedBeforeItWasOpenIsAskedForAgain()
    {
        // Another program's as it is asked; this process has copied by the time it is open.
        var (ours, window) = (false, 0);
        var tries = new List<(bool Ours, bool OnWindow)>();
        var read = OnWindow(() =>
        {
            window = Environment.CurrentManagedThreadId;
            return ClipboardReading.RunAsync(() => ours, told =>
            {
                tries.Add((told, Environment.CurrentManagedThreadId == window));
                ours = true;
                return told ? Text : null;
            }, _ => Task.CompletedTask);
        });
        Assert.Equal(Text, read);
        Assert.Equal([(false, false), (true, true)], tries);
    }

    [Fact]
    public void AnOwnCopyThatAnotherProgramReplacedBeforeItWasOpenIsReadOffTheWindowsThread()
    {
        // This process's as it is asked; another program has copied by the time it is open.
        var (ours, window) = (true, 0);
        var tries = new List<(bool Ours, bool OnWindow)>();
        var read = OnWindow(() =>
        {
            window = Environment.CurrentManagedThreadId;
            return ClipboardReading.RunAsync(() => ours, told =>
            {
                tries.Add((told, Environment.CurrentManagedThreadId == window));
                ours = false;
                return told ? null : Text;
            }, _ => Task.CompletedTask);
        });
        Assert.Equal(Text, read);
        Assert.Equal([(true, true), (false, false)], tries);
    }

    [Fact]
    public void APasteWithinAReadOnTheSameThreadWaitsForThatReadToEnd()
    {
        // As Win32Clipboard.Read does: null while this thread is reading, since Windows would open the clipboard once more and the inner close would end both.
        var (reading, first) = (false, true);
        var steps = new List<string>();
        var read = OnWindow(async () =>
        {
            var window = (Posting)SynchronizationContext.Current!;
            var outerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string?>? inner = null;
            string? Read(bool told)
            {
                Assert.True(told);
                if (reading) { steps.Add("inner turned away"); return null; }
                reading = true;
                try
                {
                    if (!first) { steps.Add("inner read"); return "inner"; }
                    first = false;
                    steps.Add("outer opened");
                    var waits = false;
                    inner = ClipboardReading.RunAsync(() => true, Read, _ => { waits = true; return outerDone.Task; });
                    window.PumpUntil(() => waits);
                    steps.Add("outer read");
                    return "outer";
                }
                finally { reading = false; }
            }
            var outer = await ClipboardReading.RunAsync(() => true, Read);
            Assert.False(inner!.IsCompleted);
            outerDone.SetResult();
            return (Outer: outer, Inner: await inner);
        });
        Assert.Equal(("outer", "inner"), read);
        Assert.Equal(["outer opened", "inner turned away", "outer read", "inner read"], steps);
    }

    /// <summary>Process 7 reads, on its thread 70.</summary>
    [Theory]
    // Its own, by a window of the thread that reads.
    [InlineData(true, 7u, 70u, ClipboardTry.Read)]
    // Its own, by a window of another of its threads, which would make the text good while this one reads it.
    [InlineData(true, 7u, 71u, ClipboardTry.Refuse)]
    // Another program's by now, or nobody's.
    [InlineData(true, 8u, 80u, ClipboardTry.AskAgain)]
    [InlineData(true, 0u, 0u, ClipboardTry.AskAgain)]
    // Told that it is another program's, on a worker thread: its own is never read there, whichever thread put it up.
    [InlineData(false, 7u, 70u, ClipboardTry.AskAgain)]
    [InlineData(false, 7u, 71u, ClipboardTry.AskAgain)]
    [InlineData(false, 8u, 80u, ClipboardTry.Read)]
    [InlineData(false, 0u, 0u, ClipboardTry.Read)]
    public void WhatThisProcessOwnsIsReadOnlyOnTheThreadThatOwnsIt(bool told, uint process, uint thread, ClipboardTry expected) =>
        Assert.Equal(expected, ClipboardReading.Decide(told, (process, thread), (7, 70)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OffTheWindowsThreadItIsRefusedBeforeAnythingIsAskedOrRead(bool ours)
    {
        var calls = 0;
        var thrown = await Task.Run(async () =>
        {
            Assert.Null(SynchronizationContext.Current);
            return await Record.ExceptionAsync(() => ClipboardReading.RunAsync(() => { calls++; return ours; }, _ => { calls++; return Text; }));
        });
        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Equal(0, calls);
    }

    /// <summary>The Win32 calls themselves, which these tests cannot run without taking the clipboard from whoever is at the computer: told by the source.</summary>
    [Fact]
    public void TheAppGuardsTheThreadTheOwnerAndARereadOfTheClipboard()
    {
        var source = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "Win32Clipboard.cs")).ReplaceLineEndings("\n");
        InOrder(source, "internal static async Task<Content> ReadAsync()",
            "if (DispatcherQueue.GetForCurrentThread() is null || SynchronizationContext.Current is null)", "throw new InvalidOperationException(",
            "var ask = new ClipboardAsk(ClipboardWrite.Sequence, Owner, ((uint)Environment.ProcessId, GetCurrentThreadId()));",
            "await ClipboardReading.RunAsync(static () => OwnedHere, ours => Read(ours, ask), ask: ask) is { } content) return content;",
            "throw new InvalidOperationException(ClipboardReading.Unread(ask.Last));");
        InOrder(source, "GetWindowThreadProcessId(owner, out var process) is not 0 and var thread ? (process, thread) : default;",
            "[ThreadStatic] private static bool _reading;", "private static Content? Read(bool ownedHere, ClipboardAsk ask)",
            "if (_reading) return null;", "_reading = true;", "try", "if (!OpenClipboard(0)) { ask.NotOpened(ClipboardWrite.Sequence); return null; }",
            "if (ask.Decide(ownedHere, Owner, ((uint)Environment.ProcessId, GetCurrentThreadId()), ClipboardWrite.Sequence) != ClipboardTry.Read) return null;",
            "ReadFiles();", "ReadText()", "finally { CloseClipboard(); }", "finally { _reading = false; }");
        // The number is noted before anything is waited for.
        Assert.DoesNotContain("await ", source[source.IndexOf("ReadAsync()", StringComparison.Ordinal)..source.IndexOf("var ask = ", StringComparison.Ordinal)]);
        // Nothing else opens it, or takes a block from it: the one call and its declaration, and the two that are read.
        Assert.Equal(2, source.Split("OpenClipboard(").Length - 1);
        Assert.Equal(2, source.Split("= GetClipboardData(").Length - 1);
    }

    private static void InOrder(string text, params string[] parts)
    {
        var at = 0;
        foreach (var part in parts)
        {
            var next = text.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(next >= 0, "Not there, or not in its place: " + part);
            at = next + part.Length;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHeldClipboardIsWaitedForWithoutHoldingUpTheWindow(bool ours)
    {
        // The program that has it open gives it back only once the window's thread has answered it.
        var (held, tries) = (true, 0);
        var read = OnWindow(() =>
        {
            var context = SynchronizationContext.Current!;
            return ClipboardReading.RunAsync(() => ours, _ =>
            {
                // The first finds it held, however soon the window's thread answers.
                if (Interlocked.Increment(ref tries) == 1) { context.Post(_ => Volatile.Write(ref held, false), null); return null; }
                return Volatile.Read(ref held) ? null : Text;
            });
        });
        Assert.Equal(Text, read);
        Assert.True(tries > 1);
    }

    /// <summary>A clipboard as a paste of process 7 finds it, on that process's thread 70 or on a worker.</summary>
    private sealed class Board
    {
        internal (uint Process, uint Thread) Owner = (7, 71);
        internal uint Sequence = 5;
        internal string Holds = Text;
        /// <summary>Somebody else has it open, so a try cannot open it.</summary>
        internal bool Held;

        internal void Copy(string text, uint process, uint thread) => (Holds, Owner, Sequence) = (text, (process, thread), Sequence + 1);

        /// <summary>A paste asked for now; before each of its waits <paramref name="meanwhile"/> is told how many there were.</summary>
        internal async Task<(string? Read, ClipboardTry? Last, int Waits)> PasteAsync(Action<int> meanwhile)
        {
            var (ask, waits) = (new ClipboardAsk(Sequence, Owner, (7, 70)), 0);
            var read = await ClipboardReading.RunAsync(() => Owner.Process == 7,
                ours =>
                {
                    if (Held) { ask.NotOpened(Sequence); return null; }
                    return ask.Decide(ours, Owner, (7, ours ? 70u : 90u), Sequence) == ClipboardTry.Read ? Holds : null;
                },
                async _ => { meanwhile(++waits); await Task.Yield(); }, ask);
            return (read, ask.Last, waits);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void AClipboardThatWasRefusedAndIsStillTheOneAskedForIsRead(int refusals)
    {
        var board = new Board();
        Assert.Equal((Text, ClipboardTry.Read, refusals), OnWindow(() => board.PasteAsync(waits => { if (waits == refusals) board.Owner = default; })));
    }

    [Theory]
    // By another program, by this window, by another thread of this process, and by one that is gone already.
    [InlineData(1, 8u, 80u)]
    [InlineData(4, 8u, 80u)]
    [InlineData(1, 7u, 70u)]
    [InlineData(1, 7u, 71u)]
    [InlineData(1, 0u, 0u)]
    public void WhatIsCopiedAfterAPasteWasRefusedIsNotPasted_AndNotWaitedFor(int refusals, uint process, uint thread)
    {
        var board = new Board();
        Assert.Equal((null, ClipboardTry.Changed, refusals), OnWindow(() => board.PasteAsync(waits => { if (waits == refusals) board.Copy("later", process, thread); })));
        Assert.Equal("The clipboard changed before it could be read. Nothing was pasted.", ClipboardReading.Unread(ClipboardTry.Changed));
    }

    [Fact]
    public void ACopyAfterARefusalThatAnotherProgramThenHoldsOpenIsNotPastedEither_NorWaitedFor()
    {
        var board = new Board();
        Assert.Equal((null, ClipboardTry.Changed, 1), OnWindow(() => board.PasteAsync(_ => { board.Copy("later", 8, 80); board.Held = true; })));
    }

    [Theory]
    // By another program, by this window, by another thread of this process, and by one that is gone already; open to the next try, or still held.
    [InlineData(1, 8u, 80u, false)]
    [InlineData(4, 8u, 80u, false)]
    [InlineData(1, 7u, 70u, false)]
    [InlineData(1, 7u, 71u, false)]
    [InlineData(1, 0u, 0u, false)]
    [InlineData(1, 8u, 80u, true)]
    [InlineData(1, 7u, 71u, true)]
    public void WhatIsCopiedBeforeAClipboardOfAnotherThreadCouldBeOpenedAtAllIsNotPasted(int failures, uint process, uint thread, bool held)
    {
        var board = new Board { Held = true };
        Assert.Equal((null, ClipboardTry.Changed, failures), OnWindow(() => board.PasteAsync(waits =>
        {
            if (waits == failures) { board.Copy("later", process, thread); board.Held = held; }
        })));
    }

    [Theory]
    // Open from the second try on, or never: as long as where it opens at once, and not said to be another program's.
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public void AClipboardOfAnotherThreadThatCouldNotBeOpenedAndStaysItsOwnIsGivenUpAsARefusedOne(int failures)
    {
        var board = new Board { Held = true };
        Assert.Equal((null, ClipboardTry.Refuse, 6), OnWindow(() => board.PasteAsync(waits => { if (waits == failures) board.Held = false; })));
    }

    [Fact]
    public void AClipboardOfAnotherThreadThatCouldNotBeOpenedIsReadOnceItMayBe_IfItIsStillTheOneAskedFor()
    {
        var board = new Board { Held = true };
        Assert.Equal((Text, ClipboardTry.Read, 2), OnWindow(() => board.PasteAsync(waits => { if (waits == 2) (board.Held, board.Owner) = (false, default); })));
    }

    [Theory]
    // Another program's, nobody's and this window's own.
    [InlineData(8u, 80u)]
    [InlineData(0u, 0u)]
    [InlineData(7u, 70u)]
    public void AHeldClipboardOfAnyOtherOwnerIsReadAsItIsOnceItIsFree_AndWaitedForInFull(uint process, uint thread)
    {
        var board = new Board { Owner = (process, thread), Held = true };
        Assert.Equal(("later", ClipboardTry.Read, 1), OnWindow(() => board.PasteAsync(_ => { board.Copy("later", process, thread); board.Held = false; })));
        board.Held = true;
        Assert.Equal((null, null, 9), OnWindow(() => board.PasteAsync(_ => { })));
    }

    [Fact]
    public void OfTwoPastesThatOverlapEachGoesByTheClipboardItWasAskedFor()
    {
        var board = new Board();
        var (first, second) = OnWindow(async () =>
        {
            Task<(string?, ClipboardTry?, int)>? later = null;
            var earlier = await board.PasteAsync(waits =>
            {
                if (waits != 1) return;
                board.Copy("later", 8, 80);
                later = board.PasteAsync(_ => { });
            });
            return (earlier, await later!);
        });
        Assert.Equal((null, ClipboardTry.Changed, 1), first);
        Assert.Equal(("later", ClipboardTry.Read, 0), second);
    }

    [Fact]
    public void AClipboardAnotherProgramHeldIsReadAsItIsOnceItIsFree_ChangedOrNot()
    {
        var board = new Board { Owner = (8, 80), Held = true };
        Assert.Equal(("later", ClipboardTry.Read, 8), OnWindow(() => board.PasteAsync(waits =>
        {
            if (waits == 2) board.Copy("later", 8, 80);
            if (waits == 8) board.Held = false;
        })));
    }

    [Fact]
    public void AClipboardThatStaysRefusedIsGivenUpAfterAboutHalfASecond_AndIsNotTakenForAnEmptyOne()
    {
        var waits = new List<TimeSpan>();
        var ask = new ClipboardAsk(5, (7, 71), (7, 70));
        var read = OnWindow(() => ClipboardReading.RunAsync(() => true, string? (ours) => { ask.Decide(ours, (7, 71), (7, 70), 5); return null; }, wait => { waits.Add(wait); return Task.CompletedTask; }, ask));
        Assert.Null(read);
        Assert.Equal(ClipboardTry.Refuse, ask.Last);
        Assert.Equal([10, 20, 40, 80, 160, 320], waits.Select(wait => wait.TotalMilliseconds));
        Assert.Equal("The clipboard is in use by another part of SicTerm.", ClipboardReading.Unread(ClipboardTry.Refuse));
        Assert.Equal("The clipboard is in use by another program.", ClipboardReading.Unread(null));
    }

    [Fact]
    public void AClipboardHeldPastTheLastWaitIsGivenUpAfterAboutFiveSeconds()
    {
        var tries = 0;
        var waits = new List<TimeSpan>();
        var read = OnWindow(() => ClipboardReading.RunAsync(() => false, string? (_) => { tries++; return null; }, wait => { waits.Add(wait); return Task.CompletedTask; }));
        Assert.Null(read);
        Assert.Equal(waits.Count + 1, tries);
        Assert.Equal([10, 20, 40, 80, 160, 320, 640, 1280, 2560], waits.Select(wait => wait.TotalMilliseconds));
    }
}
