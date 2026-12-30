using System.Diagnostics;
using System.Runtime.CompilerServices;
using Sic.Core.Agents;
using Sic.Core.Consult;
using Sic.Core.Sessions;
using Sic.Core.Sessions.Live;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Following a Grok session as Grok writes it, on the synthetic sessions of <see cref="GrokSessionFixture"/>.</summary>
public sealed class GrokLiveReaderTests : IDisposable
{
    private static readonly SessionStamp Stamp = new(new RunKey("pane-1", 1), 0);

    private readonly string _home = Path.Combine(Path.GetTempPath(), "sic-grok-live-" + Guid.NewGuid().ToString("N"));
    private readonly string? _copiesBefore;
    private readonly string _id = CanonicalGuid.New();
    private readonly List<GrokSessionFixture> _fixtures = [];
    private readonly LiveReducer _shown = new(Stamp);

    public GrokLiveReaderTests()
    {
        Directory.CreateDirectory(_home);
        _copiesBefore = GrokHistoryReader.CopyFolderOverride;
        GrokHistoryReader.CopyFolderOverride = Path.Combine(_home, "copies");
    }

    public void Dispose()
    {
        GrokHistoryReader.CopyFolderOverride = _copiesBefore;
        foreach (var fixture in _fixtures) fixture.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private GrokSessionFixture Session(params GrokFixtureTurn[] turns)
    {
        var fixture = GrokSessionFixture.Create(_home, _id, turns, workspace: _home);
        _fixtures.Add(fixture);
        return fixture;
    }

    private GrokLiveReader Reader(GrokLiveOptions? options = null) => new(_home, _id, Stamp, options);

    private IReadOnlyList<LiveEvent> Look(GrokLiveReader reader)
    {
        var events = reader.Poll();
        foreach (var live in events) _shown.Apply(live);
        return events;
    }

    private IEnumerable<string> Texts => _shown.Snapshot().Blocks.Select(block => block.Text);

    private static GrokFixtureTurn Running(string user, string? reply) => new(user, reply, State: 1);

    [Fact]
    public void Read_ASessionGrokHasNotMadeYetIsWaitedFor()
    {
        var reader = Reader();
        // No folder; then a folder with nothing in it; then meta.json, naming a root whose database is still to come.
        Assert.Empty(Look(reader));
        var folder = Directory.CreateDirectory(Path.Combine(GrokHistoryReader.SessionsFolder(_home), _id)).FullName;
        Assert.Empty(Look(reader));
        File.WriteAllText(Path.Combine(folder, "meta.json"), $$"""{"schemaVersion":1,"sessionId":"{{_id}}","origin":"host-native","latestRootBlobIdHex":"{{new string('a', 64)}}"}""");
        Assert.Empty(Look(reader));
        Assert.Null(reader.VerifiedRoot);
        // Each failure waits longer than the one before, up to the longest.
        Assert.Equal(TimeSpan.FromSeconds(1), reader.Wait(read: true, TimeSpan.Zero));
        File.Delete(Path.Combine(folder, "meta.json"));
        var fixture = Session(Running("Name a colour", null));
        Look(reader);
        Assert.Equal(["Name a colour"], Texts);
        Assert.Equal(fixture.Root, reader.VerifiedRoot);
        Assert.NotNull(_shown.Snapshot().OpenTurn);
        Assert.Equal(TimeSpan.FromSeconds(1), reader.Wait(read: true, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromSeconds(8), reader.Wait(read: true, TimeSpan.FromSeconds(2)));
        Assert.Equal(TimeSpan.FromMilliseconds(250), reader.Wait(read: false, TimeSpan.Zero));
    }

    [Fact]
    public void Read_AReplyThatGrowsWithinOneTurnReplacesTheOneShown()
    {
        var fixture = Session(new("First", "Done."), Running("Second", "Az"));
        var reader = Reader();
        Look(reader);
        Assert.Equal(["First", "Done.", "Second", "Az"], Texts);
        // The same number of turns, another record: the active turn alone is told.
        fixture.Publish([new("First", "Done."), Running("Second", "Azure and pearl")]);
        var change = Assert.Single(Look(reader));
        Assert.True(change.Payload is BlockChanged { Kind: BlockKind.AssistantText, Change: BlockChange.Replace, Text: "Azure and pearl" });
        // Nothing written since: nothing is read, and nothing told.
        Assert.Empty(Look(reader));
        fixture.Publish([new("First", "Done."), new("Second", "Azure and pearl")]);
        Look(reader);
        var state = _shown.Snapshot();
        Assert.Equal(["First", "Done.", "Second", "Azure and pearl"], Texts);
        Assert.Equal([("grok-fixture", TurnOutcome.Completed), ("grok-fixture", TurnOutcome.Completed)], state.Turns.Select(turn => (turn.Model!, turn.Outcome!.Value)));
        Assert.All(state.Blocks, block => Assert.True(block.Finished));
        // Another turn is added to those there.
        fixture.Publish([new("First", "Done."), new("Second", "Azure and pearl"), Running("Third", null)]);
        Assert.DoesNotContain(Look(reader), live => live.Payload is SourceReset);
        Assert.Equal("Third", _shown.Snapshot().Blocks[4].Text);
        Assert.NotNull(_shown.Snapshot().OpenTurn);
    }

    [Fact]
    public void Read_AnUnchangedRootIsNotReadAgain_ThoughItsDatabaseIsHeld()
    {
        var fixture = Session(new GrokFixtureTurn("First", "Done."));
        var reader = Reader(new() { FailuresTold = 1 });
        Look(reader);
        using var held = new FileStream(fixture.Database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Empty(Look(reader));
        Assert.Null(_shown.Snapshot().Unavailable);
    }

    [Fact]
    public void Read_AnUnchangedRootDoesNotMakeUpForAnotherOrigin()
    {
        var fixture = Session(Running("First", "Az"));
        var reader = Reader(new() { FailuresTold = 2 });
        Look(reader);
        fixture.WriteMeta(json => json["origin"] = "imported");
        Assert.Empty(Look(reader));
        Assert.Contains("imported", Assert.IsType<SourceUnavailable>(Assert.Single(Look(reader)).Payload).Reason);
        StandsUntil(reader, fixture, () => fixture.WriteMeta(json => json["origin"] = "host-native"));
    }

    [Fact]
    public void Read_AnUnchangedRootDoesNotMakeUpForAFolderPutInTheSessionsPlace()
    {
        var fixture = Session(Running("First", "Az"));
        var reader = Reader(new() { FailuresTold = 2 });
        Look(reader);
        // A link to the very same session: its folder is not followed, whatever it holds.
        var away = fixture.Folder + "-away";
        Directory.Move(fixture.Folder, away);
        Junction(fixture.Folder, away);
        Assert.Empty(Look(reader));
        Assert.Contains("link", Assert.IsType<SourceUnavailable>(Assert.Single(Look(reader)).Payload).Reason);
        StandsUntil(reader, fixture, () => { Directory.Delete(fixture.Folder); Directory.Move(away, fixture.Folder); });
        // Another folder with the same meta.json, and no database.
        Directory.Move(fixture.Folder, away);
        Directory.CreateDirectory(fixture.Folder);
        File.Copy(Path.Combine(away, "meta.json"), Path.Combine(fixture.Folder, "meta.json"));
        Assert.Empty(Look(reader));
        Assert.IsType<SourceUnavailable>(Assert.Single(Look(reader)).Payload);
        StandsUntil(reader, fixture, () => { Directory.Delete(fixture.Folder, recursive: true); Directory.Move(away, fixture.Folder); });
    }

    /// <summary>What was verified is shown while the session is unavailable, and when it is back, with nothing told anew.</summary>
    private void StandsUntil(GrokLiveReader reader, GrokSessionFixture fixture, Action back)
    {
        Assert.Equal(["First", "Az"], Texts);
        Assert.NotNull(_shown.Snapshot().Unavailable);
        Assert.Equal(fixture.Root, reader.VerifiedRoot);
        back();
        Assert.DoesNotContain(Look(reader), live => live.Payload is SourceReset or BlockChanged);
        Assert.Null(_shown.Snapshot().Unavailable);
        Assert.Equal(["First", "Az"], Texts);
        Assert.Empty(Look(reader));
    }

    internal static void Junction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public void Read_WhileMetaAndTheDatabaseNameDifferentRoots_WhatWasVerifiedStands()
    {
        var fixture = Session(Running("First", "Az"));
        var reader = Reader();
        Look(reader);
        // Grok has named a root in meta.json that its database does not have yet.
        fixture.WriteMeta(json => json["latestRootBlobIdHex"] = new string('a', 64));
        for (var i = 0; i < 3; i++) Assert.Empty(Look(reader));
        Assert.Equal(["First", "Az"], Texts);
        Assert.NotNull(_shown.Snapshot().OpenTurn);
        fixture.Publish([new("First", "Azure")]);
        Look(reader);
        Assert.Equal(["First", "Azure"], Texts);
        Assert.Equal(TurnOutcome.Completed, Assert.Single(_shown.Snapshot().Turns).Outcome);
    }

    [Fact]
    public void Read_ADamagedOrVanishedSessionKeepsWhatWasVerified_IsToldWhenItLasts_AndIsTakenUpAgain()
    {
        var fixture = Session(Running("First", "Az"));
        var reader = Reader(new() { FailuresTold = 2 });
        Look(reader);
        var root = reader.VerifiedRoot;
        GrokFixtureTurn[] next = [Running("First", "Azure")];
        fixture.Publish(next);
        fixture.Tamper(fixture.Records[0]);
        Assert.Empty(Look(reader));
        Assert.IsType<SourceUnavailable>(Assert.Single(Look(reader)).Payload);
        Assert.Empty(Look(reader));
        Assert.Equal(["First", "Az"], Texts);
        Assert.Equal(root, reader.VerifiedRoot);
        // Written whole again.
        fixture.Publish(next);
        Look(reader);
        Assert.Equal(["First", "Azure"], Texts);
        Assert.Null(_shown.Snapshot().Unavailable);
        // The folder gone for a while: neither empty nor over. Back with nothing new, it is only no longer unavailable.
        var away = fixture.Folder + "-away";
        Directory.Move(fixture.Folder, away);
        Look(reader);
        Look(reader);
        Assert.NotNull(_shown.Snapshot().Unavailable);
        Assert.NotNull(_shown.Snapshot().OpenTurn);
        Directory.Move(away, fixture.Folder);
        Look(reader);
        Assert.Null(_shown.Snapshot().Unavailable);
        Assert.Equal(["First", "Azure"], Texts);
    }

    [Fact]
    public void Read_TurnsTakenBackBeginAnew()
    {
        var fixture = Session(new("First", "Done."), new("Second", "Done too."));
        var reader = Reader();
        Look(reader);
        fixture.Publish([new("First", "Done.")]);
        Assert.IsType<SourceReset>(Look(reader)[0].Payload);
        Assert.Equal(["First", "Done."], Texts);
    }

    [Fact]
    public void Read_ALongSessionBeginsWithItsNewestTurns()
    {
        GrokFixtureTurn[] turns = [.. Enumerable.Range(0, 20).Select(i => new GrokFixtureTurn("Request " + i, new string('r', 1000)))];
        var fixture = Session(turns);
        var reader = Reader(new() { SnapshotBytes = 10_000 });
        Look(reader);
        var requests = _shown.Snapshot().Blocks.Where(block => block.Kind == BlockKind.UserText).Select(block => block.Text).ToList();
        Assert.InRange(requests.Count, 2, 5);
        Assert.Equal("Request 19", requests[^1]);
        fixture.Publish([.. turns, Running("Request 20", null)]);
        Look(reader);
        Assert.Equal([.. requests, "Request 20"], _shown.Snapshot().Blocks.Where(block => block.Kind == BlockKind.UserText).Select(block => block.Text));
    }

    private static GrokTurn Turn(int i, string user, string reply) => new(i, "r" + i, "t" + i, "m" + i, user, null, reply, null, GrokTurn.Done, null, "grok-fixture");

    private GrokRead Ready(string root, params GrokTurn[] turns) => new(GrokReadStatus.Ready, new GrokSession(_id, _home, "", root, null, false, null, default, default, turns));

    [Fact]
    public void Read_ASessionBackWithNoWordsOfTheUsersInItKeepsWhatIsShown()
    {
        // The user's words are not written yet, or were an image alone.
        var ready = Ready("a", Turn(0, "", "One"), Turn(1, "", "Two"));
        var reads = new Queue<GrokRead>([ready, GrokRead.Unavailable("held"), ready]);
        var reader = new GrokLiveReader(Stamp, _ => reads.Dequeue(), () => null, new() { FailuresTold = 1 });
        Look(reader);
        Look(reader);
        Assert.Equal("held", _shown.Snapshot().Unavailable);
        Assert.DoesNotContain(Look(reader), live => live.Payload is SourceReset);
        var state = _shown.Snapshot();
        Assert.Null(state.Unavailable);
        Assert.Equal(["One", "Two"], state.Blocks.Select(block => block.Text));
        Assert.Equal([TurnOutcome.Completed, TurnOutcome.Completed], state.Turns.Select(turn => turn.Outcome!.Value));
    }

    [Fact]
    public void Read_OnlyTheNewestTurnsAreFollowed_AndNoTextOfAnyIsKept()
    {
        GrokRead? next = null;
        var reader = new GrokLiveReader(Stamp, _ => next!, () => null);
        var turns = new List<GrokTurn>();
        var held = Follow();
        GC.Collect();
        Assert.All(held, text => Assert.False(text.IsAlive));
        Assert.Equal((GrokLiveReader.Window, 200 - GrokLiveReader.Window), reader.Kept);
        // A turn long past is still known for itself: another in its place is another session's.
        for (var i = 0; i < 200; i++) turns.Add(Turn(i, "u", "r"));
        turns[3] = turns[3] with { RecordHash = "other", TurnId = "other" };
        next = Ready("replaced", [.. turns]);
        Assert.IsType<SourceReset>(reader.Poll()[0].Payload);

        [MethodImpl(MethodImplOptions.NoInlining)]
        List<WeakReference> Follow()
        {
            var texts = new List<WeakReference>();
            var given = new List<GrokTurn>();
            for (var i = 0; i < 200; i++)
            {
                given.Add(Turn(i, new string('u', 1000), new string('r', 10_000)));
                texts.Add(new WeakReference(given[i].Reply));
                next = Ready("root" + i, [.. given]);
                Assert.DoesNotContain(reader.Poll(), live => live.Payload is SourceReset);
            }
            next = null;
            return texts;
        }
    }

    [Fact]
    public async Task ReadAsync_StoppedInTheMiddleOfAState_GoesOnWithTheRestOfIt()
    {
        var fixture = Session(new("First", "Done."), new("Second", "Done too."), Running("Third", "Az"));
        await using var reader = Reader(new() { Interval = TimeSpan.FromMilliseconds(5) });
        using var stop = new CancellationTokenSource();
        var events = new List<LiveEvent>();
        await foreach (var live in reader.ReadAsync(stop.Token))
        {
            events.Add(live);
            if (events.Count == 2) stop.Cancel();
        }
        Assert.Equal(2, events.Count);
        // The root is the one told already, and what is left of it is given all the same.
        Assert.Equal(fixture.Root, reader.VerifiedRoot);
        reader.Finish();
        await foreach (var live in reader.ReadAsync(CancellationToken.None)) events.Add(live);
        Assert.Equal(Reader().Poll(), events);
    }

    [Fact]
    public void Wait_GrowsWithEachFailure_UpToTheLongest()
    {
        var reader = new GrokLiveReader(Stamp, _ => GrokRead.Unavailable("held"), () => null);
        var waits = new List<double>();
        for (var i = 0; i < 7; i++) { reader.Poll(); waits.Add(reader.Wait(read: true, TimeSpan.Zero).TotalMilliseconds); }
        Assert.Equal(new[] { 250.0, 500, 1000, 2000, 4000, 5000, 5000 }, waits);
    }

    [Fact]
    public async Task ReadAsync_TriesAgainAfterAFailure_AndReadsOnceMoreWhenTheAgentExits()
    {
        var turn = new GrokTurn(0, "r1", "t1", "m1", "First", null, "Az", null, 1, null, null);
        GrokSession At(string root, GrokTurn now) => new(_id, _home, "", root, null, false, null, default, default, [now]);
        var reads = new Queue<GrokRead>([GrokRead.Unavailable("held"), new(GrokReadStatus.Ready, At("a", turn)), GrokRead.Unavailable("held"),
            new(GrokReadStatus.Ready, At("b", turn with { RecordHash = "r2", Reply = "Azure", State = GrokTurn.Done }))]);
        await using var reader = new GrokLiveReader(Stamp, _ => reads.Dequeue(), () => null, new() { Interval = TimeSpan.FromMilliseconds(1), ReadGap = TimeSpan.FromMilliseconds(1) });
        await foreach (var live in reader.ReadAsync(CancellationToken.None))
        {
            _shown.Apply(live);
            // The agent exits in the middle of its turn; the first look after that fails.
            if (live.Payload is BlockChanged { Kind: BlockKind.AssistantText, Change: BlockChange.Start }) reader.Finish();
        }
        Assert.Empty(reads);
        Assert.Equal(["First", "Azure"], Texts);
        Assert.Equal(TurnOutcome.Completed, Assert.Single(_shown.Snapshot().Turns).Outcome);
    }

    private HybridLiveTarget Target(string? session = null) => new("grok", _home, session ?? _id, Stamp);

    [Fact]
    public async Task Open_GivesTheSessionFromItsAppearanceToTheAgentsExit()
    {
        Assert.Null(HybridLiveSourceFactory.Open(Target()));
        // Made at Grok's start, with its database still to come.
        var folder = Directory.CreateDirectory(Path.Combine(GrokHistoryReader.SessionsFolder(_home), _id)).FullName;
        Assert.Null(HybridLiveSourceFactory.Open(Target()));
        Directory.Delete(folder);
        var fixture = Session(Running("First", "Az"));
        Assert.Null(HybridLiveSourceFactory.Open(Target(CanonicalGuid.New())));
        Assert.Null(HybridLiveSourceFactory.Open(Target("../" + _id)));
        await using var source = HybridLiveSourceFactory.Open(Target(), new() { Interval = TimeSpan.FromMilliseconds(5) })!;
        Assert.False(source.StartsLate);
        await foreach (var live in source.Events.ReadAsync(CancellationToken.None))
        {
            _shown.Apply(live);
            if (live.Payload is not BlockChanged { Kind: BlockKind.AssistantText, Change: BlockChange.Start }) continue;
            // Written as the agent exits.
            fixture.Publish([new("First", "Azure")]);
            source.Finish();
        }
        Assert.Equal(["First", "Azure"], Texts);
        Assert.Equal(TurnOutcome.Completed, Assert.Single(_shown.Snapshot().Turns).Outcome);
    }

    [Fact]
    public async Task Open_OfALongSession_SaysThatItStartsLate()
    {
        Session([.. Enumerable.Range(0, 20).Select(i => new GrokFixtureTurn("Request " + i, new string('r', 1000)))]);
        await using var source = HybridLiveSourceFactory.Open(Target(), new() { SnapshotBytes = 10_000 })!;
        await foreach (var _ in source.Events.ReadAsync(CancellationToken.None)) break;
        Assert.True(source.StartsLate);
    }

    [Fact]
    public async Task Open_OfASessionThatCannotBeRead_TellsSo_AndShowsNothing()
    {
        var fixture = Session(new GrokFixtureTurn("First", "Done."));
        // Its folder is the pane's, and what is in it says that it is another's.
        fixture.WriteMeta(json => json["sessionId"] = CanonicalGuid.New());
        await UnavailableAsync("another session");
        fixture.WriteMeta(json => json["sessionId"] = _id);
        File.WriteAllText(fixture.Database, new string('x', 8192));
        File.Delete(fixture.Database + "-wal");
        await UnavailableAsync("not a database");

        async Task UnavailableAsync(string reason)
        {
            GrokHistoryReader.ForgetUnder(_home);
            Assert.Empty(HybridLiveSourceFactory.Prompts(Target()));
            await using var source = HybridLiveSourceFactory.Open(Target(), new() { FailuresTold = 1, Interval = TimeSpan.FromMilliseconds(1) })!;
            source.Finish();
            var events = new List<LiveEvent>();
            await foreach (var live in source.Events.ReadAsync(CancellationToken.None)) events.Add(live);
            Assert.Contains(reason, Assert.IsType<SourceUnavailable>(Assert.Single(events).Payload).Reason);
        }
    }

    [Fact]
    public void Prompts_AreThoseOfThePanesOwnSession_SoThatAnothersProveNothing()
    {
        var other = CanonicalGuid.New();
        Assert.Empty(HybridLiveSourceFactory.Prompts(Target()));
        var fixture = Session(new GrokFixtureTurn("First", "Done."));
        var first = Assert.Single(HybridLiveSourceFactory.Prompts(Target()));
        var proof = new PaneProof();
        proof.Began("grok", _id, first.At!.Value.AddMinutes(-5));
        proof.Entered(DraftSubmit.Text, blocked: false, first.At.Value.AddMilliseconds(1));
        bool Proved() => proof.Holds(_id, HybridLiveSourceFactory.Prompts(Target()), TimeSpan.Zero);
        GrokFixtureTurn[] turns = [new("First", "Done."), Running("Second", null)];
        _fixtures.Add(GrokSessionFixture.Create(_home, other, turns, workspace: _home));
        Assert.Equal(2, HybridLiveSourceFactory.Prompts(Target(other)).Count);
        Assert.False(Proved());
        fixture.Publish(turns);
        Assert.Equal(["First", "Second"], HybridLiveSourceFactory.Prompts(Target()).Select(prompt => prompt.Text));
        Assert.True(Proved());
    }

    [Fact]
    public void Prompts_OfADatabaseDamagedSinceItWasRead_AreNotTakenFromMemory()
    {
        var fixture = Session(new GrokFixtureTurn("First", "Done."));
        Assert.Equal(GrokReadStatus.Ready, GrokHistoryReader.Read(_home, _id, shown: true).Status);
        Assert.Single(HybridLiveSourceFactory.Prompts(Target()));
        // meta.json names the root that was verified all the while.
        fixture.Tamper(fixture.Records[0]);
        Assert.Equal(GrokReadStatus.Ready, GrokHistoryReader.Read(_home, _id, shown: true).Status);
        Assert.Empty(HybridLiveSourceFactory.Prompts(Target()));
    }

    [Fact]
    public void Read_NothingReachedThroughALinkIsRead()
    {
        var fixture = Session(new GrokFixtureTurn("First", "Done."));
        var link = _home + "-link";
        Junction(link, _home);
        try { Refused(link); }
        finally { Directory.Delete(link); }
        // Each file of it. A junction in its place is as much a link, and any user may make one.
        foreach (var file in new[] { "meta.json", "session.sqlite", "session.sqlite-wal", "session.sqlite-shm" })
        {
            var (path, away) = (Path.Combine(fixture.Folder, file), Path.Combine(_home, file));
            var there = File.Exists(path);
            if (there) File.Move(path, away);
            Junction(path, _home);
            Refused(_home);
            Directory.Delete(path);
            if (there) File.Move(away, path);
        }
        Look(Reader());
        Assert.Equal(["First", "Done."], Texts);

        void Refused(string home)
        {
            var reader = new GrokLiveReader(home, _id, Stamp, new() { FailuresTold = 1 });
            Assert.Contains("link", Assert.IsType<SourceUnavailable>(Assert.Single(reader.Poll()).Payload).Reason);
            Assert.Empty(HybridLiveSourceFactory.Prompts(Target() with { Home = home }));
        }
    }

    [Fact]
    public async Task Finish_OfASessionThatCannotBeRead_SaysSoAtLast_WithTheUsualSettings()
    {
        var fixture = Session(new GrokFixtureTurn("First", "Done."));
        fixture.Tamper(fixture.Records[0]);
        await using var source = HybridLiveSourceFactory.Open(Target())!;
        source.Finish();
        var events = new List<LiveEvent>();
        await foreach (var live in source.Events.ReadAsync(CancellationToken.None)) events.Add(live);
        Assert.IsType<SourceUnavailable>(Assert.Single(events).Payload);
    }
}
