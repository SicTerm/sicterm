using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Sic.Core.Sessions;

/// <summary>
/// One turn of a <see cref="GrokSessionFixture"/>: the request, the visible reply (none yet), its state (none while running) and
/// model. With <c>Preamble</c>, the turn says it, calls a tool (a file read whose output is <see cref="GrokSessionFixture.HiddenToolOutput"/>),
/// thinks again, and then replies, in the order Grok records such a turn. For the reader's bounds and checks: <c>ReplyRepeats</c>
/// names the reply's item that many times, <c>PaddingBytes</c> adds a reasoning item of that size named <c>PaddingRepeats</c> times,
/// and <c>WithoutTurnId</c> leaves out the turn's id while its status still says it ended. <c>Effort</c> is among the settings of the turn's
/// usage, as Grok writes them; none are written without it.
/// </summary>
public sealed record GrokFixtureTurn(string User, string? Reply, int? State = GrokTurn.Done, string? Model = "grok-fixture", string? Preamble = null,
    int ReplyRepeats = 1, int PaddingBytes = 0, int PaddingRepeats = 0, bool WithoutTurnId = false, string? Effort = null);

/// <summary>
/// Writes a Grok-shaped session of synthetic turns, in the format <see cref="GrokSessionDecoder"/> reads, for SicTerm's own
/// verification alone (the unit tests and the smoke run): a session folder with meta.json and a WAL-mode session.sqlite whose
/// blobs are keyed by their SHA-256, a root listing one turn record per turn, and a hidden context message no reader may show.
/// Each <see cref="Publish"/> adds blobs and moves the manifest and meta.json to a new root, as Grok does; old roots stay.
/// With <c>holdOpen</c>, the writing connection stays open and never checkpoints, so what is written lives only in the WAL.
/// </summary>
public sealed class GrokSessionFixture : IDisposable
{
    /// <summary>Text in the hidden context message (root field 1) that must never reach a transcript, an import or a reply.</summary>
    public const string HiddenContext = "FIXTURE-HIDDEN-CONTEXT";

    /// <summary>Text in every reasoning item, which is never shown either.</summary>
    public const string HiddenReasoning = "FIXTURE-HIDDEN-REASONING";

    /// <summary>What a tool call read, in a turn with a preamble, which is never shown either.</summary>
    public const string HiddenToolOutput = "FIXTURE-HIDDEN-TOOL-OUTPUT";

    private readonly SqliteConnection? _held;
    private readonly long _start = 1_797_700_000_000;

    public string Folder { get; }
    public string Database { get; }
    public string SessionId { get; }
    public string Root { get; private set; } = "";
    /// <summary>The hash of each turn's record as last published, in order.</summary>
    public IReadOnlyList<string> Records { get; private set; } = [];
    /// <summary>The blob hashes of each turn's user message and items as last published, by turn.</summary>
    public IReadOnlyList<(string User, IReadOnlyList<string> Items)> Parts { get; private set; } = [];

    private GrokSessionFixture(string folder, string sessionId, SqliteConnection? held)
    {
        Folder = folder;
        SessionId = sessionId;
        Database = Path.Combine(folder, GrokSessionDecoder.DatabaseFile);
        _held = held;
    }

    /// <summary>A new session <paramref name="sessionId"/> under <paramref name="grokHome"/>, with <paramref name="turns"/> published.</summary>
    public static GrokSessionFixture Create(string grokHome, string sessionId, IReadOnlyList<GrokFixtureTurn> turns, string? title = null, bool archived = false,
        string? workspace = null, bool holdOpen = false, (long Used, long Window)? context = null)
    {
        var folder = Path.Combine(GrokHistoryReader.SessionsFolder(grokHome), sessionId);
        Directory.CreateDirectory(folder);
        var database = Path.Combine(folder, GrokSessionDecoder.DatabaseFile);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        connection.Open();
        Execute(connection, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; PRAGMA user_version=1; "
            + "CREATE TABLE ItemTable(key TEXT UNIQUE ON CONFLICT REPLACE, value TEXT); CREATE TABLE cursorDiskKV(key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB);");
        var fixture = new GrokSessionFixture(folder, sessionId, holdOpen ? connection : null);
        if (!holdOpen) connection.Dispose();
        fixture.Publish(turns, title, archived, workspace, context);
        return fixture;
    }

    /// <summary>Writes <paramref name="turns"/> as the session's whole state under a new root, then the manifest, then meta.json.</summary>
    public void Publish(IReadOnlyList<GrokFixtureTurn> turns, string? title = null, bool archived = false, string? workspace = null, (long Used, long Window)? context = null)
    {
        Use(connection =>
        {
            var records = new List<string>();
            var parts = new List<(string, IReadOnlyList<string>)>();
            var root = new List<byte>();
            // The model-input chain's hidden context, as Grok's user_info message: reachable from the root, never a turn.
            Bytes(root, 1, Raw(Put(connection, Encoding.UTF8.GetBytes("{\"role\":\"user\",\"content\":\"" + HiddenContext + "\"}"))));
            for (var i = 0; i < turns.Count; i++)
            {
                var turn = turns[i];
                var at = _start + i * 60_000;
                var turnId = DeterministicId(SessionId, "turn", i);
                var messageId = DeterministicId(SessionId, "message", i);
                var user = new List<byte>();
                Text(user, 1, turn.User); Text(user, 2, messageId); Varint(user, 25, (ulong)at);
                var userHash = Put(connection, [.. user]);
                var items = new List<string>();
                var reasoning = new List<byte>();
                Message(reasoning, 3, inner => { Text(inner, 1, HiddenReasoning); Varint(inner, 2, 100); });
                items.Add(Put(connection, [.. reasoning]));
                if (turn.Preamble is not null)
                {
                    var preamble = new List<byte>();
                    Message(preamble, 1, inner => { Text(inner, 1, turn.Preamble); Varint(inner, 2, (ulong)at + 400); Varint(inner, 3, (ulong)at + 500); });
                    items.Add(Put(connection, [.. preamble]));
                    var tool = new List<byte>();
                    Message(tool, 2, call =>
                    {
                        Message(call, 8, read =>
                        {
                            Text(read, 1, "\nUC:\\fixture\\note.txt");
                            Message(read, 2, result => Message(result, 1, file => { Text(file, 1, HiddenToolOutput + "\n"); Varint(file, 4, 2); Text(file, 7, "C:\\fixture\\note.txt"); }));
                        });
                        Text(call, 57, "call-" + DeterministicId(SessionId, "call", i));
                        Varint(call, 59, (ulong)at + 600); Varint(call, 60, (ulong)at + 700);
                    });
                    items.Add(Put(connection, [.. tool]));
                    var second = new List<byte>();
                    Message(second, 3, inner => { Text(inner, 1, HiddenReasoning); Varint(inner, 2, 100); });
                    items.Add(Put(connection, [.. second]));
                }
                if (turn.Reply is not null)
                {
                    var text = new List<byte>();
                    Message(text, 1, inner => { Text(inner, 1, turn.Reply); Varint(inner, 2, (ulong)at + 1000); Varint(inner, 3, (ulong)at + 2000); });
                    var replyHash = Put(connection, [.. text]);
                    for (var repeat = 0; repeat < turn.ReplyRepeats; repeat++) items.Add(replyHash);
                }
                if (turn.PaddingBytes > 0)
                {
                    var padding = new List<byte>();
                    Message(padding, 3, inner => Text(inner, 1, new string('p', turn.PaddingBytes)));
                    var paddingHash = Put(connection, [.. padding]);
                    for (var repeat = 0; repeat < turn.PaddingRepeats; repeat++) items.Add(paddingHash);
                }
                var body = new List<byte>();
                Bytes(body, 1, Raw(userHash));
                foreach (var item in items) Bytes(body, 2, Raw(item));
                if (!turn.WithoutTurnId) Text(body, 3, turnId);
                Text(body, 10, messageId);
                if (turn.State is { } state) Message(body, 17, status => { Text(status, 1, turnId); Varint(status, 2, (ulong)state); Varint(status, 3, (ulong)at); Varint(status, 4, (ulong)at + 2500); });
                if (turn.Model is { } model && turn.State == GrokTurn.Done) Message(body, 1000, usage =>
                {
                    Text(usage, 1, messageId); Text(usage, 2, model);
                    if (turn.Effort is not { } effort) return;
                    foreach (var (name, value) in new[] { ("context", "256k"), ("reasoning_effort", effort), ("fast", "false") })
                        Message(usage, 6, setting => { Text(setting, 1, name); Text(setting, 2, value); });
                });
                var record = new List<byte>();
                Bytes(record, 1, [.. body]);
                var recordHash = Put(connection, [.. record]);
                records.Add(recordHash);
                parts.Add((userHash, items));
                Bytes(root, 8, Raw(recordHash));
            }
            if (context is { } counted) Message(root, 5, inner => { Varint(inner, 1, (ulong)counted.Used); Varint(inner, 2, (ulong)counted.Window); });
            Text(root, 9, "file:///C:/fixture");
            Root = Put(connection, [.. root]);
            Records = records;
            Parts = parts;
            using var manifest = connection.CreateCommand();
            manifest.CommandText = "INSERT INTO ItemTable(key,value) VALUES('agentHost:sessionManifest',$value)";
            manifest.Parameters.AddWithValue("$value", new JsonObject
            {
                ["sessionId"] = SessionId, ["origin"] = GrokSessionDecoder.NativeOrigin, ["createdAtMs"] = _start, ["migratedBlobCount"] = 0,
                ["manifestVersion"] = 1, ["latestRootBlobIdHex"] = Root
            }.ToJsonString());
            manifest.ExecuteNonQuery();
        });
        WriteMeta(meta =>
        {
            if (title is not null) meta["title"] = title;
            meta["isArchived"] = archived;
            if (workspace is not null) meta["workspacePaths"] = new JsonArray(workspace);
            if (turns.Count > 0) meta["updatedAtMs"] = _start + turns.Count * 60_000;
        });
    }

    /// <summary>Writes meta.json at the current root, changed as <paramref name="change"/> says (a title arriving, another id).</summary>
    public void WriteMeta(Action<JsonObject>? change = null)
    {
        var path = Path.Combine(Folder, GrokSessionDecoder.MetaFile);
        var meta = File.Exists(path) ? (JsonObject)JsonNode.Parse(File.ReadAllText(path))! : new JsonObject
        {
            ["schemaVersion"] = 1, ["sessionId"] = SessionId, ["origin"] = GrokSessionDecoder.NativeOrigin, ["createdAtMs"] = _start, ["isArchived"] = false,
            ["workspacePaths"] = new JsonArray(Path.GetTempPath())
        };
        meta["latestRootBlobIdHex"] = Root;
        change?.Invoke(meta);
        File.WriteAllText(path, meta.ToJsonString());
    }

    /// <summary>Replaces a blob's value, keeping its key: the hash no longer matches.</summary>
    public void Tamper(string hash) => Use(connection => Execute(connection, $"UPDATE cursorDiskKV SET value=x'00' || value WHERE key='agentKv:blob:{hash}'"));

    /// <summary>Removes a blob.</summary>
    public void Remove(string hash) => Use(connection => Execute(connection, $"DELETE FROM cursorDiskKV WHERE key='agentKv:blob:{hash}'"));

    /// <summary>Sets the manifest's session id, as a database moved from another session would have it.</summary>
    public void ManifestNames(string sessionId) =>
        Use(connection => Execute(connection, $"UPDATE ItemTable SET value=json_set(value,'$.sessionId','{sessionId}') WHERE key='agentHost:sessionManifest'"));

    public void Dispose() => _held?.Dispose();

    private void Use(Action<SqliteConnection> write)
    {
        if (_held is not null) { write(_held); return; }
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        write(connection);
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Stores <paramref name="value"/> under its hash and returns the hash.</summary>
    private static string Put(SqliteConnection connection, byte[] value)
    {
        var hash = Hex(SHA256.HashData(value));
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO cursorDiskKV(key,value) VALUES($key,$value)";
        insert.Parameters.AddWithValue("$key", "agentKv:blob:" + hash);
        insert.Parameters.AddWithValue("$value", value);
        insert.ExecuteNonQuery();
        return hash;
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
    private static byte[] Raw(string hash) => Convert.FromHexString(hash);

    private static string DeterministicId(string sessionId, string kind, int index) =>
        new Guid(MD5.HashData(Encoding.UTF8.GetBytes(sessionId + kind + index))).ToString("D");

    private static void Tag(List<byte> buffer, int number, int wire) => WriteVarint(buffer, (ulong)(number << 3 | wire));

    private static void WriteVarint(List<byte> buffer, ulong value)
    {
        while (value >= 0x80) { buffer.Add((byte)(value | 0x80)); value >>= 7; }
        buffer.Add((byte)value);
    }

    private static void Varint(List<byte> buffer, int number, ulong value) { Tag(buffer, number, 0); WriteVarint(buffer, value); }

    private static void Bytes(List<byte> buffer, int number, byte[] value) { Tag(buffer, number, 2); WriteVarint(buffer, (ulong)value.Length); buffer.AddRange(value); }

    private static void Text(List<byte> buffer, int number, string value) => Bytes(buffer, number, Encoding.UTF8.GetBytes(value));

    private static void Message(List<byte> buffer, int number, Action<List<byte>> write)
    {
        var inner = new List<byte>();
        write(inner);
        Bytes(buffer, number, [.. inner]);
    }
}
