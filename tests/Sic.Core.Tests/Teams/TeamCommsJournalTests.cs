using Sic.Core.Shell;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamCommsJournalTests : IDisposable
{
    private const string Lead = "0123456789abcdef0123456789abcdef", Other = "fedcba9876543210fedcba9876543210";
    // Made of parts, so that no scan of this repository takes it for one.
    private static readonly string Key = "ghp_" + "a1B2c3D4e5F6g7H8i9J0" + "k1L2m3N4o5P6q7R8";
    private readonly string _data = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-journal-test-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly Clock _clock = new();
    private readonly TeamCommsStore _store;
    private readonly TeamCommsLog _log = new();
    private readonly List<string> _said = [];
    private readonly TeamCommsJournal _journal;
    /// <summary>The one that is told of the lines: the last that was made.</summary>
    private TeamCommsJournal? _told;

    public TeamCommsJournalTests()
    {
        _store = new(_data);
        _journal = Wired(RedactedCopy.LookAtMarkdown);
        _log.Recorded += (lead, entry, whole) => _told!.Record(lead, entry, whole, ["child"], new Dictionary<string, string> { [lead] = "claude", ["child"] = "codex" });
    }

    public void Dispose()
    {
        try { Directory.Delete(_data, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A time that goes on only when it is told to, and calls what is due on the way.</summary>
    private sealed class Clock : TimeProvider
    {
        private readonly List<Due> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now.UtcTicks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) { var timer = new Due(this, () => callback(state)); timer.Change(dueTime, period); _timers.Add(timer); return timer; }

        public void Advance(double seconds)
        {
            var end = _now + TimeSpan.FromSeconds(seconds);
            while (_timers.Where(timer => timer.At <= end).MinBy(timer => timer.At) is { } next)
            {
                if (next.At > _now) _now = next.At!.Value;
                next.At = null;
                next.Call();
            }
            _now = end;
        }

        private sealed class Due(Clock clock, Action call) : ITimer
        {
            public DateTimeOffset? At { get; set; }
            public Action Call => call;
            public bool Change(TimeSpan dueTime, TimeSpan period) { At = dueTime < TimeSpan.Zero ? null : clock._now + dueTime; return true; }
            public void Dispose() => At = null;
            public ValueTask DisposeAsync() { At = null; return default; }
        }
    }

    private TeamCommsJournal Wired(Func<string, (SecretVerdict, Redacted)> look) => _told = new(_store, _clock, words => { lock (_said) _said.Add(words); }, look);

    private CommsEntry Say(string text, string lead = Lead, CommsKind kind = CommsKind.Message, string? turn = null, string? conversation = null) =>
        _log.Add(lead, kind, "child", "Reviewer", text, turn: turn, origin: kind == CommsKind.Reply ? ReplyOrigin.Of(text, conversation) : null);

    private Task After(double seconds) { _clock.Advance(seconds); return _journal.Settled; }
    private string PathOf(string lead = Lead) => Path.Combine(_store.Folder, lead + ".json");
    private string[] OnDisk(string lead = Lead) => _store.Load(lead).Saved?.Entries.Select(entry => entry.Text).ToArray() ?? [];

    [Fact]
    public async Task LinesAreWritten_OnceTheyHaveBeenQuietForASecond()
    {
        Say("one");
        await After(0.6);
        Say("two");
        await After(0.9);
        Assert.False(File.Exists(PathOf()));
        await After(0.1);
        Assert.Equal(["one", "two"], OnDisk());
        var saved = _store.Load(Lead).Saved!;
        Assert.Equal(["child"], saved.Members);
        Assert.Equal(("claude", "codex"), (saved.Agents[Lead], saved.Agents["child"]));
        Assert.Equal(_clock.GetUtcNow(), saved.SavedAt);
    }

    [Fact]
    public async Task LinesThatKeepComing_AreWrittenAfterFiveSeconds()
    {
        for (var at = 0; at < 9; at++) { Say("line " + at); await After(0.5); }
        Assert.False(File.Exists(PathOf()));
        Say("line 9");
        await After(0.5);
        Assert.Equal(10, OnDisk().Length);
        // And the five seconds begin anew.
        Say("line 10");
        await After(0.9);
        Assert.Equal(10, OnDisk().Length);
        await After(0.1);
        Assert.Equal(11, OnDisk().Length);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(39)]
    public void ASecretTheCutGoesThrough_IsHidden(int before)
    {
        var filler = string.Concat(Enumerable.Repeat("word ", 2000))[..(TeamCommsLog.MaxText - before - 1)] + " ";
        Assert.Equal(TeamCommsLog.MaxText - before, filler.Length);
        var entry = Say(filler + Key + " and so on. " + filler, kind: CommsKind.Reply, turn: "turn_1", conversation: "codex:1");
        Assert.Contains(Key[..before], entry.Text);
        Assert.True(_journal.Flush());
        var text = File.ReadAllText(PathOf());
        Assert.DoesNotContain(Key[..Math.Min(before, 4)] + (before > 4 ? Key[4..before] : "…"), text);
        Assert.DoesNotContain(entry.Origin!.Digest, text);
        var line = Assert.Single(_store.Load(Lead).Saved!.Entries);
        Assert.Null(line.Digest);
        Assert.Equal("codex:1", line.Conversation);
    }

    /// <summary>The ask of a task is cut long before its line is kept: its start of a key would be known for none by then.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(30)]
    public void ASecretTheAsksCutGoesThrough_IsNotKept(int before)
    {
        var task = string.Concat(Enumerable.Repeat("word ", 20))[..(80 - before)].TrimEnd() + " " + Key + " and so on.";
        var role = TaskFiles.RoleOf("Reviewer of the many parts of the whole application " + Key);
        var summary = TaskFiles.SummaryOf(null, task);
        var worktree = TeamWorktrees.BranchName(role, "k3m9ab", summary);
        _log.Add(Lead, CommsKind.Task, "child", role, task, via: "task file · worktree " + worktree, summary: summary);
        Assert.True(_journal.Flush());
        Assert.DoesNotContain("ghp", File.ReadAllText(PathOf()), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ASecretInAnyOfItsWords_IsHidden()
    {
        _log.Add(Lead, CommsKind.Task, "child", "Role " + Key, "Use " + Key + " for it.", profile: "ask " + Key, via: "worktree " + Key, model: Key, detail: @"C:\work\" + Key, summary: "Try " + Key);
        Assert.True(_journal.Flush());
        Assert.DoesNotContain(Key, File.ReadAllText(PathOf()));
        var line = Assert.Single(_store.Load(Lead).Saved!.ToEntries());
        foreach (var words in new[] { line.Role, line.Text, line.Profile!, line.Via!, line.Model!, line.Detail!, line.Summary!, line.Brief!.Text }) Assert.Contains(SecretScanner.HiddenMark, words);
    }

    /// <summary>A link's address parts a key in the message, and its summary leaves the address out.</summary>
    [Theory]
    [InlineData(CommsKind.Message, "Use ")]
    [InlineData(CommsKind.Reply, "Use ")]
    [InlineData(CommsKind.Reply, "Approved: ")]
    public void AKeyThatOnlyTheSummaryJoins_IsHidden(CommsKind kind, string before)
    {
        Say(before + "[" + Key[..8] + "](https://example.org/)" + Key[8..] + " for it.", kind: kind);
        Assert.True(_journal.Flush());
        Assert.DoesNotContain(Key, File.ReadAllText(PathOf()));
        var brief = Assert.Single(_store.Load(Lead).Saved!.ToEntries()).Brief!;
        Assert.Equal(before + SecretScanner.HiddenMark + " for it.", brief.Text);
        Assert.Equal(before == "Use " ? CommsVerdict.None : CommsVerdict.Approved, brief.Verdict);
    }

    [Fact]
    public void ADigest_IsKeptOnlyOfACutReplyInWhichNothingWasFound()
    {
        var filler = string.Concat(Enumerable.Repeat("word ", 2000));
        var clear = Say(filler, kind: CommsKind.Reply);
        // Far past the cut: nothing of it is in the line, but its digest would tell.
        var found = Say(filler + "the key is " + Key, kind: CommsKind.Reply);
        var whole = Say("Short.", kind: CommsKind.Reply);
        Assert.True(clear.IsCut && found.IsCut);
        Assert.True(_journal.Flush());
        Assert.Equal([clear.Origin!.Digest, null, null], _store.Load(Lead).Saved!.Entries.Select(entry => entry.Digest));
        Assert.DoesNotContain(found.Origin!.Digest, File.ReadAllText(PathOf()));
        Assert.DoesNotContain(whole.Origin!.Digest, File.ReadAllText(PathOf()));
        Assert.True(_store.Load(Lead).Saved!.ToEntries()[0].Origin!.Is(filler));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatCouldNotBeLookedThrough_IsHiddenWhole(bool throws)
    {
        var journal = Wired(text => throws ? throw new InvalidOperationException(text) : (SecretVerdict.Unread, new(text, 0)));
        var text = string.Concat(Enumerable.Repeat("plain ", 2000));
        _log.Add(Other, CommsKind.Reply, "child", "Reviewer", text, summary: "plain", origin: ReplyOrigin.Of(text, null));
        Assert.True(journal.Flush());
        var line = Assert.Single(_store.Load(Other).Saved!.Entries);
        Assert.Equal((SecretScanner.HiddenMark, SecretScanner.HiddenMark, SecretScanner.HiddenMark, null), (line.Text, line.Role, line.Summary, line.Digest));
        Assert.DoesNotContain("plain", File.ReadAllText(PathOf(Other)));
        lock (_said) Assert.DoesNotContain(_said, words => words.Contains("plain", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWriteUnderWay_BringsNoClosedTeamBack()
    {
        using var held = new ManualResetEventSlim();
        var journal = Wired(text => { held.Wait(TimeSpan.FromSeconds(20)); return (SecretVerdict.Clear, new(text, 0)); });
        _log.Add(Other, CommsKind.Message, "child", "Reviewer", "one");
        _clock.Advance(1);
        journal.Delete(Other);
        held.Set();
        await journal.Settled;
        Assert.False(File.Exists(PathOf(Other)));
        await After(120);
        Assert.True(journal.Flush());
        Assert.False(File.Exists(PathOf(Other)));
    }

    [Fact]
    public async Task ADelete_TakesTheFile_AndWhatWaitedToBeWritten()
    {
        Say("one");
        await After(1);
        Say("two");
        _journal.Delete(Lead);
        await _journal.Settled;
        Assert.False(File.Exists(PathOf()));
        await After(10);
        Assert.False(File.Exists(PathOf()));
        // The lead's pane is opened again: a new team, with nothing of the old one.
        Say("three");
        await After(1);
        Assert.Equal(["three"], OnDisk());
    }

    [Fact]
    public async Task WhatComesWhileFrozen_IsWrittenOnlyOnceItThaws()
    {
        Say("before");
        _journal.Freeze();
        Assert.True(_journal.Flush());
        Say("Reviewer exited.", kind: CommsKind.Exited);
        await After(10);
        Assert.True(_journal.Flush());
        Assert.Equal(["before"], OnDisk());
        _journal.Thaw();
        await After(1);
        Assert.Equal(["before", "Reviewer exited."], OnDisk());
    }

    [Fact]
    public void AFlush_WritesWhatWaits_AndSaysWhetherItIsOnDisk()
    {
        Say("one");
        Assert.True(_journal.Flush());
        Assert.Equal(["one"], OnDisk());
        Say("two");
        using (new FileStream(PathOf(), FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.False(_journal.Flush());
        Assert.True(_journal.Flush());
        Assert.Equal(["one", "two"], OnDisk());
    }

    [Fact]
    public async Task ADeletedConversation_GoesFromEveryFile_WhileFrozenToo()
    {
        var closed = Guid.NewGuid().ToString("N");
        SavedCommsEntry Said(string text, string conversation) => new(_clock.GetUtcNow(), "Reply", "child", "", text, Turn: "turn_1", Conversation: conversation);
        _store.Write(new(1, Other, _clock.GetUtcNow(), new Dictionary<string, string>(), [], [Said("gone", "codex:gone"), Said("stays", "codex:here")]));
        _store.Write(new(1, closed, _clock.GetUtcNow(), new Dictionary<string, string>(), [], [Said("gone", "codex:gone")]));
        File.WriteAllText(PathOf(closed) + ".damaged", "codex:gone");
        var written = DateTime.UtcNow.AddDays(-3);
        File.SetLastWriteTimeUtc(PathOf(Other), written);

        Say("ask", turn: "turn_1");
        Say("answer", kind: CommsKind.Reply, turn: "turn_1", conversation: "codex:gone");
        Say("another", kind: CommsKind.Reply, turn: "turn_2", conversation: "codex:here");
        _journal.Freeze();
        Assert.True(_journal.Flush());
        Say("late", kind: CommsKind.Reply, turn: "turn_3", conversation: "codex:gone");
        _journal.Purge(["codex:gone"], []);
        // At once, with no flush and no time gone by.
        await _journal.Settled;
        Assert.Equal(["another"], OnDisk());
        Assert.Equal(["stays"], OnDisk(Other));
        // It is no younger for that.
        Assert.Equal(written, File.GetLastWriteTimeUtc(PathOf(Other)), TimeSpan.FromSeconds(1));
        Assert.Equal(2, Directory.GetFiles(_store.Folder).Length);
        _journal.Thaw();
        await After(1);
        Assert.Equal(["another"], OnDisk());
    }

    [Fact]
    public async Task WhatFailed_IsDoneOnceItCanBe()
    {
        Say("one");
        await After(1);
        Say("two");
        using (new FileStream(PathOf(), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await After(1);
            await After(2);
            await After(4);
            lock (_said) Assert.Single(_said);
        }
        Assert.Equal(["one"], OnDisk());
        await After(8);
        Assert.Equal(["one", "two"], OnDisk());

        using (new FileStream(PathOf(), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _journal.Delete(Lead);
            await _journal.Settled;
            Assert.True(File.Exists(PathOf()));
        }
        await After(2);
        Assert.False(File.Exists(PathOf()));
    }

    [Fact]
    public async Task AFileThatCouldNotBeRead_IsNotWrittenOver_ButGoesWithItsTeam()
    {
        _store.Write(new(1, Lead, _clock.GetUtcNow(), new Dictionary<string, string>(), [], [new(_clock.GetUtcNow(), "Message", "child", "", "as it was")]));
        _journal.LeaveAlone(Lead);
        Say("now");
        await After(10);
        Assert.True(_journal.Flush());
        Assert.Equal(["as it was"], OnDisk());
        _journal.Delete(Lead);
        await _journal.Settled;
        Assert.False(File.Exists(PathOf()));
    }

    [Fact]
    public async Task WhatWasRestored_StaysWithWhatComes()
    {
        Say("one");
        Assert.True(_journal.Flush());
        var next = Wired(RedactedCopy.LookAtMarkdown);
        next.Restore(_store.Load(Lead).Saved!);
        next.Record(Lead, new(1, _clock.GetUtcNow(), CommsKind.Message, "second", "", "two"), "two", ["second"], new Dictionary<string, string> { ["second"] = "grok" });
        Assert.True(next.Flush());
        var saved = _store.Load(Lead).Saved!;
        Assert.Equal(["one", "two"], OnDisk());
        Assert.Equal(["child", "second"], saved.Members);
        Assert.Equal(3, saved.Agents.Count);
        next.Prune([]);
        await next.Settled;
        Assert.True(File.Exists(PathOf()));
    }

    private static readonly Dictionary<string, string> NoAgents = [];

    /// <summary>A line as the window tells of it: with the conversations the two are in, as far as they are known.</summary>
    private void Tell(TeamCommsJournal journal, string text, string? lead, string? conversation = null, CommsKind kind = CommsKind.Task, string child = "child", string[]? open = null, string? turn = null) =>
        journal.Record(Lead, new(0, _clock.GetUtcNow(), kind, child, "", text, Turn: turn, Detail: null), text, open ?? [child], NoAgents, lead, conversation);

    /// <summary>The next launch, with what is on disk.</summary>
    private TeamCommsJournal Again()
    {
        Assert.True(_told!.Flush());
        _told.Dispose();
        var next = Wired(RedactedCopy.LookAtMarkdown);
        if (_store.Load(Lead).Saved is { } saved) next.Restore(saved);
        return next;
    }

    /// <summary>Another conversation begins in the lead's pane, and is named only later: what was said in each goes with its own.</summary>
    [Theory]
    [InlineData("codex:1", new[] { "to two", "woke two", "early", "late" })]
    [InlineData("codex:2", new[] { "to one", "woke one" })]
    public async Task ALeadsLines_GoWithTheConversationTheyWereSaidIn_WhicheverItsPaneIsIn(string deleted, string[] stay)
    {
        Tell(_journal, "to one", null);
        // Known only now.
        Tell(_journal, "woke one", "codex:1", kind: CommsKind.Wake, child: Lead, open: ["child"]);
        // The other conversation, before it has a name and after.
        Tell(_journal, "early", null);
        Tell(_journal, "to two", null);
        Tell(_journal, "woke two", null, kind: CommsKind.Wake, child: Lead, open: ["child"]);
        _journal.Learn(Lead, Lead, "codex:2");
        Tell(_journal, "late", "codex:2");
        Assert.True(_journal.Flush());
        var saved = _store.Load(Lead).Saved!;
        Assert.Equal(Lead, saved.LeadPaneId);
        Assert.Equal(["codex:1", "codex:1", "codex:2", "codex:2", "codex:2", "codex:2"], saved.Entries.Select(line => line.LeadConversation));
        // The pane is open, in the second.
        _journal.Purge([deleted], deleted == "codex:2" ? [Lead] : []);
        await _journal.Settled;
        Assert.Equal(stay.Order(), OnDisk().Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALeadThatIsClosed_StillLosesWhatItSaid(bool restored)
    {
        Tell(_journal, "ask", "claude:1", "codex:1");
        Tell(_journal, "woke", "claude:1", kind: CommsKind.Wake, child: Lead, open: ["child"]);
        Tell(_journal, "tools", "claude:1", kind: CommsKind.Tools, child: Lead, open: ["child"]);
        Tell(_journal, "answer", "claude:1", "codex:1", CommsKind.Reply);
        TeamCommsJournal next;
        if (restored) next = Again();
        else { Assert.True(_journal.Flush()); next = Wired(RedactedCopy.LookAtMarkdown); }
        next.Purge(["claude:1"], []);
        await next.Settled;
        Assert.Equal(["answer"], OnDisk());
    }

    [Fact]
    public async Task ARequestThatWasNeverAnswered_GoesWithItsSubAgentsConversation_AfterThatIsClosed()
    {
        Tell(_journal, "ask", "claude:1");
        Tell(_journal, "ask another", "claude:1", child: "second", open: ["child", "second"]);
        Assert.True(_journal.Flush());
        // Its pane closes, and is linked to that one.
        _journal.Learn(Lead, "child", "codex:1");
        await _journal.Settled;
        await After(1);
        Assert.Equal(["codex:1", null], _store.Load(Lead).Saved!.Entries.Select(line => line.Conversation));
        // Begun again in the same pane: only what has none yet is of the next.
        Tell(_journal, "ask again", "claude:1");
        _journal.Learn(Lead, "child", "codex:2");
        // Of a team that is not there, nothing is.
        _journal.Learn(Other, Other, "claude:1");
        _journal.Purge(["codex:1"], []);
        await _journal.Settled;
        Assert.Equal(["ask another", "ask again"], OnDisk());
        Assert.False(File.Exists(PathOf(Other)));
    }

    /// <summary>A line the host adds, as the window records it: with where the two panes are as it comes, which may not be where it was said.</summary>
    private void Add(CommsKind kind, string text, CommsSaidIn? saidIn, string? leadPane, string? childPane, string? detail = null, string child = "child", string[]? open = null)
    {
        var log = new TeamCommsLog(_clock.GetUtcNow);
        log.Recorded += (lead, entry, whole) => _told!.Record(lead, entry, whole, open ?? [child], NoAgents, leadPane, childPane);
        log.Add(Lead, kind, child, "Reviewer", text, detail: detail, saidIn: saidIn);
    }

    /// <summary>A call that Codex names runs on in the first conversation while the pane shows the second.</summary>
    [Theory]
    [InlineData("codex:one", new[] { "early", "from two" })]
    [InlineData("codex:two", new[] { "from one", "task of one" })]
    public async Task ANamedCallsRequest_GoesWithTheConversationThatCalled_NotWithTheOneItsPaneShows(string deleted, string[] stay)
    {
        var call = new LeadCall(Lead, "one", "one");
        call.Settle("two", mayHaveMoved: true);
        call.ThrowIfLeft();
        var saidIn = new CommsSaidIn("codex:" + call.Caller("two"));
        // Before anyone knew where the pane is: it is of the pane's conversation, and not of the call's that comes next.
        Add(CommsKind.Message, "early", null, null, "claude:child");
        Add(CommsKind.Message, "from one", saidIn, "codex:two", "claude:child");
        Add(CommsKind.Task, "task of one", saidIn, "codex:two", "claude:child");
        Add(CommsKind.Message, "from two", new(), "codex:two", "claude:child");
        Assert.True(_journal.Flush());
        Assert.Equal(["codex:two", "codex:one", "codex:one", "codex:two"], _store.Load(Lead).Saved!.Entries.Select(line => line.LeadConversation));
        // The pane is linked to the second, open.
        _journal.Purge([deleted], deleted == "codex:two" ? [Lead] : []);
        await _journal.Settled;
        Assert.Equal(stay, OnDisk());
    }

    /// <summary>Another pane has the session, so the sub-agent's own is linked to none: its session is known all the same, and a request it never answered goes with that.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestToASubAgentThatIsVerifiedButNotLinked_GoesWithItsConversation(bool closed)
    {
        const string session = "01234567-89ab-4def-8123-456789abcdef";
        string? Conversation(string? known) => ChildLink.CertainSession("codex", null, known, null, _ => false) is { } its ? "codex:" + its : null;
        Add(CommsKind.Task, "ask", null, "claude:lead", Conversation(null));
        Add(CommsKind.Task, "ask another", null, "claude:lead", null, child: "second", open: ["child", "second"]);
        Assert.Null(Conversation(null));
        _journal.Learn(Lead, "child", Conversation(session)!);
        Add(CommsKind.Message, "ask more", null, "claude:lead", Conversation(session), open: ["child", "second"]);
        var next = closed ? Again() : _journal;
        // No pane is linked to it.
        next.Purge(["codex:" + session], []);
        await next.Settled;
        Assert.Equal(["ask another"], OnDisk());
    }

    /// <summary>The pane is gone, and what it was in was noted before these come.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatIsSaidOfASubAgentAfterItsPaneClosed_GoesWithTheConversationItLeft(bool restarted)
    {
        const string path = @"C:\worktrees\reviewer-1";
        Add(CommsKind.Task, "ask", null, "claude:lead", null);
        _journal.Learn(Lead, "child", "codex:child");
        var left = new CommsSaidIn("claude:lead", "codex:child");
        Add(CommsKind.Closed, "Reviewer closed by its lead.", left, "claude:lead", null, open: ["second"]);
        Add(CommsKind.Worktree, "Reviewer's worktree was kept: " + path, left, "claude:lead", null, detail: path, open: ["second"]);
        Add(CommsKind.Task, "ask another", null, "claude:lead", "codex:second", child: "second");
        Assert.True(_journal.Flush());
        Assert.Equal(["codex:child", "codex:child", "codex:child", "codex:second"], _store.Load(Lead).Saved!.Entries.Select(line => line.Conversation));
        var next = restarted ? Again() : _journal;
        next.Purge(["codex:child"], []);
        await next.Settled;
        Assert.Equal(["ask another"], OnDisk());
        var text = File.ReadAllText(PathOf());
        Assert.DoesNotContain("reviewer-1", text);
        Assert.DoesNotContain("\"child\"", text);
    }

    /// <summary>A worktree is looked at for a while, in which the conversation may be deleted.</summary>
    [Fact]
    public async Task WhatIsSaidOfASubAgentOnceItsConversationWasDeleted_IsNotKept()
    {
        Add(CommsKind.Closed, "closed", new("claude:lead", "codex:child"), "claude:lead", null, open: []);
        Add(CommsKind.Task, "ask another", null, "claude:lead", "codex:second", child: "second");
        _journal.Purge(["codex:child"], []);
        Add(CommsKind.Worktree, "kept", new("claude:lead", "codex:child"), "claude:lead", null, open: ["second"]);
        Add(CommsKind.Worktree, "another's", new("claude:lead", "codex:second"), "claude:lead", null, child: "second", open: []);
        await _journal.Settled;
        Assert.True(_journal.Flush());
        Assert.Equal(["ask another", "another's"], OnDisk());
    }

    /// <summary>Whatever names the conversation a late line is of, it goes by the same rules as the purge that came before it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatComesOfAConversationOnceThatWasDeleted_IsNotKept(bool held)
    {
        Tell(_journal, "before", "claude:now", "codex:here");
        // Its conversation is not known yet.
        Tell(_journal, "asked of one unknown", "claude:now", null, child: "unknown", open: ["child", "unknown"]);
        Assert.True(_journal.Flush());
        _journal.Purge(["codex:gone", "claude:gone"], []);
        if (held) _journal.Freeze();
        // By the reply's own conversation, by that of the pane, and by the lead's.
        Say("reply", kind: CommsKind.Reply, turn: "turn_9", conversation: "codex:gone");
        Tell(_journal, "ask", "claude:now", "codex:gone");
        Tell(_journal, "ask from the lead's", "claude:gone", "codex:here");
        Tell(_journal, "woke", "claude:gone", kind: CommsKind.Wake, child: Lead);
        // What a sub-agent says is its own, whichever conversation its lead is in.
        Tell(_journal, "answer", "claude:gone", "codex:here", CommsKind.Reply);
        Tell(_journal, "asked of another unknown", "claude:now", null, child: "second", open: ["child", "unknown", "second"]);
        await _journal.Settled;
        // And once it is known later.
        _journal.Learn(Lead, "unknown", "codex:gone");
        _journal.Learn(Lead, "second", "codex:gone");
        await _journal.Settled;
        if (held)
        {
            // At once, as a purge is, and what is held is still held.
            Assert.Equal(["before"], OnDisk());
            _journal.Thaw();
        }
        await After(1);
        Assert.Equal(["before", "answer"], OnDisk());
    }

    /// <summary>A line that is not kept takes no other's place.</summary>
    [Fact]
    public void WhatComesOfADeletedConversation_TakesNoLinesPlace()
    {
        for (var line = 0; line < TeamCommsLog.MaxEntries; line++) Tell(_journal, "line " + line, "claude:now", "codex:here");
        _journal.Purge(["codex:gone"], []);
        Tell(_journal, "late", "claude:now", "codex:gone", CommsKind.Reply);
        Assert.True(_journal.Flush());
        Assert.Equal(("line 0", TeamCommsLog.MaxEntries), (OnDisk()[0], OnDisk().Length));
    }

    /// <summary>Imported again, a conversation has lines as any other; while the catalog cannot say so, it counts as deleted.</summary>
    [Fact]
    public async Task AConversationThatIsImportedAgain_HasLinesAgain()
    {
        HashSet<string> deleted = ["codex:one", "codex:two"];
        var fails = false;
        var journal = new TeamCommsJournal(_store, _clock) { Deleted = keys => fails ? throw new InvalidOperationException() : keys.Where(deleted.Contains).ToHashSet() };
        Tell(journal, "of one", "claude:now", "codex:one", CommsKind.Reply);
        Tell(journal, "of two", "claude:now", "codex:two", CommsKind.Reply);
        journal.Purge(deleted.ToArray(), []);
        Tell(journal, "late", "claude:now", "codex:one", CommsKind.Reply);
        await journal.Settled;
        deleted.Remove("codex:one");
        fails = true;
        Tell(journal, "not known to be back", "claude:now", "codex:one", CommsKind.Reply);
        await journal.Settled;
        fails = false;
        Tell(journal, "back", "claude:now", "codex:one", CommsKind.Reply);
        Tell(journal, "late of two", "claude:now", "codex:two", CommsKind.Reply);
        Assert.True(journal.Flush());
        Assert.Equal(["back"], OnDisk());
        // Deleted once more, it goes once more.
        deleted.Add("codex:one");
        journal.Purge(["codex:one"], []);
        Tell(journal, "late again", "claude:now", "codex:one", CommsKind.Reply);
        Assert.True(journal.Flush());
        Assert.Empty(OnDisk());
    }

    private static SavedCommsEntry Line(string kind, string text, string child, string? conversation, string? leads, string? turn = null) =>
        new(new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero), kind, child, "", text, Turn: turn, Conversation: conversation, LeadConversation: leads);

    /// <summary>A purge that could not be done is not known after a restart. The catalog still has what was deleted, by which the lines go before one is shown, and from the file.</summary>
    [Fact]
    public async Task WhatWasDeletedBeforeThisRun_IsNotRestored_AndGoesFromTheFile()
    {
        var catalog = new Sic.Core.Sessions.ConversationCatalog(Path.Combine(_data, "catalog.db"));
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(_data, "catalog.db") + ";Pooling=False"))
        {
            connection.Open();
            using var deleted = connection.CreateCommand();
            deleted.CommandText = "INSERT INTO deleted_conversations(key,agent) VALUES('claude:lead','claude'),('codex:closed','codex'),('codex:linked','codex');";
            deleted.ExecuteNonQuery();
        }
        // Of a lead that is open: of its conversation before, of a sub-agent that is closed, and of one whose line notes none and whose pane is linked to a deleted one.
        _store.Write(new(1, Lead, _clock.GetUtcNow(), NoAgents, ["closed", "open", "linked"],
            [Line("Task", "asked before", "open", "codex:open", "claude:lead"), Line("Task", "asked", "closed", null, "claude:now", "turn_1"), Line("Reply", "of the closed one", "closed", "codex:closed", "claude:now", "turn_1"),
             Line("Message", "never answered", "linked", null, "claude:now"), Line("Reply", "stays", "open", "codex:open", "claude:now")]));
        // Of leads that are not open: one that loses a line, and one that loses all.
        var all = Guid.NewGuid().ToString("N");
        _store.Write(new(1, Other, _clock.GetUtcNow(), NoAgents, ["closed", "open"], [Line("Reply", "of the closed one", "closed", "codex:closed", null), Line("Reply", "stays", "open", "codex:open", null)]));
        _store.Write(new(1, all, _clock.GetUtcNow(), NoAgents, ["closed"], [Line("Reply", "of the closed one", "closed", "codex:closed", null)]));

        // As the launch does it.
        var saved = _store.Load(Lead).Saved!;
        var gone = catalog.DeletedKeys([.. saved.Conversations(), "codex:linked"]);
        var panes = new HashSet<string> { "linked" };
        Assert.Equal(["stays"], saved.Without(gone, panes).ToEntries().Select(entry => entry.Text));
        var journal = new TeamCommsJournal(_store, _clock) { Deleted = catalog.DeletedKeys };
        journal.Restore(saved, ["open", "linked"]);
        journal.Purge(gone, panes);
        journal.PurgeEarlier();
        await journal.Settled;
        Assert.Equal(["stays"], OnDisk());
        Assert.Equal(["stays"], OnDisk(Other));
        Assert.False(File.Exists(PathOf(all)));
    }

    /// <summary>A file that is held as SicTerm starts is looked through once it can be.</summary>
    [Fact]
    public async Task WhatWasDeletedBeforeThisRun_GoesFromAFileThatWasHeld()
    {
        _store.Write(new(1, Other, _clock.GetUtcNow(), NoAgents, [], [Line("Reply", "gone", "child", "codex:gone", null), Line("Reply", "stays", "child", "codex:here", null)]));
        var journal = new TeamCommsJournal(_store, _clock) { Deleted = keys => keys.Where(key => key == "codex:gone").ToHashSet() };
        using (new FileStream(PathOf(Other), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            journal.PurgeEarlier();
            await journal.Settled;
        }
        Assert.Equal(["gone", "stays"], OnDisk(Other));
        _clock.Advance(60);
        await journal.Settled;
        Assert.Equal(["stays"], OnDisk(Other));
    }

    private SavedComms OfThree()
    {
        SavedCommsEntry Said(string child) => new(_clock.GetUtcNow(), "Reply", child, "", "of " + child, Conversation: "codex:" + child);
        return new(1, Lead, _clock.GetUtcNow(), new Dictionary<string, string> { [Lead] = "claude", ["a"] = "codex", ["b"] = "codex", ["silent"] = "grok" }, ["a", "silent", "b"], [Said("a"), Said("b")]);
    }

    [Fact]
    public async Task AClosedLeadsFile_NamesNoPaneThatItsLastLineWasTakenOf()
    {
        _store.Write(OfThree());
        _journal.Purge(["codex:a"], []);
        await _journal.Settled;
        var saved = _store.Load(Lead).Saved!;
        Assert.Equal(["of b"], OnDisk());
        Assert.Equal(["b"], saved.Members);
        Assert.Equal(new[] { Lead, "b" }.Order(StringComparer.Ordinal), saved.Agents.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>Of a team that is back, only the sub-agents that have a pane are open: no other stays for being in the file.</summary>
    [Theory]
    [InlineData(new string[0], new[] { "b" })]
    [InlineData(new[] { "silent" }, new[] { "silent", "b" })]
    [InlineData(new[] { "new", "a" }, new[] { "a", "b", "new" })]
    public async Task ARestoredTeam_NamesOnlyWhatIsOpenOrHasALine(string[] open, string[] members)
    {
        _store.Write(OfThree());
        _journal.Restore(_store.Load(Lead).Saved!, open);
        _journal.Purge(["codex:a"], []);
        await _journal.Settled;
        var saved = _store.Load(Lead).Saved!;
        Assert.Equal(["of b"], OnDisk());
        Assert.Equal(members, saved.Members);
        Assert.Equal(members.Where(member => member != "new").Append(Lead).Order(StringComparer.Ordinal), saved.Agents.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AJoinToldAtEachLaunch_IsOnDiskOnce_AndTakesNoLinesPlace()
    {
        for (var line = 0; line < TeamCommsLog.MaxEntries - 2; line++) Tell(_journal, "line " + line, "claude:1", child: "other");
        var journal = _journal;
        for (var launch = 0; launch < 6; launch++)
        {
            Tell(journal, "joined " + launch, "claude:1", kind: CommsKind.Joined);
            if (launch == 3) Tell(journal, "not joined", "claude:1", kind: CommsKind.NotJoined);
            journal = Again();
        }
        var texts = OnDisk();
        Assert.Equal(TeamCommsLog.MaxEntries, texts.Length);
        // The notice that came between is one more: only for that does the oldest go.
        Assert.Equal(("line 1", "joined 3", "not joined", "joined 5"), (texts[0], texts[^3], texts[^2], texts[^1]));
    }

    [Fact]
    public void JoinsAFileHasManyOf_AreOneOnceItIsRestored()
    {
        SavedCommsEntry Line(string text, CommsKind kind) => new(_clock.GetUtcNow(), kind.ToString(), "child", "", text);
        _store.Write(new(1, Lead, _clock.GetUtcNow(), NoAgents, ["child"], [Line("said", CommsKind.Message), .. Enumerable.Range(0, 9).Select(at => Line("joined " + at, CommsKind.Joined))]));
        var next = Again();
        Tell(next, "joined now", null, kind: CommsKind.Joined);
        Assert.True(next.Flush());
        Assert.Equal(["said", "joined now"], OnDisk());
    }

    [Fact]
    public async Task WhatIsHeldInAQuit_TakesNoLinesPlace()
    {
        string[] said = [.. Enumerable.Range(0, TeamCommsLog.MaxEntries).Select(line => "line " + line)];
        foreach (var text in said) Tell(_journal, text, "claude:1", "codex:1");
        _journal.Freeze();
        for (var exit = 0; exit < 20; exit++) Tell(_journal, "exit " + exit, "claude:1", "codex:1", CommsKind.Exited);
        Assert.True(_journal.Flush());
        Assert.Equal(said, OnDisk());
        // Nor when the file is written again meanwhile.
        _journal.Purge(["codex:none"], []);
        Tell(_journal, "one more", "claude:2", "codex:2");
        _journal.Purge(["claude:2"], []);
        Assert.True(_journal.Flush());
        Assert.Equal(said, OnDisk());
        // The quit came to nothing: they are lines as any other.
        _journal.Thaw();
        await After(1);
        Assert.Equal([.. said.Skip(20), .. Enumerable.Range(0, 20).Select(exit => "exit " + exit)], OnDisk());
    }

    [Fact]
    public async Task AFileThatIsHeld_KeepsNoOtherFromLosingADeletedConversation()
    {
        string[] leads = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid().ToString("N")).Order(StringComparer.Ordinal)];
        SavedCommsEntry Said(string text, string conversation) => new(_clock.GetUtcNow(), "Reply", "child", "", text, Conversation: conversation);
        // Some lose a line and are written, some lose all and are deleted.
        foreach (var (at, lead) in leads.Index())
            _store.Write(new(1, lead, _clock.GetUtcNow(), NoAgents, [], at % 2 == 0 ? [Said("gone", "codex:gone"), Said("stays", "codex:here")] : [Said("gone", "codex:gone")]));
        string[] left = [PathOf(leads[0]) + ".damaged", PathOf(leads[4]) + "." + Guid.NewGuid().ToString("N") + ".tmp"];
        foreach (var path in left) File.WriteAllText(path, "codex:gone");

        // The first can be read and not written, the second not deleted, the third not read.
        using (new FileStream(PathOf(leads[0]), FileMode.Open, FileAccess.Read, FileShare.Read))
        using (new FileStream(PathOf(leads[1]), FileMode.Open, FileAccess.Read, FileShare.Read))
        using (new FileStream(PathOf(leads[2]), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _journal.Purge(["codex:gone"], []);
            await _journal.Settled;
            Assert.False(File.Exists(PathOf(leads[3])));
            Assert.Equal(["stays"], OnDisk(leads[4]));
            Assert.All(left, path => Assert.False(File.Exists(path), path));
            lock (_said) Assert.Single(_said);
            Assert.False(_journal.Flush());
        }
        await After(60);
        Assert.Equal(["stays"], OnDisk(leads[0]));
        Assert.False(File.Exists(PathOf(leads[1])));
        Assert.Equal(["stays"], OnDisk(leads[2]));
        Assert.True(_journal.Flush());
    }

    [Fact]
    public void PanesThatAreClosedAndThatNoLineIsAbout_AreLetGoOf()
    {
        const int many = 2000;
        for (var at = 0; at < many; at++)
        {
            string child = "child " + at, next = "child " + (at + 1);
            _journal.Record(Lead, new(0, _clock.GetUtcNow(), CommsKind.Task, child, "", "ask"), "ask", ["first", child, next], new Dictionary<string, string> { [Lead] = "claude", ["first"] = "grok", [child] = "codex", [next] = "codex" });
        }
        Assert.True(_journal.Flush());
        var saved = _store.Load(Lead).Saved!;
        string[] kept = ["first", .. Enumerable.Range(many - TeamCommsLog.MaxEntries, TeamCommsLog.MaxEntries + 1).Select(at => "child " + at)];
        // The open one that started first and has no line any more is there still, in its place.
        Assert.Equal(kept, saved.Members);
        Assert.Equal(kept.Append(Lead).Order(StringComparer.Ordinal), saved.Agents.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ARestoreAgain_TakesNothingAway()
    {
        Say("one");
        Assert.True(_journal.Flush());
        var saved = _store.Load(Lead).Saved!;
        Say("two");
        _journal.Restore(saved);
        Say("three");
        Assert.True(_journal.Flush());
        Assert.Equal(["one", "two", "three"], OnDisk());
    }

    [Fact]
    public async Task OneThatIsDisposed_WritesByNoTimer_ButForAFlush()
    {
        Say("one");
        _journal.Dispose();
        await After(10);
        Assert.False(File.Exists(PathOf()));
        Say("two");
        await After(10);
        Assert.False(File.Exists(PathOf()));
        Assert.True(_journal.Flush());
        Assert.Equal(["one", "two"], OnDisk());
        _journal.Dispose();
    }

    /// <summary>What is held is no team's again: only once it thaws does the file stay.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileThatCouldNotBeDeleted_GoesInAQuitToo(bool thaws)
    {
        Say("one");
        await After(1);
        using (new FileStream(PathOf(), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _journal.Delete(Lead);
            await _journal.Settled;
        }
        _journal.Freeze();
        Say("exited", kind: CommsKind.Exited);
        if (thaws) _journal.Thaw();
        Assert.True(_journal.Flush());
        Assert.Equal(thaws ? ["exited"] : [], OnDisk());
        await After(120);
        Assert.Equal(thaws, File.Exists(PathOf()));
    }

    [Fact]
    public async Task ALeadWithNoPanesId_IsNotKept()
    {
        Say("one", lead: "lead");
        await After(10);
        Assert.True(_journal.Flush());
        Assert.False(Directory.Exists(_store.Folder));
    }
}
