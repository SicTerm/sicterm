using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Sic.Core.Sessions;

/// <summary>
/// One turn of a Grok session as its turn record holds it: the user's raw request, the visible reply (the turn's text items, in
/// order; reasoning is never read), the turn's state (1 running, 2 done; none while Grok has not written it), and the model
/// that answered with its reasoning effort, once Grok has recorded the turn's usage. <see cref="Index"/> is the turn's place in the session, from 0.
/// </summary>
public sealed record GrokTurn(int Index, string RecordHash, string? TurnId, string? UserMessageId, string UserText, DateTimeOffset? UserAt,
    string Reply, DateTimeOffset? ReplyAt, int? State, DateTimeOffset? EndedAt, string? Model, string? Effort = null)
{
    /// <summary>The state Grok writes when a turn has ended.</summary>
    public const int Done = 2;

    /// <summary>Whether the turn has ended: its record says so (<see cref="Done"/>) for the turn it names.</summary>
    public bool Complete => State == Done;
}

/// <summary>
/// A Grok session as verified: its identity (folder name, meta.json and the database's manifest agree), the root every turn
/// was read from, its turns, and what meta.json says of it beyond the hash chain, which is shown and never trusted:
/// <see cref="Title"/>, <see cref="Archived"/>, <see cref="Workspace"/> and the times.
/// </summary>
public sealed record GrokSession(string SessionId, string Folder, string Database, string Root, string? Title, bool Archived, string? Workspace,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<GrokTurn> Turns)
{
    /// <summary>The tokens in use and the context window's size, as the root has them; null for one it does not give.</summary>
    public long? UsedTokens { get; init; }
    /// <inheritdoc cref="UsedTokens"/>
    public long? WindowTokens { get; init; }
}

/// <summary>What a read of one Grok session found.</summary>
public enum GrokReadStatus
{
    /// <summary>Read and verified.</summary>
    Ready,
    /// <summary>The session's folder is not there: verified absent.</summary>
    Missing,
    /// <summary>The session's folder is there but has no database: Grok closed before the session's first message, so it holds no turn.</summary>
    Empty,
    /// <summary>Not read this time (a file held, a write under way, a hash or identity that does not match, a format not known): try again later.</summary>
    Unavailable
}

/// <summary>A read of one Grok session: the session when <see cref="GrokReadStatus.Ready"/>, why not when unavailable.</summary>
public sealed record GrokRead(GrokReadStatus Status, GrokSession? Session = null, string? Reason = null)
{
    internal static GrokRead Unavailable(string reason) => new(GrokReadStatus.Unavailable, null, reason);
}

/// <summary>
/// Reads a Grok 2.0.25 session's storage, as recorded December 19, 2026 from real one- and two-turn sessions. A session is a folder
/// <c>agent-host\sessions\&lt;uuid&gt;</c> under the Grok home with a <c>meta.json</c> and a <c>session.sqlite</c>. The database is a
/// content-addressed store: every <c>cursorDiskKV</c> key is <c>agentKv:blob:</c> and the lowercase hex SHA-256 of its value, and
/// its <c>ItemTable</c>'s <c>agentHost:sessionManifest</c> names the current root blob, as meta.json does. The root (protobuf)
/// lists one turn-record blob per turn in field 8, by raw 32-byte hash; a record's one field 1 is the turn: 1 the user message
/// blob (whose field 1 is the raw request, 25 its time), 2 the reply's item blobs (an item's field 1 is visible text, with its
/// own field 1, 2 and 3 the text and its start and end; field 3 is reasoning, never read), 3 the turn's id, 10 the user
/// message's id, 17 the turn's status (1 the turn's id, 2 its state, 4 its end) and 1000 its usage (2 the model, 6 each of its settings, as 1 a name
/// and 2 a value: <c>reasoning_effort</c>). The root's field 5 is the context window (1 the tokens in use, 2 its size; December 28, 2026). Only the
/// blobs the manifest's root reaches are read, each by its key: older roots and half-written replies stay in the table and
/// are never scanned. Every blob read is checked against its hash, so the turns are exactly what the root names.
/// </summary>
public static class GrokSessionDecoder
{
    public const string MetaFile = "meta.json";
    public const string DatabaseFile = "session.sqlite";

    /// <summary>The formats recorded: meta.json's schemaVersion, the manifest's manifestVersion and the database's user_version.</summary>
    internal const int SchemaVersion = 1, ManifestVersion = 1, UserVersion = 1;

    /// <summary>The origin of a session the Grok TUI made itself, the only kind read so far.</summary>
    internal const string NativeOrigin = "host-native";

    /// <summary>
    /// Bounds that a session Grok writes never comes near, each checked before anything of that size is allocated: meta.json's
    /// size, the manifest's, a blob's, the turns, a turn's items, the fields of one message, a turn's request or reply and an id or
    /// model name (in UTF-8 bytes, never fewer than its characters), and the bytes of every blob a read takes together (so a root
    /// that names one large blob many times is refused rather than read over and over).
    /// </summary>
    internal const int MetaLimit = 1024 * 1024, ManifestLimit = 1024 * 1024, BlobLimit = 64 * 1024 * 1024, TurnLimit = 20_000, ItemLimit = 10_000,
        FieldLimit = 1_000_000, TextLimit = 8 * 1024 * 1024, IdLimit = 4096;

    /// <summary>The most bytes of blobs one read takes together: <see cref="SqliteHistory.CopyLimit"/>, the most a copy holds.</summary>
    internal const long ReadLimit = SqliteHistory.CopyLimit;

    private const string BlobPrefix = "agentKv:blob:";

    /// <summary>What meta.json says of a session.</summary>
    internal sealed record Meta(string SessionId, string Root, string Origin, string? Title, bool Archived, IReadOnlyList<string> Workspaces, long? CreatedAtMs, long? UpdatedAtMs);

    /// <summary>
    /// meta.json, read through a handle that lets Grok write it meanwhile and bounded to <see cref="MetaLimit"/>. Throws
    /// <see cref="InvalidDataException"/> for a file that is not the recorded format, so the read is unavailable, never a guess.
    /// </summary>
    /// <param name="files">A test's own files; the system's when null.</param>
    internal static Meta ReadMeta(string folder, Bridges.IPlainFiles? files = null)
    {
        byte[] bytes;
        using (var stream = Limits.AgentFiles.OpenOwn(Path.Combine(folder, MetaFile), files))
        {
            if (stream.Length > MetaLimit) throw new InvalidDataException("meta.json is larger than a Grok session's.");
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("meta.json is not an object.");
        if (Int(root, "schemaVersion") != SchemaVersion) throw new InvalidDataException("meta.json's schemaVersion is not one SicTerm reads.");
        var id = Str(root, "sessionId") ?? throw new InvalidDataException("meta.json names no session.");
        var rootHex = Str(root, "latestRootBlobIdHex");
        if (!IsHash(rootHex)) throw new InvalidDataException("meta.json names no root.");
        var workspaces = root.TryGetProperty("workspacePaths", out var paths) && paths.ValueKind == JsonValueKind.Array
            ? paths.EnumerateArray().Where(path => path.ValueKind == JsonValueKind.String).Select(path => path.GetString()!).ToList()
            : [];
        var archived = root.TryGetProperty("isArchived", out var flag) && flag.ValueKind == JsonValueKind.True;
        return new Meta(id, rootHex!, Str(root, "origin") ?? "", Str(root, "title"), archived, workspaces, Int(root, "createdAtMs"), Int(root, "updatedAtMs"));
    }

    /// <summary>
    /// For a session folder with no database: null when its meta.json proves the session has none yet, the reason it does not
    /// otherwise. Proof is a meta.json of the recorded format (an object, <see cref="SchemaVersion"/>) whose <c>sessionId</c> is
    /// <paramref name="sessionId"/>, the folder's own name, and that names no root (<c>latestRootBlobIdHex</c> absent or null).
    /// A root of any other kind (a hash, malformed text, a number), another id, or a meta.json that cannot be read or parsed is no
    /// proof, and its session is unavailable, never taken for empty. Read as <see cref="ReadMeta"/> reads it, bounded.
    /// </summary>
    /// <param name="files">A test's own files; the system's when null.</param>
    internal static string? NoDatabaseYet(string folder, string sessionId, Bridges.IPlainFiles? files = null)
    {
        byte[] bytes;
        using (var stream = Limits.AgentFiles.OpenOwn(Path.Combine(folder, MetaFile), files))
        {
            if (stream.Length > MetaLimit) return "meta.json is larger than a Grok session's.";
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return "meta.json is not an object.";
        if (Int(root, "schemaVersion") != SchemaVersion) return "meta.json's schemaVersion is not one SicTerm reads.";
        if (!root.TryGetProperty("sessionId", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != sessionId)
            return "meta.json names another session than its folder.";
        if (root.TryGetProperty("latestRootBlobIdHex", out var latest) && latest.ValueKind != JsonValueKind.Null)
            return "meta.json names a root, but the session's database is not there; Grok may be writing it.";
        return null;
    }

    /// <summary>The turns as the database holds them under its manifest's root: what <see cref="ReadDatabase"/> gives.</summary>
    internal sealed record Stored(string SessionId, string Root, IReadOnlyList<GrokTurn> Turns, long? UsedTokens = null, long? WindowTokens = null);

    /// <summary>
    /// Reads the session's turns inside the caller's read transaction: the database's format, its manifest (version, session
    /// and root), the root and every blob it reaches, each checked against its hash. Throws <see cref="InvalidDataException"/>
    /// for anything that does not hold, a blob missing included: Grok commits every blob before the manifest names a root
    /// that reaches it (recorded commit by commit), so a missing one is a copy torn by a write, or damage, never a turn to skip.
    /// </summary>
    internal static Stored ReadDatabase(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        using (var version = connection.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version";
            if (Convert.ToInt64(version.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != UserVersion)
                throw new InvalidDataException("The session database's user_version is not one SicTerm reads.");
        }
        // Real tables only: a view in the place of one could go on for ever.
        if (SqliteHistory.KindOf(connection, "ItemTable") != "table" || SqliteHistory.KindOf(connection, "cursorDiskKV") != "table")
            throw new InvalidDataException("The session database does not hold the tables SicTerm reads.");
        byte[] manifestBytes;
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT length(CAST(value AS BLOB)), CAST(value AS BLOB) FROM ItemTable WHERE key='agentHost:sessionManifest'";
            manifestBytes = Value(query, ManifestLimit) ?? throw new InvalidDataException("The session database has no manifest.");
        }
        string sessionId, rootHex;
        using (var manifest = JsonDocument.Parse(manifestBytes))
        {
            var element = manifest.RootElement;
            if (element.ValueKind != JsonValueKind.Object || Int(element, "manifestVersion") != ManifestVersion) throw new InvalidDataException("The session's manifest is not a version SicTerm reads.");
            sessionId = Str(element, "sessionId") ?? throw new InvalidDataException("The session's manifest names no session.");
            rootHex = Str(element, "latestRootBlobIdHex") is { } hex && IsHash(hex) ? hex : throw new InvalidDataException("The session's manifest names no root.");
        }
        using var blobs = connection.CreateCommand();
        blobs.CommandText = "SELECT length(CAST(value AS BLOB)), CAST(value AS BLOB) FROM cursorDiskKV WHERE key=$key";
        var key = blobs.Parameters.Add("$key", SqliteType.Text);
        long taken = 0;
        byte[] Blob(string hash)
        {
            key.Value = BlobPrefix + hash;
            var value = Value(blobs, BlobLimit, ReadLimit - taken) ?? throw new InvalidDataException("A blob the session's root reaches is missing.");
            taken += value.Length;
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(value)), hash, StringComparison.Ordinal)) throw new InvalidDataException("A blob does not match its hash.");
            return value;
        }
        var root = Proto.Parse(Blob(rootHex));
        var records = root.Where(field => field.Number == 8).ToList();
        if (records.Count > TurnLimit) throw new InvalidDataException("The session has more turns than SicTerm reads.");
        var turns = new List<GrokTurn>(records.Count);
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            turns.Add(Turn(turns.Count, Ref(record), Blob));
        }
        var (used, window) = Context(root);
        return new Stored(sessionId, rootHex, turns, used, window);
    }

    /// <summary>The tokens in use and the window's size in the root. Shown alone, so anything but two counts says nothing, and keeps no session from being read.</summary>
    private static (long? Used, long? Window) Context(List<Proto.Field> root)
    {
        static long? Count(List<Proto.Field> fields, int number) => Proto.Varint(fields, number) is { } count and > 0 and <= long.MaxValue ? (long)count : null;
        try { return Proto.Message(root, 5) is { } context ? (Count(context, 1), Count(context, 2)) : default; }
        catch (InvalidDataException) { return default; }
    }

    /// <summary>The reasoning effort among the settings of a turn's usage; null when there is none, or it cannot be read, as for <see cref="Context"/>.</summary>
    private static string? Effort(List<Proto.Field> usage)
    {
        try
        {
            foreach (var field in usage.Where(field => field is { Number: 6, Wire: Proto.LengthDelimited }))
                if (Proto.Parse(field.Bytes) is var setting && Proto.Text(setting, 1) == "reasoning_effort") return Proto.Text(setting, 2) is { Length: > 0 } effort ? effort : null;
        }
        catch (InvalidDataException) { }
        return null;
    }

    /// <summary>
    /// The one value <paramref name="command"/> selects (its byte length, then its bytes: text as stored, never decoded), or null
    /// when there is no row or it is null. The length SQLite gives is checked first, and a value larger than
    /// <paramref name="limit"/>, or than what is <paramref name="left"/> of the read's whole allowance, throws before the value
    /// is taken out of SQLite.
    /// </summary>
    private static byte[]? Value(SqliteCommand command, long limit, long left = long.MaxValue)
    {
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1)) return null;
        var length = reader.GetInt64(0);
        if (length > limit) throw new InvalidDataException("A value in the session database is larger than a Grok session's.");
        if (length > left) throw new InvalidDataException("The session holds more than SicTerm reads of one session.");
        var value = reader.GetValue(1) switch
        {
            byte[] bytes => bytes,
            string text => Encoding.UTF8.GetBytes(text),
            _ => throw new InvalidDataException("A value in the session database is not text or a blob.")
        };
        if (value.Length != length) throw new InvalidDataException("A value in the session database is not the length SQLite gives for it.");
        return value;
    }

    /// <summary>One turn record, its user message and its reply's items, each read by <paramref name="blob"/>.</summary>
    private static GrokTurn Turn(int index, string recordHash, Func<string, byte[]> blob)
    {
        var bodies = Proto.Parse(blob(recordHash)).Where(field => field.Number == 1).ToList();
        if (bodies.Count != 1 || bodies[0].Wire != Proto.LengthDelimited) throw new InvalidDataException("A turn record does not hold exactly one turn.");
        var turn = Proto.Parse(bodies[0].Bytes);
        var turnId = Proto.Text(turn, 3);
        var userRef = turn.SingleOrDefault(field => field.Number == 1);
        if (userRef.Number != 1) throw new InvalidDataException("A turn names no user message.");
        var user = Proto.Parse(blob(Ref(userRef)));
        var userText = Proto.Text(user, 1, TextLimit) ?? "";
        var userAt = Proto.Varint(user, 25) is { } userMs ? SqliteHistory.FromUnixMilliseconds((long)userMs) : null;
        var items = turn.Where(field => field.Number == 2).ToList();
        if (items.Count > ItemLimit) throw new InvalidDataException("A turn has more items than SicTerm reads.");
        var reply = new List<string>();
        long replyLength = 0;
        DateTimeOffset? replyAt = null;
        foreach (var item in items)
        {
            foreach (var kind in Proto.Parse(blob(Ref(item))))
            {
                // Field 1 is visible text. 3 is reasoning and 2 a tool call (with what the tool read or ran); neither, nor any other
                // kind, is said to the user, so a reply that spans a tool call is its visible text before and after it.
                if (kind.Number != 1 || kind.Wire != Proto.LengthDelimited) continue;
                var text = Proto.Parse(kind.Bytes);
                // The reply's length is checked before each part is decoded, so parts named again and again never add up past it.
                if (Proto.Text(text, 1, TextLimit - replyLength) is { Length: > 0 } said) { reply.Add(said); replyLength += said.Length + 2; }
                if ((Proto.Varint(text, 3) ?? Proto.Varint(text, 2)) is { } ms) replyAt = SqliteHistory.FromUnixMilliseconds((long)ms) ?? replyAt;
            }
        }
        // The status counts only for the turn it names, and only when the turn has an id: a record whose status names another
        // turn, or no turn, or a turn with no id at all, is read as still running.
        int? state = null;
        DateTimeOffset? endedAt = null;
        if (turnId is { Length: > 0 } && Proto.Message(turn, 17) is { } status && Proto.Text(status, 1) == turnId)
        {
            state = Proto.Varint(status, 2) is { } value and <= int.MaxValue ? (int)value : null;
            endedAt = Proto.Varint(status, 4) is { } endMs and > 0 ? SqliteHistory.FromUnixMilliseconds((long)endMs) : null;
        }
        var usage = Proto.Message(turn, 1000);
        var model = usage is null ? null : Proto.Text(usage, 2);
        return new GrokTurn(index, recordHash, turnId, Proto.Text(turn, 10), userText, userAt, string.Join("\n\n", reply), replyAt, state, endedAt,
            model is { Length: > 0 } ? model : null, usage is null ? null : Effort(usage));
    }

    /// <summary>A field that holds a raw 32-byte hash, as lowercase hex.</summary>
    private static string Ref(Proto.Field field)
    {
        if (field.Wire != Proto.LengthDelimited || field.Bytes.Length != 32) throw new InvalidDataException("A reference is not a 32-byte hash.");
        return Convert.ToHexStringLower(field.Bytes.Span);
    }

    /// <summary>Whether <paramref name="text"/> is a blob id: 64 lowercase hex digits.</summary>
    internal static bool IsHash(string? text) => text is { Length: 64 } && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    /// <summary>
    /// The protobuf wire format, without a schema: a message is read as its fields, each with its number, its wire type and its
    /// value (a varint, or the bytes of a length-delimited field). Groups, which Grok never writes, and anything malformed throw.
    /// </summary>
    internal static class Proto
    {
        public const int VarintWire = 0, Fixed64 = 1, LengthDelimited = 2, Fixed32 = 5;

        public readonly record struct Field(int Number, int Wire, ulong Value, ReadOnlyMemory<byte> Bytes);

        public static List<Field> Parse(ReadOnlyMemory<byte> data)
        {
            var fields = new List<Field>();
            var span = data.Span;
            var at = 0;
            while (at < span.Length)
            {
                if (fields.Count >= FieldLimit) throw new InvalidDataException("A protobuf message has more fields than SicTerm reads.");
                var tag = ReadVarint(span, ref at);
                var number = tag >> 3;
                var wire = (int)(tag & 7);
                if (number is 0 or > 536_870_911) throw new InvalidDataException("A protobuf field number is out of range.");
                switch (wire)
                {
                    case VarintWire: fields.Add(new((int)number, wire, ReadVarint(span, ref at), default)); break;
                    case Fixed64:
                        if (at + 8 > span.Length) throw new InvalidDataException("A protobuf field runs past its message.");
                        fields.Add(new((int)number, wire, BitConverter.ToUInt64(span.Slice(at, 8)), default)); at += 8; break;
                    case Fixed32:
                        if (at + 4 > span.Length) throw new InvalidDataException("A protobuf field runs past its message.");
                        fields.Add(new((int)number, wire, BitConverter.ToUInt32(span.Slice(at, 4)), default)); at += 4; break;
                    case LengthDelimited:
                        var length = ReadVarint(span, ref at);
                        if (length > (ulong)(span.Length - at)) throw new InvalidDataException("A protobuf field runs past its message.");
                        fields.Add(new((int)number, wire, length, data.Slice(at, (int)length))); at += (int)length; break;
                    default: throw new InvalidDataException("A protobuf field has a wire type SicTerm does not read.");
                }
            }
            return fields;
        }

        private static ulong ReadVarint(ReadOnlySpan<byte> span, ref int at)
        {
            ulong value = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (at >= span.Length) throw new InvalidDataException("A protobuf varint runs past its message.");
                var b = span[at++];
                // The tenth byte holds the 64th bit alone: anything more is past what a varint holds.
                if (shift == 63 && b > 1) throw new InvalidDataException("A protobuf varint overflows 64 bits.");
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
            }
            throw new InvalidDataException("A protobuf varint is too long.");
        }

        /// <summary>
        /// The last value of field <paramref name="number"/> as UTF-8 text; null when absent or not length-delimited. Text of more
        /// than <paramref name="limit"/> bytes (never fewer characters than bytes) throws before it is decoded.
        /// </summary>
        public static string? Text(List<Field> fields, int number, long limit = IdLimit)
        {
            if (fields.LastOrDefault(field => field.Number == number) is not { Wire: LengthDelimited } field) return null;
            if (field.Bytes.Length > limit) throw new InvalidDataException("A text in the session is longer than SicTerm reads.");
            return Encoding.UTF8.GetString(field.Bytes.Span);
        }

        /// <summary>The last value of varint field <paramref name="number"/>; null when absent.</summary>
        public static ulong? Varint(List<Field> fields, int number) =>
            fields.LastOrDefault(field => field.Number == number) is { Number: > 0, Wire: VarintWire } field ? field.Value : null;

        /// <summary>The last value of field <paramref name="number"/> read as a message; null when absent.</summary>
        public static List<Field>? Message(List<Field> fields, int number) =>
            fields.LastOrDefault(field => field.Number == number) is { Wire: LengthDelimited } field ? Parse(field.Bytes) : null;
    }
}
