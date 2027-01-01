using Sic.Core.Agents;
using Sic.Core.Sessions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Sic.Core.Tests;

public sealed class OpenCodeHistoryReaderTests : IDisposable
{
    private const string Session = "ses_ef18561f8ffeGZqmbqg6IknrnW";
    private const string Untitled = "ses_ef18561f8ff0AAAAbbbbCCCCdd";
    private const string Subagent = "ses_ef18561f8fe0ZZZZyyyyXXXXww";
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "sic-opencode-tests-" + Guid.NewGuid().ToString("N"), "opencode");
    public OpenCodeHistoryReaderTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_root)!, true);

    private AgentDefinition Agent => new("opencode", "OpenCode", "opencode", [], _root);
    private string Database => Path.Combine(_root, "opencode.db");

    // The columns SIC reads, plus enough of OpenCode 2.0.23's others that the reader is seen to ignore them.
    private void Create(string extra = "")
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE session_v2(id TEXT PRIMARY KEY,project_id TEXT,parent_id TEXT,slug TEXT,directory TEXT NOT NULL,title TEXT,
              version TEXT,time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,time_archived INTEGER);
            CREATE TABLE session_message(id TEXT PRIMARY KEY,session_id TEXT NOT NULL,type TEXT NOT NULL,seq INTEGER NOT NULL,
              time_created INTEGER,time_updated INTEGER,data TEXT NOT NULL);
            INSERT INTO session_v2 VALUES($session,'p',NULL,'mighty-circuit','C:/Work/cobalt','Friendly greeting','2.0.23',1791244279311,1791244281533,NULL);
            INSERT INTO session_v2 VALUES($untitled,'p',NULL,'cosmic-pixel','C:/Work/cobalt',NULL,'2.0.23',1791244279000,1791244279100,NULL);
            INSERT INTO session_v2 VALUES($subagent,'p',$session,'sub','C:/Work/cobalt','Subagent task','2.0.23',1791244280000,1791244280100,NULL);
            INSERT INTO session_message VALUES('m1',$session,'user',4,0,0,'{"time":{"created":1},"text":"Find the cobalt lighthouse","files":[]}');
            INSERT INTO session_message VALUES('m2',$session,'assistant',5,0,0,'{"agent":"build","content":[{"type":"reasoning","text":"PRIVATE-REASONING"},{"type":"text","text":"The lighthouse is ready."}],"finish":"stop"}');
            INSERT INTO session_message VALUES('m3',$session,'idle',10,0,0,'{"outcome":"succeeded"}');
            INSERT INTO session_message VALUES('m4',$untitled,'user',4,0,0,'{"text":"First line of the ask\nsecond line"}');
            INSERT INTO session_message VALUES('m5',$subagent,'user',4,0,0,'{"text":"SUBAGENT-PROMPT"}');
            """ + extra;
        command.Parameters.AddWithValue("$session", Session);
        command.Parameters.AddWithValue("$untitled", Untitled);
        command.Parameters.AddWithValue("$subagent", Subagent);
        command.ExecuteNonQuery();
    }

    [Fact]
    public void Read_ImportsTopLevelSessionsWithWhatWasSaidAndLeavesTheSourceUnchanged()
    {
        Create();
        var before = File.ReadAllBytes(Database);
        var sessions = OpenCodeHistoryReader.Read(Agent);
        Assert.Equal([Session, Untitled], sessions.Select(session => session.SessionId));
        var result = sessions[0];
        Assert.Equal("Friendly greeting", result.Title);
        Assert.Equal(@"C:\Work\cobalt", result.WorkingDirectory);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1791244279311), result.StartedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1791244281533), result.UpdatedAt);
        Assert.Equal(Database, result.SourcePath);
        Assert.Equal("You\nFind the cobalt lighthouse\n\nOpenCode\nThe lighthouse is ready.", result.Body);
        Assert.Equal("First line of the ask", sessions[1].Title);
        Assert.DoesNotContain(sessions, session => session.Body.Contains("SUBAGENT-PROMPT") || session.Body.Contains("PRIVATE-REASONING"));
        Assert.Equal(before, File.ReadAllBytes(Database));
    }

    [Fact]
    public void Read_ASessionWithATimeOutOfRangeIsListedAt1970_AndTheRestAsBefore()
    {
        const string far = "ses_ef18561f8fd0QQQQrrrrSSSStt";
        Create($"INSERT INTO session_v2 VALUES('{far}','p',NULL,'far','C:/Work/cobalt','From far ahead','2.0.23',9223372036854775807,-9223372036854775807,NULL);");
        var sessions = OpenCodeHistoryReader.Read(Agent);
        var listed = sessions.Single(session => session.SessionId == far);
        Assert.Equal((DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch), (listed.StartedAt, listed.UpdatedAt));
        Assert.Equal("From far ahead", listed.Title);
        var good = sessions.Single(session => session.SessionId == Session);
        Assert.Equal((DateTimeOffset.FromUnixTimeMilliseconds(1791244279311), DateTimeOffset.FromUnixTimeMilliseconds(1791244281533)), (good.StartedAt, good.UpdatedAt));
    }

    [Fact]
    public void Read_ANewSessionPlaceholderTitlesNothing_TheFirstRequestDoes()
    {
        Create("UPDATE session_v2 SET title='New session - 2026-12-17T10:00:00.000Z' WHERE id=$untitled;");
        var sessions = OpenCodeHistoryReader.Read(Agent);
        Assert.Equal("First line of the ask", sessions.Single(session => session.SessionId == Untitled).Title);
        // A title OpenCode gave it stands.
        Assert.Equal("Friendly greeting", sessions.Single(session => session.SessionId == Session).Title);
    }

    // OpenCode 2.5.1 (December 16, 2026): an assistant message's content list is empty and its words are "text" rows in
    // session_part, beside its reasoning and tool calls.
    private const string Parts = """
        CREATE TABLE session_part(message_id TEXT NOT NULL,session_id TEXT NOT NULL,ordinal INTEGER NOT NULL,type TEXT NOT NULL,call_id TEXT,
          time_created INTEGER NOT NULL,time_updated INTEGER NOT NULL,data TEXT NOT NULL,PRIMARY KEY(message_id,ordinal));
        INSERT INTO session_message VALUES('m7',$untitled,'assistant',5,0,0,'{"agent":"build","model":{"id":"gpt-6.1-sol"},"content":[],"finish":"tool-calls"}');
        INSERT INTO session_part VALUES('m7',$untitled,0,'reasoning',NULL,0,0,'{"type":"reasoning","text":"PRIVATE-REASONING"}');
        INSERT INTO session_part VALUES('m7',$untitled,1,'tool','call_1',0,0,'{"type":"tool","name":"read","state":{"status":"completed"}}');
        INSERT INTO session_message VALUES('m8',$untitled,'assistant',7,0,0,'{"agent":"build","model":{"id":"gpt-6.1-sol"},"content":[],"finish":"stop"}');
        INSERT INTO session_part VALUES('m8',$untitled,1,'text',NULL,0,0,'{"type":"text","text":"is ready."}');
        INSERT INTO session_part VALUES('m8',$untitled,0,'text',NULL,0,0,'{"type":"text","text":"The emerald harbor"}');
        """;

    [Fact]
    public void Read_OpenCode25RepliesComeFromTheirTextParts_AndOlderRepliesFromTheirContent()
    {
        Create(Parts);
        var sessions = OpenCodeHistoryReader.Read(Agent);
        Assert.Equal("You\nFirst line of the ask\nsecond line\n\nOpenCode\nThe emerald harbor\nis ready.", sessions.Single(session => session.SessionId == Untitled).Body);
        // A message from before 2.5 in the same database still reads its own content.
        Assert.Equal("You\nFind the cobalt lighthouse\n\nOpenCode\nThe lighthouse is ready.", sessions.Single(session => session.SessionId == Session).Body);
        Assert.DoesNotContain(sessions, session => session.Body.Contains("PRIVATE-REASONING"));
    }

    [Fact]
    public void Refresh_AReplysTextPartWrittenAfterItsMessageReadsTheSessionAgain()
    {
        Create(Parts);
        var catalog = new ConversationCatalog(Path.Combine(Path.GetDirectoryName(_root)!, "catalog.db"));
        var indexer = new HistoryIndexer(catalog);
        AgentDefinition[] agents = [Agent];
        Assert.Equal(2, indexer.Refresh(agents).Imported);
        Assert.Equal(Untitled, Assert.Single(catalog.Search("emerald")).SessionId);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO session_part VALUES('m8',$untitled,2,'text',NULL,0,0,'{\"type\":\"text\",\"text\":\"Bring the topaz key.\"}');";
            command.Parameters.AddWithValue("$untitled", Untitled);
            command.ExecuteNonQuery();
        }
        File.SetLastWriteTimeUtc(Database, File.GetLastWriteTimeUtc(Database).AddSeconds(2));
        var changed = indexer.Refresh(agents);
        Assert.Equal((1, 1), (changed.Imported, changed.Unchanged));
        Assert.Equal(Untitled, Assert.Single(catalog.Search("topaz")).SessionId);
    }

    [Fact]
    public void Exists_FindsOnlyATopLevelSession()
    {
        Create();
        Assert.True(OpenCodeHistoryReader.Exists(Agent, Session));
        Assert.False(OpenCodeHistoryReader.Exists(Agent, Subagent));
        Assert.False(OpenCodeHistoryReader.Exists(Agent, "ses_ef18561f8ffeAAAAAAAAAAAAAA"));
        Assert.False(OpenCodeHistoryReader.Exists(Agent with { HistoryDirectory = Path.Combine(_root, "missing") }, Session));
    }

    [Fact]
    public void Provider_IsTheSessionModelsProviderOrNone()
    {
        Create("""
            ALTER TABLE session_v2 ADD COLUMN model TEXT;
            UPDATE session_v2 SET model='{"id":"gpt-5.6-sol-fast","providerID":"openai","variant":"high"}' WHERE id=$session;
            UPDATE session_v2 SET model='not json' WHERE id=$untitled;
            """);
        Assert.Equal("openai", OpenCodeHistoryReader.Provider(Agent, Session));
        Assert.Null(OpenCodeHistoryReader.Provider(Agent, Untitled));
        Assert.Null(OpenCodeHistoryReader.Provider(Agent, Subagent));
        Assert.Null(OpenCodeHistoryReader.Provider(Agent, "ses_ef18561f8ffeAAAAAAAAAAAAAA"));
        Assert.Null(OpenCodeHistoryReader.Provider(Agent with { HistoryDirectory = Path.Combine(_root, "missing") }, Session));
    }

    [Fact]
    public void Provider_IsNoneWithoutAModelColumn()
    {
        Create();
        Assert.Null(OpenCodeHistoryReader.Provider(Agent, Session));
    }

    [Fact]
    public void Read_LeavesOutAnIdItCannotResumeAndStopsAtASchemaItDoesNotKnow()
    {
        Create("INSERT INTO session_v2 VALUES('ses_custom','p',NULL,'x','C:/Work',NULL,'2.0.23',1,1,NULL);");
        var read = OpenCodeHistoryReader.Read(Agent, _ => null);
        Assert.Equal(2, read.Imported.Count);
        Assert.Equal("ses_custom", Assert.Single(read.Unlisted!));
        File.Delete(Database);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE session(id TEXT, directory TEXT)";
            command.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() => OpenCodeHistoryReader.Read(Agent));
    }

    /// <summary>
    /// A view has the columns of the table it stands in for, and one may never end: it is refused before a row of it is asked for, in whatever case its name is. These end, and hold the
    /// very rows of the table, so only their kind tells. So is a virtual table, whose rows are what a module makes them.
    /// </summary>
    [Theory]
    [InlineData("session_v2", false)]
    [InlineData("session_message", false)]
    [InlineData("session_part", false)]
    [InlineData("session_v2", true)]
    [InlineData("session_message", true)]
    [InlineData("session_part", true)]
    public void AViewInThePlaceOfATable_IsRefused(string table, bool isVirtual)
    {
        Create(Parts);
        Assert.Equal(2, OpenCodeHistoryReader.Read(Agent).Count);
        var columns = SqliteColumns(table);
        var names = string.Join(',', columns);
        Execute($"ALTER TABLE {table} RENAME TO kept; " + (isVirtual ? $"CREATE VIRTUAL TABLE {table} USING fts5({names}); INSERT INTO {table}({names}) SELECT {names} FROM kept;"
            : $"CREATE VIEW {table.ToUpperInvariant()} AS SELECT * FROM kept;"));
        Assert.Equal(columns, SqliteColumns(table));
        Assert.Throws<InvalidDataException>(() => OpenCodeHistoryReader.Read(Agent));
        Assert.Throws<InvalidDataException>(() => OpenCodeHistoryReader.Exists(Agent, Session));
        Assert.Throws<InvalidDataException>(() => OpenCodeHistoryReader.Provider(Agent, Session));
        Assert.Equal(ScanCompleteness.Incomplete, OpenCodeHistoryReader.Scan(Agent).Completeness);
    }

    /// <summary>What is read is what was checked: a view put in a table's place after that is seen by the next read alone, which refuses it.</summary>
    [Theory]
    [InlineData("session_message", true)]
    [InlineData("session_part", true)]
    [InlineData("session_message", false)]
    [InlineData("session_part", false)]
    public void ATableExchangedWhileItIsRead_IsReadAsItWasChecked_OrNotAtAll(string table, bool running)
    {
        Create(Parts);
        Execute("PRAGMA journal_mode=WAL;");
        // Held open, as by OpenCode itself: once it has written, the log stays.
        using var openCode = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        openCode.Open();
        if (running)
        {
            using var write = openCode.CreateCommand();
            write.CommandText = "UPDATE session_v2 SET slug='written';";
            write.ExecuteNonQuery();
            Assert.NotEqual(0, new FileInfo(Database + "-wal").Length);
        }
        var before = OpenCodeHistoryReader.Read(Agent).Select(session => session.Body).ToList();
        Assert.Contains("The emerald harbor", before[1]);
        var exchanged = false;
        ImportedSessions Read() => OpenCodeHistoryReader.Read(Agent, _ =>
        {
            // Asked between the check and the messages.
            if (!exchanged) Execute($"ALTER TABLE {table} RENAME TO kept; CREATE VIEW {table} AS SELECT * FROM kept WHERE 0;");
            exchanged = true;
            return null;
        });
        // With OpenCode running, its log keeps what the read began with. With none, the database was read as one that does not change: it did, so it is read anew, and refused.
        if (running) Assert.Equal(before, Read().Imported.Select(item => item.Conversation.Body));
        else Assert.Throws<InvalidDataException>(Read);
        Assert.True(exchanged);
        Assert.Throws<InvalidDataException>(() => OpenCodeHistoryReader.Read(Agent));
    }

    /// <summary>The check itself is what the read holds to, before any row was asked for.</summary>
    [Fact]
    public void TheKindOfATable_StandsForTheWholeTransaction()
    {
        Create();
        Execute("PRAGMA journal_mode=WAL;");
        using var connection = SqliteHistory.OpenReadOnly(Database);
        using var snapshot = connection.BeginTransaction(deferred: true);
        Assert.Equal("table", SqliteHistory.KindOf(connection, "session_v2"));
        Execute("ALTER TABLE session_v2 RENAME TO kept; CREATE VIEW session_v2 AS SELECT * FROM kept WHERE 0;");
        Assert.Equal(3, SqliteHistory.Ids(connection, "SELECT id FROM session_v2").Count);
        Assert.Equal("table", SqliteHistory.KindOf(connection, "session_v2"));
    }

    /// <summary>What else the database holds is OpenCode's own business.</summary>
    [Fact]
    public void AViewOfAnotherName_IsPassedOver()
    {
        Create(Parts + "CREATE VIEW recent AS SELECT * FROM session_v2;");
        Assert.Equal([Session, Untitled], OpenCodeHistoryReader.Read(Agent).Select(session => session.SessionId));
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private List<string> SqliteColumns(string table)
    {
        using var connection = SqliteHistory.OpenReadOnly(Database);
        return [.. SqliteHistory.Columns(connection, table).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void Refresh_ImportsTheDatabaseOnceUntilItChanges()
    {
        Create();
        var catalog = new ConversationCatalog(Path.Combine(Path.GetDirectoryName(_root)!, "catalog.db"));
        var indexer = new HistoryIndexer(catalog);
        AgentDefinition[] agents = [Agent];
        Assert.Equal(2, indexer.Refresh(agents).Imported);
        Assert.Single(catalog.Search("lighthouse"));
        Assert.Equal(1, indexer.Refresh(agents).Unchanged);
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(Agent, catalog.Search("lighthouse")[0], Session));
        // A reply added to the untitled session: that session is read again, the other is left unread.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO session_message VALUES('m6',$untitled,'assistant',5,0,0,'{\"content\":[{\"type\":\"text\",\"text\":\"The sapphire lantern.\"}]}'); UPDATE session_v2 SET time_updated=1791244279200 WHERE id=$untitled;";
            command.Parameters.AddWithValue("$untitled", Untitled);
            command.ExecuteNonQuery();
        }
        File.SetLastWriteTimeUtc(Database, File.GetLastWriteTimeUtc(Database).AddSeconds(2));
        var changed = indexer.Refresh(agents);
        Assert.Equal((1, 1), (changed.Imported, changed.Unchanged));
        Assert.Equal(Untitled, Assert.Single(catalog.Search("sapphire")).SessionId);
        Assert.Single(catalog.Search("lighthouse"));
    }
}
