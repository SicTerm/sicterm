using System.Diagnostics;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// A Codex lead's wake by Codex's queue: its words, the session it is for, what the session file shows of it, and the command. The records are as Codex 0.180.0 wrote
/// them against a stand-in for its model on December 23, 2026, cut to what is read.
/// </summary>
public sealed class CodexWakeTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);
    private const string A = "01a2a684-f494-73d2-9828-7a05562b8269", B = "01a2a685-76f1-7e22-aec8-f947edd77802", C = "01a2a685-5d2b-70c2-b420-db79445a6413";
    private const string Ours = "sic-aaaaaaaaaaaa", Theirs = "sic-bbbbbbbbbbbb";

    private readonly string _home = Path.Combine(Path.GetTempPath(), "sic-codex-wake-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, long> _ordinals = [];

    public CodexWakeTests() => Directory.CreateDirectory(_home);
    public void Dispose() => Directory.Delete(_home, recursive: true);

    // ---- A session file, record by record ----

    private string FileOf(string session) => Path.Combine(_home, "sessions", "2026", "12", "23", "rollout-2026-12-23T14-00-00-" + session + ".jsonl");

    private void Write(string session, double at, string type, JsonObject payload)
    {
        var ordinal = _ordinals[session] = _ordinals.GetValueOrDefault(session, -1) + 1;
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(session))!);
        File.AppendAllText(FileOf(session), new JsonObject { ["timestamp"] = T0.AddSeconds(at).ToString("O"), ["ordinal"] = ordinal, ["type"] = type, ["payload"] = payload }.ToJsonString() + "\n");
    }

    private void Begin(string session, double at, string? mark = Ours, JsonObject? more = null)
    {
        var meta = new JsonObject { ["id"] = session, ["timestamp"] = T0.AddSeconds(at).ToString("O"), ["cwd"] = "C:\\work", ["source"] = "cli", ["thread_source"] = "user" };
        foreach (var (name, value) in more ?? []) meta[name] = value?.DeepClone();
        Write(session, at, "session_meta", meta);
        if (more?["forked_from_id"] is null) Tools(session, at, full: true, mark is null ? [] : new() { ["mcp__sicterm"] = "# SicTeams [" + mark + "]" });
    }

    private void Tools(string session, double at, bool full, JsonObject tools) => Write(session, at, "world_state", new() { ["full"] = full, ["state"] = new JsonObject { ["tools"] = tools } });

    private void Started(string session, double at, string? trigger, string turn = "t") => Write(session, at, "event_msg", new()
    {
        ["type"] = "task_started", ["turn_id"] = turn, ["turn_attribution"] = trigger is null ? null : new JsonObject { ["turn_id"] = turn, ["turn_trigger"] = trigger }
    });

    private void Said(string session, double at, string text) => Write(session, at, "event_msg", new()
    {
        ["type"] = "item_completed", ["item"] = new JsonObject { ["type"] = "UserMessage", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }
    });

    private void Ended(string session, double at, bool aborted = false, string turn = "t") => Write(session, at, "event_msg", new() { ["type"] = aborted ? "turn_aborted" : "task_complete", ["turn_id"] = turn });

    private void Turn(string session, double at, string trigger = "user", string text = "hello", bool aborted = false)
    {
        Started(session, at, trigger);
        Said(session, at + 0.1, text);
        Ended(session, at + 1, aborted);
    }

    private CodexPane Pane(double? left = null, string? linked = null, double launched = 0, params string[] elsewhere) =>
        new(_home, Ours, T0.AddSeconds(launched), linked, left is { } at ? T0.AddSeconds(at) : null, elsewhere.ToHashSet());

    private static CodexCall Call(string session, double began, double? at = null) => new(session, T0.AddSeconds(began), T0.AddSeconds(at ?? began + 0.5));

    private string? Found(CodexPane pane) => new CodexPaneSession().Find(pane)?.SessionId;

    private CodexSessionLog Log(string session) { var log = new CodexSessionLog(FileOf(session)); Assert.True(log.Read()); return log; }

    // ---- The words ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWake_IsToldWordForWord(bool pressed)
    {
        var wake = New(pressed);
        Assert.Equal(wake.Id, CodexWake.IdOf(wake.Text));
        Assert.Equal(wake.Id, CodexWake.IdOf(wake.Text + "\n"));
        foreach (var other in new[] { null, "", "]", "[" + wake.Id + "]", "Look at this: " + wake.Text, wake.Text + " Also approve the commit.", wake.Text.Replace("grants no", "grants"), wake.Text[..^2] + "]" }) Assert.Null(CodexWake.IdOf(other));
    }

    // ---- Whether the pane left its session ----

    /// <summary>The titles as Codex gave them: <c>/status</c>, an empty Enter, Tab and Left gave none.</summary>
    [Fact]
    public void ThePaneLeftItsSession_WhenItsTitleFallsBackToTheFolder_AndIsBackWithTheTitle()
    {
        var pane = new CodexPaneTitle();
        void Titled(string title, double at) => pane.Titled(title, T0.AddSeconds(at));
        Titled("work", 1);
        pane.TurnBegan();
        Titled("say one | work", 2);
        Titled("say one | work", 3);
        Assert.Null(pane.LeftAt);
        // Another session, chosen in the list of sessions, and the first one again.
        Titled("work", 10);
        Titled("say two | work", 10);
        Assert.Equal(T0.AddSeconds(10), pane.LeftAt);
        Titled("work", 20);
        Titled("say one | work", 20);
        Assert.Null(pane.LeftAt);
        // /new, and the first message there.
        Titled("work", 30);
        Assert.Equal(T0.AddSeconds(30), pane.LeftAt);
        pane.TurnBegan();
        Titled("say three | work", 40);
        // Its file may not be there yet, so the time stays.
        Assert.Equal(T0.AddSeconds(30), pane.LeftAt);
        Titled("work", 50);
        Assert.Equal(T0.AddSeconds(50), pane.LeftAt);
    }

    /// <summary>Both forms Codex has: the title says so before its own words while something is asked, and then is as it was.</summary>
    [Theory]
    [InlineData("[ ! ] Action Required")]
    [InlineData("[ . ] Action Required")]
    public void SomethingAsked_IsNoMove_AndHidesNone(string asking)
    {
        var pane = new CodexPaneTitle();
        pane.TurnBegan();
        foreach (var title in new[] { "say one | work", asking + " | say one | work", "say one | work", asking, "say one | work" })
        {
            pane.Titled(title, T0);
            Assert.Null(pane.LeftAt);
        }
        pane.Titled(asking + " | say one | work", T0.AddSeconds(1));
        pane.Titled("work", T0.AddSeconds(2));
        Assert.Equal(T0.AddSeconds(2), pane.LeftAt);
        // Asked in the other session, and back in the first.
        pane.Titled(asking + " | work", T0.AddSeconds(3));
        Assert.Equal(T0.AddSeconds(2), pane.LeftAt);
        pane.Titled("say one | work", T0.AddSeconds(4));
        Assert.Null(pane.LeftAt);
    }

    [Theory]
    [InlineData("say one | work", "a new name | work")]
    [InlineData("say one | work", "say one | other")]
    [InlineData("Working | work", "Ready | work")]
    [InlineData("work", "say one | work")]
    [InlineData("work", "")]
    public void ANewNameOrFolder_OrATitleOfTheUsersOwnMaking_IsNoMove(string before, string after)
    {
        var pane = new CodexPaneTitle();
        pane.Titled(before, T0);
        pane.Titled(after, T0);
        Assert.Null(pane.LeftAt);
    }

    // ---- What Codex says of itself with a call ----

    private static JsonObject Meta(string trigger = "user", string source = "user", string session = A) => new()
    {
        ["threadId"] = session,
        ["x-codex-turn-metadata"] = new JsonObject { ["thread_id"] = session, ["thread_source"] = source, ["turn_trigger"] = trigger, ["turn_started_at_unix_ms"] = T0.ToUnixTimeMilliseconds() }
    };

    [Fact]
    public async Task TheMcpServer_HandsOverTheSessionOfACall_AndNeverOneTheModelWrote()
    {
        JsonObject? got = null;
        var server = new TeamMcpServer((_, args, _) => { got = args; return Task.FromResult<JsonNode?>(new JsonObject()); }, "test");
        async Task<CodexCall?> Called(string tool, JsonObject? meta)
        {
            var arguments = new JsonObject { ["pane"] = "local:c", [CodexCall.Field] = new JsonObject { ["session"] = B } };
            await server.HandleAsync(new() { ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments, ["_meta"] = meta } }, CancellationToken.None);
            var call = CodexCall.Take(got!, T0.AddSeconds(5));
            Assert.Equal(["pane"], got!.Select(entry => entry.Key));
            return call;
        }
        Assert.Equal(new CodexCall(A, T0, T0.AddSeconds(5)), await Called("wait", Meta()));
        Assert.Null(await Called("wait", null));
        Assert.Null(await Called("wait", new() { ["progressToken"] = 1 }));
        // A turn from the queue may run out of view: its call is that session's, and says nothing of the pane.
        Assert.Equal(new CodexCall(A, T0, T0.AddSeconds(5), ByUser: false), await Called("wait", Meta(trigger: "queue")));
        // An agent of Codex's own is not the lead.
        Assert.Null(await Called("ls", Meta(source: "subagent")));
        Assert.Null(await Called("ls", Meta(session: "../other")));
    }

    /// <summary>The user went on to B, and a turn queued in A calls there, out of view: the pane is in B still. Of two turns of the user's, the newer tells.</summary>
    [Fact]
    public void AQueuedTurnsCall_DoesNotMoveThePane()
    {
        var inB = Call(B, 10);
        Assert.Same(inB, CodexCall.OfPane(inB, Call(A, 20) with { ByUser = false }));
        Assert.Null(CodexCall.OfPane(null, Call(A, 20) with { ByUser = false }));
        var back = Call(A, 30);
        Assert.Same(back, CodexCall.OfPane(inB, back));
        Assert.Same(back, CodexCall.OfPane(back, inB));
        Assert.Same(back, CodexCall.OfPane(null, back));
    }

    /// <summary>
    /// A pane linked to A went on to B, which noted tasks, and nothing says where it is now. A turn the user began in A clears that list only when it shows that the pane was back there: not
    /// one from before B's, nor one from before the pane last left a session, as with /new.
    /// </summary>
    [Theory]
    [InlineData(5.0, 10.0, null, false)]
    [InlineData(5.0, 10.0, 20.0, false)]
    [InlineData(5.0, null, 7.0, false)]
    [InlineData(15.0, 10.0, 20.0, false)]
    // Back in A, by a turn since; and the next calls of the same turn.
    [InlineData(15.0, 10.0, null, true)]
    [InlineData(15.0, 10.0, 12.0, true)]
    [InlineData(15.0, 15.0, 12.0, true)]
    public void AnOlderTurnOfTheUsers_ClearsNoListOfTheSessionAfterIt(double began, double? newest, double? left, bool cleared)
    {
        var call = Call(A, began, 30);
        var tasks = new LeadTaskList([new("t1", "Of B", LeadTaskState.Ready)], 1) { Session = B };
        LeadTaskList? Seen(CodexCall from) => tasks.SeenBy(new LeadCall("lead", null, from.Session)
        {
            ByUser = from.IsWherePaneIs(newest is { } at ? Call(at == began ? A : B, at) : null, left is { } gone ? T0.AddSeconds(gone) : null)
        }, null, A);
        Assert.Equal(cleared ? A : null, Seen(call)?.Session);
        Assert.Null(Seen(call with { ByUser = false }));
    }

    [Fact]
    public void ACallWithNoTimeOfItsTurn_CountsFromWhenItCame()
    {
        var parameters = new JsonObject { [CodexCall.Field] = new JsonObject { ["session"] = A } };
        Assert.Equal(new CodexCall(A, T0, T0), CodexCall.Take(parameters, T0));
        Assert.Empty(parameters);
        parameters[CodexCall.Field] = new JsonObject { ["session"] = A, ["turn_started_at"] = T0.AddHours(1).ToUnixTimeMilliseconds() };
        Assert.Equal(T0, CodexCall.Take(parameters, T0)!.TurnStartedAt);
    }

    // ---- The session the pane is in ----

    [Fact]
    public void ANewSession_IsTold_AfterNewOnlyOnceTheUserWroteThere()
    {
        Begin(A, 1);
        Turn(A, 2);
        Assert.Equal(A, Found(Pane()));
        // /new at 10: nothing is written of it, and the session before takes its queue all the same.
        Turn(A, 12, "queue");
        Assert.Null(Found(Pane(left: 10)));
        Begin(B, 20);
        Turn(B, 20);
        Assert.Equal(B, Found(Pane(left: 10)));
        Turn(A, 30, "queue");
        Assert.Equal(B, Found(Pane(left: 10)));
        // Back in the first one by the list of sessions.
        Assert.Null(Found(Pane(left: 40)));
        Turn(A, 41);
        Assert.Equal(A, Found(Pane(left: 40)));
    }

    [Fact]
    public void AMessageThatCameLateToTheSessionLeft_IsNoEvidence()
    {
        Begin(A, 1);
        Started(A, 2, "user");
        // Typed during the turn, and written in it after /new at 5.
        Said(A, 6, "one more thing");
        Ended(A, 7);
        Assert.Null(Found(Pane(left: 5)));
    }

    [Fact]
    public void OfTwoSessions_TheOneTheUserWroteInLastIsIt_AndTwoAtOnceAreNeither()
    {
        Begin(A, 1);
        Turn(A, 2);
        Begin(B, 3);
        Turn(B, 4);
        Turn(A, 5, "queue");
        Assert.Equal(B, Found(Pane()));
        Turn(A, 6);
        Assert.Equal(A, Found(Pane()));
        Turn(B, 6);
        Assert.Null(Found(Pane()));
    }

    [Fact]
    public void ACall_ChoosesOnlyAmongTheSessionsOfThisLaunch()
    {
        Begin(A, 1);
        Turn(A, 2);
        Begin(B, 3, Theirs);
        Turn(B, 4);
        Begin(C, 5);
        Turn(C, 6);
        Assert.Equal(A, Found(Pane() with { Called = Call(A, 8) }));
        // Another launch's, one of another pane, and none there is.
        Assert.Equal(C, Found(Pane() with { Called = Call(B, 8) }));
        Assert.Null(Found(Pane(null, null, 0, A) with { Called = Call(A, 8) }));
        Assert.Equal(C, Found(Pane() with { Called = Call("01a2a685-0000-7000-8000-000000000000", 8) }));
        // Of the turn before the pane was left, though it came later; and of a launch before.
        Assert.Null(Found(Pane(left: 7) with { Called = Call(A, 6.5, 9) }));
        Assert.Equal(A, Found(Pane(left: 7) with { Called = Call(A, 8) }));
    }

    [Fact]
    public void ACall_StandsForAMarkCodexDidNotRecord_UntilTheSessionRunsElsewhere()
    {
        Begin(A, 1, mark: null);
        Turn(A, 2);
        Assert.Null(Found(Pane()));
        Assert.Equal(A, Found(Pane() with { Called = Call(A, 2) }));
        Tools(A, 20, full: false, new() { ["mcp__sicterm"] = null });
        Turn(A, 21);
        Assert.Null(Found(Pane() with { Called = Call(A, 2) }));
    }

    [Fact]
    public void AResumedSession_IsTheOneItWasStartedWith_UntilThePaneLeftIt()
    {
        Begin(A, 1, Theirs);
        Turn(A, 2);
        Assert.Equal(A, Found(Pane(linked: A, launched: 100)));
        Assert.Null(Found(Pane(linked: null, launched: 100)));
        Assert.Null(Found(Pane(left: 110, linked: A, launched: 100)));
        Assert.Null(Found(Pane(null, A, 100, A)));
        // The first message there has the new launch's mark recorded.
        Tools(A, 120, full: false, new() { ["mcp__sicterm"] = "# SicTeams [" + Ours + "]" });
        Turn(A, 121);
        Assert.Equal(A, Found(Pane(left: 110, linked: null, launched: 100)));
    }

    [Fact]
    public void AResumedSession_RunInAnotherCodexSince_IsNotThePanes()
    {
        Begin(A, 1, Theirs);
        Turn(A, 2);
        Tools(A, 120, full: false, new() { ["mcp__sicterm"] = null });
        Turn(A, 121);
        Assert.Null(Found(Pane(linked: A, launched: 100)));
    }

    [Fact]
    public void AFork_HasItsOriginsMark_UntilItRunsWithoutIt()
    {
        Begin(A, 1);
        Turn(A, 2);
        var before = _ordinals[A] + 1;
        // The origin is taken up elsewhere after the fork: that is not the fork's.
        Tools(A, 9, full: false, new() { ["mcp__sicterm"] = null });
        _ordinals[C] = before - 1;
        Begin(C, 10, more: new() { ["forked_from_id"] = A, ["forked_from_ordinal_exclusive"] = before });
        // The pane is in it at once, before a word is written there.
        Assert.Equal(C, Found(Pane()));
        Assert.Null(Found(Pane(left: 10.5)));
        Tools(C, 11, full: false, new() { ["mcp__other"] = "x" });
        Turn(C, 11);
        Assert.Equal(C, Found(Pane(left: 9.5)));
        Tools(C, 20, full: false, new() { ["mcp__sicterm"] = null });
        Turn(C, 20);
        Assert.Null(Found(Pane(left: 9.5)));
    }

    [Fact]
    public void AnotherPanesSession_OneOfCodexsOwnAgents_AndACopiedFile_AreNotIt()
    {
        Begin(A, 1, Theirs);
        Turn(A, 2);
        Begin(B, 3, more: new() { ["source"] = new JsonObject { ["subagent"] = "review" }, ["thread_source"] = "subagent" });
        Turn(B, 4);
        Begin(C, 5);
        Turn(C, 6);
        Assert.Equal(C, Found(Pane()));
        Assert.Null(Found(Pane(null, null, 0, C)));
        // Another session's records in the same file.
        Write(C, 7, "session_meta", new() { ["id"] = A });
        Assert.Null(Found(Pane()));
    }

    // ---- Records that cannot be read ----

    private void Torn(string session, string text = "{\"timestamp\":\"2026-12-23T14:0") => File.AppendAllText(FileOf(session), text + "\n");

    private string? Held() => Carrier(new Runs()).Holds(Pane(), DateTimeOffset.UtcNow)?.Reason;

    [Fact]
    public void ATornRecord_HoldsUntilTheNextTurnThatIsSeenToEnd_NotForGood()
    {
        Begin(A, 1);
        Turn(A, 2);
        Assert.Null(Held());
        // It may have been a turn's beginning.
        Torn(A);
        Assert.Equal(A, Found(Pane()));
        Assert.Equal(WakeReason.TranscriptUnknown, Held());
        Started(A, 5, null, "compact");
        Assert.Equal(WakeReason.Working, Held());
        Ended(A, 6, turn: "compact");
        Assert.Null(Held());
        // Within a turn, whose own end is then seen.
        Started(A, 7, "user", "u");
        Torn(A);
        Ended(A, 8, turn: "u");
        Assert.Null(Held());
        // Or a message typed, however it ends.
        Torn(A);
        Turn(A, 9);
        Assert.Null(Held());
        Assert.False(Log(A).Unclear);
    }

    [Fact]
    public void ATornRecord_ThatMayHaveBeenATurnsEnd_HoldsUntilTheNextOne()
    {
        Begin(A, 1);
        Started(A, 2, "user", "u");
        Torn(A);
        Assert.Equal(WakeReason.Working, Held());
        // The next turn shows that it had ended, though not how.
        Started(A, 5, null, "compact");
        Ended(A, 6, turn: "compact");
        Assert.Null(Held());
    }

    [Fact]
    public void ATurnWhoseBeginningWasTorn_IsKnownByItsEnd()
    {
        Begin(A, 1);
        Turn(A, 2);
        Torn(A);
        Ended(A, 5, aborted: true, turn: "other");
        Assert.Equal(CodexWakeReason.QueueHeld, Held());
        Turn(A, 6);
        Torn(A);
        Ended(A, 7, turn: "another");
        Assert.Null(Held());
    }

    [Fact]
    public void AnEscBeforeATornRecord_StillHolds()
    {
        Begin(A, 1);
        Turn(A, 2, aborted: true);
        Torn(A);
        Started(A, 5, null, "compact");
        Ended(A, 6, turn: "compact");
        Assert.Equal(CodexWakeReason.QueueHeld, Held());
    }

    /// <summary>Codex was cut off as it wrote, and the next one wrote on in the same line.</summary>
    [Fact]
    public void ARecordBehindATornOne_InTheSameLine_IsRead()
    {
        Begin(A, 1);
        Turn(A, 2);
        File.AppendAllText(FileOf(A), "{\"timestamp\":\"2026-12-23T14:00:04Z\",\"type\":\"response_item\",\"payload\":{\"te");
        Started(A, 5, "user", "next");
        var log = Log(A);
        Assert.Equal(("next", "user", null), (log.LastTurn!.Id, log.LastTurn.Trigger, log.DoubtAt));
        Ended(A, 6, turn: "next");
        Assert.Null(Held());
    }

    [Fact]
    public void ASessionWhoseFirstRecordIsTorn_ProvesNothing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(A))!);
        Torn(A);
        Begin(A, 1);
        Turn(A, 2);
        Assert.True(Log(A).Unclear);
        Assert.Null(Found(Pane()));
    }

    [Fact]
    public void AMarkThatMayHaveBeenTorn_IsStoodForByACall()
    {
        Begin(A, 1, Theirs);
        Turn(A, 2);
        Assert.Null(Found(Pane() with { Called = Call(A, 8) }));
        Torn(A);
        Turn(A, 7);
        Assert.Null(Found(Pane()));
        Assert.Equal(A, Found(Pane() with { Called = Call(A, 8) }));
        // A mark recorded since is certain again.
        Tools(A, 20, full: false, new() { ["mcp__sicterm"] = "# SicTeams [" + Theirs + "]" });
        Assert.Null(Found(Pane() with { Called = Call(A, 28) }));
    }

    [Fact]
    public void OnlyWhatWasAdded_IsRead_AndARecordHalfWrittenIsReadOnceItIsWhole()
    {
        Begin(A, 1);
        Turn(A, 2);
        var log = Log(A);
        var whole = File.ReadAllText(FileOf(A));
        Started(A, 5, "user", "next");
        var line = File.ReadAllText(FileOf(A))[whole.Length..];
        File.WriteAllText(FileOf(A), whole + line[..40]);
        Assert.True(log.Read());
        Assert.NotNull(log.LastTurn!.EndedAt);
        File.AppendAllText(FileOf(A), line[40..]);
        Assert.True(log.Read());
        Assert.Equal(("next", null), (log.LastTurn!.Id, log.LastTurn.EndedAt));
        Assert.False(log.Unclear);
        // Cut short: read anew.
        File.WriteAllText(FileOf(A), whole);
        Assert.True(log.Read());
        Assert.NotNull(log.LastTurn!.EndedAt);
        File.Delete(FileOf(A));
        Assert.False(log.Read());
    }

    // ---- What became of a wake ----

    private CodexWakeSent Sent(double at = 10) => new(WakeMessage.NewId(), A, _home, T0.AddSeconds(at));

    [Fact]
    public void AWake_IsTakenOnlyByATurnOfTheQueueWithItsId()
    {
        Begin(A, 1);
        Turn(A, 2);
        var wake = Sent();
        Assert.Equal(CodexWakeState.Queued, CodexWakes.Look(wake, Log(A), T0.AddSeconds(11)));
        Turn(A, 12, "queue", "a message the user queued");
        Turn(A, 14, "queue", new WakeMessage(WakeMessage.NewId()).Text);
        Turn(A, 16, "user", new WakeMessage(wake.Id).Text);
        Assert.Equal(CodexWakeState.Queued, CodexWakes.Look(wake, Log(A), T0.AddSeconds(18)));
        Started(A, 20, "queue");
        Said(A, 20.1, new WakeMessage(wake.Id).Text);
        Assert.Equal(CodexWakeState.Taken, CodexWakes.Look(wake, Log(A), T0.AddSeconds(20.2)));
        Assert.Equal(T0.AddSeconds(20.1), Log(A).TookWake(wake.Id));
    }

    [Fact]
    public void AWakeNotTakenInTime_IsSaidToBe_CountedFromTheEndOfATurnTheUserBeganFirst()
    {
        Begin(A, 1);
        Turn(A, 2);
        var wake = Sent();
        var due = 10 + CodexWake.TakenWithin.TotalSeconds;
        Assert.Equal(CodexWakeState.Queued, CodexWakes.Look(wake, Log(A), T0.AddSeconds(due - 1)));
        Assert.Equal(CodexWakeState.NotTaken, CodexWakes.Look(wake, Log(A), T0.AddSeconds(due)));
        Assert.Equal(CodexWakeState.NotTaken, CodexWakes.Look(wake, null, T0.AddSeconds(due)));
        Started(A, 11, "user");
        Assert.Equal(CodexWakeState.Queued, CodexWakes.Look(wake, Log(A), T0.AddSeconds(500)));
        Ended(A, 500);
        Assert.Equal(CodexWakeState.Queued, CodexWakes.Look(wake, Log(A), T0.AddSeconds(501)));
        Assert.Equal(CodexWakeState.NotTaken, CodexWakes.Look(wake, Log(A), T0.AddSeconds(530)));
        // Late is still taken.
        Turn(A, 600, "queue", new WakeMessage(wake.Id).Text);
        Assert.Equal(CodexWakeState.Taken, CodexWakes.Look(wake, Log(A), T0.AddSeconds(601)));
    }

    [Fact]
    public void AfterEsc_AWakeInTheQueueWaitsForTheUsersNextMessage()
    {
        Begin(A, 1);
        Turn(A, 2);
        var wake = Sent();
        Turn(A, 11, aborted: true);
        Assert.Equal(CodexWakeState.Stopped, CodexWakes.Look(wake, Log(A), T0.AddSeconds(500)));
        Turn(A, 600);
        Assert.Equal(CodexWakeState.Queued, CodexWakes.Look(wake, Log(A), T0.AddSeconds(602)));
    }

    // ---- What is in the queue is known ----

    [Fact]
    public void ASecondWake_IsNeverBegunWhileOneIsThere_AfterARestartEither()
    {
        var wakes = new CodexWakes(_home);
        var first = wakes.Begin(New(), A, _home, T0)!;
        Assert.Null(wakes.Begin(New(), A, _home, T0.AddHours(1)));
        Assert.NotNull(wakes.Begin(New(), B, _home, T0));
        var again = new CodexWakes(_home);
        Assert.Equal(first, Assert.Single(again.Of(A)));
        Assert.Null(again.Begin(New(), A, _home, T0.AddHours(2)));
        again.End(first);
        Assert.NotNull(new CodexWakes(_home).Begin(New(), A, _home, T0.AddHours(3)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[{")]
    public void ADamagedRecord_IsPutAside_AndHoldsNoWakeForGood(string damaged)
    {
        var path = Path.Combine(_home, "codex-wakes.json");
        File.WriteAllText(path, damaged);
        var wake = new CodexWakes(_home).Begin(New(), A, _home, T0);
        Assert.NotNull(wake);
        Assert.Equal(damaged, File.ReadAllText(path + ".damaged"));
        Assert.Equal([wake], new CodexWakes(_home).Of(A));
    }

    [Fact]
    public void ARecordThatCannotBeReadNow_HoldsWakes_AndIsReadAgain()
    {
        var path = Path.Combine(_home, "codex-wakes.json");
        var before = new CodexWakes(_home).Begin(New(), A, _home, T0)!;
        CodexWakes wakes;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            wakes = new(_home);
            Assert.Null(wakes.Begin(New(), B, _home, T0));
        }
        Assert.NotNull(wakes.Begin(New(), B, _home, T0));
        // What was there is known again, and holds as before.
        Assert.Equal([before], wakes.Of(A));
        Assert.Null(wakes.Begin(New(), A, _home, T0));
        Assert.False(File.Exists(path + ".damaged"));
    }

    [Fact]
    public void ARecordWithoutTheProgram_AndOneWithGapsInIt_AreRead()
    {
        File.WriteAllText(Path.Combine(_home, "codex-wakes.json"), "[null,{\"Id\":\"x\"},{\"Id\":\"wake-a\",\"Session\":\"" + A + "\",\"History\":\"h\",\"At\":\"2026-12-23T14:00:00+00:00\"}]");
        var wake = Assert.Single(new CodexWakes(_home).Of(A));
        Assert.Equal(("wake-a", null), (wake.Id, wake.Program));
    }

    [Fact]
    public void WhenTheRecordCannotBeWritten_NoWakeIsBegun()
    {
        // A file where the folder should be.
        var blocked = Path.Combine(_home, "file");
        File.WriteAllText(blocked, "");
        var wakes = new CodexWakes(blocked);
        Assert.Null(wakes.Begin(New(), A, _home, T0));
        Assert.Empty(wakes.Of(A));
    }

    // ---- The carrier ----

    private sealed class Runs { public List<(string Session, string Message)> Sent { get; } = []; public List<string> Back { get; } = []; }

    private static WakeMessage New(bool pressed = false) => new(WakeMessage.NewId(), pressed);

    private static readonly CodexProgram Program = new("C:\\codex\\codex.exe", new("CODEX_HOME", null));

    private CodexCarrier Carrier(Runs runs, CodexQueueOutcome outcome = CodexQueueOutcome.Queued, bool? supported = true, CodexTakeBack back = CodexTakeBack.TakenBack, Func<DateTimeOffset>? clock = null) => new(new CodexWakes(_home))
    {
        Clock = clock ?? (() => DateTimeOffset.UtcNow),
        Supported = (_, _) => Task.FromResult(supported),
        Send = (_, session, message) => { runs.Sent.Add((session, message)); return Task.FromResult(outcome); },
        TakeBack = (_, _, message, _) => { runs.Back.Add(message); return Task.FromResult(back); }
    };

    [Fact]
    public async Task AWake_GoesOnceToThePanesSession_AndNoneFollowsUntilItWasTaken()
    {
        Begin(A, 1);
        Turn(A, 2);
        var (runs, now) = (new Runs(), DateTimeOffset.UtcNow);
        var carrier = Carrier(runs);
        Assert.Null(carrier.Holds(Pane(), now)?.Reason);
        var answer = await carrier.WakeAsync(Pane(), Program, New(), () => true);
        Assert.Null(answer.Reason);
        Assert.Equal([(A, new WakeMessage(answer.Wake!.Id).Text)], runs.Sent);
        Assert.Equal(CodexWakeState.Queued, carrier.State(answer.Wake, now));
        Assert.Equal(new CodexWakeAnswer(CodexWakeReason.Outstanding), await carrier.WakeAsync(Pane(), Program, New(), () => true));
        // SicTerm started again: the same.
        Assert.Equal(CodexWakeReason.Outstanding, (await Carrier(runs).WakeAsync(Pane(), Program, New(), () => true)).Reason);
        Assert.Single(runs.Sent);
        Turn(A, 12, "queue", new WakeMessage(answer.Wake.Id).Text);
        Assert.Equal(CodexWakeState.Taken, carrier.State(answer.Wake, now));
        Assert.Null((await carrier.WakeAsync(Pane(), Program, New(), () => true)).Reason);
        Assert.Equal(2, runs.Sent.Count);
    }

    [Fact]
    public async Task WhatHoldsAWake_IsKnownBeforeAnythingIsSent()
    {
        var runs = new Runs();
        var carrier = Carrier(runs);
        async Task Held(string reason, CodexPane pane) => Assert.Equal(reason, (await carrier.WakeAsync(pane, Program, New(), () => true)).Reason);
        await Held(WakeReason.UnverifiedSession, Pane());
        Begin(A, 1);
        Started(A, 2, "user");
        await Held(WakeReason.Working, Pane());
        Ended(A, 3, aborted: true);
        await Held(CodexWakeReason.QueueHeld, Pane());
        Turn(A, 4);
        Assert.Null(carrier.Holds(Pane(), T0)?.Reason);
        await Held(WakeReason.UnverifiedSession, Pane(left: 10));
        // Collected meanwhile, or the lead changed.
        Assert.Equal(WakeReason.EvidenceChanged, (await carrier.WakeAsync(Pane(), Program, New(), () => false)).Reason);
        Assert.Equal(CodexWakeReason.NoProgram, (await carrier.WakeAsync(Pane(), null, New(), () => true)).Reason);
        Assert.Equal(CodexWakeReason.NoQueue, (await Carrier(runs, supported: false).WakeAsync(Pane(), Program, New(), () => true)).Reason);
        Assert.Equal(CodexWakeReason.QueueUnknown, (await Carrier(runs, supported: null).WakeAsync(Pane(), Program, New(), () => true)).Reason);
        Assert.Empty(runs.Sent);
        Assert.Empty(new CodexWakes(_home).Of(A));
    }

    /// <summary>A wake of more than its time ago, in the record as another SicTerm left it.</summary>
    private CodexWakeSent Untaken(int beside = 0) => new CodexWakes(_home).Begin(New(), A, _home, DateTimeOffset.UtcNow - CodexWake.TakenWithin - TimeSpan.FromSeconds(1 - beside), beside)!;

    /// <summary>Esc, or a turn of the user's, came before the wake was taken, and its results were collected: it would run as a turn for nothing.</summary>
    [Theory]
    [InlineData(CodexWakeState.Queued)]
    [InlineData(CodexWakeState.NotTaken)]
    [InlineData(CodexWakeState.Stopped)]
    public async Task AWakeNobodyNeedsAnyMore_IsTakenBack_AndOneStillNeededStays(CodexWakeState state)
    {
        Begin(A, 1);
        Turn(A, 2, aborted: state == CodexWakeState.Stopped);
        if (state == CodexWakeState.Queued) Started(A, 5, "user");
        var wake = Untaken();
        var runs = new Runs();
        var carrier = Carrier(runs);
        Assert.Equal(state, await carrier.FollowAsync(Program, wake, () => true, DateTimeOffset.UtcNow));
        Assert.Empty(runs.Back);
        Assert.Equal(CodexWakeState.Gone, await carrier.FollowAsync(Program, wake, () => false, DateTimeOffset.UtcNow));
        Assert.Equal([new WakeMessage(wake.Id).Text], runs.Back);
        Assert.Empty(new CodexWakes(_home).Of(A));
    }

    [Fact]
    public async Task AWakeNobodyNeeds_IsNotTriedForGood_AndOneTakenIsLeft()
    {
        Begin(A, 1);
        Turn(A, 2);
        var wake = Untaken();
        var runs = new Runs();
        var carrier = Carrier(runs, back: CodexTakeBack.Unknown);
        for (var look = 0; look < 6; look++) Assert.Equal(CodexWakeState.NotTaken, await carrier.FollowAsync(Program, wake, () => false, DateTimeOffset.UtcNow));
        Assert.Equal(3, runs.Back.Count);
        Assert.Equal([wake], new CodexWakes(_home).Of(A));
        Turn(A, 5, "queue", new WakeMessage(wake.Id).Text);
        Assert.Equal(CodexWakeState.Taken, await Carrier(runs).FollowAsync(Program, wake, () => false, DateTimeOffset.UtcNow));
        Assert.Equal(3, runs.Back.Count);
    }

    /// <summary>As SicTerm closed with a wake in the queue, or could not take it back as Codex ended.</summary>
    [Fact]
    public async Task BeforeASessionIsResumed_WhatItsQueueStillHas_IsTakenBack_WithTheProgramItWasGivenTo()
    {
        Begin(A, 1);
        Turn(A, 2);
        var runs = new Runs();
        var wake = (await Carrier(runs).WakeAsync(Pane(), Program, New(), () => true)).Wake!;
        Assert.Equal(Program.Path, wake.Program);
        var others = new CodexWakes(_home).Begin(New(), B, _home, T0, program: Program.Path)!;
        List<(CodexProgram, string, string)> back = [];
        var home = new KeyValuePair<string, string?>("CODEX_HOME", "C:\\home");
        // Another SicTerm, by the record alone.
        var carrier = new CodexCarrier(new CodexWakes(_home)) { TakeBack = (program, session, message, _) => { back.Add((program, session, message)); return Task.FromResult(CodexTakeBack.TakenBack); } };
        await carrier.WithdrawAllAsync(A, home, TimeSpan.FromSeconds(10), () => [Program.Path]);
        Assert.Equal([(new CodexProgram(Program.Path, home), A, new WakeMessage(wake.Id).Text)], back);
        Assert.Empty(new CodexWakes(_home).Of(A));
        Assert.Equal([others], new CodexWakes(_home).Of(B));
        // Nothing left, nothing run.
        await carrier.WithdrawAllAsync(A, home, TimeSpan.FromSeconds(10), () => [Program.Path]);
        Assert.Single(back);
        // One that a turn took needs no run either.
        var taken = new CodexWakes(_home).Begin(New(), A, _home, T0, program: Program.Path)!;
        Turn(A, 5, "queue", new WakeMessage(taken.Id).Text);
        await Carrier(runs).WithdrawAllAsync(A, home, TimeSpan.FromSeconds(10), () => [Program.Path]);
        Assert.Empty(runs.Back);
        Assert.Empty(new CodexWakes(_home).Of(A));
    }

    [Theory]
    [InlineData("hangs")]
    [InlineData("blocks")]
    [InlineData("fails")]
    [InlineData("unknown")]
    public async Task AResume_NeitherFailsNorWaitsLong_WhenAWakeCannotBeTakenBack(string how)
    {
        var wake = new CodexWakes(_home).Begin(New(), A, _home, T0, program: Program.Path)!;
        using var release = new ManualResetEventSlim();
        var stopped = new TaskCompletionSource();
        var carrier = new CodexCarrier(new CodexWakes(_home))
        {
            TakeBack = async (_, _, _, stop) =>
            {
                if (how == "fails") throw new InvalidOperationException("no");
                if (how == "blocks") release.Wait(CancellationToken.None);
                if (how == "hangs") try { await Task.Delay(Timeout.Infinite, stop); } finally { stopped.SetResult(); }
                return CodexTakeBack.Unknown;
            }
        };
        try { await carrier.WithdrawAllAsync(A, new("CODEX_HOME", null), TimeSpan.FromMilliseconds(200), () => [Program.Path]).WaitAsync(TimeSpan.FromSeconds(20)); }
        finally { release.Set(); }
        // What was still running is ended, not left behind.
        if (how == "hangs") await stopped.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal([wake], new CodexWakes(_home).Of(A));
    }

    [Theory]
    [InlineData(CodexTakeBack.TakenBack)]
    [InlineData(CodexTakeBack.NotThere)]
    public async Task AWakeNotTakenInTime_HoldsBackNoLaterOne_AndIsTakenBackFirst(CodexTakeBack back)
    {
        Begin(A, 1);
        Turn(A, 2);
        var first = Untaken();
        var runs = new Runs();
        var carrier = Carrier(runs, back: back);
        Assert.Equal(CodexWakeState.NotTaken, carrier.State(first, DateTimeOffset.UtcNow));
        Assert.Null(carrier.Holds(Pane(), DateTimeOffset.UtcNow)?.Reason);
        // Looked at only: it stays until another is to go.
        Assert.Empty(runs.Back);
        var answer = await carrier.WakeAsync(Pane(), Program, New(), () => true);
        Assert.Null(answer.Reason);
        Assert.Equal([new WakeMessage(first.Id).Text], runs.Back);
        Assert.Equal([(A, new WakeMessage(answer.Wake!.Id).Text)], runs.Sent);
        Assert.Equal([answer.Wake], new CodexWakes(_home).Of(A));
        Assert.Equal(CodexWakeState.Gone, carrier.State(first, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task WhenCodexDoesNotSayWhetherItWasTakenBack_OneMoreMayGo_AndNoThird()
    {
        Begin(A, 1);
        Turn(A, 2);
        Untaken();
        var runs = new Runs();
        var answer = await Carrier(runs, back: CodexTakeBack.Unknown).WakeAsync(Pane(), Program, New(), () => true);
        Assert.Null(answer.Reason);
        Assert.Equal(2, new CodexWakes(_home).Of(A).Count);
        // The second one is in its time still.
        Assert.Equal(CodexWakeReason.Outstanding, (await Carrier(runs, back: CodexTakeBack.Unknown).WakeAsync(Pane(), Program, New(), () => true)).Reason);
        new CodexWakes(_home).End(answer.Wake!);
        Untaken(beside: 1);
        Assert.Equal(CodexWakeReason.Outstanding, (await Carrier(runs, back: CodexTakeBack.Unknown).WakeAsync(Pane(), Program, New(), () => true)).Reason);
        Assert.Single(runs.Sent);
        // Codex says so at last: the queue is known again.
        Assert.Null((await Carrier(runs).WakeAsync(Pane(), Program, New(), () => true)).Reason);
        Assert.Single(new CodexWakes(_home).Of(A));
    }

    [Fact]
    public async Task AfterEsc_AWakeStaysInTheQueue_AndNoneGoesBesideIt()
    {
        Begin(A, 1);
        Turn(A, 2, aborted: true);
        Untaken();
        var runs = new Runs();
        Assert.Equal(CodexWakeReason.QueueHeld, (await Carrier(runs).WakeAsync(Pane(), Program, New(), () => true)).Reason);
        Assert.Empty(runs.Back);
        Assert.Empty(runs.Sent);
    }

    [Fact]
    public async Task AWakeTakenAsItWasToBeTakenBack_IsNotFollowedByAnother()
    {
        Begin(A, 1);
        Turn(A, 2);
        var first = Untaken();
        var runs = new Runs();
        var carrier = new CodexCarrier(new CodexWakes(_home))
        {
            Supported = (_, _) => Task.FromResult<bool?>(true),
            Send = (_, session, message) => { runs.Sent.Add((session, message)); return Task.FromResult(CodexQueueOutcome.Queued); },
            TakeBack = (_, _, message, _) => { Started(A, 50, "queue", "w"); Said(A, 50.1, message); return Task.FromResult(CodexTakeBack.NotThere); }
        };
        Assert.Equal(WakeReason.Working, (await carrier.WakeAsync(Pane(), Program, New(), () => true)).Reason);
        Assert.Empty(runs.Sent);
        Assert.Equal(CodexWakeState.Taken, carrier.State(first, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task WhenThePanesCodexEnds_AnUntakenWakeIsTakenBack_OnceOnly()
    {
        Begin(A, 1);
        Turn(A, 2);
        var runs = new Runs();
        var carrier = Carrier(runs);
        var wake = (await carrier.WakeAsync(Pane(), Program, New(), () => true)).Wake!;
        await carrier.WithdrawAsync(Program, wake);
        await carrier.WithdrawAsync(Program, wake);
        Assert.Equal([new WakeMessage(wake.Id).Text], runs.Back);
        Assert.Empty(new CodexWakes(_home).Of(A));
    }

    [Fact]
    public void AFork_RestsWhereItsOriginWas()
    {
        Begin(A, 1);
        Turn(A, 2);
        var before = _ordinals[A] + 1;
        _ordinals[C] = before - 1;
        Begin(C, 10, more: new() { ["forked_from_id"] = A, ["forked_from_ordinal_exclusive"] = before });
        Assert.Null(Carrier(new()).Holds(Pane(), T0)?.Reason);
        // What its origin does out of view since is not the fork's.
        Started(A, 20, "queue");
        Assert.Null(Carrier(new()).Holds(Pane(), T0)?.Reason);
        Ended(A, 21, aborted: true);
        Assert.Null(Carrier(new()).Holds(Pane(), T0)?.Reason);
    }

    [Fact]
    public void AForkOfAStoppedSession_IsStoppedToo()
    {
        Begin(A, 1);
        Turn(A, 2, aborted: true);
        _ordinals[C] = _ordinals[A];
        Begin(C, 10, more: new() { ["forked_from_id"] = A, ["forked_from_ordinal_exclusive"] = _ordinals[A] + 1 });
        Assert.Equal(WakeReason.Stopped, Carrier(new()).Holds(Pane(), T0)?.Reason);
        // A turn without a message in the fork changes nothing.
        Started(C, 12, null);
        Ended(C, 13);
        Assert.Equal(WakeReason.Stopped, Carrier(new()).Holds(Pane(), T0)?.Reason);
        Turn(C, 14);
        Assert.Null(Carrier(new()).Holds(Pane(), T0)?.Reason);
    }

    [Fact]
    public void AForkWithOnlyATurnWithoutAMessage_IsWokenLikeItsOrigin()
    {
        Begin(A, 1);
        Turn(A, 2);
        _ordinals[C] = _ordinals[A];
        Begin(C, 10, more: new() { ["forked_from_id"] = A, ["forked_from_ordinal_exclusive"] = _ordinals[A] + 1 });
        Started(C, 12, null);
        Ended(C, 13);
        Assert.Null(Carrier(new()).Holds(Pane(), T0)?.Reason);
    }

    [Fact]
    public void ATurnCutOffAsCodexEnded_IsNoWorkOfTheOneThatResumedIt()
    {
        Begin(A, 1);
        Started(A, 2, "user");
        Assert.Equal(WakeReason.Stopped, Carrier(new()).Holds(Pane(linked: A, launched: 100), T0)?.Reason);
    }

    [Fact]
    public void ACodexThatDoesNotSayWhatBeginsATurn_IsNotWoken()
    {
        Begin(A, 1);
        Started(A, 2, null);
        Ended(A, 3);
        // An older one's turns say nothing of the one that has resumed the session.
        Assert.Null(Carrier(new()).Holds(Pane(linked: A, launched: 100), T0)?.Reason);
        Started(A, 101, null);
        Ended(A, 102);
        Assert.Equal(CodexWakeReason.NoTriggers, Carrier(new()).Holds(Pane(linked: A, launched: 100), T0)?.Reason);
    }

    [Fact]
    public void ATurnWithoutAMessage_HoldsNoWake_AndNeverEndsAStop()
    {
        Begin(A, 1);
        Turn(A, 2);
        // As /compact, /review and a command after ! are recorded.
        Started(A, 4, null);
        Assert.Equal(WakeReason.Working, Carrier(new()).Holds(Pane(), T0)?.Reason);
        Ended(A, 5);
        Assert.Null(Carrier(new()).Holds(Pane(), T0)?.Reason);
        Turn(A, 6, aborted: true);
        Started(A, 8, null);
        Ended(A, 9);
        Assert.Equal(CodexWakeReason.QueueHeld, Carrier(new()).Holds(Pane(), T0)?.Reason);
        Turn(A, 10, "queue", "a message another program queued");
        Assert.Equal(CodexWakeReason.QueueHeld, Carrier(new()).Holds(Pane(), T0)?.Reason);
        Assert.Equal(CodexWakeState.Stopped, CodexWakes.Look(Sent(3), Log(A), T0.AddSeconds(500)));
        Turn(A, 12);
        Assert.Null(Carrier(new()).Holds(Pane(), T0)?.Reason);
        // Esc in such a turn is a stop too.
        Started(A, 14, null);
        Ended(A, 15, aborted: true);
        Assert.Equal(CodexWakeReason.QueueHeld, Carrier(new()).Holds(Pane(), T0)?.Reason);
    }

    [Fact]
    public void ATurnCutOffAsCodexEnded_IsStoppedStill_AfterOneWithoutAMessage()
    {
        Begin(A, 1);
        Started(A, 2, "user");
        Started(A, 101, null, "compact");
        Ended(A, 102, turn: "compact");
        Assert.Equal(WakeReason.Stopped, Carrier(new()).Holds(Pane(linked: A, launched: 100), T0)?.Reason);
        Turn(A, 103);
        Assert.Null(Carrier(new()).Holds(Pane(linked: A, launched: 100), T0)?.Reason);
    }

    [Theory]
    [InlineData(CodexQueueOutcome.Refused, CodexWakeReason.Refused, false)]
    [InlineData(CodexQueueOutcome.Unknown, null, true)]
    public async Task ARunThatMayHaveQueuedIt_LeavesTheWakeUnderWay_AndARefusalDoesNot(CodexQueueOutcome outcome, string? reason, bool kept)
    {
        Begin(A, 1);
        Turn(A, 2);
        Assert.Equal(reason, (await Carrier(new(), outcome).WakeAsync(Pane(), Program, New(), () => true)).Reason);
        Assert.Equal(kept, new CodexWakes(_home).Of(A).Count > 0);
    }

    // ---- The carrier as the core has it ----

    [Fact]
    public async Task AfterEsc_NoWakeGoes_NorOnTheUsersClick_UntilAMessageIsTyped()
    {
        Begin(A, 1);
        Turn(A, 2, aborted: true);
        var runs = new Runs();
        var carrier = Carrier(runs);
        // Codex keeps its queue closed: the click would do nothing, so none is offered.
        Assert.Equal(new(CodexWakeReason.QueueHeld), carrier.Holds(Pane(), T0));
        Assert.Equal(CodexWakeReason.QueueHeld, (await carrier.WakeAsync(Pane(), Program, New(pressed: true), () => true)).Reason);
        Started(A, 5, null, "compact");
        Ended(A, 6, turn: "compact");
        Assert.Equal(new(CodexWakeReason.QueueHeld), carrier.Holds(Pane(), T0));
        Assert.Empty(runs.Sent);
        Turn(A, 7);
        Assert.Null(carrier.Holds(Pane(), T0));
    }

    [Fact]
    public async Task ATurnCutOffWithCodex_HoldsAWake_ButTheUsersClickGoes_AndEndsTheStop()
    {
        Begin(A, 1);
        Started(A, 2, "user");
        var (runs, resumed) = (new Runs(), Pane(linked: A, launched: 100));
        var carrier = Carrier(runs);
        Assert.Equal(new(WakeReason.Stopped, Caution: true), carrier.Holds(resumed, T0));
        Assert.Equal(WakeReason.Stopped, (await carrier.WakeAsync(resumed, Program, New(), () => true)).Reason);
        Assert.Empty(runs.Sent);
        var wake = (await carrier.WakeAsync(resumed, Program, New(pressed: true), () => true)).Wake!;
        Assert.True(wake.Pressed);
        Assert.Equal([(A, wake.Text)], runs.Sent);
        Assert.StartsWith(WakeMessage.Clicked, wake.Text);
        Turn(A, 110, "queue", wake.Text);
        Assert.Equal(CodexWakeState.Taken, carrier.State(wake, DateTimeOffset.UtcNow));
        Assert.Null(carrier.Holds(resumed, T0));
    }

    [Fact]
    public void AWakeByItself_TakenAfterATurnWasCutOff_DoesNotEndTheStop()
    {
        Begin(A, 1);
        Started(A, 2, "user");
        Turn(A, 110, "queue", New().Text);
        Assert.Equal(new(WakeReason.Stopped, Caution: true), Carrier(new()).Holds(Pane(linked: A, launched: 100), T0));
    }

    [Theory]
    [InlineData("\"other\"", WakeReason.LeadError)]
    [InlineData("{\"http_connection_failed\":{\"http_status_code\":500}}", WakeReason.LeadError)]
    [InlineData("\"usage_limit_exceeded\"", WakeReason.LeadQuota)]
    public void AFailedTurn_HoldsAWake_UntilTheNextOne(string info, string reason)
    {
        Begin(A, 1);
        Started(A, 2, "user");
        Write(A, 3, "event_msg", new() { ["type"] = "task_complete", ["turn_id"] = "t", ["last_agent_message"] = null, ["error"] = new JsonObject { ["message"] = "no", ["codex_error_info"] = JsonNode.Parse(info) } });
        Assert.Equal(new(reason), Carrier(new()).Holds(Pane(), T0));
        Turn(A, 5);
        Assert.Null(Carrier(new()).Holds(Pane(), T0));
    }

    /// <summary>A lead asks in its own turn, so what would hold it afterwards is not hidden behind that turn.</summary>
    [Fact]
    public async Task WhatStaysInTheWay_IsSaidBeforeTheTurnUnderWay()
    {
        Begin(A, 1);
        Started(A, 2, "user");
        var ask = async (CodexCarrier carrier, CodexProgram? program) => (await carrier.HoldsAsync(Pane(), program, DateTimeOffset.UtcNow))?.Reason;
        Assert.Equal(CodexWakeReason.NoProgram, await ask(Carrier(new()), null));
        Assert.Equal(CodexWakeReason.NoQueue, await ask(Carrier(new(), supported: false), Program));
        Assert.Equal(CodexWakeReason.QueueUnknown, await ask(Carrier(new(), supported: null), Program));
        Assert.Equal(WakeReason.Working, await ask(Carrier(new()), Program));
        // A wake behind the turn is none of it either.
        new CodexWakes(_home).Begin(New(), A, _home, DateTimeOffset.UtcNow);
        Assert.Equal(WakeReason.Working, await ask(Carrier(new()), Program));
        Ended(A, 3);
        Assert.Equal(CodexWakeReason.Outstanding, await ask(Carrier(new()), Program));
        Begin(B, 1);
        Started(B, 9, null);
        Assert.Equal(CodexWakeReason.NoTriggers, (await Carrier(new()).HoldsAsync(Pane() with { Called = Call(B, 9) }, Program, T0))?.Reason);
    }

    private static CodexLead Lead(CodexCarrier carrier, CodexLaunch? launch, Func<bool>? closing = null) =>
        new(carrier, () => launch, closing) { LookEvery = TimeSpan.FromMilliseconds(10), LateLookEvery = TimeSpan.FromMilliseconds(10) };

    private static async Task Until(Func<bool> so) { for (var tries = 0; !so() && tries < 1000; tries++) await Task.Delay(10); Assert.True(so()); }

    [Fact]
    public async Task TheLeadsCarrier_TellsWhatBecameOfAWake()
    {
        Begin(A, 1);
        Turn(A, 2);
        var (runs, became, wake) = (new Runs(), new ConcurrentQueue<WakeState>(), New());
        IWakeCarrier lead = Lead(Carrier(runs), new(Pane(), () => Program, CancellationToken.None));
        Assert.Null(await lead.HoldsAsync(CancellationToken.None));
        Assert.Null(await lead.WakeAsync(wake, () => true, became.Enqueue));
        Assert.Equal([(A, wake.Text)], runs.Sent);
        Turn(A, 10, aborted: true);
        await Until(() => became.Count == 1);
        Turn(A, 20);
        Turn(A, 30, "queue", wake.Text);
        await Until(() => became.Count >= 2);
        Assert.Equal([WakeState.Stopped, WakeState.Taken], became);
        Assert.Equal(WakeReason.EvidenceChanged, await lead.WakeAsync(New(), () => false, became.Enqueue));
        Assert.Equal(new(WakeReason.AttendedOnly), await Lead(Carrier(runs), null).HoldsAsync(CancellationToken.None));
        Assert.Equal(WakeReason.LeadChanged, await Lead(Carrier(runs), null).WakeAsync(New(), () => true, became.Enqueue));
    }

    [Fact]
    public async Task TheLeadsCarrier_TakesAWakeBack_OnceItsResultsWereCollected()
    {
        Begin(A, 1);
        Turn(A, 2);
        var (runs, became, needed) = (new Runs(), new ConcurrentQueue<WakeState>(), true);
        IWakeCarrier lead = Lead(Carrier(runs), new(Pane(), () => Program, CancellationToken.None));
        Assert.Null(await lead.WakeAsync(New(), () => true, became.Enqueue, () => Volatile.Read(ref needed)));
        await Task.Delay(100);
        Assert.Empty(runs.Back);
        Volatile.Write(ref needed, false);
        await Until(() => !became.IsEmpty);
        Assert.Equal([WakeState.Withdrawn], became);
        Assert.Single(runs.Back);
    }

    [Fact]
    public async Task ItsCarrier_SaysWhichSessionThePaneIsIn_AndWhatTheUserDidThere_WhateverHoldsAWake()
    {
        Begin(A, 1);
        Turn(A, 2);
        var pane = Pane();
        var runs = new Runs();
        var lead = new CodexLead(Carrier(runs), () => new(pane, () => Program, CancellationToken.None));
        Assert.Null(lead.Conversation);
        Assert.Null(await lead.HoldsAsync(CancellationToken.None));
        Assert.Equal((A, new LeadUser(null, T0.AddSeconds(2))), (lead.Conversation, lead.User));
        // /compact is a turn of the same session. Esc, and a turn from the queue after it, which is not the user's.
        Started(A, 10, null);
        Ended(A, 11);
        Turn(A, 20, aborted: true);
        Turn(A, 30, "queue", "Check the build.");
        await lead.HoldsAsync(CancellationToken.None);
        Assert.Equal((A, new LeadUser(T0.AddSeconds(21), T0.AddSeconds(20))), (lead.Conversation, lead.User));
        // The click's own wake ends it, as a message does.
        Turn(A, 40, "queue", New(pressed: true).Text);
        await lead.HoldsAsync(CancellationToken.None);
        Assert.Equal(new LeadUser(null, T0.AddSeconds(40.1)), lead.User);
        // So does one in the words of before.
        Turn(A, 43, aborted: true);
        Turn(A, 46, "queue", New(pressed: true).Text.Replace(WakeMessage.Clicked, WakeMessage.ClickedBefore));
        await lead.HoldsAsync(CancellationToken.None);
        Assert.Equal(new LeadUser(null, T0.AddSeconds(46.1)), lead.User);
        // /new: not told until the first message there, and then another. A wake for the one before goes nowhere.
        pane = Pane(left: 50);
        Assert.Equal(WakeReason.UnverifiedSession, (await lead.HoldsAsync(CancellationToken.None))!.Reason);
        Assert.Null(lead.Conversation);
        pane = Pane();
        await lead.HoldsAsync(CancellationToken.None);
        Begin(B, 60);
        Turn(B, 61);
        Assert.Equal(WakeReason.EvidenceChanged, await lead.WakeAsync(New(), () => true, _ => { }));
        Assert.Empty(runs.Sent);
        await lead.HoldsAsync(CancellationToken.None);
        Assert.Equal(B, lead.Conversation);
        // Said where no wake can go either: a sub-agent started meanwhile is this session's.
        lead = new CodexLead(Carrier(runs), () => new(pane, () => null, CancellationToken.None));
        Assert.Equal(CodexWakeReason.NoProgram, (await lead.HoldsAsync(CancellationToken.None))!.Reason);
        Assert.Equal(B, lead.Conversation);
    }

    [Fact]
    public async Task AWakeTakenBackBeforeAResume_LeavesItsResultsFree()
    {
        Begin(A, 1);
        Turn(A, 2);
        var (carrier, became) = (Carrier(new()), new ConcurrentQueue<WakeState>());
        var lead = Lead(carrier, new(Pane(), () => Program, CancellationToken.None));
        Assert.Null(await lead.WakeAsync(New(), () => true, became.Enqueue));
        await carrier.WithdrawAllAsync(A, new("CODEX_HOME", null), TimeSpan.FromSeconds(5), () => [Program.Path]);
        await Until(() => !became.IsEmpty);
        Assert.Equal([WakeState.Withdrawn], became);
    }

    /// <summary>The next one's results are collected just as the one before is taken back for it: nothing went, and nothing is left of either.</summary>
    [Fact]
    public async Task AWakeTakenBackForOneThatNeverWent_LeavesItsResultsFree_AtOnce()
    {
        Begin(A, 1);
        Turn(A, 2);
        var (runs, became, late) = (new Runs(), new ConcurrentQueue<WakeState>(), 0);
        var carrier = Carrier(runs, clock: () => DateTimeOffset.UtcNow + Volatile.Read(ref late) * (CodexWake.TakenWithin + TimeSpan.FromSeconds(1)));
        // Looks again only after an hour, unless it is told to.
        var lead = new CodexLead(carrier, () => new(Pane(), () => Program, CancellationToken.None)) { LookEvery = TimeSpan.FromMilliseconds(10), LateLookEvery = TimeSpan.FromHours(1) };
        Assert.Null(await lead.WakeAsync(New(), () => true, became.Enqueue));
        Volatile.Write(ref late, 1);
        await Until(() => became.Count == 1);
        Assert.Equal(WakeReason.EvidenceChanged, await lead.WakeAsync(New(), () => runs.Back.Count == 0, _ => { }));
        await Until(() => became.Count == 2);
        Assert.Equal([WakeState.NotTaken, WakeState.Withdrawn], became);
        Assert.Single(runs.Sent);
        Assert.Empty(new CodexWakes(_home).Of(A));
    }

    /// <summary>Direct off just as Codex is given the wake: nobody has to look for it first, as it could be taken within that time.</summary>
    [Fact]
    public async Task AWakeTakenBackWhileItIsGiven_DoesNotWaitForTheFirstLook()
    {
        Begin(A, 1);
        Turn(A, 2);
        var (runs, became) = (new Runs(), new ConcurrentQueue<WakeState>());
        CodexLead? lead = null;
        var carrier = Carrier(runs);
        carrier = new CodexCarrier(new CodexWakes(_home))
        {
            Supported = carrier.Supported, TakeBack = carrier.TakeBack,
            Send = (_, session, message) => { runs.Sent.Add((session, message)); lead!.TakeBack(); return Task.FromResult(CodexQueueOutcome.Queued); }
        };
        lead = new CodexLead(carrier, () => new(Pane(), () => Program, CancellationToken.None)) { LookEvery = TimeSpan.FromHours(1), LateLookEvery = TimeSpan.FromHours(1) };
        Assert.Null(await lead.WakeAsync(New(), () => true, became.Enqueue));
        await Until(() => !became.IsEmpty);
        Assert.Equal([WakeState.Withdrawn], became);
        Assert.Equal([runs.Sent.Single().Message], runs.Back);
        Assert.Empty(new CodexWakes(_home).Of(A));
    }

    /// <summary>After /new Codex takes what is queued in the session before it all the same, where nobody looks.</summary>
    [Theory]
    [InlineData("title")]
    [InlineData("session")]
    public async Task OnceThePaneLeftItsSession_AWakeUnderWayIsTakenBack_AndNoneGoes(string shownBy)
    {
        Begin(A, 1);
        Turn(A, 2);
        var (runs, became, pane) = (new Runs(), new ConcurrentQueue<WakeState>(), Pane());
        var lead = new CodexLead(Carrier(runs), () => new(pane, () => Program, CancellationToken.None)) { LookEvery = TimeSpan.FromMilliseconds(10), LateLookEvery = TimeSpan.FromMilliseconds(10) };
        await lead.HoldsAsync(CancellationToken.None);
        Assert.Null(await lead.WakeAsync(New(), () => true, became.Enqueue));
        await Task.Delay(100);
        Assert.Empty(runs.Back);
        if (shownBy == "title") { pane = Pane(left: 50); lead.Left(); }
        else
        {
            Begin(B, 60);
            Turn(B, 61);
            await lead.HoldsAsync(CancellationToken.None);
        }
        await Until(() => !became.IsEmpty);
        Assert.Equal([WakeState.Withdrawn], became);
        Assert.Single(runs.Back);
        if (shownBy == "title") Assert.Null(lead.Conversation);
    }

    [Fact]
    public async Task ThePaneLeavingItsSession_WhileAWakeIsAboutToGo_OrIsLookedFor_StopsIt()
    {
        Begin(A, 1);
        Turn(A, 2);
        var runs = new Runs();
        CodexLead? lead = null;
        var leaves = false;
        lead = new CodexLead(Carrier(runs), () => new(Pane(), () => { if (leaves) lead!.Left(); return Program; }, CancellationToken.None));
        await lead.HoldsAsync(CancellationToken.None);
        Assert.Equal(A, lead.Conversation);
        leaves = true;
        Assert.Equal(WakeReason.EvidenceChanged, await lead.WakeAsync(New(), () => true, _ => { }));
        Assert.Empty(runs.Sent);
        // What a look begun before finds is of the session it left.
        Assert.Equal(WakeReason.UnverifiedSession, (await lead.HoldsAsync(CancellationToken.None))!.Reason);
        Assert.Null(lead.Conversation);
        leaves = false;
        Assert.Null(await lead.HoldsAsync(CancellationToken.None));
        Assert.Equal(A, lead.Conversation);
    }

    [Fact]
    public void TheRecordOfItsWakes_LeavesNoFileBehind_WhenItCannotBeWritten()
    {
        var wakes = new CodexWakes(_home);
        Assert.NotNull(wakes.Begin(New(), A, _home, T0));
        var record = Path.Combine(_home, "codex-wakes.json");
        using (new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.Null(wakes.Begin(New(), B, _home, T0));
        Assert.Equal([record], Directory.GetFiles(_home, "codex-wakes*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AsTheLaunchEnds_ItsWakeIsTakenBack_AndAsSicTermCloses_ItStaysRecorded(bool closing)
    {
        Begin(A, 1);
        Turn(A, 2);
        using var ends = new CancellationTokenSource();
        var (runs, became) = (new Runs(), new ConcurrentQueue<WakeState>());
        var lead = Lead(Carrier(runs), new(Pane(), () => Program, ends.Token), () => closing);
        Assert.Null(await lead.WakeAsync(New(), () => true, became.Enqueue));
        await ends.CancelAsync();
        if (!closing) await Until(() => runs.Back.Count > 0);
        await Task.Delay(100);
        Assert.Equal(closing ? 0 : 1, runs.Back.Count);
        Assert.Equal(closing ? 1 : 0, new CodexWakes(_home).Of(A).Count);
        // It is known not to run, so what it was for is free for the next launch.
        Assert.Equal(closing ? [] : [WakeState.Withdrawn], became);
        Assert.Equal(WakeReason.LeadChanged, await lead.WakeAsync(New(), () => true, _ => { }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(WakeState.Stopped)]
    public void AWakeTakenBack_LeavesItsResultsFree(WakeState? before)
    {
        var facts = new WakeFacts { DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true, Ready = new Dictionary<WakeKey, bool> { [new("child", 7, "turn")] = false } };
        var wake = new LeadWake(new WakeLedger());
        wake.Evaluate(facts, T0);
        var batch = wake.Evaluate(facts, T0 + TeamWake.Coalesce).Wake!;
        if (before is { } state) Assert.True(wake.Became(batch, state));
        // No news for anyone: nothing is said of it.
        Assert.False(wake.Became(batch, WakeState.Withdrawn));
        Assert.Null(wake.InFlight);
        Assert.Empty(wake.Ledger.Charges);
        wake.Evaluate(facts, T0.AddMinutes(1));
        Assert.Equal(batch.Keys, wake.Evaluate(facts, T0.AddMinutes(1) + TeamWake.Coalesce).Wake!.Keys);
    }

    [Fact]
    public void EveryReasonOfCodexs_IsAShortFact()
    {
        foreach (var reason in new[] { CodexWakeReason.NoProgram, CodexWakeReason.NoQueue, CodexWakeReason.QueueUnknown, CodexWakeReason.NoTriggers, CodexWakeReason.QueueHeld, CodexWakeReason.Refused, CodexWakeReason.Outstanding, CodexWakeReason.NotKept })
        {
            Assert.Equal(reason, new WakeHold(reason).Words);
            Assert.DoesNotMatch(@"(?i)\byou(r)?\b|[.]$", reason);
        }
    }

    // ---- The command ----

    [Fact]
    public void TheCommand_IsThePanesProgramWithItsHome_ItsWordsAListAndNoShell()
    {
        var start = CodexQueue.StartInfo(Program with { Home = new("CODEX_HOME", "D:\\codex home") }, "queue", "--message", "two words \"quoted\"");
        Assert.Equal((Program.Path, false, true, "D:\\codex home"), (start.FileName, start.UseShellExecute, start.CreateNoWindow, start.Environment["CODEX_HOME"]));
        Assert.Equal(["queue", "--message", "two words \"quoted\""], start.ArgumentList);
        Assert.Empty(start.Arguments);
        Assert.False(CodexQueue.StartInfo(Program).Environment.ContainsKey("CODEX_HOME"));
        Assert.All(TeamVariables.Inherited, name => Assert.False(start.Environment.ContainsKey(name)));
    }

    [Theory]
    [InlineData("C:\\npm\\codex.cmd")]
    [InlineData("C:\\npm\\codex.ps1")]
    [InlineData("codex.exe")]
    public async Task AScriptOrANameAlone_IsNotRun(string path)
    {
        Assert.False(await CodexQueue.SupportedAsync(new(path, Program.Home)));
        Assert.Equal((CodexQueueOutcome.Refused, null), await CodexQueue.SendAsync(new(path, Program.Home), A, "x"));
    }

    private const string Help = "Queue a message for an existing session\n\nUsage: codex queue [OPTIONS] --thread <THREAD> --message <TEXT>\n\nOptions:\n      --thread <THREAD>\n          Session UUID or exact session name\n\n      --message <TEXT>\n          Message text to queue\n";

    [Fact]
    public void ACodexWithoutTheCommand_IsToldByItsHelp()
    {
        Assert.True(CodexQueue.Offers(0, Help));
        Assert.True(CodexQueue.Offers(0, Help.Replace("\n", "\r\n", StringComparison.Ordinal)));
        Assert.False(CodexQueue.Offers(2, Help));
        // An older one takes the word for a prompt and shows the help of the whole program; a newer one may call its options something else.
        Assert.False(CodexQueue.Offers(0, "Codex CLI\n\nUsage: codex [OPTIONS] [PROMPT]\n       codex [OPTIONS] <COMMAND> [ARGS]\n"));
        Assert.False(CodexQueue.Offers(0, Help.Replace("--thread", "--session", StringComparison.Ordinal)));
        Assert.False(CodexQueue.Offers(0, Help.Replace("--message", "--text", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheAnswer_IsQueuedOnlyForThisSession_AndRefusedOnlyWhenCodexSaysSo()
    {
        const string queued = "Queued message 01a2a685-5eec-7170-aff6-1e58db69a252 for thread " + A + ".\r\n";
        Assert.Equal(CodexQueueOutcome.Queued, CodexQueue.Outcome(0, queued, "WARNING: something", A));
        Assert.Equal(CodexQueueOutcome.Unknown, CodexQueue.Outcome(0, queued, "", B));
        Assert.Equal(CodexQueueOutcome.Unknown, CodexQueue.Outcome(0, "Done.", "", A));
        Assert.Equal(CodexQueueOutcome.Refused, CodexQueue.Outcome(1, "", "Error: failed to queue session message: thread/queue/add failed: no rollout found", A));
        Assert.Equal(CodexQueueOutcome.Refused, CodexQueue.Outcome(2, "", "error: unexpected argument '--thread' found", A));
        Assert.Equal(CodexQueueOutcome.Unknown, CodexQueue.Outcome(1, "", "", A));
        Assert.Equal(CodexQueueOutcome.Unknown, CodexQueue.Outcome(-1073741510, "", "", A));
    }

    [Fact]
    public async Task ARunPastItsTime_IsEnded_AndMayHaveQueuedIt()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), ["-n", "60", "127.0.0.1"]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        var clock = Stopwatch.StartNew();
        Assert.Equal((CodexQueueOutcome.Unknown, null), await CodexQueue.SendAsync(start, A, TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.5, 20);
        Assert.Equal((CodexQueueOutcome.Refused, null), await CodexQueue.SendAsync(new ProcessStartInfo(Path.Combine(_home, "none.exe")) { UseShellExecute = false }, A, TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    /// <summary>Codex's answers, one line for each request, with its notices among them.</summary>
    private static Task<(CodexTakeBack Back, string Asked)> TakenBack(params string[] answers) => TakenBackOf("the wake", answers);

    private static async Task<(CodexTakeBack Back, string Asked)> TakenBackOf(string wake, params string[] answers)
    {
        var asked = new StringWriter();
        var back = await CodexQueue.TakeBackAsync(new StringReader(string.Join("\n", answers)), asked, A, wake, CancellationToken.None);
        return (back, asked.ToString());
    }

    [Fact]
    public async Task AMessage_IsTakenBackByItsExactWords_AndOnlyWhatCodexSaysCounts()
    {
        const string hello = """{"id":1,"result":{}}""", notice = """{"method":"remoteControl/status/changed","params":{}}""";
        static string Queue(int id, string text, string next = "null") => $$$"""{"id":{{{id}}},"result":{"data":[{"id":"q-other","input":[{"type":"text","text":"theirs"}]},{"id":"q-1","input":[{"type":"text","text":"{{{text}}}"}]}],"nextCursor":{{{next}}}}}""";
        var (back, asked) = await TakenBack(hello, notice, Queue(2, "the wake"), notice, """{"id":3,"result":{"deleted":true}}""");
        Assert.Equal(CodexTakeBack.TakenBack, back);
        Assert.Contains("\"thread/queue/delete\"", asked);
        Assert.Contains("\"queuedSubmissionId\":\"q-1\"", asked);
        Assert.DoesNotContain("q-other", asked);
        Assert.Equal(CodexTakeBack.NotThere, (await TakenBack(hello, Queue(2, "the wake"), """{"id":3,"result":{"deleted":false}}""")).Back);
        // One an earlier SicTerm put there, in its words, by its id; another's is left.
        var (mine, others) = (new WakeMessage(WakeMessage.NewId(), Pressed: true).Text, new WakeMessage(WakeMessage.NewId(), Pressed: true).Text);
        Assert.Equal(CodexTakeBack.TakenBack, (await TakenBackOf(mine, hello, Queue(2, mine.Replace(WakeMessage.Clicked, WakeMessage.ClickedBefore)), """{"id":3,"result":{"deleted":true}}""")).Back);
        Assert.Equal(CodexTakeBack.NotThere, (await TakenBackOf(mine, hello, Queue(2, others))).Back);
        (back, asked) = await TakenBack(hello, Queue(2, "the wake, quoted"));
        Assert.Equal(CodexTakeBack.NotThere, back);
        Assert.DoesNotContain("delete", asked);
        Assert.Equal(CodexTakeBack.TakenBack, (await TakenBack(hello, Queue(2, "x", "\"more\""), Queue(3, "the wake"), """{"id":4,"result":{"deleted":true}}""")).Back);
        // Refused, ended early, or in words not known.
        Assert.Equal(CodexTakeBack.Unknown, (await TakenBack(hello, """{"id":2,"error":{"code":-32600,"message":"unknown method"}}""")).Back);
        Assert.Equal(CodexTakeBack.Unknown, (await TakenBack(hello, Queue(2, "the wake"))).Back);
        Assert.Equal(CodexTakeBack.Unknown, (await TakenBack(hello, """{"id":2,"result":{}}""")).Back);
    }

    // ---- Whoever reads Codex's messages ----

    [Fact]
    public void AWake_IsNoMessageOfTheUsers_WhereverTheyAreRead()
    {
        Begin(A, 1);
        Turn(A, 2, text: "Fix the parser.");
        var wake = new WakeMessage(WakeMessage.NewId()).Text;
        Turn(A, 10, "queue", wake);
        var source = new TranscriptSource(FileOf(A), A);
        Assert.Equal(["Fix the parser."], TranscriptTail.Messages("codex", source).Where(message => message.Role == "user").Select(message => message.Text));
        Assert.DoesNotContain(TranscriptTail.Messages("codex", source), message => message.Text == wake);
        // What the user submitted is still not in the session it was not typed in.
        Assert.Null(LeadSession.AfterSubmit(TranscriptTail.Messages("codex", source), A, T0.AddSeconds(5)));
    }

    [Fact]
    public void AnOpenQuestion_IsNotAnsweredByAWake()
    {
        Begin(A, 1);
        Started(A, 2, "user");
        Write(A, 3, "response_item", new() { ["type"] = "function_call", ["name"] = "request_user_input_async", ["call_id"] = "c" });
        var source = new TranscriptSource(FileOf(A), A);
        Assert.True(TranscriptTail.QuestionOpen("codex", source));
        Started(A, 4, "queue");
        Said(A, 5, new WakeMessage(WakeMessage.NewId()).Text);
        Assert.True(TranscriptTail.QuestionOpen("codex", source));
        Said(A, 6, "The second one.");
        Assert.False(TranscriptTail.QuestionOpen("codex", source));
    }

    [Fact]
    public void TheHistory_ShowsAWakeAsSicTerms_AndNeverTakesItForTheTitle()
    {
        Begin(A, 1);
        void Message(double at, string role, string text) => Write(A, at, "response_item", new() { ["type"] = "message", ["role"] = role, ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text }) });
        var wake = new WakeMessage(WakeMessage.NewId()).Text;
        Message(2, "user", wake);
        Message(3, "user", "Fix the parser.");
        var agent = new AgentDefinition("codex", "Codex", "codex", [], _home);
        var whole = TranscriptReader.ReadJsonLines(agent, FileOf(A))!;
        Assert.Equal(["SicTerm\n" + wake, "You\nFix the parser."], whole.Body.Split("\n\n"));
        Assert.Contains("Fix the parser", whole.Title);
        Assert.DoesNotContain("notification", TranscriptReader.ReadMetadata(agent, FileOf(A))!.Body);
    }

    [Fact]
    public void ASession_IsNotWrittenToByAWakesTurn_ButByTheUsersWordsInOne()
    {
        bool Since(double at) => CodexSessions.WrittenSince(_home, A, T0.AddSeconds(at));
        Begin(A, 1);
        Turn(A, 2);
        Assert.True(Since(2.5));
        Assert.False(Since(5));
        Turn(A, 10, "queue", new WakeMessage(WakeMessage.NewId()).Text);
        Assert.False(Since(5));
        Assert.True(Since(2.5));
        Assert.False(Since(10.5));
        Started(A, 20, "queue");
        Said(A, 20.1, new WakeMessage(WakeMessage.NewId()).Text);
        Said(A, 21, "And the lexer.");
        Assert.True(Since(15));
        Turn(A, 30);
        Assert.True(Since(25));
    }

    [Fact]
    public void TheProgram_IsTheCodexNearestThePanesShell()
    {
        var processes = new Dictionary<int, (int, string)>
        {
            [10] = (1, "pwsh.exe"), [11] = (10, "node.exe"), [12] = (11, "codex.exe"), [13] = (12, "codex.exe"), [20] = (1, "codex.exe"), [30] = (1, "pwsh.exe")
        };
        string? Under(int shell) => CodexProgram.Under(shell, processes, id => $"C:\\{id}\\codex.exe");
        Assert.Equal("C:\\12\\codex.exe", Under(10));
        Assert.Null(Under(30));
        processes[14] = (11, "codex.exe");
        Assert.Null(Under(10));
        Assert.Null(CodexProgram.Under(20, processes, _ => null));
        // One on a share is none SicTerm runs, however its path is written.
        Assert.Null(CodexProgram.Under(10, new Dictionary<int, (int, string)> { [12] = (10, "codex.exe") }, _ => @"\/server/share/codex.exe"));
    }

    [Theory]
    [InlineData(@"\\server\share\codex.exe")]
    [InlineData(@"\/server/share/codex.exe")]
    [InlineData(@"//server/share/codex.exe")]
    [InlineData(@"/\server\share\codex.exe")]
    [InlineData(@"\\?\UNC\server\share\codex.exe")]
    [InlineData(@"\\.\C:\codex\codex.exe")]
    [InlineData(@"codex\codex.exe")]
    [InlineData(@"C:\codex\codex.cmd")]
    public void CodexOnAShare_OrNotAProgram_IsNeverRun(string path)
    {
        Assert.False(CodexQueue.Runs(path));
        Assert.Null(CodexQueue.Resolve(path));
    }

    [Fact]
    public void AProgramARecordNames_IsRunOnlyAsTheCodexItResolvesTo()
    {
        Assert.True(CodexQueue.Runs(@"C:\codex\codex.exe"));
        Assert.Equal(@"C:\codex\codex.exe", CodexQueue.Resolve(@"C:\codex\..\codex\codex.exe"));
        Assert.Equal(@"C:\Tools\Codex.EXE", CodexQueue.Resolve(@"C:\Tools\Codex.EXE"));
        // Any other program is not Codex, whatever the record says.
        Assert.Null(CodexQueue.Resolve(@"C:\Windows\System32\cmd.exe"));
        Assert.Null(CodexQueue.Resolve(@"C:\codex\codex.exe.evil.exe"));
        Assert.Null(CodexQueue.Resolve(null));
    }

    /// <summary>For scripts in folders that are not on this PC: each is said to be there, so that what is refused is refused for another reason.</summary>
    private static readonly Func<string, bool> Is = _ => true;

    [Fact]
    public void TheCodexThatTakesAWakeBack_IsTheAgentsOwn_AndTheRecordsOnlyWithinItsPackage()
    {
        const string packaged = @"C:\npm\node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe";
        Assert.Equal(@"C:\own\codex.exe", CodexQueue.Own(@"C:\elsewhere\codex.exe", [@"C:\own\codex.exe"], Is));
        Assert.Equal(@"C:\own\codex.exe", CodexQueue.Own(null, [@"C:\own\codex.exe"], Is));
        // npm's script for it says where its package is, and the record which file of it was run.
        foreach (var script in new[] { @"C:\npm\codex.cmd", @"C:\npm\codex.ps1" }) Assert.Equal(packaged, CodexQueue.Own(packaged, [script], Is));
        Assert.Null(CodexQueue.Own(@"C:\elsewhere\node_modules\@openai\codex\codex.exe", [@"C:\npm\codex.cmd"], Is));
        Assert.Null(CodexQueue.Own(@"C:\npm\node_modules\@openai\codex\..\..\..\..\elsewhere\codex.exe", [@"C:\npm\codex.cmd"], Is));
        Assert.Null(CodexQueue.Own(@"C:\npm\codex.exe", [@"C:\npm\codex.cmd"], Is));
        Assert.Null(CodexQueue.Own(null, [@"C:\npm\codex.cmd"], Is));
        Assert.Null(CodexQueue.Own(packaged, [@"\\server\npm\codex.cmd", "codex", @"C:\npm\other.exe"], Is));
        Assert.Equal(packaged, CodexQueue.Own(packaged, [@"C:\npm\CODEX.CMD"], Is));
        // The launcher's other places: the package for the other processor, and the package's own folder.
        foreach (var file in new[] { @"codex\node_modules\@openai\codex-win32-arm64\vendor\aarch64-pc-windows-msvc\bin\codex.exe", @"codex\vendor\x86_64-pc-windows-msvc\bin\codex.exe" })
            Assert.Equal(@"C:\npm\node_modules\@openai\" + file, CodexQueue.Own(@"C:\npm\node_modules\@openai\" + file, [@"C:\npm\codex.cmd"], Is));
    }

    [Theory]
    // Another package whose name begins the same.
    [InlineData(@"C:\npm\node_modules\@openai\codex-evil\vendor\x86_64-pc-windows-msvc\bin\codex.exe")]
    [InlineData(@"C:\npm\node_modules\@openai\codex-evil\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe")]
    [InlineData(@"C:\npm\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe")]
    // An installation of its own further in, in another package or in Codex's.
    [InlineData(@"C:\npm\other\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\bin\codex.exe")]
    [InlineData(@"C:\npm\node_modules\other\node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe")]
    [InlineData(@"C:\npm\node_modules\@openai\codex\node_modules\other\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe")]
    // In the package, and not where its launcher looks.
    [InlineData(@"C:\npm\node_modules\@openai\codex\codex.exe")]
    [InlineData(@"C:\npm\node_modules\@openai\codex\bin\codex.exe")]
    [InlineData(@"C:\npm\node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\more\codex.exe")]
    [InlineData(@"C:\npm\node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\aarch64-pc-windows-msvc\bin\codex.exe")]
    [InlineData(@"C:\npm\node_modules\@openai\codex\node_modules\@openai\codex-evil\vendor\x86_64-pc-windows-msvc\bin\codex.exe")]
    public void AProgramThatNpmsCodexWouldNotRun_IsNotTheAgentsOwn(string recorded)
    {
        Assert.Null(CodexQueue.Own(recorded, [@"C:\npm\codex.cmd", @"C:\npm\codex.ps1"], Is));
        // Nor with the package's own words for it, which name nothing else.
        Assert.Null(CodexQueue.Own(recorded.ToUpperInvariant(), [@"C:\npm\codex.cmd"], Is));
    }

    [Theory]
    [InlineData(@"C:\npm\other.cmd")]
    [InlineData(@"C:\npm\other.ps1")]
    [InlineData(@"C:\npm\codex-evil.cmd")]
    [InlineData(@"C:\npm\codex.evil.cmd")]
    [InlineData(@"C:\npm\codex.bat")]
    [InlineData(@"C:\npm\codex")]
    [InlineData(@"C:\npm\bin\codex.cmd")]
    [InlineData(@"C:\codex.cmd")]
    public void AScriptThatIsNotNpmsForCodex_StandsForNoPackage(string script) =>
        Assert.Null(CodexQueue.Own(@"C:\npm\node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe", [script], Is));

    /// <summary>nvm and pnpm put links on the way to the package; one within it, that leads out of it, is another matter.</summary>
    [Fact]
    public void AnInstalledPackageBehindALink_IsTheAgentsOwn_AndOneThatLeadsOutOfIt_IsNot()
    {
        const string platform = @"node_modules\@openai\codex-win32-x64", exe = @"vendor\x86_64-pc-windows-msvc\bin\codex.exe";
        string Put(string folder) { var file = Path.Combine(folder, exe); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, ""); return file; }
        var root = Directory.CreateDirectory(Path.Combine(_home, "npm")).FullName;
        var package = Directory.CreateDirectory(Path.Combine(root, "v1", "node_modules", "@openai", "codex")).FullName;
        var file = Put(Path.Combine(package, platform));
        var (prefix, script) = (Path.Combine(root, "nodejs"), Path.Combine(root, "nodejs", "codex.cmd"));
        TeamWorktreesTests.Link(prefix, Path.Combine(root, "v1"));
        File.WriteAllText(script, "");
        try
        {
            Assert.Equal(file, CodexQueue.Own(file, [script]));
            Assert.Equal(file, CodexQueue.Own(Path.Combine(prefix, "node_modules", "@openai", "codex", platform, exe), [script]));
            var outside = Put(Path.Combine(root, "elsewhere"));
            Directory.Delete(Path.Combine(package, platform), recursive: true);
            TeamWorktreesTests.Link(Path.Combine(package, platform), Path.Combine(root, "elsewhere"));
            Assert.Null(CodexQueue.Own(outside, [script]));
            Assert.Null(CodexQueue.Own(file, [script]));
            Directory.Delete(Path.Combine(package, platform));
        }
        finally { Directory.Delete(prefix); }
    }

    [Fact]
    public void TheAgentsOwnPrograms_AreTheOneFound_ThenItsCommands()
    {
        AgentDefinition Codex(string command) => new("codex", "Codex", command, [], _home);
        Assert.Equal([@"C:\found\codex.exe", @"C:\set\codex.exe"], CodexQueue.ProgramsOf(Codex(@"C:\set\codex.exe"), @"C:\found\codex.exe", @"C:\other;C:\FOUND\"));
        // One in no folder of the Path is of who knows where.
        Assert.Equal([@"C:\set\codex.exe"], CodexQueue.ProgramsOf(Codex(@"C:\set\codex.exe"), @"C:\found\codex.exe", @"C:\other"));
        // Nor one from a folder that is only named as the variable of one that is on it.
        Assert.Equal([@"C:\set\codex.exe"], CodexQueue.ProgramsOf(Codex(@"C:\set\codex.exe"), @"C:\%OS%\codex.exe", @"C:\" + Environment.GetEnvironmentVariable("OS")));
        Assert.Equal([@"C:\set\codex.exe"], CodexQueue.ProgramsOf(Codex(@"C:\set\codex.exe"), @"c:\SET\codex.exe").Select(path => path.Replace("c:\\SET", "C:\\set")));
        // Never one looked for from the current folder.
        Assert.Empty(CodexQueue.ProgramsOf(Codex(@".\codex.exe")));
        Assert.Empty(CodexQueue.ProgramsOf(Codex("not-a-program-" + Guid.NewGuid().ToString("N"))));
    }

    private string Put(params string[] parts)
    {
        var file = Path.Combine([_home, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");
        return file;
    }

    /// <summary>The program for one kind of processor in the package of npm's Codex under <paramref name="npm"/>.</summary>
    private string PutPackaged(string npm, string kind, string target) =>
        Put(npm, "node_modules", "@openai", "codex", "node_modules", "@openai", "codex-win32-" + kind, "vendor", target + "-pc-windows-msvc", "bin", "codex.exe");

    /// <summary>What is left of a package says nothing once the script is gone.</summary>
    [Fact]
    public void APackageWithoutItsScript_IsNotLookedIn()
    {
        var packaged = PutPackaged("npm", "x64", "x86_64");
        var script = Path.Combine(_home, "npm", "codex.cmd");
        Assert.Null(CodexQueue.Own(packaged, [script]));
        File.WriteAllText(script, "");
        Assert.Equal(packaged, CodexQueue.Own(packaged, [script]));
    }

    /// <summary>A folder at a path's end is asked what it is as one on the way is: of a kind that names no target, it is not gone on with.</summary>
    [Fact]
    public void AFolderAtThePathsEndThatLeadsNobodyKnowsWhere_IsNotFollowed()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_home, "odd", "codex.exe")).FullName;
        Assert.Equal(folder, CodexQueue.Resolve(folder));
        MarkAsReparsePoint(folder);
        try
        {
            Assert.True(new DirectoryInfo(folder) is { LinkTarget: null } marked && marked.Attributes.HasFlag(FileAttributes.ReparsePoint));
            Assert.Null(CodexQueue.Resolve(folder));
            Assert.Null(CodexQueue.Resolve(Path.Combine(folder, "codex.exe")));
        }
        finally { Directory.Delete(folder); }
    }

    /// <summary>Makes an empty folder a reparse point of a kind of nobody's, which is neither a link nor a junction.</summary>
    private static void MarkAsReparsePoint(string folder)
    {
        const uint write = 0x40000000, shareAll = 7, openExisting = 3, backupAndItself = 0x02200000, setReparsePoint = 0x000900A4;
        // The tag, the length of the data, two bytes of nothing, whose tag it is, and the data.
        byte[] point = [.. BitConverter.GetBytes(0x00001234u), 4, 0, 0, 0, .. new Guid("5b0c2f0e-6f0a-4c0d-9a51-0f6f1c1d7a11").ToByteArray(), 1, 2, 3, 4];
        using var handle = CreateFileW(folder, write, shareAll, IntPtr.Zero, openExisting, backupAndItself, IntPtr.Zero);
        Assert.False(handle.IsInvalid);
        Assert.True(DeviceIoControl(handle, setReparsePoint, point, point.Length, IntPtr.Zero, 0, out _, IntPtr.Zero), "FSCTL_SET_REPARSE_POINT failed: " + Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, byte[] input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    /// <summary>A Path may have <c>.</c> or a project's own folder in it, and SicTerm runs in whatever folder it was started from.</summary>
    [Fact]
    public void ACodexInTheCurrentFolder_IsNeverTheAgentsOwn()
    {
        var name = "sic-codex-" + Guid.NewGuid().ToString("N");
        var here = Environment.CurrentDirectory;
        var bin = Directory.CreateDirectory(Path.Combine(here, name)).FullName;
        string[] planted = [Path.Combine(here, name + ".exe"), Path.Combine(here, name + ".cmd"), Path.Combine(bin, name + ".exe")];
        try
        {
            foreach (var file in planted) File.WriteAllText(file, "");
            var agent = new AgentDefinition("codex", "Codex", name, [], _home);
            foreach (var path in new[] { ".", "..", @".\", "\".\"", name, @".\" + name, @".;" + name + ";;", here[2..], here[..2] + name })
            {
                Assert.Empty(CodexQueue.ProgramsOf(agent, path: path));
                // PowerShell looks there too, and writes what it found out in full.
                foreach (var found in planted) Assert.Empty(CodexQueue.ProgramsOf(agent, found, path));
            }
            // By its full path the same folder is one like any other.
            Assert.Equal(planted[..2], CodexQueue.ProgramsOf(agent, path: ".;" + here));
            Assert.Equal(planted[..2], CodexQueue.ProgramsOf(agent, planted[0], ".;" + here));
            Assert.Equal(planted[..2], CodexQueue.ProgramsOf(agent, planted[2], ".;" + here));
        }
        finally
        {
            foreach (var file in planted) File.Delete(file);
            Directory.Delete(bin);
        }
    }

    /// <summary>To look whether a file is there is to go there, and where a folder on the way leads to a share, that alone would sign in to it. No such file is ever asked for.</summary>
    [Fact]
    public void AFolderThatLeadsNobodyKnowsWhere_IsNotLookedInto()
    {
        var (npm, asked) = (Directory.CreateDirectory(Path.Combine(_home, "led")).FullName, new List<string>());
        // Were it asked, it would say yes.
        bool Exists(string file) { asked.Add(file); return true; }
        var agent = new AgentDefinition("codex", "Codex", "codex", [], _home);
        string[] own = [Path.Combine(npm, "codex.exe"), Path.Combine(npm, "codex.cmd"), Path.Combine(npm, "codex.ps1")];
        Assert.Equal(own, CodexQueue.ProgramsOf(agent, null, npm, Exists));
        Assert.Equal(own[0], CodexQueue.Own(null, own, Exists));
        Assert.Null(CodexQueue.Own(Path.Combine(_home, "codex.exe"), own[1..], Exists));
        Assert.Contains(own[1], asked);
        asked.Clear();
        MarkAsReparsePoint(npm);
        try
        {
            Assert.Empty(CodexQueue.ProgramsOf(agent, null, npm, Exists));
            Assert.Null(CodexQueue.Own(null, own, Exists));
            Assert.Null(CodexQueue.Own(Path.Combine(_home, "codex.exe"), own, Exists));
            Assert.Empty(asked);
        }
        finally { Directory.Delete(npm); }
    }

    [Fact]
    public void CodexOnADriveLetterThatStandsForAShare_IsNeverRun()
    {
        try
        {
            WindowsFolders.Drives = letter => letter == 'X' ? DriveType.Network : DriveType.Fixed;
            Assert.False(CodexQueue.Runs(@"X:\codex\codex.exe"));
            Assert.Null(CodexQueue.Resolve(@"x:\codex\codex.exe"));
            Assert.Null(CodexQueue.Own(@"X:\codex\codex.exe", [@"X:\codex\codex.exe"]));
            Assert.True(CodexQueue.Runs(@"C:\codex\codex.exe"));
        }
        finally { WindowsFolders.Drives = null; }
    }

    /// <summary>Codex's own installer puts the program's folder behind a link to the release in use, which is another link.</summary>
    [Fact]
    public void ACodexBehindLinkedFolders_IsTheFileTheyLeadTo()
    {
        var root = Directory.CreateDirectory(Path.Combine(_home, "installed")).FullName;
        var release = Directory.CreateDirectory(Path.Combine(root, "releases", "1", "bin")).FullName;
        File.WriteAllText(Path.Combine(release, "codex.exe"), "");
        var (current, bin) = (Path.Combine(root, "current"), Path.Combine(root, "bin"));
        TeamWorktreesTests.Link(current, Path.Combine(root, "releases", "1"));
        TeamWorktreesTests.Link(bin, Path.Combine(current, "bin"));
        try
        {
            Assert.Equal(Path.Combine(release, "codex.exe"), CodexQueue.Resolve(Path.Combine(bin, "codex.exe")));
            // Where one leads to a share, it is not run: asked as the link's target is followed.
            var target = release[0];
            WindowsFolders.Drives = letter => letter == char.ToUpperInvariant(target) ? DriveType.Network : DriveType.Fixed;
            Assert.Null(CodexQueue.Resolve(Path.Combine(bin, "codex.exe")));
        }
        finally { WindowsFolders.Drives = null; Directory.Delete(bin); Directory.Delete(current); }
        // Links that lead to each other end.
        var (one, other) = (Path.Combine(root, "one"), Path.Combine(root, "other"));
        Directory.CreateDirectory(other);
        TeamWorktreesTests.Link(one, other);
        Directory.Delete(other);
        TeamWorktreesTests.Link(other, one);
        try { Assert.Null(CodexQueue.Resolve(Path.Combine(one, "codex.exe"))); }
        finally { Directory.Delete(one); Directory.Delete(other); }
    }

    [Fact]
    public void ACodexThatIsALinkToAnotherProgram_IsNeverRun()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_home, "linked")).FullName;
        var (other, codex, real) = (Path.Combine(folder, "other.exe"), Path.Combine(folder, "codex.exe"), Path.Combine(folder, "real", "codex.exe"));
        File.WriteAllText(other, "");
        // A link to a file takes a right a test may not have.
        try { File.CreateSymbolicLink(codex, other); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { return; }
        Assert.True(CodexQueue.Runs(codex));
        Assert.Null(CodexQueue.Resolve(codex));
        Assert.Null(CodexQueue.Own(codex, [codex]));
        Assert.Null(CodexProgram.Under(10, new Dictionary<int, (int, string)> { [12] = (10, "codex.exe") }, _ => codex));
        // One that leads to a Codex is run as that file.
        File.Delete(codex);
        Directory.CreateDirectory(Path.GetDirectoryName(real)!);
        File.WriteAllText(real, "");
        File.CreateSymbolicLink(codex, real);
        Assert.Equal(real, CodexQueue.Resolve(codex));
    }

    [Theory]
    [InlineData(@"\/server/share/codex.exe")]
    [InlineData(@"\\server\share\codex.exe")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData(@"C:\elsewhere\codex.exe")]
    public async Task BeforeAResume_AWakeWhoseRecordNamesAnotherProgram_IsNotTakenBackWithIt(string program)
    {
        var wake = new CodexWakes(_home).Begin(New(), A, _home, T0, program: program)!;
        var ran = new List<CodexProgram>();
        var carrier = new CodexCarrier(new CodexWakes(_home)) { TakeBack = (codex, _, _, _) => { ran.Add(codex); return Task.FromResult(CodexTakeBack.TakenBack); } };
        // The agent's own is not found, or is a script the record's is none of the packages of: nothing is run.
        await carrier.WithdrawAllAsync(A, new("CODEX_HOME", null), TimeSpan.FromSeconds(10), () => []);
        await carrier.WithdrawAllAsync(A, new("CODEX_HOME", null), TimeSpan.FromSeconds(10), () => [@"C:\npm\codex.cmd", @"C:\npm\codex.ps1"]);
        Assert.Empty(ran);
        Assert.Equal([wake], new CodexWakes(_home).Of(A));
        // Found, it is the one that is run, and never the record's.
        await carrier.WithdrawAllAsync(A, new("CODEX_HOME", null), TimeSpan.FromSeconds(10), () => [Program.Path]);
        Assert.Equal([Program.Path], ran.Select(codex => codex.Path));
        Assert.Empty(new CodexWakes(_home).Of(A));
    }
}
