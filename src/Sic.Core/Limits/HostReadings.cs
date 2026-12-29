using System.Security.Cryptography;
using System.Text;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.Limits;

/// <summary>
/// What a status line on a Linux host said of its agent: the one line of a <see cref="BridgeKind.StatusLine"/> stream. The readings alone are in
/// it, taken from the agent's JSON there: not the JSON, not its account, and nothing of the user's own status line.
/// </summary>
/// <param name="Tool"><c>claude</c> or <c>agy</c>.</param>
/// <param name="Pane">The pane it says it is of, which is believed only of a process that runs in it.</param>
/// <param name="At">When, by the host's own clock, only to tell which of two came first.</param>
/// <param name="Limits">The plan's windows, as <see cref="UsageLimits.Serialize"/> writes them.</param>
/// <param name="Context">The session's context window, as <see cref="ContextWindow.Serialize"/> writes it.</param>
/// <param name="Session">The session Claude Code is in, with a context window or without; null from a helper that told only of one with.</param>
public sealed record StatusLineReport(string Tool, string Pane, DateTimeOffset At, string? Limits = null, string? Context = null, string? Session = null);

/// <summary>A status line's reading as it was kept.</summary>
/// <param name="IsPaneAgent">It came from the process the pane was started with, and is the last it said, so a session it names is the one the pane shows now, a <c>/clear</c> or a <c>/resume</c> included. One held up on its way until after a later one is not.</param>
/// <param name="Session">The session it named, which may have no context window yet.</param>
public sealed record HostReading(string Tool, string Pane, bool IsPaneAgent, LimitReading? Limits, ContextReading? Context, string? Session = null);

/// <summary>What a pane's own agent last said of the session it is in (<see cref="Teams.LeadSession.OnHost"/>). It is not kept past this run.</summary>
/// <param name="Session">Null when that is not known: it named none, or two came of which the later cannot be told.</param>
/// <param name="Process">The process the pane was started with, whose word it is: another launch of the pane has another.</param>
/// <param name="Connection">The bridge connection it came over (<see cref="BridgeStream.Generation"/>).</param>
/// <param name="At">When it came, by this PC's clock.</param>
/// <param name="Said">When it was said, by the host's clock: one held up on its way may be of before a <c>/clear</c> it came after.</param>
public sealed record PaneSession(string Tool, string? Session, int Process, string? Connection, DateTimeOffset At, DateTimeOffset Said);

/// <summary>
/// The plan limits and context windows of the agents on other hosts, each host's in a folder of its own under the limits folder: the accounts
/// there are their own, and the same session id on two hosts is two sessions. SicTerm alone writes them, on Windows, by its own clock.
/// </summary>
public sealed class HostReadings(string dataDirectory, TimeProvider? time = null)
{
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(5);
    /// <summary>How much earlier a report may say it is than one before it and be taken for late, rather than the host's clock for having been set back.</summary>
    private static readonly TimeSpan Late = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    /// <summary>When the last reading kept was said: a session's window by its id, and the plan's, which every pane of the tool there shares, by none.</summary>
    private readonly Dictionary<(HostTarget Host, string Tool, string? Session), DateTimeOffset> _last = [];
    /// <summary>What each pane's agent last said.</summary>
    private readonly Dictionary<(HostTarget Host, string Pane), PaneSession> _panes = [];

    /// <summary>What the agent of a pane of a host last said of its session; null when it has said nothing.</summary>
    public PaneSession? SessionOf(HostTarget host, string pane) { lock (_lock) return _panes.GetValueOrDefault((host, pane)); }

    /// <summary>The folder of a host's readings.</summary>
    public static string FolderOf(string dataDirectory, HostTarget host)
    {
        if (host.IsLocal) throw new ArgumentException("This PC's readings are in the limits folder itself.", nameof(host));
        return Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), "hosts", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(host.Identity)))[..32]);
    }

    /// <summary>Where a session's context window is kept; null for an id the tool does not give.</summary>
    public static string? ContextFile(string dataDirectory, HostTarget host, string tool, string sessionId) =>
        WslAgentCatalog.Tools.Contains(tool) && AgentLaunchBuilder.IsExactSessionId(tool, sessionId) ? Path.Combine(FolderOf(dataDirectory, host), "context", tool, sessionId + ".json") : null;

    /// <summary>The plan reading of <paramref name="fileName"/> (<see cref="ClaudeStatusLine.ReadingFile"/> and the like) last kept of a host.</summary>
    public static LimitReading? ReadLimits(string dataDirectory, HostTarget host, string fileName) => Read(Path.Combine(FolderOf(dataDirectory, host), fileName)) is { } text ? UsageLimits.Deserialize(text) : null;

    public LimitReading? ReadLimits(HostTarget host, string fileName) => ReadLimits(dataDirectory, host, fileName);

    public ContextReading? ReadContext(HostTarget host, string tool, string sessionId) => ContextFile(dataDirectory, host, tool, sessionId) is { } file && Read(file) is { } text ? ContextWindow.Deserialize(text) : null;

    /// <summary>Keeps a host's plan reading, whichever way it was read; one older than the one kept is left out.</summary>
    public bool WriteLimits(HostTarget host, string fileName, LimitReading reading)
    {
        if (!FileNames.Contains(fileName)) throw new ArgumentException("Not a plan's file.", nameof(fileName));
        lock (_lock)
        {
            if (ReadLimits(host, fileName) is { } kept && kept.ReadAt > reading.ReadAt) return false;
            return Write(Path.Combine(FolderOf(dataDirectory, host), fileName), UsageLimits.Serialize(reading));
        }
    }

    /// <summary>The folder of one agent's readings on a host, by its history home (<see cref="HostPlanSource"/>).</summary>
    private static string FolderOf(string dataDirectory, HostPlanSource source) => Path.Combine(FolderOf(dataDirectory, source.Host), "homes", source.Tool + "-" + source.Mark);

    /// <summary>
    /// The plan reading last kept of one agent there, to show before it is asked. None of Codex's: its login may have changed since, so its
    /// reading waits for the host to say which it is now (<see cref="KeepChatGpt"/>).
    /// </summary>
    public LimitReading? ReadLimits(HostPlanSource source, string fileName) => source.Tool == "codex" ? null : ReadKept(source, fileName);

    /// <summary>What one agent's file holds, whoever's it is; null for one that is not whole, by the rule an answer over the bridge is held to.</summary>
    internal LimitReading? ReadKept(HostPlanSource source, string fileName) =>
        Read(Path.Combine(FolderOf(dataDirectory, source), fileName)) is { } text && UsageLimits.Parsed(text, out var kept, unknownLength: source.Tool == "grok") == KeptRead.Valid ? kept : null;

    /// <summary>Keeps one agent's own plan reading, beside no other's; one older than the one kept is left out.</summary>
    public bool WriteLimits(HostPlanSource source, string fileName, LimitReading reading)
    {
        if (!FileNames.Contains(fileName)) throw new ArgumentException("Not a plan's file.", nameof(fileName));
        lock (_lock)
        {
            if (ReadKept(source, fileName) is { } kept && kept.ReadAt > reading.ReadAt) return false;
            return Write(Path.Combine(FolderOf(dataDirectory, source), fileName), UsageLimits.Serialize(reading));
        }
    }

    /// <summary>
    /// Keeps the ChatGPT reading of a host's Codex under the account it is logged in as, by the rules this PC's own is kept by
    /// (<see cref="PlanAccount"/>, <see cref="CodexAccount"/>), with the account beside it in that home's own folder: one taken before
    /// that Codex moved to another account is set aside, whatever its date. Returns the reading that counts now; null when none does.
    /// </summary>
    /// <param name="account">The hashed mark of the account (<see cref="CodexAccount.Key"/>); null when that Codex names none now: a reading that comes with none counts only where none was ever known, and is not kept, and what is kept stays as it is and does not count.</param>
    public LimitReading? KeepChatGpt(HostPlanSource source, string? account, LimitReading? reading)
    {
        if (source.Tool != "codex") throw new ArgumentException("Only Codex says whose its reading is.", nameof(source));
        var folder = FolderOf(dataDirectory, source);
        var (file, accountFile) = (Path.Combine(folder, ChatGptPlan.ReadingFile), Path.Combine(folder, CodexAccount.AccountFile));
        lock (_lock)
        {
            // Whose the kept reading is cannot be told now, so neither counts.
            if (!CodexAccount.TryReadAccount(accountFile, out var known)) return null;
            if (account is null) return known is null ? reading : null;
            var current = PlanAccount.Observe(known, account, _time.GetUtcNow())!;
            if (current != known && !Write(accountFile, System.Text.Json.JsonSerializer.Serialize(current))) return null;
            var kept = ReadKept(source, ChatGptPlan.ReadingFile);
            if (kept is not null && (kept.Account != account || current.Owned(kept) is null))
            {
                kept = null;
                try { File.Delete(file); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            reading = current.Own(reading);
            if (reading is null || kept is not null && kept.ReadAt >= reading.ReadAt) return kept;
            Write(file, UsageLimits.Serialize(reading));
            return reading;
        }
    }

    /// <summary>
    /// <paramref name="reading"/>, last shown of a host's Codex, where it can speak for a turn that stopped at <paramref name="stoppedAt"/>: it is of the account
    /// that Codex is logged in as, and that login was not seen to change since. Another account's window says nothing of the one the turn ran on. Null
    /// too while the kept account cannot be read; with no account ever named, no change can be seen, and the reading counts as it comes.
    /// </summary>
    public LimitReading? ForStop(HostPlanSource source, LimitReading? reading, DateTimeOffset stoppedAt)
    {
        lock (_lock)
        {
            if (reading is null || !CodexAccount.TryReadAccount(Path.Combine(FolderOf(dataDirectory, source), CodexAccount.AccountFile), out var known)) return null;
            return known is null || known.Since <= stoppedAt && reading.Account == known.Key ? reading : null;
        }
    }

    /// <summary>The plans' names, as <c>sic limits</c> gives them, and their files.</summary>
    public static IReadOnlyList<(string Plan, string FileName)> Plans { get; } =
        [("claude", ClaudeStatusLine.ReadingFile), ("chatgpt", ChatGptPlan.ReadingFile), ("antigravity", AgyStatusLine.ReadingFile), ("grok", GrokUsage.ReadingFile)];

    private static readonly HashSet<string> FileNames = [.. Plans.Select(plan => plan.FileName)];

    /// <summary>Takes one status line's stream: reads its report and keeps it. Null when there was nothing to keep.</summary>
    /// <param name="opened">What the host's bridge opened the stream with, which says what the status line runs under.</param>
    /// <param name="shellOf">The process a pane of the host was started with, by the pane's id; null for a pane that has none.</param>
    public async Task<HostReading?> ServeAsync(Stream stream, BridgeOpen opened, HostTarget host, Func<string, int?> shellOf, CancellationToken cancellationToken)
    {
        using var reader = new TeamLineReader(stream);
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        late.CancelAfter(ReadLimit);
        try { return await BridgeLines.ReadAsync<StatusLineReport>(reader, late.Token).ConfigureAwait(false) is { } report ? Keep(host, report, opened, shellOf, (stream as BridgeStream)?.Generation) : null; }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>
    /// Keeps what a report says, of the host it came from. The pane it names must be one SicTerm started there, and the report must come from
    /// under that pane's own process: an agent in another pane, or one left over from a pane since closed, speaks for none. What it runs under is
    /// the bridge's word, from the kernel's of who connected, and never the report's.
    /// </summary>
    /// <param name="connection">The bridge connection it came over.</param>
    public HostReading? Keep(HostTarget host, StatusLineReport report, BridgeOpen opened, Func<string, int?> shellOf, string? connection = null)
    {
        if (report.Tool is not ("claude" or "agy") || !PaneOrigin.IsPaneId(report.Pane) || shellOf(report.Pane) is not { } shell || opened.Above?.Contains(shell) != true) return null;
        var now = _time.GetUtcNow();
        // By this PC's clock from here on: the host's may be any time.
        var context = ContextWindow.Deserialize(report.Context) is { HasContent: true } said && AgentLaunchBuilder.IsExactSessionId(report.Tool, said.SessionId) ? Named(said) with { ReadAt = now, UsedAt = said.UsedAt is null ? null : now, Pane = report.Pane, AgentProcess = null } : null;
        var limits = UsageLimits.Deserialize(report.Limits) is { } plan ? Named(plan) with { ReadAt = now } : null;
        var session = report.Tool == "claude" && report.Session is { } id && AgentLaunchBuilder.IsExactSessionId("claude", id) && (context is null || context.SessionId == id) ? id : null;
        var last = opened.Agent == shell && Follow(host, report, session, shell, connection, now);
        if (context is null && limits is null && session is null) return null;
        lock (_lock)
        {
            // Each by its own last one: a line overtaken by another pane's still tells which session its own pane is in.
            if (context is not null && Overtaken(context.SessionId)) context = null;
            if (limits is not null && Overtaken(null)) limits = null;
            if (context is null && limits is null && (session is null || !last)) return null;
            if (context is not null && ContextFile(dataDirectory, host, report.Tool, context.SessionId) is { } file) Write(file, ContextWindow.Serialize(context));
            if (limits is not null) Write(Path.Combine(FolderOf(dataDirectory, host), report.Tool == "claude" ? ClaudeStatusLine.ReadingFile : AgyStatusLine.ReadingFile), UsageLimits.Serialize(limits));
        }
        return new(report.Tool, report.Pane, last, limits, context, session);

        bool Overtaken(string? of)
        {
            var key = (host, report.Tool, of);
            if (_last.TryGetValue(key, out var kept) && report.At < kept && kept - report.At < Late) return true;
            if (_last.Count > 2000) _last.Clear();
            _last[key] = report.At;
            return false;
        }
    }

    /// <summary>
    /// Keeps which session a pane's own agent says it is in. Each word has a process and a stream of its own, so two can cross: one that by the
    /// host's clock is no later than the last, and names another session, leaves it unknown which holds, until the next.
    /// False for one no later than the last: the pane does not go by it.
    /// </summary>
    private bool Follow(HostTarget host, StatusLineReport report, string? session, int process, string? connection, DateTimeOffset now)
    {
        lock (_lock)
        {
            var last = _panes.GetValueOrDefault((host, report.Pane));
            var behind = last is not null && last.Process == process && last.Connection == connection && report.At <= last.Said;
            var late = behind && last!.Said - report.At < Late;
            if (late && session == last!.Session) return false;
            if (_panes.Count > 2000) _panes.Clear();
            _panes[(host, report.Pane)] = new(report.Tool, behind && session != last!.Session ? null : session, process, connection, now, late ? last!.Said : report.At);
            return !behind;
        }
    }

    /// <summary>A host's reading with its model's name and effort fit to be shown (<see cref="HostText.Line"/>).</summary>
    internal static ContextReading Named(ContextReading reading) => reading with { Model = HostText.Line(reading.Model), Effort = HostText.Line(reading.Effort) };

    /// <summary>A host's reading with its pools' names fit to be shown; their ids, which say which pool is which, stay as they are.</summary>
    internal static LimitReading Named(LimitReading reading) => reading.Pools is not { } pools ? reading
        : reading with { Pools = pools.OfType<QuotaPool>().Select(pool => pool with { DisplayName = HostText.Line(pool.DisplayName ?? pool.Id ?? ""), Models = HostText.Line(pool.Models) }).ToList() };

    /// <summary>Removes the context readings of every host not written for <paramref name="keep"/>, as <see cref="ClaudeStatusLine.PruneContext"/> does this PC's.</summary>
    public void Prune(TimeSpan keep)
    {
        try
        {
            var hosts = new DirectoryInfo(Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), "hosts"));
            if (!hosts.Exists) return;
            foreach (var file in hosts.EnumerateDirectories().Select(host => new DirectoryInfo(Path.Combine(host.FullName, "context"))).Where(folder => folder.Exists).SelectMany(folder => folder.EnumerateFiles("*.json", SearchOption.AllDirectories)))
                if (_time.GetUtcNow() - file.LastWriteTimeUtc > keep) { try { file.Delete(); } catch (IOException) { } }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string? Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A reading that cannot be written is only missed: the next one comes with the agent's next reply.</summary>
    private static bool Write(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            ClaudeStatusLine.WriteAtomically(path, text);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}
