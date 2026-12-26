using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Hosts;

namespace Sic.Core.Sessions;

/// <summary>The first characters of a stored transcript (<see cref="ConversationCatalog.GetBodyStart"/>), and whether the transcript goes on past them.</summary>
public sealed record BodyStart(string Text, bool Truncated);

/// <summary>Rebuildable local index. Never writes to an agent's authoritative history.</summary>
public sealed class ConversationCatalog
{
    /// <summary>
    /// The schema this build writes (PRAGMA user_version). 0 was the first catalog: an FTS table of its own content keyed by
    /// the conversation's text key, which FTS5 cannot index, so taking a conversation's search row out scanned the whole table.
    /// 1 (October 10, 2026) keys each conversation by an integer id, keeps the search index as an external-content FTS table on
    /// the conversations table kept by triggers, and adds the sources table of import fingerprints. 2 (December 21, 2026) adds the
    /// removed column, when a complete scan of the agent's history first found the conversation gone (UTC ticks, 0 while it is
    /// there; ApplyScan), and has the search index follow an update of the title, text or folder alone, so a mark does not index the
    /// text again. 3 (December 21, 2026) records with each import fingerprint the conversation it was written for, so marking or
    /// deleting a conversation forgets every source it came from, a path it was read at before it moved included. 4 (December 21,
    /// 2026) adds deleted_conversations, the conversations removed from SicTerm and not imported since, so the import goes on checking
    /// which session an unchanged transcript holds after the last one marked is gone (<see cref="RemovedOrDeleted"/>). 5 keeps the first scan and pending removal notice state with each row. Each step adds and never drops: an older catalog upgrades in place with every row and its text kept.
    /// </summary>
    private const int SchemaVersion = 5;

    public string DatabasePath { get; }

    private readonly bool _readOnly;

    public ConversationCatalog(string databasePath, bool readOnly = false)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        _readOnly = readOnly;
        if (readOnly) return;
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        using var connection = Open();
        Execute(connection, "PRAGMA journal_mode=WAL;");
        using var transaction = connection.BeginTransaction();
        var version = Convert.ToInt32(Scalar(connection, "PRAGMA user_version;"));
        if (version < 1) MigrateToVersion1(connection);
        if (version < 2) MigrateToVersion2(connection);
        if (version < 3) MigrateToVersion3(connection);
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS conversations (
                id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE, agent TEXT NOT NULL, title TEXT NOT NULL,
                folder TEXT NOT NULL, updated INTEGER NOT NULL, data TEXT NOT NULL, body TEXT NOT NULL, removed INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS conversations_updated ON conversations(updated DESC, key);
            CREATE INDEX IF NOT EXISTS conversations_agent_updated ON conversations(agent, updated DESC, key);
            CREATE INDEX IF NOT EXISTS conversations_removed ON conversations(removed) WHERE removed <> 0;
            CREATE VIRTUAL TABLE IF NOT EXISTS conversation_search USING fts5(title, body, folder, content='conversations', content_rowid='id');
            CREATE TRIGGER IF NOT EXISTS conversations_search_insert AFTER INSERT ON conversations BEGIN
                INSERT INTO conversation_search(rowid,title,body,folder) VALUES (new.id,new.title,new.body,new.folder);
            END;
            CREATE TRIGGER IF NOT EXISTS conversations_search_delete AFTER DELETE ON conversations BEGIN
                INSERT INTO conversation_search(conversation_search,rowid,title,body,folder) VALUES ('delete',old.id,old.title,old.body,old.folder);
            END;
            CREATE TRIGGER IF NOT EXISTS conversations_search_update AFTER UPDATE OF title,body,folder ON conversations BEGIN
                INSERT INTO conversation_search(conversation_search,rowid,title,body,folder) VALUES ('delete',old.id,old.title,old.body,old.folder);
                INSERT INTO conversation_search(rowid,title,body,folder) VALUES (new.id,new.title,new.body,new.folder);
            END;
            CREATE TABLE IF NOT EXISTS sources (source TEXT PRIMARY KEY, fingerprint TEXT NOT NULL, conversation TEXT);
            CREATE INDEX IF NOT EXISTS sources_conversation ON sources(conversation) WHERE conversation IS NOT NULL;
            CREATE TABLE IF NOT EXISTS deleted_conversations (key TEXT PRIMARY KEY, agent TEXT NOT NULL);
            """);
        // Version 5 keeps review state with the row. -1 awaits this home's first complete scan after a pre-removal
        // upgrade, 1 awaits a decision in Sessions, 0 needs no notice. A new catalog has no rows to flag.
        if (version < 5)
        {
            Execute(connection, "ALTER TABLE conversations ADD COLUMN removal_review INTEGER NOT NULL DEFAULT 0;");
            if (version < 2)
            {
                Execute(connection, "UPDATE conversations SET removal_review=-1;");
                Execute(connection, "DELETE FROM sources WHERE source LIKE '%|scanned';");
            }
        }
        if (version < 1)
        {
            // The rows an older catalog kept are indexed again under the new table: one pass over every body, once.
            Execute(connection, "INSERT INTO conversation_search(conversation_search) VALUES ('rebuild');");
        }
        if (version < SchemaVersion) Execute(connection, "PRAGMA user_version=" + SchemaVersion + ";");
        transaction.Commit();
    }

    /// <summary>
    /// A version-0 catalog's conversations table is rebuilt with an integer id and a folder column, and its search table dropped
    /// for the constructor to make anew and fill. A catalog that has no conversations table yet needs nothing.
    /// </summary>
    private static void MigrateToVersion1(SqliteConnection connection)
    {
        Execute(connection, "DROP TABLE IF EXISTS conversation_search;");
        if (Convert.ToInt32(Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='conversations';")) == 0) return;
        Execute(connection, """
            CREATE TABLE conversations_v1 (
                id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE, agent TEXT NOT NULL, title TEXT NOT NULL,
                folder TEXT NOT NULL, updated INTEGER NOT NULL, data TEXT NOT NULL, body TEXT NOT NULL);
            INSERT INTO conversations_v1(key,agent,title,folder,updated,data,body)
                SELECT key,agent,title,coalesce(json_extract(data,'$.WorkingDirectory'),''),updated,data,body FROM conversations ORDER BY updated,key;
            DROP TABLE conversations;
            ALTER TABLE conversations_v1 RENAME TO conversations;
            """);
    }

    /// <summary>
    /// A version-1 catalog gains the removed column (every row starts as held by its agent) and loses its search update trigger,
    /// which fired on any update; the constructor makes it anew for the title, text and folder alone. Nothing is dropped or rebuilt:
    /// the rows, their text and the search index stay as they are. A catalog that has no conversations table yet needs nothing.
    /// </summary>
    private static void MigrateToVersion2(SqliteConnection connection)
    {
        Execute(connection, "DROP TRIGGER IF EXISTS conversations_search_update;");
        if (Convert.ToInt32(Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='conversations';")) == 0) return;
        if (Convert.ToInt32(Scalar(connection, "SELECT count(*) FROM pragma_table_info('conversations') WHERE name='removed';")) == 0)
            Execute(connection, "ALTER TABLE conversations ADD COLUMN removed INTEGER NOT NULL DEFAULT 0;");
    }

    /// <summary>
    /// A version-2 catalog's import fingerprints gain the conversation each was written for: a transcript's from the conversation
    /// whose stored source it is; one that matches none (a path a conversation was read at before it moved) is dropped, so the file,
    /// should it be there, is read once more. The rest (a whole database's, one within a whole-home source, matched by its #session
    /// end) are left without one. No conversation is dropped. A catalog that has no sources table yet needs nothing.
    /// </summary>
    private static void MigrateToVersion3(SqliteConnection connection)
    {
        if (Convert.ToInt32(Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='sources';")) == 0) return;
        if (Convert.ToInt32(Scalar(connection, "SELECT count(*) FROM pragma_table_info('sources') WHERE name='conversation';")) == 0)
            Execute(connection, "ALTER TABLE sources ADD COLUMN conversation TEXT;");
        if (Convert.ToInt32(Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='conversations';")) == 0) return;
        Execute(connection, """
            UPDATE sources SET conversation=owned.key FROM (
                SELECT key, agent || '|' || json_extract(data,'$.SourcePath') AS source FROM conversations WHERE json_extract(data,'$.SourcePath') IS NOT NULL
            ) AS owned WHERE owned.source=sources.source AND sources.conversation IS NULL;
            """);
        // A Claude Code or Codex transcript fingerprint that matched no conversation's current source (a path the conversation was read
        // at before it moved) is dropped, so that file, should it be there, is read once more and owned from then on.
        Execute(connection, "DELETE FROM sources WHERE conversation IS NULL AND (substr(source,1,7)='claude|' OR substr(source,1,6)='codex|');");
    }


    /// <summary>Writes one conversation in a transaction of its own. A run of them goes through <see cref="BeginBatch"/>.</summary>
    public void Upsert(Conversation conversation)
    {
        using var batch = BeginBatch();
        batch.Upsert(conversation);
        batch.Commit();
    }

    /// <summary>
    /// One connection and one transaction for a run of writes, with its statements prepared once. <see cref="Batch.Commit"/>
    /// makes the writes so far durable, and the next write starts the next transaction; disposing the batch drops any writes after the last commit.
    /// </summary>
    public Batch BeginBatch() => new(Open(), this);

    /// <summary>For tests: called as a batch starts a transaction after a commit (<see cref="Batch.Commit"/>); an exception there is what starting it met.</summary>
    internal Action? BeforeBatchTransaction { get; set; }

    /// <summary>Every import fingerprint the catalog holds, by source; see <see cref="Batch.SetFingerprint"/>.</summary>
    public IReadOnlyDictionary<string, string> Fingerprints()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT source,fingerprint FROM sources;";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, string>(FolderKeyComparer.Instance);
        while (reader.Read()) result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    /// <summary>
    /// The transcripts of <paramref name="agentId"/> the catalog has read (sources <c>agent|path</c>), each with the conversation it was
    /// read for and where that conversation's record says its transcript is now. A source whose conversation is gone, or that
    /// names none, is not listed: the import reads it again (<see cref="HistoryIndexer"/>).
    /// </summary>
    public IReadOnlyDictionary<string, (string Key, string? SourcePath)> TranscriptOwners(string agentId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.source, s.conversation, json_extract(c.data,'$.SourcePath') FROM sources s JOIN conversations c ON c.key=s.conversation
            WHERE substr(s.source,1,length($prefix))=$prefix;
            """;
        command.Parameters.AddWithValue("$prefix", agentId + "|");
        using var reader = command.ExecuteReader();
        var owners = new Dictionary<string, (string, string?)>(FolderKeyComparer.Instance);
        while (reader.Read()) owners[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        return owners;
    }

    /// <summary>
    /// Whether any conversation of <paramref name="agentId"/> is marked removed in its agent, or was removed from SicTerm and not
    /// imported since: while one is, the import reads which session each unchanged transcript holds, so one put back at another's
    /// path, with that path's size and write time, is found.
    /// </summary>
    public bool RemovedOrDeleted(string agentId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM conversations WHERE agent=$agent AND removed<>0) OR EXISTS(SELECT 1 FROM deleted_conversations WHERE agent=$agent);";
        command.Parameters.AddWithValue("$agent", agentId);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>Those of <paramref name="keys"/> removed from SicTerm and not imported since (deleted_conversations).</summary>
    public IReadOnlySet<string> DeletedKeys(IEnumerable<string> keys)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key FROM deleted_conversations WHERE key IN (SELECT value FROM json_each($keys));";
        command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys.Distinct(StringComparer.Ordinal).ToList()));
        using var reader = command.ExecuteReader();
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) deleted.Add(reader.GetString(0));
        return deleted;
    }

    public sealed class Batch : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly SqliteCommand _upsert;
        private readonly SqliteCommand _fingerprint;
        private readonly SqliteCommand _undelete;
        private readonly ConversationCatalog _catalog;
        /// <summary>The transaction open now; null after a commit until the next write starts one (<see cref="Transaction"/>).</summary>
        private SqliteTransaction? _transaction;

        internal Batch(SqliteConnection connection, ConversationCatalog catalog)
        {
            _connection = connection;
            _catalog = catalog;
            _transaction = connection.BeginTransaction();
            _upsert = connection.CreateCommand();
            // A row whose stored record and text already match is left alone: its search entries stay, and the update trigger,
            // which would index the body again, does not run. A conversation written is one its agent holds, so a removed mark is
            // cleared (ApplyScan clears it too, on the scan that finds it back).
            _upsert.CommandText = """
                INSERT INTO conversations(key,agent,title,folder,updated,data,body) VALUES($key,$agent,$title,$folder,$updated,$data,$body)
                ON CONFLICT(key) DO UPDATE SET agent=excluded.agent,title=excluded.title,folder=excluded.folder,updated=excluded.updated,data=excluded.data,body=excluded.body,removed=0,
                    removal_review=CASE WHEN removal_review=-1 THEN -1 ELSE 0 END
                WHERE data IS NOT excluded.data OR body IS NOT excluded.body OR removed <> 0;
                """;
            foreach (var name in new[] { "$key", "$agent", "$title", "$folder", "$updated", "$data", "$body" }) _upsert.Parameters.Add(name, name == "$updated" ? SqliteType.Integer : SqliteType.Text);
            _fingerprint = connection.CreateCommand();
            _fingerprint.CommandText = """
                INSERT INTO sources(source,fingerprint,conversation) VALUES($source,$fingerprint,$conversation)
                ON CONFLICT(source) DO UPDATE SET fingerprint=excluded.fingerprint,conversation=coalesce(excluded.conversation,conversation);
                """;
            _fingerprint.Parameters.Add("$source", SqliteType.Text);
            _fingerprint.Parameters.Add("$fingerprint", SqliteType.Text);
            _fingerprint.Parameters.Add("$conversation", SqliteType.Text);
            // Imported again, a conversation removed from SicTerm is no longer remembered as deleted (RemovedOrDeleted).
            _undelete = connection.CreateCommand();
            _undelete.CommandText = "DELETE FROM deleted_conversations WHERE key=$key;";
            _undelete.Parameters.Add("$key", SqliteType.Text);
            _upsert.Transaction = _fingerprint.Transaction = _undelete.Transaction = _transaction;
        }

        public void Upsert(Conversation conversation)
        {
            _ = Transaction;
            _upsert.Parameters["$key"].Value = conversation.Key;
            _upsert.Parameters["$agent"].Value = conversation.AgentId;
            _upsert.Parameters["$title"].Value = conversation.Title;
            _upsert.Parameters["$folder"].Value = conversation.WorkingDirectory ?? "";
            _upsert.Parameters["$updated"].Value = conversation.UpdatedAt.UtcTicks;
            _upsert.Parameters["$data"].Value = JsonSerializer.Serialize(conversation with { Body = "" });
            _upsert.Parameters["$body"].Value = conversation.Body;
            _upsert.ExecuteNonQuery();
            _undelete.Parameters["$key"].Value = conversation.Key;
            _undelete.ExecuteNonQuery();
        }

        /// <summary>
        /// <see cref="ConversationCatalog.ApplyScan(string, string, HistoryScan, DateTimeOffset?, Func{string, bool}?)"/> in this batch's transaction, made
        /// durable with its next <see cref="Commit"/>: the batch holds the catalog's write lock, so another connection would wait on it.
        /// </summary>
        public ScanApplied ApplyScan(string agentId, string historyDirectory, HistoryScan scan, DateTimeOffset? at = null, Func<string, bool>? pinned = null) =>
            ConversationCatalog.ApplyScan(_connection, Transaction, agentId, historyDirectory, scan, at, pinned);

        /// <summary>
        /// Whether <paramref name="scan"/>, complete, would mark or drop a conversation of <paramref name="agentId"/>'s from
        /// <paramref name="historyDirectory"/> that is not marked yet: one of that home it does not hold. Read in this batch's transaction.
        /// </summary>
        public bool WouldRemove(string agentId, string historyDirectory, HistoryScan scan) =>
            scan.IsComplete && FolderKey(historyDirectory) is { } home
            && HomeRows(_connection, Transaction, agentId, home).Any(row => row.Removed == 0 && !scan.Holds(row.SessionId, row.Source));

        /// <summary>The conversations a scan of the agent's home would be judged by, each with whether it is marked removed already.</summary>
        internal IReadOnlyList<(string SessionId, string? Source, bool Marked)> HeldOf(string agentId, string historyDirectory) => FolderKey(historyDirectory) is { } home
            ? [.. HomeRows(_connection, Transaction, agentId, home).Select(row => (row.SessionId, row.Source, row.Removed != 0))] : [];

        /// <summary>
        /// Records what an import source looked like when its conversations were last written, so a later import can leave it alone,
        /// and, for a source that holds one conversation, that conversation's key (<paramref name="conversation"/>): marking or
        /// deleting the conversation forgets the source with it, wherever the conversation was read from.
        /// </summary>
        public void SetFingerprint(string source, string fingerprint, string? conversation = null)
        {
            _ = Transaction;
            _fingerprint.Parameters["$source"].Value = source;
            _fingerprint.Parameters["$fingerprint"].Value = fingerprint;
            _fingerprint.Parameters["$conversation"].Value = (object?)conversation ?? DBNull.Value;
            _fingerprint.ExecuteNonQuery();
        }

        /// <summary>
        /// The transaction to write in: the one open, or a new one when the last was committed. Started here, at the next write, and
        /// never by <see cref="Commit"/>, so a commit that made its writes durable returns, whatever starting the next would meet.
        /// </summary>
        private SqliteTransaction Transaction
        {
            get
            {
                if (_transaction is { } open) return open;
                _catalog.BeforeBatchTransaction?.Invoke();
                var transaction = _connection.BeginTransaction();
                _upsert.Transaction = _fingerprint.Transaction = _undelete.Transaction = transaction;
                return _transaction = transaction;
            }
        }

        /// <summary>
        /// Makes the writes since the last commit durable, and returns once they are: the next transaction starts with the next write.
        /// A commit that fails leaves the transaction to <see cref="Dispose"/>, which rolls it back.
        /// </summary>
        public void Commit()
        {
            if (_transaction is not { } transaction) return;
            transaction.Commit();
            _transaction = null;
            transaction.Dispose();
        }

        public void Dispose()
        {
            _upsert.Dispose();
            _fingerprint.Dispose();
            _undelete.Dispose();
            _transaction?.Dispose();
            _connection.Dispose();
        }
    }

    /// <summary>
    /// The newest conversations matching <paramref name="query"/>, of <paramref name="agentId"/> or of every agent but those in
    /// <paramref name="hiddenAgents"/> (agents switched off in Settings): left out in the query, so they take no place in the
    /// <paramref name="limit"/>.
    /// <paramref name="scope"/> keeps them to what a team caller may see (<see cref="Teams.TeamHostScope"/>); null, SicTerm itself, sees all.
    /// </summary>
    /// <param name="listed">
    /// The folders in the Folders list, for the window's own list: a conversation in a separate copy is then in <paramref name="folderScope"/> by its
    /// repository, unless the copy is itself among them or is the scope (<see cref="Teams.SeparateCopies.ShownFolder"/>). Null goes by the folders as they are.
    /// </param>
    public IReadOnlyList<Conversation> Search(string query, string? agentId = null, int limit = 500,
        IReadOnlyDictionary<string, string>? aliases = null, string? folderScope = null, IReadOnlyCollection<string>? hiddenAgents = null, Teams.TeamHostScope? scope = null,
        IReadOnlyCollection<string>? listed = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 5000);
        if (query.Length > 4096) throw new ArgumentException("Search text is too long.", nameof(query));
        var tokens = Regex.Matches(query, @"[\p{L}\p{N}_]+").Select(match => match.Value).ToArray();
        var words = tokens.Select(word => "\"" + word + "\"*").ToArray();
        var useSearch = words.Length != 0;
        var folder = NormalizeScope(folderScope);
        var agents = scope?.Agents;
        using var connection = Open();
        // Another host's folders and homes are compared in the query by the code that compares them everywhere, so a row it would refuse takes
        // no place in the limit: a distribution's name in any case, an alias and a path exactly (HostPath).
        // A folder that may count as another is as well.
        var chosen = Chosen(listed, folderScope);
        var compared = folder is not null && (chosen is not null || HostPath.NamesHost(folder));
        if (compared) connection.CreateFunction("sic_in_folder", (string? path) => InScope(path, folder, chosen), isDeterministic: true);
        if (agents is not null)
        {
            var caller = scope!.Caller;
            connection.CreateFunction("sic_on_host", (string? home) => HostPath.TryParseHostKey(home, out var path) && path.Host == caller, isDeterministic: true);
        }
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT c.data,c.removed FROM conversations c " +
            (useSearch ? "JOIN conversation_search f ON f.rowid=c.id WHERE conversation_search MATCH $query " : "WHERE 1=1 ") +
            "AND ($agent IS NULL OR c.agent=$agent) AND c.agent NOT IN (SELECT value FROM json_each($hidden)) " +
            (folder is null ? "" : compared ? "AND sic_in_folder(c.folder) " : "AND substr(replace(c.folder,'/','\\') || '\\', 1, length($scope)) = $scope COLLATE NOCASE ") +
            // A caller on another host is kept in the query to its host's agents and homes, so no other takes a place in the limit; Sees checks each again.
            (agents is null ? "" : "AND c.agent IN (SELECT value FROM json_each($agents)) AND sic_on_host(json_extract(c.data,'$.HistoryDirectory')) ") +
            "ORDER BY c.updated DESC,c.key LIMIT $limit;";
        if (useSearch) command.Parameters.AddWithValue("$query", string.Join(" AND ", words));
        command.Parameters.AddWithValue("$agent", (object?)agentId ?? DBNull.Value);
        command.Parameters.AddWithValue("$hidden", JsonSerializer.Serialize(hiddenAgents ?? []));
        if (folder is not null && !compared) command.Parameters.AddWithValue("$scope", folder);
        if (agents is not null) command.Parameters.AddWithValue("$agents", JsonSerializer.Serialize(agents));
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var result = new List<Conversation>();
        while (reader.Read())
        {
            var item = Materialize(reader);
            if (InScope(item.WorkingDirectory, folder, chosen) && scope?.Sees(item) != false) result.Add(item);
        }
        if (aliases is null || aliases.Count == 0) return result;
        var keys = result.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var aliasMatches = new HashSet<string>(StringComparer.Ordinal);
        if (tokens.Length != 0)
        {
            // The names the words match, then their records in one query on the open connection: a record per matching
            // name used to open a connection of its own, and a short query matches most names.
            var named = new List<string>();
            foreach (var (key, name) in aliases)
            {
                var nameTokens = Regex.Matches(name, @"[\p{L}\p{N}_]+").Select(match => match.Value).ToArray();
                if (tokens.All(token => nameTokens.Any(word => word.StartsWith(token, StringComparison.OrdinalIgnoreCase)))) named.Add(key);
            }
            var records = Records(connection, named, agentId: null);
            foreach (var key in named)
            {
                if (!records.TryGetValue(key, out var item) || (agentId is not null && item.AgentId != agentId) || hiddenAgents?.Contains(item.AgentId) == true || !InScope(item.WorkingDirectory, folder, chosen) || scope?.Sees(item) == false) continue;
                aliasMatches.Add(key);
                if (keys.Add(key)) result.Add(item);
                if (aliasMatches.Count == limit) break;
            }
        }
        return result.OrderByDescending(item => aliasMatches.Contains(item.Key))
            .ThenByDescending(item => item.UpdatedAt).ThenBy(item => item.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(item => aliases.TryGetValue(item.Key, out var name) && !string.IsNullOrWhiteSpace(name)
                ? item with { Title = name, TitleFromPrompt = false } : item).ToList();
    }

    /// <summary>
    /// Every conversation its agent still has, newest first, but those of <paramref name="hiddenAgents"/>, with local names applied. Read a
    /// page at a time as it is gone through, so whoever wants a few that pass a test of their own reads no more than that takes.
    /// </summary>
    public IEnumerable<Conversation> Newest(IReadOnlyCollection<string>? hiddenAgents = null, IReadOnlyDictionary<string, string>? aliases = null)
    {
        const int page = 50;
        for (var skip = 0; ; skip += page)
        {
            var read = new List<Conversation>();
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT data,removed FROM conversations WHERE removed=0 AND agent NOT IN (SELECT value FROM json_each($hidden)) ORDER BY updated DESC,key LIMIT $page OFFSET $skip;";
                command.Parameters.AddWithValue("$hidden", JsonSerializer.Serialize(hiddenAgents ?? []));
                command.Parameters.AddWithValue("$page", page);
                command.Parameters.AddWithValue("$skip", skip);
                using var reader = command.ExecuteReader();
                while (reader.Read()) read.Add(Materialize(reader));
            }
            foreach (var item in read) yield return aliases is not null && aliases.TryGetValue(item.Key, out var name) && !string.IsNullOrWhiteSpace(name) ? item with { Title = name, TitleFromPrompt = false } : item;
            if (read.Count < page) yield break;
        }
    }

    /// <summary>
    /// The listed conversations that pass the same agent filter, hidden agents and folder scope as <see cref="Search"/>, without their bodies,
    /// with local names applied. The list asks for pinned conversations this way, because a pin older than the newest
    /// <see cref="Search"/> page would otherwise drop out of the Pinned group. Keys not in the catalog are skipped.
    /// </summary>
    public IReadOnlyList<Conversation> Find(IEnumerable<string> keys, string? agentId = null, string? folderScope = null,
        IReadOnlyDictionary<string, string>? aliases = null, IReadOnlyCollection<string>? hiddenAgents = null, IReadOnlyCollection<string>? listed = null)
    {
        var scope = NormalizeScope(folderScope);
        var chosen = Chosen(listed, folderScope);
        using var connection = Open();
        var wanted = keys.Distinct(StringComparer.Ordinal).ToList();
        var records = Records(connection, wanted, agentId);
        var result = new List<Conversation>();
        foreach (var key in wanted)
        {
            if (!records.TryGetValue(key, out var item) || hiddenAgents?.Contains(item.AgentId) == true || !InScope(item.WorkingDirectory, scope, chosen)) continue;
            result.Add(aliases is not null && aliases.TryGetValue(item.Key, out var name) && !string.IsNullOrWhiteSpace(name) ? item with { Title = name, TitleFromPrompt = false } : item);
        }
        return result;
    }

    /// <summary>The records of <paramref name="keys"/> that the catalog holds, of <paramref name="agentId"/> or of any agent, in one query; a key not held is absent.</summary>
    private static Dictionary<string, Conversation> Records(SqliteConnection connection, IReadOnlyCollection<string> keys, string? agentId)
    {
        var records = new Dictionary<string, Conversation>(StringComparer.Ordinal);
        if (keys.Count == 0) return records;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT data,removed FROM conversations WHERE key IN (SELECT value FROM json_each($keys)) AND ($agent IS NULL OR agent=$agent);";
        command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys));
        command.Parameters.AddWithValue("$agent", (object?)agentId ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var item = Materialize(reader);
            records[item.Key] = item;
        }
        return records;
    }

    /// <summary>How many conversations the catalog holds, the hidden agents' left out: what the welcome card says of the PC.</summary>
    public int Count(IReadOnlyCollection<string>? hiddenAgents = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM conversations WHERE agent NOT IN (SELECT value FROM json_each($hidden));";
        command.Parameters.AddWithValue("$hidden", JsonSerializer.Serialize(hiddenAgents ?? []));
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The working folder and last update of every conversation of any agent updated since <paramref name="since"/> and with a
    /// folder recorded: what <see cref="State.AutoPins.Rank"/> counts. Read from the indexed columns alone, so no body is loaded.
    /// </summary>
    public IReadOnlyList<(string? Folder, DateTimeOffset UpdatedAt)> FolderActivity(DateTimeOffset since)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT folder,updated FROM conversations WHERE updated >= $since AND folder <> '';";
        command.Parameters.AddWithValue("$since", since.UtcTicks);
        using var reader = command.ExecuteReader();
        var result = new List<(string?, DateTimeOffset)>();
        while (reader.Read()) result.Add((reader.GetString(0), new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero)));
        return result;
    }

    /// <summary>
    /// What a scan changed: the conversations it marked removed in their agent (pinned or guarded), those it found back, those it dropped
    /// from the catalog (unpinned ones, recorded in deleted_conversations), and the import fingerprints dropped with the marked and
    /// dropped ones (<see cref="ApplyScan(string, string, HistoryScan, DateTimeOffset?, Func{string, bool}?)"/>), which a caller
    /// keeping a copy of the fingerprints drops too.
    /// </summary>
    public sealed record ScanApplied(IReadOnlyList<string> Marked, IReadOnlyList<string> Restored, IReadOnlyList<string> ForgottenSources, IReadOnlyList<string> Dropped)
    {
        public static ScanApplied None { get; } = new([], [], [], []);
    }

    /// <summary>
    /// Brings <paramref name="agentId"/>'s conversations from <paramref name="historyDirectory"/> in line with a scan of that home
    /// only when complete. Ordinary unpinned losses are dropped. Pin and safety holds retain searchable copies until
    /// explicitly removed or restored, even if a tab layout changes. The first mark and any notice commit together.
    /// The import fingerprints of a marked or dropped conversation go, so should its source come back unchanged it is imported again.
    /// </summary>
    public ScanApplied ApplyScan(string agentId, string historyDirectory, HistoryScan scan, DateTimeOffset? at = null, Func<string, bool>? pinned = null)
    {
        if (!scan.IsComplete) return ScanApplied.None;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var applied = ApplyScan(connection, transaction, agentId, historyDirectory, scan, at, pinned);
        transaction.Commit();
        return applied;
    }

    /// <summary><see cref="ApplyScan(string, string, HistoryScan, DateTimeOffset?, Func{string, bool}?)"/> in a transaction the caller commits.</summary>
    private static ScanApplied ApplyScan(SqliteConnection connection, SqliteTransaction transaction, string agentId, string historyDirectory, HistoryScan scan, DateTimeOffset? at, Func<string, bool>? pinned)
    {
        if (!scan.IsComplete || FolderKey(historyDirectory) is not { } home) return ScanApplied.None;
        var rows = HomeRows(connection, transaction, agentId, home);
        var missing = new HashSet<long>();
        var candidates = new HashSet<long>();
        var live = 0;
        foreach (var row in rows)
        {
            if (!scan.Holds(row.SessionId, row.Source)) missing.Add(row.Id);
            if (row.Removed != 0 || pinned?.Invoke(row.Key) == true) continue;
            live++;
            if (missing.Contains(row.Id)) candidates.Add(row.Id);
        }
        var guard = scan.IsEmpty || rows.Any(row => row.Review == -1)
            || candidates.Count >= 5 && candidates.Count * 2 > live;
        var marked = new List<string>();
        var restored = new List<string>();
        var dropped = new List<string>();
        var forgotten = new List<string>();
        var stamp = (at ?? DateTimeOffset.UtcNow).UtcTicks;
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE conversations SET removed=$removed, removal_review=$review WHERE id=$id;";
        update.Parameters.Add("$review", SqliteType.Integer);
        update.Parameters.Add("$removed", SqliteType.Integer);
        update.Parameters.Add("$id", SqliteType.Integer);
        // A dropped row goes with its search entries (the delete trigger takes them out of the index), and is remembered as deleted
        // until it is imported again (Batch.Upsert), for the import's check of unchanged transcripts (RemovedOrDeleted).
        using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM conversations WHERE id=$id;";
        delete.Parameters.Add("$id", SqliteType.Integer);
        using var remembered = connection.CreateCommand();
        remembered.Transaction = transaction;
        remembered.CommandText = "INSERT OR IGNORE INTO deleted_conversations(key,agent) VALUES($key,$agent);";
        remembered.Parameters.Add("$key", SqliteType.Text);
        remembered.Parameters.AddWithValue("$agent", agentId);
        foreach (var row in rows)
        {
            if (!missing.Contains(row.Id))
            {
                if (row.Removed == 0 && row.Review != -1) continue;
                update.Parameters["$removed"].Value = 0L;
                update.Parameters["$review"].Value = 0;
                update.Parameters["$id"].Value = row.Id;
                update.ExecuteNonQuery();
                if (row.Removed != 0) restored.Add(row.Key);
                continue;
            }
            if (row.Removed != 0) continue;
            if (guard || !candidates.Contains(row.Id))
            {
                update.Parameters["$review"].Value = candidates.Contains(row.Id) ? 1 : 0;
                update.Parameters["$removed"].Value = Math.Max(stamp, 1L);
                update.Parameters["$id"].Value = row.Id;
                update.ExecuteNonQuery();
                marked.Add(row.Key);
                forgotten.AddRange(ForgetSources(connection, transaction, agentId, row.Key, row.SessionId, row.Source));
                continue;
            }
            delete.Parameters["$id"].Value = row.Id;
            if (delete.ExecuteNonQuery() == 0) continue;
            forgotten.AddRange(ForgetSources(connection, transaction, agentId, row.Key, row.SessionId, row.Source));
            remembered.Parameters["$key"].Value = row.Key;
            remembered.ExecuteNonQuery();
            dropped.Add(row.Key);
        }
        return marked.Count == 0 && restored.Count == 0 && dropped.Count == 0 ? ScanApplied.None : new(marked, restored, forgotten, dropped);
    }


    /// <summary>The conversations of <paramref name="agentId"/> read from <paramref name="home"/> (a <see cref="FolderKey"/>), each with what a scan judges it by.</summary>
    private static List<(long Id, string Key, string SessionId, string? Source, long Removed, int Review)> HomeRows(SqliteConnection connection, SqliteTransaction transaction, string agentId, string home)
    {
        var rows = new List<(long Id, string Key, string SessionId, string? Source, long Removed, int Review)>();
        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT id,key,json_extract(data,'$.SessionId'),json_extract(data,'$.SourcePath'),json_extract(data,'$.HistoryDirectory'),removed,removal_review FROM conversations WHERE agent=$agent;";
        select.Parameters.AddWithValue("$agent", agentId);
        using var reader = select.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(2) || reader.IsDBNull(4) || FolderKey(reader.GetString(4)) != home) continue;
            rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(5), reader.GetInt32(6)));
        }
        return rows;
    }


    /// <summary>
    /// A conversation marked removed in its agent as it stood when Remove from SicTerm was asked: its key and its mark (UTC ticks).
    /// <see cref="DeleteRemoved"/> deletes it only while the mark is still that one, so a conversation found back, or found back
    /// and marked again with newer text, while the question was open is not deleted on the strength of the earlier mark.
    /// </summary>
    public sealed record RemovedEntry(string Key, long RemovedTicks)
    {
        public bool NeedsReview { get; init; }
        /// <summary>The entry for a conversation read with its mark; null for one not marked.</summary>
        public static RemovedEntry? Of(Conversation? conversation) => conversation?.RemovedAt is { } at ? new(conversation.Key, at.UtcTicks) : null;
    }

    /// <summary>The conversations marked removed in their agent, the hidden agents' left out, newest first, each with its mark.</summary>
    public IReadOnlyList<RemovedEntry> RemovedEntries(IReadOnlyCollection<string>? hiddenAgents = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key,removed,removal_review FROM conversations WHERE removed <> 0 AND agent NOT IN (SELECT value FROM json_each($hidden)) ORDER BY updated DESC,key;";
        command.Parameters.AddWithValue("$hidden", JsonSerializer.Serialize(hiddenAgents ?? []));
        using var reader = command.ExecuteReader();
        var entries = new List<RemovedEntry>();
        while (reader.Read()) entries.Add(new(reader.GetString(0), reader.GetInt64(1)) { NeedsReview = reader.GetInt32(2) == 1 });
        return entries;
    }

    /// <summary>Dismiss only the marks shown. A later event, even for the same key, keeps its notice.</summary>
    public void KeepRemoved(IEnumerable<RemovedEntry> entries)
    {
        using var turn = _clearing.EnterScope();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE conversations SET removal_review=0 WHERE key=$key AND removed=$stamp AND removal_review=1;";
        command.Parameters.Add("$key", SqliteType.Text);
        command.Parameters.Add("$stamp", SqliteType.Integer);
        foreach (var entry in entries.Where(entry => entry.NeedsReview))
        {
            command.Parameters["$key"].Value = entry.Key;
            command.Parameters["$stamp"].Value = entry.RemovedTicks;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// What <see cref="DeleteRemoved"/> did: the keys it deleted, those it kept because they changed or came back, and the import
    /// fingerprints it deleted with them, which an indexer keeping a copy drops too (<see cref="HistoryIndexer.Forget"/>).
    /// </summary>
    public sealed record Removal(IReadOnlyList<string> Deleted, IReadOnlyList<string> Kept, IReadOnlyList<string> ForgottenSources)
    {
        public static Removal None { get; } = new([], [], []);
    }

    /// <summary>
    /// Deletes for good, in one transaction, each of <paramref name="entries"/> whose conversation still carries the very mark the
    /// entry names and, when <paramref name="stillGone"/> is given, that its agent's history still lacks as it stands now (asked
    /// of each with its record, its text left out; <see cref="RemovedConversations.StillGone"/>). Each row goes with its stored text,
    /// its search entries (the delete trigger takes them out of the index) and every import fingerprint written for it. A key not
    /// in the catalog, no longer marked, marked again since, or held by its agent again, is kept and named in
    /// <see cref="Removal.Kept"/>. The agent's own history is never touched.
    /// </summary>
    public Removal DeleteRemoved(IEnumerable<RemovedEntry> entries, Func<Conversation, bool>? stillGone = null, object? removalGate = null)
    {
        var wanted = entries.GroupBy(entry => entry.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().RemovedTicks, StringComparer.Ordinal);
        var deleted = new List<string>();
        var forgotten = new List<string>();
        if (wanted.Count == 0) return Removal.None;
        using var turn = _clearing.EnterScope();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var rows = new List<(long Id, string Key, long Removed, Conversation Record)>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT data,removed,id,key FROM conversations WHERE removed <> 0 AND key IN (SELECT value FROM json_each($keys));";
            select.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(wanted.Keys));
            using var reader = select.ExecuteReader();
            while (reader.Read())
                if (wanted[reader.GetString(3)] == reader.GetInt64(1)) rows.Add((reader.GetInt64(2), reader.GetString(3), reader.GetInt64(1), Materialize(reader)));
        }
        using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM conversations WHERE id=$id AND removed=$removed;";
        delete.Parameters.Add("$id", SqliteType.Integer);
        delete.Parameters.Add("$removed", SqliteType.Integer);
        // Remembered as deleted until it is imported again (Batch.Upsert), for the import's check of unchanged transcripts.
        using var remembered = connection.CreateCommand();
        remembered.Transaction = transaction;
        remembered.CommandText = "INSERT OR IGNORE INTO deleted_conversations(key,agent) VALUES($key,$agent);";
        remembered.Parameters.Add("$key", SqliteType.Text);
        remembered.Parameters.Add("$agent", SqliteType.Text);
        // Same order as HistoryIndexer: take the write transaction before the pin lock. A pin taken
        // during the confirmation or the fresh scan is visible until the deletion commits.
        lock (removalGate ?? transaction)
        {
            foreach (var row in rows)
            {
                if (stillGone is not null && !stillGone(row.Record)) continue;
                delete.Parameters["$id"].Value = row.Id;
                delete.Parameters["$removed"].Value = row.Removed;
                if (delete.ExecuteNonQuery() == 0) continue;
                forgotten.AddRange(ForgetSources(connection, transaction, row.Record.AgentId, row.Key, row.Record.SessionId, row.Record.SourcePath));
                remembered.Parameters["$key"].Value = row.Key;
                remembered.Parameters["$agent"].Value = row.Record.AgentId;
                remembered.ExecuteNonQuery();
                deleted.Add(row.Key);
            }
            transaction.Commit();
        }
        return new(deleted, wanted.Keys.Except(deleted, StringComparer.Ordinal).ToList(), forgotten);
    }

    /// <summary>
    /// Deletes the import fingerprints of one conversation and returns them: every one written for it (<paramref name="key"/>, a path
    /// it was read at before it moved included), its transcript's (<c>agent|path</c>, Claude Code and Codex) and its own within a
    /// whole-home source (<c>agent|…#session</c>: Antigravity, Grok, OpenCode).
    /// </summary>
    private static List<string> ForgetSources(SqliteConnection connection, SqliteTransaction transaction, string agentId, string key, string sessionId, string? source)
    {
        var prefix = agentId + "|";
        var suffix = "#" + sessionId;
        const string match = "conversation=$key OR source=$exact OR ($session <> '' AND substr(source,1,length($prefix))=$prefix AND substr(source,-length($suffix))=$suffix)";
        void Bind(SqliteCommand command)
        {
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$exact", source is null ? DBNull.Value : prefix + source);
            command.Parameters.AddWithValue("$session", sessionId);
            command.Parameters.AddWithValue("$prefix", prefix);
            command.Parameters.AddWithValue("$suffix", suffix);
        }
        var forgotten = new List<string>();
        using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT source FROM sources WHERE " + match + ";";
            Bind(select);
            using var reader = select.ExecuteReader();
            while (reader.Read()) forgotten.Add(reader.GetString(0));
        }
        if (forgotten.Count == 0) return forgotten;
        using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM sources WHERE " + match + ";";
        Bind(delete);
        delete.ExecuteNonQuery();
        return forgotten;
    }

    /// <summary>
    /// What marks the cleanup, among the sources: "" for one begun and to go on, the time a try failed (UTC ticks), or <see cref="Cleared"/>
    /// for one done that left records in doubt (<see cref="RemovedRows.InDoubt"/>), which then begin no other.
    /// </summary>
    private const string ClearingMark = BuiltInAgents.Removed + "|clearing", Cleared = "done";

    /// <summary>Held by <see cref="ClearRemovedAgent"/>, and by the user's own changes of removed conversations, which wait for it here rather than fail on its lock.</summary>
    private readonly Lock _clearing = new();

    /// <summary>For tests: called right before <see cref="ClearRemovedAgent"/> commits ("commit") and before it compacts the file ("compact"); an <see cref="IOException"/> there is the work cut off.</summary>
    internal Action<string>? BeforeClearStep { get; set; }

    /// <summary>For tests: the time, and the free space of the drive a path is on, null when it cannot be told.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    internal Func<string, long?> FreeSpace { get; set; } = path =>
    {
        try { return new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace; }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    };

    /// <summary>Whether <see cref="ClearRemovedAgent"/> has anything to do now: a look at the indexes and at the records under the agent's ids, no text read. Not for a day after a try that failed.</summary>
    /// <param name="defined">The ids of the agents in Settings; what is kept under one of these is that agent's.</param>
    public bool HoldsRemovedAgent(IEnumerable<string> defined)
    {
        using var connection = Open();
        return ClearingDue(connection, defined);
    }

    /// <summary>
    /// Deletes what the catalog holds of the agent SicTerm no longer has, pinned or not: its conversations with their text and search
    /// entries, its import fingerprints and its records of deleted conversations, each only where the row itself says it is that agent's
    /// (<see cref="RemovedAgentHistory"/>); any other stays. A record of a deleted conversation that
    /// may be its, and is not for certain, stays too, but has the index merged and the file compacted once. The agent's own history is
    /// never touched. Returns false when there was nothing to do.
    /// <para>The rows go in one transaction, which merges the search index too: a deleted row's words, one deleted before included, stay in
    /// the index's older segments until they are merged. FTS5's own secure-delete takes them out row by row, in ten times the time (36 s against 3 s for 20 MB of
    /// text in a 154 MB catalog, December 23, 2026), and leaves an index that SQLite before 3.42 cannot read. Then VACUUM writes the file
    /// anew, since free pages, and the unused ends of pages in use, still hold text deleted now or before; it goes to the write-ahead log,
    /// so the file has it once the log is copied back, which a reader elsewhere holds up. VACUUM cannot run in a
    /// transaction, so <see cref="ClearingMark"/> stays until all is done: cut off anywhere, the next call goes on. A try that failed is made
    /// again a day later at the earliest, one the catalog was locked for at the next call. Without room for the copies nothing is begun.</para>
    /// </summary>
    /// <param name="defined">As for <see cref="HoldsRemovedAgent"/>.</param>
    /// <exception cref="IOException">Too little free space.</exception>
    public bool ClearRemovedAgent(IEnumerable<string> defined)
    {
        lock (_clearing)
        {
            try { return ClearRemovedAgentNow([.. defined]); }
            catch (SqliteException exception) when (exception.SqliteErrorCode is not (5 or 6))
            {
                try { using var connection = Open(); MarkClearing(connection, null, FailedNow); }
                catch (SqliteException) { /* Not even that can be written: the next call tries again. */ }
                throw;
            }
        }
    }

    private bool ClearRemovedAgentNow(string[] defined)
    {
        using var connection = Open();
        if (!ClearingDue(connection, defined)) return false;
        RequireRoomToCompact();
        bool inDoubt;
        using (var transaction = connection.BeginTransaction())
        {
            void Delete<T>(string table, List<T> rows)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM " + table + " IN (SELECT value FROM json_each($rows));";
                command.Parameters.AddWithValue("$rows", JsonSerializer.Serialize(rows));
                command.ExecuteNonQuery();
            }
            // Read again under the write lock: what is judged is what is deleted.
            var rows = RemovedAgentRows(connection, transaction, defined);
            inDoubt = rows.InDoubt;
            Delete("conversations WHERE id", rows.Conversations);
            Delete("sources WHERE source", rows.Sources);
            Delete("deleted_conversations WHERE key", rows.Deletions);
            Execute(connection, "INSERT INTO conversation_search(conversation_search) VALUES ('optimize');");
            MarkClearing(connection, transaction, "");
            BeforeClearStep?.Invoke("commit");
            transaction.Commit();
        }
        BeforeClearStep?.Invoke("compact");
        Execute(connection, "VACUUM;");
        // A reader still on the file as it was keeps the log from being copied back whole: the old text is there until it is.
        Execute(connection, "PRAGMA busy_timeout=2000;");
        if (Convert.ToInt32(Scalar(connection, "PRAGMA wal_checkpoint(TRUNCATE);")) != 0) MarkClearing(connection, null, FailedNow);
        else if (inDoubt) MarkClearing(connection, null, Cleared);
        else Execute(connection, "DELETE FROM sources WHERE source='" + ClearingMark + "';");
        return true;
    }

    /// <summary>VACUUM writes the file twice, once in the temporary folder and once in the write-ahead log, which has the merged index too.</summary>
    private void RequireRoomToCompact()
    {
        var size = new FileInfo(DatabasePath).Length + (new FileInfo(DatabasePath + "-wal") is { Exists: true } log ? log.Length : 0);
        var temporary = Path.GetFullPath(Path.GetTempPath());
        var together = string.Equals(Path.GetPathRoot(temporary), Path.GetPathRoot(DatabasePath), StringComparison.OrdinalIgnoreCase);
        if (FreeSpace(DatabasePath) < size * (together ? 3 : 2) || !together && FreeSpace(temporary) < size) throw new IOException("Too little free space to compact the catalog.");
    }

    /// <summary>Whether a cleanup is to begin now, or one begun and not finished to go on.</summary>
    private bool ClearingDue(SqliteConnection connection, IEnumerable<string> defined)
    {
        var mark = Scalar(connection, "SELECT fingerprint FROM sources WHERE source='" + ClearingMark + "';") as string;
        if (mark is null or Cleared)
        {
            var rows = RemovedAgentRows(connection, null, defined);
            return rows.Any || rows.InDoubt && mark is null;
        }
        // A time still to come is a clock since set back.
        return !long.TryParse(mark, out var failed) || Clock.GetUtcNow().UtcTicks - failed is < 0 or >= TimeSpan.TicksPerDay;
    }

    private string FailedNow => Clock.GetUtcNow().UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static void MarkClearing(SqliteConnection connection, SqliteTransaction? transaction, string mark)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO sources(source,fingerprint) VALUES ($source,$mark);";
        command.Parameters.AddWithValue("$source", ClearingMark);
        command.Parameters.AddWithValue("$mark", mark);
        command.ExecuteNonQuery();
    }

    private sealed record RemovedRows(List<long> Conversations, List<string> Sources, List<string> Deletions)
    {
        public bool Any => Conversations.Count + Sources.Count + Deletions.Count > 0;

        /// <summary>Whether there is a record of a deleted conversation that may be the agent's and is not for certain: it stays.</summary>
        public bool InDoubt { get; set; }
    }

    /// <summary>The rows that are the removed agent's for certain (<see cref="RemovedAgentHistory"/>), none under an id of <paramref name="defined"/>.</summary>
    private static RemovedRows RemovedAgentRows(SqliteConnection connection, SqliteTransaction? transaction, IEnumerable<string> defined)
    {
        var kept = defined.ToHashSet(StringComparer.Ordinal);
        var rows = new RemovedRows([], [], []);
        var proven = new HashSet<string>(StringComparer.Ordinal);
        void Read(string sql, Action<string, SqliteDataReader> judge)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql + " WHERE " + (sql.Contains("sources") ? "source GLOB $local || '|*' OR source GLOB 'w' || $local || '*|*'" : "agent=$local OR agent GLOB 'w' || $local || '*'") + ";";
            command.Parameters.AddWithValue("$local", BuiltInAgents.Removed);
            using var reader = command.ExecuteReader();
            while (reader.Read()) if (reader.GetString(0) is var agent && !kept.Contains(agent)) judge(agent, reader);
        }
        static string? Text(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
        Read("SELECT agent,id,json_extract(data,'$.SessionId'),json_extract(data,'$.SourcePath'),json_extract(data,'$.HistoryDirectory') FROM conversations", (agent, row) =>
        {
            if (!RemovedAgentHistory.IsConversation(agent, Text(row, 2), Text(row, 3), Text(row, 4))) return;
            rows.Conversations.Add(row.GetInt64(1));
            proven.Add(agent);
        });
        Read("SELECT substr(source,1,instr(source,'|')-1),source FROM sources", (agent, row) =>
        {
            if (!RemovedAgentHistory.IsFingerprint(agent, row.GetString(1))) return;
            rows.Sources.Add(row.GetString(1));
            proven.Add(agent);
        });
        // A record of a deleted conversation names neither a source nor a host: its session id says whose it was, and for a WSL id the rows above must too.
        Read("SELECT agent,key FROM deleted_conversations", (agent, row) =>
        {
            var key = row.GetString(1);
            if (!key.StartsWith(agent + ":", StringComparison.Ordinal)) return;
            var session = key[(agent.Length + 1)..];
            if (!RemovedAgentHistory.IsSession(session)) return;
            if (RemovedAgentHistory.IsOwnSession(session) && (agent == BuiltInAgents.Removed || proven.Contains(agent))) rows.Deletions.Add(key);
            else rows.InDoubt = true;
        });
        return rows;
    }

    /// <summary>A folder in one form for comparing (full, no trailing separator, upper case); null for one that is blank or malformed.</summary>
    internal static string? FolderKey(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        // Another host's folder is compared as that host does: /home/me/App and /home/me/app are two.
        if (HostPath.TryParseHostKey(folder, out var elsewhere)) return elsewhere.Identity;
        if (HostPath.NamesHost(folder)) return null;
        try { return Path.GetFullPath(folder).TrimEnd('\\', '/').ToUpperInvariant(); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>A conversation from a row whose first column is the stored record and second the removed column.</summary>
    private static Conversation Materialize(SqliteDataReader reader)
    {
        var item = JsonSerializer.Deserialize<Conversation>(reader.GetString(0))!;
        var removed = reader.GetInt64(1);
        return removed == 0 ? item : item with { RemovedAt = new DateTimeOffset(Math.Clamp(removed, DateTimeOffset.MinValue.UtcTicks, DateTimeOffset.MaxValue.UtcTicks), TimeSpan.Zero) };
    }

    /// <summary>The conversation with its whole stored transcript, which can run to tens of megabytes; <see cref="GetHeader"/> when the text is not needed.</summary>
    public Conversation? Get(string key) => Read(key, withBody: true);

    /// <summary>The conversation's record alone (identity, folder, title, timing, source), with an empty <see cref="Conversation.Body"/>.</summary>
    public Conversation? GetHeader(string key) => Read(key, withBody: false);

    /// <summary>
    /// The start of the stored transcript: its first <paramref name="maxChars"/> characters, cut in SQLite so the rest never
    /// leaves the database, and whether anything was left out. For the placeholder page and the preview card, which show a
    /// bounded portion and used to read the whole body for it. Null when the key is not in the catalog.
    /// </summary>
    public BodyStart? GetBodyStart(string key, int maxChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT substr(body,1,$max), length(body) > $max FROM conversations WHERE key=$key;";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$max", maxChars);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new BodyStart(reader.GetString(0), reader.GetInt64(1) != 0) : null;
    }

    private Conversation? Read(string key, bool withBody)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = withBody ? "SELECT data,removed,body FROM conversations WHERE key=$key;" : "SELECT data,removed FROM conversations WHERE key=$key;";
        command.Parameters.AddWithValue("$key", key);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var item = Materialize(reader);
        return withBody ? item with { Body = reader.GetString(2) } : item;
    }

    /// <summary>
    /// The folder a list is kept to, as the settings keep it: null for none, a Windows folder trimmed and without its trailing separator, another
    /// host's as its key, whose case and spaces are part of it.
    /// </summary>
    public static string? ScopeFolder(string? folder) =>
        NormalizeScope(folder) is null ? null : HostPath.TryParseHostKey(folder, out var elsewhere) ? elsewhere.Key : Path.TrimEndingDirectorySeparator(folder!.Trim());

    /// <summary>
    /// Folder scope with one trailing separator so "repos\web" cannot match "repos\web-api". A malformed key stays as it is, a scope that
    /// holds nothing: neither no scope at all nor a Windows folder.
    /// </summary>
    public static string? NormalizeScope(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        if (HostPath.TryParseHostKey(folder, out var elsewhere)) return elsewhere.Key.TrimEnd('/') + "/";
        if (HostPath.NamesHost(folder)) return folder;
        var trimmed = folder.Trim().Replace('/', '\\').TrimEnd('\\');
        return trimmed.Length == 0 ? null : trimmed + '\\';
    }

    /// <summary>The folders a separate copy among them counts as itself for: those listed and the scope. Null when the folders are gone by as they are.</summary>
    private static IReadOnlyCollection<string>? Chosen(IReadOnlyCollection<string>? listed, string? scope) => listed is null || scope is null ? null : [.. listed, scope];

    /// <summary>Re-checks the SQL prefix test with full Unicode case folding, the SQL side being ASCII-only NOCASE; another host's folder is compared exactly in both.</summary>
    private static bool InScope(string? own, string? scope, IReadOnlyCollection<string>? chosen)
    {
        if (scope is null) return true;
        var folder = chosen is null ? own : Teams.SeparateCopies.ShownFolder(own, chosen);
        if (HostPath.TryParseHostKey(scope, out var root)) return HostPath.TryParseHostKey(folder, out var inner) && root.Holds(inner);
        return !HostPath.NamesHost(scope) && folder is { Length: > 0 } && (folder.Replace('/', '\\').TrimEnd('\\') + '\\').StartsWith(scope, StringComparison.OrdinalIgnoreCase);
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, Mode = _readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5
        }.ToString());
        connection.Open();
        return connection;
    }
}
