using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Teams;

namespace Sic.Core.Sessions;

/// <summary>How often a session was compacted, by its agent's own records.</summary>
/// <param name="Supported">Whether the agent writes its compactions down. Without that nothing is known, and the count says nothing.</param>
public sealed record CompactionReading(int Count, bool Supported)
{
    /// <summary>Of an agent that records none, such as Grok.</summary>
    public static readonly CompactionReading Unsupported = new(0, Supported: false);
}

/// <summary>What a pane's header says of its session's compactions.</summary>
public static class CompactionFormat
{
    /// <summary>From this many on the count is shown as a warning: what was said early on is by then a summary of summaries.</summary>
    public const int WarningThreshold = 3;

    public static bool IsWarning(int count) => count >= WarningThreshold;

    public static string Tooltip(int count) => Times(count) + (IsWarning(count) ? "\nEarly details may be lost. A fresh session may help." : "");

    public static string AccessibleName(int count) => Times(count) + (IsWarning(count) ? ", a fresh session may help" : "");

    private static string Times(int count) => "Context compacted " + (count == 1 ? "once" : count.ToString(CultureInfo.InvariantCulture) + " times");
}

/// <summary>
/// Counts the compactions of sessions on this machine from what their agents write: a boundary record in Claude Code's transcript, a burst of
/// records in Codex's rollout, a checkpoint in Antigravity's transcript, a message in OpenCode's database. Grok records none.
/// A transcript is read once from its beginning, however long it is, and after that only what was added to it: a cursor for each session keeps the
/// count and where the last whole line ended, and begins again when the file was cut short, replaced or written anew in its place. For any thread.
/// </summary>
public sealed class CompactionTracker
{
    /// <summary>The most sessions whose place is kept; the one not asked for the longest goes first, and is read from its beginning when it is asked for again.</summary>
    internal const int MostKept = 256;
    /// <summary>How much of a file's beginning, and of what was last read of it, tells it from another in its place.</summary>
    internal const int HeadBytes = 512, TailBytes = 512;
    /// <summary>The most of Antigravity's checkpoints that are known again by their numbers; the lowest goes first. Far more than a conversation has.</summary>
    internal const int MostSteps = 4096;
    private const int ChunkBytes = 256 * 1024;
    /// <summary>The longest line that is held; a longer one is passed over.</summary>
    private const int MostLine = 64 * 1024 * 1024;

    private readonly Dictionary<(string Tool, string Home, string Session), Cursor> _cursors = [];
    private long _asked;

    /// <summary>How many sessions' places are kept, for tests.</summary>
    internal int Kept { get { lock (_cursors) return _cursors.Count; } }
    /// <summary>How many bytes of transcripts were read past what the cursors had, for tests.</summary>
    internal long BytesRead => Interlocked.Read(ref _bytesRead);
    private long _bytesRead;
    /// <summary>A test's own files; the system's when null.</summary>
    internal IPlainFiles? Files { get; init; }

    /// <summary>
    /// The session's count now; zero for one that has written nothing yet. Null when its history is there and could not be read this time, which says
    /// nothing: what was known stands.
    /// </summary>
    /// <param name="known">Where the catalog has the session's transcript; asked only when its place is not known here.</param>
    /// <exception cref="OperationCanceledException"><paramref name="stop"/> was cancelled. What was counted by then is kept, and the next read goes on from there.</exception>
    public CompactionReading? Read(AgentDefinition agent, string sessionId, Func<string?>? known = null, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var (tool, home) = (agent.ToolId, agent.HistoryDirectory);
        // An agent without a history home has nothing to be looked for: what is named from there would be looked for in the folder SicTerm runs in.
        if (agent.Host is not null || tool is not ("claude" or "codex" or "agy" or "opencode") || !AgentLaunchBuilder.IsExactSessionId(tool, sessionId) || !WindowsFolders.CanProbe(home))
            return CompactionReading.Unsupported;
        try { return tool == "opencode" ? OpenCode(home, sessionId, stop) : Transcript(tool, home, sessionId, known, stop); }
        catch (Exception exception) when (SqliteHistory.IsReadFailure(exception)) { return null; }
    }

    // ---- OpenCode's database ----

    private static CompactionReading OpenCode(string home, string session, CancellationToken stop)
    {
        using var connection = AgentFiles.OpenDatabase(Path.Combine(home, OpenCodeHistoryReader.DatabaseName), stop);
        if (connection is null) return new(0, Supported: true);
        try
        {
            // A view or a virtual table of that name is not what OpenCode wrote, and a crafted one can go on for ever.
            if (SqliteHistory.KindOf(connection, "session_message") != "table" || !new[] { "session_id", "type", "data" }.All(SqliteHistory.Columns(connection, "session_message").Contains))
                return CompactionReading.Unsupported;
            using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT COUNT(*) FROM session_message WHERE session_id=$id COLLATE BINARY AND type='compaction' COLLATE BINARY
                  AND CASE WHEN json_valid(data) THEN json_extract(data,'$.status')='completed' ELSE 0 END
                """;
            query.Parameters.AddWithValue("$id", session);
            return new(Convert.ToInt32(query.ExecuteScalar(), CultureInfo.InvariantCulture), Supported: true);
        }
        // A query that was stopped ends with an error of SQLite's.
        catch (SqliteException) when (stop.IsCancellationRequested) { throw new OperationCanceledException(stop); }
    }

    // ---- the transcripts ----

    private CompactionReading? Transcript(string tool, string home, string session, Func<string?>? known, CancellationToken stop)
    {
        var cursor = CursorOf((tool, home, session));
        lock (cursor)
        {
            // Looked at each time, so that a file that a link has taken the place of is not followed.
            if (Find(tool, home, session, cursor.Path ?? known?.Invoke(), stop) is not { } path)
            {
                if (cursor.Path is { } before && File.Exists(before)) return null;
                cursor.Path = null;
                cursor.Reset();
                return new(0, Supported: true);
            }
            if (!LocalPaths.Comparer.Equals(cursor.Path, path)) cursor.Reset();
            cursor.Path = path;
            using var stream = Open(tool, home, session, path);
            Scan(cursor, stream, tool, session, stop);
            return new(cursor.Count, Supported: true);
        }
    }

    private Cursor CursorOf((string, string, string) key)
    {
        lock (_cursors)
        {
            if (!_cursors.TryGetValue(key, out var cursor))
            {
                if (_cursors.Count >= MostKept) _cursors.Remove(_cursors.MinBy(item => item.Value.Asked).Key);
                _cursors[key] = cursor = new();
            }
            cursor.Asked = ++_asked;
            return cursor;
        }
    }

    /// <summary>The session's transcript, reached by no link; null when there is none, or it cannot be told.</summary>
    private string? Find(string tool, string home, string session, string? known, CancellationToken stop) => tool switch
    {
        "claude" => (TranscriptTail.ClaudeTranscript(home, session, known) ?? TranscriptTail.ClaudeTranscript(home, session, TranscriptTail.FindClaudeSession(home, session)))?.Path,
        "codex" => TranscriptTail.CodexOfSession(home, session, known, Files, stop) ?? (known is null ? null : TranscriptTail.CodexOfSession(home, session, null, Files, stop)),
        // Only its place says whose it is, which is asked of the file once it is open.
        _ => TranscriptTail.AgyTranscript(home, session) is var path && File.Exists(path) ? path : null
    };

    private Stream Open(string tool, string home, string session, string path)
    {
        if (tool != "agy") return AgentFiles.OpenOwn(path, Files);
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        try { TranscriptTail.CheckAgyTranscript(file, home, session); }
        catch { file.Dispose(); throw; }
        return file;
    }

    /// <summary>Counts what was added since the last look, whole lines alone: one still being written is read when it has its end.</summary>
    private void Scan(Cursor cursor, Stream stream, string tool, string session, CancellationToken stop)
    {
        // Asked for before anything is read: what is written meanwhile has a later time or a greater length at the next look.
        var length = stream.Length;
        var file = stream as FileStream;
        // Elsewhere the time may be that of the last change, and the bytes and the last write alone tell the file.
        var created = OperatingSystem.IsWindows() && file is not null ? File.GetCreationTimeUtc(file.SafeFileHandle).Ticks : 0;
        var written = file is not null ? File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks : 0;
        if (!Stands(cursor, stream, length, created, written)) cursor.Reset();
        (cursor.CreatedTicks, cursor.WrittenTicks, cursor.Length) = (created, written, length);
        if (cursor.Head512.Length < HeadBytes && cursor.Head512.Length < length) cursor.Head512 = Bytes(stream, 0, (int)Math.Min(HeadBytes, length));
        if (length <= cursor.Offset) return;

        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(ChunkBytes, length - cursor.Offset));
        try
        {
            // Where the buffer's first byte is in the file, and how many it holds; while a line that is too long is passed over, it holds none of it.
            var (at, held, skipping) = (cursor.Offset, 0, false);
            stream.Position = at;
            while (at + held < length)
            {
                stop.ThrowIfCancellationRequested();
                if (held == buffer.Length)
                {
                    if (held >= MostLine) { (at, held, skipping) = (at + held, 0, true); continue; }
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, held).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                var read = stream.Read(buffer, held, (int)Math.Min(buffer.Length - held, length - at - held));
                // Cut short meanwhile: the next look finds that.
                if (read == 0) break;
                Interlocked.Add(ref _bytesRead, read);
                var (from, search) = (0, held);
                held += read;
                while (buffer.AsSpan(search, held - search).IndexOf((byte)'\n') is >= 0 and var found)
                {
                    var end = search + found;
                    if (!skipping) Take(cursor, tool, session, buffer.AsMemory(from, end - from));
                    skipping = false;
                    from = search = end + 1;
                    cursor.Offset = at + from;
                }
                if (skipping) from = held;
                buffer.AsSpan(from, held - from).CopyTo(buffer);
                (at, held) = (at + from, held - from);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // Of a read that was cancelled too, which is gone on with from there.
            var tail = (int)Math.Min(TailBytes, cursor.Offset);
            cursor.Tail512 = Bytes(stream, cursor.Offset - tail, tail);
        }
    }

    /// <summary>
    /// Whether the file is the one the cursor is of, with what was read still there: its beginning, and the last of what was read. One written to since
    /// that is no longer than it was had nothing added, but was written anew, which those bytes need not show.
    /// </summary>
    private static bool Stands(Cursor cursor, Stream stream, long length, long created, long written)
    {
        if (cursor.Head512.Length == 0) return cursor.Offset == 0;
        if (length < cursor.Offset || length < cursor.Head512.Length || created != cursor.CreatedTicks) return false;
        if (length <= cursor.Length && written != cursor.WrittenTicks) return false;
        return Bytes(stream, 0, cursor.Head512.Length).AsSpan().SequenceEqual(cursor.Head512)
            && Bytes(stream, cursor.Offset - cursor.Tail512.Length, cursor.Tail512.Length).AsSpan().SequenceEqual(cursor.Tail512);
    }

    private static byte[] Bytes(Stream stream, long from, int count)
    {
        var bytes = new byte[count];
        stream.Position = from;
        var read = stream.ReadAtLeast(bytes, count, throwOnEndOfStream: false);
        return read == count ? bytes : bytes[..read];
    }

    // ---- a line ----

    private static void Take(Cursor cursor, string tool, string session, ReadOnlyMemory<byte> line)
    {
        // Looked for in the bytes first: hardly any line is one of these, and some are megabytes long.
        var bytes = line.Span;
        var wanted = tool switch
        {
            "claude" => bytes.IndexOf("\"compact_boundary\""u8) >= 0,
            "agy" => bytes.IndexOf("\"CHECKPOINT\""u8) >= 0,
            // Within a burst every line is looked at, for what ends it.
            _ => !cursor.CodexForeign && (cursor.CodexInBurst || !cursor.CodexNamed && bytes.IndexOf("\"session_meta\""u8) >= 0 || bytes.IndexOf("ompact"u8) >= 0
                && (bytes.IndexOf("\"compacted\""u8) >= 0 || bytes.IndexOf("\"context_compacted\""u8) >= 0 || bytes.IndexOf("\"ContextCompaction\""u8) >= 0))
        };
        if (!wanted) return;
        try
        {
            using var document = JsonDocument.Parse(line);
            var record = document.RootElement;
            switch (tool)
            {
                case "claude": Claude(cursor, record, session); break;
                case "agy": Agy(cursor, record); break;
                default: Codex(cursor, record, session); break;
            }
        }
        // No record, or one with words that are no text.
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { }
    }

    /// <summary>
    /// Claude Code notes each compaction with one boundary; the summary after it is the same one's. A microcompaction only drops old tool output, and
    /// a sub-agent's (<c>isSidechain</c>) is not the session's.
    /// </summary>
    private static void Claude(Cursor cursor, JsonElement record, string session)
    {
        if (Text(record, "type") != "system" || Text(record, "subtype") != "compact_boundary" || Property(record, "isSidechain").ValueKind == JsonValueKind.True) return;
        if (IsOther(Text(record, "sessionId"), session)) return;
        cursor.Count++;
    }

    /// <summary>
    /// Codex writes several records for one compaction, with its settings and usage among them: <c>compacted</c>, and an event that says the same. They count as
    /// one until something is said or run again, or the turn is over or another begins, which may be at a later look.
    /// </summary>
    private static void Codex(Cursor cursor, JsonElement record, string session)
    {
        var (type, payload) = (Text(record, "type"), Property(record, "payload"));
        if (type == "session_meta")
        {
            // The first names the session the file is of; a later one comes with a history taken over.
            if (cursor.CodexNamed || (Text(payload, "id") ?? Text(payload, "session_id")) is not { } id) return;
            (cursor.CodexNamed, cursor.CodexForeign) = (true, IsOther(id, session));
            return;
        }
        if (IsOther(Text(payload, "thread_id"), session)) return;
        var kind = Text(payload, "type");
        var item = type == "event_msg" && kind == "item_completed" ? Text(Property(payload, "item"), "type") : null;
        if (type == "compacted" || type == "event_msg" && (kind == "context_compacted" || item == "ContextCompaction"))
        {
            if (!cursor.CodexInBurst) cursor.Count++;
            cursor.CodexInBurst = true;
        }
        else if (type == "response_item" ? kind is not (null or "compaction" or "context_compaction" or "ghost_snapshot") : type == "event_msg" && (kind is "user_message" or "agent_message" or "task_started" or "task_complete" || item is not null))
            cursor.CodexInBurst = false;
    }

    /// <summary>Antigravity's step that sums the conversation up. A step may be written again, as it changes or after later ones, and is the same one by its number.</summary>
    private static void Agy(Cursor cursor, JsonElement record)
    {
        if (Text(record, "source") != "SYSTEM" || Text(record, "type") != "CHECKPOINT" || Property(record, "status").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && Text(record, "status") != "DONE") return;
        if (Property(record, "step_index") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var step))
        {
            if (!cursor.AgySteps.Add(step)) return;
            if (cursor.AgySteps.Count > MostSteps) cursor.AgySteps.Remove(cursor.AgySteps.Min);
        }
        cursor.Count++;
    }

    private static bool IsOther(string? named, string session) => named is not null && !string.Equals(named, session, StringComparison.OrdinalIgnoreCase);

    private static JsonElement Property(JsonElement element, string name) => TranscriptReader.Property(element, name);
    private static string? Text(JsonElement element, string name) => TranscriptReader.Text(element, name);

    /// <summary>What is known of one session's transcript up to <see cref="Offset"/>, the end of its last whole line that was read.</summary>
    private sealed class Cursor
    {
        public string? Path;
        public long Asked;
        public long Offset, CreatedTicks;
        /// <summary>When the file was last written to, and how long it was, as it was last looked at.</summary>
        public long WrittenTicks, Length;
        /// <summary>The file's beginning, and what stands right before <see cref="Offset"/>.</summary>
        public byte[] Head512 = [], Tail512 = [];
        public int Count;
        /// <summary>The last records were of one compaction, and nothing was said or run since.</summary>
        public bool CodexInBurst;
        /// <summary>The file has said whose it is, and that is another session.</summary>
        public bool CodexNamed, CodexForeign;
        /// <summary>The steps of the checkpoints counted, <see cref="MostSteps"/> at the most.</summary>
        public readonly SortedSet<long> AgySteps = [];

        public void Reset()
        {
            (Offset, CreatedTicks, WrittenTicks, Length, Head512, Tail512, Count) = (0, 0, 0, 0, [], [], 0);
            (CodexInBurst, CodexNamed, CodexForeign) = (false, false, false);
            AgySteps.Clear();
        }
    }
}
