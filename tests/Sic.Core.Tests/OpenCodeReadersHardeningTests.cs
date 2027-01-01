using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Consult;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// What holds for every reader of OpenCode's database that is not a live one: it reads OpenCode's own tables alone, never a view or a virtual table by the name of one;
/// it leaves nothing beside the database that was not there; it follows no link; and what OpenCode wrote is read as before.
/// </summary>
public sealed class OpenCodeReadersHardeningTests : IDisposable
{
    private const string Session = "ses_ef18561f8ffeGZqmbqg6IknrnW", Stopped = "ses_ef18561f8ff0AAAAbbbbCCCCdd";
    private const string Refused = "(refused)";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1791244290000);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-opencode-hardening-" + Guid.NewGuid().ToString("N"));
    private readonly string _home;

    public OpenCodeReadersHardeningTests() => Directory.CreateDirectory(_home = Path.Combine(_root, "opencode"));

    // Fails if a reader has left the database open: Windows deletes no file that is.
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed record Reader(string Expected, string[] Tables, Func<string, string?> Read);

    private static AgentDefinition Agent(string home) => new("opencode", "OpenCode", "opencode", [], home);
    private static string DatabaseIn(string home) => Path.Combine(home, OpenCodeHistoryReader.DatabaseName);
    private static TranscriptSource Source(string home, string session = Session) => new(DatabaseIn(home), session);

    /// <summary>Each reader, with what it says of the database made here and the tables it reads. One that reads nothing says null or throws.</summary>
    private static readonly Dictionary<string, Reader> Readers = new(StringComparer.Ordinal)
    {
        ["tail"] = new("Find the harbor|The harbor is ready.", ["session_message", "session_part"],
            home => TranscriptTail.Messages("opencode", Source(home)) is { Count: > 0 } said ? string.Join('|', said.Select(message => message.Text)) : null),
        ["paged"] = new("The harbor is ready.", ["session_message", "session_part"], home => TranscriptTail.AfterPosition("opencode", Source(home), 0, null)?.Reply?.Text),
        ["position"] = new("3", ["session_message"], home => TranscriptTail.Position("opencode", Source(home))?.ToString()),
        ["finished"] = new("The harbor is ready.", ["session_v2", "session_message", "session_part"],
            home => FinishedReplyReader.Read("opencode", home, Session) is { Status: not FinishedReplyStatus.Unavailable } read ? read.Replies.FirstOrDefault()?.Markdown ?? read.Status.ToString() : null),
        ["quota"] = new("Log", ["session_message"], home => QuotaSignals.ReadOpenCode(DatabaseIn(home), Stopped, DateTimeOffset.UnixEpoch)?.Source.ToString()),
        ["context"] = new("gpt-x 25000 of 100000", ["session_v2", "session_message", "kv"],
            home => OpenCodeContext.Read(Agent(home), Session, Now) is { } read ? $"{read.Model} {read.UsedTokens} of {read.WindowTokens}" : null),
        ["models"] = new("openai/gpt-x", ["session_v2"], home => new ConsultModelFiles(Path.Combine(home, "none"), Path.Combine(home, "none")).Find(Agent(home)).Select(model => model.Id).FirstOrDefault(id => id is not null)),
        ["provider"] = new("openai", ["session_v2", "session_message", "session_part"], home => OpenCodeHistoryReader.Provider(Agent(home), Session)),
        ["import"] = new("You\nFind the harbor\n\nOpenCode\nThe harbor is ready.", ["session_v2", "session_message", "session_part"],
            home => OpenCodeHistoryReader.Read(Agent(home)).SingleOrDefault(session => session.SessionId == Session)?.Body),
        ["scan"] = new("Complete", ["session_v2", "session_message", "session_part"],
            home => OpenCodeHistoryReader.Scan(Agent(home)) is { Completeness: not ScanCompleteness.Incomplete } scan ? scan.Holds(Session, null) ? scan.Completeness.ToString() : "Without it" : null),
        ["exists"] = new("True", ["session_v2", "session_message", "session_part"], home => OpenCodeHistoryReader.Exists(Agent(home), Session).ToString())
    };

    private static string Read(string reader, string home)
    {
        try { return Readers[reader].Read(home) ?? Refused; }
        catch (InvalidDataException) { return Refused; }
    }

    public static TheoryData<string> Names => [.. Readers.Keys];

    public static TheoryData<string, string, bool> Exchanged
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var (name, reader) in Readers)
                foreach (var table in reader.Tables) { data.Add(name, table, false); data.Add(name, table, true); }
            return data;
        }
    }

    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabaseIn(_home), Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Sql(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void Sql(string sql)
    {
        using var connection = Connect();
        Sql(connection, sql);
    }

    /// <summary>OpenCode's database as it leaves it when it exits: in WAL mode, with nothing beside it.</summary>
    private void Create()
    {
        Sql("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE session_v2(id TEXT PRIMARY KEY,parent_id TEXT,directory TEXT,title TEXT,model TEXT,time_created INTEGER,time_updated INTEGER);
            CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,time_created INTEGER,time_updated INTEGER,data TEXT NOT NULL);
            CREATE TABLE session_part(message_id TEXT NOT NULL,session_id TEXT NOT NULL,ordinal INTEGER NOT NULL,type TEXT NOT NULL,time_updated INTEGER,data TEXT NOT NULL,PRIMARY KEY(message_id,ordinal));
            CREATE TABLE kv(key TEXT PRIMARY KEY,value TEXT,time_created INTEGER,time_updated INTEGER);
            INSERT INTO session_v2 VALUES('$session',NULL,'C:/Work','Harbor','{"id":"gpt-x","providerID":"openai"}',1791244279311,1791244281533);
            INSERT INTO session_v2 VALUES('$stopped',NULL,'C:/Work','Stopped',NULL,1791244279000,1791244279100);
            INSERT INTO session_message VALUES('m1','$session','user',1,1791244279311,0,'{"text":"Find the harbor"}');
            INSERT INTO session_message VALUES('m2','$session','assistant',2,1791244279312,0,'{"model":{"id":"gpt-x","providerID":"openai"},"content":[],"finish":"stop","tokens":{"input":20000,"output":4000,"reasoning":1000,"cache":{"read":0,"write":0}}}');
            INSERT INTO session_message VALUES('m3','$session','idle',3,1791244279313,0,'{"outcome":"succeeded"}');
            INSERT INTO session_message VALUES('m4','$stopped','user',1,1791244279000,0,'{"text":"Go"}');
            INSERT INTO session_message VALUES('m5','$stopped','idle',2,1791244279001,0,'{"outcome":"failed","error":{"type":"provider.quota"}}');
            INSERT INTO session_part VALUES('m2','$session',0,'text',0,'{"type":"text","text":"The harbor is ready."}');
            INSERT INTO kv VALUES('models-dev:catalog','{"body":"{\"openai\":{\"models\":{\"gpt-x\":{\"limit\":{\"context\":100000}}}}}"}',1,1);
            """.Replace("$session", Session, StringComparison.Ordinal).Replace("$stopped", Stopped, StringComparison.Ordinal));
        Assert.Equal([OpenCodeHistoryReader.DatabaseName], Files(_home).Keys);
    }

    /// <summary>What is in a folder: each file with a mark of what it holds, but for the index of a WAL, in which every reader takes its place.</summary>
    private static SortedDictionary<string, string> Files(string folder) => new(new DirectoryInfo(folder).EnumerateFileSystemInfos().ToDictionary(file => file.Name, file =>
    {
        if (file.Name.EndsWith("-shm", StringComparison.Ordinal)) return "";
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }), StringComparer.Ordinal);

    [Theory]
    [MemberData(nameof(Exchanged))]
    public void AViewOrAVirtualTableInATablesPlace_IsRefused(string reader, string table, bool isVirtual)
    {
        Create();
        Assert.Equal(Readers[reader].Expected, Read(reader, _home));
        List<string> columns;
        using (var connection = Connect()) columns = [.. SqliteHistory.Columns(connection, table)];
        var names = string.Join(',', columns);
        // It gives the very same rows, so that what refuses it is what it is, and nothing it holds.
        Sql($"ALTER TABLE {table} RENAME TO kept;" + (isVirtual ? $"CREATE VIRTUAL TABLE {table} USING fts5({names}); INSERT INTO {table}({names}) SELECT {names} FROM kept;"
            : $"CREATE VIEW {table} AS SELECT * FROM kept;"));
        Assert.Equal(Refused, Read(reader, _home));
    }

    /// <summary>SQLite makes a WAL and its index beside a database in WAL mode that has none, though it is only read, and leaves them there.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void AnIdleDatabase_IsLeftAsItIs_WithNothingBesideIt(string reader)
    {
        Create();
        var before = Files(_home);
        for (var i = 0; i < 2; i++) Assert.Equal(Readers[reader].Expected, Read(reader, _home));
        Assert.Equal(before, Files(_home));
        // A refusal leaves as little.
        Sql($"ALTER TABLE {Readers[reader].Tables[0]} RENAME TO kept; CREATE VIEW {Readers[reader].Tables[0]} AS SELECT * FROM kept;");
        before = Files(_home);
        Assert.Equal(Refused, Read(reader, _home));
        Assert.Equal(before, Files(_home));
    }

    private static readonly string[] Tables = ["session_v2", "session_message", "session_part", "kv"];

    /// <summary>Has every row of every table in the WAL and none in the file: all are taken out, that is checkpointed once, and all are put back with no checkpoint after it.</summary>
    private void IntoTheLogAlone(SqliteConnection openCode)
    {
        string Each(string sql) => string.Concat(Tables.Select(table => sql.Replace("$table", table, StringComparison.Ordinal)));
        Sql(openCode, "PRAGMA wal_autocheckpoint=0;" + Each("CREATE TEMP TABLE held_$table AS SELECT * FROM main.$table;") + Each("DELETE FROM main.$table;")
            + "PRAGMA wal_checkpoint(TRUNCATE);" + Each("INSERT INTO main.$table SELECT * FROM held_$table; DROP TABLE held_$table;"));
        Assert.NotEqual(0, new FileInfo(DatabaseIn(_home) + "-wal").Length);
        // Read as a file that does not change, the database is what its one file holds: the WAL is not looked for.
        using var file = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = SqliteUntouched.Immutable(DatabaseIn(_home), OperatingSystem.IsWindows()), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        file.Open();
        foreach (var table in Tables)
        {
            Assert.Equal(0L, Count(file, table));
            Assert.NotEqual(0L, Count(openCode, table));
        }
    }

    private static long Count(SqliteConnection connection, string table)
    {
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM main." + table;
        return (long)query.ExecuteScalar()!;
    }

    /// <summary>The database as a crash leaves it: a WAL without its index, which alone holds every row.</summary>
    private string Crashed()
    {
        Create();
        var crashed = Directory.CreateDirectory(Path.Combine(_root, "crashed")).FullName;
        using var openCode = Connect();
        IntoTheLogAlone(openCode);
        foreach (var end in new[] { "", "-wal" }) File.Copy(DatabaseIn(_home) + end, DatabaseIn(crashed) + end);
        return DatabaseIn(crashed);
    }

    /// <summary>The files as they are, with something done each time the one at <paramref name="path"/> has been read and closed.</summary>
    private sealed class Meanwhile(string path, Action done) : IPlainFiles
    {
        public int Copies { get; private set; }
        public UnixEntryKind Look(string at) => File.Exists(at) ? UnixEntryKind.File : UnixEntryKind.Missing;
        public (Stream Content, UnixEntryKind Kind)? Open(string at)
        {
            if (at == path) Copies++;
            return (new Closing(at, at == path ? done : null), UnixEntryKind.File);
        }

        private sealed class Closing(string at, Action? done) : FileStream(at, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
        {
            private Action? _done = done;
            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing) Interlocked.Exchange(ref _done, null)?.Invoke();
            }
        }
    }

    /// <summary>
    /// OpenCode comes back after a crash and writes the WAL into the database between the copying of the one and of the other. The copy is then whole, and lacks every row that was in the
    /// WAL: it is not read, and what is there by then is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALogWrittenIntoTheDatabaseWhileItIsCopied_IsNotPassedOver(bool gone)
    {
        var database = Crashed();
        var files = new Meanwhile(database, () =>
        {
            using (var openCode = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                openCode.Open();
                Sql(openCode, "PRAGMA wal_checkpoint(TRUNCATE);");
            }
            // As the last to close the database leaves it, unless it is held.
            if (gone) foreach (var end in new[] { "-wal", "-shm" }) File.Delete(database + end);
        });
        var tries = 0;
        Assert.Equal([2L, 5L, 1L, 1L], OpenCodeHistoryReader.ReadDatabase(database, connection => { tries++; return Tables.Select(table => Count(connection, table)).ToArray(); }, files: files));
        // The copy was made once and never read.
        Assert.Equal((1, 1), (files.Copies, tries));
    }

    /// <summary>What changes under every copy is told as such after a few, never read; what a copy itself says is no reason for another.</summary>
    [Fact]
    public void ADatabaseThatChangesWhileItIsCopied_IsTriedAFewTimes_AndOneRefusedIsNot()
    {
        var database = Crashed();
        var (minutes, reads) = (0, 0);
        int Read(IPlainFiles files, Func<int> read) => OpenCodeHistoryReader.ReadDatabase(database, _ => { reads++; return read(); }, files: files);

        var changing = new Meanwhile(database, () => File.SetLastWriteTimeUtc(database, DateTime.UtcNow.AddMinutes(++minutes)));
        Assert.Throws<IOException>(() => Read(changing, () => 1));
        Assert.Equal((3, 0), (changing.Copies, reads));
        // The WAL too, though its size is the same.
        changing = new Meanwhile(database + "-wal", () => File.SetLastWriteTimeUtc(database + "-wal", DateTime.UtcNow.AddMinutes(++minutes)));
        Assert.Throws<IOException>(() => Read(changing, () => 1));
        Assert.Equal((3, 0), (changing.Copies, reads));
        // Someone has the database open.
        changing = new Meanwhile(database, () => File.WriteAllBytes(database + "-shm", []));
        Assert.Throws<InvalidDataException>(() => Read(changing, () => throw new InvalidDataException("By then it is read as one that is open.")));
        Assert.Equal((1, 1), (changing.Copies, reads));
        File.Delete(database + "-shm");

        var still = new Meanwhile(database, () => { });
        Assert.Throws<InvalidDataException>(() => Read(still, () => throw new InvalidDataException("A view.")));
        Assert.Equal((1, 2), (still.Copies, reads));
        using (var large = new FileStream(database + "-wal", FileMode.Open, FileAccess.Write)) large.SetLength(SqliteHistory.CopyLimit);
        Assert.Contains("more than a private copy", Assert.Throws<InvalidDataException>(() => Read(still, () => 1)).Message);
        Assert.Equal((2, 2), (still.Copies, reads));
        // Gone altogether, it is not there.
        Assert.Throws<FileNotFoundException>(() => Read(new Meanwhile(database, () => { File.Delete(database); File.Delete(database + "-wal"); }), () => 1));
    }

    /// <summary>While OpenCode runs, what it wrote last is in the WAL alone, which is read and stays; after a crash that left the WAL without its index, too.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void WhatIsInTheLogAlone_IsRead_AndTheLogStays(string reader)
    {
        Create();
        var crashed = Directory.CreateDirectory(Path.Combine(_root, "crashed")).FullName;
        using (var openCode = Connect())
        {
            IntoTheLogAlone(openCode);
            var before = Files(_home);
            Assert.Equal([OpenCodeHistoryReader.DatabaseName, OpenCodeHistoryReader.DatabaseName + "-shm", OpenCodeHistoryReader.DatabaseName + "-wal"], before.Keys);
            Assert.Equal(Readers[reader].Expected, Read(reader, _home));
            Assert.Equal(before, Files(_home));
            foreach (var end in new[] { "", "-wal" }) File.Copy(DatabaseIn(_home) + end, DatabaseIn(crashed) + end);
        }
        // The file alone says none of it.
        var file = Directory.CreateDirectory(Path.Combine(_root, "file")).FullName;
        File.Copy(DatabaseIn(crashed), DatabaseIn(file));
        Assert.NotEqual(Readers[reader].Expected, Read(reader, file));
        var left = Files(crashed);
        Assert.Equal(Readers[reader].Expected, Read(reader, crashed));
        Assert.Equal(left, Files(crashed));
    }

    /// <summary>A database not in WAL mode is read as it was.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void ADatabaseWithARollbackJournal_IsRead(string reader)
    {
        Create();
        Sql("PRAGMA journal_mode=DELETE;");
        var before = Files(_home);
        Assert.Equal(Readers[reader].Expected, Read(reader, _home));
        Assert.Equal(before, Files(_home));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void ADatabaseReachedThroughALink_IsNotRead(string reader)
    {
        if (!OperatingSystem.IsWindows()) return;
        Create();
        var link = Path.Combine(_root, "linked");
        // A junction needs no right that a test may lack, as a symbolic link does.
        using (var made = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, _home]) { CreateNoWindow = true, RedirectStandardOutput = true })!)
        {
            made.WaitForExit();
            Assert.Equal(0, made.ExitCode);
        }
        try { Assert.Equal(Refused, Read(reader, link)); }
        finally { Directory.Delete(link); }
        Assert.Equal(Readers[reader].Expected, Read(reader, _home));
    }

    /// <summary>A database from before OpenCode 2.5 has no parts, and one may have no lists of models yet: that is no reason to refuse it.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void ATableThatMayBeMissing_IsPassedOver(string reader)
    {
        Create();
        Sql("""
            UPDATE session_message SET data=json_set(data,'$.content',json('[{"type":"text","text":"The harbor is ready."}]')) WHERE id='m2';
            DROP TABLE session_part; DROP TABLE kv; CREATE VIEW recent AS SELECT * FROM session_v2;
            """);
        Assert.Equal(reader == "context" ? "gpt-x 25000 of " : Readers[reader].Expected, Read(reader, _home));
    }

    /// <summary>OpenCode opening or closing the database meanwhile is met with another try; what goes on for longer is told, and what is not there is not tried again.</summary>
    [Fact]
    public void AReadThatDidNotHold_IsMadeAgain_AFewTimes()
    {
        Create();
        var tries = 0;
        Assert.Equal(2, OpenCodeHistoryReader.ReadDatabase(DatabaseIn(_home), _ =>
        {
            // Written while it is read as a file that does not change.
            if (++tries == 1) File.SetLastWriteTimeUtc(DatabaseIn(_home), DateTime.UtcNow.AddMinutes(1));
            return tries;
        }));
        tries = 0;
        Assert.Throws<IOException>(() => OpenCodeHistoryReader.ReadDatabase(DatabaseIn(_home), _ =>
        {
            File.SetLastWriteTimeUtc(DatabaseIn(_home), DateTime.UtcNow.AddMinutes(1 + ++tries));
            return tries;
        }));
        Assert.Equal(3, tries);
        Assert.Throws<FileNotFoundException>(() => OpenCodeHistoryReader.ReadDatabase(DatabaseIn(_root), _ => ++tries));
        Assert.Null(OpenCodeHistoryReader.ReadInBackground(DatabaseIn(_root), _ => "read", CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() => OpenCodeHistoryReader.ReadInBackground(DatabaseIn(_home), _ => "read", new CancellationToken(true)));
        Assert.Equal(3, tries);
    }

    /// <summary>
    /// A read that did not hold counts nothing, whatever the one after it meets: rows counted with none given would be a page that ends the session (TranscriptTail.Paged).
    /// </summary>
    [Fact]
    public void RowsCountedInAReadThatDidNotHold_AreNotSaidOfTheNext()
    {
        Create();
        var (tries, read) = (0, new System.Runtime.CompilerServices.StrongBox<int>(7));
        IReadOnlyList<TranscriptMessage> Page(Action<int> meanwhile) => TranscriptTail.Sqlite(DatabaseIn(_home), read, connection =>
        {
            if (!OpenCodeHistoryReader.AreTables(connection, ["session_message"])) { tries++; return ([], -1); }
            var count = (int)Count(connection, "session_message");
            meanwhile(++tries);
            return ([new("user", "Go", null, null)], count);
        });

        Assert.Single(Page(_ => { }));
        Assert.Equal((1, 5), (tries, read.Value));
        // Written each time.
        Assert.Empty(Page(count => File.SetLastWriteTimeUtc(DatabaseIn(_home), DateTime.UtcNow.AddMinutes(count))));
        Assert.Equal((4, -1), (tries, read.Value));
        // Exchanged for a view after the rows were counted: the next try refuses it.
        read.Value = 7;
        Assert.Empty(Page(_ => Sql("ALTER TABLE session_message RENAME TO kept; CREATE VIEW session_message AS SELECT * FROM kept;")));
        Assert.Equal((6, -1), (tries, read.Value));
        read.Value = 7;
        Assert.Empty(TranscriptTail.Sqlite(DatabaseIn(_root), read, _ => ([], 7)));
        Assert.Equal(-1, read.Value);
    }

    /// <summary>A backslash parts folders on Windows, and is a letter of a name anywhere else.</summary>
    [Theory]
    [InlineData(@"C:\Users\A b\open#code?.db", true, "file:///C:/Users/A%20b/open%23code%3F.db?immutable=1")]
    [InlineData("/home/a b/open#code?.db", false, "file:///home/a%20b/open%23code%3F.db?immutable=1")]
    [InlineData(@"/home/a\b/100%.db", false, "file:///home/a%5Cb/100%25.db?immutable=1")]
    public void ThePathOfADatabase_IsNamedAsItsSystemNamesIt(string path, bool windows, string uri) => Assert.Equal(uri, SqliteUntouched.Immutable(path, windows));

    /// <summary>Where closing a file lets go of SQLite's locks on it, a database is read by one at a time: another waits, unless it is stopped, and another database's does not.</summary>
    [Fact]
    public async Task ATurn_IsOnesAlone_ForEachDatabase()
    {
        var turns = new SqliteUntouched.Turns();
        var first = turns.Take("/a/opencode.db", CancellationToken.None);
        turns.Take("/b/opencode.db", CancellationToken.None).Dispose();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        Assert.ThrowsAny<OperationCanceledException>(() => turns.Take("/a/opencode.db", stop.Token));
        var next = Task.Run(() => turns.Take("/a/opencode.db", CancellationToken.None));
        await Assert.ThrowsAsync<TimeoutException>(() => next.WaitAsync(TimeSpan.FromMilliseconds(100)));
        // Given back once, however often it is disposed.
        first.Dispose();
        first.Dispose();
        using (await next.WaitAsync(TimeSpan.FromSeconds(30)))
        {
            using var again = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            Assert.ThrowsAny<OperationCanceledException>(() => turns.Take("/a/opencode.db", again.Token));
        }

        var (inside, most, taken) = (0, 0, 0);
        await Task.WhenAll(Enumerable.Range(0, LinuxBridge.RequestsAtOnce).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
                using (turns.Take("/a/opencode.db", CancellationToken.None))
                {
                    most = Math.Max(most, Interlocked.Increment(ref inside));
                    taken++;
                    Interlocked.Decrement(ref inside);
                }
        }))).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal((1, LinuxBridge.RequestsAtOnce * 200), (most, taken));
    }

    /// <summary>As many reads at once as a bridge makes, while OpenCode comes and goes: each reads all of it.</summary>
    [Fact]
    public async Task ManyReadsAtOnce_EachReadAllOfIt()
    {
        Create();
        using var over = new CancellationTokenSource();
        var openCode = Task.Run(() => { for (var i = 0; !over.IsCancellationRequested; i++) { Sql($"UPDATE session_v2 SET time_updated={i};"); Thread.Sleep(20); } });
        try
        {
            await Task.WhenAll(Enumerable.Range(0, LinuxBridge.RequestsAtOnce).Select(_ => Task.Run(() =>
            {
                for (var (held, tries) = (0, 0); held < 20; tries++)
                {
                    Assert.True(tries < 2000, "It is hardly ever read.");
                    try { Assert.Equal([2L, 5L, 1L, 1L], SqliteUntouched.Read(DatabaseIn(_home), (connection, _) => Tables.Select(table => Count(connection, table)).ToArray(), CancellationToken.None)); held++; }
                    // OpenCode came or went just then.
                    catch (Exception exception) when (exception is IOException or SqliteException { SqliteErrorCode: 5 or 14 }) { Thread.Sleep(1); }
                }
            }))).WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally { over.Cancel(); await openCode; }
    }

    /// <summary>The readers that look unasked read no value past their limit, whichever way the database is opened.</summary>
    [Fact]
    public void AValueReadInTheBackground_HasALimit()
    {
        Create();
        Assert.Throws<SqliteException>(() => OpenCodeHistoryReader.ReadInBackground(DatabaseIn(_home), connection =>
        {
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT length(zeroblob(" + (AgentFiles.MostValue + 1L) + "))";
            return query.ExecuteScalar();
        }, CancellationToken.None));
    }
}
