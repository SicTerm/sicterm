using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sic.Core.Limits;

/// <summary>How a plan's usage window stands against the time that has passed in it (docs/decisions/usage-limits.md).</summary>
public enum LimitState { Unknown, OnPace, Ahead, Near, Reached, UnknownPace }

/// <summary>One plan window: the percentage used (possibly over 100 with extra spend), when it resets, and its length (zero when unknown).</summary>
public sealed record LimitWindow(double UsedPercent, DateTimeOffset ResetsAt, TimeSpan Length)
{
    /// <summary>The share of the window's time that has passed at <paramref name="now"/>, from 0 to 100.</summary>
    public double ElapsedPercent(DateTimeOffset now) =>
        Length <= TimeSpan.Zero ? 0 : Math.Clamp(100 * (1 - (ResetsAt - now) / Length), 0, 100);

    /// <summary>The percentage on the bar. The full reading keeps the exact amount above the plan limit.</summary>
    [JsonIgnore]
    public string PercentText => UsedPercent > 100 ? "100%+" : Math.Round(UsedPercent) + "%";

    /// <summary>The short label the status bar gives the window: 5h, 7d.</summary>
    [JsonIgnore]
    public string Label => Length <= TimeSpan.Zero ? "" : Length.TotalHours < 24 ? Math.Round(Length.TotalHours) + "h" : Math.Round(Length.TotalDays) + "d";
}

/// <summary>
/// One of the quota pools a plan reports, each with windows of its own: Antigravity's Gemini models and its other models, or a
/// model's own week beside Claude's plan-wide windows. <see cref="Id"/> is the agent's own key and <see cref="DisplayName"/>
/// is made from it, so a pool an agent adds or renames shows without a change to SicTerm, or is the name the agent gives it
/// elsewhere (<see cref="AgyQuotaGroups"/>), with <see cref="Models"/>, the models that draw on it, when it lists them.
/// </summary>
public sealed record QuotaPool(string Id, string DisplayName, LimitWindow? Short, LimitWindow? Long, string? Models = null)
{
    [JsonIgnore]
    public IEnumerable<LimitWindow> Windows => new[] { Short, Long }.OfType<LimitWindow>();
}

/// <summary>
/// An agent's last report of its plan's windows, and when it was read. A window the agent did not report is null.
/// <see cref="Pools"/> holds every pool when the agent reported more than one, the one <see cref="Short"/> and
/// <see cref="Long"/> show first; null otherwise, and in a file kept before pools were read. Readings compare their pools
/// item by item.
/// </summary>
public sealed record LimitReading(LimitWindow? Short, LimitWindow? Long, DateTimeOffset ReadAt, IReadOnlyList<QuotaPool>? Pools = null,
    GrokPayAsYouGo? PayAsYouGo = null)
{
    [JsonIgnore]
    public IEnumerable<LimitWindow> Windows => new[] { Short, Long }.OfType<LimitWindow>();

    /// <summary>
    /// The pool <see cref="Short"/> and <see cref="Long"/> belong to, for a plan of pools (Antigravity's): kept when only one pool
    /// was reported (and <see cref="Pools"/> is then null), so the pool is never lost; null for a plan without pools.
    /// </summary>
    public string? PoolId { get; init; }

    /// <summary>
    /// The account a ChatGPT reading was kept under: <see cref="PlanAccount.Key"/>, a hash of Codex's non-secret account id, never
    /// a credential. Null for other plans, and for one kept before readings named their account (<see cref="PlanAccount.Owned"/>).
    /// Not part of what the bar shows, so not of equality.
    /// </summary>
    public string? Account { get; init; }

    public bool Equals(LimitReading? other) => other is not null && Short == other.Short && Long == other.Long && ReadAt == other.ReadAt
        && PayAsYouGo == other.PayAsYouGo && PoolId == other.PoolId && UsageLimits.SamePools(Pools, other.Pools);

    public override int GetHashCode() => HashCode.Combine(Short, Long, ReadAt, Pools?.Count ?? -1, PayAsYouGo);
}

/// <summary>How reading a kept reading from disk went (<see cref="UsageLimits.TryReadKept"/>).</summary>
public enum KeptRead { Missing, Unreadable, Malformed, Valid }

/// <summary>
/// The usage limits of the plans behind Claude Code and Codex, as the agents themselves report them, and the pace rule that
/// colours them. Nothing here reads a credential: Claude Code hands its status line command the windows after each reply
/// (<see cref="FromClaudeStatusLine"/>), and Codex writes them into its session log with each turn's token count
/// (<see cref="FromCodexRollout"/>).
/// </summary>
public static class UsageLimits
{
    /// <summary>Points of usage ahead of the time passed that still count as on pace, so a window's first minutes don't flash amber.</summary>
    public const double PaceTolerance = 10;
    /// <summary>The share used from which a window is near its limit, whatever the pace.</summary>
    public const double NearPercent = 90;
    public static readonly TimeSpan FiveHours = TimeSpan.FromHours(5);
    public static readonly TimeSpan SevenDays = TimeSpan.FromDays(7);
    /// <summary>The longest window that is shown as the short one; a longer one is the long one.</summary>
    private static readonly TimeSpan ShortestLong = TimeSpan.FromDays(1);

    /// <summary>
    /// Unknown with no window or once it has reset (the share used since is not known until the agent reports again); Reached at
    /// 100; Near from <see cref="NearPercent"/>; Ahead when more than <see cref="PaceTolerance"/> points ahead of the time passed;
    /// otherwise OnPace. A reading without a known length still has a share used, but its pace is unknown.
    /// </summary>
    public static LimitState State(LimitWindow? window, DateTimeOffset now)
    {
        if (window is null || now >= window.ResetsAt) return LimitState.Unknown;
        if (window.UsedPercent >= 100) return LimitState.Reached;
        if (window.UsedPercent >= NearPercent) return LimitState.Near;
        if (window.Length <= TimeSpan.Zero) return LimitState.UnknownPace;
        return window.UsedPercent - window.ElapsedPercent(now) > PaceTolerance ? LimitState.Ahead : LimitState.OnPace;
    }

    /// <summary>
    /// The windows in the JSON Claude Code hands its status line command on standard input: <c>rate_limits.five_hour</c> and
    /// <c>rate_limits.seven_day</c>, each a <c>used_percentage</c> and a <c>resets_at</c> in Unix seconds. Null when there are none,
    /// as before a session's first reply or on a plan without them. Claude Code 2.1.346 reports those two alone, the same on
    /// every model (December 13, 2026); any other window it adds is kept as a pool of its own, named from its key: a window key
    /// with a suffix (<c>seven_day_opus</c>) or an object of windows (<c>opus: { seven_day }</c>), the plan-wide windows first.
    /// </summary>
    public static LimitReading? FromClaudeStatusLine(string json, DateTimeOffset readAt)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("rate_limits", out var limits)
                || limits.ValueKind != JsonValueKind.Object) return null;
            var shortWindow = ClaudeWindow(limits, "five_hour", FiveHours);
            var longWindow = ClaudeWindow(limits, "seven_day", SevenDays);
            var extra = new List<QuotaPool>();
            foreach (var property in limits.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object || property.Name is "five_hour" or "seven_day") continue;
                if (ClaudePoolWindow(property.Name) is { } keyed)
                {
                    if (ClaudeWindow(limits, property.Name, keyed.Length) is not { } window) continue;
                    var pool = extra.FindIndex(item => item.Id == keyed.Pool);
                    var known = pool >= 0 ? extra[pool] : new QuotaPool(keyed.Pool, PoolName(keyed.Pool), null, null);
                    known = keyed.Length < ShortestLong ? known with { Short = known.Short ?? window } : known with { Long = known.Long ?? window };
                    if (pool >= 0) extra[pool] = known; else extra.Add(known);
                }
                else if (ClaudeWindow(property.Value, "five_hour", FiveHours) is var nestedShort && ClaudeWindow(property.Value, "seven_day", SevenDays) is var nestedLong
                    && (nestedShort is not null || nestedLong is not null) && extra.All(item => item.Id != property.Name))
                    extra.Add(new QuotaPool(property.Name, PoolName(property.Name), nestedShort, nestedLong));
            }
            if (shortWindow is null && longWindow is null && extra.Count == 0) return null;
            IReadOnlyList<QuotaPool>? pools = extra.Count == 0 ? null : [new QuotaPool("all", "All models", shortWindow, longWindow), .. extra];
            return new LimitReading(shortWindow, longWindow, readAt, pools);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>A Claude window key with a pool after it, such as seven_day_opus: the pool and the window's length; null for any other key.</summary>
    private static (string Pool, TimeSpan Length)? ClaudePoolWindow(string key)
    {
        foreach (var (prefix, length) in new[] { ("five_hour_", FiveHours), ("seven_day_", SevenDays) })
            if (key.StartsWith(prefix, StringComparison.Ordinal) && key.Length > prefix.Length) return (key[prefix.Length..], length);
        return null;
    }

    /// <summary>
    /// The windows in the JSON Antigravity's agy hands its status line command (agy 1.5.30, December 13, 2026): <c>quota</c>, an
    /// object of windows keyed pool and window (<c>gemini-5h</c>, <c>gemini-weekly</c>, <c>3p-5h</c>, <c>3p-weekly</c>), each a
    /// <c>remaining_fraction</c> and, once the window is in use, a <c>reset_time</c> (ISO) and <c>reset_in_seconds</c>. Every pool
    /// is kept in <see cref="LimitReading.Pools"/>, in the order agy gives them. The one shown in the bar is the pool whose
    /// group in <paramref name="groups"/> lists the session's model, else the one the model is named after ("Gemini 4 Hydrogen"
    /// for gemini), else the first; the groups name the pools. A window agy reports without its share is left out,
    /// and one not yet in use resets a whole window after the reading. Null with no window at all. Nothing else in the JSON is
    /// kept: its account's email is never read.
    /// </summary>
    public static LimitReading? FromAgyStatusLine(string json, DateTimeOffset readAt, AgyQuotaGroups? groups = null)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("quota", out var quota) || quota.ValueKind != JsonValueKind.Object) return null;
            var pools = new List<QuotaPool>();
            foreach (var property in quota.EnumerateObject())
            {
                var dash = property.Name.LastIndexOf('-');
                if (dash <= 0 || property.Value.ValueKind != JsonValueKind.Object || WindowLength(property.Name[(dash + 1)..]) is not { } length) continue;
                if (Number(property.Value, "remaining_fraction") is not { } remaining) continue;
                var resets = DateTimeOffset.TryParse(property.Value.TryGetProperty("reset_time", out var time) && time.ValueKind == JsonValueKind.String ? time.GetString() : null,
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed
                    : Number(property.Value, "reset_in_seconds") is { } seconds ? readAt.AddSeconds(seconds) : readAt + length;
                var window = new LimitWindow(Math.Clamp(100 * (1 - remaining), 0, 100), resets, length);
                var id = property.Name[..dash];
                var index = pools.FindIndex(pool => pool.Id == id);
                var pool = index >= 0 ? pools[index] : new QuotaPool(id, PoolName(id), null, null);
                pool = length < ShortestLong ? pool with { Short = pool.Short ?? window } : pool with { Long = pool.Long ?? window };
                if (index >= 0) pools[index] = pool; else pools.Add(pool);
            }
            if (pools.Count == 0) return null;
            var model = root.TryGetProperty("model", out var modelElement) && modelElement.ValueKind == JsonValueKind.Object
                && modelElement.TryGetProperty("display_name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? "" : "";
            var primary = groups?.PoolOf(model, pools) ?? pools.FirstOrDefault(pool => model.Contains(pool.Id, StringComparison.OrdinalIgnoreCase)) ?? pools[0];
            IReadOnlyList<QuotaPool> ordered = [primary, .. pools.Where(pool => pool != primary)];
            var reading = new LimitReading(primary.Short, primary.Long, readAt, ordered.Count > 1 ? ordered : null) { PoolId = primary.Id };
            return groups?.Name(reading) ?? reading;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>A window's length from agy's name for it: 5h, 30m, 7d, daily, weekly; null for a name not of those forms.</summary>
    public static TimeSpan? WindowLength(string name)
    {
        switch (name.ToLowerInvariant())
        {
            case "daily": return TimeSpan.FromDays(1);
            case "weekly": return SevenDays;
            case "monthly": return TimeSpan.FromDays(30);
        }
        if (name.Length < 2 || !int.TryParse(name[..^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count) || count <= 0) return null;
        return char.ToLowerInvariant(name[^1]) switch
        {
            'm' => TimeSpan.FromMinutes(count),
            'h' => TimeSpan.FromHours(count),
            'd' => TimeSpan.FromDays(count),
            'w' => TimeSpan.FromDays(7 * count),
            _ => null
        };
    }

    /// <summary>
    /// A pool's name from the agent's key for it: its words capitalized (gemini: Gemini, opus: Opus, sonnet_4: Sonnet 4).
    /// "3p", agy's short form for the models of other makers, reads as Other models.
    /// </summary>
    public static string PoolName(string id)
    {
        if (id.Equals("3p", StringComparison.OrdinalIgnoreCase)) return "Other models";
        var words = id.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? id : string.Join(' ', words.Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
    }

    /// <summary>Whether two readings' pools are the same, item by item; null and null are.</summary>
    public static bool SamePools(IReadOnlyList<QuotaPool>? a, IReadOnlyList<QuotaPool>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b);

    private static LimitWindow? ClaudeWindow(JsonElement limits, string name, TimeSpan length) =>
        limits.TryGetProperty(name, out var window) && window.ValueKind == JsonValueKind.Object
        && Number(window, "used_percentage") is { } used && Number(window, "resets_at") is { } resets
            ? new LimitWindow(Math.Clamp(used, 0, 100), DateTimeOffset.FromUnixTimeSeconds((long)resets), length) : null;

    /// <summary>
    /// The windows of the last <c>token_count</c> record in a Codex session log that carries any: <c>rate_limits.primary</c> and
    /// <c>secondary</c>, each a <c>used_percent</c>, a <c>window_minutes</c> and a <c>resets_at</c> in Unix seconds (older versions
    /// wrote <c>resets_in_seconds</c>, counted from the record's time). A window of a day or less is the short one, and longer
    /// the long one, so a plan with a weekly window alone shows that one. Only the last <paramref name="tailBytes"/> of the file
    /// are read: a long session's log runs to megabytes, and the record wanted is near its end. With
    /// <paramref name="requireTimestamp"/>, a record without a time of its own is passed over (<see cref="FromCodexRecord"/>).
    /// </summary>
    public static LimitReading? FromCodexRollout(string path, int tailBytes = 256 * 1024, bool requireTimestamp = false)
    {
        return AgentFiles.Read(path, log =>
        {
            foreach (var line in AgentFiles.Tail(log, tailBytes).Text.Split('\n').Reverse())
            {
                if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal)) continue;
                if (FromCodexRecord(line, requireTimestamp) is { } reading) return reading;
            }
            return null;
        });
    }

    /// <summary>
    /// The latest plan reading in several Codex session logs (<see cref="FromCodexRollout"/>), from records with a time of their
    /// own alone: one without would be read as of now and could replace a newer reading, so an old 10% would hide a spent plan.
    /// What SicTerm keeps of the ChatGPT plan is read this way. Null when no log has one. A log in a WSL distribution, given by its
    /// network path, is passed over: the readings are made in the background, and a look there would start the distribution.
    /// </summary>
    /// <param name="notAfter">A log whose reading is dated later is passed over, so that one from the future never hides the others.</param>
    /// <param name="passedOver">Takes the times of those.</param>
    public static LimitReading? FromCodexRollouts(IEnumerable<string> paths, DateTimeOffset? notAfter = null, ICollection<DateTimeOffset>? passedOver = null, CancellationToken cancellationToken = default)
    {
        LimitReading? latest = null;
        foreach (var path in paths.Where(Hosts.WindowsFolders.CanProbe))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FromCodexRollout(path, requireTimestamp: true) is not { } reading) continue;
            if (reading.ReadAt > notAfter) passedOver?.Add(reading.ReadAt);
            else latest = Latest(latest, reading);
        }
        return latest;
    }

    /// <summary>
    /// The windows in one line of a Codex session log, or null when it is not a token count carrying any. A record without a
    /// timestamp of its own is read as of now; with <paramref name="requireTimestamp"/> it gives null instead, so a reading is
    /// never taken as fresh on a time SicTerm made up. Every reading SicTerm keeps or compares requires one (<see cref="FromCodexRollouts"/>).
    /// </summary>
    public static LimitReading? FromCodexRecord(string line, bool requireTimestamp = false)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object) return null;
            if (limits.TryGetProperty("limit_id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { } limit && limit != "codex") return null;
            DateTimeOffset? stamped = root.TryGetProperty("timestamp", out var stamp) && stamp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(stamp.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed : null;
            if (stamped is null && requireTimestamp) return null;
            var at = stamped ?? DateTimeOffset.UtcNow;
            LimitWindow? shortWindow = null, longWindow = null;
            foreach (var name in new[] { "primary", "secondary" })
            {
                if (CodexWindow(limits, name, at) is not { } window) continue;
                if (window.Length <= ShortestLong) shortWindow ??= window; else longWindow ??= window;
            }
            return shortWindow is null && longWindow is null ? null : new LimitReading(shortWindow, longWindow, at);
        }
        catch (JsonException) { return null; }
    }

    private static LimitWindow? CodexWindow(JsonElement limits, string name, DateTimeOffset at)
    {
        if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object) return null;
        if (Number(window, "used_percent") is not { } used || Number(window, "window_minutes") is not { } minutes || minutes <= 0) return null;
        var resets = Number(window, "resets_at") is { } epoch ? DateTimeOffset.FromUnixTimeSeconds((long)epoch)
            : Number(window, "resets_in_seconds") is { } seconds ? at.AddSeconds(seconds) : (DateTimeOffset?)null;
        return resets is null ? null : new LimitWindow(Math.Clamp(used, 0, 100), resets.Value, TimeSpan.FromMinutes(minutes));
    }

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;

    /// <summary>
    /// The Codex session logs most recently written in <paramref name="codexHome"/>: the newest <paramref name="count"/> in the
    /// day folders of <paramref name="today"/> and the day before (<c>sessions/YYYY/MM/DD</c>, local dates, as Codex names them).
    /// The plan's windows are the account's, so the newest log of any session is as good as the pane's own. Only two day folders
    /// are listed, since a long history holds thousands of logs. None for a home in a WSL distribution given by its network path,
    /// which is not looked at (<see cref="CodexFolderToWatch"/>).
    /// </summary>
    public static IReadOnlyList<string> RecentCodexRollouts(string codexHome, DateTime today, int count = 3, int mostADay = int.MaxValue, CancellationToken cancellationToken = default)
    {
        if (!Hosts.WindowsFolders.CanProbe(codexHome)) return [];
        var files = new List<FileInfo>();
        foreach (var day in new[] { today.Date, today.Date.AddDays(-1) })
        {
            var folder = CodexDayFolder(codexHome, day);
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("rollout-*.jsonl").Take(mostADay))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    files.Add(file);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return files.OrderByDescending(file => file.LastWriteTimeUtc).Take(count).Select(file => file.FullName).ToList();
    }

    /// <summary>The folder Codex writes a day's rollouts to: <c>sessions/YYYY/MM/DD</c> under its home, by the local date.</summary>
    public static string CodexDayFolder(string codexHome, DateTime day) =>
        Path.Combine(codexHome, "sessions", day.ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture), day.ToString("MM", System.Globalization.CultureInfo.InvariantCulture), day.ToString("dd", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// The folder to watch for the day's rollouts (<see cref="CodexDayFolder"/>), or null: it is not there yet, or the home was set by
    /// hand to a WSL distribution's network path (<c>\\wsl.localhost</c>, <c>\\wsl$</c>). Nothing there is looked at, since a look or
    /// a watcher would start a distribution that is stopped, or hold a running one, with nobody having asked.
    /// </summary>
    /// <param name="exists">Whether a folder is there; asked only of one that may be looked at.</param>
    public static string? CodexFolderToWatch(string? codexHome, DateTime day, Func<string, bool>? exists = null) =>
        Hosts.WindowsFolders.CanProbe(codexHome) && CodexDayFolder(codexHome, day) is var folder && (exists ?? Directory.Exists)(folder) ? folder : null;

    /// <summary>The later of two readings; a window one leaves out is not taken from the other, since they may be of different times.</summary>
    public static LimitReading? Latest(LimitReading? a, LimitReading? b) => a is null ? b : b is null ? a : b.ReadAt > a.ReadAt ? b : a;

    private static readonly JsonSerializerOptions StoreOptions = new() { WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>A reading as it is kept on disk between the status line command and the window.</summary>
    public static string Serialize(LimitReading reading) => JsonSerializer.Serialize(reading, StoreOptions);

    /// <summary>A kept reading, or null for a missing, partial or malformed file.</summary>
    /// <summary>
    /// A kept reading read from <paramref name="path"/>, saying how the read went: no file, a file that could not be read, one that
    /// holds no reading (not JSON, or no window and no pool), or a reading. Only <see cref="KeptRead.Valid"/> is a refresh that
    /// worked; a caller judging a budget never takes a reading it held before in place of a failed one.
    /// </summary>
    public static KeptRead TryReadKept(string path, out LimitReading? reading)
    {
        reading = null;
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return KeptRead.Missing; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return KeptRead.Unreadable; }
        return Parsed(text, out reading);
    }

    /// <summary>
    /// A kept reading's text, judged as <see cref="TryReadKept"/> judges a file's, strictly: valid only when its time is given and
    /// every window it has, its own or a pool's, states its share used (a finite number, 0 to <see cref="MaxUsedPercent"/>), its
    /// reset time and a positive length, every pool names its id and has a window, and some window is there at all. A field left out
    /// would read as zero (a share of 0%, say) and pass for a healthy reading, so anything short of that is malformed.
    /// </summary>
    /// <param name="unknownLength">A window's length may be zero, as Grok's is for a period it does not name; it must be given all the same.</param>
    public static KeptRead Parsed(string text, out LimitReading? reading, bool unknownLength = false)
    {
        reading = null;
        try
        {
            using var document = JsonDocument.Parse(text);
            if (!WholeReading(document.RootElement, unknownLength)) return KeptRead.Malformed;
        }
        catch (JsonException) { return KeptRead.Malformed; }
        reading = Deserialize(text);
        if (reading is null || reading.ReadAt == default || !(reading.Windows.Any() || reading.Pools is { Count: > 0 })) { reading = null; return KeptRead.Malformed; }
        return KeptRead.Valid;
    }

    /// <summary>The most a kept share used may be: the reading keeps the amount above a plan's limit, never an absurd one.</summary>
    public const double MaxUsedPercent = 10000;

    private static bool WholeReading(JsonElement root, bool unknownLength)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (!root.TryGetProperty(nameof(LimitReading.ReadAt), out var readAt) || readAt.ValueKind != JsonValueKind.String || !readAt.TryGetDateTimeOffset(out _)) return false;
        if (root.TryGetProperty(nameof(LimitReading.Account), out var owner) && owner.ValueKind != JsonValueKind.Null
            && (owner.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(owner.GetString()))) return false;
        var windows = 0;
        foreach (var name in new[] { nameof(LimitReading.Short), nameof(LimitReading.Long) })
        {
            if (!root.TryGetProperty(name, out var window) || window.ValueKind == JsonValueKind.Null) continue;
            if (!WholeWindow(window, unknownLength)) return false;
            windows++;
        }
        if (root.TryGetProperty(nameof(LimitReading.Pools), out var pools) && pools.ValueKind != JsonValueKind.Null)
        {
            if (pools.ValueKind != JsonValueKind.Array) return false;
            foreach (var pool in pools.EnumerateArray())
            {
                if (pool.ValueKind != JsonValueKind.Object || !pool.TryGetProperty(nameof(QuotaPool.Id), out var id) || id.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(id.GetString())) return false;
                var own = 0;
                foreach (var name in new[] { nameof(QuotaPool.Short), nameof(QuotaPool.Long) })
                {
                    if (!pool.TryGetProperty(name, out var window) || window.ValueKind == JsonValueKind.Null) continue;
                    if (!WholeWindow(window, unknownLength)) return false;
                    own++;
                }
                if (own == 0) return false;
                windows += own;
            }
        }
        return windows > 0;
    }

    private static bool WholeWindow(JsonElement window, bool unknownLength) =>
        window.ValueKind == JsonValueKind.Object
        && window.TryGetProperty(nameof(LimitWindow.UsedPercent), out var used) && used.ValueKind == JsonValueKind.Number && used.TryGetDouble(out var share)
        && double.IsFinite(share) && share >= 0 && share <= MaxUsedPercent
        && window.TryGetProperty(nameof(LimitWindow.ResetsAt), out var resets) && resets.ValueKind == JsonValueKind.String && resets.TryGetDateTimeOffset(out var at) && at != default
        && window.TryGetProperty(nameof(LimitWindow.Length), out var length) && length.ValueKind == JsonValueKind.String
        && TimeSpan.TryParse(length.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var span) && (span > TimeSpan.Zero || unknownLength && span == TimeSpan.Zero);

    public static LimitReading? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<LimitReading>(json, StoreOptions); }
        catch (JsonException) { return null; }
    }
}
