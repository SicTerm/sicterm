using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Teams;

namespace Sic.Core.Sessions.Live;

/// <summary>
/// How an <see cref="OpenCodeLiveReader"/> reads: how often it looks, the longest wait after looks that failed, how many of those before it is told, how much of the
/// session's newest rows it begins with, and the largest value it takes out of the database, both in bytes as stored. Of one look: how much data it takes in all,
/// the rest being the next one's; how much of that may go to comparing what was not written again by its time and length; and the most rows it asks after, and the most
/// parts, a message's own blocks among them.
/// </summary>
public sealed record OpenCodeLiveOptions
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan LongestRetry { get; init; } = TimeSpan.FromSeconds(5);
    public int FailuresTold { get; init; } = 8;
    public int SnapshotBytes { get; init; } = 2 * 1024 * 1024;
    public int RecordBytes { get; init; } = 4 * 1024 * 1024;
    public int LookBytes { get; init; } = 16 * 1024 * 1024;
    public int VerifyBytes { get; init; } = 1024 * 1024;
    public int MostRows { get; init; } = 4096;
    public int MostParts { get; init; } = 32 * 1024;
}

/// <summary>
/// Follows one top-level session in OpenCode's <c>opencode.db</c> while OpenCode writes it. Only the file is read, never OpenCode's own service asked. Each look opens
/// the database anew, read-only and with nothing made or changed beside it (<see cref="SqliteUntouched"/>), reads in one transaction, so that the rows and their parts are
/// of the same moment, and closes it again: between two looks nothing is held of it.
/// <para>OpenCode writes a message's row and its parts as they begin and changes them in place until they are done. So a look asks first when each row was changed last
/// and how long it is, and takes out those that are new or differ, and of the others as many as <see cref="OpenCodeLiveOptions.VerifyBytes"/> allows, in turn, to compare
/// what they hold. A row or a part that is gone, as after an undo, another in its place, one that takes back what was told of it, or another database gives a
/// <see cref="SourceReset"/>, and the session is read anew.</para>
/// <para>A user's message begins a turn and an <c>idle</c> row ends it, with how it went. An assistant message's words, reasoning and tool calls are its rows in
/// <c>session_part</c> since OpenCode 2.5, and before it the blocks of its own content.</para>
/// <para>A look that fails says nothing of the session: it is tried again, ever further apart, and what was shown stands. No text is kept of what was told, only marks
/// to know it by, and those of the newest <see cref="Window"/> rows alone; the rows before them are only counted.</para>
/// </summary>
public sealed class OpenCodeLiveReader : ILiveEventSource
{
    /// <summary>What shows that a value was written again: when, and how long it is.</summary>
    private readonly record struct Mark(long Updated, long Length);

    /// <summary>A part of a message, or a block of its content, as it was told.</summary>
    private sealed class Part(string id, long ordinal, string type)
    {
        public readonly string Id = id;
        public readonly long Ordinal = ordinal;
        public readonly string Type = type;
        public Mark Mark;
        /// <summary>The mark of its data, and whether that was too long to take.</summary>
        public ulong Hash;
        public bool Over;
        /// <summary>It was taken, or compared, since the agent has exited.</summary>
        public bool Checked;
        public BlockKind Kind;
        public bool Begun, Finished, Answered;
        /// <summary>The text told, or a tool's input: how long it is, and its mark. <see cref="Result"/>: the mark of what the tool gave.</summary>
        public int Length;
        public ulong Text, Result;
        public string? Tool, Call;
    }

    /// <summary>A row of the session as it was told.</summary>
    private sealed class Row(string id, string type, long seq)
    {
        public readonly string Id = id, Type = type;
        public readonly long Seq = seq;
        public Mark Mark;
        /// <summary>The mark of its data, whether that was too long to take, and whether its words were told.</summary>
        public ulong Hash;
        public bool Over, Said;
        /// <summary>It was taken, or compared, since the agent has exited.</summary>
        public bool Checked;
        public string? Turn;
        /// <summary>The message is written to its end; for a compaction, it was told.</summary>
        public bool Done;
        public long Input, Output;
        public readonly List<Part> Parts = [], Content = [];
    }

    /// <summary>What a look found of a row or a part. <see cref="Changed"/>: it is not as told, and then its data is here, null for data that is not read or, <see cref="Over"/>, too long.</summary>
    private abstract class Item(Mark mark)
    {
        public readonly Mark Mark = mark;
        public bool Changed, Over, Checked;
        public string? Data;
        public ulong Hash;
    }

    private sealed class FoundPart(long ordinal, string type, Mark mark) : Item(mark)
    {
        public readonly long Ordinal = ordinal;
        public readonly string Type = type;
    }

    private sealed class FoundRow(string id, string type, long seq, long created, Mark mark) : Item(mark)
    {
        public readonly string Id = id, Type = type;
        public readonly long Seq = seq, Created = created;
        public readonly List<FoundPart> Parts = [];
        /// <summary>How many blocks its own content holds, once it was taken.</summary>
        public int Blocks;
    }

    /// <param name="File">The database's file.</param>
    /// <param name="Before">How many rows the session has before <paramref name="Rows"/>, none counted past <see cref="OpenCodeLiveOptions.MostRows"/>.</param>
    /// <param name="More">There is more than one look takes.</param>
    /// <param name="Departs">Why the rows do not go on from those told; null when they do.</param>
    private sealed record Found(SqliteUntouched.FileIdentity File, long Before, List<FoundRow> Rows, string? Departs, bool StartsLate, bool More);

    /// <summary>How many of the newest rows are followed for changes.</summary>
    internal const int Window = 128;

    /// <summary>How many looks are made for the last state of a session whose agent has exited.</summary>
    private const int LastLooks = 5;

    private readonly string _database, _sessionId;
    private readonly OpenCodeLiveOptions _options;
    private readonly TimeProvider _time;
    private readonly LiveNumbering _numbers;
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _disposed = new();
    /// <summary>What was read and not given yet, of one look at most: the session is not looked at again before all of it is.</summary>
    private readonly Queue<LiveEvent> _waiting = new();
    private readonly List<Row> _rows = [];
    /// <summary>How many rows the session has before those in <see cref="_rows"/>.</summary>
    private long _before;
    /// <summary>The last turn that began, whether it goes on, its model, and its tokens so far.</summary>
    private string? _turn, _model;
    private bool _open;
    private long _input, _output;
    private SqliteUntouched.FileIdentity _file;
    /// <summary>Which of the unchanged rows and parts is compared next.</summary>
    private int _compared;
    /// <summary>How many bytes of data the look under way, or the last one, has taken.</summary>
    private long _taken;
    private int _reading, _failures;
    /// <summary>That it cannot be read was told; why the last look failed; and there is more to read at once.</summary>
    private bool _told, _more;
    private string? _why;
    private volatile bool _startsLate;

    /// <summary>Follows session <paramref name="sessionId"/> of the history in <paramref name="home"/>, which need not be there yet.</summary>
    public OpenCodeLiveReader(string home, string sessionId, SessionStamp session, OpenCodeLiveOptions? options = null, TimeProvider? time = null)
    {
        if (!OpenCodeSessionIds.IsValid(sessionId)) throw new ArgumentException("The id is not an OpenCode session id.", nameof(sessionId));
        (_database, _sessionId, _options, _time) = (Path.Combine(home, OpenCodeHistoryReader.DatabaseName), sessionId, options ?? new(), time ?? TimeProvider.System);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.Interval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.FailuresTold, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.SnapshotBytes, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.RecordBytes, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MostRows, 2 * Window, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MostParts, nameof(options));
        _numbers = new LiveNumbering(session);
    }

    /// <summary>The session holds more than what the reading began with, since its last reset. On any thread.</summary>
    internal bool StartsLate => _startsLate;

    /// <summary>How many rows are followed for changes, and how many before them are only counted (tests).</summary>
    internal (int Followed, long Before) Kept => (_rows.Count, _before);

    /// <summary>How many bytes of data the last look took (tests).</summary>
    internal long Taken => _taken;

    /// <summary>The agent has exited: the session is read once more, and the events end.</summary>
    public void Finish() => _finish.TrySetResult();

    /// <summary>
    /// Whether the history in <paramref name="home"/> holds the session as a top-level one. One that cannot be read now may, and is the reader's to try again and to tell of.
    /// </summary>
    internal static bool IsThere(string home, string sessionId)
    {
        var database = Path.Combine(home, OpenCodeHistoryReader.DatabaseName);
        if (!File.Exists(database)) return false;
        try
        {
            return SqliteUntouched.Read(database, (connection, file) =>
            {
                _ = RequireSchema(connection);
                return Holds(connection, sessionId);
            }, CancellationToken.None);
        }
        catch (FileNotFoundException) { return false; }
        catch (Exception exception) when (SqliteHistory.IsReadFailure(exception)) { return true; }
    }

    public async IAsyncEnumerable<LiveEvent> ReadAsync([EnumeratorCancellation] CancellationToken stop)
    {
        ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
        if (Interlocked.Exchange(ref _reading, 1) != 0) throw new InvalidOperationException("The session is being read already.");
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, _disposed.Token);
            var token = either.Token;
            var last = 0;
            foreach (var row in _rows)
            {
                row.Checked = false;
                foreach (var part in row.Parts) part.Checked = false;
            }
            var (finishing, over) = (false, false);
            TimeSpan? wait = null;
            while (!token.IsCancellationRequested)
            {
                // Taken off just as it is given: the rest stays for the next reading if this one is stopped.
                if (_waiting.Count > 0) { yield return _waiting.Dequeue(); continue; }
                if (over) yield break;
                if (wait is { } time)
                {
                    wait = null;
                    // Neither a cancelled wait nor the finish throws here: the loop sees both.
                    var next = Task.Delay(time, _time, token);
                    await (finishing ? Task.WhenAny(next) : Task.WhenAny(next, _finish.Task)).ConfigureAwait(false);
                    continue;
                }
                // Asked before the look, so that what OpenCode wrote last is in it.
                finishing = _finish.Task.IsCompleted;
                var began = _time.GetTimestamp();
                // Off the caller's thread, which may be the window's.
                var all = finishing;
                foreach (var live in await Task.Run(() => Look(all, token), CancellationToken.None).ConfigureAwait(false)) _waiting.Enqueue(live);
                if (token.IsCancellationRequested) continue;
                if (finishing && _failures > 0 && ++last >= LastLooks)
                {
                    over = true;
                    foreach (var live in GiveUp()) _waiting.Enqueue(live);
                }
                else if (_more) continue;
                else over = finishing && _failures == 0;
                wait = Wait(_time.GetElapsedTime(began));
            }
        }
        finally { Volatile.Write(ref _reading, 0); }
    }

    /// <summary>How long until the next look: longer after each that failed; otherwise long enough that looking takes no more than a fifth of the time.</summary>
    internal TimeSpan Wait(TimeSpan took)
    {
        if (_failures == 0) return took * 4 > _options.Interval ? took * 4 : _options.Interval;
        var longer = _options.Interval * Math.Pow(2, Math.Min(_failures - 1, 16));
        return longer < _options.LongestRetry ? longer : _options.LongestRetry;
    }

    /// <summary>One look: what the session holds beyond what was told of it.</summary>
    internal IReadOnlyList<LiveEvent> Poll(CancellationToken stop = default) => Look(all: false, stop);

    /// <summary>No look is had any more, and the last ones failed: says so, unless it was said.</summary>
    private IReadOnlyList<LiveEvent> GiveUp()
    {
        if (_told) return [];
        _told = true;
        return _numbers.Take([new(null, null, new SourceUnavailable(_why ?? NotThere))]);
    }

    private const string NotThere = "The session is not there.";

    /// <param name="all">The agent has exited: all that is followed is compared once more, in as many looks as that takes.</param>
    private IReadOnlyList<LiveEvent> Look(bool all, CancellationToken stop)
    {
        var changes = new List<LiveChange>();
        Found? found = null;
        (_more, _why) = (false, null);
        // Nothing of what was told is touched before all of a look is read, so one that fails halfway, or is stopped, loses nothing.
        try { found = Read(all, stop); }
        catch (OperationCanceledException) { return []; }
        catch (Exception exception) when (SqliteHistory.IsReadFailure(exception)) { _why = "The session cannot be read: " + exception.Message; }
        if (found is null)
        {
            // It may be locked, or not made yet: what was shown stands, and only a failure that lasts is told.
            if (++_failures == _options.FailuresTold)
            {
                _told = true;
                changes.Add(new(null, null, new SourceUnavailable(_why ?? NotThere)));
            }
            return _numbers.Take(changes);
        }
        _more = found.More;
        Tell(found, changes);
        // Read again, and nothing is new: said by naming the last turn once more, which changes nothing of it. With no turn, what little there is is told anew.
        if (_told && changes.Count == 0)
        {
            if (_turn is not null) changes.Add(new(_turn, null, new TurnStarted(_model)));
            else
            {
                Forget();
                _more = true;
                changes.Add(new(null, null, new SourceReset("The session can be read again.")));
            }
        }
        (_failures, _told) = (0, false);
        return _numbers.Take(changes);
    }

    // ---- reading ----

    /// <summary>What the session holds now; null when it, or the database, is not there.</summary>
    private Found? Read(bool all, CancellationToken stop)
    {
        if (!File.Exists(_database)) return null;
        try { return SqliteUntouched.Read(_database, (connection, file) => Read(connection, file, all, stop), stop); }
        catch (FileNotFoundException) { return null; }
    }

    private Found? Read(SqliteConnection connection, SqliteUntouched.FileIdentity file, bool all, CancellationToken stop)
    {
        _taken = 0;
        var parts = RequireSchema(connection);
        if (!Holds(connection, _sessionId)) return null;
        string? departs = null;
        if (_rows.Count > 0)
        {
            if (file != _file) departs = "The session's database was replaced.";
            else if (Rows(connection, parts, _rows[0].Seq, stop) is not { } now) departs = TooMuch;
            else if ((departs = Departs(now.Before, now.Rows)) is null)
            {
                var more = Take(connection, _rows, now.Rows, all, stop);
                if ((departs = Parts(now.Rows) > _options.MostParts ? TooMuch : TakesBack(now.Rows)) is null) return new(file, now.Before, now.Rows, null, _startsLate, more);
            }
        }
        var (from, late) = First(connection, parts, stop);
        var (before, rows) = Rows(connection, parts, from, stop) ?? throw new InvalidDataException("A message holds more parts than SicTerm reads.");
        // Of what this look has left to take: that may be nothing, and then the next one begins.
        var rest = Take(connection, [], rows, all, stop);
        if (rows.Sum(row => (long)row.Parts.Count + row.Blocks) > _options.MostParts) throw new InvalidDataException("The newest messages hold more parts than SicTerm reads.");
        return new(file, before, rows, departs, late, rest);
    }

    private const string TooMuch = "More was written than is followed at once.";

    /// <summary>How many parts, and blocks of the messages' own, are followed once <paramref name="rows"/> are told.</summary>
    private long Parts(List<FoundRow> rows)
    {
        var parts = 0L;
        for (var i = 0; i < rows.Count; i++) parts += rows[i].Parts.Count + (rows[i].Changed || i >= _rows.Count ? rows[i].Blocks : _rows[i].Content.Count);
        return parts;
    }

    /// <summary>
    /// Whether the messages have parts of their own. Throws for a database of another form than the ones known, one with a view or a virtual table by the name of one of
    /// OpenCode's among them: what that gives is not what OpenCode wrote.
    /// </summary>
    private static bool RequireSchema(SqliteConnection connection)
    {
        var tables = new HashSet<string>(StringComparer.Ordinal);
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "PRAGMA main.table_list";
            using var reader = list.ExecuteReader();
            var (schema, name, type) = (reader.GetOrdinal("schema"), reader.GetOrdinal("name"), reader.GetOrdinal("type"));
            while (reader.Read())
            {
                // SQLite takes a table's name in any case.
                if (reader.GetString(schema) != "main" || !Tables.Contains(reader.GetString(name), StringComparer.OrdinalIgnoreCase)) continue;
                if (reader.GetString(type) != "table" || !Tables.Contains(reader.GetString(name), StringComparer.Ordinal)) throw Unsupported();
                tables.Add(reader.GetString(name));
            }
        }
        bool Has(string table, params string[] columns) => tables.Contains(table) && columns.All(SqliteHistory.Columns(connection, table).Contains);
        if (!Has("session_v2", "id", "parent_id") || !Has("session_message", "id", "session_id", "type", "seq", "time_created", "time_updated", "data")) throw Unsupported();
        if (!tables.Contains("session_part")) return false;
        return Has("session_part", "message_id", "session_id", "ordinal", "type", "time_updated", "data") ? true : throw Unsupported();

        static InvalidDataException Unsupported() => new("This OpenCode history schema is not supported.");
    }

    private static readonly string[] Tables = ["session_v2", "session_message", "session_part"];

    // Every comparison names its collation: a column's own may take ids that differ in case for one, and OpenCode's do.

    /// <summary>Whether the database holds the session as a top-level one: a sub-agent's is no pane's.</summary>
    private static bool Holds(SqliteConnection connection, string session)
    {
        using var query = Query(connection, "SELECT id FROM session_v2 WHERE id=$id COLLATE BINARY AND parent_id IS NULL LIMIT 1", session);
        return query.ExecuteScalar() is string id && string.Equals(id, session, StringComparison.Ordinal);
    }

    private static SqliteCommand Query(SqliteConnection connection, string sql, string session, params ReadOnlySpan<(string Name, long Value)> values)
    {
        var query = connection.CreateCommand();
        query.CommandText = sql;
        query.Parameters.AddWithValue("$id", session);
        foreach (var (name, value) in values) query.Parameters.AddWithValue(name, value);
        return query;
    }

    private static long Whole(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? 0 : reader.GetInt64(column);

    /// <summary>
    /// Where a reading begins: at the first row, or for a long session at the first turn that begins in its newest <see cref="OpenCodeLiveOptions.SnapshotBytes"/>,
    /// in the middle of the last one when that alone is longer. Rows and parts count for what they cost beside their data, so many small ones are no more than few large.
    /// </summary>
    private (long From, bool Late) First(SqliteConnection connection, bool parts, CancellationToken stop)
    {
        // A message's own blocks are counted only where its data would be taken.
        using var query = Query(connection, """
            SELECT m.seq,m.type,CASE WHEN m.type='assistant' COLLATE BINARY AND octet_length(m.data)<=$record AND json_valid(m.data)
              THEN COALESCE(json_array_length(m.data,'$.content'),0) ELSE 0 END,octet_length(m.data)
            """ + (parts ? """
            +COALESCE((SELECT SUM(size) FROM (SELECT octet_length(p.data)+$cost AS size FROM session_part p
              WHERE p.session_id=m.session_id COLLATE BINARY AND p.message_id=m.id COLLATE BINARY LIMIT $parts)),0),
            CASE WHEN m.type='assistant' COLLATE BINARY THEN (SELECT COUNT(*) FROM (SELECT 1 FROM session_part p
              WHERE p.session_id=m.session_id COLLATE BINARY AND p.message_id=m.id COLLATE BINARY LIMIT $parts)) ELSE 0 END
            """ : ",0") + " FROM session_message m WHERE m.session_id=$id COLLATE BINARY ORDER BY m.seq DESC", _sessionId, ("$record", _options.RecordBytes));
        if (parts)
        {
            query.Parameters.AddWithValue("$cost", LiveReducer.BlockCost);
            // One more than are followed, which shows that a message has more.
            query.Parameters.AddWithValue("$parts", _options.MostParts + 1L);
        }
        using var reader = query.ExecuteReader();
        long? first = null, turn = null;
        var (rows, blocks, says) = (0, 0L, false);
        for (long bytes = 0; reader.Read();)
        {
            stop.ThrowIfCancellationRequested();
            // Its own blocks are told only where it has no parts, and those of one with more than are followed at all are passed over with it.
            var stored = Whole(reader, 4);
            var own = stored == 0 && Whole(reader, 2) is var held && held <= _options.MostParts ? held : 0;
            blocks += own + stored;
            bytes += Whole(reader, 3) + (own + 1) * LiveReducer.BlockCost;
            // Never without a message, however long: the end of a turn alone shows nothing. And half of the rows that may be followed, so that there is room for more to come.
            if (first is { } cut && (says && (bytes > _options.SnapshotBytes || blocks > _options.MostParts) || ++rows >= _options.MostRows / 2)) return (turn ?? cut, true);
            first = reader.GetInt64(0);
            var type = reader.GetString(1);
            says |= type is "user" or "assistant";
            if (type == "user") turn = first;
        }
        return (first ?? 0, false);
    }

    /// <summary>The rows from <paramref name="from"/> on with their parts, none with its data yet, and how many there are before them; null when they are more than a look asks after.</summary>
    private (long Before, List<FoundRow> Rows)? Rows(SqliteConnection connection, bool parts, long from, CancellationToken stop)
    {
        long before;
        using (var count = Query(connection, "SELECT COUNT(*) FROM (SELECT 1 FROM session_message WHERE session_id=$id COLLATE BINARY AND seq<$from ORDER BY seq DESC LIMIT $most)", _sessionId,
            ("$from", from), ("$most", _options.MostRows)))
            before = Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        var rows = new List<FoundRow>();
        using (var query = Query(connection, """
            SELECT id,type,seq,time_created,time_updated,octet_length(data) FROM session_message WHERE session_id=$id COLLATE BINARY AND seq>=$from ORDER BY seq LIMIT $most
            """, _sessionId, ("$from", from), ("$most", _options.MostRows + 1L)))
        {
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                stop.ThrowIfCancellationRequested();
                if (rows.Count == _options.MostRows) return null;
                rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), Whole(reader, 3), new(Whole(reader, 4), Whole(reader, 5))));
            }
        }
        if (!parts || rows.Count == 0) return (before, rows);
        var byId = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        using (var query = Query(connection, """
            SELECT p.message_id,p.ordinal,p.type,p.time_updated,octet_length(p.data) FROM session_message m
            JOIN session_part p ON p.session_id=m.session_id COLLATE BINARY AND p.message_id=m.id COLLATE BINARY
            WHERE m.session_id=$id COLLATE BINARY AND m.seq>=$from AND m.type='assistant' COLLATE BINARY ORDER BY m.seq,p.ordinal LIMIT $most
            """, _sessionId, ("$from", from), ("$most", _options.MostParts + 1L)))
        {
            using var reader = query.ExecuteReader();
            for (var count = 0; reader.Read(); count++)
            {
                stop.ThrowIfCancellationRequested();
                if (count == _options.MostParts) return null;
                byId[reader.GetString(0)].Parts.Add(new(reader.GetInt64(1), reader.GetString(2), new(Whole(reader, 3), Whole(reader, 4))));
            }
        }
        return (before, rows);
    }

    private const string Replaced = "The session's messages were replaced.";

    /// <summary>Why the rows found do not go on from those told: some are gone, or others stand in their place; null when they do.</summary>
    private string? Departs(long before, List<FoundRow> rows)
    {
        if (before != _before || rows.Count < _rows.Count) return "The session holds fewer messages than before.";
        for (var i = 0; i < _rows.Count; i++)
        {
            var (told, now) = (_rows[i], rows[i]);
            if (told.Id != now.Id || told.Seq != now.Seq || told.Type != now.Type || now.Parts.Count < told.Parts.Count || told.Content.Count > 0 && now.Parts.Count > 0) return Replaced;
            for (var at = 0; at < told.Parts.Count; at++)
                if (told.Parts[at].Ordinal != now.Parts[at].Ordinal || told.Parts[at].Type != now.Parts[at].Type) return Replaced;
        }
        return null;
    }

    /// <summary>
    /// Why what was told of a row can no longer be made what the row holds now by telling more: something of it is gone, or is of another kind; null when it can. Data
    /// that is no JSON takes nothing back.
    /// </summary>
    private string? TakesBack(List<FoundRow> rows)
    {
        for (var i = 0; i < Math.Min(_rows.Count, rows.Count); i++)
        {
            var (told, now) = (_rows[i], rows[i]);
            for (var at = 0; at < Math.Min(told.Parts.Count, now.Parts.Count); at++)
                if (now.Parts[at] is { Changed: true } part && (part.Over != told.Parts[at].Over || told.Parts[at].Answered && Parsed(part.Data) is { } data && Unanswered(data))) return Replaced;
            if (!now.Changed) continue;
            if (now.Over != told.Over) return Replaced;
            using var document = Parsed(now.Data);
            if (document?.RootElement is not { } row) continue;
            switch (told.Type)
            {
                case "idle" when now.Hash != told.Hash:
                case "compaction" when told.Done && LiveJson.Text(row, "status") != "completed":
                case "user" or "synthetic" when told.Said && Words(told.Type, row) is null:
                case "assistant" when told.Content.Count > 0 && Reshaped(told.Content, [.. LiveJson.Items(LiveJson.Property(row, "content"))]):
                    return Replaced;
            }
        }
        return null;

        static bool Unanswered(JsonDocument data) { using (data) return !IsAnswered(data.RootElement); }
        static bool Reshaped(List<Part> told, List<JsonElement> now)
        {
            if (now.Count < told.Count) return true;
            for (var i = 0; i < told.Count; i++) if (told[i].Type != (LiveJson.Text(now[i], "type") ?? "") || told[i].Answered && !IsAnswered(now[i])) return true;
            return false;
        }
    }

    /// <summary>
    /// Takes the data of what is new or was changed out of the database, as much as one look may (<see cref="_taken"/>): true when there is more. What is followed comes
    /// first, since new rows may put it out of what is followed: while any of that is left to take, no new row is. What is new is taken in its order, with nothing after
    /// what does not fit. What seems unchanged is compared with what is left, a part of it at each look; with <paramref name="all"/>, all of it, before any new row.
    /// </summary>
    private bool Take(SqliteConnection connection, List<Row> known, List<FoundRow> rows, bool all, CancellationToken stop)
    {
        using var message = Query(connection, "SELECT data FROM session_message WHERE session_id=$id COLLATE BINARY AND seq=$seq", _sessionId, ("$seq", 0));
        using var part = Query(connection, "SELECT data FROM session_part WHERE session_id=$id COLLATE BINARY AND message_id=$message COLLATE BINARY AND ordinal=$ordinal", _sessionId, ("$ordinal", 0));
        var of = part.Parameters.Add("$message", SqliteType.Text);
        var same = new List<(FoundRow Row, FoundPart? Part, ulong Hash)>();
        var more = false;
        for (var i = 0; i < known.Count; i++)
        {
            var (row, told) = (rows[i], known[i]);
            if (told.Mark == row.Mark) { if (IsRead(row.Type) && !told.Over && !(all && told.Checked)) same.Add((row, null, told.Hash)); }
            else if (Fits(row, IsRead(row.Type))) Load(row, null);
            for (var at = 0; at < row.Parts.Count; at++)
            {
                var (one, was) = (row.Parts[at], at < told.Parts.Count ? told.Parts[at] : null);
                if (was?.Mark == one.Mark) { if (!was.Over && !(all && was.Checked)) same.Add((row, one, was.Hash)); }
                else if (Fits(one, read: true)) Load(row, one);
                else if (was is null) row.Parts.RemoveRange(at, row.Parts.Count - at);
            }
        }
        if (all && !more) foreach (var (row, one, hash) in same)
        {
            if (!Fits(one is null ? row : one, read: true)) break;
            Compare(row, one, hash);
        }
        if (more)
        {
            rows.RemoveRange(known.Count, rows.Count - known.Count);
            return true;
        }
        for (var i = known.Count; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!Fits(row, IsRead(row.Type))) { rows.RemoveRange(i, rows.Count - i); return true; }
            Load(row, null);
            for (var at = 0; at < row.Parts.Count; at++)
            {
                if (Fits(row.Parts[at], read: true)) { Load(row, row.Parts[at]); continue; }
                row.Parts.RemoveRange(at, row.Parts.Count - at);
                rows.RemoveRange(i + 1, rows.Count - i - 1);
                return true;
            }
        }
        if (all) return false;
        var compared = 0L;
        for (var i = 0; i < same.Count; i++)
        {
            var (row, one, hash) = same[_compared % same.Count];
            var length = (one is null ? row.Mark : one.Mark).Length;
            if (compared > 0 && compared + length > _options.VerifyBytes || _taken > 0 && _taken + length > _options.LookBytes) break;
            (compared, _taken) = (compared + length, _taken + length);
            _compared = (_compared + 1) % same.Count;
            Compare(row, one, hash);
        }
        // What was not compared is no more to read at once: its turn comes.
        return false;

        bool Fits(Item item, bool read)
        {
            item.Over = item.Mark.Length > _options.RecordBytes;
            if (!read || item.Over) return true;
            if (_taken > 0 && _taken + item.Mark.Length > _options.LookBytes) { more = true; return false; }
            _taken += item.Mark.Length;
            return true;
        }

        void Load(FoundRow row, FoundPart? one)
        {
            Item item = one is null ? row : one;
            (item.Changed, item.Checked) = (true, all);
            if (item.Over || one is null && !IsRead(row.Type)) return;
            Fetch(row, one);
            Count(row, one);
        }

        void Compare(FoundRow row, FoundPart? one, ulong hash)
        {
            Item item = one is null ? row : one;
            Fetch(row, one);
            (item.Changed, item.Checked) = (item.Hash != hash, all);
            // As it was told.
            if (!item.Changed) item.Data = null;
            else Count(row, one);
        }

        void Fetch(FoundRow row, FoundPart? one)
        {
            stop.ThrowIfCancellationRequested();
            if (one is null) message.Parameters["$seq"].Value = row.Seq;
            else (of.Value, part.Parameters["$ordinal"].Value) = (row.Id, one.Ordinal);
            Item item = one is null ? row : one;
            item.Data = (one is null ? message : part).ExecuteScalar() as string ?? "";
            item.Hash = LiveBounds.MarkOf(item.Data);
        }

        // A message with more blocks of its own than are followed at all is one too long.
        void Count(FoundRow row, FoundPart? one)
        {
            if (one is not null || row.Type != "assistant" || row.Parts.Count > 0) return;
            using var document = Parsed(row.Data);
            if (document is null || LiveJson.Property(document.RootElement, "content") is not { ValueKind: JsonValueKind.Array } content) return;
            row.Blocks = content.GetArrayLength();
            if (row.Blocks > _options.MostParts) (row.Over, row.Data, row.Blocks) = (true, null, 0);
        }
    }

    /// <summary>Whether a row's data says something that is told.</summary>
    private static bool IsRead(string type) => type is "user" or "assistant" or "synthetic" or "compaction" or "idle";

    // ---- telling ----

    private void Forget()
    {
        _rows.Clear();
        (_before, _turn, _model, _open, _input, _output) = (0, null, null, false, 0, 0);
    }

    private void Tell(Found found, List<LiveChange> changes)
    {
        if (found.Departs is { } reason)
        {
            Forget();
            changes.Add(new(null, null, new SourceReset(reason)));
        }
        _file = found.File;
        if (_rows.Count == 0) (_before, _startsLate) = (found.Before, found.StartsLate);
        for (var i = 0; i < found.Rows.Count; i++)
        {
            var now = found.Rows[i];
            var isNew = i >= _rows.Count;
            if (isNew) _rows.Add(new Row(now.Id, now.Type, now.Seq));
            if (now.Changed || now.Parts.Exists(part => part.Changed)) Tell(_rows[i], now, isNew, new(changes, now.Created > 0 ? SqliteHistory.FromUnixMilliseconds(now.Created) : null));
            _rows[i].Checked |= now.Checked;
            for (var at = 0; at < now.Parts.Count; at++) _rows[i].Parts[at].Checked |= now.Parts[at].Checked;
        }
        if (_rows.Count <= Window) return;
        var gone = _rows.Count - Window;
        foreach (var row in _rows.Take(gone)) Settle(row, calls: true, new(changes, null));
        _rows.RemoveRange(0, gone);
        _before = Math.Min(_before + gone, _options.MostRows);
    }

    private readonly record struct Writer(List<LiveChange> Changes, DateTimeOffset? At)
    {
        public void Say(string? turn, LivePayload payload) => Changes.Add(new(turn, At, payload));

        /// <summary>A block that is written whole; said again, it takes the place of what it was.</summary>
        public void Whole(string? turn, string id, BlockKind kind, string text, bool? isError = null) => Say(turn, new BlockChanged(id, kind, BlockChange.Finish, text, IsError: isError));
    }

    private void Tell(Row row, FoundRow now, bool isNew, Writer to)
    {
        if (now.Changed) (row.Mark, row.Hash, row.Over) = (now.Mark, now.Hash, now.Over);
        // One that is no JSON says nothing, and is taken again only once it was changed.
        using var document = Parsed(now.Data);
        var data = document?.RootElement ?? default;
        switch (row.Type)
        {
            case "user": User(row, data, isNew, to); break;
            case "assistant": Assistant(row, now, data, isNew, to); break;
            // Put in for the model by OpenCode or a plugin. If it is to answer, its answer begins the turn.
            case "synthetic" when Words(row.Type, data) is { } note:
                if (!row.Said) row.Turn = _open ? _turn : null;
                row.Said = true;
                to.Whole(row.Turn, "note:" + row.Id, BlockKind.Activity, note);
                break;
            case "compaction" when !row.Done && LiveJson.Text(data, "status") == "completed":
                row.Done = true;
                to.Whole(_open ? _turn : null, "note:" + row.Id, BlockKind.Notice, "Conversation compacted");
                break;
            case "idle" when isNew: Idle(row, data, to); break;
        }
        // After the turn it may begin.
        if (now is { Changed: true, Over: true } && IsRead(row.Type)) TooLong("oversize:" + row.Id, now.Mark.Length, row.Turn, to);
    }

    private static void TooLong(string id, long length, string? turn, Writer to) => to.Whole(turn, id, BlockKind.Notice, $"A record of {length / 1048576.0:N1} MiB is not shown.");

    private static JsonDocument? Parsed(string? data)
    {
        if (data is not { Length: > 0 }) return null;
        try { return JsonDocument.Parse(data); }
        catch (JsonException) { return null; }
    }

    private static string? Said(JsonElement data, string name) => LiveJson.Text(data, name) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    /// <summary>What a row in the user's place says, theirs or not; null for nothing.</summary>
    private static string? Words(string type, JsonElement data) => type == "synthetic" ? Said(data, "description") ?? Said(data, "text")
        : Said(data, "text") ?? (LiveJson.Items(LiveJson.Property(data, "files")).Any() ? "[File]" : null);

    private void Begin(Row row, string? model, Writer to)
    {
        (_turn, _model, _open, _input, _output) = (LiveBounds.Id("turn:" + row.Id), model, true, 0, 0);
        to.Say(_turn, new TurnStarted(model));
    }

    private void End(TurnOutcome outcome, string? reason, Writer to)
    {
        if (!_open) return;
        // A call with no result written has none to come, and nothing says how it went.
        foreach (var row in _rows) if (row.Turn == _turn) Settle(row, calls: true, to);
        to.Say(_turn, new TurnEnded(outcome, reason, ApprovalRejected: false));
        _open = false;
    }

    /// <summary>Ends the blocks of a message that no more is written to; its tools' calls only with <paramref name="calls"/>, as a tool may still run.</summary>
    private static void Settle(Row row, bool calls, Writer to)
    {
        foreach (var part in row.Parts) Settle(row, part, calls, to);
        foreach (var part in row.Content) Settle(row, part, calls, to);
    }

    private static void Settle(Row row, Part part, bool calls, Writer to)
    {
        if (!part.Begun || part.Finished || part.Kind == BlockKind.ToolCall && !calls) return;
        part.Finished = true;
        to.Say(row.Turn, new BlockChanged(part.Id, part.Kind, BlockChange.Finish, null, part.Tool, part.Call));
    }

    private void User(Row row, JsonElement data, bool isNew, Writer to)
    {
        if (isNew)
        {
            // The turn before is over, and nothing written says how.
            End(TurnOutcome.Unknown, null, to);
            Begin(row, null, to);
            row.Turn = _turn;
        }
        if (Words(row.Type, data) is not { } said) return;
        row.Said = true;
        to.Whole(row.Turn, "user:" + row.Id, BlockKind.UserText, said);
    }

    private void Idle(Row row, JsonElement data, Writer to)
    {
        if (!_open) return;
        var (outcome, error) = (LiveJson.Text(data, "outcome"), LiveJson.Property(data, "error"));
        if (outcome == "failed" && (Said(error, "message") ?? Said(error, "type")) is { } notice) to.Whole(_turn, "note:" + row.Id, BlockKind.Notice, notice, isError: true);
        End(outcome switch
        {
            "succeeded" => TurnOutcome.Completed,
            "interrupted" => TurnOutcome.Interrupted,
            "failed" => TurnOutcome.Failed,
            _ => TurnOutcome.Unknown
        }, LiveJson.Text(error, "type") ?? outcome, to);
    }

    private void Assistant(Row row, FoundRow now, JsonElement data, bool isNew, Writer to)
    {
        var named = LiveJson.Property(data, "model");
        var model = LiveJson.Name(named, "id") ?? LiveJson.Name(named, "modelID");
        if (isNew)
        {
            if (!_open) Begin(row, model, to);
            row.Turn = _turn;
        }
        if (model is not null && model != _model && row.Turn == _turn) { _model = model; to.Say(_turn, new TurnStarted(model)); }
        if (now.Changed && data.ValueKind == JsonValueKind.Object)
            row.Done = LiveJson.Text(data, "finish") is not null || LiveJson.Whole(LiveJson.Property(data, "time"), "completed") is not null || LiveJson.Property(data, "error").ValueKind == JsonValueKind.Object;

        for (var i = 0; i < now.Parts.Count; i++)
        {
            var found = now.Parts[i];
            if (i >= row.Parts.Count) row.Parts.Add(new Part(PartId(row, "/" + found.Ordinal.ToString(CultureInfo.InvariantCulture)), found.Ordinal, found.Type));
            if (!found.Changed) continue;
            var part = row.Parts[i];
            (part.Mark, part.Hash, part.Over) = (found.Mark, found.Hash, found.Over);
            if (found.Over) { TooLong("oversize:" + part.Id, found.Mark.Length, row.Turn, to); continue; }
            using var document = Parsed(found.Data);
            if (document is not null) Tell(row, part, document.RootElement, to);
        }
        // Before OpenCode 2.5 the message holds its blocks itself.
        if (now.Parts.Count == 0 && now.Changed)
        {
            var at = 0;
            foreach (var block in LiveJson.Items(LiveJson.Property(data, "content")))
            {
                if (at >= row.Content.Count) row.Content.Add(new Part(PartId(row, "#" + at.ToString(CultureInfo.InvariantCulture)), at, LiveJson.Text(block, "type") ?? ""));
                Tell(row, row.Content[at++], block, to);
            }
        }
        // What another part follows is written to its end.
        foreach (var parts in new[] { row.Parts, row.Content })
            for (var i = 0; i < parts.Count - (row.Done ? 0 : 1); i++) Settle(row, parts[i], calls: false, to);
        if (now.Changed) Usage(row, LiveJson.Property(data, "tokens"), to);

        static string PartId(Row row, string place) => LiveBounds.Id("part:" + row.Id + place);
    }

    private static void Tell(Row row, Part part, JsonElement data, Writer to)
    {
        switch (part.Type)
        {
            case "text": Write(row, part, BlockKind.AssistantText, LiveJson.Text(data, "text"), to); break;
            case "reasoning":
                Write(row, part, BlockKind.Thinking, LiveJson.Text(data, "text"), to);
                if (LiveJson.Whole(LiveJson.Property(data, "time"), "completed") is not null) Settle(row, part, calls: false, to);
                break;
            case "tool": Tool(row, part, data, to); break;
        }
    }

    /// <summary>Tells a text as far as it is not told: what was added at its end, or all of it when it does not go on from what it was.</summary>
    private static void Write(Row row, Part part, BlockKind kind, string? text, Writer to)
    {
        text ??= "";
        var mark = LiveBounds.MarkOf(text);
        if (part.Begun ? part.Text == mark : text.Length == 0) return;
        // What is added to a block that is done is not taken.
        var goesOn = part is { Begun: true, Finished: false } && text.Length > part.Length && LiveBounds.MarkOf(text[..part.Length]) == part.Text;
        var change = !part.Begun ? BlockChange.Start : goesOn ? BlockChange.Append : BlockChange.Replace;
        to.Say(row.Turn, new BlockChanged(part.Id, kind, change, goesOn ? text[part.Length..] : text));
        (part.Kind, part.Begun, part.Length, part.Text) = (kind, true, text.Length, mark);
    }

    /// <summary>Whether a tool's call has come to its end.</summary>
    private static bool IsAnswered(JsonElement data) => LiveJson.Text(LiveJson.Property(data, "state"), "status") is "completed" or "error";

    private static void Tool(Row row, Part part, JsonElement data, Writer to)
    {
        var state = LiveJson.Property(data, "state");
        var given = LiveJson.Property(state, "input");
        // Not whole JSON yet while the model writes it.
        var input = LiveJson.Raw(given) ?? LiveJson.Text(given);
        var (name, mark) = (LiveJson.Name(data, "name"), LiveBounds.MarkOf(input));
        // With the message's id: not every provider's ids for its calls are its session's alone.
        part.Call ??= LiveBounds.Id(row.Id + "/" + (LiveJson.Text(data, "id") ?? part.Ordinal.ToString(CultureInfo.InvariantCulture)));
        if (!part.Begun || part.Text != mark || name is not null && name != part.Tool)
            to.Say(row.Turn, new BlockChanged(part.Id, BlockKind.ToolCall, part.Begun ? BlockChange.Replace : BlockChange.Start, input, name, part.Call));
        (part.Kind, part.Begun, part.Text, part.Tool) = (BlockKind.ToolCall, true, mark, name ?? part.Tool);

        if (!IsAnswered(data)) return;
        var failed = LiveJson.Text(state, "status") == "error";
        var gave = LiveJson.Words(LiveJson.Property(state, "content"));
        if (failed && Said(LiveJson.Property(state, "error"), "message") is { } wrong) gave = gave.Length > 0 ? wrong + "\n" + gave : wrong;
        var result = LiveBounds.MarkOf(gave);
        if (part.Answered && part.Result == result) return;
        if (!part.Answered) to.Say(row.Turn, new BlockChanged(part.Id, BlockKind.ToolCall, BlockChange.Finish, null, part.Tool, part.Call, failed));
        // OpenCode takes the output of old calls out again: what is left is told then.
        to.Say(row.Turn, new BlockChanged("result:" + part.Id, BlockKind.ToolResult, BlockChange.Finish, gave, null, part.Call, failed));
        (part.Finished, part.Answered, part.Result) = (true, true, result);
    }

    /// <summary>The turn's tokens, and those the last message leaves in the context window, as <see cref="Limits.OpenCodeContext"/> counts them.</summary>
    private void Usage(Row row, JsonElement tokens, Writer to)
    {
        if (tokens.ValueKind != JsonValueKind.Object || row.Turn != _turn) return;
        var cache = LiveJson.Property(tokens, "cache");
        var input = (LiveJson.Whole(tokens, "input") ?? 0) + (LiveJson.Whole(cache, "read") ?? 0) + (LiveJson.Whole(cache, "write") ?? 0);
        var output = (LiveJson.Whole(tokens, "output") ?? 0) + (LiveJson.Whole(tokens, "reasoning") ?? 0);
        // None are written of a message that was cut off, which says nothing of the window.
        if (input + output == 0 || (input, output) == (row.Input, row.Output)) return;
        (_input, _output) = (_input + input - row.Input, _output + output - row.Output);
        (row.Input, row.Output) = (input, output);
        to.Say(_turn, new UsageChanged(UsageScope.Turn, IsDelta: false, _input, _output, null, null, null, null));
        to.Say(_turn, new UsageChanged(UsageScope.ContextWindow, IsDelta: false, null, null, input + output, null, null, null));
    }

    // ---- requests ----

    /// <summary>
    /// The newest requests of the user's in a top-level session, oldest first: the rows OpenCode keeps under that session's id as the user's, and no other. Empty when
    /// there are none, or they cannot be read. One that is no JSON is left out.
    /// </summary>
    internal static IReadOnlyList<TranscriptMessage> Prompts(string home, string sessionId, CancellationToken stop = default)
    {
        var (database, most) = (Path.Combine(home, OpenCodeHistoryReader.DatabaseName), new OpenCodeLiveOptions());
        if (!OpenCodeSessionIds.IsValid(sessionId) || !File.Exists(database)) return [];
        try { return SqliteUntouched.Read(database, (connection, _) => Asked(connection), stop); }
        catch (Exception exception) when (SqliteHistory.IsReadFailure(exception)) { return []; }

        List<TranscriptMessage> Asked(SqliteConnection connection)
        {
            _ = RequireSchema(connection);
            var prompts = new List<TranscriptMessage>();
            if (!Holds(connection, sessionId)) return prompts;
            using var query = Query(connection, """
                SELECT time_created,data,octet_length(data) FROM session_message
                WHERE session_id=$id COLLATE BINARY AND type='user' COLLATE BINARY AND octet_length(data)<=$most ORDER BY seq DESC LIMIT $rows
                """, sessionId, ("$most", most.RecordBytes), ("$rows", TranscriptTail.SessionRows));
            using var reader = query.ExecuteReader();
            for (var left = (long)most.LookBytes; reader.Read() && (left -= Whole(reader, 2)) >= 0;)
            {
                stop.ThrowIfCancellationRequested();
                using var document = Parsed(reader.IsDBNull(1) ? null : reader.GetString(1));
                if (document is not { RootElement.ValueKind: JsonValueKind.Object }) continue;
                var created = Whole(reader, 0);
                prompts.Add(new("user", LiveJson.Text(document.RootElement, "text") ?? "", created > 0 ? SqliteHistory.FromUnixMilliseconds(created) : null, null));
            }
            prompts.Reverse();
            return prompts;
        }
    }

    public ValueTask DisposeAsync()
    {
        // Not disposed itself: a read under way still looks at it. That one closes the database by itself.
        _disposed.Cancel();
        return ValueTask.CompletedTask;
    }
}
