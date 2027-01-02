using System.Collections.Concurrent;
using System.Reflection;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Which run and which conversation a pane is in, and that nothing of an earlier one passes for it.</summary>
public sealed class SessionRunTrackerTests
{
    private const string Live = "0123456789abcdef0123456789abcdef", First = "11234567-89ab-4def-8123-456789abcdef", Second = "21234567-89ab-4def-8123-456789abcdef";

    [Fact]
    public void ARunIsItsPaneAndItsStart()
    {
        Assert.Equal(new RunKey(Live, 1), new RunKey(Live, 1));
        Assert.NotEqual(new RunKey(Live, 1), new RunKey(Live, 2));
        Assert.NotEqual(new RunKey(Live, 1), new RunKey("another", 1));
        Assert.Equal(new SessionStamp(new(Live, 1), 3), new SessionStamp(new(Live, 1), 3));
        Assert.NotEqual(new SessionStamp(new(Live, 1), 3), new SessionStamp(new(Live, 1), 4));
        Assert.NotEqual(new SessionStamp(new(Live, 1), 3), new SessionStamp(new(Live, 2), 3));
    }

    [Fact]
    public void APaneThatWasNeverStartedIsInNoRunYetAndSaysSo()
    {
        var tracker = new SessionRunTracker(Live, First);
        Assert.Equal(Live, tracker.LiveId);
        Assert.Equal(new SessionStamp(new(Live, 0), 0), tracker.CurrentStamp);
        Assert.Equal(tracker.CurrentStamp.Run, tracker.CurrentRunKey);
        // What was never taken from a pane is of none.
        Assert.False(tracker.IsCurrent(default(RunKey)));
        Assert.False(tracker.IsCurrent(default(SessionStamp)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void APaneHasAnId(string? none) => Assert.ThrowsAny<ArgumentException>(() => new SessionRunTracker(none!));

    [Fact]
    public void EachStartIsAnotherRunAndTheOnesBeforeAreOver()
    {
        var tracker = new SessionRunTracker(Live, First);
        var before = tracker.CurrentRunKey;
        var one = tracker.BeginRun();
        Assert.Equal(new RunKey(Live, 1), one);
        Assert.Equal(one, tracker.CurrentRunKey);
        Assert.True(tracker.IsCurrent(one));
        // One that came to nothing is a run as well: the next is another.
        var two = tracker.BeginRun();
        Assert.Equal(new RunKey(Live, 2), two);
        Assert.False(tracker.IsCurrent(before));
        Assert.False(tracker.IsCurrent(one));
        Assert.True(tracker.IsCurrent(two));
    }

    [Fact]
    public void AStartIsTheRunItWasPreparedAs_Once()
    {
        var tracker = new SessionRunTracker(Live, First);
        var before = tracker.BeginRun();
        var reserved = tracker.ReserveRun();
        Assert.Equal(new RunKey(Live, 2), reserved);
        // What was asked of the run before is of that one alone from here on.
        Assert.Equal((false, true), (tracker.IsCurrent(before), tracker.IsCurrent(reserved)));
        var stamp = tracker.CurrentStamp;
        Assert.Equal(reserved, tracker.BeginRun(reserved));
        Assert.True(tracker.IsCurrent(stamp));
        // Begun already, it is no other start's.
        Assert.Equal(new RunKey(Live, 3), tracker.BeginRun(reserved));
    }

    [Fact]
    public void ARunThatWasReservedForAnotherStartIsNotTaken()
    {
        var tracker = new SessionRunTracker(Live, First);
        var abandoned = tracker.ReserveRun();
        // One that nothing was prepared for, a shell's, never passes for it.
        Assert.Equal(new RunKey(Live, 2), tracker.BeginRun());
        Assert.Equal(new RunKey(Live, 3), tracker.BeginRun(abandoned));
        var (first, second) = (tracker.ReserveRun(), tracker.ReserveRun());
        Assert.NotEqual(first, second);
        Assert.Equal(new RunKey(Live, 6), tracker.BeginRun(first));
        // A conversation found meanwhile leaves the reservation as it is.
        var reserved = tracker.ReserveRun();
        Assert.True(tracker.InConversation(Second));
        Assert.Equal(reserved, tracker.BeginRun(reserved));
    }

    [Fact]
    public void AnAbandonedReservationLeavesTheRunBefore_AndItsKeyIsNeverGivenAgain()
    {
        var tracker = new SessionRunTracker(Live, First);
        var begun = tracker.BeginRun();
        var stamp = tracker.CurrentStamp;
        var reserved = tracker.ReserveRun();
        Assert.True(tracker.AbandonRun(reserved));
        // Nothing was started, so what was asked of the run before holds still.
        Assert.Equal((true, true, false), (tracker.IsCurrent(begun), tracker.IsCurrent(stamp), tracker.IsCurrent(reserved)));
        Assert.False(tracker.AbandonRun(reserved));
        // A start that comes with it all the same is another run, and so is the next one prepared.
        var next = tracker.ReserveRun();
        Assert.Equal(new RunKey(Live, 3), next);
        Assert.Equal(new RunKey(Live, 4), tracker.BeginRun(reserved));
        // One that has begun, or that another start came after, is not taken back.
        Assert.False(tracker.AbandonRun(next));
        Assert.False(tracker.AbandonRun(tracker.CurrentRunKey));
        Assert.Equal(new RunKey(Live, 4), tracker.CurrentRunKey);
        // Of two prepared, the run before is the last that was begun, and a conversation found meanwhile stays found.
        var (first, second) = (tracker.ReserveRun(), tracker.ReserveRun());
        Assert.True(tracker.InConversation(Second));
        Assert.False(tracker.AbandonRun(first));
        Assert.True(tracker.AbandonRun(second));
        Assert.Equal(new SessionStamp(new(Live, 4), 1), tracker.CurrentStamp);
    }

    /// <summary>A lead resumed while its worktree is being removed: refused before it is prepared, or, should the removal begin only then, as it would start.</summary>
    [Fact]
    public void AStartRefusedForAFolderBeingRemovedLeavesNoRunReserved()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string path = @"C:\Users\me\AppData\Local\SicTermWorktrees\site-builder-ab12cd";
        var pane = new SavedPane("p", "claude", "", path, "", First);
        var (claims, tracker, exits) = (new WorktreeClaims(), new SessionRunTracker(Live, First), new RunExits());
        var ran = tracker.BeginRun();
        exits.Begin(ran);
        exits.Show();
        var before = tracker.CurrentStamp;
        // The two looks a start has: ahead of what is made for it (MainWindow.LeadArguments), and as it begins (SessionPane.StartAsync).
        RunKey? Prepare() => claims.IsBeingRemoved(pane) ? null : tracker.ReserveRun();
        bool Begin(RunKey prepared)
        {
            if (claims.IsBeingRemoved(pane)) { tracker.AbandonRun(prepared); return false; }
            exits.Begin(tracker.BeginRun(prepared));
            return true;
        }
        using (claims.Remove(path)) Assert.Null(Prepare());
        Assert.Equal(before, tracker.CurrentStamp);
        var refused = Prepare();
        Assert.NotNull(refused);
        using (claims.Remove(path)) Assert.False(Begin(refused.Value));
        Assert.Equal(before, tracker.CurrentStamp);
        Assert.False(tracker.AbandonRun(refused.Value));
        // The program before is the pane's last still, however late its exit comes, and that is not the end of what the refused start made.
        Assert.Equal(RunExit.Told, exits.Ended(ran, 0));
        Assert.False(refused.Value.EndedBy(ran));
        // The folder stayed after all: the next start is a run of its own.
        var next = Prepare();
        Assert.True(Begin(next!.Value));
        Assert.NotEqual(refused, next);
        Assert.True(tracker.IsCurrent(next.Value));
    }

    /// <summary>The app's part of that: the look comes before the run and the record, and a start refused later gives both up.</summary>
    [Fact]
    public void TheWindowLooksAtTheFolderBeforeItReservesARun_AndGivesUpOneThatIsRefused()
    {
        static string Method(string file, string signature)
        {
            var source = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");
            var start = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(start >= 0, signature);
            return source[start..source.IndexOf("\n    }\n", start, StringComparison.Ordinal)];
        }
        static void InOrder(string body, params string[] parts)
        {
            var at = -1;
            foreach (var part in parts)
            {
                var next = body.IndexOf(part, at + 1, StringComparison.Ordinal);
                Assert.True(next > at, part);
                at = next;
            }
        }
        InOrder(Method("MainWindow.Teams.cs", "private string[]? LeadArguments("), "WorktreeGoing(pane.Descriptor)", "existing?.TokenLifetime.Cancel();", "run = pane.ReserveRun();", "Leads(pane.Descriptor.Id, team);");
        InOrder(Method("SessionPane.cs", "internal async Task StartAsync(TerminalLaunchRequest request"), "FolderProblem?.Invoke(Descriptor)", "AbandonRun(prepared);", "throw new InvalidOperationException(folderProblem);", "Controller.BeginRun(request.Run);");
        InOrder(Method("MainWindow.Start.cs", "private async Task<bool> StartPaneAsync("), "finally", "EndUnstarted(pane);");
        InOrder(Method("MainWindow.Runs.cs", "private void EndUnstarted("), "pane.AbandonRun(pane.CurrentRunKey);", "team.Carrier?.End();", "team.TokenLifetime.Cancel();");
        // A new session refused as its launch is made leaves no pane behind.
        InOrder(Method("MainWindow.Start.cs", "private async Task<SessionPane?> StartNewAsync("), "try\n", "await NewSessionLaunchAsync(definition!, saved, pane)", "await ClosePaneAsync(failed, pane, decided: true, startFailed: true, splitOf: target?.Pane);");
    }

    [Fact]
    public void ARunEndsWhatWasMadeForItOrBeforeItInItsPaneAlone()
    {
        var run = new RunKey(Live, 2);
        Assert.True(run.EndedBy(run));
        Assert.True(run.EndedBy(new(Live, 3)));
        Assert.False(run.EndedBy(new(Live, 1)));
        Assert.False(run.EndedBy(new("another", 2)));
    }

    [Fact]
    public void ARestartInTheSameConversationLeavesTheRevisionAndEndsTheStamp()
    {
        var tracker = new SessionRunTracker(Live, First);
        tracker.BeginRun();
        var stamp = tracker.CurrentStamp;
        tracker.BeginRun();
        Assert.False(tracker.InConversation(First));
        Assert.Equal(stamp.IdentityRevision, tracker.CurrentStamp.IdentityRevision);
        Assert.False(tracker.IsCurrent(stamp));
    }

    [Fact]
    public void AnotherConversationEndsTheStampAndNotTheRun()
    {
        var tracker = new SessionRunTracker(Live, First);
        var run = tracker.BeginRun();
        var stamp = tracker.CurrentStamp;
        Assert.True(tracker.InConversation(Second));
        Assert.True(tracker.IsCurrent(run));
        Assert.False(tracker.IsCurrent(stamp));
        Assert.Equal(new SessionStamp(run, stamp.IdentityRevision + 1), tracker.CurrentStamp);
    }

    /// <summary>What was read before the pane left a conversation is not taken for what it holds once it is back.</summary>
    [Fact]
    public void ReturningToAConversationIsAnotherStampThanTheFirstTime()
    {
        var tracker = new SessionRunTracker(Live, First);
        tracker.BeginRun();
        var stamp = tracker.CurrentStamp;
        Assert.True(tracker.InConversation(Second));
        Assert.True(tracker.InConversation(First));
        Assert.False(tracker.IsCurrent(stamp));
        Assert.Equal(stamp.IdentityRevision + 2, tracker.CurrentStamp.IdentityRevision);
    }

    [Fact]
    public void AConversationFoundOrLetGoOfIsAnotherAndTheSameOneIsNot()
    {
        var tracker = new SessionRunTracker(Live);
        Assert.False(tracker.InConversation(null));
        Assert.True(tracker.InConversation(First));
        Assert.False(tracker.InConversation(First));
        // An id is one whatever the case it was written in, as the panes compare it.
        Assert.False(tracker.InConversation(First.ToUpperInvariant()));
        Assert.True(tracker.InConversation(null));
        Assert.Equal(2, tracker.CurrentStamp.IdentityRevision);
    }

    [Fact]
    public void AnotherPanesRunIsNeverThisOnes()
    {
        var (one, other) = (new SessionRunTracker("one", First), new SessionRunTracker("other", First));
        Assert.Equal(one.BeginRun().Generation, other.BeginRun().Generation);
        Assert.False(one.IsCurrent(other.CurrentRunKey));
        Assert.False(one.IsCurrent(other.CurrentStamp));
    }

    /// <summary>A view that changes cannot make a run stale: nothing here takes one or tells of one.</summary>
    [Fact]
    public void NoViewIsPartOfWhatARunIs()
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        foreach (var type in new[] { typeof(RunKey), typeof(SessionStamp), typeof(ProcessKey), typeof(BackendIdentity), typeof(SessionRunTracker), typeof(ISessionBackend), typeof(ITerminalSession) })
        {
            Assert.DoesNotContain(type.GetFields(All), field => field.FieldType == typeof(ViewMode));
            Assert.DoesNotContain(type.GetProperties(All), property => property.PropertyType == typeof(ViewMode));
            Assert.DoesNotContain(type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)).SelectMany(method => method.GetParameters()), parameter => parameter.ParameterType == typeof(ViewMode));
        }
    }

    [Fact]
    public void StartsAtOnceAreEachARunOfTheirOwn()
    {
        const int Starts = 2000;
        var tracker = new SessionRunTracker(Live, First);
        var runs = new ConcurrentBag<RunKey>();
        Parallel.For(0, Starts, _ => runs.Add(tracker.BeginRun()));
        Assert.Equal(Enumerable.Range(1, Starts).Select(number => (long)number), runs.Select(run => run.Generation).Order());
        Assert.Equal(Starts, tracker.CurrentRunKey.Generation);
    }

    /// <summary>A start and a change of conversation at the same time are both counted, and no reader sees either go back.</summary>
    [Fact]
    public void NothingIsLostBetweenStartsAndConversationsAndNothingGoesBack()
    {
        const int Each = 2000;
        var tracker = new SessionRunTracker(Live);
        var moved = 0;
        var wentBack = 0;
        Parallel.Invoke(
            () => { for (var index = 0; index < Each; index++) tracker.BeginRun(); },
            () => { for (var index = 0; index < Each; index++) if (tracker.InConversation(index % 2 == 0 ? First : Second)) moved++; },
            () =>
            {
                var last = tracker.CurrentStamp;
                for (var index = 0; index < Each; index++)
                {
                    var now = tracker.CurrentStamp;
                    if (now.Run.Generation < last.Run.Generation || now.IdentityRevision < last.IdentityRevision) wentBack++;
                    last = now;
                }
            });
        Assert.Equal((Each, 0), (moved, wentBack));
        Assert.Equal(new SessionStamp(new(Live, Each), Each), tracker.CurrentStamp);
    }
}
