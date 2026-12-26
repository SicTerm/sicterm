using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// <summary>
/// A sub-agent whose turn is over while a background task of its runs: it goes on reporting work (from 2.1.326), so its Stop and its transcript say where its
/// turns end. Records as Claude Code 2.1.356 writes them.
/// </summary>
public sealed class LeadBackgroundTaskTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private const string Ending = "Three builders are at work.";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-lead-task-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public LeadBackgroundTaskTests()
    {
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "lead.jsonl");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static string At(double seconds) => (T0 + TimeSpan.FromSeconds(seconds)).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static object User(string text, double at, string origin = "human") =>
        new { type = "user", message = new { role = "user", content = text }, origin = new { kind = origin }, timestamp = At(at) };

    private static object Reply(string id, string text, double at) => new
    {
        type = "assistant", isSidechain = false, timestamp = At(at),
        message = new { id, model = "claude-opus-5-5", role = "assistant", stop_reason = "end_turn", content = new object[] { new { type = "text", text } } }
    };

    private static object Note(string subtype, double at) => new { type = "system", subtype, isSidechain = false, timestamp = At(at) };

    private static object Queue(string operation, double at, string? content = null) =>
        content is null ? new { type = "queue-operation", operation, timestamp = At(at) } : new { type = "queue-operation", operation, content, timestamp = At(at) };

    private void Write(params object[] records) => File.AppendAllText(_path, string.Concat(records.Select(record => JsonSerializer.Serialize(record) + "\n")));

    /// <summary>The turn as it ended: the reply, its duration a moment later, and the bookkeeping.</summary>
    private void WriteEnd() => Write(User("go", 0), Reply("msg_1", Ending, 26), Note("turn_duration", 26.03), new { type = "data-flow-records" }, new { type = "last-prompt" },
        new { type = "session-owner" }, Note("away_summary", 206));

    /// <summary>What a background task's end writes as its notice begins a turn, before the lead says a word.</summary>
    private void WriteNotice(double at) => Write(Queue("enqueue", at, "<task-notification>\n<task-id>b1</task-id>"), Queue("dequeue", at + 0.005), User("<task-notification>\n<task-id>b1</task-id>", at + 0.015, "task-notification"));

    [Fact]
    public void ASubAgentsTurn_EndsAtItsStop_ThoughItsBackgroundTaskKeepsItReportingWork()
    {
        var now = T0;
        var child = new ChildTurns(TurnSignal.StopHook, () => now);
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        now = T0.AddMinutes(1);
        Assert.True(child.StopHookFired(now, background: true));
        // Said before the reply was found, and after: neither takes the Stop back nor begins a turn of its own.
        child.Reported(ProgramState.Working);
        Assert.True(child.EndPending);
        // Not on the Stop alone: a hook may have continued the turn.
        Assert.True(child.OverUnshown);
        Assert.False(child.TryConfirm(turn, child.EndGeneration, "built"));
        Assert.True(child.ShowOver(true, child.EndGeneration, now));
        Assert.False(child.OverUnshown);
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "built"));
        child.Reported(ProgramState.Working);
        Assert.True(child.Current is { Status: TurnStatus.Done, Self: false, MoreExpected: true });
        // The task's notice began a turn of its own: its Stop says so.
        now = T0.AddMinutes(5);
        Assert.True(child.StopHookFired(now));
        Assert.True(child.Current is { Status: TurnStatus.Working, Self: true });
        Assert.True(child.EndPending);
        // Nothing runs on after that Stop: work reported now is work.
        child.Reported(ProgramState.Working);
        Assert.False(child.EndPending);
        // The lead's next message, and a prompt, are taken as ever.
        now = T0.AddMinutes(6);
        Assert.True(child.StopHookFired(now, background: true));
        child.Reported(ProgramState.Blocked, "permission");
        Assert.True(child.Current is { Status: TurnStatus.Blocked });
        child.Reported(ProgramState.Working);
        Assert.False(child.EndPending);
    }

    [Fact]
    public void ATurnAHookContinuedAfterItsStop_IsNotOver_ThoughNoReportSaysSo()
    {
        var now = T0.AddSeconds(26);
        var child = new ChildTurns(TurnSignal.StopHook, () => now);
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        var source = new TranscriptSource(_path);
        Write(User("go", 0), Reply("msg_1", "First words.", 26));
        Assert.True(child.StopHookFired(now, background: true));
        bool? Over() => TranscriptTail.TurnOver(source, child.LastStopAt!.Value);
        // Its other Stop hooks may still run.
        Assert.Null(Over());
        // One continued it: that Stop ended nothing.
        Write(new { type = "user", isMeta = true, message = new { role = "user", content = "Stop hook feedback: the tests fail." }, timestamp = At(27) });
        Assert.False(Over());
        // The summary of the hooks, should it come after, ends nothing either.
        Write(Note("stop_hook_summary", 27.01));
        Assert.False(Over());
        var read = child.EndGeneration;
        Assert.True(child.ShowOver(false, read, now));
        Assert.Equal((false, false, TurnStatus.Working, ChildState.Working), (child.EndPending, child.OverUnshown, child.Current!.Status, child.State));
        Assert.False(child.TryConfirm(turn, "First words."));
        // An answer of before anything changed says nothing.
        Assert.False(child.ShowOver(true, read, now));
        // Its next Stop ends it, once its end is written.
        Write(Reply("msg_2", "Fixed.", 40));
        now = T0.AddSeconds(40);
        Assert.True(child.StopHookFired(now, background: true));
        Write(Note("stop_hook_summary", 40.1));
        Assert.True(Over());
        Write(Note("turn_duration", 40.2), new { type = "cost-state" }, Note("away_summary", 100));
        Assert.True(Over());
        Assert.True(child.ShowOver(true, child.EndGeneration, now));
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "Fixed."));
        Assert.Single(child.Turns);
    }

    [Fact]
    public void ATurnBackgroundWorkBegan_IsOneOfTheSubAgentsOwn_FromWhenItIsSeen()
    {
        var now = T0.AddSeconds(26);
        var child = new ChildTurns(TurnSignal.StopHook, () => now);
        var source = new TranscriptSource(_path);
        bool? Over() => TranscriptTail.TurnOver(source, child.LastStopAt!.Value);
        var turn = child.Begin();
        child.Reported(ProgramState.Working);
        WriteEnd();
        child.StopHookFired(now, background: true);
        Assert.False(child.MayBeginUnreported);
        child.ShowOver(true, child.EndGeneration, now);
        Assert.True(child.TryConfirm(turn, child.EndGeneration, "Started."));
        Assert.Equal((ChildState.Idle, true), (child.State, child.MayBeginUnreported));
        // Nothing reported: it said it works throughout.
        child.Reported(ProgramState.Working);
        Assert.Equal((ChildState.Idle, true), (child.State, Over()));
        WriteNotice(300);
        var began = now = T0.AddSeconds(301);
        Assert.False(Over());
        var read = child.EndGeneration;
        now = T0.AddSeconds(303);
        Assert.True(child.ShowOver(false, read, began));
        Assert.True(child is { State: ChildState.Working, MayBeginUnreported: false, Current: { Self: true, Status: TurnStatus.Working } own } && own.Follows == turn && own.StartedAt == began);
        // Its Stop, fired as the look was still under way, is its own.
        Assert.True(child.StopHookFired(T0.AddSeconds(302)));
        Assert.True(child.TryConfirm("turn_2", child.EndGeneration, "The build passed."));
        // None is looked for after a Stop with nothing left running, nor while the user has it.
        Assert.False(child.MayBeginUnreported);
        Assert.False(child.ShowOver(false, child.EndGeneration, now));
    }

    [Fact]
    public void ANoticeQueuedSinceTheStop_LeavesTheTurnUnknown_UntilItsMessageIsWritten()
    {
        var (source, stopped) = (new TranscriptSource(_path), T0.AddSeconds(26));
        // One of long before, which nothing took up: the process ended.
        Write(User("go", -90), Queue("enqueue", -80, "<task-notification>\n<task-id>b0</task-id>"));
        WriteEnd();
        Assert.True(TranscriptTail.TurnOver(source, stopped));
        Write(Queue("enqueue", 300, "<task-notification>\n<task-id>b1</task-id>"));
        Assert.Null(TranscriptTail.TurnOver(source, stopped));
        Write(Queue("remove", 301, "<task-notification>\n<task-id>b1</task-id>"));
        Assert.True(TranscriptTail.TurnOver(source, stopped));
        Write(Queue("enqueue", 302, "<task-notification>\n<task-id>b2</task-id>"), Queue("dequeue", 302.005));
        Assert.Null(TranscriptTail.TurnOver(source, stopped));
        Write(User("<task-notification>\n<task-id>b2</task-id>", 302.02, "task-notification"));
        Assert.False(TranscriptTail.TurnOver(source, stopped));
    }

    [Fact]
    public void OneOfTwoQueuedSinceTheStop_TakenBack_LeavesTheOther()
    {
        const string first = "<task-notification>\n<task-id>b1</task-id>", second = "<task-notification>\n<task-id>b2</task-id>";
        var (source, stopped) = (new TranscriptSource(_path), T0.AddSeconds(26));
        bool? Over(params object[] records) { Write(records); return TranscriptTail.TurnOver(source, stopped); }
        WriteEnd();
        Assert.Null(Over(Queue("enqueue", 300, first), Queue("enqueue", 300.01, second)));
        Assert.Null(Over(Queue("remove", 301, second)));
        Assert.True(Over(Queue("remove", 302, first)));
        // The user takes back their own, and the notice stays.
        Assert.Null(Over(Queue("enqueue", 303, first), Queue("enqueue", 304, "Also this"), Queue("popAll", 305, "Also this")));
        Assert.True(Over(Queue("remove", 306, first)));
        Assert.True(Over(Queue("enqueue", 307, "And this"), Queue("popAll", 308, "And this")));
        // One is being taken up as the other goes.
        Assert.Null(Over(Queue("enqueue", 309, first), Queue("enqueue", 309.01, second), Queue("dequeue", 309.02), Queue("remove", 309.03, second)));
        Assert.False(Over(User(first, 309.04, "task-notification")));
    }

    [Fact]
    public void ARecordBeingWritten_SaysNothingOfTheTurn()
    {
        WriteEnd();
        File.AppendAllText(_path, "{\"type\":\"us");
        Assert.Null(TranscriptTail.TurnOver(new(_path), T0.AddSeconds(26)));
        Assert.Throws<FileNotFoundException>(() => TranscriptTail.TurnOver(new(_path + "x"), T0));
    }

    [Fact]
    public void WhatIsNoLaterThanTheStop_SaysNothingOfTheTurn_WhoseReplyMayNotBeWrittenYet()
    {
        var source = new TranscriptSource(_path);
        var stopped = T0.AddSeconds(26);
        object Tool(double at) => new { type = "assistant", timestamp = At(at), message = new { id = "msg_t", role = "assistant", stop_reason = "tool_use", content = Array.Empty<object>() } };
        // The turn before is over, and nothing of this one is there.
        Write(User("first", -60), Reply("msg_0", "Ready.", -50), Note("turn_duration", -49.9));
        Assert.Null(TranscriptTail.TurnOver(source, stopped));
        // Its request, a tool call and its result, and something without a time: all of before the Stop, as far as is known.
        foreach (var record in new[] { User("go", 0), Tool(10), User("result", 20), new { type = "attachment" }, Note("compact_boundary", 21), User("summary", 21) })
        {
            Write(record);
            Assert.Null(TranscriptTail.TurnOver(source, stopped));
        }
        // The Stop is not taken back, and its reply and end come after all.
        var child = new ChildTurns(TurnSignal.StopHook, () => stopped);
        var turn = child.Begin();
        child.StopHookFired(stopped, background: true);
        Write(Reply("msg_1", "Built.", 25.9));
        Assert.Null(TranscriptTail.TurnOver(source, stopped));
        Write(Note("turn_duration", 26.2));
        Assert.True(TranscriptTail.TurnOver(source, stopped));
        Assert.True(child.ShowOver(true, child.EndGeneration, stopped) && child.TryConfirm(turn, child.EndGeneration, "Built."));
        // A tool called since is a turn that goes on.
        Write(Tool(30));
        Assert.False(TranscriptTail.TurnOver(source, stopped));
    }

    [Fact]
    public void AMessage_WaitsWhileBackgroundWorkMayHaveBegunATurn()
    {
        var now = T0.AddSeconds(26);
        ChildTurns Rested(bool background)
        {
            var child = new ChildTurns(TurnSignal.StopHook, () => now);
            var turn = child.Begin();
            child.Reported(ProgramState.Working);
            child.StopHookFired(now, background);
            if (background) child.ShowOver(true, child.EndGeneration, now);
            Assert.True(child.TryConfirm(turn, child.EndGeneration, "Started."));
            return child;
        }
        // Nothing runs on: nothing is asked of the transcript.
        Assert.Null(Rested(background: false).BeforeSend(null, 0, now));
        var child = Rested(background: true);
        var read = child.EndGeneration;
        Assert.Null(child.BeforeSend(true, read, now));
        // Not told, or told of before something changed.
        Assert.Equal(TeamRefusal.Unavailable, child.BeforeSend(null, read, now)!.Reason);
        Assert.Equal(TeamRefusal.Unavailable, child.BeforeSend(true, read - 1, now)!.Reason);
        Assert.Equal((ChildState.Idle, 1), (child.State, child.Turns.Count));
        // Begun: it is known from here on, and its reply is its own turn's.
        Assert.Equal(TeamRefusal.Busy, child.BeforeSend(false, read, now)!.Reason);
        Assert.True(child is { State: ChildState.Working, Current: { Self: true } });
        now = now.AddSeconds(5);
        child.StopHookFired(now);
        Assert.True(child.TryConfirm("turn_2", child.EndGeneration, "The build passed."));
        Assert.Equal("The build passed.", child.Answer("turn_2").Reply);
        Assert.Null(child.BeforeSend(null, child.EndGeneration, now));
    }
}
