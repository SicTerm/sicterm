using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>How an Antigravity lead's transcript, as agy 1.6.4 wrote it on December 23, 2026, decides about a wake by its waiting command.</summary>
public sealed class AgyStandbyTests
{
    private const string Session = "11111111-1111-4111-8111-111111111111", Other = "22222222-2222-4222-8222-222222222222";
    private static readonly WakeMessage Wake = new(WakeMessage.NewId());
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 5, 0, 0, TimeSpan.Zero);

    private static object User(string text) => new { source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", created_at = "2026-12-24T05:00:00Z", content = "<USER_REQUEST>\n" + text + "\n</USER_REQUEST>" };
    private static object Reply(string text, string status = "DONE", double at = 5) => new { source = "MODEL", type = "PLANNER_RESPONSE", status, created_at = T0.AddSeconds(at).ToString("yyyy-MM-ddTHH:mm:ssZ"), content = text };
    private static object Calls(params string[] tools) => new { source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE", tool_calls = tools.Select(name => new { name }) };
    private static object Output(string status = "DONE") => new { source = "MODEL", type = "GENERIC", status, content = "Created At" };
    /// <summary>What agy records of the waiting command, put in the background.</summary>
    private static object Runs(string line = StandbyCommand.Line, int task = 2, DateTimeOffset? at = null) => new { source = "MODEL", type = "GENERIC", status = "RUNNING", created_at = (at ?? T0.AddHours(-1)).ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "Tool is running as a background task with task id: " + Session + "/task-" + task + "\nTask Description: " + line };
    /// <summary>What agy records when a command run in the background ends, as it wrote it but for the ids.</summary>
    private static object Ended(string output, int task = 2, double at = 9) => new
    {
        source = "SYSTEM", type = "SYSTEM_MESSAGE", status = "DONE", created_at = T0.AddSeconds(at).ToString("yyyy-MM-ddTHH:mm:ssZ"),
        content = "The following is a <SYSTEM_MESSAGE> not actually sent by the user. It is provided by the system as important information to pay attention to.\n\n<SYSTEM_MESSAGE>\n[Message] timestamp=2026-12-24T05:00:09Z sender="
            + Session + "/task-" + task + " priority=MESSAGE_PRIORITY_HIGH content=Task id \"" + Session + "/task-" + task + "\" finished with result:\nDuration: 40s\nCommand exited with code 0.\n\nCommand output:\n" + output + "\n\nLog: file:///C:/task-2.log\n</SYSTEM_MESSAGE>"
    };

    private static string Lines(params object[] steps) => string.Concat(steps.Select(step => JsonSerializer.Serialize(step) + "\n"));
    private static AgyTurn Turn(params object[] steps) => AgyTurn.Of(Encoding.UTF8.GetBytes(Lines(steps)), out _);
    /// <summary>The same in a conversation that SicTerm sent these wakes into on the user's click, a second before the first command ends.</summary>
    private static AgyTurn Turn(WakeMessage[] issued, params object[] steps) => AgyTurn.Of(Encoding.UTF8.GetBytes(Lines(steps)), out _, issued: Issued([.. issued.Select(wake => (wake, 8.0))]));
    private static Func<string, DateTimeOffset?> Issued(params (WakeMessage Wake, double At)[] clicks) => id => clicks.Where(click => click.Wake.Id == id).Select(click => (DateTimeOffset?)T0.AddSeconds(click.At)).FirstOrDefault();

    public static TheoryData<AgyTurnState, object[]> Turns => new()
    {
        { AgyTurnState.Unknown, [] },
        { AgyTurnState.Open, [User("go")] },
        { AgyTurnState.Open, [User("go"), Calls("run_command")] },
        // The waiting command runs on: its step is an output, and the turn goes on to its reply.
        { AgyTurnState.Open, [User("go"), Calls("run_command"), Output("RUNNING")] },
        { AgyTurnState.Ended, [User("go"), Calls("run_command"), Output("RUNNING"), Reply("PARKED")] },
        // The wake's own turn.
        { AgyTurnState.Open, [User("go"), Reply("PARKED"), Ended(Wake.Text)] },
        { AgyTurnState.Ended, [User("go"), Reply("PARKED"), Ended(Wake.Text), Reply("WOKEN")] },
        // A question open beside a command that runs already, and answered.
        { AgyTurnState.Asking, [User("go"), Calls("run_command", "ask_question"), Output("RUNNING")] },
        { AgyTurnState.Asking, [User("go"), Calls("ask_question"), Ended("x")] },
        { AgyTurnState.Open, [User("go"), Calls("run_command", "ask_question"), Output("RUNNING"), Output()] },
        // Esc while it writes, and a permission not given.
        { AgyTurnState.Stopped, [User("go"), Reply("one, two", "CANCELED")] },
        { AgyTurnState.Stopped, [User("go"), Calls("run_command", "run_command"), Output("CANCELED"), Output("ERROR")] },
        { AgyTurnState.Failed, [User("go"), Calls("run_command", "run_command"), Output("ERROR"), Output()] },
        { AgyTurnState.Failed, [User("go"), Reply("", "ERROR")] },
        // The user's next message ends that, the message held back meanwhile coming before it.
        { AgyTurnState.Ended, [User("go"), Reply("one, two", "CANCELED"), Ended(Wake.Text), User("on"), Reply("PARKED")] },
        // A tool that failed is none once the model went on.
        { AgyTurnState.Ended, [User("go"), Calls("run_command"), Output("ERROR"), Reply("It failed.")] }
    };

    [Theory]
    [MemberData(nameof(Turns))]
    public void TheTranscript_SaysHowTheTurnStands(AgyTurnState state, object[] steps) => Assert.Equal(state, Turn(steps).State);

    [Fact]
    public void AHalfWrittenRecord_LeavesItUnknown_AndTheCutLineOfAPartIsPassedOver()
    {
        var text = Lines(User("go"), Reply("PARKED"));
        Assert.Equal(AgyTurnState.Unknown, AgyTurn.Of(Encoding.UTF8.GetBytes(text[..^5]), out _).State);
        var whole = AgyTurn.Of(Encoding.UTF8.GetBytes(text), out _);
        Assert.Equal((false, 0), whole.User);
        Assert.Equal(whole with { User = null, AskedAt = null, BeganAt = null }, AgyTurn.Of(Encoding.UTF8.GetBytes(text[10..]), out _, 10));
        Assert.Equal(default, AgyTurn.Read(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), _ => null));
    }

    /// <summary>A lead with its carrier on real files, its transcript as the test says, and time as it says.</summary>
    private sealed class Lead : IDisposable
    {
        private readonly string _data = Directory.CreateTempSubdirectory("sic-agy-").FullName, _pane = Guid.NewGuid().ToString("N");
        private readonly CancellationTokenSource _stop = new();

        public Lead(params object[] steps)
        {
            (Host, Steps) = (new(_data, _pane), steps);
            Carrier = new(Host, () => { Seen?.Invoke(); return Task.FromResult(Session is null ? (AgySeen?)null : new AgySeen(Session, AgyTurn.Of(Encoding.UTF8.GetBytes(Lines(Steps) + (Torn ? "{\"source\":" : "")), out _, issued: IssuedWakes.In(_data, Session)))); }, () => Rests, Looks.Add, () => Now, TimeSpan.FromMilliseconds(5), () => Stop);
        }

        public StandbyHost Host { get; }
        public AgyStandby Carrier { get; }
        public object[] Steps { get; set; }
        public string? Session { get; set; } = AgyStandbyTests.Session;
        public bool Rests { get; set; } = true;
        public EscapeStopped? Stop { get; set; }
        public DateTimeOffset? StoppedAt { set => Stop = value is { } at ? new(T0, at, Begun: false) : null; }
        /// <summary>The transcript's last record is still being written.</summary>
        public bool Torn { get; set; }
        public DateTimeOffset Now { get; set; } = T0;
        public List<TimeSpan> Looks { get; } = [];
        public Action? Seen { get; set; }
        public string Data => _data;
        public string SheetPath => Path.Combine(_data, "standby", _pane + ".json");
        internal StandbySheet Sheet => StandbySheet.Read(SheetPath)!;
        /// <summary>Its stops, but for when they were.</summary>
        public IEnumerable<StandbyStop> Stops => Sheet.Stops.Select(stop => stop with { At = null });

        public Task<StandbyEnded> Command(string? conversation = AgyStandbyTests.Session)
        {
            var run = Task.Factory.StartNew(() => StandbyCommand.Wait(_data, _pane, conversation, TimeSpan.FromMinutes(5), _stop.Token, TimeSpan.FromMilliseconds(100)), TaskCreationOptions.LongRunning);
            Assert.True(SpinWait.SpinUntil(() => Host.Waiting(conversation) || run.IsCompleted, TimeSpan.FromSeconds(15)));
            return run;
        }

        /// <summary>A wake of the user's click that SicTerm sent into <paramref name="conversation"/>.</summary>
        public WakeMessage Clicked(double at, string conversation = AgyStandbyTests.Session)
        {
            var wake = new WakeMessage(WakeMessage.NewId(), Pressed: true);
            Assert.True(IssuedWakesTests.Send(_data, conversation, wake, T0.AddSeconds(at)));
            return wake;
        }

        public async Task<string?> Holds() => (await Carrier.HoldsAsync(default))?.Reason;

        /// <summary>What holds it once <paramref name="seconds"/> have gone by with its transcript as it is.</summary>
        public async Task<WakeHold?> After(double seconds)
        {
            await Carrier.HoldsAsync(default);
            Now = Now.AddSeconds(seconds);
            return await Carrier.HoldsAsync(default);
        }

        /// <summary>What agy is answered as its turn ends with a reply, its transcript as it is by then.</summary>
        public string Ends()
        {
            var path = Path.Combine(_data, "transcript.jsonl");
            File.WriteAllText(path, Lines(Steps));
            return AgyStopHook.Answer(JsonSerializer.Serialize(new { conversationId = Session, transcriptPath = path, terminationReason = "NO_TOOL_CALL" }), _data, _pane, startsWithin: TimeSpan.FromMilliseconds(300));
        }

        public void Dispose()
        {
            _stop.Cancel();
            Carrier.End();
            try { Directory.Delete(_data, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>The user's message as the step <paramref name="step"/>, sent <paramref name="at"/> seconds after the test's begin.</summary>
    private static object Asks(string text, int step, double at = 0) => new { step_index = step, source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", created_at = T0.AddSeconds(at).ToString("yyyy-MM-ddTHH:mm:ssZ"), content = text };

    private static readonly object[] Parked = [User("go"), Calls("run_command"), Runs(), Reply("PARKED")];

    [Fact]
    public async Task ALeadIsWoken_OnlyAtRestAfterItsOwnReply_WithACommandWaiting()
    {
        using var lead = new Lead(Parked);
        // None waits: it may be on its way up at first, and is missing after that.
        Assert.Equal(WakeReason.Working, await lead.Holds());
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(lead.Looks));
        // One look is due at a time; the one that comes, a little early even, has the next follow.
        lead.Now = T0.AddSeconds(1);
        await lead.Holds();
        Assert.Single(lead.Looks);
        lead.Now = T0.AddSeconds(1.99);
        await lead.Holds();
        Assert.Equal(2, lead.Looks.Count);
        lead.Now = T0;
        Assert.Equal(WakeReason.Working, (await lead.After(10))?.Reason);
        Assert.Equal(AgyStandby.NotWaiting, (await lead.After(10))?.Reason);
        _ = lead.Command();
        Assert.Null(await lead.Holds());
        lead.Steps = [User("go"), Calls("run_command")];
        Assert.Equal(WakeReason.Working, await lead.Holds());
        lead.Steps = [User("go"), Calls("ask_question")];
        Assert.Equal(WakeReason.Blocked, await lead.Holds());
        lead.Steps = [];
        Assert.Equal(WakeReason.TranscriptUnknown, await lead.Holds());
        lead.Session = null;
        Assert.Equal(WakeReason.UnverifiedSession, await lead.Holds());
        // A step that failed is one it may go on from until it rests.
        (lead.Session, lead.Steps, lead.Rests) = (Session, [User("go"), Calls("run_command"), Output("ERROR")], false);
        Assert.Equal(WakeReason.Working, await lead.Holds());
        lead.Rests = true;
        Assert.Equal(WakeReason.LeadError, await lead.Holds());
        lead.Carrier.End();
        Assert.Equal(WakeReason.AttendedOnly, await lead.Holds());
        Assert.Equal(WakeReason.AttendedOnly, (await new AgyStandby(null, () => Task.FromResult<AgySeen?>(null), () => true, _ => { }).HoldsAsync(default))?.Reason);
    }

    /// <summary>Started without IsDaemon, agy goes on reporting work for as long as the command runs.</summary>
    [Fact]
    public async Task ALeadThatReportsWork_IsWoken_WhenItsReplyStands_AndItsCommandWaits()
    {
        using var lead = new Lead(Parked) { Rests = false };
        // With nothing waiting it is missed all the same, whatever agy reports.
        Assert.Equal(WakeReason.Working, (await lead.After(10))?.Reason);
        Assert.Equal(AgyStandby.NotWaiting, (await lead.After(15))?.Reason);
        _ = lead.Command();
        // Its reply has only just come; the command recorded is another, or has ended; or the turn goes on.
        lead.Steps = [.. Parked, User("on"), Reply("PARKED")];
        Assert.Equal(WakeReason.Working, (await lead.After(2))?.Reason);
        Assert.Contains(TimeSpan.FromSeconds(2), lead.Looks);
        Assert.Null(await lead.After(2));
        Assert.Null(await lead.After(7200));
        foreach (var steps in new object[][] { [User("go"), Calls("run_command"), Runs("npm run dev"), Reply("PARKED")], [User("go"), Calls("run_command"), Runs(), Ended("x"), Reply("PARKED")],
            [User("go"), Calls("run_command"), Runs()], [User("go"), Calls("run_command"), Runs(), Reply("PAR", "RUNNING")] })
        {
            lead.Steps = steps;
            Assert.Equal(WakeReason.Working, (await lead.After(60))?.Reason);
        }
        // Another command of its own goes on too: its turn is over all the same.
        lead.Steps = [User("go"), Calls("run_command", "run_command"), Runs("npm run dev", 3), Runs(), Reply("PARKED")];
        Assert.Null(await lead.After(60));
    }

    public static TheoryData<bool, object[]> Stops => new()
    {
        // After Esc, a background command that ends and a compaction each begin a turn, which ends as any.
        { true, [Ended(Wake.Text), Reply("WOKEN")] },
        { true, [Ended("done"), Calls("run_command"), Output(), Reply("ok")] },
        { true, [new { source = "SYSTEM", type = "CHECKPOINT", status = "DONE", content = "summary" }, Reply("ok")] },
        { true, [Ended("done"), Reply("ok"), Ended("done"), Reply("ok")] },
        // Only the user's own message ends it, also when it comes after those.
        { false, [User("on"), Reply("PARKED")] },
        { false, [Ended("done"), Reply("ok"), User("on"), Reply("PARKED")] }
    };

    [Theory]
    [MemberData(nameof(Stops))]
    public async Task AfterAStop_OnlyAMessageOfTheUsers_EndsIt(bool stopped, object[] after)
    {
        using var lead = new Lead([User("go"), Reply("ok")]);
        _ = lead.Command();
        foreach (var stop in new object[][] { [Reply("one", "CANCELED")], [Calls("run_command"), Output("CANCELED")], [Calls("run_command"), new { source = "MODEL", type = "GENERIC", status = "ERROR", content = "The user denied permission." }] })
        {
            // agy keeps a wake back then, the user's click too.
            lead.Steps = [User("go"), Reply("ok")];
            await lead.Holds();
            lead.Now = lead.Now.AddSeconds(1);
            lead.Steps = [User("go"), .. stop];
            Assert.Equal(new WakeHold(WakeReason.Stopped), await lead.Carrier.HoldsAsync(default));
            Assert.Equal(new LeadUser(lead.Now, null), lead.Carrier.User);
            // Once a later turn has ended it would take one. What the user did last says whether it gets any (WakeLedger).
            var seen = lead.Now;
            lead.Now = lead.Now.AddSeconds(1);
            lead.Steps = [User("go"), .. stop, .. after];
            Assert.Null(await lead.Carrier.HoldsAsync(default));
            Assert.Equal(stopped ? new LeadUser(seen, null) : new LeadUser(null, lead.Now), lead.Carrier.User);
        }
        // A step that failed by itself is no stop of the user's.
        lead.Steps = [User("go"), Calls("run_command"), Output("ERROR"), .. after];
        Assert.Null(await lead.Carrier.HoldsAsync(default));
        Assert.NotNull(lead.Carrier.User.WroteAt);
    }

    [Fact]
    public async Task AStop_IsFound_HoweverLongTheTurnThatCameAfterIt()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            object[] rest = [Ended("done"), .. Enumerable.Range(0, 300).Select(_ => Reply(new string('x', 4000))), Reply("ok")];
            await File.WriteAllTextAsync(path, Lines([User("go"), Reply("one", "CANCELED"), .. rest]));
            Assert.True(AgyTurn.Read(path, _ => null).User?.Stopped);
            await File.WriteAllTextAsync(path, Lines([User("go"), Reply("one"), .. rest]));
            Assert.False(AgyTurn.Read(path, _ => null).User?.Stopped);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Esc before a turn has given any text: agy 1.6.4 writes nothing of it, and reports itself at rest a tenth of a second later (recorded December 24, 2026). By its transcript alone the turn would go on for good.
    /// </summary>
    [Fact]
    public async Task ATurnStoppedBeforeItWroteAnything_IsOne_ByTheLeadsOwnReports()
    {
        using var lead = new Lead(User("go"));
        lead.Rests = false;
        Assert.Equal(WakeReason.Working, (await lead.After(60))?.Reason);
        // At rest with no Esc seen: that it was stopped is not certain.
        lead.Rests = true;
        Assert.Equal(WakeReason.Working, (await lead.After(60))?.Reason);
        // The transcript stood still long before the key: what counts is the rest since, and it is looked at again by then.
        lead.StoppedAt = lead.Now;
        lead.Now = lead.Now.AddSeconds(1);
        lead.Looks.Clear();
        Assert.Equal(WakeReason.Working, await lead.Holds());
        Assert.Equal([AgyStandby.Settles - TimeSpan.FromSeconds(1)], lead.Looks);
        lead.Now = lead.Now.AddSeconds(1.9);
        Assert.Equal((WakeReason.Working, 0), (await lead.Holds(), lead.Sheet.Stops.Count));
        lead.Now = lead.Now.AddSeconds(0.1);
        Assert.Equal(new WakeHold(WakeReason.Stopped), await lead.Carrier.HoldsAsync(default));
        // What it wrote before the key and came late has the time begin again.
        lead.Steps = [.. lead.Steps, Calls("run_command")];
        Assert.Equal(WakeReason.Working, await lead.Holds());
        Assert.Equal(WakeReason.Stopped, (await lead.After(3))?.Reason);
        // A turn that ended by itself is over whatever was pressed, and one that asks still asks.
        lead.Steps = Parked;
        Assert.Equal(AgyStandby.NotWaiting, (await lead.After(30))?.Reason);
        lead.Steps = [User("go"), Calls("ask_question")];
        Assert.Equal(WakeReason.Blocked, (await lead.After(30))?.Reason);
    }

    /// <summary>
    /// It holds as every stop does, over a turn that another command's end begins, until the user's next message: for a wake, and for the hook at that turn's end, which would else have the lead
    /// go on and collect. The message ends it for the hook at once, before SicTerm has looked.
    /// </summary>
    [Fact]
    public async Task SuchAStop_HoldsWakeAndHook_UntilTheUsersNextMessage()
    {
        using var lead = new Lead(Asks("go", 4));
        var (wake, now) = (new LeadWake(new WakeLedger()), T0);
        async Task<bool> Stopped()
        {
            foreach (var _ in new[] { 1, 2 })
            {
                lead.Now = now = now.AddSeconds(30);
                await wake.AskAsync(lead.Carrier, default, clock: () => now);
            }
            return wake.Ledger.Stopped(Session);
        }
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.False(await Stopped());
        lead.StoppedAt = now;
        Assert.True(await Stopped());
        Assert.Equal([new(Session, 4)], lead.Stops);
        // Another command's end begins a turn, with the result ready and no waiting command.
        lead.StoppedAt = null;
        lead.Steps = [.. lead.Steps, Ended("done", task: 9), Reply("ok")];
        Assert.Equal(AgyStopHook.Nothing, lead.Ends());
        Assert.True(await Stopped());
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Equal((StandbyWork.Ready, AgyStopHook.Nothing), (lead.Sheet.Work, lead.Ends()));
        // Gone to another conversation and back, it still stands there.
        lead.Session = Other;
        await lead.Holds();
        lead.Session = Session;
        Assert.True(await Stopped());
        Assert.Equal(AgyStopHook.Nothing, lead.Ends());
        lead.Steps = [.. lead.Steps, Asks("on", 7, at: (now - T0).TotalSeconds), Reply("ok")];
        Assert.Contains(AgyStopHook.CollectReason, JsonNode.Parse(lead.Ends())!["reason"]!.GetValue<string>());
        Assert.Equal([new(Session, 4)], lead.Stops);
        Assert.False(await Stopped());
        Assert.Empty(lead.Stops);
    }

    /// <summary>Asks the carrier <paramref name="seconds"/> later, as a scan does. Whether the user's stop stands then where the pane is.</summary>
    private static async Task<bool> Stopped(Lead lead, LeadWake wake, double seconds)
    {
        lead.Now = lead.Now.AddSeconds(seconds);
        await wake.AskAsync(lead.Carrier, default, clock: () => lead.Now);
        return wake.Ledger.Stopped(lead.Session);
    }

    /// <summary>A stop in one conversation and then one in another: back in the first, with nothing written there since, its own still stands, for the wake and for the hook. A message in one ends that one's alone.</summary>
    [Fact]
    public async Task AStopInEachOfTwoConversations_StandsInBoth_UntilAMessageThere()
    {
        object[] first = [Asks("go", 4)], second = [Asks("build", 9, at: 20)];
        using var lead = new Lead(first);
        var wake = new LeadWake(new WakeLedger());
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.False(await Stopped(lead, wake, 1));
        lead.StoppedAt = lead.Now;
        Assert.False(await Stopped(lead, wake, 0));
        Assert.True(await Stopped(lead, wake, 5));
        // Work goes on in the other, until it is stopped too.
        (lead.Session, lead.Steps, lead.StoppedAt) = (Other, second, null);
        Assert.False(await Stopped(lead, wake, 20));
        lead.StoppedAt = lead.Now;
        Assert.False(await Stopped(lead, wake, 0));
        Assert.True(await Stopped(lead, wake, 5));
        Assert.Equal([new(Session, 4), new(Other, 9)], lead.Stops);
        // Back, a turn that a command's end begins changes nothing.
        (lead.Session, lead.Steps, lead.StoppedAt) = (Session, [.. first, Ended("done", task: 9), Reply("ok")], null);
        Assert.True(await Stopped(lead, wake, 20));
        Assert.True(await Stopped(lead, wake, 20));
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Equal((StandbyWork.Ready, AgyStopHook.Nothing), (lead.Sheet.Work, lead.Ends()));
        // The user's message there ends it there alone.
        lead.Steps = [.. lead.Steps, Asks("on", 7, at: 80), Reply("ok")];
        Assert.False(await Stopped(lead, wake, 20));
        Assert.Equal([new(Other, 9)], lead.Stops);
        Assert.Contains(AgyStopHook.CollectReason, lead.Ends());
        (lead.Session, lead.Steps) = (Other, [.. second, Ended("done", task: 9), Reply("ok")]);
        Assert.True(await Stopped(lead, wake, 20));
        Assert.Equal(AgyStopHook.Nothing, lead.Ends());
    }

    /// <summary>A command run in the background ends within the time a stop needs to be certain, and its end begins a turn: the user wrote nothing, so the stop stands, for that turn's hook at once.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATurnThatBeginsByItself_RightAfterAStop_LeavesItStanding(bool lookedAtRest)
    {
        using var lead = new Lead(Asks("go", 4));
        var wake = new LeadWake(new WakeLedger());
        lead.Carrier.Tell(new(true, [], [One]));
        lead.Rests = false;
        Assert.False(await Stopped(lead, wake, 10));
        var stop = lead.Now.AddSeconds(1);
        if (lookedAtRest)
        {
            (lead.Rests, lead.Stop) = (true, new(T0, stop, Begun: false));
            Assert.False(await Stopped(lead, wake, 1.1));
            Assert.Empty(lead.Stops);
        }
        // The turn is reported before or after its first step is written.
        (lead.Rests, lead.Stop) = (false, new(T0, stop, Begun: true));
        Assert.True(await Stopped(lead, wake, 1.5));
        Assert.Equal([new(Session, 4)], lead.Stops);
        lead.Steps = [.. lead.Steps, Ended("done", task: 9), Reply("ok")];
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Equal((StandbyWork.Ready, AgyStopHook.Nothing), (lead.Sheet.Work, lead.Ends()));
        lead.Rests = true;
        Assert.True(await Stopped(lead, wake, 60));
        // The user's message ends it, and that stop does not come back.
        lead.Steps = [.. lead.Steps, Asks("on", 7, at: 80), Reply("ok")];
        Assert.False(await Stopped(lead, wake, 60));
        Assert.Empty(lead.Stops);
        Assert.False(await Stopped(lead, wake, 60));
        Assert.Contains(AgyStopHook.CollectReason, lead.Ends());
    }

    /// <summary>The user's own message begins the turn that soon: nothing is stopped any more, whenever the transcript has the message, and whether a look came between or not.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AMessageRightAfterAStop_EndsIt(bool lookedAtRest, bool writtenBeforeTheReport)
    {
        using var lead = new Lead(Asks("go", 4));
        var wake = new LeadWake(new WakeLedger());
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.False(await Stopped(lead, wake, 10));
        lead.Stop = new(T0, lead.Now.AddSeconds(1), Begun: false);
        var on = Asks("on", 7, at: 12);
        if (writtenBeforeTheReport) lead.Steps = [.. lead.Steps, on];
        if (lookedAtRest) Assert.False(await Stopped(lead, wake, 1.1));
        if (!writtenBeforeTheReport) lead.Steps = [.. lead.Steps, on];
        lead.Stop = lead.Stop.Value with { Begun = true };
        Assert.False(await Stopped(lead, wake, 1.5));
        lead.Steps = [.. lead.Steps, Reply("ok")];
        Assert.False(await Stopped(lead, wake, 60));
        Assert.Empty(lead.Stops);
        Assert.Contains(AgyStopHook.CollectReason, lead.Ends());
    }

    /// <summary>The message of the turn that was stopped is seen only after the key: its date tells it from one sent since.</summary>
    [Fact]
    public async Task TheStoppedTurnsOwnMessage_SeenLate_IsNoNewOne()
    {
        using var lead = new Lead(Asks("go", 4), Reply("ok"));
        var wake = new LeadWake(new WakeLedger());
        Assert.False(await Stopped(lead, wake, 10));
        lead.Steps = [.. lead.Steps, Asks("more", 7, at: 11)];
        lead.Stop = new(T0.AddSeconds(11), T0.AddSeconds(13), Begun: false);
        Assert.False(await Stopped(lead, wake, 3.1));
        lead.Stop = lead.Stop.Value with { Begun = true };
        Assert.True(await Stopped(lead, wake, 1));
        Assert.Equal([new(Session, 7)], lead.Stops);
    }

    /// <summary>The pane goes to another conversation before the stop is certain: it is kept where it was, and is none where the pane is now.</summary>
    [Fact]
    public async Task AConversationLeftRightAfterAStop_KeepsIt()
    {
        object[] first = [Asks("go", 4)];
        using var lead = new Lead(first);
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 10);
        lead.StoppedAt = lead.Now;
        Assert.False(await Stopped(lead, wake, 0.1));
        (lead.Session, lead.Steps) = (Other, []);
        Assert.False(await Stopped(lead, wake, 1));
        Assert.Equal([new(Session, 4)], lead.Stops);
        (lead.Session, lead.Steps, lead.StoppedAt) = (Session, first, null);
        Assert.True(await Stopped(lead, wake, 20));
    }

    /// <summary>The pane goes to a conversation whose own last turn has no end in its transcript, and rests there: the key was pressed in the first, whether or not that was looked at since, and stops nothing here.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStop_IsOfTheConversationTheKeyWasPressedIn_NotOfTheOneThePaneWentTo(bool lookedAtRest)
    {
        object[] first = [Asks("go", 4, at: 60)], second = [Asks("build", 9)];
        using var lead = new Lead(first);
        lead.Now = T0.AddSeconds(60);
        var wake = new LeadWake(new WakeLedger());
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.False(await Stopped(lead, wake, 1));
        lead.Stop = new(T0.AddSeconds(60), T0.AddSeconds(70), Begun: false);
        lead.Now = T0.AddSeconds(70);
        if (lookedAtRest) Assert.False(await Stopped(lead, wake, 0.1));
        (lead.Session, lead.Steps) = (Other, second);
        foreach (var seconds in new[] { 1, 4, 60 })
        {
            Assert.False(await Stopped(lead, wake, seconds));
            Assert.Equal(WakeReason.Working, await lead.Holds());
            Assert.Equal([new(Session, 4)], lead.Stops);
        }
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Contains(AgyStopHook.CollectReason, lead.Ends());
        (lead.Session, lead.Steps) = (Session, first);
        Assert.True(await Stopped(lead, wake, 1));
        Assert.Equal(AgyStopHook.Nothing, lead.Ends());
    }

    /// <summary>The other conversation's last message came right before the turn that was stopped began: where that turn was seen at work counts, not that message's date.</summary>
    [Theory]
    [InlineData(2, true)]
    [InlineData(4, true)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    public async Task AStop_IsWhereTheTurnWasSeenAtWork_HoweverNewTheOthersMessage(int sent, bool open)
    {
        object[] first = [Asks("go", 4, at: 5)], second = open ? [Asks("build", 9, at: sent)] : [Asks("build", 9, at: sent), Reply("built")];
        using var lead = new Lead(first);
        lead.Now = T0.AddSeconds(8);
        var wake = new LeadWake(new WakeLedger());
        Assert.False(await Stopped(lead, wake, 1));
        lead.Stop = new(T0.AddSeconds(5), T0.AddSeconds(10), Begun: false);
        (lead.Session, lead.Steps) = (Other, second);
        foreach (var seconds in new[] { 1.1, 4, 60 })
        {
            Assert.False(await Stopped(lead, wake, seconds));
            Assert.Equal([new(Session, 4)], lead.Stops);
        }
        (lead.Session, lead.Steps) = (Session, first);
        Assert.True(await Stopped(lead, wake, 1));
    }

    /// <summary>A conversation stopped before goes on looking open. Seen so once more as the first turn of the next one begins, whose transcript is not there yet, it is not where that turn is stopped.</summary>
    /// <param name="late">The first look after the key still sees the last conversation, as it was.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStopInTheNextConversation_IsNotTakenForOneMoreInTheLast(bool late)
    {
        using var lead = new Lead(Asks("go", 4));
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 1);
        lead.StoppedAt = lead.Now;
        await Stopped(lead, wake, 0);
        Assert.True(await Stopped(lead, wake, 5));
        lead.Stop = lead.Stop!.Value with { Begun = true };
        await Stopped(lead, wake, 14);
        lead.Stop = new(T0.AddSeconds(20), T0.AddSeconds(23), Begun: false);
        lead.Now = T0.AddSeconds(23);
        if (late)
        {
            await Stopped(lead, wake, 0.1);
            Assert.Equal(TimeSpan.FromSeconds(1), lead.Looks[^1]);
        }
        (lead.Session, lead.Steps) = (Other, [Asks("build", 9, at: 19)]);
        Assert.False(await Stopped(lead, wake, 0.3));
        Assert.True(await Stopped(lead, wake, 5));
        Assert.Equal([new(Session, 4), new(Other, 9)], lead.Stops);
    }

    /// <summary>The message of the turn that was stopped is not in the transcript yet as that turn begins, and the first look after the key cannot read it: the next one tells, though a turn has begun by itself.</summary>
    /// <param name="first">What the first look after the key sees: the message, nothing, a record half written, or the turn before as it was.</param>
    [Theory]
    [InlineData("message")]
    [InlineData("nothing")]
    [InlineData("half")]
    [InlineData("before")]
    public async Task AStopWhoseMessageShowsLate_StandsAfterALookWithoutIt(string first)
    {
        object[] before = [Asks("go", 4), Reply("ok")];
        using var lead = new Lead(before);
        var wake = new LeadWake(new WakeLedger());
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.False(await Stopped(lead, wake, 10));
        lead.Stop = new(T0.AddSeconds(10), T0.AddSeconds(13), Begun: false);
        object[] more = [.. before, Asks("more", 7, at: 10)];
        (lead.Torn, lead.Steps) = (first == "half", first == "message" ? more : first == "nothing" ? [] : before);
        Assert.False(await Stopped(lead, wake, 3.1));
        Assert.Empty(lead.Stops);
        if (first != "message") Assert.Equal(TimeSpan.FromSeconds(1), lead.Looks[^1]);
        (lead.Torn, lead.Steps, lead.Rests, lead.Stop) = (false, [.. more, Ended("done", task: 9)], false, lead.Stop.Value with { Begun = true });
        Assert.True(await Stopped(lead, wake, 0.5));
        Assert.Equal([new(Session, 7)], lead.Stops);
        lead.Steps = [.. lead.Steps, Reply("ok")];
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Equal((StandbyWork.Ready, AgyStopHook.Nothing), (lead.Sheet.Work, lead.Ends()));
        // The user's next message ends it as ever.
        lead.Steps = [.. lead.Steps, Asks("on", 12, at: 20), Reply("ok")];
        Assert.False(await Stopped(lead, wake, 10));
        Assert.Empty(lead.Stops);
    }

    /// <summary>Nothing of the turn that was stopped ever shows: it is looked for every second for a minute, and then no more. Nothing is stopped by it, in a conversation the pane goes to meanwhile either.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AStopWhoseTurnNeverShows_IsLookedForOnlySoLong(bool stoppedBefore, bool goesOn)
    {
        using var lead = new Lead(stoppedBefore ? [Asks("go", 4)] : [Asks("go", 4), Reply("ok")]);
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 1);
        if (stoppedBefore)
        {
            lead.StoppedAt = lead.Now;
            await Stopped(lead, wake, 0);
            Assert.True(await Stopped(lead, wake, 5));
        }
        StandbyStop[] stops = stoppedBefore ? [new(Session, 4)] : [];
        lead.Stop = new(T0.AddSeconds(100), T0.AddSeconds(103), Begun: false);
        lead.Now = T0.AddSeconds(103);
        lead.Looks.Clear();
        for (var second = 0; second < 60; second++)
        {
            Assert.Equal(stoppedBefore && lead.Session == Session, await Stopped(lead, wake, second == 0 ? 0.1 : 1));
            Assert.Equal((second + 1, TimeSpan.FromSeconds(1)), (lead.Looks.Count(look => look == TimeSpan.FromSeconds(1)), lead.Looks[^1]));
            Assert.Equal(stops, lead.Stops);
            // One whose own last turn is long over, though it looks open.
            if (goesOn && second == 1) (lead.Session, lead.Steps) = (Other, [Asks("build", 9, at: 50)]);
        }
        await Stopped(lead, wake, 1);
        lead.Looks.Clear();
        await Stopped(lead, wake, 1);
        Assert.DoesNotContain(TimeSpan.FromSeconds(1), lead.Looks);
        // Too late to count.
        (lead.Session, lead.Steps) = (Other, [Asks("build", 9, at: 100)]);
        Assert.False(await Stopped(lead, wake, 1));
        Assert.False(await Stopped(lead, wake, 5));
        Assert.Equal(stops, lead.Stops);
    }

    /// <summary>What shows a minute after the stop or later is too late to be told from another turn, whether the look before read the transcript or not.</summary>
    [Theory]
    [InlineData(60.1, false)]
    [InlineData(60, false)]
    [InlineData(3600, true)]
    [InlineData(3600, false)]
    public async Task ATurnThatShowsTooLate_IsNotTheOneStopped(double after, bool unreadAtTheEnd)
    {
        using var lead = new Lead(Asks("go", 4), Reply("ok"));
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 1);
        lead.Stop = new(T0.AddSeconds(100), T0.AddSeconds(103), Begun: false);
        lead.Now = T0.AddSeconds(103);
        await Stopped(lead, wake, 0.1);
        if (after > 61)
        {
            lead.Torn = unreadAtTheEnd;
            await Stopped(lead, wake, 59.9);
            lead.Looks.Clear();
            await Stopped(lead, wake, 1);
            Assert.Empty(lead.Looks);
        }
        (lead.Torn, lead.Session, lead.Steps, lead.Now) = (false, Other, [Asks("build", 9, at: 100)], T0.AddSeconds(103 + after));
        Assert.False(await Stopped(lead, wake, 0));
        Assert.False(await Stopped(lead, wake, 5));
        lead.Stop = lead.Stop.Value with { Begun = true };
        Assert.False(await Stopped(lead, wake, 5));
        Assert.Empty(lead.Stops);
    }

    /// <summary>A turn that was seen at work before the key needs nothing more to show: its stop stands however late the first look comes, as after the PC slept.</summary>
    [Fact]
    public async Task AStopOfATurnSeenAtWork_StandsHoweverLateTheFirstLook()
    {
        using var lead = new Lead(Asks("go", 4));
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 1);
        lead.Stop = new(T0, T0.AddSeconds(2), Begun: true);
        Assert.True(await Stopped(lead, wake, 3600));
        Assert.Equal([new(Session, 4)], lead.Stops);
    }

    /// <summary>The turn before was over only just before the next began, and is all that shows at first, with its end or without: its message is as new as that of the turn that was stopped, but that turn is still to be found.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task TheTurnRightBefore_IsNotTakenForTheOneStopped(bool seenBefore, bool openAtFirst)
    {
        object[] open = [Asks("go", 4, at: 4)], over = [.. open, Reply("ok")];
        using var lead = new Lead(over);
        var wake = new LeadWake(new WakeLedger());
        lead.Now = T0.AddSeconds(7);
        lead.Carrier.Tell(new(true, [], [One]));
        if (!seenBefore) lead.Session = null;
        await Stopped(lead, wake, 0.1);
        lead.Session = Session;
        lead.Stop = new(T0.AddSeconds(7), T0.AddSeconds(10), Begun: false);
        lead.Now = T0.AddSeconds(10);
        if (openAtFirst)
        {
            lead.Steps = open;
            Assert.False(await Stopped(lead, wake, 0.1));
        }
        lead.Steps = over;
        lead.Looks.Clear();
        Assert.False(await Stopped(lead, wake, 0.5));
        Assert.Equal([TimeSpan.FromSeconds(1)], lead.Looks);
        Assert.Empty(lead.Stops);
        (lead.Steps, lead.Stop, lead.Rests) = ([.. over, Asks("more", 7, at: 7), Ended("done", task: 9, at: 11)], lead.Stop.Value with { Begun = true }, false);
        Assert.True(await Stopped(lead, wake, 1));
        Assert.Equal([new(Session, 7)], lead.Stops);
        lead.Steps = [.. lead.Steps, Reply("ok")];
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Equal((StandbyWork.Ready, AgyStopHook.Nothing), (lead.Sheet.Work, lead.Ends()));
    }

    /// <summary>The turn ended with its reply after all, and another began by itself after the key: that one is not stopped, whether its first step shows before the lead reports work, after it, or together with the reply.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ATurnThatBeganAfterTheKey_IsNotTheOneStopped(bool replyShows, bool beforeTheReport)
    {
        object[] over = [Asks("go", 4), Reply("ok")];
        using var lead = new Lead(over[0]);
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 10);
        lead.Stop = new(T0, lead.Now, Begun: false);
        await Stopped(lead, wake, 0.1);
        if (replyShows)
        {
            lead.Steps = over;
            await Stopped(lead, wake, 0.5);
        }
        lead.Steps = [.. over, Ended("done", task: 9, at: 12)];
        lead.Now = T0.AddSeconds(12);
        if (beforeTheReport) Assert.False(await Stopped(lead, wake, 0.1));
        (lead.Stop, lead.Rests) = (lead.Stop.Value with { Begun = true }, false);
        Assert.False(await Stopped(lead, wake, 0.5));
        Assert.False(await Stopped(lead, wake, 5));
        Assert.Empty(lead.Stops);
    }

    /// <summary>A turn that began by itself is stopped, and was not seen at work: it is known by its own beginning, however old the user's message is.</summary>
    [Fact]
    public async Task ATurnThatBeganByItself_IsStoppedToo()
    {
        object[] before = [Asks("go", 4), Reply("ok")];
        using var lead = new Lead(before);
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 50);
        lead.Stop = new(T0.AddSeconds(50), T0.AddSeconds(53), Begun: false);
        lead.Now = T0.AddSeconds(53);
        Assert.False(await Stopped(lead, wake, 0.1));
        (lead.Steps, lead.Stop) = ([.. before, Ended("one", task: 8, at: 50), Ended("two", task: 9, at: 54)], lead.Stop.Value with { Begun = true });
        Assert.True(await Stopped(lead, wake, 1));
        Assert.Equal([new(Session, 4)], lead.Stops);
    }

    /// <summary>The pane was left at once, with the stopped turn's message not in the transcript yet. Back there it shows, and ends nothing, for the hook too; the next one does.</summary>
    [Fact]
    public async Task TheStoppedTurnsOwnMessage_ShownOnceTheStopIsKept_DoesNotEndIt()
    {
        object[] first = [Asks("go", 4, at: 4)];
        using var lead = new Lead(first);
        var wake = new LeadWake(new WakeLedger());
        lead.Now = T0.AddSeconds(7);
        await Stopped(lead, wake, 0.1);
        lead.Stop = new(T0.AddSeconds(7), T0.AddSeconds(10), Begun: false);
        (lead.Session, lead.Steps, lead.Now) = (Other, [], T0.AddSeconds(11));
        Assert.False(await Stopped(lead, wake, 0));
        Assert.Equal([new(Session, 4)], lead.Stops);
        (lead.Session, lead.Steps) = (Session, [.. first, Reply("ok"), Asks("more", 7, at: 7)]);
        Assert.True(await Stopped(lead, wake, 5));
        Assert.Equal([new(Session, 7)], lead.Stops);
        lead.Steps = [.. lead.Steps, Asks("on", 9, at: 18)];
        Assert.False(await Stopped(lead, wake, 5));
        Assert.Empty(lead.Stops);
    }

    /// <summary>
    /// The same, and then the next conversation begins, with the last one all that shows at first: where that one's transcript ends with the late message is no work, and both keep their stops.
    /// </summary>
    /// <param name="torn">The message is first seen with a record after it half written.</param>
    /// <param name="asTheNextBegins">It is first seen as the next one's turn begins.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AStopWithItsMessageShownLate_AndOneInTheNextConversation_BothStand(bool torn, bool asTheNextBegins)
    {
        object[] first = [Asks("go", 4, at: 4)], more = [.. first, Reply("ok"), Asks("more", 7, at: 7)];
        using var lead = new Lead(first);
        var wake = new LeadWake(new WakeLedger());
        lead.Now = T0.AddSeconds(7);
        await Stopped(lead, wake, 0.1);
        lead.Stop = new(T0.AddSeconds(7), T0.AddSeconds(10), Begun: false);
        (lead.Session, lead.Steps, lead.Now) = (Other, [], T0.AddSeconds(11));
        await Stopped(lead, wake, 0);
        (lead.Session, lead.Steps, lead.Torn) = (Session, more, torn);
        if (!asTheNextBegins) Assert.True(await Stopped(lead, wake, 5));
        (lead.Torn, lead.Now) = (false, T0.AddSeconds(20));
        if (torn) lead.Steps = [.. more, Calls("run_command")];
        // At work in the next one, which does not show yet, and stopped there.
        lead.Stop = lead.Stop.Value with { Begun = true };
        Assert.True(await Stopped(lead, wake, 0.1));
        lead.Stop = new(T0.AddSeconds(20), T0.AddSeconds(23), Begun: false);
        (lead.Session, lead.Steps, lead.Now) = (Other, [Asks("build", 9, at: 20)], T0.AddSeconds(23));
        Assert.False(await Stopped(lead, wake, 0.1));
        Assert.True(await Stopped(lead, wake, 5));
        Assert.Equal([new(Session, 7), new(Other, 9)], lead.Stops);
    }

    /// <summary>The stopped turn's own message shows only as the next turn, which began by itself, ends: the hook at that end knows the stop still, though SicTerm has not looked since. The user's next message is one.</summary>
    [Fact]
    public async Task TheHook_KnowsAStop_WhoseMessageShowsBeforeTheNextLook()
    {
        object[] first = [Asks("go", 4, at: 4)];
        using var lead = new Lead(first);
        var wake = new LeadWake(new WakeLedger());
        lead.Carrier.Tell(new(true, [], [One]));
        lead.Now = T0.AddSeconds(7);
        await Stopped(lead, wake, 0.1);
        lead.Stop = new(T0.AddSeconds(7), T0.AddSeconds(10), Begun: true);
        lead.Now = T0.AddSeconds(11);
        Assert.True(await Stopped(lead, wake, 0));
        Assert.Equal([new(Session, 4, T0.AddSeconds(10))], lead.Sheet.Stops);
        lead.Carrier.Tell(new(true, [], [One]));
        lead.Steps = [.. first, Reply("ok"), Asks("more", 7, at: 7), Ended("done", task: 9, at: 11), Reply("ok")];
        Assert.Equal((StandbyWork.Ready, AgyStopHook.Nothing), (lead.Sheet.Work, lead.Ends()));
        lead.Steps = [.. lead.Steps, Asks("on", 12, at: 15), Reply("ok")];
        Assert.Contains(AgyStopHook.CollectReason, lead.Ends());
        Assert.Equal([new(Session, 4)], lead.Stops);
    }

    /// <summary>The key was pressed in the next conversation as well before a look came: both stand.</summary>
    [Fact]
    public async Task ASecondStop_BeforeTheNextLook_LeavesTheFirst()
    {
        using var lead = new Lead(Asks("go", 4));
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 10);
        lead.Stop = new(T0, T0.AddSeconds(10), Begun: false);
        await Stopped(lead, wake, 0.1);
        (lead.Session, lead.Steps, lead.Stop, lead.Now) = (Other, [Asks("build", 9, at: 12)], new(T0.AddSeconds(12), T0.AddSeconds(14), Begun: false), T0.AddSeconds(14));
        Assert.False(await Stopped(lead, wake, 0.1));
        Assert.Equal([new(Session, 4)], lead.Stops);
        Assert.True(await Stopped(lead, wake, 5));
        Assert.Equal([new(Session, 4), new(Other, 9)], lead.Stops);
    }

    /// <summary>The turn that was stopped was never seen where it was, only one before it, in another conversation. The message that began it tells where it was; without one it stays unknown, and is nowhere.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopInATurnNeverSeen_IsWhereItsMessageStands(bool sentThere)
    {
        using var lead = new Lead(Asks("go", 4));
        var wake = new LeadWake(new WakeLedger());
        Assert.False(await Stopped(lead, wake, 1));
        lead.Stop = new(T0.AddSeconds(100), T0.AddSeconds(105), Begun: false);
        (lead.Session, lead.Steps, lead.Now) = (Other, [Asks("build", 9, at: sentThere ? 99 : 50)], T0.AddSeconds(105));
        Assert.False(await Stopped(lead, wake, 0.1));
        Assert.Equal(sentThere, await Stopped(lead, wake, 5));
        Assert.Equal(sentThere ? [new(Other, 9)] : [], lead.Stops);
    }

    /// <summary>The transcript cannot be read whole for a moment, right after the key or as the next turn begins: what was seen before it still counts, and a message of the user's still ends the stop.</summary>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task ATranscriptHalfWritten_RightAfterAStop_TakesNothingAway(bool atRest, bool torn, bool asItBegins)
    {
        object[] steps = [Asks("go", 4)];
        using var lead = new Lead(steps);
        var wake = new LeadWake(new WakeLedger());
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.False(await Stopped(lead, wake, 10));
        // A record half written at its end, or nothing to be read at all.
        void Unread(bool now) => (lead.Torn, lead.Steps) = (now && torn, now && !torn ? [] : steps);
        lead.Stop = new(T0, lead.Now, Begun: false);
        if (atRest)
        {
            Unread(true);
            Assert.False(await Stopped(lead, wake, 0.1));
            Assert.Equal(TimeSpan.FromSeconds(1), lead.Looks[^1]);
        }
        Unread(!atRest || asItBegins);
        (lead.Rests, lead.Stop) = (false, lead.Stop.Value with { Begun = true });
        Assert.True(await Stopped(lead, wake, 0.5));
        Assert.Equal([new(Session, 4)], lead.Stops);
        Unread(false);
        lead.Steps = [.. steps, Ended("done", task: 9), Reply("ok")];
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Equal((StandbyWork.Ready, AgyStopHook.Nothing), (lead.Sheet.Work, lead.Ends()));
        Assert.True(await Stopped(lead, wake, 5));
        lead.Steps = [.. lead.Steps, Asks("on", 7, at: 20), Reply("ok")];
        Assert.False(await Stopped(lead, wake, 5));
        Assert.Empty(lead.Stops);
    }

    /// <summary>A stop in one conversation, then a turn in another that ends by itself: back in the first it is stopped from the first look on, and the note asks for a message at once.</summary>
    [Fact]
    public async Task BackWhereATurnWasStopped_AfterOneThatEndedElsewhere_TheLeadIsStoppedAtOnce()
    {
        object[] first = [Asks("go", 4)];
        using var lead = new Lead(first);
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 1);
        lead.StoppedAt = lead.Now;
        await Stopped(lead, wake, 0);
        Assert.True(await Stopped(lead, wake, 5));
        (lead.Session, lead.Steps, lead.Rests, lead.Stop) = (Other, [Asks("build", 9, at: 20)], false, lead.Stop!.Value with { Begun = true });
        Assert.False(await Stopped(lead, wake, 20));
        (lead.Steps, lead.Rests) = ([.. lead.Steps, Reply("built")], true);
        Assert.False(await Stopped(lead, wake, 20));
        (lead.Session, lead.Steps) = (Session, first);
        lead.Now = lead.Now.AddSeconds(1);
        var hold = await wake.AskAsync(lead.Carrier, default, clock: () => lead.Now);
        Assert.Equal(new WakeHold(WakeReason.Stopped), hold);
        var facts = new WakeFacts
        {
            DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true, Budget = WakeBudget.Ok,
            Ready = new Dictionary<WakeKey, bool> { [One] = false }, Stopped = wake.Ledger.Stopped(Session), Carrier = hold
        };
        Assert.Equal("Sub-agent result ready. Send the lead a message to continue.", HeldNotice.Of(wake, facts, TimeSpan.FromSeconds(75), lead.Now).Text);
        // A turn that begins there is one at work.
        lead.Rests = false;
        Assert.Equal(WakeReason.Working, await lead.Holds());
    }

    /// <summary>A turn that ended with its reply after all, written late, was not stopped, whatever begins next. Nor is a stop looked at for the first time in a later turn taken for one.</summary>
    [Fact]
    public async Task WhatIsNotCertain_IsNoStop()
    {
        using var lead = new Lead(Asks("go", 4));
        var wake = new LeadWake(new WakeLedger());
        await Stopped(lead, wake, 10);
        lead.Stop = new(T0, lead.Now, Begun: false);
        await Stopped(lead, wake, 0.1);
        lead.Steps = [.. lead.Steps, Reply("ok")];
        await Stopped(lead, wake, 1);
        (lead.Stop, lead.Steps) = (lead.Stop!.Value with { Begun = true }, [.. lead.Steps, Ended("done", task: 9, at: 12)]);
        Assert.False(await Stopped(lead, wake, 1));
        Assert.Empty(lead.Stops);
        using var late = new Lead(Asks("go", 4)) { Stop = new(T0, T0, Begun: true) };
        Assert.False(await Stopped(late, new(new()), 10));
        Assert.Empty(late.Sheet.Stops);
    }

    [Fact]
    public async Task TheStops_AreKept_ForSoManyConversations()
    {
        using var lead = new Lead();
        var conversations = Enumerable.Range(0, StandbySheet.MostStops + 3).Select(_ => Guid.NewGuid().ToString()).ToList();
        foreach (var conversation in conversations)
        {
            (lead.Session, lead.Steps, lead.StoppedAt) = (conversation, [Asks("go", 4)], null);
            await lead.Holds();
            lead.StoppedAt = lead.Now;
            Assert.Equal(WakeReason.Stopped, (await lead.After(5))?.Reason);
        }
        Assert.Equal(conversations.TakeLast(StandbySheet.MostStops), lead.Sheet.Stops.Select(stop => stop.Conversation));
    }

    /// <summary>A turn that failed, its agent reporting the failure and not rest: the user is asked for a message, as only that has it go on.</summary>
    [Fact]
    public async Task AFailedTurn_ReportedAsAnError_AsksForAMessage()
    {
        using var lead = new Lead(User("go"), Reply("", "ERROR"));
        lead.Rests = false;
        foreach (var steps in new object[][] { lead.Steps, [User("go")] })
        {
            lead.Steps = steps;
            var facts = new WakeFacts
            {
                DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true, Budget = WakeBudget.Ok,
                Ready = new Dictionary<WakeKey, bool> { [One] = false }, Failed = true, Carrier = await lead.After(60)
            };
            var notice = HeldNotice.Of(new LeadWake(new WakeLedger()), facts, TimeSpan.FromSeconds(75), T0);
            Assert.Equal(("Sub-agent result ready. Send the lead a message to continue.", WakeReason.Words(WakeReason.LeadError), "Show lead", null), (notice.Text, notice.Reason, notice.Button, notice.PaneButton));
        }
    }

    /// <summary>The reports as agy 1.6.4 gave them, with their times: what they say of a stop.</summary>
    [Fact]
    public void AnEsc_IsAStop_OnlyWhereTheAgentGoesFromWorkStraightToRest()
    {
        var (stop, escape, now) = (new EscapeStop(), (DateTimeOffset?)null, T0);
        bool After(double seconds, ProgramState state) { stop.Reported(state, escape, now = now.AddSeconds(seconds)); return stop.StoppedAt is not null; }
        void Esc(double seconds) => escape = now = now.AddSeconds(seconds);
        Assert.False(After(0, ProgramState.Idle));
        Assert.False(After(2, ProgramState.Working));
        Esc(0.92);
        Assert.Null(stop.StoppedAt);
        Assert.True(After(0.15, ProgramState.Idle));
        // Said again it is no news, and the next turn ends it.
        var rested = stop.StoppedAt;
        Assert.True(After(9, ProgramState.Idle));
        Assert.Equal(rested, stop.StoppedAt);
        Assert.False(After(1, ProgramState.Working));
        // It is still known as the last, for as long as no other is, however that turn ends.
        Assert.Equal(new EscapeStopped(T0.AddSeconds(2), rested!.Value, Begun: true), stop.Last);
        // Esc on a menu: the report stays at work, and the turn ends by itself.
        Esc(2.7);
        Assert.False(After(1, ProgramState.Working));
        Assert.False(After(0.5, ProgramState.Done));
        Assert.False(After(0.1, ProgramState.Idle));
        Assert.Equal(new EscapeStopped(T0.AddSeconds(2), rested.Value, Begun: true), stop.Last);
        // Long after that key, for another reason.
        After(1, ProgramState.Working);
        Esc(1);
        Assert.False(After(5, ProgramState.Idle));
        // At rest already, and a prompt given up.
        Esc(1);
        Assert.False(After(0.1, ProgramState.Idle));
        After(1, ProgramState.Blocked);
        Esc(1);
        Assert.True(After(0.1, ProgramState.Idle));
        Assert.NotEqual(rested, stop.Last?.At);
        // No work begun: that turn failed.
        Assert.False(After(1, ProgramState.Error));
        Assert.Null(stop.Last);
        // No key at all.
        (stop, escape) = (new(), null);
        After(1, ProgramState.Working);
        Assert.False(After(1, ProgramState.Idle));
    }

    /// <summary>A click ends a stop once, by the end of the waiting command it ended. Its words may come up again in another command's output.</summary>
    [Fact]
    public void AClickQuotedLater_IsNoClick()
    {
        var wake = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        var click = wake.Text;
        bool Stopped(params object[] steps) => Turn([wake], [User("go"), Calls("run_command"), Runs(), Reply("one", "CANCELED"), .. steps]).User is { Stopped: true };
        Assert.False(Stopped(Ended(click), Reply("ok")));
        // In the words of before, too.
        Assert.False(Stopped(Ended(click.Replace(WakeMessage.Clicked, WakeMessage.ClickedBefore)), Reply("ok")));
        Assert.True(Stopped(Ended(click), Reply("two", "CANCELED"), Ended(click), Reply("ok")));
        // The first time too, from a command that is not the waiting one.
        Assert.True(Stopped(Ended(click, task: 9), Reply("ok")));
    }

    /// <summary>
    /// A click of before a later stop, its words quoted after it, where the step they first came in lies before the part of the transcript that is read: nothing in the part tells that it is a second time, and it
    /// undoes no stop. One made after the stop does.
    /// </summary>
    [Theory]
    [InlineData(300)]
    [InlineData(1)]
    public void AClickQuotedLater_IsNoClick_WhereItFirstCameBeforeThePartRead(int fillers)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        var (old, next) = (new WakeMessage(WakeMessage.NewId(), Pressed: true), new WakeMessage(WakeMessage.NewId(), Pressed: true));
        AgyTurn After(params object[] steps)
        {
            File.WriteAllText(path, Lines([User("go"), Reply("one", "CANCELED"), Ended(old.Text), Reply("ok", at: 10), .. steps]));
            return AgyTurn.Read(path, Issued((old, 8), (next, 25)));
        }
        try
        {
            Assert.True(After().User is { Stopped: false });
            object[] later = [.. Enumerable.Range(0, fillers).Select(_ => Reply(new string('x', 4000), at: 11)), Asks("on", 9, at: 15), Reply("two", "CANCELED", at: 20)];
            // Soon enough after the click to have been its own coming: the stop since is what tells.
            Assert.True(After([.. later, Ended(old.Text, task: 9, at: 24), Reply("ok", at: 25)]).User is { Stopped: true });
            Assert.True(After([.. later, Ended(old.Text + "\n" + next.Text, task: 9, at: 26), Reply("ok", at: 27)]) is { User.Stopped: false } turn && turn.Woken == next.Id);
        }
        finally { File.Delete(path); }
    }

    /// <summary>Nor does one say that the user wrote: SicTerm's own word of a stop, which the transcript leaves out, goes by the step in which they last did.</summary>
    [Fact]
    public void AClickQuotedLater_IsNoWordOfTheUsers()
    {
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        AgyTurn Part(double at, params object[] before) => AgyTurn.Of(Encoding.UTF8.GetBytes("cut\n" + Lines([.. before, Ended(click.Text, at: at), Reply("ok", at: at)])), out _, 1000, Issued((click, 8)));
        // After a message of the user's that came after the click.
        Assert.Equal(7, Part(20, Asks("on", 7, at: 12)).Asked);
        Assert.Equal(T0.AddSeconds(12), Part(20, Asks("on", 7, at: 12)).AskedAt);
        // With nothing of the user's in the part, only the time it comes at tells.
        Assert.True(Part(9).User is { Stopped: false });
        Assert.Null(Part(8 + AgyTurn.ComesWithin.TotalSeconds + 1).User);
        // Before the click was made, it is none either.
        Assert.Null(Part(6).User);
    }

    /// <summary>What has no date cannot be told to come before the click, and a step with one ahead of it does not lend it its own: by that one, the click would come after.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClickAfterAStopWithNoDate_UndoesNothing(bool datedBefore)
    {
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        AgyTurn After(params object[] last) => AgyTurn.Of(Encoding.UTF8.GetBytes("cut\n" + Lines([.. datedBefore ? new[] { Reply("before", at: 2) } : [], .. last, Ended(click.Text), Reply("ok")])), out _, 1000, Issued((click, 8)));
        Assert.True(After(new { source = "MODEL", type = "PLANNER_RESPONSE", status = "CANCELED", content = "one" }).User is { Stopped: true });
        Assert.True(After(Output("CANCELED")).User is { Stopped: true });
        Assert.True(After(new { source = "MODEL", type = "GENERIC", status = "ERROR", content = "user denied permission" }).User is { Stopped: true });
        // Nor does it take the place of the user's own message.
        Assert.Equal(7, After(new { step_index = 7, source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", content = "on" }).Asked);
        // With a date of its own, a stop before the click is undone by it.
        Assert.True(After(Reply("one", "CANCELED")).User is { Stopped: false });
    }

    /// <summary>The words of a click are no secret, and any command can print them: with an id SicTerm never sent they undo no stop, whether or not the start of a waiting command is in the part read.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClickThatWasNeverSent_IsPassedOver(bool startSeen)
    {
        var (sent, forged) = (new WakeMessage(WakeMessage.NewId(), Pressed: true), new WakeMessage(WakeMessage.NewId(), Pressed: true));
        object[] stopped = [User("go"), .. startSeen ? new[] { Calls("run_command"), Runs() } : [], Reply("one", "CANCELED")];
        foreach (var words in new[] { forged.Text, forged.Text.Replace(WakeMessage.Clicked, WakeMessage.ClickedBefore) })
        {
            var turn = Turn([sent], [.. stopped, Ended(words), Reply("ok")]);
            Assert.True(turn.User is { Stopped: true });
            Assert.Null(turn.Woken);
        }
        // Nor does one stand in the way of the real one, before it in the same message or in one of its own.
        foreach (var steps in new object[][] { [Ended(forged.Text + "\n" + sent.Text)], [Ended(sent.Text), Ended(forged.Text)] })
        {
            var turn = Turn([sent], [.. stopped, .. steps, Reply("ok")]);
            Assert.True(turn.User is { Stopped: false });
            Assert.Equal(sent.Id, turn.Woken);
        }
        // Where none was ever sent, none counts.
        Assert.True(Turn([.. stopped, Ended(sent.Text), Reply("ok")]).User is { Stopped: true });
    }

    /// <summary>From the click to the transcript, on real files: known by the conversation it went to, in any case of its id, and still after the pane was started again.</summary>
    [Fact]
    public async Task AClickThatWasSent_IsKnown_InItsConversationAlone_AndAfterTheLaunch()
    {
        using var lead = new Lead(Parked);
        var command = lead.Command();
        Assert.Null(await lead.Holds());
        var (pressed, byItself) = (new WakeMessage(WakeMessage.NewId(), Pressed: true), new WakeMessage(WakeMessage.NewId()));
        bool Known(WakeMessage wake, string conversation = Session) => IssuedWakes.In(lead.Data, conversation)(wake.Id) is not null;
        Assert.False(Known(pressed));
        var (sent, became) = Send(lead, pressed);
        Assert.Equal(pressed.Text, (await command.WaitAsync(TimeSpan.FromSeconds(15))).Words);
        Assert.True(Known(pressed) && Known(pressed, Session.ToUpperInvariant()));
        Assert.False(Known(pressed, Other) || Known(byItself));
        lead.Steps = [.. Parked, Ended(pressed.Text)];
        Assert.Null(await sent.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal([WakeState.Taken], became);
        // Its end takes the pane's own files along, and a new launch clears what was left.
        lead.Carrier.End();
        using (new StandbyHost(lead.Data, Guid.NewGuid().ToString("N"))) Assert.True(Known(pressed));
        // One of long ago goes.
        File.SetLastWriteTimeUtc(IssuedWakes.PathOf(lead.Data, Session), DateTime.UtcNow - IssuedWakes.Keep - TimeSpan.FromDays(1));
        using (new StandbyHost(lead.Data, Guid.NewGuid().ToString("N"))) Assert.False(Known(pressed));
    }

    /// <summary>The sheet cannot be written, so the click's wake reaches nobody: its id counts for nothing, then or later, and the next click goes as ever.</summary>
    [Fact]
    public async Task AClickThatCouldNotBeSaid_LeavesNoIdBehind()
    {
        using var lead = new Lead(Parked);
        var command = lead.Command();
        Assert.Null(await lead.Holds());
        var (lost, sent) = (new WakeMessage(WakeMessage.NewId(), Pressed: true), new WakeMessage(WakeMessage.NewId(), Pressed: true));
        using (new FileStream(lead.SheetPath, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.Equal(WakeReason.EvidenceChanged, await Send(lead, lost).Sent);
        Assert.Null(IssuedWakes.In(lead.Data, Session)(lost.Id));
        Assert.Equal(0, new FileInfo(IssuedWakes.PathOf(lead.Data, Session)).Length);
        await lead.Holds();
        Assert.False(command.IsCompleted);
        Assert.True(lead.Host.Release(sent, Session));
        Assert.Equal(sent.Text, (await command.WaitAsync(TimeSpan.FromSeconds(15))).Words);
        var known = IssuedWakes.In(lead.Data, Session);
        Assert.True(known(sent.Id) is not null && known(lost.Id) is null);
    }

    /// <summary>
    /// The click is said and cannot be noted as sent after all: the command, which has seen it, hands nothing on and waits for the next. The byte that would say so is locked, so the failure is the file's own.
    /// </summary>
    [Fact]
    public async Task AClickThatIsNotNotedAsSent_IsNeverHandedOn()
    {
        using var lead = new Lead(Parked);
        var command = lead.Command();
        Assert.Null(await lead.Holds());
        var (lost, sent) = (new WakeMessage(WakeMessage.NewId(), Pressed: true), new WakeMessage(WakeMessage.NewId(), Pressed: true));
        FileStream? locks = null;
        var saw = false;
        lead.Host.Published = () =>
        {
            locks = new FileStream(IssuedWakes.PathOf(lead.Data, Session), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!OperatingSystem.IsMacOS()) locks.Lock(0, 1);
            // It looks every tenth of a second, whatever it is told.
            saw = lead.Sheet.Wake == lost && !command.Wait(TimeSpan.FromMilliseconds(500));
        };
        Assert.Equal(WakeReason.EvidenceChanged, await Send(lead, lost).Sent);
        locks!.Dispose();
        Assert.True(saw);
        Assert.Null(lead.Sheet.Wake);
        Assert.Null(IssuedWakes.In(lead.Data, Session)(lost.Id));
        await Task.Delay(300);
        Assert.False(command.IsCompleted);
        // Noted late, it is handed on then, and not before.
        lead.Host.Published = () => saw = !command.Wait(TimeSpan.FromMilliseconds(300));
        Assert.True(lead.Host.Release(sent, Session));
        Assert.True(saw);
        Assert.Equal(sent.Text, (await command.WaitAsync(TimeSpan.FromSeconds(15))).Words);
    }

    /// <summary>SicTerm ended between the two: what it left in the sheet never counts, however long the command looks.</summary>
    [Fact]
    public async Task AClickLeftPending_IsNeverHandedOn()
    {
        using var lead = new Lead(Parked);
        var command = lead.Command();
        var lost = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        using (IssuedWakes.Begin(lead.Data, Session, lost))
        {
            File.WriteAllText(lead.SheetPath, (lead.Sheet with { Wake = lost, WokenAt = DateTimeOffset.UtcNow, For = Session }).Json());
            // Past its many quick looks too.
            await Task.Delay(TimeSpan.FromSeconds(4));
            Assert.False(command.IsCompleted);
        }
        // By itself, a wake needs no note.
        var next = new WakeMessage(WakeMessage.NewId());
        Assert.True(lead.Host.Release(next, Session));
        Assert.Equal(next.Text, (await command.WaitAsync(TimeSpan.FromSeconds(15))).Words);
    }

    /// <summary>Asked without the wakes that were sent, the transcript's words of a click are not believed.</summary>
    [Fact]
    public void ReadByItsPathAlone_NoClickCounts()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        try
        {
            File.WriteAllText(path, Lines(User("go"), Reply("one", "CANCELED"), Ended(click.Text), Reply("ok")));
            Assert.True(AgyTurn.Read(path).User is { Stopped: true });
            Assert.True(AgyTurn.Read(path, Issued((click, 8))).User is { Stopped: false });
        }
        finally { File.Delete(path); }
    }

    /// <summary>A click whose id cannot be noted is not sent: its own transcript would not be believed.</summary>
    [Fact]
    public async Task AClickThatCannotBeNoted_IsNotSent()
    {
        using var lead = new Lead(Parked);
        var command = lead.Command();
        Assert.Null(await lead.Holds());
        Directory.CreateDirectory(IssuedWakes.PathOf(lead.Data, Session));
        Assert.Equal(WakeReason.EvidenceChanged, await Send(lead, new(WakeMessage.NewId(), Pressed: true)).Sent);
        Assert.Null(lead.Sheet.Wake);
        Assert.False(command.IsCompleted);
    }

    [Fact]
    public async Task ItsCarrier_SaysWhichConversationThePaneIsIn_AndWhatTheUserDidThere_AsItSawIt()
    {
        using var lead = new Lead(User("go"), Reply("one", "CANCELED"));
        Assert.Null(lead.Carrier.Conversation);
        await lead.Holds();
        Assert.Equal((Session, new LeadUser(T0, null)), (lead.Carrier.Conversation, lead.Carrier.User));
        // The same stop is no new one, whatever comes after it; another is, though it began in the same second.
        lead.Now = T0.AddMinutes(1);
        lead.Steps = [.. lead.Steps, Ended("done"), Reply("ok")];
        await lead.Holds();
        Assert.Equal(T0, lead.Carrier.User.StoppedAt);
        lead.Steps = [.. lead.Steps, User("on"), Reply("two", "CANCELED")];
        await lead.Holds();
        Assert.Equal(new LeadUser(T0.AddMinutes(1), null), lead.Carrier.User);
        // The click's wake is the user's word, and a wake by itself is not.
        lead.Now = T0.AddMinutes(2);
        lead.Steps = [.. lead.Steps, Ended(Wake.Text), Reply("ok")];
        await lead.Holds();
        Assert.Null(lead.Carrier.User.WroteAt);
        // Nor is a click that SicTerm did not send there.
        lead.Steps = [.. lead.Steps, Ended(new WakeMessage(WakeMessage.NewId(), Pressed: true).Text), Reply("ok"), Ended(lead.Clicked(19, Other).Text, at: 20), Reply("ok")];
        await lead.Holds();
        Assert.Null(lead.Carrier.User.WroteAt);
        lead.Steps = [.. lead.Steps, Ended(lead.Clicked(19).Text, at: 20), Reply("ok")];
        await lead.Holds();
        Assert.Equal(new LeadUser(null, T0.AddMinutes(2)), lead.Carrier.User);
        // Not certain: none, and the next one's own once it is.
        lead.Session = null;
        await lead.Holds();
        Assert.Null(lead.Carrier.Conversation);
        (lead.Session, lead.Steps) = (Other, []);
        await lead.Holds();
        Assert.Equal((Other, default(LeadUser)), (lead.Carrier.Conversation, lead.Carrier.User));
    }

    [Fact]
    public void TheModel_IsOfItsLastStep()
    {
        object Of(string? model) => new { source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE", content = "x", model };
        Assert.Equal("gemini-4-neon-high", Turn(User("go"), Of("claude-sonnet-5-5-low"), Of("gemini-4-neon-high"), Of(null)).Model);
    }

    /// <summary>One wake sent, and what the core is told of it.</summary>
    private static (Task<string?> Sent, List<WakeState> Became) Send(Lead lead, WakeMessage wake, Func<bool>? still = null)
    {
        var became = new List<WakeState>();
        return (lead.Carrier.WakeAsync(wake, still ?? (() => true), state => { lock (became) became.Add(state); }), became);
    }

    [Fact]
    public async Task AWake_EndsTheCommandWithItsOwnWords_AndIsTaken_WhenAgyRecordsThem()
    {
        using var lead = new Lead(Parked);
        var command = lead.Command();
        Assert.Null(await lead.Holds());
        var (sent, became) = Send(lead, Wake);
        var ended = await command.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal((StandbyEnd.Ready, Wake.Text), (ended.End, ended.Words));
        // The one before, another command's end, the words quoted by the user or by the model, or another wake: none is this one.
        foreach (var other in new object[][] { [Ended("done")], [Ended(StandbyCommand.Words(StandbyEnd.Replaced))], [User(Wake.Text), Reply(Wake.Text)], [Ended(new WakeMessage(WakeMessage.NewId()).Text)], [Ended("[" + Wake.Id + "]")] })
        {
            lead.Steps = [.. Parked, .. other];
            await lead.Holds();
            Assert.Empty(became);
        }
        lead.Steps = [.. Parked, Ended(Wake.Text)];
        Assert.Null(await sent.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal([WakeState.Taken], became);
        // Taken back, so the next command waits.
        Assert.Null(lead.Sheet.Wake);
        // The user's click says so in its own words.
        var pressed = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        lead.Steps = [.. Parked, Ended(pressed.Text)];
        Assert.Equal(pressed.Id, Turn([pressed], lead.Steps).Woken);
    }

    [Fact]
    public async Task NothingIsSent_WhereNoCommandWaits_WhatItRestsOnHasMoved_OrTheFileIsHeld()
    {
        using var lead = new Lead(Parked);
        Assert.Equal(WakeReason.EvidenceChanged, await Send(lead, Wake).Sent);
        var command = lead.Command();
        Assert.Equal(WakeReason.EvidenceChanged, await Send(lead, Wake, () => false).Sent);
        using (new FileStream(lead.SheetPath, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.Equal(WakeReason.EvidenceChanged, await Send(lead, Wake).Sent);
        await lead.Holds();
        await Task.Delay(300);
        Assert.False(command.IsCompleted);
        Assert.Null(lead.Sheet.Wake);
        lead.Carrier.End();
        Assert.Equal(WakeReason.EvidenceChanged, await Send(lead, Wake).Sent);
    }

    /// <summary>Tried every second at first, as another program lets go of a file soon; one that never can be written is a reason of its own, and is found out when it can again.</summary>
    [Fact]
    public async Task AFileThatCannotBeWritten_IsAReason_AfterAMinute_AndTriedLessOften()
    {
        using var lead = new Lead(Parked);
        var command = lead.Command();
        lead.Carrier.Tell(new(true, [One], []));
        Assert.Null(await lead.Holds());
        using (new FileStream(lead.SheetPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(WakeReason.EvidenceChanged, await Send(lead, Wake).Sent);
            lead.Looks.Clear();
            Assert.Null(await lead.After(59));
            Assert.All(lead.Looks, look => Assert.Equal(TimeSpan.FromSeconds(1), look));
            lead.Now = lead.Now.AddSeconds(2);
            lead.Looks.Clear();
            Assert.Equal(new WakeHold(AgyStandby.Unwritable), await lead.Carrier.HoldsAsync(default));
            Assert.Equal(TimeSpan.FromSeconds(30), Assert.Single(lead.Looks));
        }
        Assert.Null(await lead.Holds());
        Assert.False(command.IsCompleted);
        Assert.Equal((null, StandbyWork.Working), (lead.Sheet.Wake, lead.Sheet.Work));
        // The next one that holds it has a minute of its own.
        using (new FileStream(lead.SheetPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Send(lead, Wake).Sent;
            Assert.Null(await lead.Holds());
        }
        Assert.DoesNotContain(" you", AgyStandby.Unwritable, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>With nothing to be told, a lead is not asked to start what could not wake it: ls gives the reason, and it waits in its turn.</summary>
    [Fact]
    public async Task WhereTheFileCannotBeWritten_NoNoteAsksForACommand()
    {
        using var lead = new Lead(User("go"), Calls("ls"));
        using var held = new FileStream(lead.SheetPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        lead.Carrier.Tell(new(true, [One], []));
        Assert.Equal(AgyStandby.Note, await lead.Carrier.NoteAsync());
        lead.Now = lead.Now.AddSeconds(61);
        Assert.Null(await lead.Carrier.NoteAsync());
    }

    /// <summary>Its end would begin a turn, just as the lead is asked to exit.</summary>
    [Fact]
    public async Task ALeadAskedToExit_KeepsItsCommand_UntilItIsGone()
    {
        using var lead = new Lead(Parked);
        lead.Carrier.Tell(new(true, [One], []));
        var command = lead.Command();
        ((IWakeCarrier)lead.Carrier).Retire();
        // The hook at its turn's end lets it go, and nothing asks for another.
        lead.Carrier.Tell(new(true, [One], []));
        Assert.Equal(StandbyWork.None, lead.Sheet.Work);
        Assert.Equal(WakeReason.AttendedOnly, await lead.Holds());
        Assert.Null(await lead.Carrier.NoteAsync());
        await Task.Delay(300);
        Assert.False(command.IsCompleted);
        lead.Carrier.End();
        Assert.Equal(StandbyEnd.Closed, (await command.WaitAsync(TimeSpan.FromSeconds(15))).End);
    }

    /// <summary>As after a sleep of the PC: the command is not told, and still waits as the wake is given up.</summary>
    [Fact]
    public async Task AWakeThatReachedNobody_IsFreeToBeSentAgain()
    {
        using var lead = new Lead(Parked);
        var seat = Path.ChangeExtension(lead.SheetPath, ".seat");
        using var waits = new FileStream(seat, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.True(StandbyFiles.Hold(waits, Session));
        await lead.Holds();
        var looks = 0;
        // Taken back first: only then is a command that waits proof that none ended by it.
        var wakes = new List<bool>();
        lead.Seen = () => { looks++; wakes.Add(lead.Sheet.Wake is not null); };
        var (sent, became) = Send(lead, Wake);
        Assert.Equal(WakeReason.EvidenceChanged, await sent.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Empty(became);
        Assert.Equal(AgyStandby.MostLooks + 1, looks);
        Assert.Equal([.. Enumerable.Repeat(true, AgyStandby.MostLooks), false], wakes);
        // Longer than a command needs that Windows did not tell of the change.
        Assert.True(AgyStandby.MostLooks > StandbyCommand.LookEvery.TotalSeconds);
    }

    [Fact]
    public async Task AWakeThatEndedTheCommand_IsNotSentAgain_AndMayShowLate()
    {
        using var lead = new Lead(Parked);
        _ = lead.Command();
        await lead.Holds();
        var (sent, became) = Send(lead, Wake);
        Assert.Null(await sent.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal([WakeState.NotTaken], became);
        lead.Steps = [.. Parked, Ended(Wake.Text)];
        await lead.Holds();
        await lead.Holds();
        Assert.Equal([WakeState.NotTaken, WakeState.Taken], became);
        // Stopped by the user meanwhile, agy keeps it back.
        lead.Steps = [.. Parked, User("on"), Reply("one", "CANCELED")];
        _ = lead.Command();
        var (_, kept) = Send(lead, new(WakeMessage.NewId()));
        Assert.True(SpinWait.SpinUntil(() => { lock (kept) return kept.Count > 0; }, TimeSpan.FromSeconds(15)));
        Assert.Equal([WakeState.Stopped], kept);
    }

    /// <summary>With the core every lead's wake goes through: what is given back costs nothing and goes again, and one that was sent never does.</summary>
    [Fact]
    public async Task WithTheCore_WhatIsGivenBackGoesAgain_AndWhatWasSentDoesNot()
    {
        using var lead = new Lead(Parked);
        var core = new LeadWake(new WakeLedger());
        WakeKey key = new("child", 1, "turn_1");
        async Task<WakeDecision> At(double seconds) => core.Evaluate(new WakeFacts
        {
            DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true, Budget = WakeBudget.Ok, Ready = new Dictionary<WakeKey, bool> { [key] = false },
            Carrier = await lead.Carrier.HoldsAsync(default)
        }, T0.AddSeconds(seconds));
        var command = lead.Command();
        await At(0);
        var first = (await At(5)).Wake!;
        using (new FileStream(lead.SheetPath, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.NotNull(await Send(lead, first.Message).Sent);
        core.GiveBack(first);
        Assert.Empty(core.Ledger.Charges);
        await At(6);
        var second = (await At(11)).Wake!;
        Assert.Equal([key], second.Keys);
        var sent = lead.Carrier.WakeAsync(second.Message, () => true, state => core.Became(second, state));
        Assert.Equal(second.Message.Text, (await command.WaitAsync(TimeSpan.FromSeconds(15))).Words);
        lead.Steps = [.. Parked, Ended(second.Message.Text), Calls("run_command"), Runs(task: 5), Reply("WOKEN")];
        Assert.Null(await sent.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Null(core.InFlight);
        _ = lead.Command();
        Assert.Equal(WakeReason.AlreadyAttempted, (await At(60)).Hold!.Reason);
        Assert.Single(core.Ledger.Charges);
    }

    private static readonly WakeKey One = new("a", 1, "turn_1"), Two = new("b", 1, "turn_1");

    [Fact]
    public async Task TheNote_StandsWhileSomethingIsOpen_AndNothingWaits()
    {
        using var lead = new Lead(User("go"), Calls("ls"));
        Assert.Null(await lead.Carrier.NoteAsync());
        lead.Carrier.Tell(new(true, [One], []));
        Assert.Equal(AgyStandby.Note, await lead.Carrier.NoteAsync());
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Equal((StandbyWork.Ready, AgyStandby.Note), (lead.Sheet.Work, await lead.Carrier.NoteAsync()));
        // Its look may have come before agy recorded the answer that names its conversation.
        Assert.Contains(TimeSpan.FromSeconds(1), lead.Looks);
        // Started beside the very call that is answered, it takes seconds to be up; one agy recorded in an earlier launch is gone.
        lead.Steps = [User("go"), Calls("wait", "run_command"), Runs(at: T0.AddSeconds(-1))];
        Assert.Null(await lead.Carrier.NoteAsync());
        lead.Steps = [User("go"), Calls("wait", "run_command"), Runs(at: T0.AddSeconds(-30))];
        Assert.Equal(AgyStandby.Note, await lead.Carrier.NoteAsync());
        lead.Steps = [User("go"), Calls("ls")];
        // Not to be woken, it stays in its turn.
        lead.Carrier.Tell(new(false, [One], [Two]));
        Assert.Equal((StandbyWork.None, null), (lead.Sheet.Work, await lead.Carrier.NoteAsync()));
        lead.Carrier.Tell(new(true, [One], []));
        _ = lead.Command();
        Assert.Null(await lead.Carrier.NoteAsync());
    }

    /// <summary>After /new: neither a note nor the hook asks the new conversation for what another one started. That no wake goes there is the core's (<see cref="TeamWake"/>).</summary>
    [Fact]
    public async Task WhatAnotherConversationStarted_RemindsOnlyThatOne()
    {
        using var lead = new Lead(Parked);
        LeadWork Work(IReadOnlyCollection<WakeKey> open, IReadOnlyCollection<WakeKey> ready) => new(true, open, ready, key => TeamWake.NotHere(key == One ? Session : Other, lead.Carrier.Conversation) is null);
        lead.Carrier.Tell(Work([One], []));
        await lead.Holds();
        Assert.Equal((Session, StandbyWork.Working), (lead.Sheet.Owner, lead.Sheet.Work));
        lead.Session = Other;
        lead.Carrier.Tell(Work([], [One]));
        Assert.Null(await lead.Carrier.NoteAsync());
        Assert.Equal((Other, StandbyWork.Elsewhere), (lead.Sheet.Owner, lead.Sheet.Work));
        _ = lead.Command(Other);
        // One of its own beside it: that one it is woken for.
        lead.Carrier.Tell(Work([Two], [One]));
        await lead.Holds();
        Assert.Equal((Other, StandbyWork.Working), (lead.Sheet.Owner, lead.Sheet.Work));
        lead.Carrier.Tell(Work([], [One, Two]));
        Assert.Null(await lead.Holds());
        // Back in the first, its own again.
        lead.Session = Session;
        lead.Carrier.Tell(Work([], [One]));
        _ = await lead.Holds();
        Assert.Equal((Session, StandbyWork.Ready), (lead.Sheet.Owner, lead.Sheet.Work));
        Assert.Equal(AgyStandby.Note, await lead.Carrier.NoteAsync());
        _ = lead.Command();
        Assert.Null(await lead.Holds());
    }

    [Fact]
    public async Task TheSheet_FollowsWhatIsOpen_AndTheConversation_FromEveryLook()
    {
        using var lead = new Lead(User("go"), Calls("ls"));
        lead.Carrier.Tell(new(true, [One], []));
        var started = lead.Sheet.Progress;
        Assert.NotNull(started);
        await Task.Delay(30);
        // Its result is ready: the same turn, and nothing the lead did. Collected, it is progress.
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Equal((StandbyWork.Ready, started), (lead.Sheet.Work, lead.Sheet.Progress));
        lead.Carrier.Tell(new(true, [], []));
        Assert.Equal(StandbyWork.None, lead.Sheet.Work);
        Assert.True(lead.Sheet.Progress > started);

        await lead.Holds();
        lead.Session = Other;
        await lead.Carrier.NoteAsync();
        Assert.Equal([Session], lead.Sheet.Left);
        lead.Session = Session;
        // Another program holds the file as it goes back: said at the next look, which is asked for.
        lead.Looks.Clear();
        lead.Now = lead.Now.AddSeconds(5);
        using (new FileStream(lead.SheetPath, FileMode.Open, FileAccess.Read, FileShare.Read)) await lead.Holds();
        Assert.Equal([Session], lead.Sheet.Left);
        Assert.Contains(TimeSpan.FromSeconds(1), lead.Looks);
        lead.Session = null;
        await lead.Holds();
        Assert.Equal([Other], lead.Sheet.Left);
    }

    /// <summary>agy's message about the ended command is no input of the user's to any reader of the transcript.</summary>
    [Fact]
    public void TheMessageAgyRecords_IsNoUserInput()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            File.WriteAllText(path, Lines(User("go"), Reply("PARKED"), Ended(Wake.Text), Reply("WOKEN")));
            Assert.Equal("go", Assert.Single(TranscriptTail.AgyPrompts(new TranscriptSource(path))).Text.Split('\n')[1]);
            Assert.Equal(["user", "assistant", "assistant"], TranscriptTail.Messages("agy", path).Select(message => message.Role));
            Assert.DoesNotContain(TranscriptTail.Messages("agy", path), message => message.Text.Contains("SYSTEM_MESSAGE", StringComparison.Ordinal));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheLead_IsToldToStartIt_WhereItReads_AndWhatToDoWhereItCannot()
    {
        Assert.Contains(AgyStandby.Rule, AgyPlugin.Rules);
        foreach (var said in new[] { AgyStandby.Rule, AgyStandby.Note })
        {
            Assert.Contains("run exactly `sic standby`".Replace(said == AgyStandby.Note ? "run exactly" : "\0", "run"), said);
            Assert.Contains("with IsDaemon true", said);
            Assert.Contains("stay in your turn and call wait without a pane", said);
        }
        Assert.Contains("While ls shows auto_wake.available: true", AgyStandby.Rule);
        Assert.Contains("says that it cannot wait, or auto_wake.available is false, never try another way, such as outside the sandbox", AgyStandby.Rule);
        foreach (var said in new[] { AgyStandby.Rule, AgyStandby.Note, AgyStopHook.WaitReason, AgyStopHook.CollectReason }) Assert.Contains("says that it cannot wait", said);
        foreach (var end in new[] { StandbyEnd.Unreadable, StandbyEnd.Unnamed }) Assert.Contains("this command cannot wait", StandbyCommand.Words(end));
        Assert.Contains("act on this rule, not on its output: call ls, collect with wait", AgyStandby.Rule);
        // Every agent's rules name the note, which only an answer to a lead that needs one has.
        Assert.Contains("If an answer has a wake_note, do what it says before you end the turn.", TeamSkill.WakeRule);
        Assert.Equal("x", (string?)TeamProtocol.WithWakeNote(new JsonObject { ["status"] = "done" }, "x")["wake_note"]);
        Assert.False(TeamProtocol.WithWakeNote(new JsonObject { ["status"] = "done" }, null).ContainsKey("wake_note"));
        Assert.False(TeamProtocol.WithWakeNote(new JsonObject { ["status"] = "quota" }, "x").ContainsKey("wake_note"));
        Assert.DoesNotContain(" you", AgyStandby.NotWaiting, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AgyStandby.NotWaiting, WakeReason.Words(AgyStandby.NotWaiting));
    }

    [Fact]
    public void TheLaunchRule_AllowsTheOneLine_AndKeepsTheUsersOwn()
    {
        const string rule = "command(sic standby)";
        Assert.Equal("{\"permissions\":{\"allow\":[\"" + rule + "\"]}}", AgyStandby.AllowCommand(null, null));
        var made = JsonNode.Parse(AgyStandby.AllowCommand("""{"colorScheme":"light"}""", """{ /* mine */ "model":"x", "permissions":{"allow":["command(git)"],"deny":["command(rm)"],"ask":["command(sic standby)"]}, }""")!)!;
        Assert.Equal("light", (string?)made["colorScheme"]);
        Assert.Null(made["model"]);
        Assert.Equal(["command(git)", rule], made["permissions"]!["allow"]!.AsArray().Select(entry => (string?)entry));
        Assert.Equal("command(rm)", (string?)made["permissions"]!["deny"]![0]);
        Assert.Equal(rule, (string?)made["permissions"]!["ask"]![0]);
        // Given twice, it is there once; what cannot be read adds nothing, rather than stand in for the user's rules without them.
        Assert.Equal(AgyStandby.AllowCommand(null, null), AgyStandby.AllowCommand(AgyStandby.AllowCommand(null, null), null));
        foreach (var bad in new[] { "", "not json", "[]", """{"permissions":[]}""", """{"permissions":{"allow":"x"}}""", """{"permissions":{},"permissions":{}}""" }) Assert.Null(AgyStandby.AllowCommand(null, bad));
    }

    /// <summary>agy's sandbox hides the user's profile, so the launch names the folders there that the command needs: without them it cannot start, or cannot read what it is told.</summary>
    [Fact]
    public void TheLaunchRule_LetsTheSandboxReadWhatTheCommandNeeds_AndNothingElse()
    {
        const string home = @"C:\Users\someone", data = home + @"\AppData\Local\Data", cli = home + @"\AppData\Local\Programs\App\cli";
        Assert.Equal([data + @"\standby", cli], AgyStandby.SandboxReads(home, data, cli));
        Assert.Equal([data + @"\standby", cli], AgyStandby.SandboxReads(home + @"\", data + @"\", cli + @"\"));
        // Outside the profile the sandbox may read as it is; a profile beside it is another's.
        Assert.Equal([data + @"\standby"], AgyStandby.SandboxReads(home, data, @"C:\Program Files\App\cli"));
        Assert.Empty(AgyStandby.SandboxReads(home, @"D:\Data", home + @"-else\cli"));
        var made = AgyStandby.AllowCommand(null, """{"permissions":{"allow":["mcp(x)"],"deny":["read_file(C:\\x)"]}}""", AgyStandby.SandboxReads(home, data, cli))!;
        var rules = JsonNode.Parse(made)!["permissions"]!;
        Assert.Equal(["mcp(x)", "command(sic standby)", "read_file(" + data + @"\standby)", "read_file(" + cli + ")"], rules["allow"]!.AsArray().Select(entry => (string?)entry));
        Assert.Single(rules["deny"]!.AsArray());
        // Given again, each is there once.
        Assert.Equal(4, JsonNode.Parse(AgyStandby.AllowCommand(made, null, AgyStandby.SandboxReads(home, data, cli))!)!["permissions"]!["allow"]!.AsArray().Count);
    }
}
