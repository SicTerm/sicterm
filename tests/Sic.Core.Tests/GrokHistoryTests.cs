using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// Grok's history, resume and follower turns, on synthetic Grok-shaped sessions this test writes in a folder of its own
/// (<see cref="GrokSessionFixture"/>): no real request, reply, session id or path.
/// </summary>
public sealed class GrokHistoryTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "sic-grok-history-" + Guid.NewGuid().ToString("N"));
    private readonly List<GrokSessionFixture> _fixtures = [];
    /// <summary>The copy folder this test's reads use, its own, and the override there was before it, put back on disposal.</summary>
    private readonly string _copies;
    private readonly string? _copiesBefore;

    public GrokHistoryTests()
    {
        Directory.CreateDirectory(_home);
        _copies = Path.Combine(_home, "copies");
        _copiesBefore = GrokHistoryReader.CopyFolderOverride;
        GrokHistoryReader.CopyFolderOverride = _copies;
    }

    public void Dispose()
    {
        GrokHistoryReader.CopyFolderOverride = _copiesBefore;
        foreach (var fixture in _fixtures) fixture.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private AgentDefinition Grok => new("grok", "Grok", "grok", [], _home);

    private GrokSessionFixture Session(IReadOnlyList<GrokFixtureTurn> turns, string? title = null, bool archived = false, bool holdOpen = false)
    {
        var fixture = GrokSessionFixture.Create(_home, CanonicalGuid.New(), turns, title, archived, workspace: _home, holdOpen: holdOpen);
        _fixtures.Add(fixture);
        return fixture;
    }

    private static readonly GrokFixtureTurn[] TwoTurns =
    [
        new("Name three colours of the sea", "Teal, slate and ink."),
        new("Now three of the sky", "Azure, pearl and storm.")
    ];

    private GrokRead Read(GrokSessionFixture fixture) => GrokHistoryReader.Read(_home, fixture.SessionId);

    /// <summary>The files as they are, but for one that is a pipe: when it is looked at, or only once it is opened.</summary>
    private sealed class PipeAt(string pipe, bool onlyOnceOpened = false) : IPlainFiles
    {
        public List<string> Opened { get; } = [];
        public UnixEntryKind Look(string path) => path == pipe && !onlyOnceOpened ? UnixEntryKind.Other : File.Exists(path) ? UnixEntryKind.File : UnixEntryKind.Missing;
        public (Stream Content, UnixEntryKind Kind)? Open(string path)
        {
            Opened.Add(path);
            return path == pipe ? (Stream.Null, UnixEntryKind.Other) : (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), UnixEntryKind.File);
        }
    }

    /// <summary>In a distribution a pipe where a session's file should be has its reader wait for ever: it is never opened as one, and the session is not read.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APipeInASessionsFolder_IsRefused(bool onlyOnceOpened)
    {
        var fixture = Session(TwoTurns);
        var meta = Path.Combine(fixture.Folder, GrokSessionDecoder.MetaFile);
        var copies = Path.Combine(_home, "pipe-copies");
        SqliteCopyRead<GrokSessionDecoder.Stored> Copy(IPlainFiles files) => SqliteHistory.ReadPrivateCopy(fixture.Database, connection => GrokSessionDecoder.ReadDatabase(connection), copies, files);
        void Refused(string pipe, Action<IPlainFiles> read)
        {
            var files = new PipeAt(pipe, onlyOnceOpened);
            read(files);
            Assert.Equal(onlyOnceOpened, files.Opened.Contains(pipe));
        }
        Refused(meta, files => Assert.Throws<IOException>(() => GrokSessionDecoder.ReadMeta(fixture.Folder, files)));
        Refused(meta, files => Assert.Throws<IOException>(() => GrokSessionDecoder.NoDatabaseYet(fixture.Folder, fixture.SessionId, files)));
        Refused(fixture.Database, files => Assert.False(Copy(files).Ok));
        // Regular files are read as ever, and one that is not there is told from one that is refused.
        var plain = new PipeAt("");
        Assert.Equal(fixture.SessionId, GrokSessionDecoder.ReadMeta(fixture.Folder, plain).SessionId);
        Assert.Equal(TwoTurns.Length, Copy(plain).Value!.Turns.Count);
        Assert.Throws<FileNotFoundException>(() => GrokSessionDecoder.ReadMeta(_home, plain));
        var wal = fixture.Database + "-wal";
        if (!File.Exists(wal)) File.WriteAllBytes(wal, []);
        Refused(wal, files => Assert.False(Copy(files).Ok));
        Assert.Empty(Directory.GetDirectories(copies));
    }

    [Fact]
    public void Read_HasTheEffortOfEachTurn_AndTheWindow_WhereGrokWroteThem()
    {
        var fixture = Session([TwoTurns[0] with { Effort = "high" }, TwoTurns[1]]);
        var session = Read(fixture).Session!;
        Assert.Equal(["high", null], session.Turns.Select(turn => turn.Effort));
        Assert.Equal((null, null), (session.UsedTokens, session.WindowTokens));
        fixture.Publish(TwoTurns, context: (22_155, 256_000));
        session = Read(fixture).Session!;
        Assert.Equal((22_155L, 256_000L), (session.UsedTokens, session.WindowTokens));
        Assert.Equal((22_155L, 256_000L), GrokHistoryReader.LastVerified(_home, fixture.SessionId.ToUpperInvariant()) is { } last ? (last.UsedTokens, last.WindowTokens) : default);
    }

    private string[] FilesIn(GrokSessionFixture fixture) => Directory.GetFiles(fixture.Folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    [Fact]
    public void Read_TurnsAreTheRequestsAndVisibleRepliesInOrder_NeverReasoningOrHiddenContext()
    {
        var fixture = Session(TwoTurns, title: "Colours of sea and sky");
        var read = Read(fixture);
        Assert.Equal(GrokReadStatus.Ready, read.Status);
        var session = read.Session!;
        Assert.Equal((fixture.SessionId, fixture.Root, "Colours of sea and sky"), (session.SessionId, session.Root, session.Title));
        Assert.Equal(["Name three colours of the sea", "Now three of the sky"], session.Turns.Select(turn => turn.UserText));
        Assert.Equal(["Teal, slate and ink.", "Azure, pearl and storm."], session.Turns.Select(turn => turn.Reply));
        Assert.All(session.Turns, turn => Assert.True(turn.Complete));
        Assert.All(session.Turns, turn => Assert.Equal("grok-fixture", turn.Model));
        Assert.Equal([0, 1], session.Turns.Select(turn => turn.Index));
        Assert.Equal(fixture.Records, session.Turns.Select(turn => turn.RecordHash));
        Assert.Equal(_home, session.Workspace);
        var conversation = GrokHistoryReader.ToConversation(Grok, session);
        Assert.Equal("You\nName three colours of the sea\n\nGrok\nTeal, slate and ink.\n\nYou\nNow three of the sky\n\nGrok\nAzure, pearl and storm.", conversation.Body);
        Assert.DoesNotContain(GrokSessionFixture.HiddenContext, conversation.Body);
        Assert.DoesNotContain(GrokSessionFixture.HiddenReasoning, conversation.Body);
        Assert.Equal(("grok:" + fixture.SessionId, fixture.Database, _home), (conversation.Key, conversation.SourcePath, conversation.HistoryDirectory));
        // meta.json's workspace is shown, never a resume folder: that is SicTerm's own record, or Link.
        Assert.Null(conversation.WorkingDirectory);
        Assert.False(conversation.TitleFromPrompt);
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(Grok, null, fixture.SessionId));
    }

    [Fact]
    public void Read_AReplyThatSpansAToolCallIsItsVisibleTextOnly_NeverWhatTheToolRead()
    {
        const string nonce = "slate-harbour-copper-wind-lantern-moss";
        var request = "Read note.txt and reply with its contents. " + nonce;
        var fixture = Session([new(request, "The note says hello.", Preamble: "Reading note.txt now.")]);
        var turn = Assert.Single(Read(fixture).Session!.Turns);
        Assert.Equal("Reading note.txt now.\n\nThe note says hello.", turn.Reply);
        Assert.True(turn.Complete);
        var conversation = GrokHistoryReader.ToConversation(Grok, Read(fixture).Session!);
        var source = new TranscriptSource(fixture.Database, fixture.SessionId);
        var evidence = TranscriptTail.GrokTurnReply(source, 0, nonce)!;
        Assert.Equal(turn.Reply, evidence.Reply);
        string[] shown = [turn.Reply, conversation.Body, evidence.Reply, .. TranscriptTail.Messages("grok", source).Select(message => message.Text)];
        Assert.All(shown, text => Assert.DoesNotContain(GrokSessionFixture.HiddenToolOutput, text));
        Assert.All(shown, text => Assert.DoesNotContain(GrokSessionFixture.HiddenReasoning, text));
        Assert.All(shown, text => Assert.DoesNotContain("note.txt\n", text));
    }

    [Fact]
    public void Read_NeverOpensTheDatabaseGrokWrites_ItsFolderIsLeftAsItWasAndNoCopyIsLeft()
    {
        // Closed as Grok leaves it on exit: no -wal or -shm, which a direct read-only open would have made beside it.
        var fixture = Session(TwoTurns);
        var before = FilesIn(fixture);
        var bytes = File.ReadAllBytes(fixture.Database);
        var written = File.GetLastWriteTimeUtc(fixture.Database);
        Assert.DoesNotContain(before, name => name.EndsWith("-wal", StringComparison.Ordinal) || name.EndsWith("-shm", StringComparison.Ordinal));
        var copies = Path.Combine(_home, "own-copies");
        var read = SqliteHistory.ReadPrivateCopy(fixture.Database, connection => GrokSessionDecoder.ReadDatabase(connection), copies);
        Assert.True(read.Ok, read.Reason);
        Assert.Equal(before, FilesIn(fixture));
        Assert.Equal(bytes, File.ReadAllBytes(fixture.Database));
        Assert.Equal(written, File.GetLastWriteTimeUtc(fixture.Database));
        Assert.Empty(Directory.GetFileSystemEntries(copies));
    }

    [Fact]
    public void Read_ContentStillOnlyInTheWalIsRead()
    {
        // Grok never checkpoints while a session is open: the writer here holds its connection, so every turn lives only in the WAL.
        var fixture = Session([TwoTurns[0]], holdOpen: true);
        fixture.Publish(TwoTurns);
        Assert.True(new FileInfo(fixture.Database + "-wal").Length > 0);
        var read = Read(fixture);
        Assert.Equal(GrokReadStatus.Ready, read.Status);
        Assert.Equal(2, read.Session!.Turns.Count);
        Assert.Equal("Azure, pearl and storm.", read.Session.Turns[1].Reply);
    }

    [Fact]
    public void Read_ABlobThatDoesNotMatchItsHashIsUnavailable_NeverMissingAndNeverImported()
    {
        var fixture = Session(TwoTurns);
        fixture.Tamper(fixture.Parts[1].Items[^1]);
        var read = Read(fixture);
        Assert.Equal(GrokReadStatus.Unavailable, read.Status);
        Assert.Contains("hash", read.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, fixture.SessionId));
        Assert.False(FreshStart.Replaces(new SavedPane("p", "grok", "Grok", _home, _home, fixture.SessionId, null, Unsaved: true), ResumeVerdict.Unavailable));
        var imported = GrokHistoryReader.Read(Grok, _ => null);
        Assert.Empty(imported.Sessions.Imported);
        Assert.Single(imported.Unavailable);
    }

    /// <summary>One could go on for ever, and nobody can stop the read. This one ends, and holds the very rows of the table: only its kind tells.</summary>
    [Theory]
    [InlineData("ItemTable")]
    [InlineData("cursorDiskKV")]
    public void Read_AViewInThePlaceOfATableIsUnavailable(string table)
    {
        var fixture = Session(TwoTurns);
        Assert.Equal(GrokReadStatus.Ready, Read(fixture).Status);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fixture.Database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"ALTER TABLE {table} RENAME TO kept; CREATE VIEW {table} AS SELECT * FROM kept;";
            command.ExecuteNonQuery();
        }
        var read = Read(fixture);
        Assert.Equal(GrokReadStatus.Unavailable, read.Status);
        Assert.Contains("does not hold the tables", read.Reason);
    }

    [Fact]
    public void Read_AMissingBlobIsUnavailable()
    {
        var fixture = Session(TwoTurns);
        fixture.Remove(fixture.Parts[0].User);
        Assert.Equal(GrokReadStatus.Unavailable, Read(fixture).Status);
        var other = Session(TwoTurns);
        other.Remove(other.Records[1]);
        Assert.Equal(GrokReadStatus.Unavailable, Read(other).Status);
    }

    [Fact]
    public void Read_AReplyWhoseTurnHasNotEndedIsNoReply()
    {
        // The reply is written before the turn's end (the "Root D" state): it is read, but the turn is not complete.
        var fixture = Session([TwoTurns[0], new("Now three of the sky", "Azure, pearl and storm.", State: null)]);
        var turn = Read(fixture).Session!.Turns[1];
        Assert.False(turn.Complete);
        Assert.Null(turn.Model);
        var source = new TranscriptSource(fixture.Database, fixture.SessionId);
        Assert.DoesNotContain(TranscriptTail.Messages("grok", source), message => message.Text == "Azure, pearl and storm.");
        Assert.Equal("Now three of the sky", TranscriptTail.Messages("grok", source).Last().Text);
        Assert.Null(TranscriptTail.GrokTurnReply(source, 1, "three of the sky"));
        // Running (state 1) is no end either.
        fixture.Publish([TwoTurns[0], new("Now three of the sky", "Azure, pearl and storm.", State: 1)]);
        Assert.Null(TranscriptTail.GrokTurnReply(source, 1, "three of the sky"));
        // The turn's own record says it ended: now it is the reply.
        fixture.Publish(TwoTurns);
        var evidence = TranscriptTail.GrokTurnReply(source, 1, "three of the sky");
        Assert.Equal((1, "Azure, pearl and storm.", "grok-fixture"), (evidence!.Index, evidence.Reply, evidence.Model));
        Assert.Equal("Azure, pearl and storm.", TranscriptTail.LastReply("grok", source)!.Text);
    }

    [Fact]
    public void Read_IdentityIsTheFolderMetaAndManifestTogether()
    {
        var manifest = Session(TwoTurns);
        manifest.ManifestNames(CanonicalGuid.New());
        Assert.Equal(GrokReadStatus.Unavailable, Read(manifest).Status);
        Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, manifest.SessionId));

        var meta = Session(TwoTurns);
        meta.WriteMeta(json => json["sessionId"] = CanonicalGuid.New());
        Assert.Equal(GrokReadStatus.Unavailable, Read(meta).Status);

        // meta.json behind the manifest (Grok mid-write): not read this time.
        var behind = Session([TwoTurns[0]]);
        var oldRoot = behind.Root;
        behind.Publish(TwoTurns);
        behind.WriteMeta(json => json["latestRootBlobIdHex"] = oldRoot);
        Assert.Equal(GrokReadStatus.Unavailable, Read(behind).Status);
        behind.WriteMeta();
        Assert.Equal(2, Read(behind).Session!.Turns.Count);

        // A format or origin not recorded is not read.
        var version = Session(TwoTurns);
        version.WriteMeta(json => json["schemaVersion"] = 2);
        Assert.Equal(GrokReadStatus.Unavailable, Read(version).Status);
        var origin = Session(TwoTurns);
        origin.WriteMeta(json => json["origin"] = "imported");
        Assert.Equal(GrokReadStatus.Unavailable, Read(origin).Status);
    }

    [Fact]
    public void Read_AHeldDatabaseIsUnavailableUntilLetGo_AndAVerifiedRootIsKept()
    {
        var fixture = Session([TwoTurns[0]]);
        Assert.Equal(GrokReadStatus.Ready, Read(fixture).Status);
        fixture.Publish(TwoTurns);
        using (Hold(fixture.Database))
        {
            // A new root cannot be read while the file is held; the caller keeps what it had.
            Assert.Equal(GrokReadStatus.Unavailable, Read(fixture).Status);
            Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, fixture.SessionId));
        }
        var read = Read(fixture);
        Assert.Equal(2, read.Session!.Turns.Count);
        // For display, the same root again is taken as verified, the file held or not: a root's turns never change. A resume's
        // check and a sub-agent's turn read it in full, so while it is held they get nothing.
        using (Hold(fixture.Database))
        {
            Assert.Equal(2, GrokHistoryReader.Read(_home, fixture.SessionId, shown: true).Session!.Turns.Count);
            Assert.Equal(GrokReadStatus.Unavailable, Read(fixture).Status);
            Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, fixture.SessionId));
            Assert.Null(TranscriptTail.GrokTurnCount(new TranscriptSource(fixture.Database, fixture.SessionId)));
        }
    }

    [Fact]
    public void Verify_ADatabaseChangedAfterAGoodReadIsReadAgain_ResumeAndFollowerNeverTakeTheTurnsFromMemory()
    {
        // A blob damaged after a good read, meta.json unchanged.
        var tampered = Session(TwoTurns);
        var source = new TranscriptSource(tampered.Database, tampered.SessionId);
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(Grok, null, tampered.SessionId));
        Assert.Equal(2, TranscriptTail.GrokTurnCount(source));
        tampered.Tamper(tampered.Records[1]);
        Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, tampered.SessionId));
        Assert.Null(TranscriptTail.GrokTurnCount(source));
        Assert.Null(TranscriptTail.GrokTurnReply(source, 1, "three of the sky"));
        Assert.Equal(GrokReadStatus.Unavailable, Read(tampered).Status);

        // The manifest moved to another session after a good read, meta.json unchanged.
        var renamed = Session(TwoTurns);
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(Grok, null, renamed.SessionId));
        renamed.ManifestNames(CanonicalGuid.New());
        Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, renamed.SessionId));
        Assert.Null(TranscriptTail.GrokTurnCount(new TranscriptSource(renamed.Database, renamed.SessionId)));
    }

    [Fact]
    public void Verify_ADoneStatusCountsOnlyForATurnWithAnIdItNames()
    {
        var fixture = Session([new("A request with no turn id", "Its reply.", WithoutTurnId: true)]);
        var turn = Assert.Single(Read(fixture).Session!.Turns);
        Assert.Null(turn.TurnId);
        Assert.False(turn.Complete);
        Assert.Null(TranscriptTail.GrokTurnReply(new TranscriptSource(fixture.Database, fixture.SessionId), 0, "no turn id"));
    }

    [Fact]
    public void Bounds_ARootThatNamesOneBlobOverAndOverIsRefused_BeforeItAddsUp()
    {
        // One 1 MiB reply named nine times: past the reply's length bound.
        var reply = Session([new("Repeated reply", new string('r', 1024 * 1024), ReplyRepeats: 9)]);
        var replyRead = Read(reply);
        Assert.Equal(GrokReadStatus.Unavailable, replyRead.Status);
        Assert.Contains("longer", replyRead.Reason, StringComparison.Ordinal);
        // One 2 MiB hidden item named 130 times: past what one read takes in all, though no text is ever shown.
        var padded = Session([new("Repeated padding", "Short reply.", PaddingBytes: 2 * 1024 * 1024, PaddingRepeats: 130)]);
        var paddedRead = Read(padded);
        Assert.Equal(GrokReadStatus.Unavailable, paddedRead.Status);
        Assert.Contains("more than SicTerm reads of one session", paddedRead.Reason, StringComparison.Ordinal);
        // The same, named a few times only, is read.
        Assert.Equal(GrokReadStatus.Ready, Read(Session([new("A few", "Short reply.", PaddingBytes: 1024, PaddingRepeats: 3, ReplyRepeats: 2)])).Status);
    }

    [Fact]
    public void Bounds_TheProtobufReaderRefusesOverflowAndTooManyFields()
    {
        // Field 1, varint: nine bytes of seven ones, then a tenth byte that may hold the 64th bit alone.
        byte[] Varint(byte last) => [0x08, .. Enumerable.Repeat((byte)0xFF, 9), last];
        Assert.Equal(ulong.MaxValue, Assert.Single(GrokSessionDecoder.Proto.Parse(Varint(0x01))).Value);
        Assert.Throws<InvalidDataException>(() => GrokSessionDecoder.Proto.Parse(Varint(0x02)));
        Assert.Throws<InvalidDataException>(() => GrokSessionDecoder.Proto.Parse(Varint(0x7F)));
        var many = Enumerable.Range(0, GrokSessionDecoder.FieldLimit + 1).SelectMany(_ => new byte[] { 0x08, 0x00 }).ToArray();
        Assert.Throws<InvalidDataException>(() => GrokSessionDecoder.Proto.Parse(many));
        // Text past its bound throws before it is decoded.
        var text = GrokSessionDecoder.Proto.Parse(new byte[] { 0x0A, 0x05, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o' });
        Assert.Equal("hello", GrokSessionDecoder.Proto.Text(text, 1, 5));
        Assert.Throws<InvalidDataException>(() => GrokSessionDecoder.Proto.Text(text, 1, 4));
    }

    [Fact]
    public void Import_ATitleArrivingLateIsReadAndOneThatEchoesTheRequestCountsAsMadeFromIt()
    {
        var fixture = Session(TwoTurns);
        string? known = null;
        var first = GrokHistoryReader.Read(Grok, _ => known).Sessions.Imported.Single();
        Assert.Equal(("Name three colours of the sea", true), (first.Conversation.Title, first.Conversation.TitleFromPrompt));
        known = first.Fingerprint;
        Assert.Equal(1, GrokHistoryReader.Read(Grok, _ => known).Sessions.Unchanged);
        // Grok's first title is the request itself: still made from it.
        fixture.WriteMeta(json => json["title"] = "Name three colours of the sea");
        var echo = GrokHistoryReader.Read(Grok, _ => known).Sessions.Imported.Single();
        Assert.True(echo.Conversation.TitleFromPrompt);
        // Its generated title, written later with the root unchanged, moves the fingerprint and titles the conversation.
        known = echo.Fingerprint;
        fixture.WriteMeta(json => json["title"] = "Sea and sky palettes");
        var named = GrokHistoryReader.Read(Grok, _ => known).Sessions.Imported.Single();
        Assert.Equal(("Sea and sky palettes", false), (named.Conversation.Title, named.Conversation.TitleFromPrompt));
    }

    [Fact]
    public void Import_AnArchivedSessionIsStillReadAndResumes_ItsFlagIsShownOnly()
    {
        var fixture = Session(TwoTurns, archived: true);
        var read = Read(fixture);
        Assert.True(read.Session!.Archived);
        Assert.Single(GrokHistoryReader.Read(Grok, _ => null).Sessions.Imported);
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(Grok, null, fixture.SessionId));
    }

    [Fact]
    public void Resume_AbsentOrEmptySessionsHoldNothing_AnEmptyOneTakesItsIdSoARestartGetsANewOne()
    {
        var absent = CanonicalGuid.New();
        Assert.Equal(GrokReadStatus.Missing, GrokHistoryReader.Read(_home, absent).Status);
        Assert.Equal(ResumeVerdict.SessionMissing, ResumeSource.Check(Grok, null, absent));
        Assert.False(GrokHistoryReader.IdTaken(_home, absent));
        var empty = Session([]);
        Assert.Equal(GrokReadStatus.Ready, Read(empty).Status);
        Assert.Equal(ResumeVerdict.SessionMissing, ResumeSource.Check(Grok, null, empty.SessionId));
        Assert.Empty(GrokHistoryReader.Read(Grok, _ => null).Sessions.Imported);
        Assert.True(GrokHistoryReader.IdTaken(_home, empty.SessionId));
        var pane = new SavedPane("p", "grok", "Grok", _home, _home, empty.SessionId, null, Unsaved: true);
        Assert.True(FreshStart.Replaces(pane, ResumeVerdict.SessionMissing));
        Assert.Equal(pane, FreshStart.ForRestart(pane, "grok", DateTimeOffset.UtcNow));
        var renewed = FreshStart.ForRestart(pane, "grok", DateTimeOffset.UtcNow, idTaken: true);
        Assert.True(CanonicalGuid.IsValid(renewed.SessionId));
        Assert.NotEqual(empty.SessionId, renewed.SessionId);
        Assert.True(renewed.Unsaved);
        // Not a Grok id: never a path, never "missing".
        Assert.Equal(GrokReadStatus.Unavailable, GrokHistoryReader.Read(_home, "..\\x").Status);
        Assert.Null(GrokHistoryReader.DatabasePath(_home, "ses_x"));
    }

    [Fact]
    public void Resume_AFolderGrokLeftWithNoDatabaseIsEmpty_SoItsPaneStartsAgainUnderANewId()
    {
        // Grok closed before its first message: the session's folder, its own meta.json naming no root, and no database or WAL.
        foreach (var root in new[] { "", ",\"latestRootBlobIdHex\":null" })
        {
            var id = CanonicalGuid.New();
            NoDatabaseFolder(id, "{\"schemaVersion\":1,\"sessionId\":\"" + id + "\",\"origin\":\"host-native\"" + root + "}");
            Assert.Equal(GrokReadStatus.Empty, GrokHistoryReader.Read(_home, id).Status);
            Assert.Equal(ResumeVerdict.SessionMissing, ResumeSource.Check(Grok, null, id));
            Assert.True(GrokHistoryReader.IdTaken(_home, id));
            var pane = new SavedPane("p", "grok", "Grok", _home, _home, id, null, Unsaved: true);
            Assert.True(FreshStart.Replaces(pane, ResumeSource.Check(Grok, null, id)));
            Assert.NotEqual(id, FreshStart.ForRestart(pane, "grok", DateTimeOffset.UtcNow, idTaken: true).SessionId);
        }
        // Neither is listed, nor reported as unreadable.
        var import = GrokHistoryReader.Read(Grok, _ => null);
        Assert.Empty(import.Sessions.Imported);
        Assert.Empty(import.Unavailable);
        // A database with no meta.json beside it is not empty: it may hold turns, so it is only unreadable for now.
        var fixture = Session([new("Request", "Reply.")]);
        File.Delete(Path.Combine(fixture.Folder, "meta.json"));
        Assert.Equal(GrokReadStatus.Unavailable, Read(fixture).Status);
    }

    [Theory]
    [InlineData(null)]                                                                        // no meta.json at all
    [InlineData("{\"schemaVersion\":1,\"sessionId\":\"{other}\"}")]                           // another session's id
    [InlineData("{\"schemaVersion\":1}")]                                                     // no id
    [InlineData("{\"schemaVersion\":1,\"sessionId\":7}")]                                     // an id that is no text
    [InlineData("{\"schemaVersion\":1,\"sessionId\":\"{ID}\"}")]                              // the id in other case
    [InlineData("{\"schemaVersion\":2,\"sessionId\":\"{id}\"}")]                              // a format SicTerm does not read
    [InlineData("{\"sessionId\":\"{id}\"}")]                                                  // no format
    [InlineData("{\"schemaVersion\":1,\"sessionId\":\"{id}\",\"latestRootBlobIdHex\":\"not-a-hash\"}")]
    [InlineData("{\"schemaVersion\":1,\"sessionId\":\"{id}\",\"latestRootBlobIdHex\":\"\"}")]
    [InlineData("{\"schemaVersion\":1,\"sessionId\":\"{id}\",\"latestRootBlobIdHex\":42}")]
    [InlineData("{\"schemaVersion\":1,\"sessionId\":\"{id}\",\"latestRootBlobIdHex\":{}}")]
    [InlineData("[]")]
    [InlineData("{ not json")]
    public void Absence_AFolderWithNoDatabaseIsEmptyOnlyOnProof_AnythingElseIsUnavailable_EvenBeforeAnyImport(string? meta)
    {
        var id = CanonicalGuid.New();
        NoDatabaseFolder(id, meta?.Replace("{other}", CanonicalGuid.New()).Replace("{id}", id).Replace("{ID}", id.ToUpperInvariant()));
        Assert.Equal(GrokReadStatus.Unavailable, GrokHistoryReader.Read(_home, id).Status);
        Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, id));
        var pane = new SavedPane("p", "grok", "Grok", _home, _home, id, null, Unsaved: true);
        Assert.False(FreshStart.Replaces(pane, ResumeSource.Check(Grok, null, id)));
        Assert.True(GrokHistoryReader.IdTaken(_home, id));
        var import = GrokHistoryReader.Read(Grok, _ => null);
        Assert.Empty(import.Sessions.Imported);
        Assert.Contains(import.Unavailable, line => line.StartsWith(id, StringComparison.Ordinal));
    }

    private void NoDatabaseFolder(string id, string? meta)
    {
        var folder = Path.Combine(GrokHistoryReader.SessionsFolder(_home), id);
        Directory.CreateDirectory(folder);
        if (meta is not null) File.WriteAllText(Path.Combine(folder, "meta.json"), meta);
    }

    [Fact]
    public void Read_AGrokHomeThatCannotBeListedIsUnavailable_OneThatIsSimplyAbsentIsMissing()
    {
        // No Grok home at all, under a folder that can be listed: verified absent.
        var nowhere = Path.Combine(_home, "no-grok-here");
        Assert.Equal(GrokReadStatus.Missing, GrokHistoryReader.Read(nowhere, CanonicalGuid.New()).Status);
        // A home on a drive that is not there (an offline share answers so too): nothing can be listed, so nothing is known.
        var used = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        var letter = "QRSTUVWXYZ".FirstOrDefault(candidate => !used.Contains(candidate));
        Assert.NotEqual('\0', letter);
        var offline = letter + ":\\sic-grok-test\\.grok";
        Assert.Equal(GrokReadStatus.Unavailable, GrokHistoryReader.Read(offline, CanonicalGuid.New()).Status);
        Assert.Equal(ResumeVerdict.Unavailable, GrokHistoryReader.Check(Grok with { HistoryDirectory = offline }, CanonicalGuid.New()));
    }

    [Fact]
    public void Absence_OnlyAFullListingProvesIt_AFolderThatCannotBeListedIsNeverMissingOrEmpty()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Session([new("Request", "Reply.")]);
        var sessions = GrokHistoryReader.SessionsFolder(_home);
        var absent = CanonicalGuid.New();
        // The session's own folder, which cannot be listed: not empty, so its id is neither replaced nor reused.
        using (Deny(fixture.Folder))
        {
            Assert.Equal(GrokReadStatus.Unavailable, Read(fixture).Status);
            Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, fixture.SessionId));
            Assert.True(GrokHistoryReader.IdTaken(_home, fixture.SessionId));
        }
        // The sessions folder, which cannot be listed: an id not seen there is not known absent.
        using (Deny(sessions))
        {
            Assert.Equal(GrokReadStatus.Unavailable, GrokHistoryReader.Read(_home, absent).Status);
            Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, absent));
            Assert.True(GrokHistoryReader.IdTaken(_home, absent));
        }
        // Listed again, the truth: one session there, the other absent.
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(Grok, null, fixture.SessionId));
        Assert.Equal(GrokReadStatus.Missing, GrokHistoryReader.Read(_home, absent).Status);
        Assert.False(GrokHistoryReader.IdTaken(_home, absent));
    }

    [Fact]
    public void Absence_AConversationTheCatalogHoldsIsNeverTakenForEmpty_OnlyAFolderVerifiedGoneIsMissing()
    {
        var empty = Session([]);
        Assert.Equal(ResumeVerdict.SessionMissing, GrokHistoryReader.Check(Grok, empty.SessionId));
        Assert.Equal(ResumeVerdict.Unavailable, GrokHistoryReader.Check(Grok, empty.SessionId, known: true));
        var entry = new Conversation("grok", empty.SessionId, "Held", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, empty.Database, _home, "");
        Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, entry, empty.SessionId));
        Assert.False(FreshStart.Replaces(new SavedPane("p", "grok", "Grok", _home, _home, empty.SessionId, null, Unsaved: true), ResumeSource.Check(Grok, entry, empty.SessionId)));
        // A folder with no database, for a conversation the catalog holds: the same.
        var bare = CanonicalGuid.New();
        Directory.CreateDirectory(Path.Combine(GrokHistoryReader.SessionsFolder(_home), bare));
        Assert.Equal(ResumeVerdict.Unavailable, GrokHistoryReader.Check(Grok, bare, known: true));
        // Its folder gone for certain (not in the listing): missing for a session nothing holds, but a conversation the catalog
        // holds is never replaced by itself: unavailable, and the user chooses.
        var gone = CanonicalGuid.New();
        Assert.Equal(ResumeVerdict.SessionMissing, GrokHistoryReader.Check(Grok, gone));
        Assert.Equal(ResumeVerdict.Unavailable, GrokHistoryReader.Check(Grok, gone, known: true));
        var goneEntry = entry with { SessionId = gone };
        Assert.False(FreshStart.Replaces(new SavedPane("p", "grok", "Grok", _home, _home, gone, null, Unsaved: true), ResumeSource.Check(Grok, goneEntry, gone)));
    }

    [Fact]
    public void Absence_AMetaThatNamesARootWithItsDatabaseGoneIsUnavailable_NeverEmpty_EvenBeforeAnyImport()
    {
        // A session whose database and WAL are gone for now (Grok writing, a sync, a restore), meta.json still naming its root.
        var fixture = Session([new("Request", "Reply.")]);
        fixture.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(fixture.Folder, GrokSessionDecoder.DatabaseFile + "*")) File.Delete(file);
        var read = Read(fixture);
        Assert.Equal(GrokReadStatus.Unavailable, read.Status);
        Assert.Contains("names a root", read.Reason, StringComparison.Ordinal);
        Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(Grok, null, fixture.SessionId));
        var pane = new SavedPane("p", "grok", "Grok", _home, _home, fixture.SessionId, null, Unsaved: true);
        Assert.False(FreshStart.Replaces(pane, ResumeSource.Check(Grok, null, fixture.SessionId)));
        Assert.True(GrokHistoryReader.IdTaken(_home, fixture.SessionId));
        // The import does not list it, and says it was not read, so it is read again next time.
        var import = GrokHistoryReader.Read(Grok, _ => null);
        Assert.Empty(import.Sessions.Imported);
        Assert.Contains(import.Unavailable, line => line.StartsWith(fixture.SessionId, StringComparison.Ordinal));
        // A meta.json that cannot be read, with no database beside it: unavailable too, never empty.
        File.WriteAllText(Path.Combine(fixture.Folder, GrokSessionDecoder.MetaFile), "{ not json");
        Assert.Equal(GrokReadStatus.Unavailable, Read(fixture).Status);
    }

    [Fact]
    public void Copies_AreMadeOnlyUnderAFolderReachedThroughNoLink_AndPruningDeletesOnlyFoldersSicTermMade()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Session(TwoTurns);
        // A victim folder, standing for an agent's history, and a junction to it as the copy root.
        var victim = Path.Combine(_home, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "keep.txt"), "kept");
        var junction = Path.Combine(_home, "redirected-copies");
        Junction(junction, victim);
        var redirected = SqliteHistory.ReadPrivateCopy(fixture.Database, connection => GrokSessionDecoder.ReadDatabase(connection), junction);
        Assert.False(redirected.Ok);
        Assert.Contains("link", redirected.Reason, StringComparison.Ordinal);
        // Below the junction too.
        Assert.False(SqliteHistory.ReadPrivateCopy(fixture.Database, connection => GrokSessionDecoder.ReadDatabase(connection), Path.Combine(junction, "below")).Ok);
        Assert.Equal(["keep.txt"], Directory.GetFileSystemEntries(victim).Select(Path.GetFileName));

        // Pruning: an old copy SicTerm made goes; a folder of the same name with no mark, any other folder, and a junction named as
        // a copy (whose target holds a mark) stay, the junction's target untouched.
        var root = Path.Combine(_home, "prune");
        Directory.CreateDirectory(root);
        string Copy(string name, bool marked)
        {
            var folder = Path.Combine(root, name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "copy.sqlite"), "x");
            if (marked) File.WriteAllBytes(Path.Combine(folder, SqliteHistory.CopyMark), []);
            return folder;
        }
        var own = Copy(SqliteHistory.CopyPrefix + new string('a', 32), marked: true);
        var unmarked = Copy(SqliteHistory.CopyPrefix + new string('b', 32), marked: false);
        var other = Copy("not-a-copy", marked: true);
        var nested = Copy(SqliteHistory.CopyPrefix + new string('c', 32), marked: true);
        Directory.CreateDirectory(Path.Combine(nested, "inner"));
        File.WriteAllBytes(Path.Combine(victim, SqliteHistory.CopyMark), []);
        var linked = Path.Combine(root, SqliteHistory.CopyPrefix + new string('d', 32));
        Junction(linked, victim);
        foreach (var folder in new[] { own, unmarked, other, nested }) Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddHours(-2));
        SqliteHistory.PruneCopies(root, DateTime.UtcNow.AddHours(-1));
        Assert.False(Directory.Exists(own));
        Assert.True(Directory.Exists(unmarked) && Directory.Exists(other) && Directory.Exists(nested) && Directory.Exists(linked));
        Assert.True(File.Exists(Path.Combine(nested, "copy.sqlite")));
        Assert.Equal(["keep.txt", SqliteHistory.CopyMark], Directory.GetFileSystemEntries(victim).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        // Pruning under a root reached through a link deletes nothing.
        SqliteHistory.PruneCopies(junction, DateTime.UtcNow.AddHours(1));
        Assert.Equal(2, Directory.GetFileSystemEntries(victim).Length);
        Directory.Delete(linked);
        Directory.Delete(junction);
    }

    [Fact]
    public void Copies_ATestsOwnCopyFolderIsTheOneItsReadsUse()
    {
        var fixture = Session(TwoTurns);
        Assert.Equal(_copies, GrokHistoryReader.CopyFolderOverride);
        Assert.Equal(GrokReadStatus.Ready, Read(fixture).Status);
        Assert.True(Directory.Exists(_copies));
        Assert.Empty(Directory.GetFileSystemEntries(_copies));
        // A copy folder that cannot be made (a file is in its place): the read uses it, so it is unavailable.
        File.WriteAllText(Path.Combine(_home, "not-a-folder"), "");
        GrokHistoryReader.CopyFolderOverride = Path.Combine(_home, "not-a-folder");
        try { Assert.Equal(GrokReadStatus.Unavailable, Read(fixture).Status); }
        finally { GrokHistoryReader.CopyFolderOverride = _copies; }
    }

    /// <summary>Takes away the current user's right to list <paramref name="folder"/> until disposed.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IDisposable Deny(string folder)
    {
        var info = new DirectoryInfo(folder);
        var rule = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        var security = info.GetAccessControl();
        security.AddAccessRule(rule);
        info.SetAccessControl(security);
        return new Undo(() =>
        {
            var restored = info.GetAccessControl();
            restored.RemoveAccessRule(rule);
            info.SetAccessControl(restored);
        });
    }

    /// <summary>
    /// Keeps <paramref name="database"/> from being opened until disposed. Grok's reader copies the file and has SQLite open the copy alone, so
    /// a lock of SQLite's on the original does not stop it: only an open that is refused does. Windows refuses one while the file is shared with
    /// nobody; elsewhere that is advice the reader does not ask for, so the right to read is taken away (which does not stop root).
    /// </summary>
    private static IDisposable Hold(string database)
    {
        if (OperatingSystem.IsWindows()) return new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var mode = File.GetUnixFileMode(database);
        File.SetUnixFileMode(database, UnixFileMode.None);
        return new Undo(() => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(database, mode); });
    }

    private sealed class Undo(Action undo) : IDisposable { public void Dispose() => undo(); }

    /// <summary>A directory junction at <paramref name="link"/> to <paramref name="target"/> (no elevation needed, unlike a symbolic link).</summary>
    internal static void Junction(string link, string target)
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 && (new DirectoryInfo(link).Attributes & FileAttributes.ReparsePoint) != 0, "The junction was not made.");
    }

    [Fact]
    public void Follower_ATurnIsTheFirstAfterTheBaselineThatCarriesTheMarker_ItsOwnReplyOnly()
    {
        const string nonce = "amber-quiet-river-stone-lamp-field";
        var pointer = "[From Claude Code (lead) -> Reviewer] Check it - full brief at C:\\b\\reviewer-" + nonce + ".md; read it and follow its instructions.";
        var fixture = Session([new(pointer, "First reply.")]);
        var source = new TranscriptSource(fixture.Database, fixture.SessionId);
        Assert.Equal(1, TranscriptTail.GrokTurnCount(source));
        Assert.Equal((0, "First reply."), (TranscriptTail.GrokTurnReply(source, 0, nonce)!.Index, TranscriptTail.GrokTurnReply(source, 0, nonce)!.Reply));
        // The same words sent again: the earlier turn, before the baseline, is never this one's.
        const string followUp = "[From Claude Code (lead) -> Reviewer] And again.";
        fixture.Publish([new(pointer, "First reply."), new(followUp, "Second reply."), new("typed by the user", "Third reply.")]);
        Assert.Equal("Second reply.", TranscriptTail.GrokTurnReply(source, 1, followUp)!.Reply);
        fixture.Publish([.. Read(fixture).Session!.Turns.Select(turn => new GrokFixtureTurn(turn.UserText, turn.Reply)), new(followUp, null, State: 1)]);
        Assert.Null(TranscriptTail.GrokTurnReply(source, 3, followUp));
        Assert.Null(TranscriptTail.GrokTurnReply(source, 4, followUp));
        // A source whose path is not that session's database, or no session at all, reads nothing.
        Assert.Empty(TranscriptTail.Messages("grok", new TranscriptSource(fixture.Database, CanonicalGuid.New())));
        Assert.Empty(TranscriptTail.Messages("grok", new TranscriptSource(fixture.Database)));
        Assert.Null(TranscriptTail.GrokTurnReply(new TranscriptSource(Path.Combine(fixture.Folder, "other.sqlite"), fixture.SessionId), 0, nonce));
    }

    [Fact]
    public void Follower_AMarkedTurnIsOnlyThePointerThatNamesItsFile_NotAMessageThatHoldsTheNonce()
    {
        const string nonce = "amber-quiet-river-stone-lamp-field";
        var pointer = "[From Claude Code (lead) -> Reviewer] Check it - full brief at C:\\b\\reviewer-" + nonce + ".md; read it and follow its instructions.";
        var fixture = Session([new("Look at reviewer-" + nonce + ".md again, please.", "Typed reply."),
            new("[From Claude Code (lead) #other1] Explain reviewer-" + nonce + ".md", "Quoted reply.")]);
        var source = new TranscriptSource(fixture.Database, fixture.SessionId);
        Assert.Null(TranscriptTail.MarkedReply("grok", source, new TurnExpectation(nonce)));
        fixture.Publish([new("Look at reviewer-" + nonce + ".md again, please.", "Typed reply."),
            new("[From Claude Code (lead) #other1] Explain reviewer-" + nonce + ".md", "Quoted reply."), new(pointer, "Pointer reply.")]);
        Assert.Equal("Pointer reply.", TranscriptTail.MarkedReply("grok", source, new TurnExpectation(nonce))!.Reply);
    }

    [Fact]
    public void Follower_TryConfirmEndsOnlyTheTurnItNames()
    {
        var turns = new ChildTurns(TurnSignal.StatusAndTranscript);
        var first = turns.Begin();
        turns.Reported(ProgramState.Working);
        turns.Reported(ProgramState.Done);
        Assert.True(turns.EndPending);
        Assert.False(turns.TryConfirm("turn_9", "Not this one."));
        Assert.True(turns.TryConfirm(first, "First reply.", "grok-fixture"));
        Assert.Equal(("First reply.", "grok-fixture"), (turns.Answer(first).Reply, turns.Answer(first).Model));
        Assert.False(turns.TryConfirm(first, "Again."));
        // A late confirmation of the first turn never ends the second.
        var second = turns.Begin();
        Assert.False(turns.TryConfirm(first, "First reply."));
        Assert.Equal(WaitAnswer.StillWorking, turns.Answer(second).Status);
        // Taken over, or exited, nothing is confirmed.
        turns.TakeOver();
        Assert.False(turns.TryConfirm(second, "Second reply."));
        turns.HandBack();
        var third = turns.Begin();
        turns.Exited();
        Assert.False(turns.TryConfirm(third, "Third reply."));
    }

    // ---- a sub-agent's turns ended by the session's record alone, with no status report ever ----

    private const string FirstNonce = "amber-quiet-river-stone-lamp-field", SecondNonce = "cobalt-early-harbor-pine-cloud-road";

    private static string Pointer(string nonce) =>
        "[From Claude Code (lead) -> Reviewer] Check it - full brief at C:\\b\\reviewer-" + nonce + ".md; read it and follow its instructions.";

    private static ChildTurns GrokTurns() => new(AgentAdapters.Of("grok").TurnSignal);

    /// <summary>One look as the window makes it (ConfirmTurnEnd): one snapshot of the session, the marked reply taken only when its record closes the turn.</summary>
    private static bool Look(ChildTurns turns, TranscriptSource source)
    {
        if (!turns.Settling || turns.Current is not { Expect: { } expect } turn) return false;
        var generation = turns.EndGeneration;
        if (TranscriptTail.GrokSnapshot(source) is not { } snapshot) return false;
        if (TranscriptTail.GrokRequestTaken(snapshot, expect)) turns.RequestTaken(turn.Id);
        if (turns.Reopened(turn.Id))
        {
            if (turns.ReadTakeover("grok", source, expect, snapshot) is not { } read) return false;
            if (read.HandedBack.Requests.Count > 0)
                return turns.TryEndRedirected(turn.Id, generation, read.HandedBack.Reply, read.HandedBack.Model, read.HandedBack.Requests, read.HandedBack.Closed);
            return read.Marked is { Closed: true, Reply: { } kept } && turns.TryConfirmClosed(turn.Id, generation, kept, read.Marked.Model);
        }
        return TranscriptTail.MarkedReply("grok", source, expect, snapshot) is { Closed: true, Reply: { } reply } marked
            && turns.TryConfirmClosed(turn.Id, generation, reply, marked.Model);
    }

    [Fact]
    public async Task SilentTurn_EndsOnlyOnceTheRecordIsComplete_AndAFollowUpEndsOnItsOwnTurn()
    {
        var fixture = Session([new(Pointer(FirstNonce), null, State: 1)]);
        var source = new TranscriptSource(fixture.Database, fixture.SessionId);
        var turns = GrokTurns();
        var first = turns.Begin(new TurnExpectation(FirstNonce));
        Assert.True(turns.Settling);
        Assert.False(Look(turns, source));
        // The reply written, its turn not ended: still working, whatever is claimed for it.
        fixture.Publish([new(Pointer(FirstNonce), "First reply.", State: 1)]);
        Assert.False(Look(turns, source));
        Assert.False(turns.TryConfirm(first, "First reply."));
        Assert.False(turns.TryConfirm(first, turns.EndGeneration, "First reply."));
        Assert.Equal(WaitAnswer.StillWorking, turns.Answer(first).Status);
        Assert.Empty(turns.Uncollected);

        var wait = turns.WaitAsync(first, TimeSpan.FromSeconds(30));
        fixture.Publish([new(Pointer(FirstNonce), "First reply.")]);
        Assert.True(Look(turns, source));
        var answer = await wait;
        Assert.Equal((WaitAnswer.Done, "First reply.", "grok-fixture"), (answer.Status, answer.Reply, answer.Model));
        Assert.Equal("transcript", turns.Current!.EndedBy);
        // At rest, so the lead may send again, and nothing is watched for meanwhile.
        Assert.Equal(ChildState.Idle, turns.State);
        Assert.False(turns.Settling);

        var second = turns.Begin(new TurnExpectation(SecondNonce, TranscriptTail.Position("grok", source)!.Value));
        Assert.False(Look(turns, source));
        fixture.Publish([new(Pointer(FirstNonce), "First reply."), new(Pointer(SecondNonce), "Second reply.", State: 1)]);
        Assert.False(Look(turns, source));
        Assert.Equal(WaitAnswer.StillWorking, turns.Answer(second).Status);
        fixture.Publish([new(Pointer(FirstNonce), "First reply."), new(Pointer(SecondNonce), "Second reply.")]);
        var raised = 0;
        turns.Changed += () => raised++;
        Assert.True(Look(turns, source));
        // No wait was made on it: the change is raised, and the result stands for an auto-wake.
        Assert.Equal(1, raised);
        Assert.Equal(second, Assert.Single(turns.Uncollected).Id);
        Assert.Equal("Second reply.", turns.Answer(second).Reply);
        Assert.Empty(turns.Uncollected);
    }

    [Fact]
    public void SilentTurn_TakenOverIsNotEnded_AndTheHandBackEndsItFlagged()
    {
        var fixture = Session([new(Pointer(FirstNonce), "First reply.")]);
        var source = new TranscriptSource(fixture.Database, fixture.SessionId);
        var turns = GrokTurns();
        var turn = turns.Begin(new TurnExpectation(FirstNonce));
        var before = turns.EndGeneration;
        turns.TakeOver();
        Assert.False(turns.Settling);
        Assert.False(turns.TryConfirmClosed(turn, before, "First reply."));
        Assert.Equal(WaitAnswer.TakenOver, turns.Answer(turn).Status);
        turns.HandBack();
        // A read begun before the takeover is stale after it too.
        Assert.False(turns.TryConfirmClosed(turn, before, "First reply."));
        Assert.True(Look(turns, source));
        Assert.Equal((WaitAnswer.Done, TurnTakeover.Assisted), (turns.Answer(turn).Status, turns.Answer(turn).Takeover));
    }

    [Fact]
    public void SilentTurn_TypingHelpsOnlyUntilTheSessionShowsTheRequest_ThenTakesOver_OnTheFirstTurnAndTheSecond()
    {
        var fixture = Session([]);
        var source = new TranscriptSource(fixture.Database, fixture.SessionId);
        var now = DateTimeOffset.UtcNow;
        var turns = new ChildTurns(AgentAdapters.Of("grok").TurnSignal, () => now);
        var first = turns.Begin(new TurnExpectation(FirstNonce));
        // Nothing of the request in the session yet, or another's alone: still starting, and a key answers its startup questions.
        Assert.False(Look(turns, source));
        fixture.Publish([new("Something typed", null, State: 1)]);
        Assert.False(Look(turns, source));
        Assert.Equal(ChildState.Starting, turns.State);
        Assert.Equal(InputOutcome.BlockedAssist, turns.UserInput());
        now += ChildTurns.AssistGrace + TimeSpan.FromSeconds(1);

        fixture.Publish([new("Something typed", "Typed reply."), new(Pointer(FirstNonce), null, State: 1)]);
        Assert.False(Look(turns, source));
        Assert.Equal(ChildState.Working, turns.State);
        Assert.False(turns.RequestTaken(first));   // said once
        Assert.Equal(InputOutcome.TakeOver, turns.UserInput());
        Assert.Equal(ChildControl.User, turns.Control);
        // The reply comes while the user has it: it ends nothing and wakes no one.
        fixture.Publish([new("Something typed", "Typed reply."), new(Pointer(FirstNonce), "First reply.")]);
        Assert.False(Look(turns, source));
        Assert.Equal(WaitAnswer.TakenOver, turns.Answer(first).Status);
        Assert.Empty(turns.Uncollected);
        turns.HandBack();
        Assert.True(Look(turns, source));
        Assert.Equal(TurnTakeover.Assisted, turns.Answer(first).Takeover);

        var second = turns.Begin(new TurnExpectation(SecondNonce, TranscriptTail.Position("grok", source)!.Value));
        fixture.Publish([new("Something typed", "Typed reply."), new(Pointer(FirstNonce), "First reply."), new(Pointer(SecondNonce), null, State: 1)]);
        Assert.False(Look(turns, source));
        Assert.Equal(ChildState.Working, turns.State);
        Assert.Equal(InputOutcome.TakeOver, turns.UserInput());
        Assert.Equal(WaitAnswer.TakenOver, turns.Answer(second).Status);
    }

    [Fact]
    public void RequestTaken_IsOnlyForTheOpenTurnOfAnAgentWhoseTranscriptAloneTells()
    {
        var reporting = new ChildTurns(TurnSignal.StatusAndTranscript);
        Assert.False(reporting.RequestTaken(reporting.Begin(new TurnExpectation(FirstNonce))));
        Assert.Equal(ChildState.Starting, reporting.State);
        var turns = GrokTurns();
        var turn = turns.Begin(new TurnExpectation(FirstNonce));
        Assert.False(turns.RequestTaken("turn_9"));
        // Evidence of the start is none of the end: a read under way stays good.
        var generation = turns.EndGeneration;
        Assert.True(turns.RequestTaken(turn));
        Assert.True(turns.TryConfirmClosed(turn, generation, "First reply."));
        // A message the session shows was taken is not taken back.
        var second = turns.Begin(new TurnExpectation(SecondNonce));
        Assert.True(turns.RequestTaken(second));
        Assert.False(turns.Withdraw(second));
        turns.TakeOver();
        Assert.False(turns.RequestTaken(second));
    }

    [Theory]
    [InlineData(TurnSignal.Transcript, null, true)]          // silent: the lead's request may still run, and the user's waits behind it
    [InlineData(TurnSignal.Transcript, ProgramState.Idle, false)]
    [InlineData(TurnSignal.StatusAndTranscript, null, false)]
    [InlineData(TurnSignal.StatusAndTranscript, ProgramState.Working, true)]
    public void HandBack_ARequestQueuedBehindASilentAgentsWork_MatchesHoweverLateItIsTakenUp(TurnSignal signal, ProgramState? reported, bool matches)
    {
        var now = DateTimeOffset.UtcNow;
        var turns = new ChildTurns(signal, () => now);
        var turn = turns.Begin(new TurnExpectation(FirstNonce));
        turns.TakeOver();
        if (reported is { } state) turns.Reported(state);
        now += TimeSpan.FromSeconds(1);
        turns.UserSubmitted();
        now += TimeSpan.FromSeconds(1);
        turns.HandBack();
        now += TimeSpan.FromMinutes(5);
        TranscriptMessage[] requests = [new("user", "Also the lexer.", now, null)];
        Assert.Equal(matches, turns.TryEndRedirected(turn, turns.EndGeneration, "Lexer done too.", null, requests, closed: true));
    }

    [Fact]
    public void OneSnapshot_ServesEveryReaderOfALook()
    {
        var fixture = Session([new(Pointer(FirstNonce), "First reply.")]);
        var source = new TranscriptSource(fixture.Database, fixture.SessionId);
        var expect = new TurnExpectation(FirstNonce);
        var turns = GrokTurns();
        turns.Begin(expect);
        var snapshot = TranscriptTail.GrokSnapshot(source)!;
        // With the session gone, whatever read it again would find nothing.
        fixture.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(fixture.Folder, recursive: true);
        Assert.Null(TranscriptTail.Position("grok", source));
        Assert.Equal(1, TranscriptTail.Position("grok", source, snapshot));
        Assert.True(TranscriptTail.GrokRequestTaken(snapshot, expect));
        Assert.Equal("First reply.", TranscriptTail.MarkedReply("grok", source, expect, snapshot)!.Reply);
        Assert.Equal("First reply.", turns.ReadTakeover("grok", source, expect, snapshot)!.Marked.Reply);
        Assert.Equal("First reply.", TranscriptTail.AfterPosition("grok", source, 0, null, snapshot)!.Reply!.Text);
    }

    [Fact]
    public async Task Watch_AnAskEndsTheWaitAtOnce_WithOneReadAtATime()
    {
        // Between two reads it would wait ten minutes: only an ask brings one sooner.
        var watch = new TranscriptWatch(tick: TimeSpan.FromMinutes(10));
        var asks = new LookSignal();
        int reads = 0, running = 0, most = 0;
        var complete = false;
        var entered = new SemaphoreSlim(0);
        var release = new SemaphoreSlim(0);
        async Task<bool> Look()
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            reads++;
            entered.Release();
            await release.WaitAsync();
            Interlocked.Decrement(ref running);
            return complete;
        }
        var run = watch.RunAsync(asks, () => true, () => (1, 1), Look);
        var limit = TimeSpan.FromSeconds(20);
        Assert.True(await entered.WaitAsync(limit));
        // Asked twice while a read runs: one more, right after it, never beside it.
        asks.Ask();
        asks.Ask();
        Assert.False(await entered.WaitAsync(100));
        release.Release();
        Assert.True(await entered.WaitAsync(limit));
        release.Release();
        Assert.False(await entered.WaitAsync(100));
        // Asleep again with the reply complete: the ask alone ends the turn.
        complete = true;
        Assert.False(run.IsCompleted);
        asks.Ask();
        release.Release();
        Assert.True(await run.WaitAsync(limit));
        Assert.Equal((3, 1), (reads, most));
    }

    [Theory]
    [InlineData(true, new[] { 2, 4, 8, 16, 30, 30, 30, 5 })]
    [InlineData(false, new[] { 2, 4, 8, 16, 30, 30, 30, 30 })]
    public async Task Watch_GoesBackToASilentSessionByItself_UntilALateReplyIsThere(bool folderShowsIt, int[] apart)
    {
        // Nobody asks for a read, and nothing is written for two minutes: a second of the watch's own clock goes by at each look at the folder.
        var asks = new LookSignal();
        var second = 0;
        var reads = new List<int>();
        var retries = new List<int>();
        bool Published() => second >= 126;
        var run = new TranscriptWatch(() => second * 1000L, TimeSpan.FromMilliseconds(1)).RunAsync(asks, () => second < 600,
            () => { second++; return (folderShowsIt && Published() ? 2 : 1, 10); },
            () => { reads.Add(second); retries.Add(asks.Retries); return Task.FromResult(Published()); });
        // Published 5 s after the read before, it is found at once where the folder shows it, and by the next retry where it does not.
        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal(apart, reads.Zip(reads.Skip(1), (one, next) => next - one));
        // As the live smoke sees them come, each told once it has left the turn open.
        Assert.Equal([0, 0, 1, 2, 3, 4, 5, 6, 7], retries);
    }

    [Fact]
    public void Watch_CountsOnlyTheReadsOfItsOwn()
    {
        long now = 0;
        var watch = new TranscriptWatch(() => now);
        int After(double seconds, long written, bool asked = false) { now = (long)(seconds * 1000); Assert.True(watch.Due((written, 10), asked)); return watch.Retries; }
        Assert.Equal([0, 1, 2, 0, 1, 0, 1], new[] { After(0, 1), After(2, 1), After(6, 1), After(7, 1, asked: true), After(9, 1), After(11, 2), After(13, 2) });
    }

    [Fact]
    public async Task Watch_EndsWithItsTurnOrItsTeam_AndOutlivesAFailedRead()
    {
        var asks = new LookSignal();
        var open = true;
        var reads = 0;
        var run = new TranscriptWatch(tick: TimeSpan.FromMilliseconds(5)).RunAsync(asks, () => open, () => null, () =>
        {
            asks.Ask();
            if (++reads == 3) open = false;
            throw new IOException("Held.");
        });
        Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(3, reads);
        using var team = new CancellationTokenSource();
        var retired = new TranscriptWatch(tick: TimeSpan.FromMinutes(10)).RunAsync(new LookSignal(), () => true, () => null, () => Task.FromResult(false), team.Token);
        team.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retired.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void SilentTurn_ARequestOfTheUsersOwnIsNotEndedOnAnUnfinishedReply()
    {
        var turns = GrokTurns();
        var turn = turns.Begin(new TurnExpectation(FirstNonce));
        turns.TakeOver();
        turns.UserSubmitted();
        turns.HandBack();
        TranscriptMessage[] requests = [new("user", "Also the lexer.", DateTimeOffset.UtcNow.AddSeconds(1), null)];
        Assert.False(turns.TryConfirmClosed(turn, turns.EndGeneration, "First reply."));
        Assert.False(turns.TryEndRedirected(turn, turns.EndGeneration, "Partial.", null, requests, closed: false));
        Assert.True(turns.TryEndRedirected(turn, turns.EndGeneration, "Lexer done too.", null, requests, closed: true));
        Assert.Equal((WaitAnswer.Done, TurnTakeover.Redirected), (turns.Answer(turn).Status, turns.Answer(turn).Takeover));
    }

    [Fact]
    public void SilentTurn_EndedByHandOrByItsProcess_TakesNoLateReply()
    {
        var turns = GrokTurns();
        var first = turns.Begin(new TurnExpectation(FirstNonce));
        Assert.Equal(TurnEndResult.Ended, turns.End(first, byUser: false));
        Assert.False(turns.Settling);
        Assert.False(turns.TryConfirmClosed(first, turns.EndGeneration, "Late."));
        var second = turns.Begin(new TurnExpectation(SecondNonce));
        turns.Exited();
        Assert.False(turns.Settling);
        Assert.False(turns.TryConfirmClosed(second, turns.EndGeneration, "Late."));
        Assert.Equal(WaitAnswer.Exited, turns.Answer(second).Status);
    }

    [Fact]
    public void ReportedWorkOfItsOwn_IsNotPendingUntilItRests()
    {
        var turns = GrokTurns();
        var first = turns.Begin(new TurnExpectation(FirstNonce));
        Assert.True(turns.TryConfirmClosed(first, turns.EndGeneration, "First reply."));
        turns.Reported(ProgramState.Working);
        var own = turns.Current!;
        Assert.True(own.Self);
        Assert.False(turns.EndPending);
        Assert.False(turns.TryVoid(own.Id, turns.EndGeneration));
        turns.Reported(ProgramState.Idle);
        Assert.True(turns.EndPending);
    }

    [Fact]
    public void Watch_ReadsOnAChangeOrWhenAsked_AndOtherwiseEverFurtherApart()
    {
        long now = 0;
        var watch = new TranscriptWatch(() => now);
        bool At(double seconds, long written, bool asked = false) { now = (long)(seconds * 1000); return watch.Due((written, 10), asked); }
        Assert.True(At(0, 1));
        Assert.False(At(1, 1));
        // Changed: read, though never sooner than ChangeGap after the read before.
        Assert.False(At(1, 2));
        Assert.True(At(2, 2));
        // Asked for: at once.
        Assert.True(At(2.1, 2, asked: true));
        var reads = new List<int>();
        for (var second = 3; second <= 200; second++) if (At(second, 2)) reads.Add(second);
        var gaps = reads.Zip(reads.Skip(1), (one, next) => next - one).ToList();
        Assert.Equal([4, 8, 16, 30, 30, 30, 30], gaps.Take(7));
        // A change brings the reads close together again.
        Assert.True(At(201, 3) || At(203, 3));
        Assert.True(At(206, 3));
    }

    [Fact]
    public void ChangeStamp_MovesWithTheSessionsMetaFile_AndIsNoneForAnyOther()
    {
        var fixture = Session([new(Pointer(FirstNonce), null, State: 1)]);
        var source = new TranscriptSource(fixture.Database, fixture.SessionId);
        var before = TranscriptTail.ChangeStamp("grok", source);
        Assert.NotNull(before);
        Assert.Equal(before, TranscriptTail.ChangeStamp("grok", source));
        File.SetLastWriteTimeUtc(Path.Combine(fixture.Folder, GrokSessionDecoder.MetaFile), DateTime.UtcNow.AddMinutes(1));
        Assert.NotEqual(before, TranscriptTail.ChangeStamp("grok", source));
        Assert.Null(TranscriptTail.ChangeStamp("codex", source));
        Assert.Null(TranscriptTail.ChangeStamp("grok", new TranscriptSource(Path.Combine(_home, "nowhere", GrokSessionDecoder.DatabaseFile), fixture.SessionId)));
    }

    [Fact]
    public void Indexer_ImportsGrokSessionsAndRereadsOnlyThoseThatMoved()
    {
        var fixture = Session(TwoTurns, title: "Colours of sea and sky");
        Session([]);
        var catalog = new ConversationCatalog(Path.Combine(_home, "catalog.db"));
        var indexer = new HistoryIndexer(catalog);
        var first = indexer.Refresh([Grok]);
        Assert.Equal((1, 0), (first.Imported, first.Failed));
        Assert.Single(catalog.Search("pearl"));
        Assert.Empty(catalog.Search(GrokSessionFixture.HiddenReasoning));
        Assert.Empty(catalog.Search(GrokSessionFixture.HiddenContext));
        Assert.Equal("Colours of sea and sky", catalog.GetHeader("grok:" + fixture.SessionId)!.Title);
        var second = indexer.Refresh([Grok]);
        Assert.Equal((0, 1), (second.Imported, second.Unchanged));
        fixture.Publish([.. TwoTurns, new GrokFixtureTurn("And of the forest", "Moss, fern and bark.")], title: "Colours of sea and sky");
        Assert.Equal(1, indexer.Refresh([Grok]).Imported);
        Assert.Single(catalog.Search("fern"));
        // Unreadable this time: a warning, not a failure, and read again once it can be.
        fixture.Publish([.. TwoTurns, new GrokFixtureTurn("And of the desert", "Sand, rust and bone.")], title: "Colours of sea and sky");
        fixture.Tamper(fixture.Records[2]);
        var held = indexer.Refresh([Grok]);
        Assert.Equal((0, 0), (held.Imported, held.Failed));
        Assert.Contains(held.Warnings, warning => warning.Contains(fixture.SessionId, StringComparison.Ordinal));
        fixture.Publish([.. TwoTurns, new GrokFixtureTurn("And of the desert", "Sand, rust and bone.")], title: "Colours of sea and sky, again");
        Assert.Equal(1, indexer.Refresh([Grok]).Imported);
        Assert.Single(catalog.Search("rust"));
    }

    [Fact]
    public void CopyReader_AFileThatCannotBeCopiedIsUnavailableNotMissing()
    {
        var copies = Path.Combine(_home, "own-copies");
        var gone = SqliteHistory.ReadPrivateCopy(Path.Combine(_home, "none.sqlite"), _ => new object(), copies);
        Assert.False(gone.Ok);
        Assert.NotNull(gone.Reason);
        var fixture = Session(TwoTurns);
        var failing = SqliteHistory.ReadPrivateCopy<object>(fixture.Database, _ => throw new InvalidDataException("no"), copies);
        Assert.Equal("no", failing.Reason);
        Assert.Empty(Directory.GetFileSystemEntries(copies));
    }
}
