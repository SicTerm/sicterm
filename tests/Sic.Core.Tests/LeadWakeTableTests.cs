using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// One table for every agent SicTerm wakes: what a lead's results do as the user stops it, writes, goes to another conversation and back, or starts SicTerm again. Each agent's own carrier
/// reads its agent's own records here, and the one core decides (<see cref="LeadWake"/>).
/// </summary>
public sealed class LeadWakeTableTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 5, 0, 0, TimeSpan.Zero);
    private const string Goes = "a wake";

    /// <summary>What a lead's user, and the lead by itself, did.</summary>
    public enum Did { Turn, Esc, OwnTurn, New, Back, Question, Restart }

    /// <param name="Itself">What becomes of a result that is ready then, by itself.</param>
    /// <param name="Clicked">And on Resume lead.</param>
    /// <param name="Firm">The same for an agent that takes no wake after a stop, whoever sends it.</param>
    public sealed record Row(string Name, Did[] Steps, string Itself, string Clicked, string? Firm = null, WakeBudget Budget = WakeBudget.Ok) { public override string ToString() => Name; }

    private static readonly Row[] Rows =
    [
        new("at rest", [Did.Turn], Goes, Goes),
        new("after Esc", [Did.Turn, Did.Esc], WakeReason.Stopped, Goes, WakeReason.Stopped),
        new("after Esc and a turn that began by itself", [Did.Turn, Did.Esc, Did.OwnTurn], WakeReason.Stopped, Goes),
        new("after Esc and a message", [Did.Turn, Did.Esc, Did.Turn], Goes, Goes),
        new("after /new and a message", [Did.Turn, Did.New], WakeReason.OtherConversation, WakeReason.OtherConversation),
        new("back in the conversation", [Did.Turn, Did.New, Did.Back], Goes, Goes),
        new("a question is open", [Did.Turn, Did.Question], WakeReason.Blocked, WakeReason.Blocked),
        new("the budget is not read", [Did.Turn], WakeReason.BudgetUnknown, Goes, Budget: WakeBudget.Unknown),
        new("SicTerm started again", [Did.Turn, Did.Restart], Goes, Goes),
        new("SicTerm started again after Esc", [Did.Turn, Did.Esc, Did.Restart], WakeReason.Stopped, Goes, WakeReason.Stopped)
    ];

    public static TheoryData<string, Row> Table
    {
        get
        {
            var table = new TheoryData<string, Row>();
            foreach (var agent in new[] { "claude", "codex", "opencode", "agy" }) foreach (var row in Rows) table.Add(agent, row);
            return table;
        }
    }

    [Theory]
    [MemberData(nameof(Table), DisableDiscoveryEnumeration = true)]
    public async Task ALeadIsWoken_ByTheSameRules_WhicheverItsAgent(string agent, Row row)
    {
        ArgumentNullException.ThrowIfNull(row);
        using var lead = LeadOf(agent);
        var wake = new LeadWake(new());
        string? of = null;
        foreach (var step in row.Steps)
        {
            lead.Now = lead.Now.AddMinutes(1);
            if (step == Did.Restart)
            {
                lead.Restart();
                wake = new(new());
            }
            else lead.Do(step);
            // Looked at after each step, as SicTerm does.
            lead.Now = lead.Now.AddSeconds(30);
            await wake.AskAsync(lead.Carrier, default, clock: () => lead.Now);
            // Started in the first turn.
            of ??= lead.Carrier.Conversation;
        }
        Assert.NotNull(of);
        foreach (var pressed in new[] { false, true })
        {
            var hold = await wake.AskAsync(lead.Carrier, default, () => Task.FromResult(row.Budget), () => lead.Now);
            var facts = new WakeFacts
            {
                DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true, Carrier = hold, Budget = wake.Budget, Blocked = lead.Blocked
            }.In(lead.Carrier.Conversation, wake.Ledger, [(new("child", 7, "turn_1"), false, of)]);
            // A click waits for no further results.
            if (!pressed) wake.Evaluate(facts, lead.Now);
            var decided = wake.Evaluate(facts, lead.Now + TeamWake.Coalesce, pressed);
            if (decided.Wake is { } sent) wake.GiveBack(sent);
            var found = decided.Wake is not null ? Goes : decided.Hold?.Reason == CodexWakeReason.QueueHeld ? WakeReason.Stopped : decided.Hold?.Reason;
            Assert.Equal(!pressed ? row.Itself : lead.KeepsBack(row) ?? row.Clicked, found);
        }
    }

    private static Lead LeadOf(string agent) => agent switch { "claude" => new ClaudeLead(), "codex" => new Codex(), "opencode" => new OpenCode(), _ => new Agy() };

    /// <summary>What a conversation of the lead's pane gets of a sub-agent an earlier turn started: all of it, or only its close.</summary>
    public static TheoryData<string, string, Did[], bool> Whose
    {
        get
        {
            var table = new TheoryData<string, string, Did[], bool>();
            foreach (var agent in new[] { "claude", "codex", "opencode", "agy" })
            {
                table.Add(agent, "in the same conversation", [Did.Turn], true);
                table.Add(agent, "after Esc", [Did.Turn, Did.Esc], true);
                table.Add(agent, "started again in the same conversation", [Did.Turn, Did.Restart, Did.Turn], true);
                table.Add(agent, "after /new", [Did.Turn, Did.New], false);
                table.Add(agent, "in the new one, after Esc", [Did.Turn, Did.New, Did.Esc], false);
                table.Add(agent, "back in the conversation", [Did.Turn, Did.New, Did.Back], true);
            }
            return table;
        }
    }

    [Theory]
    [MemberData(nameof(Whose), DisableDiscoveryEnumeration = true)]
    public async Task ASubAgent_IsOfTheConversationThatStartedIt_WhicheverItsLeadsAgent(string agent, string when, Did[] steps, bool here)
    {
        ArgumentNullException.ThrowIfNull(steps);
        using var lead = LeadOf(agent);
        string? of = null;
        foreach (var step in steps)
        {
            lead.Now = lead.Now.AddMinutes(1);
            if (step == Did.Restart) lead.Restart(); else lead.Do(step);
            lead.Now = lead.Now.AddSeconds(30);
            await lead.Carrier.HoldsAsync(default);
            of ??= lead.Carrier.Conversation;
        }
        Assert.NotNull(of);
        var caller = new TeamCaller("lead", agent, IsChild: false, DirectOn: true);
        ChildFacts Child(string? startedIn, string? now) => new("child", "lead", ChildState.Idle, ChildControl.Lead) { Elsewhere = TeamWake.IsElsewhere(startedIn, now) };
        Func<bool, TeamCaller, ChildFacts?, TeamDecision>[] taking = [TeamPolicy.Observe, TeamPolicy.Send, TeamPolicy.EndTurn];
        var now = lead.Carrier.Conversation;
        foreach (var rule in taking)
        {
            var decision = rule(true, caller, Child(of, now));
            Assert.True(decision.Allowed == here, when);
            if (!here) Assert.Equal(TeamRefusal.OtherConversation, decision.Reason);
            // Not known, on either side, it stays the lead's.
            Assert.True(rule(true, caller, Child(null, now)).Allowed && rule(true, caller, Child(of, null)).Allowed);
        }
        Assert.True(TeamPolicy.Close(true, caller, Child(of, now)).Allowed);
        // ls says so in the same cases.
        Assert.Equal(here ? null : TeamWake.StartedElsewhere, TeamWake.NotHere(of, now));
    }

    /// <summary>
    /// Direct goes off with a wake on its way: it is taken back where the agent has not taken it, and its results are free. A Claude Code lead's hook has it the moment it is sent.
    /// </summary>
    [Theory]
    [InlineData("codex")]
    [InlineData("opencode")]
    [InlineData("agy")]
    public async Task DirectOff_TakesBackAWakeOnItsWay_WhicheverItsAgent(string agent)
    {
        using var lead = LeadOf(agent);
        lead.Do(Did.Turn);
        lead.Now = lead.Now.AddMinutes(1);
        var core = new LeadWake(new());
        WakeFacts Facts(WakeHold? hold) => new WakeFacts
        {
            DirectionOn = true, AutoWakeOn = true, Directs = true, Tools = ToolsVerdict.Connected, LeadRunning = true, Budget = WakeBudget.Ok, Carrier = hold
        }.In(lead.Carrier.Conversation, core.Ledger, [(new("child", 7, "turn_1"), false, lead.Carrier.Conversation)]);
        var facts = Facts(await core.AskAsync(lead.Carrier, default, clock: () => lead.Now));
        core.Evaluate(facts, lead.Now);
        var wake = core.Evaluate(facts, lead.Now + TeamWake.Coalesce).Wake;
        Assert.NotNull(wake);
        var goes = lead.HoldsBack();
        var direct = true;
        var sending = lead.Carrier.WakeAsync(wake.Message, () => Volatile.Read(ref direct), state => core.Became(wake, state), () => true);
        await Task.Delay(200);
        Assert.Same(wake, core.InFlight);
        Volatile.Write(ref direct, false);
        lead.Carrier.TakeBack();
        // Within a few seconds, not once its time to be taken is over.
        if (await sending.WaitAsync(TimeSpan.FromSeconds(8)) is not null) core.GiveBack(wake);
        for (var tries = 0; core.InFlight is not null && tries < 800; tries++) await Task.Delay(10);
        Assert.Null(core.InFlight);
        Assert.True(goes());
        // Direct on again, its results wake the lead.
        core.Evaluate(facts, lead.Now + TimeSpan.FromMinutes(2));
        Assert.Equal(wake.Keys, core.Evaluate(facts, lead.Now + TimeSpan.FromMinutes(3)).Wake?.Keys);
    }

    /// <summary>
    /// Whose a sub-agent is, as its record has it over a restart of SicTerm: the conversation its lead's carrier told of, and not the one the pane is still linked to; and nobody's while that is not
    /// known, however the lead goes on after the restart.
    /// </summary>
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("opencode")]
    [InlineData("agy")]
    public async Task WhoseASubAgentIs_IsAfterARestartWhatItWasBefore_WhicheverItsLeadsAgent(string agent)
    {
        using var lead = LeadOf(agent);
        // The pane goes on being linked to the one it was started with.
        var linked = new SavedConversation(agent, agent == "opencode" ? "ses_d7f933f01ffex2a4FLV4XmTJn7" : "01a2a686-1111-7222-8333-444444444444", @"C:\h\lead");
        var builder = new AgentDefinition("codex", "codex", "codex", [], @"C:\h\codex");
        var turns = new ChildTurns(AgentAdapters.Of("codex").TurnSignal);
        turns.Begin(new("m4n5pq"));
        SavedTeam Started() => SavedTeamTests.Record(builder, TeamProfiles.Defaults().First(item => item.Agent == "codex"), @"C:\work") with { Lead = linked.Told(lead.Carrier, lead.Carrier.Conversation) };
        SavedTeam Later(SavedTeam record, string? owner) => record.Now(linked.Told(lead.Carrier, owner), record.Child with { SessionId = SavedTeamTests.Session }, turns);
        SavedTeam Read(SavedTeam record) => JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(new SavedPane(record.PaneId, "codex", "Builder", @"C:\work", @"C:\h\codex") { Team = record }))!.Team!;
        async Task Do(Did step)
        {
            lead.Now = lead.Now.AddMinutes(1);
            if (step == Did.Restart) lead.Restart(); else lead.Do(step);
            lead.Now = lead.Now.AddSeconds(30);
            await lead.Carrier.HoldsAsync(default);
        }

        // Before anything told of one. A Claude Code lead without SicTerm's hooks stays so, and its pane's link is all there is.
        Assert.Null(lead.Carrier.Conversation);
        var unknown = Read(Later(Started(), null));
        Assert.Equal(agent == "claude" ? linked.SessionId : null, unknown.Lead.SessionId);

        await Do(Did.Turn);
        var first = lead.Carrier.Conversation;
        Assert.NotNull(first);
        var known = Started();
        Assert.Equal(first, known.Lead.SessionId);
        // Learned within the turn that started it, it is in the record from then on.
        if (agent != "claude") Assert.Equal(first, Read(Later(unknown, first)).Lead.SessionId);

        // The lead goes on to another before SicTerm ends: neither record takes that one.
        await Do(Did.New);
        var second = lead.Carrier.Conversation;
        Assert.NotEqual(first, second);
        (known, unknown) = (Read(Later(known, first)), Read(Later(unknown, null)));
        Assert.Equal(first, known.Lead.SessionId);
        await Do(Did.Restart);
        await Do(Did.Turn);
        Assert.Equal(second, lead.Carrier.Conversation);
        Assert.True(TeamWake.IsElsewhere(known.Lead.SessionId, lead.Carrier.Conversation));
        RejoinDecision Joins(SavedTeam record)
        {
            var now = linked with { SessionId = lead.Carrier.Conversation };
            return TeamRejoin.Conversations(record, new(record.PaneId, record.Child, Running: true, Tells: false), [new(record.LeadPaneId, now, Running: true, Tells: true, now.SessionId)]);
        }
        Assert.Equal((RejoinVerdict.Not, TeamRejoin.LeadElsewhere), (Joins(known).Verdict, Joins(known).Reason));
        await Do(Did.Back);
        Assert.False(TeamWake.IsElsewhere(known.Lead.SessionId, lead.Carrier.Conversation));
        Assert.Equal(RejoinVerdict.Join, Joins(known).Verdict);
        if (agent != "claude") Assert.Equal((RejoinVerdict.Not, "which conversation its lead was in was not known"), (Joins(unknown).Verdict, Joins(unknown).Reason));
    }

    /// <summary>One lead with its agent's own records, written as the agent does.</summary>
    private abstract class Lead : IDisposable
    {
        protected string Folder { get; } = Directory.CreateTempSubdirectory("sic-wake-table-").FullName;
        public DateTimeOffset Now { get; set; } = T0;
        public IWakeCarrier Carrier { get; protected set; } = null!;
        /// <summary>The pane shows a prompt, for an agent whose carrier leaves that to it.</summary>
        public bool Blocked { get; protected set; }
        protected string At(double after = 0) => Now.AddSeconds(after).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        protected static void Add(string path, params object[] records) => File.AppendAllText(path, string.Concat(records.Select(record => JsonSerializer.Serialize(record) + "\n")));
        public abstract void Do(Did step);
        /// <summary>SicTerm, and the agent with it, ends and starts again in the conversation it was in.</summary>
        public abstract void Restart();
        /// <summary>What a click finds with an agent that takes no wake after a stop.</summary>
        public virtual string? KeepsBack(Row row) => null;
        /// <summary>From now on the agent does not take what it is sent; gives whether that is taken back.</summary>
        public virtual Func<bool> HoldsBack() => throw new NotSupportedException();

        public virtual void Dispose()
        {
            Carrier.End();
            Directory.Delete(Folder, recursive: true);
        }
    }

    private sealed class ClaudeLead : Lead
    {
        private const string First = "11111111-2222-4333-8444-555555555555", Second = "66666666-7777-4888-9999-000000000000";
        private string _in = First;

        public ClaudeLead() => Restart();

        private string PathOf(string session) => Path.Combine(Folder, session + ".jsonl");
        private long Ticks() => (long)((Now - T0).TotalSeconds * Stopwatch.Frequency) + 1;
        private LeadWaiters Hooks => (LeadWaiters)Carrier;

        public override void Restart()
        {
            var users = new ClaudeUserLog();
            Carrier = new LeadWaiters(_in, report => TranscriptTail.ClaudeRest(new TranscriptSource(PathOf(report.Session))), Ticks, report => users.Of(PathOf(report.Session)));
            if (File.Exists(PathOf(_in))) Hook(LeadHook.Resume);
        }

        private void Hook(LeadHook hook)
        {
            Now = Now.AddSeconds(1);
            Hooks.Arrive(new(hook, _in, null, Ticks(), 4242));
        }

        private object User(object content, string kind) => new { type = "user", timestamp = At(), origin = new { kind }, message = new { role = "user", content } };
        private object[] Reply() => [new { type = "assistant", timestamp = At(1), message = new { role = "assistant", content = new[] { new { type = "text", text = "Done." } } } }, new { type = "system", subtype = "turn_duration", timestamp = At(1), durationMs = 1200 }];

        public override void Do(Did step)
        {
            if (step == Did.New) (_in, step) = (Second, Did.Turn);
            else if (step == Did.Back)
            {
                _in = First;
                Hook(LeadHook.Resume);
                return;
            }
            Hook(LeadHook.Prompt);
            Add(PathOf(_in), User("go", step == Did.OwnTurn ? "task-notification" : "human"));
            if (step == Did.Esc) Add(PathOf(_in), new { type = "user", timestamp = At(1), message = new { role = "user", content = new[] { new { type = "text", text = "[Request interrupted by user]" } } } });
            else if (step == Did.Question) Blocked = true;
            else
            {
                Add(PathOf(_in), Reply());
                Hook(LeadHook.Stop);
            }
        }
    }

    private sealed class Codex : Lead
    {
        private const string First = "01a2a684-f494-73d2-9828-7a05562b8269", Second = "01a2a685-76f1-7e22-aec8-f947edd77802";
        private readonly Dictionary<string, int> _records = [];
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _queue = new();
        private string _in = First, _mark = "";
        private string? _linked;
        private DateTimeOffset _launched;

        public Codex() => Launch();

        private void Launch()
        {
            (_launched, _mark) = (Now, TeamSkill.NewMark());
            var carrier = new CodexCarrier(new CodexWakes(Folder))
            {
                Supported = (_, _) => Task.FromResult<bool?>(true),
                Send = (_, _, message) => { _queue.TryAdd(message, true); return Task.FromResult(CodexQueueOutcome.Queued); },
                TakeBack = (_, _, message, _) => { _queue.TryRemove(message, out var _); return Task.FromResult(CodexTakeBack.TakenBack); }
            };
            Carrier = new CodexLead(carrier, () => new(new(Folder, _mark, _launched, _linked, null, new HashSet<string>()),
                () => new("C:\\codex\\codex.exe", new("CODEX_HOME", null)), CancellationToken.None));
        }

        public override void Restart()
        {
            _linked = _in;
            Launch();
        }

        private void Write(string type, object payload, double after = 0)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Folder, "sessions", "2026", "12", "24")).FullName, "rollout-2026-12-24T05-00-00-" + _in + ".jsonl");
            Add(path, new { timestamp = At(after), ordinal = _records[_in] = _records.GetValueOrDefault(_in, -1) + 1, type, payload });
        }

        public override void Do(Did step)
        {
            // Resumed: a new launch of the pane, with nothing written in it yet.
            if (step == Did.Back)
            {
                _in = First;
                Restart();
                return;
            }
            if (step == Did.New) (_in, step) = (Second, Did.Turn);
            if (!_records.ContainsKey(_in))
            {
                Write("session_meta", new { id = _in, timestamp = At(), cwd = "C:\\work", source = "cli", thread_source = "user" });
                Write("world_state", new { full = true, state = new { tools = new { mcp__sicterm = "# SicTeams [" + _mark + "]" } } });
            }
            Write("event_msg", new { type = "task_started", turn_id = "t", turn_attribution = new { turn_id = "t", turn_trigger = step == Did.OwnTurn ? "agent" : "user" } });
            Write("event_msg", new { type = "item_completed", item = new { type = "UserMessage", content = new[] { new { type = "text", text = "go" } } } }, 0.1);
            if (step == Did.Question) Blocked = true;
            else Write("event_msg", new { type = step == Did.Esc ? "turn_aborted" : "task_complete", turn_id = "t" }, 1);
        }

        public override Func<bool> HoldsBack() => () => _queue.IsEmpty;

        public override string? KeepsBack(Row row) => row.Firm ?? (row.Itself == WakeReason.Stopped ? WakeReason.Stopped : null);
    }

    private sealed class OpenCode : Lead
    {
        private const string First = "ses_d7f933f01ffex2a4FLV4XmTJn9", Second = "ses_d7f933f01ffex2a4FLV4XmTJn0", Link = "0123456789abcdef";
        private const int Pid = 4242;
        private readonly Dictionary<string, LeadUser> _users = [];
        private string _in = First;
        private OpenCodeTurn _turn = OpenCodeTurn.Unknown;
        private OpenCodeWaiter? _waiter;

        public OpenCode() => Restart();

        /// <summary>The plugin of the new process has of the last turn what OpenCode kept: that it was stopped, and when.</summary>
        public override void Restart()
        {
            Carrier = new OpenCodeLink(Now, null, () => Now);
            ((OpenCodeLink)Carrier).Prove(Link, Pid, true);
            var stopped = _turn == OpenCodeTurn.Stopped ? _users[_in].StoppedAt : null;
            _users.Clear();
            if (_turn == OpenCodeTurn.Unknown) return;
            _users[_in] = new(stopped, null);
            Report();
        }

        private void Report(bool asking = false)
        {
            var user = _users.GetValueOrDefault(_in);
            var link = (OpenCodeLink)Carrier;
            Assert.True(link.Report(OpenCodeWake.Read(new()
            {
                ["link"] = Link, ["support"] = "ok", ["session"] = _in, ["turn"] = _turn.ToString().ToLowerInvariant(), ["asking"] = asking,
                ["stopped"] = user.StoppedAt?.ToUnixTimeMilliseconds(), ["wrote"] = user.WroteAt?.ToUnixTimeMilliseconds()
            }, Pid)!));
            _waiter = link.Wait(Link, Pid);
        }

        /// <summary>The plugin has the wake, and looks at the session before it asks whether that may go.</summary>
        public override Func<bool> HoldsBack()
        {
            var (link, waiter) = ((OpenCodeLink)Carrier, _waiter!);
            return () =>
            {
                Assert.False(link.MaySend(Link, Pid, waiter.Answer.Result!.Id));
                // It opens its next call as soon as it has one.
                Report();
                return true;
            };
        }

        public override void Do(Did step)
        {
            // Another session of the pane's is known once the user writes there.
            if (step is Did.New or Did.Back) (_in, step) = (step == Did.New ? Second : First, Did.Turn);
            if (step != Did.OwnTurn) _users[_in] = _users.GetValueOrDefault(_in) with { WroteAt = Now };
            _turn = OpenCodeTurn.Working;
            Report(asking: step == Did.Question);
            if (step == Did.Question) return;
            _turn = step == Did.Esc ? OpenCodeTurn.Stopped : OpenCodeTurn.Idle;
            if (step == Did.Esc) _users[_in] = _users[_in] with { StoppedAt = Now.AddSeconds(1) };
            Report();
        }
    }

    /// <summary>Its waiting command is started again by each turn of its own, and in the conversation gone back to.</summary>
    private sealed class Agy : Lead
    {
        private const string First = "11111111-1111-4111-8111-111111111111", Second = "22222222-2222-4222-8222-222222222222";
        private readonly string _pane = Guid.NewGuid().ToString("N");
        private readonly CancellationTokenSource _stop = new();
        private StandbyHost _host = null!;
        private FileStream? _asleep;
        private string _in = First;

        public Agy() => Restart();

        private string PathOf(string session) => Path.Combine(Folder, session + ".jsonl");

        public override void Restart()
        {
            (Carrier as AgyStandby)?.End();
            _host = new(Folder, _pane);
            Carrier = new AgyStandby(_host, () => Task.FromResult<AgySeen?>(new(_in, AgyTurn.Read(PathOf(_in), IssuedWakes.In(Folder, _in)))), () => true, _ => { }, () => Now);
            if (File.Exists(PathOf(_in))) Standby();
        }

        private void Standby()
        {
            if (_host.Waiting(_in)) return;
            var conversation = _in;
            _ = Task.Factory.StartNew(() => StandbyCommand.Wait(Folder, _pane, conversation, TimeSpan.FromMinutes(5), _stop.Token, TimeSpan.FromMilliseconds(100)), TaskCreationOptions.LongRunning);
            Assert.True(SpinWait.SpinUntil(() => _host.Waiting(conversation), TimeSpan.FromSeconds(15)));
        }

        private object Reply(string status = "DONE", string[]? calls = null) => new { source = "MODEL", type = "PLANNER_RESPONSE", status, created_at = At(1), content = "ok", tool_calls = (calls ?? []).Select(name => new { name }) };

        public override void Do(Did step)
        {
            var moves = step is Did.Back or Did.New;
            if (moves) (_in, step) = (step == Did.Back ? First : Second, Did.Turn);
            Add(PathOf(_in), step == Did.OwnTurn ? new { source = "SYSTEM", type = "SYSTEM_MESSAGE", status = "DONE", created_at = At(), content = "a task ended" }
                : new { source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", created_at = At(), content = "go" });
            Add(PathOf(_in), step switch { Did.Esc => Reply("CANCELED"), Did.Question => Reply(calls: ["ask_question"]), _ => Reply() });
            // As its first answer from SicTerm does: until SicTerm knows, a command waits in none it left.
            if (moves) Assert.True(Carrier.HoldsAsync(default).Wait(TimeSpan.FromSeconds(5)));
            Standby();
        }

        public override string? KeepsBack(Row row) => row.Firm;

        /// <summary>As a command that sleeps with the PC: it holds its place, and sees nothing.</summary>
        public override Func<bool> HoldsBack()
        {
            _stop.Cancel();
            Assert.True(SpinWait.SpinUntil(() => !_host.Waiting(_in), TimeSpan.FromSeconds(15)));
            _asleep = StandbyFiles.Open(StandbyFiles.Seat(Folder, _pane));
            Assert.True(StandbyFiles.Hold(_asleep, _in));
            return () => _host.Released is null;
        }

        public override void Dispose()
        {
            _asleep?.Dispose();
            _stop.Cancel();
            Carrier.End();
            for (var tries = 0; ; tries++)
                try { base.Dispose(); return; }
                catch (IOException) when (tries < 50) { Thread.Sleep(50); }
        }
    }
}
