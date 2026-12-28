using System.Runtime.CompilerServices;
using System.Text;
using Sic.Core.Sessions.Live;
using Sic.Core.Sessions.Runtime;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>How a session's live events are reduced, numbered and handed to a view, and what Codex's and the ACP agents' messages become. All messages are synthetic.</summary>
public sealed class LiveReducerTests
{
    private static readonly SessionStamp Stamp = new(new RunKey("pane-1", 1), 0);

    private static LiveEvent Event(LivePayload payload, string? turn = "t1", SessionStamp? session = null, long sequence = 0) => new(session ?? Stamp, sequence, turn, null, payload);

    private static BlockChanged Text(string id, BlockChange change, string? text) => new(id, BlockKind.AssistantText, change, text);

    /// <summary>The state a list of events leaves.</summary>
    private static LiveSnapshot Reduced(IEnumerable<LiveEvent> events)
    {
        var reducer = new LiveReducer(Stamp);
        foreach (var live in events) reducer.Apply(live);
        return reducer.Snapshot();
    }

    private static List<LiveEvent> Run(NativeLiveNormalizer normalizer, params (LiveDirection Direction, string Message)[] messages) =>
        messages.SelectMany(message => normalizer.Normalize(message.Direction, message.Message)).ToList();

    private static (LiveDirection, string) In(string message) => (LiveDirection.FromAgent, message);
    private static (LiveDirection, string) Out(string message) => (LiveDirection.ToAgent, message);

    [Fact]
    public void Feed_InterleavedSessions_EachTakesItsOwnAlone_AndNumbersItWithoutAGap()
    {
        var other = new SessionStamp(new RunKey("pane-2", 1), 0);
        // The same pane started again, and the same run in another conversation, are other sessions too.
        var (restarted, cleared) = (Stamp with { Run = new RunKey("pane-1", 2) }, Stamp with { IdentityRevision = 1 });
        using var one = new LiveSessionFeed(Stamp);
        using var two = new LiveSessionFeed(other);
        foreach (var session in new[] { Stamp, other, restarted, cleared, other, Stamp })
            foreach (var feed in new[] { one, two }) feed.Publish(Event(Text("b", BlockChange.Append, session == Stamp ? "1" : session == other ? "2" : "x"), session: session));
        foreach (var (feed, text) in new[] { (one, "11"), (two, "22") })
        {
            using var view = feed.Subscribe();
            Assert.Equal(text, Assert.Single(view.Snapshot.Blocks).Text);
            Assert.Equal(2, view.SequenceWatermark);
        }
    }

    [Fact]
    public void Feed_ANotificationSentTwiceChangesNothing_AndTakesNoNumber()
    {
        using var feed = new LiveSessionFeed(Stamp);
        LivePayload[] payloads =
        [
            new TurnStarted("m"), Text("b", BlockChange.Start, "Hello"), Text("b", BlockChange.Finish, "Hello there"),
            new ApprovalChanged("7", ApprovalState.Pending, "c", "Run it", true), new ApprovalChanged("7", ApprovalState.Accepted, "c", "Run it", false),
            new UsageChanged(UsageScope.Turn, false, 10, 2, null, null, null, null), new TurnEnded(TurnOutcome.Completed, "end_turn", false)
        ];
        foreach (var payload in payloads) Assert.NotNull(feed.Publish(Event(payload)));
        foreach (var payload in payloads) Assert.Null(feed.Publish(Event(payload)));
        // Late words of a block given whole are in it already.
        Assert.Null(feed.Publish(Event(Text("b", BlockChange.Append, " there"))));
        using var view = feed.Subscribe();
        Assert.Equal(payloads.Length, view.SequenceWatermark);
        Assert.Equal("Hello there", Assert.Single(view.Snapshot.Blocks).Text);
        Assert.Equal(ApprovalState.Accepted, Assert.Single(view.Snapshot.Approvals).State);
    }

    [Fact]
    public void Reducer_ABlockIsAppendedToReplacedAndFinished()
    {
        var reducer = new LiveReducer(Stamp);
        LiveBlock After(BlockChanged change) { Assert.True(reducer.Apply(Event(change))); return reducer.Snapshot().Blocks.Single(block => block.BlockId == change.BlockId); }
        Assert.Equal("", After(Text("b", BlockChange.Start, null)).Text);
        Assert.Equal("One", After(Text("b", BlockChange.Append, "One")).Text);
        Assert.Equal("One, two", After(Text("b", BlockChange.Append, ", two")).Text);
        Assert.Equal("Three", After(Text("b", BlockChange.Replace, "Three")).Text);
        var done = After(Text("b", BlockChange.Finish, null));
        Assert.Equal(("Three", true, false), (done.Text, done.Finished, done.Truncated));
        // A tool's outcome comes with the end of its call; a block first seen in its middle says so.
        Assert.Null(After(new("c", BlockKind.ToolCall, BlockChange.Start, "ls", "shell", "c1")).IsError);
        Assert.True(After(new("c", BlockKind.ToolCall, BlockChange.Finish, null, IsError: true)).IsError);
        Assert.True(After(Text("late", BlockChange.Append, "middle")).Truncated);
        Assert.False(reducer.Apply(Event(Text("never seen", BlockChange.Finish, null))));
    }

    [Fact]
    public void Reducer_CumulativeUsageTakesThePlaceOfWhatWasThere_AndADeltaIsAdded()
    {
        var reducer = new LiveReducer(Stamp);
        LiveUsage After(UsageChanged usage) { reducer.Apply(Event(usage)); return reducer.Snapshot().Usage.Single(shown => shown.Scope == usage.Scope); }
        UsageChanged Turn(bool delta, long? input, long? output) => new(UsageScope.Turn, delta, input, output, null, null, null, null);
        reducer.Apply(Event(new TurnStarted(null)));
        Counts(100, 10, After(Turn(false, 100, 10)));
        Counts(150, 30, After(Turn(false, 150, 30)));
        Counts(155, 31, After(Turn(true, 5, 1)));
        Counts(155, 32, After(Turn(true, null, 1)));
        After(new(UsageScope.ContextWindow, false, null, null, 1000, 200_000, null, null));
        After(new(UsageScope.AccountPlan, false, null, null, null, null, 40, null));
        // Another turn counts from nothing; the window and the plan go on.
        reducer.Apply(Event(new TurnStarted(null), "t2"));
        Assert.Equal([UsageScope.ContextWindow, UsageScope.AccountPlan], reducer.Snapshot().Usage.Select(usage => usage.Scope));

        static void Counts(long input, long output, LiveUsage usage)
        {
            Assert.Equal(input, usage.Input);
            Assert.Equal(output, usage.Output);
        }
    }

    [Fact]
    public void Reducer_AnUnavailableSourceKeepsWhatIsShown_AndOnlyAResetClearsIt()
    {
        var reducer = new LiveReducer(Stamp);
        reducer.Apply(Event(new TurnStarted(null)));
        reducer.Apply(Event(Text("b", BlockChange.Start, "Shown")));
        reducer.Apply(Event(new SourceUnavailable("held")));
        var held = reducer.Snapshot();
        Assert.Equal(("held", "Shown"), (held.Unavailable, Assert.Single(held.Blocks).Text));
        Assert.NotNull(held.OpenTurn);
        // A repeat of what is there shows that the source is read again.
        Assert.True(reducer.Apply(Event(Text("b", BlockChange.Replace, "Shown"))));
        Assert.Null(reducer.Snapshot().Unavailable);
        reducer.Apply(Event(new SourceReset("replaced")));
        var reset = reducer.Snapshot();
        Assert.Empty(reset.Turns);
        Assert.Empty(reset.Blocks);
        Assert.Equal(0, reset.RetainedBytes);
    }

    [Fact]
    public async Task Subscribe_InTheMiddleOfATurn_TheSnapshotAndWhatFollowsAreEveryEventOnce()
    {
        const int Count = 4000;
        var feed = new LiveSessionFeed(Stamp);
        var views = new List<LiveSubscription>();
        // One view attached halfway, whatever the timing; the rest while the words come.
        LiveSubscription? middle = null;
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < Count; i++)
            {
                if (i == Count / 2) middle = feed.Subscribe();
                feed.Publish(Event(Text("b", BlockChange.Append, i + ";")));
            }
        });
        while (!writer.IsCompleted && views.Count < 20) { views.Add(feed.Subscribe()); await Task.Yield(); }
        await writer;
        views.Add(middle!);
        views.Add(feed.Subscribe());
        feed.Dispose();
        var whole = string.Concat(Enumerable.Range(0, Count).Select(i => i + ";"));
        foreach (var view in views)
        {
            var text = new StringBuilder(view.Snapshot.Blocks.SingleOrDefault()?.Text);
            var last = view.SequenceWatermark;
            await foreach (var live in view.ReadAllAsync())
            {
                Assert.Equal(++last, live.Sequence);
                text.Append(((BlockChanged)live.Payload).Text);
            }
            Assert.Equal(Count, last);
            Assert.Equal(whole, text.ToString());
            Assert.False(view.Lagged);
        }
    }

    [Fact]
    public async Task Subscribe_AViewTooFarBehindIsLetGo_AndTheFeedGoesOn()
    {
        using var feed = new LiveSessionFeed(Stamp);
        using var view = feed.Subscribe();
        for (var i = 0; i <= LiveSubscription.MaxWaiting; i++) feed.Publish(Event(Text("b", BlockChange.Append, "x")));
        Assert.True(view.Lagged);
        var read = 0;
        await foreach (var _ in view.ReadAllAsync()) read++;
        Assert.Equal(LiveSubscription.MaxWaiting, read);
        using var again = feed.Subscribe();
        Assert.Equal(LiveSubscription.MaxWaiting + 1, Assert.Single(again.Snapshot.Blocks).Text.Length);
    }

    [Fact]
    public void Retention_StaysWithinTheBudget_TheOldestBlocksGoFirst()
    {
        var reducer = new LiveReducer(Stamp);
        // A call still open from the start: its text may go, the block may not while others can.
        reducer.Apply(Event(new BlockChanged("open", BlockKind.ToolCall, BlockChange.Start, new string('o', 50_000), "shell", "c1")));
        for (var i = 0; i < 40; i++)
        {
            reducer.Apply(Event(Text("b" + i, BlockChange.Start, new string('x', 100_000))));
            reducer.Apply(Event(Text("b" + i, BlockChange.Finish, null)));
            Assert.InRange(reducer.Snapshot().RetainedBytes, 1, LiveReducer.DefaultBudget);
        }
        var kept = reducer.Snapshot();
        Assert.True(kept.EarlierDropped);
        Assert.Equal("open", kept.Blocks[0].BlockId);
        Assert.Equal("b39", kept.Blocks[kept.Blocks.Count - 1].BlockId);
        Assert.DoesNotContain(kept.Blocks, block => block.BlockId == "b0");
        Assert.Equal(100_000, kept.Blocks[kept.Blocks.Count - 1].Text.Length);
    }

    [Fact]
    public void Retention_ABlockLongerThanTheBudgetKeepsItsEnd()
    {
        var reducer = new LiveReducer(Stamp);
        for (var i = 0; i < 200; i++)
        {
            reducer.Apply(Event(Text("b", BlockChange.Append, new string('x', 9999) + "\U0001F600")));
            Assert.True(reducer.Snapshot() is { RetainedBytes: <= LiveReducer.DefaultBudget });
        }
        var block = Assert.Single(reducer.Snapshot().Blocks);
        Assert.True(block.Truncated);
        Assert.InRange(block.Text.Length, 500_000, LiveReducer.DefaultBudget / 2);
        Assert.EndsWith("x\U0001F600", block.Text);
        Assert.False(char.IsLowSurrogate(block.Text[0]));
    }

    [Fact]
    public void Retention_RoomABlockNoLongerNeedsIsLetGoOf()
    {
        var reducer = new LiveReducer(Stamp);
        for (var i = 0; i < 100; i++) reducer.Apply(Event(Text("b", BlockChange.Append, new string('x', 9000))));
        Assert.InRange(reducer.Snapshot().RetainedBytes, 1_800_000, LiveReducer.DefaultBudget);
        reducer.Apply(Event(Text("b", BlockChange.Replace, "Short")));
        Assert.InRange(reducer.Snapshot().RetainedBytes, 1, 1000);
        // Written a word at a time, a block has room for more; done, it keeps what it holds.
        for (var i = 0; i < 3000; i++) reducer.Apply(Event(Text("b", BlockChange.Append, "word ")));
        reducer.Apply(Event(Text("b", BlockChange.Finish, null)));
        var done = reducer.Snapshot();
        Assert.InRange(done.RetainedBytes - 2L * done.Blocks[0].Text.Length, 1, 500);
        // One text longer than all the budget is never held whole.
        reducer.Apply(Event(Text("long", BlockChange.Finish, new string('y', 3_000_000) + "end")));
        var cut = reducer.Snapshot();
        Assert.InRange(cut.RetainedBytes, 1, LiveReducer.DefaultBudget);
        Assert.True(cut.Blocks[cut.Blocks.Count - 1].Truncated);
        Assert.EndsWith("yend", cut.Blocks[cut.Blocks.Count - 1].Text);
    }

    [Fact]
    public void Retention_EveryTextCountsAndIsHeldToTheBudget_NotOnlyTheBlocks()
    {
        var reducer = new LiveReducer(Stamp);
        var large = new string('z', 20_000);
        for (var i = 0; i < 1000; i++)
        {
            var turn = "t" + i;
            reducer.Apply(Event(new TurnStarted("m" + large), turn));
            reducer.Apply(Event(new BlockChanged("b" + i + large, BlockKind.ToolCall, BlockChange.Finish, "x", "tool" + large, "call" + i + large), turn));
            reducer.Apply(Event(new ApprovalChanged("r" + i, i % 3 == 0 ? ApprovalState.Rejected : ApprovalState.Pending, "call" + i + large, "Run " + large, i % 3 != 0), turn));
            reducer.Apply(Event(new TurnEnded(TurnOutcome.Failed, large, false), turn));
        }
        reducer.Apply(Event(new TurnStarted(null), "last"));
        reducer.Apply(Event(new SourceUnavailable(large)));
        var kept = reducer.Snapshot();
        long Of(params string?[] texts) => texts.Sum(text => 2L * (text?.Length ?? 0));
        var held = kept.Turns.Sum(turn => Of(turn.TurnId, turn.Model, turn.ProviderReason)) + kept.Approvals.Sum(approval => Of(approval.RequestId, approval.TurnId, approval.CallId, approval.Summary))
            + kept.Blocks.Sum(block => Of(block.BlockId, block.TurnId, block.ToolName, block.CallId, block.Text)) + Of(kept.Unavailable);
        Assert.InRange(held, 1, kept.RetainedBytes);
        Assert.InRange(kept.RetainedBytes, 1, LiveReducer.DefaultBudget);
        Assert.True(kept.EarlierDropped);
        // The newest of each is there, and so is the turn under way.
        Assert.Equal(("last", "r999"), (kept.OpenTurn!.TurnId, kept.Approvals[kept.Approvals.Count - 1].RequestId));
        Assert.StartsWith("b999", kept.Blocks[kept.Blocks.Count - 1].BlockId);
        // Many small ones are bounded too, and those that wait for an answer go last.
        var small = new LiveReducer(Stamp);
        small.Apply(Event(new ApprovalChanged("waits", ApprovalState.Pending, null, null, true)));
        for (var i = 0; i < 500; i++) small.Apply(Event(new ApprovalChanged("s" + i, ApprovalState.Accepted, null, null, false)));
        Assert.Equal("waits", small.Snapshot().Approvals[0].RequestId);
        for (var i = 0; i < 500; i++) small.Apply(Event(new ApprovalChanged("p" + i, ApprovalState.Pending, null, null, true)));
        Assert.InRange(small.Snapshot().Approvals.Count, 1, LiveReducer.MaxPendingApprovals + LiveReducer.MaxSettledApprovals);
    }

    [Fact]
    public void Retention_TurnsThatGrowAfterTheyBeganStayWithinTheBudget()
    {
        var reducer = new LiveReducer(Stamp);
        for (var i = 0; i < 300; i++)
        {
            reducer.Apply(Event(new TurnStarted("m"), "t" + i));
            reducer.Apply(Event(new TurnEnded(TurnOutcome.Unknown, null, false), "t" + i));
        }
        Assert.Equal(300, reducer.Snapshot().Turns.Count);
        for (var i = 0; i < 300; i++)
        {
            reducer.Apply(Event(new TurnEnded(TurnOutcome.Failed, new string('r', 4096), false), "t" + i));
            // The turns alone have an eighth of the 2,097,152 bytes, and nothing else is kept here.
            Assert.InRange(reducer.Snapshot().RetainedBytes, 1, 2_097_152 / 8);
        }
        var kept = reducer.Snapshot();
        Assert.True(kept.EarlierDropped);
        var newest = kept.Turns[kept.Turns.Count - 1];
        Assert.Equal(("t299", TurnOutcome.Failed, 4096), (newest.TurnId, newest.Outcome!.Value, newest.ProviderReason!.Length));
        // A model that comes late makes a turn larger too, and the one under way stays, however old.
        var models = new LiveReducer(Stamp);
        for (var i = 0; i < 500; i++) models.Apply(Event(new TurnStarted(null), "u" + i));
        for (var i = 0; i < 500; i++) models.Apply(Event(new TurnStarted(new string('m', 256)), "u" + i));
        Assert.InRange(models.Snapshot().RetainedBytes, 1, 2_097_152 / 8);
        Assert.Equal("u499", models.Snapshot().OpenTurn?.TurnId);
    }

    [Fact]
    public void Retention_AnApprovalAtTheLimitDoesNotEmptyTheBlockBeingWritten()
    {
        var reducer = new LiveReducer(Stamp);
        while (reducer.Snapshot().RetainedBytes < LiveReducer.DefaultBudget - 40_000) reducer.Apply(Event(Text("b", BlockChange.Append, new string('x', 10_000))));
        for (var i = 0; i < 10; i++) reducer.Apply(Event(new ApprovalChanged("r" + i, ApprovalState.Pending, null, new string('s', 4096), true)));
        var state = reducer.Snapshot();
        Assert.InRange(state.RetainedBytes, 1, LiveReducer.DefaultBudget);
        Assert.InRange(Assert.Single(state.Blocks).Text.Length, 500_000, LiveReducer.DefaultBudget / 2);
    }

    [Fact]
    public async Task Subscribe_NoEventLargerThanWhatMayWaitIsTaken_NotEvenTheFirst()
    {
        using var feed = new LiveSessionFeed(Stamp);
        using var view = feed.Subscribe();
        Assert.NotNull(feed.Publish(Event(Text("b", BlockChange.Start, new string('x', 2_000_000) + "end"))));
        Assert.True(view.Lagged);
        await foreach (var _ in view.ReadAllAsync()) Assert.Fail("Nothing was taken.");
        using var again = feed.Subscribe();
        Assert.EndsWith("xend", Assert.Single(again.Snapshot.Blocks).Text);
        Assert.InRange(again.Snapshot.RetainedBytes, 1, LiveReducer.DefaultBudget);
    }

    [Fact]
    public async Task Subscribe_WhatWaitsIsCountedWithEveryTextOfIt()
    {
        using var feed = new LiveSessionFeed(Stamp);
        using var view = feed.Subscribe();
        var large = new string('s', 1_000_000);
        for (var i = 0; i < 1000; i++) feed.Publish(Event(new ApprovalChanged("r" + i, ApprovalState.Pending, "c", large, true)));
        Assert.True(view.Lagged);
        long bytes = 0;
        await foreach (var live in view.ReadAllAsync())
        {
            var approval = Assert.IsType<ApprovalChanged>(live.Payload);
            Assert.Equal(LiveBounds.WordsLimit, approval.Summary!.Length);
            bytes += 2L * approval.Summary.Length;
        }
        Assert.InRange(bytes, 1, LiveSubscription.MaxWaitingBytes);
    }

    [Fact]
    public void Feed_AnIdTooLongToKeepStillTellsItsRequestFromOthers_ButCannotBeAnsweredUnder()
    {
        using var feed = new LiveSessionFeed(Stamp);
        var id = new string('i', 5000);
        foreach (var end in new[] { "a", "b" }) Assert.False(Assert.IsType<ApprovalChanged>(feed.Publish(Event(new ApprovalChanged(id + end, ApprovalState.Pending, null, null, true)))!.Payload).Actionable);
        feed.Publish(Event(new ApprovalChanged(id + "a", ApprovalState.Rejected, null, null, false)));
        using var view = feed.Subscribe();
        Assert.Equal([ApprovalState.Rejected, ApprovalState.Pending], view.Snapshot.Approvals.Select(approval => approval.State));
        Assert.All(view.Snapshot.Approvals, approval => Assert.InRange(approval.RequestId.Length, 1, LiveBounds.IdLimit));
    }

    [Fact]
    public async Task Feed_RunAsync_PassesOverWhatASourceRepeats_AndAFailureLeavesTheSessionUnavailable()
    {
        using var feed = new LiveSessionFeed(Stamp);
        await feed.RunAsync(new Given([Event(Text("b", BlockChange.Append, "a"), sequence: 1), Event(Text("b", BlockChange.Append, "a"), sequence: 1), Event(Text("b", BlockChange.Append, "b"), sequence: 2)]));
        using (var view = feed.Subscribe()) Assert.Equal("ab", Assert.Single(view.Snapshot.Blocks).Text);
        await Assert.ThrowsAsync<IOException>(() => feed.RunAsync(new Given([], new IOException("gone"))));
        using var after = feed.Subscribe();
        Assert.Equal(("gone", "ab"), (after.Snapshot.Unavailable, Assert.Single(after.Snapshot.Blocks).Text));
    }

    private sealed class Given(IReadOnlyList<LiveEvent> events, Exception? failure = null) : ILiveEventSource
    {
        public async IAsyncEnumerable<LiveEvent> ReadAsync([EnumeratorCancellation] CancellationToken stop)
        {
            foreach (var live in events) { await Task.Yield(); yield return live; }
            if (failure is not null) throw failure;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Codex App Server.

    private static CodexLiveNormalizer Codex() => new(Stamp, "thr_1");

    private static (LiveDirection, string) TurnBegins(string turn = "turn_1") => In($$$"""{"method":"turn/started","params":{"threadId":"thr_1","turn":{"id":"{{{turn}}}","items":[],"status":"inProgress"}} }""");
    private static (LiveDirection, string) TurnEnds(string status, string rest = "") => In($$$"""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","items":[],"status":"{{{status}}}"{{{rest}}} } }}""");
    private static (LiveDirection, string) Item(string change, string item) => In($$$"""{"method":"item/{{{change}}}","params":{"threadId":"thr_1","turnId":"turn_1","item":{{{item}}}}}""");

    [Fact]
    public void Codex_ATurnWithACommandItRan()
    {
        var state = Reduced(Run(Codex(),
            Out("""{"jsonrpc":"2.0","id":3,"method":"turn/start","params":{"threadId":"thr_1","input":[{"type":"text","text":"List the files"}],"effort":"low"}}"""),
            In("""{"method":"thread/settings/updated","params":{"threadId":"thr_1","threadSettings":{"model":"gpt-fixture","modelProvider":"openai","effort":"low"}},"emittedAtMs":1798400000000}"""),
            In("""{"id":3,"result":{"turn":{"id":"turn_1","items":[],"itemsView":"notLoaded","status":"inProgress","error":null}}}"""),
            TurnBegins(),
            Item("started", """{"type":"userMessage","id":"i0","content":[{"type":"text","text":"List the files"}]}"""),
            Item("completed", """{"type":"userMessage","id":"i0","content":[{"type":"text","text":"List the files"}]}"""),
            In("""{"method":"item/reasoning/summaryTextDelta","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i1","delta":"Looking","summaryIndex":0}}"""),
            Item("completed", """{"type":"reasoning","id":"i1","summary":["Looking around"],"content":[]}"""),
            Item("started", """{"type":"commandExecution","id":"i2","command":"ls","cwd":"C:\\fixture","processId":null,"source":"agent","status":"inProgress","commandActions":[{"type":"unknown","command":"ls"}],"aggregatedOutput":null,"exitCode":null,"durationMs":null}"""),
            In("""{"method":"item/commandExecution/requestApproval","id":0,"params":{"kind":"command","threadId":"thr_1","turnId":"turn_1","itemId":"i2","startedAtMs":1798400001000,"reason":"Allow listing the files?","command":"ls","cwd":"C:\\fixture","commandActions":[{"type":"unknown","command":"ls"}],"proposedExecpolicyAmendment":["ls"],"availableDecisions":["accept",{"acceptWithExecpolicyAmendment":{"execpolicy_amendment":["ls"]}},"cancel"]}}"""),
            Out("""{"jsonrpc":"2.0","id":0,"result":{"decision":"accept"}}"""),
            In("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":0}}"""),
            In("""{"method":"item/commandExecution/outputDelta","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i2","delta":"a.txt"}}"""),
            Item("completed", """{"type":"commandExecution","id":"i2","command":"ls","cwd":"C:\\fixture","status":"completed","commandActions":[],"aggregatedOutput":"a.txt\nb.txt","exitCode":0}"""),
            In("""{"method":"item/agentMessage/delta","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i3","delta":"Two "}}"""),
            In("""{"method":"item/agentMessage/delta","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i3","delta":"fil"}}"""),
            // Another thread of the same connection.
            In("""{"method":"item/agentMessage/delta","params":{"threadId":"thr_2","turnId":"turn_9","itemId":"i3","delta":"Not this one"}}"""),
            Item("completed", """{"type":"agentMessage","id":"i3","text":"Two files."}"""),
            In("""{"method":"thread/tokenUsage/updated","params":{"threadId":"thr_1","turnId":"turn_1","tokenUsage":{"total":{"totalTokens":1500,"inputTokens":1400,"cachedInputTokens":900,"cacheWriteInputTokens":0,"outputTokens":100,"reasoningOutputTokens":10},"last":{"totalTokens":550,"inputTokens":500,"cachedInputTokens":400,"cacheWriteInputTokens":0,"outputTokens":50,"reasoningOutputTokens":0},"modelContextWindow":200000}},"emittedAtMs":1798400002000}"""),
            In("""{"method":"account/rateLimits/updated","params":{"rateLimits":{"limitId":"codex","limitName":null,"primary":{"usedPercent":25,"windowDurationMins":300,"resetsAt":1798500000},"secondary":{"usedPercent":60,"windowDurationMins":10080,"resetsAt":1798900000},"credits":{"hasCredits":false,"unlimited":false,"balance":"0"},"rateLimitReachedType":null}},"emittedAtMs":1798400002000}"""),
            // Another limit of the same account.
            In("""{"method":"account/rateLimits/updated","params":{"rateLimits":{"limitId":"other","primary":{"usedPercent":99,"windowDurationMins":300,"resetsAt":1798500000},"secondary":null}}}"""),
            TurnEnds("completed")));
        var turn = Assert.Single(state.Turns);
        Assert.Equal(("turn_1", "gpt-fixture", TurnOutcome.Completed, false), (turn.TurnId, turn.Model, turn.Outcome!.Value, turn.ApprovalRejected));
        Assert.Equal([(BlockKind.UserText, "List the files"), (BlockKind.Thinking, "Looking around"), (BlockKind.ToolCall, "ls"), (BlockKind.ToolResult, "a.txt\nb.txt"), (BlockKind.AssistantText, "Two files.")],
            state.Blocks.Select(block => (block.Kind, block.Text)));
        Assert.All(state.Blocks, block => Assert.True(block.Finished));
        Assert.Equal(["i2", "i2"], state.Blocks.Where(block => block.CallId is not null).Select(block => block.CallId));
        Assert.All(state.Blocks.Where(block => block.CallId is not null), block => Assert.False(block.IsError));
        Assert.Equal((ApprovalState.Accepted, false), (Assert.Single(state.Approvals).State, state.Approvals[0].Actionable));
        // The thread had 900 in and 50 out before this response.
        Assert.Equal(new LiveUsage(UsageScope.Turn, 500, 50, null, null, null, null), state.Usage[0]);
        Assert.Equal(new LiveUsage(UsageScope.ContextWindow, null, null, 550, 200_000, null, null), state.Usage[1]);
        Assert.Equal(new LiveUsage(UsageScope.AccountPlan, null, null, null, null, 40, DateTimeOffset.FromUnixTimeSeconds(1798900000)), state.Usage[2]);
    }

    [Theory]
    [InlineData("completed", TurnOutcome.Completed)]
    [InlineData("interrupted", TurnOutcome.Interrupted)]
    public void Codex_ARejectedCommandAndHowTheTurnEndedAreTwoFacts(string status, TurnOutcome outcome)
    {
        var command = """{"type":"commandExecution","id":"i2","command":"del *","status":"STATUS"}""";
        foreach (var answerSeen in new[] { true, false })
        {
            List<(LiveDirection, string)> messages =
            [
                TurnBegins(), Item("started", command.Replace("STATUS", "inProgress")),
                In("""{"method":"item/commandExecution/requestApproval","id":0,"params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i2","command":"del *"}}""")
            ];
            if (answerSeen) messages.Add(Out("""{"id":0,"result":{"decision":"decline"}}"""));
            // It says only that the request takes no answer any more; the item's end says what was decided.
            messages.Add(In("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":0}}"""));
            messages.Add(Item("completed", command.Replace("STATUS", "declined")));
            messages.Add(TurnEnds(status));
            var state = Reduced(Run(Codex(), [.. messages]));
            var turn = Assert.Single(state.Turns);
            Assert.Equal((outcome, status, true), (turn.Outcome!.Value, turn.ProviderReason, turn.ApprovalRejected));
            Assert.Equal(ApprovalState.Rejected, Assert.Single(state.Approvals).State);
            Assert.True(Assert.Single(state.Blocks).IsError);
        }
    }

    [Fact]
    public void Codex_AFailedTurnGivesItsReason_AndWhatWasStillOpenIsDoneWithNothingSaidOfIt()
    {
        var state = Reduced(Run(Codex(), TurnBegins(), Item("started", """{"type":"commandExecution","id":"i2","command":"build","status":"inProgress"}"""),
            In("""{"method":"item/fileChange/requestApproval","id":"r","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i5"}}"""),
            TurnEnds("failed", ""","error":{"message":"The limit was reached.","codexErrorInfo":"usageLimitExceeded"}""")));
        var turn = Assert.Single(state.Turns);
        Assert.Equal((TurnOutcome.Failed, "usageLimitExceeded", false), (turn.Outcome!.Value, turn.ProviderReason, turn.ApprovalRejected));
        Assert.Equal((ApprovalState.Expired, false, "\"r\""), (Assert.Single(state.Approvals).State, state.Approvals[0].Actionable, state.Approvals[0].RequestId));
        var call = state.Blocks.Single(block => block.Kind == BlockKind.ToolCall);
        Assert.True(call.Finished);
        Assert.Null(call.IsError);
        Assert.Equal("The limit was reached.", state.Blocks.Single(block => block.Kind == BlockKind.Notice).Text);
    }

    /// <summary>A resume is followed by the thread's last count again, under the turn it was of.</summary>
    [Fact]
    public void Codex_AThreadResumed_ItsEarlierTokensAreNotTheNewTurns()
    {
        static (LiveDirection, string) Tokens(string turn, int input, int output, int lastInput, int lastOutput) => In($$$"""{"method":"thread/tokenUsage/updated","params":{"threadId":"thr_1","turnId":"{{{turn}}}","tokenUsage":{"total":{"totalTokens":{{{input + output}}},"inputTokens":{{{input}}},"cachedInputTokens":0,"outputTokens":{{{output}}},"reasoningOutputTokens":0},"last":{"totalTokens":{{{lastInput + lastOutput}}},"inputTokens":{{{lastInput}}},"cachedInputTokens":0,"outputTokens":{{{lastOutput}}},"reasoningOutputTokens":0},"modelContextWindow":200000}},"emittedAtMs":1798400000000}""");
        var codex = Codex();
        var resumed = Run(codex, In("""{"id":2,"result":{"thread":{"id":"thr_1","turns":[]},"model":"gpt-fixture","modelProvider":"openai"}}"""), Tokens("turn_0", 5000, 200, 700, 20));
        Assert.Equal(new UsageChanged(UsageScope.ContextWindow, false, null, null, 720, 200_000, null, null), Assert.Single(resumed).Payload);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1798400000000), resumed[0].At);
        // The count unchanged, as after an interruption, says nothing of the turn.
        var uncounted = Run(codex, TurnBegins(), Tokens("turn_1", 5000, 200, 700, 20));
        Assert.DoesNotContain(uncounted, live => live.Payload is UsageChanged { Scope: UsageScope.Turn });
        var state = Reduced([.. resumed, .. uncounted, .. Run(codex, Tokens("turn_1", 5800, 230, 800, 30), Tokens("turn_1", 6700, 240, 900, 10), TurnEnds("completed"))]);
        var turn = Assert.Single(state.Turns);
        Assert.Equal(("turn_1", "gpt-fixture"), (turn.TurnId, turn.Model));
        Assert.Equal(new LiveUsage(UsageScope.Turn, 1700, 40, null, null, null, null), state.Usage.Single(usage => usage.Scope == UsageScope.Turn));
    }

    [Theory]
    [InlineData("""{"decision":"acceptForSession"}""", ApprovalState.Accepted)]
    [InlineData("""{"decision":{"acceptWithExecpolicyAmendment":{"execpolicy_amendment":["ls"]}}}""", ApprovalState.Accepted)]
    [InlineData("""{"decision":{"applyNetworkPolicyAmendment":{"network_policy_amendment":{"action":"allow","host":"example.com"}}}}""", ApprovalState.Accepted)]
    [InlineData("""{"decision":{"applyNetworkPolicyAmendment":{"network_policy_amendment":{"action":"deny","host":"example.com"}}}}""", ApprovalState.Rejected)]
    [InlineData("""{"decision":"cancel"}""", ApprovalState.Rejected)]
    public void Codex_EachAnswerToAnApproval(string result, ApprovalState expected)
    {
        var state = Reduced(Run(Codex(), TurnBegins(),
            In("""{"method":"item/commandExecution/requestApproval","id":0,"params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i2","startedAtMs":1798400000000,"networkApprovalContext":{"host":"example.com","protocol":"https"}}}"""),
            Out($$$"""{"jsonrpc":"2.0","id":0,"result":{{{result}}} }""")));
        Assert.Equal((expected, "Network access: example.com"), (Assert.Single(state.Approvals).State, state.Approvals[0].Summary));
    }

    [Fact]
    public void Codex_AnErrorItsTurnEndsOnIsToldOnce_AndThePlanIsReadWhenAskedFor()
    {
        var state = Reduced(Run(Codex(),
            In("""{"id":2,"result":{"ordinaryUsageAllowed":true,"rateLimits":{"limitId":"codex","primary":{"usedPercent":10,"windowDurationMins":300,"resetsAt":1798500000},"secondary":null}}}"""),
            TurnBegins(),
            Item("completed", """{"type":"collabAgentToolCall","id":"i1","tool":"spawnAgent","status":"completed","prompt":"Look","senderThreadId":"thr_1","receiverThreadIds":["thr_2"],"agentsStates":{}}"""),
            In("""{"method":"error","params":{"threadId":"thr_1","turnId":"turn_1","willRetry":true,"error":{"message":"Trying again.","codexErrorInfo":null}}}"""),
            In("""{"method":"error","params":{"threadId":"thr_1","turnId":"turn_1","willRetry":false,"error":{"message":"The server is busy.","codexErrorInfo":"serverOverloaded"}}}"""),
            TurnEnds("failed", ""","error":{"message":"The server is busy.","codexErrorInfo":"serverOverloaded"}""")));
        Assert.Equal([("Trying again.", (bool?)null), ("The server is busy.", (bool?)true)], state.Blocks.Where(block => block.Kind == BlockKind.Notice).Select(block => (block.Text, block.IsError)));
        Assert.Equal(("spawnAgent", "Look"), (state.Blocks[0].ToolName, state.Blocks[0].Text));
        Assert.Equal("serverOverloaded", Assert.Single(state.Turns).ProviderReason);
        Assert.Equal(90, state.Usage.Single(usage => usage.Scope == UsageScope.AccountPlan).RemainingPercent);
    }

    [Theory]
    [InlineData("""{"network":{"enabled":true}}""", ApprovalState.Accepted)]
    [InlineData("""{"fileSystem":{"read":["C:\\fixture"],"write":null}}""", ApprovalState.Accepted)]
    [InlineData("""{"fileSystem":{"entries":[{"access":"write","path":{"type":"path","path":"C:\\fixture"}}]},"network":null}""", ApprovalState.Accepted)]
    // One of two granted is a grant.
    [InlineData("""{"network":{"enabled":false},"fileSystem":{"write":["C:\\fixture"]}}""", ApprovalState.Accepted)]
    [InlineData("""{"network":{"enabled":false}}""", ApprovalState.Rejected)]
    [InlineData("""{"network":{"enabled":null},"fileSystem":null}""", ApprovalState.Rejected)]
    [InlineData("""{"fileSystem":{"read":[],"write":[]}}""", ApprovalState.Rejected)]
    [InlineData("""{"fileSystem":{"entries":[],"globScanMaxDepth":3}}""", ApprovalState.Rejected)]
    [InlineData("""{"fileSystem":{"entries":[{"access":"deny","path":{"type":"path","path":"C:\\fixture"}}]}}""", ApprovalState.Rejected)]
    [InlineData("""{}""", ApprovalState.Rejected)]
    // A kind not known: neither is said.
    [InlineData("""{"camera":{"allowed":true}}""", ApprovalState.Pending)]
    public void Codex_ARequestForPermissionsIsSettledByWhatIsGranted(string permissions, ApprovalState expected)
    {
        var codex = Codex();
        var events = Run(codex, TurnBegins(),
            In("""{"method":"item/permissions/requestApproval","id":5,"params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i2","startedAtMs":1798400000000,"cwd":"C:\\fixture","reason":"Fetch a page","permissions":{"network":{"enabled":true}}}}"""),
            Out($$$"""{"jsonrpc":"2.0","id":5,"result":{"permissions":{{{permissions}}},"scope":"turn"}}"""));
        var approval = Assert.Single(Reduced(events).Approvals);
        Assert.Equal((expected, false, "Fetch a page"), (approval.State, approval.Actionable, approval.Summary));
        Assert.Equal(expected == ApprovalState.Rejected, Assert.Single(Reduced([.. events, .. Run(codex, TurnEnds("completed"))]).Turns).ApprovalRejected);
        Assert.Equal((0, 0), codex.Kept);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("\"turn_1\"", true)]
    public void Codex_AnMcpServersQuestionMarksOnlyTheTurnItNames(string turnId, bool rejected)
    {
        foreach (var answer in new[] { "decline", "accept" })
        {
            var codex = Codex();
            var asked = Run(codex, TurnBegins(), In($$$"""{"method":"mcpServer/elicitation/request","id":7,"params":{"threadId":"thr_1","turnId":{{{turnId}}},"serverName":"fixture","mode":"form","message":"Which folder?","requestedSchema":{} }}"""));
            Assert.Equal((ApprovalState.Pending, true, "Which folder?"), (Assert.Single(Reduced(asked).Approvals).State, Reduced(asked).Approvals[0].Actionable, Reduced(asked).Approvals[0].Summary));
            var state = Reduced([.. asked, .. Run(codex, Out($$$"""{"jsonrpc":"2.0","id":7,"result":{"action":"{{{answer}}}"}}"""), TurnEnds("completed"))]);
            Assert.Equal(answer == "decline" ? ApprovalState.Rejected : ApprovalState.Accepted, Assert.Single(state.Approvals).State);
            Assert.Equal((rejected ? "turn_1" : null, rejected && answer == "decline"), (state.Approvals[0].TurnId, Assert.Single(state.Turns).ApprovalRejected));
            Assert.Equal((0, 0), codex.Kept);
        }
        // One of no turn that the server takes back is over, whatever goes on.
        var cleared = Codex();
        var gone = Reduced(Run(cleared, TurnBegins(), In("""{"method":"mcpServer/elicitation/request","id":7,"params":{"threadId":"thr_1","serverName":"fixture","mode":"form","message":"Which folder?","requestedSchema":{}}}"""),
            In("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":7}}""")));
        Assert.Equal((ApprovalState.Expired, false), (Assert.Single(gone.Approvals).State, gone.Approvals[0].Actionable));
        Assert.Equal((0, 0), cleared.Kept);
    }

    [Theory]
    [InlineData(20, NativeLiveNormalizer.MaxApprovals)]
    // Longer ones are bounded by what they take together.
    [InlineData(10_000, 31)]
    public void Codex_RequestsNobodyAnswersAreBounded_AndTheOldestAreToldAsOver(int length, int most)
    {
        var codex = Codex();
        var events = Run(codex, [.. Enumerable.Range(0, 300).Select(i => In($$$"""{"method":"mcpServer/elicitation/request","id":{{{i}}},"params":{"threadId":"thr_1","serverName":"fixture","mode":"form","message":"{{{new string('m', length)}}}","requestedSchema":{} }}"""))]);
        Assert.Equal(most, codex.Kept.Approvals);
        Assert.InRange(codex.KeptBytes.Approvals, 1, NativeLiveNormalizer.MaxKeptBytes);
        Assert.Equal(300 - most, events.Count(live => live.Payload is ApprovalChanged { State: ApprovalState.Expired, Actionable: false }));
        Assert.All(events, live => Assert.Equal(Math.Min(length, LiveBounds.WordsLimit), Assert.IsType<ApprovalChanged>(live.Payload).Summary!.Length));
    }

    [Fact]
    public void Codex_ToolNamesAndIdsAreHeldToTheirLimitsBeforeTheyAreKept()
    {
        var codex = Codex();
        var events = Run(codex, TurnBegins());
        var name = new string('n', 100_000);
        for (var i = 0; i < 100; i++) events.AddRange(Run(codex, Item("started", $$$"""{"type":"mcpToolCall","id":"i{{{i}}}","server":"{{{name}}}","tool":"look","status":"inProgress","arguments":{} }""")));
        // Every call is still open, and all of them take less than one of the names given.
        Assert.Equal(100, codex.Kept.Blocks);
        Assert.InRange(codex.KeptBytes.Blocks, 1, 100 * 1000);
        Assert.All(events.Select(live => live.Payload).OfType<BlockChanged>(), block => Assert.Equal(LiveBounds.NameLimit, block.ToolName!.Length));
        // Ids too long are kept short, and still find their item.
        var id = new string('i', 5000);
        for (var i = 0; i < 1000; i++) events.AddRange(Run(codex, Item("started", $$$"""{"type":"dynamicToolCall","id":"{{{id + i}}}","tool":"{{{name}}}","status":"inProgress"}""")));
        Assert.InRange(codex.KeptBytes.Blocks, 1, NativeLiveNormalizer.MaxKeptBytes);
        var done = Assert.IsType<BlockChanged>(Assert.Single(Run(codex, Item("completed", $$$"""{"type":"dynamicToolCall","id":"{{{id + 999}}}","tool":"{{{name}}}","status":"completed"}"""))).Payload);
        Assert.Equal((BlockChange.Finish, false), (done.Change, done.IsError!.Value));
        events.AddRange(Run(codex, TurnEnds("completed")));
        Assert.Equal(((0, 0), (0L, 0L)), (codex.Kept, codex.KeptBytes));
    }

    [Theory]
    [InlineData(1)]
    // More than are ever open at once in a turn, and than were remembered together before.
    [InlineData(300)]
    public void Codex_ASummaryIsNeverOverwrittenNorJoinedByRawReasoning_HoweverManyItemsThereAre(int items)
    {
        var codex = Codex();
        static (LiveDirection, string) Delta(string kind, int item, string text) => In($$$"""{"method":"item/reasoning/{{{kind}}}","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i{{{item}}}","delta":"{{{text}}}","summaryIndex":0,"contentIndex":0}}""");
        var events = Run(codex, TurnBegins());
        void All(Func<int, (LiveDirection, string)> message) { for (var i = 0; i < items; i++) events.AddRange(Run(codex, message(i))); }
        void Shown(Func<int, string> text) => Assert.Equal(Enumerable.Range(0, items).Select(text), Reduced(events).Blocks.Select(block => block.Text));
        All(i => Item("started", $$$"""{"type":"reasoning","id":"i{{{i}}}","summary":[],"content":[]}"""));
        All(i => Delta("textDelta", i, "Raw"));
        Shown(_ => "Raw");
        All(i => Delta("summaryTextDelta", i, "Sum " + i));
        All(i => Delta("textDelta", i, "raw again"));
        All(i => Delta("summaryTextDelta", i, ", more"));
        Shown(i => "Sum " + i + ", more");
        All(i => Item("completed", $$$"""{"type":"reasoning","id":"i{{{i}}}","summary":["Whole {{{i}}}"],"content":["Raw"]}"""));
        Assert.Equal((0, 0), codex.Kept);
        // What comes late is in the whole text already: it gives nothing, and keeps nothing.
        var before = events.Count;
        All(i => Delta("textDelta", i, "late"));
        All(i => Delta("summaryTextDelta", i, "late"));
        Assert.Equal(before, events.Count);
        Assert.Equal((0, 0), codex.Kept);
        Shown(i => "Whole " + i);
        // Nor after the turn's end.
        events.AddRange(Run(codex, TurnEnds("completed")));
        before = events.Count;
        All(i => Delta("textDelta", i, "late"));
        All(i => Delta("summaryTextDelta", i, "late"));
        Assert.Equal(before, events.Count);
        Assert.Equal((0, 0), codex.Kept);
    }

    [Fact]
    public void Codex_ATurnWhoseEndWasNotSeenIsOverOnceAnotherBegins()
    {
        var state = Reduced(Run(Codex(), TurnBegins(), TurnBegins("turn_2")));
        Assert.Equal([TurnOutcome.Unknown, (TurnOutcome?)null], state.Turns.Select(turn => turn.Outcome));
        Assert.Equal("turn_2", state.OpenTurn?.TurnId);
    }

    // Agent Client Protocol.

    private static AcpLiveNormalizer Acp() => new(Stamp, "ses_1");

    private static (LiveDirection, string) Prompt(int id, string text) => Out($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"session/prompt","params":{"sessionId":"ses_1","prompt":[{"type":"text","text":"{{{text}}}"}]}}""");
    private static (LiveDirection, string) Stops(int id, string reason) => In($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"stopReason":"{{{reason}}}"}}""");
    private static (LiveDirection, string) Update(string update, string session = "ses_1") => In($$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"{{{session}}}","update":{{{update}}}}}""");
    private static (LiveDirection, string) Says(string kind, string text) => Update($$$"""{"sessionUpdate":"{{{kind}}}","content":{"type":"text","text":"{{{text}}}"}}""");
    /// <summary>The agent's request has the same id as the prompt: each side numbers its own.</summary>
    private static (LiveDirection, string) Asks() => In("""{"jsonrpc":"2.0","id":1,"method":"session/request_permission","params":{"sessionId":"ses_1","toolCall":{"toolCallId":"call_1"},"options":[{"optionId":"yes","name":"Allow","kind":"allow_once"},{"optionId":"no","name":"Reject","kind":"reject_once"}]}}""");
    private static (LiveDirection, string) Answers(string outcome) => Out($$$"""{"jsonrpc":"2.0","id":1,"result":{"outcome":{{{outcome}}}}}""");

    [Theory]
    // Antigravity ends the turn itself after a rejection; OpenCode and Grok report it cancelled. All three report the call as failed.
    [InlineData("end_turn", "failed", TurnOutcome.Completed, true)]
    [InlineData("cancelled", "failed", TurnOutcome.Cancelled, true)]
    // Dealt with, as an agent could also say, but not run: nothing says that it succeeded.
    [InlineData("end_turn", "completed", TurnOutcome.Completed, null)]
    public void Acp_ARejectionAndTheStopReasonAreTwoFacts(string reason, string status, TurnOutcome outcome, bool? isError)
    {
        var events = Run(Acp(), Prompt(1, "Write it"), Update("""{"sessionUpdate":"tool_call","toolCallId":"call_1","title":"Write a.txt","kind":"edit","status":"pending"}"""),
            Asks(), Answers("""{"outcome":"selected","optionId":"no"}"""), Update($$$"""{"sessionUpdate":"tool_call_update","toolCallId":"call_1","status":"{{{status}}}"}"""), Stops(1, reason));
        Assert.Equal(new TurnEnded(outcome, reason, ApprovalRejected: true), events[^1].Payload);
        var state = Reduced(events);
        Assert.Equal((outcome, true), (state.Turns[0].Outcome!.Value, state.Turns[0].ApprovalRejected));
        var approval = Assert.Single(state.Approvals);
        Assert.Equal(("1", ApprovalState.Rejected, "call_1", "Write a.txt", false), (approval.RequestId, approval.State, approval.CallId, approval.Summary, approval.Actionable));
        var call = state.Blocks.Single(block => block.Kind == BlockKind.ToolCall);
        Assert.True(call.Finished);
        Assert.Equal(isError, call.IsError);
    }

    [Fact]
    public void Acp_AnAllowedCallIsNoRejection_NorIsARequestTheClientCancelled()
    {
        var allowed = Reduced(Run(Acp(), Prompt(1, "Go"), Asks(), Answers("""{"outcome":"selected","optionId":"yes"}"""), Stops(1, "end_turn")));
        Assert.Equal((ApprovalState.Accepted, false), (allowed.Approvals[0].State, allowed.Turns[0].ApprovalRejected));
        // With no end of its own, the call's outcome is not taken from end_turn.
        Assert.Null(allowed.Blocks.Single(block => block.Kind == BlockKind.ToolCall).IsError);
        var cancelled = Reduced(Run(Acp(), Prompt(1, "Go"), Asks(), Answers("""{"outcome":"cancelled"}"""), Stops(1, "cancelled")));
        Assert.Equal((ApprovalState.Expired, TurnOutcome.Cancelled, false), (cancelled.Approvals[0].State, cancelled.Turns[0].Outcome!.Value, cancelled.Turns[0].ApprovalRejected));
        var unanswered = Reduced(Run(Acp(), Prompt(1, "Go"), Asks(), Stops(1, "cancelled")));
        Assert.Equal((ApprovalState.Expired, false), (unanswered.Approvals[0].State, unanswered.Turns[0].ApprovalRejected));
    }

    [Fact]
    public void Acp_ChunksOfOneKindAreOneMessage_AndACallBetweenThemDividesIt()
    {
        var state = Reduced(Run(Acp(), Prompt(1, "Read it"), Says("agent_thought_chunk", "Hm"), Says("agent_message_chunk", "I'll "), Says("agent_message_chunk", "read it."),
            Update("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Another session"}}""", "ses_2"),
            Update("""{"sessionUpdate":"tool_call","toolCallId":"call_1","title":"Read a.txt","kind":"read","status":"in_progress"}"""),
            Update("""{"sessionUpdate":"tool_call_update","toolCallId":"call_1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"hello"}}]}"""),
            Says("agent_message_chunk", "It says hello."), Update("""{"sessionUpdate":"usage_update","used":53000,"size":200000}"""), Stops(1, "end_turn"),
            Prompt(2, "Thanks"), Stops(2, "max_tokens")));
        Assert.Equal([(BlockKind.UserText, "Read it"), (BlockKind.Thinking, "Hm"), (BlockKind.AssistantText, "I'll read it."), (BlockKind.ToolCall, "Read a.txt"), (BlockKind.ToolResult, "hello"),
            (BlockKind.AssistantText, "It says hello."), (BlockKind.UserText, "Thanks")], state.Blocks.Select(block => (block.Kind, block.Text)));
        Assert.All(state.Blocks, block => Assert.True(block.Finished));
        Assert.False(state.Blocks[3].IsError);
        Assert.Equal([TurnOutcome.Completed, TurnOutcome.Interrupted], state.Turns.Select(turn => turn.Outcome!.Value));
        Assert.Equal((53_000L, 200_000L), (state.Usage[0].ContextUsed!.Value, state.Usage[0].ContextLimit!.Value));
    }

    [Theory]
    // Antigravity: what came from a cache is beside the input, and the thinking in the output.
    [InlineData("""{"stopReason":"end_turn","usage":{"inputTokens":4000,"outputTokens":500,"cachedReadTokens":20000,"cachedWriteTokens":0,"thoughtTokens":450,"totalTokens":24500}}""", 24_000, 500, null)]
    // OpenCode: both are beside them.
    [InlineData("""{"stopReason":"end_turn","usage":{"inputTokens":40,"outputTokens":7,"totalTokens":9097,"thoughtTokens":50,"cachedReadTokens":9000},"_meta":{}}""", 9_040, 57, null)]
    // Grok: both are in them, over every response of the turn, and the context is its last one's.
    [InlineData("""{"stopReason":"end_turn","_meta":{"totalTokens":21000,"usage":{"inputTokens":42000,"outputTokens":100,"totalTokens":42100,"cachedReadTokens":41000,"reasoningTokens":70}}}""", 42_000, 100, 21_000)]
    public void Acp_ATurnsTokensAsEachAgentCountsThem(string result, int input, int output, int? context)
    {
        var state = Reduced(Run(Acp(), Prompt(1, "Go"), In($$$"""{"jsonrpc":"2.0","id":1,"result":{{{result}}} }""")));
        Assert.Equal(new LiveUsage(UsageScope.Turn, input, output, null, null, null, null), state.Usage.Single(usage => usage.Scope == UsageScope.Turn));
        Assert.Equal((long?)context, state.Usage.SingleOrDefault(usage => usage.Scope == UsageScope.ContextWindow)?.ContextUsed);
        Assert.Equal(TurnOutcome.Completed, Assert.Single(state.Turns).Outcome);
    }

    [Fact]
    public void Acp_AntigravitysTokensAreTheTurnsWhileItGoesOn()
    {
        var state = Reduced(Run(Acp(), Update("""{"sessionUpdate":"usage_update","used":0,"size":1000000}"""), Prompt(1, "Go"),
            Update("""{"sessionUpdate":"usage_update","used":13600,"size":1000000,"_meta":{"antigravity":{"turnUsage":{"inputTokens":2300,"outputTokens":300,"cachedReadTokens":11000,"cachedWriteTokens":0,"thoughtTokens":200,"totalTokens":13600}}}}""")));
        Assert.Equal((13_300L, 300L), (state.Usage.Single(usage => usage.Scope == UsageScope.Turn).Input!.Value, state.Usage.Single(usage => usage.Scope == UsageScope.Turn).Output!.Value));
        Assert.Equal(13_600, state.Usage.Single(usage => usage.Scope == UsageScope.ContextWindow).ContextUsed);
    }

    /// <summary>Grok names the tool only in its own details, and gives the call's description as its content while the user is asked.</summary>
    [Fact]
    public void Acp_AGrokCallsDescriptionIsNotItsResult()
    {
        const string tool = "\"_meta\":{\"x.ai/tool\":{\"version\":1,\"name\":\"run_terminal_command\",\"kind\":\"execute\"}}";
        var acp = Acp();
        var asked = Run(acp,
            In("""{"jsonrpc":"2.0","id":2,"result":{"sessionId":"ses_1","models":{"currentModelId":"grok-fixture","availableModels":[{"modelId":"default","_meta":{"totalContextTokens":1}},{"modelId":"grok-fixture","_meta":{"totalContextTokens":256000}}]}}}"""),
            Prompt(3, "Run it"),
            Update($$$"""{"sessionUpdate":"tool_call","toolCallId":"call_1","title":"run_terminal_command","rawInput":{"command":"dir","description":"List the files"},{{{tool}}} }"""),
            Update($$$"""{"sessionUpdate":"tool_call_update","toolCallId":"call_1","kind":"execute","title":"Execute `dir`","content":[{"type":"content","content":{"type":"text","text":"List the files"}}],"rawInput":{"command":"dir","description":"List the files"},{{{tool}}} }"""),
            Asks());
        Assert.Equal(["Run it", "Execute `dir`\n{\"command\":\"dir\",\"description\":\"List the files\"}"], Reduced(asked).Blocks.Select(block => block.Text));
        var state = Reduced([.. asked, .. Run(acp, Answers("""{"outcome":"selected","optionId":"yes"}"""),
            Update("""{"sessionUpdate":"tool_call_update","toolCallId":"call_1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"a.txt"}}],"rawInput":{"command":"dir","description":"List the files"},"rawOutput":{"type":"Bash","exit_code":0}}"""),
            In("""{"jsonrpc":"2.0","id":3,"result":{"stopReason":"end_turn","_meta":{"totalTokens":21000}}}"""))]);
        Assert.Equal("grok-fixture", Assert.Single(state.Turns).Model);
        var call = state.Blocks.Single(block => block.Kind == BlockKind.ToolCall);
        Assert.Equal(("run_terminal_command", (bool?)false), (call.ToolName, call.IsError));
        Assert.Equal("a.txt", state.Blocks.Single(block => block.Kind == BlockKind.ToolResult).Text);
        Assert.Equal(new LiveUsage(UsageScope.ContextWindow, null, null, 21_000, 256_000, null, null), Assert.Single(state.Usage));
    }

    [Fact]
    public void Acp_ASessionLoadedIsReplayed_AndItsAnswerEndsTheLastMessageAndNamesTheModel()
    {
        var acp = Acp();
        var loaded = Run(acp, Out("""{"jsonrpc":"2.0","id":2,"method":"session/load","params":{"sessionId":"ses_1","cwd":"C:\\fixture","mcpServers":[]}}"""),
            Says("user_message_chunk", "Hello"), Says("agent_message_chunk", "Hi."),
            In("""{"jsonrpc":"2.0","id":2,"result":{"configOptions":[{"id":"mode","category":"mode","currentValue":"build"},{"id":"model","category":"model","currentValue":"provider/fixture"}]}}"""));
        var state = Reduced(loaded);
        Assert.Empty(state.Turns);
        Assert.Equal([(BlockKind.UserText, "Hello", true), (BlockKind.AssistantText, "Hi.", true)], state.Blocks.Select(block => (block.Kind, block.Text, block.Finished)));
        Assert.Equal(new TurnStarted("provider/fixture"), Run(acp, Prompt(3, "Go on"))[0].Payload);
    }

    [Fact]
    public void Acp_AModelAskedForIsTheSessionsOnlyOnceTheAgentTakesIt()
    {
        var acp = Acp();
        var next = 100;
        string? Model() => Assert.IsType<TurnStarted>(Run(acp, Prompt(++next, "Go"), Stops(next, "end_turn"))[0].Payload).Model;
        static (LiveDirection, string) Asks(int id, string model) => Out($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"session/set_model","params":{"sessionId":"ses_1","modelId":"{{{model}}}"}}""");
        static (LiveDirection, string) Sets(int id, string value) => Out($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"session/set_config_option","params":{"sessionId":"ses_1","configId":"model","value":"{{{value}}}"}}""");
        static (LiveDirection, string) Refuses(int id) => In($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32602,"message":"No such model."}}""");
        static string Options(string model) => $$$"""[{"id":"fast","type":"boolean","currentValue":true},{"id":"model","category":"model","type":"select","currentValue":"{{{model}}}","options":[]}]""";
        Run(acp, In("""{"jsonrpc":"2.0","id":2,"result":{"sessionId":"ses_1","models":{"currentModelId":"first","availableModels":[]}}}"""));
        Assert.Equal("first", Model());
        Run(acp, Asks(3, "second"));
        Assert.Equal("first", Model());
        Run(acp, In("""{"jsonrpc":"2.0","id":3,"result":{}}"""));
        Assert.Equal("second", Model());
        Run(acp, Asks(4, "refused"), Refuses(4));
        Assert.Equal("second", Model());
        // The answer to a change of an option gives them all as they now are, which need not be what was asked for.
        Run(acp, Sets(5, "asked"));
        Assert.Equal("second", Model());
        Run(acp, In($$$"""{"jsonrpc":"2.0","id":5,"result":{"configOptions":{{{Options("third")}}} }}"""));
        Assert.Equal("third", Model());
        Run(acp, Sets(6, "refused"), Refuses(6));
        Assert.Equal("third", Model());
        Run(acp, Update($$$"""{"sessionUpdate":"config_option_update","configOptions":{{{Options("fourth")}}} }"""));
        Assert.Equal("fourth", Model());
    }

    [Fact]
    public void Acp_ARequestLeftUnansweredGoesWithItsTurn_AndSoDoWhatItsOptionsMeant()
    {
        var acp = Acp();
        for (var i = 0; i < 300; i++)
        {
            Run(acp, Prompt(10 + i, "Go"), Asks());
            Assert.Equal(1, acp.Kept.Approvals);
            Run(acp, Stops(10 + i, "cancelled"));
            Assert.Equal((0, 0), acp.Kept);
        }
        // The same id again, with the same option for the opposite.
        var state = Reduced(Run(acp, Prompt(500, "Go"), In("""{"jsonrpc":"2.0","id":1,"method":"session/request_permission","params":{"sessionId":"ses_1","toolCall":{"toolCallId":"call_1"},"options":[{"optionId":"yes","name":"No","kind":"reject_once"}]}}"""),
            Answers("""{"outcome":"selected","optionId":"yes"}"""), Stops(500, "end_turn")));
        Assert.Equal((ApprovalState.Rejected, true), (Assert.Single(state.Approvals).State, Assert.Single(state.Turns).ApprovalRejected));
    }

    [Fact]
    public void Acp_WhatCallsAreKnownByIsBounded_WithTheOneThatComesCounted()
    {
        var acp = Acp();
        Run(acp, Prompt(1, "Go"));
        // Each as long as may be: 512 characters of its id, as many of its block's, and 256 of its tool's name.
        const int each = 2 * LiveBounds.IdLimit + LiveBounds.NameLimit;
        for (var i = 0; i < 103; i++)
        {
            Run(acp, Update($$$"""{"sessionUpdate":"tool_call","toolCallId":"{{{i.ToString("000") + new string('c', LiveBounds.IdLimit - 3)}}}","name":"{{{new string('n', 300)}}}","title":"Look","status":"pending"}"""));
            Assert.Equal((Math.Min(i + 1, 102), Math.Min(i + 1, 102) * each), acp.KeptCalls);
            Assert.InRange(acp.KeptCalls.Names, 1, AcpLiveNormalizer.MaxCallNames);
        }
    }

    [Fact]
    public void Acp_WhatTheOptionsOfAllRequestsTakeTogetherIsBounded()
    {
        var acp = Acp();
        var events = Run(acp, Prompt(1000, "Go"));
        // A hundred requests of fifty options, each with the longest id there may be: 5 MiB if all were kept.
        static string Option(int i) => i.ToString("00") + new string('o', LiveBounds.IdLimit - 2);
        var options = string.Join(",", Enumerable.Range(0, 50).Select(i => $$$"""{"optionId":"{{{Option(i)}}}","name":"Option","kind":"{{{(i % 2 == 0 ? "allow_once" : "reject_once")}}}"}"""));
        for (var i = 0; i < 100; i++)
        {
            events.AddRange(Run(acp, In($$$"""{"jsonrpc":"2.0","id":{{{i}}},"method":"session/request_permission","params":{"sessionId":"ses_1","toolCall":{"toolCallId":"call_{{{i}}}"},"options":[{{{options}}}]}}""")));
            Assert.InRange(acp.KeptBytes.Approvals, 1, NativeLiveNormalizer.MaxKeptBytes);
        }
        // Those let go of are told as over; the newest are answered as ever.
        Assert.InRange(acp.Kept.Approvals, 2, 99);
        var expired = events.Select(live => live.Payload).OfType<ApprovalChanged>().Where(approval => approval.State == ApprovalState.Expired).Select(approval => approval.RequestId).ToList();
        Assert.Equal(Enumerable.Range(0, 100 - acp.Kept.Approvals).Select(i => i.ToString()), expired);
        foreach (var (id, option, state) in new[] { (98, 48, ApprovalState.Accepted), (99, 49, ApprovalState.Rejected) })
            Assert.Equal(state, Assert.IsType<ApprovalChanged>(Assert.Single(Run(acp, Out($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"outcome":{"outcome":"selected","optionId":"{{{Option(option)}}}"} }}"""))).Payload).State);
        Run(acp, Stops(1000, "end_turn"));
        Assert.Equal(((0, 0), (0L, 0L)), (acp.Kept, acp.KeptBytes));
    }

    [Fact]
    public void Acp_APromptThatFailsWhileItWaitsLeavesTheTurnUnderWayAsItIs()
    {
        var acp = Acp();
        var events = Run(acp, Prompt(1, "First"), Says("agent_message_chunk", "Work"),
            Update("""{"sessionUpdate":"usage_update","used":13600,"size":1000000,"_meta":{"antigravity":{"turnUsage":{"inputTokens":2300,"outputTokens":300,"cachedReadTokens":11000,"totalTokens":13600}}}}"""),
            Prompt(2, "Second"), Prompt(3, "Third"), In("""{"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"Busy."}}"""));
        var during = Reduced(events);
        Assert.Equal("prompt:1", during.OpenTurn?.TurnId);
        Assert.Equal([("prompt:1", (TurnOutcome?)null), ("prompt:2", (TurnOutcome?)TurnOutcome.Failed)], during.Turns.Select(turn => (turn.TurnId!, turn.Outcome)));
        Assert.Equal(new LiveUsage(UsageScope.Turn, 13_300, 300, null, null, null, null), during.Usage.Single(usage => usage.Scope == UsageScope.Turn));
        Assert.Equal(["First", "Work", "Second", "Busy."], during.Blocks.Select(block => block.Text));
        // An answer with tokens of its own is no different.
        events.AddRange(Run(acp, In("""{"jsonrpc":"2.0","id":3,"result":{"stopReason":"cancelled","usage":{"inputTokens":1,"outputTokens":1,"totalTokens":2},"_meta":{"totalTokens":2}}}""")));
        var after = Reduced(events);
        Assert.Equal("prompt:1", after.OpenTurn?.TurnId);
        Assert.Equal(during.Usage, after.Usage);
        // The words that follow are still the same message, and the turn ends as it would have.
        events.AddRange(Run(acp, Says("agent_message_chunk", "ing"), Stops(1, "end_turn")));
        var ended = Reduced(events);
        Assert.Equal("Working", ended.Blocks[1].Text);
        Assert.Null(ended.OpenTurn);
        Assert.Equal([TurnOutcome.Completed, TurnOutcome.Failed, TurnOutcome.Cancelled], ended.Turns.Select(turn => turn.Outcome!.Value));
        Assert.Contains(ended.Usage, usage => usage.Scope == UsageScope.Turn);
        // The next one counts from nothing.
        events.AddRange(Run(acp, Prompt(4, "Fourth")));
        var next = Reduced(events);
        Assert.Equal("prompt:4", next.OpenTurn?.TurnId);
        Assert.DoesNotContain(next.Usage, usage => usage.Scope == UsageScope.Turn);
    }

    [Fact]
    public void Acp_ATurnsCallsAreBounded_AndOneWhoseInputWasLetGoOfIsStillShownWhole()
    {
        var acp = Acp();
        var events = Run(acp, Prompt(1, "Go"));
        // Together far longer than what is kept of them.
        for (var i = 0; i < NativeLiveNormalizer.MaxOpen + 100; i++)
            events.AddRange(Run(acp, Update($$$"""{"sessionUpdate":"tool_call","toolCallId":"c{{{i}}}","title":"Write","kind":"edit","status":"pending","rawInput":{"text":"{{{new string('w', 1000)}}}"}}""")));
        Assert.Equal(NativeLiveNormalizer.MaxOpen, acp.Kept.Blocks);
        // The oldest was let go of; of one after it only the title comes, and is not taken for all there is of it.
        Assert.DoesNotContain(Run(acp, Update("""{"sessionUpdate":"tool_call_update","toolCallId":"c200","title":"Write a.txt"}""")), live => live.Payload is BlockChanged { Change: BlockChange.Replace });
        Assert.Contains(Run(acp, Update("""{"sessionUpdate":"tool_call_update","toolCallId":"c200","title":"Write a.txt","rawInput":{"text":"new"}}""")),
            live => live.Payload is BlockChanged { Change: BlockChange.Replace, Text: "Write a.txt\n{\"text\":\"new\"}" });
        Run(acp, Stops(1, "end_turn"));
        Assert.Equal((0, 0), acp.Kept);
    }

    [Fact]
    public void Normalizers_GiveNothingForWhatTheyDoNotKnow()
    {
        foreach (var message in new[] { "not json", "[]", "7", "{}", """{"method":7}""", """{"method":"turn/started"}""", """{"method":"item/started","params":{"item":[]}}""",
            """{"method":"session/update","params":{"sessionId":"ses_1","update":"x"}}""", """{"method":"session/update","params":{"sessionId":"ses_1","update":{"sessionUpdate":"new_kind"}}}""", """{"id":9,"result":null}""" })
            foreach (var direction in new[] { LiveDirection.FromAgent, LiveDirection.ToAgent })
            {
                Assert.Empty(Codex().Normalize(direction, message));
                Assert.Empty(Acp().Normalize(direction, message));
            }
    }
}
