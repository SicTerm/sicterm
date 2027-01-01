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

    /// <summary>How long what has to come is waited for. Only a failure takes it.</summary>
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(60);
    /// <summary>
    /// The app's own pace of the looks after a wake. The word is taken back after <see cref="AgyStandby.MostLooks"/> of them and given up a few later: at the quick pace of the other
    /// tests that is a fraction of a second, which a busy PC may take to get to the command, or to the test's next line.
    /// </summary>
    private static readonly TimeSpan AppsPace = TimeSpan.FromSeconds(1);

    /// <summary>A lead with its carrier on real files, its transcript as the test says, and time as it says.</summary>
    private sealed class Lead : IDisposable
    {
        private readonly string _data = Directory.CreateTempSubdirectory("sic-agy-").FullName, _pane = Guid.NewGuid().ToString("N");
        private readonly CancellationTokenSource _stop = new();

        public Lead(params object[] steps) : this(TimeSpan.FromMilliseconds(5), steps) { }

        /// <param name="every">How soon after each other it is looked at once a wake was sent.</param>
        public Lead(TimeSpan every, params object[] steps)
        {
            (Host, Steps) = (new(_data, _pane), steps);
            Carrier = new(Host, async () => { Seen?.Invoke(); await LooksOnceOver; return Session is null ? (AgySeen?)null : new AgySeen(Session, AgyTurn.Of(Encoding.UTF8.GetBytes(Lines(Steps) + (Torn ? "{\"source\":" : "")), out _, issued: IssuedWakes.In(_data, Session))); }, () => Rests, Looks.Add, () => Now, every, () => Stop, Held.Add);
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
        /// <summary>What the log was told of what holds a wake.</summary>
        public List<AgyHold> Held { get; } = [];
        public Action? Seen { get; set; }
        /// <summary>No look at it ends before this has: by a command that a wake is to end, the word is not taken back before the command had it, however long that takes.</summary>
        public Task LooksOnceOver { get; set; } = Task.CompletedTask;
        public string Data => _data;
        public string SheetPath => Path.Combine(_data, "standby", _pane + ".json");
        internal StandbySheet Sheet => StandbySheet.Read(SheetPath)!;
        /// <summary>Its stops, but for when they were.</summary>
        public IEnumerable<StandbyStop> Stops => Sheet.Stops.Select(stop => stop with { At = null });

        public Task<StandbyEnded> Command(string? conversation = AgyStandbyTests.Session)
        {
            var run = Task.Factory.StartNew(() => StandbyCommand.Wait(_data, _pane, conversation, TimeSpan.FromMinutes(5), _stop.Token, TimeSpan.FromMilliseconds(100)), TaskCreationOptions.LongRunning);
            Assert.True(SpinWait.SpinUntil(() => Host.Waiting(conversation) || run.IsCompleted, Soon));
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

    /// <summary>What agy records as it has compacted the conversation: a summary, which quotes what was said before it.</summary>
    private static object Compacted(string quotes = "", double at = 7) => new { source = "SYSTEM", type = "CHECKPOINT", status = "DONE", created_at = T0.AddSeconds(at).ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "# Resuming from a compaction\n\nYou are continuing work on the task.\n" + quotes };
    /// <summary>A message of agy's with these words after its head, as it writes each.</summary>
    private static object Told(string words, string sender = "x", double at = 9) => new { source = "SYSTEM", type = "SYSTEM_MESSAGE", status = "DONE", created_at = T0.AddSeconds(at).ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "The following is a <SYSTEM_MESSAGE> not actually sent by the user.\n\n<SYSTEM_MESSAGE>\n[Message] timestamp=2026-12-24T05:00:09Z sender=" + sender + " priority=MESSAGE_PRIORITY_LOW content=" + words + "\n</SYSTEM_MESSAGE>" };
    private const string Task2 = "Task id \"" + Session + "/task-2\"", Finished = Task2 + " finished with result:", Canceled = Task2 + " was canceled with result:";
    /// <summary>The user's command as agy records it, its own data behind it.</summary>
    private static object Compacts => new { source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", created_at = "2026-12-24T05:00:06Z", content = "<USER_REQUEST>\n/compact\n</USER_REQUEST>\n<ADDITIONAL_METADATA>\nlocal time\n</ADDITIONAL_METADATA>" };

    /// <summary>A lead at work all night whose conversation agy compacts: the summary names the task its waiting command runs as, which goes on. Reporting work, as its command is no daemon, it is woken by its settled reply.</summary>
    [Fact]
    public async Task ACompaction_ThatQuotesTheWaitingCommand_LeavesTheLeadToBeWoken()
    {
        object[] before = [User("go"), Calls("run_command"), Runs(), Compacted("It runs as \"" + Session + "/task-2\".\n[Message] content=" + Finished + "\n" + AgyStopHook.Kept + AgyStopHook.WaitReason)];
        using var lead = new Lead(AppsPace, before) { Rests = false };
        var command = lead.Command();
        Assert.Equal(WakeReason.Working, (await lead.After(60))?.Reason);
        lead.Steps = [.. before, Calls("ls"), Output(), Reply("PARKED", at: 8)];
        Assert.True(Turn(lead.Steps) is { State: AgyTurnState.Ended, Standby: true, RemindedAt: null });
        Assert.Equal(WakeReason.Working, (await lead.After(2.9))?.Reason);
        lead.Now = lead.Now.AddSeconds(0.1);
        Assert.Null(await lead.Carrier.HoldsAsync(default));
        var (sent, became) = Send(lead, Wake);
        Assert.Equal(Wake.Text, (await command.WaitAsync(Soon)).Words);
        lead.Steps = [.. lead.Steps, Ended(Wake.Text)];
        Assert.Null(await sent.WaitAsync(Soon));
        Assert.Equal([WakeState.Taken], became);
        Assert.False(Turn(lead.Steps).Standby);
    }

    public static TheoryData<bool, object> Ends => new()
    {
        { true, Ended("x") },
        { true, Told(Finished, Session + "/task-2") },
        { true, Told(Canceled, Session + "/task-2") },
        // Quoted: by a summary, by another command's output, by a hook's reason, and by what else agy tells the model.
        { false, Compacted("\"" + Session + "/task-2\"") },
        { false, Compacted("[Message] content=" + Finished) },
        { false, Compacted("[Message] content=" + Canceled) },
        { false, Ended("\"" + Session + "/task-2\"", task: 9) },
        { false, Ended("[Message] timestamp=T sender=x priority=P content=" + Finished + "\n" + Canceled, task: 9) },
        { false, Told("Background command is still running after 60s: " + Finished) },
        { false, Told(Task2 + " is still running.") },
        { false, Told(AgyStopHook.Kept + "\"" + Session + "/task-2\" " + AgyStopHook.WaitReason) },
        // One whose id begins alike.
        { false, Ended("x", task: 21) }
    };

    [Theory]
    [MemberData(nameof(Ends))]
    public void AWaitingCommand_IsOver_OnlyByAgysOwnWordOfIt(bool over, object step) => Assert.Equal(!over, Turn([.. Parked, step, Reply("ok")]).Standby);

    /// <summary>The hook's reminder is one only as agy records it, not where a summary quotes it.</summary>
    [Fact]
    public void AReminder_IsNoneInTheSummaryOfACompaction()
    {
        foreach (var reason in new[] { AgyStopHook.WaitReason, AgyStopHook.CollectReason })
        {
            Assert.Null(Turn(User("go"), Calls("ls"), Compacted(AgyStopHook.Kept + reason), Reply("ok")).RemindedAt);
            Assert.Equal(T0.AddSeconds(9), Turn(User("go"), Reply("ok"), Told(AgyStopHook.Kept + reason), Calls("ls"), Compacted(AgyStopHook.Kept + reason, at: 20), Reply("ok")).RemindedAt);
        }
    }

    /// <summary>Nor is it one where a command's output or anything else agy tells the model quotes it, even as agy records it: only what the message itself begins with counts. A turn that such an output begins has none of the one before.</summary>
    [Fact]
    public void AReminder_IsNoneWhereAnotherMessageQuotesIt()
    {
        foreach (var reason in new[] { AgyStopHook.WaitReason, AgyStopHook.CollectReason })
        {
            var words = AgyStopHook.Kept + reason;
            object[] quotes =
            [
                Ended(words, task: 9), Ended("[Message] timestamp=T sender=x priority=P content=" + words, task: 9), Told("Background command is still running after 60s: " + words),
                Told(Finished + " " + words), Told("x\n" + words), Told("x\n[Message] content=" + words), Told(AgyStopHook.Kept + "Run the tests first.\n" + reason), Told(reason)
            ];
            foreach (var quote in quotes)
            {
                Assert.Null(Turn(User("go"), Calls("ls"), quote, Reply("ok")).RemindedAt);
                Assert.Equal(T0.AddSeconds(9), Turn(User("go"), Reply("ok"), Told(words), Calls("ls"), quote, Reply("ok")).RemindedAt);
            }
            Assert.Null(Turn(User("go"), Reply("ok"), Told(words), Reply("ok"), Ended(words, task: 9), Reply("ok")).RemindedAt);
        }
    }

    /// <summary>Another command may print a click that SicTerm did send, and name the waiting command's task beside it: the stop stands. The waiting command's own end has the click count.</summary>
    [Fact]
    public void AClick_BesideTheWaitingCommandsTaskInAnothersOutput_IsNone()
    {
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        object[] stopped = [User("go"), Calls("run_command"), Runs(), Reply("one", "CANCELED")];
        object[] quoted = [.. stopped, Ended("\"" + Session + "/task-2\"\n[Message] content=" + Finished + "\n" + click.Text, task: 9), Reply("ok")];
        Assert.True(Turn([click], quoted) is { User.Stopped: true, Standby: true, Woken: null });
        Assert.True(Turn([click], [.. stopped, Ended(click.Text), Reply("ok")]) is { User.Stopped: false, Standby: false });
        // The quotation took nothing of it: the command's own end behind it counts as it would have alone.
        Assert.True(Turn([click], [.. quoted, Ended(click.Text), Reply("ok")]) is { User.Stopped: false, Standby: false } turn && turn.Woken == click.Id);
        // Nor is a wake that SicTerm sent by itself taken by being quoted.
        Assert.Null(Turn([.. Parked, Ended(Wake.Text, task: 9), Reply("ok")]).Woken);
        Assert.Equal(Wake.Id, Turn([.. Parked, Ended(Wake.Text, task: 9), Ended(Wake.Text), Reply("ok")]).Woken);
    }

    /// <summary>The waiting command ended with no wake, and none has been started since: what another command quotes then is none, and takes nothing from the wake of the next one.</summary>
    [Fact]
    public void AClickQuotedByAnother_IsNone_OnceTheWaitingCommandHasEnded()
    {
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        object[] stopped = [User("go"), Calls("run_command"), Runs(), Reply("one", "CANCELED")];
        object[] quoted = [.. stopped, Ended(click.Text, task: 9), Ended("done"), Ended(click.Text, task: 10), Reply("ok")];
        Assert.True(Turn([click], quoted) is { State: AgyTurnState.Ended, User.Stopped: true, Standby: false, Woken: null });
        Assert.True(Turn([click], [.. quoted, Runs(task: 11), Ended(click.Text, task: 11), Reply("ok")]) is { User.Stopped: false, Standby: false } turn && turn.Woken == click.Id);
        // Nor is a wake that SicTerm sent by itself.
        Assert.Null(Turn([.. Parked, Ended("done"), Ended(Wake.Text, task: 10), Reply("ok")]).Woken);
        Assert.Equal(Wake.Id, Turn([.. Parked, Ended("done"), Ended(Wake.Text, task: 10), Runs(task: 11), Ended(Wake.Text, task: 11), Reply("ok")]).Woken);
    }

    /// <summary>A wake on its way is not told to be taken by another command's output that quotes it, only by the waiting command's end.</summary>
    [Fact]
    public async Task AWakeQuotedByAnotherCommand_IsNotTaken_UntilTheWaitingOneEnds()
    {
        using var lead = new Lead(AppsPace, Parked);
        var command = lead.Command();
        Assert.Null(await lead.Holds());
        var (sent, became) = Send(lead, Wake);
        Assert.Equal(Wake.Text, (await command.WaitAsync(Soon)).Words);
        lead.Steps = [.. Parked, Ended(Wake.Text, task: 9)];
        await lead.Holds();
        Assert.Empty(became);
        Assert.False(sent.IsCompleted);
        lead.Steps = [.. lead.Steps, Ended(Wake.Text)];
        Assert.Null(await sent.WaitAsync(Soon));
        Assert.Equal([WakeState.Taken], became);
    }

    /// <summary>What a second waiting command says that ends because the first goes on waiting.</summary>
    private static readonly string Replaced = StandbyCommand.Words(StandbyEnd.Replaced);

    /// <summary>A lead that started a second waiting command while its first one waits, the second ended at once.</summary>
    private static readonly object[] StartedTwice = [User("go"), Calls("run_command"), Runs(), Calls("run_command"), Runs(task: 4, at: T0.AddMinutes(-30)), Reply("PARKED"), Ended(Replaced, task: 4, at: 6), Reply("PARKED", at: 7)];

    /// <summary>The first goes on waiting: the lead is woken by it, whether it reports rest or goes on reporting work, and the wake shows as taken by its end alone.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALeadThatStartedASecondWaitingCommand_IsWokenByTheFirst(bool rests)
    {
        using var lead = new Lead(AppsPace, StartedTwice) { Rests = rests };
        var command = lead.Command();
        Assert.Null((await lead.After(5))?.Reason);
        var (sent, became) = Send(lead, Wake);
        Assert.Equal(Wake.Text, (await command.WaitAsync(Soon)).Words);
        lead.Steps = [.. StartedTwice, Ended(Wake.Text, task: 9)];
        await lead.Holds();
        Assert.Empty(became);
        lead.Steps = [.. lead.Steps, Ended(Wake.Text)];
        Assert.Null(await sent.WaitAsync(Soon));
        Assert.Equal([WakeState.Taken], became);
    }

    /// <summary>Each waiting command is followed to its own end, whichever comes first, and no other's output counts meanwhile or after.</summary>
    [Fact]
    public void EveryWaitingCommandThatRuns_IsFollowed()
    {
        var (first, second, third) = (T0.AddHours(-3), T0.AddHours(-2), T0.AddHours(-1));
        object[] two = [User("go"), Runs(task: 1, at: first), Runs(task: 2, at: second), Reply("ok")], three = [.. two, Runs(task: 3, at: third), Reply("ok")];
        (string?, DateTimeOffset?) After(object[] start, params object[] last) => Turn([.. start, .. last, Reply("ok")]) is var turn ? (turn.Woken, turn.StandbyAt) : default;
        // The second ended.
        Assert.Equal((null, first), After(two, Ended(Replaced, task: 2)));
        Assert.Equal((null, first), After(two, Ended(Replaced, task: 2), Ended(Wake.Text, task: 9)));
        Assert.Equal((Wake.Id, null), After(two, Ended(Replaced, task: 2), Ended(Wake.Text, task: 1)));
        Assert.Equal((null, null), After(two, Ended(Replaced, task: 2), Ended("done", task: 1), Ended(Wake.Text, task: 9)));
        // The first ended before the second, which took its place, or with a wake that came just then.
        Assert.Equal((null, second), After(two, Ended(Replaced, task: 1)));
        Assert.Equal((Wake.Id, second), After(two, Ended(Wake.Text, task: 1)));
        Assert.Equal((Wake.Id, null), After(two, Ended(Replaced, task: 1), Ended(Wake.Text, task: 2)));
        // Three.
        Assert.Equal((null, second), After(three, Ended(Replaced, task: 3)));
        Assert.Equal((null, third), After(three, Ended(Replaced, task: 2)));
        Assert.Equal((null, first), After(three, Ended(Replaced, task: 3), Ended(Replaced, task: 2), Ended(Wake.Text, task: 9)));
        Assert.Equal((Wake.Id, null), After(three, Ended(Replaced, task: 2), Ended(Replaced, task: 3), Ended(Wake.Text, task: 1)));
        // Only the one that has the pane's place ends with a wake: one started before it, with no end recorded, is gone.
        Assert.Equal((Wake.Id, null), After(two, Ended(Wake.Text, task: 2)));
        Assert.Equal((Wake.Id, third), After(three, Ended(Wake.Text, task: 2)));
    }

    /// <summary>A click that the first of two hands on ends the user's stop, and one that another command quotes ends none.</summary>
    [Fact]
    public void AClickByTheFirstOfTwoWaitingCommands_Counts()
    {
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        object[] stopped = [.. StartedTwice[..^1], Reply("one", "CANCELED", at: 7)];
        Assert.True(Turn([click], [.. stopped, Ended(click.Text, task: 9), Reply("ok")]) is { User.Stopped: true, Standby: true, Woken: null });
        Assert.True(Turn([click], [.. stopped, Ended(click.Text), Reply("ok")]) is { User.Stopped: false, Standby: false } turn && turn.Woken == click.Id);
    }

    /// <summary>A compaction undoes nothing the user did or is asked.</summary>
    [Fact]
    public void ACompaction_LeavesAStopAQuestionAndAMessageAsTheyWere()
    {
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        var stopped = Turn([click], [.. Parked[..3], Reply("one", "CANCELED"), Compacted(click.Text + "\n\"" + Session + "/task-2\""), Reply("ok")]);
        Assert.True(stopped is { State: AgyTurnState.Ended, User.Stopped: true, Standby: true, Woken: null });
        Assert.Equal(AgyTurnState.Asking, Turn(User("go"), Calls("ask_question"), Compacted()).State);
        Assert.True(Turn(User("go"), Reply("one", "CANCELED"), Compacted(), Reply("ok"), User("on")) is { State: AgyTurnState.Open, User.Stopped: false });
    }

    private static object Checkpoint(string status) => new { source = "SYSTEM", type = "CHECKPOINT", status, content = "summary" };

    public static TheoryData<AgyTurnState, object[]> Compactions => new()
    {
        // By the user after a turn that was over, as agy records the command and as it stands bare: nothing follows it.
        { AgyTurnState.Ended, [.. Parked, Compacts, Compacted()] },
        { AgyTurnState.Ended, [.. Parked, new { source = "USER", type = "USER_INPUT", status = "DONE", content = " /compact\n" }, Compacted()] },
        { AgyTurnState.Ended, [.. Parked, Compacts, Compacted(), Compacts, Compacted()] },
        { AgyTurnState.Ended, [.. Parked, User("/compact"), Compacted()] },
        { AgyTurnState.Ended, [.. Parked, Compacts, new { source = "SYSTEM", type = "CHECKPOINT", content = "summary" }] },
        // Recorded as it begins, too: it is over once that is done, and not if it fails.
        { AgyTurnState.Open, [.. Parked, Compacts, Checkpoint("RUNNING")] },
        { AgyTurnState.Ended, [.. Parked, Compacts, Checkpoint("RUNNING"), Compacted()] },
        { AgyTurnState.Ended, [.. Parked, Compacts, Checkpoint("RUNNING"), Checkpoint("RUNNING"), Compacted()] },
        { AgyTurnState.Open, [.. Parked, Compacts, Checkpoint("RUNNING"), Calls("ls"), Compacted()] },
        { AgyTurnState.Open, [.. Parked, Compacts, Checkpoint("ERROR")] },
        { AgyTurnState.Open, [.. Parked, Checkpoint("RUNNING"), Compacted()] },
        // Not done yet, and gone on from.
        { AgyTurnState.Open, [.. Parked, Compacts] },
        { AgyTurnState.Open, [.. Parked, Compacts, Compacted(), User("on")] },
        { AgyTurnState.Open, [.. Parked, Compacts, Compacted(), Ended(Wake.Text)] },
        { AgyTurnState.Open, [.. Parked, Compacts, Calls("ls"), Compacted()] },
        { AgyTurnState.Open, [.. Parked, Compacts, Ended("x", task: 9), Compacted()] },
        // A request of the user's has the turn go on behind the compaction, whatever it says of one.
        { AgyTurnState.Open, [.. Parked, User("on"), Compacted()] },
        { AgyTurnState.Open, [.. Parked, User("/compact and go on"), Compacted()] },
        { AgyTurnState.Open, [.. Parked, User("Why did /compact fail?"), Compacted()] },
        { AgyTurnState.Open, [.. Parked, Asks("<USER_REQUEST>/compact</USER_REQUEST> extra prompt text", 9), Compacted()] },
        { AgyTurnState.Open, [.. Parked, Asks("Go on. <USER_REQUEST>/compact</USER_REQUEST>", 9), Compacted()] },
        { AgyTurnState.Open, [.. Parked, Asks("<USER_REQUEST>\n/compact\n</USER_REQUEST>\n<ADDITIONAL_METADATA>\nx\n</ADDITIONAL_METADATA>\nextra", 9), Compacted()] },
        { AgyTurnState.Open, [.. Parked, Asks("<USER_REQUEST>\n/compact\n</USER_REQUEST>\n<ADDITIONAL_METADATA>x</ADDITIONAL_METADATA> extra </ADDITIONAL_METADATA>", 9), Compacted()] },
        { AgyTurnState.Open, [.. Parked, Asks("<USER_REQUEST>\n/compact", 9), Compacted()] },
        // A turn the user stopped stays stopped, by Esc or by a permission not given, unless something follows.
        { AgyTurnState.Stopped, [User("go"), Reply("one", "CANCELED"), Compacts, Compacted()] },
        { AgyTurnState.Stopped, [User("go"), Calls("run_command"), Output("CANCELED"), Compacts, Checkpoint("RUNNING"), Compacted(), Compacts, Compacted()] },
        { AgyTurnState.Open, [User("go"), Reply("one", "CANCELED"), Compacts] },
        { AgyTurnState.Open, [User("go"), Reply("one", "CANCELED"), Compacts, Compacted(), Ended("x", task: 9)] },
        { AgyTurnState.Open, [User("go"), Reply("one", "CANCELED"), Compacts, Compacted(), User("on")] },
        // No turn was over before it; and agy's own compaction begins one.
        { AgyTurnState.Open, [User("go"), Calls("ls"), Compacts, Compacted()] },
        { AgyTurnState.Open, [Compacts, Compacted()] },
        { AgyTurnState.Open, [.. Parked, Compacted()] }
    };

    [Theory]
    [MemberData(nameof(Compactions))]
    public void ACompactionTheUserAskedFor_LeavesATurnThatWasOver_Over(AgyTurnState state, object[] steps) => Assert.Equal(state, Turn(steps).State);

    [Fact]
    public async Task AfterTheUsersCompaction_ALeadIsWoken_AsBefore()
    {
        using var lead = new Lead([.. Parked, Compacts]) { Rests = false };
        _ = lead.Command();
        Assert.Equal(WakeReason.Working, (await lead.After(60))?.Reason);
        lead.Steps = [.. lead.Steps, Compacted("\"" + Session + "/task-2\"")];
        Assert.Equal(WakeReason.Working, (await lead.After(2.9))?.Reason);
        lead.Now = lead.Now.AddSeconds(0.1);
        Assert.Null(await lead.Carrier.HoldsAsync(default));
    }

    /// <summary>More than is read at first of a transcript, as one turn's steps.</summary>
    private static IEnumerable<object> Much(int kilobytes = 300) => Enumerable.Range(0, kilobytes / 4).SelectMany(_ => new[] { Calls("ls"), new { source = "MODEL", type = "GENERIC", status = "DONE", content = new string('x', 4000) } });

    private static AgyTurn ReadFrom(DateTimeOffset? waitsSince, params object[] steps) => ReadFrom(waitsSince, _ => null, steps);

    private static AgyTurn ReadFrom(DateTimeOffset? waitsSince, Func<string, DateTimeOffset?> issued, object[] steps)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            File.WriteAllText(path, Lines(steps));
            return AgyTurn.Read(path, issued, waitsSince);
        }
        finally { File.Delete(path); }
    }

    /// <summary>A waiting command started long before the user's last message, which the end of the transcript that is read goes back to: looked for where one holds the pane's place, and no longer than it is known to run.</summary>
    [Theory]
    [InlineData(300)]
    [InlineData(3000)]
    public void AWaitingCommand_StartedFarAheadOfTheLastMessage_IsFound(int kilobytes)
    {
        var (launch, began) = (T0.AddHours(-2), T0.AddHours(-1));
        object[] start = [User("go"), Calls("run_command"), Runs()], last = [.. Much(kilobytes), User("on"), Reply("PARKED")];
        var found = ReadFrom(launch, [.. start, .. last]);
        Assert.Equal((AgyTurnState.Ended, began), (found.State, found.StandbyAt));
        // All else is as the end alone says; and without a command that holds the place there is no such look.
        Assert.Equal(found with { StandbyAt = null }, ReadFrom(null, [.. start, .. last]));
        // Ended since, before the message or after it, or quoted alone.
        Assert.False(ReadFrom(launch, [.. start, Told(Finished), .. last]).Standby);
        Assert.False(ReadFrom(launch, [.. start, Told(Canceled), .. last]).Standby);
        Assert.False(ReadFrom(launch, [.. start, .. last, Ended("x"), Reply("ok")]).Standby);
        Assert.True(ReadFrom(launch, [.. start, Compacted("[Message] content=" + Finished), Ended(Finished, task: 9), .. last]).Standby);
        // Of an earlier launch, whose command is gone with it. agy dates by the second.
        Assert.False(ReadFrom(began.AddSeconds(1), [.. start, .. last]).Standby);
        Assert.True(ReadFrom(began.AddSeconds(0.9), [.. start, .. last]).Standby);
        // The newest that runs counts: one that took the place of another, and one before it that no end is recorded of, unless a wake ended one started since.
        Assert.Equal(began.AddMinutes(5), ReadFrom(launch, [.. start, Runs(task: 5, at: began.AddMinutes(5)), Told(Finished), .. last]).StandbyAt);
        Assert.Equal(began.AddMinutes(-5), ReadFrom(launch, [Runs(task: 1, at: began.AddMinutes(-5)), .. start, Told(Finished), .. last]).StandbyAt);
        Assert.Equal(began, ReadFrom(launch, [.. start, .. last[..^2], Runs(task: 5), Ended("x", task: 5), .. last[^2..]]).StandbyAt);
        Assert.False(ReadFrom(launch, [Runs(task: 1), .. start, Ended(Wake.Text), .. last]).Standby);
        Assert.False(ReadFrom(launch, [.. start, .. last[..^2], Runs(task: 5), Ended(Wake.Text, task: 5), .. last[^2..]]).Standby);
        // Another command's, and a turn that goes on, which asks for none.
        Assert.False(ReadFrom(launch, [User("go"), Runs("npm run dev"), .. last]).Standby);
        Assert.Equal((AgyTurnState.Open, false), ReadFrom(launch, [.. start, .. last[..^1]]) is var open ? (open.State, open.Standby) : default);
    }

    /// <summary>The waiting command was started ahead of the part that is read first, which alone shows nothing of it: another command that quotes a click sent to it undoes no stop all the same, whoever asks.</summary>
    [Theory]
    [InlineData(300, false)]
    [InlineData(300, true)]
    [InlineData(3000, false)]
    [InlineData(3000, true)]
    public void AClickQuotedByAnother_IsNone_WhereTheWaitingCommandStartedFarAhead(int kilobytes, bool waits)
    {
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        DateTimeOffset? launch = waits ? T0.AddHours(-2) : null;
        object[] stopped = [User("go"), Calls("run_command"), Runs(), .. Much(kilobytes), User("on"), Reply("one", "CANCELED")];
        AgyTurn After(params object[] last) => ReadFrom(launch, Issued((click, 8)), [.. stopped, .. last]);
        var quoted = After(Ended(click.Text, task: 9), Reply("ok"));
        Assert.True(quoted is { State: AgyTurnState.Ended, User.Stopped: true, Woken: null });
        Assert.Equal(waits, quoted.Standby);
        // In a turn that goes on, too.
        Assert.True(After(Ended(click.Text, task: 9)) is { State: AgyTurnState.Open, User.Stopped: true, Woken: null });
        // Its own end counts, also behind the quotation.
        foreach (var last in new object[][] { [Ended(click.Text), Reply("ok")], [Ended(click.Text, task: 9), Ended(click.Text), Reply("ok")] })
            Assert.True(After(last) is { User.Stopped: false, Standby: false } turn && turn.Woken == click.Id);
    }

    /// <summary>The same where the waiting command was started ahead of the part that is read first, and ended with no wake there or in the part.</summary>
    [Theory]
    [InlineData(300, false, false)]
    [InlineData(300, false, true)]
    [InlineData(300, true, false)]
    [InlineData(300, true, true)]
    [InlineData(3000, false, false)]
    [InlineData(3000, false, true)]
    [InlineData(3000, true, false)]
    [InlineData(3000, true, true)]
    public void AClickQuotedByAnother_IsNone_WhereTheWaitingCommandStartedFarAheadHasEnded(int kilobytes, bool waits, bool endsInPart)
    {
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        object[] start = [User("go"), Calls("run_command"), Runs()], stop = [.. Much(kilobytes), User("on"), Reply("one", "CANCELED")];
        object[] stopped = endsInPart ? [.. start, .. stop, Ended(click.Text, task: 9), Ended("done")] : [.. start, Ended("done"), .. stop];
        AgyTurn After(params object[] last) => ReadFrom(waits ? T0.AddHours(-2) : null, Issued((click, 8)), [.. stopped, .. last]);
        Assert.True(After(Ended(click.Text, task: 10), Reply("ok")) is { State: AgyTurnState.Ended, User.Stopped: true, Standby: false, Woken: null });
        // In a turn that goes on, too.
        Assert.True(After(Ended(click.Text, task: 10)) is { State: AgyTurnState.Open, User.Stopped: true, Woken: null });
        // The next waiting command's own end counts.
        Assert.True(After(Ended(click.Text, task: 10), Runs(task: 11), Ended(click.Text, task: 11), Reply("ok")) is { User.Stopped: false, Standby: false } turn && turn.Woken == click.Id);
    }

    /// <summary>The part that is read first begins between the starts of two waiting commands, or behind both: the one that still runs is known, by whose end alone a wake comes, as if all had been read.</summary>
    [Theory]
    [InlineData(300, false)]
    [InlineData(300, true)]
    [InlineData(3000, false)]
    [InlineData(3000, true)]
    public void TheFirstOfTwoWaitingCommands_IsFollowed_WhereverThePartBegins(int kilobytes, bool waits)
    {
        var (first, second) = (T0.AddHours(-2), T0.AddHours(-1));
        object[] far = [.. Much(kilobytes)], starts = [Runs(task: 1, at: first), Runs(task: 2, at: second)], on = [User("on"), Reply("PARKED")];
        AgyTurn After(object[] start, params object[] last) => ReadFrom(waits ? T0.AddHours(-3) : null, [User("go"), .. start, .. last]);
        foreach (var replaced in new object[][]
        {
            [starts[0], .. far, .. on, starts[1], Reply("ok"), Ended(Replaced, task: 2), Reply("ok")],
            [.. starts, .. far, .. on, Ended(Replaced, task: 2), Reply("ok")],
            [starts[0], .. far, starts[1], Ended(Replaced, task: 2), .. far, .. on],
            [starts[0], .. far, starts[1], .. far, .. on, Ended(Replaced, task: 2), Reply("ok")],
            [starts[0], .. far, starts[1], .. far, Ended(Replaced, task: 2), .. far, .. on]
        })
        {
            Assert.Equal((null, waits ? first : null), After(replaced) is var parked ? (parked.Woken, parked.StandbyAt) : default);
            Assert.Null(After(replaced, Ended(Wake.Text, task: 9), Reply("ok")).Woken);
            Assert.True(After(replaced, Ended(Wake.Text, task: 1), Reply("ok")) is { Standby: false } woken && woken.Woken == Wake.Id);
            // Ended with no wake, none waits, and nothing counts any more.
            Assert.True(After(replaced, Ended("done", task: 1), Ended(Wake.Text, task: 9), Reply("ok")) is { Standby: false, Woken: null });
        }
        // The first ends while the second runs, whose start alone is in the part.
        Assert.Equal((Wake.Id, second), After([starts[0], .. far, .. on, starts[1], Reply("ok")], Ended(Wake.Text, task: 1), Reply("ok")) is var ended ? (ended.Woken, ended.StandbyAt) : default);
        // One with no end recorded before one that a wake ended is gone, wherever they stand.
        foreach (var gone in new object[][] { [starts[0], .. far, .. on, starts[1]], [.. starts, .. far, .. on], [starts[0], .. far, starts[1], .. far, .. on] })
            Assert.False(After(gone, Ended(Wake.Text, task: 2), Reply("ok")).Standby);
        Assert.False(After([starts[0], .. far, starts[1], .. far, Ended(Wake.Text, task: 2), .. far], on).Standby);
    }

    /// <summary>What was found ahead of the part that is read first, or that nothing was, is not looked for again while the transcript stays as it is.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheLookFarAhead_IsTakenOnce_WhileTheTranscriptStaysAsItIs(bool started)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        var starts = new AgyTurn.StandbyStarts();
        bool Standby(double launched) => AgyTurn.Read(path, _ => null, T0.AddHours(launched), starts).Standby;
        try
        {
            File.WriteAllText(path, Lines([User("go"), .. started ? new[] { Runs() } : [], .. Much(3000), User("on"), Reply("PARKED")]));
            Assert.Equal(started, Standby(-2));
            var read = starts.BytesRead;
            // No part of it is read more than once, but for the lines at which one chunk ends.
            Assert.InRange(read, new FileInfo(path).Length - 256 * 1024 - 1, new FileInfo(path).Length);
            foreach (var _ in new[] { 1, 2, 3 }) Assert.Equal(started, Standby(-2));
            // Another launch goes by the same answer.
            Assert.False(Standby(0));
            Assert.Equal(read, starts.BytesRead);
            File.AppendAllText(path, Lines(Runs(), Reply("PARKED")));
            Assert.True(Standby(-2));
            File.AppendAllText(path, Lines([Ended("x"), .. Much(), User("on"), Reply("ok")]));
            Assert.False(Standby(-2));
            Assert.True(starts.BytesRead > read);
        }
        finally { File.Delete(path); }
    }

    /// <summary>The line at which what is read first begins is cut there, and one may be longer than what is read at once farther back: neither hides a start or an end.</summary>
    [Fact]
    public void AWaitingCommand_IsFound_WhereverTheLinesAreCut()
    {
        var launch = T0.AddHours(-2);
        // The line of the step before these is cut when as much as is read first begins within it.
        object[] Last(int spare) => [User("on"), Reply(new string('x', 256 * 1024 - spare - Lines(User("on"), Reply("")).Length))];
        foreach (var spare in new[] { 0, 1, 10 })
        {
            Assert.Equal(256 * 1024 - spare, Encoding.UTF8.GetByteCount(Lines(Last(spare))));
            Assert.True(ReadFrom(launch, [User("go"), Runs(), .. Last(spare)]).Standby);
            Assert.False(ReadFrom(launch, [User("go"), Runs(), Ended("x"), .. Last(spare)]).Standby);
        }
        object[] length = [Reply(new string('x', 3 * 1024 * 1024))];
        Assert.True(ReadFrom(launch, [User("go"), Runs(), .. length, .. Much(), User("on"), Reply("ok")]).Standby);
        Assert.False(ReadFrom(launch, [User("go"), Runs(), .. length, Ended("x"), .. Much(1200), User("on"), Reply("ok")]).Standby);
    }

    /// <summary>One of an earlier launch is gone with it, also where its start is in the part that is read first. What has no date cannot be told to be one.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    public void AWaitingCommandOfAnEarlierLaunch_IsNone_WhereverItsStartIs(int kilobytes)
    {
        var began = T0.AddHours(-1);
        object[] last = [.. Much(kilobytes), User("on"), Reply("PARKED")];
        Assert.False(ReadFrom(began.AddSeconds(1), [User("go"), Runs(), .. last]).Standby);
        Assert.True(ReadFrom(began.AddSeconds(0.9), [User("go"), Runs(), .. last]).Standby);
        // Without a command that holds the place there is no launch to go by.
        Assert.Equal(kilobytes == 0, ReadFrom(null, [User("go"), Runs(), .. last]).Standby);
        var undated = new { source = "MODEL", type = "GENERIC", status = "RUNNING", content = "Tool is running as a background task with task id: " + Session + "/task-2\nTask Description: " + StandbyCommand.Line };
        Assert.True(ReadFrom(began, [User("go"), undated, .. last]).Standby);
    }

    [Fact]
    public void AWaitingCommand_FartherBackThanIsEverRead_IsNotFound() =>
        Assert.Equal((AgyTurnState.Ended, false), ReadFrom(T0.AddHours(-2), [User("go"), Runs(), .. Much(17 * 1024), User("on"), Reply("PARKED")]) is var turn ? (turn.State, turn.Standby) : default);

    /// <summary>The user's compaction is the first thing in the part that is read first: whether the turn before it was over stands ahead of that.</summary>
    [Fact]
    public void ACompaction_AtTheBeginningOfThePartRead_HasTheTurnBeforeItLookedFor()
    {
        // Ten bytes short of what is read first: of the line before it, only its end is in the part.
        object[] after = [Compacts, Compacted(new string('x', 256 * 1024 - 10 - Lines(Compacts, Compacted()).Length))];
        Assert.Equal(256 * 1024 - 10, Encoding.UTF8.GetByteCount(Lines(after)));
        Assert.Equal(AgyTurnState.Ended, ReadFrom(null, [.. Parked, .. after]).State);
        Assert.Equal(AgyTurnState.Open, ReadFrom(null, [User("go"), Calls("ls"), .. after]).State);
    }

    /// <summary>One compaction after the other, the part read first beginning anywhere among them: how the turn before them all stood is looked for, and what comes out is as if the whole had been read.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void CompactionsInARow_WhereverThePartReadBegins_HaveTheTurnBeforeThemLookedFor(int compactions)
    {
        object[][] before =
        [
            Parked, [User("go"), Calls("ls")], [User("go"), Reply("one", "CANCELED")], [.. Parked, User("on")], [.. Parked, Ended("x", task: 9)],
            [.. Parked, Compacts, Checkpoint("ERROR")], [.. Parked, Compacted()]
        ];
        foreach (var turn in before)
        {
            // Recorded once, as it is done, and as it begins, too.
            foreach (var noted in new object[][] { [Compacts], [Compacts, Checkpoint("RUNNING")] })
            {
                object[] chain = [.. Enumerable.Range(0, compactions).SelectMany(_ => (object[])[.. noted, Compacted()])];
                var whole = Turn([.. turn, .. chain]).State;
                Assert.Equal(ReferenceEquals(turn, Parked) ? AgyTurnState.Ended : ReferenceEquals(turn, before[2]) ? AgyTurnState.Stopped : AgyTurnState.Open, whole);
                for (var first = 0; first < chain.Length; first++)
                {
                    // Ten bytes short of what is read first: of the line before that step, only its end is in the part.
                    object[] part = [.. chain[first..^1], Compacted(new string('x', 256 * 1024 - 10 - Encoding.UTF8.GetByteCount(Lines(chain[first..]))))];
                    Assert.Equal(256 * 1024 - 10, Encoding.UTF8.GetByteCount(Lines(part)));
                    Assert.True(whole == ReadFrom(null, [.. turn, .. chain[..first], .. part]).State, $"{Array.IndexOf(before, turn)}, {noted.Length}, {first}");
                }
            }
        }
        // Far ahead of them all, and no farther than is ever read.
        object[] row = [.. Enumerable.Range(0, compactions).SelectMany(_ => (object[])[Compacts, Compacted(new string('x', 300 * 1024))])];
        Assert.Equal(AgyTurnState.Ended, ReadFrom(null, [.. Parked, .. row]).State);
        Assert.Equal(AgyTurnState.Open, ReadFrom(null, [.. Parked, .. Enumerable.Repeat(row, 30).SelectMany(steps => steps)]).State);
    }

    /// <summary>The user's compaction lies in the part that is read first, and the stop before it ahead of that: it is looked for.</summary>
    [Fact]
    public void AStopAheadOfThePartRead_IsFound_BehindTheUsersCompaction()
    {
        object[] after = [.. Much(), Reply("ok"), Compacts, Compacted()];
        foreach (var steps in new object[][] { after, [.. after, Ended("done", task: 9), Reply("ok")] })
        {
            Assert.True(ReadFrom(null, [User("go"), Reply("one", "CANCELED"), Ended("done", task: 9), .. steps]) is { State: AgyTurnState.Ended, User.Stopped: true });
            Assert.True(ReadFrom(null, [User("go"), Reply("one"), Ended("done", task: 9), .. steps]) is { State: AgyTurnState.Ended, User.Stopped: false });
        }
    }

    /// <summary>A lead at rest whose user had it compacted twice, the second summary filling the part read first: it is woken as before.</summary>
    [Fact]
    public async Task AfterTwoCompactionsInARow_ALeadIsWoken_AsBefore()
    {
        using var files = new Lead(Parked);
        var home = Path.Combine(files.Data, "agy");
        var path = TranscriptTail.AgyTranscript(home, Session);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // The reply before them lies just ahead of what is read first, and both of the user's commands are in that.
        object[] first = [Compacts, Compacted(new string('x', 100 * 1024)), Compacts];
        var rest = 256 * 1024 - 10 - Encoding.UTF8.GetByteCount(Lines([.. first, Compacted()]));
        await File.WriteAllTextAsync(path, Lines([.. Parked, .. first, Compacted(new string('x', rest))]));
        var pane = Path.GetFileNameWithoutExtension(files.SheetPath);
        var now = T0;
        var carrier = new AgyStandby(files.Host, () => Task.FromResult<AgySeen?>(AgySeen.Read(home, Session, files.Data, pane, T0.AddHours(-2))), () => false, _ => { }, () => now);
        _ = files.Command();
        Assert.Equal(WakeReason.Working, (await carrier.HoldsAsync(default))?.Reason);
        now = T0.AddSeconds(3);
        Assert.Null(await carrier.HoldsAsync(default));
    }

    /// <summary>On real files, as the app looks: the command's hold on its place has its start looked for, and both are needed for a lead that reports work.</summary>
    [Fact]
    public async Task ALeadThatReportsWork_IsWoken_ByACommandStartedLongAgo_WhileThatWaits()
    {
        using var files = new Lead(Parked);
        var home = Path.Combine(files.Data, "agy");
        var path = TranscriptTail.AgyTranscript(home, Session);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, Lines([.. Parked, .. Much(), User("on"), Reply("PARKED")]));
        var pane = Path.GetFileNameWithoutExtension(files.SheetPath);
        AgySeen See(double launched = -7200) => AgySeen.Read(home, Session, files.Data, pane, T0.AddSeconds(launched));
        var now = T0;
        var carrier = new AgyStandby(files.Host, () => Task.FromResult<AgySeen?>(See()), () => false, _ => { }, () => now);
        Assert.False(See().Turn.Standby);
        _ = files.Command();
        Assert.True(See().Turn.Standby);
        Assert.False(See(launched: 0).Turn.Standby);
        Assert.Equal(WakeReason.Working, (await carrier.HoldsAsync(default))?.Reason);
        now = T0.AddSeconds(3);
        Assert.Null(await carrier.HoldsAsync(default));
    }

    /// <summary>The log is told what holds a wake as it changes, and not at each look.</summary>
    [Fact]
    public async Task WhatHoldsAWake_IsToldOnce_UntilItIsAnother()
    {
        using var lead = new Lead(User("go")) { Rests = false };
        foreach (var _ in new[] { 1, 2, 3 }) await lead.After(10);
        Assert.Equal([new(AgyTurnState.Open, false, false, false, WakeReason.Working)], lead.Held);
        _ = lead.Command();
        lead.Steps = Parked;
        foreach (var _ in new[] { 1, 2, 3 }) await lead.After(10);
        Assert.Equal([new(AgyTurnState.Ended, true, true, false, WakeReason.Working), new(AgyTurnState.Ended, true, true, false, null)], lead.Held[1..]);
        lead.Session = null;
        foreach (var _ in new[] { 1, 2 }) await lead.Holds();
        Assert.Equal(new(null, false, false, false, WakeReason.UnverifiedSession), Assert.Single(lead.Held[3..]));
    }

    public static TheoryData<bool, object[]> Stops => new()
    {
        // After Esc, a background command that ends and a compaction each begin a turn, which ends as any.
        { true, [Ended(Wake.Text), Reply("WOKEN")] },
        { true, [Ended("done"), Calls("run_command"), Output(), Reply("ok")] },
        { true, [new { source = "SYSTEM", type = "CHECKPOINT", status = "DONE", content = "summary" }, Reply("ok")] },
        { true, [Ended("done"), Reply("ok"), Ended("done"), Reply("ok")] },
        // Nor does the user's own compaction end it, which is no message to the lead, whatever goes on behind it.
        { true, [Ended("done"), Reply("ok"), Compacts, Compacted()] },
        { true, [Ended("done"), Reply("ok"), Compacts, Checkpoint("RUNNING"), Compacted(), Ended("done"), Reply("ok")] },
        { true, [Compacts, Compacted(), Ended("done"), Reply("ok")] },
        { true, [Compacts, Reply("ok")] },
        // Only the user's own message ends it, also when it comes after those.
        { false, [User("on"), Reply("PARKED")] },
        { false, [Ended("done"), Reply("ok"), User("on"), Reply("PARKED")] },
        { false, [Compacts, Compacted(), User("on"), Reply("PARKED")] },
        { false, [Ended("done"), Reply("ok"), Compacts, Compacted(), User("on"), Reply("PARKED")] }
    };

    /// <summary>The user's compaction right after Esc: nothing wakes the lead, which is not taken for one at work either, until the user's next message.</summary>
    [Fact]
    public async Task TheUsersCompaction_RightAfterEsc_LeavesTheLeadStopped()
    {
        using var lead = new Lead(User("go"));
        var wake = new LeadWake(new WakeLedger());
        _ = lead.Command();
        Assert.False(await Stopped(lead, wake, 1));
        foreach (var steps in new object[][] { [Reply("one", "CANCELED")], [Compacts], [Compacted()] })
        {
            lead.Steps = [.. lead.Steps, .. steps];
            Assert.True(await Stopped(lead, wake, 30));
        }
        Assert.Equal(new WakeHold(WakeReason.Stopped), await lead.Carrier.HoldsAsync(default));
        lead.Steps = [.. lead.Steps, User("on"), Reply("PARKED")];
        Assert.False(await Stopped(lead, wake, 30));
        Assert.Null(await lead.Carrier.HoldsAsync(default));
    }

    /// <summary>
    /// The same over a stop that the transcript leaves out, whether the compaction comes once that is certain or before, and agy reports work for it or not: for the wake, and for the hook at the
    /// end of a turn that begins later.
    /// </summary>
    [Theory]
    [InlineData(5, false)]
    [InlineData(5, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task TheUsersCompaction_LeavesAStopTheTranscriptHasNothingOf_Standing(double after, bool reportsWork)
    {
        using var lead = new Lead(Asks("go", 4));
        var wake = new LeadWake(new WakeLedger());
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.False(await Stopped(lead, wake, 10));
        var stop = lead.Now.AddSeconds(1);
        lead.Stop = new(T0, stop, Begun: false);
        await Stopped(lead, wake, 1);
        await Stopped(lead, wake, after);
        lead.Steps = [.. lead.Steps, Asks("/compact", 5, at: 11 + after), Compacted(at: 12 + after)];
        if (reportsWork) lead.Stop = new(T0, stop, Begun: true);
        await Stopped(lead, wake, 2);
        Assert.True(await Stopped(lead, wake, 5));
        Assert.Equal(WakeReason.Stopped, await lead.Holds());
        Assert.Equal([new(Session, 4)], lead.Stops);
        // Another command's end begins a turn.
        lead.Steps = [.. lead.Steps, Ended("done", task: 9, at: 30), Reply("ok", at: 31)];
        lead.Carrier.Tell(new(true, [], [One]));
        Assert.Equal((StandbyWork.Ready, AgyStopHook.Nothing), (lead.Sheet.Work, lead.Ends()));
        Assert.True(await Stopped(lead, wake, 60));
        // The user's message ends it.
        lead.Steps = [.. lead.Steps, Asks("on", 9, at: 80), Reply("ok", at: 81)];
        Assert.Contains(AgyStopHook.CollectReason, JsonNode.Parse(lead.Ends())!["reason"]!.GetValue<string>());
        Assert.False(await Stopped(lead, wake, 60));
        Assert.Empty(lead.Stops);
    }

    /// <summary>With no stop before it the user's compaction stops nothing, and is not told as a message either.</summary>
    [Fact]
    public void TheUsersCompaction_IsNoMessage()
    {
        var before = Turn(Asks("go", 4, at: 1), Reply("ok"));
        var turn = Turn(Asks("go", 4, at: 1), Reply("ok"), Asks("/compact", 5, at: 6), Compacted());
        Assert.Equal((AgyTurnState.Ended, (false, 0L), 4L, T0.AddSeconds(1)), (turn.State, turn.User, turn.Asked, turn.AskedAt));
        Assert.Equal((before.User, before.Asked, before.AskedAt), (turn.User, turn.Asked, turn.AskedAt));
        Assert.Null(Turn(Compacts, Compacted()).User);
    }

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
        using var lead = new Lead(AppsPace, Parked);
        var command = lead.Command();
        Assert.Null(await lead.Holds());
        var (pressed, byItself) = (new WakeMessage(WakeMessage.NewId(), Pressed: true), new WakeMessage(WakeMessage.NewId()));
        bool Known(WakeMessage wake, string conversation = Session) => IssuedWakes.In(lead.Data, conversation)(wake.Id) is not null;
        Assert.False(Known(pressed));
        var (sent, became) = Send(lead, pressed);
        Assert.Equal(pressed.Text, (await command.WaitAsync(Soon)).Words);
        Assert.True(Known(pressed) && Known(pressed, Session.ToUpperInvariant()));
        Assert.False(Known(pressed, Other) || Known(byItself));
        lead.Steps = [.. Parked, Ended(pressed.Text)];
        Assert.Null(await sent.WaitAsync(Soon));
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
        Assert.Equal(sent.Text, (await command.WaitAsync(Soon)).Words);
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
        Assert.Equal(sent.Text, (await command.WaitAsync(Soon)).Words);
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
        Assert.Equal(next.Text, (await command.WaitAsync(Soon)).Words);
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
        using var lead = new Lead(AppsPace, Parked);
        var command = lead.Command();
        Assert.Null(await lead.Holds());
        var (sent, became) = Send(lead, Wake);
        var ended = await command.WaitAsync(Soon);
        Assert.Equal((StandbyEnd.Ready, Wake.Text), (ended.End, ended.Words));
        // The one before, another command's end, the words quoted by the user or by the model, or another wake: none is this one.
        foreach (var other in new object[][] { [Ended("done")], [Ended(StandbyCommand.Words(StandbyEnd.Replaced))], [User(Wake.Text), Reply(Wake.Text)], [Ended(new WakeMessage(WakeMessage.NewId()).Text)], [Ended("[" + Wake.Id + "]")] })
        {
            lead.Steps = [.. Parked, .. other];
            await lead.Holds();
            Assert.Empty(became);
        }
        lead.Steps = [.. Parked, Ended(Wake.Text)];
        Assert.Null(await sent.WaitAsync(Soon));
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
        Assert.Equal(StandbyEnd.Closed, (await command.WaitAsync(Soon)).End);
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
        Assert.Equal(WakeReason.EvidenceChanged, await sent.WaitAsync(Soon));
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
        var command = lead.Command();
        await lead.Holds();
        lead.LooksOnceOver = command;
        var (sent, became) = Send(lead, Wake);
        Assert.Null(await sent.WaitAsync(Soon));
        Assert.Equal([WakeState.NotTaken], became);
        lead.Steps = [.. Parked, Ended(Wake.Text)];
        await lead.Holds();
        await lead.Holds();
        Assert.Equal([WakeState.NotTaken, WakeState.Taken], became);
        // Stopped by the user meanwhile, agy keeps it back.
        lead.Steps = [.. Parked, User("on"), Reply("one", "CANCELED")];
        lead.LooksOnceOver = lead.Command();
        var (_, kept) = Send(lead, new(WakeMessage.NewId()));
        Assert.True(SpinWait.SpinUntil(() => { lock (kept) return kept.Count > 0; }, Soon));
        Assert.Equal([WakeState.Stopped], kept);
    }

    /// <summary>With the core every lead's wake goes through: what is given back costs nothing and goes again, and one that was sent never does.</summary>
    [Fact]
    public async Task WithTheCore_WhatIsGivenBackGoesAgain_AndWhatWasSentDoesNot()
    {
        using var lead = new Lead(AppsPace, Parked);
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
        Assert.Equal(second.Message.Text, (await command.WaitAsync(Soon)).Words);
        lead.Steps = [.. Parked, Ended(second.Message.Text), Calls("run_command"), Runs(task: 5), Reply("WOKEN")];
        Assert.Null(await sent.WaitAsync(Soon));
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
