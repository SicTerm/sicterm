using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Sic.App;
using Sic.Core.Consult;
using Sic.Core.Sessions;
using Sic.Core.Sessions.Live;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What an app view reads of a pane's conversation, from its being seen to its being covered, and how that comes to the rows it shows. The window is a queue the test empties.</summary>
public sealed class HybridFeedLeaseTests : IDisposable
{
    private const string Session = "5d0c5c0e-8a51-4a0b-9f0e-3c1f0f7f0a01", Other = "5d0c5c0e-8a51-4a0b-9f0e-3c1f0f7f0a02";

    private readonly string _home = Path.Combine(Path.GetTempPath(), "sic-lease-" + Guid.NewGuid().ToString("N"));
    private readonly SessionController _pane = new(Session);

    public HybridFeedLeaseTests() => _pane.BeginRun(null);

    public void Dispose()
    {
        _pane.ReleaseFeed();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    /// <summary>A conversation the test writes. It gives what is written until it is told that the agent has exited, and all of it then.</summary>
    private sealed class Script(SessionStamp stamp) : ILiveEventSource
    {
        private readonly Channel<LiveEvent> _events = Channel.CreateUnbounded<LiveEvent>();
        private long _number;
        public bool Reading { get; private set; }
        public bool Disposed { get; private set; }
        public Exception? Fails { get; init; }
        public HybridLiveSource Source => new(this, () => _events.Writer.TryComplete(Fails));

        public Script Say(LivePayload payload, string? turn = "t")
        {
            _events.Writer.TryWrite(new(stamp, ++_number, turn, null, payload));
            return this;
        }

        public Script Says(string id, string text) => Say(new BlockChanged(id, BlockKind.AssistantText, BlockChange.Finish, text));

        public void Fail() => _events.Writer.TryComplete(Fails);

        public async IAsyncEnumerable<LiveEvent> ReadAsync([EnumeratorCancellation] CancellationToken stop)
        {
            Reading = true;
            await foreach (var live in _events.Reader.ReadAllAsync(stop)) yield return live;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The window's thread: what is put to it runs when the test says so.</summary>
    private sealed class Window
    {
        private readonly Queue<Action> _waiting = new();
        public int Waiting { get { lock (_waiting) return _waiting.Count; } }
        public bool Post(Action action) { lock (_waiting) _waiting.Enqueue(action); return true; }

        public void Run()
        {
            while (true)
            {
                Action next;
                lock (_waiting) { if (!_waiting.TryDequeue(out next!)) return; }
                next();
            }
        }

        public async Task UntilAsync(Func<bool> held, string what)
        {
            for (var look = 0; look < 1000; look++)
            {
                Run();
                if (held()) return;
                await Task.Delay(10);
            }
            Assert.Fail("Not in ten seconds: " + what);
        }
    }

    private HybridLiveTarget Target(string session = Session) => new("claude", _home, session, _pane.CurrentStamp);

    private static IReadOnlyList<string> Texts(AppTranscriptModel model) => [.. model.Rows.Cast<AppRow>().Select(row => row.Text)];

    private static async Task UntilAsync(Func<bool> held, string what) => await new Window().UntilAsync(held, what);

    [Fact]
    public async Task ActivateFeed_ManyTimesInARow_LeavesOnlyTheLastReading()
    {
        var scripts = new List<Script>();
        var leases = new List<HybridFeedLease>();
        for (var flip = 0; flip < 50; flip++)
        {
            var target = Target();
            var lease = _pane.ActivateFeed(target, () => target, wanted => { var script = new Script(wanted.Stamp).Says("a", "said"); lock (scripts) scripts.Add(script); return script.Source; });
            leases.Add(lease);
            lease.Start();
            if (flip % 3 == 0) await Task.Yield();
            if (flip < 49 && flip % 2 == 0) _pane.ReleaseFeed();
        }
        await Task.WhenAll(leases.SkipLast(1).Select(lease => lease.Completion)).WaitAsync(TimeSpan.FromSeconds(10));
        await UntilAsync(() => leases[^1].Phase == FeedPhase.Reading, "the last one reads");
        Assert.All(leases.SkipLast(1), lease => Assert.Equal((FeedPhase.Released, false), (lease.Phase, lease.IsCurrent)));
        Assert.True(leases[^1].IsCurrent);
        Assert.Equal(leases.Select(lease => lease.Generation), leases.Select(lease => lease.Generation).Distinct().Order());
        lock (scripts) Assert.Single(scripts, script => !script.Disposed);
    }

    [Fact]
    public void IsCurrent_AfterAnotherRunAnotherConversationOrAnotherHome_IsFalse()
    {
        HybridLiveTarget? now = Target();
        var lease = _pane.ActivateFeed(now, () => now, static _ => null);
        Assert.True(lease.IsCurrent);
        now = now with { Home = _home + "-other" };
        Assert.False(lease.IsCurrent);
        now = null;
        Assert.False(lease.IsCurrent);

        var target = Target();
        lease = _pane.ActivateFeed(target, () => target, static _ => null);
        Assert.True(lease.IsCurrent);
        _pane.InConversation(Other);
        Assert.False(lease.IsCurrent);

        target = Target(Other);
        lease = _pane.ActivateFeed(target, () => target, static _ => null);
        Assert.True(lease.IsCurrent);
        _pane.BeginRun(null);
        Assert.False(lease.IsCurrent);
    }

    [Fact]
    public async Task Binding_OfAPaneInAnotherConversation_ShowsNothingOfThisOne()
    {
        var (window, model, target) = (new Window(), new AppTranscriptModel(), Target());
        var script = new Script(target.Stamp).Says("a", "before");
        var lease = _pane.ActivateFeed(target, () => target, _ => script.Source);
        using var binding = new AppFeedBinding(lease, model, window.Post, () => { });
        lease.Start();
        await window.UntilAsync(() => model.Rows.Count == 1, "the first row");
        _pane.InConversation(Other);
        script.Says("b", "after");
        await window.UntilAsync(() => binding.Voided, "the reading is void");
        Assert.Equal(["before"], Texts(model));
        await binding.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Dispose_OfABinding_VoidsWhatAlreadyWaitsForTheWindow()
    {
        var (window, model, target) = (new Window(), new AppTranscriptModel(), Target());
        var lease = _pane.ActivateFeed(target, () => target, _ => new Script(target.Stamp).Says("a", "late").Source);
        var binding = new AppFeedBinding(lease, model, window.Post, () => { });
        window.Run();
        lease.Start();
        // The phase, and then the snapshot.
        for (var look = 0; look < 1000 && window.Waiting < 2; look++) await Task.Delay(10);
        Assert.True(window.Waiting >= 2);
        binding.Dispose();
        window.Run();
        Assert.Empty(model.Rows);
        await binding.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Start_WithNoRecordYet_LooksEverMoreRarely_AndNotAtAllOnceReleased()
    {
        var (time, target, looks) = (new ManualTime(), Target(), 0);
        var lease = _pane.ActivateFeed(target, () => target, _ => { Interlocked.Increment(ref looks); return null; }, time);
        await Task.Delay(50);
        Assert.Equal(0, Volatile.Read(ref looks));
        lease.Start();
        foreach (var (wait, index) in HybridFeedLease.Waits.Append(HybridFeedLease.Waits[^1]).Select((wait, index) => (wait, index)))
        {
            await UntilAsync(() => time.IsWaiting(wait) && Volatile.Read(ref looks) == index + 1, "look " + (index + 1));
            Assert.Equal((FeedPhase.Waiting, index + 1), (lease.Phase, lease.Misses));
            time.Advance(wait);
        }
        await UntilAsync(() => Volatile.Read(ref looks) == HybridFeedLease.Waits.Count + 2 && time.IsWaiting(HybridFeedLease.Waits[^1]), "one more look");
        _pane.ReleaseFeed();
        await lease.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        var before = Volatile.Read(ref looks);
        time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(50);
        Assert.Equal((before, FeedPhase.Released), (Volatile.Read(ref looks), lease.Phase));
        Assert.Null(_pane.Feed);
    }

    [Fact]
    public async Task ReleaseFeed_WhileItReads_DisposesTheReaderAndEndsWhoeverListens()
    {
        var target = Target();
        var script = new Script(target.Stamp).Says("a", "said");
        var lease = _pane.ActivateFeed(target, () => target, _ => script.Source);
        lease.Start();
        await UntilAsync(() => script.Reading && lease.Feed.Sequence == 1, "it reads");
        using var listening = lease.Feed.Subscribe();
        _pane.ReleaseFeed();
        await lease.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        script.Says("b", "after");
        await foreach (var _ in listening.ReadAllAsync()) Assert.Fail("Something was given after the release.");
        Assert.Equal((true, 1L, FeedPhase.Released), (script.Disposed, lease.Feed.Sequence, lease.Phase));
        // Never again, whoever asks.
        lease.Start();
        Assert.Equal(FeedPhase.Released, lease.Phase);
    }

    [Fact]
    public async Task Finish_ShowsAllThatWasWritten_AndThenEnds()
    {
        var (window, model, target) = (new Window(), new AppTranscriptModel(), Target());
        var script = new Script(target.Stamp).Says("a", "one");
        var lease = _pane.ActivateFeed(target, () => target, _ => script.Source);
        using var binding = new AppFeedBinding(lease, model, window.Post, () => { });
        lease.Start();
        await window.UntilAsync(() => model.Rows.Count == 1, "the first row");
        script.Says("b", "two").Says("c", "last");
        lease.Finish();
        await window.UntilAsync(() => binding.Completion.IsCompleted, "it ends by itself");
        Assert.Equal(["one", "two", "last"], Texts(model));
        Assert.Equal((FeedPhase.Finished, true, true), (lease.Phase, script.Disposed, lease.IsCurrent));
        Assert.Null(binding.Failure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task State_OfAnExitedSession_SaysThatNothingWasSaid_OnlyOnceAllOfItIsShown(bool said)
    {
        var (window, model, target) = (new Window(), new AppTranscriptModel(), Target());
        var script = new Script(target.Stamp);
        var lease = _pane.ActivateFeed(target, () => target, _ => script.Source);
        AppFeedBinding? shown = null;
        var states = new List<AppViewState>();
        AppViewState State() => AppViewStates.Of(new(Reads: true, Linked: true, Confirmed: true, IsNew: false, Exited: true), lease.Phase, lease.Misses, model.Unavailable is not null, model.Rows.Count > 0, shown?.Settled == true, shown?.Drained == true);
        using var binding = shown = new AppFeedBinding(lease, model, window.Post, () => states.Add(State()));
        lease.Start();
        await window.UntilAsync(() => binding.Settled, "the first look is shown, with nothing in it");
        states.Clear();
        // The agent writes its last, if anything, and exits, while the window is busy.
        if (said) script.Says("a", "last");
        lease.Finish();
        await lease.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await UntilAsync(() => window.Waiting > 1, "the last of it waits for the window");
        Assert.Equal((FeedPhase.Finished, true, false, AppViewState.Connecting), (lease.Phase, binding.Settled, binding.Drained, State()));
        await window.UntilAsync(() => binding.Completion.IsCompleted, "it ends");
        Assert.True(binding.Drained);
        Assert.Equal(said ? AppViewState.Exited : AppViewState.ExitedEmpty, states[^1]);
        if (said) Assert.DoesNotContain(AppViewState.ExitedEmpty, states);
    }

    [Fact]
    public async Task Finish_BeforeARecordWasFound_LooksOnceMore()
    {
        var (time, target, looks) = (new ManualTime(), Target(), 0);
        var script = new Script(target.Stamp).Says("a", "written at the very end");
        var lease = _pane.ActivateFeed(target, () => target, _ => Interlocked.Increment(ref looks) == 1 ? null : script.Source, time);
        lease.Start();
        await UntilAsync(() => time.IsWaiting(HybridFeedLease.Waits[0]), "it waits to look again");
        lease.Finish();
        await lease.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((FeedPhase.Finished, 2, 1L), (lease.Phase, looks, lease.Feed.Sequence));

        looks = 0;
        var none = _pane.ActivateFeed(target, () => target, _ => { Interlocked.Increment(ref looks); return null; }, time);
        none.Finish();
        none.Start();
        await none.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((FeedPhase.Finished, 1, 1), (none.Phase, looks, none.Misses));
    }

    [Fact]
    public async Task Start_WithAReaderThatFails_ReadsTheConversationAnew()
    {
        var (window, model, time, target) = (new Window(), new AppTranscriptModel(), new ManualTime(), Target());
        var broken = new Script(target.Stamp) { Fails = new IOException("gone") }.Says("a", "one");
        var next = new Script(target.Stamp).Says("a", "one").Says("b", "two");
        var opened = 0;
        var lease = _pane.ActivateFeed(target, () => target, _ => Interlocked.Increment(ref opened) == 1 ? broken.Source : next.Source, time);
        using var binding = new AppFeedBinding(lease, model, window.Post, () => { });
        lease.Start();
        await window.UntilAsync(() => model.Rows.Count == 1, "the first row");
        broken.Fail();
        await window.UntilAsync(() => model.Unavailable == "gone", "it says that it cannot be read");
        // What was read stands meanwhile.
        Assert.Equal(["one"], Texts(model));
        await window.UntilAsync(() => time.IsWaiting(HybridFeedLease.Waits[0]), "it waits to read again");
        time.Advance(HybridFeedLease.Waits[0]);
        await window.UntilAsync(() => model.Rows.Count == 2, "both rows");
        Assert.Equal(["one", "two"], Texts(model));
        Assert.Null(model.Unavailable);
        Assert.True(broken.Disposed);
    }

    [Fact]
    public async Task Binding_FarBehind_IsGivenASnapshot_AndMissesNothingNorShowsItTwice()
    {
        const int Rows = 100, Events = 8000;
        var (window, model, target) = (new Window(), new AppTranscriptModel(), Target());
        var script = new Script(target.Stamp).Says("first", "first");
        var lease = _pane.ActivateFeed(target, () => target, _ => script.Source);
        using var binding = new AppFeedBinding(lease, model, window.Post, () => { });
        lease.Start();
        await window.UntilAsync(() => model.Rows.Count == 1, "the first row");
        var flushes = binding.Flushes;
        // The window does nothing while more comes than may wait for it.
        for (var said = 0; said < Events; said++) script.Say(new BlockChanged("row" + said % Rows, BlockKind.AssistantText, BlockChange.Append, "x"));
        await UntilAsync(() => lease.Feed.Sequence == Events + 1, "all of it is read");
        await Task.Delay(200);
        Assert.InRange(window.Waiting, 0, 2);
        await window.UntilAsync(() => Texts(model).Sum(text => text.Length) >= "first".Length + Events, "every event");
        await Task.Delay(100);
        window.Run();
        Assert.Equal(["first", .. Enumerable.Repeat(new string('x', Events / Rows), Rows)], Texts(model));
        Assert.InRange(binding.Flushes - flushes, 1, 20);
    }

    [Fact]
    public async Task Binding_ClearsAtAReset_AndKeepsWhatItShowsWhileTheSourceIsUnavailable()
    {
        var (window, model, target) = (new Window(), new AppTranscriptModel(), Target());
        var script = new Script(target.Stamp).Says("a", "one").Says("b", "two");
        var lease = _pane.ActivateFeed(target, () => target, _ => script.Source);
        using var binding = new AppFeedBinding(lease, model, window.Post, () => { });
        lease.Start();
        await window.UntilAsync(() => model.Rows.Count == 2, "both rows");
        script.Say(new SourceUnavailable("locked"));
        await window.UntilAsync(() => model.Unavailable is not null, "it is unavailable");
        Assert.Equal(["one", "two"], Texts(model));
        script.Say(new SourceReset("cut short")).Says("c", "anew");
        await window.UntilAsync(() => model.Rows.Count == 1, "only what came after the reset");
        Assert.Equal(["anew"], Texts(model));
        Assert.Null(model.Unavailable);
    }

    [Fact]
    public async Task Binding_OfTheSameConversationReadAgain_KeepsTheRowsThatAreThere()
    {
        var (window, model, target) = (new Window(), new AppTranscriptModel(), Target());
        async Task ReadAsync(Script script, int rows)
        {
            var lease = _pane.ActivateFeed(target, () => target, _ => script.Source);
            using var binding = new AppFeedBinding(lease, model, window.Post, () => { });
            lease.Start();
            await window.UntilAsync(() => binding.Settled && model.Rows.Count == rows, rows + " rows");
        }
        await ReadAsync(new Script(target.Stamp).Says("a", "one").Says("b", "two"), 2);
        var before = model.Rows.ToList();
        ((AppRow)before[0]).Expanded = true;
        var added = 0;
        model.Added += rows => added += rows;
        await ReadAsync(new Script(target.Stamp).Says("a", "one").Says("b", "two, changed").Says("c", "three"), 3);
        Assert.Same(before[0], model.Rows[0]);
        Assert.Same(before[1], model.Rows[1]);
        Assert.Equal(["one", "two, changed", "three"], Texts(model));
        Assert.Equal((1, true), (added, ((AppRow)model.Rows[0]).Expanded));
    }

    [Fact]
    public async Task Open_ReadsClaudeCodesTranscript_FromItsAppearanceToTheAgentsExit()
    {
        var (window, model, target) = (new Window(), new AppTranscriptModel(), Target());
        static string Line(string id, string text) => JsonSerializer.Serialize(new { type = "assistant", uuid = id, sessionId = Session, message = new { id = "m" + id, model = "claude-fixture", role = "assistant", stop_reason = "end_turn", content = new[] { new { type = "text", text } } } }) + "\n";
        Assert.Null(HybridLiveSourceFactory.Open(target));
        var lease = _pane.ActivateFeed(target, () => target);
        using var binding = new AppFeedBinding(lease, model, window.Post, () => { });
        lease.Start();
        await window.UntilAsync(() => lease.Phase == FeedPhase.Waiting, "it waits for the transcript");
        var folder = Path.Combine(_home, "projects", "fixture");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Session + ".jsonl");
        File.WriteAllText(path, Line("1", "one"));
        await window.UntilAsync(() => model.Rows.Count == 1, "the first reply");
        File.AppendAllText(path, Line("2", "last"));
        lease.Finish();
        await window.UntilAsync(() => binding.Completion.IsCompleted, "it ends");
        Assert.Equal(["one", "last"], Texts(model));
        Assert.Equal((FeedPhase.Finished, "claude-fixture", false), (lease.Phase, model.Model, lease.StartsLate));
    }

    /// <summary>A history that cannot be read at first, and then holds more than a reading begins with: that something came before is said once it is known.</summary>
    [Theory]
    [InlineData("claude")]
    [InlineData("opencode")]
    [InlineData("grok")]
    public async Task StartsLate_OfAHistoryThatCanBeReadOnlyLater_IsSaidThen(string tool)
    {
        var session = tool == "opencode" ? "ses_ef18561f8ffeGZqmbqg6IknrnW" : Session;
        var target = Target() with { Tool = tool, Session = session };
        string path;
        Action mend;
        GrokSessionFixture? grok = null;
        if (tool == "claude")
        {
            path = Path.Combine(Directory.CreateDirectory(Path.Combine(_home, "projects", "fixture")).FullName, session + ".jsonl");
            File.WriteAllLines(path, Enumerable.Range(0, 50).Select(i => JsonSerializer.Serialize(new { type = "user", uuid = "u" + i, sessionId = session, message = new { role = "user", content = new string('r', 1000) } })));
        }
        else if (tool == "grok") path = (grok = GrokSessionFixture.Create(_home, session, [.. Enumerable.Range(0, 50).Select(i => new GrokFixtureTurn("Request " + i, new string('r', 1000)))])).Database;
        else
        {
            Directory.CreateDirectory(_home);
            path = Path.Combine(_home, "opencode.db");
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path + ";Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $$"""
                CREATE TABLE session_v2(id TEXT PRIMARY KEY,parent_id TEXT);
                CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,time_created INTEGER,time_updated INTEGER,data TEXT NOT NULL);
                INSERT INTO session_v2 VALUES('{{session}}',NULL);
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<50) INSERT INTO session_message SELECT 'u'||i,'{{session}}','user',i,1,1,json_object('text',printf('%.*c',1000,'r')) FROM n;
                """;
            command.ExecuteNonQuery();
        }
        // Held by another program for itself alone.
        var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        mend = held.Dispose;
        var (window, model) = (new Window(), new AppTranscriptModel());
        var lease = _pane.ActivateFeed(target, () => target, wanted => HybridLiveSourceFactory.Open(wanted, new() { SnapshotBytes = 10_000, FailuresTold = 1, Interval = TimeSpan.FromMilliseconds(20) }));
        using var binding = new AppFeedBinding(lease, model, window.Post, () => { });
        lease.Start();
        await window.UntilAsync(() => model.Unavailable is not null, "it says that it cannot be read");
        Assert.False(lease.StartsLate);
        mend();
        await window.UntilAsync(() => model.Rows.Count > 0, "it is read");
        Assert.True(lease.StartsLate);
        lease.Finish();
        await window.UntilAsync(() => binding.Completion.IsCompleted, "it ends");
        Assert.True(lease.StartsLate);
        grok?.Dispose();
    }

    [Fact]
    public async Task Open_OfATranscriptThatGoesOnWithAnotherConversation_ShowsOnlyThePanesOwn()
    {
        var (window, model, target) = (new Window(), new AppTranscriptModel(), Target());
        static string Line(string session, string id, string text) => JsonSerializer.Serialize(new { type = "user", uuid = id, sessionId = session, message = new { role = "user", content = text } }) + "\n";
        var folder = Path.Combine(_home, "projects", "fixture");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Session + ".jsonl");
        File.WriteAllText(path, Line(Session, "1", "ours"));
        var lease = _pane.ActivateFeed(target, () => target);
        using var binding = new AppFeedBinding(lease, model, window.Post, () => { });
        lease.Start();
        await window.UntilAsync(() => model.Rows.Count == 1, "the pane's own");
        File.AppendAllText(path, Line(Other, "2", "theirs"));
        await window.UntilAsync(() => model.Unavailable is not null, "it says that another conversation follows");
        lease.Finish();
        await window.UntilAsync(() => binding.Completion.IsCompleted, "it ends");
        Assert.Equal(["ours"], Texts(model));
    }

    [Fact]
    public void Prompts_AreThoseOfThePanesOwnConversation_SoThatAnothersProveNothing()
    {
        var entered = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
        static string Line(string? session, string id, object content, DateTimeOffset at, string? origin = null, bool side = false) => JsonSerializer.Serialize(new
        {
            type = "user", uuid = id, sessionId = session, isSidechain = side, timestamp = at.ToString("O"), origin = origin is null ? null : new { kind = origin }, message = new { role = "user", content }
        }) + "\n";
        var folder = Path.Combine(_home, "projects", "fixture");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Session + ".jsonl");
        var proof = new PaneProof();
        proof.Began("claude", Session, entered.AddMinutes(-5));
        proof.Entered(DraftSubmit.Text, blocked: false, entered);
        IReadOnlyList<string> Asked() => [.. HybridLiveSourceFactory.Prompts(Target()).Select(prompt => prompt.Text)];
        bool Proved() => proof.Holds(Session, HybridLiveSourceFactory.Prompts(Target()), TimeSpan.Zero);
        Assert.Empty(HybridLiveSourceFactory.Prompts(Target()));

        // Asked before the Enter, and then: another conversation's, one that names none, a sub-agent's, a hook's, and a command.
        var later = entered.AddSeconds(1);
        File.WriteAllText(path, Line(Session, "1", "before", entered.AddMinutes(-1)) + Line(null, "2", "unnamed", later) + Line(Other, "3", "theirs", later) + Line(null, "4", "after theirs", later)
            + Line(Session, "5", "a sub-agent's", later, side: true) + Line(Session, "6", "a hook's", later, "hook") + Line(Session, "7", "<command-name>/clear</command-name>", later, "human")
            + Line(Session, "8", new[] { 1 }, later));
        Assert.Equal(["before"], Asked());
        Assert.False(Proved());
        // The older reading of the same transcript, which asks for no name, takes them for the pane's.
        Assert.Contains(TranscriptTail.Messages("claude", path), message => message.Text == "theirs");
        File.AppendAllText(path, Line(Session.ToUpperInvariant(), "9", "ours", later, "human"));
        Assert.Equal(["before", "ours"], Asked());
        Assert.True(Proved());
        Assert.Empty(HybridLiveSourceFactory.Prompts(Target() with { Tool = "codex" }));
    }

    /// <summary>A pane as the test has it: what it is seen as and what is certain of it are set, and each look at its conversation is counted.</summary>
    private sealed class Pane : IAppFeedPane
    {
        private int _looks, _refreshes;
        public HybridLiveTarget? Seen { get; set; }
        public bool Certain { get; set; }
        public bool Linked { get; set; } = true;
        public bool Ended { get; set; }
        public bool Voided => false;
        public HybridFeedLease? Shown { get; private set; }
        /// <summary>How often the follower asked for a refresh, each counted once all it does is done.</summary>
        public int Refreshes => Volatile.Read(ref _refreshes);
        public int Looks => Volatile.Read(ref _looks);
        public Func<bool> Proves { get; set; } = () => false;
        /// <summary>What each look waits for before it answers: nothing, unless a test holds it.</summary>
        public Task Answers { get; set; } = Task.CompletedTask;
        public AppFeedFollower Follower { get; set; } = null!;
        public bool Holds(string session) => Certain;
        public bool Names(string session) => Linked;
        public void Read(HybridFeedLease? lease) => Shown = lease;
        public void Refresh() { Follower.Follow(); Interlocked.Increment(ref _refreshes); }

        public async Task<bool> ProvesAsync(HybridLiveTarget target)
        {
            Interlocked.Increment(ref _looks);
            await Answers;
            return Certain = Proves();
        }
    }

    [Fact]
    public async Task Follow_OnceThePageTakesTheTerminalsPlace_LooksForNothingAnyMore()
    {
        // A start under an app view whose record is not there yet, and then it fails.
        var (time, target, looks) = (new ManualTime(), Target(), 0);
        var pane = new Pane { Seen = target, Certain = true };
        pane.Follower = new AppFeedFollower(_pane, pane, _ => { Interlocked.Increment(ref looks); return null; }, time);
        pane.Follower.Follow();
        var lease = Assert.IsType<HybridFeedLease>(_pane.Feed);
        Assert.Same(lease, pane.Shown);
        await UntilAsync(() => time.IsWaiting(HybridFeedLease.Waits[0]), "it waits to look again");
        // Asked again with nothing changed, it is the same reading.
        pane.Follower.Follow();
        Assert.Same(lease, _pane.Feed);
        pane.Seen = null;
        pane.Follower.Follow();
        Assert.Null(_pane.Feed);
        Assert.Null(pane.Shown);
        await lease.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(50);
        Assert.Equal((1, FeedPhase.Released), (Volatile.Read(ref looks), lease.Phase));
    }

    [Fact]
    public async Task Follow_OfAnExitedPaneThatIsNeverCertain_LooksAFewTimes_AndNeverAgain()
    {
        var (time, target) = (new ManualTime(), Target());
        var pane = new Pane { Seen = target, Ended = true };
        pane.Follower = new AppFeedFollower(_pane, pane, static _ => null, time);
        pane.Follower.Follow();
        for (var look = 1; look < AppFeedFollower.LooksAfterExit; look++)
        {
            await UntilAsync(() => pane.Looks == look && time.IsWaiting(HybridFeedLease.Waits[look - 1]), "look " + look);
            time.Advance(HybridFeedLease.Waits[look - 1]);
        }
        await UntilAsync(() => pane.Refreshes == 1, "it gives up");
        // Covered and seen again, and refreshed as often as a pane is: none of it begins the looks anew.
        for (var refresh = 0; refresh < 20; refresh++)
        {
            pane.Seen = refresh % 4 == 0 ? null : target;
            pane.Follower.Follow();
            time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(5);
        }
        Assert.Equal((AppFeedFollower.LooksAfterExit, 1), (pane.Looks, pane.Refreshes));
        Assert.Null(_pane.Feed);
        // The user links it: it is read. And another run is looked at anew.
        (pane.Seen, pane.Certain) = (target, true);
        pane.Follower.Follow();
        Assert.NotNull(_pane.Feed);
        _pane.BeginRun(null);
        (pane.Seen, pane.Certain) = (Target(), false);
        pane.Follower.Follow();
        await UntilAsync(() => pane.Looks == AppFeedFollower.LooksAfterExit + 1, "the next run is looked at");
        pane.Seen = null;
    }

    [Fact]
    public async Task Follow_OfAPaneThatExitsWhileItIsNotCertain_StopsLookingToo()
    {
        var (time, target) = (new ManualTime(), Target());
        var pane = new Pane { Seen = target };
        pane.Follower = new AppFeedFollower(_pane, pane, static _ => null, time);
        pane.Follower.Follow();
        // It runs: it is looked at for as long as it is seen.
        for (var look = 1; look <= 8; look++)
        {
            var wait = HybridFeedLease.Waits[Math.Min(look - 1, HybridFeedLease.Waits.Count - 1)];
            await UntilAsync(() => pane.Looks == look && time.IsWaiting(wait), "look " + look);
            if (look == 8) pane.Ended = true;
            time.Advance(wait);
        }
        for (var look = 0; look < 40 && pane.Refreshes == 0; look++) { await Task.Delay(10); time.Advance(TimeSpan.FromSeconds(5)); }
        Assert.Equal((8 + AppFeedFollower.LooksAfterExit, 1), (pane.Looks, pane.Refreshes));
    }

    [Fact]
    public async Task Follow_OnceTheConversationProvesIt_ReadsIt_AndToItsEndAfterTheExit()
    {
        var (time, target) = (new ManualTime(), Target());
        var script = new Script(target.Stamp).Says("a", "said");
        // The look is on a thread of its own, and its answer is held: it would otherwise be there at any moment after the call.
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pane = new Pane { Seen = target, Proves = () => true, Answers = answer.Task };
        pane.Follower = new AppFeedFollower(_pane, pane, _ => script.Source, time);
        pane.Follower.Follow();
        await UntilAsync(() => pane.Looks == 1, "it is looked at");
        // Not proved yet, it is not read.
        Assert.Null(_pane.Feed);
        Assert.Equal(0, pane.Refreshes);
        answer.SetResult();
        await UntilAsync(() => pane.Refreshes == 1 && _pane.Feed is { Phase: FeedPhase.Reading, Feed.Sequence: 1 }, "it is read");
        Assert.Equal((1, 1), (pane.Looks, pane.Refreshes));
        pane.Ended = true;
        pane.Follower.Follow();
        await _pane.Feed!.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(FeedPhase.Finished, _pane.Feed.Phase);
    }

    [Theory]
    [InlineData("claude", true, true)]
    [InlineData("codex", true, true)]
    [InlineData("agy", true, true)]
    [InlineData("opencode", true, true)]
    [InlineData("grok", true, true)]
    [InlineData("shell", false, false)]
    [InlineData(null, false, false)]
    public void Factory_OffersEveryAgentAView_AndReadsThoseItHasAReaderFor(string? tool, bool offers, bool reads) =>
        Assert.Equal((offers, reads), (HybridLiveSourceFactory.Offers(tool), HybridLiveSourceFactory.Reads(tool)));

    private const int Told = HybridFeedLease.MissesTold;

    [Fact]
    public void State_SaysWhatThereIsToShow()
    {
        var sure = new AppSituation(Reads: true, Linked: true, Confirmed: true, IsNew: false, Exited: false);
        static AppViewState Of(AppSituation pane, FeedPhase? phase = null, int misses = 0, bool unavailable = false, bool rows = false, bool settled = false, bool drained = false) => AppViewStates.Of(pane, phase, misses, unavailable, rows, settled, drained);
        Assert.Equal(AppViewState.NotRead, Of(sure with { Reads = false }, rows: true));
        Assert.Equal(AppViewState.WaitingForId, Of(sure with { Linked = false, Confirmed = false }));
        // Rows there are from before are not shown for a conversation that is only guessed.
        Assert.Equal(AppViewState.Unconfirmed, Of(sure with { Confirmed = false }, FeedPhase.Reading, rows: true, settled: true));
        Assert.Equal(AppViewState.Connecting, Of(sure));
        Assert.Equal(AppViewState.Connecting, Of(sure, FeedPhase.Reading));
        Assert.Equal(AppViewState.Connecting, Of(sure, FeedPhase.Waiting, misses: Told - 1));
        Assert.Equal(AppViewState.Unavailable, Of(sure, FeedPhase.Waiting, misses: Told));
        Assert.Equal(AppViewState.Empty, Of(sure with { IsNew = true }, FeedPhase.Waiting, misses: 100));
        Assert.Equal(AppViewState.Empty, Of(sure, FeedPhase.Reading, settled: true));
        Assert.Equal(AppViewState.Live, Of(sure, FeedPhase.Reading, rows: true, settled: true));
        Assert.Equal(AppViewState.Reconnecting, Of(sure, FeedPhase.Reading, unavailable: true, rows: true, settled: true));
        Assert.Equal(AppViewState.Unavailable, Of(sure, FeedPhase.Reading, unavailable: true, settled: true));
        Assert.Equal(AppViewState.Exited, Of(sure with { Exited = true }, FeedPhase.Finished, rows: true, settled: true));
        // Read to its end, with rows or without: what was read may not be shown yet, and one with nothing in it says so.
        Assert.Equal(AppViewState.Exited, Of(sure with { Exited = true }, FeedPhase.Finished, unavailable: true, rows: true, settled: true));
        Assert.Equal(AppViewState.Connecting, Of(sure with { Exited = true }, FeedPhase.Finished));
        Assert.Equal(AppViewState.Connecting, Of(sure with { Exited = true }, FeedPhase.Finished, settled: true));
        Assert.Equal(AppViewState.ExitedEmpty, Of(sure with { Exited = true }, FeedPhase.Finished, settled: true, drained: true));
        Assert.Equal(AppViewState.ExitedEmpty, Of(sure with { IsNew = true, Exited = true }, FeedPhase.Finished, misses: 1, settled: true, drained: true));
        Assert.Equal((true, false), (AppViewState.Exited.ShowsTranscript(), AppViewState.ExitedEmpty.ShowsTranscript()));
        Assert.Equal(AppViewState.Unavailable, Of(sure with { Exited = true }, FeedPhase.Finished, misses: 1, settled: true, drained: true));
    }

    private LiveEvent Block(string id, BlockKind kind, BlockChange change, string? text, string? tool = null, string? call = null, bool? failed = null) =>
        new(_pane.CurrentStamp, 0, "t", null, new BlockChanged(id, kind, change, text, tool, call, failed));

    [Fact]
    public void Model_ShowsAResultInItsCall_AndByItselfWithoutOne()
    {
        var model = new AppTranscriptModel();
        model.Apply([Block("call:1", BlockKind.ToolCall, BlockChange.Start, "{}", "Bash", "1"), Block("reply", BlockKind.AssistantText, BlockChange.Finish, "words"), Block("result:9", BlockKind.ToolResult, BlockChange.Finish, "orphan", call: "9")]);
        var told = 0;
        ((AppRow)model.Rows[0]).Changed += () => told++;
        model.Apply([Block("result:1", BlockKind.ToolResult, BlockChange.Start, "gi", call: "1"), Block("result:1", BlockKind.ToolResult, BlockChange.Append, "ven", call: "1")]);
        Assert.Equal(["{}", "words", "orphan"], Texts(model));
        // Once, however many events came together.
        Assert.Equal(("given", 1), (((AppRow)model.Rows[0]).Result?.Text, told));
        // Its call comes after it.
        model.Apply([Block("call:9", BlockKind.ToolCall, BlockChange.Start, "late", "Read", "9")]);
        Assert.Equal(["{}", "words", "late"], Texts(model));
        model.Apply([Block("result:9", BlockKind.ToolResult, BlockChange.Finish, null, call: "9", failed: true)]);
        Assert.Equal(("orphan", true), (((AppRow)model.Rows[2]).Result?.Text, ((AppRow)model.Rows[2]).Result?.IsError));
    }

    [Fact]
    public void Model_KeepsWithinItsRoom_TheOldestGoingFirst()
    {
        var model = new AppTranscriptModel(most: 1000);
        for (var row = 0; row < 30; row++) model.Apply([Block("b" + row, BlockKind.AssistantText, BlockChange.Finish, new string((char)('A' + row % 26), 100))]);
        Assert.InRange(Texts(model).Sum(text => text.Length), 800, 1000);
        Assert.Equal(("b29", true), (((AppRow)model.Rows[^1]).BlockId, model.EarlierDropped));
        // One text longer than all the room keeps its end.
        model.Apply([Block("long", BlockKind.AssistantText, BlockChange.Finish, new string('x', 5000) + "end")]);
        var last = (AppRow)model.Rows[^1];
        Assert.Equal((1000, true, true), (last.Length, last.Truncated, last.Text.EndsWith("end", StringComparison.Ordinal)));
    }

    [Fact]
    public void Model_SaysHowTheTurnStands()
    {
        var model = new AppTranscriptModel();
        LiveEvent Of(LivePayload payload, string? turn = "t") => new(_pane.CurrentStamp, 0, turn, null, payload);
        model.Apply([Of(new TurnStarted("m1")), Of(new ApprovalChanged("r", ApprovalState.Pending, null, null, true))]);
        Assert.Equal(("m1", true), (model.Model, model.AwaitsApproval));
        Assert.Null(model.Turn?.Outcome);
        model.Apply([Of(new ApprovalChanged("r", ApprovalState.Accepted, null, null, true)), Of(new TurnEnded(TurnOutcome.Completed, "end_turn", false))]);
        Assert.Equal(TurnOutcome.Completed, model.Turn?.Outcome);
        Assert.False(model.AwaitsApproval);
        model.Apply([Of(new TurnStarted(null), "u")]);
        Assert.Equal(("u", "m1"), (model.Turn?.TurnId, model.Model));
        Assert.Equal("/clear now", AppTranscriptModel.Activity("<command-name>/clear</command-name>\n  <command-args>now</command-args>"));
    }
}
