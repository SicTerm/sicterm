using Sic.Core.Agents;

namespace Sic.Core.Limits;

/// <summary>
/// The ChatGPT plan behind Codex and OpenCode (docs/decisions/usage-limits.md). Codex always uses it;
/// OpenCode when the pane's session is on the <see cref="OpenCodeProvider"/> (<c>openai</c>) provider and the plan
/// has been seen on this PC, since an OpenAI API key gives that provider too. The plan's windows come from Codex's session logs
/// (<see cref="UsageLimits.FromCodexRollout"/>): SIC sees no credential. The latest reading is kept in the data folder
/// (<see cref="ReadingFile"/>), so the plan counts as seen across restarts.
/// </summary>
public static class ChatGptPlan
{
    public const string OpenCodeProvider = "openai";
    /// <summary>The other name a session's provider or model may give the plan, taken for it as <see cref="OpenCodeProvider"/> is.</summary>
    public const string CodexProvider = "openai-codex";
    public const string ReadingFile = "chatgpt.json";

    /// <summary>
    /// Whether any of the running panes draws on the plan, or may: Codex, and OpenCode on <see cref="OpenCodeProvider"/> or on a provider not
    /// known yet. Codex's logs are read for these alone, and not for an OpenCode session known to be on another provider.
    /// </summary>
    /// <param name="running">Each pane's tool, and for OpenCode its session's provider, null while it is not known.</param>
    public static bool MayBeInUse(IEnumerable<(string? Tool, string? Provider)> running) =>
        running.Any(pane => pane.Tool == "codex" || pane.Tool == "opencode" && pane.Provider is null or OpenCodeProvider);

    /// <summary>The kept ChatGPT reading in the data folder, saying whether it could be read (<see cref="UsageLimits.TryReadKept"/>).</summary>
    public static KeptRead TryRead(string dataDirectory, out LimitReading? reading) =>
        UsageLimits.TryReadKept(Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), ReadingFile), out reading);

    /// <summary>The kept ChatGPT reading in the data folder, or null.</summary>
    public static LimitReading? Read(string dataDirectory)
    {
        try { return UsageLimits.Deserialize(File.ReadAllText(Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), ReadingFile))); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Keeps the reading in the data folder, replacing the file whole.</summary>
    public static void Write(string dataDirectory, LimitReading reading) => ClaudeStatusLine.WriteReading(dataDirectory, ReadingFile, reading);

    /// <summary>
    /// <paramref name="reading"/> of the ChatGPT plan when it counts under the account kept beside it (<see cref="CodexAccount"/>):
    /// null for one taken before Codex's login moved to another account; as it is while no account is kept; null, shown nowhere,
    /// while the kept account cannot be read, since it may be another account's.
    /// </summary>
    public static LimitReading? Counted(string dataDirectory, LimitReading? reading) =>
        !CodexAccount.TryReadKept(dataDirectory, out var account) ? null : account is null ? reading : account.Owned(reading);
}

/// <summary>
/// The one writer of the ChatGPT plan's files in the data folder: the kept reading (<see cref="ChatGptPlan.ReadingFile"/>) and
/// the account kept beside it (<see cref="CodexAccount.AccountFile"/>). Each step runs alone, off the caller's thread, and reads,
/// compares and writes: the account when another is kept, the reading when the kept one is older. So steps that finish out of
/// order still leave the newest reading, never a stale 100% over a newer 10%. Only what was published is handed to it.
/// </summary>
public sealed class ChatGptStore(string dataDirectory)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Keeps <paramref name="account"/> and <paramref name="reading"/>, either may be null; false when a file could not be written.</summary>
    public async Task<bool> KeepAsync(PlanAccount? account, LimitReading? reading)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(() => Keep(account, reading)).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private bool Keep(PlanAccount? account, LimitReading? reading)
    {
        try
        {
            if (account is { IsUnreadable: false }) CodexAccount.Keep(dataDirectory, account);
            // Another account's kept reading is replaced whatever its date: a clock ahead must not leave it over this account's.
            if (reading is not null && !(ChatGptPlan.Read(dataDirectory) is { } stored && stored.Account == reading.Account && stored.ReadAt >= reading.ReadAt))
                ChatGptPlan.Write(dataDirectory, reading);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>
/// The account a plan's readings belong to, as SicTerm last saw it: <see cref="Key"/>, made from the agent's own non-secret
/// account id (a hash, never the id itself), and <see cref="Since"/>, the time from which readings count. A reading taken
/// before the agent's login moved to another account is that account's, so it says nothing of the plan in use now.
/// </summary>
public sealed record PlanAccount(string Key, DateTimeOffset Since)
{
    /// <summary>
    /// The account while the kept one cannot be read and none is known: under it no reading counts (<see cref="Counted"/>), so
    /// nothing of the plan is shown or kept until a read succeeds. Never written; a kept file with no key is never read as it.
    /// </summary>
    public static PlanAccount Unreadable { get; } = new("", DateTimeOffset.MaxValue);

    /// <summary>Whether this is <see cref="Unreadable"/>. Not kept: the file holds the key and the time alone.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUnreadable => Key.Length == 0;

    /// <summary>
    /// The account after <paramref name="key"/> was read at <paramref name="seenAt"/>: the kept one when the key is unknown or
    /// the same; the first key seen, with every reading counting, since nothing says it changed; another key, counting from
    /// <paramref name="seenAt"/>, the time SicTerm first saw it. The auth file's own time is never used: a token refresh rewrites
    /// it, and would set aside the new account's own readings.
    /// </summary>
    public static PlanAccount? Observe(PlanAccount? kept, string? key, DateTimeOffset seenAt) =>
        key is null ? kept : kept is null ? new PlanAccount(key, DateTimeOffset.MinValue) : kept.Key == key ? kept : new PlanAccount(key, seenAt);

    /// <summary><paramref name="reading"/> when it was taken at or after <see cref="Since"/>; null for one taken before.</summary>
    public LimitReading? Counted(LimitReading? reading) => reading is not null && reading.ReadAt < Since ? null : reading;

    /// <summary>How far past <see cref="Since"/> a reading that names no account must be to count: a clock that far ahead is allowed for.</summary>
    public static readonly TimeSpan OwnerSkew = TimeSpan.FromSeconds(5);

    /// <summary>
    /// <paramref name="reading"/> when it is this account's: counted (<see cref="Counted"/>), and kept under this account
    /// (<see cref="LimitReading.Account"/>). One kept under another account is not, whatever its date; one that names none (kept
    /// before readings named their account, or read from Codex's own logs) counts only when this is the first account seen, or
    /// when it was taken <see cref="OwnerSkew"/> or more past the change, since the previous account's reading, its clock a few
    /// seconds ahead, could otherwise pass for this one's.
    /// </summary>
    public LimitReading? Owned(LimitReading? reading)
    {
        if (Counted(reading) is not { } counted) return null;
        if (counted.Account is { } owner) return owner == Key ? counted : null;
        return Since == DateTimeOffset.MinValue || counted.ReadAt >= Since + OwnerSkew ? counted : null;
    }

    /// <summary><paramref name="reading"/>, if this account's (<see cref="Owned"/>), named as kept under it.</summary>
    public LimitReading? Own(LimitReading? reading) => IsUnreadable || Owned(reading) is not { } owned ? null : owned with { Account = Key };
}

/// <summary>
/// Whose the ChatGPT reading SicTerm holds is: the account it was kept under. A held reading stands only under that same account,
/// whatever its date: one of an account logged out of is set aside the moment another is published, even when its time reads after
/// the new account's start (a clock a few seconds ahead), so it never comes back on a later refresh.
/// </summary>
public sealed class HeldAccountReading
{
    /// <summary>The key of the account the held reading was kept under; null when it was kept with no account known.</summary>
    public string? Owner { get; private set; }

    /// <summary>A reading was kept under <paramref name="account"/>.</summary>
    public void Kept(PlanAccount? account) => Owner = account?.Key;

    /// <summary>Whether the held reading may stand now that <paramref name="current"/> is published: no account known, or the same one.</summary>
    public bool Stands(PlanAccount? current) => current is null || Owner == current.Key;
}

/// <summary>
/// The ChatGPT account the window's refreshes publish under, so a slow refresh never brings back an earlier account's reading. A
/// refresh takes <see cref="Generation"/> before it reads anything, observes the account as it reads the auth file, and publishes
/// only through <see cref="TryPublish"/>: refused when another refresh has since published another account; otherwise the account
/// it observed becomes <see cref="Current"/>, a new one moving the generation on.
/// </summary>
public sealed class PlanAccountGate
{
    /// <summary>The account last published; null before any.</summary>
    public PlanAccount? Current { get; private set; }

    /// <summary>Moves on each time <see cref="Current"/> changes.</summary>
    public int Generation { get; private set; }

    /// <summary>
    /// Whether a refresh that began at generation <paramref name="started"/> and observed <paramref name="observed"/> (null when it
    /// read no account) may publish and keep its readings. False when the generation has moved on since it began. No account
    /// read clears <see cref="PlanAccount.Unreadable"/>: the kept file was read, or is gone, and holds none, so nothing is withheld.
    /// </summary>
    public bool TryPublish(int started, PlanAccount? observed)
    {
        if (started != Generation) return false;
        if (observed is null ? Current is { IsUnreadable: true } : observed != Current)
        {
            Current = observed;
            Generation++;
        }
        return true;
    }
}

/// <summary>
/// The ChatGPT account Codex is logged in as, from its auth file (<see cref="AuthFile"/> in its home): <c>tokens.account_id</c>
/// alone, read with a forward-only reader that never decodes any other value, so no token is ever read into a string, kept or
/// logged. The id is kept as a hash (<see cref="Key"/>) beside the ChatGPT reading (<see cref="AccountFile"/>), so a login to
/// another account, seen across restarts, sets aside the readings taken before it (<see cref="PlanAccount"/>). Codex set to keep
/// its login in the system's keyring, or signed in with an API key, writes no account id: then nothing is known and nothing changes.
/// Known and accepted, since the note is advisory: a switch made while SicTerm is closed counts from when SicTerm next sees it, so
/// a reading the new account made before then is set aside until its next one, and A to B and back to A sets A's reading aside too.
/// </summary>
public static class CodexAccount
{
    public const string AuthFile = "auth.json";
    public const string AccountFile = "chatgpt-account.json";
    /// <summary>The largest auth file read; Codex's is a few kilobytes.</summary>
    private const int MaxAuthBytes = 64 * 1024;

    /// <summary>
    /// The account id in an auth file's bytes: <c>tokens.account_id</c> when it is a short word of letters, digits, '-' and '_',
    /// and the whole document is one well-formed JSON object with one <c>tokens</c> and one <c>account_id</c> in it; null for
    /// anything else, a truncated document or a repeated key included. Every other value is skipped unread.
    /// </summary>
    public static string? AccountId(ReadOnlySpan<byte> json)
    {
        if (json is [0xEF, 0xBB, 0xBF, ..]) json = json[3..];
        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(json, new System.Text.Json.JsonReaderOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != System.Text.Json.JsonTokenType.StartObject) return null;
            string? id = null;
            bool tokensSeen = false, accountSeen = false;
            while (true)
            {
                if (!reader.Read()) return null;
                if (reader.TokenType == System.Text.Json.JsonTokenType.EndObject) break;
                var tokens = reader.ValueTextEquals("tokens"u8);
                if (!reader.Read()) return null;
                if (!tokens) { reader.Skip(); continue; }
                if (tokensSeen) return null;
                tokensSeen = true;
                if (reader.TokenType != System.Text.Json.JsonTokenType.StartObject) { reader.Skip(); continue; }
                while (true)
                {
                    if (!reader.Read()) return null;
                    if (reader.TokenType == System.Text.Json.JsonTokenType.EndObject) break;
                    var account = reader.ValueTextEquals("account_id"u8);
                    if (!reader.Read()) return null;
                    if (!account) { reader.Skip(); continue; }
                    if (accountSeen) return null;
                    accountSeen = true;
                    if (reader.TokenType == System.Text.Json.JsonTokenType.String && reader.ValueSpan.Length <= 128) id = Word(reader.GetString());
                    else reader.Skip();
                }
            }
            // Nothing may follow the object: a reader given the whole file throws on anything but whitespace.
            return reader.Read() ? null : id;
        }
        catch (System.Text.Json.JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The key kept for an account id: the first 16 bytes of its SHA-256, in hex.</summary>
    public static string Key(string accountId) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(accountId)).AsSpan(0, 16));

    /// <summary>
    /// The key of the account Codex in <paramref name="codexHome"/> is logged in as; null when the file is missing, larger than
    /// <see cref="MaxAuthBytes"/>, unreadable or names no account, and for a home in a WSL distribution given by its network path,
    /// which is not looked at: this is read in the background, and the look alone would start the distribution
    /// (<see cref="Hosts.WindowsFolders.CanProbe"/>). The file is opened once and read, unbuffered, into a buffer
    /// of SicTerm's own one byte past the limit, so a file that grows or is swapped while it is read is refused rather than read
    /// whole; the buffer is zeroed on every path.
    /// </summary>
    public static string? ReadKey(string codexHome)
    {
        if (!Hosts.WindowsFolders.CanProbe(codexHome)) return null;
        var buffer = new byte[MaxAuthBytes + 1];
        try
        {
            using var stream = AgentFiles.Open(Path.Combine(codexHome, AuthFile));
            if (stream is null) return null;
            var length = 0;
            while (length < buffer.Length && stream.Read(buffer, length, buffer.Length - length) is var read and > 0) length += read;
            if (length > MaxAuthBytes) return null;
            return AccountId(buffer.AsSpan(0, length)) is { } id ? Key(id) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        finally { Array.Clear(buffer); }
    }

    /// <summary>The account kept beside the ChatGPT reading, or null.</summary>
    public static PlanAccount? ReadKept(string dataDirectory) => TryReadKept(dataDirectory, out var kept) ? kept : null;

    /// <summary>
    /// The account kept beside the ChatGPT reading: true with it, or with null when none is kept (no file, or one that is not an
    /// account); false when the file is there but could not be read, so a caller keeps the cutoff it knew.
    /// </summary>
    public static bool TryReadKept(string dataDirectory, out PlanAccount? kept) => TryReadAccount(Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), AccountFile), out kept);

    /// <summary><see cref="TryReadKept"/> of the file at <paramref name="path"/>: this PC's, or another host's (<see cref="HostReadings.KeepChatGpt"/>).</summary>
    internal static bool TryReadAccount(string path, out PlanAccount? kept)
    {
        kept = null;
        string json;
        try { json = File.ReadAllText(path); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
        try { kept = System.Text.Json.JsonSerializer.Deserialize<PlanAccount>(json) is { Key.Length: > 0 } account ? account : null; }
        catch (System.Text.Json.JsonException) { }
        return true;
    }

    /// <summary>
    /// The account Codex is logged in as, observed now and kept nowhere (<see cref="ChatGptStore"/> keeps it once published): the
    /// readings of the ChatGPT plan count from its <see cref="PlanAccount.Since"/>. Compared with <paramref name="known"/>, the
    /// account last published, else with the one kept in the data folder. A login seen to change counts from <paramref name="now"/>,
    /// when SicTerm first saw it. Null while no account is known (none kept: every reading counts, as before). When the kept one
    /// could not be read and none is known, <see cref="PlanAccount.Unreadable"/>, under which no reading counts, so a failed read
    /// never makes a known account look new nor lets an earlier account's reading through; the file is read again next time.
    /// </summary>
    public static PlanAccount? Observe(PlanAccount? known, string dataDirectory, string codexHome, DateTimeOffset now)
    {
        if (known is null or { IsUnreadable: true } && !TryReadKept(dataDirectory, out known)) return PlanAccount.Unreadable;
        return PlanAccount.Observe(known, ReadKey(codexHome), now);
    }

    /// <summary>Keeps <paramref name="account"/> beside the ChatGPT reading, unless the same one is kept. Call through <see cref="ChatGptStore"/>.</summary>
    internal static void Keep(string dataDirectory, PlanAccount account)
    {
        if (TryReadKept(dataDirectory, out var kept) && kept == account) return;
        var folder = ClaudeStatusLine.LimitsFolder(dataDirectory);
        Directory.CreateDirectory(folder);
        ClaudeStatusLine.WriteAtomically(Path.Combine(folder, AccountFile), System.Text.Json.JsonSerializer.Serialize(account));
    }

    private static string? Word(string? text) =>
        text is { Length: > 0 and <= 128 } && text.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ? text : null;
}
