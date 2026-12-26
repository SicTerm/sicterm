using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sic.Core.Limits;

/// <summary>
/// One of the quota groups <c>agy usage --json</c> lists: its name ("Gemini Models", "Claude and GPT models"), the models in it
/// as agy words them ("Gemini 4 Neon, Gemini 4 Carbon"), and the pools its buckets belong to (gemini, 3p), the keys of the
/// windows agy's status line reports.
/// </summary>
public sealed record AgyQuotaGroup(string Name, string Models, IReadOnlyList<string> Pools)
{
    /// <summary>The models one by one.</summary>
    public IEnumerable<string> ModelNames => Models.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>
/// The names of Antigravity's quota pools, read from <c>agy usage --json</c> (agy 1.5.30, December 13, 2026) and kept in
/// antigravity.json beside the reading, under <c>groups</c>. agy's status line reports its windows by key alone (gemini-5h,
/// 3p-weekly); this gives each pool the group's own name and its models. Read again once a day, or when a pool turns up that no
/// group names. Only the groups' names, model lists and bucket keys are kept.
/// </summary>
public sealed record AgyQuotaGroups(IReadOnlyList<AgyQuotaGroup> Groups, DateTimeOffset ReadAt)
{
    /// <summary>How long the names are kept before agy is asked again.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(1);

    /// <summary>The words before a group's model list in its description.</summary>
    private const string ModelsPrefix = "Models within this group:";

    private const int MaxName = 80, MaxModels = 400;

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The group a pool belongs to, or null.</summary>
    public AgyQuotaGroup? For(string pool) => Groups.FirstOrDefault(group => group.Pools.Contains(pool, StringComparer.OrdinalIgnoreCase));

    /// <summary>Whether every pool of the reading has a group; true for a reading of one pool, which shows under the plan's name.</summary>
    public bool Knows(LimitReading? reading) => reading?.Pools is not { } pools || pools.All(pool => For(pool.Id) is not null);

    /// <summary>Whether the names are older than <see cref="MaxAge"/>.</summary>
    public bool Stale(DateTimeOffset now) => now - ReadAt > MaxAge;

    /// <summary>The reading with each pool a group names under the group's name and with its models; any other as it was.</summary>
    public LimitReading Name(LimitReading reading) => reading.Pools is { } pools
        ? reading with { Pools = pools.Select(pool => For(pool.Id) is { } group ? pool with { DisplayName = group.Name, Models = group.Models.Length > 0 ? group.Models : null } : pool).ToList() }
        : reading;

    /// <summary>
    /// The pool whose group lists the session's model, by the longest model name it starts with ("Gemini 4 Hydrogen (Low)" is
    /// Gemini 4 Hydrogen's, "Claude Opus 5.5 (Thinking)" Claude Opus 5.5's), by its id as well ("claude-opus-5-5-high", the
    /// agy-opus profile's --model, is Claude Opus 5.5's; <see cref="ModelKey"/>); null when no group lists it.
    /// </summary>
    public QuotaPool? PoolOf(string model, IEnumerable<QuotaPool> pools)
    {
        var id = ModelKey(model);
        if (id.Length == 0) return null;
        return pools
            .Select(pool => (pool, match: For(pool.Id)?.ModelNames.Select(ModelKey).Where(name => name.Length > 0 && Names(id, name)).Select(name => name.Length).DefaultIfEmpty(0).Max() ?? 0))
            .Where(candidate => candidate.match > 0).OrderByDescending(candidate => candidate.match).Select(candidate => candidate.pool).FirstOrDefault();
    }

    /// <summary>
    /// A model's name and its id in one form, so each finds the other: lowercase, with every run of characters other than letters
    /// and digits one hyphen. agy's usage groups name a model as it shows it ("Claude Opus 5.5", "Gemini 4 Neon"), its status line
    /// with a mode after it ("Gemini 4 Neon (High)"), and its --model option and transcripts by id ("claude-opus-5-5-high",
    /// "gemini-4-hydrogen-low", agy 1.5.30): all become "claude-opus-5-5…", "gemini-4-neon…".
    /// </summary>
    public static string ModelKey(string? model)
    {
        var key = new System.Text.StringBuilder();
        foreach (var character in (model ?? "").Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(character)) key.Append(character);
            else if (key.Length > 0 && key[^1] != '-') key.Append('-');
        }
        return key.ToString().TrimEnd('-');
    }

    /// <summary>
    /// Whether the model <paramref name="id"/> is the group's model <paramref name="name"/> (both <see cref="ModelKey"/>s): the same, or
    /// it with modes after it, each one agy shows (<see cref="Modes"/>: "-high", "-thinking"). Any other suffix may be another model
    /// of the family ("gpt-6-1-sol" is not GPT-6's), whose pool is not known: no match.
    /// </summary>
    private static bool Names(string id, string name) => id == name
        || (id.Length > name.Length + 1 && id.StartsWith(name, StringComparison.Ordinal) && id[name.Length] == '-' && id[(name.Length + 1)..].Split('-').All(Modes.Contains));

    /// <summary>The modes agy names after a model, in its ids and its status line: effort levels, and thinking.</summary>
    private static readonly HashSet<string> Modes = new(StringComparer.Ordinal) { "minimal", "low", "medium", "high", "xhigh", "max", "thinking" };

    /// <summary>
    /// The groups in what <c>agy usage --json</c> prints: <c>command.data.groups</c>, each a <c>name</c>, a <c>description</c>
    /// that lists its models after "Models within this group:", and <c>buckets</c> whose <c>id</c> is a pool and a window
    /// (gemini-5h). A group without a name or a bucket is left out; null when none is left or the output is not that JSON.
    /// </summary>
    public static AgyQuotaGroups? Parse(string output, DateTimeOffset readAt)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            if (!Path(document.RootElement, "command", "data", "groups", out var list) || list.ValueKind != JsonValueKind.Array) return null;
            var groups = new List<AgyQuotaGroup>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || Text(item, "name") is not { Length: > 0 } name) continue;
                var description = Text(item, "description") ?? "";
                var models = description.StartsWith(ModelsPrefix, StringComparison.OrdinalIgnoreCase) ? description[ModelsPrefix.Length..].Trim() : "";
                var pools = new List<string>();
                if (item.TryGetProperty("buckets", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
                    foreach (var bucket in buckets.EnumerateArray())
                        if (bucket.ValueKind == JsonValueKind.Object && Text(bucket, "id") is { Length: > 0 } id && PoolOfBucket(id) is { } pool && !pools.Contains(pool))
                            pools.Add(pool);
                if (pools.Count > 0) groups.Add(new(Clip(name, MaxName), Clip(models, MaxModels), pools));
            }
            return groups.Count == 0 ? null : new(groups, readAt);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The pool of a bucket key: gemini of gemini-5h, 3p of 3p-weekly; null for a key without a window.</summary>
    public static string? PoolOfBucket(string id)
    {
        var dash = id.LastIndexOf('-');
        return dash > 0 && UsageLimits.WindowLength(id[(dash + 1)..]) is not null ? id[..dash] : null;
    }

    /// <summary>The groups kept in antigravity.json's text, or null.</summary>
    public static AgyQuotaGroups? FromFile(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root || root["groups"] is not JsonObject node) return null;
            var groups = node.Deserialize<AgyQuotaGroups>(Options);
            return groups?.Groups is { Count: > 0 } list && list.All(group => group is { Name: not null, Models: not null, Pools: not null }) ? groups : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The groups as antigravity.json keeps them.</summary>
    public JsonNode ToNode() => JsonSerializer.SerializeToNode(this, Options)!;

    private static bool Path(JsonElement element, string a, string b, string c, out JsonElement found)
    {
        found = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(a, out var first) && first.ValueKind == JsonValueKind.Object
            && first.TryGetProperty(b, out var second) && second.ValueKind == JsonValueKind.Object && second.TryGetProperty(c, out found);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..length].TrimEnd() + "…";
}
