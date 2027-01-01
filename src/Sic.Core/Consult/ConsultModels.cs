using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Teams;

namespace Sic.Core.Consult;

/// <summary>One line of the picker's model list.</summary>
/// <param name="Id">What the agent is started with; null for <see cref="AgentDefault"/>.</param>
/// <param name="Name">What the agent calls it; null where that is not known.</param>
public sealed record ConsultModel(string? Id, string? Name = null)
{
    /// <summary>No model asked for: the agent goes by its own.</summary>
    public static readonly ConsultModel AgentDefault = new(null, "Agent default");

    /// <summary>The line's words: the name, else the id.</summary>
    public string Label => Name ?? Id ?? "";

    /// <summary>Whether the line is one of those that <paramref name="typed"/> is part of.</summary>
    public bool Matches(string typed) => Label.Contains(typed, StringComparison.OrdinalIgnoreCase) || Id?.Contains(typed, StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>
/// The models suggested for a second opinion, none of them from a list of SicTerm's own: what was asked for lately, the model in Settings, and what the
/// agent itself keeps on this PC (<see cref="ConsultModelFiles"/>). They are suggestions alone: any id may be typed, and
/// <see cref="ConsultProfiles.Chosen(AgentDefinition, string?, string?)"/> decides at the start. Of an agent in a WSL distribution nothing is looked up, since a
/// look at its files could start the distribution, and this PC's files are another account's.
/// </summary>
/// <param name="find">Reads what an agent keeps; null for its files.</param>
public sealed class ConsultModels(Func<AgentDefinition, CancellationToken, IReadOnlyList<ConsultModel>>? find = null, TimeProvider? time = null)
{
    /// <summary>The most suggestions, the agent's default not counted.</summary>
    public const int Most = 64;
    /// <summary>How many of the models asked for are remembered for an agent.</summary>
    public const int MostRemembered = 5;
    /// <summary>How long the agent's files may take. After that the picker goes without them.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);
    /// <summary>How long what was found is good for.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    private readonly Func<AgentDefinition, CancellationToken, IReadOnlyList<ConsultModel>> _find = find ?? new ConsultModelFiles().Find;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (IReadOnlyList<ConsultModel> Models, DateTimeOffset At)> _found = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _remembered = new(StringComparer.Ordinal);
    /// <summary>The reads of <see cref="DiscoverAsync"/> that have not ended, one for a home at the most.</summary>
    private readonly Dictionary<string, Task<IReadOnlyList<ConsultModel>>> _reading = new(StringComparer.Ordinal);

    /// <summary>The host, the tool and its home: the same tool elsewhere, or with another home, may have other models.</summary>
    private static string KeyOf(AgentDefinition agent) => agent.RunsOn + "|" + (agent.Host is null ? LocalAgents.HomeKey(agent) : agent.ToolId + "|" + agent.HistoryKey);

    /// <summary>Why <paramref name="agent"/> takes no model here, for the picker; null when it takes one (<see cref="ConsultProfiles.TakesModel"/>).</summary>
    public static string? Fixed(AgentDefinition agent) =>
        ConsultProfiles.TakesModel(agent) ? null : "OpenCode's own configuration in " + agent.Host!.Name + " sets the model.";

    /// <summary>Whether <paramref name="model"/> can be suggested for <paramref name="tool"/>.</summary>
    public static bool IsOffered(string tool, string? model) => SpawnModel.IsSafe(model) && (tool != "opencode" || OpenCodeStart.IsReference(model!));

    /// <summary>Keeps a model a second opinion was started with, until SicTerm closes. It is suggested first the next time, and never chosen by itself.</summary>
    public void Remember(AgentDefinition agent, string? model)
    {
        if (!ConsultProfiles.TakesModel(agent) || !IsOffered(agent.ToolId, model)) return;
        lock (_remembered)
        {
            if (!_remembered.TryGetValue(KeyOf(agent), out var kept)) _remembered[KeyOf(agent)] = kept = [];
            kept.Remove(model!);
            kept.Insert(0, model!);
            if (kept.Count > MostRemembered) kept.RemoveAt(MostRemembered);
        }
    }

    /// <summary>What can be suggested at once, with no file read: the agent's default, the models remembered, the one in Settings and the names Claude Code always takes.</summary>

    public IReadOnlyList<ConsultModel> Known(AgentDefinition agent) => Listed(agent, []);

    /// <summary><see cref="Known"/>, and with it what the agent keeps on this PC, read off the caller's thread. What cannot be read in time is left out.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled: the answer is not wanted any more.</exception>
    public async Task<IReadOnlyList<ConsultModel>> SuggestAsync(AgentDefinition agent, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (agent.Host is not null) return Known(agent);
        using var late = new CancellationTokenSource(Deadline, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, late.Token);
        var stop = either.Token;
        IReadOnlyList<ConsultModel> models = [];
        try
        {
            // A read that hangs, on a home that is on a network, is left behind.
            models = await Task.Run(() => Look(agent, stop), CancellationToken.None).WaitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        cancellationToken.ThrowIfCancellationRequested();
        return Listed(agent, models);
    }

    /// <summary>
    /// What the agent itself keeps on this PC, and the names Claude Code always takes: nothing the user typed for a second opinion or set in Settings, so it may be told to
    /// another agent (<see cref="SpawnModels"/>). What is not read within <paramref name="patience"/> is left out. The read goes on to <see cref="Deadline"/> for the next to ask,
    /// and one that hangs past it is joined, never begun beside. Nothing for an agent on another host.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled: the answer is not wanted any more.</exception>
    public async Task<IReadOnlyList<ConsultModel>> DiscoverAsync(AgentDefinition agent, TimeSpan patience, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (agent.Host is not null) return [];
        IReadOnlyList<ConsultModel> found = [];
        try { found = await Reading(agent).WaitAsync(patience, _time, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { }
        return Offered(agent.ToolId, [.. Families(agent.ToolId), .. found], found);
    }

    /// <summary>The read of the agent's home that is under way, else a new one. It is no caller's own, so none can cancel it for the others.</summary>
    private Task<IReadOnlyList<ConsultModel>> Reading(AgentDefinition agent)
    {
        var key = KeyOf(agent);
        lock (_reading)
        {
            if (_reading.TryGetValue(key, out var under)) return under;
            return _reading[key] = Task.Run(() =>
            {
                using var late = new CancellationTokenSource(Deadline, _time);
                try { return Look(agent, late.Token); }
                finally { lock (_reading) _reading.Remove(key); }
            });
        }
    }

    /// <summary>What was found lately, else what is there. Claude Code's is looked for each time: which models it has is its account's, and another may have signed in to the same home since.</summary>
    private IReadOnlyList<ConsultModel> Look(AgentDefinition agent, CancellationToken stop)
    {
        try
        {
            var key = KeyOf(agent);
            if (_found.TryGetValue(key, out var kept) && _time.GetUtcNow() - kept.At < Fresh) return kept.Models;
            var models = _find(agent, stop);
            // One that was cut short may have found less than there is.
            if (models.Count > 0 && agent.ToolId != "claude" && !stop.IsCancellationRequested) _found[key] = (models, _time.GetUtcNow());
            return models;
        }
        // Files of another program, in whatever state it left them: without them there are fewer suggestions, and nothing else is lost.
        catch (Exception exception) when (exception is not OutOfMemoryException) { return []; }
    }

    private IReadOnlyList<ConsultModel> Listed(AgentDefinition agent, IReadOnlyList<ConsultModel> found)
    {
        if (!ConsultProfiles.TakesModel(agent)) return [ConsultModel.AgentDefault];
        List<string> remembered;
        lock (_remembered) remembered = [.. _remembered.GetValueOrDefault(KeyOf(agent)) ?? []];
        IEnumerable<ConsultModel> all = [
            .. remembered.Select(id => new ConsultModel(id)),
            new(SpawnEffort.PinOf(agent.ToolId, agent.Arguments)),
            .. Families(agent.ToolId),
            .. found];
        return [ConsultModel.AgentDefault, .. Offered(agent.ToolId, all, found)];
    }

    /// <summary>The family names, which Claude Code takes for the newest of each: they are no versions, so they do not go stale. None for another tool.</summary>
    private static ConsultModel[] Families(string tool) => tool == "claude" ? [new("opus"), new("sonnet"), new("haiku")] : [];

    /// <summary>Those of <paramref name="all"/> that can be suggested, each once, by the names <paramref name="found"/> has for them.</summary>
    private static IReadOnlyList<ConsultModel> Offered(string tool, IEnumerable<ConsultModel> all, IReadOnlyList<ConsultModel> found)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var model in found) if (model is { Id: { } id, Name: { } name }) names.TryAdd(id, name);
        return [.. all.Where(model => IsOffered(tool, model.Id)).DistinctBy(model => model.Id, StringComparer.Ordinal).Take(Most)
            .Select(model => model with { Name = names.GetValueOrDefault(model.Id!) })];
    }
}

/// <summary>
/// The models an agent on this PC names in its own files: what it keeps of the list its service gave it, or what its latest sessions ran on. Formats as recorded
/// December 26, 2026 (Codex, Claude Code, agy, Grok 2.0.25 and OpenCode). They are read as they are, no agent is started for them, and a file that is missing, held, too
/// large or of another shape gives nothing.
/// </summary>
/// <param name="openCodeState">OpenCode's state folder; null for its own.</param>
/// <param name="userHome">The profile, in which Claude Code's state lies beside its default home; null for the user's.</param>
public sealed class ConsultModelFiles(string? openCodeState = null, string? userHome = null)
{
    /// <summary>The most of one file.</summary>
    public const int MostFile = 2 * 1024 * 1024;
    /// <summary>How many of the newest transcripts are looked at, and how much of the end of each.</summary>
    public const int MostTranscripts = 8, TranscriptTailBytes = 256 * 1024;
    /// <summary>How many of the newest sessions in OpenCode's database are looked at.</summary>
    public const int MostRows = 32;

    /// <summary>What <paramref name="agent"/> keeps, in the order it is suggested in, ids as they are in its files; nothing for an agent on another host.</summary>
    /// <exception cref="OperationCanceledException">It took too long, or is not wanted any more.</exception>
    public IReadOnlyList<ConsultModel> Find(AgentDefinition agent, CancellationToken cancellationToken = default)
    {
        if (agent.Host is not null || !WindowsFolders.CanProbe(agent.HistoryDirectory)) return [];
        cancellationToken.ThrowIfCancellationRequested();
        var home = agent.HistoryDirectory;
        IEnumerable<ConsultModel> found = agent.ToolId switch
        {
            "codex" => Codex(home),
            "claude" => Claude(home, cancellationToken),
            "agy" => Antigravity(home, cancellationToken),
            "grok" => Grok(home),
            "opencode" => OpenCode(home, cancellationToken),
            _ => []
        };
        // The names are another program's: one line each, and not without end.
        return [.. found.Where(model => ConsultModels.IsOffered(agent.ToolId, model.Id)).DistinctBy(model => model.Id, StringComparer.Ordinal).Take(ConsultModels.Most)
            .Select(model => model with { Name = string.IsNullOrWhiteSpace(model.Name) ? null : TeamText.OneLine(model.Name, 80) })];
    }


    /// <summary>Codex's list, as its own picker orders it. What Codex hides there is left out; it can still be typed.</summary>
    private static List<ConsultModel> Codex(string home) => Parsed(Path.Combine(home, "models_cache.json"), root =>
        Items(root, "models").Where(model => Text(model, "visibility") == "list")
            .OrderBy(model => Property(model, "priority") is { ValueKind: JsonValueKind.Number } priority && priority.TryGetDouble(out var value) ? value : double.MaxValue)
            .Select(model => new ConsultModel(Text(model, "slug"), Text(model, "display_name"))).ToList());

    /// <summary>Grok's list, an object whose names number the models: those it has turned on, then the others an agent can run on.</summary>
    private static List<ConsultModel> Grok(string home) => Parsed(Path.Combine(home, "agent-host", "models_cache.json"), root =>
        Property(root, "models") is not { ValueKind: JsonValueKind.Object } models ? [] :
        models.EnumerateObject().Where(entry => IsTrue(entry.Value, "supportsAgent"))
            .OrderBy(entry => int.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : int.MaxValue)
            .OrderByDescending(entry => IsTrue(entry.Value, "defaultOn"))
            .Select(entry => new ConsultModel(Text(entry.Value, "name"), Text(entry.Value, "clientDisplayName")))
            // Its Auto is what it does without a model.
            .Where(model => model.Id?.ToLowerInvariant() is not (null or "default" or "auto")).ToList());

    /// <summary>A test's own step between the read of a catalog and the second look at whose it is.</summary>
    internal Action? CatalogRead { get; init; }

    /// <summary>
    /// The catalog of the account Claude Code is signed in to, where it is known which one that is; else what its latest sessions ran on. A catalog that could be read is the
    /// whole answer, with nothing in it to suggest too: a model it withholds would come back out of the sessions.
    /// </summary>
    private IEnumerable<ConsultModel> Claude(string home, CancellationToken stop)
    {
        if (ClaudeCatalog(home) is not { } catalog || Catalog(catalog) is not { } models) return ClaudeUsed(home, stop);
        CatalogRead?.Invoke();
        // Another account signed in, or another catalog came, while it was read: whose it is is not certain any more.
        return ClaudeCatalog(home) == catalog ? models : [];
    }

    /// <summary>What a catalog suggests; null for one that cannot be read, or is none.</summary>
    private static List<ConsultModel>? Catalog(string path) => Parsed(path, root =>
        Property(Property(Property(root, "catalog"), "config"), "models") is not { ValueKind: JsonValueKind.Array } models ? new List<List<ConsultModel>>() : [models.EnumerateArray()
            // A confidential one is not for a list that may be on a shared screen; its id can still be typed.
            .Where(model => Text(model, "section") != "deprecated" && !IsSet(model, "deprecated") && !IsSet(model, "disabled") && !IsSet(model, "confidential"))
            .OrderBy(model => Text(model, "section") == "main" ? 0 : 1)
            .Select(model => new ConsultModel(Text(model, "id"), Text(model, "name"))).ToList()]).FirstOrDefault();

    /// <summary>
    /// The one catalog that is the active account's. Claude Code keeps one for each account, and which models there are differs between them, so none is taken where that is not
    /// certain. It is named after the account's organization and the start of its id's SHA-256 (as found December 26, 2026): the organization is known, one file alone is named
    /// after it, and where the account is known too, the file is that account's. A file that is the only one may be another's, of the same organization even.
    /// </summary>
    private string? ClaudeCatalog(string home)
    {
        if (ClaudeAccount(home) is not var (organization, account)) return null;
        try
        {
            var folder = new DirectoryInfo(Path.Combine(home, "cache", "model-catalog"));
            if (!folder.Exists) return null;
            List<string> catalogs = [.. folder.EnumerateFiles("*-cc.json").Where(file => file.Name.StartsWith(organization + "-", StringComparison.OrdinalIgnoreCase)
                && file.Name.EndsWith("-cc.json", StringComparison.OrdinalIgnoreCase)).Select(file => file.FullName)];
            if (catalogs is not [var catalog]) return null;
            var own = account is null ? null : organization + "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account)))[..12] + "-cc.json";
            return own is null || Path.GetFileName(catalog).Equals(own, StringComparison.OrdinalIgnoreCase) ? catalog : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The organization Claude Code is signed in to, and the account where it names one, from the state it keeps beside its default home, or in any other; null where that cannot be
    /// read, or names no organization.
    /// </summary>
    private (string Organization, string? Account)? ClaudeAccount(string home)
    {
        var profile = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var state = Path.Combine(AgentLaunchBuilder.IsDefaultHome(home, ".claude", profile) ? profile : home, ".claude.json");
        return Parsed(state, root => Property(root, "oauthAccount") is { } signedIn && Text(signedIn, "organizationUuid") is { } id && CanonicalGuid.IsValid(id)
            ? new List<(string, string?)?> { (id, Text(signedIn, "accountUuid")) } : []).FirstOrDefault();
    }

    /// <summary>What Claude Code's sessions ran on, newest first: by the days of its statistics, and by the end of its latest transcripts.</summary>
    private static List<ConsultModel> ClaudeUsed(string home, CancellationToken stop)
    {
        var used = Parsed(Path.Combine(home, "stats-cache.json"), root => Items(root, "dailyModelTokens")
            .Where(day => Property(day, "tokensByModel") is { ValueKind: JsonValueKind.Object } && DateTime.TryParseExact(Text(day, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            .SelectMany(day => Property(day, "tokensByModel")!.Value.EnumerateObject()
                .Select(entry => (At: DateTime.ParseExact(Text(day, "date")!, "yyyy-MM-dd", CultureInfo.InvariantCulture), Model: entry.Name))).ToList());
        stop.ThrowIfCancellationRequested();
        foreach (var (path, at) in Newest(Projects(home, stop)))
        {
            stop.ThrowIfCancellationRequested();
            if (LastClaudeModel(path) is { } model) used.Add((at, model));
        }
        return [.. used.OrderByDescending(item => item.At).Select(item => new ConsultModel(item.Model))];
    }

    /// <summary>Claude Code's transcripts: a file for each session, in a folder for each project. What its sub-agents wrote lies deeper.</summary>
    private static IEnumerable<FileInfo> Projects(string home, CancellationToken stop)
    {
        var projects = new DirectoryInfo(Path.Combine(home, "projects"));
        return !projects.Exists ? [] : projects.EnumerateDirectories().Where(folder => !folder.Attributes.HasFlag(FileAttributes.ReparsePoint)).SelectMany(folder =>
        {
            stop.ThrowIfCancellationRequested();
            return folder.EnumerateFiles("*.jsonl");
        });
    }

    /// <summary>The model of the last reply in a transcript's end. A message Claude Code wrote itself has one that is no id.</summary>
    private static string? LastClaudeModel(string path)
    {
        var tail = AgentFiles.Read(path, content => AgentFiles.Tail(content, TranscriptTailBytes).Text);
        foreach (var line in (tail ?? "").Split('\n').Reverse())
        {
            if (!line.Contains("\"model\"", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (Text(document.RootElement, "type") == "assistant" && Text(Property(document.RootElement, "message"), "model") is { } model && SpawnModel.IsSafe(model)) return model;
            }
            catch (JsonException) { }
        }
        return null;
    }

    /// <summary>What Antigravity's latest conversations ran on, by the id its transcripts give. The names in its quota groups are no ids, so they are not taken for one.</summary>
    private static List<ConsultModel> Antigravity(string home, CancellationToken stop)
    {
        var brain = new DirectoryInfo(Path.Combine(home, "brain"));
        if (!brain.Exists) return [];
        var transcripts = brain.EnumerateDirectories().Where(folder => !folder.Attributes.HasFlag(FileAttributes.ReparsePoint)).Select(folder =>
        {
            stop.ThrowIfCancellationRequested();
            return new FileInfo(Path.Combine(folder.FullName, ".system_generated", "logs", "transcript.jsonl"));
        }).Where(file => file.Exists);
        var used = new List<ConsultModel>();
        foreach (var (path, at) in Newest(transcripts))
        {
            stop.ThrowIfCancellationRequested();
            if (AgyContext.Read("", path, at)?.Model is { } model) used.Add(new(model));
        }
        return used;
    }

    /// <summary>The models marked in OpenCode as favorites, those picked in it lately, and those its latest sessions ran on.</summary>
    private List<ConsultModel> OpenCode(string home, CancellationToken stop)
    {
        var state = openCodeState ?? Path.Combine(Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } folder ? folder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state"), "opencode");
        var models = Parsed(Path.Combine(state, "model.json"), root => Items(root, "favorite").Concat(Items(root, "recent")).Select(Reference).OfType<ConsultModel>().ToList());
        try
        {
            models.AddRange(OpenCodeHistoryReader.ReadInBackground(Path.Combine(home, OpenCodeHistoryReader.DatabaseName), connection =>
            {
                var used = new List<ConsultModel>();
                if (!OpenCodeHistoryReader.AreTables(connection, ["session_v2"]) || !new[] { "model", "time_updated" }.All(SqliteHistory.Columns(connection, "session_v2").Contains)) return used;
                using var query = connection.CreateCommand();
                query.CommandText = "SELECT model FROM session_v2 WHERE model IS NOT NULL ORDER BY time_updated DESC LIMIT " + MostRows.ToString(CultureInfo.InvariantCulture);
                using var rows = query.ExecuteReader();
                while (rows.Read())
                {
                    if (rows.GetValue(0) is not string text) continue;
                    try
                    {
                        using var document = JsonDocument.Parse(text);
                        if (Reference(document.RootElement) is { } model) used.Add(model);
                    }
                    catch (JsonException) { }
                }
                return used;
            }, stop) ?? []);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidDataException) { stop.ThrowIfCancellationRequested(); }
        return models;
    }

    /// <summary>provider/model of what OpenCode keeps of one; a variant beside it is left out, an effort being chosen for itself.</summary>
    private static ConsultModel? Reference(JsonElement model) => Text(model, "providerID") is { Length: > 0 } provider && (Text(model, "id") ?? Text(model, "modelID")) is { Length: > 0 } id ? new(provider + "/" + id) : null;

    private static List<(string Path, DateTime At)> Newest(IEnumerable<FileInfo> files)
    {
        try { return [.. files.Select(file => (Path: file.FullName, At: file.LastWriteTimeUtc)).OrderByDescending(file => file.At).Take(MostTranscripts)]; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    // ---- JSON of another program: any part may be missing, or be something else ----

    /// <summary>What <paramref name="read"/> takes from a small JSON file; nothing for one that cannot be read.</summary>
    private static List<T> Parsed<T>(string path, Func<JsonElement, List<T>> read)
    {
        try
        {
            if (AgentFiles.Whole(path, MostFile) is not { } text) return [];
            using var document = JsonDocument.Parse(text);
            return read(document.RootElement);
        }
        catch (JsonException) { return []; }
    }

    private static JsonElement? Property(JsonElement? element, string name) => element is { ValueKind: JsonValueKind.Object } found && found.TryGetProperty(name, out var value) ? value : null;
    private static string? Text(JsonElement? element, string name) => Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static bool IsTrue(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.True };
    /// <summary>Whether it is there and says more than no: a reason in place of true counts.</summary>
    private static bool IsSet(JsonElement element, string name) => Property(element, name) is { ValueKind: not (JsonValueKind.False or JsonValueKind.Null) };
    private static IEnumerable<JsonElement> Items(JsonElement? element, string name) => Property(element, name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : [];
}
